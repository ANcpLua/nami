using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Grpc;
using Nami.Tests.Infrastructure;
using Nami.Tools;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     How deeply an attribute value may nest. Protobuf's recursion limit admits 31 nested key-value lists or 47 nested
///     arrays in a span attribute; the stored JSON and the tools' results carry less, so ingest bounds the nesting: a
///     value deeper than 16 becomes an empty value (the OpenTelemetry attribute limit's rule), and a read over a value
///     stored before that bound answers a refusal.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class AttributeDepthTests(TestContext context)
{
    private const string InnocentTrace = "0af7651916cd43dd8448eb211c80319c";
    private const string DeepTrace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string Since = "1970-01-01T00:00:00Z";

    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-11-16T00:00:00Z", CultureInfo.InvariantCulture);

    [TestMethod]
    [DataRow(false, 17, ArgumentsDisplayName = "Key-value lists one past the bound")]
    [DataRow(false, 29, ArgumentsDisplayName = "Key-value lists 29 deep, which traces_get could not render")]
    [DataRow(false, 31, ArgumentsDisplayName = "Key-value lists 31 deep, which the store refused with a retryable 503")]
    [DataRow(true, 47, ArgumentsDisplayName = "Arrays 47 deep, protobuf's limit")]
    public async Task Export_AttributeNestedPastTheBound_KeepsTheSpan_WithAnEmptyValueBelowTheBound(bool arrays, int depth)
    {
        var batch = OtlpConverter.ConvertTraceRequest(Export(Nested(depth, arrays)), TestData.AnyReceivedTime);

        // The OpenTelemetry rule: a value deeper than the limit is replaced by an empty value; the record stays.
        Assert.AreEqual(0L, batch.RejectedSpans, batch.RejectionMessage);
        Assert.HasCount(2, batch.Spans);
        var value = batch.Spans.Single(static span => span.TraceId == DeepTrace).Attributes["feature_flag.result.value"];
        var levels = 0;
        while (value.Kind is OtlpAttributeValueKind.Array or OtlpAttributeValueKind.KeyValueList)
        {
            value = value.AsArray()?.Single() ?? value.AsKeyValueList()!.Values.Single();
            levels++;
        }

        Assert.AreEqual(OtlpConverter.MaxValueNesting, levels, "the arrays and maps down to the bound are kept");
        Assert.AreEqual(OtlpAttributeValueKind.Empty, value.Kind, "what lay deeper is an empty value");
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(s_now));
        await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(batch)), context.CancellationToken);
        foreach (var traceId in new[] { InnocentTrace, DeepTrace })
        {
            var trace = await TraceAsync(store, traceId);
            Assert.IsFalse(trace.IsError, trace.Content.GetRawText());
        }
    }

    [TestMethod]
    [DataRow(false, 16, ArgumentsDisplayName = "Key-value lists at the bound")]
    [DataRow(true, 16, ArgumentsDisplayName = "Arrays at the bound")]
    public async Task Export_AttributeNestedToTheBound_StoredAndReadable(bool arrays, int depth)
    {
        var batch = OtlpConverter.ConvertTraceRequest(Export(Nested(depth, arrays)), TestData.AnyReceivedTime);

        Assert.AreEqual(0L, batch.RejectedSpans, batch.RejectionMessage);
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(s_now));
        await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(batch)), context.CancellationToken);
        var trace = await TraceAsync(store, DeepTrace);
        Assert.IsFalse(trace.IsError, trace.Content.GetRawText());
    }

    [TestMethod]
    public async Task TracesGet_RetainedValueNestedPastTheReaders_AnswersARefusal()
    {
        // A store written before ingest bounded the nesting can hold such a value; its trace answers a refusal. Protobuf
        // admits 31 levels; 29 were too many as well until attributes became a map, which is one level less.
        var value = OtlpAttributeValue.FromString("leaf");
        for (var i = 0; i < 31; i++)
            value = OtlpAttributeValue.FromKeyValueList(new NormalizedAttributes { ["feature_flag.result.value"] = value });
        var span = new SpanIngestionRecord
        {
            TraceId = DeepTrace,
            SpanId = "b7ad6b7169203331",
            Name = "deep",
            ServiceName = "checkout",
            StartTimeUnixNano = (ulong)(s_now.AddMinutes(-2).ToUnixTimeMilliseconds() * 1_000_000),
            EndTimeUnixNano = (ulong)(s_now.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000),
            ResourceAttributes = new NormalizedAttributes(),
            Attributes = new NormalizedAttributes { ["feature_flag.result.value"] = value }
        };
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(s_now));
        await store.EnqueueAsync(new SpanBatch(IngestionStorageMapper.ToSpanStorageRows(new TraceIngestionBatch([span]))),
            context.CancellationToken);

        var trace = await TraceAsync(store, DeepTrace);

        Assert.IsTrue(trace.IsError);
        Assert.AreEqual("data_unavailable", trace.Content.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task GrpcExport_RecordsTheStoreCannotEncode_AnswersInvalidArgument()
    {
        // An export whose records storage cannot encode fails the same way on every retry: not UNAVAILABLE.
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            GrpcExport.ExecuteAsync<ExportTraceServiceResponse>(() => throw new JsonException("The value nests too deeply."),
                "trace", context.CancellationToken));

        Assert.AreEqual(StatusCode.InvalidArgument, error.StatusCode);
    }

    private async Task<ToolRunResult> TraceAsync(DuckDbStore store, string traceId)
    {
        var snapshot = await store.ReadSnapshotAsync("default", ct: context.CancellationToken);
        return await ToolOracle.AnswerAsync(store, "traces_get", snapshot,
            $$"""{"since":"{{Since}}","trace_id":"{{traceId}}","max_bytes":49152}""", context.CancellationToken);
    }

    /// <summary>An exporter's request: an ordinary span and one carrying <paramref name="value" />, decoded from protobuf.</summary>
    private static ExportTraceServiceRequest Export(AnyValue value)
    {
        var end = (ulong)(s_now.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000);
        var request = new ExportTraceServiceRequest
        {
            ResourceSpans =
            {
                new ResourceSpans
                {
                    Resource = new Resource
                    {
                        Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "checkout" } } }
                    },
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Spans =
                            {
                                NewSpan(InnocentTrace, "innocent", end, null),
                                NewSpan(DeepTrace, "deep", end, new KeyValue { Key = "feature_flag.result.value", Value = value })
                            }
                        }
                    }
                }
            }
        };
        // The depth must be one an exporter can send: protobuf decodes it within its recursion limit.
        return ExportTraceServiceRequest.Parser.ParseFrom(request.ToByteArray());
    }

    private static Span NewSpan(string traceId, string name, ulong end, KeyValue? attribute)
    {
        var span = new Span
        {
            TraceId = ByteString.CopyFrom(Convert.FromHexString(traceId)),
            SpanId = ByteString.CopyFrom(Convert.FromHexString("b7ad6b7169203331")),
            Name = name,
            StartTimeUnixNano = end - 1_000_000_000UL,
            EndTimeUnixNano = end
        };
        if (attribute is not null) span.Attributes.Add(attribute);
        return span;
    }

    private static AnyValue Nested(int depth, bool arrays)
    {
        var value = new AnyValue { StringValue = "leaf" };
        for (var i = 0; i < depth; i++)
        {
            value = arrays
                ? new AnyValue { ArrayValue = new ArrayValue { Values = { value } } }
                : new AnyValue
                {
                    // Nested entries keep only keys the registry persists. This any-typed key is one at every level;
                    // content keys such as gen_ai.input.messages are not, so a value under them is dropped unmeasured.
                    KvlistValue = new KeyValueList { Values = { new KeyValue { Key = "feature_flag.result.value", Value = value } } }
                };
        }

        return value;
    }
}
