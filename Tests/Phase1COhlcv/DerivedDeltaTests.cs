using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

internal static partial class Program
{
  private static FeatureValueSnapshot Reading(double value, int minute, bool stale = false) => new()
  {
    Value = value, IsValid = true, IsStale = stale, SourceDataTimestampUtc = Start.AddMinutes(minute),
    CalculatedAtUtc = Start.AddMinutes(minute)
  };

  private static void TestScaledHistory()
  {
    string folder = Directory.CreateTempSubdirectory().FullName;
    try
    {
      var trend = new MarketTrend { Name = "M30", TrendMinutes = 30 };
      const string metric = "PriceTrend";
      MarketTrendDeltaAnalysisSnapshot Raid(int index, double move, string population = "USDT", bool stale = false)
      {
        int at = index * 5;
        MetricDeltaObservation Compare(double change) => MarketTrendDeltaEngine.Compare(
          Reading(change, at), Reading(0, at - 15, stale), Start.AddMinutes(at));
        var snapshot = new MarketTrendDeltaAnalysisSnapshot
        {
          LookbackMinutes = 15,
          MarketMetrics = new Dictionary<string, MetricDeltaObservation> { [metric] = Compare(move) },
          AssetMetrics = new Dictionary<string, IReadOnlyDictionary<string, MetricDeltaObservation>>
          {
            ["A"] = new Dictionary<string, MetricDeltaObservation> { [metric] = Compare(index < 65 ? -.30 : -.60) },
            ["B"] = new Dictionary<string, MetricDeltaObservation> { [metric] = Compare(index < 65 ? .60 : -.60) }
          }
        };
        DerivedDeltaEngine.PrepareScaled(trend, snapshot, [(metric, 15, 360, false), (metric, 15, 360, false),
          (metric, 15, 5, false), (metric, 15, 360, true)], Interval, folder, population);
        return snapshot;
      }

      bool Get(MarketTrendDeltaAnalysisSnapshot snapshot, double expected, string symbol = "", int? reference = null)
      {
        bool valid = DerivedDeltaEngine.TryGet(snapshot, metric, symbol, "DeltaScaled", 15, reference, null,
          out double value, out string error, out var plain, out var usual);
        if (valid) Assert(plain.HasValue && usual > 0 && value == expected && error == "", "Scaled value " + value);
        else Assert(value == 0 && error.Length > 0, "Invalid scale needs an explanation");
        return valid;
      }

      for (int i = 0; i < 65; i++) Raid(i, i % 2 == 0 ? .12 : -.12);
      Raid(64, 1000); // Same close must not replace an already observed sample.
      Raid(65, 1000);
      Assert(!Get(Raid(67, .30), 2.5), "64/72 rolling changes is below 90% coverage");
      var ready = Raid(68, .30);
      Assert(Get(ready, 2.5) && Get(ready, 2.5, reference: 5),
        "65/72, median absolute change .12. The current move and overlapping extremes are excluded");
      Assert(Get(ready, -2, "A") && Get(ready, -1, "B"), "The same move uses each coin's own history");
      Assert(Get(Raid(69, 0), 0), "Distinct observations with a flat reading produce a valid zero");
      Assert(!Get(Raid(70, .30, stale: true), 2.5), "A stale input cannot use a saved scale");
      Assert(!Get(Raid(71, .30), 2.5, reference: 15), "An unrequested scale cannot borrow another window");
      Assert(Directory.GetFiles(folder, "*.delta").Length == 2, "All reference lengths share one series per scope");
      Assert(!Get(Raid(72, .30, "EUR"), 2.5), "A new population policy starts a separate baseline");
      Assert(!Get(Raid(200, .30, "EUR"), 2.5), "A long gap cannot fill missing changes");
      foreach (string file in Directory.GetFiles(folder, "*.delta")) File.WriteAllText(file, "broken");
      Assert(!Get(Raid(201, .30, "EUR"), 2.5), "Corrupt history cannot qualify");
      Assert(Get(Raid(205, .60, "EUR"), 2, reference: 5), "A damaged cache reseeds on the next valid close");
    }
    finally { Directory.Delete(folder, true); }
    _passed++;
  }

  private static void TestScaledPeriods()
  {
    string folder = Directory.CreateTempSubdirectory().FullName;
    try
    {
      var trend = new MarketTrend { Name = "M30", TrendMinutes = 30 };
      bool Read(string metric, int minutes, int period, double change, double expected = 0)
      {
        int close = period * minutes;
        var delta = MarketTrendDeltaEngine.Compare(Reading(change, close), Reading(0, close - minutes), Start.AddMinutes(close));
        var snapshot = new MarketTrendDeltaAnalysisSnapshot { LookbackMinutes = minutes,
          MarketMetrics = new Dictionary<string, MetricDeltaObservation> { [metric] = delta } };
        DerivedDeltaEngine.PrepareScaled(trend, snapshot, [(metric, minutes, 2 * minutes, false)], Interval, folder, "");
        bool valid = DerivedDeltaEngine.TryGet(snapshot, metric, "", "DeltaScaled", minutes, 2 * minutes, null,
          out double value, out _, out _, out _);
        if (valid) Assert(value == expected, "Unexpected completed-period scale " + value);
        return valid;
      }
      foreach (var (metric, minutes) in new[] { ("MedianATRP", 30), ("MedianFundingRate", 240) })
      {
        for (int i = 0; i < 6; i++) Read(metric, minutes, 0, 2);
        Read(metric, minutes, 1, -4);
        Assert(!Read(metric, minutes, 2, 1000), "Duplicate observations do not fill the reference window");
        Assert(Read(metric, minutes, 3, -6, -2), "Distinct candle or settlement endpoints, even median");
      }
      for (int i = 0; i < 3; i++) Read("VolumeExpansionBreadth", 30, i, 0);
      Assert(!Read("VolumeExpansionBreadth", 30, 3, 1), "A zero median cannot be used as a denominator");
    }
    finally { Directory.Delete(folder, true); }
    _passed++;
  }

  private static void TestDeltaAcceleration()
  {
    var store = NewStore();
    var names = Enumerable.Range(0, 100).Select(i => "S" + i + "USDT").ToArray();
    for (int i = 0; i < names.Length; i++)
    {
      var prices = Enumerable.Repeat(100d, 24).ToArray();
      prices[11] = i < 40 ? 101 : 99;
      prices[20] = i < 58 ? 101 : 99;
      prices[23] = i < 61 ? 101 : 99;
      AddPathCandles(store, names[i], prices);
    }
    var trend = new MarketTrend { Name = "M30", TrendMinutes = 30, Metrics = "Breadth" };
    var now = MarketTrendAnalyticsEngine.Calculate(trend, names, names, store, Interval, Start.AddMinutes(120));
    var requests = new Dictionary<int, IReadOnlyCollection<string>> { [15] = ["Breadth"], [60] = ["Breadth"] };
    var groups = MarketTrendDeltaEngine.CalculateGroups(trend, requests, now, store, Interval);
    bool Resolve(MarketTrendDeltaAnalysisSnapshot snapshot, string metric, int longer = 60)
    {
      bool valid = DerivedDeltaEngine.TryGet(snapshot, metric, "", "DeltaAcceleration", 15, null, longer,
        out var result, out var error, out var plain, out _);
      if (valid) Assert(result == -3 && plain == 3 && error == "", "Breadth 40 to 58 to 61 gives acceleration -3");
      return valid;
    }
    Assert(Resolve(groups, "Breadth"), "Acceleration reuses ordinary historical analyses");
    Assert(!Resolve(groups, "Breadth", 15) && !Resolve(groups, "Breadth", 45), "Invalid or missing longer comparison");

    // 02:35, 02:40 and 02:45 have distinct price closes despite sharing the
    // 02:30 ATR endpoint. A repeated denominator does not make the return stale.
    const string ratio = "MedianReturnInATR";
    var market = new[] { "ROLLUSDT" };
    AddPathCandles(store, market[0], Enumerable.Range(1, 33).Select(i => 100d + i).ToArray());
    var rolling = new MarketTrend { Name = "M30", TrendMinutes = 30, ATRPeriod = 2, Metrics = ratio };
    var latest = MarketTrendAnalyticsEngine.Calculate(rolling, market, market, store, Interval, Start.AddMinutes(165));
    var offsets = new Dictionary<int, IReadOnlyCollection<string>> { [5] = [ratio], [10] = [ratio] };
    var priceChanges = MarketTrendDeltaEngine.CalculateGroups(rolling, offsets, latest, store, Interval);
    Assert(DerivedDeltaEngine.TryGet(priceChanges, ratio, "", "DeltaAcceleration", 5, null, 10,
      out _, out _, out _, out _), "Acceleration must use the three rolling price closes");

    // Two valid Deltas can have a shared *previous* observation. Neither such
    // a pair nor volume populations matched to different markets can be combined.
    var recent = new Dictionary<string, MetricDeltaObservation>();
    var older = new Dictionary<string, MetricDeltaObservation>();
    var pair = new MarketTrendDeltaAnalysisSnapshot { LookbackMinutes = 15, MarketMetrics = recent };
    ((IDictionary<int, MarketTrendDeltaAnalysisSnapshot>)pair.AdditionalLookbacks)[60] =
      new MarketTrendDeltaAnalysisSnapshot { LookbackMinutes = 60, MarketMetrics = older };
    recent["MedianFundingRate"] = older["MedianFundingRate"] =
      MarketTrendDeltaEngine.Compare(Reading(61, 120), Reading(58, 60), Start.AddMinutes(120));
    Assert(!Resolve(pair, "MedianFundingRate"), "Two lookbacks pointing to one settlement are unavailable");
    FeatureValueSnapshot Volume(string symbol) => new() { Value = 61, IsValid = true,
      SourceDataTimestampUtc = Start.AddMinutes(120), VolumeCoverage = new VolumeCoverageDiagnostics { ValidAssets = [symbol] } };
    recent["TopNVolumeShare"] = MarketTrendDeltaEngine.Compare(Volume("A"), Reading(58, 105), Start.AddMinutes(120));
    older["TopNVolumeShare"] = MarketTrendDeltaEngine.Compare(Volume("B"), Reading(40, 60), Start.AddMinutes(120));
    Assert(!Resolve(pair, "TopNVolumeShare"), "Different volume cohorts with the same sample count are unavailable");
    _passed++;
  }
}
