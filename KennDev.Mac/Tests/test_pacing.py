"""Voice-first pacing: scene lengths follow narration, long scenes become 2-4 s shots. Offline."""
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
import fit
import media
import movie_review
import review_script
import timeline


def continuous(test, cuts):
    clock = 0
    for cut in cuts:
        test.assertAlmostEqual(cut["start"], clock, places=3)
        test.assertGreater(cut["end"], cut["start"])
        clock = cut["end"]


class RetimeTests(unittest.TestCase):
    def setUp(self):
        samples = [[i % 47, (i * 77) ** 2, 38] for i in range(7200 * 2)]
        self.slots = timeline.storyboard(7200, 600, samples, [])
        self.samples = samples

    def test_scene_follows_voice_within_bounds(self):
        lengths = [6.0, 2.0, 30.0] + [9.0] * (len(self.slots) - 3)
        paced = timeline.retime(self.slots, lengths, 7200)
        continuous(self, paced)
        self.assertAlmostEqual(paced[0]["end"] - paced[0]["start"], 6 + .12, places=2)
        self.assertAlmostEqual(paced[1]["end"] - paced[1]["start"], 2.12, places=3)  # follows the short voice, no dead air
        self.assertEqual(paced[2]["end"] - paced[2]["start"], 18)  # upper bound 1.8x of 10 s
        for before, after in zip(self.slots, paced):
            self.assertEqual(len(before["choices"]), len(after["choices"]))
            for choice in after["choices"]:
                self.assertLessEqual(choice["source"] + after["end"] - after["start"], 7200 + .001)

    def test_choice_never_runs_past_the_film(self):
        slots = [{"start": 0, "end": 10, "choices": [{"source": 95, "text": "", "score": 1}]}]
        paced = timeline.retime(slots, [17], 100)
        self.assertLessEqual(paced[0]["choices"][0]["source"] + paced[0]["end"], 100)

    def test_count_mismatch_is_rejected(self):
        with self.assertRaises(ValueError):
            timeline.retime(self.slots, [3], 7200)


class ShotTests(unittest.TestCase):
    slot = {"start": 0, "end": 10, "choices": [
        {"source": 500, "text": "", "score": 3}, {"source": 300, "text": "", "score": 2},
        {"source": 700, "text": "", "score": 1}]}

    def test_long_scene_becomes_ordered_short_shots(self):
        cut = {"start": 0, "end": 10, "source": 500, "score": 3, "choice": 0}
        result = timeline.shots([cut], [self.slot], [[0, 1, 30]] * 2000, 1000)
        self.assertEqual([s["source"] for s in result], [300, 500, 700])
        continuous(self, result)
        self.assertEqual(result[-1]["end"], 10)
        for shot in result:
            self.assertTrue(2 <= shot["end"] - shot["start"] <= 4)

    def test_chosen_candidate_is_always_kept(self):
        cut = {"start": 0, "end": 7, "source": 700, "score": 1, "choice": 2}
        result = timeline.shots([cut], [self.slot], [[0, 1, 30]] * 2000, 1000)
        self.assertEqual(len(result), 2)
        self.assertIn(700, [s["source"] for s in result])

    def test_short_scene_stays_whole(self):
        cut = {"start": 0, "end": 3.5, "source": 500, "score": 3, "choice": 0}
        self.assertEqual(timeline.shots([cut], [self.slot], [[0, 1, 30]] * 2000, 1000), [cut])

    def test_shot_starts_after_a_nearby_hard_cut(self):
        samples = [[0, 1, 30]] * 2000
        samples[601] = [40, 1, 30]
        cut = {"start": 0, "end": 10, "source": 500, "score": 3, "choice": 0}
        result = timeline.shots([cut], [self.slot], samples, 1000)
        self.assertEqual(result[0]["source"], 300.5)


class PaceTests(unittest.TestCase):
    def run_pace(self, req, cues, duration=7200):
        slots = [{"start": i * 10, "end": (i + 1) * 10,
                  "choices": [{"source": 1000 * i + k * 300, "text": "", "score": 1} for k in range(3)]}
                 for i in range(2)]
        lines = [{"choice": 0, "role": "dẫn", "text": f"Câu {i}"} for i in range(2)]
        cuts, _ = timeline.sequence(slots, lines)
        with tempfile.TemporaryDirectory() as tmp, \
                mock.patch.object(movie_review.narration, "measure", return_value=[4.0, 12.0]) as measure:
            result = movie_review.pace(Path(tmp), dict({"voiceover": True, "minutes": 1, "provider": "local"}, **req),
                                       {"lines": lines}, slots, cuts, cues, cues, [], [[0, 1, 30]] * 15000,
                                       duration, True, None, Path(tmp), lambda stage: None, lambda **e: None)
            paced_exists = (Path(tmp) / "paced.json").exists()
        return result, measure.called, paced_exists

    def cues(self, count=2):
        return [{"start": i * 10, "end": (i + 1) * 10, "text": f"Câu {i}", "role": "dẫn"} for i in range(count)]

    def test_paced_cues_and_shots_share_one_clock(self):
        (cuts, cues, edit, quotes, notes), measured, saved = self.run_pace({"voiceFirst": True}, self.cues())
        self.assertTrue(measured and saved)
        self.assertEqual([(c["start"], c["end"]) for c in cues], [(c["start"], c["end"]) for c in cuts])
        self.assertAlmostEqual(cuts[0]["end"], 4 + .12, places=3)
        self.assertEqual(edit[-1]["end"], cuts[-1]["end"])
        continuous(self, edit)
        self.assertGreater(len(edit), len(cuts))
        self.assertIn("nhịp giọng", notes[0])

    def test_off_or_unsafe_keeps_the_original_edit(self):
        for req, cues, duration in (({}, self.cues(), 7200), ({"voiceFirst": True}, self.cues(3), 7200),
                                    ({"voiceFirst": True}, self.cues(), 50)):
            with self.subTest(req=req, count=len(cues), duration=duration):
                (cuts, out, edit, _, _), measured, saved = self.run_pace(req, cues, duration)
                self.assertFalse(measured or saved)
                self.assertIs(edit, cuts)
                self.assertIs(out, cues)


class BreathTests(unittest.TestCase):
    def paced(self, count=7):
        slots = [{"start": i * 10, "end": (i + 1) * 10,
                  "choices": [{"source": 100 * i, "text": "", "score": 1}]} for i in range(count)]
        return timeline.retime(slots, [3.0] * count, 1000)

    def transcript(self, count=7, text="Anh không được đi đâu cả."):
        return [{"start": 100 * i + 4, "end": 100 * i + 7, "text": text} for i in range(count)]

    def test_original_lines_fill_the_missing_time_evenly(self):
        paced = self.paced()
        deficit = 70 - paced[-1]["end"]
        result, quotes = timeline.breathe(paced, self.transcript(), deficit, 1000)
        continuous(self, result)
        self.assertNotIn("breath", result[0])  # the hook keeps its narration
        picked = [i for i, slot in enumerate(result) if "breath" in slot]
        self.assertTrue(all(b - a >= 2 for a, b in zip(picked, picked[1:])))
        self.assertEqual(len(quotes), len(picked))
        self.assertLessEqual(result[-1]["end"], 70 + 4)
        for slot, quote in zip([result[i] for i in picked], quotes):
            self.assertEqual(quote["window"][1], slot["end"])
            self.assertEqual(slot["breath"]["source"], int(slot["choices"][0]["source"]) + 4 - .15)
            self.assertEqual(quote["text"], "Anh không được đi đâu cả.")

    def test_foreign_lines_keep_sound_without_subtitles(self):
        _, quotes = timeline.breathe(self.paced(), self.transcript(text="你不能走，听到了吗"), 30, 1000)
        self.assertTrue(quotes)
        self.assertTrue(all(q["text"] == "" for q in quotes))
        self.assertTrue(timeline.vietnamese("Đi thôi"))
        self.assertTrue(timeline.vietnamese("Anh có sao không?"))
        self.assertFalse(timeline.vietnamese("Where are you going?"))
        self.assertFalse(timeline.vietnamese("어디 가요?"))

    def test_nothing_to_fill_changes_nothing(self):
        paced = self.paced()
        self.assertEqual(timeline.breathe(paced, self.transcript(), .5, 1000), (paced, []))
        self.assertEqual(timeline.breathe(paced, [], 30, 1000), (paced, []))

    def test_breath_becomes_one_continuous_shot(self):
        result, _ = timeline.breathe(self.paced(), self.transcript(), 20, 1000)
        lines = [{"choice": 0, "role": "dẫn", "text": "x"}] * len(result)
        cuts, _ = timeline.sequence(result, lines)
        edit = timeline.shots(cuts, result, [[0, 1, 30]] * 2000, 1000)
        continuous(self, edit)
        self.assertEqual(edit[-1]["end"], cuts[-1]["end"])
        breaths = [c for c in cuts if "breath" in c]
        for cut in breaths:
            shot = next(s for s in edit if s["start"] == round(cut["end"] - cut["breath"]["length"], 3))
            self.assertEqual((shot["source"], shot["end"]), (cut["breath"]["source"], cut["end"]))
        self.assertFalse(any("breath" in s for s in edit))

    def test_film_sound_returns_only_inside_windows(self):
        self.assertEqual(media.background_level([]), "volume=0.40")
        level = media.background_level([[1, 2.5], [9, 10]])
        self.assertIn("between(t,1.000,2.500)+between(t,9.000,10.000)", level)


class FitTests(unittest.TestCase):
    slots = [{"start": i * 10, "end": (i + 1) * 10, "choices": [{"source": 0, "text": "Mở cửa ra!", "score": 1}]}
             for i in range(3)]

    def cues(self):
        return [{"start": i * 10, "end": (i + 1) * 10, "text": t, "role": "dẫn"}
                for i, t in enumerate(["Lan về nhà.", "Câu vừa đủ dài cho cảnh này.", "Minh đợi."])]

    def test_short_lines_are_rewritten_but_hand_edits_are_kept(self):
        asked = []
        def writer(name, prompt, spec):
            asked.append(prompt)
            return {"lines": [{"index": 0, "text": "Lan trở về ngôi nhà cũ sau mười năm xa cách và đứng lặng trước cổng."}]}
        lengths = {"Lan về nhà.": 1.0, "Câu vừa đủ dài cho cảnh này.": 9.0, "Minh đợi.": 1.0}
        measure = lambda items: [lengths.get(c["text"], 9.0) for c in items]
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(fit.review_ai, "write_cli", writer):
            cues, new, changed, problem = fit.adjust(Path(tmp), "codex", {}, self.cues(), measure(self.cues()),
                                                     self.slots, [0, 1], "", measure, lambda **e: None)
            self.assertIsNone(problem)
            self.assertEqual(changed, {0})
            self.assertEqual(cues[2]["text"], "Minh đợi.")  # edited by hand: not in the editable set
            self.assertIn('"words": 28', asked[0])
            # A rerun reads the cached answer instead of asking again.
            fit.adjust(Path(tmp), "codex", {}, self.cues(), measure(self.cues()),
                       self.slots, [0, 1], "", measure, lambda **e: None)
            self.assertEqual(len(asked), 1)

    def test_failed_rewrite_keeps_current_lines(self):
        def writer(name, prompt, spec):
            return {"lines": []}
        measure = lambda items: [1.0] * len(items)
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(fit.review_ai, "write_cli", writer):
            cues, _, changed, problem = fit.adjust(Path(tmp), "claude", {}, self.cues(), [1.0] * 3,
                                                   self.slots, [0, 1, 2], "", measure, lambda **e: None)
        self.assertEqual(cues, self.cues())
        self.assertFalse(changed)
        self.assertIn("Chưa chỉnh", problem)

    def test_prompt_asks_for_enough_words(self):
        self.assertEqual(review_script.word_budget(10), 31)
        self.assertEqual(review_script.word_budget(10, 10), 34)
        prompt = review_script.prompt_for(self.slots, [], {"style": "Kể chuyện"})
        self.assertIn('"words":31', prompt)
        self.assertNotIn("1,7 đến 2,1", prompt)



class CaptionTests(unittest.TestCase):
    def test_no_tiny_trailing_subtitle(self):
        import intelligence
        text = "Không nói thêm lời nào, Lan bước lên căn gác tối mà cả nhà đã khóa từ đêm ấy."
        srt = intelligence.caption_text([{"start": 0, "end": 5.6, "text": text}])
        blocks = [b.splitlines()[2:] for b in srt.strip().split("\n\n")]
        self.assertTrue(all(len(" ".join(rows).split()) >= 3 for rows in blocks))
        self.assertEqual(" ".join(" ".join(rows) for rows in blocks), text)



class QuoteSwitchTests(unittest.TestCase):
    def test_quotes_only_when_switched_on(self):
        for flag, expected in ((False, False), (True, True)):
            slots = [{"start": i * 10, "end": (i + 1) * 10, "choices": [{"source": 100 * i, "text": "", "score": 1}]}
                     for i in range(7)]
            lines = [{"choice": 0, "role": "dẫn", "text": f"Câu {i}"} for i in range(7)]
            cuts, _ = timeline.sequence(slots, lines)
            cues = [{"start": i * 10, "end": (i + 1) * 10, "text": f"Câu {i}", "role": "dẫn"} for i in range(7)]
            transcript = [{"start": 100 * i + 4, "end": 100 * i + 7, "text": "Anh không được đi đâu cả."} for i in range(7)]
            with tempfile.TemporaryDirectory() as tmp, \
                    mock.patch.object(movie_review.narration, "measure", return_value=[3.0] * 7):
                req = {"voiceover": True, "minutes": 1, "provider": "local", "voiceFirst": True,
                       "duck": True, "originalQuotes": flag}
                *_, quotes, notes = movie_review.pace(Path(tmp), req, {"lines": lines}, slots, cuts, cues, cues,
                                                      transcript, [[0, 1, 30]] * 2000, 1000, True, None,
                                                      Path(tmp), lambda s: None, lambda **e: None)
            self.assertEqual(bool(quotes), expected)



class SpeedTests(unittest.TestCase):
    def test_report_lists_slowest_steps_first(self):
        import quality
        with tempfile.TemporaryDirectory() as tmp:
            quality.report(Path(tmp), [], None, False, [("Phân tích", 120), ("Nhận dạng lời thoại", 1800), ("Nhanh", .2)])
            text = (Path(tmp) / "quality.txt").read_text()
        self.assertLess(text.index("Nhận dạng lời thoại"), text.index("Phân tích"))
        self.assertNotIn("Nhanh", text)
        self.assertIn("tổng 32.0 phút", text)



class WhisperBackendTests(unittest.TestCase):
    def test_apple_silicon_uses_mlx_for_big_models_only(self):
        import intelligence
        with mock.patch("platform.machine", return_value="arm64"), mock.patch.dict(sys.modules, {"mlx_whisper": mock.Mock()}):
            self.assertEqual(intelligence.mlx_repo("turbo"), "mlx-community/whisper-large-v3-turbo")
            self.assertEqual(intelligence.mlx_repo("small"), "mlx-community/whisper-small-mlx")
            self.assertIsNone(intelligence.mlx_repo("base"))
            self.assertIsNone(intelligence.mlx_repo("tiny"))
        with mock.patch("platform.machine", return_value="x86_64"), mock.patch.dict(sys.modules, {"mlx_whisper": mock.Mock()}):
            self.assertIsNone(intelligence.mlx_repo("turbo"))
        with mock.patch("platform.machine", return_value="arm64"), mock.patch.dict(sys.modules, {"mlx_whisper": None}):
            self.assertIsNone(intelligence.mlx_repo("turbo"))  # library missing: fall back to openai-whisper

    def test_mlx_result_has_the_same_shape(self):
        import intelligence
        fake = mock.Mock()
        fake.transcribe.return_value = {"segments": [{"start": 0, "end": 2, "text": " Xin chào "},
                                                      {"start": 2, "end": 2, "text": "bỏ"}, {"start": 2, "end": 3, "text": " "}]}
        with mock.patch.dict(sys.modules, {"mlx_whisper": fake}):
            self.assertEqual(intelligence.recognize("mlx-community/x", "a.wav"), [{"start": 0, "end": 2, "text": "Xin chào"}])


if __name__ == "__main__":
    unittest.main()
