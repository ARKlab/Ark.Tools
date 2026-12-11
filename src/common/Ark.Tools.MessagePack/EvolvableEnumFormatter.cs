// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.Core;

using MessagePack;

using SerializerFoundation;

using System.Numerics;

namespace Ark.Tools.MessagePack;

internal sealed class EvolvableEnumFormatter<TWriteBuffer, TReadBuffer,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum> :
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, EvolvableEnum<TEnum>>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
    where TEnum : struct, Enum
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, EvolvableEnum<TEnum> value)
        => buffer.WriteInt32(EvolvableEnumMessagePack.ToNumber(value));

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref EvolvableEnum<TEnum> value)
        => value = EvolvableEnum<TEnum>.FromNumber(buffer.ReadInt32());
}

internal sealed class EvolvableEnumFormatter<TWriteBuffer, TReadBuffer,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum,
    TBacking> :
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, EvolvableEnum<TEnum, TBacking>>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
    where TEnum : struct, Enum
    where TBacking : struct, IBinaryInteger<TBacking>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, EvolvableEnum<TEnum, TBacking> value)
    {
        var number = EvolvableEnumMessagePack.ToNumber(value);
        // TBacking is exactly the type selected by its TypeCode, so CreateTruncating is an identity
        // conversion that avoids boxing. Each case writes the smallest form, as v3's Write overloads did.
        switch (Type.GetTypeCode(typeof(TBacking)))
        {
            case TypeCode.SByte: buffer.WriteSByte(sbyte.CreateTruncating(number)); break;
            case TypeCode.Byte: buffer.WriteByte(byte.CreateTruncating(number)); break;
            case TypeCode.Int16: buffer.WriteInt16(short.CreateTruncating(number)); break;
            case TypeCode.UInt16: buffer.WriteUInt16(ushort.CreateTruncating(number)); break;
            case TypeCode.Int32: buffer.WriteInt32(int.CreateTruncating(number)); break;
            case TypeCode.UInt32: buffer.WriteUInt32(uint.CreateTruncating(number)); break;
            case TypeCode.Int64: buffer.WriteInt64(long.CreateTruncating(number)); break;
            case TypeCode.UInt64: buffer.WriteUInt64(ulong.CreateTruncating(number)); break;
            default: throw new NotSupportedException($"Unsupported evolvable enum backing type {typeof(TBacking)}.");
        }
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref EvolvableEnum<TEnum, TBacking> value)
    {
        TBacking number = Type.GetTypeCode(typeof(TBacking)) switch
        {
            TypeCode.SByte => TBacking.CreateTruncating(buffer.ReadSByte()),
            TypeCode.Byte => TBacking.CreateTruncating(buffer.ReadByte()),
            TypeCode.Int16 => TBacking.CreateTruncating(buffer.ReadInt16()),
            TypeCode.UInt16 => TBacking.CreateTruncating(buffer.ReadUInt16()),
            TypeCode.Int32 => TBacking.CreateTruncating(buffer.ReadInt32()),
            TypeCode.UInt32 => TBacking.CreateTruncating(buffer.ReadUInt32()),
            TypeCode.Int64 => TBacking.CreateTruncating(buffer.ReadInt64()),
            TypeCode.UInt64 => TBacking.CreateTruncating(buffer.ReadUInt64()),
            _ => throw new NotSupportedException($"Unsupported evolvable enum backing type {typeof(TBacking)}."),
        };
        value = EvolvableEnum<TEnum, TBacking>.FromNumber(number);
    }
}

internal static class EvolvableEnumMessagePack
{
    // MessagePack 4 no longer wraps formatter exceptions; keep the v3 contract of a
    // MessagePackSerializationException carrying the conversion error.
    public static int ToNumber<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum>(EvolvableEnum<TEnum> value)
        where TEnum : struct, Enum
    {
        try
        {
            return value.ToNumber();
        }
        catch (EvolvableEnumConversionException ex)
        {
            throw new MessagePackSerializationException(ex.Message, ex);
        }
    }

    public static TBacking ToNumber<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum, TBacking>(EvolvableEnum<TEnum, TBacking> value)
        where TEnum : struct, Enum
        where TBacking : struct, IBinaryInteger<TBacking>
    {
        try
        {
            return value.ToNumber();
        }
        catch (EvolvableEnumConversionException ex)
        {
            throw new MessagePackSerializationException(ex.Message, ex);
        }
    }
}
