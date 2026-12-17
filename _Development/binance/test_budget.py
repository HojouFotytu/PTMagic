import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from budget import audit, estimate, kline_weight


class Budget(unittest.TestCase):
    def test_warm_limits(self):
        offered = estimate()["offered_per_minute"]
        self.assertEqual(offered["one_full"]["remaining_to_target"], 1161)
        self.assertEqual(offered["both_full"]["remaining_to_target"], 602)
        self.assertEqual(offered["both_plus_shared_premium"]["remaining_to_target"], 84)
        self.assertEqual(offered["both_plus_independent_premium"]["remaining_to_target"], -434)
        self.assertEqual(offered["both_plus_independent_premium"]["remaining_to_limit"], 46)

    def test_external_bursts_and_limit_changes(self):
        self.assertEqual(estimate(external=603)["offered_per_minute"]["both_full"]["after_external_target"], -1)
        self.assertEqual(estimate(limit=1800)["target_per_minute"], 1440)
        self.assertEqual(estimate(limit=3000)["target_per_minute"], 1920)
        self.assertEqual(estimate(sync=0)["offered_per_minute"]["both_full"]["remaining_to_target"], 802)
        with self.assertRaises(ValueError):
            estimate(external=-1)

    def test_pages_and_cold_start(self):
        self.assertEqual([kline_weight(i) for i in (99, 100, 499, 500, 1000, 1001)], [1, 2, 2, 5, 5, 10])
        cold = estimate()["cold"]
        self.assertEqual(cold["pages"], [1000] * 4 + [610])
        self.assertEqual(cold["including_first_seen_and_metadata"], 28054)
        self.assertEqual(cold["minimum_windows_without_other_load"], 15)
        self.assertEqual(estimate(hours=96, interval=3)["cold"]["pages"], [1000, 922])

    def test_historical_quota_is_separate(self):
        history = estimate(historical_other=10)["history_per_five_minutes"]
        self.assertEqual(history["one_shared"]["remaining_to_target"], 272)
        self.assertEqual(history["one_independent"]["requests"], 1036)
        self.assertEqual(history["two_shared"]["at_90_percent"], 934)
        self.assertEqual(history["two_independent"]["requests"], 2072)
        self.assertEqual(estimate(markets=519)["history_per_five_minutes"]["two_shared"]["at_90_percent"], 936)

    def test_log_overlap_missing_headers_and_expiry(self):
        with TemporaryDirectory() as folder:
            base = Path(folder)
            for side in ("LONG", "SHORT"):
                (base / side).mkdir()
                (base / side / "first.log").write_text(
                    "2026/12/17 12:00:01.005 INFO - RAID TIMING - normalized 5m refresh: 0.7s; markets=518, "
                    "full-history requests=0, incremental requests=518, historical backfill markets=0, "
                    "skipped=0, failed=0, requested candles=2072, received candles=2072\n"
                    "2026/12/17 12:00:03.000 INFO - Phase 2 funding: 2 page requests\n"
                    "2026/12/17 12:05:03.000 INFO - Phase 2 funding: 1 page requests\n"
                    "BINANCE USAGE - peakIP1m=unknown, limiterWaitMs=0, 429=0, 418=0\n")
            report = audit(base)
            self.assertEqual(report["overlapping_refresh_minutes"], 1)
            self.assertEqual(report["peak_funding_pages_in_300s"], 4)
            self.assertIsNone(report["highest_sampled_ip_weight"])
            for side, weight in (("LONG", 430), ("SHORT", 840)):
                (base / side / "second.log").write_text(
                    f"BINANCE USAGE - peakIP1m={weight}, limiterWaitMs=1, 429=1, 418=0\n"
                    "PTBanException -1003\n")
            report = audit(base)
            self.assertEqual(report["highest_sampled_ip_weight"], 840)
            self.assertEqual(report["LONG"]["totals"]["reported_429"], 1)
            self.assertEqual(report["SHORT"]["totals"]["possible_limit_lines"], 1)


if __name__ == "__main__":
    unittest.main()
