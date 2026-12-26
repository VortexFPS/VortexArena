"""Prepare or play the opt-in Facade Lab Debug build from a dedicated worktree."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess

from motion import MAPS, STYLES

LAB = Path(__file__).resolve().parent
ROOT = LAB.parents[1]
ASSEMBLY = ROOT / ".godot/mono/temp/bin/Debug/VortexArena.dll"


def run(*args, env=None):
    subprocess.run(list(map(str, args)), check=True, cwd=ROOT, env=env)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def prepare(root, data):
    for name in MAPS:
        path = data / "maps" / (name + ".pk3")
        if not path.is_file():
            raise SystemExit(f"Missing {path}. Set --data to the complete local data directory.")
    run("dotnet", "build", LAB, "-c", "Release")
    dll = LAB / "bin/Release/net8.0/FacadeLab.dll"
    for name in MAPS:
        run("dotnet", dll, "--tour", data / "maps", root / name, name,
            env=dict(os.environ, DOTNET_ROLL_FORWARD="Major"))
    run("dotnet", "build", "VortexArena.csproj", "-c", "Debug",
        f"-p:CustomAfterMicrosoftCommonTargets={LAB / 'Play/FacadeTour.targets'}")
    (root / "build.sha256").write_text(sha(ASSEMBLY), encoding="ascii")
    print(f"Prepared all eight maps in {root}")


def check_clients():
    if os.name == "nt":
        out = subprocess.check_output(["tasklist", "/FO", "CSV", "/NH"], text=True, errors="replace")
        names = [row[0] for row in csv.reader(out.splitlines()) if row]
    else:
        names = subprocess.check_output(["ps", "-A", "-o", "comm="], text=True).splitlines()
    for name in names:
        if Path(name.strip()).name.lower().startswith(("vortexarena", "godot", "darkplaces")):
            raise SystemExit(f"Client slot occupied by {name}. Wait for the existing process to exit.")


def play(root, data, args):
    stamp = root / "build.sha256"
    if not stamp.is_file() or not ASSEMBLY.is_file() or sha(ASSEMBLY) != stamp.read_text(encoding="ascii"):
        raise SystemExit("Missing or changed preview build. Run prepare again in this worktree.")
    for name in MAPS:
        m = json.loads((root / name / "tour.json").read_text())
        if name != m["name"] or [s["name"] for s in m["styles"]] != list(STYLES):
            raise SystemExit(f"Incomplete export for {name}")
    (root / "user").mkdir(exist_ok=True)
    env = dict(os.environ, VORTEX_FACADE_TOUR=str(root), VORTEX_FACADE_STYLE=args.style,
               VORTEX_NO_MASTER_QUERY="1", VORTEX_USERDIR=str(root / "user"),
               VORTEX_FACADE_SHOTS=str(args.shots.resolve()) if args.shots else "",
               VORTEX_FACADE_SMOKE="1" if args.smoke else "0")
    engine = args.godot or os.environ.get("GODOT")
    if not engine or not shutil.which(str(engine)):
        raise SystemExit("Use --godot or GODOT to point at the Godot .NET executable (console on Windows).")
    command = [shutil.which(str(engine)), "--path", ROOT, "--render-thread", "safe", "--windowed",
               "--data", data, "--map", args.map, "--port", str(args.port), "--maxplayers", "1",
               # Zero is the unmodified Debug default, which enables the graph.
               "--cvar", "cl_frameprofiler", "-1", "--cvar", "cl_welcome", "0"]
    if args.compatibility:
        command += ["--rendering-method", "gl_compatibility"]
    check_clients()
    if not args.smoke:
        run(*command, env=env)
        return
    if args.shots:
        args.shots.mkdir(parents=True, exist_ok=False)
    command += ["--audio-driver", "Dummy", "--resolution", "800x450", "--no-save-config",
                "--cvar", "sv_autopause", "0", "--cvar", "cl_idle_warmup", "0"]
    log = root / "smoke.log"
    print(f"Testing style and map changes. See {log}", flush=True)
    with log.open("wb") as stream:
        result = subprocess.run(command, cwd=ROOT, env=env, stdout=stream, stderr=subprocess.STDOUT, timeout=480)
    lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
    events = [line for line in lines if "[FacadeTour]" in line]
    print(*events, sep="\n")
    if (result.returncode or sum("smoke complete" in s for s in events) != 2
            or not any("transition passed map=" in s and f"style={args.style}" in s for s in events)
            or any("Exception" in s or "ERROR:" in s for s in lines)
            or (args.shots and (len(list(args.shots.glob("*.png"))) != 8
                                or len({sha(p) for p in args.shots.glob("*.png")}) != 8))):
        raise SystemExit(f"Preview smoke failed. See {log}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["prepare", "play"])
    parser.add_argument("--data", type=Path, default=ROOT / "data")
    parser.add_argument("--out", type=Path, default=ROOT / "_scratch/facade-tour")
    parser.add_argument("--map", choices=MAPS, default="finalrage")
    parser.add_argument("--style", choices=(*STYLES, "stock"), default="tide")
    parser.add_argument("--port", type=int, default=26953)
    parser.add_argument("--godot", type=Path, help="Godot .NET executable override")
    parser.add_argument("--compatibility", action="store_true", help="Use Godot's OpenGL renderer")
    parser.add_argument("--smoke", action="store_true", help="Cycle styles on two consecutive maps and exit")
    parser.add_argument("--shots", type=Path, help="With --smoke, capture the stairs then a player spawn to a new folder")
    args = parser.parse_args()
    if args.shots and not (args.action == "play" and args.smoke):
        parser.error("--shots requires play --smoke")
    if args.action == "prepare":
        prepare(args.out.resolve(), args.data.resolve())
    else:
        play(args.out.resolve(), args.data.resolve(), args)


if __name__ == "__main__":
    main()
