// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;

using Azure.Messaging.ServiceBus;

using NLog;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Receives one message of each session of a Service Bus queue at a time.</summary>
/// <remarks>
/// <para>
/// The host calls <see cref="ReceiveBatchAsync"/> from one loop. The requests for the next session stay open between the
/// calls, one for each delivery that the host can still take.
/// </para>
/// <para>
/// Service Bus does not count a delivery whose process stops. The source therefore writes a start record to the session
/// state before it returns a delivery, and clears it after the settlement. A message whose record is still there is a
/// suspect: it can be the cause of a crash, so it runs while no other delivery of this source runs.
/// </para>
/// </remarks>
internal sealed class ServiceBusOrderedSource : IMessagingMessageSource, IAsyncDisposable
{
    private static readonly Logger _logger = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan _messageWait = TimeSpan.FromSeconds(2);

    private readonly Func<ServiceBusClient> _nextClient;
    private readonly string _queue;
    private readonly TimeSpan _maximumDeliveryDuration;
    private readonly List<SessionRequest> _requests = [];
    private readonly List<ServiceBusOrderedDelivery> _running = [];
    private ServiceBusOrderedDelivery? _suspect;
    private SessionRequest? _waitingSuspect;

    internal ServiceBusOrderedSource(
        Func<ServiceBusClient> nextClient,
        string queue,
        TimeSpan maximumDeliveryDuration,
        MessagingReceiverCapabilities capabilities)
    {
        _nextClient = nextClient;
        _queue = queue;
        _maximumDeliveryDuration = maximumDeliveryDuration;
        ReceiverCapabilities = capabilities;
    }

    /// <inheritdoc />
    public MessagingReceiverCapabilities ReceiverCapabilities { get; }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<IMessagingLockedDelivery>> ReceiveBatchAsync(
        string queue,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken ctk)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWait.Ticks, 0, nameof(maxWait));

        try
        {
            _running.RemoveAll(_isFinished);
            if (_waitingSuspect is { } waiting)
            {
                _waitingSuspect = null;
                _suspect = await waiting._claimAsync().ConfigureAwait(false);
            }

            if (_suspect is null)
            {
                await _requestAsync(Math.Min(maxMessages, ReceiverCapabilities.MaximumBatchSize), maxWait, ctk).ConfigureAwait(false);
                var taken = await _collectAsync().ConfigureAwait(false);
                _suspect = taken.Find(static delivery => delivery._isSuspect);
                if (_suspect is null)
                    return await _startAsync(taken).ConfigureAwait(false);

                // The cause of a crash must not take other messages with it, so this process gives up all its other keys.
                await _releaseAsync(taken.Where(delivery => delivery != _suspect)).ConfigureAwait(false);
                await _cancelRequestsAsync(0).ConfigureAwait(false);
            }

            var result = await _runSuspectAsync(_suspect, maxWait, ctk).ConfigureAwait(false);
            if (_suspect is { _isStarted: false } suspect)
            {
                // The host can stop, or stay away for longer than the lock.
                _suspect = null;
                _waitingSuspect = new SessionRequest(async _ => await Task.FromResult(suspect).ConfigureAwait(false), ctk);
            }

            return result;
        }
        catch (OperationCanceledException) when (ctk.IsCancellationRequested)
        {
            await _cancelRequestsAsync(0).ConfigureAwait(false);
            if (_suspect is { _isStarted: false } suspect)
            {
                await suspect._releaseAsync().ConfigureAwait(false);
                _suspect = null;
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cancelRequestsAsync(0).ConfigureAwait(false);
        if (_waitingSuspect is not null)
            await _waitingSuspect._cancelAsync().ConfigureAwait(false);
        _waitingSuspect?.Dispose();
    }

    /// <summary>Keeps one open request for each delivery that the host can take, and waits until one has a result.</summary>
    private async Task _requestAsync(int count, TimeSpan maxWait, CancellationToken ctk)
    {
        await _cancelRequestsAsync(count).ConfigureAwait(false);
        while (_requests.Count < count)
            _requests.Add(new SessionRequest(_takeAsync, ctk));

        await _waitAnyAsync(_requests.Select(static request => request._result), maxWait, ctk).ConfigureAwait(false);
    }

    /// <summary>Removes the completed requests and returns their deliveries.</summary>
    private async Task<List<ServiceBusOrderedDelivery>> _collectAsync()
    {
        var taken = new List<ServiceBusOrderedDelivery>();
        foreach (var request in _requests.Where(static request => request._result.IsCompletedSuccessfully).ToArray())
        {
            _requests.Remove(request);
            if (await request._claimAsync().ConfigureAwait(false) is { } delivery)
                taken.Add(delivery);
        }

        // With deliveries in hand a failure waits for the next call, so that it does not hold them.
        if (taken.Count == 0 && _requests.Find(static request => request._result.IsCompleted) is { } failed)
        {
            await _cancelAsync(_requests.Where(static request => request._result.IsCompleted).ToArray()).ConfigureAwait(false);
            await failed._result.ConfigureAwait(false);
        }

        return taken;
    }

    private async Task<IReadOnlyList<IMessagingLockedDelivery>> _startAsync(List<ServiceBusOrderedDelivery> deliveries)
    {
        try
        {
            await Task.WhenAll(deliveries.Select(static async delivery =>
                await delivery._startAsync().ConfigureAwait(false))).ConfigureAwait(false);
        }
        catch (Exception exception) when (deliveries.Exists(static delivery => delivery._isStarted))
        {
            _logger.Debug(exception, CultureInfo.InvariantCulture, "Some deliveries of queue {queue} did not start.", _queue);
        }

        var started = deliveries.Where(static delivery => delivery._isStarted).ToArray();
        _running.AddRange(started);
        return started;
    }

    /// <summary>Waits until no other delivery runs, returns the suspect alone, and then waits until it is finished.</summary>
    private async Task<IReadOnlyList<IMessagingLockedDelivery>> _runSuspectAsync(
        ServiceBusOrderedDelivery suspect,
        TimeSpan maxWait,
        CancellationToken ctk)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (suspect._isStarted)
            {
                if (_isFinished(suspect))
                {
                    _suspect = null;
                    return [];
                }
            }
            else if (_running.Count == 0)
            {
                // A failed start releases the key, and another call or instance takes it again.
                _suspect = null;
                var result = await _startAsync([suspect]).ConfigureAwait(false);
                _suspect = suspect;
                return result;
            }
            else if (suspect._untilRenewal == TimeSpan.Zero && !await suspect._tryRenewAsync(ctk).ConfigureAwait(false))
            {
                _suspect = null;
                return [];
            }

            var remaining = maxWait - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return [];

            // One second is short enough to renew the lock and to notice a delivery that runs for too long.
            var pause = remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1);
            var others = suspect._isStarted ? [suspect] : _running;
            await _waitAnyAsync(others.Select(static delivery => delivery._finished), pause, ctk).ConfigureAwait(false);
            _running.RemoveAll(_isFinished);
        }
    }

    /// <summary>Accepts the next free session and takes its first message.</summary>
    private async Task<ServiceBusOrderedDelivery?> _takeAsync(CancellationToken ctk)
    {
        ServiceBusSessionReceiver receiver;
        try
        {
            receiver = await _nextClient().AcceptNextSessionAsync(_queue, cancellationToken: ctk).ConfigureAwait(false);
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.ServiceTimeout)
        {
            // No session has a message.
            return null;
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.ServiceBusy)
        {
            throw MessagingThrottledException._forEntity(_queue, exception);
        }

        var keep = false;
        try
        {
            var stateRead = receiver.GetSessionStateAsync(ctk);
            var receive = receiver.ReceiveMessageAsync(_messageWait, ctk);
            await Task.WhenAll(stateRead, receive).ConfigureAwait(false);
            var state = await stateRead.ConfigureAwait(false);
            var message = await receive.ConfigureAwait(false);
            var record = StartRecord._read(state);
            var suspect = message is not null && record is { _isRunning: true } last && last.SequenceNumber == message.SequenceNumber;
            if (suspect && record?.DeliveryCount == message!.DeliveryCount)
            {
                // Service Bus did not count the last start. The abandon counts it, or dead-letters the message.
                var sequenceNumber = message.SequenceNumber;
                await receiver.AbandonMessageAsync(message, cancellationToken: ctk).ConfigureAwait(false);
                message = await receiver.ReceiveMessageAsync(_messageWait, ctk).ConfigureAwait(false);
                suspect = message?.SequenceNumber == sequenceNumber;
                if (message is null && await receiver.PeekMessageAsync(cancellationToken: ctk).ConfigureAwait(false) is null)
                    await receiver.SetSessionStateAsync(null, ctk).ConfigureAwait(false);
            }

            if (message is null)
                return null;

            keep = true;
            return new ServiceBusOrderedDelivery(receiver, message, suspect);
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.ServiceBusy)
        {
            throw MessagingThrottledException._forEntity(_queue, exception);
        }
        finally
        {
            if (!keep)
                await _closeAsync(receiver).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the session, which gives the key back.</summary>
    internal static async Task _closeAsync(ServiceBusSessionReceiver receiver)
    {
        try
        {
            await receiver.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.Debug(
                exception,
                CultureInfo.InvariantCulture,
                "Closing a session of queue {queue} failed; its lock will expire instead.",
                receiver.EntityPath);
        }
    }

    private async Task _cancelRequestsAsync(int keep)
    {
        await _cancelAsync(_requests.Skip(keep).ToArray()).ConfigureAwait(false);
    }

    private async Task _cancelAsync(SessionRequest[] requests)
    {
        _requests.RemoveAll(request => requests.Contains(request));
        await Task.WhenAll(requests.Select(static async request => await request._cancelAsync().ConfigureAwait(false))).ConfigureAwait(false);
    }

    private static async Task _releaseAsync(IEnumerable<ServiceBusOrderedDelivery> deliveries)
    {
        await Task.WhenAll(deliveries.Select(static async delivery => await delivery._releaseAsync().ConfigureAwait(false))).ConfigureAwait(false);
    }

    /// <summary>A handler that ignores its cancellation token must not stop the other keys, so the wait has a limit.</summary>
    private bool _isFinished(ServiceBusOrderedDelivery delivery)
    {
        return delivery._finished.IsCompleted || delivery._runningTime > _maximumDeliveryDuration;
    }

    private static async Task _waitAnyAsync(IEnumerable<Task> tasks, TimeSpan maxWait, CancellationToken ctk)
    {
        ctk.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctk);
        _ = await Task.WhenAny([.. tasks, Task.Delay(maxWait, stop.Token)]).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        ctk.ThrowIfCancellationRequested();
    }

    /// <summary>An open request for the next free session.</summary>
    private sealed class SessionRequest : IDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly Task _expiry;

        internal SessionRequest(Func<CancellationToken, Task<ServiceBusOrderedDelivery?>> take, CancellationToken ctk)
        {
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(ctk);
            _result = take(_cancellation.Token);
            _expiry = _expireAsync(ctk);
        }

        internal Task<ServiceBusOrderedDelivery?> _result { get; }

        /// <summary>Gets the delivery of a completed request, or <see langword="null"/> when there is none any more.</summary>
        internal async Task<ServiceBusOrderedDelivery?> _claimAsync()
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            await _expiry.ConfigureAwait(false);
            Dispose();
            var delivery = await _result.ConfigureAwait(false);
            return delivery is { _isReleased: false } ? delivery : null;
        }

        /// <summary>Stops the request and gives its key back.</summary>
        internal async Task _cancelAsync()
        {
            try
            {
                if (await _claimAsync().ConfigureAwait(false) is { } delivery)
                    await delivery._releaseAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.Debug(exception, CultureInfo.InvariantCulture, "A cancelled session request ended with an error.");
            }
        }

        public void Dispose()
        {
            _cancellation.Dispose();
        }

        /// <summary>Gives the key back when the host stops, or stays away while nothing renews the lock.</summary>
        private async Task _expireAsync(CancellationToken ctk)
        {
            try
            {
                if (await _result.ConfigureAwait(false) is not { } delivery)
                    return;

                var wait = Task.Delay(delivery._untilRenewal, _cancellation.Token);
                await wait.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (wait.IsCompletedSuccessfully || ctk.IsCancellationRequested)
                    await delivery._releaseAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The claim reports the failure of the request.
                _logger.Trace(exception, CultureInfo.InvariantCulture, "The request has no delivery to give back.");
            }
        }
    }
}

/// <summary>
/// The last handler start of a key, stored in the session state until the message is settled. In Azure Functions it stays
/// until the message leaves the queue.
/// </summary>
/// <param name="SequenceNumber">The sequence number of the message.</param>
/// <param name="DeliveryCount">
/// The delivery count of the message at the start. In Azure Functions the number of attempts, negative after the handler ended.
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct StartRecord(long SequenceNumber, int DeliveryCount)
{
    private const byte _version = 1;
    private const int _length = 13;

    /// <summary>Gets whether the handler started and did not end.</summary>
    internal bool _isRunning => DeliveryCount > 0;

    /// <summary>Gets the number of attempts that the message used in Azure Functions.</summary>
    internal int _attempts => Math.Abs(DeliveryCount);

    /// <summary>Creates the record of a message that stays in the queue after its handler ended.</summary>
    internal static StartRecord _end(long sequenceNumber, int deliveryCount)
    {
        return new StartRecord(sequenceNumber, -deliveryCount);
    }

    /// <summary>Reads a record, or returns <see langword="null"/> when there is none or this version cannot read it.</summary>
    internal static StartRecord? _read(BinaryData? state)
    {
        var bytes = state is null ? default : state.ToMemory().Span;
        return bytes.Length == _length && bytes[0] == _version
            ? new StartRecord(BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[9..]))
            : null;
    }

    internal BinaryData _write()
    {
        var bytes = new byte[_length];
        bytes[0] = _version;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), SequenceNumber);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), DeliveryCount);
        return BinaryData.FromBytes(bytes);
    }
}

/// <summary>The one message that a session has in progress. The settlement closes the session.</summary>
internal sealed class ServiceBusOrderedDelivery : IMessagingLockedDelivery
{
    private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

    private readonly ServiceBusSessionReceiver _receiver;
    private readonly ServiceBusReceivedMessage _message;
    private readonly ServiceBusMessagingTransport.ServiceBusLockedDelivery _inner;
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _startedAt;
    private DateTimeOffset _renewAt;
    private int _released;

    internal ServiceBusOrderedDelivery(ServiceBusSessionReceiver receiver, ServiceBusReceivedMessage message, bool isSuspect)
    {
        _receiver = receiver;
        _message = message;
        _inner = new ServiceBusMessagingTransport.ServiceBusLockedDelivery(receiver, message);
        _isSuspect = isSuspect;
        _setRenewal();
    }

    /// <summary>Gets whether the last start of the message has no settlement.</summary>
    internal bool _isSuspect { get; }

    /// <summary>Gets whether the delivery was returned to the host.</summary>
    internal bool _isStarted { get; private set; }

    /// <summary>Gets a task that completes after the first settlement call, also when the broker refused it.</summary>
    internal Task _finished => _finish.Task;

    internal TimeSpan _runningTime => _isStarted ? Stopwatch.GetElapsedTime(_startedAt) : TimeSpan.Zero;

    /// <summary>Gets whether the source gave the key back.</summary>
    internal bool _isReleased => Volatile.Read(ref _released) != 0;

    /// <summary>Gets the time until half of the lock duration has passed since the last renewal.</summary>
    internal TimeSpan _untilRenewal
    {
        get
        {
            var wait = _renewAt - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Headers => _inner.Headers;

    /// <inheritdoc />
    public ReadOnlySequence<byte> Payload => _inner.Payload;

    /// <inheritdoc />
    public int DeliveryCount => _inner.DeliveryCount;

    /// <inheritdoc />
    public string DeliveryId => _inner.DeliveryId;

    /// <inheritdoc />
    public DateTimeOffset? LockedUntil => _receiver.SessionLockedUntil;

    /// <summary>Records the start of the handler. A failure gives the key back and uses no attempt.</summary>
    internal async Task _startAsync()
    {
        try
        {
            // Not cancelled, because a write that the broker did apply would use an attempt without a start.
            await _callAsync(
                token => _receiver.SetSessionStateAsync(new StartRecord(_message.SequenceNumber, _message.DeliveryCount)._write(), token),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.QuotaExceeded)
        {
            // A full queue must be able to drain, so the message is handled without a record.
            _logger.Warn(
                exception,
                CultureInfo.InvariantCulture,
                "Queue {queue} is full. A crash of the next handler is not counted as a delivery attempt.",
                _receiver.EntityPath);
        }
        catch
        {
            await _releaseAsync().ConfigureAwait(false);
            throw;
        }

        _startedAt = Stopwatch.GetTimestamp();
        _isStarted = true;
    }

    /// <summary>Gives the key back without a settlement.</summary>
    internal async Task _releaseAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            await ServiceBusOrderedSource._closeAsync(_receiver).ConfigureAwait(false);
    }

    /// <summary>Renews the lock, or gives the key back when that fails.</summary>
    internal async Task<bool> _tryRenewAsync(CancellationToken ctk)
    {
        try
        {
            await RenewLockAsync(ctk).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (!ctk.IsCancellationRequested)
        {
            _logger.Debug(exception, CultureInfo.InvariantCulture, "Lock renewal failed for delivery {deliveryId}.", DeliveryId);
            await _releaseAsync().ConfigureAwait(false);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task RenewLockAsync(CancellationToken ctk)
    {
        // A failure keeps the key: the host must first stop the handler, and the settlement then releases the key.
        await _callAsync(_receiver.RenewSessionLockAsync, ctk).ConfigureAwait(false);
        _setRenewal();
    }

    /// <inheritdoc />
    public async Task CompleteAsync(CancellationToken ctk)
    {
        await _settleAsync(_inner.CompleteAsync, ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task AbandonAsync(CancellationToken ctk)
    {
        await _settleAsync(_inner.AbandonAsync, ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeadLetterAsync(string reason, string description, CancellationToken ctk)
    {
        await _settleAsync(token => _inner.DeadLetterAsync(reason, description, token), ctk).ConfigureAwait(false);
    }

    private async Task _settleAsync(Func<CancellationToken, Task> settle, CancellationToken ctk)
    {
        try
        {
            // The key was given back, so another process can already have the message.
            if (_isReleased)
                throw MessagingLockLostException._forDelivery(DeliveryId, null);

            await _callAsync(settle, ctk).ConfigureAwait(false);
            await _clearRecordAsync().ConfigureAwait(false);
        }
        finally
        {
            _finish.TrySetResult();
            await _releaseAsync().ConfigureAwait(false);
        }
    }

    private async Task _clearRecordAsync()
    {
        try
        {
            await _receiver.SetSessionStateAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The next start of the key overwrites the record.
            _logger.Debug(exception, CultureInfo.InvariantCulture, "Clearing the start record of delivery {deliveryId} failed.", DeliveryId);
        }
    }

    private void _setRenewal()
    {
        var now = DateTimeOffset.UtcNow;
        _renewAt = now + ((_receiver.SessionLockedUntil - now) / 2);
    }

    private async Task _callAsync(Func<CancellationToken, Task> call, CancellationToken ctk)
    {
        try
        {
            await _inner._callAsync(call, ctk).ConfigureAwait(false);
        }
        catch (ObjectDisposedException exception)
        {
            // The SDK closes the receiver of a session that it lost.
            throw MessagingLockLostException._forDelivery(DeliveryId, exception);
        }
    }
}
