// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using MessagePack;

namespace Ark.Tools.MediatorFramework.MinimalApi;

/// <summary>Holds the MessagePack options built once from the host factory chain.</summary>
internal sealed class ArkMessagePackOptionsHolder
{
    public ArkMessagePackOptionsHolder(MessagePackFormatterFactory factory, long maxMessageSize)
    {
        Factory = factory;
        // MessagePack 4 reads untrusted data safely by default, so one instance serves both directions.
        Options = new MessagePackSerializerOptions(factory) { MaxBufferedMessageSize = maxMessageSize };
    }

    public MessagePackFormatterFactory Factory { get; }

    public MessagePackSerializerOptions Options { get; }
}
