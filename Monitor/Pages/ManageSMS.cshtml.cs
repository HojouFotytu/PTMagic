using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Monitor._Internal;
using Newtonsoft.Json;

namespace Monitor.Pages
{
  public class ManageSMSModel : _Internal.BasePageModelSecure
  {
    public List<SingleMarketSettingSummary> SingleMarketSettingSummaries = new List<SingleMarketSettingSummary>();
    public MarketTrendAnalyticsMonitorSnapshot Analytics { get; set; }
    public string SmsSummaryFileName => PTMagicConfiguration.GeneralSettings.Application.TestMode
      ? "SingleMarketSettingSummary.TestMode.json" : "SingleMarketSettingSummary.json";
    private readonly IWebHostEnvironment _hostingEnvironment;

    public ManageSMSModel(IWebHostEnvironment hostingEnvironment)
    {
        _hostingEnvironment = hostingEnvironment;
    }
    public void OnGet()
    {
      base.Init();

      BindData();
    }

    public List<string> smsList = new List<string>();

    public void CreateSmsList ()
    {
      
      foreach (Core.Main.DataObjects.PTMagicData.SingleMarketSettingSummary smsSummary in SingleMarketSettingSummaries) 
      {
        if (!smsList.Contains(smsSummary.SingleMarketSetting.SettingName))
        {
          smsList.Add(smsSummary.SingleMarketSetting.SettingName);
        }
      }
    }
    
    public IActionResult OnPostDeleteFile(string filename)
    {
        base.Init();
        if (!String.Equals(filename, SmsSummaryFileName, StringComparison.Ordinal))
          return new JsonResult(new { success = false, message = "The application mode changed. Reload Manage SMS before resetting its settings." });
        string analyzerStatePath = Path.Combine(PTMagicBasePath, Constants.PTMagicPathData, "AnalyzerState");

        // Read the AnalyzerState file
        if (System.IO.File.Exists(analyzerStatePath))
        {
            string state = System.IO.File.ReadAllText(analyzerStatePath);
            if (state != "0")
            {
                return new JsonResult(new { success = false, message = "Tha Analyzer is in the middle of a run.  Try again in a moment." });
            }
        }

        // If state is "0", proceed to delete the file
        try
        {
            string path = Path.Combine(PTMagicBasePath, Constants.PTMagicPathData, SmsSummaryFileName);
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
            return new JsonResult(new { success = true, message = "All SMS settings reset!" });
        }
        catch (Exception ex)
        {
            return new JsonResult(new { success = false, message = ex.Message });
        }
    }

    private void BindData()
    {
      if (System.IO.File.Exists(PTMagicBasePath + Constants.PTMagicPathData + Path.DirectorySeparatorChar + SmsSummaryFileName))
      {
        try
        {
          SingleMarketSettingSummaries = JsonConvert.DeserializeObject<List<SingleMarketSettingSummary>>(System.IO.File.ReadAllText(PTMagicBasePath + Constants.PTMagicPathData + Path.DirectorySeparatorChar + SmsSummaryFileName));
        }
        catch { }
      }

      if (SingleMarketSettingSummaries.Any(summary =>
        summary.SingleMarketSetting?.OffTriggers?.Any(trigger => !UsesComparisonReport(trigger) && MarketTrendDeltaSelection.IsDelta(trigger.MarketTrendRelation)) == true))
        Analytics = AnalyticsDisplay.ReadSnapshot(PTMagicBasePath, out _);

      string notification = GetStringParameter("n", "");
      if (notification.Equals("SettingReset"))
      {
        NotifyHeadline = "Setting Reset!";
        NotifyMessage = "The setting will get reset on the next interval!";
        NotifyType = "success";
      }
    }

    public (string Label, string Value, string ColorClass) GetOffTriggerDelta(OffTrigger trigger, string symbol)
    {
      int? minutes = trigger.DeltaLookbackMinutes;
      double? value = null;
      // A snapshot from a different raid, length or symbol cannot stand in for
      // this comparison. The legacy PriceTrend summary has no Delta values.
      if (!UsesComparisonReport(trigger) && Analytics != null && Analytics.TimestampUtc == Summary.AnalysisAsOfUtc &&
          Analytics.Trends.TryGetValue(trigger.MarketTrendName, out var trend))
      {
        minutes ??= trend.TrendMinutes;
        if (trend.DeltasByMinutes.TryGetValue(minutes.Value, out var delta))
          delta.TryGet(trigger.Metric, symbol, out value);
      }
      string label = trigger.MarketTrendName + " / " + MarketTrendMetrics.Normalize(trigger.Metric) +
        " (" + AnalyticsDisplay.DeltaLabel(minutes) + ")";
      string color = !value.HasValue ? "text-muted" :
        value >= trigger.MinChange && value < trigger.MaxChange ? "text-success" : "text-danger";
      return (label, AnalyticsDisplay.DeltaValue(trigger.Metric, value), color);
    }

    public static bool UsesComparisonReport(IMetricTrigger trigger) =>
      trigger.MinChangeFrom != null || trigger.MaxChangeFrom != null ||
      MarketTrendDeltaSelection.IsScaled(trigger.MarketTrendRelation) ||
      MarketTrendDeltaSelection.IsAcceleration(trigger.MarketTrendRelation);

    public (string Label, string Value, string ColorClass, string Bounds, string Tooltip) GetOffTriggerComparison(
      OffTrigger trigger, string setting, string symbol, int oneBasedIndex)
    {
      // Derived values and live thresholds must come from the same evaluation.
      // A cached SMS definition can lag the Summary after a config edit.
      GlobalSettingTriggerSummary reading = null;
      Summary.OffTriggerReadings?.TryGetValue(
        Core.Main.DataObjects.PTMagicData.Summary.OffTriggerKey(setting, symbol, oneBasedIndex), out reading);
      string metric = MarketTrendMetrics.Normalize(trigger.Metric);
      string relation = trigger.MarketTrendRelation;
      if (reading != null &&
          (!String.Equals(reading.MarketTrendName, trigger.MarketTrendName, StringComparison.OrdinalIgnoreCase) ||
           !String.Equals(reading.Metric, metric, StringComparison.OrdinalIgnoreCase) ||
           !String.Equals(reading.MarketTrendRelation, relation, StringComparison.OrdinalIgnoreCase) ||
           reading.Tag != trigger.Tag ||
           (trigger.DeltaLookbackMinutes.HasValue && trigger.DeltaLookbackMinutes != reading.DeltaLookbackMinutes) ||
           (trigger.DeltaReferenceMinutes.HasValue && trigger.DeltaReferenceMinutes != reading.DeltaReferenceMinutes) ||
           trigger.DeltaLongLookbackMinutes != reading.DeltaLongLookbackMinutes))
        reading = null;

      string label = trigger.MarketTrendName + " / " + metric + " " +
        AnalyticsDisplay.ReadingLabel(relation, reading?.DeltaLookbackMinutes ?? trigger.DeltaLookbackMinutes,
          reading?.DeltaReferenceMinutes ?? trigger.DeltaReferenceMinutes, trigger.DeltaLongLookbackMinutes);
      bool available = reading?.Value is double value && Double.IsFinite(value) &&
        (reading.Result == "TRUE" || reading.Result == "FALSE");
      string color = !available ? "text-muted" : reading.Result == "TRUE" ? "text-success" : "text-danger";
      string Display(double? n) => AnalyticsDisplay.DeltaValue(metric, n, relation);
      var bounds = new List<string>();
      if (trigger.MinChangeFrom != null) bounds.Add("≥ " + (available ? Display(reading.MinChange) : "live"));
      else if (trigger.HasMinChange) bounds.Add("≥ " + Display(trigger.MinChange));
      if (trigger.MaxChangeFrom != null) bounds.Add("< " + (available ? Display(reading.MaxChange) : "live"));
      else if (trigger.HasMaxChange) bounds.Add("< " + Display(trigger.MaxChange));
      return (label, Display(available ? reading.Value : null), color, String.Join(", ", bounds),
        reading == null ? "No matching comparison in the current analysis." : AnalyticsDisplay.ReadingTooltip(reading));
    }

    public double GetTrendChange(string marketTrend, MarketPairSummary mps, TriggerSnapshot ts, string marketTrendRelation)
    {
      double result = 0;

      if (mps.MarketTrendChanges.ContainsKey(marketTrend))
      {
        result = mps.MarketTrendChanges[marketTrend];
        double averageMarketTrendChange = Summary.MarketTrendChanges[marketTrend].OrderByDescending(mtc => mtc.TrendDateTime).First().TrendChange;
        if (marketTrendRelation.Equals(Constants.MarketTrendRelationAbsolute, StringComparison.InvariantCulture))
        {
          result = result - averageMarketTrendChange;
        }
        else if (marketTrendRelation.Equals(Constants.MarketTrendRelationRelativeTrigger, StringComparison.InvariantCulture))
        {
          double currentPrice = mps.LatestPrice;
          double triggerPrice = ts.LastPrice;
          double triggerTrend = (currentPrice - triggerPrice) / triggerPrice * 100;
          result = triggerTrend;
        }
      }

      return result;
    }
  }
}
