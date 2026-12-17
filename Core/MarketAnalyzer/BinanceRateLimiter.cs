using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.Helper;

namespace Core.MarketAnalyzer
{
  /// <summary>
  /// Production uses per-host reservations shared by PTMagic processes using the same local directory.
  /// Futures settled-funding quota is separate from the one-minute
  /// request-weight quota. Clock injection permits offline tests.
  /// </summary>
  public sealed class BinanceRateLimitTracker
  {
    private const double SoftLimitRatio = 0.80;
    private const int FuturesWeightPerMinute = 2400;
    private const int SpotWeightPerMinute = 6000;
    // Conservative mixed traffic policy: share a single allowance across
    // fundingInfo, small history pages (500/5m) and large pages (100/5m).
    private const int FundingUnitsPerFiveMinutes = 500;
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, HostState> _states =
      new ConcurrentDictionary<string, HostState>(StringComparer.OrdinalIgnoreCase);

    private readonly string directory;
    private readonly Func<DateTimeOffset> clock;

    // No directory gives deterministic, isolated state for tests and simulations.
    public BinanceRateLimitTracker(string sharedDirectory = null, Func<DateTimeOffset> utcNow = null)
    {
      directory = sharedDirectory == null ? null : Path.GetFullPath(sharedDirectory);
      clock = utcNow;
    }

    private sealed class HostState
    {
      [JsonRequired] public int UsedWeight { get; set; }
      [JsonRequired] public int WeightLimit { get; set; }
      [JsonRequired] public DateTimeOffset WindowResetUtc { get; set; }
      [JsonRequired] public DateTimeOffset CooldownUntilUtc { get; set; }
      [JsonRequired] public Queue<DateTimeOffset> FundingUnits { get; set; } = new();
      [JsonRequired] public Dictionary<Guid, Pending> InFlight { get; set; } = new();
    }

    private sealed record Pending(int Weight, DateTimeOffset Expires);

    private static FileStream Acquire(string file)
    {
      long started = Environment.TickCount64;
      while (true)
      {
        try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) when (Environment.TickCount64 - started < 2000) { Thread.Sleep(5); }
      }
    }

    // Separate lock file: replacing the JSON cannot release another process's lock.
    // No network I/O or quota waits occur while holding it. An inaccessible or
    // corrupt store must never grant a new private allowance.
    private TimeSpan Access(Uri uri, DateTimeOffset supplied, bool write,
      Func<HostState, DateTimeOffset, int, TimeSpan> action)
    {
      if (!TryGetLimit(uri, out int limit)) return TimeSpan.Zero;
      var local = _states.GetOrAdd(uri.Host, _ => new HostState());
      lock (local)
      {
        string path = null;
        if (directory != null)
        {
          Directory.CreateDirectory(directory);
          path = Path.Combine(directory, uri.Host.ToLowerInvariant() + ".json");
        }
        using var guard = path == null ? null : Acquire(path + ".lock");
        HostState state = local;
        if (path != null)
        {
          try
          {
            state = JsonSerializer.Deserialize<HostState>(File.ReadAllBytes(path));
            if (state == null || state.UsedWeight < 0 || state.WeightLimit < 0 ||
              state.FundingUnits == null || state.InFlight == null || state.FundingUnits.Count > FundingUnitsPerFiveMinutes)
              throw new InvalidDataException("Invalid Binance quota state.");
          }
          catch (FileNotFoundException) { state = new HostState(); }
          catch (JsonException ex) { throw new InvalidDataException("Invalid Binance quota state at " + path, ex); }
        }

        DateTimeOffset now = (clock?.Invoke() ?? supplied).ToUniversalTime();
        RefreshWindows(state, now);
        var delay = action(state, now, state.WeightLimit > 0 ? Math.Min(limit, state.WeightLimit) : limit);
        if (path != null && write && delay == TimeSpan.Zero)
        {
          string pending = path + ".tmp";
          File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(state));
          File.Move(pending, path, overwrite: true);
        }
        return delay;
      }
    }

    public void ObserveWeightLimit(Uri uri, int perMinute, DateTimeOffset nowUtc)
    {
      if (perMinute <= 0) return;
      Access(uri, nowUtc, true, (state, now, limit) =>
      {
        state.WeightLimit = perMinute;
        return TimeSpan.Zero;
      });
    }

    public TimeSpan EstimateDelay(Uri requestUri, DateTimeOffset nowUtc) =>
      Access(requestUri, nowUtc, false, (state, now, limit) => RequiredDelay(state, requestUri, limit, now));

    public TimeSpan ReserveOrDelay(Uri requestUri, DateTimeOffset nowUtc, Guid requestId = default) =>
      Access(requestUri, nowUtc, true, (state, now, limit) =>
      {
        TimeSpan delay = RequiredDelay(state, requestUri, limit, now);
        if (delay > TimeSpan.Zero) return delay;
        int weight = EstimatedWeight(requestUri);
        state.UsedWeight += weight;
        // The HTTP client times out in 30 seconds. Interrupted attempts keep
        // their reserved weight and cannot leave an unbounded in-flight entry.
        if (requestId != Guid.Empty && weight > 0)
          state.InFlight.Add(requestId, new Pending(weight, now.AddSeconds(31)));
        for (int units = FundingCost(requestUri); units > 0; units--)
          state.FundingUnits.Enqueue(now);
        return TimeSpan.Zero;
      });

    public void ObserveResponse(Uri requestUri, HttpResponseMessage response, DateTimeOffset nowUtc,
      Guid requestId = default)
    {
      if (response == null) return;
      Access(requestUri, nowUtc, true, (state, now, limit) =>
      {
        state.InFlight.Remove(requestId);
        if (TryGetUsedWeight(response, out int used))
        {
          long upper = (long)used + state.InFlight.Values.Sum(item => item.Weight);
          state.UsedWeight = Math.Max(state.UsedWeight, (int)Math.Min(int.MaxValue, upper));
        }
        int status = (int)response.StatusCode;
        if (status == 429 || status == 418)
        {
          TimeSpan backoff = GetRetryAfter(response, now, status == 418
            ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(1));
          DateTimeOffset until = now + backoff;
          if (until > state.CooldownUntilUtc) state.CooldownUntilUtc = until;
        }
        return TimeSpan.Zero;
      });
    }

    private static void RefreshWindows(HostState state, DateTimeOffset now)
    {
      foreach (var id in state.InFlight.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
        state.InFlight.Remove(id);
      if (now >= state.WindowResetUtc)
      {
        state.UsedWeight = state.InFlight.Values.Sum(item => item.Weight);
        state.WindowResetUtc = NextMinuteBoundary(now);
      }
      if (state.CooldownUntilUtc <= now)
        state.CooldownUntilUtc = DateTimeOffset.MinValue;

      while (state.FundingUnits.Count > 0 &&
        state.FundingUnits.Peek() + FiveMinutes <= now)
        state.FundingUnits.Dequeue();
    }

    private static TimeSpan RequiredDelay(HostState state, Uri requestUri, int limit, DateTimeOffset now)
    {
      DateTimeOffset until = state.CooldownUntilUtc;
      int safeWeight = (int)Math.Floor(limit * SoftLimitRatio);
      int weight = EstimatedWeight(requestUri);
      if ((state.UsedWeight >= safeWeight || state.UsedWeight + weight > safeWeight)
        && state.WindowResetUtc > until)
        until = state.WindowResetUtc;

      int cost = FundingCost(requestUri);
      int release = state.FundingUnits.Count + cost - (int)Math.Floor(FundingUnitsPerFiveMinutes * SoftLimitRatio);
      if (cost > 0 && release > 0)
      {
        DateTimeOffset opening = state.FundingUnits.ElementAt(release - 1) + FiveMinutes + TimeSpan.FromMilliseconds(100);
        if (opening > until) until = opening;
      }
      return until > now ? until - now : TimeSpan.Zero;
    }

    internal static bool IsFuturesFunding(Uri uri) =>
      uri.Host.Equals("fapi.binance.com", StringComparison.OrdinalIgnoreCase) &&
      (uri.AbsolutePath.Equals("/fapi/v1/fundingRate", StringComparison.OrdinalIgnoreCase) ||
       uri.AbsolutePath.Equals("/fapi/v1/fundingInfo", StringComparison.OrdinalIgnoreCase));

    private static int FundingCost(Uri uri) =>
      !IsFuturesFunding(uri) ? 0 : IsLargeFunding(uri) ? 5 : 1;

    internal static bool IsLargeFunding(Uri uri) =>
      IsFuturesFunding(uri) && uri.AbsolutePath.EndsWith("/fundingRate", StringComparison.OrdinalIgnoreCase)
      && QueryInt(uri, "limit", 100) > 200;

    internal static int EstimatedWeight(Uri uri)
    {
      if (IsFuturesFunding(uri)) return 0;
      if (uri.Host.Equals("fapi.binance.com", StringComparison.OrdinalIgnoreCase))
      {
        if (uri.AbsolutePath.Equals("/fapi/v1/klines", StringComparison.OrdinalIgnoreCase))
        {
          int pageSize = QueryInt(uri, "limit", 500);
          return pageSize < 100 ? 1 : pageSize < 500 ? 2 : pageSize <= 1000 ? 5 : 10;
        }
        if (uri.AbsolutePath.Equals("/fapi/v1/ticker/24hr", StringComparison.OrdinalIgnoreCase))
          return HasQuery(uri, "symbol") ? 1 : 40;
      }
      // Conservative fallback for other shared Binance transport requests.
      return 1;
    }

    private static bool HasQuery(Uri uri, string name) =>
      uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Any(part => part.Split('=')[0].Equals(name, StringComparison.OrdinalIgnoreCase));

    private static int QueryInt(Uri uri, string name, int fallback)
    {
      foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
      {
        string[] pieces = part.Split('=', 2);
        if (pieces.Length == 2 && pieces[0].Equals(name, StringComparison.OrdinalIgnoreCase) &&
          int.TryParse(pieces[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
          return number;
      }
      return fallback;
    }

    internal static bool TryGetUsedWeight(HttpResponseMessage response, out int usedWeight)
    {
      usedWeight = 0;
      return response.Headers.TryGetValues("X-MBX-USED-WEIGHT-1M", out var values) &&
        int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out usedWeight) &&
        usedWeight >= 0;
    }

    private static TimeSpan GetRetryAfter(HttpResponseMessage response,
      DateTimeOffset now, TimeSpan fallback)
    {
      TimeSpan? duration = response.Headers.RetryAfter?.Delta;
      if (!duration.HasValue && response.Headers.RetryAfter?.Date != null)
        duration = response.Headers.RetryAfter.Date.Value - now;
      return duration.HasValue && duration.Value > TimeSpan.Zero ? duration.Value : fallback;
    }

    private static DateTimeOffset NextMinuteBoundary(DateTimeOffset now)
    {
      DateTimeOffset utc = now.ToUniversalTime();
      return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0,
        TimeSpan.Zero).AddMinutes(1).AddSeconds(1);
    }

    internal static bool TryGetLimit(Uri requestUri, out int requestWeightLimit)
    {
      requestWeightLimit = 0;
      if (requestUri == null) return false;
      if (requestUri.Host.Equals("fapi.binance.com", StringComparison.OrdinalIgnoreCase))
        requestWeightLimit = FuturesWeightPerMinute;
      else if (requestUri.Host.Equals("api.binance.com", StringComparison.OrdinalIgnoreCase) ||
               requestUri.Host.Equals("api.binance.us", StringComparison.OrdinalIgnoreCase))
        requestWeightLimit = SpotWeightPerMinute;
      return requestWeightLimit > 0;
    }
  }

  internal static class BinanceRateLimiter
  {
    private static readonly Lazy<BinanceRateLimitTracker> Shared = new(() =>
    {
      string folder = Environment.GetEnvironmentVariable("PTMAGIC_BINANCE_STATE_DIR");
      if (String.IsNullOrWhiteSpace(folder))
      {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
          Environment.SpecialFolderOption.Create);
        if (String.IsNullOrEmpty(root))
          throw new IOException("Set PTMAGIC_BINANCE_STATE_DIR to a shared local directory.");
        folder = Path.Combine(root, "PTMagic", "BinanceLimits");
      }
      if (!Path.IsPathFullyQualified(folder))
        throw new IOException("PTMAGIC_BINANCE_STATE_DIR must be an absolute local path.");
      return new BinanceRateLimitTracker(folder, () => DateTimeOffset.UtcNow);
    });

    private static BinanceRateLimitTracker Tracker => Shared.Value;

    internal static void ObserveMinuteLimit(Uri uri, int limit) =>
      Tracker.ObserveWeightLimit(uri, limit, DateTimeOffset.UtcNow);

    public static TimeSpan EstimatedDelay(Uri requestUri) =>
      Tracker.EstimateDelay(requestUri, DateTimeOffset.UtcNow);

    public static void WaitIfNeeded(Uri requestUri, LogHelper log, Guid requestId)
    {
      if (!BinanceRateLimitTracker.TryGetLimit(requestUri, out _)) return;
      while (true)
      {
        TimeSpan delay = Tracker.ReserveOrDelay(requestUri, DateTimeOffset.UtcNow, requestId);
        if (delay <= TimeSpan.Zero) return;
        log.DoLogWarn("Binance rate limiter pausing requests to " + requestUri.Host +
          " for " + delay.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " seconds.");
        long started = Environment.TickCount64;
        try { Thread.Sleep(delay); }
        finally { BinanceRaidUsage.Current?.Waited(Environment.TickCount64 - started); }
      }
    }

    public static async Task WaitIfNeededAsync(Uri requestUri, LogHelper log, CancellationToken cancellationToken, Guid requestId)
    {
      if (!BinanceRateLimitTracker.TryGetLimit(requestUri, out _)) return;
      while (true)
      {
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan delay = Tracker.ReserveOrDelay(requestUri, DateTimeOffset.UtcNow, requestId);
        if (delay <= TimeSpan.Zero) return;
        log.DoLogWarn("Binance rate limiter pausing requests to " + requestUri.Host +
          " for " + delay.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " seconds.");
        long started = Environment.TickCount64;
        try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
        finally { BinanceRaidUsage.Current?.Waited(Environment.TickCount64 - started); }
      }
    }

    public static void ObserveResponse(Uri requestUri, HttpResponseMessage response, Guid requestId)
    {
      if (BinanceRateLimitTracker.TryGetLimit(requestUri, out _))
        Tracker.ObserveResponse(requestUri, response, DateTimeOffset.UtcNow, requestId);
    }
  }
}
