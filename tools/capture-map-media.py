#!/usr/bin/env python3
"""Take the 1080p preview and the minimap of maps, and find camera positions for them.

  python tools/capture-map-media.py --all                       both pictures of every installed map
  python tools/capture-map-media.py --map stormkeep --previews  one picture of one map
  python tools/capture-map-media.py --all --cameras-only        only maps/cameras/<map>.json; starts no game

The files go where the game looks for them, in data/core.pk3dir/maps/{previews,minimaps,cameras}. --out DIR makes the
same maps/... folders in DIR instead, to look the pictures over first. The game runs once per map, one at a time, and
not while another game is running on this machine. docs/MAP-MEDIA-PIPELINE.md explains the whole of it.
"""
import argparse
import contextlib
import os
import pathlib
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
DATA = ROOT / "data"
SOLVER = ROOT / "tools" / "map-cameras"
WINDOWS = os.name == "nt"
GAMES = r"^(godot|darkplaces|vortexarena)"


def find_godot():
    """The engine, by the same rules as every other script (tools/lib/find-godot.sh)."""
    if os.environ.get("GODOT"):
        return os.environ["GODOT"]
    shell = shutil.which("bash") or shutil.which("sh")
    if shell:
        found = subprocess.run([shell, "-c", '. tools/lib/find-godot.sh && find_godot "."'], cwd=ROOT,
                               stdout=subprocess.PIPE, text=True).stdout.strip()
        if found:
            if WINDOWS and re.match(r"^/[a-zA-Z]/", found):
                found = f"{found[1]}:{found[2:]}"
            path = pathlib.Path(found)
            return str(path if path.is_absolute() else ROOT / path)
    sys.exit("Godot (.NET build) not found: run './vx setup', or set GODOT to the executable.")


def running_games():
    """Games and engines running on this machine, as printable lines."""
    if WINDOWS:
        lines = subprocess.run(["tasklist", "/fo", "csv", "/nh"], stdout=subprocess.PIPE, text=True).stdout.splitlines()
        return [line for line in lines if re.match(GAMES, line.lstrip('"'), re.IGNORECASE)]
    if not shutil.which("pgrep"):
        sys.exit("pgrep is needed to check that no other game is running.")
    return subprocess.run(["pgrep", "-il", GAMES], stdout=subprocess.PIPE, text=True).stdout.splitlines()


def wait_for_turn(wait):
    told = False
    while games := running_games():
        if not wait:
            sys.exit("Another game is running, and two at once can use up the memory of a shared machine:\n  "
                     + "\n  ".join(games) + "\nTry again when it has ended, or pass --wait.")
        if not told:
            print("Waiting for another game to end:", *games, sep="\n  ", flush=True)
            told = True
        time.sleep(15)


def stop(process):
    """End a process and what it started."""
    def send(how):
        if WINDOWS:
            process.kill()
        else:
            with contextlib.suppress(ProcessLookupError):
                os.killpg(process.pid, how)

    if process.poll() is None:
        send(signal.SIGTERM)
        try:
            process.wait(10)
        except subprocess.TimeoutExpired:
            if not WINDOWS:
                send(signal.SIGKILL)
            process.wait()


@contextlib.contextmanager
def display(native):
    """The environment to start the game in. On Linux that is a display of its own that nobody sees."""
    env = dict(os.environ)
    if native or not sys.platform.startswith("linux"):
        yield env
        return
    if not shutil.which("Xvfb"):
        sys.exit("Xvfb is not installed. Install it (Debian: apt install xvfb), or pass --native-display.")
    server = subprocess.Popen(["Xvfb", "-displayfd", "1", "-screen", "0", "1920x1080x24", "-nolisten", "tcp"],
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, start_new_session=True)
    try:
        number = server.stdout.readline().strip()
        if not number:
            sys.exit("Xvfb did not start.")
        env["DISPLAY"] = f":{number}"
        env.pop("WAYLAND_DISPLAY", None)
        yield env
    finally:
        stop(server)


def solver(*args, **options):
    # Build first with ErrorsOnly so MSBuild warnings never mix into `--list` stdout.
    build = subprocess.run(
        ["dotnet", "build", str(SOLVER), "-c", "Release", "-v", "q", "-nologo", "/clp:ErrorsOnly"],
        cwd=ROOT, stdout=subprocess.DEVNULL)
    if build.returncode:
        return build
    return subprocess.run(["dotnet", "run", "--no-build", "--project", str(SOLVER), "-c", "Release", "--",
                           "--data", str(DATA), *args], cwd=ROOT, **options)


def user_dir():
    """Where the game keeps the player's files, as in game/UserPaths.cs."""
    return pathlib.Path(os.environ.get("VORTEX_USERDIR") or pathlib.Path.home() / "XonData")


def capture(godot, name, kinds, env, timeout):
    """Run the game for one map. Returns None, or what went wrong. `kinds` maps "preview"/"minimap" to a folder."""
    with tempfile.TemporaryDirectory(prefix="map-media-", ignore_cleanup_errors=True) as scratch:
        scratch = pathlib.Path(scratch)
        out, home = scratch / "out", scratch / "user"
        out.mkdir()
        home.mkdir()
        # The player's own settings must not show in the pictures, but their saved cameras count.
        cameras = user_dir() / "maps" / "cameras" / f"{name}.json"
        if cameras.is_file():
            (home / "maps" / "cameras").mkdir(parents=True)
            shutil.copy(cameras, home / "maps" / "cameras")
        command = [godot, "--path", str(ROOT), "--audio-driver", "Dummy", "--windowed", "--resolution", "640x360",
                   "--capture-map-media", name, "--capture-out", str(out), *(f"--capture-{kind}" for kind in kinds),
                   "--cvar", "vid_fullscreen", "0", "--cvar", "gl_picmip", "0", "--cvar", "gl_texturecompression", "0", "--no-save-config"]
        log = scratch / "game.log"
        with log.open("wb") as sink:
            game = subprocess.Popen(command, cwd=ROOT, stdout=sink, stderr=subprocess.STDOUT,
                                    env=env | {"VORTEX_USERDIR": str(home)}, start_new_session=not WINDOWS)
            try:
                code = game.wait(timeout)
            except subprocess.TimeoutExpired:
                code = None
            finally:
                stop(game)
        text = log.read_text("utf-8", "replace")
        said = [line for line in text.splitlines() if "[MapMedia]" in line]
        print(*(f"    {line}" for line in said), sep="\n", flush=True)
        files = {"preview": [f"{name}_preview.jpg"], "minimap": [f"{name}_minimap.png", f"{name}_minimap.json"]}
        missing = [f for kind in kinds for f in files[kind] if not (out / f).is_file()]
        if code != 0 or missing:
            why = f"took longer than {timeout} s" if code is None else f"exit code {code}" if code else f"no {', '.join(missing)}"
            return why if said else why + "\n" + "\n".join(text.splitlines()[-25:])
        for kind, folder in kinds.items():
            folder.mkdir(parents=True, exist_ok=True)
            for f in files[kind]:
                shutil.move(out / f, folder / f)
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    which = parser.add_mutually_exclusive_group(required=True)
    which.add_argument("--map", action="append", metavar="NAME", help="a map; may be given again")
    which.add_argument("--all", action="store_true", help="every map installed in data/")
    parser.add_argument("--previews", action="store_true", help="the 1920x1080 previews")
    parser.add_argument("--minimaps", action="store_true", help="the minimaps and their .json (default: both)")
    parser.add_argument("--cameras-only", action="store_true", help="find camera positions, take no pictures")
    parser.add_argument("--force", action="store_true", help="with --cameras-only: also replace cameras saved by hand")
    parser.add_argument("--missing", action="store_true", help="skip maps that already have the pictures asked for")
    parser.add_argument("--out", type=pathlib.Path, metavar="DIR", help="folder for the maps/... tree (default: data/core.pk3dir)")
    parser.add_argument("--no-build", action="store_true", help="use the game as it was last built")
    parser.add_argument("--native-display", action="store_true", help="on Linux, use this session's screen instead of Xvfb")
    parser.add_argument("--wait", action="store_true", help="wait for another running game instead of giving up")
    parser.add_argument("--timeout", type=int, default=300, metavar="S", help="seconds allowed for one map (default 300)")
    args = parser.parse_args()
    if args.cameras_only and (args.previews or args.minimaps):
        parser.error("--cameras-only takes no pictures")
    if args.force and not args.cameras_only:
        parser.error("--force is for --cameras-only")
    for name in args.map or []:
        if not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.+-]*", name):
            parser.error(f"'{name}' is not a map name")
    out = (args.out or DATA / "core.pk3dir").resolve()
    # Stopping the script must still stop the game and Xvfb.
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))

    chosen = [part for name in args.map or [] for part in ("--map", name)] or ["--all"]
    if args.cameras_only:
        return solver(*chosen, "--out", str(out), *(["--force"] if args.force else [])).returncode

    names = args.map
    if args.all:
        listing = solver("--list", stdout=subprocess.PIPE, text=True)
        names = [line.strip() for line in listing.stdout.splitlines()
                 if re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.+-]*", line.strip())]
        if listing.returncode or not names:
            sys.exit(f"No maps found in {DATA / 'maps'}: './vx setup' installs them.")
    both = args.previews == args.minimaps
    kinds = {}
    if both or args.previews:
        kinds["preview"] = out / "maps" / "previews"
    if both or args.minimaps:
        kinds["minimap"] = out / "maps" / "minimaps"

    todo = {}
    for name in names:
        have = {"preview": f"{name}_preview.jpg", "minimap": f"{name}_minimap.json"}
        wanted = {k: d for k, d in kinds.items() if not (args.missing and (d / have[k]).is_file())}
        if wanted:
            todo[name] = wanted
    if not todo:
        print("Nothing to do: every map has its pictures.")
        return 0

    godot = find_godot()
    wait_for_turn(args.wait)
    if not args.no_build:
        print("Building the game", flush=True)   # Debug is the build Godot loads from a project folder
        if subprocess.run(["dotnet", "build", "VortexArena.csproj", "-c", "Debug", "-v", "q", "-nologo"], cwd=ROOT).returncode:
            return 1
    failed = {}
    with display(args.native_display) as env:
        for i, (name, wanted) in enumerate(todo.items(), 1):
            wait_for_turn(args.wait)
            print(f"[{i}/{len(todo)}] {name}", flush=True)
            began = time.monotonic()
            if error := capture(godot, name, wanted, env, args.timeout):
                failed[name] = error
                print(f"    FAILED: {error}", flush=True)
            else:
                print(f"    ok, {time.monotonic() - began:.0f} s", flush=True)
    print(f"{len(todo) - len(failed)} of {len(todo)} maps done, in {out / 'maps'}")
    if failed:
        print("Failed:", ", ".join(failed))
    return 1 if failed else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
