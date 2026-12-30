using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Newtonsoft.Json;

namespace Monitor.Configuration
{
  /// <summary>Lossless editor values shared by the AJAX pages and form harness.</summary>
  public static class AnalyzerSettingsEditor
  {
    public static string Json(object value) => JsonConvert.SerializeObject(value,
      new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeHtml });

    public static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string PropertyValue(object value) => value switch
    {
      null => "",
      bool flag => flag ? "true" : "false",
      double number => Number(number),
      float number => number.ToString("R", CultureInfo.InvariantCulture),
      IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString()
    };

    public static string Options(IEnumerable<string> choices, string selected)
    {
      List<string> values = choices.ToList();
      if (!String.IsNullOrEmpty(selected) && !values.Contains(selected, StringComparer.OrdinalIgnoreCase))
        values.Insert(0, selected); // Keep an unavailable reference visible until it is repaired.
      return String.Join("", values.Select(value =>
      {
        bool match = String.Equals(value, selected, StringComparison.OrdinalIgnoreCase);
        string saved = match ? selected : value; // Keep original reference spelling on no-edit saves.
        return "<option value=\"" + WebUtility.HtmlEncode(saved) + "\"" +
          (match ? " selected=\"selected\"" : "") + ">" + WebUtility.HtmlEncode(value) + "</option>";
      }));
    }

    public static string ValueModes(string key)
    {
      string mode = key.EndsWith("_OFFSETPERCENT", StringComparison.OrdinalIgnoreCase) ? key.Substring(key.Length - 14)
        : key.EndsWith("_OFFSET", StringComparison.OrdinalIgnoreCase) ? key.Substring(key.Length - 7) : "";
      return String.Join("", new[] { "", "_OFFSET", "_OFFSETPERCENT" }.Select(value =>
        "<option value=\"" + (value.Equals(mode, StringComparison.OrdinalIgnoreCase) ? mode : value) + "\"" +
        (value.Equals(mode, StringComparison.OrdinalIgnoreCase) ? " selected=\"selected\"" : "") + ">" +
        (value == "" ? "Flat value" : value == "_OFFSET" ? "Offset by flat value" : "Offset by percent") + "</option>"));
    }

    public static string RelationOptions(string selected, bool off = false) =>
      Options(off
        ? new[] { "Relative", "RelativeTrigger", "Absolute", "Delta", "DeltaScaled", "DeltaAcceleration" }
        : new[] { "Relative", "Absolute", "Delta", "DeltaScaled", "DeltaAcceleration" }, selected);

    private static object Bound(MetricBound bound, IEnumerable<MarketTrend> trends) => bound == null ? null : new
    {
      metric = bound.Metric,
      marketTrends = Options(trends.Select(trend => trend.Name), bound.MarketTrendName),
      relation = bound.MarketTrendRelation,
      deltaLookbackMinutes = PropertyValue(bound.DeltaLookbackMinutes),
      deltaReferenceMinutes = PropertyValue(bound.DeltaReferenceMinutes),
      deltaLongLookbackMinutes = PropertyValue(bound.DeltaLongLookbackMinutes),
      scope = bound.Scope,
      multiplier = Number(bound.Multiplier)
    };

    public static object[] TriggerRows(IEnumerable<Trigger> triggers, IEnumerable<MarketTrend> trends,
      string settingType, string settingName, string mainMarket) =>
      (triggers ?? Enumerable.Empty<Trigger>()).Select((trigger, index) =>
        TriggerRow(trigger, index, trends, settingType, settingName, mainMarket)).ToArray();

    public static object[] OffTriggerRows(IEnumerable<OffTrigger> triggers, IEnumerable<MarketTrend> trends,
      string settingName, string mainMarket) =>
      (triggers ?? Enumerable.Empty<OffTrigger>()).Select((trigger, index) =>
        TriggerRow(trigger, index, trends, "SingleMarketSetting", settingName, mainMarket)).ToArray();

    private static object TriggerRow(MetricTrigger trigger, int index, IEnumerable<MarketTrend> trends,
      string settingType, string settingName, string mainMarket)
    {
      bool single = settingType == "SingleMarketSetting";
      var off = trigger as OffTrigger;
      var activation = trigger as Trigger;
      return new
      {
        settingType, settingName, mainMarket,
        rowId = "i" + index,
        triggerPrefix = off == null ? "" : "Off",
        kind = off?.HoursSinceTriggered > 0 ? "hours"
          : single && (trigger.Min24hVolume > 0 || trigger.Max24hVolume < Constants.Max24hVolume) ? "volume"
          : single && activation?.AgeDaysLowerThan > 0 ? "age" : "metric",
        metric = trigger.Metric,
        relation = trigger.MarketTrendRelation,
        isDelta = MarketTrendDeltaSelection.IsDeltaRelation(trigger.MarketTrendRelation),
        deltaLookbackMinutes = PropertyValue(trigger.DeltaLookbackMinutes),
        deltaReferenceMinutes = PropertyValue(trigger.DeltaReferenceMinutes),
        deltaLongLookbackMinutes = PropertyValue(trigger.DeltaLongLookbackMinutes),
        tag = trigger.Tag,
        minChange = trigger.HasMinChange ? Number(trigger.MinChange) : "",
        maxChange = trigger.HasMaxChange ? Number(trigger.MaxChange) : "",
        minChangeFrom = Bound(trigger.MinChangeFrom, trends),
        maxChangeFrom = Bound(trigger.MaxChangeFrom, trends),
        min24hVolume = trigger.Min24hVolume == 0 ? "" : Number(trigger.Min24hVolume),
        max24hVolume = trigger.Max24hVolume == Constants.Max24hVolume ? "" : Number(trigger.Max24hVolume),
        coinAgeDays = PropertyValue(activation?.AgeDaysLowerThan),
        hoursSinceTriggered = PropertyValue(off?.HoursSinceTriggered),
        marketTrends = Options(trends.Select(trend => trend.Name), trigger.MarketTrendName),
        marketTrendRelations = RelationOptions(trigger.MarketTrendRelation, off != null)
      };
    }

    public static object[] PropertyRows(Dictionary<string, object> properties, string settingType,
      string settingName, string propertyType) => (properties ?? new Dictionary<string, object>())
      .Select((property, index) =>
      {
        int suffixLength = property.Key.EndsWith("_OFFSETPERCENT", StringComparison.OrdinalIgnoreCase) ? 14
          : property.Key.EndsWith("_OFFSET", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        return (object)new
        {
          settingType, settingName, propertyType,
          rowId = "i" + index,
          propertyKeySimple = property.Key.Substring(0, property.Key.Length - suffixLength),
          value = PropertyValue(property.Value),
          valueModes = ValueModes(property.Key)
        };
      }).ToArray();
  }
}
