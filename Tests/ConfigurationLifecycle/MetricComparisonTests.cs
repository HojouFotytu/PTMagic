using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

internal static partial class Program
{
  private static void CheckMetricComparisons()
  {
    Check("Global, held defense, SMS and OffTrigger use live bounds at the raid cutoff and retain the evidence", () =>
    {
      using var fixture = new Fixture();
      const string symbol = "BTCUSDT";
      var bot = fixture.Bot;
      var configuration = fixture.Configuration;
      configuration.GeneralSettings.Application.DecisionHistoryEnabled = true;
      var settings = configuration.AnalyzerSettings;
      var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, Metrics = "PriceTrend", Platform = "Exchange" };
      var second = new MarketTrend { Name = "M5", TrendMinutes = 5, Metrics = "ATRP,PriceTrend", Platform = "Exchange" };
      settings.MarketAnalyzer.MarketTrends.AddRange([trend, second]);
      var pace = new Trigger
      {
        Tag = "Pace", MarketTrendName = trend.Name, MarketTrendRelation = "DeltaAcceleration",
        DeltaLookbackMinutes = 15, DeltaLongLookbackMinutes = 60,
        MinChangeFrom = new MetricBound { MarketTrendName = "M5", Metric = "PriceTrend", Multiplier = -0.5 }
      };
      var global = new GlobalSetting { SettingName = "Live", Triggers = [pace] };
      settings.GlobalSettings.Insert(0, global);
      settings.HeldMarketDefenseProperty = "GLOBAL_Z_FORMULA";
      settings.HeldMarketDefense = [new HeldMarketDefenseRule { Level = 1, Triggers = [pace] }];
      File.AppendAllLines(fixture.DefaultPreset("pairs.properties"), ["GLOBAL_Z_FORMULA = 0"]);
      fixture.CompileClean();
      var activation = new Trigger
      {
        MarketTrendName = trend.Name, Metric = "PriceTrend", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 15,
        MinChangeFrom = new MetricBound { MarketTrendName = "M5", Metric = "ATRP", Multiplier = 0.5 },
        MaxChange = 31
      };
      var off = new OffTrigger
      {
        MarketTrendName = trend.Name, Metric = "PriceTrend", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 60,
        MaxChangeFrom = new MetricBound { MarketTrendName = "M5", Metric = "PriceTrend", Scope = "Market", Multiplier = 0.1 }
      };
      fixture.Sms.Triggers = [activation];
      fixture.Sms.OffTriggers = [off];
      fixture.Sms.RefreshOffTriggers = false;
      bot.MarketList = [symbol];
      fixture.RecentVolume(100);
      var runtime = typeof(BinanceFuturesAnalyticsRuntime);
      var savedCurrent = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      var savedDeltas = BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses;
      try
      {
        var now = DateTimeOffset.UtcNow;
        FeatureValueSnapshot Point(double v, int age = 0) => new()
        {
          IsValid = true, Value = v, SourceDataTimestampUtc = now.AddMinutes(-age), CalculatedAtUtc = now
        };
        var value = Point(10);
        MarketTrendDeltaAnalysisSnapshot Delta(int minutes, double previous)
        {
          var change = MarketTrendDeltaEngine.Compare(value, Point(previous, minutes), now);
          var readings = new Dictionary<string, MetricDeltaObservation> { ["PriceTrend"] = change };
          return new MarketTrendDeltaAnalysisSnapshot
          {
            MarketTrendName = trend.Name, LookbackMinutes = minutes, MarketMetrics = readings,
            AssetMetrics = new Dictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>> { [symbol] = readings }
          };
        }
        // +30 in 15 minutes after -45 in 45 minutes gives acceleration +45.
        var delta = Delta(15, -20);
        typeof(MarketTrendDeltaAnalysisSnapshot).GetProperty("AdditionalLookbacks").SetValue(delta,
          new Dictionary<int, MarketTrendDeltaAnalysisSnapshot> { [60] = Delta(60, 25) });
        var values = new Dictionary<string, FeatureValueSnapshot> { ["PriceTrend"] = value };
        var other = new Dictionary<string, FeatureValueSnapshot> { ["PriceTrend"] = Point(-90, 1) };
        var assets = new Dictionary<string, FeatureValueSnapshot> { ["PriceTrend"] = Point(-200), ["ATRP"] = Point(60) };
        MarketTrendAnalysisSnapshot Snapshot(MarketTrend t, DateTimeOffset at, Dictionary<string, FeatureValueSnapshot> market,
          Dictionary<string, FeatureValueSnapshot> asset) => new()
        {
          MarketTrendName = t.Name, TrendMinutes = t.TrendMinutes, CalculatedAtUtc = at, MarketMetrics = market,
          AssetMetrics = new Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> { [symbol] = asset }
        };
        var current = new Dictionary<string, MarketTrendAnalysisSnapshot>
        {
          ["M30"] = Snapshot(trend, now, values, values), ["M5"] = Snapshot(second, now, other, assets)
        };
        SetStatic(runtime, "_currentTrendAnalyses", current);
        SetStatic(runtime, "_currentDeltaAnalyses", new Dictionary<string, MarketTrendDeltaAnalysisSnapshot> { ["M30"] = delta });
        object[] args = { bot.ActiveSetting, new List<string>() };
        Call(bot, "CheckGlobalSettingsTriggers", args);
        Require(ReferenceEquals(args[0], global));
        var detail = Get<List<GlobalSettingTriggerSummary>>(bot, "_selectedGlobalTriggerDetails").Single();
        Require(detail.Value == 45 && detail.PlainDelta == 30 && detail.DeltaLongLookbackMinutes == 60 &&
          detail.MinChange == 45 && detail.Result == "TRUE" && detail.ComparisonDetail.Contains("M5.PriceTrend"));
        Call(bot, "ApplyHeldMarketDefense");
        Call(bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Last().HeldMarketDefenseLevel == 1);
        Require(bot.LastRuntimeSummary.HeldDefenseComparisons.Single().Contains("M30.PriceTrend"));
        Call(bot, "ApplySingleMarketSettings");
        Require(bot.TriggeredSingleMarketSettings.ContainsKey(symbol));
        var inputs = Get<Dictionary<string, DecisionMetricInput>>(bot, "_decisionInputs");
        Require(inputs.Values.Any(i => i.Scope == "SMS activation" && i.Comparison.Minimum.Threshold == 30 &&
          i.Comparison.Minimum.Reading.Symbol == symbol));
        using var writer = new StringWriter();
        DecisionHistoryCodec.WriteLine(writer, new DecisionHistoryRecord { MetricInputs = inputs.Values.ToArray() });
        var decoded = DecisionHistoryCodec.ReadLine(writer.ToString()).MetricInputs;
        Require(decoded.Single(i => i.Scope == "HeldMarketDefense").Comparison is
          { Reading: { PlainDelta: 30, Value: 45, LongLookbackMinutes: 60 }, Minimum: { Threshold: 45, Multiplier: -0.5 } });

        activation.MaxChange = 30;
        Require(!MarketTrendMetricTriggerResolver.Evaluate(configuration, trend, activation, symbol).Triggered);
        off.MaxChangeFrom.Scope = null;
        Require(!MarketTrendMetricTriggerResolver.Evaluate(configuration, trend, off, symbol).Triggered);
        off.MaxChangeFrom.Scope = "Market";
        current["M5"] = Snapshot(second, now.AddMinutes(-1), other, assets);
        Require(!MarketTrendMetricTriggerResolver.Evaluate(configuration, trend, off, symbol).Available);
        current["M5"] = Snapshot(second, now, other, assets);
        other.Clear();
        fixture.BeforeRaid();
        Call(bot, "ApplySingleMarketSettings");
        Require(bot.TriggeredSingleMarketSettings.ContainsKey(symbol));
        Require(inputs.Values.Any(i => i.Scope == "SMS OffTrigger" && !i.Available &&
          i.Comparison.Maximum.Threshold == null && i.Comparison.Reading.Value == -15));
        Require(bot.LastRuntimeSummary.OffTriggerReadings.Values.Single().Result == "UNAVAILABLE");
        other["PriceTrend"] = Point(-90);
        fixture.BeforeRaid();
        Call(bot, "ApplySingleMarketSettings");
        Require(!bot.TriggeredSingleMarketSettings.ContainsKey(symbol));
        Require(bot.LastRuntimeSummary.OffTriggerReadings.Values.Single().MaxChange == -9);
        // A derived market comparison can itself be a bound on an asset.
        activation.MaxChangeFrom = new MetricBound
        {
          MarketTrendName = "M30", Scope = "Market", Metric = "PriceTrend",
          MarketTrendRelation = "DeltaAcceleration", DeltaLookbackMinutes = 15, DeltaLongLookbackMinutes = 60
        };
        activation.ClearMaxChange();
        var bounded = MarketTrendMetricTriggerResolver.Evaluate(configuration, trend, activation, symbol);
        Require(bounded.Triggered && bounded.Evidence.Maximum.Threshold == 45 &&
          bounded.Evidence.Maximum.Reading is { PlainDelta: 30, LongLookbackMinutes: 60, Symbol: null });
        activation.MaxChangeFrom.DeltaLongLookbackMinutes = 120;
        Require(!MarketTrendMetricTriggerResolver.Evaluate(configuration, trend, activation, symbol).Available);
        Require(!MarketTrendMetricTriggerResolver.TryResolveGlobal(configuration, trend, "PriceTrend",
          "DeltaScaeld", out _, out _));
      }
      finally
      {
        SetStatic(runtime, "_currentTrendAnalyses", savedCurrent);
        SetStatic(runtime, "_currentDeltaAnalyses", savedDeltas);
      }
    });
  }
}
