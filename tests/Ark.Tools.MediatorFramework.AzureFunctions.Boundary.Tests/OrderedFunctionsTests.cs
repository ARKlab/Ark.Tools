// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Ark.Tools.Compliance;
using Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedFunctions;
using Ark.Tools.MediatorFramework.Messaging;

using AwesomeAssertions;

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

using Microsoft.Extensions.DependencyInjection;

namespace Ark.Tools.MediatorFramework.AzureFunctions.Boundary.Tests;

/// <summary>Runs an ordered participant in the real Functions host against the Service Bus emulator.</summary>
[TestClass]
[DoNotParallelize]
public sealed class OrderedFunctionsTests
{
    private const string _queue = "ordered-work";
    private const int _emulatorDeliveryLimit = 10;
    [InfrastructureSecret]
    private static readonly string _administrationConnection =
        Environment.GetEnvironmentVariable("ARK_SERVICEBUS_EMULATOR_CONNECTION_STRING") is { Length: > 0 } configured
            ? configured
            : "Endpoint=sb://localhost:5300;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    [InfrastructureSecret]
    private static readonly string _connection = _administrationConnection.Replace(":5300", string.Empty, StringComparison.Ordinal);

    private readonly string _log = Path.GetTempFileName();
    private readonly ServiceBusAdministrationClient _administration = new(_administrationConnection);
    private FunctionHost? _host;

    /// <summary>Gets or sets the test context.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>Creates an ordered queue whose lock is shorter than the longest handler.</summary>
    [TestInitialize]
    public async Task CreateQueue()
    {
        await _deleteQueueAsync().ConfigureAwait(false);
        await new ServiceBusTransportManagement(
                _administration,
                new ServiceBusMessagingOptions { LockDuration = TimeSpan.FromSeconds(10) })
            .EnsureQueueAsync(_queue, _emulatorDeliveryLimit, _queue, ordered: true, TestContext.CancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Stops the host and deletes the queue.</summary>
    [TestCleanup]
    public async Task Cleanup()
    {
        if (_host is not null)
            await _host.DisposeAsync().ConfigureAwait(false);
        await _deleteQueueAsync().ConfigureAwait(false);
        TestContext.WriteLine(await File.ReadAllTextAsync(_log, CancellationToken.None).ConfigureAwait(false));
        File.Delete(_log);
    }

    /// <summary>Verifies the order with a handler that fails and one that runs for longer than the lock.</summary>
    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task MessagesOfEachKeyAreHandledInOrder()
    {
        const int count = 200;
        await _sendAsync(Enumerable.Range(0, count).Select(static index => new OrderedWork
        {
            Key = index % 10,
            Number = index,
            Action = index switch
            {
                12 => WorkAction.FailOnce,
                25 => WorkAction.OutlastLock,
                _ => WorkAction.Complete
            }
        })).ConfigureAwait(false);

        await _startHostAsync().ConfigureAwait(false);
        var steps = await _waitForEndsAsync(count, TimeSpan.FromMinutes(2)).ConfigureAwait(false);

        // One key at a time: each start is followed by its own end, except for the start that failed.
        foreach (var key in steps.GroupBy(static step => step.Key))
        {
            var expected = key.Select(static step => step.Number).Distinct().Order()
                .SelectMany(static number => Enumerable.Repeat(FormattableString.Invariant($"start {number}"), number == 12 ? 2 : 1)
                    .Append(FormattableString.Invariant($"end {number}")));
            key.Select(static step => FormattableString.Invariant($"{step.Name} {step.Number}"))
                .Should().Equal(expected);
        }
    }

    /// <summary>Verifies that a session does not wait for more messages when its key has only one.</summary>
    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task ManyKeysWithOneMessageDoNotWaitForIdleSessions()
    {
        const int count = 200;
        await _sendAsync(Enumerable.Range(0, count).Select(static key => new OrderedWork { Key = key })).ConfigureAwait(false);

        await _startHostAsync().ConfigureAwait(false);
        await _waitForEndsAsync(1, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        var elapsed = Stopwatch.StartNew();
        // Eight sessions that each wait for the idle timeout of two seconds need 37 seconds for 150 keys.
        await _waitForEndsAsync(150, TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        // The emulator sometimes stops a call for 12 seconds until the lock is lost, and the key then starts again later.
        await _waitForEndsAsync(count, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        TestContext.WriteLine($"{count} keys took {elapsed.Elapsed}.");
    }

    /// <summary>
    /// Verifies that a message that stops the worker takes no other message to the dead-letter queue, and that the other
    /// keys keep their order while messages arrive.
    /// </summary>
    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task OnlyTheMessageThatStopsTheWorkerIsDeadLettered()
    {
        const int keys = 8;
        const int waiting = 240;
        const int count = 540;
        var messages = Enumerable.Range(0, count).Select(static index => new OrderedWork
        {
            Key = index % keys,
            Number = index,
            Action = index == 0 ? WorkAction.StopProcess : WorkAction.Complete
        }).ToArray();
        await _sendAsync(messages[..waiting]).ConfigureAwait(false);

        await _startHostAsync().ConfigureAwait(false);
        await _waitForStepsAsync(
            static async steps => await Task.FromResult(steps.Count(static step => step.Number == 0)).ConfigureAwait(false),
            count: 1,
            TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        // A new message each 50 ms keeps the sessions open when the worker stops.
        var sending = _sendAsync(messages[waiting..], TimeSpan.FromMilliseconds(50));
        var client = new ServiceBusClient(_connection);
        await using var _ = client.ConfigureAwait(false);
        var receiver = client.CreateReceiver(_queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        await using var __ = receiver.ConfigureAwait(false);
        await sending.ConfigureAwait(false);
        // Just after each crash, the host uses up to 8 native deliveries of a message without a call to the worker. The
        // emulator accepts a limit of 10 only, so it can dead-letter such a message. Azure Service Bus gets 1000.
        IReadOnlyList<ServiceBusReceivedMessage> dead = [];
        var steps = await _waitForStepsAsync(
            async found =>
            {
                dead = await receiver.PeekMessagesAsync(count, fromSequenceNumber: 0, TestContext.CancellationToken).ConfigureAwait(false);
                return _countEnds(found) + dead.Count;
            },
            count,
            TimeSpan.FromMinutes(2)).ConfigureAwait(false);

        dead.Should().NotContain(static message => message.DeliveryCount < _emulatorDeliveryLimit && message.SessionId != "0");
        steps.Should().NotContain(static step => step.Number == 0 && step.Name == "end");
        steps.Count(static step => step.Number == 0).Should().BeLessThan(3, "the policy has two attempts");
        foreach (var key in steps.Where(static step => string.Equals(step.Name, "end", StringComparison.Ordinal)).GroupBy(static step => step.Key))
            key.Select(static step => step.Number).Should().BeInAscendingOrder();
    }

    private async Task _startHostAsync()
    {
        _host = await FunctionHost.StartAsync(
            "Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedTestHost",
            appDirectory: null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["OrderedMessaging"] = _connection,
                ["OrderedMessagingLog"] = _log
            },
            waitUntilReady: false,
            TestContext.CancellationToken).ConfigureAwait(false);
    }

    private async Task _sendAsync(IEnumerable<OrderedWork> messages, TimeSpan pause = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
#pragma warning disable CA2000 // The transport owns the client.
        var client = new ServiceBusClient(_connection);
#pragma warning restore CA2000
        services.ConfigureArkMessaging(
            OrderedWorkNetwork.CreateOptions(),
            OrderedWorkNetwork.Registry,
            messaging => messaging.Producer<WorkSenderParticipant>(producer => producer
                .UseTransport(transport => transport.UseServiceBus(client))
                .UseInMemoryDataBus()));
        var provider = services.BuildServiceProvider();
        await using var _ = provider.ConfigureAwait(false);
        var bus = provider.GetRequiredService<IBus>();
        foreach (var message in messages)
        {
            await bus.Send(message, null, TestContext.CancellationToken).ConfigureAwait(false);
            await Task.Delay(pause, TestContext.CancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<Step>> _waitForEndsAsync(int count, TimeSpan timeout)
    {
        return await _waitForStepsAsync(
            static async steps => await Task.FromResult(_countEnds(steps)).ConfigureAwait(false),
            count,
            timeout).ConfigureAwait(false);
    }

    private static int _countEnds(IReadOnlyList<Step> steps)
    {
        return steps.Where(static step => string.Equals(step.Name, "end", StringComparison.Ordinal))
            .Select(static step => (step.Key, step.Number)).Distinct().Count();
    }

    private async Task<IReadOnlyList<Step>> _waitForStepsAsync(Func<IReadOnlyList<Step>, Task<int>> measure, int count, TimeSpan timeout)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var steps = await _readStepsAsync().ConfigureAwait(false);
            var found = await measure(steps).ConfigureAwait(false);
            if (found >= count)
                return steps;

            waited.Elapsed.Should().BeLessThan(timeout, "{0} of {1} are there", found, count);
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.CancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<Step>> _readStepsAsync()
    {
        var lines = await File.ReadAllLinesAsync(_log, TestContext.CancellationToken).ConfigureAwait(false);
        return
        [
            .. lines.Select(static line => line.Split(' ')).Where(static parts => parts.Length == 3).Select(static parts => new Step(
                parts[0],
                int.Parse(parts[1], CultureInfo.InvariantCulture),
                int.Parse(parts[2], CultureInfo.InvariantCulture)))
        ];
    }

    private async Task _deleteQueueAsync()
    {
        if ((await _administration.QueueExistsAsync(_queue, CancellationToken.None).ConfigureAwait(false)).Value)
            await _administration.DeleteQueueAsync(_queue, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record Step(string Name, int Key, int Number);
}
