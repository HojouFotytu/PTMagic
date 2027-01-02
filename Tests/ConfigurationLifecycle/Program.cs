using System.Net;
using System.Reflection;
using System.Text;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Engine = Core.Main.PTMagic;

internal static partial class Program
{
  private static readonly LogHelper Log = new LogHelper(NullLogger<LogHelper>.Instance);
  private static int _passed;
  private static readonly string[] InvalidMainMarkets =
    { null, "", " \t ", "US DT", "USD/T", "USD_T", "USDT?symbol=BTC", "USDT=USD", "\"USDT\"", "USD\uFF34", "u\u017Fdt" };

  private static int Main()
  {
    try
    {
      CheckDeliveryTrace();
      CheckDerivedPairsFormulas();
      CheckMetricComparisons();
      Check("Candle clock aligns matching Futures schedules only", () =>
      {
        Require(CandleRaidSchedule.Aligned("BinanceFutures", 5, 5) &&
          CandleRaidSchedule.Aligned("binancefutures", 3, 3) &&
          !CandleRaidSchedule.Aligned("BinanceFutures", 2, 5) &&
          !CandleRaidSchedule.Aligned("BinanceFutures", 5, 3) &&
          !CandleRaidSchedule.Aligned("Binance", 5, 5));
        var offset = CandleRaidSchedule.Offset("one", "/a");
        Require(offset >= TimeSpan.FromSeconds(2) && offset < TimeSpan.FromSeconds(15) &&
          offset == CandleRaidSchedule.Offset("one", "/a") && offset != CandleRaidSchedule.Offset("two", "/b"));
      });
      Check("UTC timer restart, delayed callback and source switch skip missed slots without drift", () =>
      {
        var start = new DateTimeOffset(2026, 12, 17, 23, 59, 59, TimeSpan.FromHours(9));
        var offset = TimeSpan.FromSeconds(4);
        var boundary = start.AddSeconds(1).ToUniversalTime();
        var first = CandleRaidSchedule.Next(start, 5, offset);
        Require(first == boundary + offset && first.Offset == TimeSpan.Zero);
        Require(CandleRaidSchedule.Next(first.AddSeconds(13), 5, offset) == first.AddMinutes(5));
        Require(CandleRaidSchedule.Next(first.AddMinutes(11), 5, offset) == first.AddMinutes(15));
        Require(CandleRaidSchedule.Next(first, 3, offset) == first.AddMinutes(3));
        Require(CandleRaidSchedule.AlreadyObserved(boundary, first, 5) &&
          !CandleRaidSchedule.AlreadyObserved(boundary.AddMilliseconds(-1), first, 5) &&
          !CandleRaidSchedule.AlreadyObserved(null, first, 5));
      });
      Check("runtime summary replacement preserves an open reader and distinguishes equal-size updates", () =>
      {
        using var fixture = new Fixture();
        string directory = Path.Combine(fixture.Root, Constants.PTMagicPathData);
        string path = Path.Combine(directory, "LastRuntimeSummary.json");
        const string first = "{\"MainMarket\":\"USDT\"}";
        const string second = "{\"MainMarket\":\"USDC\"}";
        RuntimeSummaryFile.Publish(directory, first);
        DateTime initial = File.GetLastWriteTimeUtc(path);
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
          FileShare.ReadWrite | FileShare.Delete));
        RuntimeSummaryFile.Publish(directory, second);
        Require(reader.ReadToEnd() == first && File.ReadAllText(path) == second);
        Require(File.GetLastWriteTimeUtc(path) > initial);
      });
      Check("delivery summary reports the running Core build alongside its version and source revision", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.CurrentVersion = typeof(BuildIdentity).Assembly.GetName().Version;
        Call(fixture.Bot, "UpdateDeliverySummary");
        var summary = fixture.Bot.LastRuntimeSummary;
        Require(summary.Version == fixture.Bot.CurrentVersion.ToString(3));
        Require(summary.BuildNumber == BuildIdentity.CommitBuildNumber && summary.SourceRevision == BuildIdentity.SourceRevision);
      });
      Check("failed raid publication retains switch metrics and updates the current delivery state", () =>
      {
        using var fixture = new Fixture();
        string directory = Path.Combine(fixture.Root, Constants.PTMagicPathData);
        var previous = new Summary { MainMarket = "USDT", LastRuntime = fixture.Bot.LastRuntime.AddMinutes(-5), BuildNumber = "stale" };
        previous.GlobalSettingSummary.Add(new GlobalSettingSummary
        {
          SettingName = "Risk", SwitchDateTime = previous.LastRuntime,
          MarketMetricSnapshots = { new GlobalSettingMetricSummary { Metric = "Breadth", Value = 41.25 } }
        });
        RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(previous));
        Call(fixture.Bot, "PersistFailedRaidSummary");
        var saved = JsonConvert.DeserializeObject<Summary>(File.ReadAllText(Path.Combine(directory, "LastRuntimeSummary.json")));
        Require(saved.LastRuntime == fixture.Bot.LastRuntime && saved.ConfigurationDeliveryStatus == "Deferred");
        Require(saved.BuildNumber == BuildIdentity.CommitBuildNumber && saved.SourceRevision == BuildIdentity.SourceRevision);
        Require(saved.MainMarket == "USDT" && saved.GlobalSettingSummary.Single().MarketMetricSnapshots.Single().Value == 41.25);
      });
      Check("a failed runtime summary replacement cleans up the staging file", () =>
      {
        using var fixture = new Fixture();
        string directory = Path.Combine(fixture.Root, Constants.PTMagicPathData);
        string blocked = Path.Combine(directory, "LastRuntimeSummary.json");
        Directory.CreateDirectory(blocked);
        Exception failure = ExpectException<Exception>(() => RuntimeSummaryFile.Publish(directory, "{}"));
        Require(failure is IOException or UnauthorizedAccessException);
        Require(Directory.Exists(blocked) && !Directory.EnumerateFiles(directory, "*.tmp").Any());
      });
      Check("AnalyzerState writes use a persistent file lock rather than a named OS mutex", () =>
      {
        using var fixture = new Fixture();
        string dataDir = Path.Combine(fixture.Root, "_data");
        string statePath = Path.Combine(dataDir, "AnalyzerState");
        string lockPath = Path.Combine(dataDir, "AnalyzerState.lock");
        fixture.Bot.State = 3;
        fixture.Bot.WriteStateToFile();
        Require(File.Exists(lockPath) && File.ReadAllText(statePath) == "3");
        Require(AnalyzerStateFile.Read(dataDir) == 3);

        // Hold the same file independently: the production writer must wait,
        // keep the previous state intact, and then finish after release.
        using var started = new ManualResetEventSlim(false);
        Task secondWrite;
        using (var held = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
          secondWrite = Task.Run(() =>
          {
            started.Set();
            fixture.Bot.State = 7;
            fixture.Bot.WriteStateToFile();
          });
          Require(started.Wait(TimeSpan.FromSeconds(2)));
          Require(!secondWrite.Wait(TimeSpan.FromMilliseconds(150)));
          Require(File.ReadAllText(statePath) == "3");
        }
        Require(secondWrite.Wait(TimeSpan.FromSeconds(5)));
        Require(File.ReadAllText(statePath) == "7" && File.Exists(lockPath));
        Require(AnalyzerStateFile.Read(dataDir) == 7);

        // Different fixture directories must not contend on one old global lock.
        using var independent = new Fixture();
        independent.Bot.State = 11;
        independent.Bot.WriteStateToFile();
        Require(File.ReadAllText(Path.Combine(independent.Root, "_data", "AnalyzerState")) == "11");
        Require(File.ReadAllText(statePath) == "7");
      });
      Check("Futures first-seen progress keeps prefix dots and completion on one console line", () =>
      {
        using var fixture = new Fixture();
        string[] symbols = { "AAAUSDT", "BBBUSDT", "CCCUSDT" };
        var markets = symbols.ToDictionary(symbol => symbol, symbol =>
          new Market { Name = symbol, Symbol = symbol });
        var infos = new System.Collections.Concurrent.ConcurrentDictionary<string, MarketInfo>(
          StringComparer.OrdinalIgnoreCase);
        foreach (string symbol in symbols)
          infos[symbol] = new MarketInfo { Name = symbol, FirstSeen = DateTime.UtcNow.AddDays(-1) };
        TextWriter original = Console.Out;
        using var captured = new StringWriter();
        try
        {
          Console.SetOut(captured);
          // All first-seen observations are already cached; this production
          // path must perform zero HTTP requests.
          Core.MarketAnalyzer.BinanceFutures.CheckFirstSeenDatesAsync(
            markets, infos, fixture.Configuration, Log).GetAwaiter().GetResult();
        }
        finally
        {
          Console.SetOut(original);
        }
        Require(captured.ToString().Length == 0,
          "First-seen checks must not write console progress dots.");
        Require(symbols.All(symbol => infos[symbol].FirstSeen > Constants.confMinDate));

        using var interrupted = new StringWriter();
        try
        {
          Console.SetOut(interrupted);
          ExpectException<OperationCanceledException>(() =>
            Core.MarketAnalyzer.BinanceFutures.CheckFirstSeenDatesAsync(
              markets, infos, fixture.Configuration, Log, new CancellationToken(true))
              .GetAwaiter().GetResult());
        }
        finally
        {
          Console.SetOut(original);
        }
        Require(interrupted.ToString().Length == 0,
          "Cancelled first-seen checks must not write console progress dots.");
      });
      Check("Futures analyzer underlying types filter historical and SMS populations", () =>
      {
        using var fixture = new Fixture();
        var universeType = typeof(Core.MarketAnalyzer.BinanceFuturesMarketUniverse);
        var metadataField = universeType.GetField("_metadata", BindingFlags.Static | BindingFlags.NonPublic);
        var raidUniverseField = universeType.GetField("_raidAnalyzerUniverse", BindingFlags.Static | BindingFlags.NonPublic);
        var originalMetadata = metadataField.GetValue(null);
        var originalRaidUniverse = raidUniverseField.GetValue(null);
        try
        {
          metadataField.SetValue(null, new Dictionary<string, Core.MarketAnalyzer.BinanceFuturesMarketMetadata>(StringComparer.InvariantCultureIgnoreCase)
          {
            ["BTCUSDT"] = new Core.MarketAnalyzer.BinanceFuturesMarketMetadata { Symbol = "BTCUSDT", UnderlyingType = "COIN" },
            ["ETHUSDT"] = new Core.MarketAnalyzer.BinanceFuturesMarketMetadata { Symbol = "ETHUSDT", UnderlyingType = "COIN" },
            ["NVDAUSDT"] = new Core.MarketAnalyzer.BinanceFuturesMarketMetadata { Symbol = "NVDAUSDT", UnderlyingType = "EQUITY" },
            ["XAUUSDT"] = new Core.MarketAnalyzer.BinanceFuturesMarketMetadata { Symbol = "XAUUSDT", UnderlyingType = "COMMODITY" }
          });
          fixture.Configuration.AnalyzerSettings.MarketAnalyzer.IncludedUnderlyingTypes = new List<string> { "COIN" };
          Core.MarketAnalyzer.BinanceFuturesMarketUniverse.BeginRaidEligibilityCache();
          string[] all = { "BTCUSDT", "ETHUSDT", "NVDAUSDT", "XAUUSDT" };
          var eligible = Core.MarketAnalyzer.BinanceFuturesMarketUniverse.FilterMarketNames(all, fixture.Configuration);
          Require(eligible.SequenceEqual(new[] { "BTCUSDT", "ETHUSDT" }));

          // Unrestricted PT pairs and explicit PT lists both obey the filter.
          fixture.Bot.ExchangeMarketList = all.ToList();
          fixture.Bot.MarketList = new List<string>();
          Call(fixture.Bot, "BuildMarketList");
          Require(fixture.Bot.MarketList.SequenceEqual(eligible));
          fixture.Configuration.AnalyzerSettings.MarketAnalyzer.UseProfitTrailerEnabledPairs = true;
          fixture.Bot.PairsLines.Add("enabled_pairs = BTC,NVDA");
          fixture.Bot.MarketList = new List<string>();
          Call(fixture.Bot, "BuildMarketList");
          Require(fixture.Bot.MarketList.SequenceEqual(new[] { "BTCUSDT" }));

          var frozen = new AnalyzerUniverseSnapshot(DateTimeOffset.UtcNow, "USDT",
            new[] {
              new AnalyzerUniverseMarket { Symbol = "BTCUSDT", UnderlyingType = "COIN" },
              new AnalyzerUniverseMarket { Symbol = "ETHUSDT", UnderlyingType = "COIN" }
            });
          Require(Core.MarketAnalyzer.BinanceFuturesMarketUniverse.DescribeEvaluatedUnderlyingTypes(frozen) == "COIN (2)");
        }
        finally
        {
          metadataField.SetValue(null, originalMetadata);
          raidUniverseField.SetValue(null, originalRaidUniverse);
        }
      });
      Check("global setting log captures all global metrics and highlights trigger membership regardless of result", () =>
      {
        var trends = new[]
        {
          new MarketTrend { Name = "M15", TrendMinutes = 15, Metrics = "PriceTrend,Breadth,ATRP" },
          new MarketTrend { Name = "H3", TrendMinutes = 180, Metrics = "MedianPriceTrend" }
        };
        var analyses = new Dictionary<string, MarketTrendAnalysisSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
          ["M15"] = new MarketTrendAnalysisSnapshot
          {
            MarketTrendName = "M15",
            MarketMetrics = new Dictionary<string, FeatureValueSnapshot>
            {
              ["PriceTrend"] = new FeatureValueSnapshot { Value = 0.5, IsValid = true },
              ["Breadth"] = new FeatureValueSnapshot { Value = 42.0, IsValid = true }
            }
          },
          ["H3"] = new MarketTrendAnalysisSnapshot
          {
            MarketTrendName = "H3",
            MarketMetrics = new Dictionary<string, FeatureValueSnapshot>
            {
              ["MedianPriceTrend"] = new FeatureValueSnapshot { Value = -1.25, IsValid = true }
            }
          }
        };
        var selected = new[]
        {
          new GlobalSettingTriggerSummary { MarketTrendName = "M15", Metric = "PriceTrend", Result = "FALSE" },
          new GlobalSettingTriggerSummary { MarketTrendName = "H3", Metric = "MedianPriceTrend", Result = "TRUE" }
        };
        var captured = GlobalSettingMetricLogSnapshotBuilder.Capture(trends, analyses, selected);
        Require(captured.Count == 4);
        Require(captured.Single(x => x.MarketTrendName == "M15" && x.Metric == "PriceTrend").UsedInTriggerSet);
        Require(captured.Single(x => x.MarketTrendName == "H3").UsedInTriggerSet);
        Require(!captured.Single(x => x.MarketTrendName == "M15" && x.Metric == "Breadth").UsedInTriggerSet);
        Require(captured.Single(x => x.MarketTrendName == "M15" && x.Metric == "PriceTrend").Value == 0.5);
        Require(captured.Single(x => x.Metric == "ATRP").IsAssetMetric);
        Require(!captured.Single(x => x.Metric == "ATRP").Value.HasValue);
        Require(captured.Single(x => x.MarketTrendName == "H3").TriggerConditionTrue);
        Require(!captured.Single(x => x.MarketTrendName == "M15" && x.Metric == "PriceTrend").TriggerConditionTrue);
        analyses["M15"] = new MarketTrendAnalysisSnapshot { MarketTrendName = "M15" };
        Require(captured.Single(x => x.MarketTrendName == "M15" && x.Metric == "PriceTrend").Value == 0.5);
      });
      Check("global breadth event triggers preserve zero, no event and unavailable states", () =>
      {
        using var fixture = new Fixture();
        const string direction = MarketTrendMetrics.BreadthExtremeDirection;
        const string age = MarketTrendMetrics.BreadthExtremeAgeMinutes;
        const string high = MarketTrendMetrics.BreadthHighAgeMinutes;
        const string low = MarketTrendMetrics.BreadthLowAgeMinutes;
        var trend = new MarketTrend { Name = "B15", TrendMinutes = 15, Metrics = String.Join(",", direction, age, high, low) };
        var settings = fixture.Configuration.AnalyzerSettings;
        settings.MarketAnalyzer.MarketTrends.Add(trend);
        var field = typeof(BinanceFuturesAnalyticsRuntime).GetField("_currentTrendAnalyses", BindingFlags.Static | BindingFlags.NonPublic);
        object original = field.GetValue(null);
        try
        {
          var results = new Dictionary<string, FeatureValueSnapshot>();
          field.SetValue(null, new Dictionary<string, MarketTrendAnalysisSnapshot> {
            [trend.Name] = new MarketTrendAnalysisSnapshot { MarketTrendName = trend.Name, MarketMetrics = results } });
          foreach (var pair in new[] { (-1, 0), (1, 1445) })
          {
            results[direction] = new FeatureValueSnapshot { IsValid = true, Value = pair.Item1 };
            results[age] = new FeatureValueSnapshot { IsValid = true, Value = pair.Item2 };
            Require(MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, direction, out var d, out _) && d == pair.Item1);
            Require(MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, age, out var a, out _) && a == pair.Item2);
          }
          results[high] = new FeatureValueSnapshot { IsValid = true, Value = 1445 };
          results[low] = new FeatureValueSnapshot { IsValid = true, Value = 1690 };
          Require(MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, high, out var h, out _) && h == 1445);
          Require(MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, low, out var l, out _) && l == 1690);
          results[direction] = new FeatureValueSnapshot { IsValid = true, Value = 0 };
          Require(MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, direction, out var none, out _) && none == 0);
          foreach (var metric in new[] { direction, age, high, low })
            Require(!MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, metric, "Delta", out _, out _));
          results[age] = new FeatureValueSnapshot { InvalidReason = "incomplete" };
          Require(!MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, age, out _, out var error) && error.Contains("incomplete"));
          Require(MarketTrendMetricTriggerResolver.GetUnit(age) == " min" && MarketTrendMetricTriggerResolver.GetUnit(direction) == "");
          settings.MarketAnalyzer.CandleIntervalMinutes = 3;
          settings.MarketAnalyzer.IntervalMinutes = 3;
          trend.BreadthExtremeLookbackMinutes = 360;
          Require(!TriggerConfigurationValidator.GetMetricWarnings(settings).Any(s => s.Contains("B15")));
          trend.BreadthExtremeLookbackMinutes = 10;
          Require(!MarketTrendMetricTriggerResolver.TryResolveGlobal(fixture.Configuration, trend, direction, out _, out var invalid)
            && invalid.Contains("BreadthExtremeLookbackMinutes"));
          Require(TriggerConfigurationValidator.GetMetricWarnings(settings).Any(s => s.Contains("B15") && s.Contains("BreadthExtremeLookbackMinutes")));
          trend.BreadthExtremeLookbackMinutes = 360;
          settings.MarketAnalyzer.IntervalMinutes = 5;
          Require(TriggerConfigurationValidator.GetMetricWarnings(settings).Any(s => s.Contains("B15") && s.Contains("gaps")));
        }
        finally { field.SetValue(null, original); }
      });
      TestDeltaTriggerLookbacks();
      Check("global Delta trigger selects historical change, not current absolute value", () =>
      {
        using var fixture = new Fixture();
        var runtime = typeof(BinanceFuturesAnalyticsRuntime);
        var currentField = runtime.GetField("_currentTrendAnalyses", BindingFlags.Static | BindingFlags.NonPublic);
        var deltaField = runtime.GetField("_currentDeltaAnalyses", BindingFlags.Static | BindingFlags.NonPublic);
        Require(currentField != null && deltaField != null);
        object originalCurrent = currentField.GetValue(null);
        object originalDelta = deltaField.GetValue(null);
        try
        {
          DateTimeOffset asOf = DateTimeOffset.UtcNow;
          var trend = new MarketTrend { Name = "H1", Platform = "Exchange",
            TrendMinutes = 60, Metrics = "Breadth" };
          fixture.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(trend);
          var trigger = new Trigger
          {
            Tag = "A", MarketTrendName = "H1", Metric = "Breadth",
            MarketTrendRelation = Constants.MarketTrendRelationDelta,
            MinChange = 10.0, MaxChange = 20.0
          };
          var diagnostic = new GlobalSetting
          {
            SettingName = "DeltaDiagnostic", TriggerConnection = "AND",
            Triggers = new List<Trigger> { trigger }
          };
          fixture.Configuration.AnalyzerSettings.GlobalSettings.Insert(0, diagnostic);
          var current = new FeatureValueSnapshot
          {
            Value = 55.0, IsValid = true, CalculatedAtUtc = asOf,
            SourceDataTimestampUtc = asOf.AddMinutes(-5)
          };
          var prior = new FeatureValueSnapshot
          {
            Value = 40.0, IsValid = true, CalculatedAtUtc = asOf.AddMinutes(-60),
            SourceDataTimestampUtc = asOf.AddMinutes(-65)
          };
          MetricDeltaObservation comparison = MarketTrendDeltaEngine.Compare(current, prior, asOf);
          Require(comparison.Delta.IsValid && comparison.Delta.Value == 15.0);
          currentField.SetValue(null, new Dictionary<string, MarketTrendAnalysisSnapshot>(StringComparer.OrdinalIgnoreCase)
          {
            ["H1"] = new MarketTrendAnalysisSnapshot
            {
              MarketTrendName = "H1", TrendMinutes = 60, CalculatedAtUtc = asOf,
              MarketMetrics = new Dictionary<string, FeatureValueSnapshot>
              {
                ["Breadth"] = current
              }
            }
          });
          deltaField.SetValue(null, new Dictionary<string, MarketTrendDeltaAnalysisSnapshot>(StringComparer.OrdinalIgnoreCase)
          {
            ["H1"] = new MarketTrendDeltaAnalysisSnapshot
            {
              MarketTrendName = "H1", PreviousAsOfUtc = asOf.AddMinutes(-60),
              MarketMetrics = new Dictionary<string, MetricDeltaObservation>
              {
                ["Breadth"] = comparison
              }
            }
          });

          GlobalSetting Evaluate()
          {
            object[] args = { fixture.Configuration.AnalyzerSettings.GlobalSettings
              .Single(setting => setting.SettingName == "Default"), new List<string>() };
            Call(fixture.Bot, "CheckGlobalSettingsTriggers", args);
            return (GlobalSetting)args[0];
          }

          // 15 passes Delta's bounds, while the absolute current value 55 does not.
          Require(Evaluate().SettingName == "DeltaDiagnostic");
          var details = Get<List<GlobalSettingTriggerSummary>>(fixture.Bot, "_selectedGlobalTriggerDetails");
          Require(details.Count == 1 && details[0].Value == 15.0 && details[0].Result == "TRUE");
          Require(!Get<bool>(fixture.Bot, "_selectionIndeterminate"));

          // The same input still resolves as absolute when explicitly requested.
          trigger.MarketTrendRelation = Constants.MarketTrendRelationAbsolute;
          trigger.MinChange = 50.0; trigger.MaxChange = 60.0;
          Require(Evaluate().SettingName == "DeltaDiagnostic");
          details = Get<List<GlobalSettingTriggerSummary>>(fixture.Bot, "_selectedGlobalTriggerDetails");
          Require(details.Count == 1 && details[0].Value == 55.0 && details[0].Result == "TRUE");

          // Delta cannot silently fall back to current absolute measurement.
          trigger.MarketTrendRelation = Constants.MarketTrendRelationDelta;
          Require(Evaluate().SettingName == "Default" &&
            !Get<bool>(fixture.Bot, "_selectionIndeterminate"));

          // Missing historical data is unavailable, not an absolute fallback or 0.
          deltaField.SetValue(null, new Dictionary<string, MarketTrendDeltaAnalysisSnapshot>(StringComparer.OrdinalIgnoreCase));
          trigger.MinChange = 10.0; trigger.MaxChange = 20.0;
          Require(Evaluate().SettingName == "Default" &&
            Get<bool>(fixture.Bot, "_selectionIndeterminate"));
          fixture.Configuration.AnalyzerSettings.GlobalSettings.Add(new GlobalSetting
          {
            SettingName = "Definite", TriggerConnection = "AtLeast(1, A)",
            Triggers = new List<Trigger> { new Trigger { Tag = "A", MarketTrendName = "H1",
              Metric = "Breadth", MarketTrendRelation = Constants.MarketTrendRelationAbsolute,
              MinChange = 50, MaxChange = 60 } }
          });
          Require(Evaluate().SettingName == "Definite" &&
            !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
            !Get<bool>(fixture.Bot, "_missingGlobalData"));
        }
        finally
        {
          currentField.SetValue(null, originalCurrent);
          deltaField.SetValue(null, originalDelta);
        }
      });
      Check("unavailable global metric is displayed as unavailable without inventing zero", () =>
      {
        var trends = new[] { new MarketTrend { Name = "H24", TrendMinutes = 1440, Metrics = "PriceTrend,Breadth" } };
        var captured = GlobalSettingMetricLogSnapshotBuilder.Capture(trends,
          new Dictionary<string, MarketTrendAnalysisSnapshot>(),
          new[] { new GlobalSettingTriggerSummary { MarketTrendName = "H24", Metric = "PriceTrend", Result = "UNAVAILABLE" } });
        Require(captured.Count == 2);
        Require(captured.All(x => x.Value == null && !String.IsNullOrWhiteSpace(x.UnavailableReason)));
        Require(captured.Single(x => x.Metric == "PriceTrend").UsedInTriggerSet);
        Require(!captured.Single(x => x.Metric == "Breadth").UsedInTriggerSet);
      });
      Check("main market parsing uses the exact key and preserves normalized non-USDT quotes", () =>
      {
        using var fixture = new Fixture();
        foreach (var quote in new[] { (Input: "btc", Expected: "BTC"), (Input: "usdc", Expected: "USDC"), (Input: "usd1", Expected: "USD1") })
        {
          var pairs = new List<string>
          {
            null, "", " # MARKET = USDT", "! MARKET = USD", "MARKET_CAP = ETH", "MARKETS = USDT", "DEFAULT_market = BNB",
            " \tmArKeT \t = " + quote.Input + " \t "
          };
          Require(SettingsHandler.GetMainMarket(fixture.Configuration, pairs, Log) == quote.Expected);
        }
      });
      Check("missing blank commented and prefix-only market definitions fail without a default quote", () =>
      {
        using var fixture = new Fixture();
        foreach (List<string> pairs in new List<string>[]
        {
          null, new List<string>(), new List<string> { null, "", " \t " },
          new List<string> { "# MARKET = USDT", "! MARKET = BTC", "MARKET_CAP = USDC", "MARKETS = ETH" },
          new List<string> { "MARKET" }, new List<string> { "MARKET =" }, new List<string> { " market \t= \t " }
        })
          ExpectPairsMarketError(() => SettingsHandler.GetMainMarket(fixture.Configuration, pairs, Log));
      });
      Check("malformed PAIRS quote values fail before becoming API symbols", () =>
      {
        using var fixture = new Fixture();
        foreach (string quote in InvalidMainMarkets)
          ExpectPairsMarketError(() => SettingsHandler.GetMainMarket(fixture.Configuration, new List<string> { "market = " + quote }, Log));
      });
      CheckTemplates();
      CheckMetricFormulaDelivery();
      CheckPairsHistory();
      Check("null PAIRS DCA and INDICATORS groups inherit all default preset assignments", () =>
      {
        using var fixture = new Fixture();
        string[] pairs = File.ReadAllLines(fixture.DefaultPreset("pairs.properties"));
        string[] dca = File.ReadAllLines(fixture.DefaultPreset("dca.properties"));
        string[] indicators = File.ReadAllLines(fixture.DefaultPreset("indicators.properties"));
        var risk = fixture.Configuration.AnalyzerSettings.GlobalSettings.Single(setting => setting.SettingName == "Risk");
        risk.PairsProperties = null; risk.DCAProperties = null; risk.IndicatorsProperties = null;
        fixture.SelectRisk();
        Require(pairs.All(fixture.Bot.PairsLines.Contains) && dca.All(fixture.Bot.DCALines.Contains)
          && indicators.All(fixture.Bot.IndicatorsLines.Contains));
        Require(SettingsHandler.GetMainMarket(fixture.Configuration, fixture.Bot.PairsLines, Log) == "USDT");
        Require(fixture.Sent.Count == 0 && fixture.SomCalls.Count == 0 && !File.Exists(fixture.Checkpoint));
      });
      Check("fresh-summary bootstrap resolves the selected market without changing acknowledgement", () =>
      {
        foreach (bool previouslyAcknowledged in new[] { false, true })
        {
          using var fixture = new Fixture(); fixture.SelectRisk();
          if (previouslyAcknowledged) Call(fixture.Bot, "SaveProfitTrailerProperties");
          string confirmed = JsonConvert.SerializeObject(fixture.Bot.ConfigurationDelivery.Confirmed);
          string checkpoint = File.Exists(fixture.Checkpoint) ? File.ReadAllText(fixture.Checkpoint) : null;
          int sends = fixture.Sent.Count;
          File.WriteAllLines(fixture.DefaultPreset("pairs.properties"),
            new[] { "# fixture", "market = bTc", "DEFAULT_sell_only_mode_enabled = false" });
          fixture.Bot.LastRuntimeSummary = new Summary();
          fixture.Bot.PairsLines = null; fixture.Bot.DCALines = null; fixture.Bot.IndicatorsLines = null;
          Set(fixture.Bot, "_raidAnalysisBuilt", false);
          Call(fixture.Bot, "LoadCurrentProfitTrailerProperties");
          Require(fixture.Bot.LastRuntimeSummary.MainMarket == "BTC" && fixture.Bot.ActiveSettingName == "Risk");
          Require(fixture.Bot.PairsLines.Contains("DEFAULT_sell_only_mode_enabled = true"));
          Require(JsonConvert.SerializeObject(fixture.Bot.ConfigurationDelivery.Confirmed) == confirmed
            && fixture.Sent.Count == sends && fixture.SomCalls.Count == 0);
          Require(File.Exists(fixture.Checkpoint) == previouslyAcknowledged);
          if (previouslyAcknowledged) Require(File.ReadAllText(fixture.Checkpoint) == checkpoint);
        }
      });
      Check("missing market during bootstrap preserves the owned guard and sends no normal configuration", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        string guardCheckpoint = File.ReadAllText(fixture.GuardCheckpoint);
        File.WriteAllLines(fixture.DefaultPreset("pairs.properties"),
          new[] { "# MARKET = USDT", "MARKET_CAP = USDC", "DEFAULT_sell_only_mode_enabled = false" });
        fixture.Bot.LastRuntimeSummary = new Summary(); Set(fixture.Bot, "_raidAnalysisBuilt", false);
        var error = ExpectPairsMarketError(() => Call(fixture.Bot, "LoadCurrentProfitTrailerProperties"));
        Require(error.Message.Contains("Default", StringComparison.Ordinal));
        Call(fixture.Bot, "RestoreRaidState"); Call(fixture.Bot, "UpdateDeliverySummary");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 0);
        Require(fixture.Bot.LastRuntimeSummary.StartupSellOnlyModeActive && fixture.Bot.LastRuntimeSummary.StartupSellOnlyModeManualReviewRequired
          && Get<bool>(fixture.Bot, "_firstSuccessfulRaidPending"));
        Require(fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == "" && !File.Exists(fixture.Checkpoint)
          && File.ReadAllText(fixture.GuardCheckpoint) == guardCheckpoint);
      });
      Check("all exchange price adapters return the USDT identity without I/O", () =>
      {
        using var fixture = new Fixture(); var canceled = new CancellationToken(true);
        foreach (var adapter in PriceAdapters(fixture))
          foreach (string quote in new[] { "USDT", "usdt", " \tuSdT \t" })
            Require(adapter.Read(quote, canceled).GetAwaiter().GetResult() == 1.0);
      });
      Check("USD identity is Binance US only and other quotes cannot silently become USDT", () =>
      {
        using var fixture = new Fixture(); var canceled = new CancellationToken(true);
        foreach (var adapter in PriceAdapters(fixture))
        {
          if (adapter.Name == "BinanceUS") Require(adapter.Read(" usd ", canceled).GetAwaiter().GetResult() == 1.0);
          else ExpectException<OperationCanceledException>(() => adapter.Read("USD", canceled).GetAwaiter().GetResult());
          foreach (string quote in new[] { "BTC", "USDC" })
            ExpectException<OperationCanceledException>(() => adapter.Read(quote, canceled).GetAwaiter().GetResult());
        }
      });
      Check("exchange price adapters reject invalid quotes before I/O cancellation", () =>
      {
        using var fixture = new Fixture(); var canceled = new CancellationToken(true);
        foreach (var adapter in PriceAdapters(fixture))
          foreach (string quote in InvalidMainMarkets)
          {
            var error = ExpectException<ArgumentException>(() => adapter.Read(quote, canceled).GetAwaiter().GetResult());
            Require(error.ParamName == "mainMarket");
          }
      });
      Check("exchange market-data adapters reject invalid quotes before collection or futures metadata refresh", () =>
      {
        using var fixture = new Fixture(); var canceled = new CancellationToken(true);
        foreach (var adapter in MarketDataAdapters(fixture))
          foreach (string quote in InvalidMainMarkets)
          {
            var error = ExpectException<ArgumentException>(() => adapter.Read(quote, canceled).GetAwaiter().GetResult());
            Require(error.ParamName == "mainMarket");
          }
        Require(fixture.Bot.MarketInfos.Count == 0 && !Directory.Exists(Path.Combine(fixture.Root, Constants.PTMagicPathData, Constants.PTMagicPathExchange)));
      });
      Check("delivery success advances confirmed acknowledgement", () =>
      {
        var coordinator = new ConfigurationDeliveryCoordinator(); var payload = Payload("A");
        var result = coordinator.Deliver(payload, _ => ConfigurationDeliveryResult.Applied(), false);
        Require(result.Succeeded && !coordinator.Pending && coordinator.Confirmed.AppliedPayloadHash == payload.PayloadHash && coordinator.Confirmed.AppliedAtUtc.HasValue);
      });
      Check("held market evidence changes the delivered defense under the same hard entry veto", () =>
      {
        using var fixture = new Fixture();
        const string property = "GLOBAL_Z_FORMULA";
        File.AppendAllLines(fixture.DefaultPreset("pairs.properties"), new[] { property + " = 0.0", "GLOBAL_F_FORMULA = 32" });
        var settings = fixture.Configuration.AnalyzerSettings;
        settings.MarketAnalyzer.MarketTrends.Add(new MarketTrend
          { Name = "Pulse", Platform = "Exchange", TrendMinutes = 20, Metrics = "Breadth" });
        settings.HeldMarketDefenseProperty = property;
        settings.HeldMarketDefense = new List<HeldMarketDefenseRule>();
        foreach (var threshold in new[] { (1, 40.0), (2, 25.0) })
          settings.HeldMarketDefense.Add(new HeldMarketDefenseRule { Level = threshold.Item1, Triggers = new List<Trigger> {
            new Trigger { MarketTrendName = "Pulse", Metric = "Breadth", MaxChange = threshold.Item2 }
          } });
        var field = typeof(BinanceFuturesAnalyticsRuntime).GetField("_currentTrendAnalyses", BindingFlags.Static | BindingFlags.NonPublic);
        object original = field.GetValue(null);
        try
        {
          void Raid(double? breadth, int expected)
          {
            fixture.BeforeRaid();
            fixture.CompileClean();
            field.SetValue(null, new Dictionary<string, MarketTrendAnalysisSnapshot> { ["Pulse"] = new()
            {
              MarketTrendName = "Pulse", TrendMinutes = 20, CalculatedAtUtc = DateTimeOffset.UtcNow,
              MarketMetrics = new Dictionary<string, FeatureValueSnapshot> { ["Breadth"] =
                new FeatureValueSnapshot { Value = breadth, IsValid = breadth.HasValue, CalculatedAtUtc = DateTimeOffset.UtcNow } }
            } });
            Call(fixture.Bot, "ApplyHeldMarketDefense");
            Call(fixture.Bot, "SaveProfitTrailerProperties");
            var payload = fixture.Sent.Last();
            Require(payload.SettingName == "Default" && payload.Pairs.Contains("GLOBAL_F_FORMULA = 32"));
            Require(payload.HeldMarketDefenseLevel == expected && fixture.Bot.ConfigurationDelivery.Confirmed.HeldMarketDefenseLevel == expected);
            Require(payload.Pairs.Any(line => line == property + " = " + expected || line == property + " = " + expected + ".0"));
          }
          Raid(35, 1);
          Raid(20, 2);
          Raid(null, 2);
          Raid(35, 1);
          Raid(55, 0);
        }
        finally { field.SetValue(null, original); }
      });
      Check("held defense follows acknowledgement through failure, retry, restart and preview", () =>
      {
        using var fixture = new Fixture();
        var delivery = new ConfigurationDeliveryCoordinator();
        ConfigurationPayload Defense(int level) => new ConfigurationPayload("Uncertain",
          new[] { "GLOBAL_F_FORMULA = 32", "GLOBAL_Z_FORMULA = " + level },
          Array.Empty<string>(), Array.Empty<string>(), "destination", "GLOBAL_Z_FORMULA", level, "long-policy");
        var one = Defense(1);
        var two = Defense(2);
        delivery.Deliver(one, _ => ConfigurationDeliveryResult.Applied(), false);
        delivery.Deliver(two, _ => ConfigurationDeliveryResult.Failed("partial"), false);
        Require(delivery.Confirmed.HeldMarketDefenseLevel == 1);
        delivery.Deliver(two, _ => ConfigurationDeliveryResult.Applied(), false);
        Require(delivery.Confirmed.HeldMarketDefenseLevel == 2);
        delivery.Deliver(one, _ => throw new Exception("preview sent a live request"), true);
        Require(delivery.StateFor(true).HeldMarketDefenseLevel == 1 && delivery.Confirmed.HeldMarketDefenseLevel == 2);
        string path = Path.Combine(fixture.Root, "defense-checkpoint.json");
        delivery.SaveConfirmed(path);
        var restored = ConfigurationDeliveryCoordinator.Load(path);
        Require(restored.HeldMarketDefenseProperty == "GLOBAL_Z_FORMULA" && restored.HeldMarketDefenseLevel == 2);
        Require(restored.PreviousDefenseFor("destination", "GLOBAL_Z_FORMULA", "long-policy") == 2);
        Require(restored.PreviousDefenseFor("other-bot", "GLOBAL_Z_FORMULA", "long-policy") == null
          && restored.PreviousDefenseFor("destination", "GLOBAL_Z_FORMULA", "short-policy") == null);
        restored.HeldMarketDefenseLevel = null; // previous releases had no defense metadata
        var upgraded = new ConfigurationDeliveryCoordinator(restored);
        var unchanged = upgraded.Deliver(two, _ => throw new Exception("identical bytes were resent"), false);
        Require(unchanged.Succeeded && !unchanged.Attempted && upgraded.Confirmed.HeldMarketDefenseLevel == 2);
      });
      Check("failed delivery preserves acknowledgement and identical retry sends", () =>
      {
        var coordinator = new ConfigurationDeliveryCoordinator(); var payload = Payload("A"); int calls = 0;
        var failed = coordinator.Deliver(payload, _ => { calls++; return ConfigurationDeliveryResult.Failed("fake failure"); }, false);
        Require(!failed.Succeeded && coordinator.Pending && coordinator.Confirmed.AppliedPayloadHash == "");
        var retried = coordinator.Deliver(payload, _ => { calls++; return ConfigurationDeliveryResult.Applied(); }, false);
        Require(retried.Succeeded && calls == 2 && !coordinator.Pending);
      });
      Check("partial B failure forces resend when desired returns to confirmed A", () =>
      {
        var coordinator = new ConfigurationDeliveryCoordinator(); var a = Payload("A"); int calls = 0;
        coordinator.Deliver(a, _ => { calls++; return ConfigurationDeliveryResult.Applied(); }, false);
        coordinator.Deliver(Payload("B"), _ => { calls++; return ConfigurationDeliveryResult.Failed("second target failed"); }, false);
        Require(coordinator.Confirmed.AppliedPayloadHash == a.PayloadHash && coordinator.Pending);
        coordinator.Deliver(a, _ => { calls++; return ConfigurationDeliveryResult.Applied(); }, false);
        Require(calls == 3 && !coordinator.Pending && coordinator.Confirmed.AppliedPayloadHash == a.PayloadHash);
      });
      Check("unchanged acknowledged payload skips transport but force replays", () =>
      {
        var coordinator = new ConfigurationDeliveryCoordinator(); var payload = Payload("A"); int calls = 0;
        ConfigurationDeliveryResult Send(ConfigurationPayload _) { calls++; return ConfigurationDeliveryResult.Applied(); }
        coordinator.Deliver(payload, Send, false);
        var unchanged = coordinator.Deliver(payload, Send, false);
        Require(calls == 1 && unchanged.Succeeded && !unchanged.Attempted);
        coordinator.Deliver(payload, Send, false, true); Require(calls == 2);
      });
      Check("transport exceptions and null acknowledgement remain pending", () =>
      {
        var coordinator = new ConfigurationDeliveryCoordinator();
        Require(!coordinator.Deliver(Payload("A"), _ => throw new TimeoutException("fake timeout"), false).Succeeded && coordinator.Pending);
        Require(!coordinator.Deliver(Payload("A"), _ => null, false).Succeeded && coordinator.Pending);
        Require(coordinator.Confirmed.AppliedPayloadHash == "");
      });
      Check("comments do not dirty payload but destination changes do", () =>
      {
        var first = Payload("A");
        var comments = new ConfigurationPayload("A", new[] { "# a new timestamp", "DEFAULT_sell_only_mode_enabled = false", "" }, first.Dca, first.Indicators, "destination");
        Require(first.PayloadHash == comments.PayloadHash);
        var moved = new ConfigurationPayload("A", first.Pairs, first.Dca, first.Indicators, "other destination");
        Require(first.PayloadHash != moved.PayloadHash);
      });
      Check("TestMode preview neither calls sender nor overwrites checkpoint", () =>
      {
        using var fixture = new Fixture(); var coordinator = new ConfigurationDeliveryCoordinator();
        coordinator.Deliver(Payload("A"), _ => ConfigurationDeliveryResult.Applied(), false);
        string path = Path.Combine(fixture.Root, "acknowledgement.json"); coordinator.SaveConfirmed(path);
        string before = File.ReadAllText(path); int calls = 0;
        var preview = coordinator.Deliver(Payload("B"), _ => { calls++; return ConfigurationDeliveryResult.Applied(); }, true);
        coordinator.SaveConfirmed(path);
        Require(preview.Simulated && calls == 0 && coordinator.Confirmed.AppliedSettingName == "A" && File.ReadAllText(path) == before);
      });
      Check("checkpoint reload contains only acknowledgement metadata", () =>
      {
        using var fixture = new Fixture(); var coordinator = new ConfigurationDeliveryCoordinator();
        var payload = new ConfigurationPayload("A", new[] { "secret-property = dummy-sensitive-value" }, Array.Empty<string>(), Array.Empty<string>(), "destination-hash");
        coordinator.Deliver(payload, _ => ConfigurationDeliveryResult.Applied(), false);
        string path = Path.Combine(fixture.Root, "acknowledgement.json"); coordinator.SaveConfirmed(path);
        var restored = ConfigurationDeliveryCoordinator.Load(path);
        Require(restored.AppliedPayloadHash == payload.PayloadHash && !File.ReadAllText(path).Contains("dummy-sensitive-value", StringComparison.Ordinal));
      });
      Check("global SOM POST preserves base path encodes query and sends no properties", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        fixture.Configuration.GeneralSettings.Application.ProfitTrailerMonitorURL = "http://pt-one.invalid/example/";
        fixture.Configuration.GeneralSettings.Application.ProfitTrailerServerAPIToken = "dummy token&=+#?/%";
        Require(SomHttp(fixture, wire, true).Succeeded && wire.Calls == 1);
        Uri request = wire.Uris.Single(); var query = Query(request);
        Require(wire.Methods.Single() == HttpMethod.Post && request.AbsolutePath == "/example/api/v2/globalSellOnlyMode");
        Require(query.Count == 2 && query["enabled"] == "true" && query["token"] == "dummy token&=+#?/%");
        Require(wire.Bodies.Single() == "" && !request.Query.Contains("pairsData", StringComparison.Ordinal)
          && !request.Query.Contains("configName", StringComparison.Ordinal) && !request.Query.Contains("license", StringComparison.Ordinal));
      });
      Check("global SOM disable is rejected before any HTTP request", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        Require(!SomHttp(fixture, wire, false).Succeeded && wire.Calls == 0);
      });
      Check("global SOM uses distinct API tokens for additional PT targets", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        fixture.Configuration.GeneralSettings.Application.ProfitTrailerMonitorURLXtra = "http://pt-two.invalid/second/";
        fixture.Configuration.GeneralSettings.Application.ProfitTrailerServerAPITokenXtra = "dummy-token-two";
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(SomHttp(fixture, wire, true).Succeeded && wire.Calls == 2);
        Require(Query(wire.Uris[0])["token"] == "dummy-token-one" && Query(wire.Uris[1])["token"] == "dummy-token-two");
        Require(wire.Uris[1].AbsolutePath == "/second/api/v2/globalSellOnlyMode" && wire.Methods.All(method => method == HttpMethod.Post));
      });
      Check("blank extra token list explicitly reuses the primary API token", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(SomHttp(fixture, wire, true).Succeeded && wire.Calls == 2);
        Require(wire.Uris.All(uri => Query(uri)["token"] == "dummy-token-one"));
      });
      Check("global SOM token count mismatch fails before any HTTP request", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        fixture.Configuration.GeneralSettings.Application.ProfitTrailerServerAPITokenXtra = "dummy-token-two,dummy-token-three";
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(!SomHttp(fixture, wire, true).Succeeded && wire.Calls == 0);
      });
      Check("global SOM missing primary token fails before any HTTP request", () =>
      {
        using var fixture = new Fixture(); fixture.Configuration.GeneralSettings.Application.ProfitTrailerServerAPIToken = "";
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(!SomHttp(fixture, wire, true).Succeeded && wire.Calls == 0);
      });
      Check("global SOM rejects unauthorized server-error and redirect responses", () =>
      {
        using var fixture = new Fixture();
        foreach (HttpStatusCode status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError, HttpStatusCode.Redirect, HttpStatusCode.NotModified })
        {
          var wire = new FakeHttp(_ => new HttpResponseMessage(status));
          Require(!SomHttp(fixture, wire, true).Succeeded && wire.Calls == 1);
        }
      });
      Check("global SOM rejects a successful HTTP login page", () =>
      {
        using var fixture = new Fixture();
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)
          { Content = new StringContent("<!doctype html><html>Login</html>", Encoding.UTF8, "text/html") });
        Require(!SomHttp(fixture, wire, true).Succeeded && wire.Calls == 1);
      });
      Check("global SOM rejects explicit API failure without exposing response text", () =>
      {
        using var fixture = new Fixture();
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)
          { Content = new StringContent("{\"success\":false,\"message\":\"dummy-sensitive-response\"}", Encoding.UTF8, "application/json") });
        var result = SomHttp(fixture, wire, true);
        Require(!result.Succeeded && wire.Calls == 1 && !result.Error.Contains("dummy-sensitive-response", StringComparison.Ordinal));
      });
      Check("global SOM timeout stays failed and redacts token-bearing exception text", () =>
      {
        using var fixture = new Fixture();
        var wire = new FakeHttp(_ => throw new TaskCanceledException("http://pt-one.invalid/api?token=dummy-token-one"));
        var result = SomHttp(fixture, wire, true);
        Require(!result.Succeeded && wire.Calls == 1 && !result.Error.Contains("dummy-token-one", StringComparison.Ordinal)
          && !result.Error.Contains("pt-one.invalid", StringComparison.Ordinal));
      });
      Check("global SOM partial multi-target failure cannot acknowledge all targets", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        var wire = new FakeHttp(index => new HttpResponseMessage(index == 1 ? HttpStatusCode.OK : HttpStatusCode.InternalServerError));
        Require(!SomHttp(fixture, wire, true).Succeeded && wire.Calls == 2);
      });
      Check("global SOM disable remains blocked with multiple targets and any freshness state", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(!SomHttp(fixture, wire, false, () => true).Succeeded && wire.Calls == 0);
        Require(!SomHttp(fixture, wire, false, () => false).Succeeded && wire.Calls == 0);
      });
      Check("HTTP 200 sends encoded PAIRS DCA and INDICATORS", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var result = Http(fixture, wire);
        string decoded = WebUtility.UrlDecode(wire.Bodies.Single());
        Require(result.Succeeded && wire.Calls == 1 && decoded.Contains("pairsData=MARKET = USDT") && decoded.Contains("dcaData=DEFAULT_DCA_enabled = true") && decoded.Contains("indicatorsData=RSI_candle_period = 300"));
      });
      Check("HTTP 304 acknowledges unchanged target configuration", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        Require(Http(fixture, wire).Succeeded && wire.Calls == 1);
      });
      Check("HTTP 401 cannot acknowledge configuration", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Require(!Http(fixture, wire).Succeeded && wire.Calls == 1);
      });
      Check("HTTP 500 cannot acknowledge configuration", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Require(!Http(fixture, wire).Succeeded && wire.Calls == 1);
      });
      Check("HTTP 503 recovers within the same raid with 2s and 5s waits", () =>
      {
        using var fixture = new Fixture(); var waits = new List<TimeSpan>();
        var wire = new FakeHttp(index => new HttpResponseMessage(index <= 2
          ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        var result = Http(fixture, wire, waitBefore503Retry: waits.Add);
        Require(result.Succeeded && wire.Calls == 3 &&
          waits.SequenceEqual(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) }) &&
          wire.Bodies.All(body => body == wire.Bodies[0]));
      });
      Check("HTTP 503 stops after four attempts and three bounded waits", () =>
      {
        using var fixture = new Fixture(); var waits = new List<TimeSpan>();
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var result = Http(fixture, wire, waitBefore503Retry: waits.Add);
        Require(!result.Succeeded && wire.Calls == 4 &&
          waits.SequenceEqual(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) }));
      });
      Check("HTTP 503 respects a longer Retry-After delta inside the wait budget", () =>
      {
        using var fixture = new Fixture(); var waits = new List<TimeSpan>();
        var wire = new FakeHttp(index =>
        {
          var response = new HttpResponseMessage(index == 1
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
          if (index == 1) response.Headers.RetryAfter =
            new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
          return response;
        });
        Require(Http(fixture, wire, waitBefore503Retry: waits.Add).Succeeded &&
          wire.Calls == 2 && waits.SequenceEqual(new[] { TimeSpan.FromSeconds(4) }));
      });
      Check("HTTP 503 defers if Retry-After exceeds the same-raid wait budget", () =>
      {
        using var fixture = new Fixture(); var waits = new List<TimeSpan>();
        var wire = new FakeHttp(_ =>
        {
          var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
          response.Headers.RetryAfter =
            new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
          return response;
        });
        Require(!Http(fixture, wire, waitBefore503Retry: waits.Add).Succeeded &&
          wire.Calls == 1 && waits.Count == 0);
      });
      Check("HTTP 503 retry rechecks freshness before the next POST", () =>
      {
        using var fixture = new Fixture(); bool fresh = true;
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var result = Http(fixture, wire, () => fresh, _ => fresh = false);
        Require(!result.Succeeded && wire.Calls == 1);
      });
      Check("HTTP 503 on second PT target retries that target only", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        var waits = new List<TimeSpan>();
        var wire = new FakeHttp(index => new HttpResponseMessage(index == 2
          ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        Require(Http(fixture, wire, waitBefore503Retry: waits.Add).Succeeded &&
          wire.Calls == 3 && waits.SequenceEqual(new[] { TimeSpan.FromSeconds(2) }) &&
          wire.Hosts.SequenceEqual(new[] { "pt-one.invalid", "pt-two.invalid", "pt-two.invalid" }));
      });
      Check("HTTP timeout retries three times then fails without waiting", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(_ => throw new TaskCanceledException("deterministic fake timeout"));
        Require(!Http(fixture, wire).Succeeded && wire.Calls == 4);
      });
      Check("HTTP timeout followed by acknowledgement succeeds", () =>
      {
        using var fixture = new Fixture(); var wire = new FakeHttp(index => index == 1 ? throw new TimeoutException("fake timeout") : new HttpResponseMessage(HttpStatusCode.OK));
        Require(Http(fixture, wire).Succeeded && wire.Calls == 2);
      });
      Check("all HTTP targets must acknowledge the same payload", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget();
        var wire = new FakeHttp(index => new HttpResponseMessage(index == 1 ? HttpStatusCode.OK : HttpStatusCode.InternalServerError));
        Require(!Http(fixture, wire).Succeeded && wire.Calls == 2 && wire.Hosts.SequenceEqual(new[] { "pt-one.invalid", "pt-two.invalid" }));
      });
      Check("freshness expiration between HTTP targets stops later sends", () =>
      {
        using var fixture = new Fixture(); fixture.AddSecondTarget(); var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(!Http(fixture, wire, () => wire.Calls == 0).Succeeded && wire.Calls == 1);
      });
      Check("target license mismatch fails before transport", () =>
      {
        using var fixture = new Fixture(); fixture.Configuration.GeneralSettings.Application.ProfitTrailerMonitorURLXtra = "http://pt-two.invalid/";
        var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        Require(!Http(fixture, wire).Succeeded && wire.Calls == 0);
      });
      Check("startup API guard leaves all compiled property sets unchanged", () =>
      {
        using var fixture = new Fixture();
        var pairs = fixture.Bot.PairsLines.ToArray(); var dca = fixture.Bot.DCALines.ToArray(); var indicators = fixture.Bot.IndicatorsLines.ToArray();
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 0);
        Require(fixture.Bot.PairsLines.SequenceEqual(pairs) && fixture.Bot.DCALines.SequenceEqual(dca) && fixture.Bot.IndicatorsLines.SequenceEqual(indicators));
        Require(fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == "" && !File.Exists(fixture.Checkpoint));
        Require(Get<bool>(fixture.Bot, "_startupGuardActive") && !Get<bool>(fixture.Bot, "_startupGuardPending")
          && Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
      });
      Check("startup API guard does not overwrite the normal configuration acknowledgement", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "SaveProfitTrailerProperties");
        string before = File.ReadAllText(fixture.Checkpoint); int sends = fixture.Sent.Count;
        Call(fixture.Bot, "InitializeDeliveryTracking"); Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == sends && File.ReadAllText(fixture.Checkpoint) == before);
      });
      Check("startup SOM remains enabled through provisional delivery, failed recovery and conclusive acknowledgement", () =>
      {
        using var fixture = new Fixture();
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");

        // Dev 16 replaced deferral with a best-available provisional delivery.
        Set(fixture.Bot, "_selectionIndeterminate", true);
        fixture.CompileClean();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.Sent[0].SettingName == "Default" &&
          fixture.Sent[0].IncompleteData && !fixture.Sent[0].SmsSuppressed &&
          fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData &&
          fixture.SomCalls.SequenceEqual(new[] { true }),
          "Provisional delivery must be acknowledged without releasing startup SOM.");
        var provisionalHash = fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;

        // Use a different payload so the recovery actually attempts transport;
        // unchanged acknowledged properties legitimately skip a network send.
        fixture.BeforeRaid();
        fixture.SelectRisk();
        fixture.Next = ConfigurationDeliveryResult.Failed("transport failure");
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 2 && !fixture.Sent[1].IncompleteData &&
          fixture.Bot.ConfigurationDelivery.Pending &&
          fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == provisionalHash &&
          fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default" &&
          fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData &&
          fixture.SomCalls.SequenceEqual(new[] { true }),
          "A failed recovery must preserve the prior provisional acknowledgement and startup SOM.");

        fixture.BeforeRaid();
        fixture.SelectRisk();
        fixture.Next = ConfigurationDeliveryResult.Applied();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 3 && fixture.Sent[2].SettingName == "Risk" &&
          !fixture.Sent[2].IncompleteData &&
          fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Risk" &&
          !fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData &&
          !fixture.Bot.ConfigurationDelivery.Pending &&
          fixture.SomCalls.SequenceEqual(new[] { true }),
          "Successful recovery must clear incomplete-data status but never send SOM OFF.");
        Require(Get<bool>(fixture.Bot, "_startupGuardActive") &&
          !Get<bool>(fixture.Bot, "_startupGuardPending") &&
          !Get<bool>(fixture.Bot, "_firstSuccessfulRaidPending"));
        Require(fixture.Events.SequenceEqual(new[] { "som:true", "configuration", "configuration", "configuration" }));
      });
      Check("failed SOM enable never automatically retries over a user's manual choice", () =>
      {
        using var fixture = new Fixture(); fixture.SomNext = ConfigurationDeliveryResult.Failed("offline target");
        bool threw = false;
        try { Call(fixture.Bot, "EnsureStartupSellOnlyMode"); } catch (InvalidOperationException) { threw = true; }
        Require(threw && Get<bool>(fixture.Bot, "_startupGuardPending") &&
          Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
        Require(fixture.Sent.Count == 0 && !fixture.Bot.ConfigurationDelivery.Pending);
        fixture.SomNext = ConfigurationDeliveryResult.Applied();
        bool blocked = false;
        try { Call(fixture.Bot, "EnsureStartupSellOnlyMode"); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 0);
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 0 &&
          fixture.Bot.LastRuntimeSummary.ConfigurationDeliveryStatus == "Deferred");
      });
      Check("stale incomplete analysis delivers best-available Global and keeps startup SOM manual", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode"); fixture.CompileClean();
        Set(fixture.Bot, "_raidAnalysisBuilt", false);
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.Sent[0].SettingName == "Default"
          && fixture.SomCalls.SequenceEqual(new[] { true })
          && fixture.Bot.LastRuntimeSummary.ConfigurationDeliveryStatus == "Applied"
          && fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData
          && Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
      });
      Check("reserved FAILSAFE Global overrides stale analysis and clears SMS overlays", () =>
      {
        using var fixture = new Fixture();
        fixture.Configuration.AnalyzerSettings.GlobalSettings.Insert(0, new GlobalSetting
        {
          SettingName = "FAILSAFE",
          PairsProperties = new Dictionary<string, object> { ["DEFAULT_sell_only_mode_enabled"] = true }
        });
        fixture.Bot.TriggeredSingleMarketSettings = new Dictionary<string, List<SingleMarketSetting>>
        { ["BTCUSDT"] = new List<SingleMarketSetting> { fixture.Sms } };
        fixture.Bot.PairsLines.Add("BTC_sell_only_mode_enabled = false");
        fixture.Bot.PairsLines.Add("# PTMagic_SingleMarketSettings - temporary");
        Set(fixture.Bot, "_raidAnalysisBuilt", false);
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.Sent[0].SettingName == "FAILSAFE"
          && fixture.Sent[0].IncompleteData
          && fixture.Sent[0].Pairs.Any(line => line.Contains("DEFAULT_sell_only_mode_enabled = true"))
          && fixture.Bot.TriggeredSingleMarketSettings.Count == 0
          && fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData);
      });
      Check("stale watchdog does not publish FAILSAFE or override last valid delivery", () =>
      {
        using var fixture = new Fixture();
        fixture.Configuration.AnalyzerSettings.GlobalSettings.Insert(0, new GlobalSetting
        {
          SettingName = "FAILSAFE",
          PairsProperties = new Dictionary<string, object> { ["DEFAULT_sell_only_mode_enabled"] = true }
        });
        fixture.SelectRisk();
        fixture.CompileClean();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        int previousSends = fixture.Sent.Count;
        string previousHash = fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
        Set(fixture.Bot, "_lastFreshAnalysisUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(fixture.Bot, "WatchdogTick", false);
        Require(fixture.Sent.Count == previousSends
          && fixture.Bot.ActiveSettingName == "Risk"
          && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Risk"
          && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == previousHash
          && !fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData);
      });
      Check("watchdog warning does not interfere with fresh raid or SMS", () =>
      {
        using var fixture = new Fixture();
        fixture.BeforeRaid();
        Set(fixture.Bot, "_lastFreshAnalysisUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(fixture.Bot, "WatchdogTick", false);
        Require(Get<DateTimeOffset>(fixture.Bot, "_lastWatchdogAttemptUtc") > DateTimeOffset.MinValue
          && fixture.Sent.Count == 0 && !fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData);
        SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", DateTimeOffset.UtcNow);
        object[] args = { fixture.Configuration.AnalyzerSettings.GlobalSettings.Single(setting => setting.SettingName == "Default"), new List<string>() };
        Call(fixture.Bot, "ActivateSetting", args);
        fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        fixture.RecentVolume(100);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Last().SettingName == "Default" &&
          !fixture.Sent.Last().IncompleteData && !fixture.Sent.Last().SmsSuppressed &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT"));
      });
      Check("watchdog warnings preserve flood protection while a confirmed incomplete delivery allows recovery", () =>
      {
        foreach (bool incomplete in new[] { false, true })
        {
          using var fixture = new Fixture();
          fixture.Configuration.GeneralSettings.Application.FloodProtectionMinutes = 15;
          fixture.SelectRisk();
          Set(fixture.Bot, "_selectionIndeterminate", incomplete);
          Call(fixture.Bot, "SaveProfitTrailerProperties");
          Require(fixture.Sent.Count == 1 && fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData == incomplete);

          fixture.BeforeRaid();
          fixture.Bot.LastSettingsChange = DateTime.UtcNow;
          Call(fixture.Bot, "WatchdogTick", true);
          Require(Get<DateTimeOffset>(fixture.Bot, "_lastWatchdogAttemptUtc") > DateTimeOffset.MinValue
            && fixture.Sent.Count == 1 && fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData == incomplete);
          var next = fixture.Configuration.AnalyzerSettings.GlobalSettings.Single(s => s.SettingName == "Default");
          Call(fixture.Bot, "ActivateSetting", next, new List<string>());
          Require(fixture.Bot.ActiveSettingName == (incomplete ? "Default" : "Risk"));
          Require(fixture.Bot.GlobalSettingWritten == incomplete);
          Require(fixture.Bot.LastRuntimeSummary.FloodProtectedSetting == (incomplete ? null : next));
        }
      });
      Check("fresh provisional Global without FAILSAFE retains valid SMS and reason", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        fixture.RecentVolume(100);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Set(fixture.Bot, "_selectionIndeterminate", true);
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Last().IncompleteData && !fixture.Sent.Last().SmsSuppressed &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          fixture.Bot.ConfigurationDelivery.Confirmed.SmsSuppressed == false &&
          fixture.Bot.LastRuntimeSummary.ConfirmedIncompleteDataReason.Contains("No ordinary Global expression"));
      });
      Check("watchdog without FAILSAFE retains confirmed configuration and does not send", () =>
      {
        using var fixture = new Fixture();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        fixture.BeforeRaid();
        int previousSends = fixture.Sent.Count;
        string previousHash = fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
        Set(fixture.Bot, "_lastFreshAnalysisUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(fixture.Bot, "WatchdogTick", false);
        Require(fixture.Sent.Count == previousSends
          && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default"
          && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == previousHash
          && !fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData);
      });
      Check("failed provisional transfer preserves the normal confirmed PT setting", () =>
      {
        using var fixture = new Fixture();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        fixture.BeforeRaid();
        fixture.SelectRisk();
        Set(fixture.Bot, "_raidAnalysisBuilt", false);
        fixture.Next = ConfigurationDeliveryResult.Failed("transport unavailable");
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default"
          && !fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData
          && fixture.Bot.ConfigurationDelivery.Pending
          && fixture.Bot.ActiveSettingName == "Default"
          && !fixture.Bot.LastRuntimeSummary.ConfirmedIncompleteData);
      });
      Check("incomplete best-available selection uses observations before prior name", () =>
      {
        var selected = IncompleteGlobalPolicy.SelectBestAvailable(new[]
        {
          new IncompleteGlobalCandidate { SettingName = "FAILSAFE", Result = TriggerTruthValue.True },
          new IncompleteGlobalCandidate { SettingName = "More", Result = TriggerTruthValue.Unavailable, KnownMatches = 2 },
          new IncompleteGlobalCandidate { SettingName = "Less", Result = TriggerTruthValue.Unavailable, KnownMatches = 1 }
        }, "Less", "Default");
        Require(selected == "More");
        Require(IncompleteGlobalPolicy.SelectBestAvailable(Array.Empty<IncompleteGlobalCandidate>(),
          "Last", "Default") == "Last");
      });
      Check("normal settings acknowledgement never triggers SOM off", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        fixture.SelectRisk(); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.SomCalls.SequenceEqual(new[] { true }));
        Require(fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Risk" &&
          !Get<bool>(fixture.Bot, "_firstSuccessfulRaidPending"));
        fixture.BeforeRaid(); fixture.CompileClean();
        Call(fixture.Bot, "EnsureStartupSellOnlyMode"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) &&
          Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
      });
      Check("inconclusive raid delivers provisionally without releasing startup SOM", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Set(fixture.Bot, "_selectionIndeterminate", true);
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.SomCalls.SequenceEqual(new[] { true })
          && fixture.Bot.ConfigurationDelivery.Confirmed.IncompleteData);
      });
      Check("startup guard checkpoint restores pending control without storing credentials or properties", () =>
      {
        using var fixture = new Fixture(); bool intentSavedBeforeEnable = false;
        fixture.BeforeSomSend = enabled =>
        {
          if (enabled)
          {
            var state = StartupSellOnlyModeState.Load(fixture.GuardCheckpoint);
            intentSavedBeforeEnable = state?.EnableIntentPending == true &&
              state.ManualReviewRequired && !state.EnabledAcknowledged;
          }
        };
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Require(intentSavedBeforeEnable); fixture.BeforeSomSend = null;
        string json = File.ReadAllText(fixture.GuardCheckpoint);
        Require(!json.Contains("dummy-token-one", StringComparison.Ordinal) && !json.Contains("pt-one.invalid", StringComparison.Ordinal)
          && !json.Contains("DEFAULT_sell_only_mode_enabled", StringComparison.Ordinal));
        Set(fixture.Bot, "_startupGuardPending", false); Set(fixture.Bot, "_startupGuardActive", false);
        Call(fixture.Bot, "InitializeDeliveryTracking");
        Require(!Get<bool>(fixture.Bot, "_startupGuardPending") &&
          Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 0);
      });
      Check("startup opt-out sends no SOM request when no owned operation is pending", () =>
      {
        using var fixture = new Fixture(); fixture.Configuration.GeneralSettings.Application.StartupSellOnlyMode = false;
        Call(fixture.Bot, "EnsureStartupSellOnlyMode"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.SomCalls.Count == 0 && fixture.Sent.Count == 1 && !File.Exists(fixture.GuardCheckpoint));
      });
      Check("startup opt-out never disables previously enabled SOM", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        fixture.Configuration.GeneralSettings.Application.StartupSellOnlyMode = false;
        Call(fixture.Bot, "InitializeDeliveryTracking");
        Call(fixture.Bot, "EnsureStartupSellOnlyMode"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 1 &&
          Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
      });
      Check("market-wide metric headers have two centered rows with clear hierarchy", () =>
      {
        string root = Directory.GetCurrentDirectory();
        string viewPath = Path.Combine(root, "Monitor", "Pages", "MarketAnalyzer.cshtml");
        string metricsNavigationPath = Path.Combine(root, "Monitor", "Pages", "MarketMetrics.cshtml");
        string cssPath = Path.Combine(root, "Monitor", "wwwroot", "assets", "css", "custom.css");
        if (!File.Exists(viewPath) || !File.Exists(metricsNavigationPath) || !File.Exists(cssPath))
          throw new InvalidOperationException("Run this source integration harness from the PTMagic repository root.");
        string view = File.ReadAllText(viewPath);
        string metricsNavigation = File.ReadAllText(metricsNavigationPath);
        string css = File.ReadAllText(cssPath);
        Require(view.Contains("market-wide-group-titles", StringComparison.Ordinal)
          && view.Contains("market-wide-subheadings", StringComparison.Ordinal)
          && view.Contains("rowspan=\"2\"", StringComparison.Ordinal)
          && view.Contains("Model.DisplayedGlobalMetricGroups", StringComparison.Ordinal)
          && view.Contains("Model.GlobalMetricSubheading(metric)", StringComparison.Ordinal)
          && view.Contains("Heading.ToUpperInvariant()", StringComparison.Ordinal)
          && view.Contains("market-wide-group-line text-muted", StringComparison.Ordinal)
          && view.Contains("@section Styles", StringComparison.Ordinal)
          && view.Contains(".market-wide-grouped th,", StringComparison.Ordinal)
          && view.Contains("text-align: center !important", StringComparison.Ordinal)
          && view.Contains("color: #8f9fb3 !important", StringComparison.Ordinal)
          && view.Contains("Model.FormatMetric(metric, feature)", StringComparison.Ordinal)
          && metricsNavigation.Contains("Market-wide metrics are now displayed on the main Market Analyzer page.", StringComparison.Ordinal)
          && metricsNavigation.Contains("Open Market Analyzer", StringComparison.Ordinal)
          && css.Contains(".market-wide-grouped th,", StringComparison.Ordinal)
          && css.Contains("text-align: center !important", StringComparison.Ordinal)
          && css.Contains("text-transform: uppercase", StringComparison.Ordinal)
          && css.Contains(".market-wide-grouped thead .market-wide-group-line", StringComparison.Ordinal)
          && css.Contains("color: #8f9fb3", StringComparison.Ordinal));
      });
      Check("delivery wording belongs to Health tooltip and running cog takes precedence over warning icon", () =>
      {
        string root = Directory.GetCurrentDirectory();
        string tickerPath = Path.Combine(root, "Monitor", "Pages", "_get", "TickerWidgets.cshtml");
        string cssPath = Path.Combine(root, "Monitor", "wwwroot", "assets", "css", "custom.css");
        if (!File.Exists(tickerPath) || !File.Exists(cssPath))
          throw new InvalidOperationException("Run this source integration harness from the PTMagic repository root.");
        string ticker = File.ReadAllText(tickerPath);
        string css = File.ReadAllText(cssPath);
        int globalTooltip = ticker.IndexOf("string globalSettingInfoTooltip =", StringComparison.Ordinal);
        int healthTooltip = ticker.IndexOf("string ptMagicHealthTooltip =", StringComparison.Ordinal);
        int warningIcon = ticker.LastIndexOf("ptMagicHealthIcon = \"fa-exclamation-triangle\";", StringComparison.Ordinal);
        int runningCog = ticker.IndexOf("ptMagicHealthIcon = \"fa-cog fa-spin\";", StringComparison.Ordinal);
        Require(globalTooltip >= 0 && healthTooltip > globalTooltip &&
          warningIcon >= healthTooltip && runningCog > warningIcon);
        string globalInfo = ticker.Substring(globalTooltip, healthTooltip - globalTooltip);
        Require(!globalInfo.Contains("Delivered to PT", StringComparison.Ordinal)
          && !globalInfo.Contains("(Incomplete Data)", StringComparison.Ordinal)
          && ticker.Contains("ptMagicHealthTooltip += \" \" + (deliveredToPT ? \"Delivered to PT\" : \"Not Delivered to PT\")", StringComparison.Ordinal)
          && ticker.Contains("Model.Summary.ConfirmedIncompleteData ? \" (Incomplete Data)\" : \"\"", StringComparison.Ordinal)
          && ticker.Contains("ptMagicHealthTooltip = \"Raid in progress. \" + ptMagicHealthTooltip;", StringComparison.Ordinal)
          && ticker.Contains("healthIconColor = \"text-warning\";", StringComparison.Ordinal)
          && ticker.Contains("Model.Summary.AppliedGlobalSettingName", StringComparison.Ordinal)
          && ticker.Contains("Model.Summary.StartupSellOnlyModeActive", StringComparison.Ordinal)
          && ticker.Contains("globalSettingInfoTooltip += \"<br />Startup SOM\"", StringComparison.Ordinal)
          && !ticker.Contains("<b>Instance: </b>", StringComparison.Ordinal)
          && !ticker.Contains("<b>Delivery: </b>", StringComparison.Ordinal)
          && !ticker.Contains("<b>Startup global SOM: </b>", StringComparison.Ordinal)
          && ticker.Contains("tooltip-global-setting", StringComparison.Ordinal)
          && css.Contains(".tooltip-global-setting", StringComparison.Ordinal)
          && css.Contains("white-space: nowrap", StringComparison.Ordinal));
      });
      Check("Monitor SOM ticker is red, explains manual release and is removed on raid three", () =>
      {
        string root = Directory.GetCurrentDirectory();
        string tickerPath = Path.Combine(root, "Monitor", "Pages", "_get", "TickerWidgets.cshtml");
        string layoutPath = Path.Combine(root, "Monitor", "Pages", "_Layout.cshtml");
        if (!File.Exists(tickerPath) || !File.Exists(layoutPath))
          throw new InvalidOperationException("Run this source integration harness from the PTMagic repository root.");
        string ticker = File.ReadAllText(tickerPath);
        string layout = File.ReadAllText(layoutPath);
        Require(ticker.Contains("Model.Summary.StartupSellOnlyModeNoticeVisible", StringComparison.Ordinal) &&
          ticker.Contains("data-ticker-role=\"som-card\"", StringComparison.Ordinal) &&
          ticker.Contains("text-danger", StringComparison.Ordinal) &&
          ticker.Contains("fa-info-circle", StringComparison.Ordinal) &&
          ticker.Contains("manually disable SOM", StringComparison.Ordinal) &&
          layout.Contains("data-ticker-role=\"som-card\"", StringComparison.Ordinal) &&
          layout.Contains("$somCard.remove()", StringComparison.Ordinal));
      });
      Check("first two startup raids display SOM notice, third clears", () =>
      {
        using var fixture = new Fixture();
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        for (int raid = 1; raid <= 3; raid++)
        {
          Call(fixture.Bot, "CountStartupSomNoticeRaid");
          Call(fixture.Bot, "UpdateDeliverySummary");
          Require(fixture.Bot.LastRuntimeSummary.StartupSellOnlyModeNoticeVisible == (raid <= 2));
        }
        Require(fixture.SomCalls.SequenceEqual(new[] { true }));
        Require(StartupSellOnlyModeState.Load(fixture.GuardCheckpoint).NoticeRaidCount == 3);
      });
      Check("legacy release checkpoint migrates into review-only without disabling SOM", () =>
      {
        using var fixture = new Fixture();
        var fingerprint = typeof(Engine).GetMethod("StartupGuardDestinationFingerprint",
          BindingFlags.Instance | BindingFlags.NonPublic);
        string destination = (string)fingerprint.Invoke(fixture.Bot, null);
        File.WriteAllText(fixture.GuardCheckpoint, JsonConvert.SerializeObject(new
        {
          SchemaVersion = 1, DestinationHash = destination,
          PendingRelease = true, EnabledAcknowledged = true
        }));
        var restored = StartupSellOnlyModeState.Load(fixture.GuardCheckpoint);
        Require(restored.SchemaVersion == 2 && restored.ManualReviewRequired &&
          !restored.EnableIntentPending);
        fixture.Configuration.GeneralSettings.Application.StartupSellOnlyMode = false;
        Call(fixture.Bot, "InitializeDeliveryTracking");
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Require(fixture.SomCalls.Count == 0 &&
          Get<bool>(fixture.Bot, "_startupGuardManualReviewRequired"));
      });
      Check("a new process can enable the next startup without any automatic release", () =>
      {
        using var fixture = new Fixture();
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Call(fixture.Bot, "CountStartupSomNoticeRaid");
        // Simulate process restart with a matching previous enable checkpoint.
        Set(fixture.Bot, "_startupEnableAttemptedThisProcess", false);
        Call(fixture.Bot, "InitializeDeliveryTracking");
        Call(fixture.Bot, "EnsureStartupSellOnlyMode");
        Call(fixture.Bot, "CountStartupSomNoticeRaid");
        Require(fixture.SomCalls.SequenceEqual(new[] { true, true }) &&
          fixture.Bot.LastRuntimeSummary.StartupSellOnlyModeNoticeVisible &&
          StartupSellOnlyModeState.Load(fixture.GuardCheckpoint).NoticeRaidCount == 1);
      });
      Check("TestMode previews startup enable without PT API calls or live checkpoint writes", () =>
      {
        using var fixture = new Fixture(); fixture.Configuration.GeneralSettings.Application.TestMode = true; Call(fixture.Bot, "EnsureDeliveryContext");
        Call(fixture.Bot, "EnsureStartupSellOnlyMode"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.SomCalls.Count == 0 && fixture.Sent.Count == 0 && !File.Exists(fixture.GuardCheckpoint) && !File.Exists(fixture.Checkpoint));
        Require(!Get<bool>(fixture.Bot, "_startupGuardPending"));
      });
      Check("TestMode cannot change persisted live global SOM ownership", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "EnsureStartupSellOnlyMode"); string before = File.ReadAllText(fixture.GuardCheckpoint);
        fixture.Configuration.GeneralSettings.Application.TestMode = true; Call(fixture.Bot, "EnsureDeliveryContext");
        Call(fixture.Bot, "EnsureStartupSellOnlyMode"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.SomCalls.SequenceEqual(new[] { true }) && fixture.Sent.Count == 0 && File.ReadAllText(fixture.GuardCheckpoint) == before);
      });
      Check("volume-only configuration publishes provisional settings with expired observation pin", () =>
      {
        using var fixture = new Fixture(); SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", DateTimeOffset.UtcNow.AddHours(-1));
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.Bot.LastRuntimeSummary.ConfigurationDeliveryStatus == "Applied"
          && fixture.Bot.LastRuntimeSummary.ConfirmedIncompleteData);
      });
      Check("Futures only-normalized trends skip unnecessary legacy 1m reconstruction", () =>
      {
        using var fixture = new Fixture();
        var method = typeof(Core.MarketAnalyzer.BinanceFutures).GetMethod(
          "ShouldSkipLegacyHistoricalRebuild", BindingFlags.Static | BindingFlags.NonPublic);
        Require(method != null);
        bool Skip() => (bool)method.Invoke(null, new object[] { fixture.Configuration });
        Require(!Skip());
        fixture.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(
          new MarketTrend { Name = "M15", Platform = "Exchange", TrendMinutes = 15 });
        Require(Skip());
        fixture.Configuration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Add(
          new MarketTrend { Name = "H1Legacy", Platform = "Legacy", TrendMinutes = 60 });
        Require(!Skip());
      });
      Check("property-free diagnostic SMS unknown does not defer initial configuration", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        fixture.Sms.PairsProperties.Clear();
        fixture.Sms.Triggers = new List<Trigger> {
          new Trigger { Tag = "A", MarketTrendName = "MissingTrend",
            Metric = "TakerBuyRatio", MarketTrendRelation = "Absolute", MinChange = 0.5 } };
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(!Get<bool>(fixture.Bot, "_selectionIndeterminate"));
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 &&
          fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default");
      });
      Check("unknown actionable SMS protects its market while allowing first PT delivery", () =>
      {
        foreach (bool stop in new[] { false, true })
        {
          using var fixture = new Fixture();
          fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
          fixture.Sms.Triggers = new List<Trigger> {
            new Trigger { Tag = "A", MarketTrendName = "MissingTrend",
              Metric = "TakerBuyRatio", MarketTrendRelation = "Absolute", MinChange = 0.5 } };
          if (stop)
          {
            fixture.Sms.PairsProperties.Clear();
            fixture.Sms.StopProcessWhenTriggered = true;
          }
          Call(fixture.Bot, "ApplySingleMarketSettings");
          Require(!Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
            fixture.Bot.PairsLines.Count(line => line == "BTC_sell_only_mode_enabled = true") == 1 &&
            fixture.Bot.PairsLines.Count(line => line == "BTC_DCA_enabled = false") == 1);
          Call(fixture.Bot, "SaveProfitTrailerProperties");
          Require(fixture.Sent.Count == 1 &&
            fixture.Bot.LastRuntimeSummary.ConfigurationDeliveryStatus == "Applied" &&
            fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default");
        }
      });
      Check("SMS unknown on one market does not block another market and clears when recovered", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.MarketList = new List<string> { "BTCUSDT", "ETHUSDT" };
        fixture.RecentVolume(100);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(!Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          !fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("ETHUSDT") &&
          fixture.Bot.PairsLines.Contains("ETH_sell_only_mode_enabled = true") &&
          fixture.Bot.PairsLines.Contains("ETH_DCA_enabled = false") &&
          !fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 &&
          fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default");

        fixture.BeforeRaid(); fixture.CompileClean();
        Set(fixture.Bot, "_recentMarketSnapshots", new Dictionary<string, Market>(StringComparer.OrdinalIgnoreCase)
        {
          ["BTCUSDT"] = new Market { Name = "BTCUSDT", Symbol = "BTCUSDT", Price = 100, Volume24h = 100 },
          ["ETHUSDT"] = new Market { Name = "ETHUSDT", Symbol = "ETHUSDT", Price = 100, Volume24h = 100 }
        });
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(!fixture.Bot.PairsLines.Contains("ETH_DCA_enabled = false") &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("ETHUSDT"));
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 2 && !fixture.Sent[1].Pairs.Contains("ETH_DCA_enabled = false"));
      });
      Check("unavailable stop-process SMS overrides conflicting known pair permissions", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        fixture.Sms.PairsProperties["sell_only_mode_enabled"] = false;
        fixture.Sms.PairsProperties["DCA_enabled"] = true;
        fixture.Sms.Triggers = new List<Trigger> { new Trigger { Tag = "V", Min24hVolume = 10 } };
        fixture.Configuration.AnalyzerSettings.SingleMarketSettings.Add(new SingleMarketSetting
        {
          SettingName = "UnknownStop", StopProcessWhenTriggered = true,
          Triggers = new List<Trigger> { new Trigger { Tag = "X", MarketTrendName = "MissingTrend",
            Metric = "ATRP", MarketTrendRelation = "Absolute", MinChange = 1.0 } }
        });
        fixture.RecentVolume(100);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          fixture.Bot.PairsLines.Count(line => line == "BTC_sell_only_mode_enabled = true") == 1 &&
          fixture.Bot.PairsLines.Count(line => line == "BTC_DCA_enabled = false") == 1 &&
          !fixture.Bot.PairsLines.Contains("BTC_sell_only_mode_enabled = false") &&
          !fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = true"));
      });
      Check("missing strong severity admits only its named confirmed fallback and retains prior severe tier", () =>
      {
        foreach (bool confirmedSevere in new[] { false, true })
        {
          using var fixture = new Fixture();
          fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
          fixture.RecentVolume(100);
          var strong = fixture.Sms;
          strong.StopProcessWhenTriggered = true;
          strong.IndeterminateFallbackSetting = "EarlyVeto";
          if (confirmedSevere)
          {
            strong.Triggers = new List<Trigger> { new Trigger { Min24hVolume = 10 } };
            Call(fixture.Bot, "ApplySingleMarketSettings");
            Call(fixture.Bot, "SaveProfitTrailerProperties");
            fixture.BeforeRaid(); fixture.CompileClean();
          }
          strong.Triggers = new List<Trigger> { new Trigger { MarketTrendName = "NoSeverity", Metric = "ATRP", MinChange = 1 } };
          fixture.Configuration.AnalyzerSettings.SingleMarketSettings.Add(new SingleMarketSetting
          {
            SettingName = "EarlyVeto", StopProcessWhenTriggered = true,
            Triggers = new List<Trigger> { new Trigger { Min24hVolume = 10 } },
            PairsProperties = new Dictionary<string, object> { ["sell_only_mode_enabled"] = true }
          });
          fixture.Configuration.AnalyzerSettings.SingleMarketSettings.Add(new SingleMarketSetting
          {
            SettingName = "LaterPermission", Triggers = new List<Trigger> { new Trigger { Min24hVolume = 1 } }
          });
          Call(fixture.Bot, "ApplySingleMarketSettings");
          var selected = fixture.Bot.TriggeredSingleMarketSettings["BTCUSDT"];
          Require(selected.Count == 1 && selected[0].SettingName == (confirmedSevere ? strong.SettingName : "EarlyVeto"));
          Require(fixture.Bot.PairsLines.Contains("BTC_sell_only_mode_enabled = true")
            && fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
        }
      });
      Check("SMS comments use compact market and setting names in PAIRS, DCA and INDICATORS", () =>
      {
        using var fixture = new Fixture();
        var bot = fixture.Bot;
        var settings = new List<SingleMarketSetting> { new SingleMarketSetting
        {
          SettingName = "SS07_RECOVERY_LEADER",
          PairsProperties = { ["sell_only_mode_enabled"] = true },
          DCAProperties = { ["DEFAULT_DCA_enabled"] = false },
          IndicatorsProperties = { ["RSI_candle_period"] = 600 }
        } };
        bot.TriggeredSingleMarketSettings["BIOUSDT"] = settings;
        SettingsHandler.CompileSingleMarketProperties(bot, new());
        const string header = "# BIOUSDT: SS07_RECOVERY_LEADER";
        Require(bot.PairsLines.TakeLast(2).SequenceEqual(new[] { header, "BIO_sell_only_mode_enabled = true" }));
        Require(bot.DCALines.TakeLast(2).SequenceEqual(new[] { header, "BIO_DCA_enabled = false" }));
        Require(bot.IndicatorsLines.TakeLast(2).SequenceEqual(new[] { header, "BIO_RSI_candle_period = 600" }));

        settings.Add(new SingleMarketSetting { SettingName = "Protection" });
        SettingsHandler.CompileSingleMarketProperties(bot, new());
        foreach (var lines in new[] { bot.PairsLines, bot.DCALines, bot.IndicatorsLines })
          Require(lines.Single(line => line.StartsWith("# BIOUSDT")) == header + ", Protection");
      });
      Check("last SMS removal on clean rebuilt properties still sends removal", () =>
      {
        using var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" }; fixture.RecentVolume(100);
        Call(fixture.Bot, "ApplySingleMarketSettings"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 1 && fixture.Sent[0].Pairs.Any(line => line.StartsWith("BTC_sell_only_mode_enabled", StringComparison.Ordinal)));
        fixture.BeforeRaid(); fixture.CompileClean(); fixture.RecentVolume(1);
        Require(!fixture.Bot.PairsLines.Any(line => line.Contains("PTMagic_SingleMarketSettings", StringComparison.Ordinal)));
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingChanged && fixture.Bot.TriggeredSingleMarketSettings.Count == 0 && fixture.Bot.SingleMarketSettingSummaries.Count == 0);
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 2 && !fixture.Sent[1].Pairs.Any(line => line.StartsWith("BTC_sell_only_mode_enabled", StringComparison.Ordinal)));
      });
      Check("failed switch restores applied view and successful fresh retry commits desired setting", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "SaveProfitTrailerProperties"); fixture.BeforeRaid();
        fixture.SelectRisk(); fixture.Next = ConfigurationDeliveryResult.Failed("fake failure"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Bot.ActiveSettingName == "Default" && fixture.Bot.LastRuntimeSummary.AppliedGlobalSettingName == "Default" && fixture.Bot.LastRuntimeSummary.DesiredGlobalSettingName == "Risk" && fixture.Bot.ConfigurationDelivery.Pending);
        fixture.Next = ConfigurationDeliveryResult.Applied(); fixture.SelectRisk(); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 3 && fixture.Bot.ActiveSettingName == "Risk" && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Risk");
      });
      Check("real TestMode save never sends or changes live acknowledgement", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "SaveProfitTrailerProperties");
        string checkpoint = File.ReadAllText(fixture.Checkpoint); int sends = fixture.Sent.Count;
        fixture.Configuration.GeneralSettings.Application.TestMode = true; Call(fixture.Bot, "EnsureDeliveryContext"); fixture.SelectRisk();
        Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == sends && File.ReadAllText(fixture.Checkpoint) == checkpoint && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default" && fixture.Bot.LastRuntimeSummary.ConfigurationDeliveryStatus.StartsWith("TestMode", StringComparison.Ordinal));
      });
      Check("same-name configuration reload retries changed properties after failure", () =>
      {
        using var fixture = new Fixture(); Call(fixture.Bot, "SaveProfitTrailerProperties"); string priorHash = fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash;
        fixture.BeforeRaid(); fixture.Bot.ActiveSetting.PairsProperties["DEFAULT_sell_only_mode_enabled"] = true; fixture.CompileClean();
        fixture.Next = ConfigurationDeliveryResult.Failed("fake failure"); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Bot.ConfigurationDelivery.Pending && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash == priorHash);
        fixture.Next = ConfigurationDeliveryResult.Applied(); fixture.CompileClean(); Call(fixture.Bot, "SaveProfitTrailerProperties");
        Require(fixture.Sent.Count == 3 && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedSettingName == "Default" && fixture.Bot.ConfigurationDelivery.Confirmed.AppliedPayloadHash != priorHash);
      });
      Check("TestMode SMS persistence cannot replace live off-trigger latch", () =>
      {
        using var fixture = new Fixture(); fixture.Bot.SingleMarketSettingSummaries = new List<SingleMarketSettingSummary> { fixture.SmsSummary("BTCUSDT") };
        Call(fixture.Bot, "SaveSingleMarketSettingsSummary"); string livePath = Path.Combine(fixture.Root, Constants.PTMagicPathData, "SingleMarketSettingSummary.json"); string live = File.ReadAllText(livePath);
        fixture.Configuration.GeneralSettings.Application.TestMode = true; fixture.Bot.SingleMarketSettingSummaries = new List<SingleMarketSettingSummary> { fixture.SmsSummary("ETHUSDT") };
        Call(fixture.Bot, "SaveSingleMarketSettingsSummary");
        Require(File.ReadAllText(livePath) == live && File.Exists(Path.Combine(fixture.Root, Constants.PTMagicPathData, "SingleMarketSettingSummary.TestMode.json")));
        fixture.Configuration.GeneralSettings.Application.TestMode = false; Call(fixture.Bot, "LoadSMSSummaries");
        Require(fixture.Bot.SingleMarketSettingSummaries.Single().Market == "BTCUSDT");
      });
      Check("SMS evaluation emits no progress dots while preserving active-market results", () =>
      {
        using var fixture = new Fixture();
        fixture.Bot.MarketList = Enumerable.Range(1, 51)
          .Select(index => "DIAG" + index.ToString("D3") + "USDT").ToList();
        TextWriter originalOut = Console.Out;
        using var captured = new StringWriter();
        try
        {
          Console.SetOut(captured);
          Call(fixture.Bot, "ApplySingleMarketSettings");
        }
        finally
        {
          Console.SetOut(originalOut);
        }
        string[] outputLines = captured.ToString().Replace("\r\n", "\n")
          .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Require(outputLines.Length == 0,
          "SMS evaluations must not write console progress dots.");
        Require(fixture.Bot.TriggeredSingleMarketSettings.Count == 0 &&
          fixture.Bot.SingleMarketSettingsCount.Count == 0);

        // Activated SMS still compiles its property overrides, without
        // producing any console progress output.
        using var active = new Fixture();
        active.Bot.MarketList = new List<string> { "BTCUSDT" };
        active.RecentVolume(100);
        TextWriter beforeActive = Console.Out;
        using var activeOutput = new StringWriter();
        try
        {
          Console.SetOut(activeOutput);
          Call(active.Bot, "ApplySingleMarketSettings");
        }
        finally
        {
          Console.SetOut(beforeActive);
        }
        string[] activeLines = activeOutput.ToString().Replace("\r\n", "\n")
          .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Require(activeLines.Length == 0 &&
          active.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          active.Bot.SingleMarketSettingsCount.TryGetValue(active.Sms.SettingName, out int activeCount) &&
          activeCount == 1);
      });
      Check("missing volume remains unknown in AND with a known age condition", () =>
      {
        using var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        fixture.Sms.Triggers.Add(new Trigger { Tag = "Age", AgeDaysLowerThan = 7 });
        fixture.Bot.MarketInfos["BTCUSDT"] = new MarketInfo { Name = "BTCUSDT", FirstSeen = DateTime.UtcNow.AddDays(-1) };
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.Count == 0 &&
          !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
          fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
      });
      Check("unknown activation retains existing SMS without off-triggers", () =>
      {
        using var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
        var original = fixture.SmsSummary("BTCUSDT"); fixture.Bot.SingleMarketSettingSummaries.Add(original);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          ReferenceEquals(original, fixture.Bot.SingleMarketSettingSummaries.Single()) &&
          !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
          fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
      });
      Check("sentinel first-seen time keeps age unavailable", () => AgeUnavailable(Constants.confMinDate));
      Check("future first-seen time keeps age unavailable", () => AgeUnavailable(DateTime.UtcNow.AddDays(1)));
      Check("nonfinite volume keeps activation unavailable", () =>
      {
        using var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" }; fixture.RecentVolume(Double.NaN);
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.TriggeredSingleMarketSettings.Count == 0 &&
          !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
          fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
      });
      Check("missing off-trigger AND known true cannot remove active SMS", () =>
      {
        using var fixture = OffFixture("AND"); Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingSummaries.Count == 1 &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") &&
          !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
          fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
      });
      Check("missing off-trigger OR known true can conclusively remove SMS", () =>
      {
        using var fixture = OffFixture("OR"); Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingSummaries.Count == 0 && fixture.Bot.TriggeredSingleMarketSettings.Count == 0 && !Get<bool>(fixture.Bot, "_selectionIndeterminate"));
      });
      Check("unresolved exact vote keeps active SMS with missing metric", () =>
      {
        using var fixture = OffFixture("Exactly(1, Missing, Clock)");
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingSummaries.Count == 1 &&
          fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT"));
      });
      Check("time and volume can resolve an off vote despite a missing metric", () =>
      {
        using var fixture = OffFixture("AtLeast(2, Missing, Clock, Exactly(1, Liquid))");
        fixture.Sms.OffTriggers.Add(new OffTrigger { Tag = "Liquid", Min24hVolume = 0.5 });
        Call(fixture.Bot, "ApplySingleMarketSettings");
        Require(fixture.Bot.SingleMarketSettingSummaries.Count == 0 && fixture.Bot.TriggeredSingleMarketSettings.Count == 0);
      });
      Check("SMS activation requires a conclusive vote", () =>
      {
        foreach (int threshold in new[] { 1, 2 })
        {
          using var fixture = new Fixture();
          fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
          fixture.RecentVolume(100);
          fixture.Sms.Triggers.Add(new Trigger { Tag = "Missing", MarketTrendName = "DeletedTrend" });
          fixture.Sms.TriggerConnection = $"AtLeast({threshold}, Volume, Missing)";
          Call(fixture.Bot, "ApplySingleMarketSettings");
          Require(fixture.Bot.TriggeredSingleMarketSettings.ContainsKey("BTCUSDT") == (threshold == 1));
        }
      });
      Check("negated missing global reference cannot activate candidate", () =>
      {
        using var fixture = new Fixture(); var risk = fixture.Configuration.AnalyzerSettings.GlobalSettings.Single(setting => setting.SettingName == "Risk");
        risk.Triggers.Add(new Trigger { MarketTrendName = "DeletedTrend", Tag = "Missing" }); risk.TriggerConnection = "!Missing";
        object[] arguments = { fixture.Bot.ActiveSetting, new List<string>() }; Call(fixture.Bot, "CheckGlobalSettingsTriggers", arguments);
        Require(((GlobalSetting)arguments[0]).SettingName == "Default" && Get<bool>(fixture.Bot, "_selectionIndeterminate"));
      });
      Console.WriteLine("Configuration lifecycle checks passed: " + _passed + ".");
      return 0;
    }
    catch (Exception error) { Console.Error.WriteLine("Configuration lifecycle FAILED: " + error); return 1; }
  }

  private static Fixture OffFixture(string connection)
  {
    var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" }; fixture.RecentVolume(1);
    fixture.Sms.OffTriggerConnection = connection;
    fixture.Sms.OffTriggers = new List<OffTrigger> { new OffTrigger { Tag = "Missing", MarketTrendName = "DeletedTrend" }, new OffTrigger { Tag = "Clock", HoursSinceTriggered = 1 } };
    fixture.Bot.SingleMarketSettingSummaries.Add(fixture.SmsSummary("BTCUSDT")); return fixture;
  }

  private static void AgeUnavailable(DateTime firstSeen)
  {
    using var fixture = new Fixture(); fixture.Bot.MarketList = new List<string> { "BTCUSDT" };
    fixture.Sms.Triggers = new List<Trigger> { new Trigger { Tag = "Age", AgeDaysLowerThan = 7 } };
    fixture.Bot.MarketInfos["BTCUSDT"] = new MarketInfo { Name = "BTCUSDT", FirstSeen = firstSeen };
    Call(fixture.Bot, "ApplySingleMarketSettings");
    Require(fixture.Bot.TriggeredSingleMarketSettings.Count == 0 &&
      !Get<bool>(fixture.Bot, "_selectionIndeterminate") &&
      fixture.Bot.PairsLines.Contains("BTC_DCA_enabled = false"));
  }

  private static ConfigurationPayload Payload(string setting) => new ConfigurationPayload(setting,
    new[] { "DEFAULT_sell_only_mode_enabled = false" }, new[] { "DEFAULT_DCA_enabled = true" }, new[] { "RSI_candle_period = 300" }, "destination");

  private static (string Name, Func<string, CancellationToken, Task<double>> Read)[] PriceAdapters(Fixture fixture) =>
    new (string, Func<string, CancellationToken, Task<double>>)[]
    {
      ("Binance", (quote, token) => Core.MarketAnalyzer.Binance.GetMainCurrencyPriceAsync(quote, fixture.Configuration, Log, token)),
      ("BinanceFutures", (quote, token) => Core.MarketAnalyzer.BinanceFutures.GetMainCurrencyPriceAsync(quote, fixture.Configuration, Log, token)),
      ("BinanceUS", (quote, token) => Core.MarketAnalyzer.BinanceUS.GetMainCurrencyPriceAsync(quote, fixture.Configuration, Log, token))
    };

  private static (string Name, Func<string, CancellationToken, Task<List<string>>> Read)[] MarketDataAdapters(Fixture fixture) =>
    new (string, Func<string, CancellationToken, Task<List<string>>>)[]
    {
      ("Binance", (quote, token) => Core.MarketAnalyzer.Binance.GetMarketDataAsync(quote, fixture.Bot.MarketInfos, fixture.Configuration, Log, token)),
      ("BinanceFutures", (quote, token) => Core.MarketAnalyzer.BinanceFutures.GetMarketDataAsync(quote, fixture.Bot.MarketInfos, fixture.Configuration, Log, token)),
      ("BinanceUS", (quote, token) => Core.MarketAnalyzer.BinanceUS.GetMarketDataAsync(quote, fixture.Bot.MarketInfos, fixture.Configuration, Log, token))
    };

  private static ConfigurationDeliveryResult Http(Fixture fixture, FakeHttp wire, Func<bool> canSend = null,
    Action<TimeSpan> waitBefore503Retry = null) =>
    SettingsAPI.SendPropertyLinesToAPI(new List<string> { "MARKET = USDT" }, new List<string> { "DEFAULT_DCA_enabled = true" },
      new List<string> { "RSI_candle_period = 300" }, fixture.Configuration, Log, wire.Client, canSend, waitBefore503Retry);

  private static ConfigurationDeliveryResult SomHttp(Fixture fixture, FakeHttp wire, bool enabled, Func<bool> canSend = null) =>
    GlobalSellOnlyModeAPI.Set(fixture.Configuration, enabled, Log, wire.Client, canSend);

  private static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?')
    .Split('&', StringSplitOptions.RemoveEmptyEntries)
    .Select(part => part.Split('=', 2))
    .ToDictionary(parts => WebUtility.UrlDecode(parts[0]), parts => parts.Length > 1 ? WebUtility.UrlDecode(parts[1]) : "", StringComparer.Ordinal);

  private sealed class FakeHttp
  {
    private readonly Func<int, HttpResponseMessage> _response;
    public int Calls { get; private set; }
    public List<string> Bodies { get; } = new List<string>();
    public List<string> Hosts { get; } = new List<string>();
    public List<Uri> Uris { get; } = new List<Uri>();
    public List<HttpMethod> Methods { get; } = new List<HttpMethod>();
    public FakeHttp(Func<int, HttpResponseMessage> response) { _response = response; }
    public HttpClient Client() => new HttpClient(new Handler(this));
    private sealed class Handler : HttpMessageHandler
    {
      private readonly FakeHttp _owner;
      public Handler(FakeHttp owner) { _owner = owner; }
      protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
      {
        if (request.RequestUri.Host != "pt-one.invalid" && request.RequestUri.Host != "pt-two.invalid")
          throw new InvalidOperationException("Unexpected fake target; no real network is permitted.");
        _owner.Calls++; _owner.Hosts.Add(request.RequestUri.Host);
        _owner.Uris.Add(request.RequestUri); _owner.Methods.Add(request.Method);
        _owner.Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        return _owner._response(_owner.Calls);
      }
    }
  }

  private sealed class Fixture : IDisposable
  {
    private readonly string _previousDirectory = Directory.GetCurrentDirectory();
    private readonly object _previousRaidPin = typeof(BinanceFuturesAnalyticsRuntime).GetField("_currentRaidAsOfUtc", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "PTMagic-ConfigurationLifecycle-" + Guid.NewGuid().ToString("N"));
    public string Checkpoint => Path.Combine(Root, Constants.PTMagicPathData, "ConfigurationDeliveryState.json");
    public string GuardCheckpoint => Path.Combine(Root, Constants.PTMagicPathData, "StartupSellOnlyModeState.json");
    public string DefaultPreset(string fileName) => Path.Combine(Root, Constants.PTMagicPathPresets, "Default", fileName);
    public Engine Bot { get; }
    public PTMagicConfiguration Configuration { get; }
    public SingleMarketSetting Sms => Configuration.AnalyzerSettings.SingleMarketSettings[0];
    public List<ConfigurationPayload> Sent { get; } = new List<ConfigurationPayload>();
    public List<bool> SomCalls { get; } = new List<bool>();
    public List<string> Events { get; } = new List<string>();
    public ConfigurationDeliveryResult Next { get; set; } = ConfigurationDeliveryResult.Applied();
    public ConfigurationDeliveryResult SomNext { get; set; } = ConfigurationDeliveryResult.Applied();
    public Action AfterConfigurationSend { get; set; }
    public Action<bool> BeforeSomSend { get; set; }

    public Fixture()
    {
      Directory.CreateDirectory(Root); Directory.CreateDirectory(Path.Combine(Root, Constants.PTMagicPathData));
      Directory.SetCurrentDirectory(Root); SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", DateTimeOffset.UtcNow);
      var general = new GeneralSettings
      {
        Application = new Application
        {
          TestMode = false, Exchange = "BinanceFutures", StartupSellOnlyMode = true, MaxAnalysisAgeSeconds = 300,
          DecisionHistoryEnabled = false, ProfitTrailerMonitorURL = "http://pt-one.invalid/", ProfitTrailerLicense = "dummy-license-one", ProfitTrailerDefaultSettingName = "fixture",
          ProfitTrailerServerAPIToken = "dummy-token-one"
        },
        Monitor = new Core.Main.DataObjects.PTMagicData.Monitor(), Backup = new Backup { IsEnabled = false }, Telegram = new Core.Main.DataObjects.PTMagicData.Telegram { IsEnabled = false }
      };
      var analyzer = new AnalyzerSettings
      {
        MarketAnalyzer = new MarketAnalyzer { StoreDataMaxHours = 24, MarketTrends = new List<MarketTrend>() },
        GlobalSettings = new List<GlobalSetting>
        {
          new GlobalSetting
          {
            SettingName = "Default", PairsProperties = new Dictionary<string, object> { ["File"] = "pairs.properties" },
            DCAProperties = new Dictionary<string, object> { ["File"] = "dca.properties" }, IndicatorsProperties = new Dictionary<string, object> { ["File"] = "indicators.properties" }
          },
          new GlobalSetting { SettingName = "Risk", PairsProperties = new Dictionary<string, object> { ["DEFAULT_sell_only_mode_enabled"] = true } }
        },
        SingleMarketSettings = new List<SingleMarketSetting>
        {
          new SingleMarketSetting
          {
            SettingName = "Protection", Triggers = new List<Trigger> { new Trigger { Tag = "Volume", Min24hVolume = 10 } },
            PairsProperties = new Dictionary<string, object> { ["sell_only_mode_enabled"] = true }
          }
        }
      };
      File.WriteAllText(Path.Combine(Root, "settings.general.json"), JsonConvert.SerializeObject(new GeneralSettingsWrapper { GeneralSettings = general }));
      File.WriteAllText(Path.Combine(Root, "settings.analyzer.json"), JsonConvert.SerializeObject(new AnalyzerSettingsWrapper { AnalyzerSettings = analyzer }));
      string presets = Path.Combine(Root, Constants.PTMagicPathPresets, "Default"); Directory.CreateDirectory(presets);
      File.WriteAllLines(Path.Combine(presets, "pairs.properties"), new[] { "# fixture", "MARKET = USDT", "DEFAULT_sell_only_mode_enabled = false", "ETH_sell_only_mode_enabled = false", "LTC_sell_only_mode = false", "DEFAULT_sell_strategy = GAIN" });
      File.WriteAllLines(Path.Combine(presets, "dca.properties"), new[] { "# fixture", "DEFAULT_DCA_enabled = true" });
      File.WriteAllLines(Path.Combine(presets, "indicators.properties"), new[] { "# fixture", "RSI_candle_period = 300" });
      Configuration = new PTMagicConfiguration(Root);
      GlobalSetting active = Configuration.AnalyzerSettings.GlobalSettings[0];
      Bot = new Engine(Log,
        payload => { Sent.Add(payload); Events.Add("configuration"); AfterConfigurationSend?.Invoke(); return Next; },
        enabled => { BeforeSomSend?.Invoke(enabled); SomCalls.Add(enabled); Events.Add(enabled ? "som:true" : "som:false"); return SomNext; })
      {
        PTMagicConfiguration = Configuration, ActiveSetting = active, ActiveSettingName = active.SettingName,
        DefaultSettingName = active.SettingName, LastRuntime = DateTime.UtcNow,
        LastRuntimeSummary = new Summary { MainMarket = "USDT", CurrentGlobalSetting = active }
      };
      Call(Bot, "InitializeDeliveryTracking"); Set(Bot, "_raidAnalysisBuilt", true); CompileClean(); BeforeRaid();
    }

    public void CompileClean() => SettingsHandler.CompileProperties(Bot, Bot.ActiveSetting, DateTime.UtcNow);
    public void BeforeRaid()
    {
      Set(Bot, "_raidPriorSetting", Bot.ActiveSetting); Set(Bot, "_raidPriorSettingsChange", Bot.LastSettingsChange);
      Set(Bot, "_raidPriorSms", JsonConvert.DeserializeObject<List<SingleMarketSettingSummary>>(JsonConvert.SerializeObject(Bot.SingleMarketSettingSummaries)));
      Set(Bot, "_selectionIndeterminate", false); Set(Bot, "_normalDecisionCommittedThisRaid", false); Set(Bot, "_raidAnalysisBuilt", true);
      Bot.TriggeredSingleMarketSettings = new Dictionary<string, List<SingleMarketSetting>>(); Bot.SingleMarketSettingsCount = new Dictionary<string, int>();
      Bot.GlobalSettingWritten = false; Bot.SingleMarketSettingChanged = false;
      Set(Bot, "_provisionalDecision", false); Set(Bot, "_missingGlobalData", false);
    }
    public void SelectRisk()
    {
      Bot.ActiveSetting = Configuration.AnalyzerSettings.GlobalSettings.Single(setting => setting.SettingName == "Risk");
      Bot.ActiveSettingName = "Risk"; Bot.LastRuntimeSummary.CurrentGlobalSetting = Bot.ActiveSetting; CompileClean();
    }
    public void RecentVolume(double volume) => Set(Bot, "_recentMarketSnapshots", new Dictionary<string, Market>(StringComparer.OrdinalIgnoreCase)
      { ["BTCUSDT"] = new Market { Name = "BTCUSDT", Symbol = "BTCUSDT", Volume24h = volume, Price = 100 } });
    public SingleMarketSettingSummary SmsSummary(string market) => new SingleMarketSettingSummary
    {
      Market = market, SingleMarketSetting = Sms, ActivationDateTimeUTC = DateTime.UtcNow.AddHours(-3),
      TriggerSnapshot = new TriggerSnapshot { LastPrice = 100, Last24hVolume = 100, MatchedTriggersContent = new List<string> { "Protection: Volume" } }
    };
    public void AddSecondTarget()
    {
      Configuration.GeneralSettings.Application.ProfitTrailerMonitorURLXtra = "http://pt-two.invalid/";
      Configuration.GeneralSettings.Application.ProfitTrailerLicenseXtra = "dummy-license-two";
    }
    public void Dispose()
    {
      SetStatic(typeof(BinanceFuturesAnalyticsRuntime), "_currentRaidAsOfUtc", _previousRaidPin);
      Directory.SetCurrentDirectory(_previousDirectory); Directory.Delete(Root, true);
    }
  }

  private static object Call(object target, string name, params object[] arguments)
  {
    try { return target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, arguments); }
    catch (TargetInvocationException error) when (error.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
  }
  private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
  private static T Get<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
  private static void SetStatic(Type type, string name, object value) => type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value);
  private static TException ExpectException<TException>(Action action) where TException : Exception
  {
    try { action(); } catch (TException error) { return error; }
    throw new InvalidOperationException("Expected " + typeof(TException).Name + ".");
  }
  private static InvalidOperationException ExpectPairsMarketError(Action action)
  {
    var error = ExpectException<InvalidOperationException>(action);
    Require(error.Message.Contains("PAIRS", StringComparison.OrdinalIgnoreCase)
      && error.Message.Contains("market", StringComparison.OrdinalIgnoreCase));
    return error;
  }
  private static void Require(bool condition, string message = "Assertion failed.") { if (!condition) throw new InvalidOperationException(message); }
  private static void Check(string name, Action test) { test(); _passed++; Console.WriteLine("PASS " + name); }
}
