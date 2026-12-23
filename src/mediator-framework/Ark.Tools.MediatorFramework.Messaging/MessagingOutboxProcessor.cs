// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;

using Ark.Tools.Outbox;

using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Drains validated native messaging envelopes from an Ark outbox.</summary>
public sealed class MessagingOutboxProcessor : OutboxProcessorBase, IHostedService, IAsyncDisposable
{
    /// <summary>Reserved identity of the native messaging outbox processor.</summary>
    public const string Identity = "outbox-processor";

    private readonly IOutboxAsyncContextFactory _contextFactory;
    private readonly IMessagingTransport _transport;
    private readonly bool _ordered;
    private CancellationTokenSource? _stopping;
    private Task? _loop;
    private int _disposed;

    /// <summary>Creates a native messaging outbox processor.</summary>
    /// <param name="contextFactory">The durable outbox context factory.</param>
    /// <param name="transport">The transport that accepts persisted envelopes.</param>
    /// <param name="batchSize">The maximum number of messages processed per poll.</param>
    public MessagingOutboxProcessor(
        IOutboxAsyncContextFactory contextFactory,
        IMessagingTransport transport,
        int batchSize = 10)
        : this(contextFactory, transport, batchSize, ordered: false)
    {
    }

    internal MessagingOutboxProcessor(
        IOutboxAsyncContextFactory contextFactory,
        IMessagingTransport transport,
        int batchSize,
        bool ordered)
        : base(batchSize, ordered)
    {
        _ordered = ordered;
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_loop is not null)
            throw new InvalidOperationException("The messaging outbox processor has already started.");

        _stopping = new CancellationTokenSource();
        _loop = Task.Run(() => ProcessLoopAsync(_stopping.Token), CancellationToken.None);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopping is null || _loop is null)
            return;

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Idempotent: the processor is registered as itself and as a hosted service, so a provider disposes it twice.
        // Assumes disposal is sequential and never concurrent with StartAsync/StopAsync, as hosts and providers call them.
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _stopping is null)
            return;

        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }
        _stopping.Dispose();
    }

    /// <inheritdoc />
    protected override async ValueTask<IOutboxContextCore> CreateContextAsync(CancellationToken ctk)
    {
        return await _contextFactory.CreateAsync(ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask CommitContextAsync(IOutboxContextCore context, CancellationToken ctk)
    {
        await ((IOutboxAsyncContext)context).CommitAsync(ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeContextAsync(IOutboxContextCore context)
    {
        await ((IOutboxAsyncContext)context).DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ProcessMessagesAsync(
        IReadOnlyList<OutboxMessage> messages,
        CancellationToken ctk)
    {
        var sends = new List<PendingSend>(messages.Count);
        foreach (var message in messages)
        {
            var body = message.Body
                ?? throw new InvalidOperationException("A native messaging outbox message has no body.");
            var persistedHeaders = message.Headers
                ?? throw new InvalidOperationException("A native messaging outbox message has no headers.");
            var headers = new Dictionary<string, string>(persistedHeaders, StringComparer.Ordinal);
            // Several processors can run without the lock, and one of them could send this message before an older one.
            if (!_ordered && headers.ContainsKey(MessagingHeaders.OrderingKey))
            {
                throw new InvalidOperationException(
                    "An outbox message has an ordering key, and this processor does not keep the order. Register the processor with AddArkMessagingOutboxProcessor<TNetwork> for the network that requires ordered delivery.");
            }

            var destinationKind = _takeRequired(headers, MessagingHeaders.OutboxDestinationKind);
            var destination = _takeRequired(headers, MessagingHeaders.OutboxDestination);
            var dueTimeValue = _takeOptional(headers, MessagingHeaders.OutboxDueTime);
            var dueTime = dueTimeValue is null
                ? (DateTimeOffset?)null
                : DateTimeOffset.ParseExact(
                    dueTimeValue,
                    "O",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind);
            // Reject bad headers before any destination is sent, so a retry cannot duplicate accepted sends.
            var isTopic = string.Equals(destinationKind, "topic", StringComparison.Ordinal);
            if (!isTopic && !string.Equals(destinationKind, "queue", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Native messaging outbox destination kind '{0}' is invalid.",
                        destinationKind));
            }

            if (isTopic && dueTime is not null)
                throw new InvalidOperationException("Published outbox messages cannot have a due time.");
            var readOnlyHeaders = new ReadOnlyDictionary<string, string>(headers);
            var payload = new ReadOnlySequence<byte>(body);
            var operation = isTopic
                ? "publish"
                : dueTime is not null
                    ? "defer"
                    : "send";
            sends.Add(new PendingSend(destinationKind, destination, readOnlyHeaders, payload, dueTime, operation));
        }

        // Service Bus has no cross-entity ordering: entities are sent concurrently, each one strictly in peek order.
        // On the first failure the remaining sends are cancelled and that failure surfaces, so nothing is committed.
        var destinations = sends.GroupBy(static send => (send.DestinationKind, send.Destination)).ToList();
        await Parallel.ForEachAsync(
            destinations,
            new ParallelOptions { MaxDegreeOfParallelism = destinations.Count, CancellationToken = ctk },
            async (destinationSends, token) =>
            {
                if (_transport is IMessagingBatchTransport batchTransport)
                {
                    await _sendBatchAsync(batchTransport, destinationSends.ToList(), token).ConfigureAwait(false);
                    return;
                }

                foreach (var send in destinationSends)
                {
                    await _sendAsync(send, token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
    }

    private static async Task _sendBatchAsync(
        IMessagingBatchTransport transport,
        List<PendingSend> sends,
        CancellationToken ctk)
    {
        var first = sends[0];
        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<TimeSpan>? durations = null;
        try
        {
            durations = await transport.SendBatchAsync(
                first.Destination,
                string.Equals(first.DestinationKind, "topic", StringComparison.Ordinal),
                sends.Select(static send => new MessagingBatchEntry(send.Headers, send.Payload, send.DueTime)).ToList(),
                ctk).ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            // One entry per message keeps dashboards counting messages; a failed batch records its elapsed time.
            for (var i = 0; i < sends.Count; i++)
            {
                MessagingMetrics.RecordClientOperation(
                    durations is not null && i < durations.Count ? durations[i] : stopwatch.Elapsed,
                    sends[i].Headers,
                    sends[i].Operation,
                    sends[i].Destination);
            }
        }
    }

    private async Task _sendAsync(PendingSend send, CancellationToken ctk)
    {
        var (destinationKind, destination, readOnlyHeaders, payload, dueTime, operation) = send;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            if (string.Equals(destinationKind, "queue", StringComparison.Ordinal))
            {
                await _transport.SendAsync(
                    destination,
                    readOnlyHeaders,
                    payload,
                    dueTime,
                    ctk).ConfigureAwait(false);
            }
            else
            {
                await _transport.PublishAsync(
                    destination,
                    readOnlyHeaders,
                    payload,
                    ctk).ConfigureAwait(false);
            }
        }
        finally
        {
            stopwatch.Stop();
            MessagingMetrics.RecordClientOperation(
                stopwatch.Elapsed,
                readOnlyHeaders,
                operation,
                destination);
        }
    }

    private static string _takeRequired(IDictionary<string, string> headers, string name)
    {
        if (!headers.Remove(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Native messaging outbox header '{0}' is missing.",
                    name));
        }

        return value;
    }

    private static string? _takeOptional(IDictionary<string, string> headers, string name)
    {
        return headers.Remove(name, out var value) ? value : null;
    }

    private sealed record PendingSend(
        string DestinationKind,
        string Destination,
        IReadOnlyDictionary<string, string> Headers,
        ReadOnlySequence<byte> Payload,
        DateTimeOffset? DueTime,
        string Operation);
}
