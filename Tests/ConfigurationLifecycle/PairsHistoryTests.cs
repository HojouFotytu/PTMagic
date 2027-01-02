using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static partial class Program
{
  private static void CheckPairsHistory()
  {
    const string symbol = "ETHUSDT", metric = "RelativeStrengthBTC";
    const string reference = "{M5.RelativeStrengthBTC}", key = "DEFAULT_AA_FORMULA";
    var runtime = typeof(BinanceFuturesAnalyticsRuntime);
    var original = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
    var originalDelta = BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses;

    static void Begin(Fixture fixture)
    {
      fixture.BeforeRaid();
      fixture.Configuration.GeneralSettings.Application.DecisionHistoryEnabled = true;
      Set(fixture.Bot, "_historyWritten", false);
      Set(fixture.Bot, "_raidId", Guid.NewGuid().ToString("N"));
      Set(fixture.Bot, "_desiredPayloadHash", "");
      Set(fixture.Bot, "_pairsRecorder", null);
    }
    static DecisionHistoryRecord Finish(Fixture fixture)
    {
      var bot = fixture.Bot;
      Call(bot, "SaveProfitTrailerProperties");
      Call(bot, "RecordDecisionHistory", "");
      var path = Directory.GetFiles(Path.Combine(fixture.Root, "_data", "DecisionHistory"), "*.jsonl.gz").Single();
      var raid = DecisionHistoryCodec.ReadFile(path).Single();
      File.Delete(path);
      var desired = fixture.Sent.Last();
      Require(raid.PairsMetrics.Version == 1 && raid.DesiredPayloadHash == desired.PayloadHash &&
        raid.PairsMetrics.DestinationHash == desired.DestinationHash &&
        raid.DesiredGlobalSetting == desired.SettingName && raid.AnalysisAsOfUtc.HasValue &&
        raid.MetricInputs.Length == 0 && raid.ConfigurationHash.Length == 64 && raid.RaidId.Length == 32);
      foreach (var binding in raid.PairsMetrics.Bindings)
        Require(desired.Pairs.Contains(binding.Key + " = " + binding.Emitted), binding.Key);
      string json = JsonConvert.SerializeObject(raid.PairsMetrics);
      Require(!json.Contains("dummy-") && !json.Contains(".invalid") && !json.Contains("sell_strategy"));
      return raid;
    }

    try
    {
      Check("PAIRS-only BTC readings survive gzip with actual current and previous inputs and shared references", () =>
      {
        using var f = new Fixture();
        var trend = new MarketTrend { Name = "M5", TrendMinutes = 5, Platform = "Exchange", Metrics = metric };
        var analyzer = f.Configuration.AnalyzerSettings.MarketAnalyzer;
        analyzer.CandleIntervalMinutes = 5;
        analyzer.MarketTrends.Add(trend);
        f.Configuration.GeneralSettings.Application.DecisionHistorySide = "short";
        f.Sms.PairsProperties = new()
        {
          [key] = reference, ["BB_FORMULA"] = "{M5.RelativeStrengthBTC.Delta.5}",
          ["CC_FORMULA"] = "{M5.RelativeStrengthBTC.Available}"
        };
        var interval = TimeSpan.FromMinutes(5);
        var now = DateTimeOffset.UtcNow;
        var boundary = new DateTimeOffset(now.Ticks - now.Ticks % interval.Ticks, TimeSpan.Zero);
        var store = new MarketDataStore();
        void Add(string coin, int offset, double price)
        {
          var open = boundary.AddMinutes(-5 * (offset + 1));
          store.UpsertCandle(new MarketCandle { Symbol = coin, Interval = interval, OpenTimeUtc = open,
            CloseTimeUtc = open.Add(interval).AddMilliseconds(-1), Open = price, High = price, Low = price,
            Close = price, BaseVolume = 10, QuoteVolume = 10, TradeCount = 1, IsClosed = true });
        }
        DecisionHistoryRecord Raid()
        {
          Begin(f);
          var assets = new[] { symbol };
          var analysis = MarketTrendAnalyticsEngine.Calculate(trend, assets, assets, store, interval, now);
          var delta = MarketTrendDeltaEngine.Calculate(trend, new[] { metric }, analysis, store, interval, deltaLookbackMinutes: 5);
          SetStatic(runtime, "_currentRaidAsOfUtc", now);
          SetStatic(runtime, "_currentTrendAnalyses", new Dictionary<string, MarketTrendAnalysisSnapshot> { ["M5"] = analysis });
          SetStatic(runtime, "_currentDeltaAnalyses", new Dictionary<string, MarketTrendDeltaAnalysisSnapshot> { ["M5"] = delta });
          f.Bot.TriggeredSingleMarketSettings[symbol] = new() { f.Sms };
          SettingsHandler.CompileSingleMarketProperties(f.Bot, new());
          return Finish(f);
        }
        Add(symbol, 2, 50); Add(symbol, 1, 55); Add(symbol, 0, 66);
        Add("BTCUSDT", 0, 110); Add("BTCUSDT", 1, 104);
        var gap = Raid().PairsMetrics;
        Require(gap.Observations is [{ Status: "Valid" }, { Status: "Unavailable", Value: null, Reason.Length: > 0 }]
          && gap.Bindings[1].Emitted == "0" && gap.Returns.Any(x => x.Symbol == "BTCUSDT" && x.ReferenceClose == null));
        Add("BTCUSDT", 2, 100);
        var saved = Raid();
        var trace = saved.PairsMetrics;
        Require(trace.Side == "SHORT" && trace.Bindings.Length == 3 && trace.Observations.Length == 2 &&
          trace.Samples.Length == 2 && trace.Returns.Length == 4 && !trace.Truncated);
        var level = trace.Observations[trace.Bindings.Single(b => b.Key == "ETH_AA_FORMULA").Observation];
        var change = trace.Observations[trace.Bindings.Single(b => b.Key == "ETH_BB_FORMULA").Observation];
        var current = trace.Samples[change.Current.Value];
        var previous = trace.Samples[change.Previous.Value];
        double expected = (66d / 55 - 1) * 100 - (110d / 104 - 1) * 100;
        double prior = (55d / 50 - 1) * 100 - (104d / 100 - 1) * 100;
        Require(level.Value == expected && change.Value == expected - prior && change.LookbackMinutes == 5 &&
          change.Current == level.Current && current.SourceUtc == boundary.AddMilliseconds(-1) &&
          previous.AsOfUtc == now.AddMinutes(-5) && trace.Returns[current.Asset.Value].Close == 66 &&
          trace.Returns[previous.Benchmark.Value].ReferenceClose == 100 &&
          trace.Bindings[0].Observation == trace.Bindings[2].Observation && trace.Bindings[2].Emitted == "1");
        Console.WriteLine($"PAIRS M5 expected/recorded {expected:R}/{level.Value:R}, Delta.5 {expected-prior:R}/{change.Value:R}");
        using var text = new StringWriter();
        DecisionHistoryCodec.WriteLine(text, saved);
        var damaged = JObject.Parse(text.ToString());
        damaged["PairsMetrics"]["Bindings"][0]["Observation"] = 9000;
        ExpectException<InvalidDataException>(() => DecisionHistoryCodec.ReadLine(damaged.ToString(Formatting.None)));
        MeasurePairsHistory(saved);

        // Turning off history leaves the numeric payload untouched.
        Begin(f);
        f.Configuration.GeneralSettings.Application.DecisionHistoryEnabled = false;
        f.Bot.TriggeredSingleMarketSettings[symbol] = new() { f.Sms };
        SettingsHandler.CompileSingleMarketProperties(f.Bot, new());
        Call(f.Bot, "SaveProfitTrailerProperties");
        Call(f.Bot, "RecordDecisionHistory", "");
        Require(f.Bot.ConfigurationDelivery.LastResult.Status == "Unchanged" &&
          Directory.GetFiles(Path.Combine(f.Root, "_data", "DecisionHistory"), "*.jsonl.gz").Length == 0);
      });

      Check("unchanged zero retains changing evidence and winning SMS, including deactivation and suppression", () =>
      {
        using var f = new Fixture();
        f.Configuration.GeneralSettings.Application.InstanceName = "ExampleLong";
        f.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(new MarketTrend
          { Name = "M5", TrendMinutes = 5, Platform = "Exchange", Metrics = metric + ",PriceTrend" });
        var other = new SingleMarketSetting { SettingName = "Other" };
        f.Sms.PairsProperties = new() { [key] = "{M5.PriceTrend}" };
        other.PairsProperties[key] = reference;
        var values = new Dictionary<string, FeatureValueSnapshot>
          { ["PriceTrend"] = new() { IsValid = true, Value = 2 } };
        SetStatic(runtime, "_currentTrendAnalyses", new Dictionary<string, MarketTrendAnalysisSnapshot>
          { ["M5"] = new() { MarketTrendName = "M5", TrendMinutes = 5,
            AssetMetrics = new Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> { [symbol] = values } } });
        DecisionHistoryRecord Raid(bool winner, bool stale = false)
        {
          Begin(f);
          f.Bot.TriggeredSingleMarketSettings[symbol] = winner ? new() { f.Sms, other } : new() { f.Sms };
          SettingsHandler.CompileSingleMarketProperties(f.Bot, new());
          if (stale) SetStatic(runtime, "_currentRaidAsOfUtc", DateTimeOffset.UtcNow.AddHours(-1));
          return Finish(f);
        }
        var missing = Raid(true);
        values[metric] = new() { Value = 0, IsValid = true, CalculatedAtUtc = DateTimeOffset.UtcNow };
        var equal = Raid(true);
        values.Remove(metric);
        var lost = Raid(true);
        Require(f.Sent.Count == 1 && missing.DeliveryStatus == "Applied" && equal.DeliveryStatus == "Unchanged"
          && lost.DeliveryStatus == "Unchanged" && equal.PairsMetrics.Delivery.Attempts.Length == 0 &&
          equal.PairsMetrics.Delivery.AppliedAtUtc == f.Bot.ConfigurationDelivery.Confirmed.AppliedAtUtc);
        Require(missing.PairsMetrics.Observations.Single().Status == "Unavailable" &&
          equal.PairsMetrics.Observations.Single() is { Status: "Valid", Value: 0 } &&
          lost.PairsMetrics.Observations.Single() is { Status: "Unavailable", Value: null });
        Require(new[] { missing, equal, lost }.All(raid => raid.PairsMetrics.Side == "LONG" &&
          raid.PairsMetrics.Bindings.Single() is { Sms: "Other", Symbol: symbol, Key: "ETH_AA_FORMULA",
            Property: key, Reference: reference, Emitted: "0" }));
        other.PairsProperties[key] = 7;
        var literal = Raid(true);
        Require(literal.PairsMetrics.Bindings.Length == 0 && f.Sent.Last().Pairs.Contains("ETH_AA_FORMULA = 7"));
        other.PairsProperties[key] = reference;
        var fallback = Raid(false);
        Require(fallback.PairsMetrics.Bindings.Single().Sms == f.Sms.SettingName &&
          fallback.PairsMetrics.Bindings.Single().Emitted == "2");
        var suppressed = Raid(true, stale: true);
        Require(suppressed.PairsMetrics.SmsSuppressed && suppressed.PairsMetrics.SuppressionReason.Contains("seconds old") &&
          suppressed.PairsMetrics.Bindings.Length == 0 &&
          suppressed.PairsMetrics.Observations.Length == 0 && !f.Sent.Last().Pairs.Any(x => x.StartsWith("ETH_AA_FORMULA")));
        SetStatic(runtime, "_currentRaidAsOfUtc", DateTimeOffset.UtcNow);
        Require(Raid(false).PairsMetrics.Bindings.Single().Emitted == "2");
      });

      Check("stale Global bypass, rollback, retry and Global switches keep the desired binding separate", () =>
      {
        using var f = new Fixture();
        f.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(new MarketTrend
          { Name = "M5", TrendMinutes = 5, Platform = "Exchange", Metrics = "PriceTrend" });
        SetStatic(runtime, "_currentTrendAnalyses", new Dictionary<string, MarketTrendAnalysisSnapshot>
          { ["M5"] = new() { MarketTrendName = "M5", TrendMinutes = 5, MarketMetrics =
            new Dictionary<string, FeatureValueSnapshot> { ["PriceTrend"] = new() { IsValid = true, Value = -3 } } } });
        var first = f.Bot.ActiveSetting;
        first.PairsProperties[key] = "{M5.PriceTrend}";
        File.AppendAllLines(f.DefaultPreset("pairs.properties"), new[] { key + " = 0" });
        f.CompileClean();
        Begin(f);
        SetStatic(runtime, "_currentRaidAsOfUtc", DateTimeOffset.UtcNow.AddHours(-1));
        var stale = Finish(f);
        Require(stale.PairsMetrics.Bindings.Single().Emitted == "0" && stale.PairsMetrics.Observations.Single()
          is { Status: "ForcedStale", Value: null, Current: null, Reason.Length: > 0 });
        SetStatic(runtime, "_currentRaidAsOfUtc", DateTimeOffset.UtcNow);
        Begin(f);
        var fresh = Finish(f);
        Require(fresh.PairsMetrics.Bindings.Single().Emitted == "-3");
        Begin(f);
        f.SelectRisk();
        var risk = Finish(f);
        Require(risk.PairsMetrics.Bindings.Length == 0 && risk.DesiredGlobalSetting == "Risk");
        void RestoreFirst()
        {
          Begin(f);
          f.Bot.ActiveSetting = first;
          f.Bot.ActiveSettingName = first.SettingName;
          f.CompileClean();
        }
        RestoreFirst();
        f.Next = ConfigurationDeliveryResult.Failed("rejected", new DeliveryTrace(2, new[]
          { new DeliveryAttempt(1, 1, "Acknowledged", 200, DateTimeOffset.UtcNow),
            new DeliveryAttempt(2, 1, "HttpError", 500, DateTimeOffset.UtcNow) }));
        var failed = Finish(f);
        Require(failed.ConfirmedPayloadHash == risk.DesiredPayloadHash && failed.PairsMetrics.Pending &&
          failed.PairsMetrics.Delivery.Attempts[1].Target == 2 && failed.PairsMetrics.Bindings.Single().Emitted == "-3");
        RestoreFirst();
        f.Next = ConfigurationDeliveryResult.Applied();
        var recovered = Finish(f);
        Require(!recovered.PairsMetrics.Pending && recovered.ConfirmedPayloadHash == failed.DesiredPayloadHash &&
          recovered.PairsMetrics.Bindings.Single().Emitted == "-3");
      });
    }
    finally
    {
      SetStatic(runtime, "_currentTrendAnalyses", original);
      SetStatic(runtime, "_currentDeltaAnalyses", originalDelta);
    }
  }

  private static void MeasurePairsHistory(DecisionHistoryRecord raid)
  {
    long Measure(PairsMetricHistory history)
    {
      raid.PairsMetrics = history;
      using var bytes = new MemoryStream();
      using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, true))
      using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        DecisionHistoryCodec.WriteLine(writer, raid);
      return bytes.Length;
    }
    var trace = raid.PairsMetrics;
    long added = Measure(trace) - Measure(null);
    var watch = Stopwatch.StartNew();
    for (int i = 0; i < 100; i++) Measure(null);
    double baseline = watch.Elapsed.TotalMilliseconds;
    watch.Restart();
    for (int i = 0; i < 100; i++) Measure(trace);
    Console.WriteLine($"PAIRS 1 symbol, 3 bindings, additional compressed bytes {added}, " +
      $"mean additional encode time {(watch.Elapsed.TotalMilliseconds - baseline) / 100:F3} ms/raid");
  }
}
