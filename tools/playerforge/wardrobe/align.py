"""Remove changes in skeletal proportions from the anatomical surface morphs.

The source rig changes length with build and age. Arena carries the weapon and solves
foot contacts on a fixed rig. Measure displacement along the neutral limb axes on
the reference body and subtract the same smooth field from every garment and detail.
Run once, immediately after human.py and before separates.py.
"""

import json

import numpy as np
from scipy.interpolate import RBFInterpolator

from separates import read
from vxp import OUT, part, rig


def field(xyz, bones, delta):
    anchors = []
    shifts = []
    for i in np.unique(bones[:, 0]):
        subset = bones[:, 0] == i
        name = rig().names[i]
        axis = 0 if name.startswith(("upperarm", "forearm", "hand")) else 2
        positions = xyz[subset]
        changes = delta[subset]
        count = 5 if "arm" in name or "leg" in name else 1
        for group in np.array_split(positions[:, axis].argsort(), count):
            anchors.append(np.median(positions[group], axis=0))
            shifts.append(np.median(changes[group], axis=0))
    return RBFInterpolator(
        np.array(anchors), np.array(shifts), kernel="linear", smoothing=0.4
    )


def align():
    xyz, _, bones, _, _, _, _, morphs = read("human")
    fields = {k: field(xyz, bones, morphs[k]) for k in ("Build", "Age")}
    sources = ["human", *json.loads((OUT / "credits.json").read_text())]
    for name in sources:
        xyz, uv, bones, w, tri, origin, hide, targets = read(name)
        for key, shift in fields.items():
            if key in targets:
                targets[key] -= shift(xyz)
        part(name, xyz, uv, bones, w, tri, origin, hide, targets)


if __name__ == "__main__":
    align()
