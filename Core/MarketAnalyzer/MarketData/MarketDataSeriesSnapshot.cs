using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// Immutable read boundary for one normalized market time series.
  /// Feature calculations should consume ClosedCandles rather than Candles unless
  /// a calculation explicitly requires the currently forming candle.
  /// </summary>
  public sealed class MarketDataSeriesSnapshot
  {
    // A single immutable index serves all historical endpoints until this
    // symbol changes. Each snapshot still has its own close cutoff and age.
    internal sealed class SeriesIndex
    {
      public static readonly SeriesIndex Empty = new(Array.Empty<MarketCandle>(), TimeSpan.Zero);
      public IReadOnlyList<MarketCandle> Candles { get; }
      public int MissingCount { get; }
      private readonly MarketCandle[] _closed;
      private readonly bool _ordered = true;

      internal SeriesIndex(MarketCandle[] ordered, TimeSpan interval)
      {
        Candles = Array.AsReadOnly(ordered);
        _closed = Array.FindAll(ordered, candle => candle.IsClosed);
        for (int index = 1; index < _closed.Length; index++)
          if (_closed[index].CloseTimeUtc < _closed[index - 1].CloseTimeUtc) _ordered = false;
        for (int index = 1; index < ordered.Length; index++)
        {
          var gap = ordered[index].OpenTimeUtc - ordered[index - 1].OpenTimeUtc;
          if (gap > interval)
            MissingCount += Math.Max(0, (int)Math.Round(gap.TotalMilliseconds / interval.TotalMilliseconds,
              MidpointRounding.AwayFromZero) - 1);
        }
      }

      internal IReadOnlyList<MarketCandle> ClosedThrough(DateTimeOffset asOfUtc)
      {
        if (!_ordered) return Array.AsReadOnly(Array.FindAll(_closed, candle => candle.CloseTimeUtc <= asOfUtc));
        int start = 0, end = _closed.Length;
        while (start < end)
        {
          int middle = start + (end - start) / 2;
          if (_closed[middle].CloseTimeUtc <= asOfUtc) start = middle + 1;
          else end = middle;
        }
        return new ReadOnlyCollection<MarketCandle>(new ArraySegment<MarketCandle>(_closed, 0, start));
      }
    }

    internal MarketDataSeriesSnapshot(MarketSeriesKey key, SeriesIndex series, DateTimeOffset asOfUtc, TimeSpan staleAfter)
    {
      Key = key;
      AsOfUtc = asOfUtc.ToUniversalTime();
      Candles = series.Candles;
      ClosedCandles = series.ClosedThrough(AsOfUtc);
      SampleCount = Candles.Count;
      ClosedSampleCount = ClosedCandles.Count;
      IsAvailable = SampleCount > 0;
      HasClosedData = ClosedSampleCount > 0;

      if (!IsAvailable)
      {
        FirstOpenTimeUtc = null;
        LatestOpenTimeUtc = null;
        LatestCloseTimeUtc = null;
        LatestClosedOpenTimeUtc = null;
        LatestClosedCloseTimeUtc = null;
        LatestClosedCandle = null;
        IsStale = true;
        MissingCandleCount = 0;
        HasDetectedGaps = false;
        return;
      }

      FirstOpenTimeUtc = Candles[0].OpenTimeUtc;
      LatestOpenTimeUtc = Candles[SampleCount - 1].OpenTimeUtc;
      LatestCloseTimeUtc = Candles[SampleCount - 1].CloseTimeUtc;

      if (HasClosedData)
      {
        LatestClosedCandle = ClosedCandles[ClosedSampleCount - 1];
        LatestClosedOpenTimeUtc = LatestClosedCandle.OpenTimeUtc;
        LatestClosedCloseTimeUtc = LatestClosedCandle.CloseTimeUtc;
        IsStale = AsOfUtc - LatestClosedCloseTimeUtc.Value > staleAfter;
      }
      else
      {
        LatestClosedCandle = null;
        LatestClosedOpenTimeUtc = null;
        LatestClosedCloseTimeUtc = null;
        IsStale = true;
      }

      MissingCandleCount = series.MissingCount;
      HasDetectedGaps = MissingCandleCount > 0;
    }

    public MarketSeriesKey Key { get; }
    public string Symbol => Key.Symbol;
    public TimeSpan Interval => Key.Interval;
    public IReadOnlyList<MarketCandle> Candles { get; }
    public IReadOnlyList<MarketCandle> ClosedCandles { get; }
    public DateTimeOffset AsOfUtc { get; }
    public int SampleCount { get; }
    public int ClosedSampleCount { get; }
    public bool IsAvailable { get; }
    public bool HasClosedData { get; }
    public bool IsStale { get; }
    public bool HasDetectedGaps { get; }
    public int MissingCandleCount { get; }
    public DateTimeOffset? FirstOpenTimeUtc { get; }
    public DateTimeOffset? LatestOpenTimeUtc { get; }
    public DateTimeOffset? LatestCloseTimeUtc { get; }
    public DateTimeOffset? LatestClosedOpenTimeUtc { get; }
    public DateTimeOffset? LatestClosedCloseTimeUtc { get; }
    public MarketCandle LatestClosedCandle { get; }

    public bool TryGetLatestClosedCandle(out MarketCandle candle)
    {
      candle = LatestClosedCandle;
      return candle != null;
    }
  }
}
