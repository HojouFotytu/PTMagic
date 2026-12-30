using System;
using System.Globalization;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using static Core.MarketAnalyzer.MarketData.MarketTrendDeltaSelection;

namespace Core.MarketAnalyzer.MarketData
{
  // These records travel with the decision. Never reconstruct a live threshold
  // from a later raid or a subsequently edited configuration.
  public sealed record ReadingEvidence(string Trend, string Metric, string Relation, string Symbol,
    int? LookbackMinutes, int? ReferenceMinutes, int? LongLookbackMinutes,
    double? PlainDelta, double? UsualDelta, double? Value, string Unit)
  {
    private static string Number(double? n) => n?.ToString("G10", CultureInfo.InvariantCulture) ?? "UNAVAILABLE";

    public override string ToString()
    {
      string text = Trend + "." + Metric + " (" + (Symbol ?? "market") + ") " + Relation;
      if (LookbackMinutes.HasValue) text += " " + LookbackMinutes + "m";
      if (ReferenceMinutes.HasValue) text += " reference " + ReferenceMinutes + "m";
      if (LongLookbackMinutes.HasValue) text += " vs " + LongLookbackMinutes + "m";
      if (ReferenceMinutes.HasValue || LongLookbackMinutes.HasValue) text += " delta=" + Number(PlainDelta);
      if (ReferenceMinutes.HasValue) text += " usual=" + Number(UsualDelta);
      return text + " = " + Number(Value) + (Value.HasValue ? Unit : "");
    }
  }

  public sealed record BoundEvidence(ReadingEvidence Reading, double Multiplier, double? Threshold)
  {
    public override string ToString() => Reading + " × " + Multiplier.ToString("G10", CultureInfo.InvariantCulture)
      + " = " + (Threshold?.ToString("G10", CultureInfo.InvariantCulture) ?? "UNAVAILABLE");
  }

  public sealed record ComparisonEvidence(ReadingEvidence Reading, BoundEvidence Minimum, BoundEvidence Maximum)
  {
    public override string ToString() => Reading.ToString()
      + (Minimum == null ? "" : " | Min " + Minimum)
      + (Maximum == null ? "" : " | Max " + Maximum);
  }

  public readonly record struct MetricComparison(bool Available, double Value, bool Triggered,
    string Error, ComparisonEvidence Evidence)
  {
    public void Describe(GlobalSettingTriggerSummary detail)
    {
      if (Evidence == null) return;
      var reading = Evidence.Reading;
      detail.DeltaReferenceMinutes = reading.ReferenceMinutes;
      detail.DeltaLongLookbackMinutes = reading.LongLookbackMinutes;
      detail.PlainDelta = reading.PlainDelta;
      detail.UsualDelta = reading.UsualDelta;
      detail.ComparisonDetail = Evidence.ToString();
      detail.Unit = reading.Unit;
      if (Evidence.Minimum?.Threshold is double minimum) detail.MinChange = minimum;
      if (Evidence.Maximum?.Threshold is double maximum) detail.MaxChange = maximum;
      detail.Value = Available ? Value : null;
      detail.UnavailableReason = Error;
      detail.Result = !Available ? "UNAVAILABLE" : Triggered ? "TRUE" : "FALSE";
    }
  }

  public static partial class MarketTrendMetricTriggerResolver
  {
    public static bool TryResolveReading(PTMagicConfiguration configuration, MarketTrend trend, string metric,
      string symbol, string relation, int? lookback, int? reference, int? longLookback, out double value, out string error)
    {
      var request = new MetricReadingRequest(trend?.Name, metric, relation, lookback, reference, longLookback);
      return Read(configuration, trend, request, symbol, 0, 0, out value, out error, out _, out _);
    }

    private static bool Read(PTMagicConfiguration configuration, MarketTrend trend, MetricReadingRequest request,
      string symbol, double price, double activationPrice, out double value, out string error,
      out double? plain, out double? usual)
    {
      plain = usual = null;
      bool derived = IsScaled(request.Relation) || IsAcceleration(request.Relation);
      // Validate freshness, scope and the short comparison through the existing
      // resolver. Relative and RelativeTrigger still use their original SMS rules.
      string relation = derived ? Constants.MarketTrendRelationDelta : request.Relation;
      bool valid = symbol == null
        ? TryResolveGlobal(configuration, trend, request.Metric, relation, out value, out error, request.Lookback)
        : TryResolveSingleWithRelation(configuration, trend, request.Metric, symbol, relation, price, activationPrice,
            out value, out error, request.Lookback);
      if (!valid || !derived) return valid;
      BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses.TryGetValue(trend.Name, out var deltas);
      return DerivedDeltaEngine.TryGet(deltas, request.Metric, symbol, request.Relation,
        request.EffectiveLookback(trend), request.Reference, request.LongLookback,
        out value, out error, out plain, out usual);
    }

    private static ReadingEvidence Evidence(MarketTrend trend, MetricReadingRequest request, string symbol,
      double? value, double? plain, double? usual)
    {
      int? minutes = IsDeltaRelation(request.Relation) ? request.Lookback ?? trend?.TrendMinutes : null;
      bool scaled = IsScaled(request.Relation);
      int? reference = scaled ? request.Reference ?? (minutes <= int.MaxValue / 24 ? minutes * 24 : null) : null;
      string metric = MarketTrendMetrics.Normalize(request.Metric);
      if (MarketTrendMetrics.TryGetScope(metric, out var scope) && scope == MarketTrendMetricScope.Global) symbol = null;
      return new ReadingEvidence(request.Trend, metric, request.Relation, symbol, minutes,
        reference, request.LongLookback, plain, usual, value, scaled ? "x" : GetUnit(metric));
    }

    private static BoundEvidence ResolveBound(PTMagicConfiguration configuration, MarketTrend primary, MetricBound bound, string symbol,
      out string error)
    {
      var trend = configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Find(item =>
        String.Equals(item.Name, bound.MarketTrendName, StringComparison.OrdinalIgnoreCase));
      if (String.Equals(bound.Scope, "Market", StringComparison.OrdinalIgnoreCase)) symbol = null;
      var request = MetricReadingRequest.From(bound);
      // Candle endpoints can differ between metrics. Compare the pinned raid
      // cutoffs, so both readings use the same information horizon.
      var snapshots = BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
      if (primary == null || trend == null || !snapshots.TryGetValue(primary.Name, out var left) ||
          !snapshots.TryGetValue(trend.Name, out var right) || left.CalculatedAtUtc != right.CalculatedAtUtc)
      {
        error = "The bound and trigger require readings from the same raid.";
        return new BoundEvidence(Evidence(trend, request, symbol, null, null, null), bound.Multiplier, null);
      }
      bool valid = Read(configuration, trend, request, symbol, 0, 0, out double raw, out error,
        out double? plain, out double? usual);
      var reading = Evidence(trend, request, symbol, valid ? raw : null, plain, usual);
      double threshold = raw * bound.Multiplier;
      if (valid && !Double.IsFinite(threshold)) error = "Nonfinite live threshold.";
      return new BoundEvidence(reading, bound.Multiplier, valid && Double.IsFinite(threshold) ? threshold : null);
    }

    public static MetricComparison Evaluate(PTMagicConfiguration configuration, MarketTrend trend,
      IMetricTrigger trigger, string symbol = null, double price = 0, double activationPrice = 0)
    {
      var request = MetricReadingRequest.From(trigger);
      bool valid = Read(configuration, trend, request, symbol, price, activationPrice,
        out double value, out string error, out double? plain, out double? usual);
      if (trigger.MinChangeFrom == null && trigger.MaxChangeFrom == null &&
          !IsScaled(request.Relation) && !IsAcceleration(request.Relation))
        return new MetricComparison(valid, value, valid && value >= trigger.MinChange && value < trigger.MaxChange, error, null);

      var reading = Evidence(trend, request, symbol, valid ? value : null, plain, usual);
      BoundEvidence min = null, max = null;
      if (trigger.MinChangeFrom != null)
      {
        min = ResolveBound(configuration, trend, trigger.MinChangeFrom, symbol, out var reason);
        if (valid && !min.Threshold.HasValue) { valid = false; error = "MinChangeFrom: " + reason; }
      }
      if (trigger.MaxChangeFrom != null)
      {
        max = ResolveBound(configuration, trend, trigger.MaxChangeFrom, symbol, out var reason);
        if (valid && !max.Threshold.HasValue) { valid = false; error = "MaxChangeFrom: " + reason; }
      }
      // Legacy numeric defaults are finite and can clip large scaled readings.
      // New comparisons constrain only sides explicitly present in the setting.
      bool matches = valid &&
        (min != null ? value >= min.Threshold.Value : !trigger.HasMinChange || value >= trigger.MinChange) &&
        (max != null ? value < max.Threshold.Value : !trigger.HasMaxChange || value < trigger.MaxChange);
      return new MetricComparison(valid, value, matches, error, new ComparisonEvidence(reading, min, max));
    }
  }
}
