# ARKMSG030: Messaging transport lacks a required capability

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Network '{0}' requires capability '{1}', but transport '{2}' does not support it`

## What it checks

`ConfigureArkMessaging` selects a transport for a network. This rule compares the capabilities in `Requires` of the network with the capabilities of the transport.

It reads the transport from a `Use...` method, such as `UseStorageQueue`, or from the static type of the transport that you pass to `Use` or `UseTransport`. It reads the network from the type argument, or from the type whose `CreateOptions()` you pass.

The rule reports nothing if it cannot see the network or the transport, for example when the transport is a variable of type `IMessagingTransport`, when another method passes in the callback that selects it, or when the call does not start from the parameter of a callback that you pass directly to a builder. The host then fails at startup, as before.

The rule runs in projects that reference `Ark.Tools.MediatorFramework.Messaging` or `Ark.Tools.MediatorFramework.Messaging.Azure` directly. Only startup checks an Azure Functions host (`ConfigureArkMessagingFunctions`).

## How to fix it

Select a transport that supports the capability, or remove the capability from `Requires` if no participant uses it.

### Incorrect

```csharp
[MessagingNetwork(
    Members = [typeof(OrdersParticipant)],
    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.PubSub)]
public sealed partial class OrdersNetwork;

services.ConfigureArkMessaging<OrdersNetwork>(messaging => messaging
    .Receiver<OrdersParticipant>(receiver => receiver
        .UseTransport(transport => transport.UseStorageQueue(client)))); // ARKMSG030: Storage Queues have no topics
```

### Correct

```csharp
services.ConfigureArkMessaging<OrdersNetwork>(messaging => messaging
    .Receiver<OrdersParticipant>(receiver => receiver
        .UseTransport(transport => transport.UseServiceBus(client))));
```

## Your own transport

Put `[MessagingTransportCapabilities(...)]` on the transport class, and on each `Use...` method that selects it. Keep it equal to the `Capabilities` property. Without the attribute, only startup checks the transport.

## Suppression and configuration

Do not suppress this rule: the host fails at startup with the same problem.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG030.md`.
