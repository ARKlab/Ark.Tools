# Move contracts to an ordered queue

This guide moves contracts of a running system from a queue without order to a
participant with [ordered delivery](messaging-processing.md#keep-the-messages-of-one-key-in-order)
on Azure Service Bus. Use it when the system is in production and must lose no message.
In a development environment, delete the queue and start again.

Service Bus fixes sessions and duplicate detection when it creates a queue, so the ordered
contracts need a new queue. A queue has the name of its participant. The move therefore
adds a participant, and the old one keeps the other contracts.

The example moves `BookPayment` and the event `OrderChanged` from `shop-billing` to the new
participant `shop-billing-ordered`. `PrintInvoice` stays.

```csharp
[MessagingParticipant(
    Identity = "shop-billing",
    Processes = new[] { typeof(PrintInvoice) },
    Retry = typeof(BillingRetryPolicy))]
public sealed partial class BillingParticipant;

[MessagingParticipant(
    Identity = "shop-billing-ordered",
    Processes = new[] { typeof(BookPayment) },
    Subscribes = new[] { typeof(OrderChanged) },
    Retry = typeof(BillingRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrderedBillingParticipant;
```

The order holds inside each destination. `BookPayment` and `OrderChanged` have no order
between them. The informational rule [`ARKMSG033`](../analyzer-rules/ARKMSG033.md) reports
this. If your handlers need that order, send both as messages to the queue.

The two releases cannot run at the same time. A sender of the old release sends to the old
queue without a key, and a sender of the new release sends to the new queue. The two queues
have no order between them. Plan a maintenance window for the time that the old queue needs
to become empty.

## 1. Prepare the system

Do this in an earlier release, while the old queue is still in use:

1. Make the handlers compare a version, and skip an older message. Order does not replace
   this check ([the cases](messaging-processing.md#keep-the-messages-of-one-key-in-order)).
2. Replace `Defer` for the contracts that move. It throws for an ordered queue.
3. Wait until the last deferred message was delivered. This takes
   `MaximumSchedulingDelaySeconds` of the network at most.
4. Look at the topics of the events that move. A partitioned topic cannot forward in order,
   and Service Bus fixes this when it creates the topic. Plan to recreate such a topic
   after step 2, with all its subscriptions.
5. Find each host that sends a contract that moves or publishes an event that moves. A
   handler or a scheduled job can send too. Hosts that use Rebus belong to a different
   network and cannot send to an ordered queue.

Then build the release with the order:

1. Add `[OrderingKey]` to the contracts, declare the new participant, and add
   `MessagingCapabilities.OrderedDelivery` to `Requires` of the network.
2. Register the outbox processor with the network:
   `AddArkMessagingOutboxProcessor<ShopNetwork>(...)`. Without the network, it stops at the
   first message that has a key. If you wrap the outbox context, the wrapper must implement
   `IOutboxExclusiveContext`
   ([details](host-setup-and-composition.md#host-the-native-sql-outbox-processor-separately)).
3. Do not set `EnablePartitioning` in the transport of the new participant. Do not change it
   for the old one, because startup compares it with the existing queue.

## 2. Stop the traffic

1. Stop the senders and the scheduled jobs. Keep the receivers of the old release in
   operation, and also its outbox processors.
2. Wait until the outbox table is empty.
3. Wait until the queues are empty, in the order of the flow. In the example, first the
   queue of the publisher of `OrderChanged`, then `shop-billing`. Look at these counts:
   - active, scheduled and transfer messages of each queue
   - messages of each subscription of the events that move
   - dead-letter and transfer dead-letter messages of these queues and subscriptions

   Look more than once, because a forward from a subscription to a queue takes time. The
   Service Bus emulator always reports 0. Peek the messages there.

   Replay or delete each dead-letter message now, while the old hosts run. It has no
   ordering key, so an ordered queue refuses it after the move.

   Then look at the outbox table again, because a handler can write new rows. Continue only
   when the outbox table, the queues and the subscriptions are empty at the same time.
4. Stop all hosts of the old release, also the outbox processors of the network.

```bash
az servicebus queue show --name shop-billing --query countDetails \
  --namespace-name <namespace> --resource-group <group>
```

You can still go back at this point. Start the hosts of the old release again.

## 3. Change the topology

1. Turn on `SupportOrdering` on each topic whose event has an ordering key. The first
   start of the publisher also does this with a managed lifecycle, but the publisher starts
   later than the ordered subscriber here.

   ```bash
   az servicebus topic update --name <topic> --enable-ordering true \
     --namespace-name <namespace> --resource-group <group>
   ```

2. Remove the subscription of the old participant to each event that moves. If it stays, the
   old queue gets each event too, and its host has no handler for it. With a managed
   lifecycle, the start of the old participant on the new release also removes it.
3. With the `External` lifecycle, create the new queue and its subscriptions in your
   infrastructure code. Set `RequiresSession`, `RequiresDuplicateDetection` and
   `DeadLetteringOnMessageExpiration` on the queue, and no partitioning. Set
   `MaxDeliveryCount` on the queue and on its subscriptions. For a processor host, use
   `MaximumDeliveryCount` of the retry policy, or two times that with second-level retries.
   For Azure Functions, use
   [1000](azure-functions.md#run-an-ordered-participant-in-functions).

## 4. Start the new release

1. Start the ordered participant. With a managed lifecycle, this creates its queue and its
   subscriptions. An event that is published before that is lost for this participant.
2. Start the other receivers, also the old participant.
3. Make sure that the new queue has sessions, and that each topic has the new subscription
   and not the old one.
4. Start the outbox processors, and then the senders and the scheduled jobs.
5. Set alerts on the dead-letter messages of the new queue, on the transfer dead-letter
   messages of its subscriptions, on the age of its oldest message and on process restarts.

Delete a queue that nothing uses any more last, after the new release was in operation for
some time.

## Go back

Before step 4.4, no message was sent to the new queue yet. Stop the new hosts and continue
with step 3 of this list. After step 4.4, the new queue has messages that the old release
does not read:

1. Stop the senders and the scheduled jobs. Keep the receivers and the outbox processors
   of the new release in operation.
2. Wait until the outbox table, the queues and the subscriptions are empty, as in
   [Stop the traffic](#2-stop-the-traffic). Then stop all hosts of the new release.
3. Delete the subscriptions of the ordered participant. If they stay, its queue gets each
   event and nothing reads it.
4. Start the receivers of the old release first. With a managed lifecycle, this creates the
   old subscriptions again. With the `External` lifecycle, create them before the start.
5. Start the outbox processors, the senders and the scheduled jobs of the old release.
