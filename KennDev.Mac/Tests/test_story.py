import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))

import narration
import quality
from review_script import character_aliases, character_warnings, normalize_character_names
import story
import timeline


class StudioTests(unittest.TestCase):
    def test_confirmed_names_keep_existing_canonical_spelling(self):
        aliases = character_aliases("Philip = Yoo Philip\nNhi Ga Khiung = Lee Ga-gyeong\nGhi chú về vai")
        original = [{"start": 0, "end": 10, "text": "Philip gặp Nhi Ga Khiung và Yoo Philip.", "speaker": "Philip"}]
        updated = normalize_character_names(original, aliases)
        self.assertEqual(updated[0]["text"], "Yoo Philip gặp Lee Ga-gyeong và Yoo Philip.")
        self.assertEqual(updated[0]["speaker"], "Yoo Philip")
        self.assertEqual(normalize_character_names(updated, aliases), updated)
        self.assertEqual(updated[0]["end"], original[0]["end"])

    def test_generic_reference_is_flagged_not_assigned(self):
        with self.assertRaises(ValueError):
            character_aliases("người phụ nữ = Yoo So-ran")
        with self.assertRaises(ValueError):
            character_aliases("Philip = Yoo Philip\nPhilip = Sato Hideo")
        warning, = character_warnings([{"start": 70, "text": "Người phụ nữ đi ra."}])
        self.assertIn("00:01:10,000", warning)

    def setUp(self):
        self.slots = [{"start": 0, "end": 10, "choices": [
            {"source": 0, "score": 3, "text": "Lan lật bức tranh."},
            {"source": 12, "score": 2, "text": "Lan nhìn vào tủ."}]}]
        self.lines = [{"speaker": "Lan", "emotion": "hồi hộp", "role": "nữ",
                       "choice": 0, "text": "Có ai thấy chìa khóa không?"}]

    def test_manual_choice_only_replaces_video(self):
        base, original = timeline.sequence(self.slots, self.lines)
        changed, cues = timeline.sequence(self.slots, self.lines, {"0": 1})
        self.assertEqual(cues, original)
        self.assertEqual(changed[0]["source"], 12)
        self.assertEqual(base[0]["source"], 0)
        self.assertEqual(changed[0]["end"], base[0]["end"])
        with self.assertRaises(ValueError):
            timeline.sequence(self.slots, self.lines, {"0": -1})

    def test_edit_preserves_character_and_emotion(self):
        _, cues = timeline.sequence(self.slots, self.lines)
        edited = timeline.cast([{"start": 0, "end": 10, "text": "Có ai ở đó?"}], cues)[0]
        self.assertEqual((edited["speaker"], edited["emotion"], edited["role"]), ("Lan", "hồi hộp", "nữ"))
        self.assertEqual(narration.delivery(edited, {"rate": 0, "expressive": True})[0], 5)
        self.assertEqual(narration.delivery(edited, {"rate": 0, "expressive": False})[0], 0)
        self.assertEqual(narration.delivery(edited, {"rate": 50, "expressive": True})[0], 50)

    def test_limit_requires_quota_evidence(self):
        self.assertTrue(story.is_limit("You've hit your limit"))
        self.assertTrue(story.is_limit("usage_limit_reached"))
        for reason in ("timeout", "invalid api key", "not logged in", "connection lost"):
            self.assertFalse(story.is_limit(reason))

    def test_preflight_detects_repeated_frames_and_dialogue(self):
        cuts = [{"start": 0, "end": 10, "source": 0}, {"start": 10, "end": 20, "source": 15}]
        cues = [dict(cut, text="Cùng một câu") for cut in cuts]
        issues = quality.preflight(cuts, cues, [[0, 54, 10]] * 50)
        self.assertEqual(len(issues), 2)
        cuts[1]["start"] = 11
        with self.assertRaises(ValueError):
            quality.preflight(cuts, cues, [[0, 54, 10]] * 50)

    def test_feature_opening_fits_ten_seconds(self):
        slots = timeline.storyboard(7200, 1200, [[1, 42, 10]] * 14400, [])
        self.assertEqual(slots[0]["start"], 0)
        self.assertEqual(slots[0]["end"], 10)
        self.assertEqual(slots[-1]["end"], 1200)
        self.assertIn("10.00", story.instructions(slots))
