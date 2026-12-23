// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.Outbox;

/// <summary>An outbox context that can keep the order of the outbox when several processors run.</summary>
public interface IOutboxExclusiveContext : IOutboxContextCore
{
    /// <summary>Peek-locks a batch of messages as the only processor of the outbox.</summary>
    /// <remarks>
    /// The context stays the only processor until it commits or is disposed. It does not skip a message that another
    /// transaction has locked, so the messages leave in the order in which they were stored.
    /// </remarks>
    /// <param name="messageCount">The maximum number of messages.</param>
    /// <param name="ctk">The cancellation token.</param>
    /// <returns>The first messages of the outbox, or no messages when another processor is active.</returns>
    Task<IEnumerable<OutboxMessage>> PeekLockMessagesExclusiveAsync(
        int messageCount = 10,
        CancellationToken ctk = default);
}
