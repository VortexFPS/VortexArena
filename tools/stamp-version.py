#!/usr/bin/env python3
"""Write one version number into everything a build reports it from.

  python tools/stamp-version.py v0.2.0-alpha     # before exporting a release
  python tools/stamp-version.py --clear          # back to an unstamped development tree

Two places hold it, and this sets both:

  version.props      (not committed) read by Directory.Build.props. The console, the server list and rcon
                     report this, prerelease suffix included.
  project.godot      application/config/version. Godot copies it into the Windows file details and the macOS
                     bundle, because the version fields in export_presets.cfg are blank. Both systems accept
                     numbers only, so "0.2.0-alpha" is written as "0.2.0".

The release workflow stamps its own checkout. Do not commit the project.godot line it writes.
"""

from __future__ import annotations

import argparse
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
PROJECT = ROOT / "project.godot"
PROPS = ROOT / "version.props"
SEMVER = re.compile(r"^v?((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))(-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$")
LINE = re.compile(r'^config/version=.*\n', re.M)
ANCHOR = 'config/name="VortexArena"\n'


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("version", nargs="?")
    ap.add_argument("--clear", action="store_true")
    args = ap.parse_args()
    if bool(args.version) == args.clear:
        ap.error("give a version, or --clear")

    with PROJECT.open(encoding="utf-8", newline="") as f:
        raw = f.read()
    eol = "\r\n" if "\r\n" in raw else "\n"
    text = LINE.sub("", raw.replace("\r\n", "\n"))

    if args.clear:
        PROPS.unlink(missing_ok=True)
        done = "version stamp removed"
    else:
        match = SEMVER.match(args.version)
        if not match:
            print(f"error: '{args.version}' is not a version like v1.2.3 or v1.2.3-alpha.1", file=sys.stderr)
            return 1
        numbers, full = match[1], match[1] + (match[2] or "")
        if text.count(ANCHOR) != 1:
            print(f"error: cannot find {ANCHOR.strip()} in project.godot", file=sys.stderr)
            return 1
        text = text.replace(ANCHOR, f'{ANCHOR}config/version="{numbers}"\n')
        PROPS.write_text(f"<Project>\n  <PropertyGroup>\n    <Version>{full}</Version>\n"
                         f"  </PropertyGroup>\n</Project>\n", encoding="utf-8")
        done = f"stamped {full} (file details: {numbers})"

    with PROJECT.open("w", encoding="utf-8", newline="") as f:
        f.write(text.replace("\n", eol))
    print(done)
    return 0


if __name__ == "__main__":
    sys.exit(main())
