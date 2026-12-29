using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Helper;
using Core.Main;
using Newtonsoft.Json;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// Persists the exact post-Phase-0 MarketTrend analytics runtime snapshot for the Monitor.
  /// Metric calculation and universe selection are completed before this exporter is called.
  /// </summary>
  public static class MarketTrendAnalyticsMonitorExporter
  {
    private const string SnapshotFileName = "MarketTrendAnalytics.json";

    public static void ClearSnapshot(LogHelper log)
    {
      try
      {
        string snapshotPath = GetSnapshotPath();
        if (File.Exists(snapshotPath))
        {
          File.Delete(snapshotPath);
        }
      }
      catch (Exception ex)
      {
        log?.DoLogWarn("BinanceFutures analytics - unable to clear stale Monitor metric snapshot. " + ex.Message);
      }
    }

    public static void SaveCurrentRuntimeSnapshot(LogHelper log)
    {
      Save(BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses, log);
    }

    public static void Save(
      IReadOnlyDictionary<string, MarketTrendAnalysisSnapshot> analyses,
      LogHelper log)
    {
      if (log == null)
      {
        return;
      }

      if (analyses == null || analyses.Count == 0)
      {
        ClearSnapshot(log);
        return;
      }

      try
      {
        MarketTrendAnalysisSnapshot[] validAnalyses = analyses.Values
          .Where(analysis => analysis != null)
          .ToArray();

        if (validAnalyses.Length == 0)
        {
          ClearSnapshot(log);
          return;
        }

        MarketTrendAnalyticsMonitorSnapshot monitorSnapshot = new MarketTrendAnalyticsMonitorSnapshot
        {
          TimestampUtc = validAnalyses.Max(analysis => analysis.CalculatedAtUtc)
        };

        foreach (MarketTrendAnalysisSnapshot analysis in validAnalyses
          .OrderBy(analysis => analysis.MarketTrendName, StringComparer.OrdinalIgnoreCase))
        {
          BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses.TryGetValue(analysis.MarketTrendName, out var delta);
          monitorSnapshot.Trends[analysis.MarketTrendName] = ToMonitorTrend(analysis, delta);
        }

        string snapshotPath = GetSnapshotPath();
        Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath));
        File.WriteAllText(snapshotPath, JsonConvert.SerializeObject(monitorSnapshot, Formatting.None));

        log.DoLogInfo(
          "BinanceFutures analytics - exact Monitor snapshot saved for " +
          monitorSnapshot.Trends.Count + " configured MarketTrend(s).");
      }
      catch (Exception ex)
      {
        ClearSnapshot(log);
        log.DoLogWarn("BinanceFutures analytics - unable to save Monitor metric snapshot. " + ex.Message);
      }
    }

    private static string GetSnapshotPath()
    {
      return Path.Combine(
        Directory.GetCurrentDirectory(),
        Constants.PTMagicPathData,
        SnapshotFileName);
    }

    public static MarketTrendAnalyticsMonitorTrend ToMonitorTrend(MarketTrendAnalysisSnapshot analysis,
      MarketTrendDeltaAnalysisSnapshot delta)
    {
      MarketTrendAnalyticsMonitorTrend result = new MarketTrendAnalyticsMonitorTrend
      {
        Name = analysis.MarketTrendName,
        TrendMinutes = analysis.TrendMinutes,
        FundingLookbackMinutes = analysis.FundingLookbackMinutes,
        HistoryRequirements = analysis.HistoryRequirements.ToList(),
        ExpectedClosedCandleTimeUtc = analysis.ExpectedClosedCandleTimeUtc,
        GlobalReturnsEvaluated = analysis.GlobalReturnsEvaluated,
        AssetReturnsEvaluated = analysis.AssetReturnsEvaluated,
        ValidGlobalReturnCount = analysis.ValidGlobalReturnCount,
        ValidAssetReturnCount = analysis.ValidAssetReturnCount,
        GlobalInvalidReturnReasons = analysis.GlobalInvalidReturnReasons.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
        AssetInvalidReturnReasons = analysis.AssetInvalidReturnReasons.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
        GlobalSymbols = analysis.GlobalSymbols.ToList(),
        AssetSymbols = analysis.AssetSymbols.ToList(),
        MarketMetrics = analysis.MarketMetrics.ToDictionary(
          pair => pair.Key,
          pair => pair.Value,
          StringComparer.OrdinalIgnoreCase)
      };

      foreach (KeyValuePair<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> asset in analysis.AssetMetrics)
      {
        result.AssetMetrics[asset.Key] = asset.Value.ToDictionary(
          pair => pair.Key,
          pair => pair.Value,
          StringComparer.OrdinalIgnoreCase);
      }

      if (delta != null)
      {
        AddDelta(analysis.TrendMinutes, delta);
        foreach (var lookback in delta.AdditionalLookbacks) AddDelta(lookback.Key, lookback.Value);
      }
      return result;

      void AddDelta(int minutes, MarketTrendDeltaAnalysisSnapshot comparison)
      {
        if (comparison == null || minutes <= 0 ||
            comparison.PreviousAsOfUtc != analysis.CalculatedAtUtc.AddMinutes(-minutes) ||
            (comparison.MarketMetrics.Count == 0 && comparison.AssetMetrics.Count == 0)) return;

        if (minutes == analysis.TrendMinutes)
          result.VolumeDeltas = comparison.MarketMetrics.Where(pair => VolumeDistributionCoverage.IsMetric(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        double? Value(MetricDeltaObservation observation) =>
          observation?.Delta is { IsValid: true, IsStale: false, Value: double number } feature &&
          feature.CalculatedAtUtc == analysis.CalculatedAtUtc && double.IsFinite(number) ? number : null;
        var values = new MarketTrendMonitorDelta();
        foreach (var metric in comparison.MarketMetrics) values.MarketMetrics[metric.Key] = Value(metric.Value);
        foreach (var asset in comparison.AssetMetrics)
          values.AssetMetrics[asset.Key] = asset.Value.ToDictionary(metric => metric.Key, metric => Value(metric.Value),
            StringComparer.OrdinalIgnoreCase);
        result.DeltasByMinutes[minutes] = values;
      }
    }
  }
}
