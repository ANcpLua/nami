# Verification evidence

The tests below implement the product PRD's G/R/S/T acceptance requirements. They are part of
`nami.slnx`; the repository gate runs them with native Microsoft.Testing.Platform and validates
its nonempty TRX reports. Each executable suite owns a `testconfig.json` with assertion diagnostics
and increasing output detail from Unit through Integration to EndToEnd.
MSTest dependencies point to the catalog root within each assembly; no cross-assembly dependency
is used. The full `tools/list` golden is committed under `tests/Nami.EndToEndTests/Fixtures/`.

## Current validation

Run `mise diagnostics` for current results. This document describes test responsibilities;
it is not a saved run or a claim about the current checkout. Verification output is stored
outside the repository, one current record per lane. Old reports are removed rather than
linked here. `./eng/test.sh --status current` provides
bounded details. A changed source fingerprint requires fresh validation.

## Requirement-to-test map

| Requirement | Evidence |
| --- | --- |
| G1 | `Registry_Check_PassesWithFuture`; `Registry_NestedCoreDependency_ResolvesOnce` |
| G2 | `Generate_TwiceSameRegistry_IsByteIdentical` |
| G3 | `Catalog_MatchesResolvedRegistry`; `Catalog_EachDefinition_CarriesResolvedStabilityAndSuccessor` (the stability of every attribute, metric and span against `registry/resolved.json`); `Catalog_EmbeddedConstants_MatchRegistrySnapshot` |
| G4 | `NamiKeys_AppearOnlyInGeneratedFiles` |
| G5 | `DeprecatedKeys_HaveSuccessorOrDrop`; `Catalog_EachDefinition_CarriesResolvedStabilityAndSuccessor` (the successor of every attribute) |
| G6 | `EnumValues_MatchSchemaStability` |
| G7 | `GeneratedCode_AotAnalyzers_ReportNothing`; `NativeAOT conformance execution` |
| G8 | `NamiKeyWithoutBrief_FailsGeneration` |
| G9 | `CurrentPins_MismatchedMetadata_FailsBeforeSourceResolution`; `CurrentPins_WithoutHistoricalRegistry_ReachSourceResolution`; `CurrentPins_ChangedSincePreviousRelease_RecordTheRegistryDiff` |
| R1 | `Ingest_ThreeTransports_SameRows` (traces/logs/metrics × JSON/protobuf/gRPC); `EveryTool_ThreeOtlpTransports_ReturnsTypedEvidence` (generated six-tool × three-transport cases); `Ingest_ThreeTransports_ProduceEquivalentRows` (one export per signal, the whole store compared across the three transports) |
| R2 | `Watermark_BackdatedRecord_DoesNotRegress`; `Watermark_ClockStepsBack_DoesNotRegress` |
| R3 | `LastSeen_FutureTimestamp_UsesReceiptTime` |
| R4 | `Keys_UnknownDeprecatedBaggageAndAnotherSendersKeys_AreStoredUnderTheNameTheyWereSent` (span, resource, scope and event attributes); `Ingest_DeprecatedKey_StoredUnderTheNameItWasSent`; `Ingest_DeprecatedKeys_SurviveRestartAsSent`; `Ingest_DeprecatedTemplate_StoredUnderTheNameItWasSent`; `Catalog_EachDefinition_CarriesResolvedStabilityAndSuccessor` (`AttributeCatalog`, `AttributeStability` and `DeprecatedAttributes` against `registry/resolved.json`, for every key). The successor in an answer comes from the conventions compiled into nami: `TracesGet_KeysThatAreNotStable_AreNamedOnceWithTheirSuccessor` for one key, and `EverySuccessor_IsValidToday`, that each named successor is a current name |
| R5 | `Ingest_DevelopmentKey_AnsweredWithItsStability`: `traces_get` names the stability of one development key. `Catalog_EachDefinition_CarriesResolvedStabilityAndSuccessor` compares `AttributeCatalog`, `AttributeStability` and `DeprecatedAttributes` with `registry/resolved.json` for every key. The answers come from the conventions compiled into nami: `Name_AnAgentAsksFor_IsJudgedByThePinnedConventions` checks status, kind, successor, release and note in `conventions_check`. No test checks the `stability` that `conventions_check` gives a current name, nor that of every key in the compiled conventions against `registry/resolved.json` |
| R6 | Credential stage: `Redact_ACredential_IsReplaced_AndTheRestStays`, `Redact_ACredentialOnACommandLine_IsReplaced_AndTheRestStays`, `Convert_NumbersBytesAndArgumentsThatAreCredentials_AreRemoved`, `Redact_JsonText_IsRedactedLeafByLeaf_AndStaysJson`, `NamesACredential_IsTrueForANameThatEndsInACredentialName`, `Redact_OrdinaryTelemetry_ComesThroughAsSent`, `Redact_AcceptedFalsePositives_AreTheseOnes` (the stage alone); `Convert_EveryStringOfAnExport_PassesTheStage`; `Convert_AnAttributeNamedLikeACredential_LosesItsValue`; `Ingest_ExceptionText_IsSanitizedOnEveryTransport` (log record and span event over JSON, protobuf and gRPC); `Credentials_InEveryCarrierAndTextField_ReachNoColumnAndNoToolAnswer` and `OrdinaryTelemetry_InEveryCarrierAndTextField_IsStoredByteIdentical` (three transports, every text column, six tools); `Tools_RowsStoredBeforeTheStage_ReturnNoCredential`; the shapes of the fourth round (N77): `Stage_FurtherShapes_AreRedacted_AndTheRestStays`, the corpus of `CredentialShapes` over three transports and `Tools_RowsStoredBeforeARuleOfTheFourthRound_ShowNoSecret`. Size bounds: `Value_AStringOverTheCap_IsStoredAsExactlyTheCap_CutBetweenCharacters`; `Value_AnArrayOrMapOverTheCap_IsDroppedWholeAndCounted`; `Value_BytesOverTheCap_AreDroppedWholeAndCounted_AndALogBodyIsCutLikeAnyValue`; `Value_ThatClaudeCodeAlreadyCut_StaysAsSentWhileItFits_AndCarriesBothMarkersOverTheCap`; `Count_AttributesPastTheHundredAndTwentyEighth_AreDroppedAndCounted_ExceptOnAResource`; `Record_OverOneMebibyte_IsReducedTheSameWayInEveryOrder_AndKeepsThePriorityKeys`; `Record_WhosePriorityAttributesAloneDoNotFit_IsRefused_AndItsSiblingIsKept`; `Record_AValueThatExpandsWithoutBound_IsDroppedAndCounted_AndItsSpanIsKept`; `Export_AttributeNestedPastTheBound_KeepsTheSpan_WithAnEmptyValueBelowTheBound`; `Kept_EmptyValuesZeroEmptyStringsEmptyArraysNullsAndKeyCase_AreStoredAsSent`; `SpanStatusMessage_OfEverySender_LosesItsCredentials_AndIsKeptUpTo1024Bytes` |
| R7 | `Exception_LogEventAndSpanEvent_GroupTogether`; `RecordedExceptionsTests` (telemetry of the .NET and the Python SDK); `ErrorsRecent_FiveHundredThousandSpans_UnderMaxBytes` |
| R8 | `Resource_MissingServiceName_CountedNotDropped` |
| R9 | `Read_OtherProject_ReturnsNothing`; `Http_KeyAndResourceConflict_Refused`; `Http_KeyRolesAndCrossProjectReads_AreEnforced`; `Grpc_KeyRolesAndResourceConflict_AreEnforced` (traces, logs, metrics) |
| R10 | `Store_HasNoDeletePathOutsideRetention`; `Retention_RemovesExpiredPreservesRecent`; `Tools_NeverChangeStoredTelemetry` (six tools, store file compared before and after); `Store_DeleteSqlOnlyInRetention` (source scan of row-removing SQL and of the callers of retention) |
| S1 | `Build_ActualGeneratedModelsAndConsumers_SucceedsWithProductionPolicy`; `Build_AddedWireCase_RejectsTheActualGeneratedWriter`; `Build_AddedHierarchyLeaf_RejectsTheActualConsumer`. All three build C#. No test checks that a missing case breaks the TypeScript build |
| S2 | `Serialize_EachCase_EmitsKindTopLevel`; `MetricPoint_UnionVariants_RoundTripWithKindTag` |
| S3 | `RoundTrip_EachCase_IsByteIdentical`; `AttributeMixedCases_RoundTrip_PreservesNestedValues` |
| S4 | `SerializerContext_CoversEveryContractType` |
| S5 | `Timestamp_Spellings_PreservedAndRelativeResolved`; `Since_FutureMalformedAndOverflow_Refused` |
| S6 | `OptionalValue_ThreeStates_ThreeSerializations` |
| S7 | `Integers_BeyondSafeRange_RefusedOrString`; `Integers_ExactValues_Accepted`; `IntegerInput_MathematicallyIntegral_Deserializes`; `ToolArguments_IntegralJsonNumbers_Accepted` |
| S8 | `ToolError_EachRefusalClass_HasOneShape`; `InvalidInputs_IdentifyRepairableField`; `Cursor_ExpiredSnapshot_NamesMissingResource` |
| S9 | `ContractRevision_DocChange_Unchanged` |
| T1 | `SourcesStatus_NothingArrived_NamesNoServiceAndEverySignalAsUnobserved`; `SourcesStatus_OneSignalSeen_OthersSilent`; `SourcesStatus_AfterOneRequest_LastSeenWithinOneSecond`; `ThreeStates_SoundLikeThemselves` |
| T2 | `AnyTool_SameSnapshot_ByteIdentical (six tools)`; `SnapshotVersionTests`: the six tools on one snapshot answer the same after later exports of new records, after records were replaced, after retention and after a rolled-back write (`Snapshot_NewRecordsWrittenAfterIt_ReplaysByteIdentically_AndNothingIsKept`, `Snapshot_RecordsReplacedAfterIt_ReadsTheVersionsItSaw`, `Snapshot_RetentionAfterIt_ReadsWhatRetentionRemoved_AndTheHistoryGoesWithTheSnapshot`, `Snapshot_WriteThatIsRolledBack_KeepsNothing_AndTheNextWriteKeepsWhatItReplaces`); `Statements_NameAVersionedTableItself_OnlyWhereReviewed` (source scan: a statement that answers a tool reads a versioned table through its read macro) |
| T3 | `AnyTool_AfterRestart_SameAnswer (six tools)`; `NativeHost_OtlpAndStdio_PreservesAllToolsAndSnapshotsAcrossRestart`; `Snapshot_AcrossARestart_ReplaysByteIdentically_AndLaterWritesStayOutOfIt` |
| T4 | `ErrorsRecent_FiveHundredThousandSpans_UnderMaxBytes`; `Cursor_PagesCoverAllRowsWithoutDuplicates`; `Refusal_LargeUnknownName_RespectsByteBudget` |
| T5 | `Window_WithinWatermark_EmptyIsComplete`; `Window_BeyondWatermark_NeverComplete`; `ErrorsRecent_ThatFindsNone_SaysWhatItLookedAt` |
| T6 | `Fields_EachTool_ProjectsDeclaredMembers`; `Fields_TraceProjection_OmitsUnrequestedData`; `Fields_Unknown_RefusedNamingAllowed` |
| T7 | `Exception_LogEventAndSpanEvent_GroupTogether (seeded stack trace absent from output)` |
| T8 | `LogsSearch_QuotesBackslashesNonAscii_MatchLiterally (including case mismatch)` |
| T9 | `Result_ThreeParts_OneSource (HTTP and stdio)` |
| T10 | `ToolsList_Snapshot_MatchesAnnotationsAndCache (full committed manifest golden)` |
| T11 | `ProfilesOrBaggage_ReturnsDataUnavailable` |
| T12 | `IncomingMeta_Traceparent_ParentsToolSpan`; `IncomingMeta_AbsentOrInvalid_StartsRoot` |
| T13 | `Since_Boundaries_HalfOpenAgainstWatermark` |

## Boundaries retained by the fixtures

- Native `DynamicData` derives the six tool names from the generated schema catalog and crosses
  them with the three OTLP transports; all eighteen combinations assert typed tool evidence.
- Transport tests send actual HTTP JSON, HTTP protobuf and gRPC requests for all three signals,
  stop the server and inspect persisted rows in the same real DuckDB file, including the original metric value.
- The ingest-boundary tests (`Grpc_KeyRolesAndResourceConflict_AreEnforced`,
  `Ingest_ExceptionText_IsSanitizedOnEveryTransport`, `Ingest_ThreeTransports_ProduceEquivalentRows`) run in the
  Integration suite: they start the collector inside the test process with the registrations, middleware,
  interceptor, endpoints and Kestrel listeners of `src/nami/Program.cs` and send real requests to it. The
  published native engine is covered by the EndToEnd tests only.
- The large-result test ingests 500000 spans in bounded batches, verifies stored count and group
  occurrence counts, bounds UTF-8 output and follows every cursor without duplicates.
- Snapshot tests reopen real database files; conformance repeats a read across a native server
  restart. No mock database stands in for restart or consistency.
- OTLP JSON/protobuf uses the standard producer encoding. `kind` discriminates only Nami's
  projected attribute/metric contracts; persisted internal storage retains its separate representation.
- A failed contract-registry lookup fails the coverage test; it is not silently skipped.
- Unsafe strings are test data, never generated test names. Every configured TRX is parsed and
  non-passing or missing results prevent completion.

## Diagnostic entry-point evidence

| Requirement | Evidence |
| --- | --- |
| Successful commands cannot conceal warnings | `QuietOutput_SuccessfulBuildWarning_IsListedOnceAboveTheFailThatCountsIt`; `QuietOutput_UncodedToolError_IsListedOnceAboveTheFailThatCountsIt` |
| Original process failures remain failures | `QuietOutput_FailedCommand_PreservesExitAndError` |
| Two verifications of one checkout never overlap | `WorkspaceLock_RejectsOverlapAndAllowsNestedEntry` |
| Missing NuGet imports/cache are explicit setup failures | `TestEntry_MissingNuGetImports_IsExplicitSetupFailure`; `TestEntry_IncompleteGlobalPackages_IsExplicitSetupFailure` |
| Zero-test and ignored-exit-code runs cannot pass | `TestEntry_EmptySelection_PreservesMinimumFailure`; `TestEntry_IgnoredMtpExitCodes_IsRefused` |
| A silent test remains identifiable | `TestStatus_DiagnosticEvents_NamesUnfinishedCase` |

Diagnostic methods assert subprocess status, structured failure details and report handling. Their subprocess exit codes, diagnostics, source locations,
fresh report identity and native restart state are asserted. This is a source/assertion review of
these changed methods, not a mutation-score or repository-wide coverage claim.

## Historical review scope

The final review used the code-testing, native MSTest, test-gap-analysis and assertion-quality
workflows. Source-to-assertion checks found and closed gaps in signal coverage, registration checks,
error byte limits, output projections, real snapshot reload, missing-service accounting, and
conditional serialization. No assertion-free MSTest cases or unconditional-true assertions remain.
