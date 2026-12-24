# Move contracts to ordered delivery

This guide moves contracts of a running system to a participant with
[ordered delivery](messaging-processing.md#keep-the-messages-of-one-key-in-order) on Azure
Service Bus.

Do not change the queue, the topic or the contracts that are in use. Add new ones next to
them, let the code send the new contracts, and remove the old ones in a later release:

1. [Release the new contracts](#1-release-the-new-contracts) with their own participant,
   queue and topics. The old participant continues to work.
2. [Wait until the old queue and topics are not used](#2-wait-until-the-old-path-is-not-used).
3. [Remove the old contracts](#3-remove-the-old-contracts) in a follow-up release.

The system does not stop, and you can [go back](#go-back) until step 3.

A new participant is necessary because Service Bus fixes sessions and duplicate detection
when it creates a queue. A queue has the name of its participant. New contracts are
necessary because an ordered queue refuses a message without a key, and because each
message must have one owner. A new event also gets a new topic, so the old topic and its
subscribers do not change.

## Example

`shop-billing` handles `BookPayment` and the event `OrderChanged`. Both move. `PrintInvoice`
stays.

```csharp
[Message]
public sealed record BookPaymentV2([property: OrderingKey] Guid OrderId, long Revision, decimal Amount)
    : ICommand<BookPaymentV2>;

[Event]
public sealed record OrderChangedV2([property: OrderingKey] Guid OrderId, long Revision, decimal Total)
    : ICommand<OrderChangedV2>;

[MessagingParticipant(
    Identity = "shop-orders",
    Publishes = new[] { typeof(OrderChanged), typeof(OrderChangedV2) })]
public sealed partial class OrdersParticipant;

// Not changed. It handles what is still in the old queue.
[MessagingParticipant(
    Identity = "shop-billing",
    Processes = new[] { typeof(PrintInvoice), typeof(BookPayment) },
    Subscribes = new[] { typeof(OrderChanged) },
    Retry = typeof(BillingRetryPolicy))]
public sealed partial class BillingParticipant;

[MessagingParticipant(
    Identity = "shop-billing-ordered",
    Processes = new[] { typeof(BookPaymentV2) },
    Subscribes = new[] { typeof(OrderChangedV2) },
    Retry = typeof(BillingRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrderedBillingParticipant;
```

The order holds inside each destination. `BookPaymentV2` and `OrderChangedV2` have no order
between them. The informational rule [`ARKMSG033`](../analyzer-rules/ARKMSG033.md) reports
this. If your handlers need that order, send both as messages to the queue.

## 1. Release the new contracts

### Change the code

1. Add the new contracts with an `[OrderingKey]` and a version. The sender increases the
   version for each change of the key. The handler uses it to skip an older message and to
   see a gap ([the cases](messaging-processing.md#keep-the-messages-of-one-key-in-order)).
2. Add the ordered participant and its handlers, and add
   `MessagingCapabilities.OrderedDelivery` to `Requires` of the network. Keep the old
   contracts, their handlers and the old participant as they are.
3. Add the new event to `Publishes` of its publisher. Keep the old event there while a
   participant subscribes to it.
4. Send and publish the new contracts in place of the old ones. If a subscriber of the old
   event cannot move in this release, publish both events until it can. Each subscriber
   subscribes to only one of them. A subscriber that needs no order can subscribe to the
   new event too.
5. Do not use `Defer` for the new contracts. It throws for an ordered queue.

Hosts that use Rebus belong to a different network and cannot send to an ordered queue.

### Decide what happens while both queues have messages

The old queue and the new queue have no order between them. For some time, the old queue
still has messages of a key that also has messages in the new queue.

| Your messages | What to do |
| --- | --- |
| Each old and each new message carries the full state and the version | Run both participants at the same time. Both handlers use the same version check, so an older message changes nothing. |
| A message is a step or a change that needs the one before it, or the old contract has no version | Let the ordered participant wait until the old queue is empty. New messages wait in the new queue, and no sender stops. |

### Deploy

Use this order:

1. The outbox processors, also if they are a separate application. Several processors with
   older packages do not keep the order, and nothing reports it
   ([details](host-setup-and-composition.md#host-the-native-sql-outbox-processor-separately)).
2. The receivers. With a managed lifecycle, the start of the ordered participant creates
   its queue, the new topics and its subscriptions. With the `External` lifecycle, create
   them first ([settings](#settings-for-the-external-lifecycle)). An event that is
   published before its subscription exists is lost for this participant.
3. If the ordered participant must wait, stop its host again after this first start. The
   queue and the subscriptions stay, and collect the new messages.
4. The senders and the publishers. If the ordered participant must wait, stop the old
   instances before you start the new ones. If not, a rolling update is correct.
5. If the ordered participant waits, start it when the old queue is empty and no old
   sender runs. Use the checks of
   [step 2](#2-wait-until-the-old-path-is-not-used) for the contracts that move. The TTL of
   the new queue must be longer than this wait.

Set alerts on the dead-letter messages of the new queue, on the transfer dead-letter
messages of its subscriptions, on the age of its oldest message and on process restarts.

### Settings for the `External` lifecycle

Set these in your infrastructure code. Do not enable partitioning on the queue or the
topics.

| Resource | Settings |
| --- | --- |
| New topic | `SupportOrdering` |
| New queue | `RequiresSession`, `RequiresDuplicateDetection`, `DeadLetteringOnMessageExpiration` |
| New queue and its subscriptions | `MaxDeliveryCount`: `MaximumDeliveryCount` of the retry policy for a processor host, or two times that with second-level retries. For Azure Functions, use [1000](azure-functions.md#run-an-ordered-participant-in-functions). |

## 2. Wait until the old path is not used

The old path is not used when all of these are true at the same time:

- No host of the previous release runs, and no code sends or publishes the old contracts.
- The outbox table has no message of the old contracts.
- The subscriptions of the old events have no messages, also no dead-letter and no transfer
  dead-letter messages.
- The old queue has no active, scheduled, transfer or dead-letter messages of the old
  contracts. A deferred message can wait for `MaximumSchedulingDelaySeconds` of the network.

```bash
az servicebus queue show --name shop-billing --query countDetails \
  --namespace-name <namespace> --resource-group <group>
```

Look more than once, because a forward from a subscription to a queue takes time. The counts
of the queue include the other contracts of the participant, such as `PrintInvoice`. Peek the
messages of the queue to see the difference. You cannot peek a subscription that forwards, so
use its counts. The Service Bus emulator always reports 0.

You can replay a dead-letter message of an old contract while the old participant runs. If
the ordered participant waited and is now in operation, treat such a replay as an old
message that comes late.

## 3. Remove the old contracts

1. In a follow-up release, remove the old contracts, their handlers and their entries in
   `Processes`, `Publishes` and `Subscribes`. Remove the old participant too, if it has no
   other contract.
2. Deploy it to all hosts. A host of the previous release with a managed lifecycle creates
   its resources again when it starts.
3. Delete the old topics, and the old queue if its participant is gone. The framework never
   deletes queues and topics. A deleted topic takes its subscriptions with it.

```bash
az servicebus topic delete --name <old-topic> \
  --namespace-name <namespace> --resource-group <group>
az servicebus queue delete --name <old-queue> \
  --namespace-name <namespace> --resource-group <group>
```

## Go back

Until step 3 of this guide, the old participant, its queue and the old topics are still
there:

1. Deploy the previous release of the senders and the publishers.
2. Keep the ordered participant in operation until its queue and its subscriptions are
   empty. If a message is a step or a change that needs the one before it, stop the old
   participant during that time.
