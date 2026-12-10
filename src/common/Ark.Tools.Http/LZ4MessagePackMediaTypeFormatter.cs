// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using MessagePack;

using System.Net;
using System.Net.Http.Formatting;
using System.Net.Http.Headers;

namespace Ark.Tools.Http;


public sealed class LZ4MessagePackMediaTypeFormatter : MediaTypeFormatter
{
    private readonly MessagePackSerializerOptions _options;

    public static MediaTypeHeaderValue DefaultMediaType { get; } = new MediaTypeHeaderValue("application/x.msgpacklz4");

    [RequiresDynamicCode(Ex._messagePackDefaultRequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(Ex._messagePackDefaultRequiresUnreferencedCodeMessage)]
    public LZ4MessagePackMediaTypeFormatter()
        : this(MessagePackSerializerOptions.Default)
    {
    }

    public LZ4MessagePackMediaTypeFormatter(MessagePackFormatterFactory factory)
        : this(new MessagePackSerializerOptions(factory ?? throw new ArgumentNullException(nameof(factory))))
    {
    }

    internal LZ4MessagePackMediaTypeFormatter(MessagePackSerializerOptions options)
    {
        SupportedMediaTypes.Add(DefaultMediaType);

        _options = options.WithLz4Block();
    }

    // MessagePack 4 resolves formatters per buffer type only: an unsupported type fails when it is serialized.
    public override bool CanReadType(Type type) => type != null;

    public override bool CanWriteType(Type type) => type != null;

    public override Task WriteToStreamAsync(Type type, object? value, Stream writeStream, HttpContent content, TransportContext transportContext)
    {
        if (type == null)
        {
            throw new ArgumentNullException(nameof(type));
        }
        if (writeStream == null)
        {
            throw new ArgumentNullException(nameof(writeStream));
        }

        return MessagePackSerializer.SerializeAsync(type, writeStream, value, _options);
    }

    public override async Task<object?> ReadFromStreamAsync(Type type, Stream readStream, HttpContent content, IFormatterLogger formatterLogger)
    {
        if (type == null)
        {
            throw new ArgumentNullException(nameof(type));
        }
        if (readStream == null)
        {
            throw new ArgumentNullException(nameof(readStream));
        }

        return await MessagePackSerializer.DeserializeAsync(type, readStream, _options).ConfigureAwait(false);
    }
}