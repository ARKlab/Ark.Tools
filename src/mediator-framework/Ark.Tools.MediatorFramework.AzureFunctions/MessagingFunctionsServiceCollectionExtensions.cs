// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Azure.Storage.Queues;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.AzureFunctions;

/// <summary>Identifies the Azure transport composed by a Functions messaging host.</summary>
public enum MessagingFunctionsRuntimeTransport
{
    /// <summary>Azure Service Bus.</summary>
    AzureServiceBus,

    /// <summary>Azure Storage Queue.</summary>
    AzureStorageQueue
}

/// <summary>Composes generated messaging participants in Azure Functions hosts.</summary>
internal static class MessagingFunctionsServiceCollectionExtensions
{
    /// <summary>
    /// Composes the generated participant with an Azure transport selected from configuration.
    /// </summary>
    /// <param name="services">The Functions service collection.</param>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="manifest">The generated Functions messaging manifest.</param>
    /// <param name="dataBus">The shared network DataBus.</param>
    /// <param name="transport">The runtime Azure transport selection.</param>
    /// <param name="storageQueueHostSettings">Effective Queue host settings, when applicable.</param>
    /// <param name="serviceBusOptions">
    /// Entity-shaping options for Service Bus provisioning, or <see langword="null"/> for the
    /// defaults. Bind these from configuration to reshape a deployment without a rebuild.
    /// </param>
    /// <param name="outbox">How the participant's bus handles sends made in an open outbox scope.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagingFunctionsHost(
        this IServiceCollection services,
        IConfiguration configuration,
        MessagingFunctionsManifest manifest,
        IMessagingDataBus dataBus,
        MessagingFunctionsRuntimeTransport transport,
        StorageQueueFunctionsHostSettings? storageQueueHostSettings = null,
        ServiceBusMessagingOptions? serviceBusOptions = null,
        MessagingOutboxMode outbox = MessagingOutboxMode.Enqueue)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(dataBus);
        if (!Enum.IsDefined(outbox))
            throw new ArgumentOutOfRangeException(nameof(outbox), outbox, "Unknown messaging outbox mode.");

        return transport switch
        {
            MessagingFunctionsRuntimeTransport.AzureServiceBus =>
                _addServiceBus(services, configuration, manifest, dataBus, serviceBusOptions, outbox),
            MessagingFunctionsRuntimeTransport.AzureStorageQueue =>
                _addStorageQueue(
                    services,
                    configuration,
                    manifest,
                    dataBus,
                    storageQueueHostSettings,
                    outbox),
            _ => throw new ArgumentOutOfRangeException(nameof(transport))
        };
    }

    /// <summary>
    /// Composes a generated participant over application-created transport services.
    /// </summary>
    /// <param name="services">The Functions service collection.</param>
    /// <param name="manifest">The generated Functions messaging manifest.</param>
    /// <param name="transport">The application-created transport.</param>
    /// <param name="dataBus">The shared network DataBus.</param>
    /// <param name="management">Optional resource-management seam.</param>
    /// <param name="queueServiceClient">The Queue service client used by Storage Queue settlement.</param>
    /// <param name="storageQueueHostSettings">Effective Queue host settings, when applicable.</param>
    /// <param name="outbox">How the participant's bus handles sends made in an open outbox scope.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagingFunctionsHost(
        this IServiceCollection services,
        MessagingFunctionsManifest manifest,
        IMessagingTransport transport,
        IMessagingDataBus dataBus,
        IMessagingTransportManagement? management = null,
        QueueServiceClient? queueServiceClient = null,
        StorageQueueFunctionsHostSettings? storageQueueHostSettings = null,
        MessagingOutboxMode outbox = MessagingOutboxMode.Enqueue)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(dataBus);
        if (!Enum.IsDefined(outbox))
            throw new ArgumentOutOfRangeException(nameof(outbox), outbox, "Unknown messaging outbox mode.");
        if (services.Any(static service => service.ServiceType == typeof(MessagingOutboxProcessor)))
        {
            throw new InvalidOperationException(
                "Azure Functions cannot host the native messaging outbox processor.");
        }
        if (services.Any(static service => service.ServiceType == typeof(IBus)))
        {
            throw new InvalidOperationException(
                "Azure Functions native messaging cannot be mixed with another bus adapter.");
        }

        _validateManifest(manifest, transport);
        var descriptor = manifest.Descriptor!;
        _validateHandlers(services, descriptor);
        _registerSteps(services, manifest.IncomingSteps);
        _registerSteps(services, manifest.OutgoingSteps);
        management ??= transport as IMessagingTransportManagement;
        services._addArkMessagingOutbox(outbox);
        services._addArkMessagingParticipant(
            descriptor,
            transport,
            dataBus,
            manifest.Resources,
            management,
            manifest.OutgoingSteps);
        services.AddSingleton(manifest);
        services.AddSingleton(MessagingTriggeredHostMarker.Instance);

        if (!descriptor.Receives)
            return services;

        if (transport is StorageQueueMessagingTransport)
        {
            if (queueServiceClient is null)
                throw new InvalidOperationException(
                    "Storage Queue Functions composition requires the QueueServiceClient used for settlement.");
            services.AddSingleton(queueServiceClient);
            if (storageQueueHostSettings is not null)
            {
                services.AddSingleton(storageQueueHostSettings);
                services.AddSingleton<IHostedService, StorageQueueFunctionsHostSettingsValidator>();
            }
            else if (manifest.StrictStorageQueueHostSettings)
            {
                throw new InvalidOperationException(
                    "Strict Storage Queue composition requires effective host settings.");
            }
        }

        if (descriptor.OrderedDelivery)
        {
            var maximumDeliveryDuration = MessagingSettlement._getMaximumDeliveryDuration(descriptor.RetryPolicy);
            services.AddSingleton(new ServiceBusOrderedFunctionsDispatcher(
                maximumDeliveryDuration,
                MessagingSettlement._getMaximumDeliveryCount(descriptor.RetryPolicy)));
            services.AddSingleton<IHostedService>(serviceProvider => new OrderedFunctionsHostSettingsValidator(
                manifest,
                maximumDeliveryDuration,
                serviceProvider.GetRequiredService<IConfiguration>()));
        }

        services.AddSingleton(serviceProvider => new MessagingHeaderProcessor(
            serviceProvider.GetRequiredService<IMessagingCodecRegistry>(),
            descriptor.Network.NetworkIdentity));
        services.AddSingleton(serviceProvider => new MessagingPayloadReceiver(
            serviceProvider.GetRequiredService<IMessagingDataBus>(),
            descriptor.Network));
        services.AddSingleton(serviceProvider => new MessagingDispatcher(
            serviceProvider.GetRequiredService<MessagingHeaderProcessor>(),
            serviceProvider.GetRequiredService<MessagingPayloadReceiver>(),
            descriptor.RetryPolicy,
            serviceProvider.GetRequiredService<IMessagingPipelineProcessor>(),
            (logicalName, payload, processor, requestProcessor, ctk) =>
                descriptor.Dispatch!(logicalName, payload, processor, requestProcessor, ctk),
            descriptor.DispatchFailed is null
                ? null
                : (logicalName, payload, deliveryCount, error, processor, ctk) =>
                    descriptor.DispatchFailed(
                        logicalName,
                        payload,
                        deliveryCount,
                        error,
                        processor,
                        ctk),
            manifest.IncomingSteps));

        return services;
    }

    private static IServiceCollection _addServiceBus(
        IServiceCollection services,
        IConfiguration configuration,
        MessagingFunctionsManifest manifest,
        IMessagingDataBus dataBus,
        ServiceBusMessagingOptions? serviceBusOptions,
        MessagingOutboxMode outbox)
    {
        serviceBusOptions ??= new ServiceBusMessagingOptions();
        serviceBusOptions.Validate();
        var connection = configuration[manifest.ConnectionConfigurationKey];
        var fullyQualifiedNamespace = configuration[
            string.Concat(manifest.ConnectionConfigurationKey, ":fullyQualifiedNamespace")];
#pragma warning disable CA2000 // The registered transport owns the client and the service provider owns the transport.
        ServiceBusClient client;
        ServiceBusAdministrationClient administration;
        var administrationConnection = _serviceBusAdministrationConnectionString(
            configuration,
            manifest.ConnectionConfigurationKey);
        if (!string.IsNullOrWhiteSpace(connection) && _isConnectionString(connection))
        {
            client = new ServiceBusClient(connection);
            administration = new ServiceBusAdministrationClient(administrationConnection ?? connection);
        }

        else
        {
            var serviceNamespace = !string.IsNullOrWhiteSpace(fullyQualifiedNamespace)
                ? fullyQualifiedNamespace
                : connection;
            if (string.IsNullOrWhiteSpace(serviceNamespace))
                throw _missingConfiguration(
                    manifest.ConnectionConfigurationKey,
                    "fullyQualifiedNamespace");
            var credential = _createCredential(
                configuration,
                manifest.ConnectionConfigurationKey,
                manifest.ManagedIdentityConfigurationKey);
            client = new ServiceBusClient(serviceNamespace, credential);
            administration = administrationConnection is null
                ? new ServiceBusAdministrationClient(serviceNamespace, credential)
                : new ServiceBusAdministrationClient(administrationConnection);
        }

        var transport = new ServiceBusMessagingTransport(client, lockDuration: serviceBusOptions.LockDuration);
        services.AddArkMessagingFunctionsHost(
            manifest,
            transport,
            dataBus,
            new ServiceBusTransportManagement(administration, serviceBusOptions)
            {
                // The emulator accepts no more, and an ordered queue asks for more.
                _deliveryCountLimit = _isEmulator(administrationConnection) ? 10 : int.MaxValue
            },
            outbox: outbox);
        services.AddSingleton<IHostedService>(_ => new ServiceBusTransportLifetime(transport));
        return services;
#pragma warning restore CA2000
    }

    private static IServiceCollection _addStorageQueue(
        IServiceCollection services,
        IConfiguration configuration,
        MessagingFunctionsManifest manifest,
        IMessagingDataBus dataBus,
        StorageQueueFunctionsHostSettings? hostSettings,
        MessagingOutboxMode outbox)
    {
        var connection = configuration[manifest.ConnectionConfigurationKey];
        var queueServiceUri = configuration[
            string.Concat(manifest.ConnectionConfigurationKey, ":queueServiceUri")];
        QueueServiceClient client;
        StorageQueueMessagingTransport transport;
        if (!string.IsNullOrWhiteSpace(queueServiceUri))
        {
            if (!Uri.TryCreate(queueServiceUri, UriKind.Absolute, out var serviceUri))
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Messaging transport configuration '{0}:queueServiceUri' must be an absolute URI.",
                        manifest.ConnectionConfigurationKey));
            TokenCredential credential = _createCredential(
                configuration,
                manifest.ConnectionConfigurationKey,
                manifest.ManagedIdentityConfigurationKey);
            client = new QueueServiceClient(serviceUri, credential);
            transport = new StorageQueueMessagingTransport(
                serviceUri,
                credential,
                manifest.Descriptor!.RetryPolicy.MaximumHandlerDuration,
                manifest.Descriptor.RetryPolicy.RetryDelay);
        }
        else if (Uri.TryCreate(connection, UriKind.Absolute, out var serviceUri))
        {
            TokenCredential credential = _createCredential(
                configuration,
                manifest.ConnectionConfigurationKey,
                manifest.ManagedIdentityConfigurationKey);
            client = new QueueServiceClient(serviceUri, credential);
            transport = new StorageQueueMessagingTransport(
                serviceUri,
                credential,
                manifest.Descriptor!.RetryPolicy.MaximumHandlerDuration,
                manifest.Descriptor.RetryPolicy.RetryDelay);
        }
        else if (string.IsNullOrWhiteSpace(connection))
        {
            throw _missingConfiguration(
                manifest.ConnectionConfigurationKey,
                "queueServiceUri");
        }
        else
        {
            client = new QueueServiceClient(connection);
            transport = new StorageQueueMessagingTransport(
                connection,
                manifest.Descriptor!.RetryPolicy.MaximumHandlerDuration,
                manifest.Descriptor.RetryPolicy.RetryDelay);
        }

        return services.AddArkMessagingFunctionsHost(
            manifest,
            transport,
            dataBus,
            transport,
            client,
            hostSettings,
            outbox);
    }

    private static void _validateManifest(
        MessagingFunctionsManifest manifest,
        IMessagingTransport transport)
    {
        var descriptor = manifest.Descriptor
            ?? throw new InvalidOperationException(
                "The Functions messaging manifest does not contain generated participant composition metadata.");
        if (manifest.Participant != descriptor.ParticipantType)
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Composed participant '{0}' does not match generated binding '{1}'.",
                    descriptor.ParticipantType,
                    manifest.Participant));
        }
        if (manifest.Network != descriptor.Network.NetworkType)
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Composed network '{0}' does not match generated binding '{1}'.",
                    descriptor.Network.NetworkType,
                    manifest.Network));
        }

        descriptor.Network.Validate(transport.Capabilities);
        if (!descriptor.Receives)
            return;
        if (transport is InMemoryMessagingTransport)
            throw new InvalidOperationException(
                "Azure Functions cannot host the InMemory receive transport.");

        var composedBinding = transport switch
        {
            ServiceBusMessagingTransport => MessagingFunctionsTriggerBinding.ServiceBus,
            StorageQueueMessagingTransport => MessagingFunctionsTriggerBinding.StorageQueue,
            _ => throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Transport '{0}' is not supported by Azure Functions messaging composition.",
                    transport.GetType()))
        };
        if (manifest.TriggerBinding != composedBinding)
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Composed transport '{0}' does not match generated trigger binding '{1}'.",
                    composedBinding,
                    manifest.TriggerBinding));
        }
    }

    private static void _validateHandlers(
        IServiceCollection services,
        MessagingParticipantDescriptor descriptor)
    {
        var verifier = services
            .FirstOrDefault(static service => service.ServiceType == typeof(IMediatorHandlerRegistrationVerifier))
            ?.ImplementationInstance as IMediatorHandlerRegistrationVerifier;

        foreach (var handlerServiceType in descriptor.HandlerServiceTypes)
        {
            var isRegistered = services.Any(service => service.ServiceType == handlerServiceType)
                || (verifier is not null && verifier.IsRegistered(handlerServiceType));
            if (!isRegistered)
            {
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Messaging handler service '{0}' is not registered in the application container.",
                        handlerServiceType));
            }
        }
    }

    // ponytail: pipeline step types are generated/known at compile time by the source generator,
    // which preserves their public constructors; IL2072 suppression documents that guarantee.
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Pipeline step types are preserved by the generated manifest.")]
    private static void _registerSteps(IServiceCollection services, IEnumerable<Type> stepTypes)
    {
        ArgumentNullException.ThrowIfNull(stepTypes);
        foreach (var stepType in stepTypes)
            services.TryAddScoped(stepType, stepType);
    }

    /// <summary>Resolves the connection string that Service Bus resource provisioning uses.</summary>
    /// <remarks>
    /// The optional <c>&lt;connection key&gt;:administrationConnectionString</c> setting overrides the
    /// data-plane connection for administration, for example for the local emulator, which serves
    /// administration on a separate port. Without it, a connection string at the connection key serves
    /// both, and a namespace is administered with the same token credential as the data plane.
    /// </remarks>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="connectionConfigurationKey">The Functions connection setting name.</param>
    /// <returns>
    /// The administration connection string, or <see langword="null"/> when administration uses the
    /// token credential.
    /// </returns>
    internal static string? _serviceBusAdministrationConnectionString(
        IConfiguration configuration,
        string connectionConfigurationKey)
    {
        var administration = configuration[
            string.Concat(connectionConfigurationKey, ":administrationConnectionString")];
        if (!string.IsNullOrWhiteSpace(administration))
            return administration;

        var connection = configuration[connectionConfigurationKey];
        return !string.IsNullOrWhiteSpace(connection) && _isConnectionString(connection)
            ? connection
            : null;
    }

    private static bool _isEmulator(string? connection)
    {
        return connection?.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool _isConnectionString(string value)
    {
        return value.Contains('=', StringComparison.Ordinal);
    }

    private static TokenCredential _createCredential(
        IConfiguration configuration,
        string connectionConfigurationKey,
        string? managedIdentityConfigurationKey)
    {
        var clientId = configuration[
            managedIdentityConfigurationKey
                ?? string.Concat(connectionConfigurationKey, ":clientId")];
        return new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            ManagedIdentityClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId
        });
    }

    private static InvalidOperationException _missingConfiguration(
        string connectionConfigurationKey,
        string identitySetting)
    {
        return new InvalidOperationException(
            string.Format(
                CultureInfo.InvariantCulture,
                "Messaging transport configuration '{0}' or '{0}:{1}' is required.",
                connectionConfigurationKey,
                identitySetting));
    }

    private sealed class ServiceBusTransportLifetime : IHostedService, IAsyncDisposable
    {
        private readonly ServiceBusMessagingTransport _transport;
        private int _disposed;

        public ServiceBusTransportLifetime(ServiceBusMessagingTransport transport)
        {
            _transport = transport;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await DisposeAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _transport.DisposeAsync().ConfigureAwait(false);
        }
    }
}
