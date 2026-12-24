// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;

using Azure.Messaging.ServiceBus;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Azure Service Bus implementation of the messaging transport contract.</summary>
[MessagingTransportCapabilities(_statedCapabilities)]
public sealed class ServiceBusMessagingTransport :
    IMessagingOrderedTransport,
    IMessagingBatchTransport,
    IMessagingMessageSource,
    IAsyncDisposable,
    IMessagingTransport<ServiceBusMessagingTransport>
{
    internal const MessagingCapabilities _statedCapabilities =
        MessagingCapabilities.SendReceive
        | MessagingCapabilities.PubSub
        | MessagingCapabilities.ScheduledSend
        | MessagingCapabilities.OrderedDelivery;

    /// <summary>Gets the Service Bus standard-tier maximum complete payload size.</summary>
    public const long MaximumPayloadSizeBytes = 256 * 1024;
    static long IMessagingTransport<ServiceBusMessagingTransport>.MaximumPayloadLimitBytes =>
        MaximumPayloadSizeBytes;
    private const int _amqpPropertyOverheadBytes = 8;
    private const int _maximumDeadLetterReasonLength = 256;
    private const int _maximumDeadLetterDescriptionLength = 1_024;

    private readonly ServiceBusClient _client;
    private readonly IReadOnlyList<ServiceBusClient> _clients;
    private static readonly CreateMessageBatchOptions _batchOptions = new() { MaxSizeInBytes = MaximumPayloadSizeBytes };
    private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ServiceBusReceiver[]> _receivers = new(StringComparer.Ordinal);
    private readonly int _receiveChannels;
    private readonly int _maximumReceiveBatchSize;
    private readonly TimeSpan? _lockDuration;
    private readonly ConcurrentBag<ServiceBusOrderedSource> _orderedSources = [];
    private int _nextChannel;

    /// <summary>Creates the transport over an application-composed client.</summary>
    /// <param name="client">The Service Bus client owned by this transport.</param>
    /// <param name="maximumReceiveBatchSize">
    /// An optional hard cap on a single receive. Defaults to <see langword="null"/>: Service Bus
    /// imposes no cap of its own, and the processor host already limits every request to its
    /// prefetch budget, which is the concurrency limit times the prefetch multiplier. Leaving this
    /// unset therefore keeps batches proportional to the configured parallelism and lets them grow
    /// only as adaptive concurrency raises the limit. Set it to pin a smaller ceiling.
    /// </param>
    /// <param name="receiveChannels">The number of receivers (AMQP links) opened per entity. Defaults to one.</param>
    /// <param name="lockDuration">The entity's lock duration, or <see langword="null"/> when unknown.</param>
    /// <param name="additionalClients">
    /// Extra clients to spread receive channels over, for rates a single AMQP connection cannot
    /// carry. Every client passed here is owned and disposed by this transport.
    /// </param>
    public ServiceBusMessagingTransport(
        ServiceBusClient client,
        int? maximumReceiveBatchSize = null,
        int receiveChannels = 1,
        TimeSpan? lockDuration = null,
        IReadOnlyList<ServiceBusClient>? additionalClients = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        if (maximumReceiveBatchSize is { } cap)
            ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1, nameof(maximumReceiveBatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(receiveChannels, 1);
        if (lockDuration is { } duration)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero, nameof(lockDuration));

        _maximumReceiveBatchSize = maximumReceiveBatchSize ?? int.MaxValue;
        _receiveChannels = receiveChannels;
        _lockDuration = lockDuration;
        _clients = additionalClients is null or { Count: 0 }
            ? [client]
            : [client, .. additionalClients];
    }

    /// <inheritdoc />
    public MessagingCapabilities Capabilities => _statedCapabilities;

    /// <inheritdoc />
    public long MaximumPayloadBytes => MaximumPayloadSizeBytes;

    /// <summary>Maps a logical name to a Service Bus entity name.</summary>
    public static string ToNativeEntityName(string logicalName)
    {
        return MessagingEntityNameMapper.ToServiceBus(logicalName);
    }

    static long IMessagingTransport<ServiceBusMessagingTransport>.GetNativeHeaderSize(
        IReadOnlyDictionary<string, string> headers)
    {
        return _measureHeaders(headers);
    }

    /// <inheritdoc />
    public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers)
    {
        return _measureHeaders(headers);
    }

    private static long _measureHeaders(IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var size = 0L;
        checked
        {
            foreach (var pair in headers)
            {
                size += Encoding.UTF8.GetByteCount(pair.Key)
                    + Encoding.UTF8.GetByteCount(pair.Value)
                    + _amqpPropertyOverheadBytes;
            }

            // An ordered message carries these two values a second time, in its native fields.
            if (headers.TryGetValue(MessagingHeaders.OrderingKey, out var key))
            {
                size += Encoding.UTF8.GetByteCount(key)
                    + Encoding.UTF8.GetByteCount(headers.GetValueOrDefault(MessagingHeaders.MessageId, string.Empty))
                    + (2 * _amqpPropertyOverheadBytes);
            }
        }

        return size;
    }

    /// <inheritdoc />
    public async Task SendAsync(
        string queue,
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySequence<byte> payload,
        DateTimeOffset? dueTime,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        queue = ToNativeEntityName(queue);
        ArgumentNullException.ThrowIfNull(headers);
        _validateSize(headers, payload);

        var sender = _senders.GetOrAdd(
            queue,
            static (entity, client) => client.CreateSender(entity),
            _client);
        var message = _toNativeMessage(headers, payload);
        if (dueTime is { } scheduled)
            _ = await sender.ScheduleMessageAsync(message, scheduled, ctk).ConfigureAwait(false);
        else
            await sender.SendMessageAsync(message, ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PublishAsync(
        string topic,
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySequence<byte> payload,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        topic = ToNativeEntityName(topic);
        ArgumentNullException.ThrowIfNull(headers);
        _validateSize(headers, payload);

        var sender = _senders.GetOrAdd(
            topic,
            static (entity, client) => client.CreateSender(entity),
            _client);
        await sender.SendMessageAsync(_toNativeMessage(headers, payload), ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The envelopes go in order into <see cref="ServiceBusMessageBatch"/>es of at most <see cref="MaximumPayloadSizeBytes"/>.
    /// A scheduled envelope travels in the same batch with <see cref="ServiceBusMessage.ScheduledEnqueueTime"/> set.
    /// An envelope that does not fit an empty batch is sent on its own, in order.
    /// A batch holds one ordering key, because Service Bus can refuse a batch with several sessions. Different keys are
    /// sent at the same time.
    /// </remarks>
    public async Task<IReadOnlyList<TimeSpan>> SendBatchAsync(
        string destination,
        bool isTopic,
        IReadOnlyList<MessagingBatchEntry> messages,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(destination);
        ArgumentNullException.ThrowIfNull(messages);
        destination = ToNativeEntityName(destination);
        // Validate every envelope before the first call, so a bad one cannot follow already accepted batches.
        foreach (var entry in messages)
        {
            ArgumentNullException.ThrowIfNull(entry.Headers, nameof(messages));
            _validateSize(entry.Headers, entry.Payload);
        }

        var sender = _senders.GetOrAdd(
            destination,
            static (entity, client) => client.CreateSender(entity),
            _client);
        var durations = new TimeSpan[messages.Count];
        await Task.WhenAll(Enumerable.Range(0, messages.Count)
            .GroupBy(index => messages[index].Headers.GetValueOrDefault(MessagingHeaders.OrderingKey), StringComparer.Ordinal)
            .Select(async group => await _sendBatchesAsync(sender, messages, [.. group], durations, ctk).ConfigureAwait(false)))
            .ConfigureAwait(false);
        return durations;
    }

    /// <summary>Sends the messages at the given indexes in order, in as few batches as possible.</summary>
    private static async Task _sendBatchesAsync(
        ServiceBusSender sender,
        IReadOnlyList<MessagingBatchEntry> messages,
        int[] indexes,
        TimeSpan[] durations,
        CancellationToken ctk)
    {
        var start = 0;
        while (start < indexes.Length)
        {
            // Premium links allow messages far above the 1 MB batch limit; the standard-tier size keeps every batch valid.
            using var batch = await sender.CreateMessageBatchAsync(_batchOptions, ctk).ConfigureAwait(false);
            var end = start;
            while (end < indexes.Length && batch.TryAddMessage(_toNativeMessage(messages[indexes[end]])))
                end++;
            var stopwatch = Stopwatch.StartNew();
            if (end == start)
            {
                // The batch envelope adds overhead, so a message a single send accepts can miss an empty batch: send it alone.
                await sender.SendMessageAsync(_toNativeMessage(messages[indexes[start]]), ctk).ConfigureAwait(false);
                durations[indexes[start]] = stopwatch.Elapsed;
                start++;
                continue;
            }

            await sender.SendMessagesAsync(batch, ctk).ConfigureAwait(false);
            stopwatch.Stop();
            for (var i = start; i < end; i++)
                durations[indexes[i]] = stopwatch.Elapsed;
            start = end;
        }
    }

    /// <summary>Gets the hard cap on a single receive, or <see cref="int.MaxValue"/> when uncapped.</summary>
    /// <remarks>
    /// Service Bus imposes no server-side cap. An uncapped transport is the conservative choice, not
    /// the aggressive one: the host never asks for more than its prefetch budget, so the batch is
    /// bounded by the configured parallelism and grows only with the adaptive concurrency limit. A
    /// fixed cap here can only make batches smaller than the host is already prepared to drain.
    /// </remarks>
    public int MaximumReceiveBatchSize => _maximumReceiveBatchSize;

    /// <inheritdoc />
    public MessagingReceiverCapabilities ReceiverCapabilities => new(
        MaximumBatchSize: _maximumReceiveBatchSize,
        SupportsServerSideWait: true,
        SupportsLockRenewal: true,
        NativeLockDuration: _lockDuration);

    /// <inheritdoc />
    /// <remarks>
    /// The SDK holds the request open for <paramref name="maxWait"/> and returns an empty list when it
    /// elapses, so an idle queue costs one held-open request instead of a poll loop.
    /// </remarks>
    public async ValueTask<IReadOnlyList<IMessagingLockedDelivery>> ReceiveBatchAsync(
        string queue,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWait.Ticks, 0, nameof(maxWait));

        var entity = ToNativeEntityName(queue);
        var receiver = _receiver(entity);
        var requested = Math.Min(maxMessages, _maximumReceiveBatchSize);

        // Prefetch is 0, so the wait is the only thing keeping an idle receive from spinning; the SDK
        // rejects a non-positive window, and zero here means "ask once, do not wait".
        var wait = maxWait > TimeSpan.Zero ? maxWait : TimeSpan.FromMilliseconds(1);
        IReadOnlyList<ServiceBusReceivedMessage> messages;
        try
        {
            messages = await receiver.ReceiveMessagesAsync(requested, wait, ctk).ConfigureAwait(false);
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.ServiceBusy)
        {
            throw MessagingThrottledException._forEntity(entity, exception);
        }

        if (messages.Count == 0)
            return Array.Empty<IMessagingLockedDelivery>();

        var batch = new List<IMessagingLockedDelivery>(messages.Count);
        foreach (var message in messages)
            batch.Add(new ServiceBusLockedDelivery(receiver, message));

        return batch;
    }

    private ServiceBusReceiver _receiver(string queue)
    {
        var channels = _receivers.GetOrAdd(queue, _createReceivers);
        if (channels.Length == 1)
            return channels[0];

        // Round-robin over the links: each receiver holds its own credit, and Service Bus never hands
        // the same message to two links, so fan-out cannot double-deliver.
        var index = (uint)Interlocked.Increment(ref _nextChannel) % (uint)channels.Length;
        return channels[index];
    }

    private ServiceBusReceiver[] _createReceivers(string queue)
    {
        var options = new ServiceBusReceiverOptions
        {
            ReceiveMode = ServiceBusReceiveMode.PeekLock

            // PrefetchCount stays at its default of 0: the host's bounded buffer is the prefetch, and
            // unlike the AMQP one its locks are visible to the shared renewer.
        };
        var channels = new ServiceBusReceiver[_receiveChannels];
        for (var i = 0; i < channels.Length; i++)
            channels[i] = _clients[i % _clients.Count].CreateReceiver(queue, options);

        return channels;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The queue must have sessions. The source takes one message of each session at a time and closes the session after
    /// the settlement.
    /// </remarks>
    public IMessagingMessageSource CreateOrderedSource(string queue, TimeSpan maximumDeliveryDuration)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumDeliveryDuration, TimeSpan.Zero);

        var source = new ServiceBusOrderedSource(
            () => _clients[(int)((uint)Interlocked.Increment(ref _nextChannel) % (uint)_clients.Count)],
            ToNativeEntityName(queue),
            maximumDeliveryDuration,
            ReceiverCapabilities);
        _orderedSources.Add(source);
        return source;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var source in _orderedSources)
            await source.DisposeAsync().ConfigureAwait(false);
        _orderedSources.Clear();
        foreach (var channels in _receivers.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            foreach (var receiver in channels.Value)
                await receiver.DisposeAsync().ConfigureAwait(false);
        }

        _receivers.Clear();
        foreach (var sender in _senders.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            await sender.Value.DisposeAsync().ConfigureAwait(false);
        _senders.Clear();
        foreach (var client in _clients)
            await client.DisposeAsync().ConfigureAwait(false);
    }

    private static ServiceBusMessage _toNativeMessage(
        IReadOnlyDictionary<string, string> headers,
        in ReadOnlySequence<byte> payload)
    {
        var body = payload.IsSingleSegment
            ? BinaryData.FromBytes(payload.First)
            : BinaryData.FromBytes(payload.ToArray());
        var message = new ServiceBusMessage(body);
        foreach (var pair in headers)
            message.ApplicationProperties.Add(pair.Key, pair.Value);
        if (headers.TryGetValue(MessagingHeaders.OrderingKey, out var key))
        {
            message.SessionId = key;
            message.MessageId = headers.GetValueOrDefault(MessagingHeaders.MessageId);
        }

        return message;
    }

    private static ServiceBusMessage _toNativeMessage(in MessagingBatchEntry entry)
    {
        var message = _toNativeMessage(entry.Headers, entry.Payload);
        if (entry.DueTime is { } dueTime)
            message.ScheduledEnqueueTime = dueTime;
        return message;
    }

    private void _validateSize(
        IReadOnlyDictionary<string, string> headers,
        in ReadOnlySequence<byte> payload)
    {
        if (MeasureNativeHeaders(headers) + payload.Length > MaximumPayloadSizeBytes)
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                "The completed Service Bus message exceeds the 256 KB standard-tier limit.");
    }

    internal sealed class ServiceBusLockedDelivery : IMessagingLockedDelivery
    {
        private readonly ServiceBusReceiver _receiver;
        private readonly ServiceBusReceivedMessage _message;
        private readonly IReadOnlyDictionary<string, string> _headers;

        public ServiceBusLockedDelivery(
            ServiceBusReceiver receiver,
            ServiceBusReceivedMessage message)
        {
            _receiver = receiver;
            _message = message;
            _headers = new ReadOnlyDictionary<string, string>(
                message.ApplicationProperties.ToDictionary(
                    static pair => pair.Key,
                    static pair => Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                    StringComparer.Ordinal));
        }

        public IReadOnlyDictionary<string, string> Headers => _headers;

        public ReadOnlySequence<byte> Payload => new(_message.Body.ToMemory());

        public int DeliveryCount => _message.DeliveryCount;

        public string DeliveryId => _message.LockToken;

        public DateTimeOffset? LockedUntil => _message.LockedUntil;

        public async Task RenewLockAsync(CancellationToken ctk)
        {
            await _callAsync(
                token => _receiver.RenewMessageLockAsync(_message, token),
                ctk).ConfigureAwait(false);
        }

        public async Task CompleteAsync(CancellationToken ctk)
        {
            await _callAsync(
                token => _receiver.CompleteMessageAsync(_message, token),
                ctk).ConfigureAwait(false);
        }

        public async Task AbandonAsync(CancellationToken ctk)
        {
            await _callAsync(
                token => _receiver.AbandonMessageAsync(_message, cancellationToken: token),
                ctk).ConfigureAwait(false);
        }

        public async Task DeadLetterAsync(
            string reason,
            string description,
            CancellationToken ctk)
        {
            await _callAsync(
                token => _receiver.DeadLetterMessageAsync(
                    _message,
                    deadLetterReason: _bound(reason, _maximumDeadLetterReasonLength),
                    deadLetterErrorDescription: _bound(description, _maximumDeadLetterDescriptionLength),
                    cancellationToken: token),
                ctk).ConfigureAwait(false);
        }

        internal async Task _callAsync(Func<CancellationToken, Task> call, CancellationToken ctk)
        {
            try
            {
                await call(ctk).ConfigureAwait(false);
            }
            catch (ServiceBusException exception)
                when (exception.Reason is ServiceBusFailureReason.MessageLockLost
                    or ServiceBusFailureReason.SessionLockLost)
            {
                throw MessagingLockLostException._forDelivery(_message.LockToken, exception);
            }
            catch (ServiceBusException exception)
                when (exception.Reason == ServiceBusFailureReason.ServiceBusy)
            {
                throw MessagingThrottledException._forEntity(_receiver.EntityPath, exception);
            }
        }

        private static string _bound(string value, int maximumLength)
        {
            ArgumentNullException.ThrowIfNull(value);
            return value.Length <= maximumLength ? value : value[..maximumLength];
        }
    }
}
