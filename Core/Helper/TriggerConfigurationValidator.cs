using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;

namespace Core.Helper
{
  /// <summary>
  /// Validates the identities and expressions that must be resolved before a
  /// raid can make a decision. Metric availability/scope is deliberately a
  /// diagnostic warning: an invalid requested metric remains Unavailable in
  /// the runtime, including intentional TestMode diagnostic configurations.
  /// </summary>
  public static class TriggerConfigurationValidator
  {
    public static IReadOnlyList<string> Validate(AnalyzerSettings settings)
    {
      List<string> errors = new List<string>();
      if (settings?.MarketAnalyzer?.MarketTrends == null)
      {
        errors.Add("MarketAnalyzer.MarketTrends is required.");
        return errors;
      }

      if (!MarketTrendTimeframe.IsSupportedSource(settings.MarketAnalyzer.CandleIntervalMinutes))
        errors.Add("MarketAnalyzer.CandleIntervalMinutes must be 3 or 5; configured value: " +
          settings.MarketAnalyzer.CandleIntervalMinutes + ".");

      Dictionary<string, MarketTrend> trends = new Dictionary<string, MarketTrend>(StringComparer.OrdinalIgnoreCase);
      foreach (MarketTrend trend in settings.MarketAnalyzer.MarketTrends)
      {
        if (trend == null || String.IsNullOrWhiteSpace(trend.Name))
        {
          errors.Add("Every MarketTrend must have a nonempty Name.");
        }
        else if (!trends.TryAdd(trend.Name, trend))
        {
          errors.Add("Duplicate MarketTrend name '" + trend.Name + "' (names are case-insensitive).");
        }
        if (trend != null) ValidateMetricParameters(trend, errors);
        if (trend?.FundingLookbackMinutes is int minutes)
        {
          if (minutes <= 0)
            errors.Add("MarketTrend '" + trend.Name + "' FundingLookbackMinutes must be positive whole minutes or omitted.");
          // The shared funding collector cannot query a range beginning before Unix time.
          else if (2L * minutes + trend.TrendMinutes > Int32.MaxValue || !FundingRangeSupported(trend, settings))
            errors.Add("MarketTrend '" + trend.Name + "' FundingLookbackMinutes including any DeltaLookbackMinutes exceeds the supported funding history range.");
        }
      }

      if (settings.GlobalSettings == null)
      {
        errors.Add("GlobalSettings is required.");
      }
      else
      {
        if (!settings.GlobalSettings.Any(setting => setting != null && setting.SettingName != null
          && setting.SettingName.IndexOf("default", StringComparison.OrdinalIgnoreCase) >= 0))
          errors.Add("GlobalSettings must contain a default fallback setting (a SettingName containing 'default').");
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GlobalSetting setting in settings.GlobalSettings)
        {
          if (!CheckSettingName(setting?.SettingName, "GlobalSetting", names, errors)) continue;
          if (String.Equals(setting.SettingName.Trim(), "TEMPLATE", StringComparison.OrdinalIgnoreCase))
            errors.Add("TEMPLATE is reserved for shared preset files. Use UseTemplate on a Global instead.");
          string context = "GlobalSetting '" + setting.SettingName + "'";
          PairsMetricFormula.Validate(context, true, setting.PairsProperties, setting.DCAProperties,
            setting.IndicatorsProperties, trends, settings.HeldMarketDefense?.Count > 0 ? settings.HeldMarketDefenseProperty : null, errors);
          if (setting.Triggers == null)
          {
            errors.Add(context + " must have a Triggers array (empty is allowed for the default).");
            continue;
          }
          ValidateTriggers(setting.Triggers, setting.TriggerConnection, context, true, settings.MarketAnalyzer.CandleIntervalMinutes, trends, errors);
        }
      }

      if (settings.HeldMarketDefense?.Count > 0)
      {
        if (!System.Text.RegularExpressions.Regex.IsMatch(settings.HeldMarketDefenseProperty ?? "",
            @"^GLOBAL_[A-Z]+_FORMULA$"))
          errors.Add("HeldMarketDefenseProperty must identify a numeric GLOBAL formula in PAIRS.");
        HashSet<int> levels = new HashSet<int>();
        foreach (HeldMarketDefenseRule rule in settings.HeldMarketDefense)
        {
          if (rule == null || rule.Level < 1 || rule.Level > 2 || !levels.Add(rule.Level))
          {
            errors.Add("HeldMarketDefense requires distinct levels 1 or 2.");
            continue;
          }
          if (rule.Triggers == null || rule.Triggers.Count == 0)
            errors.Add("HeldMarketDefense level " + rule.Level + " requires market evidence.");
          else
            ValidateTriggers(rule.Triggers, rule.TriggerConnection, "HeldMarketDefense level " + rule.Level, true,
              settings.MarketAnalyzer.CandleIntervalMinutes, trends, errors);
        }
      }

      if (settings.SingleMarketSettings == null)
      {
        errors.Add("SingleMarketSettings is required (use an empty array when unused).");
      }
      else
      {
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < settings.SingleMarketSettings.Count; i++)
        {
          var setting = settings.SingleMarketSettings[i];
          if (setting != null) ValidateFallback(setting, settings.SingleMarketSettings.ElementAtOrDefault(i + 1), errors);
          if (!CheckSettingName(setting?.SettingName, "SingleMarketSetting", names, errors)) continue;
          string context = "SingleMarketSetting '" + setting.SettingName + "'";
          PairsMetricFormula.Validate(context, false, setting.PairsProperties, setting.DCAProperties,
            setting.IndicatorsProperties, trends, null, errors);
          if (setting.Triggers == null)
          {
            errors.Add(context + " must have a Triggers array.");
          }
          else
          {
            ValidateTriggers(setting.Triggers, setting.TriggerConnection, context, false, settings.MarketAnalyzer.CandleIntervalMinutes, trends, errors);
          }

          // Null OffTriggers historically means no persistent off-condition.
          if (setting.OffTriggers == null || setting.OffTriggers.Count == 0) continue;
          bool customOff = !IsSimpleConnection(setting.OffTriggerConnection);
          int beforeOff = errors.Count;
          HashSet<string> offTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
          for (int index = 0; index < setting.OffTriggers.Count; index++)
          {
            OffTrigger trigger = setting.OffTriggers[index];
            string source = context + " OffTrigger #" + (index + 1);
            if (trigger == null)
            {
              errors.Add(source + " is null.");
              continue;
            }
            CheckTag(trigger.Tag, source, customOff, offTags, errors);
            // Match the actual off-trigger precedence (time, volume, metric).
            bool hasVolume = trigger.Min24hVolume > 0 || trigger.Max24hVolume < Constants.Max24hVolume;
            CheckReference(trigger.MarketTrendName, trigger.Metric, trigger.MarketTrendRelation,
              trigger.DeltaLookbackMinutes, trigger.HoursSinceTriggered <= 0 && !hasVolume, false,
              settings.MarketAnalyzer.CandleIntervalMinutes, source, trends, errors);
          }
          if (errors.Count == beforeOff)
            ValidateConnection(setting.OffTriggerConnection, context + " OffTriggerConnection",
              setting.OffTriggers.Count, offTags, errors);
        }
      }
      return errors.AsReadOnly();
    }

    private static void ValidateFallback(SingleMarketSetting setting, SingleMarketSetting next, List<string> errors)
    {
      if (String.IsNullOrWhiteSpace(setting.IndeterminateFallbackSetting)) return;
      if (!setting.StopProcessWhenTriggered || next == null || !next.StopProcessWhenTriggered
        || !String.Equals(next.SettingName, setting.IndeterminateFallbackSetting, StringComparison.OrdinalIgnoreCase)
        || !String.IsNullOrWhiteSpace(next.IndeterminateFallbackSetting)
        || (setting.OffTriggers?.Count ?? 0) != 0 || (next.OffTriggers?.Count ?? 0) != 0
        || !String.Equals(setting.AllowedMarkets, next.AllowedMarkets, StringComparison.OrdinalIgnoreCase)
        || !String.Equals(setting.IgnoredMarkets, next.IgnoredMarkets, StringComparison.OrdinalIgnoreCase)
        || !String.Equals(setting.AllowedGlobalSettings, next.AllowedGlobalSettings, StringComparison.OrdinalIgnoreCase)
        || !String.Equals(setting.IgnoredGlobalSettings, next.IgnoredGlobalSettings, StringComparison.OrdinalIgnoreCase))
        errors.Add("IndeterminateFallbackSetting on '" + setting.SettingName + "' requires the immediately following same-scope terminal SMS, with no persistent off-triggers or further fallback.");
    }

    public static void ThrowIfInvalid(AnalyzerSettings settings)
    {
      IReadOnlyList<string> errors = Validate(settings);
      if (errors.Count > 0)
      {
        throw new InvalidOperationException("Invalid analyzer trigger configuration:" + Environment.NewLine +
          String.Join(Environment.NewLine, errors.Select(error => "- " + error)));
      }
    }

    /// <summary>
    /// Reports known metric contract problems without converting unavailable
    /// measurements to false or rejecting intentional diagnostic runs.
    /// </summary>
    public static IReadOnlyList<string> GetMetricWarnings(AnalyzerSettings settings)
    {
      List<string> warnings = new List<string>();
      if (settings?.MarketAnalyzer?.MarketTrends == null) return warnings;
      warnings.AddRange(MarketTrendTimeframe.GetIssues(settings).Select(issue => issue.Message));
      if (MarketTrendTimeframe.IsSupportedSource(settings.MarketAnalyzer.CandleIntervalMinutes))
      {
        var interval = MarketTrendTimeframe.SourceInterval(settings.MarketAnalyzer.CandleIntervalMinutes);
        foreach (var trend in settings.MarketAnalyzer.MarketTrends.Where(t => t != null))
        {
          var metrics = MarketTrendMetrics.ParseEnabled(trend);
          if (metrics.Any(m => BreadthExtremeHistory.PeriodSource(m) != null) && BreadthExtremeHistory.PeriodError(trend) is string problem)
            warnings.Add("MarketTrend '" + trend.Name + "' " + problem);
          if (!metrics.Any(BreadthExtremeHistory.IsMetric)) continue;
          string reason = BreadthExtremeHistory.Incompatibility(trend, interval);
          if (reason != null)
            warnings.Add("MarketTrend '" + trend.Name + "' breadth extremes unavailable. " + reason);
          else if (settings.MarketAnalyzer.IntervalMinutes > interval.TotalMinutes)
            warnings.Add("MarketTrend '" + trend.Name + "' breadth extremes require each closed candle. " +
              "IntervalMinutes exceeds CandleIntervalMinutes and can leave gaps in the history. " + (trend.MaxMarkets > 0
                ? "Missing historical turnover ranks cannot be recovered from candles."
                : "Recovery requires complete closed candles for the market group."));
        }
      }
      foreach (GlobalSetting setting in settings.GlobalSettings ?? new List<GlobalSetting>())
      {
        if (setting == null) continue;
        foreach (Trigger trigger in setting.Triggers ?? new List<Trigger>())
        {
          if (trigger != null) AddMetricWarning(settings, trigger.MarketTrendName, trigger.Metric,
            trigger.DeltaLookbackMinutes, true, "GlobalSetting '" + setting.SettingName + "'", warnings);
        }
      }
      foreach (HeldMarketDefenseRule rule in settings.HeldMarketDefense ?? new List<HeldMarketDefenseRule>())
        foreach (Trigger trigger in rule?.Triggers ?? new List<Trigger>())
          if (trigger != null) AddMetricWarning(settings, trigger.MarketTrendName, trigger.Metric,
            trigger.DeltaLookbackMinutes, true, "HeldMarketDefense level " + rule.Level, warnings);
      foreach (SingleMarketSetting setting in settings.SingleMarketSettings ?? new List<SingleMarketSetting>())
      {
        if (setting == null) continue;
        foreach (Trigger trigger in setting.Triggers ?? new List<Trigger>())
        {
          if (trigger != null && trigger.AgeDaysLowerThan <= 0 && trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume)
            AddMetricWarning(settings, trigger.MarketTrendName, trigger.Metric, trigger.DeltaLookbackMinutes, false,
              "SingleMarketSetting '" + setting.SettingName + "'", warnings);
        }
        foreach (OffTrigger trigger in setting.OffTriggers ?? new List<OffTrigger>())
        {
          if (trigger != null && trigger.HoursSinceTriggered <= 0 && trigger.Min24hVolume <= 0 && trigger.Max24hVolume >= Constants.Max24hVolume)
            AddMetricWarning(settings, trigger.MarketTrendName, trigger.Metric, trigger.DeltaLookbackMinutes, false,
              "SingleMarketSetting '" + setting.SettingName + "' OffTrigger", warnings);
        }
      }
      return warnings.AsReadOnly();
    }

    private static void AddMetricWarning(AnalyzerSettings settings, string trendName, string metric,
      int? deltaLookbackMinutes, bool global, string context, List<string> warnings)
    {
      MarketTrend trend = settings.MarketAnalyzer.MarketTrends.FirstOrDefault(item =>
        item != null && String.Equals(item.Name, trendName, StringComparison.OrdinalIgnoreCase));
      if (trend == null) return;
      if (!BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, metric, global, out string error))
      {
        warnings.Add(context + ": " + error + " The requested measurement remains unavailable.");
        return;
      }

      if (deltaLookbackMinutes is not int minutes || minutes <= 0 ||
          !MarketTrendTimeframe.IsSupportedSource(settings.MarketAnalyzer.CandleIntervalMinutes)) return;
      var interval = MarketTrendTimeframe.SourceInterval(settings.MarketAnalyzer.CandleIntervalMinutes);
      metric = MarketTrendMetrics.Normalize(metric);
      if (FuturesFundingFeatureEngine.IsSettledMetric(metric) || MarketTrendTimeframe.Incompatibility(trend, interval) != null)
        return;
      var history = MarketTrendHistoryRequirements.Describe(trend, new[] { metric }, interval, DateTimeOffset.UtcNow,
        settings.MarketAnalyzer.StoreDataMaxHours, deltaLookbacks: new Dictionary<string, int> { [metric] = minutes }).Single();
      if (history.HasAllAlignmentCapacity == false)
        warnings.Add(context + " MarketTrend '" + trendName + "' " + metric +
          " DeltaLookbackMinutes=" + minutes + ". " + history.Diagnostic);
    }

    private static void ValidateTriggers(List<Trigger> triggers, string connection, string context,
      bool global, int sourceMinutes, Dictionary<string, MarketTrend> trends, List<string> errors)
    {
      if (triggers.Count == 0) return;
      bool custom = !IsSimpleConnection(connection);
      HashSet<string> tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      int errorCount = errors.Count;
      for (int index = 0; index < triggers.Count; index++)
      {
        Trigger trigger = triggers[index];
        string source = context + " Trigger #" + (index + 1);
        if (trigger == null)
        {
          errors.Add(source + " is null.");
          continue;
        }
        CheckTag(trigger.Tag, source, custom, tags, errors);
        bool hasVolume = trigger.Min24hVolume > 0 || trigger.Max24hVolume < Constants.Max24hVolume;
        CheckReference(trigger.MarketTrendName, trigger.Metric, trigger.MarketTrendRelation,
          trigger.DeltaLookbackMinutes, global || (!hasVolume && trigger.AgeDaysLowerThan <= 0),
          global, sourceMinutes, source, trends, errors);
      }

      if (errors.Count == errorCount)
        ValidateConnection(connection, context + " TriggerConnection", triggers.Count, tags, errors);
    }

    private static void ValidateConnection(string connection, string field, int count,
      HashSet<string> tags, List<string> errors)
    {
      if (String.IsNullOrWhiteSpace(connection))
      {
        errors.Add(field + " is missing.");
        return;
      }
      try
      {
        ThreeValuedTriggerLogic.Evaluate(connection,
          Enumerable.Repeat(TriggerTruthValue.Unavailable, count).ToArray(),
          tags.ToDictionary(tag => tag, _ => TriggerTruthValue.Unavailable, StringComparer.OrdinalIgnoreCase));
      }
      catch (Exception ex)
      {
        errors.Add(field + " is invalid: " + ex.Message);
      }
    }

    private static bool IsSimpleConnection(string connection) =>
      String.Equals(connection?.Trim(), "AND", StringComparison.OrdinalIgnoreCase) ||
      String.Equals(connection?.Trim(), "OR", StringComparison.OrdinalIgnoreCase);

    private static void ValidateMetricParameters(MarketTrend trend, List<string> errors)
    {
      string context = "MarketTrend '" + trend.Name + "' ";
      bool Enabled(params string[] metrics) => metrics.Any(metric => MarketTrendMetrics.IsEnabled(trend, metric));
      void Range(string field, int value, int minimum)
      {
        if (value < minimum || value > 1000) errors.Add(context + field + " must be between " + minimum + " and 1000.");
      }
      void Threshold(string field, double value)
      {
        if (!Double.IsFinite(value) || value < 0) errors.Add(context + field + " must be finite and nonnegative.");
      }
      if (Enabled(MarketTrendMetrics.ATRP, MarketTrendMetrics.MedianATRP, MarketTrendMetrics.VolatilityBreadth,
          MarketTrendMetrics.ReturnInATR, MarketTrendMetrics.RelativeStrengthInATR, MarketTrendMetrics.MedianReturnInATR,
          MarketTrendMetrics.MedianReturnInPriorATR, MarketTrendMetrics.PreviousMedianReturnInPriorATR, MarketTrendMetrics.MarketReversalStrength,
          MarketTrendMetrics.MedianATRPRatioToPrior, MarketTrendMetrics.ReturnInPriorATR, MarketTrendMetrics.RelativeStrengthInPriorATR,
          ContextualMarketMetrics.ProjectedFundingCostInPriorATR, ContextualMarketMetrics.MedianProjectedFundingCostInPriorATR,
          MarketTrendMetrics.DrawdownSizeInATR, MarketTrendMetrics.RallySizeInATR))
        Range("ATRPeriod", trend.ATRPeriod, 1);
      if (Enabled(MarketTrendMetrics.TradeCountExpansion, MarketTrendMetrics.MedianTradeCountExpansion,
        MarketTrendMetrics.VolumeExpansion, MarketTrendMetrics.MedianVolumeExpansion,
        MarketTrendMetrics.VolumeExpansionBreadth, MarketTrendMetrics.StrongVolumeExpansionBreadth, ContextualMarketMetrics.MeanVolumeExpansionExcess,
        MarketTrendMetrics.MedianVolumeExpansionPercentile, MarketTrendMetrics.VolumeExpansionBreadthChangePercentile))
        Range("VolumeExpansionLookback", trend.VolumeExpansionLookback, 1);
      if (Enabled(MarketTrendMetrics.TopNVolumeShare) || MarketTrendMetrics.ParseEnabled(trend).Any(m => BreadthExtremeHistory.PeriodSource(m) == MarketTrendMetrics.TopNVolumeShare)) Range("TopNVolumeCount", trend.TopNVolumeCount, 1);
      if (Enabled(MarketTrendMetrics.CorrelationToBTC, MarketTrendMetrics.MeanCorrelationToBTC, MarketTrendMetrics.MedianCorrelationToBTC,
        MarketTrendMetrics.MedianCorrelationToBTCPercentile, MarketTrendMetrics.MedianCorrelationToBTCChangePercentile))
        Range("CorrelationLookback", trend.CorrelationLookback, 3);
      if (Enabled(MarketTrendMetrics.VolatilityBreadth)) Threshold("ATRPBreadthThreshold", trend.ATRPBreadthThreshold);
      if (Enabled(MarketTrendMetrics.VolumeExpansionBreadth, MarketTrendMetrics.VolumeExpansionBreadthChangePercentile)) Threshold("VolumeExpansionBreadthThreshold", trend.VolumeExpansionBreadthThreshold);
      if (Enabled(MarketTrendMetrics.StrongVolumeExpansionBreadth)) Threshold("StrongVolumeExpansionThreshold", trend.StrongVolumeExpansionThreshold);
    }

    private static bool FundingRangeSupported(MarketTrend trend, AnalyzerSettings settings)
    {
      try
      {
        return FuturesFundingDataService.RequiredHorizonMinutes(new[] { trend }, settings) <=
          DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
      }
      catch (OverflowException) { return false; }
    }

    private static void CheckReference(string name, string metric, string relation, int? deltaLookbackMinutes,
      bool numeric, bool global, int sourceMinutes, string context, Dictionary<string, MarketTrend> trends, List<string> errors)
    {
      if (numeric && (String.IsNullOrWhiteSpace(name) || !trends.ContainsKey(name)))
      {
        errors.Add(context + " references missing MarketTrend '" + (name ?? "") + "'.");
        return;
      }
      if (deltaLookbackMinutes is not int minutes) return;
      string normalized = MarketTrendMetrics.Normalize(metric);
      string field = context + " DeltaLookbackMinutes=" + minutes;
      if (!numeric || !MarketTrendDeltaSelection.IsDelta(relation))
        errors.Add(field + " requires a numeric MarketTrend trigger with MarketTrendRelation 'Delta'.");
      else if (minutes <= 0)
        errors.Add(field + " must be positive whole minutes or omitted.");
      else if (!BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trends[name], metric, global, out string error))
        errors.Add(field + " cannot be used. " + error);
      else if (BreadthExtremeHistory.Recorded(normalized))
        errors.Add(field + " cannot be used with " + metric + ", which uses recorded history and does not support Delta.");
      else if (!FuturesFundingFeatureEngine.IsSettledMetric(normalized) &&
          MarketTrendTimeframe.IsSupportedSource(sourceMinutes) && minutes % sourceMinutes != 0)
        errors.Add(field + " must be a positive multiple of " + sourceMinutes + " for the selected candle interval.");
      else
      {
        var trend = trends[name];
        try
        {
          long history = MarketTrendHistoryRequirements.FundingMinutes(trend, normalized, 0)
            ?? trend.TrendMinutes;
          if (history + minutes > DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60)
            errors.Add(field + " exceeds the supported history range for MarketTrend '" + name + "'.");
        }
        catch (OverflowException)
        {
          errors.Add(field + " exceeds the supported funding history range for MarketTrend '" + name + "'.");
        }
      }
    }

    private static void CheckTag(string tag, string context, bool required,
      HashSet<string> tags, List<string> errors)
    {
      if (String.IsNullOrWhiteSpace(tag))
      {
        if (required) errors.Add(context + " requires a nonempty Tag for its custom TriggerConnection.");
      }
      else if (!tags.Add(tag))
      {
        errors.Add(context + " duplicates Tag '" + tag + "' (tags are case-insensitive).");
      }
      else if (required)
      {
        try
        {
          // A tag must parse as its variable, never a Boolean literal or an
          // operator. Ask the same parser used by live custom expressions.
          TriggerTruthValue value = ThreeValuedTriggerLogic.Evaluate("(" + tag + ")",
            new[] { TriggerTruthValue.Unavailable },
            new Dictionary<string, TriggerTruthValue>(StringComparer.OrdinalIgnoreCase) { [tag] = TriggerTruthValue.Unavailable });
          if (value != TriggerTruthValue.Unavailable)
            errors.Add(context + " Tag '" + tag + "' must be a Boolean variable identifier, not a reserved literal.");
        }
        catch (Exception)
        {
          errors.Add(context + " Tag '" + tag + "' is not a valid Boolean variable identifier.");
        }
      }
    }

    private static bool CheckSettingName(string name, string kind, HashSet<string> names, List<string> errors)
    {
      if (String.IsNullOrWhiteSpace(name))
      {
        errors.Add("Every " + kind + " must have a nonempty SettingName.");
        return false;
      }
      if (!names.Add(name)) errors.Add("Duplicate " + kind + " name '" + name + "' (names are case-insensitive).");
      return true;
    }
  }
}
