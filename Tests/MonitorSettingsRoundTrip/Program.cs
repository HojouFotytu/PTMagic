using System.Globalization;
using System.Xml.Linq;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;
using Monitor.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static partial class Program
{
  private const string Global = "MarketAnalyzer_GlobalSetting_RiskOff|";
  private const string Single = "MarketAnalyzer_SingleMarketSetting_Protection|";
  private static int _passed;

  private static int Main()
  {
    try
    {
      Check("Version tooltip separates Core and Monitor builds across upgrades and legacy raids", RuntimeSummaryTests.BuildTooltip);
      Check("Monitor shares the latest valid raid across requests and survives partial writes", RuntimeSummaryTests.CacheAndRecovery);
      Check("Only Status requests load switch metrics and never retain edits to them", RuntimeSummaryTests.LogIsolation);
      Check("Reading the current raid streams past a large switch log", RuntimeSummaryTests.Streaming);
      Check("Status charts clip each window independently and preserve switch history", StatusSummaryTests.Run);
      Check("Dashboard starts with an empty chart until the first live sample", () =>
        Require(new Monitor.Pages.DashboardBottomModel().TotalCurrentValueLiveChartDataJSON == ""));
      Check("Ticker reads the shared AnalyzerState lock without a named mutex", () =>
      {
        string root = Path.Combine(Path.GetTempPath(), "PTMagic-TickerState-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "first");
        string second = Path.Combine(root, "second");
        string firstData = Path.Combine(first, Constants.PTMagicPathData);
        string secondData = Path.Combine(second, Constants.PTMagicPathData);
        string firstWeb = Path.Combine(first, "Monitor", "wwwroot");
        string secondWeb = Path.Combine(second, "Monitor", "wwwroot");
        Directory.CreateDirectory(firstWeb);
        Directory.CreateDirectory(secondWeb);
        try
        {
          var ticker = new Monitor.Pages.TickerWidgetsModel(new TickerEnvironment { WebRootPath = firstWeb });
          var other = new Monitor.Pages.TickerWidgetsModel(new TickerEnvironment { WebRootPath = secondWeb });
          Require(ticker.IsAnalyzerRunning() == null && !Directory.Exists(firstData));
          Directory.CreateDirectory(firstData);
          Require(ticker.IsAnalyzerRunning() == null);
          AnalyzerStateFile.Write(firstData, Constants.PTMagicBotState_Running);
          AnalyzerStateFile.Write(secondData, Constants.PTMagicBotState_Idle);
          Require(ticker.IsAnalyzerRunning() == true && other.IsAnalyzerRunning() == false);
          string lockPath = Path.Combine(firstData, "AnalyzerState.lock");
          using (var held = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
          {
            Require(ticker.IsAnalyzerRunning() == null);
            Require(other.IsAnalyzerRunning() == false);
          }
          Require(File.Exists(lockPath) && ticker.IsAnalyzerRunning() == true);
          AnalyzerStateFile.Write(firstData, Constants.PTMagicBotState_Idle);
          Require(ticker.IsAnalyzerRunning() == false);
          File.WriteAllText(Path.Combine(firstData, "AnalyzerState"), "invalid");
          Require(ticker.IsAnalyzerRunning() == null);
          AnalyzerStateFile.Write(firstData, 9);
          Require(ticker.IsAnalyzerRunning() == null);
          File.Delete(Path.Combine(firstData, "AnalyzerState"));
          Require(ticker.IsAnalyzerRunning() == null && File.Exists(lockPath));
        }
        finally { Directory.Delete(root, true); }
      });
      Check("Market Analyzer distinguishes fresh, absent and unavailable breadth events", () =>
      {
        var page = new Monitor.Pages.MarketAnalyzerModel();
        FeatureValueSnapshot Value(double v) => new FeatureValueSnapshot { IsValid = true, Value = v };
        const string direction = MarketTrendMetrics.BreadthExtremeDirection;
        const string age = MarketTrendMetrics.BreadthExtremeAgeMinutes;
        const string low = MarketTrendMetrics.BreadthLowAgeMinutes;
        const string high = MarketTrendMetrics.BreadthHighAgeMinutes;
        Require(page.FormatMetric(direction, Value(1)) == "High" && page.FormatMetric(direction, Value(-1)) == "Low");
        Require(page.FormatMetric(direction, Value(0)) == "None" && page.FormatMetric(age, Value(0)) == "0 min");
        Require(page.FormatMetric(age, Value(115)) == "115 min" && page.FormatMetric(age, Value(120)) == "120 min");
        Require(page.FormatMetric(low, Value(55)) == "55 min" && page.FormatMetric(low, Value(60)) == "60 min");
        Require(page.FormatMetric(high, Value(10085)) == "10085 min");
        Require(page.FormatMetric(MarketTrendMetrics.BreadthDistanceFromHigh, Value(-2.75)) == "-2.75 pp");
        Require(page.FormatMetric(MarketTrendMetrics.BreadthDistanceFromLow, Value(1.25)) == "1.25 pp");
        Require(page.FormatMetric(low, new FeatureValueSnapshot()) == "--");
        Require(page.GlobalMetricGroups.Any(group => group.Metrics.SequenceEqual(new[] { direction, age, low, high })));
      });
      Check("Market Analyzer gives every market-wide metric one named column of at most four lines", () =>
      {
        var page = new Monitor.Pages.MarketAnalyzerModel();
        var trend = new MarketTrendAnalyticsMonitorTrend { Name = "M5" };
        page.Analytics.Trends.Add(trend.Name, trend);
        foreach (string name in MarketTrendMetrics.Names)
        {
          if (MarketTrendMetrics.TryGetScope(name, out var scope) && scope != MarketTrendMetricScope.Asset)
            trend.MarketMetrics.Add(name, new FeatureValueSnapshot());
        }

        var groups = page.DisplayedGlobalMetricGroups;
        Require(groups.All(group => !group.Heading.StartsWith("Other", StringComparison.OrdinalIgnoreCase)
          && group.Metrics.Count is > 0 and <= 4));
        Require(groups.Select(group => group.Heading).Distinct(StringComparer.OrdinalIgnoreCase).Count() == groups.Count);
        Require(groups.SelectMany(group => group.Metrics).Order().SequenceEqual(trend.MarketMetrics.Keys.Order()));
        foreach (var group in groups)
        {
          var labels = group.Metrics.Select(page.GlobalMetricSubheading);
          Require(labels.All(label => !String.IsNullOrWhiteSpace(label)) && labels.Distinct().Count() == group.Metrics.Count);
        }
      });
      Check("Market Analyzer keeps sparse trends aligned and splits unknown metrics into short columns", () =>
      {
        var page = new Monitor.Pages.MarketAnalyzerModel();
        var first = new MarketTrendAnalyticsMonitorTrend { Name = "M5" };
        var second = new MarketTrendAnalyticsMonitorTrend { Name = "H1" };
        page.Analytics.Trends.Add(first.Name, first);
        page.Analytics.Trends.Add(second.Name, second);
        first.MarketMetrics.Add(MarketTrendMetrics.Breadth, new FeatureValueSnapshot());
        second.MarketMetrics.Add(MarketTrendMetrics.Breadth, new FeatureValueSnapshot());
        second.MarketMetrics.Add(MarketTrendMetrics.BreadthAcceleration, new FeatureValueSnapshot());
        var extra = Enumerable.Range(1, 25).Select(i => $"Future{i:00}").ToArray();
        foreach (string name in extra.Reverse())
          first.MarketMetrics.Add(name, new FeatureValueSnapshot());

        var groups = page.DisplayedGlobalMetricGroups;
        Require(groups.All(group => group.Metrics.Count is > 0 and <= 4));
        Require(groups.SelectMany(group => group.Metrics).SequenceEqual(
          new[] { MarketTrendMetrics.Breadth, MarketTrendMetrics.BreadthAcceleration }.Concat(extra)));
        Require(page.FormatMetric(extra[0], page.GetGlobalMetric(second, extra[0])) == "--");
      });
      Check("MarketTrend editor saves a custom breadth lookback and preserves the default", () =>
      {
        Require(new MarketTrend().BreadthExtremeLookbackMinutes == 1440);
        var source = Baseline();
        var form = Form(source);
        Set(form, "MarketAnalyzer_MarketTrend_" + Identity("SharedTrend") + "|BreadthExtremeLookbackMinutes", "10080");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.MarketAnalyzer.MarketTrends.Single().BreadthExtremeLookbackMinutes == 10080);
        Require(source.MarketAnalyzer.MarketTrends.Single().BreadthExtremeLookbackMinutes == 360);
      });
      Check("funding tooltip distinguishes lookback and source age from the snapshot", () =>
      {
        var page = new Monitor.Pages.MarketAnalyzerModel();
        var trend = new MarketTrendAnalyticsMonitorTrend { TrendMinutes = 120, FundingLookbackMinutes = 720 };
        var at = DateTimeOffset.Parse("2026-12-24T02:01:00Z");
        var reading = new FeatureValueSnapshot { IsValid = true, CalculatedAtUtc = at,
          SourceDataTimestampUtc = at.AddMinutes(-121), Value = 1 };
        string tooltip = page.GlobalFeatureTooltip(trend, "NegativeFundingBreadth", reading);
        Require(tooltip.Contains("720m") && tooltip.Contains("121m"));
        Require(!page.GlobalFeatureTooltip(trend, "MedianProjectedFundingCostInPriorATR", reading).Contains("720m"));
      });
      Check("MarketTrend funding lookback persists independently and clears to inheritance", () =>
      {
        WithFile((directory, source) =>
        {
          const string key = "MarketAnalyzer_MarketTrend_SharedTrend|FundingLookbackMinutes";
          string path = Path.Combine(directory, "settings.analyzer.json");
          var form = Form(source);
          Require(form[key].Single() == "");
          Set(form, key, "721"); // Settlements need no alignment to the candle interval.
          AnalyzerSettingsStore.Save(directory, form);
          var saved = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(File.ReadAllText(path)).AnalyzerSettings;
          var trend = saved.MarketAnalyzer.MarketTrends.Single();
          Require(trend.TrendMinutes == 60 && trend.FundingLookbackMinutes == 721);
          var unchanged = Form(saved);
          Require(unchanged[key].Single() == "721");
          Equal(saved, AnalyzerSettingsForm.Apply(saved, unchanged));
          unchanged.Remove(key);
          Equal(saved, AnalyzerSettingsForm.Apply(saved, unchanged));
          Set(unchanged, key, "");
          AnalyzerSettingsStore.Save(directory, unchanged);
          string clearedJson = File.ReadAllText(path);
          Require(!clearedJson.Contains(nameof(MarketTrend.FundingLookbackMinutes)));
          var cleared = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(clearedJson).AnalyzerSettings;
          Require(cleared.MarketAnalyzer.MarketTrends.Single().FundingLookbackMinutes == null);
        });
      });
      Check("MarketTrend funding lookback rejects nonpositive, fractional and overflowing minutes", () =>
      {
        foreach (string invalid in new[] { "0", "-1", "2.5", "2147483648" })
          Reject(form => Set(form, "MarketAnalyzer_MarketTrend_SharedTrend|FundingLookbackMinutes", invalid));
      });
      Check("PT Data opens with seven days selected rather than all available history", () =>
      {
        var page = new Monitor.Pages.PTDataModel();
        Require(page.HistoryCount == 7 && page.HistoryUnit == "days");
        Require(Monitor._Internal.ExportHistoryPeriod.TryFromInput(page.HistoryCount,
          page.HistoryUnit, DateTime.UtcNow, out string range, out _) && range == "7d");
      });
      Check("Logs SSE handler returns an action result instead of rendering the page after streaming", () =>
      {
        var method = typeof(Monitor.Pages.LogsModel).GetMethod("OnGetStreamAsync");
        Require(method != null && method.ReturnType.IsGenericType &&
          method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>) &&
          method.ReturnType.GenericTypeArguments[0].FullName == "Microsoft.AspNetCore.Mvc.IActionResult");
        Require(method.GetParameters().Length == 3);
      });
      Check("DescriptiveName editor form persists and can clear the analyzer identity", () =>
      {
        var original = Baseline(); var form = Form(original);
        Set(form, "MarketAnalyzer_DescriptiveName", "2.6.3");
        var saved = AnalyzerSettingsForm.Apply(original, form);
        Require(saved.MarketAnalyzer.DescriptiveName == "2.6.3");
        Equal(saved, AnalyzerSettingsForm.Apply(saved, Form(saved)));
        var cleared = Form(saved);
        Set(cleared, "MarketAnalyzer_DescriptiveName", "");
        Require(AnalyzerSettingsForm.Apply(saved, cleared).MarketAnalyzer.DescriptiveName == "");
      });
      Check("Raid summary heading preserves legacy parsing marker and optional name", () =>
      {
        Require(Core.Main.PTMagic.FormatRaidSummaryTitle(null, 4) == " RAID SUMMARY #4 ");
        Require(Core.Main.PTMagic.FormatRaidSummaryTitle("", 4) == " RAID SUMMARY #4 ");
        Require(Core.Main.PTMagic.FormatRaidSummaryTitle("  2.6.3  ", 4) ==
          " 2.6.3 RAID SUMMARY #4 ");
        Require(Core.Main.PTMagic.FormatRaidSummaryTitle("A", 123).Contains("RAID SUMMARY #123"));
      });
      Check("TEMPLATE switches persist explicit false, independent DEFAULT and a return to inheritance", () =>
      {
        WithFile((directory, source) =>
        {
          const string fallback = "MarketAnalyzer_GlobalSetting_Default|UseTemplate";
          string path = Path.Combine(directory, "settings.analyzer.json");
          string original = File.ReadAllText(path);
          var form = Form(source);
          form["AnalyzerSettings_UseTemplate"] = new[] { "false", "on" };
          Set(form, Global + "UseTemplate", "false");
          Set(form, fallback, "true");
          bool rejected = false;
          try { AnalyzerSettingsStore.Save(directory, form); }
          catch (InvalidOperationException error) { rejected = error.Message.Contains("TEMPLATE"); }
          Require(rejected && File.ReadAllText(path) == original);
          PresetTemplate.Save(directory, "PAIRS.properties", "SHARED = 3");
          AnalyzerSettingsStore.Save(directory, form);
          var after = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(File.ReadAllText(path)).AnalyzerSettings;
          Require(after.UseTemplate && after.GlobalSettings[0].UseTemplate == false && after.GlobalSettings[1].UseTemplate == true);
          var next = Form(after);
          Set(next, "AnalyzerSettings_UseTemplate", "false");
          Set(next, Global + "UseTemplate", "true");
          Set(next, fallback, "inherit");
          AnalyzerSettingsStore.Save(directory, next);
          var reloaded = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(File.ReadAllText(path)).AnalyzerSettings;
          Require(!reloaded.UseTemplate && reloaded.GlobalSettings[0].UseTemplate == true && reloaded.GlobalSettings[1].UseTemplate == null);
          Equal(reloaded, AnalyzerSettingsForm.Apply(reloaded, Form(reloaded)));
        });
      });
      Check("TEMPLATE editor uses fixed filenames, preserves valid content and shows each property's source", () =>
      {
        WithFile((directory, source) =>
        {
          var fallback = source.GlobalSettings[1];
          string folder = Path.Combine(directory, Constants.PTMagicPathPresets, "Default");
          Directory.CreateDirectory(folder);
          foreach (string file in PresetTemplate.FileNames)
            File.WriteAllText(Path.Combine(folder, file), file == "PAIRS.properties" ? "LOCAL = 6" : "# blank");
          fallback.PairsProperties["File"] = "PAIRS.properties";
          fallback.DCAProperties["File"] = "DCA.properties";
          fallback.IndicatorsProperties["File"] = "INDICATORS.properties";
          const string text = "SHARED = 1\nlocal = 2\nNUMBER = 3";
          PresetTemplate.Save(directory, "PAIRS.properties", text);
          foreach (var request in new[] { ("../PAIRS.properties", "x = 1"), ("other.properties", "x = 1"),
            ("PAIRS.properties", "malformed"), ("PAIRS.properties", "X = 1\nx = 2") })
          {
            bool rejected = false;
            try { PresetTemplate.Save(directory, request.Item1, request.Item2); }
            catch (InvalidOperationException) { rejected = true; }
            Require(rejected);
          }
          var path = PresetTemplate.FindFiles(directory).Single().Value;
          Require(File.ReadAllText(path) == text);
          var preview = Monitor.Pages.PresetFilesModel.Describe(directory, PresetTemplate.Load(directory), source.GlobalSettings[0], fallback).Single();
          Require(preview.Group == "PAIRS" && preview.Inherited.Single() == "SHARED" &&
            preview.Overridden.Single() == "local" && preview.Adjusted.Single() == "NUMBER");
        });
      });
      Check("invalid TEMPLATE switch is rejected", () => Reject(form => Set(form, Global + "UseTemplate", "override")));
      Check("Global description persists, clears and survives no-edit saves", () =>
      {
        var original = Baseline(); var form = Form(original);
        Set(form, Global + "Description", "Broad market deterioration & caution");
        var saved = AnalyzerSettingsForm.Apply(original, form);
        Require(saved.GlobalSettings[0].Description == "Broad market deterioration & caution");
        Equal(saved, AnalyzerSettingsForm.Apply(saved, Form(saved)));
        var cleared = Form(saved);
        Set(cleared, Global + "Description", "");
        Require(AnalyzerSettingsForm.Apply(saved, cleared).GlobalSettings[0].Description == "");
        Require(AnalyzerSettingsForm.Apply(original, Form(original)).GlobalSettings[1].Description == "");
        var legacy = Form(original);
        legacy.Remove(Global + "Description");
        Require(AnalyzerSettingsForm.Apply(original, legacy).GlobalSettings[0].Description == original.GlobalSettings[0].Description);
      });
      Check("Delta relation roundtrip for GlobalSetting, SMS and OffTrigger", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Global + "Trigger_i0|MarketTrendRelation", "Delta");
        Set(form, Single + "Trigger_i0|MarketTrendRelation", "Delta");
        Set(form, Single + "OffTrigger_i0|MarketTrendRelation", "Delta");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.GlobalSettings[0].Triggers[0].MarketTrendRelation == "Delta");
        Require(saved.SingleMarketSettings[0].Triggers[0].MarketTrendRelation == "Delta");
        Require(saved.SingleMarketSettings[0].OffTriggers[0].MarketTrendRelation == "Delta");
      });
      Check("Delta lookbacks survive editing, reordering and clearing across Global, SMS and OffTrigger", () =>
      {
        WithFile((directory, source) =>
        {
          var form = Form(source);
          string[] rows = { Global + "Trigger_i0|", Single + "Trigger_i0|", Single + "OffTrigger_i0|" };
          foreach (string row in rows) Set(form, row + "MarketTrendRelation", "Delta");
          Set(form, rows[0] + "DeltaLookbackMinutes", "15");
          Set(form, rows[1] + "DeltaLookbackMinutes", "30");
          Set(form, rows[2] + "DeltaLookbackMinutes", "120");
          form[Global + "TriggerOrder"] = new[] { "new_slow", "i0", "i1" };
          AddMetric(form, Global, "new_slow", "PriceTrend", "Slow", "0", "");
          Set(form, Global + "Trigger_new_slow|MarketTrendRelation", "Delta");
          Set(form, Global + "Trigger_new_slow|DeltaLookbackMinutes", "90");
          AnalyzerSettingsStore.Save(directory, form);
          string path = Path.Combine(directory, "settings.analyzer.json");
          var saved = JsonConvert.DeserializeObject<AnalyzerSettingsWrapper>(File.ReadAllText(path)).AnalyzerSettings;
          Require(saved.MarketAnalyzer.MarketTrends.Single().TrendMinutes == 60);
          Require(saved.GlobalSettings[0].Triggers.Select(t => t.DeltaLookbackMinutes).SequenceEqual(new int?[] { 90, 15, null }));
          Require(saved.SingleMarketSettings[0].Triggers[0].DeltaLookbackMinutes == 30);
          Require(saved.SingleMarketSettings[0].OffTriggers[0].DeltaLookbackMinutes == 120);
          var edited = Form(saved);
          Equal(saved, AnalyzerSettingsForm.Apply(saved, edited));
          Require(edited[rows[0] + "DeltaLookbackMinutes"].Single() == "90");
          edited.Remove(rows[0] + "DeltaLookbackMinutes");
          Equal(saved, AnalyzerSettingsForm.Apply(saved, edited));
          Set(edited, rows[0] + "MarketTrendRelation", "Absolute"); // Disabled lookback is omitted.
          Set(edited, Global + "Trigger_i1|DeltaLookbackMinutes", "");
          Set(edited, rows[1] + "DeltaLookbackMinutes", "");
          Set(edited, rows[2] + "MarketTrendRelation", "RelativeTrigger");
          edited.Remove(rows[2] + "DeltaLookbackMinutes");
          AnalyzerSettingsStore.Save(directory, edited);
          Require(!File.ReadAllText(path).Contains("DeltaLookbackMinutes"));
        });
      });
      Check("Monitor rejects invalid Delta lookbacks before saving", () =>
      {
        foreach (string row in new[] { Global + "Trigger_i0|", Single + "Trigger_i0|", Single + "OffTrigger_i0|" })
          foreach (string invalid in new[] { "0", "-5", "3", "0.5", "2147483648" })
            Reject(form =>
            {
              Set(form, row + "MarketTrendRelation", "Delta");
              Set(form, row + "DeltaLookbackMinutes", invalid);
            });
        Reject(form => Set(form, Global + "Trigger_i0|DeltaLookbackMinutes", "15"));
      });
      Check("Global log separates multiple lengths from absolute, unavailable and implicit PriceTrend results", () =>
      {
        GlobalSettingTriggerSummary Reading(int? minutes, double? value, string result) => new()
        {
          MarketTrendName = "M30", Metric = "Breadth", MetricWasExplicit = true, Value = value,
          MarketTrendRelation = minutes == null ? "Absolute" : "Delta", DeltaLookbackMinutes = minutes, Result = result
        };
        var activation = new GlobalSettingSummary
        {
          TriggerDetails = new()
          {
            Reading(null, 55, "FALSE"), Reading(15, -2, "TRUE"), Reading(15, -2, "FALSE"),
            Reading(30, 0, "FALSE"), Reading(60, null, "UNAVAILABLE"),
            new() { MarketTrendName = "M30", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 15, Value = 0.002 }
          },
          MarketMetricSnapshots = new()
          {
            new() { MarketTrendName = "M30", Metric = "Breadth", Value = 55, UsedInTriggerSet = true, TriggerConditionTrue = true }
          }
        };
        var entries = new Monitor.Pages.StatusSummaryModel().GetGlobalSettingLogMetrics(activation);
        Require(entries.Count == 5 && entries.Single(e => e.TriggerConditionTrue).Text.Contains("Delta 15m: -2%"));
        Require(entries.Single(e => e.IsUnavailable).Text.Contains("Delta 60m: UNAVAILABLE"));
        Require(entries.Any(e => e.Text.Contains("Delta 30m: 0%")) && entries.Any(e => e.Text.Contains("Delta 15m: 0.002%")));
        Require(!entries.Single(e => e.Text.Contains("55.00%")).TriggerConditionTrue);
      });
      Check("Monitor publishes exact lookbacks and refuses stale or missing SMS comparisons", CheckDeltaSnapshot);
      CheckDeltaComparisons();
      Check("complete no-edit form roundtrip", () =>
      {
        var source = Baseline();
        Equal(source, AnalyzerSettingsForm.Apply(source, Form(source)));
      });
      Check("form roundtrip preserves a paired terminal market fallback and strict positive boundary", () =>
      {
        var source = Baseline();
        var strong = source.SingleMarketSettings[0];
        strong.StopProcessWhenTriggered = true;
        strong.OffTriggers.Clear();
        strong.IndeterminateFallbackSetting = "Early";
        strong.Triggers[0].MinChange = double.Epsilon;
        var early = JsonConvert.DeserializeObject<SingleMarketSetting>(JsonConvert.SerializeObject(strong))!;
        early.SettingName = "Early";
        early.IndeterminateFallbackSetting = null;
        source.SingleMarketSettings.Add(early);
        var saved = AnalyzerSettingsForm.Apply(source, Form(source));
        Require(saved.SingleMarketSettings[0].IndeterminateFallbackSetting == "Early");
        Require(saved.SingleMarketSettings[0].Triggers[0].MinChange == double.Epsilon);
      });
      Check("nested votes retain activation and off-trigger tags through Monitor save and reload", () =>
      {
        var source = Baseline();
        var form = Form(source);
        Set(form, Global + "TriggerConnection", "AtLeast(1, A, B)");
        Set(form, Single + "TriggerConnection", "Exactly(1, A && C, AtMost(1, V, D))");
        Set(form, Single + "OffTriggerConnection", "AtLeast(2, ExitPrice, Clock, Volume, ExitCorrelation)");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        var restored = AnalyzerSettingsForm.Apply(saved, Form(saved));
        Require(restored.GlobalSettings[0].TriggerConnection == "AtLeast(1, A, B)");
        Require(restored.SingleMarketSettings[0].TriggerConnection == "Exactly(1, A && C, AtMost(1, V, D))");
        Require(restored.SingleMarketSettings[0].OffTriggerConnection == "AtLeast(2, ExitPrice, Clock, Volume, ExitCorrelation)");
        Equal(source.SingleMarketSettings[0].OffTriggers, restored.SingleMarketSettings[0].OffTriggers);
      });
      Check("same-trend global row edits only its own metric", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Global + "Trigger_i1|MinChange", "57.123456789012345");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Equal(source.GlobalSettings[0].Triggers[0], saved.GlobalSettings[0].Triggers[0]);
        Require(saved.GlobalSettings[0].Triggers[1].MinChange == Double.Parse("57.123456789012345", CultureInfo.InvariantCulture));
        Require(saved.GlobalSettings[0].Triggers[1].Tag == "B" && saved.GlobalSettings[0].Triggers[1].Metric == "Breadth");
      });
      Check("same-trend global delete uses row identity", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Global + "TriggerOrder", "i1"); Set(form, Global + "TriggerConnection", "AND");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.GlobalSettings[0].Triggers.Count == 1);
        Equal(source.GlobalSettings[0].Triggers[1], saved.GlobalSettings[0].Triggers[0]);
      });
      Check("trigger order is posted order", () =>
      {
        var source = Baseline(); var form = Form(source);
        form[Global + "TriggerOrder"] = new[] { "i1", "i0" };
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Equal(source.GlobalSettings[0].Triggers[1], saved.GlobalSettings[0].Triggers[0]);
        Equal(source.GlobalSettings[0].Triggers[0], saved.GlobalSettings[0].Triggers[1]);
      });
      Check("multiple new rows on the same trend remain distinct", () =>
      {
        var source = Baseline(); var form = Form(source);
        form[Global + "TriggerOrder"] = new[] { "i0", "i1", "new_a", "new_b" };
        AddMetric(form, Global, "new_a", "PriceTrend", "C", "0.123456789012345", "");
        AddMetric(form, Global, "new_b", "Breadth", "D", "61.23456789012345", "");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.GlobalSettings[0].Triggers.Count == 4);
        Require(saved.GlobalSettings[0].Triggers[2].Tag == "C" && saved.GlobalSettings[0].Triggers[3].Tag == "D");
      });
      Check("SMS activation rows retain interleaved order and all hidden fields", () =>
      {
        var source = Baseline();
        Equal(source.SingleMarketSettings[0].Triggers, AnalyzerSettingsForm.Apply(source, Form(source)).SingleMarketSettings[0].Triggers);
      });
      Check("age and volume tags are editable without losing inactive fields", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Single + "Trigger_i1|Tag", "Young"); Set(form, Single + "Trigger_i2|Tag", "Liquid");
        Set(form, Single + "TriggerConnection", "(A && Young) || (Liquid && D)");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        var expected = Clone(source.SingleMarketSettings[0].Triggers);
        expected[1].Tag = "Young"; expected[2].Tag = "Liquid";
        Equal(expected, saved.SingleMarketSettings[0].Triggers);
      });
      Check("OffTrigger metric and tag edits affect one same-trend row", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Single + "OffTrigger_i3|Metric", "RelativeStrengthBTC");
        Set(form, Single + "OffTrigger_i3|Tag", "ExitRS");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        var expected = Clone(source.SingleMarketSettings[0].OffTriggers);
        expected[3].Metric = "RelativeStrengthBTC"; expected[3].Tag = "ExitRS";
        Equal(expected, saved.SingleMarketSettings[0].OffTriggers);
      });
      Check("OffTrigger deletion and reordering preserve remaining timed and volume rows", () =>
      {
        var source = Baseline(); var form = Form(source);
        form[Single + "OffTriggerOrder"] = new[] { "i2", "i1", "i3" };
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Equal(new[] { source.SingleMarketSettings[0].OffTriggers[2], source.SingleMarketSettings[0].OffTriggers[1], source.SingleMarketSettings[0].OffTriggers[3] }, saved.SingleMarketSettings[0].OffTriggers);
      });
      Check("remove every off-trigger is explicit", () =>
      {
        var source = Baseline(); var form = Form(source); form.Remove(Single + "OffTriggerOrder");
        Require(AnalyzerSettingsForm.Apply(source, form).SingleMarketSettings[0].OffTriggers.Count == 0);
      });
      Check("unrendered trigger lists and advanced settings survive", () =>
      {
        var source = Baseline(); var form = Form(source);
        form.Remove(Global + "TriggersRendered"); form.Remove(Single + "OffTriggersRendered");
        foreach (string key in form.Keys.Where(key => key.EndsWith("|BreadthExtremeLookbackMinutes") || key.EndsWith("|CorrelationLookback") || key.EndsWith("|ATRPBreadthThreshold")).ToArray()) form.Remove(key);
        Equal(source, AnalyzerSettingsForm.Apply(source, form));
      });
      Check("checkbox false and true values are independent", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, Single + "RefreshOffTriggers", "false");
        form[Single + "StopProcessWhenTriggered"] = new[] { "false", "on" };
        var saved = AnalyzerSettingsForm.Apply(source, form).SingleMarketSettings[0];
        Require(!saved.RefreshOffTriggers && saved.StopProcessWhenTriggered);
      });
      Check("property strings numbers booleans formulas and suffixes roundtrip", () =>
      {
        var source = Baseline();
        Equal(source.GlobalSettings[0].PairsProperties, AnalyzerSettingsForm.Apply(source, Form(source)).GlobalSettings[0].PairsProperties);
      });
      Check("Global and SMS PAIRS formulas preserve metric references and availability", () =>
      {
        var source = Baseline();
        source.GlobalSettings[0].PairsProperties["DEFAULT_AA_FORMULA"] = "{SharedTrend.Breadth}";
        source.GlobalSettings[0].PairsProperties["DEFAULT_AB_FORMULA"] = "{sharedtrend.BREADTH.Available}";
        source.SingleMarketSettings[0].PairsProperties["DEFAULT_AC_FORMULA"] = "{SharedTrend.RelativeStrengthBTC}";
        source.SingleMarketSettings[0].PairsProperties["DEFAULT_AD_FORMULA"] = "{SharedTrend.RelativeStrengthBTC.Available}";
        Equal(source, AnalyzerSettingsForm.Apply(source, Form(source)));
      });
      Check("remove all properties retains unrelated sections", () =>
      {
        var source = Baseline(); var form = Form(source);
        foreach (string key in form.Keys.Where(key => key.StartsWith(Global + "PairsProperty_", StringComparison.Ordinal)).ToArray()) form.Remove(key);
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.GlobalSettings[0].PairsProperties.Count == 0);
        Equal(source.SingleMarketSettings, saved.SingleMarketSettings);
      });
      Check("raw names and reference spelling survive HTML options", () =>
      {
        var source = Baseline(); source.MarketAnalyzer.MarketTrends[0].Name = "Trend & 'quoted'";
        foreach (var trigger in source.GlobalSettings.SelectMany(setting => setting.Triggers)) trigger.MarketTrendName = "trend & 'quoted'";
        foreach (var trigger in source.SingleMarketSettings.SelectMany(setting => setting.Triggers).Where(trigger => trigger.AgeDaysLowerThan == 0 && trigger.Min24hVolume == 0)) trigger.MarketTrendName = "trend & 'quoted'";
        foreach (var trigger in source.SingleMarketSettings.SelectMany(setting => setting.OffTriggers).Where(trigger => trigger.HoursSinceTriggered == 0 && trigger.Min24hVolume == 0)) trigger.MarketTrendName = "trend & 'quoted'";
        Equal(source, AnalyzerSettingsForm.Apply(source, Form(source)));
      });
      Check("culture does not round or reinterpret numeric fields", () =>
      {
        CultureInfo prior = CultureInfo.CurrentCulture;
        try
        {
          CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
          var source = Baseline(); Equal(source, AnalyzerSettingsForm.Apply(source, Form(source)));
        }
        finally { CultureInfo.CurrentCulture = prior; }
      });
      Check("stale revision rejects without mutating source", () => Reject(form => Set(form, "AnalyzerSettingsRevision", "old")));
      Check("incomplete AJAX page rejects", () => Reject(form => Set(form, "AnalyzerSettingsReady", "false")));
      Check("duplicate row identity rejects", () => Reject(form => form[Global + "TriggerOrder"] = new[] { "i0", "i0" }));
      Check("noncanonical index alias rejects", () => Reject(form => form[Global + "TriggerOrder"] = new[] { "i00", "i1" }));
      Check("repeated scalar field rejects", () => Reject(form => form[Global + "Trigger_i0|Metric"] = new[] { "PriceTrend", "Breadth" }));
      Check("missing reference rejects atomically", () => Reject(form => Set(form, Global + "Trigger_i1|MarketTrendName", "DeletedTrend")));
      Check("malformed expression rejects atomically", () => Reject(form => Set(form, Single + "TriggerConnection", "A && (")));
      Check("new setting identities permit several additions", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, "MarketAnalyzer_SingleMarketSetting_new_one|SettingName", "FirstNew");
        Set(form, "MarketAnalyzer_SingleMarketSetting_new_two|SettingName", "SecondNew");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.SingleMarketSettings.Count == 3 && saved.SingleMarketSettings[1].SettingName == "FirstNew" && saved.SingleMarketSettings[2].SettingName == "SecondNew");
      });
      Check("removing the only default fallback is rejected", () => Reject(form =>
      {
        foreach (string key in form.Keys.Where(key => key.StartsWith("MarketAnalyzer_GlobalSetting_Default|", StringComparison.Ordinal)).ToArray()) form.Remove(key);
      }));
      Check("unsupported candle interval is rejected", () => Reject(form => Set(form, "MarketAnalyzer_CandleIntervalMinutes", "2")));
      Check("incompatible timeframe is retained with warning", () =>
      {
        var source = Baseline(); var form = Form(source);
        Set(form, "MarketAnalyzer_CandleIntervalMinutes", "3");
        Set(form, "MarketAnalyzer_MarketTrend_SharedTrend|TrendMinutes", "20");
        var saved = AnalyzerSettingsForm.Apply(source, form);
        Require(saved.MarketAnalyzer.CandleIntervalMinutes == 3 && saved.MarketAnalyzer.MarketTrends[0].TrendMinutes == 20);
        Require(Core.MarketAnalyzer.MarketData.MarketTrendTimeframe.GetIssues(saved).Count == 1);
      });
      Check("atomic store saves and rejects the second same-revision post", () =>
      {
        WithFile((directory, source) =>
        {
          var form = Form(source); Set(form, Global + "Trigger_i1|MinChange", "59.123456789012345");
          AnalyzerSettingsStore.Save(directory, form);
          string path = Path.Combine(directory, "settings.analyzer.json"); string committed = File.ReadAllText(path);
          bool rejected = false;
          try { AnalyzerSettingsStore.Save(directory, form); } catch (InvalidOperationException) { rejected = true; }
          Require(rejected && File.ReadAllText(path) == committed && File.Exists(path + ".backup"));
          Require(source.GlobalSettings[0].Triggers[1].MinChange == Baseline().GlobalSettings[0].Triggers[1].MinChange);
        });
      });
      Check("failed file replacement leaves original file and source intact", () =>
      {
        WithFile((directory, source) =>
        {
          string path = Path.Combine(directory, "settings.analyzer.json"); string before = File.ReadAllText(path);
          Directory.CreateDirectory(path + ".backup"); // A backup directory cannot be replaced by a file.
          var form = Form(source); Set(form, Global + "Trigger_i1|MinChange", "59"); bool rejected = false;
          try { AnalyzerSettingsStore.Save(directory, form); }
          catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { rejected = true; }
          Require(rejected && File.ReadAllText(path) == before && !Directory.EnumerateFiles(directory, "*.tmp").Any());
          Equal(Baseline(), source);
        });
      });
      Console.WriteLine("Monitor production settings roundtrip checks passed: " + _passed + ".");
      return 0;
    }
    catch (Exception ex) { Console.Error.WriteLine("Monitor settings roundtrip FAILED: " + ex); return 1; }
  }

  private static void CheckDeltaSnapshot()
  {
    var store = new MarketDataStore(1000);
    var start = DateTimeOffset.Parse("2026-12-24T01:00:00Z");
    var interval = TimeSpan.FromMinutes(5);
    var at = start.AddMinutes(65).AddSeconds(1);
    const string symbol = "DELTAUSDT", metric = "PriceTrend";
    var names = new[] { symbol };
    for (int i = 0; i <= 12; i++)
    {
      double close = i == 12 ? 103 : i == 9 ? 101 : 100;
      var open = start.AddMinutes(5 * i);
      store.UpsertCandle(new MarketCandle
      {
        Symbol = symbol, Interval = interval, OpenTimeUtc = open, CloseTimeUtc = open.Add(interval).AddMilliseconds(-1),
        Open = close, High = close, Low = close, Close = close, BaseVolume = 1, QuoteVolume = 1, TradeCount = 1, IsClosed = true
      });
    }
    var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, Metrics = metric };
    var current = MarketTrendAnalyticsEngine.Calculate(trend, names, names, store, interval, at);
    var groups = new Dictionary<int, IReadOnlyCollection<string>> { [15] = new[] { metric }, [30] = new[] { metric }, [60] = new[] { metric } };
    var comparisons = MarketTrendDeltaEngine.CalculateGroups(trend, groups, current, store, interval);
    var published = Clone(MarketTrendAnalyticsMonitorExporter.ToMonitorTrend(current, comparisons));
    string tooltip = new Monitor.Pages.MarketAnalyzerModel().GlobalFeatureTooltip(published, metric, published.MarketMetrics[metric]);
    Require(tooltip.Contains("Delta 15m = 2%") && tooltip.Contains("Delta 30m = 3%") && tooltip.Contains("Delta 60m = UNAVAILABLE"));
    var sms = new Monitor.Pages.ManageSMSModel(new TickerEnvironment())
    {
      Analytics = new() { TimestampUtc = at, Trends = new() { [trend.Name] = published } }
    };
    sms.Summary.AnalysisAsOfUtc = at;
    var trigger = new OffTrigger { MarketTrendName = trend.Name, MarketTrendRelation = "Delta", Metric = metric, MaxChange = 2.5 };
    Require(sms.GetOffTriggerDelta(trigger, symbol).Value == "3%");
    trigger.DeltaLookbackMinutes = 15;
    var fast = sms.GetOffTriggerDelta(trigger, symbol);
    Require(fast.Label.Contains("Delta 15m") && fast.Value == "2%" && fast.ColorClass == "text-success");
    Require(sms.GetOffTriggerDelta(trigger, "MISSINGUSDT").Value == "UNAVAILABLE");
    trigger.DeltaLookbackMinutes = 45;
    Require(sms.GetOffTriggerDelta(trigger, symbol).Value == "UNAVAILABLE");
    trigger.DeltaLookbackMinutes = 15;
    sms.Summary.AnalysisAsOfUtc = at.AddMinutes(5);
    Require(sms.GetOffTriggerDelta(trigger, symbol).Value == "UNAVAILABLE");
    var later = MarketTrendAnalyticsEngine.Calculate(trend, names, names, store, interval, at.AddMinutes(5));
    Require(MarketTrendAnalyticsMonitorExporter.ToMonitorTrend(later, comparisons).DeltasByMinutes.Count == 0);
  }

  private static AnalyzerSettings Baseline() => new AnalyzerSettings
  {
    MarketAnalyzer = new MarketAnalyzer
    {
      DescriptiveName = "2.6.3", StoreDataMaxHours = 240, IntervalMinutes = 5,
      IncludedUnderlyingTypes = new List<string> { "COIN", "equity" },
      MarketTrends = new List<MarketTrend> { new MarketTrend
      {
        Name = "SharedTrend", TrendMinutes = 60,
        Metrics = "PriceTrend,Breadth,RelativeStrengthBTC,CorrelationToBTC,MeanCorrelationToBTC,MedianCorrelationToBTC",
        CorrelationLookback = 37, BreadthExtremeLookbackMinutes = 360, ATRPBreadthThreshold = 0.12345678901234567,
        IgnoredMarkets = "TESTUSDT", DisplayGraph = false
      } }
    },
    GlobalSettings = new List<GlobalSetting>
    {
      new GlobalSetting
      {
        SettingName = "RiskOff", TriggerConnection = "A || B",
        Triggers = new List<Trigger>
        {
          new Trigger { MarketTrendName = "SharedTrend", Metric = "PriceTrend", Tag = "A", MinChange = -0.12345678901234567, MaxChange = 4.567890123456789, MarketTrendRelation = "Absolute" },
          new Trigger { MarketTrendName = "SharedTrend", Metric = "Breadth", Tag = "B", MinChange = 51.23456789012345 }
        },
        PairsProperties = new Dictionary<string, object>
        {
          ["NUMBER"] = 0.12345678901234567,
          ["LARGE"] = 9007199254740993L,
          ["BOOL"] = true,
          ["STRING_NUMBER"] = "001.250",
          ["FORMULA"] = "x > 1 ? 'quoted' : \"a&b\"",
          ["BUY_OFFSET_LITERAL"] = "keep_suffix_inside_name",
          ["BUY_offset"] = 0.0000000123456789
        }
      },
      new GlobalSetting { SettingName = "Default" }
    },
    SingleMarketSettings = new List<SingleMarketSetting>
    {
      new SingleMarketSetting
      {
        SettingName = "Protection", TriggerConnection = "(A && C) || (V && D)", OffTriggerConnection = "OR", RefreshOffTriggers = true,
        AllowedMarkets = "BTCUSDT,ETHUSDT", IgnoredGlobalSettings = "Disabled",
        Triggers = new List<Trigger>
        {
          new Trigger { MarketTrendName = "SharedTrend", Metric = "PriceTrend", Tag = "A", MinChange = -1.2345678901234567, MarketTrendRelation = "Absolute" },
          new Trigger { AgeDaysLowerThan = 7, Tag = "C", Metric = "kept_inactive_age_field", MaxChange = 8.765432109876543 },
          new Trigger { Min24hVolume = 100.12345678901234, Max24hVolume = 2000.9876543210987, Tag = "V", AgeDaysLowerThan = 4, Metric = "kept_inactive_volume_field" },
          new Trigger { MarketTrendName = "SharedTrend", Metric = "CorrelationToBTC", Tag = "D", MinChange = 0.12345678901234567 }
        },
        OffTriggers = new List<OffTrigger>
        {
          new OffTrigger { MarketTrendName = "SharedTrend", Metric = "PriceTrend", Tag = "ExitPrice", MinChange = 0.34567890123456789, MarketTrendRelation = "RelativeTrigger" },
          new OffTrigger { HoursSinceTriggered = 3, Tag = "Clock", Metric = "kept_inactive_time_field", Min24hVolume = 2.1234567890123456 },
          new OffTrigger { Min24hVolume = 33.123456789012345, Max24hVolume = 55.987654321098765, Tag = "Volume", Metric = "kept_inactive_volume_field", MinChange = -0.34567890123456789 },
          new OffTrigger { MarketTrendName = "SharedTrend", Metric = "CorrelationToBTC", Tag = "ExitCorrelation", MaxChange = -0.23456789012345678 }
        },
        PairsProperties = new Dictionary<string, object> { ["DEFAULT_sell_only_mode"] = true }
      }
    }
  };

  // Build browser form fields from the same production row projection used by
  // the AJAX pages, then call the exact transformer invoked by OnPost.
  private static Dictionary<string, string[]> Form(AnalyzerSettings source)
  {
    var form = new Dictionary<string, string[]>(StringComparer.Ordinal);
    Set(form, "AnalyzerSettingsFormVersion", AnalyzerSettingsForm.Version);
    Set(form, "AnalyzerSettingsRevision", AnalyzerSettingsForm.Revision(source));
    Set(form, "AnalyzerSettingsReady", "true");
    Fields(form, source, "AnalyzerSettings_", "UseTemplate", "HeldMarketDefenseProperty");
    foreach (int level in new[] { 1, 2 })
    {
      var rule = source.HeldMarketDefense?.SingleOrDefault(r => r.Level == level);
      string parent = $"MarketAnalyzer_HeldMarketDefense_{level}|";
      Set(form, parent + "Enabled", rule == null ? "false" : "true");
      if (rule == null) continue;
      Fields(form, rule, parent, "TriggerConnection");
      Rows(form, parent, "", AnalyzerSettingsEditor.TriggerRows(rule.Triggers, source.MarketAnalyzer.MarketTrends,
        "HeldMarketDefense", level.ToString(), "USDT"));
    }
    Fields(form, source.MarketAnalyzer, "MarketAnalyzer_", "DescriptiveName", "StoreDataMaxHours", "IntervalMinutes", "CandleIntervalMinutes", "ExcludeMainCurrency", "UseProfitTrailerEnabledPairs", "UseProfitTrailerAllowedUnderlyingTypes");
    Set(form, "MarketAnalyzer_IncludedUnderlyingTypes", String.Join(", ", source.MarketAnalyzer.IncludedUnderlyingTypes));
    foreach (var trend in source.MarketAnalyzer.MarketTrends)
      Fields(form, trend, "MarketAnalyzer_MarketTrend_" + Identity(trend.Name) + "|", "Name", "Platform", "TrendMinutes", "FundingLookbackMinutes", "MaxMarkets", "TrendCurrency", "Metrics", "IgnoredMarkets", "AllowedMarkets", "TrendThreshold", "DisplayGraph", "DisplayOnMarketAnalyzerList", "ExcludeMainCurrency", "ATRPeriod", "VolumeExpansionLookback", "CorrelationLookback", "BreadthExtremeLookbackMinutes", "ATRPBreadthThreshold", "VolumeExpansionBreadthThreshold", "StrongVolumeExpansionThreshold", "TopNVolumeCount");
    foreach (var setting in source.GlobalSettings)
    {
      string identity = Identity(setting.SettingName); string parent = "MarketAnalyzer_GlobalSetting_" + identity + "|";
      Fields(form, setting, parent, "SettingName", "Description");
      Set(form, parent + "UseTemplate", setting.UseTemplate?.ToString().ToLowerInvariant() ?? "inherit");
      if (!setting.SettingName.StartsWith("Default", StringComparison.OrdinalIgnoreCase))
      {
        Fields(form, setting, parent, "TriggerConnection");
        Rows(form, parent, "", AnalyzerSettingsEditor.TriggerRows(setting.Triggers, source.MarketAnalyzer.MarketTrends, "GlobalSetting", identity, "USDT"));
      }
      Properties(form, parent, "GlobalSetting", identity, "Pairs", setting.PairsProperties);
      Properties(form, parent, "GlobalSetting", identity, "DCA", setting.DCAProperties);
      Properties(form, parent, "GlobalSetting", identity, "Indicators", setting.IndicatorsProperties);
    }
    foreach (var setting in source.SingleMarketSettings)
    {
      string identity = Identity(setting.SettingName); string parent = "MarketAnalyzer_SingleMarketSetting_" + identity + "|";
      Fields(form, setting, parent, "SettingName", "TriggerConnection", "OffTriggerConnection", "IgnoredMarkets", "AllowedMarkets", "IgnoredGlobalSettings", "AllowedGlobalSettings", "StopProcessWhenTriggered", "RefreshOffTriggers");
      Rows(form, parent, "", AnalyzerSettingsEditor.TriggerRows(setting.Triggers, source.MarketAnalyzer.MarketTrends, "SingleMarketSetting", identity, "USDT"));
      Rows(form, parent, "Off", AnalyzerSettingsEditor.OffTriggerRows(setting.OffTriggers, source.MarketAnalyzer.MarketTrends, identity, "USDT"));
      Properties(form, parent, "SingleMarketSetting", identity, "Pairs", setting.PairsProperties);
      Properties(form, parent, "SingleMarketSetting", identity, "DCA", setting.DCAProperties);
      Properties(form, parent, "SingleMarketSetting", identity, "Indicators", setting.IndicatorsProperties);
    }
    return form;
  }

  private static void Rows(Dictionary<string, string[]> form, string parent, string off, object[] rows)
  {
    Set(form, parent + off + "TriggersRendered", "true");
    var data = JArray.FromObject(rows);
    form[parent + off + "TriggerOrder"] = data.Select(row => (string)row["rowId"]).ToArray();
    foreach (var row in data)
    {
      string prefix = parent + off + "Trigger_" + row["rowId"] + "|";
      string kind = (string)row["kind"];
      Set(form, prefix + "Kind", kind); Set(form, prefix + "Tag", (string)row["tag"]);
      if (kind == "metric")
      {
        Set(form, prefix + "MarketTrendName", Selected((string)row["marketTrends"]));
        Set(form, prefix + "Metric", (string)row["metric"]);
        void Windows(string key, JToken reading)
        {
          string relation = (string)reading["relation"];
          if (MarketTrendDeltaSelection.IsDeltaRelation(relation))
            Set(form, key + "DeltaLookbackMinutes", (string)reading["deltaLookbackMinutes"]);
          if (MarketTrendDeltaSelection.IsScaled(relation))
            Set(form, key + "DeltaReferenceMinutes", (string)reading["deltaReferenceMinutes"]);
          if (MarketTrendDeltaSelection.IsAcceleration(relation))
            Set(form, key + "DeltaLongLookbackMinutes", (string)reading["deltaLongLookbackMinutes"]);
        }
        Set(form, prefix + "MarketTrendRelation", Selected((string)row["marketTrendRelations"]));
        Windows(prefix, row);
        foreach (var (field, name) in new[] { ("MinChange", "minChange"), ("MaxChange", "maxChange") })
        {
          if (row[name + "From"] is JObject bound)
          {
            Set(form, prefix + field + "Mode", "live");
            string nested = prefix + field + "From.";
            Set(form, nested + "MarketTrendName", Selected((string)bound["marketTrends"]));
            Set(form, nested + "Metric", (string)bound["metric"]);
            Set(form, nested + "MarketTrendRelation", (string)bound["relation"]);
            Set(form, nested + "Scope", (string)bound["scope"]);
            Set(form, nested + "Multiplier", (string)bound["multiplier"]);
            Windows(nested, bound);
          }
          else
          {
            Set(form, prefix + field + "Mode", "fixed");
            Set(form, prefix + field, (string)row[name]);
          }
        }
      }
      else if (kind == "volume")
      {
        Set(form, prefix + "Min24hVolume", (string)row["min24hVolume"]);
        Set(form, prefix + "Max24hVolume", (string)row["max24hVolume"]);
      }
      else if (kind == "age") Set(form, prefix + "AgeDaysLowerThan", (string)row["coinAgeDays"]);
      else Set(form, prefix + "HoursSinceTriggered", (string)row["hoursSinceTriggered"]);
    }
  }

  private static void Properties(Dictionary<string, string[]> form, string parent, string type, string identity, string kind, Dictionary<string, object> properties)
  {
    Set(form, parent + kind + "PropertiesRendered", "true");
    foreach (var row in JArray.FromObject(AnalyzerSettingsEditor.PropertyRows(properties, type, identity, kind)))
    {
      string key = parent + kind + "Property_" + row["rowId"];
      Set(form, key, (string)row["propertyKeySimple"]);
      Set(form, key + "|Value", (string)row["value"]);
      Set(form, key + "|ValueMode", Selected((string)row["valueModes"]));
    }
  }

  private static void Fields(Dictionary<string, string[]> form, object source, string prefix, params string[] fields)
  {
    foreach (string field in fields)
    {
      object value = source.GetType().GetProperty(field).GetValue(source);
      if (value is bool flag) form[prefix + field] = flag ? new[] { "false", "on" } : new[] { "false" };
      else Set(form, prefix + field, AnalyzerSettingsEditor.PropertyValue(value));
    }
  }

  private static string Selected(string html)
  {
    var options = XElement.Parse("<select>" + html + "</select>").Elements("option").ToArray();
    return (string)(options.FirstOrDefault(option => option.Attribute("selected") != null) ?? options.First()).Attribute("value");
  }
  private static string Identity(string name) => SystemHelper.StripBadCode(name, Constants.WhiteListNames);
  private static void Set(Dictionary<string, string[]> form, string key, string value) => form[key] = new[] { value ?? "" };
  private static void AddMetric(Dictionary<string, string[]> form, string parent, string id, string metric, string tag, string min, string max)
  {
    string prefix = parent + "Trigger_" + id + "|";
    Set(form, prefix + "Kind", "metric"); Set(form, prefix + "MarketTrendName", "SharedTrend");
    Set(form, prefix + "Metric", metric); Set(form, prefix + "Tag", tag);
    Set(form, prefix + "MinChange", min); Set(form, prefix + "MaxChange", max);
  }
  private static void Reject(Action<Dictionary<string, string[]>> edit)
  {
    var source = Baseline(); string before = JsonConvert.SerializeObject(source); var form = Form(source); edit(form);
    bool rejected = false;
    try { AnalyzerSettingsForm.Apply(source, form); } catch (InvalidOperationException) { rejected = true; }
    Require(rejected && JsonConvert.SerializeObject(source) == before);
  }
  private static T Clone<T>(T value) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(value));
  private static void WithFile(Action<string, AnalyzerSettings> test)
  {
    string directory = Path.Combine(Path.GetTempPath(), "PTMagic-MonitorRoundTrip-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
      var source = Baseline(); File.WriteAllText(Path.Combine(directory, "settings.analyzer.json"), JsonConvert.SerializeObject(new AnalyzerSettingsWrapper { AnalyzerSettings = source }));
      test(directory, source);
    }
    finally { Directory.Delete(directory, true); }
  }
  private sealed class TickerEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
  {
    public string WebRootPath { get; set; } = "";
    public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } =
      new Microsoft.Extensions.FileProviders.NullFileProvider();
    public string ApplicationName { get; set; } = "MonitorSettingsRoundTrip";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = "";
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
      new Microsoft.Extensions.FileProviders.NullFileProvider();
  }

  private static void Equal(object expected, object actual) => Require(JToken.DeepEquals(JToken.FromObject(expected), JToken.FromObject(actual)));
  private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Assertion failed."); }
  private static void Check(string name, Action test) { test(); _passed++; Console.WriteLine("PASS " + name); }
}
