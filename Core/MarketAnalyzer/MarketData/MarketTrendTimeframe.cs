using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.ProfitTrailer;

namespace Core.MarketAnalyzer.MarketData
{
  public sealed class MarketTrendTimeframeIssue
  {
    public string TrendName { get; init; }
    public string Message { get; init; }
    public IReadOnlyList<string> GlobalSettings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SingleMarketSettings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<int> HeldDefenseLevels { get; init; } = Array.Empty<int>();
  }

  /// <summary>Exact source compatibility; never round or substitute a configured duration.</summary>
  public static class MarketTrendTimeframe
  {
    public const int DefaultSourceMinutes = 5;
    public static bool IsSupportedSource(int minutes) => minutes == 3 || minutes == 5;

    public static TimeSpan SourceInterval(int minutes)
    {
      if (!IsSupportedSource(minutes))
        throw new InvalidOperationException("MarketAnalyzer.CandleIntervalMinutes=" + minutes +
          " is invalid. Select 3 or 5 in settings.analyzer.json.");
      return TimeSpan.FromMinutes(minutes);
    }

    public static string Incompatibility(MarketTrend trend, TimeSpan interval)
    {
      if (trend == null) throw new ArgumentNullException(nameof(trend));
      if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
      double minutes = interval.TotalMinutes;
      if (trend.TrendMinutes > 0 && trend.TrendMinutes % minutes == 0) return null;
      string source = minutes.ToString("0.########", CultureInfo.InvariantCulture);
      double lower = Math.Floor(trend.TrendMinutes / minutes) * minutes;
      double upper = Math.Max(minutes, Math.Ceiling(trend.TrendMinutes / minutes) * minutes);
      string suggestions = lower > 0 && lower < upper
        ? lower.ToString("0.########", CultureInfo.InvariantCulture) + "m or " +
          upper.ToString("0.########", CultureInfo.InvariantCulture) + "m"
        : upper.ToString("0.########", CultureInfo.InvariantCulture) + "m";
      return "MarketTrend '" + (trend.Name ?? "(unnamed)") + "' (" + trend.TrendMinutes +
        "m) is INVALID for the selected " + source + "m OHLCV source. TrendMinutes must be a positive multiple of " +
        source + " (divisible by " + source + "). Suggested compatible durations: " + suggestions +
        ". Its measurements and dependent trigger conditions are unavailable.";
    }

    public static void Validate(MarketTrend trend, TimeSpan interval)
    {
      string reason = Incompatibility(trend, interval);
      if (reason != null) throw new InvalidOperationException(reason);
    }

    public static IReadOnlyList<MarketTrendTimeframeIssue> GetIssues(AnalyzerSettings settings)
    {
      var analyzer = settings?.MarketAnalyzer;
      if (analyzer?.MarketTrends == null || !IsSupportedSource(analyzer.CandleIntervalMinutes))
        return Array.Empty<MarketTrendTimeframeIssue>();
      var interval = SourceInterval(analyzer.CandleIntervalMinutes);
      var issues = new List<MarketTrendTimeframeIssue>();
      foreach (var trend in analyzer.MarketTrends.Where(t => t != null &&
        String.Equals(t.Platform, "Exchange", StringComparison.OrdinalIgnoreCase)))
      {
        string message = Incompatibility(trend, interval);
        if (message == null) continue;
        bool Refers(string name) => String.Equals(name, trend.Name, StringComparison.OrdinalIgnoreCase);
        bool UsesReading(IMetricTrigger trigger) => trigger != null && (Refers(trigger.MarketTrendName)
          || Refers(trigger.MinChangeFrom?.MarketTrendName) || Refers(trigger.MaxChangeFrom?.MarketTrendName));
        bool UsesFormula(Dictionary<string, object> pairs) => pairs?.Values.Any(value =>
          PairsMetricFormula.Parse(value) is { } formula && Refers(formula.Reading.Trend)) == true;
        bool MetricTrigger(Trigger trigger) => trigger != null && trigger.AgeDaysLowerThan <= 0 &&
          trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume && UsesReading(trigger);
        bool MetricOffTrigger(OffTrigger trigger) => trigger != null && trigger.HoursSinceTriggered <= 0 &&
          trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume && UsesReading(trigger);
        issues.Add(new MarketTrendTimeframeIssue
        {
          TrendName = trend.Name,
          Message = message,
          GlobalSettings = (settings.GlobalSettings ?? new List<GlobalSetting>())
            .Where(s => s != null && (s.Triggers?.Any(UsesReading) == true || UsesFormula(s.PairsProperties)))
            .Select(s => s.SettingName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
          SingleMarketSettings = (settings.SingleMarketSettings ?? new List<SingleMarketSetting>())
            .Where(s => s != null && (s.Triggers?.Any(MetricTrigger) == true ||
              s.OffTriggers?.Any(MetricOffTrigger) == true || UsesFormula(s.PairsProperties)))
            .Select(s => s.SettingName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
          HeldDefenseLevels = (settings.HeldMarketDefense ?? new List<HeldMarketDefenseRule>())
            .Where(s => s != null && s.Triggers?.Any(UsesReading) == true)
            .Select(s => s.Level).Distinct().ToArray()
        });
      }
      return issues.AsReadOnly();
    }
  }
}
