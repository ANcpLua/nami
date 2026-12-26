using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class AnswerCostTests(TestContext context)
{
    private const int Rows = 2_000;
    private const int LongName = 64 * 1024;

    [TestMethod]
    [DoNotParallelize]
    [DataRow("conventions_check", "{}", ArgumentsDisplayName = "conventions_check, the names of one metric point")]
    [DataRow("conventions_check", """{"attributes":[{"key":"tags","value":"[\"a\",\"b\"]"}]}""", ArgumentsDisplayName = "conventions_check, with a filter on a list, which SQL does not decide")]
    [DataRow("changes_recent", "{}", ArgumentsDisplayName = "changes_recent, the cicd keys of one resource")]
    [DataRow("errors_recent", "{}", ArgumentsDisplayName = "errors_recent, the exceptions of one span")]
    public async Task Answer_ThousandsOfRowsOfOneService_CopiesItsLongNameOnlyForTheRowsOfThePage(string tool, string arguments)
    {
        var withAShortName = await AllocatedByTheProcessAsync(tool, arguments, nameLength: 8);
        var withALongName = await AllocatedByTheProcessAsync(tool, arguments, LongName);

        var copiesOfTheName = (withALongName - withAShortName) / (sizeof(char) * LongName);
        context.WriteLine($"{tool}: {withAShortName:N0} bytes, and {withALongName:N0} with the long name, {copiesOfTheName} copies of it");
        Assert.IsLessThan(Rows / 8, copiesOfTheName);
    }

    private async Task<long> AllocatedByTheProcessAsync(string tool, string arguments, int nameLength)
    {
        var clock = new FakeTimeProvider(TestData.s_now);
        await using var store = new DuckDbStore(":memory:", timeProvider: clock);
        await SendAPointAndASpanAsync(store, new string('s', nameLength));
        clock.Advance(TimeSpan.FromSeconds(1));
        using var input = JsonDocument.Parse(arguments);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var answer = await new NamiToolService(store).InvokeAsync(tool, input.RootElement, "default", context.CancellationToken);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.IsFalse(answer.IsError, answer.Content.GetRawText());
        Assert.AreEqual(Rows, answer.Content.GetProperty("freshness").GetProperty("matched").GetInt32());
        return allocated;
    }

    private async Task SendAPointAndASpanAsync(DuckDbStore store, string service)
    {
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-5));
        var list = new ArrayValue { Values = { new AnyValue { StringValue = "a" }, new AnyValue { StringValue = "b" } } };
        var resource = new Resource
        {
            Attributes = { Text("service.name", service), new KeyValue { Key = "tags", Value = new AnyValue { ArrayValue = list } } }
        };
        var point = new NumberDataPoint { TimeUnixNano = time, AsInt = 1 };
        var span = new Span
        {
            Name = "GET /orders", TraceId = ByteString.CopyFrom(Guid.AllBitsSet.ToByteArray()),
            SpanId = ByteString.CopyFrom([1, 2, 3, 4, 5, 6, 7, 8]), StartTimeUnixNano = time, EndTimeUnixNano = time + 1
        };
        for (var i = 0; i < Rows; i++)
        {
            var number = i.ToString(CultureInfo.InvariantCulture);
            resource.Attributes.Add(Text("cicd.x" + number, "1"));
            point.Attributes.Add(Text("rpc.grpc.request.metadata.x" + number, "1"));
            span.Events.Add(new Span.Types.Event
                { Name = "exception", TimeUnixNano = time, Attributes = { Text("exception.type", "Failure" + number) } });
        }

        var metric = new Metric { Name = "acme.orders", Gauge = new Gauge { DataPoints = { point } } };
        var metrics = MetricStorageMapper.ToStorageRows(OtlpConverter.ConvertMetrics(new ExportMetricsServiceRequest
        {
            ResourceMetrics = { new ResourceMetrics { Resource = resource, ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } }
        }, TestData.AnyReceivedTime));
        await store.InsertMetricsAsync(metrics.Series, metrics.Observations, context.CancellationToken);
        var traces = OtlpConverter.ConvertTraceRequest(new ExportTraceServiceRequest
        {
            ResourceSpans = { new ResourceSpans { Resource = resource, ScopeSpans = { new ScopeSpans { Spans = { span } } } } }
        }, TestData.AnyReceivedTime);
        await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(traces)), context.CancellationToken);
    }

    private static KeyValue Text(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };
}
