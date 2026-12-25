using System.Diagnostics;
using System.Net;
using Grpc.Core;
using Nami.Collector.Ingestion;
using Nami.Tests.Infrastructure;

namespace Nami.IntegrationTests;

/// <summary>
///     E4e. nami reads, parses, converts and stores <see cref="IngestLimits.MaxConcurrentRequests" /> export
///     requests at once, one unless configured (<see cref="OtlpIngestGate" />). A request takes its slot before its
///     body is read. One that finds no slot within <see cref="IngestLimits.MaxRequestWaitSeconds" /> is turned away
///     with an answer an exporter retries, unlike a request over a size bound: OTLP/HTTP 503 with Retry-After and
///     an OTLP Status, OTLP/gRPC UNAVAILABLE.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class IngestGateTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    [DataRow(CollectorHost.ProtobufTransport, ArgumentsDisplayName = "OTLP/HTTP protobuf")]
    [DataRow(CollectorHost.JsonTransport, ArgumentsDisplayName = "OTLP/HTTP JSON")]
    [DataRow(CollectorHost.GrpcTransport, ArgumentsDisplayName = "OTLP/gRPC")]
    public async Task ARequestThatFindsNoSlot_IsTurnedAwayToBeSentAgain_AndIsAcceptedOnceTheSlotIsFree(string transport)
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        // One slot, and no waiting: a request that finds it taken is turned away at once.
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, "gate-" + transport + ".duckdb"),
            context.CancellationToken, settings: new Dictionary<string, string?>
            {
                [IngestLimits.MaxConcurrentRequestsKey] = "1", [IngestLimits.MaxRequestWaitSecondsKey] = "0"
            });
        var export = OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)));

        // One export holds the slot: its headers and the first half of its body are sent, the rest is not.
        using var held = new HeldBody(CollectorHost.Encode(Signals.Traces, export));
        var holding = PostHeldAsync(host, held);
        try
        {
            // The gate itself says when the held request has the slot; nothing here depends on how fast it got there.
            var deadline = Stopwatch.StartNew();
            while (host.FreeIngestSlots > 0)
            {
                Assert.IsLessThan(TimeSpan.FromSeconds(60), deadline.Elapsed, "The held request never took the slot.");
                Assert.IsFalse(holding.IsCompleted, "The held request was answered before its body was complete.");
                await Task.Delay(TimeSpan.FromMilliseconds(10), context.CancellationToken);
            }

            Assert.AreEqual(OtlpIngestGate.BusyMessage, await TrySendAsync(host, transport, export));

            held.Release();
            using (var first = await holding) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            // The answer is on the wire before the request has left the gate; the gate says when it has.
            while (host.FreeIngestSlots == 0)
            {
                Assert.IsLessThan(TimeSpan.FromSeconds(60), deadline.Elapsed, "The answered request never left the gate.");
                await Task.Delay(TimeSpan.FromMilliseconds(10), context.CancellationToken);
            }

            Assert.IsNull(await TrySendAsync(host, transport, export), "With the slot free the same export is accepted.");
        }
        finally
        {
            held.Release();
        }
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task UnauthenticatedGrpcAndNonOtlpGrpcRequests_TakeNoIngestGateSlot()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        const string ingestKey = "gate-alpha-ingest-key";
        var keysJson = """{"alpha":[{"key":"gate-alpha-ingest-key","roles":["ingest"]}]}""";
        await using var host = await CollectorHost.StartAsync(Path.Combine(directory, "gate-auth-grpc.duckdb"),
            context.CancellationToken, projectKeys: keysJson, settings: new Dictionary<string, string?>
            {
                [IngestLimits.MaxConcurrentRequestsKey] = "1",
                [IngestLimits.MaxRequestWaitSecondsKey] = "0"
            });

        // 1. A non-OTLP POST with Content-Type: application/grpc must NOT claim an ingest-gate slot.
        using var bogusBody = new HeldBody(new byte[64]);
        bogusBody.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        var bogusTask = TelemetryLifecycle.Http.PostAsync(new Uri(host.HttpEndpoint, "not-an-otlp-path"), bogusBody,
            context.CancellationToken);
        try
        {
            // Even while bogusTask is open, the single gate slot must remain free for an authenticated export.
            Assert.AreEqual(1, host.FreeIngestSlots);
            var export = OtlpData.Traces(TestData.Nanos(DateTimeOffset.UtcNow.AddSeconds(-2)), project: "alpha");
            using var authReq = new HttpRequestMessage(HttpMethod.Post, new Uri(host.HttpEndpoint, "v1/" + Signals.Traces));
            authReq.Content = OtlpHttp.Content(CollectorHost.Encode(Signals.Traces, export));
            authReq.Headers.Add("x-otlp-api-key", ingestKey);
            using var authResp = await TelemetryLifecycle.Http.SendAsync(authReq, context.CancellationToken);
            var authBody = await authResp.Content.ReadAsStringAsync(context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, authResp.StatusCode, authBody);

            // 2. While an authenticated HTTP export holds the sole gate slot, an unauthenticated gRPC export
            // must be rejected as UNAUTHENTICATED by CollectorApiKeyMiddleware (never UNAVAILABLE from the gate).
            using var held = new HeldBody(CollectorHost.Encode(Signals.Traces, export));
            held.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(OtlpMedia.Protobuf);
            using var heldReq = new HttpRequestMessage(HttpMethod.Post, new Uri(host.HttpEndpoint, "v1/" + Signals.Traces));
            heldReq.Content = held;
            heldReq.Headers.Add("x-otlp-api-key", ingestKey);
            var holding = TelemetryLifecycle.Http.SendAsync(heldReq, context.CancellationToken);
            try
            {
                var deadline = Stopwatch.StartNew();
                while (host.FreeIngestSlots > 0)
                {
                    Assert.IsLessThan(TimeSpan.FromSeconds(60), deadline.Elapsed);
                    await Task.Delay(TimeSpan.FromMilliseconds(10), context.CancellationToken);
                }

                var unauth = await Assert.ThrowsExactlyAsync<RpcException>(() =>
                    host.ExportGrpcAsync(Signals.Traces, CollectorHost.Encode(Signals.Traces, export), context.CancellationToken));
                Assert.AreEqual(StatusCode.Unauthenticated, unauth.StatusCode);
            }
            finally
            {
                held.Release();
                using var heldResp = await holding;
                Assert.AreEqual(HttpStatusCode.OK, heldResp.StatusCode);
            }
        }
        finally
        {
            bogusBody.Release();
            using var bogusResp = await bogusTask;
            Assert.AreEqual(HttpStatusCode.NotFound, bogusResp.StatusCode);
        }
    }

    private Task<HttpResponseMessage> PostHeldAsync(CollectorHost host, HeldBody held)
    {
        held.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(OtlpMedia.Protobuf);
        return TelemetryLifecycle.Http.PostAsync(new Uri(host.HttpEndpoint, "v1/" + Signals.Traces), held,
            context.CancellationToken);
    }

    // Null when the export is accepted; the message of the answer when it is turned away, after its shape is checked.
    private async Task<string?> TrySendAsync(CollectorHost host, string transport, string export)
    {
        if (transport == CollectorHost.GrpcTransport)
        {
            try
            {
                _ = await host.ExportGrpcAsync(Signals.Traces, CollectorHost.Encode(Signals.Traces, export),
                    context.CancellationToken);
                return null;
            }
            // Any other status escapes as the RpcException itself, which fails the test with its status and detail.
            catch (RpcException turnedAway) when (turnedAway.StatusCode == StatusCode.Unavailable)
            {
                return turnedAway.Status.Detail;
            }
        }

        using var response = transport == CollectorHost.JsonTransport
            ? await host.PostJsonAsync(Signals.Traces, export, context.CancellationToken)
            : await host.PostProtobufAsync(Signals.Traces, CollectorHost.Encode(Signals.Traces, export), context.CancellationToken);
        if (response.StatusCode is HttpStatusCode.OK) return null;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(OtlpIngestGate.RetryAfterSeconds), response.Headers.RetryAfter?.Delta);
        var error = await Assert.That.HasOtlpErrorAsync(response, context.CancellationToken,
            transport == CollectorHost.JsonTransport ? "application/json" : OtlpMedia.Protobuf);
        return error.Message;
    }

    /// <summary>A request body whose first half is sent at once and whose second half waits for <see cref="Release" />.</summary>
    private sealed class HeldBody(byte[] payload) : HttpContent
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => _released.TrySetResult();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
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
}
