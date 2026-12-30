using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;
using static Core.MarketAnalyzer.MarketData.MarketTrendMetrics;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// Both derived relations consume the same pinned Delta observations as plain
  /// triggers. No extra candle analysis, exchange requests or trigger-specific state.
  /// </summary>
  public static class DerivedDeltaEngine
  {
    // Rolling prices renew every source close, even when an ATR denominator is
    // unchanged. Settled funding follows observed settlements, not a candle clock.
    internal static int CadenceMinutes(MarketTrend trend, string metric, int sourceMinutes)
    {
      metric = Normalize(metric);
      if (FuturesFundingFeatureEngine.IsSettledMetric(metric)) return 0;
      if (MarketContextComparisons.IsMetric(metric))
      {
        MarketContextComparisons.Describe(trend, metric, out _, out bool aligned, out _);
        return aligned ? trend.TrendMinutes : sourceMinutes;
      }
      bool period = metric is ATRP or MedianATRP or VolatilityBreadth or MedianATRPRatioToPrior
        or TradeCountExpansion or MedianTradeCountExpansion or AverageTradeSizeChange or MedianAverageTradeSizeChange
        or VolumeExpansion or MedianVolumeExpansion or VolumeExpansionBreadth or StrongVolumeExpansionBreadth
        or CorrelationToBTC or MeanCorrelationToBTC or MedianCorrelationToBTC
        || ContextualMarketMetrics.IsMetric(metric) || VolumeDistributionCoverage.IsMetric(metric)
        || TakerFlowFeatureEngine.IsMetric(metric) || TakerFlowFeatureEngine.IsGlobalMetric(metric)
        || FlowPriceConfirmationEngine.IsAssetMetric(metric) || FlowPriceConfirmationEngine.IsGlobalMetric(metric);
      return period ? trend.TrendMinutes : sourceMinutes;
    }

    public static void PrepareScaled(MarketTrend trend, MarketTrendDeltaAnalysisSnapshot deltas,
      IEnumerable<(string Metric, int Lookback, int Reference, bool Asset)> requests,
      TimeSpan interval, string directory, string identity)
    {
      if (deltas == null || requests == null) return;
      foreach (var group in requests.GroupBy(r => (Metric: Normalize(r.Metric), r.Lookback, r.Asset)))
      {
        var (metric, lookback, asset) = group.Key;
        var selected = deltas;
        if (selected.LookbackMinutes != lookback && !deltas.AdditionalLookbacks.TryGetValue(lookback, out selected)) continue;
        var observations = new Dictionary<string, MetricDeltaObservation>(StringComparer.OrdinalIgnoreCase);
        if (asset)
        {
          foreach (var market in selected.AssetMetrics)
            if (market.Value.TryGetValue(metric, out var reading) && Usable(reading))
              observations.Add(market.Key, reading);
        }
        else if (selected.MarketMetrics.TryGetValue(metric, out var global) && Usable(global))
          observations.Add("", global);
        if (observations.Count == 0) continue;

        var references = group.Select(r => r.Reference).Distinct().ToArray();
        int cadence = CadenceMinutes(trend, metric, (int)interval.TotalMinutes);
        try
        {
          ScaledDeltaHistory.Update(directory, identity, trend, interval, metric, lookback, asset, observations,
            references, cadence);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
          foreach (var reading in observations.Values)
            foreach (int length in references)
              (reading.Scales ??= new())[length] = (null, "DeltaScaled history unavailable: " + error.Message);
        }
      }
    }

    internal static DateTimeOffset? Close(FeatureValueSnapshot reading) =>
      reading?.ReturnCloseUtc ?? reading?.SourceDataTimestampUtc;

    private static bool Valid(FeatureValueSnapshot reading) => reading is { IsValid: true, IsStale: false }
      && reading.Value.HasValue && double.IsFinite(reading.Value.Value);

    private static bool Usable(MetricDeltaObservation reading) =>
      Valid(reading?.Delta) && Valid(reading.Current) && Valid(reading.Previous)
      && Close(reading.Current) > Close(reading.Previous);

    public static bool TryGet(MarketTrendDeltaAnalysisSnapshot deltas, string metric, string symbol,
      string relation, int lookback, int? reference, int? longLookback,
      out double value, out string error, out double? plain, out double? usual)
    {
      value = 0;
      plain = usual = null;
      metric = Normalize(metric);
      error = "Delta observation unavailable.";
      if (deltas == null || lookback <= 0 || BreadthExtremeHistory.Recorded(metric) ||
          !deltas.TryGet(metric, symbol, out var recent, lookback)) return false;
      if (!Usable(recent))
      {
        if (!string.IsNullOrEmpty(recent?.Delta?.InvalidReason)) error = recent.Delta.InvalidReason;
        return false;
      }
      plain = recent.Delta.Value;
      double result;
      if (MarketTrendDeltaSelection.IsScaled(relation))
      {
        long minutes = reference ?? (24L * lookback);
        error = "DeltaScaled requires a valid reference history.";
        if (minutes <= 0 || minutes > int.MaxValue || recent.Scales == null ||
          !recent.Scales.TryGetValue((int)minutes, out var scale)) return false;
        usual = scale.Usual;
        if (!(usual > 0))
        {
          error = scale.Error;
          return false;
        }
        result = plain.Value / usual.Value;
      }
      else if (MarketTrendDeltaSelection.IsAcceleration(relation))
      {
        error = "DeltaAcceleration requires a valid longer Delta.";
        if (longLookback is not int longer || longer <= lookback ||
            !deltas.TryGet(metric, symbol, out var earlier, longer) || !Usable(earlier)) return false;
        // The two Deltas must share one endpoint. Two valid comparisons can
        // still refer to the same previous funding settlement or period close.
        error = "DeltaAcceleration requires three distinct ordered observations.";
        if (Close(earlier.Current) != Close(recent.Current) ||
            Close(earlier.Previous) >= Close(recent.Previous)) return false;
        if (VolumeDistributionCoverage.IsMetric(metric))
        {
          // Delta matches both endpoints to a common volume cohort. Different
          // offsets can select different sets despite identical coverage counts.
          var shortSet = recent.Current.VolumeCoverage?.ValidAssets;
          var longSet = earlier.Current.VolumeCoverage?.ValidAssets;
          error = "DeltaAcceleration requires matching volume populations.";
          if (shortSet == null || longSet == null ||
              !shortSet.SequenceEqual(longSet, StringComparer.OrdinalIgnoreCase)) return false;
        }
        result = plain.Value - (earlier.Delta.Value.Value - plain.Value) * lookback / (longer - lookback);
      }
      else
      {
        error = "Unknown derived Delta relation.";
        return false;
      }

      error = "Nonfinite derived Delta.";
      if (!double.IsFinite(result)) return false;
      value = result;
      error = "";
      return true;
    }
  }
}
