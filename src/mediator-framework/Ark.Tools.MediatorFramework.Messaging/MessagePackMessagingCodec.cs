// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.IO.Pipelines;

using MessagePack;

namespace Ark.Tools.MediatorFramework.Messaging;

/// <summary>MessagePack codec over a host-registered formatter factory chain.</summary>
public sealed class MessagePackMessagingCodec : IMessagingCodec
{
    // MessagePack 4 reads untrusted data safely by default, so one instance serves both directions.
    private readonly MessagePackSerializerOptions _options;

    /// <summary>Creates a codec from a host-registered formatter factory chain.</summary>
    /// <param name="factory">The formatter factory chain.</param>
    public MessagePackMessagingCodec(MessagePackFormatterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _options = new MessagePackSerializerOptions(factory);
    }

    /// <inheritdoc />
    public string ContentType => "application/x-msgpack";

    /// <inheritdoc />
    public SerializationProtocol Protocol => SerializationProtocol.MessagePack;

    /// <inheritdoc />
    public async Task SerializeAsync<T>(
        T value,
        PipeWriter writer,
        CancellationToken ctk)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        // MessagePack buffers the whole message either way; writing to the pipe skips its private copy.
        MessagePackSerializer.Serialize(writer, value, _options);
        await writer.FlushAsync(ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<T> DeserializeAsync<T>(
        PipeReader reader,
        CancellationToken ctk)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(reader);
        return await MessagePackSerializer
            .DeserializeAsync<T>(reader.AsStream(leaveOpen: true), _options, ctk)
            .ConfigureAwait(false)
            ?? throw new MessagePackSerializationException(
                $"Payload deserialized to null for contract '{typeof(T)}'.");
    }
}
