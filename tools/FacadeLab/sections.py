"""Validate two geometry runs, then bundle matched Godot captures into one HTML file."""
import base64
import hashlib
import json
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).parent
MAPS = ("finalrage", "fuse", "runningman", "catharsis")


def read(path):
    return json.loads(path.read_text())


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def collect(folder, repeat, output=None):
    if not __debug__:
        raise RuntimeError("Run verification with assertions enabled")
    verify_only = output is None
    encoder = shutil.which("magick") or shutil.which("convert")
    if not encoder and not verify_only:
        raise SystemExit("Install ImageMagick to encode the review.")
    report = {}
    images = {}
    for name in MAPS:
        src = folder / name
        ctrl = read(HERE / "evidence" / (name + ".json"))
        stats = read(src / "stats.json")
        assert stats["name"] == name and stats["hash"] == ctrl["collisionHash"]
        assert ctrl["seed"] == 47
        views = {}
        keys = {}
        shots = read(src / "study.json")["shots"]
        assert shots == read(repeat / name / "study.json")["shots"]
        for s in shots:
            _, view, arm = Path(s["path"]).stem.split("-")
            key = [s["eye"], s["target"], s["fov"]]
            assert key == keys.setdefault(view, key) and s["mesh"] == arm + ".bin"
            path = src / s["path"]
            if verify_only or not path.exists():
                continue
            header = path.read_bytes()[:24]
            assert header[:8] == b"\x89PNG\r\n\x1a\n" and header[16:] == bytes.fromhex("00000500000002d0")
            jpg = subprocess.check_output([encoder, str(path), "-sampling-factor", "4:4:4", "-quality", "92", "jpg:-"])
            views.setdefault(view, {})[arm] = "data:image/jpeg;base64," + base64.b64encode(jpg).decode()
        for view in keys:
            if not verify_only:
                assert {"baseline", "stone"} <= views[view].keys(), (name, view)
        assert "stairs" in keys
        if not verify_only and name == "finalrage":
            assert {"hand", "metal", "previous"} <= views["stairs"].keys()
        hashes = {}
        for mesh in sorted({s["mesh"] for s in shots}):
            value = digest(src / mesh)
            assert value == digest(repeat / name / mesh), mesh
            hashes[mesh] = value
        for arm in stats["log"]:
            arm["Paths"] = [p for p in arm["Paths"] if p["reference"]]
        arms = {a["arm"]: a for a in stats["log"]}
        assert arms["stone"]["wallHash"] == arms["metal"]["wallHash"]
        assert arms["stone"]["floorHash"] != arms["metal"]["floorHash"]
        if name == "finalrage":
            assert arms["hand"]["floorHash"] == arms["stone"]["floorHash"]
            assert arms["hand"]["wallHash"] != arms["stone"]["wallHash"]
            for arm, depth in (("hand", 10), ("stone", 8)):
                sides = arms[arm]["Paths"]
                assert len(sides) == 2 and {s["depth"] for s in sides} == {depth}
                for side in sides:
                    assert {n["Head"] for n in side["Nodes"]} == {256}
        if name in ("fuse", "runningman"):
            assert arms["stone"]["Fitted"] > 0
        sight = read(src / "sight.json")
        assert sight["rays"] == ctrl["rays"] and sight["routes"] == ctrl["routes"]
        assert {a["arm"] for a in sight["changes"]} == {m[:-4] for m in hashes}
        for change in sight["changes"]:
            if change["arm"] in arms:
                assert change["shortened"] == 0, (name, change)
        if name == "catharsis":
            assert 3851 in stats["limited"]
        report[name] = dict(stats, repeated=hashes, cameras=keys, depth=read(src / "depth.json"),
                            sight=sight,
                            captures={v: list(a) for v, a in views.items()})
        images[name] = dict(views=views, keys=keys)
    if verify_only:
        checked = read(HERE / "evidence" / "sections.json")
        for name, m in report.items():
            for key in ("cameras", "repeated", "hash", "depth", "sight"):
                assert m[key] == checked[name][key], (name, key)
        print("Four collision hashes, matched cameras, mesh streams and depth records verified")
        return
    template = (HERE / "sections.template").read_text()
    output.mkdir(exist_ok=True, parents=True)
    (output / "sections.html").write_text(template.replace("__DATA__", json.dumps(images)))
    (output / "sections.json").write_text(json.dumps(report, indent=2) + "\n")
    print(sum(len(a) for m in images.values() for a in m["views"].values()), "screenshots verified")


if __name__ == "__main__":
    collect(*map(Path, sys.argv[1:]))
