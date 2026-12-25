"""Preview and export independent clips from local video files."""
import math
from pathlib import Path
import subprocess
import tempfile

import cutmap
from media import encode, probe, run


VIDEO_EXTENSIONS = {".avi", ".flv", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4",
                    ".mpeg", ".mpg", ".mts", ".ts", ".vob", ".webm", ".wmv"}


def inspect(request, send):
    sources = [Path(path).resolve() for path in request.get("cutPaths", [])]
    if directory := request.get("cutDirectory"):
        sources.extend(sorted((path.resolve() for path in Path(directory).iterdir()
                               if path.is_file() and not path.name.startswith(".")
                               and path.suffix.lower() in VIDEO_EXTENSIONS), key=lambda p: p.name.casefold()))
    if not sources:
        raise ValueError("Không tìm thấy video trong thư mục đã chọn.")
    for source in dict.fromkeys(sources):
        send(status=f"Đang đọc {source.name}…")
        try:
            duration, _, _, audio = probe(source)
            send(cutSource=str(source), cutDuration=duration, cutHasAudio=audio)
        except (OSError, ValueError) as error:
            send(cutSource=str(source), cutStatus=str(error) or "Không đọc được video.")
    send(summary="Đã đọc danh sách video.")


def setting(request, key, minimum, maximum):
    value = float(request[key])
    if not math.isfinite(value) or not minimum <= value <= maximum:
        raise ValueError("Thông số cắt video nằm ngoài giới hạn.")
    return value


def render_silent(source, result, duration, keep, period, speed, progress):
    # Relative names keep special characters in user paths out of the concat manifest.
    work = result.parent
    (work / "input").symlink_to(source.resolve())
    with (work / "edit.txt").open("w") as manifest:
        for start in range(0, duration, period):
            end = min(start + keep, duration)
            manifest.write(f"file input\ninpoint {start / 1000:.3f}\noutpoint {end / 1000:.3f}\n")
    whole, tail = divmod(duration, period)
    expected = (whole * keep + min(keep, tail)) / 1000 / speed
    filters = "select=concatdec_select,pad=ceil(iw/2)*2:ceil(ih/2)*2"
    if speed != 1:
        filters += f",setpts=PTS/{speed}"
    command = [
        "ffmpeg", "-nostdin", "-v", "error", "-progress", "pipe:1", "-copyts",
        "-segment_time_metadata", "1", "-f", "concat", "-safe", "1", "-i", "edit.txt",
        "-map", "0:V:0", "-an", "-vf", filters, "-fps_mode", "vfr", "-c:v", "libx264",
        "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-movflags", "+faststart",
        "-map_metadata", "-1", "-map_chapters", "-1", "-abort_on", "empty_output_stream", result.name,
    ]
    with tempfile.TemporaryFile() as errors, subprocess.Popen(
        command, cwd=work, stdout=subprocess.PIPE, stderr=errors, text=True
    ) as child:
        for line in child.stdout:
            if line.startswith("out_time_us="):
                value = line.partition("=")[2].strip()
                if value.isdecimal():
                    progress(min(0.99, int(value) / 1_000_000 / expected))
        if child.wait():
            raise RuntimeError("Không đọc được các mốc cắt.")
    actual, _, _, _ = probe(result)
    if abs(actual - expected) > max(0.25, expected * 0.002):
        raise RuntimeError("Thời lượng sau khi cắt bị lệch.")


def export(request, folder, send):
    keep = round(setting(request, "keep", 0.1, 3600) * 1000)
    skip = round(setting(request, "skip", 0, 86400) * 1000)
    speed = setting(request, "speed", 0.5, 2)
    mute = request["mute"]
    paths = list(dict.fromkeys(request["cutPaths"]))
    if not paths:
        raise ValueError("Chọn ít nhất một video để cắt.")
    sources = []
    failures = clips = processed = movies = 0
    joined = request.get("cutJoin", False)
    last_failure = ""
    for path in paths:
        source = Path(path)
        try:
            duration, _, _, audio = probe(source)
            sources.append((source, max(1, math.floor(duration * 1000 + 0.5)), audio))
        except (OSError, ValueError) as error:
            failures += 1
            send(cutSource=path, cutStatus=str(error) or "Không đọc được video.")
    if not sources:
        raise ValueError("Không đọc được video nào trong danh sách.")

    if destination := request.get("cutDestination"):
        folder = Path(destination).expanduser().resolve()
    folder.mkdir(parents=True, exist_ok=True)
    batch = Path(tempfile.mkdtemp(prefix="Cat-video-", dir=folder))
    period = keep + skip
    total = sum((duration + period - 1) // period for _, duration, _ in sources)
    try:
        for index, (source, duration, audio) in enumerate(sources, 1):
            count = (duration + period - 1) // period
            exported = 0
            send(cutSource=str(source), cutStatus=f"Đang cắt 0/{count}")
            try:
                if joined and (mute or not audio) and count > 1:
                    def progress(fraction):
                        message = f"Đang cắt {fraction:.0%}"
                        send(cutSource=str(source), cutStatus=message, status=f"{source.name} · {message}",
                             cutProgress=(processed + fraction * count) / total)

                    with tempfile.TemporaryDirectory(prefix=".dang-cat-", dir=batch) as staging:
                        result = Path(staging) / "review.mp4"
                        try:
                            render_silent(source, result, duration, keep, period, speed, progress)
                        except (OSError, RuntimeError, ValueError):
                            send(status="Đang chuyển sang cắt từng đoạn để giữ đúng thời lượng…")
                        else:
                            output = batch / f"{index:02d} - {source.stem}.mp4"
                            result.rename(output)
                            cutmap.save(output, source.resolve(), duration / 1000, keep / 1000,
                                        period / 1000, speed)
                            movies += 1
                            clips += count
                            processed += count
                            send(cutSource=str(source), cutStatus="Đã xuất MP4", cutFolder=str(batch),
                                 cutProgress=processed / total)
                            continue
                with tempfile.TemporaryDirectory(prefix=".dang-cat-", dir=batch) as staging:
                    parts = Path(staging) / f"{index:02d} - {source.stem}"
                    parts.mkdir()
                    for part, start in enumerate(range(0, duration, period), 1):
                        length = min(keep, duration - start) / 1000
                        if cut(source, start / 1000, length, speed, audio and not mute,
                               parts / f"clip-{exported + 1:04d}.mp4"):
                            exported += 1
                        send(cutSource=str(source), cutStatus=f"Đang cắt {part}/{count}",
                             cutProgress=(processed + part) / total,
                             status=f"{source.name} · {part}/{count} đoạn")
                    if not exported:
                        raise RuntimeError("Không có khung hình trong các đoạn đã chọn.")
                    if joined:
                        manifest = parts / "parts.txt"
                        manifest.write_text("".join(f"file 'clip-{part:04d}.mp4'\n"
                                                    for part in range(1, exported + 1)))
                        result = Path(staging) / "Video-review.mp4"
                        send(status=f"Đang ghép {source.name}…")
                        # The concat demuxer resolves paths as URLs and treats "#" as a fragment.
                        run("-f", "concat", "-safe", "1", "-i", manifest.name,
                            "-c", "copy", "-movflags", "+faststart", result, cwd=parts)
                        output = batch / f"{index:02d} - {source.stem}.mp4"
                        result.rename(output)
                        # Skipped empty segments would shift the table, so only save a complete one.
                        if exported == count:
                            cutmap.save(output, source.resolve(), duration / 1000, keep / 1000,
                                        period / 1000, speed)
                        movies += 1
                    else:
                        parts.rename(batch / parts.name)
                clips += exported
                message = f"Đã ghép {exported} đoạn" if joined else f"Đã lưu {exported} đoạn"
                if exported != count:
                    message += f" · Bỏ {count - exported} đoạn không có khung hình"
                send(cutSource=str(source), cutStatus=message, cutFolder=str(batch))
            except (OSError, RuntimeError) as error:
                failures += 1
                last_failure = str(error) or "Không thể xuất video."
                send(cutSource=str(source), cutStatus=last_failure)
            processed += count
            send(cutProgress=processed / total)
    finally:
        if not any(batch.iterdir()):
            batch.rmdir()
    if not clips:
        raise ValueError(f"Không xuất được video.\n{last_failure}")
    summary = f"Đã lưu {movies} video MP4." if joined else f"Đã lưu {clips} clip MP4."
    if failures:
        summary += f" {failures} video gặp lỗi. Xem cột Trạng thái."
    send(summary=summary)


def cut(source, start, length, speed, audio, output):
    video = "pad=ceil(iw/2)*2:ceil(ih/2)*2"
    args = ["-ss", str(start), "-t", str(length), "-i", source, "-map", "0:V:0"]
    if speed != 1:
        video += f",setpts=PTS/{speed}"
    if audio:
        args += ["-map", "0:a:0"]
        if speed != 1:
            args += ["-af", f"atempo={speed}"]
    else:
        args += ["-an"]
    try:
        encode(output, *args, "-vf", video, "-fps_mode", "vfr", "-abort_on", "empty_output_stream",
               "-map_metadata", "-1", "-map_chapters", "-1")
    except RuntimeError as error:
        empty = [line for line in str(error).splitlines() if "Empty output stream" in line]
        if any("[vost#" in line for line in empty):
            output.unlink(missing_ok=True)
            return False
        if audio and any("[aost#" in line for line in empty):
            output.unlink(missing_ok=True)
            return cut(source, start, length, speed, False, output)
        raise
    return True
