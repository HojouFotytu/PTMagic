using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.ProfitTrailer;

namespace Core.MarketAnalyzer.MarketData
{
  public static class MarketTrendDeltaSelection
  {
    public static bool IsDelta(string relation) =>
      String.Equals(relation?.Trim(), Constants.MarketTrendRelationDelta, StringComparison.OrdinalIgnoreCase);

    public static bool IsScaled(string relation) =>
      String.Equals(relation?.Trim(), "DeltaScaled", StringComparison.OrdinalIgnoreCase);

    public static bool IsAcceleration(string relation) =>
      String.Equals(relation?.Trim(), "DeltaAcceleration", StringComparison.OrdinalIgnoreCase);

    public static bool IsDeltaRelation(string relation) =>
      IsDelta(relation) || IsScaled(relation) || IsAcceleration(relation);

    public static IReadOnlyCollection<string> Select(
      MarketTrend trend, AnalyzerSettings settings) =>
      LongestLookbacks(GroupByLookback(trend, settings)).Keys.OrderBy(metric => metric,
        StringComparer.OrdinalIgnoreCase).ToArray();

    // A raid needs one historical analysis per distinct (trend, offset), even
    // when many settings, symbols, formula targets and bounds share the reading.
    public static IReadOnlyDictionary<int, IReadOnlyCollection<string>> GroupByLookback(
      MarketTrend trend, AnalyzerSettings settings) => GroupByLookback(trend, settings, out _);

    public static IReadOnlyDictionary<int, IReadOnlyCollection<string>> GroupByLookback(
      MarketTrend trend, AnalyzerSettings settings,
      out (string Metric, int Lookback, int Reference, bool Asset)[] scaled)
    {
      scaled = Array.Empty<(string, int, int, bool)>();
      if (trend == null || settings == null)
        return new Dictionary<int, IReadOnlyCollection<string>>();
      HashSet<(string, int, int, bool)> scales = null;
      var groups = new Dictionary<int, HashSet<string>>();
      var enabled = new HashSet<string>(MarketTrendMetricSelection.Select(trend, settings),
        StringComparer.OrdinalIgnoreCase);

      void Add(string metric, int offset)
      {
        if (!groups.TryGetValue(offset, out var requested))
          groups[offset] = requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        requested.Add(metric);
      }

      bool UsesTrend(string name) => String.Equals(trend.Name, name, StringComparison.OrdinalIgnoreCase);

      void Request(MetricReadingRequest reading, bool sms)
      {
        if (!IsDeltaRelation(reading.Relation)) return;
        string metric = MarketTrendMetrics.Normalize(reading.Metric);
        // A recalculation with today's population cannot reproduce recorded events.
        if (!enabled.Contains(metric) || !MarketTrendMetrics.TryGetScope(metric, out var scope)
          || BreadthExtremeHistory.Recorded(metric)) return;
        int minutes = reading.EffectiveLookback(trend);
        Add(metric, minutes);
        if (IsScaled(reading.Relation))
        {
          scales ??= new();
          scales.Add((metric, minutes, checked((int)reading.EffectiveReference(trend)),
            sms && scope != MarketTrendMetricScope.Global));
        }
        if (IsAcceleration(reading.Relation) && reading.LongLookback is int longer)
          Add(metric, longer);
      }

      void Collect<T>(List<T> triggers, bool sms) where T : MetricTrigger
      {
        if (triggers == null) return;
        foreach (var trigger in triggers)
        {
          if (trigger == null || (sms && (trigger is Trigger { AgeDaysLowerThan: > 0 }
            || trigger is OffTrigger { HoursSinceTriggered: > 0 } || trigger.Min24hVolume > 0
            || trigger.Max24hVolume < Constants.Max24hVolume))) continue;
          if (UsesTrend(trigger.MarketTrendName))
            Request(MetricReadingRequest.From(trigger), sms);
          if (trigger.MinChangeFrom is MetricBound min && UsesTrend(min.MarketTrendName))
            Request(MetricReadingRequest.From(min), sms && String.IsNullOrWhiteSpace(min.Scope));
          if (trigger.MaxChangeFrom is MetricBound max && UsesTrend(max.MarketTrendName))
            Request(MetricReadingRequest.From(max), sms && String.IsNullOrWhiteSpace(max.Scope));
        }
      }

      void Formulas(Dictionary<string, object> pairs, bool sms)
      {
        if (pairs == null) return;
        foreach (var value in pairs.Values)
          if (value is string text && text.Contains(".Delta", StringComparison.OrdinalIgnoreCase)
            && PairsMetricFormula.Parse(text) is { } formula && UsesTrend(formula.Reading.Trend))
            Request(formula.Reading, sms);
      }

      foreach (var setting in settings.GlobalSettings ?? new List<GlobalSetting>())
      {
        Collect(setting?.Triggers, false);
        Formulas(setting?.PairsProperties, false);
      }
      foreach (var rule in settings.HeldMarketDefense ?? new List<HeldMarketDefenseRule>())
        Collect(rule?.Triggers, false);
      foreach (var setting in settings.SingleMarketSettings ?? new List<SingleMarketSetting>())
      {
        Collect(setting?.Triggers, true);
        Collect(setting?.OffTriggers, true);
        Formulas(setting?.PairsProperties, true);
      }
      if (scales != null) scaled = scales.ToArray();
      return groups.ToDictionary(group => group.Key, group => (IReadOnlyCollection<string>)
        group.Value.OrderBy(metric => metric, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static IEnumerable<(string Metric, int Lookback, int Reference, bool Asset)> ScaledRequests(
      MarketTrend trend, AnalyzerSettings settings)
    {
      GroupByLookback(trend, settings, out var scaled);
      return scaled;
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
