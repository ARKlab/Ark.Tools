# Ordered delivery plan

Status: accepted on 2026-12-23, in progress.

**What changes:** a participant queue can ask for ordered delivery by key, and a
transport that cannot give it is rejected, at compile time where the code names
the transport.

**Design:** [`ordered-delivery.md`](../../design/mediator-framework/ordered-delivery.md)

## Landing order

| PR | One change | Depends on | Status |
| --- | --- | --- | --- |
| ORD-01 | Compile-time check of the capabilities of the selected transport | none | in review, #1369 |
| ORD-02 | Ordering vocabulary, topology rules, and rejection on every host | none | in review, #1370 |
| ORD-03 | Key header and in-memory ordered delivery | ORD-02 | in review, #1371 |
| ORD-04 | One active outbox processor for messages with a key | ORD-02 | in review, #1372 |
| ORD-05 | Service Bus send, provisioning and receive | ORD-01, ORD-03, ORD-04 | in review, #1373 |
| ORD-06 | Azure Functions trigger | ORD-05 | in review, #1374 |
| ORD-07 | Sample and migration guide | ORD-06 | in review, #1376 |
| ORD-08 | Strict order question in the agent skill and its checklist | ORD-07 | in review, #1378 |

```mermaid
graph LR
    ORD-01 --> ORD-05
    ORD-02 --> ORD-03
    ORD-02 --> ORD-04
    ORD-03 --> ORD-05
    ORD-04 --> ORD-05
    ORD-05 --> ORD-06
    ORD-06 --> ORD-07
    ORD-07 --> ORD-08
```

The graph shows what each item needs. The pull requests are one linear stack in the order
of the table: each one is based on the one before it, so its diff shows only its own
changes.

The feature is safe to release after any of them, with one exception: ORD-03 and ORD-04
must be in the same release, because ORD-03 writes the key to outbox rows. Until a transport reports
`OrderedDelivery`, a network that requires it fails at startup. ORD-02 also makes
both Functions bindings and the Rebus host compile-time errors, and ORD-06 lifts
the Service Bus one.

## Rules for every PR

- A network that does not require `OrderedDelivery` keeps its behaviour, native
  messages and provisioning options. The existing messaging tests pass unchanged.
- New members on public interfaces have default implementations. A default that cannot
  give the requested order throws.
- Each new diagnostic gets a page in `docs/analyzer-rules/`, a line in
  `docs/analyzers.md`, a line in `AnalyzerReleases.Unshipped.md` and a generator test
  for the error and the valid case. Take the next free number at that time.
- Each PR updates `CHANGELOG.md` and the consumer documentation of what it ships.
- Build with `dotnet build` and 0 warnings. Run the focused tests of the PR.
- Benchmarks run on one machine, `master` first, then the branch.

## Review focus

1. Two instances on one ordered queue: the next message of a key never starts while
   the previous one is locked by the other instance.
2. A lost lock in the middle of a handler: the same message comes back before the next
   one of its key.
3. A complete that fails, followed by an abandon that fails: the source closes the
   session and does not read the next message under it.
4. An accept call that is pending at shutdown, longer than the receive wait time, or
   above a credit count that was lowered: no key stays locked until its lock
   expires. A pending accept survives between receive calls.
5. More active keys than workers, with a constant flow on some: every key
   progresses.
6. An outbox poll that fails after the broker accepted part of it: inside the duplicate
   detection window, the retry does not deliver an old message after a newer one.
7. A message that kills its process, next to other keys: it is dead-lettered after
   the last attempt, and no other message that has an attempt left is.
8. The adaptive concurrency controller with fewer active keys than workers: it does
   not keep adding workers that have no key.

---

## ORD-01 Compile-time transport capability check

- [ ] **Depends on:** nothing. It is useful without ordering: a network that
  requires `PubSub` on Storage Queues becomes a build error.
- [ ] **Files:** new `MessagingTransportCapabilitiesAttribute.cs` in
  `Ark.Tools.MediatorFramework`; new analyzer in
  `Ark.Tools.MediatorFramework.Generators`, next to `ContractSolidKindAnalyzer.cs`;
  the three transport classes; `FluentMessagingComposition.cs`;
  `AzureFluentMessagingCompositionExtensions.cs`.
- [ ] **Change:** put the attribute on each transport class and each `Use...` method
  that selects a transport. The analyzer finds the selection inside
  `ConfigureArkMessaging` and compares it with `Requires` of the network, which is
  `TNetwork` or the type whose `CreateOptions()` is passed. For `Use(transport)` it
  reads the attribute from the static type of the argument.
- [ ] **Result:** a build error on the `Use...` call that names the network, the
  transport and the missing capabilities.
- [ ] **Unit:** missing capability, all capabilities present, both
  `ConfigureArkMessaging` overloads, network from another assembly, transport typed as
  `IMessagingTransport` (no diagnostic), and a test that the attribute equals
  `Capabilities` for every transport.
- [ ] **Live:** in `Ark.MediatorFramework.AotSample`, which has the generic call and an
  inline transport, select a transport that lacks a capability of its network. The build
  must fail with the new diagnostic. Revert it, and the build must pass.
- [ ] **Perf:** skip. The analyzer runs only on calls to `ConfigureArkMessaging`.

## ORD-02 Ordering vocabulary and topology rules

- [ ] **Depends on:** nothing.
- [ ] **Files:** new `OrderingKeyAttribute.cs`; `MessagingParticipantAttribute.cs`;
  `MessagingCapabilities.cs`; `MessagingNetworkGenerator.cs`;
  `MessagingContractTopologyValidator.cs`; `MessagingContractRegistry.cs`;
  `MessagingParticipantDescriptor.cs`; `ApiSurfaceGenerator.cs`; the Functions and
  Rebus generators.
- [ ] **Change:** add `[OrderingKey]`, `OrderedDelivery` on the participant and
  `MessagingCapabilities.OrderedDelivery = 8`. The generated registry exposes the
  key of a contract and whether its destination queue is ordered. Extend
  `ARKMSG011`, and `ARKMSG017` to at least 2 attempts and a `Retry` for an ordered
  participant, with the same minimum in the validation at startup, and add the rules
  for a missing key, an invalid or classified key, and an ordered participant with
  several destinations. Reject ordered participants on both Functions bindings, and
  networks that require the capability on a Rebus host.
- [ ] **Result:** the declarations in the design compile. Every rule that
  this PR adds reports as the design lists it.
- [ ] **Unit:** one test for each rule and each supported key type; an ordered
  participant without `Retry`, and one whose policy is in a referenced assembly and
  has 1 attempt, which fails at startup; a sensitive value object, a
  `[PersonalData]` and a `[Secret]` string, and a classified parameter of a
  positional record are rejected; a classification on the containing type and on an
  implemented interface member is rejected; a key without a setter and without a
  classification is rejected, also from a referenced assembly; a `[Pseudonymous]`
  string is accepted; an event with an ordered and an unordered subscriber; an API
  surface snapshot with the new fields, and one existing snapshot without a
  difference.
- [ ] **Live:** declare an ordered network in the sample with the in-memory transport.
  The host must fail at startup with the capability name. Repeat with a
  Functions host and a Rebus host. The build must fail. Revert both.
- [ ] **Perf:** `GeneratorIncrementalityTests` stays green. No new run-time work.

## ORD-03 Key header and in-memory ordered delivery

- [ ] **Depends on:** ORD-02.
- [ ] **Files:** `MessagingHeaders.cs`; `MessagingBus.cs`; new optional interface
  `IMessagingOrderedTransport.cs`; `InMemoryMessagingTransport.cs`;
  `MessagingServiceCollectionExtensions.cs`; `FluentMessagingComposition.cs`.
- [ ] **Change:** write `amf1-ordering-key` when the network requires the
  capability, validate the key, and reject `Defer` to an ordered queue. Add the
  ordered source to the in-memory transport and select it in composition, with the
  longest time of one delivery as an argument, which throws if the transport reports
  the capability without the interface.
- [ ] **Result:** an ordered participant works in process, and an application test
  can prove its order.
- [ ] **Unit:** 1,000 messages over 20 keys with 16 workers and random handler delays
  keep the order of each key and run different keys in parallel. A handler that fails
  twice holds only its key. A retry delay and an expired lock hold the key. A
  dead-letter frees the key. Shutdown with held keys abandons them. Keys that are
  empty, too long or contain a space throw before the outbox, and the exception does
  not contain the key. The header is absent on a network without the capability. A
  wrapper that hides the ordered source fails composition.
- [ ] **Live:** run the ordered sample declaration of ORD-02 in the web host with
  the in-memory transport. It must start and handle 100 messages of 5 keys in
  order.
- [ ] **Perf:** `MessagingThroughputBenchmarks` and a new `Send` benchmark for a
  contract without a key. Fail on more than 5% lower throughput, or on any
  additional allocated byte for each send.

## ORD-04 One active outbox processor for messages with a key

- [ ] **Depends on:** ORD-02.
- [ ] **Files:** `OutboxMessage.cs` and `InMemoryOutboxContextFactory.cs` in
  `Ark.Tools.Outbox`; `OutboxContextSqlCore.cs` in `Ark.Tools.Outbox.SqlServer`.
- [ ] **Change:** when a peek returns a row with an ordering key, roll it back to a
  savepoint, take the exclusive lock and peek again without `READPAST`. Return no rows
  when another processor has the lock, so the existing empty-poll wait applies. Do not
  change the public API, the table or the registration.
- [ ] **Result:** several instances run, one at a time sends the messages with a key, and
  the others take over if it stops. Batches without a key are shared as before.
- [ ] **Unit:** against SQL Server, several processors and rows of 5 keys: the sent
  order equals the row order. Write this test first, and see it fail with the lock
  disabled. Stop one processor and see the other drain the outbox. A busy lock sends
  nothing. An open transaction that holds the lowest row delays the later rows of its
  key. Two processors still share rows without a key.
- [ ] **Live:** start two `Web.OutboxProcessor` hosts of the sample on one database
  and send 200 messages. No two batches overlap in time, and each key is in order.
  Stop one host, send 200 more, and the other sends them.
- [ ] **Perf:** drain 10,000 rows with one processor, `master` against the branch
  with the lock. Fail on more than 5% longer.

## ORD-05 Service Bus

- [ ] **Depends on:** ORD-01, ORD-03 and ORD-04.
- [ ] **Files:** `ServiceBusMessagingTransport.cs`;
  `ServiceBusTransportManagement.cs`; `MessagingProcessorHost.cs`;
  `IMessagingTransport.cs`, for `EnsureQueueAsync` and `EnsureTopicAsync` on the
  management interface; `MessagingResourceManifest.cs`;
  `MessagingResourceReconciler.cs`; `MessagingNetworkGenerator.cs` and
  `MessagingFunctionsGenerator.cs`, which emit the topics and the Functions
  manifest; `MessagingServiceCollectionExtensions.cs`;
  `docs/mediator-framework/messaging-processing.md` and `azure-functions.md`, which
  says that a queue with sessions fails startup and that existing topics are never
  changed.
- [ ] **Change:** set the native `SessionId` and `MessageId` from the headers when
  the key is present, and count them in the size check. Put one key in each native
  batch. Create ordered queues with sessions, duplicate detection and dead-lettering
  on expiry, and turn the last one on for an existing ordered queue. Report a wrong
  session flag in both directions, and missing duplicate detection only for an
  ordered queue. Create topics of keyed events with `SupportOrdering`, let the owner
  update existing ones, and reject partitioned ones and a missing flag for ordered
  subscribers only. Refuse an ordered queue when the management options set
  `EnablePartitioning`. Add the ordered source, with the start record in the session
  state and suspects that run alone in the process, and report `OrderedDelivery`.
  For an ordered participant, let the host prefetch nothing, and let adaptive
  concurrency grow when all workers are busy.
- [ ] **Result:** an ordered participant runs on Service Bus in a processor host.
- [ ] **Unit:** on the emulator, the ordering tests of ORD-03 with two hosts on one
  queue; order through one topic; a retry after a partial outbox send, without a
  late duplicate; a lost lock; a failed complete with a failed abandon; a child
  process that a message kills, with 7 other keys in progress and with two
  instances: only that message is dead-lettered, after the last attempt; several
  failed settlements at once, after which all keys progress; one long suspect in one
  instance, while another instance handles the other keys; a handler that ignores
  its cancellation token, once as the suspect and once next to it, after which the
  other keys progress; a suspect that is released before its start is still a
  suspect; no message waits in the host without a worker; concurrency grows again
  after a lost lock, on a queue with many keys; the delivery count after a close, a
  release, an abandon and a lost lock; a record that cannot be read; a write of it
  that fails, and one that fails because of the quota, after which the message is
  still handled; no session state left after a complete, a dead-letter and a last
  abandon; 16 slow handlers on 16 keys that overlap; a credit count that drops while
  requests are open; an outbox poll with two keys for one queue makes two batches;
  an unordered subscriber starts before the owner of the topic; a Functions host
  provisions the same queue and topics as a processor host; an ordered queue with
  partitioning in the management options only; a mismatch in each direction; an
  existing ordered queue without dead-lettering on expiry; a queue that is not
  ordered and has duplicate detection still starts; creation options and native
  message of a network without the capability are the same as before.
- [ ] **Live:** run the sample web host and processor host against the emulator. Send
  500 messages of 10 keys while one of two processor instances is killed and
  started again. The first handling of each message must be in order for each key.
- [ ] **Perf:** drain 2,000 messages on the emulator from an unordered queue,
  `master` against the branch. Fail on more than 5% lower throughput. Report the
  cost of the session state for each message. Report the ordered queue with 1, 16
  and 200 keys as information, and the outbox drain with 10 and 100 keys in each
  poll.

## ORD-06 Azure Functions

- [ ] **Depends on:** ORD-05.
- [ ] **Files:** `MessagingFunctionsGenerator.cs`; `MessagingFunctionsParser.cs`;
  `MessagingFunctionsDispatcher.cs`, which needs an overload with the session
  actions; `ServiceBusMessagingLockedDelivery.cs`; `MessagingFunctionsManifest.cs`;
  `MessagingFunctionsDiagnostics.cs`;
  `MessagingFunctionsServiceCollectionExtensions.cs`;
  `docs/mediator-framework/azure-functions.md`.
- [ ] **Change:** generate the trigger with `IsSessionsEnabled = true`, and remove
  the Service Bus rejection of ORD-02. Reject `maxConcurrentCallsPerSession` above 1
  and dynamic concurrency, in `host.json` at compile time and in environment
  overrides at startup. Reject an ordered host whose `host.json` is not in
  `AdditionalFiles`. Write `maxAutoLockRenewalDuration` and `functionTimeout` into
  the manifest, and fail at startup if one of them is shorter than two times the
  longest time of one delivery, or if the timeout is not set. Release the session at
  the end of every delivery, and abandon the message first if no settlement started.
  Do not abandon a call that is released because of a suspect or because the start
  record cannot be written for another reason than a full queue. On a full queue,
  call the handler without a record. Use the start record, and run suspects alone in
  the worker. First prove that the release stops the next read and that the worker
  can recognise a full queue, and correct the design if one of them fails.
- [ ] **Result:** the same ordered participant runs as a Function.
- [ ] **Unit:** snapshots of the ordered and the unordered trigger, where the
  unordered one has no difference; each rejected setting from the file and from the
  environment; a project without the file; a short lock renewal, with and without
  second-level retries; a function timeout that is short or not set; a failed
  settlement; a message that kills the worker, with 7 other keys in progress: only
  that message is dead-lettered, after the last attempt; 8 suspects whose handlers
  together run longer than the lock renewal, with no higher delivery count from the
  wait; a start record that cannot be written, which uses no attempt, and one that
  fails because of the quota, after which the message is still handled; an error
  before any settlement starts, whose message is dead-lettered after the last
  attempt; Storage Queue is still a build error.
- [ ] **Live:** the boundary tests with Azure Functions Core Tools and the emulator:
  200 messages of 10 keys in order, with one handler that fails once and one that
  runs longer than the lock duration. Then 200 keys with one message each: they
  finish within one minute.
- [ ] **Perf:** the test with 200 keys above.

## ORD-07 Sample and migration guide

- [ ] **Depends on:** ORD-06.
- [ ] **Files:** in `Ark.MediatorFramework.Sample`, `MessagingDeclarations.cs`,
  `MessagingHosts.cs`, a new contract and handler, and one feature file; its
  `ArkApiSurface.txt`; a new guide in `docs/mediator-framework/`; the status of the
  design.
- [ ] **Change:** a separate ordered network, participant and contract in the
  sample, because the WebRebus hosts use the existing network. Write the steps to
  move contracts of a running system to ordered delivery: add new participants, contracts
  and topics next to the old ones, send the new ones, and remove the old ones later. The
  steps keep the rules in the design.
- [ ] **Result:** a consumer can turn ordering on by following the guide only.
- [ ] **Unit:** a Reqnroll scenario proves the order of a key and the parallel
  handling of two keys.
- [ ] **Live:** follow the guide on the emulator from a queue without order that
  still holds messages, with an old participant that keeps one contract, and go
  back once. No message is lost, and each key stays in order.
- [ ] **Perf:** skip. No framework code changes.
- [ ] **Review gate:** the maintainer reads the guide before the merge.

## ORD-08 Agent skill

- [ ] **Depends on:** ORD-07. Merge it last, because a merge to `master` publishes the
  skill and the checklist at once.
- [ ] **Files:** the `ark-mediator-framework` skill in `agents-plugins/ark-csharp`,
  `contract-design-checklist.md` and `contract-design-workflow.md`.
- [ ] **Change:** the contract design gate asks for each new message or event if it needs
  strict order: no order, a version in the message, or ordered delivery by key.
- [ ] **Result:** a brief for a new message always states the order that it needs.
- [ ] **Unit:** the APM checks pass, and the skill gives the right alternative for a delta
  event and for a full-state event.
- [ ] **Live:** skip. No code changes.
- [ ] **Perf:** skip. No code changes.

## Unproven

All tests use the emulator. The plan assumes that the Service Bus service behaves in the
same way. A performance cost on ordered queues is accepted.

- Whether a full queue refuses the session state. The emulator does not let a queue
  fill up.

The other open points are answered, see "Evidence" in the design. One session accept for
each message costs about 7 messages a second for one key on the emulator, and 14 for 16
keys. The plain SDK with the same calls gives 10 and 15.
