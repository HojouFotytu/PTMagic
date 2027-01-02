using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

internal static partial class Program
{
  private static void TestBenchmarkReturnInputs()
  {
    const string metric = MarketTrendMetrics.RelativeStrengthBTC;
    const string asset = "AAAUSDT", btc = "BTCUSDT";
    var trend = new MarketTrend { Name = "M5", TrendMinutes = 5, Metrics = metric };
    var store = new MarketDataStore();
    var boundary = FloorSource(Boundary);
    DateTimeOffset Close(int slot) => boundary.AddMinutes(slot * 5).AddMilliseconds(-1);
    void Add(string symbol, int slot, double price) =>
      store.UpsertCandle(Candle(symbol, boundary.AddMinutes((slot - 1) * 5), price, boundary.AddMinutes(10)));
    MetricDeltaObservation Raid(DateTimeOffset at)
    {
      string[] symbols = { asset };
      var analysis = MarketTrendAnalyticsEngine.Calculate(trend, symbols, symbols, store, Interval, at);
      var delta = MarketTrendDeltaEngine.Calculate(trend, new[] { metric }, analysis, store, Interval, deltaLookbackMinutes: 5);
      Assert(delta.PreviousAsOfUtc == at.AddMinutes(-5), "Delta must use the requested offset from the raid.");
      Assert(analysis.AssetMetrics[asset][MarketTrendMetrics.PriceTrend].BenchmarkInputs == null,
        "An ordinary return should not carry benchmark evidence.");
      return delta.AssetMetrics[asset][metric];
    }

    Add(asset, -3, 50); Add(asset, -2, 50); Add(asset, -1, 55); Add(asset, 0, 66); Add(asset, 1, 66);
    Add(btc, -3, 100); Add(btc, -2, 100); Add(btc, -1, 104); Add(btc, 0, 110); Add(btc, 1, 110);
    var before = Raid(boundary.AddSeconds(-1));
    var first = Raid(Boundary);
    var same = Raid(boundary.AddMinutes(4));
    var next = Raid(boundary.AddMinutes(5));
    var inputs = first.Current.BenchmarkInputs;
    var prior = first.Previous.BenchmarkInputs;
    Assert(inputs.Asset.Symbol == asset && inputs.Benchmark.Symbol == btc && inputs.Conversion == null &&
      inputs.Asset.Close == 66 && inputs.Asset.ReferenceClose == 55 && inputs.Benchmark.Close == 110 &&
      inputs.Benchmark.ReferenceClose == 104 && prior.Asset.ReferenceClose == 50 && prior.Benchmark.ReferenceClose == 100,
      "Record the three real source closes for both symbols, including benchmarks outside the asset population.");
    Assert(new[] { inputs.Asset, inputs.Benchmark }.All(s => s.CloseUtc == Close(0) && s.ReferenceUtc == Close(-1)) &&
      new[] { prior.Asset, prior.Benchmark }.All(s => s.CloseUtc == Close(-1) && s.ReferenceUtc == Close(-2)),
      "Both returns must use aligned, completed candles.");
    double expected = 100 * (66d / 55 - 1) - 100 * (110d / 104 - 1);
    double previous = 100 * (55d / 50 - 1) - 100 * (104d / 100 - 1);
    Assert(first.Current.Value == expected && first.Previous.Value == previous && first.Delta.Value == expected - previous &&
      before.Current.BenchmarkInputs == prior && same.Current.BenchmarkInputs == inputs && same.Delta.Value == first.Delta.Value,
      "The source boundary, independent of raid cadence, determines the level and change.");
    Assert(!MarketTrendDeltaEngine.Compare(same.Current, first.Current, same.Current.CalculatedAtUtc).Delta.IsValid &&
      next.Current.IsValid && next.Current.Value == 0 && next.Delta.Value == -expected,
      "A repeated endpoint within a Delta comparison is invalid. Equal returns at a new close give a genuine zero.");
    _passed++;

    store.RemoveSeries(btc, Interval);
    Add(btc, -2, 100);
    var stale = Raid(Boundary).Current;
    Assert(!stale.IsValid && stale.BenchmarkInputs.Benchmark is { IsStale: true, Close: null, ReturnPercent: null }
      && stale.BenchmarkInputs.Benchmark.LastSeenUtc == Close(-2), "Stale BTC cannot substitute its last seen price.");
    Add(btc, -1, 104);
    var missing = Raid(Boundary).Current;
    Assert(!missing.IsValid && missing.BenchmarkInputs.Benchmark is { IsStale: false, CloseUtc: null } &&
      missing.BenchmarkInputs.Benchmark.Reason.Contains("endpoint") && missing.BenchmarkInputs.Asset.Close == 66,
      "Identify the missing current BTC endpoint even when BTC has a recent observation.");
    store.RemoveSeries(btc, Interval);
    Add(btc, -1, 104); Add(btc, 0, 110);
    var shortHistory = Raid(Boundary);
    Assert(shortHistory.Current.Value == expected && !shortHistory.Delta.IsValid && !shortHistory.Previous.IsValid &&
      shortHistory.Previous.BenchmarkInputs.Benchmark is { Close: 104, ReferenceClose: null, ReferenceUtc: null } &&
      shortHistory.Previous.BenchmarkInputs.Benchmark.Reason.Contains("reference"),
      "Missing t-10 invalidates only the change and identifies the missing earlier BTC reference.");
    Add(btc, -2, 100);
    Assert(Raid(Boundary).Delta.Value == expected - previous && shortHistory.Previous.BenchmarkInputs.Benchmark.ReferenceClose == null,
      "A repaired series recovers without changing previously captured inputs.");
    _passed++;

    trend.TrendCurrency = "Fiat";
    Add("AAAEUR", -1, 40); Add("AAAEUR", 0, 50);
    Add("BTCEUR", -1, 80); Add("BTCEUR", 0, 80);
    Add("EURUSDT", -1, 1); Add("EURUSDT", 0, 1.5);
    string[] fiat = { "AAAEUR", "BTCEUR" };
    var converted = MarketTrendAnalyticsEngine.Calculate(trend, fiat, fiat, store, Interval, Boundary, benchmarkSymbol: "BTCEUR");
    var result = converted.AssetMetrics["AAAEUR"][metric];
    Assert(result.Value == 37.5 && result.BenchmarkInputs.Benchmark.Symbol == "BTCEUR" &&
      result.BenchmarkInputs.Conversion is { Symbol: "EURUSDT", ReferenceClose: 1, Close: 1.5, ReturnPercent: 50 } &&
      ReferenceEquals(result.BenchmarkInputs.Benchmark, converted.AssetMetrics["BTCEUR"][metric].BenchmarkInputs.Benchmark),
      "Fiat returns preserve the actual contract and shared conversion inputs.");
    _passed++;
  }
}
