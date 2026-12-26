using Google.Protobuf;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nami.Collector.Ingestion;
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
///     What a sender reads in the partial success when nami does not keep a record, word for word: nothing else tells them
///     what to repair. Each export holds the same record twice, and something is wrong with the second.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class RejectionReasonTests(TestContext context)
{
    private const ulong Received = 1_794_745_800_000_000_000;
    private const ulong Time = Received - 1_000_000_000;
    private const ulong Ahead = Received + 3_600_000_000_000;

    private const string EmptyKey = "OTLP attributes require nonempty, unique keys.";
    private const string Conflict = "OTLP attributes require unique keys; duplicate values conflict.";
    private const string TooMuchUsage = "OTLP record does not fit nami's limits even with its session, usage and cost attributes alone " +
                                        "(128 attributes, 262144 bytes per value, 1048576 bytes per record).";

    private static readonly Dictionary<string, (string Reason, Func<Outcome> Convert)> s_faults = new(StringComparer.Ordinal)
    {
        ["a span that ends before it starts"] = ("OTLP span requires start and end times with end >= start.", static () => Traces(static span => span.EndTimeUnixNano = 1)),
        ["a span without times"] = ("OTLP span requires start and end times with end >= start.", static () => Traces(static span => span.StartTimeUnixNano = span.EndTimeUnixNano = 0)),
        ["a span ahead of the clock"] = ("OTLP span timestamp exceeds allowed future clock skew.", static () => Traces(static span => span.EndTimeUnixNano = Ahead)),
        ["a span event ahead of the clock"] = ("OTLP span event timestamp exceeds allowed future clock skew.", static () => Traces(static span => span.Events.Add(new Span.Types.Event { TimeUnixNano = Ahead }))),
        ["a log ahead of the clock"] = ("OTLP log timestamp exceeds allowed future clock skew.", static () => Logs(static log => log.ObservedTimeUnixNano = Ahead)),
        ["a point ahead of the clock"] = ("OTLP metric timestamp exceeds allowed future clock skew.", static () => Points(static point => point.TimeUnixNano = Ahead)),
        ["an exemplar ahead of the clock"] = ("OTLP metric timestamp exceeds allowed future clock skew.", static () => Points(static point => point.Exemplars.Add(new Exemplar { AsInt = 1, TimeUnixNano = Ahead }))),

        ["a span id of the wrong length"] = (WrongId("span_id", 8, 3), static () => Traces(static span => span.SpanId = Bytes(3))),
        ["a trace id of the wrong length"] = (WrongId("trace_id", 16, 8), static () => Traces(static span => span.TraceId = Bytes(8))),
        ["a parent span id of zeros"] = (WrongId("parent_span_id", 8, 8), static () => Traces(static span => span.ParentSpanId = ByteString.CopyFrom(new byte[8]))),
        ["a link without a trace id"] = (WrongId("link.trace_id", 16, 0), static () => Traces(static span => span.Links.Add(new Span.Types.Link { SpanId = Bytes(8) }))),
        ["a link without a span id"] = (WrongId("link.span_id", 8, 0), static () => Traces(static span => span.Links.Add(new Span.Types.Link { TraceId = Bytes(16) }))),
        ["a log's trace id of the wrong length"] = (WrongId("trace_id", 16, 1), static () => Logs(static log => log.TraceId = Bytes(1))),
        ["a log's span id of the wrong length"] = (WrongId("span_id", 8, 9), static () => Logs(static log => log.SpanId = Bytes(9))),
        ["an exemplar's trace id of the wrong length"] = (WrongId("exemplar.trace_id", 16, 2), static () => Points(static point => point.Exemplars.Add(new Exemplar { AsInt = 1, TraceId = Bytes(2) }))),
        ["an exemplar's span id of the wrong length"] = (WrongId("exemplar.span_id", 8, 2), static () => Points(static point => point.Exemplars.Add(new Exemplar { AsInt = 1, SpanId = Bytes(2) }))),

        ["an attribute without a key"] = (EmptyKey, static () => Logs(static log => log.Attributes.Add(Text(" ", "v")))),
        ["an attribute sent twice with another value"] = (Conflict, static () => Logs(static log => log.Attributes.Add([Text("k", "one"), Text("k", "two")]))),
        ["a member without a key in a map"] = (EmptyKey, static () => Traces(static span => span.Attributes.Add(Map("k", Text("", "v"))))),
        ["a member sent twice in a list's map"] = (Conflict, static () => Traces(static span => span.Attributes.Add(new KeyValue { Key = "k", Value = List(Map("", Text("m", "one"), Text("m", "two")).Value) }))),
        ["a member sent twice in a log's body"] = (Conflict, static () => Logs(static log => log.Body = Map("", Text("m", "one"), Text("m", "two")).Value)),
        ["a member sent twice below the nesting nami keeps, in a point"] = (Conflict, static () => Points(static point => point.Attributes.Add(new KeyValue { Key = "k", Value = Nested(20, Map("", Text("m", "one"), Text("m", "two")).Value) }))),
        ["a scope's attribute sent twice with another value"] = (Conflict, static () => TraceResources(static resource => resource.ScopeSpans[0].Scope.Attributes.Add([Text("k", "one"), Text("k", "two")]))),
        ["a resource's attribute sent twice with another value"] = (Conflict, static () => MetricResources(static resource => resource.Resource.Attributes.Add([Text("k", "one"), Text("k", "two")]))),
        ["a metric's metadata sent twice with another value"] = (Conflict, static () => Metrics(static metric => metric.Metadata.Add([Text("k", "one"), Text("k", "two")]))),
        ["usage that does not fit"] = (TooMuchUsage, static () => Logs(static log => log.Attributes.Add(Enumerable.Range(0, 5).Select(static i => Text($"gen_ai.usage.k{i}", new string('7', 250_000)))))),

        ["an entity without a type"] = ("OTLP resource entity type must not be empty.", static () => Entities(new EntityRef { IdKeys = { "service.name" } })),
        ["an entity without an id key"] = ("OTLP resource entity must contain at least one id_key.", static () => Entities(new EntityRef { Type = "service" })),
        ["an entity with an empty id key"] = ("OTLP resource entity id_key must not be empty.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "" } })),
        ["an entity with an id key of no attribute"] = ("OTLP resource entity id_key does not reference a persisted resource attribute.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "acme.unknown" } })),
        ["an entity with an id key twice"] = ("OTLP resource entity contains a duplicate id_key.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "service.name", "service.name" } })),
        ["an entity with a description key of no attribute"] = ("OTLP resource entity description_key does not reference a persisted resource attribute.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "service.name" }, DescriptionKeys = { "acme.unknown" } })),
        ["an entity with an empty description key"] = ("OTLP resource entity description_key must not be empty.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "service.name" }, DescriptionKeys = { " " } })),
        ["an entity with a description key twice"] = ("OTLP resource entity contains a duplicate description_key.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "service.name" }, DescriptionKeys = { "service.name", "service.name" } })),
        ["an entity twice"] = ("OTLP resource contains a duplicate entity reference.", static () => Entities(new EntityRef { Type = "service", IdKeys = { "service.name" } }, new EntityRef { Type = "service", IdKeys = { "service.name" } })),

        ["a metric without a name"] = ("OTLP metric name must not be empty.", static () => Metrics(static metric => metric.Name = " ")),
        ["a metric without a data point set"] = ("An OTLP metric carries an unknown data point set.", static () => Metrics(static metric => metric.ClearData())),
        ["a point without a time"] = ("An OTLP metric data point requires a nonzero time_unix_nano.", static () => Points(static point => point.TimeUnixNano = 0)),
        ["a point that starts after its time"] = ("OTLP metric start_time_unix_nano must not exceed time_unix_nano.", static () => Points(static point => point.StartTimeUnixNano = Time + 1)),
        ["an exemplar without a value"] = ("OTLP metric exemplars require a numeric value.", static () => Points(static point => point.Exemplars.Add(new Exemplar()))),
        ["a histogram with as many counts as bounds"] = ("An OTLP histogram must carry one more count than explicit bound.", static () => Histograms([1], [1])),
        ["a histogram whose bounds do not ascend"] = ("OTLP histogram explicit bounds must be finite and strictly ascending.", static () => Histograms([1, 1], [1, 2, 3])),
        ["a histogram with an infinite bound"] = ("OTLP histogram explicit bounds must be finite and strictly ascending.", static () => Histograms([double.PositiveInfinity], [1, 2])),

        ["two faults: the attributes of a span come before its ids"] = (Conflict, static () => Traces(static span => { span.SpanId = Bytes(3); span.Attributes.Add([Text("k", "one"), Text("k", "two")]); })),
        ["two faults: the ids of a span come before its events"] = (WrongId("trace_id", 16, 3), static () => Traces(static span => { span.TraceId = Bytes(3); span.Events.Add(new Span.Types.Event { TimeUnixNano = Ahead }); })),
        ["two faults: the events of a span come before its links"] = ("OTLP span event timestamp exceeds allowed future clock skew.", static () => Traces(static span => { span.Links.Add(new Span.Types.Link()); span.Events.Add(new Span.Types.Event { TimeUnixNano = Ahead }); })),
        ["two faults: the body of a log comes before its attributes"] = (Conflict, static () => Logs(static log => { log.Attributes.Add(Text("", "v")); log.Body = Map("", Text("m", "one"), Text("m", "two")).Value; })),
        ["two faults: the exemplars of a point come before its attributes"] = ("OTLP metric exemplars require a numeric value.", static () => Points(static point => { point.Attributes.Add(Text("", "v")); point.Exemplars.Add(new Exemplar()); })),
        ["two faults: the attributes of a point come before its time"] = (EmptyKey, static () => Points(static point => { point.TimeUnixNano = 0; point.Attributes.Add(Text("", "v")); })),
        ["a fault after a warning: the sender reads both"] = ("OTLP span event timestamp exceeds allowed future clock skew.; OTLP span kind outside 0-5 is recorded as SPAN_KIND_UNSPECIFIED (0).",
            static () => Traces(static span => { span.Kind = (Span.Types.SpanKind)9; span.Events.Add(new Span.Types.Event { TimeUnixNano = Ahead }); }))
    };

    public static IEnumerable<object[]> Faults => s_faults.Keys.Select(static fault => new object[] { fault });

    [TestMethod]
    [DynamicData(nameof(Faults))]
    public void Record_ThatNamiDoesNotKeep_TellsItsSenderWhy_AndTheOtherIsKept(string fault)
    {
        var (reason, convert) = s_faults[fault];

        var outcome = convert();

        Assert.AreEqual(reason, outcome.Message);
        Assert.AreEqual((1, outcome.Sent - 1), (outcome.Kept, outcome.Rejected));
    }

    [TestMethod]
    public void Converter_ThrowsNothing_AndCatchesNothing()
    {
        var found = Directory.EnumerateFiles(Path.Combine(ProcessRunner.RepositoryRoot, "src", "nami.collector.ingestion"), "OtlpConverter*.cs")
            .SelectMany(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file, cancellationToken: context.CancellationToken)
                .GetRoot(context.CancellationToken).DescendantNodes())
            .Where(static node => node is ThrowStatementSyntax or ThrowExpressionSyntax or CatchClauseSyntax)
            .Select(static node => $"{node.GetLocation().GetLineSpan()}: {node}");

        Assert.IsEmpty(found);
    }

    private readonly record struct Outcome(long Sent, int Kept, long Rejected, string? Message);

    private static string WrongId(string field, int bytes, int sent) => $"OTLP field '{field}' must be a nonzero {bytes}-byte identifier; got {sent}.";

    private static ByteString Bytes(int length) => ByteString.CopyFrom(Enumerable.Repeat((byte)7, length).ToArray());

    private static KeyValue Text(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static KeyValue Map(string key, params KeyValue[] members) => new() { Key = key, Value = new AnyValue { KvlistValue = new KeyValueList { Values = { members } } } };

    private static AnyValue List(AnyValue item) => new() { ArrayValue = new ArrayValue { Values = { item } } };

    private static AnyValue Nested(int levels, AnyValue value) => levels is 0 ? value : List(Nested(levels - 1, value));

    private static Resource Service() => new() { Attributes = { Text("service.name", "checkout") } };

    private static Outcome Traces(Action<Span> bend) => TraceResources(resource => bend(resource.ScopeSpans[0].Spans[0]));

    private static Outcome Entities(params EntityRef[] entities) => TraceResources(resource => resource.Resource.EntityRefs.Add(entities));

    private static Outcome TraceResources(Action<ResourceSpans> bend)
    {
        var second = Sent();
        bend(second);
        var batch = OtlpConverter.ConvertTraceRequest(new ExportTraceServiceRequest { ResourceSpans = { Sent(), second } }, Received);
        return new Outcome(2, batch.Spans.Count, batch.RejectedSpans, batch.RejectionMessage);

        static ResourceSpans Sent() => new()
        {
            Resource = Service(),
            ScopeSpans =
            {
                new ScopeSpans
                {
                    Scope = new InstrumentationScope(),
                    Spans = { new Span { TraceId = Bytes(16), SpanId = Bytes(8), Name = "span", StartTimeUnixNano = Time, EndTimeUnixNano = Time + 1 } }
                }
            }
        };
    }

    private static Outcome Logs(Action<LogRecord> bend)
    {
        var second = new LogRecord { TimeUnixNano = Time };
        bend(second);
        var batch = OtlpConverter.ConvertLogs(new ExportLogsServiceRequest
        {
            ResourceLogs = { new ResourceLogs { Resource = Service(), ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { TimeUnixNano = Time }, second } } } } }
        }, Received);
        return new Outcome(2, batch.Logs.Count, batch.RejectedLogRecords, batch.RejectionMessage);
    }

    private static Outcome Points(Action<NumberDataPoint> bend) => Metrics(metric => bend(metric.Gauge.DataPoints[0]));

    private static Outcome Histograms(double[] bounds, ulong[] counts) => Metrics(metric => metric.Histogram = new Histogram
    {
        DataPoints = { new HistogramDataPoint { TimeUnixNano = Time, ExplicitBounds = { bounds }, BucketCounts = { counts } } }
    });

    private static Outcome Metrics(Action<Metric> bend) => MetricResources(resource => bend(resource.ScopeMetrics[0].Metrics[0]));

    private static Outcome MetricResources(Action<ResourceMetrics> bend)
    {
        var second = Sent();
        bend(second);
        var batch = OtlpConverter.ConvertMetrics(new ExportMetricsServiceRequest { ResourceMetrics = { Sent(), second } }, Received);
        var points = second.ScopeMetrics[0].Metrics[0].DataCase is Metric.DataOneofCase.None ? 0 : 1;
        return new Outcome(1 + points, batch.Points.Count, batch.RejectedDataPoints, batch.RejectionMessage);

        static ResourceMetrics Sent() => new()
        {
            Resource = Service(),
            ScopeMetrics =
            {
                new ScopeMetrics { Metrics = { new Metric { Name = "metric", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = Time, AsInt = 1 } } } } } }
            }
        };
    }
}
