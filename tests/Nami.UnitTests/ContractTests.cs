using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nami.Api.Contracts;
using Nami.Api.Contracts.Common;
using Nami.Api.Contracts.OTel.Metrics;
using Nami.Api.Contracts.Tools;
using Nami.Tests.Infrastructure;
using Nami.Tools;

namespace Nami.UnitTests;

[TestClass]
[TestCategory("Unit")]
public sealed class ContractTests
{
    [TestMethod]
    public void StoredBody_InvalidJson_IsNotAcceptedAsAnOlderPlainTextFormat()
    {
        Assert.Throws<JsonException>(() => ToolValues.Body("invalid plain text"));
        Assert.AreEqual("valid text", ToolValues.Body("\"valid text\""));
    }

    [TestMethod]
    [DataRow("AttributeIntValue", ArgumentsDisplayName = "Signed integer tag")]
    [DataRow("AttributeDoubleValue", ArgumentsDisplayName = "Double tag")]
    [DataRow("AttributeBytesValue", ArgumentsDisplayName = "Bytes tag")]
    [DataRow("AttributeKeyValueListValue", ArgumentsDisplayName = "Key value list tag")]
    public void Serialize_EachCase_EmitsKindTopLevel(string name)
    {
        AttributeObjectValue value = name switch
        {
            "AttributeIntValue" => new AttributeIntValue { Value = 17 },
            "AttributeDoubleValue" => new AttributeDoubleValue { Value = 3.5 },
            "AttributeBytesValue" => new AttributeBytesValue { Base64 = new byte[] { 0, 1, 2 } },
            _ => new AttributeKeyValueListValue
            {
                Values = new Dictionary<string, AttributeValue?> { ["text"] = new AttributeValue.StringValue("value") }
            }
        };
        var json = ContractJson.Serialize(value);
        var expected = name switch
        {
            "AttributeIntValue" => "int", "AttributeDoubleValue" => "double", "AttributeBytesValue" => "bytes",
            _ => "kvlist"
        };
        Assert.AreEqual(expected, json.GetProperty("kind").GetString());
        Assert.IsFalse(json.TryGetProperty("value", out var nested) && nested.ValueKind == JsonValueKind.Object);
    }

    [TestMethod]
    [DataRow("0", ArgumentsDisplayName = "Zero")]
    [DataRow("9007199254740993", ArgumentsDisplayName = "Beyond JavaScript exact range")]
    [DataRow("-9223372036854775808", ArgumentsDisplayName = "Signed minimum")]
    public void RoundTrip_EachCase_IsByteIdentical(string value)
    {
        var json = "{\"kind\":\"int\",\"value\":\"" + value + "\"}";
        var model = ContractJson.Deserialize<MetricNumberValue>(json);
        Assert.AreEqual(json, ContractJson.Serialize(model).GetRawText());
    }

    [TestMethod]
    public void AttributeMixedCases_RoundTrip_PreservesNestedValues()
    {
        AttributeValue value = new AttributeValue.ArrayValue([
            new AttributeValue.StringValue("quote\"slash\\"), new AttributeValue.BoolValue(true), null,
            new AttributeValue.ObjectValue(new AttributeIntValue { Value = 9223372036854775807 })
        ]);
        var json = ContractJson.Serialize(value);
        var copied = ContractJson.Deserialize<AttributeValue>(json);
        Assert.AreEqual(json.GetRawText(), ContractJson.Serialize(copied).GetRawText());
        Assert.AreEqual("9223372036854775807", json[3].GetProperty("value").GetString());
        Assert.AreEqual(JsonValueKind.Null, json[2].ValueKind);
        Assert.AreEqual("quote\"slash\\", json[0].GetString());
    }

    [TestMethod]
    [DataRow("2026-10-24t12:00:00.123456789z", ArgumentsDisplayName = "Lowercase and nanosecond text")]
    [DataRow("2026-10-24T14:00:00+02:00", ArgumentsDisplayName = "Positive offset")]
    public void Timestamp_Spellings_PreservedAndRelativeResolved(string stamp)
    {
        var json = new JsonObject
        {
            ["watermark"] = stamp, ["complete"] = true, ["examined"] = null, ["matched"] = null, ["returned"] = null,
            ["truncated"] = false
        };
        Assert.AreEqual(stamp,
            ContractJson.Serialize(ContractJson.Deserialize<Freshness>(json.ToJsonString())).GetProperty("watermark")
                .GetString());
        Assert.AreEqual(TestData.s_now.AddMinutes(-15),
            ToolDispatcher.ParseWindowSpec("-15m", null).ResolveStart(TestData.s_now));
    }

    [TestMethod]
    public void ResolveStart_ADurationLongerThanTheCalendar_StartsAtTheEpoch()
    {
        foreach (var since in new[] { "P800000D", "PT20000000H", "-800000d" })
        {
            Assert.AreEqual(DateTimeOffset.UnixEpoch,
                ToolDispatcher.ParseWindowSpec(since, null).ResolveStart(TestData.s_now), since);
        }
    }

    [TestMethod]
    public void ParseWindowSpec_Iso8601Durations_MatchesShortRelativeOffsets()
    {
        (string Iso, TimeSpan Expected)[] cases =
        [
            ("PT15M", TimeSpan.FromMinutes(15)),
            ("-PT15M", TimeSpan.FromMinutes(15)),
            ("PT1H", TimeSpan.FromHours(1)),
            ("PT30S", TimeSpan.FromSeconds(30)),
            ("P1D", TimeSpan.FromDays(1)),
            ("P2W", TimeSpan.FromDays(14)),
            ("PT1H30M", TimeSpan.FromMinutes(90)),
            ("P1DT2H30M", new TimeSpan(1, 2, 30, 0)),
            ("-P1DT2H30M45S", new TimeSpan(1, 2, 30, 45))
        ];

        foreach (var (iso, expected) in cases)
        {
            var actual = ToolDispatcher.ParseWindowSpec(iso, null).ResolveStart(TestData.s_now);
            Assert.AreEqual(TestData.s_now - expected, actual, iso);
        }
    }

    [TestMethod]
    public void ParseWindowSpec_InvalidOrAmbiguousIso8601Durations_RefusedWithClearMessage()
    {
        foreach (var ambiguous in new[] { "P1Y", "P1M", "-P1Y", "-P1M", "P1Y2D", "P1MT1H" })
        {
            var error = Assert.ThrowsExactly<ToolInputException>(
                () => ToolDispatcher.ParseWindowSpec(ambiguous, null), ambiguous);
            Assert.AreEqual("since", error.Field, ambiguous);
            Assert.Contains("calendar-ambiguous", error.Message, ambiguous);
        }

        foreach (var zero in new[] { "PT0S", "-PT0S", "P0D", "P0DT0H0M0S", "P0W", "-0s", "-0m", "-0h", "-0d", "-0.0m" })
        {
            var error = Assert.ThrowsExactly<ToolInputException>(
                () => ToolDispatcher.ParseWindowSpec(zero, null), zero);
            Assert.AreEqual("since", error.Field, zero);
            Assert.Contains("greater than zero", error.Message, zero);
        }

        foreach (var malformed in new[]
                 {
                     "P", "-P", "PT", "-PT", "P1DT", "P1W1D", "P1WT1H", "PT1M1H", "PT1H2H", "P1D2D",
                     "P1H", "PT1D", "P999999999999999999999D", "P10675200D"
                 })
        {
            var error = Assert.ThrowsExactly<ToolInputException>(
                () => ToolDispatcher.ParseWindowSpec(malformed, null), malformed);
            Assert.AreEqual("since", error.Field, malformed);
        }

        var fallback = Assert.ThrowsExactly<ToolInputException>(
            () => ToolDispatcher.ParseWindowSpec("tomorrow", null));
        Assert.AreEqual("since", fallback.Field);
        Assert.Contains("-15m", fallback.Message);
        Assert.Contains("PT15M", fallback.Message);
    }

    [TestMethod]
    public void Freshness_NullableWatermarkAndSignalLists_ValidateAndRoundTrip()
    {
        var unobservedOnly = new Freshness
        {
            Watermark = null,
            Complete = false,
            UnobservedSignals = ["logs"],
            Examined = 0,
            Matched = 0,
            Returned = 0,
            Truncated = false
        };
        var unobservedJson = ContractJson.Serialize(unobservedOnly);
        Assert.AreEqual(JsonValueKind.Null, unobservedJson.GetProperty("watermark").ValueKind);
        Assert.AreSequenceEqual(["logs"],
            unobservedJson.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.IsFalse(unobservedJson.TryGetProperty("lagging_signals", out _));
        var roundTripped = ContractJson.Deserialize<Freshness>(unobservedJson);
        Assert.IsNotNull(roundTripped);
        Assert.IsNull(roundTripped.Watermark);
        Assert.IsNotNull(roundTripped.UnobservedSignals);
        Assert.AreSequenceEqual(["logs"], roundTripped.UnobservedSignals);
        Assert.IsNull(roundTripped.LaggingSignals);

        var mixed = new Freshness
        {
            Watermark = "2026-12-16T12:00:00Z",
            Complete = false,
            UnobservedSignals = ["metrics", "logs"],
            LaggingSignals = ["traces"],
            Examined = 4,
            Matched = 2,
            Returned = 2,
            Truncated = false
        };
        var mixedJson = ContractJson.Serialize(mixed);
        Assert.AreEqual("2026-12-16T12:00:00Z", mixedJson.GetProperty("watermark").GetString());
        Assert.AreSequenceEqual(["metrics", "logs"],
            mixedJson.GetProperty("unobserved_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());
        Assert.AreSequenceEqual(["traces"],
            mixedJson.GetProperty("lagging_signals").EnumerateArray().Select(static s => s.GetString()).ToArray());

        foreach (var invalid in new[]
                 {
                     """{"watermark":null,"complete":false,"unobserved_signals":[],"examined":0,"matched":0,"returned":0,"truncated":false}""",
                     """{"watermark":null,"complete":false,"lagging_signals":["profiles"],"examined":0,"matched":0,"returned":0,"truncated":false}""",
                     """{"watermark":"not-a-timestamp","complete":true,"examined":0,"matched":0,"returned":0,"truncated":false}"""
                 })
        {
            using var doc = JsonDocument.Parse(invalid);
            Assert.IsNotNull(ContractJson.Validate("Common.Freshness", doc.RootElement), invalid);
        }
    }

    [TestMethod]
    public void InstrumentationStatus_ContractTypesAndCoverageLimitKinds_ValidateAndRoundTrip()
    {
        var input = new InstrumentationStatusInput
        {
            Service = "Paperless.Api",
            Signal = "traces",
            ScopePrefix = "Microsoft."
        };
        var inputJson = ContractJson.Serialize(input);
        Assert.IsNull(ContractJson.Validate("Tools.InstrumentationStatusInput", inputJson));
        Assert.AreEqual("Paperless.Api", inputJson.GetProperty("service").GetString());
        Assert.AreEqual("traces", inputJson.GetProperty("signal").GetString());
        Assert.AreEqual("Microsoft.", inputJson.GetProperty("scope_prefix").GetString());

        foreach (var invalidInput in new[]
                 {
                     "{}",
                     """{"service":""}""",
                     """{"service":"api","signal":"profiles"}""",
                     """{"service":"api","scope_prefix":""}"""
                 })
        {
            using var doc = JsonDocument.Parse(invalidInput);
            Assert.IsNotNull(ContractJson.Validate("Tools.InstrumentationStatusInput", doc.RootElement), invalidInput);
        }

        CoverageLimitKind[] allKinds =
        [
            CoverageLimitKind.SignalNeverSeen,
            CoverageLimitKind.SignalSilentInWindow,
            CoverageLimitKind.SignalNoMatchingEventsInWindow,
            CoverageLimitKind.SignalFilteredEmpty,
            CoverageLimitKind.SignalWatermarkBehind,
            CoverageLimitKind.SignalActiveNoWindowRecords,
            CoverageLimitKind.BuildDiagnosticsUnavailable,
            CoverageLimitKind.BuildProjectsUnchecked
        ];
        string[] expectedWire =
        [
            "signal_never_seen",
            "signal_silent_in_window",
            "signal_no_matching_events_in_window",
            "signal_filtered_empty",
            "signal_watermark_behind",
            "signal_active_no_window_records",
            "build_diagnostics_unavailable",
            "build_projects_unchecked"
        ];
        var coverage = new ServiceCoverage
        {
            Service = "Paperless.Api",
            ScopeCount = 1,
            Signals = [new ActiveSignalStatus { Signal = "traces", LastSeen = "2026-12-16T12:00:00Z" }],
            ResourceSdks = [new ObservedSdk { TelemetrySdkName = "opentelemetry", TelemetrySdkLanguage = "dotnet" }],
            Scopes =
            [
                new ObservedScope
                {
                    Signal = "traces",
                    ScopeName = "Microsoft.AspNetCore",
                    RecordCount = 3,
                    LastSeen = "2026-12-16T12:00:00Z",
                    SampleNames = ["GET /health"]
                }
            ],
            CoverageLimits =
            [
                .. allKinds.Select(static kind => new CoverageLimit
                {
                    Kind = kind,
                    Signal = kind is CoverageLimitKind.BuildDiagnosticsUnavailable or CoverageLimitKind.BuildProjectsUnchecked ? null : "logs",
                    Message = "disclosure"
                })
            ]
        };

        var coverageJson = ContractJson.Serialize(coverage);
        Assert.IsFalse(coverageJson.TryGetProperty("resource_sdks_truncated", out _));
        Assert.AreSequenceEqual(expectedWire,
            coverageJson.GetProperty("coverage_limits").EnumerateArray()
                .Select(static l => l.GetProperty("kind").GetString()).ToArray());
        var roundTripped = ContractJson.Deserialize<ServiceCoverage>(coverageJson);
        Assert.IsNotNull(roundTripped);
        Assert.AreSequenceEqual(allKinds, roundTripped.CoverageLimits.Select(static l => l.Kind).ToArray());
    }

    [TestMethod]
    [DataRow("9007199254740992", ArgumentsDisplayName = "Too large integer")]
    [DataRow("9007199254740990.5", ArgumentsDisplayName = "Rounded fractional integer")]
    [DataRow("1e-1000", ArgumentsDisplayName = "Underflowed fraction")]
    [DataRow("-1e-1000", ArgumentsDisplayName = "Negative underflowed fraction")]
    public void Integers_BeyondSafeRange_RefusedOrString(string token)
    {
        using var json = JsonDocument.Parse(token);
        Assert.IsNotNull(ContractJson.Validate("Common.JsonInteger", json.RootElement));
        var exact = ContractJson.Serialize<MetricNumberValue>(new AttributeIntValue { Value = 9007199254740993 });
        Assert.AreEqual("9007199254740993", exact.GetProperty("value").GetString());
    }

    [TestMethod]
    [DataRow("9007199254740991", ArgumentsDisplayName = "Safe maximum")]
    [DataRow("-9007199254740991", ArgumentsDisplayName = "Safe minimum")]
    [DataRow("100.00", ArgumentsDisplayName = "Integral decimal")]
    [DataRow("1e3", ArgumentsDisplayName = "Integral exponent")]
    public void Integers_ExactValues_Accepted(string token)
    {
        using var doc = JsonDocument.Parse(token);
        Assert.IsNull(ContractJson.Validate("Common.JsonInteger", doc.RootElement));
    }

    [TestMethod]
    public void EmptyUnion_Serialization_IsRejected()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => ContractJson.Serialize(default(MetricNumberValue)));
    }

    [TestMethod]
    public void OptionalValue_ThreeStates_ThreeSerializations()
    {
        var absent = JsonSerializer.Serialize(new OptionalFixture(), OptionalFixtureJson.Default.OptionalFixture);
        var explicitNull = JsonSerializer.Serialize(new OptionalFixture { Value = new OptionalValue<string?>(null) },
            OptionalFixtureJson.Default.OptionalFixture);
        var present = JsonSerializer.Serialize(new OptionalFixture { Value = new OptionalValue<string?>("yes") },
            OptionalFixtureJson.Default.OptionalFixture);
        Assert.AreEqual("{}", absent);
        Assert.AreEqual("{\"value\":null}", explicitNull);
        Assert.AreEqual("{\"value\":\"yes\"}", present);
        Assert.IsFalse(JsonSerializer.Deserialize(absent, OptionalFixtureJson.Default.OptionalFixture)!.Value
            .IsDefined);
        Assert.IsTrue(JsonSerializer.Deserialize(explicitNull, OptionalFixtureJson.Default.OptionalFixture)!.Value
            .IsDefined);
    }

    [TestMethod]
    [DataRow("1024.0", 1024, ArgumentsDisplayName = "Integral decimal budget")]
    [DataRow("1e4", 10000, ArgumentsDisplayName = "Integral exponent budget")]
    public void IntegerInput_MathematicallyIntegral_Deserializes(string literal, int expected)
    {
        var json = "{\"max_bytes\":" + literal + "}";
        var input = ContractJson.Deserialize<SourcesStatusInput>(json);
        Assert.IsNotNull(input);
        Assert.AreEqual(expected, input.MaxBytes);
        using var parsed = JsonDocument.Parse(literal);
        Assert.AreEqual(expected, ContractJson.ReadInteger(parsed.RootElement));
    }

    [TestMethod]
    [DataRow("number", ArgumentsDisplayName = "Numeric point union")]
    [DataRow("histogram", ArgumentsDisplayName = "Histogram point union")]
    [DataRow("exponential", ArgumentsDisplayName = "Exponential histogram union")]
    [DataRow("summary", ArgumentsDisplayName = "Summary point union")]
    public void MetricPoint_UnionVariants_RoundTripWithKindTag(string kind)
    {
        var json = kind switch
        {
            "number" => "{\"kind\":\"number\",\"value\":{\"kind\":\"int\",\"value\":\"17\"}}",
            "histogram" => "{\"kind\":\"histogram\",\"count\":\"1\",\"explicit_bounds\":[],\"bucket_counts\":[\"1\"]}",
            "exponential" =>
                "{\"kind\":\"exponential_histogram\",\"count\":\"1\",\"scale\":0,\"zero_count\":\"1\",\"zero_threshold\":0}",
            _ => "{\"kind\":\"summary\",\"count\":\"1\",\"sum\":0,\"quantile_values\":[]}"
        };
        var value = ContractJson.Deserialize<MetricPointData>(json);
        var serialized = ContractJson.Serialize(value);
        Assert.AreEqual(json, serialized.GetRawText());
    }

    [TestMethod]
    public void ContractPattern_StrictEndAnchor_RejectsTrailingNewlineAndLookaroundFreeScalarsHold()
    {
        Assert.IsTrue(ContractPattern.IsMatch("^[a-f0-9]{16}$", "0123456789abcdef"));
        Assert.IsFalse(ContractPattern.IsMatch("^[a-f0-9]{16}$", "0123456789abcdef\n"));
        Assert.IsTrue(ContractPattern.IsMatch(@"^foo\$$", "foo$"));
        Assert.IsFalse(ContractPattern.IsMatch(@"^foo\$$", "foo$\n"));
        Assert.IsTrue(ContractPattern.IsMatch(@"^foo\\$", @"foo\"));
        Assert.IsFalse(ContractPattern.IsMatch(@"^foo\\$", "foo\\\n"));
        Assert.IsTrue(ContractPattern.IsMatch(@"^foo\$", "foo$\n"));

        foreach (var valid in new[] { "PT1S", "P1D", "P2W", "P1Y2M3DT4H5M6S" })
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(valid, OptionalFixtureJson.Default.String));
            Assert.IsNull(ContractJson.Validate("Common.IsoDuration", doc.RootElement), valid);
        }
        foreach (var invalid in new[] { "", "P", "PT", "P1YT", "P1W1D", "PT1S\n" })
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(invalid, OptionalFixtureJson.Default.String));
            Assert.IsNotNull(ContractJson.Validate("Common.IsoDuration", doc.RootElement), invalid);
        }
        foreach (var valid in new[] { "a", ".a", "a.", "a-b_c~1.2" })
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(valid, OptionalFixtureJson.Default.String));
            Assert.IsNull(ContractJson.Validate("Common.SessionId", doc.RootElement), valid);
        }
        foreach (var invalid in new[] { "", ".", "..", "...", "a\n", new string('a', 129) })
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(invalid, OptionalFixtureJson.Default.String));
            Assert.IsNotNull(ContractJson.Validate("Common.SessionId", doc.RootElement), invalid);
        }
    }
}

internal sealed class OptionalFixture
{
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [JsonConverter(typeof(OptionalValueConverter<string?>))]
    public OptionalValue<string?> Value { get; init; }
}

[JsonSerializable(typeof(OptionalFixture))]
[JsonSerializable(typeof(string))]
internal sealed partial class OptionalFixtureJson : JsonSerializerContext;
