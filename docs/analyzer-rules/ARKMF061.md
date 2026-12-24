# ARKMF061: Storage Queue trigger does not support ordered delivery

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Participant '{0}' asks for ordered delivery, which the Storage Queue trigger does not support`

## What it checks

A `[assembly: MessagingFunctionsHost]` binds a participant with `OrderedDelivery = true` to `MessagingFunctionsTriggerBinding.StorageQueue`. Storage Queues have no ordering key, so the trigger would handle messages of one key at the same time.

## How to fix it

Use the Service Bus trigger, or remove `OrderedDelivery` if the handlers do not need order.

### Incorrect

```csharp
[assembly: MessagingFunctionsHost(
    typeof(OrdersParticipant), // OrderedDelivery = true: ARKMF061
    MessagingFunctionsTriggerBinding.StorageQueue,
    ConnectionConfigurationKey = "Orders")]
```

### Correct

```csharp
[assembly: MessagingFunctionsHost(
    typeof(OrdersParticipant),
    MessagingFunctionsTriggerBinding.ServiceBus,
    ConnectionConfigurationKey = "Orders")]
```

## Suppression and configuration

Do not suppress this rule: the messages of one key would lose their order.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF061.md`.
