#!/usr/bin/env python3
"""Run warmups and two interleaved release comparisons on vx decorate --profile-pairs output."""

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import shutil
import statistics
import subprocess

ROOT = Path(__file__).resolve().parents[1]
ARMS = ("original", "themed")
# Discard both warmups. Reverse the order of the second pair to reduce cache and temperature bias.
SCHEDULE = (("warm", ARMS), ("ab", ARMS), ("ba", ARMS[::-1]))
METRICS = ("avg_fps", "p50_ms", "p95_ms", "p99_ms", "low1_fps", "draws_p50",
           "util_gpu_busy", "util_rcpu", "hitch_time_ms", "max_ms")


def check_inputs(folder, requested):
    maps = requested or sorted(p.stem for p in (folder / "themed").glob("*.vmap"))
    if not maps or len(set(maps)) != len(maps):
        raise ValueError("Expected one or more distinct map names")
    for name in maps:
        if not re.fullmatch(r"[A-Za-z0-9_-]+", name):
            raise ValueError(f"Invalid map name {name}")
        for arm in ARMS:
            path = folder / arm / (name + ".vmap")
            if not path.exists():
                raise FileNotFoundError(path)
        baked = folder / "themed" / (name + ".vmap.cache") / "baked.vcache"
        if not baked.is_file() or not baked.stat().st_size:
            raise FileNotFoundError(baked)
    return maps


def metrics(path):
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    post = data.get("postload", {})
    log = data.get("logdata", {})
    env = log.get("env", "")
    if (log.get("debug_build", True) or "godot-context=release" not in env or "csharp=Release" not in env
            or post.get("frames", 0) < 120 or post.get("draws_p50", 0) <= 0 or data.get("postload_secs") != 20):
        raise ValueError(f"Invalid release profile or insufficient post-load frames in {path}")
    return dict(session=data["session"], env=env, frames=post["frames"], duration_s=post["duration_s"],
                **{k: post[k] for k in METRICS})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path, help="New directory prepared by vx decorate --profile-pairs")
    parser.add_argument("maps", nargs="*", help="Optional subset of map stems")
    parser.add_argument("--seconds", type=int, default=65, help="Total seconds per run, first 20 excluded")
    parser.add_argument("--scenario", choices=("demo", "idle"), default="demo")
    parser.add_argument("--check", action="store_true", help="Verify input pairs and print schedule without launching")
    args = parser.parse_args()
    folder = args.folder.resolve()
    names = check_inputs(folder, args.maps)
    if args.seconds < 35:
        parser.error("Allow at least 15 seconds after the post-load cutoff")
    print(f"{len(names)} maps, {6 * len(names)} release runs, {args.seconds}s each, {args.scenario}")
    shell = shutil.which("powershell.exe") or shutil.which("pwsh.exe")
    if not args.check and not shell:
        parser.error("Run on Windows with PowerShell and a windows-client release export")
    prefix = datetime.now(timezone.utc).strftime("decor_%Y%m%d_%H%M%S")
    output = ROOT / "_scratch" / (prefix + ".json")
    report = {"seconds": args.seconds, "scenario": args.scenario, "maps": {}}
    for name in names:
        runs = {arm: [] for arm in ARMS}
        for pair, order in SCHEDULE:
            for arm in order:
                label = f"{prefix}_{name}_{pair}_{arm}"
                path = folder / arm / (name + ".vmap")
                print(f"{pair} {path}", flush=True)
                if args.check:
                    continue
                raw = ROOT / "_scratch" / f"perf_{label}.json"
                if raw.exists():
                    raise FileExistsError(raw)
                subprocess.run([shell, "-NoProfile", "-File", str(ROOT / "tools/perf-run.ps1"),
                                "-Label", label, "-Map", str(path), "-MapArm", arm, "-Secs", str(args.seconds),
                                "-Scenario", args.scenario], cwd=ROOT, check=True)
                result = metrics(raw)
                if report.setdefault("environment", result["env"]) != result["env"]:
                    raise ValueError(f"Profiler environment changed during the comparison in {raw}")
                if pair != "warm":
                    runs[arm].append(result)
        if args.check:
            continue
        means = {arm: {k: statistics.mean(row[k] for row in runs[arm]) for k in METRICS} for arm in ARMS}
        report["maps"][name] = {"samples": runs, "means": means,
                                "themed_minus_original": {k: means["themed"][k] - means["original"][k] for k in METRICS}}
        output.write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf-8")
        print(f"Saved {output}", flush=True)


if __name__ == "__main__":
    main()
