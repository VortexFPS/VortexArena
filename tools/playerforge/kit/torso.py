"""Armour mounts. Bake rigid transforms once, so ordinary IQM skinning also works in exported packs.

The game turns them the same way in poses it makes in code: ForgeMesh.PlateHinge and Strut, PlayerMounts.cs."""

import numpy as np

# Stacked waist plates. Each turns part way between adjacent joints about their common hinge.
HINGES = {
    "spine_high": ("spine3", "spine4", 0.3),
    "spine_chest": ("spine3", "spine4", 0.6),
    "spine_upper": ("spine2", "spine3", 0.8),
    "spine_middle": ("spine2", "spine3", 0.5),
    "spine_low": ("spine2", "spine3", 0.2),
    "spine_base": ("spine1", "spine2", 0.5),
}

# Rods that stay straight between two plates: a point on the first, where the rod is held, and one on the second
# that it always points at and slides through. Bind space; the right side mirrors the left.
STRUTS = {
    "strut_front": (("spine_low", (2.05, -5.085, 14.75)), ("spine_upper", (2.02, -5.155, 18.25))),
    "strut_back": (("spine_low", (2.05, 2.737, 14.75)), ("spine_upper", (2.02, 3.295, 18.25))),
}
STRUTS = {f"{n}_{s}": tuple((b, np.multiply(p, (k, 1, 1))) for b, p in ends) for n, ends in STRUTS.items() for s, k in (("L", 1), ("R", -1))}
MOUNTS = {name: a for name, (a, *_) in HINGES.items()} | dict.fromkeys(STRUTS, "spine2")

# What moves with the hips, the chest and everything between them, by height. Rubber and leather go smoothly from one
# joint to the next; each hard plate takes the mount nearest its middle (PLATES).
LADDER = [(13.4, "spine1"), (14.4, "spine_base"), (15.4, "spine2"), (16.6, "spine_middle"), (17.8, "spine3"), (18.8, "spine_chest"), (20.0, "spine4")]

PLATES = {
    "meridian": {
        "abdomen_0": "spine_high",
        "abdomen_1": "spine_upper",
        "abdomen_2": "spine_middle",
        "abdomen_3": "spine_low",
    },
    "ranger": {"abdomen_plate": "spine_chest"},
    "relay": {"abdomen_0": "spine_high", "abdomen_1": "spine_middle", "abdomen_2": "spine_low"},
    "zenith": {
        "abdomen_plate": "spine4",
        "abdomen_tail": "spine4",
        "abdomen_lame0": "spine_chest",
        "abdomen_lame1": "spine_middle",
        "abdomen_lame2": "spine_base",
        "abdomen_foot": "spine1",
        "abdomen_rib0": "spine4",
        "abdomen_tie": "spine_upper",
    },
    "vesper": {"abdomen_lame0": "spine4", "abdomen_lame1": "spine_high", "abdomen_spear": "spine1", "abdomen_bone": "spine_base"},
    "cipher": {
        "abdomen_front0": "spine_high",
        "abdomen_front1": "spine_middle",
        "abdomen_front2": "spine_base",
        "abdomen_lame0": "spine_high",
        "abdomen_lame1": "spine_middle",
        "abdomen_lame2": "spine1",
        "abdomen_claw": "spine4",
        "collar_neck_ram": "neck",
    },
    "wisp": {
        "abdomen_lame0": "spine_upper",
        "abdomen_lame1": "spine_middle",
        "abdomen_lame2": "spine_low",
        "abdomen_ram0_L": "strut_front_L",
        "abdomen_ram0_R": "strut_front_R",
        "abdomen_ram1_L": "strut_back_L",
        "abdomen_ram1_R": "strut_back_R",
        "collar_neck_ram": "neck",
    },
}
FLEXIBLE = {("vesper", "abdomen"), ("cipher", "abdomen"), ("wisp", "abdomen")}


def swing(a, b):
    """The smallest rotations that turn the directions a to b."""
    from scipy.spatial.transform import Rotation

    a, b = (x / np.linalg.norm(x, axis=-1, keepdims=True) for x in np.broadcast_arrays(a, b))
    q = np.concatenate([np.cross(a, b), 1 + (a * b).sum(-1, keepdims=True)], -1)
    return Rotation.from_quat(q.reshape(-1, 4)).as_matrix().reshape(*a.shape, 3)


def mounts(m, ref, index):
    """World matrices for the mount joints, for a stance or a batch of animation frames."""
    from scipy.spatial.transform import Rotation

    skin = lambda n: m[..., index[n], :, :] @ np.linalg.inv(ref[index[n]])
    plates = {}
    for name, (a, b, amount) in HINGES.items():
        first, second = skin(a)[..., :3, :3], skin(b)[..., :3, :3]
        rotation = Rotation.from_matrix((first.swapaxes(-1, -2) @ second).reshape(-1, 3, 3))
        relative = Rotation.from_rotvec(rotation.as_rotvec() * amount).as_matrix().reshape(first.shape)
        joint = m[..., index[b], :, :].copy()
        joint[..., :3, :3] = first @ relative @ ref[index[b], :3, :3]
        at = ref[index[b]]
        plates[name] = joint @ np.linalg.inv(at)
        yield joint
    for (a, p), (b, q) in STRUTS.values():
        low, high = plates[a], plates[b]
        start = low[..., :3, :3] @ p + low[..., :3, 3]
        end = high[..., :3, :3] @ q + high[..., :3, 3]
        joint = np.zeros_like(low)
        joint[..., :3, :3] = swing(low[..., :3, :3] @ (q - p), end - start) @ low[..., :3, :3]
        joint[..., :3, 3] = start
        joint[..., 3, 3] = 1
        yield joint


def bind(kit, piece, v, rig):
    """Dense shares for the parts of the waist; None for a piece that keeps its own."""
    weights = np.zeros((len(v), len(rig.names)))
    if name := PLATES.get(kit, {}).get(piece):
        weights[:, rig.index[name]] = 1
        return weights
    if (kit, piece) not in FLEXIBLE:
        return None
    heights, names = zip(*LADDER)
    t = np.interp(v[:, 2], heights, range(len(names)))
    for i, name in enumerate(names):
        weights[:, rig.index[name]] = np.maximum(0, 1 - abs(t - i))
    return weights
