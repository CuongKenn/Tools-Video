"""Only publish complete artifacts. Cache keys contain inputs, never API keys."""
from contextlib import contextmanager
from hashlib import sha256
import json
import os
from pathlib import Path
import tempfile


def key(*values):
    return sha256(json.dumps(values, ensure_ascii=False, sort_keys=True).encode()).hexdigest()[:20]


def identity(path):
    path = Path(path).resolve()
    info = path.stat()
    return [str(path), info.st_size, info.st_mtime_ns]


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


@contextmanager
def staging(path):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=path.parent, prefix=".work-") as scratch:
        partial = Path(scratch) / path.name
        yield partial
        if not partial.is_file() or not partial.stat().st_size:
            raise ValueError(f"Không tạo được {path.name}.")
        os.replace(partial, path)


def write(path, data):
    with staging(path) as partial:
        partial.write_text(data if isinstance(data, str) else json.dumps(data, ensure_ascii=False, indent=2),
                           encoding="utf-8")


def cached(path, create):
    if path.is_file():
        return read(path)
    data = create()
    write(path, data)
    return data
