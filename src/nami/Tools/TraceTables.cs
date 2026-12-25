using System.Text;
using System.Text.Json.Nodes;
using Nami.Collector.Storage;
using Nami.SemanticConventions;

namespace Nami.Tools;

/// <summary>
///     What the spans of a trace have in common, said once: the resources and scopes they point to, and the attributes
///     that every span of a resource carries alike. An id is the same on every page of a trace, and a page carries the
///     entries its own spans point to (<see cref="Page" />), so each page can be read alone.
/// </summary>
internal sealed class TraceTables
{
    internal const string Spans = "spans";
    internal const string Resources = "resources";
    internal const string Scopes = "scopes";
    internal const string ConventionStatus = "convention_status";
    private const string ResourceId = "resource_id";
    private const string ScopeId = "scope_id";

    private readonly Dictionary<string, JsonObject> _entries = new(StringComparer.Ordinal);

    private TraceTables()
    {
    }

    /// <summary>The spans of a trace as rows, and the entries they point to, numbered in the order of the spans.</summary>
    internal static (TraceTables Tables, JsonArray Rows) Of(IReadOnlyList<SpanStorageRow> spans)
    {
        var tables = new TraceTables();
        var selfTimes = ComputeSelfTimes(spans);
        var resources = new Dictionary<(string?, string?, string?, string?, uint?), (string Id, List<JsonObject> Rows)>();
        var scopes = new Dictionary<(string?, string?, string?, string?, uint?), string?>();
        var rows = new JsonArray();
        foreach (var span in spans)
        {
            var sender = (span.ServiceName, span.ResourceJson, span.ResourceSchemaUrl, span.ResourceEntityRefsJson,
                span.ResourceDroppedAttributesCount);
            if (!resources.TryGetValue(sender, out var resource))
            {
                resource = (string.Create(CultureInfo.InvariantCulture, $"r{resources.Count + 1}"), []);
                resources.Add(sender, resource);
                tables._entries.Add(resource.Id, ToolValues.Json(ToolValues.ResourceModel(span, resource.Id)));
            }

            var library = (span.ScopeName, span.ScopeVersion, span.ScopeSchemaUrl, span.ScopeAttributesJson,
                span.ScopeDroppedAttributesCount);
            if (!scopes.TryGetValue(library, out var scope))
            {
                scope = string.Create(CultureInfo.InvariantCulture, $"s{scopes.Count + 1}");
                if (ToolValues.ScopeModel(span, scope) is { } model) tables._entries.Add(scope, ToolValues.Json(model));
                else scope = null;
                scopes.Add(library, scope);
            }

            ulong? selfTimeNs = selfTimes.TryGetValue(span.SpanId, out var computed) ? computed : null;
            var row = ToolValues.Json(ToolValues.SpanModel(span, resource.Id, scope, selfTimeNs));
            resource.Rows.Add(row);
            rows.Add((JsonNode)row);
        }

        foreach (var (id, sent) in resources.Values) TakeShared(tables._entries[id], sent);
        foreach (var entry in tables._entries.Values) ToolAnswerRedactor.Project(entry, []);
        return (tables, rows);
    }

    /// <summary>
    ///     For every span that has at least one direct child stored in <paramref name="spans" />, computes the wall time
    ///     within the span not covered by any direct child (overlapping child intervals merged and clipped to the parent's
    ///     bounds). Leaf spans have no entry and omit <c>self_time_ns</c>.
    /// </summary>
    internal static Dictionary<string, ulong> ComputeSelfTimes(IReadOnlyList<SpanStorageRow> spans)
    {
        var childrenByParent = new Dictionary<string, List<(ulong Start, ulong End)>>(StringComparer.Ordinal);
        foreach (var span in spans)
        {
            if (span.ParentSpanId is not { Length: > 0 } parentId ||
                string.Equals(parentId, span.SpanId, StringComparison.Ordinal))
                continue;
            if (!childrenByParent.TryGetValue(parentId, out var list))
            {
                list = [];
                childrenByParent.Add(parentId, list);
            }

            list.Add((span.StartTimeUnixNano, span.EndTimeUnixNano));
        }

        var selfTimes = new Dictionary<string, ulong>(childrenByParent.Count, StringComparer.Ordinal);
        if (childrenByParent.Count == 0) return selfTimes;

        var clipped = new List<(ulong Start, ulong End)>();
        foreach (var span in spans)
        {
            if (!childrenByParent.TryGetValue(span.SpanId, out var children)) continue;
            var start = span.StartTimeUnixNano;
            var end = span.EndTimeUnixNano;
            if (end <= start)
            {
                selfTimes[span.SpanId] = 0;
                continue;
            }

            var duration = end - start;
            clipped.Clear();
            foreach (var (childStart, childEnd) in children)
            {
                if (childEnd <= childStart) continue;
                var lo = Math.Max(start, childStart);
                var hi = Math.Min(end, childEnd);
                if (hi > lo) clipped.Add((lo, hi));
            }

            if (clipped.Count == 0)
            {
                selfTimes[span.SpanId] = duration;
                continue;
            }

            clipped.Sort(static (a, b) =>
            {
                var byStart = a.Start.CompareTo(b.Start);
                return byStart != 0 ? byStart : a.End.CompareTo(b.End);
            });

            ulong covered = 0;
            var curStart = clipped[0].Start;
            var curEnd = clipped[0].End;
            for (var i = 1; i < clipped.Count; i++)
            {
                var (lo, hi) = clipped[i];
                if (lo <= curEnd)
                {
                    if (hi > curEnd) curEnd = hi;
                }
                else
                {
                    covered += curEnd - curStart;
                    curStart = lo;
                    curEnd = hi;
                }
            }

            covered += curEnd - curStart;
            selfTimes[span.SpanId] = duration > covered ? duration - covered : 0;
        }

        return selfTimes;
    }

    // A sender such as Claude Code repeats who it is on every span. One span shares nothing: its attributes stay on it.
    private static void TakeShared(JsonObject resource, List<JsonObject> spans)
    {
        if (spans.Count < 2 || spans[0][ToolAnswerRedactor.Attributes] is not JsonObject first) return;
        List<KeyValuePair<string, JsonNode?>> shared = [.. first];
        foreach (var span in spans.Skip(1))
        {
            var own = span[ToolAnswerRedactor.Attributes] as JsonObject;
            shared.RemoveAll(attribute => own is null || !own.TryGetPropertyValue(attribute.Key, out var value) ||
                                          !JsonNode.DeepEquals(value, attribute.Value));
            if (shared.Count == 0) return;
        }

        foreach (var span in spans)
        {
            var own = (JsonObject)span[ToolAnswerRedactor.Attributes]!;
            foreach (var (key, _) in shared) own.Remove(key);
            if (own.Count == 0) span.Remove(ToolAnswerRedactor.Attributes);
        }

        // Removed from the first span above, the values are free to stand here.
        resource[ToolAnswerRedactor.AttributesOnEverySpan] = new JsonObject(shared);
    }

    private IEnumerable<(string List, string Id)> PointersOf(JsonNode? span)
    {
        if (span?[ResourceId]?.GetValue<string>() is { } resource && _entries.ContainsKey(resource)) yield return (Resources, resource);
        if (span?[ScopeId]?.GetValue<string>() is { } scope && _entries.ContainsKey(scope)) yield return (Scopes, scope);
    }

    /// <summary>The length of the longest list a page can take entries from in what a span points to.</summary>
    internal int LongestList(JsonNode? span) =>
        PointersOf(span).Select(pointer => ToolAnswerRedactor.LongestList(_entries[pointer.Id])).DefaultIfEmpty(0).Max();

    /// <summary>
    ///     The entries on one page of the trace, in <paramref name="members" /> of them: those its spans point to, and the
    ///     attribute keys on it that are not stable.
    /// </summary>
    internal sealed class Page(TraceTables tables, IReadOnlyCollection<string> members)
    {
        private static readonly string[] s_statuses =
            ["deprecated", "removed", "unknown", "development", "alpha", "beta", "release_candidate"];

        private readonly HashSet<string> _entries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private JsonObject _trace = new();

        /// <summary>Empty tables, which stand before the spans that point to them.</summary>
        internal void Start(JsonObject trace)
        {
            _trace = trace;
            _entries.Clear();
            _keys.Clear();
            foreach (var member in members)
            {
                trace[member] = member == ConventionStatus
                    ? new JsonObject(s_statuses.Select(static status => KeyValuePair.Create(status, (JsonNode?)new JsonArray())))
                    : new JsonArray();
            }
        }

        /// <summary>
        ///     Adds what <paramref name="span" /> needs and the page does not have yet, shortened to
        ///     <paramref name="step" />, and returns by how many bytes the page grows at most.
        /// </summary>
        internal int Add(JsonNode? span, ToolAnswerRedactor.ShrinkStep? step = null)
        {
            var bytes = 0;
            foreach (var (list, id) in tables.PointersOf(span))
            {
                if (!_entries.Add(id)) continue;
                var entry = step is { } shrink
                    ? ToolAnswerRedactor.Shrink(tables._entries[id], shrink)
                    : tables._entries[id].DeepClone();
                bytes += Judge(entry) + Append(_trace[list] as JsonArray, entry);
            }

            return bytes + Judge(span);
        }

        /// <summary>The bytes of the tables that say nothing yet, which <see cref="End" /> leaves out.</summary>
        internal int EmptyBytes()
        {
            // A member that is an empty list takes its name, two quotes, a colon, two brackets and a comma.
            const int EmptyMember = 6;
            var bytes = _trace[Scopes] is JsonArray { Count: 0 } ? Scopes.Length + EmptyMember : 0;
            if (_trace[ConventionStatus] is not JsonObject status) return bytes;
            var empty = s_statuses.Where(name => status[name] is JsonArray { Count: 0 }).ToArray();
            bytes += empty.Sum(static name => name.Length + EmptyMember);
            // Without any list the object goes as well: its name and braces, but its last list had no comma.
            return empty.Length == s_statuses.Length ? bytes + ConventionStatus.Length + EmptyMember - 1 : bytes;
        }

        /// <summary>Leaves out the tables that say nothing.</summary>
        internal void End()
        {
            if (_trace[Scopes] is JsonArray { Count: 0 }) _trace.Remove(Scopes);
            if (_trace[ConventionStatus] is not JsonObject status) return;
            foreach (var name in s_statuses)
                if (status[name] is JsonArray { Count: 0 }) status.Remove(name);
            if (status.Count == 0) _trace.Remove(ConventionStatus);
        }

        /// <summary>Takes the tables off again, for the next try at the same page.</summary>
        internal void Clear()
        {
            foreach (var member in members) _trace.Remove(member);
        }

        // Judged when the answer is made, by the conventions this build carries: what a row recorded at ingest would keep
        // the verdict of the build that stored it.
        private int Judge(JsonNode? node)
        {
            if (_trace[ConventionStatus] is not JsonObject status) return 0;
            var bytes = 0;
            foreach (var key in ToolAnswerRedactor.AttributeKeys(node))
            {
                if (!_keys.Add(key)) continue;
                var convention = Conventions.Attribute(key);
                var verdict = convention is null ? "unknown" : convention.IsCurrent ? convention.Stability! : convention.Status;
                if (verdict == "stable") continue;
                var shown = CredentialRedaction.Redact(key);
                if (convention is not { IsCurrent: false })
                {
                    bytes += Append(status[verdict] as JsonArray, JsonValue.Create(shown));
                    continue;
                }

                var outdated = new JsonObject { ["key"] = shown };
                // The successor of a template ends as the key does, so it can hold what the key holds.
                if (convention.ReplacedBy is { } successor) outdated["replaced_by"] = CredentialRedaction.Redact(successor);
                bytes += Append(status[verdict] as JsonArray, outdated);
            }

            return bytes;
        }

        private static int Append(JsonArray? list, JsonNode entry)
        {
            if (list is null) return 0;
            list.Add(entry);
            return Encoding.UTF8.GetByteCount(entry.ToJsonString()) + 1;
        }
    }
}
