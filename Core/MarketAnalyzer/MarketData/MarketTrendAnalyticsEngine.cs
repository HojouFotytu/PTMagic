using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;

namespace Core.MarketAnalyzer.MarketData
{
  /// <summary>
  /// Calculates the normalized analytics explicitly requested by one configured MarketTrend.
  /// TrendMinutes supplies the return horizon. The caller supplies the exact global
  /// and asset universes selected by PTMagic's existing MarketTrend pipeline.
  /// </summary>
  public static partial class MarketTrendAnalyticsEngine
  {
    public static MarketTrendAnalysisSnapshot Calculate(
      MarketTrend marketTrend,
      IEnumerable<string> globalSymbols,
      IEnumerable<string> assetSymbols,
      MarketDataStore store,
      TimeSpan interval,
      DateTimeOffset calculatedAtUtc,
      IReadOnlyCollection<string> selectedMetrics = null,
      string benchmarkSymbol = "BTCUSDT",
      int? configuredStoreDataMaxHours = null,
      string exchangeName = "BinanceFutures",
      FuturesFundingDataService fundingData = null,
      IReadOnlyCollection<string> deltaMetrics = null, Func<string, DateTimeOffset?> onboardDate = null,
      BreadthExtremeHistory breadthHistory = null,
      IReadOnlyDictionary<string, int> deltaLookbacks = null)
    {
      if (marketTrend == null)
      {
        throw new ArgumentNullException(nameof(marketTrend));
      }
      if (store == null)
      {
        throw new ArgumentNullException(nameof(store));
      }
      if (interval <= TimeSpan.Zero)
      {
        throw new ArgumentOutOfRangeException(nameof(interval));
      }
      MarketTrendTimeframe.Validate(marketTrend, interval);

      string[] globalUniverse = NormalizeSymbols(globalSymbols);
      string[] assetUniverse = NormalizeSymbols(assetSymbols);
      IReadOnlyCollection<string> enabledMetrics = selectedMetrics ?? MarketTrendMetrics.ParseEnabled(marketTrend);

      bool Requested(string metric) => enabledMetrics.Contains(metric, StringComparer.OrdinalIgnoreCase);
      bool preMoveReturns = NeedsPreMoveRisk(enabledMetrics);
      bool preMoveAsset = Requested(MarketTrendMetrics.ReturnInPriorATR) || Requested(MarketTrendMetrics.RelativeStrengthInPriorATR);
      bool medianReturnInAtr = Requested(MarketTrendMetrics.MedianReturnInATR);
      bool assetReturnInAtr = Requested(MarketTrendMetrics.ReturnInATR);
      bool relativeReturnInAtr = Requested(MarketTrendMetrics.RelativeStrengthInATR);
      bool extreme = enabledMetrics.Any(BreadthExtremeHistory.IsMetric);
      bool rankedBreadth = Requested(MarketTrendMetrics.Top50Breadth) || Requested(MarketTrendMetrics.Top75Breadth)
        || Requested(MarketTrendMetrics.Top100Breadth);
      bool needsMeanPriceTrend = enabledMetrics.Contains(MarketTrendMetrics.PriceTrend, StringComparer.OrdinalIgnoreCase)
        || enabledMetrics.Contains(MarketTrendMetrics.MeanMedianSpread, StringComparer.OrdinalIgnoreCase)
        || enabledMetrics.Contains(MarketTrendMetrics.Dispersion, StringComparer.OrdinalIgnoreCase);
      bool needsMedianPriceTrend = preMoveReturns || medianReturnInAtr || relativeReturnInAtr || enabledMetrics.Contains(MarketTrendMetrics.MedianPriceTrend, StringComparer.OrdinalIgnoreCase)
        || enabledMetrics.Contains(MarketTrendMetrics.MeanMedianSpread, StringComparer.OrdinalIgnoreCase)
        || enabledMetrics.Contains(MarketTrendMetrics.RelativeStrengthMarket, StringComparer.OrdinalIgnoreCase);
      bool motion = enabledMetrics.Any(BreadthExtremeHistory.IsMotion);
      bool needsBreadth = motion || extreme || Requested(MarketTrendMetrics.Breadth);
      bool needsDispersion = enabledMetrics.Contains(MarketTrendMetrics.Dispersion, StringComparer.OrdinalIgnoreCase);
      bool needsConcentration = enabledMetrics.Contains(MarketTrendMetrics.Concentration, StringComparer.OrdinalIgnoreCase);
      bool needsRelativeStrengthMarket = enabledMetrics.Contains(MarketTrendMetrics.RelativeStrengthMarket, StringComparer.OrdinalIgnoreCase);
      bool needsRelativeStrengthBTC = enabledMetrics.Contains(MarketTrendMetrics.RelativeStrengthBTC, StringComparer.OrdinalIgnoreCase);
      bool needsGlobalReturns = needsMeanPriceTrend || needsMedianPriceTrend || needsBreadth || needsConcentration || rankedBreadth;
      bool needsAssetReturns = preMoveAsset || assetReturnInAtr || relativeReturnInAtr || needsRelativeStrengthMarket || needsRelativeStrengthBTC
        || enabledMetrics.Contains(MarketTrendMetrics.PriceTrend, StringComparer.OrdinalIgnoreCase);

      HashSet<string> symbolsToCalculate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      if (needsGlobalReturns)
      {
        symbolsToCalculate.UnionWith(globalUniverse);
      }
      if (needsAssetReturns)
      {
        symbolsToCalculate.UnionWith(assetUniverse);
      }

      // Fiat returns are calculated from the asset/quote and quote/USDT
      // prices at the same closed endpoints. The conversion pair is a data
      // dependency, not an additional market in the global/asset population.
      bool fiat = MarketTrendFiatConversion.IsFiat(marketTrend.TrendCurrency);
      string quote = benchmarkSymbol.StartsWith("BTC", StringComparison.OrdinalIgnoreCase)
        ? benchmarkSymbol.Substring(3) : "USDT";
      string fiatConversionSymbol = fiat ? MarketTrendFiatConversion.ConversionSymbol(quote) : null;
      MarketDataSeriesSnapshot fiatConversion = fiatConversionSymbol == null
        ? null : store.GetSnapshot(fiatConversionSymbol, interval, calculatedAtUtc);

      var inputs = needsRelativeStrengthBTC ? new Dictionary<string, ReturnInputs>(StringComparer.OrdinalIgnoreCase) : null;
      ReturnInputs conversionInputs = null;
      FeatureValueSnapshot conversionReturn = null;
      FeatureValueSnapshot RawReturn(MarketDataSeriesSnapshot series, out ReturnInputs evidence)
      {
        var value = CalculateReturn(series, marketTrend.TrendMinutes, calculatedAtUtc, out var end, out var start);
        bool usable = IsUsable(value);
        evidence = new ReturnInputs(series.Symbol, end?.CloseTimeUtc, end?.Close, start?.CloseTimeUtc, start?.Close,
          usable ? value.Value : null, value.IsStale, usable ? null : value.InvalidReason,
          end == null ? series.LatestClosedCloseTimeUtc : null);
        return value;
      }

      FeatureValueSnapshot GetReturn(string symbol)
      {
        MarketDataSeriesSnapshot series = store.GetSnapshot(symbol, interval, calculatedAtUtc);
        if (inputs != null)
        {
          var raw = RawReturn(series, out var evidence);
          inputs[symbol] = evidence;
          if (fiatConversionSymbol == null || !raw.IsValid || raw.IsStale || !raw.Value.HasValue) return raw;
          if (fiatConversionSymbol.Length == 0 || fiatConversion == null)
            return MarketTrendFiatConversion.CalculateReturn(series, fiatConversion, quote,
              marketTrend.TrendMinutes, calculatedAtUtc);
          conversionReturn ??= RawReturn(fiatConversion, out conversionInputs);
          return MarketTrendFiatConversion.ApplyConversion(raw, conversionReturn, fiatConversionSymbol, calculatedAtUtc);
        }
        return fiat
          ? MarketTrendFiatConversion.CalculateReturn(series, fiatConversion, quote, marketTrend.TrendMinutes, calculatedAtUtc)
          : CalculateReturn(series, marketTrend.TrendMinutes, calculatedAtUtc);
      }

      Dictionary<string, FeatureValueSnapshot> returns = new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
      foreach (string symbol in symbolsToCalculate)
      {
        returns[symbol] = GetReturn(symbol);
      }

      List<FeatureValueSnapshot> globalReturns = needsGlobalReturns
        ? globalUniverse
          .Where(returns.ContainsKey)
          .Select(symbol => returns[symbol])
          .Where(IsUsable)
          .ToList()
        : new List<FeatureValueSnapshot>();

      // The legacy outlier gate applies ONLY to the arithmetic PriceTrend
      // average, not to the shared population or other global metrics.
      // Preserve the full mean for dispersion and mean/median spread.
      FeatureValueSnapshot fullMean = needsMeanPriceTrend
        ? MarketMetricCoverage.Apply(CalculateMean(globalReturns, calculatedAtUtc, marketTrend.TrendMinutes),
            globalReturns.Count, globalUniverse.Length, calculatedAtUtc)
        : null;
      List<FeatureValueSnapshot> priceTrendReturns = FilterPriceTrendOutliers(globalReturns, marketTrend.TrendThreshold);
      FeatureValueSnapshot meanPriceTrend = needsMeanPriceTrend
        ? MarketMetricCoverage.Apply(CalculateMean(priceTrendReturns, calculatedAtUtc, marketTrend.TrendMinutes),
            globalReturns.Count, globalUniverse.Length, calculatedAtUtc)
        : null;
      FeatureValueSnapshot medianPriceTrend = needsMedianPriceTrend
        ? MarketMetricCoverage.Apply(CalculateMedian(globalReturns, calculatedAtUtc, marketTrend.TrendMinutes),
            globalReturns.Count, globalUniverse.Length, calculatedAtUtc)
        : null;

      Dictionary<string, FeatureValueSnapshot> marketMetrics = new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
      // Publishing an already evaluated value for inspection does not enable
      // that metric for any global/SMS trigger.
      if (needsMeanPriceTrend)
      {
        marketMetrics[MarketTrendMetrics.PriceTrend] = meanPriceTrend;
      }
      if (needsMedianPriceTrend)
      {
        marketMetrics[MarketTrendMetrics.MedianPriceTrend] = medianPriceTrend;
      }
      if (enabledMetrics.Contains(MarketTrendMetrics.MeanMedianSpread, StringComparer.OrdinalIgnoreCase))
      {
        marketMetrics[MarketTrendMetrics.MeanMedianSpread] = MarketMetricCoverage.Apply(CalculateMeanMedianSpread(
          fullMean,
          medianPriceTrend,
          globalReturns.Count,
          calculatedAtUtc,
          marketTrend.TrendMinutes), globalReturns.Count, globalUniverse.Length, calculatedAtUtc);
      }
      var replay = breadthHistory != null && marketTrend.MaxMarkets <= 0 &&
        enabledMetrics.Any(BreadthExtremeHistory.Recorded)
        ? new ClosedMetricReplay(marketTrend, globalUniverse, quote, interval, calculatedAtUtc, store,
            onboardDate ?? (String.Equals(exchangeName, "BinanceFutures", StringComparison.OrdinalIgnoreCase)
              ? (Func<string, DateTimeOffset?>)Core.MarketAnalyzer.BinanceFuturesMarketUniverse.GetOnboardDateUtc : null))
        : null;
      if (needsBreadth)
      {
        var breadth = MarketMetricCoverage.Apply(
          CalculateBreadth(globalReturns, calculatedAtUtc, marketTrend.TrendMinutes),
          globalReturns.Count, globalUniverse.Length, calculatedAtUtc);
        if (Requested(MarketTrendMetrics.Breadth)) marketMetrics[MarketTrendMetrics.Breadth] = breadth;
        if (motion)
        {
          if (breadthHistory != null)
            breadthHistory.PublishMotion(marketTrend, exchangeName, quote, interval,
              GetExpectedClosedCandleCloseTime(calculatedAtUtc, interval), breadth,
              globalUniverse.Where(s => returns.TryGetValue(s, out var r) && IsUsable(r)), enabledMetrics, marketMetrics,
              globalReturns.Count == globalUniverse.Length ? replay : null);
          else foreach (string key in enabledMetrics.Where(BreadthExtremeHistory.IsMotion))
            marketMetrics[key] = new FeatureValueSnapshot { CalculatedAtUtc = calculatedAtUtc,
              InvalidReason = "Requires recorded breadth observations." };
        }
        if (extreme)
        {
          var reading = breadthHistory?.Observe(marketTrend, exchangeName, quote, interval,
            GetExpectedClosedCandleCloseTime(calculatedAtUtc, interval), breadth, replay: replay)
            ?? BreadthExtremeHistory.Reading.Unknown("Requires recorded live breadth history.");
          foreach (string metric in enabledMetrics.Where(BreadthExtremeHistory.IsMetric))
            marketMetrics[metric] = reading.Feature(metric, breadth);
        }
      }
      if (rankedBreadth)
      {
        // Select before filtering missing returns. PopulationSelector supplies exchange turnover
        // order and Delta reuses this raid's exact constituent order at its earlier endpoint.
        void PublishBreadth(string metric, int count)
        {
          if (!Requested(metric)) return;
          var cohort = globalUniverse.Take(count).ToArray();
          var valid = cohort.Select(symbol => returns[symbol]).Where(IsUsable).ToList();
          marketMetrics[metric] = MarketMetricCoverage.Apply(
            CalculateBreadth(valid, calculatedAtUtc, marketTrend.TrendMinutes), valid.Count, cohort.Length, calculatedAtUtc);
        }
        PublishBreadth(MarketTrendMetrics.Top50Breadth, 50);
        PublishBreadth(MarketTrendMetrics.Top75Breadth, 75);
        PublishBreadth(MarketTrendMetrics.Top100Breadth, 100);
      }
      if (needsDispersion)
      {
        marketMetrics[MarketTrendMetrics.Dispersion] = MarketMetricCoverage.Apply(
          CalculateDispersion(globalReturns, fullMean, calculatedAtUtc, marketTrend.TrendMinutes),
          globalReturns.Count, globalUniverse.Length, calculatedAtUtc);
      }
      if (needsConcentration)
      {
        FeatureValueSnapshot concentration = CalculateConcentration(
          globalUniverse,
          returns,
          store,
          interval,
          calculatedAtUtc,
          TimeSpan.FromMinutes(marketTrend.TrendMinutes));
        // Rank available source-valid markets. The fixed eligible denominator
        // retains the ordinary 90% global coverage requirement.
        marketMetrics[MarketTrendMetrics.Concentration] = MarketMetricCoverage.Apply(
          concentration, concentration.SampleCount, globalUniverse.Length, calculatedAtUtc);
      }

      Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> assetMetrics =
        new Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>>(StringComparer.OrdinalIgnoreCase);

      FeatureValueSnapshot btcReturn = null;
      if (needsRelativeStrengthBTC)
      {
        if (!returns.TryGetValue(benchmarkSymbol, out btcReturn))
        {
          btcReturn = GetReturn(benchmarkSymbol);
        }
      }

      if (needsAssetReturns || needsGlobalReturns)
      {
        foreach (string symbol in assetUniverse)
        {
          // Global-only trends have evaluated returns for the frozen global
          // subset, not the entire uncapped asset population. Publish those
          // observations only; do not calculate missing asset returns.
          if (!returns.TryGetValue(symbol, out FeatureValueSnapshot assetReturn))
            continue;
          Dictionary<string, FeatureValueSnapshot> metrics = new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          metrics[MarketTrendMetrics.PriceTrend] = assetReturn;

          if (needsRelativeStrengthMarket)
          {
            metrics[MarketTrendMetrics.RelativeStrengthMarket] = CalculateDifference(
              assetReturn,
              medianPriceTrend,
              calculatedAtUtc,
              "Asset return or MedianPriceTrend is unavailable for MarketTrend '" + marketTrend.Name + "'.");
          }

          if (needsRelativeStrengthBTC)
          {
            var relative = CalculateDifference(
              assetReturn,
              btcReturn,
              calculatedAtUtc,
              "Asset return or BTC return is unavailable for MarketTrend '" + marketTrend.Name + "'.");
            relative.AttachInputs(new BenchmarkReturnInputs(inputs[symbol], inputs[benchmarkSymbol], conversionInputs));
            metrics[MarketTrendMetrics.RelativeStrengthBTC] = relative;
          }

          if (metrics.Count > 0)
          {
            assetMetrics[symbol] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(metrics);
          }
        }
      }

      FeatureValueSnapshot smsRelativePriceTrend = enabledMetrics.Contains(
          MarketTrendMetrics.PriceTrend, StringComparer.OrdinalIgnoreCase)
        ? MarketMetricCoverage.Apply(
            CalculateMean(FilterPriceTrendOutliers(
              assetUniverse.Where(returns.ContainsKey).Select(symbol => returns[symbol])
                .Where(IsUsable).ToList(), marketTrend.TrendThreshold),
              calculatedAtUtc, marketTrend.TrendMinutes),
            assetUniverse.Count(symbol => returns.TryGetValue(symbol, out FeatureValueSnapshot item) && IsUsable(item)),
            assetUniverse.Length, calculatedAtUtc)
        : null;

      // Path directness uses the same pinned rolling endpoint as PriceTrend.
      // One per-asset calculation serves both the asset and global-median outputs.
      if (PricePathEfficiencyEngine.HasMetrics(enabledMetrics))
      {
        string pathQuote = benchmarkSymbol.StartsWith("BTC", StringComparison.OrdinalIgnoreCase)
          ? benchmarkSymbol.Substring(3) : "USDT";
        PricePathEfficiencyResult path = PricePathEfficiencyEngine.Calculate(
          marketTrend, enabledMetrics, globalUniverse, assetUniverse, store, interval,
          calculatedAtUtc, pathQuote);
        foreach (var metric in path.GlobalMetrics)
          marketMetrics[metric.Key] = metric.Value;
        foreach (var asset in path.AssetMetrics)
        {
          var merged = assetMetrics.TryGetValue(asset.Key,
              out IReadOnlyDictionary<string, FeatureValueSnapshot> previous)
            ? new Dictionary<string, FeatureValueSnapshot>(previous, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (var metric in asset.Value)
            merged[metric.Key] = metric.Value;
          assetMetrics[asset.Key] =
            new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }
      }

      // Phase 1C runs only for explicitly enabled metrics, sharing the exact
      // frozen MarketTrend populations and the existing normalized OHLCV store.
      var ohlcvMetrics = new HashSet<string>(enabledMetrics, StringComparer.OrdinalIgnoreCase);
      if (medianReturnInAtr || Requested(MarketTrendMetrics.MedianATRPRatioToPrior) || Requested(MarketTrendMetrics.DrawdownSizeInATR) || Requested(MarketTrendMetrics.RallySizeInATR))
        ohlcvMetrics.Add(MarketTrendMetrics.MedianATRP);
      if (assetReturnInAtr || relativeReturnInAtr) ohlcvMetrics.Add(MarketTrendMetrics.ATRP);
      var periods = enabledMetrics.GroupBy(BreadthExtremeHistory.PeriodSource)
        .Where(group => group.Key != null).ToArray();
      foreach (var group in periods) ohlcvMetrics.Add(group.Key);
      if (MarketTrendPhase1CEngine.HasMetrics(ohlcvMetrics))
      {
        Phase1CFeatureResult phase1c = MarketTrendPhase1CEngine.Calculate(
          marketTrend, ohlcvMetrics, globalUniverse, assetUniverse, store, interval, calculatedAtUtc,
          benchmarkSymbol.StartsWith("BTC", StringComparison.OrdinalIgnoreCase)
            ? benchmarkSymbol.Substring(3) : "USDT",
          onboardDate ?? (String.Equals(exchangeName, "BinanceFutures", StringComparison.OrdinalIgnoreCase)
            ? (Func<string, DateTimeOffset?>)Core.MarketAnalyzer.BinanceFuturesMarketUniverse.GetOnboardDateUtc : null));
        foreach (KeyValuePair<string, FeatureValueSnapshot> feature in phase1c.GlobalMetrics)
        {
          marketMetrics[feature.Key] = feature.Value;
        }
        foreach (var group in periods)
        {
          var level = marketMetrics[group.Key];
          var endpoint = GetExpectedClosedCandleCloseTime(calculatedAtUtc, TimeSpan.FromMinutes(marketTrend.TrendMinutes));
          var reading = breadthHistory?.Observe(marketTrend, exchangeName, quote, interval, endpoint,
            level, group.Key, string.Join(",", globalUniverse.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)), replay)
            ?? BreadthExtremeHistory.Reading.Unknown("Requires recorded volume history.");
          foreach (string key in group) marketMetrics[key] = reading.Feature(key, level);
          if (!Requested(group.Key)) marketMetrics.Remove(group.Key);
        }
        if (medianReturnInAtr)
        {
          var ratio = InAtrUnits(medianPriceTrend, marketMetrics[MarketTrendMetrics.MedianATRP],
            calculatedAtUtc, fiatConversionSymbol != null);
          marketMetrics[MarketTrendMetrics.MedianReturnInATR] = ratio;
        }
        foreach (KeyValuePair<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> asset in phase1c.AssetMetrics)
        {
          if (assetMetrics.TryGetValue(asset.Key, out IReadOnlyDictionary<string, FeatureValueSnapshot> existing))
          {
            Dictionary<string, FeatureValueSnapshot> merged =
              new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, FeatureValueSnapshot> metric in asset.Value)
            {
              merged[metric.Key] = metric.Value;
            }
            if (assetReturnInAtr || relativeReturnInAtr)
            {
              var atrp = merged[MarketTrendMetrics.ATRP];
              var assetReturn = returns[asset.Key];
              if (assetReturnInAtr)
                merged[MarketTrendMetrics.ReturnInATR] = InAtrUnits(assetReturn, atrp, calculatedAtUtc, fiatConversionSymbol != null);
              if (relativeReturnInAtr)
              {
                var excess = CalculateDifference(assetReturn, medianPriceTrend, calculatedAtUtc,
                  "The asset return or corresponding market median is unavailable.");
                merged[MarketTrendMetrics.RelativeStrengthInATR] = InAtrUnits(excess, atrp, calculatedAtUtc, fiatConversionSymbol != null);
              }
            }
            assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
          }
          else
          {
            assetMetrics[asset.Key] = asset.Value;
          }
        }
      }

      if (enabledMetrics.Any(MarketLegMetrics.IsMetric))
      {
        foreach (var pair in MarketLegMetrics.Calculate(marketTrend, enabledMetrics, globalUniverse,
          store, interval, calculatedAtUtc, fiatConversion, fiatConversionSymbol != null))
        {
          bool size = pair.Key == MarketTrendMetrics.DrawdownSizeInATR || pair.Key == MarketTrendMetrics.RallySizeInATR;
          marketMetrics[pair.Key] = size
            ? InAtrUnits(pair.Value, marketMetrics[MarketTrendMetrics.MedianATRP], calculatedAtUtc, fiatConversionSymbol != null)
            : pair.Value;
        }
      }

      if (MarketTrendPhase1DEngine.HasMetrics(enabledMetrics))
      {
        Phase1DFeatureResult phase1d = MarketTrendPhase1DEngine.Calculate(
          marketTrend, enabledMetrics, globalUniverse, assetUniverse, store, interval,
          calculatedAtUtc, benchmarkSymbol);
        foreach (KeyValuePair<string, FeatureValueSnapshot> feature in phase1d.GlobalMetrics)
        {
          marketMetrics[feature.Key] = feature.Value;
        }
        foreach (KeyValuePair<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> asset in phase1d.AssetMetrics)
        {
          Dictionary<string, FeatureValueSnapshot> merged = assetMetrics.TryGetValue(asset.Key,
              out IReadOnlyDictionary<string, FeatureValueSnapshot> existing)
            ? new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (KeyValuePair<string, FeatureValueSnapshot> metric in asset.Value)
          {
            merged[metric.Key] = metric.Value;
          }
          assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }
      }

      // Funding aggregate prerequisites are already calculated per asset. Only
      // publish required values on this trend: FundingRate for selected asset
      // use or global aggregate input, FundingSum only for selected asset use.
      if (FuturesFundingFeatureEngine.HasAnyMetrics(enabledMetrics))
      {
        string[] globalRateSymbols = FuturesFundingFeatureEngine.HasGlobalMetrics(enabledMetrics)
          ? globalUniverse : Array.Empty<string>();
        var funding = FuturesFundingFeatureEngine.Calculate(assetUniverse,
          enabledMetrics, marketTrend.SettledFundingMinutes, calculatedAtUtc, exchangeName,
          fundingData, globalRateSymbols);
        foreach (var asset in funding)
        {
          Dictionary<string, FeatureValueSnapshot> merged = assetMetrics.TryGetValue(asset.Key,
              out IReadOnlyDictionary<string, FeatureValueSnapshot> existing)
            ? new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (var feature in asset.Value) merged[feature.Key] = feature.Value;
          assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }

        if (FuturesFundingFeatureEngine.HasGlobalMetrics(enabledMetrics))
        {
          var aggregates = FuturesFundingFeatureEngine.CalculateGlobal(
            globalUniverse, enabledMetrics, assetMetrics, calculatedAtUtc, marketTrend);
          foreach (var aggregate in aggregates)
            marketMetrics[aggregate.Key] = aggregate.Value;
        }
      }

      bool phase3Global = FlowPriceConfirmationEngine.HasGlobalMetrics(enabledMetrics) || ContextualMarketMetrics.NeedsTaker(enabledMetrics);
      bool phase3Asset = FlowPriceConfirmationEngine.HasAssetMetrics(enabledMetrics);
      Dictionary<string, AlignedTakerFlowPeriod> phase3Periods =
        phase3Global || phase3Asset
          ? new Dictionary<string, AlignedTakerFlowPeriod>(StringComparer.OrdinalIgnoreCase) : null;
      var takerDependencies = new HashSet<string>(enabledMetrics, StringComparer.OrdinalIgnoreCase);
      // Phase 3 uses the same source-candle traversal as the existing taker ratio.
      if (phase3Global) takerDependencies.Add(MarketTrendMetrics.MedianTakerBuyRatio);
      if (phase3Asset) takerDependencies.Add(MarketTrendMetrics.TakerBuyRatio);
      if (TakerFlowFeatureEngine.HasAnyMetrics(takerDependencies))
      {
        string[] globalTakerSymbols = TakerFlowFeatureEngine.HasGlobalMetrics(takerDependencies)
          ? globalUniverse : Array.Empty<string>();
        var taker = TakerFlowFeatureEngine.Calculate(assetUniverse, takerDependencies,
          store, interval, marketTrend.TrendMinutes, calculatedAtUtc, globalTakerSymbols,
          phase3Periods);
        foreach (var asset in taker)
        {
          Dictionary<string, FeatureValueSnapshot> merged = assetMetrics.TryGetValue(asset.Key,
              out IReadOnlyDictionary<string, FeatureValueSnapshot> existing)
            ? new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (var feature in asset.Value) merged[feature.Key] = feature.Value;
          assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }
        if (TakerFlowFeatureEngine.HasGlobalMetrics(enabledMetrics))
        {
          var aggregates = TakerFlowFeatureEngine.CalculateGlobal(
            globalUniverse, enabledMetrics, assetMetrics, calculatedAtUtc, marketTrend);
          foreach (var aggregate in aggregates)
            marketMetrics[aggregate.Key] = aggregate.Value;
        }
      }

      if (phase3Periods != null)
      {
        var combined = FlowPriceConfirmationEngine.Calculate(globalUniverse, assetUniverse,
          enabledMetrics, phase3Periods, calculatedAtUtc);
        foreach (var pair in combined.GlobalMetrics)
          marketMetrics[pair.Key] = pair.Value;
        foreach (var asset in combined.AssetMetrics)
        {
          Dictionary<string, FeatureValueSnapshot> merged = assetMetrics.TryGetValue(asset.Key,
              out IReadOnlyDictionary<string, FeatureValueSnapshot> existing)
            ? new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (var feature in asset.Value) merged[feature.Key] = feature.Value;
          assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }
      }

      void Publish(IReadOnlyDictionary<string, FeatureValueSnapshot> globalValues,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> assetValues)
      {
        foreach (var feature in globalValues) marketMetrics[feature.Key] = feature.Value;
        foreach (var asset in assetValues)
        {
          var merged = assetMetrics.TryGetValue(asset.Key, out var existing)
            ? new Dictionary<string, FeatureValueSnapshot>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FeatureValueSnapshot>(StringComparer.OrdinalIgnoreCase);
          foreach (var feature in asset.Value) merged[feature.Key] = feature.Value;
          assetMetrics[asset.Key] = new ReadOnlyDictionary<string, FeatureValueSnapshot>(merged);
        }
      }
      if (preMoveReturns)
      {
        marketMetrics.TryGetValue(MarketTrendMetrics.MedianATRP, out var currentAtr);
        var risk = CalculatePreMoveRisk(marketTrend, enabledMetrics, globalUniverse, assetUniverse, store, interval,
          calculatedAtUtc, quote, fiatConversionSymbol != null, medianPriceTrend, currentAtr, returns);
        Publish(risk.GlobalMetrics, risk.AssetMetrics);
      }
      if (enabledMetrics.Any(ContextualMarketMetrics.IsMetric))
      {
        var context = ContextualMarketMetrics.Calculate(marketTrend, enabledMetrics, globalUniverse, assetUniverse,
          store, interval, calculatedAtUtc, exchangeName, fundingData, phase3Periods, assetMetrics);
        Publish(context.GlobalMetrics, context.AssetMetrics);
      }
      if (enabledMetrics.Any(MarketContextComparisons.IsMetric))
      {
        var ranks = MarketContextComparisons.Calculate(marketTrend, enabledMetrics, globalUniverse, assetUniverse,
          store, interval, calculatedAtUtc, benchmarkSymbol, fiatConversionSymbol != null);
        Publish(ranks.GlobalMetrics, ranks.AssetMetrics);
      }

      Dictionary<string, int> globalIssues = needsGlobalReturns
        ? CountInvalidReturnReasons(globalUniverse, returns)
        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
      Dictionary<string, int> assetIssues = needsAssetReturns
        ? CountInvalidReturnReasons(assetUniverse, returns)
        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

      return new MarketTrendAnalysisSnapshot
      {
        ExpectedClosedCandleTimeUtc = GetExpectedClosedCandleCloseTime(calculatedAtUtc, interval),
        GlobalReturnsEvaluated = needsGlobalReturns,
        AssetReturnsEvaluated = needsAssetReturns,
        ValidGlobalReturnCount = globalReturns.Count,
        ValidAssetReturnCount = needsAssetReturns
          ? assetUniverse.Count(symbol => returns.TryGetValue(symbol, out FeatureValueSnapshot value) && IsUsable(value))
          : 0,
        GlobalInvalidReturnReasons = new ReadOnlyDictionary<string, int>(globalIssues),
        AssetInvalidReturnReasons = new ReadOnlyDictionary<string, int>(assetIssues),
        MarketTrendName = marketTrend.Name ?? "",
        SmsRelativePriceTrend = smsRelativePriceTrend,
        TrendMinutes = marketTrend.TrendMinutes,
        FundingLookbackMinutes = marketTrend.FundingLookbackMinutes,
        CalculatedAtUtc = calculatedAtUtc,
        GlobalSymbols = Array.AsReadOnly(globalUniverse),
        AssetSymbols = Array.AsReadOnly(assetUniverse),
        EnabledMetrics = Array.AsReadOnly(enabledMetrics.ToArray()),
        HistoryRequirements = MarketTrendHistoryRequirements.Describe(marketTrend, enabledMetrics,
          interval, calculatedAtUtc, configuredStoreDataMaxHours, deltaMetrics, deltaLookbacks),
        MarketMetrics = new ReadOnlyDictionary<string, FeatureValueSnapshot>(marketMetrics),
        AssetMetrics = new ReadOnlyDictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>>(assetMetrics)
      };
    }

    public static FeatureValueSnapshot CalculateReturn(
      MarketDataSeriesSnapshot series,
      int trendMinutes,
      DateTimeOffset calculatedAtUtc) =>
      CalculateReturn(series, trendMinutes, calculatedAtUtc, out _, out _);

    private static FeatureValueSnapshot CalculateReturn(
      MarketDataSeriesSnapshot series, int trendMinutes, DateTimeOffset calculatedAtUtc,
      out MarketCandle latest, out MarketCandle reference)
    {
      latest = reference = null;
      if (trendMinutes <= 0)
      {
        return InvalidFeature(calculatedAtUtc, 0, "TrendMinutes must be greater than zero.");
      }
      if (series == null || series.ClosedCandles == null || series.ClosedCandles.Count == 0)
      {
        return InvalidFeature(calculatedAtUtc, 0, "No closed candle data is available.");
      }
      if (series.Interval <= TimeSpan.Zero)
      {
        return InvalidFeature(calculatedAtUtc, 0, "The normalized candle interval is invalid.");
      }

      DateTimeOffset expectedCloseTimeUtc = GetExpectedClosedCandleCloseTime(calculatedAtUtc, series.Interval);
      latest = FindByCloseTime(series.ClosedCandles, expectedCloseTimeUtc);
      if (latest == null)
      {
        return InvalidFeature(
          calculatedAtUtc,
          0,
          "No exact closed-candle endpoint exists for the current normalized interval.",
          series.IsStale,
          series.LatestClosedCloseTimeUtc);
      }

      DateTimeOffset targetCloseTimeUtc = expectedCloseTimeUtc - TimeSpan.FromMinutes(trendMinutes);
      reference = FindByCloseTime(series.ClosedCandles, targetCloseTimeUtc);
      if (reference == null)
      {
        return InvalidFeature(
          calculatedAtUtc,
          1,
          "No exact closed-candle reference exists " + trendMinutes + " minutes before the current normalized endpoint. StoreDataMaxHours may be insufficient or TrendMinutes may not align with the normalized interval.",
          false,
          expectedCloseTimeUtc);
      }
      if (!IsValidPrice(latest.Close) || !IsValidPrice(reference.Close))
      {
        return InvalidFeature(calculatedAtUtc, 2, "The endpoint or reference close is invalid.", false, expectedCloseTimeUtc);
      }

      return ValidFeature(
        ((latest.Close / reference.Close) - 1.0) * 100.0,
        calculatedAtUtc,
        expectedCloseTimeUtc,
        2);
    }

    private static List<FeatureValueSnapshot> FilterPriceTrendOutliers(
      List<FeatureValueSnapshot> features, int trendThreshold)
    {
      if (trendThreshold == 0) return features;
      double limit = Math.Abs((double)trendThreshold);
      return features.Where(feature => Math.Abs(feature.Value.Value) <= limit).ToList();
    }

    private static FeatureValueSnapshot CalculateMean(List<FeatureValueSnapshot> features, DateTimeOffset calculatedAtUtc, int trendMinutes)
    {
      if (features.Count == 0)
      {
        return InvalidFeature(calculatedAtUtc, 0, "No valid asset returns are available for the " + trendMinutes + " minute MarketTrend.");
      }

      return ValidFeature(
        features.Average(feature => feature.Value.Value),
        calculatedAtUtc,
        GetOldestSourceTimestamp(features),
        features.Count);
    }

    private static FeatureValueSnapshot CalculateMedian(List<FeatureValueSnapshot> features, DateTimeOffset calculatedAtUtc, int trendMinutes)
    {
      if (features.Count == 0)
      {
        return InvalidFeature(calculatedAtUtc, 0, "No valid asset returns are available for the " + trendMinutes + " minute MarketTrend.");
      }

      double[] values = features.Select(feature => feature.Value.Value).OrderBy(value => value).ToArray();
      int middle = values.Length / 2;
      double median = values.Length % 2 == 1
        ? values[middle]
        : (values[middle - 1] + values[middle]) / 2.0;

      return ValidFeature(median, calculatedAtUtc, GetOldestSourceTimestamp(features), features.Count);
    }

    private static FeatureValueSnapshot CalculateMeanMedianSpread(
      FeatureValueSnapshot meanPriceTrend,
      FeatureValueSnapshot medianPriceTrend,
      int sampleCount,
      DateTimeOffset calculatedAtUtc,
      int trendMinutes)
    {
      if (!IsUsable(meanPriceTrend) || !IsUsable(medianPriceTrend))
      {
        return InvalidFeature(
          calculatedAtUtc,
          sampleCount,
          "Mean or median PriceTrend is unavailable for MeanMedianSpread for the " + trendMinutes + " minute MarketTrend.",
          meanPriceTrend?.IsStale == true || medianPriceTrend?.IsStale == true,
          GetOldestSourceTimestamp(new FeatureValueSnapshot[] { meanPriceTrend, medianPriceTrend }.Where(feature => feature != null)));
      }

      return ValidFeature(
        meanPriceTrend.Value.Value - medianPriceTrend.Value.Value,
        calculatedAtUtc,
        GetOldestSourceTimestamp(new FeatureValueSnapshot[] { meanPriceTrend, medianPriceTrend }),
        sampleCount);
    }

    private static FeatureValueSnapshot InAtrUnits(FeatureValueSnapshot price, FeatureValueSnapshot atr,
      DateTimeOffset asOf, bool needsFiatConversion)
    {
      if (needsFiatConversion || !IsUsable(price) || !IsUsable(atr) || atr.Value.Value <= 0)
        return InvalidFeature(asOf, 0, "Requires a valid return and positive ATRP in the same quote currency.");
      double value = price.Value.Value / atr.Value.Value;
      if (!double.IsFinite(value)) return InvalidFeature(asOf, 0, "Nonfinite return / ATRP.");
      var inputs = new[] { price, atr };
      return new FeatureValueSnapshot
      {
        Value = value, IsValid = true, CalculatedAtUtc = asOf,
        SourceDataTimestampUtc = GetOldestSourceTimestamp(inputs),
        ReturnCloseUtc = price.SourceDataTimestampUtc,
        SampleCount = inputs.Min(input => input.SampleCount),
        EligibleSampleCount = price.EligibleSampleCount ?? atr.EligibleSampleCount,
        CoveragePercent = inputs.Min(input => input.CoveragePercent)
      };
    }

    private static FeatureValueSnapshot CalculateBreadth(List<FeatureValueSnapshot> features, DateTimeOffset calculatedAtUtc, int trendMinutes)
    {
      if (features.Count == 0)
      {
        return InvalidFeature(calculatedAtUtc, 0, "No valid asset returns are available for breadth for the " + trendMinutes + " minute MarketTrend.");
      }

      double breadth = features.Count(feature => feature.Value.Value > 0) * 100.0 / features.Count;
      return ValidFeature(breadth, calculatedAtUtc, GetOldestSourceTimestamp(features), features.Count);
    }

    private static FeatureValueSnapshot CalculateDispersion(
      List<FeatureValueSnapshot> features,
      FeatureValueSnapshot meanPriceTrend,
      DateTimeOffset calculatedAtUtc,
      int trendMinutes)
    {
      if (features.Count < 2 || !IsUsable(meanPriceTrend))
      {
        return InvalidFeature(calculatedAtUtc, features.Count, "At least two valid asset returns are required for dispersion for the " + trendMinutes + " minute MarketTrend.");
      }

      double mean = meanPriceTrend.Value.Value;
      double variance = features.Sum(feature =>
      {
        double difference = feature.Value.Value - mean;
        return difference * difference;
      }) / features.Count;

      return ValidFeature(Math.Sqrt(variance), calculatedAtUtc, GetOldestSourceTimestamp(features), features.Count);
    }

    private static FeatureValueSnapshot CalculateConcentration(
      string[] globalUniverse,
      IReadOnlyDictionary<string, FeatureValueSnapshot> returns,
      MarketDataStore store,
      TimeSpan interval,
      DateTimeOffset calculatedAtUtc,
      TimeSpan rankingWindow)
    {
      DateTimeOffset expectedCloseTimeUtc = GetExpectedClosedCandleCloseTime(calculatedAtUtc, interval);
      List<RankedMarket> rankedMarkets = new List<RankedMarket>();
      foreach (string symbol in globalUniverse)
      {
        // Exclude invalid/missing return observations before volume ranking.
        // Never infer missing assets' placement within the Top 10.
        if (!returns.TryGetValue(symbol, out FeatureValueSnapshot currentReturn) ||
            !IsUsable(currentReturn)) continue;
        MarketDataSeriesSnapshot series = store.GetSnapshot(symbol, interval, calculatedAtUtc);
        if (TryCalculateCompleteTrailingQuoteVolume(series, interval, rankingWindow, expectedCloseTimeUtc, out double quoteVolume))
        {
          rankedMarkets.Add(new RankedMarket
          {
            Symbol = symbol,
            QuoteVolume = quoteVolume
          });
        }
      }

      if (rankedMarkets.Count < 11)
      {
        return InvalidFeature(
          calculatedAtUtc,
          rankedMarkets.Count,
          "At least 11 valid markets with aligned returns and a complete trailing " + rankingWindow.TotalMinutes +
          "-minute quote-volume window are required for concentration. StoreDataMaxHours may be insufficient.");
      }

      RankedMarket[] orderedMarkets = rankedMarkets
        .OrderByDescending(market => market.QuoteVolume)
        .ThenBy(market => market.Symbol, StringComparer.OrdinalIgnoreCase)
        .ToArray();
      HashSet<string> top10 = orderedMarkets
        .Take(10)
        .Select(market => market.Symbol)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

      List<FeatureValueSnapshot> topReturns = new List<FeatureValueSnapshot>(10);
      List<FeatureValueSnapshot> remainingReturns = new List<FeatureValueSnapshot>(orderedMarkets.Length - 10);
      foreach (RankedMarket rankedMarket in orderedMarkets)
      {
        if (!returns.TryGetValue(rankedMarket.Symbol, out FeatureValueSnapshot feature) || !IsUsable(feature))
        {
          return InvalidFeature(
            calculatedAtUtc,
            rankedMarkets.Count,
            "A return is unavailable for volume-ranked market '" + rankedMarket.Symbol + "'; concentration requires aligned returns for the complete ranked population.",
            feature?.IsStale == true,
            feature?.SourceDataTimestampUtc);
        }

        if (top10.Contains(rankedMarket.Symbol))
        {
          topReturns.Add(feature);
        }
        else
        {
          remainingReturns.Add(feature);
        }
      }

      if (topReturns.Count != 10 || remainingReturns.Count == 0)
      {
        return InvalidFeature(calculatedAtUtc, topReturns.Count + remainingReturns.Count, "A complete Top10 and remaining-universe return population is required for concentration.");
      }

      double topMean = topReturns.Average(feature => feature.Value.Value);
      double remainingMean = remainingReturns.Average(feature => feature.Value.Value);
      return ValidFeature(
        topMean - remainingMean,
        calculatedAtUtc,
        GetOldestSourceTimestamp(topReturns.Concat(remainingReturns)),
        topReturns.Count + remainingReturns.Count);
    }

    private static bool TryCalculateCompleteTrailingQuoteVolume(
      MarketDataSeriesSnapshot series,
      TimeSpan interval,
      TimeSpan rankingWindow,
      DateTimeOffset expectedCloseTimeUtc,
      out double quoteVolume)
    {
      quoteVolume = 0;
      if (series == null || series.ClosedCandles == null || series.ClosedCandles.Count == 0)
      {
        return false;
      }
      if (FindByCloseTime(series.ClosedCandles, expectedCloseTimeUtc) == null)
      {
        return false;
      }

      int requiredCandles = checked((int)(rankingWindow.Ticks / interval.Ticks));
      DateTimeOffset firstRequiredClose = expectedCloseTimeUtc - rankingWindow + interval;
      MarketCandle[] selected = series.ClosedCandles
        .Where(candle => candle != null && candle.IsClosed && candle.CloseTimeUtc >= firstRequiredClose && candle.CloseTimeUtc <= expectedCloseTimeUtc)
        .OrderBy(candle => candle.CloseTimeUtc)
        .ToArray();

      if (selected.Length != requiredCandles || selected[0].CloseTimeUtc != firstRequiredClose)
      {
        return false;
      }

      for (int index = 0; index < selected.Length; index++)
      {
        DateTimeOffset expectedClose = firstRequiredClose + TimeSpan.FromTicks(interval.Ticks * index);
        if (selected[index].CloseTimeUtc != expectedClose
          || selected[index].Interval != interval
          || selected[index].OpenTimeUtc != expectedClose - interval + TimeSpan.FromMilliseconds(1)
          || !double.IsFinite(selected[index].QuoteVolume)
          || selected[index].QuoteVolume < 0)
        {
          return false;
        }

        quoteVolume += selected[index].QuoteVolume;
      }

      return double.IsFinite(quoteVolume);
    }

    private static FeatureValueSnapshot CalculateDifference(
      FeatureValueSnapshot left,
      FeatureValueSnapshot right,
      DateTimeOffset calculatedAtUtc,
      string invalidReason)
    {
      bool leftValid = IsUsable(left);
      bool rightValid = IsUsable(right);
      if (!leftValid || !rightValid)
      {
        return InvalidFeature(
          calculatedAtUtc,
          (leftValid ? 1 : 0) + (rightValid ? 1 : 0),
          invalidReason,
          left?.IsStale == true || right?.IsStale == true,
          GetOldestSourceTimestamp(new FeatureValueSnapshot[] { left, right }.Where(feature => feature != null)));
      }

      return ValidFeature(
        left.Value.Value - right.Value.Value,
        calculatedAtUtc,
        GetOldestSourceTimestamp(new FeatureValueSnapshot[] { left, right }),
        2);
    }

    private static DateTimeOffset GetExpectedClosedCandleCloseTime(DateTimeOffset calculatedAtUtc, TimeSpan interval)
    {
      long intervalMilliseconds = checked((long)interval.TotalMilliseconds);
      if (intervalMilliseconds <= 0)
      {
        throw new ArgumentOutOfRangeException(nameof(interval));
      }

      long asOfMilliseconds = calculatedAtUtc.ToUniversalTime().ToUnixTimeMilliseconds();
      long currentIntervalOpenMilliseconds = asOfMilliseconds - (asOfMilliseconds % intervalMilliseconds);
      return DateTimeOffset.FromUnixTimeMilliseconds(currentIntervalOpenMilliseconds - 1);
    }

    private static MarketCandle FindByCloseTime(IReadOnlyList<MarketCandle> candles, DateTimeOffset targetCloseTimeUtc)
    {
      int low = 0;
      int high = candles.Count - 1;
      long target = targetCloseTimeUtc.ToUnixTimeMilliseconds();

      while (low <= high)
      {
        int middle = low + ((high - low) / 2);
        long candidate = candles[middle].CloseTimeUtc.ToUnixTimeMilliseconds();
        if (candidate == target)
        {
          return candles[middle];
        }
        if (candidate < target)
        {
          low = middle + 1;
        }
        else
        {
          high = middle - 1;
        }
      }

      return null;
    }

    private static Dictionary<string, int> CountInvalidReturnReasons(
      IEnumerable<string> symbols,
      IReadOnlyDictionary<string, FeatureValueSnapshot> returns)
    {
      Dictionary<string, int> reasons = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
      foreach (string symbol in symbols)
      {
        if (returns.TryGetValue(symbol, out FeatureValueSnapshot feature) && IsUsable(feature))
        {
          continue;
        }

        string reason;
        if (feature == null)
        {
          reason = "MissingObservation";
        }
        else if (feature.InvalidReason.Contains("closed-candle endpoint", StringComparison.OrdinalIgnoreCase))
        {
          reason = "MissingEndpoint";
        }
        else if (feature.InvalidReason.Contains("closed-candle reference", StringComparison.OrdinalIgnoreCase))
        {
          reason = "MissingReference";
        }
        else if (feature.InvalidReason.Contains("No closed candle", StringComparison.OrdinalIgnoreCase))
        {
          reason = "NoClosedCandles";
        }
        else if (feature.IsStale)
        {
          reason = "Stale";
        }
        else
        {
          reason = "InvalidReturn";
        }

        reasons[reason] = reasons.TryGetValue(reason, out int count) ? count + 1 : 1;
      }

      return reasons;
    }

    private static string[] NormalizeSymbols(IEnumerable<string> symbols)
    {
      return (symbols ?? Array.Empty<string>())
        .Where(symbol => !String.IsNullOrWhiteSpace(symbol))
        .Select(symbol => symbol.Trim().ToUpperInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
    }

    private static bool IsValidPrice(double value)
    {
      return double.IsFinite(value) && value > 0;
    }

    private static bool IsUsable(FeatureValueSnapshot feature)
    {
      return feature != null
        && feature.IsValid
        && !feature.IsStale
        && feature.Value.HasValue
        && double.IsFinite(feature.Value.Value);
    }

    private static DateTimeOffset? GetOldestSourceTimestamp(IEnumerable<FeatureValueSnapshot> features)
    {
      DateTimeOffset? oldest = null;
      foreach (FeatureValueSnapshot feature in features)
      {
        if (feature?.SourceDataTimestampUtc == null)
        {
          return null;
        }
        if (!oldest.HasValue || feature.SourceDataTimestampUtc.Value < oldest.Value)
        {
          oldest = feature.SourceDataTimestampUtc.Value;
        }
      }

      return oldest;
    }

    private static FeatureValueSnapshot ValidFeature(double value, DateTimeOffset calculatedAtUtc, DateTimeOffset? sourceTimestampUtc, int sampleCount)
    {
      return new FeatureValueSnapshot
      {
        Value = value,
        CalculatedAtUtc = calculatedAtUtc,
        SourceDataTimestampUtc = sourceTimestampUtc,
        SampleCount = sampleCount,
        IsValid = true,
        IsStale = false,
        InvalidReason = ""
      };
    }

    private static FeatureValueSnapshot InvalidFeature(
      DateTimeOffset calculatedAtUtc,
      int sampleCount,
      string reason,
      bool isStale = false,
      DateTimeOffset? sourceTimestampUtc = null)
    {
      return new FeatureValueSnapshot
      {
        Value = null,
        CalculatedAtUtc = calculatedAtUtc,
        SourceDataTimestampUtc = sourceTimestampUtc,
        SampleCount = sampleCount,
        IsValid = false,
        IsStale = isStale,
        InvalidReason = reason
      };
    }

    private sealed class RankedMarket
    {
      public string Symbol { get; init; } = "";
      public double QuoteVolume { get; init; }
    }
  }

  public sealed class MarketTrendAnalysisSnapshot
  {
    public string MarketTrendName { get; init; } = "";
    // Uncapped asset-population reference mean for legacy SMS Relative PriceTrend.
    public FeatureValueSnapshot SmsRelativePriceTrend { get; init; }
    public DateTimeOffset ExpectedClosedCandleTimeUtc { get; init; }
    public bool GlobalReturnsEvaluated { get; init; }
    public bool AssetReturnsEvaluated { get; init; }
    public int ValidGlobalReturnCount { get; init; }
    public int ValidAssetReturnCount { get; init; }
    public IReadOnlyDictionary<string, int> GlobalInvalidReturnReasons { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> AssetInvalidReturnReasons { get; init; } = new Dictionary<string, int>();
    public int TrendMinutes { get; init; }
    public int? FundingLookbackMinutes { get; init; }
    public DateTimeOffset CalculatedAtUtc { get; init; }
    public IReadOnlyList<string> GlobalSymbols { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AssetSymbols { get; init; } = Array.Empty<string>();
    public IReadOnlyCollection<string> EnabledMetrics { get; init; } = Array.Empty<string>();
    public IReadOnlyList<MarketTrendHistoryRequirement> HistoryRequirements { get; init; } = Array.Empty<MarketTrendHistoryRequirement>();
    public IReadOnlyDictionary<string, FeatureValueSnapshot> MarketMetrics { get; init; } = new Dictionary<string, FeatureValueSnapshot>();
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> AssetMetrics { get; init; } = new Dictionary<string, IReadOnlyDictionary<string, FeatureValueSnapshot>>(StringComparer.OrdinalIgnoreCase);
  }
}
