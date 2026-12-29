using System;
using System.Globalization;
using System.IO;
using Core.Main;
using Core.MarketAnalyzer.MarketData;
using Newtonsoft.Json;

namespace Monitor._Internal
{
  internal static class AnalyticsDisplay
  {
    public static string DeltaLabel(int? minutes) =>
      minutes.HasValue ? $"Delta {minutes}m" : "Delta (trend period)";

    public static string DeltaValue(string metric, double? value) =>
      value is double number && Double.IsFinite(number)
        ? number.ToString("G8", CultureInfo.InvariantCulture) + MarketTrendMetricTriggerResolver.GetUnit(metric)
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
