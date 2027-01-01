using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using Microsoft.Extensions.Options;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Engine;
using Nami.Api.Contracts.Health;
using Nami.ApiKeys;
using Nami.Collector.Storage;
using Nami.SemanticConventions;
using Nami.Telemetry;
using Nami.Tools;

namespace Nami.Hosting;

/// <summary>
///     The private, bounded JSONL connection owned by the TypeScript supervisor, over the process's standard input and
///     output unless other streams are given. Only the end of the input ends it: a frame it cannot serve is refused for
///     its id, or dropped with one line on <paramref name="diagnostics" /> when it names none.
/// </summary>
internal sealed class EngineProtocol(
    IServiceProvider services,
    CancellationToken stopping,
    Stream? input = null,
    Stream? output = null,
    TextWriter? diagnostics = null,
    TimeSpan? writeTimeout = null,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    /// <summary>The longest id a refusal echoes; a longer one is the host's fault and is dropped like a frame without id.</summary>
    private const int MaxRefusedIdLength = 128;

    // What nami's own telemetry says in place of a tool name that is none of nami's tools.
    private const string OtherTool = "_OTHER";

    /// <summary>
    ///     Maximum time to wait for a stalled peer to drain stdout before closing the private pipe connection.
    /// </summary>
    internal static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(30);

    private readonly TextWriter _diagnostics = diagnostics ?? Console.Error;
    private readonly SemaphoreSlim _execution = new(EngineLimits.WorkersDefault);
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly PipeWriter _output = PipeWriter.Create(output ?? Console.OpenStandardOutput());
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
    private readonly PipeReader _reader = PipeReader.Create(input ?? Console.OpenStandardInput());
    private readonly List<Task> _tasks = [];
    private readonly TimeProvider _timeProvider = timeProvider ?? services.GetService<TimeProvider>() ?? TimeProvider.System;
    private readonly SemaphoreSlim _writes = new(1);
    private readonly TimeSpan _writeTimeout = ValidateWriteTimeout(writeTimeout);
    private Task? _abandonedWrite;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _reader.CompleteAsync();
            // Do not complete PipeWriter while a write abandoned on shutdown is still stuck on stdout.
            if (_abandonedWrite is null || _abandonedWrite.IsCompleted)
                await _output.CompleteAsync();
        }
        finally
        {
            _lifetime.Dispose();
            _writes.Dispose();
            _execution.Dispose();
        }
    }

    internal static async Task RunAsync(IServiceProvider services, CancellationToken stopping, Stream? input = null,
        Stream? output = null, TextWriter? diagnostics = null, TimeSpan? writeTimeout = null, TimeProvider? timeProvider = null)
    {
        await using var protocol = new EngineProtocol(services, stopping, input, output, diagnostics, writeTimeout, timeProvider);
        await protocol.ProcessAsync();
    }

    private static TimeSpan ValidateWriteTimeout(TimeSpan? writeTimeout)
    {
        var value = writeTimeout ?? DefaultWriteTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, nameof(writeTimeout));
        return value;
    }

    private async Task ProcessAsync()
    {
        try
        {
            var (ready, readyError) = await HealthAsync(services, _timeProvider, _lifetime.Token);
            await Respond("ready", ready, readyError);
            // Inside a frame longer than the limit: its bytes are discarded as they arrive, up to the next newline.
            var skipping = false;
            while (!_lifetime.IsCancellationRequested)
            {
                var read = await _reader.ReadAsync(_lifetime.Token);
                var buffer = read.Buffer;
                while (buffer.PositionOf((byte)'\n') is { } end)
                {
                    var frame = buffer.Slice(0, end);
                    buffer = buffer.Slice(buffer.GetPosition(1, end));
                    if (skipping)
                        skipping = false;
                    else if (frame.Length > EngineLimits.MaxFrameBytesDefault)
                        Drop("a frame longer than the frame limit");
                    else
                        await Accept(frame);
                }

                if (skipping || buffer.Length > EngineLimits.MaxFrameBytesDefault)
                {
                    if (!skipping) Drop("a frame longer than the frame limit");
                    skipping = true;
                    buffer = buffer.Slice(buffer.End);
                }

                _reader.AdvanceTo(buffer.Start, buffer.End);
                if (!read.IsCompleted)
                    continue;
                if (!buffer.IsEmpty) throw new InvalidDataException("Incomplete engine frame.");
                break;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            await _lifetime.CancelAsync();
            await Task.WhenAll(_tasks);
        }
    }

    /// <summary>
    ///     One complete frame within the limit. The host frees a request's slot when it reads the reply or when its
    ///     caller goes away, and may fill that slot with its next frame at once; so the entry of a cancelled call
    ///     leaves <see cref="_pending" /> here, when the cancel is read, and the entry of an answered call before its
    ///     reply is written (<see cref="Reply" />). With both, no frame of a host that keeps the shared limit meets a
    ///     full table (eng/proofs, Design.fixed_noRefusal; either change alone is refuted there). A frame that does,
    ///     or that repeats a live id or names another contract revision, is refused for its id and the loop reads on.
    /// </summary>
    private async ValueTask Accept(ReadOnlySequence<byte> frame)
    {
        var command = Decode(frame, out var refused);
        if (command is not { } parsed)
        {
            if (refused is null)
                Drop("a frame that is not an engine request");
            else
                await Respond(refused, ToolDispatcher.Error("invalid_argument",
                    "The engine could not decode this request.").Content, true);
            return;
        }

        var cancel = parsed switch
        {
            EngineCancel value => value,
            EngineCall or EngineHealth or EngineCreateProject or EngineFindProject or EngineDeleteProject or null => null
        };
        if (cancel is not null)
        {
            if (cancel.Revision != ContractRevision.Value)
                Drop("a cancel frame for another contract revision");
            else if (_pending.TryGetValue(cancel.Id, out var active) &&
                     _pending.TryRemove(KeyValuePair.Create(cancel.Id, active)))
                active.Cancel();
            return;
        }

        var (id, revision) = parsed switch
        {
            EngineCall request => (request.Id, request.Revision),
            EngineHealth health => (health.Id, health.Revision),
            EngineCreateProject create => (create.Id, create.Revision),
            EngineFindProject find => (find.Id, find.Revision),
            EngineDeleteProject delete => (delete.Id, delete.Revision),
            EngineCancel => throw new UnreachableException(),
            null => throw new UnreachableException()
        };

        if (revision != ContractRevision.Value)
        {
            await Respond(id, ToolDispatcher.Error("collector_contract_mismatch",
                "The request names a different contract revision than this engine serves.").Content, true);
            return;
        }

        if (_pending.Count >= EngineLimits.MaxPendingDefault)
        {
            await Respond(id, ToolDispatcher.Error("collector_unavailable",
                "The engine already serves its limit of pending requests.", retryable: true).Content, true);
            return;
        }

        var call = new PendingCall(_lifetime.Token);
        if (!_pending.TryAdd(id, call))
        {
            call.Dispose();
            await Respond(id, ToolDispatcher.Error("invalid_argument",
                "The engine already serves a request with this id.", "id").Content, true);
            return;
        }

        _tasks.RemoveAll(static task => task.IsCompletedSuccessfully);
        _tasks.Add(Execute(parsed, id, call));
    }

    /// <summary>One line on the diagnostics stream for a frame that names no request to refuse.</summary>
    private void Drop(string what)
    {
        _diagnostics.WriteLine("nami engine: dropped " + what + ".");
    }

    private async Task Execute(EngineCommand command, string id, PendingCall cancellation)
    {
        var entered = false;
        var previous = Activity.Current;
        Activity? activity = null;
        HostedTurn? turn = null;
        try
        {
            var request = command switch
            {
                EngineCall call => call,
                EngineHealth or EngineCreateProject or EngineFindProject or EngineDeleteProject => (EngineCall?)null,
                EngineCancel => throw new UnreachableException(),
                null => throw new UnreachableException()
            };
            var options = services.GetRequiredService<IOptions<OtlpApiKeyOptions>>().Value;
            var store = services.GetRequiredService<INamiStore>();
            var credential = request is null ? null : await ResolveCallerAsync(request, options, store);
            // A hosted project waits for its own earlier call before it takes a worker from the others.
            turn = await HostedTurn.WaitAsync(store.Projects, credential?.ProjectId, cancellation.Token);
            await _execution.WaitAsync(cancellation.Token);
            entered = true;
            if (request is null)
            {
                var (answer, refused) = command switch
                {
                    EngineHealth => await HealthAsync(services, _timeProvider, cancellation.Token),
                    EngineCreateProject or EngineFindProject or EngineDeleteProject =>
                        await HostedCommands.RunAsync(store, command, cancellation.Token),
                    EngineCall or EngineCancel or null => throw new UnreachableException()
                };
                await Reply(id, cancellation, answer, refused);
                return;
            }

            if (options.IsApiKeyMode && (credential is null || !credential.Roles.HasFlag(ApiKeyRoles.Read)))
            {
                var denied = ToolDispatcher.Error("unauthorized", "A project-bound read credential is required.");
                await Reply(id, cancellation, denied.Content, true);
                return;
            }

            if (turn?.Refusal is { } refusal)
            {
                await Reply(id, cancellation, ToolDispatcher.Error("limit_reached", refusal.Message,
                    retryable: refusal.RetryAfterSeconds is not null).Content, true);
                return;
            }

            if (!ActivityContext.TryParse(request.Traceparent, request.Tracestate, out var parent))
                Activity.Current = null;
            // The name a caller sends is the caller's text. nami's own span and metric carry it only when it is the
            // name of one of nami's tools, taken from nami's own list; any other name is "_OTHER" and the span is
            // named by the method alone.
            var tool = ToolDispatcher.Names.FirstOrDefault(name => string.Equals(name, request.Name, StringComparison.Ordinal));
            activity = NamiTelemetry.Source.StartActivity(tool is null ? "tools/call" : "tools/call " + tool,
                ActivityKind.Server, parent);
            activity?.SetTag("mcp.method.name", "tools/call");
            activity?.SetTag("gen_ai.tool.name", tool ?? OtherTool);
            var started = _timeProvider.GetTimestamp();
            // On a hosted copy a call has an end of its own: it holds a worker the other projects wait for.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            if (turn is not null) deadline.CancelAfter(turn.Deadline);
            try
            {
                var toolService = services.GetRequiredService<NamiToolService>();
                turn?.MarkStarted();
                var result = await toolService.InvokeAsync(
                    request.Name, request.Input,
                    credential?.ProjectId ?? ProjectScope.DefaultProjectId,
                    deadline.Token);
                turn?.Answered(result.Content);
                if (result.IsError)
                {
                    activity?.SetStatus(ActivityStatusCode.Error);
                    if (result.Content.TryGetProperty("code", out var code))
                        activity?.SetTag(ErrorAttributes.Type, code.GetString());
                }

                await Reply(id, cancellation, result.Content, result.IsError);
            }
            catch (OperationCanceledException) when (turn is not null && !cancellation.Token.IsCancellationRequested)
            {
                await Reply(id, cancellation, ToolDispatcher.Error("limit_reached", turn.TooSlowMessage, "since",
                    hint: "Ask for a shorter window, one service or one session.").Content, true);
            }
            finally
            {
                var elapsed = _timeProvider.GetElapsedTime(started);
                turn?.Took(elapsed);
                NamiTelemetry.Duration.Record(elapsed.TotalSeconds,
                    new KeyValuePair<string, object?>("mcp.method.name", "tools/call"),
                    new KeyValuePair<string, object?>("gen_ai.tool.name", tool ?? OtherTool));
            }
        }
        catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            NamiTelemetry.RecordException(error, services.GetRequiredService<ILoggerFactory>().CreateLogger("nami"));
            var failure = ToolDispatcher.Error("internal_error", "The engine could not complete the request.");
            await Reply(id, cancellation, failure.Content, true);
        }
        finally
        {
            activity?.Dispose();
            Activity.Current = previous;
            if (entered) _execution.Release();
            turn?.Dispose();
            // By value: after a cancel freed this id, the same id may name a newer call.
            _pending.TryRemove(KeyValuePair.Create(id, cancellation));
            cancellation.Dispose();
        }
    }

    // A caller who signed in on a hosted copy is named by the hash of the read key the sign-in stands for.
    private static ValueTask<ProjectApiKey?> ResolveCallerAsync(EngineCall request, OtlpApiKeyOptions options, INamiStore store) =>
        request.SignedIn is { } keyHash
            ? OtlpApiKeyValidator.ResolveHashAsync(keyHash, store)
            : OtlpApiKeyValidator.ResolveAsync(request.Credential, options, store);

    /// <summary>
    ///     Frees the call's slot, then writes its reply: the host frees its own slot when it reads the reply, so the
    ///     entry must be gone before the reply can arrive. A call whose entry a cancel frame already removed is not
    ///     answered; the host stopped waiting for it when it wrote the cancel.
    /// </summary>
    private async Task Reply(string id, PendingCall call, JsonElement result, bool error)
    {
        if (_pending.TryRemove(KeyValuePair.Create(id, call))) await Respond(id, result, error);
    }

    private async Task Respond(string id, JsonElement result, bool error)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        await using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonSerializer.Serialize(writer, new EngineResponse
            {
                Id = id,
                Revision = ContractRevision.Value,
                Result = result,
                IsError = error
            }, ContractTypes.TypeInfo<EngineResponse>());
        }

        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);

        await _writes.WaitAsync(_lifetime.Token);
        try
        {
            using var stallTimer = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var delayTask = Task.Delay(_writeTimeout, _timeProvider, stallTimer.Token);
            var writeTask = _output.WriteAsync(buffer.WrittenMemory, _lifetime.Token).AsTask();
            var first = await Task.WhenAny(writeTask, delayTask);
            if (first == writeTask)
            {
                await stallTimer.CancelAsync();
                await writeTask;
                return;
            }

            if (!_lifetime.IsCancellationRequested)
            {
                _diagnostics.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"nami engine: the host has not read stdout for {_writeTimeout.TotalSeconds:0.#} s; replies wait."));
                // Keep waiting intact until the host resumes reading or the engine stops; never tear a JSON frame.
                var stopped = WaitForCancellationAsync(_lifetime.Token);
                if (await Task.WhenAny(writeTask, stopped) == writeTask)
                {
                    await writeTask;
                    return;
                }
            }

            // Shutdown while stdout is blocked: abandon the stuck write cleanly so shutdown never hangs.
            _output.CancelPendingFlush();
            _abandonedWrite = writeTask;
            _ = writeTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new OperationCanceledException(_lifetime.Token);
        }
        finally
        {
            _writes.Release();
        }
    }

    private static Task WaitForCancellationAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.CompletedTask;
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), source);
        _ = source.Task.ContinueWith(static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
            registration, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return source.Task;
    }

    /// <summary>
    ///     Decodes one frame. The host forwards an agent's tool arguments and <c>_meta</c> trace context unchanged, so a
    ///     frame can name its request and still not decode: arguments nested past the reader's depth, a string holding an
    ///     unpaired UTF-16 surrogate. That request is refused alone, by the id in <paramref name="refused" />; a frame
    ///     whose id cannot be read leaves it null.
    /// </summary>
    private static EngineCommand? Decode(ReadOnlySequence<byte> frame, out string? refused)
    {
        refused = null;
        try
        {
            using var document = JsonDocument.Parse(frame);
            if (ContractJson.Validate("Engine.EngineCommand", document.RootElement) is { } issue)
                throw new InvalidDataException("Invalid engine command: " + issue.Field);
            var command = document.RootElement.Deserialize(ContractTypes.TypeInfo<EngineCommand>());
            if (command is null)
                throw new InvalidDataException("Missing engine command.");
            return command;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            refused = RequestId(frame) is { Length: <= MaxRefusedIdLength } id ? id : null;
            return null;
        }
    }

    /// <summary>The frame's request id, read without a depth bound, or null when the frame names none.</summary>
    private static string? RequestId(ReadOnlySequence<byte> frame)
    {
        var reader = new Utf8JsonReader(frame, new JsonReaderOptions { MaxDepth = EngineLimits.MaxFrameBytesDefault });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isId = reader.ValueTextEquals("id"u8);
                if (!reader.Read()) return null;
                if (isId) return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                reader.Skip();
            }

            return null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<(JsonElement Report, bool IsError)> HealthAsync(
        IServiceProvider services, TimeProvider timeProvider, CancellationToken cancellation)
    {
        var started = timeProvider.GetTimestamp();
        var store = services.GetRequiredService<INamiStore>();
        if (store.WriterFailure is not null)
        {
            var failedDurationMs = timeProvider.GetElapsedTime(started).TotalMilliseconds;
            return (ContractJson.Serialize(new HealthReport
            {
                Status = HealthStatus.Unhealthy,
                TotalDurationMs = failedDurationMs,
                ContractRevision = ContractRevision.Value,
                Entries = new Dictionary<string, HealthCheckEntry>
                {
                    ["duckdb"] = new()
                    {
                        Status = HealthStatus.Unhealthy,
                        Description = "DuckDB writer stopped after a failure; the store accepts no writes",
                        DurationMs = failedDurationMs
                    }
                }
            }), true);
        }

        await store.GetStorageStatsAsync(ProjectScope.DefaultProjectId, cancellation);
        var durationMs = timeProvider.GetElapsedTime(started).TotalMilliseconds;
        return (ContractJson.Serialize(new HealthReport
        {
            Status = HealthStatus.Healthy,
            TotalDurationMs = durationMs,
            ContractRevision = ContractRevision.Value,
            Entries = new Dictionary<string, HealthCheckEntry>
            {
                ["duckdb"] = new()
                { Status = HealthStatus.Healthy, DurationMs = durationMs }
            }
        }), false);
    }

    private sealed class PendingCall(CancellationToken parent) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        private bool _disposed;

        internal CancellationToken Token
        {
            get
            {
                lock (_gate) return _source.Token;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _source.Dispose();
            }
        }

        internal void Cancel()
        {
            lock (_gate)
            {
                if (!_disposed) _source.Cancel();
            }
        }
    }
}
