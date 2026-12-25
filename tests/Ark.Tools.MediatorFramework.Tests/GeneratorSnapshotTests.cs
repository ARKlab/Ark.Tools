// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.AzureFunctions;
using Ark.Tools.MediatorFramework.AzureFunctions.Generators;
using Ark.Tools.MediatorFramework.MinimalApi;
using Ark.Tools.MediatorFramework.Mcp;
using Ark.Tools.MediatorFramework.Mcp.Generators;
using Ark.Tools.MediatorFramework.Rebus;
using Ark.Tools.MediatorFramework.Generators;
using Ark.Tools.Solid;

using AwesomeAssertions;
using FluentValidation;
using ModelContextProtocol.Protocol;

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

using MessagePack;

namespace Ark.Tools.MediatorFramework.Tests;

[TestClass]
public sealed class GeneratorSnapshotTests
{
    // The API surface generator runs only when opted in, as the buildTransitive targets do by default.
    private static readonly TestAnalyzerConfigOptionsProvider _apiSurfaceEnabledOptions = new(
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.ArkApiSurfaceEnabled"] = "true",
        });

    private static readonly ImmutableArray<MetadataReference> _platformReferences =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToImmutableArray();

    [TestMethod]
    public void MessagePackResponseRequiresARegisteredResolver()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };
        context.Request.Headers.Accept = "application/x-msgpack";

        Action action = () => Ark.Tools.MediatorFramework.MinimalApi.ArkMessagePackEx.WriteResponse(
            context,
            "value",
            CancellationToken.None);

        action.Should().Throw<InvalidOperationException>().WithMessage("*AddArkMessagePack*");
    }

    [TestMethod]
    public void MessagePackDeserializationRejectsUntrustedNesting()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddArkMessagePack(MessagePackFormatterFactory.Default)
                .BuildServiceProvider(),
        };
        var method = typeof(ArkMessagePackEx)
            .GetMethod("_getDeserializationOptions", BindingFlags.NonPublic | BindingFlags.Static)!;

        var options = (MessagePackSerializerOptions)method.Invoke(null, [context])!;
        // 600 nested one-element arrays: deeper than the untrusted-data depth limit (500).
        var nested = Enumerable.Repeat((byte)0x91, 600).Append(MessagePackCode.Nil).ToArray();

        var deserialize = () => MessagePackSerializer.Deserialize<object>(nested, options);

        deserialize.Should().Throw<MessagePackSerializationException>();
        options.MaxDepth.Should().BePositive("a depth limit must guard untrusted request bodies");
        options.Resolver.HashFloodingResistant.Should().BeTrue();
        method.Invoke(null, [context]).Should().BeSameAs(options, "options are cached per factory");
    }

    [TestMethod]
    public async Task MessagePackFormatterErrorsBecomeSerializationErrors()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddArkMessagePack(MessagePackFormatterFactory.Combine(new RejectingValueFormatterFactory(), MessagePackFormatterFactory.Default))
                .BuildServiceProvider(),
        };
        context.Request.ContentType = "application/x-msgpack";
        context.Request.Body = new MemoryStream([0x01]);

        // MessagePack 4 no longer wraps formatter exceptions; generated endpoints answer 400 only for MessagePackSerializationException.
        var read = () => ArkMessagePackEx.ReadRequestAsync<RejectedValue>(context, CancellationToken.None);

        (await read.Should().ThrowAsync<MessagePackSerializationException>().ConfigureAwait(false))
            .WithInnerException<FormatException>();
    }

    [TestMethod]
    public async Task MessagePackRequestUsesConfiguredLimit()
    {
        var services = new ServiceCollection()
            .AddArkMessagePack(MessagePackFormatterFactory.Default, maxMessageSize: 10)
            .BuildServiceProvider();

        (await readAsync(10).ConfigureAwait(false)).Should().HaveLength(9);
        var above = async () => await readAsync(11).ConfigureAwait(false);
        await above.Should().ThrowAsync<MessagePackSerializationException>().WithMessage("*(10)*").ConfigureAwait(false);

        // A MessagePack string of this size has a one-byte header.
        async Task<string?> readAsync(int size)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.ContentType = "application/x-msgpack";
            context.Request.Body = new MemoryStream(MessagePackSerializer.Serialize(new string('a', size - 1), MessagePackSerializerOptions.Default));
            return await ArkMessagePackEx.ReadRequestAsync<string>(context, CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public void MessagePackFormatterValidationNamesUnformattableContracts()
    {
        var services = new ServiceCollection()
            .AddArkMessagePack(MessagePackFormatterFactory.Default)
            .BuildServiceProvider();

        Action action = () => Ark.Tools.MediatorFramework.MinimalApi.ArkMessagePackEx.ValidateMessagePackContracts(
            services,
            static resolver => Ark.Tools.MediatorFramework.MinimalApi.ArkMessagePackEx.ValidateMessagePackFormatter<UnformattableMessage>(resolver));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*UnformattableMessage*");
    }

    [TestMethod]
    public async Task MessagePackStreamingResponseBuffersAndEnforcesLimit()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddArkMessagePack(MessagePackFormatterFactory.Default)
                .BuildServiceProvider(),
        };
        context.Request.Headers.Accept = "application/x-msgpack";

        var result = await Ark.Tools.MediatorFramework.MinimalApi.ArkMessagePackEx
            .WriteStreamingResponseAsync(context, _valuesAsync(), 2, CancellationToken.None);

        result.GetType().Name.Should().Contain("MessagePackResult");

        var limited = await Ark.Tools.MediatorFramework.MinimalApi.ArkMessagePackEx
            .WriteStreamingResponseAsync(context, _valuesAsync(), 1, CancellationToken.None);
        limited.GetType().Name.Should().Contain("Problem");
        ((Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult)limited).ProblemDetails.Detail
            .Should().Be("The streaming response exceeded the configured item limit of 1.");
    }

    [TestMethod]
    public void GeneratorsRecognizeAsyncEnumerableResponses()
    {
        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/stream", AcceptsMessagePack = true, MaxMessagePackStreamedItems = 10)]
            public sealed class GetStream : IQuery<IAsyncEnumerable<string>> { }
            """);
        minimal.Should().Contain("ArkStreaming.WithCancellation");
        minimal.Should().Contain("IEnumerable<string>");
        minimal.Should().Contain("IAsyncEnumerable<string>");
        minimal.Should().Contain("WriteStreamingResponseAsync");
        minimal.Should().NotContain("DisableResponseCompression");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcMethod("GetStream")]
            [ProtoContract]
            public sealed class GetStream : IQuery<IAsyncEnumerable<StreamItem>> { }
            [ProtoContract]
            public sealed class StreamItem { }
            """);
        grpc.Should().Contain("IAsyncEnumerable<global::StreamItem> GetStreamAsync");
        grpc.Should().Contain("returns (stream StreamItem)");
    }

    [TestMethod]
    public void McpGeneratorDispatchesSelfTypedContractsWithoutReflection()
    {
        // The typed processor overloads resolve the handler at compile time and are trim-safe; a contract that is not
        // self-typed can only use the reflection-based overload.
        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            [McpTool(Name = "books.search")]
            public sealed record SearchBooks(string Text) : IQuery<SearchBooks, string>;
            [McpTool(Name = "books.update")]
            public sealed record UpdateBook(int Id) : IRequest<UpdateBook, string>;
            [McpTool(Name = "books.archive")]
            public sealed record ArchiveBook(int Id) : ICommand<ArchiveBook>;
            [McpTool(Name = "books.legacy")]
            public sealed record LegacySearch(string Text) : IQuery<string>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("IQueryProcessor>(services).ExecuteAsync<global::SearchBooks, string>(request, cancellationToken)");
        result.Generated.Should().Contain("IRequestProcessor>(services).ExecuteAsync<global::UpdateBook, string>(request, cancellationToken)");
        result.Generated.Should().Contain("ICommandProcessor>(services).ExecuteAsync<global::ArchiveBook>(request, cancellationToken)");
        result.Generated.Should().Contain("IQueryProcessor>(services).ExecuteAsync<string>(request, cancellationToken)");
    }

    [TestMethod]
    public void McpGeneratorDerivesConfirmAndIdempotentFromHttpVerb()
    {
        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Deletes a book.</summary>
            [McpTool(Name = "books.delete"), HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBook(int Id) : ICommand<DeleteBook>;
            [McpTool(Name = "books.remove"), HttpEndpoint("delete", "/books/{id}/x")]
            public sealed record RemoveBook(int Id) : ICommand<RemoveBook>;
            [McpTool(Name = "books.purge", Confirm = false, Idempotent = false), HttpEndpoint("DELETE", "/books/{id}/y")]
            public sealed record PurgeBook(int Id) : ICommand<PurgeBook>;
            [McpTool(Name = "books.replace"), HttpEndpoint("PUT", "/books/{id}")]
            public sealed record ReplaceBook(int Id) : ICommand<ReplaceBook>;
            [McpTool(Name = "books.create"), HttpEndpoint("POST", "/books")]
            public sealed record CreateBook(int Id) : ICommand<CreateBook>;
            [McpTool(Name = "books.send", ConfirmMessage = "Inviare il libro?"), HttpEndpoint("POST", "/books/send")]
            public sealed record SendBook(string Context) : ICommand<SendBook>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        const string contextParameter = "global::ModelContextProtocol.Server.RequestContext<global::ModelContextProtocol.Protocol.CallToolRequestParams> ";
        string Tool(string name)
        {
            var start = result.Generated.IndexOf("Name = \"" + name + "\"", StringComparison.Ordinal);
            start.Should().BeGreaterThan(0, name);
            var end = result.Generated.IndexOf("public sealed class Tool", start, StringComparison.Ordinal);
            return end < 0 ? result.Generated[start..] : result.Generated[start..end];
        }

        Tool("books.delete").Should().Contain("Idempotent = true").And.Contain("Destructive = true")
            .And.Contain(contextParameter + "context,")
            .And.Contain("global::Ark.Tools.MediatorFramework.Mcp.McpToolConfirmation.EnsureConfirmed(context, \"books.delete\", \"Confirm books.delete: Deletes a book.\", \"id\");");
        Tool("books.remove").Should().Contain("Idempotent = true")
            .And.Contain("EnsureConfirmed(context, \"books.remove\", \"Confirm books.remove\", \"id\");");
        Tool("books.purge").Should().Contain("Idempotent = false").And.NotContain("EnsureConfirmed").And.NotContain("RequestContext");
        Tool("books.replace").Should().Contain("Idempotent = true").And.Contain("Destructive = true").And.NotContain("EnsureConfirmed");
        Tool("books.create").Should().Contain("Idempotent = false").And.Contain("Destructive = true").And.NotContain("EnsureConfirmed");
        // The contract's own "context" parameter keeps its name; the adapter's identifier gives way.
        Tool("books.send").Should().Contain(contextParameter + "_context,")
            .And.Contain("EnsureConfirmed(_context, \"books.send\", \"Inviare il libro?\", \"context\");");
    }

    [TestMethod]
    public void McpGeneratorEmitsExplicitVersionedToolRegistration()
    {
        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Searches books.</summary>
            /// <remarks>Returns matching books.</remarks>
            [McpTool(Name = "books.search")]
            [Versioning(Introduced = 2)]
            public sealed record SearchBooks : IQuery<SearchBooks, string>
            {
                /// <summary>Text to search for.</summary>
                public string Text { get; init; } = string.Empty;

                public SearchBooks(string text)
                {
                    Text = text;
                }
            }
            [McpTool(Name = "books.update")]
            [ApiGroup("catalog")]
            public sealed record UpdateBook(int Id) : IRequest<UpdateBook, string>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("Name = \"books.search\"");
        result.Generated.Should().Contain(
            "Description(\"Searches books. Returns matching books.\")");
        result.Generated.Should().NotContain("Title =");
        result.Generated.Should().Contain("[1] = [\"catalog.books.update\"]");
        result.Generated.Should().Contain("[2] = [\"books.search\", \"catalog.books.update\"]");
        result.Generated.Should().Contain("Description(\"Text to search for.\")");
        result.Generated.Should().Contain("Name = \"catalog.books.update\"");
        result.Generated.Should().Contain("ReadOnly = false");
        result.Generated.Should().Contain("Destructive = true");
        result.Generated.Should().Contain(
            "partial class McpContext : global::Ark.Tools.MediatorFramework.Mcp.IMcpToolContext");
        result.Generated.Should().Contain(
            "public static global::Microsoft.Extensions.DependencyInjection.IMcpServerBuilder RegisterMcpTools");
        result.Generated.Should().Contain("RegisterMcpTools");
        result.Generated.Should().Contain("typeof(Tool0).GetMethod(nameof(Tool0.ExecuteAsync))!");
        result.Generated.Should().Contain(
            "SerializerOptions = global::Ark.Tools.MediatorFramework.Mcp.McpToolSerializerOptions.Get(services)");
        result.Generated.Should().Contain("IQueryProcessor");
        result.Generated.Should().Contain(
            "ServiceProviderServiceExtensions.GetRequiredService<global::Ark.Tools.Solid.IQueryProcessor>(services)");
        result.Generated.Should().NotContain("SimpleInjector");
        result.Generated.Should().NotContain("GetInstance<");
        result.Generated.Should().Contain("Task<string>");
        result.Generated.Should().Contain("McpServerToolType");
        result.Generated.Should().Contain("McpServerTool(");
        result.Generated.Should().NotContain(".WithTools<");
    }

    [TestMethod]
    public void McpGeneratorReportsInvalidInputsWithActionableMetadata()
    {
        var cases = new (string Id, string Source)[]
        {
            ("ARKMF050", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                using Ark.Tools.Solid;
                [McpTool(Name = "invalid/name")]
                public sealed class InvalidName : ICommand { }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF051", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                using Ark.Tools.Solid;
                [McpTool(Name = "same")]
                public sealed class First : ICommand { }
                [McpTool(Name = "same")]
                public sealed class Second : ICommand { }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF052", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                [McpTool]
                public sealed class Unsupported { }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF053", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                using Ark.Tools.Solid;
                [McpTool]
                public sealed class UnsupportedMember : IRequest<UnsupportedMember, string>
                {
                    public string Value { get; }
                }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF054", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                using Ark.Tools.Solid;
                [McpTool]
                public sealed class MissingConstructor : IRequest<MissingConstructor, string>
                {
                    public MissingConstructor(int value) { }
                }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF055", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                using Ark.Tools.Solid;
                [McpTool]
                public sealed class MissingDescription : ICommand { }
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public partial class Context { }
                public sealed class Marker { }
                """),
            ("ARKMF056", """
                using Ark.Tools.MediatorFramework;
                using Ark.Tools.MediatorFramework.Mcp;
                [ArkGenerateMcpToolsForAssembly(typeof(Marker))]
                public class Context { }
                public sealed class Marker { }
                """),
        };

        foreach (var testCase in cases)
        {
            var result = _runGeneratorResult<McpToolGenerator>(testCase.Source);
            result.Diagnostics.Select(static item => item.Id).Should().Contain(testCase.Id);
            var diagnostic = result.Diagnostics.First(item => item.Id == testCase.Id);

            diagnostic.GetMessage().Should().NotBeNullOrWhiteSpace();
            diagnostic.Descriptor.Title.ToString(System.Globalization.CultureInfo.InvariantCulture)
                .Should().NotBeNullOrWhiteSpace();
            diagnostic.Descriptor.HelpLinkUri.Should()
                .Be($"https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/{testCase.Id}.md");
        }
    }

    [TestMethod]
    public void McpGeneratorIncludesContractsFromEveryAssemblyMarker()
    {
        var firstContracts = _createMetadataReference(
            "FirstContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace FirstContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class FirstCommand : ICommand { }
            """);
        var secondContracts = _createMetadataReference(
            "SecondContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace SecondContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class SecondCommand : ICommand { }
            """);

        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(FirstContracts.Marker))]
            [ArkGenerateMcpToolsForAssembly(typeof(SecondContracts.Marker))]
            public partial class McpContext { }
            """,
            [],
            firstContracts,
            secondContracts);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("FirstCommand");
        result.Generated.Should().Contain("SecondCommand");
    }

    [TestMethod]
    public void McpGeneratorUpdatesXmlDocumentationWhenTheAdditionalTextChanges()
    {
        var contracts = _createMetadataReference(
            "McpContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace McpContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class ListOrders : ICommand { }
            """);
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(McpContracts.Marker))]
            public partial class McpContext { }
            """;
        var firstDocumentation = new TestAdditionalText(
            "/documentation/McpContracts.xml",
            """
            <doc><members><member name="T:McpContracts.ListOrders"><summary>Lists orders.</summary></member></members></doc>
            """);
        var secondDocumentation = new TestAdditionalText(
            "/documentation/McpContracts.xml",
            """
            <doc><members><member name="T:McpContracts.ListOrders"><summary>Lists current orders.</summary></member></members></doc>
            """);
        var (driver, compilation) = _runGeneratorDriver<McpToolGenerator>(
            source,
            [firstDocumentation],
            contracts);

        _getGeneratedSource(driver).Should().Contain("Description(\"Lists orders.\")");

        driver = driver.ReplaceAdditionalText(firstDocumentation, secondDocumentation).RunGenerators(compilation);

        _getGeneratedSource(driver).Should().Contain("Description(\"Lists current orders.\")");
    }

    [TestMethod]
    [DataRow("/obj/ArkMcp/McpContracts.arkmcpdoc", true)]
    [DataRow("/documentation/McpContracts.xml", true)]
    [DataRow("/documentation/McpContracts.txt", false)]
    public void McpGeneratorReadsDocumentationByExtension(string path, bool read)
    {
        var contracts = _createMetadataReference(
            "McpContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace McpContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class ListOrders : ICommand { }
            """);

        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(McpContracts.Marker))]
            public partial class McpContext { }
            """,
            [
                new TestAdditionalText(
                    path,
                    """<doc><members><member name="T:McpContracts.ListOrders"><summary>Lists documented orders.</summary></member></members></doc>"""),
            ],
            contracts);

        result.Generated.Contains("Description(\"Lists documented orders.\")", StringComparison.Ordinal).Should().Be(read);
    }

    [TestMethod]
    public async Task McpGeneratorIgnoresReferencedAssemblyXmlDocumentationOnDisk()
    {
        var contracts = await _createMetadataReferenceWithXmlAsync(
            "LegacyMcpContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace LegacyMcpContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class ListOrders : ICommand { }
            """,
            """
            <doc><members><member name="T:LegacyMcpContracts.ListOrders"><summary>Lists legacy orders.</summary></member></members></doc>
            """).ConfigureAwait(false);

        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(LegacyMcpContracts.Marker))]
            public partial class McpContext { }
            """,
            [],
            contracts);

        result.Generated.Should().NotContain("Lists legacy orders.");
    }

    [TestMethod]
    public void McpGeneratorUsesFirstXmlDocumentationFileByPathForTheSameAssembly()
    {
        var contracts = _createMetadataReference(
            "McpContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace McpContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class ListOrders : ICommand { }
            """);

        // Passed in reverse path order so the result depends on path ordering, not input order.
        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(McpContracts.Marker))]
            public partial class McpContext { }
            """,
            [
                new TestAdditionalText(
                    "/b/McpContracts.xml",
                    """<doc><members><member name="T:McpContracts.ListOrders"><summary>Lists orders from b.</summary></member></members></doc>"""),
                new TestAdditionalText(
                    "/a/McpContracts.xml",
                    """<doc><members><member name="T:McpContracts.ListOrders"><summary>Lists orders from a.</summary></member></members></doc>"""),
            ],
            contracts);

        result.Generated.Should().Contain("Description(\"Lists orders from a.\")");
        result.Generated.Should().NotContain("Lists orders from b.");
    }

    [TestMethod]
    public async Task McpGeneratorIgnoresLaterXmlDocumentationWhenFirstAdditionalFileIsMalformed()
    {
        var contracts = await _createMetadataReferenceWithXmlAsync(
            "MalformedMcpContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            namespace MalformedMcpContracts;
            public sealed class Marker { }
            [McpTool]
            public sealed class ListOrders : ICommand { }
            """,
            """
            <doc><members><member name="T:MalformedMcpContracts.ListOrders"><summary>Lists referenced orders.</summary></member></members></doc>
            """).ConfigureAwait(false);

        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            [ArkGenerateMcpToolsForAssembly(typeof(MalformedMcpContracts.Marker))]
            public partial class McpContext { }
            """,
            [
                new TestAdditionalText("/a/MalformedMcpContracts.xml", "<doc><members>"),
                new TestAdditionalText(
                    "/b/MalformedMcpContracts.xml",
                    """<doc><members><member name="T:MalformedMcpContracts.ListOrders"><summary>Lists orders from b.</summary></member></members></doc>"""),
            ],
            contracts);

        // The malformed first-by-path file wins its assembly, so neither later additional files nor files on disk are consulted.
        result.Generated.Should().NotContain("Lists referenced orders.");
        result.Generated.Should().NotContain("Lists orders from b.");
    }

    [TestMethod]
    public void McpGeneratorEmitsValidGlobalNestedAndGenericContexts()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Runs the command.</summary>
            [McpTool]
            public sealed class RunCommand : ICommand { }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class GlobalContext { }
            namespace Nested
            {
                public partial class Container
                {
                    [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                    public partial class Context { }
                }
            }
            namespace Generic
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Context<T> where T : class { }
            }
            """;
        var (driver, compilation) = _runGeneratorDriver<McpToolGenerator>(source, []);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var result = driver.GetRunResult().Results.Single();
        var generated = string.Join(
            Environment.NewLine,
            result.GeneratedSources.Select(static source => source.SourceText.ToString()));

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        generated.Should().NotContain("namespace ;");
        generated.Should().Contain("partial class GlobalContext");
        generated.Should().Contain("partial class Container");
        generated.Should().Contain(
            "partial class Context<T> : global::Ark.Tools.MediatorFramework.Mcp.IMcpToolContext where T : class");
    }

    [TestMethod]
    public void McpGeneratorReportsNonPartialContainingContext()
    {
        var (driver, compilation) = _runGeneratorDriver<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            [McpTool]
            public sealed class RunCommand : ICommand { }
            public class Container
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Context { }
            }
            """,
            []);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var result = driver.GetRunResult().Results.Single();

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF056");
        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [TestMethod]
    public void McpGeneratorPreservesStaticAndRecordStructContainingContexts()
    {
        var (driver, compilation) = _runGeneratorDriver<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Runs the command.</summary>
            [McpTool]
            public sealed class RunCommand : ICommand { }
            public static partial class StaticContainer
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Context { }
            }
            public partial record struct RecordStructContainer
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Context { }
            }
            """,
            []);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var result = driver.GetRunResult().Results.Single();

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [TestMethod]
    public void McpGeneratorUsesDistinctHintNamesForCollidingContextIdentities()
    {
        var (driver, _) = _runTrackedGenerator<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Runs the command.</summary>
            [McpTool]
            public sealed class RunCommand : ICommand { }
            namespace One_Two
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Context { }
            }
            namespace One
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class Two_Context { }
            }
            """);
        var result = driver.GetRunResult().Results.Single();
        var generated = result.GeneratedSources;

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "CS8785");
        generated.Should().HaveCount(2);
        generated.Select(static source => source.HintName).Should().OnlyHaveUniqueItems();
    }

    [TestMethod]
    public void McpToolErrorsExposeSafeValidationProblemDetails()
    {
        var exception = new ValidationException(
            [new FluentValidation.Results.ValidationFailure("Text", "Text is required.")]);

        var result = McpToolErrors.ToToolResult(exception);

        result.IsError.Should().BeTrue();
        result.Content.Should().ContainSingle();
        ((TextContentBlock)result.Content[0]).Text.Should().StartWith("Validation failed: ");
        ((TextContentBlock)result.Content[0]).Text.Should().Contain("Text is required.");
        result.StructuredContent.Should().NotBeNull();
        result.StructuredContent!.Value.GetProperty("title").GetString().Should().Be("Validation failed");
        result.StructuredContent.Value.GetProperty("status").GetInt32().Should().Be(400);
        result.StructuredContent.Value.GetProperty("errors").GetProperty("Text")[0].GetString()
            .Should().Be("Text is required.");
    }

    [TestMethod]
    public void McpToolErrorsHideUnexpectedDetails()
    {
        var result = McpToolErrors.ToToolResult(new InvalidOperationException("secret"));

        ((TextContentBlock)result.Content[0]).Text.Should()
            .Be("An unexpected error occurred: The tool call could not be completed.");
        result.StructuredContent!.Value.GetProperty("title").GetString()
            .Should().Be("An unexpected error occurred");
        result.StructuredContent.Value.GetProperty("detail").GetString()
            .Should().Be("The tool call could not be completed.");
        result.StructuredContent.Value.GetProperty("status").GetInt32().Should().Be(500);
    }

    [TestMethod]
    public void McpToolAttributeUsesDeclaredDefaults()
    {
        var attribute = new McpToolAttribute();

        attribute.Name.Should().BeNull();
        attribute.ReadOnly.Should().BeTrue();
        attribute.Destructive.Should().BeFalse();
        attribute.Idempotent.Should().BeFalse();
        attribute.OpenWorld.Should().BeTrue();
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEmitsVersionedHttpTrigger()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/greetings/{id}")]
            [Versioning(Introduced = 1, Retired = 3)]
            public sealed class GetGreeting : IQuery<GetGreeting, string> { }
            """);

        result.Generated.Should().Contain("Function(\"GetGreeting_v1\")");
        result.Generated.Should().Contain("Route = \"api/v1/greetings/{id}\"");
        result.Generated.Should().Contain("Function(\"GetGreeting_v2\")");
        result.Generated.Should().Contain("Route = \"api/v2/greetings/{id}\"");
        result.Generated.Should().Contain("AuthorizationLevel.Anonymous");
        result.Generated.Should().Contain("IQueryProcessor");
        result.Generated.Should().Contain(
            "ServiceProviderServiceExtensions.GetRequiredService<global::Ark.Tools.Solid.IQueryProcessor>(_services)");
        result.Generated.Should().NotContain("SimpleInjector");
        result.Generated.Should().NotContain("AsyncScopedLifestyle");
        result.Generated.Should().Contain("new global::GetGreeting()");
        result.Generated.Should().NotContain("InvokeQueryAsync");
        result.Diagnostics.Should().NotContain(
            static diagnostic => diagnostic.Id == "ARKMF030"
                || diagnostic.Id == "ARKMF031"
                || diagnostic.Id == "ARKMF032");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorKeepsNullableQueryResult()
    {
        // A nullable result answers 404: the generated call must keep the annotation or it fails with CS8631.
        const string source =
            """
            #nullable enable
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            public sealed record Greeting(string Name);
            [HttpEndpoint("GET", "/greetings/{id}")]
            public sealed record GetGreeting : IQuery<GetGreeting, Greeting?>
            {
                [HttpRoute] public int Id { get; init; }
            }
            """;
        var (driver, compilation) = _runGeneratorDriver<AzureFunctionsEndpointGenerator>(source, []);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);

        string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()))
            .Should().Contain("ExecuteAsync<global::GetGreeting, global::Greeting?>");
        generatedCompilation.GetDiagnostics().Should().NotContain(static diagnostic => diagnostic.Id == "CS8631");
    }

    [TestMethod]
    public void MinimalApiGeneratorKeepsNullableQueryResult()
    {
        // A nullable result answers 404: the generated call must keep the annotation or it fails with CS8631.
        const string source =
            """
            #nullable enable
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed record Greeting(string Name);
            [HttpEndpoint("GET", "/greetings/{id}")]
            public sealed record GetGreeting : IQuery<GetGreeting, Greeting?>
            {
                [HttpRoute] public int Id { get; init; }
            }
            [Ark.Tools.MediatorFramework.MinimalApi.ArkGenerateMinimalApiForAssembly(typeof(GetGreeting))]
            public partial class Endpoints;
            """;
        var (driver, compilation) = _runGeneratorDriver<ArkMinimalApiEndpointGenerator>(source, []);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);

        string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()))
            .Should().Contain("ExecuteAsync<global::GetGreeting, global::Greeting?>");
        generatedCompilation.GetDiagnostics().Should().NotContain(static diagnostic => diagnostic.Id == "CS8631");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEmitsAnonymousHealthCheck()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            """);

        result.Generated.Should().Contain("Function(\"ArkHealthCheck\")");
        result.Generated.Should().Contain(
            "AuthorizationLevel.Anonymous, \"get\", Route = \"healthCheck\"");
        result.Generated.Should().Contain("HealthCheckService>(request.HttpContext.RequestServices)");
        result.Generated.Should().Contain("ArkAzureFunctionsHttp.CheckHealthAsync");
    }

    [TestMethod]
    public void HttpGeneratorsBindValueObjectRouteThroughVogenTryParse()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [Vogen.ValueObject<System.Guid>]
            public readonly partial struct BookId { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed class GetBook : IQuery<string>
            {
                public BookId Id { get; set; }
            }
            """;

        var functions = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source + _vogenAttributes);
        var minimal = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source + _vogenAttributes);

        functions.Diagnostics.Should().BeEmpty();
        functions.Generated.Should().Contain("!global::BookId.TryParse(_raw_Id, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_Id)");
        minimal.Diagnostics.Should().BeEmpty();
        minimal.Generated.Should().Contain("global::BookId.TryParse(p_Id_text, global::System.Globalization.CultureInfo.InvariantCulture, out var p_Id_parsed)");
        minimal.Generated.Should().NotContain("ArkTypeConverterValue<global::BookId>");
    }

    // Vogen's attributes with the conversion and parsing options the HTTP generators read.
    private const string _vogenParseOptionAttributes = """
        namespace Vogen
        {
            [System.Flags]
            public enum Conversions { Unspecified = -1, None = 0, TypeConverter = 2, SystemTextJson = 4 }
            public enum ParsableForPrimitives { Unspecified = -1, HoistMethodsAndInterfaces = 0, GenerateMethodsAndInterface = 1, GenerateNothing = 2 }
            public enum ParsableForStrings { Unspecified = -1, GenerateMethodsAndInterface = 0, GenerateNothing = 1 }
            [System.AttributeUsage(System.AttributeTargets.Struct | System.AttributeTargets.Class)]
            public sealed class ValueObjectAttribute<T> : System.Attribute
            {
                public ValueObjectAttribute(Conversions conversions = Conversions.Unspecified, ParsableForStrings parsableForStrings = ParsableForStrings.Unspecified, ParsableForPrimitives parsableForPrimitives = ParsableForPrimitives.Unspecified) { }
            }
            [System.AttributeUsage(System.AttributeTargets.Assembly)]
            public sealed class VogenDefaultsAttribute : System.Attribute
            {
                public VogenDefaultsAttribute(Conversions conversions = Conversions.Unspecified, ParsableForStrings parsableForStrings = ParsableForStrings.Unspecified, ParsableForPrimitives parsableForPrimitives = ParsableForPrimitives.Unspecified) { }
            }
        }
        """;

    [TestMethod]
    [DataRow("[Vogen.ValueObject<System.Guid>(conversions: Vogen.Conversions.SystemTextJson, parsableForPrimitives: Vogen.ParsableForPrimitives.GenerateNothing)]", "")]
    [DataRow("[Vogen.ValueObject<System.Guid>(parsableForPrimitives: Vogen.ParsableForPrimitives.GenerateNothing)]", "[assembly: Vogen.VogenDefaults(conversions: Vogen.Conversions.None)]")]
    public void HttpGeneratorsReportValueObjectWithoutTryParseOrTypeConverter(string valueObjectAttribute, string assemblyAttribute)
    {
        var source = $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            {{assemblyAttribute}}
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            {{valueObjectAttribute}}
            public readonly partial struct BookId { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed class GetBook : IQuery<string>
            {
                public BookId Id { get; set; }
            }
            """ + _vogenParseOptionAttributes;

        var functions = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);
        var minimal = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        functions.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF059");
        minimal.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF059");
    }

    [TestMethod]
    [DataRow("[Vogen.ValueObject<System.Guid>(parsableForPrimitives: Vogen.ParsableForPrimitives.GenerateNothing)]", "")]
    [DataRow("[Vogen.ValueObject<System.Guid>]", "[assembly: Vogen.VogenDefaults(parsableForPrimitives: Vogen.ParsableForPrimitives.GenerateNothing)]")]
    public void HttpGeneratorsBindValueObjectWithoutTryParseThroughTypeConverter(string valueObjectAttribute, string assemblyAttribute)
    {
        var source = $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            {{assemblyAttribute}}
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            {{valueObjectAttribute}}
            public readonly partial struct BookId { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed class GetBook : IQuery<string>
            {
                public BookId Id { get; set; }
            }
            """ + _vogenParseOptionAttributes;

        var functions = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);
        var minimal = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        functions.Diagnostics.Should().BeEmpty();
        functions.Generated.Should().NotContain("BookId.TryParse");
        minimal.Diagnostics.Should().BeEmpty();
        minimal.Generated.Should().NotContain("BookId.TryParse");
        minimal.Generated.Should().Contain("ArkTypeConverterValue<global::BookId>");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEmitsRouteBindingWithTryParse()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string>
            {
                public int Id { get; set; }
            }
            """);

        result.Generated.Should().Contain("var _raw_Id = request.RouteValues[\"Id\"]?.ToString();");
        result.Generated.Should().Contain("if (_raw_Id is null || !int.TryParse(_raw_Id, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_Id))");
        result.Generated.Should().NotContain("ArkTypeConverter");
        result.Generated.Should().Contain("BINDING_FAILURE");
        result.Generated.Should().NotContain("InvokeQueryAsync");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorSkipsConverterForStringBinding()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/items/{name}")]
            public sealed class GetItem : IQuery<string>
            {
                [HttpRoute("name")]
                public string Name { get; set; }
            }
            """);

        result.Generated.Should().NotContain("ArkTypeConverter");
        result.Generated.Should().Contain("?.ToString()");
        result.Generated.Should().NotContain("InvokeQueryAsync");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorHonorsAnonymousEndpointMetadata()
    {
        var anonymous = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/public", AllowAnonymous = true)]
            public sealed class PublicEndpoint : IQuery<string> { }
            [HttpEndpoint("GET", "/private")]
            public sealed class PrivateEndpoint : IQuery<string> { }
            """);

        anonymous.Generated.Should().Contain(
            "AuthenticateAsync(request.HttpContext, true)");
        anonymous.Generated.Should().Contain(
            "AuthenticateAsync(request.HttpContext, false)");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEmitsExceptionMappingWithCancellationRethrow()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/items")]
            public sealed class GetItems : IQuery<string> { }
            """);

        result.Generated.Should().Contain("catch (global::System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)");
        result.Generated.Should().Contain("throw;");
        result.Generated.Should().Contain("catch (global::System.Exception _exception)");
        result.Generated.Should().Contain("ArkAzureFunctionsResults.FromException(_exception)");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEmitsStatusOverridesForQueryAndRequest()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/queries", SuccessStatusCode = 200, NullResultStatusCode = 404)]
            public sealed class GetQuery : IQuery<string> { }
            [HttpEndpoint("POST", "/requests", SuccessStatusCode = 201, NullResultStatusCode = 200)]
            public sealed class PostRequest : IRequest<string> { }
            """);

        result.Generated.Should().Contain("ArkAzureFunctionsHttp.Json(request.HttpContext, _result, 200);");
        result.Generated.Should().Contain("ArkAzureFunctionsHttp.Json(request.HttpContext, _result, 201);");
        result.Generated.Should().Contain("Results.StatusCode(404)");
        result.Generated.Should().Contain("Results.StatusCode(200)");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorStreamsAsyncEnumerableResponse()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/stream")]
            public sealed class GetStream : IQuery<IAsyncEnumerable<string>> { }
            [HttpEndpoint("POST", "/stream", SuccessStatusCode = 201)]
            public sealed class PostStream : IRequest<IAsyncEnumerable<string>> { }
            """);

        result.Generated.Should().Contain("ArkAzureFunctionsHttp.WriteJsonStreamAsync(request.HttpContext.Response, _result, cancellationToken)");
        result.Generated.Should().Contain("request.HttpContext.Response.StatusCode = 200;");
        result.Generated.Should().Contain("request.HttpContext.Response.StatusCode = 201;");
        result.Generated.Should().NotContain("ArkAzureFunctionsHttp.Json(request.HttpContext, _result");
    }

    [TestMethod]
    public void MinimalApiGeneratorStreamsWithTheConfiguredSuccessStatus()
    {
        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/exports", SuccessStatusCode = 201)]
            public sealed record StartExport : IRequest<StartExport, IAsyncEnumerable<string>>;
            """);

        minimal.Should().Contain("ArkGeneratedEndpoint.Json(global::Ark.Tools.MediatorFramework.MinimalApi.ArkStreaming.WithCancellation(result, cancellationToken), 201);");
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsEmptyArrayElementsAsDefault()
    {
        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<ListBooks, string>
            {
                [HttpQuery] public int[] Years { get; init; } = [];
            }
            """);

        // As in RDG, ?Years=&Years=2 binds [0, 2] even though the element type is not nullable.
        minimal.Should().Contain("else if (string.IsNullOrEmpty(p_Years_element))");
    }

    [TestMethod]
    public void MinimalApiGeneratorKeepsNullableBodyOptional()
    {
        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("PUT", "/items/{id}")]
            public sealed record Update(
                [property: HttpBody] int? Count,
                [property: HttpRoute] System.Guid Id) : IRequest<Update, string>;
            """);

        // As with RequestDelegateFactory, a nullable body accepts an empty request and is optional in OpenAPI.
        minimal.Should().Contain(".AddJsonBody(builder, typeof(int), isOptional: true);");
        minimal.Should().Contain(".ReadJsonBodyAsync<int?>(httpContext, true, ");
    }

    [TestMethod]
    public void GeneratorsComposeBodyAndRouteIntoPositionalRecords()
    {
        var source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed record Input(string Message);
            [HttpEndpoint("PUT", "/items/{id}")]
            public sealed record Update(
                [property: HttpBody] Input Data,
                [property: HttpRoute] System.Guid Id) : IRequest<Update, string>;
            """;

        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(source);
        minimal.Should().Contain("new global::Update(body, Id)");

        var azure = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(Marker), "/api/v{version}")]
            public sealed class Marker { }
            public sealed record Input(string Message);
            [HttpEndpoint("PUT", "/items/{id}")]
            public sealed record Update(
                [property: HttpBody] Input Data,
                [property: HttpRoute] System.Guid Id) : IRequest<Update, string>;
            """);
        azure.Generated.Should().Contain("new global::Update(_bodyNullable, default!)");
        azure.Generated.Should().Contain("body = body with { Id = _value_Id! };");
    }

    [TestMethod]
    public void GeneratorsDiscoverInheritedBindingProperties()
    {
        var source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public record Input(string Message);
            public record BaseRequest
            {
                [HttpQuery]
                public string Audit { get; init; } = string.Empty;
            }
            [HttpEndpoint("POST", "/items/{id}")]
            [GrpcMethod("Update")]
            [GrpcService("Items")]
            public sealed record Update(
                [property: HttpBody] Input Data,
                [property: HttpRoute] System.Guid Id) : BaseRequest, IRequest<Update, string>;
            """;

        var minimal = _runGenerator<ArkMinimalApiEndpointGenerator>(source);
        minimal.Should().Contain("Audit");
        minimal.Should().Contain("new global::Update(body, Id)");

        var azure = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(Marker), "/api/v{version}")]
            public sealed class Marker { }
            public record Input(string Message);
            public record BaseRequest
            {
                [HttpQuery]
                public string Audit { get; init; } = string.Empty;
            }
            [HttpEndpoint("POST", "/items/{id}")]
            [GrpcMethod("Update")]
            [GrpcService("Items")]
            public sealed record Update(
                [property: HttpBody] Input Data,
                [property: HttpRoute] System.Guid Id) : BaseRequest, IRequest<Update, string>;
            """);
        azure.Generated.Should().Contain("Audit");
        azure.Generated.Should().Contain("body = body with { Id = _value_Id! };");
    }

    private const string _overriddenAndHiddenContract =
        """
        using Ark.Tools.MediatorFramework;
        using Ark.Tools.MediatorFramework.Mcp;
        using Ark.Tools.Solid;
        [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
        public sealed class ContractMarker { }
        public record BaseRequest
        {
            [HttpQuery]
            public virtual string Audit { get; init; } = string.Empty;
            [HttpQuery]
            public string Tenant { get; init; } = string.Empty;
        }
        /// <summary>Updates an item.</summary>
        [HttpEndpoint("POST", "/items/{id}")]
        [GrpcMethod("Update")]
        [GrpcService("Items")]
        [McpTool(Name = "items.update")]
        public sealed record Update : BaseRequest, IRequest<Update, string>
        {
            [HttpRoute]
            public System.Guid Id { get; init; }
            [HttpQuery]
            public override string Audit { get; init; } = string.Empty;
            [HttpQuery]
            public new string Tenant { get; init; } = string.Empty;
        }
        [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
        public partial class McpContext { }
        """;

    [TestMethod]
    public void McpGeneratorIncludesInheritedProperties()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            public record BaseRequest
            {
                public string Audit { get; init; } = string.Empty;
            }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem(int Id) : BaseRequest, IRequest<UpdateItem, string>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        generated.Should().Contain("string audit");
        generated.Should().Contain("Audit = audit,");
    }

    [TestMethod]
    public void McpGeneratorReadsInheritedPropertyDocumentationFromTheBaseAssembly()
    {
        var baseContracts = _createMetadataReference(
            "McpBaseContracts",
            """
            namespace McpBaseContracts;
            public record BaseRequest
            {
                public string Audit { get; init; } = string.Empty;
            }
            """);

        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem(int Id) : McpBaseContracts.BaseRequest, IRequest<UpdateItem, string>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """,
            [
                new TestAdditionalText(
                    "/documentation/McpBaseContracts.xml",
                    """<doc><members><member name="P:McpBaseContracts.BaseRequest.Audit"><summary>Who made the change.</summary></member></members></doc>"""),
            ],
            baseContracts);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("Description(\"Who made the change.\")");
    }

    [TestMethod]
    [DataRow("public record BaseRequest { public string Audit { get; protected init; } = string.Empty; }", "BaseRequest, ")]
    [DataRow("public record BaseRequest { }", "BaseRequest, ", "public string Audit { get; private set; } = string.Empty;")]
    [DataRow("public record BaseRequest { }", "BaseRequest, ", "public string Audit { get; protected set; } = string.Empty;")]
    public void McpGeneratorReportsPropertiesItCannotSet(string baseType, string inheritance, string member = "")
    {
        var (_, errors) = _runAndCompile<McpToolGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            {{baseType}}
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem : {{inheritance}}IRequest<UpdateItem, string>
            {
                public int Id { get; init; }
                {{member}}
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Select(static error => error.Id).Should().Equal("ARKMF053");
    }

    [TestMethod]
    public void McpGeneratorBindsAPropertyWithAnInaccessibleSetterThroughTheConstructor()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed class UpdateItem : IRequest<UpdateItem, string>
            {
                public UpdateItem(string audit) { Audit = audit; }
                public string Audit { get; private set; }
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        generated.Should().Contain("new global::UpdateItem(audit)");
    }

    [TestMethod]
    public void McpGeneratorReportsAPrivateSetterEvenFromAContextNestedInTheContract()
    {
        // Like Minimal API and Azure Functions, MCP binds only public setters, whatever the context layout.
        var (_, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed partial record UpdateItem : IRequest<UpdateItem, string>
            {
                public string Audit { get; private set; } = string.Empty;
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public partial class McpContext { }
            }
            """);

        errors.Select(static error => error.Id).Should().Equal("ARKMF053");
    }

    [TestMethod]
    public void McpGeneratorReportsAPublicPropertyHiddenByAnInternalOne()
    {
        // The object initializer would bind the internal int Audit, not the public string one the tool reads.
        var (_, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            public class BaseRequest
            {
                public string Audit { get; set; } = string.Empty;
            }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed class UpdateItem : BaseRequest, IRequest<UpdateItem, string>
            {
                internal new int Audit { get; set; }
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Select(static error => error.Id).Should().Equal("ARKMF053");
    }

    [TestMethod]
    public void McpGeneratorSkipsConstructorsWhoseParameterTypesDoNotMatch()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            public class BaseRequest
            {
                public string Audit { get; set; } = string.Empty;
            }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed class UpdateItem : BaseRequest, IRequest<UpdateItem, string>
            {
                public UpdateItem() { }
                public UpdateItem(int audit) { Audit = audit.ToString(System.Globalization.CultureInfo.InvariantCulture); }
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        generated.Should().Contain("new global::UpdateItem()");
        generated.Should().Contain("Audit = audit,");
    }

    [TestMethod]
    public void McpGeneratorSkipsConstructorsItCannotCall()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            public class BaseRequest
            {
                public string Audit { get; set; } = string.Empty;
            }
            /// <summary>Updates an item.</summary>
            [McpTool(Name = "items.update")]
            public sealed class UpdateItem : BaseRequest, IRequest<UpdateItem, string>
            {
                public UpdateItem() { }
                private UpdateItem(string audit) { Audit = audit; }
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        generated.Should().Contain("new global::UpdateItem()");
        generated.Should().Contain("Audit = audit,");
    }

    [TestMethod]
    public void McpGeneratorDefaultsIntroducedToOneLikeTheVersioningAttribute()
    {
        // [Versioning] without Introduced means version 1, as the attribute's default and the other generators say.
        var result = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Gets an item.</summary>
            [McpTool(Name = "items.get")]
            [Versioning]
            public sealed record GetItem(int Id) : IQuery<GetItem, string>;
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("[1] = [\"items.get\"]");
    }

    [TestMethod]
    public void McpGeneratorBindsOverriddenAndHiddenPropertiesOnce()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(_overriddenAndHiddenContract);

        errors.Should().BeEmpty();
        _occurrences(generated, "Audit = audit,").Should().Be(1);
        _occurrences(generated, "Tenant = tenant,").Should().Be(1);
    }

    private const string _adapterNameMembers =
        """
        public string Services { get; init; } = string.Empty;
        public string CancellationToken { get; init; } = string.Empty;
        public string Request { get; init; } = string.Empty;
        public string Result { get; init; } = string.Empty;
        public string Event { get; init; } = string.Empty;
        public string Await { get; init; } = string.Empty;
        """;

    [TestMethod]
    [DataRow("", _adapterNameMembers)]
    [DataRow("public record BaseRequest { " + _adapterNameMembers + " }", "")]
    public void McpGeneratorBindsPropertiesNamedLikeAdapterIdentifiersOrKeywords(string baseMembers, string members)
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            {{(baseMembers.Length == 0 ? "public record BaseRequest { }" : baseMembers)}}
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem : BaseRequest, IRequest<UpdateItem, string>
            {
                {{members}}
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        // The tool's input schema keeps the property names, so the parameters are not renamed.
        generated.Should().Contain("string services,").And.Contain("string cancellationToken,")
            .And.Contain("string request,").And.Contain("string result,").And.Contain("string @event,").And.Contain("string @await,");
    }

    [TestMethod]
    [DataRow("public record BaseRequest { }", "public required string Audit { get; init; }")]
    [DataRow("public record BaseRequest { public required string Audit { get; init; } }", "")]
    public void McpGeneratorSetsRequiredMembersTheChosenConstructorDoesNotSet(string baseType, string member)
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            {{baseType}}
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem : BaseRequest, IRequest<UpdateItem, string>
            {
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public UpdateItem() { }
                public UpdateItem(string audit) { Audit = audit; }
                {{member}}
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        _occurrences(generated, "Audit = audit,").Should().Be(1);
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsOverriddenAndHiddenPropertiesOnce()
    {
        var (generated, errors) = _runAndCompile<ArkMinimalApiEndpointGenerator>(
            _overriddenAndHiddenContract);

        errors.Should().BeEmpty();
        _occurrences(generated, " Audit = Audit").Should().Be(1);
        _occurrences(generated, " Tenant = Tenant").Should().Be(1);
    }

    [TestMethod]
    public void AzureFunctionsGeneratorBindsOverriddenAndHiddenPropertiesOnce()
    {
        var (generated, errors) = _runAndCompile<AzureFunctionsEndpointGenerator>(_overriddenAndHiddenContract);

        errors.Should().BeEmpty();
        _occurrences(generated, "Audit = ").Should().Be(1);
        _occurrences(generated, "Tenant = ").Should().Be(1);
    }

    // A private new member does not hide the public base property from callers outside the type.
    private const string _privatelyHiddenContract =
        """
        using Ark.Tools.MediatorFramework;
        using Ark.Tools.Solid;
        [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
        public sealed class ContractMarker { }
        public record BaseRequest
        {
            [HttpQuery]
            public string Tenant { get; init; } = string.Empty;
        }
        [HttpEndpoint("POST", "/items/{id}")]
        public sealed record Update : BaseRequest, IRequest<Update, string>
        {
            [HttpRoute]
            public System.Guid Id { get; init; }
            private new string Tenant { get; init; } = string.Empty;
        }
        """;

    [TestMethod]
    public void MinimalApiGeneratorBindsAPublicBasePropertyHiddenByAPrivateOne()
    {
        var (generated, errors) = _runAndCompile<ArkMinimalApiEndpointGenerator>(
            _privatelyHiddenContract);

        errors.Should().BeEmpty();
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Tenant\")] string Tenant");
        _occurrences(generated, " Tenant = Tenant").Should().Be(1);
    }

    [TestMethod]
    public void AzureFunctionsGeneratorBindsAPublicBasePropertyHiddenByAPrivateOne()
    {
        var (generated, errors) = _runAndCompile<AzureFunctionsEndpointGenerator>(_privatelyHiddenContract);

        errors.Should().BeEmpty();
        generated.Should().Contain("_qs_Tenant");
        _occurrences(generated, "Tenant = ").Should().Be(1);
    }

    [TestMethod]
    public void GrpcGeneratorMapsOverriddenAndHiddenPropertiesOnce()
    {
        var (generated, errors) = _runAndCompile<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [ProtoContract]
            public class BaseRequest
            {
                [ProtoMember(1)]
                public virtual string Audit { get; set; } = string.Empty;
                [ProtoMember(2)]
                public string Tenant { get; set; } = string.Empty;
            }
            [GrpcMethod("Update")]
            [GrpcService("Items")]
            [ProtoContract]
            public sealed class Update : BaseRequest, IRequest<Update, UpdateResponse>
            {
                [ProtoMember(1)]
                public override string Audit { get; set; } = string.Empty;
                [ProtoMember(2)]
                public new string Tenant { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class UpdateResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        errors.Should().BeEmpty();
        _occurrences(generated, " audit = ").Should().Be(1);
        _occurrences(generated, " tenant = ").Should().Be(1);
    }

    [TestMethod]
    public void GrpcGeneratorReadsProtoMemberFromTheOverriddenProperty()
    {
        var (generated, errors) = _runAndCompile<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [ProtoContract]
            public class BaseRequest
            {
                [ProtoMember(1)]
                public virtual string Audit { get; set; } = string.Empty;
            }
            [GrpcMethod("Update")]
            [GrpcService("Items")]
            [ProtoContract]
            public sealed class Update : BaseRequest, IRequest<Update, UpdateResponse>
            {
                public override string Audit { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class UpdateResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        errors.Should().BeEmpty();
        _occurrences(generated, " audit = 1;").Should().Be(1);
    }

    [TestMethod]
    public void GrpcGeneratorReadsProtoMetadataFromTheOverriddenProperty()
    {
        var (generated, errors) = _runAndCompile<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [ProtoContract]
            public class BaseRequest
            {
                [ProtoMember(1), CompatibilityLevel(CompatibilityLevel.Level300)]
                public virtual System.Guid Audit { get; set; }
            }
            [GrpcMethod("Update")]
            [GrpcService("Items")]
            [ProtoContract]
            public sealed class Update : BaseRequest, IRequest<Update, UpdateResponse>
            {
                public override System.Guid Audit { get; set; }
            }
            [ProtoContract]
            public sealed class UpdateResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        errors.Should().BeEmpty();
        _occurrences(generated, "string audit = 1;").Should().Be(1);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorListsOverriddenAndHiddenPropertiesOnce()
    {
        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(_overriddenAndHiddenContract);

        _occurrences(generated, "CONTRACT Update.Audit ").Should().Be(1);
        _occurrences(generated, "CONTRACT Update.Tenant ").Should().Be(1);
    }

    private static (string Generated, IReadOnlyList<Diagnostic> Errors) _runAndCompile<TGenerator>(string source)
        where TGenerator : IIncrementalGenerator, new()
    {
        var (driver, compilation) = _runGeneratorDriver<TGenerator>(source, []);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var generated = string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()));
        var errors = generatedCompilation.GetDiagnostics()
            .Concat(driver.GetRunResult().Diagnostics)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
        return (generated, errors);
    }

    private static int _occurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [TestMethod]
    public void AzureFunctionsGeneratorBindsETagPreconditionAndEmitsResponseETag()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            public sealed class ItemResponse { [ETag] public string? Version { get; set; } }
            [HttpEndpoint("PUT", "/items/{id}")]
            public sealed class UpdateItem : IRequest<ItemResponse>
            {
                public string Id { get; set; } = string.Empty;
                [ETag] public string? ETag { get; set; }
            }
            """);

        result.Generated.Should().Contain("ArkAzureFunctionsResults.ReadPrecondition(request.HttpContext)");
        result.Generated.Should().Contain("body.ETag = _etag");
        result.Generated.Should().Contain("ArkAzureFunctionsResults.ApplyResponseETag(request.HttpContext");
        result.Generated.Should().Contain("_result.Version");
    }

    [TestMethod]
    public async Task AzureFunctionsAuthenticationUsesConfiguredPrincipalAndChallengesFailures()
    {
        var principal = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("sub", "caller")],
                "test"));
        var authentication = new StubAuthenticationService(
            AuthenticateResult.Success(new AuthenticationTicket(principal, "test")));
        var services = new ServiceCollection()
            .AddArkAzureFunctionsAuthentication(static options => options.Scheme = "test")
            .AddSingleton<IAuthenticationService>(authentication)
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
        };

        var result = await ArkAzureFunctionsInvocation.AuthenticateAsync(context, allowAnonymous: false);

        result.Should().BeNull();
        context.User.Should().BeSameAs(principal);

        var failureServices = new ServiceCollection()
            .AddArkAzureFunctionsAuthentication(static options => options.Scheme = "test")
            .AddSingleton<IAuthenticationService>(new StubAuthenticationService(
                AuthenticateResult.Fail("invalid")))
            .BuildServiceProvider();
        var failureContext = new DefaultHttpContext
        {
            RequestServices = failureServices,
        };

        var challenge = await ArkAzureFunctionsInvocation.AuthenticateAsync(
            failureContext, allowAnonymous: false);

        challenge.Should().NotBeNull();
        challenge.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ChallengeHttpResult>();
    }

    [TestMethod]
    public async Task AzureFunctionsEasyAuthRequiresTrustedPlatformAndRejectsMalformedHeaders()
    {
        var previous = Environment.GetEnvironmentVariable("WEBSITE_AUTH_ENABLED");
        try
        {
            Environment.SetEnvironmentVariable("WEBSITE_AUTH_ENABLED", "true");
            var services = new ServiceCollection()
                .AddLogging()
                .AddArkAzureFunctionsEasyAuthAuthentication()
                .BuildServiceProvider();
            var context = new DefaultHttpContext
            {
                RequestServices = services,
            };
            context.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new
                    {
                        claims = new[] { new { typ = "sub", val = "caller" } },
                    })));

            var result = await context.RequestServices
                .GetRequiredService<IAuthenticationService>()
                .AuthenticateAsync(context, "ArkAzureFunctionsEasyAuth");

            result.Succeeded.Should().BeTrue();
            result.Principal!.FindFirst("sub")!.Value.Should().Be("caller");

            var malformedServices = new ServiceCollection()
                .AddLogging()
                .AddArkAzureFunctionsEasyAuthAuthentication()
                .BuildServiceProvider();
            var malformedContext = new DefaultHttpContext
            {
                RequestServices = malformedServices,
            };
            malformedContext.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = "!";
            var malformed = await malformedContext.RequestServices
                .GetRequiredService<IAuthenticationService>()
                .AuthenticateAsync(malformedContext, "ArkAzureFunctionsEasyAuth");
            malformed.Succeeded.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("WEBSITE_AUTH_ENABLED", previous);
        }
    }

    [TestMethod]
    public async Task AzureFunctionsEasyAuthRejectsHeaderWhenPlatformAuthenticationIsDisabled()
    {
        var previous = Environment.GetEnvironmentVariable("WEBSITE_AUTH_ENABLED");
        try
        {
            Environment.SetEnvironmentVariable("WEBSITE_AUTH_ENABLED", "false");
            var services = new ServiceCollection()
                .AddLogging()
                .AddArkAzureFunctionsEasyAuthAuthentication()
                .BuildServiceProvider();
            var context = new DefaultHttpContext
            {
                RequestServices = services,
            };
            context.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = "ignored";

            var result = await context.RequestServices
                .GetRequiredService<IAuthenticationService>()
                .AuthenticateAsync(context, "ArkAzureFunctionsEasyAuth");

            result.Succeeded.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("WEBSITE_AUTH_ENABLED", previous);
        }
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsMessagePackEndpoints()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/messages", AcceptsMessagePack = true)]
            public sealed class GetMessages : IQuery<string> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF030");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsDuplicateRoutes()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/messages")]
            public sealed class GetMessages : IQuery<string> { }
            [HttpEndpoint("GET", "/messages")]
            public sealed class ListMessages : IQuery<string> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF031");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsDuplicateNames()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            namespace First
            {
                [HttpEndpoint("GET", "/messages")]
                public sealed class GetMessages : IQuery<string> { }
            }
            namespace Second
            {
                [HttpEndpoint("POST", "/messages")]
                public sealed class GetMessages : IQuery<string> { }
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF032");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsHostPrefixWithoutVersionToken()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/messages")]
            public sealed class GetMessages : IQuery<string> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF047");
        result.Generated.Should().NotContain("GetMessages_v1");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsConflictingHostPrefixes()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(GetMessages), "/other/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/messages")]
            public sealed class GetMessages : IQuery<string> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF048");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsInvalidContractSelections()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(
                typeof(ContractMarker),
                "/api/v{version}",
                ExcludedContracts = new[] { typeof(ContractMarker) })]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/messages")]
            public sealed class GetMessages : IQuery<string> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF049");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorRejectsPropertiesItWouldSilentlyDrop()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed record GetBooks : IQuery<string>
            {
                public int Id { get; init; }
                [HttpQuery] public int Skip { get; init; }
                public string? Author { get; init; }
                [ETag] public string? Version { get; init; }
                public string Display => "books";
            }
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBook : ICommand<DeleteBook>
            {
                public int Id { get; init; }
                public bool Force { get; init; }
            }
            [HttpEndpoint("HEAD", "/books/{id}")]
            public sealed record BookExists : IQuery<string>
            {
                public int Id { get; init; }
                public string? Edition { get; init; }
            }
            [HttpEndpoint("POST", "/books")]
            public sealed record CreateBook : IRequest<string>
            {
                public string Title { get; init; } = string.Empty;
            }
            """;
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Author", "Force", "Edition");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().NotContain("global::GetBooks");
        result.Generated.Should().NotContain("global::DeleteBook");
        result.Generated.Should().NotContain("global::BookExists");
        result.Generated.Should().Contain("global::CreateBook");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorRejectsRouteAndQueryTypesThatCannotBeConvertedFromAString()
    {
        // Functions applies the Minimal API rules: no collection or complex object binds from a string, while a query
        // string collection or an array of parseable elements receives every value.
        const string source =
            """
            using System;
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            public readonly struct BookCode
            {
                public static bool TryParse(string? value, out BookCode result) { result = default; return value is not null; }
            }
            [System.ComponentModel.TypeConverter(typeof(System.ComponentModel.TypeConverter))]
            public readonly struct RefCode
            {
                public static bool TryParse(ref string value, out RefCode result) { result = default; return true; }
                public static bool TryParse<TArg>(string value, out RefCode result) { result = default; return true; }
            }
            [System.ComponentModel.TypeConverter(typeof(System.ComponentModel.TypeConverter))]
            public sealed class RefName { }
            public class CodeBase<T> where T : CodeBase<T>, new()
            {
                public static bool TryParse(string? value, out T result) { result = new T(); return value is not null; }
            }
            public sealed class AisleCode : CodeBase<AisleCode>
            {
                public static bool TryParse(ReadOnlySpan<char> value, out AisleCode result) { result = new AisleCode(); return false; }
            }
            public enum Shade { NOT_SET = 0, Light = 1 }
            public readonly struct ShelfCode : IParsable<ShelfCode>
            {
                public static bool TryParse(string? value, out ShelfCode result) { result = default; return true; }
                static ShelfCode IParsable<ShelfCode>.Parse(string s, IFormatProvider? provider) => default;
                static bool IParsable<ShelfCode>.TryParse(string? s, IFormatProvider? provider, out ShelfCode result) { result = default; return true; }
            }
            [HttpEndpoint("GET", "/books/{codes}")]
            public sealed record ListBooks : IQuery<string>
            {
                [HttpRoute] public string[] Codes { get; init; } = [];
                [HttpQuery] public List<int> Ids { get; init; } = [];
                [HttpQuery] public Filter? Filter { get; init; }
                [HttpQuery] public Guid? Owner { get; init; }
                [HttpQuery] public Queue<string> Pending { get; init; } = new();
                [HttpQuery] public IReadOnlySet<string> Keys { get; init; } = new HashSet<string>();
                [HttpQuery] public System.Collections.Stack? Stack { get; init; }
                [HttpQuery] public int[,] Grid { get; init; } = new int[0, 0];
            }
            [HttpEndpoint("POST", "/books")]
            public sealed record CreateBooks : IRequest<string>
            {
                [HttpQuery] public Dictionary<string, string> Labels { get; init; } = [];
                public List<int> Pages { get; init; } = [];
            }
            [HttpEndpoint("GET", "/authors")]
            public sealed record ListAuthors : IQuery<string>
            {
                [HttpQuery] public IEnumerable<string> Sort { get; init; } = [];
                [HttpQuery] public string[] Names { get; init; } = [];
                [HttpQuery] public List<string> Tags { get; init; } = [];
                [HttpQuery] public int Skip { get; init; }
                [HttpQuery] public int[] Years { get; init; } = [];
                [HttpQuery] public Guid?[] Owners { get; init; } = [];
                [HttpQuery] public BookCode[] BookCodes { get; init; } = [];
                [HttpQuery] public DayOfWeek[] Days { get; init; } = [];
                [HttpQuery] public RefCode Ref { get; init; }
                [HttpQuery] public RefCode? MaybeRef { get; init; }
            #nullable enable
                [HttpQuery] public RefName? MaybeName { get; init; }
            #nullable disable
                [HttpQuery] public string Title { get; init; } = "";
            #nullable restore
                [HttpQuery] public Microsoft.Extensions.Primitives.StringValues? Values { get; init; }
                [HttpQuery] public Guid? Owner { get; init; }
                [HttpQuery] public DateTime From { get; init; }
                [HttpQuery] public DateTimeOffset At { get; init; }
                [HttpQuery] public DateOnly Day { get; init; }
                [HttpQuery] public ShelfCode Shelf { get; init; }
                [HttpQuery] public AisleCode[] Aisles { get; init; } = [];
                [HttpQuery] public Ark.Tools.Core.EvolvableEnum<Shade> Kind { get; init; }
                [HttpQuery] public Ark.Tools.Core.EvolvableEnum<Shade>? MaybeKind { get; init; }
                [HttpQuery] public Ark.Tools.Core.EvolvableEnum<Shade>[] Kinds { get; init; } = [];
            }
            """;
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Codes", "Ids", "Filter", "Pending", "Keys", "Stack", "Grid", "Labels");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostics.Single(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture).Contains("'Ids'", StringComparison.Ordinal))
            .GetMessage(CultureInfo.InvariantCulture)
            .Should().Be("HTTP endpoint 'ListBooks' binds property 'Ids' from the route or query string, but its type 'System.Collections.Generic.List<int>' cannot be converted from a string");
        result.Generated.Should().NotContain("global::ListBooks");
        result.Generated.Should().NotContain("global::CreateBooks");
        result.Generated.Should().Contain(
            "body = body with { Sort = global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.OfType<string>(_qs_Sort)) };");
        result.Generated.Should().Contain(
            "body = body with { Names = global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.OfType<string>(_qs_Names)) };");
        result.Generated.Should().Contain(
            "body = body with { Tags = new global::System.Collections.Generic.List<string>(global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.OfType<string>(_qs_Tags))) };");
        result.Generated.Should().Contain("if (_raw_Skip is null || !int.TryParse(_raw_Skip, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_Skip))");
        result.Generated.Should().Contain("var _query_Years = new int[_qs_Years.Count];");
        result.Generated.Should().Contain("var _raw_Years = _qs_Years[_i_Years];");
        result.Generated.Should().Contain("_query_Years[_i_Years] = _value_Years!;");
        result.Generated.Should().Contain("var _query_Owners = new global::System.Guid?[_qs_Owners.Count];");
        result.Generated.Should().Contain("if (!string.IsNullOrEmpty(_raw_Owners))");
        result.Generated.Should().Contain("!global::BookCode.TryParse(_raw_BookCodes, out var _value_BookCodes)");
        // Enums parse case-sensitively and dates with the DateTimeStyles ASP.NET Core passes, as Minimal API does.
        result.Generated.Should().Contain("!global::System.Enum.TryParse<global::System.DayOfWeek>(_raw_Days, out var _value_Days)");
        result.Generated.Should().Contain("global::System.DateTime.TryParse(_raw_From, global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.AllowWhiteSpaces | global::System.Globalization.DateTimeStyles.AdjustToUniversal, out var _value_From)");
        result.Generated.Should().Contain("global::System.DateTimeOffset.TryParse(_raw_At, global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.AllowWhiteSpaces | global::System.Globalization.DateTimeStyles.AssumeUniversal, out var _value_At)");
        result.Generated.Should().Contain("global::System.DateOnly.TryParse(_raw_Day, global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var _value_Day)");
        // An explicit IParsable<T> implementation wins over a public TryParse(string, out T), as in Minimal API.
        result.Generated.Should().Contain("!global::Ark.Tools.MediatorFramework.AzureFunctions.ArkAzureFunctionsBinding.TryParse<global::ShelfCode>(_raw_Shelf, out var _value_Shelf)");
        // An EvolvableEnum binds through its own TryParse, alone, nullable or in an array, as on Minimal API.
        result.Generated.Should().Contain("!global::Ark.Tools.Core.EvolvableEnum<global::Shade>.TryParse(_raw_Kind, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_Kind)");
        result.Generated.Should().Contain("!global::Ark.Tools.Core.EvolvableEnum<global::Shade>.TryParse(_raw_MaybeKind, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_MaybeKind)");
        result.Generated.Should().Contain("var _query_Kinds = new global::Ark.Tools.Core.EvolvableEnum<global::Shade>[_qs_Kinds.Count];");
        // A TryParse inherited from a base type is called, as ASP.NET Core does.
        // It is called on its declaring type, so an overload declared on the derived type cannot hide it.
        result.Generated.Should().Contain("!global::CodeBase<global::AisleCode>.TryParse(_raw_Aisles, out var _value_Aisles)");
        // A TryParse taking the value by ref, or generic, is not callable as a parser: the type converter is used.
        result.Generated.Should().Contain("!global::Ark.Tools.Core.ArkTypeConverter.TryConvertSafe<global::RefCode>(_raw_Ref, out var _value_Ref)");
        // As in Minimal API, which ignores initializers, an absent non-nullable value is required and an absent nullable
        // value binds null.
        result.Generated.Should().Contain("return global::Microsoft.AspNetCore.Http.Results.Problem(statusCode: 400, title: \"BINDING_FAILURE\", detail: \"Required query value 'Skip' was not provided.\");");
        result.Generated.Should().Contain("        else" + Environment.NewLine + "            body = body with { Owner = default };");
        // A nullable StringValues receives every value, and binds null when absent, as Minimal API binds it natively.
        result.Generated.Should().Contain("body = body with { Values = _qs_Values };");
        result.Generated.Should().Contain("        else" + Environment.NewLine + "            body = body with { Values = default };");
        result.Generated.Should().NotContain("TryConvertSafe<global::Microsoft.Extensions.Primitives.StringValues>");
        // As in Minimal API, an empty Guid? is parsed and fails, while an empty value of a nullable type bound through its
        // type converter sets the property to null, which also clears a value the body set.
        result.Generated.Should().Contain("if (_raw_Owner is null || !global::System.Guid.TryParse(_raw_Owner, global::System.Globalization.CultureInfo.InvariantCulture, out var _value_Owner))");
        result.Generated.Should().NotContain("if (!string.IsNullOrEmpty(_raw_Owner))");
        result.Generated.Should().Contain("if (!string.IsNullOrEmpty(_raw_MaybeRef))");
        result.Generated.Should().Contain("else" + Environment.NewLine + "                body = body with { MaybeRef = default };");
        // Only a Nullable<T> skips its converter on an empty value: a nullable reference type runs it, as on Minimal API.
        result.Generated.Should().Contain("if (_raw_MaybeName is null || !global::Ark.Tools.Core.ArkTypeConverter.TryConvertSafe<global::RefName>(_raw_MaybeName, out var _value_MaybeName))");
        result.Generated.Should().NotContain("if (!string.IsNullOrEmpty(_raw_MaybeName))");
        // A reference type outside a nullable context is required, as the Minimal API generator emits it non-nullable.
        result.Generated.Should().Contain("detail: \"Required query value 'Title' was not provided.\");");
        // An absent collection or array binds as empty, as Minimal API does.
        result.Generated.Should().Contain(
            "body = body with { Tags = new global::System.Collections.Generic.List<string>(global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.OfType<string>(global::Microsoft.Extensions.Primitives.StringValues.Empty))) };");
        result.Generated.Should().Contain("body = body with { Years = global::System.Array.Empty<int>() };");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorRejectsRouteAndQueryPropertiesThatCannotBeSet()
    {
        // Functions sets every bound property after constructing the contract, so a route or query property without a
        // public setter or init accessor, constructor-bound or not, would never receive its value.
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed class GetBook(int id) : IQuery<string>
            {
                public int Id { get; } = id;
                [HttpQuery] public int Page { get; }
                [HttpQuery] public int Size { get; init; }
            }
            """;
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Id", "Page");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostics.Single(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture).Contains("'Page'", StringComparison.Ordinal))
            .GetMessage(CultureInfo.InvariantCulture)
            .Should().Be("HTTP endpoint 'GetBook' binds property 'Page' from the route or query string, but the property has no public setter or init accessor, which Azure Functions needs to set it");
        result.Generated.Should().NotContain("global::GetBook");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorKeepsRouteAndQueryLocalsApart()
    {
        // A property bound from both the route and the query string binds from the route only, as in Minimal API, so
        // a query value cannot override the route identity and the generated locals cannot collide.
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed record GetBook : IQuery<string>
            {
                [HttpQuery] public int Id { get; init; }
            }
            """;
        var (driver, compilation) = _runGeneratorDriver<AzureFunctionsEndpointGenerator>(source, []);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);

        string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()))
            .Should().Contain("var _raw_Id = request.RouteValues[\"Id\"]?.ToString();")
            .And.NotContain("request.Query.TryGetValue(\"Id\", out var _qs_Id)");
        generatedCompilation.GetDiagnostics().Should().NotContain(static diagnostic => diagnostic.Id == "CS0128" || diagnostic.Id == "CS0136");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorAcceptsNullableTryParseResults()
    {
        // A custom TryParse may declare its out parameter nullable without [NotNullWhen(true)]; the generated
        // assignment after a successful parse must not raise a nullable warning under warnings-as-errors.
        const string source =
            """
            #nullable enable
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            public sealed class Tag
            {
                public static bool TryParse(string? value, out Tag? result) { result = value is null ? null : new Tag(); return result is not null; }
            }
            [HttpEndpoint("GET", "/tags")]
            public sealed record ListTags : IQuery<ListTags, string>
            {
                [HttpQuery] public Tag Label { get; init; } = new();
                [HttpQuery] public Tag[] Labels { get; init; } = [];
            }
            """;
        var (driver, compilation) = _runGeneratorDriver<AzureFunctionsEndpointGenerator>(source, []);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);

        string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()))
            .Should().Contain("global::Tag.TryParse(_raw_Label, out var _value_Label)");
        generatedCompilation.GetDiagnostics().Should().NotContain(static diagnostic => diagnostic.Id == "CS8601");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorReportsReferencedDroppedPropertyAtTheHost()
    {
        var contracts = _createMetadataReference(
            "Contracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                [HttpQuery] public int Skip { get; init; }
                public int Limit { get; init; }
            }
            """);
        const string source =
            """
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            """;

        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source, [], contracts);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF059").Subject;
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Limit'");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Contain("HttpHost(typeof(ContractMarker)");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorEnforcesMaxRequestBodySize()
    {
        var result = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("POST", "/messages", MaxRequestBodySizeBytes = 1024)]
            public sealed class PostMessage : IRequest<string>
            {
                public string Text { get; set; } = string.Empty;
            }
            [HttpEndpoint("GET", "/messages")]
            public sealed class GetMessages : IQuery<string> { }
            """);

        result.Generated.Should().Contain("ArkAzureFunctionsHttp.EnforceMaxRequestBodySize(request, 1024L)");
        result.Generated.Should().ContainAll("PostMessage_v1", "GetMessages_v1");
        result.Generated.Split("GetMessages_v1")[1].Should().NotContain("EnforceMaxRequestBodySize");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorOutputIsDeterministicAcrossRuns()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/greetings/{id}")]
            [Versioning(Introduced = 1, Retired = 3)]
            public sealed class GetGreeting : IQuery<string> { public string Id { get; set; } = string.Empty; }
            [HttpEndpoint("POST", "/greetings")]
            public sealed class CreateGreeting : IRequest<string> { public string Message { get; set; } = string.Empty; }
            [HttpEndpoint("DELETE", "/greetings/{id}")]
            public sealed class DeleteGreeting : ICommand<DeleteGreeting> { public string Id { get; set; } = string.Empty; }
            """;

        var first = _runGenerator<AzureFunctionsEndpointGenerator>(source);
        var second = _runGenerator<AzureFunctionsEndpointGenerator>(source);

        second.Should().Be(first);
        first.Should().ContainAll("GetGreeting_v1", "GetGreeting_v2", "CreateGreeting_v1", "DeleteGreeting_v1");
    }

    [TestMethod]
    public void RebusGeneratorRejectsStreamingResponses()
    {
        var result = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage]
            public sealed class StreamMessage : IRequest<IAsyncEnumerable<string>> { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF019");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorIsDeterministicAndIncludesNestedFields()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            public sealed record Response(Inner Value);
            public sealed record Inner([property: ProtoMember(1)] string Name);
            public static class Operations
            {
                public static class Items
                {
                    [Versioning(Introduced = 1, Retired = 3)]
                    [HttpEndpoint("GET", "/v{version}/items")]
                    [GrpcMethod("GetItem")]
                    public sealed class GetItem : IQuery<Response>
                    {
                        [ProtoMember(1)]
                        public int Id { get; set; }
                    }
                }
            }
            """;

        var first = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);
        var second = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        first.Should().Be(second);
        first.Should().Contain("CONTRACT Response.Value.Name");
        first.Should().Contain("CONTRACT Operations.Items.GetItem -> Response [group=Ark] [http=GET /v{version}/items] [grpc=GetItem] [version=1-2]");
        first.Should().Contain("CONTRACT Operations.Items.GetItem.Id : int");
        first.Should().Contain("CONTRACT Response");
        first.Should().NotContain("GRPC-FIELD");
        first.Should().NotContain("HTTP GET");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsExplicitEntriesForStrictEnumMembers()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public enum Status { NOT_SET = 0, Active = 1, Archived = 2 }
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<Status>
            {
                public int Id { get; set; }
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Should().Contain("ENUM Status.NOT_SET=0");
        generated.Should().Contain("ENUM Status.Active=1");
        generated.Should().Contain("ENUM Status.Archived=2");
        generated.Should().NotContain("EVOLVABLE-ENUM");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorTracksMcpToolContracts()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class Item
            {
                public string Name { get; set; } = "";
            }
            [ApiGroup("books")]
            [Versioning(Introduced = 2)]
            [McpTool(Name = "get")]
            public sealed class GetBook : IQuery<Item>
            {
                public int Id { get; set; }
            }
            [HttpEndpoint("POST", "/items")]
            [McpTool]
            public sealed class CreateItem : IRequest<Item>
            {
                public string Name { get; set; } = "";
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Should().Contain("CONTRACT GetBook -> Item [group=books] [mcp=books.get] [version=2+]");
        generated.Should().Contain("CONTRACT GetBook.Id : int");
        generated.Should().Contain("CONTRACT Item.Name : string");
        generated.Should().Contain("CONTRACT CreateItem -> Item [group=Ark] [http=POST /items] [mcp=CreateItem] [version=1+]");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorTracksFieldsOfMessageOnlyContract()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            [Message]
            public sealed class RecalculatePrint
            {
                public int Id { get; set; }
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Should().Contain("CONTRACT RecalculatePrint -> RecalculatePrint [group=Ark]");
        generated.Should().Contain("CONTRACT RecalculatePrint.Id : int");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorTracksFieldsOfEventOnlyContract()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            [Event]
            public sealed class PrintCompleted
            {
                public int Id { get; set; }
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Should().Contain("CONTRACT PrintCompleted -> PrintCompleted [group=Ark]");
        generated.Should().Contain("CONTRACT PrintCompleted.Id : int");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorListsMultiAttributeContractOnce()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;
            [Message, RebusMessage]
            public sealed class RecalculatePrint
            {
                public int Id { get; set; }
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Split("CONTRACT RecalculatePrint.Id : int").Length.Should().Be(2);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorWalksMultiTransportContractOnce()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/prints/{id}")]
            [GrpcMethod("Recalculate")]
            [RebusMessage]
            public sealed class RecalculatePrint : IRequest<RecalculatePrint, string>
            {
                public int Id { get; set; }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "ApiSurfaceSingleWalk",
            [CSharpSyntaxTree.ParseText(source)],
            _platformReferences.Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(RebusMessageAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
            ]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator().AsSourceGenerator()],
            optionsProvider: new TestAnalyzerConfigOptionsProvider(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["build_property.ArkApiSurfaceEnabled"] = "true",
                }),
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));

        var result = driver.RunGenerators(compilation).GetRunResult().Results.Single();

        result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error && !d.Id.StartsWith("ARKAPI", StringComparison.Ordinal))
            .Should().BeEmpty();
        result.TrackedSteps["ApiSurfaceTypeSpec"]
            .SelectMany(static step => step.Outputs)
            .Count(static output => output.Value is not null)
            .Should().Be(1);
        result.GeneratedSources.Single().SourceText.ToString()
            .Split("CONTRACT RecalculatePrint.Id : int").Length.Should().Be(2);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsExplicitEntriesForEvolvableEnumMembers()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using Ark.Tools.Core;
            public enum Status : byte { NOT_SET = 0, Active = 1, Archived = 2 }
            public sealed record Response(EvolvableEnum<Status, byte> Status);
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<Response>
            {
                public int Id { get; set; }
            }
            """;

        var generated = _runGenerator<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(source);

        generated.Should().Contain("EVOLVABLE-ENUM Status.NOT_SET=0");
        generated.Should().Contain("EVOLVABLE-ENUM Status.Active=1");
        generated.Should().Contain("EVOLVABLE-ENUM Status.Archived=2");
        generated.Should().NotContain("\nENUM Status.");
    }

    [TestMethod]
    public void ResponseETagIsEmittedOnlyForMarkedResponses()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed record Response([property: ETag] string? Token);
            [HttpEndpoint("GET", "/etag")]
            public sealed class GetETag : IQuery<Response> { }
            """);

        generated.Should().Contain("ApplyResponseETag");
        generated.Should().Contain("result.Token");

        var withoutETag = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed record Response(string? Token);
            [HttpEndpoint("GET", "/plain")]
            public sealed class GetPlain : IQuery<Response> { }
            """);

        withoutETag.Should().NotContain("ApplyResponseETag");
    }

    [TestMethod]
    public void ApplyResponseETagSetsHeaderAndHandlesConditionalRequests()
    {
        var context = new DefaultHttpContext();
        ArkETag.ApplyResponseETag(context, "abc", conditionalGet: true).Should().BeNull();
        context.Response.Headers.ETag.ToString().Should().Be("\"abc\"");

        context.Request.Headers.IfNoneMatch = "\"abc\"";
        var notModified = ArkETag.ApplyResponseETag(context, "abc", conditionalGet: true);
        notModified.Should().NotBeNull();
        notModified.Should().BeAssignableTo<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);

        ArkETag.ApplyResponseETag(context, "abc", conditionalGet: false).Should().BeNull();

        ArkETag.ApplyResponseETag(context, null, conditionalGet: true).Should().BeNull();
        var emptyTokenContext = new DefaultHttpContext();
        ArkETag.ApplyResponseETag(emptyTokenContext, "", conditionalGet: true).Should().BeNull();
        emptyTokenContext.Response.Headers.ETag.ToString().Should().BeEmpty();
        Action invalid = static () => ArkETag.ApplyResponseETag(new DefaultHttpContext(), "bad\r\n", false);
        invalid.Should().Throw<InvalidOperationException>();
        Action quoted = static () => ArkETag.ApplyResponseETag(new DefaultHttpContext(), "bad\"token", false);
        quoted.Should().Throw<InvalidOperationException>();
    }

    [TestMethod]
    public void MinimalApiGeneratorExpandsVersionedRoutes()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Versioning(Introduced = 1, Retired = 3)]
            [HttpEndpoint("GET", "/api/v{version}/greetings/{id}")]
            public sealed class GetGreeting : IQuery<string>
            {
                public string Id { get; set; } = string.Empty;
            }

            """);

        result.Generated.Should().Contain("VersionedRoute(versionPrefix, \"/api/v{version}/greetings/{id}\", true, 1)");
        result.Generated.Should().Contain("VersionedRoute(versionPrefix, \"/api/v{version}/greetings/{id}\", true, 2)");
        result.Generated.Should().NotContain("VersionedRoute(versionPrefix, \"/api/v{version}/greetings/{id}\", true, 3)");
        result.Generated.Should().Contain("WithGroupName(endpointBuilder, \"v1\")");
        result.Generated.Should().Contain("WithTags(endpointBuilder, \"Ark\")");
        result.Generated.Should().Contain("WithName(endpointBuilder, \"GetGreeting_v1\")");
        result.Generated.Should().Contain("WithName(endpointBuilder, \"GetGreeting_v2\")");
    }

    [TestMethod]
    public void MinimalApiGeneratorConfiguresVersionPrefixAtMappingTime()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Versioning(Introduced = 1, Retired = 3)]
            [HttpEndpoint("GET", "/items")]
            public sealed class GetItem : IQuery<string> { }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("string? versionPrefix = null");
        result.Generated.Should().Contain("versionPrefix ?? \"/api/v{version}\"");
        result.Generated.Should().Contain("VersionedRoute(versionPrefix, \"/items\", true, 1)");
        result.Generated.Should().Contain("VersionedRoute(versionPrefix, \"/items\", true, 2)");

        var explicitTemplate = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Versioning(Introduced = 1)]
            [HttpEndpoint("GET", "/legacy/v{version}/items")]
            public sealed class GetLegacyItem : IQuery<string> { }
            """);

        explicitTemplate.Generated.Should().Contain("VersionedRoute(versionPrefix, \"/legacy/v{version}/items\", true, 1)");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsVersionPrefixWithoutToken()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            MapArkEndpointsFromAssembly<Marker>(versionPrefix: "/api/v1");
            public sealed class Marker;
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF020");
    }

    [TestMethod]
    public void MinimalApiGeneratorPropagatesXmlDocumentation()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>Gets a documented value.</summary>
            /// <remarks>The value is read from the contract.</remarks>
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>The route identifier.</summary>
                public string Id { get; set; } = string.Empty;
            }
            """);

        generated.Should().Contain("WithSummary(endpointBuilder, \"Gets a documented value.\")");
        generated.Should().Contain("WithDescription(endpointBuilder, \"The value is read from the contract.\")");
        generated.Should().Contain("ArkDocumentationMetadata");
        generated.Should().Contain("[\"Id\"] = \"The route identifier.\"");

        var undocumented = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/undocumented")]
            public sealed class GetUndocumented : IQuery<string> { }
            """);
        undocumented.Should().NotContain("WithSummary(");
        undocumented.Should().NotContain("ArkDocumentationMetadata");
    }

    [TestMethod]
    public void GeneratorsPreferDescriptionAttributesOverXmlDocumentation()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>XML endpoint summary.</summary>
            /// <remarks>XML endpoint remarks.</remarks>
            [Description("Attribute endpoint description.")]
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>XML property summary.</summary>
                [Description("Attribute property description.")]
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"Attribute endpoint description.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"Attribute property description.\"");
        minimalApi.Should().NotContain("XML endpoint");
        minimalApi.Should().NotContain("XML property");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>XML endpoint summary.</summary>
            [Description("Attribute endpoint description.")]
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse>
            {
                /// <summary>XML property summary.</summary>
                [Description("Attribute property description.")]
                [ProtoMember(1)]
                public string Id { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class DocumentedResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        grpc.Should().Contain("// Attribute endpoint description.");
        grpc.Should().Contain("// Attribute property description.");
        grpc.Should().NotContain("XML endpoint");
        grpc.Should().NotContain("XML property");

        var mcp = _runGenerator<McpToolGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>XML endpoint summary.</summary>
            /// <remarks>XML endpoint remarks.</remarks>
            [Description("Attribute endpoint description.")]
            [McpTool]
            public sealed record GetDocumented : IQuery<GetDocumented, string>
            {
                /// <summary>XML property summary.</summary>
                [Description("Attribute property description.")]
                public string Id { get; init; } = string.Empty;
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        mcp.Should().Contain("Description(\"Attribute endpoint description.\")");
        mcp.Should().Contain("Description(\"Attribute property description.\")");
        mcp.Should().NotContain("XML endpoint");
        mcp.Should().NotContain("XML property");
    }

    [TestMethod]
    public void GeneratorsCompileMultilineDescriptionAttributes()
    {
        var (grpcDriver, grpcCompilation) = _runGeneratorDriver<ArkGrpcEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [Description("line 1\nline 2")]
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<GetDocumented, DocumentedResponse> { }
            [ProtoContract]
            public sealed class DocumentedResponse { }
            """,
            []);
        grpcDriver.RunGeneratorsAndUpdateCompilation(grpcCompilation, out var generatedGrpcCompilation, out _);
        generatedGrpcCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var (mcpDriver, mcpCompilation) = _runGeneratorDriver<McpToolGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            [Description("line 1\nline 2")]
            [McpTool]
            public sealed class RunCommand : ICommand { }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """,
            []);
        mcpDriver.RunGeneratorsAndUpdateCompilation(mcpCompilation, out var generatedMcpCompilation, out _);
        mcpDriver.GetRunResult().Results.Single().Diagnostics.Should().NotContain(
            static diagnostic => diagnostic.Id == "ARKMF055");
        generatedMcpCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [TestMethod]
    public void MinimalApiAndGrpcNormalizeDescriptionAttributesTheSameWay()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Description("a\n  b")]
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                [Description("c\n  d")]
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"a b\")");
        minimalApi.Should().Contain("[\"Id\"] = \"c d\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [Description("a\n  b")]
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse>
            {
                [Description("c\n  d")]
                [ProtoMember(1)]
                public string Id { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class DocumentedResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        grpc.Should().Contain("// a b");
        grpc.Should().Contain("// c d");
    }

    [TestMethod]
    public void McpGeneratorReadsDocumentationLikeTheOtherTransports()
    {
        var (generated, errors) = _runAndCompile<McpToolGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Returns <see langword="null"/> for <paramref name="id"/>
            /// when left &gt; right.</summary>
            /// <remarks>See <see cref="System.String"/>.</remarks>
            [McpTool(Name = "items.get")]
            public sealed record GetItem : IQuery<GetItem, string>
            {
                /// <summary>XML property summary.</summary>
                [Description]
                public string Id { get; init; } = string.Empty;
                [Description("c\n  d")]
                public string Name { get; init; } = string.Empty;
            }
            /// <summary>XML endpoint summary.</summary>
            [Description("  ")]
            [McpTool(Name = "items.update")]
            public sealed record UpdateItem : IRequest<UpdateItem, string>
            {
                public int Id { get; init; }
            }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class McpContext { }
            """);

        errors.Should().BeEmpty();
        generated.Should().Contain("Description(\"Returns null for id when left > right. See String.\")");
        generated.Should().Contain("Description(\"XML property summary.\")] string id");
        generated.Should().Contain("Description(\"c d\")] string name");
        generated.Should().Contain("Description(\"XML endpoint summary.\")");
    }

    [TestMethod]
    public void MinimalApiAndGrpcUseXmlDocumentationWhenDescriptionAttributeIsEmpty()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>XML endpoint summary.</summary>
            /// <remarks>XML endpoint remarks.</remarks>
            [Description("  ")]
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>XML property summary.</summary>
                [Description]
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"XML endpoint summary.\")");
        minimalApi.Should().Contain("WithDescription(endpointBuilder, \"XML endpoint remarks.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"XML property summary.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using System.ComponentModel;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>XML endpoint summary.</summary>
            [Description("")]
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse>
            {
                /// <summary>XML property summary.</summary>
                [Description]
                [ProtoMember(1)]
                public string Id { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class DocumentedResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        grpc.Should().Contain("// XML endpoint summary.");
        grpc.Should().Contain("// XML property summary.");
    }

    [TestMethod]
    public void GeneratorsNormalizeMultilineAndEntityEncodedXmlDocumentation()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>
            /// First line
            /// second line where left &gt; right.
            /// </summary>
            /// <remarks>
            /// A multiline explanation
            /// with an entity &gt; 0.
            /// </remarks>
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>
                /// The documented
                /// identifier.
                /// </summary>
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"First line second line where left > right.\")");
        minimalApi.Should().Contain("WithDescription(endpointBuilder, \"A multiline explanation with an entity > 0.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"The documented identifier.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>
            /// First line
            /// second line where left &gt; right.
            /// </summary>
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse>
            {
                /// <summary>
                /// A documented
                /// identifier &gt; zero.
                /// </summary>
                [ProtoMember(1)]
                public string Id { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class DocumentedResponse
            {
                [ProtoMember(1)]
                public string Value { get; set; } = string.Empty;
            }
            """);

        grpc.Should().Contain("// First line second line where left > right.");
    }

    [TestMethod]
    public void GeneratorsExtractInheritedAndSeeCrefDocumentation()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public class DocumentedBase
            {
                /// <summary>The inherited <see cref="System.String"/> identifier.</summary>
                public string Id { get; set; } = string.Empty;
            }
            /// <summary>Gets the inherited value.</summary>
            [HttpEndpoint("GET", "/inherited/{id}")]
            public sealed class GetInherited : DocumentedBase, IQuery<string> { }
            """);

        minimalApi.Should().Contain("[\"Id\"] = \"The inherited String identifier.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            public class DocumentedBase
            {
                /// <summary>The inherited <see cref="System.String"/> identifier.</summary>
                [ProtoMember(1)]
                public string Id { get; set; } = string.Empty;
            }
            [GrpcService("Documentation")]
            [GrpcMethod("GetInherited")]
            [ProtoContract]
            public sealed class GetInherited : DocumentedBase, IQuery<InheritedResponse> { }
            [ProtoContract]
            public sealed class InheritedResponse { }
            """);

        grpc.Should().Contain("// The inherited String identifier.");
    }

    [TestMethod]
    public void GeneratorsSeparateXmlDocumentationLineBreaksAndParagraphs()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>First line.<br/>Second line.</summary>
            /// <remarks><para>First paragraph.</para><para>Second paragraph.</para></remarks>
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>The <see cref="System.String"/>s identifier.</summary>
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"First line. Second line.\")");
        minimalApi.Should().Contain("WithDescription(endpointBuilder, \"First paragraph. Second paragraph.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"The Strings identifier.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>First line.<br/>Second line.</summary>
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse> { }
            [ProtoContract]
            public sealed class DocumentedResponse { }
            """);

        grpc.Should().Contain("// First line. Second line.");
    }

    [TestMethod]
    public void GeneratorsKeepTheTextOfLangwordParamrefAndHrefReferences()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>Returns <see langword="null"/> for <paramref name="id"/> of <typeparamref name="T"/>.</summary>
            /// <remarks>See <see href="https://example.com/a">the guide</see> or <see href="https://example.com/b"/>.</remarks>
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>The <see cref="System.String"/> identifier.</summary>
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"Returns null for id of T.\")");
        minimalApi.Should().Contain("WithDescription(endpointBuilder, \"See the guide or https://example.com/b.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"The String identifier.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>Returns <see langword="null"/> for <paramref name="id"/>.</summary>
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse> { }
            [ProtoContract]
            public sealed class DocumentedResponse { }
            """);

        grpc.Should().Contain("// Returns null for id.");
    }

    [TestMethod]
    public void GeneratorsKeepWhitespaceInsideLinkLabels()
    {
        var minimalApi = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            /// <summary>Read<see href="https://example.com/a"> the guide </see>now.</summary>
            /// <remarks>See<see href="https://example.com/b"> </see>.</remarks>
            [HttpEndpoint("GET", "/documented")]
            public sealed class GetDocumented : IQuery<string>
            {
                /// <summary>The <see cref="System.String"/>s identifier.</summary>
                public string Id { get; set; } = string.Empty;
            }
            """);

        minimalApi.Should().Contain("WithSummary(endpointBuilder, \"Read the guide now.\")");
        minimalApi.Should().Contain("WithDescription(endpointBuilder, \"Seehttps://example.com/b.\")");
        minimalApi.Should().Contain("[\"Id\"] = \"The Strings identifier.\"");

        var grpc = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            /// <summary>Read<see href="https://example.com/a"> the guide </see>now.</summary>
            [GrpcService("Documentation")]
            [GrpcMethod("GetDocumented")]
            [ProtoContract]
            public sealed class GetDocumented : IQuery<DocumentedResponse> { }
            [ProtoContract]
            public sealed class DocumentedResponse { }
            """);

        grpc.Should().Contain("// Read the guide now.");
    }

    [TestMethod]
    public void MinimalApiGeneratorUsesApiGroupAndReportsDuplicateOperationNames()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            namespace Api.Contracts;
            [ApiGroup("Public")]
            [HttpEndpoint("GET", "/one")]
            public sealed class First : IQuery<string> { }
            [HttpEndpoint("GET", "/two")]
            public sealed class Second : IQuery<string> { }
            """);

        result.Generated.Should().Contain("WithTags(endpointBuilder, \"Public\")");

        var result2 = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            namespace First
            {
                [HttpEndpoint("GET", "/one")]
                public sealed class Same : IQuery<string> { }
            }
            namespace Second
            {
                [HttpEndpoint("GET", "/two")]
                public sealed class Same : IQuery<string> { }
            }
            """);

        result2.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF016");
    }

    [TestMethod]
    public void AttributeGeneratorsIgnoreInvalidTargets()
    {
        var minimalApi = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/valid")]
            public sealed class ValidHttpEndpoint : IQuery<string> { }
            public sealed class InvalidHttpTarget
            {
                [HttpEndpoint("GET", "/invalid")]
                public void Method() { }
            }
            """);
        var grpc = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcMethod("Valid")]
            [ProtoContract]
            public sealed class ValidGrpcEndpoint : IQuery<ValidGrpcResponse> { }
            [ProtoContract]
            public sealed class ValidGrpcResponse { }
            public sealed class InvalidGrpcTarget
            {
                [GrpcMethod("Invalid")]
                public int Field;
            }
            """);
        var rebus = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage]
            public sealed class ValidRebusEndpoint : ICommand { }
            public sealed class InvalidRebusTarget
            {
                [RebusMessage]
                public void Method() { }
            }
            """);
        var apiSurface = _runGeneratorResult<Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/valid")]
            public sealed class ValidApiSurfaceEndpoint : IQuery<string> { }
            public sealed class InvalidApiSurfaceTargets
            {
                [HttpEndpoint("GET", "/invalid")] public void Http() { }
                [GrpcMethod("Invalid")] public void Grpc() { }
                [RebusMessage] public void Rebus() { }
                [Message] public void Message() { }
                [Event] public void Event() { }
                [MessagingParticipant] public void Participant() { }
                [MessagingNetwork] public void Network() { }
                [McpTool] public void Mcp() { }
            }
            """);
        var azureFunctions = _runGeneratorResult<AzureFunctionsEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/valid")]
            public sealed class ValidAzureFunctionsEndpoint : IQuery<string> { }
            public sealed class InvalidAzureFunctionsTarget
            {
                [HttpEndpoint("GET", "/invalid")]
                public void Method() { }
            }
            """);
        var mcp = _runGeneratorResult<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Valid tool.</summary>
            [McpTool]
            public sealed class ValidMcpTool : ICommand { }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class ValidMcpContext { }
            public sealed class InvalidMcpTarget
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public void Method() { }
            }
            """);
        var messaging = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant]
            public sealed partial class ValidParticipant { }
            [MessagingNetwork(Members = new[] { typeof(ValidParticipant) })]
            public sealed partial class ValidNetwork { }
            public sealed class InvalidMessagingTargets
            {
                [MessagingParticipant] public void Participant() { }
                [MessagingNetwork] public void Network() { }
            }
            """);

        minimalApi.Generated.Should().Contain("ValidHttpEndpoint");
        grpc.Generated.Should().Contain("ValidGrpcEndpoint");
        rebus.Generated.Should().Contain("ValidRebusEndpoint");
        apiSurface.Generated.Should().Contain("ValidApiSurfaceEndpoint");
        azureFunctions.Generated.Should().Contain("ValidAzureFunctionsEndpoint");
        mcp.Generated.Should().Contain("ValidMcpContext");
        messaging.Generated.Should().Contain("ValidNetwork");
        new[] { minimalApi, grpc, rebus, apiSurface, azureFunctions, mcp, messaging }
            .SelectMany(static result => result.Diagnostics)
            .Should().NotContain(static diagnostic => diagnostic.Id == "CS8785");
    }

    [TestMethod]
    public void McpGeneratorParsesOnlyTypeAttributeTargets()
    {
        var (driver, _) = _runTrackedGenerator<McpToolGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Mcp;
            using Ark.Tools.Solid;
            public sealed class ContractMarker { }
            /// <summary>Valid tool.</summary>
            [McpTool]
            public sealed class ValidMcpTool : ICommand { }
            [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
            public partial class ValidMcpContext { }
            public sealed class InvalidMcpTarget
            {
                [ArkGenerateMcpToolsForAssembly(typeof(ContractMarker))]
                public void Method() { }
            }
            """);
        var result = driver.GetRunResult().Results.Single();

        _getGeneratedSource(driver).Should().Contain("ValidMcpContext");
        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "CS8785");
        _getTrackedOutputs(driver, "McpMarkerParser").Should().ContainSingle();
    }

    [TestMethod]
    public void MappingGeneratorsParseOnlySyntacticCandidates()
    {
        const string unrelatedInvocations = """
                global::System.Console.WriteLine("unrelated");
                Unrelated<int>();
                MapArkEndpointsFromAssembly<Marker, Marker>();
                MapArkGrpcServicesFromAssembly<Marker, Marker>();
                RegisterArkRebusHandlersFromAssembly<Marker, Marker>();
            """;
        _assertMappingParserFilters<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            MapArkEndpointsFromAssembly<Marker>();
            {{UNRELATED}}
            [HttpEndpoint("GET", "/valid")]
            public sealed class ValidEndpoint : IQuery<string> { }
            public sealed class Marker { }
            """,
            unrelatedInvocations,
            "MinimalApiMappingParser");
        _assertMappingParserFilters<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            MapArkGrpcServicesFromAssembly<Marker>();
            {{UNRELATED}}
            [GrpcMethod("Valid")]
            public sealed class ValidEndpoint : IQuery<string> { }
            public sealed class Marker { }
            """,
            unrelatedInvocations,
            "GrpcMappingParser");
        _assertMappingParserFilters<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage]
            public sealed class ValidEndpoint : ICommand { }
            public sealed class Marker { }
            public static class Startup
            {
                public static void Configure()
                {
                    RegisterArkRebusHandlersFromAssembly<Marker>();
                    {{UNRELATED}}
                }
                private static void RegisterArkRebusHandlersFromAssembly<T>() { }
            }
            """,
            unrelatedInvocations,
            "RebusMappingParser");
    }

    [TestMethod]
    public void GrpcGeneratorCachesNamedStages()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [GrpcMethod("Cached")]
            public sealed class CachedGrpc : IQuery<string> { }
            """;
        _assertGeneratorCaches<ArkGrpcEndpointGenerator>(
            source,
            source.Replace("\"Cached\"", "\"Modified\"", StringComparison.Ordinal),
            "GrpcEndpointParser",
            "GrpcModel",
            "GrpcOutput");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorCachesAggregateSpecsAndEmitsOrderedLfSource()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/zeta")]
            public sealed class ZetaEndpoint : IQuery<string> { }
            [HttpEndpoint("GET", "/alpha")]
            public sealed class AlphaEndpoint : IQuery<string> { }
            """;
        const string reversed = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/alpha")]
            public sealed class AlphaEndpoint : IQuery<string> { }
            [HttpEndpoint("GET", "/zeta")]
            public sealed class ZetaEndpoint : IQuery<string> { }
            """;

        _assertAggregateGenerator(
            new Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator(),
            source,
            reversed,
            source.Replace("/zeta", "/updated", StringComparison.Ordinal),
            "ApiSurfaceSpecs",
            "ApiSurfaceOutput");
    }

    [TestMethod]
    public void AzureFunctionsGeneratorCachesAggregateSpecsAndEmitsOrderedLfSource()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/zeta")]
            public sealed class ZetaEndpoint : IQuery<string> { }
            [HttpEndpoint("GET", "/alpha")]
            public sealed class AlphaEndpoint : IQuery<string> { }
            """;
        const string reversed = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("GET", "/alpha")]
            public sealed class AlphaEndpoint : IQuery<string> { }
            [HttpEndpoint("GET", "/zeta")]
            public sealed class ZetaEndpoint : IQuery<string> { }
            """;

        _assertAggregateGenerator(
            new AzureFunctionsEndpointGenerator(),
            source,
            reversed,
            source.Replace("/zeta", "/updated", StringComparison.Ordinal),
            "AzureFunctionsSpecs",
            "AzureFunctionsOutput");
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorCachesAggregateSpecsAndEmitsOrderedLfSource()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(PublishingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus,
                ConnectionConfigurationKey = "BookMessaging")]
            [Event(Name = "zeta")]
            public sealed class ZetaEvent : ICommand<ZetaEvent> { }
            [Event(Name = "alpha")]
            public sealed class AlphaEvent : ICommand<AlphaEvent> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(ZetaEvent), typeof(AlphaEvent) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant) },
                Requires = MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """;
        const string reversed = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(PublishingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus,
                ConnectionConfigurationKey = "BookMessaging")]
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant) },
                Requires = MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            [MessagingParticipant(
                Publishes = new[] { typeof(ZetaEvent), typeof(AlphaEvent) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [Event(Name = "alpha")]
            public sealed class AlphaEvent : ICommand<AlphaEvent> { }
            [Event(Name = "zeta")]
            public sealed class ZetaEvent : ICommand<ZetaEvent> { }
            """;

        _assertAggregateGenerator(
            new MessagingFunctionsGenerator(),
            source,
            reversed,
            source.Replace("BookMessaging", "UpdatedMessaging", StringComparison.Ordinal),
            "MessagingFunctionsSpecs",
            "MessagingFunctionsOutput");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorCachesAggregateSpecsAndEmitsOrderedLfSource()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant(Identity = "zeta")]
            public sealed partial class ZetaParticipant { }
            [MessagingParticipant(Identity = "alpha")]
            public sealed partial class AlphaParticipant { }
            [MessagingNetwork(Members = new[] { typeof(ZetaParticipant), typeof(AlphaParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """;
        const string reversed = """
            using Ark.Tools.MediatorFramework;
            [MessagingNetwork(Members = new[] { typeof(ZetaParticipant), typeof(AlphaParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            [MessagingParticipant(Identity = "alpha")]
            public sealed partial class AlphaParticipant { }
            [MessagingParticipant(Identity = "zeta")]
            public sealed partial class ZetaParticipant { }
            """;

        _assertAggregateGenerator(
            new MessagingNetworkGenerator(),
            source,
            reversed,
            source.Replace("\"zeta\"", "\"zeta-updated\"", StringComparison.Ordinal),
            "MessagingNetworkSpecs",
            "MessagingNetworkOutput");
    }

    [TestMethod]
    public void MinimalApiGeneratorSecuresEndpointsAndSupportsAnonymousOptOut()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/secure")]
            public sealed class SecureEndpoint : IQuery<string>
            {
            }
            [HttpEndpoint("GET", "/secure-again")]
            public sealed class SecureEndpointAgain : IQuery<string>
            {
            }
            [HttpEndpoint("GET", "/public", AllowAnonymous = true)]
            public sealed class PublicEndpoint : IQuery<string>
            {
            }
            """);

        generated.Should().Contain("RouteGroupBuilder MapArkEndpointsFromAssembly<TAssemblyMarker>");
        generated.Should().Contain("Action<global::Microsoft.AspNetCore.Routing.RouteGroupBuilder>? configure = null");
        generated.Should().Contain("var group = global::Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGroup(endpoints, string.Empty);");
        generated.Should().Contain("ArkGeneratedEndpoint.Map(group, template0V1, \"GET\"");
        generated.Should().Contain("global::Microsoft.AspNetCore.Builder.AuthorizationEndpointConventionBuilderExtensions.RequireAuthorization(endpointBuilder);");
        generated.Should().NotContain("RequireAuthorization(endpointBuilder, \"admin\")");
        generated.Should().Contain("global::Microsoft.AspNetCore.Builder.AuthorizationEndpointConventionBuilderExtensions.AllowAnonymous(endpointBuilder);");
        generated.Should().Contain("configure?.Invoke(group);");
        generated.Should().Contain("return group;");
        generated.Should().Contain("Missing mediator handler registrations");
        generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.IQueryHandler<global::SecureEndpoint, string>)");
        generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.IQueryHandler<global::SecureEndpointAgain, string>)");
        generated.Should().Contain(
            "ServiceProviderServiceExtensions.GetRequiredService<global::Ark.Tools.Solid.IQueryProcessor>(httpContext.RequestServices)");
        generated.Should().NotContain("SimpleInjector");
        generated.Should().NotContain("GetRegistration(handlerType)");
    }

    [TestMethod]
    public void MinimalApiGeneratorAdvertisesStandardProblemResponsesWithoutDuplicates()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/secure", SuccessStatusCode = 400, NullResultStatusCode = 500)]
            public sealed class SecureEndpoint : IQuery<string>
            {
            }
            [HttpEndpoint("GET", "/public", AllowAnonymous = true)]
            public sealed class PublicEndpoint : IQuery<string>
            {
            }
            """);

        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 403, \"application/problem+json\")");
        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 500, \"application/problem+json\")");
        (generated.Split("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 400, \"application/problem+json\")").Length - 1).Should().Be(1);
        (generated.Split("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 500, \"application/problem+json\")").Length - 1).Should().Be(1);
        generated.Should().NotContain("ProblemDetails>(endpointBuilder, 400, \"application/problem+json\"); global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 400");
        generated.Should().NotContain("ProblemDetails>(endpointBuilder, 500, \"application/problem+json\"); global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<global::Microsoft.AspNetCore.Mvc.ProblemDetails>(endpointBuilder, 500");
    }

    [TestMethod]
    public void MinimalApiGeneratorEmitsCommandStatusSemantics()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/commands/delete")]
            public sealed record DeleteCommand : ICommand<DeleteCommand>
            {
                public string Id { get; init; } = string.Empty;
            }
            """);

        generated.Should().Contain("ICommandProcessor");
        generated.Should().Contain("TypedResults.NoContent()");
        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces(endpointBuilder, 204);");
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsETagPreconditions()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("PUT", "/items/{id}")]
            public sealed record UpdateItem : IRequest<string>
            {
                public string Id { get; init; } = string.Empty;
                [ETag] public string? ETag { get; init; }
            }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("ArkETag.ReadPrecondition(httpContext)");
        result.Generated.Should().Contain("request = request with { ETag = etag }");
        result.Generated.Should().Contain("ArkETagParameterMetadata");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsInvalidETagDeclarations()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("PUT", "/items")]
            public sealed record InvalidETag : IRequest<string>
            {
                [ETag] public int Value { get; init; }
                [ETag] public string? Other { get; init; }
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF017");
        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF018");
    }

    [TestMethod]
    public void ArkETagReadsAndValidatesPreconditions()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.IfMatch = "\"abc\", \"ignored\"";
        ArkETag.ReadPrecondition(context).Should().Be("abc");
        ArkETag.IsValidToken("abc").Should().BeTrue();
        ArkETag.IsValidToken("a\"b").Should().BeFalse();
        ArkETag.IsValidToken("a\\b").Should().BeFalse();
        ArkETag.IsValidToken("a\nb").Should().BeFalse();

        context.Request.Headers.Clear();
        context.Request.Headers.IfNoneMatch = "*";
        ArkETag.ReadPrecondition(context).Should().Be("*");

        context.Request.Headers.Clear();
        ArkETag.ReadPrecondition(context).Should().BeNull();
    }

    [TestMethod]
    public void MinimalApiGeneratorExecutesDualCommandsInline()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/orders", AllowAnonymous = true)]
            [RebusMessage(OwnerQueue = "orders")]
            public sealed record CreateOrder : ICommand<CreateOrder>
            {
            }
            """);

        generated.Should().Contain(
            "ServiceProviderServiceExtensions.GetRequiredService<global::Ark.Tools.Solid.ICommandProcessor>(httpContext.RequestServices)");
        generated.Should().Contain("TypedResults.NoContent()");
        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces(endpointBuilder, 204);");
        generated.Should().NotContain("Rebus.Bus.IBus");
        generated.Should().NotContain("202");
    }

    [TestMethod]
    public void MinimalApiGeneratorEmitsNullAndCustomSuccessStatusSemantics()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/queries", AllowAnonymous = true)]
            public sealed class Query : IQuery<string>
            {
            }
            [HttpEndpoint("POST", "/requests", SuccessStatusCode = 201, NullResultStatusCode = 200, AllowAnonymous = true)]
            public sealed record Request : IRequest<string>;
            {
            }
            """);

        generated.Should().Contain("TypedResults.NotFound()");
        generated.Should().Contain("ArkGeneratedEndpoint.Json(result, 201)");
        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<string>(endpointBuilder, 201); global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces(endpointBuilder, 200);");
        generated.Should().Contain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces<string>(endpointBuilder, 200); global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Produces(endpointBuilder, 404);");
    }

    [TestMethod]
    public void GrpcGeneratorEmitsCommandReturningEmpty()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcMethod("Delete")]
            [ProtoContract]
            public sealed class DeleteCommand : ICommand<DeleteCommand>
            {
            }
            [GrpcMethod("DeleteAgain")]
            [ProtoContract]
            public sealed class DeleteAgainCommand : ICommand<DeleteAgainCommand>
            {
            }
            """);

        generated.Should().Contain("Google.Protobuf.WellKnownTypes.Empty");
        generated.Should().Contain("google.protobuf.Empty");
        generated.Should().Contain("import \\\"google/protobuf/empty.proto\\\";");
        generated.Should().Contain("MapArkGrpcServices<TContext>");
        generated.Should().Contain("await processor.ExecuteAsync<global::DeleteCommand>");
        generated.Should().Contain("Missing mediator handler registrations");
        generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.ICommandHandler<global::DeleteCommand>)");
        generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.ICommandHandler<global::DeleteAgainCommand>)");
        generated.Should().Contain("private readonly global::System.IServiceProvider _services;");
        generated.Should().Contain(
            "ServiceProviderServiceExtensions.GetRequiredService<global::Ark.Tools.Solid.ICommandProcessor>(_services)");
        generated.Should().NotContain("SimpleInjector");
    }

    [TestMethod]
    public void RebusGeneratorEmitsOwnerQueueRouting()
    {
        var generated = _runGenerator<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage(OwnerQueue = "orders")]
            public sealed class CreateOrder : IRequest<string>
            {
            }
            """);

        generated.Should().Contain("ConfigureArkRebusRouting");
        generated.Should().Contain("RegisterArkRebusHandlersFromAssembly<TAssemblyMarker>");
        generated.Should().Contain("RegisterArkRebusHandlers<TContext>");
        generated.Should().Contain("global::System.Action<global::System.Type, global::System.Type> register");
        generated.Should().Contain("Map<global::CreateOrder>(\"orders\")");
        generated.Should().NotContain("SimpleInjector");
        generated.Should().NotContain("GetRegistration(handlerType)");
        generated.Should().NotContain("Missing mediator handler registrations");
    }

    [TestMethod]
    public void RebusGeneratorEmitsCommandHandlerWrapper()
    {
        var generated = _runGenerator<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage(OwnerQueue = "orders")]
            public sealed class RebuildOrder : ICommand
            {
            }
            """);

        generated.Should().Contain("ICommandProcessor");
        generated.Should().Contain("RebuildOrderRebusHandler");
        generated.Should().Contain("MessageContextExtensions.GetCancellationToken(global::Rebus.Pipeline.MessageContext.Current)");
    }

    [TestMethod]
    public void RebusGeneratorOutputIsIndependentOfEndpointDeclarationOrder()
    {
        const string first =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage(OwnerQueue = "alpha")]
            public sealed class AlphaCommand : ICommand { }
            [RebusMessage(OwnerQueue = "zeta")]
            public sealed class ZetaCommand : ICommand { }
            """;
        const string reversed =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage(OwnerQueue = "zeta")]
            public sealed class ZetaCommand : ICommand { }
            [RebusMessage(OwnerQueue = "alpha")]
            public sealed class AlphaCommand : ICommand { }
            """;

        var initial = _getGeneratedArtifacts(new ArkRebusEndpointGenerator(), first);
        var reordered = _getGeneratedArtifacts(new ArkRebusEndpointGenerator(), reversed);

        reordered.Should().Be(initial);
    }

    [TestMethod]
    public void RebusGeneratorUsesDistinctHintNamesForCollidingHostIdentities()
    {
        var (driver, _) = _runTrackedGenerator<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;
            namespace One_Two
            {
                [MessagingParticipant(
                    Serializers = new[] { SerializationProtocol.Json },
                    DefaultSerializer = SerializationProtocol.Json)]
                public sealed class FirstParticipant;
                [MessagingNetwork(Members = new[] { typeof(FirstParticipant) })]
                public sealed class FirstNetwork;
                [ArkRebusHost(typeof(FirstParticipant))]
                public sealed partial class Host;
            }
            namespace One
            {
                [MessagingParticipant(
                    Serializers = new[] { SerializationProtocol.Json },
                    DefaultSerializer = SerializationProtocol.Json)]
                public sealed class SecondParticipant;
                [MessagingNetwork(Members = new[] { typeof(SecondParticipant) })]
                public sealed class SecondNetwork;
                [ArkRebusHost(typeof(SecondParticipant))]
                public sealed partial class Two_Host;
            }
            """);
        var result = driver.GetRunResult().Results.Single();
        var generated = result.GeneratedSources;

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "CS8785");
        generated.Should().HaveCount(3);
        generated.Select(static source => source.HintName).Should().OnlyHaveUniqueItems();
    }

    [TestMethod]
    public void RebusGeneratorEmitsParticipantHostAssistance()
    {
        var generated = _runGenerator<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;
            using Ark.Tools.Solid;

            [Message]
            public sealed class ProcessOrder : ICommand;

            [MessagingParticipant(
                Identity = "orders",
                Processes = new[] { typeof(ProcessOrder) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json,
                Retry = typeof(OrderRetryPolicy))]
            public sealed class ConsumerParticipant;

            [MessagingParticipant(
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class PublisherParticipant;

            public sealed class OrderRetryPolicy : IMessagingRetryPolicy
            {
                public int MaximumDeliveryCount => 3;
                public bool SecondLevelRetriesEnabled => true;
                public System.TimeSpan MaximumHandlerDuration => System.TimeSpan.FromMinutes(1);
                public System.TimeSpan RetryDelay => System.TimeSpan.Zero;
            }

            [MessagingNetwork(Members = new[] { typeof(ConsumerParticipant), typeof(PublisherParticipant) })]
            public sealed class OrdersNetwork;

            [ArkRebusHost(typeof(ConsumerParticipant))]
            public sealed partial class OrdersRebusHost;

            [ArkRebusHost(typeof(PublisherParticipant))]
            internal sealed partial class PublisherRebusHost;
            """);

        generated.Should().Contain("Map<global::ProcessOrder>(\"orders\")");
        generated.Should().Contain("public sealed partial class OrdersRebusHost");
        generated.Should().Contain("internal sealed partial class PublisherRebusHost");
        generated.Should().Contain(": global::Ark.Tools.MediatorFramework.Rebus.IArkRebusHost");
        generated.Should().Contain("public static void Register(");
        generated.Should().Contain("global::System.Action<global::System.Type, global::System.Type> register");
        generated.Should().Contain("RebusMessagingFailedHandler<global::ProcessOrder>");
        generated.Should().Contain("public static void ConfigureOptions(");
        generated.Should().Contain("public static async global::System.Threading.Tasks.Task SubscribeAsync(");
        generated.Should().Contain("public static global::Ark.Tools.MediatorFramework.Rebus.ArkRebusParticipantRequirements GetRequirements()");
        generated.Should().Contain("private sealed class ProcessOrderRebusHandler");
        generated.Should().NotContain("SimpleInjector");
    }

    [TestMethod]
    public void RebusGeneratorCompilesSubscriberHost()
    {
        var (driver, compilation) = _runGeneratorDriver<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;

            [Message]
            public sealed class OrderShipped;

            [MessagingParticipant(
                Identity = "orders",
                Publishes = new[] { typeof(OrderShipped) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class PublisherParticipant;

            [MessagingParticipant(
                Identity = "shipping-notifications",
                Subscribes = new[] { typeof(OrderShipped) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class SubscriberParticipant;

            [MessagingNetwork(Members = new[] { typeof(PublisherParticipant), typeof(SubscriberParticipant) })]
            public sealed class OrdersNetwork;

            [ArkRebusHost(typeof(SubscriberParticipant))]
            public sealed partial class SubscriberRebusHost;
            """,
            [],
            MetadataReference.CreateFromFile(typeof(global::Rebus.Bus.IBus).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Ark.Tools.Rebus.Retry.ArkRetryStrategyConfigurationExtensions).Assembly.Location));

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);

        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        string.Join(Environment.NewLine, driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString()))
            .Should().Contain("await bus.Subscribe<global::OrderShipped>().ConfigureAwait(false);");
    }

    [TestMethod]
    public void RebusGeneratorRejectsHostBindingWithoutNetwork()
    {
        var result = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;

            [MessagingParticipant(
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class OrphanParticipant;

            [ArkRebusHost(typeof(OrphanParticipant))]
            public sealed partial class OrphanRebusHost;
            """);

        var diagnostic = result.Diagnostics.Single(static item => item.Id == "ARKMF057");
        diagnostic.GetMessage().Should().Be(
            "The bound messaging participant is not listed in a messaging network. Configure a supported Rebus participant host binding");
        diagnostic.Descriptor.Title.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be("Use a valid Rebus participant host binding");
        diagnostic.Descriptor.HelpLinkUri.Should()
            .Be("https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF057.md");
    }

    [TestMethod]
    public void RebusGeneratorRejectsNonSealedHost()
    {
        var result = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.Rebus;

            [MessagingParticipant(
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class Participant;

            [MessagingNetwork(Members = new[] { typeof(Participant) })]
            public sealed class Network;

            [ArkRebusHost(typeof(Participant))]
            public partial class RebusHost;
            """);

        var diagnostic = result.Diagnostics.Single(static item => item.Id == "ARKMF057");
        diagnostic.GetMessage().Should().Contain("Configure a supported Rebus participant host binding");
        diagnostic.Descriptor.HelpLinkUri.Should()
            .Be("https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF057.md");
    }

    [TestMethod]
    public void RebusMessageAllowsOnlyOneDeclaration()
    {
        var usage = (AttributeUsageAttribute)typeof(RebusMessageAttribute)
            .GetCustomAttributes(typeof(AttributeUsageAttribute), inherit: false)
            .Single();

        usage.AllowMultiple.Should().BeFalse();
    }

    [TestMethod]
    public void RebusHostTargetsOneClass()
    {
        var usage = (AttributeUsageAttribute)typeof(ArkRebusHostAttribute)
            .GetCustomAttributes(typeof(AttributeUsageAttribute), inherit: false)
            .Single();

        usage.ValidOn.Should().Be(AttributeTargets.Class);
        usage.AllowMultiple.Should().BeFalse();
        usage.Inherited.Should().BeFalse();
    }

    [TestMethod]
    public void VersioningDefaultsToTheInitialUnretiredVersion()
    {
        var versioning = new VersioningAttribute();

        versioning.Introduced.Should().Be(1);
        versioning.Retired.Should().Be(0);
        var usage = (AttributeUsageAttribute)typeof(VersioningAttribute)
            .GetCustomAttributes(typeof(AttributeUsageAttribute), inherit: false)
            .Single();
        usage.ValidOn.Should().Be(AttributeTargets.Class);
        usage.AllowMultiple.Should().BeFalse();
        usage.Inherited.Should().BeFalse();
    }

    [TestMethod]
    public void RebusGeneratorReportsInvalidOwnerQueue()
    {
        var result = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [RebusMessage(OwnerQueue = " ")]
            public sealed class CreateOrder : IRequest<string>
            {
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF004");
    }

    [TestMethod]
    public void GrpcGeneratorEmitsVersionedServiceMethodSets()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Greetings")]
            [Versioning(Introduced = 1, Retired = 2)]
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : IQuery<Greeting>
            {
            }
            [GrpcService("Greetings")]
            [Versioning(Introduced = 2)]
            [GrpcMethod("CreateGreeting")]
            [ProtoContract]
            public sealed class CreateGreeting : IRequest<Greeting>
            {
            }
            [ProtoContract]
            public sealed class Greeting { }
            """);

        generated.Should().Contain("interface IGreetingsV1GrpcService");
        generated.Should().Contain("interface IGreetingsV2GrpcService");
        generated.Should().Contain("GetGreetingAsync");
        generated.Should().Contain("CreateGreetingAsync");
        var versionTwo = generated[generated.IndexOf("interface IGreetingsV2GrpcService", StringComparison.Ordinal)..];
        versionTwo.Should().Contain("CreateGreetingAsync");
        versionTwo.Should().NotContain("GetGreetingAsync");
    }

    [TestMethod]
    public void GrpcGeneratorUsesApiGroupWhenGrpcServiceIsAbsent()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [ApiGroup("Greetings")]
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : IQuery<Greeting>
            {
            }
            [ProtoContract]
            public sealed class Greeting { }
            """);

        generated.Should().Contain("IGreetingsV1GrpcService");
    }

    [TestMethod]
    public void MinimalApiGeneratorCombinesRouteQueryAndBody()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/api/v{version}/greetings/{id}")]
            public sealed record UpdateGreeting : IRequest<string>
            {
                [HttpRoute("id")]
                public System.Guid Id { get; init; }
                [HttpQuery]
                public string Audit { get; init; } = string.Empty;
                public string Message { get; init; } = string.Empty;
            }
            """);

        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"id\")]");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Audit\")]");
        generated.Should().Contain("var request = body with { Id = Id, Audit = Audit };");
    }

    [TestMethod]
    public void GeneratorsBindQueryPropertiesOfBodyVerbCommands()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [assembly: Ark.Tools.MediatorFramework.HttpHost(typeof(ContractMarker), "/api/v{version}")]
            public sealed class ContractMarker { }
            [HttpEndpoint("PUT", "/books/{id}/archive")]
            public sealed record ArchiveBook : ICommand<ArchiveBook>
            {
                public System.Guid Id { get; init; }
                [HttpQuery] public bool Notify { get; init; }
                public string Reason { get; init; } = string.Empty;
            }
            """;

        var minimalApi = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);
        var functions = _runGeneratorResult<AzureFunctionsEndpointGenerator>(source);

        minimalApi.Diagnostics.Should().BeEmpty();
        minimalApi.Generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Notify\")] bool Notify,");
        minimalApi.Generated.Should().Contain("var request = body with { Id = Id, Notify = Notify };");
        functions.Diagnostics.Should().BeEmpty();
        functions.Generated.Should().Contain("request.Query.TryGetValue(\"Notify\", out var _qs_Notify)");
        functions.Generated.Should().Contain("body = body with { Notify = _value_Notify! };");
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsStringCollectionTypes()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using System.Collections.Generic;
            [HttpEndpoint("GET", "/audits")]
            public sealed class GetAudits : IQuery<string>
            {
                [HttpQuery]
                public List<string> Sort { get; init; } = [];
            }
            """);

        generated.Should().Contain("string[] Sort");
        generated.Should().Contain("new global::GetAudits { Sort = new global::System.Collections.Generic.List<string>(Sort) }");
    }

    [TestMethod]
    public void MinimalApiGeneratorWrapsTypeConverterRouteAndQueryValues()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public readonly struct ExternalTimestamp
            {
            }
            [HttpEndpoint("GET", "/audits/{AtTimestamp}")]
            public sealed class GetAudits : IQuery<string>
            {
                public ExternalTimestamp AtTimestamp { get; init; }
                [HttpQuery]
                public ExternalTimestamp? FromTimestamp { get; init; }
            }
            """);

        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"AtTimestamp\")] global::Ark.Tools.MediatorFramework.MinimalApi.ArkTypeConverterValue<global::ExternalTimestamp> AtTimestamp");
        generated.Should().Contain("ArkTypeConverterValue<global::ExternalTimestamp?>? FromTimestamp");
        generated.Should().Contain("AtTimestamp = AtTimestamp.Value");
        generated.Should().Contain("FromTimestamp = FromTimestamp is { } FromTimestampValue ? FromTimestampValue.Value : default");
    }

    [TestMethod]
    public void MinimalApiGeneratorDoesNotWrapBasicTypes()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/values/{Count}/{Ratio}")]
            public sealed class GetValues : IQuery<string>
            {
                public int Count { get; init; }
                public double Ratio { get; init; }
                [HttpQuery]
                public bool Enabled { get; init; }
                [HttpQuery]
                public decimal Amount { get; init; }
                [HttpQuery]
                public System.Guid Id { get; init; }
            }
            """);

        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"Count\")] int Count");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"Ratio\")] double Ratio");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Enabled\")] bool Enabled");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Amount\")] decimal Amount");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Id\")] global::System.Guid Id");
        generated.Should().NotContain("ArkTypeConverterValue<");
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsEnumsAsStringsWithoutWrappers()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public enum Status
            {
                Pending,
                Complete,
            }
            [HttpEndpoint("GET", "/items/{RouteStatus}")]
            public sealed class GetItems : IQuery<string>
            {
                public Status RouteStatus { get; init; }
                [HttpQuery]
                public Status? QueryStatus { get; init; }
            }
            """);

        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"RouteStatus\")] global::Status RouteStatus");
        generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"QueryStatus\")] global::Status? QueryStatus");
        generated.Should().NotContain("ArkTypeConverterValue<global::Status");
    }

    [TestMethod]
    public void MinimalApiGeneratorWarnsOnSuspiciousProperties()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/messages")]
            public sealed record Message : IQuery<string>
            {
                public string TenantId { get; init; } = string.Empty;
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF003");
    }

    [TestMethod]
    public void MinimalApiGeneratorNeverReadsABodyForMessagePackGet()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using System;
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public readonly struct Day
            {
                public int Value { get; }
            }
            [HttpEndpoint("GET", "/books/{id}", AcceptsMessagePack = true)]
            public sealed record GetBook : IQuery<string>
            {
                [HttpRoute] public Guid Id { get; init; }
                [HttpQuery] public string[] Tags { get; init; } = [];
                [HttpQuery] public Day? Since { get; init; }
            }
            [HttpEndpoint("GET", "/books", AcceptsMessagePack = true)]
            public sealed record StreamBooks : IQuery<IAsyncEnumerable<string>>
            {
                public int Count { get; init; }
                public int[] Ids { get; init; } = [];
            }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().NotContain("ReadRequestAsync");
        result.Generated.Should().NotContain("global::Microsoft.AspNetCore.Http.OpenApiRouteHandlerBuilderExtensions.Accepts<");
        result.Generated.Should().NotContain("ValidateMessagePackContracts");
        result.Generated.Should().Contain("var request = new global::GetBook {");
        result.Generated.Should().Contain("var request = new global::StreamBooks { Count = Count, Ids = Ids };");
        result.Generated.Should().Contain("ArkMessagePackEx.WriteResponse(httpContext, result, cancellationToken, 200, 404)");
        result.Generated.Should().Contain("WriteStreamingResponseAsync<string>");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsGetPropertiesThatNeedABody()
    {
        const string source =
            """
            using System;
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            public sealed class ShelfFilter : IParsable<ShelfFilter>
            {
                public string Name { get; set; } = string.Empty;
                static ShelfFilter IParsable<ShelfFilter>.Parse(string s, IFormatProvider? provider) => new() { Name = s };
                static bool IParsable<ShelfFilter>.TryParse(string? s, IFormatProvider? provider, out ShelfFilter result) { result = new() { Name = s ?? string.Empty }; return s is not null; }
            }
            [HttpEndpoint("GET", "/shelves")]
            public sealed record ListShelves : IQuery<string>
            {
                [HttpQuery] public ShelfFilter? Shelf { get; init; }
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                public Filter? Filter { get; init; }
                public IReadOnlyList<Filter> Filters { get; init; } = [];
            }
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBook : IRequest<string>
            {
                [HttpRoute] public int Id { get; init; }
                [HttpBody] public string Reason { get; init; } = string.Empty;
                public IArkAttachment? Proof { get; init; }
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Filter", "Filters", "Reason", "Proof");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().NotContain("global::ListBooks");
        result.Generated.Should().NotContain("global::DeleteBook");
        // A type with settable properties that implements IParsable<T>, even explicitly, binds from a string, and a
        // nullable reference stays optional.
        result.Generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Shelf\")] global::ShelfFilter? Shelf,");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsHeadAsUnsupportedVerbOnly()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            [HttpEndpoint("HEAD", "/books")]
            public sealed record BookExists : IQuery<string>
            {
                public Filter? Filter { get; init; }
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF010");
        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMF059");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsGetPropertiesThatWouldBeSilentlyDropped()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/books/{id}/reviews")]
            public sealed record ListReviews : IQuery<string>
            {
                public int Id { get; init; }
                [HttpQuery] public int Skip { get; init; }
                public int Limit { get; init; }
                [ETag] public string? Version { get; init; }
                public string Display => "reviews";
            }
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBook : IRequest<string>
            {
                public int Id { get; init; }
                public string Reason { get; init; } = string.Empty;
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                public int Skip { get; init; }
                public int Limit { get; init; }
            }
            [HttpEndpoint("DELETE", "/books/{id}/cache")]
            public sealed record ClearBookCache : ICommand<ClearBookCache>
            {
                public int Id { get; init; }
                public bool Force { get; init; }
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Limit", "Reason");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("global::ListBooks");
        result.Generated.Should().Contain("global::ClearBookCache");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsAsParametersPropertiesThatAspNetInfersAsBody()
    {
        // Mirrors ASP.NET Minimal API: an [AsParameters] property it cannot bind from a string is inferred as a
        // body, and a GET or DELETE endpoint then throws at startup.
        const string source =
            """
            using System;
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using NodaTime;
            public readonly struct BookCode
            {
                public static bool TryParse(string? value, out BookCode result) { result = default; return true; }
            }
            public readonly struct Shelf : IParsable<Shelf>
            {
                static Shelf IParsable<Shelf>.Parse(string s, IFormatProvider? provider) => default;
                static bool IParsable<Shelf>.TryParse(string? s, IFormatProvider? provider, out Shelf result) { result = default; return true; }
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                public List<string> Tags { get; init; } = [];
                public IEnumerable<string> Authors { get; init; } = [];
                public Dictionary<string, string> Filters { get; init; } = [];
                public LocalDate Since { get; init; }
                public string[] Isbns { get; init; } = [];
                public BookCode Code { get; init; }
                public Shelf? Shelf { get; init; }
                public Guid? Publisher { get; init; }
                public DayOfWeek[] Days { get; init; } = [];
            }
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBooks : ICommand<DeleteBooks>
            {
                public int Id { get; init; }
                public IReadOnlyList<int> Ids { get; init; } = [];
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            source, [], MetadataReference.CreateFromFile(typeof(NodaTime.LocalDate).Assembly.Location));

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Tags", "Authors", "Filters", "Since", "Ids");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsRouteAndQueryTypesThatCannotBeConvertedFromAString()
    {
        // Mirrors ASP.NET Minimal API: an explicit route or query parameter whose type is an array of a type without
        // TryParse fails at startup, and a collection or a complex object read through ArkTypeConverterValue fails
        // every request that carries it.
        const string source =
            """
            using System;
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using Microsoft.Extensions.Primitives;
            using NodaTime;
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            public readonly struct Day
            {
                public int Value { get; }
            }
            public readonly struct Shelf : IParsable<Shelf>
            {
                static Shelf IParsable<Shelf>.Parse(string s, IFormatProvider? provider) => default;
                static bool IParsable<Shelf>.TryParse(string? s, IFormatProvider? provider, out Shelf result) { result = default; return true; }
            }
            [HttpEndpoint("GET", "/books/{codes}")]
            public sealed record ListBooks : IQuery<string>
            {
                [HttpRoute] public Day[] Codes { get; init; } = [];
                [HttpQuery] public List<int> Ids { get; init; } = [];
                [HttpQuery] public Dictionary<string, string> Labels { get; init; } = [];
                [HttpQuery] public Day[] Days { get; init; } = [];
                [HttpQuery] public Filter? Filter { get; init; }
                [HttpQuery] public int[] Years { get; init; } = [];
                [HttpQuery] public string[] Isbns { get; init; } = [];
                [HttpQuery] public IEnumerable<string> Sort { get; init; } = [];
                [HttpQuery] public List<string> Tags { get; init; } = [];
                [HttpQuery] public StringValues Authors { get; init; }
                [HttpQuery] public Day? Since { get; init; }
                [HttpQuery] public Instant? From { get; init; }
                [HttpQuery] public Shelf? Shelf { get; init; }
                [HttpQuery] public DayOfWeek[] WeekDays { get; init; } = [];
                [HttpQuery] public Queue<string> Pending { get; init; } = new();
                [HttpQuery] public IReadOnlySet<string> Keys { get; init; } = new HashSet<string>();
                [HttpQuery] public System.Collections.Stack? Stack { get; init; }
                [HttpQuery] public int[,] Grid { get; init; } = new int[0, 0];
            }
            [HttpEndpoint("POST", "/books/{id}")]
            public sealed record UpdateBooks : IRequest<string>
            {
                [HttpRoute] public Guid Id { get; init; }
                [HttpQuery] public HashSet<Guid> Related { get; init; } = [];
                [HttpQuery] public Guid[] Copies { get; init; } = [];
                public List<int> Pages { get; init; } = [];
            }
            [HttpEndpoint("GET", "/shelves/{shelfIds}/{labels}")]
            public sealed record ListShelves : IQuery<string>
            {
                [HttpRoute] public int[] ShelfIds { get; init; } = [];
                [HttpRoute] public string[] Labels { get; init; } = [];
                [HttpQuery] public FilterSet? Filters { get; init; }
            }
            public sealed class FilterSetConverter : System.ComponentModel.TypeConverter { }
            [System.ComponentModel.TypeConverter(typeof(FilterSetConverter))]
            public sealed class FilterSet : List<Filter> { }
            [HttpEndpoint("PUT", "/books/{id}/shelves")]
            public sealed record ShelveBook : ICommand<ShelveBook>
            {
                [HttpRoute] public Guid Id { get; init; }
                [HttpQuery] public Filter? Target { get; init; }
                [HttpQuery] public Day? On { get; init; }
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            source,
            [],
            MetadataReference.CreateFromFile(typeof(NodaTime.LocalDate).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.Primitives.StringValues).Assembly.Location));

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Codes", "Ids", "Labels", "Days", "Filter", "Pending", "Keys", "Stack", "Grid", "ShelfIds", "Labels", "Related", "Target");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostics.Single(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture).Contains("'Ids'", StringComparison.Ordinal))
            .GetMessage(CultureInfo.InvariantCulture)
            .Should().Be("HTTP endpoint 'ListBooks' binds property 'Ids' from the route or query string, but its type 'System.Collections.Generic.List<int>' cannot be converted from a string");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsRouteAndQueryPropertiesThatCannotBeSet()
    {
        // A route or query property without a public setter, init accessor or constructor parameter cannot receive
        // its value: the generated object initializer would fail to compile with CS0200.
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/books/{id}")]
            public sealed record GetBook(int Id) : IQuery<string>
            {
                [HttpQuery] public int Page { get; }
                [HttpQuery] public int Size { get; init; }
            }
            [HttpEndpoint("GET", "/shelves")]
            public sealed record ListShelves : IQuery<string>
            {
                [HttpQuery] public int Page => 1;
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Page", "Page");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture)
            .Should().Be("HTTP endpoint 'GetBook' binds property 'Page' from the route or query string, but the property has no public setter or init accessor and is not a constructor parameter");
        result.Generated.Should().NotContain("global::GetBook");
        result.Generated.Should().NotContain("global::ListShelves");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsUnconvertibleQueryPropertiesOfAsParametersCommands()
    {
        // A GET or DELETE command binds with [AsParameters], where ASP.NET infers a body for a [HttpQuery] property
        // it cannot bind from a string and the endpoint fails at startup.
        const string source =
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBooks : ICommand<DeleteBooks>
            {
                public int Id { get; init; }
                [HttpQuery] public List<int> Copies { get; init; } = [];
                [HttpQuery] public int[] Shelves { get; init; } = [];
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source);

        result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059")
            .Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("Copies");
    }

    [TestMethod]
    public void MinimalApiGeneratorBindsExplicitParsableQueryValuesWithoutAWrapper()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using System;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public readonly struct Shelf : IParsable<Shelf>
            {
                static Shelf IParsable<Shelf>.Parse(string s, IFormatProvider? provider) => default;
                static bool IParsable<Shelf>.TryParse(string? s, IFormatProvider? provider, out Shelf result) { result = default; return true; }
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                [HttpQuery] public Shelf? Shelf { get; init; }
            }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Shelf\")] global::Shelf? Shelf");
        result.Generated.Should().NotContain("ArkTypeConverterValue<global::Shelf");
    }

    [TestMethod]
    public void MinimalApiGeneratorRejectsAsParametersRoutePropertiesThatAspNetInfersAsBody()
    {
        // A GET or DELETE command binds with [AsParameters]: ASP.NET infers a body for a route property it cannot
        // bind from a string, and the endpoint fails at startup.
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using NodaTime;
            [HttpEndpoint("DELETE", "/days/{day}")]
            public sealed record ClearDay : ICommand<ClearDay>
            {
                public LocalDate Day { get; init; }
            }
            [HttpEndpoint("DELETE", "/books/{id}")]
            public sealed record DeleteBook : ICommand<DeleteBook>
            {
                public int Id { get; init; }
            }
            """;
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            source, [], MetadataReference.CreateFromFile(typeof(NodaTime.LocalDate).Assembly.Location));

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF059").Subject;
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).Should().Be("Day");
        result.Generated.Should().Contain("global::DeleteBook");
        result.Generated.Should().NotContain("global::ClearDay");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsReferencedGetContractAtTheHostCall()
    {
        var contracts = _createMetadataReference(
            "Contracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class Marker;
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                public Filter? Filter { get; init; }
            }
            """);
        const string source =
            """
            public static class Host
            {
                public static void Map() => MapArkEndpointsFromAssembly<Marker>();
            }
            """;

        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source, [], contracts);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF059").Subject;
        diagnostic.Location.IsInSource.Should().BeTrue();
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be("MapArkEndpointsFromAssembly<Marker>()");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsReferencedGetContractAtEveryHostCall()
    {
        var contracts = _createMetadataReference(
            "Contracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public sealed class Marker;
            public sealed class Filter
            {
                public string Name { get; set; } = string.Empty;
            }
            [HttpEndpoint("GET", "/books")]
            public sealed record ListBooks : IQuery<string>
            {
                public Filter? Filter { get; init; }
            }
            """);
        const string source =
            """
            public static class Host
            {
                public static void MapPublic() => MapArkEndpointsFromAssembly<Marker>();
                public static void MapInternal() => MapArkEndpointsFromAssembly<Marker>();
            }
            """;

        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(source, [], contracts);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMF059").ToArray();
        diagnostics.Should().HaveCount(2);
        diagnostics.Select(static diagnostic => diagnostic.Location.SourceSpan.Start)
            .Should().BeEquivalentTo([
                source.IndexOf("MapArkEndpointsFromAssembly", StringComparison.Ordinal),
                source.LastIndexOf("MapArkEndpointsFromAssembly", StringComparison.Ordinal)]);
    }

    [TestMethod]
    public void MinimalApiGeneratorEmitsNegotiationOnlyForOptedInEndpoints()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/messages", AcceptsMessagePack = true)]
            public sealed record Message : IRequest<string>
            {
                public string Value { get; init; } = string.Empty;
            }
            """);

        generated.Should().Contain("ReadRequestAsync<global::Message>");
        generated.Should().Contain("application/x-msgpack");
        generated.Should().Contain("ValidateMessagePackFormatter<global::Message>");
        generated.Should().NotContain("MapArkMessagePackPost");
    }

    [TestMethod]
    public void MinimalApiGeneratorEmitsMultipartBinding()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/api/v{version}/uploads/{id}", MaxRequestBodySizeBytes = 1024, AllowedContentTypes = new[] { "text/plain" })]
            public sealed record Upload : IRequest<string>
            {
                public System.Guid Id { get; init; }
                [HttpQuery]
                public string Label { get; init; } = string.Empty;
                public IArkAttachment Attachment { get; init; } = null!;
            }
            """);

        generated.Should().Contain("Accepts<global::Microsoft.AspNetCore.Http.IFormFile>(endpointBuilder, \"multipart/form-data\")");
        generated.Should().Contain("form.Files.Count != 1");
        generated.Should().Contain("Attachment = new global::Ark.Tools.MediatorFramework.ArkAttachment");
        generated.Should().Contain("DisableAntiforgery(endpointBuilder);");
        generated.Should().Contain("RequestSizeLimitAttribute(1024L)");
        generated.Should().Contain("Contains(new[] { \"text/plain\" }, file.ContentType");
    }

    [TestMethod]
    public void MinimalApiGeneratorEmitsCollectionMultipartSchemaMetadata()
    {
        var generated = _runGenerator<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/uploads", MaxFileCount = 3)]
            public sealed record Upload : IRequest<string>
            {
                public System.Collections.Generic.IReadOnlyList<IArkAttachment> Attachments { get; init; } = [];
            }
            """);

        generated.Should().Contain("Accepts<global::Microsoft.AspNetCore.Http.IFormFileCollection>(endpointBuilder, \"multipart/form-data\")");
        generated.Should().Contain("form.Files.Count > 3");
        generated.Should().Contain("The number of uploaded files exceeds the configured limit of 3.");
        generated.Should().Contain("Enumerable.Select(form.Files");
    }

    [TestMethod]
    public void AttachmentSanitizesClientFileNames()
    {
        var attachment = new ArkAttachment("..\\uploads/../evil\u0000.txt", "text/plain", static () => Stream.Null);

        attachment.Name.Should().Be("evil.txt");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsMultipleAttachments()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/uploads")]
            public sealed record Upload : IRequest<string>
            {
                public IArkAttachment First { get; init; } = null!;
                public IArkAttachment Second { get; init; } = null!;
            }
            """);

        result.Generated.Should().NotContain("MapPost(\"/uploads\"");
        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF001");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsUnsupportedAttachmentCollection()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/uploads")]
            public sealed record Upload : IRequest<string>
            {
                public System.Collections.Generic.HashSet<IArkAttachment> Attachments { get; init; } = [];
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF005");
    }

    [TestMethod]
    public void GrpcGeneratorEmitsImportedProtoAsset()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Greetings")]
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : IQuery<Greeting>
            {
                [ProtoMember(1)]
                public string Name { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class Greeting
            {
                [ProtoMember(1)]
                public string Message { get; set; } = string.Empty;
            }
            """);

        generated.Should().Contain("public static class ArkGeneratedProtos");
        // Only used imports are emitted: protoc warns on unused ones.
        generated.Should().NotContain("import \\\"google/type/date.proto\\\";");
        generated.Should().NotContain("import \\\"google/type/datetime.proto\\\";");
        generated.Should().NotContain("import \\\"google/protobuf/empty.proto\\\";");
        generated.Should().NotContain("import \\\"ark/nodatime.proto\\\";");
        generated.Should().Contain("service GreetingsV1");
        generated.Should().NotContain("\"Documents.proto\"");
    }

    [TestMethod]
    [DataRow("GetGreeting : IQuery<Greeting>", "", "request", "GetGreeting")]
    [DataRow("GetGreeting : IQuery<string>", "[ProtoContract]", "response", "string")]
    [DataRow("GetGreeting : IQuery<System.Collections.Generic.IAsyncEnumerable<int>>", "[ProtoContract]", "stream element", "int")]
    public void GrpcGeneratorReportsUnbindableContract(string declaration, string requestAttribute, string part, string typeName)
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Greetings")]
            [GrpcMethod("GetGreeting")]
            {{requestAttribute}}
            public sealed class {{declaration}} { }
            [ProtoContract]
            public sealed class Greeting
            {
                [ProtoMember(1)]
                public string Message { get; set; } = string.Empty;
            }
            """);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF058").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Be(
            $"gRPC contract 'GetGreeting' cannot be bound: its {part} type '{typeName}' is not a protobuf contract");
        diagnostic.Location.IsInSource.Should().BeTrue();
        result.Generated.Should().NotContain("GetGreetingAsync");
        result.Generated.Should().NotContain("rpc GetGreeting");
        result.Generated.Should().NotContain("GreetingsV1GrpcService");
    }

    private const string _vogenAttributes = """
        namespace Vogen
        {
            [System.AttributeUsage(System.AttributeTargets.Struct | System.AttributeTargets.Class)]
            public sealed class ValueObjectAttribute<T> : System.Attribute { }
        }
        """;

    [TestMethod]
    public void GrpcGeneratorExportsValueObjectsAsPrimitiveScalarsAndRegistersThem()
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [Vogen.ValueObject<System.Guid>]
            public readonly partial struct BookId { }
            [Vogen.ValueObject<string>]
            public readonly partial struct BookCode { }
            [GrpcService("Books")]
            [GrpcMethod("GetBook")]
            [ProtoContract]
            public sealed class GetBook : IQuery<BookItem>
            {
                [ProtoMember(1)]
                public BookId Id { get; set; }
            }
            [ProtoContract]
            public sealed class BookItem
            {
                [ProtoMember(1)]
                public BookId? Parent { get; set; }
                [ProtoMember(2)]
                public System.Collections.Generic.List<BookCode> Codes { get; set; } = [];
            }
            """ + _vogenAttributes);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("string id = 1;");
        result.Generated.Should().Contain("string parent = 1;");
        result.Generated.Should().Contain("repeated string codes = 2;");
        result.Generated.Should().Contain("global::Ark.Tools.MediatorFramework.Grpc.ArkProtobufValueObjects.Register<global::BookId, global::System.Guid>(global::ProtoBuf.Meta.RuntimeTypeModel.Default, static value => global::BookId.From(value), static value => value.Value);");
        result.Generated.Should().Contain("global::Ark.Tools.MediatorFramework.Grpc.ArkProtobufValueObjects.Register<global::BookCode, string>(");
        // proto3 leaves "" and 0 absent: a required value object reads them as JSON does, an optional or repeated one does not.
        result.Generated.Should().Contain("global::Ark.Tools.MediatorFramework.Grpc.ArkProtobufValueObjects.InitializeAbsentValueObjects<global::GetBook>(global::ProtoBuf.Meta.RuntimeTypeModel.Default, \"Id\");");
        result.Generated.Should().NotContain("InitializeAbsentValueObjects<global::BookItem>");
    }

    [TestMethod]
    public void GrpcGeneratorExportsSensitiveValueObjectsAsStringsAndRegistersThroughTheComplianceTransport()
    {
        // ReaderName is recognized by the attribute (declared in this compilation), AuthorName by the interface the
        // compliance generator implements (a compiled reference).
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            namespace Ark.Tools.Compliance
            {
                [System.AttributeUsage(System.AttributeTargets.Struct)]
                public sealed class SensitiveValueObjectAttribute<T> : System.Attribute { }
                public interface ISensitiveValue<TSelf> where TSelf : struct, ISensitiveValue<TSelf> { }
            }
            [Ark.Tools.Compliance.SensitiveValueObject<string>]
            public readonly partial struct ReaderName { }
            public readonly partial struct AuthorName : Ark.Tools.Compliance.ISensitiveValue<AuthorName> { }
            [GrpcService("Books")]
            [GrpcMethod("GetBook")]
            [ProtoContract]
            public sealed class GetBook : IQuery<BookItem>
            {
                [ProtoMember(1)]
                public ReaderName Reader { get; set; }
            }
            [ProtoContract]
            public sealed class BookItem
            {
                [ProtoMember(1)]
                public AuthorName? Author { get; set; }
            }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("string reader = 1;");
        result.Generated.Should().Contain("string author = 1;");
        result.Generated.Should().Contain("global::Ark.Tools.MediatorFramework.Grpc.ArkProtobufValueObjects.Register<global::ReaderName, string>(global::ProtoBuf.Meta.RuntimeTypeModel.Default, static value => global::Ark.Tools.Compliance.SensitiveValueSerialization.FromTransport<global::ReaderName>(value), static value => global::Ark.Tools.Compliance.SensitiveValueSerialization.ToTransport(value, \"gRPC\"));");
        result.Generated.Should().Contain("global::Ark.Tools.MediatorFramework.Grpc.ArkProtobufValueObjects.Register<global::AuthorName, string>(");
        // A sensitive value object reads its uninitialized default as an empty value already.
        result.Generated.Should().NotContain("InitializeAbsentValueObjects");
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("[assembly: ProtoBuf.CompatibilityLevel(ProtoBuf.CompatibilityLevel.Level300)]", false)]
    public void GrpcGeneratorReportsGuidBelowCompatibilityLevel300(string assemblyAttribute, bool reported)
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            {{assemblyAttribute}}
            [GrpcService("Books")]
            [GrpcMethod("GetBook")]
            [ProtoContract]
            public sealed class GetBook : IQuery<BookItem>
            {
                [ProtoMember(1)]
                public System.Guid Id { get; set; }
            }
            [ProtoContract]
            public sealed class BookItem
            {
                [ProtoMember(1)]
                public string Title { get; set; } = string.Empty;
            }
            """);

        result.Generated.Should().Contain("string id = 1;");
        if (!reported)
        {
            result.Diagnostics.Should().BeEmpty();
            return;
        }

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF060").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().StartWith(
            "gRPC contract 'GetBook' member 'Id' is a Guid, which protobuf-net serializes as bcl.Guid below CompatibilityLevel.Level300");
        diagnostic.Location.IsInSource.Should().BeTrue();
    }

    [TestMethod]
    public void GrpcGeneratorReportsValueObjectWithoutProtobufScalar()
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [Vogen.ValueObject<decimal>]
            public readonly partial struct Price { }
            [GrpcService("Books")]
            [GrpcMethod("GetBook")]
            [ProtoContract]
            public sealed class GetBook : IQuery<BookItem>
            {
                [ProtoMember(1)]
                public string Title { get; set; } = string.Empty;
            }
            [ProtoContract]
            public sealed class BookItem
            {
                [ProtoMember(1)]
                public Price Price { get; set; }
            }
            """ + _vogenAttributes);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF060").Subject;
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Be(
            "gRPC contract 'BookItem' member 'Price' is a value object over 'decimal', which has no protobuf scalar; wrap a string, Guid, bool, int, long, float or double");
        result.Generated.Should().NotContain("ArkProtobufValueObjects.Register<global::Price");
    }

    [TestMethod]
    [DataRow("IQuery<Page<Greeting>>", "response", "Page<Greeting>")]
    [DataRow("IQuery<System.Collections.Generic.IAsyncEnumerable<Page<Greeting>>>", "stream element", "Page<Greeting>")]
    public void GrpcGeneratorReportsGenericContractAsUnbindable(string handler, string part, string typeName)
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Greetings")]
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : {{handler}} { }
            [ProtoContract]
            public sealed class Page<T>
            {
                [ProtoMember(1)]
                public T[] Items { get; set; } = [];
            }
            [ProtoContract]
            public sealed class Greeting
            {
                [ProtoMember(1)]
                public string Message { get; set; } = string.Empty;
            }
            """);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF058").Subject;
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Be(
            $"gRPC contract 'GetGreeting' cannot be bound: its {part} type '{typeName}' is a generic protobuf contract, which cannot be exported to .proto; use a non-generic contract type");
        result.Generated.Should().NotContain("GetGreetingAsync");
        result.Generated.Should().NotContain("rpc GetGreeting");
    }

    [TestMethod]
    public void GrpcGeneratorEmitsBindableContractWithoutDiagnostic()
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using System.Collections.Generic;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Greetings")]
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : IQuery<Greeting> { }
            [GrpcService("Greetings")]
            [GrpcMethod("StreamGreetings")]
            [ProtoContract]
            public sealed class StreamGreetings : IQuery<IAsyncEnumerable<Greeting>> { }
            [GrpcService("Greetings")]
            [GrpcMethod("DownloadGreeting")]
            [ProtoContract]
            public sealed class DownloadGreeting : IQuery<IArkAttachment> { }
            [ProtoContract]
            public sealed class Greeting
            {
                [ProtoMember(1)]
                public string Message { get; set; } = string.Empty;
            }
            """);

        result.Diagnostics.Should().BeEmpty();
        result.Generated.Should().Contain("ValueTask<global::Greeting> GetGreetingAsync");
        result.Generated.Should().Contain("IAsyncEnumerable<global::Greeting> StreamGreetingsAsync");
        result.Generated.Should().Contain("DownloadDocumentChunk> DownloadGreetingAsync");
        result.Generated.Should().Contain("rpc GetGreeting(GetGreeting) returns (Greeting);");
        result.Generated.Should().Contain("rpc StreamGreetings(StreamGreetings) returns (stream Greeting);");
        result.Generated.Should().Contain("rpc DownloadGreeting(DownloadGreeting) returns (stream DownloadDocumentChunk);");
        // Download chunks are declared in the file; protoc warns on the unused upload import.
        result.Generated.Should().NotContain("import \\\"ark/mediator.proto\\\";");
    }

    [TestMethod]
    public void GrpcGeneratorReportsUnbindableReferencedContractAtMappingCall()
    {
        var contracts = _createMetadataReference(
            "GrpcUnbindableContracts",
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            namespace GrpcUnbindableContracts;
            public sealed class Marker { }
            [GrpcMethod("GetReferenced")]
            [ProtoContract]
            public sealed class GetReferenced : IQuery<string> { }
            """);
        const string source = """
            using Ark.Tools.MediatorFramework;
            MapArkGrpcServicesFromAssembly<GrpcUnbindableContracts.Marker>();
            """;

        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(source, [], contracts);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF058").Subject;
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("GrpcUnbindableContracts.GetReferenced");
        diagnostic.Location.IsInSource.Should().BeTrue();
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be("MapArkGrpcServicesFromAssembly<GrpcUnbindableContracts.Marker>()");
        result.Generated.Should().NotContain("GetReferencedAsync");
    }

    [TestMethod]
    [DataRow("", true)]
    public void GrpcGeneratorImportsNodaTimeProtoOnlyForEmittedPeriodFields(string elapsedAttribute, bool imported)
    {
        var generated = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            $$"""
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcMethod("GetGreeting")]
            [ProtoContract]
            public sealed class GetGreeting : IQuery<Greeting>
            {
                [ProtoMember(1)]
                public string UserId { get; set; } = string.Empty;
                {{elapsedAttribute}}
                [ProtoMember(2)]
                public NodaTime.Period? Elapsed { get; set; }
            }

            [ProtoContract]
            public sealed class Greeting
            {
                [ProtoMember(1)]
                public string Message { get; set; } = string.Empty;
            }
            """,
            [],
            MetadataReference.CreateFromFile(typeof(NodaTime.Period).Assembly.Location)).Generated;

        generated.Contains("import \\\"ark/nodatime.proto\\\";", StringComparison.Ordinal).Should().Be(imported);
        generated.Contains("ark.nodatime.Period elapsed = 2;", StringComparison.Ordinal).Should().Be(imported);
    }

    [TestMethod]
    public void GrpcGeneratorEmitsStreamingAttachmentCollectionUpload()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [GrpcService("Documents")]
            [GrpcMethod("UploadMany")]
            [ProtoContract]
            public sealed class UploadMany : IRequest<UploadResult>
            {
                [ProtoMember(1)]
                public string Label { get; set; } = string.Empty;
                public System.Collections.Generic.IReadOnlyList<IArkAttachment> Attachments { get; set; } = [];
            }
            [ProtoContract]
            public sealed class UploadResult
            {
                [ProtoMember(1)]
                public string Name { get; set; } = string.Empty;
            }
            """);

        generated.Should().Contain("rpc UploadMany(stream ark.mediator.UploadDocumentChunk) returns (UploadResult);");
        generated.Should().Contain("IAsyncEnumerable<global::Ark.Tools.MediatorFramework.UploadDocumentChunk> chunks");
        generated.Should().Contain("StreamingArkAttachments.ReadAllAsync");
    }

    [TestMethod]
    public void GrpcGeneratorMapsEvolvableEnumsToBackingTypeProtoScalars()
    {
        var generated = _runGenerator<ArkGrpcEndpointGenerator>(
            """
            namespace Test;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using Ark.Tools.Core;
            using ProtoBuf;
            public enum Status : byte { NOT_SET = 0, Active = 1, Archived = 2 }
            public enum DefaultStatus { NOT_SET = 0, Active = 1 }
            public enum LongStatus : long { NOT_SET = 0, Active = 1 }
            public enum ULongStatus : ulong { NOT_SET = 0, Active = 1 }
            [GrpcMethod("GetItem")]
            [ProtoContract]
            public sealed class GetItem : IQuery<ItemResponse>
            {
                [ProtoMember(1)]
                public int Id { get; set; }
            }
            [ProtoContract]
            public sealed class ItemResponse
            {
                [ProtoMember(1)]
                public EvolvableEnum<Status, byte> Status { get; set; }
                [ProtoMember(2)]
                public EvolvableEnum<DefaultStatus> DefaultStatus { get; set; }
                [ProtoMember(3)]
                public EvolvableEnum<LongStatus, long> LongStatus { get; set; }
                [ProtoMember(4)]
                public EvolvableEnum<ULongStatus, ulong> ULongStatus { get; set; }
            }
            """);

        generated.Should().Contain("uint32 status = 1;");
        generated.Should().Contain("int32 default_status = 2;");
        generated.Should().Contain("int64 long_status = 3;");
        generated.Should().Contain("uint64 u_long_status = 4;");
        generated.Should().NotContain("EvolvableEnum");
    }

    [TestMethod]
    public void GrpcGeneratorDoesNotCrashForInvalidEvolvableEnumBackingType()
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            namespace Test;
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using Ark.Tools.Core;
            using ProtoBuf;
            public enum Status : byte { NOT_SET = 0, Active = 1 }
            [GrpcMethod("GetItem")]
            [ProtoContract]
            public sealed class GetItem : IQuery<ItemResponse> { }
            [ProtoContract]
            public sealed class ItemResponse
            {
                [ProtoMember(1)]
                public EvolvableEnum<Status, string> Status { get; set; }
            }
            """);

        result.Diagnostics.Should().NotContain(static item => item.Id == "CS8785");
        result.Generated.Should().Contain("uint32 status = 1;");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsUnknownVerb()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("OPTIONS", "/options")]
            public sealed record OptionsRequest : IRequest<string>;
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF010");
        result.Generated.Should().NotContain("OptionsRequest");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsUnsupportedHandler()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [HttpEndpoint("GET", "/invalid")]
            public sealed class InvalidEndpoint;
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF011");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsMissingRouteProperty()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class MissingRoute : IQuery<string>;
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF012");
    }

    [TestMethod]
    public void MinimalApiGeneratorReportsInvalidBodyContract()
    {
        var result = _runGeneratorResult<ArkMinimalApiEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("POST", "/invalid")]
            public sealed class InvalidBody : IRequest<string>
            {
                public string Value { get; }
            }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF013");
    }

    [TestMethod]
    public void GrpcGeneratorReportsUnsupportedHandler()
    {
        var result = _runGeneratorResult<ArkGrpcEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [GrpcMethod]
            public sealed class InvalidGrpc;
            """);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF011").Subject;
        diagnostic.Location.IsInSource.Should().BeTrue();
        diagnostic.Location.SourceSpan.Should().NotBe(default);
    }

    [TestMethod]
    public void RebusGeneratorReportsUnsupportedHandler()
    {
        var result = _runGeneratorResult<ArkRebusEndpointGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [RebusMessage]
            public sealed class InvalidRebus;
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF011");
    }

    private sealed class StubAuthenticationService(AuthenticateResult result) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            return Task.FromResult(result);
        }

        public Task ChallengeAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties)
        {
            return Task.CompletedTask;
        }

        public Task ForbidAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties)
        {
            return Task.CompletedTask;
        }

        public Task SignInAsync(
            HttpContext context,
            string? scheme,
            System.Security.Claims.ClaimsPrincipal principal,
            AuthenticationProperties? properties)
        {
            return Task.CompletedTask;
        }

        public Task SignOutAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties)
        {
            return Task.CompletedTask;
        }
    }

    private sealed record UnformattableMessage;

    private static async IAsyncEnumerable<int> _valuesAsync()
    {
        yield return 1;
        yield return 2;
    }

    private static string _runGenerator<TGenerator>(string source)
        where TGenerator : IIncrementalGenerator, new()
        => _runGeneratorResult<TGenerator>(source).Generated;

    private static (string Generated, ImmutableArray<Diagnostic> Diagnostics) _runGeneratorResult<TGenerator>(
        string source,
        string? hostJson = null)
        where TGenerator : IIncrementalGenerator, new()
    {
        AdditionalText[] additionalTexts = hostJson is null
            ? []
            : [new TestAdditionalText("host.json", hostJson)];

        return _runGeneratorResult<TGenerator>(source, additionalTexts);
    }

    private static (string Generated, ImmutableArray<Diagnostic> Diagnostics) _runGeneratorResult<TGenerator>(
        string source,
        AdditionalText[] additionalTexts,
        params MetadataReference[] additionalReferences)
        where TGenerator : IIncrementalGenerator, new()
    {
        var (driver, _) = _runGeneratorDriver<TGenerator>(source, additionalTexts, additionalReferences);
        var result = driver.GetRunResult();
        return (
            string.Join(
            Environment.NewLine,
            result.Results.SelectMany(static generator => generator.GeneratedSources).Select(static generator => generator.SourceText.ToString())),
            result.Diagnostics);
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _runGeneratorDriver<TGenerator>(
        string source,
        AdditionalText[] additionalTexts,
        params MetadataReference[] additionalReferences)
        where TGenerator : IIncrementalGenerator, new()
    {
        var references = _getGeneratorReferences().Concat(additionalReferences);
        var compilation = CSharpCompilation.Create(
            "GeneratorSnapshot",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new TGenerator().AsSourceGenerator()],
            additionalTexts: additionalTexts,
            optionsProvider: _apiSurfaceEnabledOptions);

        return (driver.RunGenerators(compilation), compilation);
    }

    private static MetadataReference _createMetadataReference(string assemblyName, string source)
        => MetadataReference.CreateFromImage(_createMetadataImage(assemblyName, source));

    private static async Task<MetadataReference> _createMetadataReferenceWithXmlAsync(
        string assemblyName,
        string source,
        string xmlDocumentation)
    {
        var directory = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var safeAssemblyName = Path.GetFileName(assemblyName);
        var assemblyPath = Path.Join(directory, safeAssemblyName + ".dll");
        await File.WriteAllBytesAsync(assemblyPath, _createMetadataImage(assemblyName, source)).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.ChangeExtension(assemblyPath, ".xml"), xmlDocumentation).ConfigureAwait(false);
        return MetadataReference.CreateFromFile(assemblyPath);
    }

    private static byte[] _createMetadataImage(string assemblyName, string source)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            _getGeneratorReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            throw new InvalidOperationException(string.Join(
                Environment.NewLine,
                emit.Diagnostics.Select(static diagnostic => diagnostic.ToString())));
        }

        return stream.ToArray();
    }

    private static IEnumerable<MetadataReference> _getGeneratorReferences()
    {
        return _platformReferences
            .Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(RebusMessageAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(McpToolAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IMcpToolContext).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ProtoBuf.ProtoContractAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Core.EvolvableEnum<>).Assembly.Location),
            ]);
    }

    private static async Task<ImmutableArray<Diagnostic>> _runAnalyzerResult<TAnalyzer>(string source)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var references = _platformReferences
            .Concat(
            [
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
            ]);
        var compilation = CSharpCompilation.Create(
            "AnalyzerSnapshot",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return await compilation
            .WithAnalyzers([new TAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);
    }

    private static void _assertMappingParserFilters<TGenerator>(
        string sourceTemplate,
        string unrelatedInvocations,
        string trackingName)
        where TGenerator : IIncrementalGenerator, new()
    {
        var source = sourceTemplate.Replace("{{UNRELATED}}", string.Empty, StringComparison.Ordinal);
        var noisySource = sourceTemplate.Replace("{{UNRELATED}}", unrelatedInvocations, StringComparison.Ordinal);
        var (originalDriver, _) = _runTrackedGenerator<TGenerator>(source);
        var original = _getGeneratedSource(originalDriver);
        var (driver, _) = _runTrackedGenerator<TGenerator>(noisySource);
        var result = driver.GetRunResult().Results.Single();

        string.Join(
                Environment.NewLine,
                result.GeneratedSources.Select(static generated => generated.SourceText.ToString()))
            .Should().Be(original);
        _getTrackedOutputs(driver, trackingName).Should().ContainSingle();
    }

    private static void _assertGeneratorCaches<TGenerator>(
        string source,
        string relevantEdit,
        params string[] trackingNames)
        where TGenerator : IIncrementalGenerator, new()
    {
        var sourceTree = CSharpSyntaxTree.ParseText(source, path: "Contracts.cs");
        var unrelatedTree = CSharpSyntaxTree.ParseText(
            "public static class Unrelated { public static int Value => 1; }",
            path: "Unrelated.cs");
        var (driver, compilation) = _runTrackedGenerator<TGenerator>(sourceTree, unrelatedTree);
        var original = _getGeneratedSource(driver);
        var unrelatedEdit = CSharpSyntaxTree.ParseText(
            "public static class Unrelated { public static int Value => 2; }",
            path: "Unrelated.cs");

        compilation = compilation.ReplaceSyntaxTree(unrelatedTree, unrelatedEdit);
        driver = driver.RunGenerators(compilation);

        _getGeneratedSource(driver).Should().Be(original);
        foreach (var trackingName in trackingNames)
            _assertRunReasons(driver, trackingName, isUnrelatedEdit: true);
        _assertOutputRunReasons(driver, isUnrelatedEdit: true);

        compilation = compilation.ReplaceSyntaxTree(
            sourceTree,
            CSharpSyntaxTree.ParseText(relevantEdit, path: "Contracts.cs"));
        driver = driver.RunGenerators(compilation);

        foreach (var trackingName in trackingNames)
            _assertRunReasons(driver, trackingName, isUnrelatedEdit: false);
        _assertOutputRunReasons(driver, isUnrelatedEdit: false);
    }

    private static void _assertAggregateGenerator<TGenerator>(
        TGenerator generator,
        string source,
        string reversedSource,
        string relevantEdit,
        string specStage,
        string outputStage)
        where TGenerator : IIncrementalGenerator, new()
    {
        var first = _getGeneratedArtifacts(generator, source);
        var reversed = _getGeneratedArtifacts(generator, reversedSource);

        reversed.Should().Be(first);
        first.Should().NotContain("\r");
        _assertGeneratorCaches<TGenerator>(source, relevantEdit, specStage, outputStage);
    }

    private static string _getGeneratedArtifacts<TGenerator>(TGenerator generator, string source)
        where TGenerator : IIncrementalGenerator
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, path: "Contracts.cs");
        var (driver, _) = _runTrackedGenerator(generator, syntaxTree);
        return string.Join(
            "\n---\n",
            driver.GetRunResult().Results
                .SelectMany(static result => result.GeneratedSources)
                .Select(static generated => generated.HintName + "\n" + generated.SourceText));
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _runTrackedGenerator<TGenerator>(
        string source)
        where TGenerator : IIncrementalGenerator, new()
    {
        return _runTrackedGenerator<TGenerator>(CSharpSyntaxTree.ParseText(source, path: "Contracts.cs"));
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _runTrackedGenerator<TGenerator>(
        params SyntaxTree[] syntaxTrees)
        where TGenerator : IIncrementalGenerator, new()
    {
        return _runTrackedGenerator(new TGenerator(), syntaxTrees);
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) _runTrackedGenerator<TGenerator>(
        TGenerator generator,
        params SyntaxTree[] syntaxTrees)
        where TGenerator : IIncrementalGenerator
    {
        var references = _platformReferences
            .Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(GrpcMethodAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(RebusMessageAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(MessagingFunctionsHostAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
            ]);
        var compilation = CSharpCompilation.Create(
            "Incrementality",
            syntaxTrees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var options = new GeneratorDriverOptions(
            IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()],
            optionsProvider: _apiSurfaceEnabledOptions,
            driverOptions: options);

        return (driver.RunGenerators(compilation), compilation);
    }

    private static string _getGeneratedSource(GeneratorDriver driver)
    {
        return string.Join(
            Environment.NewLine,
            driver.GetRunResult().Results
                .SelectMany(static result => result.GeneratedSources)
                .Select(static generated => generated.SourceText.ToString()));
    }

    private static void _assertRunReasons(GeneratorDriver driver, string trackingName, bool isUnrelatedEdit)
    {
        var outputs = _getTrackedOutputs(driver, trackingName);
        outputs.Should().NotBeEmpty();
        if (isUnrelatedEdit)
        {
            outputs.All(static output =>
                    output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged)
                .Should().BeTrue(
                    "{0} should be cached for an unrelated edit, but its reasons were {1}",
                    trackingName,
                    string.Join(", ", outputs.Select(static output => output.Reason)));
            return;
        }

        outputs.Select(static output => output.Reason).Should().Contain(IncrementalStepRunReason.Modified);
    }

    private static (object Value, IncrementalStepRunReason Reason)[] _getTrackedOutputs(
        GeneratorDriver driver,
        string trackingName)
    {
        var results = driver.GetRunResult().Results;
        results.Should().ContainSingle();
        results[0].TrackedSteps.ContainsKey(trackingName).Should().BeTrue(
            "tracked steps were {0}",
            string.Join(", ", results[0].TrackedSteps.Keys));
        return results[0].TrackedSteps.TryGetValue(trackingName, out var steps)
            ? steps.SelectMany(static step => step.Outputs).ToArray()
            : [];
    }

    private static void _assertOutputRunReasons(GeneratorDriver driver, bool isUnrelatedEdit)
    {
        var outputs = driver.GetRunResult().Results
            .SelectMany(static result => result.TrackedOutputSteps.Values)
            .SelectMany(static steps => steps)
            .SelectMany(static step => step.Outputs)
            .ToArray();
        outputs.Should().NotBeEmpty();
        if (isUnrelatedEdit)
        {
            outputs.All(static output =>
                    output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged)
                .Should().BeTrue(
                    "the source output should be cached for an unrelated edit, but its reasons were {0}",
                    string.Join(", ", outputs.Select(static output => output.Reason)));
            return;
        }

        outputs.Select(static output => output.Reason).Should().Contain(IncrementalStepRunReason.Modified);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsMissingSnapshotDiagnosticWhenEnabled()
    {
        var result = _runApiSurfaceGeneratorResult(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """,
            baseline: null,
            enabled: true);

        result.Diagnostics.Should().Contain(static d => d.Id == "ARKAPI001" && d.GetMessage().Contains("EmitCompilerGeneratedFiles=true"));
        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI002");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsPerContractDiagnosticsWhenSnapshotDiffers()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """;

        // A stale baseline with a different field on GetItem
        const string staleBaseline = "/*\nCONTRACT GetItem -> string [group=Ark] [http=GET /items/{id}] [version=1+]\nCONTRACT GetItem.OldField : int\n*/\n";

        var result = _runApiSurfaceGeneratorResult(source, baseline: staleBaseline, enabled: true);

        result.Diagnostics.Should().Contain(static d => d.Id == "ARKAPI002"
            && d.GetMessage().Contains("GetItem")
            && d.GetMessage().Contains("EmitCompilerGeneratedFiles=true"));
        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI001");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorUsesMappedDiagnosticLocations()
    {
        var result = _runApiSurfaceGeneratorResult(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            #line 42 "MappedContract.cs"
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            #line default
            """,
            baseline: "/*\nCONTRACT GetItem -> string [group=Ark] [http=GET /other] [version=1+]\n*/\n",
            enabled: true);

        var locations = result.Diagnostics
            .Where(static diagnostic => diagnostic.Id == "ARKAPI002")
            .Select(static diagnostic => diagnostic.Location.GetLineSpan())
            .ToImmutableArray();
        var location = locations.Single(static location => location.Path == "MappedContract.cs");
        location.StartLinePosition.Line.Should().Be(42);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsNoDiagnosticsWhenSnapshotMatches()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """;

        // Get the actual current snapshot from the generator
        var snapshot = _runApiSurfaceGeneratorResult(source, baseline: null, enabled: true).Generated;

        var result = _runApiSurfaceGeneratorResult(source, baseline: snapshot, enabled: true);

        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI001");
        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI002");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorSkipsComparisonWhenDisabled()
    {
        var result = _runApiSurfaceGeneratorResult(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """,
            baseline: null,
            enabled: false);

        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI001");
        result.Diagnostics.Should().NotContain(static d => d.Id == "ARKAPI002");
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsNothingAndParsesNoContractWhenDisabled()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """;

        var (withContract, withContractSpecs) = _runDisabledApiSurfaceGenerator(source);
        var (_, withoutContractSpecs) = _runDisabledApiSurfaceGenerator("public sealed class Unrelated { }");

        withContract.GeneratedSources.Should().BeEmpty();
        withContract.Diagnostics.Should().BeEmpty();
        withContractSpecs.Should().Be(withoutContractSpecs);
    }

    private static (GeneratorRunResult Result, object? Specs) _runDisabledApiSurfaceGenerator(string source)
    {
        var compilation = CSharpCompilation.Create(
            "ApiSurfaceDisabled",
            [CSharpSyntaxTree.ParseText(source)],
            _platformReferences.Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
            ]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator().AsSourceGenerator()],
            optionsProvider: new TestAnalyzerConfigOptionsProvider(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["build_property.ArkApiSurfaceEnabled"] = "false",
                }),
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));
        var result = driver.RunGenerators(compilation).GetRunResult().Results.Single();
        return (result, result.TrackedSteps["ApiSurfaceSpecs"].Single().Outputs.Single().Value);
    }

    [TestMethod]
    public void ApiSurfaceGeneratorReusesSnapshotAndDiffOnLineShift()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [HttpEndpoint("GET", "/items/{id}")]
            public sealed class GetItem : IQuery<string> { public string Id { get; set; } = string.Empty; }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, path: "Contracts.cs");
        var compilation = CSharpCompilation.Create(
            "ApiSurfaceIncrementality",
            [tree],
            _platformReferences.Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
            ]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator().AsSourceGenerator()],
            additionalTexts: [new TestAdditionalText(
                "ArkApiSurface.txt",
                "/*\nCONTRACT GetItem -> string [group=Ark] [http=GET /other] [version=1+]\n*/\n")],
            optionsProvider: new TestAnalyzerConfigOptionsProvider(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["build_property.ArkApiSurfaceEnabled"] = "true",
                }),
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);
        var original = _getGeneratedSource(driver);
        var originalLine = _getItemChangedLine(driver);

        // Shifts the contract down two lines: its location changes, its surface does not.
        compilation = compilation.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText("\n\n" + source, path: "Contracts.cs"));
        driver = driver.RunGenerators(compilation);

        _assertRunReasons(driver, "ApiSurfaceOutput", isUnrelatedEdit: false);
        _assertRunReasons(driver, "ApiSurfaceLines", isUnrelatedEdit: true);
        _assertRunReasons(driver, "ApiSurfaceBaseline", isUnrelatedEdit: true);
        _assertRunReasons(driver, "ApiSurfaceDiff", isUnrelatedEdit: true);
        _getGeneratedSource(driver).Should().Be(original);
        _getItemChangedLine(driver).Should().Be(originalLine + 2);
    }

    private static int _getItemChangedLine(GeneratorDriver driver)
    {
        return driver.GetRunResult().Diagnostics
            .Single(static d => d.Id == "ARKAPI002"
                && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("'GetItem'", StringComparison.Ordinal))
            .Location.GetLineSpan().StartLinePosition.Line;
    }

    [TestMethod]
    public void ApiSurfaceGeneratorEmitsMessagingEntriesAndTracksDrift()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            [Message(FormerNames = new[] { "legacy_recalculate" })]
            public sealed class RecalculatePrint { }
            [Event(Name = "books.print_completed", FormerNames = new[] { "legacy_print_completed" })]
            public sealed class PrintCompleted { }
            [MessagingParticipant(
                Processes = new[] { typeof(RecalculatePrint) },
                Publishes = new[] { typeof(PrintCompleted) },
                Serializers = new[] { SerializationProtocol.Json, SerializationProtocol.MessagePack },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed class BookMessagingNetwork { }
            """;

        var snapshot = _runApiSurfaceGeneratorResult(source, baseline: null, enabled: true).Generated;

        snapshot.Should().Contain(
            """
            EVENT PrintCompleted
              name: books.print_completed
              former:
                - legacy_print_completed
            END
            """);
        snapshot.Should().Contain(
            """
            MESSAGE RecalculatePrint
              name: recalculate_print
              former:
                - legacy_recalculate
            END
            """);
        snapshot.Should().Contain(
            """
            PARTICIPANT PrintingParticipant
              network: BookMessagingNetwork
              identity: printing
              processes:
                - recalculate_print
              publishes:
                - books.print_completed
              subscribes: -
              serializers:
                - json
                - messagepack
              default: json
            END
            """);
        snapshot.Should().Contain(
            """
            NETWORK BookMessagingNetwork
              members:
                - PrintingParticipant
              requires:
                - pubsub
                - receive
            END
            """);

        var result = _runApiSurfaceGeneratorResult(
            source,
            snapshot.Replace("legacy_recalculate", "older_recalculate", StringComparison.Ordinal),
            enabled: true);
        result.Diagnostics.Should().Contain(
            static d => d.Id == "ARKAPI002" && d.GetMessage().Contains("RecalculatePrint.former"));
    }

    [TestMethod]
    public void ApiSurfaceGeneratorPreservesMessagingEntryIdentityWhenLinesRepeat()
    {
        const string baselineSource = """
            using Ark.Tools.MediatorFramework;
            [Message(Name = "shared")]
            public sealed class FirstMessage { }
            [Message(Name = "shared")]
            public sealed class SecondMessage { }
            """;
        const string changedSource = """
            using Ark.Tools.MediatorFramework;
            [Message(Name = "shared")]
            public sealed class FirstMessage { }
            [Message(Name = "changed")]
            public sealed class SecondMessage { }
            """;

        var baseline = _runApiSurfaceGeneratorResult(baselineSource, baseline: null, enabled: true).Generated;
        var result = _runApiSurfaceGeneratorResult(changedSource, baseline, enabled: true);

        result.Diagnostics.Should().Contain(
            static d => d.Id == "ARKAPI002" && d.GetMessage().Contains("SecondMessage.name"));
    }

    [TestMethod]
    public void ApiSurfaceGeneratorRejectsLegacyMessagingSnapshotLines()
    {
        var result = _runApiSurfaceGeneratorResult(
            """
            using Ark.Tools.MediatorFramework;
            [Message]
            public sealed class RecalculatePrint { }
            """,
            baseline: "/*\nMESSAGE RecalculatePrint -> name:recalculate_print former:-\n*/\n",
            enabled: true);

        result.Diagnostics.Should().Contain(
            static d => d.Id == "ARKAPI004" && d.GetMessage().Contains("multiline"));
    }

    [TestMethod]
    public void ApiSurfaceGeneratorRejectsMalformedMessagingBlocks()
    {
        const string source = """
            using Ark.Tools.MediatorFramework;
            [Message]
            public sealed class RecalculatePrint { }
            """;
        var baselines = new[]
        {
            "/*\nMESSAGE RecalculatePrint\n  name: recalculate_print\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  name: recalculate_print\n  name: duplicate\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  former: -\n  name: recalculate_print\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  unknown: value\n  former: -\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  name:\n  former: -\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  name: recalculate_print\n  former:\n    - a\n    - a\nEND\n*/\n",
            "/*\nMESSAGE RecalculatePrint\n  name: recalculate_print\n  former: -\n",
            "/*\nMESSAGE RecalculatePrint\n  name: recalculate_print\n  former: -\nMESSAGE Nested\n  name: nested\n  former: -\nEND\nEND\n*/\n",
        };

        foreach (var baseline in baselines)
        {
            var result = _runApiSurfaceGeneratorResult(source, baseline, enabled: true);
            result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKAPI004");
        }
    }

    [TestMethod]
    public void ApiSurfaceGeneratorSortsMessagingBlocksAndSetValues()
    {
        var generated = _runApiSurfaceGeneratorResult(
            """
            using Ark.Tools.MediatorFramework;
            [Message(Name = "zeta", FormerNames = new[] { "z", "a" })]
            public sealed class ZMessage { }
            [Message(Name = "alpha")]
            public sealed class AMessage { }
            [MessagingParticipant(
                Processes = new[] { typeof(ZMessage), typeof(AMessage) },
                Serializers = new[] { SerializationProtocol.MessagePack, SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed class ZParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ZParticipant) },
                Requires = MessagingCapabilities.PubSub | MessagingCapabilities.SendReceive)]
            public sealed class ANetwork { }
            """,
            baseline: null,
            enabled: true).Generated;

        generated.IndexOf("EVENT ", StringComparison.Ordinal).Should().BeLessThan(0);
        generated.IndexOf("MESSAGE AMessage", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("MESSAGE ZMessage", StringComparison.Ordinal));
        generated.Should().Contain("    - a");
        generated.Should().Contain("    - z");
        generated.Should().Contain("    - alpha");
        generated.Should().Contain("    - zeta");
        generated.Should().Contain("    - json");
        generated.Should().Contain("    - messagepack");
        generated.Should().Contain("    - pubsub");
        generated.Should().Contain("    - receive");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorEmitsReflectionFreeRegistries()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.print_book")]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [Event(Name = "books.print_completed")]
            public sealed class PrintCompleted : ICommand<PrintCompleted> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Publishes = new[] { typeof(PrintCompleted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json,
                Compression = CompressionAlgorithm.Gzip,
                CompressionMinimumSizeBytes = 1024)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub,
                MaximumDecompressedPayloadBytes = 456,
                DataBusMaximumAttachmentBytes = 987,
                MaximumSchedulingDelaySeconds = 3600,
                ResourceLifecycle = MessagingResourceLifecycle.External)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG023");
        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG018");
        result.Generated.Should().Contain("FrozenDictionary");
        result.Generated.Should().Contain("GetDestinationFor<T>()");
        result.Generated.Should().Contain("GetWireProtocolFor<T>()");
        result.Generated.Should().Contain("GetLogicalNameFor<T>()");
        result.Generated.Should().Contain("DispatchFailedAsync");
        result.Generated.Should().Contain("processor.ExecuteAsync<global::Ark.Tools.MediatorFramework.MessagingFailed<global::PrintBook>>");
        result.Generated.Should().NotContain("isHandlerRegistered");
        result.Generated.Should().NotContain("MissingSecondLevelHandler");
        result.Generated.Should().NotContain("IFailed<global::PrintBook>");
        result.Generated.Should().NotContain("IMessagingFailedHandler");
        result.Generated.Should().Contain("private static string GetProcessorIdentity(global::System.Type contractType)");
        result.Generated.Should().Contain("private static string GetPublisherIdentity(global::System.Type contractType)");
        result.Generated.Should().Contain("private static string GetDestination(global::System.Type contractType)");
        result.Generated.Should().Contain("private static global::Ark.Tools.MediatorFramework.SerializationProtocol GetWireProtocol(global::System.Type contractType)");
        result.Generated.Should().Contain("private static string GetLogicalName(global::System.Type contractType)");
        result.Generated.Should().Contain("CreateOptions()");
        result.Generated.Should().Contain("MaximumDecompressedPayloadBytes = 456");
        result.Generated.Should().Contain("DataBusMaximumAttachmentBytes = 987");
        result.Generated.Should().Contain("MaximumSchedulingDelay = global::System.TimeSpan.FromSeconds(3600)");
        result.Generated.Should().Contain("ResourceLifecycle = (global::Ark.Tools.MediatorFramework.MessagingResourceLifecycle)1");
        result.Generated.Should().Contain("IMessagingContractRegistry Registry");
        result.Generated.Should().Contain("MessagingParticipantDescriptor CreateDescriptor");
        result.Generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.ICommandHandler<global::PrintBook>)");
        result.Generated.Should().Contain("IMessagingContractRegistry");
        result.Generated.Should().NotContain("CreateRegistry()");
        result.Generated.Should().Contain("public const string Identity");
        result.Generated.Should().Contain("Compression = global::Ark.Tools.MediatorFramework.CompressionAlgorithm.Gzip");
        result.Generated.Should().Contain("CompressionMinimumSizeBytes = 1024");
        result.Generated.Should().Contain("books.print_completed");
        result.Generated.Should().NotContain("Type.GetType");
        result.Generated.Should().NotContain("Activator.");
        result.Generated.Should().NotContain("MakeGenericType");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorCompilesParticipantProcessingCommandAndRequest()
    {
        var (driver, compilation) = _runGeneratorDriver<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.print_book")]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [Message(Name = "books.review_book")]
            public sealed class ReviewBook : IRequest<ReviewBook, string> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook), typeof(ReviewBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json,
                Retry = typeof(BookRetryPolicy))]
            public sealed partial class BookParticipant { }
            public sealed class BookRetryPolicy : IMessagingRetryPolicy
            {
                public int MaximumDeliveryCount => 2;
                public bool SecondLevelRetriesEnabled => true;
                public System.TimeSpan MaximumHandlerDuration => System.TimeSpan.FromMinutes(1);
                public System.TimeSpan RetryDelay => System.TimeSpan.Zero;
            }
            [MessagingNetwork(
                Members = new[] { typeof(BookParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """,
            []);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var generated = string.Join(
            Environment.NewLine,
            driver.GetRunResult().Results
                .SelectMany(static result => result.GeneratedSources)
                .Select(static source => source.SourceText.ToString()));

        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        generated.Should().Contain(
            "await requestProcessor.ExecuteAsync<global::ReviewBook, string>(message, ctk).ConfigureAwait(false);");
        generated.Should().Contain("await processor.ExecuteAsync<global::PrintBook>(message, ctk).ConfigureAwait(false);");
        generated.Should().Contain("typeof(global::Ark.Tools.Solid.IRequestHandler<global::ReviewBook, string>)");
        generated.Should().Contain(
            "typeof(global::Ark.Tools.Solid.ICommandHandler<global::Ark.Tools.MediatorFramework.MessagingFailed<global::ReviewBook>>)");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorEmitsSubscribedAndKnownNetworkTopicsInDescriptor()
    {
        var (driver, compilation) = _runGeneratorDriver<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Event(Name = "books.printed")]
            public sealed class BookPrinted : ICommand<BookPrinted> { }
            [Event(Name = "books.archived")]
            public sealed class BookArchived : ICommand<BookArchived> { }
            [MessagingParticipant(
                Identity = "printer",
                Publishes = new[] { typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrinterParticipant { }
            [MessagingParticipant(
                Identity = "archiver",
                Publishes = new[] { typeof(BookArchived) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class ArchiverParticipant { }
            [MessagingParticipant(
                Identity = "notifier",
                Subscribes = new[] { typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class NotifierParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrinterParticipant), typeof(NotifierParticipant), typeof(ArchiverParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """,
            []);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generatedCompilation, out _);
        var notifier = driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .Single(static source => source.HintName.StartsWith("NotifierParticipant_", StringComparison.Ordinal))
            .SourceText.ToString();

        generatedCompilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        notifier.Should().Contain(
            "new global::Ark.Tools.MediatorFramework.Messaging.MessagingTopicResource(\"printer-books.printed\", \"printer\"),");
        notifier.Should().Contain(
            """
                        new string[]
                        {
                            "archiver-books.archived",
                            "printer-books.printed",
                        });
            """.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsRequestSubscription()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.review_book")]
            public sealed class ReviewBook : IRequest<ReviewBook, string> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(ReviewBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingParticipant(
                Subscribes = new[] { typeof(ReviewBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class SubscribingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant), typeof(SubscribingParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG018");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsRequestEvent()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Event(Name = "books.review_completed")]
            public sealed class ReviewCompleted : IRequest<ReviewCompleted, string> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(ReviewCompleted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant) },
                Requires = MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMSG018"
            && diagnostic.GetMessage().Contains("must implement ICommand<TSelf> (requests and queries cannot be events)"));
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsPublishedNonCommandWithoutEventAttribute()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.lookup_book")]
            public sealed class LookupBook : IQuery<string> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(LookupBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant) },
                Requires = MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG018");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsUndispatchableProcessedContract()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.lookup_book")]
            public sealed class LookupBook : IQuery<string> { }
            [MessagingParticipant(
                Processes = new[] { typeof(LookupBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class LookupParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(LookupParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """;
        var result = _runGeneratorResult<MessagingNetworkGenerator>(source);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG027").Subject;
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be("LookupParticipant");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsDuplicateParticipantContracts()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message(Name = "books.print_book")]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [Event(Name = "books.book_printed")]
            public sealed class BookPrinted : ICommand<BookPrinted> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook), typeof(PrintBook) },
                Publishes = new[] { typeof(BookPrinted), typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrintingParticipant { }
            [MessagingParticipant(
                Subscribes = new[] { typeof(BookPrinted), typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class AuditParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant), typeof(AuditParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """;
        var result = _runGeneratorResult<MessagingNetworkGenerator>(source);

        var diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMSG028").ToArray();
        diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)).Should().BeEquivalentTo(
            "Participant 'printing' lists 'PrintBook' more than once in Processes",
            "Participant 'printing' lists 'BookPrinted' more than once in Publishes",
            "Participant 'audit' lists 'BookPrinted' more than once in Subscribes");
        diagnostics.Select(static diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length))
            .Should().BeEquivalentTo("PrintingParticipant", "PrintingParticipant", "AuditParticipant");
        diagnostics.Should().OnlyContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG005" || diagnostic.Id == "ARKMSG006");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsMissingEffectiveMessagePackShape()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.MessagePack },
                DefaultSerializer = SerializationProtocol.MessagePack)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG025");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorAcceptsJsonRoutesWithoutNativeShape()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Json, SerializationProtocol.MessagePack },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id != "ARKMSG025" && diagnostic.Id != "ARKMSG026");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsLookalikeMessagePackAttribute()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            namespace Lookalike;
            public sealed class MessagePackObjectAttribute : System.Attribute { }
            [MessagePackObject]
            [Message]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.MessagePack },
                DefaultSerializer = SerializationProtocol.MessagePack)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG025");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsMissingEffectiveProtobufShape()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using ProtoBuf;
            [ProtoContract]
            [Message]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Protobuf },
                DefaultSerializer = SerializationProtocol.Protobuf)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMSG026"
            && diagnostic.GetMessage().Contains("PrintingParticipant")
            && diagnostic.GetMessage().Contains("Protobuf"));
    }

    [TestMethod]
    public void MessagingNetworkGeneratorAcceptsGoogleProtobufGeneratedShape()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using Google.Protobuf;
            [Message]
            public sealed class PrintBook : ICommand<PrintBook>, IMessage<PrintBook>
            {
                public static MessageParser<PrintBook> Parser { get; } = null!;
            }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Protobuf },
                DefaultSerializer = SerializationProtocol.Protobuf)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG026");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsEventSubscriberProtocolMismatch()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            using MessagePack;
            [MessagePackObject]
            [Event]
            public sealed class PrintCompleted : ICommand<PrintCompleted> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(PrintCompleted) },
                Serializers = new[] { SerializationProtocol.MessagePack },
                DefaultSerializer = SerializationProtocol.MessagePack)]
            public sealed partial class PrintingParticipant { }
            [MessagingParticipant(
                Subscribes = new[] { typeof(PrintCompleted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class NotificationParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant), typeof(NotificationParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMSG009"
            && diagnostic.GetMessage().Contains("notification")
            && diagnostic.GetMessage().Contains("MessagePack"));
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsQueryEventShape()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Event(Name = "books.print_query")]
            public sealed class PrintQuery : IQuery<PrintQuery> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(PrintQuery) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMSG018"
            && diagnostic.GetMessage().Contains("must implement ICommand<TSelf>"));
    }

    [TestMethod]
    public async Task ContractSolidKindAnalyzerRejectsContractsWithMultipleSolidKinds()
    {
        var diagnostics = await _runAnalyzerResult<ContractSolidKindAnalyzer>(
            """
            using Ark.Tools.Solid;
            public sealed class PrintBook : ICommand<PrintBook>, IQuery<PrintBook> { }
            """).ConfigureAwait(false);

        diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMF021"
            && diagnostic.GetMessage().Contains("can implement only one of IQuery, IRequest, or ICommand"));
    }

    [TestMethod]
    public async Task ContractSolidKindAnalyzerRejectsLegacyCommandCombinedWithRequest()
    {
        var diagnostics = await _runAnalyzerResult<ContractSolidKindAnalyzer>(
            """
            using Ark.Tools.Solid;
            public sealed class PrintBook : ICommand, IRequest<PrintBook, int> { }
            """).ConfigureAwait(false);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF021");
    }

    [TestMethod]
    public async Task ContractSolidKindAnalyzerAcceptsContractsWithOneSolidKind()
    {
        var diagnostics = await _runAnalyzerResult<ContractSolidKindAnalyzer>(
            """
            using Ark.Tools.Solid;
            public sealed class PrintBook : ICommand<PrintBook> { }
            public sealed class GetBook : IQuery<GetBook, int> { }
            """).ConfigureAwait(false);

        diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMF021");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorEmitsResolvedNetworkDefaults()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            [Message]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain(
            "MaximumDecompressedPayloadBytes = global::Ark.Tools.MediatorFramework.MessagingNetworkAttribute.DefaultMaximumDecompressedPayloadBytes");
        result.Generated.Should().Contain(
            "DataBusMaximumAttachmentBytes = global::Ark.Tools.MediatorFramework.MessagingNetworkAttribute.DefaultDataBusMaximumAttachmentBytes");
        result.Generated.Should().Contain(
            "MaximumSchedulingDelay = global::System.TimeSpan.FromSeconds(global::Ark.Tools.MediatorFramework.MessagingNetworkAttribute.DefaultMaximumSchedulingDelaySeconds)");
        result.Generated.Should().Contain(
            "ResourceLifecycle = (global::Ark.Tools.MediatorFramework.MessagingResourceLifecycle)global::Ark.Tools.MediatorFramework.MessagingResourceLifecycle.CreateIfMissing");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorEmitsStaticRegistryWithoutNetworkConstruction()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [Message]
            public sealed class PrintBook { }
            [MessagingParticipant(Processes = new[] { typeof(PrintBook) })]
            public sealed class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Generated.Should().Contain("public sealed partial class BookMessagingNetwork");
        result.Generated.Should().Contain("IMessagingContractRegistry Registry");
        result.Generated.Should().Contain("private sealed class GeneratedRegistry");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorEmitsAliasesAndTypedBinder()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            namespace Ark.Tools.MediatorFramework.Messaging
            {
                public interface IMessagingPayloadReader
                {
                    System.Threading.Tasks.Task<T> DeserializeAsync<T>(
                        System.Threading.CancellationToken ctk) where T : class;
                }
                public enum MessagingFailFastReason { UnknownContractName }
                public sealed class MessagingFailFastException : System.Exception
                {
                    public MessagingFailFastException(MessagingFailFastReason reason, string detail) { }
                }
            }
            [Message(Name = "books.print_book", FormerNames = new[] { "legacy_print_book" })]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Generated.Should().Contain("case \"books.print_book\":");
        result.Generated.Should().Contain("case \"legacy_print_book\":");
        result.Generated.Should().Contain(
            "await payload.DeserializeAsync<global::PrintBook>(ctk).ConfigureAwait(false)");
        result.Generated.Should().Contain("processor.ExecuteAsync<global::PrintBook>");
        result.Generated.Should().Contain("UnknownContractName");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorDiagnosesNonPartialDeclaringTypes()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant]
            public sealed class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG023");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorAcceptsNonStaticNetworks()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsReservedOutboxProcessorIdentity()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant(Identity = "outbox-processor")]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMSG015");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorWarnsOnVersionOnlyDefaultName()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public static class CreateBookReviewRequest
            {
                [Message]
                public sealed class V1 : ICommand<V1> { }
            }
            public static class DeleteBookReviewRequest
            {
                [Event(Name = "books.review_deleted")]
                public sealed class V1 : ICommand<V1> { }
            }
            [MessagingParticipant(
                Processes = new[] { typeof(CreateBookReviewRequest.V1), typeof(DeleteBookReviewRequest.V1) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class ReviewParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ReviewParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class ReviewNetwork { }
            """);

        var warnings = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMSG029").ToArray();
        warnings.Should().ContainSingle();
        warnings[0].Severity.Should().Be(DiagnosticSeverity.Warning);
        warnings[0].GetMessage().Should().Contain("CreateBookReviewRequest.V1").And.Contain("ark.v1").And.Contain("[Message(Name");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorWarnsOnVersionOnlyDefaultEventName()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public static class BookReviewDeleted
            {
                [Event]
                public sealed class V1 : ICommand<V1> { }
            }
            [MessagingParticipant(
                Processes = new[] { typeof(BookReviewDeleted.V1) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class ReviewParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ReviewParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class ReviewNetwork { }
            """);

        var warnings = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "ARKMSG029").ToArray();
        warnings.Should().ContainSingle();
        warnings[0].GetMessage().Should().Contain("BookReviewDeleted.V1").And.Contain("ark.v1").And.Contain("[Event(Name");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorDoesNotWarnWhenVersionedContractHasExplicitName()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public static class CreateBookReviewRequest
            {
                [Message(Name = "books.create_review")]
                public sealed class V1 : ICommand<V1> { }
            }
            public static class DeleteBookReviewRequest
            {
                [Event(Name = "books.review_deleted")]
                public sealed class V1 : ICommand<V1> { }
            }
            [MessagingParticipant(
                Processes = new[] { typeof(CreateBookReviewRequest.V1), typeof(DeleteBookReviewRequest.V1) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class ReviewParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ReviewParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class ReviewNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG029");
        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG020");
    }

    [TestMethod]
    public void MessagingNetworkGeneratorRejectsVersionOnlyDefaultNameCollision()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.Solid;
            public static class CreateBookReviewRequest
            {
                [Message]
                public sealed class V1 : ICommand<V1> { }
            }
            public static class DeleteBookReviewRequest
            {
                [Message]
                public sealed class V1 : ICommand<V1> { }
            }
            [MessagingParticipant(
                Processes = new[] { typeof(CreateBookReviewRequest.V1), typeof(DeleteBookReviewRequest.V1) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class ReviewParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ReviewParticipant) },
                Requires = MessagingCapabilities.SendReceive)]
            public sealed partial class ReviewNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic =>
            diagnostic.Id == "ARKMSG020" && diagnostic.GetMessage().Contains("ark.v1"));
        result.Diagnostics.Count(static diagnostic => diagnostic.Id == "ARKMSG029").Should().Be(2);
    }

    [TestMethod]
    public void MessagingNetworkGeneratorSupportsGlobalNamespaceDeclaringTypes()
    {
        var result = _runGeneratorResult<MessagingNetworkGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "ARKMSG023");
        result.Generated.Should().Contain("partial class PrintingParticipant");
        result.Generated.Should().Contain("sealed partial class BookMessagingNetwork");
        result.Generated.Should().Contain(
            "IMessagingNetwork<BookMessagingNetwork>");
        result.Generated.Should().Contain(
            "IMessagingParticipant<global::PrintingParticipant>");
        result.Generated.Should().NotContain("namespace <global namespace>;");
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorEmitsServiceBusTriggerAndManifest()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus,
                ConnectionConfigurationKey = "BookMessaging",
                ManagedIdentityConfigurationKey = "BookMessaging:ClientId",
                IncomingSteps = new[] { typeof(ZIncomingStep), typeof(AIncomingStep) })]
            [Event(Name = "books/printed")]
            public sealed class BookPrinted : IRequest<BookPrinted, string> { }
            [MessagingParticipant(
                Publishes = new[] { typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingParticipant(
                Subscribes = new[] { typeof(BookPrinted) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json,
                Retry = typeof(TestRetryPolicy))]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PublishingParticipant), typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
            public sealed partial class BookMessagingNetwork { }
            public sealed class ZIncomingStep { }
            public sealed class AIncomingStep { }
            public sealed class TestRetryPolicy : IMessagingRetryPolicy
            {
                public int MaximumDeliveryCount => 3;
                public bool SecondLevelRetriesEnabled => true;
                public System.TimeSpan MaximumHandlerDuration => System.TimeSpan.FromMinutes(2);
                public System.TimeSpan RetryDelay => System.TimeSpan.Zero;
            }
            """;

        var first = _runGeneratorResult<MessagingFunctionsGenerator>(source);
        var second = _runGeneratorResult<MessagingFunctionsGenerator>(source);

        first.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        first.Generated.Should().Be(second.Generated);
        first.Generated.Should().Contain("ServiceBusTrigger(");
        first.Generated.Should().Contain("AutoCompleteMessages = false");
        first.Generated.Should().Contain("ServiceBusMessageActions messageActions");
        first.Generated.Should().Contain("FunctionContext functionContext");
        first.Generated.Should().Contain(".DispatchAsync(message, messageActions, functionContext, cancellationToken)");
        first.Generated.Should().Contain("class ArkGeneratedMessagingFunctions");
        first.Generated.Should().Contain(
            "IMessagingFunctionsHost<ArkGeneratedMessagingFunctions>");
        first.Generated.Should().Contain("MessagingFunctionsManifest Manifest");
        first.Generated.Should().Contain("\"BookMessaging:ClientId\"");
        first.Generated.Should().Contain("MessagingResourceManifest(");
        first.Generated.Should().Contain("MessagingTopicResource(");
        first.Generated.Should().Contain("MessagingSubscriptionResource(");
        first.Generated.Should().Contain("\"publishing-books/printed\"");
        first.Generated.Should().Contain(
            "\"" + Ark.Tools.MediatorFramework.Messaging.ServiceBusMessagingTransport.ToNativeEntityName("publishing-books/printed") + "\"");
        first.Generated.Should().Contain("\"printing\"");
        first.Generated.Should().NotContain("\"printing-");
        first.Generated.IndexOf(
                "typeof(global::ZIncomingStep)",
                StringComparison.Ordinal)
            .Should().BeLessThan(first.Generated.IndexOf(
                "typeof(global::AIncomingStep)",
                StringComparison.Ordinal));
        first.Generated.Should().Contain("new global::TestRetryPolicy().MaximumDeliveryCount");
        first.Generated.Split("ServiceBusTrigger(", StringSplitOptions.None).Should().HaveCount(2);
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorPrefixesDigitStartingFunctionNames()
    {
        var result = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(Participant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [Event]
            public sealed class Message : ICommand { }
            [MessagingParticipant(
                Publishes = new[] { typeof(Message) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class Publisher { }
            [MessagingParticipant(
                Identity = "123",
                Subscribes = new[] { typeof(Message) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class Participant { }
            [MessagingNetwork(Members = new[] { typeof(Publisher), typeof(Participant) })]
            public sealed partial class Network { }
            """,
            []);

        result.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.Generated.Should().Contain("Task Messaging123(");
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorEmitsStorageQueueTriggerAndValidatesHostJson()
    {
        const string source =
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.StorageQueue,
                ConnectionConfigurationKey = "BookMessaging",
                StrictStorageQueueHostSettings = true)]
            [Message(Name = "books_print")]
            public sealed class PrintBook : ICommand<PrintBook> { }
            [MessagingParticipant(
                Processes = new[] { typeof(PrintBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json,
                Retry = typeof(TestRetryPolicy))]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(PrintingParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.ScheduledSend)]
            public sealed partial class BookMessagingNetwork { }
            public sealed class TestRetryPolicy : IMessagingRetryPolicy
            {
                public int MaximumDeliveryCount => 3;
                public bool SecondLevelRetriesEnabled => true;
                public System.TimeSpan MaximumHandlerDuration => System.TimeSpan.FromMinutes(2);
                public System.TimeSpan RetryDelay => System.TimeSpan.FromSeconds(30);
            }
            """;
        const string hostJson =
            """
            {
              "version": "2.0",
              "extensions": {
                "queues": {
                  "messageEncoding": "none",
                  "visibilityTimeout": "00:00:30",
                  "maxDequeueCount": 6
                }
              }
            }
            """;

        var first = _runGeneratorResult<MessagingFunctionsGenerator>(source, hostJson);
        var second = _runGeneratorResult<MessagingFunctionsGenerator>(source, hostJson);

        first.Diagnostics.Should().NotContain(static diagnostic =>
            diagnostic.Severity == DiagnosticSeverity.Error
            || diagnostic.Severity == DiagnosticSeverity.Warning);
        first.Generated.Should().Be(second.Generated);
        first.Generated.Should().Contain("QueueTrigger(");
        first.Generated.Should().Contain("Azure.Storage.Queues.Models.QueueMessage message");
        first.Generated.Should().Contain("MessagingQueueFunctionsDispatcher");
        first.Generated.Should().Contain(
            ".DispatchAsync(message, \"printing\", functionContext, cancellationToken)");
        first.Generated.Should().Contain("MessagingFunctionsTriggerBinding.StorageQueue");
        first.Generated.Should().Contain("new global::TestRetryPolicy().RetryDelay");
        first.Generated.Should().Contain("            true,");
        first.Generated.Should().Contain("MessagingResourceManifest(");

        var invalid = _runGeneratorResult<MessagingFunctionsGenerator>(
            source,
            """{"extensions":{"queues":{"messageEncoding":"base64"}}}""");
        invalid.Diagnostics.Select(static diagnostic => diagnostic.Id)
            .Should().Contain(["ARKMF041", "ARKMF042", "ARKMF043"]);
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorReportsNativeNameCollisions()
    {
        var result = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            using Ark.Tools.Solid;
            [assembly: MessagingFunctionsHost(
                typeof(PublishingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [Event(Name = "books")]
            public sealed class PrintedBook : IRequest<PrintedBook, string> { }
            [MessagingParticipant(
                Identity = "Publisher",
                Publishes = new[] { typeof(PrintedBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class PublishingParticipant { }
            [MessagingParticipant(
                Identity = "publisher",
                Publishes = new[] { typeof(PrintedBook) },
                Serializers = new[] { SerializationProtocol.Json },
                DefaultSerializer = SerializationProtocol.Json)]
            public sealed partial class OtherParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PublishingParticipant), typeof(OtherParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF046");
        result.Generated.Should().BeEmpty();
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorReportsSenderOnlyParticipant()
    {
        var result = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(SenderParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [MessagingParticipant]
            public sealed partial class SenderParticipant { }
            [MessagingNetwork(Members = new[] { typeof(SenderParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF037");
        result.Generated.Should().Contain("MessagingFunctionsManifest Manifest");
        result.Generated.Should().NotContain("ServiceBusTrigger(");
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorDiagnosesInvalidHostSelection()
    {
        var multipleHosts = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);
        var missingNetwork = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            """);
        var unsupported = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                (MessagingFunctionsTriggerBinding)99)]
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class BookMessagingNetwork { }
            """);

        multipleHosts.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF033");
        multipleHosts.Generated.Should().BeEmpty();
        missingNetwork.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF035");
        missingNetwork.Generated.Should().BeEmpty();
        unsupported.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF038");
        unsupported.Generated.Should().BeEmpty();
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorReportsParticipantInTwoSourceNetworks()
    {
        var result = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework;
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            [MessagingParticipant]
            public sealed partial class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class FirstNetwork { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed partial class SecondNetwork { }
            """);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF036");
        result.Generated.Should().BeEmpty();
    }

    [TestMethod]
    public void MessagingFunctionsGeneratorReportsParticipantInTwoReferencedNetworks()
    {
        var contracts = _createMetadataReference(
            "MessagingContracts",
            """
            using Ark.Tools.MediatorFramework;
            namespace MessagingContracts;
            [MessagingParticipant]
            public sealed class PrintingParticipant { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed class FirstNetwork { }
            [MessagingNetwork(Members = new[] { typeof(PrintingParticipant) })]
            public sealed class SecondNetwork { }
            """);

        var result = _runGeneratorResult<MessagingFunctionsGenerator>(
            """
            using Ark.Tools.MediatorFramework.AzureFunctions;
            [assembly: MessagingFunctionsHost(
                typeof(MessagingContracts.PrintingParticipant),
                MessagingFunctionsTriggerBinding.ServiceBus)]
            """,
            [],
            contracts);

        result.Diagnostics.Should().Contain(static diagnostic => diagnostic.Id == "ARKMF036");
        result.Generated.Should().BeEmpty();
    }

    private static (string Generated, ImmutableArray<Diagnostic> Diagnostics) _runApiSurfaceGeneratorResult(
        string source,
        string? baseline,
        bool enabled)
    {
        var references = _platformReferences
            .Concat(
            [
                MetadataReference.CreateFromFile(typeof(HttpEndpointAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(MessagingFunctionsHostAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(RebusMessageAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IRequest<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ProtoBuf.ProtoContractAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(MessagePack.MessagePackObjectAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Google.Protobuf.IMessage).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Core.EvolvableEnum<>).Assembly.Location),
            ]);
        var compilation = CSharpCompilation.Create(
            "ApiSurfaceTest",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        AdditionalText[] additionalTexts = baseline is null
            ? []
            : [new TestAdditionalText("ArkApiSurface.txt", baseline)];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new Ark.Tools.MediatorFramework.ApiSurface.ApiSurfaceGenerator().AsSourceGenerator()],
            additionalTexts: additionalTexts,
            optionsProvider: new TestAnalyzerConfigOptionsProvider(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["build_property.ArkApiSurfaceEnabled"] = enabled ? "true" : "false"
                }));

        driver = driver.RunGenerators(compilation);
        var result = driver.GetRunResult();
        return (
            string.Join(Environment.NewLine,
                result.Results.SelectMany(static r => r.GeneratedSources).Select(static s => s.SourceText.ToString())),
            result.Diagnostics);
    }

    private sealed class TestAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override Microsoft.CodeAnalysis.Text.SourceText? GetText(CancellationToken cancellationToken = default)
            => Microsoft.CodeAnalysis.Text.SourceText.From(content, System.Text.Encoding.UTF8);
    }

    private sealed class TestAnalyzerConfigOptionsProvider(IReadOnlyDictionary<string, string> globalOptions)
        : AnalyzerConfigOptionsProvider
    {
        private static readonly IReadOnlyDictionary<string, string> _empty = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly TestGlobalOptions _global = new(globalOptions);
        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new TestGlobalOptions(_empty);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new TestGlobalOptions(_empty);

        private sealed class TestGlobalOptions(IReadOnlyDictionary<string, string> opts) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
                => opts.TryGetValue(key, out value!);
        }
    }
}

internal readonly record struct RejectedValue(int Value);

internal sealed class RejectedMessage;

internal sealed partial class RejectingValueFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        => type == typeof(RejectedValue) ? new RejectingFormatter<TWriteBuffer, TReadBuffer>()
            : type == typeof(RejectedMessage) ? new RejectingMessageFormatter<TWriteBuffer, TReadBuffer>()
            : null;

    // Rejects in both directions, as a value object or third-party formatter would with its own exception type.
    private sealed class RejectingMessageFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, RejectedMessage>
        where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
        where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver)
        {
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, RejectedMessage value)
            => throw new FormatException("Rejected on write");

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref RejectedMessage value)
            => throw new FormatException("Rejected " + buffer.ReadInt32());
    }

    private sealed class RejectingFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, RejectedValue>
        where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
        where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver)
        {
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, RejectedValue value) => buffer.WriteInt32(value.Value);

        // Stands in for a value object or third-party formatter that rejects its input with its own exception type.
        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref RejectedValue value)
            => throw new FormatException("Rejected " + buffer.ReadInt32());
    }
}
