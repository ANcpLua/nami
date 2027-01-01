using System.Text.Json.Nodes;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Tools;
using Nami.Collector.Storage;

namespace Nami.Tools;

/// <summary>
///     The errors programs recorded in a window, each once. What counts as an error, when two records tell of the same one
///     and what the count of a group counts is written, with the reasons, in docs/specs/agent-tools.md, "What counts as an
///     error".
///     <para>
///         The log records go in before the spans: what a span recorded of an exception is compared with what the logs
///         written inside it say.
///     </para>
/// </summary>
internal sealed class RecordedErrors(ToolWindow window)
{
    private const string Unknown = "unknown";

    /// <summary>How bad a failure of a span is: with the status error the program itself says that the operation failed.</summary>
    private const byte FailedSpan = 17;

    private readonly Dictionary<(string Service, string Operation, string TraceId, string SpanId), (Operation? Span, List<Recorded> Records)> _logged = [];
    private readonly Dictionary<(string Service, string Operation), List<Error>> _errors = [];

    /// <summary>
    ///     Whether a log record carries an exception. Its name does not decide it: a logger gives the record none or one of its
    ///     own, and the conventions name such an event after the operation (<c>http.client.request.exception</c>).
    /// </summary>
    internal static bool CarriesException(string? eventName, string? attributesJson) =>
        ToolValues.EventName(eventName, attributesJson) == "exception" ||
        Attribute(attributesJson, "exception.type") is not null || Attribute(attributesJson, "exception.message") is not null;

    /// <summary>
    ///     What the exception of a log record is called, by a group of errors and by a hit of a log search, so that the name of
    ///     the one finds the other: its class, without one the record's <c>error.type</c>, without both the word exception.
    /// </summary>
    internal static string NameOfException(string? attributesJson) =>
        Attribute(attributesJson, "exception.type") ?? Attribute(attributesJson, "error.type") ?? "exception";

    /// <summary>The text of an attribute; an empty one says as little as none.</summary>
    internal static string? Attribute(string? json, string key) => ToolValues.Attribute(json, key) is { Length: > 0 } text ? text : null;

    internal void AddLog(string? service, string? traceId, string? spanId, string? spanName, string? logger,
        byte severityNumber, ulong time, string? eventName, string? attributesJson, ulong? spanStart = null, int? spanStatus = null,
        string? call = null)
    {
        // DEBUG and TRACE (1 to 8): the program says that this exception is no problem.
        if (severityNumber is >= 1 and <= 8 || !window.Contains(time, "logs") || !CarriesException(eventName, attributesJson)) return;
        var operation = spanName ?? "log";
        var recorded = new Recorded(NameOfException(attributesJson), Attribute(attributesJson, "exception.message"),
            time, true, logger, severityNumber);
        // Outside of a span nothing shows that two records tell of the same error.
        if (traceId is null || spanId is null)
        {
            AddOnce(ErrorsIn(service ?? Unknown, operation), traceId, null, [recorded], []);
        }
        else
        {
            var span = (service ?? Unknown, operation, traceId, spanId);
            if (!_logged.TryGetValue(span, out var logged))
                _logged[span] = logged = (spanStart is { } started ? new Operation(spanId, started, spanStatus == 2, call) : null, []);
            logged.Records.Add(recorded);
        }
    }

    /// <summary>Adds a span that ran during the window, after the logs written inside it.</summary>
    internal void AddSpan(string? service, string traceId, string spanId, string name, ulong startTimeUnixNano,
        ulong endTimeUnixNano, int? statusCode, string? eventsJson, string? attributesJson, string? call = null)
    {
        var errors = ErrorsIn(service ?? Unknown, name);
        _logged.Remove((service ?? Unknown, name, traceId, spanId), out var logged);
        var onSpan = (SpanChildStorage.DeserializeEvents(eventsJson) ?? []).Where(static e => e.Name == "exception")
            .Select(e => new Recorded(Attribute(e.AttributesJson, "exception.type") ?? "exception",
                Attribute(e.AttributesJson, "exception.message"), e.TimeUnixNano == 0 ? startTimeUnixNano : e.TimeUnixNano))
            .ToArray();
        var operation = new Operation(spanId, startTimeUnixNano, statusCode == 2, call);
        List<Recorded> records = [.. logged.Records ?? [], .. onSpan.Where(e => window.Contains(e.Time, "traces"))];
        if (statusCode != 2)
        {
            AddOnce(errors, traceId, operation, records, []);
            return;
        }

        // A failed span always counts, with one error at ERROR or above. An exception of a class the span names itself, in an
        // event or as its error.type, is its failure, however a logger called it. Where the span names none, an exception that a
        // log inside it has at ERROR stands for it. Nothing else explains why the span failed: then its failure is an error of
        // its own, beside what was logged in it.
        var cause = Attribute(attributesJson, "error.type");
        var failedWith = onSpan.Select(static e => e.Type).Append(cause is null || IsOnlyACode(cause) ? null : cause).OfType<string>().Select(ClassName).ToHashSet(StringComparer.Ordinal);
        var before = errors.Count;
        AddOnce(errors, traceId, operation, records, failedWith);
        if (errors.Skip(before).Any(e => failedWith.Count == 0 ? e.SeverityNumber >= FailedSpan : failedWith.Contains(ClassName(e.Type)))) return;
        // It counts at its start, or at its end when it began before the window: also at an end after the window, which is the
        // moment of the question, because the clock of a sender may run ahead.
        var failed = window.Contains(startTimeUnixNano, "traces") ? startTimeUnixNano : endTimeUnixNano;
        // The span has no exception in the window. The last one it recorded outside of it still says what it failed with.
        var last = onSpan.MaxBy(static e => e.Time);
        errors.Add(new Error(last?.Type ?? cause ?? "error", failed, traceId,
            last is null ? "span_status" : "span_event", FailedSpan, operation));
    }

    private List<Error> ErrorsIn(string service, string operation)
    {
        if (!_errors.TryGetValue((service, operation), out var errors)) _errors[(service, operation)] = errors = [];
        return errors;
    }

    /// <summary>
    ///     Adds what one span and the logs written inside it recorded. One class of exception with one message is one
    ///     exception, written down again by another logger on its way up or by the span itself. One place that wrote it
    ///     down several times saw it several times, as a job does whose parcels fail alike; so the place with the most
    ///     records says how many errors there were.
    /// </summary>
    /// <param name="failedWith">The classes a failed span names itself: an exception of such a class is at least an ERROR.</param>
    private static void AddOnce(List<Error> errors, string? traceId, Operation? operation, List<Recorded> records, HashSet<string> failedWith)
    {
        if (records is [var only])
        {
            Add(records, [only]);
            return;
        }

        foreach (var sameClass in records.GroupBy(static r => ClassName(r.Type), StringComparer.Ordinal))
        {
            // A record without a message may tell of any of the others, so it goes with one of them.
            var message = sameClass.Select(static r => r.Message).Where(static text => text is not null).Min(StringComparer.Ordinal);
            foreach (var same in sameClass.GroupBy(r => r.Message ?? message, StringComparer.Ordinal))
            {
                Add([.. same], same.GroupBy(static r => (r.InLog, r.Logger)).OrderByDescending(static place => place.Count())
                    .ThenByDescending(static place => place.Key.InLog)
                    .ThenBy(static place => place.Key.Logger, StringComparer.Ordinal).First());
            }
        }

        void Add(List<Recorded> same, IEnumerable<Recorded> most)
        {
            var logs = same.Where(static r => r.InLog).ToArray();
            // The class as the logs name it: that is the text a search of the logs finds. The shortest of several names stands in
            // the others, which have the namespace before it.
            var type = logs.Select(static r => r.Type).OrderBy(static name => name.Length).ThenBy(static name => name, StringComparer.Ordinal)
                .FirstOrDefault();
            var severity = logs.Select(static r => r.SeverityNumber).DefaultIfEmpty().Max();
            if (failedWith.Contains(ClassName(same[0].Type))) severity = Math.Max(severity, FailedSpan);
            errors.AddRange(most.Select(r => new Error(type ?? r.Type, r.Time, traceId,
                type is null ? "span_event" : "log_event", severity, operation)));
        }
    }

    // An error.type that says no more than that the operation failed: a status code, or the conventions' word for any other error.
    private static bool IsOnlyACode(string errorType) => errorType == "_OTHER" || errorType.All(char.IsAsciiDigit);

    // The .NET and the Python SDK (1.22.0 and 1.46.2) name a class with its namespace on the span and without it in the log
    // record of the same exception. The arguments of a generic class stand behind ` or [. A malformed trailing separator
    // (such as "foo." or "bar+") leaves the original name intact so unrelated types do not collapse to "".
    internal static string ClassName(string type)
    {
        var name = type.AsSpan();
        if (name.IndexOfAny('`', '[') is > 0 and var arguments) name = name[..arguments];
        var separator = name.LastIndexOfAny('.', '+');
        if (separator < 0) return name.ToString();
        return separator < name.Length - 1 ? name[(separator + 1)..].ToString() : type;
    }

    /// <param name="examined">The spans and log records of the window the question covers.</param>
    /// <param name="errorLogsWithoutException">Those log records at ERROR or above that carry no exception.</param>
    /// <param name="change">What ran on both sides of a change, when the question names one.</param>
    internal ToolRows Rows(long examined, long errorLogsWithoutException, ChangeInWindow? change = null)
    {
        // What is left was logged in spans that recorded no error themselves or have not arrived.
        foreach (var ((service, operation, traceId, _), (span, records)) in _logged)
            AddOnce(ErrorsIn(service, operation), traceId, span, records, []);

        // An error of one program is not that of another, however alike the two are named.
        var groups = _errors.OrderBy(static place => place.Key.Operation, StringComparer.Ordinal)
            .ThenBy(static place => place.Key.Service, StringComparer.Ordinal)
            .SelectMany(static place => place.Value.GroupBy(static e => e.Type, StringComparer.Ordinal), static (place, errors) => (place.Key, Errors: errors))
            .OrderByDescending(static g => g.Errors.Count())
            .ThenBy(static g => g.Errors.Key, StringComparer.Ordinal)
            .Select(g => new ErrorGroup
            {
                Service = g.Key.Service,
                ErrorType = g.Errors.Key,
                Operation = g.Key.Operation,
                FirstSeen = ToolDispatcher.Timestamp(g.Errors.Min(static e => e.Time)),
                LastSeen = ToolDispatcher.Timestamp(g.Errors.Max(static e => e.Time)),
                Count = g.Errors.LongCount(),
                Severity = g.Errors.Max(static e => e.SeverityNumber) is > 0 and var highest ? ToolValues.Severity(highest) : null,
                Source = g.Errors.Any(static e => e.Source == "log_event") ? "log_event" :
                    g.Errors.Any(static e => e.Source == "span_event") ? "span_event" : "span_status",
                ExampleTraceId = g.Errors.Select(static e => e.TraceId).Where(static t => t is not null)
                    .Order(StringComparer.Ordinal).FirstOrDefault(),
                SinceChange = change is null ? null : SinceChangeOf(g.Key, [.. g.Errors], change)
            }).ToArray();
        return new ToolRows("groups", RowsOnDemand.Of(groups), examined, ["traces", "logs"], ContractFields.For<ProjectedErrorGroup>(),
            Context: new JsonObject { ["error_logs_without_exception"] = errorLogsWithoutException });
    }

    /// <summary>
    ///     Whether an error still comes after a change. An operation that failed with something else shows nothing about it, so it is left
    ///     out before the change and told apart after it: a program that now fails at its first line never comes to the error of its last.
    ///     Each call is judged by itself, and the group has the word of the worst.
    /// </summary>
    private SinceChange SinceChangeOf((string Service, string Operation) place, Error[] errors, ChangeInWindow change)
    {
        var changedAt = change.ChangedAtUnixNano;
        var calls = errors.Where(static e => e.Span is not null).DistinctBy(static e => (e.TraceId, e.Span)).Select(static e => e.Span!.Value)
            .GroupBy(static one => one.Call, StringComparer.Ordinal).ToArray();
        ulong[] alone = [.. errors.Where(static e => e.Span is null).Select(static e => e.Time)];
        var start = NamiTimeConversions.ToUnixNanoUnsigned(window.Start);
        var verdicts = calls.Select(call => OfCall([.. call], change.Spans.GetValueOrDefault((place.Service, place.Operation, call.Key)), calls.Length > 1 ? call.Key ?? place.Operation : null));
        if (alone.Length > 0)
            verdicts = verdicts.Append(ChangeVerdict.Of(Side(start, null, alone.Count(time => time < changedAt)), Side(changedAt, null, alone.Count(time => time >= changedAt))));
        return ChangeVerdict.WorstOf(verdicts);

        SinceChange OfCall(Operation[] failures, SpansAroundChange ran, string? call)
        {
            var before = failures.Where(one => one.Started < changedAt).ToArray();
            var after = failures.Where(one => one.Started >= changedAt).ToArray();
            // A caught error leaves its span without the error status, so it is among those that did not fail already; the larger number
            // is for a filter that a log record matches and its span does not.
            var (failedBefore, ranBefore) = ((long)before.Length, Math.Max(before.Length, ran.NotFailedBefore + before.Count(static one => one.Failed)));
            var ranAfter = Math.Max(after.Length, ran.NotFailedAfter + after.Count(static one => one.Failed));
            var otherwise = Math.Max(0, ran.After - ran.NotFailedAfter - after.Count(static one => one.Failed));
            var since = start;
            var inARow = before.Where(one => one.Failed && one.Started > (ran.LastNotFailedBefore ?? 0)).ToArray();
            if (inARow.Length >= ChangeVerdict.FailuresThatAreNoChance)
                (since, failedBefore, ranBefore) = (inARow.Min(static one => one.Started), inARow.Length, inARow.Length);

            return ChangeVerdict.Of(Side(since, ranBefore, failedBefore), Side(changedAt, ranAfter + otherwise, after.Length, otherwise), ran.TooRecent, call);
        }

        static OperationsAroundChange Side(ulong from, long? ran, long failed, long failedOtherwise = 0) => new()
        {
            Since = ToolDispatcher.Timestamp(from), Operations = ran, Failed = failed, FailedOtherwise = failedOtherwise == 0 ? null : failedOtherwise
        };
    }

    /// <summary>One place's record of an exception: an event of the span, or what a logger wrote.</summary>
    private sealed record Recorded(string Type, string? Message, ulong Time, bool InLog = false,
        string? Logger = null, byte SeverityNumber = 0);

    /// <summary>The span an error was recorded in, once it has arrived, and which call it is.</summary>
    private readonly record struct Operation(string SpanId, ulong Started, bool Failed, string? Call);

    private sealed record Error(string Type, ulong Time, string? TraceId, string Source, byte SeverityNumber, Operation? Span);
}
