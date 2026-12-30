using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  public sealed class MetricDeltaObservation
  {
    public FeatureValueSnapshot Current { get; init; }
    public FeatureValueSnapshot Previous { get; init; }
    public FeatureValueSnapshot Delta { get; init; }
    internal bool UsesReturnClose { get; init; }
    // Populated once, before the raid snapshot is published, and only on
    // observations actually requested as DeltaScaled.
    internal Dictionary<int, (double? Usual, string Error)> Scales { get; set; }
    public DateTimeOffset? PreviousSourceDataTimestampUtc =>
      UsesReturnClose ? Previous?.ReturnCloseUtc : Previous?.SourceDataTimestampUtc;
  }

  public sealed class MarketTrendDeltaAnalysisSnapshot
  {
    public string MarketTrendName { get; init; } = "";
    public int LookbackMinutes { get; init; }
    // The root holds the legacy trend-length comparison, if requested.
    // A missing offset must never fall back to that comparison.
    public IReadOnlyDictionary<int, MarketTrendDeltaAnalysisSnapshot> AdditionalLookbacks { get; internal set; } =
      new Dictionary<int, MarketTrendDeltaAnalysisSnapshot>();
    public DateTimeOffset PreviousAsOfUtc { get; init; }
    internal MarketTrendAnalysisSnapshot PreviousAnalysis { get; init; }
    public IReadOnlyDictionary<string, MetricDeltaObservation> MarketMetrics { get; init; } =
      new Dictionary<string, MetricDeltaObservation>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>> AssetMetrics { get; init; } =
      new Dictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>>(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string metric, string marketSymbol, out MetricDeltaObservation observation,
      int? deltaLookbackMinutes = null)
    {
      observation = null;
      if (deltaLookbackMinutes is int minutes && minutes != LookbackMinutes)
        return AdditionalLookbacks.TryGetValue(minutes, out var selected) &&
          selected.TryGet(metric, marketSymbol, out observation);
      if (!MarketTrendMetrics.TryGetScope(metric, out MarketTrendMetricScope scope))
        return false;
      if (!String.IsNullOrWhiteSpace(marketSymbol) &&
        (scope == MarketTrendMetricScope.Asset || scope == MarketTrendMetricScope.Both))
        return AssetMetrics.TryGetValue(marketSymbol,
          out IReadOnlyDictionary<string, MetricDeltaObservation> asset) &&
          asset.TryGetValue(metric, out observation);
      if (scope == MarketTrendMetricScope.Global || scope == MarketTrendMetricScope.Both)
        return MarketMetrics.TryGetValue(metric, out observation);
      return false;
    }
  }

  /// <summary>
  /// Change the observation time without changing the underlying metric.
  /// Completed-period metrics must resolve to distinct source observations.
  /// The historical calculation reuses the CURRENT frozen eligible population,
  /// preventing membership changes from masquerading as metric changes.
  /// </summary>
  public static class MarketTrendDeltaEngine
  {
    public static MarketTrendDeltaAnalysisSnapshot CalculateGroups(
      MarketTrend trend, IReadOnlyDictionary<int, IReadOnlyCollection<string>> groups,
      MarketTrendAnalysisSnapshot current, MarketDataStore store, TimeSpan interval,
      string benchmarkSymbol = "BTCUSDT", int? configuredStoreDataMaxHours = null,
      string exchangeName = "BinanceFutures", FuturesFundingDataService fundingData = null,
      Func<string, DateTimeOffset?> onboardDate = null)
    {
      MarketTrendDeltaAnalysisSnapshot primary = null;
      var additional = new Dictionary<int, MarketTrendDeltaAnalysisSnapshot>();
      foreach (var group in groups)
      {
        var comparison = Calculate(trend, group.Value, current, store, interval, benchmarkSymbol,
          configuredStoreDataMaxHours, exchangeName, fundingData, onboardDate, group.Key);
        if (group.Key == trend.TrendMinutes) primary = comparison;
        else additional.Add(group.Key, comparison);
      }

      primary ??= new MarketTrendDeltaAnalysisSnapshot
      {
        MarketTrendName = trend.Name, LookbackMinutes = trend.TrendMinutes
      };
      primary.AdditionalLookbacks = new ReadOnlyDictionary<int, MarketTrendDeltaAnalysisSnapshot>(additional);
      return primary;
    }

    public static MarketTrendDeltaAnalysisSnapshot Calculate(
      MarketTrend trend,
      IReadOnlyCollection<string> requestedMetrics,
      MarketTrendAnalysisSnapshot current,
      MarketDataStore store,
      TimeSpan interval,
      string benchmarkSymbol = "BTCUSDT",
      int? configuredStoreDataMaxHours = null,
      string exchangeName = "BinanceFutures",
      FuturesFundingDataService fundingData = null, Func<string, DateTimeOffset?> onboardDate = null,
      int? deltaLookbackMinutes = null)
    {
      if (trend == null) throw new ArgumentNullException(nameof(trend));
      if (current == null) throw new ArgumentNullException(nameof(current));
      if (store == null) throw new ArgumentNullException(nameof(store));
      MarketTrendTimeframe.Validate(trend, interval);
      var requested = (requestedMetrics ?? Array.Empty<string>())
        .Select(MarketTrendMetrics.Normalize).Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(MarketTrendMetrics.IsKnown).ToArray();
      onboardDate ??= String.Equals(exchangeName, "BinanceFutures", StringComparison.OrdinalIgnoreCase)
        ? (Func<string, DateTimeOffset?>)Core.MarketAnalyzer.BinanceFuturesMarketUniverse.GetOnboardDateUtc : null;
      int minutes = deltaLookbackMinutes ?? trend.TrendMinutes;
      if (minutes <= 0) throw new ArgumentOutOfRangeException(nameof(deltaLookbackMinutes));
      if (TimeSpan.FromMinutes(minutes).Ticks % interval.Ticks != 0 &&
          requested.Any(metric => !FuturesFundingFeatureEngine.IsSettledMetric(metric)))
        throw new ArgumentException("Delta lookback must align with the candle interval.", nameof(deltaLookbackMinutes));
      DateTimeOffset previousAsOfUtc = current.CalculatedAtUtc.AddMinutes(-minutes);

      MarketTrendAnalysisSnapshot previous = requested.Length == 0 ? null
        : MarketTrendAnalyticsEngine.Calculate(
          trend, current.GlobalSymbols, current.AssetSymbols, store, interval,
          previousAsOfUtc, requested, benchmarkSymbol, configuredStoreDataMaxHours,
          exchangeName, fundingData, onboardDate: onboardDate);

      var global = new Dictionary<string, MetricDeltaObservation>(StringComparer.OrdinalIgnoreCase);
      var assets = new Dictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>>(StringComparer.OrdinalIgnoreCase);

      string[] eligible = current.GlobalSymbols.ToArray();
      var volumeMetrics = requested.Where(VolumeDistributionCoverage.IsMetric).ToArray();
      if (volumeMetrics.Length > 0)
      {
        var now = VolumeDistributionCoverage.Read(eligible, trend, store, interval, current.CalculatedAtUtc);
        var prior = VolumeDistributionCoverage.Read(eligible, trend, store, interval, previousAsOfUtc);
        var matched = new HashSet<string>(eligible.Where(s => VolumeDistributionCoverage.Usable(now[s]) &&
          VolumeDistributionCoverage.Usable(prior[s])), StringComparer.OrdinalIgnoreCase);
        var nowReferences = VolumeDistributionCoverage.References(eligible, now, matched, trend, store, interval, current.CalculatedAtUtc);
        var priorReferences = VolumeDistributionCoverage.References(eligible, prior, matched, trend, store, interval, previousAsOfUtc);
        var nowEvidence = VolumeDistributionCoverage.ListingEvidence(eligible, now, matched, trend, store, interval, current.CalculatedAtUtc, onboardDate);
        var priorEvidence = VolumeDistributionCoverage.ListingEvidence(eligible, prior, matched, trend, store, interval, previousAsOfUtc, onboardDate);
        string quote = benchmarkSymbol.StartsWith("BTC", StringComparison.OrdinalIgnoreCase) ? benchmarkSymbol.Substring(3) : "USDT";
        foreach (string metric in volumeMetrics)
          global[metric] = Compare(
            VolumeDistributionCoverage.Calculate(metric, trend, eligible, now, matched, nowReferences, current.CalculatedAtUtc, quote, nowEvidence),
            VolumeDistributionCoverage.Calculate(metric, trend, eligible, prior, matched, priorReferences, previousAsOfUtc, quote, priorEvidence),
            current.CalculatedAtUtc);
      }

      foreach (string metric in requested)
      {
        if (!MarketTrendMetrics.TryGetScope(metric, out MarketTrendMetricScope scope))
          continue;
        if (scope == MarketTrendMetricScope.Global || scope == MarketTrendMetricScope.Both)
        {
          if (!VolumeDistributionCoverage.IsMetric(metric)) global[metric] = Compare(
            GetFeature(current, metric, null), GetFeature(previous, metric, null),
            current.CalculatedAtUtc);
        }
        if (scope == MarketTrendMetricScope.Asset || scope == MarketTrendMetricScope.Both)
        {
          foreach (string symbol in current.AssetSymbols)
          {
            if (!assets.TryGetValue(symbol, out IReadOnlyDictionary<string, MetricDeltaObservation> existing))
              existing = new ReadOnlyDictionary<string, MetricDeltaObservation>(
                new Dictionary<string, MetricDeltaObservation>(StringComparer.OrdinalIgnoreCase));
            var values = new Dictionary<string, MetricDeltaObservation>(
              existing, StringComparer.OrdinalIgnoreCase);
            values[metric] = Compare(
              GetFeature(current, metric, symbol), GetFeature(previous, metric, symbol),
              current.CalculatedAtUtc);
            assets[symbol] = new ReadOnlyDictionary<string, MetricDeltaObservation>(values);
          }
        }
      }

      return new MarketTrendDeltaAnalysisSnapshot
      {
        MarketTrendName = trend.Name,
        LookbackMinutes = minutes,
        PreviousAsOfUtc = previousAsOfUtc,
        PreviousAnalysis = previous,
        MarketMetrics = new ReadOnlyDictionary<string, MetricDeltaObservation>(global),
        AssetMetrics = new ReadOnlyDictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>>(assets)
      };
    }

    public static MetricDeltaObservation Compare(
      FeatureValueSnapshot current, FeatureValueSnapshot previous, DateTimeOffset asOfUtc)
    {
      string invalid = "";
      bool IsUsable(FeatureValueSnapshot item) =>
        item != null && item.IsValid && !item.IsStale &&
        item.Value.HasValue && double.IsFinite(item.Value.Value);

      // A shared ATR timestamp does not imply a shared rolling return.
      // Only use distinct, verified price closes, never the raid clock.
      bool useReturnClose = current?.SourceDataTimestampUtc == previous?.SourceDataTimestampUtc &&
        current?.ReturnCloseUtc > previous?.ReturnCloseUtc;
      if (!IsUsable(current))
        invalid = "Current measurement is unavailable: " +
          (current?.InvalidReason ?? "missing source value.");
      else if (!IsUsable(previous))
        invalid = "Previous measurement is unavailable: " +
          (previous?.InvalidReason ?? "missing historical source value.");
      else if (!current.SourceDataTimestampUtc.HasValue ||
        !previous.SourceDataTimestampUtc.HasValue)
        invalid = "Delta requires exact source timestamps for both observations.";
      else if (!useReturnClose && previous.SourceDataTimestampUtc.Value >= current.SourceDataTimestampUtc.Value)
        invalid = "Delta cannot compare repeated or out-of-order source observations.";

      double? difference = null;
      if (invalid.Length == 0)
      {
        double value = current.Value.Value - previous.Value.Value;
        if (!double.IsFinite(value))
          invalid = "Delta subtraction produced a nonfinite value.";
        else
          difference = value;
      }
      return new MetricDeltaObservation
      {
        UsesReturnClose = useReturnClose,
        Current = current,
        Previous = previous,
        Delta = new FeatureValueSnapshot
        {
          Value = difference,
          IsValid = difference.HasValue,
          IsStale = current?.IsStale == true || previous?.IsStale == true,
          CalculatedAtUtc = asOfUtc,
          SourceDataTimestampUtc = useReturnClose ? current.ReturnCloseUtc : current?.SourceDataTimestampUtc,
          SampleCount = current?.SampleCount ?? 0,
          EligibleSampleCount = current?.EligibleSampleCount,
          CoveragePercent = current?.CoveragePercent,
          VolumeCoverage = current?.VolumeCoverage,
          PreviousVolumeCoverage = previous?.VolumeCoverage,
          InvalidReason = invalid
        }
      };
    }

    private static FeatureValueSnapshot GetFeature(
      MarketTrendAnalysisSnapshot analysis, string metric, string symbol)
    {
      if (analysis == null) return null;
      if (symbol != null)
        return analysis.AssetMetrics.TryGetValue(symbol,
          out IReadOnlyDictionary<string, FeatureValueSnapshot> values) &&
          values.TryGetValue(metric, out FeatureValueSnapshot asset) ? asset : null;
      return analysis.MarketMetrics.TryGetValue(metric, out FeatureValueSnapshot global) ? global : null;
    }
  }
}
