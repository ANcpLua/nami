# Instrumentation marker and generator path

Requirements I1 to I7 rest on one compiler fact, which the interceptor probe checks on every gate run.

## Compiler facts

| Fact | Value | Where it comes from |
| --- | --- | --- |
| Roslyn the generator is built against | `Microsoft.CodeAnalysis.CSharp` 5.12.0, `netstandard2.0` | `RoslynVersion` in `Version.props` |
| Compiler that loads the generator and binds its interceptors | 5.12.0-1.26569.104, in .NET SDK 11.0.101 | `global.json`; `sdk/11.0.101/Roslyn/bincore` |
| Interceptable location | version 1: an opaque `data` string from `GetInterceptableLocation` | `InterceptableLocation.Version` |
| Consumer setting | `InterceptorsNamespaces` names the namespace of the generated interceptors | MSBuild passes it to the compiler as a feature |

A generator built against the pinned package emits `[InterceptsLocation(version, data)]`, and the compiler of
the SDK, the same Roslyn release since 9 Dec, binds it: the intercepted call runs the generated method in a
NativeAOT publish.
In a one-off probe on 22 Nov, leaving the namespace out of `InterceptorsNamespaces` gave error CS9137; no test
checks that case yet.

[InterceptorProbeTests](../../tests/Nami.IntegrationTests/Compilation/InterceptorProbeTests.cs) holds the check.
`InterceptorProbe_SdkCompiler_BindsAndRunsUnderNativeAot` publishes a consumer with the SDK and runs the native
binary. Until 15 Dec a second test bound the interceptor with a compiler inside the test process and compared the
Roslyn version the probe generator references with the pin; no test makes that comparison now, and the probe's
project file names the pinned package. The [probe generator](../../tests/Nami.IntegrationTests/Fixtures/InterceptorProbe/InterceptorProbeGenerator.cs)
is a test fixture, not the product generator. After a change of the SDK or of `RoslynVersion`, this test
is the evidence that the path still holds.

## What the probe does not show

The probe intercepts one static call. Marker resolution, the stable-only policy, the wrappers and the manifest
(I1 to I7) are not implemented; [requirement evidence](requirement-evidence.md) lists what each still needs.
