"""Compare the new lab build to the archived eight-map coverage and a second export."""
import argparse
import json
from pathlib import Path
from statistics import median

from check_joins import digest, read, require
from motion import MAPS, STYLES


def verify(name, first, repeat, old):
    def check(condition, detail):
        require(condition, f"{name} / {detail}")

    motion = read(first, "motion")
    compact = read(first, "joins")
    dense = read(first / "reference", "joins")
    tour, again = read(first, "tour"), read(repeat, "tour")
    check(tour["name"] == motion["name"] == again["name"] == name, "mixed maps")
    check(compact["hash"] == dense["hash"] == old["hash"] == read(repeat, "joins")["hash"], "collision")
    for k in ("seed", "joints", "partial", "turns", "flat", "Ambiguous", "Unsupported", "fitted", "risers"):
        check(compact[k] == dense[k] == old[k], k)
    check(tour["bspHash"] == again["bspHash"], "source changed")
    check([s["name"] for s in tour["styles"]] == list(STYLES), "incomplete set")
    totals = {}
    for mode, a, b in zip(STYLES, tour["styles"], again["styles"], strict=True):
        label = mode + ".bin"
        before = next(x for x in old["log"] if x["arm"] == mode)
        reference = next(x for x in dense["log"] if x["arm"] == mode)
        check(b["name"] == mode and reference["walls"] == before["walls"], "style order or control count")
        check(before["digest"] == digest(first / "reference" / label), "dense control changed")
        check(not (first / label).samefile(repeat / label), "repeat must be independent")
        check(a["digest"] == digest(first / label) == b["digest"] == digest(repeat / label), "mesh replay")
        check(0 < a["walls"] < before["walls"] and a["vertices"] < 3 * a["walls"], "no simplification")
        check(a["floors"] == before["floors"] and a["checks"] == old["joints"] and
              a["caps"] == before["caps"], "changed paving or join coverage")
        totals[mode] = dict(a, before=before["walls"], beforeMs=reference["wallMs"])
    expected = {(k, s) for k in old["cameras"] for s in STYLES}
    for item in motion["surveys"]:
        expected.remove((item["id"], item["style"]))
        check(not any(item["delta"].values()), f"survey mismatch {item}")
    check(not expected, "missing survey")
    rays = read(first, "sight")
    check(rays["rays"] == old["sight"]["rays"] and [c["arm"] for c in rays["changes"]] == list(STYLES),
          "sightline set changed")
    for c in rays["changes"]:
        before = next(x for x in old["sight"]["changes"] if x["arm"] == c["arm"])
        check(c["shortened"] == 0 and c["lengthened"] == before["lengthened"], "changed sightlines")
    extra = {"atelier": "room", "runningman": "soffit", "solarium": "corner", "catharsis": "corner", "fuse": "door"}
    want = ["stairs"] + ([extra[name]] if name in extra else [])
    check([t["id"] for t in motion["paths"]] == want, "missing path")
    tracks = []
    for t in motion["paths"]:
        frames = t["frames"]
        check(len(frames) == 13 and len({tuple(f["eye"]) for f in frames}) == 13, "static or missing frame")
        summary = {}
        for style in STYLES:
            sequence = [frame["arms"][style] for frame in frames]
            for index, entry in enumerate(sequence):
                check(entry["image"] == f"{t['id']}-{style}-{index:02}.ppm", "wrong frame")
                check(entry["changed"] == 0, "silhouette changed")
                check(entry["shown"] > 0 and entry["outline"] > 0, "invisible figure")
                check(0 <= entry["contrast"] <= 1 and 0 < entry["visible"] <= 1, "invalid score")
                check((first / entry["image"]).stat().st_size == 800 * 450 * 3 + 15, "incomplete frame")
            scores = [s["contrast"] for s in sequence]
            summary[style] = dict(contrast=scores, visible=[s["visible"] for s in sequence],
                                  median=median(scores), worstFrame=scores.index(min(scores))+1)
        tracks.append(dict(id=t["id"], foot=t["foot"], cameras=[[f["eye"], f["target"]] for f in frames],
                           styles=summary))
    return dict(seed=compact["seed"], bspHash=tour["bspHash"], collisionHash=compact["hash"],
                pairs=compact["joints"], rays=rays["rays"], cameras=len(old["cameras"]), styles=totals, paths=tracks)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("first", type=Path)
    parser.add_argument("repeat", type=Path)
    parser.add_argument("--record", type=Path)
    args = parser.parse_args()
    old = read(Path(__file__).parent / "evidence", "joins")
    pinned = read(Path(__file__).parent / "evidence", "motion")
    results = {m: verify(m, args.first / m, args.repeat / m, old[m]) for m in MAPS}
    for name, result in results.items():
        record = pinned[name]
        require(result["bspHash"] == record["bspHash"], f"{name} / source changed")
        for mode in STYLES:
            require(result["styles"][mode]["digest"] == record["styles"][mode]["digest"],
                    f"{name} / {mode} changed since review")
        for path, control in zip(result["paths"], record["paths"], strict=True):
            require(all(path[k] == control[k] for k in ("id", "foot", "cameras")),
                    f"{name} / path moved")
    for style in STYLES:
        a = [d["styles"][style] for d in results.values()]
        print(style, "wall triangles", sum(x["before"] for x in a), "->", sum(x["walls"] for x in a),
              "indexed vertices", sum(x["vertices"] for x in a))
    if args.record:
        args.record.write_text(json.dumps(results, allow_nan=False, indent=2) + "\n")
    print("PASS  Archived controls, independent replay, geometry, coverage, sightlines and silhouettes")


if __name__ == "__main__":
    main()
