# ARKMSG017: Invalid messaging retry policy

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Retry policy for participant '{0}' must have MaximumDeliveryCount >= {1}`

## What it checks

`MaximumDeliveryCount` of the retry policy must be at least 1. It must be at least 2 in these cases:

- The policy turns on second-level retries.
- The participant sets `OrderedDelivery = true`. A crash or a lost lock uses a delivery, so with a single delivery the message is dead-lettered. The default policy allows one delivery, so an ordered participant must set `Retry`.

The rule reads a policy in the same project only. The host checks a policy from another assembly at startup.

## How to fix it

Set `Retry` on the participant to a policy with enough deliveries.

### Incorrect

```csharp
[MessagingParticipant(
    Processes = [typeof(ShipOrder)],
    Serializers = [SerializationProtocol.Json],
    OrderedDelivery = true)] // No Retry: one delivery
public sealed partial class OrdersParticipant;
```

### Correct

```csharp
[MessagingParticipant(
    Processes = [typeof(ShipOrder)],
    Serializers = [SerializationProtocol.Json],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;
```

## Suppression and configuration

Use the standard `dotnet_diagnostic.ARKMSG017.severity` EditorConfig setting only for an intentional exception. Prefer a documented, reviewed suppression over disabling the rule globally.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG017.md`.
