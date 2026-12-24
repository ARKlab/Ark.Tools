// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.ApiSurface;
using Ark.Tools.MediatorFramework.AzureFunctions.Generators;
using Ark.Tools.MediatorFramework.Generators;
using Ark.Tools.MediatorFramework.Messaging;

using AwesomeAssertions;

using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Tests the ordering key of a contract and the topology rules of an ordered participant.</summary>
[TestClass]
public sealed class MessagingOrderingKeyGeneratorTests
{
    private const string _prologue = """
        using System;
        using Ark.Tools.Compliance;
        using Ark.Tools.MediatorFramework;
        using Ark.Tools.Solid;

        """;

    private const string _retry = """
        public sealed class ThreeAttempts : IMessagingRetryPolicy
        {
            public int MaximumDeliveryCount => 3;
            public bool SecondLevelRetriesEnabled => false;
            public TimeSpan MaximumHandlerDuration => TimeSpan.FromMinutes(1);
            public TimeSpan RetryDelay => TimeSpan.Zero;
        }
        """;

    private const string _key = "[OrderingKey] public Guid OrderId { get; set; }";

    private static readonly IReadOnlyList<MetadataReference> _platformReferences =
    [
        .. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(static path => MetadataReference.CreateFromFile(path)),
    ];

    [TestMethod]
    [DataRow("string", "\"A b\"", "A b")]
    [DataRow("string", "null!", "")]
    [DataRow("Guid", "new Guid(\"5F0A2C1E-0000-0000-0000-0000000000AB\")", "5f0a2c1e-0000-0000-0000-0000000000ab")]
    [DataRow("int", "-1234567", "-1234567")]
    [DataRow("long", "1234567890123", "1234567890123")]
    [DataRow("OrderId", "new OrderId(-42)", "-42")]
    [DataRow("OrderCode", "new OrderCode(\"A\")", "A")]
    [DataRow("OrderCode", "null!", "")]
    [DataRow("OrderNumber", "null!", "")]
    public void RegistryReturnsTheKeyInTheInvariantCulture(string type, string value, string expected)
    {
        var registry = _registry(_topology($$"""[OrderingKey] public {{type}} @event { get; set; } = {{value}};""") + """
            [Vogen.ValueObject<long>]
            public readonly struct OrderId(long value) { public long Value => value; }
            [Vogen.ValueObject<string>]
            public sealed class OrderCode(string value) { public string Value => value; }
            [Vogen.ValueObject<Guid>]
            public sealed class OrderNumber(Guid value) { public Guid Value => value; }
            namespace Vogen { public sealed class ValueObjectAttribute<T> : Attribute; }
            """, out var assembly);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            var hostile = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            hostile.NumberFormat.NegativeSign = "minus";
            CultureInfo.CurrentCulture = hostile;

            _orderingKey(registry, assembly, "PlaceOrder").Should().Be(expected);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [TestMethod]
    public void RegistryKnowsWhichDestinationsAreOrdered()
    {
        var registry = _registry(_prologue + _retry + $$"""
            [Message] public sealed class PlaceOrder : ICommand<PlaceOrder> { {{_key}} }
            [Message] public sealed class PrintOrder : ICommand<PrintOrder> { {{_key}} }
            [Message] public sealed class CleanUp : ICommand<CleanUp> { }
            [Event] public sealed class OrderPlaced : ICommand<OrderPlaced> { {{_key}} }
            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Processes = new[] { typeof(PlaceOrder) }, Retry = typeof(ThreeAttempts), OrderedDelivery = true)]
            public sealed partial class OrdersParticipant { }
            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Processes = new[] { typeof(PrintOrder), typeof(CleanUp) }, Publishes = new[] { typeof(OrderPlaced) })]
            public sealed partial class PrintingParticipant { }
            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Subscribes = new[] { typeof(OrderPlaced) }, Retry = typeof(ThreeAttempts), OrderedDelivery = true)]
            public sealed partial class LedgerParticipant { }
            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Subscribes = new[] { typeof(OrderPlaced) })]
            public sealed partial class AuditParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(OrdersParticipant), typeof(PrintingParticipant), typeof(LedgerParticipant), typeof(AuditParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub | MessagingCapabilities.OrderedDelivery)]
            public sealed partial class OrdersNetwork { }
            """, out var assembly);

        _hasOrderedDestination(registry, assembly, "PlaceOrder").Should().BeTrue();
        _hasOrderedDestination(registry, assembly, "PrintOrder").Should().BeFalse("its processor does not ask for order");
        _hasOrderedDestination(registry, assembly, "OrderPlaced").Should().BeFalse("a topic is not an ordered queue");
        _orderingKey(registry, assembly, "PrintOrder").Should().Be(Guid.Empty.ToString("D"));
        _orderingKey(registry, assembly, "CleanUp").Should().BeNull();
        _descriptor(assembly, "OrdersParticipant").OrderedDelivery.Should().BeTrue();
        _descriptor(assembly, "LedgerParticipant").OrderedDelivery.Should().BeTrue();
        _descriptor(assembly, "AuditParticipant").OrderedDelivery.Should().BeFalse();
    }

    [TestMethod]
    [DataRow("[OrderingKey] public string A { get; set; } = \"\"; [OrderingKey] public string B { get; set; } = \"\";", "it declares several ordering keys: A, B")]
    [DataRow("[OrderingKey] public string Id { set { } }", "property 'Id' must be a public instance property with a public getter")]
    [DataRow("[OrderingKey] public DateTime Id { get; set; }", "property 'Id' must be a non-nullable string, Guid, int or long, or a value object over one of them")]
    [DataRow("[OrderingKey] public int? Id { get; set; }", "property 'Id' must be a non-nullable string, Guid, int or long, or a value object over one of them")]
    [DataRow("#nullable enable\n[OrderingKey] public string? Id { get; set; }\n#nullable restore", "property 'Id' must be a non-nullable string, Guid, int or long, or a value object over one of them")]
    [DataRow("[OrderingKey, PersonalData] public string Id { get; set; } = \"\";", "property 'Id' is classified with 'PersonalDataAttribute', and brokers and operators can read the key")]
    [DataRow("[OrderingKey, Secret] public string Id { get; set; } = \"\";", "property 'Id' is classified with 'SecretAttribute', and brokers and operators can read the key")]
    [DataRow("[OrderingKey] public CustomerName Id { get; set; }", "property 'Id' is a sensitive value object, and brokers and operators can read the key")]
    [DataRow("[OrderingKey] public string Id => \"\";", "property 'Id' has no public setter, so it must be marked with [Pseudonymous] or [NotPersonalData]")]
    [DataRow("[OrderingKey] public string Id { get; private set; } = \"\";", "property 'Id' has no public setter, so it must be marked with [Pseudonymous] or [NotPersonalData]")]
    public void InvalidKeyIsRejected(string member, string reason)
    {
        var diagnostic = _run(_topology(member) + """
            [SensitiveValueObject<string>] public readonly partial struct CustomerName { }
            """).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("ARKMSG032");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        _message(diagnostic).Should().Be($"The ordering key of contract 'PlaceOrder' is invalid: {reason}");
    }

    [TestMethod]
    [DataRow("[Message] public sealed record PlaceOrder([PersonalData] [property: OrderingKey] string Id) : ICommand<PlaceOrder>;")]
    [DataRow("[Message, PersonalData] public sealed class PlaceOrder : ICommand<PlaceOrder> { [OrderingKey] public string Id { get; set; } = \"\"; }")]
    [DataRow("""
        public interface IHasEmail { [PersonalData] string Id { get; } }
        [Message] public sealed class PlaceOrder : ICommand<PlaceOrder>, IHasEmail { [OrderingKey] public string Id { get; set; } = ""; }
        """)]
    [DataRow("""
        public abstract class Order { [PersonalData] public virtual string Id { get; set; } = ""; }
        [Message] public sealed class PlaceOrder : Order, ICommand<PlaceOrder> { [OrderingKey] public override string Id { get; set; } = ""; }
        """)]
    [DataRow("""
        public interface IHasEmail { [PersonalData] string Id { get; } }
        public abstract class Order : IHasEmail { public virtual string Id { get; set; } = ""; }
        [Message] public sealed class PlaceOrder : Order, ICommand<PlaceOrder> { [OrderingKey] public override string Id { get; set; } = ""; }
        """)]
    [DataRow("""
        public abstract class Entity { [OrderingKey] public string Id { get; set; } = ""; }
        [PersonalData] public abstract class Order : Entity { }
        [Message] public sealed class PlaceOrder : Order, ICommand<PlaceOrder> { }
        """)]
    [DataRow("""
        public abstract record Order([property: OrderingKey] string Id);
        [Message] public sealed record PlaceOrder([PersonalData] string Id) : Order(Id), ICommand<PlaceOrder>;
        """)]
    [DataRow("""
        [PersonalData] public abstract record Contact;
        [Vogen.ValueObject<string>] public sealed partial record Email : Contact { public string Value => ""; }
        [Message] public sealed class PlaceOrder : ICommand<PlaceOrder> { [OrderingKey] public Email Id { get; set; } = null!; }
        """)]
    public void ClassificationOutsideThePropertyIsRejected(string contract)
    {
        _run(_ordered(contract)).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG032")
            .Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain("PersonalDataAttribute");
    }

    [TestMethod]
    [DataRow("[OrderingKey, Pseudonymous] public string Id { get; set; } = \"\";")]
    [DataRow("[OrderingKey, Pseudonymous] public string Id => \"\";")]
    [DataRow("[OrderingKey, NotPersonalData(\"A product code\")] public string Id => \"\";")]
    [DataRow("[OrderingKey] public string Id { get; init; } = \"\";")]
    public void SafeKeyIsAccepted(string member)
    {
        _run(_topology(member)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("internal new string Id { get; set; } = \"hidden\";")]
    [DataRow("internal new string Id = \"hidden\";")]
    public void HiddenKeyIsReadFromItsOwnType(string member)
    {
        var registry = _registry(_ordered($$"""
            public abstract class Order { [OrderingKey] public string Id { get; set; } = "key"; }
            [Message] public sealed class PlaceOrder : Order, ICommand<PlaceOrder> { {{member}} }
            """), out var assembly);

        _orderingKey(registry, assembly, "PlaceOrder").Should().Be("key");
    }

    [TestMethod]
    public void ConstructorParameterOfAnotherTypeDoesNotClassifyTheKey()
    {
        _run(_ordered("""
            [Message] public sealed record PlaceOrder([property: OrderingKey] Guid Id) : ICommand<PlaceOrder>
            {
                public PlaceOrder([PersonalData] string Id) : this(Guid.Parse(Id)) { }
            }
            """)).Should().BeEmpty();
    }

    [TestMethod]
    public void MarkerOfAnInterfaceDoesNotApproveAComputedKey()
    {
        _run(_ordered("""
            public interface IKeyed { [Pseudonymous] string Id { get; } }
            [Message] public sealed class PlaceOrder : ICommand<PlaceOrder>, IKeyed { [OrderingKey] public string Id => ""; }
            """)).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG032");
    }

    [TestMethod]
    public void ComputedKeyOfAReferencedContractIsRejected()
    {
        var contracts = _compile("Contracts", _prologue + """
            [Message] public sealed class PlaceOrder : ICommand<PlaceOrder> { [OrderingKey] public string Id => ""; }
            """);

        _run(_ordered(string.Empty), contracts.ToMetadataReference())
            .Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG032");
        _run(_ordered(string.Empty), _image(contracts))
            .Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG032");
    }

    [TestMethod]
    public void OrderedParticipantNeedsAKeyOnEveryReceivedContract()
    {
        var diagnostics = _run(_topology("public Guid OrderId { get; set; }"));

        _message(diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG031").Subject).Should().Be(
            "Participant 'orders' asks for ordered delivery, but contract 'PlaceOrder' has no property marked with [OrderingKey]");
    }

    [TestMethod]
    public void OrderedParticipantNeedsTheCapability()
    {
        var source = _topology(_key).Replace(" | MessagingCapabilities.OrderedDelivery", string.Empty, StringComparison.Ordinal);

        _message(_run(source).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG011").Subject).Should().Be(
            "Participant 'orders' requires capability 'OrderedDelivery', but network 'OrdersNetwork' does not declare it");
    }

    [TestMethod]
    [DataRow("Retry = typeof(ThreeAttempts), ", "")]
    [DataRow("MaximumDeliveryCount => 3", "MaximumDeliveryCount => 1")]
    public void OrderedParticipantNeedsARetryPolicyWithTwoDeliveries(string policy, string changed)
    {
        var source = _topology(_key).Replace(policy, changed, StringComparison.Ordinal);

        _message(_run(source).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMSG017").Subject).Should().Be(
            "Retry policy for participant 'orders' must have MaximumDeliveryCount >= 2");
    }

    [TestMethod]
    public void UnreadablePolicyWithOneDeliveryFailsAtStartup()
    {
        // The generator cannot read a policy from another assembly, so the descriptor checks it.
        var policies = _compile("Policies", _prologue + _retry.Replace("=> 3", "=> 1", StringComparison.Ordinal));
        var source = _topology(_key).Replace(_retry, string.Empty, StringComparison.Ordinal);
        var image = _image(policies);
        _run(source, image).Should().BeEmpty();

        using var stream = new MemoryStream();
        policies.Emit(stream).Success.Should().BeTrue();
        stream.Position = 0;
        AssemblyLoadContext.Default.LoadFromStream(stream);
        var assembly = _load(source, image);

        FluentActions.Invoking(() => _descriptor(assembly, "OrdersParticipant"))
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<ArgumentOutOfRangeException>()
            .WithMessage("MaximumDeliveryCount must be at least 2 for a participant with ordered delivery.*");
    }

    [TestMethod]
    public void OrderedParticipantWithSeveralDestinationsIsInformed()
    {
        var diagnostic = _run(_prologue + _retry + $$"""
            [Message] public sealed class PlaceOrder : ICommand<PlaceOrder> { {{_key}} }
            [Event(Name = "order_shipped")] public sealed class OrderShipped : ICommand<OrderShipped> { {{_key}} }
            [Event(Name = "order_paid")] public sealed class OrderPaid : ICommand<OrderPaid> { {{_key}} }
            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Publishes = new[] { typeof(OrderShipped), typeof(OrderPaid) })]
            public sealed partial class ShopParticipant { }
            [MessagingParticipant(
                Serializers = new[] { SerializationProtocol.Json },
                Processes = new[] { typeof(PlaceOrder) }, Subscribes = new[] { typeof(OrderShipped), typeof(OrderPaid) },
                Retry = typeof(ThreeAttempts), OrderedDelivery = true)]
            public sealed partial class OrdersParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(OrdersParticipant), typeof(ShopParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub | MessagingCapabilities.OrderedDelivery)]
            public sealed partial class OrdersNetwork { }
            """).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("ARKMSG033");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Info);
        _message(diagnostic).Should().Be(
            "Participant 'orders' asks for ordered delivery, but these destinations have no common order: queue orders, topic shop-order_paid, topic shop-order_shipped");
    }

    [TestMethod]
    public void StorageQueueFunctionsHostRejectsAnOrderedParticipant()
    {
        var source = _functionsHost("StorageQueue");

        _message(_run<MessagingFunctionsGenerator>(source).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF061").Subject)
            .Should().Be("Participant 'OrdersParticipant' asks for ordered delivery, which the Storage Queue trigger does not support");
        _run<MessagingFunctionsGenerator>(source.Replace("OrderedDelivery = true", "OrderedDelivery = false", StringComparison.Ordinal))
            .Should().NotContain(static diagnostic => diagnostic.Id == "ARKMF061");
    }

    [TestMethod]
    public void OrderedFunctionsHostGetsASessionsTrigger()
    {
        var ordered = _functions(_functionsHost("ServiceBus"), """
            {
              // "functionTimeout": "00:01:00",
              "functionTimeout": "01:00:00", /* "maxConcurrentCallsPerSession": 4 */
              "extensions": {
                "serviceBus": { "maxAutoLockRenewalDuration": "00:20:00", "maxConcurrentCallsPerSession": 1 },
                "eventHubs": { "prefetchCount": 300 }
              },
              "concurrency": { "dynamicConcurrencyEnabled": false }
            }
            """);
        var unordered = _functions(_functionsHost("ServiceBus").Replace("OrderedDelivery = true", "OrderedDelivery = false", StringComparison.Ordinal), null);

        ordered.Diagnostics.Should().NotContain(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var expected = _generated(unordered)
            .Replace("            AutoCompleteMessages", "            IsSessionsEnabled = true,\n            AutoCompleteMessages", StringComparison.Ordinal)
            .Replace(
                "ServiceBusMessageActions messageActions,\n",
                "ServiceBusMessageActions messageActions,\n        global::Microsoft.Azure.Functions.Worker.ServiceBusSessionMessageActions sessionActions,\n",
                StringComparison.Ordinal)
            .Replace("(message, messageActions, ", "(message, messageActions, sessionActions, ", StringComparison.Ordinal)
            .Replace("MessagingResourceLifecycle)0),", "MessagingResourceLifecycle)0) { OrderedDelivery = true },", StringComparison.Ordinal)
            .Replace(
                "            null);\n",
                "            null)\n        {\n            FunctionTimeout = global::System.TimeSpan.FromTicks(36000000000L),\n"
                + "            MaximumAutoLockRenewalDuration = global::System.TimeSpan.FromTicks(12000000000L),\n        };\n",
                StringComparison.Ordinal);
        // The runtime counts the attempts, so the native limit is high.
        const string count = "checked(new global::ThreeAttempts().MaximumDeliveryCount * (new global::ThreeAttempts().SecondLevelRetriesEnabled ? 2 : 1)),\n";
        expected.Should().Contain(count);
        expected = expected.Replace(count, "1000,\n", StringComparison.Ordinal);
        _generated(ordered).Should().Be(expected);
    }

    [TestMethod]
    [DataRow(null, "ARKMF062", "Add host.json to AdditionalFiles, because participant 'OrdersParticipant' asks for ordered delivery")]
    [DataRow("""{"extensions":{"serviceBus":{"maxConcurrentCallsPerSession":2}}}""", "ARKMF063", "Set 'maxConcurrentCallsPerSession' in host.json to 1, because participant 'OrdersParticipant' asks for ordered delivery")]
    [DataRow("""{"extensions":{"serviceBus":{"clientRetryOptions":{"maxRetries":3},"prefetchCount":10}}}""", "ARKMF063", "Set 'prefetchCount' in host.json to 0, because participant 'OrdersParticipant' asks for ordered delivery")]
    [DataRow("""{"concurrency":{"DynamicConcurrencyEnabled":true}}""", "ARKMF063", "Set 'dynamicConcurrencyEnabled' in host.json to false, because participant 'OrdersParticipant' asks for ordered delivery")]
    [DataRow("""{"functionTimeout":"soon"}""", "ARKMF063", "Set 'functionTimeout' in host.json to a time such as 00:30:00, because participant 'OrdersParticipant' asks for ordered delivery")]
    public void OrderedFunctionsHostRejectsHostSettings(string? hostJson, string id, string message)
    {
        var diagnostic = _functions(_functionsHost("ServiceBus"), hostJson).Diagnostics
            .Should().ContainSingle(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Subject;

        diagnostic.Id.Should().Be(id);
        _message(diagnostic).Should().Be(message);
        _functions(_functionsHost("ServiceBus").Replace("OrderedDelivery = true", "OrderedDelivery = false", StringComparison.Ordinal), hostJson)
            .Diagnostics.Should().NotContain(diagnostic => diagnostic.Id == id);
    }

    [TestMethod]
    public void RebusHostRejectsANetworkWithOrderedDelivery()
    {
        var source = _topology(_key) + """
            [Ark.Tools.MediatorFramework.Rebus.ArkRebusHost(typeof(OrdersParticipant))]
            public sealed partial class OrdersRebusHost;
            """;

        _message(_run<ArkRebusEndpointGenerator>(source).Should().ContainSingle(static diagnostic => diagnostic.Id == "ARKMF057").Subject)
            .Should().Contain("requires ordered delivery, which Rebus does not support");
        _run<ArkRebusEndpointGenerator>(source.Replace(" | MessagingCapabilities.OrderedDelivery", string.Empty, StringComparison.Ordinal))
            .Should().NotContain(static diagnostic => diagnostic.Id == "ARKMF057");
    }

    [TestMethod]
    public void ApiSurfaceRecordsTheOrderingDeclarations()
    {
        var snapshot = _surface(_topology(_key), null, out _);

        snapshot.Should().Contain("  ordering-key: OrderId\nEND");
        snapshot.Should().Contain("  ordered: true\nEND");
        snapshot.Should().Contain("    - ordered_delivery\n");
        _surface(_topology(_key), snapshot, out var unchanged);
        unchanged.Should().BeEmpty();

        // The fields are optional, so a snapshot without them is valid and only shows the difference.
        var before = snapshot
            .Replace("  ordering-key: OrderId\n", string.Empty, StringComparison.Ordinal)
            .Replace("  ordered: true\n", string.Empty, StringComparison.Ordinal);
        _surface(_topology("public Guid OrderId { get; set; }").Replace("OrderedDelivery = true", "OrderedDelivery = false", StringComparison.Ordinal), before, out var valid);
        valid.Should().BeEmpty();
        _surface(_topology(_key), before, out var drift);
        drift.Select(_message).Should().Contain(static message => message.Contains("ordering-key", StringComparison.Ordinal))
            .And.Contain(static message => message.Contains("ordered", StringComparison.Ordinal));
        _surface(_topology(_key), snapshot.Replace("ordered: true", "ordered: false", StringComparison.Ordinal), out var malformed);
        malformed.Should().NotBeEmpty();
    }

    [TestMethod]
    public void OverrideKeepsTheKeyOfItsBase()
    {
        const string contract = """
            public abstract class Order { [OrderingKey] public abstract Guid OrderId { get; set; } }
            [Message] public sealed class PlaceOrder : Order, ICommand<PlaceOrder> { public override Guid OrderId { get; set; } }
            """;

        _run(_ordered(contract)).Should().BeEmpty();
        _surface(_ordered(contract), null, out _).Should().Contain("  ordering-key: OrderId\nEND");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TopicOfAKeyedEventIsOrderedWhenTheNetworkRequiresIt(bool required)
    {
        var source = "using Ark.Tools.MediatorFramework.AzureFunctions;\n" + _prologue + $$"""
            // host
            [Event(Name = "keyed")] public sealed class OrderPlaced : ICommand<OrderPlaced> { {{_key}} }
            [Event(Name = "plain")] public sealed class ShopOpened : ICommand<ShopOpened> { }
            [MessagingParticipant(Identity = "shop", Serializers = new[] { SerializationProtocol.Json }, Publishes = new[] { typeof(OrderPlaced), typeof(ShopOpened) })]
            public sealed partial class ShopParticipant { }
            [MessagingParticipant(Identity = "audit", Serializers = new[] { SerializationProtocol.Json }, Subscribes = new[] { typeof(OrderPlaced), typeof(ShopOpened) })]
            public sealed partial class AuditParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(ShopParticipant), typeof(AuditParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub{{(required ? " | MessagingCapabilities.OrderedDelivery" : "")}})]
            public sealed partial class OrdersNetwork { }
            """;
        var assembly = _load(source);
        var functions = CSharpGeneratorDriver.Create(new MessagingFunctionsGenerator())
            .RunGenerators(_compile("Ordering", source.Replace(
                "// host",
                "[assembly: MessagingFunctionsHost(typeof(AuditParticipant), MessagingFunctionsTriggerBinding.ServiceBus, ConnectionConfigurationKey = \"Orders\")]",
                StringComparison.Ordinal)))
            .GetRunResult();

        foreach (var topics in new[] { _descriptor(assembly, "ShopParticipant").PublishedTopics, _descriptor(assembly, "AuditParticipant").SubscribedTopics })
        {
            topics.Single(static topic => topic.Name == "shop-keyed").Ordered.Should().Be(required);
            topics.Single(static topic => topic.Name == "shop-plain").Ordered.Should().BeFalse();
        }

        var manifest = string.Join("\n", functions.GeneratedTrees.Select(static tree => tree.ToString())).Split("MessagingTopicResource(")[1..];
        manifest.Should().HaveCount(2);
        manifest.Select(static topic => topic.Contains("Ordered = true", StringComparison.Ordinal)).Should().Equal(required, false);
    }

    private static string _functionsHost(string binding)
    {
        return "using Ark.Tools.MediatorFramework.AzureFunctions;\n" + _topology(_key).Replace(
            "// host",
            $"[assembly: MessagingFunctionsHost(typeof(OrdersParticipant), MessagingFunctionsTriggerBinding.{binding}, ConnectionConfigurationKey = \"Orders\")]",
            StringComparison.Ordinal);
    }

    private static GeneratorDriverRunResult _functions(string source, string? hostJson)
    {
        AdditionalText[] texts = hostJson is null ? [] : [new HostJson(hostJson)];
        return CSharpGeneratorDriver.Create(new MessagingFunctionsGenerator())
            .AddAdditionalTexts([.. texts])
            .RunGenerators(_compile("Ordering", source))
            .GetRunResult();
    }

    private static string _generated(GeneratorDriverRunResult result)
    {
        return result.GeneratedTrees.Should().ContainSingle().Subject.ToString().ReplaceLineEndings("\n");
    }

    private static string _topology(string member)
    {
        return _ordered("[Message] public sealed class PlaceOrder : ICommand<PlaceOrder> { " + member + "\n}");
    }

    private static string _ordered(string contract)
    {
        return _prologue + "// host\n" + contract + "\n" + _retry + """

            [MessagingParticipant(Serializers = new[] { SerializationProtocol.Json }, Processes = new[] { typeof(PlaceOrder) }, Retry = typeof(ThreeAttempts), OrderedDelivery = true)]
            public sealed partial class OrdersParticipant { }
            [MessagingNetwork(
                Members = new[] { typeof(OrdersParticipant) },
                Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery)]
            public sealed partial class OrdersNetwork { }

            """;
    }

    private static string _message(Diagnostic diagnostic)
    {
        return diagnostic.GetMessage(CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<Diagnostic> _run(string source, params MetadataReference[] references)
    {
        return _run<MessagingNetworkGenerator>(source, references);
    }

    private static IReadOnlyList<Diagnostic> _run<TGenerator>(string source, params MetadataReference[] references)
        where TGenerator : IIncrementalGenerator, new()
    {
        return [.. CSharpGeneratorDriver.Create(new TGenerator())
            .RunGenerators(_compile("Ordering", source, references))
            .GetRunResult().Diagnostics];
    }

    private static IMessagingContractRegistry _registry(string source, out Assembly assembly)
    {
        assembly = _load(source);
        return (IMessagingContractRegistry)assembly.GetType("OrdersNetwork")!.GetProperty("Registry")!.GetValue(null)!;
    }

    private static Assembly _load(string source, params MetadataReference[] references)
    {
        CSharpGeneratorDriver.Create(new MessagingNetworkGenerator())
            .RunGeneratorsAndUpdateCompilation(_compile("Ordering" + Guid.NewGuid().ToString("N"), source, references), out var compilation, out _);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        emit.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        stream.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(stream);
    }

    private static string? _orderingKey(IMessagingContractRegistry registry, Assembly assembly, string contract)
    {
        var type = assembly.GetType(contract)!;
        return (string?)typeof(IMessagingContractRegistry).GetMethod(nameof(IMessagingContractRegistry.GetOrderingKey))!
            .MakeGenericMethod(type).Invoke(registry, [Activator.CreateInstance(type)]);
    }

    private static bool _hasOrderedDestination(IMessagingContractRegistry registry, Assembly assembly, string contract)
    {
        return (bool)typeof(IMessagingContractRegistry).GetMethod(nameof(IMessagingContractRegistry.HasOrderedDestination))!
            .MakeGenericMethod(assembly.GetType(contract)!).Invoke(registry, null)!;
    }

    private static MessagingParticipantDescriptor _descriptor(Assembly assembly, string participant)
    {
        var network = assembly.GetType("OrdersNetwork")!;
        return (MessagingParticipantDescriptor)assembly.GetType(participant)!.GetMethod("CreateDescriptor")!.Invoke(
            null,
            [network.GetMethod("CreateOptions")!.Invoke(null, null), network.GetProperty("Registry")!.GetValue(null)])!;
    }

    private static string _surface(string source, string? baseline, out IReadOnlyList<Diagnostic> diagnostics)
    {
        var result = CSharpGeneratorDriver.Create(
                generators: [new ApiSurfaceGenerator().AsSourceGenerator()],
                additionalTexts: baseline is null ? [] : [new Snapshot(baseline)],
                optionsProvider: new EnabledOptions())
            .RunGenerators(_compile("Ordering", source))
            .GetRunResult();
        diagnostics = [.. result.Diagnostics.Where(_ => baseline is not null)];
        return string.Join("\n", result.GeneratedTrees.Select(static tree => tree.ToString()));
    }

    private static CSharpCompilation _compile(string name, string source, params MetadataReference[] references)
    {
        return CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            [.. _platformReferences, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static MetadataReference _image(CSharpCompilation compilation)
    {
        using var stream = new MemoryStream();
        compilation.Emit(stream).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private sealed class Snapshot(string content) : AdditionalText
    {
        public override string Path => "ArkApiSurface.txt";

        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default)
        {
            return Microsoft.CodeAnalysis.Text.SourceText.From(content, System.Text.Encoding.UTF8);
        }
    }

    private sealed class EnabledOptions : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options();

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            return GlobalOptions;
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            return GlobalOptions;
        }

        private sealed class Options : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
            {
                value = "true";
                return key == "build_property.ArkApiSurfaceEnabled";
            }
        }
    }

    private sealed class HostJson(string content) : AdditionalText
    {
        public override string Path => "host.json";

        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default)
        {
            return Microsoft.CodeAnalysis.Text.SourceText.From(content);
        }
    }
}
