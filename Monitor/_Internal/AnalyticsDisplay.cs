using System;
using System.Globalization;
using System.IO;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Newtonsoft.Json;

namespace Monitor._Internal
{
  internal static class AnalyticsDisplay
  {
    public static string DeltaLabel(int? minutes) =>
      minutes.HasValue ? $"Delta {minutes}m" : "Delta (trend period)";

    public static string ReadingLabel(string relation, int? lookback, int? reference, int? longLookback)
    {
      if (MarketTrendDeltaSelection.IsDelta(relation)) return DeltaLabel(lookback);
      string length = lookback.HasValue ? lookback + "m" : "(trend period)";
      if (MarketTrendDeltaSelection.IsScaled(relation))
        return $"DeltaScaled {length} (reference " + (reference.HasValue ? reference + "m" : "24 × length") + ")";
      if (MarketTrendDeltaSelection.IsAcceleration(relation))
        return $"DeltaAcceleration {length} / {longLookback}m";
      return relation;
    }

    public static string ReadingTooltip(GlobalSettingTriggerSummary reading) =>
      String.IsNullOrWhiteSpace(reading.ComparisonDetail) ? reading.UnavailableReason :
      String.IsNullOrWhiteSpace(reading.UnavailableReason) ? reading.ComparisonDetail :
        reading.ComparisonDetail + Environment.NewLine + reading.UnavailableReason;

    public static string DeltaValue(string metric, double? value, string relation = null) =>
      value is double number && Double.IsFinite(number)
        ? number.ToString("G8", CultureInfo.InvariantCulture) +
          (MarketTrendDeltaSelection.IsScaled(relation) ? "x" : MarketTrendMetricTriggerResolver.GetUnit(metric))
        : "UNAVAILABLE";

    public static MarketTrendAnalyticsMonitorSnapshot ReadSnapshot(string basePath, out string error)
    {
      string path = Path.Combine(basePath, Constants.PTMagicPathData, "MarketTrendAnalytics.json");
      error = "";
      if (!File.Exists(path))
      {
        error = "No MarketTrend analytics snapshot has been written yet. Run the Analyzer with one or more MarketTrend Metrics enabled.";
        return null;
      }
      try
      {
        return JsonConvert.DeserializeObject<MarketTrendAnalyticsMonitorSnapshot>(File.ReadAllText(path));
      }
      catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
      {
        error = "Unable to read MarketTrendAnalytics.json: " + ex.Message;
        return null;
      }
    }
  }
}
