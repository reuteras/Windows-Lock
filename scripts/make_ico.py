#!/usr/bin/env python3
"""Pack PNG renders of the app icon into a Windows .ico file (no dependencies).

Usage: scripts/make_ico.py PNG_DIR OUTPUT.ico

PNG_DIR must contain icon_16.png, icon_20.png, icon_24.png, icon_32.png, icon_40.png,
icon_48.png, icon_64.png and icon_256.png. Render 16 to 24 from assets/AppIcon/AppIcon-small.svg
and the rest from assets/AppIcon/AppIcon.svg. For example:
    for s in 16 20 24; do
        rsvg-convert -w $s -h $s assets/AppIcon/AppIcon-small.svg -o build/icon/icon_$s.png
    done
    for s in 32 40 48 64 256; do
        rsvg-convert -w $s -h $s assets/AppIcon/AppIcon.svg -o build/icon/icon_$s.png
    done

Every image is stored as PNG, which Windows reads in .ico files since Windows Vista.
"""

import struct
import sys
from pathlib import Path

SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


def main() -> None:
    """Read the PNGs named on the command line and write the .ico file."""
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    png_dir, output = Path(sys.argv[1]), Path(sys.argv[2])
    images = []
    for size in SIZES:
        data = (png_dir / f"icon_{size}.png").read_bytes()
        if data[:8] != b"\x89PNG\r\n\x1a\n":
            sys.exit(f"icon_{size}.png is not a PNG")
        width, height = struct.unpack(">II", data[16:24])
        if (width, height) != (size, size):
            sys.exit(f"icon_{size}.png is {width}x{height}, expected {size}x{size}")
        images.append((size, data))

    # ICONDIR, then one ICONDIRENTRY per image, then the image data.
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = len(header) + 16 * len(images)
    entries = b""
    body = b""
    for size, data in images:
        dim = size % 256  # 0 means 256
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        body += data
        offset += len(data)
    output.write_bytes(header + entries + body)
    print(f"Wrote {output} ({offset} bytes)")


if __name__ == "__main__":
    main()
