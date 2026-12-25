import "../common/values.tsp";
import "./ingestion.tsp";
import "../emitters/csharp";
using Nami.Api.Schema.Emit.CSharp;
namespace Nami.Models.Storage.Rows;

@duckDbTable(#{ name: "nami_schema_meta", bootstrap: true, conflict: "update" })
model SchemaMetadataRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  singleton: uint8 = 0;

  @duckDbColumn(#{ order: 1, merge: "replace" })
  authoritativeSchemaHash: string;

  @duckDbColumn(#{ order: 2, merge: "replace" })
  derivedSchemaHash: string;
}

@duckDbTable(#{
  name: "spans",
  indexes: "TraceId",
  arrowEligible: true,
  conflict: "update",
})
model SpanStorageRow {
  @csharpInternal attributeRenames: Nami.Models.Ingestion.AttributeRename[] = #[
  ];

  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 2 })
  spanId: string;

  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 1 })
  traceId: string;

  @duckDbColumn(#{ order: 3, merge: "replace" })
  parentSpanId?: string | null;

  @duckDbColumn(#{ order: 4, merge: "replace" })
  sessionId?: string | null;

  @duckDbColumn(#{ order: 5, merge: "replace" })
  name: string;

  @duckDbColumn(#{ order: 6, merge: "replace" })
  kind: uint8;

  @duckDbColumn(#{ order: 7, merge: "replace" })
  startTimeUnixNano: uint64;

  @duckDbColumn(#{ order: 8, merge: "replace" })
  endTimeUnixNano: uint64;

  @duckDbColumn(#{ order: 9, merge: "replace" })
  durationNs: uint64;

  @duckDbColumn(#{ order: 10, merge: "replace" })
  statusCode: uint8;

  @duckDbColumn(#{ order: 11, merge: "coalesce" })
  serviceName?: string | null;

  @duckDbColumn(#{ order: 12, merge: "replace" })
  genAiProviderName?: string | null;

  @duckDbColumn(#{ order: 13, merge: "replace" })
  genAiOperationName?: string | null;

  @duckDbColumn(#{ order: 14, merge: "replace" })
  genAiOutputType?: string | null;

  @duckDbColumn(#{ order: 15, merge: "replace" })
  genAiRequestModel?: string | null;

  @duckDbColumn(#{ order: 16, merge: "replace" })
  genAiResponseModel?: string | null;

  @duckDbColumn(#{ order: 17, merge: "replace" })
  genAiInputTokens?: int64 | null;

  @duckDbColumn(#{ order: 18, merge: "replace" })
  genAiOutputTokens?: int64 | null;

  @duckDbColumn(#{ order: 19, merge: "replace" })
  genAiCacheReadInputTokens?: int64 | null;

  @duckDbColumn(#{ order: 20, merge: "replace" })
  genAiCacheWriteInputTokens?: int64 | null;

  @duckDbColumn(#{ order: 21, merge: "replace" })
  genAiReasoningTokens?: int64 | null;

  @duckDbColumn(#{ order: 22, sqlType: "JSON", merge: "replace" })
  attributesJson?: string | null;

  @duckDbColumn(#{ order: 23, sqlType: "JSON", merge: "replace" })
  resourceJson?: string | null;

  @duckDbColumn(#{ order: 24, sqlType: "JSON", merge: "replace" })
  resourceEntityRefsJson?: string | null;

  @duckDbColumn(#{ order: 25, sqlType: "VARCHAR(256)", merge: "replace" })
  schemaUrl?: string | null;

  @duckDbColumn(#{ order: 26, sqlType: "VARCHAR", merge: "replace" })
  statusMessage?: string | null;

  @duckDbColumn(#{ order: 27, sqlType: "JSON", merge: "replace" })
  eventsJson?: string | null;

  @duckDbColumn(#{ order: 28, sqlType: "JSON", merge: "replace" })
  linksJson?: string | null;

  @duckDbColumn(#{ order: 29, sqlType: "VARCHAR(256)", merge: "replace" })
  scopeName?: string | null;

  @duckDbColumn(#{ order: 30, sqlType: "VARCHAR(64)", merge: "replace" })
  scopeVersion?: string | null;

  @duckDbColumn(#{ order: 31, merge: "replace" })
  scopeSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 32, sqlType: "JSON", merge: "replace" })
  scopeAttributesJson?: string | null;

  @duckDbColumn(#{ order: 33, merge: "replace" })
  scopeDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 34, merge: "replace" })
  resourceSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 35, merge: "replace" })
  resourceDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 36, merge: "replace" })
  traceState?: string | null;

  @duckDbColumn(#{ order: 37, merge: "replace" })
  flags?: uint32 | null;

  @duckDbColumn(#{ order: 38, merge: "replace" })
  droppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 39, merge: "replace" })
  droppedEventsCount?: uint32 | null;

  @duckDbColumn(#{ order: 40, merge: "replace" })
  droppedLinksCount?: uint32 | null;

  /**
   * The number of the write that stored this version of the row. The store sets it inside the write's
   * transaction; a snapshot reads the rows whose number is at most its own. A record that is sent again and
   * changes no column keeps its number: the row is the version it was.
   */
  @duckDbColumn(#{ order: 41, privateInit: true, merge: "version" })
  @csharpSetter("set")
  ingestSeq: uint64 = 0;
}

/**
 * A span row that a later write replaced or retention removed while a snapshot could still read it.
 * The columns and their merge rules come with the spread, and a table with merge rules names its conflict:
 * a version kept twice under one number is kept once.
 */
@duckDbTable(#{ name: "span_history", conflict: "update" })
model SpanHistoryRow {
  ...SpanStorageRow;

  /** The number of the write that ended this version; snapshots with a smaller number still read it. */
  @duckDbColumn(#{ order: 42, primaryKeyOrdinal: 3 })
  endedSeq: uint64;
}

@duckDbTable(#{
  name: "logs",
  indexes: "TraceId",
  arrowEligible: true,
  conflict: "update",
})
model LogStorageRow {
  @csharpInternal attributeRenames: Nami.Models.Ingestion.AttributeRename[] = #[
  ];

  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  logId: string;

  @duckDbColumn(#{ order: 2, merge: "replace" })
  traceId?: string | null;

  @duckDbColumn(#{ order: 3, merge: "replace" })
  spanId?: string | null;

  @duckDbColumn(#{ order: 4, merge: "replace" })
  eventName?: string | null;

  @duckDbColumn(#{ order: 5, merge: "replace" })
  sessionId?: string | null;

  @duckDbColumn(#{ order: 6, merge: "replace" })
  timeUnixNano?: uint64 | null;

  @duckDbColumn(#{ order: 7, merge: "min" })
  observedTimeUnixNano?: uint64 | null;

  @duckDbColumn(#{ order: 8, merge: "replace" })
  severityNumber: uint8;

  @duckDbColumn(#{ order: 9, merge: "replace" })
  severityText?: string | null;

  @duckDbColumn(#{ order: 10, merge: "replace" })
  body?: string | null;

  @duckDbColumn(#{ order: 11, merge: "replace" })
  serviceName?: string | null;

  @duckDbColumn(#{ order: 12, sqlType: "JSON", merge: "replace" })
  attributesJson?: string | null;

  @duckDbColumn(#{ order: 13, sqlType: "JSON", merge: "replace" })
  resourceJson?: string | null;

  @duckDbColumn(#{ order: 14, sqlType: "JSON", merge: "replace" })
  resourceEntityRefsJson?: string | null;

  @duckDbColumn(#{
    order: 15,
    excludeFromInsert: true,
    sequenceName: "logs_ingest_sequence",
    privateInit: true,
  })
  ingestSequence?: int64;

  @duckDbColumn(#{ order: 16, merge: "replace" })
  scopeName?: string | null;

  @duckDbColumn(#{ order: 17, merge: "replace" })
  scopeVersion?: string | null;

  @duckDbColumn(#{ order: 18, merge: "replace" })
  scopeSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 19, sqlType: "JSON", merge: "replace" })
  scopeAttributesJson?: string | null;

  @duckDbColumn(#{ order: 20, merge: "replace" })
  scopeDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 21, merge: "replace" })
  resourceSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 22, merge: "replace" })
  resourceDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 23, merge: "replace" })
  flags?: uint32 | null;

  @duckDbColumn(#{ order: 24, merge: "replace" })
  droppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 25, merge: "minPresent" })
  receivedTimeUnixNano?: uint64 | null;

  /** The number of the write that stored this version of the row, as on a span. */
  @duckDbColumn(#{ order: 26, privateInit: true, merge: "version" })
  @csharpSetter("set")
  ingestSeq: uint64 = 0;
}

/** A log row that a later write replaced or retention removed while a snapshot could still read it. */
@duckDbTable(#{ name: "log_history", conflict: "update" })
model LogHistoryRow {
  ...LogStorageRow;

  /** The number of the write that ended this version; snapshots with a smaller number still read it. */
  @duckDbColumn(#{ order: 27, primaryKeyOrdinal: 2 })
  endedSeq: uint64;
}

@duckDbTable(#{ name: "signal_watermarks", conflict: "update" })
model SignalWatermarkRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  signal: string;

  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 2 })
  serviceName: string;

  @duckDbColumn(#{ order: 3, merge: "max" })
  lastSeenUnixNano: uint64;

  @duckDbColumn(#{ order: 4, merge: "max" })
  watermarkUnixNano: uint64;
}

@duckDbTable(#{ name: "resource_observations" })
model ResourceObservationRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  observationId: Nami.Models.Values.ObservationId;

  @duckDbColumn(#{ order: 2 })
  serviceName: string;

  @duckDbColumn(#{ order: 3 })
  observedUnixNano: uint64;

  @duckDbColumn(#{ order: 4 })
  sequenceNumber: int64;

  @duckDbColumn(#{ order: 5, sqlType: "JSON" })
  attributesJson: string;

  /** The number of the write that stored the observation. */
  @duckDbColumn(#{ order: 6 })
  ingestSeq: uint64;
}

/** A resource observation that retention removed while a snapshot could still read it. */
@duckDbTable(#{ name: "resource_observation_history" })
model ResourceObservationHistoryRow {
  ...ResourceObservationRow;

  /** The number of the write that ended it; snapshots with a smaller number still read it. */
  @duckDbColumn(#{ order: 7, primaryKeyOrdinal: 2 })
  endedSeq: uint64;
}

@duckDbTable(#{ name: "read_snapshots", indexes: "ExpiresUnixNano" })
model ReadSnapshotRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  snapshotId: string;

  @duckDbColumn(#{ order: 2 })
  capturedAtUnixNano: uint64;

  @duckDbColumn(#{ order: 3 })
  expiresUnixNano: uint64;

  @duckDbColumn(#{ order: 4, sqlType: "JSON" })
  watermarksJson: string;

  /**
   * The number of the last write before the snapshot was taken. The snapshot reads the rows stored up to
   * it, and of the rows replaced or removed since, the versions kept in the history tables.
   */
  @duckDbColumn(#{ order: 5 })
  visibleSeq: uint64;
}

/**
 * Not written since 2026-12-22: no tool read this catalog of attribute names, and it grew with every new name, on disk and
 * in the engine's memory. The table stays until the schema changes for another reason, because a store whose schema
 * differs is refused; an older store keeps the rows it has.
 */
@duckDbTable(#{ name: "attribute_stability", conflict: "update" })
model AttributeStabilityRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  attributeKey: string;

  @duckDbColumn(#{ order: 2, merge: "replace" })
  stability: string;
}

/** Not written since ingest renames nothing; it stays like attribute_stability. */
@duckDbTable(#{ name: "attribute_discovery", conflict: "update" })
model AttributeDiscoveryRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  originalKey: string;

  @duckDbColumn(#{ order: 2, merge: "replace" })
  canonicalKey?: string | null;

  @duckDbColumn(#{ order: 3 })
  `namespace`: string;

  @duckDbColumn(#{ order: 4 })
  firstSeenUnixNano: uint64;

  @duckDbColumn(#{ order: 5, merge: "max" })
  lastSeenUnixNano: uint64;
}

@duckDbTable(#{
  name: "metric_series",
  arrowEligible: true,
  conflict: "update",
})
model MetricSeriesRow {
  @csharpInternal attributeRenames: Nami.Models.Ingestion.AttributeRename[] = #[
  ];

  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  seriesId: Nami.Models.Values.SeriesId;

  @duckDbColumn(#{ order: 2 })
  metricName: string;

  @duckDbColumn(#{ order: 3, merge: "replace" })
  metricKind: uint8;

  @duckDbColumn(#{ order: 4, merge: "replace" })
  temporality: uint8;

  @duckDbColumn(#{ order: 5, merge: "replace" })
  isMonotonic: uint8;

  @duckDbColumn(#{ order: 6, merge: "replace" })
  unit?: string | null;

  @duckDbColumn(#{ order: 7, merge: "longest" })
  description?: string | null;

  @duckDbColumn(#{ order: 8 })
  serviceName?: string | null;

  @duckDbColumn(#{ order: 9, sqlType: "VARCHAR(256)", merge: "replace" })
  schemaUrl?: string | null;

  @duckDbColumn(#{ order: 10, sqlType: "JSON", merge: "replace" })
  attributesJson?: string | null;

  @duckDbColumn(#{ order: 11, sqlType: "JSON", merge: "replace" })
  resourceJson?: string | null;

  @duckDbColumn(#{ order: 12, sqlType: "JSON", merge: "replace" })
  resourceEntityRefsJson?: string | null;

  @duckDbColumn(#{ order: 13, merge: "min" })
  firstSeenUnixNano: uint64;

  @duckDbColumn(#{ order: 14, merge: "max" })
  lastSeenUnixNano: uint64;

  @duckDbColumn(#{ order: 15, merge: "replace" })
  scopeName?: string | null;

  @duckDbColumn(#{ order: 16, merge: "replace" })
  scopeVersion?: string | null;

  @duckDbColumn(#{ order: 17, merge: "replace" })
  scopeSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 18, sqlType: "JSON", merge: "replace" })
  scopeAttributesJson?: string | null;

  @duckDbColumn(#{ order: 19, merge: "replace" })
  scopeDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 20, merge: "replace" })
  resourceSchemaUrl?: string | null;

  @duckDbColumn(#{ order: 21, merge: "replace" })
  resourceDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 22, merge: "replace" })
  instrumentId: Nami.Models.Values.InstrumentId;

  /** The number of the write that stored this version of the row, as on a span. */
  @duckDbColumn(#{ order: 23, privateInit: true, merge: "version" })
  @csharpSetter("set")
  ingestSeq: uint64 = 0;
}

/**
 * A metric series row that a later export replaced or retention removed while a snapshot could still read
 * it: sources_status with a filter reads the series through its snapshot.
 */
@duckDbTable(#{ name: "metric_series_history", conflict: "update" })
model MetricSeriesHistoryRow {
  ...MetricSeriesRow;

  /** The number of the write that ended this version; snapshots with a smaller number still read it. */
  @duckDbColumn(#{ order: 24, primaryKeyOrdinal: 2 })
  endedSeq: uint64;
}

@duckDbTable(#{
  name: "metric_points",
  derived: true,
  arrowEligible: true,
  conflict: "update",
})
model MetricPointRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  seriesId: Nami.Models.Values.SeriesId;

  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 2 })
  timeUnixNano: uint64;

  @duckDbColumn(#{ order: 3, merge: "replace" })
  startTimeUnixNano?: uint64 | null;

  @duckDbColumn(#{ order: 4, merge: "replace" })
  value?: float64 | null;

  @duckDbColumn(#{ order: 5, merge: "replace" })
  histogramCount?: uint64 | null;

  @duckDbColumn(#{ order: 6, merge: "replace" })
  histogramSum?: float64 | null;

  @duckDbColumn(#{ order: 7, merge: "replace" })
  histogramMin?: float64 | null;

  @duckDbColumn(#{ order: 8, merge: "replace" })
  histogramMax?: float64 | null;

  @duckDbColumn(#{ order: 9, sqlType: "JSON", merge: "replace" })
  bucketBoundsJson?: string | null;

  @duckDbColumn(#{ order: 10, sqlType: "JSON", merge: "replace" })
  bucketCountsJson?: string | null;

  @duckDbColumn(#{ order: 11, merge: "replace" })
  hasConflict?: uint8;

  @duckDbColumn(#{ order: 12, merge: "replace" })
  projectionUnavailableReason?: string | null;
}

@duckDbTable(#{
  name: "metric_observations",
  arrowEligible: true,
  conflict: "ignore",
})
model MetricObservationRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  seriesId: Nami.Models.Values.SeriesId;

  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 2 })
  observationId: Nami.Models.Values.ObservationId;

  @duckDbColumn(#{ order: 3 })
  measurementId: Nami.Models.Values.MeasurementId;

  @duckDbColumn(#{ order: 4 })
  timeUnixNano: uint64;

  @duckDbColumn(#{ order: 5 })
  startTimeUnixNano?: uint64 | null;

  @duckDbColumn(#{ order: 6 })
  flags?: uint32 | null;

  @duckDbColumn(#{ order: 7, sqlType: "JSON" })
  dataJson: string;

  @duckDbColumn(#{ order: 8, sqlType: "JSON" })
  exemplarsJson?: string | null;

  @duckDbColumn(#{ order: 9, sqlType: "JSON" })
  instrumentMetadataJson?: string | null;

  @duckDbColumn(#{ order: 10 })
  resourceDroppedAttributesCount?: uint32 | null;

  @duckDbColumn(#{ order: 11 })
  scopeDroppedAttributesCount?: uint32 | null;
}

@duckDbTable(#{
  name: "metric_exemplars",
  derived: true,
  arrowEligible: true,
  conflict: "ignore",
})
model MetricExemplarRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  seriesId: Nami.Models.Values.SeriesId;

  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 2 })
  timeUnixNano: uint64;

  @duckDbColumn(#{ order: 3, primaryKeyOrdinal: 3 })
  traceId: string;
}

/**
 * How long a hosted copy has been running, all its runs together. It is one row, written every hour and at a stop. The
 * days of a project count in this time, so what nami could not see is not held against it: neither the time in which it
 * was off nor a clock that jumps (docs/specs/hosted.md, "When a project goes").
 */
@duckDbTable(#{ name: "running_time", hosted: true, conflict: "update" })
model RunningTimeRow {
  /** Always 1. */
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0 })
  id: uint8;

  @duckDbColumn(#{ order: 1, merge: "replace" })
  runningNano: uint64;

  /** Last UTC wall-clock time recorded while this hosted copy was running; 0 if never recorded. */
  @duckDbColumn(#{ order: 2, merge: "replace" })
  lastUtcUnixNano: uint64;
}

/**
 * A stretch of time in which nami refused telemetry of a hosted project because of one limit. It is stored before the
 * refusal that begins it is answered, so that a stop does not forget it, and goes when no telemetry of that time is kept
 * any more.
 */
@duckDbTable(#{ name: "refused_times", hosted: true, conflict: "update" })
model RefusedTimeRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  /** When the first export was refused. */
  @duckDbColumn(#{ order: 1, primaryKeyOrdinal: 1 })
  fromUnixNano: uint64;

  /** The limit that was reached. */
  @duckDbColumn(#{ order: 2, primaryKeyOrdinal: 2 })
  reason: string;

  /** When nami took an export again; 0 while it refuses. */
  @duckDbColumn(#{ order: 3, merge: "replace" })
  untilUnixNano: uint64;
}

/**
 * A project a stranger created on a hosted copy (docs/specs/hosted.md), with what it used of its limits. Its keys are
 * kept as SHA-256 only. The table exists on hosted copies alone and is no part of the schema identity, so a store
 * moves between the two modes.
 */
@duckDbTable(#{ name: "projects", hosted: true, conflict: "update" })
model ProjectRow {
  @duckDbColumn(#{ order: 0, primaryKeyOrdinal: 0, sqlType: "VARCHAR(128)" })
  projectId: Nami.Models.Values.ProjectId;

  @duckDbColumn(#{ order: 1 })
  readKeyHash: string;

  @duckDbColumn(#{ order: 2 })
  ingestKeyHash: string;

  @duckDbColumn(#{ order: 3 })
  createdUnixNano: uint64;

  /** How long the copy had been running when the project was created. */
  @duckDbColumn(#{ order: 4 })
  createdRunningNano: uint64;

  /**
   * The day on which somebody last came with the read key; 0 when nobody ever did. The days are 24 hours each of the time
   * the copy has been running, and the first is 1. A day and not a time: one write a day is then enough, and a stop
   * forgets no use.
   */
  @duckDbColumn(#{ order: 5, merge: "replace" })
  lastAskedDay: int32;

  /** The same for the sending key, whether nami took what was sent or refused it. */
  @duckDbColumn(#{ order: 6, merge: "replace" })
  lastSentDay: int32;

  /** The calendar month the two counts below belong to, as year times 12 plus month. */
  @duckDbColumn(#{ order: 7, merge: "replace" })
  usageMonth: int32;

  @duckDbColumn(#{ order: 8, merge: "replace" })
  monthRecords: int64;

  @duckDbColumn(#{ order: 9, merge: "replace" })
  monthBytes: int64;

  /** 1 from the moment its deletion was asked for: its keys open nothing, and a restart goes on deleting. */
  @duckDbColumn(#{ order: 10, merge: "replace" })
  deleting: uint8;
}
