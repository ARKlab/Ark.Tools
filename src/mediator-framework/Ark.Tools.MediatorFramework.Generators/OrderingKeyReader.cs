// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Collections.Generic;
using System.Linq;

using Microsoft.CodeAnalysis;

namespace Ark.Tools.MediatorFramework.Generators;

/// <summary>The ordering key of a contract: either the expression that formats it, or the reason it is invalid.</summary>
/// <param name="Expression">The expression that formats the key of <c>message</c> as an invariant string.</param>
/// <param name="Problem">The reason the declaration is invalid.</param>
internal sealed record OrderingKeySpec(string? Expression, string? Problem);

/// <summary>Reads and validates the <c>[OrderingKey]</c> property of a messaging contract.</summary>
internal static class OrderingKeyReader
{
    private const string _dataClassificationAttribute = "Microsoft.Extensions.Compliance.Classification.DataClassificationAttribute";
    private const string _pseudonymousAttribute = "Ark.Tools.Compliance.PseudonymousAttribute";
    private const string _notPersonalDataAttribute = "Ark.Tools.Compliance.NotPersonalDataAttribute";
    private const string _invariant = "global::System.Globalization.CultureInfo.InvariantCulture";

    /// <summary>Reads the ordering key of a contract.</summary>
    /// <param name="contract">The contract type.</param>
    /// <returns>The key, or <see langword="null"/> when the contract declares none.</returns>
    public static OrderingKeySpec? _read(INamedTypeSymbol contract)
    {
        var keys = ContractProperties.All(contract).Where(_isKey).ToArray();
        if (keys.Length == 0)
            return null;
        if (keys.Length > 1)
            return _invalid("it declares several ordering keys: " + string.Join(", ", keys.Select(static key => key.Name)));

        var property = keys[0];
        if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public)
            return _invalid($"property '{property.Name}' must be a public instance property with a public getter");

        var declarations = _declarations(contract, property);
        var classification = declarations
            .SelectMany(static symbol => symbol.GetAttributes())
            .Select(static attribute => attribute.AttributeClass)
            .FirstOrDefault(static attribute => _isClassification(attribute) && !attribute._isFullName(_pseudonymousAttribute));
        if (classification is not null || ValueObjectSymbols.IsSensitiveValueObject(property.Type))
        {
            var reason = classification is null ? "is a sensitive value object" : $"is classified with '{classification.Name}'";
            return _invalid($"property '{property.Name}' {reason}, and brokers and operators can read the key");
        }

        // A computed key can combine classified parts, so its author has to state that the result is safe.
        if (property.SetMethod?.DeclaredAccessibility != Accessibility.Public
            && !_has(property, _pseudonymousAttribute)
            && !_has(property, _notPersonalDataAttribute))
        {
            return _invalid($"property '{property.Name}' has no public setter, so it must be marked with [Pseudonymous] or [NotPersonalData]");
        }

        var primitive = ValueObjectSymbols.GetPrimitive(property.Type);
        // A member that is not public can hide the key of a base type.
        var message = SymbolEqualityComparer.Default.Equals(property.ContainingType, contract)
            ? "message"
            : "((" + property.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")message)";
        var value = message + ".@" + property.Name + (primitive is null ? string.Empty : property.Type.IsReferenceType ? "?.Value" : ".Value");
        var orEmpty = property.Type.IsReferenceType ? " ?? string.Empty" : string.Empty;
        var expression = property.NullableAnnotation == NullableAnnotation.Annotated
            ? null
            : (primitive ?? property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) switch
            {
                "string" => value + " ?? string.Empty",
                "global::System.Guid" => value + ".ToString(\"D\", " + _invariant + ")" + orEmpty,
                "int" or "long" => value + ".ToString(" + _invariant + ")" + orEmpty,
                _ => null,
            };
        return expression is null
            ? _invalid($"property '{property.Name}' must be a non-nullable string, Guid, int or long, or a value object over one of them")
            : new OrderingKeySpec(expression, null);
    }

    private static OrderingKeySpec _invalid(string problem)
    {
        return new OrderingKeySpec(null, problem);
    }

    // An override keeps the key of the property it overrides.
    private static bool _isKey(IPropertySymbol property)
    {
        return ContractProperties.Overrides(property).Any(static declaration => _has(declaration, ContractSymbols.OrderingKeyAttribute));
    }

    // The places where Ark.Tools.Compliance.Analyzers looks for the classification of a property.
    private static List<ISymbol> _declarations(INamedTypeSymbol contract, IPropertySymbol property)
    {
        var symbols = new List<ISymbol>();
        for (var keyType = property.Type; keyType is not null; keyType = keyType.BaseType)
            symbols.Add(keyType);

        for (var type = contract; type is not null; type = type.BaseType)
        {
            symbols.Add(type);
            if (type.IsRecord)
            {
                symbols.AddRange(type.InstanceConstructors
                    .SelectMany(static constructor => constructor.Parameters)
                    .Where(parameter => parameter.Name == property.Name
                        && SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type)));
            }
        }

        // An interface on a base class finds the property of that class, and not its override.
        var overrides = new HashSet<ISymbol>(ContractProperties.Overrides(property), SymbolEqualityComparer.Default);
        symbols.AddRange(overrides);
        symbols.AddRange(contract.AllInterfaces
            .SelectMany(@interface => @interface.GetMembers(property.Name))
            .Where(member => contract.FindImplementationForInterfaceMember(member) is { } implementation && overrides.Contains(implementation)));
        return symbols;
    }

    private static bool _isClassification(INamedTypeSymbol? attribute)
    {
        for (var current = attribute; current is not null; current = current.BaseType)
        {
            if (current._isFullName(_dataClassificationAttribute))
                return true;
        }

        return false;
    }

    private static bool _has(ISymbol symbol, string attributeName)
    {
        return symbol.GetAttributes().Any(attribute => attribute.AttributeClass._isFullName(attributeName));
    }
}
