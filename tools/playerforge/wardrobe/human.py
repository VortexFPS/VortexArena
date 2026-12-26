"""Compile MakeHuman CC0 assets onto the reference rig. See README for inputs."""

import gzip
import json
from pathlib import Path
import re
import sys
from collections import defaultdict
from functools import lru_cache

import numpy as np
from PIL import Image

from curve import Curve
from fit import RIG, Fit, influences
from folds import folds
from maps import plain, prop, relief, strands, strip
from vxp import OUT, entry, part, texture


# The badge of the program they were made with, across chest and back of two shirts.
PRINTS = {
    "male_casualsuit06": [(0.44, 0.115, 0.63, 0.205), (0.195, 0.115, 0.295, 0.165), (0.73, 0.15, 0.756, 0.178)],
    "female_casualsuit01": [(0.70, 0.15, 0.88, 0.315)],
}


def obj(path):
    xyz, uv, groups = [], [], defaultdict(list)
    group = ""
    for line in path.read_text(errors="replace").splitlines():
        row = line.split()
        if not row:
            continue
        if row[0] == "v":
            xyz.append(list(map(float, row[1:4])))
        elif row[0] == "vt":
            uv.append([float(row[1]), 1 - float(row[2])])
        elif row[0] == "g":
            group = row[1]
        elif row[0] == "f":
            face = []
            for pair in row[1:]:
                a, b, *_ = pair.split("/") + [""]
                face.append((int(a) - 1, int(b or 1) - 1))
            for i in range(2, len(face)):
                groups[group].append([face[0], face[i - 1], face[i]])
    return np.array(xyz), np.array(uv or [[0, 0]]), groups


def morph_targets(root, raw):
    files = {p.name.split(".")[0]: p for p in root.glob("targets/**/*.target.gz")}

    @lru_cache(None)
    def target(name):
        lines = gzip.open(files[name]).readlines()
        if not lines:
            return np.zeros_like(raw)
        data = np.loadtxt(lines, ndmin=2)
        delta = np.zeros_like(raw)
        delta[data[:, 0].astype(int)] = data[:, 1:]
        return delta

    def adult(sex, age="young"):
        return (
            raw
            + sum(
                target(f"{tone}-{sex}-{age}")
                for tone in ("caucasian", "asian", "african")
            )
            / 3
            + target(f"universal-{sex}-{age}-averagemuscle-averageweight")
        )

    female, male = adult("female"), adult("male")
    center = (female + male) / 2
    diffs = {
        "Build": (male - female) / 2,
        "Age": (adult("female", "old") + adult("male", "old")) / 2 - center,
    }
    for label, pattern, gain in [
        ("Weight", "universal-{}-young-averagemuscle-{}weight", 1.1),
        ("Muscle", "universal-{}-young-{}muscle-averageweight", 0.92),
        (
            "Chest",
            "female-young-averagemuscle-averageweight-{}cup-averagefirmness",
            0.42,
        ),
    ]:

        def endpoint(value):
            if label == "Chest":
                return target(pattern.format(value))
            return sum(target(pattern.format(s, value)) for s in ("male", "female"))

        diffs[label] = gain * (endpoint("max") - endpoint("min")) / 2
    for label, names in {
        "Belly": ["stomach-pregnant"],
        "Seat": ["buttocks-volume"],
        "Head": ["head-scale-depth", "head-scale-vert", "head-scale-horiz"],
        "Hands": ["*-hand-scale"],
        "Feet": ["*-foot-scale"],
        "Nose": ["nose-scale-depth"],
        "Nose width": ["nose-scale-horiz"],
        "Eyes": ["*-eye-scale"],
        "Lips": ["mouth-upperlip-volume", "mouth-lowerlip-volume"],
        "Mouth": ["mouth-scale-horiz"],
        "Cheeks": ["*-cheek-volume"],
        "Jaw": ["chin-width"],
        "Chin": ["chin-prominent"],
        "Ears": ["*-ear-scale"],
        "Ear tips": ["*-ear-wing"],
    }.items():
        parts = (
            [p.replace("*", s) for p in names for s in ("l", "r")]
            if "*" in names[0]
            else names
        )
        diffs[label] = sum(target(p + "-incr") - target(p + "-decr") for p in parts) * (
            0.17 if label == "Belly" else 0.5
        )
    diffs["Nose tip"] = (target("nose-point-up") - target("nose-point-down")) / 2
    return center, diffs


def pack_weights(weights):
    bones = np.argsort(-weights, axis=1, kind="stable")[:, :4]
    w = np.take_along_axis(weights, bones, axis=1)
    w = np.rint(w / np.maximum(w.sum(1, keepdims=True), 0.00001) * 255).astype(int)
    w[:, 0] += 255 - w.sum(1)
    return np.where(w > 0, bones, 0), w


def load(root):
    raw, uv, groups = obj(root / "3dobjs/base.obj")
    center, diffs = morph_targets(root, raw)
    cubes = {
        k[6:]: np.unique(np.array(v)[:, :, 0])
        for k, v in groups.items()
        if k.startswith("joint-")
    }

    def fitted(body):
        return Fit(body[:13380], {k: body[v].mean(0) for k, v in cubes.items()})

    # These change where the joints are. All other sliders move flesh over the same bones.
    fits = {k: fitted(center + diffs[k]) for k in ("Build", "Age", "Weight", "Muscle")}
    fits[""] = fitted(center)
    return center, uv, groups, diffs, fits, influences(root, len(raw))


def material(path):
    if not path.is_file():
        return Image.new("RGB", (16, 16), "#889098")
    text = path.read_text(errors="replace")
    image = path.parent / prop(text, "diffuseTexture")
    if image.is_file():
        return Image.open(image).convert("RGBA")
    color = tuple(
        int(float(n) * 255)
        for n in prop(text, "diffuseColor", "0.6 0.6 0.6").split()[:3]
    )
    return Image.new("RGB", (16, 16), color)


def proxy(path, center, diffs):
    text = path.read_text(errors="replace")
    raw, uv, groups = obj(path.parent / prop(text, "obj_file"))
    data = re.split(r"^verts\b.*\n", text, flags=re.M)[1].split("delete_verts")
    hidden = set()
    if len(data) > 1:
        for a, b in re.findall(r"(\d+)(?:\s*-\s*(\d+))?", data[1]):
            hidden.update(range(int(a), int(b or a) + 1))
    vert = [
        list(map(float, l.split()))
        for l in data[0].splitlines()
        if re.match(r"^\s*\d", l)
    ]
    refs = np.array([[v[0]] * 3 if len(v) == 1 else v[:3] for v in vert], int)
    a = np.array([[1, 0, 0] if len(v) == 1 else v[3:6] for v in vert])
    offset = np.array(
        [[0, 0, 0] if len(v) == 1 else (v[6:9] or [0, 0, 0]) for v in vert]
    )
    assert len(vert) == len(raw)

    def fit(p):
        size = np.ones(3)
        for i, k in enumerate("xyz"):
            spec = prop(text, k + "_scale")
            if spec:
                j, l, s = spec.split()[:3]
                size[i] = abs(p[int(j), i] - p[int(l), i]) / float(s)
        return (p[refs] * a[:, :, None]).sum(1) + offset * size

    xyz = fit(center)
    delta = {k: fit(center + v) - xyz for k, v in diffs.items()}
    return (
        xyz,
        uv,
        np.concatenate(list(groups.values())),
        delta,
        sorted(hidden & set(range(13380))),
        path.parent / prop(text, "material"),
        (refs, a),
    )


def compile_human(root, system, extras, pictures=True, reliefs=True):
    center, uv, groups, diffs, fits, weights = load(root)
    count = 13380
    base = center[:count]
    entries = defaultdict(list)
    # The game takes normals in the pose all this is made in. Row vectors, as System.Numerics has them.
    (OUT / "human.pose").write_bytes(fits[""].skin.transpose(0, 2, 1).astype("<f4").tobytes())

    round_body = Curve(base, np.array(groups["body"]), fits[""].scale)

    def add(slot, name, title, p, uv, faces, delta, w, hidden=()):
        curve = round_body if slot == "Body" else Curve(p, faces, fits[""].scale)
        smooth, w = curve.points(p), curve.mix(w)
        delta = {k: curve.points(p + d) - smooth for k, d in delta.items()}
        p, (uv, faces) = smooth, curve.uv(uv)
        hidden = round_body.both(hidden) if len(hidden) else hidden
        # Clothes and their blend shapes go through the same joint frames as the body below them.
        bones, amounts = pack_weights(fits[""].weights(p, w))

        def bind(x, build=""):
            f = fits.get(build, fits[""])
            return f.rest(f.stand(x, w), bones, amounts)

        xyz = bind(p)
        unique, tri = np.unique(faces.reshape(-1, 2), axis=0, return_inverse=True)
        vi, ti = unique.T
        targets = {}
        for key, d in delta.items():
            if key in fits or abs(d).max() > 0.0005:
                targets[key] = (bind(p + d, key) - xyz)[vi]
        part(name, xyz[vi], uv[ti], bones[vi], amounts[vi], tri, vi, hidden, targets)
        entries[slot].append(entry(name, title))
        print(slot, name, len(vi), flush=True)

    add(
        "Body",
        "human",
        "Human",
        base,
        uv,
        np.array(groups["body"]),
        {k: d[:count] for k, d in diffs.items()},
        weights[:count],
    )
    for i, skin in enumerate(sorted((system / "skins").glob("*/*.mhmat"))):
        if not re.fullmatch(
            "(old|young|middleage)_(asian|african|caucasian)_(male|female)", skin.stem
        ):
            continue
        key = "skin" + str(i)
        age, tone, sex = skin.stem.split("_")
        if pictures:
            texture(key, material(skin), 1536)
        entries["Skin"].append(
            [
                key,
                age.replace("middleage", "Mature").title()
                + " "
                + tone.title()
                + " "
                + sex.title(),
            ]
        )
    for path in sorted((system / "eyes/materials").glob("*.mhmat")):
        key = "eye_" + path.stem
        if pictures:
            texture(key, material(path), 1024)
        entries["Iris"].append([key, path.stem.title()])

    slots = {
        "hair": "Hair",
        "eyes": "Eyes",
        "eyebrows": "Brows",
        "eyelashes": "Lashes",
        "teeth": "Teeth",
        "hair01": "Hair",
        "bodyparts01": "Horns",
        "bodyparts05": "Beard",
        "glasses01": "Glasses",
        "gloves01": "Gloves",
        "hats01": "Hat",
        "masks01": "Mask",
        "shirts01": "Top",
        "pants01": "Bottom",
        "dress01": "Suit",
        "shoes01": "Shoes",
        "suits01": "Suit",
        "skirts01": "Bottom",
    }
    credits = {}
    for folder in [system, *sorted(extras.iterdir())]:
        if folder != system and folder.name not in slots:
            continue
        info = json.loads(next((folder / "packs").glob("*.json")).read_text())
        for path in sorted(folder.glob("*/*/*.mhclo")):
            name = path.stem
            if name not in info or info[name]["license"] != "CC0":
                continue
            if any(
                k in name
                for k in (
                    "lucoa",
                    "houndoom",
                    "doc_ock",
                    "junglebook",
                    "maga_hat",
                    "bag_on_head",
                    "high-poly",
                )
            ):
                continue
            slot = slots.get(folder.name, slots.get(path.parent.parent.name))
            if path.parent.parent.name == "clothes" and folder == system:
                slot = (
                    "Shoes"
                    if name.startswith("shoes")
                    else "Hat"
                    if "fedora" in name
                    else "Suit"
                )
            if not slot:
                continue
            text = path.read_text(errors="replace")
            title = (
                prop(text, "name", name)
                .replace("_", " ")
                .title()
                .replace("Suit0", " Suit ")
            )
            key = name.replace("-", "_").lower()
            p, uv, faces, delta, hide, look, (refs, share) = proxy(path, center, diffs)
            if len(faces) > 18000:
                continue
            # A garment hangs on three points of the body each; it moves as they do.
            share = np.maximum(share, 0)
            w = (weights[refs] * (share / share.sum(1, keepdims=True))[:, :, None]).sum(1)
            if slot in (
                "Hair",
                "Brows",
                "Lashes",
                "Teeth",
                "Eyes",
                "Hat",
                "Horns",
                "Glasses",
                "Beard",
                "Mask",
            ):
                w[:] = 0
                w[:, RIG.index["head"]] = 1
            credits[key] = [
                name,
                info[name]["author"],
                folder.name if folder != system else "makehuman_system_assets",
            ]
            size = 1024 if slot in ("Hair", "Suit", "Top", "Bottom", "Shoes") else 512
            if reliefs:
                tiles = relief(look, size)
                if slot in ("Suit", "Top", "Bottom"):
                    tiles = folds(key, fits[""], p, uv, faces, size, slot, tiles)
                if tiles:  # `<key>_n`
                    strip(key + "_n", *tiles)
            if pictures:
                image = material(look)
                if key in PRINTS:
                    image = plain(image, PRINTS[key])
                if slot in ("Hair", "Brows", "Lashes", "Beard"):
                    strands(key, image)
                texture(key, image, size)
            add(slot, key, title, p, uv, faces, delta, w, hide)
    (OUT / "credits.json").write_text(
        json.dumps(credits, indent=1, sort_keys=True) + "\n"
    )
    (OUT / "wardrobe.json").write_text(
        json.dumps(entries, indent=1, ensure_ascii=True) + "\n"
    )


if __name__ == "__main__":
    folders = [Path(a) for a in sys.argv[1:] if a[:2] != "--"]
    shapes = "--shapes" in sys.argv
    compile_human(*folders, pictures=not shapes and "--relief" not in sys.argv, reliefs=not shapes)
