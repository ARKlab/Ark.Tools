// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Collections.Concurrent;

using MessagePack;
using MessagePack.Formatters;

using SerializerFoundation;

namespace Ark.Tools.Compliance.MessagePack;

/// <summary>Writes a sensitive value object as its cleartext transport value.</summary>
/// <typeparam name="TWriteBuffer">The MessagePack write buffer.</typeparam>
/// <typeparam name="TReadBuffer">The MessagePack read buffer.</typeparam>
/// <typeparam name="T">The sensitive value object.</typeparam>
/// <remarks>
/// A MessagePack <c>nil</c> is rejected: nullability is the business of the
/// <see cref="NullableFormatter{TWriteBuffer, TReadBuffer, T}"/> served for <typeparamref name="T"/>?, so a
/// <c>nil</c> reaching this formatter is a missing value for a non-nullable member and must
/// fail rather than rehydrate as an empty sensitive value.
/// </remarks>
public sealed class SensitiveValueFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, T>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
    where T : struct, ISensitiveValue<T>
{
    /// <inheritdoc />
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    // MsgPack104: the transport string is this formatter's wire form for T, not a string member of the object model.
#pragma warning disable MsgPack104
    /// <inheritdoc />
    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, T value)
        => buffer.WriteString(SensitiveValueSerialization.ToTransport(value, "MessagePack"));

    /// <inheritdoc />
    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref T value)
    {
        var transport = buffer.ReadString();
        try
        {
            value = SensitiveValueSerialization.FromTransport<T>(transport);
        }
        catch (FormatException ex)
        {
            // MessagePack 4 no longer wraps formatter exceptions; keep the v3 contract.
            throw new MessagePackSerializationException($"Invalid {typeof(T).Name} value.", ex);
        }
    }
#pragma warning restore MsgPack104
}

/// <summary>
/// Serves one sensitive value object and its nullable form. Name it on a member with
/// <c>[MessagePackFormatter(typeof(SensitiveValueFormatterFactory&lt;T&gt;))]</c>, or register it
/// with <see cref="SensitiveValueFormatterFactory.Register{T}"/>.
/// </summary>
/// <typeparam name="T">The sensitive value object.</typeparam>
public sealed partial class SensitiveValueFormatterFactory<T> : MessagePackFormatterFactory
    where T : struct, ISensitiveValue<T>
{
    /// <inheritdoc />
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(T))
            return new SensitiveValueFormatter<TWriteBuffer, TReadBuffer, T>();
        if (type == typeof(T?))
        {
            // Hand the element formatter over, so T? works on a member even when the chain does not serve T.
            var nullable = new NullableFormatter<TWriteBuffer, TReadBuffer, T>();
            ((ICollectionFormatterInitializer<TWriteBuffer, TReadBuffer, T>)nullable).Initialize(new SensitiveValueFormatter<TWriteBuffer, TReadBuffer, T>());
            return nullable;
        }
        return null;
    }
}

/// <summary>
/// Serves the sensitive value objects registered through <see cref="Register{T}"/>. Put it before the
/// default chain: <c>MessagePackFormatterFactory.Combine(SensitiveValueFormatterFactory.Instance, MessagePackFormatterFactory.Default)</c>.
/// Registration is explicit and closed generic, so no formatter is constructed by reflection and the
/// AoT/trim guarantee holds.
/// </summary>
public sealed partial class SensitiveValueFormatterFactory : MessagePackFormatterFactory
{
    private static readonly ConcurrentDictionary<Type, MessagePackFormatterFactory> _factories = new();

    /// <summary>Gets the singleton instance of this factory.</summary>
    public static readonly SensitiveValueFormatterFactory Instance = new();

    private SensitiveValueFormatterFactory()
    {
    }

    /// <summary>
    /// Registers the formatter for a sensitive value object and for its nullable form.
    /// Register before the first serialization: the resolver caches formatter lookups per type.
    /// </summary>
    /// <typeparam name="T">The sensitive value object.</typeparam>
    public static void Register<T>()
        where T : struct, ISensitiveValue<T>
    {
        var factory = new SensitiveValueFormatterFactory<T>();
        _factories[typeof(T)] = factory;
        _factories[typeof(T?)] = factory;
    }

    /// <summary>
    /// Registers the formatters for the sensitive value objects shipped with
    /// <c>Ark.Tools.Compliance</c>.
    /// </summary>
    public static void RegisterBuiltIn()
    {
        Register<EmailAddress>();
        Register<PhoneNumber>();
        Register<PersonName>();
        Register<PostalAddressLine>();
        Register<NationalIdentifier>();
        Register<ApiKey>();
    }

    /// <inheritdoc />
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        => _factories.TryGetValue(type, out var factory) ? factory.CreateFormatter<TWriteBuffer, TReadBuffer>(type) : null;
}
