# Azure Functions isolated worker

Use the isolated worker when the same application contracts must run behind an
Azure Functions HTTP boundary. The Functions host is a host adapter; it does
not change the application composition or move Rebus receiving into the
Function process.

## 1. Add the package and marker

```xml
<PackageReference Include="Ark.Tools.MediatorFramework.AzureFunctions" />
<PackageReference Include="Ark.Tools.MediatorFramework.Messaging.Azure" />
<PackageReference Include="Ark.Tools.Solid.SimpleInjector" />
<PackageReference Include="Ark.Tools.MediatorFramework.AzureFunctions.SimpleInjector" />
<PackageReference Include="Microsoft.Azure.Functions.Worker.Sdk"
                  OutputItemType="Analyzer"
                  PrivateAssets="all" />
```

`Ark.Tools.MediatorFramework.AzureFunctions` provides the Functions host adapter
and trigger generator. It is container-agnostic: it resolves
`IRequestProcessor`, `IQueryProcessor`, and `ICommandProcessor` from Microsoft
dependency injection only, mirroring `Ark.Tools.MediatorFramework.MinimalApi`.
Azure Service Bus, Storage Queue, and Blob DataBus integrations come from
`Ark.Tools.MediatorFramework.Messaging.Azure`; the core
`Ark.Tools.MediatorFramework.Messaging` runtime stays transport-neutral.
Applications composed with SimpleInjector bridge the two containers with
`Ark.Tools.Solid.SimpleInjector` (`AddArkSolidProcessors`) and
`Ark.Tools.MediatorFramework.AzureFunctions.SimpleInjector`
(`AddArkAzureFunctionsSimpleInjectorBridge`).

Select the public API assembly at assembly level:

```csharp
[assembly: HttpHost(
    typeof(Ark.MediatorFramework.Sample.Core.API.Book_CreateRequest.V1),
    "/api/v{version}")]
```

The marker is an assembly anchor. `IncludedContracts` and `ExcludedContracts`
allow a host to narrow the generated set; do not configure both.

### Declare the markers in a library, not in the Functions app

Declare `HttpHost` and `MessagingFunctionsHost` in a class library that the
Functions app references, and set `FunctionsInDependencies` in the app:

```xml
<!-- Functions app -->
<FunctionsInDependencies>true</FunctionsInDependencies>
...
<ProjectReference Include="..\Sample.Functions.Processor.Triggers\Sample.Functions.Processor.Triggers.csproj" />
```

The Ark generator emits the `[Function]` methods. The Azure Functions Worker SDK
source generators, which index the functions for the host and generate the
executor that invokes them, run on the same compilation and cannot see what
another source generator emits there: source generators do not chain. A marker
declared in the app therefore produces a function that the host never lists and
the worker never invokes, without any error. The Worker SDK does see functions
compiled into referenced assemblies.

Use one library per Functions app. The Worker SDK indexes the functions of every
referenced library, so an app that references a library holding another app's
`HttpHost` also exposes that HTTP API.

## 2. Build the isolated worker

```csharp
var builder = FunctionsApplication.CreateBuilder(args);

NLogConfigurer.For("MyFunctionApp")
    .WithDefaultTargetsAndRulesFromConfiguration(
        builder.Configuration,
        async: false)
    .Apply();

builder.Logging.ClearProviders();
builder.Logging.AddNLog();
builder.ConfigureFunctionsWebApplication();

await using var container = FunctionsHosting.CreateContainer(new ApplicationOptions
{
    SqlConnectionString = builder.Configuration.GetConnectionString("Sample")
        ?? throw new InvalidOperationException("ConnectionStrings:Sample is required."),
});
var serviceBusConnection = builder.Configuration["AzureServiceBus:ConnectionString"]
    ?? throw new InvalidOperationException("AzureServiceBus:ConnectionString is required.");
FunctionsHosting.AddApiProducer(
    builder.Services,
    container,
    transport => transport.UseServiceBus(new ServiceBusClient(serviceBusConnection)),
    dataBus => dataBus.UseAzureBlob(
        FunctionsHosting.DataBusOptions(builder.Configuration)));
builder.Services.AddArkHealthChecks();

await builder.Build().RunAsync().ConfigureAwait(false);
```

Source: [`Program.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/Functions/Ark.MediatorFramework.Sample.Core.Functions.Api/Program.cs)

`FunctionsHosting` is the sample's shared hosting library. `CreateContainer`
builds the application container, and `AddApiProducer` composes the Api app: it
calls `AddArkAzureFunctions`, `AddArkSolidProcessors` and
`AddArkAzureFunctionsSimpleInjectorBridge`, and registers a native producer that
sends through the development outbox pass-through and receives nothing. A trigger app calls
`FunctionsHosting.AddMessagingTrigger` with its generated manifest instead; see
step 4. `AddArkSolidProcessors` bridges Microsoft DI-visible
`IRequestProcessor`, `IQueryProcessor`, and `ICommandProcessor` back into the
same SimpleInjector application container; it does not replace handler
registrations or decorators. `AddArkAzureFunctionsSimpleInjectorBridge`
bridges the reverse direction, exposing Microsoft DI's `IBus` and
`IContextProvider<ClaimsPrincipal>` (when native
messaging or Functions HTTP registers them) into the SimpleInjector container
for handlers that depend on them. Call it after `AddArkAzureFunctions` and, if
using native messaging, after `ConfigureArkMessagingFunctions`/
`AddArkMessagingFunctionsHost`. The Functions apps are native-only: they never
register Rebus.

The sample configures NLog before building the isolated worker, uses a
synchronous console target for reliable Core Tools capture, clears the default
logging providers, and registers one NLog provider with message templates and
named properties enabled. This keeps structured application events visible in
the Functions console without duplicate provider output.

Telemetry uses OpenTelemetry. Each `host.json` sets
`"telemetryMode": "OpenTelemetry"`, and each worker calls the sample's
`FunctionsHosting.AddTelemetry`. It registers Ark's instrumentation with
`AddArkOpenTelemetry(configuration: configuration)` from `Ark.Tools.OTel`, the
health check metrics, the messaging metrics with `AddArkMessagingInstrumentation()`, and
`UseFunctionsWorkerDefaults()` from `Microsoft.Azure.Functions.Worker.OpenTelemetry`.
When a connection string is configured, it adds the Azure Monitor trace and
metric exporters from `Azure.Monitor.OpenTelemetry.Exporter`. Like the other
Ark telemetry helpers, it reads `ApplicationInsights:ConnectionString` first and
then `APPLICATIONINSIGHTS_CONNECTION_STRING`. Set
`APPLICATIONINSIGHTS_CONNECTION_STRING`, the setting the Functions host reads,
and never place a connection string in source.

Do not use `AddArkAspNetCoreOpenTelemetry` or the Azure Monitor distro in a Functions worker: their
ASP.NET Core instrumentation reports every request a second time, after the host. Do not use
`AddArkAzureOpenTelemetry` either: it also exports logs, and the host already captures the NLog
console output and exports it, so a worker log exporter would send each entry twice.

## 3. Declare a shared messaging network

Declare a messaging network as an attributed class. List every participant in
`Members`. Declare the optional capabilities the transport must provide:
`Receive` for message consumption, `PubSub` for event publication and
subscriptions, `ScheduledSend` for delayed delivery, and `OrderedDelivery` for
[ordered delivery by key](#ordered-delivery-by-key). `Send` is always available
and is not a capability flag.

All members share payload limits, DataBus offload and integrity limits, and the
resource lifecycle policy. Serialization, compression, and retry belong to each
participant. Transport connections and pipeline steps are host-local because
their dependencies and environment-specific choices may differ. Receivers
accept installed codecs selected by message headers.

Do not store secrets or provider-specific values in the network attribute.
Declare configuration key names on the concrete host and resolve connection
strings or managed identity there. In one deployed native network, every
participant must use the same runtime transport and physical resources. A Rebus
deployment may reuse the declarations as generator input, but it is a separate
all-Rebus topology: never mix Rebus and native participants in one active
network. Their headers, envelopes, serializers, queues, and subscriptions are
incompatible. Service Bus supports the default 240,000-byte transport threshold;
networks intended for Storage Queue should use 46,080 bytes or less.

### Transport-neutral contracts and participants

Contracts do not own queues or transports. Mark a request with `[Message]` or an
event with `[Event]`, optionally supplying a normalized `Name` and
`FormerNames`. A contract cannot use both attributes. Names default to the
namespace-qualified CLR name normalized to lowercase `snake_case`.

Participants own routing and participant-local behavior:

```csharp
[MessagingParticipant(
    Processes = new[] { typeof(PrintBook) },
    Publishes = new[] { typeof(BookPrinted) },
    Subscribes = new[] { typeof(BookPrintCompleted) },
    Serializers = new[] { SerializationProtocol.Json },
    DefaultSerializer = SerializationProtocol.Json)]
public sealed partial class PrintingParticipant;
```

`Processes` owns a message, `Publishes` owns an event, and `Subscribes` requests
copies of events published on the same network. A message is an
`ICommand<TSelf>` or an `IRequest<TSelf, TResponse>`; a request runs its
`IRequestHandler` and the response is discarded. An event must be an
`ICommand<TSelf>`: a request is never an event (`ARKMSG018`), and a processed
contract that is neither shape is rejected (`ARKMSG027`). Exactly one member must process
each message or publish each event; subscriptions must be satisfiable and use a
serializer supported by the subscriber. `DefaultSerializer` must be included in
`Serializers`. Retry and compression are participant-owned and may differ
between members.

Network declarations must be non-nested, non-generic `static partial` classes;
participant declarations must be non-nested, non-generic `sealed partial`
classes. The transport-neutral generator adds the participant identity and
network registry members to those classes. Hosts and transports must use
`GetDestinationFor<T>()`, `GetWireProtocolFor<T>()`, and
`GetLogicalNameFor<T>()`; they must not rediscover routing with reflection.
Generated members are marked with `MessagingGeneratedSurfaceAttribute`, so the
dedicated messaging snapshot lines remain the API-surface source of truth.

Participant identities default to the class name without a trailing
`Participant`, normalized to lowercase portable queue-name syntax. Explicit and
derived identities must be 3–50 characters, use lowercase ASCII letters, digits,
and hyphens, and cannot be `outbox-processor`, end in `-poison`, or contain
consecutive hyphens. Network `Members` is the sole membership input.

### Ordered delivery by key

By default, a participant handles messages in parallel and in no fixed order. A
participant whose handlers need order for each entity sets
`OrderedDelivery = true`. Mark the property that groups the messages with
`[OrderingKey]`, and require the capability on the network:

```csharp
[Message]
public sealed record ShipOrder([property: OrderingKey] Guid OrderId) : ICommand<ShipOrder>;

[MessagingParticipant(
    Processes = new[] { typeof(ShipOrder) },
    Serializers = new[] { SerializationProtocol.Json },
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;

[MessagingNetwork(
    Members = new[] { typeof(OrdersParticipant) },
    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery)]
public sealed partial class OrdersNetwork;
```

The build checks these rules:

- Each contract that the participant processes or subscribes to has an ordering
  key ([`ARKMSG031`](../analyzer-rules/ARKMSG031.md)).
- The key is a non-nullable `string`, `Guid`, `int`, `long` or a value object over
  one of them. It is not personal data and not a secret, because brokers and
  operators can read it ([`ARKMSG032`](../analyzer-rules/ARKMSG032.md)).
- The network requires `OrderedDelivery`
  ([`ARKMSG011`](../analyzer-rules/ARKMSG011.md)), and the retry policy allows at
  least two deliveries ([`ARKMSG017`](../analyzer-rules/ARKMSG017.md)).

Order holds between messages of one key that go to the same destination: the queue
of the participant, or the topic of one event. A participant that receives from
several destinations gets an informational message
([`ARKMSG033`](../analyzer-rules/ARKMSG033.md)).

An ordering key does not change the delivery to participants without
`OrderedDelivery`. In a network that requires the capability, `Send` and `Publish`
still check the value of the key. The in-memory transport and Azure Service Bus support
the capability, Service Bus in a processor host and
[in Azure Functions](#run-an-ordered-participant-in-functions). Storage Queues do not
([`ARKMSG030`](../analyzer-rules/ARKMSG030.md),
[`ARKMF061`](../analyzer-rules/ARKMF061.md)). When messages go through the outbox, use
[the processor of the network](host-setup-and-composition.md#host-the-native-sql-outbox-processor-separately).
[Keep the messages of one key in order](messaging-processing.md#keep-the-messages-of-one-key-in-order)
says what a handler can expect. Rebus hosts reject a network that requires the
capability ([`ARKMF057`](../analyzer-rules/ARKMF057.md)).

### Accepting messaging API-surface changes

The API-surface generator records message and event logical names, former-name
aliases, participant ownership and membership, serializer sets, and network
capabilities. It also records the event publisher because changing that
publisher changes the derived topic. A generated routing member marked with
`MessagingGeneratedSurfaceAttribute` is intentionally omitted; its routing
metadata is represented by the dedicated `MESSAGE`, `EVENT`, `PARTICIPANT`, and
`NETWORK` entries.

When a declaration changes, inspect and explicitly accept the generated
baseline. Messaging declarations are emitted as deterministic multiline blocks:
the header names the kind and fully qualified CLR owner, fields follow in their
fixed order, set values are ordinal-sorted, and `END` terminates the block.
`ARKAPI004` rejects legacy one-line messaging records and malformed blocks so
there is no mixed grammar.

```powershell
dotnet build -p:EmitCompilerGeneratedFiles=true
Copy-Item obj/Debug/net10.0/ArkApiSurface.current.txt ArkApiSurface.txt
```

Accepting `ARKAPI002` records the reviewed contract decision only; its field name
identifies the owning declaration and changed metadata. It does not
rename an existing event topic, move subscriptions, or migrate Azure resources;
perform that topology migration separately.

## 4. Compose a transport

The transport-neutral `Ark.Tools.MediatorFramework.Messaging` package exposes
`IMessagingTransport`, generated participant descriptors, producer composition,
and the locked
receive contract without Azure SDK types. The first-class InMemory transport is
appropriate for local development and tests:

Native hosts use the fluent entry point:

```csharp
services.ConfigureArkMessaging(
    BookMessagingNetwork.CreateOptions(),
    BookMessagingNetwork.Registry,
    messaging => messaging.Producer<WebFrontendParticipant>(producer => producer
        .UseTransport(transport => transport.UseInMemory())
        .UseDataBus(dataBus => dataBus.UseInMemory())));
```

It supports send, scheduled send, publish/subscription fan-out, PeekLock
settlement, delivery counts, lock expiry, and a readable dead-letter store.
Registration validates the transport capabilities against each network and fails
immediately when a required capability is missing.

### Sending versus processing

Messaging has two seams, and a host uses only what it needs: `IMessagingTransport`
sends, and `IMessagingMessageSource` pulls locked deliveries.

**Azure Functions receivers use neither pull loop.** They keep their generated
triggers and the Functions host's own concurrency. Composing a processor host
inside a Functions host fails startup with the `ProcessorHostInTriggeredHost`
diagnostic. Use a processor host in a long-running worker instead — see
[Messaging processing](messaging-processing.md) for how to run and tune one.

Producer-only hosts select the producer mode through the same fluent call. That
registers only the restricted bus and its outgoing runtime — no dispatch,
triggers, queues, subscriptions, or message source — and takes no Functions
dependency. Publisher-owned topics are still reconciled when lifecycle
management is enabled.

### Generate a Service Bus receive trigger

Reference `Microsoft.Azure.Functions.Worker.Extensions.ServiceBus` and bind the
Functions assembly to exactly one receive participant:

```csharp
[assembly: MessagingFunctionsHost(
    typeof(PrintingParticipant),
    MessagingFunctionsTriggerBinding.ServiceBus,
    ConnectionConfigurationKey = "AzureServiceBus:ConnectionString")]
```

The participant must belong to exactly one `[MessagingNetwork]`. A participant
with `Processes` or `Subscribes` produces one Service Bus trigger for its
identity queue. A sender-only participant produces the desired-resource
manifest but no receive trigger. Multiple host bindings, unsupported trigger
bindings, missing networks, and subscriptions without exactly one publisher
are compile-time diagnostics.

The generated trigger uses PeekLock, disables automatic completion, binds
`ServiceBusMessageActions`, and awaits `MessagingFunctionsDispatcher`. The
runtime adapter exposes the native body and application properties without
changing the transport-neutral envelope, renews the message lock during bounded
processing, and maps completion, retry, and fail-fast outcomes to complete,
abandon, and dead-letter actions. Service Bus abandon is immediate, so the
participant's `RetryDelay` does not delay redelivery.

The sample's emitted `ArkGeneratedMessagingFunctions.g.cs` contains this exact
trigger shape:

```csharp
[global::Microsoft.Azure.Functions.Worker.Function("sample-messaging-notification")]
public static async global::System.Threading.Tasks.Task SampleMessagingNotification(
    [global::Microsoft.Azure.Functions.Worker.ServiceBusTrigger(
        "sample-messaging-notification",
        Connection = "AzureServiceBus:ConnectionString",
        AutoCompleteMessages = false)]
    global::Azure.Messaging.ServiceBus.ServiceBusReceivedMessage message,
    global::Microsoft.Azure.Functions.Worker.ServiceBusMessageActions messageActions,
    global::Microsoft.Azure.Functions.Worker.FunctionContext functionContext,
    global::System.Threading.CancellationToken cancellationToken)
{
    await global::Ark.Tools.MediatorFramework.AzureFunctions.MessagingFunctionsDispatcher
        .DispatchAsync(message, messageActions, functionContext, cancellationToken)
        .ConfigureAwait(false);
}
```

`ArkGeneratedMessagingFunctions.Manifest` describes the selected participant,
network, connection configuration key, identity queue, trigger binding, retry
limits, host-local steps, forwarding subscriptions, and generated runtime
descriptor. Compose it into the existing application container:

```csharp
builder.Services.AddArkAzureFunctions();
builder.Services.AddArkSolidProcessors(container);
builder.Services.ConfigureArkMessagingFunctions(
    builder.Configuration,
    ArkGeneratedMessagingFunctions.Manifest,
    messaging => messaging
        .UseTransport(transport => transport.UseServiceBus())
        .UseDataBus(dataBus => dataBus.UseInMemory())
        .UseOutbox(outbox => outbox.UseEnqueue()));
builder.Services.AddArkAzureFunctionsSimpleInjectorBridge(container);
```

The connection setting can contain a connection string or a fully qualified
namespace for `DefaultAzureCredential`. It can instead use standard
identity-based Functions settings beneath the configured prefix:
`fullyQualifiedNamespace` and the optional user-assigned-identity `clientId`
(environment variables use `__` separators). For Service Bus, the optional
`administrationConnectionString` child gives resource provisioning its own
connection string, for example the local emulator's administration endpoint on
port 5300; without it, provisioning uses the main connection. Startup validates the participant,
network, transport capabilities, serializers, consumed-message handlers, and
trigger binding before registering the bus and dispatcher. A receive-capable
Functions participant cannot select InMemory, because its receive pump is a
long-running worker.

The generated trigger and dispatcher execute through Microsoft DI, but
SimpleInjector remains authoritative for the application graph.
`AddArkSolidProcessors` creates a message scope when the Functions host starts
processing a delivery and reuses the ambient scope for nested sends, publishes,
or mediator dispatches inside that same message flow.

A handler opens an `OutboxScope` over its `IOutboxContextCore`, sends or
publishes through `IBus`, completes the scope, and then commits the
application context. Serialization, outgoing pipeline steps, compression,
claim-check, ownership, scheduling, and reserved-header validation all finish
before the outbox row is staged. Disposing the scope without completing it
stages nothing. Calls made outside a scope send directly. `UseOutbox()` is
optional and starts no background work.

Functions never drain the outbox, so the staged rows need a separate native
outbox processor host. A Functions-only deployment either sends outside a scope
or, during development, selects
`UseOutbox(outbox => outbox.UseDevelopmentPassthrough())`: handlers keep their
scope, but it stages nothing and each message goes straight to the transport,
before the application transaction commits. The pass-through is not atomic, and the host refuses to
start unless its environment is `Development`. See
[Host the native SQL outbox processor separately](host-setup-and-composition.md#host-the-native-sql-outbox-processor-separately).

The persisted row contains the exact validated payload and original envelope
headers, including `amf1-msg-id` and `amf1-sender-identity`. Routing and optional
due-time metadata use reserved `amf1-outbox-*` headers in the existing
`Ark.Tools.Outbox` schema. The processor removes only those routing headers and
sends the remaining envelope unchanged; it does not deserialize the contract or
rerun outgoing steps.

Never call `AddArkMessagingOutboxProcessor` in a Functions process. Functions
composition rejects that combination in either registration order. Deploy the
processor as a separate always-running host; `outbox-processor` is reserved for
that operational role and cannot be a declared or composed participant identity.

Each subscription
forwards the publisher-owned topic into the participant identity queue. Resource
creation and validation consume this manifest in the lifecycle layer; generated
trigger code never creates entities.

Service Bus transport conformance tests target the local emulator and create
their fixed test queues during setup. The tests remove both queues during
cleanup, matching the SQL Server and Azurite integration-test conventions.

### Run an ordered participant in Functions

A participant with [ordered delivery](#ordered-delivery-by-key) gets a Service Bus
trigger with `IsSessionsEnabled = true`. The queue rules and the handler rules are the
same as in a processor host
([Keep the messages of one key in order](messaging-processing.md#keep-the-messages-of-one-key-in-order)).
The Functions host owns the receive loop, so its settings must fit:

```json
{
  "version": "2.0",
  "functionTimeout": "00:30:00",
  "extensions": {
    "serviceBus": {
      "maxConcurrentSessions": 16,
      "maxAutoLockRenewalDuration": "00:30:00",
      "sessionIdleTimeout": "00:00:05"
    }
  }
}
```

```xml
<ItemGroup>
  <AdditionalFiles Include="host.json" />
</ItemGroup>
```

- `AdditionalFiles` lets the build check the file
  ([`ARKMF062`](../analyzer-rules/ARKMF062.md)). It rejects
  `maxConcurrentCallsPerSession` above 1, `prefetchCount` above 0 and dynamic
  concurrency ([`ARKMF063`](../analyzer-rules/ARKMF063.md)). Startup checks the
  `AzureFunctionsJobHost__` environment settings, which override the file. It also
  rejects `FUNCTIONS_WORKER_PROCESS_COUNT` above 1 and
  `FUNCTIONS_WORKER_DYNAMIC_CONCURRENCY_ENABLED`, because the order needs one worker
  process in each instance.
- `functionTimeout` and `maxAutoLockRenewalDuration` must be at least two times the
  longest delivery, or startup fails. The longest delivery is `MaximumHandlerDuration`
  of the retry policy, or two times that with second-level retries, plus one minute. You
  must set `functionTimeout`. The default of `maxAutoLockRenewalDuration` is 5 minutes.
- `maxConcurrentSessions` is the number of keys that one instance handles at the same
  time.
- `sessionIdleTimeout` is how long the host holds a key without a message when the
  framework could not release it. No other instance can handle that key during this
  time. Set a short time. The default is 1 minute.

The Functions host also uses native deliveries for messages that no handler gets, for
example just after a worker process stopped. The framework therefore counts the handler
starts in the session state, and dead-letters a message after `N` attempts, or `2N` with
second-level retries, with the reason `MaxDeliveryCountExceeded`. The native limit of the
queue and of its subscriptions is 1000. With `MessagingResourceLifecycle.External`, set
`MaxDeliveryCount` to 1000 in the infrastructure code. With a lower value, Service Bus can
dead-letter a message that has attempts left. The emulator accepts a limit of 10 at most,
so startup uses 10 there, and a process that stops several times can cause such a
dead-letter on the emulator.

When a worker process stops, each message that had a handler in progress loses one
attempt. The new process then handles each of these messages alone, so the bad message
loses its next attempts without the others. The other keys of that instance wait during
that time. The host stops after several worker stops in a short time, and the platform must start it
again.

When the queue is full, Service Bus refuses the session state. The queue still drains, but
the native delivery count then limits the attempts, so a message can be dead-lettered with
fewer than `N` handler starts, and its second-level handler possibly does not run.

One case can break the order. If the framework cannot release a key and the worker process
stops before the next call, a later message can come first. If each message carries the
full state, compare a version and skip the older message. If messages carry changes, a
skipped message is a lost change, so detect the missing version and recover, for example
read the current state from the owner.

A processor host counts native deliveries. Before you move an ordered participant between
a processor host and Functions, stop the old host and wait until the queue is empty. Do
not run both.

### Reconcile messaging resources

`ArkGeneratedMessagingFunctions.Manifest.Resources` is the generated,
transport-neutral desired state for the selected participant.
`ConfigureArkMessagingFunctions` registers the matching Service Bus administration
seam and startup reconciler. Application-created transports remain a custom-host
concern; Functions composition only selects Service Bus or Storage Queue.

With `MessagingResourceLifecycle.CreateIfMissing`, startup validates the
manifest, ensures the consumer identity queue, ensures topics published by or
subscribed to by this participant, ensures forwarding subscriptions, and then
removes obsolete subscriptions carrying this participant's framework ownership
metadata. Subscription names equal the subscriber identity within each topic.
The queue and subscriptions use the participant's native maximum delivery
count (`N`, or `2N` with second-level retries). With
[ordered delivery](#ordered-delivery-by-key) that count is 1000 and the framework counts
the attempts. An existing queue with sessions, unless the participant has ordered
delivery, and a disabled or otherwise incompatible entity fail startup with
`MessagingResourceManagementException`, whose `Operation` and `Resource`
properties identify the failed management call.

Create and delete races from concurrent host instances are idempotent.
Subscriber startup does not depend on publisher startup because either side may
create a missing declared topic. Existing topics are never changed, with one
exception: the publisher of an event with an ordering key turns on `SupportOrdering`,
when the network requires `OrderedDelivery`. Managed
lifecycle updates mutable settings on desired queues and subscriptions, including
IaC-precreated entities, when the generated delivery policy changes; set
`MessagingResourceLifecycle.External` when IaC must remain the sole writer.
Queues and topics are never deleted, and foreign subscriptions whose names do not
match the participant identity are preserved. Rebus-managed resources belong to
the separate Rebus topology and must not carry this ownership marker.

Subscription cleanup also runs in production. It is not a deployment
orchestrator: removing a subscription can race with an old processor that still
expects the event, while adding one can deliver an event to an old processor
that cannot handle it. Stop and drain incompatible processors before changing
topology, or use versioned participant identities/contracts. Changing an event
logical name is an explicit topology migration; `FormerNames` affects
deserialization only and does not rename or remove the old topic.

### Generate a Storage Queue receive trigger

Reference `Microsoft.Azure.Functions.Worker.Extensions.Storage.Queues`, bind the
Functions assembly to one receive participant, and keep the connection setting
on the host:

```csharp
[assembly: MessagingFunctionsHost(
    typeof(PrintingParticipant),
    MessagingFunctionsTriggerBinding.StorageQueue,
    ConnectionConfigurationKey = "AzureWebJobsStorage",
    StrictStorageQueueHostSettings = true)]
```

Storage Queue provides `Send`, `Receive`, and visibility-delay
`ScheduledSend`; it does not provide `PubSub`. Networks requiring `PubSub` fail
capability validation, and direct publish or subscription operations throw
`NotSupportedException`. Scheduled visibility delay cannot exceed seven days.
For identity-based configuration, set `queueServiceUri` and optional `clientId`
beneath `ConnectionConfigurationKey`; environment variables use `__`
separators.

The generated function binds an Azure `QueueMessage` from the participant
identity queue and awaits `MessagingQueueFunctionsDispatcher`. Successful
handling returns so the Functions host completes the trigger. Retry abandons by
throwing, leaving the source message for visibility-timeout redelivery.
Fail-fast or malformed delivery is copied to `<participant>-poison` with the
failure reason and original message ID, deleted from the source queue, and then
returns successfully. This move is not transactional: a failure between poison
send and source delete can create duplicate poison copies. Consumers that
require deduplication must use the preserved original message ID.

Queue triggers use host-wide retry and encoding settings. A messaging Functions
app therefore binds exactly one messaging participant and must not include
unrelated QueueTriggers whose requirements conflict. Supply `host.json` as an
`AdditionalFiles` item so the generator can diagnose the effective contract:

```json
{
  "version": "2.0",
  "extensions": {
    "queues": {
      "messageEncoding": "none",
      "visibilityTimeout": "00:00:30",
      "maxDequeueCount": 6
    }
  }
}
```

`messageEncoding` must be the literal `none`. The framework packs headers and
the opaque binary payload into a canonical binary envelope and performs exactly
one Base64 pass; the Functions extension must not add another. Normal envelopes
are limited to 46,080 canonical bytes, leaving bounded metadata capacity for a
49,152-byte poison envelope under Azure Queue Storage's 64-KiB encoded limit.
Use a network transport threshold of 46,080 bytes or less so larger payloads
claim-check before encoding.

The runtime sizes the complete native envelope before deciding whether to
claim-check. Storage Queue overrides the common header-plus-body estimate and
measures the exact UTF-8 size of its single Base64-encoded canonical envelope;
this prevents raw binary payload lengths from underestimating Azure's 64-KiB
encoded limit.

`visibilityTimeout` must equal the participant's positive `RetryDelay`.
`maxDequeueCount` must equal the generated manifest maximum: `N` when
second-level handling is disabled and `2N` when it is enabled. The generator
warns when these values are missing or malformed. Register
`StorageQueueFunctionsHostSettingsValidator` with the effective values to
compare them exactly at startup; strict mode fails startup, while the default
emits a structured expected-versus-actual warning.

Compose `QueueServiceClient` with `QueueMessageEncoding.None`; the trigger
dispatcher uses it for immediate poison movement and source deletion. Resource
provisioning creates both the identity and poison queues when enabled, coexists
with IaC-created queues, and never auto-deletes them.

Azurite exercises the same wire format and visibility behavior locally. Start
the repository Azurite service, use `UseDevelopmentStorage=true`, and run the
`integration` tests. The real Functions boundary test additionally verifies
that SDK source deletion followed by a successful trigger return is benign.

### Delivery settlement and retries

The transport reports the native `DeliveryCount`; handlers must not copy or
increment it in message headers. `MessagingSettlement.Decide` maps successful
handling to completion, fail-fast failures to dead-letter, and other failures
to abandon. When second-level retries are enabled, delivery `N` is the single
inline `MessagingFailed<T>` boundary and the transport maximum is `2N`; otherwise the
normal message runs through `N`. `MessagingFailed<T>` is an in-memory diagnostic
dispatch and is never persisted as a separate message.

Applications register second-level handlers as regular
`ICommandHandler` implementations that handle `MessagingFailed<T>`. InMemory custom hosts map the participant policy
to the native queue limit and delay before starting the receive loop:

```csharp
transport.ConfigureRetry(participantIdentity, retryPolicy);
```

Receive hosts wire `MessagingDispatcher.OnDeliveryAsync` into the processor host
receive loop (or an equivalent locked trigger) with the participant's
generated normal and `DispatchFailedAsync` binders. Each stage gets a fresh
`AsyncScopedLifestyle` scope, and the dispatcher renews the transport lock
while the bounded handler-duration token is active. A successful stage is
completed
explicitly; fail-fast header, decoding, and handler errors are dead-lettered.
Other handler or pipeline errors are abandoned and retried. A second-level
handler runs inline once at delivery `N` in its own scope; missing or fail-fast
second-level handlers are dead-lettered, while other second-level failures are
abandoned so normal `T` processing resumes.

A second-level handler that gives up on a message can dead-letter it explicitly by
throwing `MessagingFailFastException` with `MessagingFailFastReason.HandlerRejected`,
instead of returning it to retries.

Abandon visibility is transport-specific: InMemory uses the configured
`RetryDelay`, Storage Queue uses its visibility timeout, and Service Bus
abandon is immediate. Lock loss or settlement failure is surfaced as an
unsuccessful delivery, preserving at-least-once behavior.

### Compression and claim-check

Compression is a participant-owned sender setting. Payloads below
`CompressionMinimumSizeBytes` remain uncompressed; eligible payloads use the
configured gzip or Brotli encoding and carry `amf1-content-encoding`. Receivers
always select decompression from that header, not from their local defaults.

The runtime serializes, compresses, measures the complete native envelope, and
then performs the claim-check decision. If the compressed payload or measured
transport envelope exceeds the network thresholds, the exact compressed bytes
are stored in the shared `IMessagingDataBus`; the message carries the opaque
attachment ID, byte length, and SHA-256 headers instead. Receivers fetch and
validate the attachment before bounded decompression and deserialization.
Consumers never delete attachments.

### Restricted application bus

Handlers can depend on the transport-neutral `Ark.Tools.MediatorFramework.IBus`.
It exposes only one-way `Send` (immediate or scheduled) and `Publish`; receive,
request/reply, and local-send operations are intentionally absent:

```csharp
await bus.Send(message, cancellationToken: cancellationToken);
await bus.Send(message, TimeSpan.FromMinutes(5), cancellationToken: cancellationToken);
await bus.Publish(@event, new Dictionary<string, string> { ["tenant"] = tenant });
```

Only `Send` accepts a due time. Delayed publish and request/reply are outside the
messaging contract.

The generated network registry resolves message ownership to the processor's
identity queue and event ownership to the publisher's
`<publisher-identity>-<contract-name>` topic. `Publish` requires both the
network `PubSub` capability and the current participant to declare the event in
`Publishes`. Scheduled `Send` requires `ScheduledSend`; unsupported operations
fail before enqueue.

Additional headers are application-only and bounded. Framework routing,
serialization, attachment, tracing, and user-context headers are reserved.
The bus writes the logical contract name, message ID, sent time, network, and
sender identity, then runs the participant's outgoing pipeline before the
shared serialization, compression, claim-check, and transport stages. The same
bus implementation is used with InMemory, Service Bus, and Storage Queue
transports; transport selection is composition, not part of the network
declaration.

Register one provider and store for every participant on a network. The
first-class provider is `InMemoryMessagingDataBus` for tests and custom hosts;
production providers own credentials and lifecycle cleanup. Configure the
provider's minimum attachment lifetime to cover scheduled delivery and known
retry/lock windows, plus entity TTL, backlog, outages, deployment delays, and
outbox dwell time. A rolled-back enqueue can leave an orphan that provider
lifecycle cleanup eventually removes.

### Three-participant Book sample

The `Ark.MediatorFramework.Sample` solution demonstrates one publisher and two
independent subscribers over the same contract assembly. The print worker participant
declaration owns the `BookPrintCompleted` event topic, the `Notifications` app owns the
`sample-messaging-notification` notification queue, and the `Audit` app owns
the `sample-messaging-audit` audit queue. The generated event topic is
`ark-mediator-sample-books/book-print.completed` logically. Each
subscriber has a forwarding subscription named after its participant identity;
no Functions app starts a Rebus receiver or an outbox processor.

The sample event's logical topic is
`ark-mediator-sample-books/book-print.completed`. Service Bus maps that
logical value to
`ark-mediator-sample-books-book-print.completed-6c781d065b678ff1b867ba3b86d5c8a5481c888ba0a4b1064a7d093107cbe40f`;
the participant queues and subscription names remain `ark-mediator-sample`,
`sample-messaging-notification`, and `sample-messaging-audit` because they
already fit the provider grammar. The `amf1-msg-type` header remains the
logical contract name.

The executable local proof composes all three participants on one InMemory
transport:

```bash
ARK_SAMPLE_INMEMORY_TESTS=1 dotnet test \
  Ark.Tools.slnx --configuration Debug --minimum-expected-tests 1
```

For a Service Bus deployment, first provision a native publisher, the
publisher-owned topic, both subscriber queues, and one forwarding subscription
per queue. Copy each host's `local.settings.json.example`, replace the Service
Bus placeholder, then run the two subscribers in separate terminals:

```bash
cd samples/Ark.MediatorFramework.Sample/Core/Hosts/Functions/Ark.MediatorFramework.Sample.Core.Functions.Notifications
cp local.settings.json.example local.settings.json
func start --port 7073
```

```bash
cd samples/Ark.MediatorFramework.Sample/Core/Hosts/Functions/Ark.MediatorFramework.Sample.Core.Functions.Audit
cp local.settings.json.example local.settings.json
func start --port 7074
```

In `local.settings.json`, `AzureServiceBus__ConnectionString` uses the
environment-variable `__` separator and resolves to the generated
`AzureServiceBus:ConnectionString` configuration key.

These commands start the subscribers, not a complete cross-transport demo. The
publisher must use the native AMF Service Bus composition; a Rebus or InMemory
publisher cannot feed these queues. The existing `outbox-processor` remains a
separate always-running process when native SQL outbox mode is selected.

### Azure Blob DataBus

The production provider uses only Azure Blob data-plane APIs. Keep credentials
out of attributes, resolve the connection string from host configuration, and
bind it during service setup:

```csharp
var blobConnectionString = configuration.GetConnectionString("AzureBlobDataBus")
    ?? throw new InvalidOperationException(
        "Azure Blob DataBus configuration is required.");

services.AddArkAzureBlobMessagingDataBus(
    new AzureBlobDataBusOptions
    {
        ContainerName = "amf1-databus",
        Prefix = "amf1/",
        MinimumAttachmentLifetime = TimeSpan.FromDays(7),
        ConnectionString = blobConnectionString,
        EnsureContainer = false
    },
    networkOptions);
```

For managed identity, bind the Blob service URI to the same `ConnectionString`
property, for example `https://<account>.blob.core.windows.net/`. The provider
uses `DefaultAzureCredential`; the hosting identity needs Blob data permissions
only. `EnsureContainer = true` creates the dedicated container when needed.
Otherwise startup probes it and fails clearly when IaC has not created it.

The storage account lifecycle policy is an infrastructure prerequisite. Runtime
startup never reads or changes the account-wide policy. Apply a rule scoped to
the configured container and prefix, for example:

```json
{
  "rules": [
    {
      "name": "amf1-databus-attachment-cleanup",
      "enabled": true,
      "type": "Lifecycle",
      "definition": {
        "filters": {
          "blobTypes": [ "blockBlob" ],
          "prefixMatch": [ "amf1-databus/amf1/" ]
        },
        "actions": {
          "baseBlob": {
            "delete": { "daysAfterModificationGreaterThan": 7 }
          }
        }
      }
    }
  ]
}
```

Set the delete age to at least `MinimumAttachmentLifetime`, rounded up to the
policy's unit. Azure lifecycle changes can take up to 24 hours to take effect,
and deletion is asynchronous rather than an exact deadline. Include message
TTL, backlog, outages, deployment delays, and outbox dwell time when sizing the
minimum lifetime.

## 5. Add messaging pipeline steps

Incoming and outgoing steps are opt-in and host-local. Compose them around the
stable `MessagingPipelineStage` positions; the host's registered
`IMessagingPipelineProcessor` resolves and invokes them. Each invocation receives
a fresh context and items bag. Steps may add application headers before serialization, but `amf1-*`
routing, content, encoding, attachment, and identity headers are framework-owned
and cannot be overridden.

`UserContextIncomingStep` and `UserContextOutgoingStep` copy selected
`ark-user-*` claims used by the existing Rebus integration; email claims are
intentionally excluded. Register them only when the host provides a principal
accessor. `OpenTelemetryIncomingStep` and
`OpenTelemetryOutgoingStep` propagate the Azure SDK-compatible W3C-encoded
`Diagnostic-Id` and baggage headers and are also opt-in. Exceptions and
cancellation pass through unchanged; settlement remains the dispatch layer's
responsibility. `OpenTelemetryProcessingMetricsStep` is the corresponding
incoming metrics step. Native messaging metrics use semantic-convention version
1.37.0 and the `Ark.MediatorFramework.Messaging` meter. The baseline records
`messaging.client.operation.duration` for send, publish, and defer;
`messaging.process.duration` through final settlement;
`messaging.message.time_in_queue` when a valid sent timestamp exists;
`messaging.process.messages` with complete, abandon, or dead-letter outcomes;
and native `messaging.process.attempts`. Only bounded topology attributes are
emitted; message IDs, correlation IDs, attachment IDs, and exception text are
excluded. Instruments exist by default but remain inert without a listener.
Collection and export are opt-in through the host's OpenTelemetry meter
provider.

## 6. Configure local settings

Copy, do not commit:

```powershell
Set-Location samples/Ark.MediatorFramework.Sample/Core/Hosts/Functions/Ark.MediatorFramework.Sample.Core.Functions.Api
Copy-Item local.settings.json.example local.settings.json
func start
```

Use environment variables or managed identity for secrets. A local connection
string is acceptable for a developer machine; it must never be checked in.

Set an empty Functions route prefix when the generated route already includes
`/api`:

```json
{
  "Values": {
    "FUNCTIONS_WORKER_RUNTIME": "dotnet-isolated",
    "FUNCTIONS_EXTENSION_VERSION": "~4"
  },
  "Host": {
    "localHttpPort": 7071,
    "extensions": {
      "http": {
        "routePrefix": ""
      }
    }
  }
}
```

## 7. Understand the Rebus boundary

The Functions process:

- receives HTTP-triggered requests;
- executes the application pipeline;
- sends owned messages through the native outbox and Service Bus;
- receives native messaging through generated Functions triggers when composed
  for a messaging participant;
- does not start a Rebus worker, Rebus outbox processor, native SQL outbox
  processor, or request/reply endpoint.

The standalone processor receives `CompleteGreetingCompositionRequest` and
updates durable state. This separation lets Functions scale independently from
background processing.

Application handlers use `Ark.Tools.MediatorFramework.IBus` and
`MessagingFailed<T>` in both modes. Separate Rebus and native topology
compositions may reuse the same declaration types as generator input. A Rebus
host marks a sealed partial class with
`ArkRebusHostAttribute`, and uses generated routing, filtered dispatch adapters,
retry options, requirements, and post-start subscriptions. A native Functions
messaging host uses generated triggers instead. Reuse does not join the physical
topologies: every actual message path must be all-Rebus or all-native. Rebus and
native participants cannot exchange messages because their headers and persisted
wire formats are incompatible, and they must not share queues, topics,
subscriptions, or outbox rows.

## 8. Authentication and supported features

Every generated trigger is `AuthorizationLevel.Anonymous`; ASP.NET Core
authentication and authorization still enforce the application policy. Never
trust a caller-supplied `X-MS-CLIENT-PRINCIPAL` header without validating its
platform origin.

The sample demonstrates JSON binding, validation, ProblemDetails, ETags,
paging, uploads/downloads, and generated versioned routes. Functions messaging
also validates MessagePack and Google.Protobuf contract shapes at compile time;
the host must still register the selected formatter or parser at startup.
MessagePack HTTP contracts are excluded because the Functions binding does not
provide the same formatter. Read [Serialization](serialization.md) before
enabling a transport-specific format.

OpenAPI document production is excluded from Azure Functions hosting (AZD-11):
the official Functions OpenAPI extension is in maintenance mode and would
diverge from the Minimal API surface. Host the same contracts behind
[Minimal API](http-endpoints.md) when an [OpenAPI document](openapi.md) is
required.

`IAsyncEnumerable<T>` [streaming endpoints](streaming.md) are supported: the
Core Tools boundary suite proves the first JSON array item reaches the client
before the producer completes and that client disconnect cancels the handler
(AZD-06, `StreamingDeliversFirstItemBeforeProducerCompletes` and
`ClientDisconnectCancelsStreamingHandler`). Responses stream through the
ASP.NET Core integration without buffering the complete payload.

System.Text.Json serializes the stream with the host's JSON options. In a
trimmed app with reflection-based JSON disabled, add the stream type itself, not
only its item type, to the source-generated context passed to
`AddArkAzureFunctions`, for example
`[JsonSerializable(typeof(IAsyncEnumerable<Book>))]`.

## 9. Test the boundary

Application tests should dispatch contracts directly. A Functions boundary test
must launch the built host with a dynamically allocated loopback port, wait for
`/healthCheck`, call the generated route, and fail on early process exit or
readiness timeout. Do not silently skip when Core Tools is absent.

The repository boundary project is
`tests/Ark.Tools.MediatorFramework.AzureFunctions.Boundary.Tests`; the sample
also covers the composition of every Functions app in
[`FunctionsCompositionTests.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/Functions/Ark.MediatorFramework.Sample.Core.Functions.Tests/FunctionsCompositionTests.cs).

## Logical names and provider entities

Messaging contracts, participants, networks, topics, and subscriptions use
lowercase logical names. Names are non-empty and may contain letters, digits,
`-`, `_`, `.`, and `/`; separators may not be repeated or appear at either
edge. Logical names are retained in `amf1-msg-type`, registries, and API
snapshots. Azure Service Bus and Storage Queue adapters map them
deterministically to provider names, preserving supported characters when
possible and otherwise appending a SHA-256 suffix to a readable prefix.
The mapping is deterministic and shared by generated trigger attributes,
Functions metadata, resource operations, and runtime send/publish calls.
Native names are length-limited (260 characters for Service Bus and 63 for
Storage Queue); a complete logical name that cannot fit is shortened with the
hash suffix, so distinct logical names do not silently share an address.
`FormerNames` are receive-only aliases and never create topology resources;
renaming a publisher or current contract name requires explicit migration.

## Messaging metrics

Native messaging metrics use the stable OpenTelemetry messaging semantic
conventions version 1.37.0 and the `Ark.MediatorFramework.Messaging` meter.
The baseline records `messaging.client.operation.duration` (seconds) for
send, publish, and defer; `messaging.process.duration` (seconds) through final
settlement; `messaging.message.time_in_queue` (seconds) for valid timestamps;
`messaging.process.messages` outcomes; and native
`messaging.process.attempts`. Network, participant, contract, transport, and
operation values are bounded topology attributes. Message IDs, correlation
IDs, attachment IDs, and exception text are never recorded.

Instrumentation is present and inert by default. Collection is opt-in:
configure an OpenTelemetry meter provider with
`AddMeter(OpenTelemetryProcessingMetricsStep.MeterName)`; no exporter is
required by the messaging runtime.

## Trimming and ReadyToRun

Azure Functions supports ReadyToRun but not Native AOT deployment. Compile a
Linux 64-bit app as ReadyToRun to reduce its cold start:

```xml
<RuntimeIdentifier>linux-x64</RuntimeIdentifier>
<PublishReadyToRun>true</PublishReadyToRun>
```

Generated functions bind requests without reflection, so an app can also be
published trimmed. In a trimmed app, `AddArkAzureFunctions` skips the reflection-based Ark
JSON defaults, so pass a `JsonSerializerContext` covering every contract and
response type, with the converters it needs in
`[JsonSourceGenerationOptions(Converters = ...)]`:

```csharp
builder.Services.AddArkAzureFunctions(ApiJsonContext.Default);
```

The Functions worker and its ASP.NET Core integration report trimming warnings of
their own, so test a trimmed app before deploying it. Dapper and SimpleInjector
are not trim compatible.

A trimmed app also needs workarounds for the Functions worker, which bootstraps through reflection: the
[Native AOT investigation](../design/mediator-framework/native-aot-investigation.md) lists them, and its prototype
runs a trimmed, ReadyToRun Functions app end to end. Native AOT publishing succeeds, but the worker fails at startup.
