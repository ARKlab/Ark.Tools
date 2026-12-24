// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Transport-neutral native implementation of the restricted one-way bus.</summary>
public sealed class MessagingBus : IBus, IDisposable
{
    private const int _maximumHeaderCount = 32;
    private const int _maximumHeaderKeyBytes = 128;
    private const int _maximumHeaderValueBytes = 4096;
    // The limit of the Service Bus session id, the smallest of the supported transports.
    private const int _maximumOrderingKeyLength = 128;

    private readonly IMessagingTransport _transport;
    private readonly MessagingNetworkOptions _network;
    private readonly IMessagingContractRegistry _registry;
    private readonly IMessagingCodecRegistry _codecs;
    private readonly MessagingPayloadSender _payloadSender;
    private readonly bool _ordersMessages;
    private readonly string _participantIdentity;
    private readonly IMessagingPipelineProcessor? _pipelineProcessor;
    private readonly IReadOnlyList<Type> _outgoingStepTypes;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _disposed;

    /// <summary>Creates a native bus over a composed messaging transport.</summary>
    /// <remarks>
    /// Sends and publishes made while an <see cref="Ark.Tools.Outbox.OutboxScope"/> is open are staged in its
    /// application outbox instead of reaching the transport.
    /// </remarks>
    /// <param name="transport">The transport used for sends.</param>
    /// <param name="network">The resolved network options.</param>
    /// <param name="registry">The generated contract routing registry.</param>
    /// <param name="codecs">The installed serialization codecs.</param>
    /// <param name="payloadSender">The payload serialization and claim-check runtime.</param>
    /// <param name="participantIdentity">The identity of the sending participant.</param>
    /// <param name="pipelineProcessor">The outgoing pipeline processor.</param>
    /// <param name="outgoingStepTypes">Optional outgoing pipeline steps.</param>
    /// <param name="utcNow">The clock used for message and scheduled-send timestamps.</param>
    public MessagingBus(
        IMessagingTransport transport,
        MessagingNetworkOptions network,
        IMessagingContractRegistry registry,
        IMessagingCodecRegistry codecs,
        MessagingPayloadSender payloadSender,
        string participantIdentity,
        IMessagingPipelineProcessor? pipelineProcessor = null,
        IReadOnlyList<Type>? outgoingStepTypes = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(
            transport,
            network,
            registry,
            codecs,
            payloadSender,
            participantIdentity,
            pipelineProcessor,
            outgoingStepTypes,
            utcNow,
            MessagingOutboxMode.Enqueue)
    {
    }

    /// <summary>Creates a native bus; only a composed host, which checks the environment, selects the pass-through.</summary>
    internal MessagingBus(
        IMessagingTransport transport,
        MessagingNetworkOptions network,
        IMessagingContractRegistry registry,
        IMessagingCodecRegistry codecs,
        MessagingPayloadSender payloadSender,
        string participantIdentity,
        IMessagingPipelineProcessor? pipelineProcessor,
        IReadOnlyList<Type>? outgoingStepTypes,
        Func<DateTimeOffset>? utcNow,
        MessagingOutboxMode outboxMode)
    {
        ArgumentNullException.ThrowIfNull(transport);
        // The pass-through leaves the transport undecorated, so an open OutboxScope stages nothing.
        _transport = outboxMode == MessagingOutboxMode.DevelopmentPassthrough
            ? transport
            : new OutboxMessagingTransport(transport);
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
        _payloadSender = payloadSender ?? throw new ArgumentNullException(nameof(payloadSender));
        ArgumentException.ThrowIfNullOrEmpty(participantIdentity);
        if (string.Equals(participantIdentity, MessagingOutboxProcessor.Identity, StringComparison.Ordinal))
            throw new ArgumentException(
                "The participant identity 'outbox-processor' is reserved.",
                nameof(participantIdentity));
        if (!string.Equals(network.NetworkIdentity, registry.NetworkIdentity, StringComparison.Ordinal))
            throw new ArgumentException("The registry and network identities must match.", nameof(registry));

        _network.Validate(transport.Capabilities);
        _ordersMessages = network.Requires.HasFlag(MessagingCapabilities.OrderedDelivery);
        _participantIdentity = participantIdentity;
        _outboxMode = outboxMode;
        _pipelineProcessor = pipelineProcessor;
        _outgoingStepTypes = new ReadOnlyCollection<Type>(
            (outgoingStepTypes ?? Array.Empty<Type>()).ToArray());
        if (_outgoingStepTypes.Count != 0 && _pipelineProcessor is null)
        {
            throw new InvalidOperationException(
                "A pipeline processor is required when outgoing steps are configured.");
        }
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public async Task Send<T>(
        T message,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        await _sendCoreAsync(message, dueTime: null, additionalHeaders, "send", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task Defer<T>(
        T message,
        TimeSpan delay,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        _requireScheduledSend<T>();
        if (delay < TimeSpan.Zero || delay > _network.MaximumSchedulingDelay)
            throw new ArgumentOutOfRangeException(nameof(delay));

        var now = _utcNow();
        await _sendCoreAsync(message, now + delay, additionalHeaders, "defer", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task Defer<T>(
        T message,
        DateTimeOffset dueTime,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        _requireScheduledSend<T>();
        var now = _utcNow();
        if (dueTime < now)
            throw new ArgumentOutOfRangeException(nameof(dueTime), "The due time cannot be in the past.");
        if (dueTime - now > _network.MaximumSchedulingDelay)
            throw new ArgumentOutOfRangeException(nameof(dueTime));

        await _sendCoreAsync(message, dueTime, additionalHeaders, "defer", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task Publish<T>(
        T @event,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        _throwIfDisposed();
        ArgumentNullException.ThrowIfNull(@event);
        _requireNetworkCapability(MessagingCapabilities.PubSub);

        var publisher = _registry.GetPublisherIdentity<T>();
        if (!string.Equals(publisher, _participantIdentity, StringComparison.Ordinal))
            throw new NotSupportedException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Participant '{0}' does not publish contract '{1}'.",
                    _participantIdentity,
                    _registry.GetLogicalName<T>()));

        await _runOutgoingAsync(
            @event,
            _registry.GetDestination<T>(),
            additionalHeaders,
            publish: true,
            dueTime: null,
            cancellationToken: cancellationToken,
            operation: "publish").ConfigureAwait(false);
    }

    /// <summary>Whether sends made in an open outbox scope are staged or, in development, sent directly.</summary>
    internal MessagingOutboxMode _outboxMode { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    private async Task _sendCoreAsync<T>(
        T message,
        DateTimeOffset? dueTime,
        IReadOnlyDictionary<string, string>? additionalHeaders,
        string operation,
        CancellationToken cancellationToken)
        where T : class
    {
        _throwIfDisposed();
        ArgumentNullException.ThrowIfNull(message);
        _requireNetworkCapability(MessagingCapabilities.SendReceive);
        var queue = _registry.GetProcessorIdentity<T>();
        await _runOutgoingAsync(
            message,
            queue,
            additionalHeaders,
            publish: false,
            dueTime,
            cancellationToken: cancellationToken,
            operation: operation).ConfigureAwait(false);
    }

    private async Task _runOutgoingAsync<T>(
        T message,
        string destination,
        IReadOnlyDictionary<string, string>? additionalHeaders,
        bool publish,
        DateTimeOffset? dueTime,
        string operation,
        CancellationToken cancellationToken)
        where T : class
    {
        _throwIfDisposed();
        var headers = _createHeaders<T>(additionalHeaders);
        if (_ordersMessages)
            _addOrderingKey(message, headers);
        var context = new MessagingOutgoingContext(headers, destination);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            async Task _sendAsync()
            {
                var codec = _codecs.GetByProtocol(_registry.GetWireProtocol<T>());
                using var payload = await _payloadSender
                    .BuildOutgoingPayloadAsync(message, codec, _transport, context.Headers, cancellationToken)
                    .ConfigureAwait(false);
                _validateHeaders(context.Headers);
                // Without outgoing steps nothing can change the headers after the send, so the transport can read them directly.
                var transportHeaders = _outgoingStepTypes.Count == 0
                    ? new ReadOnlyDictionary<string, string>(headers)
                    : new ReadOnlyDictionary<string, string>(
                        new Dictionary<string, string>(context.Headers, StringComparer.Ordinal));
                if (publish)
                    await _transport.PublishAsync(
                        destination,
                        transportHeaders,
                        payload.Sequence,
                        cancellationToken)
                        .ConfigureAwait(false);
                else
                    await _transport.SendAsync(
                        destination,
                        transportHeaders,
                        payload.Sequence,
                        dueTime,
                        cancellationToken).ConfigureAwait(false);
            }

            if (_outgoingStepTypes.Count == 0)
                await _sendAsync().ConfigureAwait(false);
            else
                await _pipelineProcessor!
                    .ProcessOutgoingAsync(
                        _outgoingStepTypes,
                        context,
                        _ => _sendAsync(),
                        cancellationToken)
                    .ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            MessagingMetrics.RecordClientOperation(stopwatch.Elapsed, headers, operation, destination);
        }
    }

    private Dictionary<string, string> _createHeaders<T>(
        IReadOnlyDictionary<string, string>? additionalHeaders)
        where T : class
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageType] = _registry.GetLogicalName<T>(),
            [MessagingHeaders.MessageId] = Guid.NewGuid().ToString("N"),
            [MessagingHeaders.SentTime] = _utcNow().ToString("O", CultureInfo.InvariantCulture),
            [MessagingHeaders.Network] = _network.NetworkIdentity,
            [MessagingHeaders.SenderIdentity] = _participantIdentity,
        };

        if (additionalHeaders is null)
            return headers;

        foreach (var pair in additionalHeaders)
        {
            if (string.IsNullOrEmpty(pair.Key))
                throw new ArgumentException("Header names cannot be empty.", nameof(additionalHeaders));
            if (pair.Value is null)
                throw new ArgumentException("Header values cannot be null.", nameof(additionalHeaders));
            if (MessagingHeadersGuard.IsReserved(pair.Key))
                throw new ArgumentException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Header '{0}' is reserved and cannot be overridden.",
                        pair.Key),
                    nameof(additionalHeaders));
            headers[pair.Key] = pair.Value;
        }

        _validateHeaders(headers);
        return headers;
    }

    internal static void _validateHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        var count = 0;
        foreach (var pair in headers)
        {
            count++;
            if (Encoding.UTF8.GetByteCount(pair.Key) > _maximumHeaderKeyBytes
                || Encoding.UTF8.GetByteCount(pair.Value) > _maximumHeaderValueBytes)
                throw new ArgumentException("A messaging header exceeds its size limit.", nameof(headers));
        }

        if (count > _maximumHeaderCount)
            throw new ArgumentException("The messaging header count exceeds its size limit.", nameof(headers));
    }

    private void _requireScheduledSend<T>()
        where T : class
    {
        _throwIfDisposed();
        _requireNetworkCapability(MessagingCapabilities.ScheduledSend);
        // A delayed message is accepted now and delivered later, so it has no clear place in the order.
        if (_ordersMessages && _registry.HasOrderedDestination<T>())
            throw new NotSupportedException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Contract '{0}' cannot be deferred: participant '{1}' asks for ordered delivery.",
                    _registry.GetLogicalName<T>(),
                    _registry.GetProcessorIdentity<T>()));
    }

    private void _addOrderingKey<T>(T message, Dictionary<string, string> headers)
        where T : class
    {
        if (_registry.GetOrderingKey(message) is not { } key)
            return;

        // The message must not contain the key: it can identify an entity, and exceptions are logged.
        if (key.Length is 0 or > _maximumOrderingKeyLength || key.AsSpan().ContainsAnyExceptInRange('!', '~'))
            throw new ArgumentException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The ordering key of contract '{0}' must have 1 to {1} printable ASCII characters without spaces.",
                    _registry.GetLogicalName<T>(),
                    _maximumOrderingKeyLength),
                nameof(message));

        headers[MessagingHeaders.OrderingKey] = key;
    }

    private void _requireNetworkCapability(MessagingCapabilities capability)
    {
        if ((_network.Requires & capability) != capability)
            throw new NotSupportedException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Network '{0}' does not declare the '{1}' capability.",
                    _network.NetworkIdentity,
                    capability));
        if ((_transport.Capabilities & capability) != capability)
            throw new NotSupportedException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Transport does not declare the '{0}' capability.",
                    capability));
    }

    private void _throwIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
