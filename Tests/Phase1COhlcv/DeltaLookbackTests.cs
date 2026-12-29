using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

internal static partial class Program
{
  private static void TestDeltaLookbacks()
  {
    foreach (int source in new[] { 3, 5 })
    {
      var step = TimeSpan.FromMinutes(source);
      var symbols = new[] { "XUSDT" };
      var store = NewStore();
      var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, Metrics = "MedianPriceTrend" };
      var at = Start.AddMinutes(120).AddSeconds(7);
      double Price(int minute) => minute switch
      {
        30 => 75, 60 => 90, 75 => 125, 90 => 99, 105 => 100, 120 => 110, _ => 1000
      };
      for (int m = source; m <= 135; m += source)
      {
        double price = Price(m);
        store.UpsertCandle(new MarketCandle
        {
          Symbol = symbols[0], Interval = step, OpenTimeUtc = Start.AddMinutes(m - source),
          CloseTimeUtc = Start.AddMinutes(m).AddMilliseconds(-1), IsClosed = true,
          Open = price, High = price, Low = price, Close = price
        });
      }

      Trigger Request(int? minutes) => new()
      {
        MarketTrendName = "M30", Metric = "MedianPriceTrend", MarketTrendRelation = "Delta",
        DeltaLookbackMinutes = minutes
      };
      var settings = new AnalyzerSettings
      {
        GlobalSettings = [new GlobalSetting { Triggers = [Request(15), Request(null), Request(30), Request(60)] }],
        SingleMarketSettings = [new SingleMarketSetting
        {
          Triggers = [new Trigger { MarketTrendName = "m30", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 15 }],
          OffTriggers = [new OffTrigger { MarketTrendName = "M30", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 60 }]
        }]
      };
      var groups = MarketTrendDeltaSelection.GroupByLookback(trend, settings);
      var longest = MarketTrendDeltaSelection.LongestLookbacks(groups);
      Assert(groups.Count == 3 && groups[30].Count == 1 && groups[15].Count == 2 &&
        groups[60].Count == 2 && longest["MedianPriceTrend"] == 60 && longest["PriceTrend"] == 60,
        "One pass per offset includes implicit SMS PriceTrend and independent OffTriggers");
      var current = MarketTrendAnalyticsEngine.Calculate(trend, symbols, symbols, store, step, at,
        MarketTrendMetricSelection.Select(trend, settings), deltaLookbacks: longest);
      Assert(current.HistoryRequirements.All(h => h.CalculationWindowMinutes == 90),
        "History covers M30 plus the longest requested lookback");
      var deltas = MarketTrendDeltaEngine.CalculateGroups(trend, groups, current, store, step);
      foreach (int minutes in groups.Keys)
      {
        double expected = 100 * (110d / 99 - Price(120 - minutes) / Price(90 - minutes));
        Assert(deltas.TryGet("MedianPriceTrend", "", out var result, minutes), "Requested Delta exists");
        Near(result.Delta, expected, "Same rolling M30, distinct exact comparison at " + minutes);
        Assert(result.PreviousSourceDataTimestampUtc == Start.AddMinutes(120 - minutes).AddMilliseconds(-1),
          "Historical close pinned on " + source + "m candles");
        if (minutes != 30)
        {
          Assert(deltas.TryGet("PriceTrend", symbols[0], out var asset, minutes), "Asset Delta exists");
          Near(asset.Delta, expected, "SMS/OffTrigger own lookback");
        }
      }
      Assert(!deltas.TryGet("MedianPriceTrend", "", out _, 45) &&
        !deltas.TryGet("PriceTrend", symbols[0], out _), "No substitution across offsets");
      var exported = MarketTrendAnalyticsMonitorExporter.ToMonitorTrend(current, deltas);
      Assert(exported.DeltasByMinutes.Count == 3 && exported.DeltasByMinutes[15].MarketMetrics["MedianPriceTrend"] > 0 &&
        exported.DeltasByMinutes[60].AssetMetrics[symbols[0]]["PriceTrend"] < 0, "Monitor retains opposite signals");
    }
    _passed++;
  }

  private static void TestDeltaPeriodsAndSources()
  {
    var store = NewStore();
    const string symbol = "XUSDT";
    var names = new[] { symbol };
    var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, ATRPeriod = 2,
      Metrics = "MedianPriceTrend,MedianATRP,MedianReturnInATR" };
    AddPathCandles(store, symbol, Enumerable.Range(1, 40).Select(i => 100d + i).ToArray(), skip: 33);
    MarketTrendDeltaAnalysisSnapshot Read(int at, int minutes)
    {
      var current = MarketTrendAnalyticsEngine.Calculate(trend, names, names, store, Interval, Start.AddMinutes(at).AddSeconds(1));
      return MarketTrendDeltaEngine.Calculate(trend, current.EnabledMetrics, current, store, Interval,
        deltaLookbackMinutes: minutes);
    }

    // 02:45 and 02:30 both use the 02:30 bar, but have distinct rolling closes.
    var shortDelta = Read(165, 15);
    Invalid(shortDelta.MarketMetrics["MedianATRP"].Delta, "Same ATR bar is not a zero change");
    Assert(shortDelta.MarketMetrics["MedianReturnInATR"].Delta.IsValid,
      "Two verified price returns remain distinct with an unchanged ATR denominator");
    Assert(Read(155, 15).MarketMetrics["MedianATRP"].Delta.IsValid,
      "Short lookback crossing an aligned close has a new observation");
    Invalid(Read(185, 15).MarketMetrics["MedianPriceTrend"].Delta,
      "Missing 02:50 endpoint is not filled with its neighbour");
    Assert(Read(185, 30).MarketMetrics["MedianPriceTrend"].Delta.IsValid,
      "Missing short comparison does not disable another offset");
    _passed++;
  }

  private static void TestHistoricalSnapshotIsolation()
  {
    var store = new MarketDataStore(3);
    store.SetMaxCandlesPerSeries(3, 5);
    AddPathCandles(store, "XUSDT", new[] { 100d, 101, 102, 103, 104 });
    var at = Start.AddMinutes(25);
    var original = store.GetSnapshot("XUSDT", Interval, at);
    var previous = store.GetSnapshot("XUSDT", Interval, at.AddMinutes(-10));
    Assert(original.ClosedSampleCount == 3 && previous.ClosedSampleCount == 1 &&
      previous.LatestClosedCandle.Close == 102 && previous.FirstOpenTimeUtc == Start.AddMinutes(10),
      "A historical cutoff cannot use later closes or replay-only candles");
    AddSource(store, "XUSDT", Start.AddMinutes(20), 90, 110, 10);
    Assert(store.GetSnapshot("XUSDT", Interval, at).LatestClosedCandle.Close == 100 &&
      original.LatestClosedCandle.Close == 104, "Corrections leave previously pinned values intact");
    store.SetMaxCandlesPerSeries(2);
    Assert(store.GetSnapshot("XUSDT", Interval, at).ClosedSampleCount == 2,
      "Shrinking retention invalidates the candle index");
    _passed++;
  }
}
