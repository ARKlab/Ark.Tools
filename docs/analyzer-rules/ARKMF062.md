# ARKMF062: Ordered Functions host needs host.json in AdditionalFiles

- **Severity:** Error
- **Component:** Mediator Framework
- **Diagnostic message:** `Add host.json to AdditionalFiles, because participant '{0}' asks for ordered delivery`

## What it checks

A `[assembly: MessagingFunctionsHost]` binds a participant with `OrderedDelivery = true` to the Service Bus trigger, and the project does not list `host.json` in `AdditionalFiles`. Some settings of that file break the order, and the build can check them only when it sees the file.

## How to fix it

Add `host.json` to `AdditionalFiles` of the project that has the `MessagingFunctionsHost` attribute. The file can be in another project.

### Incorrect

```xml
<ItemGroup>
  <None Update="host.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

### Correct

```xml
<ItemGroup>
  <None Update="host.json" CopyToOutputDirectory="PreserveNewest" />
  <AdditionalFiles Include="host.json" />
</ItemGroup>
```

## Suppression and configuration

Do not suppress this rule: the time limits of the file would not reach the startup check, and a wrong setting would show only as messages out of order.

## Source

This rule is implemented in Ark.Tools and its descriptor links here: `https://github.com/ARKlab/Ark.Tools/blob/master/docs/analyzer-rules/ARKMF062.md`.
