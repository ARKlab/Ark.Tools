# ARKMSG033: Ordered participant receives from several destinations

- **Severity:** Warning
- **Component:** Mediator Framework
- **Diagnostic message:** `Participant '{0}' asks for ordered delivery, but these destinations have no common order: {1}`

## What it checks

Order holds between messages of one key that go to the same destination: the queue of the participant, or the topic of one event. Each topic forwards its events to the queue on its own, so two events of the same key from two topics can arrive in either order.

The rule reports a participant with `OrderedDelivery = true` that receives from more than one destination, and names them.

## How to fix it

If handlers need an order between these messages, send them all as messages to the queue of the participant. If the order inside each destination is enough, suppress the rule on the participant.

### Incorrect

```csharp
[MessagingParticipant(
    Subscribes = [typeof(OrderPlaced), typeof(OrderCancelled)],
    Serializers = [SerializationProtocol.Json],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant; // ARKMSG033
```

### Correct

```csharp
[MessagingParticipant(
    Processes = [typeof(PlaceOrder), typeof(CancelOrder)],
    Serializers = [SerializationProtocol.Json],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;
```

## Suppression and configuration

When the handlers do not depend on the order between different destinations, set `dotnet_diagnostic.ARKMSG033.severity = none` in a `.globalconfig` file, or add the rule to `NoWarn`, and write the reason next to it. The setting applies to the whole project. A `#pragma` does not suppress this rule.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG033.md`.
