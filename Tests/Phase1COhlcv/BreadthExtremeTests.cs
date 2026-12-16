using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using static Core.MarketAnalyzer.MarketData.MarketTrendMetrics;

internal static partial class Program
{
  private static void TestBreadthExtremes()
  {
    string root = Path.Combine(Path.GetTempPath(), "ptm-breadth-" + Guid.NewGuid().ToString("N"));
    var trend = new MarketTrend { Name = "Fast", TrendMinutes = 15,
      Metrics = BreadthExtreme24hDirection + "," + BreadthExtreme24hAgeMinutes };
    var top = new MarketTrend { Name = "Liquid", TrendMinutes = 30, Metrics = Top100BreadthLow24hAgeMinutes };

    // Feed the real rolling return path with exact, closed endpoints. Reopen the
    // history each time to exercise disk persistence, including conflict flags.
    MarketTrendAnalysisSnapshot At(MarketTrend t, int bar, int rising, int missing = 0,
      int delay = 1, string policy = "A", bool writer = true)
    {
      var store = NewStore();
      int size = t == top ? 101 : 10;
      var names = Enumerable.Range(0, size).Select(i => "C" + i + "USDT").ToArray();
      DateTimeOffset end = Start.AddMinutes(60 + 5 * bar);
      for (int i = missing; i < size; i++)
      {
        void Candle(DateTimeOffset close, double price) => store.UpsertCandle(new MarketCandle
        {
          Symbol = names[i], Interval = Interval, OpenTimeUtc = close - Interval,
          CloseTimeUtc = close.AddMilliseconds(-1), IsClosed = true,
          Open = price, High = price, Low = price, Close = price, TradeCount = 1, BaseVolume = 1, QuoteVolume = 100
        });
        Candle(end.AddMinutes(-t.TrendMinutes), 100);
        Candle(end, i < rising || i == 100 ? 101 : 100);
      }
      return MarketTrendAnalyticsEngine.Calculate(t, names, Array.Empty<string>(), store, Interval, end.AddSeconds(delay),
        breadthHistory: writer ? new BreadthExtremeHistory(root, policy) : null);
    }

    void Event(int bar, int rising, int direction, int age, int delay = 1)
    {
      var result = At(trend, bar, rising, delay: delay);
      Near(result.MarketMetrics[BreadthExtreme24hDirection], direction, "extreme direction at " + bar);
      Near(result.MarketMetrics[BreadthExtreme24hAgeMinutes], age, "extreme age at " + bar);
      Assert(result.MarketMetrics.Count == 2 && result.MarketMetrics[BreadthExtreme24hAgeMinutes].SourceDataTimestampUtc
        == result.ExpectedClosedCandleTimeUtc, "Only selected values on the pinned close");
    }
    FeatureValueSnapshot Low(int bar, int rising, int missing = 0) =>
      At(top, bar, rising, missing).MarketMetrics[Top100BreadthLow24hAgeMinutes];

    try
    {
      var legacy = new MarketTrend { Name = "Fast", TrendMinutes = 15, Metrics = "Breadth" };
      Near(At(legacy, 0, 6).MarketMetrics[Breadth], 60, "unchanged ordinary breadth");
      var wrong = new MarketTrend { Name = "Wrong", TrendMinutes = 20, Metrics = "Breadth," + BreadthExtreme24hDirection };
      var wrongResult = At(wrong, 0, 6);
      Invalid(wrongResult.MarketMetrics[BreadthExtreme24hDirection], "wrong trend duration");
      Near(wrongResult.MarketMetrics[Breadth], 60, "incompatible event does not disable ordinary breadth");
      var threeSource = NewStore();
      for (int i = 0; i <= 5; i++)
      {
        var open = Start.AddMinutes(i * 3);
        threeSource.UpsertCandle(new MarketCandle
        {
          Symbol = "AUSDT", Interval = TimeSpan.FromMinutes(3), OpenTimeUtc = open,
          CloseTimeUtc = open.AddMinutes(3).AddMilliseconds(-1), IsClosed = true,
          Open = 10, High = 15, Low = 10, Close = 10 + i
        });
      }
      var three = MarketTrendAnalyticsEngine.Calculate(trend, new[] { "AUSDT" }, Array.Empty<string>(),
        threeSource, TimeSpan.FromMinutes(3), Start.AddMinutes(18), new[] { Breadth, BreadthExtreme24hDirection },
        breadthHistory: new BreadthExtremeHistory(root));
      Near(three.MarketMetrics[Breadth], 100, "ordinary 3m-source breadth remains valid");
      Assert(three.MarketMetrics[BreadthExtreme24hDirection].InvalidReason.Contains("5m source"), "no 3m substitution");
      Assert(!Directory.Exists(root), "disabled and incompatible trends write no history");
      Assert(BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, BreadthExtreme24hDirection, true, out _)
        && !BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, Breadth, true, out _),
        "the hidden breadth dependency is not a trigger");
      _passed++;

      for (int i = 0; i < 311; i++)
      {
        int level = i == 0 ? 10 : i == 288 ? 8 : 5;
        var snapshot = At(trend, i, level);
        Invalid(snapshot.MarketMetrics[BreadthExtreme24hDirection], "requires all 312 closes");
        Invalid(snapshot.MarketMetrics[BreadthExtreme24hAgeMinutes], "unknown age before full window");
      }
      // Point 288 did not beat point 0. At 311 it is still inside the event window.
      Event(311, 5, 0, 120);
      Event(312, 8, 0, 120);
      Event(313, 9, 1, 0);
      Event(313, 9, 1, 0, delay: 299);
      Event(314, 9, 1, 5);
      Event(315, 2, -1, 0);
      Event(316, 2, -1, 5);
      Event(317, 10, 1, 0);
      for (int i = 318; i <= 340; i++) Event(i, 5, 1, (i - 317) * 5);
      Event(341, 5, 0, 120);
      Event(342, 0, -1, 0);
      Event(342, 1, -1, 0); // still a low, but the first level must remain zero
      Event(343, 0, -1, 5);
      Invalid(At(trend, 342, 9).MarketMetrics[BreadthExtreme24hDirection], "out-of-order close");
      Invalid(At(trend, 344, 6, writer: false).MarketMetrics[BreadthExtreme24hDirection], "historical replay cannot append");
      Event(344, 4, -1, 10);
      _passed++;

      for (int i = 0; i < 299; i++) Invalid(Low(i, 50), "Top-100 requires all 300 closes");
      Near(Low(299, 40), 0, "fresh Top-100 low");
      Near(Low(300, 60), 5, "later high preserves low");
      Near(Low(301, 40), 10, "equal low does not renew");
      for (int i = 302; i <= 310; i++) Near(Low(i, 50), (i - 299) * 5, "low under 60 minutes");
      Near(Low(311, 50), 60, "low expires at 60 minutes");
      Near(Low(312, 30), 0, "low after expiry");
      Near(Low(312, 31), 0, "same decision on repeated close");
      Near(Low(313, 30), 5, "first level preserved");
      Invalid(Low(313, 29), "repeated close changes decision");
      Invalid(Low(313, 30), "conflict survives restart and identical retry");
      for (int i = 314; i <= 324; i++) Invalid(Low(i, 50), "conflicted event remains unknown inside window");
      Near(Low(325, 50), 60, "conflict leaves event window");
      Invalid(Low(326, 0, missing: 11), "failed Top-100 coverage cannot promote the 101st market");
      var repaired = Low(326, 30);
      Near(repaired, 60, "first complete observation at this close");
      Assert(repaired.SampleCount == 100 && repaired.EligibleSampleCount == 100, "frozen Top-100 input");
      _passed++;

      Invalid(At(trend, 345, 0, missing: 2).MarketMetrics[BreadthExtreme24hDirection], "inadequate coverage");
      var gap = At(trend, 346, 10);
      Invalid(gap.MarketMetrics[BreadthExtreme24hAgeMinutes], "gap invalidates previous event");
      Assert(gap.MarketMetrics[BreadthExtreme24hAgeMinutes].InvalidReason.Contains("1/312"), "restarted history");
      Assert(At(trend, 347, 5).MarketMetrics[BreadthExtreme24hAgeMinutes].InvalidReason.Contains("2/312"),
        "consecutive recovery");
      Assert(At(trend, 348, 5, policy: "B").MarketMetrics[BreadthExtreme24hAgeMinutes].InvalidReason.Contains("1/312"),
        "population policy change isolates history");
      string file = Directory.GetFiles(root, "*-breadth.json").Single();
      File.WriteAllText(file, "{");
      Assert(At(trend, 349, 5, policy: "B").MarketMetrics[BreadthExtreme24hAgeMinutes].InvalidReason.Contains("1/312"),
        "torn history never supplies an event");
      using (File.Open(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Invalid(At(trend, 350, 5, policy: "B").MarketMetrics[BreadthExtreme24hDirection], "history lock unavailable");
      Assert(!Directory.EnumerateFiles(root, "*.tmp").Any(), "no temporary history left after publish");
      _passed++;
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
  }
}
