"""A cut list and its subtitle cues share the same output clock (seconds)."""
import math
import re


def parse_srt(text, duration, *, strict=False):
    def seconds(value):
        match = re.fullmatch(r"(\d+):([0-5]\d):([0-5]\d)[,.](\d{3})", value)
        if not match:
            raise ValueError(f"Mốc phụ đề không hợp lệ: {value[:50]}")
        h, m, s, ms = map(int, match.groups())
        return h * 3600 + m * 60 + s + ms / 1000

    cues = []
    for index, block in enumerate(re.split(r"\n[ \t]*\n+", text.replace("\r", "").strip("\ufeff \n")), 1):
        rows = block.strip().splitlines()
        if rows and rows[0].strip().isdigit():
            rows.pop(0)
        if len(rows) < 2 or rows[0].count("-->") != 1:
            raise ValueError(f"Kiểm tra cấu trúc SRT ở câu {index}.")
        start, end = (seconds(x.strip()) for x in rows[0].split("-->"))
        line = " ".join(" ".join(rows[1:]).split())
        if end <= start or not line or (strict and (end > duration + .001 or
                (cues and start < cues[-1]["end"]))):
            raise ValueError(f"Câu {index} bị trống, chồng thời gian hoặc vượt thời lượng phim.")
        if start < duration:
            cues.append({"start": start, "end": min(end, duration), "text": line})
    if not cues:
        raise ValueError("Không có câu phụ đề trong thời lượng video.")
    return sorted(cues, key=lambda x: x["start"])


def sample(source, duration, send):
    """Decode sequentially, keeping only a motion score and a small fingerprint twice a second."""
    import cv2
    import numpy as np
    video = cv2.VideoCapture(str(source))
    fps = video.get(cv2.CAP_PROP_FPS)
    if not video.isOpened() or not math.isfinite(fps) or fps <= 0:
        video.release()
        raise ValueError("Không thể phân tích hình ảnh phim.")
    samples, last = [], None
    frame = 0
    try:
        while video.grab():
            frame += 1
            if (frame - 1) / fps < len(samples) / 2:
                continue
            ok, image = video.retrieve()
            if not ok:
                continue
            gray = cv2.cvtColor(cv2.resize(image, (160, 90)), cv2.COLOR_BGR2GRAY)
            diff = cv2.mean(cv2.absdiff(gray, last))[0] if last is not None else 0
            last = gray
            small = cv2.resize(gray, (9, 8))
            signature = int.from_bytes(np.packbits(small[:, 1:] > small[:, :-1]).tobytes(), "big")
            samples.append([round(diff, 2), signature, round(gray.std(), 1)])
            if len(samples) % 60 == 1:
                send(status=f"Phân tích cảnh · {min(100, len(samples) * 50 / duration):.0f}%")
    finally:
        video.release()
    if not samples:
        raise ValueError("Không đọc được khung hình.")
    return samples


def storyboard(duration, target, samples, transcript):
    """Reserve chronological slots throughout the film, then rank distinct shots per slot."""
    budget = round(min(target, duration), 3)
    if budget <= 0:
        raise ValueError("Thời lượng phải lớn hơn 0.")
    count = max(1, math.ceil(budget / 10))
    slots, used, dialogue_seen = [], [], set()
    for index in range(count):
        left, right = duration * index / count, duration * (index + 1) / count
        start, end = round(budget * index / count, 3), round(budget * (index + 1) / count, 3)
        length = end - start
        nearby = [c for c in transcript if c["end"] > left and c["start"] < right]
        starts = {left, right - length, (left + right - length) / 2}
        starts.update(c["start"] for c in nearby)
        starts.update(i / 2 for i in range(int(left * 2), min(len(samples), math.ceil(right * 2)))
                      if samples[i][0] >= 32 or i % 8 == 0)
        ranked = []
        for pos in sorted({round(max(left, min(right - length, t)), 3) for t in starts}):
            limit = round(pos + length, 3)
            frames = samples[round(pos * 2):round(limit * 2)] or samples[-1:]
            motion = sum(min(35, x[0]) for x in frames) / len(frames)
            _, signature, contrast = frames[len(frames) // 2]
            cuts = sum(x[0] >= 32 for x in frames)
            talk = [c for c in nearby if pos <= (c["start"] + c["end"]) / 2 < limit]
            words = " ".join(c["text"] for c in talk)
            split = sum(c["start"] < pos < c["end"] or c["start"] < limit < c["end"] for c in nearby)
            dialogue = words.casefold()
            repeats_shot = any((signature ^ prior).bit_count() < 6 for prior in used)
            repeats_dialogue = dialogue in dialogue_seen
            score = (motion + min(12, len(words) / 6) + min(3, cuts) * 2 - split * 4
                     + min(8, contrast / 6))
            score -= 28 * repeats_shot + 22 * repeats_dialogue + 15 * (contrast < 9)
            ranked.append((score, pos, signature, words))
        picks, choice_signatures = [], []
        for score, pos, signature, words in sorted(ranked, key=lambda r: -r[0]):
            if any(abs(item["source"] - pos) < length * .55 for item in picks):
                continue
            if any((signature ^ prior).bit_count() < 5 for prior in choice_signatures):
                continue
            if not picks:
                used.append(signature)
                if words:
                    dialogue_seen.add(words.casefold())
            choice_signatures.append(signature)
            picks.append({"source": pos, "text": words, "score": round(score, 2)})
            if len(picks) == 3:
                break
        slots.append({"start": start, "end": end, "choices": picks})
    return slots


def sequence(slots, lines=None, edits=None):
    if lines is not None and len(lines) != len(slots):
        raise ValueError(f"AI trả về {len(lines)}/{len(slots)} đoạn. Kiểm tra kết quả trước khi gửi lại.")
    timeline, cues = [], []
    for i, slot in enumerate(slots):
        row = lines[i] if lines is not None else None
        if lines is not None and (not isinstance(row, dict) or "choice" not in row):
            raise ValueError(f"Thiếu lựa chọn cảnh {i+1}.")
        choice = (edits or {}).get(str(i), row["choice"] if row else 0)
        if type(choice) is not int or choice not in range(len(slot["choices"])):
            raise ValueError(f"Lựa chọn cảnh {i+1} không hợp lệ.")
        pick = slot["choices"][choice]
        cut = {"start": slot["start"], "end": slot["end"], "source": pick["source"], "score": pick["score"]}
        cut["choice"] = choice
        if "breath" in slot:
            cut["breath"] = slot["breath"]
        timeline.append(cut)
        if row:
            if row.get("role") not in ("nam", "nữ", "dẫn") or not isinstance(row.get("text"), str) or not row["text"].strip():
                raise ValueError(f"Lời đọc hoặc vai không hợp lệ ở câu {i+1}.")
            cues.append({"start": cut["start"], "end": cut["end"], "role": row["role"],
                         "text": " ".join(row["text"].split()),
                         **{k: row[k] for k in ("speaker", "emotion") if k in row}})
    return timeline, cues


def retime(slots, lengths, film, *, pause=.12, speed=1.0, shortest=2.0):
    """Give each slot the length of its narration: no dead air, at most 1.8x of the plan.

    The voice keeps a natural pace and the picture follows it. A voice longer than
    the upper bound is still sped up by narration.fit_voice and reported.
    """
    if len(lengths) != len(slots):
        raise ValueError("Số câu đọc không khớp số cảnh.")
    paced, clock = [], 0.0
    for slot, voice in zip(slots, lengths):
        planned = slot.get("planned", slot["end"] - slot["start"])
        length = min(planned * 1.8, max(shortest, voice / speed + pause), film)
        start, end = round(clock, 3), round(clock + length, 3)
        choices = [dict(c, source=round(max(0, min(c["source"], film - (end - start))), 3))
                   for c in slot["choices"]]
        paced.append(dict(slot, start=start, end=end, planned=planned, choices=choices))
        clock = end
    return paced


def vietnamese(text):
    """Subtitle an original line only when it is already Vietnamese, not Chinese, Korean or English."""
    import unicodedata
    letters = [c for c in unicodedata.normalize("NFD", text) if c.isalpha()]
    return bool(letters) and all(c.isascii() for c in letters) and any(
        unicodedata.combining(c) for c in unicodedata.normalize("NFD", text)) or "đ" in text.casefold()


def breathe(paced, transcript, deficit, film, *, gap=2, shortest=1.2, longest=5.0, lead=.15, tail=.25):
    """Fill time the narration leaves unused with original lines from the film, spread evenly.

    Each breath follows its scene's narration and plays the film's own voice at full volume.
    The hook (first scene) keeps its narration only.
    """
    if deficit < 1 or not transcript:
        return paced, []
    candidates = []
    for i, slot in enumerate(paced[1:], 1):
        sources = [c["source"] for c in slot["choices"]]
        left, right = min(sources) - 5, max(sources) + slot["planned"] + 5
        lines = [c for c in transcript if left <= c["start"] and c["end"] <= right
                 and shortest <= c["end"] - c["start"] <= longest and len(c["text"].strip()) >= 6
                 and c["start"] - lead >= 0 and c["end"] + tail <= film]
        if lines:
            chosen = slot["choices"][0]["source"]
            candidates.append((i, min(lines, key=lambda c: abs(c["start"] - chosen))))
    if not candidates:
        return paced, []
    average = sum(c["end"] - c["start"] + lead + tail for _, c in candidates) / len(candidates)
    needed = min(len(candidates), math.ceil(deficit / average))
    step = max(1.0, len(candidates) / needed)
    picks, total, last = {}, 0.0, -gap
    for j in range(len(candidates)):
        i, line = candidates[min(len(candidates) - 1, round(j * step))]
        if i in picks or i - last < gap:
            continue
        picks[i] = line
        last = i
        total += line["end"] - line["start"] + lead + tail
        if total >= deficit - .5:
            break
    result, quotes, shift = [], [], 0.0
    for i, slot in enumerate(paced):
        slot = dict(slot, start=round(slot["start"] + shift, 3), end=round(slot["end"] + shift, 3))
        line = picks.get(i)
        if line:
            length = round(line["end"] - line["start"] + lead + tail, 3)
            window = [slot["end"], round(slot["end"] + length, 3)]
            slot["breath"] = {"source": round(line["start"] - lead, 3), "length": length, "text": line["text"]}
            quotes.append({"window": window, "start": round(window[0] + lead, 3),
                           "end": round(window[1] - tail, 3), "text": line["text"] if vietnamese(line["text"]) else ""})
            slot["end"] = window[1]
            shift += length
        result.append(slot)
    return result, quotes


def snap(position, samples, film, length, reach=1.5):
    """Start a shot just after a hard cut in the film when one is close, never mid-motion."""
    first = math.ceil(position * 2)
    for i in range(first, min(len(samples), first + round(reach * 2) + 1)):
        if samples[i][0] >= 32 and i / 2 + length <= film:
            return round(i / 2, 3)
    return position


def shots(cuts, slots, samples, film, *, target=3.5, shortest=2.0):
    """Cut a long scene into 2-4 second shots from the slot's distinct candidates.

    The chosen candidate is always kept. Shots stay in film order, so the action
    still reads forward. Output times are unchanged, so subtitles and voice stay in sync.
    """
    result = []
    for full, slot in zip(cuts, slots):
        breath = full.get("breath")
        cut = {k: v for k, v in full.items() if k != "breath"}
        if breath:
            cut["end"] = round(full["end"] - breath["length"], 3)
        length = cut["end"] - cut["start"]
        others = [c["source"] for i, c in enumerate(slot["choices"]) if i != cut["choice"]]
        count = min(1 + len(others), int(length // shortest), max(1, round(length / target)))
        if count <= 1:
            result.append(cut)
        else:
            picks = sorted([cut["source"], *others[:count - 1]])
            bounds = [round(cut["start"] + length * k / count, 3) for k in range(count)] + [cut["end"]]
            for k, position in enumerate(picks):
                span = round(bounds[k + 1] - bounds[k], 3)
                position = snap(position, samples, film, span)
                result.append(dict(cut, start=bounds[k], end=bounds[k + 1],
                                   source=round(max(0, min(position, film - span)), 3)))
        if breath:
            # The original line plays in one continuous shot, so lips and voice stay together.
            result.append(dict(cut, start=cut["end"], end=full["end"], source=breath["source"]))
    return result


def remap(timeline, transcript):
    cues = []
    # Adjacent shots from the same stretch of film need no cut in the middle of a sentence.
    spans = []
    for cut in timeline:
        if spans and abs(spans[-1]["source"] + spans[-1]["end"] - spans[-1]["start"] - cut["source"]) < .001:
            spans[-1]["end"] = cut["end"]
        else:
            spans.append(cut.copy())
    for cut in spans:
        delta = cut["start"] - cut["source"]
        for row in transcript:
            middle = (row["start"] + row["end"])/2 + delta
            if cut["start"] <= middle < cut["end"]:
                start = max(cut["start"], row["start"] + delta, cues[-1]["end"] if cues else 0)
                end = min(cut["end"], row["end"] + delta)
                if end - start >= .08:
                    cues.append({"start": round(start, 3), "end": round(end, 3), "text": row["text"]})
    return cues


def cast(cues, original):
    roles = {(x["start"], x["end"]): x for x in original}
    for cue in cues:
        meta = roles.get((cue["start"], cue["end"]), {})
        role = meta.get("role", "dẫn")
        for field in ("speaker", "emotion"):
            if field in meta:
                cue[field] = meta[field]
        match = re.match(r"^\[(nam|nữ|dẫn)\]\s*", cue["text"], re.I)
        if match:
            role, cue["text"] = match[1].lower(), cue["text"][match.end():].strip()
            if not cue["text"]:
                raise ValueError("Thiếu lời đọc sau tên vai.")
        cue["role"] = role
    return cues
