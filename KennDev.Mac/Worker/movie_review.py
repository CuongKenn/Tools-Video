"""Durable Auto Review projects. The source stays in place, cache entries are immutable."""
import fcntl
from concurrent.futures import ThreadPoolExecutor
import math
import os
from pathlib import Path
import tempfile
import time

import artwork
import downloads
import fit
import review_ai
from review_script import character_aliases, character_warnings, normalize_character_names
import intelligence
import media
import narration
import quality
import timeline
from review_store import cached, identity, key, read, staging, write


def transcribe(source, duration, cache, req, send):
    parts, model = [], None
    for i in range(math.ceil(duration / 300)):
        path = cache / f"speech-{key(req['model'])}-{i}.json"
        offset = 300 * i
        if not path.is_file():
            if model is None:
                model = intelligence.load_whisper(req, send)
            send(status=f"Nhận dạng lời thoại · phần {i+1}/{math.ceil(duration/300)}")
            wav = Path(f"speech-{i}.wav")
            media.run("-ss", str(offset), "-i", source, "-t", "300", "-vn", "-ac", "1", "-ar", "16000", wav)
            cues = intelligence.recognize(model, wav)
            wav.unlink()
            write(path, cues)
        for cue in read(path):
            start = cue["start"] + offset
            end = min(duration, offset + 300, cue["end"] + offset)
            if end > start:
                parts.append({"start": round(start, 3), "end": round(end, 3), "text": cue["text"]})
    return parts


def cut_list(source, cuts, audio, cache, send):
    # Normalize each shot so the concat demuxer has a constant frame rate and no AAC priming per edit.
    entries, jobs = [], []
    for i, cut in enumerate(cuts):
        duration = round(cut["end"] - cut["start"], 3)
        path = cache / "clips" / f"{key(cut['source'], duration)}.mkv"
        if not path.exists() and all(path != job[1] for job in jobs):
            jobs.append((i, path, cut["source"], duration))
        entries.append((i, path, duration))

    def build(job):
        i, path, begin, duration = job
        args = ["-ss", str(begin), "-i", source, "-map", "0:v:0", "-t", str(duration),
                "-vf", "fps=30,pad=ceil(iw/2)*2:ceil(ih/2)*2,tpad=stop_mode=clone:stop_duration=1",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p"]
        if audio:
            args += ["-map", "0:a:0", "-af", "aresample=48000:async=1:first_pts=0,apad",
                     "-ac", "2", "-c:a", "pcm_s16le"]
        with staging(path) as partial:
            media.run(*args, partial)
            if abs(media.probe(partial)[0] - duration) > .1:
                raise ValueError(f"Cảnh {i+1} ngắn hơn thời lượng yêu cầu.")

    # Short shots are dominated by ffmpeg start-up and seeking, so several run side by side.
    if jobs:
        done = 0
        with ThreadPoolExecutor(max_workers=min(4, os.cpu_count() or 2)) as pool:
            for _ in pool.map(build, jobs):
                done += 1
                send(status=f"Dựng cảnh {done}/{len(jobs)} (chạy song song)")
    lines = []
    for i, path, duration in entries:
        link = Path(f"scene-{i}.mkv")
        link.symlink_to(path)
        lines.append(f"file '{link}'\nduration {duration}\n")
    listing = Path("scenes.ffconcat")
    listing.write_text("ffconcat version 1.0\n" + "".join(lines), encoding="utf-8")
    return listing


def render(source, audio, cuts, cues, project, cache, req, send, warnings, quotes=()):
    duration = cuts[-1]["end"]
    subtitle_file = project / "subtitles.srt"
    if req["subtitles"] and not cues:
        raise ValueError("Không có thoại trong cảnh đã chọn. Tắt phụ đề hoặc cung cấp SRT.")
    video = project / "final.mp4"
    record = project / "render.json"
    signature = key("captions-audio-v3", cuts, cues, list(quotes), {k: req.get(k) for k in
                    ("preset", "hardware", "voiceover", "voice", "rate", "cast", "duck", "subtitles", "expressive")},
                    identity(req["logo"]) if req.get("logo") else None)
    if (video.is_file() and (not cues or subtitle_file.is_file())
            and record.is_file() and read(record) == [signature, identity(video)]):
        quality.verify(video, duration, audio or req["voiceover"], warnings)
        return video
    voice = None
    display_cues = cues
    if req["voiceover"]:
        voice = Path("narration.wav")
        display_cues = narration.render(cues, duration, req, cache / "voices", voice, send, warnings)
    display_cues = sorted([*display_cues, *(q for q in quotes if q["text"])], key=lambda c: c["start"])
    if display_cues:
        caption = intelligence.caption_text(display_cues, width=25 if req["preset"] == "TikTok" else 38)
        write(subtitle_file, caption)
    subtitle = subtitle_file if req["subtitles"] else None
    if all(abs(c["source"] - c["start"]) < .0005 for c in cuts):
        movie = source
    else:
        movie = cut_list(source, cuts, audio, cache, send)
    with staging(video) as partial:
        media.final_export(movie, req, partial, send, subtitle=subtitle, voice=voice, audio=audio, duration=duration,
                           loud=[q["window"] for q in quotes])
        quality.verify(partial, duration, audio or req["voiceover"], warnings)
        length, w, h, sound = media.probe(partial)
        if abs(length - duration) > .15 or (w, h) != media.PRESETS[req["preset"]][:2] or (audio or voice) and not sound:
            raise ValueError("Video xuất ra thiếu âm thanh, sai kích thước hoặc thời lượng.")
    write(record, [signature, identity(video)])
    return video


def pace(project, req, result, slots, cuts, cues, original, transcript, samples, duration, audio,
         edits, cache, step, send):
    """Voice first, picture second. Returns (cuts, cues, edit, quotes, notes).

    1. Measure every narration line. 2. Ask the CLI writer to resize lines that miss their
    scene, keeping lines edited by hand. 3. Scene lengths follow the voice, with no dead air.
    4. Time still missing from the target is filled with original lines from the film.
    5. Long scenes become 2-4 s shots. Turning this off restores the previous edit.
    """
    paced_file = project / "paced.json"
    wanted = bool(result and req["voiceover"] and req.get("voiceFirst"))
    keep = cuts, cues, cuts, []
    if wanted and duration <= req["minutes"] * 60 * 1.05:
        paced_file.unlink(missing_ok=True)
        return *keep, ["Phim không dài hơn thời lượng đích nên giữ nhịp cảnh gốc."]
    if wanted and len(cues) != len(slots):
        paced_file.unlink(missing_ok=True)
        return *keep, [f"SRT có {len(cues)} câu, khác {len(slots)} cảnh. "
                       "Giữ khung cảnh cố định. Giữ đúng số câu để dựng theo nhịp giọng."]
    if not wanted:
        paced_file.unlink(missing_ok=True)
        return *keep, []
    notes = []
    step("Đo lời đọc để dựng theo nhịp giọng")
    def measure(items):
        return narration.measure(items, req, cache / "voices", send)
    lengths = measure(cues)
    name = review_ai.provider(req)
    if req.get("fitLines", True) and name in ("codex", "claude") and len(original) == len(cues):
        step("Chỉnh độ dài câu cho vừa cảnh")
        editable = [i for i, (cue, draft) in enumerate(zip(cues, original)) if cue["text"] == draft["text"]]
        summary = (result.get("story") or {}).get("summary", "")
        cues, lengths, changed, problem = fit.adjust(project, name, req, cues, lengths, slots, editable,
                                                     summary, measure, send)
        if changed:
            rows = [dict(cue, text=cue["text"] if cue.get("role") == draft.get("role")
                         else f"[{cue['role']}] {cue['text']}") for cue, draft in zip(cues, original)]
            write(project / "script.srt", intelligence.srt_text(rows))
            notes.append(f"AI đã chỉnh độ dài {len(changed)} câu cho vừa cảnh. Xem lại trong Sửa SRT.")
        if problem:
            notes.append(problem)
    paced = timeline.retime(slots, lengths, duration)
    quotes = []
    if audio and req.get("duck") and req.get("originalQuotes"):
        paced, quotes = timeline.breathe(paced, transcript, slots[-1]["end"] - paced[-1]["end"], duration)
    write(paced_file, paced)
    cuts, _ = timeline.sequence(paced, result["lines"], edits)
    cues = [dict(cue, start=cut["start"], end=round(cut["end"] - cut.get("breath", {}).get("length", 0), 3))
            for cue, cut in zip(cues, cuts)]
    write(project / "timeline.json", cuts)
    edit = timeline.shots(cuts, paced, samples, duration)
    total = cuts[-1]["end"]
    notes.insert(0, f"Dựng theo nhịp giọng · {int(total // 60)} phút {round(total % 60)} giây "
                    f"(đích {req['minutes']} phút) · {len(edit)} shot cho {len(cuts)} câu.")
    if quotes:
        seconds = sum(q["window"][1] - q["window"][0] for q in quotes)
        foreign = sum(not q["text"] for q in quotes)
        notes.insert(1, f"Chèn {len(quotes)} câu thoại gốc ({seconds:.0f} giây) để lấp thời lượng."
                        + (f" {foreign} câu không phải tiếng Việt giữ tiếng gốc, không phụ đề." if foreign else ""))
    elif slots[-1]["end"] - total > 5:
        notes.insert(1, "Bản dựng ngắn hơn đích vì lời kể ngắn. Bật Chèn thoại gốc hoặc tăng phiên bản kịch bản để dài hơn.")
    return cuts, cues, edit, quotes, notes


REVIEW = "review"


def review_key(req, cues, quotes):
    """Changes whenever what would be spoken, shown or voiced changes, so an approval never goes stale."""
    voice = {k: req.get(k) for k in ("voiceover", "voice", "rate", "cast", "expressive", "style")}
    return key("review-v1", cues, list(quotes), voice)


def approved(project, req, cues, planned, quotes, warnings, cache, send):
    """Stop before rendering until the narration shown in lines.json is approved as is.

    lines.json lists every line with its voice file, so the app can play and edit it.
    Approval is approved.json holding the same key. Any edit or voice change needs a new one.
    """
    token = review_key(req, cues, quotes)
    approval = project / "approved.json"
    if approval.is_file() and read(approval).get("key") == token:
        return True
    rows = []
    for i, (cue, (srt_start, srt_end)) in enumerate(zip(cues, planned)):
        row = {"index": i, "start": cue["start"], "end": cue["end"], "srtStart": srt_start, "srtEnd": srt_end,
               "role": cue.get("role", "dẫn"), "speaker": cue.get("speaker", ""), "emotion": cue.get("emotion", ""),
               "text": cue["text"]}
        if req["voiceover"]:
            path, _, _ = narration.synthesize(cue, req, cache / "voices", send, f"Chuẩn bị nghe thử · {i+1}/{len(cues)}")
            seconds = narration.audio_length(path)
            row.update(audio=str(path), seconds=round(seconds, 2),
                       speed=round(max(1, seconds / max(.1, (cue["end"] - cue["start"]) * .975)), 2))
        rows.append(row)
    write(project / "lines.json", {"key": token, "lines": rows, "warnings": warnings,
                                   "quotes": [q["text"] for q in quotes if q["text"]]})
    return False


def run_movie(source, req, root, send):
    duration, _, _, audio = media.probe(source)
    custom = Path(req["originalSrt"]) if req.get("originalSrt") else None
    name = review_ai.provider(req)
    cloud = name != "local"
    need_text = cloud or req["voiceover"] or req["subtitles"]
    version = key("movie-v1", identity(source))
    cache = root / ".cache" / version
    options = {k: req.get(k) for k in ("style", "channel", "sendFrames", "revision", "geminiModel")} if cloud else {}
    if name not in ("local", "gemini"):
        options.pop("geminiModel", None)
        options.update(provider=name, model=req.get("writerModel"))
    if name in ("codex", "claude") and req.get("storyMode"):
        options.update(storyMode=True, crossEdit=bool(req.get("crossEdit")))
    names = (req.get("characterNames") or "").strip() if cloud else ""
    aliases = character_aliases(names)
    if names:
        options["characterNames"] = names
    speech = identity(custom) if custom else req["model"] if audio and need_text else None
    variant = key(version, req["minutes"], speech, cloud, options)
    project = root / f"{source.stem[:46]}-{variant}"
    project.mkdir(parents=True, exist_ok=True)
    send(project=str(project))

    timings, clock = [], [time.monotonic(), "Khởi động"]

    def step(stage):
        now = time.monotonic()
        timings.append((clock[1], now - clock[0]))
        clock[:] = [now, stage]
        write(project / "progress.json", {"stage": stage, "source": str(source), "minutes": req["minutes"],
                                          "provider": name, "cloud": cloud, "revision": req.get("revision", 1)})
        send(status=f"{source.name} · {stage}")

    with (project / ".lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError("Dự án đang được xử lý ở cửa sổ khác.") from None
        step("Phân tích phim")
        samples = cached(cache / "scenes.json", lambda: timeline.sample(source, duration, send))
        if custom:
            transcript = timeline.parse_srt(custom.read_text(encoding="utf-8-sig"), duration)
        elif need_text and audio:
            transcript = transcribe(source, duration, cache, req, send)
        else:
            transcript = []
        if cloud and not transcript and not req.get("sendFrames"):
            raise ValueError("AI cần lời thoại, SRT gốc hoặc ảnh tham khảo để hiểu nội dung.")
        write(project / "transcript.json", transcript)
        slots = cached(project / "scenes.json", lambda: timeline.storyboard(
            duration, req["minutes"] * 60, samples, transcript))
        result = None
        if cloud:
            step("Kịch bản · " + review_ai.NAMES[name])
            def frames():
                return artwork.references(source, slots) if req.get("sendFrames") else ()
            result = review_ai.generate(project, slots, transcript, req, frames, send)
            if result is None:
                step("Đã gửi tác vụ · đang kiểm tra hàng đợi")
                return None
        initial, _ = timeline.sequence(slots, result["lines"] if result else None)
        write(project / "initial.json", initial)
        edits = project / "choices.json"
        cuts, original = timeline.sequence(slots, result["lines"] if result else None,
                                           read(edits) if edits.is_file() else None)
        if not result:
            original = timeline.remap(cuts, transcript)
        else:
            original = normalize_character_names(original, aliases)
        previous = project / "timeline.json"
        script = project / "script.srt"
        if not result and script.exists() and previous.exists() and read(previous) != cuts:
            before = intelligence.srt_text(timeline.remap(read(previous), transcript))
            if script.read_text(encoding="utf-8") == before:
                if not original:
                    raise ValueError("Cảnh mới không có thoại. Hãy chọn cảnh khác hoặc tắt phụ đề và giọng đọc.")
                write(script, intelligence.srt_text(original))
        write(previous, cuts)
        if original and not script.exists():
            write(script, intelligence.srt_text(original))
        cues = timeline.cast(timeline.parse_srt(script.read_text(encoding="utf-8-sig"),
                                                cuts[-1]["end"], strict=True), original) if script.exists() else []
        if result:
            cues = normalize_character_names(cues, aliases)
        planned = [(cue["start"], cue["end"]) for cue in cues]  # script.srt clock, for edits
        cuts, cues, edit, quotes, notes = pace(project, req, result, slots, cuts, cues, original, transcript,
                                               samples, duration, audio, read(edits) if edits.is_file() else None,
                                               cache, step, send)
        write(project / "dialogue.json", cues)
        step("Kiểm tra cảnh và phụ đề")
        warnings = notes + quality.preflight(cuts, cues, samples)
        if result:
            warnings.extend(character_warnings(cues))
        if edits.is_file() and read(edits):
            warnings.append("Đã đổi hình thủ công. Kiểm tra lại lời đọc và ảnh bìa.")
        quality.inspect_script(project, req, result, cuts, cues, slots, warnings, send)
        if req.get("stopForReview") and cues and not approved(project, req, cues, planned, quotes, warnings,
                                                               cache, send):
            step("Chờ duyệt lời thoại")
            quality.report(project, warnings, result, req.get("aiCheck"), timings)
            send(review=str(project))
            step("Chờ duyệt lời thoại · bấm Duyệt lời thoại để nghe và sửa")
            return REVIEW
        step("Dựng video")
        video = render(source, audio, edit, cues, project, cache, req, send, warnings, quotes)
        step("Hoàn tất bản dựng")
        quality.report(project, warnings, result, req.get("aiCheck"), timings)
        send(path=str(video))
        step("Tạo ảnh bìa và nội dung đăng")
        artwork.publish(project, source, cuts, result["seo"] if result else None, req, send)
        step("Đã hoàn tất")
        return video


def download_source(url, root, send):
    folder = root / "Downloads" / key(url)
    folder.mkdir(parents=True, exist_ok=True)
    with (folder / ".lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError("Đường dẫn này đang tải ở cửa sổ khác.") from None
        return download_locked(url, folder, send)


def download_locked(url, folder, send):
    existing = folder / "source.json"
    if existing.exists():
        path = folder / Path(read(existing)["name"]).name
        if path.is_file():
            return path
    files = []
    def track(**event):
        if "path" in event:
            files.append(Path(event["path"]))
        elif "status" in event:
            send(**event)
    downloads.download([url], {"quality": "1080", "limit": 1}, folder, track)
    write(existing, {"name": files[0].name})
    return files[0]


def run(req, folder, urls, send):
    root = folder / "Projects"
    root.mkdir(parents=True, exist_ok=True)
    sources = list(dict.fromkeys(req["sources"]))
    if not 1 <= req["minutes"] <= 60:
        raise ValueError("Chọn thời lượng từ 1 đến 60 phút.")
    name = review_ai.provider(req)
    if name in ("openai", "anthropic", "gemini") and not req.get("apiKey", "").strip():
        raise ValueError("Nhập khóa API của " + review_ai.NAMES[name])
    voices = [req.get("voice", ""), *req.get("cast", {}).values()]
    openai_voice = req.get("voiceover") and any(v.startswith("openai:") for v in voices)
    if name not in ("gemini", "local") and (req.get("generateImages") or openai_voice):
        if not req.get("openaiKey", "").strip():
            raise ValueError("Nhập khóa OpenAI API cho ảnh hoặc giọng đọc.")
    if name in ("codex", "claude"):
        review_ai.executable(name)
        req["sendFrames"] = False
    if req.get("originalSrt") and len(sources) + len(urls) != 1:
        raise ValueError("SRT gốc chỉ dùng khi chọn một phim.")
    errors = []
    for url in urls:
        try:
            sources.append(str(download_source(url, root, send)))
        except Exception as error:
            errors.append(f"Tải phim: {error}")
    pending = list(dict.fromkeys(Path(name).expanduser().resolve() for name in sources))
    if not pending and not errors:
        raise ValueError("Chọn phim hoặc nhập URL.")
    if pending:
        send(sources=[str(path) for path in pending])
    completed = waiting = 0
    while pending:
        for source in pending.copy():
            previous = Path.cwd()
            try:
                with tempfile.TemporaryDirectory(dir=root) as temp:
                    try:
                        os.chdir(temp)
                        outcome = run_movie(source, req, root, send)
                        if outcome is None:
                            continue
                        if outcome == REVIEW:
                            waiting += 1
                        else:
                            completed += 1
                    finally:
                        os.chdir(previous)
            except Exception as error:
                errors.append(f"{source.name} · {error}")
                send(status=errors[-1])
            pending.remove(source)
        if not pending or not req.get("waitCloud") or errors:
            break
        send(status=f"Cloud đang xử lý {len(pending)} phim · có thể tắt máy, mở lại và bấm Tiếp tục")
        time.sleep(45)
    summary = f"Hoàn tất {completed} phim"
    if waiting:
        summary += f" · {waiting} phim chờ duyệt lời thoại"
    if pending:
        summary += f" · Cloud đã nhận {len(pending)} phim, có thể tắt máy và tiếp tục sau"
    if errors:
        raise RuntimeError(summary + "\n" + "\n".join(errors[:6]))
    send(summary=summary)
