# PTMagic 3.0 architecture

[PTMagic](../PTMagic/Program.cs) starts the Analyzer. [Core](../Core/Main/PTMagic.cs) owns the analysis cycle, called a raid. [Monitor](../Monitor/Program.cs) runs separately and uses the same instance directory to show results and edit settings.

## How a raid works

1. **Collect.** The [market data service](../Core/MarketAnalyzer/MarketData/MarketDataService.cs) reuses cached candles and fills gaps. The [Binance analytics runtime](../Core/MarketAnalyzer/MarketData/BinanceFuturesAnalyticsRuntime.cs) fixes a common observation time so a slow refresh cannot compare symbols from different closes.
2. **Measure.** Each MarketTrend selects [eligible markets](../Core/MarketAnalyzer/MarketData/MarketTrendPopulationSelector.cs). [Delta](../Core/MarketAnalyzer/MarketData/MarketTrendDeltaEngine.cs) compares the same population at two observation times. Each Delta trigger can choose the time between them. A change in membership alone should never look like a change in market direction.
3. **Select.** Core evaluates ordinary Globals in configuration order and takes the first confirmed match. Single Market Settings (SMS) apply per-symbol overrides. [Trigger logic](../Core/MarketAnalyzer/MarketData/ThreeValuedTriggerLogic.cs) preserves unavailable inputs. An unavailable OffTrigger result leaves an active SMS in place.
4. **Deliver.** Core sends the compiled PAIRS, DCA and INDICATORS together. The [delivery coordinator](../Core/ProfitTrailer/ConfigurationDelivery.cs) tracks the selected configuration separately from the last one ProfitTrailer acknowledged. Partial failure leaves delivery pending so Core can retry. TestMode keeps a separate preview.

## Monitor runtime summary

[Core](../Core/Helper/RuntimeSummaryFile.cs) writes each successful or failed raid summary to a file in the same directory and atomically replaces `_data/LastRuntimeSummary.json`. Readers may finish reading an earlier version while Core publishes the next one.

Each raid records `Version`, `BuildNumber` and `SourceRevision` from the running Core, including when a failed raid retains earlier market data. The [Monitor version tooltip](../Monitor/Pages/_BotVersion.cshtml) pairs the reported Core build with the commit timestamp from Monitor’s own loaded assembly. A different build or source revision raises a warning. Older summaries without `BuildNumber` leave the Core build unavailable. The ticker refreshes this information with the same snapshot as the other widgets.

[Monitor](../Monitor/_Internal/RuntimeSummaryReader.cs) checks the path, last write time and byte length before opening the file. Each new version is read as a stream. The shared snapshot skips `GlobalSettingSummary` and keeps the latest valid raid for the dashboard, ticker and live chart. Requests share the market and strategy collections as read-only data. Page-specific defaults belong on the request copy. Before the first complete raid, dependent pages keep the existing waiting notice and independent pages remain available.

Only an authenticated **Status & Summary** request reads the switch history. The log and charts use the same file version as the displayed raid. A concurrent replacement triggers a retry. If history is still unavailable, that page shows a short retry notice. The history is released with the request. The log still uses `MaxSettingsLogEntries` for display, and both charts use all relevant switches without changing saved durations.

## Delta lookback

In **Analyzer Settings**, choose **Delta** on a Global trigger, SMS trigger or SMS OffTrigger. Enter **Delta lookback (min)** or leave it blank for one trend duration. The optional JSON property is `DeltaLookbackMinutes`. Held-market defense rules use the same Global trigger syntax.

For example, enable `MedianPriceTrend` on a 30-minute MarketTrend named `M30`. This Global trigger matches when the median 30-minute return is lower than it was 15 minutes ago.

```json
{
  "Tag": "M30Falling",
  "MarketTrendName": "M30",
  "Metric": "MedianPriceTrend",
  "MarketTrendRelation": "Delta",
  "DeltaLookbackMinutes": 15,
  "MaxChange": 0
}
```

At a 10:30 close, PTMagic compares the 10:00–10:30 reading with 09:45–10:15. Add more triggers with different tags to compare that same reading over 30 or 60 minutes in one expression. The Analyzer calculates each requested combination once per raid and shares it across settings. For this example the 60-minute comparison needs 90 minutes of price history plus the starting close.

- Use positive whole minutes. For candle-based metrics choose a multiple of the selected 3- or 5-minute candle interval. Settled funding accepts whole minutes independently. Age, volume-only and elapsed-time triggers do not accept the field. Metrics based on recorded breadth or volume events still exclude Delta.
- A completed-period reading such as 30-minute taker flow can still refer to the same bar at 10:20 and 10:05. In that case Delta is unavailable. A rolling return can change between those times, including when measured in units of an unchanged ATR.
- Missing or stale data and repeated source observations give `UNAVAILABLE`. Equal values from distinct observations give zero. If the entire OffTrigger expression is unresolved, the persistent SMS stays active.
- Check any `StoreDataMaxHours` warning when extending a comparison. PTMagic checks candle retention against the longest comparison for each metric and requests enough funding history for all active comparisons. The live candle limit still controls indicator seeds.
- The Monitor shows the length alongside the change. The Global Settings Log uses the readings saved at selection. The raid log includes matched Global triggers, with individual SMS evaluations at debug level. Decision history records the effective length and source timestamps.

## Scaled changes, acceleration and live bounds

Upgrade Core and Monitor together on both instances before enabling these fields. An older Core can ignore a live bound or treat a new relation as the present reading. Replays of rules that use these features need a replay tool that implements the same timing, history and scope.

Global triggers, SMS activation, SMS OffTriggers and held-market defense use the same comparison engine. Enable the referenced metrics on their Exchange trends. A trigger can omit `DeltaLookbackMinutes` to use the trend duration. A PAIRS reference always specifies the length.

### DeltaScaled

```json
{
  "Tag": "M30DropLarge",
  "MarketTrendName": "M30",
  "Metric": "MedianPriceTrend",
  "MarketTrendRelation": "DeltaScaled",
  "DeltaLookbackMinutes": 15,
  "DeltaReferenceMinutes": 360,
  "MaxChange": -2
}
```

PTMagic divides the signed change by the median absolute change of the same metric over the same lookback. A change of +0.30 against a usual size of 0.12 gives +2.5x. The optional reference period defaults to 24 times the lookback. For this example the reference contains 15-minute changes ending in the six hours **before** the current move began. A change ending at the start of the move is excluded.

- Each source close contributes once. A rolling reading on 5-minute candles requires at least 65 of the 72 earlier changes in this example. A completed-period metric counts only new periods. Settled funding uses observed settlement spacing.
- History warms up from valid changes recorded during raids. PTMagic saves only requested scales under `_data/DeltaHistory`. Multiple reference lengths share a series. Restarts reuse compatible history, while a changed metric definition or population policy starts a new history. Each coin has its own series.
- Less than 90% coverage, a zero median, a stale or repeated observation, or an unreadable history makes the result unavailable. The current Delta still comes from the normal candle or funding calculation.

### DeltaAcceleration

```json
{
  "Tag": "BreadthLosingPace",
  "MarketTrendName": "M30",
  "Metric": "Breadth",
  "MarketTrendRelation": "DeltaAcceleration",
  "DeltaLookbackMinutes": 15,
  "DeltaLongLookbackMinutes": 60,
  "MaxChange": 0
}
```

For short length S and longer length L, acceleration is `Delta(S) − (Delta(L) − Delta(S)) × S / (L − S)`. Breadth moving from 40 to 58 to 61 gives 3 − 18 × 15 / 45 = −3 percentage points per 15 minutes. This measures the change in pace. The sign alone cannot tell whether breadth is rising or falling.

The longer length must exceed the short one. Three distinct observations are required. Volume distribution comparisons also need matching asset sets. Choose whole source intervals for rolling readings and whole trend periods for completed-period readings such as ATR and taker flow in derived relations, change placeholders and live comparisons. Recorded event metrics such as `BreadthAcceleration` and age metrics still allow only their current values.

### Live bounds

```json
{
  "Tag": "RiseAgainstATR",
  "MarketTrendName": "M15",
  "Metric": "PriceTrend",
  "MarketTrendRelation": "Delta",
  "DeltaLookbackMinutes": 15,
  "MinChangeFrom": { "MarketTrendName": "M15", "Metric": "ATRP", "Multiplier": 0.5 }
}
```

In this SMS example the coin's change must be at least half its ATR percentage. Each side accepts a number or a reading. The minimum is inclusive and the maximum exclusive. The bound defaults to `Absolute` and a multiplier of 1. It can also use any Delta relation with its own length fields and a finite positive, zero or negative multiplier.

An SMS uses the coin for asset metrics and the market for market-only metrics. For a metric available in both scopes, add `"Scope": "Market"` to the bound to compare with the market. Global and held rules use market readings only. The two trends can differ but must share a raid cutoff and compatible units. A missing reading makes that trigger unavailable. The remaining votes can still decide the expression.

Analyzer Settings checks relation names, enabled metrics, scopes, lengths and units. Status & Summary, active SMS details, debug logs and decision history retain comparison details including effective lengths, plain and usual changes, results and resolved live bounds. The analyzer calculates each requested trend and lookback once per raid, including requests used only by bounds or formulas.

## Settled funding lookback

On Binance Futures, open **Analyzer Settings → Market Trends** and set **Funding Lookback (minutes)**. Leave it blank or omit `FundingLookbackMinutes` to use `TrendMinutes`. Enter positive whole minutes. Only the trend duration needs to align with the candle interval. Enabling the field alone makes no funding requests.

For example, this trend measures price over two hours and looks back twelve hours for settled funding.

```json
{
  "Name": "H2",
  "TrendMinutes": 120,
  "FundingLookbackMinutes": 720,
  "Metrics": "PriceTrend,NegativeFundingBreadth,NegativeFundingPressure"
}
```

Each observation includes settlements strictly after the start of its lookback and through its own analysis time. Rate, median and breadth use the latest regular settlement per market. `FundingSum` totals all regular payments in that window. A verified window without a regular payment gives a zero sum and an unavailable latest rate. Incomplete history stays unavailable. Global readings require at least 90% of selected markets.

Pressure and comparisons against history need at least three regular settlements across twice the lookback, including one inside the current window. They use actual settlement intervals. Price, volume, ATR and projected funding keep their original trend duration. Delta spacing is independent of the settlement window.

| H2 with a 720-minute lookback | Current observation | With the default 120-minute Delta |
| --- | ---: | ---: |
| Rate, sum, median and breadth | 720 min | 840 min |
| Pressure and comparisons against history | 1,440 min | 1,560 min |

At 11:01 the default H2 comparison uses 09:01. If both readings use the same 09:00 settlement, Delta is unavailable. Market-wide readings use the oldest of the contributing latest settlement times. Monitor tooltips show the lookback and source age at analysis. The raid log and decision history record any override.

PTMagic shares the longest required funding history across enabled metrics. Shortening retention also trims the intervals marked as verified. Widening it later requires verification of missing history, including after restart. On upgrade the first refresh rechecks coverage from version 1 funding caches. Keep the cache files in place.

## Shared presets

Each PTMagic instance can share properties across its Globals. In Monitor, open **Preset Files** to create or edit `_presets/TEMPLATE/PAIRS.properties`, `DCA.properties` and `INDICATORS.properties`. You can use just one file. The starter trio contains commented examples. Keep the folder name uppercase on Linux. File names are matched case-insensitively.

In **Analyzer Settings**, turn on **Use Template** to enable sharing across the instance. The equivalent JSON field is `AnalyzerSettings.UseTemplate`, beside `MarketAnalyzer`. Omission defaults to false. In any Global, including DEFAULT and FAILSAFE, select **Inherit from Analyzer**, **On** or **Off**. The JSON equivalents are an omitted field, `"UseTemplate": true` or `"UseTemplate": false` on the Global. The name TEMPLATE is reserved and cannot enter trigger selection.

**Example.** Move `MAX_TRADING_PAIRS = 12` into the shared PAIRS file and remove that line from participating presets. Keep `MAX_TRADING_PAIRS = 8` in a preset that needs its own value. The next edit to the shared line affects only the Globals that inherit it. Monitor lists inherited keys, preset overrides and Analyzer adjustments under each participating Global.

1. Core uses the selected Global's flag. Each group still takes its own configured file, or DEFAULT's file when the Global omits `File`. Borrowing a file never imports DEFAULT's flag or inline overrides.
2. [PresetTemplate](../Core/ProfitTrailer/PresetTemplate.cs) merges shared lines in memory before [SettingsHandler](../Core/ProfitTrailer/SettingsHandler.cs) applies the Global's inline values and offsets. Keys are matched exactly, ignoring case and surrounding spaces. The selected file takes precedence. Preserve one assignment per key per source, one per line. Additional equals signs in formulas are preserved. Only shared keys absent from the selected file are inherited.
3. The active Global's merged PAIRS supplies the analysis market and enabled pair filters. Core uses one shared snapshot across that raid, including Global switches and provisional delivery. Held-market defense, SMS and FAILSAFE retain their usual ordering and protections. The source presets stay unchanged.
4. A shared edit requests analysis when idle. During a raid the next run picks it up. Normal payload comparison, TestMode and acknowledgement rules apply. There is no need to switch Globals or restart.

An enabled template needs at least one recognized file. A malformed line, duplicate active key within a merged source, ambiguous file name or unreadable source prevents compilation. The last acknowledged delivery stays in effect. If a previously used shared file disappears during operation, restore the file. To intentionally clear a group, leave a comment in it. Keep a valid `MARKET` in the effective PAIRS of every Global, including those that opt out.

## Metric values in PAIRS formulas

To pass a reading to ProfitTrailer, enable the metric in the Exchange MarketTrend's `Metrics` list. Choose an unused PAIRS formula and enter the reference as its entire value in the Global's `PairsProperties`. In Monitor use a direct value. For example, with a trend named `M5` and `MedianATRP` enabled, a Global can use the following two assignments.

```json
"PairsProperties": {
  "File": "PAIRS.properties",
  "DEFAULT_AA_FORMULA": "{M5.MedianATRP}",
  "DEFAULT_AB_FORMULA": "{M5.MedianATRP.Available}"
}
```

Keep the Global's existing `File` selection. The selected PAIRS preset or inherited TEMPLATE must define each target exactly once before the SMS section, for example `DEFAULT_AA_FORMULA = 0`. A missing or duplicate target stops delivery. Leave the references in the Analyzer. The preset files stay unchanged.

For a reading of 0.35655256%, the first formula receives `0.35655256` and the optional second formula receives `1`. PT can use `(FAA)>0.0 && (SZ)>=1.5*(FAA)` when SZ is the asset ATR percentage. The comparison and multiplier belong in PT. PTMagic supplies the current value in the metric's original units, with no percent sign or rounding to a lookup band.

- A Global reads the market. An SMS can also read its matched asset. For example, `"DEFAULT_AC_FORMULA": "{M5.ATRP}"` in an SMS writes `BTC_AC_FORMULA` for BTCUSDT. For metrics with both scopes, such as PriceTrend, an SMS uses the asset. Normal SMS precedence and expiry apply.
- Missing, invalid, stale and nonfinite observations give `0` for both the value and its optional `.Available` flag. A valid zero gives `0` and `1`. Negative readings keep their sign. The median ATR entry reference requires a positive MedianATRP. Guard the PT condition with the flag whenever zero could otherwise qualify.
- Trend and metric names are case-insensitive. Core and Monitor validate scope and enabled metrics. Use one whole reference per PAIRS formula. Expressions containing references, offset targets, DCA, INDICATORS and the active held-defense formula are unsupported.
- Core uses each instance's own analysis and resolves values on every completed raid before comparing the payload with the last acknowledgement. A changed number can trigger delivery under the same Global. An unchanged payload follows normal delivery rules. A stalled raid or failed transfer can leave earlier numbers in PT. Check delivery status separately from metric availability.

A change reference schedules its own calculation, even without a matching trigger. For example, these PAIRS values use the same readings as triggers in that raid.

| Entire formula value | Number sent |
|---|---|
| `{M30.MedianPriceTrend.Delta.15}` | Signed 15-minute change |
| `{M30.MedianPriceTrend.DeltaScaled.15}` | Multiple of the usual change over the default reference |
| `{M30.MedianPriceTrend.DeltaScaled.15.720}` | Multiple using a 720-minute reference |
| `{M30.MedianPriceTrend.DeltaAcceleration.15.60}` | 15-minute change less the pace of the preceding 45 minutes |
| `{M30.MedianPriceTrend.DeltaAcceleration.15.60.Available}` | 1 for a valid result, including zero, and 0 for unavailable |

Append `.Available` inside the braces for any of these forms. Use separate formula letters for the number and flag. A change in MedianATRP can be negative or zero even though a current MedianATRP reference must be positive.

Upgrade Core and Monitor before adding references. Older builds cannot substitute these values.

## PAIRS delivery history

When `Application.DecisionHistoryEnabled` is on, Core saves the final Global and SMS metric assignments for every prepared configuration, including PAIRS-only readings and unchanged configurations. No extra formulas or triggers are required. An optional `Application.DecisionHistorySide` of `LONG` or `SHORT` labels this history. Otherwise a final Long or Short label in the instance name supplies a hint, or Core reports `Unknown`. Check `SideSource` before using this label. It cannot set or verify PT's trading mode.

### Reading the record

Preserve the entire optional `PairsMetrics` object (version 1) inside the existing schema 2 DecisionHistory record. A missing object means this record has no PAIRS evidence. A present object with empty bindings means no qualifying metric assignment survived for that payload, subject to the truncation flags. Read the enclosing `RaidId`, `AnalysisAsOfUtc`, `SourceRevision`, `ConfigurationHash`, `DesiredGlobalSetting`, `DesiredPayloadHash`, `ConfirmedPayloadHash`, `DeliveryStatus` and `TestMode` alongside it. Indexes start at zero and belong to one raid.

| Field | Interpretation |
|---|---|
| `Bindings` | Final property assignments. Follow `Observation` into `Observations`. `Property` is the Analyzer key. `Key` is the emitted PT key. `Symbol` and `Sms` identify the winning SMS. `Reference` keeps the requested formula and `Emitted` keeps its numeric string. A subsequent literal override removes the metric binding. |
| `Observations` | Metric, scope symbol, relation, effective intervals, raw `Value`, `Available`, `Status` and failure `Reason`. Number and availability bindings can share one observation. `Current`, `Previous` and `LongPrevious` point into `Samples` when available. |
| `Samples` | The underlying level, analysis cutoff and actual source timestamp. For BTC-relative strength, follow `Asset`, `Benchmark` and any `Conversion` into `Returns`. |
| `Returns` | Instrument, current and reference close prices and times, percentage return, stale flag and missing-data reason. `LastSeenUtc` cannot substitute for a missing close. Each shared BTC or conversion return is stored once. |
| `Delivery` | `TargetCount`, bounded `Attempts` and the all-target confirmation time `AppliedAtUtc`. Match by raid, desired payload hash, `DestinationHash` and one-based target slot in configured order. Attempt zero means skipped. An HTTP 304 is `NotModified`. A local `Unchanged` decision makes no request and retains the prior confirmation time. |
| `Pending` | A transfer remains unconfirmed. Consult each attempt's status, HTTP code and UTC time for partial success and retries. A timeout leaves receipt uncertain. A preview sends nothing. |

For example, these two rows from the binding and observation tables show a valid zero for an asset. The sample table is omitted here.

```json
{
  "Bindings": [
    { "Symbol": "ETHUSDT", "Sms": "Example", "Property": "DEFAULT_AA_FORMULA", "Key": "ETH_AA_FORMULA", "Reference": "{M5.RelativeStrengthBTC}", "Emitted": "0", "Observation": 0 }
  ],
  "Observations": [
    { "Trend": "M5", "Metric": "RelativeStrengthBTC", "Relation": "Absolute", "Symbol": "ETHUSDT", "Status": "Valid", "Available": true, "Value": 0, "Current": 0 }
  ]
}
```

An unavailable reading gives `Unavailable` with a reason and no raw value. A stale Global can produce `ForcedStale` without resolving a reading. Both emit `"0"`. A suppressed SMS has no outgoing assignment. Check `SmsSuppressed` and `SuppressionReason`. Identical payload hashes can span different validity states, so retain each raid separately.

For a five-minute BTC-relative reading, subtract the BTC return from the asset return on aligned completed closes. Its `Delta.5` subtracts the level at the analysis cutoff five minutes earlier. Repeated raids can share the same most recent close. A single change needs two distinct source observations.

Core retains up to 8,192 final bindings and 128 target attempts per raid. Oversized identifiers are omitted and reasons are limited to 512 characters. Check `PairsMetrics.Truncated` and `Delivery.Truncated` independently. These limits only affect history. No full property files or connection credentials are included. Acknowledgement confirms configuration delivery. Verifying an individual formula evaluation requires PT-side evidence for the same symbol, key and configuration generation.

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
