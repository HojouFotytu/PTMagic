using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;

namespace Core.ProfitTrailer
{
  // Only Analyzer property values opt in. Never interpret text from a preset or a PT expression.
  internal sealed record PairsMetricFormula(string Trend, string Metric, bool Availability)
  {
    private static readonly Regex Reference = new(
      @"\A\{(?<trend>[^{}\r\n]+?)\.(?<metric>[A-Za-z][A-Za-z0-9]*)(?<flag>\.Available)?\}\z",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Leave unrelated braces and decimal literals alone, including "{symbol} * 1.5".
    private static bool Candidate(object value) =>
      value is string text && text.Contains('{') && Regex.IsMatch(text, @"\{[^{}\r\n]*\.(?:[A-Za-z_]|\s*(?:\}|$))");

    internal static PairsMetricFormula Parse(object value)
    {
      if (!Candidate(value)) return null;
      Match match = Reference.Match(((string)value).Trim());
      if (!match.Success) return null;
      return new PairsMetricFormula(match.Groups["trend"].Value,
        MarketTrendMetrics.Normalize(match.Groups["metric"].Value), match.Groups["flag"].Success);
    }

    internal static void Validate(string context, bool global, Dictionary<string, object> pairs,
      Dictionary<string, object> dca, Dictionary<string, object> indicators,
      Dictionary<string, MarketTrend> trends, string defenseProperty, List<string> errors)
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
            errors.Add(source + " must be the entire value, {Trend.Metric} or {Trend.Metric.Available}.");
          else if (properties.Keys.Any(other => other != property.Key &&
              String.Equals(Regex.Replace(other.Trim(), @"_(OFFSET|OFFSETPERCENT)$", "", RegexOptions.IgnoreCase),
                key, StringComparison.OrdinalIgnoreCase)))
            errors.Add(source + " conflicts with another assignment to the same formula.");
          else if (global && key.Equals(defenseProperty, StringComparison.OrdinalIgnoreCase))
            errors.Add(source + " conflicts with HeldMarketDefenseProperty.");
          else if (!trends.TryGetValue(reference.Trend, out var trend))
            errors.Add(source + $" uses missing MarketTrend '{reference.Trend}'.");
          else if (!BinanceFuturesAnalyticsRuntime.ValidateMetricReference(trend, reference.Metric, global, out string error))
            errors.Add(source + ": " + error);
        }
      }
      Check(pairs, "PairsProperties");
      Check(dca, "DCAProperties");
      Check(indicators, "IndicatorsProperties");
    }

    internal string Resolve(PTMagicConfiguration configuration, string symbol = null)
    {
      MarketTrend trend = configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Find(
        item => String.Equals(item.Name, Trend, StringComparison.OrdinalIgnoreCase));
      double value;
      bool valid = symbol == null
        ? MarketTrendMetricTriggerResolver.TryResolveGlobal(configuration, trend, Metric, out value, out _)
        : MarketTrendMetricTriggerResolver.TryResolveSingle(configuration, trend, Metric, symbol, out value, out _);
      if (!valid || (Metric == MarketTrendMetrics.MedianATRP && value <= 0)) return "0";
      if (Availability) return "1";
      return value == 0 ? "0" : Number(value);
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
    internal static List<string> RenderGlobal(PTMagic bot, List<string> lines, bool fresh = true)
    {
      var properties = bot.ActiveSetting?.PairsProperties;
      if (properties == null) return lines;
      Dictionary<string, PairsMetricFormula> targets = null;
      foreach (var property in properties)
      {
        var reference = Parse(property.Value);
        if (reference == null) continue;
        targets ??= new Dictionary<string, PairsMetricFormula>(StringComparer.OrdinalIgnoreCase);
        targets.Add(property.Key.Trim(), reference);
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
        result[index] = key + " = " + (fresh ? reference.Resolve(bot.PTMagicConfiguration) : "0");
      }
      if (seen.Count != targets.Count)
        throw new InvalidOperationException($"Global '{bot.ActiveSettingName}' needs an active PAIRS formula for " +
          String.Join(", ", targets.Keys.Where(key => !seen.Contains(key))) + " in its preset or TEMPLATE.");
      return result;
    }
  }
}
