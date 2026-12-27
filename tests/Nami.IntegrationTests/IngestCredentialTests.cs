using System.Net;
using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Nami.Collector.Storage;
using Nami.ApiKeys;
using Nami.Grpc;
using Nami.Telemetry;
using RpcStatus = Google.Rpc.Status;

namespace Nami.IntegrationTests;

/// <summary>
///     The credential boundary of OTLP/HTTP ingest in ApiKey mode, called as the pipeline calls it. gRPC has the
///     same rules in <c>OtlpApiKeyInterceptor</c>.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class IngestCredentialTests
{
    private const string IngestKey = "alpha-ingest-key";
    private const string ReadKey = "alpha-read-key";

    private static readonly OtlpApiKeyOptions s_options = new()
    {
        AuthMode = OtlpApiKeyOptions.ApiKeyMode,
        Keys =
        [
            new ProjectApiKey("alpha", IngestKey, ApiKeyRoles.Ingest),
            new ProjectApiKey("alpha", ReadKey, ApiKeyRoles.Read)
        ]
    };

    [TestMethod]
    [DataRow("beta", 400, ArgumentsDisplayName = "Another project")]
    [DataRow("alpha,beta", 400, ArgumentsDisplayName = "Two projects in one value")]
    [DataRow("alpha", 200, ArgumentsDisplayName = "The key's project")]
    [DataRow(" alpha ", 200, ArgumentsDisplayName = "The key's project with spaces")]
    [DataRow("", 200, ArgumentsDisplayName = "Blank")]
    [DataRow(null, 200, ArgumentsDisplayName = "Absent")]
    public async Task Http_ProjectHeader_MustNameTheKeysProject(string? requested, int status)
    {
        var export = await ExportAsync("application/json", IngestKey, requested);
        Assert.AreEqual(status, export.Status);
        Assert.AreEqual(status == 200 ? "alpha" : null, export.Project);
        if (status == 400)
            Assert.AreEqual("{ \"message\": \"Project does not match the API key.\" }", Encoding.UTF8.GetString(export.Body));
    }

    /// <summary>
    ///     OTLP/HTTP answers a failed export with a Status in the encoding of the request, so an exporter that
    ///     sent protobuf can read why it was refused.
    /// </summary>
    [TestMethod]
    [DataRow(null, null, 401, "Missing or insufficient project credential.", ArgumentsDisplayName = "No key")]
    [DataRow(ReadKey, null, 403, "Missing or insufficient project credential.", ArgumentsDisplayName = "Key without the ingest role")]
    [DataRow(IngestKey, "beta", 400, "Project does not match the API key.", ArgumentsDisplayName = "Another project")]
    public async Task Http_RefusedExport_AnswersInTheEncodingOfTheRequest(string? key, string? project, int status,
        string message)
    {
        foreach (var contentType in new[] { "application/x-protobuf", "application/x-protobuf; proto=x" })
        {
            var binary = await ExportAsync(contentType, key, project);
            Assert.AreEqual(status, binary.Status, contentType);
            Assert.AreEqual("application/x-protobuf", binary.ContentType, contentType);
            Assert.AreEqual(message, RpcStatus.Parser.ParseFrom(binary.Body).Message, contentType);
        }

        foreach (var contentType in new[] { "application/json", "text/plain", null })
        {
            var json = await ExportAsync(contentType, key, project);
            Assert.AreEqual(status, json.Status, contentType);
            Assert.AreEqual("application/json", json.ContentType, contentType);
            Assert.AreEqual(message, RpcStatus.Parser.ParseJson(Encoding.UTF8.GetString(json.Body)).Message, contentType);
        }
    }

    /// <summary>
    ///     gRPC exports in ApiKey mode are authenticated in CollectorApiKeyMiddleware before the ingest gate,
    ///     returning matching gRPC trailers-only status codes and rejecting duplicate conflicting project headers.
    /// </summary>
    [TestMethod]
    [DataRow(null, null, "16", false, ArgumentsDisplayName = "gRPC missing API key -> UNAUTHENTICATED")]
    [DataRow(ReadKey, null, "7", false, ArgumentsDisplayName = "gRPC read-only key -> PERMISSION_DENIED")]
    [DataRow(IngestKey, "alpha,beta", "3", false, ArgumentsDisplayName = "gRPC conflicting x-nami-project -> INVALID_ARGUMENT")]
    [DataRow(IngestKey, "alpha", null, true, ArgumentsDisplayName = "gRPC valid ingest key passes to next")]
    public async Task Grpc_MiddlewareAuthenticatesBeforeGate_AndChecksAllProjectHeaders(
        string? key, string? projectsHeader, string? expectedGrpcStatus, bool shouldReachNext)
    {
        var reachedNext = false;
        string? authenticated = null;
        await using var store = new DuckDbStore(":memory:");
        var middleware = new CollectorApiKeyMiddleware(context =>
        {
            reachedNext = true;
            AuthenticatedProject.TryGetFromHttp(context, out authenticated);
            return Task.CompletedTask;
        }, Options.Create(s_options), new SelfTelemetryCredential(), store);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Protocol = HttpProtocol.Http2;
        context.Request.Path = "/opentelemetry.proto.collector.trace.v1.TraceService/Export";
        context.Request.ContentType = "application/grpc";
        if (key is not null) context.Request.Headers["x-otlp-api-key"] = key;
        if (projectsHeader is not null)
        {
            var values = projectsHeader.Split(',');
            context.Request.Headers["x-nami-project"] = new Microsoft.Extensions.Primitives.StringValues(values);
        }

        await middleware.InvokeAsync(context);

        Assert.AreEqual(shouldReachNext, reachedNext);
        if (expectedGrpcStatus is not null)
        {
            Assert.AreEqual("application/grpc", context.Response.ContentType);
            Assert.AreEqual(expectedGrpcStatus, context.Response.Headers["grpc-status"].ToString());
        }
        else
        {
            Assert.AreEqual("alpha", authenticated);
        }
    }

    /// <summary>
    ///     Store-initiated shutdown cancellation (client token not cancelled) maps to retryable UNAVAILABLE;
    ///     only client-initiated cancellation maps to CANCELLED.
    /// </summary>
    [TestMethod]
    public async Task GrpcExport_StoreShutdownOperationCanceled_MapsToUnavailable_ClientCancelMapsToCancelled()
    {
        var shutdown = await Assert.ThrowsExactlyAsync<global::Grpc.Core.RpcException>(() =>
            Nami.Grpc.GrpcExport.ExecuteAsync<int>(
                () => throw new OperationCanceledException("Store is shutting down."), "trace", CancellationToken.None));
        Assert.AreEqual(global::Grpc.Core.StatusCode.Unavailable, shutdown.StatusCode);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var clientCancelled = await Assert.ThrowsExactlyAsync<global::Grpc.Core.RpcException>(() =>
            Nami.Grpc.GrpcExport.ExecuteAsync<int>(
                () => throw new OperationCanceledException(cts.Token), "trace", cts.Token));
        Assert.AreEqual(global::Grpc.Core.StatusCode.Cancelled, clientCancelled.StatusCode);
    }

    [TestMethod]
    [DataRow(new[] { IngestKey, "other-key" }, ArgumentsDisplayName = "Valid key followed by invalid key")]
    [DataRow(new[] { "other-key", IngestKey }, ArgumentsDisplayName = "Invalid key followed by valid key")]
    [DataRow(new[] { IngestKey, IngestKey }, ArgumentsDisplayName = "Duplicate identical valid keys")]
    public async Task DuplicateApiKeyHeader_RejectedConsistentlyAcrossHttpAndGrpcMiddleware(string[] suppliedKeys)
    {
        await using var store = new DuckDbStore(":memory:");
        var values = new Microsoft.Extensions.Primitives.StringValues(suppliedKeys);

        // HTTP OTLP export -> 401 Unauthorized.
        var httpReached = false;
        var httpMiddleware = new CollectorApiKeyMiddleware(_ => { httpReached = true; return Task.CompletedTask; },
            Options.Create(s_options), new SelfTelemetryCredential(), store);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/v1/traces";
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Headers["x-otlp-api-key"] = values;
        httpContext.Response.Body = new MemoryStream();
        await httpMiddleware.InvokeAsync(httpContext);
        Assert.IsFalse(httpReached);
        Assert.AreEqual(StatusCodes.Status401Unauthorized, httpContext.Response.StatusCode);

        // gRPC OTLP export through middleware -> UNAUTHENTICATED (16).
        var grpcReached = false;
        var grpcMiddleware = new CollectorApiKeyMiddleware(_ => { grpcReached = true; return Task.CompletedTask; },
            Options.Create(s_options), new SelfTelemetryCredential(), store);
        var grpcContext = new DefaultHttpContext();
        grpcContext.Request.Method = "POST";
        grpcContext.Request.Protocol = HttpProtocol.Http2;
        grpcContext.Request.Path = "/opentelemetry.proto.collector.trace.v1.TraceService/Export";
        grpcContext.Request.ContentType = "application/grpc";
        grpcContext.Request.Headers["x-otlp-api-key"] = values;
        await grpcMiddleware.InvokeAsync(grpcContext);
        Assert.IsFalse(grpcReached);
        Assert.AreEqual("16", grpcContext.Response.Headers["grpc-status"].ToString());
    }

    [TestMethod]
    [DataRow(new[] { IngestKey }, true, ArgumentsDisplayName = "Single valid ingest key accepted")]
    [DataRow(new[] { IngestKey, "other-key" }, false, ArgumentsDisplayName = "Valid then invalid duplicate rejected")]
    [DataRow(new[] { "other-key", IngestKey }, false, ArgumentsDisplayName = "Invalid then valid duplicate rejected")]
    [DataRow(new[] { IngestKey, IngestKey }, false, ArgumentsDisplayName = "Identical duplicate keys rejected")]
    public async Task GrpcInterceptor_DuplicateApiKeyMetadata_MatchesMiddlewareContract(string[] suppliedKeys, bool shouldAccept)
    {
        await using var store = new DuckDbStore(":memory:");
        var interceptor = new OtlpApiKeyInterceptor(Options.Create(s_options), store);
        var metadata = new Metadata();
        foreach (var key in suppliedKeys) metadata.Add("x-otlp-api-key", key);
        var callContext = new MinimalServerCallContext(metadata);
        var reached = false;

        if (shouldAccept)
        {
            var result = await interceptor.UnaryServerHandler("req", callContext, (_, _) =>
            {
                reached = true;
                return Task.FromResult("ok");
            });
            Assert.IsTrue(reached);
            Assert.AreEqual("ok", result);
        }
        else
        {
            var failure = await Assert.ThrowsExactlyAsync<RpcException>(() =>
                interceptor.UnaryServerHandler("req", callContext, (_, _) =>
                {
                    reached = true;
                    return Task.FromResult("ok");
                }));
            Assert.IsFalse(reached);
            Assert.AreEqual(StatusCode.Unauthenticated, failure.StatusCode);
        }
    }

    [TestMethod]
    public async Task SelfTelemetry_Ipv4MappedIpv6Loopback_AuthenticatesHttpOtlpExport()
    {
        await using var store = new DuckDbStore(":memory:");
        var selfTelemetry = new SelfTelemetryCredential();
        string? authenticated = null;
        var middleware = new CollectorApiKeyMiddleware(context =>
        {
            authenticated = AuthenticatedProject.ForHttpIngest(context);
            return Task.CompletedTask;
        }, Options.Create(s_options), selfTelemetry, store);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/v1/traces";
        httpContext.Request.Headers["x-otlp-api-key"] = selfTelemetry.Key;
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext);

        Assert.AreEqual(NamiTelemetry.ServiceName, authenticated);
    }

    private sealed class MinimalServerCallContext(Metadata requestHeaders) : ServerCallContext
    {
        private readonly Dictionary<object, object> _userState = new() { ["__HttpContext"] = new DefaultHttpContext() };
        protected override string MethodCore => "/opentelemetry.proto.collector.trace.v1.TraceService/Export";
        protected override string HostCore => "127.0.0.1";
        protected override string PeerCore => "ipv4:127.0.0.1:12345";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => requestHeaders;
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("", []);
        protected override IDictionary<object, object> UserStateCore => _userState;
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException("Not used by API key interceptor test.");
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }

    /// <summary>
    ///     One export through the middleware. Project is the project the endpoint would store under, or null
    ///     when the middleware answered the request itself.
    /// </summary>
    private static async Task<(int Status, string? ContentType, byte[] Body, string? Project)> ExportAsync(
        string? contentType, string? key, string? project)
    {
        string? forwarded = null;
        await using var store = new DuckDbStore(":memory:");
        var middleware = new CollectorApiKeyMiddleware(context =>
        {
            forwarded = AuthenticatedProject.ForHttpIngest(context);
            return Task.CompletedTask;
        }, Options.Create(s_options), new SelfTelemetryCredential(), store);
        using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/v1/traces";
        context.Request.ContentType = contentType;
        if (key is not null) context.Request.Headers["x-otlp-api-key"] = key;
        if (project is not null) context.Request.Headers["x-nami-project"] = project;
        context.Response.Body = body;
        await middleware.InvokeAsync(context);
        return (context.Response.StatusCode, context.Response.ContentType, body.ToArray(), forwarded);
    }
}
