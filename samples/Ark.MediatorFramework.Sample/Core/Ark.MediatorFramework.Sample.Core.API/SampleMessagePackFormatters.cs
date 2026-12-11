// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.Compliance;
using Ark.Tools.Compliance.MessagePack;

using MessagePack;

using SerializerFoundation;

// Served at run time by SampleMessagePackFormatters, NodatimeFormatterFactory and SensitiveValueFormatterFactory,
// which the MessagePack analyzer cannot see.
[assembly: MessagePackKnownType(typeof(Ark.MediatorFramework.Sample.Core.API.AuditId))]
[assembly: MessagePackKnownType(typeof(Ark.MediatorFramework.Sample.Core.API.BookTitle))]
[assembly: MessagePackKnownType(typeof(Ark.MediatorFramework.Sample.Core.API.EditionFormat))]
[assembly: MessagePackKnownType(typeof(Ark.MediatorFramework.Sample.Core.API.PageCount))]
[assembly: MessagePackKnownType(typeof(Ark.MediatorFramework.Sample.Core.API.FileSize))]
[assembly: MessagePackKnownType(typeof(PersonName))]
[assembly: MessagePackKnownType(typeof(NodaTime.Instant))]

namespace Ark.MediatorFramework.Sample.Core.API;

/// <summary>
/// Serves the MessagePack formatters of the value objects carried by MessagePack contracts. Vogen (8.0.7 and
/// 9.0.0-beta.1) generates MessagePack 3 formatters only, so the value objects are written as their primitive here.
/// </summary>
public sealed partial class SampleMessagePackFormatters : MessagePackFormatterFactory
{
    private SampleMessagePackFormatters()
    {
    }

    /// <summary>
    /// Gets the factory for the value objects of the MessagePack contracts and the compliance sensitive value
    /// objects (such as <see cref="PersonName"/>). Hosts compose it ahead of their other factories.
    /// </summary>
    public static MessagePackFormatterFactory Factory { get; } = _createFactory();

    private static MessagePackFormatterFactory _createFactory()
    {
        // The compliance factory serves only registered types, and the resolver caches lookups: register first.
        SensitiveValueFormatterFactory.Register<PersonName>();
        return Combine(new SampleMessagePackFormatters(), SensitiveValueFormatterFactory.Instance);
    }

    /// <inheritdoc />
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(AuditId)) return new ValueObjectFormatter<TWriteBuffer, TReadBuffer, AuditId, Guid>(static v => v.Value, AuditId.From);
        if (type == typeof(BookTitle)) return new ValueObjectFormatter<TWriteBuffer, TReadBuffer, BookTitle, string>(static v => v.Value, BookTitle.From);
        if (type == typeof(EditionFormat)) return new ValueObjectFormatter<TWriteBuffer, TReadBuffer, EditionFormat, string>(static v => v.Value, EditionFormat.From);
        if (type == typeof(PageCount)) return new ValueObjectFormatter<TWriteBuffer, TReadBuffer, PageCount, int>(static v => v.Value, PageCount.From);
        if (type == typeof(FileSize)) return new ValueObjectFormatter<TWriteBuffer, TReadBuffer, FileSize, long>(static v => v.Value, FileSize.From);
        return null;
    }

    /// <summary>Writes a value object as its primitive, through the primitive's own formatter.</summary>
    private sealed class ValueObjectFormatter<TWriteBuffer, TReadBuffer, TValue, TPrimitive> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TValue>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        private readonly Func<TValue, TPrimitive> _toPrimitive;
        private readonly Func<TPrimitive, TValue> _fromPrimitive;
        private IMessagePackFormatter<TWriteBuffer, TReadBuffer, TPrimitive>? _primitive;

        public ValueObjectFormatter(Func<TValue, TPrimitive> toPrimitive, Func<TPrimitive, TValue> fromPrimitive)
        {
            _toPrimitive = toPrimitive;
            _fromPrimitive = fromPrimitive;
        }

        public void Initialize(MessagePackFormatterResolver resolver)
            => _primitive = resolver.GetFormatter<TWriteBuffer, TReadBuffer, TPrimitive>();

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TValue value)
            => _primitive!.Serialize(ref buffer, ref state, _toPrimitive(value));

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TValue value)
        {
            TPrimitive primitive = default!;
            _primitive!.Deserialize(ref buffer, ref state, ref primitive);
            value = _fromPrimitive(primitive);
        }
    }
}
