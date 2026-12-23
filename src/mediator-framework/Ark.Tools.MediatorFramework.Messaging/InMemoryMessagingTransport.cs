// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;

using NodaTime;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>First-class in-memory transport with scheduled delivery and PeekLock settlement.</summary>
[MessagingTransportCapabilities(_statedCapabilities)]
public sealed class InMemoryMessagingTransport :
    IMessagingOrderedTransport,
    IMessagingMessageSource,
    IMessagingTransportManagement,
    IMessagingTransport<InMemoryMessagingTransport>
{
    internal const MessagingCapabilities _statedCapabilities =
        MessagingCapabilities.SendReceive
        | MessagingCapabilities.PubSub
        | MessagingCapabilities.ScheduledSend
        | MessagingCapabilities.OrderedDelivery;

    /// <summary>Gets the default maximum complete payload size for in-memory messages.</summary>
    public const long DefaultMaximumPayloadSizeBytes = 32 * 1024;
    static long IMessagingTransport<InMemoryMessagingTransport>.MaximumPayloadLimitBytes =>
        DefaultMaximumPayloadSizeBytes;
    private const int _maximumDeadLetterReasonLength = 256;
    private const int _maximumDeadLetterDescriptionLength = 1_024;
    private const string _maximumDeliveryReason = "maximum-delivery-count";
    private const string _maximumDeliveryDescription = "The transport maximum delivery count was reached.";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, InMemoryQueue> _queues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, (string ForwardToQueue, string OwnerIdentity)>> _subscriptions =
        new(StringComparer.Ordinal);
    private readonly IClock _clock;
    private readonly Duration _lockDuration;
    private readonly long _maximumPayloadBytes;
    private long _scheduleSequence;

    /// <summary>Creates an in-memory transport using the system clock and one-minute locks.</summary>
    public InMemoryMessagingTransport()
        : this(SystemClock.Instance, Duration.FromMinutes(1), DefaultMaximumPayloadSizeBytes)
    {
    }

    /// <summary>Creates an in-memory transport with a lock duration and the system clock.</summary>
    /// <param name="lockDuration">The PeekLock duration.</param>
    public InMemoryMessagingTransport(Duration lockDuration)
        : this(SystemClock.Instance, lockDuration, DefaultMaximumPayloadSizeBytes)
    {
    }

    /// <summary>Creates an in-memory transport with a supplied clock and lock duration.</summary>
    /// <param name="clock">The clock used for scheduled delivery and lock expiry.</param>
    /// <param name="lockDuration">The PeekLock duration.</param>
    /// <param name="maximumPayloadBytes">The conservative maximum complete payload size.</param>
    public InMemoryMessagingTransport(
        IClock clock,
        Duration lockDuration,
        long maximumPayloadBytes = DefaultMaximumPayloadSizeBytes)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (lockDuration <= Duration.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockDuration), "The lock duration must be positive.");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumPayloadBytes, 0);

        _clock = clock;
        _lockDuration = lockDuration;
        _maximumPayloadBytes = maximumPayloadBytes;
    }

    /// <inheritdoc />
    public MessagingCapabilities Capabilities => _statedCapabilities;

    /// <inheritdoc />
    public long MaximumPayloadBytes => _maximumPayloadBytes;

    /// <summary>Maps a logical name to its in-memory entity name.</summary>
    public static string ToNativeEntityName(string logicalName)
    {
        return MessagingEntityNameMapper.ToInMemory(logicalName);
    }

    static long IMessagingTransport<InMemoryMessagingTransport>.GetNativeHeaderSize(
        IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var size = 0L;
        checked
        {
            foreach (var pair in headers)
                size += (long)System.Text.Encoding.UTF8.GetByteCount(pair.Key)
                    + System.Text.Encoding.UTF8.GetByteCount(pair.Value);
        }

        return size;
    }

    /// <summary>Configures the native retry limit and delay for a queue.</summary>
    /// <param name="queue">The queue name.</param>
    /// <param name="maximumDeliveryCount">The maximum native delivery count.</param>
    /// <param name="retryDelay">The delay before an abandoned delivery becomes visible.</param>
    public void ConfigureRetry(string queue, int maximumDeliveryCount, TimeSpan retryDelay)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDeliveryCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay.Ticks, TimeSpan.Zero.Ticks, nameof(retryDelay));

        lock (_gate)
        {
            var target = _getOrAddQueue(queue);
            target._maximumDeliveryCount = maximumDeliveryCount;
            target._retryDelay = retryDelay;
        }
    }

    /// <summary>Configures native retry behavior from a participant policy.</summary>
    /// <param name="queue">The participant queue name.</param>
    /// <param name="retryPolicy">The participant retry policy.</param>
    public void ConfigureRetry(string queue, IMessagingRetryPolicy retryPolicy)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        MessagingRetryPolicyValidation.Validate(retryPolicy);
        var maximumDeliveryCount = checked(
            retryPolicy.MaximumDeliveryCount
            * (retryPolicy.SecondLevelRetriesEnabled ? 2 : 1));
        ConfigureRetry(queue, maximumDeliveryCount, retryPolicy.RetryDelay);
    }

    /// <inheritdoc />
    public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var total = 0L;
        checked
        {
            foreach (var pair in headers)
                total += System.Text.Encoding.UTF8.GetByteCount(pair.Key)
                    + System.Text.Encoding.UTF8.GetByteCount(pair.Value);
        }

        return total;
    }

    /// <inheritdoc />
    public Task SendAsync(
        string queue,
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySequence<byte> payload,
        DateTimeOffset? dueTime,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentNullException.ThrowIfNull(headers);
        ctk.ThrowIfCancellationRequested();
        _validateSize(headers, payload);

        var envelope = InMemoryEnvelope._create(headers, payload);
        lock (_gate)
        {
            var target = _getOrAddQueue(queue);
            if (dueTime is { } due)
            {
                target._scheduled.Enqueue(
                    envelope,
                    (Instant.FromDateTimeOffset(due), _scheduleSequence++));
            }
            else
            {
                target._accept(envelope);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task PublishAsync(
        string topic,
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySequence<byte> payload,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentNullException.ThrowIfNull(headers);
        ctk.ThrowIfCancellationRequested();
        _validateSize(headers, payload);

        lock (_gate)
        {
            if (_subscriptions.TryGetValue(topic, out var subscriptions))
            {
                foreach (var subscription in subscriptions.Values)
                {
                    _getOrAddQueue(subscription.ForwardToQueue)._accept(
                        InMemoryEnvelope._create(headers, payload));
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Gets the default maximum batch size returned by a single receive.</summary>
    public const int DefaultMaximumBatchSize = 32;

    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(5);

    /// <inheritdoc />
    public MessagingReceiverCapabilities ReceiverCapabilities => new(
        MaximumBatchSize: DefaultMaximumBatchSize,
        SupportsServerSideWait: true,
        SupportsLockRenewal: true,
        NativeLockDuration: _lockDuration.ToTimeSpan());

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<IMessagingLockedDelivery>> ReceiveBatchAsync(
        string queue,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWait.Ticks, 0, nameof(maxWait));

        maxMessages = Math.Min(maxMessages, DefaultMaximumBatchSize);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            ctk.ThrowIfCancellationRequested();
            var batch = _tryDequeueBatch(queue, maxMessages);
            if (batch.Count > 0)
                return batch;

            var remaining = maxWait - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
                return Array.Empty<IMessagingLockedDelivery>();

            // ponytail: 5 ms polling instead of an arrival signal, so a fake clock advancing
            // scheduled deliveries still wakes the wait. Ceiling: up to 5 ms of extra latency
            // per empty receive; upgrade path is a per-queue arrival TaskCompletionSource
            // combined with a clock-driven timer.
            await Task.Delay(remaining < _pollInterval ? remaining : _pollInterval, ctk).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The queue is ordered from this call on, for each reader. A process that stops loses its in-memory messages, so
    /// the source does not use <paramref name="maximumDeliveryDuration"/>.
    /// </remarks>
    public IMessagingMessageSource CreateOrderedSource(string queue, TimeSpan maximumDeliveryDuration)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumDeliveryDuration, TimeSpan.Zero);
        lock (_gate)
            _getOrAddQueue(queue)._order();

        return this;
    }

    private List<IMessagingLockedDelivery> _tryDequeueBatch(string queue, int maxMessages)
    {
        var batch = new List<IMessagingLockedDelivery>(maxMessages);
        lock (_gate)
        {
            var target = _getOrAddQueue(queue);
            var now = _clock.GetCurrentInstant();
            target._promoteDue(now);
            target._expireLocks(now);
            while (batch.Count < maxMessages && target._visible.TryDequeue(out var envelope))
            {
                envelope._deliveryCount++;
                var lockId = Guid.NewGuid();
                var lockedUntil = now + _lockDuration;
                target._locked.Add(lockId, new InMemoryLock(envelope, lockedUntil));
                batch.Add(new InMemoryLockedDelivery(this, target, lockId, envelope, lockedUntil));
            }
        }

        return batch;
    }

    /// <summary>Gets a snapshot of dead letters collected for a queue.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The dead-letter entries in settlement order.</returns>
    public IReadOnlyList<InMemoryDeadLetter> GetDeadLetters(string queue)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        lock (_gate)
        {
            return _queues.TryGetValue(queue, out var target)
                ? new ReadOnlyCollection<InMemoryDeadLetter>(target._deadLetters.ToArray())
                : Array.Empty<InMemoryDeadLetter>();
        }
    }

    /// <summary>Gets the number of deliveries that are not yet settled for a queue.</summary>
    /// <remarks>Counts visible, scheduled, and locked deliveries. Dead letters are excluded.</remarks>
    /// <param name="queue">The queue name.</param>
    /// <returns>The pending delivery count, or zero when the queue does not exist.</returns>
    public int GetPendingCount(string queue)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        lock (_gate)
        {
            return _queues.TryGetValue(queue, out var target)
                ? target._visible.Count
                    + target._scheduled.Count
                    + target._locked.Count
                    + (target._waiting?.Values.Sum(static waiting => waiting.Count) ?? 0)
                : 0;
        }
    }

    /// <inheritdoc />
    public async Task EnsureQueueAsync(
        string queue,
        int maximumDeliveryCount,
        string ownerIdentity,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDeliveryCount, 1);
        ArgumentException.ThrowIfNullOrEmpty(ownerIdentity);
        ctk.ThrowIfCancellationRequested();
        lock (_gate)
            _getOrAddQueue(queue)._maximumDeliveryCount = maximumDeliveryCount;
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureQueueAsync(
        string queue,
        int maximumDeliveryCount,
        string ownerIdentity,
        bool ordered,
        CancellationToken ctk)
    {
        // The ordered source sets the order.
        await EnsureQueueAsync(queue, maximumDeliveryCount, ownerIdentity, ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureTopicAsync(
        MessagingTopicResource topic,
        string participantIdentity,
        bool orderedSubscriber,
        CancellationToken ctk)
    {
        ArgumentNullException.ThrowIfNull(topic);
        // A publish copies to the queues in order.
        await EnsureTopicAsync(topic.Name, topic.OwnerIdentity, ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureTopicAsync(
        string topic,
        string ownerIdentity,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentException.ThrowIfNullOrEmpty(ownerIdentity);
        ctk.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _subscriptions.TryAdd(
                topic,
                new Dictionary<string, (string ForwardToQueue, string OwnerIdentity)>(StringComparer.Ordinal));
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureSubscriptionAsync(
        MessagingSubscriptionResource subscription,
        CancellationToken ctk)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ctk.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var subscriptions = _subscriptions.TryGetValue(subscription.Topic, out var existing)
                ? existing
                : (_subscriptions[subscription.Topic] =
                    new Dictionary<string, (string ForwardToQueue, string OwnerIdentity)>(StringComparer.Ordinal));
            subscriptions[subscription.Name] = (
                subscription.ForwardToQueue,
                subscription.OwnerIdentity);
            _getOrAddQueue(subscription.ForwardToQueue)._maximumDeliveryCount =
                subscription.MaximumDeliveryCount;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MessagingTransportSubscription>> GetSubscriptionsAsync(
        string topic,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ctk.ThrowIfCancellationRequested();
        IReadOnlyList<MessagingTransportSubscription> result;
        lock (_gate)
        {
            result = _subscriptions.TryGetValue(topic, out var subscriptions)
                ? subscriptions.Select(static pair =>
                    new MessagingTransportSubscription(pair.Key, pair.Value.OwnerIdentity)).ToArray()
                : Array.Empty<MessagingTransportSubscription>();
        }

        return await Task.FromResult(result).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteSubscriptionAsync(
        string topic,
        string subscription,
        CancellationToken ctk)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentException.ThrowIfNullOrEmpty(subscription);
        ctk.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(topic, out var subscriptions))
                subscriptions.Remove(subscription);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private InMemoryQueue _getOrAddQueue(string name)
    {
        if (_queues.TryGetValue(name, out var queue))
            return queue;

        queue = new InMemoryQueue();
        _queues.Add(name, queue);
        return queue;
    }

    private void _validateSize(
        IReadOnlyDictionary<string, string> headers,
        in ReadOnlySequence<byte> payload)
    {
        if (checked(MeasureNativeHeaders(headers) + payload.Length) > _maximumPayloadBytes)
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                "The complete in-memory message exceeds the configured payload limit.");
    }

    private Task _settle(
        InMemoryQueue queue,
        Guid lockId,
        Settlement settlement,
        string? reason,
        string? description,
        CancellationToken ctk)
    {
        ctk.ThrowIfCancellationRequested();
        lock (_gate)
        {
            queue._expireLocks(_clock.GetCurrentInstant());
            if (!queue._locked.Remove(lockId, out var locked))
                throw new InvalidOperationException("The messaging delivery has already been settled or expired.");

            if (settlement == Settlement.Abandon
                && locked._envelope._deliveryCount >= queue._maximumDeliveryCount)
            {
                queue._deadLetter(locked._envelope, _maximumDeliveryReason, _maximumDeliveryDescription);
            }
            else if (settlement == Settlement.Abandon)
            {
                var now = _clock.GetCurrentInstant();
                var due = now
                    + Duration.FromTimeSpan(queue._retryDelay);
                if (due <= now)
                    queue._visible.Enqueue(locked._envelope);
                else
                    queue._scheduled.Enqueue(
                        locked._envelope,
                        (due, _scheduleSequence++));
            }
            else if (settlement == Settlement.DeadLetter)
            {
                queue._deadLetter(locked._envelope, reason!, description!);
            }
            else
            {
                queue._releaseKey(locked._envelope);
            }
        }

        return Task.CompletedTask;
    }

    private Task<Instant> _renew(InMemoryQueue queue, Guid lockId, CancellationToken ctk)
    {
        ctk.ThrowIfCancellationRequested();
        lock (_gate)
        {
            queue._expireLocks(_clock.GetCurrentInstant());
            if (!queue._locked.TryGetValue(lockId, out var locked))
                throw new InvalidOperationException("The messaging delivery has already been settled or expired.");
            locked._lockedUntil = _clock.GetCurrentInstant() + _lockDuration;
            return Task.FromResult(locked._lockedUntil);
        }
    }

    private sealed class InMemoryQueue
    {
        internal Queue<InMemoryEnvelope> _visible { get; } = new();
        internal PriorityQueue<InMemoryEnvelope, (Instant Due, long Sequence)> _scheduled { get; } = new();
        internal Dictionary<Guid, InMemoryLock> _locked { get; } = [];
        internal List<InMemoryDeadLetter> _deadLetters { get; } = [];
        internal int _maximumDeliveryCount { get; set; } = int.MaxValue;
        internal TimeSpan _retryDelay { get; set; }

        /// <summary>
        /// For an ordered queue, the messages behind the first message of each key. Only that first message is in
        /// <see cref="_visible"/>, <see cref="_scheduled"/> or <see cref="_locked"/>, so a retry keeps its place.
        /// </summary>
        internal Dictionary<string, Queue<InMemoryEnvelope>>? _waiting { get; private set; }

        internal void _order()
        {
            if (_waiting is not null)
                return;

            _waiting = new Dictionary<string, Queue<InMemoryEnvelope>>(StringComparer.Ordinal);
            for (var count = _visible.Count; count > 0; count--)
                _accept(_visible.Dequeue());
        }

        internal void _accept(InMemoryEnvelope envelope)
        {
            if (_waiting is null)
            {
                _visible.Enqueue(envelope);
            }
            else if (_waiting.TryGetValue(envelope._orderingKey, out var waiting))
            {
                waiting.Enqueue(envelope);
            }
            else
            {
                _waiting.Add(envelope._orderingKey, new Queue<InMemoryEnvelope>());
                _visible.Enqueue(envelope);
            }
        }

        internal void _releaseKey(InMemoryEnvelope envelope)
        {
            if (_waiting is null || !_waiting.TryGetValue(envelope._orderingKey, out var waiting))
                return;

            if (waiting.TryDequeue(out var next))
                _visible.Enqueue(next);
            else
                _waiting.Remove(envelope._orderingKey);
        }

        internal void _promoteDue(Instant now)
        {
            while (_scheduled.TryPeek(out _, out var priority) && priority.Due <= now)
            {
                // A retry already is the first of its key. A scheduled send joins the end of its key.
                var envelope = _scheduled.Dequeue();
                if (envelope._deliveryCount > 0)
                    _visible.Enqueue(envelope);
                else
                    _accept(envelope);
            }
        }

        internal void _expireLocks(Instant now)
        {
            foreach (var pair in _locked.ToArray())
            {
                if (pair.Value._lockedUntil > now)
                    continue;

                _locked.Remove(pair.Key);
                if (pair.Value._envelope._deliveryCount >= _maximumDeliveryCount)
                {
                    _deadLetter(pair.Value._envelope, _maximumDeliveryReason, _maximumDeliveryDescription);
                }
                else
                {
                    _visible.Enqueue(pair.Value._envelope);
                }
            }
        }

        internal void _deadLetter(InMemoryEnvelope envelope, string reason, string description)
        {
            _deadLetters.Add(new InMemoryDeadLetter(
                envelope._headers,
                envelope._payload,
                envelope._deliveryCount,
                reason,
                description));
            _releaseKey(envelope);
        }
    }

    private sealed class InMemoryEnvelope
    {
        private InMemoryEnvelope(IReadOnlyDictionary<string, string> headers, ReadOnlySequence<byte> payload)
        {
            _headers = headers;
            _payload = payload;
        }

        internal IReadOnlyDictionary<string, string> _headers { get; }
        internal ReadOnlySequence<byte> _payload { get; }
        internal int _deliveryCount { get; set; }
        internal string _orderingKey => _headers.GetValueOrDefault(MessagingHeaders.OrderingKey, string.Empty);

        internal static InMemoryEnvelope _create(
            IReadOnlyDictionary<string, string> headers,
            in ReadOnlySequence<byte> payload)
        {
            var headerCopy = new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(headers, StringComparer.Ordinal));
            return new InMemoryEnvelope(headerCopy, new ReadOnlySequence<byte>(payload.ToArray()));
        }
    }

    private sealed class InMemoryLock
    {
        internal InMemoryLock(InMemoryEnvelope envelope, Instant lockedUntil)
        {
            _envelope = envelope;
            _lockedUntil = lockedUntil;
        }

        internal InMemoryEnvelope _envelope { get; }
        internal Instant _lockedUntil { get; set; }
    }

    private enum Settlement
    {
        Complete,
        Abandon,
        DeadLetter
    }

    private sealed class InMemoryLockedDelivery : IMessagingLockedDelivery
    {
        private readonly InMemoryMessagingTransport _transport;
        private readonly InMemoryQueue _queue;
        private readonly Guid _lockId;
        private readonly InMemoryEnvelope _envelope;

        internal InMemoryLockedDelivery(
            InMemoryMessagingTransport transport,
            InMemoryQueue queue,
            Guid lockId,
            InMemoryEnvelope envelope,
            Instant lockedUntil)
        {
            _transport = transport;
            _queue = queue;
            _lockId = lockId;
            _envelope = envelope;
            LockedUntil = lockedUntil.ToDateTimeOffset();
        }

        public string DeliveryId => _lockId.ToString("N", CultureInfo.InvariantCulture);

        public DateTimeOffset? LockedUntil { get; private set; }

        public IReadOnlyDictionary<string, string> Headers => _envelope._headers;

        public ReadOnlySequence<byte> Payload => _envelope._payload;

        public int DeliveryCount => _envelope._deliveryCount;

        public Task CompleteAsync(CancellationToken ctk)
        {
            return _transport._settle(_queue, _lockId, Settlement.Complete, null, null, ctk);
        }

        public async Task RenewLockAsync(CancellationToken ctk)
        {
            var lockedUntil = await _transport._renew(_queue, _lockId, ctk).ConfigureAwait(false);
            LockedUntil = lockedUntil.ToDateTimeOffset();
        }

        public Task AbandonAsync(CancellationToken ctk)
        {
            return _transport._settle(_queue, _lockId, Settlement.Abandon, null, null, ctk);
        }

        public Task DeadLetterAsync(string reason, string description, CancellationToken ctk)
        {
            ArgumentException.ThrowIfNullOrEmpty(reason);
            ArgumentNullException.ThrowIfNull(description);
            if (reason.Length > _maximumDeadLetterReasonLength)
                throw new ArgumentException("The dead-letter reason is too long.", nameof(reason));
            if (description.Length > _maximumDeadLetterDescriptionLength)
                throw new ArgumentException("The dead-letter description is too long.", nameof(description));

            return _transport._settle(_queue, _lockId, Settlement.DeadLetter, reason, description, ctk);
        }

    }
}

/// <summary>A dead-letter entry collected by <see cref="InMemoryMessagingTransport"/>.</summary>
public sealed class InMemoryDeadLetter
{
    internal InMemoryDeadLetter(
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySequence<byte> payload,
        int deliveryCount,
        string reason,
        string description)
    {
        Headers = headers;
        Payload = payload;
        DeliveryCount = deliveryCount;
        Reason = reason;
        Description = description;
    }

    /// <summary>Gets the dead-letter headers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Gets the dead-letter payload.</summary>
    public ReadOnlySequence<byte> Payload { get; }

    /// <summary>Gets the delivery count at dead-letter settlement.</summary>
    public int DeliveryCount { get; }

    /// <summary>Gets the dead-letter reason.</summary>
    public string Reason { get; }

    /// <summary>Gets the dead-letter description.</summary>
    public string Description { get; }
}
