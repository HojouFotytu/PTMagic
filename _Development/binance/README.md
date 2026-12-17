# Stage 10 · Binance feed and capacity review

**17 December 2026 KST · Keep new feeds off.** The current staggered workload looks feasible in normal operation. The combined IP peak remains unknown. No candidate has demonstrated enough additional decision value to justify enabling it now.

## What would change a decision?

| Feed | Information gained | Recommendation |
|---|---|---|
| Open interest (OI) | Rising prices with falling OI could be short covering. Falling prices with falling OI could be long liquidation. OI measures outstanding contracts and cannot identify who initiated a trade. | First candidate for offline study. Compare changes in contract quantity against existing flow, participation, volatility and funding for both continuation and reversal. Avoid treating changes in quote value alone as new exposure. |
| Premium-index candles | Short-lived dislocations between impact prices and the underlying index can occur between funding settlements. | Defer full-market collection. Test whether extreme premiums anticipate adverse moves after existing taker-flow and funding controls. |
| Global long/short account ratio | Counts accounts by side without measuring position sizes. A crowded side can persist. | Lowest priority for short holds. Retain the [D-053 removal](https://github.com/HojouFotytu/PTM_2.10_Roadmaps_Handoffs/blob/main/DECISIONS.md#d-053--remove-binance-futures-open-interest-and-longshort-positioning-metrics-from-ptmagic-210). |

In the LONG sample, 32 distinct five-minute closes produced one H12 median funding deviation and 32 M5 taker-imbalance dispersion values. SHORT showed the same pattern across 31 closes. This suggests room for faster derivatives information. It does not establish predictive value. The logs lack matched candidate observations. Test separate LONG and SHORT outcomes on held-out periods with identical eligible markets, availability times and fees. Check 5–60 minute continuation, adverse and favorable excursion, stop hits and net account impact. Require an improvement beyond existing inputs without sacrificing coverage.

## Observed workload

Archived 17 December logs, 12:38–15:11 KST. Both instances used 518 markets, 384 hours of retention, 5m candles and 3m raids. Refresh completion minutes were staggered. The new aligned 5m timer requires matching intervals.

| Instance | Raids | All 518 refreshed | Incremental market refreshes | Bulk funding pages |
|---|---:|---:|---:|---:|
| LONG | 52 | 31 | 16,741 | 52 |
| SHORT | 51 | 30 | 16,127 | 51 |

No full-history fetches, historical repairs, failed candle refreshes or visible rate-limit errors in the sample. These counts describe market refreshes, not HTTP attempts. Neither PTM log contained `BINANCE USAGE` readings. The ProfitTrailer test-mode logs did not report request weight. Earlier chart-data errors included Binance `-1003`. Neither their cause nor current peak capacity can be inferred from successful raids.

## One-minute request weight

Use the actual `exchangeInfo` limit. The [PTM limiter](../../Core/MarketAnalyzer/BinanceRateLimiter.cs) targets 80% of at most 2,400, or 1,920 here. The model reserves 518 small kline requests + 40 for the all-market ticker + 1 if metadata is due per full refresh. It also reserves 200 for one overlapping data-sync run (up to 40 pages of 1,000) on the same IP. Subtract both PT bots, retries and all other unmodeled traffic from the remaining columns. Negative means demand requires deferral to meet the target.

| Offered load before throttling | Weight incl. sync | Left to 1,920 | Left to 2,400 |
|---|---:|---:|---:|
| One full refresh in the minute, as sampled | 759 | 1,161 | 1,641 |
| One full refresh plus its own premium candles | 1,277 | 643 | 1,123 |
| Two full refreshes in one minute | 1,318 | 602 | 1,082 |
| Both plus one shared all-symbol mark/index snapshot | 1,328 | 592 | 1,072 |
| Both plus one shared premium candle pass | 1,836 | 84 | 564 |
| Both plus independent premium passes or one extra small candle page per market per instance | 2,354 | −434 | 46 |

The weight-10 snapshot provides a mark/index spread. It cannot recreate the [impact-price premium index](https://www.binance.com/en/support/faq/detail/360033525031). Shared passes require collecting once and distributing the result. The limiter shares reservations, not responses. Two different offsets within the same minute still share one quota.

**Cold start.** At 4,610 slots per market, four 1,000-row pages and one 610-row page cost 25 per market. Both empty stores need 25,900 weight for candles alone. With empty first-seen caches (100 daily bars each) and two ticker and metadata calls, the scenario reaches 28,054, at least 15 quota windows at 1,920 before external demand. Listing dates may shorten histories. Gaps, retries and other traffic can extend recovery. Preserve caches and stagger restarts. If PTM consumes its full target before other clients act, only 480 remains to the exchange limit, or 280 after a maximum sync run.

## Separate five-minute quotas

- **Settled funding.** The observed peak was four reported bulk pages in a rolling 300 seconds. PTM requests 1,000 rows per page and budgets 80 large pages against 100 per IP. Small pages and funding information have a separate documented tier. PTM conservatively combines tiers. A fallback to individual requests for 518 symbols must wait or report missing data.
- **Historical OI and account ratios.** Binance lists zero regular weight and 1,000 requests per five minutes per IP for each route. Preserve the earlier conservative combined 800 allowance without assuming independent pools. One shared family costs 518, leaving 282. One family fetched independently by both instances costs 1,036. Even 90% coverage requires 934. Both families with one collector also cost 1,036, or 2,072 with two collectors. The 518 estimate assumes one fetch per symbol per five-minute window, with no retries or extra pages. Two 3m raids can land in the same five-minute window. Deduplicate by source close and enforce rolling admission. The separate current OI endpoint costs one regular weight per symbol.
- **Prior failure.** A November 12 raid returned 399 OI and 401 ratio pages for 519 symbols with no request failures. Both fell short of 90%. The current code has no historical OI/ratio admission mechanism.

## Acceptance before enabling any feed

Verify both instances use the same writable limiter directory. Capture minute-level shared IP usage under ordinary operation, simultaneous closes, PT chart reloads, restarts and repairs. Use the maximum shared header per minute, never the sum. A sampled maximum may miss later requests. Verify the PT bots' own request bursts and account order counters separately. PTM cannot stop independent clients from spending the remaining budget. Check rate responses, limiter waits, freshness, coverage and delivery latency. Keep collection disabled until both incremental value and headroom are demonstrated.

[Binance market data and endpoint weights](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data) · [IP and account limits](https://developers.binance.com/docs/derivatives/usds-margined-futures/general-info)

## Offline reproduction

Run with Python 3 from this directory. For optional log analysis, use separate `LONG/` and `SHORT/` directories with non-overlapping PTM and PT log slices in the same time zone. Supply only independent weight excluding PTM and sync to `--external`. Never use an aggregate IP counter as that input.

```sh
python3 -B test_budget.py
python3 -B budget.py
python3 -B budget.py --logs /path/to/logs --markets 518 --hours 384 --interval 5
```
