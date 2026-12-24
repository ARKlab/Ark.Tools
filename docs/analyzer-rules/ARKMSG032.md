# ARKMSG032: Invalid ordering key

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `The ordering key of contract '{0}' is invalid: {1}`

## What it checks

This rule reports a contract of a messaging network with an `[OrderingKey]` that cannot be used:

- The contract has more than one ordering key.
- The property is not a public instance property with a public getter.
- The type is not a non-nullable `string`, `Guid`, `int` or `long`, or a Vogen value object over one of them.
- The property is classified as personal data, as a secret, or with another classification, or its type is a sensitive value object. `[Pseudonymous]` is accepted. The rule also reads the classification of the type, of the containing type, of the parameter of a positional record, and of the base or interface member.
- The property has no public setter and no `[Pseudonymous]` or `[NotPersonalData]`. A computed key can combine classified values, so you must state that the result is safe.

Brokers, logs of the broker and operators can read the key. It must not identify a person or carry a secret.

The rule reads declared classifications only. It does not find personal data by name, and it does not see a classified value that an initializer or a getter body copies into the key.

## How to fix it

Use one stable identifier of the entity whose messages need order.

### Incorrect

```csharp
[Message]
public sealed record UpdateCustomer(
    [PersonalData] [property: OrderingKey] string Email) : ICommand<UpdateCustomer>; // ARKMSG032
```

### Correct

```csharp
[Message]
public sealed record UpdateCustomer(
    [property: OrderingKey, Pseudonymous] Guid CustomerId,
    [PersonalData] string Email) : ICommand<UpdateCustomer>;
```

## Suppression and configuration

Do not suppress this rule. A suppressed classification finding can publish personal data in message metadata.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMSG032.md`.
