"""Which moment of the original film each moment of a cut video came from."""
import json
from pathlib import Path


def sidecar(video):
    return Path(video).with_suffix(".cutmap.json")


def segments(duration, keep, period, speed):
    """All arguments but speed are seconds. Returns [cut_start, cut_end, source_start, source_end]."""
    rows, cursor, index = [], 0.0, 0
    while (start := index * period) < duration - .0005:
        end = min(start + keep, duration)
        length = (end - start) / speed
        rows.append([round(cursor, 3), round(cursor + length, 3), round(start, 3), round(end, 3)])
        cursor += length
        index += 1
    return rows


def save(video, source, duration, keep, period, speed):
    sidecar(video).write_text(json.dumps(
        {"source": str(source), "speed": speed, "segments": segments(duration, keep, period, speed)},
        ensure_ascii=False), encoding="utf-8")


def load(video, film_duration, keep, skip):
    """Prefer the file written by the cutter; otherwise rebuild it from the cut settings."""
    path = sidecar(video)
    if path.is_file():
        return json.loads(path.read_text(encoding="utf-8"))["segments"], True
    return segments(film_duration, keep, keep + skip, 1), False


def source_spans(rows, start, end):
    """Original film ranges shown between two times of the cut video."""
    spans = []
    for cut_start, cut_end, source_start, source_end in rows:
        low, high = max(start, cut_start), min(end, cut_end)
        if high - low < .05:
            continue
        scale = (source_end - source_start) / (cut_end - cut_start)
        spans.append([round(source_start + (low - cut_start) * scale, 2),
                      round(source_start + (high - cut_start) * scale, 2)])
    return spans
