"""Run the chosen writer without giving it access to project tools or credentials."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

import gemini
import story
from review_script import prompt_for, schema, validate
from review_store import read, write

NAMES = {"codex": "Codex", "claude": "Claude Code", "openai": "OpenAI Batch",
         "anthropic": "Claude Batch", "gemini": "Gemini Batch", "local": "Mac"}


def provider(req):
    value = req.get("provider") or ("gemini" if req.get("cloud") else "local")
    if value not in NAMES:
        raise ValueError("Nhà cung cấp AI không hợp lệ.")
    return value


def executable(name):
    for folder in (Path.home()/".local/bin", Path.home()/".npm-global/bin",
                   Path("/Applications/Codex.app/Contents/Resources")):
        path = folder/name
        if path.is_file() and os.access(path, os.X_OK):
            return str(path)
    path = shutil.which(name)
    if not path:
        raise ValueError(f"Chưa tìm thấy {name}. Hãy cài CLI và đăng nhập trên Mac.")
    return path


def write_cli_for(req, name, prompt, spec):
    model = req.get("writerModel") if name == provider(req) else None
    if model:
        return write_cli(name, prompt, spec, model=model)
    return write_cli(name, prompt, spec)


class TimedOut(ValueError):
    pass


def ask_codex(prompt, spec, images=()):
    """A stalled connection never recovers by itself, so stop early and ask once more."""
    try:
        return write_cli("codex", prompt, spec, images=images, timeout=600)
    except TimedOut:
        return write_cli("codex", prompt, spec, images=images, timeout=900)


def write_cli(name, prompt, spec, *, model=None, images=(), timeout=1800):
    env = {k: v for k, v in os.environ.items() if k not in
           ("OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GEMINI_API_KEY", "ANTHROPIC_AUTH_TOKEN",
            "OPENAI_BASE_URL", "ANTHROPIC_BASE_URL", "CODEX_THREAD_ID", "CLAUDECODE")}
    env["PATH"] = str(Path.home()/".local/bin") + os.pathsep + env["PATH"]
    with tempfile.TemporaryDirectory() as scratch:
        output = Path(scratch)/"result.json"
        encoded = json.dumps(spec, ensure_ascii=False)
        if name == "codex":
            shape = Path(scratch)/"schema.json"
            shape.write_text(encoded, encoding="utf-8")
            disabled = ("shell_tool", "unified_exec", "apps", "multi_agent", "plugins", "browser_use",
                        "browser_use_external", "browser_use_full_cdp_access", "computer_use",
                        "in_app_browser", "image_generation", "skill_search")
            command = [executable(name), "exec", "--ephemeral", "--ignore-user-config",
                       "--skip-git-repo-check", "--sandbox", "read-only", "-c", "web_search=\"disabled\"",
                       *(arg for feature in disabled for arg in ("--disable", feature)),
                       *(arg for image in images for arg in ("--image", str(image))),
                       "--output-schema", str(shape), "-o", str(output), "-"]
        else:
            command = [executable(name), "-p", "--safe-mode", "--tools", "", "--strict-mcp-config",
                       "--no-session-persistence", "--output-format", "json", "--json-schema", encoded]
        if model:
            command[2:2] = ["--model", model]
        try:
            process = subprocess.run(command, cwd=scratch, env=env, input=prompt,
                                     text=True, capture_output=True, timeout=timeout)
        except subprocess.TimeoutExpired:
            raise TimedOut(f"{NAMES[name]} vượt {timeout // 60} phút. Hãy giảm thời lượng và thử lại.") from None
        if process.returncode:
            diagnostic = (process.stderr + process.stdout).replace(prompt, "")
            if story.is_limit(diagnostic[-1500:]):
                raise story.LimitReached(f"{NAMES[name]} đã hết hạn mức.")
            raise RuntimeError(f"{NAMES[name]} gặp lỗi ({process.returncode}). Kiểm tra đăng nhập, phiên bản CLI và hạn mức.")
        if name == "codex":
            return read(output)
        result = json.loads(process.stdout)
        if result.get("is_error"):
            if story.is_limit(str(result.get("result", ""))):
                raise story.LimitReached("Claude Code đã hết hạn mức.")
            raise RuntimeError("Claude Code không hoàn tất. Kiểm tra tài khoản và hạn mức.")
        if "structured_output" in result:
            return result["structured_output"]
        return json.loads(result["result"])


def generate(project, slots, transcript, req, frames, send):
    name = provider(req)
    if name == "gemini":
        return gemini.batch(project, slots, transcript, req, frames, send)
    path = project / "review.json"
    if path.exists():
        return validate(read(path), slots)
    prompt = prompt_for(slots, transcript, req)
    spec = schema(len(slots))
    if name in ("codex", "claude"):
        if req.get("storyMode"):
            def writer(author, text, shape):
                return write_cli_for(req, author, text, shape)
            data = story.compose(project, name, prompt, slots, transcript, req, send, writer)
        else:
            data = write_cli_for(req, name, prompt, spec)
    else:
        from review_batch import batch
        data = batch(project, name, req, prompt, spec, frames)
        if data is None:
            return None
    write(path, validate(data, slots))
    return data
