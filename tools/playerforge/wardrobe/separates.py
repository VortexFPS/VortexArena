"""Separate the connected garments of a suit, preserving every seam and sparse morph."""

import gzip
import json
import struct

import numpy as np
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components

from vxp import OUT, entry, part

SETS = {
    "female_casualsuit01": ("Casual tee", "Classic jeans"),
    "female_casualsuit02": ("Fitted tee", "Belted skirt"),
    "female_elegantsuit01": ("Tailored blouse", "Dress skirt"),
    "female_sportsuit01": ("Running tee", "Track tights"),
    "male_casualsuit02": ("Weekend tee", "Street jeans"),
    "male_casualsuit03": ("Street shirt", "Denim 03"),
    "male_casualsuit04": ("Crew tee", "Denim 04"),
    "male_casualsuit05": ("Field jacket", "Denim 05"),
    "male_casualsuit06": ("Casual shirt", "Denim 06"),
    "male_elegantsuit01": ("Dinner jacket", "Dress trousers"),
    "toigo_female_double_breasted_suit": ("Double breasted blazer", "Tailored pants"),
    "toigo_female_suit_2": ("Fitted jacket", "Office skirt"),
    "toigo_male_double_breasted_suit": ("Double breasted coat", "Pleated trousers"),
    "toigo_male_suit_3": ("Suit jacket", "Formal pants"),
    "toigo_suit_with_dinner_jacket": ("Black tie jacket", "Evening trousers"),
}


def read(name):
    data = gzip.decompress((OUT / (name + ".vxp")).read_bytes())
    n, faces, hidden, targets = struct.unpack_from("<4I", data, 4)
    pos = 20

    def array(dtype, count, cols=1):
        nonlocal pos
        values = np.frombuffer(data, dtype=dtype, count=count * cols, offset=pos)
        pos += values.nbytes
        return values.reshape(count, cols) if cols != 1 else values

    xyz = array("<f4", n, 3)
    uv = array("<f4", n, 2)
    bones = array("u1", n, 4)
    weights = array("u1", n, 4)
    origin = array("<u2", n)
    tri = array("<u2", faces).reshape(-1, 3)
    hide = array("<u2", hidden)
    morphs = {}
    for _ in range(targets):
        end = data.index(0, pos)
        key = data[pos:end].decode()
        pos = end + 1
        size = int(array("<u4", 1)[0])
        values = array("<i2", size, 4)
        m = morphs[key] = np.zeros_like(xyz)
        m[values[:, 0].astype("uint16")] = values[:, 1:] / 1024
    return xyz, uv, bones, weights, tri, origin, hide, morphs


def separate():
    entries = json.loads((OUT / "wardrobe.json").read_text())
    p, _, _, _, _, ids, _, _ = read("human")
    height = dict(zip(ids, p[:, 2]))
    for name, titles in SETS.items():
        xyz, uv, bones, w, tri, origin, hide, morphs = read(name)
        v = origin[tri]
        edges = coo_matrix(
            (np.ones(v.size), (v.ravel(), np.roll(v, 1, axis=1).ravel()))
        )
        count, label = connected_components(edges, directed=False)
        peak = np.full(count, -np.inf)
        np.maximum.at(peak, label[origin], xyz[:, 2])
        upper = peak[label[v[:, 0]]] > 15
        for top, slot, title in zip((True, False), ("Top", "Bottom"), titles):
            select = tri[upper == top]
            if len(select) < 100:
                continue
            key = name + "__" + slot.lower()
            # Limit coverage to the side of the waist that the selected garment actually hides.
            covered = [i for i in hide if (height.get(i, 10) > 10) == top]
            part(key, xyz, uv, bones, w, select, origin, covered, morphs)
            if not any(x[0] == key for x in entries[slot]):
                entries[slot].append(entry(key, title))
    (OUT / "wardrobe.json").write_text(
        json.dumps(entries, indent=1, ensure_ascii=True) + "\n"
    )


if __name__ == "__main__":
    separate()
