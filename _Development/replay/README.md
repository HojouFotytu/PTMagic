# UTC close sampling comparison

Keep 5m as the baseline. In this sample, 3m improved agreement with one-minute observations but added 67% more modeled warm request weight. Of 158 net additional 15m detections, 139 were in episodes lasting under five minutes. A faster signal may be useful, but these results alone cannot establish a trading benefit.

## Method

The input covers 10,241 archived one-minute candles for 43 symbols from 16 December 2026 at 13:51 UTC through 17 December at 05:26 UTC. Symbols have different start and end times. The sample follows available data and does not represent the entire Futures universe.

For each symbol, split at gaps and trim both schedules to common 15-minute UTC boundaries after warm-up. At each minute compare the closing price to the close one horizon earlier. A positive return is one state and a flat or negative return is the other. A 3m or 5m candle closes at the same price as its last constituent minute. Only horizons divisible by both intervals are comparable.

An episode begins on a state change and ends at the next change. Exclude the first and last incomplete episodes. Detection requires a new sampled switch during the episode. A brief detection lasts under five minutes in the reference series. This measures sensitivity to reversals, not a proven false trade. Agreement covers all scored minutes including the ending interval. Delays are in minutes from the reference change to detection, excluding publication, analysis and delivery time.

| Horizon | Symbols | Symbol-minutes | Source | Missed / episodes | Brief detections | Mean / p95 delay | Agreement | Warm weight / peak minute |
|---|---:|---:|---|---:|---:|---:|---:|---:|
| 15m | 43 | 8,835 | 5m | 606 / 1,080 | 134 | 1.75 / 4 | 84.46% | 1,767 / 27 |
| 15m | 43 | 8,835 | 3m | 448 / 1,080 | 273 | 0.97 / 2 | 89.73% | 2,945 / 27 |
| 30m | 40 | 8,190 | 5m | 390 / 693 | 97 | 1.74 / 4 | 89.06% | 1,638 / 24 |
| 30m | 40 | 8,190 | 3m | 316 / 693 | 165 | 0.92 / 2 | 93.04% | 2,730 / 24 |
| 60m | 38 | 7,020 | 5m | 222 / 390 | 61 | 1.90 / 4 | 92.17% | 1,404 / 23 |
| 60m | 38 | 7,020 | 3m | 158 / 390 | 109 | 1.05 / 2 | 94.81% | 2,340 / 23 |

Each row assumes one weight unit per symbol per warm close for a single instance. Horizons reuse the same data, so never sum rows. These estimates omit startup, repairs, retries, other endpoints and other clients. Confirm actual shared IP usage and close-to-acknowledgement timings before considering any interval change.

## Reproduction

Run from this directory with Python 3 and local JSONL files containing symbol `s`, UTC open time in seconds `t` and close `c`. The script performs no network access. The matching archive contains 65 files from `20261216T235504Z.jsonl` through `20261217T052503Z.jsonl`. SHA-256 of the concatenated inputs in filename order is `0a13902d0c6e411269515ea449b1743d63c8ad86a29876759866534b224f66e9`.

```sh
python3 -B test_compare_intervals.py
python3 compare_intervals.py /path/to/klines_1m/*.jsonl
```
