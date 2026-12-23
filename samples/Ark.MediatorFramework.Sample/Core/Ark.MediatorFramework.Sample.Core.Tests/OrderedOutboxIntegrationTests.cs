// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.Concurrent;

using Ark.MediatorFramework.Sample.Core.Tests.Hooks;
using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Outbox;
using Ark.Tools.Outbox.SqlServer;

using AwesomeAssertions;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Ark.MediatorFramework.Sample.Core.Tests;

/// <summary>Verifies on SQL Server that one outbox processor of an ordered network sends at a time.</summary>
[TestClass]
[TestCategory("integration")]
public sealed class OrderedOutboxIntegrationTests
{
    [TestInitialize]
    public async Task ResetDatabase()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("ARK_SAMPLE_INMEMORY_TESTS"), "1", StringComparison.Ordinal))
            Assert.Inconclusive("The SQL integration profile is disabled.");
        await DatabaseHooks.ResetDatabaseAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OrderedProcessorsSendInRowOrderAndTakeOver(bool stopFirst)
    {
        var factory = _factory();
        await _seedAsync(factory, Enumerable.Range(0, 500).Select(static number => _message(number, "key-" + number % 5))).ConfigureAwait(false);
        var transport = new RecordingTransport();
        await using var first = await _startAsync<OrderedNetwork>(factory, transport).ConfigureAwait(false);
        await using var second = await _startAsync<OrderedNetwork>(factory, transport).ConfigureAwait(false);

        if (stopFirst)
        {
            await _untilAsync(() => transport._sent.Count >= 100).ConfigureAwait(false);
            await first.GetRequiredService<MessagingOutboxProcessor>().StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await _untilAsync(() => transport._sent.Contains(499)).ConfigureAwait(false);

        // A stopped processor rolls its batch back, so the other one sends the start of that batch again.
        transport._sent.Distinct().Should().Equal(Enumerable.Range(0, 500));
        if (!stopFirst)
            transport._sent.Should().HaveCount(500);
    }

    [TestMethod]
    public async Task ExclusivePeekReturnsNothingWhileAnotherProcessorHasTheLock()
    {
        var factory = _factory();
        await _seedAsync(factory, [_message(0, "a"), _message(1, "b")]).ConfigureAwait(false);
        var active = await factory.CreateAsync().ConfigureAwait(false);
        await using (var _ = active.ConfigureAwait(false))
        {
            (await _peekAsync(active).ConfigureAwait(false)).Should().Equal(0);
            var waiting = await factory.CreateAsync().ConfigureAwait(false);
            await using var __waiting = waiting.ConfigureAwait(false);
            (await _peekAsync(waiting).ConfigureAwait(false)).Should().BeEmpty();
        }

        var next = await factory.CreateAsync().ConfigureAwait(false);
        await using var __next = next.ConfigureAwait(false);
        (await _peekAsync(next).ConfigureAwait(false)).Should().Equal(0);
    }

    [TestMethod]
    public async Task ExclusivePeekFailsWhenTheOutboxTableDoesNotExist()
    {
        var connection = new SqlConnection(DatabaseHooks.ConnectionString);
        await using var __connection = connection.ConfigureAwait(false);
        await connection.OpenAsync().ConfigureAwait(false);
        var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
        var context = new MissingTableContext(transaction);
        await using var __context = context.ConfigureAwait(false);

        var act = async () => await context.PeekLockMessagesExclusiveAsync().ConfigureAwait(false);

        await act.Should().ThrowAsync<SqlException>().WithMessage("*outbox table does not exist*").ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ProcessorWithoutTheLockSendsNoKeyedMessageAndDoesNotBreakTheOrder()
    {
        var factory = _factory();
        await _seedAsync(factory, Enumerable.Range(0, 50).Select(static number => _message(number, number == 0 ? null : "key"))).ConfigureAwait(false);
        var unorderedTransport = new RecordingTransport();
        var orderedTransport = new RecordingTransport();
        await using var unordered = await _startAsync<UnorderedNetwork>(factory, unorderedTransport).ConfigureAwait(false);
        await using var ordered = await _startAsync<OrderedNetwork>(factory, orderedTransport).ConfigureAwait(false);

        await _untilAsync(() => orderedTransport._sent.Count == 50).ConfigureAwait(false);

        orderedTransport._sent.Should().Equal(Enumerable.Range(0, 50));
        unorderedTransport._sent.Should().BeEmpty();
    }

    [TestMethod]
    public async Task OpenTransactionWithTheOldestMessageDelaysTheNewerOnes()
    {
        var factory = _factory();
        var open = await factory.CreateAsync().ConfigureAwait(false);
        await using var __open = open.ConfigureAwait(false);
        await open.SendAsync([_message(0, "key")]).ConfigureAwait(false);
        await _seedAsync(factory, [_message(1, "key")]).ConfigureAwait(false);
        var transport = new RecordingTransport();
        await using var processor = await _startAsync<OrderedNetwork>(factory, transport).ConfigureAwait(false);

        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        transport._sent.Should().BeEmpty();
        await open.CommitAsync().ConfigureAwait(false);
        await _untilAsync(() => transport._sent.Count == 2).ConfigureAwait(false);

        transport._sent.Should().Equal(0, 1);
    }

    [TestMethod]
    public async Task ProcessorsOfANetworkWithoutOrderShareTheWork()
    {
        var factory = _factory();
        await _seedAsync(factory, Enumerable.Range(0, 100).Select(static number => _message(number, null))).ConfigureAwait(false);
        using var bothSend = new CountdownEvent(2);
        var firstTransport = new RecordingTransport(bothSend);
        var secondTransport = new RecordingTransport(bothSend);
        await using var first = await _startAsync<UnorderedNetwork>(factory, firstTransport).ConfigureAwait(false);
        await using var second = await _startAsync<UnorderedNetwork>(factory, secondTransport).ConfigureAwait(false);

        await _untilAsync(() => firstTransport._sent.Count + secondTransport._sent.Count == 100).ConfigureAwait(false);

        firstTransport._sent.Concat(secondTransport._sent).Should().BeEquivalentTo(Enumerable.Range(0, 100));
        bothSend.IsSet.Should().BeTrue();
    }

    private static ISampleDataContextFactory _factory()
    {
        SampleDapperMappings.Register();
        return new SampleDataContextFactory(
            new Ark.Tools.Sql.SqlServer.SqlConnectionManager(),
            new SampleDataContextConfig(DatabaseHooks.ConnectionString));
    }

    private static async Task<ServiceProvider> _startAsync<TNetwork>(ISampleDataContextFactory factory, RecordingTransport transport)
        where TNetwork : class, IMessagingNetwork<TNetwork>
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMessagingTransport>(transport);
        services.AddArkMessagingOutboxProcessor<TNetwork>(factory);
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<MessagingOutboxProcessor>().StartAsync(CancellationToken.None).ConfigureAwait(false);
        return provider;
    }

    private static OutboxMessage _message(int number, string? key)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MessagingHeaders.OutboxDestinationKind] = "queue",
            [MessagingHeaders.OutboxDestination] = "processor",
        };
        if (key is not null)
            headers[MessagingHeaders.OrderingKey] = key;
        return new OutboxMessage { Headers = headers, Body = BitConverter.GetBytes(number) };
    }

    private static async Task _seedAsync(ISampleDataContextFactory factory, IEnumerable<OutboxMessage> messages)
    {
        var context = await factory.CreateAsync().ConfigureAwait(false);
        await using var __context = context.ConfigureAwait(false);
        await context.SendAsync(messages).ConfigureAwait(false);
        await context.CommitAsync().ConfigureAwait(false);
    }

    private static async Task<IEnumerable<int>> _peekAsync(ISampleDataContext context)
    {
        var messages = await ((IOutboxExclusiveContext)context).PeekLockMessagesExclusiveAsync(1).ConfigureAwait(false);
        return messages.Select(static message => BitConverter.ToInt32(message.Body));
    }

    private static async Task _untilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!condition())
            await Task.Delay(10, timeout.Token).ConfigureAwait(false);
    }

    private sealed class OrderedNetwork : IMessagingNetwork<OrderedNetwork>
    {
        public static IMessagingContractRegistry Registry => throw new NotSupportedException();

        public static MessagingNetworkOptions CreateOptions()
        {
            return new MessagingNetworkOptions(
                typeof(OrderedNetwork),
                new MessagingNetworkAttribute { Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery });
        }
    }

    private sealed class UnorderedNetwork : IMessagingNetwork<UnorderedNetwork>
    {
        public static IMessagingContractRegistry Registry => throw new NotSupportedException();

        public static MessagingNetworkOptions CreateOptions()
        {
            return new MessagingNetworkOptions(
                typeof(UnorderedNetwork),
                new MessagingNetworkAttribute { Requires = MessagingCapabilities.SendReceive });
        }
    }

    private sealed class MissingTableContext(System.Data.Common.DbTransaction transaction)
        : AbstractSqlAsyncContextWithOutbox<MissingTableContext>(transaction, new MissingTableConfig());

    private sealed class MissingTableConfig : IOutboxContextSqlConfig
    {
        public string TableName => "MissingOutbox";

        public string SchemaName => "dbo";
    }

    /// <summary>Records the number of each sent message.</summary>
    /// <param name="firstSends">When set, the first send waits for the first send of the other transport.</param>
    private sealed class RecordingTransport(CountdownEvent? firstSends = null) : IMessagingTransport
    {
        private int _started;

        internal ConcurrentQueue<int> _sent { get; } = new();

        public MessagingCapabilities Capabilities => MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery;

        public long MaximumPayloadBytes => long.MaxValue;

        public long MeasureNativeHeaders(IReadOnlyDictionary<string, string> headers)
        {
            return 0;
        }

        public async Task SendAsync(
            string queue,
            IReadOnlyDictionary<string, string> headers,
            ReadOnlySequence<byte> payload,
            DateTimeOffset? dueTime,
            CancellationToken ctk)
        {
            if (firstSends is not null && Interlocked.Exchange(ref _started, 1) == 0)
            {
                firstSends.Signal();
                await _untilAsync(() => firstSends.IsSet).ConfigureAwait(false);
            }

            await Task.Delay(1, ctk).ConfigureAwait(false);
            _sent.Enqueue(BitConverter.ToInt32(payload.ToArray()));
        }

        public Task PublishAsync(
            string topic,
            IReadOnlyDictionary<string, string> headers,
            ReadOnlySequence<byte> payload,
            CancellationToken ctk)
        {
            throw new NotSupportedException();
        }
    }
}
