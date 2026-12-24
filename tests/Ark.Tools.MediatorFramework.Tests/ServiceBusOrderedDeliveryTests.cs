// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Buffers;
using System.Collections.Concurrent;

using Ark.Tools.MediatorFramework.Messaging;

using AwesomeAssertions;

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Ark.Tools.MediatorFramework.Tests;

/// <summary>Verifies ordered delivery against the local Service Bus emulator.</summary>
/// <remarks>
/// A transport that is disposed while a delivery is in progress stands for a process that stops: the broker sees the
/// connection close, and the next transport knows nothing about the delivery.
/// </remarks>
[TestClass]
[TestCategory("integration")]
[DoNotParallelize]
public sealed class ServiceBusOrderedDeliveryTests
{
    private const string _queue = "ark-mf-ordered";
    private const string _topic = "ark-mf-ordered-topic";
    private const int _maximumDeliveryCount = 3;
    private static readonly TimeSpan _maximumDelivery = TimeSpan.FromMinutes(2);
    private readonly ServiceBusAdministrationClient _administration =
        new(ServiceBusMessagingTransportConformanceTests._sharedAdministrationConnectionString);
    private readonly List<IAsyncDisposable> _owned = [];

    [TestInitialize]
    public async Task CreateQueue()
    {
        await _deleteAsync().ConfigureAwait(false);
        await _management(lockSeconds: 30)
            .EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered: true, default)
            .ConfigureAwait(false);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        foreach (var owned in _owned)
            await owned.DisposeAsync().ConfigureAwait(false);
        _owned.Clear();
        await _deleteAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task TwoHostsKeepTheOrderOfEachKey()
    {
        const int keys = 10;
        const int messages = 200;
        var sender = _transport();
        await _sendAsync(sender, Enumerable.Range(0, messages).Select(static index => ("key-" + (index % keys), index))).ConfigureAwait(false);

        var handled = new ConcurrentDictionary<string, ConcurrentQueue<int>>(StringComparer.Ordinal);
        var running = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var overlaps = 0;
        async Task handle(IMessagingLockedDelivery delivery, CancellationToken ctk)
        {
            var key = delivery.Headers[MessagingHeaders.OrderingKey];
            if (!running.TryAdd(key, 0))
                Interlocked.Increment(ref overlaps);
            await Task.Delay(_number(delivery) % 5, ctk).ConfigureAwait(false);
            handled.GetOrAdd(key, static _ => new ConcurrentQueue<int>()).Enqueue(_number(delivery));
            running.TryRemove(key, out _);
            await delivery.CompleteAsync(ctk).ConfigureAwait(false);
        }

        var first = _host(_transport(), 8, handle);
        await using var __first = first.ConfigureAwait(false);
        var second = _host(_transport(), 8, handle);
        await using var __second = second.ConfigureAwait(false);
        await first.StartAsync(default).ConfigureAwait(false);
        await second.StartAsync(default).ConfigureAwait(false);
        await _untilAsync(() => handled.Values.Sum(static numbers => numbers.Count) >= messages).ConfigureAwait(false);
        await first.StopAsync(default).ConfigureAwait(false);
        await second.StopAsync(default).ConfigureAwait(false);

        overlaps.Should().Be(0);
        handled.Should().HaveCount(keys);
        handled.Values.Should().OnlyContain(static numbers => numbers.Count == messages / keys && numbers.SequenceEqual(numbers.Order()));
        (await _recordsAsync(handled.Keys).ConfigureAwait(false)).Should().Be(0, "a settled message leaves no session state");
    }

    [TestMethod]
    public async Task TopicForwardsTheMessagesOfAKeyInOrder()
    {
        var management = _management(lockSeconds: 30);
        await management.EnsureTopicAsync(_orderedTopic(), "publisher", orderedSubscriber: false, default).ConfigureAwait(false);
        await management.EnsureSubscriptionAsync(
            new MessagingSubscriptionResource(_topic, _queue, _queue, _maximumDeliveryCount, _queue),
            default).ConfigureAwait(false);
        var transport = _transport();
        for (var number = 0; number < 40; number++)
            await transport.PublishAsync(_topic, _headers("key-" + (number % 2), number), default, default).ConfigureAwait(false);

        var numbers = await _drainAsync(transport.CreateOrderedSource(_queue, _maximumDelivery), 40).ConfigureAwait(false);

        numbers.Where(static number => number % 2 == 0).Should().BeInAscendingOrder().And.HaveCount(20);
        numbers.Where(static number => number % 2 == 1).Should().BeInAscendingOrder().And.HaveCount(20);
    }

    [TestMethod]
    public async Task RepeatedSendDeliversEachMessageOnce()
    {
        var transport = _transport();
        var entries = Enumerable.Range(1, 6)
            .Select(static number => new MessagingBatchEntry(_headers("key-" + (number % 2), number), default, null))
            .ToArray();

        // The outbox sends 1 to 3, fails before the commit, and then sends everything again.
        await transport.SendBatchAsync(_queue, false, entries[..3], default).ConfigureAwait(false);
        await transport.SendBatchAsync(_queue, false, entries, default).ConfigureAwait(false);

        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        var numbers = await _drainAsync(source, 6).ConfigureAwait(false);
        numbers.Where(static number => number % 2 == 0).Should().Equal(2, 4, 6);
        numbers.Where(static number => number % 2 == 1).Should().Equal(1, 3, 5);
        (await _receiveAsync(source, maxWait: 1).ConfigureAwait(false)).Should().BeEmpty();
    }

    [TestMethod]
    public async Task EachNativeBatchHoldsOneKey()
    {
        // The emulator accepts a batch with several sessions, but Service Bus can refuse it.
#pragma warning disable CA2000 // The transport owns and disposes the client.
        var client = new RecordingClient();
#pragma warning restore CA2000
        var transport = new ServiceBusMessagingTransport(client);
        _owned.Add(transport);

        await _sendAsync(transport, [("a", 1), ("b", 2), ("a", 3)]).ConfigureAwait(false);

        client.Batches.Select(static batch => string.Join(',', batch.Select(static message => message.SessionId + message.MessageId)))
            .Should().BeEquivalentTo(["amessage-1,amessage-3", "bmessage-2"]);
    }

    [TestMethod]
    public async Task EachStartUsesOneAttempt()
    {
        await _sendAsync(_transport(), [("a", 1), ("a", 2)]).ConfigureAwait(false);

        var first = await _receiveOneAsync(_transport()).ConfigureAwait(false);
        first.DeliveryCount.Should().Be(1);
        await first.AbandonAsync(default).ConfigureAwait(false);

        var stopped = _transport();
        var second = await _receiveOneAsync(stopped).ConfigureAwait(false);
        (_number(second), second.DeliveryCount).Should().Be((1, 2), "the abandoned message stays the first of its key");
        await stopped.DisposeAsync().ConfigureAwait(false);

        var third = await _receiveOneAsync(_transport()).ConfigureAwait(false);
        (_number(third), third.DeliveryCount).Should().Be((1, 3), "the stop uses one attempt");
        await third.AbandonAsync(default).ConfigureAwait(false);

        var next = await _receiveOneAsync(_transport()).ConfigureAwait(false);
        (_number(next), next.DeliveryCount).Should().Be((2, 1), "the last attempt dead-letters the message and frees the key");
        await next.DeadLetterAsync("reason", "description", default).ConfigureAwait(false);
        (await _deadLettersAsync().ConfigureAwait(false)).Should().Equal(1, 2);
        (await _recordsAsync(["a"]).ConfigureAwait(false)).Should().Be(0);
    }

    [TestMethod]
    public async Task ReleasedKeyUsesNoAttempt()
    {
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        // Four requests stay open and take the keys that arrive after the call.
        (await _receiveAsync(source, maxMessages: 4, maxWait: 0).ConfigureAwait(false)).Should().BeEmpty();
        await _sendAsync(transport, [("a", 1), ("b", 2), ("c", 3), ("d", 4)]).ConfigureAwait(false);
        await Task.Delay(2_000).ConfigureAwait(false);

        var kept = await _receiveAsync(source, maxMessages: 1).ConfigureAwait(false);

        kept.Should().ContainSingle();
        var others = new List<IMessagingLockedDelivery>();
        var other = _transport().CreateOrderedSource(_queue, _maximumDelivery);
        while (others.Count < 3)
        {
            var batch = await _receiveAsync(other).ConfigureAwait(false);
            batch.Should().NotBeEmpty("the source gave the other keys back at once");
            others.AddRange(batch);
        }

        others.Concat(kept).Should().OnlyContain(static delivery => delivery.DeliveryCount == 1);
    }

    [TestMethod]
    public async Task StopBetweenTwoCallsGivesTheKeysBack()
    {
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        using var receiving = new CancellationTokenSource();
        (await source.ReceiveBatchAsync(_queue, 2, TimeSpan.Zero, receiving.Token).ConfigureAwait(false)).Should().BeEmpty();
        await _sendAsync(transport, [("a", 1)]).ConfigureAwait(false);
        await Task.Delay(1_500, CancellationToken.None).ConfigureAwait(false);

        // The host does not call the source again after its stop.
        await receiving.CancelAsync().ConfigureAwait(false);

        var other = _transport().CreateOrderedSource(_queue, _maximumDelivery);
        (await _receiveAsync(other, maxWait: 5).ConfigureAwait(false)).Should().ContainSingle()
            .Which.DeliveryCount.Should().Be(1, "the handler did not start");
    }

    [TestMethod]
    public async Task MessageThatStopsItsProcessIsDeadLetteredAndTheOthersComplete()
    {
        const int keys = 7;
        await _sendAsync(
            _transport(),
            Enumerable.Range(1, 3).SelectMany(static round => Enumerable.Range(0, keys + 1)
                .Select(key => (key == 0 ? "bad" : "key-" + key, (key * 10) + round)))).ConfigureAwait(false);
        var handled = new ConcurrentQueue<int>();
        var stops = 0;
        bool isDone() => handled.Distinct().Count() >= (keys * 3) + 2;

        async Task superviseAsync()
        {
            while (!isDone())
            {
                var transport = _transport();
                var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var host = _host(transport, 8, async (delivery, ctk) =>
                {
                    await Task.Delay(200, ctk).ConfigureAwait(false);
                    if (_number(delivery) == 1)
                    {
                        stop.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ctk).ConfigureAwait(false);
                    }

                    // Before the settlement, because a stop can lose the answer of a settlement that succeeded.
                    handled.Enqueue(_number(delivery));
                    await delivery.CompleteAsync(ctk).ConfigureAwait(false);
                }, shutdownTimeout: TimeSpan.FromMilliseconds(1));
                await using (host.ConfigureAwait(false))
                {
                    await host.StartAsync(default).ConfigureAwait(false);
                    await _untilAsync(() => stop.Task.IsCompleted || isDone()).ConfigureAwait(false);
                    if (stop.Task.IsCompleted)
                    {
                        Interlocked.Increment(ref stops);
                        await transport.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        await Task.WhenAll(superviseAsync(), superviseAsync()).ConfigureAwait(false);

        stops.Should().Be(_maximumDeliveryCount);
        (await _deadLettersAsync().ConfigureAwait(false)).Should().Equal(1);
        handled.Distinct().Should().HaveCount((keys * 3) + 2);
        handled.GroupBy(static number => number / 10)
            .Should().OnlyContain(static numbers => numbers.Distinct().SequenceEqual(numbers.Distinct().Order()));
    }

    [TestMethod]
    public async Task SuspectRunsAloneInItsProcessAndOtherProcessesContinue()
    {
        await _stopWithRunningAsync("a").ConfigureAwait(false);
        await _sendAsync(_transport(), [("b", 2), ("c", 3)]).ConfigureAwait(false);
        var source = _transport().CreateOrderedSource(_queue, _maximumDelivery);

        // The key of the suspect can come after the others, which then run first.
        var others = new List<IMessagingLockedDelivery>();
        IReadOnlyList<IMessagingLockedDelivery> batch;
        while ((batch = await _receiveAsync(source).ConfigureAwait(false)).All(static delivery => _number(delivery) != 1))
        {
            foreach (var delivery in batch)
                await delivery.CompleteAsync(default).ConfigureAwait(false);
            others.AddRange(batch);
        }

        var suspect = batch.Should().ContainSingle().Subject;
        await _sendAsync(_transport(), [("d", 4)]).ConfigureAwait(false);
        (await _receiveAsync(source, maxWait: 2).ConfigureAwait(false)).Should().BeEmpty();
        var another = _transport();
        var elsewhere = await _drainAsync(another.CreateOrderedSource(_queue, _maximumDelivery), 3 - others.Count).ConfigureAwait(false);
        elsewhere.Should().Contain(4);
        // Its open requests would take the next key.
        await another.DisposeAsync().ConfigureAwait(false);

        await suspect.CompleteAsync(default).ConfigureAwait(false);
        await _sendAsync(_transport(), [("e", 5)]).ConfigureAwait(false);
        (await _drainAsync(source, 1).ConfigureAwait(false)).Should().Equal(5);
    }

    [TestMethod]
    public async Task SuspectWaitsForTheRunningDeliveries()
    {
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        await _sendAsync(transport, [("b", 2)]).ConfigureAwait(false);
        var running = await _receiveAsync(source, maxMessages: 1).ConfigureAwait(false);
        await _stopWithRunningAsync("a").ConfigureAwait(false);

        (await _receiveAsync(source, maxWait: 3).ConfigureAwait(false)).Should().BeEmpty("another delivery runs");
        await running.Single().CompleteAsync(default).ConfigureAwait(false);

        (await _receiveUntilAsync(source).ConfigureAwait(false)).DeliveryCount.Should().Be(2);
    }

    [TestMethod]
    public async Task SuspectThatIsReleasedBeforeItsStartStaysASuspect()
    {
        await _stopWithRunningAsync("a").ConfigureAwait(false);
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        // The request takes the suspect after the call, and the stop gives it back before the handler starts.
        _ = await _receiveAsync(source, maxMessages: 1, maxWait: 0).ConfigureAwait(false);
        await Task.Delay(1_500).ConfigureAwait(false);
        await transport.DisposeAsync().ConfigureAwait(false);

        var next = _transport().CreateOrderedSource(_queue, _maximumDelivery);
        var suspect = await _receiveUntilAsync(next).ConfigureAwait(false);

        suspect.DeliveryCount.Should().Be(2, "one start and one stop used one attempt");
        await _sendAsync(_transport(), [("b", 2)]).ConfigureAwait(false);
        (await _receiveAsync(next, maxWait: 2).ConfigureAwait(false)).Should().BeEmpty("the suspect runs alone");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DeliveryThatNeverFinishesDoesNotStopTheOtherKeys(bool isSuspect)
    {
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, TimeSpan.FromSeconds(3));
        if (!isSuspect)
        {
            await _sendAsync(transport, [("b", 2)]).ConfigureAwait(false);
            (await _receiveAsync(source, maxMessages: 1).ConfigureAwait(false)).Should().ContainSingle();
        }

        await _stopWithRunningAsync("a").ConfigureAwait(false);
        var suspect = await _receiveUntilAsync(source).ConfigureAwait(false);
        _number(suspect).Should().Be(1, "the wait for a delivery that never finishes has a limit");
        if (!isSuspect)
            await suspect.CompleteAsync(default).ConfigureAwait(false);
        await _sendAsync(transport, [("c", 3)]).ConfigureAwait(false);

        _number(await _receiveUntilAsync(source).ConfigureAwait(false)).Should().Be(3);
    }

    [TestMethod]
    public async Task LostLockGivesTheKeyBackAndLaterSettlementsDoNothing()
    {
        await _deleteAsync().ConfigureAwait(false);
        await _management(lockSeconds: 5).EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered: true, default).ConfigureAwait(false);
        var transport = _transport();
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        await _sendAsync(transport, [("a", 1), ("a", 2)]).ConfigureAwait(false);
        var lost = (await _receiveAsync(source).ConfigureAwait(false)).Single();
        lost.LockedUntil.Should().BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(5), TimeSpan.FromSeconds(2));
        await Task.Delay(8_000).ConfigureAwait(false);

        var renew = async () => await lost.RenewLockAsync(default).ConfigureAwait(false);
        await renew.Should().ThrowAsync<MessagingLockLostException>().ConfigureAwait(false);
        var complete = async () => await lost.CompleteAsync(default).ConfigureAwait(false);
        await complete.Should().ThrowAsync<MessagingLockLostException>().ConfigureAwait(false);
        await complete.Should().ThrowAsync<MessagingLockLostException>().ConfigureAwait(false);

        var again = await _receiveUntilAsync(source).ConfigureAwait(false);
        (_number(again), again.DeliveryCount).Should().Be((1, 2));
        await again.RenewLockAsync(default).ConfigureAwait(false);
        await again.CompleteAsync(default).ConfigureAwait(false);
        _number(await _receiveUntilAsync(source).ConfigureAwait(false)).Should().Be(2);
    }

    [TestMethod]
    public async Task UnclaimedKeyIsGivenBackWhenHalfOfTheLockHasPassed()
    {
        await _deleteAsync().ConfigureAwait(false);
        await _management(lockSeconds: 10).EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered: true, default).ConfigureAwait(false);
        var away = _transport().CreateOrderedSource(_queue, _maximumDelivery);
        _ = await _receiveAsync(away, maxMessages: 1, maxWait: 0).ConfigureAwait(false);
        await _sendAsync(_transport(), [("a", 1)]).ConfigureAwait(false);
        await Task.Delay(1_500).ConfigureAwait(false);

        var other = _transport().CreateOrderedSource(_queue, _maximumDelivery);
        (await _receiveAsync(other, maxWait: 1).ConfigureAwait(false)).Should().BeEmpty("the first source has the key");

        (await _receiveUntilAsync(other).ConfigureAwait(false)).DeliveryCount.Should().Be(1);
        (await _receiveAsync(away, maxWait: 1).ConfigureAwait(false)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow(new byte[] { 9, 9, 9 })]
    [DataRow(new byte[] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })]
    public async Task RecordThatCannotBeReadIsIgnored(byte[] state)
    {
        var transport = _transport();
        await _sendAsync(transport, [("a", 1)]).ConfigureAwait(false);
        var client = _client();
        var session = await client.AcceptSessionAsync(_queue, "a").ConfigureAwait(false);
        await session.SetSessionStateAsync(BinaryData.FromBytes(state)).ConfigureAwait(false);
        await session.CloseAsync().ConfigureAwait(false);

        var delivery = await _receiveOneAsync(transport).ConfigureAwait(false);

        delivery.DeliveryCount.Should().Be(1);
        await delivery.CompleteAsync(default).ConfigureAwait(false);
        (await _recordsAsync(["a"]).ConfigureAwait(false)).Should().Be(0);
    }

    [TestMethod]
    public async Task DifferentKeysRunInParallel()
    {
        const int keys = 16;
        await _sendAsync(_transport(), Enumerable.Range(0, keys).Select(static key => ("key-" + key, key))).ConfigureAwait(false);
        var running = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = _host(_transport(), keys, async (delivery, ctk) =>
        {
            if (Interlocked.Increment(ref running) == keys)
                all.TrySetResult();
            await all.Task.WaitAsync(ctk).ConfigureAwait(false);
            await delivery.CompleteAsync(ctk).ConfigureAwait(false);
        });
        await using var __host = host.ConfigureAwait(false);

        await host.StartAsync(default).ConfigureAwait(false);

        await all.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        await host.StopAsync(default).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(ServiceBusFailureReason.QuotaExceeded)]
    [DataRow(ServiceBusFailureReason.ServiceCommunicationProblem)]
    public async Task FailedRecordStopsTheDeliveryUnlessTheQueueIsFull(ServiceBusFailureReason reason)
    {
        await _sendAsync(_transport(), [("a", 1)]).ConfigureAwait(false);
#pragma warning disable CA2000 // The transport owns the client and is disposed during test cleanup.
        var transport = new ServiceBusMessagingTransport(new FailingStateClient(_client(), reason));
#pragma warning restore CA2000
        _owned.Add(transport);
        var source = transport.CreateOrderedSource(_queue, _maximumDelivery);
        var receive = async () => await _receiveAsync(source, maxMessages: 1).ConfigureAwait(false);

        if (reason == ServiceBusFailureReason.QuotaExceeded)
        {
            var delivery = (await receive().ConfigureAwait(false)).Should().ContainSingle().Subject;
            await delivery.CompleteAsync(default).ConfigureAwait(false);
            return;
        }

        await receive.Should().ThrowAsync<ServiceBusException>().ConfigureAwait(false);
        (await _receiveOneAsync(_transport()).ConfigureAwait(false)).DeliveryCount.Should().Be(1, "no handler started");
    }

    [TestMethod]
    public async Task ManagementCreatesAnOrderedQueueAndTopic()
    {
        var management = _management(lockSeconds: 30);
        var queue = (await _administration.GetQueueAsync(_queue).ConfigureAwait(false)).Value;
        queue.RequiresSession.Should().BeTrue();
        queue.RequiresDuplicateDetection.Should().BeTrue();
        queue.DuplicateDetectionHistoryTimeWindow.Should().Be(TimeSpan.FromMinutes(5));
        queue.DeadLetteringOnMessageExpiration.Should().BeTrue();
        await management.EnsureTopicAsync(_orderedTopic(), "other", orderedSubscriber: false, default).ConfigureAwait(false);
        (await _administration.GetTopicAsync(_topic).ConfigureAwait(false)).Value.SupportOrdering.Should().BeTrue("a subscriber can start first");

        queue.DeadLetteringOnMessageExpiration = false;
        queue.DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(2);
        await _administration.UpdateQueueAsync(queue).ConfigureAwait(false);
        await management.EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered: true, default).ConfigureAwait(false);
        queue = (await _administration.GetQueueAsync(_queue).ConfigureAwait(false)).Value;
        queue.DeadLetteringOnMessageExpiration.Should().BeTrue();
        queue.DuplicateDetectionHistoryTimeWindow.Should().Be(TimeSpan.FromMinutes(2), "the operator owns the window");
    }

    [TestMethod]
    [DataRow(true, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(true, false, false, false)]
    [DataRow(false, true, false, false)]
    [DataRow(false, false, true, true)]
    public async Task ManagementReportsASettingThatServiceBusFixes(bool ordered, bool sessions, bool duplicates, bool starts)
    {
        await _deleteAsync().ConfigureAwait(false);
        await _administration.CreateQueueAsync(
            new CreateQueueOptions(_queue) { RequiresSession = sessions, RequiresDuplicateDetection = duplicates }).ConfigureAwait(false);

        var ensure = async () => await _management(lockSeconds: 30)
            .EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered, default).ConfigureAwait(false);

        if (starts)
            await ensure.Should().NotThrowAsync().ConfigureAwait(false);
        else
            (await ensure.Should().ThrowAsync<MessagingCompositionException>().ConfigureAwait(false))
                .Which.Diagnostic.Should().Be(MessagingCompositionDiagnostic.ImmutableEntitySettingMismatch);
    }

    [TestMethod]
    public async Task ManagementRefusesAnOrderedQueueWithPartitioning()
    {
        var management = new ServiceBusTransportManagement(_administration, new ServiceBusMessagingOptions { EnablePartitioning = true });

        var ensure = async () => await management
            .EnsureQueueAsync(_queue, _maximumDeliveryCount, _queue, ordered: true, default).ConfigureAwait(false);

        (await ensure.Should().ThrowAsync<MessagingCompositionException>().ConfigureAwait(false))
            .Which.Diagnostic.Should().Be(MessagingCompositionDiagnostic.TransportOptionsInvalid);
    }

    [TestMethod]
    public async Task OnlyTheOwnerTurnsOnTheOrderOfAnExistingTopic()
    {
        // The emulator reports SupportOrdering for every topic, so a stub stands for an older topic.
        var administration = new ExistingTopicAdministration(partitioned: false);
        var management = new ServiceBusTransportManagement(administration);

        await management.EnsureTopicAsync(_orderedTopic(), "other", orderedSubscriber: false, default).ConfigureAwait(false);
        var subscribe = async () => await management
            .EnsureTopicAsync(_orderedTopic(), _queue, orderedSubscriber: true, default).ConfigureAwait(false);
        (await subscribe.Should().ThrowAsync<MessagingCompositionException>().ConfigureAwait(false))
            .WithMessage("*'" + _topic + "'*'publisher'*");
        administration.Updates.Should().Be(0);

        await management.EnsureTopicAsync(_orderedTopic(), "publisher", orderedSubscriber: false, default).ConfigureAwait(false);
        await management.EnsureTopicAsync(_orderedTopic(), "publisher", orderedSubscriber: false, default).ConfigureAwait(false);
        administration.Updates.Should().Be(1);
        administration.Topic.SupportOrdering.Should().BeTrue();
        await subscribe.Should().NotThrowAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PartitionedTopicIsRefusedForAnOrderedSubscriberOnly()
    {
        var administration = new ExistingTopicAdministration(partitioned: true);
        var management = new ServiceBusTransportManagement(administration);

        await management.EnsureTopicAsync(_orderedTopic(), "publisher", orderedSubscriber: false, default).ConfigureAwait(false);
        var subscribe = async () => await management
            .EnsureTopicAsync(_orderedTopic(), _queue, orderedSubscriber: true, default).ConfigureAwait(false);

        (await subscribe.Should().ThrowAsync<MessagingCompositionException>().ConfigureAwait(false))
            .Which.Diagnostic.Should().Be(MessagingCompositionDiagnostic.ImmutableEntitySettingMismatch);
        administration.Updates.Should().Be(0);
    }

    [TestMethod]
    public void NativeSizeCountsTheKeyAndTheMessageId()
    {
        var headers = _headers("key", 1);
        var ordered = _transport().MeasureNativeHeaders(headers);
        headers.Remove(MessagingHeaders.OrderingKey);

        (ordered - _transport().MeasureNativeHeaders(headers)).Should().Be(
            MessagingHeaders.OrderingKey.Length + (2 * "key".Length) + headers[MessagingHeaders.MessageId].Length + (3 * 8));
    }

    private static MessagingTopicResource _orderedTopic()
    {
        return new MessagingTopicResource(_topic, "publisher") { Ordered = true };
    }

    private static MessagingProcessorHost _host(
        ServiceBusMessagingTransport transport,
        int workers,
        Func<IMessagingLockedDelivery, CancellationToken, Task> onDelivery,
        TimeSpan? shutdownTimeout = null)
    {
        return new MessagingProcessorHost(
            transport.CreateOrderedSource(_queue, _maximumDelivery),
            _queue,
            onDelivery,
            new MessagingProcessingOptions
            {
                InitialConcurrency = workers,
                MaximumConcurrency = workers,
                ReceiveWaitTime = TimeSpan.FromSeconds(1),
                ShutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(10)
            },
            null,
            null,
            null,
            null,
            ordered: true);
    }

    private static Dictionary<string, string> _headers(string key, int number)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MessagingHeaders.OrderingKey] = key,
            [MessagingHeaders.MessageId] = "message-" + number.ToString(CultureInfo.InvariantCulture),
            ["number"] = number.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static int _number(IMessagingLockedDelivery delivery)
    {
        return int.Parse(delivery.Headers["number"], CultureInfo.InvariantCulture);
    }

    private static async Task _sendAsync(ServiceBusMessagingTransport transport, IEnumerable<(string Key, int Number)> messages)
    {
        await transport.SendBatchAsync(
            _queue,
            false,
            [.. messages.Select(static message => new MessagingBatchEntry(_headers(message.Key, message.Number), default, null))],
            default).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<IMessagingLockedDelivery>> _receiveAsync(
        IMessagingMessageSource source,
        int maxMessages = 8,
        int maxWait = 10)
    {
        return await source.ReceiveBatchAsync(_queue, maxMessages, TimeSpan.FromSeconds(maxWait), default).ConfigureAwait(false);
    }

    private static async Task<IMessagingLockedDelivery> _receiveOneAsync(ServiceBusMessagingTransport transport)
    {
        // One request only, because more would take keys while the test does not call the source.
        return await _receiveUntilAsync(transport.CreateOrderedSource(_queue, _maximumDelivery), maxMessages: 1).ConfigureAwait(false);
    }

    private static async Task<IMessagingLockedDelivery> _receiveUntilAsync(IMessagingMessageSource source, int maxMessages = 8)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var batch = await source.ReceiveBatchAsync(_queue, maxMessages, TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
            if (batch.Count > 0)
                return batch.Should().ContainSingle().Subject;
        }
    }

    private static async Task<List<int>> _drainAsync(IMessagingMessageSource source, int count)
    {
        var numbers = new List<int>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (numbers.Count < count)
        {
            foreach (var delivery in await source.ReceiveBatchAsync(_queue, 8, TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false))
            {
                numbers.Add(_number(delivery));
                await delivery.CompleteAsync(default).ConfigureAwait(false);
            }
        }

        return numbers;
    }

    private static async Task _untilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (!condition())
            await Task.Delay(10, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>Starts message 1 of the key and stops the process before the settlement.</summary>
    private async Task _stopWithRunningAsync(string key)
    {
        var transport = _transport();
        var session = _transport();
        await _sendAsync(session, [(key, 1)]).ConfigureAwait(false);
        _number(await _receiveOneAsync(transport).ConfigureAwait(false)).Should().Be(1);
        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private ServiceBusTransportManagement _management(int lockSeconds)
    {
        return new ServiceBusTransportManagement(
            _administration,
            new ServiceBusMessagingOptions { LockDuration = TimeSpan.FromSeconds(lockSeconds) });
    }

    private ServiceBusClient _client()
    {
        var client = new ServiceBusClient(ServiceBusMessagingTransportConformanceTests._sharedDataPlaneConnectionString);
        _owned.Add(client);
        return client;
    }

    private ServiceBusMessagingTransport _transport()
    {
        var transport = new ServiceBusMessagingTransport(_client());
        _owned.Add(transport);
        return transport;
    }

    private async Task<int> _recordsAsync(IEnumerable<string> keys)
    {
        var records = 0;
        var client = _client();
        foreach (var key in keys)
        {
            var session = await client.AcceptSessionAsync(_queue, key).ConfigureAwait(false);
            if (await session.GetSessionStateAsync().ConfigureAwait(false) is not null)
                records++;
            await session.CloseAsync().ConfigureAwait(false);
        }

        return records;
    }

    private async Task<List<int>> _deadLettersAsync()
    {
        var receiver = _client().CreateReceiver(_queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        var numbers = new List<int>();
        while (await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false) is { } message)
        {
            numbers.Add(int.Parse((string)message.ApplicationProperties["number"], CultureInfo.InvariantCulture));
            await receiver.CompleteMessageAsync(message).ConfigureAwait(false);
        }

        return numbers;
    }

    private async Task _deleteAsync()
    {
        if ((await _administration.TopicExistsAsync(_topic).ConfigureAwait(false)).Value)
            await _administration.DeleteTopicAsync(_topic).ConfigureAwait(false);
        if ((await _administration.QueueExistsAsync(_queue).ConfigureAwait(false)).Value)
            await _administration.DeleteQueueAsync(_queue).ConfigureAwait(false);
    }

    /// <summary>Accepts real sessions whose state cannot be written.</summary>
    private sealed class FailingStateClient(ServiceBusClient inner, ServiceBusFailureReason reason) : ServiceBusClient
    {
        public override async Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(
            string queueName,
            ServiceBusSessionReceiverOptions options = null!,
            CancellationToken cancellationToken = default)
        {
            return new Receiver(
                await inner.AcceptNextSessionAsync(queueName, options, cancellationToken).ConfigureAwait(false),
                reason);
        }

#pragma warning disable CA2215 // The base has no connection to dispose.
        public override async ValueTask DisposeAsync()
#pragma warning restore CA2215
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class Receiver(ServiceBusSessionReceiver inner, ServiceBusFailureReason reason) : ServiceBusSessionReceiver
        {
            public override string EntityPath => inner.EntityPath;

            public override DateTimeOffset SessionLockedUntil => inner.SessionLockedUntil;

            public override Task<BinaryData> GetSessionStateAsync(CancellationToken cancellationToken = default)
            {
                return inner.GetSessionStateAsync(cancellationToken);
            }

            public override Task SetSessionStateAsync(BinaryData sessionState, CancellationToken cancellationToken = default)
            {
                throw new ServiceBusException("The write fails.", reason);
            }

            public override Task<ServiceBusReceivedMessage> ReceiveMessageAsync(
                TimeSpan? maxWaitTime = null,
                CancellationToken cancellationToken = default)
            {
                return inner.ReceiveMessageAsync(maxWaitTime, cancellationToken);
            }

            public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
            {
                return inner.CompleteMessageAsync(message, cancellationToken);
            }

            public override Task CloseAsync(CancellationToken cancellationToken = default)
            {
                return inner.CloseAsync(cancellationToken);
            }
        }
    }

#pragma warning disable CA2215 // The base types have no connection to close.
    /// <summary>Records the native batches instead of sending them.</summary>
    private sealed class RecordingClient : ServiceBusClient
    {
        public ConcurrentQueue<IReadOnlyList<ServiceBusMessage>> Batches { get; } = new();

        public override ServiceBusSender CreateSender(string queueOrTopicName)
        {
            return new Sender(Batches);
        }

        public override async ValueTask DisposeAsync()
        {
            await Task.CompletedTask.ConfigureAwait(false);
        }

        private sealed class Sender(ConcurrentQueue<IReadOnlyList<ServiceBusMessage>> batches) : ServiceBusSender
        {
            private readonly ConcurrentDictionary<ServiceBusMessageBatch, List<ServiceBusMessage>> _messages = new();

            public override async ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(
                CreateMessageBatchOptions options,
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask.ConfigureAwait(false);
                var messages = new List<ServiceBusMessage>();
                var batch = ServiceBusModelFactory.ServiceBusMessageBatch(0, messages);
                _messages[batch] = messages;
                return batch;
            }

            public override async Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask.ConfigureAwait(false);
                batches.Enqueue([.. _messages[messageBatch]]);
            }

            public override async ValueTask DisposeAsync()
            {
                await Task.CompletedTask.ConfigureAwait(false);
            }
        }
    }
#pragma warning restore CA2215

    /// <summary>Answers as a namespace whose topic exists and does not forward in order.</summary>
    private sealed class ExistingTopicAdministration(bool partitioned) : ServiceBusAdministrationClient
    {
        public TopicProperties Topic { get; private set; } = ServiceBusModelFactory.TopicProperties(
            _topic, 1024, false, TimeSpan.MaxValue, TimeSpan.MaxValue, TimeSpan.FromMinutes(1), true, EntityStatus.Active, partitioned);

        public int Updates { get; private set; }

        public override async Task<Azure.Response<TopicProperties>> CreateTopicAsync(CreateTopicOptions options, CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            throw new ServiceBusException("The topic exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        public override async Task<Azure.Response<TopicProperties>> GetTopicAsync(string name, CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return Azure.Response.FromValue(Topic, null!);
        }

        public override async Task<Azure.Response<TopicProperties>> UpdateTopicAsync(TopicProperties topic, CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            Updates++;
            Topic = topic;
            return Azure.Response.FromValue(topic, null!);
        }
    }
}
