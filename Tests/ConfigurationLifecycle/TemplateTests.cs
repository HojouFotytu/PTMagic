using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.ProfitTrailer;

internal static partial class Program
{
  private static void CheckTemplates()
  {
    Check("TEMPLATE opt-in matrix uses the selected Global even with all three files borrowed from DEFAULT", () =>
    {
      using var fixture = new Fixture();
      var settings = fixture.Configuration.AnalyzerSettings;
      var fallback = settings.GlobalSettings[0];
      var risk = settings.GlobalSettings[1];
      risk.PairsProperties = null;
      risk.DCAProperties = null;
      risk.IndicatorsProperties = null;
      Require(!settings.UseTemplate && fallback.UseTemplate == null && risk.UseTemplate == null);
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "SHARED = 7");
      foreach (bool enabled in new[] { false, true })
      foreach (bool? selected in new bool?[] { null, false, true })
      foreach (bool? defaultSwitch in new bool?[] { null, false, true })
      {
        settings.UseTemplate = enabled;
        fallback.UseTemplate = defaultSwitch;
        risk.UseTemplate = selected;
        SettingsHandler.CompileProperties(fixture.Bot, fallback, DateTime.Now);
        Require(fixture.Bot.PairsLines.Contains("SHARED = 7") == (defaultSwitch ?? enabled));
        fixture.SelectRisk();
        Require(fixture.Bot.PairsLines.Contains("SHARED = 7") == (selected ?? enabled));
        Require(fixture.Bot.DCALines.Contains("DEFAULT_DCA_enabled = true"));
        Require(fixture.Bot.IndicatorsLines.Contains("RSI_candle_period = 300"));
      }
      Require(fixture.Sent.Count == 0);
    });

    Check("TEMPLATE merges the trio before market bootstrap, inline overrides, offsets and SMS", () =>
    {
      using var fixture = new Fixture();
      var settings = fixture.Configuration.AnalyzerSettings;
      settings.UseTemplate = true;
      settings.MarketAnalyzer.UseProfitTrailerEnabledPairs = true;
      var risk = settings.GlobalSettings[1];
      var folder = Path.Combine(fixture.Root, Constants.PTMagicPathPresets, "Risk");
      Directory.CreateDirectory(folder);
      string pairs = Path.Combine(folder, "custom.properties");
      string[] local = { "# custom", "max_trading_pairs = 8", "  # enabled_pairs = WRONG",
        "# PTMagic_SingleMarketSettings - stale", "DEFAULT_test = 300", "BTC_old = 1" };
      File.WriteAllLines(pairs, local);
      risk.PairsProperties = new Dictionary<string, object>
      {
        ["File"] = "custom.properties", ["DEFAULT_test_OFFSETPERCENT"] = 50, ["DEFAULT_flag"] = true
      };
      risk.DCAProperties = new Dictionary<string, object> { ["DEFAULT_DCA_trigger_OFFSET"] = 1 };
      risk.IndicatorsProperties = new Dictionary<string, object> { ["RSI_length"] = 18 };
      const string formula = "GLOBAL_A_FORMULA = (x == 2 && y >= 3) ? 5 : 1";
      var shared = new[] { "DEFAULT_test = 10", "# PTMagic_ActiveSetting = TEMPLATE",
        "# common", "MARKET = BTC", "enabled_pairs = ETHBTC", "MAX_TRADING_PAIRS = 12",
        "DEFAULT_flag = false", formula, "! DEFAULT_test = 99",
        "# PTMagic_SingleMarketSettings - old", "BTC_stale = 1" };
      string dir = Path.Combine(fixture.Root, Constants.PTMagicPathPresets, "TEMPLATE");
      Directory.CreateDirectory(dir);
      File.WriteAllLines(Path.Combine(dir, "PAIRS.PROPERTIES"), shared);
      File.WriteAllText(Path.Combine(dir, "dca.properties"), "DEFAULT_DCA_trigger = 4");
      File.WriteAllText(Path.Combine(dir, "INDICATORS.properties"), "RSI_length = 14\nRSI_candle_period = 600");
      fixture.SelectRisk();
      Call(fixture.Bot, "LoadCurrentProfitTrailerProperties");
      var bot = fixture.Bot;
      Require(bot.LastRuntimeSummary.MainMarket == "BTC");
      Require(SettingsHandler.GetMarketPairs(fixture.Configuration, bot.PairsLines, Log) == "ETHBTC");
      Require(bot.PairsLines.Contains("DEFAULT_test = 15") && bot.PairsLines.Contains("DEFAULT_flag = true"));
      Require(bot.PairsLines.Contains("# common") && bot.PairsLines.Contains("# custom") && bot.PairsLines.Contains(formula));
      Require(SettingsHandler.GetPropertiesAsDictionary(bot.PairsLines)["GLOBAL_A_FORMULA"] == "(x == 2 && y >= 3) ? 5 : 1");
      Require(bot.PairsLines.Contains("max_trading_pairs = 8") && !bot.PairsLines.Contains("MAX_TRADING_PAIRS = 12"));
      Require(bot.PairsLines.Single(line => line.Contains("PTMagic_ActiveSetting")) == "# PTMagic_ActiveSetting = Risk");
      Require(!bot.PairsLines.Any(line => line.Contains("BTC_stale") || line.Contains("BTC_old")));
      Require(bot.DCALines.Contains("DEFAULT_DCA_trigger = 5") && bot.DCALines.Contains("DEFAULT_DCA_enabled = true"));
      Require(bot.IndicatorsLines.Contains("RSI_length = 18") && bot.IndicatorsLines.Contains("RSI_candle_period = 300"));
      Require(!bot.IndicatorsLines.Contains("RSI_candle_period = 600"));
      fixture.Sms.PairsProperties = new Dictionary<string, object> { ["DEFAULT_test_OFFSET"] = 2 };
      bot.TriggeredSingleMarketSettings["ETHBTC"] = new List<SingleMarketSetting> { fixture.Sms };
      SettingsHandler.CompileSingleMarketProperties(bot, new Dictionary<string, List<string>>());
      Require(bot.PairsLines.Contains("ETH_test = 17"));
      Require(File.ReadAllLines(pairs).SequenceEqual(local));
      Require(File.ReadAllLines(Path.Combine(dir, "PAIRS.PROPERTIES")).SequenceEqual(shared));
    });

    Check("TEMPLATE custom trio uses each configured filename, never substitutes a missing Global or a lost shared file", () =>
    {
      using var fixture = new Fixture();
      var risk = fixture.Configuration.AnalyzerSettings.GlobalSettings[1];
      risk.UseTemplate = true;
      risk.PairsProperties = new Dictionary<string, object> { ["File"] = "a.properties" };
      risk.DCAProperties = new Dictionary<string, object> { ["File"] = "b.properties" };
      risk.IndicatorsProperties = new Dictionary<string, object> { ["File"] = "c.properties" };
      string folder = Path.Combine(fixture.Root, Constants.PTMagicPathPresets, "Risk");
      Directory.CreateDirectory(folder);
      File.WriteAllText(Path.Combine(folder, "a.properties"), "A = 11");
      File.WriteAllText(Path.Combine(folder, "b.properties"), "B = 12");
      File.WriteAllText(Path.Combine(folder, "c.properties"), "C = 13");
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "MARKET = USDT");
      PresetTemplate.Save(fixture.Root, "DCA.properties", "D = 5");
      PresetTemplate.Save(fixture.Root, "INDICATORS.properties", "E = 6");
      fixture.SelectRisk();
      Require(fixture.Bot.PairsLines.Contains("MARKET = USDT") && fixture.Bot.PairsLines.Contains("A = 11"));
      Require(fixture.Bot.DCALines.Contains("B = 12") && fixture.Bot.DCALines.Contains("D = 5"));
      Require(fixture.Bot.IndicatorsLines.Contains("C = 13") && fixture.Bot.IndicatorsLines.Contains("E = 6"));
      var previous = PresetTemplate.Load(fixture.Root);
      File.Delete(PresetTemplate.FindFiles(fixture.Root)["INDICATORS.properties"]);
      ExpectException<InvalidOperationException>(() => PresetTemplate.Load(fixture.Root, previous));
      File.Delete(Path.Combine(folder, "c.properties"));
      ExpectException<FileNotFoundException>(fixture.CompileClean);
    });

    Check("TEMPLATE edit reaches the same Global, changes only effective payloads and retries a failed delivery", () =>
    {
      using var fixture = new Fixture();
      fixture.Configuration.AnalyzerSettings.UseTemplate = true;
      void Raid(string properties)
      {
        PresetTemplate.Save(fixture.Root, "PAIRS.properties", properties);
        fixture.BeforeRaid();
        Call(fixture.Bot, "LoadCurrentProfitTrailerProperties");
        Call(fixture.Bot, "SaveProfitTrailerProperties");
      }
      Raid("SHARED = 1");
      string first = fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
      Raid("# new comment\nSHARED = 1");
      Require(fixture.Sent.Count == 1 && fixture.Sent[0].Pairs.Contains("SHARED = 1"));
      fixture.Next = ConfigurationDeliveryResult.Failed("offline");
      Raid("SHARED = 2");
      Require(fixture.Sent.Count == 2 && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == first);
      fixture.Next = ConfigurationDeliveryResult.Applied();
      Raid("SHARED = 2");
      Require(fixture.Sent.Count == 3 && fixture.Sent[2].Pairs.Contains("SHARED = 2"));
      Require(fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash != first);
      fixture.SelectRisk();
      Require(fixture.Bot.PairsLines.Contains("SHARED = 2"));
    });

    Check("TEMPLATE cannot be selected and invalid shared files never replace the confirmed trio", () =>
    {
      using var fixture = new Fixture();
      var settings = fixture.Configuration.AnalyzerSettings;
      settings.GlobalSettings.Add(new GlobalSetting { SettingName = "Template" });
      Require(TriggerConfigurationValidator.Validate(settings).Any(error => error.Contains("TEMPLATE")));
      settings.GlobalSettings.RemoveAt(2);
      Call(fixture.Bot, "SaveProfitTrailerProperties");
      string prior = File.ReadAllText(fixture.Checkpoint);
      var pairs = fixture.Bot.PairsLines;
      settings.UseTemplate = true;
      ExpectException<InvalidOperationException>(fixture.CompileClean);
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "SHARED = 1");
      string path = Path.Combine(fixture.Root, Constants.PTMagicPathPresets, "TEMPLATE", "INDICATORS.properties");
      foreach (string bad in new[] { "", "broken", "= 0", "RSI_length = 4\nrsi_LENGTH = 7" })
      {
        File.WriteAllText(path, bad);
        var error = ExpectException<InvalidOperationException>(fixture.CompileClean);
        Require(error.Message.Contains("INDICATORS.properties"));
        Require(ReferenceEquals(pairs, fixture.Bot.PairsLines) && fixture.Sent.Count == 1);
        Require(File.ReadAllText(fixture.Checkpoint) == prior);
      }
      settings.GlobalSettings[0].UseTemplate = false;
      fixture.CompileClean();
      Require(!fixture.Bot.PairsLines.Contains("SHARED = 1"));
      settings.GlobalSettings[0].UseTemplate = true;
      PresetTemplate.Save(fixture.Root, "INDICATORS.properties", "RSI_length = 4");
      File.AppendAllText(fixture.DefaultPreset("indicators.properties"), "RSI_candle_period = 30\n");
      pairs = fixture.Bot.PairsLines;
      ExpectException<InvalidOperationException>(fixture.CompileClean);
      Require(ReferenceEquals(pairs, fixture.Bot.PairsLines));
    });

    Check("TEMPLATE keeps one snapshot through a late FAILSAFE and preserves native sell-only enforcement", () =>
    {
      using var fixture = new Fixture();
      var settings = fixture.Configuration.AnalyzerSettings;
      settings.UseTemplate = true;
      settings.GlobalSettings.Insert(0, new GlobalSetting { SettingName = "FAILSAFE" });
      File.WriteAllText(fixture.DefaultPreset("pairs.properties"), "MARKET = USDT");
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "DEFAULT_sell_only_mode_enabled = false\nSHARED = 1");
      Set(fixture.Bot, "_raidTemplate", new Lazy<PresetTemplate>(() => PresetTemplate.Load(fixture.Root)));
      fixture.CompileClean();
      PresetTemplate.Save(fixture.Root, "PAIRS.properties", "SHARED = 2");
      Set(fixture.Bot, "_raidAnalysisBuilt", false);
      Call(fixture.Bot, "SaveProfitTrailerProperties");
      var sent = fixture.Sent.Single();
      Require(sent.SettingName == "FAILSAFE" && sent.SmsSuppressed && sent.Pairs.Contains("SHARED = 1"));
      Require(sent.Pairs.Contains("DEFAULT_sell_only_mode_enabled = true") &&
        !sent.Pairs.Contains("DEFAULT_sell_only_mode_enabled = false"));
    });
  }
}
