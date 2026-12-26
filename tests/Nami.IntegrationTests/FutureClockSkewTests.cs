using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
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
public sealed class FutureClockSkewTests(TestContext context)
{
    private static readonly DateTimeOffset s_now =
        DateTimeOffset.Parse("2026-12-20T05:00:00Z", CultureInfo.InvariantCulture);

    [TestMethod]
    public void Convert_FutureTimestampsBeyondSkew_RejectedViaPartialSuccessAndCounted()
    {
        var received = TestData.Nanos(s_now);
        var limits = new IngestLimits { MaxFutureClockSkewSeconds = 300 };
        var validNs = TestData.Nanos(s_now.AddMinutes(-1));
        var nearFutureNs = TestData.Nanos(s_now.AddMinutes(4));
        var farFutureNs = TestData.Nanos(s_now.AddMinutes(10));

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
        var traceBatch = OtlpConverter.ConvertTraceRequest(traceRequest, received, limits);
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
        var logBatch = OtlpConverter.ConvertLogs(logRequest, received, limits);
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
        var metricBatch = OtlpConverter.ConvertMetrics(metricRequest, received, limits);
        Assert.HasCount(1, metricBatch.Points);
        Assert.AreEqual(3L, metricBatch.RejectedDataPoints);
        Assert.Contains("future clock skew", metricBatch.RejectionMessage ?? "");
        Assert.Contains("start_time_unix_nano", metricBatch.RejectionMessage ?? "");
        var refused = new RejectedRecord("future_timestamp");
        Assert.AreEqual((2L, 1L, 2L), (traceBatch.Counts[refused], logBatch.Counts[refused], metricBatch.Counts[refused]));
    }

    [TestMethod]
    [DoNotParallelize]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow(Signals.Traces)]
    [DataRow(Signals.Logs)]
    [DataRow(Signals.Metrics)]
    public async Task Export_RecordAheadOfTheCollectorsClock_IsRefusedAndCountedOverHttpAndGrpc(string signal)
    {
        long counted = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, own) =>
        {
            if (instrument.Name == Metrics.NamiCollectorRecordsRejected.Name) own.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Interlocked.Add(ref counted, measurement));
        listener.Start();
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, signal + ".duckdb"),
            context.CancellationToken, clock: new FakeTimeProvider(s_now));
        var (allowed, ahead) = (s_now.AddMinutes(4), s_now.AddMinutes(6));
        Assert.IsLessThan(TimeProvider.System.GetUtcNow(), ahead, "The system's clock would find no record ahead of it.");
        byte[] twoRecords = [.. Record(signal, allowed), .. Record(signal, ahead)];

        using var answer = await host.PostProtobufAsync(signal, twoRecords, context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode);
        AssertOneRefused("HTTP", await answer.Content.ReadAsByteArrayAsync(context.CancellationToken));
        AssertOneRefused("gRPC", await host.ExportGrpcAsync(signal, twoRecords, context.CancellationToken));

        void AssertOneRefused(string transport, byte[] response)
        {
            var refused = Signals.PartialSuccess(signal, response);
            Assert.AreEqual(1L, refused?.Rejected, transport);
            Assert.Contains("future clock skew", refused?.Message ?? "", transport);
            Assert.AreEqual(1L, Interlocked.Exchange(ref counted, 0), transport + " adds it to the meter");
        }
    }

    private static byte[] Record(string signal, DateTimeOffset at) => CollectorHost.Encode(signal, signal switch
    {
        Signals.Traces => OtlpData.Traces(TestData.Nanos(at)),
        Signals.Logs => OtlpData.Logs(TestData.Nanos(at)),
        _ => OtlpData.Metrics(TestData.Nanos(at))
    });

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
