# PTMagic 2.10 architecture

[PTMagic](../PTMagic/Program.cs) starts the Analyzer. [Core](../Core/Main/PTMagic.cs) owns the analysis cycle, called a raid. [Monitor](../Monitor/Program.cs) runs separately and uses the same instance directory to show results and edit settings.

## How a raid works

1. **Collect.** The [market data service](../Core/MarketAnalyzer/MarketData/MarketDataService.cs) reuses cached candles and fills gaps. The [Binance analytics runtime](../Core/MarketAnalyzer/MarketData/BinanceFuturesAnalyticsRuntime.cs) fixes a common observation time so a slow refresh cannot compare symbols from different closes.
2. **Measure.** Each MarketTrend selects [eligible markets](../Core/MarketAnalyzer/MarketData/MarketTrendPopulationSelector.cs). [Delta](../Core/MarketAnalyzer/MarketData/MarketTrendDeltaEngine.cs) compares the same population one trend period apart. A change in membership alone should never look like a change in market direction.
3. **Select.** Core evaluates ordinary Globals in configuration order and takes the first confirmed match. Single Market Settings (SMS) apply per-symbol overrides. [Trigger logic](../Core/MarketAnalyzer/MarketData/ThreeValuedTriggerLogic.cs) preserves unavailable inputs. An unavailable OffTrigger result leaves an active SMS in place.
4. **Deliver.** Core sends the compiled PAIRS, DCA and INDICATORS together. The [delivery coordinator](../Core/ProfitTrailer/ConfigurationDelivery.cs) tracks the selected configuration separately from the last one ProfitTrailer acknowledged. Partial failure leaves delivery pending so Core can retry. TestMode keeps a separate preview.

## Shared presets

Each PTMagic instance can share properties across its Globals. In Monitor, open **Preset Files** to create or edit `_presets/TEMPLATE/PAIRS.properties`, `DCA.properties` and `INDICATORS.properties`. You can use just one file. The starter trio contains commented examples. Keep the folder name uppercase on Linux. File names are matched case-insensitively.

In **Analyzer Settings**, turn on **Use Template** to enable sharing across the instance. The equivalent JSON field is `AnalyzerSettings.UseTemplate`, beside `MarketAnalyzer`. Omission defaults to false. In any Global, including DEFAULT and FAILSAFE, select **Inherit from Analyzer**, **On** or **Off**. The JSON equivalents are an omitted field, `"UseTemplate": true` or `"UseTemplate": false` on the Global. The name TEMPLATE is reserved and cannot enter trigger selection.

**Example.** Move `MAX_TRADING_PAIRS = 12` into the shared PAIRS file and remove that line from participating presets. Keep `MAX_TRADING_PAIRS = 8` in a preset that needs its own value. The next edit to the shared line affects only the Globals that inherit it. Monitor lists inherited keys, preset overrides and Analyzer adjustments under each participating Global.

1. Core uses the selected Global's flag. Each group still takes its own configured file, or DEFAULT's file when the Global omits `File`. Borrowing a file never imports DEFAULT's flag or inline overrides.
2. [PresetTemplate](../Core/ProfitTrailer/PresetTemplate.cs) merges shared lines in memory before [SettingsHandler](../Core/ProfitTrailer/SettingsHandler.cs) applies the Global's inline values and offsets. Keys are matched exactly, ignoring case and surrounding spaces. The selected file takes precedence. Preserve one assignment per key per source, one per line. Additional equals signs in formulas are preserved. Only shared keys absent from the selected file are inherited.
3. The active Global's merged PAIRS supplies the analysis market and enabled pair filters. Core uses one shared snapshot across that raid, including Global switches and provisional delivery. Held-market defense, SMS and FAILSAFE retain their usual ordering and protections. The source presets stay unchanged.
4. A shared edit requests analysis when idle. During a raid the next run picks it up. Normal payload comparison, TestMode and acknowledgement rules apply. There is no need to switch Globals or restart.

An enabled template needs at least one recognized file. A malformed line, duplicate active key within a merged source, ambiguous file name or unreadable source prevents compilation. The last acknowledged delivery stays in effect. If a previously used shared file disappears during operation, restore the file. To intentionally clear a group, leave a comment in it. Keep a valid `MARKET` in the effective PAIRS of every Global, including those that opt out.

## Trigger voting

Globals and SMS use `TriggerConnection`. Persistent SMS use `OffTriggerConnection` with their own time, volume and metric tags. Keep `AND` or `OR` for untagged lists. For expressions, give every input a unique tag within its list. For example, `AtLeast(2, A, B, AtMost(1, C, D, E)) && !F` counts the nested vote as one input.

Use `AtLeast`, `AtMost` or `Exactly` with an integer from zero through the number of inputs. Each argument counts once, including repeated tags. The vote must hold for every possible count from confirmed true through confirmed true plus unavailable. If only some counts qualify, the result is unavailable. Two true and one missing pass a two-of-three vote but leave an exactly-two vote unresolved. Only a confirmed true activates a rule or removes an active SMS via its OffTriggers.

## Failure cases to preserve

- **Metric history.** [ClosedMetricReplay](../Core/MarketAnalyzer/MarketData/ClosedMetricReplay.cs) reconstructs uncapped breadth and volume comparisons from closed candles for the current market group. Keep `_data/BreadthHistory` and `_data/NormalizedOhlcvCache` across upgrades. A full baseline can lack a strict event. Replay scans older cached windows until both sides are found or a source is missing. The next successful warm refresh can fetch missing ranges for the baseline and up to one additional lookback when retention is short. It uses the same limiter, up to eight 499-candle pages and a five-second cancellation budget per instance per raid. Historical ticker rankings cannot be inferred.
- **Shared IP.** The [Binance limiter](../Core/MarketAnalyzer/BinanceRateLimiter.cs) shares requests and cooldowns by Binance host under the OS user's local application data in `PTMagic/BinanceLimits`. For different users on one machine, set `PTMAGIC_BINANCE_STATE_DIR` to the same writable absolute local directory. Do not delete active state. Separate machines and non-PTM clients do not participate. Monitor combined IP use during startup and gap repair.
- **Incomplete analysis.** A completed raid can select a configured `FAILSAFE` and suppress SMS. Without it, Core uses the best available evidence. The watchdog only warns when analysis stalls. It cannot replace an acknowledged setting.
- **Monitor disagrees with Core.** Check `PTMagicBasePath` and the last delivery result. [Decision history](../Core/Helper/DecisionHistory.cs) records what Core evaluated. A selected Global alone does not prove delivery.

## Adding a metric

Define its [scope](../Core/MarketAnalyzer/MarketData/MarketTrendMetrics.cs) and [history requirements](../Core/MarketAnalyzer/MarketData/MarketTrendHistoryRequirements.cs). Wire the calculation into the [analytics engine](../Core/MarketAnalyzer/MarketData/MarketTrendAnalyticsEngine.cs) using cached observations where possible. Cover missing data, source intervals, trigger validation and Monitor display in the [relevant tests](README.md).
