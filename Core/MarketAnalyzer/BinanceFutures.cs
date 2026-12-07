using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

namespace Core.MarketAnalyzer
{
  public class BinanceFutures : BaseAnalyzer
  {
    private const string ExchangeName = "BinanceFutures";
    private const string ApiBase = "https://fapi.binance.com/fapi/v1";

    // Preserve legacy historical reconstruction when a non-normalized trend
    // may still depend on it. No configured trends is also conservative.
    internal static bool ShouldSkipLegacyHistoricalRebuild(PTMagicConfiguration configuration)
    {
      var trends = configuration?.AnalyzerSettings?.MarketAnalyzer?.MarketTrends;
      if (trends == null || trends.Count == 0) return false;
      return trends.Any(trend => trend != null &&
          String.Equals(trend.Platform, "Exchange", StringComparison.OrdinalIgnoreCase)) &&
        trends.All(trend => trend == null ||
          String.Equals(trend.Platform, "Exchange", StringComparison.OrdinalIgnoreCase));
    }

    public static Task<double> GetMainCurrencyPriceAsync(string mainMarket, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceAnalyzerCommon.GetMainCurrencyPriceAsync(ExchangeName, ApiBase, mainMarket, log, false, cancellationToken);
    }

    public static async Task<List<string>> GetMarketDataAsync(string mainMarket, ConcurrentDictionary<string, MarketInfo> marketInfos, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default, List<string> compiledPairsLines = null)
    {
      mainMarket = BinanceAnalyzerCommon.NormalizeMainMarket(mainMarket);
      var marketMetadataClock = System.Diagnostics.Stopwatch.StartNew();
      await BinanceFuturesMarketUniverse.RefreshAsync(ApiBase, log, cancellationToken).ConfigureAwait(false);
      // Resolve the same compiled-PAIRS underlying-type policy that the
      // analyzer uses, before any per-symbol historical work is started.
      // The final normalized universe is frozen after market collection.
      BinanceFuturesMarketUniverse.ConfigureProfitTrailerAllowedUnderlyingTypes(
        compiledPairsLines, systemConfiguration, log, finalizeAnalyticsUniverse: false);

      bool skipLegacy = ShouldSkipLegacyHistoricalRebuild(systemConfiguration);
      List<string> markets = await BinanceAnalyzerCommon.GetMarketDataAsync(ExchangeName,
        ApiBase, mainMarket, marketInfos, systemConfiguration, log, false, true, true,
        false, cancellationToken,
        symbol => BinanceFuturesMarketUniverse.IsMarketIncluded(symbol, systemConfiguration),
        skipLegacyHistoricalRebuild: skipLegacy).ConfigureAwait(false);
      log.DoLogInfo("RAID TIMING - Futures universe/market metadata: " +
        marketMetadataClock.Elapsed.TotalSeconds.ToString("0.###",
          System.Globalization.CultureInfo.InvariantCulture) + "s.");

      bool hasConfiguredAnalytics = false;
      IEnumerable<MarketTrend> configuredTrends = systemConfiguration?.AnalyzerSettings?.MarketAnalyzer?.MarketTrends
        ?? Enumerable.Empty<MarketTrend>();
      foreach (MarketTrend marketTrend in configuredTrends.Where(trend =>
        trend != null
        && String.Equals(trend.Platform, "Exchange", StringComparison.OrdinalIgnoreCase)))
      {
        IReadOnlyCollection<string> enabledMetrics = MarketTrendMetrics.ParseEnabled(marketTrend);
        string[] unknownMetrics = enabledMetrics.Where(metric => !MarketTrendMetrics.IsKnown(metric)).ToArray();
        if (unknownMetrics.Length > 0)
        {
          log.DoLogError(
            "BinanceFutures analytics - MarketTrend '" + marketTrend.Name + "' contains unknown Metrics: " +
            String.Join(", ", unknownMetrics) + ".");
        }

        if (enabledMetrics.Any(MarketTrendMetrics.IsKnown))
        {
          hasConfiguredAnalytics = true;
        }
      }

      if (markets == null)
      {
        MarketTrendAnalyticsMonitorExporter.ClearSnapshot(log);
        return null;
      }

      if (!hasConfiguredAnalytics)
      {
        BinanceFuturesAnalyticsRuntime.DataService.Store.Clear();
        MarketTrendAnalyticsMonitorExporter.ClearSnapshot(log);
        return markets;
      }

      // Blank Metrics defaults to normalized PriceTrend, so eligible Exchange
      // MarketTrends always require normalized candle observation data.
      // Evaluate after the Phase 0 exact population has been frozen.
      await BinanceFuturesAnalyticsRuntime.RefreshObservationDataAsync(markets, mainMarket, systemConfiguration, log, cancellationToken).ConfigureAwait(false);

      return markets;
    }

    public static Task<List<MarketCandle>> GetOneMinuteMarketCandlesAsync(string marketName, int candlesNeeded, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceKlineClient.GetOneMinuteCandlesAsync(ExchangeName, ApiBase, marketName, candlesNeeded, log, cancellationToken);
    }

    internal static Task<List<MarketCandle>> GetNormalizedMarketCandlesAsync(
      string marketName, TimeSpan interval, int candlesNeeded, LogHelper log,
      CancellationToken cancellationToken, DateTimeOffset? asOfUtc)
    {
      return BinanceKlineClient.GetNormalizedCandlesAsync(ExchangeName, ApiBase, marketName, interval,
        candlesNeeded, log, cancellationToken, asOfUtc);
    }

    public static Task<List<MarketCandle>> GetFiveMinuteMarketCandlesAsync(string marketName, int candlesNeeded, LogHelper log, CancellationToken cancellationToken = default)
    {
      return GetFiveMinuteMarketCandlesAsync(marketName, candlesNeeded, log, cancellationToken, null);
    }

    public static Task<List<MarketCandle>> GetFiveMinuteMarketCandlesAsync(string marketName, int candlesNeeded, LogHelper log, CancellationToken cancellationToken, DateTimeOffset? asOfUtc)
    {
      return BinanceKlineClient.GetFiveMinuteCandlesAsync(ExchangeName, ApiBase, marketName, candlesNeeded, log, cancellationToken, asOfUtc);
    }

    public static Task CheckFirstSeenDatesAsync(Dictionary<string, Market> markets, ConcurrentDictionary<string, MarketInfo> marketInfos, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceAnalyzerCommon.CheckFirstSeenDatesAsync(ExchangeName, ApiBase, markets, marketInfos, systemConfiguration, log, cancellationToken);
    }

    public static Task<DateTime> GetFirstSeenDateAsync(string marketName, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceAnalyzerCommon.GetFirstSeenDateAsync(ExchangeName, ApiBase, marketName, log, cancellationToken);
    }

    public static Task<List<MarketTick>> GetMarketTicksAsync(string marketName, int ticksNeeded, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceAnalyzerCommon.GetMarketTicksAsync(ExchangeName, ApiBase, marketName, ticksNeeded, log, false, cancellationToken);
    }

    public static Task CheckForMarketDataRecreationAsync(string mainMarket, Dictionary<string, Market> markets, PTMagicConfiguration systemConfiguration, LogHelper log, CancellationToken cancellationToken = default)
    {
      return BinanceAnalyzerCommon.CheckForMarketDataRecreationAsync(ExchangeName, ApiBase, mainMarket, markets, systemConfiguration, log, false, false, cancellationToken);
    }
  }
}
