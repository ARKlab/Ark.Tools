# Host setup and composition

The framework has two deliberate seams:

- **Application composition** registers business behavior and shared services.
- **Host composition** registers a transport and maps generated endpoints.

Do not put ASP.NET Core, gRPC server, or Rebus transport objects in a handler.
The sample keeps the first seam in
[`ApplicationComposition.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Ark.MediatorFramework.Sample.Core.Application/Host/ApplicationComposition.cs)
and the web seam in
[`SampleStartup.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/Web/Ark.MediatorFramework.Sample.Core.Web.WebInterface/SampleStartup.cs).

SimpleInjector remains the authoritative application container. When a host also
owns an `IServiceCollection` and generated endpoints or native messaging resolve
mediator processors from Microsoft DI, register the bridge once:

```csharp
services.AddArkSolidProcessors(container);
```

The bridge exposes `IRequestProcessor`, `IQueryProcessor`, and
`ICommandProcessor` through Microsoft DI while keeping handler registrations,
decorators, and verification in SimpleInjector. It creates a scope using the
container's configured `DefaultScopedLifestyle` when a host call begins and
reuses the ambient scope for nested dispatch.

SimpleInjector cannot run in a Native AOT app. There, register the handlers in
Microsoft DI as closed services and add the Microsoft DI processors instead:

```csharp
services.AddScoped<IQueryHandler<GetBookQuery, Book>, GetBookQueryHandler>();
services.AddArkSolidServiceProviderProcessors();
```

Their typed `ExecuteAsync<TQuery, TResult>` overloads, which generated endpoints
and messaging dispatch call, resolve the handler without reflection. Microsoft DI
has no open-generic decorators, so wrap each handler in its decorators when you
register it; the
[Native AOT composition comparison](../design/mediator-framework/aot-di-comparison.md)
shows a generic helper that does this.

## Fluent native messaging composition

Native messaging hosts use one composition call for the generated network and
participant. The callback must select exactly one hosting mode and explicitly
choose its transport and DataBus:

```csharp
services.ConfigureArkMessaging(
    SampleMessagingNetwork.CreateOptions(),
    SampleMessagingNetwork.Registry,
    messaging =>
{
    messaging.Producer<SampleMessagingApiParticipant>(producer => producer
        .UseTransport(transport => transport.UseServiceBus(client))
        .UseDataBus(dataBus => dataBus.UseInMemory())
        .UseSerialization(serialization => serialization.UseMessagePack())
        .UseOutbox(outbox => outbox.UseEnqueue()));
});
```

`UseServiceBus(client)` hands the client to the composition: the service
provider disposes the transport, and with it the client, when the provider is
disposed. A transport passed with `Use(transport)` or `UseTransport(transport)`
stays owned by the caller, who disposes it.

The build fails with [`ARKMSG030`](../analyzer-rules/ARKMSG030.md) when the
selected transport lacks a capability that the network requires. If the compiler
cannot see the transport or the network, startup reports it.

A transport that does not manage its own resources needs an explicit seam when
the network uses `CreateIfMissing`. With it, Producers provision their topics,
and Receivers also their identity queue and forwarding subscriptions:

```csharp
.UseTransport(transport => transport.UseServiceBus(client, configureServiceBus))
.UseResourceManagement(new ServiceBusTransportManagement(
    administrationClient,
    serviceBusOptions))
```

Pass the same Service Bus options to `ServiceBusTransportManagement` that the
transport uses (`configureServiceBus` and `serviceBusOptions` describe the same
`ServiceBusMessagingOptions`). The transport plans lock renewal against its
declared lock duration; the management seam creates the queues and subscriptions
with its own. If they differ, provisioned entities carry a lock duration the
processor does not expect.

Use `Receiver<TParticipant>(container, ...)` for a custom receive host. Azure
Functions hosts use `ConfigureArkMessagingFunctions` and select either Service
Bus or Storage Queue. Generated network, participant, and Functions metadata are
resolved by the composition layer; application handlers remain in Simple
Injector, with the processor bridge exposing them to the Functions host.
`Ark.Tools.MediatorFramework.AzureFunctions` itself is container-agnostic and
resolves processors from Microsoft dependency injection only; bridge it into
SimpleInjector with `AddArkSolidProcessors` and, for the reverse direction
(`IBus`/`IContextProvider<ClaimsPrincipal>`),
`Ark.Tools.MediatorFramework.AzureFunctions.SimpleInjector`'s
`AddArkAzureFunctionsSimpleInjectorBridge`.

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

The Functions entry point rejects in-memory receive transport and hosted native
outbox processing. The bus stages the sends made in an `OutboxScope` with or
without `UseOutbox()`; polling remains owned by a separate native host.

## Layer responsibilities

| Layer | Owns | Does not own |
| --- | --- | --- |
| API assembly | Public requests, queries, responses, DTOs, public auth metadata, API JSON context | Handlers, persistence, queue topology |
| Application assembly | Handlers, validators, authorization handlers, services, DAL, internal messages, application JSON context | `HttpContext`, `ServerCallContext`, transport setup |
| Web host | ASP.NET Core auth, JSON, MessagePack, OpenAPI, gRPC, endpoint mapping | Business transactions |
| Processor | Input queue, generated message handlers, retries, and in the Rebus variant the outbox processor | HTTP route binding |
| Functions host | Isolated-worker HTTP boundary and generated messaging triggers, one app per participant | Rebus or outbox polling |
| Native outbox processor | Existing SQL outbox polling and raw-envelope dispatch | Receive queue, subscriptions, application handlers |

The API and Application assemblies take their contract attributes, such as
`[HttpEndpoint]`, `[GrpcMethod]`, `[GrpcService]` and `[McpTool]`, from
`Ark.Tools.MediatorFramework`, plus serializer packages such as MessagePack and
protobuf-net. Only hosts reference transport packages such as
`Ark.Tools.MediatorFramework.MinimalApi` and `Ark.Tools.MediatorFramework.Grpc`,
which bring in ASP.NET Core.

## Register the application graph

The sample takes its persistence from `ApplicationOptions` (a SQL connection
string, or an in-memory context factory in tests), then registers handlers and
decorators:

```csharp
ApplicationComposition.Register(
    container,
    new ApplicationOptions
    {
        SqlConnectionString = configuration.GetConnectionString("Sample"),
    });

container.RegisterAuthorization();
container.RegisterAuthorizationHandler<ScopeAuthorizationHandler>();
```

The registration order is meaningful:

1. data context and outbox factory;
2. clocks, stores, and application services;
3. validators and the null-validator fallback;
4. concrete handlers;
5. validation/audit decorators;
6. optimistic-concurrency retry decorator last.

The retry decorator must wrap the complete handler pipeline. Otherwise a retry
can skip validation or auditing.

## Configure the common Rebus behavior

The sample's `RebusHosting` library is shared by every process of the WebRebus
variant: the one-way sender and each processor. Its `Configure<THost>` keeps
routing, serialization, user context, telemetry, and NLog behavior consistent:

```csharp
config.Routing(configureRouting);
config.Logging(logging => logging.NLog());
config.Serialization(serializer =>
{
    var rebusOptions = new JsonSerializerOptions
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    }.ConfigureArkDefaults();
    rebusOptions.TypeInfoResolver = ApplicationJsonSerializerContext.Default;
    serializer.UseSystemTextJson(rebusOptions);
});
config.Options(options =>
{
    options.AutomaticallyFlowUserContext(container);
    options.UseOpenTelemetry(container);
    options.UseOpenTelemetryMetrics(container);
    configureOptions(options);
});
```
Source: [`RebusHosting.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/WebRebus/Ark.MediatorFramework.Sample.Core.WebRebus.Hosting/RebusHosting.cs)

The source-generated application context includes application-owned Rebus
messages and the public payload types nested inside them. This avoids silently
falling back to reflection-based JSON metadata in a worker.

Bind each Rebus host class to one shared-network participant with
`[ArkRebusHost(typeof(MyParticipant))]` on a sealed partial class implementing
`IArkRebusHost`. Generated host assistance
provides participant-derived routing, receive adapters, exact retry mapping,
post-start event subscriptions, the transport-neutral bus adapter, and an
immutable requirements descriptor. Application handlers remain explicitly
registered by the application composition.

Generated Rebus registration is application-container-owned by default. The
sample appends the generated `IHandleMessages<T>` implementations into
SimpleInjector:

```csharp
THost.Register(
    (serviceType, implementationType) =>
        container.Collection.Append(serviceType, implementationType));
```
Source: [`RebusHosting.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/WebRebus/Ark.MediatorFramework.Sample.Core.WebRebus.Hosting/RebusHosting.cs)

If a future generator API offers Microsoft DI registration helpers, they remain
opt-in host choices. They do not replace application-container ownership.

The declaration is shared generator input, not a wire bridge. A deployed network
must be entirely Rebus or entirely native messaging; never bind some
participants to Rebus and others to native Functions. The stacks use incompatible
headers, envelopes, serializers, topology, and persisted outbox rows.

Keep transport and credentials, serializer, subscription storage, workers,
timeouts, Rebus pipeline steps, compression/DataBus providers, and outbox
processor ownership in host code. Rebus and native messaging may share
application contracts and handlers, but their persisted messages and topology
are not interoperable.

## Configure ASP.NET Core

The web host performs these steps:

```csharp
builder.UseArkMinimalApiStartupDiagnostics();
builder.Host.ConfigureNLog("Ark.MediatorFramework.Sample.Core.Web.WebInterface");

services.AddArkMinimalApiHost(container, options =>
{
    options.RequireAuthenticatedUser = true;
    options.CrossWireContainer = (simpleInjector, serviceProvider) =>
        simpleInjector.RegisterInstance(
            serviceProvider.GetRequiredService<IHttpContextAccessor>());
});
services.AddArkMinimalApiSecurity();
services.AddArkProblemDetailsExceptionHandler();
services.AddCodeFirstGrpc(options =>
    options.Interceptors.Add<ArkGrpcErrorInterceptor>());
services.AddCodeFirstGrpcReflection();
```

The sample also adds MessagePack, OpenTelemetry, authentication, and
versioned OpenAPI. Add only the capabilities the host intends to expose.

## Configure source-generated JSON

The Application assembly owns `SampleApiJsonSerializerContext`, outside the
public contracts assembly so that it sees the converters of the contracts' value
objects. The host combines it with Ark defaults:

```csharp
services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.ConfigureArkDefaults();
    options.SerializerOptions.RespectNullableAnnotations = true;
    options.SerializerOptions.RespectRequiredConstructorParameters = true;
    options.SerializerOptions.TypeInfoResolver =
        JsonTypeInfoResolver.Combine(
            SampleApiJsonSerializerContext.Default,
            ApplicationJsonSerializerContext.Default,
            new DefaultJsonTypeInfoResolver());
});
```

Use the contexts' `Default` instances and set the options on the host options. A
context used as a resolver follows the options it is given, so options passed to
the context constructor do not apply. See
[Serialization](serialization.md).

## Middleware order

```csharp
app.UseArkMinimalApiSecurity();
app.UseArkProblemDetailsExceptionHandler();
app.UseArkMinimalApiHost(container);

app.UseEndpoints(endpoints =>
{
    endpoints.MapArkEndpoints<SampleEndpointContext>(
        versionPrefix: "/api/v{version}");
    endpoints.MapArkMinimalApiHost();
    endpoints.MapArkGrpcServicesFromAssembly<RefreshGreetingCommand>();
    endpoints.MapCodeFirstGrpcReflectionService().AllowAnonymous();
    endpoints.MapOpenApi().AllowAnonymous();
});
```

For Minimal API endpoint discovery, declare an explicit partial context:

```csharp
[ArkGenerateMinimalApiForAssembly(typeof(RefreshGreetingCommand))]
public partial class SampleEndpointContext
{
}
```

`ArkGenerateMinimalApiForAssemblyAttribute` selects one or more contract assemblies at
compile time. The generator does not scan unrelated references, and generated
output remains deterministic. `MapArkEndpointsFromAssembly<TAssemblyMarker>`
remains available for compatibility; new hosts should use the context form.

Keep security headers outermost, exception mapping before the host middleware,
and the host middleware before generated endpoints. The host middleware
establishes the authenticated principal and SimpleInjector scope that the
generated endpoint consumes.

## Choose the assembly context

The context attributes select assemblies scanned by the generator:

- use `[ArkGenerateMinimalApiForAssembly(typeof(RefreshGreetingCommand))]` for Minimal API
  and HTTP contract discovery;
- use `[ArkGenerateGrpcForAssembly(typeof(RefreshGreetingCommand))]` with
  `MapArkGrpcServices<TContext>` for gRPC;
- use `[ArkGenerateRebusForAssembly(typeof(RefreshGreetingCommand))]` with
  `RegisterArkRebusHandlers<TContext>` for Rebus.

The attribute argument does not itself register anything. It is only a compile-
time assembly anchor.

## Separate process composition

Each processor is a separate executable and container:

```csharp
await using var container = RebusHosting.CreateContainer(
    new ApplicationOptions { SqlConnectionString = sql });
RebusHosting.Configure<WorkerRebusHost>(
    container,
    transport => transport.UseAzureServiceBus(
        serviceBus,
        SampleMessagingParticipant.Identity),
    startOutboxProcessor: true);

using var host = builder.Build();
container.Verify();
container.StartBus();
await WorkerRebusHost
    .SubscribeAsync(container.GetInstance<Rebus.Bus.IBus>())
    .ConfigureAwait(false);
await host.RunAsync().ConfigureAwait(false);
```
Source: [`Program.cs`](../../samples/Ark.MediatorFramework.Sample/Core/Hosts/WebRebus/Ark.MediatorFramework.Sample.Core.WebRebus.Processor/Program.cs)

The web host can share an in-memory network in tests, but it must not share a
SimpleInjector container or message scope with the processor. Production uses
Azure Service Bus, as above.

## Compose Azure Functions messaging

`Ark.Tools.MediatorFramework.AzureFunctions` packages the Functions trigger
generator under `analyzers/dotnet/cs` and depends on the transport-neutral
`Ark.Tools.MediatorFramework.Messaging` runtime. The generated manifest carries
the network and participant descriptor used by startup:

```csharp
builder.Services.ConfigureArkMessagingFunctions(
    builder.Configuration,
    ArkGeneratedMessagingFunctions.Manifest,
    messaging => messaging
        .UseTransport(transport => transport.UseServiceBus())
        .UseDataBus(dataBus => dataBus.UseInMemory())
        .UseOutbox(outbox => outbox.UseEnqueue()));
```

Startup resolves the connection from the generated host binding, validates
network capabilities, consumed-message handlers, and the generated trigger
binding, then registers the native restricted `IBus`, codecs, host-local
pipeline steps, dispatcher, settlement, and resource lifecycle against
Microsoft dependency injection. It rejects receive-capable InMemory composition
and transport/manifest drift. Applications composed with SimpleInjector bridge
handlers and processors with `Ark.Tools.Solid.SimpleInjector` and, for
`IBus`, with
`Ark.Tools.MediatorFramework.AzureFunctions.SimpleInjector`.

The connection key accepts either a scalar connection string/namespace or the
standard Functions identity-based child settings
`fullyQualifiedNamespace` (Service Bus) and `queueServiceUri` (Storage Queue).
Set the optional `clientId` child for a user-assigned managed identity.

Use `ConfigureArkMessaging` from the messaging package for producer-only
Minimal API, console, and client processes. Its `Producer` path registers
routing, serialization, DataBus, outgoing steps, and the restricted bus only; it
does not register a dispatcher, trigger, queue, subscription, or receive worker.
Publisher-owned topics are still reconciled when lifecycle management is
enabled.

Functions composition never starts a Rebus receiver, Rebus outbox processor, or
native SQL outbox processor. The sample Functions host is native-only; a
Rebus topology is a separate all-Rebus deployment, as in the `WebRebus` variant.

## Host the native SQL outbox processor separately

A handler enlists the application's `IOutboxContextCore` with `_bus.Enlist(context)`,
which opens an `OutboxScope` (from `Ark.Tools.Outbox`), sends or publishes through
`IBus`, completes the scope, and then commits. The application transaction commits both state and
validated envelopes, or rolls both back:

```csharp
using var scope = _bus.Enlist(context.OutboxContext);
await _bus.Send(new ProcessBookPrintProcessRequest { Id = process.Id }, cancellationToken: ctk);
await scope.CompleteAsync(ctk);
await context.CommitAsync(ctk);
```

`Enlist` reads like `Ark.Tools.Outbox.Rebus`'s `bus.Enlist(context)` and is the
same as `new OutboxScope(context)`. The scope is ambient, like Rebus's
`RebusTransactionScope`: open it in the method that sends. Every bus honors it, because the outbox wraps the transport, not the
bus: a send made in an open scope is staged in the scope instead of reaching the
transport. Disposing the scope without completing it discards the staged
messages; sends made outside a scope go straight to the transport. Handlers need
no outbox-specific dependency and no check that the bus supports one.

`UseOutbox()` is optional and starts no polling loop, so it is safe in sender and
Functions processes. Staged rows need an outbox processor host that drains the
same outbox store.

For local development of a host that has no outbox to drain, such as an Azure
Functions-only deployment, select the pass-through:

```csharp
producer.UseOutbox(outbox => outbox.UseDevelopmentPassthrough());
```

Handlers keep opening and completing their `OutboxScope` unchanged, but the scope
stages nothing, and each send goes straight to the transport when the handler
makes it. This is **not atomic**: the message is
sent before the application transaction commits, so a failed commit leaves a
message sent for a change that was not stored. The participant's startup check
refuses to start the host unless its `IHostEnvironment` is `Development`; a host
without a registered `IHostEnvironment` is refused too. Do not use it in
production.

Under Rebus the outbox is Rebus's transport decorator, `Outbox(...)`, which stages
the sends made in an open `OutboxScope`. Pass `outboxEnabled: true` to
`RebusMessagingBus` when its transport is configured with it; otherwise a send
made in an open scope throws, instead of reaching the broker before the
application commits. Rebus-only code that enlists explicitly with
`bus.Enlist(context)` keeps working unchanged, and its enlistment takes
precedence over an enclosing `OutboxScope`.

An always-running custom process owns the complementary registration:

```csharp
services.AddSingleton<IMessagingTransport>(transport);
services.AddArkMessagingOutboxProcessor(outboxContextFactory, batchSize: 10);
```

`UseOutbox(contextFactory, batchSize)` registers the same processor from the
participant's composition.

When a network that requires `MessagingCapabilities.OrderedDelivery` writes to the
outbox, name that network in the registration:

```csharp
services.AddArkMessagingOutboxProcessor<OrdersNetwork>(outboxContextFactory);
```

You can still run several instances of this process. One instance sends at a time, in
the order of the outbox table, and another one takes over when it stops. The processor
waits for a message that an open transaction has written. If the wait is longer than the
SQL command timeout, the poll fails with an error, sends nothing and tries again later.
Keep these transactions short, and do not read or clear the outbox after a send in the
same transaction, because this can cause a deadlock. `UseOutbox(contextFactory, batchSize)` reads the requirement from
the network of the participant.

The lock is a SQL Server application lock of the database, so any user of that database
can hold it. Processors without the lock see an empty outbox and report no error. Alert
on the age of the oldest outbox message, which also shows a send that does not return.

The outbox context must implement `IOutboxExclusiveContext`. The contexts of
`Ark.Tools.Outbox.SqlServer` and the in-memory outbox implement it. If your context wraps
one of them, implement the interface and forward the call. A processor that is registered
without the network does not keep the order, so it fails when it finds a message with an
ordering key. If a host of an unordered network writes to the same table, compose it with
`UseEnqueue()` and let the processor of the ordered network send.

The registered `MessagingOutboxProcessor` is the single `IHostedService` for the
reserved `outbox-processor` identity. It uses the existing
`OutboxProcessorBase` bounded polling, SQL peek-lock, commit-after-acceptance,
error backoff, and cooperative cancellation behavior. Within a polled batch it
sends to different queues and topics concurrently and to each queue or topic in
outbox order, with no ordering between destinations; if any send fails, the
batch is not committed and is retried. It owns no participant
queue or subscriptions. Registering it twice, composing it with Functions, or
using `outbox-processor` as an application participant fails composition.

Choose one durable adapter for a topology. A Rebus host keeps
`Ark.Tools.Outbox.Rebus` and its Rebus processor; a native host uses the validated
AMF envelope producer and `MessagingOutboxProcessor`. They may use the same
application context contract, but must not drain each other's rows.

## Startup checklist

- Verify the container before accepting requests.
- Register every validator and a null-validator fallback.
- Register an `IContextProvider<ClaimsPrincipal>` for each process role.
- Configure source-generated JSON for both HTTP and Rebus.
- Add `logging.NLog()` to every Rebus configuration.
- Map only the public API assembly for public transports.
- Register internal message handlers only in the processor.
- Add a focused host-boundary test for startup and generated endpoints.

## Opt-in messaging metrics

Native messaging instrumentation is always available through
`System.Diagnostics.Metrics`, but collection and export remain host choices.
Add `OpenTelemetryProcessingMetricsStep.MeterName` to the host's meter
provider when producer latency, queue delay, processing duration, settlement
outcomes, or native delivery attempts are needed. The stable metric contract
uses OpenTelemetry messaging semantic conventions 1.37.0 and seconds for
duration instruments; only bounded topology attributes are emitted.
