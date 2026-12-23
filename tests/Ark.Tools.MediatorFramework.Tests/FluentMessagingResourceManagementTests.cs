// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using AwesomeAssertions;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies resource provisioning and transport ownership of fluent native messaging hosts.</summary>
[TestClass]
public sealed class FluentMessagingResourceManagementTests
{
    private const string _printedTopic = TestPublisher.Identity + "-tests.printed";
    private const string _loopedTopic = TestLoopback.Identity + "-tests.looped";
    private const string _serviceBusConnection = "Endpoint=sb://ownership.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=test";

    /// <summary>The Service Bus transport that <c>UseServiceBus</c> creates is disposed, with its client, by the provider.</summary>
    [TestMethod]
    public async Task ServiceBusTransportCreatedByTheBuilderIsDisposedWithTheProvider()
    {
#pragma warning disable CA2000 // The composition owns the client; disposing it is the behavior under test.
        var client = new ServiceBusClient(_serviceBusConnection);
#pragma warning restore CA2000

        await _resolveTransportAndDisposeAsync(transport => transport.UseServiceBus(client)).ConfigureAwait(false);

        client.IsClosed.Should().BeTrue();
    }

    /// <summary>A transport the caller supplies stays owned by the caller.</summary>
    [TestMethod]
    public async Task SuppliedTransportIsNotDisposedWithTheProvider()
    {
        await using var client = new ServiceBusClient(_serviceBusConnection);
        await using var supplied = new ServiceBusMessagingTransport(client);

        await _resolveTransportAndDisposeAsync(transport => transport.Use(supplied)).ConfigureAwait(false);

        client.IsClosed.Should().BeFalse();
    }

    /// <summary>A publisher over a transport without management cannot be composed under CreateIfMissing.</summary>
    [TestMethod]
    public void PublisherWithoutManagementSeamFailsComposition()
    {
        var services = new ServiceCollection();

        var act = () => services.ConfigureArkMessaging<TestNetwork>(static b => b.Producer<TestPublisher>(static p => p
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()));

        act.Should().Throw<InvalidOperationException>().WithMessage("*resource lifecycle management*");
    }

    /// <summary>A producer composed without <c>UseOutbox</c> stages the sends made in an outbox scope.</summary>
    [TestMethod]
    public async Task ProducerWithoutOutboxStagesInScope()
    {
        await using var provider = _composeInMemoryProducer(static _ => { });

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.Enqueue);
    }

    /// <summary>Each outbox choice of the fluent builder reaches the composed bus.</summary>
    /// <param name="choice">The outbox call made on the builder.</param>
    /// <param name="passthrough">Whether the bus is expected to use the development pass-through.</param>
    [TestMethod]
    [DataRow("UseOutbox", false)]
    [DataRow("UseEnqueue", false)]
    [DataRow("UseProcessor", false)]
    [DataRow("UseDevelopmentPassthrough", true)]
    public async Task ProducerOutboxChoiceReachesTheBus(string choice, bool passthrough)
    {
        var expected = passthrough ? MessagingOutboxMode.DevelopmentPassthrough : MessagingOutboxMode.Enqueue;
        var factory = new Ark.Tools.Outbox.InMemoryOutboxContextFactory();
        await using var provider = _composeInMemoryProducer(p => _ = choice switch
        {
            "UseOutbox" => p.UseOutbox(),
            "UseEnqueue" => p.UseOutbox(static outbox => outbox.UseEnqueue()),
            "UseProcessor" => p.UseOutbox(outbox => outbox.UseProcessor(factory)),
            _ => p.UseOutbox(static outbox => outbox.UseDevelopmentPassthrough()),
        });

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(expected);
    }

    /// <summary>The outbox processor of the fluent builder keeps the order when the network requires it.</summary>
    [TestMethod]
    public async Task OutboxProcessorOfAnOrderedNetworkSendsKeyedMessages()
    {
        var network = new MessagingNetworkOptions(
            typeof(TestNetwork),
            new MessagingNetworkAttribute
            {
                Members = new[] { typeof(TestPublisher) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub | MessagingCapabilities.OrderedDelivery,
                MaximumSchedulingDelay = TimeSpan.Zero,
                ResourceLifecycle = MessagingResourceLifecycle.External,
            });
        var factory = new Ark.Tools.Outbox.InMemoryOutboxContextFactory();
        var context = await factory.CreateAsync().ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            await context.SendAsync([new Ark.Tools.Outbox.OutboxMessage
            {
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MessagingHeaders.OutboxDestinationKind] = "queue",
                    [MessagingHeaders.OutboxDestination] = "orders",
                    [MessagingHeaders.OrderingKey] = "key",
                },
                Body = [],
            }]).ConfigureAwait(false);
            await context.CommitAsync().ConfigureAwait(false);
        }

        var transport = new NonManagingTransport();
        var services = new ServiceCollection();
        services.ConfigureArkMessaging(
            network,
            new TestRegistry(network.NetworkIdentity),
            b => b.Producer<TestPublisher>(p => p
                .UseTransport(transport)
                .UseInMemoryDataBus()
                .UseOutbox(factory)));
        var provider = services.BuildServiceProvider();
        await using var __provider = provider.ConfigureAwait(false);
        var processor = provider.GetRequiredService<MessagingOutboxProcessor>();
        await processor.StartAsync(CancellationToken.None).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (transport.GetPendingCount("orders") == 0)
            await Task.Delay(10, timeout.Token).ConfigureAwait(false);
        await processor.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The pass-through is one outbox choice, so a second one is rejected.</summary>
    [TestMethod]
    public void PassthroughCannotFollowAnotherOutbox()
    {
        var services = new ServiceCollection();

        var act = () => services.ConfigureArkMessaging<TestNetwork>(static b => b.Producer<TestPublisher>(static p => p
            .UseInMemoryTransport()
            .UseInMemoryDataBus()
            .UseOutbox()
            .UseOutbox(static outbox => outbox.UseDevelopmentPassthrough())));

        act.Should().Throw<InvalidOperationException>().WithMessage("*outbox is already selected*");
    }

    /// <summary>An explicit seam provisions the topics a producer publishes.</summary>
    [TestMethod]
    public async Task ExplicitManagementSeamProvisionsPublishedTopics()
    {
        var management = new RecordingTransportManagement();

        await _runAsync(b => b.Producer<TestPublisher>(p => p
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()
            .UseResourceManagement(management))).ConfigureAwait(false);

        management.EnsuredTopics.Should().Equal(_printedTopic);
        management.EnsuredQueues.Should().BeEmpty();
        management.EnsuredSubscriptions.Should().BeEmpty();
    }

    /// <summary>A second management seam is rejected like the other selectors.</summary>
    [TestMethod]
    public void SecondManagementSeamIsRejected()
    {
        var services = new ServiceCollection();
        var management = new RecordingTransportManagement();

        var act = () => services.ConfigureArkMessaging<TestNetwork>(b => b.Producer<TestPublisher>(p => p
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()
            .UseResourceManagement(management)
            .UseResourceManagement(management)));

        act.Should().Throw<InvalidOperationException>().WithMessage("*already selected*");
    }

    /// <summary>A receiver provisions its identity queue, the subscribed topic and its forwarding subscription.</summary>
    [TestMethod]
    public async Task ExplicitManagementSeamProvisionsReceiverQueueAndSubscriptions()
    {
        var management = new RecordingTransportManagement();

        await _runAsync(b => b.Receiver<TestSubscriber>(r => r
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()
            .UseResourceManagement(management))).ConfigureAwait(false);

        management.EnsuredQueues.Should().Equal((TestSubscriber.Identity, 6));
        management.EnsuredTopics.Should().Equal(_printedTopic);
        management.EnsuredSubscriptions.Should().ContainSingle(static s =>
            s.Topic == _printedTopic
            && s.Name == TestSubscriber.Identity
            && s.ForwardToQueue == TestSubscriber.Identity
            && s.OwnerIdentity == TestSubscriber.Identity
            && s.MaximumDeliveryCount == 6);
    }

    /// <summary>A receiver deletes its own subscription on a network topic it no longer subscribes to.</summary>
    [TestMethod]
    public async Task ReceiverDeletesItsStaleSubscriptionOnAnotherNetworkTopic()
    {
        var management = new RecordingTransportManagement();
        management.Existing[_loopedTopic] =
        [
            new MessagingTransportSubscription(TestSubscriber.Identity, TestSubscriber.Identity),
            new MessagingTransportSubscription("someone-else", "someone-else"),
        ];

        await _runAsync(b => b.Receiver<TestSubscriber>(r => r
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()
            .UseResourceManagement(management))).ConfigureAwait(false);

        management.DeletedSubscriptions.Should().Equal((_loopedTopic, TestSubscriber.Identity));
    }

    /// <summary>A participant publishing and subscribing to the same event ensures that topic once.</summary>
    [TestMethod]
    public async Task ParticipantPublishingAndSubscribingSameEventEnsuresTopicOnce()
    {
        var management = new RecordingTransportManagement();

        await _runAsync(b => b.Receiver<TestLoopback>(r => r
            .UseTransport(new NonManagingTransport())
            .UseInMemoryDataBus()
            .UseResourceManagement(management))).ConfigureAwait(false);

        management.EnsuredTopics.Should().Equal(_loopedTopic);
        management.EnsuredSubscriptions.Should().ContainSingle(static s =>
            s.Topic == _loopedTopic && s.Name == TestLoopback.Identity);
    }

    /// <summary>A descriptor without explicit known topics treats its published and subscribed topics as known.</summary>
    [TestMethod]
    public void DescriptorDefaultsKnownNetworkTopicsToPublishedAndSubscribedTopics()
    {
        var options = TestNetwork.CreateOptions();
        var descriptor = new MessagingParticipantDescriptor(
            typeof(TestLoopback),
            options,
            TestNetwork.Registry,
            TestLoopback.Identity,
            new[] { SerializationProtocol.Json },
            MessagingDefaultRetryPolicy.Instance,
            CompressionAlgorithm.None,
            0,
            receives: false,
            dispatch: null,
            dispatchFailed: null,
            publishedTopics: [new MessagingTopicResource(_loopedTopic, TestLoopback.Identity)],
            subscribedTopics:
            [
                new MessagingTopicResource(_loopedTopic, TestLoopback.Identity),
                new MessagingTopicResource(_printedTopic, TestPublisher.Identity),
            ]);

        descriptor.KnownNetworkTopics.Should().Equal(_loopedTopic, _printedTopic);
    }

    private static async Task _resolveTransportAndDisposeAsync(Action<MessagingTransportBuilder> transport)
    {
        var services = new ServiceCollection();
        services.ConfigureArkMessaging<TestNetwork>(b => b.Producer<TestPublisher>(p => p
            .UseTransport(transport)
            .UseInMemoryDataBus()
            .UseResourceManagement(new RecordingTransportManagement())));
        var provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
            provider.GetRequiredService<IMessagingTransport>().Should().BeOfType<ServiceBusMessagingTransport>();
    }

    private static ServiceProvider _composeInMemoryProducer(
        Action<MessagingModeBuilder<TestNetwork, TestPublisher>> configureOutbox)
    {
        var services = new ServiceCollection();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        services.ConfigureArkMessaging<TestNetwork>(b => b.Producer<TestPublisher>(p =>
            configureOutbox(p.UseInMemoryTransport().UseInMemoryDataBus())));
        return services.BuildServiceProvider();
    }

    private static async Task _runAsync(Action<MessagingCompositionBuilder<TestNetwork>> configure)
    {
        var services = new ServiceCollection();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        services.AddScoped<IRequestProcessor, UnusedRequestProcessor>();
        services.ConfigureArkMessaging(configure);
        var provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            var hosted = provider.GetServices<IHostedService>().ToArray();
            try
            {
                foreach (var service in hosted)
                    await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                foreach (var service in hosted.Reverse())
                    await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task _noDispatchAsync(
        string logicalName,
        IMessagingPayloadReader payload,
        ICommandProcessor processor,
        IRequestProcessor requestProcessor,
        CancellationToken ctk)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new InvalidOperationException("No message is expected.");
    }

    private static async Task _noDispatchFailedAsync(
        string logicalName,
        IMessagingPayloadReader payload,
        int deliveryCount,
        MessagingExceptionInfo error,
        ICommandProcessor processor,
        CancellationToken ctk)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new InvalidOperationException("No failed message is expected.");
    }

    private static MessagingParticipantDescriptor _descriptor(
        Type participantType,
        MessagingNetworkOptions network,
        IMessagingContractRegistry registry,
        string identity,
        IMessagingRetryPolicy retryPolicy,
        bool receives,
        IEnumerable<MessagingTopicResource> publishedTopics,
        IEnumerable<MessagingTopicResource> subscribedTopics)
    {
        return new MessagingParticipantDescriptor(
            participantType,
            network,
            registry,
            identity,
            new[] { SerializationProtocol.Json },
            retryPolicy,
            CompressionAlgorithm.None,
            0,
            receives,
            receives ? _noDispatchAsync : null,
            retryPolicy.SecondLevelRetriesEnabled ? _noDispatchFailedAsync : null,
            Array.Empty<Type>(),
            publishedTopics,
            subscribedTopics,
            new[] { _loopedTopic, _printedTopic });
    }

    /// <summary>Hand-written equivalent of a generated network declaration.</summary>
    private sealed class TestNetwork : IMessagingNetwork<TestNetwork>
    {
        public static IMessagingContractRegistry Registry { get; } = new TestRegistry(typeof(TestNetwork).FullName!);

        public static MessagingNetworkOptions CreateOptions()
        {
            return new MessagingNetworkOptions(
                typeof(TestNetwork),
                new MessagingNetworkAttribute
                {
                    Members = new[] { typeof(TestPublisher), typeof(TestSubscriber), typeof(TestLoopback) },
                    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub,
                    MaximumSchedulingDelay = TimeSpan.Zero,
                });
        }
    }

    /// <summary>Publishes <c>tests.printed</c>.</summary>
    private sealed class TestPublisher : IMessagingParticipant<TestPublisher>
    {
        public const string Identity = "test-publisher";

        public static MessagingParticipantDescriptor CreateDescriptor(
            MessagingNetworkOptions network,
            IMessagingContractRegistry registry)
        {
            return _descriptor(
                typeof(TestPublisher),
                network,
                registry,
                Identity,
                MessagingDefaultRetryPolicy.Instance,
                receives: false,
                [new MessagingTopicResource(_printedTopic, Identity)],
                []);
        }
    }

    /// <summary>Subscribes to <c>tests.printed</c> with second-level retries.</summary>
    private sealed class TestSubscriber : IMessagingParticipant<TestSubscriber>
    {
        public const string Identity = "test-subscriber";

        public static MessagingParticipantDescriptor CreateDescriptor(
            MessagingNetworkOptions network,
            IMessagingContractRegistry registry)
        {
            return _descriptor(
                typeof(TestSubscriber),
                network,
                registry,
                Identity,
                new SecondLevelRetryPolicy(),
                receives: true,
                [],
                [new MessagingTopicResource(_printedTopic, TestPublisher.Identity)]);
        }
    }

    /// <summary>Publishes and subscribes to <c>tests.looped</c>.</summary>
    private sealed class TestLoopback : IMessagingParticipant<TestLoopback>
    {
        public const string Identity = "test-loopback";

        public static MessagingParticipantDescriptor CreateDescriptor(
            MessagingNetworkOptions network,
            IMessagingContractRegistry registry)
        {
            return _descriptor(
                typeof(TestLoopback),
                network,
                registry,
                Identity,
                MessagingDefaultRetryPolicy.Instance,
                receives: true,
                [new MessagingTopicResource(_loopedTopic, Identity)],
                [new MessagingTopicResource(_loopedTopic, Identity)]);
        }
    }

    private sealed class UnusedRequestProcessor : IRequestProcessor
    {
        [Obsolete("Test seam.", error: true)]
        public TResponse Execute<TResponse>(IRequest<TResponse> request)
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> ExecuteAsync<TResponse>(IRequest<TResponse> request, CancellationToken ctk = default)
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> ExecuteAsync<TRequest, TResponse>(
            IRequest<TRequest, TResponse> request,
            CancellationToken ctk = default)
            where TRequest : class, IRequest<TRequest, TResponse>
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SecondLevelRetryPolicy : IMessagingRetryPolicy
    {
        public int MaximumDeliveryCount => 3;

        public bool SecondLevelRetriesEnabled => true;

        public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(1);

        public TimeSpan RetryDelay => TimeSpan.Zero;
    }

    private sealed class TestRegistry(string networkIdentity) : IMessagingContractRegistry
    {
        public string NetworkIdentity { get; } = networkIdentity;

        public string GetDestination<T>() where T : class => throw new NotSupportedException();

        public string GetProcessorIdentity<T>() where T : class => throw new NotSupportedException();

        public string GetPublisherIdentity<T>() where T : class => throw new NotSupportedException();

        public SerializationProtocol GetWireProtocol<T>() where T : class => SerializationProtocol.Json;

        public string GetLogicalName<T>() where T : class => throw new NotSupportedException();
    }

    /// <summary>A transport and message source that does not manage its own resources.</summary>
    private sealed class NonManagingTransport : IMessagingTransport, IMessagingMessageSource
    {
        private readonly InMemoryMessagingTransport _inner = new();

        public MessagingCapabilities Capabilities => _inner.Capabilities | MessagingCapabilities.OrderedDelivery;

        public long MaximumPayloadBytes => _inner.MaximumPayloadBytes;

        public MessagingReceiverCapabilities ReceiverCapabilities => _inner.ReceiverCapabilities;

        public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers)
        {
            return _inner.MeasureNativeHeaders(headers);
        }

        public async Task SendAsync(
            string queue,
            IReadOnlyDictionary<string, string> headers,
            ReadOnlySequence<byte> payload,
            DateTimeOffset? dueTime,
            CancellationToken ctk)
        {
            await _inner.SendAsync(queue, headers, payload, dueTime, ctk).ConfigureAwait(false);
        }

        public async Task PublishAsync(
            string topic,
            IReadOnlyDictionary<string, string> headers,
            ReadOnlySequence<byte> payload,
            CancellationToken ctk)
        {
            await _inner.PublishAsync(topic, headers, payload, ctk).ConfigureAwait(false);
        }

        public async ValueTask<IReadOnlyList<IMessagingLockedDelivery>> ReceiveBatchAsync(
            string queue,
            int maxMessages,
            TimeSpan maxWait,
            CancellationToken ctk)
        {
            return await _inner.ReceiveBatchAsync(queue, maxMessages, maxWait, ctk).ConfigureAwait(false);
        }

        public int GetPendingCount(string queue)
        {
            return _inner.GetPendingCount(queue);
        }
    }

    /// <summary>Records every management call and returns configured existing subscriptions.</summary>
    private sealed class RecordingTransportManagement : IMessagingTransportManagement
    {
        public List<(string Queue, int MaximumDeliveryCount)> EnsuredQueues { get; } = [];

        public List<string> EnsuredTopics { get; } = [];

        public List<MessagingSubscriptionResource> EnsuredSubscriptions { get; } = [];

        public List<(string Topic, string Subscription)> DeletedSubscriptions { get; } = [];

        public Dictionary<string, IReadOnlyList<MessagingTransportSubscription>> Existing { get; } =
            new(StringComparer.Ordinal);

        public async Task EnsureQueueAsync(
            string queue,
            int maximumDeliveryCount,
            string ownerIdentity,
            CancellationToken ctk)
        {
            EnsuredQueues.Add((queue, maximumDeliveryCount));
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public async Task EnsureTopicAsync(string topic, string ownerIdentity, CancellationToken ctk)
        {
            EnsuredTopics.Add(topic);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public async Task EnsureSubscriptionAsync(
            MessagingSubscriptionResource subscription,
            CancellationToken ctk)
        {
            EnsuredSubscriptions.Add(subscription);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<MessagingTransportSubscription>> GetSubscriptionsAsync(
            string topic,
            CancellationToken ctk)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return Existing.TryGetValue(topic, out var existing) ? existing : [];
        }

        public async Task DeleteSubscriptionAsync(string topic, string subscription, CancellationToken ctk)
        {
            DeletedSubscriptions.Add((topic, subscription));
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }
}
