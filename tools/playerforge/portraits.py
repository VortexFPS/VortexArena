"""The little pictures on the roster cards, taken in the editor's own studio.

    python tools/playerforge/portraits.py shots <folder>     # writes <folder>/shots.txt
    <the game> --menu-screen "vortex:forge/@<folder>/shots.txt" --quit-after-seconds 280
    python tools/playerforge/portraits.py finish <folder>    # writes data/core.pk3dir/forge/portraits
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "data/core.pk3dir/forge/portraits"
SIZE = 288  # the card shows 90 units: enough for a 4K screen
# Head and shoulders for everyone; coiled stances crouch lower and tall gear/wings need more room: middle, height.
ROOM = {
    "Seraph": (31.0, 25),
    "Harrier": (28.0, 25),
    "Lynx": (29.5, 23),
    "Zenith": (32.0, 22),
    "Pathfinder": (29.0, 21.5),
    "Wisp": (28.5, 21.5),
    "Scout": (29.0, 21.5),
    "Specter": (29.0, 21.5),
}
# High-Vis is worn in a forced colour, and its plates are near white without one: it is shown in lime with lower exposure
# so the bright armour keeps its panel shading instead of clipping under the default studio exposure (1.25).
TEAM = {"High-Vis": "a0f000"}
EXPOSURE = {"High-Vis": 0.9}


def names():
    text = (ROOT / "src/VortexArena.Formats/Forge/ForgeDesign.cs").read_text()
    # High-Vis has a portrait like the others, but is a preset outside the roster.
    return re.findall(r'^        (?:Suit|Person|Mix)\(\s*"([^"]+)"', text, re.M) + re.findall(r'const string HighVis = "([^"]+)"', text)


def slug(name):
    """The file name of a portrait, as ForgeBuiltins looks for it."""
    return name.lower().replace(" ", "_").replace("-", "")


def shots(folder):
    folder.mkdir(parents=True, exist_ok=True)
    lines = []
    for n in names():
        y, span = ROOM.get(n, (32.0, 21.5))
        team = f" team={TEAM[n]}" if n in TEAM else ""
        exposure = f" exposure={EXPOSURE[n]}" if n in EXPOSURE else ""
        lines.append(f"out={folder}/{slug(n)}.png preset={n.replace(' ', '_')} yaw=24 y={y} span={span} size={SIZE * 3}x{SIZE * 3}{team}{exposure}")
    (folder / "shots.txt").write_text("\n".join(lines) + "\n")


def finish(folder):
    from PIL import Image

    OUT.mkdir(parents=True, exist_ok=True)
    keep = {slug(n) for n in names()}
    for n in sorted(keep):
        # premultiplied while it shrinks, or the empty pixels' colour bleeds into the outline
        a = Image.open(folder / f"{n}.png").convert("RGBA").convert("RGBa").resize((SIZE, SIZE), Image.LANCZOS).convert("RGBA")
        a.save(OUT / f"{n}.webp", quality=88, method=6)
    old = sorted(p.name for p in OUT.glob("*.webp") if p.stem not in keep)
    print(f"{len(keep)} portraits written" + (f"; nobody uses {', '.join(old)}" if old else ""))


if __name__ == "__main__":
    {"shots": shots, "finish": finish}[sys.argv[1]](Path(sys.argv[2]).resolve())
