namespace Nami.Collector.Storage;

internal static class IngestionStorageMapper
{
    public static List<SpanStorageRow> ToSpanStorageRows(TraceIngestionBatch batch,
        string? authenticatedProjectId = null, int mostBytes = int.MaxValue)
    {
        var budget = new StoredRowBudget(mostBytes);
        var rows = new List<SpanStorageRow>(batch.Spans.Count);
        var memo = new BatchContextMemo();
        foreach (var span in batch.Spans)
        {
            var row = ToSpanStorageRow(span, authenticatedProjectId, ref memo);
            budget.Add(SpanStorageRow.StoredBytes(row));
            rows.Add(row);
        }

        return rows;
    }

    public static List<LogStorageRow> ToLogStorageRows(LogIngestionBatch batch, string? authenticatedProjectId = null,
        int mostBytes = int.MaxValue)
    {
        var budget = new StoredRowBudget(mostBytes);
        var rows = new List<LogStorageRow>(batch.Logs.Count);
        var memo = new BatchContextMemo();
        foreach (var log in batch.Logs)
        {
            var row = ToLogStorageRow(log, authenticatedProjectId, ref memo);
            budget.Add(LogStorageRow.StoredBytes(row));
            rows.Add(row);
        }

        return rows;
    }

    private static SpanStorageRow ToSpanStorageRow(SpanIngestionRecord span, string? authenticatedProjectId,
        ref BatchContextMemo memo)
    {
        if (span.EndTimeUnixNano < span.StartTimeUnixNano)
            throw new InvalidDataException("Span end time must not precede its start.");
        var durationNs = span.EndTimeUnixNano - span.StartTimeUnixNano;
        var projection = SpanHotAttributeProjectionFactory.FromAttributes(span.Attributes);

        return ModelMappings.ToModel(span, new SpanStorageValues
        {
            AttributeRenames = CollectRenames(span),
            ProjectId = ProjectScope.ForIngest(span.ProjectIdHint, authenticatedProjectId),
            ParentSpanId = string.IsNullOrEmpty(span.ParentSpanId) ? null : span.ParentSpanId,
            SessionId = span.Attributes.GetSessionId() ?? span.ResourceAttributes.GetSessionId(),
            Kind = (byte)(span.Kind ?? 0),
            DurationNs = durationNs,
            StatusCode = (byte)(span.StatusCode ?? 0),
            AttributesJson = PersistedAttributePolicy.SerializeAttributes(span.Attributes),
            ResourceJson = memo.GetResourceJson(span.ResourceAttributes),
            ResourceEntityRefsJson = memo.GetResourceEntityRefsJson(span.ResourceEntityRefs),
            EventsJson = SpanChildStorage.SerializeEvents(span.Events),
            LinksJson = SpanChildStorage.SerializeLinks(span.Links),
            ScopeAttributesJson = memo.GetScopeAttributesJson(span.ScopeAttributes),
        }, projection);
    }

    // Most records rename nothing; collecting from empty lists allocated for every span.
    private static IReadOnlyList<AttributeRename> CollectRenames(SpanIngestionRecord span)
    {
        var any = span.Attributes.Renames.Count > 0 || span.ResourceAttributes.Renames.Count > 0 ||
                  span.ScopeAttributes.Renames.Count > 0;
        for (var i = 0; !any && i < span.Events.Count; i++) any = span.Events[i].Attributes.Renames.Count > 0;
        for (var i = 0; !any && i < span.Links.Count; i++) any = span.Links[i].Attributes.Renames.Count > 0;
        return any
            ? NormalizedAttributes.Collect([
                span.Attributes, span.ResourceAttributes, span.ScopeAttributes,
                .. span.Events.Select(static e => e.Attributes), .. span.Links.Select(static l => l.Attributes)
            ])
            : [];
    }

    private static IReadOnlyList<AttributeRename> CollectRenames(LogIngestionRecord log) =>
        log.Attributes.Renames.Count > 0 || log.ResourceAttributes.Renames.Count > 0 ||
        log.ScopeAttributes.Renames.Count > 0
            ? NormalizedAttributes.Collect([log.Attributes, log.ResourceAttributes, log.ScopeAttributes])
            : [];

    private static LogStorageRow ToLogStorageRow(LogIngestionRecord log, string? authenticatedProjectId,
        ref BatchContextMemo memo)
    {
        var projectId = ProjectScope.ForIngest(log.ProjectIdHint, authenticatedProjectId);
        var severityText = log.SeverityText;
        var severityNumber = (byte)log.SeverityNumber;
        var sessionId = log.Attributes.GetSessionId() ?? log.ResourceAttributes.GetSessionId();
        // Identity uses complete canonical content; the retention rendering may be bounded.
        // Omitted suffixes contribute only to the digest and are never stored.
        var storedBody = StoredRecordMapper.ToStored(log.Body);
        var originalBody = storedBody is null ? null : EncodeBody(storedBody);
        // Ingest has bounded the body like any value: a string is cut to the cap, a list or map within the cap is kept
        // as sent, one over it is gone. Storage writes what it is given.
        var body = originalBody;
        var attributesJson = PersistedAttributePolicy.SerializeAttributes(log.Attributes);
        var resourceJson = memo.GetResourceJson(log.ResourceAttributes);
        var resourceEntityRefsJson = memo.GetResourceEntityRefsJson(log.ResourceEntityRefs);
        var scopeAttributesJson = memo.GetScopeAttributesJson(log.ScopeAttributes);
        var resourceEntityRefsIdentity = memo.GetResourceEntityRefsIdentity(
            log.ResourceEntityRefs,
            log.ResourceAttributes);

        var logId = StorageIdentity.Compute("log", "log_",
            (log, projectId, sessionId, severityNumber, severityText, originalBody, attributesJson, resourceJson,
                scopeAttributesJson, resourceEntityRefsIdentity),
            static (ref writer, state) =>
            {
                var record = state.log;
                writer.AppendSegment(state.projectId);
                writer.AppendSegment(record.TraceId);
                writer.AppendSegment(record.SpanId);
                writer.AppendSegment(record.EventName);
                writer.AppendSegment(state.sessionId);
                writer.AppendSegment(record.TimeUnixNano);
                writer.AppendSegment(record.TimeOrigin.ProducerObservedTime);
                // The record's place in its request: equal records of one request are rows of their own, and the
                // request sent again is the same rows (LogIngestionRecord.RequestOrdinal).
                if (record.RequestOrdinal is { } ordinal) writer.AppendSegment(ordinal);
                writer.AppendSegment(state.severityNumber);
                writer.AppendSegment(state.severityText);
                writer.AppendSegment(state.originalBody);
                writer.AppendSegment(record.ServiceName);
                writer.AppendSegment(state.attributesJson);
                writer.AppendSegment(state.resourceJson);
                writer.AppendSegment(record.ScopeName);
                writer.AppendSegment(record.ScopeVersion);
                writer.AppendSegment(record.ScopeSchemaUrl);
                writer.AppendSegment(state.scopeAttributesJson);
                writer.AppendSegment(record.ScopeDroppedAttributesCount);
                writer.AppendSegment(record.ResourceSchemaUrl);
                writer.AppendSegment(record.ResourceDroppedAttributesCount);
                writer.AppendSegment(record.Flags);
                writer.AppendSegment(record.DroppedAttributesCount);
                if (!string.IsNullOrEmpty(state.resourceEntityRefsIdentity))
                    writer.AppendSegment(state.resourceEntityRefsIdentity);
            });

        return ModelMappings.ToModel(log, new LogStorageValues
        {
            AttributeRenames = CollectRenames(log),
            ProjectId = projectId,
            LogId = logId,
            SessionId = sessionId,
            TimeUnixNano = log.TimeUnixNano,
            ObservedTimeUnixNano = log.ObservedTimeUnixNano,
            SeverityNumber = severityNumber,
            SeverityText = severityText,
            Body = body,
            AttributesJson = attributesJson,
            ResourceJson = resourceJson,
            ResourceEntityRefsJson = resourceEntityRefsJson,
            ScopeAttributesJson = scopeAttributesJson,
            ReceivedTimeUnixNano = log.ReceivedTimeUnixNano,
        });
    }

    private static void AppendIdentityPart(StringBuilder builder, int value) =>
        builder.AppendSegment(value.ToString(CultureInfo.InvariantCulture), true);

    private static string EncodeBody(StoredAttributeValue body) =>
        JsonSerializer.Serialize(body, StorageJsonSerializerContext.Default.StoredAttributeValue);

    private static string? GetResourceEntityRefsIdentity(
        IReadOnlyList<ResourceEntityRefIngestionRecord> entityRefs,
        NormalizedAttributes resourceAttributes)
    {
        if (entityRefs.Count is 0) return null;

        var identities = new List<string>(entityRefs.Count);
        foreach (var entityRef in entityRefs)
        {
            var identity = new StringBuilder();
            identity.AppendSegment(entityRef.Type, true);
            var idKeys = entityRef.IdKeys.Order(StringComparer.Ordinal).ToArray();
            AppendIdentityPart(identity, idKeys.Length);
            foreach (var key in idKeys)
            {
                if (!resourceAttributes.TryGetValue(key, out var value))
                {
                    throw new InvalidDataException(
                        $"Resource entity id_key '{key}' does not reference a persisted resource attribute.");
                }

                identity.AppendSegment(key, true);
                identity.AppendSegment(StoredAttributeValue.StableString(StoredRecordMapper.ToStored(value)), true);
            }

            identities.Add(identity.ToString());
        }

        identities.Sort(StringComparer.Ordinal);
        var result = new StringBuilder();
        AppendIdentityPart(result, identities.Count);
        foreach (var identity in identities)
            result.AppendSegment(identity, true);
        return result.ToString();
    }

    /// <summary>
    ///     Per-batch reference-equality memoization for resource and scope serializations shared across records from
    ///     one OTLP Resource/Scope envelope. Uses a zero-allocation last-seen slot before allocating dictionaries.
    /// </summary>
    private struct BatchContextMemo
    {
        private NormalizedAttributes? _lastResourceAttrs;
        private string? _lastResourceJson;
        private Dictionary<NormalizedAttributes, string?>? _resourceJsonByRef;

        private NormalizedAttributes? _lastScopeAttrs;
        private string? _lastScopeJson;
        private Dictionary<NormalizedAttributes, string?>? _scopeJsonByRef;

        private IReadOnlyList<ResourceEntityRefIngestionRecord>? _lastEntityRefs;
        private string? _lastEntityRefsJson;
        private Dictionary<IReadOnlyList<ResourceEntityRefIngestionRecord>, string?>? _entityRefsJsonByRef;

        private IReadOnlyList<ResourceEntityRefIngestionRecord>? _lastIdentityRefs;
        private NormalizedAttributes? _lastIdentityAttrs;
        private string? _lastEntityRefsIdentity;
        private Dictionary<(IReadOnlyList<ResourceEntityRefIngestionRecord> Refs, NormalizedAttributes Attrs), string?>?
            _entityRefsIdentityByRef;

        internal string? GetResourceJson(NormalizedAttributes attributes)
        {
            if (attributes.Count is 0) return null;
            if (ReferenceEquals(attributes, _lastResourceAttrs)) return _lastResourceJson;

            string? json;
            if (_resourceJsonByRef is not null && _resourceJsonByRef.TryGetValue(attributes, out json))
            {
                _lastResourceAttrs = attributes;
                _lastResourceJson = json;
                return json;
            }

            json = PersistedAttributePolicy.SerializeAttributes(attributes);
            if (_lastResourceAttrs is not null)
            {
                _resourceJsonByRef ??= new Dictionary<NormalizedAttributes, string?>(ReferenceEqualityComparer.Instance)
                {
                    [_lastResourceAttrs] = _lastResourceJson
                };
                _resourceJsonByRef[attributes] = json;
            }

            _lastResourceAttrs = attributes;
            _lastResourceJson = json;
            return json;
        }

        internal string? GetScopeAttributesJson(NormalizedAttributes attributes)
        {
            if (attributes.Count is 0) return null;
            if (ReferenceEquals(attributes, _lastScopeAttrs)) return _lastScopeJson;

            string? json;
            if (_scopeJsonByRef is not null && _scopeJsonByRef.TryGetValue(attributes, out json))
            {
                _lastScopeAttrs = attributes;
                _lastScopeJson = json;
                return json;
            }

            json = PersistedAttributePolicy.SerializeScopeAttributes(attributes);
            if (_lastScopeAttrs is not null)
            {
                _scopeJsonByRef ??= new Dictionary<NormalizedAttributes, string?>(ReferenceEqualityComparer.Instance)
                {
                    [_lastScopeAttrs] = _lastScopeJson
                };
                _scopeJsonByRef[attributes] = json;
            }

            _lastScopeAttrs = attributes;
            _lastScopeJson = json;
            return json;
        }

        internal string? GetResourceEntityRefsJson(IReadOnlyList<ResourceEntityRefIngestionRecord> entityRefs)
        {
            if (entityRefs.Count is 0) return null;
            if (ReferenceEquals(entityRefs, _lastEntityRefs)) return _lastEntityRefsJson;

            string? json;
            if (_entityRefsJsonByRef is not null && _entityRefsJsonByRef.TryGetValue(entityRefs, out json))
            {
                _lastEntityRefs = entityRefs;
                _lastEntityRefsJson = json;
                return json;
            }

            json = StorageJsonSerializerContext.SerializeResourceEntityRefs(entityRefs);
            if (_lastEntityRefs is not null)
            {
                _entityRefsJsonByRef ??=
                    new Dictionary<IReadOnlyList<ResourceEntityRefIngestionRecord>, string?>(
                        ReferenceEqualityComparer.Instance)
                    {
                        [_lastEntityRefs] = _lastEntityRefsJson
                    };
                _entityRefsJsonByRef[entityRefs] = json;
            }

            _lastEntityRefs = entityRefs;
            _lastEntityRefsJson = json;
            return json;
        }

        internal string? GetResourceEntityRefsIdentity(
            IReadOnlyList<ResourceEntityRefIngestionRecord> entityRefs,
            NormalizedAttributes resourceAttributes)
        {
            if (entityRefs.Count is 0) return null;
            if (ReferenceEquals(entityRefs, _lastIdentityRefs) &&
                ReferenceEquals(resourceAttributes, _lastIdentityAttrs))
                return _lastEntityRefsIdentity;

            var key = (entityRefs, resourceAttributes);
            string? identity;
            if (_entityRefsIdentityByRef is not null && _entityRefsIdentityByRef.TryGetValue(key, out identity))
            {
                _lastIdentityRefs = entityRefs;
                _lastIdentityAttrs = resourceAttributes;
                _lastEntityRefsIdentity = identity;
                return identity;
            }

            identity = IngestionStorageMapper.GetResourceEntityRefsIdentity(entityRefs, resourceAttributes);
            if (_lastIdentityRefs is not null && _lastIdentityAttrs is not null)
            {
                _entityRefsIdentityByRef ??=
                    new Dictionary<(IReadOnlyList<ResourceEntityRefIngestionRecord>, NormalizedAttributes), string?>(
                        RefPairComparer.Instance)
                    {
                        [(_lastIdentityRefs, _lastIdentityAttrs)] = _lastEntityRefsIdentity
                    };
                _entityRefsIdentityByRef[key] = identity;
            }

            _lastIdentityRefs = entityRefs;
            _lastIdentityAttrs = resourceAttributes;
            _lastEntityRefsIdentity = identity;
            return identity;
        }

        private sealed class RefPairComparer
            : IEqualityComparer<(IReadOnlyList<ResourceEntityRefIngestionRecord> Refs, NormalizedAttributes Attrs)>
        {
            internal static readonly RefPairComparer Instance = new();

            public bool Equals(
                (IReadOnlyList<ResourceEntityRefIngestionRecord> Refs, NormalizedAttributes Attrs) x,
                (IReadOnlyList<ResourceEntityRefIngestionRecord> Refs, NormalizedAttributes Attrs) y) =>
                ReferenceEquals(x.Refs, y.Refs) && ReferenceEquals(x.Attrs, y.Attrs);

            public int GetHashCode(
                (IReadOnlyList<ResourceEntityRefIngestionRecord> Refs, NormalizedAttributes Attrs) obj) =>
                HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Refs), RuntimeHelpers.GetHashCode(obj.Attrs));
        }
    }
}
