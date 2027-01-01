"""The little pictures of the customizer's choices (every piece of clothing, plate, hair and ready-made person), taken in
the editor's own studio.

    python tools/playerforge/thumbs.py shots <folder> [group...]   # writes <folder>/shots-N.txt, 60 pictures each
    <the game> --menu-screen "vortex:forge/@<folder>/shots-0.txt" --quit-after-seconds 280   # and so on
    python tools/playerforge/thumbs.py finish <folder>             # writes data/core.pk3dir/forge/thumbs
    python tools/playerforge/thumbs.py sheet <folder> [group...]   # one big picture to look through: <folder>/sheet.png

A group is the start of a file name: "hair", "face", "chest". Without one it is everything.
"""

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FORGE = ROOT / "data/core.pk3dir/forge"
OUT = FORGE / "thumbs"
SIZE = 192
PER_RUN = 60

# Where each slot is on the figure: middle, height, and from where it is seen.
VIEW = {
    "Hair": dict(y=32, x=0.3, span=17, yaw=35), "Skin": dict(y=32.3, x=1, span=13, yaw=24), "Beard": dict(y=31, x=1.5, span=12, yaw=30),
    "Hat": dict(y=33.5, x=1, span=15, yaw=30), "Brows": dict(y=33.4, x=1, span=7, yaw=12), "Lashes": dict(y=33, x=.3, span=4.5, yaw=12),
    "Glasses": dict(y=32.8, x=1.5, span=10.5, yaw=25), "Visor": dict(y=33, x=1, span=12, yaw=25), "Mask": dict(y=32.5, x=1, span=15, yaw=30),
    "Horns": dict(y=34.5, span=19, yaw=25), "Ear gear": dict(y=34.5, span=19, yaw=25), "Earrings": dict(y=31.3, x=.5, span=8, yaw=60),
    "Neck": dict(y=29.5, span=12, yaw=24), "Markings": dict(y=32.3, x=1, span=12, yaw=15),
    "Top": dict(y=16, span=33, yaw=20), "Under top": dict(y=16, span=33, yaw=20), "Suit": dict(y=3.5, span=58, yaw=20),
    "Bottom": dict(y=-7, span=38, yaw=20), "Under bottom": dict(y=-7, span=38, yaw=20), "Shoes": dict(y=-19.8, x=-6, span=15, yaw=45), "Socks": dict(y=-18, x=-4.5, span=20, yaw=45),
    "Gloves": dict(y=8, x=5.5, span=14, yaw=60), "Wrist": dict(y=10, x=4, span=14, yaw=60), "Knee pads": dict(y=-9, x=-2, span=20, yaw=30),
    "Cyber arm": dict(y=14, span=32, yaw=0), "Cyber legs": dict(y=-8, span=38, yaw=20),
    "Back": dict(y=18, span=38, yaw=205), "Wings": dict(y=18, span=66, yaw=205), "Tail": dict(y=-4, span=48, yaw=215), "Belt kit": dict(y=5, span=24, yaw=205),
    "Helmet": dict(y=32, span=19, yaw=24), "Chest": dict(y=19, span=25, yaw=20), "Shoulders": dict(y=23, span=30, yaw=20), "Arms": dict(y=13, span=28, yaw=60),
    "Gauntlets": dict(y=7, x=-5.5, span=25, yaw=60), "Waist": dict(y=6, span=20, yaw=20), "Thighs": dict(y=-1, span=24, yaw=20), "Knees": dict(y=-8, span=17, yaw=25),
    "Shins": dict(y=-14, span=19, yaw=30), "Boots": dict(y=-20, span=15, yaw=40), "Undersuit": dict(y=6, span=66, yaw=20),
}
# The slimmer armored body stands with its feet apart.
HER_KITS = {"Gauntlets": dict(y=8, x=5, span=17, yaw=60), "Knees": dict(y=-8, x=-3, span=17, yaw=25), "Shins": dict(y=-14, x=-5, span=19, yaw=30), "Boots": dict(y=-20, x=-6, span=15, yaw=40)}
PLATES = ["Helmet", "Chest", "Shoulders", "Arms", "Gauntlets", "Waist", "Thighs", "Knees", "Shins", "Boots"]
# Slots of which a picture says nothing: they are words on the card.
WORDS = {"Body", "Eyes", "Teeth", "Iris"}
# Short lists the code adds to the wardrobe.
BUILT_IN = {
    "Under top": ["Training", "Long sleeve", "High collar"], "Under bottom": ["Sprint", "Cycling", "Leggings"], "Socks": ["Ankle", "Crew", "High"],
    "Cyber arm": ["Left", "Right", "Both"], "Cyber legs": ["Left", "Right", "Both"], "Knee pads": ["Steel", "Guard"], "Earrings": ["Hoops", "Studs"],
    "Neck": ["Choker", "Collar"], "Wrist": ["Band", "Gauntlet"], "Markings": ["War paint", "Circuit", "Stripe", "Bandit", "Fangs"],
}
HIM = {"shape.Build": 90, "shape.Muscle": 25, "shape.Jaw": 30, "part.Skin": "skin20", "part.Iris": "eye_blue", "part.Hair": "short04"}


def slug(text):
    """The file name of a picture, as ForgeThumbs looks for it."""
    return re.sub(r"[^a-z0-9]+", "_", text.lower())


def his(item):
    return "female" not in item and re.match(r"male_|.*_male", item) is not None


def figure(man):
    """Everyday underwear in grey: what a piece of clothing is shown on."""
    d = {"preset": "Civilian", "part.Top": "-", "part.Bottom": "-", "part.Shoes": "-", "part.Socks": "-", "color.Top": "-", "color.Shoes": "-", "color.Under_top": "2b2f36", "color.Under_bottom": "2b2f36", "part.Stance": "-"}
    return d | HIM if man else d


def collar(man):
    return {"part.Top": "male_casualsuit06__top" if man else "female_casualsuit01__top", "color.Top": "3a3f47"}


def everything():
    """Name of each picture, and what ForgeShoot is to do for it."""
    wardrobe = json.loads((FORGE / "wardrobe.json").read_text("utf-8"))
    kits = json.loads((FORGE / "kits.json").read_text("utf-8"))
    people = json.loads((FORGE / "people.json").read_text("utf-8"))
    for slot, ids in BUILT_IN.items():
        wardrobe.setdefault(slot, []).extend([i, i] for i in ids)
    shots = {}
    for slot, items in wardrobe.items():
        if slot in WORDS:
            continue
        for item in items:
            man = his(item[0]) or slot == "Beard" or slot == "Skin" and item[1].endswith(" Male")
            d = figure(man) | {"part." + slot.replace(" ", "_"): item[0].replace(" ", "_")} | VIEW[slot]
            if VIEW[slot]["y"] > 28:
                # A plain collar below the face.
                d |= collar(man)
            if slot in ("Skin", "Brows", "Lashes", "Beard", "Hat", "Mask", "Markings", "Horns", "Earrings"):
                d["part.Hair"] = "-" if slot in ("Hat", "Mask", "Skin") else "short04"
            shots[f"{slot}_{item[0]}"] = d
    for key, kit in kits.items():
        if kit["Class"] == "Gear":
            slot = kit["Slot"]
            base = figure(True) | {"part.Top": "male_casualsuit06__top", "part.Bottom": "male_casualsuit06__bottom", "color.Top": "4a4f57", "color.Bottom": "33373e"}
            shots[f"{slot}_{key}"] = base | {"part." + slot.replace(" ", "_"): key} | VIEW[slot]
            continue
        base = {"preset": kit["Title"]}
        for slot in ["Helmet"] if kit["Class"] == "Head" else PLATES:
            shots[f"{slot}_{key}"] = base | (HER_KITS if kit["Frames"] == ["female"] else VIEW).get(slot, VIEW[slot])
        if kit["Class"] != "Head":
            shots[f"Undersuit_{key}"] = base | {"part." + s: "-" for s in PLATES if s not in ("Helmet", "Gauntlets", "Boots")} | VIEW["Undersuit"]
    for kind, view in (("Bodies", dict(y=6.5, span=66, yaw=20)), ("Faces", dict(y=32.3, x=.6, span=14.5, yaw=22)), ("Outfits", dict(y=6.5, span=69, yaw=20))):
        for p in people[kind]:
            d = figure(p["Man"])
            if kind != "Faces":
                d["part.Stance"] = "Easy"  # as they stand in the editor
            else:
                d |= {"part.Hair": "-", "part.Lashes": "-"} | collar(p["Man"])
            if kind == "Bodies":
                # close-fitting clothes: what a build changes has to be seen
                d |= {"part.Top": "toigo_basic_tucked_t_shirt" if p["Man"] else "female_sportsuit01__top", "color.Top": "4a525e", "part.Under_bottom": "Cycling", "color.Under_bottom": "3a414b", "color.Under_top": "3a414b"}
            d |= {"part." + k.replace(" ", "_"): v.replace(" ", "_") for k, v in p.get("Parts", {}).items()}
            d |= {"color." + k.replace(" ", "_"): v for k, v in p.get("Colors", {}).items()}
            d |= {"shape." + k.replace(" ", "_"): v for k, v in p.get("Shape", {}).items()}
            shots[f"{kind}_{'m' if p['Man'] else 'f'}_{p['Name']}"] = d | view
    return {slug(k): v for k, v in shots.items()}


def chosen(groups):
    return {k: v for k, v in everything().items() if not groups or any(k.startswith(g) for g in groups)}


def shots(folder, groups):
    folder.mkdir(parents=True, exist_ok=True)
    for old in folder.glob("shots-*.txt"):
        old.unlink()
    lines = []
    for name, d in chosen(groups).items():
        lines.append(f"out={folder.as_posix()}/{name}.png size={SIZE * 2}x{SIZE * 2} " + " ".join(f"{k}={v}" for k, v in d.items()))
    for i in range(0, len(lines), PER_RUN):
        (folder / f"shots-{i // PER_RUN}.txt").write_text("\n".join(lines[i : i + PER_RUN]) + "\n")
    print(f"{len(lines)} pictures in {-(-len(lines) // PER_RUN)} runs")


def finish(folder, groups):
    from PIL import Image

    OUT.mkdir(parents=True, exist_ok=True)
    names = chosen(groups)
    for n in names:
        # premultiplied while it shrinks, or the empty pixels' colour bleeds into the outline
        a = Image.open(folder / f"{n}.png").convert("RGBA").convert("RGBa").resize((SIZE, SIZE), Image.LANCZOS).convert("RGBA")
        a.save(OUT / f"{n}.webp", quality=82, method=6)
    known = everything()
    for p in OUT.glob("*.webp"):
        if p.stem not in known:
            p.unlink()
    print(f"{len(names)} pictures written")


def sheet(folder, groups):
    from PIL import Image, ImageDraw

    names = [n for n in chosen(groups) if (folder / f"{n}.png").exists()]
    side, across = 230, 8
    out = Image.new("RGB", (across * side, -(-len(names) // across) * (side + 16)), "#1a2230")
    draw = ImageDraw.Draw(out)
    for i, n in enumerate(names):
        a = Image.open(folder / f"{n}.png").convert("RGBA").resize((side, side))
        at = (i % across * side, i // across * (side + 16))
        out.paste(a, at, a)
        draw.text((at[0] + 4, at[1] + side + 1), n[-36:], fill="white")
    out.save(folder / "sheet.png")


if __name__ == "__main__":
    {"shots": shots, "finish": finish, "sheet": sheet}[sys.argv[1]](Path(sys.argv[2]).resolve(), sys.argv[3:])
