import sys
from pathlib import Path


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: ConvertNefToJpg.cmd <folder>", file=sys.stderr)
        return 2

    source = Path(sys.argv[1]).expanduser()
    if not source.is_dir():
        print(f"Folder not found: {source}", file=sys.stderr)
        return 2

    try:
        import rawpy
        from PIL import Image
    except ImportError:
        print(
            "NEF support is not installed. Run: "
            "python -m pip install rawpy Pillow",
            file=sys.stderr,
        )
        return 2

    files = sorted(
        (
            path
            for path in source.rglob("*")
            if path.is_file() and path.suffix.lower() == ".nef"
        ),
        key=lambda path: str(path).casefold(),
    )

    converted = 0
    skipped = 0
    failed = 0

    for nef_file in files:
        jpg_file = nef_file.with_suffix(".jpg")
        if jpg_file.exists():
            print(f"Skipped (JPG already exists): {jpg_file}")
            skipped += 1
            continue

        try:
            with rawpy.imread(str(nef_file)) as raw:
                rgb = raw.postprocess(
                    use_camera_wb=True,
                    output_color=rawpy.ColorSpace.sRGB,
                    output_bps=8,
                )
            Image.fromarray(rgb).save(jpg_file, format="JPEG", quality=95)
            print(f"Converted: {nef_file}")
            converted += 1
        except (OSError, ValueError, rawpy.LibRawError) as error:
            print(f"Failed to convert {nef_file}: {error}", file=sys.stderr)
            failed += 1

    print(f"Finished: {converted} converted, {skipped} skipped, {failed} failed.")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
