// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.
using MessagePack;

using SerializerFoundation;

using System.Collections.Concurrent;

namespace Ark.Tools.AspNetCore.MessagePackFormatter;

/// <summary>Answers whether a factory chain serves a type, so content negotiation can fall back to another formatter.</summary>
internal sealed class MessagePackTypeSupport
{
    private readonly MessagePackFormatterFactory? _factory;
    private readonly ConcurrentDictionary<Type, bool> _cache = new();

    // A null factory means the options came from the caller: MessagePack 4 cannot tell from options alone, so accept every type.
    public MessagePackTypeSupport(MessagePackFormatterFactory? factory) => _factory = factory;

    // Any buffer pair answers the question: a chain serves a type for all buffers or for none.
    public bool CanFormat(Type type)
        => _factory is null || _cache.GetOrAdd(
            type,
            static (t, f) => f.CreateFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer>(t) is not null,
            _factory);
}
