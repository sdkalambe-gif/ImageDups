import sys
from pathlib import Path


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: ConvertHeicToJpg.cmd <folder>", file=sys.stderr)
        return 2

    source = Path(sys.argv[1]).expanduser()
    if not source.is_dir():
        print(f"Folder not found: {source}", file=sys.stderr)
        return 2

    try:
        from PIL import Image, ImageOps
        from pillow_heif import register_heif_opener
    except ImportError:
        print(
            "HEIC support is not installed. Run: "
            "python -m pip install pillow pillow-heif",
            file=sys.stderr,
        )
        return 2

    register_heif_opener()
    files = sorted(
        (
            path
            for path in source.rglob("*")
            if path.is_file() and path.suffix.lower() == ".heic"
        ),
        key=lambda path: str(path).casefold(),
    )

    converted = 0
    skipped = 0
    failed = 0

    for heic_file in files:
        jpg_file = heic_file.with_suffix(".jpg")
        if jpg_file.exists():
            print(f"Skipped (JPG already exists): {jpg_file}")
            skipped += 1
            continue

        try:
            with Image.open(heic_file) as image:
                image = ImageOps.exif_transpose(image).convert("RGB")
                image.save(jpg_file, format="JPEG", quality=95)
            print(f"Converted: {heic_file}")
            converted += 1
        except (OSError, ValueError) as error:
            print(f"Failed to convert {heic_file}: {error}", file=sys.stderr)
            failed += 1

    print(f"Finished: {converted} converted, {skipped} skipped, {failed} failed.")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
