#!/usr/bin/env python3
"""Unpack a release zip, start the game in it, and fail unless a real match runs.

  python tools/boot-package.py dist/VortexArena-0.2.0-linux-x86_64.zip --expect-version 0.2.0
  python tools/boot-package.py dist/VortexArena-0.2.0-linux-x86_64-core.zip --data DIR   # a core zip has no content
  python tools/boot-package.py dist/linux-client --data data                             # an export folder

Both kinds of build load a map with two bots and no window. A client build also joins its own server. A dedicated
build answers `status` on its console and must have no local player. Any engine error, a missing .NET runtime or a
bad exit code fails. Nothing outside the temporary folder is written: the game gets its own user folder there.
"""

from __future__ import annotations

import argparse
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import zipfile

ERROR = re.compile(r"^\s*(?:USER )?(?:SCRIPT )?ERROR:|Unhandled exception|^Unhandled Exception", re.M)
ANSI = re.compile(r"\x1b\[[0-9;]*m")
HOSTFXR = {"Windows": "hostfxr.dll", "Linux": "libhostfxr.so", "Darwin": "libhostfxr.dylib"}


def fail(message: str, log: str = "") -> None:
    if log:
        print("--- last 60 lines of the game's output ---\n" + "\n".join(log.splitlines()[-60:]))
    sys.exit(f"BOOT TEST FAILED: {message}")


def unpack(package: pathlib.Path, into: pathlib.Path) -> pathlib.Path:
    if platform.system() == "Darwin":   # zipfile loses the symlinks and modes an .app needs
        subprocess.run(["ditto", "-xk", str(package), str(into)], check=True)
    else:
        with zipfile.ZipFile(package) as z:
            z.extractall(into)
            if os.name != "nt":
                for info in z.infolist():
                    if mode := (info.external_attr >> 16) & 0o777:
                        os.chmod(into / info.filename, mode)
    roots = [p for p in into.iterdir() if p.is_dir()]
    if len(roots) != 1:
        fail(f"{package.name} should hold one folder, found {sorted(p.name for p in roots)}")
    return roots[0]


def find_program(root: pathlib.Path) -> pathlib.Path:
    patterns = ["VortexArena.app/Contents/MacOS/VortexArena", "VortexArena.exe", "vortexarena-dedicated.exe",
                "VortexArena.x86_64", "vortexarena-dedicated.x86_64", "VortexArena.arm64", "vortexarena-dedicated.arm64"]
    found = [root / p for p in patterns if (root / p).is_file()]
    if len(found) != 1:
        fail(f"expected one game program in {root}, found {[p.name for p in found]}")
    return found[0]


def check_dotnet(program: pathlib.Path) -> None:
    base = program.parent.parent / "Resources" if platform.system() == "Darwin" else program.parent
    folders = list(base.glob("data_VortexArena_*"))
    if not folders:
        fail(f"no data_VortexArena_* folder beside {program.name}: the .NET half of the export is missing")
    for folder in folders:
        for name in ("VortexArena.dll", "VortexArena.Server.dll", HOSTFXR[platform.system()]):
            if not (folder / name).is_file():
                fail(f"{folder.name}/{name} is missing")
        # A composite ReadyToRun component records the name of its native image.
        # A stripped package can still boot by compiling the server at first use.
        # Standalone assemblies (including builds without ReadyToRun) have no owner.
        image = folder / "VortexArena.r2r.dll"
        server = folder / "VortexArena.Server.dll"
        if image.name.encode() + b"\0" in server.read_bytes():
            if not image.is_file() or not image.stat().st_size:
                fail(f"{folder.name}/{image.name} is missing or empty, required by {server.name}")


def ask_console(game: subprocess.Popen, stop: threading.Event) -> None:
    """Ask for the version and status every 5 s, then quit. A Linux build holds its output back when it is not
    writing to a terminal, so waiting to see that the map has loaded would never end."""
    try:
        for _ in range(6):
            if stop.wait(5):
                return
            game.stdin.write(b"version\nstatus\n")   # type: ignore[union-attr]
            game.stdin.flush()   # type: ignore[union-attr]
        game.stdin.write(b"quit\n")   # type: ignore[union-attr]
        game.stdin.flush()   # type: ignore[union-attr]
    except OSError:
        pass   # the game has gone; its exit code and output decide the result


def run(program: pathlib.Path, args: list[str], home: pathlib.Path, console: bool, limit: int) -> tuple[int, str]:
    env = {**os.environ, "HOME": str(home), "XDG_DATA_HOME": str(home), "XDG_CONFIG_HOME": str(home),
           "APPDATA": str(home), "LOCALAPPDATA": str(home), "VORTEX_USERDIR": str(home)}
    print("$", program.name, *args, flush=True)
    game = subprocess.Popen([str(program), *args], cwd=home, env=env, stdin=subprocess.PIPE,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    stop = threading.Event()
    if console:
        threading.Thread(target=ask_console, args=(game, stop), daemon=True).start()
    timed_out = threading.Event()

    def give_up() -> None:
        timed_out.set()
        game.kill()
    timer = threading.Timer(limit, give_up)
    timer.start()
    try:
        log = ANSI.sub("", game.stdout.read().decode("utf-8", "replace")).replace("\r", "")   # type: ignore[union-attr]
        code = game.wait()
    finally:
        timer.cancel()
        stop.set()
        if game.poll() is None:
            game.kill()
    if timed_out.is_set():
        fail(f"still running after {limit} s", log)
    return code, log


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")   # a Windows console cannot print every name
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("package", type=pathlib.Path)
    ap.add_argument("--data", type=pathlib.Path, help="content folder, for a package without its own")
    ap.add_argument("--map", default="stormkeep")
    ap.add_argument("--expect-version", help="fail unless the game reports this version")
    ap.add_argument("--port", type=int, default=26099)
    ap.add_argument("--limit", type=int, default=180, help="seconds before a stuck game is stopped")
    ap.add_argument("--save-log", type=pathlib.Path)
    args = ap.parse_args()

    work = pathlib.Path(tempfile.mkdtemp(prefix="vortex-boot-"))
    try:
        root = args.package if args.package.is_dir() else unpack(args.package, work / "package")
        program = find_program(root.resolve())
        dedicated = "dedicated" in program.name
        check_dotnet(program)
        if platform.system() == "Darwin":   # content added after signing breaks the seal, and macOS calls the app damaged
            seal = subprocess.run(["codesign", "--verify", "--deep", "--strict", str(program.parents[2])],
                                  capture_output=True, text=True)
            if seal.returncode != 0:
                fail(f"the app's signature is not valid: {seal.stderr.strip()}")

        home = work / "home"
        home.mkdir(parents=True)
        common = ["--gametype", "dm", "--bots", "2", "--port", str(args.port)]
        if args.data:
            common += ["--data", str(args.data.resolve())]
        if dedicated:
            code, log = run(program, ["--headless", "--dedicated", args.map, *common, "--cvar", "bot_join_empty", "1",
                                      "--quit-after-seconds", "60"], home, True, args.limit)
        else:
            code, log = run(program, ["--headless", "--host", args.map, *common, "+version",
                                      "--quit-after-seconds", "20"], home, False, args.limit)
        if args.save_log:
            args.save_log.write_text(log, encoding="utf-8")

        errors = [line for line in log.splitlines() if ERROR.search(line)]
        if errors:
            fail(f"{len(errors)} error line(s), first: {errors[0]}", log)
        # Before the missing lines: a game that was killed at launch says nothing, and how it ended is the only clue.
        if code != 0:
            how = f"signal {-code}" if code < 0 else f"exit code {code}"
            fail(f"the game ended with {how}" + ("" if log.strip() else " and printed nothing"), log)
        wanted = [f"waypoints for '{args.map}'"]
        wanted += (["DEDICATED: no local client", "players: 2 (2 bots)"] if dedicated
                   else ["listen server on 127.0.0.1:", "handshake accepted"])
        for text in wanted:
            if text not in log:
                fail(f"the output never said '{text}'", log)
        if dedicated and "handshake accepted" in log:
            fail("a local player joined the dedicated server", log)
        version = re.search(r"VortexArena \w+ version: (\S+)", log)
        if args.expect_version:
            got = version[1] if version else "nothing"
            if got.split("+")[0] != args.expect_version.lstrip("v"):
                fail(f"the game reports version {got}, expected {args.expect_version}", log)
        print(f"boot test passed: {program.name}, version {version[1] if version else 'unknown'}")
        return 0
    finally:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
