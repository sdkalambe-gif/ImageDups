import json
import os
import re
import shutil
import subprocess
import sys
from datetime import datetime
from pathlib import Path
from typing import Dict, List, Optional


MEDIA_EXTENSIONS = {
    ".3g2", ".3gp", ".arw", ".asf", ".avi", ".avif", ".bmp", ".cr2",
    ".cr3", ".dng", ".divx", ".f4v", ".flv", ".gif", ".heic", ".heif",
    ".icns", ".ico", ".j2k", ".jfif", ".jpe", ".jpeg", ".jp2", ".jpg",
    ".jxl", ".m2ts", ".m2v", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg",
    ".mpg", ".mts", ".mxf", ".nef", ".ogv", ".orf", ".png", ".raf",
    ".rm", ".rmvb", ".rw2", ".tif", ".tiff", ".ts", ".vob", ".webm",
    ".webp", ".wmv",
}
MONTHS = (
    "Jan", "Feb", "Mar", "Apr", "May", "Jun",
    "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
)
DATE_TAGS = (
    "DateTimeOriginal",
    "MediaCreateDate",
    "TrackCreateDate",
    "CreateDate",
    "DateCreated",
)
DATE_PATTERN = re.compile(r"^\s*(\d{4})[:\-](\d{2})[:\-](\d{2})")


def path_key(path: Path) -> str:
    return os.path.normcase(os.path.abspath(path))


def capture_date(record: dict) -> Optional[datetime]:
    for tag in DATE_TAGS:
        value = record.get(tag)
        if not isinstance(value, str):
            continue
        match = DATE_PATTERN.match(value)
        if match is None:
            continue
        try:
            return datetime(*(int(part) for part in match.groups()))
        except ValueError:
            continue
    return None


def read_metadata(exiftool: str, files: List[Path]) -> Dict[str, dict]:
    records = {}
    for start in range(0, len(files), 100):
        batch = files[start : start + 100]
        command = [
            exiftool,
            "-json",
            *[f"-{tag}" for tag in DATE_TAGS],
            *(str(path) for path in batch),
        ]
        result = subprocess.run(
            command,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        if result.stderr.strip():
            print(result.stderr.strip(), file=sys.stderr)
        try:
            batch_records = json.loads(result.stdout)
        except json.JSONDecodeError as error:
            if result.returncode != 0:
                raise RuntimeError(
                    f"ExifTool failed with exit code {result.returncode} "
                    "and returned invalid JSON."
                ) from error
            raise RuntimeError(f"Could not read ExifTool output: {error}") from error
        if result.returncode != 0:
            print(
                f"ExifTool returned exit code {result.returncode}; "
                f"continuing with metadata for {len(batch_records)} readable file(s).",
                file=sys.stderr,
            )
        for record in batch_records:
            source_file = record.get("SourceFile")
            if source_file:
                records[path_key(Path(source_file))] = record
    return records


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: SortMediaByMonth.cmd <folder>", file=sys.stderr)
        return 2

    source = Path(sys.argv[1]).expanduser()
    if not source.is_dir():
        print(f"Folder not found: {source}", file=sys.stderr)
        return 2
    source = source.resolve()

    exiftool = shutil.which("exiftool")
    if exiftool is None:
        local_app_data = os.environ.get("LOCALAPPDATA")
        if local_app_data:
            installed_exiftool = (
                Path(local_app_data) / "Programs" / "ExifTool" / "exiftool.exe"
            )
            if installed_exiftool.is_file():
                exiftool = str(installed_exiftool)
    if exiftool is None:
        print(
            "ExifTool was not found. Install ExifTool and add exiftool.exe to PATH.",
            file=sys.stderr,
        )
        return 2

    files = sorted(
        (
            path
            for path in source.rglob("*")
            if path.is_file() and path.suffix.lower() in MEDIA_EXTENSIONS
        ),
        key=lambda path: str(path).casefold(),
    )
    if not files:
        print("No supported image or video files found.")
        return 0

    try:
        metadata = read_metadata(exiftool, files)
    except (OSError, RuntimeError) as error:
        print(error, file=sys.stderr)
        return 1

    moved = 0
    already_organized = 0
    failed = 0

    for media_file in files:
        record = metadata.get(path_key(media_file), {})
        date = capture_date(record)
        if date is None:
            try:
                date = datetime.fromtimestamp(media_file.stat().st_mtime)
            except OSError as error:
                print(f"Could not get a date for {media_file}: {error}", file=sys.stderr)
                failed += 1
                continue
            print(f"No capture date; using last-modified date for: {media_file}")

        month_folder = source / f"{MONTHS[date.month - 1]} {date.year:04d}"
        target = month_folder / media_file.name
        if path_key(target) == path_key(media_file):
            already_organized += 1
            continue

        stem = target.stem
        suffix = target.suffix
        number = 1
        while target.exists():
            target = month_folder / f"{stem} ({number}){suffix}"
            number += 1

        try:
            month_folder.mkdir(parents=True, exist_ok=True)
            shutil.move(str(media_file), str(target))
            moved += 1
        except OSError as error:
            print(f"Could not move {media_file}: {error}", file=sys.stderr)
            failed += 1

    print(
        f"Finished: {moved} moved, {already_organized} already organized, "
        f"{failed} failed."
    )
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
