using System.Globalization;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;

internal static partial class Program
{
  private static void CheckDerivedPairsFormulas()
  {
    Check("PAIRS alone schedules Delta, scaled history and both acceleration offsets for Global and SMS delivery", () =>
    {
      using var fixture = new Fixture();
      var bot = fixture.Bot;
      var settings = fixture.Configuration.AnalyzerSettings;
      var trend = new MarketTrend { Name = "M5", TrendMinutes = 5, Metrics = "Breadth,PriceTrend,MedianATRP" };
      settings.MarketAnalyzer.MarketTrends.Add(trend);
      var pairs = bot.ActiveSetting.PairsProperties;
      pairs["DEFAULT_AA_FORMULA"] = "{M5.Breadth.DeltaScaled.5.15}";
      pairs["DEFAULT_AB_FORMULA"] = "{M5.Breadth.DeltaScaled.5.15.Available}";
      pairs["DEFAULT_AC_FORMULA"] = "{M5.Breadth.DeltaAcceleration.5.20}";
      pairs["DEFAULT_AD_FORMULA"] = "{M5.Breadth.DeltaAcceleration.5.20.Available}";
      pairs["DEFAULT_AE_FORMULA"] = "{M5.MedianATRP.Delta.5}";
      pairs["DEFAULT_AF_FORMULA"] = "{M5.MedianATRP.Delta.5.Available}";
      pairs["DEFAULT_AG_FORMULA"] = "{M5.PriceTrend.Delta.5}";
      pairs["DEFAULT_AH_FORMULA"] = "{M5.PriceTrend.Delta.5.Available}";
      pairs["DEFAULT_AI_FORMULA"] = "{M5.Breadth.DeltaScaled.5}";
      pairs["DEFAULT_AJ_FORMULA"] = "{M5.Breadth.DeltaScaled.5.Available}";
      var sms = fixture.Sms;
      sms.PairsProperties["AG_FORMULA"] = "{m5.PriceTrend.delta.5}";
      sms.PairsProperties["AH_FORMULA"] = "{M5.PriceTrend.Delta.5.Available}";
      File.AppendAllLines(fixture.DefaultPreset("pairs.properties"),
        pairs.Keys.Where(k => k.EndsWith("_FORMULA")).Select(k => k + " = 0"));
      fixture.CompileClean();
      TriggerConfigurationValidator.ThrowIfInvalid(settings);

      var groups = MarketTrendDeltaSelection.GroupByLookback(trend, settings, out var scales);
      Require(groups.Count == 2 && groups[5].Count == 3 && groups[20].Single() == "Breadth");
      Require(scales.Length == 2 && scales.Contains(("Breadth", 5, 15, false)) && scales.Contains(("Breadth", 5, 120, false)));
      var savedCurrent = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      var savedDeltas = BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses;
      try
      {
        var now = DateTimeOffset.UtcNow;
        FeatureValueSnapshot Point(double value, int age = 0, bool stale = false) => new()
        {
          IsValid = true, IsStale = stale, Value = value, SourceDataTimestampUtc = now.AddMinutes(-age),
          CalculatedAtUtc = now.AddMinutes(-age)
        };
        MetricDeltaObservation Change(double current, double prior, int age = 0, int length = 5) =>
          MarketTrendDeltaEngine.Compare(Point(current, age), Point(prior, age + length), now.AddMinutes(-age));
        void Scale(MarketTrendDeltaAnalysisSnapshot snapshot, string identity = "test") =>
          DerivedDeltaEngine.PrepareScaled(trend, snapshot, scales, TimeSpan.FromMinutes(5), fixture.Root, identity);

        // Earlier changes of 2, 2, 2. The 20-point change ending at the start
        // of the current move and the current 5-point change are both excluded.
        foreach (var (age, value, previous) in new[] { (20, 31, 29), (15, 33, 31), (10, 35, 33), (5, 55, 35) })
          Scale(new MarketTrendDeltaAnalysisSnapshot
          {
            MarketTrendName = "M5", LookbackMinutes = 5,
            MarketMetrics = new Dictionary<string, MetricDeltaObservation> { ["Breadth"] = Change(value, previous, age) }
          });

        var markets = new Dictionary<string, MetricDeltaObservation>
        {
          ["Breadth"] = Change(60, 55), ["PriceTrend"] = Change(2, 4), ["MedianATRP"] = Change(0.5, 0.75)
        };
        var assets = new Dictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>>
        {
          ["BTCUSDT"] = new Dictionary<string, MetricDeltaObservation> { ["PriceTrend"] = Change(4, 1) },
          ["ETHUSDT"] = new Dictionary<string, MetricDeltaObservation> { ["PriceTrend"] = Change(2, 2) }
        };
        var deltas = new MarketTrendDeltaAnalysisSnapshot
        {
          MarketTrendName = "M5", LookbackMinutes = 5, MarketMetrics = markets, AssetMetrics = assets
        };
        var longer = new Dictionary<int, MarketTrendDeltaAnalysisSnapshot> { [20] = new()
        {
          MarketTrendName = "M5", LookbackMinutes = 20,
          MarketMetrics = new Dictionary<string, MetricDeltaObservation> { ["Breadth"] = Change(60, 31, length: 20) }
        } };
        typeof(MarketTrendDeltaAnalysisSnapshot).GetProperty("AdditionalLookbacks").SetValue(deltas, longer);
        Scale(deltas);

        var current = new MarketTrendAnalysisSnapshot
        {
          MarketTrendName = "M5", TrendMinutes = 5, CalculatedAtUtc = now,
          MarketMetrics = markets.ToDictionary(p => p.Key, p => p.Value.Current),
          AssetMetrics = assets.ToDictionary(p => p.Key, p =>
            (IReadOnlyDictionary<string, FeatureValueSnapshot>)p.Value.ToDictionary(m => m.Key, m => m.Value.Current))
        };
        var runtime = typeof(BinanceFuturesAnalyticsRuntime);
        SetStatic(runtime, "_currentTrendAnalyses", new Dictionary<string, MarketTrendAnalysisSnapshot> { ["M5"] = current });
        SetStatic(runtime, "_currentDeltaAnalyses", new Dictionary<string, MarketTrendDeltaAnalysisSnapshot> { ["M5"] = deltas });
        bot.TriggeredSingleMarketSettings["BTCUSDT"] = new() { sms };
        bot.TriggeredSingleMarketSettings["ETHUSDT"] = new() { sms };
        void Send()
        {
          SettingsHandler.CompileSingleMarketProperties(bot, new Dictionary<string, List<string>>());
          Call(bot, "SaveProfitTrailerProperties");
        }

        // Keep these comparison probes out of settings so the dependency plan
        // above can only be populated by the PAIRS references themselves.
        void Parity(string valueKey, string flagKey, string metric, string relation, double? expected,
          int? reference = null, int? longer = null, string symbol = null)
        {
          var trigger = new Trigger
          {
            MarketTrendName = trend.Name, Metric = metric, MarketTrendRelation = relation,
            DeltaLookbackMinutes = 5, DeltaReferenceMinutes = reference, DeltaLongLookbackMinutes = longer
          };
          var reading = MarketTrendMetricTriggerResolver.Evaluate(fixture.Configuration, trend, trigger, symbol);
          Require(reading.Available == expected.HasValue && (!reading.Available || reading.Value == expected),
            $"Unexpected trigger reading for {valueKey}: {reading.Value} {reading.Error}");
          string value = reading.Available ? reading.Value.ToString("R", CultureInfo.InvariantCulture) : "0";
          var delivered = fixture.Sent.Last().Pairs;
          Require(delivered.Contains(valueKey + "_FORMULA = " + value) &&
            delivered.Contains(flagKey + "_FORMULA = " + (reading.Available ? "1" : "0")),
            $"PAIRS value or availability for {valueKey} differs from the matching trigger.");
        }

        Send();
        Parity("DEFAULT_AA", "DEFAULT_AB", "Breadth", "DeltaScaled", 2.5, reference: 15);
        Parity("DEFAULT_AC", "DEFAULT_AD", "Breadth", "DeltaAcceleration", -3, longer: 20);
        Parity("DEFAULT_AE", "DEFAULT_AF", "MedianATRP", "Delta", -0.25);
        Parity("DEFAULT_AG", "DEFAULT_AH", "PriceTrend", "Delta", -2);
        Parity("DEFAULT_AI", "DEFAULT_AJ", "Breadth", "DeltaScaled", null); // 3/24 changes available.
        Parity("BTC_AG", "BTC_AH", "PriceTrend", "Delta", 3, symbol: "BTCUSDT");
        Parity("ETH_AG", "ETH_AH", "PriceTrend", "Delta", 0, symbol: "ETHUSDT");

        longer.Clear();
        markets["MedianATRP"] = Change(0.5, 0.5);
        assets.Remove("BTCUSDT");
        Send();
        Parity("DEFAULT_AC", "DEFAULT_AD", "Breadth", "DeltaAcceleration", null, longer: 20);
        Parity("DEFAULT_AE", "DEFAULT_AF", "MedianATRP", "Delta", 0);
        Parity("BTC_AG", "BTC_AH", "PriceTrend", "Delta", null, symbol: "BTCUSDT");

        foreach (int age in new[] { 20, 15, 10, 5 })
          Scale(new MarketTrendDeltaAnalysisSnapshot
          {
            MarketTrendName = "M5", LookbackMinutes = 5,
            MarketMetrics = new Dictionary<string, MetricDeltaObservation> { ["Breadth"] = Change(55, 55, age) }
          }, "flat");
        markets["Breadth"] = Change(60, 55);
        Scale(deltas, "flat");
        markets["MedianATRP"] = MarketTrendDeltaEngine.Compare(Point(0.5), Point(0.75, 5, stale: true), now);
        Send();
        Parity("DEFAULT_AA", "DEFAULT_AB", "Breadth", "DeltaScaled", null, reference: 15); // Zero usual size.
        Parity("DEFAULT_AE", "DEFAULT_AF", "MedianATRP", "Delta", null);

        markets["MedianATRP"] = MarketTrendDeltaEngine.Compare(Point(0.5), Point(0.5), now);
        markets["PriceTrend"] = Change(2, 1);
        Send();
        Parity("DEFAULT_AG", "DEFAULT_AH", "PriceTrend", "Delta", 1);
        Parity("DEFAULT_AE", "DEFAULT_AF", "MedianATRP", "Delta", null); // Repeated close, not a real zero.
      }
      finally
      {
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentTrendAnalyses", savedCurrent);
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentDeltaAnalyses", savedDeltas);
      }
    });
  }
}
