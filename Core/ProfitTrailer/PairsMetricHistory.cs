using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

namespace Core.ProfitTrailer
{
  // Indexes are local to this raid. Only identifiers and numeric outputs of
  // configured metric references belong here, never arbitrary PT expressions.
  public sealed record PairsBinding(string Symbol, string Sms, string Property, string Key,
    string Reference, string Emitted, int Observation);

  public sealed record PairsObservation(string Trend, string Metric, string Relation, string Symbol,
    int? LookbackMinutes, long? ReferenceMinutes, int? LongLookbackMinutes, string Status,
    double? Value, string Reason, int? Current, int? Previous, int? LongPrevious)
  {
    public bool Available => Status == "Valid";
  }

  public sealed record PairsSample(DateTimeOffset? AsOfUtc, DateTimeOffset? SourceUtc,
    double? Value, int? Asset, int? Benchmark, int? Conversion);

  public sealed record PairsMetricHistory(int Version, string Side, string SideSource,
    string DestinationHash, bool SmsSuppressed, string SuppressionReason, bool Pending, DeliveryTrace Delivery,
    PairsBinding[] Bindings, PairsObservation[] Observations, PairsSample[] Samples,
    ReturnInputs[] Returns, bool Truncated)
  {
    internal void Validate()
    {
      static void Check(int? index, int length)
      {
        if (index < 0 || index >= length) throw new InvalidDataException("Invalid PAIRS history reference.");
      }
      if (Version != 1 || Bindings == null || Observations == null || Samples == null || Returns == null)
        throw new InvalidDataException("Unsupported or incomplete PAIRS history.");
      foreach (var binding in Bindings) Check(binding.Observation, Observations.Length);
      foreach (var reading in Observations)
      {
        Check(reading.Current, Samples.Length);
        Check(reading.Previous, Samples.Length);
        Check(reading.LongPrevious, Samples.Length);
      }
      foreach (var sample in Samples)
      {
        Check(sample.Asset, Returns.Length);
        Check(sample.Benchmark, Returns.Length);
        Check(sample.Conversion, Returns.Length);
      }
    }
  }

  // The resolver's decision is authoritative. This collector only attaches
  // source evidence from the pinned raid and never asks for a second reading.
  internal sealed class PairsMetricRecorder
  {
    private const int MaxBindings = 8192;
    private sealed record Assignment(string Symbol, string Sms, string Property,
      PairsMetricFormula Formula, PairsResolution Result, string Emitted, string MetricSymbol,
      FeatureValueSnapshot Level, MetricDeltaObservation Change, MetricDeltaObservation Longer);
    private readonly Dictionary<string, Assignment> _assignments = new(StringComparer.OrdinalIgnoreCase);
    private bool _truncated;

    internal void Record(string key, string property, PairsMetricFormula formula,
      PairsResolution result, string emitted, string symbol = null, string sms = null)
    {
      // Different Analyzer names can map to the same PT key. A literal
      // assignment can replace a metric without becoming diagnostic data.
      _assignments.Remove(key);
      if (formula == null) return;
      if (_assignments.Count >= MaxBindings || key.Length > 256 || property.Length > 256 ||
          formula.ReferenceText.Length > 256 || symbol?.Length > 128 || sms?.Length > 256)
      {
        _truncated = true;
        return;
      }
      try
      {
        _assignments[key] = Capture(symbol, sms, property, formula, result, emitted);
      }
      catch (Exception)
      {
        // Missing diagnostic evidence must never cancel a rendered assignment or a send.
        _truncated = true;
      }
    }

    private static Assignment Capture(string symbol, string sms, string property,
      PairsMetricFormula formula, PairsResolution result, string emitted)
    {
      var request = formula.Reading;
      string metricSymbol = MarketTrendMetrics.TryGetScope(request.Metric, out var scope) &&
        scope == MarketTrendMetricScope.Global ? null : symbol;
      FeatureValueSnapshot level = null;
      MetricDeltaObservation change = null, longer = null;
      if (result.Status != "ForcedStale")
      {
        if (MarketTrendDeltaSelection.IsDeltaRelation(request.Relation))
          BinanceFuturesAnalyticsRuntime.TryGetDelta(request.Trend, request.Metric, metricSymbol,
            out change, request.Lookback);
        if (request.LongLookback.HasValue)
          BinanceFuturesAnalyticsRuntime.TryGetDelta(request.Trend, request.Metric, metricSymbol,
            out longer, request.LongLookback);
        if (change?.Current == null)
          BinanceFuturesAnalyticsRuntime.TryGetMetric(request.Trend, request.Metric, metricSymbol, out level);
      }
      return new(symbol, sms, property, formula, result, emitted, metricSymbol,
        level, change, longer);
    }

    // A late provisional decision drops every SMS before the Global is rendered.
    internal void SuppressSms()
    {
      _assignments.Clear();
      _truncated = false;
    }

    private sealed class Table<T> where T : class
    {
      private readonly Dictionary<T, int> _ids = new();
      private readonly List<T> _items = new();
      public int Add(T item)
      {
        if (_ids.TryGetValue(item, out int id)) return id;
        _ids.Add(item, id = _items.Count);
        _items.Add(item);
        return id;
      }
      public T[] Rows() => _items.ToArray();
    }

    internal PairsMetricHistory Snapshot(Application app, string destination, bool smsSuppressed, string reason,
      bool pending, DeliveryTrace delivery)
    {
      var observations = new Table<PairsObservation>();
      var samples = new Table<PairsSample>();
      var returns = new Table<ReturnInputs>();
      var bindings = new List<PairsBinding>(_assignments.Count);
      string Limit(string text)
      {
        if (text == null || text.Length <= 512) return text;
        _truncated = true;
        return text[..512];
      }
      int? Input(ReturnInputs input) => input == null ? null :
        returns.Add(input.Reason?.Length > 512 ? input with { Reason = Limit(input.Reason) } : input);
      int? Sample(FeatureValueSnapshot feature, DateTimeOffset? source = null)
      {
        if (feature == null) return null;
        var inputs = feature.BenchmarkInputs;
        return samples.Add(new PairsSample(feature.CalculatedAtUtc == default ? null : feature.CalculatedAtUtc,
          source ?? feature.SourceDataTimestampUtc,
          feature.IsValid && !feature.IsStale && feature.Value is double v && Double.IsFinite(v) ? v : null,
          Input(inputs?.Asset), Input(inputs?.Benchmark), Input(inputs?.Conversion)));
      }

      foreach (var (key, assignment) in _assignments)
      {
        var request = assignment.Formula.Reading;
        var result = assignment.Result;
        var change = assignment.Change;
        var longer = assignment.Longer;
        int id = observations.Add(new PairsObservation(request.Trend, request.Metric, request.Relation,
          assignment.MetricSymbol, result.Lookback, result.ReferenceMinutes, request.LongLookback, result.Status,
          result.Value, Limit(result.Reason), Sample(change?.Current ?? assignment.Level, change?.Delta?.SourceDataTimestampUtc),
          Sample(change?.Previous, change?.PreviousSourceDataTimestampUtc),
          Sample(longer?.Previous, longer?.PreviousSourceDataTimestampUtc)));
        bindings.Add(new PairsBinding(assignment.Symbol, assignment.Sms, assignment.Property,
          key, assignment.Formula.ReferenceText, assignment.Emitted, id));
      }

      // Core does not query PT's trading mode. Keep an operator's label
      // distinct from a hint in the instance name and from an unknown side.
      string side = app.DecisionHistorySide?.Trim().ToUpperInvariant();
      string source = "DecisionHistorySide";
      if (side != "SHORT" && side != "LONG")
      {
        string name = app.InstanceName?.Trim() ?? "";
        side = new[] { "SHORT", "LONG" }.FirstOrDefault(value =>
          name.EndsWith(value, StringComparison.OrdinalIgnoreCase) && (name.Length == value.Length ||
            !Char.IsLetterOrDigit(name[^(value.Length + 1)]) ||
            (Char.IsLower(name[^(value.Length + 1)]) && Char.IsUpper(name[^value.Length]))));
        source = side == null ? null : "InstanceName";
      }
      return new PairsMetricHistory(1, side ?? "Unknown", source, destination, smsSuppressed,
        smsSuppressed ? Limit(reason) : null, pending, delivery, bindings.ToArray(), observations.Rows(), samples.Rows(), returns.Rows(), _truncated);
    }
  }
}
