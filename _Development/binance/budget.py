"""Offline USD-M capacity scenarios. Never contacts an exchange or a bot."""
import argparse
from collections import Counter, defaultdict, deque
from datetime import datetime
import json
import math
from pathlib import Path
import re


def kline_weight(limit):
    if not 1 <= limit <= 1500:
        raise ValueError("invalid kline page size")
    return 1 if limit < 100 else 2 if limit < 500 else 5 if limit <= 1000 else 10


def estimate(markets=518, hours=384, interval=5, limit=2400, sync=200,
             external=None, historical_other=0):
    """Model offered load before waits, with one small page per warm market.

    external is both PTs plus other unmodeled traffic in the same minute.
    sync is additive. Never pass the combined IP header as external.
    """
    if min(markets, hours, limit) <= 0 or interval not in (3, 5) or min(sync, historical_other) < 0:
        raise ValueError("invalid population, history, interval or rate budget")
    if external is not None and external < 0:
        raise ValueError("negative external weight")
    cap = min(2400, limit) * 80 // 100
    if not cap:
        raise ValueError("no available PTM budget")
    metadata = 40 + 1  # all-symbol ticker plus exchangeInfo if due
    single = markets + metadata
    scenarios = {}
    for name, weight in (
        ("one_full", single),
        ("one_full_plus_own_premium", single + markets),
        ("both_full", 2 * single),
        ("both_plus_shared_mark_snapshot", 2 * single + 10),
        ("both_plus_shared_premium", 2 * single + markets),
        ("both_plus_independent_premium", 2 * single + 2 * markets),
        ("both_plus_one_extra_kline_page_each", 2 * single + 2 * markets),
    ):
        offered = weight + sync
        scenarios[name] = dict(ptm_weight=weight, including_sync=offered,
                               remaining_to_target=cap - offered, remaining_to_limit=limit - offered)
        if external is not None:
            scenarios[name].update(after_external_target=cap - offered - external,
                                   after_external_limit=limit - offered - external)

    slots = hours * 60 // interval + 2
    pages = [min(1000, slots - start) for start in range(0, slots, 1000)]
    candle_cost = 2 * markets * sum(map(kline_weight, pages))
    fresh = candle_cost + 2 * markets * kline_weight(100) + 2 * metadata
    # These are distinct from both the minute bucket and settled funding.
    # Apply one conservative 800/5m allowance to both historical families.
    minimum = (9 * markets + 9) // 10
    historical = {}
    for name, copies in (("one_shared", 1), ("one_independent", 2),
                         ("two_shared", 2), ("two_independent", 4)):
        requests = markets * copies
        historical[name] = dict(requests=requests, at_90_percent=minimum * copies,
                                remaining_to_target=800 - requests - historical_other,
                                remaining_at_90_percent=800 - minimum * copies - historical_other)
    return dict(target_per_minute=cap, offered_per_minute=scenarios,
                cold=dict(slots=slots, pages=pages, candle_weight=candle_cost,
                          including_first_seen_and_metadata=fresh,
                          minimum_windows_without_other_load=math.ceil(fresh / cap)),
                history_per_five_minutes=historical)


REFRESH = re.compile(
    r"RAID TIMING - normalized (\d+)m refresh: .*?markets=(\d+), full-history requests=(\d+), "
    r"incremental requests=(\d+), historical backfill markets=(\d+), .*?failed=(\d+), requested candles=(\d+)")
ERROR = re.compile(r"(?<!\d)-(?:1003|1015)\b|too many requests|PTBanException|"
                   r"(?:HTTP(?:/\d\.\d)?|status(?: code)?)\s*[:= ]\s*(?:429|418)\b", re.I)
USAGE = re.compile(r"peakIP1m=(unknown|\d+).*?429=(\d+), 418=(\d+)")
METRIC = re.compile(r"MarketTrend '(M5|H12)' .*? metrics: (.*?);.*?expected closed endpoint=([^;]+)")


def summarize(files):
    """Each input is a non-overlapping log slice. Report observations, never infer PT from trade counts."""
    totals = Counter(usage_lines=0, possible_limit_lines=0)
    refreshes = {}
    readings = defaultdict(dict)
    funding = []
    peaks = []
    for path in sorted(files):
        with path.open(encoding="utf-8-sig", errors="replace") as stream:
            for line in stream:
                if ERROR.search(line):
                    totals["possible_limit_lines"] += 1
                usage = USAGE.search(line)
                if usage:
                    totals["usage_lines"] += 1
                    if usage[1] != "unknown":
                        peaks.append(int(usage[1]))
                    totals["reported_429"] += int(usage[2])
                    totals["reported_418"] += int(usage[3])
                match = REFRESH.search(line)
                if match:
                    dt = datetime.strptime(line[:19], "%Y/%m/%d %H:%M:%S")
                    if dt in refreshes:
                        raise ValueError("duplicate refresh time within one instance")
                    period, markets, full, inc, repairs, failures, candles = map(int, match.groups())
                    refreshes[dt] = inc
                    totals["refreshes"] += 1
                    totals["incremental_markets"] += inc
                    totals["full_population_increments"] += int(inc == markets)
                    totals["full_history_markets"] += full
                    totals["repair_markets"] += repairs
                    totals["failures"] += failures
                    totals[f"population_{markets}_interval_{period}m"] += 1
                    totals["unusual_candle_totals"] += int(not 3 * inc <= candles <= 4 * inc)
                page = re.search(r"Phase 2 funding: (\d+) page requests", line)
                if page:
                    funding.append((datetime.strptime(line[:19], "%Y/%m/%d %H:%M:%S"), int(page[1])))
                metric = METRIC.search(line)
                if metric:
                    key = "TakerImbalanceDispersion" if metric[1] == "M5" else "MedianFundingRateVsHistory"
                    val = re.search(r"\b" + key + r"=([-+0-9.Ee]+) ", metric[2])
                    if val:
                        readings[key][metric[3]] = float(val[1])
    stamps = sorted(refreshes)
    minutes = [t.replace(second=0) for t in stamps]
    return dict(totals=dict(totals), first=str(stamps[0]) if stamps else None,
                last=str(stamps[-1]) if stamps else None,
                minute_spacing=dict(Counter(int((b - a).total_seconds() // 60) for a, b in zip(minutes, minutes[1:]))),
                funding_pages=sum(p for _, p in funding), observed_peak_ip=max(peaks, default=None),
                distinct_values_and_endpoints={k: [len(set(v.values())), len(v)] for k, v in readings.items()}
                ), Counter(minutes), funding


def audit(folder):
    report = {}
    minutes = Counter()
    pages = []
    for side in ("LONG", "SHORT"):
        files = [p for p in (folder / side).rglob("*") if p.suffix in (".log", ".txt")]
        if not files:
            raise ValueError("Missing log slices for " + side)
        data, counts, funding = summarize(files)
        report[side] = data
        minutes.update(counts)
        pages.extend(funding)
    report["overlapping_refresh_minutes"] = sum(n > 1 for n in minutes.values())
    # Logged completion times are a proxy, not transport dispatch timestamps.
    queue = deque()
    total = peak = 0
    for t, n in sorted(pages):
        while queue and (t - queue[0][0]).total_seconds() >= 300:
            total -= queue.popleft()[1]
        queue.append((t, n))
        total += n
        peak = max(total, peak)
    report["peak_funding_pages_in_300s"] = peak if pages else None
    report["highest_sampled_ip_weight"] = max(
        (report[side]["observed_peak_ip"] for side in ("LONG", "SHORT")
         if report[side]["observed_peak_ip"] is not None), default=None)
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--logs", type=Path, help="Directory containing LONG/ and SHORT/ log slices")
    parser.add_argument("--markets", type=int, default=518)
    parser.add_argument("--hours", type=int, default=384)
    parser.add_argument("--interval", type=int, default=5, choices=(3, 5))
    parser.add_argument("--limit", type=int, default=2400, help="Observed one-minute REQUEST_WEIGHT limit")
    parser.add_argument("--sync", type=int, default=200)
    parser.add_argument("--external", type=int, help="Both PTs and other weight excluding PTM and sync")
    parser.add_argument("--historical-other", type=int, default=0)
    args = vars(parser.parse_args())
    folder = args.pop("logs")
    report = estimate(**args)
    if folder:
        report["observations"] = audit(folder)
    print(json.dumps(report, indent=2))
