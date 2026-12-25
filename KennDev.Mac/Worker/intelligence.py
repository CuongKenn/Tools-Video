import asyncio
from functools import cache
import math
from pathlib import Path
import subprocess
import sys
from textwrap import wrap


def speak(text, output, req, send):
    synthesize(text, output, req, send)
    if req["voice"].startswith("vieneu:"):
        import soundfile as sf
        if sf.info(output).frames <= 0:
            raise RuntimeError("VieNeu không tạo được âm thanh.")
        return
    check = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
                            "-of", "csv=p=0", output], text=True, capture_output=True)
    if check.returncode or not check.stdout.strip() or float(check.stdout) <= 0:
        raise RuntimeError("Giọng đọc không tạo được âm thanh. Hãy thử một giọng khác.")


@cache
def vieneu_engine(threads=0):
    from vieneu import Vieneu
    return Vieneu(backend="onnx", threads=threads)


def synthesize(text, output, req, send):
    if not text.strip():
        raise ValueError("Chưa có lời đọc.")
    if req["voice"].startswith("vieneu:"):
        import numpy as np
        import soundfile as sf

        name = req["voice"].removeprefix("vieneu:")
        if name == "ngoc-huyen":
            name = "Ngọc Huyền"
        send(status=f"{name} · Đang tạo lời đọc trên Mac…")
        try:
            engine = vieneu_engine(req.get("voiceThreads", 0))
        except Exception as error:
            raise RuntimeError("Không nạp được VieNeu. Chạy lại build-mac.command khi có Internet.") from error
        if name not in {preset for _, preset in engine.list_preset_voices()}:
            raise ValueError(f"Không tìm thấy giọng VieNeu: {name}")
        samples = engine.infer(text, voice=name)
        if not samples.size or not np.isfinite(samples).all():
            raise ValueError("VieNeu không tạo được lời đọc hợp lệ.")
        sf.write(output, samples, engine.sample_rate, format="MP3")
        return
    if req["voice"].startswith("mac:"):
        voice, _, profile = req["voice"][4:].partition("/")
        send(status=f"Tạo giọng đọc trên Mac · {voice}")
        Path("speech.txt").write_text(text, encoding="utf-8")
        speed = round(175 * (1 + req["rate"] / 100))
        ratio = {"deep": .84, "bright": 1.10}.get(profile, 1)
        effect = f"aresample=24000,asetrate={round(24000*ratio)},aresample=24000,atempo={1/ratio:.6f}"
        for command in (
            ["say", "-v", voice, "-r", str(speed), "-f", "speech.txt", "-o", "speech.aiff"],
            ["ffmpeg", "-nostdin", "-v", "error", "-i", "speech.aiff", "-af", effect if profile else "anull",
             "-q:a", "2", output],
        ):
            result = subprocess.run(command, capture_output=True, text=True)
            if result.returncode:
                raise RuntimeError(result.stderr[-600:] or "Không tạo được giọng đọc.")
        return
    if req["voice"].startswith("openai:"):
        import openai_voice
        send(status="Tạo giọng đọc OpenAI")
        pcm = asyncio.run(openai_voice.speak(req["openaiKey"], req["voice"][7:], text, req.get("style") or "tự nhiên"))
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-f", "s16le", "-ar", "24000", "-ac", "1",
                        "-i", "pipe:0", "-af", f"atempo={1+req['rate']/100}", "-q:a", "2", output],
                       input=pcm, capture_output=True, check=True)
        return
    if req["voice"].startswith("gemini:"):
        import gemini
        if not req.get("cloud") or not req.get("apiKey"):
            raise ValueError("Bật Gemini và nhập khóa API để dùng giọng Gemini.")
        send(status="Tạo giọng đọc bằng Gemini")
        wave = gemini.speech(req["apiKey"], req["voice"].split(":", 1)[1], text, req["style"])
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-f", "wav", "-i", "pipe:0",
                        "-af", f"atempo={1 + req['rate'] / 100}", "-q:a", "2", output],
                       input=wave, capture_output=True, check=True)
        return
    import edge_tts

    send(status="Tạo giọng đọc bằng Edge TTS")
    rate = f'{int(req["rate"]):+d}%'
    asyncio.run(edge_tts.Communicate(text, req["voice"], rate=rate).save(str(output)))


def timestamp(seconds):
    minutes, millis = divmod(round(seconds * 1000), 60000)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{millis // 1000:02},{millis % 1000:03}"


# Apple Silicon runs these on the GPU through MLX: same accuracy, several times faster.
MLX_MODELS = {"turbo": "mlx-community/whisper-large-v3-turbo", "small": "mlx-community/whisper-small-mlx",
              "medium": "mlx-community/whisper-medium-mlx", "large": "mlx-community/whisper-large-v3-mlx"}


def mlx_repo(name):
    import platform
    if name not in MLX_MODELS or platform.machine() != "arm64":
        return None
    try:
        import mlx_whisper  # noqa: F401
    except ImportError:
        return None
    return MLX_MODELS[name]


def load_whisper(req, send):
    name = req.get("model", "base")
    repo = mlx_repo(name)
    if repo:
        send(status=f"Nạp Whisper {name} (GPU Mac) · Lần đầu cần tải mô hình, có thể vài GB")
        return repo
    send(status=f"Nạp Whisper {name} · Lần đầu cần tải mô hình")
    import whisper

    return whisper.load_model(name, device="cpu", download_root=str(Path(sys.prefix).parent / "models"))


def recognize(model, source):
    if isinstance(model, str):
        import mlx_whisper
        result = mlx_whisper.transcribe(str(source), path_or_hf_repo=model)
    else:
        result = model.transcribe(str(source), fp16=False, verbose=None)
    return [{"start": x["start"], "end": x["end"], "text": x["text"].strip()}
            for x in result["segments"] if x["text"].strip() and x["end"] > x["start"]]


def srt_text(lines):
    return "".join(f"{index}\n{timestamp(item['start'])} --> {timestamp(item['end'])}\n{item['text']}\n\n"
                   for index, item in enumerate(lines, 1))


def caption_text(cues, width=38):
    """Lay out display subtitles without changing the narration cues."""
    captions = []
    for cue in cues:
        text = " ".join(cue["text"].split())
        if not text:
            continue
        # Widen slightly rather than flash a one- or two-word chunk for a fraction of a second.
        for extra in (0, 4, 8, 12):
            rows = wrap(text, width=width + extra, break_long_words=False, break_on_hyphens=False)
            chunks = ["\n".join(rows[i:i + 2]) for i in range(0, len(rows), 2)]
            if len(chunks) == 1 or len(chunks[-1].split()) >= 3:
                break
        weights = [len(chunk.replace("\n", " ")) for chunk in chunks]
        total = sum(weights)
        start = round(cue["start"] * 1000)
        end = round(cue["end"] * 1000)
        if end <= start:
            continue
        if end - start < len(chunks):
            captions.append(dict(cue, text=text))
            continue
        cursor = start
        elapsed_weight = 0
        for i, (chunk, weight) in enumerate(zip(chunks, weights)):
            elapsed_weight += weight
            boundary = start + round((end - start) * elapsed_weight / total)
            boundary = max(cursor + 1, min(boundary, end - (len(chunks) - i - 1)))
            captions.append({"start": cursor / 1000, "end": boundary / 1000, "text": chunk})
            cursor = boundary
    return srt_text(captions)


def transcribe(source, req, send):
    model = load_whisper(req, send)
    send(status="Nhận dạng lời thoại")
    lines = recognize(model, source)
    if not lines:
        raise ValueError("Whisper không tìm thấy lời thoại.")
    subtitle = Path.cwd() / f"{source.stem[:65]}.srt"
    subtitle.write_text(srt_text(lines), encoding="utf-8")
    return " ".join(x["text"] for x in lines), subtitle


def scenes(source, duration, send):
    send(status="Phát hiện chuyển cảnh")
    from scenedetect import detect, ContentDetector

    cuts = detect(str(source), ContentDetector(), start_in_scene=True)
    return [(a.get_seconds(), b.get_seconds()) for a, b in cuts] or [(0, duration)]


def highlights(source, duration, req, send):
    """Rank non-overlapping intervals by frame motion, then restore timeline order."""
    send(status="Phân tích chuyển động")
    import cv2

    video = cv2.VideoCapture(str(source))
    fps = video.get(cv2.CAP_PROP_FPS)
    if not video.isOpened() or not math.isfinite(fps) or fps <= 0:
        video.release()
        raise ValueError("Không đọc được tốc độ khung hình.")
    shortest, longest = req["length"]
    count = req["count"]
    target = min(longest, max(shortest, duration / (count * 3)))
    windows = max(1, int(duration / target))
    span = min(longest, duration / windows)
    scores = [0.0] * windows
    previous = None
    step = max(1, round(fps / 5))
    frame = 0
    try:
        while video.grab():
            frame += 1
            if (frame - 1) % step:
                continue
            ok, image = video.retrieve()
            if not ok:
                continue
            gray = cv2.cvtColor(cv2.resize(image, (240, 135)), cv2.COLOR_BGR2GRAY)
            if previous is not None:
                slot = min(windows - 1, int((frame - 1) / fps * windows / duration))
                scores[slot] += cv2.mean(cv2.absdiff(previous, gray))[0]
            previous = gray
            if (frame - 1) % (step * 50) == 0:
                send(status=f"Phân tích chuyển động · {min(100, frame / fps / duration * 100):.0f}%")
    finally:
        video.release()
    if previous is None:
        raise ValueError("Không giải mã được khung hình.")
    best = sorted(range(windows), key=scores.__getitem__, reverse=True)[:count]
    return [(i * duration / windows, min(duration, i * duration / windows + span)) for i in sorted(best)]
