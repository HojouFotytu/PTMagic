using System.Globalization;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;

internal static partial class Program
{
  private static void CheckMetricFormulaDelivery()
  {
    Check("PAIRS metrics refresh under one Global, invalidate, retry delivery and clear on switch", () =>
    {
      using var fixture = new Fixture();
      var bot = fixture.Bot;
      var analyzer = fixture.Configuration.AnalyzerSettings.MarketAnalyzer;
      analyzer.CandleIntervalMinutes = 5;
      analyzer.MarketTrends.Add(new MarketTrend
        { Name = "M5", Platform = "Exchange", TrendMinutes = 5, Metrics = "MedianATRP" });
      const string value = "DEFAULT_AA_FORMULA", flag = "DEFAULT_AB_FORMULA";
      const string reference = "{M5.MedianATRP}", available = "{M5.MedianATRP.Available}";
      string path = fixture.DefaultPreset("pairs.properties");
      File.AppendAllLines(path, new[] { value + " = 0", flag + " = 0" });
      string raw = File.ReadAllText(path);
      var properties = bot.ActiveSetting.PairsProperties;
      properties[value] = reference;
      properties[flag] = available;
      fixture.CompileClean();

      var original = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      try
      {
        // Deliberately reuse the compiled Global between observations.
        void Raid(double? median, string expected, bool stale = false, bool send = true)
        {
          fixture.BeforeRaid();
          int sent = fixture.Sent.Count;
          var asOf = DateTimeOffset.UtcNow;
          SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", asOf);
          var metrics = new Dictionary<string, FeatureValueSnapshot>();
          if (median.HasValue)
            metrics["MedianATRP"] = new FeatureValueSnapshot
              { Value = median, IsValid = true, IsStale = stale, CalculatedAtUtc = asOf };
          SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentTrendAnalyses",
            new Dictionary<string, MarketTrendAnalysisSnapshot> { ["M5"] = new()
            {
              MarketTrendName = "M5", TrendMinutes = 5, CalculatedAtUtc = asOf, MarketMetrics = metrics
            } });
          Call(bot, "SaveProfitTrailerProperties");
          Require(fixture.Sent.Count == sent + (send ? 1 : 0), $"Unexpected send count for {median} (stale={stale}).");
          var payload = fixture.Sent.Last();
          Require(payload.Pairs.Contains(value + " = " + expected)
            && payload.Pairs.Contains(flag + " = " + (expected == "0" ? "0" : "1")),
            $"Unexpected PAIRS formulas for {payload.SettingName}, median {median} (stale={stale}).");
          Require(payload.Pairs.Contains("DEFAULT_sell_strategy = GAIN")
            && payload.Dca.Contains("DEFAULT_DCA_enabled = true")
            && payload.Indicators.Contains("RSI_candle_period = 300"));
        }

        Raid(0.33917981, "0.33917981");
        Raid(0.33917981, "0.33917981", send: false);
        Raid(0.35655256, "0.35655256");
        Require(fixture.Sent.All(payload => !payload.Pairs.Any(line => line.Contains("{M5."))));
        string priorHash = bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
        fixture.Next = ConfigurationDeliveryResult.Failed("fixture unavailable");
        Raid(0.35722395, "0.35722395");
        string failedHash = fixture.Sent.Last().PayloadHash;
        Require(failedHash != priorHash && bot.ConfigurationDelivery.Pending
          && bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == priorHash);
        fixture.Next = ConfigurationDeliveryResult.Applied();
        // Failed delivery restores the acknowledged view. Bootstrap the next raid as production does.
        Call(bot, "LoadCurrentProfitTrailerProperties");
        Raid(0.35722395, "0.35722395");
        Require(!bot.ConfigurationDelivery.Pending && bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == failedHash);

        Raid(0.35722395, "0", stale: true);
        Raid(0.34, "0.34");
        Raid(null, "0");
        Raid(0, "0", send: false);
        Raid(-0.2, "0", send: false);
        Raid(double.NaN, "0", send: false);
        Raid(0.35, "0.35");
        // A once-valid reading cannot outlive the final decision freshness check.
        fixture.BeforeRaid();
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Last().IncompleteData && fixture.Sent.Last().Pairs.Contains(value + " = 0")
          && fixture.Sent.Last().Pairs.Contains(flag + " = 0"));
        Raid(0.35, "0.35");
        Require(fixture.Sent.All(payload => payload.SettingName == "Default"));
        // The delivery-time fallback must drop references from the originally selected Global.
        var failSafe = new GlobalSetting { SettingName = "FAILSAFE" };
        fixture.Configuration.AnalyzerSettings.GlobalSettings.Insert(0, failSafe);
        fixture.BeforeRaid();
        Set(bot, "_selectionIndeterminate", true);
        Call(bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Last().SettingName == "FAILSAFE" && fixture.Sent.Last().SmsSuppressed
          && fixture.Sent.Last().Pairs.Contains(value + " = 0")
          && fixture.Sent.Last().Pairs.Contains("DEFAULT_sell_only_mode_enabled = true"));

        // Same backing file, no metric override in this Global.
        fixture.SelectRisk();
        Raid(0.36, "0");
        Raid(0.37, "0", send: false);
        Require(fixture.Sent.Last().SettingName == "Risk" &&
          fixture.Sent.Last().Pairs.Contains("DEFAULT_sell_only_mode_enabled = true"));
        Require(File.ReadAllText(path) == raw && Equals(properties[value], reference) && Equals(properties[flag], available));
      }
      finally { SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentTrendAnalyses", original); }
    });

    Check("SMS metric values use the matched asset, preserve signs and zero, refresh and expire independently", () =>
    {
      using var fixture = new Fixture();
      var bot = fixture.Bot;
      var analyzer = fixture.Configuration.AnalyzerSettings;
      analyzer.MarketAnalyzer.MarketTrends.Add(new MarketTrend
        { Name = "M5", TrendMinutes = 5, Metrics = "PriceTrend,MedianATRP,TakerImbalance" });
      bot.ActiveSetting.UseTemplate = true;
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "DEFAULT_AA_FORMULA = 0");
      bot.ActiveSetting.PairsProperties["DEFAULT_AA_FORMULA"] = "{m5.PriceTrend}";
      fixture.CompileClean();
      var sms = fixture.Sms;
      sms.PairsProperties = new Dictionary<string, object>
      {
        ["DEFAULT_AA_FORMULA"] = "{M5.PriceTrend}",
        ["AB_FORMULA"] = "{M5.TakerImbalance}",
        ["AC_FORMULA"] = "{M5.TakerImbalance.Available}",
        ["AD_FORMULA"] = "{M5.MedianATRP}"
      };
      var later = new SingleMarketSetting { SettingName = "Later" };
      later.PairsProperties["AD_FORMULA"] = 7;
      var original = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      var culture = CultureInfo.CurrentCulture;
      try
      {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        static FeatureValueSnapshot Valid(double number) => new() { IsValid = true, Value = number };
        var btc = new Dictionary<string, FeatureValueSnapshot>
          { ["PriceTrend"] = Valid(-1.25), ["TakerImbalance"] = Valid(0) };
        var eth = new Dictionary<string, FeatureValueSnapshot>
          { ["PriceTrend"] = Valid(2.75), ["TakerImbalance"] = Valid(-1.25e-7) };
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentTrendAnalyses",
          new Dictionary<string, MarketTrendAnalysisSnapshot> { ["M5"] = new()
          {
            MarketTrendName = "M5", TrendMinutes = 5, CalculatedAtUtc = DateTimeOffset.UtcNow,
            MarketMetrics = new Dictionary<string, FeatureValueSnapshot>
              { ["PriceTrend"] = Valid(-0.5), ["MedianATRP"] = Valid(0.33917981) },
            AssetMetrics = new Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>>
              { ["BTCUSDT"] = btc, ["ETHUSDT"] = eth }
          } });

        void Send()
        {
          SettingsHandler.CompileSingleMarketProperties(bot, new Dictionary<string, List<string>>());
          Call(bot, "SaveProfitTrailerProperties");
        }
        bot.TriggeredSingleMarketSettings["BTCUSDT"] = new() { sms };
        bot.TriggeredSingleMarketSettings["ETHUSDT"] = new() { sms, later };
        Send();
        var first = fixture.Sent.Single().Pairs;
        Require(first.Contains("DEFAULT_AA_FORMULA = -0.5") && first.Contains("BTC_AA_FORMULA = -1.25")
          && first.Contains("ETH_AA_FORMULA = 2.75"));
        Require(first.Contains("BTC_AB_FORMULA = 0") && first.Contains("BTC_AC_FORMULA = 1")
          && first.Contains("ETH_AB_FORMULA = -0.000000125") && first.Contains("ETH_AC_FORMULA = 1"));
        Require(first.Contains("BTC_AD_FORMULA = 0.33917981") && first.Contains("ETH_AD_FORMULA = 7"));

        btc["PriceTrend"] = Valid(3.5);
        eth["TakerImbalance"] = new FeatureValueSnapshot { Value = -1, IsValid = true, IsStale = true };
        Send();
        var second = fixture.Sent.Last().Pairs;
        Require(second.Contains("BTC_AA_FORMULA = 3.5") && second.Contains("ETH_AB_FORMULA = 0")
          && second.Contains("ETH_AC_FORMULA = 0") && second.Contains("BTC_AC_FORMULA = 1"));

        bot.TriggeredSingleMarketSettings.Remove("ETHUSDT");
        Send();
        Require(!fixture.Sent.Last().Pairs.Any(line => line.StartsWith("ETH_AA_FORMULA")) &&
          fixture.Sent.Last().Pairs.Contains("BTC_AA_FORMULA = 3.5"));
        bot.TriggeredSingleMarketSettings.Clear();
        Require(SettingsHandler.RemoveSingleMarketSettings(bot));
        Call(bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 4 && !fixture.Sent.Last().Pairs.Any(line => line.StartsWith("BTC_AA_FORMULA"))
          && fixture.Sent.Last().Pairs.Contains("DEFAULT_AA_FORMULA = -0.5"));
        Require(Equals(sms.PairsProperties["DEFAULT_AA_FORMULA"], "{M5.PriceTrend}"));
      }
      finally
      {
        CultureInfo.CurrentCulture = culture;
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentTrendAnalyses", original);
      }
    });

    Check("Only Analyzer references opt in and an ambiguous or absent Global target prevents delivery", () =>
    {
      using var fixture = new Fixture();
      var bot = fixture.Bot;
      const string key = "DEFAULT_AA_FORMULA";
      const string literal = "DEFAULT_AB_FORMULA = {M5.Breadth}";
      File.AppendAllLines(fixture.DefaultPreset("pairs.properties"), new[] { literal, "# " + key + " = 0" });
      fixture.CompileClean();
      var before = bot.PairsLines.ToArray();
      Call(bot, "SaveProfitTrailerProperties");
      Require(fixture.Sent.Single().Pairs.SequenceEqual(before));
      var hash = bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
      fixture.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(new MarketTrend
        { Name = "M5", TrendMinutes = 5, Metrics = "Breadth" });
      bot.ActiveSetting.PairsProperties[key] = "{M5.Breadth}";
      fixture.CompileClean();
      Require(ExpectException<InvalidOperationException>(() => Call(bot, "SaveProfitTrailerProperties")).Message.Contains(key));
      bot.PairsLines.Add(key + " = 0");
      bot.PairsLines.Add(key + " = 1");
      Require(ExpectException<InvalidOperationException>(() => Call(bot, "SaveProfitTrailerProperties")).Message.Contains(key));
      Require(fixture.Sent.Count == 1 && bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == hash);
    });
  }
}
