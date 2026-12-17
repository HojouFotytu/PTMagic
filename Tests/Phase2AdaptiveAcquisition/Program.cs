using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Core.Helper;
using Core.MarketAnalyzer;
using Core.MarketAnalyzer.MarketData;
using Microsoft.Extensions.Logging.Abstractions;

internal static class Program
{
  private static int _groups;
  private static readonly LogHelper Log = new LogHelper(NullLogger<LogHelper>.Instance);
  private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
  private static readonly Uri Funding = new Uri("https://fapi.binance.com/fapi/v1/fundingRate?symbol=BTCUSDT");
  private static readonly Uri Klines = new Uri("https://fapi.binance.com/fapi/v1/klines?symbol=BTCUSDT&limit=500");
  private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
  private static void Passed(string reason) { ++_groups; Console.WriteLine("PASS " + reason); }

  public static async Task<int> Main(string[] args)
  {
    if (args.Length == 2 && args[0] == "--reserve-batch")
    {
      Console.WriteLine(ReserveBatch(args[1]));
      return 0;
    }
    try
    {
      MetricRegistry();
      UsageAndIsolation();
      FundingQuota();
      await SharedAdmission();
      await FundingTiers();
      IPWeight();
      FuturesKlinePagePlanning();
      Cooldowns();
      await RecoverableWait();
      await CancellationWait();
      await Deadline();
      await UnboundedFunding();
      Console.WriteLine("PASS: Funding-only admission, " + _groups + " focused groups.");
      Console.WriteLine("LIMIT: Offline checks; configured runtime acceptance separate.");
      return 0;
    }
    catch (Exception error) { Console.Error.WriteLine("FAIL: " + error); return 1; }
  }

  private static void MetricRegistry()
  {
    string[] names = MarketTrendMetrics.Names.ToArray();
    Check(names.Length == 111 && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 111, "Registry must have 111 distinct metrics.");
    int global = names.Count(name => MarketTrendMetrics.TryGetScope(name, out var scope) &&
      (scope == MarketTrendMetricScope.Both || scope == MarketTrendMetricScope.Global));
    int assetOnly = names.Count(name => MarketTrendMetrics.TryGetScope(name, out var scope) &&
      scope == MarketTrendMetricScope.Asset);
    Check(global == 86 && assetOnly == 25 &&
      MarketTrendMetrics.TryGetScope(MarketTrendMetrics.PricePathEfficiency, out var pathScope) &&
      pathScope == MarketTrendMetricScope.Asset &&
      MarketTrendMetrics.TryGetScope("TradeCountExpansion", out var countScope) && countScope == MarketTrendMetricScope.Asset &&
      MarketTrendMetrics.TryGetScope("AverageTradeSizeChange", out var sizeScope) && sizeScope == MarketTrendMetricScope.Asset &&
      MarketTrendMetrics.TryGetScope("MedianTradeCountExpansion", out var mc) && mc == MarketTrendMetricScope.Global &&
      MarketTrendMetrics.TryGetScope("MedianAverageTradeSizeChange", out var ms) && ms == MarketTrendMetricScope.Global &&
      MarketTrendMetrics.TryGetScope(MarketTrendMetrics.MedianPricePathEfficiency, out var medianPathScope) &&
      medianPathScope == MarketTrendMetricScope.Global &&
      names.Contains(MarketTrendMetrics.BreadthExtremeDirection) &&
      names.Contains(MarketTrendMetrics.BreadthExtremeAgeMinutes) &&
      names.Contains(MarketTrendMetrics.BreadthLowAgeMinutes) &&
      names.Contains(MarketTrendMetrics.BreadthHighAgeMinutes) &&
      names.Contains(MarketTrendMetrics.TakerBuyRatio) &&
      names.Contains(MarketTrendMetrics.TakerImbalance) && names.Contains(MarketTrendMetrics.FundingRate) &&
      names.Contains(MarketTrendMetrics.FundingSum) &&
      names.Contains(MarketTrendMetrics.MedianFundingRate) &&
      names.Contains(MarketTrendMetrics.PositiveFundingBreadth) &&
      names.Contains(MarketTrendMetrics.NegativeFundingBreadth) &&
      names.Contains(MarketTrendMetrics.ExtremePositiveFundingBreadth) &&
      names.Contains(MarketTrendMetrics.ExtremeNegativeFundingBreadth) &&
      names.Contains(MarketTrendMetrics.MedianTakerBuyRatio) &&
      names.Contains(MarketTrendMetrics.BuyerDominanceBreadth) &&
      names.Contains(MarketTrendMetrics.StrongBuyerDominanceBreadth) &&
      names.Contains(MarketTrendMetrics.TakerImbalanceDispersion) &&
      names.Contains(MarketTrendMetrics.BuyerFlowPriceConfirmation) &&
      names.Contains(MarketTrendMetrics.SellerFlowPriceConfirmation) &&
      names.Contains(MarketTrendMetrics.BuyerFlowPriceDivergence) &&
      names.Contains(MarketTrendMetrics.SellerFlowPriceDivergence) &&
      names.Contains(MarketTrendMetrics.BuyerFlowPriceConfirmationVolumeShare) &&
      names.Contains(MarketTrendMetrics.SellerFlowPriceConfirmationVolumeShare) &&
      names.Contains(MarketTrendMetrics.BuyerFlowPriceDivergenceVolumeShare) &&
      names.Contains(MarketTrendMetrics.SellerFlowPriceDivergenceVolumeShare), "Wrong retained metric scope.");
    Passed("111-metric catalogue: 86 global-capable and 25 asset-only");
  }

  private static readonly Uri Large = new Uri(BinanceFuturesFundingClient.HistoryUrl(null,
    Now.AddHours(-1), Now, 1000));

  private static void UsageAndIsolation()
  {
    using var usage = new BinanceRaidUsage();
    usage.Dispatch(Large, 0);
    usage.Dispatch(Large, 1);
    usage.Dispatch(Klines, 0);
    using var response = new HttpResponseMessage((HttpStatusCode)429);
    response.Headers.TryAddWithoutValidation("X-MBX-USED-WEIGHT-1M", "1701");
    usage.Response(Large, response);
    using var other = new BinanceRaidUsage();
    string log = usage.Summary();
    Check(other.Summary() == "" && log.Contains("attempts=3, retries=1, estimatedWeight=5") &&
      log.Contains("peakIP1m=1701") && log.Contains("429=1") &&
      log.Contains("fundingRate[large]=2") && !log.Contains("BTCUSDT"), "Usage is incorrect or leaks query data.");
    Passed("Per-raid dispatch accounting, retries, peak IP weight and privacy");

    // Control group: isolated trackers cannot protect the combined IP.
    var isolated = new[] { new BinanceRateLimitTracker(), new BinanceRateLimitTracker() };
    int admitted = Enumerable.Range(0, 81).Count(i => isolated[i % 2].ReserveOrDelay(Large, Now) == TimeSpan.Zero);
    Check(admitted == 81, "Isolated tracker control did not reproduce the shared-IP gap.");
    Passed("Control reproduces 81 large pages across two isolated trackers");
  }

  private static async Task FundingTiers()
  {
    Uri Page(int size) => new Uri(Funding + "&limit=" + size);
    var info = new Uri("https://fapi.binance.com/fapi/v1/fundingInfo");
    foreach (Uri uri in new[] { Funding, info, Page(200), Page(201), Large })
    {
      var tracker = new BinanceRateLimitTracker();
      int allowed = uri == Large || uri == Page(201) ? 80 : 400;
      for (int i = 0; i < allowed; i++)
        Check(tracker.ReserveOrDelay(uri, Now) == TimeSpan.Zero, "Early page rejection " + uri);
      Check(tracker.ReserveOrDelay(uri, Now) > TimeSpan.Zero, "Page cap exceeded " + uri);
      Check(tracker.ReserveOrDelay(uri, Now.AddMinutes(5).AddSeconds(1)) == TimeSpan.Zero, "Page cap did not expire");
    }
    Passed("Funding omitted/200/201/1000 and fundingInfo five-minute boundaries");

    var mixed = new BinanceRateLimitTracker();
    for (int i = 0; i < 79; i++) mixed.ReserveOrDelay(Large, Now);
    for (int i = 0; i < 4; i++) mixed.ReserveOrDelay(info, Now.AddSeconds(1));
    Check(mixed.EstimateDelay(Large, Now.AddSeconds(2)) > TimeSpan.Zero, "Mixed quota allowed a large page");
    Check(mixed.ReserveOrDelay(Page(200), Now.AddSeconds(2)) == TimeSpan.Zero &&
      mixed.ReserveOrDelay(info, Now.AddSeconds(2)) > TimeSpan.Zero, "Blocked reservation consumed capacity");
    var scheduler = new BinanceFundingAcquisitionScheduler(Now.AddMinutes(1),
      uri => { Check(uri.Query == "?limit=1000", "Scheduler omitted production page size");
        return mixed.EstimateDelay(uri, Now.AddSeconds(3)); }, () => Now.AddSeconds(3));
    Check(!await scheduler.TryPermitAsync(), "Scheduler let a large page exceed the deadline");
    Passed("Mixed funding shares capacity and production-size preview respects deadline");
  }

  private static int ReserveBatch(string folder)
  {
    var tracker = new BinanceRateLimitTracker(folder);
    return Enumerable.Range(0, 60).Count(_ => tracker.ReserveOrDelay(Large, Now) == TimeSpan.Zero);
  }

  private static async Task<int> ChildBatch(string folder)
  {
    var start = new System.Diagnostics.ProcessStartInfo("dotnet")
    {
      UseShellExecute = false, RedirectStandardOutput = true
    };
    start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("--reserve-batch");
    start.ArgumentList.Add(folder);
    using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Child did not start");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try { await child.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) { child.Kill(true); throw; }
    Check(child.ExitCode == 0, "Reservation process failed");
    return Int32.Parse((await child.StandardOutput.ReadToEndAsync()).Trim());
  }

  private static async Task SharedAdmission()
  {
    string folder = Directory.CreateTempSubdirectory("ptm-quota-").FullName;
    try
    {
      int[] admitted = await Task.WhenAll(ChildBatch(folder), ChildBatch(folder));
      Check(admitted.Sum() == 80 && admitted.Min() >= 20, "Two processes exceeded or lost the shared budget");
      var first = new BinanceRateLimitTracker(folder);
      var second = new BinanceRateLimitTracker(folder);
      Check(first.ReserveOrDelay(Large, Now) > TimeSpan.Zero &&
        second.ReserveOrDelay(Large, Now.AddMinutes(5).AddSeconds(1)) == TimeSpan.Zero, "Restart lost quota or expiry");
      Passed("Two real processes share 80 large requests and preserve rolling expiry after restart");

      var t = Now.AddMinutes(6);
      Guid id = Guid.NewGuid();
      Check(first.ReserveOrDelay(Klines, t, id) == TimeSpan.Zero, "Initial weighted attempt failed");
      using var header = new HttpResponseMessage(HttpStatusCode.OK);
      header.Headers.TryAddWithoutValidation("X-MBX-USED-WEIGHT-1M", "1911");
      second.ObserveResponse(Klines, header, t);
      Check(second.ReserveOrDelay(Klines, t) > TimeSpan.Zero, "Other client's usage ignored outstanding request");
      using var missing = new HttpResponseMessage(HttpStatusCode.OK);
      first.ObserveResponse(Klines, missing, t, id);
      using var late = new HttpResponseMessage(HttpStatusCode.OK);
      late.Headers.TryAddWithoutValidation("X-MBX-USED-WEIGHT-1M", "1");
      second.ObserveResponse(Klines, late, t);
      Check(first.ReserveOrDelay(Klines, t) > TimeSpan.Zero, "Missing or late header reduced usage");
      t = t.AddMinutes(2);
      first.ObserveWeightLimit(Klines, 10, t);
      Check(first.ReserveOrDelay(Klines, t) == TimeSpan.Zero && second.ReserveOrDelay(Klines, t) > TimeSpan.Zero,
        "Lower exchange limit not shared");
      Passed("Shared metadata, in-flight reservations, third-party usage and missing/late headers");

      using var limited = new HttpResponseMessage((HttpStatusCode)429);
      limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(14));
      first.ObserveResponse(Large, limited, t);
      using var banned = new HttpResponseMessage((HttpStatusCode)418);
      banned.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
      Check(second.EstimateDelay(Large, t) >= TimeSpan.FromSeconds(14), "429 cooldown was private");
      second.ObserveResponse(Large, banned, t);
      first.ObserveResponse(Klines, limited, t);
      var restart = new BinanceRateLimitTracker(folder);
      Check(restart.ReserveOrDelay(Klines, t.AddMinutes(2)) > TimeSpan.Zero &&
        restart.ReserveOrDelay(Klines, t.AddMinutes(3)) == TimeSpan.Zero, "Ban shortened or lost after restart");
      Passed("Shared 429 and 418 keep the longest cooldown across restarts");

      File.WriteAllText(Path.Combine(folder, "fapi.binance.com.json"), "{}");
      try { first.ReserveOrDelay(Large, t); throw new Exception("Invalid state allowed fresh quota"); }
      catch (InvalidDataException) { }
      var blocked = new BinanceRateLimitTracker(Path.Combine(folder, "fapi.binance.com.json"));
      try { blocked.ReserveOrDelay(Klines, t); throw new Exception("Unavailable state allowed fresh quota"); }
      catch (IOException) { }
      Passed("Unreadable or corrupt shared state cannot grant a private budget");
    }
    finally { Directory.Delete(folder, true); }
  }

  private static void FundingQuota()
  {
    var limiter = new BinanceRateLimitTracker();
    for (int i = 0; i < 400; i++)
      Check(limiter.ReserveOrDelay(Funding, Now) == TimeSpan.Zero, "Funding quota exhausted prematurely.");
    Check(limiter.ReserveOrDelay(Funding, Now) > TimeSpan.Zero, "Funding quota missing safe cap.");
    Check(limiter.ReserveOrDelay(Funding, Now.AddMinutes(5).AddSeconds(1)) == TimeSpan.Zero, "Quota did not recover.");
    Passed("Funding five-minute provider quota");
  }

  private static void FuturesKlinePagePlanning()
  {
    Type source = typeof(MarketCandle).Assembly.GetType(
      "Core.MarketAnalyzer.MarketData.BinanceKlineClient")
      ?? throw new InvalidOperationException("Kline client not found.");
    MethodInfo plan = source.GetMethod("PlanKlineRequestLimit",
      BindingFlags.Static | BindingFlags.NonPublic)
      ?? throw new InvalidOperationException("Kline page planner not found.");
    int Limit(string exchange, string interval, int remaining) =>
      (int)(plan.Invoke(null, new object[] { exchange, interval, remaining })
        ?? throw new InvalidOperationException("Missing page size."));
    Check(Limit("BinanceFutures", "5m", 1154) == 1000 &&
      Limit("BinanceFutures", "5m", 154) == 154,
      "Cold 96-hour history should require two Futures pages, not three.");
    Check(Limit("BinanceFutures", "3m", 1154) == 1000 && Limit("BinanceFutures", "3m", 154) == 154,
      "3m Futures acquisition retains efficient pagination.");
    Check(Limit("BinanceFutures", "5m", 3) == 3 &&
      Limit("BinanceFutures", "5m", 0) == 0,
      "Incremental and no-work request limits must be preserved.");
    Check(Limit("BinanceFutures", "1m", 1154) == 500 &&
      Limit("Binance", "5m", 1154) == 500 &&
      Limit("BinanceUS", "5m", 1154) == 500,
      "Futures 1m, Binance Spot and Binance US retain 500 per page.");
    var oldUri = new Uri("https://fapi.binance.com/fapi/v1/klines?symbol=BTCUSDT&limit=500");
    var newUri = new Uri("https://fapi.binance.com/fapi/v1/klines?symbol=BTCUSDT&limit=1000");
    var oldWeights = new BinanceRateLimitTracker();
    var newWeights = new BinanceRateLimitTracker();
    for (int i = 0; i < 384; i++)
      Check(oldWeights.ReserveOrDelay(oldUri, Now) == TimeSpan.Zero &&
        newWeights.ReserveOrDelay(newUri, Now) == TimeSpan.Zero,
        "500 and 1000 candle Futures pages must both consume 5 weight.");
    Check(oldWeights.ReserveOrDelay(oldUri, Now) > TimeSpan.Zero &&
      newWeights.ReserveOrDelay(newUri, Now) > TimeSpan.Zero,
      "Neither page size may exceed the 80% shared Futures weight cap.");
    Passed("Futures 3m/5m pagination and request-weight invariants");
  }

  private static void IPWeight()
  {
    var limiter = new BinanceRateLimitTracker();
    using var result = new HttpResponseMessage(HttpStatusCode.OK);
    result.Headers.TryAddWithoutValidation("X-MBX-USED-WEIGHT-1M", "1918");
    limiter.ObserveResponse(Klines, result, Now);
    Check(limiter.ReserveOrDelay(Klines, Now) > TimeSpan.Zero, "Shared IP header was ignored.");
    Check(limiter.ReserveOrDelay(Klines, Now.AddMinutes(1).AddSeconds(1)) == TimeSpan.Zero, "IP weight failed to reset.");
    Passed("Shared IP weight");
  }

  private static void Cooldowns()
  {
    var limiter = new BinanceRateLimitTracker();
    using (var result = new HttpResponseMessage((HttpStatusCode)429))
    {
      result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(11));
      limiter.ObserveResponse(Funding, result, Now);
    }
    Check(limiter.EstimateDelay(Klines, Now.AddSeconds(1)) > TimeSpan.Zero &&
      limiter.ReserveOrDelay(Funding, Now.AddSeconds(1)) > TimeSpan.Zero, "429 shared-host cooldown missing.");
    Check(limiter.ReserveOrDelay(Funding, Now.AddSeconds(12)) == TimeSpan.Zero, "429 cooldown did not expire.");
    var banned = new BinanceRateLimitTracker();
    using (var result = new HttpResponseMessage((HttpStatusCode)418)) banned.ObserveResponse(Funding, result, Now);
    Check(banned.ReserveOrDelay(Klines, Now.AddMinutes(1)) > TimeSpan.Zero &&
      banned.ReserveOrDelay(Funding, Now.AddMinutes(2).AddSeconds(1)) == TimeSpan.Zero, "418 cooldown missing.");
    Passed("429/418 cooldowns");
  }

  private static async Task RecoverableWait()
  {
    DateTimeOffset clock = Now;
    int observations = 0, waits = 0;
    var scheduler = new BinanceFundingAcquisitionScheduler(Now.AddMinutes(1),
      _ => ++observations == 1 ? TimeSpan.FromSeconds(12) : observations == 2 ? TimeSpan.FromSeconds(7) : TimeSpan.Zero,
      () => clock, (delay, ct) => { ++waits; clock = clock.Add(delay); return Task.CompletedTask; });
    Check(await scheduler.TryPermitAsync() && waits == 2 && observations == 3 &&
      clock == Now.AddSeconds(19), "Funding quota wait/recheck failed.");
    Passed("Recoverable provider quota wait");
  }

  private static async Task CancellationWait()
  {
    using var cancellation = new CancellationTokenSource();
    var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var scheduler = new BinanceFundingAcquisitionScheduler(Now.AddMinutes(1),
      _ => TimeSpan.FromSeconds(10), () => Now,
      async (_, ct) => { waiting.TrySetResult(true); await Task.Delay(Timeout.InfiniteTimeSpan, ct); });
    Task<bool> pending = scheduler.TryPermitAsync(cancellation.Token);
    Check(ReferenceEquals(await Task.WhenAny(waiting.Task, Task.Delay(TimeSpan.FromSeconds(2))), waiting.Task),
      "Did not enter cancellable wait.");
    cancellation.Cancel();
    try { await pending; throw new InvalidOperationException("Cancelled funding wait succeeded."); }
    catch (OperationCanceledException) { }
    Passed("Cancellation while funding waits");
  }

  private static async Task Deadline()
  {
    var expired = new BinanceFundingAcquisitionScheduler(Now.AddSeconds(-1), _ => TimeSpan.Zero, () => Now);
    Check(!await expired.TryPermitAsync(), "Expired raid accepted acquisition.");
    var blocked = new BinanceFundingAcquisitionScheduler(Now.AddMinutes(1), _ => TimeSpan.FromMinutes(2), () => Now);
    Check(!await blocked.TryPermitAsync(), "Insufficient quota capacity accepted request.");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try { await blocked.TryPermitAsync(cancellation.Token); throw new InvalidOperationException("Cancelled request succeeded."); }
    catch (OperationCanceledException) { }
    Passed("Freshness and capacity deadline");
  }

  private static async Task UnboundedFunding()
  {
    string[] symbols = Enumerable.Range(0, 70).Select(i => "TEST" + i.ToString("D3") + "USDT").ToArray();
    var service = new FuturesFundingDataService();
    var report = await service.RefreshAsync(symbols, 60, Now, int.MaxValue,
      (symbol, from, until, limit, ct) => Task.FromResult<IReadOnlyList<FuturesFundingObservation>>(Array.Empty<FuturesFundingObservation>()),
      Log, default, _ => Task.FromResult(true));
    Check(report.Requests == 70 && report.CompleteSymbols == 70, "Funding has an artificial 60-request ceiling.");
    Passed("Funding has no fixed sixty-page limit");
  }
}
