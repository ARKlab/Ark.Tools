// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>Contract routing metadata implemented by a generated messaging network.</summary>
public interface IMessagingContractRegistry
{
    /// <summary>
    /// Gets the generated network identity, which must remain stable for the lifetime of the implementation.
    /// </summary>
    string NetworkIdentity { get; }

    /// <summary>Gets the destination for a contract.</summary>
    /// <typeparam name="T">The contract type.</typeparam>
    string GetDestination<T>() where T : class;

    /// <summary>Gets the processing participant identity for a message.</summary>
    /// <typeparam name="T">The message contract type.</typeparam>
    string GetProcessorIdentity<T>() where T : class;

    /// <summary>Gets the publishing participant identity for an event.</summary>
    /// <typeparam name="T">The event contract type.</typeparam>
    string GetPublisherIdentity<T>() where T : class;

    /// <summary>Gets the owner-selected protocol for a contract.</summary>
    /// <typeparam name="T">The contract type.</typeparam>
    SerializationProtocol GetWireProtocol<T>() where T : class;

    /// <summary>Gets the current logical name for a contract.</summary>
    /// <typeparam name="T">The contract type.</typeparam>
    string GetLogicalName<T>() where T : class;

    /// <summary>Gets the ordering key of a message.</summary>
    /// <remarks>A key property that is <see langword="null"/> at run time gives an empty string, which is not a valid key.</remarks>
    /// <typeparam name="T">The contract type.</typeparam>
    /// <param name="message">The message.</param>
    /// <returns>The key in the invariant culture, or <see langword="null"/> when the contract has no ordering key.</returns>
    /// <exception cref="NotSupportedException">The registry does not support ordering keys.</exception>
    string? GetOrderingKey<T>(T message) where T : class
    {
        throw new NotSupportedException("The contract registry does not support ordering keys.");
    }

    /// <summary>Gets whether a message is sent to a queue with ordered delivery.</summary>
    /// <typeparam name="T">The contract type.</typeparam>
    /// <returns><see langword="true"/> when the processing participant asks for ordered delivery.</returns>
    /// <exception cref="NotSupportedException">The registry does not support ordering keys.</exception>
    bool HasOrderedDestination<T>() where T : class
    {
        throw new NotSupportedException("The contract registry does not support ordering keys.");
    }
}
