"""Verify two independent exports and one audit. Optionally save the review record."""
import argparse
import hashlib
import json
from pathlib import Path

from joins import ARMS, MAPS, camera


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        h = hashlib.sha256()
        for part in iter(lambda: stream.read(1 << 20), b""):
            h.update(part)
        return h.hexdigest()


def read(root, file):
    return json.loads((root / (file + ".json")).read_text())


def verify(name, first, repeat, history):
    def check(condition, message):
        require(condition, f"{name} / {message}")

    data = read(first, "joins")
    copy = read(repeat, "joins")
    check(first.resolve() != repeat.resolve(), "need two exports")
    check(data["name"] == name and data["seed"] == 47, "map or seed")
    check(data["joints"] > data["partial"] > 0 and data["turns"] > 0, "no changing headroom or turns")
    reference = read(first, "baseline")
    check(reference["Seed"] == 47 and reference["Passed"], "solver seed or fairness")
    check(digest(first / "baseline.bin") == reference["digest"], "baseline stream hash")
    if name in history:
        old = history[name]
        check(data["hash"] == old["hash"], "collision differs from archived control")
        check(reference["digest"] == old["repeated"]["baseline.bin"], "solver differs from archived control")
        check(data["log"][0]["digest"] == old["repeated"]["stone.bin"], "previous stone mismatch")
    check([r["arm"] for r in data["log"]] == list(ARMS), "missing treatments")
    for record in (data, copy):
        for item in record["log"]:
            arm = item["arm"]
            if arm != "previous":
                check(item["checks"] == record["joints"], f"{arm} disconnected")
            path = arm + ".bin"
            folder = first if record is data else repeat
            check(not (first / path).samefile(repeat / path), f"{arm} reuses its first stream")
            check(digest(folder / path) == item["digest"], f"{arm} stream hash")
    def stable(d):
        fixed = {k: v for k, v in d.items() if k not in ("log", "planMs")}
        fixed["log"] = [{k: v for k, v in a.items() if not k.endswith("Ms")} for a in d["log"]]
        return fixed
    check(stable(data) == stable(copy), "repeat mismatch")
    shots = read(first, "study")
    check(shots == read(repeat, "study"), "camera drift")
    cameras, expected, captures = {}, set(), []
    for shot in shots["shots"]:
        arena, view, arm = Path(shot["path"]).stem.split("-")
        check(arena == name and arm in ARMS and shot["mesh"] == arm + ".bin", "shot identity")
        key = camera(shot)
        check(cameras.setdefault(view, key) == key and key[2] == 76, "camera mismatch")
        check((view, arm) not in expected, "duplicate shot")
        expected.add((view, arm))
        if (first / shot["path"]).is_file():
            captures.append(shot["path"])
    check({"corner", "stairs", "mitre", "room"} <= cameras.keys(), "missing camera")
    check(len(expected) == len(cameras) * len(ARMS), "missing arm")
    depth = read(first, "depth")
    expected.update((view, "baseline") for view in cameras)
    check(len(expected) == len(depth) and expected == {(d["id"], d["arm"]) for d in depth}, "depth matrix")
    for d in depth:
        if d["arm"] in ARMS[1:]:
            check(not d["depth"]["uncovered"], f"{d['id']} {d['arm']} open ray")
    sight = read(first, "sight")
    check(sight["rays"] > 0 and [s["arm"] for s in sight["changes"]] == ["baseline", *ARMS], "ray matrix")
    for row in sight["changes"]:
        if row["arm"] in ARMS[1:]:
            check(row["shortened"] == 0, f"{row['arm']} shorter sightline")
        del row["segments"]
    if name == "runningman":
        # Both sides meet the same station even though the soffit steps down 160.
        for sign in (1, -1):
            sides = [span["Nodes"] for span in data["fitted"] if span["Wall"]["X"] == sign * 65536
                     and span["Wall"]["D"] == -1024]
            check({p["Head"] for side in sides for p in side
                   if p["X"] == -512 * sign and p["Foot"] == -300} == {-96, -256}, "broken soffit")
            check(any(p["X"] == -600 * sign and p["Foot"] == p["Head"] == -256
                      for side in sides for p in side), "broken stair runout")
    if name == "fuse":
        check(data["risers"] == 64, "unexpected number of protected stair fronts")
    data["baseline"] = reference
    data["cameras"] = cameras
    data["captures"] = captures
    data["sight"] = sight
    data["depth"] = {v: {d["arm"]: d["depth"] for d in depth if d["id"] == v} for v in cameras}
    print(f"{name:12} {len(cameras)} views   {data['joints']:4} strips   {sight['rays']:3} rays   {len(captures):2} captures")
    return data


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("first", type=Path)
    p.add_argument("repeat", type=Path)
    p.add_argument("--record", type=Path)
    args = p.parse_args()
    history = read(Path(__file__).parent / "evidence", "sections")
    checked = {m: verify(m, args.first / m, args.repeat / m, history) for m in MAPS}
    if args.record:
        args.record.write_text(json.dumps(checked, indent=2, allow_nan=False) + "\n")
    print("PASS  Two exports, control hashes, matched cameras, seam and sightline checks")


if __name__ == "__main__":
    main()
