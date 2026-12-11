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
        // MessagePack 4 serialization takes no token: stop before it when the caller already cancelled.
        ctk.ThrowIfCancellationRequested();
        try
        {
            MessagePackSerializer.Serialize(writer, value, _options);
        }
        catch (Exception exception) when (exception is not (MessagePackSerializationException or OperationCanceledException or IOException or MessagingFailFastException))
        {
            // MessagePack 4 no longer wraps formatter exceptions; keep the v3 contract for callers.
            throw new MessagePackSerializationException($"Failed to serialize contract '{typeof(T)}'.", exception);
        }
        await writer.FlushAsync(ctk).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<T> DeserializeAsync<T>(
        PipeReader reader,
        CancellationToken ctk)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(reader);
        T? result;
        try
        {
            result = await MessagePackSerializer
                .DeserializeAsync<T>(reader.AsStream(leaveOpen: true), _options, ctk)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (MessagePackSerializationException or OperationCanceledException or IOException or MessagingFailFastException))
        {
            // MessagePack 4 no longer wraps formatter exceptions; keep the v3 contract for callers. A fail-fast from the
            // payload stream (size limit, decompression) keeps its own reason.
            throw new MessagePackSerializationException($"Failed to deserialize contract '{typeof(T)}'.", exception);
        }

        return result ?? throw new MessagePackSerializationException(
            $"Payload deserialized to null for contract '{typeof(T)}'.");
    }
}
