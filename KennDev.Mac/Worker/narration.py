"""Synthesize each cue separately and lay it on a sample-accurate mono track."""
from array import array
from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor, as_completed
import multiprocessing
import os
from pathlib import Path
import subprocess
import wave

import intelligence
from review_store import key, staging

RATE = 24000
# Allow for the last analysis window of FFmpeg's tempo filter.
FIT_MARGIN = .975
NATURAL_SPEED = 1.15
VIENEU_CACHE = Path.home() / "Library/Caches/KennDev/dubbing-v1"


def dubbing_cache(req, work):
    if not req["voice"].startswith("vieneu:"):
        return work
    try:
        VIENEU_CACHE.mkdir(mode=0o700, parents=True, exist_ok=True)
        total = 0
        for path in sorted(VIENEU_CACHE.glob("*.mp3"), key=lambda p: p.stat().st_mtime, reverse=True):
            total += path.stat().st_size
            if total > 512 * 1024**2:
                path.unlink(missing_ok=True)
        return VIENEU_CACHE
    except OSError:
        return work


def audio_length(path):
    if Path(path).parent == VIENEU_CACHE:
        import soundfile as sf
        return sf.info(path).duration
    result = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
                             "-of", "csv=p=0", path], text=True, capture_output=True, check=True)
    return float(result.stdout)


def fit_voice(path, available, mood="tự nhiên", info=None, *, max_speed=None):
    duration = audio_length(path)
    available_seconds = available / RATE
    speed = max(1, duration / (available_seconds * FIT_MARGIN))
    if max_speed is not None:
        if duration <= available_seconds:
            speed = 1
        elif speed > max_speed + 1e-9:
            raise ValueError("Lời đọc vượt giới hạn tốc độ. Hãy rút gọn câu hoặc nới mốc.")
        speed = min(speed, max_speed)
    if info is not None:
        info["speed"] = speed
    filters = []
    pitch = {"vui": 1.06, "hồi hộp": 1.025, "buồn": .95, "bí ẩn": .94, "quyết liệt": 1.035}.get(mood)
    if pitch:
        filters.extend([f"aresample={RATE}", f"asetrate={round(RATE*pitch)}",
                        f"aresample={RATE}", f"atempo={1/pitch:.6f}"])
    while speed > 2:
        filters.append("atempo=2")
        speed /= 2
    if speed > 1:
        filters.append(f"atempo={speed:.6f}")
    result = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-i", path, "-vn",
                             "-af", ",".join(filters) or "anull", "-ar", str(RATE), "-ac", "1",
                             "-f", "s16le", "pipe:1"], capture_output=True)
    if result.returncode or not result.stdout:
        raise RuntimeError(f"Không đọc được âm thanh {path.name}.")
    if max_speed is not None and len(result.stdout) > available * 2:
        raise ValueError("Lời đọc vẫn vượt mốc sau khi căn tốc độ. Hãy rút gọn câu hoặc nới mốc.")
    return result.stdout[:available * 2]


RATES = {"hồi hộp": 5, "vui": 8, "buồn": -5, "quyết liệt": 12, "bí ẩn": -3}


def delivery(cue, req):
    mood = cue.get("emotion", "tự nhiên") if req.get("expressive") else "tự nhiên"
    rate = max(-50, min(50, req["rate"] + RATES.get(mood, 0)))
    return rate, mood


def synthesize(cue, req, cache, send, label):
    """Speak one cue into the cache. The key is unchanged so earlier projects keep their audio."""
    voice = req.get("cast", {}).get(cue.get("role"), req["voice"])
    rate, mood = delivery(cue, req)
    style = req.get("style", "Kể chuyện") + ", " + mood if voice.startswith(("gemini:", "openai:")) else None
    path = cache / f"{key(voice, rate, cue['text'], style)}.mp3"
    if cache == VIENEU_CACHE and path.is_file():
        try:
            if audio_length(path) > 0:
                send(status=f"{label} · Dùng lại giọng đã tạo")
                return path, voice, mood
        except (RuntimeError, OSError):
            pass
        path.unlink(missing_ok=True)
    send(status=f"{label} · {voice}")
    if not path.is_file():
        with staging(path) as partial:
            intelligence.speak(cue["text"], partial, dict(req, voice=voice, rate=rate, style=style), send)
    return path, voice, mood


def _generate_line(text, voice, rate, cache):
    options = dict(voice=voice, rate=rate, voiceThreads=2)
    synthesize(dict(text=text), options, cache, lambda **event: None, "")


def prefill(cues, req, cache, send):
    """Use isolated ONNX engines for long scripts. Cached lines need no engine."""
    if cache != VIENEU_CACHE or (os.cpu_count() or 1) < 6 or req.get("cast") or req.get("expressive"):
        return
    voice, rate = req["voice"], req["rate"]
    texts = dict.fromkeys(c["text"] for c in cues)
    missing = [t for t in texts if not (cache / f"{key(voice, rate, t, None)}.mp3").is_file()]
    if len(missing) < 12:
        return
    send(status=f"VieNeu · Đang tạo {len(missing)} câu mới…")
    with ProcessPoolExecutor(2, mp_context=multiprocessing.get_context("spawn")) as pool:
        jobs = [pool.submit(_generate_line, t, voice, rate, cache) for t in missing]
        try:
            for i, job in enumerate(as_completed(jobs), 1):
                job.result()
                send(status=f"VieNeu · Đã tạo {i}/{len(jobs)} câu mới")
        finally:
            for job in jobs:
                job.cancel()


def measure(cues, req, cache, send, *, progress_end=None):
    """Speak every cue before cutting so each scene can follow the length of its narration."""
    lengths = []
    for i, cue in enumerate(cues):
        if progress_end is not None:
            send(cutProgress=progress_end * i / len(cues))
        path, _, _ = synthesize(cue, req, cache, send, f"Đo lời đọc · {i+1}/{len(cues)}")
        lengths.append(audio_length(path))
    return lengths


def _audio_parts(cues, req, cache, send, max_speed):
    def prepare(item):
        i, cue = item
        start, end = [round(cue[t] * RATE) for t in ("start", "end")]
        if end <= start:
            raise ValueError(f"Kiểm tra thời gian câu {i}.")
        path, voice, mood = synthesize(cue, req, cache, send, f"Lồng tiếng · {i}/{len(cues)}")
        return i, cue, start, end, path, voice, mood

    def fit(item):
        i, cue, start, end, path, voice, mood = item
        info = {}
        try:
            pcm = fit_voice(path, end - start, mood if voice.startswith("mac:") else "tự nhiên",
                            info, max_speed=max_speed)
        except ValueError as error:
            raise ValueError(f"Câu {i} · {error}") from error
        return i, cue, start, path, voice, info, pcm

    if cache != VIENEU_CACHE or len(cues) < 2:
        yield from map(fit, map(prepare, enumerate(cues, 1)))
        return
    # Limit decoded audio in memory and always write in script order.
    with ThreadPoolExecutor(max_workers=3) as pool:
        for offset in range(0, len(cues), 6):
            batch = enumerate(cues[offset:offset+6], offset+1)
            yield from pool.map(fit, map(prepare, batch))


def render(cues, duration, req, cache, output, send, warnings=None, *, max_speed=None):
    if not cues:
        raise ValueError("Chưa có lời đọc. Chọn tệp SRT, dùng Gemini hoặc tắt lồng tiếng.")
    spoken_cues = []
    with wave.open(str(output), "wb") as track:
        track.setparams((1, 2, RATE, 0, "NONE", ""))
        for i, cue, start, path, voice, speed_info, pcm in _audio_parts(cues, req, cache, send, max_speed):
            if start < track.tell():
                raise ValueError(f"Kiểm tra thời gian câu {i}.")
            track.writeframesraw(b"\0\0" * (start - track.tell()))
            if warnings is not None and speed_info["speed"] > NATURAL_SPEED:
                warnings.append(
                    f"Câu {i} phải đọc nhanh {speed_info['speed']:.2f}x. "
                    "Rút gọn câu trong Sửa SRT để giọng tự nhiên hơn."
                )
            samples = array("h", pcm)
            if max(samples, default=0) < 58 and min(samples, default=0) > -58:
                path.unlink(missing_ok=True)
                raise ValueError(f"Giọng {voice} gần như im lặng ở câu {i}. Thử giọng khác hoặc tắt lồng tiếng để giữ tiếng phim.")
            track.writeframesraw(pcm)
            spoken_cues.append(dict(cue, end=min(cue["end"], (start + len(pcm) / 2) / RATE)))
        track.writeframesraw(b"\0\0" * max(0, round(duration * RATE) - track.tell()))
    return spoken_cues
