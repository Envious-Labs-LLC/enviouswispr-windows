#!/usr/bin/env python3
"""Draw every Windows app icon picture from the Mac app icon.

Usage: python3 tools/brand/make-icons.py <EnviousWispr macOS checkout>
Needs rsvg-convert and Pillow. Source: assets/app-icon/AppIcon.svg there, which keeps a
100 px margin around an 824 px tile. Windows icons fill the picture, so this crops to the tile.
"""
import io
import pathlib
import struct
import subprocess
import sys

from PIL import Image

ASSETS = pathlib.Path(__file__).resolve().parents[2] / "src/Production/EnviousWispr.App/Assets"
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
STORE = {
    "Square150x150Logo": (150, 150),
    "Square310x310Logo": (310, 310),
    "Square44x44Logo": (44, 44),
    "Square44x44Logo.targetsize-24_altform-unplated": (24, 24),
    "Square71x71Logo": (71, 71),
    "StoreLogo": (50, 50),
    "Wide310x150Logo": (310, 150),
}

svg = pathlib.Path(sys.argv[1]) / "assets/app-icon/AppIcon.svg"
# 4x scale: the tile sits at 400..3696. An 8 px edge at 1024 px matches the earlier Windows icon.
png = subprocess.run(["rsvg-convert", "-w", "4096", str(svg)], check=True, capture_output=True).stdout
tile = Image.open(io.BytesIO(png)).convert("RGBA").crop((400, 400, 3696, 3696))
edge = round(tile.width * 8 / 1008)
master = Image.new("RGBA", (tile.width + 2 * edge,) * 2)
master.paste(tile, (edge, edge))


def at(size):
    return master.resize((size, size), Image.LANCZOS)


def png_bytes(image):
    out = io.BytesIO()
    image.save(out, "PNG", optimize=True)
    return out.getvalue()


(ASSETS / "Brand/EnviousWisprAppIcon.png").write_bytes(png_bytes(at(1024)))
for name, (width, height) in STORE.items():
    picture = Image.new("RGBA", (width, height))
    side = min(width, height)
    picture.paste(at(side), ((width - side) // 2, (height - side) // 2))
    (ASSETS / f"Store/{name}.png").write_bytes(png_bytes(picture))

frames = [png_bytes(at(size)) for size in ICO_SIZES]
offset = 6 + 16 * len(frames)
head = struct.pack("<HHH", 0, 1, len(frames))
for size, data in zip(ICO_SIZES, frames):
    head += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
(ASSETS / "Brand/EnviousWispr.ico").write_bytes(head + b"".join(frames))
