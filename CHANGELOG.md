# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added

- `Ark.Tools.MediatorFramework`: declarations for ordered delivery by key. Mark a property of a message or event with `[OrderingKey]`, set `OrderedDelivery = true` on the participant that needs order, and add `MessagingCapabilities.OrderedDelivery` to the network. The build checks the declarations ([`ARKMSG031`](docs/analyzer-rules/ARKMSG031.md), [`ARKMSG032`](docs/analyzer-rules/ARKMSG032.md), [`ARKMSG033`](docs/analyzer-rules/ARKMSG033.md)) and rejects them on Storage Queue triggers ([`ARKMF061`](docs/analyzer-rules/ARKMF061.md)) and Rebus hosts.
- `Ark.Tools.MediatorFramework.Messaging`, `Ark.Tools.MediatorFramework.Messaging.Azure`: ordered delivery by key with Azure Service Bus and the in-memory transport. A participant with `OrderedDelivery = true` gets the messages of one key one at a time and in order, and different keys run in parallel. On Service Bus, startup creates the queue with sessions and duplicate detection, and a message that stops its process is dead-lettered after its last attempt. An existing queue must be recreated ([move contracts of a running system](docs/mediator-framework/ordered-delivery-migration.md)). A custom transport can implement `IMessagingOrderedTransport` ([guide](docs/mediator-framework/messaging-processing.md#keep-the-messages-of-one-key-in-order)).
- `Ark.Tools.MediatorFramework.AzureFunctions`: ordered delivery by key with the Service Bus trigger. The build and startup check the host settings that would break the order, so an ordered host must list `host.json` in `AdditionalFiles` and set `functionTimeout` ([`ARKMF062`](docs/analyzer-rules/ARKMF062.md), [`ARKMF063`](docs/analyzer-rules/ARKMF063.md), [guide](docs/mediator-framework/azure-functions.md#run-an-ordered-participant-in-functions)).
- `Ark.Tools.MediatorFramework`: a build error, [`ARKMSG030`](docs/analyzer-rules/ARKMSG030.md), when `ConfigureArkMessaging` selects a transport that lacks a capability in `Requires` of the network, for example `PubSub` on Azure Storage Queues. Before, only startup reported it. Put the new `[MessagingTransportCapabilities]` attribute on your own transports to include them.
- `Ark.Tools.Outbox` and `Ark.Tools.Outbox.SqlServer`: `IOutboxExclusiveContext` lets one of several outbox processors send at a time, so the messages leave in the order of the table. `AddArkMessagingOutboxProcessor<TNetwork>` and `UseOutbox(contextFactory)` use it when the network requires `MessagingCapabilities.OrderedDelivery`.

### Fixed

- `Ark.Tools.MediatorFramework`: a gRPC document upload or download chunk that repeats the `data` field now keeps the last value, as the protobuf specification requires. Before, all the values were appended, which was slow for many repeats.

## [7.3.0] - 2026-12-22

### Changed

- **Breaking:** Ark.Tools packages now require MessagePack 4 (4.1.1 or later) and MessagePack.NodaTime 4 (4.0.1 or later). The wire format does not change. Follow the [MessagePack v3 to v4 migration guide](https://github.com/Cysharp/MessagePack-CSharp/blob/master/doc/migrating_v3-v4.md) for your own formatters and resolvers.
- **Breaking:** every Ark.Tools API that took an `IFormatterResolver` now takes a `MessagePackFormatterFactory` chain, for example `MessagePackFormatterFactory.Combine(NodatimeFormatterFactory.Instance, MessagePackFormatterFactory.Default)`. This covers the `GetMsgPackAsync`, `PostMsgPackAsync` and `PutMsgPackAsync` helpers and the media type formatters of `Ark.Tools.Http`, the MVC formatters and `AddMessagePackFormatter` of `Ark.Tools.AspNetCore.MessagePack`, `AddArkMessagePack` and `ValidateMessagePackFormatter` of `Ark.Tools.MediatorFramework.MinimalApi`, and `MessagePackMessagingCodec`. `ValidateMessagePackContracts` validators receive the factory chain. Register a `MessagePackFormatterFactory` in the service collection where you registered an `IFormatterResolver`. Build the chain once and reuse it: each options instance built from it holds its own formatter cache. A null factory now throws `ArgumentNullException` instead of falling back to the default options, except in `AddMessagePackFormatter`, where it stays optional. The public constructors of the MVC formatters that take `MessagePackSerializerOptions` are unchanged.
- **Breaking:** the parameterless formatter constructors use `MessagePackSerializerOptions.Default`, since MessagePack 4 has no global `MessagePackSerializer.DefaultOptions`, and are marked as not trim or Native AOT safe. Trimmed and Native AOT apps pass a chain built on `MessagePackFormatterFactory.DefaultAot`.
- **Breaking:** `Ark.Tools.MessagePack`: `EvolvableEnumFormatterResolver` is replaced by `EvolvableEnumFormatterFactory`, and `WithEvolvableEnumSupport()` now extends a `MessagePackFormatterFactory` (`MessagePackFormatterFactory.Default.WithEvolvableEnumSupport()`). Native AOT apps compose `EvolvableEnumFormatterFactory<TEnum>` per enum type.
- **Breaking:** `Ark.Tools.Compliance.MessagePack`: `SensitiveValueFormatterResolver` is replaced by `SensitiveValueFormatterFactory`, with the same `Register<T>()` and `RegisterBuiltIn()`. On a member, use `[MessagePackFormatter(typeof(SensitiveValueFormatterFactory<T>))]`.
- **Breaking:** `Ark.Tools.Http` and `Ark.Tools.AspNetCore.MessagePack` now depend on `MessagePack.LZ4` for their LZ4 formatters. It ships native libraries for x64 and arm64 only, not x86.
- **Breaking:** MessagePack 4 reads and writes with stricter defaults: nil in a non-nullable member or null in one throws, a missing `required` member or constructor parameter throws, the depth limit is 500, LZ4 decompression is capped at 64 MB per message, dictionaries use hash-flooding-resistant comparers, and `System.Type` and `ExpandoObject` are no longer formatted by the default chain. Peers still on MessagePack 3 that send nil for non-nullable members now fail; the Ark.Tools APIs that take a `MessagePackFormatterFactory` always apply these checks, and only the MVC formatter constructors that take `MessagePackSerializerOptions` accept options built on a relaxed `MessagePackFormatterResolver` (section 7 of the migration guide).
- **Breaking:** possible silent data loss: MessagePack 4.0 and 4.1 write a collection class marked `[DataContract]` (for example `[DataContract] class Tags : List<string>`) as an empty array and read existing data as an empty collection, without an error, unless it is the type of a `[MessagePackObject]` member. Before you upgrade, remove `[DataContract]` from such classes or name their collection formatter with `[MessagePackFormatter]` (section 7 of the migration guide).
- **Breaking:** MessagePack 4 no longer wraps every failure in `MessagePackSerializationException`. In the `Ark.Tools.Http` helpers and formatters and the `Ark.Tools.AspNetCore.MessagePack` MVC formatters, a type without a formatter now throws `InvalidOperationException`, and an exception from a custom formatter reaches you as it is. Malformed or truncated data still throws `MessagePackSerializationException`. Review your `catch` blocks.
- MVC formatters built from caller-supplied `MessagePackSerializerOptions` accept every type, because the options do not tell which types the chain serves; the formatters built from a factory chain check it per type, as before.
- Native AOT hosts that use MessagePack messaging without registering a `MessagePackFormatterFactory` now fail at startup with a message naming `MessagePackFormatterFactory.DefaultAot`.
- Vogen up to 9.0.0-beta.1 generates MessagePack 3 formatters only. Value objects that used Vogen's `[MessagePack]` conversion need a `MessagePackFormatterFactory` of your own; the MediatorFramework sample's `SampleMessagePackFormatters` shows one.
- **Breaking:** `Ark.Tools.Reqnroll` now requires AwesomeAssertions.Web 4. Its API does not change, but it no longer registers a global AwesomeAssertions formatter for HTTP responses: the `AwesomeAssertions.Web` assertions still print the full response on failure, other assertions on an `HttpResponseMessage` do not.

### Security

- `Ark.Tools.AspNetCore` now requires YamlDotNet 18.1.2 or later. Version 18.1.0, which `KubernetesClient` brings in, has a high-severity vulnerability (GHSA-r5w3-c3gf-w53h).

## [7.2.0] - 2026-12-10

### Changed

- **Breaking:** Ark.Tools packages now require Microsoft.Data.SqlClient 8. SqlClient 8 changes some defaults: `MultiSubnetFailover` defaults to `true` for eligible TCP connections, and waiting for a pooled connection now counts against the overall connect timeout (set `Switch.Microsoft.Data.SqlClient.UseOverallConnectTimeoutForPoolWait` to `false` for the old behaviour). SQL Server 2005 is no longer supported. Entra ID authentication (`Authentication=Active Directory ...` in connection strings) needs the separate `Microsoft.Data.SqlClient.Extensions.Azure` package, which Ark.Tools does not reference (separate since SqlClient 7): if your app uses it, reference that package at the same version as SqlClient (8.0.0); trimmed and Native AOT apps that use SqlClient must set `Switch.Microsoft.Data.SqlClient.EnableAppConfig` and `Switch.Microsoft.Data.SqlClient.EnableAzureExtensionDiscovery` to `false` at publish time (`<RuntimeHostConfigurationOption Include="..." Value="false" Trim="true" />`), or the publish fails with IL2026, and register any Entra ID provider themselves. If you reference `Azure.Identity`, use 1.21.0 or later. See the [SqlClient 8.0 release notes](https://github.com/dotnet/SqlClient/blob/main/release-notes/8.0/8.0.0.md).
- **Breaking:** `Ark.Tools.Auth0` now requires JWT 12.
- **Breaking:** `Ark.Tools.AspNetCore`, `Ark.Tools.AspNetCore.HealthChecks` and `Ark.Tools.MediatorFramework.AzureFunctions` now require DotNetDiag.HealthChecks 11.
- **Breaking:** `Ark.Tools.Sdk`: the `Ark.Tools.Build` reference it adds is now private. Packed libraries no longer list `Ark.Tools.Build` as a NuGet dependency, so they no longer impose the Ark build policy (warnings as errors, nullable, analyzer configuration) on their consumers. A project that does not use the SDK no longer receives the policy, including the security analyzer severities, through the projects it references, also inside the same solution: add the SDK to every project. Set `EnableArkToolsBuildTransitive` to `true` to get the previous behavior. Remove any `<PackageReference Update="Ark.Tools.Build" PrivateAssets="all" />` you added.
- **Breaking:** `Ark.Tools.AspNetCore` and `Ark.Tools.AspNetCore.Swashbuckle` move to Swashbuckle.AspNetCore 11, which uses OpenAPI.NET (`Microsoft.OpenApi`) 3. Custom Swashbuckle filters must follow the [Swashbuckle v11 migration guide](https://github.com/domaindrivendev/Swashbuckle.AspNetCore/blob/master/docs/migrating-to-v11.md), for example response content is now `IDictionary<string, IOpenApiMediaType>`. `Microsoft.AspNetCore.OpenApi` 10 only supports OpenAPI.NET 2, so one application cannot use the MVC startups and the `Ark.Tools.MediatorFramework.MinimalApi` OpenAPI documents together. If you pin `Microsoft.OpenApi` 2.x with central package management, remove the pin for projects that use `Ark.Tools.AspNetCore`.
- **Breaking:** `Ark.Tools.Compliance` (preview): `SensitiveValueSchemaDescriptor` moves from `Ark.Tools.Compliance.OpenApi` to `Ark.Tools.Compliance` (namespace `Ark.Tools.Compliance`) and no longer depends on an OpenAPI library. `CreateSchema` and `Apply` are now extension methods in `Ark.Tools.Compliance.OpenApi`, so existing calls compile once that namespace is imported. `Ark.Tools.AspNetCore` and `Ark.Tools.AspNetCore.Swashbuckle` no longer bring in `Microsoft.AspNetCore.OpenApi`.

### Security

- Ark.Tools packages that use `Microsoft.IdentityModel.Tokens` or `Microsoft.Data.SqlClient` now require `Microsoft.Bcl.Cryptography` 10.0.16 or later. Earlier 10.0.x versions, which `Microsoft.IdentityModel.Tokens` brings in, have a high-severity denial-of-service vulnerability (CVE-2026-128145).

## [7.1.2] - 2026-11-26

### Changed

- **Breaking:** `Ark.Tools.Sdk`: the Polyfill package it adds to your projects moves from 11.4.5 to 12.0.0. If your code calls the `ZipArchiveEntry.OpenAsync(FileAccess)` polyfill, it now returns `Task<Stream>`. Set `EnableArkToolsPolyfill` to `false` to stop the SDK from adding Polyfill.

### Fixed

- **Breaking:** OpenTelemetry packages are back on 1.20.x. OpenTelemetry 1.21.0 makes .NET 10 apps deploy their own copy of `System.Diagnostics.DiagnosticSource` 11.0.0, so .NET 10 runtime security updates (for example on Azure App Service) no longer patch that assembly. If your app references any OpenTelemetry package at 1.21.0 or later, it still deploys the 11.0.0 copy; move those references back to 1.20.x to avoid it. Code that uses APIs added in OpenTelemetry 1.21 must reference 1.21 itself, because Ark.Tools now requires only 1.20.1.

## [7.1.1] - 2026-11-13

### Changed

- Version 7.1.0 was not published to nuget.org: its release failed. Version 7.1.1 contains the changes listed under 7.1.0, plus patch updates of dependencies. The packages are now published with NuGet trusted publishing.

## [7.1.0] - 2026-11-12

### Added

- `Ark.Tools.MediatorFramework.Mcp`: `[McpTool(Confirm = true)]` asks the user to confirm a tool call before it runs, with the tool name, its description and the call arguments. `ConfirmMessage` replaces the default English question with your own text. It is on by default for contracts with an HTTP `DELETE` endpoint. It uses MCP multi round-trip requests, so it works in stateless mode; a client that cannot be asked runs the tool without confirmation. It is not a security control.

### Changed

- **Breaking:** `Ark.Tools.AspNetCore.ProblemDetails` (only hosts that use `AddArkProblemDetailsExceptionHandler`, the handler of the preview Mediator Framework; the MVC startups are not affected): in an HTTP ProblemDetails response, the names of the business-rule details and of the extensions now follow your property naming policy. With the default camel-case policy, a `Limit` property of a violation is now `limit` under `businessRuleViolation`, and the extension names do not change. With another policy, the extension names change too: snake case gives `trace_id`, `stack_trace` and `business_rule_violation`. The keys of `errors` and the standard members (`type`, `title`, `status`, `detail`) do not change.
- **Breaking:** `Ark.Tools.MediatorFramework.AzureFunctions`: the response for an exception is now written by the same handler as in Minimal API, with the same JSON options and naming rules. Before, a dictionary key policy changed the keys of `errors`. The response always has `traceId`. `title` is no longer filled from the status code when the error has none (403, 404, 409, 412 and 5xx responses), and `CustomizeProblemDetails` does not apply. The exception message and stack trace are now included in the `Development` environment or with `ArkProblemDetailsOptions.IncludeExceptionDetails`; before, they were never included. Unhandled errors are logged by `ArkProblemDetailsExceptionHandler`, and `ArkAzureFunctionsResults.FromException` no longer returns a `ProblemHttpResult`.
- `Ark.Tools.MediatorFramework.Mcp`: MCP tools for contracts with an HTTP `DELETE` or `PUT` endpoint are now marked idempotent by default. Set `Idempotent = false` on `[McpTool]` to keep the earlier hint.
- `Ark.Tools.MediatorFramework.Mcp`: existing MCP tools for contracts with an HTTP `DELETE` endpoint now ask the user for confirmation on clients that support it. Set `Confirm = false` on `[McpTool]` to keep the earlier behaviour.
- `Ark.Tools.MediatorFramework.Mcp`: MCP error text now includes the validation errors and the business-rule details as one JSON object on the last line, so agents that read only the text can correct the call. The details are serialized with your Minimal API JSON options, as in the HTTP ProblemDetails response: your converters and source-generated contexts apply, the names of the details follow your property naming policy, and dictionary keys such as those of `errors` are written as they are. Business-rule details that cannot be serialized no longer fail the tool call; the error is returned without the details and a warning is logged.

### Fixed

- `Ark.Tools.AspNetCore.ProblemDetails`: the HTTP ProblemDetails response is now written with your Minimal API JSON options (`ConfigureHttpJsonOptions`). A business-rule detail of a type that needs your converters or source-generated contexts no longer fails the response with `NotSupportedException`. If the details cannot be serialized, the response has the error without them and a warning is logged. Every public property of a violation is now sent to the client with the whole object that it holds, so a violation must hold only values that are safe for the client. `ArkProblemDetailsJson.GetOptions(services)` returns the options.

### Security

- `Ark.Tools.Reqnroll` now depends on `Microsoft.AspNetCore.WebUtilities` 10.0.15, which fixes GHSA-6527-9fp8-r4x6; the vulnerable 2.3.0 came in transitively through `AwesomeAssertions.Web`.

## [7.0.1] - 2026-10-26

### Changed

- Dependency updates: the published packages now depend on Microsoft.Extensions.* and ASP.NET Core 10.0.14 and MailKit 4.18.2.

## [7.0.0] - 2026-10-23

First stable release of Ark.Tools v7. See the [v7 release notes](docs/release-notes-v7.md) and the [migration guide](docs/migration-v7.md).

### Fixed

- `Ark.Tools.RavenDb.Auditing`: the auditing session decorator now forwards `RegisterForConcurrencyCheck`, which RavenDB.Client 7.2.7 added to the advanced session operations.
- `ARKMF057` messages no longer contain a double period between the reason and the fix.

## [7.0.0-beta20] - 2026-10-19

### Added

- `Ark.Tools.OTel`: the OpenTelemetry resource now sets `service.version` to the entry assembly informational version, commit included (for example `1.2.3+abc123`), so Application Insights shows the application version again in `application_Version`.
- `Ark.Tools.MediatorFramework.Messaging`: `IMessagingBatchTransport`, for transports that can send several outbox messages to one destination in a single broker call. The native outbox processor uses it when the transport implements it and sends one message at a time otherwise.

### Changed

- `Ark.Tools.OTel`: the Ark setups no longer collect `http.client.open_connections`, `http.client.active_requests`, `dotnet.gc.last_collection.heap.fragmentation.size`, `dotnet.process.cpu.count`, `dotnet.assembly.count`, `dotnet.thread_pool.work_item.count` and `dotnet.jit.*`, which used much storage for little diagnostic value. Remove a name from the new `ArkOtelConfig.DroppedMetrics` to collect it again.
- `Ark.Tools.MediatorFramework.Messaging.Azure`: the Service Bus transport now sends each destination's outbox messages of a poll in batches, so a service that raises the outbox `batchSize` makes fewer broker calls. Defaults, delivery guarantees and the one-metric-per-message telemetry are unchanged.
- **Breaking:** `Ark.Tools.MediatorFramework.Mcp`: like Minimal API and Azure Functions, MCP tools now set only properties with a public setter and call only public constructors whose parameters match the contract properties by name and type. A property the tool can neither set nor pass to such a constructor, including a public property hidden by a non-public `new` member of the contract, reports `ARKMF053`. Before, a non-public setter or a constructor parameter of another type produced code that failed to compile (CS0272, CS1503, CS0122), except for an MCP context nested in the contract, where a private setter compiled: that layout now needs a public setter or a matching public constructor.

### Fixed

- `Ark.Tools.OTel.Azure`: on Azure Container Apps, `service.version` is now the entry assembly version instead of the Container Apps revision name, so Application Insights shows the application version there too.
- `Ark.Tools.OTel`, `Ark.Tools.OTel.Azure`: `OTEL_SERVICE_NAME` and `OTEL_RESOURCE_ATTRIBUTES` now override the service name and version that Ark sets. Before, Ark's entry assembly name replaced them.
- `Ark.Tools.MediatorFramework.Mcp`: MCP tools now include the properties a contract inherits from its base types and use the same versioning defaults as the other transports, so a contract with `[Versioning]` but no `Introduced` is available from version 1.
- `Ark.Tools.MediatorFramework`: contracts that override a base property or hide it with `new` now get one binding for it, from the most-derived public declaration; a non-public `new` property does not hide the public one it shadows. Before, the Minimal API and Azure Functions endpoints failed to compile and gRPC mapped the property twice.
- `Ark.Tools.MediatorFramework.Mcp`: MCP tools now compile for contracts with properties named `Services`, `CancellationToken`, `Request` or `Result`, or named after a C# keyword such as `Event`, and for contracts with `required` members whose constructor lacks `[SetsRequiredMembers]`. Before, the generated tool failed with CS0100, CS0136, CS1001 or CS9035.
- `Ark.Tools.MediatorFramework.MinimalApi`: the generated endpoints compile without the Web SDK's implicit usings, for example in a `Microsoft.NET.Sdk` class library with `ImplicitUsings` off. Before, they failed with CS1061 on `MapGroup`, `Produces` and the other endpoint conventions.
- `Ark.Tools.MediatorFramework.Mcp`: MCP tool and parameter descriptions are read from XML documentation and `[Description]` the same way as for Minimal API and gRPC. `<see cref>`, `<see langword>` and `<paramref>` become their names, entities such as `&gt;` are decoded, and an empty or whitespace-only `[Description]` falls back to the XML documentation. Before, the raw XML markup and the empty description reached the MCP client.

## [7.0.0-beta19] - 2026-10-16

### Added

- `Ark.Tools.MediatorFramework.MinimalApi`: `services.AddArkMessagePack(resolver)` registers the MessagePack resolver for generated Minimal API endpoints and builds their serializer options once.

### Changed

- `ARKCORE002`, `ARKCORE003` and `ARKCORE004` are now reported on each `EvolvableEnum<T>` usage instead of the enum declaration, so an invalid enum used N times no longer shows N identical errors at its declaration and IDE analysis shows the error in the file that uses the enum. The enum declaration (or the clashing members for `ARKCORE003`) is attached as an additional location. A `#pragma` or `[SuppressMessage]` that targets these rules must now be placed at the usage.
- `ComplianceLayout` no longer builds an extra copy of each log line when PII scanning is off (the default), so the layouts set by `NLogConfigurer` allocate less per event.
- `Ark.Tools.NLog`: with PII scanning on, console, file, debugger and mail text lines scan only the message and exception text, not the timestamp, level and logger prefix, so log events without PII-like content no longer pay for the regex.
- Generated sensitive value objects (`EmailAddress`, `PersonName`, ...) format into a span (`TryFormat`, used by NLog, string interpolation and `StringBuilder`) without allocating, and `ToString()` and `ComplianceRedactor.Redact` allocate at most one string; the output is unchanged.
- `Ark.Tools.FtpClient.SftpClient`: `DownloadFileAsync` sizes its buffer from the remote file and returns it without a final copy, so a download allocates about the file size instead of about 3x.
- `Ark.Tools.MediatorFramework.Mcp`: MCP attachment uploads larger than the size limit are rejected before the base64 is decoded, and attachment downloads read seekable streams into an exact-size buffer, so large attachments use about half the memory.
- `Ark.Tools.Http`: `BufferedJsonMediaTypeFormatter` no longer copies an already-buffered response body into a second buffer, halving memory for large JSON responses, and the MessagePack Flurl helpers reuse one serializer options and formatter per resolver instead of creating them on each call.
- `Ark.Tools.MediatorFramework.Messaging.Azure`: the Azure Blob DataBus reads a payload attachment with a single request instead of two, so large messages start processing sooner.
- **Breaking:** `Ark.Tools.MediatorFramework.Mcp`: the MCP generator no longer reads the XML documentation of referenced assemblies from disk. Tool descriptions still come from `[Description]` attributes, from the contract's own XML documentation and from XML documentation files passed as `AdditionalFiles`. The MCP package passes referenced projects' XML documentation to the generator automatically, as `<AssemblyName>.arkmcpdoc` copies in the intermediate output so other generators (such as the ASP.NET Core OpenAPI one) do not read them; opt out with `ArkMcpIncludeReferencedXmlDocs=false`. Contracts from referenced NuGet packages that are described only by XML documentation need `ArkMcpIncludePackageXmlDocs=true`, or their XML file added as `AdditionalFiles`, to keep their descriptions.
- **Breaking:** `Ark.Tools.MediatorFramework.MinimalApi` hosts with MessagePack endpoints must call `services.AddArkMessagePack(resolver)` instead of registering `IFormatterResolver` directly; without it they fail with an `InvalidOperationException` at startup, or on the first MessagePack response for hosts whose MessagePack endpoints only return data.
- `Ark.Tools.MediatorFramework.MinimalApi`: MessagePack responses of generated Minimal API endpoints are written straight to the response pipe, and the serializer options and `Accept` parsing no longer allocate per request; the bytes on the wire are unchanged.
- **Breaking:** `Ark.Tools.MediatorFramework`: `[McpTool]` contracts are now part of `ArkApiSurface.txt`, with an `[mcp=<tool name>]` tag on their `CONTRACT` line, and MCP-only contracts now list their fields and result type. Each `CONTRACT` line with an HTTP, gRPC or MCP transport now has a single `[version=<range>]` tag after the transport tags, and `[grpc-version=<range>]` is gone. Projects with gRPC or MCP contracts get `ARKAPI002` on upgrade; regenerate and commit `ArkApiSurface.txt` to accept it.
- `Ark.Tools.Compliance.Sql`: the task that writes the compliance SQL scripts now ships precompiled in the package (`tasks/netstandard2.0`) instead of being compiled on every MSBuild node, so clean builds of compliance-enabled projects are a few seconds faster.
- **Breaking:** `Ark.Tools.FtpClient.Core`: `FtpClientBase.MaxListingRecursiveParallelism` and the `FtpClient` and `FtpClientBase` constructor overloads taking a listing parallelism are removed, as they had no effect; drop the `int` argument. `FtpClient` still lists recursively on one connection, one folder at a time.
- `FtpClientPool.ListFilesRecursiveAsync` now lists folders in parallel on up to `PoolMaxSize` pooled connections, and the FTP ResourceWatcher lists its `FoldersToWatch` at the same time, so listing large trees is faster. The order of the listed files is no longer the folder walk order.
- `Ark.Tools.OTel.Azure`: Application Insights shows server 4xx requests as successful again when the application uses `AddArkAzureOpenTelemetry`, as with Ark v6: the setup sets `ActivityStatusCode.Ok` on server 4xx spans left `Unset`. A 4xx request marked `Error` by the application or by an unhandled exception stays failed. To keep showing `Unset` 4xx requests as failed, pass `clientErrorsAsSuccess: false`, see [HTTP 4xx status](docs/otel/sampling.md#http-4xx-status).

### Fixed

- `Ark.Tools.MediatorFramework.AzureFunctions`: HTTP endpoints returning `IAsyncEnumerable<T>` now stream items as they are produced, as on the Minimal API host. Before, the generator never detected the streaming response and buffered the whole result.
- `AuthenticationApiClientCachingDecorator` stops serving a cached token 60 seconds before it expires, so callers (including `BasicAuthAuth0ProxyMiddleware`) no longer get a token that expires in flight and fails with 401. A token valid for 60 seconds or less is not cached.
- `Ark.Tools.MediatorFramework.MinimalApi`: an `Accept` header with a fractional MessagePack quality such as `application/x-msgpack;q=0.5` now gets a MessagePack response. Before, any `q` value starting with `0` was treated as a refusal and the response was JSON; now only `q=0` refuses MessagePack.
- `Ark.Tools.AspNetCore.BasicAuthAuth0Proxy` and `Ark.Tools.AspNetCore.BasicAuthAzureActiveDirectoryProxy` no longer retry a login rejected by the identity provider, such as a wrong password. One bad Basic-auth request now counts as one failed login instead of three or four, so users are not locked out sooner, and on Auth0 it fails at once instead of after up to 6 seconds. Network errors, timeouts, 408, 429 and 5xx responses are still retried, and an aborted request stops the retries.
- `Ark.Tools.MediatorFramework`: the Minimal API generator now collapses line breaks and repeated whitespace in `[Description]` text, as the gRPC generator already did, so a contract gets the same OpenAPI summary and gRPC comment on both transports.
- `Ark.Tools.MediatorFramework`: the Minimal API and gRPC generators now keep a space at `<br/>` and between `<para>` blocks in XML documentation, so `First line.<br/>Second line.` becomes `First line. Second line.` in OpenAPI summaries and gRPC comments instead of `First line.Second line.`.
- `Ark.Tools.MediatorFramework`: an empty or whitespace-only `[Description]` (including `[Description]` with no argument) no longer hides a contract's or property's XML documentation from the Minimal API OpenAPI metadata and gRPC comments; the XML `<summary>` and `<remarks>` are used instead. A `[Description]` with text still takes precedence. The MCP generator is unchanged.
- `Ark.Tools.MediatorFramework`: the Minimal API and gRPC generators no longer drop words from XML documentation. `<see langword="null"/>` becomes `null`, `<paramref name="id"/>` and `<typeparamref name="T"/>` become the parameter name, and `<see href="url">text</see>` becomes its text, or the URL when it has none, in OpenAPI summaries and gRPC comments. Before, `Returns <see langword="null"/> when missing.` became `Returns when missing.`.
- `Ark.Tools.MediatorFramework.MinimalApi`: Minimal API endpoints with `AcceptsMessagePack` now read and write JSON with the `JsonTypeInfo` from the host's HTTP JSON options, so Native AOT publishes no longer report IL2026/IL3050 from Ark.Tools for them. If those options have no metadata for a request or response type, the JSON call now throws `NotSupportedException` instead of falling back to reflection.
- `Ark.Tools.AspNetCore.BasicAuthAzureActiveDirectoryProxy` now forwards the access token returned by Azure AD. Before, it never read `access_token` from the token response and sent an empty `Authorization: Bearer` header, so every basic-auth request failed authentication.

## [7.0.0-beta18] - 2026-10-15

### Changed

- **Breaking:** Rebus consumers using `OpenTelemetryStep` now treat the sender of a message as a remote parent, as incoming HTTP requests and MediatorFramework messages already did. With the default `RespectRemoteParentSampling = false`, a Rebus worker samples its messages with its own `TracesPerSecond` budget instead of following the sender's sampled flag, so you will see more worker spans and some traces that start in the middle of a chain. To keep the previous behaviour, set `OTel:ArkAdaptiveSampler:RespectRemoteParentSampling` to `true`; it then applies to every remote parent of the host, incoming HTTP requests included.
- **Breaking:** the Ark OpenTelemetry setups (`AddArkOpenTelemetry`, `AddArkAspNetCoreOpenTelemetry`, `AddArkOpenTelemetryForWorkerHost`) no longer register `WebApi4xxAsSuccessProcessor`, so a server 4xx span keeps the status its producer set. The ASP.NET Core instrumentation leaves 4xx requests `Unset`, so nothing changes for them; a 4xx request that the application or an unhandled exception marked as `Error` now stays failed and is promoted by failure promotion. Application Insights shows `Unset` 4xx requests as failed whether or not the processor runs: to show them as successes, set `ActivityStatusCode.Ok` in your own processor, see [HTTP 4xx status](docs/otel/sampling.md#http-4xx-status). To keep the previous behaviour, register `WebApi4xxAsSuccessProcessor` yourself before the Ark setup.
- **Breaking:** `ArkFailurePromotionProcessor` promotes a span only when its status is `Error`. An `Unset` or `Ok` span with an `exception` event, an HTTP 5xx code or a gRPC error code is no longer promoted, because the code that produces a span decides whether it failed. The instrumentations Ark wires set `Error` on failures, so their failures are still kept. If your own code records an exception on a span (`AddException`) without setting the status, also call `SetStatus(ActivityStatusCode.Error)` to keep promoting it.
- `Ark.Tools.MediatorFramework`: with `ArkApiSurfaceEnabled=false` the API surface generator no longer reads your contracts or emits `ArkApiSurface.g.cs`, so opted-out projects no longer pay for the surface on each edit and build.

### Deprecated

- `WebApi4xxAsSuccessProcessor` (in `Ark.Tools.OTel` and `Ark.Tools.AspNetCore.ApplicationInsights`) is obsolete: it erases an `Error` set on purpose and does not make Application Insights count 4xx requests as successful. Set `ActivityStatusCode.Ok` in your own processor instead.

### Fixed

- `OpenTelemetryStep` now sends the W3C trace state of the current span in the `TraceStateString` header. The receiving step already read that header, but no sender wrote it, so trace state was lost across Rebus messages.
- `ArkGrpcErrorInterceptor` marks the request span as `Error`, with `error.type`, when it maps an unexpected exception to the gRPC `Internal` status. Before, the span stayed `Unset` because the call ends with HTTP 200, so failed gRPC calls were not kept by failure promotion.

## [7.0.0-beta17] - 2026-10-14

### Added

- `Ark.Tools.MediatorFramework.Mcp`: `McpToolSerializerOptions.Get(services)` returns the JSON options used by generated MCP tools. Attachment tools now also work under Native AOT (or with reflection-based JSON disabled), because the MCP protocol and attachment contracts are appended after your own resolvers.
- `Ark.Tools.FtpClient.FtpProxy`: `IFtpClientProxyConfig.AcceptAnyServerCertificate` (default `false`) accepts any TLS certificate from the FtpProxy service. It disables certificate validation, so use it only with a development proxy that has a self-signed certificate.

### Changed

- `Ark.Tools.MediatorFramework.Mcp`: generated MCP tools serialize arguments and structured results with the Minimal API JSON options (`ConfigureHttpJsonOptions`) instead of the MCP SDK defaults, so MCP returns the same shape as the HTTP endpoints (for example `EvolvableEnum` values as names).
- `DataKeyComparer` and `DataKeyHashSet` compare and hash key properties without boxing or reflection on each call, about 3x faster on large row sets (Native AOT keeps the reflection path).
- `StorageQueueMessagingTransport`: when the transport creates its own client from a connection string or a service URI, lock renewal and abandon update only the message visibility instead of uploading the message body again, so each renewal sends no payload. A transport over an application-supplied `QueueServiceClient` still sends the body, because that client may use client-side encryption.
- Compliance surface (`ArkComplianceSurfaceEnabled`): editing a method with many `Register` calls, such as a SimpleInjector composition root, no longer slows down the IDE, because DI container registrations are no longer analysed as serializer registrations and the remaining calls share one binding per file.
- **Breaking:** `Ark.Tools.FtpClient.FtpProxy` now validates the TLS certificate of the FtpProxy service, which receives the bearer token and the FTP credentials; before, any certificate was accepted. A proxy with a self-signed or otherwise untrusted certificate now fails with a `FlurlHttpException` caused by an `AuthenticationException`: trust its certificate, or return `true` from `AcceptAnyServerCertificate` in your `IFtpClientProxyConfig` for development only.
- The MediatorFramework Minimal API, gRPC, Rebus, MCP and Azure Functions source generators no longer keep an earlier copy of the project's compilation alive in the IDE between edits, which lowers IDE memory use.
- `MessagingOutboxProcessor` sends each batch of outbox messages to its different queues and topics concurrently, so the outbox drains faster when it targets several destinations. Messages to the same queue or topic are still sent one at a time in outbox order; there is no ordering between different destinations.
- `Ark.Tools.MediatorFramework.Grpc`: a build that leaves the gRPC host assembly unchanged no longer starts the `.proto` exporter. It runs again when the assembly, an `ArkAdditionalProto` file or the package changes, when any exported file is missing, or when `ArkExportProtoDir` points to a directory not exported since the last change.
- `Ark.Tools.MediatorFramework`: `ArkApiSurface.current.txt` in `obj/` is copied only when the generated API surface changes, and `dotnet clean` now removes it.
- `Ark.Tools.Outbox.SqlServer`: `SendAsync` writes up to 1,000 messages in one `INSERT` statement instead of one statement per message, so sending many messages takes far fewer round trips inside the business transaction. Messages keep their order.
- `Ark.Tools.MediatorFramework`: with `EmitCompilerGeneratedFiles=true`, generated files now go to `obj/<Configuration>/<TargetFramework>/generated` instead of `obj/generated`, so Debug and Release builds no longer overwrite each other's files. A `CompilerGeneratedFilesOutputPath` you set yourself is still used.
- The ARKPII001 code fix no longer offers *Use sensitive value object*, so its light bulb appears without first searching the whole solution for references. Use the *Use sensitive value object* refactoring on the classified property instead.

### Fixed

- `Ark.Tools.MediatorFramework.Mcp`: attachment downloads now return the MCP `blob` as base64, as the protocol requires. Before, the raw bytes were sent, so MCP clients that decode the blob (for example `BlobResourceContents.DecodedData`) failed or got corrupted data.
- `Ark.Tools.Sdk`: Reqnroll code-behind (`*.feature.cs`) is now generated in `obj/` as documented when `Directory.Build.props` imports the SDK props, so the build after a clean no longer recompiles every Reqnroll test project; run `dotnet clean` once to delete the old code-behind files from the project folders.
- `DataKeyComparer` and `DataKeyHashSet`: a null key property no longer resets the hash code, so rows that differ only in the keys before a null key no longer collide and slow the set down.
- `Ark.Tools.Outbox.SqlServer`: the outbox now dispatches the oldest messages first, in the order they were written. Before, it sent the newest first, so under load old messages could wait indefinitely and the messages of one transaction went out in reverse order.
- ARKPII005 is reported once per string concatenation, on the whole expression, instead of once per `+`; long concatenations are now analysed as a whole.
- `Ark.Tools.MediatorFramework.Messaging`: receiving a Protobuf message no longer blocks a thread-pool thread while a claim-checked (DataBus) payload downloads, and cancellation now stops that download.
- `SqlStateProvider`: `LoadStateAsync` and `SaveStateAsync` now pass their cancellation token to SQL Server, so stopping a ResourceWatcher no longer waits for a slow or blocked state query to time out.
- `Ark.Tools.FtpClient.SftpClient`: SFTP downloads and uploads now stop when their cancellation token is cancelled, so `DownloadTimeout` and host shutdown no longer wait for a stalled transfer. A cancelled or failed transfer now closes its connection, so a pool no longer reuses a connection left with a transfer half done.

### Security

- Ark.Tools packages now depend on `System.Security.Cryptography.Pkcs` and `System.Security.Cryptography.Xml` 10.0.13, which fix GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7, GHSA-r955-8q5j-3h83, GHSA-7hqp-7c5m-4vq6 and GHSA-c399-9853-6jmj; earlier 10.0.x versions came in transitively.

## [7.0.0-beta16] - 2026-10-13

### Added

- `ArkAdaptiveSamplerOptions.RespectRemoteParentSampling`: set it to `true` to have the W3C sampled flag of a remote parent decide which spans the service exports, as before this release.
- `Ark.Tools.OTel`: `AddArkOpenTelemetry()` registers the Ark OpenTelemetry pipeline (adaptive sampler, failure promotion, redaction, `HttpClient` and SQL Client instrumentation, the Outbox source and meter, and HTTP client and .NET runtime metrics) on any host, without referencing ASP.NET Core. Pass an `IConfiguration` to bind the sampler from `OTel:ArkAdaptiveSampler`. `AddArkAspNetCoreOpenTelemetry` builds on it.
- `Ark.Tools.OTel.Azure`: a new package with the Azure wiring for any host, such as a WorkerHost. `AddArkAzureSdkInstrumentation()` collects Azure SDK spans (Service Bus included), drops the `HttpClient` span nested under an Azure SDK span and keeps Service Bus receives out of the sampler budget; `AddArkAzureOpenTelemetry(configuration)` also adds the Azure App Service, Virtual Machine and Container Apps resource detectors (cloud role instance, region and resource ID; `service.name` stays the entry assembly name, so a web app and its WebJobs stay apart) and exports traces, metrics and error logs to Azure Monitor when a connection string is configured.
- `ArkAdaptiveSamplerOptions.Filter`: a callback applied before sampling, from the span name, kind, parent and creation tags; return `false` to drop the span, so it does not use the budget. The Ark setups compose their own rules onto it, so an application filter is kept.

### Changed

- **Breaking:** `ArkAdaptiveSampler` no longer follows the sampling decision of a remote parent by default: spans with a remote parent use the local budget and carry this service's sample rate, so callers using a different sampler, such as the classic Application Insights SDK, no longer decide which spans the service exports. Set `RespectRemoteParentSampling` to `true` to restore the previous behaviour.

- `ArkAdaptiveSampler`: `TracesPerSecond` is now the total budget of root traces shared by all operation buckets, instead of a budget for each bucket, so a service with many operations no longer exports up to `TracesPerSecond` traces per operation. Rare operations get a share that covers their average traffic; raise `TracesPerSecond` if you relied on the per-operation budget. `MovingAverageRatio` now smooths only rate increases: rates drop to their new share at once.
- `Ark.Tools.ResourceWatcher.OTel`: `AddArkOpenTelemetryForWorkerHost` now adds the full Ark pipeline, so worker hosts get adaptive sampling, failure promotion, and `HttpClient` and SQL Client spans, in addition to the ResourceWatcher source and meter. The sampler reads `OTel:ArkAdaptiveSampler` from the host configuration.
- **Breaking:** `Ark.Tools.AspNetCore.OTel` adds only the ASP.NET Core setup: `AddArkAzureMonitorOpenTelemetry` is removed and the package no longer references the Azure Monitor Distro (`Azure.Monitor.OpenTelemetry.AspNetCore`) or `Ark.Tools.OTel.Azure`. A web host on Azure calls both helpers, as a worker host does: reference `Ark.Tools.OTel.Azure` and replace `services.AddArkAzureMonitorOpenTelemetry(configuration)` with `services.AddOpenTelemetry().AddArkAspNetCoreOpenTelemetry(configuration: configuration).AddArkAzureOpenTelemetry(configuration)`. Azure Monitor export now uses `Azure.Monitor.OpenTelemetry.Exporter`: URL query strings stay redacted, which the Distro turned off, and the Application Insights profiler tagging and the Azure SDK log forwarder are no longer added; reference the Distro yourself if you need them. `AddArkAspNetCoreOpenTelemetry` takes an optional `configuration`, and `AddArkAzureOpenTelemetry(configuration)` now reads the legacy `ApplicationInsights:ArkAdaptiveSampler` section.
- **Breaking:** `WebApi4xxAsSuccessProcessor` moved from `Ark.Tools.AspNetCore.OTel` to `Ark.Tools.OTel` (namespace `Ark.Tools.OTel`). Update the `using` if you register it yourself.
- **Breaking:** `ArkPreFilterProcessor` no longer drops Azure Service Bus receive spans. The Azure setups drop them before sampling, through `ArkAdaptiveSamplerOptions.Filter` and `AzureSamplingFilters.IsServiceBusReceive` from `Ark.Tools.OTel.Azure`; the Application Insights setup applies the same rule without referencing that package. Only `ServiceBusReceiver.Receive` is dropped: settlement and lock renewal spans (`ServiceBusReceiver.Complete`, `DeadLetter`, `RenewMessageLock`, …) are no longer hidden and follow the sampling decision of the message processing span.
- `Ark.Tools.AspNetCore.OTel`: `AddArkAspNetCoreOpenTelemetry` now collects ASP.NET Core server spans and request metrics with any exporter, not only through the Azure Monitor Distro. Azure Functions workers, whose host already reports each request, should call `AddArkOpenTelemetry` instead. On .NET 10 it also sets the `Microsoft.AspNetCore.Hosting.SuppressActivityOpenTelemetryData` switch to `false`, as ASP.NET Core 11 does by default, so request tags are known when the span is created and `OPTIONS` requests are dropped before sampling.
- Azure SDK spans, Azure Service Bus included, are collected only by the `Ark.Tools.OTel.Azure` setups (`AddArkAzureSdkInstrumentation` and `AddArkAzureOpenTelemetry`), with or without an Azure Monitor connection string. They turn the `Azure.Experimental.EnableActivitySource` switch on unless the application or the `AZURE_EXPERIMENTAL_ENABLE_ACTIVITY_SOURCE` environment variable already set it, and drop the `HttpClient` span nested under an Azure SDK span, as the Azure Monitor Distro does. `AddArkAspNetCoreOpenTelemetry` no longer registers the `Azure.Messaging.ServiceBus` source.

- The adaptive sampler is now configured from the `OTel:ArkAdaptiveSampler` section. `AddArkAzureOpenTelemetry(configuration)` still reads `ApplicationInsights:ArkAdaptiveSampler` for compatibility, but `OTel:ArkAdaptiveSampler` values take precedence. The Azure Monitor connection string is still read from `ApplicationInsights:ConnectionString`.

### Fixed

- `ArkAdaptiveSampler` marks the spans it samples with their Azure Monitor sample rate (`microsoft.sample_rate`), so item counts can add up to the real request and dependency volumes; spans kept because of a failure count once. `Azure.Monitor.OpenTelemetry.Exporter` 1.10.0 does not read the attribute yet, see [Sample rate and item counts](docs/otel/sampling.md#sample-rate-and-item-counts).
- The Azure setup keeps an application `HttpClient` filter (`FilterHttpRequestMessage`) registered before it; the Azure Monitor Distro used to replace it with its own filter.
- `ArkAdaptiveSampler`: only the roots its bucket logic decides count in the `TracesPerSecond` budget. SQL commits, HTTP `OPTIONS` requests whose method is known at creation, writes to the NLog database and Service Bus receives are dropped before sampling. SQL commands skipped by query label (such as the outbox polling query) or by an application SqlClient filter, and spans the Ark pre-filter or NLog database processors drop after they start, give their token back.
- `Ark.Tools.OTel.Azure` sets `Azure.Experimental.EnableActivitySource` in the application's runtime configuration, because Azure.Core reads it only when the first Azure SDK client starts: Service Bus and Event Hubs spans are now collected even when Key Vault or App Configuration clients start before the Azure setup. Set the MSBuild property `ArkEnableAzureSdkActivitySource` to `false` to opt out; the `AZURE_EXPERIMENTAL_ENABLE_ACTIVITY_SOURCE` environment variable has no effect while the runtime configuration sets the switch.
- `ArkSqlDependencyFilterProcessor` matches the NLog database server by host name or its short name, instead of any server name containing it: `notlogs.example.com` no longer matches `logs.example.com`.
- `ArkAdaptiveSampler`: an application `Filter` that throws keeps the span instead of failing the code that starts it.
- `ArkAdaptiveSampler`: operations with less than one root every two seconds, such as a periodic job or a health check, keep being sampled at low traffic and next to busy operations. Before, their buckets could never hold a whole token after the first rate adjustment, so they were no longer sampled until the process restarted.
- OpenTelemetry setups given configuration now drop the SQL spans of NLog's own database writes (`ConnectionStrings:NLog.Database`), as the Application Insights setup does. `ArkSqlDependencyFilterProcessor` now also matches a `tcp:` server prefix and a named SQL Server instance.

## [7.0.0-beta15] - 2026-10-13

### Added

- Mediator Framework: a [contract design checklist](docs/mediator-framework/contract-design-checklist.md) covering fields and updatability, validation, business rules, failures, API design, authorization, versioning, privacy and more. The `ark-mediator-framework` agent skill now drafts a contract brief from it and asks for confirmation before writing code.
- `Ark.Tools.Outbox`: `OutboxScope`, an ambient outbox transaction like Rebus's `RebusTransactionScope`. Messages sent through a bus while it is open are staged and written to the application outbox on `CompleteAsync`. It works with the Mediator Framework native bus and with Rebus configured with `Outbox(...)`; Rebus code that calls `bus.Enlist(context)` works as before, and that enlistment takes precedence over an enclosing scope.

### Changed

- **Breaking:** public classes and records that nothing in Ark.Tools derives from and that declare no `virtual` members are now `sealed`, so the JIT can devirtualize calls to them. Types such as the Rebus steps and decorators, the Solid decorators, the JSON converters, the MessagePack formatters, the authorization handlers, the Swashbuckle filters and the exceptions in `Ark.Tools.Core` can no longer be subclassed; wrap or decorate them instead.
- `EvolvableEnumTypeConverter` throws the parser's own exception for an invalid value instead of wrapping it in a `TargetInvocationException`.
- Lower per-call overhead on hot paths: messaging send, receive and metrics, Rebus steps, outbox polling, authorization handlers, Minimal API forwarded-prefix and ETag handling, comma-separated value providers, ResourceWatcher runs, OTel redaction and file export, RavenDB auditing, `ServiceProvider*Processor` untyped dispatch and the Newtonsoft `ValueCollectionConverter`. ResourceWatcher and `WorkerHost` now enumerate a provider's resource sequence once per run.
- **Breaking:** Mediator Framework handlers open an `OutboxScope` instead of casting `IBus` to `IBusOutboxEnlistment`: replace `((IBusOutboxEnlistment)bus).Enlist(context)` with the new `bus.Enlist(context)` extension, which opens an `OutboxScope` like the Rebus helper of the same name. Every native bus stages the sends made in an open scope, so `UseOutbox()` is optional again; `UseOutbox(outbox => outbox.UseDevelopmentPassthrough())` still sends directly during development without changing the handlers. `RebusMessagingBus` with `outboxEnabled: false` throws when a message is sent in an open scope.
- Mediator Framework, Compliance and `Ark.Tools.Core` source generators do less work on each edit, which keeps the IDE more responsive in large solutions; generated code is unchanged.
- The MCP tool generator keeps only the XML documentation entries its tools use and no longer reparses documentation files when an unrelated XML file changes, which uses less memory and keeps the IDE more responsive.
- The Azure Functions messaging generator no longer scans every type of the participant assembly on each edit to find its messaging network, keeping the IDE responsive in large projects.
- The Mediator Framework API surface generator no longer regenerates `ArkApiSurface.g.cs` or re-compares the `ArkApiSurface.txt` baseline when an edit only moves contracts to other lines, keeping the IDE more responsive.
- The Mediator Framework messaging network and gRPC generators do less work while you type: moving code around no longer rebuilds messaging files, and after an edit the generated files it does not affect are reused instead of rebuilt.
- Mediator Framework: in a host project that declares no `[GrpcMethod]` contracts itself, the gRPC generator reads `[ProtoContract]` types only from the assemblies its mapping calls select and the assemblies they reference, so the IDE rescans less after you edit a referenced project, and reordering mapping calls no longer triggers a rescan.
- The Minimal API, Rebus and MCP source generators of `Ark.Tools.MediatorFramework` and the `Ark.Tools.Compliance` surface generator no longer regenerate code when an edit only moves declarations to other lines, which keeps the IDE responsive while editing.
- `Ark.Tools.Compliance`: when the surface gate (`ArkComplianceSurfaceEnabled`) is off, which is the default, the compliance surface generator skips the semantic analysis of every type and SimpleInjector registration on each build and edit, and does not generate `ArkComplianceSurface.g.cs`.
- `Ark.Tools.Compliance.Sql`: builds skip regenerating the SQL policy scripts when the generated policies and `ArkComplianceSqlToken` values are unchanged, saving the 1–2 seconds MSBuild spent compiling the inline task in each build.
- Mediator Framework generators match attributes without formatting a display string for every attribute they inspect, so their work grows less with the number of contracts and members.
- `Ark.Tools.Compliance`: with the surface gate on, the compliance surface generator does less work per member on each build and edit, classifying each value type once instead of once per member, which roughly halves its allocations.

### Removed

- **Breaking:** `IBusOutboxEnlistment`, `IBusOutboxScope` and `MessagingOutboxMode.None`. The `outboxMode` parameter of the public `MessagingBus` constructor is removed: a bus constructed directly always stages the sends made in an open `OutboxScope`. Remove the `IBusOutboxEnlistment` registrations from your containers.

### Fixed

- `ValueObject<T>.GetHashCode()` no longer throws when the object has no atomic values. Hash codes are now computed with `HashCode`, so their values differ from earlier versions.
- `Ark.Tools.AspNetCore.Auth0`: authorization-extension policy lookups reuse one `HttpClient` instead of creating one per cache miss, which could exhaust sockets under load.
- The `ark-compliance` agent skill links to the documentation on the `master` branch; its links pointed to a branch that does not exist.

## [7.0.0-beta14] - 2026-10-12

### Added

- `Ark.Tools.SystemTextJson`: `EvolvableEnumJsonConverter<TEnum>` and `EvolvableEnumJsonConverter<TEnum, TBacking>`, closed converters for `EvolvableEnum<TEnum>` and `EvolvableEnum<TEnum, TBacking>` that Native AOT apps list in their source-generated JSON context; `EvolvableEnumJsonConverterFactory` closes its converters at run time, which Native AOT cannot do.
- `Ark.Tools.Dapper`: `EvolvableEnumTypeHandler` has a public parameterless constructor, so Dapper.AOT can use it from `[module: TypeHandler(...)]`.
- `Ark.Tools.Sql.SqlServer`: `NodaTimeDapperSqlServer.ConfigureParameterTypes()` sets the SQL Server parameter types on the shared NodaTime handlers without registering them with `SqlMapper`, for Native AOT apps whose Dapper.AOT handlers reuse them.
- `ToDataTableArk()` shreds Vogen value objects (`[ValueObject<T>]` or `[ValueObject(typeof(T))]`) into a column of their primitive type, so they can be passed in table-valued parameters and `SqlBulkCopy`. Ark.Tools.Core does not depend on Vogen.
- Mediator Framework contracts can use Vogen value objects. They travel as the primitive they wrap in JSON (a source-generated `JsonSerializerContext` outside the contracts assembly uses Vogen's converter; add the new `ValueObjectJsonConverterFactory` to a context in the same assembly), in Minimal API and Azure Functions routes and query strings, and over gRPC, where the exported `.proto` declares the primitive, `MapArkGrpcServicesFromAssembly` registers the value object with protobuf-net, and an absent field (how proto3 sends `""` or `0`) reads as the value object over that empty value, as in JSON. Add `AddArkValueObjectSchemas()` to document them in OpenAPI, including collections and route and query parameters, with the same result whether or not Vogen's own OpenAPI mapping is also registered, and call `ValueObjectDapper.Register<TValueObject, TPrimitive>()` for Dapper. Ark.Tools does not depend on Vogen.
- Error `ARKMF060` for a gRPC contract member whose exported `.proto` type differs from what protobuf-net writes: a `Guid` below `CompatibilityLevel.Level300`, or a value object over a primitive with no protobuf scalar.
- Native messaging and Azure Functions composition offer `UseOutbox(outbox => outbox.UseDevelopmentPassthrough())` for hosts with no outbox to drain: `IBusOutboxEnlistment.Enlist` does nothing and every message goes straight to the transport. It is not atomic, so the host refuses to start unless its environment is `Development`.
- `Ark.Tools.Solid`: `AddArkSolidServiceProviderProcessors()` registers query, request and command processors that resolve handlers from Microsoft dependency injection. Their typed `ExecuteAsync<TQuery, TResult>` overloads, which the Mediator Framework uses, need no reflection, so they work in Native AOT apps, where SimpleInjector cannot run.

### Changed

- **Breaking:** native messaging and Azure Functions composition: `IBusOutboxEnlistment.Enlist` throws `InvalidOperationException` when the participant was composed without `UseOutbox()`. It used to stage the messages in the application outbox, where nothing sent them. Add `UseOutbox()` to every participant whose handlers enlist (or the development pass-through above). `UseOutbox()` and `UseOutbox(factory, batchSize)` are unchanged. The low-level `AddArkMessagingFunctionsHost` overloads take the new `MessagingOutboxMode` argument instead (default `None`); a `MessagingBus` constructed directly takes `None` or `Enqueue`, since only a composed host can enforce the development pass-through.
- **Breaking:** `RebusMessagingBus` takes a new `outboxEnabled` argument; pass `true` when the Rebus transport is configured with `Outbox(...)`. Without it, `Enlist` throws `InvalidOperationException` instead of sending the messages without the outbox.
- `Ark.Tools.AspNetCore.OTel` no longer depends on `Ark.Tools.Rebus`. It still collects the `ark.tools.rebus` traces and metrics, but hosts without Rebus no longer carry the Rebus packages. Apps that used `Ark.Tools.Rebus` types only through this package must reference `Ark.Tools.Rebus` directly.
- **Breaking:** the exported gRPC `.proto` declares a `Guid` as `string` instead of `bytes`. protobuf-net writes a `Guid` as its own `bcl.Guid` message, so clients generated from the old schema could not read these fields. Add `[assembly: ProtoBuf.CompatibilityLevel(ProtoBuf.CompatibilityLevel.Level300)]` to the contracts assembly (`ARKMF060` reports a missing one); this changes the wire format of its `Guid` fields to the canonical string.
- `Ark.Tools.MediatorFramework.MinimalApi`: generated endpoints bind route, query and JSON body values in generated code, with the same rules as ASP.NET Core Minimal API, instead of through `RequestDelegateFactory`. They avoid its reflection-based binding, so they are trim-safe; endpoint filters and OpenAPI work as before. `GET` and `DELETE` contracts are bound property by property instead of with `[AsParameters]`. In a trimmed app, add the contract and response types to a `JsonSerializerContext` in the Minimal API JSON options.
- `Ark.Tools.Solid`: the untyped `ExecuteAsync` overloads of `IQueryProcessor`, `IRequestProcessor` and `ICommandProcessor` are marked `[RequiresDynamicCode]` as well as `[RequiresUnreferencedCode]`, because they close the handler type at run time. Native AOT apps that call them now get an `IL3050` warning; use the typed `ExecuteAsync<TQuery, TResult>` overloads instead. Custom implementations of these interfaces must add the same attribute (`IL3051`).
- `Ark.Tools.ResourceWatcher.Sql`: trimmed apps that use `SqlStateProvider<TExtensions>` without `ExtensionsJsonContext` now keep the public constructors, properties and fields of a flat extensions type and opt back into reflection-based serialization, so it round-trips instead of failing or losing values. Generic code that passes its own type parameter as `TExtensions` must add the same `[DynamicallyAccessedMembers]` annotation (trim analyzer IL2091). Nested or polymorphic extension types still need `ExtensionsJsonContext` when trimming.

### Removed

- **Breaking:** `Ark.Tools.MediatorFramework`: the `[ServerSet]` attribute, `AddArkServerSetProperties()` and error `ARKMF002` are removed. The attribute let one model serve as both input and output by ignoring its computed or output-only properties on input. Use separate input and output models instead: move those properties to the model the request returns, as the sample's `Book.V1.Output` does. OpenAPI response schemas now include the properties that were marked `[ServerSet]`, which `AddArkServerSetProperties()` used to drop.

### Fixed

- `Ark.Tools.MediatorFramework.AzureFunctions`: `AddArkAzureFunctions(contexts)` adds the converters declared on the supplied source-generated contexts to the HTTP JSON options. Before, those converters (for example the NodaTime or `EvolvableEnum` ones) were ignored, because a context's converters don't apply when it serves as another options' resolver.
- Generated Minimal API and Azure Functions HTTP endpoints accept a query or request with a nullable reference result, such as `IQuery<V1, Book?>`; the generated code no longer fails to compile with CS8631.
- `EvolvableEnum` works in Native AOT apps: it reads the enum members with the generic `Enum` APIs, and `EvolvableEnumTypeHandler` and `EvolvableEnumDapper.Register` carry the trimming annotations `EvolvableEnum` requires.
- Generated Azure Functions endpoints that stream an `IAsyncEnumerable<T>` serialize it with the host's JSON options, as Minimal API does, instead of the defaults: streamed objects follow the configured naming, and trimmed apps can stream with reflection-based JSON disabled.
- `Ark.Tools.MediatorFramework.AzureFunctions`: generated HTTP functions read the request body and write the response with the source-generated metadata of the configured JSON options, so they no longer report trimming and Native AOT warnings.
- `AddArkAzureFunctions` no longer adds reflection-based JSON when reflection-based serialization is disabled, as in trimmed apps: it keeps camelCase naming and Vogen value object support, and the source-generated contexts passed to it resolve every type. A trimmed Functions app no longer reports trimming warnings from Ark.Tools.
- `ToDataTableArk()` no longer fails in Native AOT apps when the element type, shredded through the reflection fallback, has a nullable value-type member such as `Guid?`, and publishing no longer reports a trimming warning for it.
- `Ark.Tools.MediatorFramework.Grpc`: in a trimmed app, a business rule violation now reaches the client as `FailedPrecondition` with its title and detail. Its extra properties are omitted, with a warning in the log, because reflection-based JSON is disabled. Before, the mapping threw and the client received `Unknown`.
- `Ark.Tools.AspNetCore.OTel`: binding `ApplicationInsights:ArkAdaptiveSampler` settings no longer relies on reflection, so it keeps working in trimmed apps.
- `Ark.Tools.MediatorFramework.Mcp`: generated MCP tools for self-typed contracts (`IQuery<TSelf, TResult>`, `IRequest<TSelf, TResponse>`, `ICommand<TSelf>`) call the processor's typed overloads, so they no longer need reflection and work in trimmed apps. Contracts that implement only `IQuery<TResult>` or `IRequest<TResponse>` still use the reflection-based dispatch.
- A native messaging delivery cancelled while its payload is being deserialized, by host shutdown or by `MaximumHandlerDuration`, is no longer dead-lettered as a malformed payload; it is retried like any other cancelled or timed-out delivery.
- `Ark.Tools.ResourceWatcher.ApplicationInsights`: the `RetrievedAt` telemetry property now holds the resource retrieval instant instead of the state type name, and is omitted when the instant is unknown.
- `Ark.Tools.ResourceWatcher.Sql`: `SqlStateProvider` reads and writes `ModifiedSources` through a source-generated serializer, so it keeps working in trimmed applications. The stored JSON format is unchanged.
- `Ark.Tools.ResourceWatcher.Sql`: `SqlStateProvider.LoadStateAsync` works in trimmed apps; it used to fail because trimming removed the constructors of the row types it reads.
- `Ark.Tools.MediatorFramework.Grpc`: a compliance sensitive value object, such as `PersonName`, in a gRPC contract is exported to `.proto` as a `string` and registered with protobuf-net by `MapArkGrpcServicesFromAssembly`. It used to be exported as `bytes` and fail at runtime because protobuf-net had no serializer for it.

## [7.0.0-beta13] - 2026-10-09

### Added

- Warning `ARKMSG029` for a `[Message]` or `[Event]` contract with no explicit name whose type name is only a version, such as a nested `V1`, because its default logical name (`ark.v1`) is meaningless on the wire and collides with other such contracts (`ARKMSG020`). Set `Name` on the attribute; the default naming rule is unchanged.
- `ArkGenerateComplianceSqlStandalone` returns the generated `policy-*.compliance.sql` files, so database projects can collect them without passing global properties. See the updated database project example in the SQL policies guide.
- `InMemoryMessagingTransport.GetPendingCount` reports unsettled deliveries per queue, so tests can wait for in-memory messaging to drain.
- Native messaging processes request contracts (`IRequest<TSelf, TResponse>`) listed in a participant's `Processes`: the request handler runs and the response is discarded.
- `MessagingFailFastReason.HandlerRejected` lets a second-level handler dead-letter a message it gives up on, instead of returning it to retries.
- Fluent native messaging composition accepts an explicit resource-management seam (`UseResourceManagement`) and provisions a receiver's queue, topics and forwarding subscriptions, so Service Bus hosts outside Azure Functions can self-provision under `CreateIfMissing`.
- The Minimal API generator reports `ARKMF059` when a `GET` or `DELETE` contract has a property that cannot be bound from the route or query string, such as a complex object, a collection of complex objects, an attachment, an `[HttpBody]` property, a property that would be silently dropped because it is not marked `[HttpRoute]` or `[HttpQuery]` while other properties are, or a property, including a route property of a command, that ASP.NET Core would infer as a body (for example a `List<T>`, a dictionary or a NodaTime type) and that would make the endpoint fail at startup. Its diagnostics for contracts in a referenced assembly are reported at every `MapArkEndpoints` call that discovers them.

### Changed

- **Breaking:** Minimal API (`ArkTypeConverterValue<T>`) and Azure Functions resolve the type converter of a route or query value with the trim-safe `TypeDescriptor.GetConverterFromRegisteredType`. A type bound through its `[TypeConverter]` must be registered with `TypeDescriptor.RegisterType<T>()` at startup, before the type is first looked up or its converter is added; for NodaTime types call `NodaTimeConverter.Register()`. Binding an unregistered type throws `InvalidOperationException`.
- **Breaking:** Azure Functions parses route and query values as Minimal API does: enum names are case-sensitive, a `DateTime` is adjusted to UTC, a `DateTimeOffset` without an offset is read as UTC, and an empty value of a nullable type with a parser, such as `?Owner=` for a `Guid?`, fails with `400`; a nullable value type bound through its type converter, such as `Instant?`, still binds `null`. An absent query value ignores the property initializer: a non-nullable one, such as `int Count { get; init; } = 1` or a `string` declared outside a nullable context, fails with `400` as a missing required parameter, and a nullable one binds `null`. Enum names in another case used to be accepted.
- `ArkTypeConverter.TryConvertSafe` throws `InvalidOperationException` naming the missing registration when the target type is not registered, instead of a `TypeInitializationException`.
- Lower per-call overhead on hot paths: root-span sampling in `ArkAdaptiveSampler`, SQL span filtering and query labels, ResourceWatcher activity tags, polymorphic JSON reads, `ToObject<T>` on `JsonElement` and `JsonDocument`, polymorphic `DataTable` shredding, the MVC ETag filter, Minimal API ETag and MessagePack negotiation, Storage Queue header decoding, gRPC business-rule errors, and authorization logging when Trace is off.
- The compliance analyzers do less work per operation, which shortens builds of projects that enable them.
- `Ark.Tools.Sdk` copies `appsettings*.json`, `reqnroll*.json` and `testconfig.json` to the output with `CopyToOutputDirectory=IfDifferent` instead of `Always`. An edited output copy is still restored, but unchanged files are no longer copied on every build, so no-op builds and the Visual Studio up-to-date check can skip the project. Requires MSBuild 17.13 or later.
- `EvolvableEnum` conversions (`FromValue`, the implicit and explicit operators, and `Value`) no longer allocate, and writing names to JSON and Dapper parameters allocates less.
- The MediatorFramework source generators (Minimal API, gRPC, Rebus, MCP, messaging network and Azure Functions) reuse their previous results when code in other files changes, so editing projects that use them is faster in the IDE. The generated code is unchanged.
- **Breaking:** exposing a contract through gRPC whose request, response or stream item is not a protobuf contract (for example `IAsyncEnumerable<int>`) is now a build error (`ARKMF058`). Such a method used to be generated and then skipped at startup with only a warning. A closed generic contract such as `Page<Book>` is also an error, because it cannot be exported to `.proto`; use a non-generic contract type.
- **Breaking:** under `CreateIfMissing`, a fluent messaging receiver on a transport without built-in resource management (Service Bus) must call `UseResourceManagement` or set the network to `External`; otherwise composition fails.
- **Breaking:** the `MessagingDispatch` delegate, the type of the `dispatch` parameter of the public `MessagingDispatcher` constructor, and the `IMessagingPipelineProcessor.ProcessIncomingAsync` terminal also receive the scoped `IRequestProcessor`, so messaging hosts must register `IRequestProcessor` (`AddArkSolidProcessors` does); a receiving host without it fails at startup.
- **Breaking:** `MessagingParticipantDescriptor` gained constructor parameters, so code compiled against the previous constructor must be rebuilt.
- **Breaking:** `[GrpcMethod]` and `[GrpcService]` moved from `Ark.Tools.MediatorFramework.Grpc` to `Ark.Tools.MediatorFramework`, with the namespace unchanged, so a contracts project no longer needs an ASP.NET Core package to declare gRPC exposure. Projects that reference the base package keep compiling; binaries built against the old assembly must be rebuilt.
- `Ark.Tools.Auth0` no longer depends on the unmaintained `Polly.Caching.Memory` package. `AuthenticationApiClientCachingDecorator` caches tokens and user info in `Microsoft.Extensions.Caching.Memory` with the same expiration rules.
- **Breaking:** Ark.Tools packages that retry with Polly now depend on `Polly.Core` (the Polly v8 resilience pipeline API) instead of `Polly`. If your code uses the legacy `Policy` API and got `Polly` through an Ark.Tools package, add a direct `Polly` package reference.
- **Breaking:** the Azure Functions generator reports `ARKMF059` for a `GET`, `HEAD` or `DELETE` property that is neither a route nor an `[HttpQuery]` property, which it used to ignore silently.
- **Breaking:** the Azure Functions generator reports `ARKMF059` for a route or `[HttpQuery]` property, with any HTTP verb, that Minimal API cannot bind either: an array or collection bound from the route, or a collection or complex object other than a string collection or an array of a parseable type, such as `int[]`, bound from the query string. Such a value cannot be converted from a string: the request failed with `400` or the property was set to `null`.
- **Breaking:** the Minimal API generator reports `ARKMF059` for a route or `[HttpQuery]` property, with any HTTP verb, whose type cannot be converted from a string: an array of a type without `TryParse`, which made the endpoint fail at startup, or a collection such as `List<int>` or a dictionary, or a complex object, which made every request that carried the value fail with `400`. Use an array of a parseable type, a string collection or a single value instead.

### Fixed

- `Auth0AccessTokenJwtEvents` no longer throws a `JsonException` when a concurrent request's pending cache entry expires or is removed before the user profile is stored; the request continues without the cached profile claims.
- The Minimal API generator reports `ARKMF059` for a route or `[HttpQuery]` property that has no public setter or `init` accessor and is not a constructor parameter, instead of generating code that fails to compile with `CS0200`.
- The Azure Functions generator reports `ARKMF059` for a route or `[HttpQuery]` property that has no public setter or `init` accessor. The function used to ignore it silently, so the property kept its default value, even when it was a constructor parameter.
- `NodaTimeConverter.Register()` (`Ark.Tools.Nodatime`) makes the NodaTime converters visible to trim-safe `TypeDescriptor.GetConverterFromRegisteredType` lookups, even when a NodaTime type was looked up through `TypeDescriptor` before: HTTP route and query binding, the Dapper `OffsetDateTime` handler and JSON dictionary keys. These lookups used to fail with `InvalidOperationException`.
- `AddArkAzureMonitorOpenTelemetry` keeps `ArkAdaptiveSampler` when an Application Insights connection string is configured. `UseAzureMonitor` used to replace it with its own sampler, so `ApplicationInsights:ArkAdaptiveSampler` settings and the noise pre-filter had no effect in production.
- The API-surface snapshot records the fields of contracts marked only with `[Message]` or `[Event]`, so renaming or removing a field of such a message fails the API-surface gate again. To accept the new entries, build with `-p:EmitCompilerGeneratedFiles=true`, review the snapshot in the generated `ArkApiSurface.g.cs` under `obj/`, and copy it over `ArkApiSurface.txt`. `ArkApiSurface.current.txt` is not refreshed while ARKAPI002 fails the build.
- Azure Functions Service Bus hosts read an optional `<connection key>:administrationConnectionString` setting for resource provisioning, so trigger apps can provision against the local Service Bus emulator, which serves administration on a separate port.
- OpenTelemetry failure promotion no longer treats every HTTP 4xx span as a failure. A 4xx span is promoted only when its status is `Error`, so `WebApi4xxAsSuccessProcessor` (now registered before promotion) and application processors registered before the Ark setup can mark expected 4xx responses, such as Azure Storage 404 or 409, as successes. HTTP 5xx and gRPC error codes are still promoted unless the span status is `Ok`.
- Disposing a service provider after the messaging outbox processor has started no longer throws `ObjectDisposedException`.
- A Service Bus transport selected with `UseTransport(transport => transport.UseServiceBus(client))` is now disposed, together with its client, when the service provider is disposed. It used to stay open after host shutdown. A transport passed with `Use(transport)` or `UseTransport(transport)` is still owned by the caller.
- Exported gRPC `.proto` files import only the files they use, so clients that treat warnings as errors no longer fail on unused imports.
- Messaging participants that process or subscribe to several contracts now compile.
- A Minimal API `GET` or `DELETE` endpoint for a command, or for a request or query without route or `[HttpQuery]` properties, no longer binds its `[ServerSet]` properties from the query string. A server-set property of a type that ASP.NET Core cannot bind from a string, such as a class or a NodaTime type, made the endpoint fail at startup.
- Azure Functions binds an `[HttpQuery]` string collection, such as `string[]`, `List<string>`, `IEnumerable<string>` or `IQueryPaged.Sort`, or an array of a parseable type, such as `int[]`, `Guid[]` or an enum array, from every value of the query parameter, and binds an absent one as empty, as Minimal API does. It used to set an interface such as `IEnumerable<string>` to `null` and fail the request for any other collection.
- Azure Functions converts route and query values with the same strategy as Minimal API: a static `TryParse`, `IParsable<T>`, or the registered type converter. A NodaTime value, such as an `Instant` query filter, used to fail the request with `500`; a type with only a static `TryParse` failed every request.
- Generated Minimal API endpoints that reset a non-nullable reference `[ServerSet]` property, such as `string`, no longer raise `CS8625`, which failed builds that treat warnings as errors.
- A Minimal API route or `[HttpQuery]` property whose type implements `IParsable<T>` without a public static `TryParse` method, such as an explicit interface implementation, is now bound by ASP.NET Core. It used to be read through its `TypeConverter`, so every request that carried the value failed with `400`.
- An `[ArkRebusHost]` over a participant that subscribes to events now compiles: the generated `SubscribeAsync` called a Rebus `BusExtensions` class that does not exist.
- Generated messaging stream dispatch compiles in projects without implicit usings.
- Undispatchable messaging contracts are reported at build time: an event (declared, published, or subscribed) that is not an `ICommand<TSelf>`, including a request (`ARKMSG018`), and a processed contract that is neither a command nor a request (`ARKMSG027`).
- A messaging participant that lists the same contract twice in `Processes`, `Publishes` or `Subscribes` is reported at build time (`ARKMSG028`) instead of failing at startup.
- Generated Minimal API `GET` and `DELETE` endpoints with `AcceptsMessagePack = true` no longer read the request body, so a plain `GET` without content no longer fails. They bind from the route and query string and negotiate MessagePack for the response only, and OpenAPI no longer lists a request body for them. These endpoints now apply the response `[ETag]` handling of plain endpoints, so `If-None-Match` can return `304 Not Modified`, and startup no longer validates a MessagePack formatter for their request types.
- The `Ark.Tools.Solid` exception-logging and profiling decorators (`ExceptionLog*Decorator`, `Profile*Decorator`) apply again to queries, requests and commands that implement only `IQuery<TResult>`, `IRequest<TResponse>` or `ICommand`, and to contracts declared as structs; SimpleInjector used to skip them silently. `ExceptionLogQueryDecorator` no longer requires the query to be `IDisposable`, so it now logs failures of every query.

### Security

- A Minimal API `GET` or `DELETE` endpoint that returns an `IArkAttachment`, for a record without route or `[HttpQuery]` properties, no longer lets a client set its `[ServerSet]` properties from the query string. The generated endpoint bound them and never reset them.
- `[PolicyAuthorize]` is enforced again on queries, requests and commands that implement only `IQuery<TResult>`, `IRequest<TResponse>` or `ICommand`. Since the self-referencing interfaces were introduced, `RegisterAuthorization` and `RegisterAuthorizationDecorator` silently skipped these contracts, so their handlers ran without the policy check. Upgrade if any contract with `[PolicyAuthorize]` does not implement `IQuery<TSelf, TResult>`, `IRequest<TSelf, TResponse>` or `ICommand<TSelf>`.

## [7.0.0-beta12] - 2026-10-07

### Added

- `ArkAdaptiveSampler` has a constructor that accepts a `TimeProvider`, so tests can control sampling time.

### Fixed

- `ArkAdaptiveSampler` measures elapsed time with a monotonic clock, so system clock changes no longer distort trace rate limiting.
