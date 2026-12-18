using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using static Core.MarketAnalyzer.MarketData.MarketTrendMetrics;

internal static partial class Program
{
  private static void TestBreadthExtremes()
  {
    string root = Path.Combine(Path.GetTempPath(), "ptm-breadth-" + Guid.NewGuid().ToString("N"));
    string metrics = String.Join(",", BreadthExtremeDirection, BreadthExtremeAgeMinutes, BreadthLowAgeMinutes, BreadthHighAgeMinutes);
    var trend = new MarketTrend { Name = "Fast", TrendMinutes = 20, BreadthExtremeLookbackMinutes = 15, Metrics = metrics };

    // Use the production ranking and rolling return paths. Reopen the saved
    // history on every calculation, including multiple raids on the same close.
    MarketTrendAnalysisSnapshot At(MarketTrend t, int bar, int rising, int minutes = 5, int missing = 0,
      int delay = 1, string policy = "A", bool writer = true, int size = 10)
    {
      var store = NewStore();
      var interval = TimeSpan.FromMinutes(minutes);
      DateTimeOffset end = Start.AddMinutes(120 + minutes * bar);
      var names = Enumerable.Range(0, size).Select(i => "C" + i + "USDT").ToArray();
      var recent = new Dictionary<string, Market>();
      for (int i = size - 1; i >= 0; i--)
      {
        recent[names[i]] = new Market { Volume24h = size - i };
        if (i < missing) continue;
        void Candle(DateTimeOffset close, double price) => store.UpsertCandle(new MarketCandle
        {
          Symbol = names[i], Interval = interval, OpenTimeUtc = close - interval,
          CloseTimeUtc = close.AddMilliseconds(-1), IsClosed = true,
          Open = price, High = price, Low = price, Close = price, TradeCount = 1, BaseVolume = 1, QuoteVolume = 100
        });
        Candle(end.AddMinutes(-t.TrendMinutes), 100);
        Candle(end, i < rising ? 101 : 100);
      }
      var universe = new AnalyzerUniverseSnapshot(end, "USDT", names.Select(n => new AnalyzerUniverseMarket { Symbol = n }));
      var population = MarketTrendPopulationSelector.Select(t, recent, universe, "USDT", store, interval, end.AddSeconds(delay));
      return MarketTrendAnalyticsEngine.Calculate(t, population.GlobalSymbols, population.AssetSymbols, store, interval,
        end.AddSeconds(delay), breadthHistory: writer ? new BreadthExtremeHistory(root, policy) : null);
    }

    void Event(int bar, int rising, int direction, int? high, int? low, int delay = 1)
    {
      var result = At(trend, bar, rising, delay: delay);
      Near(result.MarketMetrics[BreadthExtremeDirection], direction, "direction at " + bar);
      void Age(string metric, int? expected)
      {
        var reading = result.MarketMetrics[metric];
        if (expected.HasValue) Near(reading, expected.Value, metric + " at " + bar);
        else Invalid(reading, metric + " before first event");
        Assert(reading.SourceDataTimestampUtc == result.ExpectedClosedCandleTimeUtc, "age uses the pinned close");
      }
      Age(BreadthExtremeAgeMinutes, direction > 0 ? high : direction < 0 ? low : null);
      Age(BreadthHighAgeMinutes, high);
      Age(BreadthLowAgeMinutes, low);
      Assert(result.MarketMetrics.Count == 4, "only selected metrics");
    }

    try
    {
      var ordinary = new MarketTrend { Name = "Ordinary", TrendMinutes = 15, Metrics = Breadth };
      Near(At(ordinary, 0, 6).MarketMetrics[Breadth], 60, "ordinary breadth");
      ordinary.Metrics += "," + BreadthExtremeDirection;
      foreach (int invalid in new[] { -5, 0, 7 })
      {
        ordinary.BreadthExtremeLookbackMinutes = invalid;
        var wrong = At(ordinary, 0, 6);
        Invalid(wrong.MarketMetrics[BreadthExtremeDirection], "invalid comparison duration");
        Near(wrong.MarketMetrics[Breadth], 60, "incompatible event keeps ordinary breadth available");
      }
      Assert(!Directory.Exists(root), "disabled and incompatible trends write no history");
      Assert(BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, BreadthExtremeDirection, true, out _)
        && !BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, Breadth, true, out _),
        "the hidden breadth dependency is not a trigger");
      _passed++;

      for (int i = 0; i < 3; i++)
        foreach (var reading in At(trend, i, 5).MarketMetrics.Values)
          Invalid(reading, "requires three preceding levels");
      Event(3, 5, 0, null, null);
      Event(4, 8, 1, 0, null);
      Event(4, 8, 1, 0, null, delay: 299);
      Event(5, 8, 1, 5, null);
      Event(6, 2, -1, 10, 0);
      Event(7, 9, 1, 0, 5);
      for (int i = 8; i <= 36; i++) Event(i, 5, 1, (i - 7) * 5, (i - 6) * 5);
      Event(37, 4, -1, 150, 0);
      Event(37, 3, -1, 150, 0);
      Event(38, 4, -1, 155, 5);
      _passed++;

      // A repeated 3 would tie if the duplicate at 37 had overwritten the first 4.
      foreach (int retry in new[] { 3, 4 })
      {
        var disputed = At(trend, 38, retry).MarketMetrics;
        Invalid(disputed[BreadthExtremeDirection], "disputed direction");
        Invalid(disputed[BreadthExtremeAgeMinutes], "disputed age");
        Invalid(disputed[BreadthLowAgeMinutes], "disputed low");
        Near(disputed[BreadthHighAgeMinutes], 155, "undisputed high");
      }
      Event(39, 7, 1, 0, null);
      Event(40, 1, -1, 5, 0);
      Invalid(At(trend, 39, 9).MarketMetrics[BreadthExtremeDirection], "out-of-order close");
      Invalid(At(trend, 41, 10, writer: false).MarketMetrics[BreadthExtremeDirection], "replay cannot append");
      Event(41, 1, -1, 10, 5);
      _passed++;

      Invalid(At(trend, 42, 0, missing: 2).MarketMetrics[BreadthExtremeDirection], "inadequate coverage");
      for (int i = 43; i < 46; i++)
      {
        var gap = At(trend, i, 5);
        Invalid(gap.MarketMetrics[BreadthExtremeAgeMinutes], "gap invalidates previous event");
        Assert(gap.MarketMetrics[BreadthExtremeAgeMinutes].InvalidReason.Contains((i - 42) + "/4"), "consecutive recovery");
      }
      Event(46, 6, 1, 0, null);
      var previousFiles = Directory.GetFiles(root, "*-5m.json");
      Assert(At(trend, 47, 5, policy: "B").MarketMetrics[BreadthExtremeAgeMinutes].InvalidReason.Contains("1/4"),
        "population policy change isolates history");
      string file = Directory.GetFiles(root, "*-5m.json").Except(previousFiles).Single();
      Event(47, 5, 1, 5, null);
      File.WriteAllText(file, "{");
      Assert(At(trend, 48, 5, policy: "B").MarketMetrics[BreadthExtremeAgeMinutes].InvalidReason.Contains("1/4"),
        "damaged history never supplies an event");
      using (File.Open(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Invalid(At(trend, 49, 5, policy: "B").MarketMetrics[BreadthExtremeDirection], "history lock unavailable");
      Assert(!Directory.EnumerateFiles(root, "*.tmp").Any(), "no temporary history left after publish");
      _passed++;

      var three = new MarketTrend { Name = "Fast", TrendMinutes = 9, BreadthExtremeLookbackMinutes = 6,
        MaxMarkets = 4, Metrics = BreadthLowAgeMinutes };
      Invalid(At(three, 0, 2, 3).MarketMetrics[BreadthLowAgeMinutes], "three-minute series starts separately");
      Invalid(At(three, 1, 3, 3).MarketMetrics[BreadthLowAgeMinutes], "second baseline close");
      var only = At(three, 2, 1, 3).MarketMetrics.Single();
      Assert(only.Key == BreadthLowAgeMinutes && only.Value.SampleCount == 4, "one selected metric over four markets");
      Near(only.Value, 0, "three-minute low");
      Near(At(three, 3, 4, 3).MarketMetrics[BreadthLowAgeMinutes], 3, "later high preserves the low");
      three.Metrics = metrics;
      var both = At(three, 4, 5, 3).MarketMetrics;
      Near(both[BreadthHighAgeMinutes], 3, "fifth market excluded, equal high does not renew");
      Near(both[BreadthLowAgeMinutes], 6, "newly selected metrics reuse the same series");
      Near(both[BreadthExtremeDirection], 1, "latest three-minute event");
      three.BreadthExtremeLookbackMinutes = 12;
      Assert(At(three, 5, 0, 3).MarketMetrics[BreadthLowAgeMinutes].InvalidReason.Contains("1/5"), "lookback change");
      three.MaxMarkets = 7;
      Assert(At(three, 6, 0, 3).MarketMetrics[BreadthLowAgeMinutes].InvalidReason.Contains("1/5"), "population change");
      three.TrendMinutes = 12;
      Assert(At(three, 7, 0, 3).MarketMetrics[BreadthLowAgeMinutes].InvalidReason.Contains("1/5"), "return duration change");
      _passed++;

      var liquid = new MarketTrend { Name = "Liquid", TrendMinutes = 30, MaxMarkets = 100,
        Metrics = BreadthLowAgeMinutes, BreadthExtremeLookbackMinutes = 5 };
      Invalid(At(liquid, 0, 50, size: 101).MarketMetrics[BreadthLowAgeMinutes], "first ranked level");
      Invalid(At(liquid, 1, 40, missing: 11, size: 101).MarketMetrics[BreadthLowAgeMinutes], "no replacement by rank 101");
      var repaired = At(liquid, 1, 40, size: 101).MarketMetrics[BreadthLowAgeMinutes];
      Near(repaired, 0, "first complete observation on this close");
      Assert(repaired.SampleCount == 100 && repaired.EligibleSampleCount == 100, "top 100 by volume");
      _passed++;

      var daily = new MarketTrend { Name = "Daily", TrendMinutes = 15, Metrics = metrics };
      for (int i = 0; i < 288; i++)
        Invalid(At(daily, i, i == 0 ? 10 : 5).MarketMetrics[BreadthExtremeDirection], "288 preceding levels required");
      Near(At(daily, 288, 8).MarketMetrics[BreadthExtremeDirection], 0, "oldest level included");
      Near(At(daily, 289, 9).MarketMetrics[BreadthExtremeDirection], 1, "oldest level evicted");
      var requirements = MarketTrendHistoryRequirements.Describe(daily, new[] { BreadthExtremeDirection }, TimeSpan.FromMinutes(3), Start);
      Assert(requirements.Single().Basis.Contains("480 preceding"), "default lookback uses 480 three-minute readings");
      _passed++;

      // More than 64 KiB of consecutive levels must survive reopening the file.
      var weekly = new MarketTrend { Name = "Weekly", TrendMinutes = 60, Metrics = BreadthHighAgeMinutes,
        BreadthExtremeLookbackMinutes = 10080 };
      for (int i = 0; i < 2016; i++)
        Invalid(At(weekly, i, 0, size: 1).MarketMetrics[BreadthHighAgeMinutes], "week-long baseline");
      Near(At(weekly, 2016, 1, size: 1).MarketMetrics[BreadthHighAgeMinutes], 0, "week-long high");
      Near(At(weekly, 2017, 1, size: 1).MarketMetrics[BreadthHighAgeMinutes], 5, "week-long tie");
      _passed++;
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
  }
}
