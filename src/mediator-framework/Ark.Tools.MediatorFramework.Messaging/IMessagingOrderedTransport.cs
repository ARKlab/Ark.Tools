// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>A transport that can deliver the messages of one ordering key one at a time and in order.</summary>
/// <remarks>
/// A transport that reports <see cref="MessagingCapabilities.OrderedDelivery"/> implements this interface. It copies
/// <see cref="MessagingHeaders.OrderingKey"/> to its native key when it sends.
/// </remarks>
public interface IMessagingOrderedTransport : IMessagingTransport
{
    /// <summary>Creates the source of a participant that asks for ordered delivery.</summary>
    /// <remarks>
    /// The source never returns a delivery while an earlier delivery of the same key is not settled. An abandoned or
    /// expired message stays the first of its key and holds it, also during a retry delay. Each start of a handler
    /// uses one attempt, also when the process stops before the settlement. The transport owns the source. Create the
    /// source before the first receive from the queue.
    /// </remarks>
    /// <param name="queue">The participant queue.</param>
    /// <param name="maximumDeliveryDuration">
    /// The longest time from the return of a delivery to its settlement. The source stops waiting for a delivery that
    /// takes longer, for example because its handler ignores the cancellation token.
    /// </param>
    /// <returns>The ordered source.</returns>
    IMessagingMessageSource CreateOrderedSource(string queue, TimeSpan maximumDeliveryDuration);
}
