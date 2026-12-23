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

    private readonly Dictionary<(string Service, string TraceId, string SpanId), List<Recorded>> _logged = [];
    private readonly List<Error> _errors = [];

    /// <summary>
    ///     Whether a log record carries an exception. Its name does not decide it: a logger gives the record none or one of its
    ///     own, and the conventions name such an event after the operation (<c>http.client.request.exception</c>).
    /// </summary>
    internal static bool CarriesException(string? eventName, string? attributesJson) =>
        ToolValues.EventName(eventName, attributesJson) == "exception" ||
        Attribute(attributesJson, "exception.type") is not null || Attribute(attributesJson, "exception.message") is not null;

    // An empty value says as little as none.
    private static string? Attribute(string? json, string key) => ToolValues.Attribute(json, key) is { Length: > 0 } text ? text : null;

    internal void AddLog(string? service, string? traceId, string? spanId, string? spanName, string? logger,
        byte severityNumber, ulong time, string? eventName, string? attributesJson)
    {
        // DEBUG and TRACE (1 to 8): the program says that this exception is no problem.
        if (severityNumber is >= 1 and <= 8 || !window.Contains(time, "logs") || !CarriesException(eventName, attributesJson)) return;
        var recorded = new Recorded(Attribute(attributesJson, "exception.type") ?? Attribute(attributesJson, "error.type") ?? "exception",
            Attribute(attributesJson, "exception.message"), spanName ?? "log", time, true, logger, severityNumber);
        // Outside of a span nothing shows that two records tell of the same error.
        if (traceId is null || spanId is null)
        {
            AddOnce(service ?? Unknown, traceId, [recorded]);
        }
        else
        {
            var span = (service ?? Unknown, traceId, spanId);
            if (!_logged.TryGetValue(span, out var records)) _logged[span] = records = [];
            records.Add(recorded);
        }
    }

    internal void AddSpan(string? service, string traceId, string spanId, string name, ulong startTimeUnixNano,
        ulong endTimeUnixNano, int? statusCode, string? eventsJson, string? attributesJson)
    {
        _logged.Remove((service ?? Unknown, traceId, spanId), out var logged);
        List<Recorded> records =
        [
            .. logged ?? [],
            .. (SpanChildStorage.DeserializeEvents(eventsJson) ?? []).Where(static e => e.Name == "exception")
                .Select(e => new Recorded(Attribute(e.AttributesJson, "exception.type") ?? "exception",
                    Attribute(e.AttributesJson, "exception.message"), name, e.TimeUnixNano == 0 ? startTimeUnixNano : e.TimeUnixNano))
                .Where(e => window.Contains(e.Time, "traces"))
        ];
        if (records.Count > 0)
        {
            AddOnce(service ?? Unknown, traceId, records);
            return;
        }

        // An operation that began before the window and failed in it counts at its end.
        var failed = window.Contains(startTimeUnixNano, "traces") ? startTimeUnixNano : endTimeUnixNano;
        if (statusCode == 2 && window.Contains(failed, "traces"))
            _errors.Add(new Error(service ?? Unknown, Attribute(attributesJson, "error.type") ?? "error", name, failed, traceId, "span_status", 0));
    }

    /// <summary>
    ///     Adds what one span and the logs written inside it recorded. One class of exception with one message is one
    ///     exception, written down again by another logger on its way up or by the span itself. One place that wrote it
    ///     down several times saw it several times, as a job does whose parcels fail alike; so the place with the most
    ///     records says how many errors there were.
    /// </summary>
    private void AddOnce(string service, string? traceId, List<Recorded> records)
    {
        if (records is [var only])
        {
            Add(records, [only]);
            return;
        }

        foreach (var sameClass in records.GroupBy(static r => ClassName(r.Type), StringComparer.Ordinal))
        {
            // Where one record has no message, the class alone has to do.
            var comparable = sameClass.All(static r => r.Message is not null);
            foreach (var same in sameClass.GroupBy(r => comparable ? r.Message : null, StringComparer.Ordinal))
            {
                Add([.. same], same.GroupBy(static r => (r.InLog, r.Logger)).OrderByDescending(static place => place.Count())
                    .ThenByDescending(static place => place.Key.InLog)
                    .ThenBy(static place => place.Key.Logger, StringComparer.Ordinal).First());
            }
        }

        void Add(List<Recorded> same, IEnumerable<Recorded> most)
        {
            var logs = same.Where(static r => r.InLog).ToArray();
            // The class as the logs name it: that is the text a search of the logs finds.
            var type = logs.Select(static r => r.Type).Min(StringComparer.Ordinal);
            var severity = logs.Select(static r => r.SeverityNumber).DefaultIfEmpty().Max();
            _errors.AddRange(most.Select(r => new Error(service, type ?? r.Type, r.Operation, r.Time, traceId,
                type is null ? "span_event" : "log_event", severity)));
        }
    }

    // The .NET and the Python SDK (1.22.0 and 1.46.2) name a class with its namespace on the span and without it in the log
    // record of the same exception. The arguments of a generic class stand behind ` or [.
    private static string ClassName(string type)
    {
        var name = type.AsSpan();
        if (name.IndexOfAny('`', '[') is > 0 and var arguments) name = name[..arguments];
        return name[(name.LastIndexOfAny('.', '+') + 1)..].ToString();
    }

    /// <param name="examined">The spans and log records of the window the question covers.</param>
    /// <param name="errorLogsWithoutException">Those log records at ERROR or above that carry no exception.</param>
    internal ToolRows Rows(long examined, long errorLogsWithoutException)
    {
        // What is left was logged in spans that recorded no error themselves or have not arrived.
        foreach (var ((service, traceId, _), records) in _logged)
            AddOnce(service, traceId, records);

        // An error of one program is not that of another, however alike the two are named.
        var groups = _errors.GroupBy(static e => (e.Service, e.Type, e.Operation)).OrderByDescending(static g => g.Count())
            .ThenBy(static g => g.Key.Type, StringComparer.Ordinal)
            .ThenBy(static g => g.Key.Operation, StringComparer.Ordinal)
            .ThenBy(static g => g.Key.Service, StringComparer.Ordinal)
            .Select(static g => ToolValues.Json(new ErrorGroup
            {
                Service = g.Key.Service,
                ErrorType = g.Key.Type,
                Operation = g.Key.Operation,
                FirstSeen = ToolDispatcher.Timestamp(g.Min(static e => e.Time)),
                LastSeen = ToolDispatcher.Timestamp(g.Max(static e => e.Time)),
                Count = g.LongCount(),
                Severity = g.Max(static e => e.SeverityNumber) is > 0 and var highest ? ToolValues.Severity(highest) : null,
                Source = g.Any(static e => e.Source == "log_event") ? "log_event" :
                    g.Any(static e => e.Source == "span_event") ? "span_event" : "span_status",
                ExampleTraceId = g.Select(static e => e.TraceId).Where(static t => t is not null)
                    .Order(StringComparer.Ordinal).FirstOrDefault()
            })).ToArray();
        return new ToolRows("groups", groups, examined, ["traces", "logs"], ContractFields.For<ProjectedErrorGroup>(),
            Context: new JsonObject { ["error_logs_without_exception"] = errorLogsWithoutException });
    }

    /// <summary>One place's record of an exception: an event of the span, or what a logger wrote.</summary>
    private sealed record Recorded(string Type, string? Message, string Operation, ulong Time, bool InLog = false,
        string? Logger = null, byte SeverityNumber = 0);

    private sealed record Error(string Service, string Type, string Operation, ulong Time, string? TraceId, string Source,
        byte SeverityNumber);
}
