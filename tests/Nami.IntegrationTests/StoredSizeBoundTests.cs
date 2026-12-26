using System.Buffers;
using System.Globalization;
using System.Net;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     nami receiver policy: what one export request comes to in the store, where every record holds its own copy of its
///     resource, scope and metric (<see cref="OtlpStoredSize" />), is at most <see cref="IngestLimits.MaxRequestStoredBytes" />.
///     On 2026-12-22 an export of 1.1 MB inside every other bound, a resource of 0.9 MB with 3,000 small log records,
///     held an engine for more than 50 seconds and drove a machine of 16 GB out of memory.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class StoredSizeBoundTests(TestContext context)
{
    private const int Records = 3_000;
    private const string Schema = "https://schemas.example/€€€€€€€€€€€€€€€€€€€€/1.0.0";
    private static readonly IngestLimits s_limits = new();

    /// <summary>
    ///     The export of that night, for each signal. It stops at the parser, which allocates what was sent and a small
    ///     object for each record; the rows would have been 2.7 GB of text. What is measured is this thread's own
    ///     allocation, not the memory of the machine.
    /// </summary>
    [TestMethod]
    [DataRow(Signals.Logs)]
    [DataRow(Signals.Traces)]
    [DataRow(Signals.Metrics)]
    public void AResourceOfNearlyAMegabyteOnThreeThousandRecords_IsRefused_BeforeAnyRowExists(string signal)
    {
        var request = Export(signal, 1, Records, LargeResource(7, 128 * 1024));
        var payload = request.ToByteArray();
        Assert.IsLessThan(1_300_000, payload.Length, "Inside the bound on the wire.");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var refused = Assert.ThrowsExactly<OtlpPayloadTooLargeException>(() => Parse(signal, payload));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("would store more than 33554432 bytes", refused.Message);
        Assert.IsLessThan(16_000_000L, allocated, "The refusal costs what was sent, not what it would have become.");
    }

    /// <summary>
    ///     An entity names attributes, and its identity holds the values under those names: two thousand references of a few
    ///     bytes to one value of 200 KB are 400 MB for a single record, and a hundred references on twenty records as much.
    /// </summary>
    [TestMethod]
    [DataRow(Signals.Logs, 2_000, 1)]
    [DataRow(Signals.Traces, 2_000, 1)]
    [DataRow(Signals.Metrics, 2_000, 1)]
    [DataRow(Signals.Logs, 100, 20)]
    public void ManyEntitiesThatNameOneLargeValue_AreRefused(string signal, int entities, int records)
    {
        var resource = LargeResource(1, 200 * 1024);
        for (var index = 0; index < entities; index++)
            resource.EntityRefs.Add(new EntityRef { Type = "t" + index.ToString(CultureInfo.InvariantCulture), IdKeys = { "large.0" } });
        var payload = Export(signal, 1, records, resource).ToByteArray();
        Assert.IsLessThan(300_000, payload.Length);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.ThrowsExactly<OtlpPayloadTooLargeException>(() => Parse(signal, payload));
        Assert.IsLessThan(8_000_000L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>The size of a request is that of the same records sent each on its own, with everything they share.</summary>
    [TestMethod]
    [DataRow(Signals.Logs)]
    [DataRow(Signals.Traces)]
    [DataRow(Signals.Metrics)]
    public void TheSize_IsThatOfTheRecordsSentOneByOne(string signal)
    {
        var together = OtlpStoredSize.Of(Export(signal, 1, 40, LargeResource(3, 700)));
        var apart = Export(signal, 40, 1, LargeResource(3, 700)).CalculateSize();
        Assert.IsLessThan(0.02, Math.Abs(together - apart) / (double)apart, $"{together} and {apart} bytes");
    }

    /// <summary>
    ///     What JSON makes longer is counted as it is stored: a quote is six bytes there. The request is well inside the bound
    ///     by what was sent, and its rows are not; the mapper stops when they pass it.
    /// </summary>
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow(CollectorHost.ProtobufTransport, Signals.Logs)]
    [DataRow(CollectorHost.ProtobufTransport, Signals.Traces)]
    [DataRow(CollectorHost.ProtobufTransport, Signals.Metrics)]
    [DataRow(CollectorHost.GrpcTransport, Signals.Logs)]
    [DataRow(CollectorHost.GrpcTransport, Signals.Traces)]
    [DataRow(CollectorHost.GrpcTransport, Signals.Metrics)]
    public async Task ValuesThatGrowInTheStore_AreCountedAsTheyAreStored(string transport, string signal)
    {
        const int Bound = 1_000_000;
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, transport + signal + ".duckdb"), context.CancellationToken,
            settings: new Dictionary<string, string?> { [IngestLimits.MaxRequestStoredBytesKey] = Bound.ToString(CultureInfo.InvariantCulture) });
        foreach (var (character, stored) in ((char, bool)[])[('x', true), ('"', false)])
        {
            var export = Export(signal, 1, 100, new Resource { Attributes = { Attribute("service.name", "shop"), Attribute("grows", new string(character, 4_000)) } });
            // Data points of one stream share its row, so there each point is given a stream of its own.
            if (export is ExportMetricsServiceRequest metrics)
            {
                metrics.ResourceMetrics[0].Resource.Attributes.RemoveAt(1);
                foreach (var point in metrics.ResourceMetrics[0].ScopeMetrics[0].Metrics[0].Gauge.DataPoints)
                    point.Attributes.Add([Attribute("stream", point.AsInt.ToString(CultureInfo.InvariantCulture)), Attribute("grows", new string(character, 4_000))]);
            }

            Assert.IsLessThan(Bound, OtlpStoredSize.Of(export));
            if (transport == CollectorHost.GrpcTransport)
            {
                if (stored) await host.ExportGrpcAsync(signal, export.ToByteArray(), context.CancellationToken);
                else Assert.AreEqual(StatusCode.ResourceExhausted, (await Assert.ThrowsExactlyAsync<RpcException>(() =>
                    host.ExportGrpcAsync(signal, export.ToByteArray(), context.CancellationToken))).StatusCode);
            }
            else
            {
                using var answer = await host.PostProtobufAsync(signal, export.ToByteArray(), context.CancellationToken);
                Assert.AreEqual(stored ? HttpStatusCode.OK : HttpStatusCode.RequestEntityTooLarge, answer.StatusCode);
            }
        }
    }

    /// <summary>
    ///     One data point with as many exemplars as a request may hold. The statement that lists their trace ids copied the
    ///     document once for each of them, 1.6 GB here, and a database with 100 MB of memory failed on it.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ThousandsOfExemplarsOnOnePoint_AreStoredWithLittleMemory()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, "exemplars.duckdb"), context.CancellationToken,
            settings: new Dictionary<string, string?> { ["NAMI_DB_MEMORY_LIMIT"] = "100MB", ["NAMI_DB_THREADS"] = "2" });
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
        var point = new NumberDataPoint { TimeUnixNano = now, AsInt = 1 };
        for (var index = 0; index < Records - 1; index++)
            point.Exemplars.Add(new Exemplar { TimeUnixNano = now, AsInt = index, TraceId = ByteString.CopyFrom([.. Enumerable.Repeat((byte)1, 12), .. BitConverter.GetBytes(index)]), SpanId = ByteString.CopyFrom([.. Enumerable.Repeat((byte)1, 8)]) });
        var export = new ExportMetricsServiceRequest { ResourceMetrics = { new ResourceMetrics { Resource = LargeResource(0, 0), ScopeMetrics = { new ScopeMetrics { Metrics = { new Metric { Name = "m", Gauge = new Gauge { DataPoints = { point } } } } } } } } };
        using var stored = await host.PostProtobufAsync(Signals.Metrics, export.ToByteArray(), context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, stored.StatusCode, await stored.Content.ReadAsStringAsync(context.CancellationToken));
    }

    /// <summary>DuckDB does not hold a value to its declared length, and every row of an export carries the project id.</summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task AProjectIdLongerThanTheSchemaDeclares_IsRefused()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, "project.duckdb"), context.CancellationToken);
        foreach (var (length, status) in ((int, HttpStatusCode)[])[(128, HttpStatusCode.OK), (129, HttpStatusCode.BadRequest)])
        {
            var export = Export(Signals.Logs, 1, 1, new Resource { Attributes = { Attribute("nami.project.id", new string('p', length)) } });
            using var answer = await host.PostProtobufAsync(Signals.Logs, export.ToByteArray(), context.CancellationToken);
            Assert.AreEqual(status, answer.StatusCode);
        }
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow(CollectorHost.ProtobufTransport)]
    [DataRow(CollectorHost.JsonTransport)]
    [DataRow(CollectorHost.GrpcTransport)]
    public async Task ARequestOfOneByteOverTheBound_IsRefusedWhole_AndOneOfExactlyTheBoundIsStored(string transport)
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        var export = Export(Signals.Logs, 1, 20, LargeResource(1, 2_000));
        // Counted twice, by what was sent and by what the rows hold; the larger of the two decides.
        var size = Math.Max(OtlpStoredSize.Of(export), IngestionStorageMapper.ToLogStorageRows(
            OtlpConverter.ConvertLogs((ExportLogsServiceRequest)export, TestData.AnyReceivedTime)).Sum(LogStorageRow.StoredBytes));
        Assert.IsGreaterThan(20 * 2_000, size);

        await using (var over = await StartAsync(size - 1))
        {
            var message = $"OTLP request would store more than {(size - 1).ToString(CultureInfo.InvariantCulture)} bytes";
            if (transport == CollectorHost.GrpcTransport)
            {
                var refused = await Assert.ThrowsExactlyAsync<RpcException>(() =>
                    over.ExportGrpcAsync(Signals.Logs, export.ToByteArray(), context.CancellationToken));
                Assert.AreEqual(StatusCode.ResourceExhausted, refused.StatusCode, "Without RetryInfo: an exporter does not send it again.");
                Assert.Contains(message, refused.Status.Detail);
            }
            else
            {
                using var refused = await PostAsync(over);
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
                Assert.Contains(message, await refused.Content.ReadAsStringAsync(context.CancellationToken));
            }

            Assert.IsEmpty((await over.Store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Logs);
        }

        await using var at = await StartAsync(size);
        if (transport == CollectorHost.GrpcTransport) await at.ExportGrpcAsync(Signals.Logs, export.ToByteArray(), context.CancellationToken);
        else using (var stored = await PostAsync(at)) Assert.AreEqual(HttpStatusCode.OK, stored.StatusCode);
        Assert.HasCount(20, (await at.Store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Logs);

        Task<CollectorHost> StartAsync(long bound) => CollectorHost.StartAsync(
            Path.Combine(directory, transport + bound.ToString(CultureInfo.InvariantCulture) + ".duckdb"), context.CancellationToken,
            settings: new Dictionary<string, string?> { [IngestLimits.MaxRequestStoredBytesKey] = bound.ToString(CultureInfo.InvariantCulture) });
        Task<HttpResponseMessage> PostAsync(CollectorHost host) => transport == CollectorHost.JsonTransport
            ? host.PostJsonAsync(Signals.Logs, JsonFormatter.Default.Format(export), context.CancellationToken)
            : host.PostProtobufAsync(Signals.Logs, export.ToByteArray(), context.CancellationToken);
    }

    /// <summary>
    ///     Records whose resource changes from one to the next, as a proxy in front of many senders exports them: each change
    ///     is kept in its order, also over a second export, and the changes of one export are written together.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ResourcesThatTakeTurns_KeepEveryChangeInItsOrder()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, "turns.duckdb"), context.CancellationToken);
        for (var round = 0; round < 2; round++)
        {
            var export = new ExportLogsServiceRequest();
            for (var index = 0; index < 250; index++)
            {
                var one = (ExportLogsServiceRequest)Export(Signals.Logs, 1, 1, LargeResource(1, 10));
                one.ResourceLogs[0].Resource.Attributes.Add(Attribute("turn", (index % 2).ToString(CultureInfo.InvariantCulture)));
                export.ResourceLogs.Add(one.ResourceLogs);
            }

            using var stored = await host.PostProtobufAsync(Signals.Logs, export.ToByteArray(), context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, stored.StatusCode);
        }

        var changes = (await host.Store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Resources
            .OrderBy(static row => row.SequenceNumber).ToArray();
        Assert.AreSequenceEqual(Enumerable.Range(1, 500).Select(static number => (long)number).ToArray(), changes.Select(static row => row.SequenceNumber).ToArray());
        for (var index = 0; index < changes.Length; index++)
            Assert.Contains($"\"turn\":\"{index % 2}\"", changes[index].AttributesJson);
    }

    private static object Parse(string signal, byte[] payload) => signal switch
    {
        Signals.Logs => OtlpPayloadParser.ParseProtobuf(ExportLogsServiceRequest.Parser, ExportLogsServiceRequest.Descriptor, new ReadOnlySequence<byte>(payload), s_limits),
        Signals.Traces => OtlpPayloadParser.ParseProtobuf(ExportTraceServiceRequest.Parser, ExportTraceServiceRequest.Descriptor, new ReadOnlySequence<byte>(payload), s_limits),
        _ => OtlpPayloadParser.ParseProtobuf(ExportMetricsServiceRequest.Parser, ExportMetricsServiceRequest.Descriptor, new ReadOnlySequence<byte>(payload), s_limits)
    };

    private static Resource LargeResource(int attributes, int characters)
    {
        var resource = new Resource { Attributes = { Attribute("service.name", "shop") } };
        for (var index = 0; index < attributes; index++)
            resource.Attributes.Add(Attribute("large." + index.ToString(CultureInfo.InvariantCulture), new string('x', characters)));
        return resource;
    }

    private static KeyValue Attribute(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    /// <summary>So many resources, each with one scope and so many records.</summary>
    private static IMessage Export(string signal, int resources, int records, Resource resource)
    {
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
        var scope = new InstrumentationScope { Name = "scope", Version = "1", Attributes = { Attribute("scope.attribute", new string('s', 300)) } };
        var each = Enumerable.Range(0, resources);
        return signal switch
        {
            Signals.Logs => new ExportLogsServiceRequest { ResourceLogs = { each.Select(_ => new ResourceLogs
                {
                    Resource = resource, SchemaUrl = Schema, ScopeLogs = { new ScopeLogs { Scope = scope, SchemaUrl = Schema, LogRecords = { Enumerable.Range(0, records).Select(index =>
                        new LogRecord { TimeUnixNano = now + (ulong)index, Body = new AnyValue { StringValue = "small" } }) } } }
                }) } },
            Signals.Traces => new ExportTraceServiceRequest { ResourceSpans = { each.Select(_ => new ResourceSpans
                {
                    Resource = resource, SchemaUrl = Schema, ScopeSpans = { new ScopeSpans { Scope = scope, SchemaUrl = Schema, Spans = { Enumerable.Range(0, records).Select(index =>
                        new Span { TraceId = ByteString.CopyFrom([.. Enumerable.Repeat((byte)1, 16)]), SpanId = ByteString.CopyFrom(BitConverter.GetBytes(index + 1L)), Name = "small", StartTimeUnixNano = now, EndTimeUnixNano = now }) } } }
                }) } },
            _ => new ExportMetricsServiceRequest { ResourceMetrics = { each.Select(_ => new ResourceMetrics
                {
                    Resource = resource, SchemaUrl = Schema, ScopeMetrics = { new ScopeMetrics { Scope = scope, SchemaUrl = Schema, Metrics = { new Metric
                    {
                        Name = "a.metric", Description = new string('d', 200), Unit = "1", Metadata = { Attribute("metadata", new string('m', 150)) },
                        Gauge = new Gauge { DataPoints = { Enumerable.Range(0, records).Select(index => new NumberDataPoint { TimeUnixNano = now + (ulong)index, AsInt = index }) } }
                    } } } }
                }) } }
        };
    }
}
