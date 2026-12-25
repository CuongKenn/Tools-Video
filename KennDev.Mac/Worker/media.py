"""FFmpeg operations run in a private working directory, with separate input arguments."""
import json
import math
from pathlib import Path
import re
import shutil
import subprocess

import intelligence
import narration

PRESETS = {
    "1080p": (1920, 1080, "medium", 20),
    "4K": (3840, 2160, "fast", 18),
    "TikTok": (1080, 1920, "fast", 23),
    "Instagram": (1080, 1080, "fast", 23),
    "Facebook": (1280, 720, "fast", 23),
    "Preview": (854, 480, "ultrafast", 28),
}
FILTERS = {
    "B/W": "hue=s=0",
    "Sepia": "colorchannelmixer=.393:.769:.189:0:.349:.686:.168:0:.272:.534:.131",
    "Vintage": "curves=vintage",
    "Dramatic": "eq=contrast=1.3:brightness=-0.05:saturation=1.2",
    "Warm": "colorbalance=rs=.3:gs=.1:bs=-.2:rm=.2:gm=.05:bm=-.1",
    "Cool": "colorbalance=rs=-.2:gs=.05:bs=.3:rm=-.1:gm=.02:bm=.2",
}


def run(*args, cwd=None):
    result = subprocess.run(["ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-n", *args],
                            text=True, capture_output=True, cwd=cwd)
    if result.returncode:
        raise RuntimeError(result.stderr[-1600:] or "FFmpeg đã dừng.")
    return result.stderr


def probe(path):
    result = subprocess.run(["ffprobe", "-v", "error", "-show_streams", "-show_format",
                             "-of", "json", path], text=True, capture_output=True)
    if result.returncode:
        raise ValueError(result.stderr[-1000:])
    data = json.loads(result.stdout)
    streams = data["streams"]
    video = next((s for s in streams if s["codec_type"] == "video"
                  and not s.get("disposition", {}).get("attached_pic")), None)
    if not video:
        raise ValueError(f"Không tìm thấy hình ảnh trong {path.name}.")
    duration = float(data["format"].get("duration") or video.get("duration") or 0)
    if duration <= 0 or not math.isfinite(duration):
        raise ValueError("Không xác định được thời lượng.")
    width, height = video["width"], video["height"]
    if any(abs(s.get("rotation", 0)) == 90 for s in video.get("side_data_list", [])):
        width, height = height, width
    return duration, width, height, any(s["codec_type"] == "audio" for s in streams)


def fit(width, height):
    if not all(2 <= n <= 8192 and n % 2 == 0 for n in (width, height)):
        raise ValueError("Chiều rộng và chiều cao phải là số chẵn từ 2 đến 8192.")
    return (f"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2,"
            f"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1")


def encode(output, *args, preset="veryfast", crf=20):
    run(*args, "-c:v", "libx264", "-preset", preset, "-crf", str(crf), "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output)


def clip(source, start, end, output):
    encode(output, "-ss", str(start), "-i", source, "-t", str(end - start),
           "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2")


def concatenate(parts, output):
    Path("parts.txt").write_text("".join(f"file '{part.name}'\n" for part in parts))
    run("-f", "concat", "-safe", "1", "-i", "parts.txt", "-c", "copy", "-movflags", "+faststart", output)


def merge(paths, work, output, send):
    if len(paths) < 2:
        raise ValueError("Chọn thêm video để ghép.")
    info = [probe(path) for path in paths]
    _, width, height, _ = info[0]
    include_sound = any(item[3] for item in info)
    parts = []
    for i, (path, (duration, _, _, audio)) in enumerate(zip(paths, info)):
        send(status=f"Chuẩn hóa đoạn {i + 1}/{len(paths)}")
        part = work / f"part-{i}.mp4"
        args = ["-i", path]
        if include_sound and not audio:
            args += ["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"]
        if include_sound:
            args += ["-af", "apad", "-ar", "48000", "-ac", "2"]
        encode(part, *args, "-t", str(duration), "-vf", fit(width + width % 2, height + height % 2) + ",fps=30")
        parts.append(part)
    concatenate(parts, output)


def reel(source, ranges, work, output, send):
    parts = []
    for i, (start, end) in enumerate(ranges):
        send(status=f"Cắt đoạn {i + 1}/{len(ranges)}")
        part = work / f"cut-{i}.mp4"
        clip(source, start, end, part)
        parts.append(part)
    if not parts:
        raise ValueError("Không có đoạn phù hợp để ghép.")
    concatenate(parts, output)


def audible(source, duration):
    log = run("-loglevel", "info", "-i", source, "-vn", "-af", "silencedetect=n=-30dB:d=0.5", "-f", "null", "-")
    cursor = 0
    ranges = []
    for event, value in re.findall(r"silence_(start|end): ([-\d.e+]+)", log):
        if event == "start" and float(value) - cursor > 0.08:
            ranges.append((cursor, min(duration, float(value) + 0.04)))
        elif event == "end":
            cursor = max(0, float(value) - 0.04)
    if duration - cursor > 0.08:
        ranges.append((cursor, duration))
    if not ranges:
        raise ValueError("Cả video đều im lặng.")
    return ranges


def export(source, output, profile):
    width, height, preset, crf = PRESETS[profile]
    encode(output, "-i", source, "-vf", fit(width, height), preset=preset, crf=crf)


def watermark(source, logo, output):
    graph = "[1:v]scale=120:-1,format=rgba,colorchannelmixer=aa=0.8[logo];[0:v][logo]overlay=W-w-16:H-h-16"
    encode(output, "-i", source, "-i", logo, "-filter_complex", graph)


def captions(source, subtitle, output):
    # Fixed local names keep arbitrary user paths outside FFmpeg's filter expression language.
    local = Path("captions" + subtitle.suffix.lower())
    if local.suffix not in (".srt", ".ass", ".ssa", ".vtt"):
        raise ValueError("Chọn phụ đề SRT, ASS, SSA hoặc VTT.")
    shutil.copyfile(subtitle, local)
    encode(output, "-i", source, "-vf", f"subtitles={local.name}:force_style='FontName=Arial'")


def sound(source, audio, output, duration, mix=False, volume=0.2, duck=False, has_audio=True):
    args = ["-i", source]
    if mix:
        args += ["-stream_loop", "-1"]
    args += ["-i", audio]
    if mix and has_audio:
        graph = f"[1:a]volume={volume}[music];"
        if duck:
            graph += ("[0:a]asplit[original][voice];[music][voice]sidechaincompress="
                      "threshold=0.03:ratio=8:attack=20:release=500[soft];[original][soft]")
        else:
            graph += "[0:a][music]"
        graph += "amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[mixed]"
        args += ["-filter_complex", graph, "-map", "0:v:0", "-map", "[mixed]"]
    else:
        args += ["-map", "0:v:0", "-map", "1:a:0", "-af", f"volume={volume}" if mix else "apad"]
    run(*args, "-c:v", "copy", "-c:a", "aac", "-t", str(duration), output)


def background_level(loud):
    """Film sound sits at 40% under narration and returns to full volume for original lines."""
    if not loud:
        return "volume=0.40"
    windows = "+".join(f"between(t,{a:.3f},{b:.3f})" for a, b in loud)
    return f"volume='0.40+0.60*gt({windows},0)':eval=frame"


def final_export(source, req, output, send, *, subtitle=None, voice=None, audio=True, duration=None, loud=()):
    width, height, preset, crf = PRESETS[req["preset"]]
    args = ["-i", source]
    filters = []
    video = "[0:v]"
    if req.get("logo"):
        args.extend(["-i", req["logo"]])
        filters.append("[1:v]scale=120:-1,format=rgba,colorchannelmixer=aa=0.8[logo]")
        filters.append(video + "[logo]overlay=W-w-16:H-h-16[marked]")
        video = "[marked]"
    if subtitle:
        shutil.copyfile(subtitle, "captions.srt")
        filters.append(video + fit(width, height) + "[scaled]")
        style = "FontName=Arial,FontSize=18,Bold=1,BorderStyle=1,Outline=2,Shadow=1,MarginV=18"
        filters.append(f"[scaled]subtitles=captions.srt:force_style='{style}'[picture]")
    else:
        filters.append(video + fit(width, height) + "[picture]")
    audio_map = "0:a:0?"
    if voice:
        idx = 2 if req.get("logo") else 1
        args.extend(["-i", voice])
        audio_map = f"{idx}:a:0"
        if audio and req.get("duck"):
            filters.extend([f"[{idx}:a]asplit[control][narration]",
                            f"[0:a]{background_level(loud)}[background]",
                            "[background][control]sidechaincompress=threshold=0.015:ratio=12:attack=8:release=400[quiet]",
                            "[narration][quiet]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95:latency=1[mix]"])
            audio_map = "[mix]"
    args.extend(["-filter_complex", ";".join(filters), "-map", "[picture]", "-map", audio_map])
    if duration:
        args.extend(["-t", str(duration)])
    send(status="Xuất video · ghép âm thanh, phụ đề và logo")
    if req.get("hardware"):
        from review_store import staging
        try:
            send(status="Xuất video bằng VideoToolbox")
            with staging(output) as partial:
                bitrate = "30M" if width >= 3840 else "10M" if height >= 1080 else "4M"
                run(*args, "-c:v", "h264_videotoolbox", "-b:v", bitrate, "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partial)
            return
        except RuntimeError as error:
            if "videotoolbox" not in str(error).lower() and "encoder" not in str(error).lower():
                raise
            send(status="VideoToolbox không khả dụng · chuyển sang CPU")
    encode(output, *args, preset=preset, crf=crf)


def review(source, duration, req, work, output, send):
    ranges = intelligence.highlights(source, duration, req, send)
    current = work / "reel.mp4"
    reel(source, ranges, work, current, send)
    voice = subtitle = None
    length, _, _, audio = probe(current)
    if req["voiceover"] or req["subtitles"]:
        from timeline import parse_srt, remap
        _, transcript = intelligence.transcribe(current, req, send)
        cues = remap([{"start": 0, "end": length, "source": 0}],
                     parse_srt(transcript.read_text(encoding="utf-8"), length))
        if req["subtitles"]:
            subtitle = transcript
        if req["voiceover"]:
            voice = work / "voice.wav"
            narration.render(cues, length, req, work / "voices", voice, send)
    final_export(current, req, output, send, subtitle=subtitle, voice=voice, audio=audio, duration=length)


def process(req, work, send):
    action = req["action"]
    if action == "speak":
        output = work / "Lời đọc.mp3"
        intelligence.speak(req["text"], output, req, send)
        return [output]
    source = Path(req["source"])
    if not source.is_file():
        raise ValueError("Chọn tệp nguồn.")
    if action == "transcribe":
        text, srt = intelligence.transcribe(source, req, send)
        send(text=text)
        return [srt] if req["subtitles"] else []
    duration, width, height, audio = probe(source)
    send(status=f"{source.name} · {width} × {height} · {duration:.1f} giây")
    if not audio and action in ("silence", "extractAudio", "autoCaptions"):
        raise ValueError("Video không có âm thanh.")
    output = work / f"{source.stem[:65]}-{action}.mp4"
    if action == "trim":
        start, end = float(req["start"]), float(req["end"] or duration)
        if not 0 <= start < end <= duration + 0.001:
            raise ValueError(f"Khoảng cắt phải nằm trong 0 – {duration:.2f} giây.")
        clip(source, start, end, output)
    elif action == "merge":
        merge([source] + [Path(p) for p in req["parts"]], work, output, send)
    elif action == "speed":
        speed = req["speed"]
        filters = ["-vf", f"setpts=PTS/{speed}"]
        if audio:
            filters += ["-af", f"atempo={math.sqrt(speed)},atempo={math.sqrt(speed)}"]
        encode(output, "-i", source, *filters)
    elif action == "resize":
        encode(output, "-i", source, "-vf", fit(int(req["width"]), int(req["height"])))
    elif action == "filter":
        encode(output, "-i", source, "-vf", FILTERS[req["filter"]])
    elif action == "text":
        if not req["text"].strip():
            raise ValueError("Nhập chữ cần chèn.")
        Path("overlay.txt").write_text(req["text"], encoding="utf-8")
        encode(output, "-i", source, "-vf",
               "drawtext=fontfile=/System/Library/Fonts/Supplemental/Arial.ttf:textfile=overlay.txt:"
               "expansion=none:fontcolor=white:fontsize=h/18:borderw=2:x=(w-text_w)/2:y=h*0.85-text_h")
    elif action == "logo":
        watermark(source, req["extra"], output)
    elif action in ("captions", "autoCaptions"):
        subtitle = Path(req["extra"]) if action == "captions" else intelligence.transcribe(source, req, send)[1]
        captions(source, subtitle, output)
    elif action in ("mix", "duck", "replace"):
        sound(source, req["extra"], output, duration, mix=action != "replace",
              volume=req["volume"], duck=action == "duck", has_audio=audio)
    elif action == "extractAudio":
        output = output.with_suffix(".mp3")
        run("-i", source, "-vn", "-c:a", "libmp3lame", "-q:a", "2", output)
    elif action == "silence":
        send(status="Tìm khoảng im lặng")
        reel(source, audible(source, duration), work, output, send)
    elif action == "export":
        export(source, output, req["preset"])
    elif action == "review":
        review(source, duration, req, work, output, send)
    elif action in ("scenes", "highlights", "extract"):
        if action == "extract":
            files = []
            for i, (start, end) in enumerate(req["ranges"], 1):
                send(status=f"Đang trích đoạn {i}/{len(req['ranges'])}")
                part = work / f"{source.stem[:65]}-{i:03}.mp4"
                clip(source, start, end, part)
                files.append(part)
            return files
        ranges = (intelligence.scenes(source, duration, send) if action == "scenes"
                  else intelligence.highlights(source, duration, req, send))
        send(ranges=ranges)
        return []
    else:
        raise ValueError("Thao tác không hợp lệ.")
    return [output]
