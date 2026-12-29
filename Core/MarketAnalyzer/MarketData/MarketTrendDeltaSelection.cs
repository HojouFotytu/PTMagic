using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// Delta is a relation on an existing metric, not a new registry entry.
  /// Resolve only the metric dependencies actually referenced by numeric triggers.
  /// </summary>
  public static class MarketTrendDeltaSelection
  {
    public static bool IsDelta(string relation) =>
      String.Equals(relation?.Trim(), Constants.MarketTrendRelationDelta,
        StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyCollection<string> Select(
      MarketTrend trend, AnalyzerSettings settings) =>
      LongestLookbacks(GroupByLookback(trend, settings)).Keys.OrderBy(metric => metric,
        StringComparer.OrdinalIgnoreCase).ToArray();

    // A raid needs one historical analysis per distinct (trend, offset), even
    // when many settings, symbols and trigger bounds refer to the same metric.
    public static IReadOnlyDictionary<int, IReadOnlyCollection<string>> GroupByLookback(
      MarketTrend trend, AnalyzerSettings settings)
    {
      var groups = new Dictionary<int, HashSet<string>>();
      if (trend == null || settings == null)
        return new Dictionary<int, IReadOnlyCollection<string>>();
      var enabled = new HashSet<string>(MarketTrendMetricSelection.Select(trend, settings),
        StringComparer.OrdinalIgnoreCase);

      void Request(string name, string relation, string metric, int? minutes)
      {
        if (!IsDelta(relation) || !String.Equals(trend.Name, name, StringComparison.OrdinalIgnoreCase)) return;
        metric = MarketTrendMetrics.Normalize(metric);
        // A recalculation with today's population cannot reproduce recorded events.
        if (!enabled.Contains(metric) || !MarketTrendMetrics.IsKnown(metric) ||
            BreadthExtremeHistory.Recorded(metric)) return;
        int offset = minutes ?? trend.TrendMinutes;
        if (!groups.TryGetValue(offset, out var requested))
          groups[offset] = requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        requested.Add(metric);
      }

      void Collect(List<Trigger> triggers, bool sms)
      {
        if (triggers == null) return;
        foreach (var trigger in triggers)
          if (trigger != null && (!sms || (trigger.AgeDaysLowerThan <= 0 &&
              trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume)))
            Request(trigger.MarketTrendName, trigger.MarketTrendRelation, trigger.Metric, trigger.DeltaLookbackMinutes);
      }

      foreach (var setting in settings.GlobalSettings ?? new List<GlobalSetting>())
        Collect(setting?.Triggers, false);
      foreach (var rule in settings.HeldMarketDefense ?? new List<HeldMarketDefenseRule>())
        Collect(rule?.Triggers, false);
      foreach (var setting in settings.SingleMarketSettings ?? new List<SingleMarketSetting>())
      {
        Collect(setting?.Triggers, true);
        foreach (var trigger in setting?.OffTriggers ?? new List<OffTrigger>())
          if (trigger != null && trigger.HoursSinceTriggered <= 0 &&
              trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume)
            Request(trigger.MarketTrendName, trigger.MarketTrendRelation, trigger.Metric, trigger.DeltaLookbackMinutes);
      }

      return groups.ToDictionary(group => group.Key, group => (IReadOnlyCollection<string>)
        group.Value.OrderBy(metric => metric, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static IReadOnlyDictionary<string, int> LongestLookbacks(
      IReadOnlyDictionary<int, IReadOnlyCollection<string>> groups)
    {
      var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
      foreach (var group in groups)
        foreach (string metric in group.Value)
          if (!result.TryGetValue(metric, out int longest) || group.Key > longest)
            result[metric] = group.Key;
      return result;
    }
  }
}
