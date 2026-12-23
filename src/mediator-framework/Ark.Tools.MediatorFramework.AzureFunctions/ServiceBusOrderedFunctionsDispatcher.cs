// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.Messaging;

using Azure.Messaging.ServiceBus;

using Microsoft.Azure.Functions.Worker;

using NLog;

namespace Ark.Tools.MediatorFramework.AzureFunctions;

/// <summary>Dispatches the messages of a Service Bus sessions trigger, one of each key at a time.</summary>
/// <remarks>
/// <para>
/// The Functions host reads the next message of a session after each call, also when the call did not settle its message.
/// Every call therefore releases the session, and the next session of the key starts with its first message.
/// </para>
/// <para>
/// When the worker process stops, the host abandons the message of every call in progress. It then also fails and
/// abandons the calls that it starts before the new process is ready. The delivery count of Service Bus is therefore not
/// the number of attempts. This class counts the handler starts in the session state, and the queue gets a high native
/// limit. The generator writes that limit.
/// </para>
/// <para>
/// The start record in the session state is the one of <see cref="ServiceBusOrderedSource"/>. A message whose handler
/// started and did not end is a suspect, and runs alone.
/// </para>
/// <para>
/// shortcut: when a release fails or has no effect and the worker process then stops, nothing names the message that is still in the
/// session, and the next one can come first. Fix this when the worker extension can stop the session in another way.
/// </para>
/// </remarks>
internal sealed class ServiceBusOrderedFunctionsDispatcher
{
    private static readonly Logger _logger = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan _failurePause = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();

    /// <summary>
    /// The sequence number of a message that can still be in its session, by key, when the session state does not name it.
    /// The host accepted a release and still read the next message, after two of its sessions had the same key.
    /// </summary>
    private readonly Dictionary<string, long> _left = new(StringComparer.Ordinal);

    /// <summary>
    /// The sequence number of the message whose call released the session because of an earlier one, by key. A session does
    /// not deliver a message twice without an abandon, so when this message comes again, a new session started with it and
    /// the earlier one is gone.
    /// </summary>
    private readonly Dictionary<string, long> _released = new(StringComparer.Ordinal);
    private readonly TimeSpan _maximumDeliveryDuration;
    private readonly int _maximumAttempts;
    private SuspectRun? _suspect;
    private int _running;

    internal ServiceBusOrderedFunctionsDispatcher(TimeSpan maximumDeliveryDuration, int maximumAttempts)
    {
        _maximumDeliveryDuration = maximumDeliveryDuration;
        _maximumAttempts = maximumAttempts;
    }

    internal async Task _dispatchAsync(
        ServiceBusReceivedMessage message,
        ServiceBusMessageActions messageActions,
        ServiceBusSessionMessageActions sessionActions,
        MessagingDispatcher dispatcher,
        CancellationToken ctk)
    {
        var entered = false;
        SuspectRun? suspect = null;
        try
        {
            ServiceBusMessagingLockedDelivery delivery;
            try
            {
                var record = StartRecord._read(await sessionActions.GetSessionStateAsync(ctk).ConfigureAwait(false));
                var attempts = 0;
                if (record is { } last && last.SequenceNumber == message.SequenceNumber)
                {
                    attempts = last._attempts;
                    if (attempts >= _maximumAttempts)
                    {
                        await _deadLetterAsync(message, messageActions, sessionActions).ConfigureAwait(false);
                        return;
                    }

                    if (last._isRunning)
                        suspect = new SuspectRun(DateTimeOffset.UtcNow + (2 * _maximumDeliveryDuration));
                }

                if (!_isFirst(message, record))
                    return;
                if (_tryEnter(suspect) is { } blocker)
                {
                    // The message then starts in a new call, which has the full time of the function and of the lock renewal.
                    _setLeft(message);
                    await _waitAsync(blocker._finished.Task, ctk).ConfigureAwait(false);
                    return;
                }

                entered = true;
                if (suspect is not null && !await _waitAsync(suspect._othersFinished.Task, ctk).ConfigureAwait(false))
                    _logger.Warn(CultureInfo.InvariantCulture, "A handler runs for longer than its limit. The next suspect starts beside it.");
                ctk.ThrowIfCancellationRequested();
                attempts++;
                if (!await _writeStartAsync(message, sessionActions, attempts).ConfigureAwait(false))
                {
                    // Without a record, only the native count can stop a message that stops its process each time.
                    attempts = Math.Max(attempts, message.DeliveryCount);
                    if (attempts > _maximumAttempts)
                    {
                        await _deadLetterAsync(message, messageActions, sessionActions).ConfigureAwait(false);
                        return;
                    }
                }

                delivery = new ServiceBusMessagingLockedDelivery(message, messageActions, attempts, _maximumAttempts);
            }
            catch (Exception exception)
            {
                // The handler did not start, so the message uses no attempt.
                _setLeft(message);
                _logger.Warn(
                    exception,
                    CultureInfo.InvariantCulture,
                    "Delivery {deliveryId} of an ordered queue did not start. The message stays in the queue.",
                    message.MessageId);
                await Task.Delay(_failurePause, ctk).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }

            try
            {
                // The host abandons the message when this throws.
                await dispatcher.OnDeliveryAsync(delivery, ctk).ConfigureAwait(false);
            }
            finally
            {
                await _writeEndAsync(
                    message,
                    sessionActions,
                    delivery._isGone ? null : StartRecord._end(message.SequenceNumber, delivery.DeliveryCount)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (entered)
                _leave(suspect);
            await _releaseAsync(message, sessionActions).ConfigureAwait(false);
        }
    }

    /// <summary>Dead-letters a message that used all its attempts.</summary>
    private async Task _deadLetterAsync(
        ServiceBusReceivedMessage message,
        ServiceBusMessageActions messageActions,
        ServiceBusSessionMessageActions sessionActions)
    {
        await new ServiceBusMessagingLockedDelivery(message, messageActions, _maximumAttempts, _maximumAttempts)
            .AbandonAsync(CancellationToken.None).ConfigureAwait(false);
        await _writeEndAsync(message, sessionActions, record: null).ConfigureAwait(false);
    }

    /// <summary>Finds whether an earlier message of the key can still be in this session.</summary>
    private bool _isFirst(ServiceBusReceivedMessage message, StartRecord? record)
    {
        lock (_lock)
        {
            var earlier = record?.SequenceNumber;
            if (_left.TryGetValue(message.SessionId, out var left) && !(earlier < left))
                earlier = left;
            if (earlier < message.SequenceNumber
                && !(_released.TryGetValue(message.SessionId, out var released) && released == message.SequenceNumber))
            {
                _released[message.SessionId] = message.SequenceNumber;
                return false;
            }

            _left.Remove(message.SessionId);
            _released.Remove(message.SessionId);
            return true;
        }
    }

    /// <summary>Counts the call as running, or returns the suspect that blocks it.</summary>
    private SuspectRun? _tryEnter(SuspectRun? suspect)
    {
        lock (_lock)
        {
            // A handler that ignores its cancellation token must not stop the other keys, so the block has a limit.
            if (_suspect is not null && DateTimeOffset.UtcNow < _suspect._until)
                return _suspect;

            if (suspect is null)
                _running++;
            else
                _suspect = suspect;
            if (_running == 0)
                suspect?._othersFinished.TrySetResult();
            return null;
        }
    }

    private async Task<bool> _waitAsync(Task task, CancellationToken ctk)
    {
        try
        {
            await task.WaitAsync(_maximumDeliveryDuration, ctk).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private void _leave(SuspectRun? suspect)
    {
        lock (_lock)
        {
            if (suspect is null)
            {
                _running--;
                if (_running == 0)
                    _suspect?._othersFinished.TrySetResult();
                return;
            }

            if (_suspect == suspect)
                _suspect = null;
        }

        suspect._finished.TrySetResult();
    }

    /// <summary>Remembers that the message can still be in its session.</summary>
    private void _setLeft(ServiceBusReceivedMessage message)
    {
        lock (_lock)
        {
            if (!(_left.TryGetValue(message.SessionId, out var left) && left < message.SequenceNumber))
                _left[message.SessionId] = message.SequenceNumber;
            _released.Remove(message.SessionId);
        }
    }

    /// <summary>Records the start of the handler. Returns <see langword="false"/> when the queue has no space for it.</summary>
    private static async Task<bool> _writeStartAsync(
        ServiceBusReceivedMessage message,
        ServiceBusSessionMessageActions sessionActions,
        int attempt)
    {
        try
        {
            // Not cancelled, because a write that the broker did apply would use an attempt without a start.
            await sessionActions.SetSessionStateAsync(
                new StartRecord(message.SequenceNumber, attempt)._write(),
                CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception.Message.Contains("(QuotaExceeded)", StringComparison.Ordinal))
        {
            // The host reports its Service Bus errors as text only. A full queue must be able to drain.
            _logger.Warn(
                exception,
                CultureInfo.InvariantCulture,
                "The ordered queue is full. The native delivery count limits the attempts of delivery {deliveryId}.",
                message.MessageId);
            return false;
        }
    }

    /// <summary>Records the attempts of a message that stays in the queue, or clears the record.</summary>
    private async Task _writeEndAsync(
        ServiceBusReceivedMessage message,
        ServiceBusSessionMessageActions sessionActions,
        StartRecord? record)
    {
        try
        {
            // The worker extension refuses null, and Service Bus reads an empty state as no state.
            await sessionActions.SetSessionStateAsync(
                record?._write() ?? BinaryData.FromBytes(Array.Empty<byte>()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The next start of the key overwrites the record.
            _logger.Debug(exception, CultureInfo.InvariantCulture, "Writing the end of delivery {deliveryId} failed.", message.MessageId);
            if (record is not null)
                _setLeft(message);
        }
    }

    private async Task _releaseAsync(ServiceBusReceivedMessage message, ServiceBusSessionMessageActions sessionActions)
    {
        try
        {
            await sessionActions.ReleaseSession(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The host can now read the next message of the key, and that call must not handle it before this one.
            _setLeft(message);
            _logger.Warn(exception, CultureInfo.InvariantCulture, "The session of delivery {deliveryId} was not released.", message.MessageId);
        }
    }

    private sealed class SuspectRun(DateTimeOffset until)
    {
        internal DateTimeOffset _until { get; } = until;

        internal TaskCompletionSource _othersFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource _finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
