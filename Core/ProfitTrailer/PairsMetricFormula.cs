using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

namespace Core.ProfitTrailer
{
  internal readonly record struct PairsResolution(string Text, string Status, double? Value,
    string Reason, int? Lookback, long? ReferenceMinutes);

  // Only Analyzer property values opt in. Never interpret text from a preset or a PT expression.
  internal sealed record PairsMetricFormula(MetricReadingRequest Reading, bool Availability, string ReferenceText)
  {
    private static readonly Regex Reference = new(
      @"\A\{(?<trend>[^{}\r\n]+?)\.(?<metric>[A-Za-z][A-Za-z0-9]*)" +
      @"(?:\.(?<relation>Delta|DeltaScaled|DeltaAcceleration)\.(?<short>[0-9]+)(?:\.(?<second>[0-9]+))?)?" +
      @"(?<flag>\.Available)?\}\z",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Leave unrelated braces and decimal literals alone, including "{symbol} * 1.5".
    private static bool Candidate(object value) =>
      value is string text && text.Contains('{') && Regex.IsMatch(text, @"\{[^{}\r\n]*\.(?:[A-Za-z_]|\s*(?:\}|$))");

    internal static PairsMetricFormula Parse(object value)
    {
      if (!Candidate(value)) return null;
      Match match = Reference.Match(((string)value).Trim());
      if (!match.Success) return null;
      string relation = Constants.MarketTrendRelationAbsolute;
      int? lookback = null, reference = null, longer = null;
      if (match.Groups["relation"].Success)
      {
        relation = match.Groups["relation"].Value;
        if (!Int32.TryParse(match.Groups["short"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
          return null;
        lookback = minutes;
        if (match.Groups["second"].Success)
        {
          if (!Int32.TryParse(match.Groups["second"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int second))
            return null;
          if (MarketTrendDeltaSelection.IsScaled(relation)) reference = second;
          else if (MarketTrendDeltaSelection.IsAcceleration(relation)) longer = second;
          else return null;
        }
        else if (MarketTrendDeltaSelection.IsAcceleration(relation)) return null;
      }
      return new PairsMetricFormula(new MetricReadingRequest(match.Groups["trend"].Value,
        MarketTrendMetrics.Normalize(match.Groups["metric"].Value), relation, lookback, reference, longer),
        match.Groups["flag"].Success, ((string)value).Trim());
    }

    internal static void Validate(string context, bool global, Dictionary<string, object> pairs,
      Dictionary<string, object> dca, Dictionary<string, object> indicators,
      Dictionary<string, MarketTrend> trends, int sourceMinutes, string defenseProperty, List<string> errors)
    {
      void Check(Dictionary<string, object> properties, string group)
      {
        if (properties == null) return;
        foreach (var property in properties)
        {
          if (!Candidate(property.Value)) continue;
          string key = property.Key.Trim();
          string source = $"{context} {group}.{key} metric reference";
          var reference = Parse(property.Value);
          if (group != "PairsProperties" || !key.EndsWith("_FORMULA", StringComparison.OrdinalIgnoreCase))
            errors.Add(source + " requires a direct PAIRS formula assignment without an offset.");
          else if (reference == null)
            errors.Add(source + " must be a whole {Trend.Metric} reference with valid Delta lengths and an optional .Available suffix.");
          else if (properties.Keys.Any(other => other != property.Key &&
              String.Equals(Regex.Replace(other.Trim(), @"_(OFFSET|OFFSETPERCENT)$", "", RegexOptions.IgnoreCase),
                key, StringComparison.OrdinalIgnoreCase)))
            errors.Add(source + " conflicts with another assignment to the same formula.");
          else if (global && key.Equals(defenseProperty, StringComparison.OrdinalIgnoreCase))
            errors.Add(source + " conflicts with HeldMarketDefenseProperty.");
          else
            TriggerConfigurationValidator.ValidateReading(reference.Reading, global, sourceMinutes, source, trends, errors);
        }
      }
      Check(pairs, "PairsProperties");
      Check(dca, "DCAProperties");
      Check(indicators, "IndicatorsProperties");
    }

    internal PairsResolution Resolve(PTMagicConfiguration configuration, string symbol = null, bool fresh = true)
    {
      MarketTrend trend = configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Find(
        item => String.Equals(item.Name, Reading.Trend, StringComparison.OrdinalIgnoreCase));
      int? minutes = MarketTrendDeltaSelection.IsDeltaRelation(Reading.Relation)
        ? Reading.Lookback ?? trend?.TrendMinutes : null;
      long? reference = MarketTrendDeltaSelection.IsScaled(Reading.Relation)
        ? Reading.Reference ?? 24L * minutes : null;
      if (!fresh)
        return new("0", "ForcedStale", null, "Analysis stale before Global rendering.", minutes, reference);
      bool valid = MarketTrendMetricTriggerResolver.TryResolveReading(configuration, trend, Reading.Metric, symbol,
        Reading.Relation, Reading.Lookback, Reading.Reference, Reading.LongLookback, out double value, out string reason);
      // A direct ATR reference must be positive. A fall or a real zero is a valid change.
      if (valid && !Double.IsFinite(value)) reason = "Nonfinite metric.";
      else if (valid && Reading.Metric == MarketTrendMetrics.MedianATRP
        && Reading.Relation == Constants.MarketTrendRelationAbsolute && value <= 0)
        reason = "MedianATRP must be positive.";
      else if (valid)
        return new(Availability ? "1" : value == 0 ? "0" : Number(value), "Valid", value, null, minutes, reference);
      return new("0", "Unavailable", null, String.IsNullOrWhiteSpace(reason)
        ? "Reading unavailable." : reason, minutes, reference);
    }

    // Keep the shortest round-trip digits, even for small funding rates. PT receives a plain decimal.
    private static string Number(double value)
    {
      string text = value.ToString("R", CultureInfo.InvariantCulture);
      int exponent = text.IndexOf('E');
      if (exponent < 0) return text;
      string digits = text[..exponent].TrimStart('-').Replace(".", "");
      int point = 1 + Int32.Parse(text[(exponent + 1)..], CultureInfo.InvariantCulture);
      string sign = value < 0 ? "-" : "";
      if (point <= 0) return sign + "0." + new string('0', -point) + digits;
      if (point >= digits.Length) return sign + digits.PadRight(point, '0');
      return sign + digits.Insert(point, ".");
    }

    // Preserve the input until every target is checked. SMS reads this copy for its offset bases.
    internal static List<string> RenderGlobal(PTMagic bot, List<string> lines, bool fresh = true,
      PairsMetricRecorder recorder = null)
    {
      var properties = bot.ActiveSetting?.PairsProperties;
      if (properties == null) return lines;
      Dictionary<string, (string Property, PairsMetricFormula Formula)> targets = null;
      foreach (var property in properties)
      {
        var reference = Parse(property.Value);
        if (reference == null) continue;
        targets ??= new(StringComparer.OrdinalIgnoreCase);
        targets.Add(property.Key.Trim(), (property.Key, reference));
      }
      if (targets == null) return lines;

      var result = new List<string>(lines);
      var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      for (int index = 0; index < result.Count; index++)
      {
        string line = result[index];
        if (PresetTemplate.IsSmsBoundary(line)) break;
        string key = PresetTemplate.Key(line);
        if (key == null || !targets.TryGetValue(key, out var reference)) continue;
        if (!seen.Add(key))
          throw new InvalidOperationException($"Global '{bot.ActiveSettingName}' repeats PAIRS metric target '{key}'.");
        var resultValue = reference.Formula.Resolve(bot.PTMagicConfiguration, fresh: fresh);
        result[index] = key + " = " + resultValue.Text;
        recorder?.Record(key, reference.Property, reference.Formula, resultValue, resultValue.Text);
      }
      if (seen.Count != targets.Count)
        throw new InvalidOperationException($"Global '{bot.ActiveSettingName}' needs an active PAIRS formula for " +
          String.Join(", ", targets.Keys.Where(key => !seen.Contains(key))) + " in its preset or TEMPLATE.");
      return result;
    }
  }
}
