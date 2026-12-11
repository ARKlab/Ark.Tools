// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using Flurl;

using MessagePack;

using System.Runtime.CompilerServices;


namespace Ark.Tools.Http;


public static partial class Ex
{
    internal const string _messagePackDefaultRequiresDynamicCodeMessage =
        "MessagePackSerializerOptions.Default closes generic formatters at run time. For Native AOT, pass a factory chain built on MessagePackFormatterFactory.DefaultAot.";

    internal const string _messagePackDefaultRequiresUnreferencedCodeMessage =
        "MessagePackSerializerOptions.Default ends in a reflection tier. For trimmed applications, pass a factory chain built on MessagePackFormatterFactory.DefaultAot.";

    // Keyed weakly on the factory so cached entries do not keep caller-owned factories alive.
    // The options hold the resolver's formatter cache, so each factory gets one options instance and one formatter.
    private static readonly ConditionalWeakTable<MessagePackFormatterFactory, MsgPackCacheEntry> _msgPackCache = new();

    private sealed class MsgPackCacheEntry
    {
        public MsgPackCacheEntry(MessagePackFormatterFactory factory)
        {
            Options = new MessagePackSerializerOptions(factory);
            Formatter = new MessagePackMediaTypeFormatter(Options, factory);
        }

        public MessagePackSerializerOptions Options { get; }

        public MessagePackMediaTypeFormatter Formatter { get; }
    }

    private static MsgPackCacheEntry _getMsgPackCache(MessagePackFormatterFactory formatterFactory)
    {
        ArgumentNullException.ThrowIfNull(formatterFactory);
        return _msgPackCache.GetValue(formatterFactory, static f => new MsgPackCacheEntry(f));
    }

    private static MessagePackSerializerOptions _getMsgPackOptions(MessagePackFormatterFactory formatterFactory)
        => _getMsgPackCache(formatterFactory).Options;

    private static MessagePackMediaTypeFormatter _getMsgPackFormatter(MessagePackFormatterFactory formatterFactory)
        => _getMsgPackCache(formatterFactory).Formatter;

    public static async Task<T?> ReceiveMsgPack<T>(this Task<IFlurlResponse> response, MessagePackFormatterFactory formatterFactory)
    {
        var resp = await response.ConfigureAwait(false);
        if (resp == null) return default;

        return await GetMsgPackAsync<T>(resp, formatterFactory).ConfigureAwait(false);
    }

    public static async Task<T?> GetMsgPackAsync<T>(this IFlurlResponse response, MessagePackFormatterFactory formatterFactory)
    {
        var stream = await response.ResponseMessage.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            return await MessagePackSerializer.DeserializeAsync<T>(stream, _getMsgPackOptions(formatterFactory)).ConfigureAwait(false);
        }
    }

    public static Task<T?> GetMsgPackAsync<T>(this IFlurlRequest request, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        return request.SendAsync(HttpMethod.Get, null, completionOption, cancellationToken).ReceiveMsgPack<T>(formatterFactory);
    }

    public static async Task<IFlurlResponse> PostMsgPackAsync<T>(this IFlurlRequest request, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await request.SendAsync(HttpMethod.Post, content, completionOption, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IFlurlResponse> PutMsgPackAsync<T>(this IFlurlRequest request, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await request.SendAsync(HttpMethod.Put, content, completionOption, cancellationToken).ConfigureAwait(false);
    }

    public static Task<T?> GetMsgPackAsync<T>(this Url url, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        return new FlurlRequest(url).SendAsync(HttpMethod.Get, null, completionOption, cancellationToken).ReceiveMsgPack<T>(formatterFactory);
    }

    public static async Task<IFlurlResponse> PostMsgPackAsync<T>(this Url url, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await new FlurlRequest(url).SendAsync(HttpMethod.Post, content, completionOption, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IFlurlResponse> PutMsgPackAsync<T>(this Url url, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await new FlurlRequest(url).SendAsync(HttpMethod.Put, content, completionOption, cancellationToken).ConfigureAwait(false);
    }

    public static Task<T?> GetMsgPackAsync<T>(this string url, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        return new FlurlRequest(url).SendAsync(HttpMethod.Get, null, completionOption, cancellationToken).ReceiveMsgPack<T>(formatterFactory);
    }

    public static async Task<IFlurlResponse> PostMsgPackAsync<T>(this string url, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await new FlurlRequest(url).SendAsync(HttpMethod.Post, content, completionOption, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IFlurlResponse> PutMsgPackAsync<T>(this string url, T data, MessagePackFormatterFactory formatterFactory, HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        using var content = new ObjectContent<T>(data, _getMsgPackFormatter(formatterFactory));
        return await new FlurlRequest(url).SendAsync(HttpMethod.Put, content, completionOption, cancellationToken).ConfigureAwait(false);
    }
}