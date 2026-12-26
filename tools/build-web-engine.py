#!/usr/bin/env python3
"""Build the pinned single-threaded Godot archive and shell for .NET browser-wasm."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import sys
import zipfile

from lib.web_engine import WEB_LOCK, build_marker


ROOT = WEB_LOCK.parents[3]
SOURCE_URL = "https://github.com/godotengine/godot.git"
ARCHIVE = "libgodot.web.template_release.wasm32.nothreads.a"
SHELL = "godot.web.template_release.wasm32.nothreads.mono.zip"
MODULE_JS = (
    "modules/webrtc/library_godot_webrtc.js",
    "modules/websocket/library_godot_websocket.js",
    "modules/webxr/native/library_godot_webxr.js",
)


def git(src: Path, *args: str) -> str:
    return subprocess.check_output(["git", "-C", src, *args], text=True).strip()


def prepare_source(src: Path, engine: dict, clone: list[str], apply: list[str]) -> None:
    if not src.exists():
        src.parent.mkdir(parents=True, exist_ok=True)
        subprocess.run(clone, check=True)
    if not (src / ".git").exists() or git(src, "rev-parse", "HEAD") != engine["revision"]:
        raise ValueError(f"{src} must be a checkout of {engine['revision']}")
    if git(src, "diff", "--name-only") or git(src, "ls-files", "--others", "--exclude-standard"):
        raise ValueError(f"{src} has unstaged or untracked source changes")
    if (src / "custom.py").exists():
        raise ValueError(f"{src / 'custom.py'} would override the locked SCons configuration")
    if git(src, "write-tree") == git(src, "rev-parse", "HEAD^{tree}"):
        subprocess.run(apply, check=True)
    if git(src, "write-tree") != engine["patched_tree"]:
        raise ValueError(f"{src} does not match the pinned patched source tree")


def build(args: argparse.Namespace) -> None:
    lock = json.loads(WEB_LOCK.read_text(encoding="utf-8"))
    src = args.src.resolve()
    engine = lock["engine"]
    patches = [str(WEB_LOCK.parent / patch["file"]) for patch in lock["patches"]]
    for path, patch in zip(patches, lock["patches"]):
        if hashlib.sha256(Path(path).read_bytes()).hexdigest() != patch["sha256"]:
            raise ValueError(f"patch hash mismatch: {path}")

    scons = [sys.executable, "-m", "SCons", "-C", str(src), f"-j{args.jobs}", *lock["scons"]]
    clone = ["git", "clone", "--depth", "1", "--branch", engine["upstream_tag"], SOURCE_URL, str(src)]
    apply = ["git", "-C", str(src), "apply", "--index", *patches]
    marker = build_marker(lock)
    print(f"Web engine source {engine['revision']}", flush=True)
    if args.dry_run:
        if not src.exists():
            print(shlex.join(clone))
        print(shlex.join(apply))
        if not args.prepare_only:
            print(shlex.join(scons))
            print(f"Binary marker: {marker}")
        return

    if not args.prepare_only:
        compiler = subprocess.check_output(["emcc", "--version"], text=True).splitlines()[0]
        version = re.search(r"\) (\d+\.\d+\.\d+)\b", compiler)
        if version is None or version[1] != lock["emscripten"]:
            raise ValueError(f"expected Emscripten {lock['emscripten']}, got {compiler}")
        subprocess.run([sys.executable, "-m", "SCons", "--version"], check=True, stdout=subprocess.DEVNULL)
    prepare_source(src, engine, clone, apply)
    if args.prepare_only:
        return

    header = src / "platform/web/vortex_web_engine_id.gen.h"
    contents = f'#define VORTEX_WEB_ENGINE_ID "{marker}"\n'.encode("ascii")
    if not header.exists() or header.read_bytes() != contents:
        header.write_bytes(contents)
    subprocess.run(scons, check=True)

    archive = src / "bin" / ARCHIVE
    shell = src / "bin" / SHELL
    raw = archive.read_bytes()
    if not raw.startswith(b"!<arch>\n") or marker.encode("ascii") + b"\0" not in raw:
        raise ValueError(f"{archive} lacks the pinned engine marker")
    with zipfile.ZipFile(shell) as package:
        if not {"godot.html", "godot.js"}.issubset(package.namelist()) or package.testzip() is not None:
            raise ValueError(f"{shell} is not a valid Godot Web shell ZIP")

    print(f"Archive sha256 {hashlib.sha256(raw).hexdigest()}  {archive}")
    print(f"Shell   sha256 {hashlib.sha256(shell.read_bytes()).hexdigest()}  {shell}")
    if args.install:
        dest = ROOT / "tools/engine-templates/web"
        (dest / "libs").mkdir(parents=True, exist_ok=True)
        (dest / "post").mkdir(exist_ok=True)
        shutil.copyfile(archive, dest / "libgodot.a")
        shutil.copyfile(shell, dest / "godot.web.zip")
        for library in sorted((src / "platform/web/js/libs").glob("library_godot_*.js")):
            if not library.name.endswith(".externs.js"):
                shutil.copyfile(library, dest / "libs" / library.name)
        for module in MODULE_JS:
            library = src / module
            shutil.copyfile(library, dest / "libs" / library.name)
        shutil.copyfile(src / "platform/web/js/patches/patch_em_gl.js", dest / "post/patch_em_gl.js")
        print(f"Installed Web template in {dest}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--src", type=Path, default=ROOT / "_scratch/godot-web-src")
    parser.add_argument("--jobs", type=int, default=max(1, (os.cpu_count() or 2) - 1))
    parser.add_argument("--install", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--prepare-only", action="store_true", help="prepare the same source for a native build")
    args = parser.parse_args()
    if args.jobs < 1:
        parser.error("--jobs must be positive")
    if args.install and args.prepare_only:
        parser.error("--install requires a Web build")
    try:
        build(args)
    except (OSError, ValueError, subprocess.CalledProcessError, zipfile.BadZipFile) as exc:
        print(f"Web engine build failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
