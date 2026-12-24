// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.Concurrent;

using Ark.Tools.MediatorFramework.Messaging;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using NodaTime;
using NodaTime.Testing;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies that an ordered queue delivers the messages of one key one at a time and in order.</summary>
[TestClass]
public sealed class MessagingOrderedDeliveryTests
{
    private const string _queue = "orders";
    private static readonly TimeSpan _maximumDelivery = TimeSpan.FromMinutes(11);

    [TestMethod]
    public async Task ParallelWorkersKeepTheOrderOfEachKey()
    {
        const int keys = 20;
        const int messages = 1_000;
        var transport = new InMemoryMessagingTransport();
        // The first half waits in the queue before the host starts. The second half arrives while it runs.
        for (var index = 0; index < messages / 2; index++)
            await _sendAsync(transport, "key-" + (index % keys), index).ConfigureAwait(false);

        var handled = new ConcurrentDictionary<string, ConcurrentQueue<int>>(StringComparer.Ordinal);
        var running = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var overlaps = 0;
        var parallel = 0;
        var peak = 0;
        var host = _host(transport, 16, async (delivery, ctk) =>
        {
            var key = delivery.Headers[MessagingHeaders.OrderingKey];
            if (!running.TryAdd(key, 0))
                Interlocked.Increment(ref overlaps);
            var now = Interlocked.Increment(ref parallel);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)))
                Interlocked.CompareExchange(ref peak, now, seen);
            await Task.Delay(_number(delivery) % 5, ctk).ConfigureAwait(false);
            handled.GetOrAdd(key, static _ => new ConcurrentQueue<int>()).Enqueue(_number(delivery));
            Interlocked.Decrement(ref parallel);
            running.TryRemove(key, out _);
            await delivery.CompleteAsync(ctk).ConfigureAwait(false);
        });
        await using var __host = host.ConfigureAwait(false);
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        for (var index = messages / 2; index < messages; index++)
            await _sendAsync(transport, "key-" + (index % keys), index).ConfigureAwait(false);
        await _untilAsync(() => transport.GetPendingCount(_queue) == 0).ConfigureAwait(false);
        await host.StopAsync(CancellationToken.None).ConfigureAwait(false);

        overlaps.Should().Be(0);
        peak.Should().BeGreaterThan(1, "different keys run in parallel");
        handled.Should().HaveCount(keys);
        handled.Values.Sum(static numbers => numbers.Count).Should().Be(messages);
        handled.Values.Should().OnlyContain(static numbers => numbers.SequenceEqual(numbers.Order()));
    }

    [TestMethod]
    public async Task FailingHandlerHoldsOnlyItsKey()
    {
        var transport = new InMemoryMessagingTransport();
        transport.ConfigureRetry(_queue, 5, TimeSpan.FromMilliseconds(50));
        await _sendAsync(transport, "bad", 1).ConfigureAwait(false);
        await _sendAsync(transport, "bad", 2).ConfigureAwait(false);
        await _sendAsync(transport, "good", 3).ConfigureAwait(false);
        await _sendAsync(transport, "good", 4).ConfigureAwait(false);

        var settled = new ConcurrentQueue<int>();
        var host = _host(transport, 4, async (delivery, ctk) =>
        {
            var number = _number(delivery);
            if (number == 1 && delivery.DeliveryCount <= 2)
                throw new InvalidOperationException("The handler fails twice.");
            settled.Enqueue(number);
            await delivery.CompleteAsync(ctk).ConfigureAwait(false);
        });
        await using var __host = host.ConfigureAwait(false);
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        await _untilAsync(() => transport.GetPendingCount(_queue) == 0).ConfigureAwait(false);
        await host.StopAsync(CancellationToken.None).ConfigureAwait(false);

        settled.Should().Equal(3, 4, 1, 2);
    }

    [TestMethod]
    public async Task RetryDelayAndExpiredLockHoldTheKey()
    {
        var clock = new FakeClock(Instant.FromUtc(2026, 1, 1, 0, 0));
        var transport = new InMemoryMessagingTransport(clock, Duration.FromMinutes(1));
        transport.ConfigureRetry(_queue, 5, TimeSpan.FromSeconds(30));
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        await _sendAsync(transport, "a", 1).ConfigureAwait(false);
        await _sendAsync(transport, "a", 2).ConfigureAwait(false);

        var first = (await _receiveAsync(source).ConfigureAwait(false)).Should().ContainSingle().Subject;
        await first.AbandonAsync(CancellationToken.None).ConfigureAwait(false);
        await _sendAsync(transport, "b", 3).ConfigureAwait(false);
        (await _receiveAsync(source).ConfigureAwait(false)).Select(_number).Should().Equal(3);

        clock.Advance(Duration.FromSeconds(30));
        var retry = (await _receiveAsync(source).ConfigureAwait(false)).Should().ContainSingle().Subject;
        _number(retry).Should().Be(1);
        clock.Advance(Duration.FromSeconds(59));
        (await _receiveAsync(source).ConfigureAwait(false)).Select(_number).Should().Equal([3], "only the lock of key b expired");

        clock.Advance(Duration.FromSeconds(1));
        var expired = (await _receiveAsync(source).ConfigureAwait(false)).Should().ContainSingle().Subject;
        _number(expired).Should().Be(1);
        expired.DeliveryCount.Should().Be(3);
        await expired.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        (await _receiveAsync(source).ConfigureAwait(false)).Select(_number).Should().Equal(2);
        transport.GetPendingCount(_queue).Should().Be(2);
    }

    [TestMethod]
    [DataRow("reason")]
    [DataRow("maximum")]
    [DataRow("expired")]
    public async Task DeadLetterFreesTheKey(string cause)
    {
        var clock = new FakeClock(Instant.FromUtc(2026, 1, 1, 0, 0));
        var transport = new InMemoryMessagingTransport(clock, Duration.FromMinutes(1));
        transport.ConfigureRetry(_queue, 1, TimeSpan.Zero);
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        await _sendAsync(transport, "a", 1).ConfigureAwait(false);
        await _sendAsync(transport, "a", 2).ConfigureAwait(false);

        var first = (await _receiveAsync(source).ConfigureAwait(false)).Should().ContainSingle().Subject;
        if (cause == "reason")
            await first.DeadLetterAsync("reason", "description", CancellationToken.None).ConfigureAwait(false);
        else if (cause == "maximum")
            await first.AbandonAsync(CancellationToken.None).ConfigureAwait(false);
        else
            clock.Advance(Duration.FromMinutes(1));

        (await _receiveAsync(source).ConfigureAwait(false)).Select(_number).Should().Equal(2);
        transport.GetDeadLetters(_queue).Should().ContainSingle();
    }

    [TestMethod]
    public async Task PublishedAndScheduledMessagesJoinTheirKey()
    {
        var clock = new FakeClock(Instant.FromUtc(2026, 1, 1, 0, 0));
        var transport = new InMemoryMessagingTransport(clock, Duration.FromMinutes(1));
        await transport.EnsureSubscriptionAsync(
            new MessagingSubscriptionResource("topic", "subscription", _queue, 5, _queue),
            CancellationToken.None).ConfigureAwait(false);
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        await transport.SendAsync(
            _queue, _headers("a", 2), ReadOnlySequence<byte>.Empty, clock.GetCurrentInstant().ToDateTimeOffset().AddSeconds(1), CancellationToken.None)
            .ConfigureAwait(false);
        await transport.PublishAsync("topic", _headers("a", 1), ReadOnlySequence<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
        clock.Advance(Duration.FromSeconds(1));

        var first = (await _receiveAsync(source).ConfigureAwait(false)).Should().ContainSingle().Subject;
        _number(first).Should().Be(1);
        await first.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        (await _receiveAsync(source).ConfigureAwait(false)).Select(_number).Should().Equal(2);
    }

    [TestMethod]
    public async Task ShutdownAbandonsHeldKeys()
    {
        var transport = new InMemoryMessagingTransport();
        for (var index = 0; index < 6; index++)
            await _sendAsync(transport, "key-" + (index % 2), index).ConfigureAwait(false);
        var started = 0;
        var host = _host(
            transport,
            4,
            async (_, ctk) =>
            {
                Interlocked.Increment(ref started);
                await Task.Delay(Timeout.Infinite, ctk).ConfigureAwait(false);
            },
            TimeSpan.FromMilliseconds(50));
        await using var __host = host.ConfigureAwait(false);
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        await _untilAsync(() => Volatile.Read(ref started) == 2).ConfigureAwait(false);
        await host.StopAsync(CancellationToken.None).ConfigureAwait(false);

        started.Should().Be(2, "each key has one delivery in progress");
        transport.GetPendingCount(_queue).Should().Be(6);
        (await _receiveAsync(transport).ConfigureAwait(false)).Select(_number).Should().BeEquivalentTo([0, 1]);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task OrderedHostGrowsWithoutPrefetchWhenAllWorkersAreBusy(bool enoughKeys, bool grows)
    {
        var transport = new InMemoryMessagingTransport();
        for (var index = 0; index < 8; index++)
            await _sendAsync(transport, enoughKeys ? "key-" + index : "key", index).ConfigureAwait(false);
        var controller = new RecordingController();
        var host = new MessagingProcessorHost(
            transport.CreateOrderedSource(_queue, _maximumDelivery),
            _queue,
            static async (delivery, ctk) =>
            {
                await Task.Delay(250, ctk).ConfigureAwait(false);
                await delivery.CompleteAsync(ctk).ConfigureAwait(false);
            },
            new MessagingProcessingOptions
            {
                InitialConcurrency = 2,
                MaximumConcurrency = 8,
                PrefetchMultiplier = 4,
                ConcurrencyEvaluationInterval = TimeSpan.FromMilliseconds(100)
            },
            null,
            controller,
            null,
            null,
            ordered: true);
        await using var __host = host.ConfigureAwait(false);

        host.PrefetchBudget.Should().Be(2, "a delivery that waits in the buffer would already use an attempt");
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        await _untilAsync(() => transport.GetPendingCount(_queue) == 0 && controller._evaluations.Count >= 2).ConfigureAwait(false);
        await host.StopAsync(CancellationToken.None).ConfigureAwait(false);

        controller._evaluations.Take(2).Should().Equal([grows, grows], "the handlers take longer than one check");
        host.PrefetchBudget.Should().Be(grows ? 4 : 2);
    }

    [TestMethod]
    public async Task CompositionUsesTheOrderedSourceWithTheLongestDelivery()
    {
        var transport = new RecordingTransport();
        await using var provider = _compose(transport).BuildServiceProvider();

        provider.GetServices<IHostedService>().Should().Contain(static service => service is MessagingProcessorHost);

        transport._sources.Should().Equal((_queue, _maximumDelivery));
    }

    [TestMethod]
    public void CompositionRejectsATransportWithoutAnOrderedSource()
    {
        var act = static () => _compose(new HidingTransport());

        act.Should().Throw<MessagingCompositionException>()
            .Which.Diagnostic.Should().Be(MessagingCompositionDiagnostic.TransportHasNoOrderedSource);
    }

    private static ServiceCollection _compose(IMessagingTransport transport)
    {
        var network = new MessagingNetworkOptions(
            typeof(OrderedParticipant),
            new MessagingNetworkAttribute
            {
                Members = new[] { typeof(OrderedParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery,
                MaximumSchedulingDelay = TimeSpan.Zero,
                ResourceLifecycle = MessagingResourceLifecycle.External,
            });
        var services = new ServiceCollection();
        services.ConfigureArkMessaging(
            network,
            new Registry(network.NetworkIdentity),
            builder => builder.Receiver<OrderedParticipant>(receiver => receiver
                .UseTransport(transport)
                .UseInMemoryDataBus()));
        return services;
    }

    private static MessagingProcessorHost _host(
        InMemoryMessagingTransport transport,
        int workers,
        Func<IMessagingLockedDelivery, CancellationToken, Task> onDelivery,
        TimeSpan? shutdownTimeout = null)
    {
        return new MessagingProcessorHost(
            transport.CreateOrderedSource(_queue, _maximumDelivery),
            _queue,
            onDelivery,
            new MessagingProcessingOptions
            {
                InitialConcurrency = workers,
                MaximumConcurrency = workers,
                ShutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(10)
            },
            null,
            null,
            null,
            null,
            ordered: true);
    }

    private static Dictionary<string, string> _headers(string key, int number)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MessagingHeaders.OrderingKey] = key,
            ["number"] = number.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static async Task _sendAsync(InMemoryMessagingTransport transport, string key, int number)
    {
        await transport.SendAsync(_queue, _headers(key, number), ReadOnlySequence<byte>.Empty, null, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<IMessagingLockedDelivery>> _receiveAsync(IMessagingMessageSource source)
    {
        return await source.ReceiveBatchAsync(_queue, 10, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
    }

    private static int _number(IMessagingLockedDelivery delivery)
    {
        return int.Parse(delivery.Headers["number"], CultureInfo.InvariantCulture);
    }

    private static async Task _untilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
            await Task.Delay(5, timeout.Token).ConfigureAwait(false);
    }

    private sealed class RecordingController : IMessagingConcurrencyController
    {
        internal ConcurrentQueue<bool> _evaluations { get; } = new();

        public int Limit { get; private set; } = 2;

        public int Evaluate(bool bufferNonEmpty)
        {
            _evaluations.Enqueue(bufferNonEmpty);
            if (bufferNonEmpty && _evaluations.Count == 2)
                Limit = 4;
            return Limit;
        }

        public void ReportCompletion(TimeSpan handlerDuration)
        {
        }

        public void ReportSignal(MessagingConcurrencySignal signal)
        {
        }
    }

    private class HidingTransport : IMessagingTransport, IMessagingMessageSource
    {
        private protected InMemoryMessagingTransport _inner { get; } = new();

        public MessagingCapabilities Capabilities => _inner.Capabilities;

        public long MaximumPayloadBytes => _inner.MaximumPayloadBytes;

        public MessagingReceiverCapabilities ReceiverCapabilities => _inner.ReceiverCapabilities;

        public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers)
        {
            return _inner.MeasureNativeHeaders(headers);
        }

        public Task SendAsync(string queue, IReadOnlyDictionary<string, string> headers, ReadOnlySequence<byte> payload, DateTimeOffset? dueTime, CancellationToken ctk)
        {
            return _inner.SendAsync(queue, headers, payload, dueTime, ctk);
        }

        public Task PublishAsync(string topic, IReadOnlyDictionary<string, string> headers, ReadOnlySequence<byte> payload, CancellationToken ctk)
        {
            return _inner.PublishAsync(topic, headers, payload, ctk);
        }

        public ValueTask<IReadOnlyList<IMessagingLockedDelivery>> ReceiveBatchAsync(string queue, int maxMessages, TimeSpan maxWait, CancellationToken ctk)
        {
            return _inner.ReceiveBatchAsync(queue, maxMessages, maxWait, ctk);
        }
    }

    private sealed class RecordingTransport : HidingTransport, IMessagingOrderedTransport
    {
        internal List<(string Queue, TimeSpan MaximumDeliveryDuration)> _sources { get; } = [];

        public IMessagingMessageSource CreateOrderedSource(string queue, TimeSpan maximumDeliveryDuration)
        {
            _sources.Add((queue, maximumDeliveryDuration));
            return _inner.CreateOrderedSource(queue, maximumDeliveryDuration);
        }
    }

    private sealed class OrderedParticipant : IMessagingParticipant<OrderedParticipant>
    {
        public static MessagingParticipantDescriptor CreateDescriptor(
            MessagingNetworkOptions network,
            IMessagingContractRegistry registry)
        {
            return new MessagingParticipantDescriptor(
                typeof(OrderedParticipant),
                network,
                registry,
                _queue,
                new[] { SerializationProtocol.Json },
                new TwoLevelRetryPolicy(),
                CompressionAlgorithm.None,
                0,
                receives: true,
                static (_, _, _, _, _) => Task.CompletedTask,
                static (_, _, _, _, _, _) => Task.CompletedTask,
                [])
            {
                OrderedDelivery = true
            };
        }
    }

    private sealed class TwoLevelRetryPolicy : IMessagingRetryPolicy
    {
        public int MaximumDeliveryCount => 3;

        public bool SecondLevelRetriesEnabled => true;

        public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(5);

        public TimeSpan RetryDelay => TimeSpan.Zero;
    }

    private sealed class Registry(string networkIdentity) : IMessagingContractRegistry
    {
        public string NetworkIdentity { get; } = networkIdentity;

        public string GetDestination<T>() where T : class => _queue;

        public string GetProcessorIdentity<T>() where T : class => _queue;

        public string GetPublisherIdentity<T>() where T : class => _queue;

        public SerializationProtocol GetWireProtocol<T>() where T : class => SerializationProtocol.Json;

        public string GetLogicalName<T>() where T : class => "tests.order";
    }
}
