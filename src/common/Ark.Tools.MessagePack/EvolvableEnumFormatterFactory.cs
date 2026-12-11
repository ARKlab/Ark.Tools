// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.
using Ark.Tools.Core;

using MessagePack;

using System.Numerics;

namespace Ark.Tools.MessagePack;

/// <summary>
/// Serves every closed <see cref="EvolvableEnum{TEnum}"/> and <see cref="EvolvableEnum{TEnum, TBacking}"/>,
/// always carrying the numeric wire value. It closes the formatter over the enum type at run time;
/// for Native AOT compose <see cref="EvolvableEnumFormatterFactory{TEnum}"/> per enum type instead.
/// </summary>
public sealed class EvolvableEnumFormatterFactory : GenericFormatterFactoryBase
{
    /// <summary>Initializes a new instance of the <see cref="EvolvableEnumFormatterFactory"/> class.</summary>
    [RequiresDynamicCode(Ex._requiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(Ex._requiresUnreferencedCodeMessage)]
    public EvolvableEnumFormatterFactory()
    {
    }

    /// <inheritdoc />
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    protected override Type? GetOpenFactoryType(Type type, out Type[] typeArguments, out object?[]? constructorArguments)
    {
        ArgumentNullException.ThrowIfNull(type);

        typeArguments = [];
        constructorArguments = null;
        if (!type.IsGenericType)
            return null;

        var definition = type.GetGenericTypeDefinition();
        if (definition == typeof(EvolvableEnum<>))
        {
            typeArguments = type.GetGenericArguments();
            return typeof(EvolvableEnumFormatterFactory<>);
        }

        if (definition == typeof(EvolvableEnum<,>))
        {
            typeArguments = type.GetGenericArguments();
            return typeof(EvolvableEnumFormatterFactory<,>);
        }

        return null;
    }
}

/// <summary>Serves <see cref="EvolvableEnum{TEnum}"/> for one enum type, without run-time code generation.</summary>
/// <typeparam name="TEnum">The wrapped enum type.</typeparam>
public sealed partial class EvolvableEnumFormatterFactory<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum> : MessagePackFormatterFactory
    where TEnum : struct, Enum
{
    /// <inheritdoc />
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        => type == typeof(EvolvableEnum<TEnum>) ? new EvolvableEnumFormatter<TWriteBuffer, TReadBuffer, TEnum>() : null;
}

/// <summary>Serves <see cref="EvolvableEnum{TEnum, TBacking}"/> for one enum type, without run-time code generation.</summary>
/// <typeparam name="TEnum">The wrapped enum type.</typeparam>
/// <typeparam name="TBacking">The integer type carried on the wire.</typeparam>
public sealed partial class EvolvableEnumFormatterFactory<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum,
    TBacking> : MessagePackFormatterFactory
    where TEnum : struct, Enum
    where TBacking : struct, IBinaryInteger<TBacking>
{
    /// <inheritdoc />
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        => type == typeof(EvolvableEnum<TEnum, TBacking>) ? new EvolvableEnumFormatter<TWriteBuffer, TReadBuffer, TEnum, TBacking>() : null;
}
