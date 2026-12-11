// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using MessagePack;

using Microsoft.AspNetCore.Mvc.Formatters;


namespace Ark.Tools.AspNetCore.MessagePackFormatter;


public sealed class LZ4MessagePackOutputFormatter : OutputFormatter
{
    const string _contentType = "application/x.msgpacklz4";

    readonly MessagePackSerializerOptions _options;
    readonly MessagePackTypeSupport _typeSupport;

    [RequiresDynamicCode(Ex._messagePackDefaultRequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(Ex._messagePackDefaultRequiresUnreferencedCodeMessage)]
    public LZ4MessagePackOutputFormatter()
        : this(MessagePackSerializerOptions.Default, MessagePackFormatterFactory.Default)
    {
    }

    public LZ4MessagePackOutputFormatter(MessagePackFormatterFactory factory)
        : this(new MessagePackSerializerOptions(factory ?? throw new ArgumentNullException(nameof(factory))), factory)
    {
    }

    public LZ4MessagePackOutputFormatter(MessagePackSerializerOptions options)
        : this(options, null)
    {
    }

    internal LZ4MessagePackOutputFormatter(MessagePackSerializerOptions options, MessagePackFormatterFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(options);
        _typeSupport = new MessagePackTypeSupport(factory);
        SupportedMediaTypes.Add(_contentType);

        _options = options.WithLz4Block();
    }

    protected override bool CanWriteType(Type? type)
    {
        return type != null && _typeSupport.CanFormat(type);
    }

    public override Task WriteResponseBodyAsync(OutputFormatterWriteContext context)
    {
        if (context.Object == null)
        {
            var writer = context.HttpContext.Response.BodyWriter;
            if (writer == null)
            {
                context.HttpContext.Response.Body.WriteByte(MessagePackCode.Nil);
                return Task.CompletedTask;
            }

            var span = writer.GetSpan(1);
            span[0] = MessagePackCode.Nil;
            writer.Advance(1);
            return writer.FlushAsync(context.HttpContext.RequestAborted).AsTask();
        }
        else
        {
            var objectType = context.ObjectType == null || context.ObjectType == typeof(object) ? context.Object.GetType() : context.ObjectType;

            var writer = context.HttpContext.Response.BodyWriter;
            if (writer == null)
            {
                return MessagePackSerializer.SerializeAsync(objectType, context.HttpContext.Response.Body, context.Object, _options, context.HttpContext.RequestAborted);
            }

            // MessagePack 4 serialization takes no token: skip the work for a request that is already aborted.
            context.HttpContext.RequestAborted.ThrowIfCancellationRequested();
            MessagePackSerializer.Serialize(objectType, writer, context.Object, _options);
            return writer.FlushAsync(context.HttpContext.RequestAborted).AsTask();
        }
    }

}