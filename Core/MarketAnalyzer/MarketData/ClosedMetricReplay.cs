using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  // One pinned, uncapped cohort. Cached candles cannot reproduce a historical
  // ticker ranking. Require exact inputs except for verified pre-listing history.
  internal sealed class ClosedMetricReplay
  {
    private readonly MarketTrend trend;
    private readonly string[] symbols;
    private readonly string quote;
    private readonly TimeSpan interval;
    private readonly DateTimeOffset asOf;
    private readonly MarketDataStore store;
    private readonly Func<string, DateTimeOffset?> onboardDate;
    private readonly Dictionary<string, DateTimeOffset?> listings = new(StringComparer.OrdinalIgnoreCase);
    internal bool AtCacheBoundary { get; private set; }
    internal string StopReason { get; private set; } = "";
    private readonly Dictionary<string, MarketDataSeriesSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, double?> breadth = new();

    internal ClosedMetricReplay(MarketTrend trend, string[] symbols, string quote, TimeSpan interval,
      DateTimeOffset asOf, MarketDataStore store, Func<string, DateTimeOffset?> onboardDate)
    {
      this.trend = trend;
      this.symbols = symbols;
      this.quote = quote;
      this.interval = interval;
      this.asOf = asOf;
      this.store = store;
      this.onboardDate = onboardDate;
    }

    private MarketDataSeriesSnapshot Snapshot(string symbol)
    {
      if (!snapshots.TryGetValue(symbol, out var snapshot))
        snapshots[symbol] = snapshot = store.GetReplaySnapshot(symbol, interval, asOf);
      return snapshot;
    }

    internal void RequestHistory(string metric, bool includeEventSearch = false)
    {
      int slots = MarketTrendHistoryRequirements.ReplaySlots(trend, interval, new[] { metric }, includeEventSearch);
      if (slots <= store.MaxCandlesPerSeries) return;
      foreach (var symbol in symbols) store.RequestReplay(symbol, interval, slots);
      if (MarketTrendFiatConversion.IsFiat(trend.TrendCurrency) &&
          MarketTrendFiatConversion.ConversionSymbol(quote) is string fx && fx.Length > 0)
        store.RequestReplay(fx, interval, slots);
    }

    private double? Missing(string symbol, DateTimeOffset end, DateTimeOffset firstOpen)
    {
      var rows = Snapshot(symbol).ClosedCandles;
      AtCacheBoundary = rows.Count > 0 && firstOpen < rows[0].OpenTimeUtc;
      StopReason = (AtCacheBoundary ? "Reached the cached history boundary for " : "Incomplete historical input for ") +
        symbol + " at " + end.ToString("yyyy-MM-dd HH:mm:ss") + " UTC.";
      return null;
    }

    internal double? Read(long close, string source = null, bool motion = false)
    {
      StopReason = "";
      AtCacheBoundary = false;
      if (trend.MaxMarkets > 0 || symbols.Length == 0 || close <= 0 ||
          close >= asOf.ToUnixTimeMilliseconds()) return null;
      var end = DateTimeOffset.FromUnixTimeMilliseconds(close);
      var at = end.AddMilliseconds(1);
      if (source == null)
      {
        if (breadth.TryGetValue(close, out var cached)) return cached;
        var fx = MarketTrendFiatConversion.IsFiat(trend.TrendCurrency)
          ? MarketTrendFiatConversion.ConversionSymbol(quote) : null;
        var firstOpen = at.AddMinutes(-trend.TrendMinutes).Subtract(interval);
        int rising = 0, valid = 0, eligible = symbols.Length;
        foreach (string symbol in symbols)
        {
          var series = Snapshot(symbol);
          var result = fx == null
            ? MarketTrendAnalyticsEngine.CalculateReturn(series, trend.TrendMinutes, at)
            : MarketTrendFiatConversion.CalculateReturn(series, Snapshot(fx), quote, trend.TrendMinutes, at);
          if (!result.IsValid || result.IsStale || result.SourceDataTimestampUtc != end ||
            result.Value is not double value || !double.IsFinite(value))
          {
            // Before a verified listing there was no market. During its first
            // return window it is eligible but cannot yet supply a reference.
            // Never relax the same-members rule for motion or skip a real hole.
            if (!motion && onboardDate != null)
            {
              if (!listings.TryGetValue(symbol, out var date)) listings[symbol] = date = onboardDate(symbol);
              if (date is DateTimeOffset listed && listed > DateTimeOffset.UnixEpoch && listed <= asOf)
              {
                long step = (long)interval.TotalMilliseconds;
                long firstBar = listed.ToUnixTimeMilliseconds() / step * step;
                if (firstBar > close) { eligible--; continue; }
                if (firstBar > firstOpen.ToUnixTimeMilliseconds()) continue;
              }
            }
            return Missing(symbol, end, firstOpen);
          }
          valid++;
          if (value > 0) rising++;
        }
        if (valid == 0 || !MarketMetricCoverage.IsReady(valid, eligible))
        {
          StopReason = "Verified listing history leaves " + valid + " of " + eligible + " usable markets.";
          return null;
        }
        double percent = rising * 100.0 / valid;
        if (valid == symbols.Length) breadth[close] = percent;
        return percent;
      }

      var volumes = new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
      foreach (string symbol in symbols)
      {
        var volume = TrendPeriodMetricsCalculator.Calculate(Snapshot(symbol), trend.TrendMinutes, at,
          needATR: false, needVolumeExpansion: false, needLastVolume: true).LastQuoteVolume;
        if (!VolumeDistributionCoverage.Usable(volume) || volume.SourceDataTimestampUtc != end)
          return Missing(symbol, end, at.AddMinutes(-trend.TrendMinutes));
        volumes.Add(symbol, volume);
      }
      var level = VolumeDistributionCoverage.Calculate(source, trend, symbols, volumes,
        new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, FeatureValueSnapshot>(), at, quote);
      if (level.IsValid && !level.IsStale && level.SourceDataTimestampUtc == end) return level.Value;
      StopReason = level.InvalidReason;
      return null;
    }
  }
}
