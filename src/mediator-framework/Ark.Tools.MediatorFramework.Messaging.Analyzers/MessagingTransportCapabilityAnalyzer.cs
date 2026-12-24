// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Collections.Immutable;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ark.Tools.MediatorFramework.Messaging.Analyzers;

/// <summary>Reports a messaging transport that lacks a capability required by the network it is selected for.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MessagingTransportCapabilityAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The diagnostic id reported by this analyzer.</summary>
    public const string DiagnosticId = "ARKMSG030";

    internal static readonly DiagnosticDescriptor _rule = new(
        DiagnosticId,
        "Messaging transport lacks a required capability",
        "Network '{0}' requires capability '{1}', but transport '{2}' does not support it",
        "Ark.Tools.MediatorFramework",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: "https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG030.md");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => ImmutableArray.Create(_rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            var compilation = startContext.Compilation;
            var transportAttribute = compilation.GetTypeByMetadataName(
                "Ark.Tools.MediatorFramework.MessagingTransportCapabilitiesAttribute");
            var networkAttribute = compilation.GetTypeByMetadataName(
                "Ark.Tools.MediatorFramework.MessagingNetworkAttribute");
            var transportInterface = compilation.GetTypeByMetadataName(
                "Ark.Tools.MediatorFramework.Messaging.IMessagingTransport");
            var composition = compilation.GetTypeByMetadataName(
                "Ark.Tools.MediatorFramework.Messaging.FluentMessagingCompositionExtensions");
            if (transportAttribute is null || networkAttribute is null || transportInterface is null || composition is null)
                return;

            startContext.RegisterOperationAction(
                operationContext => _analyze(
                    operationContext,
                    transportAttribute,
                    networkAttribute,
                    transportInterface,
                    composition),
                OperationKind.Invocation);
        });
    }

    private static void _analyze(
        OperationAnalysisContext context,
        INamedTypeSymbol transportAttribute,
        INamedTypeSymbol networkAttribute,
        INamedTypeSymbol transportInterface,
        INamedTypeSymbol composition)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (_getTransport(invocation, transportAttribute, transportInterface) is not { } transport)
            return;

        var configure = _getComposition(invocation, composition);
        var network = configure is null ? null : _getNetwork(configure, networkAttribute);
        var requires = network?.GetAttributes()
            .First(attribute => _isType(attribute.AttributeClass, networkAttribute))
            .NamedArguments
            .FirstOrDefault(static argument => argument.Key == "Requires")
            .Value;
        if (requires?.Value is not int required)
            return;

        var missing = required & ~transport.Capabilities;
        if (missing == 0)
            return;

        context.ReportDiagnostic(Diagnostic.Create(
            _rule,
            _getLocation(invocation),
            network!.ToDisplayString(),
            _format(missing, requires.Value.Type!),
            transport.Name));
    }

    /// <summary>Reads the statement from the called method, or from the static type of its transport argument.</summary>
    private static (string Name, int Capabilities)? _getTransport(
        IInvocationOperation invocation,
        INamedTypeSymbol transportAttribute,
        INamedTypeSymbol transportInterface)
    {
        if (_getCapabilities(invocation.TargetMethod, transportAttribute) is { } fromMethod)
            return (invocation.TargetMethod.Name, fromMethod);

        // Another method can wrap the transport or use it for something else, so only the builders select it.
        if (!SymbolEqualityComparer.Default.Equals(
                invocation.TargetMethod.ContainingAssembly,
                transportInterface.ContainingAssembly))
            return null;

        foreach (var argument in invocation.Arguments)
        {
            if (!_isType(argument.Parameter?.Type, transportInterface))
                continue;

            var value = argument.Value;
            while (value is IConversionOperation { IsImplicit: true } conversion)
                value = conversion.Operand;
            if (value.Type is { } type && _getCapabilities(type, transportAttribute) is { } fromType)
                return (type.Name, fromType);
        }

        return null;
    }

    private static int? _getCapabilities(ISymbol symbol, INamedTypeSymbol transportAttribute)
    {
        var statement = symbol.GetAttributes()
            .FirstOrDefault(attribute => _isType(attribute.AttributeClass, transportAttribute));
        return statement is { ConstructorArguments.Length: 1 }
            ? statement.ConstructorArguments[0].Value as int?
            : null;
    }

    /// <summary>Follows each builder to the callback that received it, up to the composition. Any other use is unknown.</summary>
    private static IInvocationOperation? _getComposition(IInvocationOperation selection, INamedTypeSymbol composition)
    {
        var owner = selection;
        while (owner is not null && !_isType(owner.TargetMethod.ContainingType, composition))
            owner = _getBuilder(owner) is { } builder ? _getCallbackReceiver(builder, composition) : null;

        return owner;
    }

    /// <summary>The parameter at the start of the fluent chain.</summary>
    private static IParameterReferenceOperation? _getBuilder(IInvocationOperation invocation)
    {
        IOperation? start = invocation;
        while (start is IInvocationOperation call)
        {
            start = call.TargetMethod.IsExtensionMethod
                ? call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 0)?.Value
                : call.Instance;
        }

        return start as IParameterReferenceOperation;
    }

    /// <summary>
    /// The builder method that calls the lambda which declares the parameter. A builder method must also call each
    /// function in between, because any other function possibly does not run.
    /// </summary>
    private static IInvocationOperation? _getCallbackReceiver(
        IParameterReferenceOperation builder,
        INamedTypeSymbol composition)
    {
        for (var parent = builder.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                continue;

            if (parent is not IAnonymousFunctionOperation
                {
                    Parent: IDelegateCreationOperation { Parent: IArgumentOperation { Parent: IInvocationOperation receiver } }
                } callback
                || !SymbolEqualityComparer.Default.Equals(
                    receiver.TargetMethod.ContainingAssembly,
                    composition.ContainingAssembly))
                return null;

            if (SymbolEqualityComparer.Default.Equals(callback.Symbol, builder.Parameter.ContainingSymbol))
                return receiver;
        }

        return null;
    }

    /// <summary>The network is the type argument, or the type whose <c>CreateOptions()</c> is passed.</summary>
    private static ITypeSymbol? _getNetwork(IInvocationOperation configure, INamedTypeSymbol networkAttribute)
    {
        var candidates = configure.TargetMethod.TypeArguments.Concat(
            configure.Arguments
                .Select(static argument => argument.Value)
                .OfType<IInvocationOperation>()
                .Where(static value => value.TargetMethod.Name == "CreateOptions")
                .Select(static value => (ITypeSymbol)value.TargetMethod.ContainingType));
        return candidates.FirstOrDefault(candidate => candidate.GetAttributes()
            .Any(attribute => _isType(attribute.AttributeClass, networkAttribute)));
    }

    private static Location _getLocation(IInvocationOperation invocation)
    {
        return invocation.Syntax is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            ? member.Name.GetLocation()
            : invocation.Syntax.GetLocation();
    }

    private static string _format(int missing, ITypeSymbol capabilities)
    {
        return string.Join(
            ", ",
            capabilities.GetMembers()
                .OfType<IFieldSymbol>()
                .Where(field => field.ConstantValue is int value && value != 0 && (missing & value) == value)
                .Select(static field => field.Name));
    }

    private static bool _isType(ITypeSymbol? type, INamedTypeSymbol expected)
    {
        return SymbolEqualityComparer.Default.Equals(type?.OriginalDefinition, expected);
    }
}
