using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Core.MarketAnalyzer.MarketData
{
  // The end boundary is exclusive. Never pass the preceding candle's final
  // millisecond to the analyzer as its observation timestamp.
  public static class CandleRaidSchedule
  {
    public static bool Aligned(string exchange, int raidMinutes, int candleMinutes) =>
      String.Equals(exchange, "BinanceFutures", StringComparison.OrdinalIgnoreCase) &&
      raidMinutes == candleMinutes && MarketTrendTimeframe.IsSupportedSource(candleMinutes);

    public static TimeSpan Offset(string instance, string directory)
    {
      byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(instance + "\n" + directory));
      // Stagger local installations reproducibly without increasing the raid frequency.
      return TimeSpan.FromMilliseconds(2000 + BinaryPrimitives.ReadUInt32LittleEndian(digest) % 13000);
    }

    public static DateTimeOffset Boundary(DateTimeOffset at, int minutes)
    {
      long width = checked(minutes * 60000L);
      if (width <= 0) throw new ArgumentOutOfRangeException(nameof(minutes));
      long ms = at.ToUnixTimeMilliseconds();
      return DateTimeOffset.FromUnixTimeMilliseconds(ms - ms % width);
    }

    // Startup already triggers an immediate raid. Schedule only future closes.
    public static DateTimeOffset Next(DateTimeOffset now, int minutes, TimeSpan offset) =>
      Boundary(now, minutes).AddMinutes(minutes).Add(offset);

    public static bool AlreadyObserved(DateTimeOffset? pin, DateTimeOffset due, int minutes) =>
      pin.HasValue && pin.Value >= Boundary(due, minutes);
  }
}
