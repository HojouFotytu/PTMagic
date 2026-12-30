using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Monitor.Configuration;
using Monitor.Pages;
using Newtonsoft.Json;

internal static partial class Program
{
  private static void CheckDeltaComparisons()
  {
    const string global = Global + "Trigger_i0|";
    const string sms = Single + "Trigger_i0|";
    const string exit = Single + "OffTrigger_i0|";
    const string defense = "MarketAnalyzer_HeldMarketDefense_2|";

    static void Live(Dictionary<string, string[]> form, string side, string relation, string metric)
    {
      form.Remove(side);
      Set(form, side + "Mode", "live");
      Set(form, side + "From.MarketTrendName", "SharedTrend");
      Set(form, side + "From.Metric", metric);
      Set(form, side + "From.MarketTrendRelation", relation);
      Set(form, side + "From.Multiplier", "-0.5");
    }

    Check("derived relations and live thresholds survive save, reload, changing relation and clearing", () =>
    {
      WithFile((directory, source) =>
      {
        var form = Form(source);
        Set(form, global + "MarketTrendRelation", "DeltaScaled");
        Set(form, global + "DeltaLookbackMinutes", "15");
        Set(form, global + "DeltaReferenceMinutes", "360");
        Set(form, global + "MinChange", "-100");
        Live(form, global + "MaxChange", "DeltaScaled", "Breadth");
        Set(form, global + "MaxChangeFrom.DeltaLookbackMinutes", "30");
        Set(form, global + "MaxChangeFrom.DeltaReferenceMinutes", "720");

        Set(form, sms + "MarketTrendRelation", "DeltaAcceleration");
        Set(form, sms + "DeltaLookbackMinutes", "15");
        Set(form, sms + "DeltaLongLookbackMinutes", "60");
        Live(form, sms + "MinChange", "DeltaAcceleration", "PriceTrend");
        Set(form, sms + "MinChangeFrom.DeltaLookbackMinutes", "30");
        Set(form, sms + "MinChangeFrom.DeltaLongLookbackMinutes", "120");
        Set(form, sms + "MinChangeFrom.Scope", "Market");
        Set(form, sms + "MaxChange", "0");

        Set(form, exit + "MarketTrendRelation", "DeltaScaled");
        Live(form, exit + "MinChange", "DeltaScaled", "PriceTrend");
        Set(form, exit + "MinChangeFrom.Multiplier", "");
        Set(form, exit + "MaxChange", "");

        Set(form, "AnalyzerSettings_HeldMarketDefenseProperty", "GLOBAL_AB_FORMULA");
        Set(form, defense + "Enabled", "true");
        Set(form, defense + "TriggerConnection", "AND");
        Set(form, defense + "TriggersRendered", "true");
        Set(form, defense + "TriggerOrder", "new_1");
        AddMetric(form, defense, "new_1", "PriceTrend", "", "", "");
        Set(form, defense + "Trigger_new_1|MarketTrendRelation", "DeltaAcceleration");
        Set(form, defense + "Trigger_new_1|DeltaLongLookbackMinutes", "180");
        Live(form, defense + "Trigger_new_1|MaxChange", "Delta", "Breadth");
        Set(form, defense + "Trigger_new_1|MaxChangeFrom.DeltaLookbackMinutes", "15");

        const string formula = "{SharedTrend.Breadth.DeltaScaled.15.360.Available}";
        Set(form, Global + "PairsProperty_new_test", "DEFAULT_AF_FORMULA");
        Set(form, Global + "PairsProperty_new_test|Value", formula);
        Set(form, Global + "PairsProperty_new_test|ValueMode", "");

        AnalyzerSettingsStore.Save(directory, form);
        var path = Path.Combine(directory, "settings.analyzer.json");
        var saved = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(File.ReadAllText(path)).AnalyzerSettings;
        Require((string)saved.GlobalSettings[0].PairsProperties["DEFAULT_AF_FORMULA"] == formula);
        var g = saved.GlobalSettings[0].Triggers[0];
        Require(g.DeltaReferenceMinutes == 360 && g.HasMinChange && g.MinChange == Constants.MinTrendChange && !g.HasMaxChange);
        Require(g.MaxChangeFrom.DeltaReferenceMinutes == 720 && g.MaxChangeFrom.DeltaLookbackMinutes == 30);
        var s = saved.SingleMarketSettings[0].Triggers[0];
        Require(s.DeltaLongLookbackMinutes == 60 && s.HasMaxChange && s.MaxChange == 0 && !s.HasMinChange);
        Require(s.MinChangeFrom.DeltaLongLookbackMinutes == 120 && s.MinChangeFrom.Scope == "Market" && s.MinChangeFrom.Multiplier == -0.5);
        var off = saved.SingleMarketSettings[0].OffTriggers[0];
        Require(off.MinChangeFrom.Multiplier == 1 && !off.HasMinChange && !off.HasMaxChange);
        var held = saved.HeldMarketDefense.Single().Triggers.Single();
        Require(held.DeltaLongLookbackMinutes == 180 && held.MaxChangeFrom.DeltaLookbackMinutes == 15);

        var edited = Form(saved);
        Equal(saved, AnalyzerSettingsForm.Apply(saved, edited));
        Set(edited, global + "MarketTrendRelation", "Delta");
        edited.Remove(global + "DeltaReferenceMinutes");
        Set(edited, global + "MinChange", "");
        Set(edited, global + "MaxChangeMode", "fixed");
        foreach (string key in edited.Keys.Where(k => k.StartsWith(global + "MaxChangeFrom.")).ToList()) edited.Remove(key);
        Set(edited, global + "MaxChange", "0");
        Set(edited, sms + "MinChangeFrom.MarketTrendRelation", "Delta");
        edited.Remove(sms + "MinChangeFrom.DeltaLongLookbackMinutes");
        Set(edited, defense + "Enabled", "false");
        var updated = AnalyzerSettingsForm.Apply(saved, edited);
        var cleared = updated.GlobalSettings[0].Triggers[0];
        Require(!cleared.HasMinChange && cleared.MaxChangeFrom == null && cleared.MaxChange == 0 && cleared.DeltaReferenceMinutes == null);
        Require(updated.SingleMarketSettings[0].Triggers[0].MinChangeFrom.DeltaLongLookbackMinutes == null);
        Require(updated.HeldMarketDefense.Count == 0);
      });
    });

    Check("invalid reference windows and malformed live thresholds cannot be saved", () =>
    {
      Reject(f => Set(f, global + "DeltaReferenceMinutes", "360"));
      Reject(f => Set(f, exit + "MarketTrendRelation", "DeltaAcceleration"));
      Reject(f => Set(f, sms + "MinChangeMode", "live"));
      Reject(f => f.Remove(sms + "MinChange"));
      Reject(f =>
      {
        Live(f, global + "MinChange", "Absolute", "PriceTrend");
        Set(f, global + "MinChange", "-100");
      });
      Reject(f =>
      {
        Live(f, sms + "MaxChange", "Absolute", "PriceTrend");
        Set(f, sms + "MaxChangeFrom.Multiplier", "NaN");
      });
    });

    Check("Monitor separates scaled, acceleration and live comparisons and never infers unreported exits", () =>
    {
      var reading = new GlobalSettingTriggerSummary
      {
        MarketTrendName = "SharedTrend", Metric = "PriceTrend", MarketTrendRelation = "DeltaScaled",
        DeltaLookbackMinutes = 15, DeltaReferenceMinutes = 360, Value = -2, Result = "TRUE",
        ComparisonDetail = "delta=-4 usual=2 | Min -1 × 3 = -3", MinChange = -3
      };
      var acceleration = Clone(reading);
      acceleration.MarketTrendRelation = "DeltaAcceleration";
      acceleration.DeltaReferenceMinutes = null;
      acceleration.DeltaLongLookbackMinutes = 60;
      acceleration.Value = 0;
      acceleration.Result = "FALSE";
      acceleration.ComparisonDetail = "delta=2";
      var live = Clone(reading);
      live.MarketTrendRelation = "Absolute";
      live.DeltaLookbackMinutes = live.DeltaReferenceMinutes = null;
      live.Result = "UNAVAILABLE";
      live.Value = null;
      live.UnavailableReason = "missing live reading";
      var entries = new StatusSummaryModel().GetGlobalSettingLogMetrics(new GlobalSettingSummary
        { TriggerDetails = new() { reading, acceleration, live } });
      Require(entries.Count == 3);
      var scaled = entries.Single(e => e.TriggerConditionTrue);
      Require(scaled.Text.Contains("DeltaScaled 15m (reference 360m): -2x") && scaled.Tooltip.Contains("usual=2"));
      Require(entries.Any(e => e.Text.Contains("DeltaAcceleration 15m / 60m: 0%")));
      Require(entries.Single(e => e.IsUnavailable).Tooltip.Contains("missing live reading"));

      var model = new ManageSMSModel(new TickerEnvironment());
      var trigger = new OffTrigger
      {
        MarketTrendName = reading.MarketTrendName, Metric = reading.Metric, MarketTrendRelation = "DeltaScaled",
        DeltaLookbackMinutes = 15, MinChangeFrom = new MetricBound()
      };
      var key = Summary.OffTriggerKey("Test", "ETHUSDT", 2);
      model.Summary.OffTriggerReadings = new() { [key] = reading };
      var result = model.GetOffTriggerComparison(trigger, "Test", "ETHUSDT", 2);
      Require(result.Label.Contains("reference 360m") && result.Bounds == "≥ -3x" && result.Value == "-2x");
      Require(result.ColorClass == "text-success" && result.Tooltip.Contains("usual=2"));
      Require(model.GetOffTriggerComparison(trigger, "Test", "ETHUSDT", 1).Value == "UNAVAILABLE");
      Require(model.GetOffTriggerComparison(trigger, "Test", "BTCUSDT", 2).Value == "UNAVAILABLE");
      trigger.DeltaReferenceMinutes = 720;
      Require(model.GetOffTriggerComparison(trigger, "Test", "ETHUSDT", 2).ColorClass == "text-muted");
    });
  }
}
