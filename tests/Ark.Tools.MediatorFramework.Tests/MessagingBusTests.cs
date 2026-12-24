// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;

using NodaTime;
using NodaTime.Testing;

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies the restricted transport-neutral messaging bus.</summary>
[TestClass]
public sealed partial class MessagingBusTests
{
    [TestMethod]
    public async Task SendRoutesAndSerializesWithApplicationHeaders()
    {
        var clock = new FakeClock(Instant.FromUtc(2024, 1, 1, 0, 0));
        var transport = new InMemoryMessagingTransport(clock, Duration.FromMinutes(1));
        using var bus = _createBus(
            transport,
            MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub | MessagingCapabilities.ScheduledSend,
            clock);

        await bus.Send(
            new TestMessage { Value = "Ada" },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "books" }).ConfigureAwait(false);

        var delivery = await _receiveOnce(transport, "processor").ConfigureAwait(false);
        delivery.Headers[MessagingHeaders.MessageType].Should().Be("test_message");
        delivery.Headers[MessagingHeaders.SenderIdentity].Should().Be("sender");
        delivery.Headers["tenant"].Should().Be("books");
        var codec = new JsonMessagingCodec(new JsonSerializerOptions
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            TypeInfoResolver = TestJsonContext.Default
        });
        codec.Deserialize<TestMessage>(delivery.Payload).Value.Should().Be("Ada");
        await delivery.CompleteAsync(default).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PublishRoutesToPublisherTopicAndRejectsOtherParticipants()
    {
        var transport = new InMemoryMessagingTransport();
        await transport.EnsureSubscriptionAsync(
            new MessagingSubscriptionResource(
                "publisher-test_event",
                "subscription",
                "subscriber",
                1,
                "subscriber"),
            default).ConfigureAwait(false);
        using var bus = _createBus(
            transport,
            MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub,
            null,
            "publisher");

        await bus.Publish(new TestEvent { Value = "published" }).ConfigureAwait(false);

        var delivery = await _receiveOnce(transport, "subscriber").ConfigureAwait(false);
        delivery.Headers[MessagingHeaders.SenderIdentity].Should().Be("publisher");
        await delivery.CompleteAsync(default).ConfigureAwait(false);

        using var otherBus = _createBus(
            transport,
            MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub,
            null,
            "sender");
        Func<Task> action = () => otherBus.Publish(new TestEvent { Value = "rejected" });
        await action.Should().ThrowAsync<NotSupportedException>().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task DelayedSendRequiresCapabilityAndHonorsDueTime()
    {
        var clock = new FakeClock(Instant.FromUtc(2024, 1, 1, 0, 0));
        var transport = new InMemoryMessagingTransport(clock, Duration.FromMinutes(1));
        using var bus = _createBus(transport, MessagingCapabilities.SendReceive | MessagingCapabilities.ScheduledSend, clock);

        await bus.Defer(new TestMessage { Value = "scheduled" }, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        (await transport.ReceiveBatchAsync("processor", 1, TimeSpan.Zero, cts.Token).ConfigureAwait(false))
            .Should().BeEmpty();
        clock.Advance(Duration.FromMinutes(1));
        var scheduled = await transport.ReceiveOneAsync("processor", ctk: cts.Token).ConfigureAwait(false);
        await scheduled.CompleteAsync(default).ConfigureAwait(false);

        using var noSchedule = _createBus(transport, MessagingCapabilities.SendReceive, clock);
        Func<Task> action = () => noSchedule.Defer(new TestMessage(), TimeSpan.Zero, cancellationToken: cts.Token);
        await action.Should().ThrowAsync<NotSupportedException>().WithMessage("*ScheduledSend*")
            .ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ReservedHeadersAndUnwiredRoutesFailExplicitly()
    {
        var transport = new InMemoryMessagingTransport();
        using var bus = _createBus(transport, MessagingCapabilities.SendReceive);

        Func<Task> reserved = () => bus.Send(
            new TestMessage(),
            new Dictionary<string, string>(StringComparer.Ordinal) { [MessagingHeaders.Network] = "spoofed" });
        await reserved.Should().ThrowAsync<ArgumentException>().ConfigureAwait(false);

        Func<Task> unwired = () => bus.Send(new UnwiredMessage());
        await unwired.Should().ThrowAsync<MessagingContractNotInNetworkException>().ConfigureAwait(false);
    }

    [TestMethod]
    public void BusDoesNotExposeReceiveOrReplyOperations()
    {
        typeof(IBus).GetMethods().Select(static method => method.Name).Should()
            .BeEquivalentTo("Send", "Defer", "Defer", "Publish");
    }

    [TestMethod]
    public async Task SendUsesConfiguredPipelineProcessor()
    {
        var transport = new InMemoryMessagingTransport();
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var pipelineProcessor = new RecordingPipelineProcessor();
        var network = _createNetwork(MessagingCapabilities.SendReceive);
        using var bus = new MessagingBus(
            transport,
            network,
            new TestContractRegistry(network.NetworkIdentity),
            _createCodecRegistry(),
            new MessagingPayloadSender(new InMemoryMessagingDataBus(), network, CompressionAlgorithm.None, 0),
            "sender",
            pipelineProcessor,
            [typeof(RecordingOutgoingStep)]);

        await bus.Send(new TestMessage { Value = "Ada" }).ConfigureAwait(false);

        pipelineProcessor._invocations.Should().ContainSingle();
        var delivery = await _receiveOnce(transport, "processor").ConfigureAwait(false);
        delivery.Headers["processor"].Should().Be("executed");
        await delivery.CompleteAsync(default).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task OrderingKeyIsWrittenOnlyWhenTheNetworkRequiresOrder()
    {
        var transport = new InMemoryMessagingTransport();
        using var ordered = _createBus(transport, MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery);
        await ordered.Send(new TestMessage { Key = "order-1" }).ConfigureAwait(false);
        var delivery = await _receiveOnce(transport, "processor").ConfigureAwait(false);
        delivery.Headers[MessagingHeaders.OrderingKey].Should().Be("order-1");
        await delivery.CompleteAsync(default).ConfigureAwait(false);

        await ordered.Send(new TestMessage()).ConfigureAwait(false);
        delivery = await _receiveOnce(transport, "processor").ConfigureAwait(false);
        delivery.Headers.Should().NotContainKey(MessagingHeaders.OrderingKey, "the contract has no key");
        await delivery.CompleteAsync(default).ConfigureAwait(false);

        using var unordered = _createBus(transport, MessagingCapabilities.SendReceive);
        await unordered.Send(new TestMessage { Key = "order-1" }).ConfigureAwait(false);
        delivery = await _receiveOnce(transport, "processor").ConfigureAwait(false);
        delivery.Headers.Should().NotContainKey(MessagingHeaders.OrderingKey);
        await delivery.CompleteAsync(default).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("customer one")]
    [DataRow("customer\n")]
    [DataRow("città")]
    [DataRow("too-long")]
    public async Task InvalidOrderingKeyThrowsAtTheCallWithoutTheKey(string key)
    {
        if (key == "too-long")
            key = new string('x', 129);
        var transport = new InMemoryMessagingTransport();
        using var bus = _createBus(transport, MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery);

        var act = () => bus.Send(new TestMessage { Key = key });

        var exception = (await act.Should().ThrowAsync<ArgumentException>().ConfigureAwait(false)).Which;
        exception.Message.Should().StartWith("The ordering key of contract 'test_message' must have 1 to 128 printable ASCII characters without spaces.");
        if (key.Length > 0)
            exception.ToString().Should().NotContain(key);
        transport.GetPendingCount("processor").Should().Be(0);
        await bus.Send(new TestMessage { Key = new string('~', 128) }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task DeferToAnOrderedQueueThrows()
    {
        var transport = new InMemoryMessagingTransport();
        using var ordered = _createBus(
            transport,
            MessagingCapabilities.SendReceive | MessagingCapabilities.ScheduledSend | MessagingCapabilities.OrderedDelivery);

        var delay = () => ordered.Defer(new TestMessage { Key = "a" }, TimeSpan.FromSeconds(1));
        var due = () => ordered.Defer(new TestMessage { Key = "a" }, new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero));

        await delay.Should().ThrowAsync<NotSupportedException>().WithMessage("*'test_message'*'processor'*").ConfigureAwait(false);
        await due.Should().ThrowAsync<NotSupportedException>().ConfigureAwait(false);
        transport.GetPendingCount("processor").Should().Be(0);
    }

    private static MessagingBus _createBus(
        IMessagingTransport transport,
        MessagingCapabilities capabilities,
        FakeClock? clock = null,
        string participantIdentity = "sender")
    {
        var network = _createNetwork(capabilities);
        var dataBus = new InMemoryMessagingDataBus(
            clock ?? new FakeClock(Instant.FromUtc(2024, 1, 1, 0, 0)),
            Duration.FromHours(1));
        var codecRegistry = _createCodecRegistry();
        var registry = new TestContractRegistry(network.NetworkIdentity);
        return new MessagingBus(
            transport,
            network,
            registry,
            codecRegistry,
            new MessagingPayloadSender(dataBus, network, CompressionAlgorithm.None, 0),
            participantIdentity,
            utcNow: () => (clock ?? new FakeClock(Instant.FromUtc(2024, 1, 1, 0, 0)))
                .GetCurrentInstant().ToDateTimeOffset());
    }

    private static MessagingNetworkOptions _createNetwork(MessagingCapabilities capabilities)
    {
        return new MessagingNetworkOptions(
            typeof(MessagingBusTests),
            new MessagingNetworkAttribute
            {
                Requires = capabilities,
                MaximumSchedulingDelay = TimeSpan.FromDays(1)
            });
    }

    private static MessagingCodecRegistry _createCodecRegistry()
    {
        var codec = new JsonMessagingCodec(new JsonSerializerOptions
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            TypeInfoResolver = TestJsonContext.Default
        });
        return new MessagingCodecRegistry([codec]);
    }

    private sealed class TestContractRegistry : IMessagingContractRegistry
    {
        public TestContractRegistry(string networkIdentity)
        {
            NetworkIdentity = networkIdentity;
        }

        public string NetworkIdentity { get; }

        public string GetDestination<T>() where T : class
        {
            return typeof(T) == typeof(TestMessage)
                ? "processor"
                : typeof(T) == typeof(TestEvent)
                    ? "publisher-test_event"
                    : throw new MessagingContractNotInNetworkException(typeof(T), NetworkIdentity);
        }

        public string GetProcessorIdentity<T>() where T : class
        {
            return typeof(T) == typeof(TestMessage)
                ? "processor"
                : throw new MessagingContractNotInNetworkException(typeof(T), NetworkIdentity);
        }

        public string GetPublisherIdentity<T>() where T : class
        {
            return typeof(T) == typeof(TestEvent)
                ? "publisher"
                : throw new MessagingContractNotInNetworkException(typeof(T), NetworkIdentity);
        }

        public SerializationProtocol GetWireProtocol<T>() where T : class
        {
            return SerializationProtocol.Json;
        }

        public string GetLogicalName<T>() where T : class
        {
            return typeof(T) == typeof(TestMessage)
                ? "test_message"
                : typeof(T) == typeof(TestEvent)
                    ? "test_event"
                    : throw new MessagingContractNotInNetworkException(typeof(T), NetworkIdentity);
        }

        public string? GetOrderingKey<T>(T message) where T : class
        {
            return (message as TestMessage)?.Key;
        }

        public bool HasOrderedDestination<T>() where T : class
        {
            return typeof(T) == typeof(TestMessage);
        }
    }

    private static async Task<IMessagingLockedDelivery> _receiveOnce(
        IMessagingMessageSource source,
        string queue)
    {
        return await source.ReceiveOneAsync(queue).ConfigureAwait(false);
    }

    private sealed class TestMessage
    {
        [JsonIgnore]
        public string? Key { get; init; }

        public string Value { get; init; } = string.Empty;
    }

    private sealed class TestEvent
    {
        public string Value { get; init; } = string.Empty;
    }

    private sealed class UnwiredMessage
    {
    }

    private sealed class RecordingOutgoingStep : IMessagingOutgoingStep
    {
        public async Task ProcessAsync(
            MessagingOutgoingContext context,
            Func<Task> next,
            CancellationToken cancellationToken)
        {
            context.Headers["processor"] = "executed";
            await next().ConfigureAwait(false);
        }
    }

    private sealed class RecordingPipelineProcessor : IMessagingPipelineProcessor
    {
        internal List<IReadOnlyList<Type>> _invocations { get; } = [];

        public Task ProcessIncomingAsync(
            IReadOnlyList<Type> orderedStepTypes,
            MessagingIncomingContext context,
            Func<ICommandProcessor, IRequestProcessor, CancellationToken, Task> terminal,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public async Task ProcessOutgoingAsync(
            IReadOnlyList<Type> orderedStepTypes,
            MessagingOutgoingContext context,
            Func<CancellationToken, Task> terminal,
            CancellationToken cancellationToken)
        {
            _invocations.Add(orderedStepTypes);
            context.Headers["processor"] = "executed";
            await terminal(cancellationToken).ConfigureAwait(false);
        }
    }

    [JsonSerializable(typeof(TestMessage))]
    [JsonSerializable(typeof(TestEvent))]
    [JsonSourceGenerationOptions(
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true)]
    private sealed partial class TestJsonContext : JsonSerializerContext
    {
    }
}
