"""Bundle C# depth-buffer studies into one offline review. No game or desktop required."""
import base64
import json
import shutil
import subprocess
import sys
from pathlib import Path

MAPS = ("fuse", "finalrage", "catharsis", "runningman")
ARMS = ("import", "baseline", "dense", "grammar", "wfc", "edit")


def bundle(folder, target):
    encoder = shutil.which("magick") or shutil.which("convert")
    if not encoder:
        raise SystemExit("Install ImageMagick to encode the portable gallery.")
    data = {}
    for name in MAPS:
        run = json.loads((folder / (name + ".json")).read_text())
        if (run["name"], run["theme"], run["variant"], run["seed"]) != (name, "tideglass", "lagoon", 47):
            raise ValueError(f"Unexpected recipe in {name}")
        for view in run["cameras"]:
            view["images"] = {}
            for arm in (ARMS + ("unguarded",) if view["Kind"] == "exterior" else ARMS):
                src = folder / f"{name}-{view['Kind']}-{arm}.ppm"
                if src.read_bytes()[:15] != b"P6\n800 450\n255\n":
                    raise ValueError(src)
                jpg = subprocess.check_output([encoder, str(src), "-sampling-factor", "4:4:4", "-quality", "90", "jpg:-"])
                view["images"][arm] = "data:image/jpeg;base64," + base64.b64encode(jpg).decode()
        data[name] = run
    template = Path(__file__).with_name("gallery.template").read_text()
    target.write_text(template.replace("__STUDY__", json.dumps(data).replace("</", "<\\/")))


if __name__ == "__main__":
    bundle(Path(sys.argv[1]), Path(sys.argv[2]))
