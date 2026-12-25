# Nami.Instrumentation

Automatic compile-time OpenTelemetry instrumentation for .NET 11 applications reporting to [nami](https://github.com/ANcpLua/nami), compatible with NativeAOT.

## Usage

Add one package reference and write no telemetry setup code:

```xml
<ItemGroup>
  <PackageReference Include="Nami.Instrumentation" Version="0.1.0" />
</ItemGroup>
```

The package bundles the runtime library (`Nami.Instrumentation`), the Roslyn source generator and analyzer (`Nami.Instrumentation.Generators`), and the MSBuild `buildTransitive` targets that enable the generated interceptor namespace (when `Nami.Instrumentation.Generators` is active in `@(Analyzer)`) and expose `NamiExport`, `IsTestProject`, and `IsTestingPlatformApplication`.

Export settings follow the standard OpenTelemetry environment variables (`OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_HEADERS`, `OTEL_EXPORTER_OTLP_PROTOCOL`, `OTEL_SERVICE_NAME`, and their signal-specific variants). Without them, traces, metrics and logs go over OTLP/HTTP protobuf to `http://localhost:4318`; `OTEL_LOGS_EXPORTER=none` keeps the logs out.

The application's `ILogger` records are exported too, with their formatted message, structured state, scopes and the trace and span they were written in. The generator adds one logger provider where the application builds its loggers (`WebApplicationBuilder.Build`, `WebApplication.Create`, `HostApplicationBuilder.Build`, `IHostBuilder.Build`, `HostBuilder.Build`, the host builder's `RunConsoleAsync`, `Start` and `StartAsync`, `BuildServiceProvider`, `LoggerFactory.Create`), after its own logging setup, so its levels and filters decide what is sent. When the application already sends its logs through OpenTelemetry (`AddOpenTelemetry` on its logging, in this project or another), nami leaves them to it.

Where the application runs a `Microsoft.Agents.AI` agent (`RunAsync`, `RunStreamingAsync`, however the agent was made), the library's own `invoke_agent` span is switched on, through one shared `OpenTelemetryAgent` per provider; an agent that carries its own `UseOpenTelemetry` keeps it. That agent's restatement of the chat metrics stays out of the export, so tokens are counted once.

## MSBuild properties

- `NamiExport`: `true` forces nami's module-initializer export even in a test project, when the application configures OpenTelemetry itself, or when loaded by another entry assembly (such as a build-time tool); `false` disables nami's export. Leave unset for the default: starts in normal applications unless loaded under another entry assembly or the application configures OpenTelemetry itself (reported as `NAMI003`), and stays silent without `NAMI003` in test projects (`IsTestProject=true` or `IsTestingPlatformApplication=true`, covering classic test SDKs and native Microsoft.Testing.Platform 2.5.3 such as `MSTest.Sdk` 4.5.2, `MSTest` 4.5.3, and `xunit.v3.mtp-v2` 4.0.4 on .NET SDK 11.0.101, 2026-12-16).

## Diagnostics

- `NAMI001` (warning): a referenced library version has not been tried with nami.
- `NAMI002` (warning): a chat-client call shape nami does not report, or a `Microsoft.Agents.AI` agent run it cannot intercept (taken as a delegate, in an expression tree, or below C# 12).
- `NAMI003` (warning): the application sets up OpenTelemetry itself, so nami starts no second export.
- `NAMI004` (error): the generator and runtime library ABI versions do not match; stops the build and names both.
- `NAMI005` (warning): a logging setup nami cannot add its logger provider to: `new LoggerFactory(...)` or a subclass, a logging root taken as a delegate or written in an expression tree, and any logging root in a project below C# 12.

What the build reports of `NAMI001`, `NAMI002` and `NAMI005` travels with nami's export, so an agent that reads nami remotely sees it without the build output. The report covers the application project and the projects it references.

Reference the package in every project you want checked. A referenced project that is not checked is named as `unknown` in the report, never as clean. That is a project for which the build left no proof that nami's analyzer ran:

- It does not use the package, or excludes its analyzers.
- Analyzers were off, as Roslyn's `_ComputeSkipAnalyzers` decides it: `RunAnalyzers=false`, `RunAnalyzersDuringBuild=false` with `RunAnalyzers` unset, and Visual Studio's implicitly triggered builds unless `OptimizeImplicitlyTriggeredBuild` or `TreatWarningsAsErrors` keep the analyzers.
- The compiler could not load the analyzer (`CS9057`), or the analyzer threw (`AD0001`).
- It sets `ErrorLog` itself, outside its intermediate folder, or in the compiler's default SARIF 1.0 without a NAMI diagnostic in it. Set `ErrorLog` to a file in `$(IntermediateOutputPath)` with `,version=2.1`.
- It sets `NamiExport` to `false`, or is a test project without `NamiExport=true`.

`NAMI005` is looked for in executables only, so a library's `0` says nothing about a logger factory or host the library builds itself. NuGet packages, prebuilt assemblies, projects of the solution the application does not reference, and references with `ReferenceOutputAssembly="false"` are not in the report.

How it works:

- Every project to which none of the cases above applies keeps the compiler's error log in its intermediate folder, as `<project file>.nami.compiled.sarif` for the assembly there and `<project file>.nami.built.sarif` for the one in the output folder. The targets ask for the log (`ErrorLog`, SARIF 2.1) when the project names none.
- The application's build reads its own log and those of the projects it references, leaves out suppressed diagnostics, and passes the result to the application as runtime settings: under the JIT they land in `runtimeconfig.json`, and under NativeAOT they are compiled into the binary.
- The export puts them on its resource, beside `telemetry.distro.name` (`Nami.Instrumentation`) and `telemetry.distro.version`:
  - `nami.build.diagnostic.count`: the total over the checked projects, `0` when there are none.
  - `nami.build.diagnostics`: at most 10 entries of at most 512 characters, as the build prints them, such as `Program.cs(12,5): warning NAMI005: … [Shop.Api]`. The file is named as the project's `Compile` item names it, else relative to the project directory, or by its name alone outside the project.
  - `nami.build.project.count`: the number of projects, the application included.
  - `nami.build.projects`: at most 20 of them, such as `Shop.Api: 1` or `Shop.Legacy: unknown`.

The report is read where nami's export can start: in a build that compiles (no design-time build, no `SkipCompilerExecution`) or publishes, of an executable where `Nami.Instrumentation.Generators` is active in `@(Analyzer)`, with `NamiExport` not `false`, and in a test project only with `NamiExport=true`. Where the export then does not start (`NAMI003`, or a build tool that loads the application), nothing is sent. When no project is checked, no report is sent rather than a `0` nobody checked. `dotnet publish --no-build` takes the report from the build's logs.

Transitive `ProjectReference` behavior when a library references `Nami.Instrumentation` and an executable references only that library (measured on .NET SDK 11.0.101, 2026-12-25):

- Default `PrivateAssets` (omitted) and `PrivateAssets="none"`: across a `ProjectReference`, NuGet restore flows `buildTransitive/Nami.Instrumentation.targets` (via `.nuget.g.targets`, governed by `PrivateAssets`) while `ResolveLockFileAnalyzers` adds `Nami.Instrumentation.Generators` to `@(Analyzer)`. The executable therefore inherits telemetry export, interceptors, and build reports covering both projects. Set `<NamiExport>false</NamiExport>` in the executable to disable telemetry export, `NamiBuildDiagnostics`, and build-report runtime knobs. If a project strips `Nami.Instrumentation.Generators` from `@(Analyzer)` using a custom target running `AfterTargets="ResolveLockFileAnalyzers"` and `BeforeTargets="_NamiFindAnalyzer"` (or consumes a transitive package whose nuspec excludes analyzers while `buildTransitive` targets still apply), `_NamiFindAnalyzer` detects the analyzer's absence (`_NamiHasAnalyzer`) and downstream targets (`_NamiEnableInterceptors`, `_NamiDescribeBuildLog`, `_NamiReadBuildDiagnostics`) skip `InterceptorsNamespaces`, `NamiBuildDiagnostics`, and build-report runtime knobs.
- `PrivateAssets="all"`: complete isolation; neither the runtime library, analyzers, nor build targets flow to the executable.

Design, measured library behavior and known limits: [docs/specs/instrumentation.md](https://github.com/ANcpLua/nami/blob/main/docs/specs/instrumentation.md).
