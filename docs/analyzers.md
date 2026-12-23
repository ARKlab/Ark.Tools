# Code Analyzers in Ark.Tools

This document describes the NuGet analyzer packages used in Ark.Tools and the rationale for their inclusion and configuration.

## Overview

Ark.Tools uses multiple analyzer packages to maintain code quality, prevent bugs, and enforce best practices. The analyzers are configured to work together with minimal overlap while providing comprehensive coverage of common issues.


## Ark.Tools-owned diagnostic rules

Every Ark.Tools diagnostic has a dedicated page with its severity, rule-specific trigger and fix examples, and suppression guidance.

- [ARKAPI001](analyzer-rules/ARKAPI001.md)
- [ARKAPI002](analyzer-rules/ARKAPI002.md)
- [ARKAPI003](analyzer-rules/ARKAPI003.md)
- [ARKAPI004](analyzer-rules/ARKAPI004.md)
- [ARKCORE001](analyzer-rules/ARKCORE001.md)
- [ARKCORE002](analyzer-rules/ARKCORE002.md)
- [ARKCORE003](analyzer-rules/ARKCORE003.md)
- [ARKCORE004](analyzer-rules/ARKCORE004.md)
- [ARKCORE005](analyzer-rules/ARKCORE005.md)
- [ARKCORE006](analyzer-rules/ARKCORE006.md)
- [ARKMF001](analyzer-rules/ARKMF001.md)
- [ARKMF003](analyzer-rules/ARKMF003.md)
- [ARKMF004](analyzer-rules/ARKMF004.md)
- [ARKMF005](analyzer-rules/ARKMF005.md)
- [ARKMF010](analyzer-rules/ARKMF010.md)
- [ARKMF011](analyzer-rules/ARKMF011.md)
- [ARKMF012](analyzer-rules/ARKMF012.md)
- [ARKMF013](analyzer-rules/ARKMF013.md)
- [ARKMF014](analyzer-rules/ARKMF014.md)
- [ARKMF015](analyzer-rules/ARKMF015.md)
- [ARKMF016](analyzer-rules/ARKMF016.md)
- [ARKMF017](analyzer-rules/ARKMF017.md)
- [ARKMF018](analyzer-rules/ARKMF018.md)
- [ARKMF019](analyzer-rules/ARKMF019.md)
- [ARKMF020](analyzer-rules/ARKMF020.md)
- [ARKMF021](analyzer-rules/ARKMF021.md)
- [ARKMF030](analyzer-rules/ARKMF030.md)
- [ARKMF031](analyzer-rules/ARKMF031.md)
- [ARKMF032](analyzer-rules/ARKMF032.md)
- [ARKMF033](analyzer-rules/ARKMF033.md)
- [ARKMF034](analyzer-rules/ARKMF034.md)
- [ARKMF035](analyzer-rules/ARKMF035.md)
- [ARKMF036](analyzer-rules/ARKMF036.md)
- [ARKMF037](analyzer-rules/ARKMF037.md)
- [ARKMF038](analyzer-rules/ARKMF038.md)
- [ARKMF039](analyzer-rules/ARKMF039.md)
- [ARKMF040](analyzer-rules/ARKMF040.md)
- [ARKMF041](analyzer-rules/ARKMF041.md)
- [ARKMF042](analyzer-rules/ARKMF042.md)
- [ARKMF043](analyzer-rules/ARKMF043.md)
- [ARKMF044](analyzer-rules/ARKMF044.md)
- [ARKMF045](analyzer-rules/ARKMF045.md)
- [ARKMF046](analyzer-rules/ARKMF046.md)
- [ARKMF047](analyzer-rules/ARKMF047.md)
- [ARKMF048](analyzer-rules/ARKMF048.md)
- [ARKMF049](analyzer-rules/ARKMF049.md)
- [ARKMF050](analyzer-rules/ARKMF050.md)
- [ARKMF051](analyzer-rules/ARKMF051.md)
- [ARKMF052](analyzer-rules/ARKMF052.md)
- [ARKMF053](analyzer-rules/ARKMF053.md)
- [ARKMF054](analyzer-rules/ARKMF054.md)
- [ARKMF055](analyzer-rules/ARKMF055.md)
- [ARKMF056](analyzer-rules/ARKMF056.md)
- [ARKMF057](analyzer-rules/ARKMF057.md)
- [ARKMF058](analyzer-rules/ARKMF058.md)
- [ARKMF059](analyzer-rules/ARKMF059.md)
- [ARKMF061](analyzer-rules/ARKMF061.md)
- [ARKMF062](analyzer-rules/ARKMF062.md)
- [ARKMF063](analyzer-rules/ARKMF063.md)
- [ARKMSG001](analyzer-rules/ARKMSG001.md)
- [ARKMSG002](analyzer-rules/ARKMSG002.md)
- [ARKMSG003](analyzer-rules/ARKMSG003.md)
- [ARKMSG004](analyzer-rules/ARKMSG004.md)
- [ARKMSG005](analyzer-rules/ARKMSG005.md)
- [ARKMSG006](analyzer-rules/ARKMSG006.md)
- [ARKMSG007](analyzer-rules/ARKMSG007.md)
- [ARKMSG008](analyzer-rules/ARKMSG008.md)
- [ARKMSG009](analyzer-rules/ARKMSG009.md)
- [ARKMSG010](analyzer-rules/ARKMSG010.md)
- [ARKMSG011](analyzer-rules/ARKMSG011.md)
- [ARKMSG012](analyzer-rules/ARKMSG012.md)
- [ARKMSG013](analyzer-rules/ARKMSG013.md)
- [ARKMSG014](analyzer-rules/ARKMSG014.md)
- [ARKMSG015](analyzer-rules/ARKMSG015.md)
- [ARKMSG017](analyzer-rules/ARKMSG017.md)
- [ARKMSG018](analyzer-rules/ARKMSG018.md)
- [ARKMSG019](analyzer-rules/ARKMSG019.md)
- [ARKMSG020](analyzer-rules/ARKMSG020.md)
- [ARKMSG021](analyzer-rules/ARKMSG021.md)
- [ARKMSG022](analyzer-rules/ARKMSG022.md)
- [ARKMSG023](analyzer-rules/ARKMSG023.md)
- [ARKMSG025](analyzer-rules/ARKMSG025.md)
- [ARKMSG026](analyzer-rules/ARKMSG026.md)
- [ARKMSG027](analyzer-rules/ARKMSG027.md)
- [ARKMSG028](analyzer-rules/ARKMSG028.md)
- [ARKMSG029](analyzer-rules/ARKMSG029.md)
- [ARKMSG030](analyzer-rules/ARKMSG030.md)
- [ARKMSG031](analyzer-rules/ARKMSG031.md)
- [ARKMSG032](analyzer-rules/ARKMSG032.md)
- [ARKMSG033](analyzer-rules/ARKMSG033.md)
- [ARKPII001](analyzer-rules/ARKPII001.md)
- [ARKPII002](analyzer-rules/ARKPII002.md)
- [ARKPII003](analyzer-rules/ARKPII003.md)
- [ARKPII004](analyzer-rules/ARKPII004.md)
- [ARKPII005](analyzer-rules/ARKPII005.md)
- [ARKPII006](analyzer-rules/ARKPII006.md)
- [ARKPII007](analyzer-rules/ARKPII007.md)
- [ARKPII008](analyzer-rules/ARKPII008.md)
- [ARKPII009](analyzer-rules/ARKPII009.md)
- [ARKPII010](analyzer-rules/ARKPII010.md)
- [ARKPII011](analyzer-rules/ARKPII011.md)
- [ARKPII013](analyzer-rules/ARKPII013.md)
- [ARKPII014](analyzer-rules/ARKPII014.md)
- [ARKPII020](analyzer-rules/ARKPII020.md)
- [ARKPII021](analyzer-rules/ARKPII021.md)
- [ARKPII201](analyzer-rules/ARKPII201.md)
- [ARKPII202](analyzer-rules/ARKPII202.md)
- [ARKPII203](analyzer-rules/ARKPII203.md)
- [ARKPII204](analyzer-rules/ARKPII204.md)
- [ARKPII207](analyzer-rules/ARKPII207.md)
- [ARKSOLID001](analyzer-rules/ARKSOLID001.md)

## Ark.Tools.Core analyzers

- `ARKCORE001` (error): Evolvable enum backing type must match the enum's underlying type.
- `ARKCORE002` (error): Evolvable enum must declare `NOT_SET = 0`.
- `ARKCORE003` (error): Evolvable enum member names must be unique.
- `ARKCORE004` (warning): Evolvable enum uses every value available in its backing type.
- `ARKCORE005` (error): Exceptions thrown from a catch clause must preserve the caught exception as their inner exception.
- `ARKCORE006` (error): Catch clauses throwing replacement exceptions must capture the caught exception.

## Mediator Framework generator diagnostics

The mediator source generators report these contract errors at the transport
attribute location:

| ID | Severity | Meaning |
|---|---|---|
| ARKMF001 | Error | HTTP endpoint declares multiple attachments |
| ARKMF003 | Warning | HTTP property may allow mass assignment |
| ARKMF005 | Error | HTTP attachment collection has an unsupported shape |
| ARKMF004 | Error | Rebus owner queue is invalid |
| ARKMF010 | Error | HTTP endpoint uses an unsupported verb |
| ARKMF011 | Error | Attributed type does not implement a supported handler interface |
| ARKMF012 | Error | HTTP route placeholder has no matching contract property |
| ARKMF013 | Error | HTTP body or multipart contract is not a record with settable properties |
| ARKMF014 | Error | Rebus contract is registered more than once |
| ARKMF015 | Error | Rebus contract has conflicting owner queues |
| ARKMF016 | Error | HTTP endpoints have duplicate operation names |
| ARKMF017 | Error | HTTP endpoint has an invalid ETag property |
| ARKMF018 | Error | HTTP endpoint declares duplicate ETag properties |
| ARKMF019 | Error | Rebus response uses unsupported streaming |
| ARKMF020 | Error | Version prefix does not contain the `{version}` token |
| ARKMF030 | Error | Azure Functions endpoint uses unsupported MessagePack |
| ARKMF031 | Error | Azure Functions route is duplicated |
| ARKMF032 | Error | Azure Functions name is duplicated |
| ARKMF058 | Error | gRPC contract has a request, response or stream item that is not a protobuf contract |
| ARKMF059 | Error | HTTP property cannot be bound from the request: a `GET`, `HEAD` or `DELETE` property not bound from the route or query string, or a route or query property whose type cannot be converted from a string |
| ARKMF060 | Error | gRPC contract member does not match its exported `.proto` type: a `Guid` below protobuf-net `CompatibilityLevel.Level300`, or a value object whose primitive has no protobuf scalar |
| ARKAPI001 | Error | API surface baseline is missing |
| ARKAPI002 | Error | API surface contract changed |
| ARKAPI003 | Error | Multiple API surface baselines were found |
| ARKAPI004 | Error | API surface baseline contains a malformed entry or legacy one-line messaging record |

Messaging contract snapshots use deterministic multiline `MESSAGE`, `EVENT`,
`PARTICIPANT`, and `NETWORK` blocks. Each block has a fixed field order, uses
ordinal-sorted set values, and terminates with `END`; malformed, reordered,
duplicated, unknown, or legacy one-line entries produce `ARKAPI004`. They
record logical names, former-name aliases, ownership, participant membership,
supported serializers, and network capabilities. Changing any of these
persisted wire or routing identifiers requires accepting the generated
`ArkApiSurface.current.txt` diff. Generated routing members marked with
`MessagingGeneratedSurfaceAttribute` are excluded because their drift is
already represented by those dedicated blocks.

### Custom Ark.Tools analyzers

| ID | Severity | Meaning |
|---|---|---|
| ARKCORE001 | Error | Evolvable enum backing type does not match |
| ARKCORE002 | Error | Evolvable enum is missing `NOT_SET = 0` |
| ARKCORE003 | Error | Evolvable enum names must be unique |
| ARKCORE004 | Warning | Evolvable enum uses every value available in its backing type |
| ARKCORE005 | Error | Exceptions thrown from a catch clause must preserve the caught exception as their inner exception |
| ARKCORE006 | Error | Catch clauses throwing replacement exceptions must capture the caught exception |
| ARKSOLID001 | Warning | Use the self-referencing generic interface for dispatch |

Generator diagnostics are reported at the relevant contract or attribute location.
All generator pipelines are opt-in through their transport package; contracts in
referenced assemblies are discovered when the generated mapping method is called.
When interception is disabled, unsupported, or compiled with a language version
without interceptors, `ToDataTableArk` uses its reflection fallback.

The interceptor generator requires a Roslyn compiler supporting C# 14 interceptors
and the generated namespace must be listed in `InterceptorsNamespaces`. Generated
source is deterministic; unchanged compilations are expected to reuse incremental
results. Generated source inspection and full build/test validation are required
when changing a generator.

Business-rule violation public derived properties are part of the client-visible
error contract through HTTP and gRPC. Keep those properties safe and structured:
they must not contain PII, secrets, or unexpected exception details.

## Installed Analyzers

### Compliance policy

`Ark.Tools.Build` ships `Ark.Tools.Compliance.globalconfig`; its entries are inert
when the implementing assembly is absent. While the analyzer is beta,
`Ark.Tools.Compliance.Analyzers` is disabled by default in `Ark.Tools.Sdk`; opt in
with `EnableArkToolsCompliance=true`. When enabled, it ships the
analyzers together with the composable `ComplianceLexicon.Ark.txt` /
`ComplianceSinks.Ark.txt` additional files.

| ID | Default severity | Meaning |
|---|---|---|
| ARKPII001 | Warning | A PII-suggestive declaration is not classified |
| ARKPII002 | Error | Classified data reaches logging |
| ARKPII003 | Error | Classified data reaches an exception |
| ARKPII004 | Error | Classified data reaches telemetry |
| ARKPII005 | Error | Classified data is formatted or revealed without a purpose |
| ARKPII006 | Warning | Test data resembles non-reserved personal data |
| ARKPII007 | Error | A SQL-mapped classified member lacks a column policy |
| ARKPII008 | Warning | A compliance review lacks a reason or has expired |
| ARKPII009 | Warning | A non-personal-data justification is missing or boilerplate |
| ARKPII010 | Error | A classified member has an unsupported redaction surface |
| ARKPII011 | Error | Classified data reaches a formatting sink |
| ARKPII013 | Warning | An executable host references Microsoft telemetry without `AddArkRedaction()` |
| ARKPII020 | Error | The compliance surface baseline has drifted |
| ARKPII021 | Error | The compliance baseline is invalid or classification was weakened |
| LOGGEN035 | Error | A generated logging parameter leaks sensitive data |
| LOGGEN017 | Error | Property/tag expansion conflicts with classification |
| LOGGEN026 | Error | A tag provider opts out of redaction |
| LOGGEN036 | Warning | A logged value has no meaningful formatting surface |

`ArkComplianceMode` is an internal derived build state: `Off` by default while the
analyzer is beta, and `Enforce` when `EnableArkToolsCompliance=true` is set. The
switch removes compliance configuration and additional files and is passed to the analyzers; it does not
disable unrelated analyzers or change the safe formatting of sensitive value
objects. Set it in the project or `Directory.Build.props`. Local `.editorconfig`
entries retain normal precedence over the packaged defaults. `ARKPII001` ships
as a warning; the SDK does not exempt it from `TreatWarningsAsErrors`, so lower
its severity in `.editorconfig` if a name-only heuristic hit is unwanted.

Test projects include `.feature` files from their `None` items as analyzer
additional files. Consumer lexicon/sink files are additive rather than replacing
the packaged defaults. See the individual compliance task documents for their
file formats, implemented coverage, and remaining acceptance requirements.

Inside Microsoft stack extension points (middleware, filters, hosted services,
EF Core interceptors, and Azure Functions middleware), use the injected
`ILogger<T>`; `NLogConfigurer` bridges that path to NLog. Ordinary Ark logging
remains structured NLog with invariant culture. The LOGGEN policy does **not**
activate Microsoft's runtime redaction by itself. Register
`services.AddArkRedaction()` to configure both Microsoft redactors and logging
redaction; `ARKPII013` reports an executable, non-test host that references the
Microsoft telemetry stack without that registration (libraries and test
projects are exempt, as only the composition root can register services).
`LOGGEN035` is also proven against an Ark-classified record
member in the clean-consumer fixture, so no adapter or bridge is required.

### 1. Microsoft.CodeAnalysis.NetAnalyzers (Built-in)

**Source:** Built into .NET SDK  
**Rules:** ~300 rules (CA*, IDE*)  
**Purpose:** Core .NET code analysis including security, performance, design guidelines

This is the foundation analyzer that comes with the .NET SDK. It enforces Microsoft's Framework Design Guidelines and detects common security and performance issues.

**Configuration:** Configured via `.editorconfig` and `.globalconfig` files

### 2. Meziantou.Analyzer

**NuGet:** https://www.nuget.org/packages/Meziantou.Analyzer  
**Repository:** https://github.com/meziantou/Meziantou.Analyzer  
**Rules:** ~200 rules (MA*)  
**Purpose:** General code quality, performance optimizations, and best practices

Meziantou.Analyzer is the primary third-party analyzer providing comprehensive coverage of:
- Performance patterns (LINQ optimization, struct usage, string operations)
- Async/await best practices
- Code style and maintainability
- API usage correctness

**Key Features:**
- Actively maintained with frequent updates
- Comprehensive rule comparison documentation
- Low false positive rate

**Configuration:** `.meziantou.globalconfig`

### 3. Microsoft.VisualStudio.Threading.Analyzers

**NuGet:** https://www.nuget.org/packages/Microsoft.VisualStudio.Threading.Analyzers
**Repository:** https://github.com/microsoft/vs-threading
**Version:** 18.7.23
**Rules:** ~15 rules (VSTHRD*)
**Purpose:** Specialized threading and async/await pattern analysis

The package is opt-in in the SDK because Ark.Tools does not use Visual Studio
threading or Joinable Task Factory APIs. Enable it with
`EnableArkToolsVisualStudioThreading=true` for projects that require those
diagnostics.

**Why Added:**
- Official Microsoft package with deep threading expertise from the Visual Studio team
- Detects deadlock scenarios and thread affinity issues not covered by general analyzers
- Validates complex async patterns (TaskCompletionSource, synchronization contexts)
- Complementary to Meziantou's general async rules with specialized threading focus

**Key Rules:**
- `VSTHRD003` (error): Avoid awaiting foreign Tasks that could cause deadlocks
- `VSTHRD100` (error): Avoid async void methods
- `VSTHRD110` (error): Observe result of async calls
- `VSTHRD114` (error): Avoid returning null Task

**Disabled Rules:**
- `VSTHRD111` (none): Use ConfigureAwait - disabled in favor of MA0004
- `VSTHRD200` (none): Use "Async" suffix - disabled per team preference

**Configuration:** `.vsthreading.globalconfig`

**Documentation:** https://microsoft.github.io/vs-threading/analyzers/

### 4. ErrorProne.NET.CoreAnalyzers

**NuGet:** https://www.nuget.org/packages/ErrorProne.NET.CoreAnalyzers  
**Repository:** https://github.com/SergeyTeplyakov/ErrorProne.NET  
**Version:** 0.1.2  
**Rules:** ~30 rules (EPC*, ERP*)  
**Purpose:** Correctness-focused analysis for subtle bugs

**Why Added:**
- Focus on correctness issues (struct usage, equality, threading, async anti-patterns)
- Catches subtle bugs not detected by other analyzers
- Low overlap with existing analyzers
- Actively maintained

**Key Rules:**
- `EPC12` (warning): Possible loss of information when capturing loop variables
- `EPC17` (error): Avoid async lambda for void delegate
- `EPC23` (error): Nested Task.Result calls may cause deadlock
- `ERP022` (error): Exit point swallows an unobserved exception
- `ERP023` (error): Possible multiple enumeration of IEnumerable
- `EPC31` (error): Do not return null for Task-like types
- `EPC35` (error): Avoid blocking calls in async methods

**Disabled Rules:**
- `EPC15` (none): Use ConfigureAwait(false) - disabled in favor of MA0004

**Configuration:** `.errorprone.globalconfig`

**Documentation:** https://github.com/SergeyTeplyakov/ErrorProne.NET

### 5. Microsoft.CodeAnalysis.BannedApiAnalyzers

**NuGet:** https://www.nuget.org/packages/Microsoft.CodeAnalysis.BannedApiAnalyzers  
**Purpose:** Prevent usage of specific APIs via BannedSymbols.txt

This analyzer allows the team to ban specific APIs that should not be used in the codebase.

**Configuration:** `BannedSymbols.txt` files in projects

## Configuration Strategy

### ConfigureAwait Rule Consolidation

Three analyzers provide ConfigureAwait warnings. To avoid requiring multiple suppressions for the same issue, only **MA0004** is enabled:

- `MA0004` (Meziantou) - **WARNING** ✅ Primary rule
- `VSTHRD111` (VS Threading) - **NONE** (disabled)
- `EPC15` (ErrorProne.NET) - **NONE** (disabled)

**Rationale:** Developers only need to address one warning per missing ConfigureAwait instead of three duplicate warnings.

### Severity Levels

Analyzers use different severity levels based on the impact of violations:

- **Error:** Build fails - used for critical issues (security, correctness, deadlocks)
- **Warning:** Build succeeds but shows warnings - used for important best practices
- **Suggestion:** IDE hint only - used for style preferences
- **None:** Rule disabled - used for rules with high false positives or not applicable

### Configuration Files

- **Root Level:**
  - `.meziantou.globalconfig` - Meziantou.Analyzer rules
  - `.vsthreading.globalconfig` - VS Threading Analyzer rules
  - `.errorprone.globalconfig` - ErrorProne.NET rules
  - `.editorconfig` - General editor and IDE* rules

- **Sample Projects:** Inherit root configuration, demonstrating production-quality patterns

- **Test Projects:** 
  - `.meziantou.globalconfig` - MA0004 downgraded to suggestion (tests can be more pragmatic)
  - Additional test-specific overrides as needed

## Overlap Analysis

| Category | .NET Analyzers | Meziantou | VS Threading | ErrorProne.NET | Primary Analyzer |
|----------|---------------|-----------|--------------|----------------|------------------|
| Security | ✓ Comprehensive | Limited | - | - | .NET Analyzers |
| Performance | ✓ Basic | ✓ Comprehensive | - | Limited | Meziantou |
| Async naming | ✓ Basic | ✓ | ✓ (disabled) | - | Meziantou |
| General async patterns | ✓ Basic | ✓ Comprehensive | ✓ Complementary | ✓ Anti-patterns | Meziantou + VS Threading |
| Threading/deadlocks | Limited | Limited | ✓ **Specialized** | ✓ Limited | VS Threading |
| Correctness (equality, structs) | ✓ Basic | Limited | - | ✓ **Core focus** | ErrorProne.NET |
| ConfigureAwait | ✓ | ✓ **Primary** | ✓ (disabled) | ✓ (disabled) | Meziantou (MA0004) |

**Total Coverage:** ~545 rules with minimal duplication

**Result:** Each analyzer brings unique value with complementary focus areas. Overlapping rules are strategically disabled to avoid duplicate warnings.

## Analyzers Considered But Not Included

### Roslynator.Analyzers
**Reason for Exclusion:** High overlap with Meziantou.Analyzer (200+ duplicate rules), would create excessive noise

### AsyncFixer
**Reason for Exclusion:** Redundant with Meziantou.Analyzer's comprehensive async rules (MA0042, MA0045, MA0079, MA0080)

### SonarAnalyzer.CSharp
**Reason for Exclusion:** Better suited for organizations using full SonarQube ecosystem, significant overlap (470 rules), would create excessive noise when combined with existing analyzers

### IDisposableAnalyzers
**Reason for Exclusion:** No longer actively maintained (last major update ~2 years ago)

## Migration and Future Work

### VSTHRD002 Adoption Plan

VSTHRD002 (Avoid synchronous waits) is configured as a warning in
`.vsthreading.globalconfig`. The Visual Studio threading analyzer package remains
opt-in because Ark.Tools does not use Visual Studio threading or Joinable Task
Factory APIs; projects that enable `EnableArkToolsVisualStudioThreading=true`
will receive this diagnostic. A comprehensive migration plan exists for the
legacy sync-over-async patterns in the codebase (50+ locations):

**See:** `docs/todo/vsthrd002-reenable.md` for detailed 4-phase migration strategy including:
- Phase 1: Obsolete sync methods in CQRS handler interfaces (Application layer)
- Phase 2: Evaluate sync methods in processor interfaces (Infrastructure layer)
- Phase 3: Implement safe waiting patterns where sync methods must be retained
- Phase 4: Complete the migration and enable the analyzer where required

## Maintaining This Configuration

### Adding New Rules

When considering new analyzer rules or packages:

1. **Check for overlap:** Review existing analyzer coverage using comparison documentation
2. **Evaluate maintenance:** Ensure active development with recent updates
3. **Assess false positives:** Test on a subset of code to gauge noise level
4. **Document decision:** Update this file with rationale

### Adjusting Severity

To change rule severity:

1. Edit appropriate `.globalconfig` file (`.meziantou.globalconfig`, `.vsthreading.globalconfig`, or `.errorprone.globalconfig`)
2. Use standard EditorConfig syntax: `dotnet_diagnostic.<RULE_ID>.severity = <error|warning|suggestion|none>`
3. Document reason in comments if disabling default behavior
4. Consider impact on CI/CD builds (TreatWarningsAsErrors=true)

### Suppressing Individual Violations

For legitimate cases where a rule doesn't apply:

```csharp
#pragma warning disable RULE_ID // Reason why suppression is needed
// Code that violates the rule
#pragma warning restore RULE_ID
```

Always include a comment explaining why the suppression is necessary.

## References

- [Meziantou.Analyzer Documentation](https://github.com/meziantou/Meziantou.Analyzer)
- [Meziantou.Analyzer Comparison with Other Analyzers](https://github.com/meziantou/Meziantou.Analyzer/blob/main/docs/comparison-with-other-analyzers.md)
- [Microsoft VS Threading Analyzers](https://microsoft.github.io/vs-threading/analyzers/)
- [ErrorProne.NET GitHub](https://github.com/SergeyTeplyakov/ErrorProne.NET)
- [.NET Code Analysis Overview](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/overview)
- [EditorConfig for .NET](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/configuration-files)
