# Nami.Instrumentation

Automatic compile-time OpenTelemetry instrumentation for .NET 11 applications reporting to [nami](https://github.com/ANcpLua/nami), compatible with NativeAOT.

## Usage

Add one package reference and write no telemetry setup code:

```xml
<ItemGroup>
  <PackageReference Include="Nami.Instrumentation" Version="0.1.0" />
</ItemGroup>
```

The package bundles the runtime library (`Nami.Instrumentation`), the Roslyn source generator and analyzer (`Nami.Instrumentation.Generators`), and the MSBuild `buildTransitive` targets that enable the generated interceptor namespace and expose `NamiExport`, `IsTestProject`, and `IsTestingPlatformApplication`.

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

What the build reports of `NAMI001`, `NAMI002` and `NAMI005` in the application project travels with nami's export, so an agent that reads nami remotely sees it without the build output. After the compile, the package's targets read the NAMI diagnostics from the compiler's error log (`ErrorLog`: the project's own, or `$(IntermediateOutputPath)nami.sarif` that the targets ask for when the project names none), leaving out suppressed ones, and pass them to the application as runtime settings (the count, and the entries when there are any): under the JIT they land in `runtimeconfig.json`, and under NativeAOT they are compiled into the binary. The export puts them on its resource as `nami.build.diagnostic.count` (the total, `0` when there are none) and `nami.build.diagnostics` (at most 10 entries of at most 512 characters, as the compiler prints them, with the file as the project's `Compile` item names it, else relative to the project directory, or its name alone outside the project), beside `telemetry.distro.name` (`Nami.Instrumentation`) and `telemetry.distro.version`. The targets run where nami's export can start: in a build that is not a design-time build, of an executable, with `NamiExport` not `false`, and in a test project only with `NamiExport=true`; where the export then does not start (`NAMI003`, or a build tool that loads the application), nothing is sent. A build without nami's analyzer, as Roslyn's `_ComputeSkipAnalyzers` decides it (`RunAnalyzers=false`, `RunAnalyzersDuringBuild=false` with `RunAnalyzers` unset, and Visual Studio's implicitly triggered builds unless `OptimizeImplicitlyTriggeredBuild` or `TreatWarningsAsErrors` keep the analyzers), sends no count rather than a `0` nobody checked, and `dotnet publish --no-build` takes the report from the build's log. Diagnostics of the solution's other projects stay in their own build output.

Design, measured library behavior and known limits: [docs/specs/instrumentation.md](https://github.com/ANcpLua/nami/blob/main/docs/specs/instrumentation.md).
