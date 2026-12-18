# PTMagic 2.10 development handoff

[Current stage, test results and next step](https://github.com/HojouFotytu/PTM_2.10_Roadmaps_Handoffs/blob/main/handoffs/2026-12-17-ptm210-development.md)

**18 December 2026 KST** · Core, Analyzer, Monitor and regression tests. Leave strategies, presets, deployment scripts and running bots unchanged.

## Stage 12 · Find earlier strict events after an upgrade

An existing full comparison can still lack a high or low. Resume from the earliest checked window, preserve observed events, and stop at unexplained holes. Verified listing dates distinguish assets without a possible return. Review `Metric history H1/Breadth` and `M15/Breadth` on the first raid. Check recovered ages or the first blocking symbol. The 216h repository settings cover the 24h comparison and the extra 24h search without additional requests. The live cache may differ. The shared request limits are unchanged.

## Stage 11 · Automatic metric history recovery

Rebuild uncapped breadth extremes, acceleration, consecutive changes and volume extremes from exact closed candles. Preserve observed levels by settings and retry gaps across restarts. Ranked trends still require observations. See [recovery and shared Binance limits](../ARCHITECTURE.md). Verify cold versus continuous readings, backfill logs and raid timing on both instances before deployment. No new feeds or settings.

## Previous PTMagic 2.10.0 deployment candidate

Build Core, PTMagic and Monitor together from [ae8b209c](https://github.com/HojouFotytu/PTMagic/commit/ae8b209cf11e1ebf2c972a59631512bf2b947f2b) using the [Release build instructions](../README.md). The application source matches [tested revision 66975c09](https://github.com/HojouFotytu/PTMagic/commit/66975c09b15a976a5229e7342d6b9cdf111faa6f). Only development notes and offline analysis tools have changed between that run and the previous candidate.

Preserve each instance’s settings and caches. Stagger restarts and confirm both Core processes share the [Binance quota directory](../ARCHITECTURE.md). Verify the source revision in each Core log and the build number in both Monitors. Check `BINANCE USAGE`, delivery status and candle freshness. The existing 3m raid interval with a 5m source retains independent scheduling. No new Binance feeds are enabled.

## Development through stage 10 assessment

[Run 58](https://github.com/HojouFotytu/PTMagic/actions/runs/49984695949) built the solution without warnings or errors and passed 418 offline groups. No deployment or live testing. The two-process simulation admitted 80 of 120 large funding requests in five minutes. Both processes must share a local state directory. Check combined IP usage and candle timing on both instances before rollout.

1. [Binance request accounting](https://github.com/HojouFotytu/PTMagic/commit/382148c58409e0242b8a048809af1f96f3bf8456)
2. [Funding quota by page size](https://github.com/HojouFotytu/PTMagic/commit/13ff95fa08f2074a1c2e3dd276ee735880c71de7)
3. [Local cross-process Binance coordination](https://github.com/HojouFotytu/PTMagic/commit/75a0bbcf22aae3a4504ad4e736915fb6cfd14f11)
4. [UTC candle scheduling and latency](https://github.com/HojouFotytu/PTMagic/commit/9d98ca5a395ce44dca633ed5a24c9f5936b38401)
5. [Nested trigger voting](https://github.com/HojouFotytu/PTMagic/commit/935c8fdfb098afc69b24570fe9fe4876d89c93ac)
6. [Trade-count expansion and average trade-size change](https://github.com/HojouFotytu/PTMagic/commit/30b881e8bd8700d1f9dacd521cb20733f7eaa461)
7. [Breadth acceleration and consecutive changes](https://github.com/HojouFotytu/PTMagic/commit/acd63e1bf4dc37cf4d15355bfb7c8741d5a3ecfa)
8. [Track volume extremes at completed trend boundaries](https://github.com/HojouFotytu/PTMagic/commit/66975c09b15a976a5229e7342d6b9cdf111faa6f)
9. [Compare 5m and 3m on matched one-minute history](../replay/README.md)
10. [Binance feed value and shared-IP budget](../binance/README.md)

**Stage 10 assessment complete.** Keep new feeds off. The sample showed staggered refreshes and no usable IP weight headers. Under coincident warm refreshes and a maximum data-sync run, 602 weight units remain for both PT bots and other traffic at the 80% target. Verify peak usage and test incremental value on matched historical data before implementing any collector. Keep the 5m baseline and D-053 exclusions. Commit each stage and update the rolling handoff above.

## Original plan and acceptance criteria

Priority comes first. Within a priority, easier work goes first unless there is a dependency. Effort includes regression tests. Small means one focused change, medium spans a few components, and large involves coordination or persistent state.

| Rank | Priority | Work | Effort | Added Binance traffic |
|---|---|---|---|---|
| 1 | P0 | Measure both instances and reproduce quota failures offline | Small | None |
| 2 | P0 | Correct funding quotas by requested page size | Medium | None |
| 3 | P0 | Coordinate request reservations and cooldowns across both PTM processes | Large | None |
| 4 | P1 | Align existing 5m acquisition with candle closes | Medium | Same intended count, different peak |
| 5 | P1 | Add nested vote operators to Globals, SMS and OffTriggers | Medium | None |
| 6 | P2 | Add trade-count expansion and average trade-size change | Small–medium | None at existing retention |
| 7 | P2 | Add acceleration and consecutive strengthening or weakening | Medium | None from stored observations |
| 8 | P2 | Generalize extreme age and distance to other metrics | Medium–large | None from local history |
| 9 | P3 | Compare synchronized 5m and 3m on identical historical periods | Small offline, after 4 | None offline, higher at 3m live |
| 10 | Hold | Premium-index history, open interest and positioning | Large | New acquisition required |

**Parallel work.** Voting and the two trade metrics can proceed independently of the request limiter. The first timing improvement should use 5m. Test request peaks before enabling synchronized acquisition on a shared IP.

## 1–3 · Protect the shared Binance IP

**Why this comes first.** In November, 519 symbols across open interest and account ratios required 1,038 requests per five minutes for complete coverage. Even 90% needed 936. The previous collector reached its conservative allowance of 800 and left a different set of symbols missing on each cycle. [Decision D-053](https://github.com/HojouFotytu/PTM_2.10_Roadmaps_Handoffs/blob/6cd7af75ee68542b2b8ed1f9c5eb1284b370a7e3/DECISIONS.md#L562) removed both families. December 7 diagnostics separately recorded Binance `-1003` errors on both ProfitTrailer bots sharing an IP. The available evidence does not isolate PTMagic’s share of those incidents.

**A current discrepancy.** [Funding collection](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/FuturesFundingDataService.cs#L37) requests 1,000 rows for both bulk and per-symbol pages. The [client](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/BinanceFuturesFundingClient.cs#L34) sends that limit. The [scheduler](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/BinanceFundingAcquisitionScheduler.cs#L44) estimates delay using a URL without it, and the [limiter](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/BinanceRateLimiter.cs#L117) applies a single 500-request allowance with an 80% ceiling inside each process. The discrepancy matters when funding is enabled, especially during backfill or fallback. It does not establish the cause of the December errors.

| USDⓈ-M funding request | [Binance limit per IP over five minutes](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data) | PTM ceiling at 80% before other usage |
|---|---:|---:|
| `fundingRate` with limit ≤ 200, shared with `fundingInfo` | 500 | 400 combined |
| `fundingRate` with limit > 200, including 1,000 | 100 | 80 combined |

1. **Measure at dispatch.** Extend [the HTTP transport](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/BaseAnalyzer.cs#L235) with a summary per instance and raid. Record endpoint, page-size tier, attempts including retries, estimated weight, peak observed `X-MBX-USED-WEIGHT-1M`, wait time, cooldowns, missing observations and close-to-decision time. Sum local attempts across PTM processes. Take the maximum of the IP headers per window, since both see the same counter. Include ProfitTrailer traffic in the headroom assessment.
2. **Use the same request description for preview and dispatch.** Apply the correct quota when scheduling, reserve once per actual attempt, and keep bulk collection first. Test omitted limit, 200, 201, 1,000, `fundingInfo`, mixed requests and rolling expiry. With no external use, verify the 401st small and 81st large request wait in their respective tests. Avoid assuming both quotas are additive. Shrinking all pages can multiply fallback calls when many symbols settle at one timestamp.
3. **Share reservations.** Coordinate both PTM processes on the same host through an atomic local store keyed by outbound IP group, service and quota. Retain active windows and cooldowns across restarts. Reconcile in-flight work with [Binance IP usage](https://developers.binance.com/en/docs/products/derivatives-trading-usds-futures/general-info) and the limits from existing exchange metadata. Leave room for PT and other clients that cannot participate in PTM’s reservations. When shared state is inaccessible, defer optional work and report it. Never grant a fresh full allowance to each instance. Keep rate management internal to PTM so users do not have to tune per-raid request budgets.

**Acceptance.** Use a simulated clock and HTTP responses for simultaneous cold starts, warm raids, gap repair, restarts, slow or missing headers, late responses, retries and a third client consuming capacity. Respect `Retry-After` when supplied, pause on 429 and do not retry a banned 418 request. Expired work remains unavailable. Confirm combined peaks and coverage during ordinary operation before expanding deployment. Never load-test Binance to discover its limit.

## 4 · Shorten the time from close to decision

Earlier observations put 5m delivery roughly **36–156 seconds after close**, with about 30 seconds of processing. The spread suggests up to two minutes of scheduling delay worth investigating. Measure the actual improvement on both instances.

- Replace the process-relative [recurring timer](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/Main/PTMagic.cs#L884) for matching 5m settings with the next UTC candle boundary plus a measured allowance for publication. Stagger the two instances within that window. Recalculate from UTC after each cycle. Preserve immediate startup, configuration reloads, non-overlap and independent raid intervals when the source and schedule differ.
- Preserve the [single observation time](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/BinanceFuturesAnalyticsRuntime.cs#L228) for the whole batch. Keep the intended close separate from the observation time. Passing the prior candle’s final millisecond as the observation time can select the candle before it. Skip missed slots without catch-up bursts or new polling.
- Compare median and 95th percentile close-to-start, close-to-decision and close-to-PT acknowledgement for changed configurations. Record unchanged decisions separately. Require lower delay with no extra requests for the same closes, no quota regression, no extra missing closes and no forming candle inputs and no stale readings labeled current. Test a slow raid crossing a boundary, a restart and a 3m/5m switch.

## 5 · Make voting expressions easier to review

Proposed syntax for a two-of-three condition is `AtLeast(2, A, B, C)`. It replaces `(A && B) || (A && C) || (B && C)`. Support nesting, for example `AtLeast(2, A, B, AtMost(1, C, D, E))`, plus `Exactly`. An earlier expression audit reduced the text from 52,868 to 25,560 characters, a 51.7% reduction. The goal is to make rules easier to review and edit.

Extend the [three-valued evaluator](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/ThreeValuedTriggerLogic.cs#L50), [validator](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/Helper/TriggerConfigurationValidator.cs#L112) and [OffTrigger runtime](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/Main/PTMagic.cs#L2164) together. OffTriggers currently accept only AND/OR. Map unique tags for timed, volume and metric results. Preserve existing expressions, held-position logic and Monitor round-tripping. Reject malformed counts, missing tags and unsupported calls.

**Truth rule.** The possible true count runs from confirmed true through confirmed true plus unavailable. Return true if every possible count satisfies the operator, false if none does, otherwise unavailable. For two-of-three, true/true/unknown passes, true/false/unknown stays unavailable and false/false/unknown fails. Only a confirmed true result can activate a rule or deactivate an active SMS through an OffTrigger.

The proposed rule passed an independent offline enumeration of 6,012 cases with one to five inputs and thresholds from zero to the input count. All 27 two-of-three cases matched the expanded expression. Repeat these in PTM and add nested expressions, invalid syntax and active-SMS recovery cases.

## 6–8 · Use existing observations first

These are candidate definitions for review. Each should answer a distinct question before entering the registry. Confirm that enabling it leaves the outgoing request sequence unchanged for the same cache and retention.

| Candidate | Proposed first implementation | Critical check |
|---|---|---|
| Trade-count expansion | Divide the completed period’s total trades by the mean across the configured prior complete periods. Reuse the volume-expansion lookback. | Verified zero trades may produce zero expansion. Missing bars or a zero baseline are unavailable. |
| Average trade-size change | For each period divide total quote volume by total trades. Compare with the preceding comparable period as a percentage change. | Sum before dividing. Zero trades make size undefined. Avoid inferring trader identity. |
| Acceleration | For three comparable values use `(current − prior) − (prior − earlier)`. Follow the source metric’s time spacing. | A positive value may mean a decline is slowing. Keep direction separate. |
| Persistence | Count consecutive strictly positive or negative changes. A tie ends a run. | A missing observation breaks continuity. Repeated reads of one timestamp add nothing. |
| Extreme age and distance | Store strict high and low event times and levels. Report elapsed minutes and distance from each event level in source units. | A rolling breadth series can update each candle. Completed H4 volume concentration contributes once per four-hour period. |

The [kline mapper](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/BinanceKlineClient.cs#L173) and [disk cache](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/MarketDataWarmStartCache.cs#L199) already retain trade count and quote volume. Start with per-symbol SMS values and a Global median of eligible per-symbol values. Report valid and eligible counts. Compare incremental information against existing volume expansion and taker flow.

Build on [Delta](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/MarketTrendDeltaEngine.cs#L42) and [breadth history](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/Core/MarketAnalyzer/MarketData/BreadthExtremeHistory.cs#L1). Preserve population comparability and keep each interval and trend separate. Ties leave event clocks running. Resume compatible history on restart and invalidate interrupted comparisons. Keep `BreadthExtremeDirection`, `BreadthExtremeAgeMinutes`, `BreadthLowAgeMinutes` and `BreadthHighAgeMinutes` compatible. Update history requirements, metric scope, trigger validation, Monitor units, unavailable reasons and tests together. A longer history requirement warrants a new cold-start cost calculation.

## 9–10 · Decide what can wait

**Compare 3m only after measuring synchronized 5m.** Replay the same dates and eligible symbols from a common finer-resolution source. Match comparable trend durations and flag incompatible ones. Keep only the selected live cache active. Compare detection delay, missed transitions, false switches, data coverage and peak weight.

| Illustrative kline workload per symbol per instance | 5m | 3m |
|---|---:|---:|
| Warm refreshes per hour at one per close | 12 | 20 |
| Cold candles at an example 96 hours including two extra slots | 1,154 | 1,922 |
| Cold page sizes | 1,000 + 154 | 1,000 + 922 |
| [Cold request weight](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data) | 7 | 10 |

The same two cold requests can cost different amounts. Moving to 3m also adds about 67% more warm refresh opportunities. These figures exclude metadata, ticker, funding, retries, gaps and PT. Mixed 3m and 5m schedules coincide every 15 minutes.

**Defer new feeds.** Premium-index candles would add separate symbol requests. Keep open interest and trader positioning removed under D-053. Reconsider a new feed only after demonstrating information missing from existing metrics and budgeting combined cold, warm and recovery demand for the actual population. Preserve coverage requirements.

## Original baseline

- Work on [HojouFotytu/PTMagic · phase1/market-data-foundation](https://github.com/HojouFotytu/PTMagic/tree/phase1/market-data-foundation), reviewed at [`1df6173`](https://github.com/HojouFotytu/PTMagic/commit/1df6173165097e261dcd91adcfa8abb6a0a39aef). [Run 49](https://github.com/HojouFotytu/PTMagic/actions/runs/49743763819/job/153238359235) built the .NET 10 solution with zero errors or warnings and passed 381 offline groups. The registry has 94 names, including derived variants (71 Global-capable and 23 asset-only). Server binaries and live behavior remain unverified.
- Verify the deployed Core and Monitor identities before comparing timings. A December 16 Windows Monitor build failed while the running Monitor held `Core.dll`. The [December 16 changelog](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/CHANGELOG-2.10.md#L7) records a warning-only watchdog. Preserve the last acknowledged configuration during a stall and test actual incomplete analysis separately.
- Start with `Tests/Phase2AdaptiveAcquisition` and `Tests/Phase2Funding`. For later changes use the [existing workflow](https://github.com/HojouFotytu/PTMagic/blob/1df6173165097e261dcd91adcfa8abb6a0a39aef/.github/workflows/metric-warning-regression.yml#L1), including cache, OHLCV, trigger logic, configuration lifecycle and Monitor round-trip tests. Record the exact commit, test results, request counts, coverage and latency for each change. Update the PTM development notes with the verified results.
