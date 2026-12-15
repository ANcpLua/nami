namespace Nami.IntegrationTests.Compilation;

/// <summary>
/// A generator built against the pinned Roslyn package emits <c>[InterceptsLocation]</c>; the compiler that
/// consumes it is the SDK's. The test fails when that compiler stops binding the interceptor.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InterceptorProbeTests(TestContext context)
{
    private const string InterceptorsNamespace = "Nami.IntegrationTests.InterceptorProbe.Generated";

    private const string ProbeSource = """
                                       public static class Probe
                                       {
                                           public static string Target() => "original";
                                       }

                                       public static class Caller
                                       {
                                           public static string Call() => Probe.Target();
                                       }
                                       """;

    private static string GeneratorPath =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", "InterceptorProbe", "InterceptorProbe.dll");

    [TestMethod]
    [Timeout(180_000, CooperativeCancellation = true)]
    public async Task InterceptorProbe_SdkCompiler_BindsAndRunsUnderNativeAot()
    {
        await using var project = new FixtureProject("InterceptedNative");
        project.WithProperty("InterceptorsNamespaces", InterceptorsNamespace)
            .AddAnalyzerReference(GeneratorPath)
            .AddSource("Probe.cs", ProbeSource)
            .AddSource("Program.cs", "Console.Write(Caller.Call());");

        var build = await project.PublishAsync(true, context.CancellationToken);

        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);
        var run = await ChildProcess.RunAsync(new ProcessStartInfo(build.NativePath), "the native interceptor probe",
            context.CancellationToken);
        Assert.AreEqual(0, run.ExitCode, run.Error);
        Assert.AreEqual("intercepted:original", run.Output);
    }
}
