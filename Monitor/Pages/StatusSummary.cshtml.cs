using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Core.Main;
using Core.Helper;
using Core.Main.DataObjects;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Monitor._Internal;

namespace Monitor.Pages
{
  public class StatusSummaryModel : _Internal.BasePageModelSecure
  {
    public List<string> MarketsWithSingleSettings = new List<string>();
    public string SettingsDistribution24hChartDataJSON = "";
    public string SettingsDistribution3dChartDataJSON = "";
    private Dictionary<string, string> settingsChartColors = new Dictionary<string, string>();
    public ProfitTrailerData PTData = null;
    public MiscData MiscData { get; set; }

    public void OnGet()
    {
      base.Init();

      BindData();
    }

    private void BindData()
    {
      PTData = this.PtDataObject;
      MiscData = this.PTData.Misc;
      BuildMarketsWithSingleSettings();
      BuildChartColors();
      BuildSettingsDistributionCharts(DateTime.UtcNow);
    }

    public sealed class GlobalSettingLogMetricEntry
    {
      public string Text { get; set; } = "";
      public bool TriggerConditionTrue { get; set; } = false;
      public bool IsUnavailable { get; set; } = false;
      public string Tooltip { get; set; } = "";
    }

    public List<GlobalSettingLogMetricEntry> GetGlobalSettingLogMetrics(GlobalSettingSummary summary)
    {
      List<GlobalSettingLogMetricEntry> entries = new List<GlobalSettingLogMetricEntry>();
      if (summary == null)
      {
        return entries;
      }

      List<GlobalSettingTriggerSummary> triggerDetails = (summary.TriggerDetails
        ?? new List<GlobalSettingTriggerSummary>())
        .Where(trigger => trigger != null)
        .ToList();
      List<GlobalSettingMetricSummary> metricSnapshots = (summary.MarketMetricSnapshots
        ?? new List<GlobalSettingMetricSummary>())
        .Where(metric => metric != null)
        .ToList();

      bool IsPriceTrend(string metric)
      {
        return String.Equals(MarketTrendMetrics.Normalize(metric),
          MarketTrendMetrics.PriceTrend, StringComparison.OrdinalIgnoreCase);
      }

      bool IsExplicitMetricTrigger(GlobalSettingTriggerSummary trigger)
      {
        return trigger.MetricWasExplicit
          || (!String.IsNullOrWhiteSpace(trigger.Metric) && !IsPriceTrend(trigger.Metric));
      }

      string MetricKey(string trendName, string metricName)
      {
        return (trendName ?? "").Trim().ToUpperInvariant() + "\u001f"
          + MarketTrendMetrics.Normalize(metricName).ToUpperInvariant();
      }

      // A single absolute snapshot can correspond to several independent
      // comparisons. Only the activation details contain their actual results.
      bool IsComparison(GlobalSettingTriggerSummary trigger) =>
        MarketTrendDeltaSelection.IsDeltaRelation(trigger.MarketTrendRelation)
        || !String.IsNullOrWhiteSpace(trigger.ComparisonDetail);

      var comparisons = triggerDetails.Where(IsComparison).ToList();
      var comparisonKeys = new HashSet<string>(comparisons.Select(trigger => MetricKey(trigger.MarketTrendName, trigger.Metric)));
      foreach (var group in comparisons.GroupBy(trigger => (MetricKey(trigger.MarketTrendName, trigger.Metric),
        trigger.MarketTrendRelation?.ToUpperInvariant(), trigger.DeltaLookbackMinutes, trigger.DeltaReferenceMinutes,
        trigger.DeltaLongLookbackMinutes, trigger.ComparisonDetail)))
      {
        var detail = group.First();
        entries.Add(new GlobalSettingLogMetricEntry
        {
          Text = SystemHelper.SplitCamelCase(detail.MarketTrendName) + " / " +
            SystemHelper.SplitCamelCase(MarketTrendMetrics.Normalize(detail.Metric)) + " " +
            AnalyticsDisplay.ReadingLabel(detail.MarketTrendRelation, detail.DeltaLookbackMinutes,
              detail.DeltaReferenceMinutes, detail.DeltaLongLookbackMinutes) + ": " +
            AnalyticsDisplay.DeltaValue(detail.Metric, detail.Value, detail.MarketTrendRelation),
          TriggerConditionTrue = group.Any(trigger => String.Equals(trigger.Result, "TRUE", StringComparison.OrdinalIgnoreCase)),
          IsUnavailable = !detail.Value.HasValue,
          Tooltip = AnalyticsDisplay.ReadingTooltip(detail)
        });
      }
      triggerDetails.RemoveAll(IsComparison);
      // For mixed metrics use individual trigger details below instead of the
      // snapshot's combined highlight.
      metricSnapshots.RemoveAll(metric => comparisonKeys.Contains(MetricKey(metric.MarketTrendName, metric.Metric)));

      bool hasExplicitMetricReferences = triggerDetails.Any(IsExplicitMetricTrigger)
        || metricSnapshots.Any(metric => metric.UsedInTriggerSet && !IsPriceTrend(metric.Metric));

      List<GlobalSettingTriggerSummary> explicitMetricTriggers = triggerDetails
        .Where(IsExplicitMetricTrigger)
        .ToList();
      List<GlobalSettingTriggerSummary> legacyTrendTriggers = triggerDetails
        .Where(trigger => !IsExplicitMetricTrigger(trigger)
          && !String.IsNullOrWhiteSpace(trigger.MarketTrendName))
        .ToList();

      HashSet<string> explicitPriceTrendNames = new HashSet<string>(
        explicitMetricTriggers
          .Where(trigger => IsPriceTrend(trigger.Metric))
          .Select(trigger => trigger.MarketTrendName),
        StringComparer.OrdinalIgnoreCase);

      HashSet<string> renderedMetricKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (GlobalSettingMetricSummary metric in metricSnapshots.Where(metric =>
        metric.UsedInTriggerSet
        && (!IsPriceTrend(metric.Metric)
          || explicitMetricTriggers.Any(trigger =>
            String.Equals(trigger.MarketTrendName, metric.MarketTrendName, StringComparison.OrdinalIgnoreCase)
            && IsPriceTrend(trigger.Metric)))))
      {
        string metricName = Core.Helper.SystemHelper.SplitCamelCase(metric.MarketTrendName)
          + " / " + Core.Helper.SystemHelper.SplitCamelCase(MarketTrendMetrics.Normalize(metric.Metric));
        string metricValue = metric.IsAssetMetric ? "" :
          metric.Value.HasValue
            ? ": " + metric.Value.Value.ToString("#,#0.00", System.Globalization.CultureInfo.InvariantCulture)
              + (String.IsNullOrWhiteSpace(metric.Unit) ? MarketTrendMetricTriggerResolver.GetUnit(metric.Metric) : metric.Unit)
            : ": UNAVAILABLE";

        entries.Add(new GlobalSettingLogMetricEntry
        {
          Text = metricName + metricValue,
          TriggerConditionTrue = metric.TriggerConditionTrue,
          IsUnavailable = !metric.IsAssetMetric && (!metric.Value.HasValue || !String.IsNullOrWhiteSpace(metric.UnavailableReason)),
          Tooltip = metric.IsAssetMetric ? "Asset-level metric; no market-wide value" : metric.UnavailableReason
        });
        renderedMetricKeys.Add(MetricKey(metric.MarketTrendName, metric.Metric));
      }

      // Trigger details are sufficient to show explicitly configured metrics
      // for entries created before metric snapshots were persisted.
      foreach (IGrouping<string, GlobalSettingTriggerSummary> group in explicitMetricTriggers
        .GroupBy(trigger => MetricKey(trigger.MarketTrendName, trigger.Metric), StringComparer.OrdinalIgnoreCase))
      {
        if (renderedMetricKeys.Contains(group.Key))
        {
          continue;
        }

        GlobalSettingTriggerSummary detail = group.FirstOrDefault(trigger => trigger.Value.HasValue)
          ?? group.First();
        string unit = String.IsNullOrWhiteSpace(detail.Unit)
          ? MarketTrendMetricTriggerResolver.GetUnit(detail.Metric)
          : detail.Unit;
        string value = detail.Value.HasValue
          ? ": " + detail.Value.Value.ToString("#,#0.00", System.Globalization.CultureInfo.InvariantCulture) + unit
          : ": UNAVAILABLE";

        entries.Add(new GlobalSettingLogMetricEntry
        {
          Text = Core.Helper.SystemHelper.SplitCamelCase(detail.MarketTrendName)
            + " / " + Core.Helper.SystemHelper.SplitCamelCase(MarketTrendMetrics.Normalize(detail.Metric)) + value,
          TriggerConditionTrue = group.Any(trigger =>
            String.Equals(trigger.Result, "TRUE", StringComparison.OrdinalIgnoreCase)),
          IsUnavailable = !detail.Value.HasValue,
          Tooltip = detail.UnavailableReason
        });
      }

      // A legacy trend is included in metric mode only when that same activation
      // contains a legacy (implicit PriceTrend) trigger for it.
      IEnumerable<string> legacyTrendNames;
      if (triggerDetails.Count == 0 && comparisons.Count == 0 && !hasExplicitMetricReferences)
      {
        // Pre-metric history has no trigger details; MarketTrendChanges was
        // already scoped to the activated setting by the legacy writer.
        legacyTrendNames = (summary.MarketTrendChanges ?? new Dictionary<string, MarketTrendChange>()).Keys;
      }
      else
      {
        legacyTrendNames = legacyTrendTriggers
          .Where(trigger => !explicitPriceTrendNames.Contains(trigger.MarketTrendName))
          .Select(trigger => trigger.MarketTrendName)
          .Distinct(StringComparer.OrdinalIgnoreCase);
      }

      Dictionary<string, MarketTrendChange> legacyChanges = summary.MarketTrendChanges
        ?? new Dictionary<string, MarketTrendChange>();
      foreach (string trendName in legacyTrendNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
      {
        KeyValuePair<string, MarketTrendChange> changePair = legacyChanges.FirstOrDefault(pair =>
          String.Equals(pair.Key, trendName, StringComparison.OrdinalIgnoreCase));
        List<GlobalSettingTriggerSummary> matchingTriggers = legacyTrendTriggers
          .Where(trigger => String.Equals(trigger.MarketTrendName, trendName, StringComparison.OrdinalIgnoreCase))
          .ToList();
        bool wasTrue = matchingTriggers.Any(trigger =>
          String.Equals(trigger.Result, "TRUE", StringComparison.OrdinalIgnoreCase));

        if (changePair.Value != null)
        {
          entries.Add(new GlobalSettingLogMetricEntry
          {
            Text = Core.Helper.SystemHelper.SplitCamelCase(trendName) + ": "
              + changePair.Value.TrendChange.ToString("#,#0.00", System.Globalization.CultureInfo.InvariantCulture) + "%",
            TriggerConditionTrue = wasTrue,
            IsUnavailable = false,
            Tooltip = "Legacy MarketTrend value recorded at activation."
          });
        }
        else
        {
          GlobalSettingTriggerSummary detail = matchingTriggers.FirstOrDefault(trigger => trigger.Value.HasValue)
            ?? matchingTriggers.FirstOrDefault();
          if (detail != null)
          {
            string value = detail.Value.HasValue
              ? ": " + detail.Value.Value.ToString("#,#0.00", System.Globalization.CultureInfo.InvariantCulture)
                + (String.IsNullOrWhiteSpace(detail.Unit) ? "%" : detail.Unit)
              : ": UNAVAILABLE";
            entries.Add(new GlobalSettingLogMetricEntry
            {
              Text = Core.Helper.SystemHelper.SplitCamelCase(trendName) + value,
              TriggerConditionTrue = wasTrue,
              IsUnavailable = !detail.Value.HasValue,
              Tooltip = detail.UnavailableReason
            });
          }
        }
      }

      return entries;
    }

    private void BuildMarketsWithSingleSettings()
    {
      // Fresh provisional Globals may retain valid SMS. Legacy incomplete
      // summaries lacked the separate suppression field.
      if (Summary.ConfirmedSmsSuppressed ?? Summary.ConfirmedIncompleteData) return;
      // Get markets with active single settings
      foreach (string key in Summary.MarketSummary.Keys)
      {
        if (Summary.MarketSummary[key].ActiveSingleSettings != null)
        {
          if (Summary.MarketSummary[key].ActiveSingleSettings.Count > 0)
          {
            MarketsWithSingleSettings.Add(key);
          }
        }
      }
      MarketsWithSingleSettings.Sort();
    }

    private void BuildChartColors()
    {
      int settingIndex = 0;
      foreach (GlobalSetting globalSetting in PTMagicConfiguration.AnalyzerSettings.GlobalSettings)
      {
        settingsChartColors.Add(globalSetting.SettingName, Constants.ChartLineColors[settingIndex % Constants.ChartLineColors.Length]);
        settingIndex++;
      }
    }

    public void BuildSettingsDistributionCharts(DateTime now)
    {
      SettingsDistribution24hChartDataJSON = GetDistribution(now.AddHours(-24), now);
      SettingsDistribution3dChartDataJSON = GetDistribution(now.AddHours(-72), now);
    }

    private string GetDistribution(DateTime start, DateTime end)
    {
      // Each chart clips the recorded durations independently. The log still
      // needs the original ActiveSeconds, including time before either window.
      var seconds = new Dictionary<string, long>();
      GlobalSettingSummary preceding = null;
      foreach (var setting in Summary.GlobalSettingSummary)
      {
        if (setting.SwitchDateTime < start)
        {
          if (preceding == null || setting.SwitchDateTime > preceding.SwitchDateTime)
            preceding = setting;
        }
        else if (setting.SwitchDateTime < end)
        {
          Count(setting);
        }
      }
      if (preceding != null) Count(preceding);

      double total = seconds.Values.Sum();
      if (total == 0) return "";

      return "[" + String.Join(",", seconds.Select((pair, index) =>
      {
        string color = settingsChartColors.GetValueOrDefault(pair.Key, Constants.ChartLineColors[index % Constants.ChartLineColors.Length]);
        string label = System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(SystemHelper.SplitCamelCase(pair.Key));
        return FormattableString.Invariant($"{{label: '{label}',color: '{color}',value: {pair.Value / total * 100:0.00}}}");
      })) + "]";

      void Count(GlobalSettingSummary setting)
      {
        double beforeWindow = Math.Max(0, (start - setting.SwitchDateTime).TotalSeconds);
        double throughEnd = Math.Min(setting.ActiveSeconds, (end - setting.SwitchDateTime).TotalSeconds);
        // A newly activated setting may have zero seconds on its first raid.
        if (setting.SwitchDateTime < start && throughEnd <= beforeWindow) return;
        string name = setting.SettingName;
        seconds[name] = seconds.GetValueOrDefault(name) + (long)(throughEnd - beforeWindow);
      }
    }
  }
}
