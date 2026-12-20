using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class P1HardeningTests(TestContext context)
{
    private const string SyntheticToken = "gh" + "p_" + "SYNTHETICsyntheticSYNTHETIC0123456789";

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ToolAnswerRedactor_OversizedBytesAttribute_OmitsWithoutCorruptingJsonContract()
    {
        var path = DatabasePath("p1-bytes-redactor.duckdb");
        await using var store = new DuckDbStore(path, timeProvider: new FakeTimeProvider(TestData.s_now));
        var time = TestData.Nanos(TestData.s_now.AddMinutes(-5));
        var traceId = 77.ToString("x32", CultureInfo.InvariantCulture);

        // Base64 begins with an AWS-key-like prefix ("AKIA" + 16 uppercase chars) while decoded binary bytes hold
        // no credential: proves ToolAnswerRedactor keeps small AttributeBytesValue atomic without recursing into base64.
        var smallBase64 = "AKIAABCDEFGHIJKLMNOP" + new string('A', 324);
        var smallBytes = Convert.FromBase64String(smallBase64);
        var normalizedSmallBase64 = Convert.ToBase64String(smallBytes);
        Assert.IsLessThanOrEqualTo(ToolAnswerRedactor.MaxAnswerValueUtf8Bytes, normalizedSmallBase64.Length);

        var largeBytes = new byte[4096];
        Array.Fill(largeBytes, (byte)0xAB);
        var largeBase64 = Convert.ToBase64String(largeBytes);
        Assert.IsGreaterThan(ToolAnswerRedactor.MaxAnswerValueUtf8Bytes, largeBase64.Length);

        var secretBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("token=" + SyntheticToken));

        var attributes = new JsonObject
        {
            ["small_bytes"] = BytesNode(normalizedSmallBase64),
            ["large_bytes"] = BytesNode(largeBase64),
            ["secret_bytes"] = BytesNode(secretBase64),
            ["nested_kvlist"] = new JsonObject
            {
                ["type"] = "kvlist",
                ["values"] = new JsonObject
                {
                    ["big"] = BytesNode(largeBase64),
                    ["small"] = BytesNode(normalizedSmallBase64)
                }
            },
            ["nested_array"] = new JsonArray(BytesNode(largeBase64))
        };

        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                TraceId = traceId,
                SpanId = 77.ToString("x16", CultureInfo.InvariantCulture),
                Name = "bytes-span",
                Kind = 2,
                StartTimeUnixNano = time,
                EndTimeUnixNano = time + 1_000_000,
                DurationNs = 1_000_000,
                StatusCode = 1,
                ServiceName = "checkout",
                AttributesJson = attributes.ToJsonString(),
                ResourceJson = """{"service.name":"checkout"}"""
            }
        ]), context.CancellationToken);

        var tools = new NamiToolService(store);
        using var args = JsonDocument.Parse($$"""{"trace_id":"{{traceId}}"}""");
        var answer = await tools.InvokeAsync("traces_get", args.RootElement, ProjectScope.DefaultProjectId,
            context.CancellationToken);

        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        var span = Assert.ContainsSingle(answer.Content.GetProperty("trace").GetProperty("spans").EnumerateArray().ToArray());
        var returned = span.GetProperty("attributes").EnumerateArray()
            .ToDictionary(static a => a.GetProperty("key").GetString()!, static a => a.GetProperty("value"));

        Assert.AreEqual("bytes", returned["small_bytes"].GetProperty("kind").GetString());
        Assert.AreEqual(normalizedSmallBase64, returned["small_bytes"].GetProperty("base64").GetString());
        Assert.AreEqual("[bytes omitted in this answer: 4096 bytes stored]", returned["large_bytes"].GetString());
        Assert.AreEqual("[REDACTED]", returned["secret_bytes"].GetString());

        var nestedValues = returned["nested_kvlist"].GetProperty("values");
        Assert.AreEqual("[bytes omitted in this answer: 4096 bytes stored]", nestedValues.GetProperty("big").GetString());
        Assert.AreEqual(normalizedSmallBase64, nestedValues.GetProperty("small").GetProperty("base64").GetString());
        Assert.AreEqual("[bytes omitted in this answer: 4096 bytes stored]", returned["nested_array"][0].GetString());
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DataDirectoryLock_RejectsConcurrentSameDatabase_SameDirectoryWhenEnabled_AndSameTempDirectory()
    {
        var dir = Path.Combine(DatabasePath("lock-dir"), "data");
        var otherDir = Path.Combine(DatabasePath("lock-other"), "data");
        var tempDir = Path.Combine(DatabasePath("lock-temp"), "tmp");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(otherDir);

        var dbA = Path.Combine(dir, "a.duckdb");
        var dbB = Path.Combine(dir, "b.duckdb");
        var dbC = Path.Combine(otherDir, "c.duckdb");

        await using (var owner = new DuckDbStore(dbA, tempDirectory: tempDir, lockDataDirectory: true))
        {
            var sameDb = Assert.ThrowsExactly<IOException>(() => new DuckDbStore(dbA));
            Assert.Contains("Could not set lock on file", sameDb.Message);

            var sameDir = Assert.ThrowsExactly<IOException>(() => new DuckDbStore(dbB, lockDataDirectory: true));
            Assert.Contains("Could not set lock on file", sameDir.Message);

            var sameTemp = Assert.ThrowsExactly<IOException>(() => new DuckDbStore(dbC, tempDirectory: tempDir));
            Assert.Contains("Could not set lock on file", sameTemp.Message);

            Assert.AreEqual(0L, (await owner.GetStorageStatsAsync(ProjectScope.DefaultProjectId, context.CancellationToken)).SpanCount);
        }

        // After clean disposal, the locks are released and a fresh store opens cleanly.
        await using var reopened = new DuckDbStore(dbA, tempDirectory: tempDir, lockDataDirectory: true);
        Assert.AreEqual(0L, (await reopened.GetStorageStatsAsync(ProjectScope.DefaultProjectId, context.CancellationToken)).SpanCount);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DuckDbStore_MemoryLimit_RejectsInvalidSyntax_AndCapsOversizedLimitWithWarning()
    {
        var invalidPath = DatabasePath("invalid-mem.duckdb");
        Assert.ThrowsExactly<ArgumentException>(() => new DuckDbStore(invalidPath, memoryLimit: "invalid-size"));
        Assert.IsFalse(File.Exists(invalidPath), "An invalid memory limit must fail before creating the database file.");

        var cappedPath = DatabasePath("capped-mem.duckdb");
        using var loggerFactory = new CaptureLoggerFactory();
        await using var store = new DuckDbStore(cappedPath, memoryLimit: "999TB", loggerFactory: loggerFactory);

        var warning = Assert.ContainsSingle(loggerFactory.Entries.Where(static e => e.EventId.Id == 4108).ToArray());
        Assert.AreEqual(LogLevel.Warning, warning.Level);

        await using var con = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = cappedPath }.ConnectionString);
        con.Open();
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT current_setting('memory_limit')";
        var effective = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
        Assert.IsFalse(effective.Contains("TB", StringComparison.OrdinalIgnoreCase),
            $"Expected oversized 999TB limit to be capped, got '{effective}'.");
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task OtlpIngestGate_AggregateInFlightByteBudget_EnforcesBudgetAndPreserves413()
    {
        var now = TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2));
        var tinyPayload = CollectorHost.Encode(Signals.Traces, OtlpData.Traces(now, operation: "ok"));
        var mediumPayload = CollectorHost.Encode(Signals.Traces,
            OtlpData.Traces(now, attributes: new JsonArray(OtlpData.Attribute("pad", new string('m', 500)))));
        var heldPayload = CollectorHost.Encode(Signals.Traces,
            OtlpData.Traces(now, attributes: new JsonArray(OtlpData.Attribute("pad", new string('h', 700)))));

        var maxInFlight = heldPayload.Length + tinyPayload.Length + 64;
        var maxRequestWire = maxInFlight * 2;
        Assert.IsGreaterThan(maxInFlight, heldPayload.Length + mediumPayload.Length);

        await using var host = await CollectorHost.StartAsync(DatabasePath("ingest-byte-budget.duckdb"),
            context.CancellationToken, settings: new Dictionary<string, string?>
            {
                [IngestLimits.MaxConcurrentRequestsKey] = "4",
                [IngestLimits.MaxRequestWaitSecondsKey] = "0",
                [IngestLimits.MaxInFlightBytesKey] = maxInFlight.ToString(CultureInfo.InvariantCulture),
                [IngestLimits.MaxRequestWireBytesKey] = maxRequestWire.ToString(CultureInfo.InvariantCulture)
            });

        using var held = new HeldKnownLengthBody(heldPayload);
        held.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(OtlpMedia.Protobuf);
        var holding = TelemetryLifecycle.Http.PostAsync(new Uri(host.HttpEndpoint, "v1/" + Signals.Traces), held,
            context.CancellationToken);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (host.FreeIngestSlots == 4)
            {
                Assert.IsLessThan(TimeSpan.FromSeconds(60), deadline.Elapsed, "Held request never entered the gate.");
                Assert.IsFalse(holding.IsCompleted, "Held request completed before body release.");
                await Task.Delay(TimeSpan.FromMilliseconds(10), context.CancellationToken);
            }

            Assert.AreEqual(3, host.FreeIngestSlots);
            Assert.AreEqual(maxInFlight - heldPayload.Length, host.AvailableIngestBytes);

            // Medium request exceeds remaining byte budget even though 3 concurrency slots are still free -> 503.
            using (var blocked = await host.PostProtobufAsync(Signals.Traces, mediumPayload, context.CancellationToken))
            {
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
                Assert.AreEqual(TimeSpan.FromSeconds(OtlpIngestGate.RetryAfterSeconds), blocked.Headers.RetryAfter?.Delta);
            }

            // Tiny request fits inside the remaining byte budget and succeeds concurrently -> 200.
            using (var fitted = await host.PostProtobufAsync(Signals.Traces, tinyPayload, context.CancellationToken))
                Assert.AreEqual(HttpStatusCode.OK, fitted.StatusCode);

            // Single request exceeding MaxRequestWireBytes is refused permanently with 413, not retryable 503.
            var oversizedPayload = new byte[maxRequestWire + 256];
            using (var tooLarge = await host.PostProtobufAsync(Signals.Traces, oversizedPayload, context.CancellationToken))
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);

            held.Release();
            using (var first = await holding) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);

            while (host.FreeIngestSlots < 4 || host.AvailableIngestBytes < maxInFlight)
            {
                Assert.IsLessThan(TimeSpan.FromSeconds(60), deadline.Elapsed, "Held request never released its budget.");
                await Task.Delay(TimeSpan.FromMilliseconds(10), context.CancellationToken);
            }

            using var afterRelease = await host.PostProtobufAsync(Signals.Traces, mediumPayload, context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, afterRelease.StatusCode);
        }
        finally
        {
            held.Release();
        }
    }

    private static JsonObject BytesNode(string base64) => new() { ["type"] = "bytes", ["base64"] = base64 };

    private string DatabasePath(string file) =>
        Path.Combine(context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"), file);

    private sealed class HeldKnownLengthBody(byte[] payload) : HttpContent
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => _released.TrySetResult();

        protected override bool TryComputeLength(out long length)
        {
            length = payload.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            var half = payload.Length / 2;
            await stream.WriteAsync(payload.AsMemory(0, half), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(payload.AsMemory(half), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CaptureLoggerFactory : ILoggerFactory
    {
        private readonly List<(LogLevel Level, EventId EventId, string Message)> _entries = [];
        private readonly Lock _lock = new();

        internal IReadOnlyList<(LogLevel Level, EventId EventId, string Message)> Entries
        {
            get
            {
                lock (_lock) return [.. _entries];
            }
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

        public void Dispose()
        {
        }

        private void Record(LogLevel level, EventId eventId, string message)
        {
            lock (_lock) _entries.Add((level, eventId, message));
        }

        private sealed class CaptureLogger(CaptureLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Record(logLevel, eventId, formatter(state, exception));
        }
    }
}
