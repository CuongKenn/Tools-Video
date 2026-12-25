from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).parents[1] / "Worker"))
import cutmap
import script_writer


class WriterTests(unittest.TestCase):
    def test_cut_map_keeps_two_of_twelve_seconds(self):
        rows = cutmap.segments(25, 2, 12, 1)
        self.assertEqual(rows, [[0, 2, 0, 2], [2, 4, 12, 14], [4, 5, 24, 25]])
        self.assertEqual(cutmap.source_spans(rows, 1, 3), [[1, 2], [12, 13]])

    def test_cut_map_accounts_for_speed(self):
        rows = cutmap.segments(24, 2, 12, 2)
        self.assertEqual(rows[1], [1, 2, 12, 14])
        self.assertEqual(cutmap.source_spans(rows, 1.5, 2), [[13, 14]])

    def test_blocks_cover_video_without_tiny_tail(self):
        for duration in (1.5, 6, 13, 14.5, 1210.023):
            blocks = script_writer.blocks_for(duration)
            self.assertEqual(blocks[0]["start"], 0)
            self.assertEqual(blocks[-1]["end"], duration)
            self.assertTrue(all(a["end"] == b["start"] for a, b in zip(blocks, blocks[1:])))
            if len(blocks) > 1:
                self.assertGreaterEqual(blocks[-1]["end"] - blocks[-1]["start"], 2)

    def test_fit_distance(self):
        block = {"start": 0, "end": 6}
        self.assertEqual(script_writer.distance(block, 5.5), 0)
        self.assertGreater(script_writer.distance(block, 7), 0)
        self.assertGreater(script_writer.distance(block, 3), 0)


if __name__ == "__main__":
    unittest.main()
