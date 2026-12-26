"""Check complete output against another run, or the committed measurement records."""
import hashlib
import json
import sys
from pathlib import Path

from gallery import ARMS, MAPS


def require(ok, message):
    if not ok:
        raise ValueError(message)


def stable(path):
    run = json.loads(path.read_text())
    del run["shellMs"], run["baseline"]["solveMs"]
    for arm in ("grammar", "wfc"):
        del run[arm]["choice"], run[arm]["geometry"]
    return run


def digest(path):
    return hashlib.sha256(path.read_bytes()).digest()


def verify(folder, reference):
    count = 0
    for name in MAPS:
        filename = name + ".json"
        run = stable(folder / filename)
        require(run == stable(reference / filename), f"{name} changed outside performance fields")
        require(run["name"] == name and run["seed"] == 47, name)
        require(run["grammar"]["localRepair"]["repaired"] == run["wfc"]["tries"], "missing repairs")
        require(run["wfc"]["misses"] == 0 and run["spans"] > 0, "unresolved span")
        anchors = (folder / (name + ".tsv")).read_text().splitlines()[1:]
        require(len(set(line.split("\t")[0] for line in anchors)) == len(anchors) == run["spans"], name)
        if (reference / (name + ".tsv")).exists():
            require(digest(folder / (name + ".tsv")) == digest(reference / (name + ".tsv")), "source mapping")
        for view in run["cameras"]:
            for arm in (*ARMS, "unguarded"):
                if arm == "unguarded" and view["Kind"] != "exterior":
                    continue
                src = folder / f"{name}-{view['Kind']}-{arm}.ppm"
                require(src.stat().st_size == 800 * 450 * 3 + 15, str(src))
                if (reference / src.name).exists():
                    require(digest(src) == digest(reference / src.name), str(src))
                    count += 1
    print(f"PASS: four reports match, including cameras, depth counts, collision and mesh hashes. {count} images byte-compared.")


if __name__ == "__main__":
    verify(Path(sys.argv[1]), Path(sys.argv[2]))
