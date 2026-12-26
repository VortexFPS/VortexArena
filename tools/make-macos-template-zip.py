#!/usr/bin/env python3
"""Wrap a raw macOS export-template binary in the zip Godot's macOS exporter opens.

The Windows and Linux exporters take the template binary itself. The macOS exporter instead opens
custom_template/release as a zip and reads `macos_template.app/` out of it, so a raw Mach-O from
`lipo` cannot be used directly: the export stops with "Could not find template app to export".

  make-macos-template-zip.py --app <godot>/misc/dist/macos_template.app --release <binary> --out <zip>

--app is the empty app bundle from the Godot source tree of the SAME engine version. The binary is stored
as Contents/MacOS/godot_macos_release.universal, the name the exporter looks for. There is no debug binary:
only release exports use this template, and leaving it out roughly halves the download.

Entries are written in a fixed order with a fixed date, so the same inputs give the same zip.
"""

from __future__ import annotations

import argparse
import pathlib
import sys
import zipfile

ROOT_NAME = "macos_template.app"
BINARY = f"{ROOT_NAME}/Contents/MacOS/godot_macos_release.universal"
FAT_MAGIC = b"\xca\xfe\xba\xbe"
REQUIRED = ("Contents/Info.plist", "Contents/PkgInfo", "Contents/Resources/icon.icns")
DATE = (1980, 1, 1, 0, 0, 0)


def add(zf: zipfile.ZipFile, name: str, data: bytes, mode: int) -> None:
    info = zipfile.ZipInfo(name, DATE)
    info.create_system = 3  # Unix, so the permission bits below are read as such
    info.compress_type = zipfile.ZIP_DEFLATED
    info.external_attr = (0o100000 | mode) << 16
    zf.writestr(info, data, compresslevel=9)


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--app", type=pathlib.Path, required=True)
    ap.add_argument("--release", type=pathlib.Path, required=True)
    ap.add_argument("--out", type=pathlib.Path, required=True)
    args = ap.parse_args()

    for rel in REQUIRED:
        if not (args.app / rel).is_file():
            print(f"error: {args.app / rel} is missing; --app must be Godot's misc/dist/{ROOT_NAME}",
                  file=sys.stderr)
            return 1
    binary = args.release.read_bytes()
    if binary[:4] != FAT_MAGIC:
        print(f"error: {args.release} is not a universal (multi-architecture) Mach-O binary", file=sys.stderr)
        return 1

    args.out.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(args.out, "w") as zf:
        for path in sorted(p for p in args.app.rglob("*") if p.is_file()):
            add(zf, f"{ROOT_NAME}/{path.relative_to(args.app).as_posix()}", path.read_bytes(), 0o644)
        add(zf, BINARY, binary, 0o755)
    print(f"{args.out}  {args.out.stat().st_size} bytes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
