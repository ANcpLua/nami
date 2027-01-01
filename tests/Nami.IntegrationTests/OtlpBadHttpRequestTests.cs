using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nami.Collector.Ingestion;
using Nami.Hosting;
using OpenTelemetry.Proto.Collector.Logs.V1;

namespace Nami.IntegrationTests;

/// <summary>
///     Transport-level <see cref="BadHttpRequestException" /> handling on OTLP/HTTP endpoints:
///     a client disconnect (<see cref="HttpContext.RequestAborted" />) rethrows cleanly without a payload-decode warning,
///     and an incomplete or timed-out request body preserves <see cref="BadHttpRequestException.StatusCode" /> without
///     logging a warning stack trace.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class OtlpBadHttpRequestTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task Http_BrokenRequestBody_IsAnsweredWithoutPayloadDecodeWarning_AndKeepsAcceptingExports()
    {
        var directory = context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");
        using var logs = new CapturedLogs();
        await using var host = await CollectorHost.StartAsync(
            Path.Combine(directory, Guid.NewGuid().ToString("N") + ".duckdb"),
            context.CancellationToken,
            logs: logs);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host.HttpEndpoint.Host, host.HttpEndpoint.Port, context.CancellationToken);
        await using var stream = tcp.GetStream();

        const string RawRequest =
            "POST /v1/logs HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Content-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n" +
            "\r\n" +
            "11\r\n{\"resourceLogs\":[\r\n" +
            "not-a-chunk-size\r\n";

        var requestBytes = Encoding.ASCII.GetBytes(RawRequest);
        await stream.WriteAsync(requestBytes, context.CancellationToken);
        await stream.FlushAsync(context.CancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var response = await reader.ReadToEndAsync(context.CancellationToken);

        // The answer proves that the server read the broken body and finished the request before the log is judged.
        // The client keeps its side open: after a FIN Kestrel aborts the request and answers nothing (macOS, 2026-12-17).
        Assert.StartsWith("HTTP/1.1 400 ", response, $"Expected HTTP 400 response, got: {response}");
        Assert.Contains("The OTLP logs request body was incomplete or timed out.", response);

        AssertNoLogsEndpointWarning(logs);

        // Follow-up valid export proves the listener stays healthy after the broken request.
        using var client = new HttpClient();
        using var content = new StringContent("{}", Encoding.UTF8, OtlpPayloadParser.JsonContentType);
        using var ok = await client.PostAsync(new Uri(host.HttpEndpoint, "v1/logs"), content, context.CancellationToken);
        Assert.AreEqual(System.Net.HttpStatusCode.OK, ok.StatusCode);
    }

    [TestMethod]
    public async Task IngestOtlpLogs_BadHttpRequest408_Preserves408StatusCode_WithoutWarning()
    {
        using var logs = new CapturedLogs();
        await using var services = CreateServices(logs);
        var httpContext = CreateContext(
            new ThrowingBodyStream(new BadHttpRequestException(
                "Reading the request body timed out.",
                StatusCodes.Status408RequestTimeout)),
            services);

        var result = await CollectorEndpointExtensions.IngestOtlpLogsAsync(
            httpContext, UnreachedIntake(), context.CancellationToken);

        await result.ExecuteAsync(httpContext);
        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.CancellationToken);

        Assert.AreEqual(StatusCodes.Status408RequestTimeout, httpContext.Response.StatusCode, body);
        Assert.Contains("The OTLP logs request body was incomplete or timed out.", body);
        AssertNoLogsEndpointWarning(logs);
        Assert.Contains(static entry =>
                entry.Level == LogLevel.Debug &&
                entry.Category == "OtlpLogsEndpoint" &&
                entry.Message.Contains("HTTP 408", StringComparison.Ordinal),
            logs.Entries,
            $"Expected concise Debug log for HTTP 408, got:\n{string.Join('\n', logs.Entries)}");
    }

    [TestMethod]
    public async Task IngestOtlpLogs_OutOfMemoryWhileReadingBody_Answers503SoTheSenderRetries()
    {
        using var logs = new CapturedLogs();
        await using var services = CreateServices(logs);
        var httpContext = CreateContext(
            new ThrowingBodyStream(new InsufficientMemoryException("Simulated out-of-memory while reading body.")),
            services);

        var result = await CollectorEndpointExtensions.IngestOtlpLogsAsync(
            httpContext, UnreachedIntake(), context.CancellationToken);

        await result.ExecuteAsync(httpContext);
        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.CancellationToken);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, httpContext.Response.StatusCode, body);
        Assert.Contains("The collector has no memory for this OTLP logs request now.", body);
        Assert.DoesNotContain("Simulated out-of-memory", body);
    }

    [TestMethod]
    public void GrpcDecode_OutOfMemoryWhileParsingRequest_ThrowsUnavailableSoTheSenderRetries()
    {
        var parser = new MessageParser<ExportLogsServiceRequest>(
            static () => throw new InsufficientMemoryException("Simulated out-of-memory while decoding request."));

        var failure = Assert.ThrowsExactly<RpcException>(() =>
            OtlpExportMethodProvider.Decode(
                parser, ExportLogsServiceRequest.Descriptor, ReadOnlySequence<byte>.Empty, IngestLimits.Default));

        Assert.AreEqual(StatusCode.Unavailable, failure.StatusCode);
        Assert.AreEqual("The collector has no memory for this OTLP request now.", failure.Status.Detail);
    }

    [TestMethod]
    public async Task IngestOtlpLogs_BadHttpRequestWhenRequestAborted_RethrowsWithoutWarning()
    {
        using var logs = new CapturedLogs();
        await using var services = CreateServices(logs);
        var httpContext = CreateContext(
            new ThrowingBodyStream(new BadHttpRequestException(
                "Unexpected end of request content.",
                StatusCodes.Status400BadRequest)),
            services);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        _ = await Assert.ThrowsExactlyAsync<BadHttpRequestException>(() =>
            CollectorEndpointExtensions.IngestOtlpLogsAsync(
                httpContext, UnreachedIntake(), aborted.Token));

        AssertNoLogsEndpointWarning(logs);
    }

    private static void AssertNoLogsEndpointWarning(CapturedLogs logs) =>
        Assert.DoesNotContain(static entry => entry.Level >= LogLevel.Warning && entry.Category == "OtlpLogsEndpoint", logs.Entries,
            $"Expected no OtlpLogsEndpoint warning, got:\n{string.Join('\n', logs.Entries)}");

    private static OtlpIntake UnreachedIntake() => new(store: null!, TimeProvider.System, Options.Create(new IngestLimits()));

    private static ServiceProvider CreateServices(CapturedLogs logs)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new IngestLimits()));
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logs);
        });
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(Stream body, IServiceProvider services)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = services
        };
        httpContext.Request.ContentType = OtlpPayloadParser.JsonContentType;
        httpContext.Request.Body = body;
        httpContext.Response.Body = new MemoryStream();
        return httpContext;
    }

    private sealed class ThrowingBodyStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(exception);

        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        internal IReadOnlyCollection<LogEntry> Entries => _entries;

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

        public void Dispose() { }

        internal readonly record struct LogEntry(LogLevel Level, string Category, string Message);

        private sealed class Logger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new LogEntry(logLevel, category, formatter(state, exception)));
        }
    }
}
