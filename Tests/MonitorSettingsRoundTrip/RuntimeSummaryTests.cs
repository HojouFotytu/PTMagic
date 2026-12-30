using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Monitor._Internal;
using Newtonsoft.Json;

internal static class RuntimeSummaryTests
{
  private static readonly DateTime RaidTime = new(2026, 12, 29, 8, 0, 0, DateTimeKind.Utc);

  internal static void BuildTooltip()
  {
    WithDirectory((root, directory) =>
    {
      var reader = new RuntimeSummaryReader();
      string monitor = BuildIdentity.CommitBuildNumber;
      const string older = "010120200000";
      const string otherRevision = "1111111111111111111111111111111111111111";
      var missing = new BuildStatus(reader.GetCurrent(root));
      Require(!missing.BothKnown && !missing.Mismatch);
      Require(missing.Tooltip == $"Core build unavailable\nMonitor build {monitor}");

      // Pre-upgrade summaries have a revision but no build number.
      RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(new { LastRuntime = RaidTime, SourceRevision = otherRevision }));
      var legacy = new BuildStatus(reader.GetCurrent(root));
      Require(legacy.Mismatch && !legacy.BothKnown && legacy.Tooltip.Contains("Source revisions differ."));
      Require(legacy.Tooltip.StartsWith("Core build unavailable"));
      foreach (string value in new[] { null, "", "unknown", " ", "123", "bad123456789" })
      {
        var invalid = new BuildStatus(new Summary { BuildNumber = value, SourceRevision = "unknown" });
        Require(!invalid.Mismatch && !invalid.BothKnown && invalid.Tooltip == missing.Tooltip);
      }

      var raid = Example();
      raid.BuildNumber = older;
      RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(raid));
      var mismatch = new BuildStatus(reader.GetCurrent(root));
      Require(mismatch.BothKnown && mismatch.Mismatch);
      Require(mismatch.Tooltip == $"Core build {older}\nMonitor build {monitor}\nBuilds differ.");
      Require(new BuildStatus(reader.ReadForStatus(root)).Tooltip == mismatch.Tooltip);

      raid.BuildNumber = monitor;
      raid.SourceRevision = BuildIdentity.SourceRevision;
      RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(raid));
      var match = new BuildStatus(reader.GetCurrent(root));
      Require(match.BothKnown && !match.Mismatch && match.Tooltip == $"Core build {monitor}\nMonitor build {monitor}");
      raid.SourceRevision = otherRevision;
      Require(new BuildStatus(raid).Mismatch);
    });
  }

  internal static void CacheAndRecovery()
  {
    WithDirectory((root, directory) =>
    {
      var reader = new RuntimeSummaryReader();
      string path = Path.Combine(directory, RuntimeSummaryFile.FileName);
      string first = JsonConvert.SerializeObject(Example());
      Require(reader.GetCurrent(root) == null && reader.ReadForStatus(root) == null);
      File.WriteAllText(path, first[..^1]);
      Require(reader.GetCurrent(root) == null);
      File.WriteAllText(path, "{}");
      Require(reader.GetCurrent(root) == null);

      RuntimeSummaryFile.Publish(directory, first);
      var requests = new Summary[16];
      Parallel.For(0, requests.Length, i => requests[i] = reader.GetCurrent(root));
      var page = requests[0];
      Require(requests.All(s => ReferenceEquals(s.MarketSummary, page.MarketSummary)));
      Require(requests.All(s => s.GlobalSettingSummary.Count == 0));
      Require(page.LastRuntime == RaidTime && page.MainMarket == "USDT" && page.DCATriggers[1] == -4);
      Require(page.MarketTrendChanges["M5"].Single().TrendChange == 1.25);
      Require(page.MarketSummary["TESTUSDT"].ActiveSingleSettings.Single().OffTriggers.Single().DeltaLookbackMinutes == 15);
      page.CurrentGlobalSetting = new GlobalSetting { SettingName = "request fallback" };
      page.GlobalSettingSummary.Add(new GlobalSettingSummary());
      var ticker = reader.GetCurrent(root);
      Require(ticker.CurrentGlobalSetting == null && ticker.GlobalSettingSummary.Count == 0);

      // An older Core can still be midway through writing the file. Do not pair
      // a previous raid with an unfinished log or cache the broken replacement.
      string second = first.Replace("USDT", "USDC", StringComparison.Ordinal);
      File.WriteAllText(path, second[..^1]);
      Require(reader.GetCurrent(root).MainMarket == "USDT" && reader.ReadForStatus(root) == null);
      File.WriteAllText(path, second + "broken");
      Require(reader.GetCurrent(root).MainMarket == "USDT");
      RuntimeSummaryFile.Publish(directory, second);
      Require(reader.GetCurrent(root).MainMarket == "USDC" && reader.ReadForStatus(root).MainMarket == "USDC");
      RuntimeSummaryFile.Publish(directory, first);
      Require(reader.GetCurrent(root).MainMarket == "USDT");
      Require(reader.GetCurrent(Path.Combine(root, "another-bot")) == null);
      Require(reader.GetCurrent(root).MainMarket == "USDT");
      File.Delete(path);
      Require(reader.GetCurrent(root) == null);
    });
  }

  internal static void LogIsolation()
  {
    WithDirectory((root, directory) =>
    {
      var reader = new RuntimeSummaryReader();
      string json = JsonConvert.SerializeObject(Example());
      RuntimeSummaryFile.Publish(directory, json);
      var status = reader.ReadForStatus(root);
      Require(JsonConvert.SerializeObject(status) == json);
      var entry = status.GlobalSettingSummary.Single();
      Require(entry.TriggerDetails.Single().DeltaLookbackMinutes == 30);
      Require(entry.MarketMetricSnapshots.Single().Value == 44.75);
      entry.ActiveSeconds = 0;
      entry.MarketMetricSnapshots.Clear();
      Require(reader.GetCurrent(root).GlobalSettingSummary.Count == 0);
      Require(JsonConvert.SerializeObject(reader.ReadForStatus(root)) == json);

      // The file is valid JSON. A field only the log understands must never
      // be deserialized on a dashboard request.
      RuntimeSummaryFile.Publish(directory, json.Replace("44.75", "\"invalid\"").Replace("USDT", "USDC"));
      Require(reader.GetCurrent(root).MainMarket == "USDC" && reader.ReadForStatus(root) == null);
    });
  }

  internal static void Streaming()
  {
    WithDirectory((root, directory) =>
    {
      var reader = new RuntimeSummaryReader();
      var summary = Example();
      RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(summary));
      Require(reader.GetCurrent(root) != null); // Warm the serializer and its buffers.
      summary.MainMarket = "BTC";
      var activation = summary.GlobalSettingSummary.Single();
      var metric = activation.MarketMetricSnapshots.Single();
      activation.MarketMetricSnapshots.AddRange(Enumerable.Repeat(metric, 20000));
      string json = JsonConvert.SerializeObject(summary);
      RuntimeSummaryFile.Publish(directory, json);
      long before = GC.GetAllocatedBytesForCurrentThread();
      var current = reader.GetCurrent(root);
      long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
      Require(current.GlobalSettingSummary.Count == 0 && current.MainMarket == "BTC");
      // Even one ReadAllText would cost at least two bytes per character.
      if (allocated >= json.Length)
        throw new InvalidOperationException($"Reading a {json.Length} character summary allocated {allocated} bytes.");
    });
  }

  private static Summary Example() => new()
  {
    LastRuntime = RaidTime,
    MainMarket = "USDT",
    DCATriggers = { [1] = -4 },
    MarketTrendChanges = { ["M5"] = new() { new MarketTrendChange { TrendChange = 1.25, TrendDateTime = RaidTime } } },
    MarketSummary = { ["TESTUSDT"] = new MarketPairSummary
    {
      ActiveSingleSettings = new() { new SingleMarketSetting
      {
        SettingName = "SMS", OffTriggers = { new OffTrigger { DeltaLookbackMinutes = 15 } }
      } }
    } },
    GlobalSettingSummary = { new GlobalSettingSummary
    {
      SettingName = "Recovery", SwitchDateTime = RaidTime.AddMinutes(-5), ActiveSeconds = 300,
      TriggerDetails = { new GlobalSettingTriggerSummary { Metric = "Breadth", DeltaLookbackMinutes = 30 } },
      MarketMetricSnapshots = { new GlobalSettingMetricSummary { MarketTrendName = "M5", Metric = "Breadth", Value = 44.75 } }
    } }
  };

  private static void WithDirectory(Action<string, string> test)
  {
    string root = Directory.CreateTempSubdirectory("ptm-summary-").FullName;
    string directory = Path.Combine(root, Constants.PTMagicPathData);
    try
    {
      Directory.CreateDirectory(directory);
      test(root, directory);
    }
    finally { Directory.Delete(root, true); }
  }

  private static void Require(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression("success")] string expression = "")
  {
    if (!success) throw new InvalidOperationException(expression);
  }
}
