"""One isolated job per invocation. Read requests from stdin, including private fields."""
import json
import os
from pathlib import Path
import re
import signal
import sys
import tempfile
from urllib.parse import urlsplit

from downloads import download, inspect_url, prepare_mp4, service
from media import process

RUNTIME = Path(sys.prefix).parent


def send(**event):
    print(json.dumps(event, ensure_ascii=False), flush=True)


def urls_for(request):
    urls = list(dict.fromkeys(line.strip() for line in request["urls"].splitlines() if line.strip()))
    if not urls:
        raise ValueError("Nhập đường dẫn video.")
    for url in urls:
        if request["action"].startswith("bili") and re.fullmatch(r"(?i)(BV1\w{9}|av\d+|ep\d+|\d+)", url):
            continue
        parsed = urlsplit(url)
        if parsed.scheme not in ("http", "https") or not parsed.hostname or re.search(r'[\s"\\]', url):
            raise ValueError("Đường dẫn video không hợp lệ.")
        domains = {
            "YouTube": ("youtube.com", "youtu.be"),
            "TikTok": ("tiktok.com",),
            "Bilibili": ("bilibili.com", "bilibili.tv", "b23.tv"),
        }.get(request.get("platform"))
        if domains and not any(parsed.hostname == d or parsed.hostname.endswith("." + d) for d in domains):
            raise ValueError("Đường dẫn không khớp nền tảng đã chọn.")
    return urls


def main():
    if os.getpgrp() != os.getpid():
        os.setpgrp()
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(130))
    os.environ["PATH"] = os.pathsep.join([
        str(RUNTIME / "python/bin"), str(RUNTIME / "bin"), "/opt/homebrew/bin",
        "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin",
    ])
    os.environ["PYTHONUTF8"] = "1"
    request = json.load(sys.stdin)
    action = request["action"]
    folder = Path(request["output"]).expanduser().resolve()
    platform = request.get("platform")
    if platform in ("YouTube", "TikTok", "Bilibili") and action in ("download", "biliDownload"):
        folder /= platform
    elif platform == "Tải video" and action == "download":
        folder /= "Download film"
    if "urls" in request:
        urls = urls_for(request)
        request["url"] = urls[0]
    if action in ("hunt", "trends", "channel", "keywords", "biliInfo"):
        service(RUNTIME, request, send)
        return
    if action == "inspect":
        send(text=inspect_url(urls[0], request.get("episodePage")))
        return
    if action in ("exportCuts", "minuteSummary") and not request.get("cutDestination"):
        folder /= "Cut film"
    elif action == "dubVideo":
        folder /= "Lồng tiếng"
    elif action == "filmNotes":
        folder /= "Hiểu phim"
    elif action == "writeNarration":
        folder /= "Lời kể"
    elif request.get("fromEditor") and action != "extractAudio":
        folder /= "Chỉnh sửa phim"
    if action in ("inspectCuts", "exportCuts"):
        import interval_cutter
        if action == "inspectCuts":
            interval_cutter.inspect(request, send)
        else:
            interval_cutter.export(request, folder, send)
        return

    if action == "minuteSummary" and request.get("cutDestination"):
        folder = Path(request["cutDestination"]).expanduser().resolve()
    folder.mkdir(parents=True, exist_ok=True)
    if action == "openMP4":
        source = Path(request["source"]).resolve()
        def save_copy(temp):
            named = temp.with_name(f"{source.stem} - QuickTime.mp4")
            temp.rename(named)
            return save(named, source.parent)
        send(path=str(prepare_mp4(source, copy_to=save_copy)))
        return
    if action == "movieReview":
        import movie_review
        movie_review.run(request, folder, urls if "urls" in request else [], send)
        return
    if action == "download":
        download(urls, request, folder, send)
        return
    with tempfile.TemporaryDirectory(prefix=".kenndev-", dir=folder) as scratch:
        work = Path(scratch)
        os.chdir(work)
        if action in ("dubVideo", "previewVoice", "editDubScript"):
            import dubbing
            result = dubbing.process(request, work, send)
            if result:
                send(path=str(save(result, folder)), cutProgress=1)
        elif action == "filmNotes":
            import film_notes
            film_notes.create(request, folder, send)
        elif action == "writeNarration":
            import script_writer
            result = script_writer.create(request, folder, work, send)
            send(path=str(save(result, folder)), cutProgress=1)
        elif action == "minuteSummary":
            import minute_summary
            result = minute_summary.create(request, work, send)
            send(path=str(save(result, folder)), cutProgress=1)
        elif action == "assembleShort":
            from short_video import assemble
            send(path=str(save(assemble(request, work, send), folder)))
        elif action == "biliDownload":
            for index, url in enumerate(urls, 1):
                staging = work / str(index)
                staging.mkdir()
                request["options"].update(videoIndex=index, totalVideos=len(urls))
                service(RUNTIME, dict(request, url=url, folder=str(staging)), send)
                files = [f for f in staging.iterdir() if f.is_file() and f.stat().st_size
                         and f.suffix not in (".part", ".ytdl", ".m4s")]
                if not files:
                    raise ValueError("Không có tệp tải về. Kiểm tra tập, quyền truy cập và phụ đề.")
                if not request["options"].get("subtitleOnly") and all(f.suffix == ".srt" for f in files):
                    raise ValueError("Chỉ có phụ đề. Không tìm thấy luồng video hoặc âm thanh.")
                videos = [f for f in files if f.suffix.lower() == ".mp4"] if not any(
                    request["options"].get(k) for k in ("audioOnly", "subtitleOnly")) else []
                issues = []
                for file in videos:
                    try:
                        prepare_mp4(file, require_audio=not request["options"].get("videoOnly"))
                    except ValueError as error:
                        issues.append(str(error))
                for file in [f for f in files if f not in videos] + videos:
                    send(path=str(save(file, folder)))
                if issues:
                    raise ValueError("\n".join(issues))
        else:
            files = process(request, work, send)
            for file in files:
                send(path=str(save(file, folder)))


def save(source, folder):
    if not source.is_file() or not source.stat().st_size:
        raise ValueError(f"Thiếu kết quả {source.name}")
    # Reserve a name before publishing, including when another instance is exporting.
    index = 1
    while True:
        name = source.name if index == 1 else f"{source.stem} ({index}){source.suffix}"
        dest = folder / name
        try:
            dest.touch(exist_ok=False)
            break
        except FileExistsError:
            index += 1
    try:
        source.replace(dest)
    except OSError:
        dest.unlink(missing_ok=True)
        raise
    return dest


if __name__ == "__main__":
    try:
        main()
        send(done=True)
    except Exception as error:
        send(error=str(error) or type(error).__name__)
        sys.exit(1)
