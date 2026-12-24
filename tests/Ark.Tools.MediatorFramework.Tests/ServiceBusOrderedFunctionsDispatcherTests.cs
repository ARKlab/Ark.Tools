// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.MediatorFramework.AzureFunctions;
using Ark.Tools.MediatorFramework.Messaging;
using Ark.Tools.Solid;

using System.Text.Json;

using AwesomeAssertions;

using Azure.Messaging.ServiceBus;

using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies the calls of an ordered Service Bus trigger, with stubs for the actions of the Functions host.</summary>
[TestClass]
public sealed class ServiceBusOrderedFunctionsDispatcherTests
{
    private const int _maximumAttempts = 3;
    private static readonly TimeSpan _maximumDelivery = TimeSpan.FromSeconds(30);
    private readonly ServiceBusOrderedFunctionsDispatcher _dispatcher = new(_maximumDelivery, _maximumAttempts);
    private readonly ServiceProvider _services = new ServiceCollection()
        ._addArkMessaging()
        .AddScoped<ICommandProcessor, ServiceProviderCommandProcessor>()
        .AddScoped<IRequestProcessor, ServiceProviderRequestProcessor>()
        .BuildServiceProvider();
    private readonly List<string> _handled = [];

    /// <summary>Disposes the services.</summary>
    [TestCleanup]
    public void Cleanup()
    {
        _services.Dispose();
    }

    /// <summary>The start record exists while the handler runs, and the session ends after the settlement.</summary>
    [TestMethod]
    public async Task ADeliveryRecordsItsStartAndReleasesTheSession()
    {
        var call = new Call("a", sequenceNumber: 1);

        await _dispatchAsync(call).ConfigureAwait(false);

        call.Steps.Should().Equal("start record 1/1", "handle a1", "complete", "clear record", "release");
    }

    /// <summary>
    /// The host also uses native deliveries without a handler run, for example just after a crash. They are no attempts.
    /// </summary>
    [TestMethod]
    public async Task OnlyAHandlerStartUsesAnAttempt()
    {
        var call = new Call("a", sequenceNumber: 1, deliveryCount: 50);

        await _dispatchAsync(call, _fail).ConfigureAwait(false);
        call.Steps.Should().Equal("start record 1/1", "handle a1", "abandon", "end record 1/1", "release");
        await _dispatchAsync(call, _fail).ConfigureAwait(false);
        call.Steps.Should().Equal("start record 1/2", "handle a1", "abandon", "end record 1/2", "release");
        await _dispatchAsync(call, _fail).ConfigureAwait(false);
        call.Steps.Should().Equal("start record 1/3", "handle a1", "dead-letter MaxDeliveryCountExceeded", "clear record", "release");
    }

    /// <summary>A message that stopped the process in each of its attempts is dead-lettered before another start.</summary>
    [TestMethod]
    public async Task ACrashInTheLastAttemptDeadLettersTheMessage()
    {
        var call = new Call("a", sequenceNumber: 1) { Session = { State = new StartRecord(1, _maximumAttempts)._write() } };

        await _dispatchAsync(call).ConfigureAwait(false);

        call.Steps.Should().Equal("dead-letter MaxDeliveryCountExceeded", "clear record", "release");
    }

    /// <summary>A refused settlement fails the call and gives the key back. The process did not stop, so the message is no suspect.</summary>
    [TestMethod]
    public async Task AFailedSettlementReleasesTheSession()
    {
        var call = new Call("a", sequenceNumber: 1);
        call.Message.Failure = new InvalidOperationException("The lock is lost.");

        var dispatch = async () => await _dispatchAsync(call).ConfigureAwait(false);

        await dispatch.Should().ThrowAsync<InvalidOperationException>().WithMessage("The lock is lost.").ConfigureAwait(false);
        call.Steps.Should().Equal("start record 1/1", "handle a1", "complete", "end record 1/1", "release");
    }

    /// <summary>A shutdown cancels the handler. The host abandons the message of a call that throws, and the record does not make it a suspect.</summary>
    [TestMethod]
    public async Task AnErrorBeforeTheSettlementFailsTheCallAndReleasesTheSession()
    {
        var call = new Call("a", sequenceNumber: 1);
        using var stop = new CancellationTokenSource();

        var dispatch = async () => await _dispatchAsync(
            call,
            async () =>
            {
                await stop.CancelAsync().ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
            },
            ctk: stop.Token).ConfigureAwait(false);

        await dispatch.Should().ThrowAsync<OperationCanceledException>().ConfigureAwait(false);
        call.Steps.Should().Equal("start record 1/1", "handle a1", "end record 1/1", "release");
    }

    /// <summary>A record that cannot be written stops the start, and the message loses no attempt.</summary>
    [TestMethod]
    public async Task AFailedStartUsesNoAttempt()
    {
        var call = new Call("a", sequenceNumber: 1);
        call.Session.Failure = new InvalidOperationException("The service is busy. (ServiceBusy).");

        await _dispatchAsync(call).ConfigureAwait(false);
        var next = new Call("a", sequenceNumber: 2);
        await _dispatchAsync(next).ConfigureAwait(false);

        call.Steps.Should().Equal("start record 1/1", "release");
        next.Steps.Should().Equal(["release"], "the first message can still be in the session");
    }

    /// <summary>A full queue refuses the record, and must be able to drain.</summary>
    [TestMethod]
    public async Task AFullQueueHandlesTheMessageWithoutARecord()
    {
        var call = new Call("a", sequenceNumber: 1);
        call.Session.Failure = new InvalidOperationException(
            "Status(StatusCode=\"Unknown\", Detail=\"Azure.Messaging.ServiceBus.ServiceBusException: The queue is full. (QuotaExceeded).\")");

        await _dispatchAsync(call).ConfigureAwait(false);

        call.Steps.Should().Equal("start record 1/1", "handle a1", "complete", "clear record", "release");
    }

    /// <summary>A full queue refuses the record, so the native count limits the attempts of a message that fails.</summary>
    [TestMethod]
    public async Task AFullQueueUsesTheNativeCount()
    {
        var call = new Call("a", sequenceNumber: 1, deliveryCount: _maximumAttempts);
        call.Session.Failure = new InvalidOperationException("The queue is full. (QuotaExceeded).");

        await _dispatchAsync(call, _fail).ConfigureAwait(false);

        call.Steps.Should().Equal("start record 1/1", "handle a1", "dead-letter MaxDeliveryCountExceeded", "clear record", "release");
        var used = new Call("b", sequenceNumber: 2, deliveryCount: _maximumAttempts + 1) { Session = { Failure = call.Session.Failure } };
        await _dispatchAsync(used).ConfigureAwait(false);
        used.Steps.Should().Equal("start record 2/1", "dead-letter MaxDeliveryCountExceeded", "clear record", "release");
    }

    /// <summary>
    /// A suspect waits for the running handlers and then runs alone. The calls that arrive meanwhile wait for its end, use
    /// no attempt, and give their keys back.
    /// </summary>
    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task ASuspectRunsAlone()
    {
        var releaseFirst = new TaskCompletionSource();
        var releaseSuspect = new TaskCompletionSource();
        var suspectRuns = new TaskCompletionSource();
        var first = _dispatchAsync(new Call("a", sequenceNumber: 1), async () => await releaseFirst.Task.ConfigureAwait(false));
        var suspect = new Call("b", sequenceNumber: 2) { Session = { State = new StartRecord(2, 1)._write() } };
        var suspectCall = _dispatchAsync(suspect, async () =>
        {
            suspectRuns.TrySetResult();
            await releaseSuspect.Task.ConfigureAwait(false);
        });
        var blocked = new Call("c", sequenceNumber: 3);
        var blockedCall = _dispatchAsync(blocked);
        var secondSuspect = new Call("d", sequenceNumber: 4) { Session = { State = new StartRecord(4, 1)._write() } };
        var secondSuspectCall = _dispatchAsync(secondSuspect);
        _handled.Should().Equal("a1");

        releaseFirst.SetResult();
        await first.ConfigureAwait(false);
        await suspectRuns.Task.ConfigureAwait(false);
        blockedCall.IsCompleted.Should().BeFalse();
        secondSuspectCall.IsCompleted.Should().BeFalse();
        releaseSuspect.SetResult();
        await Task.WhenAll(suspectCall, blockedCall, secondSuspectCall).ConfigureAwait(false);

        _handled.Should().Equal("a1", "b2");
        blocked.Steps.Should().Equal("release");
        secondSuspect.Steps.Should().Equal("release");
        var afterBlocked = new Call("c", sequenceNumber: 5);
        await _dispatchAsync(afterBlocked).ConfigureAwait(false);
        afterBlocked.Steps.Should().Equal(["release"], "the host can read the next message after a release");
        await _dispatchAsync(secondSuspect).ConfigureAwait(false);
        await _dispatchAsync(blocked).ConfigureAwait(false);
        secondSuspect.Steps.Should().Equal("start record 4/2", "handle d4", "complete", "clear record", "release");
        _handled.Should().Equal("a1", "b2", "d4", "c3");
    }

    /// <summary>A message that failed without a crash is no suspect, so it waits for no other handler.</summary>
    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task AMessageThatOnlyFailedDoesNotRunAlone()
    {
        var release = new TaskCompletionSource();
        var running = _dispatchAsync(new Call("a", sequenceNumber: 1), async () => await release.Task.ConfigureAwait(false));

        await _dispatchAsync(new Call("b", sequenceNumber: 2) { Session = { State = StartRecord._end(2, 1)._write() } }).ConfigureAwait(false);

        _handled.Should().Equal("a1", "b2");
        release.SetResult();
        await running.ConfigureAwait(false);
    }

    /// <summary>
    /// The session outlives the process. A new process must not handle a later message before the one that waits in the
    /// session, and must continue when that message is gone.
    /// </summary>
    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    public async Task ANewProcessFindsTheMessageThatWaits(int deliveryCount)
    {
        var state = new StartRecord(1, deliveryCount)._write();
        var next = new Call("a", sequenceNumber: 2) { Session = { State = state } };

        await _dispatchAsync(next).ConfigureAwait(false);
        next.Steps.Should().Equal("release");
        await _dispatchAsync(new Call("a", sequenceNumber: 1, deliveryCount: 2) { Session = { State = state } }).ConfigureAwait(false);
        await _dispatchAsync(next).ConfigureAwait(false);
        next.Steps.Should().Equal("release");
        await _dispatchAsync(next).ConfigureAwait(false);

        _handled.Should().Equal(["a1", "a2"], "a new session that starts with the later message shows that the earlier one is gone");
    }

    /// <summary>A handler that ignores its cancellation token stops neither a suspect nor the other keys for ever.</summary>
    [TestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task AHandlerThatNeverEndsBlocksForALimitedTime()
    {
        var dispatcher = new ServiceBusOrderedFunctionsDispatcher(TimeSpan.FromMilliseconds(100), _maximumAttempts);
        var never = new TaskCompletionSource();
        var suspectRuns = new TaskCompletionSource();
        var hanging = _dispatchAsync(new Call("a", sequenceNumber: 1), async () => await never.Task.ConfigureAwait(false), dispatcher: dispatcher);
        var suspect = new Call("b", sequenceNumber: 2, deliveryCount: 2) { Session = { State = new StartRecord(2, 1)._write() } };
        var hangingSuspect = _dispatchAsync(
            suspect,
            async () =>
            {
                suspectRuns.TrySetResult();
                await never.Task.ConfigureAwait(false);
            },
            dispatcher: dispatcher);
        await suspectRuns.Task.ConfigureAwait(false);

        for (var attempt = 0; attempt < 250 && !_handled.Contains("c3", StringComparer.Ordinal); attempt++)
        {
            await _dispatchAsync(new Call("c", sequenceNumber: 3), dispatcher: dispatcher).ConfigureAwait(false);
            await Task.Delay(20).ConfigureAwait(false);
        }

        _handled.Should().Equal("a1", "b2", "c3");
        never.SetResult();
        await Task.WhenAll(hanging, hangingSuspect).ConfigureAwait(false);
    }

    /// <summary>When the session cannot be released, the next message of the key must not overtake this one.</summary>
    [TestMethod]
    public async Task AFailedReleaseKeepsTheOrder()
    {
        var failed = new Call("a", sequenceNumber: 1);
        failed.Message.Failure = new InvalidOperationException("The connection is lost.");
        failed.Session.ReleaseFailure = new InvalidOperationException("The connection is lost.");
        var dispatch = async () => await _dispatchAsync(failed).ConfigureAwait(false);
        await dispatch.Should().ThrowAsync<InvalidOperationException>().ConfigureAwait(false);

        var next = new Call("a", sequenceNumber: 2);
        await _dispatchAsync(next).ConfigureAwait(false);

        next.Steps.Should().Equal("release");
    }

    /// <summary>A release that failed started no new session, so the message that waits there still comes first.</summary>
    [TestMethod]
    public async Task AFailedReleaseKeepsTheMessageThatWaitsFirst()
    {
        var state = StartRecord._end(1, 1)._write();
        var second = new Call("a", sequenceNumber: 2) { Session = { State = state, ReleaseFailure = new InvalidOperationException("The connection is lost.") } };
        await _dispatchAsync(second).ConfigureAwait(false);

        var third = new Call("a", sequenceNumber: 3) { Session = { State = state } };
        await _dispatchAsync(third).ConfigureAwait(false);

        third.Steps.Should().Equal("release");
        _handled.Should().BeEmpty();
    }

    /// <summary>The host can accept a release and still read the next message, so each later message releases the session.</summary>
    [TestMethod]
    public async Task AReleaseWithoutEffectKeepsTheOrder()
    {
        var state = StartRecord._end(1, 1)._write();
        var second = new Call("a", sequenceNumber: 2) { Session = { State = state } };
        var third = new Call("a", sequenceNumber: 3) { Session = { State = state } };

        await _dispatchAsync(second).ConfigureAwait(false);
        await _dispatchAsync(third).ConfigureAwait(false);

        _handled.Should().BeEmpty();
        await _dispatchAsync(new Call("a", sequenceNumber: 1) { Session = { State = state } }).ConfigureAwait(false);
        _handled.Should().Equal("a1");
    }

    private static async Task _fail()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new InvalidOperationException("The handler failed.");
    }

    private async Task _dispatchAsync(
        Call call,
        Func<Task>? handler = null,
        ServiceBusOrderedFunctionsDispatcher? dispatcher = null,
        CancellationToken ctk = default)
    {
        call.Steps.Clear();
        var messaging = new MessagingDispatcher(
            new MessagingHeaderProcessor(new MessagingCodecRegistry([new JsonMessagingCodec(JsonSerializerOptions.Strict)]), "tests"),
            new MessagingPayloadReceiver(
                new InMemoryMessagingDataBus(),
                new MessagingNetworkOptions(typeof(ServiceBusOrderedFunctionsDispatcherTests), new MessagingNetworkAttribute())),
            MessagingDefaultRetryPolicy.Instance,
            _services.GetRequiredService<IMessagingPipelineProcessor>(),
            async (_, _, _, _, _) =>
            {
                lock (_handled)
                    _handled.Add(call.Name);
                call.Steps.Add("handle " + call.Name);
                if (handler is not null)
                    await handler().ConfigureAwait(false);
            },
            dispatchFailed: null);
        await (dispatcher ?? _dispatcher)._dispatchAsync(call.Received, call.Message, call.Session, messaging, ctk).ConfigureAwait(false);
    }

    private sealed class Call
    {
        public Call(string key, long sequenceNumber, int deliveryCount = 1)
        {
            Name = key + sequenceNumber.ToString(CultureInfo.InvariantCulture);
            Received = ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: BinaryData.FromString("{}"),
                messageId: Name,
                sessionId: key,
                sequenceNumber: sequenceNumber,
                deliveryCount: deliveryCount,
                lockTokenGuid: Guid.NewGuid(),
                properties: new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [MessagingHeaders.MessageType] = "tests.ordered",
                    [MessagingHeaders.ContentType] = "application/json;charset=utf-8",
                    [MessagingHeaders.Network] = "tests"
                });
            Message = new MessageActions(Steps);
            Session = new SessionActions(Steps);
        }

        public string Name { get; }

        public ServiceBusReceivedMessage Received { get; }

        public List<string> Steps { get; } = [];

        public MessageActions Message { get; }

        public SessionActions Session { get; }
    }

    private sealed class MessageActions(List<string> steps) : ServiceBusMessageActions
    {
        public Exception? Failure { get; set; }

        public override async Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            steps.Add("complete");
            await Task.CompletedTask.ConfigureAwait(false);
            if (Failure is not null)
                throw Failure;
        }

        public override async Task AbandonMessageAsync(
            ServiceBusReceivedMessage message,
            IDictionary<string, object>? propertiesToModify = default,
            CancellationToken cancellationToken = default)
        {
            steps.Add("abandon");
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public override async Task DeadLetterMessageAsync(
            ServiceBusReceivedMessage message,
            Dictionary<string, object>? propertiesToModify = default,
            string? deadLetterReason = default,
            string? deadLetterErrorDescription = default,
            CancellationToken cancellationToken = default)
        {
            steps.Add("dead-letter " + deadLetterReason);
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    private sealed class SessionActions(List<string> steps) : ServiceBusSessionMessageActions
    {
        public BinaryData? State { get; set; }

        public Exception? Failure { get; set; }

        public Exception? ReleaseFailure { get; set; }

        public override async Task<BinaryData> GetSessionStateAsync(CancellationToken cancellationToken = default)
        {
            return await Task.FromResult(State ?? BinaryData.FromString(string.Empty)).ConfigureAwait(false);
        }

        public override async Task SetSessionStateAsync(BinaryData sessionState, CancellationToken cancellationToken = default)
        {
            var record = StartRecord._read(sessionState);
            steps.Add(record switch
            {
                { _isRunning: true } start => FormattableString.Invariant($"start record {start.SequenceNumber}/{start.DeliveryCount}"),
                { } end => FormattableString.Invariant($"end record {end.SequenceNumber}/{-end.DeliveryCount}"),
                null => "clear record"
            });
            await Task.CompletedTask.ConfigureAwait(false);
            if (Failure is not null)
                throw Failure;
            State = sessionState;
        }

        public override async Task ReleaseSession(CancellationToken cancellationToken = default)
        {
            steps.Add("release");
            await Task.CompletedTask.ConfigureAwait(false);
            if (ReleaseFailure is not null)
                throw ReleaseFailure;
        }
    }
}
