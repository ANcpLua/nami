using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using Microsoft.Extensions.Time.Testing;
using Nami.Collector.Storage;
using Nami.IntegrationTests.ClaudeCode;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.IntegrationTests;

/// <summary>
///     The tools never show a credential either. Rows stored before the credential stage ran at ingest stay as they
///     are (ruled: no migration), so the read side passes every string of an answer through the same stage. The
///     test builds such rows: it ingests ordinary telemetry with a placeholder in every text a tool can return, closes
///     the store, turns each placeholder into a made-up token with SQL, behind the stage's back, and then asks all
///     six tools.
/// </summary>
[TestClass]
[TestCategory("Integration")]
[DependsOn(typeof(IngestStoreTests), nameof(IngestStoreTests.Catalog_EmbeddedConstants_MatchRegistrySnapshot))]
public sealed class CredentialReadSideTests(TestContext context)
{
    // No pattern of the stage matches the placeholder, so ingest stores it as sent.
    private const string Placeholder = "ZZPLANTEDZZ";

    // An attribute key that becomes db.password behind the stage's back; at ingest such a key would lose its value.
    private const string KeyPlaceholder = "zzkeyzz";

    // A made-up token in the ghp_ shape, put together from parts so that no line of this file holds a whole token.
    private const string Token = "gh" + "p_" + "SYNTHETICsyntheticSYNTHETIC0123456789";

    private static readonly string[] s_plantedColumns =
    [
        "logs.attributes_json", "logs.body", "logs.service_name", "logs.severity_text", "resource_observations.attributes_json",
        "spans.attributes_json", "spans.events_json", "spans.name", "spans.resource_json", "spans.service_name",
        "spans.status_message"
    ];

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Tools_RowsStoredBeforeTheStage_ReturnNoCredential()
    {
        var answers = await AnswersAfterPlantingAsync(Token, "before-the-stage.duckdb");

        var leaks = answers.Where(static answer => answer.Text.Contains(Token, StringComparison.Ordinal))
            .Select(static answer => answer.Tool).ToArray();
        Assert.IsEmpty(leaks, "these answers return the planted token: " + string.Join(", ", leaks));

        // The rest of each string is still there: the answers were read from the planted rows.
        var all = string.Join('\n', answers.Select(static answer => answer.Text));
        foreach (var rest in new[]
                 {
                     "[REDACTED]-operation", "[REDACTED]-status", "[REDACTED]-route", "[REDACTED]-type",
                     "[REDACTED]-version", "[REDACTED]-body", "[REDACTED]-severity", "[REDACTED]-service"
                 })
            Assert.Contains(rest, all);
        Assert.DoesNotContain("-named", all, "the value of an attribute named like a credential goes whole");
        Assert.HasCount(9, answers);
        Assert.HasCount(1, answers.Where(static answer => answer.Tool.EndsWith("(refusal)", StringComparison.Ordinal)));
    }

    /// <summary>
    ///     Ledger N77. The shapes of the fourth round, in rows stored before their rules existed: a secret named only
    ///     by the place it stands in is not shown either. Each text is planted into every text column and asked for
    ///     through all six tools. Quotes are written as the JSON columns hold them.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    [DataRow("https://hooks.example.test/services/T000/B000/{0}", ArgumentsDisplayName = "Slack webhook path")]
    [DataRow("https://api.example.test/bot123456:{0}/sendMessage", ArgumentsDisplayName = "Telegram bot path")]
    [DataRow("GET /app/home;jsessionid={0} 200", ArgumentsDisplayName = "jsessionid path parameter")]
    [DataRow("<add key='ApiKey' value='{0}' />", ArgumentsDisplayName = ".NET configuration entry")]
    [DataRow("db.example.test:5432:orders:svc:{0}", ArgumentsDisplayName = "pgpass line")]
    [DataRow("DbPwd={0}", ArgumentsDisplayName = "camel-case DbPwd=")]
    [DataRow("requirepass {0}", ArgumentsDisplayName = "redis requirepass")]
    [DataRow("X-Auth: {0}", ArgumentsDisplayName = "X-Auth header")]
    [DataRow("echo -n 'svc:{0}' | base64", ArgumentsDisplayName = "echo user:password piped to base64")]
    [DataRow("{{\\\"kty\\\":\\\"RSA\\\",\\\"d\\\":\\\"{0}\\\",\\\"e\\\":\\\"AQAB\\\"}}", ArgumentsDisplayName = "JWK private exponent")]
    [DataRow("sent Bearer {0} and failed", ArgumentsDisplayName = "Bearer with a lower-case value")]
    public async Task Tools_RowsStoredBeforeARuleOfTheFourthRound_ShowNoSecret(string shape)
    {
        // After a scheme only a value of lower-case letters needed a new rule.
        var secret = shape.Contains("Bearer", StringComparison.Ordinal) ? "zqrnineoooxoookkkk" : "ZQR900X000ZZZZZZ";
        var answers = await AnswersAfterPlantingAsync(string.Format(CultureInfo.InvariantCulture, shape, secret),
            "fourth-round-" + Guid.NewGuid().ToString("N") + ".duckdb", secret);

        var leaks = answers.Where(answer => answer.Text.Contains(secret, StringComparison.Ordinal))
            .Select(static answer => answer.Tool).ToArray();
        Assert.IsEmpty(leaks, "these answers return the planted secret: " + string.Join(", ", leaks));
        Assert.Contains("[REDACTED]", string.Join('\n', answers.Select(static answer => answer.Text)));
    }

    /// <summary>
    ///     A filter is compared with the stored value, which a row stored before the stage holds as sent, while answers
    ///     show it redacted. So a filter on a credential, by its key or by its value, is refused from the request alone:
    ///     a stored secret and a wrong guess get the same answer from every tool.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Filters_OnACredential_CannotTellAStoredSecretFromAWrongGuess()
    {
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            "credential-filter.duckdb");
        await using var store = new DuckDbStore(path, timeProvider: new FakeTimeProvider(TestData.s_now));
        var time = TestData.Nanos(TestData.s_now.AddMinutes(-5));
        var traceId = 1.ToString("x32", CultureInfo.InvariantCulture);
        // Written straight into the store, as a row from before the stage holds it.
        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, TraceId = traceId,
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture), Name = "login", Kind = 2,
                StartTimeUnixNano = time, EndTimeUnixNano = time + 1_000_000, DurationNs = 1_000_000, StatusCode = 2,
                ServiceName = "auth", AttributesJson = $$"""{"db.password":"hunter2","note":"{{Token}}"}""",
                ResourceJson = $$"""{"service.name":"auth","db.password":"hunter2","note":"{{Token}}"}"""
            }
        ]), context.CancellationToken);

        var tools = new NamiToolService(store);
        var sessionId = "00000000-0000-4000-8000-0000000000aa";
        await store.InsertLogsAsync(
        [
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-cred-1",
                SessionId = sessionId, TimeUnixNano = time, ObservedTimeUnixNano = time, SeverityNumber = 9,
                EventName = "api_request", Body = "\"claude_code.api_request\"", ServiceName = "auth",
                AttributesJson = $$"""{"gen_ai.agent.name":"{{Token}}","db.password":"hunter2","note":"{{Token}}"}""",
                ResourceJson = $$"""{"service.name":"auth","db.password":"hunter2","note":"{{Token}}"}"""
            },
            new LogStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId, LogId = "log-cred-2",
                SessionId = Token, TimeUnixNano = time, ObservedTimeUnixNano = time, SeverityNumber = 9,
                EventName = "api_request", Body = "\"claude_code.api_request\"", ServiceName = "auth",
                AttributesJson = """{"gen_ai.agent.name":"worker"}""",
                ResourceJson = """{"service.name":"auth"}"""
            }
        ], context.CancellationToken);

        using var first = JsonDocument.Parse("{}");
        var snapshotId = (await tools.InvokeAsync("sources_status", first.RootElement, ProjectScope.DefaultProjectId,
            context.CancellationToken)).Content.GetProperty("snapshot_id").GetString();
        var frozen = await store.ReadSnapshotAsync(ProjectScope.DefaultProjectId, snapshotId!, context.CancellationToken);
        foreach (var (key, stored, wrong) in new[] { ("db.password", "hunter2", "hunter3"), ("note", Token, Token + "0") })
        {
            foreach (var (tool, input) in new (string, JsonObject)[]
                     {
                         ("sources_status", new JsonObject()), ("errors_recent", new JsonObject()),
                         ("traces_slowest", new JsonObject()), ("changes_recent", new JsonObject()),
                         ("logs_search", new JsonObject { ["query"] = "login" }),
                         ("traces_get", new JsonObject { ["trace_id"] = traceId }),
                         ("sessions_search", new JsonObject()),
                         ("sessions_get", new JsonObject { ["session_id"] = sessionId })
                     })
            {
                var guess = await AskWithFilter(tools, tool, input, snapshotId!, key, stored);
                var miss = await AskWithFilter(tools, tool, input, snapshotId!, key, wrong);
                Assert.AreEqual(miss.Content.GetRawText(), guess.Content.GetRawText(),
                    $"{tool} tells a stored {key} from a wrong guess");
                Assert.IsTrue(guess.IsError, $"{tool} answered a filter on {key}: {guess.Content.GetRawText()}");
                Assert.AreEqual("attributes", guess.Content.GetProperty("field").GetString());
                Assert.DoesNotContain(stored, guess.Content.GetRawText());
            }
        }

        // Top-level shorthand filters on session tools (sessions_get.session_id, sessions_search.session_id,
        // sessions_search.agent_name) must refuse credentials identically on both SQL and frozen-snapshot paths.
        foreach (var (tool, field, stored, wrong) in new[]
                 {
                     ("sessions_get", "session_id", Token, Token + "0"),
                     ("sessions_search", "session_id", Token, Token + "0"),
                     ("sessions_search", "agent_name", Token, Token + "0")
                 })
        {
            using var guessDoc = JsonDocument.Parse(new JsonObject { [field] = stored, ["snapshot_id"] = snapshotId }.ToJsonString());
            using var missDoc = JsonDocument.Parse(new JsonObject { [field] = wrong, ["snapshot_id"] = snapshotId }.ToJsonString());

            var liveGuess = await tools.InvokeAsync(tool, guessDoc.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
            var liveMiss = await tools.InvokeAsync(tool, missDoc.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
            Assert.IsTrue(liveGuess.IsError, $"{tool}.{field} answered a credential filter: {liveGuess.Content.GetRawText()}");
            Assert.AreEqual(field, liveGuess.Content.GetProperty("field").GetString());
            Assert.AreEqual(liveMiss.Content.GetRawText(), liveGuess.Content.GetRawText(), $"{tool}.{field} live oracle");
            Assert.DoesNotContain(stored, liveGuess.Content.GetRawText());

            var frozenGuess = ToolOracle.Run(tool, frozen, guessDoc.RootElement);
            var frozenMiss = ToolOracle.Run(tool, frozen, missDoc.RootElement);
            Assert.IsTrue(frozenGuess.IsError, $"{tool}.{field} frozen answered a credential filter");
            Assert.AreEqual(field, frozenGuess.Content.GetProperty("field").GetString());
            Assert.AreEqual(frozenMiss.Content.GetRawText(), frozenGuess.Content.GetRawText(), $"{tool}.{field} frozen oracle");
            Assert.AreEqual(liveGuess.Content.GetRawText(), frozenGuess.Content.GetRawText(), $"{tool}.{field} live vs frozen");
        }
    }

    /// <summary>An attribute filter whose key hints at a social security number refuses an undated SVNR value too.</summary>
    [TestMethod]
    public async Task Filters_OnKeyHintedPersonalNumber_AreRefused()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var tools = new NamiToolService(store);
        using var document = JsonDocument.Parse("""{"attributes":[{"key":"employee.svnr","value":"1002013280"}]}""");

        var result = await tools.InvokeAsync("sources_status", document.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);

        Assert.IsTrue(result.IsError, result.Content.GetRawText());
        Assert.AreEqual("attributes", result.Content.GetProperty("field").GetString());
        Assert.DoesNotContain("1002013280", result.Content.GetRawText());
    }

    /// <summary>Context fields (seen_elsewhere) and truncated pre-stage messages/diagnostics never leak credentials.</summary>
    [TestMethod]
    public async Task SeenElsewhereAndTruncatedPreStageFields_AreRedacted()
    {
        await using var store = new DuckDbStore(":memory:", timeProvider: new FakeTimeProvider(TestData.s_now));
        var time = TestData.Nanos(TestData.s_now.AddMinutes(-5));
        var straddlingMessage = new string('a', 1004) + " " + Token;
        var straddlingDiagnostic = $"Program.cs(1,1): warning NAMI001: {new string('b', 459)} {Token}";
        await store.EnqueueAsync(new SpanBatch(
        [
            new SpanStorageRow
            {
                ProjectId = ProjectScope.DefaultProjectId,
                TraceId = 1.ToString("x32", CultureInfo.InvariantCulture),
                SpanId = 1.ToString("x16", CultureInfo.InvariantCulture),
                Name = "legacy-job",
                Kind = 1,
                StartTimeUnixNano = time,
                EndTimeUnixNano = time + 1_000_000,
                DurationNs = 1_000_000,
                StatusCode = 2,
                StatusMessage = straddlingMessage,
                ServiceName = "legacy",
                AttributesJson = $$"""{"custom.{{Token}}":"FindMeJob"}""",
                ResourceJson = $$"""{"service.name":"legacy","nami.build.diagnostic.count":{"kind":"int","value":"1"},"nami.build.diagnostics":["{{straddlingDiagnostic}}"]}"""
            }
        ]), context.CancellationToken);
        var tools = new NamiToolService(store);

        using var elsewhereInput = JsonDocument.Parse("""{"names":["FindMeJob"]}""");
        var elsewhere = await tools.InvokeAsync("interfaces_status", elsewhereInput.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.IsFalse(elsewhere.IsError, elsewhere.Content.GetRawText());
        Assert.DoesNotContain("ghp_SYNTHETIC", elsewhere.Content.GetRawText());
        Assert.Contains("[REDACTED]", elsewhere.Content.GetProperty("seen_elsewhere").GetRawText());

        using var statusInput = JsonDocument.Parse("{}");
        var status = await tools.InvokeAsync("interfaces_status", statusInput.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.IsFalse(status.IsError, status.Content.GetRawText());
        Assert.DoesNotContain("ghp_SYNTHETIC", status.Content.GetRawText());

        using var instInput = JsonDocument.Parse("""{"service":"legacy"}""");
        var inst = await tools.InvokeAsync("instrumentation_status", instInput.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
        Assert.IsFalse(inst.IsError, inst.Content.GetRawText());
        Assert.DoesNotContain("ghp_SYNTHETIC", inst.Content.GetRawText());
    }

    private async Task<ToolRunResult> AskWithFilter(NamiToolService tools, string tool, JsonObject input, string snapshotId,
        string key, string value)
    {
        var request = (JsonObject)input.DeepClone();
        request["snapshot_id"] = snapshotId;
        request["attributes"] = new JsonArray(new JsonObject { ["key"] = key, ["value"] = value });
        using var document = JsonDocument.Parse(request.ToJsonString());
        return await tools.InvokeAsync(tool, document.RootElement, ProjectScope.DefaultProjectId, context.CancellationToken);
    }

    // Stores ordinary rows with a placeholder, turns the placeholder into the planted text behind the stage's back
    // and asks every tool. proof is what the planted columns must then hold.
    private async Task<List<(string Tool, string Text)>> AnswersAfterPlantingAsync(string planted, string file, string? proof = null)
    {
        proof ??= planted;
        var clock = new FakeTimeProvider(TestData.s_now);
        var path = Path.Combine(
            context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory"),
            file);
        var time = TestData.Nanos(TestData.s_now.AddSeconds(-2));
        var traceId = 1.ToString("x32", CultureInfo.InvariantCulture);
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            await StorageTestData.SeedTraces(store, Traces(time), context.CancellationToken);
            await StorageTestData.SeedLogs(store, Logs(time, traceId), clock, context.CancellationToken);
            Assert.HasCount(1, (await store.ReadSnapshotAsync("default", ct: context.CancellationToken)).Spans);
        }

        Plant(path, planted);
        var stored = StoredRows.ColumnsContaining(path, proof);
        foreach (var column in s_plantedColumns)
            Assert.IsGreaterThan(0L, stored.GetValueOrDefault(column), column + " holds no planted text, so the test proves nothing there");

        clock.Advance(TimeSpan.FromSeconds(1));
        var answers = new List<(string Tool, string Text)>();
        await using (var store = new DuckDbStore(path, timeProvider: clock))
        {
            foreach (var (tool, input) in new (string, JsonObject)[]
                     {
                         ("sources_status", new JsonObject()), ("errors_recent", new JsonObject()),
                         ("traces_slowest", new JsonObject()), ("changes_recent", new JsonObject()),
                         ("logs_search", new JsonObject { ["query"] = "order" }),
                         ("traces_get", new JsonObject { ["trace_id"] = traceId }),
                         ("sessions_search", new JsonObject()),
                         ("sessions_get", new JsonObject { ["session_id"] = "session-read-side" }),
                         // A refusal echoes its input.
                         ("traces_slowest", new JsonObject { ["fields"] = new JsonArray("token=" + Token) })
                     })
            {
                using var document = JsonDocument.Parse(input.ToJsonString());
                var result = await new NamiToolService(store).InvokeAsync(tool, document.RootElement,
                    ProjectScope.DefaultProjectId, context.CancellationToken);
                answers.Add((tool + (result.IsError ? " (refusal)" : ""), result.Content.GetRawText()));
            }
        }

        return answers;
    }

    private static string Traces(ulong time)
    {
        var traces = JsonNode.Parse(OtlpData.Traces(time, service: Placeholder + "-service", exceptionEvent: true, error: true,
            operation: Placeholder + "-operation",
            attributes: new JsonArray(OtlpData.Attribute("http.route", Placeholder + "-route"),
                OtlpData.Attribute("db." + KeyPlaceholder, Placeholder + "-named"))))!;
        var resource = traces["resourceSpans"]![0]!["resource"]!["attributes"]!.AsArray();
        resource.Add((JsonNode)OtlpData.Attribute("service.version", Placeholder + "-version"));
        var span = traces["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        span["status"]!["message"] = Placeholder + "-status";
        span["events"]![0]!["attributes"] = new JsonArray(OtlpData.Attribute("exception.type", Placeholder + "-type"));
        return traces.ToJsonString();
    }

    private static string Logs(ulong time, string traceId)
    {
        var logs = JsonNode.Parse(OtlpData.Logs(time, "order " + Placeholder + "-body", service: Placeholder + "-service",
            trace: traceId, span: 1.ToString("x16", CultureInfo.InvariantCulture), sessionId: "session-read-side"))!;
        var record = logs["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]![0]!;
        record["severityText"] = Placeholder + "-severity";
        record["attributes"] = new JsonArray(
            OtlpData.Attribute("session.id", "session-read-side"),
            OtlpData.Attribute("gen_ai.agent.name", Placeholder + "-agent"),
            OtlpData.Attribute("http.route", Placeholder + "-route"));
        return logs.ToJsonString();
    }

    /// <summary>Replaces the placeholder with the token in every text and JSON column of every table.</summary>
    private static void Plant(string path, string planted)
    {
        using var connection = new DuckDBConnection($"DataSource={path}");
        connection.Open();
        var columns = new List<(string Table, string Column)>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = """
                SELECT table_name, column_name FROM duckdb_columns()
                WHERE database_name = current_database() AND schema_name = 'main' AND NOT internal
                  AND (data_type LIKE 'VARCHAR%' OR data_type = 'JSON')
                ORDER BY table_name, column_index
                """;
            using var reader = list.ExecuteReader();
            while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (table, column) in columns)
        {
            var name = CredentialShapeTests.Quote(column);
            using var update = connection.CreateCommand();
            // CA2100: the names are this store's own tables and columns, read from its catalog above.
            update.CommandText = $"UPDATE {CredentialShapeTests.Quote(table)} SET {name} = replace(CAST({name} AS VARCHAR), $1, $2) " +
                                 $"WHERE contains(CAST({name} AS VARCHAR), $1)";
            update.Parameters.Add(new DuckDBParameter { Value = Placeholder });
            update.Parameters.Add(new DuckDBParameter { Value = planted });
            update.ExecuteNonQuery();
            update.Parameters.Clear();
            update.Parameters.Add(new DuckDBParameter { Value = KeyPlaceholder });
            update.Parameters.Add(new DuckDBParameter { Value = "password" });
            update.ExecuteNonQuery();
        }
    }
}
