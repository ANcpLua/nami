using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.Tests;
using Nami.Tests.Infrastructure;

namespace Nami.EndToEndTests;

/// <summary>
///     Channel separation of the published stack over stdio (requirement D6). nami has three text channels: MCP on
///     the host's standard output, the private frames between the host and its engine, and diagnostics on
///     standard error, which both processes share. Whatever is written as a diagnostic must reach neither of
///     the first two.
/// </summary>
[TestClass]
[TestCategory("EndToEnd")]
public sealed class ChannelSeparationTests(TestContext context)
{
    private const int Rounds = 10;
    private const int RefusedExportsPerRound = 4;

    private string Directory => context.TestTempDirectory ?? throw new InvalidOperationException("Missing test temp directory");

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task Stdio_WhileHostAndEngineWriteDiagnostics_EveryMcpFrameAndEveryPrivateFrameIsWhole()
    {
        System.IO.Directory.CreateDirectory(Directory);
        // The engine behind a tap: the host starts this script in place of the engine, and the script records
        // both directions of the private channel on their way through. Standard error and the listeners pipe
        // (descriptor 3) pass to the engine untouched.
        var toEngine = Path.Combine(Directory, "to-engine.jsonl");
        var fromEngine = Path.Combine(Directory, "from-engine.jsonl");
        var tap = Path.Combine(Directory, "engine-tap.sh");
        await File.WriteAllTextAsync(tap,
            "#!/bin/sh\ntee \"$NAMI_TAP_TO_ENGINE\" | \"$NAMI_TAP_ENGINE\" \"$@\" | tee \"$NAMI_TAP_FROM_ENGINE\"\n",
            context.CancellationToken);
        File.SetUnixFileMode(tap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var otlpPort = LoopbackPort.Next();
        var start = new ProcessStartInfo("bun")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Directory,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(Path.Combine(ProcessRunner.RepositoryRoot, "artifacts", "publish", "mcp", "main.js"));
        start.ArgumentList.Add("--engine");
        start.ArgumentList.Add(tap);
        start.ArgumentList.Add("--stdio");
        start.Environment["NAMI_TAP_ENGINE"] = TestData.HostBinary;
        start.Environment["NAMI_TAP_TO_ENGINE"] = toEngine;
        start.Environment["NAMI_TAP_FROM_ENGINE"] = fromEngine;
        start.Environment["NAMI_DATA_PATH"] = Path.Combine(Directory, "nami.duckdb");
        start.Environment["NAMI_OTLP_PORT"] = otlpPort.ToString(CultureInfo.InvariantCulture);
        start.Environment["NAMI_GRPC_PORT"] = LoopbackPort.Next().ToString(CultureInfo.InvariantCulture);
        start.Environment["NAMI_OTLP_AUTH_MODE"] = "Unsecured";
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";
        // Diagnostics of the engine. A warning at every start: Kestrel says that it overrides this address (the
        // runtime image set it until the Dockerfile cleared it). Failures that get logged, under nami's own
        // category and with their stack frames: the exports below. No log level is set here, so the test holds
        // whatever level the engine keeps ASP.NET Core's own log at.
        start.Environment["ASPNETCORE_HTTP_PORTS"] = "8080";

        var stdout = new ConcurrentQueue<string>();
        var stderr = new ConcurrentQueue<string>();
        var expected = new List<long> { 1 };
        // What went wrong while the host was driven, if anything. It is reported after the channels have been
        // read: a corrupted channel is the cause, and a host that ended or stopped answering is what follows.
        string? trouble = null;
        int? exitCode = null;
        using var http = new HttpClient();
        var host = await OwnedProcess.StartAsync(start, context.CancellationToken);
        var readOutput = Task.Run(async () =>
        {
            while (await host.StandardOutput.ReadLineAsync(context.CancellationToken) is { } line) stdout.Enqueue(line);
        }, context.CancellationToken);
        var readErrors = Task.Run(async () =>
        {
            while (await host.StandardError.ReadLineAsync(context.CancellationToken) is { } line) stderr.Enqueue(line);
        }, context.CancellationToken);
        try
        {
            async Task SendAsync(string line)
            {
                await host.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.CancellationToken);
                await host.StandardInput.BaseStream.FlushAsync(context.CancellationToken);
            }

            bool Answered(long id)
            {
                return stdout.Any(line => line.Contains($"\"id\":{id},", StringComparison.Ordinal) ||
                                          line.Contains($"\"id\":{id}}}", StringComparison.Ordinal));
            }

            async Task<string?> WaitForAnswersAsync(IReadOnlyCollection<long> ids, TimeSpan deadline)
            {
                var waited = Stopwatch.StartNew();
                while (!ids.All(Answered))
                {
                    if (host.HasExited) return $"The host ended with code {host.ExitCode} while requests were unanswered.";
                    if (waited.Elapsed > deadline) return $"Not every request was answered within {deadline.TotalSeconds:F0} s.";
                    await Task.Delay(TimeSpan.FromMilliseconds(25), context.CancellationToken);
                }

                return null;
            }

            async Task<string?> RefusedExportAsync(HttpContent export)
            {
                try
                {
                    using var response = await http.PostAsync($"http://127.0.0.1:{otlpPort}/v1/traces", export, context.CancellationToken);
                    return response.StatusCode == HttpStatusCode.BadRequest ? null : $"An export that cannot be stored was answered {response.StatusCode}.";
                }
                catch (HttpRequestException error)
                {
                    return "The engine's OTLP listener did not answer: " + error.Message;
                }
            }

            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"channel-separation","version":"1"}}}""");
            trouble = await WaitForAnswersAsync([1], TimeSpan.FromSeconds(60));
            if (trouble is null) await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

            // Each round: two tool calls (one answered with a result, one refused for its cursor), two lines the
            // host cannot serve and reports on standard error, and four exports the engine cannot store and logs.
            for (var round = 0; round < Rounds && trouble is null; round++)
            {
                var call = 100 + round * 2;
                expected.AddRange([call, call + 1]);
                await SendAsync(ToolCall(call, "sources_status", "{}"));
                await SendAsync("warn: this line is no JSON, and says so the way a log line would");
                await SendAsync(ToolCall(call + 1, "sources_status", """{"cursor":"no cursor of nami"}"""));
                await SendAsync("""{"id":"no-version","method":"tools/list"}""");
                for (var export = 0; export < RefusedExportsPerRound / 2 && trouble is null; export++)
                {
                    using var noJson = new StringContent("""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"zz"}]}]}]}""",
                        Encoding.UTF8, "application/json");
                    using var noProtobuf = new ByteArrayContent("neither protobuf nor anything else"u8.ToArray());
                    noProtobuf.Headers.ContentType = new("application/x-protobuf");
                    trouble = await RefusedExportAsync(noJson) ?? await RefusedExportAsync(noProtobuf);
                }
            }

            trouble ??= await WaitForAnswersAsync(expected, TimeSpan.FromSeconds(60));
            if (!host.HasExited)
            {
                // The end of MCP input stops the host, and the host stops the engine.
                await host.StandardInput.DisposeAsync();
                using var stopped = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                stopped.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await host.WaitForExitAsync(stopped.Token);
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                {
                    trouble ??= "The host did not end within 30 s of the end of its input.";
                }
            }

            if (host.HasExited) exitCode = host.ExitCode;
        }
        finally
        {
            // The ownership host keeps the pipes open; disposing it ends them and every descendant.
            await host.DisposeAsync();
            await Task.WhenAll(readOutput, readErrors).WaitAsync(TimeSpan.FromSeconds(10), context.CancellationToken);
        }

        // MCP: every line the host wrote to standard output is one JSON-RPC message, and every request was
        // answered exactly once.
        var answers = new List<long>();
        var parseErrors = 0;
        foreach (var line in stdout)
        {
            JsonRpcMessage? message = null;
            JsonException? notJson = null;
            try
            {
                message = JsonSerializer.Deserialize<JsonRpcMessage>(line, McpJsonUtilities.DefaultOptions);
            }
            catch (JsonException error)
            {
                notJson = error;
            }

            Assert.IsNull(notJson, $"A line on the host's standard output is no MCP message ({notJson?.Message}): {line}");

            Assert.IsNotNull(message, "A line on the host's standard output is no MCP message: " + line);
            using var frame = JsonDocument.Parse(line);
            Assert.AreEqual("2.0", frame.RootElement.GetProperty("jsonrpc").GetString(), line);
            if (message is not (JsonRpcResponse or JsonRpcError)) continue;
            // A line that is no JSON has no id to answer under: its answer is a parse error with "id": null.
            var id = frame.RootElement.GetProperty("id");
            if (id.ValueKind != JsonValueKind.Null)
            {
                answers.Add(id.GetInt64());
                continue;
            }

            Assert.AreEqual(-32700, frame.RootElement.GetProperty("error").GetProperty("code").GetInt32(), line);
            parseErrors++;
        }

        // The private channel: every line in either direction is one frame of the contract. The engine's side
        // first: it writes before the host does.
        var answered = new List<string>();
        foreach (var line in await ReadFramesAsync(fromEngine, "from the engine"))
        {
            EngineResponse? reply = null;
            JsonException? notJson = null;
            try
            {
                reply = JsonSerializer.Deserialize(line, ContractTypes.TypeInfo<EngineResponse>());
            }
            catch (JsonException error)
            {
                notJson = error;
            }

            Assert.IsNull(notJson, $"A line from the engine is no frame ({notJson?.Message}): {line}");

            Assert.IsNotNull(reply, "A line from the engine is no frame: " + line);
            Assert.AreEqual(ContractRevision.Value, reply.Revision, line);
            answered.Add(reply.Id);
        }

        var called = new List<string>();
        foreach (var line in await ReadFramesAsync(toEngine, "to the engine"))
        {
            using var frame = ParseFrame(line, "to the engine");
            Assert.AreEqual(ContractRevision.Value, frame.RootElement.GetProperty("revision").GetString(), line);
            Assert.AreEqual("call", frame.RootElement.GetProperty("method").GetString(), line);
            Assert.AreEqual("sources_status", frame.RootElement.GetProperty("name").GetString(), line);
            called.Add(frame.RootElement.GetProperty("id").GetString()!);
        }

        // Only now what the run itself showed: with whole channels nothing went wrong, and every request and
        // every call was answered exactly once.
        var errors = string.Join('\n', stderr);
        Assert.IsNull(trouble, $"{trouble} Standard error ends with: {string.Join(" | ", stderr.TakeLast(5))}");
        Assert.AreEqual(0, exitCode, "The host must end cleanly when its input ends. Standard error: " + errors);
        Assert.AreSequenceEqual(expected.Order().ToArray(), answers.Order().ToArray());
        Assert.AreEqual(Rounds, parseErrors, "Each line that is no JSON is answered once, with a parse error.");
        Assert.IsGreaterThan(Rounds - 1, called.Count, "At least one frame to the engine in every round.");
        Assert.AreSequenceEqual(called.Append("ready").Order(StringComparer.Ordinal).ToArray(),
            answered.Order(StringComparer.Ordinal).ToArray(), "One frame from the engine at start and one for every call.");

        // And the diagnostics were written, by both processes, while those frames were exchanged.
        Assert.Contains("warn: Microsoft.AspNetCore.Server.Kestrel", errors, "The engine's warning at start.");
        Assert.IsGreaterThan(Rounds * RefusedExportsPerRound - 1,
            stderr.Count(static line => line.StartsWith("warn: OtlpTracesEndpoint", StringComparison.Ordinal)),
            "The engine logs every export it could not store, under nami's own category.");
        Assert.IsGreaterThan(Rounds * RefusedExportsPerRound - 1,
            stderr.Count(static line => line.Contains("   at Nami.", StringComparison.Ordinal)),
            "Each of those log entries carries stack frames: several lines of diagnostics for one export.");
        Assert.IsGreaterThan(Rounds - 1, stderr.Count(static line => line.Contains("\"jsonrpc\"", StringComparison.Ordinal)),
            "The host reports each line without a JSON-RPC version; its report is itself shaped like JSON.");
        Assert.AreEqual(Rounds, stderr.Count(static line => line.Contains("-32700", StringComparison.Ordinal)),
            "The host reports each line that is no JSON, once.");
        context.WriteLine($"{stdout.Count} MCP frames, {called.Count} frames to the engine, {answered.Count} from it, " +
                          $"{stderr.Count} lines of diagnostics.");
    }

    private static string ToolCall(long id, string tool, string arguments)
    {
        return "{\"jsonrpc\":\"2.0\",\"id\":" + id.ToString(CultureInfo.InvariantCulture) +
               ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + "}}";
    }

    /// <summary>
    ///     The lines of one direction of the private channel, read strictly: the bytes must be UTF-8 without a
    ///     byte order mark, there must be at least one frame, the last one must end with a line feed, and no
    ///     line may be empty. Whether a line is a frame is the caller's check.
    /// </summary>
    private async Task<string[]> ReadFramesAsync(string file, string direction)
    {
        var bytes = await File.ReadAllBytesAsync(file, context.CancellationToken);
        Assert.IsNotEmpty(bytes, $"Nothing was sent {direction}.");
        Assert.IsFalse(bytes.AsSpan().StartsWith("\uFEFF"u8), $"The channel {direction} starts with a byte order mark.");
        var text = "";
        DecoderFallbackException? notUtf8 = null;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            notUtf8 = error;
        }

        Assert.IsNull(notUtf8, $"The bytes {direction} are not UTF-8: {notUtf8?.Message}");

        Assert.IsTrue(text.EndsWith('\n'), $"The last frame {direction} is not whole: it has no line feed.");
        var lines = text[..^1].Split('\n');
        for (var index = 0; index < lines.Length; index++)
            Assert.AreNotEqual("", lines[index], $"Line {index + 1} {direction} is empty; a frame is one line of JSON.");
        return lines;
    }

    private static JsonDocument ParseFrame(string line, string direction)
    {
        // JsonDocument.Parse returns a document or throws, so a null frame means the line was no JSON.
        JsonDocument? frame = null;
        JsonException? notJson = null;
        try
        {
            frame = JsonDocument.Parse(line);
        }
        catch (JsonException error)
        {
            notJson = error;
        }

        Assert.IsNotNull(frame, $"A line {direction} is no frame ({notJson?.Message}): {line}");
        Assert.AreEqual(JsonValueKind.Object, frame.RootElement.ValueKind, $"A line {direction} is no frame: {line}");
        return frame;
    }
}
