using System.Text.Json;
using Nami.Collector.Storage;

namespace Nami.UnitTests.Collector;

/// <summary>
///     Focused pure unit tests for <see cref="DuckDbStoreLogic" /> covering batch invariants, schema matching,
///     watermark bounds, trace ranking, log query matching, hosted metric stream folding, instrumentation candidate
///     aggregation, and session ID serialization without opening DuckDB.
/// </summary>
[TestClass]
[TestCategory("Fast")]
public sealed class DuckDbStoreLogicTests
{
    private const string Project = "default";

    [TestMethod]
    public void ValidateSpanBounds_CatchesInvertedBoundsAndMismatchedDuration_AcceptsConsistentBatch()
    {
        Assert.IsNull(DuckDbStoreLogic.ValidateSpanBounds([
            MakeSpan("t1", "s1", start: 100, end: 100, duration: 0),
            MakeSpan("t1", "s2", start: 100, end: 250, duration: 150)
        ]));

        Assert.AreEqual(
            "Span end time must not precede its start.",
            DuckDbStoreLogic.ValidateSpanBounds([MakeSpan("t1", "s1", start: 200, end: 100, duration: 0)]));

        Assert.AreEqual(
            "Span duration must equal its end time minus its start time.",
            DuckDbStoreLogic.ValidateSpanBounds([MakeSpan("t1", "s1", start: 100, end: 250, duration: 149)]));
    }

    [TestMethod]
    public void FoldRepeatedSpans_PreservesFirstSlotAndLastNonNullServiceName_WithoutCopyingUniqueBatch()
    {
        SpanStorageRow[] unique =
        [
            MakeSpan("t1", "s1", service: "checkout", name: "first"),
            MakeSpan("t1", "s2", service: "billing", name: "second")
        ];
        Assert.AreSame(unique, DuckDbStoreLogic.FoldRepeatedSpans(unique));

        SpanStorageRow[] repeated =
        [
            MakeSpan("t1", "s1", service: "checkout", name: "v1"),
            MakeSpan("t1", "s2", service: "billing", name: "middle"),
            MakeSpan("t1", "s1", service: null, name: "v2"),
            MakeSpan("t1", "s1", service: "payments", name: "v3"),
            MakeSpan("t1", "s1", service: null, name: "v4")
        ];

        var folded = DuckDbStoreLogic.FoldRepeatedSpans(repeated);
        Assert.HasCount(2, folded);
        Assert.AreEqual("s1", folded[0].SpanId);
        Assert.AreEqual("v4", folded[0].Name);
        Assert.AreEqual("payments", folded[0].ServiceName);
        Assert.AreEqual("s2", folded[1].SpanId);
        Assert.AreEqual("middle", folded[1].Name);
    }

    [TestMethod]
    public void HasUniqueLogKeys_And_HasUniqueObservationKeys_DetectNullsAndDuplicates()
    {
        Assert.IsTrue(DuckDbStoreLogic.HasUniqueLogKeys([MakeLog("p1", "l1")]));
        Assert.IsFalse(DuckDbStoreLogic.HasUniqueLogKeys([MakeLog("p1", null!)]));
        Assert.IsTrue(DuckDbStoreLogic.HasUniqueLogKeys([MakeLog("p1", "l1"), MakeLog("p2", "l1")]));
        Assert.IsFalse(DuckDbStoreLogic.HasUniqueLogKeys([MakeLog("p1", "l1"), MakeLog("p1", "l1")]));

        Assert.IsTrue(DuckDbStoreLogic.HasUniqueObservationKeys([MakeObservation("p1", "s1", "o1")]));
        Assert.IsFalse(DuckDbStoreLogic.HasUniqueObservationKeys([MakeObservation("p1", "s1", null!)]));
        Assert.IsTrue(DuckDbStoreLogic.HasUniqueObservationKeys([
            MakeObservation("p1", "s1", "o1"),
            MakeObservation("p1", "s2", "o1")
        ]));
        Assert.IsFalse(DuckDbStoreLogic.HasUniqueObservationKeys([
            MakeObservation("p1", "s1", "o1"),
            MakeObservation("p1", "s1", "o1")
        ]));
    }

    [TestMethod]
    public void SchemaMatching_NormalizesTypesDefaultsIndexExpressionsAndQuoting()
    {
        Assert.AreEqual("VARCHAR", DuckDbStoreLogic.NormalizeDuckDbType("  varchar(255) "));
        Assert.AreEqual("TIMESTAMPTZ", DuckDbStoreLogic.NormalizeDuckDbType("timestamp with time zone"));
        Assert.AreEqual("TIMESTAMP", DuckDbStoreLogic.NormalizeDuckDbType("TIMESTAMP WITHOUT TIME ZONE"));
        Assert.AreEqual("UBIGINT", DuckDbStoreLogic.NormalizeDuckDbType("ubigint"));

        Assert.IsTrue(DuckDbStoreLogic.DefaultsMatch("CAST(uuid() AS VARCHAR)", "(uuid()::varchar)"));
        Assert.IsTrue(DuckDbStoreLogic.DefaultsMatch(null, null));
        Assert.IsFalse(DuckDbStoreLogic.DefaultsMatch("0", null));
        Assert.IsFalse(DuckDbStoreLogic.DefaultsMatch("0", "1"));

        Assert.AreSequenceEqual(
            ["name", "project_id"],
            DuckDbStoreLogic.ParseDuckDbIndexExpressions("""['"name"', project_id]"""));
        Assert.IsEmpty(DuckDbStoreLogic.ParseDuckDbIndexExpressions("[]"));

        Assert.AreEqual("it''s ''quoted''", DuckDbStoreLogic.EscapeSqlLiteral("it's 'quoted'"));
        Assert.AreEqual("\"a\"\"b\"", DuckDbStoreLogic.QuoteIdentifier("a\"b"));
        Assert.IsTrue(DuckDbStoreLogic.IsPrimaryKeyViolation("Constraint Error: Duplicate key \"id: 1\" violates primary key constraint."));
        Assert.IsFalse(DuckDbStoreLogic.IsPrimaryKeyViolation("Out of Memory Error"));

        var expectedTable = new DuckDbExpectedTable(
            "items",
            [new DuckDbExpectedColumn("id", "VARCHAR", Required: true, DefaultSql: null, PrimaryKeyOrdinal: 0)],
            [
                new DuckDbExpectedIndex("idx_items_unique", Unique: true, ["id"]),
                new DuckDbExpectedIndex("idx_items_nonunique", Unique: false, ["id"])
            ]);
        Assert.IsTrue(DuckDbStoreLogic.TableColumnsMatch(
            [new DuckDbStoreLogic.ActualColumn("id", "VARCHAR(64)", Nullable: false, Default: null)],
            expectedTable));
        Assert.IsFalse(DuckDbStoreLogic.TableColumnsMatch(
            [new DuckDbStoreLogic.ActualColumn("id", "VARCHAR", Nullable: true, Default: null)],
            expectedTable));

        var onlyUnique = new Dictionary<string, DuckDbStoreLogic.ActualIndex>(StringComparer.Ordinal)
        {
            ["idx_items_unique"] = new("items", Unique: true, ["id"])
        };
        Assert.IsFalse(DuckDbStoreLogic.IndexesMatch(onlyUnique, expectedTable, allowMissingNonUniqueIndexes: false));
        Assert.IsTrue(DuckDbStoreLogic.IndexesMatch(onlyUnique, expectedTable, allowMissingNonUniqueIndexes: true));

        var onlyNonUnique = new Dictionary<string, DuckDbStoreLogic.ActualIndex>(StringComparer.Ordinal)
        {
            ["idx_items_nonunique"] = new("items", Unique: false, ["id"])
        };
        Assert.IsFalse(DuckDbStoreLogic.IndexesMatch(onlyNonUnique, expectedTable, allowMissingNonUniqueIndexes: true));
    }

    [TestMethod]
    public void ComputeWatermarks_And_SignalWindowEnd_RespectServiceFilterAndClampEnd()
    {
        SignalWatermarkRow[] rows =
        [
            new() { ProjectId = Project, ServiceName = "api", Signal = "traces", LastSeenUnixNano = 500, WatermarkUnixNano = 500 },
            new() { ProjectId = Project, ServiceName = "worker", Signal = "traces", LastSeenUnixNano = 900, WatermarkUnixNano = 900 },
            new() { ProjectId = Project, ServiceName = "api", Signal = "logs", LastSeenUnixNano = 1_200, WatermarkUnixNano = 1_200 }
        ];

        var all = DuckDbStoreLogic.ComputeWatermarks(rows, service: null);
        Assert.AreEqual(900UL, all["traces"]);
        Assert.AreEqual(1_200UL, all["logs"]);

        var apiOnly = DuckDbStoreLogic.ComputeWatermarks(rows, service: "api");
        Assert.AreEqual(500UL, apiOnly["traces"]);
        Assert.AreEqual(1_200UL, apiOnly["logs"]);

        Assert.AreEqual(500UL, DuckDbStoreLogic.SignalWindowEnd(1_000UL, apiOnly, "traces"));
        Assert.AreEqual(1_000UL, DuckDbStoreLogic.SignalWindowEnd(1_000UL, apiOnly, "logs"));
        Assert.AreEqual(1_000UL, DuckDbStoreLogic.SignalWindowEnd(1_000UL, apiOnly, "metrics"));
    }

    [TestMethod]
    public void RankSlowTraceCandidates_FiltersRootsStatusTieBreaksAndCapsLimit()
    {
        QueryAttributeFilter[] filters = [new("tier", "gold")];
        DuckDbStoreLogic.SlowTraceSpanCandidate[] candidates =
        [
            // Trace B: 500ns, orphaned root (rootMissing=true), status=error, matches filter on child.
            new("trace-b", "s2", "missing-parent", "orphan-root", 1_000, 1_500, 1, "api", null, """{"tier":"gold"}""", null),
            new("trace-b", "s3", "s2", "child", 1_100, 1_500, 2, "api", null, null, null),
            // Trace A: 500ns tie with trace-b -> trace-a sorts first by TraceId ASC, has 2 roots.
            new("trace-a", "r1", null, "root-a", 1_000, 1_500, 1, "api", null, """{"tier":"gold"}""", null),
            new("trace-a", "r2", null, "root-a-2", 1_050, 1_200, 0, "api", null, null, null),
            // Trace C: 900ns, matches filter, fastest-to-surface slowest trace, unset status.
            new("trace-c", "c1", null, "slowest", 1_000, 1_900, 0, "api", null, """{"tier":"gold"}""", null),
            // Trace D: wrong attribute value -> excluded.
            new("trace-d", "d1", null, "excluded", 1_000, 5_000, 2, "api", null, """{"tier":"silver"}""", null),
            // Trace E: starts outside window (< 1_000) -> excluded.
            new("trace-e", "e1", null, "too-early", 900, 5_000, 1, "api", null, """{"tier":"gold"}""", null)
        ];

        var (traces, matchedCount) = DuckDbStoreLogic.RankSlowTraceCandidates(
            candidates, service: "api", filters, operation: null, limit: 2, startNano: 1_000, tracesEnd: 2_000);

        Assert.AreEqual(3, matchedCount);
        Assert.HasCount(2, traces);
        Assert.AreEqual(("trace-c", "slowest", 900UL, "unset", false, 1L),
            (traces[0].TraceId, traces[0].Operation, traces[0].ElapsedNs, traces[0].Status, traces[0].RootMissing, traces[0].RootCount));
        Assert.AreEqual(("trace-a", "root-a", 500UL, "ok", false, 2L),
            (traces[1].TraceId, traces[1].Operation, traces[1].ElapsedNs, traces[1].Status, traces[1].RootMissing, traces[1].RootCount));

        var (onlyOrphan, orphanCount) = DuckDbStoreLogic.RankSlowTraceCandidates(
            candidates, service: "api", filters, operation: "orphan-root", limit: 10, startNano: 1_000, tracesEnd: 2_000);
        Assert.AreEqual(1, orphanCount);
        var orphan = Assert.ContainsSingle(onlyOrphan);
        Assert.IsTrue(orphan.RootMissing);
        Assert.AreEqual("error", orphan.Status);
        Assert.AreEqual(0L, orphan.RootCount);
    }

    [TestMethod]
    public void LogMatchesQuery_MatchesTypedBodyAndExceptionFallbacks()
    {
        Assert.IsTrue(DuckDbStoreLogic.LogMatchesQuery(
            "4242", """{"type":"int","value":"4242"}""", carriesException: false, exceptionSearchJson: null));

        Assert.IsTrue(DuckDbStoreLogic.LogMatchesQuery(
            "SqlTimeout", "\"plain\"", carriesException: true,
            """{"exception.type":"SqlTimeoutException","exception.message":"deadlock"}"""));

        Assert.IsTrue(DuckDbStoreLogic.LogMatchesQuery(
            "HTTP_503", "\"plain\"", carriesException: true,
            """{"exception.type":null,"error.type":"HTTP_503"}"""));

        Assert.IsTrue(DuckDbStoreLogic.LogMatchesQuery(
            "exception", "\"plain\"", carriesException: true,
            """{"exception.type":null,"error.type":null}"""));

        Assert.IsFalse(DuckDbStoreLogic.LogMatchesQuery(
            "exception", "\"plain\"", carriesException: false,
            """{"exception.type":null,"error.type":null}"""));
    }

    [TestMethod]
    public void PrepareNewestStreams_And_SelectNewestStreamNews_KeepsFirstOnTieDropsUnobservedAndCountsHostedGrowth()
    {
        var utc = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var now = new Moment(utc, utc - DateTimeOffset.UnixEpoch);
        var monthStart = now.MonthUnixNano;

        MetricSeriesRow[] series =
        [
            MakeSeries("s-new", description: "short"),
            MakeSeries("s-grow", description: "longer description for growth"),
            MakeSeries("s-stale", description: "stale"),
            MakeSeries("s-unobserved", description: "no points")
        ];
        MetricObservationRow[] observations =
        [
            // Tie on s-new: first observation ("o-first") stands.
            MakeObservation(Project, "s-new", "o-first", time: monthStart + 100, dataJson: """{"v":1}"""),
            MakeObservation(Project, "s-new", "o-tie", time: monthStart + 100, dataJson: """{"v":2}"""),
            // Newer observation on s-grow replaces existing held value.
            MakeObservation(Project, "s-grow", "o-old", time: monthStart + 50, dataJson: """{"v":1}"""),
            MakeObservation(Project, "s-grow", "o-new", time: monthStart + 200, dataJson: """{"v":1234567890}"""),
            // Older observation than held on s-stale -> not stored.
            MakeObservation(Project, "s-stale", "o-stale", time: monthStart + 10, dataJson: """{"v":1}""")
        ];

        var prepared = DuckDbStoreLogic.PrepareNewestStreams(series, observations);
        Assert.HasCount(3, prepared.PersistedSeries);
        Assert.AreEqual("o-first", prepared.NewestByStream["s-new"].ObservationId);
        Assert.AreEqual("o-new", prepared.NewestByStream["s-grow"].ObservationId);

        var held = new Dictionary<string, StreamSize>(StringComparer.Ordinal)
        {
            ["s-grow"] = new(monthStart + 100, 10, 5),
            ["s-stale"] = new(monthStart + 50, 10_000, 10_000)
        };
        var news = DuckDbStoreLogic.SelectNewestStreamNews(prepared, held, now);

        Assert.HasCount(2, news.Values);
        Assert.AreSequenceEqual(["o-first", "o-new"],
            news.Values.Select(static v => v.ObservationId).Order(StringComparer.Ordinal).ToArray());
        Assert.AreSequenceEqual(["s-grow"], news.Replaced);
        Assert.AreEqual(1L, news.Records, "Only the new stream counts a monthly record; in-month replacement counts 0 records.");
        Assert.IsGreaterThan(0L, news.Bytes);
    }

    [TestMethod]
    public void AggregateInstrumentationCandidates_And_OrderAndCapSdks_RanksTopThreeSamplesAndCapsMostRecentSdks()
    {
        const string SdkResource =
            """{"telemetry.sdk.name":"opentelemetry","telemetry.sdk.version":"1.22.0","telemetry.sdk.language":"dotnet","service.version":"2.0.0"}""";
        DuckDbStoreLogic.InstrumentationRecordCandidate[] candidates =
        [
            new("App.Http", "1.0", null, 100, null, null, """{"event.name":"b","env":"prod"}""", SdkResource, null),
            new("App.Http", "1.0", null, 200, null, null, """{"event.name":"a","env":"prod"}""", SdkResource, null),
            new("App.Http", "1.0", null, 300, null, null, """{"event.name":"a","env":"prod"}""", SdkResource, null),
            new("App.Http", "1.0", null, 400, null, null, """{"event.name":"c","env":"prod"}""", SdkResource, null),
            new("App.Http", "1.0", null, 500, null, null, """{"event.name":"d","env":"prod"}""", SdkResource, null),
            // Excluded by scopePrefix, but its SDK sighting is still recorded (matches SQL path).
            new("Other.Scope", "1.0", null, 600, null, null, """{"event.name":"x","env":"prod"}""",
                """{"telemetry.sdk.name":"other-sdk"}""", null),
            // Excluded by attribute filter -> neither scope nor SDK recorded.
            new("App.Http", "1.0", null, 700, null, null, """{"event.name":"z","env":"dev"}""",
                """{"telemetry.sdk.name":"filtered-out"}""", null)
        ];

        var (scopes, sdks) = DuckDbStoreLogic.AggregateInstrumentationCandidates(
            "logs", candidates, [new QueryAttributeFilter("env", "prod")], scopePrefix: "App.",
            includeInstruments: false, resolveLogEventName: true);

        var scope = Assert.ContainsSingle(scopes);
        Assert.AreEqual(5L, scope.RecordCount);
        Assert.AreEqual(500UL, scope.LastSeenUnixNano);
        Assert.IsNotNull(scope.SampleNames);
        Assert.AreSequenceEqual(["a", "b", "c"], scope.SampleNames);
        Assert.HasCount(2, sdks);
        Assert.IsTrue(sdks.ContainsKey(new ObservedSdkCandidate("other-sdk", null, null, null)));
        Assert.IsFalse(sdks.ContainsKey(new ObservedSdkCandidate("filtered-out", null, null, null)));

        var manySdks = new Dictionary<ObservedSdkCandidate, ulong>();
        for (var i = 0; i < DuckDbStoreLogic.MaxObservedResourceSdks + 3; i++)
            manySdks[new ObservedSdkCandidate("sdk", $"1.{i:D2}", null, null)] = (ulong)(i + 1);

        var (ordered, truncated) = DuckDbStoreLogic.OrderAndCapSdks(manySdks);
        Assert.IsTrue(truncated);
        Assert.HasCount(DuckDbStoreLogic.MaxObservedResourceSdks, ordered);
        Assert.AreEqual("1.18", ordered[0].TelemetrySdkVersion);
    }

    [TestMethod]
    public void SerializeCandidateSessionIdsJson_DeduplicatesAndReturnsNullWhenEmpty()
    {
        Assert.IsNull(DuckDbStoreLogic.SerializeCandidateSessionIdsJson([], []));

        SessionLogCandidate[] logs =
        [
            new("l1", "sess-1", 10, "api", null, null, null, null, null, null),
            new("l2", "sess-\"quoted\"", 20, "api", null, null, null, null, null, null)
        ];
        SessionSpanCandidate[] spans =
        [
            new("s1", "t1", "sess-1", 10, 20, 10, 1, null, "op", "api", "chat", null, null, null, null, null, null, null, null),
            new("s2", "t1", "sess-2", 10, 20, 10, 1, null, "op", "api", "chat", null, null, null, null, null, null, null, null)
        ];

        var json = DuckDbStoreLogic.SerializeCandidateSessionIdsJson(logs, spans);
        Assert.IsNotNull(json);
        using var doc = JsonDocument.Parse(json);
        var values = doc.RootElement.EnumerateArray().Select(static e => e.GetString()).Order(StringComparer.Ordinal).ToArray();
        Assert.AreSequenceEqual(["sess-\"quoted\"", "sess-1", "sess-2"], values);
    }

    private static SpanStorageRow MakeSpan(
        string traceId, string spanId, ulong start = 100, ulong end = 200, ulong duration = 100,
        string? service = "api", string name = "op") => new()
    {
        ProjectId = Project,
        TraceId = traceId,
        SpanId = spanId,
        Name = name,
        Kind = 1,
        StartTimeUnixNano = start,
        EndTimeUnixNano = end,
        DurationNs = duration,
        StatusCode = 0,
        ServiceName = service
    };

    private static LogStorageRow MakeLog(string projectId, string logId) => new()
    {
        ProjectId = projectId,
        LogId = logId,
        SeverityNumber = 9
    };

    private static MetricSeriesRow MakeSeries(string seriesId, string description) => new()
    {
        ProjectId = Project,
        SeriesId = seriesId,
        MetricName = "demo.metric",
        MetricKind = 1,
        Temporality = 2,
        IsMonotonic = 0,
        Description = description,
        ServiceName = "api",
        FirstSeenUnixNano = 1,
        LastSeenUnixNano = 1,
        InstrumentId = "inst-1"
    };

    private static MetricObservationRow MakeObservation(
        string projectId, string seriesId, string observationId, ulong time = 100, string dataJson = "{}") => new()
    {
        ProjectId = projectId,
        SeriesId = seriesId,
        ObservationId = observationId,
        MeasurementId = "m1",
        TimeUnixNano = time,
        DataJson = dataJson
    };
}
