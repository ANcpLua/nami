using Nami.Collector.Ingestion.Primitives;

namespace Nami.Collector.Storage;

/// <summary>
///     Folds the flat OTLP data points the converter produces into the two-table storage shape:
///     one <see cref="MetricSeriesRow" /> per distinct stream and canonical observations
///     for every nonidentical producer record.
/// </summary>
internal static class MetricStorageMapper
{
    public static MetricWriteSet ToStorageRows(MetricIngestionBatch batch, string? authenticatedProjectId = null,
        int mostBytes = int.MaxValue)
    {
        var budget = new StoredRowBudget(mostBytes);
        var series = new Dictionary<(string ProjectId, string SeriesId), MetricSeriesRow>();
        var observations =
            new Dictionary<(string ProjectId, string SeriesId, string ObservationId), MetricObservationRow>();
        var memo = new MetricBatchMemo();

        foreach (var record in batch.Points)
        {
            var projectId = ProjectScope.ForIngest(record.ProjectIdHint, authenticatedProjectId);
            var attributesJson = PersistedAttributePolicy.SerializeAttributes(record.Attributes);
            var resourceJson = memo.GetResourceJson(record.ResourceAttributes, out var resourceSlot);
            var resourceEntityRefsJson = memo.GetResourceEntityRefsJson(record.ResourceEntityRefs);
            var scopeAttributesJson = memo.GetScopeAttributesJson(record.ScopeAttributes, out var scopeSlot);
            var instrumentId = memo.GetInstrumentId(record, resourceJson, resourceSlot, scopeAttributesJson, scopeSlot);
            var seriesId = ComputeSeriesId(instrumentId, attributesJson,
                record.Kind,
                record.Temporality,
                record.IsMonotonic,
                record.Unit, record.AttributesIdentity);

            var key = (projectId, seriesId);
            var row = ModelMappings.ToModel(record, new MetricSeriesValues
            {
                AttributeRenames = CollectRenames(record),
                ProjectId = projectId,
                SeriesId = seriesId,
                InstrumentId = instrumentId,
                MetricKind = (byte)record.Kind,
                Temporality = (byte)record.Temporality,
                IsMonotonic = record.IsMonotonic ? (byte)1 : (byte)0,
                AttributesJson = attributesJson,
                ResourceJson = resourceJson,
                ResourceEntityRefsJson = resourceEntityRefsJson,
                ScopeAttributesJson = scopeAttributesJson,
                FirstSeenUnixNano = record.TimeUnixNano,
                LastSeenUnixNano = record.TimeUnixNano,
            });

            // One export can carry many points for one stream. Collapse them here rather than
            // sending N conflicting inserts through the writer for the same primary key.
            var hasExisting = series.TryGetValue(key, out var existing);
            var merged = hasExisting
                ? row with
                {
                    AttributeRenames = MergeRenames(existing!.AttributeRenames, row.AttributeRenames),
                    Description = LongerDescription(existing.Description, row.Description),
                    FirstSeenUnixNano = Math.Min(existing.FirstSeenUnixNano, record.TimeUnixNano),
                    LastSeenUnixNano = Math.Max(existing.LastSeenUnixNano, record.TimeUnixNano)
                }
                : row;
            var seriesDelta = hasExisting
                ? MetricSeriesRow.StoredBytes(merged) - MetricSeriesRow.StoredBytes(existing!)
                : MetricSeriesRow.StoredBytes(merged);
            if (seriesDelta > 0) budget.Add(seriesDelta);
            series[key] = merged;

            var observation = MetricObservationCodec.FromIngestion(record, projectId, seriesId);
            budget.Add(MetricObservationRow.StoredBytes(observation));
            observations[(projectId, seriesId, observation.ObservationId)] = observation;
        }

        return new MetricWriteSet([.. series.Values], [.. observations.Values]);
    }

    private static IReadOnlyList<AttributeRename> CollectRenames(MetricPointIngestionRecord record) =>
        record.Attributes.Renames.Count > 0 || record.ResourceAttributes.Renames.Count > 0 ||
        record.ScopeAttributes.Renames.Count > 0 || record.InstrumentMetadata.Renames.Count > 0 ||
        record.Exemplars.Renames.Count > 0
            ? NormalizedAttributes
                .Collect([record.Attributes, record.ResourceAttributes, record.ScopeAttributes])
                .Concat(record.InstrumentMetadata.Renames)
                .Concat(record.Exemplars.Renames)
                .Distinct().ToArray()
            : [];

    private static IReadOnlyList<AttributeRename> MergeRenames(IReadOnlyList<AttributeRename> existing,
        IReadOnlyList<AttributeRename> arriving)
    {
        if (arriving.Count is 0) return existing;
        if (existing.Count is 0) return arriving;
        return existing.Concat(arriving).Distinct().ToArray();
    }

    /// <summary>
    ///     Resource, scope and name identify the catalog instrument. Point attributes and
    ///     conflicting identifying properties distinguish streams within that instrument.
    ///     https://github.com/open-telemetry/opentelemetry-specification/blob/v1.61.0/specification/metrics/data-model.md#opentelemetry-protocol-data-model
    /// </summary>
    private static string ComputeInstrumentId(
        string metricName,
        string? serviceName,
        string? resourceJson,
        string? scopeName,
        string? scopeVersion,
        string? scopeSchemaUrl,
        string? scopeAttributesJson,
        string? resourceSchemaUrl, string? resourceIdentity = null, string? scopeIdentity = null) =>
        StorageIdentity.Compute("metric_instrument", "mi_",
            (metricName, serviceName, resourceJson, scopeName, scopeVersion, scopeSchemaUrl, scopeAttributesJson,
                resourceSchemaUrl, resourceIdentity, scopeIdentity),
            static (ref writer, state) =>
            {
                writer.AppendSegment(state.metricName);
                writer.AppendSegment(state.serviceName);
                writer.AppendSegment(state.resourceJson);
                writer.AppendSegment(state.scopeName);
                writer.AppendSegment(state.scopeVersion);
                writer.AppendSegment(state.scopeSchemaUrl);
                writer.AppendSegment(state.scopeAttributesJson);
                writer.AppendSegment(state.resourceSchemaUrl);
                if (state.resourceIdentity is not null) writer.AppendSegment(state.resourceIdentity);
                if (state.scopeIdentity is not null) writer.AppendSegment(state.scopeIdentity);
            });

    private static string ComputeSeriesId(string instrumentId, string? attributesJson,
        MetricKind kind,
        MetricTemporality temporality,
        bool isMonotonic,
        string? unit, string? attributesIdentity = null) =>
        StorageIdentity.Compute("metric_series", "ms_",
            (instrumentId, attributesJson, kind, temporality, isMonotonic, unit, attributesIdentity),
            static (ref writer, state) =>
            {
                writer.AppendSegment(state.instrumentId);
                writer.AppendSegment(state.attributesJson);
                writer.AppendSegment((byte)state.kind);
                writer.AppendSegment((byte)state.temporality);
                writer.AppendSegment(state.isMonotonic ? "1" : "0");
                writer.AppendSegment(state.unit);
                if (state.attributesIdentity is not null) writer.AppendSegment(state.attributesIdentity);
            });

    // Description is non-identifying; retain the longer value on re-registration.
    // https://github.com/open-telemetry/opentelemetry-specification/blob/v1.61.0/specification/metrics/data-model.md#opentelemetry-protocol-data-model-producer-recommendations
    private static string? LongerDescription(string? left, string? right) =>
        (left?.Length ?? 0) > (right?.Length ?? 0) ? left :
        (left?.Length ?? 0) < (right?.Length ?? 0) ? right :
        StringComparer.Ordinal.Compare(left, right) >= 0 ? left : right;

    /// <summary>
    ///     Per-batch reference-equality memoization for resource/scope serializations and instrument IDs. Integer slots
    ///     key <see cref="InstrumentKey" /> without ever scanning or hashing long service names or resource JSON.
    /// </summary>
    private struct MetricBatchMemo
    {
        private NormalizedAttributes? _lastResourceAttrs;
        private string? _lastResourceJson;
        private int _lastResourceSlot;
        private int _nextResourceSlot;
        private Dictionary<NormalizedAttributes, (int Slot, string? Json)>? _resourceByRef;

        private NormalizedAttributes? _lastScopeAttrs;
        private string? _lastScopeJson;
        private int _lastScopeSlot;
        private int _nextScopeSlot;
        private Dictionary<NormalizedAttributes, (int Slot, string? Json)>? _scopeByRef;

        private IReadOnlyList<ResourceEntityRefIngestionRecord>? _lastEntityRefs;
        private string? _lastEntityRefsJson;
        private Dictionary<IReadOnlyList<ResourceEntityRefIngestionRecord>, string?>? _entityRefsJsonByRef;

        private string? _lastServiceName;
        private int _lastServiceSlot;
        private int _nextServiceSlot;
        private Dictionary<string, int>? _serviceSlotByRef;

        private bool _hasLastInstrument;
        private InstrumentKey _lastInstrumentKey;
        private string? _lastInstrumentId;
        private Dictionary<InstrumentKey, string>? _instrumentIds;

        internal string? GetResourceJson(NormalizedAttributes attributes, out int slot)
        {
            if (attributes.Count is 0)
            {
                slot = 0;
                return null;
            }

            if (ReferenceEquals(attributes, _lastResourceAttrs))
            {
                slot = _lastResourceSlot;
                return _lastResourceJson;
            }

            if (_resourceByRef is not null && _resourceByRef.TryGetValue(attributes, out var cached))
            {
                _lastResourceAttrs = attributes;
                _lastResourceJson = cached.Json;
                _lastResourceSlot = cached.Slot;
                slot = cached.Slot;
                return cached.Json;
            }

            var json = PersistedAttributePolicy.SerializeAttributes(attributes);
            slot = ++_nextResourceSlot;
            if (_lastResourceAttrs is not null)
            {
                _resourceByRef ??=
                    new Dictionary<NormalizedAttributes, (int Slot, string? Json)>(ReferenceEqualityComparer.Instance)
                    {
                        [_lastResourceAttrs] = (_lastResourceSlot, _lastResourceJson)
                    };
                _resourceByRef[attributes] = (slot, json);
            }

            _lastResourceAttrs = attributes;
            _lastResourceJson = json;
            _lastResourceSlot = slot;
            return json;
        }

        internal string? GetScopeAttributesJson(NormalizedAttributes attributes, out int slot)
        {
            if (attributes.Count is 0)
            {
                slot = 0;
                return null;
            }

            if (ReferenceEquals(attributes, _lastScopeAttrs))
            {
                slot = _lastScopeSlot;
                return _lastScopeJson;
            }

            if (_scopeByRef is not null && _scopeByRef.TryGetValue(attributes, out var cached))
            {
                _lastScopeAttrs = attributes;
                _lastScopeJson = cached.Json;
                _lastScopeSlot = cached.Slot;
                slot = cached.Slot;
                return cached.Json;
            }

            var json = PersistedAttributePolicy.SerializeScopeAttributes(attributes);
            slot = ++_nextScopeSlot;
            if (_lastScopeAttrs is not null)
            {
                _scopeByRef ??=
                    new Dictionary<NormalizedAttributes, (int Slot, string? Json)>(ReferenceEqualityComparer.Instance)
                    {
                        [_lastScopeAttrs] = (_lastScopeSlot, _lastScopeJson)
                    };
                _scopeByRef[attributes] = (slot, json);
            }

            _lastScopeAttrs = attributes;
            _lastScopeJson = json;
            _lastScopeSlot = slot;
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

        internal string GetInstrumentId(MetricPointIngestionRecord record, string? resourceJson, int resourceSlot,
            string? scopeAttributesJson, int scopeSlot)
        {
            var serviceSlot = GetServiceSlot(record.ServiceName);
            var key = new InstrumentKey(record.MetricName, serviceSlot, resourceSlot, record.ScopeName,
                record.ScopeVersion, record.ScopeSchemaUrl, scopeSlot, record.ResourceSchemaUrl,
                record.ResourceIdentity, record.ScopeIdentity);
            if (_hasLastInstrument && key == _lastInstrumentKey)
                return _lastInstrumentId!;

            if (_instrumentIds is not null && _instrumentIds.TryGetValue(key, out var cached))
            {
                _lastInstrumentKey = key;
                _lastInstrumentId = cached;
                return cached;
            }

            var id = ComputeInstrumentId(
                record.MetricName,
                record.ServiceName,
                resourceJson,
                record.ScopeName,
                record.ScopeVersion,
                record.ScopeSchemaUrl,
                scopeAttributesJson,
                record.ResourceSchemaUrl,
                record.ResourceIdentity,
                record.ScopeIdentity);
            if (_hasLastInstrument)
            {
                _instrumentIds ??= new Dictionary<InstrumentKey, string>
                {
                    [_lastInstrumentKey] = _lastInstrumentId!
                };
                _instrumentIds[key] = id;
            }

            _hasLastInstrument = true;
            _lastInstrumentKey = key;
            _lastInstrumentId = id;
            return id;
        }

        private int GetServiceSlot(string? serviceName)
        {
            if (serviceName is null) return 0;
            if (ReferenceEquals(serviceName, _lastServiceName)) return _lastServiceSlot;
            if (_serviceSlotByRef is not null && _serviceSlotByRef.TryGetValue(serviceName, out var cached))
            {
                _lastServiceName = serviceName;
                _lastServiceSlot = cached;
                return cached;
            }

            var slot = ++_nextServiceSlot;
            if (_lastServiceName is not null)
            {
                _serviceSlotByRef ??= new Dictionary<string, int>(ReferenceEqualityComparer.Instance)
                {
                    [_lastServiceName] = _lastServiceSlot
                };
                _serviceSlotByRef[serviceName] = slot;
            }

            _lastServiceName = serviceName;
            _lastServiceSlot = slot;
            return slot;
        }

        private readonly record struct InstrumentKey(
            string MetricName,
            int ServiceSlot,
            int ResourceSlot,
            string? ScopeName,
            string? ScopeVersion,
            string? ScopeSchemaUrl,
            int ScopeSlot,
            string? ResourceSchemaUrl,
            string? ResourceIdentity,
            string? ScopeIdentity);
    }
}
