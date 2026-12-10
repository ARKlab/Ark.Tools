// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using MessagePack;

using SerializerFoundation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Ark.Tools.MediatorFramework.MinimalApi;

/// <summary>Minimal API helpers for MessagePack request and response serialization.</summary>
[SuppressMessage("Naming", "CA1711", Justification = "The Ex suffix is part of the public Ark extension API naming convention.")]
public static class ArkMessagePackEx
{
    private const string _messagePackMediaType = "application/x-msgpack";

    /// <summary>Reads a request using MessagePack or JSON content negotiation.</summary>
    /// <typeparam name="TRequest">The request type accepted by the handler.</typeparam>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The deserialized request, or <see langword="null"/> for an empty body.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown when the host's HTTP JSON options have no metadata for <typeparamref name="TRequest"/>.
    /// </exception>
    public static async Task<TRequest?> ReadRequestAsync<TRequest>(
        HttpContext context,
        CancellationToken cancellationToken)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(context);

        return _isMessagePack(context.Request.ContentType)
            ? await _readMessagePackAsync<TRequest>(context, cancellationToken).ConfigureAwait(false)
            : await context.Request.ReadFromJsonAsync(
                (System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest>)context.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                    .Value.SerializerOptions.GetTypeInfo(typeof(TRequest)),
                cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TRequest?> _readMessagePackAsync<TRequest>(HttpContext context, CancellationToken cancellationToken)
    {
        var options = _getDeserializationOptions(context);
        try
        {
            return await MessagePackSerializer.DeserializeAsync<TRequest>(
                context.Request.Body,
                options,
                cancellationToken).ConfigureAwait(false);
        }
        // IOException covers Kestrel's BadHttpRequestException (body too large, client gone), which keeps its own status.
        catch (Exception exception) when (exception is not (MessagePackSerializationException or OperationCanceledException or IOException))
        {
            // MessagePack 4 no longer wraps formatter exceptions (for example a value object rejecting its value);
            // restore the v3 contract so generated endpoints answer 400 instead of 500.
            throw new MessagePackSerializationException($"Failed to deserialize {typeof(TRequest)}.", exception);
        }
    }

    /// <summary>Validates the MessagePack formatters required by generated endpoints.</summary>
    /// <param name="services">The application service provider.</param>
    /// <param name="validators">Formatter validations generated for MessagePack contracts.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when one or more contract formatters cannot be resolved.
    /// </exception>
    public static void ValidateMessagePackContracts(
        IServiceProvider services,
        params Action<MessagePackFormatterFactory>[] validators)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(validators);

        var factory = _getOptions(services).Factory;
        var failures = new List<string>();
        foreach (var validator in validators)
        {
            try
            {
                validator(factory);
            }
            catch (Exception exception) when (exception is MessagePackSerializationException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                failures.Add(exception.Message);
            }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(
                "MessagePack formatter validation failed: " + string.Join("; ", failures));
    }

    /// <summary>Validates that the configured factory chain has a formatter for a contract type.</summary>
    /// <typeparam name="T">The MessagePack contract type.</typeparam>
    /// <param name="factory">The configured formatter factory chain.</param>
    /// <exception cref="InvalidOperationException">Thrown when no factory in the chain serves <typeparamref name="T"/>.</exception>
    public static void ValidateMessagePackFormatter<T>(MessagePackFormatterFactory factory)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        // Any buffer pair answers the question: a chain serves a type for all buffers or for none.
        if (factory.CreateFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer>(typeof(T)) is null)
            throw new InvalidOperationException($"No MessagePack formatter is registered for {typeof(T)}.");
    }

    /// <summary>Writes a response using the client's preferred JSON or MessagePack format.</summary>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="response">The response value.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <param name="successStatusCode">The status code for a non-null response.</param>
    /// <param name="nullResultStatusCode">The status code for a null response.</param>
    /// <returns>An HTTP result using the negotiated response format.</returns>
    public static IResult WriteResponse<TResponse>(
        HttpContext context,
        TResponse response,
        CancellationToken cancellationToken,
        int successStatusCode = StatusCodes.Status200OK,
        int nullResultStatusCode = StatusCodes.Status204NoContent)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (response is null)
            return Results.StatusCode(nullResultStatusCode);

        if (!_prefersMessagePack(context.Request.Headers.Accept))
            return ArkGeneratedEndpoint.Json(response, successStatusCode);

        return new MessagePackResult<TResponse>(response, _getOptions(context).Options, successStatusCode, cancellationToken);
    }

    /// <summary>Buffers and writes a streaming response as one MessagePack array.</summary>
    /// <typeparam name="T">The streamed element type.</typeparam>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="response">The response sequence.</param>
    /// <param name="maxStreamedItems">The maximum number of items to buffer, or zero for unlimited.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <param name="successStatusCode">The status code for the response.</param>
    /// <returns>An HTTP result containing the buffered MessagePack array.</returns>
    public static async Task<IResult> WriteStreamingResponseAsync<T>(
        HttpContext context,
        IAsyncEnumerable<T> response,
        int maxStreamedItems,
        CancellationToken cancellationToken,
        int successStatusCode = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(response);

        var items = new List<T>();
        // ponytail: MessagePack requires a top-level array length, so this is an intentionally
        // bounded buffer. A length-prefixed message stream with a distinct content type is the
        // upgrade path for genuinely unbounded MessagePack responses.
        await foreach (var item in response.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (maxStreamedItems > 0 && items.Count >= maxStreamedItems)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "STREAM_ITEM_LIMIT_EXCEEDED",
                    detail: "The streaming response exceeded the configured item limit of " + maxStreamedItems + ".");
            }

            items.Add(item);
        }

        return new MessagePackResult<List<T>>(items, _getOptions(context).Options, successStatusCode, cancellationToken);
    }

    /// <summary>Checks whether a generated endpoint should use MessagePack.</summary>
    /// <param name="accept">The HTTP Accept header.</param>
    /// <returns><see langword="true"/> when MessagePack is preferred.</returns>
    public static bool PrefersMessagePackForGeneratedEndpoint(string? accept)
        => _prefersMessagePack(accept);

    private static ArkMessagePackOptionsHolder _getOptions(HttpContext context)
        => _getOptions(context.RequestServices);

    private static ArkMessagePackOptionsHolder _getOptions(IServiceProvider services)
        => services.GetService<ArkMessagePackOptionsHolder>()
            ?? throw new InvalidOperationException(
                "MessagePack is not configured for the generated Minimal API endpoints. Call services.AddArkMessagePack(factory) when registering services.");

    private static MessagePackSerializerOptions _getDeserializationOptions(HttpContext context)
        => _getOptions(context).Options;

    private static bool _isMessagePack(string? contentType)
        => contentType?.StartsWith(_messagePackMediaType, StringComparison.OrdinalIgnoreCase) == true;

    private static bool _prefersMessagePack(string? accept)
    {
        // Most requests never mention MessagePack; skip the split when it cannot match.
        if (string.IsNullOrWhiteSpace(accept)
            || !accept.Contains(_messagePackMediaType, StringComparison.OrdinalIgnoreCase))
            return false;

        var remaining = accept.AsSpan();
        while (!remaining.IsEmpty)
        {
            var comma = remaining.IndexOf(',');
            var entry = comma < 0 ? remaining : remaining[..comma];
            remaining = comma < 0 ? [] : remaining[(comma + 1)..];

            var semicolon = entry.IndexOf(';');
            var mediaType = (semicolon < 0 ? entry : entry[..semicolon]).Trim();
            if (!mediaType.Equals(_messagePackMediaType, StringComparison.OrdinalIgnoreCase))
                continue;

            if (semicolon < 0 || !_hasZeroQuality(entry[(semicolon + 1)..]))
                return true;
        }

        return false;
    }

    private static bool _hasZeroQuality(ReadOnlySpan<char> parameters)
    {
        while (true)
        {
            var semicolon = parameters.IndexOf(';');
            var parameter = (semicolon < 0 ? parameters : parameters[..semicolon]).Trim();
            // RFC 9110 12.4.2: only q=0 refuses; a malformed q is not a refusal.
            if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(parameter[2..], System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var quality)
                && quality <= 0)
                return true;

            if (semicolon < 0)
                return false;

            parameters = parameters[(semicolon + 1)..];
        }
    }

    private sealed class MessagePackResult<T> : IResult
    {
        private readonly T _value;
        private readonly MessagePackSerializerOptions _options;
        private readonly int _statusCode;
        private readonly CancellationToken _cancellationToken;

        public MessagePackResult(T value, MessagePackSerializerOptions options, int statusCode, CancellationToken cancellationToken = default)
        {
            _value = value;
            _options = options;
            _statusCode = statusCode;
            _cancellationToken = cancellationToken;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = _statusCode;
            httpContext.Response.ContentType = _messagePackMediaType;

            // Generated endpoints pass RequestAborted itself, so linking would only allocate.
            var requestAborted = httpContext.RequestAborted;
            if (!_cancellationToken.CanBeCanceled || _cancellationToken == requestAborted)
            {
                await _writeAsync(httpContext, requestAborted).ConfigureAwait(false);
                return;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, requestAborted);
            await _writeAsync(httpContext, cts.Token).ConfigureAwait(false);
        }

        private async Task _writeAsync(HttpContext httpContext, CancellationToken cancellationToken)
        {
            // Serialize straight into the response pipe, avoiding the intermediate buffer copy of the Stream overload.
            var writer = httpContext.Response.BodyWriter;
            // MessagePack 4 serialization takes no token: stop before it when the client is already gone.
            cancellationToken.ThrowIfCancellationRequested();
            MessagePackSerializer.Serialize(writer, _value, _options);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
