using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Core.Main;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer;
using Newtonsoft.Json;

namespace Core.ProfitTrailer
{
  public static class SettingsHandler
  {
    #region "Private methods"

    private static string GetPropertyValue(List<string> propertyLines, string propertyName)
    {
      if (propertyLines == null)
      {
        return "";
      }

      foreach (string line in propertyLines)
      {
        string trimmedLine = line?.Trim() ?? "";
        if (String.IsNullOrEmpty(trimmedLine) || trimmedLine.StartsWith('#'))
        {
          continue;
        }

        int separatorIndex = trimmedLine.IndexOf('=');
        if (separatorIndex < 0)
        {
          continue;
        }

        string linePropertyName = trimmedLine.Substring(0, separatorIndex).Trim();
        if (linePropertyName.Equals(propertyName, StringComparison.InvariantCultureIgnoreCase))
        {
          return trimmedLine.Substring(separatorIndex + 1).Trim();
        }
      }

      return "";
    }

    private static string NormalizeMarketPair(string market, string mainMarket, string exchange)
    {
      string result = market?.Trim() ?? "";
      if (String.IsNullOrEmpty(result) || String.IsNullOrEmpty(mainMarket))
      {
        return result;
      }
      if (result.EndsWith(mainMarket, StringComparison.InvariantCultureIgnoreCase))
      {
        result = result.Substring(0, result.Length - mainMarket.Length);
      }

      return result;
    }

    private static string CalculatePropertyValue(string settingProperty, string oldValueString, string newValueString, out string configPropertyKey)
    {
      int valueMode = Constants.ValueModeDefault;
      configPropertyKey = settingProperty.Trim();
      string result = null;

      if (configPropertyKey.IndexOf("_OFFSETPERCENT") > -1)
      {
        valueMode = Constants.ValueModeOffsetPercent;
        configPropertyKey = configPropertyKey.Replace("_OFFSETPERCENT", "");
      }
      else if (configPropertyKey.IndexOf("_OFFSET") > -1)
      {
        valueMode = Constants.ValueModeOffset;
        configPropertyKey = configPropertyKey.Replace("_OFFSET", "");
      }

      if (newValueString.ToLower().Equals("true") || newValueString.ToLower().Equals("false"))
      {
        result = newValueString.ToLower();
      }
      else
      {
        switch (valueMode)
        {
          case Constants.ValueModeOffset:
            double offsetValue = SystemHelper.TextToDouble(newValueString, 0, "en-US");
            if (offsetValue != 0)
            {
              bool ContainsPercent = false;
              if (oldValueString.Contains("%")) {
                ContainsPercent = true;
                oldValueString = oldValueString.Substring(0, oldValueString.Length - 1);
              }
              double oldValue = SystemHelper.TextToDouble(oldValueString, 0, "en-US");
              result = Math.Round((oldValue + offsetValue), 8).ToString(new System.Globalization.CultureInfo("en-US"));
              if (ContainsPercent){
                result = result +"%";
              }
            }
            break;

          case Constants.ValueModeOffsetPercent:
            double offsetValuePercent = SystemHelper.TextToDouble(newValueString, 0, "en-US");
            if (offsetValuePercent != 0)
            {
              bool ContainsPercent = false;
              if (oldValueString.Contains("%")) {
                ContainsPercent = true;
                oldValueString = oldValueString.Substring(0, oldValueString.Length - 1);
              }
              double oldValue = SystemHelper.TextToDouble(oldValueString, 0, "en-US");
              if (oldValue < 0) offsetValuePercent = offsetValuePercent * -1;
              double oldValueOffset = (oldValue * (offsetValuePercent / 100));

              if (configPropertyKey.Contains("timeout", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("trading_pairs", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("buy_volume", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("listed_days", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("orderbook_depth", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("rebuy_count", StringComparison.InvariantCultureIgnoreCase)
                || configPropertyKey.Contains("buy_volume", StringComparison.InvariantCultureIgnoreCase))
              {
                result = ((int)(Math.Round((oldValue + oldValueOffset), MidpointRounding.AwayFromZero) + .5)).ToString(new System.Globalization.CultureInfo("en-US"));
              }
              else
              {
                result = Math.Round((oldValue + oldValueOffset), 8).ToString(new System.Globalization.CultureInfo("en-US"));
              }
              if (ContainsPercent){
                result = result +"%";
              }
            }
            break;
          default:
            result = newValueString;
            break;
        }
      }
      return result;
    }

    #endregion

    #region "Public interface"

    public static string GetMainMarket(PTMagicConfiguration systemConfiguration, List<string> pairsLines, LogHelper log)
    {
      try
      {
        // Read the exact property key; market-prefixed options and comments
        // must not become the quote currency used to construct API symbols.
        return BinanceAnalyzerCommon.NormalizeMainMarket(GetPropertyValue(pairsLines, "market"));
      }
      catch (ArgumentException error)
      {
        throw new InvalidOperationException("Compiled PAIRS properties require a nonempty 'market' asset code (for example 'market = USDT'). Check the selected setting's PAIRS preset and PairsProperties overrides before loading exchange data.", error);
      }
    }

    public static string GetMarketPairs(PTMagicConfiguration systemConfiguration, List<string> pairsLines, LogHelper log)
    {
      if (systemConfiguration?.GeneralSettings?.Application?.Exchange?.Equals("BinanceFutures", StringComparison.InvariantCultureIgnoreCase) == true)
      {
        BinanceFuturesMarketUniverse.ConfigureProfitTrailerAllowedUnderlyingTypes(pairsLines, systemConfiguration, log);
      }

      if (systemConfiguration?.AnalyzerSettings?.MarketAnalyzer?.UseProfitTrailerEnabledPairs != true)
      {
        return "all";
      }

      string enabledPairs = GetPropertyValue(pairsLines, "enabled_pairs");
      string disabledPairs = GetPropertyValue(pairsLines, "disabled_pairs");

      if (String.IsNullOrWhiteSpace(disabledPairs) || disabledPairs.Equals("false", StringComparison.InvariantCultureIgnoreCase))
      {
        return enabledPairs;
      }

      string mainMarket = GetMainMarket(systemConfiguration, pairsLines, log);
      string exchange = systemConfiguration.GeneralSettings.Application.Exchange;
      HashSet<string> disabledMarkets = new HashSet<string>(
        SystemHelper.ConvertTokenStringToList(disabledPairs, ",")
          .Select(market => NormalizeMarketPair(market, mainMarket, exchange))
          .Where(market => !String.IsNullOrWhiteSpace(market)),
        StringComparer.InvariantCultureIgnoreCase);

      if (disabledMarkets.Count == 0)
      {
        return enabledPairs;
      }

      bool allPairsEnabled = String.IsNullOrWhiteSpace(enabledPairs)
        || enabledPairs.Equals("all", StringComparison.InvariantCultureIgnoreCase)
        || enabledPairs.Equals("true", StringComparison.InvariantCultureIgnoreCase)
        || enabledPairs.Equals("false", StringComparison.InvariantCultureIgnoreCase);

      List<string> enabledMarkets;
      if (allPairsEnabled)
      {
        Dictionary<string, Market> recentMarkets = BaseAnalyzer.GetMarketDataFromFile(systemConfiguration, log, "Exchange", DateTime.UtcNow, "Recent");
        if (recentMarkets == null || recentMarkets.Count == 0)
        {
          log.DoLogWarn("UseProfitTrailerEnabledPairs is enabled, but the current exchange market universe could not be resolved while applying disabled_pairs. Falling back to enabled_pairs only.");
          return enabledPairs;
        }

        enabledMarkets = recentMarkets.Keys
          .Select(market => NormalizeMarketPair(market, mainMarket, exchange))
          .Where(market => !String.IsNullOrWhiteSpace(market))
          .ToList();
      }
      else
      {
        enabledMarkets = SystemHelper.ConvertTokenStringToList(enabledPairs, ",")
          .Select(market => NormalizeMarketPair(market, mainMarket, exchange))
          .Where(market => !String.IsNullOrWhiteSpace(market))
          .ToList();
      }

      List<string> effectiveMarkets = enabledMarkets
        .Where(market => !disabledMarkets.Contains(market))
        .Distinct(StringComparer.InvariantCultureIgnoreCase)
        .ToList();

      log.DoLogInfo("ProfitTrailer pair filters applied for PTMagic analysis: " + effectiveMarkets.Count + " enabled market(s) after disabled_pairs exclusions.");
      return SystemHelper.ConvertListToTokenString(effectiveMarkets, ",", true);
    }

    public static void WriteHeaderLines(string settingsName, DateTime settingsChangeTimestamp, List<string> lines)
    {
      lines.Insert(0, "#");
      lines.Insert(0, "# ####################################");
      lines.Insert(0, "# PTMagic_LastChanged = " + settingsChangeTimestamp.ToShortDateString() + " " + settingsChangeTimestamp.ToShortTimeString());
      lines.Insert(0, "# PTMagic_ActiveSetting = " + SystemHelper.StripBadCode(settingsName, Constants.WhiteListProperties));
      lines.Insert(0, "# ####################################");
    }

    public static Dictionary<string, string> GetPropertiesAsDictionary(List<string> propertyLines)
    {
      var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (string line in propertyLines)
      {
        string key = PresetTemplate.Key(line);
        if (key != null) result[key] = line.Substring(line.IndexOf('=') + 1).Trim();
      }

      return result;
    }

    public static string GetCurrentPropertyValue(Dictionary<string, string> properties, string propertyKey, string fallbackPropertyKey)
    {
      string result = "";

      if (properties.ContainsKey(propertyKey))
      {
        result = properties[propertyKey];
      }
      else if (!fallbackPropertyKey.Equals("") && properties.ContainsKey(fallbackPropertyKey))
      {
        result = properties[fallbackPropertyKey];
      }

      return result;
    }

    public static void CompileProperties(PTMagic ptmagicInstance, GlobalSetting setting, DateTime settingTimestamp)
    {
      var template = ptmagicInstance.GetTemplate(setting);
      // Publish the three groups together, only after the last source has validated.
      var pairs = CompileGroup("Pairs", ptmagicInstance, setting, settingTimestamp, template);
      var dca = CompileGroup("DCA", ptmagicInstance, setting, settingTimestamp, template);
      var indicators = CompileGroup("Indicators", ptmagicInstance, setting, settingTimestamp, template);
      if (template != null || PresetTemplate.InUse(ptmagicInstance.PTMagicConfiguration.AnalyzerSettings))
        GetMainMarket(ptmagicInstance.PTMagicConfiguration, pairs, ptmagicInstance.Log);
      ptmagicInstance.PairsLines = pairs;
      ptmagicInstance.DCALines = dca;
      ptmagicInstance.IndicatorsLines = indicators;
    }

    public static void BuildPropertyLines(string fileType, PTMagic ptmagicInstance, GlobalSetting setting, DateTime settingLastChanged)
    {
      var lines = CompileGroup(fileType, ptmagicInstance, setting, settingLastChanged, ptmagicInstance.GetTemplate(setting));
      ptmagicInstance.GetType().GetProperty(fileType + "Lines").SetValue(ptmagicInstance, lines);
    }

    // Both the Monitor and Core resolve DEFAULT per file. Its UseTemplate switch only
    // governs DEFAULT itself, never another Global borrowing that file.
    public static (string Path, Dictionary<string, object> Properties) ResolvePreset(
      string basePath, string fileType, GlobalSetting setting, GlobalSetting fallback)
    {
      Dictionary<string, object> Group(GlobalSetting owner) => fileType.ToUpperInvariant() switch
      {
        "PAIRS" => owner?.PairsProperties,
        "DCA" => owner?.DCAProperties,
        "INDICATORS" => owner?.IndicatorsProperties,
        _ => throw new ArgumentException("Unknown preset type " + fileType)
      };
      var properties = Group(setting);
      GlobalSetting source = properties?.ContainsKey("File") == true ? setting : fallback;
      var files = Group(source);
      if (files == null || !files.TryGetValue("File", out object name) || String.IsNullOrWhiteSpace(name?.ToString()))
        throw new InvalidOperationException($"Missing {fileType}Properties.File for '{setting.SettingName}' and its DEFAULT fallback.");
      return (SettingsFiles.GetPresetPath(basePath, source.SettingName, name.ToString()), properties);
    }

    private static List<string> CompileGroup(string fileType, PTMagic ptmagicInstance, GlobalSetting setting,
      DateTime settingLastChanged, PresetTemplate template)
    {
      bool headerLinesExist = false;
      List<string> result = new List<string>();
      var fallback = ptmagicInstance.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(
        item => String.Equals(item.SettingName, ptmagicInstance.DefaultSettingName, StringComparison.OrdinalIgnoreCase));
      var (path, properties) = ResolvePreset(Directory.GetCurrentDirectory(), fileType, setting, fallback);
      var fileLines = File.ReadAllLines(path).ToList();
      // Bootstrap reads presets before this raid has measurements. Defer metric overrides
      // instead of putting unresolved reference text in PT lines or change comments.
      if (fileType.Equals("Pairs", StringComparison.OrdinalIgnoreCase) && properties != null &&
          properties.Values.Any(value => PairsMetricFormula.Parse(value) != null))
        properties = properties.Where(entry => PairsMetricFormula.Parse(entry.Value) == null)
          .ToDictionary(entry => entry.Key, entry => entry.Value);
      if (template != null)
      {
        fileLines = template.Merge(fileType, fileLines, path, out _, out var overridden);
        if (overridden.Count > 0)
          ptmagicInstance.Log.DoLogDebug($"Global '{setting.SettingName}' overrides TEMPLATE in {fileType}: " +
            String.Join(", ", overridden));
      }

      foreach (string line in fileLines)
      {
        if (PresetTemplate.IsMarker(line, "PTMagic_ActiveSetting"))
        {
          result.Add("# PTMagic_ActiveSetting = " + setting.SettingName);
          headerLinesExist = true;
        }
        else if (PresetTemplate.IsMarker(line, "PTMagic_LastChanged"))
        {
          result.Add("# PTMagic_LastChanged = " + settingLastChanged.ToShortDateString() + " " + settingLastChanged.ToShortTimeString());
        }
        else if (PresetTemplate.IsSmsBoundary(line))
        {
          break;
        }
        else
        {
          bool substituted = false;
          if (properties != null && PresetTemplate.Key(line) != null)
          {
            foreach (string key in properties.Keys)
            {
              if (key == "File") continue;
              if (!BuildPropertyLine(result, setting.SettingName, line, properties, key)) continue;
              substituted = true;
              break;
            }
          }
          if (!substituted) result.Add(line);
        }
      }

      if (!headerLinesExist)
      {
        WriteHeaderLines(setting.SettingName, settingLastChanged, result);
      }

      return result;
    }

    public static bool BuildPropertyLine(List<string> result, string settingName, string line, Dictionary<string, object> properties, string settingProperty)
    {
      bool madeSubstitutions = false;

      string propertyKey;

      var lineParts = line.Trim().Split('=', 2);

      string linePropertyName = lineParts[0].Trim();
      string newValueString = SystemHelper.PropertyToString(properties[settingProperty]);
      string oldValueString = lineParts[1].Trim();

      newValueString = CalculatePropertyValue(settingProperty, oldValueString, newValueString, out propertyKey);

      if (linePropertyName.Equals(propertyKey, StringComparison.InvariantCultureIgnoreCase))
      {
        madeSubstitutions = true;
        line = propertyKey + " = " + newValueString;

        string previousLine = result.LastOrDefault() ?? "";
        if (previousLine.IndexOf("PTMagic changed line", StringComparison.InvariantCultureIgnoreCase) > -1)
        {
          result.RemoveAt(result.Count - 1);
        }
        else
        {
          result.Add(String.Format("# PTMagic changed {5} for setting '{0}' from value '{1}' to '{2}' on {3} {4}", settingName, oldValueString, newValueString, DateTime.Now.ToShortDateString(), DateTime.Now.ToShortTimeString(), linePropertyName));
        }
        result.Add(line);
      }

      return madeSubstitutions;
    }

    public static List<KeyValuePair<string, string>> CompileSingleMarketProperties(PTMagic ptmagicInstance, Dictionary<string, List<string>> matchedTriggers)
    {
      try
      {
        List<KeyValuePair<string, string>> smsApplied = new List<KeyValuePair<string, string>>();
        List<string> globalPairsLines = new List<string>();
        List<string> globalDCALines = new List<string>();
        List<string> globalIndicatorsLines = new List<string>();

        List<string> newPairsLines = new List<string>();
        List<string> newDCALines = new List<string>();
        List<string> newIndicatorsLines = new List<string>();

        foreach (string pairsLine in ptmagicInstance.PairsLines)
        {
          if (pairsLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            break;
          }
          else
          {
            string globalPairsLine = pairsLine;
            globalPairsLines.Add(globalPairsLine);
          }
        }

        newPairsLines.Add("# PTMagic_SingleMarketSettings - Written on " + DateTime.Now.ToString());
        newPairsLines.Add("# ########################################################################");
        newPairsLines.Add("#");

        foreach (string dcaLine in ptmagicInstance.DCALines)
        {
          if (dcaLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            break;
          }
          else
          {
            string globalDCALine = dcaLine;
            globalDCALines.Add(globalDCALine);
          }
        }

        newDCALines.Add("# PTMagic_SingleMarketSettings - Written on " + DateTime.Now.ToString());
        newDCALines.Add("# ########################################################################");
        newDCALines.Add("#");

        foreach (string indicatorsLine in ptmagicInstance.IndicatorsLines)
        {
          if (indicatorsLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            break;
          }
          else
          {
            string globalIndicatorsLine = indicatorsLine;
            globalIndicatorsLines.Add(globalIndicatorsLine);
          }
        }

        // An ordinary SMS offset must see the effective numeric Global value.
        Dictionary<string, string> globalPairsProperties = SettingsHandler.GetPropertiesAsDictionary(
          PairsMetricFormula.RenderGlobal(ptmagicInstance, globalPairsLines));
        Dictionary<string, string> globalDCAProperties = SettingsHandler.GetPropertiesAsDictionary(globalDCALines);
        Dictionary<string, string> globalIndicatorsProperties = SettingsHandler.GetPropertiesAsDictionary(globalIndicatorsLines);

        newIndicatorsLines.Add("# PTMagic_SingleMarketSettings - Written on " + DateTime.Now.ToString());
        newIndicatorsLines.Add("# ########################################################################");
        newIndicatorsLines.Add("#");

        foreach (string marketPair in ptmagicInstance.TriggeredSingleMarketSettings.Keys.OrderBy(k => k))
        {
          Dictionary<string, object> pairsPropertiesToApply = new Dictionary<string, object>();
          Dictionary<string, object> dcaPropertiesToApply = new Dictionary<string, object>();
          Dictionary<string, object> indicatorsPropertiesToApply = new Dictionary<string, object>();

          foreach (SingleMarketSetting setting in ptmagicInstance.TriggeredSingleMarketSettings[marketPair])
          {
            foreach (string settingPairsProperty in setting.PairsProperties.Keys)
            {
              if (!pairsPropertiesToApply.ContainsKey(settingPairsProperty))
              {
                pairsPropertiesToApply.Add(settingPairsProperty, setting.PairsProperties[settingPairsProperty]);
              }
              else
              {
                pairsPropertiesToApply[settingPairsProperty] = setting.PairsProperties[settingPairsProperty];
              }
            }

            foreach (string settingDCAProperty in setting.DCAProperties.Keys)
            {
              if (!dcaPropertiesToApply.ContainsKey(settingDCAProperty))
              {
                dcaPropertiesToApply.Add(settingDCAProperty, setting.DCAProperties[settingDCAProperty]);
              }
              else
              {
                dcaPropertiesToApply[settingDCAProperty] = setting.DCAProperties[settingDCAProperty];
              }
            }

            foreach (string settingIndicatorsProperty in setting.IndicatorsProperties.Keys)
            {
              if (!indicatorsPropertiesToApply.ContainsKey(settingIndicatorsProperty))
              {
                indicatorsPropertiesToApply.Add(settingIndicatorsProperty, setting.IndicatorsProperties[settingIndicatorsProperty]);
              }
              else
              {
                indicatorsPropertiesToApply[settingIndicatorsProperty] = setting.IndicatorsProperties[settingIndicatorsProperty];
              }
            }

            smsApplied.Add(new KeyValuePair<string, string>(marketPair, setting.SettingName));
          }

          newPairsLines = BuildMarketProperties(ptmagicInstance.LastRuntimeSummary.MainMarket, marketPair, ptmagicInstance.TriggeredSingleMarketSettings[marketPair], pairsPropertiesToApply, matchedTriggers, globalPairsProperties, newPairsLines, ptmagicInstance.PTMagicConfiguration, ptmagicInstance.Log, pairs: true, recorder: ptmagicInstance.PairsRecorder);
          newDCALines = SettingsHandler.BuildPropertyLinesForSingleMarketSetting(ptmagicInstance.LastRuntimeSummary.MainMarket, marketPair, ptmagicInstance.TriggeredSingleMarketSettings[marketPair], dcaPropertiesToApply, matchedTriggers, globalDCAProperties, newDCALines, ptmagicInstance.PTMagicConfiguration, ptmagicInstance.Log);
          newIndicatorsLines = SettingsHandler.BuildPropertyLinesForSingleMarketSetting(ptmagicInstance.LastRuntimeSummary.MainMarket, marketPair, ptmagicInstance.TriggeredSingleMarketSettings[marketPair], indicatorsPropertiesToApply, matchedTriggers, globalIndicatorsProperties, newIndicatorsLines, ptmagicInstance.PTMagicConfiguration, ptmagicInstance.Log);
        }

        globalPairsLines.AddRange(newPairsLines);
        globalDCALines.AddRange(newDCALines);
        globalIndicatorsLines.AddRange(newIndicatorsLines);

        ptmagicInstance.PairsLines = globalPairsLines;
        ptmagicInstance.DCALines = globalDCALines;
        ptmagicInstance.IndicatorsLines = globalIndicatorsLines;

        return smsApplied;
      }
      catch (Exception ex)
      {
        ptmagicInstance.Log.DoLogCritical("Critical error while writing settings!", ex);
        throw;
      }
    }

    public static List<string> BuildPropertyLinesForSingleMarketSetting(string mainMarket, string marketPair, List<SingleMarketSetting> appliedSettings, Dictionary<string, object> properties, Dictionary<string, List<string>> matchedTriggers, Dictionary<string, string> fullProperties, List<string> newPropertyLines, PTMagicConfiguration systemConfiguration, LogHelper log, bool pairs = false) =>
      BuildMarketProperties(mainMarket, marketPair, appliedSettings, properties, matchedTriggers, fullProperties,
        newPropertyLines, systemConfiguration, log, pairs, null);

    private static List<string> BuildMarketProperties(string mainMarket, string marketPair,
      List<SingleMarketSetting> appliedSettings, Dictionary<string, object> properties,
      Dictionary<string, List<string>> matchedTriggers, Dictionary<string, string> fullProperties,
      List<string> newPropertyLines, PTMagicConfiguration systemConfiguration, LogHelper log,
      bool pairs, PairsMetricRecorder recorder)
    {
      if (properties.Keys.Count > 0)
      {
        string appliedSettingsStringList = "";
        foreach (SingleMarketSetting sms in appliedSettings)
        {
          if (!appliedSettingsStringList.Equals(""))
          {
            appliedSettingsStringList += ", ";
          }

          appliedSettingsStringList += sms.SettingName;
        }

        newPropertyLines.Add("# " + marketPair + ": " + appliedSettingsStringList);

        foreach (string settingProperty in properties.Keys)
        {
          string propertyKey = settingProperty;

          string propertyKeyName = propertyKey.Replace("_OFFSETPERCENT", "");
          propertyKeyName = propertyKeyName.Replace("_OFFSET", "");

          // Resolve only the winning assignment, using the full exchange symbol before PT key conversion.
          var reference = pairs ? PairsMetricFormula.Parse(properties[settingProperty]) : null;
          var resolution = reference?.Resolve(systemConfiguration, marketPair);
          string newValueString = resolution?.Text
            ?? SystemHelper.PropertyToString(properties[settingProperty]);
          string oldValueString = SettingsHandler.GetCurrentPropertyValue(fullProperties, propertyKeyName, propertyKeyName.Replace("ALL_", "DEFAULT_"));

          newValueString = CalculatePropertyValue(settingProperty, oldValueString, newValueString, out propertyKey);

          string propertyMarketName = marketPair;
          propertyMarketName = propertyMarketName.Replace(mainMarket, "").Replace("_", "").Replace("-", "");

          string propertyKeyString = "";
          if (propertyKey.StartsWith("ALL", StringComparison.InvariantCultureIgnoreCase))
          {
            propertyKeyString = propertyKey.Replace("ALL", propertyMarketName, StringComparison.InvariantCultureIgnoreCase);
          }
          else if (propertyKey.StartsWith("DEFAULT", StringComparison.InvariantCultureIgnoreCase))
          {
            propertyKeyString = propertyKey.Replace("DEFAULT", propertyMarketName, StringComparison.InvariantCultureIgnoreCase);
          }
          else
          {
            if (propertyKey.StartsWith("_", StringComparison.InvariantCultureIgnoreCase))
            {
              propertyKeyString = propertyMarketName + propertyKey;
            }
            else
            {
              propertyKeyString = propertyMarketName + "_" + propertyKey;
            }
          }

          newPropertyLines.Add(propertyKeyString + " = " + newValueString);
          if (recorder != null)
          {
            // Merge order above is last assignment wins. Resolve the owner only for metric keys.
            string owner = reference == null ? null : appliedSettings.LastOrDefault(
              sms => sms.PairsProperties.ContainsKey(settingProperty))?.SettingName;
            recorder.Record(propertyKeyString, settingProperty, reference, resolution.GetValueOrDefault(),
              newValueString, marketPair, owner);
          }
        }
      }

      return newPropertyLines;
    }

    public static bool RemoveSingleMarketSettings(PTMagic ptmagicInstance)
    {
      bool result = false;
      try
      {
        List<string> cleanedUpPairsLines = new List<string>();
        List<string> cleanedUpDCALines = new List<string>();
        List<string> cleanedUpIndicatorsLines = new List<string>();

        bool removedPairsSingleMarketSettings = false;
        foreach (string pairsLine in ptmagicInstance.PairsLines)
        {
          if (pairsLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            removedPairsSingleMarketSettings = true;
            break;
          }
          else
          {
            string newPairsLine = pairsLine;
            cleanedUpPairsLines.Add(newPairsLine);
          }
        }

        bool removedDCASingleMarketSettings = false;
        foreach (string dcaLine in ptmagicInstance.DCALines)
        {
          if (dcaLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            removedDCASingleMarketSettings = true;
            break;
          }
          else
          {
            string newDCALine = dcaLine;
            cleanedUpDCALines.Add(newDCALine);
          }
        }

        bool removedIndicatorsSingleMarketSettings = false;
        foreach (string indicatorsLine in ptmagicInstance.IndicatorsLines)
        {
          if (indicatorsLine.IndexOf("PTMagic_SingleMarketSettings", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            removedIndicatorsSingleMarketSettings = true;
            break;
          }
          else
          {
            string newIndicatorsLine = indicatorsLine;
            cleanedUpIndicatorsLines.Add(newIndicatorsLine);
          }
        }

        ptmagicInstance.PairsLines = cleanedUpPairsLines;
        ptmagicInstance.DCALines = cleanedUpDCALines;
        ptmagicInstance.IndicatorsLines = cleanedUpIndicatorsLines;

        result = removedPairsSingleMarketSettings || removedDCASingleMarketSettings || removedIndicatorsSingleMarketSettings;
      }
      catch (Exception ex)
      {
        ptmagicInstance.Log.DoLogCritical("Critical error while writing settings!", ex);
      }

      return result;
    }
    #endregion
  }
}
