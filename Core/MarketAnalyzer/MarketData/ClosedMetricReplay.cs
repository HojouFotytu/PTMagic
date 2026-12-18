using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  // One pinned, uncapped cohort. Cached candles cannot reproduce a historical
  // ticker ranking. Require an exact input for every member for inferred points.
  internal sealed class ClosedMetricReplay
  {
    private readonly MarketTrend trend;
    private readonly string[] symbols;
    private readonly string quote;
    private readonly TimeSpan interval;
    private readonly DateTimeOffset asOf;
    private readonly MarketDataStore store;
    private readonly Dictionary<string, MarketDataSeriesSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, double?> breadth = new();

    internal ClosedMetricReplay(MarketTrend trend, string[] symbols, string quote, TimeSpan interval,
      DateTimeOffset asOf, MarketDataStore store)
    {
      this.trend = trend;
      this.symbols = symbols;
      this.quote = quote;
      this.interval = interval;
      this.asOf = asOf;
      this.store = store;
    }

    private MarketDataSeriesSnapshot Snapshot(string symbol)
    {
      if (!snapshots.TryGetValue(symbol, out var snapshot))
        snapshots[symbol] = snapshot = store.GetReplaySnapshot(symbol, interval, asOf);
      return snapshot;
    }

    internal void RequestHistory(string metric)
    {
      int slots = MarketTrendHistoryRequirements.ReplaySlots(trend, interval, new[] { metric });
      if (slots <= store.MaxCandlesPerSeries) return;
      foreach (var symbol in symbols) store.RequestReplay(symbol, interval, slots);
      if (MarketTrendFiatConversion.IsFiat(trend.TrendCurrency) &&
          MarketTrendFiatConversion.ConversionSymbol(quote) is string fx && fx.Length > 0)
        store.RequestReplay(fx, interval, slots);
    }

    internal double? Read(long close, string source = null)
    {
      if (trend.MaxMarkets > 0 || symbols.Length == 0 || close <= 0 ||
          close >= asOf.ToUnixTimeMilliseconds()) return null;
      var end = DateTimeOffset.FromUnixTimeMilliseconds(close);
      var at = end.AddMilliseconds(1);
      if (source == null)
      {
        if (breadth.TryGetValue(close, out var cached)) return cached;
        var fx = MarketTrendFiatConversion.IsFiat(trend.TrendCurrency)
          ? MarketTrendFiatConversion.ConversionSymbol(quote) : null;
        int rising = 0;
        foreach (string symbol in symbols)
        {
          var series = Snapshot(symbol);
          var result = fx == null
            ? MarketTrendAnalyticsEngine.CalculateReturn(series, trend.TrendMinutes, at)
            : MarketTrendFiatConversion.CalculateReturn(series, Snapshot(fx), quote, trend.TrendMinutes, at);
          if (!result.IsValid || result.IsStale || result.SourceDataTimestampUtc != end ||
            result.Value is not double value || !double.IsFinite(value)) return null;
          if (value > 0) rising++;
        }
        return breadth[close] = rising * 100.0 / symbols.Length;
      }

      var volumes = new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
      foreach (string symbol in symbols)
      {
        var volume = TrendPeriodMetricsCalculator.Calculate(Snapshot(symbol), trend.TrendMinutes, at,
          needATR: false, needVolumeExpansion: false, needLastVolume: true).LastQuoteVolume;
        if (!VolumeDistributionCoverage.Usable(volume) || volume.SourceDataTimestampUtc != end) return null;
        volumes.Add(symbol, volume);
      }
      var level = VolumeDistributionCoverage.Calculate(source, trend, symbols, volumes,
        new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, FeatureValueSnapshot>(), at, quote);
      return level.IsValid && !level.IsStale && level.SourceDataTimestampUtc == end ? level.Value : null;
    }
  }
}
