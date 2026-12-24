using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Core.Main;
using Core.Helper;
using Core.Main.DataObjects;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer;
using Core.MarketAnalyzer.MarketData;
using Newtonsoft.Json;
using System.Globalization;

namespace Monitor.Pages
{
  public class MarketAnalyzerModel : _Internal.BasePageModelSecure
  {
    public List<MarketTrend> MarketTrends { get; set; } = new List<MarketTrend>();
    public ProfitTrailerData PTData = null;
    public MiscData MiscData { get; set; }
    public string TrendChartDataJSON = "";
    public double DataHours { get; set; }
    public Dictionary<string, string> MarketUnderlyingTypes { get; set; } = new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase);

    private const string MarketTrendAnalyticsSnapshotFileName = "MarketTrendAnalytics.json";

    public MarketTrendAnalyticsMonitorSnapshot Analytics { get; set; } = new MarketTrendAnalyticsMonitorSnapshot();
    public string AnalyticsLoadError { get; set; } = "";

    // The inline rows use the existing analytics export; no separate metric source or page.
    public sealed class InlineAssetMetricCell
    {
      public string Value { get; set; } = "";
      public string Tooltip { get; set; } = "";
      public string ColorClass { get; set; } = "text-muted";
    }

    public sealed class InlineAssetMetricRow
    {
      public string Label { get; set; } = "";
      public string Description { get; set; } = "";
      public List<InlineAssetMetricCell> Cells { get; set; } = new List<InlineAssetMetricCell>();
    }

    public Dictionary<string, List<InlineAssetMetricRow>> InlineAssetMetricRows { get; } =
      new Dictionary<string, List<InlineAssetMetricRow>>(StringComparer.OrdinalIgnoreCase);
    public string InlineAssetMetricRowsJson { get; private set; } = "{}";
    public List<MarketTrend> AssetTableTrends { get; private set; } = new List<MarketTrend>();
    public List<string> AssetTableMarkets { get; private set; } = new List<string>();

    public MarketPairSummary GetAssetTableMarketSummary(string market) =>
      Summary?.MarketSummary != null && Summary.MarketSummary.TryGetValue(market, out MarketPairSummary summary)
        ? summary : null;

    private static bool TryGetPublishedValue(FeatureValueSnapshot feature, out double value)
    {
      value = 0;
      if (feature == null || !feature.IsValid || feature.IsStale || !feature.Value.HasValue
        || !Double.IsFinite(feature.Value.Value))
        return false;
      value = feature.Value.Value;
      return true;
    }

    // Legacy summary values remain authoritative when present. For assets
    // outside the trading summary, reuse the already-published PriceTrend.
    public bool TryGetAssetPriceTrend(string market, string trendName, out double value)
    {
      value = 0;
      if (IsIncompatibleTrend(trendName)) return false;
      if (GetAssetTableMarketSummary(market)?.MarketTrendChanges != null
        && GetAssetTableMarketSummary(market).MarketTrendChanges.TryGetValue(trendName, out double summaryValue)
        && Double.IsFinite(summaryValue))
      {
        value = summaryValue;
        return true;
      }
      if (Analytics?.Trends != null && Analytics.Trends.TryGetValue(trendName, out MarketTrendAnalyticsMonitorTrend trend)
        && trend?.AssetMetrics != null
        && trend.AssetMetrics.TryGetValue(market, out Dictionary<string, FeatureValueSnapshot> metrics)
        && metrics != null && metrics.TryGetValue(MarketTrendMetrics.PriceTrend, out FeatureValueSnapshot feature))
        return TryGetPublishedValue(feature, out value);
      return false;
    }

    public bool TryGetGlobalPriceTrend(string trendName, out double value)
    {
      value = 0;
      if (IsIncompatibleTrend(trendName)) return false;
      if (Summary?.MarketTrendChanges != null
        && Summary.MarketTrendChanges.TryGetValue(trendName, out List<MarketTrendChange> history)
        && history != null && history.Count > 0)
      {
        double latest = history.OrderByDescending(item => item.TrendDateTime).First().TrendChange;
        if (Double.IsFinite(latest))
        {
          value = latest;
          return true;
        }
      }
      if (Analytics?.Trends != null && Analytics.Trends.TryGetValue(trendName, out MarketTrendAnalyticsMonitorTrend trend)
        && trend?.MarketMetrics != null
        && trend.MarketMetrics.TryGetValue(MarketTrendMetrics.PriceTrend, out FeatureValueSnapshot feature))
        return TryGetPublishedValue(feature, out value);
      return false;
    }

    public bool HasAssetMetricsForMarket(string market) =>
      !String.IsNullOrWhiteSpace(market) && InlineAssetMetricRows.ContainsKey(market);

    public bool HasPublishedMarketWideMetrics =>
      Analytics?.Trends != null && Analytics.Trends.Values.Any(trend =>
        trend?.MarketMetrics != null && trend.MarketMetrics.Count > 0);

    // Keep configuration-based diagnostics if a selected global metric has
    // not yet produced a snapshot; actual display is driven by calculated data.
    public bool HasConfiguredMarketWideMetrics
    {
      get
      {
        return MarketTrends != null && MarketTrends.Any(trend =>
          trend != null
          && !String.IsNullOrWhiteSpace(trend.Metrics)
          && trend.Metrics.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(MarketTrendMetrics.Normalize)
            .Any(metric => MarketTrendMetrics.TryGetScope(metric, out MarketTrendMetricScope scope)
              && (scope == MarketTrendMetricScope.Global || scope == MarketTrendMetricScope.Both)));
      }
    }

    public sealed class GlobalMetricGroup
    {
      public string Heading { get; }
      public IReadOnlyList<string> Metrics { get; }

      public GlobalMetricGroup(string heading, params string[] metrics)
      {
        Heading = heading;
        Metrics = metrics;
      }
    }

    public IReadOnlyList<GlobalMetricGroup> GlobalMetricGroups { get; } = new[]
    {
      new GlobalMetricGroup("Price Direction",
        MarketTrendMetrics.PriceTrend, MarketTrendMetrics.MedianPriceTrend,
        MarketTrendMetrics.MeanMedianSpread),
      new GlobalMetricGroup("Path Quality",
        MarketTrendMetrics.MedianPricePathEfficiency),
      new GlobalMetricGroup("Market Structure",
        MarketTrendMetrics.Breadth, MarketTrendMetrics.Dispersion,
        MarketTrendMetrics.Concentration),
      new GlobalMetricGroup("Breadth Extremes",
        MarketTrendMetrics.BreadthExtremeDirection, MarketTrendMetrics.BreadthExtremeAgeMinutes,
        MarketTrendMetrics.BreadthLowAgeMinutes, MarketTrendMetrics.BreadthHighAgeMinutes),
      new GlobalMetricGroup("Volatility",
        MarketTrendMetrics.MedianATRP, MarketTrendMetrics.VolatilityBreadth),
      new GlobalMetricGroup("Volume Expansion",
        MarketTrendMetrics.MedianVolumeExpansion, MarketTrendMetrics.VolumeExpansionBreadth,
        MarketTrendMetrics.StrongVolumeExpansionBreadth),
      new GlobalMetricGroup("Volume Concentration",
        MarketTrendMetrics.VolumeConcentration, MarketTrendMetrics.TopNVolumeShare),
      new GlobalMetricGroup("BTC / ETH Volume Share",
        MarketTrendMetrics.BTCVolumeShare, MarketTrendMetrics.BTCETHVolumeShare),
      new GlobalMetricGroup("BTC Correlation",
        MarketTrendMetrics.MeanCorrelationToBTC, MarketTrendMetrics.MedianCorrelationToBTC),
      new GlobalMetricGroup("Funding",
        MarketTrendMetrics.MedianFundingRate, MarketTrendMetrics.PositiveFundingBreadth,
        MarketTrendMetrics.NegativeFundingBreadth, MarketTrendMetrics.ExtremePositiveFundingBreadth,
        MarketTrendMetrics.ExtremeNegativeFundingBreadth),
      new GlobalMetricGroup("Taker Flow",
        MarketTrendMetrics.MedianTakerBuyRatio, MarketTrendMetrics.BuyerDominanceBreadth,
        MarketTrendMetrics.StrongBuyerDominanceBreadth, MarketTrendMetrics.TakerImbalanceDispersion)
    };

    // Show only metrics actually published in at least one trend. Keep known
    // semantic group headings and include future/unknown published metric names
    // without needing a separate Monitor registry change.
    public IReadOnlyList<GlobalMetricGroup> DisplayedGlobalMetricGroups
    {
      get
      {
        HashSet<string> published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Analytics?.Trends != null)
        {
          foreach (var trend in Analytics.Trends.Values)
          {
            if (trend?.MarketMetrics != null)
              published.UnionWith(trend.MarketMetrics.Keys);
          }
        }
        List<GlobalMetricGroup> groups = GlobalMetricGroups
          .Select(group => new GlobalMetricGroup(group.Heading,
            group.Metrics.Where(published.Contains).ToArray()))
          .Where(group => group.Metrics.Count > 0).ToList();
        HashSet<string> categorized = new HashSet<string>(
          GlobalMetricGroups.SelectMany(group => group.Metrics),
          StringComparer.OrdinalIgnoreCase);
        string[] other = published.Where(metric => !categorized.Contains(metric))
          .OrderBy(metric => metric, StringComparer.OrdinalIgnoreCase).ToArray();
        if (other.Length > 0)
          groups.Add(new GlobalMetricGroup("Other", other));
        return groups;
      }
    }

    public IEnumerable<MarketTrendAnalyticsMonitorTrend> OrderedAnalyticsTrends()
    {
      return Analytics?.Trends?.Values
        .Where(trend => trend?.MarketMetrics != null && trend.MarketMetrics.Count > 0)
        .OrderBy(trend => trend.TrendMinutes)
        .ThenBy(trend => trend.Name, StringComparer.OrdinalIgnoreCase)
        ?? Enumerable.Empty<MarketTrendAnalyticsMonitorTrend>();
    }

    private void BuildInlineAssetMetricRows()
    {
      InlineAssetMetricRows.Clear();
      InlineAssetMetricRowsJson = "{}";

      // Keep configured visible trends, and also show any configured trend
      // with published per-asset data, regardless of why it was calculated.
      // These are the shared columns of both existing asset tables.
      AssetTableTrends = (MarketTrends ?? new List<MarketTrend>())
        .Where(trend => trend != null
          && String.Equals(trend.Platform, "Exchange", StringComparison.OrdinalIgnoreCase)
          && !String.IsNullOrWhiteSpace(trend.Name)
          && (trend.DisplayOnMarketAnalyzerList
            || (Analytics?.Trends != null
              && Analytics.Trends.TryGetValue(trend.Name, out MarketTrendAnalyticsMonitorTrend published)
              && published?.AssetMetrics != null
              && published.AssetMetrics.Values.Any(values => values != null && values.Count > 0))))
        .ToList();

      // An acquired asset can have computed data without being a trading pair
      // in LastRuntimeSummary. Preserve both sources without inventing values.
      HashSet<string> markets = new HashSet<string>(
        Summary?.MarketSummary?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
      if (Analytics?.Trends != null)
      {
        foreach (MarketTrend trend in AssetTableTrends)
        {
          if (!Analytics.Trends.TryGetValue(trend.Name, out MarketTrendAnalyticsMonitorTrend published)
            || published?.AssetMetrics == null)
            continue;
          foreach (var asset in published.AssetMetrics)
          {
            if (!String.IsNullOrWhiteSpace(asset.Key) && asset.Value != null && asset.Value.Count > 0)
              markets.Add(asset.Key);
          }
        }
      }
      AssetTableMarkets = markets.OrderBy(market => market, StringComparer.OrdinalIgnoreCase).ToList();

      if (Analytics?.Trends == null || Analytics.Trends.Count == 0 || AssetTableTrends.Count == 0)
        return;

      MarketTrend[] displayedTrends = AssetTableTrends.ToArray();
      MarketTrendAnalyticsMonitorTrend[] snapshots = displayedTrends.Select(trend =>
      {
        Analytics.Trends.TryGetValue(trend.Name, out MarketTrendAnalyticsMonitorTrend snapshot);
        return snapshot;
      }).ToArray();

      // Every published per-asset metric is eligible for display, including
      // values calculated as global prerequisites and unregistered metric keys.
      // This does not initiate new calculations or data acquisition.
      string[][] availableAssetMetrics = snapshots.Select(snapshot =>
        snapshot?.AssetMetrics == null ? Array.Empty<string>() :
          snapshot.AssetMetrics.Values
            .Where(features => features != null)
            .SelectMany(features => features.Keys)
            .Where(metric => !String.IsNullOrWhiteSpace(metric))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(metric => metric, StringComparer.OrdinalIgnoreCase)
            .ToArray()).ToArray();
      string[] metrics = availableAssetMetrics.SelectMany(items => items)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      if (metrics.Length == 0)
        return;

      foreach (string market in AssetTableMarkets)
      {
        List<InlineAssetMetricRow> rows = new List<InlineAssetMetricRow>();
        foreach (string metric in metrics)
        {
          InlineAssetMetricRow row = new InlineAssetMetricRow
          {
            Label = MetricTitle(metric),
            Description = MetricTooltip(metric)
          };
          bool hasApplicableTrend = false;

          for (int index = 0; index < displayedTrends.Length; index++)
          {
            MarketTrendAnalyticsMonitorTrend snapshot = snapshots[index];
            if (!availableAssetMetrics[index].Contains(metric, StringComparer.OrdinalIgnoreCase)
              || snapshot == null || snapshot.AssetMetrics == null
              || !snapshot.AssetMetrics.TryGetValue(market, out Dictionary<string, FeatureValueSnapshot> marketMetrics)
              || marketMetrics == null || !marketMetrics.TryGetValue(metric, out FeatureValueSnapshot feature))
            {
              row.Cells.Add(null);
              continue;
            }

            hasApplicableTrend = true;

            row.Cells.Add(new InlineAssetMetricCell
            {
              Value = FormatInlineAssetMetric(metric, feature),
              ColorClass = InlineAssetMetricColor(metric, feature),
              Tooltip = feature == null
                ? "Metric was calculated but no value was published for this MarketTrend."
                : MetricFeatureTooltip(snapshot, metric, feature)
            });
          }

          if (hasApplicableTrend)
          {
            rows.Add(row);
          }
        }

        if (rows.Count > 0)
        {
          InlineAssetMetricRows[market] = rows;
        }
      }

      // Escapes HTML-sensitive characters when embedded inside the Razor script tag.
      InlineAssetMetricRowsJson = JsonConvert.SerializeObject(InlineAssetMetricRows,
        new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeHtml });
    }

    public string InlineAssetMetricColor(string metric, FeatureValueSnapshot feature)
    {
      if (feature == null || !feature.IsValid || feature.IsStale || !feature.Value.HasValue
        || !Double.IsFinite(feature.Value.Value))
      {
        return "text-muted";
      }

      // Price-path directness is nondirectional; do not color it as a buy/sell signal.
      if (metric == MarketTrendMetrics.PricePathEfficiency) return "";
      // Volume-expansion multiples are neutral at 1.0; signed metrics at zero.
      double neutralValue = metric == MarketTrendMetrics.VolumeExpansion ? 1.0
        : metric == MarketTrendMetrics.TakerBuyRatio ? 0.5 : 0.0;
      return feature.Value.Value > neutralValue ? "text-success"
        : feature.Value.Value < neutralValue ? "text-danger" : "text-muted";
    }

    public string FormatInlineAssetMetric(string metric, FeatureValueSnapshot feature)
    {
      if (feature == null || !feature.IsValid || feature.IsStale || !feature.Value.HasValue
        || !Double.IsFinite(feature.Value.Value))
      {
        return "--";
      }

      double value = feature.Value.Value;
      if (metric == MarketTrendMetrics.PricePathEfficiency ||
          metric == MarketTrendMetrics.CorrelationToBTC || TakerFlowFeatureEngine.IsMetric(metric))
      {
        return value.ToString("0.0000", CultureInfo.InvariantCulture);
      }
      if (metric == MarketTrendMetrics.FundingRate || metric == MarketTrendMetrics.FundingSum)
      {
        return value.ToString("+0.000000;-0.000000;0.000000", CultureInfo.InvariantCulture) + "%";
      }
      return FormatMetric(metric, feature);
    }

    public string GlobalMetricColorClass(string metric, FeatureValueSnapshot feature)
    {
      if (BreadthExtremeHistory.IsMetric(metric)) return "";
      if (metric == MarketTrendMetrics.MedianPricePathEfficiency) return "";
      if (metric == MarketTrendMetrics.MedianTakerBuyRatio)
      {
        if (feature == null || !feature.IsValid || feature.IsStale ||
            !feature.Value.HasValue || !Double.IsFinite(feature.Value.Value) ||
            feature.Value.Value == 0.5)
          return "text-muted";
        return feature.Value.Value > 0.5 ? "text-success" : "text-danger";
      }
      // Breadth and dispersion alone are not directional confirmation.
      if (metric == MarketTrendMetrics.BuyerDominanceBreadth ||
          metric == MarketTrendMetrics.StrongBuyerDominanceBreadth ||
          metric == MarketTrendMetrics.TakerImbalanceDispersion)
        return "";
      if (metric == MarketTrendMetrics.PositiveFundingBreadth ||
          metric == MarketTrendMetrics.NegativeFundingBreadth ||
          metric == MarketTrendMetrics.ExtremePositiveFundingBreadth ||
          metric == MarketTrendMetrics.ExtremeNegativeFundingBreadth)
      {
        if (feature == null || !feature.IsValid || feature.IsStale ||
            !feature.Value.HasValue || !Double.IsFinite(feature.Value.Value) ||
            feature.Value.Value == 0)
          return "text-muted";
        return metric == MarketTrendMetrics.PositiveFundingBreadth ||
          metric == MarketTrendMetrics.ExtremePositiveFundingBreadth
          ? "text-success" : "text-danger";
      }
      return "text-autocolor";
    }

    public FeatureValueSnapshot GetGlobalMetric(MarketTrendAnalyticsMonitorTrend trend, string metric)
    {
      if (trend?.MarketMetrics == null)
      {
        return null;
      }

      trend.MarketMetrics.TryGetValue(metric, out FeatureValueSnapshot feature);
      return feature;
    }

    public string FormatMetric(string metric, FeatureValueSnapshot feature)
    {
      if (feature == null || !feature.IsValid || feature.IsStale || !feature.Value.HasValue)
      {
        return "--";
      }

      if (metric == MarketTrendMetrics.BreadthExtremeDirection)
        return feature.Value.Value > 0 ? "High" : feature.Value.Value < 0 ? "Low" : "None";
      if (BreadthExtremeHistory.IsMetric(metric))
        return feature.Value.Value.ToString("0", CultureInfo.InvariantCulture) + " min";
      if (metric == MarketTrendMetrics.MedianFundingRate)
      {
        return feature.Value.Value.ToString("+0.000000;-0.000000;0.000000",
          CultureInfo.InvariantCulture) + "%";
      }
      if (metric == MarketTrendMetrics.MedianTakerBuyRatio ||
          metric == MarketTrendMetrics.MedianPricePathEfficiency ||
          metric == MarketTrendMetrics.TakerImbalanceDispersion)
      {
        return feature.Value.Value.ToString("0.0000", CultureInfo.InvariantCulture);
      }

      bool isReturnDifference = metric.Equals(MarketTrendMetrics.MeanMedianSpread, StringComparison.OrdinalIgnoreCase)
        || metric.Equals(MarketTrendMetrics.Concentration, StringComparison.OrdinalIgnoreCase);
      bool isCorrelation = metric.Equals(MarketTrendMetrics.MeanCorrelationToBTC, StringComparison.OrdinalIgnoreCase)
        || metric.Equals(MarketTrendMetrics.MedianCorrelationToBTC, StringComparison.OrdinalIgnoreCase);
      string format = isCorrelation ? "0.0000" : isReturnDifference ? "+#,#0.00;-#,#0.00;0.00" : "#,#0.00";
      string unit = MarketTrendMetricTriggerResolver.GetUnit(metric);
      return feature.Value.Value.ToString(format, new System.Globalization.CultureInfo("en-US")) + unit;
    }

    public string FormatTimeframe(int trendMinutes)
    {
      if (trendMinutes <= 0)
      {
        return "0m";
      }

      int remainingMinutes = trendMinutes;
      int days = remainingMinutes / 1440;
      remainingMinutes %= 1440;
      int hours = remainingMinutes / 60;
      int minutes = remainingMinutes % 60;

      List<string> parts = new List<string>();
      if (days > 0)
      {
        parts.Add(days + "d");
      }
      if (hours > 0)
      {
        parts.Add(hours + "h");
      }
      if (minutes > 0)
      {
        parts.Add(minutes + "m");
      }

      return parts.Count > 0 ? String.Join(" ", parts) : "0m";
    }

    public string MetricTitle(string metric)
    {
      return metric switch
      {
        MarketTrendMetrics.PriceTrend => "Price Trend",
        MarketTrendMetrics.MedianPriceTrend => "Median Price Trend",
        MarketTrendMetrics.PricePathEfficiency => "Price Path Efficiency",
        MarketTrendMetrics.MedianPricePathEfficiency => "Median Price Path Efficiency",
        MarketTrendMetrics.MeanMedianSpread => "Mean-Median Spread",
        MarketTrendMetrics.Breadth => "Positive Breadth",
        MarketTrendMetrics.BreadthExtremeDirection => "Latest extreme",
        MarketTrendMetrics.BreadthExtremeAgeMinutes => "Extreme age",
        MarketTrendMetrics.BreadthLowAgeMinutes => "Low age",
        MarketTrendMetrics.BreadthHighAgeMinutes => "High age",
        MarketTrendMetrics.Dispersion => "Dispersion",
        MarketTrendMetrics.Concentration => "Top10 Return Advantage",
        MarketTrendMetrics.MedianATRP => "Median ATRP",
        MarketTrendMetrics.VolatilityBreadth => "Volatility Breadth",
        MarketTrendMetrics.MedianVolumeExpansion => "Median Volume Expansion",
        MarketTrendMetrics.VolumeExpansionBreadth => "Volume Breadth",
        MarketTrendMetrics.StrongVolumeExpansionBreadth => "Strong Volume Breadth",
        MarketTrendMetrics.VolumeConcentration => "Volume HHI",
        MarketTrendMetrics.TopNVolumeShare => "Top N Volume Share",
        MarketTrendMetrics.BTCVolumeShare => "BTC Volume Share",
        MarketTrendMetrics.BTCETHVolumeShare => "BTC+ETH Volume Share",
        MarketTrendMetrics.MeanCorrelationToBTC => "Mean BTC Correlation",
        MarketTrendMetrics.MedianCorrelationToBTC => "Median BTC Correlation",
        MarketTrendMetrics.RelativeStrengthMarket => "Strength vs Market",
        MarketTrendMetrics.RelativeStrengthBTC => "Strength vs BTC",
        MarketTrendMetrics.ATRP => "ATRP",
        MarketTrendMetrics.VolumeExpansion => "Volume Expansion",
        MarketTrendMetrics.CorrelationToBTC => "BTC Correlation",
        MarketTrendMetrics.FundingRate => "Funding Rate",
        MarketTrendMetrics.FundingSum => "Funding Sum",
        MarketTrendMetrics.MedianFundingRate => "Median Funding Rate",
        MarketTrendMetrics.PositiveFundingBreadth => "Positive Funding Breadth",
        MarketTrendMetrics.NegativeFundingBreadth => "Negative Funding Breadth",
        MarketTrendMetrics.ExtremePositiveFundingBreadth => "Extreme Positive Funding Breadth",
        MarketTrendMetrics.ExtremeNegativeFundingBreadth => "Extreme Negative Funding Breadth",
        MarketTrendMetrics.TakerBuyRatio => "Taker Buy Ratio",
        MarketTrendMetrics.TakerImbalance => "Taker Imbalance",
        MarketTrendMetrics.MedianTakerBuyRatio => "Median Taker Buy Ratio",
        MarketTrendMetrics.BuyerDominanceBreadth => "Buyer Dominance Breadth",
        MarketTrendMetrics.StrongBuyerDominanceBreadth => "Strong Buyer Dominance Breadth",
        MarketTrendMetrics.TakerImbalanceDispersion => "Taker Imbalance Dispersion",
        _ => metric
      };
    }

    public string GlobalMetricSubheading(string metric)
    {
      return metric switch
      {
        MarketTrendMetrics.Breadth => "Breadth",
        MarketTrendMetrics.Concentration => "Concentration",
        MarketTrendMetrics.MedianVolumeExpansion => "Median Expansion",
        MarketTrendMetrics.VolumeExpansionBreadth => "Expansion Breadth",
        MarketTrendMetrics.StrongVolumeExpansionBreadth => "Strong Expansion Breadth",
        MarketTrendMetrics.MeanCorrelationToBTC => "Mean Correlation",
        MarketTrendMetrics.MedianCorrelationToBTC => "Median Correlation",
        _ => MetricTitle(metric)
      };
    }

    public string MetricTooltip(string metric)
    {
      return metric switch
      {
        MarketTrendMetrics.BreadthExtremeDirection => "Latest strict high (+1) or low (−1) of this trend’s breadth against its configured lookback. Ties leave the clock unchanged. None (0) means a complete comparison is available but no event has occurred.",
        MarketTrendMetrics.BreadthExtremeAgeMinutes => "Minutes since the latest strict breadth high or low. Zero means this close. Ages are unavailable until the first qualifying event.",
        MarketTrendMetrics.BreadthLowAgeMinutes => "Minutes since the last strict breadth low. A later high or an equal reading leaves the low’s clock running.",
        MarketTrendMetrics.BreadthHighAgeMinutes => "Minutes since the last strict breadth high. A later low or an equal reading leaves the high’s clock running.",
        MarketTrendMetrics.PriceTrend => "Arithmetic mean percentage price change of valid markets over this MarketTrend timeframe, calculated from normalized closed-candle data. Blank Metrics uses normalized PriceTrend. TrendThreshold excludes price outliers from this mean only, not from the other metrics. Fiat mode converts quote-denominated returns using synchronized quote/USDT prices.",
        MarketTrendMetrics.MedianPriceTrend => "Median percentage price change of valid markets over this MarketTrend timeframe. The median is resistant to a small number of extreme movers.",
        MarketTrendMetrics.PricePathEfficiency => "Dimensionless 0–1 directness of an asset\'s closed-candle price path over the configured rolling MarketTrend duration; direction comes from PriceTrend. Fully closed, contiguous sources are required; a flat or too-short path is unavailable. Fiat mode uses aligned converted prices.",
        MarketTrendMetrics.MedianPricePathEfficiency => "Equal-market median of valid asset PricePathEfficiency for the exact eligible global cohort; requires at least 90% source coverage. Nondirectional and not comparable across different durations without separate context.",
        MarketTrendMetrics.MeanMedianSpread => "Unfiltered arithmetic mean return minus MedianPriceTrend for the same market population and timeframe. Positive values mean upside outliers are pulling the mean above the median; negative values mean downside outliers are pulling it below the median. Displayed as a signed % for readability; mathematically this is an absolute difference between percentage returns.",
        MarketTrendMetrics.Breadth => "Percentage of valid markets with a price change greater than 0 over this MarketTrend timeframe.",
        MarketTrendMetrics.Dispersion => "Population standard deviation of valid market price changes over this MarketTrend timeframe. Displayed as a percentage magnitude.",
        MarketTrendMetrics.Concentration => "Mean return of the Top10 markets ranked by trailing MarketTrend-duration quote volume minus the mean return of the remaining MarketTrend universe. Ranking and returns share the same normalized 5-minute endpoint; complete population coverage is required. Displayed as a signed %; mathematically this is an absolute difference between percentage returns.",
        MarketTrendMetrics.MedianATRP => "Median ATRP across global eligible markets; 90% coverage.",
        MarketTrendMetrics.VolatilityBreadth => "Percent of valid markets whose ATRP exceeds configured ATRPBreadthThreshold; 90% coverage.",
        MarketTrendMetrics.MedianVolumeExpansion => "Median VolumeExpansion ratio among valid global markets; 90% coverage.",
        MarketTrendMetrics.VolumeExpansionBreadth => "Percent of valid markets whose volume expansion exceeds VolumeExpansionBreadthThreshold.",
        MarketTrendMetrics.StrongVolumeExpansionBreadth => "Percent of valid markets whose volume expansion exceeds StrongVolumeExpansionThreshold.",
        MarketTrendMetrics.VolumeConcentration => "HHI of quote-volume shares in the latest complete trend period multiplied by 100; complete global population required.",
        MarketTrendMetrics.TopNVolumeShare => "TopNVolumeCount ranked-market share of latest complete MarketTrend-duration quote volume, percent; complete global population required.",
        MarketTrendMetrics.BTCVolumeShare => "BTC quote-volume share of the complete eligible global universe in latest complete trend period, percent.",
        MarketTrendMetrics.BTCETHVolumeShare => "Combined BTC and ETH quote-volume share of complete eligible global universe in latest complete trend period, percent.",
        MarketTrendMetrics.MeanCorrelationToBTC => "Arithmetic mean of valid BTC correlation coefficients across the selected global population; at least 90% coverage. BTC is included only when it belongs to that population. Unitless coefficient.",
        MarketTrendMetrics.MedianCorrelationToBTC => "Median of valid BTC correlation coefficients across the selected global population; at least 90% coverage. BTC is included only when it belongs to that population. Unitless coefficient.",
        MarketTrendMetrics.FundingRate => "Latest regular funding settlement in the funding lookback, as a percentage. Missing regular settlements remain unavailable.",
        MarketTrendMetrics.FundingSum => "Sum of regular funding settlements in the funding lookback, as a percentage. Unverified history remains unavailable.",
        MarketTrendMetrics.MedianFundingRate => "Median latest source-verified Regular funding rate among the exact selected global population, in percentage points. Requires at least 90% market coverage.",
        MarketTrendMetrics.PositiveFundingBreadth => "Percent of markets with strictly positive latest valid Regular funding rates among valid global markets; zero is neutral. Requires 90% eligible-market coverage.",
        MarketTrendMetrics.NegativeFundingBreadth => "Percent of markets with strictly negative latest valid Regular funding rates among valid global markets; zero is neutral. Requires 90% eligible-market coverage.",
        MarketTrendMetrics.ExtremePositiveFundingBreadth => "Percent of valid global markets whose latest verified Regular funding rate is at or above the configured ExtremePositiveFundingThreshold (positive percentage points; default +0.05%). Requires at least 90% coverage of the frozen global population.",
        MarketTrendMetrics.ExtremeNegativeFundingBreadth => "Percent of valid global markets whose latest verified Regular funding rate is at or below the configured ExtremeNegativeFundingThreshold (negative percentage points; default -0.05%). Requires at least 90% coverage of the frozen global population.",
        MarketTrendMetrics.TakerBuyRatio => "Taker-buy quote volume divided by total quote volume summed over the latest exact complete MarketTrend-duration UTC period. Range 0–1; 0.5 is balanced. Missing or invalid history remains unavailable.",
        MarketTrendMetrics.TakerImbalance => "Twice TakerBuyRatio minus one, using exactly the same volume-weighted closed MarketTrend period. Range -1 to +1; zero is balanced. Not an independent data source from TakerBuyRatio.",
        MarketTrendMetrics.MedianTakerBuyRatio => "Equal-market median of each valid asset's quote-volume-weighted TakerBuyRatio (0–1). Balanced is 0.5. Requires 90% source-verified global coverage.",
        MarketTrendMetrics.BuyerDominanceBreadth => "Percent of valid global markets with TakerBuyRatio strictly above 0.5. Exact balance is neutral. Requires 90% source-verified coverage.",
        MarketTrendMetrics.StrongBuyerDominanceBreadth => "Percent of valid global markets with TakerBuyRatio at or above StrongBuyerDominanceThreshold (default 0.60). Requires 90% source-verified coverage.",
        MarketTrendMetrics.TakerImbalanceDispersion => "Cross-sectional population standard deviation of already-calculated per-asset TakerImbalance values (0–1). Measures polarization, not direction; every valid market has equal weight. Requires 90% source-verified coverage.",
        _ => metric
      };
    }

    private string MetricFeatureTooltip(MarketTrendAnalyticsMonitorTrend trend, string metric, FeatureValueSnapshot feature)
    {
      string detail = FeatureTooltip(feature);
      if (trend == null || feature == null || !FuturesFundingFeatureEngine.IsSettledMetric(metric)) return detail;
      int minutes = trend.FundingLookbackMinutes ?? trend.TrendMinutes;
      string age = "";
      if (feature.SourceDataTimestampUtc is DateTimeOffset source && feature.CalculatedAtUtc >= source)
      {
        bool aggregate = FuturesFundingFeatureEngine.IsGlobalMetric(metric) || ContextualMarketMetrics.IsGlobalFunding(metric);
        age = (aggregate ? "Oldest contributing settlement" : "Latest settlement") +
          " was " + (int)(feature.CalculatedAtUtc - source).TotalMinutes + "m old at analysis. ";
      }
      return "Settled funding lookback " + minutes + "m. " + age + detail;
    }

    public string GlobalFeatureTooltip(MarketTrendAnalyticsMonitorTrend trend, string metric, FeatureValueSnapshot feature)
    {
      string detail = MetricFeatureTooltip(trend, metric, feature);
      if (feature == null || !BreadthExtremeHistory.IsMetric(metric)) return detail;
      string basis = trend?.HistoryRequirements?.FirstOrDefault(r => r.Metric == metric)?.Basis;
      return String.IsNullOrWhiteSpace(basis) ? detail : basis + " " + detail;
    }

    public string FeatureTooltip(FeatureValueSnapshot feature)
    {
      if (feature == null)
      {
        return "Metric is not enabled for this MarketTrend.";
      }
      if (!feature.IsValid)
      {
        return String.IsNullOrWhiteSpace(feature.InvalidReason) ? "Metric is unavailable." : feature.InvalidReason;
      }
      if (feature.IsStale)
      {
        return "Metric is stale.";
      }

      return "Sample count: " + feature.SampleCount +
        (feature.SourceDataTimestampUtc.HasValue
          ? ". Source: " + feature.SourceDataTimestampUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
          : "");
    }

    private void LoadMarketTrendAnalytics()
    {
      string path = Path.Combine(PTMagicBasePath, Constants.PTMagicPathData, MarketTrendAnalyticsSnapshotFileName);
      if (!System.IO.File.Exists(path))
      {
        AnalyticsLoadError = "No MarketTrend analytics snapshot has been written yet. Run the Analyzer with one or more MarketTrend Metrics enabled.";
        return;
      }

      try
      {
        MarketTrendAnalyticsMonitorSnapshot snapshot = JsonConvert.DeserializeObject<MarketTrendAnalyticsMonitorSnapshot>(System.IO.File.ReadAllText(path));
        if (snapshot != null)
        {
          Analytics = snapshot;
        }
      }
      catch (Exception ex)
      {
        AnalyticsLoadError = "Unable to read MarketTrendAnalytics.json: " + ex.Message;
      }
    }


    public void OnGet()
    {
      base.Init();
      BindData();
    }

    private readonly HashSet<string> _incompatibleTrends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool IsIncompatibleTrend(string name) => _incompatibleTrends.Contains(name ?? "");

    private void BindData()
    {
      PTData = this.PtDataObject;
      MiscData = this.PTData.Misc;  
      MarketTrends = PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends.OrderBy(mt => mt.TrendMinutes).ThenByDescending(mt => mt.Platform).ToList();

      _incompatibleTrends.Clear();
      foreach (var issue in MarketTrendTimeframe.GetIssues(PTMagicConfiguration.AnalyzerSettings))
        _incompatibleTrends.Add(issue.TrendName);

      if (PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceFutures", StringComparison.InvariantCultureIgnoreCase))
      {
        // The Analyzer already enforces Futures eligibility before writing
        // LastRuntimeSummary.MarketSummary. Do not filter these markets again:
        // the Monitor runs in a separate process and its classification cache
        // can be empty, which would incorrectly hide every asset row.
        LoadMarketUnderlyingTypes();
      }

      // Load available analytics for any Exchange MarketTrend. Monitoring
      // must not be gated on which metrics were selected for trading triggers.
      if (MarketTrends.Any(trend => trend != null &&
          String.Equals(trend.Platform, "Exchange", StringComparison.OrdinalIgnoreCase)))
      {
        LoadMarketTrendAnalytics();
        if (Analytics?.Trends != null)
          foreach (var name in _incompatibleTrends) Analytics.Trends.Remove(name);
      }

      BuildInlineAssetMetricRows();
      BuildMarketTrendChartData();
    }

    public string GetMarketUnderlyingType(string market)
    {
      if (String.IsNullOrWhiteSpace(market))
      {
        return "";
      }

      return MarketUnderlyingTypes.TryGetValue(market, out string underlyingType) ? underlyingType : "";
    }

    private void LoadMarketUnderlyingTypes()
    {
      string metadataPath = Path.Combine(PTMagicBasePath, Constants.PTMagicPathData, Constants.PTMagicPathExchange, "BinanceFuturesMarketMetadata.json");
      if (!System.IO.File.Exists(metadataPath))
      {
        return;
      }

      try
      {
        List<BinanceFuturesMarketMetadata> metadata = JsonConvert.DeserializeObject<List<BinanceFuturesMarketMetadata>>(System.IO.File.ReadAllText(metadataPath));
        if (metadata == null)
        {
          return;
        }

        MarketUnderlyingTypes = metadata
          .Where(item => item != null && !String.IsNullOrWhiteSpace(item.Symbol))
          .GroupBy(item => item.Symbol, StringComparer.InvariantCultureIgnoreCase)
          .ToDictionary(group => group.Key, group => group.Last().UnderlyingType ?? "", StringComparer.InvariantCultureIgnoreCase);
      }
      catch
      {
        MarketUnderlyingTypes = new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase);
      }
    }

    private void BuildMarketTrendChartData()
    {
        List<string> trendChartData = new List<string>();
        if (MarketTrends.Count > 0)
        {
        
            int mtIndex = 0;
            foreach (MarketTrend mt in MarketTrends)
            {
                if (mt.DisplayGraph && !IsIncompatibleTrend(mt.Name))
                {
                    string lineColor = mtIndex < Constants.ChartLineColors.Length
                        ? Constants.ChartLineColors[mtIndex]
                        : Constants.ChartLineColors[mtIndex - 20];

                    if (Summary.MarketTrendChanges.ContainsKey(mt.Name))
                    {
                        List<MarketTrendChange> marketTrendChangeSummaries = Summary.MarketTrendChanges[mt.Name];

                        if (marketTrendChangeSummaries.Count > 0)
                        {
                            List<string> trendValues = new List<string>();

                            // Sort marketTrendChangeSummaries by TrendDateTime
                            marketTrendChangeSummaries = marketTrendChangeSummaries.OrderBy(m => m.TrendDateTime).ToList();

                            // Get trend ticks for chart
                            TimeSpan offset;
                            bool isNegative = MiscData.TimeZoneOffset.StartsWith("-");
                            string offsetWithoutSign = MiscData.TimeZoneOffset.TrimStart('+', '-');

                            if (!TimeSpan.TryParse(offsetWithoutSign, out offset))
                            {
                                offset = TimeSpan.Zero; // If offset is invalid, set it to zero
                            }

                            DateTime currentDateTime = DateTime.UtcNow;
                            DateTime startDateTime = currentDateTime.AddHours(-PTMagicConfiguration.GeneralSettings.Monitor.GraphMaxTimeframeHours);
                            DateTime endDateTime = currentDateTime;

                            // Ensure startDateTime doesn't exceed the available data
                            DateTime earliestTrendDateTime = marketTrendChangeSummaries.Min(mtc => mtc.TrendDateTime);
                            startDateTime = startDateTime > earliestTrendDateTime ? startDateTime : earliestTrendDateTime;
                            DataHours = (currentDateTime - earliestTrendDateTime).TotalHours;

                            // Cache the result of SplitCamelCase(mt.Name)
                            string splitCamelCaseName = SystemHelper.SplitCamelCase(mt.Name);

                            for (DateTime tickTime = startDateTime; tickTime <= endDateTime; tickTime = tickTime.AddMinutes(PTMagicConfiguration.GeneralSettings.Monitor.GraphIntervalMinutes))
                            {
                                // Use binary search to find the range of items that match the condition
                                int index = marketTrendChangeSummaries.BinarySearch(new MarketTrendChange { TrendDateTime = tickTime }, Comparer<MarketTrendChange>.Create((x, y) => x.TrendDateTime.CompareTo(y.TrendDateTime)));
                                if (index < 0) index = ~index;
                                if (index < marketTrendChangeSummaries.Count)
                                {
                                    MarketTrendChange mtc = marketTrendChangeSummaries[index];
                                    if (Double.IsInfinity(mtc.TrendChange)) mtc.TrendChange = 0;

                                    // Adjust tickTime to the desired timezone before converting to string
                                    DateTime adjustedTickTime = tickTime.Add(isNegative ? -offset : offset);
                                    trendValues.Add("{ x: new Date('" + adjustedTickTime.ToString("yyyy-MM-ddTHH:mm:ss").Replace(".", ":") + "'), y: " + mtc.TrendChange.ToString("0.00", CultureInfo.InvariantCulture) + "}");
                                }
                            }

                            // Add most recent tick
                            MarketTrendChange latestMtc = marketTrendChangeSummaries.Last();
                            if (Double.IsInfinity(latestMtc.TrendChange)) latestMtc.TrendChange = 0;

                            // Adjust latestMtc.TrendDateTime to the desired timezone before converting to string
                            DateTime adjustedLatestTrendDateTime = latestMtc.TrendDateTime.Add(isNegative ? -offset : offset);
                            trendValues.Add("{ x: new Date('" + adjustedLatestTrendDateTime.ToString("yyyy-MM-ddTHH:mm:ss").Replace(".", ":") + "'), y: " + latestMtc.TrendChange.ToString("0.00", CultureInfo.InvariantCulture) + "}");

                            // Use cached splitCamelCaseName
                            trendChartData.Add("{ key: '" + splitCamelCaseName + "', color: '" + lineColor + "', values: [" + string.Join(",\n", trendValues) + "] }");
                            mtIndex++;
                        }
                    }
                }
            }
        }
        TrendChartDataJSON = "[" + string.Join(",", trendChartData) + "]";
    }
  }
}
