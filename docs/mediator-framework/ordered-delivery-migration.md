# Move contracts to ordered delivery

This guide moves contracts of a running system to a participant with
[ordered delivery](messaging-processing.md#keep-the-messages-of-one-key-in-order) on Azure
Service Bus. First make sure that you need it. If each message carries the full state and a
version, do not move it, because it does not need ordered delivery
([alternatives](contract-design-checklist.md#order-of-messages)).

Do not change the queue, the topic or the contracts that are in use. Add new ones next to
them, and remove the old ones later:

1. [Add the new contracts](#1-add-the-new-contracts) with their own participant, queue and
   topics. Nothing sends them yet.
2. [Send the new contracts](#2-send-the-new-contracts) in place of the old ones. The old
   participant continues with what is still in its queue.
3. [Remove the old contracts](#3-remove-the-old-contracts) in a follow-up release, when
   nothing uses the old queue and topics.

Step 2 needs a short stop of the hosts that send the contracts. The new messages then wait
until the old queue is empty. You can [go back](#go-back) until step 3.

A new participant is necessary because Service Bus fixes sessions and duplicate detection
when it creates a queue, and a queue has the name of its participant. New contracts are
necessary because each message has one owner, and because an ordered queue refuses a message
without a key. A new event also gets a new topic, so the old topic does not change.

## Example

`shop-billing` handles `BookPayment` and the event `OrderChanged`. Both move. `PrintInvoice`
stays. The network is not shown.

```csharp
[Message]
public sealed record BookPaymentV2([property: OrderingKey] Guid OrderId, long Version, decimal Amount)
    : ICommand<BookPaymentV2>;

[Event]
public sealed record OrderChangedV2([property: OrderingKey] Guid OrderId, long Version, decimal Total)
    : ICommand<OrderChangedV2>;

[MessagingParticipant(
    Identity = "shop-orders",
    Publishes = new[] { typeof(OrderChanged), typeof(OrderChangedV2) },
    Serializers = new[] { SerializationProtocol.Json })]
public sealed partial class OrdersParticipant;

// Not changed. It handles what is still in the old queue.
[MessagingParticipant(
    Identity = "shop-billing",
    Processes = new[] { typeof(PrintInvoice), typeof(BookPayment) },
    Subscribes = new[] { typeof(OrderChanged) },
    Serializers = new[] { SerializationProtocol.Json },
    Retry = typeof(BillingRetryPolicy))]
public sealed partial class BillingParticipant;

[MessagingParticipant(
    Identity = "shop-billing-ordered",
    Processes = new[] { typeof(BookPaymentV2) },
    Subscribes = new[] { typeof(OrderChangedV2) },
    Serializers = new[] { SerializationProtocol.Json },
    Retry = typeof(BillingRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrderedBillingParticipant;
```

The order holds inside each destination. `BookPaymentV2` and `OrderChangedV2` have no order
between them. The informational rule [`ARKMSG033`](../analyzer-rules/ARKMSG033.md) reports
this. If your handlers need that order, send both as messages to the queue.

## 1. Add the new contracts

Change the code:

1. Add the new contracts with an `[OrderingKey]` that is not personal data and not a secret,
   and with a version. The version counts the messages of one key in one destination, which
   is the queue or one event type. The handler uses it to skip a message that it already
   applied, and to see a gap
   ([the cases](messaging-processing.md#keep-the-messages-of-one-key-in-order)). Do not
   compare it with the version of an old contract, because the count starts again. Copy the
   authorization and data classification attributes of the old contracts.
2. Add the ordered participant and its handlers, and add
   `MessagingCapabilities.OrderedDelivery` to `Requires` of the network. Give the
   participant its own host, because a host runs one participant. Its handlers can publish
   only its own events, so an event that a moved handler publishes also needs a new event.
3. Add the new event to `Publishes` of its publisher, next to the old one.
4. Add the new event to each participant that subscribes to the old one. A participant that
   needs no order gets it in `Subscribes` next to the old event. Do not remove the old event
   there. With a managed lifecycle, the host then deletes the old subscription and its
   messages when it starts.
5. Do not use `Defer` for the new contracts. It throws for an ordered queue.

If a Rebus host uses the declaration of this network, give that host its own declaration
first ([`ARKMF057`](../analyzer-rules/ARKMF057.md)). It cannot send to an ordered queue.

With a managed lifecycle, the hosts create the new queue, topics and subscriptions when they
start. With the `External` lifecycle, create them in your infrastructure code before the
release:

| Resource | Settings |
| --- | --- |
| New topic | `SupportOrdering`, no partitioning |
| New queue | `RequiresSession`, `RequiresDuplicateDetection`, `DeadLetteringOnMessageExpiration`, no partitioning, and a TTL |
| New subscription | The identity of the participant as its name, and `ForwardTo` the queue of the participant |
| New queue and its subscriptions | `MaxDeliveryCount`: `MaximumDeliveryCount` of the retry policy for a processor host, or two times that with second-level retries. For Azure Functions, use [1000](azure-functions.md#run-an-ordered-participant-in-functions). |

Deploy this release to all hosts, also to the outbox processors. The next step needs all of
them, because an outbox processor with an older package sends a message without its key.
An ordered queue refuses that message.

Set alerts on the dead-letter messages of the new queue, on the transfer dead-letter
messages of its subscriptions, on the age of its oldest message and on process restarts.

## 2. Send the new contracts

Change the code so that it sends and publishes the new contracts and not the old ones. Do
not change the events that the handlers of the old participant publish, because a
participant can publish only its own events.

The old queue and the new queue have no order between them. For some time, the old queue
still has messages of a key that also has messages in the new queue. Thus the ordered
participant waits until the old queue is empty:

1. Stop the host of the ordered participant. Its queue and subscriptions stay, and collect
   the new messages. The TTL of the queue must be longer than this wait.
2. Stop the hosts that send the old contracts, and then start them with the new release. Do
   not use a rolling update, because old and new messages of one key can then mix.
3. Wait until [nothing uses the old queue and topics](#when-the-old-queue-and-topics-are-not-used).
4. Start the host of the ordered participant.

### When the old queue and topics are not used

Nothing uses them when all of these are true at the same time:

- No host of an earlier release runs.
- The outbox table has no message of the old contracts.
- The subscriptions of the old events have no messages, also no dead-letter and no transfer
  dead-letter messages.
- The old queue has no active, scheduled, transfer or dead-letter messages of the old
  contracts. A deferred message can wait for `MaximumSchedulingDelaySeconds` of the network.
- Before step 3, the same is true for the queue of each other subscriber of the old events.

```bash
az servicebus queue show --name shop-billing --query countDetails \
  --namespace-name <namespace> --resource-group <group>
```

Look more than once, because a forward from a subscription to a queue takes time. The counts
of the queue include the other contracts of the participant, such as `PrintInvoice`. Peek the
queue and look at the `amf1-msg-type` property to see the difference. You cannot peek a
subscription that forwards, so use its counts.

Replay a dead-letter message of an old contract while the old participant runs.

## 3. Remove the old contracts

1. In a follow-up release, remove the old contracts, their handlers and their entries in
   `Processes`, `Publishes` and `Subscribes`. Remove the old participant too, if it has no
   other contract.
2. Do the checks of
   [the previous step](#when-the-old-queue-and-topics-are-not-used) again, directly before
   you deploy it.
3. Deploy it to all hosts. A host of an earlier release with a managed lifecycle creates its
   resources again when it starts.
4. Delete the old topics, and the old queue if its participant is gone. The framework never
   deletes queues and topics. A deleted topic takes its subscriptions with it. A deleted
   queue loses all its messages, so all its counts must be 0.

```bash
az servicebus topic delete --name <old-topic> \
  --namespace-name <namespace> --resource-group <group>
az servicebus queue delete --name <old-queue> \
  --namespace-name <namespace> --resource-group <group>
```

## Go back

After step 1, nothing sends the new contracts, so you can deploy the previous release.

After step 2, go back to the release of step 1 and not to an earlier one. It sends the old
contracts, and it still has the ordered participant and an outbox processor that knows the
key:

1. If the ordered participant still waits, finish step 2 first.
2. Stop the hosts that send the new contracts, and the host of the old participant.
3. Start the senders with the release of step 1. The old queue collects the old messages. Its
   TTL must be longer than this wait.
4. Wait until the outbox table has no message of the new contracts, and the ordered queue
   and its subscriptions have no messages, also no dead-letter and no transfer dead-letter
   messages.
5. Start the host of the old participant.
