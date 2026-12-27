"""preview.py <kit> build [part ...] | look <out.png> <view>[@pose] [part ...] | compare <out.png> front|side|back x y w h [part ...]

build makes the pieces of kits/<kit>.py and stores their surfaces; look renders them on the mannequin;
a pose is `stance` or a clip and frame such as run:5 (it needs a baked suit, which then stands in for the body);
compare puts a window of the concept sheet beside the sculpt at the same scale.
Gear is shown on an outfit: the kit's ON, or another one named by the variable ON (it needs a finished bake).
"""

import gc
import importlib
import os
import sys
import time
from pathlib import Path

import cupy as cp
import numpy as np

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE / "kits")]
OUT = Path(os.environ["TMPDIR"]) / "kitout"



def linear(code):
    c = [int(code[i : i + 2], 16) / 255 for i in (0, 2, 4)]
    return tuple(round(v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4, 4) for v in c)


def looks(table):
    """Materials as (display colour, roughness, metal). A kit's own LOOK = looks({...}) names those that differ."""
    return {k: (linear(c), r, m) for k, (c, r, m) in table.items()}


LOOK = looks({
    "coat": ("374963", 0.4, 0),
    "coat3": ("262A2F", 0.5, 0),
    "coat2": ("7F8286", 0.34, 0.85),
    "accent": ("C4882E", 0.4, 0),
    "metal": ("6A6D73", 0.32, 0.9),
    "steel": ("96989B", 0.36, 1),
    "rubber": ("25262A", 0.75, 0),
    "nylon": ("3C4047", 0.92, 0),
    "leather": ("26282C", 0.55, 0),
    "visor": ("D98F2B", 0.07, 1),
    "glow": ("59BCF3", 0.4, 0),
    "suit": ("343840", 0.9, 0),
    "void": ("0B0C0E", 0.92, 0),
    "mark": ("374963", 0.4, 0),
    "print": ("D6D6D2", 0.55, 0),
    "skin": ("C08E72", 0.5, 0),
    "eye": ("E6E0D8", 0.12, 0),
    "iris": ("6B7F86", 0.1, 0),
    "hair": ("2A211C", 0.62, 0),
})
VIEWS = {
    "body": dict(angles=(0, 90, 180), center=(0, 0, 5.7), height=70, width=50, px=1000),
    "hero": dict(angles=((35, 5), (-35, 5), (145, 5)), center=(0, 0, 5.7), height=70, width=50, px=1000),
    "torso": dict(angles=(0, (40, 5), 90, 180), center=(0, 0, 20.5), height=22, width=24, px=700),
    "waist": dict(angles=(0, (50, 10), (130, 10), 180), center=(0, 0, 16.5), height=13, width=13, px=700),
    "head": dict(angles=(0, (40, 5), 90, 180), center=(0, -0.3, 34), height=12, width=12, px=700),
    "arm": dict(angles=(0, 90, 180, -90), center=(14, 0, 17), height=26, width=18, px=800),
    "leg": dict(angles=(0, 90, 180, -90), center=(6.2, 0, -9), height=40, width=18, px=1000),
    "foot": dict(angles=(0, 90, 180, (40, 25)), center=(8.5, 0, -22), height=14, width=16, px=650),
    "knee": dict(angles=(0, 60, 90, (150, 10)), center=(5.8, 0, -8), height=13, width=13, px=700),
    "wrist": dict(angles=(0, 60, 130, -90), center=(20, 0, 10), height=13, width=13, px=700),
    "hand": dict(angles=((90, 12), (35, 10), (150, 15), (-80, 0)), center=(20.8, -1.6, 7.4), height=9, width=9, px=800),
    "hip": dict(angles=(0, (40, 5), 90, 180), center=(0, 0, 9), height=18, width=22, px=700),
}


def pieces(kit):
    """name -> (maker, side) with sided pieces listed once per side; right ones are mirrored left ones."""
    k = importlib.import_module(kit)
    out = {n: (f, "") for n, f in k.PIECES.items()}
    for n, f in k.SIDED.items():
        out |= {n + "_L": (f, "L"), n + "_R": (f, "R")}
    return out


def bones(weights, side):
    """A part's weights as they are on its own side."""
    from rig import opposite

    return opposite(weights) if side == "R" else weights


class Posed:
    """Pieces and suit of a kit in a pose of the game."""

    def __init__(self, kit, pose, b):
        import clear
        import pack
        from rig import Rig
        from scipy.spatial import cKDTree

        self.kit = kit
        self.rig = rig = Rig()
        clip, _, frame = pose.partition(":")
        if clip == "stance":
            self.M = clear.moments(rig)[0]
        else:
            first, count = next((f, c) for n, f, c, _ in rig.groups if n.lower() == clip)
            self.M = rig.frames[first + int(frame or 0) % count] @ rig.inverse
        self.made = b.pose @ np.linalg.inv(rig.bind)
        s = pack.sewn(kit)
        order = pack.across(s["names"])
        v, w = s["v"].astype(float), s["w"].astype(float)
        self.v, self.w = np.r_[v, v * (-1, 1, 1)], np.r_[w, w[:, order]]
        self.f = np.r_[s["f0"], s["f0"][:, ::-1] + len(v)]
        self.tree = cKDTree(self.v)

    def move(self, v, n, w):
        import clear

        m = clear.moved(self.M, self.made, w)
        return np.einsum("vij,vj->vi", m[:, :3, :3], v) + m[:, :3, 3], np.einsum("vij,vj->vi", m[:, :3, :3], n)

    def worn(self, v):
        d, i = self.tree.query(v, 8)
        f = 1 / (d + 0.05) ** 2
        return (self.w[i] * f[:, :, None]).sum(1) / f.sum(1, keepdims=True)

    def piece(self, name, v, n, weights):
        import ast
        import pack

        if (mount := pack.torso.bind(self.kit, name, v, self.rig)) is not None:
            return self.move(v, n, mount)
        weights = ast.literal_eval(weights) if isinstance(weights, str) and weights[0] in "[{" else weights
        if not isinstance(weights, dict):
            return self.move(v, n, pack.lying(self.worn, v, weights))
        dense = np.zeros(len(self.rig.names))
        for bone, x in weights.items():
            dense[self.rig.names.index(bone)] = x
        return self.move(v, n, np.broadcast_to(dense, (len(v), len(dense))))


def build(kit, only):
    folder = OUT / kit
    folder.mkdir(parents=True, exist_ok=True)
    for name, (make, side) in pieces(kit).items():
        if only and name not in only and name[:-2] not in only:
            continue
        t = time.time()
        part = None
        gc.collect()
        cp.get_default_memory_pool().free_all_blocks()
        try:
            part = make(side)
        except Exception:
            import traceback

            print(name, "FAILED", traceback.format_exc(limit=-3))
            continue
        t1 = time.time()
        if float(part.merged().min()) >= 0:
            print(name, "is EMPTY")
            continue
        for i, mat, share in part.lost():
            print(f"{name} FAILED: details ate {share:.0%} of layer {i} ({mat})")
        v, f, n, own = part.surface(step=1 if part.h < 0.025 or os.environ.get("FINE") else 2)
        mats = part.material(v[f].mean(1))
        if side == "R":
            v, n, f = v * (-1, 1, 1), n * (-1, 1, 1), f[:, ::-1]
        np.savez_compressed(folder / f"{name}.npz", v=v.astype("f4"), f=f, n=n, m=mats.astype("U12"), w=str(bones(part.weights, side)))
        print(f"{name}: {part.shape} sculpt {t1 - t:.1f}s mesh {time.time() - t1:.1f}s tris {len(f)}", flush=True)


# Middle of each figure on the concept sheet and its camera angle, pixels per unit, pixel row of the crown. A kit whose
# sheet is laid out differently has its own SHEET, SCALE and CROWN.
SHEET = {"front": (334, 0), "side": (768, 90), "back": (1203, 180)}
SCALE, CROWN = 14.46, 16


def compare(kit, out, face, x, y, w, h, *only):
    """A window of the concept sheet (its own pixels) beside the sculpt from the same side at the same scale."""
    from PIL import Image

    x, y, w, h = map(int, (x, y, w, h))
    k = importlib.import_module(kit)
    (middle, angle), s = {**SHEET, **getattr(k, "SHEET", {})}[face], getattr(k, "SCALE", SCALE)
    c = ((x + w / 2 - middle) / s, 38.9 - (y + h / 2 - getattr(k, "CROWN", CROWN)) / s)
    at = {"front": (c[0], 0, c[1]), "side": (0, c[0], c[1]), "back": (-c[0], 0, c[1])}[face]
    if face == "side":  # the sheet looks at the character's left side, facing left
        at = (0, c[0], c[1])
    k = max(1, round(1100 / h))
    VIEWS["_"] = dict(angles=(angle,), center=at, height=h / s, width=w / s, px=h * k)
    look(kit, out, "_", only)
    a = Image.open(HERE.parent / "references" / f"{kit}.png").convert("RGB").crop((x, y, x + w, y + h)).resize((w * k, h * k), Image.LANCZOS)
    b = Image.open(out)
    im = Image.new("RGB", (a.width + b.width + 6, a.height))
    im.paste(a, (0, 0))
    im.paste(b, (a.width + 6, 0))
    im.save(out)


def outfit(kit, mat):
    """A baked outfit as plain grey clay, to show gear on."""
    import view as V

    folder = OUT.parent / "oven" / kit
    with np.load(folder / "mesh.npz") as z:
        for k in map(str, z["names"]):
            V.mesh("on_" + k, z[k + ".v"], z[k + ".f0"], mat, normals=z[k + ".n"])
    with np.load(folder / "suit_mesh.npz") as z:
        for side in (1, -1):
            V.mesh(f"on_suit{side}", z["v"] * (side, 1, 1), z["f0"][:, ::side], mat, normals=z["n"] * (side, 1, 1))


def look(kit, out, view, only):
    view, _, pose = view.partition("@")
    import view as V
    from body import Body

    V.reset(24, (0.35, 0.38, 0.42), 0.7)
    mats = {k: V.clay(k, c, r, m) for k, (c, r, m) in {**LOOK, **getattr(importlib.import_module(kit), "LOOK", {})}.items()}
    sex = getattr(importlib.import_module(kit), "SEX", "male")
    b = Body(sex)
    hide = getattr(importlib.import_module(kit), "HIDE", None)
    faces = [t for q in b.faces for t in ((q[0], q[i], q[i + 1]) for i in range(1, len(q) - 1))]
    faces = np.array(faces)
    if hide:
        faces = faces[~hide(b.v[faces].mean(1))]
    on = os.environ.get("ON") or getattr(importlib.import_module(kit), "ON", None)
    if on:
        outfit(on, V.clay("on", (0.16, 0.17, 0.18), 0.6, 0))
    elif pose:
        pose = Posed(kit, pose, b)
        V.mesh("body", pose.move(pose.v, np.zeros_like(pose.v), pose.w)[0], pose.f, mats["suit"])
    else:
        V.mesh("body", b.v, faces, mats["suit"])
    import bpy

    for f in sorted((OUT / kit).glob("*.npz")):
        if only and f.stem not in only and f.stem[:-2] not in only:
            continue
        z = np.load(f)
        if "v" not in z.files or "m" not in z.files:
            continue
        names, v, n_ = np.unique(z["m"]), z["v"], z["n"]
        if pose:
            v, n_ = pose.piece(f.stem, v.astype(float), n_.astype(float), str(z["w"]))
        o = V.mesh(f.stem, v, z["f"], normals=n_)
        for n in names:
            o.data.materials.append(mats[n])
        o.data.polygons.foreach_set("material_index", np.searchsorted(names, z["m"]).astype("i4"))
        o.data.update()
    kw = dict({**VIEWS, **getattr(importlib.import_module(kit), "VIEWS", {})}[view])
    if pose:  # the figure moves about; keep the pieces in the middle
        at = np.concatenate([np.array([o.data.vertices[i].co for i in range(0, len(o.data.vertices), 97)]) for o in bpy.data.objects if o.type == "MESH" and (o.name != "body") == bool(only)])
        kw["center"] = tuple((at.min(0) + at.max(0)) / 2) if only else (at[:, 0].mean(), at[:, 1].mean(), kw["center"][2])
    if os.environ.get("FOCUS"):  # keep one piece in the middle
        kw["center"] = tuple(np.mean([q.co for q in bpy.data.objects[os.environ["FOCUS"]].data.vertices], 0))
    rig = V.studio(kw["center"], kw["height"])
    V.shoot(out, rig=rig, **kw)


if __name__ == "__main__":
    kit, what, *rest = sys.argv[1:]
    {"build": lambda: build(kit, rest), "look": lambda: look(kit, rest[0], rest[1], rest[2:]), "compare": lambda: compare(kit, *rest)}[what]()
