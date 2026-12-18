using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using static Core.MarketAnalyzer.MarketData.MarketTrendMetrics;

internal static partial class Program
{
  private static void TestHistoryRecovery()
  {
    var dir = Directory.CreateTempSubdirectory();
    try
    {
      var trend = new MarketTrend { Name = "Recovery", TrendMinutes = 5, BreadthExtremeLookbackMinutes = 10,
        Metrics = string.Join(",", BreadthExtremeDirection, BreadthHighAgeMinutes, BreadthLowAgeMinutes,
          BreadthDistanceFromHigh, BreadthAcceleration, BreadthWeakeningCount) };
      string[] symbols = { "TESTUSDT" };
      // Returns at 1..6 give breadth 0, 0, 100, 100, 0, 0. The last high
      // predates the final comparison window. The last low is at close 5.
      double[] prices = { 100, 99, 98, 101, 102, 101, 100 };
      MarketDataStore Cache(params int[] indices)
      {
        var store = NewStore();
        foreach (int index in indices)
        {
          var open = Start.AddMinutes(index * 5);
          store.UpsertCandle(new MarketCandle { Symbol = symbols[0], Interval = Interval, OpenTimeUtc = open,
            CloseTimeUtc = open.Add(Interval).AddMilliseconds(-1), Open = 100, High = 120, Low = 80,
            Close = prices[index], BaseVolume = 1, QuoteVolume = 100, TradeCount = 1, IsClosed = true });
        }
        return store;
      }
      IReadOnlyDictionary<string, FeatureValueSnapshot> Read(string name, MarketDataStore store, int bar) =>
        MarketTrendAnalyticsEngine.Calculate(trend, symbols, Array.Empty<string>(), store,
          Interval, Start.AddMinutes(5 * (bar + 1)).AddSeconds(1),
          breadthHistory: new BreadthExtremeHistory(Path.Combine(dir.FullName, name))).MarketMetrics;

      var full = Cache(0, 1, 2, 3, 4, 5, 6);
      for (int i = 1; i < 5; i++) Read("continuous", Cache(i - 1, i), i);
      var live = Read("continuous", Cache(4, 5), 5);
      var cold = Read("cold", full, 5);
      foreach (var kv in live)
      {
        Assert(kv.Value.IsValid, "valid reference " + kv.Key);
        Near(cold[kv.Key], kv.Value.Value ?? throw new InvalidOperationException("Missing reference"), "cold start matches uninterrupted " + kv.Key);
      }
      Near(cold[BreadthHighAgeMinutes], 10, "earlier event preserved");
      Near(cold[BreadthLowAgeMinutes], 0, "no future close");
      Near(cold[BreadthAcceleration], -100, "motion from cached closes");
      _passed++;

      Near(Read("hole", full, 3)[BreadthHighAgeMinutes], 0, "first event");
      Invalid(Read("hole", Cache(4, 5), 5)[BreadthHighAgeMinutes], "missing reference hides pre-gap event");
      var bridged = Read("hole", Cache(3, 4, 5), 5);
      Near(bridged[BreadthHighAgeMinutes], 10, "repair joins pre-gap state after restart");
      Near(bridged[BreadthAcceleration], -100, "repair restores acceleration on the same close");
      Near(bridged[BreadthLowAgeMinutes], 0, "repair processes pending close once");
      Near(Read("hole", Cache(5, 6), 6)[BreadthHighAgeMinutes], 15, "event age exceeds lookback");
      _passed++;

      Invalid(Read("partial", Cache(4, 5), 5)[BreadthExtremeDirection], "insufficient cache");
      Near(Read("partial", full, 5)[BreadthLowAgeMinutes], 0, "prefix repaired on same close");
      trend.MaxMarkets = 1;
      Invalid(Read("cold", full, 5)[BreadthExtremeDirection], "current turnover order cannot prove past ranks");
      Invalid(Read("cold", full, 5)[BreadthAcceleration], "no ranked motion inferred");
      trend.MaxMarkets = 0;
      Near(Read("cold", Cache(5, 6), 6)[BreadthHighAgeMinutes], 15, "restored settings recover saved history");
      _passed++;
    }
    finally { dir.Delete(true); }
  }
}
