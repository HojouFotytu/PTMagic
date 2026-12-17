using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;

namespace Core.MarketAnalyzer
{
  // Flows into parallel loaders but never into a different Analyzer raid.
  public sealed class BinanceRaidUsage : IDisposable
  {
    private static readonly AsyncLocal<BinanceRaidUsage> Slot = new();
    internal static BinanceRaidUsage Current => Slot.Value;
    private readonly BinanceRaidUsage previous;
    private readonly object gate = new();
    private readonly SortedDictionary<string, int> attempts = new();
    private int weight, retries, peak = -1, limited, banned, failedMarkets;
    private long waitMs;

    public BinanceRaidUsage()
    {
      previous = Slot.Value;
      Slot.Value = this;
    }

    public void Dispose() => Slot.Value = previous;

    public void Dispatch(Uri uri, int retry)
    {
      if (!BinanceRateLimitTracker.TryGetLimit(uri, out _)) return;
      int cost = BinanceRateLimitTracker.EstimatedWeight(uri);
      string key = uri.Host + uri.AbsolutePath +
        (BinanceRateLimitTracker.IsFuturesFunding(uri)
          ? (BinanceRateLimitTracker.IsLargeFunding(uri) ? "[large]" : "[small]")
          : "[w" + cost + "]");
      lock (gate)
      {
        attempts[key] = attempts.GetValueOrDefault(key) + 1;
        weight += cost;
        if (retry > 0) retries++;
      }
    }

    public void Response(Uri uri, HttpResponseMessage response)
    {
      if (!BinanceRateLimitTracker.TryGetLimit(uri, out _)) return;
      lock (gate)
      {
        if (BinanceRateLimitTracker.TryGetUsedWeight(response, out int used))
          peak = Math.Max(peak, used);
        if ((int)response.StatusCode == 429) limited++;
        if ((int)response.StatusCode == 418) banned++;
      }
    }

    internal void Waited(long elapsedMs) => Interlocked.Add(ref waitMs, elapsedMs);
    internal void Missing(int count) => Interlocked.Add(ref failedMarkets, count);

    public string Summary()
    {
      lock (gate)
      {
        if (attempts.Count == 0 && waitMs == 0 && failedMarkets == 0) return "";
        return $"attempts={attempts.Values.Sum()}, retries={retries}, estimatedWeight={weight}, " +
          $"peakIP1m={(peak < 0 ? "unknown" : peak.ToString())}, limiterWaitMs={waitMs}, " +
          $"429={limited}, 418={banned}, failedMarkets={failedMarkets}, " +
          String.Join(", ", attempts.Select(p => p.Key + "=" + p.Value));
      }
    }
  }
}
