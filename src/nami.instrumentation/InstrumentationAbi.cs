using System.Reflection;

[assembly: AssemblyMetadata(Nami.Instrumentation.InstrumentationAbi.MetadataKey, Nami.Instrumentation.InstrumentationAbi.Version)]

namespace Nami.Instrumentation;

/// <summary>
///     The contract version between nami's source generator and runtime library:
///     <c>NamiInstrumentation.Start</c>, <c>NamiInstrumentation.AddLogging</c>, <c>NamiInstrumentation.WithoutMetrics</c>, <c>IModelCallGate</c> and
///     <c>ReportedModelCall</c>.
///     Raise <see cref="Version" /> whenever generated code and the runtime library stop fitting each other.
/// </summary>
internal static class InstrumentationAbi
{
    internal const string MetadataKey = "Nami.Instrumentation.AbiVersion";
    internal const string Version = "3";
}
