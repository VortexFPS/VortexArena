"""clear.py: how deep cloth has to lie so that it never comes out through the plate above it.

A plate is stiff, the cloth under it bends with the joints, so in some poses the cloth swells through. Here the
suit and every plate are put into the poses that the game shows most, and wherever cloth lies on top of a plate the
depth is measured that takes it below the surface. stance.txt is the relaxed stance of the Player Forge page, which is made in
code (game/menu/vortex/forge/ForgeStance.cs); a studio picture with pose=<file> writes it again.
"""

import ast
from pathlib import Path

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd

import oven
import torso
from rig import mirrored

DEEPEST = 1.6  # units at most; ForgeMesh.Press is the same number
# Round wrist and ankle a deep press eats up the limb itself; these pieces are closed inside instead.
MOST = {"hand": 0.35, "cuff": 0.45, "gaiter": 0.6, "boot": 0.7}
STANCE = Path(__file__).with_name("stance.txt")
# clips and how many moments of each; a pose that is only seen for a blink may show a little cloth
CLIPS = {"idle": 6, "run": 10, "runbackwards": 6, "strafeleft": 5, "straferight": 5, "duckidle": 3, "duckwalk": 6, "jump": 4, "shoot": 3, "melee": 4}


def moments(rig):
    """Skin matrices of the poses to try: the stance first, then moments of the clips."""
    rows = np.array([line.split()[-15:] for line in STANCE.read_text().splitlines()], float)  # in the rig's order
    turn = np.array([[1, 0, 0], [0, 0, -1.0], [0, 1, 0]])  # the engine's axes to the rig's
    stance = np.tile(np.eye(4), (len(rig.names), 1, 1))
    assert len(rows) in (len(rig.names), len(rig.names) - len(torso.MOUNTS))
    assert np.abs(rows[:, :3] @ turn.T - rig.bind[:len(rows), :3, 3]).max() < 0.01
    for i, m in enumerate(rows[:, 3:].reshape(-1, 3, 4)):
        stance[i, :3, :3], stance[i, :3, 3] = turn @ m[:, :3] @ turn.T, turn @ m[:, 3]
    if len(rows) < len(stance):
        # The studio stance carries each bridge on its parent, with no clip track.
        fitted = torso.mounts(stance @ rig.bind, rig.bind, rig.index)
        for i, mount in enumerate(fitted, len(rows)):
            if rig.names[i] in torso.HINGES:
                stance[i] = mount @ rig.inverse[i]
            else:
                stance[i] = stance[rig.parents[i]]
    out = [stance]
    for name, first, count, _ in rig.groups:
        for k in range(CLIPS.get(name.lower(), 0)):
            out.append(rig.frames[first + k * count // CLIPS[name.lower()]] @ rig.inverse)
    return np.array(out)


def moved(M, pose, w):
    """Matrices that take points of the A pose, skinned with the dense weights w, into a pose."""
    now, made = np.tensordot(w, M, (1, 0)), np.tensordot(w, pose, (1, 0))
    return now @ np.linalg.inv(made)


def depths(kit, V, N, w, body, rig, near, verbose=True):
    """For every armour slot, how deep each vertex of the suit (left half, then right) has to go."""
    import pack

    parts, blocks = np.load(oven.OUT / kit / "mesh.npz"), np.load(oven.OUT / kit / "blocks.npz")
    pose = body.pose @ np.linalg.inv(rig.bind)
    poses = moments(rig)
    slots = list(oven.GROUPS)
    need = np.zeros((len(slots), len(V)))
    s = cp.arange(0, DEEPEST + 0.01, 0.08, dtype="f4")
    cloth = [moved(M, pose, w) for M in poses]
    report = {}
    for key in parts["names"]:
        key = str(key)
        side = key[-1] if key.endswith(("_L", "_R")) else ""
        base = key[:-2] if side else key
        bones = ast.literal_eval(str(parts[key + ".w"]))
        bends = not isinstance(bones, dict)
        if bends and bones[0] != "run":  # goes with the cloth
            continue
        i = 1 if side == "R" else 0
        if f"{base}|{i}|at" not in blocks.files:
            i = 0
        at, d = blocks[f"{base}|{i}|at"], cp.asarray(blocks[f"{base}|{i}|d"])
        field = lambda p: nd.map_coordinates(d, ((p - cp.asarray(oven.LO, "f4")) / oven.STEP - cp.asarray(at, "f4")).reshape(-1, 3).T, order=1, mode="constant", cval=4.0).reshape(p.shape[:-1])
        # Cloth that belongs under this plate, which lies over it or right beside it in the pose both were made in.
        # The other side of the limb must not count: a plate that reaches into the body is under that cloth.
        v, n = cp.asarray(V, "f4"), cp.asarray(N, "f4")
        ray = field(v[:, None] + n[:, None] * cp.arange(0.0, near, 0.15, dtype="f4")[None, :, None]).min(1)
        q = np.nonzero(cp.asnumpy(ray) < 0.35)[0]
        if not len(q):
            continue
        dense = torso.bind(kit, key, V[q], rig)
        if dense is None and bends:
            dense = pack.lying(None, V[q], bones)
        elif dense is None:
            dense = np.zeros((1, len(rig.names)))
            for bone, x in bones.items():
                dense[0, rig.index[bone]] = x
        deep = []
        for M, c in zip(poses, cloth):
            m = np.linalg.inv(moved(M, pose, dense)) @ c[q]
            p = np.einsum("vij,vj->vi", m[:, :3, :3], V[q]) + m[:, :3, 3]
            t = np.einsum("vij,vj->vi", m[:, :3, :3], N[q])
            t /= np.maximum(np.linalg.norm(t, axis=1, keepdims=True), 1e-9)
            f = field(cp.asarray(p, "f4")[:, None] - cp.asarray(t, "f4")[:, None] * s[None, :, None])
            # out in the open with the plate below it; cloth inside the solid or under it is out of sight already
            hit = f < -0.08
            deep.append(cp.asnumpy(cp.where((f[:, 0] > -0.08) & hit.any(1), s[hit.argmax(1)] + 0.06, 0)))
        deep = np.array(deep)
        least = np.maximum(deep[0], np.quantile(deep[1:], 0.88, axis=0)).clip(max=MOST.get(base, DEEPEST))
        g = next(j for j, names in enumerate(slots) if oven.group(base) == names)
        need[g][q] = np.maximum(need[g][q], least)
        report[key] = f"{key} {(deep[0] > 0.1).mean():.0%}/{(least > 0.1).mean():.0%} {np.quantile(least, 0.95):.2f}"
    if verbose:
        print("cloth over plates (stance / any pose), depth:", "; ".join(report.values()))
    return np.minimum(need, DEEPEST)


def eased(need, V, e, first, slope=0.8, rounds=24):
    """No steps in the cloth: next to a deep place it rises by at most slope per unit."""
    long = np.linalg.norm(V[e[:, 0]] - V[e[:, 1]], axis=1) * slope
    out = need.copy()
    np.maximum.at(out, first, need)
    out = out[first]
    for _ in range(rounds):
        old = out.copy()
        np.maximum.at(out, e[:, 0], old[e[:, 1]] - long)
        np.maximum.at(out, e[:, 1], old[e[:, 0]] - long)
        out = out[first]
    return out
