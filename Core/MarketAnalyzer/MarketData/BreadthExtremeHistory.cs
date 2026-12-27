using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Main.DataObjects.PTMagicData;
using static Core.MarketAnalyzer.MarketData.MarketTrendMetrics;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// One series per MarketTrend. The original breadth at each closed endpoint is
  /// retained because later turnover rankings can change the selected markets.
  /// The comparison window bounds the levels, never the ages of the events.
  /// </summary>
  public sealed class BreadthExtremeHistory
  {
    private static readonly JsonSerializerOptions ReadOptions = new() { RespectRequiredConstructorParameters = true };
    private readonly string directory;
    private readonly string populationPolicy;

    private readonly Action<string> report;

    public BreadthExtremeHistory(string directory, string populationPolicy = "", Action<string> report = null)
    {
      this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
      this.populationPolicy = populationPolicy;
      this.report = report;
    }

    public static bool IsMetric(string metric) => metric is BreadthExtremeDirection
      or BreadthExtremeAgeMinutes or BreadthLowAgeMinutes or BreadthHighAgeMinutes
      or BreadthDistanceFromHigh or BreadthDistanceFromLow;

    public static string PeriodSource(string metric) => metric switch
    {
      VolumeConcentrationHighAgeMinutes or VolumeConcentrationLowAgeMinutes or
        VolumeConcentrationDistanceFromHigh or VolumeConcentrationDistanceFromLow => VolumeConcentration,
      TopNVolumeShareHighAgeMinutes or TopNVolumeShareLowAgeMinutes or
        TopNVolumeShareDistanceFromHigh or TopNVolumeShareDistanceFromLow => TopNVolumeShare,
      _ => null
    };

    public static bool Recorded(string metric) => IsMetric(metric) || IsMotion(metric) || PeriodSource(metric) != null;

    public static string PeriodError(MarketTrend trend) =>
      trend.TrendMinutes <= 0 || trend.BreadthExtremeLookbackMinutes <= 0 ||
      trend.BreadthExtremeLookbackMinutes % trend.TrendMinutes != 0
        ? "BreadthExtremeLookbackMinutes must cover whole completed trend periods for volume extremes." : null;

    public static bool IsMotion(string metric) => metric is BreadthAcceleration
      or BreadthStrengtheningCount or BreadthWeakeningCount;

    private sealed record Motion(string Identity, long Close, double Level, double? Change, double? Acceleration, int Run,
      Motion Anchor = null, List<Point> Tail = null, Motion Previous = null, bool KeepsPrevious = false);

    internal void PublishMotion(MarketTrend trend, string exchange, string quote, TimeSpan interval,
      DateTimeOffset endpoint, FeatureValueSnapshot source, IEnumerable<string> constituents,
      IEnumerable<string> enabled, IDictionary<string, FeatureValueSnapshot> output, ClosedMetricReplay replay = null)
    {
      Motion state = null;
      string reason = "Requires consecutive closed breadth observations from the same markets.";
      long close = endpoint.ToUnixTimeMilliseconds();
      long step = (long)interval.TotalMilliseconds;
      if (source.IsValid && !source.IsStale && source.SourceDataTimestampUtc == endpoint &&
          source.Value is double value && double.IsFinite(value))
      {
        var name = (trend.Name ?? "").ToUpperInvariant();
        var identity = Digest(JsonSerializer.Serialize(new { name, exchange, quote, step, trend.TrendMinutes,
          populationPolicy, Members = constituents.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray() }));
        try
        {
          Directory.CreateDirectory(directory);
          string legacy = Path.Combine(directory, Digest(name) + "-" + step + "-motion.json");
          string policy = Digest(JsonSerializer.Serialize(new { name, exchange, quote, step, trend.TrendMinutes,
            trend.TrendCurrency, trend.MaxMarkets, trend.AllowedMarkets, trend.IgnoredMarkets, populationPolicy }));
          string path = Path.Combine(directory, policy + "-motion.json");
          using var guard = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
          Motion prior = null;
          try { prior = JsonSerializer.Deserialize<Motion>(File.ReadAllBytes(File.Exists(path) ? path : legacy), ReadOptions); }
          catch (FileNotFoundException) { }
          catch (JsonException) { }
          if (prior != null && prior.Identity != identity)
          {
            // An observed membership change is a real break, even on a fully cached store.
            prior = null;
            replay = null;
          }
          if (prior?.Close == close && prior.Level != value && prior.KeepsPrevious)
          {
            // The exchange corrected a candle of this endpoint after its first
            // read. Replace the last observation and keep the earlier run. A
            // membership change at this endpoint stays a break.
            if (prior.Previous == null && prior.Change == null && prior.Tail == null) replay = null;
            prior = prior.Previous;
          }
          bool retry = prior?.Close == close && prior.Level == value && prior.Tail != null && replay != null;
          if (prior != null && prior.Close >= close && !retry)
          {
            if (prior.Close == close && prior.Level == value) state = prior;
            else reason = "Conflicting or older breadth observation.";
          }
          else
          {
            Motion Advance(Motion previous, long at, double level)
            {
              double? change = previous != null && at - previous.Close == step ? level - previous.Level : null;
              int run = change > 0 ? Math.Max(0, previous.Run) + 1 : change < 0 ? Math.Min(0, previous.Run) - 1 : 0;
              return new Motion(identity, at, level, change, change - previous?.Change, run);
            }

            // Keep the last confirmed run and the observed suffix until the
            // gap is repaired or a tie/reversal makes earlier motion irrelevant.
            Motion anchor = prior?.Tail == null ? prior : prior.Anchor;
            var tail = prior?.Tail?.ToList() ?? new List<Point>();
            if (!retry) tail.Add(new Point(close, value));
            var missing = new Stack<Point>();
            int index = tail.Count - 1;
            long at = close;
            int direction = 0;
            bool runKnown = false;
            while (at > (anchor?.Close ?? 0))
            {
              double? level = index >= 0 && tail[index].Close == at ? tail[index--].Level : replay?.Read(at, motion: true);
              if (!level.HasValue) break;
              if (missing.Count > 0)
              {
                int movement = Math.Sign(missing.Peek().Level - level.Value);
                if (missing.Count == 1) direction = movement;
                if (movement == 0 || movement != direction) runKnown = true;
              }
              missing.Push(new Point(at, level.Value));
              at -= step;
              if (runKnown && missing.Count >= 3) break;
            }
            Motion next = anchor;
            bool unresolved = replay != null && (!runKnown || missing.Count < 3) && at != anchor?.Close;
            foreach (var point in missing) next = Advance(next, point.Close, point.Level);
            if (unresolved)
            {
              if (!next.Acceleration.HasValue) replay.RequestHistory(BreadthAcceleration);
              if (missing.Count > tail.Count) tail = missing.ToList();
              // A strictly monotone breadth run has at most one step per member.
              if (tail.Count > source.SampleCount + 2) tail.RemoveRange(0, tail.Count - 2);
              next = next with { Anchor = anchor, Tail = tail };
            }
            next = next with { Previous = retry ? prior.Previous : prior == null ? null : prior with { Previous = null }, KeepsPrevious = !retry || prior.KeepsPrevious };
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(path + ".tmp", path, true);
            state = next;
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { reason = "Breadth change history unavailable. " + ex.Message; }
      }
      else reason = "Current breadth unavailable. " + source.InvalidReason;

      foreach (string metric in enabled.Where(IsMotion))
      {
        double? result = state?.Change == null ? null : metric == BreadthAcceleration ? state.Acceleration
          : Math.Max(0, metric == BreadthStrengtheningCount ? state.Run : -state.Run);
        output[metric] = new FeatureValueSnapshot
        {
          Value = result, IsValid = result.HasValue, InvalidReason = result.HasValue ? "" : reason,
          CalculatedAtUtc = source.CalculatedAtUtc, SourceDataTimestampUtc = source.SourceDataTimestampUtc,
          IsStale = source.IsStale, SampleCount = source.SampleCount,
          EligibleSampleCount = source.EligibleSampleCount, CoveragePercent = source.CoveragePercent
        };
      }
    }

    public static string Incompatibility(MarketTrend trend, TimeSpan interval)
    {
      int lookback = trend.BreadthExtremeLookbackMinutes;
      if (interval <= TimeSpan.Zero || interval.Ticks % TimeSpan.TicksPerMinute != 0 ||
          !MarketTrendTimeframe.IsSupportedSource((int)interval.TotalMinutes))
        return "Breadth extremes require a supported candle interval.";
      if (lookback <= 0 || lookback % (int)interval.TotalMinutes != 0)
        return "BreadthExtremeLookbackMinutes (" + lookback + ") must be a positive multiple of the " +
          (int)interval.TotalMinutes + "m candle interval.";
      return null;
    }

    private readonly record struct Point(long Close, double Level);
    internal sealed record Event(long Close, bool Conflict, double? Level = null);
    private sealed record Series(string Identity, List<Point> Points, Event High, Event Low, List<Point> Pending = null,
      List<Point> OldestWindow = null);

    internal sealed record Reading(Event High, Event Low, string Error, string Search = null)
    {
      public static Reading Unknown(string reason) => new Reading(null, null, reason);

      public FeatureValueSnapshot Feature(string metric, FeatureValueSnapshot breadth)
      {
        Event latest = (High?.Close ?? 0) > (Low?.Close ?? 0) ? High : Low;
        Event selected = metric switch
        {
          BreadthHighAgeMinutes or BreadthDistanceFromHigh or VolumeConcentrationHighAgeMinutes or VolumeConcentrationDistanceFromHigh or TopNVolumeShareHighAgeMinutes or TopNVolumeShareDistanceFromHigh => High,
          BreadthLowAgeMinutes or BreadthDistanceFromLow or VolumeConcentrationLowAgeMinutes or VolumeConcentrationDistanceFromLow or TopNVolumeShareLowAgeMinutes or TopNVolumeShareDistanceFromLow => Low,
          _ => latest
        };
        string reason = Error;
        double? value = null;
        if (reason == null)
        {
          if (selected?.Conflict == true)
            reason = "Repeated calculations disagree on the breadth event at " +
              DateTimeOffset.FromUnixTimeMilliseconds(selected.Close).ToString("O") + ".";
          else if (metric == BreadthExtremeDirection)
            value = latest == null ? 0 : latest == High ? 1 : -1;
          else if (selected == null)
          {
            string kind = metric.Contains("High", StringComparison.Ordinal) ? "high"
              : metric.Contains("Low", StringComparison.Ordinal) ? "low" : "extreme";
            reason = "No strict " + (PeriodSource(metric) ?? "breadth") + " " + kind + " " + Search;
          }
          else if (metric.Contains("DistanceFrom", StringComparison.Ordinal))
          {
            if (!selected.Level.HasValue) reason = "Event predates saved levels. Await a new strict event.";
            else value = breadth.Value - selected.Level;
          }
          else
            value = (breadth.SourceDataTimestampUtc.Value.ToUnixTimeMilliseconds() - selected.Close) / 60000L;
        }
        return new FeatureValueSnapshot
        {
          Value = value, IsValid = value.HasValue, InvalidReason = reason ?? "",
          CalculatedAtUtc = breadth.CalculatedAtUtc, SourceDataTimestampUtc = breadth.SourceDataTimestampUtc,
          IsStale = breadth.IsStale, SampleCount = breadth.SampleCount,
          EligibleSampleCount = breadth.EligibleSampleCount, CoveragePercent = breadth.CoveragePercent
        };
      }
    }

    private static string Digest(string value) =>
      Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal Reading Observe(MarketTrend trend, string exchange, string quote, TimeSpan interval,
      DateTimeOffset endpoint, FeatureValueSnapshot breadth, string source = null, string members = "",
      ClosedMetricReplay replay = null)
    {
      string incompatible = source == null ? Incompatibility(trend, interval) : PeriodError(trend);
      if (incompatible != null) return Reading.Unknown(incompatible);
      if (!breadth.IsValid || breadth.IsStale || breadth.Value is not double value ||
        !double.IsFinite(value) || value < 0 || value > 100 || breadth.SourceDataTimestampUtc != endpoint)
        return Reading.Unknown("No valid " + (source ?? "breadth") + " at the closed candle endpoint. " + breadth.InvalidReason);

      int minutes = source == null ? (int)interval.TotalMinutes : trend.TrendMinutes;
      long step = minutes * 60000L;
      long close = endpoint.ToUnixTimeMilliseconds();
      int required = trend.BreadthExtremeLookbackMinutes / minutes + 1;
      string name = (trend.Name ?? "").ToUpperInvariant();
      if (source != null)
        name += "/" + source + "/" + interval.Ticks;
      string identity = Digest(JsonSerializer.Serialize(new
      {
        Version = 2, name, exchange, quote, minutes, trend.TrendMinutes, trend.BreadthExtremeLookbackMinutes,
        trend.TrendCurrency, trend.MaxMarkets, trend.AllowedMarkets, trend.IgnoredMarkets, populationPolicy
      }));

      // Rotate storage by settings, not by transient ticker membership.
      string key = source == TopNVolumeShare ? Digest(identity + "/" + trend.TopNVolumeCount) : identity;
      if (source != null)
        identity = Digest(identity + "/" + members + "/" + (source == TopNVolumeShare ? trend.TopNVolumeCount : 0));
      try
      {
        Directory.CreateDirectory(directory);
        string legacy = Path.Combine(directory, Digest(name) + "-" + minutes + "m.json");
        string path = Path.Combine(directory, key + "-" + minutes + "m.json");
        using var guard = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Series series = Load(File.Exists(path) ? path : legacy, identity, required, step, out bool damaged);
        var points = series.Points;
        if (points.Count > 0 && close < (series.Pending?.LastOrDefault().Close ?? points[^1].Close))
          return Reading.Unknown("An older close cannot replace newer breadth history.");

        void Advance(Point point)
        {
          if (points.Count == required)
          {
            // Preserve the earliest complete comparison until both event times are
            // known. A later repair can then continue backwards without replaying
            // or overwriting any of the original observations.
            if (replay != null && series.OldestWindow == null && (series.High == null || series.Low == null))
              series = series with { OldestWindow = points.ToList() };
            points.RemoveAt(0);
          }
          points.Add(point);
          if (points.Count != required) return;
          int direction = Classify(points, point.Level);
          var evt = new Event(point.Close, false, point.Level);
          if (direction > 0) series = series with { High = evt };
          if (direction < 0) series = series with { Low = evt };
        }

        Reading Warming(int count)
        {
          replay?.RequestHistory(source == null ? BreadthExtremeDirection : VolumeConcentrationHighAgeMinutes);
          return Reading.Unknown((damaged ? "Invalid history discarded. " : "") +
            "Consecutive closed " + minutes + "m " + (source ?? "breadth") + " readings: " + count + "/" + required + ".");
        }

        // Fill the first comparison. A complete baseline alone says nothing
        // about earlier events, which are searched independently below.
        bool dirty = false;
        if (points.Count < required && replay != null)
        {
          var prefix = new Stack<Point>();
          long first = points.Count == 0 ? close : points[0].Close;
          int needed = required - Math.Max(1, points.Count);
          for (long at = first - step; prefix.Count < needed && replay.Read(at, source) is double level; at -= step)
            prefix.Push(new Point(at, level));
          if (prefix.Count > 0)
          {
            var saved = points.ToArray();
            points.Clear();
            foreach (var point in prefix) Advance(point);
            foreach (var point in saved) Advance(point);
            dirty = true;
          }
        }

        if (points.Count > 0 && close - points[^1].Close > step)
        {
          // Keep both sides of an unresolved hole. A later raid can supply the
          // missing candles, even when the current close has not changed.
          var pending = series.Pending ?? new List<Point>();
          var known = pending.ToDictionary(p => p.Close, p => p.Level);
          var bridge = new Stack<Point>();
          long at = close - step;
          while (at > points[^1].Close)
          {
            double? level = known.TryGetValue(at, out double saved) ? saved : replay?.Read(at, source);
            if (!level.HasValue) break;
            bridge.Push(new Point(at, level.Value));
            at -= step;
          }
          if (at != points[^1].Close)
          {
            if (bridge.Count + 1 < required)
            {
              foreach (var point in bridge) known.TryAdd(point.Close, point.Level);
              known.TryAdd(close, value);
              pending = known.OrderBy(pair => pair.Key).TakeLast(required)
                .Select(pair => new Point(pair.Key, pair.Value)).ToList();
              Save(path, series with { Pending = pending });
              return Warming(bridge.Count + 1);
            }
            // An independent complete suffix is usable, but an unobserved
            // interval may have invalidated either earlier event.
            points.Clear();
            series = series with { High = null, Low = null, OldestWindow = null };
          }
          series = series with { Pending = null };
          foreach (var point in bridge) Advance(point);
          if (known.TryGetValue(close, out double original)) Advance(new Point(close, original));
          dirty = true;
        }

        if (points.Count > 0 && close == points[^1].Close)
        {
          if (points.Count == required && value != points[^1].Level)
          {
            // Preserve the first level. Only the side whose classification
            // changed is uncertain until a subsequent confirmed event of that side.
            int first = Classify(points, points[^1].Level);
            int repeated = Classify(points, value);
            if (first != repeated)
            {
              var conflict = new Event(close, true);
              if (first == 1 || repeated == 1) series = series with { High = conflict };
              if (first == -1 || repeated == -1) series = series with { Low = conflict };
              dirty = true;
            }
          }
        }
        else
        {
          Advance(new Point(close, value));
          dirty = true;
        }
        string search = "since the first complete comparison. Historical turnover ranks are required.";
        if (points.Count == required && replay != null && (series.High == null || series.Low == null))
        {
          // Also runs on a duplicate close, including the first raid after an
          // upgrade from a full, eventless series. Searching newest first makes
          // the first strict crossing on each side the only one we need.
          bool firstSearch = series.OldestWindow == null;
          var window = series.OldestWindow ?? points.ToList();
          int scanned = 0;
          while (series.High == null || series.Low == null)
          {
            long before = window[0].Close - step;
            if (replay.Read(before, source) is not double older)
            {
              if (replay.AtCacheBoundary)
                replay.RequestHistory(source == null ? BreadthExtremeDirection : VolumeConcentrationHighAgeMinutes,
                  includeEventSearch: true);
              break;
            }
            window.RemoveAt(window.Count - 1);
            window.Insert(0, new Point(before, older));
            var candidate = window[^1];
            int direction = Classify(window, candidate.Level);
            if (direction > 0 && series.High == null)
              series = series with { High = new Event(candidate.Close, false, candidate.Level) };
            if (direction < 0 && series.Low == null)
              series = series with { Low = new Event(candidate.Close, false, candidate.Level) };
            scanned++;
          }
          long comparisons = (close - window[^1].Close) / step + 1;
          search = "in " + comparisons + " complete comparisons against the preceding " +
            trend.BreadthExtremeLookbackMinutes + " minutes. " + replay.StopReason;
          if (firstSearch || scanned > 0)
          {
            series = series with { OldestWindow = window };
            dirty = true;
            string Age(Event e) => e == null ? "unavailable" : e.Conflict ? "disputed" : (close - e.Close) / 60000 + "m";
            report?.Invoke("Metric history " + trend.Name + "/" + (source ?? "Breadth") +
              " checked " + scanned + " earlier comparisons from cached candles, high age=" + Age(series.High) +
              ", low age=" + Age(series.Low) + ". " + replay.StopReason);
          }
        }
        if (series.High != null && series.Low != null && series.OldestWindow != null)
        {
          series = series with { OldestWindow = null };
          dirty = true;
        }
        if (dirty) Save(path, series);
        if (points.Count < required) return Warming(points.Count);
        return new Reading(series.High, series.Low, null, search);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
      {
        return Reading.Unknown("Breadth history unavailable: " + error.Message);
      }
    }

    // The final slot is the current close. Ties with any preceding level do not qualify.
    private static int Classify(List<Point> points, double value)
    {
      bool high = true, low = true;
      for (int i = points.Count - 2; i >= 0 && (high || low); i--)
      {
        high &= value > points[i].Level;
        low &= value < points[i].Level;
      }
      return high ? 1 : low ? -1 : 0;
    }

    private static Series Load(string path, string identity, int limit, long step, out bool damaged)
    {
      damaged = false;
      Series Empty() => new Series(identity, new List<Point>(), null, null);
      bool Aligned(long at) => at > 0 && at % step == step - 1;
      try
      {
        using var stream = File.OpenRead(path);
        // Scale the size guard with the configured history, including week-long windows.
        if (stream.Length <= 1024L + 288L * limit)
        {
          Series series = JsonSerializer.Deserialize<Series>(stream, ReadOptions);
          if (series?.Identity != identity) return Empty();
          var points = series.Points;
          bool ValidEvent(Event e) => e == null || (points.Count == limit &&
            Aligned(e.Close) && e.Close <= points[^1].Close);
          bool ValidPending(List<Point> pending) => pending == null ||
            (pending.Count > 0 && pending.Count <= limit && pending[0].Close > points[^1].Close + step &&
              pending.All(p => Aligned(p.Close) && double.IsFinite(p.Level) && p.Level >= 0 && p.Level <= 100) &&
              pending.Zip(pending.Skip(1), (a, b) => b.Close > a.Close).All(increasing => increasing));
          bool ValidWindow(List<Point> window) => window == null ||
            (points.Count == limit && window.Count == limit && window[^1].Close <= points[^1].Close &&
              window.All(p => Aligned(p.Close) && double.IsFinite(p.Level) && p.Level >= 0 && p.Level <= 100) &&
              window.Zip(window.Skip(1), (a, b) => b.Close - a.Close).All(diff => diff == step));
          if (points != null && points.Count > 0 && points.Count <= limit && ValidPending(series.Pending) &&
            ValidWindow(series.OldestWindow) &&
            points.All(p => Aligned(p.Close) && double.IsFinite(p.Level) && p.Level >= 0 && p.Level <= 100) &&
            points.Zip(points.Skip(1), (a, b) => b.Close - a.Close).All(diff => diff == step) &&
            ValidEvent(series.High) && ValidEvent(series.Low))
            return series;
        }
        damaged = true;
      }
      catch (FileNotFoundException) { }
      catch (JsonException) { damaged = true; }
      return Empty();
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
