using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Helper;
using Core.MarketAnalyzer.MarketData;
using Microsoft.Extensions.Logging.Abstractions;

internal static class Program
{
  private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
  private static readonly DateTimeOffset Boundary = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
  private static readonly LogHelper Log = new LogHelper(NullLogger<LogHelper>.Instance);
  private static int _passed;

  private static async Task<int> Main()
  {
    string root = Path.Combine(Path.GetTempPath(), "PTM-WarmStart-" + Guid.NewGuid().ToString("N"));
    try
    {
      Directory.CreateDirectory(root);
      TestClosedOnlyRoundTrip(root);
      TestExchangeAndSymbolIsolation(root);
      await TestSelectedIntervalSwitch(root);
      await TestIncrementalRestart(root);
      await TestFuturesNormalizedRefreshDoesNotPrintDots();
      await TestIncompleteCacheBackfills(root);
      await TestIncompleteMemoryBackfills();
      await TestRangeExpansionAndGapRepair(root);
      await TestMetricBackfill(root);
      await TestFullWindowBackfill(root);
      TestCorruptionFailOpen(root);
      TestBoundedRestoration(root);
      TestFileSaveThrottle(root);
      await TestLegacyTakerUpgrade(root);
      await TestM15BoundaryIncrementalWithH48();
      await TestNullTakerFieldTargetedRepair();
      await TestTakerBeyondCapacityAvoidsFullReload();
      Console.WriteLine("Normalized warm-start cache tests passed: " + _passed + ".");
      return 0;
    }
    catch (Exception error)
    {
      Console.Error.WriteLine("Normalized warm-start cache tests FAILED: " + error);
      return 1;
    }
    finally
    {
      try { Directory.Delete(root, recursive: true); }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
  }

  private static void TestClosedOnlyRoundTrip(string root)
  {
    MarketDataWarmStartCache cache = NewCache(Path.Combine(root, "roundtrip"));
    MarketDataStore source = new MarketDataStore(20);
    source.UpsertCandles(Candles("BTCUSDT", 8));
    source.UpsertCandle(Candle("BTCUSDT", Boundary, 200, false));
    Assert(cache.TrySave("BinanceFutures", "BTCUSDT", Interval, Boundary, source, Log),
      "First cache checkpoint must be written.");
    MarketDataStore restored = new MarketDataStore(20);
    int count = cache.TryRestore("BinanceFutures", "BTCUSDT", Interval, Boundary, restored, Log);
    MarketDataSeriesSnapshot snapshot = restored.GetSnapshot("BTCUSDT", Interval, Boundary);
    Assert(count == 8 && snapshot.SampleCount == 8 && snapshot.ClosedSampleCount == 8,
      "Only completed candles must survive the round trip.");
    Assert(snapshot.Candles[7].Close == 107 && snapshot.Candles[7].QuoteVolume == 27,
      "OHLCV values must survive serialization exactly.");
    _passed++;
  }

  private static void TestExchangeAndSymbolIsolation(string root)
  {
    MarketDataWarmStartCache cache = NewCache(Path.Combine(root, "identity"));
    MarketDataStore source = new MarketDataStore(20);
    source.UpsertCandles(Candles("BTCUSDT", 5));
    cache.TrySave("BinanceFutures", "BTCUSDT", Interval, Boundary, source, Log);
    MarketDataStore other = new MarketDataStore(20);
    Assert(cache.TryRestore("Binance", "BTCUSDT", Interval, Boundary, other, Log) == 0,
      "Spot may not use Futures cached observations.");
    Assert(cache.TryRestore("BinanceFutures", "ETHUSDT", Interval, Boundary, other, Log) == 0,
      "A different market may not reuse BTC candles.");
    Assert(cache.TryRestore("BinanceFutures", "BTCUSDT", TimeSpan.FromMinutes(3), Boundary, other, Log) == 0,
      "An unselected 3m cache must not be populated from a 5m cache.");
    Assert(other.SeriesCount == 0, "Foreign cache keys must not populate the store.");
    _passed++;
  }

  private static async Task TestSelectedIntervalSwitch(string root)
  {
    string directory = Path.Combine(root, "interval-switch");
    var cache = new MarketDataWarmStartCache(directory, TimeSpan.Zero);
    var service = new MarketDataService(new MarketDataStore(10), cache);
    var three = TimeSpan.FromMinutes(3);
    const string symbol = "BTCUSDT";
    async Task<MarketDataRefreshStatus> Refresh(TimeSpan source, DateTimeOffset pin)
    {
      var result = await service.RefreshAtAsync(new[] { symbol }, source, 10,
        (s, count, logger, ct, anchor) =>
        {
          long step = (long)source.TotalMilliseconds;
          long last = anchor.ToUnixTimeMilliseconds() / step * step;
          return Task.FromResult(Enumerable.Range(0, count).Select(i =>
          {
            var open = DateTimeOffset.FromUnixTimeMilliseconds(last + (i - count + 1L) * step);
            return new MarketCandle { Symbol = s, Interval = source, OpenTimeUtc = open,
              CloseTimeUtc = open.Add(source).AddMilliseconds(-1),
              Open = 100, High = 101, Low = 99, Close = 100, BaseVolume = 10,
              QuoteVolume = 1000, TradeCount = 10, TakerBuyQuoteVolume = 500,
              IsClosed = open.Add(source).AddMilliseconds(-1) <= anchor };
          }).ToList());
        }, Log, maxConcurrency: 1, refreshAsOfUtc: pin, cacheExchange: "BinanceFutures",
        supportsHistoricalAnchors: true);
      return result[0];
    }
    Assert((await Refresh(Interval, Boundary)).Succeeded, "5m cold fetch");
    string fiveFile = Directory.GetFiles(directory, "*.gz", SearchOption.AllDirectories).Single();
    byte[] fiveBefore = File.ReadAllBytes(fiveFile);
    service.Store.Clear(); // Same memory isolation as the production source switch.
    Assert((await Refresh(three, Boundary.AddMinutes(6))).Succeeded, "3m cold fetch");
    Assert(service.Store.SeriesCount == 1 && service.Store.GetSnapshot(symbol, Interval, Boundary).SampleCount == 0,
      "Inactive 5m memory series must not be used");
    Assert(Directory.GetFiles(directory, "*.gz", SearchOption.AllDirectories).Length == 2 &&
      File.ReadAllBytes(fiveFile).SequenceEqual(fiveBefore), "Inactive 5m disk cache must not change");
    string threeFile = Directory.GetFiles(directory, "*.gz", SearchOption.AllDirectories).Single(p => p != fiveFile);
    byte[] threeBefore = File.ReadAllBytes(threeFile);
    service.Store.Clear();
    var back = await Refresh(Interval, Boundary.AddMinutes(10));
    Assert(back.Succeeded && !back.FullHistoryRequest && back.RequestedCandleCount < 10,
      "Switch back should restore 5m cache and repair only the missing window");
    Assert(File.ReadAllBytes(threeFile).SequenceEqual(threeBefore), "Inactive 3m disk cache must not change");
    Assert(service.Store.SeriesCount == 1, "Only selected interval remains in memory");
    _passed++;
  }

  private static async Task TestIncrementalRestart(string root)
  {
    MarketDataWarmStartCache cache = NewCache(Path.Combine(root, "restart"));
    int initialRequested = 0;
    MarketDataService initial = new MarketDataService(new MarketDataStore(10), cache);
    await initial.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 10,
      (symbol, count, logger, ct, asOf) =>
      {
        initialRequested = count;
        return Task.FromResult(Candles(symbol, count, 0));
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures");
    Assert(initialRequested == 10, "Cold startup must fetch the required full window.");

    MarketDataService warm = new MarketDataService(new MarketDataStore(10), cache);
    int restartRequested = 0;
    IReadOnlyList<MarketDataRefreshStatus> results = await warm.RefreshAtAsync(
      new[] { "BTCUSDT" }, Interval, 10,
      (symbol, count, logger, ct, asOf) =>
      {
        restartRequested = count;
        return Task.FromResult(Candles(symbol, count, 0).TakeLast(count).ToList());
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures");
    Assert(restartRequested == 3 && results[0].Succeeded,
      "Warm restart must fetch only the overlap and current window, not all 10 candles.");
    Assert(warm.Store.GetSnapshot("BTCUSDT", Interval, Boundary).SampleCount == 10,
      "Incremental refill must retain the requested window.");
    _passed++;
  }

  private static async Task TestFuturesNormalizedRefreshDoesNotPrintDots()
  {
    MarketDataService service = new MarketDataService(new MarketDataStore(5));
    TextWriter previous = Console.Out;
    using var captured = new StringWriter();
    IReadOnlyList<MarketDataRefreshStatus> results;
    try
    {
      Console.SetOut(captured);
      results = await service.RefreshAtAsync(
        new[] { "BTCUSDT", "ETHUSDT" }, Interval, 5,
        (symbol, count, logger, ct, asOf) => Task.FromResult(Candles(symbol, count)),
        Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures");
    }
    finally
    {
      Console.SetOut(previous);
    }
    Assert(captured.ToString().Length == 0,
      "Binance Futures 5m refresh must not write console progress dots or a progress prefix.");
    Assert(results.Count == 2 && results.All(status =>
      status != null && status.Succeeded && !status.Skipped && status.ReceivedCandleCount == 5),
      "Removing progress output must not change successful market refresh status counts.");
    _passed++;
  }

  private static async Task TestIncompleteCacheBackfills(string root)
  {
    MarketDataWarmStartCache cache = NewCache(Path.Combine(root, "gappy"));
    MarketDataStore source = new MarketDataStore(20);
    List<MarketCandle> series = Candles("ETHUSDT", 10);
    source.UpsertCandles(series.Where((_, index) => index != 5));
    Assert(cache.TrySave("BinanceFutures", "ETHUSDT", Interval, Boundary, source, Log),
      "A cache may checkpoint an incomplete exchange response without claiming it is usable.");
    MarketDataService warm = new MarketDataService(new MarketDataStore(10), cache);
    int requested = 0;
    await warm.RefreshAtAsync(new[] { "ETHUSDT" }, Interval, 10,
      (symbol, count, logger, ct, asOf) =>
      {
        requested = count;
        return Task.FromResult(Candles(symbol, count));
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures");
    Assert(requested == 10, "Gaps must force full anchored backfill.");
    _passed++;
  }

  private static async Task TestIncompleteMemoryBackfills()
  {
    MarketDataStore store = new MarketDataStore(10);
    // No disk restoration: a short, otherwise contiguous in-memory response
    // must retain the pre-existing conservative full-backfill behavior.
    store.UpsertCandles(Candles("LTCUSDT", 9));
    MarketDataService service = new MarketDataService(store);
    int requested = 0;
    await service.RefreshAtAsync(new[] { "LTCUSDT" }, Interval, 10,
      (symbol, count, logger, ct, asOf) =>
      {
        requested = count;
        return Task.FromResult(Candles(symbol, count));
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary);
    Assert(requested == 10,
      "Incomplete ordinary in-memory history must request full backfill.");
    _passed++;
  }

  private static async Task TestRangeExpansionAndGapRepair(string root)
  {
    var cache = new MarketDataWarmStartCache(Path.Combine(root, "range-expansion"), TimeSpan.FromHours(1));
    var original = new MarketDataStore(10);
    original.UpsertCandles(Candles("BTCUSDT", 9));
    Assert(cache.TrySave("BinanceFutures", "BTCUSDT", Interval, Boundary, original, Log), "Seed cache");
    var warm = new MarketDataService(new MarketDataStore(14), cache);
    var requests = new List<(int Count, DateTimeOffset Anchor)>();
    Task<List<MarketCandle>> Loader(string symbol, int count, LogHelper logger, CancellationToken ct, DateTimeOffset anchor)
    {
      requests.Add((count, anchor));
      long ms = anchor.ToUnixTimeMilliseconds(), step = (long)Interval.TotalMilliseconds;
      var last = DateTimeOffset.FromUnixTimeMilliseconds(ms / step * step);
      return Task.FromResult(Enumerable.Range(0, count).Select(i =>
      {
        var open = last.AddTicks((i - count + 1L) * Interval.Ticks);
        return Candle(symbol, open, 100, closed: open.Add(Interval).AddMilliseconds(-1) <= anchor, takerQuote: 10);
      }).ToList());
    }
    var result = await warm.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 14, Loader, Log,
      maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures", supportsHistoricalAnchors: true);
    Assert(result[0].Succeeded && !result[0].FullHistoryRequest &&
      result[0].HistoricalBackfillRequestedCandleCount == 4 && result[0].RequestedCandleCount == 7,
      "Expansion fetches four older candles plus three recent, not fourteen");
    Assert(warm.Store.GetSnapshot("BTCUSDT", Interval, Boundary).SampleCount == 14, "Expanded history complete");
    var restart = new MarketDataService(new MarketDataStore(14), cache);
    result = await restart.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 14, Loader, Log,
      maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures", supportsHistoricalAnchors: true);
    Assert(result[0].HistoricalBackfillRequestedCandleCount == 0, "Expanded checkpoint persisted despite throttle");
    var gapStore = new MarketDataStore(14);
    gapStore.UpsertCandles(Candles("BTCUSDT", 13).Where((c,i) => i != 3));
    result = await new MarketDataService(gapStore).RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 14, Loader, Log,
      maxConcurrency: 1, refreshAsOfUtc: Boundary, supportsHistoricalAnchors: true);
    Assert(result[0].Succeeded && result[0].HistoricalBackfillRequestedCandleCount == 1,
      "Only the internal missing candle is repaired");
    var listedStore = new MarketDataStore(14);
    listedStore.UpsertCandles(Candles("BTCUSDT", 3));
    result = await new MarketDataService(listedStore).RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 14, Loader, Log,
      maxConcurrency: 1, refreshAsOfUtc: Boundary, supportsHistoricalAnchors: true,
      onboardDate: _ => Boundary.AddMinutes(-15));
    Assert(result[0].Succeeded && result[0].HistoricalBackfillRequestedCandleCount == 0,
      "No backfill before verified listing");
    _passed++;
  }

  private static async Task TestFullWindowBackfill(string root)
  {
    var trend = new Core.Main.DataObjects.PTMagicData.MarketTrend { Name = "Earlier", TrendMinutes = 5,
      Metrics = "BreadthHighAgeMinutes", BreadthExtremeLookbackMinutes = 10 };
    const string symbol = "EARLYUSDT";
    var service = new MarketDataService(new MarketDataStore(5));
    int target = MarketTrendHistoryRequirements.ReplaySlots(trend, Interval, new[] { trend.Metrics },
      includeEventSearch: true);
    Assert(target == 7, "Allow one additional comparison period for earlier events");
    service.Store.SetMaxCandlesPerSeries(5, target);
    var rows = new double[] { 100, 99, 98, 101, 102, 103 }.Select((price, i) =>
      Candle(symbol, Boundary.AddMinutes((i - 6) * 5), price)).ToArray();
    service.Store.UpsertCandles(rows.Skip(2));
    service.Store.UpsertCandle(Candle(symbol, Boundary, 100, closed: false));
    FeatureValueSnapshot Read() => MarketTrendAnalyticsEngine.Calculate(trend, new[] { symbol }, Array.Empty<string>(),
      service.Store, Interval, Boundary, breadthHistory: new BreadthExtremeHistory(Path.Combine(root, "earlier"))).MarketMetrics[trend.Metrics];
    int attempts = 0;
    Task<List<MarketCandle>> Load(string s, int count, LogHelper log, CancellationToken ct, DateTimeOffset anchor)
    {
      attempts++;
      Assert(s == symbol && count == 2 && anchor == Boundary.AddMinutes(-20).AddMilliseconds(-1),
        "Fetch only the two pre-baseline candles");
      return Task.FromResult(rows.Take(2).ToList());
    }
    async Task Refresh() => await service.RefreshAtAsync(new[] { symbol }, Interval, 5, Load, Log,
      refreshAsOfUtc: Boundary, supportsHistoricalAnchors: true);
    Assert(!Read().IsValid, "First complete comparison is a tie");
    await Refresh();
    Assert(attempts == 1 && Read().Value == 10, "Earlier strict event recovered without waiting for a new candle");
    await Refresh();
    Assert(attempts == 1, "No repeat download for a missing low after the search window is exhausted");
    _passed++;
  }

  private static async Task TestMetricBackfill(string root)
  {
    var trend = new Core.Main.DataObjects.PTMagicData.MarketTrend { Name = "Replay", TrendMinutes = 5,
      Metrics = "BreadthExtremeDirection", BreadthExtremeLookbackMinutes = 30 };
    string[] symbols = Enumerable.Range(0, 10).Select(i => "R" + i + "USDT").ToArray();
    int target = MarketTrendHistoryRequirements.ReplaySlots(trend, Interval, new[] { trend.Metrics });
    Assert(target == 9, "Six earlier readings, one return, one reference and a forming slot");
    var service = new MarketDataService(new MarketDataStore(4), NewCache(Path.Combine(root, "bootstrap")));
    service.Store.SetMaxCandlesPerSeries(4, target);
    foreach (var s in symbols)
    {
      service.Store.UpsertCandles(Candles(s, 3));
      service.Store.UpsertCandle(Candle(s, Boundary, 103, closed: false));
    }
    var history = new BreadthExtremeHistory(Path.Combine(root, "observations"));
    FeatureValueSnapshot Read() => MarketTrendAnalyticsEngine.Calculate(trend, symbols, Array.Empty<string>(),
      service.Store, Interval, Boundary, breadthHistory: history).MarketMetrics[trend.Metrics];
    var requests = new List<string>();
    Task<List<MarketCandle>> Load(string symbol, int count, LogHelper logger, CancellationToken ct, DateTimeOffset anchor)
    {
      requests.Add(symbol);
      Assert(count == 5 && anchor == Boundary.AddMinutes(-15).AddMilliseconds(-1), "Exact older range");
      return Task.FromResult(Candles(symbol, count, -3));
    }
    async Task Refresh() => await service.RefreshAtAsync(symbols, Interval, 4, Load, Log, maxConcurrency: 1,
      refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures", supportsHistoricalAnchors: true);
    await Refresh();
    Assert(requests.Count == 0 && !Read().IsValid, "No speculative backfill before a short comparison");
    await Refresh();
    Assert(requests.Count == 8 && !Read().IsValid, "One bounded batch cannot publish partial history");
    await Refresh();
    Assert(requests.Count == symbols.Length && requests.Distinct().Count() == symbols.Length && Read().IsValid,
      "Only unfilled markets requested and no additional candle close needed");
    await Refresh();
    Assert(requests.Count == symbols.Length && service.Store.GetSnapshot(symbols[0], Interval, Boundary).SampleCount == 4,
      "No repeats or changes to ordinary live candle retention");
    var restored = new MarketDataStore(4);
    restored.SetMaxCandlesPerSeries(4, target);
    foreach (var symbol in symbols)
      NewCache(Path.Combine(root, "bootstrap")).TryRestore("BinanceFutures", symbol, Interval, Boundary, restored, Log);
    Assert(MarketTrendAnalyticsEngine.Calculate(trend, symbols, Array.Empty<string>(), restored, Interval, Boundary,
      breadthHistory: new BreadthExtremeHistory(Path.Combine(root, "rebuilt"))).MarketMetrics[trend.Metrics].IsValid,
      "Disk checkpoint alone can reconstruct after restart");
    trend.MaxMarkets = 3;
    Assert(MarketTrendHistoryRequirements.ReplaySlots(trend, Interval, new[] { trend.Metrics }) == 0,
      "No extension for missing historical rankings");
    _passed++;
  }

  private static void TestCorruptionFailOpen(string root)
  {
    string directory = Path.Combine(root, "corruption");
    MarketDataWarmStartCache cache = NewCache(directory);
    MarketDataStore original = new MarketDataStore(20);
    original.UpsertCandles(Candles("SOLUSDT", 5));
    cache.TrySave("BinanceFutures", "SOLUSDT", Interval, Boundary, original, Log);
    string file = Directory.GetFiles(directory, "*.gz", SearchOption.AllDirectories).Single();
    File.WriteAllBytes(file, new byte[] { 0x1f, 0x8b, 0x01 });
    MarketDataStore restored = new MarketDataStore(20);
    Assert(cache.TryRestore("BinanceFutures", "SOLUSDT", Interval, Boundary, restored, Log) == 0
      && restored.SeriesCount == 0,
      "Truncated gzip must fail without inserting partial history.");
    _passed++;
  }

  private static void TestBoundedRestoration(string root)
  {
    MarketDataWarmStartCache cache = NewCache(Path.Combine(root, "bounded"));
    MarketDataStore original = new MarketDataStore(20);
    original.UpsertCandles(Candles("ADAUSDT", 12));
    cache.TrySave("BinanceFutures", "ADAUSDT", Interval, Boundary, original, Log);
    MarketDataStore smaller = new MarketDataStore(5);
    cache.TryRestore("BinanceFutures", "ADAUSDT", Interval, Boundary, smaller, Log);
    MarketDataSeriesSnapshot snapshot = smaller.GetSnapshot("ADAUSDT", Interval, Boundary);
    Assert(snapshot.SampleCount == 5
      && snapshot.FirstOpenTimeUtc == Boundary.AddMinutes(-25),
      "Restoration must honor the currently configured store capacity.");
    _passed++;
  }

  private static void TestFileSaveThrottle(string root)
  {
    MarketDataWarmStartCache cache = new MarketDataWarmStartCache(
      Path.Combine(root, "throttled"), TimeSpan.FromHours(1));
    MarketDataStore source = new MarketDataStore(20);
    source.UpsertCandles(Candles("BNBUSDT", 8));
    Assert(cache.TrySave("BinanceUS", "BNBUSDT", Interval, Boundary, source, Log),
      "Initial checkpoint should be saved.");
    Assert(!cache.TrySave("BinanceUS", "BNBUSDT", Interval, Boundary, source, Log),
      "Recent snapshots must not be needlessly rewritten.");
    _passed++;
  }

  private static async Task TestLegacyTakerUpgrade(string root)
  {
    string directory = Path.Combine(root, "legacy-taker");
    MarketDataWarmStartCache cache = new MarketDataWarmStartCache(directory, TimeSpan.FromHours(1));
    var initial = Candles("BTCUSDT", 8);
    MarketDataStore source = new MarketDataStore(8);
    source.UpsertCandles(initial);
    Assert(cache.TrySave("BinanceFutures", "BTCUSDT", Interval, Boundary, source, Log),
      "Initial file is created under the stable OHLCV cache path.");

    // Reproduce exact legacy v1 content, with no per-candle taker fields.
    string path = Directory.GetFiles(directory, "*.gz", SearchOption.AllDirectories).Single();
    using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
    using (GZipStream gzip = new GZipStream(fs, CompressionLevel.Fastest))
    using (BinaryWriter writer = new BinaryWriter(gzip, Encoding.UTF8))
    {
      writer.Write(0x50544D43);
      writer.Write(1);
      writer.Write("BINANCEFUTURES");
      writer.Write("BTCUSDT");
      writer.Write(Interval.Ticks);
      writer.Write(initial.Count);
      foreach (MarketCandle candle in initial)
      {
        writer.Write(candle.OpenTimeUtc.ToUnixTimeMilliseconds());
        writer.Write(candle.CloseTimeUtc.ToUnixTimeMilliseconds());
        writer.Write(candle.Open);
        writer.Write(candle.High);
        writer.Write(candle.Low);
        writer.Write(candle.Close);
        writer.Write(candle.BaseVolume);
        writer.Write(candle.QuoteVolume);
        writer.Write(candle.TradeCount);
      }
      writer.Write(0x43414348);
    }

    MarketDataService warm = new MarketDataService(new MarketDataStore(8), cache);
    int requested = 0;
    await warm.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 8,
      (symbol, count, logger, ct, asOf) =>
      {
        requested = count;
        var rows = Candles(symbol, count).Select(candle =>
          Candle(candle.Symbol, candle.OpenTimeUtc, candle.Close, takerQuote: candle.QuoteVolume / 2)).ToList();
        return Task.FromResult(rows);
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures",
      takerTrendMinutes: new[] { 10 });

    Assert(requested == 5, "Legacy cache must repair only the newest required taker window, not 8 stored bars.");
    MarketDataSeriesSnapshot repaired = warm.Store.GetSnapshot("BTCUSDT", Interval, Boundary);
    Assert(repaired.SampleCount == 8 && repaired.ClosedCandles.Last().TakerBuyQuoteVolume.HasValue,
      "Historical OHLCV must survive selective taker repair.");

    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read))
    using (GZipStream gzip = new GZipStream(fs, CompressionMode.Decompress))
    using (BinaryReader reader = new BinaryReader(gzip, Encoding.UTF8))
      Assert(reader.ReadInt32() == 0x50544D43 && reader.ReadInt32() == 2,
        "Verified taker repair must upgrade the old cache immediately despite save throttle.");

    MarketDataService restart = new MarketDataService(new MarketDataStore(8), cache);
    int restartRequested = 0;
    await restart.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 8,
      (symbol, count, logger, ct, asOf) =>
      {
        restartRequested = count;
        return Task.FromResult(Candles(symbol, count));
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary, cacheExchange: "BinanceFutures",
      takerTrendMinutes: new[] { 10 });
    Assert(restartRequested == 3,
      "Restored v2 taker coverage must avoid repeated taker-window backfill.");
    _passed++;
  }

  // Regression for the 15-minute cyclic H48 overfetch observed on 2026-11-15.
  private static async Task TestM15BoundaryIncrementalWithH48()
  {
    const int count = 1154;
    DateTimeOffset pinned = Boundary.AddMinutes(15);
    DateTimeOffset latest = Boundary.AddMinutes(5);
    var store = new MarketDataStore(count);
    store.UpsertCandles(Enumerable.Range(0, count).Select(i =>
      Candle("BTCUSDT", latest.AddMinutes((i - count + 1) * 5), 100, takerQuote: 10)));
    var service = new MarketDataService(store);
    int requested = -1;
    await service.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, count,
      (symbol, amount, logger, ct, asOf) =>
      {
        requested = amount;
        return Task.FromResult(Enumerable.Range(0, amount).Select(i =>
          Candle(symbol, asOf.AddMinutes((i - amount) * 5), 100, takerQuote: 10)).ToList());
      }, Log, maxConcurrency: 1, refreshAsOfUtc: pinned,
      takerTrendMinutes: new[] { 15, 2880 });
    Assert(requested >= 3 && requested <= 6,
      "New M15 candle must use incremental refresh, not H48-sized repair.");
    Assert(service.Store.GetSnapshot("BTCUSDT", Interval, pinned).ClosedCandles
      .Any(x => x.OpenTimeUtc == Boundary.AddMinutes(10) && x.TakerBuyQuoteVolume == 10),
      "M15 newly closed candle is restored.");
    _passed++;
  }

  private static async Task TestNullTakerFieldTargetedRepair()
  {
    const int count = 1154;
    DateTimeOffset pinned = Boundary.AddMinutes(15);
    DateTimeOffset latest = Boundary.AddMinutes(10);
    var store = new MarketDataStore(count);
    store.UpsertCandles(Enumerable.Range(0, count).Select(i =>
    {
      DateTimeOffset open = latest.AddMinutes((i - count + 1) * 5);
      return Candle("BTCUSDT", open, 100,
        takerQuote: open == Boundary ? null : 10);
    }));
    var service = new MarketDataService(store);
    int requested = -1;
    await service.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, count,
      (symbol, amount, logger, ct, asOf) =>
      {
        requested = amount;
        return Task.FromResult(Enumerable.Range(0, amount).Select(i =>
          Candle(symbol, asOf.AddMinutes((i - amount) * 5), 100, takerQuote: 10)).ToList());
      }, Log, maxConcurrency: 1, refreshAsOfUtc: pinned,
      takerTrendMinutes: new[] { 15, 2880 });
    Assert(requested == 6,
      "An actual M15 null taker field needs six candles, not an H48 reload.");
    Assert(service.Store.GetSnapshot("BTCUSDT", Interval, pinned).ClosedCandles
      .Single(x => x.OpenTimeUtc == Boundary).TakerBuyQuoteVolume == 10,
      "Targeted repair fills the source-verified null field.");
    _passed++;
  }

  private static async Task TestTakerBeyondCapacityAvoidsFullReload()
  {
    MarketDataStore store = new MarketDataStore(8);
    store.UpsertCandles(Candles("BTCUSDT", 8));
    MarketDataService service = new MarketDataService(store);
    int requested = 0;
    await service.RefreshAtAsync(new[] { "BTCUSDT" }, Interval, 8,
      (symbol, count, logger, ct, asOf) =>
      {
        requested = count;
        return Task.FromResult(Candles(symbol, count));
      }, Log, maxConcurrency: 1, refreshAsOfUtc: Boundary,
      takerTrendMinutes: new[] { 1440 });
    Assert(requested == 3,
      "An impossible taker horizon must stay unavailable, not repeatedly force full history requests.");
    _passed++;
  }

  private static MarketDataWarmStartCache NewCache(string directory) =>
    new MarketDataWarmStartCache(directory, TimeSpan.Zero);

  private static List<MarketCandle> Candles(string symbol, int count, int offset = 0) =>
    Enumerable.Range(0, count).Select(index =>
      Candle(symbol, Boundary.AddMinutes((index - count + offset) * 5), 100 + index)).ToList();

  private static MarketCandle Candle(string symbol, DateTimeOffset open, double price, bool closed = true, double? takerQuote = null) =>
    new MarketCandle
    {
      Symbol = symbol,
      Interval = Interval,
      OpenTimeUtc = open,
      CloseTimeUtc = open.Add(Interval).AddMilliseconds(-1),
      Open = price,
      High = price + 1,
      Low = price - 1,
      Close = price,
      BaseVolume = price - 80,
      QuoteVolume = price - 80,
      TakerBuyQuoteVolume = takerQuote,
      TradeCount = 10,
      IsClosed = closed
    };

  private static void Assert(bool condition, string description)
  {
    if (!condition) throw new InvalidOperationException(description);
  }
}
