using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

internal static partial class Program
{
  private static void TestDeltaTriggerLookbacks()
  {
    Check("Global, SMS and OffTrigger use independent Delta history on the same trend and metric", () =>
    {
      using var fixture = new Fixture();
      var runtime = typeof(BinanceFuturesAnalyticsRuntime);
      var savedCurrent = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      var savedDeltas = BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses;
      try
      {
        var at = DateTimeOffset.UtcNow;
        var end = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 300 * 300);
        var interval = TimeSpan.FromMinutes(5);
        const string symbol = "BTCUSDT";
        var store = new MarketDataStore();
        for (int i = 0; i <= 18; i++)
        {
          double price = i switch { 0 => 110, 3 => 100, 6 => 100, 9 => 125, 12 => 100, 18 => 80, _ => 105 };
          var boundary = end.AddMinutes(-5 * i);
          store.UpsertCandle(new MarketCandle
          {
            Symbol = symbol, Interval = interval, IsClosed = true,
            OpenTimeUtc = boundary - interval, CloseTimeUtc = boundary.AddMilliseconds(-1),
            Open = price, Low = price, High = price, Close = price
          });
        }

        var settings = fixture.Configuration.AnalyzerSettings;
        fixture.Configuration.GeneralSettings.Application.DecisionHistoryEnabled = true;
        var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, Platform = "Exchange", Metrics = "PriceTrend" };
        settings.MarketAnalyzer.MarketTrends.Add(trend);
        Trigger Range(int? lookback, double expected) => new()
        {
          Tag = "D" + (lookback ?? 30), MarketTrendName = "M30", MarketTrendRelation = "Delta",
          DeltaLookbackMinutes = lookback, MinChange = expected - 0.01, MaxChange = expected + 0.01
        };
        // Current +10%, previous returns -20%, 0%, +25% respectively.
        var global = new GlobalSetting { SettingName = "Multi", TriggerConnection = "D15 && D30 && D60",
          Triggers = [Range(15, 30), Range(null, 10), Range(60, -15)] };
        settings.GlobalSettings.Insert(0, global);
        var activation = Range(15, 30);
        var off = new OffTrigger { MarketTrendName = "M30", MarketTrendRelation = "Delta",
          DeltaLookbackMinutes = 60, MinChange = -16, MaxChange = -14 };
        fixture.Sms.Triggers = [activation];
        fixture.Sms.OffTriggers = [off];
        fixture.Sms.RefreshOffTriggers = false;
        fixture.Bot.MarketList = [symbol];
        fixture.RecentVolume(100);
        var groups = MarketTrendDeltaSelection.GroupByLookback(trend, settings);
        var current = MarketTrendAnalyticsEngine.Calculate(trend, [symbol], [symbol], store, interval, at);
        var delta = MarketTrendDeltaEngine.CalculateGroups(trend, groups, current, store, interval);
        SetStatic(runtime, "_currentTrendAnalyses", new Dictionary<string, MarketTrendAnalysisSnapshot> { ["M30"] = current });
        SetStatic(runtime, "_currentDeltaAnalyses", new Dictionary<string, MarketTrendDeltaAnalysisSnapshot> { ["M30"] = delta });

        object[] args = { fixture.Bot.ActiveSetting, new List<string>() };
        Call(fixture.Bot, "CheckGlobalSettingsTriggers", args);
        Require(ReferenceEquals(args[0], global));
        var details = Get<List<GlobalSettingTriggerSummary>>(fixture.Bot, "_selectedGlobalTriggerDetails");
        Require(details.Select(t => t.DeltaLookbackMinutes).SequenceEqual(new int?[] { 15, 30, 60 }) &&
          details.All(t => t.MarketTrendRelation == "Delta" && t.Result == "TRUE"));
        var inputs = Get<Dictionary<string, DecisionMetricInput>>(fixture.Bot, "_decisionInputs");
        Require(inputs.Count == 3 && inputs.Values.All(input => input.PreviousSourceDataTimestampUtc ==
          end.AddMinutes(-input.DeltaLookbackMinutes.Value).AddMilliseconds(-1)));

        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.ContainsKey(symbol) &&
          inputs.Values.Any(input => input.Scope == "SMS activation" && input.DeltaLookbackMinutes == 15 &&
            input.Available && input.Value > 29));
        // The unrequested comparison must leave the active setting in place.
        activation.MinChange = 50;
        activation.MaxChange = 55;
        off.DeltaLookbackMinutes = 45;
        fixture.BeforeRaid();
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.ContainsKey(symbol) &&
          inputs.Values.Any(input => input.Scope == "SMS OffTrigger" && input.DeltaLookbackMinutes == 45 &&
            !input.Available && input.Value == null && input.PreviousSourceDataTimestampUtc == null));
        off.DeltaLookbackMinutes = 60;
        fixture.BeforeRaid();
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingSummaries.Count == 0 &&
          !fixture.Bot.TriggeredSingleMarketSettings.ContainsKey(symbol) &&
          inputs.Values.Any(input => input.Scope == "SMS OffTrigger" && input.DeltaLookbackMinutes == 60 &&
            input.Value < -14 && input.PreviousSourceDataTimestampUtc == end.AddMinutes(-60).AddMilliseconds(-1)));
      }
      finally
      {
        SetStatic(runtime, "_currentTrendAnalyses", savedCurrent);
        SetStatic(runtime, "_currentDeltaAnalyses", savedDeltas);
      }
    });
  }
}
