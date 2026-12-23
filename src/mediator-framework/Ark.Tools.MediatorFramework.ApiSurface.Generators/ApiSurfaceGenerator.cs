// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

using Ark.Tools.MediatorFramework.Generators;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ark.Tools.MediatorFramework.ApiSurface;

/// <summary>Generates the deterministic transport API surface and emits per-contract diagnostics when the snapshot drifts.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class ApiSurfaceGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat _typeNameFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private const string OrderingKeyField = "ordering-key";
    private const string OrderedField = "ordered";
    private static readonly (string Name, string Value)[] NoFields = [];
    private const string Http = "Ark.Tools.MediatorFramework.HttpEndpointAttribute";
    private const string Grpc = "Ark.Tools.MediatorFramework.GrpcMethodAttribute";
    private const string GrpcService = "Ark.Tools.MediatorFramework.GrpcServiceAttribute";
    private const string Rebus = "Ark.Tools.MediatorFramework.RebusMessageAttribute";
    private const string Message = "Ark.Tools.MediatorFramework.MessageAttribute";
    private const string Event = "Ark.Tools.MediatorFramework.EventAttribute";
    private const string Participant = "Ark.Tools.MediatorFramework.MessagingParticipantAttribute";
    private const string Network = "Ark.Tools.MediatorFramework.MessagingNetworkAttribute";
    private const string GeneratedSurface = "Ark.Tools.MediatorFramework.MessagingGeneratedSurfaceAttribute";
    private const string ApiGroup = "Ark.Tools.MediatorFramework.ApiGroupAttribute";
    private const string Versioning = "Ark.Tools.MediatorFramework.VersioningAttribute";
    private const string McpTool = "Ark.Tools.MediatorFramework.McpToolAttribute";
    private static readonly string[] _contractAttributes = [Http, Grpc, Rebus, Message, Event, Participant, Network, McpTool];
    private const string SpecStage = "ApiSurfaceSpecs";
    private const string TypeSpecStage = "ApiSurfaceTypeSpec";
    private const string OutputStage = "ApiSurfaceOutput";
    private const string LinesStage = "ApiSurfaceLines";
    private const string BaselineStage = "ApiSurfaceBaseline";
    private const string DiffStage = "ApiSurfaceDiff";

    private static readonly DiagnosticDescriptor MissingSnapshot = new(
        "ARKAPI001",
        "API surface snapshot missing",
        "ArkApiSurface.txt is missing. Run 'dotnet build -p:EmitCompilerGeneratedFiles=true' to generate ArkApiSurface.current.txt, copy it to $(MSBuildProjectDirectory)/ArkApiSurface.txt, and commit it.",
        "Ark.Tools.MediatorFramework",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: "https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKAPI001.md");

    private static readonly DiagnosticDescriptor ContractChanged = new(
        "ARKAPI002",
        "API surface contract changed",
        "Contract '{0}' has changed since the last accepted snapshot. Run 'dotnet build -p:EmitCompilerGeneratedFiles=true' to inspect ArkApiSurface.current.txt, then update ArkApiSurface.txt to accept this change.",
        "Ark.Tools.MediatorFramework",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: "https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKAPI002.md");

    private static readonly DiagnosticDescriptor MultipleSnapshots = new(
        "ARKAPI003",
        "Multiple API surface snapshots",
        "Only one ArkApiSurface.txt baseline is allowed, but {0} were found",
        "Ark.Tools.MediatorFramework",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: "https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKAPI003.md");

    private static readonly DiagnosticDescriptor MalformedSnapshot = new(
        "ARKAPI004",
        "Malformed API surface snapshot",
        "ArkApiSurface.txt contains an invalid snapshot entry: '{0}'. Messaging entries use multiline blocks; regenerate ArkApiSurface.current.txt and replace the baseline.",
        "Ark.Tools.MediatorFramework",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: "https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKAPI004.md");

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Read opt-out flag from MSBuild global properties
        var enabledProvider = context.AnalyzerConfigOptionsProvider
            .Select(static (opts, _) =>
            {
                opts.GlobalOptions.TryGetValue("build_property.ArkApiSurfaceEnabled", out var v);
                // Only enable when the MSBuild property is explicitly set to "true"
                // (propagated via CompilerVisibleProperty in the buildTransitive .targets).
                // Absent means the project did not opt in or the .targets was not imported.
                return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            });

        // One provider per transport attribute; each type is walked only by the provider of its first attribute in this list.
        var collected = _specsForAttribute(context, 0, enabledProvider).Collect();
        for (var i = 1; i < _contractAttributes.Length; i++)
        {
            collected = collected.Combine(_specsForAttribute(context, i, enabledProvider).Collect())
                .Select(static (pair, _) => pair.Left.AddRange(pair.Right));
        }

        var contractSpecs = collected
            .Select(static (all, _) => new ApiSurfaceAggregateSpec(
                all.Distinct()
                    .OrderBy(static spec => spec.FullyQualifiedIdentity, StringComparer.Ordinal)
                    .ToImmutableArray()))
            .WithTrackingName(SpecStage);
        var surfaceProvider = contractSpecs
            .Select(static (spec, cancellationToken) => BuildSurface(spec.Types.Values, cancellationToken))
            .WithTrackingName(OutputStage);
        // Locations shift with every edit above a contract; only the diagnostics output consumes them.
        var linesProvider = surfaceProvider
            .Select(static (surface, _) => surface.Lines)
            .WithTrackingName(LinesStage);

        // Emit the .g.cs snapshot file (unchanged behaviour)
        context.RegisterSourceOutput(linesProvider.Combine(enabledProvider), static (spc, pair) =>
        {
            var (lines, isEnabled) = pair;
            if (!isEnabled)
                return;

            var text = string.Join("\n", lines) + (lines.Count == 0 ? string.Empty : "\n");
            spc.AddSource("ArkApiSurface.g.cs", "/*\n" + text.Replace("*/", "* /") + "*/\n");
        });

        // Read baseline from AdditionalFiles
        var baselineProvider = context.AdditionalTextsProvider
            .Where(static f => string.Equals(Path.GetFileName(f.Path), "ArkApiSurface.txt", StringComparison.OrdinalIgnoreCase))
            .Collect();

        // Parse the baseline once per baseline or opt-in change; skipped entirely when disabled.
        var baselineSpecProvider = baselineProvider.Combine(enabledProvider)
            .Select(static (pair, cancellationToken) => ReadBaseline(pair.Left, pair.Right, cancellationToken))
            .WithTrackingName(BaselineStage);

        // Diff surface lines against the baseline; independent of contract locations.
        var diffProvider = linesProvider.Combine(baselineSpecProvider)
            .Select(static (pair, cancellationToken) => Diff(pair.Left, pair.Right, cancellationToken))
            .WithTrackingName(DiffStage);

        // Emit per-contract diagnostics when baseline drifts
        context.RegisterSourceOutput(
            diffProvider.Combine(surfaceProvider.Select(static (surface, _) => surface.Locations)),
            static (spc, combined) =>
            {
                var (diff, locationSpecs) = combined;
                if (!diff.IsEnabled)
                    return;

                if (diff.BaselineCount > 1)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(MultipleSnapshots, Location.None, diff.BaselineCount));
                    return;
                }

                if (diff.BaselineCount == 0)
                {
                    // Only require a snapshot when there are actual contracts to track
                    if (diff.HasLines)
                        spc.ReportDiagnostic(Diagnostic.Create(MissingSnapshot, Location.None));
                    return;
                }

                if (diff.InvalidLine is not null)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        MalformedSnapshot,
                        Location.None,
                        diff.InvalidLine));
                    return;
                }

                if (diff.ChangedOwners.IsEmpty)
                    return;

                var locations = locationSpecs.Values.ToDictionary(
                    static location => location.Key,
                    static location => LocationSpec._toLocation(location.Location),
                    StringComparer.Ordinal);
                foreach (var name in diff.ChangedOwners)
                {
                    var loc = locations.TryGetValue(name, out var l) ? l : Location.None;
                    spc.ReportDiagnostic(Diagnostic.Create(ContractChanged, loc, name));
                }
            });
    }

    private static ApiSurfaceBaselineSpec ReadBaseline(
        ImmutableArray<AdditionalText> baselineFiles,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        if (!isEnabled || baselineFiles.Length != 1)
            return new ApiSurfaceBaselineSpec(isEnabled, baselineFiles.Length, null, EquatableArray<SnapshotEntry>.Empty);

        var baselineText = baselineFiles[0].GetText(cancellationToken)?.ToString() ?? string.Empty;
        var parsed = ParseSnapshotLines(baselineText, cancellationToken);
        return parsed.IsValid
            ? new ApiSurfaceBaselineSpec(true, 1, null, ToEntries(parsed))
            : new ApiSurfaceBaselineSpec(true, 1, parsed.InvalidLine, EquatableArray<SnapshotEntry>.Empty);
    }

    private static ApiSurfaceDiffSpec Diff(
        EquatableArray<string> currentLines,
        ApiSurfaceBaselineSpec baseline,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!baseline.IsEnabled || baseline.Count != 1 || baseline.InvalidLine is not null)
        {
            return new ApiSurfaceDiffSpec(
                baseline.IsEnabled,
                baseline.Count,
                !currentLines.IsEmpty,
                baseline.InvalidLine,
                EquatableArray<string>.Empty);
        }

        var baselineNames = baseline.Entries.Values.ToDictionary(
            static entry => entry.Key,
            static entry => entry.Owner,
            StringComparer.Ordinal);
        var currentSnapshot = ParseSnapshotLines(string.Join("\n", currentLines), cancellationToken);
        var currentSet = currentSnapshot.Lines;

        var changedOwners = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var line in currentSet.Except(baselineNames.Keys, StringComparer.Ordinal)
            .Concat(baselineNames.Keys.Except(currentSet, StringComparer.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentSnapshot.EntryNames.TryGetValue(line, out var currentName))
                changedOwners.Add(currentName);
            else if (baselineNames.TryGetValue(line, out var baselineName))
                changedOwners.Add(baselineName);
            else
                changedOwners.Add(ContractOwner(line));
        }

        return new ApiSurfaceDiffSpec(true, 1, !currentLines.IsEmpty, null, changedOwners.ToImmutableArray());
    }

    // Every parsed line has an entry name, so the name map alone carries the parsed set.
    private static EquatableArray<SnapshotEntry> ToEntries(SnapshotParseResult parsed) =>
        parsed.EntryNames
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new SnapshotEntry(pair.Key, pair.Value))
            .ToImmutableArray();

    private static IncrementalValuesProvider<ApiSurfaceTypeSpec> _specsForAttribute(
        IncrementalGeneratorInitializationContext context,
        int attributeIndex,
        IncrementalValueProvider<bool> enabled)
    {
        // The deep walk runs only after the opt-in gate: only syntax nodes cross it, so an opted-out project parses nothing.
        return context.SyntaxProvider.ForAttributeWithMetadataName(
                _contractAttributes[attributeIndex],
                static (node, _) => node is TypeDeclarationSyntax,
                static (attributeContext, _) => attributeContext.TargetNode)
            .Combine(enabled)
            .Where(static pair => pair.Right)
            .Select(static (pair, _) => pair.Left)
            .Combine(context.CompilationProvider)
            .Select((pair, cancellationToken) =>
                pair.Right.GetSemanticModel(pair.Left.SyntaxTree).GetDeclaredSymbol(pair.Left, cancellationToken) is INamedTypeSymbol type
                    && !_hasEarlierContractAttribute(type, attributeIndex)
                    ? ReadTypeSpec(type, cancellationToken)
                    : (ApiSurfaceTypeSpec?)null)
            .WithTrackingName(TypeSpecStage)
            .Where(static spec => spec is not null)
            .Select(static (spec, _) => spec!.Value);
    }

    private static bool _hasEarlierContractAttribute(INamedTypeSymbol type, int attributeIndex)
    {
        foreach (var attribute in type.GetAttributes())
        {
            for (var i = 0; i < attributeIndex; i++)
            {
                if (attribute.AttributeClass._isFullName(_contractAttributes[i]))
                    return true;
            }
        }

        return false;
    }

    private static ApiSurfaceTypeSpec ReadTypeSpec(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lines = new List<string>();
        var messagingBlocks = new List<MessagingBlock>();
        var locations = ImmutableDictionary.CreateBuilder<string, Location>(StringComparer.Ordinal);
        AddType(
            lines,
            messagingBlocks,
            locations,
            type,
            new Dictionary<INamedTypeSymbol, string[]>(SymbolEqualityComparer.Default));
        var network = Attribute(type, Network);

        return new ApiSurfaceTypeSpec(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            type.ToDisplayString(),
            lines.ToImmutableArray(),
            messagingBlocks.ToImmutableArray(),
            network is null
                ? ImmutableArray<string>.Empty
                : TypeNames(network, "Members").ToImmutableArray(),
            locations.Select(static pair =>
                    new ApiSurfaceLocationSpec(pair.Key, LocationSpec._from(pair.Value)))
                .OrderBy(static location => location.Key, StringComparer.Ordinal)
                .ToImmutableArray());
    }

    // Builds the sorted, deduplicated surface lines and a contract-name → Location index.
    private static ApiSurfaceSnapshotSpec BuildSurface(
        ImmutableArray<ApiSurfaceTypeSpec> contractTypes,
        CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var messagingBlocks = new List<MessagingBlock>();
        var locations = new Dictionary<string, ApiSurfaceLocationSpec>(StringComparer.Ordinal);
        var networkMemberships = BuildNetworkMemberships(contractTypes);

        foreach (var type in contractTypes.OrderBy(static type => type.FullyQualifiedIdentity, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lines.AddRange(type.Lines);
            foreach (var location in type.Locations)
                locations[location.Key] = location;
            foreach (var block in type.MessagingBlocks)
            {
                if (block.Kind != "PARTICIPANT")
                {
                    messagingBlocks.Add(block);
                    continue;
                }

                var networkNames = networkMemberships.TryGetValue(block.Owner, out var memberships)
                    ? string.Join("|", memberships)
                    : "-";
                messagingBlocks.Add(block with
                {
                    Fields = block.Fields.Values
                        .Select(field => field.Name == "network"
                            ? field with { Value = networkNames }
                            : field)
                        .ToImmutableArray(),
                });
            }
        }

        var ordered = lines.Distinct(StringComparer.Ordinal)
            .OrderBy(l => l, StringComparer.Ordinal)
            .Concat(messagingBlocks
                .OrderBy(block => block.Kind, StringComparer.Ordinal)
                .ThenBy(block => block.Owner, StringComparer.Ordinal)
                .SelectMany(FormatMessagingBlock))
            .ToImmutableArray();
        return new ApiSurfaceSnapshotSpec(
            ordered,
            locations.Values.OrderBy(static location => location.Key, StringComparer.Ordinal).ToImmutableArray());
    }

    private static SnapshotParseResult ParseSnapshotLines(string text, CancellationToken cancellationToken)
    {
        var lines = text.TrimStart('\ufeff')
            .Split('\n')
            .Select(static l => l.TrimEnd('\r'))
            .Where(static l => l.Length > 0 && l != "/*" && l != "*/")
            .ToImmutableArray();
        var parsed = new HashSet<string>(StringComparer.Ordinal);
        var entryNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var previousKind = string.Empty;
        var previousOwner = string.Empty;

        for (var index = 0; index < lines.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = lines[index];
            if (!TryGetMessagingKind(line, out var kind))
            {
                if (!IsNonMessagingLine(line))
                    return InvalidSnapshot(parsed, entryNames, line);

                parsed.Add(line);
                entryNames[line] = ContractOwner(line);
                continue;
            }

            if (line.IndexOf(" -> ", StringComparison.Ordinal) >= 0)
                return InvalidSnapshot(parsed, entryNames, line);

            var separator = line.IndexOf(' ');
            var owner = separator < 0 ? string.Empty : line[(separator + 1)..];
            if (!IsValidOwner(owner) || !owners.Add(kind + "\n" + owner))
                return InvalidSnapshot(parsed, entryNames, line);

            var kindOrder = MessagingKindOrder(kind);
            if (previousKind.Length > 0
                && (kindOrder < MessagingKindOrder(previousKind)
                    || kind == previousKind && string.CompareOrdinal(owner, previousOwner) < 0))
                return InvalidSnapshot(parsed, entryNames, line);
            previousKind = kind;
            previousOwner = owner;

            var blockIdentity = kind + "\n" + owner;
            parsed.Add(SnapshotEntryKey(blockIdentity, line));
            entryNames[SnapshotEntryKey(blockIdentity, line)] = owner;
            var fields = MessagingFields(kind);
            for (var fieldIndex = 0; fieldIndex < fields.Length; fieldIndex++)
            {
                if (IsOptionalField(fields[fieldIndex])
                    && (index + 1 >= lines.Length
                        || !lines[index + 1].StartsWith("  " + fields[fieldIndex] + ":", StringComparison.Ordinal)))
                    continue;

                if (++index >= lines.Length)
                    return InvalidSnapshot(parsed, entryNames, $"missing field '{fields[fieldIndex]}' for {line}");

                var fieldLine = lines[index];
                if (!TryParseField(fieldLine, out var fieldName, out var value)
                    || !string.Equals(fieldName, fields[fieldIndex], StringComparison.Ordinal))
                    return InvalidSnapshot(parsed, entryNames, fieldLine);

                var fieldOwner = owner + "." + fieldName;
                var fieldIdentity = blockIdentity + "\n" + fieldName;
                parsed.Add(SnapshotEntryKey(fieldIdentity, fieldLine));
                entryNames[SnapshotEntryKey(fieldIdentity, fieldLine)] = fieldOwner;
                if (IsMessagingSetField(fieldName))
                {
                    if (value == "-")
                        continue;
                    if (value.Length > 0)
                        return InvalidSnapshot(parsed, entryNames, fieldLine);

                    var values = new List<string>();
                    while (++index < lines.Length && lines[index].StartsWith("    - ", StringComparison.Ordinal))
                    {
                        var item = lines[index][6..];
                        if (item.Length == 0 || item.IndexOfAny([' ', '\t', '\r', '\n', '|']) >= 0)
                            return InvalidSnapshot(parsed, entryNames, lines[index]);
                        values.Add(item);
                        parsed.Add(SnapshotEntryKey(fieldIdentity, lines[index]));
                        entryNames[SnapshotEntryKey(fieldIdentity, lines[index])] = fieldOwner;
                    }

                    if (values.Count == 0 || !IsValidSet(values))
                        return InvalidSnapshot(parsed, entryNames, fieldLine);
                    index--;
                }
                else if (!IsValidMessagingValue(kind, fieldName, value))
                {
                    return InvalidSnapshot(parsed, entryNames, fieldLine);
                }
            }

            if (++index >= lines.Length || lines[index] != "END")
                return InvalidSnapshot(parsed, entryNames, index < lines.Length ? lines[index] : $"missing END for {line}");

            parsed.Add(SnapshotEntryKey(blockIdentity, "END"));
            entryNames[SnapshotEntryKey(blockIdentity, "END")] = owner;
        }

        return new SnapshotParseResult(parsed, entryNames, true, string.Empty);
    }

    private static SnapshotParseResult InvalidSnapshot(
        HashSet<string> lines,
        Dictionary<string, string> entryNames,
        string invalidLine)
        => new(lines, entryNames, false, invalidLine);

    private static bool IsNonMessagingLine(string line) =>
        line.StartsWith("CONTRACT ", StringComparison.Ordinal)
        || line.StartsWith("REBUS ", StringComparison.Ordinal)
        || line.StartsWith("ENUM ", StringComparison.Ordinal)
        || line.StartsWith("EVOLVABLE-ENUM ", StringComparison.Ordinal);

    private static string SnapshotEntryKey(string identity, string line) => identity + "\n" + line;

    private static bool TryGetMessagingKind(string line, out string kind)
    {
        if (line.StartsWith("MESSAGE ", StringComparison.Ordinal))
        {
            kind = "MESSAGE";
            return true;
        }

        if (line.StartsWith("EVENT ", StringComparison.Ordinal))
        {
            kind = "EVENT";
            return true;
        }

        if (line.StartsWith("PARTICIPANT ", StringComparison.Ordinal))
        {
            kind = "PARTICIPANT";
            return true;
        }

        if (line.StartsWith("NETWORK ", StringComparison.Ordinal))
        {
            kind = "NETWORK";
            return true;
        }

        kind = string.Empty;
        return false;
    }

    private static int MessagingKindOrder(string kind) => kind switch
    {
        "EVENT" => 0,
        "MESSAGE" => 1,
        "NETWORK" => 2,
        "PARTICIPANT" => 3,
        _ => int.MaxValue,
    };

    private static string[] MessagingFields(string kind) => kind switch
    {
        "MESSAGE" or "EVENT" => ["name", "former", OrderingKeyField],
        "PARTICIPANT" => ["network", "identity", "processes", "publishes", "subscribes", "serializers", "default", OrderedField],
        "NETWORK" => ["members", "requires"],
        _ => [],
    };

    // Written only when used, so that snapshots without ordered delivery stay the same.
    private static bool IsOptionalField(string field) => field is OrderingKeyField or OrderedField;

    private static bool TryParseField(string line, out string name, out string value)
    {
        name = string.Empty;
        value = string.Empty;
        if (!line.StartsWith("  ", StringComparison.Ordinal))
            return false;

        var separator = line.IndexOf(':', 2);
        if (separator < 0)
            return false;

        name = line[2..separator];
        value = line[(separator + 1)..];
        if (value.Length > 0 && !value.StartsWith(" ", StringComparison.Ordinal))
            return false;
        if (value.StartsWith(" ", StringComparison.Ordinal))
            value = value[1..];
        return name.Length > 0;
    }

    private static bool IsValidOwner(string owner) =>
        owner.Length > 0
        && owner.IndexOfAny([' ', '\t', '\r', '\n']) < 0
        && owner.IndexOf(" -> ", StringComparison.Ordinal) < 0;

    private static bool IsValidMessagingValue(string kind, string field, string value)
    {
        if (field == OrderedField)
            return value == "true";
        if (field == "network")
            return value == "-" || IsValidOwner(value);

        return value.Length > 0
            && value.IndexOfAny([' ', '\t', '\r', '\n']) < 0
            && value != "-";
    }

    private static bool IsMessagingSetField(string field) =>
        field is "former" or "processes" or "publishes" or "subscribes" or "serializers" or "members" or "requires";

    private static bool IsValidSet(IEnumerable<string> values)
    {
        var ordered = values.ToArray();
        return ordered.Length > 0
            && ordered.All(static item => item.Length > 0 && item.IndexOfAny([' ', '\t', '\r', '\n', '|']) < 0)
            && values.SequenceEqual(
                ordered.Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    // Extracts the contract owner name from a snapshot line.
    // "CONTRACT Foo -> ..."   → "Foo"
    // "CONTRACT Foo.Bar : T"  → "Foo"
    // "REBUS Foo -> queue:x"  → "Foo"
    private static string ContractOwner(string line)
    {
        var start = line.IndexOf(' ') + 1;
        if (start <= 0 || start >= line.Length)
            return line;
        var end = line.IndexOfAny(_ownerTerminators, start);
        return end < 0 ? line[start..] : line[start..end];
    }

    private static readonly char[] _ownerTerminators = { ' ', '.', '[' };

    private static Dictionary<string, string[]> BuildNetworkMemberships(
        IEnumerable<ApiSurfaceTypeSpec> types)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var network in types)
        {
            foreach (var member in network.NetworkMembers)
            {
                if (!result.TryGetValue(member, out var networks))
                    result.Add(member, networks = new List<string>());
                networks.Add(network.DisplayName);
            }
        }

        var memberships = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var pair in result)
            memberships[pair.Key] = pair.Value
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
        return memberships;
    }

    private static void AddType(
        List<string> lines,
        List<MessagingBlock> messagingBlocks,
        ImmutableDictionary<string, Location>.Builder locBuilder,
        INamedTypeSymbol type,
        IReadOnlyDictionary<INamedTypeSymbol, string[]> networkMemberships)
    {
        // The first occurrence wins, as with FirstOrDefault.
        var attributes = type.GetAttributes();
        AttributeData? Find(string name)
        {
            foreach (var attribute in attributes)
            {
                if (attribute.AttributeClass._isFullName(name))
                    return attribute;
            }

            return null;
        }
        var http = Find(Http);
        var grpc = Find(Grpc);
        var rebus = Find(Rebus);
        var message = Find(Message);
        var @event = Find(Event);
        var participant = Find(Participant);
        var network = Find(Network);
        var mcp = Find(McpTool);
        if (http is null && grpc is null && rebus is null
            && message is null && @event is null && participant is null && network is null && mcp is null)
            return;

        var request = TypeName(type);
        AddMessagingLines(messagingBlocks, locBuilder, type, message, @event, participant, network, networkMemberships);
        if (http is null && grpc is null && rebus is null && message is null && @event is null && mcp is null)
            return;
        var result = ResultType(type);
        var metadata = new List<string>();
        var apiGroup = StringArgument(Find(ApiGroup), 0);
        var group = apiGroup ?? "Ark";
        var versioning = Find(Versioning);
        var introduced = IntArgument(versioning, "Introduced", 1);
        var retired = IntArgument(versioning, "Retired", 0);
        var grpcGroup = StringArgument(Find(GrpcService), 0);
        if (grpcGroup is not null)
            metadata.Add($"grpc-group={grpcGroup}");
        if (http is not null)
        {
            metadata.Add($"http={StringArgument(http, 0)} {StringArgument(http, 1)}");
        }

        if (grpc is not null)
        {
            metadata.Add($"grpc={StringArgument(grpc, 0) ?? type.Name}");
        }

        if (mcp is not null)
        {
            // Same name resolution as the MCP generator: the ApiGroup prefix applies only when declared.
            var tool = StringNamed(mcp, "Name") ?? type.Name;
            metadata.Add($"mcp={(string.IsNullOrWhiteSpace(apiGroup) ? tool : apiGroup + "." + tool)}");
        }

        // The version range belongs to the contract, so it is emitted once, after every transport tag.
        if (http is not null || grpc is not null || mcp is not null)
            metadata.Add($"version={introduced}{(retired == 0 ? "+" : $"-{retired - 1}")}");

        lines.Add($"CONTRACT {request} -> {TypeName(result)} [group={group}]"
            + (metadata.Count == 0 ? string.Empty : " [" + string.Join("] [", metadata) + "]"));
        locBuilder[request] = type.Locations.FirstOrDefault() ?? Location.None;

        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var member in AllProperties(type))
            AddContract(lines, request, member, string.Empty, visited);
        if (result is INamedTypeSymbol resultType && resultType.TypeKind == TypeKind.Class
            && !SymbolEqualityComparer.Default.Equals(resultType, type))
        {
            var resultName = TypeName(resultType);
            lines.Add($"CONTRACT {resultName}");
            foreach (var member in AllProperties(resultType))
                AddContract(lines, resultName, member, string.Empty, visited);
        }
        else
        {
            // The result type is returned directly (not wrapped in a response class), e.g. an
            // enum or an EvolvableEnum<TEnum>: still emit its explicit member entries.
            AddEnumEntries(lines, result);
        }

        if (rebus is not null)
            lines.Add($"REBUS {request} -> queue:{StringNamed(rebus, "OwnerQueue") ?? "default"}");
    }

    private static void AddMessagingLines(
        List<MessagingBlock> blocks,
        ImmutableDictionary<string, Location>.Builder locations,
        INamedTypeSymbol type,
        AttributeData? message,
        AttributeData? @event,
        AttributeData? participant,
        AttributeData? network,
        IReadOnlyDictionary<INamedTypeSymbol, string[]> networkMemberships)
    {
        if (message is not null)
            AddMessagingBlock(
                blocks,
                locations,
                type,
                "MESSAGE",
                [("name", ContractName(type, message)), ("former", FormatSet(StringsNamed(message, "FormerNames"))), .. OrderingKeyFields(type)]);
        if (@event is not null)
            AddMessagingBlock(
                blocks,
                locations,
                type,
                "EVENT",
                [("name", ContractName(type, @event)), ("former", FormatSet(StringsNamed(@event, "FormerNames"))), .. OrderingKeyFields(type)]);
        if (participant is not null)
        {
            var networkName = networkMemberships.TryGetValue(type, out var networks)
                ? string.Join("|", networks)
                : "-";
            var identity = StringNamed(participant, "Identity") ?? NormalizeIdentity(
                type.Name.EndsWith("Participant", StringComparison.Ordinal)
                    ? type.Name[..^"Participant".Length]
                    : type.Name);
            AddMessagingBlock(
                blocks,
                locations,
                type,
                "PARTICIPANT",
                [
                    ("network", networkName),
                    ("identity", identity),
                    ("processes", FormatSet(ContractNames(participant, "Processes"))),
                    ("publishes", FormatSet(ContractNames(participant, "Publishes"))),
                    ("subscribes", FormatSet(ContractNames(participant, "Subscribes"))),
                    ("serializers", FormatSet(EnumNames(participant, "Serializers"))),
                    ("default", EnumName(participant, "DefaultSerializer")),
                    .. ContractSymbols.NamedBool(participant, "OrderedDelivery") ? [(OrderedField, "true")] : NoFields,
                ]);
        }
        if (network is not null)
            AddMessagingBlock(
                blocks,
                locations,
                type,
                "NETWORK",
                [("members", FormatSet(TypeNames(network, "Members"))), ("requires", FormatFlags(EnumValue(network, "Requires")))]);
    }

    private static void AddMessagingBlock(
        List<MessagingBlock> blocks,
        ImmutableDictionary<string, Location>.Builder locations,
        INamedTypeSymbol type,
        string kind,
        (string Name, string Value)[] fields)
    {
        var owner = type.ToDisplayString();
        blocks.Add(new MessagingBlock(
            kind,
            owner,
            fields.Select(static field => new MessagingField(field.Name, field.Value)).ToImmutableArray()));
        var location = type.Locations.FirstOrDefault() ?? Location.None;
        locations[owner] = location;
        foreach (var field in fields)
            locations[owner + "." + field.Name] = location;
    }

    private static IEnumerable<string> FormatMessagingBlock(MessagingBlock block)
    {
        yield return block.Kind + " " + block.Owner;
        foreach (var field in block.Fields)
        {
            if (!IsMessagingSetField(field.Name) || field.Value == "-")
            {
                yield return "  " + field.Name + ": " + field.Value;
                continue;
            }

            yield return "  " + field.Name + ":";
            foreach (var value in field.Value.Split('|'))
                yield return "    - " + value;
        }
        yield return "END";
    }

    private static (string Name, string Value)[] OrderingKeyFields(INamedTypeSymbol type) =>
        ContractProperties.All(type)
            .Where(static property => ContractProperties.Overrides(property)
                .Any(static declaration => Attribute(declaration, ContractSymbols.OrderingKeyAttribute) is not null))
            .Take(1)
            .Select(static property => (OrderingKeyField, property.Name))
            .ToArray();

    private static string ContractName(INamedTypeSymbol type, AttributeData? attribute)
        => attribute is null
            ? NormalizeSnake(type.ToDisplayString())
            : StringNamed(attribute, "Name") ?? NormalizeSnake(type.ToDisplayString());

    private static string[] ContractNames(AttributeData attribute, string name)
        => TypeSymbols(attribute, name).Select(symbol => ContractName(
                symbol,
                Attribute(symbol, Message) ?? Attribute(symbol, Event)))
            .ToArray();

    private static string[] TypeNames(AttributeData attribute, string name)
        => TypeSymbols(attribute, name).Select(static symbol => symbol.ToDisplayString()).ToArray();

    private static string[] EnumNames(AttributeData attribute, string name)
        => NamedArray(attribute, name).Select(value => value.Value is int number
            ? ProtocolName(number)
            : string.Empty).Where(static value => value.Length > 0).ToArray();

    private static string EnumName(AttributeData attribute, string name)
    {
        var value = EnumValue(attribute, name);
        return ProtocolName(value);
    }

    private static string ProtocolName(int value) => value switch
    {
        0 => "json",
        1 => "messagepack",
        2 => "protobuf",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatFlags(int flags)
    {
        var values = new[] { (1, "receive"), (2, "pubsub"), (4, "scheduled_send"), (8, "ordered_delivery") };
        var result = values.Where(value => (flags & value.Item1) != 0)
            .Select(value => value.Item2)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        return result.Length == 0 ? "-" : string.Join("|", result);
    }

    private static string FormatSet(IEnumerable<string> values)
    {
        var sorted = values.Where(static value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
        return sorted.Length == 0 ? "-" : string.Join("|", sorted);
    }

    private static string[] StringsNamed(AttributeData attribute, string name)
        => NamedArray(attribute, name).Where(value => value.Value is string)
            .Select(value => (string)value.Value!).ToArray();

    private static ImmutableArray<TypedConstant> NamedArray(AttributeData attribute, string name)
    {
        var argument = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value;
        return argument.Kind == TypedConstantKind.Array ? argument.Values : ImmutableArray<TypedConstant>.Empty;
    }

    private static int EnumValue(AttributeData attribute, string name)
    {
        var value = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value.Value;
        return value is int number ? number : 0;
    }

    private static IEnumerable<INamedTypeSymbol> TypeSymbols(AttributeData attribute, string name)
        => NamedArray(attribute, name).Where(value => value.Value is INamedTypeSymbol)
            .Select(value => (INamedTypeSymbol)value.Value!);

    private static string NormalizeIdentity(string value)
        => string.Join("-", Words(value).Select(static word => word.ToLowerInvariant()));

    private static string NormalizeSnake(string value)
        => string.Join("_", value.Split('.').SelectMany(Words).Select(static word => word.ToLowerInvariant()));

    private static IEnumerable<string> Words(string value)
    {
        var word = new System.Text.StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            var startsWord = index > 0 && char.IsUpper(character)
                && (char.IsLower(value[index - 1])
                    || (index + 1 < value.Length && char.IsLower(value[index + 1])));
            if (startsWord && word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
            if (char.IsLetterOrDigit(character))
                word.Append(character);
            else if (word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
        }
        if (word.Length > 0)
            yield return word.ToString();
    }

    private static void AddContract(List<string> lines, string owner, IPropertySymbol property, string prefix, HashSet<ITypeSymbol> visited)
    {
        if (property.Name == "EqualityContract")
            return;
        var path = prefix + property.Name;
        var type = Unwrap(property.Type, out var collection);
        if (type is INamedTypeSymbol named && named.TypeKind == TypeKind.Class && named.SpecialType == SpecialType.None
            && named.ContainingAssembly.Name == property.ContainingAssembly.Name
            && visited.Add(named))
        {
            foreach (var child in AllProperties(named))
                AddContract(lines, owner, child, path + (collection ? "[]." : "."), visited);
            visited.Remove(named);
        }
        else
        {
            lines.Add($"CONTRACT {owner}.{path}{(collection ? "[]" : string.Empty)} : {TypeName(property.Type)}"
                + DefaultValue(property));
            AddEnumEntries(lines, type);
        }
    }

    private static ITypeSymbol ResultType(INamedTypeSymbol type)
    {
        // Look for IQuery<TResult> or IRequest<TResponse> (the 1-arg base interface that carries the
        // result type). When the type uses the self-generic 2-arg variant such as IQuery<TSelf, TResult>,
        // Roslyn's AllInterfaces also surfaces the 1-arg base, so filtering to TypeArguments.Length == 1
        // correctly resolves the result type for both the legacy and self-generic patterns.
        var resultIface = type.AllInterfaces.FirstOrDefault(
            x => (x.Name is "IQuery" or "IRequest") && x.TypeArguments.Length == 1);
        if (resultIface is not null)
            return resultIface.TypeArguments[0];

        // ICommand / ICommand<TSelf> have no result type; the contract type itself is its own identity.
        return type;
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type, out bool collection)
    {
        collection = type is IArrayTypeSymbol;
        if (type is IArrayTypeSymbol array)
            return array.ElementType;
        if (type is INamedTypeSymbol named && named.IsGenericType && named.TypeArguments.Length == 1
            && named.AllInterfaces.Any(x => x.OriginalDefinition.SpecialType == SpecialType.None && x.Name is "IEnumerable" or "IReadOnlyCollection" or "IReadOnlyList" or "List"))
        {
            collection = true;
            return named.TypeArguments[0];
        }
        return type;
    }

    // Emits explicit member/value entries for enum types reached from contract members, either
    // used directly ("strict enum") or wrapped in Ark.Tools.Core.EvolvableEnum<TEnum> ("evolvable
    // enum"), so that adding/removing/renumbering members is caught as an API surface drift.
    private static void AddEnumEntries(List<string> lines, ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
            return;

        if (named.TypeKind == TypeKind.Enum)
        {
            AddEnumMembers(lines, "ENUM", named);
        }
        else if (TryUnwrapEvolvableEnum(named, out var enumType))
        {
            AddEnumMembers(lines, "EVOLVABLE-ENUM", enumType);
        }
    }

    // Detects Ark.Tools.Core.EvolvableEnum<TEnum> by name/arity/namespace (no compile-time
    // reference to Ark.Tools.Core is required, matching the existing attribute-name-matching
    // convention used throughout this generator).
    private static bool TryUnwrapEvolvableEnum(INamedTypeSymbol named, out INamedTypeSymbol enumType)
    {
        if (named.IsGenericType && named.Arity is 1 or 2
            && named.OriginalDefinition.Name == "EvolvableEnum"
            && named.ContainingNamespace._isNamespace("Ark.Tools.Core")
            && named.TypeArguments[0] is INamedTypeSymbol argument && argument.TypeKind == TypeKind.Enum)
        {
            enumType = argument;
            return true;
        }

        enumType = null!;
        return false;
    }

    private static void AddEnumMembers(List<string> lines, string kind, INamedTypeSymbol enumType)
    {
        var name = TypeName(enumType);
        foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue))
            lines.Add($"{kind} {name}.{field.Name}={Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture)}");
    }

    private static IEnumerable<IPropertySymbol> AllProperties(INamedTypeSymbol type) =>
        ContractProperties.All(type).Where(static property => !IsGeneratedSurface(property));

    private static bool IsGeneratedSurface(ISymbol symbol) =>
        symbol.GetAttributes().Any(attribute =>
            attribute.AttributeClass._isFullName(GeneratedSurface));

    private static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(x => x.AttributeClass._isFullName(name));

    private static string? StringArgument(AttributeData? attribute, int index) =>
        attribute is not null && attribute.ConstructorArguments.Length > index
            ? attribute.ConstructorArguments[index].Value as string
            : null;

    private static string? StringNamed(AttributeData? attribute, string name) =>
        attribute?.NamedArguments.FirstOrDefault(x => x.Key == name).Value.Value as string;

    private static bool BoolNamed(AttributeData? attribute, string name) =>
        attribute?.NamedArguments.FirstOrDefault(x => x.Key == name).Value.Value as bool? == true;

    private static int IntArgument(AttributeData? attribute, string? name, int fallback)
    {
        if (attribute is null)
            return fallback;
        if (name is not null)
            return attribute.NamedArguments.FirstOrDefault(x => x.Key == name).Value.Value as int? ?? fallback;
        return attribute.ConstructorArguments.Length == 0 ? fallback : attribute.ConstructorArguments[0].Value as int? ?? fallback;
    }

    private static string TypeName(ITypeSymbol type) =>
        type.ToDisplayString(_typeNameFormat).Replace(" ", string.Empty);

    private static string DefaultValue(IPropertySymbol property)
    {
        var syntax = property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if (syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax declaration
            || declaration.Initializer is null)
            return string.Empty;

        var value = declaration.Initializer.Value.NormalizeWhitespace().ToFullString()
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("*/", "* /");
        return $" default={value}";
    }

    private readonly record struct SnapshotParseResult(
        HashSet<string> Lines,
        Dictionary<string, string> EntryNames,
        bool IsValid,
        string InvalidLine);

    private readonly record struct SnapshotEntry(string Key, string Owner);

    private sealed record ApiSurfaceBaselineSpec(
        bool IsEnabled,
        int Count,
        string? InvalidLine,
        EquatableArray<SnapshotEntry> Entries);

    private sealed record ApiSurfaceDiffSpec(
        bool IsEnabled,
        int BaselineCount,
        bool HasLines,
        string? InvalidLine,
        EquatableArray<string> ChangedOwners);

    private sealed record ApiSurfaceAggregateSpec(EquatableArray<ApiSurfaceTypeSpec> Types);

    private sealed record ApiSurfaceSnapshotSpec(
        EquatableArray<string> Lines,
        EquatableArray<ApiSurfaceLocationSpec> Locations);

    private readonly record struct ApiSurfaceTypeSpec(
        string FullyQualifiedIdentity,
        string DisplayName,
        EquatableArray<string> Lines,
        EquatableArray<MessagingBlock> MessagingBlocks,
        EquatableArray<string> NetworkMembers,
        EquatableArray<ApiSurfaceLocationSpec> Locations);

    private readonly record struct ApiSurfaceLocationSpec(string Key, LocationSpec? Location);

    private readonly record struct MessagingBlock(
        string Kind,
        string Owner,
        EquatableArray<MessagingField> Fields);

    private readonly record struct MessagingField(string Name, string Value);
}
