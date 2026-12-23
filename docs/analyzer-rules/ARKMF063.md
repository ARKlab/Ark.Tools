# ARKMF063: host.json setting breaks ordered delivery

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Set '{0}' in host.json to {1}, because participant '{2}' asks for ordered delivery`

## What it checks

A `[assembly: MessagingFunctionsHost]` binds a participant with `OrderedDelivery = true` to the Service Bus trigger, and `host.json` has one of these values:

- `extensions.serviceBus.maxConcurrentCallsPerSession` is not `1`. The host would handle several messages of one key at the same time. The default is `1`.
- `extensions.serviceBus.prefetchCount` is not `0`. After a failure, the host would handle the messages in its buffer before the failed one. The default is `0`.
- `concurrency.dynamicConcurrencyEnabled` is not `false`. The host could then change the calls for each session. The default is `false`.
- `functionTimeout` or `extensions.serviceBus.maxAutoLockRenewalDuration` is not a time. The startup check compares both with the longest delivery.

## How to fix it

Set the value from the message, or remove `maxConcurrentCallsPerSession`, `prefetchCount` or `dynamicConcurrencyEnabled` to use its default. Environment settings can override `host.json`, so startup checks the effective values again.

### Incorrect

```json
{
  "version": "2.0",
  "functionTimeout": "00:30:00",
  "extensions": {
    "serviceBus": { "maxConcurrentCallsPerSession": 4 }
  }
}
```

### Correct

```json
{
  "version": "2.0",
  "functionTimeout": "00:30:00",
  "extensions": {
    "serviceBus": { "maxConcurrentSessions": 16, "maxAutoLockRenewalDuration": "00:30:00" }
  }
}
```

## Suppression and configuration

Do not suppress this rule: messages of one key would lose their order.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF063.md`.
