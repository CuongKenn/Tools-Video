"""Timed narration for a single movie, with optional picture retiming."""
from pathlib import Path
import re
import subprocess

import dub_sync
import intelligence
import media
import narration
import timeline


def parse(text, duration, interval):
    text = text.strip("\ufeff \r\n\t")
    if not text:
        raise ValueError("Nhập kịch bản trước khi lồng tiếng.")
    if "-->" in text:
        return timeline.parse_srt(text, duration, strict=True)
    rows = [line.strip() for line in text.splitlines() if line.strip()]
    stamp = r"(?:(\d+):)?(\d{1,2}):([0-5]\d(?:[.,]\d{1,3})?)"
    pattern = re.compile(rf"^\[?{stamp}\s*[-–]\s*{stamp}\]?\s*:?\s*(.*)$")
    cues = []
    for line in rows:
        match = pattern.match(line)
        if match:
            h, m, s, eh, em, es, words = match.groups()
            start = int(h or 0) * 3600 + int(m) * 60 + float(s.replace(",", "."))
            end = int(eh or 0) * 3600 + int(em) * 60 + float(es.replace(",", "."))
            cues.append(dict(start=start, end=end, text=words))
        elif re.match(r"^\[?\d+:\d+", line):
            raise ValueError(f"Mốc thời gian không hợp lệ: {line[:60]}")
        elif cues:
            cues[-1]["text"] += " " + line
    if cues:
        if not pattern.match(rows[0]):
            raise ValueError("Kiểm tra phần chữ trước mốc thời gian đầu tiên.")
        return timeline.parse_srt(intelligence.srt_text(cues), duration, strict=True)
    return [dict(start=i * interval, end=(i + 1) * interval, text=line) for i, line in enumerate(rows)]


def density_report(cues):
    crowded = [str(i) for i, cue in enumerate(cues, 1)
               if len(cue["text"].split()) > (cue["end"] - cue["start"]) * 3]
    return "Câu vượt 3 từ/giây: " + ", ".join(crowded) if crowded else "Tất cả câu đạt tối đa 3 từ/giây."


def smooth_script(cues):
    for cue in cues:
        words = re.sub(r"\s+([,.;:!?])", r"\1", " ".join(cue["text"].split()))
        cue["text"] = words if words.endswith((".", ",", ";", ":", "?", "!", "…", "”", '"')) else words + "."


def reading_phrases(cues):
    """Keep a short sentence split across subtitle boundaries in one TTS call."""
    phrases = []
    for index, cue in enumerate(cues, 1):
        text = re.sub(r"([,;:])\.$", r"\1", cue["text"].strip())
        if phrases:
            prev = phrases[-1]
            continuation = prev["text"].endswith((",", ";", ":")) or (
                prev["text"][-1].isalnum() and text[0].islower())
            if (continuation and cue["start"] - prev["end"] <= .15
                    and cue["end"] - prev["start"] <= 8
                    and text[0].isalnum() and prev["text"][0].isalnum()):
                prev.update(text=prev["text"] + " " + text, end=cue["end"])
                continue
        phrases.append(dict(cue, text=text, scriptIndex=index))
    return phrases


def edit(cues, operation, interval, send):
    if operation == "density":
        send(review=density_report(cues), summary="Đã soát mật độ lời đọc.")
        return
    if operation == "smooth":
        smooth_script(cues)
    elif operation == "retime":
        for index, cue in enumerate(cues):
            cue.update(start=index * interval, end=(index + 1) * interval)
    send(text=intelligence.srt_text(cues), summary="Đã cập nhật kịch bản.")


def merge_short_spans(spans):
    """A tiny edit can contain only audio between two video frames."""
    merged = []
    for start, end, length in spans:
        if merged and (end - start < .1 or merged[-1][1] - merged[-1][0] < .1):
            start, _, previous_length = merged.pop()
            length += previous_length
        merged.append((start, end, length))
    return merged


def stretch(source, duration, cues, extras, background, send, *, smart=False):
    # Group untouched ranges so only overlong speech causes an extra edit.
    cursor = offset = 0
    spans = []
    for cue, extra in zip(cues, extras, strict=True):
        start, end = cue["start"], cue["end"]
        if extra:
            if start > cursor:
                spans.append((cursor, start, start - cursor))
            spans.append((start, end, end - start + extra))
            cursor = end
        cue.update(start=start + offset, end=end + offset + extra)
        offset += extra
    if not spans:
        return ["-i", source], duration
    if duration > cursor:
        spans.append((cursor, duration, duration - cursor))
    spans = merge_short_spans(spans)
    lines = []
    for i, (start, end, length) in enumerate(spans):
        send(status=f"Khớp hình với lời đọc · {i+1}/{len(spans)}", cutProgress=.45 + .35 * i / len(spans))
        part = f"part-{i}.mkv"
        factor = length / (end - start)
        if smart:
            # tpad and apad fill only the residual time after the speed limit.
            factor = min(factor, 1 / dub_sync.MIN_VIDEO_SPEED)
        args = ["-ss", str(start), "-t", str(end - start), "-i", source, "-map", "0:V:0",
                "-vf", f"setpts=(PTS-STARTPTS)*{factor},fps=30,pad=ceil(iw/2)*2:ceil(ih/2)*2,tpad=stop_mode=clone:stop=-1",
                "-t", str(length), "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"]
        if background:
            tempo = 1 / factor
            effects = ["aresample=48000:async=1:first_pts=0"]
            while tempo < .5:
                effects.append("atempo=0.5")
                tempo *= 2
            effects.extend([f"atempo={tempo}", "apad"])
            args += ["-map", "0:a:0", "-af", ",".join(effects), "-c:a", "pcm_s16le", "-ac", "2"]
        media.run(*args, "-abort_on", "empty_output_stream", part)
        lines.append(f"file {part}\nduration {length:.6f}\n")
    Path("dub.txt").write_text("".join(lines))
    return ["-f", "concat", "-i", "dub.txt"], duration + offset


def sync_mode(req):
    mode = req.get("syncMode", "voice" if req.get("stretch") else "video")
    if mode not in ("smart", "voice", "video"):
        raise ValueError("Chế độ đồng bộ không hợp lệ.")
    return mode


def process(req, work, send):
    action = req["action"]
    gain = float(req.get("voiceVolume", 1))
    if not 0 <= gain <= 2:
        raise ValueError("Âm lượng giọng đọc phải từ 0 đến 200%.")
    voice_filter = f"volume={gain}" + (",alimiter=level=0:latency=1" if gain > 1 else "")
    if action == "previewVoice":
        intelligence.speak("Xin chào, đây là giọng đọc thuyết minh video của bạn.", work / "preview.mp3", req, send)
        preview = "preview.mp3"
        if gain != 1:
            media.run("-i", preview, "-af", voice_filter, "preview.wav")
            preview = "preview.wav"
        subprocess.run(["afplay", preview], check=True)
        return
    interval = req["interval"]
    if interval not in (2, 3, 5):
        raise ValueError("Chọn khoảng 2, 3 hoặc 5 giây.")
    cues = parse(req["text"], float("inf"), interval)
    if action == "editDubScript":
        return edit(cues, req["operation"], interval, send)
    source = Path(req["source"]).resolve()
    duration, _, _, audio = media.probe(source)
    if cues[-1]["end"] > duration + .001:
        raise ValueError(f"Kịch bản vượt thời lượng video ({intelligence.timestamp(duration)}). Hãy chỉnh mốc cuối.")
    volume = float(req["volume"])
    if not 0 <= volume <= 1:
        raise ValueError("Âm lượng gốc phải từ 0 đến 100%.")
    background = audio and volume > 0
    inputs = ["-i", source]
    if req.get("density"):
        send(review=density_report(cues))
    mode = sync_mode(req)
    if req.get("smooth"):
        if mode == "smart" and ("-->" in req["text"] or re.match(r"^\[?\d+:\d+", req["text"].strip())):
            cues = reading_phrases(cues)
        smooth_script(cues)
    cache = narration.dubbing_cache(req, work)
    narration.prefill(cues, req, cache, send)
    rewritten = 0
    if mode != "video":
        lengths = narration.measure(cues, req, cache, send, progress_end=.45)
        if mode == "smart":
            cues, extras, rewritten = dub_sync.prepare(cues, duration, lengths, req, cache, send)
        else:
            extras = [max(0, length / narration.FIT_MARGIN - (cue["end"] - cue["start"]))
                      for cue, length in zip(cues, lengths)]
        inputs, duration = stretch(source, duration, cues, extras, background, send, smart=mode == "smart")
    send(cutProgress=.8 if mode != "video" else .1)
    voice = work / "voice.wav"
    narration.render(cues, duration, req, cache, voice, send,
                     max_speed=dub_sync.MAX_VOICE_SPEED if mode == "smart" else None)
    send(status="Đang xuất video lồng tiếng…", cutProgress=.9)
    args = [*inputs, "-i", voice, "-map", "0:V:0"]
    if background:
        graph = (f"[0:a:0]volume={volume}[bg];[1:a]volume={gain}[speech];"
                 "[speech][bg]amix=inputs=2:duration=first:normalize=0,alimiter=latency=1[mix]")
        args += ["-filter_complex", graph, "-map", "[mix]"]
    else:
        args += ["-map", "1:a"]
        if gain != 1:
            args += ["-af", voice_filter]
    output = work / "Long-tieng.mp4"
    args += ["-t", str(duration), "-map_chapters", "-1"]
    if inputs[0] == "-f":
        media.run(*args, "-c:v", "copy", "-c:a", "aac", "-movflags", "+faststart", output)
    else:
        media.encode(output, *args, "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2")
    length, _, _, sound = media.probe(output)
    if not sound or abs(length - duration) > .15:
        raise ValueError("Thời lượng bản lồng tiếng bị lệch. Kiểm tra lại kịch bản.")
    if rewritten:
        send(summary=f"Đã lồng tiếng · Codex rút gọn {rewritten} câu trong bản đọc. Kịch bản gốc được giữ nguyên.")
    return output
