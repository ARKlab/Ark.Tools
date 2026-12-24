# ARKMF061: Functions messaging trigger does not support ordered delivery

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Participant '{0}' asks for ordered delivery, which the generated trigger does not support`

## What it checks

A `[assembly: MessagingFunctionsHost]` names a participant with `OrderedDelivery = true`. The generated Azure Functions triggers do not keep the order of an ordering key, so the build fails instead of the order.

## How to fix it

Run the participant in a processor host, or remove `OrderedDelivery` if its handlers do not need order.

### Incorrect

```csharp
[assembly: MessagingFunctionsHost(
    typeof(OrdersParticipant), // OrderedDelivery = true: ARKMF061
    MessagingFunctionsTriggerBinding.ServiceBus,
    ConnectionConfigurationKey = "Orders")]
```

### Correct

```csharp
services.ConfigureArkMessaging<OrdersNetwork>(messaging => messaging
    .Receiver<OrdersParticipant>(receiver => receiver
        .UseTransport(transport => transport.Use(orderedTransport))));
```

## Suppression and configuration

Do not suppress this rule: the trigger would handle messages of one key at the same time.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF061.md`.
