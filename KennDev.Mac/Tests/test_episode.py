import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Worker"))
from downloads import episode_source, media_args


class EpisodeTests(unittest.TestCase):
    def page(self, link):
        episode = {"id": 79946, "slug": "tap-4", "type": "m3u8", "link": link}
        payload = json.dumps({"episode": episode})
        return ('<div aria-label="100 Ngày Lừa Dối - 04" class="pm-art-player"></div>'
                + ''.join('<script>self.__next_f.push(' + json.dumps([1, chunk]) + ')</script>'
                          for chunk in [payload[:9], payload[9:]]))

    def test_episode_matches_slug_and_title(self):
        link = "https://video.example.org/04/index.m3u8?quality=hd"
        self.assertEqual(episode_source(self.page(link), "tap-4"), (link, "100 Ngày Lừa Dối - 04", "79946"))
        with self.assertRaises(ValueError):
            episode_source(self.page(link), "tap-5")

    def test_no_arbitrary_embed_or_local_link(self):
        for link in ["file:///tmp/clip.m3u8", "https://player.example/?url=a.m3u8", "http://localhost/a.m3u8"]:
            with self.assertRaises(ValueError):
                episode_source(self.page(link), "tap-4")

    def test_other_hosts_unchanged(self):
        url = "https://example.org/abc/tap-4"
        self.assertEqual(media_args(url), ["--", url])

    def test_saved_page_must_match_the_movie(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "episode.html"
            path.write_text(self.page("https://video.example.org/04/index.m3u8"))
            with self.assertRaisesRegex(ValueError, "không khớp"):
                media_args("https://phimmoiz.cfd/other-film/tap-4", path)
