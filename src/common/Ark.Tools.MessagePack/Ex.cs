// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using MessagePack;

using Ark.Tools.Core;

namespace Ark.Tools.MessagePack;

/// <summary>Extension methods wiring <see cref="EvolvableEnumFormatterFactory"/> into MessagePack serialization.</summary>
public static class Ex
{
    internal const string _requiresDynamicCodeMessage =
        "EvolvableEnumFormatterFactory closes the formatter over the enum type at run time. For Native AOT, compose EvolvableEnumFormatterFactory<TEnum> for each enum type.";

    internal const string _requiresUnreferencedCodeMessage =
        "EvolvableEnumFormatterFactory constructs formatters over types trimming cannot see. For trimmed applications, compose EvolvableEnumFormatterFactory<TEnum> for each enum type.";

    /// <summary>
    /// Returns a factory chain with <see cref="EvolvableEnumFormatterFactory"/> ahead of
    /// <paramref name="factory"/>, adding support for <see cref="EvolvableEnum{TEnum}"/> contract members.
    /// </summary>
    /// <param name="factory">The factory chain to extend, for example <see cref="MessagePackFormatterFactory.Default"/>.</param>
    /// <returns>A combined factory with evolvable enum support.</returns>
    [RequiresDynamicCode(_requiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(_requiresUnreferencedCodeMessage)]
    public static MessagePackFormatterFactory WithEvolvableEnumSupport(this MessagePackFormatterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        return MessagePackFormatterFactory.Combine(new EvolvableEnumFormatterFactory(), factory);
    }
}
