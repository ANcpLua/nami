using System.Text.Json;
using System.Text.Json.Nodes;
using Nami.Collector.Storage;
using Nami.Tools;
using OpenTelemetry.Proto.Logs.V1;

namespace Nami.IntegrationTests.Compilation;

/// <summary>
///     An application that ends with an exception nobody handled leaves evidence in nami (docs/specs/instrumentation.md):
///     besides what it reported before, one log record named exception, the record <c>errors_recent</c> counts, even
///     when no instrumented library recorded the failure.
/// </summary>
[TestClass]
[TestCategory("Compiler")]
public sealed class InstrumentationCrashTests(TestContext context)
{
    /// <summary>128 + SIGABRT: the runtime aborts the process after an unhandled exception.</summary>
    private const int Aborted = 134;

    private const string CrashProgram = """
                                        using System.Diagnostics;
                                        using System.Diagnostics.Metrics;
                                        using System.Reflection.Emit;

                                        var source = new ActivitySource("Fixture");
                                        var counter = new Meter("Fixture").CreateCounter<int>("crash.fixture.count");
                                        using (source.StartActivity("work")) counter.Add(1);
                                        Console.WriteLine("started");
                                        switch (args[0])
                                        {
                                            case "crash":
                                                throw new InvalidOperationException("boom from unhandled crash");
                                            case "broken-message":
                                                throw new BrokenMessageException();
                                            case "not-an-exception":
                                                // C# throws only exceptions; IL throws any object, which the runtime hands on as it is
                                                // or wrapped.
                                                var method = new DynamicMethod("ThrowAString", null, null);
                                                var il = method.GetILGenerator();
                                                il.Emit(OpCodes.Ldstr, "a string nobody caught");
                                                il.Emit(OpCodes.Throw);
                                                ((Action)method.CreateDelegate(typeof(Action)))();
                                                break;
                                        }

                                        sealed class BrokenMessageException : Exception
                                        {
                                            public override string Message => throw new InvalidOperationException("broken Message getter");
                                        }
                                        """;

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task UnhandledException_ArrivesAsAnExceptionLogRecord_ThatErrorsRecentCounts()
    {
        await using var project = new FixtureProject("Crash");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", CrashProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using (var collector = await OtlpCollector.StartAsync(context.CancellationToken))
        {
            var run = await CrashAsync(build.AssemblyPath, "crash", collector.Endpoint);

            // Flush still ships what the application reported before it ended.
            Assert.IsNotEmpty(collector.Bodies("/v1/traces"), run.Output + run.Error);
            var record = Assert.ContainsSingle(collector.LogRecords(), run.Output + run.Error);
            Assert.AreEqual("exception", record.EventName);
            Assert.AreEqual(SeverityNumber.Fatal, record.SeverityNumber);
            var attributes = record.Attributes.ToDictionary(static a => a.Key, static a => a.Value.StringValue);
            // OpenTelemetry.Logs 1.22.0 exports exception.type from Exception.GetType().Name.
            Assert.AreEqual("InvalidOperationException", attributes["exception.type"]);
            Assert.AreEqual("boom from unhandled crash", attributes["exception.message"]);
            Assert.Contains("InvalidOperationException: boom from unhandled crash", attributes["exception.stacktrace"]);
            context.WriteLine(string.Join(Environment.NewLine,
                [$"event_name={record.EventName} severity={record.SeverityNumber} body={record.Body.StringValue}",
                 .. attributes.Select(static a => $"  {a.Key}={a.Value.Split('\n')[0]}")]));
        }

        var path = Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("No test directory"),
            "crash.duckdb");
        await using var host = await CollectorHost.StartAsync(path, context.CancellationToken);
        await CrashAsync(build.AssemblyPath, "crash", host.HttpEndpoint.ToString());
        // A read waits until the accepted exports are committed.
        _ = await host.Store.ReadSnapshotAsync("default", ct: context.CancellationToken);

        using var input = JsonDocument.Parse(new JsonObject().ToJsonString());
        var answer = await new NamiToolService(host.Store)
            .InvokeAsync("errors_recent", input.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        context.WriteLine(answer.Content.GetRawText());
        var group = Assert.ContainsSingle(answer.Content.GetProperty("groups").EnumerateArray().ToArray());
        Assert.AreEqual("log_event", group.GetProperty("source").GetString());
        Assert.AreEqual("InvalidOperationException", group.GetProperty("error_type").GetString());
        Assert.AreEqual(1, group.GetProperty("count").GetInt64());
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task UnhandledException_WithoutLogsExport_StillFlushesTracesAndMetrics()
    {
        await using var project = new FixtureProject("CrashNoLogs");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", CrashProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await CrashAsync(build.AssemblyPath, "crash", collector.Endpoint, ("OTEL_LOGS_EXPORTER", "none"));

        Assert.IsNotEmpty(collector.Bodies("/v1/traces"), run.Output + run.Error);
        var counterMetric = Assert.ContainsSingle(collector.Metrics()
            .SelectMany(static resource => resource.ScopeMetrics)
            .SelectMany(static scope => scope.Metrics)
            .Where(static metric => metric.Name == "crash.fixture.count")
            .ToArray());
        Assert.AreEqual(1L, counterMetric.Sum.DataPoints.Sum(static point => point.AsInt));
        Assert.IsEmpty(collector.LogRecords(), "OTEL_LOGS_EXPORTER=none turns the logs off, the crash record with them.");
        // The runtime still reports the crash, and nami adds nothing to standard error while the application ends.
        Assert.Contains("Unhandled exception. System.InvalidOperationException: boom from unhandled crash", run.Error);
        Assert.DoesNotContain("nami could not", run.Error);
        Assert.DoesNotContain("nami exports no telemetry", run.Error);
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task UnhandledNonException_ArrivesAsAnExceptionLogRecord_WithoutExceptionAttributes()
    {
        await using var project = new FixtureProject("CrashObject");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", CrashProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await CrashAsync(build.AssemblyPath, "not-an-exception", collector.Endpoint);

        var record = Assert.ContainsSingle(collector.LogRecords(), run.Output + run.Error);
        Assert.AreEqual("exception", record.EventName);
        var attributes = record.Attributes.ToDictionary(static a => a.Key, static a => a.Value.StringValue);
        context.WriteLine(string.Join(Environment.NewLine,
            [$"event_name={record.EventName} severity={record.SeverityNumber} body={record.Body.StringValue}",
             .. attributes.Select(static a => $"  {a.Key}={a.Value.Split('\n')[0]}")]));
        Assert.Contains("a string nobody caught", record.Body.StringValue + string.Concat(attributes.Values));
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task UnhandledException_WithThrowingMessage_FallsBackToTypeOnlyExceptionRecord()
    {
        await using var project = new FixtureProject("CrashBrokenMessage");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", CrashProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        await using var collector = await OtlpCollector.StartAsync(context.CancellationToken);
        var run = await CrashAsync(build.AssemblyPath, "broken-message", collector.Endpoint);

        Assert.IsNotEmpty(collector.Bodies("/v1/traces"), run.Output + run.Error);
        var record = Assert.ContainsSingle(collector.LogRecords(), run.Output + run.Error);
        Assert.AreEqual("exception", record.EventName);
        Assert.AreEqual(SeverityNumber.Fatal, record.SeverityNumber);
        Assert.Contains("BrokenMessageException", record.Body.StringValue);
    }

    private async Task<(int ExitCode, string Output, string Error)> CrashAsync(string assembly, string mode,
        string endpoint, params (string Name, string Value)[] settings)
    {
        var start = new ProcessStartInfo(ChildProcess.DotnetHost, [assembly, mode]);
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        foreach (var (name, value) in settings) start.Environment[name] = value;
        var run = await ChildProcess.RunAsync(start, $"the application ({mode})", context.CancellationToken);
        Assert.AreEqual(Aborted, run.ExitCode, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        return run;
    }
}
