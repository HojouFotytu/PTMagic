using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  // Configuration shared by a trigger's value, either bound and a PAIRS reference.
  internal readonly record struct MetricReadingRequest(
    string Trend, string Metric, string Relation, int? Lookback, int? Reference, int? LongLookback)
  {
    public static MetricReadingRequest From(IMetricTrigger trigger) =>
      new(trigger.MarketTrendName, trigger.Metric, trigger.MarketTrendRelation, trigger.DeltaLookbackMinutes,
        trigger.DeltaReferenceMinutes, trigger.DeltaLongLookbackMinutes);

    public static MetricReadingRequest From(MetricBound bound) =>
      new(bound.MarketTrendName, bound.Metric, bound.MarketTrendRelation, bound.DeltaLookbackMinutes,
        bound.DeltaReferenceMinutes, bound.DeltaLongLookbackMinutes);

    public int EffectiveLookback(MarketTrend trend) => Lookback ?? trend.TrendMinutes;
    public long EffectiveReference(MarketTrend trend) => Reference ?? 24L * EffectiveLookback(trend);
  }
}
