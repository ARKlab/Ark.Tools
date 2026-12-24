# Ordered delivery by key

## Status

Accepted on 2026-12-23. The implementation is in review as stacked pull requests, and
this document has the corrections that the implementation showed. The delivery
sequence is in
[`ordered-delivery-plan.md`](../../plans/mediator-framework/ordered-delivery-plan.md).

## Intent

A participant can ask that messages about the same entity are handled one at a
time, in the order they were sent. Today it cannot: `MessagingProcessorHost`
dispatches the deliveries of a queue to parallel workers, and no transport
receives in groups.

Ordering is opt-in for each queue. The contract names the entity, the queue
definition asks for order, and the transport says if it can give it.

```csharp
[Message(Name = "change-order")]
public sealed record ChangeOrder
{
    [OrderingKey]
    public required Guid OrderId { get; init; }
    public required int Version { get; init; }
    public required decimal Quantity { get; init; }
}

[MessagingParticipant(
    Identity = "orders-ordered",
    Processes = [typeof(ChangeOrder)],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;

[MessagingNetwork(
    Members = [typeof(OrdersParticipant)],
    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery)]
public sealed partial class OrdersNetwork;
```

## Goals

- A queue definition turns ordering on. A network that does not require the
  capability behaves exactly as today. Inside a network that does, queues that are
  not ordered are provisioned and received from as today, and share the outbox rule
  below.
- The public API and the wire header use no broker's vocabulary.
- A transport that cannot give order is rejected at compile time when the code
  names the transport, and at startup in every other case.
- The same participant works in a processor host and in Azure Functions.
- Each delivery step can be released alone.

## Non-goals

- One order across the whole queue. Use one constant key to get it, and accept
  one message at a time.
- Exactly-once delivery. Delivery stays at-least-once.
- One order across several event contracts. See "What is guaranteed".
- To stop a key after a dead-letter until an operator acts.
- Ordering on the Rebus host.
- An SQS, RabbitMQ, Kafka or other new transport. They are studied here only to
  keep the contract neutral.
- A public API for broker-stored state of a key, such as Service Bus session state.
  The framework uses that state itself, see "Crashes".

## The name

The feature is **ordered delivery**, and the value that groups messages is the
**ordering key**.

| System | Its name | How order is switched on | Scope of the order |
| --- | --- | --- | --- |
| Azure Service Bus | session, `SessionId` | `RequiresSession`, only when the queue is created | [session](https://learn.microsoft.com/azure/service-bus-messaging/message-sessions) |
| Amazon SQS and SNS FIFO | message group, `MessageGroupId` | `FifoQueue`, only when the queue is created | [message group](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/FIFO-queues-understanding-logic.html) |
| Google Pub/Sub | ordering key, `ordering_key` | `enable_message_ordering` on the subscription | [ordering key](https://cloud.google.com/pubsub/docs/ordering) |
| Apache Pulsar | ordering key, or message key | `Key_Shared` subscription | [key](https://pulsar.apache.org/docs/concepts-messaging/#key_shared) |
| Apache Kafka | event key | always, through the partitioner | [partition](https://kafka.apache.org/documentation/#intro_concepts_and_terms), which many keys share |
| RabbitMQ | none for each key | single active consumer, with an exchange that hashes a key over several queues | [queue](https://www.rabbitmq.com/docs/queues#message-ordering), which many keys share |
| NATS JetStream | none for each key | a deterministic [subject partition](https://docs.nats.io/nats-concepts/subject_mapping) with one consumer and `MaxAckPending` of 1 | partition, which many keys share |

Pub/Sub and Pulsar already use "ordering key", and the words say what the value
is for. The other candidates were rejected:

- **Session** is a Service Bus word. It suggests a conversation or a login, and
  Service Bus also gives sessions features that this design does not offer.
- **Partition** means a shared bucket in Kafka and NATS. In this framework it is
  already the name of the Service Bus `EnablePartitioning` option.
- **Message group** is an SQS word. On a standard SQS queue the same
  `MessageGroupId` gives fairness between tenants and no order.

## What is guaranteed

For one ordered queue and one ordering key:

1. At most one delivery of the key is handed out at a time, across all instances,
   while its lock is held.
2. A delivery is handed out only after the previous one of the key was completed
   or dead-lettered. A retry therefore holds the key.
3. The order is the order in which one **destination** accepted the messages. All
   messages sent to the queue share one order. Each event contract has its own
   topic, and so its own order.

Point 3 is a limit of the topology. A participant publishes `OrderCreated` and then
`OrderCancelled` for one order. They go to two topics, each topic forwards on its
own, and the outbox sends to both at the same time. The cancellation can reach the
queue first. Changes that must stay in order together belong in one contract, for
example one `OrderChanged` event with a status, or in messages sent to the queue.
An ordered participant that receives from more than one destination gets a
compile-time informational message that names them.

4. A message that stops its process uses an attempt, like a message whose handler
   fails. After the last attempt it is dead-lettered without a call to the handler,
   and the next message of the key is delivered. No operator action is needed. A full
   Service Bus queue is an exception, see "Crashes".

What a handler must still expect:

- **A stale handler.** Instance A stalls and loses its lock. Instance B handles the
  same message and the next one. A then resumes and writes old data over new data.
  The handler's cancellation token fires when the loss is noticed, which can be too
  late. A handler that overwrites state must compare a version and skip an older
  message. Idempotency alone does not prevent this.
- **A gap after a dead-letter.** After the last attempt the message is
  dead-lettered and the next message of the key is delivered. The version shows the
  gap.
- **A late duplicate.** A sender retry can deliver 1, 2, 3, 1, 2, 3. Duplicate
  detection on the broker removes the repeat inside its time window only. See
  "Sending".
- **A late replay.** A dead-lettered message that is sent again joins the end of
  the key.
- **A slow neighbour.** The contract does not promise that a blocked key leaves
  every other key free. Service Bus and SQS do. A transport that maps keys to
  partitions blocks the keys that share the partition.
- **No order before the send.** Two concurrent sends for one key have no defined
  order. The application must serialise them, for example with a lock on the
  entity's row.

## How it works

### Declaring the key

`[OrderingKey]` marks one property of a `[Message]` or `[Event]` contract. The
key belongs to the contract because a published event carries one key, while each
subscriber decides if it wants order.

- Supported types are `string`, `Guid`, `int`, `long` and a value object over one
  of them. The property is not nullable.
- A key made from several values is a computed property that the serializer
  ignores.
- The generated registry reads the property directly and formats it with the
  invariant culture. There is no reflection.
- `MessagingBus` accepts keys of 1 to 128 printable ASCII characters without
  spaces. This is what both SQS and Service Bus take. An invalid key throws at the
  call, before anything reaches the outbox, so it cannot block the outbox later.
- Brokers and operators can read the key, so it must not be a direct identifier. The
  generator rejects every data classification except `[Pseudonymous]`, and every
  sensitive value object. It finds the classification in the same places as the
  compliance analyzer: the property, its type, the matching record parameter, the
  containing type, and the members that it overrides or implements. A key property
  without a public setter or `init` accessor must have `[Pseudonymous]` or
  `[NotPersonalData]`, because it can be computed from classified parts. Neither
  attribute permits a secret in a key.
- The framework does not write key values to logs, metrics, traces or exception
  messages. The Azure SDK and the Functions host can log the native session ID, so
  treat the key as visible in logs.

### The wire

`MessagingBus` writes the key to a new reserved header, `amf1-ordering-key`, when
the network requires `OrderedDelivery`. The outbox stores headers as they are, so
the key survives it. The transport copies the header to its native field. Without
the capability on the network, the header is not written and the message is the
same as today.

### Capability and validation

`MessagingCapabilities` gets `OrderedDelivery = 8`. A transport that reports it
promises the four points in "What is guaranteed".

| Check | When | How |
| --- | --- | --- |
| An ordered participant is in a network that does not require `OrderedDelivery` | Compile | `ARKMSG011`, the existing rule for undeclared capabilities |
| A contract that an ordered participant processes or subscribes to has no ordering key | Compile | New rule |
| A contract has several ordering keys, or one of an unsupported or classified type | Compile | New rule |
| An ordered participant receives from more than one destination | Compile, informational | New rule |
| The retry policy of an ordered participant allows fewer than 2 attempts, or `Retry` is missing | Compile | `ARKMSG017`, the existing rule for retry policies |
| The generator cannot read the number of attempts, for example from another assembly | Startup | The existing validation of the retry policy, with the higher minimum |
| The transport selected in `ConfigureArkMessaging` lacks a required capability | Compile | New analyzer rule, see below |
| The Functions binding of an ordered participant cannot give order, or `host.json` breaks it or is not visible to the generator | Compile | New rules in the Functions generator |
| A Rebus host is declared for a participant whose network requires `OrderedDelivery` | Compile | New rule in the Rebus generator |
| The transport is an instance, a wrapper or a runtime choice | Startup | The existing `MessagingNetworkOptions.Validate` |
| The transport reports the capability and has no ordered source | Startup | Composition throws. It never falls back to the unordered source |
| `EnablePartitioning` is set and the queue is ordered | Reconciliation | The resource management refuses to create the queue |
| An existing queue has the wrong session or partitioning flag, or an ordered queue has no duplicate detection | Reconciliation | `ImmutableEntitySettingMismatch` |
| A topic that an ordered participant subscribes to is partitioned | Reconciliation | `ImmutableEntitySettingMismatch` |
| The namespace tier has no ordering, such as Service Bus Basic | Reconciliation | The broker rejects the queue |
| The lifecycle is `External` | First receive | The broker refuses the receiver if the session flag is wrong. Nothing checks the other settings, so the infrastructure code owns them |
| `Defer` to an ordered queue | Call | Throws |

The compile-time transport check needs a static statement of what a transport
can do. A new attribute, `[MessagingTransportCapabilities(...)]`, goes on each
transport class and on each `Use...` method that selects one. The analyzer finds
the network in the same `ConfigureArkMessaging` call, either as `TNetwork` or as
the type whose `CreateOptions()` is passed. It then compares `Requires` with the
attribute. It covers every capability. For example, a network that requires
`PubSub` on Storage Queues fails only at startup today.

A test keeps the attribute equal to `Capabilities`. If the analyzer cannot see the
network or the transport, for example because the transport is a variable of type
`IMessagingTransport`, it reports nothing and startup decides.

### Sending

- `Send` and `Publish` do not change for the caller.
- `Defer` to an ordered queue throws. A delayed message is accepted now and
  delivered later, so it has no clear place in the order. SQS FIFO queues also
  refuse a delay for each message.
- A sender retry can put an old message after newer ones: the outbox sends 1, 2
  and 3, fails before it commits, and sends 1, 2 and 3 again. Ordered queues
  therefore use duplicate detection on the broker, keyed on `amf1-msg-id`, which is
  the same on every attempt.
- Duplicate detection has a time window. One poll commits all destinations or none,
  so a database outage, or one broken destination, repeats the sends of the others
  until it is repaired. When that takes longer than the window, the repeat is delivered.
  The version check in the handler covers it, and the window can be raised.

### Outbox

The peek statement uses `READPAST`, so it skips rows that another transaction has
locked. Two processors can therefore send one key out of order. In a test on SQL
Server, the first processor held rows 1 and 2 of a key while the second sent and
committed rows 3 and 4. A row that its producer has not committed yet can be
skipped in the same way.

The SQL context therefore keeps the order inside its peek. When the rows of a peek
contain an ordering key, the context rolls the peek back to a savepoint, takes an
exclusive lock on the outbox table for the length of the transaction, and reads the
rows again. If another processor has the lock, the poll returns no rows and the
existing empty-poll wait applies. Several instances then give availability and no
extra throughput. A peek that returns no key works as before.

- Nothing in the public API, the table or the registration of the processor changes.
  `Ark.Tools.Outbox` only knows the name of the `amf1-ordering-key` header.
- The SQL Server lock is `sp_getapplock` with the transaction as owner and
  `@LockTimeout = 0`. Return code `-1` means that another processor has the lock.
  Every other negative code throws, so that a wrong call does not look like an empty
  outbox. The resource name is made from a fixed prefix and the `OBJECT_ID` of the
  table, so two spellings of one table name give the same lock.
- The peek under this lock does not use `READPAST`. It waits for locked rows, so the
  rows leave in the order of their ID. A long application transaction, or another
  processor that sends rows without a key, then delays the poll, up to the SQL command
  timeout.
- The lock covers the whole table, so rows with different keys wait for each other. Rows
  without a key wait too when their batch contains a row with a key. A send
  that hangs holds the lock until the transport times out. Alert on the age of the oldest
  outbox row.
- A batch with a key is read twice, because the first peek is rolled back.
- The in-memory outbox follows the same rule. An outbox context that does not use one of
  these two gets no lock and no error, and so does a processor with an older
  `Ark.Tools.Outbox.SqlServer`. Such a table needs exactly one processor.

An optional context interface with an exclusive peek was rejected. Every wrapper of an
outbox context had to implement it, and the registration had to name the network.

Send all messages of a key through the outbox, or none of them. A direct send
overtakes rows that still wait in the outbox.

The in-memory transport, the outbox lock and the header must be in the same release: a
processor without the lock can reorder the rows of a key.

### Receiving

The rule is in the source, and `MessagingProcessorHost` keeps its loop: an ordered
source never returns a delivery while an earlier delivery of the same key is not
settled. An abandoned or expired message stays the first of its key and holds it,
also during a retry delay. If both are true, parallel workers cannot reorder a key,
and credits, lock renewal and drain work as they do now. Only prefetch and adaptive
concurrency change, see below.

"Settled" means that the broker accepted a complete, an abandon or a dead-letter.
If a settlement fails, the source gives up the lock of the key and reads nothing more
under it. The key is then taken again, by this or another instance, and starts with the
same message. If a renewal fails, the source keeps the key until the host has stopped the
handler and settles the delivery. This settlement fails, and it gives up the key. A new
attempt does therefore not start in this process next to the old handler.

A transport provides that source through an optional interface, in the way
`IMessagingBatchTransport` does for batches. The working name is
`IMessagingOrderedTransport`, with one method that returns an
`IMessagingMessageSource` for a queue. The method also receives the longest time of
one delivery, which the source needs after a [crash](#crashes). Composition uses it
when the participant is ordered.

The processor host calls the source from one loop. The source therefore keeps
several key requests open at the same time, returns as soon as some deliveries are
ready, and keeps the other requests for the next call. The host does not renew a key
that it did not receive yet. The source therefore releases a key that it got above
the count of the current call, or that waits for the next call longer than half of
the lock duration. It cancels the open requests when the receive token is cancelled.

Concurrency on an ordered queue is the lower of the worker count and the number of
keys that have messages. The host does not prefetch for an ordered participant, as
with a `PrefetchMultiplier` of 1. A delivery then starts when it is handed out, and
a crash uses no attempt of a message that only waits in a buffer. Adaptive
concurrency grows today only when messages wait in the buffer, which is now empty.
For an ordered participant it grows when all workers were busy at some time since
the last check.

### Retries and dead-lettering

The retry policy keeps its meaning. First-level and second-level attempts run on the
same delivery, so the key waits for all of them. With `N` attempts and second-level
retries, one bad message can hold its key for up to `2N + 1` handler runs, because
delivery `N` runs both levels. `MessagingFailFastException` dead-letters at once and
frees the key. Ordered participants should prefer a low attempt count.

An ordered participant needs at least 2 attempts. A crash, a shutdown, backpressure
and a lost lock also use an attempt, so with 1 attempt a crash or a deployment would
dead-letter every message in progress. The default policy has 1 attempt, so an
ordered participant sets `Retry`.

### Crashes

A message can stop its process, for example with a stack overflow or too much memory.
No code runs after that, so the attempt must be recorded before the handler starts.
SQS counts each receive and gives this for free. Service Bus does not count a session
that closes, and a process that stops closes its sessions. Without a solution, such a
message returns without limit and blocks its key.

An ordered source therefore has two duties:

- **Count each start.** Each start of a handler uses one attempt, also if the process
  stops, the connection is lost or the settlement fails. `DeliveryCount` stays the
  count of the broker, and the broker dead-letters the message at its maximum.
- **Run a suspect alone.** A crash also stops the other messages in progress, and
  the source cannot know which one was the cause. Each message whose last start has
  no settlement is a suspect. The source hands out a suspect only when no other
  ordered handler of the process runs, and hands out nothing else until the suspect
  is finished. Meanwhile it renews the lock of that suspect, cancels the open
  requests for keys and releases every other key that it has, also the key of
  another suspect. The message that causes the crash then loses its next attempts
  alone, and the others complete.

A delivery is finished when its first settlement call returned, also when the broker
refused it. A lost lock does not finish it, because its handler can still run. The
rule has a time limit, because a handler that ignores its cancellation token never
returns. The suspect then starts next to that handler, and after the same time the other
keys continue next to a suspect that never returns. The source stops waiting for a delivery that runs longer than the longest
time of one delivery. That is `MaximumHandlerDuration`, or twice that with
second-level retries, plus a margin for the payload and the settlement. Such a
handler then blocks its own key and one worker, as today, and not the whole process.

The guarantee has these limits:

- "Alone in the process" means alone among the deliveries of one ordered participant. Two
  ordered participants in one process do not wait for each other.
- When Service Bus throttles settlements, healthy messages have no settlement and become
  suspects. They then run one at a time until the settlements succeed. This is accepted.
- When the broker stores a start record but the process does not get the answer, the
  message uses an attempt without a handler run.
- The bad message stops its process once for each attempt. With `N` attempts and
  second-level retries, that is up to `2N` restarts. A sender that can put many such
  messages on the queue can keep a host busy with restarts. Alert on process restarts,
  on dead-letters and on the age of the oldest message.
- After a crash or a lost connection, the process handles the suspects one at a time,
  and its other keys wait. Other instances do not wait.
- A message that was on its last attempt when another message crashed the process is
  dead-lettered too. Use at least 3 attempts to make this unlikely.
- A crash that something else in the process causes, such as an unordered participant,
  still uses one attempt of each message in progress. Run ordered participants in their
  own process if this matters.
- If Service Bus refuses the start record because the queue is full, a crash is not
  counted until there is space again. This case is not verified. Alert on the size of
  the queue.
- If attempt `N` ends in a crash, the second-level handler does not run for that
  message. A lost lock has the same effect today.

### In-memory

`InMemoryMessagingTransport` reports the capability and applies the same rule, so
application tests exercise ordered participants without a broker.

### Service Bus

- **Send.** `SessionId` is set from the key, and `MessageId` from `amf1-msg-id`.
  Neither is set when the key header is absent. The size check counts both. One
  native batch holds one key only: the transport groups the messages of a
  destination by key. The
  [troubleshooting guide](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-troubleshooting-guide#troubleshoot-sender-issues)
  requires this for partitioned and session entities, although the emulator accepts
  several keys. A refused batch would block the outbox.
- **Queue.** An ordered identity queue is created with `RequiresSession` and
  `RequiresDuplicateDetection`, and a 5-minute duplicate detection window, the longest
  that the emulator accepts. Service
  Bus fixes both flags when the queue is created, so they must be right in the first
  release. The queue also gets dead-lettering on expiry, see below. The window can
  change later, up to 7 days, and startup leaves it as the operator set it. A queue
  that is not ordered may have duplicate detection, as today.
- **Topic.** `SupportOrdering` decides if a topic forwards in order, and its
  documented default is `false`. The framework does not set it today. A topic whose
  event has an ordering key is created with `true`, and an existing one is updated,
  in a network that requires the capability and has a managed lifecycle. Only the
  participant that owns the topic updates it. An ordered subscriber that finds the
  flag off fails with a message that names the topic and its owner. Other
  subscribers ignore the flag. This is a documented exception to the rule that
  existing topics are not changed. Subscriptions keep forwarding and do not use
  sessions themselves.
- **Receive.** The source accepts the next free session, takes one message, and
  closes the session after settlement. It releases a session that has no message, which
  the prototype saw once. Service Bus hands out a second message of a
  session while the first is still locked, so the limit of one is ours to apply. One
  accept for each message costs extra round trips on a busy key. It also needs no
  renewal of idle sessions and no rule against starvation. A later version can keep
  a busy session open if a measurement asks for it. `LockedUntil` and
  `RenewLockAsync` use the session lock.
- **Partitioning.** Service Bus does not guarantee order when it forwards to or from a
  partitioned entity. `ServiceBusTransportManagement` creates the queue from its own
  options, which many hosts build separately from the transport. The check is
  therefore there: it refuses an ordered queue when `EnablePartitioning` is set.
- **Crashes.** Before the source hands out a delivery, it writes a start record to
  the session state: a version, the sequence number of the message and its delivery
  count. The settlement of a delivery that was handed out, also an abandon, clears
  the record afterwards. A record that is still there for the same message means
  that the last start has no settlement, so the message is a suspect. If the
  delivery count is also still the same, Service Bus did not count that start. The
  source then abandons the message once, which raises the count or dead-letters the
  message, and receives again in the same session. This abandon keeps the record, so
  the message stays a suspect, also if the source releases it next. If the source
  receives another message, its start overwrites the record. This is correct whether
  or not Service Bus counts a crash, and a crash between any two steps counts one
  time. A key that is released before the handover uses no attempt.
- **Problems with the record.** A record that belongs to another message or cannot
  be read is ignored, and the next start overwrites it. If the write of the record
  fails, the source releases the key. If it fails because the queue is full, the
  source hands out the delivery without a record, because the queue must be able to
  drain. The first message that completes makes space for records again. It is not
  verified whether a full queue refuses the record, because the emulator does not
  let a queue fill up.
- **Cost of the record.** Three more calls for each message: one read, which runs
  together with the receive, one write before the handover and one clear after the
  settlement. On the emulator, with one message at a time, the median went from
  about 21 ms to about 32 ms for each message. Different keys pay it in parallel. If
  a process stops between the settlement and the clear, a message expires, or a
  crashed message is dead-lettered, the record stays under the key until its next
  message. Service Bus allows
  [1,000,000 session states](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-quotas#messaging-quotas)
  for each queue. To remove a record, open the session and clear its state.
- **Expiry.** When one message of a session expires, Service Bus expires the whole
  session, and drops it if dead-lettering on expiry is off, which is the default.
  The framework turns it on when it creates an ordered queue, and turns it on for an
  existing one. Set a time-to-live, and a retention period for the dead-letter
  queue, as the
  [contract checklist](../../mediator-framework/contract-design-checklist.md) requires.
- **Rights.** A managed lifecycle needs `Manage` rights at startup, for example to
  update a topic. To give hosts only `Send` and `Listen`, use the `External`
  lifecycle and set sessions, duplicate detection, dead-lettering on expiry,
  `SupportOrdering` and no partitioning in the infrastructure code. For an ordered
  participant in Azure Functions, also set `MaxDeliveryCount` to 1000 on the queue and
  its subscriptions, see "Azure Functions". Prefer this in production, because a host
  with `Manage` can also forward the messages of other entities to itself.

### Azure Functions

The generated trigger sets `IsSessionsEnabled = true` for an ordered participant.
The Functions host renews the session lock, as it renews message locks today. The
Storage Queue binding is a compile-time error.

The Functions host owns concurrency. `maxConcurrentCallsPerSession` defaults to 1,
and a higher value breaks the guarantee. The effect of dynamic concurrency is
documented in two ways: the
[concurrency guide](https://learn.microsoft.com/azure/azure-functions/functions-concurrency) says
that a session stays serial, and the
[`ServiceBusOptions` reference](https://learn.microsoft.com/dotnet/api/microsoft.azure.webjobs.servicebus.servicebusoptions.maxconcurrentcallspersession)
says that calls for each session are adjusted. Both settings are rejected for an
ordered participant: in `host.json` by the generator, which already reads that file
for Storage Queues, and in environment overrides at startup. The generator sees the
file only if the project lists it in `AdditionalFiles`, so an ordered host without
it is a build error.

The Functions host owns the receive loop too. Runs against the real host showed these
effects:

- The host keeps a session until it is idle for `sessionIdleTimeout`, one minute by
  default, and takes 8 sessions at a time. It reads the next message of the session after
  each call, also when the call did not settle its message.
- `ServiceBusSessionMessageActions.ReleaseSession` stops the next read. State calls still
  work after it in the same call. In a few cases, after two sessions of the host had the
  same key, the host accepted a release and still read the next message.
- A session outlives the worker process, because the host holds it.
- When the worker process stops, the host abandons the message of every call in progress.
  Until the new process is ready, it also fails and abandons each new call at once. In
  about 260 milliseconds, one crash used up to 8 native deliveries of a healthy message
  without a handler run. The native count is therefore not the number of attempts.
- An exception from the function makes the host abandon the message.
- Service Bus errors reach the worker as text. A full queue is found by
  `(QuotaExceeded)` in it. The worker extension refuses `null` as the state, so the record
  is cleared with an empty value, which Service Bus reads as no state.

The wrapper therefore works in this way:

- **It counts the attempts itself.** The record in the session state has the number of
  handler starts, positive while the handler runs and negative after it ended. A record
  that is still positive for the same message makes it a suspect. After the last attempt
  the wrapper dead-letters the message. The generator sets the native limit of the queue
  and its subscriptions to 1000. The emulator accepts 10 at most, so startup uses 10
  there, and several crashes in a row can dead-letter a healthy message on the emulator.
- **It releases the session at the end of every call.** The next session starts with the
  first message of the key. A record that names an earlier message shows that this message
  can still be in the open session. The call then releases the session once more, and a
  later message continues only if a new session starts with it. One gap stays: if a release
  fails or has no effect, and the worker process stops before the next call, a later message
  can come first. No run showed this. It is an exception to the guarantee. If
  each message carries the full state, the version comparison in the handler covers it. If
  messages carry changes, a handler that skips the older message loses its change. Such a
  handler must detect the missing version and recover, for example read the current state
  from the owner.
- **It holds the other calls while a suspect waits or runs.** They wait inside the call for
  the end of the suspect, then release their session and use no attempt. The host cannot
  be told to stop reading. An earlier version returned at once and left the messages in
  their sessions, because an abandon cost an attempt then. It lost the order when the
  worker process stopped, because the host continued the session with the next message.
- **On a full queue** it calls the handler without a record, like the source, and the native
  count limits the attempts.

`maxConcurrentCallsPerSession` must be 1, `prefetchCount` must be 0, and an instance must
have one worker process (`FUNCTIONS_WORKER_PROCESS_COUNT`,
`FUNCTIONS_WORKER_DYNAMIC_CONCURRENCY_ENABLED`), because suspects run alone in one process
only. A `sessionIdleTimeout` of some seconds is enough. It matters only when a release
failed.

The host renews the lock for `maxAutoLockRenewalDuration`, 5 minutes by default. One
delivery can run a handler for `MaximumHandlerDuration`, and for twice that time
with second-level retries. A suspect can wait as long before it runs. An ordered
participant therefore fails at startup if the renewal is shorter than two times the
longest time of one delivery, which includes a margin of one minute. The same rule applies to `functionTimeout`, which must
be set, because the host restarts the worker when a call takes longer. With the
default values the application must raise both, or lower `MaximumHandlerDuration`.
The generator cannot know the duration, so it writes the two `host.json` values into
the generated manifest. Startup applies the environment overrides and compares. A
value that means "no limit" is long enough.

### Rebus

`Rebus.AzureServiceBus` 10.7.1 can set `SessionId` on a send and cannot receive
sessions. A Rebus host in a network that requires `OrderedDelivery` is a
compile-time error.

### Storage Queues

The transport does not report the capability. Storage Queues offer no order and
no grouping, so every check above rejects it.

### API surface snapshot

`ArkApiSurface.txt` records the ordering key of a contract, and `OrderedDelivery`
of a participant. The fields appear only when they are used, so existing
baselines do not change.

## Turning it on for a system that already runs

A queue cannot be changed in place, and an ordered queue refuses a message
without a key. Use a new participant identity, which creates a new queue.

ORD-07 of the plan writes the step-by-step guide and runs it before it is published.
The guide must keep these rules:

- **Preparation is a release of its own.** Each `Defer` of a contract that moves is
  replaced, and its last scheduled message is delivered, which can take up to
  `MaximumSchedulingDelay`. Rebus hosts are on another network. The new queue, and
  each topic that it subscribes to, is not partitioned.
- **The move stops all traffic that sends or publishes a contract that moves.** Two
  queues have no common order. A worker that publishes from a handler is such a
  sender. A host that contains the outbox processor keeps running without traffic
  until the outbox is empty.
- **The previous release drains first.** Each outbox that can hold these contracts,
  the subscriptions to the moved events and the old queue have no messages of the
  moved contracts, and the dead-letter and transfer dead-letter queues are handled
  or saved. Then every host of the previous release stops that uses such an outbox,
  sends these contracts or receives from the old queue, also the outbox processors
  of other networks. The old participant starts again only on the new release, and
  only if it keeps other contracts. On the previous release, its startup would
  create the old subscriptions again.
- **No sender, publisher or outbox processor of the new release starts too early.**
  First, `SupportOrdering` is on for the topics, set by the operator or the
  infrastructure code, the new queue and its subscriptions exist, and the old
  subscriptions to the moved events are gone. Before that, an event is lost or goes to
  the old queue. Creating the new queue and subscriptions is the startup of the ordered
  receiver, or the infrastructure code with the `External` lifecycle.
- **The old queue is deleted last**, when it is empty and only if its participant has no
  other contract. The framework never deletes queues.

If a publisher without the key publishes to an ordered subscriber, Service Bus
dead-letters the message on the subscription. Alert on the dead-letter count and on
`TransferDeadLetterMessageCount` of the subscriptions during the change.

To replay a dead-lettered message, give it a new native `MessageId`. A replay with
the old one inside the duplicate detection window is accepted and dropped.

The steps are in
[Move contracts to an ordered queue](../../mediator-framework/ordered-delivery-migration.md).

## Evidence

Checked on 2026-12-23 with `Azure.Messaging.ServiceBus` 7.21.0, the Service Bus
emulator 2.0.1 and the SQL Server image from `docker-compose.yml`:

| Question | Result |
| --- | --- |
| Can the emulator create and receive from a queue with sessions and duplicate detection? | Yes |
| Does topic forwarding to a session queue keep order? | Yes, 200 messages over 5 keys. The emulator reports `SupportOrdering = true` by default, unlike the documentation, so this does not prove a topic without the flag |
| Does duplicate detection on the queue drop a duplicate published to the topic? | Yes |
| Does one batch accept several keys? | Yes on the emulator. The documentation says no, so the design does not use it |
| Which message follows an abandon? | The same one, then the next after the last attempt |
| Can one session hand out two locked messages? | Yes |
| Does the delivery count rise when a process is killed while it holds a session? | No, after 4 kills it was still 1. The same for a session closed without a settlement |
| Does the start record end a crash loop? | Yes. A prototype ran 8 keys at once with 3 attempts, and the first message of one key killed the process. Without the record it still looped after 8 crashes and handled nothing. With the record the message was dead-lettered after 3 crashes, and the 23 other messages were handled in order, with one instance and with two |
| What if suspects do not run alone? | The 7 messages that ran next to the bad one were dead-lettered with it |
| Do 8 settlements that fail at once block the process? | No, all 24 messages were handled |
| Is each start counted one time? | Yes, for a close in the handler, a release before the handler, an abandon and a lost lock, in one sequence |
| Can a source with a lost lock still write the session state? | No, the call throws |
| Is a replay with the same `MessageId` dropped? | Yes |
| Can a receiver without sessions open a session queue, or the reverse? | No, both throw `InvalidOperationException` |
| Does a full queue refuse the start record? | Not verified. The emulator throttled the sender with `ServiceBusy` after 46 MB and never reported a full queue |
| Does a cancelled request for the next session keep a key locked? | No, on the emulator |
| Does `ReleaseSession` in Azure Functions stop the next read? | Yes, with worker extension 5.24.0 and Core Tools 4.17, with the exception in "Azure Functions" |
| Can two outbox processors reorder one key? | Yes. `sp_getapplock` prevents it |

All tests use the emulator. The design assumes that the Service Bus service behaves in
the same way.

Not checked: a write of the session state on a full queue, an update of `SupportOrdering`
on an existing topic, and a forwarded message without a key (the emulator timed out, so the
statement above comes from the documentation).

## Constraints

- No changed defaults and no behaviour change for a queue, network or contract
  that does not opt in.
- New members on public interfaces have default implementations, so existing
  implementations still compile. The default of a management member throws when order
  is requested, because a queue created without order cannot be changed.
- AOT and trimming rules are the same as in the rest of the messaging packages.
- Every public member has XML documentation. Every pull request updates its own
  consumer documentation and `CHANGELOG.md`.

## Rejected approaches

- **A key selector on the participant.** The broker field is set once, by the
  publisher, so two subscribers could not select different keys.
- **A key argument on `Send` and `Publish`.** A call without it could not be found at
  compile time.
- **Keyed scheduling inside `MessagingProcessorHost`.** It orders one instance
  only. A second instance would still receive the next message of the key.
- **One topic for each publisher.** It would give one order across the events of a
  publisher. It also needs a filter on every subscription, and it moves every
  existing topic. Reconsider it if one contract for each ordered stream is not
  enough in practice.
- **Order on by default, or detected from the contract.** The queue must be
  created for it, and ordering lowers throughput.
- **`ServiceBusSessionProcessor`.** It brings its own pump, concurrency and lock
  renewal. The [throughput design](messaging-throughput-prd.md) rejected the plain
  processor for the same reason.
- **A stop on the first dead-letter.** The operator would have to unblock each
  key by hand. It can be added later as a retry policy choice.
