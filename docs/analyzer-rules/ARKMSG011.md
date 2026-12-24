# ARKMSG011: Messaging capability is not declared

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Participant '{0}' requires capability '{1}', but network '{2}' does not declare it`

## What it checks

A participant needs a capability that its network does not list in `Requires`: `Receive` for `Processes`, `PubSub` for `Publishes` and `Subscribes`, and `OrderedDelivery` for `OrderedDelivery = true`. The network states the capabilities, so that the host can check that its transport supports them.

## How to fix it

Add the capability to `Requires` of the network.

### Incorrect

```csharp
[MessagingNetwork(
    Members = [typeof(OrdersParticipant)], // OrderedDelivery = true
    Requires = MessagingCapabilities.SendReceive)]
public sealed partial class OrdersNetwork;
```

### Correct

```csharp
[MessagingNetwork(
    Members = [typeof(OrdersParticipant)],
    Requires = MessagingCapabilities.SendReceive | MessagingCapabilities.OrderedDelivery)]
public sealed partial class OrdersNetwork;
```

## Suppression and configuration

Use the standard `dotnet_diagnostic.ARKMSG011.severity` EditorConfig setting only for an intentional exception. Prefer a documented, reviewed suppression over disabling the rule globally.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG011.md`.
