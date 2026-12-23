// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

namespace Ark.Tools.MediatorFramework;

/// <summary>Declares optional capabilities required by a messaging network.</summary>
[Flags]
public enum MessagingCapabilities
{
    /// <summary>No optional capabilities.</summary>
    None = 0,

    /// <summary>Participants can receive messages.</summary>
    SendReceive = 1,

    /// <summary>The network supports event publication and subscriptions.</summary>
    PubSub = 2,

    /// <summary>The network supports delayed sends.</summary>
    ScheduledSend = 4,

    /// <summary>The network delivers messages with the same ordering key one at a time, in the order they were sent.</summary>
    OrderedDelivery = 8
}
