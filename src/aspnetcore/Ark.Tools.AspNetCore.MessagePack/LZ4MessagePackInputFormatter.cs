// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 

using MessagePack;

using Microsoft.AspNetCore.Mvc.Formatters;


namespace Ark.Tools.AspNetCore.MessagePackFormatter;

public sealed class LZ4MessagePackInputFormatter : InputFormatter
{
    const string _contentType = "application/x.msgpacklz4";

    readonly MessagePackSerializerOptions _options;

    [RequiresDynamicCode(Ex._messagePackDefaultRequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(Ex._messagePackDefaultRequiresUnreferencedCodeMessage)]
    public LZ4MessagePackInputFormatter()
        : this(MessagePackSerializerOptions.Default)
    {
    }

    public LZ4MessagePackInputFormatter(MessagePackFormatterFactory factory)
        : this(new MessagePackSerializerOptions(factory ?? throw new ArgumentNullException(nameof(factory))))
    {
    }

    public LZ4MessagePackInputFormatter(MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        SupportedMediaTypes.Add(_contentType);

        _options = options.WithLz4Block();
    }

    public override async Task<InputFormatterResult> ReadRequestBodyAsync(InputFormatterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.HttpContext.Request;
        var ctk = context.HttpContext.RequestAborted;

        var result = await MessagePackSerializer.DeserializeAsync(context.ModelType, request.Body, _options, ctk).ConfigureAwait(false);
        return await InputFormatterResult.SuccessAsync(result).ConfigureAwait(false);
    }
}