#!/usr/bin/env python3
"""Makes docs/assets/nami-icon.ico from docs/assets/nami-icon.svg: the picture at 16, 32 and 48 pixels, drawn by Chrome.

Run it after a change of the SVG, on a machine with Chrome. nami-mcp serves both files (src/nami.mcp/src/icon.ts).

usage: favicon.py [path of Chrome]
"""
import pathlib
import struct
import subprocess
import sys
import tempfile

CHROME = sys.argv[1] if len(sys.argv) > 1 else "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
ASSETS = pathlib.Path(__file__).resolve().parents[2] / "docs" / "assets"
SIZES = (16, 32, 48)


def drawn(size, folder):
    page, picture = folder / f"{size}.html", folder / f"{size}.png"
    page.write_text(f'<style>html,body{{margin:0;background:transparent}}img{{display:block}}</style>'
                    f'<img src="{(ASSETS / "nami-icon.svg").as_uri()}" width="{size}" height="{size}">', encoding="utf-8")
    subprocess.run([CHROME, "--headless", "--disable-gpu", "--hide-scrollbars", "--allow-file-access-from-files", "--default-background-color=00000000",
                    f"--user-data-dir={folder / 'profile'}", f"--window-size={size},{size}", f"--screenshot={picture}", page.as_uri()], check=True, capture_output=True, timeout=60)
    data = picture.read_bytes()
    if struct.unpack(">II", data[16:24]) != (size, size):
        raise SystemExit(f"Chrome drew {struct.unpack('>II', data[16:24])} instead of {size} pixels.")
    return data


with tempfile.TemporaryDirectory() as folder:
    pictures = [drawn(size, pathlib.Path(folder)) for size in SIZES]
# An icon file: a header, one entry of 16 bytes for each picture, then the pictures as PNG.
offset = 6 + 16 * len(pictures)
entries = b""
for size, data in zip(SIZES, pictures, strict=True):
    entries += struct.pack("<BBBBHHII", size, size, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
(ASSETS / "nami-icon.ico").write_bytes(struct.pack("<HHH", 0, 1, len(pictures)) + entries + b"".join(pictures))
