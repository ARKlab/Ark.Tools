// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Ark.Tools.MediatorFramework.AzureFunctions;
using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using AwesomeAssertions;

using Azure.Messaging.ServiceBus;
using Azure.Storage.Queues;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using NodaTime;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies generated participant and Azure Functions host composition.</summary>
[TestClass]
public sealed class MessagingFunctionsCompositionTests
{
    private const string _dataPlaneConnection = "Endpoint=sb://composition.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=test";
    private const string _administrationConnection = "Endpoint=sb://composition.servicebus.windows.net:5300/;SharedAccessKeyName=test;SharedAccessKey=test";

    /// <summary>Verifies generated Functions metadata composes through the fluent entry point.</summary>
    [TestMethod]
    public async Task FluentFunctionsCompositionUsesManifestAndRegistersOutbox()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CompositionConnection:fullyQualifiedNamespace"] = "composition.servicebus.windows.net",
                ["CompositionConnection:clientId"] = Guid.NewGuid().ToString()
            })
            .Build();

        services.ConfigureArkMessagingFunctions(
            configuration,
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            static messaging => messaging
                .UseAzureServiceBus()
                .UseDataBus(_dataBus())
                .UseOutbox());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMessagingTransport>()
            .Should().BeOfType<ServiceBusMessagingTransport>();
        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.Enqueue);
    }

    /// <summary>Verifies the fluent Functions entry point rejects incomplete composition.</summary>
    [TestMethod]
    public void FluentFunctionsCompositionRequiresTransport()
    {
        var services = new ServiceCollection();

        var action = () => services.ConfigureArkMessagingFunctions(
            new ConfigurationBuilder().Build(),
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            static messaging => messaging.UseDataBus(_dataBus()));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*requires a transport*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies duplicate fluent Functions transport choices fail immediately.</summary>
    [TestMethod]
    public void FluentFunctionsCompositionRejectsDuplicateTransport()
    {
        var services = new ServiceCollection();

        var action = () => services.ConfigureArkMessagingFunctions(
            new ConfigurationBuilder().Build(),
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            static messaging => messaging
                .UseAzureServiceBus()
                .UseAzureServiceBus());

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*transport is already selected*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies Functions fluent composition rejects a hosted native outbox processor.</summary>
    [TestMethod]
    public void FluentFunctionsCompositionRejectsNativeOutboxProcessor()
    {
        var services = new ServiceCollection();

        var action = () => services.ConfigureArkMessagingFunctions(
            new ConfigurationBuilder().Build(),
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            static messaging => messaging.UseOutbox(new Ark.Tools.Outbox.InMemoryOutboxContextFactory()));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot host the native messaging outbox processor*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies the producer path registers only the restricted outbound runtime.</summary>
    [TestMethod]
    public async Task SenderOnlyCompositionResolvesWorkingBusWithoutDispatcher()
    {
        var services = new ServiceCollection();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        var transport = new InMemoryMessagingTransport();
        services._addArkMessagingParticipant(
            _descriptor(receives: false),
            transport,
            _dataBus());
        await using var provider = services.BuildServiceProvider();

        var bus = provider.GetRequiredService<IBus>();
        await bus.Send(new CompositionMessage(), default, default).ConfigureAwait(false);

        provider.GetService<MessagingDispatcher>().Should().BeNull();
        var delivery = await transport.ReceiveOneAsync("composition").ConfigureAwait(false);
        await delivery.CompleteAsync(default).ConfigureAwait(false);
    }

    /// <summary>Verifies missing host transport configuration fails before registration.</summary>
    [TestMethod]
    public void MissingConfigurationNamesRequiredKey()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        var action = () => services.AddArkMessagingFunctionsHost(
            configuration,
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            _dataBus(),
            MessagingFunctionsRuntimeTransport.AzureServiceBus);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*CompositionConnection*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies standard Functions Service Bus identity settings compose without a secret.</summary>
    [TestMethod]
    public async Task ServiceBusIdentityConfigurationComposesOwnedTransport()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CompositionConnection:fullyQualifiedNamespace"] = "composition.servicebus.windows.net",
                ["CompositionConnection:clientId"] = Guid.NewGuid().ToString()
            })
            .Build();

        services.AddArkMessagingFunctionsHost(
            configuration,
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            _dataBus(),
            MessagingFunctionsRuntimeTransport.AzureServiceBus);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMessagingTransport>()
            .Should().BeOfType<ServiceBusMessagingTransport>();
        provider.GetServices<IHostedService>()
            .Should().Contain(static service => service.GetType().Name == "ServiceBusTransportLifetime");
    }

    /// <summary>Verifies standard Functions Storage Queue identity settings compose without a secret.</summary>
    [TestMethod]
    public async Task StorageQueueIdentityConfigurationComposesQueueServiceClient()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CompositionConnection:queueServiceUri"] = "https://composition.queue.core.windows.net",
                ["CompositionConnection:clientId"] = Guid.NewGuid().ToString()
            })
            .Build();

        services.AddArkMessagingFunctionsHost(
            configuration,
            _manifest(
                MessagingFunctionsTriggerBinding.StorageQueue,
                _descriptor(receives: true, retryPolicy: new CompositionRetryPolicy())),
            _dataBus(),
            MessagingFunctionsRuntimeTransport.AzureStorageQueue);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<QueueServiceClient>().Uri.Should().Be(
            new Uri("https://composition.queue.core.windows.net"));
    }

    /// <summary>Verifies generated and composed transport bindings cannot drift.</summary>
    [TestMethod]
    public async Task TriggerBindingMismatchNamesGeneratedAndComposedBindings()
    {
        var services = new ServiceCollection();
        await using var transport = _serviceBus();

        var action = () => services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.StorageQueue),
            transport,
            _dataBus());

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*ServiceBus*StorageQueue*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies Functions rejects the long-running InMemory receive transport.</summary>
    [TestMethod]
    public void InMemoryReceiveTransportIsRejected()
    {
        var services = new ServiceCollection();

        var action = () => services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            new InMemoryMessagingTransport(),
            _dataBus());

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot host the InMemory receive transport*");
        services.Should().BeEmpty();
    }

    /// <summary>The low-level Functions host takes the outbox mode its fluent counterpart selects with <c>UseOutbox</c>.</summary>
    [TestMethod]
    public async Task LowLevelFunctionsHostOutboxModeReachesTheBus()
    {
        var services = new ServiceCollection();
        services.AddArkMessagingFunctionsHost(
            _manifest(
                MessagingFunctionsTriggerBinding.ServiceBus,
                _descriptor(receives: false)),
            new InMemoryMessagingTransport(),
            _dataBus(),
            outbox: MessagingOutboxMode.Enqueue);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.Enqueue);
    }

    /// <summary>The low-level Functions host rejects an undefined outbox mode instead of treating it as enqueue.</summary>
    /// <param name="mode">The undefined value; 0 was the removed <c>None</c>.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(42)]
    public void LowLevelFunctionsHostRejectsUndefinedOutboxMode(int mode)
    {
        var services = new ServiceCollection();

        var action = () => services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus, _descriptor(receives: false)),
            new InMemoryMessagingTransport(),
            _dataBus(),
            outbox: (MessagingOutboxMode)mode);

        action.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("outbox");
    }

    /// <summary>Verifies Functions composition cannot be mixed with the native polling processor.</summary>
    [TestMethod]
    public void NativeOutboxProcessorIsRejectedBeforeOrAfterFunctionsComposition()
    {
        var factory = new Ark.Tools.Outbox.InMemoryOutboxContextFactory();
        var processorFirst = new ServiceCollection();
        processorFirst.AddSingleton<IMessagingTransport>(new InMemoryMessagingTransport());
        processorFirst.AddArkMessagingOutboxProcessor(factory);

        var addFunctions = () => processorFirst.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            new InMemoryMessagingTransport(),
            _dataBus());
        addFunctions.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot host*native messaging outbox processor*");

        var functionsFirst = new ServiceCollection();
        functionsFirst.AddArkMessagingFunctionsHost(
            _manifest(
                MessagingFunctionsTriggerBinding.ServiceBus,
                _descriptor(receives: false)),
            new InMemoryMessagingTransport(),
            _dataBus());

        var addProcessor = () => functionsFirst.AddArkMessagingOutboxProcessor(factory);
        addProcessor.Should().Throw<InvalidOperationException>()
            .WithMessage("*Azure Functions composition is active*");
    }

    /// <summary>Verifies a matching Functions host resolves native bus and dispatch services.</summary>
    [TestMethod]
    public async Task MatchingServiceBusHostResolvesBusAndDispatcher()
    {
        var services = new ServiceCollection();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        var transport = _serviceBus();
        services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus),
            transport,
            _dataBus());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IBus>().Should().BeOfType<MessagingBus>();
        provider.GetRequiredService<MessagingDispatcher>().Should().NotBeNull();
        provider.GetServices<IHostedService>()
            .Should().NotContain(static service => service.GetType().Name.Contains("Rebus", StringComparison.Ordinal)
                || service.GetType().Name.Contains("Outbox", StringComparison.Ordinal));
    }

    /// <summary>Verifies sender-only participants still reconcile publisher-owned topics.</summary>
    [TestMethod]
    public async Task SenderOnlyFunctionsCompositionRegistersResourceLifecycle()
    {
        var services = new ServiceCollection();
        var descriptor = _descriptor(receives: false);
        var topics = new[] { new MessagingTopicResource("composition-topic", descriptor.Identity) };
        var knownTopics = new[] { "composition-topic" };
        var resources = new MessagingResourceManifest(
            descriptor.Identity,
            identityQueue: null,
            1,
            topics,
            Array.Empty<MessagingSubscriptionResource>(),
            knownTopics,
            MessagingResourceLifecycle.CreateIfMissing);

        services.AddArkMessagingFunctionsHost(
            _manifest(
                MessagingFunctionsTriggerBinding.ServiceBus,
                descriptor,
                resources),
            new InMemoryMessagingTransport(),
            _dataBus());
        await using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>()
            .Should().Contain(static service => service.GetType().Name == "MessagingResourceStartupService");
        provider.GetService<MessagingDispatcher>().Should().BeNull();
    }

    /// <summary>Verifies consumed contracts require handlers in the application container.</summary>
    [TestMethod]
    public async Task MissingConsumedContractHandlerFailsComposition()
    {
        var services = new ServiceCollection();
        await using var transport = _serviceBus();
        var descriptor = _descriptor(
            receives: true,
            new[] { typeof(ICommandHandler<CompositionConsumedMessage>) });

        var action = () => services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus, descriptor),
            transport,
            _dataBus());

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*ICommandHandler*CompositionConsumedMessage*not registered*");
        services.Should().BeEmpty();
    }

    /// <summary>Verifies the administration child setting overrides the data-plane connection for provisioning.</summary>
    [TestMethod]
    public void ServiceBusAdministrationUsesTheAdministrationConnectionStringWhenSet()
    {
        var configuration = _configuration(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["CompositionConnection"] = _dataPlaneConnection,
            ["CompositionConnection:administrationConnectionString"] = _administrationConnection,
        });

        MessagingFunctionsServiceCollectionExtensions
            ._serviceBusAdministrationConnectionString(configuration, "CompositionConnection")
            .Should().Be(_administrationConnection);
    }

    /// <summary>Verifies provisioning falls back to the data-plane connection string.</summary>
    [TestMethod]
    public void ServiceBusAdministrationFallsBackToTheConnectionString()
    {
        var configuration = _configuration(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["CompositionConnection"] = _dataPlaneConnection,
        });

        MessagingFunctionsServiceCollectionExtensions
            ._serviceBusAdministrationConnectionString(configuration, "CompositionConnection")
            .Should().Be(_dataPlaneConnection);
    }

    /// <summary>Verifies an identity-based connection keeps administering with the token credential.</summary>
    [TestMethod]
    public void ServiceBusAdministrationUsesTheCredentialForIdentityBasedConnections()
    {
        var configuration = _configuration(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["CompositionConnection:fullyQualifiedNamespace"] = "composition.servicebus.windows.net",
            ["CompositionConnection:clientId"] = Guid.NewGuid().ToString(),
        });

        MessagingFunctionsServiceCollectionExtensions
            ._serviceBusAdministrationConnectionString(configuration, "CompositionConnection")
            .Should().BeNull();
    }

    /// <summary>Without <c>UseOutbox</c>, the bus still stages the sends made in an outbox scope.</summary>
    [TestMethod]
    public async Task FunctionsCompositionWithoutOutboxStagesInScope()
    {
        await using var provider = _composeFunctionsProducer(Environments.Production, configureOutbox: null);
        await _startValidatorAsync(provider).ConfigureAwait(false);

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.Enqueue);
    }

    /// <summary><c>UseOutbox</c> stages in the application outbox in any environment.</summary>
    [TestMethod]
    public async Task FunctionsCompositionWithOutboxStagesInScope()
    {
        await using var provider = _composeFunctionsProducer(
            Environments.Production,
            static messaging => messaging.UseOutbox());
        await _startValidatorAsync(provider).ConfigureAwait(false);

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.Enqueue);
    }

    /// <summary>The development pass-through starts in Development and its outbox scope stages nothing.</summary>
    [TestMethod]
    public async Task FunctionsDevelopmentPassthroughStartsInDevelopment()
    {
        await using var provider = _composeFunctionsProducer(
            Environments.Development,
            static messaging => messaging.UseOutbox(static outbox => outbox.UseDevelopmentPassthrough()));
        await _startValidatorAsync(provider).ConfigureAwait(false);
        var context = await new Ark.Tools.Outbox.InMemoryOutboxContextFactory().CreateAsync().ConfigureAwait(false);
        await using var __context = context.ConfigureAwait(false);

        using var scope = new Ark.Tools.Outbox.OutboxScope(context);
        await scope.CompleteAsync().ConfigureAwait(false);

        provider.GetRequiredService<MessagingBus>()._outboxMode.Should().Be(MessagingOutboxMode.DevelopmentPassthrough);

        (await context.CountAsync().ConfigureAwait(false)).Should().Be(0);
    }

    /// <summary>The development pass-through refuses to start outside Development.</summary>
    /// <param name="environment">The host environment, or <see langword="null"/> when none is registered.</param>
    [TestMethod]
    [DataRow("Production")]
    [DataRow("Staging")]
    [DataRow(null)]
    public async Task FunctionsDevelopmentPassthroughRefusesToStartOutsideDevelopment(string? environment)
    {
        await using var provider = _composeFunctionsProducer(
            environment,
            static messaging => messaging.UseOutbox(static outbox => outbox.UseDevelopmentPassthrough()));

        var start = async () => await _startValidatorAsync(provider).ConfigureAwait(false);

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Messaging participant 'composition' uses the development outbox pass-through*Development*")
            .ConfigureAwait(false);
    }

    /// <summary>The pass-through is one outbox choice, so it cannot be combined with <c>UseOutbox</c>.</summary>
    [TestMethod]
    public void FunctionsCompositionRejectsPassthroughWithOutbox()
    {
        var act = static () => _composeFunctionsProducer(
            Environments.Development,
            static messaging => messaging
                .UseOutbox()
                .UseOutbox(static outbox => outbox.UseDevelopmentPassthrough()));

        act.Should().Throw<InvalidOperationException>().WithMessage("*outbox is already selected*");
    }

    /// <summary>An ordered host starts only when the host settings keep the order.</summary>
    /// <param name="setting">The environment setting under <c>AzureFunctionsJobHost</c>, or <see langword="null"/>.</param>
    /// <param name="value">The value of the setting.</param>
    /// <param name="secondLevelRetries">Whether one delivery can run the handler of one minute twice.</param>
    /// <param name="error">A part of the expected error, or <see langword="null"/> when the host starts.</param>
    [TestMethod]
    [DataRow(null, null, false, null)]
    [DataRow(null, null, true, "*Set 'maxAutoLockRenewalDuration' in host.json to at least 00:06:00*it is 00:05:00*")]
    [DataRow("functionTimeout", "00:04:00", false, null)]
    [DataRow("functionTimeout", "-1", false, null)]
    [DataRow("functionTimeout", "00:03:59", false, "*Set 'functionTimeout'*it is 00:03:59*")]
    [DataRow("functionTimeout", "soon", false, "*'AzureFunctionsJobHost:functionTimeout' is not a time: 'soon'*")]
    [DataRow("extensions:serviceBus:maxAutoLockRenewalDuration", "00:03:59", false, "*Set 'maxAutoLockRenewalDuration' in host.json to at least 00:04:00*")]
    [DataRow("extensions:serviceBus:maxAutoLockRenewalDuration", "00:06:00", true, "*Set 'functionTimeout' in host.json to at least 00:06:00*it is 00:05:00*")]
    [DataRow("extensions:serviceBus:maxAutoLockRenewalDuration", "-00:00:00.0010000", false, null)]
    [DataRow("extensions:serviceBus:maxConcurrentCallsPerSession", "2", false, "*Set 'AzureFunctionsJobHost:extensions:serviceBus:maxConcurrentCallsPerSession' to '1'*it is '2'*")]
    [DataRow("extensions:serviceBus:maxConcurrentCallsPerSession", "1", false, null)]
    [DataRow("extensions:serviceBus:prefetchCount", "10", false, "*Set 'AzureFunctionsJobHost:extensions:serviceBus:prefetchCount' to '0'*it is '10'*")]
    [DataRow("FUNCTIONS_WORKER_PROCESS_COUNT", "2", false, "*Set 'FUNCTIONS_WORKER_PROCESS_COUNT' to '1'*it is '2'*")]
    [DataRow("FUNCTIONS_WORKER_DYNAMIC_CONCURRENCY_ENABLED", "true", false, "*Set 'FUNCTIONS_WORKER_DYNAMIC_CONCURRENCY_ENABLED' to 'false'*it is 'true'*")]
    [DataRow("concurrency:dynamicConcurrencyEnabled", "true", false, "*concurrency:dynamicConcurrencyEnabled' to 'false'*")]
    public async Task OrderedFunctionsHostChecksTheHostSettings(string? setting, string? value, bool secondLevelRetries, string? error)
    {
        await using var provider = _composeOrdered(
            new OrderedRetryPolicy(secondLevelRetries),
            functionTimeout: TimeSpan.FromMinutes(5),
            setting is null
                ? []
                : new() { [setting.StartsWith("FUNCTIONS_", StringComparison.Ordinal) ? setting : "AzureFunctionsJobHost:" + setting] = value });

        var start = async () => await _startOrderedValidatorAsync(provider).ConfigureAwait(false);

        if (error is null)
            await start.Should().NotThrowAsync().ConfigureAwait(false);
        else
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage(error).ConfigureAwait(false);
    }

    /// <summary>Without a function timeout the platform default applies, which the framework does not know.</summary>
    [TestMethod]
    public async Task OrderedFunctionsHostNeedsAFunctionTimeout()
    {
        await using var provider = _composeOrdered(new OrderedRetryPolicy(false), functionTimeout: null, []);

        var start = async () => await _startOrderedValidatorAsync(provider).ConfigureAwait(false);

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Participant 'composition' asks for ordered delivery*Set 'functionTimeout'*it is not set.")
            .ConfigureAwait(false);
    }

    private static ServiceProvider _composeOrdered(
        OrderedRetryPolicy policy,
        TimeSpan? functionTimeout,
        Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_configuration(settings));
        services.AddArkMessagingFunctionsHost(
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus, _descriptor(receives: true, retryPolicy: policy, ordered: true), functionTimeout: functionTimeout),
            _serviceBus(),
            _dataBus());
        return services.BuildServiceProvider();
    }

    private static async Task _startOrderedValidatorAsync(IServiceProvider provider)
    {
        await provider.GetServices<IHostedService>().OfType<OrderedFunctionsHostSettingsValidator>().Single()
            .StartAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Composes a producer-only Functions participant over a Service Bus transport that is never contacted.</summary>
    private static ServiceProvider _composeFunctionsProducer(
        string? environment,
        Action<MessagingFunctionsCompositionBuilder>? configureOutbox)
    {
        var services = new ServiceCollection();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        if (environment is not null)
            services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environment));
        services.ConfigureArkMessagingFunctions(
            _configuration(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["CompositionConnection"] = _dataPlaneConnection,
            }),
            _manifest(MessagingFunctionsTriggerBinding.ServiceBus, _descriptor(receives: false)),
            messaging =>
            {
                messaging.UseAzureServiceBus().UseDataBus(_dataBus());
                configureOutbox?.Invoke(messaging);
            });
        return services.BuildServiceProvider();
    }

    private static async Task _startValidatorAsync(IServiceProvider provider)
    {
        await provider.GetServices<IHostedService>().OfType<MessagingParticipantStartupValidator>().Single()
            .StartAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "composition-tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static IConfiguration _configuration(Dictionary<string, string?> values)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static InMemoryMessagingDataBus _dataBus()
    {
        return new InMemoryMessagingDataBus(
            SystemClock.Instance,
            Duration.FromDays(8));
    }

    private static ServiceBusMessagingTransport _serviceBus()
    {
#pragma warning disable CA2000 // The returned transport owns the client.
        return new ServiceBusMessagingTransport(new ServiceBusClient(
            "Endpoint=sb://localhost/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA=="));
#pragma warning restore CA2000
    }

    private static MessagingFunctionsManifest _manifest(
        MessagingFunctionsTriggerBinding binding,
        MessagingParticipantDescriptor? descriptor = null,
        MessagingResourceManifest? resources = null,
        TimeSpan? functionTimeout = null)
    {
        descriptor ??= _descriptor(receives: true);
        return new MessagingFunctionsManifest(
            typeof(CompositionParticipant),
            typeof(CompositionNetwork),
            descriptor,
            binding,
            "composition",
            "CompositionConnection",
            1,
            TimeSpan.FromMinutes(5),
            Array.Empty<MessagingFunctionsSubscription>(),
            Array.Empty<Type>(),
            Array.Empty<Type>(),
            resources: resources ?? new MessagingResourceManifest(
                "composition",
                "composition",
                1,
                Array.Empty<MessagingTopicResource>(),
                Array.Empty<MessagingSubscriptionResource>(),
                Array.Empty<string>(),
                MessagingResourceLifecycle.External))
        {
            FunctionTimeout = functionTimeout
        };
    }

    private static MessagingParticipantDescriptor _descriptor(
        bool receives,
        IEnumerable<Type>? handlerServiceTypes = null,
        IMessagingRetryPolicy? retryPolicy = null,
        bool ordered = false)
    {
        var network = new MessagingNetworkOptions(
            typeof(CompositionNetwork),
            new MessagingNetworkAttribute
            {
                Members = new[] { typeof(CompositionParticipant) },
                Requires = MessagingCapabilities.SendReceive,
                MaximumSchedulingDelay = TimeSpan.Zero
            });
        return new MessagingParticipantDescriptor(
            typeof(CompositionParticipant),
            network,
            new CompositionRegistry(network.NetworkIdentity),
            "composition",
            new[] { SerializationProtocol.Json },
            retryPolicy ?? MessagingDefaultRetryPolicy.Instance,
            CompressionAlgorithm.None,
            0,
            receives,
            receives ? _dispatchAsync : null,
            dispatchFailed: ordered ? static async (_, _, _, _, _, _) => await Task.CompletedTask.ConfigureAwait(false) : null,
            handlerServiceTypes)
        {
            OrderedDelivery = ordered
        };
    }

    private static async Task _dispatchAsync(
        string logicalName,
        IMessagingPayloadReader payload,
        ICommandProcessor processor,
        IRequestProcessor requestProcessor,
        CancellationToken ctk)
    {
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private sealed class CompositionNetwork;

    private sealed class CompositionParticipant;

    private sealed record CompositionMessage;

    private sealed class CompositionConsumedMessage : ICommand<CompositionConsumedMessage>;

    private sealed class OrderedRetryPolicy(bool secondLevelRetries) : IMessagingRetryPolicy
    {
        public int MaximumDeliveryCount => 3;

        public bool SecondLevelRetriesEnabled => secondLevelRetries;

        public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(1);

        public TimeSpan RetryDelay => TimeSpan.Zero;
    }

    private sealed class CompositionRetryPolicy : IMessagingRetryPolicy
    {
        public int MaximumDeliveryCount => 3;

        public bool SecondLevelRetriesEnabled => false;

        public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(5);

        public TimeSpan RetryDelay => TimeSpan.FromSeconds(10);
    }

    private sealed class CompositionRegistry : IMessagingContractRegistry
    {
        public CompositionRegistry(string networkIdentity)
        {
            NetworkIdentity = networkIdentity;
        }

        public string NetworkIdentity { get; }

        public string GetDestination<T>() where T : class
        {
            return "composition";
        }

        public string GetProcessorIdentity<T>() where T : class
        {
            return "composition";
        }

        public string GetPublisherIdentity<T>() where T : class
        {
            return "composition";
        }

        public SerializationProtocol GetWireProtocol<T>() where T : class
        {
            return SerializationProtocol.Json;
        }

        public string GetLogicalName<T>() where T : class
        {
            return "composition_message";
        }
    }
}
