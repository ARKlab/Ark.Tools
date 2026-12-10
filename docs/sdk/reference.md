# Ark.Tools SDK capability reference

The Ark.Tools SDK is an additional MSBuild SDK for .NET 8 and .NET 10
solutions. It applies the repository's build, analyzer, packaging, content,
and Microsoft Testing Platform (MTP) defaults without selecting a target
framework or test framework.

## Quick start

Pin the SDK once in `global.json`:

```json
{
  "sdk": {
    "version": "10.0.400",
    "rollForward": "latestFeature"
  },
  "msbuild-sdks": {
    "Ark.Tools.Sdk": "6.6.6"
  },
  "test": {
    "runner": "Microsoft.Testing.Platform"
  }
}
```

Add it alongside the primary project SDK:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <Sdk Name="Ark.Tools.Sdk" />
</Project>
```

The SDK injects the matching `Ark.Tools.Build` package as a private reference.
A packed library therefore does not list `Ark.Tools.Build` as a dependency and
does not impose the build policy on its NuGet consumers, and a project that
references it without the SDK does not receive the policy either. Add the SDK
to every project. Set `EnableArkToolsBuildTransitive=true` to make the
reference public, so its build assets flow to downstream projects and package
consumers. SDK-only package references and test behavior never flow.

Set `EnableArkToolsBuild=false` before SDK props are evaluated to disable the
entire profile. Individual capabilities can be disabled with the switches in
the tables below. Defaults are set only when the consumer has not supplied a
value unless stated otherwise.

## Capability overview

| Capability | Applies to | Main controls |
| --- | --- | --- |
| Build safety | C# and SQL projects | Nullable, implicit usings, warning policy, strict features, XML docs, SQL analysis |
| Analyzer configuration | Non-SQL C# projects | Packaged editorconfig/globalconfig files and banned symbols |
| Restore and audit | SDK-enabled projects | Lock files, locked CI restore, serialized globals, NuGet Audit |
| Tooling packages | SDK-enabled projects | Polyfill, SBOM, analyzers, and private exact versions |
| Packaging | Packable non-test projects | Package validation, symbols, `.snupkg` symbols |
| Test execution | Detected test projects | MTP extensions, executable output, empty-run protection, test diagnostics |
| Content | Test and application projects | `appsettings*.json`, `reqnroll*.json`, and `testconfig.json` output/publish metadata. They copy to the output with `IfDifferent` (MSBuild 17.13+): only when the source and the output copy differ, so no-op builds stay up to date. |
| IDE and source control | Supported .NET SDK projects | Visual Studio acceleration and the Copilot SourceLink workaround |

The focused references are the [MTP profile](mtp.md) and the adoption guidance
in this document.

## Property reference

The following tables describe every non-private property set or consumed by
the packed SDK/build assets. “Early” means SDK props evaluation, before the
project body; “Build props” means the transitive package props import; “targets”
means the late target/item evaluation. A consumer can override a default
directly unless the table says that a switch controls the capability.

### Profile and build properties

| Property | Default or condition | Evaluation | Direct override |
| --- | --- | --- | --- |
| `EnableArkToolsBuild` | Enabled unless `false` | Early and package imports | Set `false` before SDK/NuGet props |
| `EnableArkToolsBuildTransitive` | Disabled unless `true`; makes the `Ark.Tools.Build` reference public | Package injection | Set `true` |
| `ArkToolsBuildImported` | `true` once; import guard | Build props | Do not override |
| `ArkToolsBuildImportCount` | `1` on the first import | Build props | Do not override |
| `TreatWarningsAsErrors` | `true` when empty | Build props | Set a value in the project |
| `MSBuildTreatWarningsAsErrors` | `true` when empty | Build props | Set a value in the project |
| `Nullable` | `enable` when empty for non-SQL C# | Build props | Set a value in the project |
| `ImplicitUsings` | `enable` when empty for non-SQL C# | Build props | Set `disable` or another value |
| `GenerateDocumentationFile` | `true` when empty for non-SQL C# | Build props | Set `false` or another value |
| `Features` | `strict` when empty for non-SQL C# | Build props | Set a value in the project |
| `ReportAnalyzer` | `true` when empty for non-SQL C# | Build props | Set `false` or another value |
| `EnforceCodeStyleInBuild` | `true` when empty for non-SQL C# | Build props | Set `false` or another value |
| `TreatTSqlWarningsAsErrors` | `true` when empty and `UsingMicrosoftBuildSqlSdk=true` | Build props | Set `false` or another value |
| `RunSqlCodeAnalysis` | `true` when empty and `UsingMicrosoftBuildSqlSdk=true` | Build props | Set `false` or another value |
| `EnableArkToolsCodingStyle` | Enabled unless `false` | Build props | Set `false` |
| `EnableArkToolsNetAnalyzers` | Enabled unless `false` | Build props | Set `false` |
| `EnableArkToolsMeziantouAnalyzer` | Enabled unless `false` | Build props and SDK restore | Set `false` |
| `EnableArkToolsErrorProne` | Enabled unless `false` | Build props and SDK restore | Set `false` |
| `EnableReferenceTrimmer` | `true` when empty; installs ReferenceTrimmer for non-SQL C# projects unless `false` | Early and SDK restore | Set `false` before or in the project |
| `ReferenceTrimmerUseSymbolAnalysis` | `true` when empty | Early | Set `false` before or in the project |
| `EnableArkToolsVisualStudioThreading` | Disabled unless `true` | Build props and SDK restore | Set `true` |
| `EnableArkToolsIdentityModelConfiguration` | Enabled unless `false` | Build props | Set `false` |
| `EnableArkToolsCoreConfiguration` | Enabled unless `false` | Build props | Set `false` |
| `EnableArkToolsCompliance` | Disabled by default while the analyzer is beta | Build targets and analyzer options | Set `true` to opt into compliance analysis/configuration |
| `ArkComplianceMode` | `Off`, or `Enforce` when `EnableArkToolsCompliance=true` | Build targets | Internal derived state used to validate the opt-in invariant; use `EnableArkToolsCompliance`, not a separate mode override |
| `EnableArkToolsBannedApi` | Enabled unless `false` | Build targets and SDK restore | Set `false` |
| `EnableArkToolsSponsorLinkRemoval` | Enabled unless `false` | Before `CoreCompile` | Set `false` |
| `EnableArkToolsGlobalUsings` | Enabled unless `false` when implicit usings are enabled | Build targets | Set `false` |
| `GitTagVersion` | Valid semantic version derived from CI tag variables | Targets | Set a value directly |

`ArkToolsBuildImported` and `ArkToolsBuildImportCount` are diagnostics for
duplicate-import detection, not consumer configuration points. The SDK
standard analyzer configuration is inert when its corresponding analyzer is
absent. Consumer `AdditionalFiles` and explicitly supplied global configuration files
are combined with, rather than replaced by, Ark.Tools assets.

Compliance policy includes `Ark.Tools.Compliance.globalconfig`, the canonical
lexicon and sink additional files, and test `.feature` files. Reference the
compliance package to supply its analyzers; configuration alone neither installs
them nor enables runtime log redaction. See the [rule table](../analyzers.md#compliance-policy)
for implemented coverage. Local `.editorconfig` diagnostic severities override
the packaged policy. `ARKPII001` stays a warning even with
`TreatWarningsAsErrors=true`; other warning policy is unchanged.

### Restore, compiler, and packaging properties

| Property | Default or condition | Evaluation | Direct override |
| --- | --- | --- | --- |
| `ContinuousIntegrationBuild` | `true` when a supported CI environment is detected and the value is empty | Early | Set a value directly |
| `RestorePackagesWithLockFile` | `true` when empty | Early | Set `false` |
| `RestoreSerializeGlobalProperties` | `true` when empty | Early | Set `false` |
| `RestoreLockedMode` | `true` when empty and `ContinuousIntegrationBuild=true` | Early | Set `false` |
| `RestoreUseStaticGraphEvaluation` | `false` when empty | Early | Set a value directly |
| `NuGetAudit` | `true` when empty | Early | Set `false` |
| `NuGetAuditMode` | `all` when empty | Early | Set `direct` or another supported value |
| `NuGetAuditLevel` | `low` when empty | Early | Set another supported level |
| `IsTestProject` | Explicit value first; otherwise `true` for names ending `.Tests` or `.UnitTests` | Early | Set `true` or `false` |
| `AnalysisLevel` | `latest-all` when empty for non-SQL C# | Early | Set a supported level |
| `LangVersion` | `14.0` when empty for non-SQL C# | Early | Set a supported language version |
| `PublishRepositoryUrl` | `true` when empty | Early | Set `false` or another value |
| `PolyUseEmbeddedAttribute` | `true` when empty unless `EnableArkToolsPolyfill=false` | Early | Set a value or disable Polyfill |
| `AccelerateBuildsInVisualStudio` | `true` when empty for .NET, Web, and Razor primary SDKs | Early | Set a value directly |
| `EnablePackageValidation` | `true` when empty for packable non-test projects | Early | Set `false` or another value |
| `IncludeSymbols` | `true` when empty for packable non-test projects | Early | Set `false` or another value |
| `SymbolPackageFormat` | `snupkg` when empty for packable non-test projects | Early | Set another format |
| `GenerateSBOM` | `true` when empty for non-SQL C# unless `EnableArkToolsSbom=false` | Early | Set `false` or disable SBOM |
| `EnableSourceControlManagerQueries` | `false` when `COPILOT_AGENT_ACTION` is set | Early | Set `EnableArkToolsCopilotSandboxWorkaround=false` or a direct value |
| `EnableSourceLink` | `false` when `COPILOT_AGENT_ACTION` is set | Early | Set `EnableArkToolsCopilotSandboxWorkaround=false` or a direct value |
| `EnableArkToolsSbom` | Enabled unless `false` | Early package injection | Set `false` |
| `EnableArkToolsPolyfill` | Enabled unless `false` | Early package injection | Set `false` |
| `EnableArkToolsCopilotSandboxWorkaround` | Enabled unless `false` when the environment signal exists | Early | Set `false` |

`Ark.Tools.Sdk` owns the exact versions of its implicit package references.
Consumers using Central Package Management must not add `PackageVersion`
entries for those implicit packages.

### Test and content properties

| Property | Default or condition | Evaluation | Direct override |
| --- | --- | --- | --- |
| `IsPackable` | `false` for test projects | Test targets | Set a value directly |
| `WarnOnPackingNonPackableProject` | `false` for test projects | Test targets | Set a value directly |
| `OutputType` | `Exe` when empty for test projects | SDK/test targets | Set a value directly |
| `TestingPlatformDotnetTestSupport` | `true` when empty for test projects | Early | Set a value directly |
| `ExcludeByAttribute` | `Obsolete,GeneratedCodeAttribute` for test projects | Test targets | Set a value directly |
| `MinimumExpectedTests` | `1` when empty and default test settings are enabled | Test targets | Set `0` to suppress the argument or another value |
| `TestingPlatformCommandLineArguments` | Composed from enabled MTP options when empty | Test targets | Supply the complete argument string |
| `OptimizeTestRun` | Analyzer suppression is enabled unless `false` | Before `_MTPBuild` | Set `false` |
| `EnableArkToolsMtpTestProfile` | Enabled unless `false` for test projects | Test targets and SDK restore | Set `false` |
| `EnableArkToolsDefaultTestSettings` | Enabled unless `false` | Test targets | Set `false` |
| `EnableArkToolsMtpCrashDump` | Enabled unless `false` | SDK restore and test arguments | Set `false` |
| `EnableArkToolsMtpCodeCoverage` | Enabled unless `false`; command argument only on CI | SDK restore and test arguments | Set `false` |
| `EnableArkToolsMtpHangDump` | Enabled unless `false` | SDK restore and test arguments | Set `false` |
| `EnableArkToolsMtpHotReload` | Enabled unless `false` | SDK restore | Set `false` |
| `EnableArkToolsMtpRetry` | Enabled unless `false` | SDK restore | Set `false` |
| `EnableArkToolsMtpTrxReport` | Enabled unless `false` | SDK restore and test arguments | Set `false` |
| `EnableArkToolsMtpAzureDevOpsReport` | Enabled unless `false` | SDK restore | Set `false` |
| `EnableArkToolsReqnroll` | Enabled unless `false` for test projects | Early (code-behind defaults) and test targets | Set `false` |
| `ReqnrollUseIntermediateOutputPathForCodeBehind` | `true` when empty for test projects | Early | Set a value directly |
| `ReqnrollDeleteObsoleteCodeBehindFilesOnClean` | `true` when empty for test projects | Early | Set a value directly |
| `EnableArkToolsTestConfig` | Enabled unless `false` for test projects | Test targets | Set `false` |
| `EnableArkToolsAppSettings` | Enabled unless `false` | SDK targets | Set `false` |

The two Reqnroll code-behind defaults put the generated `*.feature.cs` files
under `obj/`. Reqnroll's package props set both properties to `false` when they
are empty, so where the SDK is added decides when the defaults apply:

| SDK placement | Test project named `*.Tests` or `*.UnitTests` | `IsTestProject` set only in the project file |
| --- | --- | --- |
| `<Sdk Name="Ark.Tools.Sdk" />` in `Directory.Build.props` | Defaults apply | Set both properties to `true` in the project file |
| `Sdk.props` imported in `Directory.Build.props` and `Sdk.targets` in `Directory.Build.targets` | Defaults apply | Defaults apply |
| `<Sdk Name="Ark.Tools.Sdk" />` in the project file | Set both properties to `true` | Set both properties to `true` |

`<Sdk>` in `Directory.Build.props` evaluates the SDK targets there too, before
the project file, so an `IsTestProject` value set only in the project file
comes too late for them. With split imports, the SDK targets use the final
`IsTestProject` and `EnableArkToolsReqnroll` values from the project file.
With `<Sdk>` in the project file, NuGet package props are evaluated before the
SDK props. Values set directly are always kept.

Test projects that built code-behind into the project folder need one
`dotnet clean`, which deletes the old files. Until then Reqnroll
reports them with a warning, which the SDK's `MSBuildTreatWarningsAsErrors`
default turns into a build error.

The default test command enables TRX, mini crash dumps, mini hang dumps with a
10-minute timeout, and `--minimum-expected-tests 1`. CI also enables
`--coverage` when code coverage is enabled. The pipeline must publish the
generated TRX, dump, and coverage artifacts.

## Package capabilities

`Ark.Tools.Sdk` injects these exact package references. All are private,
except `Ark.Tools.Build` when `EnableArkToolsBuildTransitive=true`:

| Package | Condition |
| --- | --- |
| `Ark.Tools.Build` | SDK enabled |
| `Microsoft.CodeAnalysis.BannedApiAnalyzers` | Non-SQL and enabled |
| `Meziantou.Analyzer` | Non-SQL and enabled |
| `Microsoft.VisualStudio.Threading.Analyzers` | Non-SQL and `EnableArkToolsVisualStudioThreading=true` |
| `ErrorProne.NET.CoreAnalyzers` | Non-SQL and enabled |
| `ReferenceTrimmer` | Non-SQL C# and `EnableReferenceTrimmer` enabled |
| `Microsoft.Sbom.Targets` | Non-SQL and SBOM enabled |
| `Polyfill` | Non-SQL and Polyfill enabled |
| `Microsoft.Testing.Extensions.CrashDump` | Test and enabled |
| `Microsoft.Testing.Extensions.CodeCoverage` | Test and enabled |
| `Microsoft.Testing.Extensions.HangDump` | Test and enabled |
| `Microsoft.Testing.Extensions.HotReload` | Test and enabled |
| `Microsoft.Testing.Extensions.Retry` | Test and enabled |
| `Microsoft.Testing.Extensions.TrxReport` | Test and enabled |
| `Microsoft.Testing.Extensions.AzureDevOpsReport` | Test and enabled |

CA rules come from the .NET SDK's built-in analyzers, so their version follows
the installed .NET SDK; `EnableArkToolsNetAnalyzers=false` only drops the Ark
configuration. When `Meziantou.Analyzer` is enabled, its
configuration turns off `CA1305`, `CA1310`, and `CA2016`, which duplicate the
enforced `MA0011`, `MA0074`, and `MA0040`.

The SDK intentionally does not add a test framework, assertion library,
Reqnroll adapter, `Microsoft.NET.Test.Sdk`, or VSTest compatibility bridge.
Those choices remain consumer-owned.

## Adoption and validation

1. Add the versionless SDK entry and MTP runner selection to `global.json`.
2. Add `<Sdk Name="Ark.Tools.Sdk" />` to each project that needs SDK-only
   behavior.
3. Remove Central Package Management entries for SDK-owned implicit packages.
4. Keep target frameworks, test frameworks, assertions, and project identity
   in consumer files.
5. Run restore once to create lock files, then use locked restore in CI.
6. Override a default directly in the project, or use the narrowest matching
   `EnableArkTools*` switch.

Build and test the solution with:

```bash
dotnet restore Ark.Tools.slnx
dotnet build Ark.Tools.slnx --no-restore
dotnet test Ark.Tools.slnx --no-build --minimum-expected-tests 1
```

The clean-consumer coverage is in
[`tests/Ark.Tools.Sdk.Tests/SdkPackageTests.cs`](../../tests/Ark.Tools.Sdk.Tests/SdkPackageTests.cs).
It validates package contents, evaluated properties/items, opt-outs, lock
files, analyzer behavior, and MTP execution. The package does not copy
configuration files into consumer repositories.
