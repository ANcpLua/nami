using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Nami.Collector.Storage;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Logs.V1;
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

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task UnhandledException_WhenTraceAndMetricExportsStall_StillDeliversCrashLog_UnderNativeAot()
    {
        const string NativeCrashProgram = """
                                          using System.Diagnostics;
                                          using System.Diagnostics.Metrics;

                                          var source = new ActivitySource("Fixture");
                                          var counter = new Meter("Fixture").CreateCounter<int>("crash.stall.count");
                                          using (source.StartActivity("work")) counter.Add(1);
                                          Console.WriteLine("started");
                                          throw new InvalidOperationException("boom while traces and metrics stall");
                                          """;

        await using var project = new FixtureProject("CrashStall");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", NativeCrashProgram)
            .PublishAsync(true, context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        var tracesHit = 0;
        var metricsHit = 0;
        var logBodies = new ConcurrentQueue<byte[]>();
        var builder = LoopbackHost.CreateBuilder();
        builder.WebHost.ConfigureKestrel(static kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1));
        var collector = builder.Build();
        collector.MapPost("/v1/traces", async http =>
        {
            Interlocked.Increment(ref tracesHit);
            await Task.Delay(Timeout.Infinite, http.RequestAborted);
        });
        collector.MapPost("/v1/metrics", async http =>
        {
            Interlocked.Increment(ref metricsHit);
            await Task.Delay(Timeout.Infinite, http.RequestAborted);
        });
        collector.MapPost("/v1/logs", async http =>
        {
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted);
            logBodies.Enqueue(body.ToArray());
        });
        await collector.StartAsync(context.CancellationToken);
        try
        {
            var start = new ProcessStartInfo(build.NativePath);
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Urls.First();
            var startedAt = Stopwatch.GetTimestamp();
            var run = await ChildProcess.RunAsync(start, "the stalling crash application", context.CancellationToken);
            var elapsed = Stopwatch.GetElapsedTime(startedAt);

            Assert.AreEqual(Aborted, run.ExitCode, run.Output + run.Error);
            Assert.Contains("started", run.Output);
            Assert.IsGreaterThan(0, Volatile.Read(ref tracesHit), "Expected trace export to reach the stalled collector.");
            Assert.IsGreaterThan(0, Volatile.Read(ref metricsHit), "Expected metric export to reach the stalled collector.");
            Assert.IsLessThan(TimeSpan.FromSeconds(20), elapsed, $"Crash flush should remain bounded by s_patience (took {elapsed}).");

            var records = logBodies
                .SelectMany(static body => ExportLogsServiceRequest.Parser.ParseFrom(body).ResourceLogs)
                .SelectMany(static resource => resource.ScopeLogs)
                .SelectMany(static scope => scope.LogRecords)
                .ToArray();
            var record = Assert.ContainsSingle(records, run.Output + run.Error);
            Assert.AreEqual("exception", record.EventName);
            Assert.AreEqual(SeverityNumber.Fatal, record.SeverityNumber);
            var attributes = record.Attributes.ToDictionary(static a => a.Key, static a => a.Value.StringValue);
            Assert.AreEqual("InvalidOperationException", attributes["exception.type"]);
            Assert.AreEqual("boom while traces and metrics stall", attributes["exception.message"]);
        }
        finally
        {
            await collector.StopAndDisposeAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    [Timeout(420_000, CooperativeCancellation = true)]
    public async Task ConcurrentFlushAndStop_WithSlowAndFailingExporters_DoesNotThrowUnhandledExceptions()
    {
        const string RaceProgram = """
                                   using System.Diagnostics;
                                   using System.Diagnostics.Metrics;
                                   using Microsoft.Extensions.Logging;
                                   using Nami.Instrumentation;

                                   var source = new ActivitySource("Fixture");
                                   var counter = new Meter("Fixture").CreateCounter<int>("race.count");
                                   using var loggerFactory = LoggerFactory.Create(static _ => { });
                                   using (source.StartActivity("work"))
                                   {
                                       counter.Add(1);
                                       loggerFactory.CreateLogger("Fixture").LogWarning("racing shutdown");
                                   }

                                   Console.WriteLine("started");
                                   switch (args[0])
                                   {
                                       case "stop-then-signal":
                                       {
                                           var stopTask = Task.Run(NamiInstrumentation.Stop);
                                           Thread.Sleep(50);
                                           using var kill = Process.Start("/bin/kill", ["-TERM", $"{Environment.ProcessId}"]);
                                           await stopTask;
                                           Thread.Sleep(500);
                                           break;
                                       }
                                       case "signal-then-stop":
                                       {
                                           using var kill = Process.Start("/bin/kill", ["-TERM", $"{Environment.ProcessId}"]);
                                           Thread.Sleep(50);
                                           NamiInstrumentation.Stop();
                                           Thread.Sleep(500);
                                           break;
                                       }
                                       case "parallel-stop":
                                       {
                                           using var barrier = new Barrier(8);
                                           var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
                                           {
                                               barrier.SignalAndWait();
                                               NamiInstrumentation.Stop();
                                           })).ToArray();
                                           foreach (var thread in threads) thread.Start();
                                           foreach (var thread in threads) thread.Join();
                                           break;
                                       }
                                   }
                                   """;

        await using var project = new FixtureProject("FlushStopRace");
        var build = await InstrumentationGeneratorTests.WithNamiPackage(project)
            .AddSource("Program.cs", RaceProgram)
            .BuildAsync(context.CancellationToken);
        Assert.AreEqual(0, build.ExitCode, build.Output + build.Error);

        // First: slow collector (250 ms per signal) so Stop() and SIGTERM Flush() overlap in flight.
        var slowRequests = new ConcurrentQueue<string>();
        var slowBuilder = LoopbackHost.CreateBuilder();
        slowBuilder.WebHost.ConfigureKestrel(static kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1));
        var slowCollector = slowBuilder.Build();
        slowCollector.MapPost("/{**path}", async http =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), http.RequestAborted);
            slowRequests.Enqueue(http.Request.Path);
        });
        await slowCollector.StartAsync(context.CancellationToken);
        try
        {
            foreach (var mode in new[] { "stop-then-signal", "signal-then-stop", "parallel-stop" })
            {
                slowRequests.Clear();
                var start = new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, mode]);
                start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = slowCollector.Urls.First();
                var run = await ChildProcess.RunAsync(start, $"race slow ({mode})", context.CancellationToken);
                Assert.IsTrue(run.ExitCode is 0 or 143, $"{mode} slow exit {run.ExitCode}: {run.Output}{run.Error}");
                Assert.Contains("started", run.Output, mode);
                Assert.DoesNotContain("Unhandled exception", run.Error, mode);
                Assert.DoesNotContain("ObjectDisposedException", run.Error, mode);
                Assert.IsNotEmpty(slowRequests, $"{mode}: expected buffered telemetry to reach the slow collector.");
            }
        }
        finally
        {
            await slowCollector.StopAndDisposeAsync(CancellationToken.None);
        }

        // Second: failing collector (HTTP 500) so exporter errors occur during concurrent Flush() and Stop().
        var failingBuilder = LoopbackHost.CreateBuilder();
        failingBuilder.WebHost.ConfigureKestrel(static kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, static http => http.Protocols = HttpProtocols.Http1));
        var failingCollector = failingBuilder.Build();
        failingCollector.MapPost("/{**path}", static http =>
        {
            http.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            return Task.CompletedTask;
        });
        await failingCollector.StartAsync(context.CancellationToken);
        try
        {
            foreach (var mode in new[] { "stop-then-signal", "signal-then-stop", "parallel-stop" })
            {
                var start = new ProcessStartInfo(ChildProcess.DotnetHost, [build.AssemblyPath, mode]);
                start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = failingCollector.Urls.First();
                var run = await ChildProcess.RunAsync(start, $"race failing ({mode})", context.CancellationToken);
                Assert.IsTrue(run.ExitCode is 0 or 143, $"{mode} failing exit {run.ExitCode}: {run.Output}{run.Error}");
                Assert.Contains("started", run.Output, mode);
                Assert.DoesNotContain("Unhandled exception", run.Error, mode);
                Assert.DoesNotContain("ObjectDisposedException", run.Error, mode);
            }
        }
        finally
        {
            await failingCollector.StopAndDisposeAsync(CancellationToken.None);
        }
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
