# ARKMSG031: Contract of an ordered participant has no ordering key

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Participant '{0}' asks for ordered delivery, but contract '{1}' has no property marked with [OrderingKey]`

## What it checks

A participant with `OrderedDelivery = true` receives messages in order for each ordering key. This rule reports each contract in its `Processes` and `Subscribes` that has no `[OrderingKey]` property, because the queue refuses a message without a key.

## How to fix it

Mark the property that groups the messages with `[OrderingKey]`. If the contract needs no order, move it to a participant without `OrderedDelivery`.

### Incorrect

```csharp
[Message]
public sealed record ShipOrder(Guid OrderId) : ICommand<ShipOrder>; // ARKMSG031

[MessagingParticipant(
    Processes = [typeof(ShipOrder)],
    Serializers = [SerializationProtocol.Json],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;
```

### Correct

```csharp
[Message]
public sealed record ShipOrder([property: OrderingKey] Guid OrderId) : ICommand<ShipOrder>;

[MessagingParticipant(
    Processes = [typeof(ShipOrder)],
    Serializers = [SerializationProtocol.Json],
    Retry = typeof(OrdersRetryPolicy),
    OrderedDelivery = true)]
public sealed partial class OrdersParticipant;
```

## Suppression and configuration

Do not suppress this rule: messages without a key cannot be delivered to an ordered queue.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG031.md`.
