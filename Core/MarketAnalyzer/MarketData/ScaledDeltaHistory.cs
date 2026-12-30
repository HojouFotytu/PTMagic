using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// One series per metric, scope, lookback and symbol. Save the actual matched
  /// Delta, never a difference between two independently ranked market baskets.
  /// Reference lengths share the series. Only one symbol's history is resident.
  /// </summary>
  internal static class ScaledDeltaHistory
  {
    private readonly record struct Point(long Minute, double Size);
    // Batch small primitive writes and reads before crossing into the codec.
    private const int BufferSize = 64 * 1024;

    private static long Minute(FeatureValueSnapshot reading) =>
      DerivedDeltaEngine.Close(reading).Value.ToUnixTimeMilliseconds() / 60000;

    internal static void Update(string directory, string identity, MarketTrend trend, TimeSpan interval,
      string metric, int lookback, bool asset, Dictionary<string, MetricDeltaObservation> readings,
      int[] references, int cadence)
    {
      // Do not reset the baseline just because a trigger, display preference or
      // a second reference window changed. Do invalidate a changed definition.
      var key = new { Name = trend.Name.ToUpperInvariant(), metric, lookback, asset };
      var definition = new
      {
        Version = 1, key, identity, interval.Ticks, trend.Platform, trend.TrendCurrency, trend.TrendMinutes,
        trend.FundingLookbackMinutes, trend.MaxMarkets, trend.AllowedMarkets, trend.IgnoredMarkets,
        trend.ExcludeMainCurrency, trend.TrendThreshold, trend.ATRPeriod, trend.ATRPBreadthThreshold,
        trend.VolumeExpansionLookback, trend.VolumeExpansionBreadthThreshold, trend.StrongVolumeExpansionThreshold,
        trend.TopNVolumeCount, trend.ExtremePositiveFundingThreshold, trend.ExtremeNegativeFundingThreshold,
        trend.StrongBuyerDominanceThreshold, trend.CorrelationLookback
      };
      string Hash(object data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
      Directory.CreateDirectory(directory);
      string path = Path.Combine(directory, Hash(key) + ".delta");
      string stamp = Hash(definition);
      using var guard = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
      string temporary = path + ".tmp";
      long cutoff = readings.Values.Min(r => Minute(r.Previous)) - references.Max();
      try
      {
        try { Rewrite(File.Exists(path)); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
          // A damaged file cannot supply even a partial baseline. Seed it with
          // this raid's verified readings so warming up can resume immediately.
          Rewrite(false);
        }
      }
      finally { File.Delete(temporary); }

      void Rewrite(bool load)
      {
        bool changed = false;
        var pending = new Dictionary<string, MetricDeltaObservation>(readings, StringComparer.OrdinalIgnoreCase);
        var points = new List<Point>();
        using (var output = new BinaryWriter(new BufferedStream(
          new GZipStream(File.Create(temporary), CompressionLevel.Fastest), BufferSize)))
        {
          output.Write(stamp);
          if (load)
          {
            using var input = new BinaryReader(new BufferedStream(
              new GZipStream(File.OpenRead(path), CompressionMode.Decompress), BufferSize));
            if (input.ReadString() == stamp)
            {
              while (input.ReadBoolean())
              {
                string symbol = input.ReadString();
                int count = input.ReadInt32();
                if (count <= 0) throw new InvalidDataException();
                points.Clear();
                long previous = long.MinValue;
                for (int i = 0; i < count; i++)
                {
                  var point = new Point(input.ReadInt64(), input.ReadDouble());
                  if (point.Minute <= previous || point.Size < 0 || !double.IsFinite(point.Size))
                    throw new InvalidDataException();
                  previous = point.Minute;
                  if (point.Minute >= cutoff) points.Add(point);
                  else changed = true;
                }
                pending.Remove(symbol, out var reading);
                Save(symbol, reading);
              }
              if (input.BaseStream.ReadByte() != -1) throw new InvalidDataException();
            }
          }
          foreach (var item in pending)
          {
            points.Clear();
            Save(item.Key, item.Value);
          }
          output.Write(false);

          void Save(string symbol, MetricDeltaObservation reading)
          {
            if (reading != null)
            {
              long end = Minute(reading.Current);
              long start = Minute(reading.Previous);
              int step = cadence == 0 ? SettlementCadence(points, start, end) : cadence;
              foreach (int length in references)
                (reading.Scales ??= new())[length] = Scale(points, start, length, step);
              if (points.Count == 0 || end > points[^1].Minute)
              {
                points.Add(new Point(end, Math.Abs(reading.Delta.Value.Value)));
                changed = true;
              }
            }
            if (points.Count == 0) return;
            output.Write(true);
            output.Write(symbol);
            output.Write(points.Count);
            foreach (var point in points)
            {
              output.Write(point.Minute);
              output.Write(point.Size);
            }
          }
        }
        if (changed) File.Move(temporary, path, true);
      }
    }

    // Funding schedules vary by instrument. Do not count raids or hard-code
    // eight hours. Use the shortest observed spacing so missed settlements
    // cannot silently relax the required number of prior changes.
    private static int SettlementCadence(List<Point> points, long start, long end)
    {
      long step = end - start;
      for (int i = 1; i < points.Count && points[i].Minute <= end; i++)
        step = Math.Min(step, points[i].Minute - points[i - 1].Minute);
      return (int)step;
    }

    private static (double? Usual, string Error) Scale(List<Point> points, long start, int reference, int cadence)
    {
      if (cadence <= 0 || reference < cadence) return (null, "DeltaScaled reference is shorter than one observation.");
      int expected = (int)Math.Ceiling((double)reference / cadence);
      // Endpoint window [start-reference, start). Excluding the start itself
      // keeps the full current move and every overlapping change out of the scale.
      double[] sizes = points.Where(p => p.Minute >= start - reference && p.Minute < start)
        .Select(p => p.Size).ToArray();
      if (!MarketMetricCoverage.IsReady(sizes.Length, expected))
        return (null, $"DeltaScaled needs 90% of earlier changes ({sizes.Length}/{expected} available).");
      Array.Sort(sizes);
      int middle = sizes.Length / 2;
      double median = sizes[middle];
      if (sizes.Length % 2 == 0) median = sizes[middle - 1] + (median - sizes[middle - 1]) / 2;
      return median == 0 ? (0d, "DeltaScaled median absolute change is zero.") : (median, "");
    }
  }
}
