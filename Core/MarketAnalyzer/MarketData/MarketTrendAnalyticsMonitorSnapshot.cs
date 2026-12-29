using System;
using System.Collections.Generic;

namespace Core.MarketAnalyzer.MarketData
{
  public sealed class MarketTrendAnalyticsMonitorSnapshot
  {
    public DateTimeOffset TimestampUtc { get; set; }
    public Dictionary<string, MarketTrendAnalyticsMonitorTrend> Trends { get; set; } =
      new Dictionary<string, MarketTrendAnalyticsMonitorTrend>(StringComparer.OrdinalIgnoreCase);
  }

  public sealed class MarketTrendAnalyticsMonitorTrend
  {
    public string Name { get; set; } = "";
    public int TrendMinutes { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public int? FundingLookbackMinutes { get; set; }
    public List<MarketTrendHistoryRequirement> HistoryRequirements { get; set; } = new List<MarketTrendHistoryRequirement>();
    public DateTimeOffset ExpectedClosedCandleTimeUtc { get; set; }
    public bool GlobalReturnsEvaluated { get; set; }
    public bool AssetReturnsEvaluated { get; set; }
    public int ValidGlobalReturnCount { get; set; }
    public int ValidAssetReturnCount { get; set; }
    public Dictionary<string, int> GlobalInvalidReturnReasons { get; set; } = new Dictionary<string, int>();
    public Dictionary<string, int> AssetInvalidReturnReasons { get; set; } = new Dictionary<string, int>();
    public List<string> GlobalSymbols { get; set; } = new List<string>();
    public List<string> AssetSymbols { get; set; } = new List<string>();
    public Dictionary<string, MetricDeltaObservation> VolumeDeltas { get; set; } = new Dictionary<string, MetricDeltaObservation>(StringComparer.OrdinalIgnoreCase);
    public SortedDictionary<int, MarketTrendMonitorDelta> DeltasByMinutes { get; set; } = new();
    public Dictionary<string, FeatureValueSnapshot> MarketMetrics { get; set; } =
      new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, FeatureValueSnapshot>> AssetMetrics { get; set; } =
      new Dictionary<string, Dictionary<string, FeatureValueSnapshot>>(StringComparer.OrdinalIgnoreCase);
  }

  // Publish only the evaluated differences. A null value denotes a requested
  // comparison with no usable result, as distinct from an unrequested metric.
  public sealed class MarketTrendMonitorDelta
  {
    public Dictionary<string, double?> MarketMetrics { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, double?>> AssetMetrics { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string metric, string symbol, out double? value)
    {
      value = null;
      string name = MarketTrendMetrics.Normalize(metric);
      if (!MarketTrendMetrics.TryGetScope(name, out var scope)) return false;
      if (!String.IsNullOrWhiteSpace(symbol) && scope != MarketTrendMetricScope.Global)
        return AssetMetrics.TryGetValue(symbol, out var market) && market.TryGetValue(name, out value);
      return MarketMetrics.TryGetValue(name, out value);
    }
  }
}
