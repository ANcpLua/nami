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

        foreach (var record in batch.Points)
        {
            var projectId = ProjectScope.ForIngest(record.ProjectIdHint, authenticatedProjectId);
            var attributesJson = PersistedAttributePolicy.SerializeAttributes(record.Attributes);
            var resourceJson = PersistedAttributePolicy.SerializeAttributes(record.ResourceAttributes);
            var resourceEntityRefsJson =
                StorageJsonSerializerContext.SerializeResourceEntityRefs(record.ResourceEntityRefs);
            var scopeAttributesJson = PersistedAttributePolicy.SerializeScopeAttributes(record.ScopeAttributes);
            var instrumentId = ComputeInstrumentId(
                record.MetricName,
                record.ServiceName,
                resourceJson,
                record.ScopeName,
                record.ScopeVersion,
                record.ScopeSchemaUrl,
                scopeAttributesJson,
                record.ResourceSchemaUrl, record.ResourceIdentity, record.ScopeIdentity);
            var seriesId = ComputeSeriesId(instrumentId, attributesJson,
                record.Kind,
                record.Temporality,
                record.IsMonotonic,
                record.Unit, record.AttributesIdentity);

            var key = (projectId, seriesId);
            var row = ModelMappings.ToModel(record, new MetricSeriesValues
            {
                AttributeRenames = NormalizedAttributes
                    .Collect([record.Attributes, record.ResourceAttributes, record.ScopeAttributes])
                    .Concat(record.InstrumentMetadata.Renames)
                    .Concat(record.Exemplars.Renames)
                    .Distinct().ToArray(),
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
                    AttributeRenames = existing!.AttributeRenames.Concat(row.AttributeRenames).Distinct().ToArray(),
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
        StorageIdentity.Compute("metric_instrument", "mi_", builder =>
        {
            builder.AppendSegment(metricName, true);
            builder.AppendSegment(serviceName, true);
            builder.AppendSegment(resourceJson, true);
            builder.AppendSegment(scopeName, true);
            builder.AppendSegment(scopeVersion, true);
            builder.AppendSegment(scopeSchemaUrl, true);
            builder.AppendSegment(scopeAttributesJson, true);
            builder.AppendSegment(resourceSchemaUrl, true);
            if (resourceIdentity is not null) builder.AppendSegment(resourceIdentity, true);
            if (scopeIdentity is not null) builder.AppendSegment(scopeIdentity, true);
        });

    private static string ComputeSeriesId(string instrumentId, string? attributesJson,
        MetricKind kind,
        MetricTemporality temporality,
        bool isMonotonic,
        string? unit, string? attributesIdentity = null) =>
        StorageIdentity.Compute("metric_series", "ms_", builder =>
        {
            builder.AppendSegment(instrumentId, true);
            builder.AppendSegment(attributesJson, true);
            builder.AppendSegment(((byte)kind).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(((byte)temporality).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(isMonotonic ? "1" : "0", true);
            builder.AppendSegment(unit, true);
            if (attributesIdentity is not null) builder.AppendSegment(attributesIdentity, true);
        });

    // Description is non-identifying; retain the longer value on re-registration.
    // https://github.com/open-telemetry/opentelemetry-specification/blob/v1.61.0/specification/metrics/data-model.md#opentelemetry-protocol-data-model-producer-recommendations
    private static string? LongerDescription(string? left, string? right) =>
        (left?.Length ?? 0) > (right?.Length ?? 0) ? left :
        (left?.Length ?? 0) < (right?.Length ?? 0) ? right :
        StringComparer.Ordinal.Compare(left, right) >= 0 ? left : right;

}
