// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Text.Json.Serialization;

using Ark.Tools.MediatorFramework;
using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using BenchmarkDotNet.Attributes;

namespace Ark.Tools.Benchmarks;

/// <summary>Measures the cost of one <see cref="IBus"/> send up to the transport, on a network without ordered delivery.</summary>
[MemoryDiagnoser]
public partial class MessagingSendBenchmarks
{
    private readonly SendMessage _message = new() { Value = "value" };
    private IBus _bus = null!;

    /// <summary>Creates the bus over a transport that accepts and drops each message.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var network = new MessagingNetworkOptions(
            typeof(MessagingSendBenchmarks),
            new MessagingNetworkAttribute { Requires = MessagingCapabilities.SendReceive });
        _bus = new MessagingBus(
            new DroppingTransport(),
            network,
            new Registry(network.NetworkIdentity),
            new MessagingCodecRegistry([new JsonMessagingCodec(SendJsonContext.Default.Options)]),
            new MessagingPayloadSender(new InMemoryMessagingDataBus(), network, CompressionAlgorithm.None, 0),
            "sender");
    }

    /// <summary>Sends one message of a contract without an ordering key.</summary>
    /// <returns>A task that completes when the transport accepted the message.</returns>
    [Benchmark]
    public async Task Send()
    {
        await _bus.Send(_message).ConfigureAwait(false);
    }

    private sealed record SendMessage : ICommand<SendMessage>
    {
        public string Value { get; init; } = string.Empty;
    }

    [JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
    [JsonSerializable(typeof(SendMessage))]
    private sealed partial class SendJsonContext : JsonSerializerContext;

    private sealed class DroppingTransport : IMessagingTransport
    {
        public MessagingCapabilities Capabilities => MessagingCapabilities.SendReceive;

        public long MaximumPayloadBytes => InMemoryMessagingTransport.DefaultMaximumPayloadSizeBytes;

        public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers) => 0;

        public Task SendAsync(string queue, IReadOnlyDictionary<string, string> headers, ReadOnlySequence<byte> payload, DateTimeOffset? dueTime, CancellationToken ctk) => Task.CompletedTask;

        public Task PublishAsync(string topic, IReadOnlyDictionary<string, string> headers, ReadOnlySequence<byte> payload, CancellationToken ctk) => Task.CompletedTask;
    }

    private sealed class Registry(string networkIdentity) : IMessagingContractRegistry
    {
        public string NetworkIdentity { get; } = networkIdentity;

        public string GetDestination<T>() where T : class => "queue";

        public string GetProcessorIdentity<T>() where T : class => "queue";

        public string GetPublisherIdentity<T>() where T : class => "sender";

        public SerializationProtocol GetWireProtocol<T>() where T : class => SerializationProtocol.Json;

        public string GetLogicalName<T>() where T : class => "benchmarks.send";
    }
}
