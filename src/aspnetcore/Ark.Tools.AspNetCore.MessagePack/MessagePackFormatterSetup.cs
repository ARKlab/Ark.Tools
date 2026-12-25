// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using MessagePack;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Ark.Tools.AspNetCore.MessagePackFormatter;

/// <summary>The limits of the formatters that <c>AddMessagePackFormatter</c> adds.</summary>
internal sealed class MessagePackFormatterLimits
{
    /// <summary>The largest message that a request can contain, after decompression. The default is the one of MessagePack 4.</summary>
    public long MaxMessageSize { get; set; } = Lz4BlockProcessor.DefaultMaxDecompressedSize;
}

[UnconditionalSuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by dependency injection")]
internal sealed class MessagePackFormatterSetup : IConfigureOptions<MvcOptions>
{
    private readonly MessagePackFormatterFactory _factory;
    private readonly MessagePackSerializerOptions _options;

    public MessagePackFormatterSetup(MessagePackFormatterFactory factory, IOptions<MessagePackFormatterLimits> limits)
    {
        _factory = factory;
        // One options instance, so the four formatters share the resolver's formatter cache.
        _options = new MessagePackSerializerOptions(factory) { MaxBufferedMessageSize = limits.Value.MaxMessageSize };
    }

    public void Configure(MvcOptions opt)
    {
        opt.FormatterMappings.SetMediaTypeMappingForFormat("mplz4", MediaTypeHeaderValue.Parse("application/x.msgpacklz4"));
        opt.FormatterMappings.SetMediaTypeMappingForFormat("mp", MediaTypeHeaderValue.Parse("application/x-msgpack"));

        opt.OutputFormatters.Add(new MessagePackOutputFormatter(_options, _factory));
        opt.InputFormatters.Add(new MessagePackInputFormatter(_options, _factory));

        opt.OutputFormatters.Add(new LZ4MessagePackOutputFormatter(_options, _factory));
        opt.InputFormatters.Add(new LZ4MessagePackInputFormatter(_options, _factory, _options.MaxBufferedMessageSize));
    }
}