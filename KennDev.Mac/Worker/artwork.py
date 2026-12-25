"""Extract reference frames locally. Send them only for explicit Gemini options."""
from pathlib import Path

import gemini
import media
import review_batch
from review_store import key, staging, write


def frame(source, seconds, width):
    import cv2
    video = cv2.VideoCapture(str(source))
    try:
        video.set(cv2.CAP_PROP_POS_MSEC, seconds * 1000)
        ok, pixels = video.read()
        if not ok:
            video.set(cv2.CAP_PROP_POS_FRAMES, 0)
            ok, pixels = video.read()
        if not ok:
            raise ValueError("Không đọc được khung hình làm thumbnail.")
        h, w = pixels.shape[:2]
        if w > width:
            pixels = cv2.resize(pixels, (width, max(1, round(h * width/w))), interpolation=cv2.INTER_AREA)
        ok, encoded = cv2.imencode(".jpg", pixels, [cv2.IMWRITE_JPEG_QUALITY, 91])
        if not ok:
            raise ValueError("Không tạo được ảnh tham khảo.")
        return encoded.tobytes()
    finally:
        video.release()


def references(source, slots):
    stride = max(1, (len(slots) + 17)//18)
    for i in range(0, len(slots), stride):
        slot = slots[i]
        seconds = slot["choices"][0]["source"] + (slot["end"] - slot["start"]) / 2
        yield i+1, frame(source, seconds, 448)


def publish(project, source, cuts, seo, req, send):
    if seo:
        write(project / "seo.json", seo)
        sections = [("Tiêu đề", "\n".join(seo["titles"])), ("Mô tả", seo["description"]),
                    ("Thẻ", ", ".join(seo["tags"])), ("Hashtag", " ".join(seo["hashtags"])),
                    ("Bình luận ghim", seo["pinnedComment"]), ("Giờ đăng", seo["postingTime"]),
                    ("Text Hook", "\n".join(seo["hooks"]))]
        write(project / "youtube.txt", "\n\n".join(name + "\n" + value for name, value in sections))
    folder = project / "thumbnails"
    folder.mkdir(exist_ok=True)
    picks = sorted(range(len(cuts)), key=lambda i: -cuts[i]["score"])
    for i in range(3):
        item = seo["thumbnails"][i] if seo else None
        cut = cuts[item["slot"] - 1 if item else picks[i % len(picks)]]
        seconds = cut["source"] + (cut["end"] - cut["start"]) * (.35, .5, .65)[i]
        ref = folder / f"frame-{i+1}.jpg"
        if not ref.is_file():
            with staging(ref) as partial:
                partial.write_bytes(frame(source, seconds, 1920))
        image = ref
        use_openai = req.get("provider") in ("codex", "claude", "openai", "anthropic")
        if req.get("generateImages") and item:
            model = "gpt-image-2.5-flare" if use_openai else req["imageModel"]
            image = folder / f"art-{key(model, item, i)}.png"
            if not image.is_file():
                send(status=f"{model} tạo ảnh {i+1}/3")
                import cv2
                import numpy as np
                raw = (review_batch.image(req["openaiKey"], item["prompt"], ref.read_bytes())
                       if use_openai else gemini.image(req, item["prompt"], ref.read_bytes()))
                pixels = cv2.imdecode(np.frombuffer(raw, dtype=np.uint8), cv2.IMREAD_COLOR)
                if pixels is None:
                    raise ValueError("AI trả về ảnh không đọc được.")
                with staging(image) as partial:
                    if not cv2.imwrite(str(partial), pixels):
                        raise ValueError("Không thể lưu ảnh AI.")
        target = folder / f"{('openai' if use_openai else 'gemini') if image != ref else 'thumbnail'}-{i+1}.jpg"
        if target.is_file() and target.stat().st_mtime_ns >= image.stat().st_mtime_ns:
            continue
        filters = "scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720,setsar=1"
        if seo:
            hook = seo["hooks"][i].strip()
            Path("hook.txt").write_text(hook, encoding="utf-8")
            size = max(18, min(90, 1450 // max(len(hook), 1)))
            filters += (",drawbox=x=0:y=ih*0.71:w=iw:h=ih*0.29:color=black@0.55:t=fill,"
                        "drawtext=fontfile=/System/Library/Fonts/Supplemental/Arial Bold.ttf:"
                        f"textfile=hook.txt:expansion=none:fontcolor=white:fontsize={size}:"
                        "borderw=3:bordercolor=black:x=(w-text_w)/2:y=h*0.85-text_h/2")
        with staging(target) as partial:
            media.run("-i", image, "-vf", filters, "-frames:v", "1", "-q:v", "2", partial)
