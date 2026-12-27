using System.Buffers.Text;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nami.ApiKeys;
using Nami.Collector.Ingestion;
using Nami.Collector.Ingestion.Configuration;
using Nami.Collector.Storage;
using Nami.Hosting;
using Nami.Telemetry;

namespace Nami.UnitTests.Hosting;

/// <summary>
///     Unit regressions for Track 3 edge hardening: <see cref="HostedTurn" /> quota ownership,
///     zero-allocation <see cref="CredentialRedaction" /> JWT parsing, <see cref="SelfTelemetryCredential" />,
///     <see cref="CollectorKestrelExtensions" /> IPv4-mapped IPv6 unmapping,
///     <see cref="OtlpApiKeyValidator.ResolveAsync" /> whitespace guard, and
///     <see cref="OtlpRequestNamesMiddleware" /> frozen loopback lookup.
/// </summary>
[TestClass]
[TestCategory("Fast")]
public sealed class EdgeHardeningUnitTests(TestContext context)
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task HostedTurn_DisposeWithoutMarkStarted_DoesNotChargeQuotaAndReleasesSemaphores()
    {
        var clock = new FixedClock(s_now);
        var options = new HostedOptions { Mode = "on" };
        var project = new HostedProject(ProjectCount.Of(new ProjectRow
        {
            ProjectId = "p_unit_turn",
            ReadKeyHash = HostedProjects.Hash("read-key"),
            IngestKeyHash = HostedProjects.Hash("send-key"),
            CreatedUnixNano = (ulong)(s_now - DateTimeOffset.UnixEpoch).Ticks * 100,
            CreatedRunningNano = 0,
            LastAskedDay = 0,
            LastSentDay = 0,
            UsageMonth = (s_now.Year * 12) + s_now.Month,
            MonthRecords = 0,
            MonthBytes = 0,
            Deleting = 0
        }, [], [], new Moment(s_now, TimeSpan.Zero)));
        var projects = new HostedProjects(options, [project], clock);

        // Enter a turn and dispose it without calling MarkStarted (cancelled in queue or unauthorized).
        var unstarted = await HostedTurn.WaitAsync(projects, project.Id, context.CancellationToken);
        Assert.IsNotNull(unstarted);
        Assert.IsNull(unstarted.Refusal);
        unstarted.Dispose();

        Assert.AreEqual(HostedLimits.CallUnits, project.Count.Calls.Left, 1e-9,
            "An unstarted turn must not decrement call quota.");

        // Semaphores must be released: another turn enters immediately without blocking.
        var started = await HostedTurn.WaitAsync(projects, project.Id, context.CancellationToken);
        Assert.IsNotNull(started);
        Assert.IsNull(started.Refusal);
        started.MarkStarted();
        started.Took(TimeSpan.FromSeconds(1));
        started.Dispose();
        var afterFirstDispose = project.Count.Calls.Left;
        Assert.IsLessThan(HostedLimits.CallUnits, afterFirstDispose,
            "A started turn must charge call quota on dispose.");

        // Second Dispose must be idempotent (neither double-charging nor corrupting semaphore counts).
        started.Dispose();
        Assert.AreEqual(afterFirstDispose, project.Count.Calls.Left, 1e-9);
        Assert.IsTrue(await project.Turns.EnterAsync(context.CancellationToken));
        project.Turns.Leave();
        Assert.IsTrue(await projects.Answering.EnterAsync(context.CancellationToken));
        projects.Answering.Leave();
    }

    [TestMethod]
    [DataRow("""{"alg":"HS256","typ":"JWT"}""", true, ArgumentsDisplayName = "Valid standard JOSE header")]
    [DataRow("  \t\r\n{\"alg\":\"RS256\"} \r\n", true, ArgumentsDisplayName = "Valid JOSE header with leading and trailing whitespace")]
    [DataRow("""{"alg":"HS256","kid":"a??b>>>c~~~"}""", true, ArgumentsDisplayName = "Valid JOSE header using base64url - and _ characters")]
    [DataRow("{\"\\u0061lg\":\"HS256\"}", true, ArgumentsDisplayName = "Valid JOSE header with unicode-escaped alg property name")]
    [DataRow("""{"jwk":{"kty":"OKP","nested":[1,2,{"x":"y"}]},"alg":"EdDSA"}""", true, ArgumentsDisplayName = "Valid JOSE header with nested structures before top-level alg")]
    [DataRow("""{"alg":123,"alg":"HS256"}""", true, ArgumentsDisplayName = "Duplicate alg where last property is a string")]
    [DataRow("""{"alg":"HS256","alg":123}""", false, ArgumentsDisplayName = "Duplicate alg where last property is not a string")]
    [DataRow("""{"outer":{"alg":"HS256"}}""", false, ArgumentsDisplayName = "alg only inside nested object")]
    [DataRow("""{"alg":123}""", false, ArgumentsDisplayName = "Non-string numeric alg")]
    [DataRow("""{"alg":{"nested":"HS256"}}""", false, ArgumentsDisplayName = "Non-string object alg")]
    [DataRow("""{"alg":null}""", false, ArgumentsDisplayName = "Null alg")]
    [DataRow("""{"alg":"HS256" """, false, ArgumentsDisplayName = "Truncated JSON header missing closing brace")]
    [DataRow("""{"alg":"HS256"}trailing""", false, ArgumentsDisplayName = "Trailing garbage after root JSON object")]
    [DataRow("""{"alg":"HS256"/*comment*/}""", false, ArgumentsDisplayName = "JSON comment disallowed in JOSE header")]
    [DataRow("""{"alg":"HS256",}""", false, ArgumentsDisplayName = "Trailing comma disallowed in JOSE header")]
    [DataRow("""["alg","HS256"]""", false, ArgumentsDisplayName = "Non-object JSON array header")]
    public void RedactJwt_Base64UrlAndUtf8JsonReader_PreservesExactHeaderValidation(string rawHeaderJson, bool shouldRedact)
    {
        var encodedHeader = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(rawHeaderJson));
        var token = $"{encodedHeader}.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signaturepart123456";
        var input = $"token {token} end";
        var counts = new IngestCounts();
        var actual = CredentialRedaction.Redact(input, ref counts);

        Assert.IsEmpty(counts.All);
        Assert.AreEqual(shouldRedact ? $"token {CredentialRedaction.Replacement} end" : input, actual);
    }

    [TestMethod]
    public void RedactJwt_DepthBoundsInvalidBase64AndOversizedHeader_MatchContract()
    {
        // Nesting at depth 15 inside root object (within MaxDepth = 16) is accepted and redacted;
        // nesting at depth 17 exceeds MaxDepth = 16 and is not redacted.
        var withinDepth = """{"alg":"HS256","a":""" + new string('[', 15) + new string(']', 15) + "}";
        var exceedsDepth = """{"alg":"HS256","a":""" + new string('[', 17) + new string(']', 17) + "}";
        var withinToken = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(withinDepth))}.payload.sig";
        var exceedsToken = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(exceedsDepth))}.payload.sig";
        var counts = new IngestCounts();

        Assert.AreEqual(CredentialRedaction.Replacement, CredentialRedaction.Redact(withinToken, ref counts));
        Assert.AreEqual(exceedsToken, CredentialRedaction.Redact(exceedsToken, ref counts));

        // Base64url length % 4 == 1 (including 5-letter identifiers starting with e/I/C/D) and ordinary dotted names stay untouched.
        const string BadMod4 = "eyJhb.payload.sig error.stack.trace Index.OutOf.Range Count.Items.Total Debug.Write.Line";
        const string DottedName = "example.com.au exemplar.map.key";
        Assert.AreEqual(BadMod4, CredentialRedaction.Redact(BadMod4, ref counts));
        Assert.AreEqual(DottedName, CredentialRedaction.Redact(DottedName, ref counts));

        // Oversized header (> 4096 chars) starting with 'e' fails closed to [REDACTED].
        var oversized = "e" + new string('A', 4096) + ".payload.sig";
        Assert.AreEqual(CredentialRedaction.Replacement, CredentialRedaction.Redact(oversized, ref counts));
        Assert.IsEmpty(counts.All);
    }

    [TestMethod]
    public void SelfTelemetryCredential_Matches_HandlesExactWrongLengthAndNonAsciiInputs()
    {
        var credential = new SelfTelemetryCredential();
        Assert.AreEqual(64, credential.Key.Length);
        Assert.IsTrue(credential.Matches(credential.Key));
        Assert.IsFalse(credential.Matches(null));
        Assert.IsFalse(credential.Matches(""));
        Assert.IsFalse(credential.Matches(credential.Key[..63]));
        Assert.IsFalse(credential.Matches(credential.Key + "0"));

        var flippedStart = (credential.Key[0] == 'a' ? 'b' : 'a') + credential.Key[1..];
        var flippedEnd = credential.Key[..63] + (credential.Key[63] == 'a' ? 'b' : 'a');
        Assert.IsFalse(credential.Matches(flippedStart));
        Assert.IsFalse(credential.Matches(flippedEnd));

        // 64-char non-ASCII input must return false without throwing from stackalloc ASCII encoding.
        Assert.IsFalse(credential.Matches(new string('é', 64)));
    }

    [TestMethod]
    [DataRow("::ffff:127.0.0.1", 2, ArgumentsDisplayName = "IPv4-mapped IPv6 loopback skips extra loopback listener")]
    [DataRow("::ffff:0.0.0.0", 2, ArgumentsDisplayName = "IPv4-mapped IPv6 wildcard skips extra loopback listener")]
    [DataRow("127.0.0.1", 2, ArgumentsDisplayName = "IPv4 loopback skips extra loopback listener")]
    [DataRow("::1", 2, ArgumentsDisplayName = "IPv6 loopback skips extra loopback listener")]
    [DataRow("0.0.0.0", 2, ArgumentsDisplayName = "IPv4 wildcard skips extra loopback listener")]
    [DataRow("::", 2, ArgumentsDisplayName = "IPv6 wildcard skips extra loopback listener")]
    [DataRow("192.0.2.10", 3, ArgumentsDisplayName = "Specific IPv4 NIC adds loopback self-telemetry listener")]
    [DataRow("::ffff:192.0.2.10", 3, ArgumentsDisplayName = "Specific IPv4-mapped IPv6 NIC adds loopback self-telemetry listener")]
    public async Task CollectorKestrel_LoopbackAndWildcardBindAddresses_ConfigureExpectedListeners(
        string bindAddress, int expectedListeners)
    {
        var configuredEndpoints = new List<IPEndPoint>();
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CollectorConfigurationKeys.BindAddress] = bindAddress,
            [CollectorConfigurationKeys.OtlpPort] = "4318",
            [CollectorConfigurationKeys.GrpcPort] = "4317"
        });
        builder.Services.AddNamiCollectorCore(builder.Configuration);
        builder.Services.Configure<KestrelServerOptions>(options =>
            options.ConfigureEndpointDefaults(lo =>
            {
                if (lo.IPEndPoint is { } endpoint) configuredEndpoints.Add(endpoint);
            }));
        builder.Services.ConfigureNamiCollectorKestrel();

        await using var app = builder.Build();
        _ = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;

        Assert.HasCount(expectedListeners, configuredEndpoints,
            $"BindAddress '{bindAddress}' produced endpoints: {string.Join(", ", configuredEndpoints)}");
    }

    [TestMethod]
    public async Task OtlpApiKeyValidator_ResolveAsync_SkipsHostedLookupForNullEmptyWhitespaceAndOversized()
    {
        var clock = new FixedClock(s_now);
        var projects = new HostedProjects(new HostedOptions { Mode = "on" }, [], clock);
        await using var store = new SpyHostedStore(projects);
        var options = new OtlpApiKeyOptions { AuthMode = OtlpApiKeyOptions.ApiKeyMode, Keys = [] };

        foreach (var candidate in new string?[] { null, "", " ", "   \t\r\n  ", new string('k', 257) })
        {
            Assert.IsNull(await OtlpApiKeyValidator.ResolveAsync(candidate, options, store));
        }

        Assert.AreEqual(0, store.OpenProjectCalls,
            "Null, blank, whitespace-only, and oversized candidates must not hash or query hosted projects.");

        Assert.IsNull(await OtlpApiKeyValidator.ResolveAsync("nami_send_valid_candidate_key", options, store));
        Assert.AreEqual(1, store.OpenProjectCalls,
            "A non-whitespace candidate within the key length limit must query hosted projects.");
    }

    [TestMethod]
    public async Task OtlpRequestNamesMiddleware_FrozenLoopbackOrigin_AllowsCaseInsensitiveLoopbackAndRejectsForeign()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var ports = Options.Create(new CollectorPortOptions());
        var keys = Options.Create(new OtlpApiKeyOptions { AuthMode = OtlpApiKeyOptions.UnsecuredMode });
        var cors = Options.Create(new OtlpCorsOptions());

        foreach (var (origin, expectedAllowed) in new (string Origin, bool Allowed)[]
                 {
                     ("http://LOCALHOST:3000", true),
                     ("https://127.0.0.1:8443", true),
                     ("http://[::1]:5100", true),
                     ("https://evil.example", false)
                 })
        {
            var reached = false;
            var middleware = new OtlpRequestNamesMiddleware(_ =>
            {
                reached = true;
                return Task.CompletedTask;
            }, config, ports, keys, cors);
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Path = "/v1/logs";
            httpContext.Request.Host = new HostString("127.0.0.1", 4318);
            httpContext.Request.Headers.Origin = origin;
            httpContext.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(httpContext);

            Assert.AreEqual(expectedAllowed, reached, origin);
            if (!expectedAllowed) Assert.AreEqual(StatusCodes.Status403Forbidden, httpContext.Response.StatusCode, origin);
        }
    }

    private sealed class FixedClock(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;
        public override long GetTimestamp() => utc.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class SpyHostedStore(HostedProjects projects) : INamiStore
    {
        public int OpenProjectCalls { get; private set; }
        public HostedProjects Projects => projects;

        public ValueTask<ProjectKey?> OpenProjectAsync(string keyHash)
        {
            OpenProjectCalls++;
            return new ValueTask<ProjectKey?>((ProjectKey?)null);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<AnalyticalResult> QueryAnalyticsAsync(string projectId, string? snapshotId, AnalyticalQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
        public ValueTask EnqueueAsync(SpanBatch batch, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
        public Task InsertLogsAsync(IReadOnlyList<LogStorageRow> logs, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
        public Task InsertMetricsAsync(IReadOnlyList<MetricSeriesRow> series, IReadOnlyList<MetricObservationRow> observations, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
        public Task<(long Logs, long Spans, long MetricPoints, long MetricSeries)> DeleteExpiredAsync(ulong cutoffUnixNano, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
        public StorageFileMetrics GetStorageFileMetrics() =>
            throw new NotSupportedException("Not used by key validator test.");
        public Task<StorageStats> GetStorageStatsAsync(string projectId, CancellationToken ct = default) =>
            throw new NotSupportedException("Not used by key validator test.");
    }
}
