"""Chronological summaries on a 30 fps output clock."""
import json
import math
from pathlib import Path
import subprocess

import media
import movie_review
import timeline


def dialogue(source, duration, audio, work, send):
    subtitle = source.with_suffix(".srt")
    if subtitle.is_file():
        try:
            return timeline.parse_srt(subtitle.read_text(encoding="utf-8-sig"), duration)
        except (ValueError, OSError):
            send(status="Không đọc được SRT. Đang phân tích phim gốc…")
    if audio:
        return movie_review.transcribe(source, duration, work, {"model": "base"}, send)
    return []


def select_cuts(duration, frames, samples, cues):
    slots = timeline.storyboard(duration, frames / 30, samples, cues)
    cuts, _ = timeline.sequence(slots)
    # Reserve room for the remaining frames even when the target nearly fills the source.
    previous = cursor = 0
    available = max(frames, math.floor(duration * 30))
    for index, cut in enumerate(cuts, 1):
        end = round(index * frames / len(cuts))
        start = max(previous, min(round(cut["source"] * 30), available - frames + cursor))
        cut.update(source=start / 30, start=cursor / 30, end=end / 30)
        previous = start + end - cursor
        cursor = end
    return cuts


def render(source, cuts, audio, frames, output, work, send, retry):
    if retry:
        listing = movie_review.cut_list(source, cuts, audio, work, send)
        inputs = ["-f", "concat", "-i", listing]
        video = "fps=30"
        sound = "aresample=48000:async=1:first_pts=0"
    else:
        Path("input").symlink_to(source)
        listing = Path("summary.ffconcat")
        with listing.open("w") as stream:
            for cut in cuts:
                start = cut["source"]
                end = start + cut["end"] - cut["start"]
                stream.write(f"file input\ninpoint {start:.6f}\noutpoint {end:.6f}\n")
        inputs = ["-copyts", "-segment_time_metadata", "1", "-f", "concat", "-i", listing]
        video = "select=concatdec_select,fps=30:start_time=0"
        sound = "aselect=concatdec_select,aresample=48000:async=1:first_pts=0:min_hard_comp=0.001"
    video += f",pad=ceil(iw/2)*2:ceil(ih/2)*2,tpad=stop_mode=clone:stop_duration=0.1,trim=end_frame={frames}"
    args = [*inputs, "-map", "0:V:0", "-vf", video, "-map_metadata", "-1", "-map_chapters", "-1"]
    if audio:
        args += ["-map", "0:a:0", "-af", f"{sound},apad,atrim=end_sample={frames * 1600}", "-ac", "2"]
    else:
        args += ["-an"]
    media.encode(output, *args, "-abort_on", "empty_output_stream")


def valid(output, frames, audio):
    data = json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-show_streams", "-show_format", "-of", "json", output]))
    streams = data["streams"]
    video = next((s for s in streams if s["codec_type"] == "video"), {})
    return (int(video.get("nb_frames", 0)) == frames
            and any(s["codec_type"] == "audio" for s in streams) == audio
            and all(abs(float(item.get("duration", -1)) - frames / 30) <= 1 / 30
                    for item in [data["format"], *streams]))


def create(request, work, send):
    source = Path(request["source"]).resolve()
    duration, _, _, audio = media.probe(source)
    seconds = float(request["targetSeconds"])
    if not 0 < seconds <= duration or round(seconds * 30) < 1:
        raise ValueError(f"Chọn thời lượng dương, tối đa {duration / 60:.2f} phút.")
    frames = round(seconds * 30)
    keep_sound = audio and not request["mute"]
    send(status="Đang phân tích cảnh…", cutProgress=0.01)
    samples = timeline.sample(source, duration, send)
    send(status="Đang phân tích lời thoại…", cutProgress=0.3)
    cues = dialogue(source, duration, audio, work, send)
    send(status="Đang chọn cảnh theo mạch phim…", cutProgress=0.55)
    cuts = select_cuts(duration, frames, samples, cues)
    output = work / "Tom-tat.mp4"
    for retry in (False, True):
        send(status="Đang căn lại từng cảnh…" if retry else f"Đang ghép {len(cuts)} cảnh…",
             cutProgress=0.85 if retry else 0.6)
        try:
            render(source, cuts, keep_sound, frames, output, work, send, retry)
            if valid(output, frames, keep_sound):
                send(summary=f"Đã tạo bản tóm tắt · {frames / 30:g} giây")
                return output
        except (RuntimeError, OSError, subprocess.CalledProcessError):
            if retry:
                raise
        output.unlink(missing_ok=True)
    raise ValueError("Thời lượng hình hoặc tiếng vượt sai số một khung hình sau hai lần dựng.")
