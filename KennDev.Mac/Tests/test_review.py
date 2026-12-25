"""Offline contract tests. No requests to Gemini, speech services, or video hosts."""
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
import gemini
import intelligence
import movie_review
import timeline
from review_store import key, read, staging, write


class TimelineTests(unittest.TestCase):
    def test_feature_lengths_and_short_sources(self):
        for duration, target in [(3600, 900), (7200, 1200), (5400, 1080), (12.125, 900)]:
            with self.subTest(duration=duration, target=target):
                samples = [[i % 47, (i * 77) ** 2, 38] for i in range(int(duration * 2))]
                slots = timeline.storyboard(duration, target, samples, [])
                cuts, _ = timeline.sequence(slots)
                self.assertEqual(cuts[0]["start"], 0)
                self.assertEqual(cuts[-1]["end"], min(duration, target))
                source_end = clock = 0
                for cut in cuts:
                    self.assertEqual(clock, cut["start"])
                    self.assertGreaterEqual(cut["source"], source_end - .001)
                    source_end = cut["source"] + cut["end"] - clock
                    clock = cut["end"]
                self.assertLessEqual(source_end, duration + .001)

    def test_subtitle_across_adjacent_cuts_is_not_duplicated(self):
        cuts = [{"source": 4, "start": 0, "end": 5}, {"source": 9, "start": 5, "end": 10}]
        cues = timeline.remap(cuts, [{"start": 8, "end": 11, "text": "Tôi về rồi."}])
        self.assertEqual(cues, [{"text": "Tôi về rồi.", "start": 4, "end": 7}])

    def test_edited_voice_and_srt_roundtrip(self):
        text = "1\r\n00:00:01,200 --> 00:00:02,800\r\n[nữ] Chào bạn!\r\n"
        cues = timeline.cast(timeline.parse_srt(text, 3, strict=True), [])
        self.assertEqual(cues[0]["role"], "nữ")
        self.assertEqual(cues[0]["text"], "Chào bạn!")
        self.assertEqual(timeline.cast(timeline.parse_srt(intelligence.srt_text(cues), 3), cues), cues)

    def test_bad_edits_cannot_overwrite_a_finished_render(self):
        line = "1\n00:00:00,000 --> 00:00:02,000\nXin chào"
        for text in ("", line + "\n\n" + line, line.replace("02,000", "06,000")):
            with self.assertRaises(ValueError):
                timeline.parse_srt(text, 4, strict=True)

    def test_invalid_model_choice_is_rejected(self):
        slots = timeline.storyboard(8, 900, [[1, 1, 1]], [])
        with self.assertRaises(ValueError):
            timeline.sequence(slots, [{"role": "dẫn", "text": "Lời kể", "choice": -1}])
        with self.assertRaises(ValueError):
            timeline.sequence(slots, [])


class PersistenceTests(unittest.TestCase):
    def test_partial_write_preserves_last_good_artifact(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "progress.json"
            write(path, {"step": 1})
            with self.assertRaises(InterruptedError):
                with staging(path) as part:
                    part.write_text("{")
                    raise InterruptedError
            self.assertEqual(read(path), {"step": 1})

    def test_pending_cloud_submit_never_sends_another_request(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            write(path / "batch.json", {"label": "KennDev-interrupted"})
            # Invalid credentials force a local failure on GET, with no outbound connection.
            def must_not_build():
                self.fail("Would have retried the paid POST")
            with self.assertRaises(gemini.Rejected):
                gemini.batch(path, [], [], {"apiKey": ""}, must_not_build, lambda **event: None)
            self.assertEqual(read(path / "batch.json")["label"], "KennDev-interrupted")

    def test_batch_envelope(self):
        self.assertIsNone(gemini.result_of({"metadata": {"state": "BATCH_STATE_RUNNING"}}))
        with self.assertRaises(RuntimeError):
            gemini.result_of({"metadata": {"state": "JOB_STATE_EXPIRED"}})
        body = {"lines": [{"text": "Lời kể"}]}
        response = {"candidates": [{"content": {"parts": [{"thought": True, "text": "omit"},
                                                            {"text": json.dumps(body)}]}}]}
        result = {"done": True, "response": {"inlinedResponses": {"inlinedResponses": [{"response": response}]}}}
        self.assertEqual(gemini.result_of(result), body)

    def test_untrusted_ticket_cannot_change_the_endpoint(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            write(path / "batch.json", {"name": "batches/../../models"})
            with self.assertRaisesRegex(ValueError, "Mã Batch"):
                gemini.batch(path, [], [], {}, None, None)

    def test_download_lock_protects_shared_input(self):
        import fcntl
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            url = "https://example.invalid/clip"
            folder = root / "Downloads" / key(url)
            folder.mkdir(parents=True)
            with (folder / ".lock").open("a") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX)
                with self.assertRaisesRegex(ValueError, "đang tải"):
                    movie_review.download_source(url, root, None)

    def test_invalid_inputs_never_start_cloud_or_media(self):
        with tempfile.TemporaryDirectory() as tmp:
            for req in ({"minutes": 0}, {"cloud": True, "minutes": 15},
                        {"minutes": 15, "originalSrt": "file.srt"}):
                with self.assertRaises(ValueError):
                    movie_review.run(dict(req, sources=["a", "b"]), Path(tmp), [], None)


if __name__ == "__main__":
    unittest.main()
