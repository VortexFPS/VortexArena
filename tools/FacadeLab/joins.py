"""Pack matched arena captures into a standalone HTML comparison."""
import base64
import json
import math
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

MAPS = {
    "finalrage": "Final Rage", "fuse": "Fuse", "runningman": "Runningman",
    "catharsis": "Catharsis", "afterslime": "Afterslime", "atelier": "Atelier",
    "stormkeep": "Stormkeep", "solarium": "Solarium",
}
ARMS = ("previous", "tide", "basalt", "porcelain")


def camera(shot):
    eye, target, fov = shot["eye"], shot["target"], shot["fov"]
    if (len(eye) != 3 or len(target) != 3 or eye == target or not 0 < fov < 180
            or not all(math.isfinite(v) for v in (*eye, *target, fov))):
        raise ValueError(f"Invalid camera for {shot['path']}")
    return [eye, target, fov]


def captures(src):
    views = {}
    for shot in json.loads((src / "study.json").read_text())["shots"]:
        name = shot["path"]
        match = re.fullmatch(r"([a-z0-9]+)-([a-zA-Z0-9_]+)-([a-z]+)\.png", name)
        if not match or match[1] != src.name or match[3] not in ARMS:
            raise ValueError(f"Unexpected capture name {name} in {src}")
        view, arm = match[2], match[3]
        path = src / name
        if not path.is_file():
            continue
        with path.open("rb") as source:
            header = source.read(24)
        if len(header) != 24 or header[:8] != b"\x89PNG\r\n\x1a\n" or header[12:16] != b"IHDR":
            raise ValueError(f"Invalid PNG {path}")
        size = struct.unpack(">II", header[16:24])
        key = camera(shot)
        group = views.setdefault(view, {"camera": key, "size": size, "images": {}})
        if (key, size) != (group["camera"], group["size"]):
            raise ValueError(f"Camera or resolution mismatch at {path}")
        if arm in group["images"]:
            raise ValueError(f"Duplicate shot {path}")
        group["images"][arm] = path
    if not views:
        raise ValueError(f"No capture files found for {src.name}")
    return views


def bundle(root, target):
    encoder = shutil.which("magick") or shutil.which("convert")
    if not encoder:
        raise SystemExit("Install ImageMagick to encode the review.")
    maps = {key: {"title": title, "views": captures(root / key)} for key, title in MAPS.items()}
    count = views = 0
    def encode(path):
        jpg = subprocess.check_output([encoder, str(path), "-strip", "-sampling-factor",
                                       "4:4:4", "-quality", "90", "jpg:-"])
        return "data:image/jpeg;base64," + base64.b64encode(jpg).decode("ascii")

    for name, arena in maps.items():
        for key, view in arena["views"].items():
            views += 1
            for arm, path in view["images"].items():
                view["images"][arm] = encode(path)
                count += 1
            # Never wipe between two different rendering pipelines.
            view["cpu"] = {arm: encode(root / name / f"{name}-{key}-{arm}.ppm")
                           for arm in ("baseline", "tide")}
    template = Path(__file__).with_name("joins.template").read_text(encoding="utf-8")
    payload = json.dumps(maps, separators=(",", ":")).replace("<", "\\u003c")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(template.replace("__STUDY__", payload), encoding="utf-8")
    print(f"{len(maps)} maps, {views} cameras, {count} captures packaged in {target}")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: python3 joins.py INPUT_DIRECTORY OUTPUT.html")
    bundle(Path(sys.argv[1]), Path(sys.argv[2]))
