"""Labelled contact sheets made with FFmpeg only, so both Python runtimes can build them."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import tempfile

import media

FONT = "/System/Library/Fonts/Supplemental/Arial.ttf"
COLUMNS, ROWS = 3, 4


def sheets(source, shots, folder, prefix):
    """shots is [(label, seconds)]. Labels may only hold letters, digits, spaces and dots."""
    folder.mkdir(parents=True, exist_ok=True)
    per_sheet = COLUMNS * ROWS
    results = []
    with tempfile.TemporaryDirectory(dir=folder) as scratch, ThreadPoolExecutor(4) as pool:
        def grab(item):
            index, (label, seconds) = item
            path = Path(scratch) / f"f{index:05d}.jpg"
            picture = ("scale=384:216:force_original_aspect_ratio=decrease,pad=384:216:(ow-iw)/2:(oh-ih)/2,"
                       f"drawtext=fontfile={FONT}:text='{label}':x=6:y=6:fontsize=20:"
                       "fontcolor=white:box=1:boxcolor=black@0.7")
            media.run("-ss", f"{seconds:.3f}", "-i", source, "-map", "0:V:0", "-frames:v", "1",
                      "-vf", picture, "-q:v", "4", path)
            return path

        paths = list(pool.map(grab, enumerate(shots)))
        for number, offset in enumerate(range(0, len(paths), per_sheet)):
            group = paths[offset:offset + per_sheet]
            listing = Path(scratch) / "list.txt"
            listing.write_text("".join(f"file '{path.name}'\nduration 1\n" for path in group))
            sheet = folder / f"{prefix}-{number:03d}.jpg"
            media.run("-f", "concat", "-safe", "1", "-i", listing,
                      "-vf", f"tile={COLUMNS}x{ROWS}:padding=4:color=black", "-frames:v", "1", "-q:v", "4", sheet)
            results.append(sheet.resolve())
    return results
