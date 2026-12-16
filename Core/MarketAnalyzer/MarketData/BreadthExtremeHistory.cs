using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// The first valid breadth at a closed 5m endpoint is the historical level.
  /// Reconstructing past levels with today's turnover order changes Top-100 membership.
  /// Only the live analysis path supplies a writer. Trigger evaluation never advances it.
  /// </summary>
  public sealed class BreadthExtremeHistory
  {
    public const int ReferenceCount = 288;
    public const int IntervalMinutes = 5;
    public const int ExtremeWindowMinutes = 120;
    public const int LowWindowMinutes = 60;
    private const long Step = IntervalMinutes * 60000L;
    private static readonly JsonSerializerOptions ReadOptions = new() { RespectRequiredConstructorParameters = true };
    private readonly string directory;
    private readonly string populationPolicy;

    public BreadthExtremeHistory(string directory, string populationPolicy = "")
    {
      this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
      this.populationPolicy = populationPolicy;
    }

    public static bool IsMetric(string metric) => metric is MarketTrendMetrics.BreadthExtreme24hDirection
      or MarketTrendMetrics.BreadthExtreme24hAgeMinutes or MarketTrendMetrics.Top100BreadthLow24hAgeMinutes;

    public static int RequiredReadings(bool top100) =>
      ReferenceCount + (top100 ? LowWindowMinutes : ExtremeWindowMinutes) / IntervalMinutes;

    public static string Incompatibility(MarketTrend trend, TimeSpan interval, bool top100)
    {
      int minutes = top100 ? 30 : 15;
      if (interval != TimeSpan.FromMinutes(IntervalMinutes) || trend.TrendMinutes != minutes)
        return "Requires a " + minutes + "m MarketTrend and 5m source candles. No interval substitution is made.";
      if (top100 && trend.MaxMarkets > 0 && trend.MaxMarkets < 100)
        return "Top-100 breadth requires MaxMarkets of 0 or at least 100.";
      return null;
    }

    // A conflicted event is unknown while in the event window. Its first level still
    // belongs to the reference series for subsequent endpoints.
    private sealed record Point(long Close, double Level, bool Conflict);
    private sealed record Series(string Identity, List<Point> Points);
    internal readonly record struct Reading(int Direction, int AgeMinutes, string Error)
    {
      public static Reading Unknown(string reason) => new Reading(0, 0, reason);
    }

    private static string Digest(string value) =>
      Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal Reading Observe(MarketTrend trend, string exchange, string quote, bool top100,
      DateTimeOffset endpoint, FeatureValueSnapshot breadth)
    {
      if (breadth == null || !breadth.IsValid || breadth.IsStale || breadth.Value is not double value
        || !double.IsFinite(value) || value < 0 || value > 100 || breadth.SourceDataTimestampUtc != endpoint)
        return Reading.Unknown("No valid breadth at the closed 5m endpoint. " + breadth?.InvalidReason);
      if (top100 && breadth.EligibleSampleCount != 100)
        return Reading.Unknown("Fewer than 100 eligible markets for the Top-100 low.");

      string name = (trend.Name ?? "").Trim().ToUpperInvariant();
      string identity = Digest(JsonSerializer.Serialize(new
      {
        Version = 1, name, exchange, quote, top100, trend.TrendMinutes, trend.TrendCurrency,
        trend.MaxMarkets, trend.AllowedMarkets, trend.IgnoredMarkets, populationPolicy
      }));
      long close = endpoint.ToUnixTimeMilliseconds();
      int required = RequiredReadings(top100);
      try
      {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Digest(name) + (top100 ? "-top100" : "-breadth") + ".json");
        using var guard = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Series series = Load(path, identity, required, out bool damaged);
        var points = series.Points;
        if (points.Count > 0 && close < points[^1].Close)
          return Reading.Unknown("An older close cannot replace newer breadth history.");

        if (points.Count > 0 && close == points[^1].Close)
        {
          int last = points.Count - 1;
          if (last >= ReferenceCount && !points[last].Conflict &&
            Classify(points, last, value, top100) != Classify(points, last, points[last].Level, top100))
          {
            points[last] = points[last] with { Conflict = true };
            Save(path, series);
          }
        }
        else
        {
          // No carry-forward across a missing close. An incomplete analysis within
          // a close may still be followed by the first valid reading for that close.
          if (points.Count > 0 && close - points[^1].Close != Step) points.Clear();
          if (points.Count == required) points.RemoveAt(0);
          points.Add(new Point(close, value, false));
          Save(path, series);
        }

        if (points.Count < required)
          return Reading.Unknown((damaged ? "Invalid history discarded. " : "") +
            "Consecutive closed 5m breadth readings: " + points.Count + "/" + required + ".");
        for (int i = ReferenceCount; i < points.Count; i++)
          if (points[i].Conflict)
            return Reading.Unknown("Repeated calculations disagree on the breadth event at " +
              DateTimeOffset.FromUnixTimeMilliseconds(points[i].Close).ToString("O") + ".");
        for (int i = points.Count - 1; i >= ReferenceCount; i--)
        {
          int direction = Classify(points, i, points[i].Level, top100);
          if (direction != 0)
            return new Reading(direction, (points.Count - 1 - i) * IntervalMinutes, null);
        }
        // Capped ages make 0 a real fresh event. Only a complete, event-free
        // window can return this cap. Unknowns never publish a numeric value.
        return new Reading(0, top100 ? LowWindowMinutes : ExtremeWindowMinutes, null);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
      {
        return Reading.Unknown("Breadth history unavailable: " + error.Message);
      }
    }

    private static int Classify(List<Point> points, int index, double value, bool top100)
    {
      bool high = !top100;
      bool low = true;
      for (int i = index - 1; i >= index - ReferenceCount && (high || low); i--)
      {
        high &= value > points[i].Level;
        low &= value < points[i].Level;
      }
      return high ? 1 : low ? -1 : 0;
    }

    private static Series Load(string path, string identity, int limit, out bool damaged)
    {
      damaged = false;
      try
      {
        using var stream = File.OpenRead(path);
        if (stream.Length <= 65536)
        {
          Series series = JsonSerializer.Deserialize<Series>(stream, ReadOptions);
          if (series?.Identity != identity) return new Series(identity, new List<Point>());
          var points = series.Points;
          if (points != null && points.Count <= limit && points.All(p => p != null &&
            p.Close > 0 && p.Close % Step == Step - 1 && double.IsFinite(p.Level) && p.Level >= 0 && p.Level <= 100)
            && points.Zip(points.Skip(1), (a, b) => b.Close - a.Close).All(diff => diff == Step))
            return series;
        }
        damaged = true;
      }
      catch (FileNotFoundException) { }
      catch (JsonException) { damaged = true; }
      return new Series(identity, new List<Point>());
    }

    private static void Save(string path, Series series)
    {
      string staging = path + ".tmp";
      using (var stream = File.Create(staging))
      {
        JsonSerializer.Serialize(stream, series);
        stream.Flush(true);
      }
      File.Move(staging, path, overwrite: true);
    }
  }
}
