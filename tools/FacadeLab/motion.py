"""Pack matched CPU silhouette studies into one self-contained player."""
import base64
import json
import math
import re
import shutil
import subprocess
import sys
from pathlib import Path

MAPS = {
    "finalrage": "Final Rage", "fuse": "Fuse", "runningman": "Runningman",
    "catharsis": "Catharsis", "afterslime": "Afterslime", "atelier": "Atelier",
    "stormkeep": "Stormkeep", "solarium": "Solarium",
}
STYLES = ("tide", "basalt", "porcelain")


def encode_frame(folder, frame, encoder, fmt):
    # One horizontal strip per camera lets the player decode and display all
    # three styles atomically, including on a slow device during rapid scrubs.
    images, scores = [], []
    eye, target = frame["eye"], frame["target"]
    if (len(eye) != 3 or len(target) != 3 or eye == target
            or not all(math.isfinite(v) for v in (*eye, *target))):
        raise ValueError(f"Invalid camera in {folder}")
    for style in STYLES:
        arm = frame["arms"][style]
        image = arm["image"]
        if not re.fullmatch(r"[a-zA-Z0-9_.-]+\.ppm", image):
            raise ValueError(f"Expected a PPM file name, got {image!r}")
        path = folder / image
        with path.open("rb") as src:
            header = re.match(rb"P6\s+800\s+450\s+255(?:\r\n|\s)", src.read(64))
        if header is None or path.stat().st_size != header.end() + 800 * 450 * 3:
            raise ValueError(f"Expected one complete 800 × 450 RGB frame at {path}")
        pair = [arm["visible"], arm["contrast"]]
        if not all(type(v) in (float, int) and 0 <= v <= 1 for v in pair):
            raise ValueError(f"Invalid visibility or contrast measurement for {path}")
        scores.append(pair)
        images.append(str(path))
    data = subprocess.check_output([encoder, *images, "-resize", "640x360", "+append", "-strip", "-quality", "87", fmt + ":-"])
    return {"eye": eye, "target": target, "scores": scores,
            "strip": f"data:image/{fmt};base64," + base64.b64encode(data).decode("ascii")}


def bundle(root, output):
    encoder = shutil.which("magick") or shutil.which("convert")
    if not encoder:
        raise SystemExit("Install ImageMagick to build the offline player.")
    fmt = "webp" if b"webp" in subprocess.check_output([encoder, "-version"]).lower() else "jpeg"
    arenas = []
    count = 0
    for name, title in MAPS.items():
        folder = root / name
        source = json.loads((folder / "motion.json").read_text(encoding="utf-8"))
        if source["name"] != name or not source["paths"]:
            raise ValueError(f"Missing or mismatched paths in {folder}")
        paths = []
        for path in source["paths"]:
            if not path["frames"] or any(p["id"] == path["id"] for p in paths):
                raise ValueError(f"Empty or duplicate path {path['id']} in {folder}")
            frames = [encode_frame(folder, f, encoder, fmt) for f in path["frames"]]
            paths.append({"id": path["id"], "title": path["title"], "frames": frames})
            count += len(frames)
        arenas.append({"title": title, "paths": paths})
    template = Path(__file__).with_name("motion.template").read_text(encoding="utf-8")
    payload = json.dumps(arenas, separators=(",", ":"), allow_nan=False).replace("<", "\\u003c")
    output.parent.mkdir(exist_ok=True, parents=True)
    output.write_text(template.replace("__MOTION__", payload), encoding="utf-8")
    print(f"{len(arenas)} maps, {count} matched positions, {count * len(STYLES)} images in {output}")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: python3 motion.py ROOT OUTPUT.html")
    bundle(Path(sys.argv[1]), Path(sys.argv[2]))
