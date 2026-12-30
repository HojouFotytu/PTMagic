using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Newtonsoft.Json;

internal static partial class Program
{
  private static void DerivedDeltaTests()
  {
    const string key = "DEFAULT_AA_FORMULA";
    static MetricBound Bound(string metric = "Breadth", string relation = "Absolute") =>
      new() { MarketTrendName = "SharedTrend", Metric = metric, MarketTrendRelation = relation };
    static Trigger Global(AnalyzerSettings settings) => settings.GlobalSettings[0].Triggers[0];
    static OffTrigger Exit(AnalyzerSettings settings) => settings.SingleMarketSettings[0].OffTriggers[0];

    Valid("scaled with implicit duration and negative multiple of another scaled value", s =>
    {
      var entry = s.SingleMarketSettings[0].Triggers[0];
      entry.MarketTrendRelation = "DeltaScaled";
      entry.MaxChangeFrom = Bound("PriceTrend", "DeltaScaled");
      entry.MaxChangeFrom.Scope = "Market";
      entry.MaxChangeFrom.Multiplier = -0.5;
    });
    Valid("recorded percentage-point bound on a percentage", s =>
    {
      s.MarketAnalyzer.MarketTrends[0].Metrics += ",BreadthAcceleration";
      Global(s).MaxChangeFrom = Bound("BreadthAcceleration");
    });
    Valid("scaled settled funding uses observation times", s =>
    {
      s.MarketAnalyzer.MarketTrends[0].Metrics += ",NegativeFundingPressure";
      s.GlobalSettings[0].PairsProperties[key] = "{SharedTrend.NegativeFundingPressure.DeltaScaled.487.1441.Available}";
    });
    Invalid("typo in relation", s => Global(s).MarketTrendRelation = "Detla", "unknown MarketTrendRelation");
    Invalid("reference only on scaled", s => Exit(s).DeltaReferenceMinutes = 120, "DeltaReferenceMinutes requires");
    Invalid("long only on acceleration", s => Global(s).DeltaLongLookbackMinutes = 60, "DeltaLongLookbackMinutes requires");
    Invalid("zero reference", s =>
    {
      Global(s).MarketTrendRelation = "DeltaScaled";
      Global(s).DeltaReferenceMinutes = 0;
    }, "DeltaReferenceMinutes=0");
    Invalid("overflow in default reference", s =>
    {
      Global(s).MarketTrendRelation = "DeltaScaled";
      Global(s).DeltaLookbackMinutes = 150000000;
    }, "DeltaReferenceMinutes=3600000000");
    foreach (int? length in new int?[] { null, -1, 0, 30, 60 })
      Invalid("long must exceed default short " + length, s =>
      {
        Exit(s).MarketTrendRelation = "DeltaAcceleration";
        Exit(s).DeltaLongLookbackMinutes = length;
      }, "DeltaLongLookbackMinutes must exceed");
    Invalid("plain Delta formula must use a completed ATR period", s =>
    {
      s.MarketAnalyzer.MarketTrends[0].Metrics += ",MedianATRP";
      s.GlobalSettings[0].PairsProperties[key] = "{SharedTrend.MedianATRP.Delta.5}";
    }, "positive multiple of 60");
    Invalid("period metric reference aligned to period", s =>
    {
      s.MarketAnalyzer.MarketTrends[0].Metrics += ",MedianATRP";
      s.GlobalSettings[0].PairsProperties[key] = "{SharedTrend.MedianATRP.DeltaScaled.60.65}";
    }, "positive multiple of 60");
    foreach (string suffix in new[] { "Delta", "Delta.0", "Delta.5.10", "Delta.7", "Delta.5.Available.More",
      "DeltaScaled", "DeltaScaled.-1", "DeltaScaled.5.7", "DeltaScaled.5.99999999999",
      "DeltaAcceleration.5", "DeltaAcceleration.5.5", "DeltaAcceleration.10.9", "DeltaAcceleration.5.12" })
      Invalid("malformed PAIRS " + suffix, s =>
        s.GlobalSettings[0].PairsProperties[key] = "{SharedTrend.Breadth." + suffix + "}", "metric reference");
    Invalid("fixed default minimum conflicts with a live minimum", s =>
    {
      Global(s).MinChange = Constants.MinTrendChange;
      Global(s).MinChangeFrom = Bound();
    }, "MinChangeFrom cannot be combined");
    Invalid("fixed zero conflicts with a live maximum", s =>
    {
      Exit(s).MaxChange = 0;
      Exit(s).MaxChangeFrom = Bound();
    }, "MaxChangeFrom cannot be combined");
    Invalid("asset bound in Global", s => Global(s).MaxChangeFrom = Bound("RelativeStrengthBTC"), "market-specific context");
    Invalid("asset bound in market scope", s =>
    {
      Exit(s).MinChangeFrom = Bound("RelativeStrengthBTC");
      Exit(s).MinChangeFrom.Scope = "Market";
    }, "market-specific context");
    Invalid("unknown scope", s =>
    {
      Exit(s).MinChangeFrom = Bound();
      Exit(s).MinChangeFrom.Scope = "Markt";
    }, "Scope must");
    Invalid("multiplier must be finite", s =>
    {
      Exit(s).MinChangeFrom = Bound();
      Exit(s).MinChangeFrom.Multiplier = double.NaN;
    }, "Multiplier must be finite");
    Invalid("scaled versus percent", s => Global(s).MaxChangeFrom = Bound("Breadth", "DeltaScaled"), "different units");
    Invalid("disabled bound", s => Global(s).MaxChangeFrom = Bound("MedianATRP"), "does not enable");
    Invalid("missing bound metric", s => Exit(s).MinChangeFrom = Bound(""), "requires a Metric");
    Invalid("unknown bound relation", s => Exit(s).MinChangeFrom = Bound("Breadth", "Relative"), "must be Absolute");
    Invalid("disabled main reading with a live bound", s =>
    {
      Global(s).Metric = "MedianATRP";
      Global(s).MaxChangeFrom = Bound();
    }, "does not enable");
    Invalid("recorded bound rejects acceleration", s =>
    {
      s.MarketAnalyzer.MarketTrends[0].Metrics += ",BreadthAcceleration";
      Exit(s).MinChangeFrom = Bound("BreadthAcceleration", "DeltaAcceleration");
      Exit(s).MinChangeFrom.DeltaLongLookbackMinutes = 120;
    }, "recorded history");
    Invalid("time-based exits cannot have a live minimum", s =>
    {
      Exit(s).HoursSinceTriggered = 1;
      Exit(s).MinChangeFrom = Bound();
    }, "numeric MarketTrend");
    Warning("PAIRS-only long dependency needs history", s =>
    {
      s.MarketAnalyzer.StoreDataMaxHours = 1;
      s.GlobalSettings[0].PairsProperties[key] = "{SharedTrend.Breadth.DeltaAcceleration.15.120}";
    }, "at least 3 hours");

    var settings = Baseline();
    var sms = settings.SingleMarketSettings[0];
    var global = settings.GlobalSettings[0];
    global.PairsProperties[key] = "{SharedTrend.Breadth.DeltaAcceleration.10.30}";
    global.PairsProperties["DEFAULT_AB_FORMULA"] = "{SharedTrend.Breadth.DeltaAcceleration.10.30.Available}";
    sms.PairsProperties[key] = "{sharedtrend.relativestrengthbtc.deltascaled.15.720}";
    sms.Triggers[0].MarketTrendRelation = "DeltaScaled";
    sms.Triggers[0].DeltaLookbackMinutes = 15;
    sms.Triggers[0].MaxChangeFrom = Bound("PriceTrend", "DeltaScaled");
    sms.Triggers[0].MaxChangeFrom.DeltaLookbackMinutes = 15;
    sms.Triggers[0].MaxChangeFrom.Scope = "Market";
    Exit(settings).Metric = "Breadth";
    Exit(settings).MarketTrendRelation = "DeltaAcceleration";
    Exit(settings).DeltaLookbackMinutes = 30;
    Exit(settings).DeltaLongLookbackMinutes = 60;
    Exit(settings).MinChangeFrom = Bound("PriceTrend", "Delta");
    Exit(settings).MinChangeFrom.DeltaLookbackMinutes = 15;
    settings.HeldMarketDefenseProperty = "GLOBAL_Z_FORMULA";
    settings.HeldMarketDefense = new() { new() { Level = 1, TriggerConnection = "AND", Triggers = new() { new()
      { MarketTrendName = "SharedTrend", Metric = "Breadth", MarketTrendRelation = "Delta", DeltaLookbackMinutes = 45 } } } };
    TriggerConfigurationValidator.ThrowIfInvalid(settings);
    var groups = MarketTrendDeltaSelection.GroupByLookback(settings.MarketAnalyzer.MarketTrends[0], settings, out var scales);
    if (!groups.Keys.Order().SequenceEqual(new[] { 10, 15, 30, 45, 60 }) || groups[30].Single() != "Breadth"
      || groups[15].Count != 2 || scales.Length != 3 || !scales.Contains(("PriceTrend", 15, 360, false))
      || !scales.Contains(("PriceTrend", 15, 360, true)) || !scales.Contains(("RelativeStrengthBTC", 15, 720, true)))
      throw new InvalidOperationException("Incomplete or duplicate Delta plan.");
    Pass("shared offsets with independent market and asset histories across all consumers");

    settings.MarketAnalyzer.MarketTrends.Add(new MarketTrend { Name = "M7", TrendMinutes = 7, Metrics = "Breadth" });
    global.PairsProperties[key] = "{M7.Breadth}";
    Exit(settings).MinChangeFrom = new MetricBound { MarketTrendName = "M7", Metric = "Breadth" };
    var issue = MarketTrendTimeframe.GetIssues(settings).Single();
    if (issue.GlobalSettings.Single() != global.SettingName || issue.SingleMarketSettings.Single() != sms.SettingName)
      throw new InvalidOperationException("Missing formula and bound diagnostics.");
    Pass("timeframe warnings include indirect dependencies");

    string json = JsonConvert.SerializeObject(new OffTrigger
    {
      MinChangeFrom = new MetricBound { MarketTrendName = "SharedTrend", Metric = "Breadth", Multiplier = 0 },
      MaxChange = 0
    }, new JsonSerializerSettings { DefaultValueHandling = DefaultValueHandling.Ignore });
    var roundtrip = JsonConvert.DeserializeObject<OffTrigger>(json);
    if (roundtrip.HasMinChange || !roundtrip.HasMaxChange || roundtrip.MaxChange != 0 ||
        roundtrip.MinChangeFrom?.Multiplier != 0 || json.Contains("HasMinChange"))
      throw new InvalidOperationException("Lost bound presence, explicit zero or multiplier when saving.");
    Pass("saving preserves missing bounds and explicit zero");

    // Captured from the previous release, with one omitted bound on each side.
    var rules = new List<HeldMarketDefenseRule>
    {
      new() { Level = 1, Triggers = new()
      {
        new() { Tag = "A", MarketTrendName = "SharedTrend", Metric = "Breadth", MaxChange = 0,
          MarketTrendRelation = "Delta", DeltaLookbackMinutes = 15 },
        new() { Tag = "B", MarketTrendName = "SharedTrend", Metric = "Breadth", MinChange = 20 }
      } }
    };
    const string original = "9abe4debbde1672a5c56eb76c5002b5ada6ee95b0232bb171a55ee01c970924c";
    if (HeldMarketDefensePolicy.PolicyHash(rules) != original)
      throw new InvalidOperationException("The saved defense would be lost on upgrade.");
    var held = rules[0].Triggers[0];
    held.MarketTrendRelation = "DeltaScaled";
    string scaled = HeldMarketDefensePolicy.PolicyHash(rules);
    held.MinChange = Constants.MinTrendChange;
    if (scaled == original || scaled == HeldMarketDefensePolicy.PolicyHash(rules))
      throw new InvalidOperationException("Scaled comparisons distinguish omitted and explicit fixed bounds.");
    Pass("held defense checkpoint identity survives upgrades and detects new comparisons");
  }
}
