import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from compare_intervals import compare, read, score, windows


class Sampling(unittest.TestCase):
    def test_short_episode_and_terminal_censoring(self):
        block = [("A", {t: 2 <= t < 5 or t >= 11 for t in range(16)})]
        fast, slow = (score(block, step) for step in (3, 5))
        self.assertEqual((fast["detected"], fast["short_lived"], fast["mean_delay"]), (2, 1, 1))
        self.assertEqual((slow["detected"], slow["missed"]), (0, 2))
        self.assertEqual((fast["warm_weight"], slow["warm_weight"]), (5, 3))

    def test_gap_and_alignment(self):
        series = {"A": {i: i for i in range(100) if i != 42}}
        blocks = list(windows(series, 15))
        self.assertEqual([(min(b), max(b)) for _, b in blocks], [(15, 30), (60, 90)])
        with self.assertRaises(ValueError):
            compare(series, 10)

    def test_close_timestamp_and_duplicate_conflict(self):
        with TemporaryDirectory() as d:
            file = Path(d) / "test.jsonl"
            row = '{"s":"A","t":120,"c":1}\n'
            file.write_text(row * 2)
            self.assertEqual(read([file])[0], {"A": {3: 1}})
            file.write_text(row + row.replace(":1}", ":2}"))
            with self.assertRaises(ValueError):
                read([file])


if __name__ == "__main__":
    unittest.main()
