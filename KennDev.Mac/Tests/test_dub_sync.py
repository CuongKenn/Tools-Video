from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
import dub_sync
import dubbing
import narration


class DubbingTimingTests(unittest.TestCase):
    def test_audio_only_tail_uses_previous_picture_and_keeps_narration_time(self):
        spans = [(1208, 1210, 2), (1210, 1210.02322, 1.6)]
        self.assertEqual(dubbing.merge_short_spans(spans), [(1208, 1210.02322, 3.6)])

    def test_short_leading_span_joins_next_scene(self):
        spans = [(0, .02, .02), (.02, 2, 2.1), (2, 4, 2)]
        self.assertEqual(dubbing.merge_short_spans(spans), [(0, 2, 2.12), (2, 4, 2)])

    def test_long_sentence_borrows_next_pause_without_drift(self):
        cues = dubbing.parse("Một\nHai\nBa", 6, 2)
        planned, extras, edits = dub_sync.prepare(cues, 6, [2.6, 1, 1], {}, None, None)
        self.assertEqual(extras, [0, 0, 0])
        self.assertEqual(planned[0]["end"], planned[1]["start"])
        self.assertTrue(2 < planned[1]["start"] <= 2.5)
        self.assertEqual(planned[2]["start"], 4)
        self.assertEqual(cues[1]["start"], 2)

    def test_borrows_only_following_gaps_and_preserves_script(self):
        cues = dubbing.parse("1\n00:00:01,000 --> 00:00:02,500\nXin chào.\n\n"
                             "2\n00:00:04,000 --> 00:00:04,800\nHẹn gặp lại.", 7, 3)
        planned, extras, edits = dub_sync.prepare(cues, 7, [2.9, 3], {}, None, None)
        self.assertEqual([c["end"] for c in cues], [2.5, 4.8])
        self.assertEqual([(c["start"], c["end"]) for c in planned], [(1, 4), (4, 7)])
        self.assertEqual(extras, [0, 0])
        self.assertEqual(edits, 0)

    def test_uses_voice_before_slowing_only_the_crowded_scene(self):
        cues = dubbing.parse("Một\nHai\nBa", 9, 3)
        lengths = [3.1, 3.3, 1.5]
        extras, crowded = dub_sync.timing(cues, lengths)
        self.assertEqual(crowded, [])
        self.assertEqual(extras[0], 0)
        self.assertGreater(extras[1], 0)
        self.assertEqual(extras[2], 0)
        window = 3 + extras[1]
        self.assertGreaterEqual(3 / window, .95)
        self.assertLessEqual(lengths[1] / (window * narration.FIT_MARGIN), 1.10)

    def test_sample_boundary_for_rewriting(self):
        cues = dubbing.parse("[00:00 - 00:01.900] Một\n[00:01.900 - 00:03.800] Hai", 4, 3)
        maximum = 2 * 1.10 * narration.FIT_MARGIN
        extras, crowded = dub_sync.timing(cues, [maximum, maximum + 1 / narration.RATE])
        self.assertAlmostEqual(extras[0], .1)
        self.assertEqual(crowded, [1])

    def test_modes_and_legacy_requests(self):
        for mode in ("smart", "video", "voice"):
            self.assertEqual(dubbing.sync_mode({"syncMode": mode}), mode)
        self.assertEqual(dubbing.sync_mode({"stretch": True}), "voice")
        self.assertEqual(dubbing.sync_mode({"stretch": False}), "video")
        with self.assertRaises(ValueError):
            dubbing.sync_mode({"syncMode": "unknown"})


class ShortenedLinesTests(unittest.TestCase):
    def test_read_split_sentence_once_and_keep_original_indices(self):
        original = dubbing.parse("[00:00 - 00:02] Khi trời vừa sáng,.\n"
                                 "[00:02 - 00:04] Minh đã lên đường.\n"
                                 "[00:04 - 00:06] Mẹ ra tận ngõ.", 6, 2)
        phrases = dubbing.reading_phrases(original)
        self.assertEqual([p["scriptIndex"] for p in phrases], [1, 3])
        self.assertEqual(phrases[0]["text"], "Khi trời vừa sáng, Minh đã lên đường.")
        self.assertEqual((phrases[0]["start"], phrases[0]["end"]), (0, 4))
        self.assertEqual(original[0]["end"], 2)

    def test_respects_pauses_speaker_changes_and_finished_sentences(self):
        for first, second, start in [("Cậu về rồi.", "mẹ mỉm cười.", 2),
                                     ("Vừa lúc ấy,", "mẹ bước vào.", 3),
                                     ("Cậu lên tiếng:", "– Mẹ ơi!", 2),
                                     ("Vừa lúc ấy,", "mẹ bước vào.", 2.1)]:
            end = 11 if start == 2.1 else 5
            cues = [dict(text=first, start=0, end=2), dict(text=second, start=start, end=end)]
            self.assertEqual(len(dubbing.reading_phrases(cues)), 2)

    def test_soft_target_and_clipped_rewrite(self):
        line = "Vậy mà cậu vẫn đợi mẹ ngoài sân ga."
        target = dub_sync.word_target(line, line, 3, 4)
        self.assertEqual(target, 7)
        with self.assertRaises(ValueError):
            dub_sync.check_rewrite(line, "Cậu đợi mẹ.", set(), 1, target)
        dub_sync.check_rewrite(line, "Vậy mà cậu vẫn đợi mẹ.", set(), 1, target)
        with self.assertRaises(ValueError):
            dub_sync.check_rewrite("Mẹ về rồi sao?", "Mẹ đã về.", set(), 1)

    def test_time_phrase_does_not_hide_a_real_negation(self):
        dub_sync.check_rewrite("Chẳng bao lâu, qua ô cửa bên cánh máy bay,",
                               "Ít lâu sau, qua cửa cạnh cánh máy bay,", set(), 232)
        with self.assertRaisesRegex(ValueError, "Câu 232"):
            dub_sync.check_rewrite("Chẳng bao lâu, anh chẳng thấy gì.",
                                   "Ít lâu sau, anh thấy.", set(), 232)

    def test_rejects_changes_to_detected_names_numbers_and_negation(self):
        text = "Minh vẫn chưa về nhà lúc 17:30."
        names = dub_sync.name_tokens([{"text": "Mẹ đợi Minh."}, {"text": text}])
        dub_sync.check_rewrite(text, "17:30, Minh chưa về.", names, 2)
        for revised in ("17:30, Nam chưa về.", "17:30, Minh về.", "17:35, Minh chưa về."):
            with self.subTest(revised=revised), self.assertRaisesRegex(ValueError, "Câu 2"):
                dub_sync.check_rewrite(text, revised, names, 2)

    def test_assigns_only_requested_indices_even_out_of_order(self):
        rows = [{"index": 2}, {"index": 5}]
        result = {"lines": [{"index": 5, "text": "  Minh về nhà. "}, {"index": 2, "text": "Trời tối."}]}
        self.assertEqual(dub_sync.parse_lines(result, rows), {2: "Trời tối.", 5: "Minh về nhà."})

    def test_rejects_missing_duplicate_empty_or_unrequested_lines(self):
        rows = [{"index": 2}, {"index": 5}]
        first = {"index": 2, "text": "Trời tối."}
        for lines in ([first], [first, first], [first, {"index": 5, "text": " "}],
                      [first, {"index": 1, "text": "Câu khác."}], [first, None]):
            with self.subTest(lines=lines), self.assertRaises(ValueError):
                dub_sync.parse_lines({"lines": lines}, rows)


if __name__ == "__main__":
    unittest.main()
