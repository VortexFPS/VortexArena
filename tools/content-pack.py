#!/usr/bin/env python3
"""Build the game-content pack that every platform's "core" zip shares.

  python tools/content-pack.py --key           # 12 hex digits naming the content in data/
  python tools/content-pack.py --name          # VortexArena-assets-<key>.zip
  python tools/content-pack.py --out FILE.zip  # write the pack, with everything under assets/data/

The key is a hash of the path and bytes of every file in data/, maps included. The launcher keeps packs by key, so
the key decides whether a player downloads 1.6 GB. It must change whenever any file does, and never otherwise.

The same content always produces the same zip, byte for byte: entries are sorted and carry a fixed date.
Build it on Linux or macOS for a release. A Windows checkout may hold CRLF text files, which gives a different key.
"""

from __future__ import annotations

import argparse
import hashlib
import pathlib
import shutil
import sys
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
CONTENT = ROOT / "data"
JUNK = {".DS_Store", "Thumbs.db", "desktop.ini"}
# Already compressed: deflating these costs minutes and saves about nothing.
STORED = {".pk3", ".png", ".jpg", ".ogg", ".mp3"}


def files(content: pathlib.Path) -> list[tuple[str, pathlib.Path]]:
    found = [(p.relative_to(content).as_posix(), p) for p in content.rglob("*")
             if p.is_file() and p.name not in JUNK]
    if not any(name.startswith("maps/") and name.endswith(".pk3") for name, _ in found):
        sys.exit(f"error: no compiled maps in {content / 'maps'}. Run tools/data/fetch-maps.py first.")
    return sorted(found)


def key(entries: list[tuple[str, pathlib.Path]]) -> str:
    total = hashlib.sha256()
    for name, path in entries:
        digest = hashlib.sha256()
        with path.open("rb") as f:
            while chunk := f.read(1 << 20):
                digest.update(chunk)
        total.update(f"{digest.hexdigest()}  {name}\n".encode())
    return total.hexdigest()[:12]


def write(entries: list[tuple[str, pathlib.Path]], out: pathlib.Path) -> None:
    with zipfile.ZipFile(out, "w", compresslevel=6) as pack:
        for name, path in entries:
            info = zipfile.ZipInfo(f"assets/data/{name}", date_time=(2020, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            info.compress_type = (zipfile.ZIP_STORED if path.suffix.lower() in STORED else zipfile.ZIP_DEFLATED)
            info.file_size = path.stat().st_size
            with path.open("rb") as src, pack.open(info, "w") as dst:
                shutil.copyfileobj(src, dst, 1 << 20)


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    what = ap.add_mutually_exclusive_group(required=True)
    what.add_argument("--key", action="store_true")
    what.add_argument("--name", action="store_true")
    what.add_argument("--out", type=pathlib.Path)
    ap.add_argument("--content", type=pathlib.Path, default=CONTENT)
    args = ap.parse_args()

    entries = files(args.content)
    if args.out:
        write(entries, args.out)
        print(f"wrote {args.out.name}: {len(entries)} files, {args.out.stat().st_size / 1e6:.0f} MB")
    else:
        k = key(entries)
        print(k if args.key else f"VortexArena-assets-{k}.zip")
    return 0


if __name__ == "__main__":
    sys.exit(main())
