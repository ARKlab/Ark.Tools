// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.MediatorFramework.Messaging.Analyzers;

using AwesomeAssertions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ark.Tools.MediatorFramework.Tests;

[TestClass]
public sealed class MessagingTransportCapabilityAnalyzerTests
{
    private const string _network = """
        using System;
        using Ark.Tools.MediatorFramework;
        using Ark.Tools.MediatorFramework.Messaging;

        [MessagingNetwork(Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
        public sealed class EventNetwork : IMessagingNetwork<EventNetwork>
        {
            public static MessagingNetworkOptions CreateOptions() => throw new NotSupportedException();
            public static IMessagingContractRegistry Registry => throw new NotSupportedException();
        }

        [MessagingNetwork(Requires = MessagingCapabilities.SendReceive)]
        public sealed class QueueNetwork : IMessagingNetwork<QueueNetwork>
        {
            public static MessagingNetworkOptions CreateOptions() => throw new NotSupportedException();
            public static IMessagingContractRegistry Registry => throw new NotSupportedException();
        }

        public sealed class Publisher : IMessagingParticipant<Publisher>
        {
            public static MessagingParticipantDescriptor CreateDescriptor(
                MessagingNetworkOptions network,
                IMessagingContractRegistry registry) => throw new NotSupportedException();
        }
        """;

    private const string _generic = "services.ConfigureArkMessaging<EventNetwork>(m => m.Producer<Publisher>(p => p{0}));";

    private const string _metadata =
        "services.ConfigureArkMessaging(EventNetwork.CreateOptions(), EventNetwork.Registry, m => m.Producer<Publisher>(p => {{ p{0}; }}));";

    [TestMethod]
    [DataRow(_generic, ".UseTransport(t => t.UseStorageQueue(queues))", "UseStorageQueue")]
    [DataRow(_metadata, ".UseTransport(t => t.UseStorageQueue(queues))", "UseStorageQueue")]
    [DataRow(_generic, ".UseTransport(t => t.Use(new StorageQueueMessagingTransport(queues)))", "StorageQueueMessagingTransport")]
    [DataRow(_generic, ".UseTransport(new StorageQueueMessagingTransport(queues))", "StorageQueueMessagingTransport")]
    public async Task MissingCapabilityIsReportedOnTheSelection(string composition, string selection, string transport)
    {
        var diagnostics = await _analyzeAsync(composition, selection).ConfigureAwait(false);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ARKMSG030");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            $"Network 'EventNetwork' requires capability 'PubSub', but transport '{transport}' does not support it");
        diagnostic.Location.SourceTree!.ToString().Substring(
            diagnostic.Location.SourceSpan.Start,
            diagnostic.Location.SourceSpan.Length).Should().StartWith("Use");
    }

    [TestMethod]
    [DataRow(_generic, ".UseTransport(t => t.UseServiceBus(bus))")]
    [DataRow(_generic, ".UseTransport(t => t.UseInMemory())")]
    [DataRow(_generic, ".UseInMemoryTransport()")]
    [DataRow(_metadata, ".UseTransport(new InMemoryMessagingTransport())")]
    public async Task SupportedTransportIsAccepted(string composition, string selection)
    {
        (await _analyzeAsync(composition, selection).ConfigureAwait(false)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow(_generic, ".UseTransport(unknown)")]
    [DataRow(_generic, ".UseTransport(Wrap(new StorageQueueMessagingTransport(queues)))")]
    [DataRow("services.ConfigureArkMessaging(options, EventNetwork.Registry, m => m.Producer<Publisher>(p => p{0}));", ".UseTransport(t => t.UseStorageQueue(queues))")]
    [DataRow("Action<MessagingTransportBuilder> select = t => t{0};", ".UseStorageQueue(queues)")]
    public async Task UnknownTransportOrNetworkIsLeftToStartup(string composition, string selection)
    {
        (await _analyzeAsync(composition, selection).ConfigureAwait(false)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("Action<MessagingTransportBuilder> unused = t => t{0};")]
    [DataRow("void Unused(MessagingTransportBuilder t) => t{0};")]
    [DataRow("Ignore(t => t{0});")]
    [DataRow("Action unused = () => p.UseTransport(t => t{0});")]
    [DataRow("void Unused() => p.UseTransport(t => t{0});")]
    public async Task CallbackThatNoBuilderReceivesIsNotASelection(string callback)
    {
        var composition = "services.ConfigureArkMessaging<EventNetwork>(m => m.Producer<Publisher>(p => {{ "
            + callback
            + " p.UseInMemoryTransport(); }}));";

        (await _analyzeAsync(composition, ".UseStorageQueue(queues)").ConfigureAwait(false)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("QueueNetwork", "EventNetwork", 0)]
    [DataRow("EventNetwork", "QueueNetwork", 1)]
    public async Task CapturedBuilderSelectsForItsOwnNetwork(string outer, string inner, int expected)
    {
        var composition = $"services.ConfigureArkMessaging<{outer}>(m => m.Producer<Publisher>(captured => "
            + $"services.ConfigureArkMessaging<{inner}>(n => n.Producer<Publisher>(p => {{{{ p.UseInMemoryTransport(); captured{{0}}; }}}}))));";

        (await _analyzeAsync(composition, ".UseTransport(t => t.UseStorageQueue(queues))").ConfigureAwait(false))
            .Should().HaveCount(expected);
    }

    [TestMethod]
    public async Task NetworkFromAnotherAssemblyIsRead()
    {
        using var assembly = new MemoryStream();
        _compile("Networks", _network).Emit(assembly).Success.Should().BeTrue();
        assembly.Position = 0;

        var diagnostics = await _analyzeAsync(
            _generic,
            ".UseTransport(t => t.UseStorageQueue(queues))",
            MetadataReference.CreateFromStream(assembly)).ConfigureAwait(false);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG030");
    }

    [TestMethod]
    public async Task EveryTransportStatesItsRuntimeCapabilities()
    {
        await using var client = new Azure.Messaging.ServiceBus.ServiceBusClient(
            "localhost",
            new Azure.AzureNamedKeyCredential("name", "key"));
        await using var serviceBus = new ServiceBusMessagingTransport(client);
        IMessagingTransport[] transports =
        [
            new InMemoryMessagingTransport(),
            new StorageQueueMessagingTransport(new Azure.Storage.Queues.QueueServiceClient(new Uri("http://localhost/queues"))),
            serviceBus,
        ];
        transports.Select(static transport => transport.GetType()).Should().BeEquivalentTo(
            new[] { typeof(IMessagingTransport).Assembly, typeof(ServiceBusMessagingTransport).Assembly }
                .SelectMany(static assembly => assembly.GetExportedTypes())
                .Where(static type => type.IsClass && typeof(IMessagingTransport).IsAssignableFrom(type)));

        foreach (var transport in transports)
        {
            _stated(transport.GetType()).Should().Be(transport.Capabilities, "{0} states it", transport.GetType().Name);
        }

        _stated(typeof(MessagingTransportBuilder).GetMethod(nameof(MessagingTransportBuilder.UseInMemory))!)
            .Should().Be(_stated(typeof(InMemoryMessagingTransport)));
        _stated(typeof(MessagingModeBuilder<,>).GetMethod("UseInMemoryTransport")!)
            .Should().Be(_stated(typeof(InMemoryMessagingTransport)));
        _stated(typeof(AzureFluentMessagingCompositionExtensions).GetMethod("UseServiceBus")!)
            .Should().Be(_stated(typeof(ServiceBusMessagingTransport)));
        _stated(typeof(AzureFluentMessagingCompositionExtensions).GetMethod("UseStorageQueue")!)
            .Should().Be(_stated(typeof(StorageQueueMessagingTransport)));
    }

    private static MessagingCapabilities? _stated(System.Reflection.MemberInfo member)
    {
        return ((MessagingTransportCapabilitiesAttribute?)Attribute.GetCustomAttribute(
            member,
            typeof(MessagingTransportCapabilitiesAttribute)))?.Capabilities;
    }

    private static async Task<IReadOnlyList<Diagnostic>> _analyzeAsync(
        string composition,
        string selection,
        MetadataReference? network = null)
    {
        var host = $$"""
            using System;
            using Ark.Tools.MediatorFramework.Messaging;
            using Azure.Messaging.ServiceBus;
            using Azure.Storage.Queues;
            using Microsoft.Extensions.DependencyInjection;

            public static class Host
            {
                private static IMessagingTransport Wrap(IMessagingTransport inner) => inner;

                private static void Ignore(Action<MessagingTransportBuilder> _) { }

                public static void Compose(
                    IServiceCollection services,
                    MessagingNetworkOptions options,
                    IMessagingTransport unknown,
                    ServiceBusClient bus,
                    QueueServiceClient queues)
                {
                    {{string.Format(CultureInfo.InvariantCulture, composition, selection)}}
                }
            }
            """;
        var compilation = network is null
            ? _compile("Host", _network, host)
            : _compile("Host", host).AddReferences(network);
        compilation.GetDiagnostics().Should().NotContain(
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return await compilation
            .WithAnalyzers([new MessagingTransportCapabilityAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);
    }

    private static CSharpCompilation _compile(string name, params string[] sources)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(static path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(
            name,
            sources.Select(static source => CSharpSyntaxTree.ParseText(source)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
