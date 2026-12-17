"""Offline UTC sampling comparison. Input JSONL fields s, t (open seconds), c."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import math
from pathlib import Path
from statistics import mean


def read(files):
    prices = defaultdict(dict)
    digest = hashlib.sha256()
    for path in sorted(files):
        data = path.read_bytes()
        digest.update(data)
        for line in data.splitlines():
            row = json.loads(line)
            t, close = row["t"], float(row["c"])
            if not isinstance(t, int) or t % 60 or not math.isfinite(close) or close <= 0:
                raise ValueError(f"Invalid candle in {path}")
            # A bar opening at 00:02 is first usable at 00:03.
            key = t // 60 + 1
            if prices[row["s"]].setdefault(key, close) != close:
                raise ValueError(f"Conflicting close in {path}")
    return prices, digest.hexdigest()


def windows(prices, horizon):
    for symbol, series in prices.items():
        times = sorted(series)
        start = times[0]
        for i, end in enumerate(times):
            if i + 1 < len(times) and times[i + 1] == end + 1:
                continue
            # Both schedules begin and end at common UTC closes. Never bridge gaps.
            left = ((start + horizon + 14) // 15) * 15
            right = end // 15 * 15
            if left < right:
                yield symbol, {t: series[t] > series[t - horizon] for t in range(left, right + 1)}
            if i + 1 < len(times):
                start = times[i + 1]


def score(blocks, step):
    delays = []
    events = switches = brief = agreement = minutes = 0
    loads = Counter()
    for _, signs in blocks:
        ticks = list(signs)
        changes = [t for t in ticks[1:] if signs[t] != signs[t - 1]]
        # Score only complete reference episodes. A detected switch must enter
        # that episode before it ends. A held state is not a fresh detection.
        durations = dict(zip(changes, changes[1:]))
        events += len(durations)
        last = signs[ticks[0]]
        for t in ticks[1:]:
            if t % step == 0:
                loads[t] += 1
                if signs[t] != last:
                    start = t
                    while start > ticks[0] and signs[start - 1] == signs[t]:
                        start -= 1
                    if start in durations:
                        switches += 1
                        delays.append(t - start)
                        brief += durations[start] - start < 5
                    last = signs[t]
            agreement += last == signs[t]
            minutes += 1
    return dict(interval=step, episodes=events, detected=switches, missed=events - switches,
                short_lived=brief, mean_delay=round(mean(delays), 3) if delays else None,
                p95_delay=sorted(delays)[math.ceil(.95 * len(delays)) - 1] if delays else None,
                agreement_pct=round(100 * agreement / minutes, 2), minutes=minutes,
                warm_weight=sum(loads.values()), peak_minute=max(loads.values()))


def compare(prices, horizon):
    if horizon <= 0 or horizon % 15:
        raise ValueError("Comparable horizons must be positive multiples of 15 minutes")
    blocks = list(windows(prices, horizon))
    if not blocks:
        raise ValueError("No complete common window")
    return dict(horizon=horizon, eligible=len({s for s, _ in blocks}), windows=len(blocks),
                scores=[score(blocks, step) for step in (5, 3)])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args()
    prices, signature = read(args.files)
    print(json.dumps(dict(sha256=signature, symbols=len(prices), rows=sum(map(len, prices.values())),
                          results=[compare(prices, h) for h in (15, 30, 60)]), indent=2))
