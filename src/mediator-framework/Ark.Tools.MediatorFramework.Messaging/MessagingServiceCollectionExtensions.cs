// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Text.Json;

using MessagePack;

using Ark.Tools.Outbox;
using Ark.Tools.Solid;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Registers the transport-neutral messaging runtime.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the host-options-driven JSON codec and codec registry.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessaging(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<JsonSerializerOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingCodec, JsonMessagingCodec>());
        services.TryAddSingleton<IMessagingPipelineProcessor, ServiceProviderMessagingPipelineProcessor>();
        services.AddSingleton<MessagingCodecRegistry>();
        services.AddSingleton<IMessagingCodecRegistry>(
            static serviceProvider => serviceProvider.GetRequiredService<MessagingCodecRegistry>());
        return services;
    }

    /// <summary>Registers a messaging transport and validates network capabilities.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="transport">The transport to register.</param>
    /// <param name="networks">The resolved networks using the transport.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessaging(
        this IServiceCollection services,
        IMessagingTransport transport,
        params MessagingNetworkOptions[] networks)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(networks);

        foreach (var network in networks)
        {
            if (network is null)
                throw new ArgumentNullException(nameof(networks));
            network.Validate(transport.Capabilities);
        }

        services._addArkMessaging();
        services.AddSingleton<IMessagingTransport>(transport);
        if (transport is IMessagingMessageSource messageSource)
            services.AddSingleton(messageSource);
        if (transport is IMessagingTransportManagement management)
            services.AddSingleton(management);
        return services;
    }

    /// <summary>Registers how the participant's bus handles an open outbox scope.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="mode">The selected outbox mode.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessagingOutbox(
        this IServiceCollection services,
        MessagingOutboxMode mode)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.FirstOrDefault(static service =>
                service.ServiceType == typeof(MessagingOutboxRegistration))
            ?.ImplementationInstance as MessagingOutboxRegistration;
        if (existing is null)
            services.AddSingleton(new MessagingOutboxRegistration(mode));
        else if (existing.Mode != mode)
            throw new InvalidOperationException("A different messaging outbox is already selected.");
        return services;
    }

    /// <summary>Registers the always-running native messaging outbox processor.</summary>
    /// <remarks>
    /// This processor does not keep the order of messages with an ordering key, and it fails when it finds one. Use
    /// <see cref="AddArkMessagingOutboxProcessor{TNetwork}"/> when a network that requires
    /// <see cref="MessagingCapabilities.OrderedDelivery"/> writes to the outbox.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="contextFactory">The durable outbox context factory.</param>
    /// <param name="batchSize">The maximum number of messages processed per poll.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagingOutboxProcessor(
        this IServiceCollection services,
        IOutboxAsyncContextFactory contextFactory,
        int batchSize = 10)
    {
        return services._addArkMessagingOutboxProcessor(contextFactory, batchSize, network: null);
    }

    /// <summary>Registers the always-running native messaging outbox processor of a network.</summary>
    /// <remarks>
    /// When the network requires <see cref="MessagingCapabilities.OrderedDelivery"/>, one processor of the outbox is
    /// active at a time and the others take over when it stops. The contexts of the factory must then implement
    /// <see cref="IOutboxExclusiveContext"/>.
    /// </remarks>
    /// <typeparam name="TNetwork">The generated messaging network declaration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="contextFactory">The durable outbox context factory.</param>
    /// <param name="batchSize">The maximum number of messages processed per poll.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagingOutboxProcessor<TNetwork>(
        this IServiceCollection services,
        IOutboxAsyncContextFactory contextFactory,
        int batchSize = 10)
        where TNetwork : class, IMessagingNetwork<TNetwork>
    {
        return services._addArkMessagingOutboxProcessor(contextFactory, batchSize, TNetwork.CreateOptions());
    }

    internal static IServiceCollection _addArkMessagingOutboxProcessor(
        this IServiceCollection services,
        IOutboxAsyncContextFactory contextFactory,
        int batchSize,
        MessagingNetworkOptions? network)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        if (services.Any(static service =>
                service.ServiceType == typeof(MessagingOutboxProcessor)
                || service.ServiceType == typeof(MessagingTriggeredHostMarker)))
        {
            throw new InvalidOperationException(
                "A native messaging outbox processor is already registered or Azure Functions composition is active.");
        }

        services.AddSingleton(contextFactory);
        services.AddSingleton(serviceProvider =>
        {
            var transport = serviceProvider.GetRequiredService<IMessagingTransport>();
            network?.Validate(transport.Capabilities);
            return new MessagingOutboxProcessor(
                serviceProvider.GetRequiredService<IOutboxAsyncContextFactory>(),
                transport,
                batchSize,
                network?.Requires.HasFlag(MessagingCapabilities.OrderedDelivery) == true);
        });
        services.AddSingleton<IHostedService>(
            static serviceProvider => serviceProvider.GetRequiredService<MessagingOutboxProcessor>());
        return services;
    }

    /// <summary>Registers the shared DataBus provider.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dataBus">The provider shared by all network participants.</param>
    /// <param name="networks">The networks that use the provider.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessagingDataBus(
        this IServiceCollection services,
        IMessagingDataBus dataBus,
        params MessagingNetworkOptions[] networks)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataBus);
        ArgumentNullException.ThrowIfNull(networks);
        _validateDataBusLifetime(dataBus, networks);
        if (dataBus is IMessagingDataBusStartupValidation startupValidation)
            services.AddSingleton(startupValidation);
        if (dataBus is IMessagingDataBusHostedServiceRegistration hostedServiceRegistration)
            hostedServiceRegistration.RegisterServices(services);
        services.AddSingleton<IMessagingDataBus>(dataBus);
        return services;
    }

    /// <summary>Registers the in-memory DataBus provider.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clock">The clock used for attachment expiry.</param>
    /// <param name="lifetime">The attachment lifetime.</param>
    /// <param name="networks">The networks that use the provider.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkInMemoryMessagingDataBus(
        this IServiceCollection services,
        NodaTime.IClock? clock = null,
        NodaTime.Duration? lifetime = null,
        params MessagingNetworkOptions[] networks)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services._addArkMessagingDataBus(
            new InMemoryMessagingDataBus(
                clock ?? NodaTime.SystemClock.Instance,
                lifetime ?? NodaTime.Duration.FromHours(1)),
            networks);
    }

    /// <summary>Registers the default-lifetime in-memory DataBus provider.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="networks">The networks that use the provider.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkInMemoryMessagingDataBus(
        this IServiceCollection services,
        params MessagingNetworkOptions[] networks)
    {
        return services._addArkInMemoryMessagingDataBus(
            clock: null,
            lifetime: null,
            networks);
    }

    /// <summary>Registers the first-class in-memory messaging transport.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="networks">The resolved networks using the transport.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkInMemoryMessaging(
        this IServiceCollection services,
        params MessagingNetworkOptions[] networks)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services._addArkMessaging(new InMemoryMessagingTransport(), networks);
    }

    /// <summary>Registers startup reconciliation for a generated resource manifest.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="manifest">The generated desired resources.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessagingResourceLifecycle(
        this IServiceCollection services,
        MessagingResourceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(manifest);
        services.AddSingleton(manifest);
        services.AddSingleton<MessagingResourceReconciler>();
        services.AddSingleton<IHostedService, MessagingResourceStartupService>();
        return services;
    }

    /// <summary>Registers the native restricted bus for one messaging participant.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="network">The resolved network options.</param>
    /// <param name="registry">The generated contract registry.</param>
    /// <param name="payloadSender">The participant-configured payload sender.</param>
    /// <param name="participantIdentity">The sending participant identity.</param>
    /// <param name="outgoingStepTypes">Optional outgoing pipeline step types.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessagingBus(
        this IServiceCollection services,
        MessagingNetworkOptions network,
        IMessagingContractRegistry registry,
        MessagingPayloadSender payloadSender,
        string participantIdentity,
        IReadOnlyList<Type>? outgoingStepTypes = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(payloadSender);
        ArgumentException.ThrowIfNullOrEmpty(participantIdentity);

        services.AddSingleton<MessagingBus>(serviceProvider => new MessagingBus(
                serviceProvider.GetRequiredService<IMessagingTransport>(),
                network,
                registry,
                serviceProvider.GetRequiredService<IMessagingCodecRegistry>(),
                payloadSender,
                participantIdentity,
                serviceProvider.GetRequiredService<IMessagingPipelineProcessor>(),
                outgoingStepTypes,
                utcNow: null,
                // Read at resolve time: composition may register the outbox before or after the participant.
                serviceProvider.GetService<MessagingOutboxRegistration>()?.Mode ?? MessagingOutboxMode.Enqueue));
        services.AddSingleton<IBus>(
            static serviceProvider => serviceProvider.GetRequiredService<MessagingBus>());
        return services;
    }

    /// <summary>
    /// Registers the transport-neutral producer runtime for one generated participant.
    /// This path does not register receive dispatch or start a receive worker.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="participant">The generated participant descriptor.</param>
    /// <param name="transport">The selected runtime transport.</param>
    /// <param name="dataBus">The shared network DataBus.</param>
    /// <param name="outgoingStepTypes">Optional host-local outgoing pipeline steps.</param>
    /// <param name="management">
    /// Optional resource-management seam; defaults to the transport when it implements
    /// <see cref="IMessagingTransportManagement"/>.
    /// </param>
    /// <returns>The same service collection.</returns>
    /// <remarks>
    /// Under <see cref="MessagingResourceLifecycle.CreateIfMissing"/> the participant provisions its published and
    /// subscribed topics and, when it receives, its identity queue and forwarding subscriptions.
    /// </remarks>
    internal static IServiceCollection _addArkMessagingParticipant(
        this IServiceCollection services,
        MessagingParticipantDescriptor participant,
        IMessagingTransport transport,
        IMessagingDataBus dataBus,
        IReadOnlyList<Type>? outgoingStepTypes = null,
        IMessagingTransportManagement? management = null)
    {
        var hasResources = participant.PublishedTopics.Count > 0 || participant.Receives;
        // Same count the Azure Functions generator emits: doubled when second-level retries are on.
        var maximumDeliveryCount = checked(participant.RetryPolicy.MaximumDeliveryCount
            * (participant.RetryPolicy.SecondLevelRetriesEnabled ? 2 : 1));
        // A participant may publish and subscribe to the same event: the manifest rejects duplicate topics.
        var topics = participant.PublishedTopics.Concat(participant.SubscribedTopics)
            .DistinctBy(static topic => topic.Name, StringComparer.Ordinal)
            .ToArray();
        var resources = participant.Network.ResourceLifecycle == MessagingResourceLifecycle.CreateIfMissing
            && hasResources
                ? new MessagingResourceManifest(
                    participant.Identity,
                    participant.Receives ? participant.Identity : null,
                    maximumDeliveryCount,
                    topics,
                    participant.SubscribedTopics.Select(topic => new MessagingSubscriptionResource(
                        topic.Name,
                        participant.Identity,
                        participant.Identity,
                        maximumDeliveryCount,
                        participant.Identity)),
                    participant.KnownNetworkTopics,
                    participant.Network.ResourceLifecycle)
                {
                    OrderedDelivery = participant.OrderedDelivery
                }
                : null;
        return services._addArkMessagingParticipant(
            participant,
            transport,
            dataBus,
            resources,
            management ?? transport as IMessagingTransportManagement,
            outgoingStepTypes);
    }

    /// <summary>Registers one generated participant with explicit resource lifecycle services.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="participant">The generated participant descriptor.</param>
    /// <param name="transport">The selected runtime transport.</param>
    /// <param name="dataBus">The shared network DataBus.</param>
    /// <param name="resources">Optional generated desired-resource manifest.</param>
    /// <param name="management">Optional resource-management seam.</param>
    /// <param name="outgoingStepTypes">Optional host-local outgoing pipeline steps.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addArkMessagingParticipant(
        this IServiceCollection services,
        MessagingParticipantDescriptor participant,
        IMessagingTransport transport,
        IMessagingDataBus dataBus,
        MessagingResourceManifest? resources,
        IMessagingTransportManagement? management,
        IReadOnlyList<Type>? outgoingStepTypes)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(participant);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(dataBus);
        if (string.Equals(participant.Identity, MessagingOutboxProcessor.Identity, StringComparison.Ordinal))
            throw new InvalidOperationException("The participant identity 'outbox-processor' is reserved.");
        if (resources?.Lifecycle == MessagingResourceLifecycle.CreateIfMissing
            && management is null)
        {
            throw new InvalidOperationException(
                "The selected messaging transport does not provide resource lifecycle management.");
        }

        if (services.Any(static service => service.ServiceType == typeof(MessagingParticipantDescriptor)))
            throw new InvalidOperationException("A messaging participant is already registered in this host.");

        services._addArkMessaging(transport, participant.Network);
        services._addArkMessagingDataBus(dataBus, participant.Network);
        services.AddSingleton(participant);
        services.AddSingleton(participant.Network);
        services.AddSingleton(participant.Registry);
        services.AddSingleton(participant.RetryPolicy);
        var payloadSender = participant.CreatePayloadSender(dataBus);
        services.AddSingleton(payloadSender);
        services._addArkMessagingBus(
            participant.Network,
            participant.Registry,
            payloadSender,
            participant.Identity,
            outgoingStepTypes);
        services.AddSingleton<IHostedService, MessagingParticipantStartupValidator>();
        if (resources?.Lifecycle == MessagingResourceLifecycle.CreateIfMissing)
        {
            services.AddSingleton(management!);
            services._addArkMessagingResourceLifecycle(resources);
        }
        return services;
    }

    private static void _validateDataBusLifetime(
        IMessagingDataBus dataBus,
        IEnumerable<MessagingNetworkOptions> networks)
    {
        var lifetime = dataBus switch
        {
            InMemoryMessagingDataBus inMemory =>
                inMemory.MinimumAttachmentLifetime.ToTimeSpan(),
            IMessagingDataBusAttachmentLifetime attachmentLifetime =>
                attachmentLifetime.MinimumAttachmentLifetime,
            _ => TimeSpan.Zero
        };
        if (lifetime <= TimeSpan.Zero)
            return;

        foreach (var network in networks)
        {
            if (network is null)
                throw new ArgumentNullException(nameof(networks));
            if (network.MaximumSchedulingDelay <= TimeSpan.Zero)
                continue;

            if (lifetime <= network.MaximumSchedulingDelay)
                throw new ArgumentOutOfRangeException(
                    nameof(dataBus),
                    $"The DataBus attachment lifetime must cover network '{network.NetworkIdentity}' maximum scheduling delay.");
        }

    }

    /// <summary>Registers the MessagePack and protobuf messaging codecs.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addMessagePackAndProtobufMessagingCodecs(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services._addMessagePackMessagingCodec();
        services._addProtobufMessagingCodec();
        return services;
    }

    /// <summary>Registers the MessagePack and protobuf codecs with a host resolver.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">The host MessagePack formatter factory chain.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addMessagePackAndProtobufMessagingCodecs(
        this IServiceCollection services,
        MessagePackFormatterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);

        services._addMessagePackMessagingCodec(factory);
        services._addProtobufMessagingCodec();
        return services;
    }

    // A Native AOT or trimmed host registers its own MessagePackFormatterFactory (built on DefaultAot) before this runs,
    // so the default chain is only resolved in JIT hosts, as StandardResolver was with MessagePack 3.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only resolved when the host registered no MessagePackFormatterFactory; AOT and trimmed hosts register one built on DefaultAot.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only resolved when the host registered no MessagePackFormatterFactory; AOT and trimmed hosts register one built on DefaultAot.")]
    private static MessagePackFormatterFactory _defaultMessagePackFactory(IServiceProvider _)
        => System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            ? MessagePackFormatterFactory.Default
            : throw new InvalidOperationException(
                "Native AOT hosts that use MessagePack messaging must register a MessagePackFormatterFactory built on MessagePackFormatterFactory.DefaultAot.");

    /// <summary>Registers the MessagePack messaging codec.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addMessagePackMessagingCodec(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(_defaultMessagePackFactory);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingCodec, MessagePackMessagingCodec>());
        return services;
    }

    /// <summary>Registers the MessagePack messaging codec with a host resolver.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">The host MessagePack formatter factory chain.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addMessagePackMessagingCodec(
        this IServiceCollection services,
        MessagePackFormatterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);

        services.Replace(ServiceDescriptor.Singleton(factory));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingCodec, MessagePackMessagingCodec>());
        return services;
    }

    /// <summary>Registers the protobuf messaging codec.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection _addProtobufMessagingCodec(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingCodec, ProtobufMessagingCodec>());
        return services;
    }
}

internal sealed class MessagingParticipantStartupValidator : IHostedService
{
    private readonly MessagingParticipantDescriptor _participant;
    private readonly IMessagingCodecRegistry _codecs;
    private readonly IServiceProvider _serviceProvider;

    public MessagingParticipantStartupValidator(
        MessagingParticipantDescriptor participant,
        IMessagingCodecRegistry codecs,
        IServiceProvider serviceProvider)
    {
        _participant = participant;
        _codecs = codecs;
        _serviceProvider = serviceProvider;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_serviceProvider.GetService<MessagingOutboxRegistration>()?.Mode == MessagingOutboxMode.DevelopmentPassthrough)
        {
            // A host without IHostEnvironment is refused too: the pass-through must not reach production by default.
            var environment = _serviceProvider.GetService<IHostEnvironment>();
            if (environment?.IsDevelopment() != true)
                throw new InvalidOperationException(
                    $"Messaging participant '{_participant.Identity}' uses the development outbox pass-through, which sends without atomicity, but the host environment is '{environment?.EnvironmentName ?? "not registered"}'. The pass-through is allowed only in the Development environment; use UseOutbox() in any other environment.");
        }
        MessagingJsonStartupValidation.ValidateDeclaredSerializers(
            _codecs,
            _participant.Serializers,
            _participant.Identity);
        if (_participant.Receives)
        {
            // The pipeline resolves IRequestProcessor on every delivery; fail here instead of dead-lettering each message.
            var scope = _serviceProvider.CreateAsyncScope();
            await using var _scope = scope.ConfigureAwait(false);
            if (scope.ServiceProvider.GetService<IRequestProcessor>() is null)
                throw new InvalidOperationException(
                    $"Messaging participant '{_participant.Identity}' receives messages, so a scoped IRequestProcessor must be registered (AddArkSolidProcessors registers it).");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

internal sealed record MessagingOutboxRegistration(MessagingOutboxMode Mode);

/// <summary>How a native bus handles sends made while an <see cref="Ark.Tools.Outbox.OutboxScope"/> is open.</summary>
/// <remarks>
/// The fluent composition sets it from <c>UseOutbox</c>; without it the bus uses <see cref="Enqueue"/>. A bus
/// constructed directly always uses <see cref="Enqueue"/>; <see cref="DevelopmentPassthrough"/> needs a composition,
/// whose host checks the environment.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1008:Enums should have zero value", Justification = "0 was the removed None; leaving it undefined makes a caller compiled against None fail validation instead of becoming Enqueue.")]
public enum MessagingOutboxMode
{
    // Values kept from when None was 0: a caller compiled against them must not land on the pass-through.
    /// <summary>Sends are staged in the scope's application outbox. The default.</summary>
    Enqueue = 1,

    /// <summary>Development only: the scope stages nothing and sends go straight to the transport.</summary>
    DevelopmentPassthrough = 2,
}
