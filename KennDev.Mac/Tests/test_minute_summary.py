from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
from minute_summary import select_cuts


class MinuteSummaryTests(unittest.TestCase):
    def test_rounding_keeps_source_ranges_disjoint_and_output_frame_exact(self):
        for duration, frames in [(6396, 27000), (6396, 21600), (60.13, 1803), (33, 631)]:
            with self.subTest(duration=duration, frames=frames):
                samples = [[8, i, 36] for i in range(int(duration * 2))]
                cuts = select_cuts(duration, frames, samples, [])
                previous = elapsed = 0
                for cut in cuts:
                    start = round(cut["source"] * 30)
                    length = round((cut["end"] - cut["start"]) * 30)
                    self.assertGreaterEqual(start, previous)
                    self.assertGreater(length, 0)
                    self.assertEqual(round(cut["start"] * 30), elapsed)
                    previous = start + length
                    elapsed += length
                self.assertLessEqual(previous, round(duration * 30))
                self.assertEqual(elapsed, frames)
