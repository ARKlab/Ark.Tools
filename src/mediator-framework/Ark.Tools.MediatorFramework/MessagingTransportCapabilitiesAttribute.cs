// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.MediatorFramework;

/// <summary>States at compile time which optional capabilities a messaging transport supports.</summary>
/// <remarks>
/// Put it on a transport class, and on each method that selects a transport inside
/// <c>ConfigureArkMessaging</c>. An analyzer compares it with <see cref="MessagingNetworkAttribute.Requires"/>.
/// Keep it equal to the <c>Capabilities</c> of the transport, which startup still validates.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class MessagingTransportCapabilitiesAttribute : Attribute
{
    /// <summary>Creates the statement.</summary>
    /// <param name="capabilities">The capabilities that the transport supports.</param>
    public MessagingTransportCapabilitiesAttribute(MessagingCapabilities capabilities)
    {
        Capabilities = capabilities;
    }

    /// <summary>Gets the capabilities that the transport supports.</summary>
    public MessagingCapabilities Capabilities { get; }
}
