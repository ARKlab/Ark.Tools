// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using MessagePack;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ark.Tools.MediatorFramework.MinimalApi;

/// <summary>Registers MessagePack support for generated Minimal API endpoints.</summary>
public static class ArkMessagePackServiceCollectionExtensions
{
    // The default of MessagePack 4.
    private const long _defaultMaxMessageSize = 64 * 1024 * 1024;

    /// <summary>
    /// Registers the MessagePack factory chain used by generated Minimal API endpoints and builds
    /// their serializer options once. Hosts with MessagePack endpoints must call it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">A factory chain that can format every MessagePack contract, for example
    /// <c>MessagePackFormatterFactory.Combine(myFactory, MessagePackFormatterFactory.Default)</c>.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagePack(this IServiceCollection services, MessagePackFormatterFactory factory)
    {
        return services.AddArkMessagePack(factory, _defaultMaxMessageSize);
    }

    /// <summary>
    /// Registers the MessagePack factory chain used by generated Minimal API endpoints, with a limit on
    /// the size of a request message.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">A factory chain that can format every MessagePack contract.</param>
    /// <param name="maxMessageSize">The largest message that a request can contain, in bytes. The other
    /// overload uses 64 MB. The server has its own limit on the size of the body.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArkMessagePack(this IServiceCollection services, MessagePackFormatterFactory factory, long maxMessageSize)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageSize);

        services.Replace(ServiceDescriptor.Singleton(factory));
        services.Replace(ServiceDescriptor.Singleton(new ArkMessagePackOptionsHolder(factory, maxMessageSize)));
        return services;
    }
}
