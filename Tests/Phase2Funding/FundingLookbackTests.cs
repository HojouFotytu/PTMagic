using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Microsoft.Extensions.Logging.Abstractions;

internal static class FundingLookbackTests
{
  // Synthetic settlement histories modelling the 24 December 2026 KST coverage change.
  private static readonly DateTimeOffset Settlement = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
  private static readonly string[] Metrics = {
    "FundingRate", "FundingSum", "FundingRateVsHistory", "MedianFundingRate",
    "NegativeFundingBreadth", "ExtremeNegativeFundingBreadth", "MedianFundingRateVsHistory",
    "NegativeFundingPressure", "PositiveFundingPressure"
  };

  private static void Check(bool pass, string message)
  {
    if (!pass) throw new Exception("Funding lookback: " + message);
  }

  private static void Near(FeatureValueSnapshot sample, double expected, string message) =>
    Check(sample.IsValid && sample.Value.HasValue && Math.Abs(sample.Value.Value - expected) < 1e-10,
      $"{message} (expected {expected}, got {sample.Value}, {sample.InvalidReason})");

  private static IEnumerable<FuturesFundingObservation> History(string symbol, int index)
  {
    // Five hourly markets continue settling. A sixth stops after 09:00 KST.
    // The other 509 settle every eight hours. Include a later Special rate.
    for (int hour = -24; hour <= (index == 5 ? 0 : 2); hour += index < 6 ? 1 : 8)
    {
      decimal rate = hour < 0 ? .0001m : hour == 2 ? .0003m :
        index is >= 6 and < 15 ? -.0005m : index is >= 15 and < 49 ? -.0002m : .0002m;
      yield return new() { Symbol = symbol, RateType = "Regular",
        NativeRate = rate, FundingTimeUtc = Settlement.AddHours(hour) };
    }
    yield return new() { Symbol = symbol, RateType = "Special",
      NativeRate = .9m, FundingTimeUtc = Settlement.AddMinutes(119) };
  }

  private static void CheckRequirements()
  {
    var trend = new MarketTrend { Name = "H2", TrendMinutes = 120, FundingLookbackMinutes = 720 };
    var trigger = new Trigger { MarketTrendName = trend.Name, MarketTrendRelation = "Delta" };
    var settings = new AnalyzerSettings { GlobalSettings = new() { new() { Triggers = new() { trigger } } } };
    var trends = new[] { trend };
    foreach (var (metric, minutes) in new[] {
      ("NegativeFundingBreadth", 720), ("NegativeFundingPressure", 1440),
      ("MedianProjectedFundingCostInPriorATR", 2880) })
    {
      trend.Metrics = trigger.Metric = metric;
      var requirements = MarketTrendHistoryRequirements.Describe(trend, new[] { metric }, Interval, Settlement,
        deltaMetrics: new[] { metric }).Single();
      Check(FuturesFundingDataService.RequiredHorizonMinutes(trends) == minutes &&
        FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == minutes + 120 &&
        requirements.FundingWindowMinutes == minutes + 120, metric + " acquisition and history must agree");
    }
    trend.Metrics = "PriceTrend";
    Check(FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == 0,
      "an override alone must not enable funding collection");
    trend.Metrics = "FundingSum,MedianProjectedFundingCostInPriorATR";
    trend.FundingLookbackMinutes = 3001;
    Check(FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == 3001,
      "a longer settled window must survive mixed projected and settled requirements");
    trend.Metrics = "FundingSum";
    trend.FundingLookbackMinutes = 17;
    settings.SingleMarketSettings = new() { new() { OffTriggers = new() { new() {
      MarketTrendName = trend.Name, MarketTrendRelation = "Delta", Metric = "FundingSum" } } } };
    Check(FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == 137,
      "SMS OffTrigger Delta must support a shorter, unaligned lookback");
    settings.SingleMarketSettings[0].OffTriggers[0].DeltaLookbackMinutes = 7;
    Check(FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == 24,
      "the explicit off-trigger offset replaces the H2 comparison without changing the 17m settlement window");

    trend.Metrics = "FundingSum,NegativeFundingPressure,MedianProjectedFundingCostInPriorATR";
    trend.FundingLookbackMinutes = 720;
    trigger.DeltaLookbackMinutes = 15;
    settings.SingleMarketSettings[0].Triggers = new()
    {
      new() { MarketTrendName = trend.Name, MarketTrendRelation = "Delta", Metric = "FundingSum", DeltaLookbackMinutes = 3017 },
      new() { MarketTrendName = trend.Name, MarketTrendRelation = "Delta", Metric = "NegativeFundingPressure", DeltaLookbackMinutes = 193 }
    };
    var offsets = MarketTrendDeltaSelection.LongestLookbacks(MarketTrendDeltaSelection.GroupByLookback(trend, settings));
    var windows = MarketTrendHistoryRequirements.Describe(trend, MarketTrendMetrics.ParseEnabled(trend),
      Interval, Settlement, deltaLookbacks: offsets).ToDictionary(r => r.Metric, r => r.FundingWindowMinutes);
    Check(windows["FundingSum"] == 720 + 3017 && windows["NegativeFundingPressure"] == 1440 + 193 &&
        windows["MedianProjectedFundingCostInPriorATR"] == 2880 + 15 &&
        FuturesFundingDataService.RequiredHorizonMinutes(trends, settings) == 720 + 3017,
      "each funding metric needs its own history plus its deepest offset, covered by one shared horizon");
  }

  public static async Task Run()
  {
    CheckRequirements();
    var before = Settlement.AddMinutes(119);
    var after = Settlement.AddMinutes(121);
    var names = Enumerable.Range(0, 515).Select(i => $"TEST{i:D3}USDT").ToArray();
    var data = new FuturesFundingDataService();
    var store = new MarketDataStore(60);
    var report = await data.RefreshAsync(names, 1560, after, int.MaxValue,
      (symbol, from, to, limit, ct) => Task.FromResult<IReadOnlyList<FuturesFundingObservation>>(
        History(symbol, Array.IndexOf(names, symbol)).Where(r => r.FundingTimeUtc >= from &&
          r.FundingTimeUtc <= to).OrderBy(r => r.FundingTimeUtc).ToArray()),
      new LogHelper(NullLogger<LogHelper>.Instance));
    Check(report.CompleteSymbols == 515, "all synthetic histories must be verified");

    var h2 = new MarketTrend { Name = "H2", TrendMinutes = 120 };
    var extended = new MarketTrend { Name = "H2", TrendMinutes = 120, FundingLookbackMinutes = 720 };
    var h12 = new MarketTrend { Name = "H12", TrendMinutes = 720 };
    MarketTrendAnalysisSnapshot Read(MarketTrend trend, DateTimeOffset pin, string[]? symbols = null) =>
      MarketTrendAnalyticsEngine.Calculate(trend, symbols ?? names, symbols ?? names, store, Interval,
        pin, Metrics, fundingData: data);

    var early = Read(h2, before).MarketMetrics;
    var analysis = Read(h2, after);
    var late = analysis.MarketMetrics;
    var warnings = new RaidMetricWarnings().BuildLines(new Dictionary<string, MarketTrendAnalysisSnapshot> { ["H2"] = analysis });
    Check(warnings.Any(line => line.Contains("NegativeFundingBreadth") && line.Contains("FundingLookbackMinutes")),
      "insufficient settlement coverage must point to the funding window");
    Check(early["NegativeFundingBreadth"].IsValid && early["NegativeFundingBreadth"].SampleCount == 515 &&
      early["NegativeFundingPressure"].SampleCount == 6, "10:59 H2 breadth and pressure use different evidence");
    Check(late.Values.All(v => !v.IsValid && !v.Value.HasValue && v.SampleCount == 5 &&
      v.EligibleSampleCount == 515), "11:01 H2 should retain only five eligible settlements");
    Check(Read(h2, Settlement.AddHours(2)).MarketMetrics["NegativeFundingBreadth"].SampleCount == 5,
      "a settlement exactly at the lower bound must expire");

    var current = Read(extended, after);
    var control = Read(h12, after);
    Check(current.FundingLookbackMinutes == 720 && current.TrendMinutes == 120 &&
      analysis.FundingLookbackMinutes == null, "capture the override independently of trend duration");
    foreach (var (metric, sample) in current.MarketMetrics)
      Check(sample.IsValid && sample.SampleCount == 515 && sample.Value == control.MarketMetrics[metric].Value &&
        sample.SourceDataTimestampUtc == Settlement, metric + " should match H12 and keep the oldest source");
    Near(current.MarketMetrics["NegativeFundingBreadth"], 4300d / 515, "negative breadth");
    Near(current.MarketMetrics["ExtremeNegativeFundingBreadth"], 900d / 515, "extreme breadth");
    Near(current.MarketMetrics["NegativeFundingPressure"], (9 * .18 + 34 * .09) / 515, "daily pressure");
    Near(current.MarketMetrics["MedianFundingRateVsHistory"], .03, "daily rate change");
    var slow = current.AssetMetrics[names[6]];
    Near(slow["FundingRate"], -.05, "most recent regular rate");
    Near(slow["FundingSum"], -.04, "two regular payments in twelve hours");
    Near(slow["FundingRateVsHistory"], -.18, "three settlements across twice the lookback");
    Check(slow.Values.All(v => v.SourceDataTimestampUtc == Settlement), "Special cannot move source time");

    foreach (int valid in new[] { 463, 464 })
    {
      var partial = names.Select((name, i) => i < valid ? name : "MISSING" + name).ToArray();
      var readings = Read(extended, after, partial);
      Check(readings.MarketMetrics.Values.All(v => v.SampleCount == valid && v.EligibleSampleCount == 515 &&
        v.IsValid == (valid == 464)), $"90% coverage with {valid} verified markets");
      Check(!readings.AssetMetrics[partial[^1]]["FundingSum"].IsValid, "unverified funding cannot sum to zero");
    }

    var delta = MarketTrendDeltaEngine.Calculate(extended, Metrics, current, store, Interval, fundingData: data);
    Check(delta.PreviousAsOfUtc == after.AddMinutes(-120), "the lookback cannot move the H2 comparison");
    var fast = delta.AssetMetrics[names[0]];
    Near(fast["FundingSum"].Previous, .13, "09:01 sum excludes later settlements");
    Near(fast["FundingSum"].Current, .16, "11:01 rolling sum");
    Near(fast["FundingRate"].Delta, .01, "a new regular settlement permits a Delta");
    Check(fast["FundingRate"].PreviousSourceDataTimestampUtc == Settlement &&
      fast["FundingRate"].Current.SourceDataTimestampUtc == Settlement.AddHours(2), "actual hourly timestamps");
    MetricDeltaObservation EarlierRate(int offset) => MarketTrendDeltaEngine.Calculate(extended,
      new[] { "FundingRate" }, current, store, Interval, fundingData: data,
      deltaLookbackMinutes: offset).AssetMetrics[names[0]]["FundingRate"];
    var custom = EarlierRate(17);
    Check(custom.PreviousSourceDataTimestampUtc == Settlement.AddHours(1),
      "the 17m comparison uses the last regular settlement at the exact earlier pin");
    Near(custom.Delta, .01, "17m comparison across a settlement");
    Check(!EarlierRate(1).Delta.IsValid && !EarlierRate(2000).Delta.IsValid,
      "a repeated settlement or uncovered earlier window cannot produce a Delta");
    foreach (var repeated in new[] { delta.AssetMetrics[names[6]]["FundingRate"],
      delta.MarketMetrics["NegativeFundingBreadth"], delta.MarketMetrics["NegativeFundingPressure"] })
      Check(repeated.Previous.IsValid && repeated.PreviousSourceDataTimestampUtc == Settlement &&
        !repeated.Delta.IsValid, "repeated sources cannot produce a Delta");
    var earlier = MarketTrendDeltaEngine.Calculate(extended, new[] { "NegativeFundingBreadth" },
      Read(extended, before), store, Interval, fundingData: data);
    Near(earlier.MarketMetrics["NegativeFundingBreadth"].Delta, 4300d / 515,
      "08:59 comparison excludes 09:00 settlements already in the cache");

    var one = new[] { names[0] };
    for (int i = 0; i <= 24; i++)
    {
      var start = Settlement.AddMinutes((i - 1) * 5);
      store.UpsertCandle(new() { Symbol = one[0], Interval = Interval, OpenTimeUtc = start,
        CloseTimeUtc = start + Interval - TimeSpan.FromMilliseconds(1), Open = 100, Low = 100,
        High = 101, Close = i == 24 ? 101 : 100, BaseVolume = 1, QuoteVolume = 100,
        TradeCount = 1, IsClosed = true });
    }
    FeatureValueSnapshot Price(MarketTrend trend) => MarketTrendAnalyticsEngine.Calculate(trend, one, one,
      store, Interval, after, new[] { "PriceTrend", "FundingRate" }, fundingData: data).MarketMetrics["PriceTrend"];
    var price = Price(h2);
    var unchanged = Price(extended);
    Near(price, 1, "two-hour price return");
    Check(unchanged.IsValid && unchanged.Value == price.Value &&
      unchanged.SourceDataTimestampUtc == price.SourceDataTimestampUtc, "H2 price and candle endpoint unchanged");
  }
}
