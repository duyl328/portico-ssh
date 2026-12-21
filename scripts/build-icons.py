#!/usr/bin/env python3
"""Generate Portico platform icon assets from the canonical SVG source.

Outputs:
  - apps/linux/data/io.portico.Portico.svg   (Freedesktop scalable icon)
  - apps/windows/src/Portico.Windows/Assets/Portico.ico (multi-resolution PNG-in-ICO)
  - apps/macos/Resources/AppIcon.icns        (Apple HIG padded squircle .icns)
  - assets/brand/portico-icon-512.png        (high-res raster preview for docs/README)

Usage:
  uv run --python 3.12 scripts/build-icons.py
"""

from __future__ import annotations

import shutil
import struct
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CANONICAL_SVG = ROOT / "assets" / "brand" / "portico-icon.svg"
LINUX_SVG = ROOT / "apps" / "linux" / "data" / "io.portico.Portico.svg"
WINDOWS_ICO = ROOT / "apps" / "windows" / "src" / "Portico.Windows" / "Assets" / "Portico.ico"
MACOS_ICNS = ROOT / "apps" / "macos" / "Resources" / "AppIcon.icns"
PREVIEW_PNG = ROOT / "assets" / "brand" / "portico-icon-512.png"

# Apple HIG macOS icon canvas (1024x1024 with ~100px safe margin around the 824px squircle
# and subtle grounding drop shadow so the light ceramic surface stands crisply on any wallpaper).
MACOS_SVG_TEMPLATE = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1024 1024" width="1024" height="1024">
  <defs>
    <filter id="mac-shadow" x="-12%" y="-10%" width="124%" height="128%">
      <feDropShadow dx="0" dy="18" stdDeviation="20" flood-color="#0F172A" flood-opacity="0.22"/>
      <feDropShadow dx="0" dy="4" stdDeviation="5" flood-color="#0F172A" flood-opacity="0.10"/>
    </filter>
    <linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0%" stop-color="#FFFFFF"/>
      <stop offset="100%" stop-color="#ECEFF4"/>
    </linearGradient>
    <linearGradient id="rim" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0%" stop-color="#0F172A" stop-opacity="0.06"/>
      <stop offset="100%" stop-color="#0F172A" stop-opacity="0.16"/>
    </linearGradient>
    <linearGradient id="arm-primary" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#1E2128"/>
      <stop offset="100%" stop-color="#0D0F13"/>
    </linearGradient>
    <linearGradient id="arm-secondary" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#7B8494"/>
      <stop offset="100%" stop-color="#4B5362"/>
    </linearGradient>
  </defs>
  <!-- Scale 112x112 squircle (in 128-unit space) to 824x824 centered in 1024x1024 -->
  <g transform="translate(512 512) scale(7.35714286) translate(-64 -64)">
    <path filter="url(#mac-shadow)" d="M 42 8 L 86 8 C 110 8 120 18 120 42 L 120 86 C 120 110 110 120 86 120 L 42 120 C 18 120 8 110 8 86 L 8 42 C 8 18 18 8 42 8 Z" fill="url(#bg)"/>
    <path d="M 42 8.75 L 86 8.75 C 109.5 8.75 119.25 18.5 119.25 42 L 119.25 86 C 119.25 109.5 109.5 119.25 86 119.25 L 42 119.25 C 18.5 119.25 8.75 109.5 8.75 86 L 8.75 42 C 8.75 18.5 18.5 8.75 42 8.75 Z" fill="none" stroke="url(#rim)" stroke-width="1.4"/>
    <path d="M 34 68 L 34 38 Q 34 30 42 30 L 86 30 Q 94 30 94 38 L 94 50 L 78 58 L 78 48.5 Q 78 46 75.5 46 L 52.5 46 Q 50 46 50 48.5 L 50 60 Z" fill="url(#arm-primary)"/>
    <path d="M 94 60 L 94 90 Q 94 98 86 98 L 42 98 Q 34 98 34 90 L 34 78 L 50 70 L 50 79.5 Q 50 82 52.5 82 L 75.5 82 Q 78 82 78 79.5 L 78 68 Z" fill="url(#arm-secondary)"/>
  </g>
</svg>
"""


def render_png(svg_path: Path, out_png: Path, size: int) -> None:
    subprocess.run(
        ["rsvg-convert", "-w", str(size), "-h", str(size), str(svg_path), "-o", str(out_png)],
        check=True,
    )


def write_ico(png_entries: list[tuple[int, bytes]], out_ico: Path) -> None:
    """Pack multiple PNG frames into a standard Vista+ PNG-in-ICO file."""
    count = len(png_entries)
    header = struct.pack("<HHH", 0, 1, count)
    offset = 6 + 16 * count
    directory = bytearray()
    payload = bytearray()

    for size, data in png_entries:
        dim = 0 if size >= 256 else size
        directory.extend(
            struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        )
        payload.extend(data)
        offset += len(data)

    out_ico.parent.mkdir(parents=True, exist_ok=True)
    out_ico.write_bytes(header + directory + payload)


def main() -> None:
    if not shutil.which("rsvg-convert"):
        raise SystemExit("rsvg-convert is required (install via `brew install librsvg`).")

    # 1. Sync Linux scalable Freedesktop SVG
    LINUX_SVG.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(CANONICAL_SVG, LINUX_SVG)
    print(f"Updated {LINUX_SVG.relative_to(ROOT)}")

    with tempfile.TemporaryDirectory(prefix="portico-icons-") as tmp_str:
        tmp = Path(tmp_str)

        # 2. Render 512px PNG preview
        render_png(CANONICAL_SVG, PREVIEW_PNG, 512)
        print(f"Generated {PREVIEW_PNG.relative_to(ROOT)}")

        # 3. Build multi-resolution Windows ICO (16..256px)
        ico_sizes = [16, 24, 32, 48, 64, 128, 256]
        ico_frames: list[tuple[int, bytes]] = []
        for size in ico_sizes:
            png_path = tmp / f"win_{size}.png"
            render_png(CANONICAL_SVG, png_path, size)
            ico_frames.append((size, png_path.read_bytes()))
        write_ico(ico_frames, WINDOWS_ICO)
        print(f"Generated {WINDOWS_ICO.relative_to(ROOT)} ({len(ico_sizes)} sizes)")

        # 4. Build macOS AppIcon.icns using Apple HIG safe margins + iconutil
        if shutil.which("iconutil"):
            mac_svg = tmp / "macos_master.svg"
            mac_svg.write_text(MACOS_SVG_TEMPLATE, encoding="utf-8")

            iconset = tmp / "AppIcon.iconset"
            iconset.mkdir()
            mac_specs = [
                ("icon_16x16.png", 16),
                ("icon_16x16@2x.png", 32),
                ("icon_32x32.png", 32),
                ("icon_32x32@2x.png", 64),
                ("icon_128x128.png", 128),
                ("icon_128x128@2x.png", 256),
                ("icon_256x256.png", 256),
                ("icon_256x256@2x.png", 512),
                ("icon_512x512.png", 512),
                ("icon_512x512@2x.png", 1024),
            ]
            for filename, px in mac_specs:
                render_png(mac_svg, iconset / filename, px)

            MACOS_ICNS.parent.mkdir(parents=True, exist_ok=True)
            subprocess.run(
                ["iconutil", "-c", "icns", str(iconset), "-o", str(MACOS_ICNS)],
                check=True,
            )
            print(f"Generated {MACOS_ICNS.relative_to(ROOT)}")
        else:
            print("Skipped AppIcon.icns (iconutil only available on macOS)")


if __name__ == "__main__":
    main()
