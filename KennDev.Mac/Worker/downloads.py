from concurrent.futures import ThreadPoolExecutor, as_completed
from contextlib import suppress
import html
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import signal
import socket
import subprocess
import tempfile
import threading
import time
from urllib.parse import urlsplit


def service(runtime, request, send):
    command = [runtime / "dotnet/dotnet", runtime / "services/KennDev.Mac.Services.dll"]
    failure = None
    # Playwright drivers can outlive the service. Give this invocation its own group.
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, process_group=0) as child:
        try:
            json.dump(request, child.stdin)
            child.stdin.close()
            for line in child.stdout:
                event = json.loads(line)
                if "error" in event:
                    failure = event
                else:
                    send(**event)
            if child.wait() == 0:
                return
        finally:
            with suppress(ProcessLookupError):
                os.killpg(child.pid, signal.SIGTERM)
    if not failure:
        raise RuntimeError("Dịch vụ video đã dừng. Chạy lại build-mac.command.")
    options = request.get("options", {})
    if (failure.get("httpStatus") == 412 and request["action"].startswith("bili")
            and not options.get("cookie") and not options.get("useIntlApi")):
        send(status="Đang đọc video công khai bằng yt-dlp")
        public_bilibili(request, send)
    else:
        raise RuntimeError(failure["error"])


def public_bilibili(request, send):
    url = request["url"]
    if not url.lower().startswith(("http:", "https:")):
        if url.startswith("ep"):
            url = "https://www.bilibili.com/bangumi/play/" + url
        else:
            url = "https://www.bilibili.com/video/" + ("av" if url.isdigit() else "") + url
    if request["action"] == "biliInfo":
        send(text=inspect_url(url))
        return
    opts = request["options"]
    template = "%(title).150B [%(id)s].%(ext)s"
    if opts.get("customFileName"):
        name = opts["customFileName"].replace("/", "_").replace("%", "%%")
        if opts["totalVideos"] > 1:
            name += f"-{opts['videoIndex']}"
        template = name + " - P%(playlist_index|1)s.%(ext)s"
    args = yt_dlp() + ["--no-overwrites", "--yes-playlist", "--paths", request["folder"], "-o", template]
    pages = opts.get("selectPage", "").replace(" ", "").upper()
    if pages and pages != "ALL":
        parts = []
        for page in pages.split(","):
            if page in ("LAST", "LATEST"):
                parts.append("-1")
            elif re.fullmatch(r"[1-9]\d*(-[1-9]\d*)?", page):
                parts.append(page.replace("-", ":"))
            else:
                raise ValueError("Chọn tập theo mẫu 1,3-5 hoặc LAST.")
        args += ["--playlist-items", ",".join(parts)]
    height = {120: 2160, 116: 1080, 80: 1080, 74: 720, 64: 720, 32: 480, 16: 360}.get(opts.get("quality"))
    limit = f"[height<={height}]" if height else ""
    if opts.get("quality") in (74, 116):
        args += ["-S", "fps:60"]
    if opts.get("subtitleOnly"):
        args.append("--skip-download")
    elif opts.get("audioOnly"):
        args += ["-f", "ba"]
    elif opts.get("videoOnly"):
        args += ["-f", f"bv{limit}"]
    else:
        args += ["-f", f"bv{limit}+ba/b{limit}", "--merge-output-format", "mp4"]
    if opts.get("subtitleOnly") or not opts.get("skipSubtitle"):
        args += ["--write-subs", "--sub-langs", "all,-danmaku", "--convert-subs", "srt"]
    result = subprocess.run(args + ["--quiet", "--", url], text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError(result.stderr[-1000:])


def yt_dlp():
    args = ["yt-dlp", "--ignore-config", "--no-color", "--socket-timeout", "25"]
    if shutil.which("node"):
        args += ["--js-runtimes", "node"]
    return args


def prepare_mp4(path, *, require_audio=False, copy_to=None):
    result = subprocess.run(["ffprobe", "-v", "error", "-show_entries",
                             "stream=codec_type,codec_name,codec_tag_string", "-of", "json", str(path)],
                            text=True, capture_output=True, check=True)
    streams = json.loads(result.stdout)["streams"]
    video = next((s for s in streams if s["codec_type"] == "video"), None)
    if not video:
        raise ValueError(f"Tệp MP4 thiếu hình: {path.name}")
    missing_audio = require_audio and not any(s["codec_type"] == "audio" for s in streams)
    needs_tag = video["codec_name"] == "hevc" and video["codec_tag_string"] != "hvc1"
    if not needs_tag:
        if missing_audio:
            raise ValueError(f"Tệp tải về thiếu tiếng: {path.name}.")
        return path
    with tempfile.TemporaryDirectory(dir=path.parent, prefix=".kenndev-mp4-") as folder:
        temp = Path(folder) / "ready.mp4"
        result = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-i", str(path), "-map", "0",
                                 "-c", "copy", "-tag:v:0", "hvc1", "-movflags", "+faststart", str(temp)],
                                capture_output=True, text=True)
        if result.returncode:
            raise ValueError(f"Không thể chuẩn bị {path.name} cho QuickTime. {result.stderr.strip()}")
        destination = copy_to(temp) if copy_to else path
        if not copy_to:
            temp.replace(path)
        if missing_audio:
            raise ValueError(f"Tệp tải về thiếu tiếng: {path.name}.")
        return destination


def episode_source(page, slug):
    # Reassemble the player data without executing page scripts.
    decoder = json.JSONDecoder()
    chunks = []
    for marker in re.finditer(r"self\.__next_f\.push\(", page):
        with suppress(json.JSONDecodeError):
            row, _ = decoder.raw_decode(page, marker.end())
            if isinstance(row, list) and len(row) == 2 and row[0] == 1 and isinstance(row[1], str):
                chunks.append(row[1])
    data = "".join(chunks)
    for marker in re.finditer(r'"episode"\s*:\s*(?=\{)', data):
        try:
            item, _ = decoder.raw_decode(data, marker.end())
        except json.JSONDecodeError:
            continue
        if item.get("slug") != slug or item.get("type") != "m3u8":
            continue
        link = item.get("link") or ""
        parsed = urlsplit(link)
        if (parsed.scheme != "https" or not parsed.hostname or parsed.username is not None
                or parsed.port not in (None, 443) or not parsed.path.endswith(".m3u8")
                or not str(item.get("id")).isdigit()):
            continue
        title = re.search(r'aria-label="([^"]+)"\s+class="pm-art-player\b', page)
        label = html.unescape(title[1]) if title else slug
        return link, " ".join(label.split()), str(item["id"])
    raise ValueError("Không tìm thấy nguồn HLS cho đúng tập. Hãy kiểm tra lại trang phát hoặc chọn tệp phim trên Mac.")


def media_args(url, saved_page=None):
    page = urlsplit(url)
    if (page.hostname not in ("phimmoiz.cfd", "www.phimmoiz.cfd")
            or not re.fullmatch(r"/[^/]+/tap-[\w-]+/?", page.path)):
        return ["--", url]
    import requests
    if saved_page:
        path = Path(saved_page)
        if path.suffix.lower() not in (".htm", ".html") or path.stat().st_size > 10_000_000:
            raise ValueError("Chọn trang HTML đã lưu của tập phim (tối đa 10 MB).")
        markup = path.read_text(encoding="utf-8-sig")
        if page.path.rstrip("/") + '"' not in markup:
            raise ValueError("Trang HTML không khớp đường dẫn phim. Hãy lưu đúng trang tập đang chọn.")
    else:
        response = requests.get(url, timeout=25)
        if response.status_code == 403:
            raise ValueError("Trang phim từ chối truy cập tự động (403). Trong Tải video, dán một URL, "
                             "chọn trang HTML của tập đã lưu từ trình duyệt rồi nhấn Tải ngay.")
        response.raise_for_status()
        markup = response.content.decode("utf-8")
    link, title, identifier = episode_source(markup, page.path.rstrip("/").split("/")[-1])
    addresses = socket.getaddrinfo(urlsplit(link).hostname, 443, type=socket.SOCK_STREAM)
    if not addresses or any(not ipaddress.ip_address(x[4][0]).is_global for x in addresses):
        raise ValueError("Địa chỉ máy chủ video không hợp lệ.")
    return ["--referer", url, "--replace-in-metadata", "title", "^.*$", title.replace("\\", "\\\\"),
            "--replace-in-metadata", "id", "^.*$", identifier, "--", link]


def inspect_url(url, saved_page=None):
    args = yt_dlp() + ["--flat-playlist", "--playlist-end", "50", "--dump-single-json"] + media_args(url, saved_page)
    result = subprocess.run(args, text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError(result.stderr[-1200:])
    info = json.loads(result.stdout)
    details = [info.get("title"), info.get("channel") or info.get("uploader")]
    if info.get("duration"):
        minutes, seconds = divmod(int(info["duration"]), 60)
        details.append(f"{minutes}:{seconds:02}")
    if info.get("view_count") is not None:
        details.append(f'{info["view_count"]:,} lượt xem')
    if info.get("entries"):
        size = info.get("playlist_count") or len(info["entries"])
        details.append(f"{size} video" if info.get("playlist_count") else f"Đã đọc {size} video đầu")
    return " · ".join(filter(None, details)) or "Thiếu thông tin video"


def download(urls, request, folder, send):
    args = yt_dlp() + [
        "--no-overwrites", "--newline", "--progress", "--no-simulate",
        "--print", "after_move:FILE:%(filepath)j", "--progress-template",
        "download:PROGRESS:%(progress._percent_str)s %(progress._speed_str)s",
        "--paths", str(folder), "-o", "%(title).150B [%(id)s].%(ext)s",
    ]
    quality = request.get("quality", "best")
    if quality == "audio":
        args += ["-f", "ba/b", "-x", "--audio-format", "mp3"]
    else:
        limit = "" if quality == "best" else f"[height<={int(quality)}]"
        args += ["-f", f"bv*{limit}+ba/b{limit}", "--merge-output-format", "mp4"]
    if request.get("subtitles"):
        args += ["--write-subs", "--write-auto-subs", "--sub-langs", "vi.*,en.*,zh.*,ja.*", "--convert-subs", "srt"]
    if request.get("thumbnail"):
        args.append("--write-thumbnail")
    if request.get("metadata"):
        args.append("--write-info-json")
    if request.get("limit", 0) > 0:
        args += ["--playlist-end", str(request["limit"])]

    lock = threading.Lock()

    def one(index, url):
        with lock:
            send(status=f"Đang tải mục {index}/{len(urls)}")
        with subprocess.Popen(args + media_args(url, request.get("episodePage")), stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, text=True) as child:
            last_error = ""
            last_update = 0
            saved = []
            for line in child.stdout:
                if line.startswith("FILE:"):
                    path = Path(json.loads(line[5:]))
                    if path.is_file() and path.stat().st_size:
                        saved.append(path)
                elif line.startswith("PROGRESS:"):
                    if time.monotonic() - last_update > 0.4:
                        last_update = time.monotonic()
                        with lock:
                            send(status=f"Mục {index}/{len(urls)} · {line[9:].strip()}")
                elif "ERROR:" in line:
                    last_error = line.strip()
            failed = child.wait() != 0
        for path in saved:
            if path.suffix.lower() == ".mp4":
                prepare_mp4(path)
            with lock:
                send(path=str(path))
        if failed or not saved:
            raise RuntimeError(last_error or "Không tải được video.")
        with lock:
            send(completed=url)

    failures = []
    with ThreadPoolExecutor(max_workers=min(8, max(1, request.get("parallel", 2)))) as pool:
        futures = {pool.submit(one, i, url): i for i, url in enumerate(urls, 1)}
        for job in as_completed(futures):
            try:
                job.result()
            except Exception as error:
                failures.append(f"Mục {futures[job]} · {error}")
    if failures:
        raise RuntimeError("\n".join(failures))
