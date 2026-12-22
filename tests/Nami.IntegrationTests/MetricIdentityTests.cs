using Nami.Collector.Ingestion;
using Nami.Collector.Ingestion.Models;
using Nami.Collector.Storage;
using AttributeDoubleValue = Nami.Api.Contracts.Common.AttributeDoubleValue;
using AttributeIntValue = Nami.Api.Contracts.Common.AttributeIntValue;
using MetricNumberValue = Nami.Api.Contracts.OTel.Metrics.MetricNumberValue;

namespace Nami.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
public sealed class MetricIdentityTests
{
    [TestMethod]
    [DataRow(0L, -0d, ArgumentsDisplayName = "Negative zero matches integer zero")]
    [DataRow(42L, 42d, ArgumentsDisplayName = "Positive integral double matches integer")]
    [DataRow(-42L, -42d, ArgumentsDisplayName = "Negative integral double matches integer")]
    [DataRow(long.MinValue, -9_223_372_036_854_775_808d, ArgumentsDisplayName = "Inclusive Int64 lower bound")]
    [DataRow(9_223_372_036_854_774_784L, 9_223_372_036_854_774_784d,
        ArgumentsDisplayName = "Largest double below Int64 upper bound")]
    public void MeasurementIdentity_ExactIntegralDouble_MatchesInteger(long referenceValue, double number)
    {
        var integerRow = Encode(new AttributeIntValue { Value = referenceValue });
        var doubleRow = Encode(new AttributeDoubleValue { Value = number });

        Assert.AreEqual(integerRow.MeasurementId, doubleRow.MeasurementId);
        Assert.AreNotEqual(integerRow.ObservationId, doubleRow.ObservationId);
    }

    [TestMethod]
    [DataRow(long.MinValue, 9_223_372_036_854_775_808d, ArgumentsDisplayName = "Exclusive Int64 upper bound")]
    [DataRow(long.MaxValue, 9_223_372_036_854_775_808d, ArgumentsDisplayName = "Rounded Int64 maximum stays distinct")]
    [DataRow(long.MinValue, -9_223_372_036_854_777_856d, ArgumentsDisplayName = "Double below Int64 lower bound")]
    [DataRow(1L, 1.5d, ArgumentsDisplayName = "Fraction stays distinct")]
    [DataRow(1L, 1.0000000000000002d, ArgumentsDisplayName = "Adjacent double above one stays distinct")]
    [DataRow(1L, 0.9999999999999999d, ArgumentsDisplayName = "Adjacent double below one stays distinct")]
    [DataRow(0L, double.Epsilon, ArgumentsDisplayName = "Smallest positive double stays distinct")]
    [DataRow(0L, double.NaN, ArgumentsDisplayName = "NaN stays distinct")]
    [DataRow(long.MaxValue, double.PositiveInfinity, ArgumentsDisplayName = "Positive infinity stays distinct")]
    [DataRow(long.MinValue, double.NegativeInfinity, ArgumentsDisplayName = "Negative infinity stays distinct")]
    public void MeasurementIdentity_NonEquivalentDouble_StaysDistinct(long referenceValue, double number)
    {
        var integerRow = Encode(new AttributeIntValue { Value = referenceValue });
        var doubleRow = Encode(new AttributeDoubleValue { Value = number });

        Assert.AreNotEqual(integerRow.MeasurementId, doubleRow.MeasurementId);
    }

    [TestMethod]
    public void MeasurementIdentity_AbsentValue_StaysDistinctFromZero()
    {
        Assert.AreNotEqual(Encode(new AttributeIntValue { Value = 0 }).MeasurementId,
            Encode(null).MeasurementId);
    }

    private static MetricObservationRow Encode(MetricNumberValue? value)
    {
        return MetricObservationCodec.FromIngestion(new MetricPointIngestionRecord
        {
            MetricName = "test.numeric_identity",
            Shape = new GaugeMetric
            {
                Data = new MetricNumberPointData
                {
                    Value = value switch
                    {
                        AttributeIntValue item => new Collector.Ingestion.Models.AttributeIntValue
                            { Value = item.Value },
                        AttributeDoubleValue item => new Collector.Ingestion.Models.AttributeDoubleValue
                            { Value = item.Value },
                        null => null
                    }
                }
            },
            ServiceName = "identity-tests",
            Attributes = new Dictionary<string, OtlpAttributeValue>(),
            ResourceAttributes = new Dictionary<string, OtlpAttributeValue>(),
            TimeUnixNano = 1_000_000_000
        }, "identity-tests", "numeric-series");
    }
}
