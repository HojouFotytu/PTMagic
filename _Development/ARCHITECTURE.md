# PTMagic 2.10 architecture

[PTMagic](../PTMagic/Program.cs) starts the Analyzer. [Core](../Core/Main/PTMagic.cs) owns the analysis cycle, called a raid. [Monitor](../Monitor/Program.cs) runs separately and uses the same instance directory to show results and edit settings.

## How a raid works

1. **Collect.** The [market data service](../Core/MarketAnalyzer/MarketData/MarketDataService.cs) reuses cached candles and fills gaps. The [Binance analytics runtime](../Core/MarketAnalyzer/MarketData/BinanceFuturesAnalyticsRuntime.cs) fixes a common observation time so a slow refresh cannot compare symbols from different closes.
2. **Measure.** Each MarketTrend selects [eligible markets](../Core/MarketAnalyzer/MarketData/MarketTrendPopulationSelector.cs). [Delta](../Core/MarketAnalyzer/MarketData/MarketTrendDeltaEngine.cs) compares the same population one trend period apart. A change in membership alone should never look like a change in market direction.
3. **Select.** Core evaluates ordinary Globals in configuration order and takes the first confirmed match. Single Market Settings (SMS) apply per-symbol overrides. [Trigger logic](../Core/MarketAnalyzer/MarketData/ThreeValuedTriggerLogic.cs) preserves unavailable inputs. An unavailable OffTrigger result leaves an active SMS in place.
4. **Deliver.** Core compiles PAIRS, DCA and INDICATORS. The [delivery coordinator](../Core/ProfitTrailer/ConfigurationDelivery.cs) tracks the selected configuration separately from the last one ProfitTrailer acknowledged. Partial failure leaves delivery pending so Core can retry. TestMode keeps a separate preview.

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
