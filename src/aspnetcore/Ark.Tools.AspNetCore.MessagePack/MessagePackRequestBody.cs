// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.
using MessagePack;

using Microsoft.AspNetCore.Mvc.Formatters;

namespace Ark.Tools.AspNetCore.MessagePackFormatter;

/// <summary>Reads a request body for the MessagePack input formatters.</summary>
internal static class MessagePackRequestBody
{
    // A message can contain a value of the body, which the client could make as large as the body itself.
    private const int _maxErrorLength = 300;

    /// <summary>Reads the body, and reports a body that cannot be read as a model state error.</summary>
    public static async Task<InputFormatterResult> ReadAsync(InputFormatterContext context, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.HttpContext.Request;
        var ctk = context.HttpContext.RequestAborted;

        try
        {
            var result = await MessagePackSerializer.DeserializeAsync(context.ModelType, request.Body, options, ctk).ConfigureAwait(false);
            return await InputFormatterResult.SuccessAsync(result).ConfigureAwait(false);
        }
        // IOException covers Kestrel's BadHttpRequestException (body too large, client gone), which keeps its own status.
        catch (Exception exception) when (exception is not (OperationCanceledException or IOException) && !_isHostError(exception))
        {
            // MVC shows the message of an InputFormatterException to the client, and a generic one for the other types.
            // The messages of MessagePack describe the body and name the limit that it exceeds.
            var message = exception.Message;
            var error = exception is MessagePackSerializationException
                ? new InputFormatterException(message.Length <= _maxErrorLength ? message : message[.._maxErrorLength] + "...", exception)
                : exception;
            context.ModelState.TryAddModelError(context.ModelName, error, context.Metadata);
            return await InputFormatterResult.FailureAsync().ConfigureAwait(false);
        }
    }

    // MessagePack 4 throws InvalidOperationException or NotSupportedException for a type that it cannot format.
    // The others are a bug, a deployment fault such as a missing native LZ4 library, or a server without memory.
    private static bool _isHostError(Exception exception)
        => exception is InvalidOperationException or NotSupportedException or NullReferenceException
            or TypeLoadException or TypeInitializationException or OutOfMemoryException;
}
