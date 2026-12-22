#!/usr/bin/env python3
"""Copy data/ for a dedicated server, leaving out the pictures, sounds, fonts and demos only a client uses.

  python tools/copy-server-content.py data dist/linux-dedicated/data

Files inside map packs (.pk3) are filtered too; most of the size is there. Models stay, because the server takes
hit boxes and attachment points from them. The list below names what to LEAVE OUT, so a new kind of file is kept
until somebody has checked that a server never opens it.

Checked 2026-12-22 by logging every file a dedicated server opened, with bots, in seven modes on seven maps (dm with
a map change, ctf, as, ons, nb, cts, tka). It opened no sound. The only pictures and fonts it opened were the menu
skin's; servers no longer build the menu. The same runs on the reduced content logged no error or missing file, and a client
with the full content joined and loaded the map. A server neither sends its packs to players nor compares them.
"""

from __future__ import annotations

import pathlib
import shutil
import sys
import warnings
import zipfile

CLIENT_ONLY = {
    ".png", ".jpg", ".jpeg", ".tga", ".dds", ".pcx", ".xpm",   # pictures
    ".ogg", ".mp3", ".wav",                                    # sound and music
    ".ttf", ".otf", ".woff", ".woff2",                         # fonts
    ".dem",                                                    # demos
}


def client_only(name: str) -> bool:
    return pathlib.PurePosixPath(name).suffix.lower() in CLIENT_ONLY and not name.startswith("licenses/")


# Some packs hold the same licence text twice. Both copies are kept, as they were.
warnings.filterwarnings("ignore", message="Duplicate name")


def copy_pack(source: pathlib.Path, dest: pathlib.Path) -> None:
    with zipfile.ZipFile(source) as old, zipfile.ZipFile(dest, "w", zipfile.ZIP_DEFLATED) as new:
        for info in old.infolist():
            if not client_only(info.filename):
                new.writestr(info, old.read(info))   # the entry keeps its mode bits, which mark symlinks


def main() -> int:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    source, dest = pathlib.Path(sys.argv[1]).resolve(), pathlib.Path(sys.argv[2]).resolve()
    if dest == source or source in dest.parents:
        sys.exit(f"error: {dest} is inside {source}")
    if dest.exists() and any(dest.iterdir()):
        sys.exit(f"error: {dest} is not empty")
    before = after = 0
    for path in sorted(p for p in source.rglob("*") if p.is_file()):
        name = path.relative_to(source).as_posix()
        before += path.stat().st_size
        if client_only(name):
            continue
        target = dest / name
        target.parent.mkdir(parents=True, exist_ok=True)
        if path.suffix.lower() == ".pk3":
            copy_pack(path, target)
        else:
            shutil.copy2(path, target)
        after += target.stat().st_size
    print(f"    server content: {after / 1e6:.0f} MB of {before / 1e6:.0f} MB")
    return 0


if __name__ == "__main__":
    sys.exit(main())
