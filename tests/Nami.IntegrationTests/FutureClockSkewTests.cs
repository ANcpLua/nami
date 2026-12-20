using System.Diagnostics.Metrics;
using System.Globalization;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Ingestion;
using Nami.SemanticConventions;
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

[TestClass]
[TestCategory("Integration")]
public sealed class FutureClockSkewTests
{
    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-20T05:00:00Z", CultureInfo.InvariantCulture);

    [TestMethod]
    public void Convert_FutureTimestampsBeyondSkew_RejectedViaPartialSuccessAndCounted()
    {
        var clock = new FakeTimeProvider(s_now);
        var limits = new IngestLimits { MaxFutureClockSkewSeconds = 300 };
        var validNs = TestData.Nanos(s_now.AddMinutes(-1));
        var nearFutureNs = TestData.Nanos(s_now.AddMinutes(4));
        var farFutureNs = TestData.Nanos(s_now.AddMinutes(10));

        long futureRejections = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == Metrics.NamiCollectorRecordsRejected.Name)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == NamiAttributes.RecordRejectionReason && Equals(tag.Value, "future_timestamp"))
                    Interlocked.Add(ref futureRejections, measurement);
            }
        });
        listener.Start();

        var traceRequest = new ExportTraceServiceRequest
        {
            ResourceSpans =
            {
                new ResourceSpans
                {
                    Resource = ServiceResource("checkout"),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Spans =
                            {
                                MakeSpan(1, validNs, nearFutureNs),
                                MakeSpan(2, farFutureNs, farFutureNs + 1_000),
                                MakeSpan(3, validNs, validNs + 1_000, eventTime: farFutureNs)
                            }
                        }
                    }
                }
            }
        };
        var traceBatch = OtlpConverter.ConvertTraceRequest(traceRequest, clock, limits);
        Assert.HasCount(1, traceBatch.Spans);
        Assert.AreEqual(2L, traceBatch.RejectedSpans);
        Assert.Contains("future clock skew", traceBatch.RejectionMessage ?? "");

        var logRequest = new ExportLogsServiceRequest
        {
            ResourceLogs =
            {
                new ResourceLogs
                {
                    Resource = ServiceResource("checkout"),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            LogRecords =
                            {
                                new LogRecord { TimeUnixNano = nearFutureNs, Body = new AnyValue { StringValue = "ok" } },
                                new LogRecord { TimeUnixNano = farFutureNs, Body = new AnyValue { StringValue = "future" } }
                            }
                        }
                    }
                }
            }
        };
        var logBatch = OtlpConverter.ConvertLogs(logRequest, clock, limits);
        Assert.HasCount(1, logBatch.Logs);
        Assert.AreEqual(1L, logBatch.RejectedLogRecords);
        Assert.Contains("future clock skew", logBatch.RejectionMessage ?? "");

        var metricRequest = new ExportMetricsServiceRequest
        {
            ResourceMetrics =
            {
                new ResourceMetrics
                {
                    Resource = ServiceResource("checkout"),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Metrics =
                            {
                                new Metric
                                {
                                    Name = "checkout.latency",
                                    Gauge = new Gauge
                                    {
                                        DataPoints =
                                        {
                                            new NumberDataPoint { TimeUnixNano = nearFutureNs, AsDouble = 1.0 },
                                            new NumberDataPoint { TimeUnixNano = farFutureNs, AsDouble = 2.0 },
                                            new NumberDataPoint
                                            {
                                                TimeUnixNano = validNs,
                                                AsDouble = 3.0,
                                                Exemplars = { new Exemplar { TimeUnixNano = farFutureNs, AsDouble = 3.0 } }
                                            },
                                            new NumberDataPoint
                                            {
                                                StartTimeUnixNano = validNs + 1_000,
                                                TimeUnixNano = validNs,
                                                AsDouble = 4.0
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };
        var metricBatch = OtlpConverter.ConvertMetrics(metricRequest, clock, limits);
        Assert.HasCount(1, metricBatch.Points);
        Assert.AreEqual(3L, metricBatch.RejectedDataPoints);
        Assert.Contains("future clock skew", metricBatch.RejectionMessage ?? "");
        Assert.Contains("start_time_unix_nano", metricBatch.RejectionMessage ?? "");
        Assert.AreEqual(5L, Volatile.Read(ref futureRejections));
    }

    private static Resource ServiceResource(string name) => new()
    {
        Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } } }
    };

    private static Span MakeSpan(int id, ulong start, ulong end, ulong? eventTime = null)
    {
        var span = new Span
        {
            TraceId = ByteString.CopyFrom(Convert.FromHexString(id.ToString("x32", CultureInfo.InvariantCulture))),
            SpanId = ByteString.CopyFrom(Convert.FromHexString(id.ToString("x16", CultureInfo.InvariantCulture))),
            Name = $"op-{id}",
            StartTimeUnixNano = start,
            EndTimeUnixNano = end
        };
        if (eventTime is { } time)
            span.Events.Add(new Span.Types.Event { Name = "evt", TimeUnixNano = time });
        return span;
    }
}
