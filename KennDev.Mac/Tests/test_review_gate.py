"""Stop before rendering until the narration is approved. Offline."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
import movie_review
import timeline
from review_store import read, write


class GateTests(unittest.TestCase):
    req = {"voiceover": True, "voice": "mac:Linh", "rate": 0}

    def cues(self, text="Lan về nhà."):
        return [{"start": 0, "end": 4, "text": text, "role": "dẫn"},
                {"start": 4, "end": 8, "text": "Minh đợi ở cổng.", "role": "nam", "speaker": "Minh"}]

    def gate(self, project, cues, req=None):
        with mock.patch.object(movie_review.narration, "synthesize",
                               side_effect=lambda cue, *a: (Path(f"/voices/{cue['text']}.mp3"), "v", "m")), \
                mock.patch.object(movie_review.narration, "audio_length", return_value=4.5):
            return movie_review.approved(project, req or self.req, cues, [(0, 10), (10, 20)], [], ["Cảnh 2 lặp"],
                                         project, lambda **e: None)

    def test_first_run_stops_and_lists_every_line(self):
        with tempfile.TemporaryDirectory() as tmp:
            project = Path(tmp)
            self.assertFalse(self.gate(project, self.cues()))
            sheet = read(project / "lines.json")
            self.assertEqual([l["text"] for l in sheet["lines"]], ["Lan về nhà.", "Minh đợi ở cổng."])
            first = sheet["lines"][0]
            self.assertEqual((first["srtStart"], first["srtEnd"], first["audio"]), (0, 10, "/voices/Lan về nhà..mp3"))
            self.assertEqual(first["speed"], 1.15)
            self.assertEqual(sheet["warnings"], ["Cảnh 2 lặp"])

    def test_approval_only_matches_the_same_lines_and_voice(self):
        with tempfile.TemporaryDirectory() as tmp:
            project = Path(tmp)
            self.gate(project, self.cues())
            write(project / "approved.json", {"key": read(project / "lines.json")["key"]})
            self.assertTrue(self.gate(project, self.cues()))
            self.assertFalse(self.gate(project, self.cues("Lan trở về nhà.")))
            self.assertFalse(self.gate(project, self.cues(), dict(self.req, voice="mac:Linh/deep")))

    def test_app_edit_with_role_tags_reads_back(self):
        srt = "1\n00:00:00,000 --> 00:00:10,000\n[nữ] Lan về nhà rồi.\n\n2\n00:00:10,000 --> 00:00:20,000\n[nam] Minh đợi.\n"
        original = [{"start": 0, "end": 10, "text": "Lan về nhà.", "role": "dẫn", "speaker": ""},
                    {"start": 10, "end": 20, "text": "Minh đợi.", "role": "nam", "speaker": "Minh"}]
        cues = timeline.cast(timeline.parse_srt(srt, 20, strict=True), original)
        self.assertEqual([(c["role"], c["text"]) for c in cues], [("nữ", "Lan về nhà rồi."), ("nam", "Minh đợi.")])
        self.assertEqual(cues[1]["speaker"], "Minh")

    def test_batch_summary_counts_waiting_films(self):
        events = []
        with tempfile.TemporaryDirectory() as tmp, \
                mock.patch.object(movie_review, "run_movie", return_value=movie_review.REVIEW):
            movie_review.run({"sources": [str(Path(tmp) / "a.mp4")], "minutes": 5}, Path(tmp), [],
                             lambda **e: events.append(e))
        self.assertIn("1 phim chờ duyệt lời thoại", events[-1]["summary"])


if __name__ == "__main__":
    unittest.main()
