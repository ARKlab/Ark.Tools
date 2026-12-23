# Ark.Tools OpenTelemetry reference

This document is the reference for the instrumentation and sampling behavior
implemented by Ark.Tools. It describes registrations, emitted signals, default
settings, and attributes. Provider-generated attributes follow the OpenTelemetry
semantic conventions for the provider version in use.

## Setup profiles

### ASP.NET Core on Azure

Registration:

```csharp
builder.Services.AddOpenTelemetry()
    .AddArkAspNetCoreOpenTelemetry(configuration: builder.Configuration)
    .AddArkAzureOpenTelemetry(builder.Configuration);
```

Implemented by `Ark.Tools.AspNetCore.OTel` (ASP.NET Core instrumentation) and
`Ark.Tools.OTel.Azure` (Azure SDK tracing, Azure resource detection and Azure Monitor export).

| Signal | Default registration | Notes |
|---|---|---|
| Resource | `AddArkTelemetryResource()` | Sets `service.name` to the entry assembly name and `service.version` to its informational version; `OTEL_SERVICE_NAME` and `OTEL_RESOURCE_ATTRIBUTES` override them. |
| Traces | `ark.tools.rebus` source | The source must also be used by Rebus through `UseOpenTelemetry`. |
| Traces | `ark.tools.outbox` source | Outbox batch spans emitted by `OutboxProcessorBase`. |
| Traces | ASP.NET Core instrumentation | Server spans for incoming requests. |
| Traces | `HttpClient` instrumentation | Captures outbound `HttpClient` requests, including Flurl clients built on `HttpClient`. |
| Traces | `Microsoft.Data.SqlClient` instrumentation | SQL spans; `RecordException = true`. Spans to the NLog database are dropped. |
| Traces | `Azure.*` sources | Azure SDK spans, Service Bus included, with or without a connection string. The setup enables the Azure experimental ActivitySource switch unless the application already set it, and drops the `HttpClient` span nested under an Azure SDK span. |
| Metrics | `ark.tools.rebus` meter | Rebus metrics are emitted only when `UseOpenTelemetryMetrics` is installed in the Rebus pipeline. |
| Metrics | `ark.tools.outbox` meter | Outbox metrics. |
| Metrics | `System.Net.Http`, `Microsoft.AspNetCore.Hosting`, `System.Runtime` meters | HTTP client and server metrics, .NET runtime and process metrics, except the instruments in `ArkOtelConfig.DroppedMetrics`. |
| Metrics | SQL Client instrumentation | Provider SQL client duration metrics. |
| Logs | OpenTelemetry logger provider | Only `Error` and `Critical` records are enabled for OTel export. |

Azure Monitor is configured only when `ApplicationInsights:ConnectionString`
(configuration key) or the `APPLICATIONINSIGHTS_CONNECTION_STRING` environment
variable contains a value. Without a connection string the setup remains
exporter-neutral.

### Exporter-neutral Rebus

Registration in Rebus:

```csharp
options.UseOpenTelemetry(container);
options.UseOpenTelemetryMetrics(container);
```

The extensions install the Rebus pipeline steps. Adding the
`ark.tools.rebus` source or meter alone does not create signals.

### Exporter-neutral Outbox

Registration:

```csharp
builder.Services.AddOpenTelemetry()
    .AddArkOutboxOpenTelemetry();
```

Implemented by `Ark.Tools.Outbox.OTel`. `AddArkOpenTelemetry` and the setups built
on it already collect the Outbox source and meter; use this registration in a
custom chain. It is independent of Rebus. The signals are emitted by `OutboxProcessorBase`, so
other outbox implementations can use the same contract.

### Exporter-neutral ResourceWatcher

Registration:

```csharp
builder.Services.AddOpenTelemetry()
    .AddArkResourceWatcherOpenTelemetry();
```

`AddArkOpenTelemetryForWorkerHost` is the worker-host convenience extension: it
also adds the Ark pipeline (`AddArkOpenTelemetry`). This registration is opt-in.

## Instrumentation contracts

### HTTP client

Registration: `AddHttpClientInstrumentation()`.

| Signal | Name/source | Attributes |
|---|---|---|
| Span | Provider `HttpClient` instrumentation | Provider-generated HTTP client semantic-convention attributes, such as method, URL/route, status, server address/port, and error details. |
| Meter | `System.Net.Http`, registered by `AddArkOpenTelemetry` | Native .NET HTTP client metrics. |

Ark.Tools does not add a custom HTTP span or meter. `AddArkAzureOpenTelemetry`,
like the Azure Monitor Distro, drops an `HttpClient` span whose parent comes from the
`Azure.Core.Http` source, because the Azure SDK span already describes the same
call; an application `FilterHttpRequestMessage` still applies.

### Microsoft SQL Server client

Registration: `AddSqlClientInstrumentation()` for tracing and metrics.

| Signal | Name/source | Attributes |
|---|---|---|
| Span | Provider SQL Client instrumentation | Provider-generated database attributes, including current `db.system.name`, `db.namespace`, `server.address`, and query attributes when available. |
| Meter | Provider SQL Client instrumentation | Provider SQL client duration instrument and its provider-defined database attributes. |

Ark.Tools adds the following span behavior:

| Behavior | Default |
|---|---|
| Exception recording | Enabled (`RecordException = true`). |
| `db.query.text` | Removed on span completion. Set `IncludeSqlQueryText = true` in `configureArkOtel` only for controlled diagnostics. |
| Query label | A `-- otel-query-label: <label>` SQL comment adds the sanitized label as `db.query.label`. |
| Skipped labels | `outbox.peek-lock` is skipped by default. Additional labels can be supplied through `SqlQueryLabelsToSkip` in `configureArkOtel`. |
| Application filter | Composed with the Ark filter; both filters must accept a command for its span to be created. |

`ArkSqlClientSpanProcessor` performs query-label extraction and query-text
redaction on span completion, after the provider has populated database tags.
`ArkSqlDependencyFilterProcessor` drops the SQL spans of NLog's own database writes.
`AddArkOpenTelemetry` adds it when given configuration, using the
`ConnectionStrings:NLog.Database` connection string (also read as `NLog:Database`
or `NLog_Database`); the Application Insights customization path uses it too. It
matches SQL Server spans by:

```text
db.system.name = microsoft.sql_server
db.namespace   = <Initial Catalog>
server.address = <Data Source host>
```

It also accepts older SQL system values and equivalent legacy tags. A configured
`Data Source` is compared by host, without a protocol prefix, port or instance
name, so `tcp:localhost,1433` matches `server.address = localhost`. With a named
instance the instrumentation reports `db.namespace = <instance>.<database>`, which
also matches.

### Rebus

Source and meter: `ark.tools.rebus`.

#### Consumer span

| Field | Value |
|---|---|
| Name | `ark.tools.rebus.process` |
| Kind | `Consumer` |
| Tags | `messaging.system=rebus`, `messaging.operation.type=process`, `messaging.message.id`, `messaging.message.type`, `message.type`, `rebus.correlation_id` |
| Failure | `Status=Error` and an `exception` event with `exception.type`, `exception.message`, and `exception.stacktrace` |

#### Metrics

| Instrument | Unit | Attributes | Emission |
|---|---|---|---|
| `ark.tools.rebus.message_time_in_queue_success` | `ms` histogram | `message.type` | Success only; invalid/missing sent-time headers produce no queue-time measurement. |
| `ark.tools.rebus.message_processing_time` | `ms` histogram | `message.type`, `operation.result` | Always; `operation.result` is `success` or `failure`. |

Outgoing Rebus messages propagate the current W3C activity ID in the
`Diagnostic-Id` header.

### MediatorFramework messaging

Meter: `Ark.MediatorFramework.Messaging`. The metric contract follows
OpenTelemetry messaging semantic conventions 1.37.0. Instruments are created
by default and remain inert until a listener or provider subscribes.

| Instrument | Unit | Attributes | Emission |
|---|---|---|---|
| `messaging.client.operation.duration` | `s` histogram | `messaging.system`, `messaging.operation.name`, `messaging.destination.name`, `messaging.destination.kind`, `messaging.network.name`, `messaging.source.name`, `messaging.message.type` | Send, publish, and defer, including rejected operations. |
| `messaging.process.duration` | `s` histogram | Bounded topology attributes plus `messaging.process.result` | Complete receive processing, including final settlement. |
| `messaging.message.time_in_queue` | `s` histogram | Bounded topology attributes plus `messaging.process.result` | Only when a valid sent timestamp is available; negative values are clamped to zero. |
| `messaging.process.messages` | `{message}` counter | Bounded topology attributes plus `messaging.process.result` | One count for each final complete, abandon, or dead-letter outcome. |
| `messaging.process.attempts` | `{attempt}` histogram | Bounded topology attributes plus `messaging.process.result` | Native delivery count only, or the number of handler starts for an ordered participant in Azure Functions; absent when the transport does not provide a positive count. |
| `messaging.process.concurrency.limit` | `{worker}` up-down counter | `messaging.system`, `messaging.destination.name`, `ark.participant` | Delta on every limit change; returns to zero when the host stops. |
| `messaging.process.in_flight` | `{message}` up-down counter | Same | Delta as a worker takes and releases a delivery. |
| `messaging.process.buffered` | `{message}` up-down counter | Same | Delta as a delivery enters and leaves the prefetch buffer. |
| `messaging.process.throttled` | `{event}` counter | Same | One count per broker throttling response observed by the host. |
| `messaging.process.lock_renewals` | `{renewal}` counter | Same plus `outcome` (`renewed`, `lost`) | One count per renewal attempt. |

Registration: `AddArkMessagingInstrumentation()` from
`Ark.Tools.MediatorFramework.Messaging.OTel`.

#### Advanced tier (opt-in)

Meter: `Ark.MediatorFramework.Messaging.Advanced`, registered with
`AddArkMessagingAdvancedInstrumentation()`, which also sets
`MessagingProcessingOptions.AdvancedMetrics`. While that flag is false the
measurements are not computed at all.

| Instrument | Unit | Attributes | Emission |
|---|---|---|---|
| `messaging.receive.batch.size` | `{message}` histogram | `messaging.system`, `messaging.destination.name`, `ark.participant` | One record per successful receive call, zero included. |
| `messaging.receive.empty` | `{receive}` counter | Same | One count per receive that returned nothing. |
| `messaging.receive.backoff.interval` | `s` histogram | Same | The idle wait applied after an empty receive. |
| `messaging.process.queue_wait` | `s` histogram | Same | Buffer entry to handler start. |
| `messaging.process.settle.duration` | `s` histogram | Same | Settlement calls on transports that renew locks. |
| `messaging.concurrency.gradient` | `1` histogram | Same | One record per control interval. |
| `messaging.concurrency.decision` | `{decision}` counter | Same plus `reason` | One count per limit change. |

Message IDs, correlation IDs, attachment IDs, exception messages, and stack
traces are never metric attributes, on either tier. The sample registers these
meters only in its opt-in OpenTelemetry profile; an exporter is not required.

### Outbox

Source and meter: `ark.tools.outbox`.

#### Batch span

| Field | Value |
|---|---|
| Name | `ark.tools.outbox.process` |
| Kind | `Producer` |
| Tags | `messaging.system=outbox`, `messaging.operation.type=process`, `outbox.batch.size` |
| Failure | `Status=Error` and an `exception` event with standard exception tags |

Empty polling cycles do not create a span. A span covers a non-empty batch,
including message processing and context commit.

#### Metrics

| Instrument | Unit | Attributes | Meaning |
|---|---|---|---|
| `ark.tools.outbox.messages.processed` | `{message}` counter | `operation.result` | Number of messages in a processed batch. |
| `ark.tools.outbox.batch.size` | `{message}` histogram | `operation.result` | Number of messages retrieved by a poll. |
| `ark.tools.outbox.processing.duration` | `s` histogram | `operation.result` | Batch processing and commit duration. |

`operation.result` is `success` or `failure`. Batch size is not queue depth;
it does not add a database queue-depth query.

### ResourceWatcher

Source and meter: `ark.tools.resourcewatcher`.

All activity names are lowercase and dot-separated. The activity payload is
mapped to snake_case span attributes. `TimeSpan` values are emitted as
milliseconds and enum values as strings.

| Span | Kind | Attributes |
|---|---|---|
| `ark.tools.resourcewatcher.run` | `Internal` | `type`, `now`, `tenant`, then `resources_found`, result counts, and `elapsed` at completion |
| `ark.tools.resourcewatcher.get_resources` | `Internal` | `resources_found`, `elapsed`, `tenant` |
| `ark.tools.resourcewatcher.check_state` | `Internal` | `resources_new`, `resources_updated`, `resources_retried`, `resources_retried_after_ban`, `resources_banned`, `resources_nothing_to_do`, `tenant` |
| `ark.tools.resourcewatcher.process_resource` | `Internal` | `resource_id`, `index`, `total`, `process_type`, `modified_source`, `current_modified`, `tenant`, and `result_type` at completion |
| `ark.tools.resourcewatcher.fetch_resource` | `Internal` | `resource_id`, `index`, `total`, `process_type`, `tenant` |

Failures set `Status=Error` and add an `exception` event. ResourceWatcher also
retains its legacy diagnostic listener for non-OTel consumers.

| Instrument | Unit | Attributes |
|---|---|---|
| `ark.tools.resourcewatcher.runs` | counter | `outcome`: `success` or `failed` |
| `ark.tools.resourcewatcher.resources.listed` | counter | None |
| `ark.tools.resourcewatcher.resources.processed` | counter | `outcome`: `success`, `no_new_data`, `no_action`, `skip`, `banned`, or `failed` |

### Azure Service Bus

`AddArkAzureSdkInstrumentation` (from `Ark.Tools.OTel.Azure`, also used by
`AddArkAzureOpenTelemetry`) collects the Service Bus
producer/consumer spans through the `Azure.*` sources, with or without a connection string, and
drops receive spans (`ServiceBusReceiver.Receive`) before they use the sampler budget; settlement and lock renewal spans run inside message processing and follow its sampling decision. Azure SDK tracing for
Service Bus and Event Hubs is still experimental and needs
`Azure.Experimental.EnableActivitySource`; most other Azure SDK libraries released since
November 2023 trace without it. Azure.Core reads the switch once, when the first Azure SDK
client starts, so `Ark.Tools.OTel.Azure` sets it in the application's runtime
configuration through a `buildTransitive` props file (set the MSBuild property
`ArkEnableAzureSdkActivitySource` to `false` to opt out), and the setup sets it again for
project references unless the application already did. The other setups do not collect
Azure SDK spans. Ark.Tools does not add a custom meter
or custom tags. Provider-generated messaging attributes and propagation follow the
Azure SDK and OpenTelemetry semantic conventions.

## Adaptive sampler

The `ArkAdaptiveSampler` is always installed by Ark's OpenTelemetry setup. The
exporter-neutral `AddArkOpenTelemetry` (also called by `AddArkAspNetCoreOpenTelemetry`
and `AddArkOpenTelemetryForWorkerHost`) installs it with the
`ArkFailurePromotionProcessor`. When given an `IConfiguration`
(the worker host passes the host configuration), it binds `OTel:ArkAdaptiveSampler`; otherwise it uses
the documented defaults. `AddArkAzureOpenTelemetry(configuration)` also reads the legacy
`ApplicationInsights:ArkAdaptiveSampler` section, which `OTel:ArkAdaptiveSampler`
overrides. A `configureAdaptiveSampler` callback runs after the binding.
The Application Insights v3 compatibility path installs the same sampler through
`AddArkApplicationInsightsCustomizations`, which binds only
`ApplicationInsights:ArkAdaptiveSampler`.

The sampler and `ArkFailurePromotionProcessor` must share one
`FailedTraceRegistry` for whole-operation failure promotion.

The Azure Monitor exporter installs its own sampler. When a connection string is
configured, `AddArkAzureOpenTelemetry` sets `ArkAdaptiveSampler` again
after adding the exporter, so the Azure Monitor `TracesPerSecond` and
`SamplingRatio` options have no effect. Configure sampling with
`OTel:ArkAdaptiveSampler` instead.

### Decision order

| Condition | Decision |
|---|---|
| Span marked `ark.filtered=true`, or matching the pre-filter rules or `ArkAdaptiveSamplerOptions.Filter` on its name and creation tags | `Drop`, without using the budget |
| Local parent is recorded | `RecordAndSample` |
| Local parent is not recorded | `RecordOnly` |
| Parent is remote | Decided as a root (as a local parent when `RespectRemoteParentSampling` is `true`) |
| Trace is already registered as failed | `RecordAndSample` |
| Root bucket has tokens | `RecordAndSample` |
| Root bucket is empty | `RecordOnly` |

`RecordOnly` is intentional: the span remains available to completion
processors. It can be promoted if it fails.

### Completion and failure promotion

`ArkFailurePromotionProcessor` promotes a `RecordOnly` span only when its status
is `ActivityStatusCode.Error`. An `exception` event, an HTTP 5xx code or a gRPC
error code on an `Unset` or `Ok` span does not make it a failure: the producer
of the span decides. See
[Failure-first troubleshooting](sampling.md#failure-first-troubleshooting) for the
instrumentations that set `Error`.

HTTP 4xx codes alone are not failures: a 4xx span is promoted only when its
status is `ActivityStatusCode.Error`. OpenTelemetry HTTP client
instrumentation and Azure SDK client spans set that status for 4xx responses,
so a processor that runs before promotion can clear it to mark an expected
outcome, such as a 404 or 409 from Azure Storage. Azure SDK spans for a
`RequestFailedException` carry the error status and `error.type`, but no
`exception` event, so clearing the status is enough.

The processor promotes the failing span and live local ancestors, registers the
trace as failed, and promotes siblings or descendants that complete after the
failure is observed. Siblings already completed cannot be recovered.

Ark does not change the status of server 4xx spans: the instrumentation leaves
them `Unset`, and an `Error` set by the application or by an unhandled
exception is kept and promoted. `AddArkAzureOpenTelemetry` sets `Ok` on the
`Unset` ones, so Application Insights shows them as successes. See
[HTTP 4xx status](sampling.md#http-4xx-status).

Processors run in registration order. To run your own processor before
failure promotion, register it before calling the Ark setup:

```csharp
services.ConfigureOpenTelemetryTracerProvider(tracing =>
    tracing.AddProcessor(new ExpectedStorageErrorsProcessor()));
services.AddOpenTelemetry()
    .AddArkAspNetCoreOpenTelemetry(configuration: configuration)
    .AddArkAzureOpenTelemetry(configuration);
```

### Rate control

Each operation name gets a thread-safe token bucket by default. A bucket starts
with a two-second burst capacity. The adaptive controller periodically adjusts
the refill rates from observed traffic so that all buckets together export
about `TracesPerSecond` roots. Operations slower than the fair share get a
refill rate that covers their average traffic, though a burst larger than the
bucket is still limited; the busier operations split the rest of the budget evenly. Dynamic
operation names are bounded by `MaxOperationBuckets`; overflow shares the
`__overflow__` bucket. Disabling per-operation bucketing uses `__global__`.

### Options

Configuration section:
`OTel:ArkAdaptiveSampler`.

| Option | Default | Effect |
|---|---:|---|
| `TracesPerSecond` | `1.0` | Target root traces per second, in total across operation buckets. |
| `MovingAverageRatio` | `0.5` | Smooths rate increases: `0` adapts immediately; `1` never increases. Decreases apply at once. |
| `SamplingPercentageDecreaseTimeout` | `00:01:00` | Adaptive controller interval. |
| `EnablePerOperationBucketing` | `true` | Gives each operation its own bucket and a fair share of the budget. |
| `MaxOperationBuckets` | `100` | Maximum distinct operation buckets before overflow sharing. |
| `RespectRemoteParentSampling` | `false` | Follows the sampled flag of a remote parent; `false` applies the local budget to spans with a remote parent. |

Example:

```json
{
  "OTel": {
    "ArkAdaptiveSampler": {
      "TracesPerSecond": 1.0,
      "MovingAverageRatio": 0.5,
      "SamplingPercentageDecreaseTimeout": "00:01:00",
      "EnablePerOperationBucketing": true,
      "MaxOperationBuckets": 100,
      "RespectRemoteParentSampling": false
    }
  }
}
```

`OTel:ArkAdaptiveSampler` is the canonical section for the OpenTelemetry setup.
`AddArkAzureOpenTelemetry(configuration)` still reads the legacy
`ApplicationInsights:ArkAdaptiveSampler` section for compatibility; values in `OTel:ArkAdaptiveSampler` take
precedence. The Application Insights v3 compatibility path
(`AddArkApplicationInsightsCustomizations`) reads only
`ApplicationInsights:ArkAdaptiveSampler`.

## Source reference

| Contract | Source |
|---|---|
| Host-agnostic setup | `src/common/Ark.Tools.OTel/ArkOpenTelemetryBuilderExtensions.cs` |
| Azure SDK tracing and Azure Monitor export | `src/common/Ark.Tools.OTel.Azure/ArkAzureOpenTelemetryBuilderExtensions.cs`, `AzureSamplingFilters.cs` |
| ASP.NET Core setup | `src/aspnetcore/Ark.Tools.AspNetCore.OTel/Ex.cs` |
| SQL redaction and labels | `src/common/Ark.Tools.OTel/ArkSqlClientSpanProcessor.cs`, `ArkSqlQueryLabel.cs` |
| SQL target filtering | `src/common/Ark.Tools.OTel/ArkSqlDependencyFilterProcessor.cs` |
| Adaptive sampling | `src/common/Ark.Tools.OTel/ArkAdaptiveSampler.cs`, `ArkAdaptiveSamplerOptions.cs` |
| Failure promotion and pre-filtering | `src/common/Ark.Tools.OTel/ArkFailurePromotionProcessor.cs`, `ArkPreFilterProcessor.cs` |
| Rebus | `src/common/Ark.Tools.Rebus/OpenTelemetryStep.cs`, `OpenTelemetryProcessingMetricsStep.cs` |
| MediatorFramework messaging | `src/mediator-framework/Ark.Tools.MediatorFramework.Messaging/OpenTelemetryMessagingSteps.cs`, `OpenTelemetryProcessingMetricsStep.cs` |
| Outbox | `src/common/Ark.Tools.Outbox/OutboxProcessorBase.cs`, `src/common/Ark.Tools.Outbox.OTel/Ex.cs` |
| ResourceWatcher | `src/resourcewatcher/Ark.Tools.ResourceWatcher/ResourceWatcherDiagnosticSource.cs`, `src/resourcewatcher/Ark.Tools.ResourceWatcher.OTel/Ex.cs` |
