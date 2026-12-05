import os
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Optional


def find_exiftool() -> Optional[str]:
    exiftool = shutil.which("exiftool")
    if exiftool is not None:
        return exiftool

    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        installed_exiftool = (
            Path(local_app_data) / "Programs" / "ExifTool" / "exiftool.exe"
        )
        if installed_exiftool.is_file():
            return str(installed_exiftool)
    return None


def is_motion_photo_candidate(path: Path) -> bool:
    name = path.name.casefold()
    return name.endswith((".mp", ".mp.jpg", ".mp.jpeg"))


def extract_video(exiftool: str, source: Path) -> bytes:
    result = subprocess.run(
        [exiftool, "-b", "-MotionPhotoVideo", str(source)],
        capture_output=True,
        check=False,
    )
    if result.stderr.strip():
        print(
            result.stderr.decode("utf-8", errors="replace").strip(),
            file=sys.stderr,
        )
    if result.returncode != 0:
        raise RuntimeError(f"ExifTool failed with exit code {result.returncode}.")
    if len(result.stdout) < 12 or result.stdout[4:8] != b"ftyp":
        raise RuntimeError("No embedded MP4 video was found.")
    return result.stdout


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: ExtractMotionPhotoToMp4.cmd <folder>", file=sys.stderr)
        return 2

    source = Path(sys.argv[1]).expanduser()
    if not source.is_dir():
        print(f"Folder not found: {source}", file=sys.stderr)
        return 2
    source = source.resolve()

    exiftool = find_exiftool()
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
            if path.is_file() and is_motion_photo_candidate(path)
        ),
        key=lambda path: str(path).casefold(),
    )
    if not files:
        print("No Pixel Motion Photo files found.")
        return 0

    extracted = 0
    skipped = 0
    failed = 0

    for motion_photo in files:
        mp4_file = motion_photo.with_suffix(".mp4")
        if mp4_file.exists():
            print(f"Skipped (MP4 already exists): {mp4_file}")
            skipped += 1
            continue

        try:
            video = extract_video(exiftool, motion_photo)
            mp4_file.write_bytes(video)
            print(f"Extracted: {mp4_file}")
            extracted += 1
        except (OSError, RuntimeError) as error:
            print(f"Failed to extract {motion_photo}: {error}", file=sys.stderr)
            failed += 1

    print(
        f"Finished: {extracted} extracted, {skipped} skipped, {failed} failed."
    )
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
