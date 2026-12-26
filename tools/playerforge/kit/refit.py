"""refit.py <kit> [name]: a finished kit on the other body.

Both mannequins are one mesh in two shapes, so every point near the skin has a counterpart. The garment follows
that change exactly. A plate stays a plate: it gets the smooth map (straight for limbs and boots, slightly curved for
the torso) that follows the change best and leaves it the clearance it had. Everything else, pictures included, is
the first kit's: the file only holds geometry and names the file it extends (ForgeKit.Read).

A kit may correct single pieces with REFIT = {"pauldron": (size, (x, y, z))}, left side.

Reads $TMPDIR/oven/<kit>, writes forge/<name>.vfk and forge/<name>_suit.vfk. Bake and pack the kit itself first.
"""

import ast
import importlib
import sys
from pathlib import Path

import numpy as np
from scipy.spatial import cKDTree

import pack
from body import Body
from oven import GROUPS, OUT, group

CURVED = {"chest": 2, "back": 2, "harness": 2, "belt": 2, "pelvis": 2, "straps": 2, "abdomen": 2}


def basis(p, order):
    x, y, z = p.T
    rows = [np.ones(len(p)), x, y, z]
    if order > 1:
        rows += [x * x, y * y, z * z, x * y, y * z, x * z]
    return np.stack(rows, 1)


class Change:
    """The displacement from one body to the other, smooth in space."""

    def __init__(self, a, b):
        self.a, self.b = a, b
        self.v, self.d = a.data["v2"].astype(float), (b.data["v2"] - a.data["v2"]).astype(float)
        self.tree = cKDTree(self.v)

    def at(self, p, near):
        """Mean over the skin round a point: a wide view for big plates, a narrow one for cloth and fingers."""
        d, i = self.tree.query(p, 160 if near > 0.5 else 12)
        r = d[:, :1] + near
        w = np.exp(-((d / r) ** 2) * 2.5)
        return (w[:, :, None] * self.d[i]).sum(1) / w.sum(1, keepdims=True)


def plate(change, p, order, near, rigid=False):
    """A function on points: the map of this plate, and its derivative."""
    middle, size = p.mean(0), np.abs(p - p.mean(0)).max()
    q = (p - middle) / size
    aim = p + change.at(p, near)
    if rigid:  # one size change, one shift
        k = ((aim - aim.mean(0)) * (p - middle)).sum() / ((p - middle) ** 2).sum()
        shift = aim.mean(0)
        return lambda x: (x - middle) * k + shift, lambda x: np.broadcast_to(np.eye(3) * k, (len(x), 3, 3))
    had = change.a.at(p, 0.4)
    close = np.clip((3 - had) / 2, 0.02, 1)  # the inside of the plate decides
    C = None
    for _ in range(4):
        A = basis(q, order) * close[:, None]
        keep = np.diag([1e-6] + [0.02] * 3 + [0.05] * (A.shape[1] - 4)) * len(p) * 0.2
        C = np.linalg.solve(A.T @ A + keep, A.T @ ((aim - p) * close[:, None]))
        now = p + basis(q, order) @ C
        gap = change.b.at(now, 0.4)
        short = np.clip(np.minimum(had, 1.5) - gap, 0, 1.5)
        e = 0.2
        n = np.stack([change.b.at(now + e * d, 0.4) - change.b.at(now - e * d, 0.4) for d in np.eye(3)], 1)
        n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-6)
        aim = aim + n * short[:, None] * 0.8

    def to(x):
        return x + basis((x - middle) / size, order) @ C

    def turn(x):
        e = 1e-3
        return np.stack([(to(x + e * d) - to(x - e * d)) / (2 * e) for d in np.eye(3)], 2)

    return to, turn


def along(d, f, key, rounds):
    """Evens out a displacement along the cloth: across a cleft or an armpit the nearest skin can be the other side's."""
    m = key.max() + 1
    e = np.unique(np.sort(np.concatenate([key[f[:, [0, 1]]], key[f[:, [1, 2]]], key[f[:, [2, 0]]]]), axis=1), axis=0)
    e = np.r_[e, e[:, ::-1]]
    mean = np.zeros((m, 3))
    np.add.at(mean, key, d)
    mean /= np.bincount(key, minlength=m)[:, None]
    count = np.maximum(np.bincount(e[:, 0], minlength=m), 1)[:, None]
    for _ in range(rounds):
        near = np.zeros_like(mean)
        np.add.at(near, e[:, 0], mean[e[:, 1]])
        mean += (near / count - mean) * 0.5
    return mean[key]


def carried(to, turn, v, n, t):
    J = turn(v)
    n = np.einsum("vji,vj->vi", np.linalg.inv(J), n)
    x = np.einsum("vij,vj->vi", J, t[:, :3])
    n /= np.linalg.norm(n, axis=1, keepdims=True)
    x -= n * (x * n).sum(1, keepdims=True)
    x /= np.maximum(np.linalg.norm(x, axis=1, keepdims=True), 1e-9)
    return to(v), n, np.c_[x, t[:, 3]]


def run(kit, name=None):
    module = importlib.import_module(kit)
    rig, a = module.R, module.B
    b = Body("female" if a.sex == "male" else "male")
    assert np.abs(a.pose - b.pose).max() < 1e-6
    was, mark = (f"{kit}_{s.sex[0]}" for s in (a, b))
    name = name or mark
    change = Change(a, b)
    # the garment
    s = pack.sewn(kit)
    v = s["v"].astype(float)
    from oven import corner_normals

    f = s["f0"].astype(int)
    key = np.unique(np.round(v * 512).astype(int), axis=0, return_inverse=True)[1].ravel()
    v2 = v + along(change.at(v, 0.25), f, key, 12)
    # The middle line stays where it is, so the cloth beside it must not move away, or the seam between tears open.
    k = np.clip(np.abs(v[:, 0]) / 1.6, 0, 1)
    v2[:, 0] = v[:, 0] + (v2[:, 0] - v[:, 0]) * k * k * (3 - 2 * k)
    v2[np.abs(v[:, 0]) < 1e-6, 0] = 0

    def smooth(p):
        fn, area, ang = corner_normals(p, f)
        out = np.zeros((key.max() + 1, 3))
        np.add.at(out, key[f].ravel(), (fn[:, None] * (area[:, None] * ang)[:, :, None]).reshape(-1, 3))
        out = out[key]
        out[np.abs(v[:, 0]) < 1e-6, 0] = 0
        return out / np.maximum(np.linalg.norm(out, axis=1, keepdims=True), 1e-9)

    from scipy.spatial.transform import Rotation

    # turn the old basis by what the surface's own normal turned, so the baked detail stays put
    n0, n1 = smooth(v), smooth(v2)
    axis = np.cross(n0, n1)
    sin, cos = np.linalg.norm(axis, axis=1), (n0 * n1).sum(1)
    R = Rotation.from_rotvec(axis / np.maximum(sin, 1e-9)[:, None] * np.arctan2(sin, cos)[:, None])
    n, t = R.apply(s["n"]), R.apply(s["t"][:, :3])
    left, names = s["w"].astype(float), [str(x) for x in s["names"]]
    items = []
    for side, k, w in (("L", 1, left), ("R", -1, left[:, pack.across(names)])):
        ids, q = pack.skinned(w, names)
        P, N, T = pack.rest(v2 * (k, 1, 1), n * (k, 1, 1), np.c_[t * (k, 1, 1), s["t"][:, 3] * k], ids, q, b, rig)
        items.append((f"suit_{side}", 255, P, N, T, s["uv"], ids, q, [s[f"f{i}"][:, ::k] for i in range(3)]))
    pack.save(name + "_suit", {"BASE": (was + "_suit").encode(), "MESH": pack.pieces_block(items)})
    # the plates
    z = np.load(OUT / kit / "mesh.npz")
    worn = pack.cloth_weights(kit, [], rig)
    order, items, worst = list(GROUPS), [], {}
    for k in map(str, z["names"]):
        v, n, t, uv = (z[f"{k}.{x}"].astype(float) for x in ("v", "n", "t", "uv"))
        base = k[:-2] if k.endswith(("_L", "_R")) else k
        curve = next((c for w, c in CURVED.items() if base.startswith(w)), 1)
        w = ast.literal_eval(str(z[k + ".w"]))
        if not isinstance(w, dict):  # lies on the cloth: every point goes with the skin below it
            to = lambda x: x + change.at(x, 1.0)
            turn = lambda x: np.stack([(to(x + 0.05 * d) - to(x - 0.05 * d)) / 0.1 for d in np.eye(3)], 2)
            dense = pack.lying(worn, v, w)
        else:
            to, turn = plate(change, v, curve, 0.4 if base.startswith("finger") else 1.6, rigid=base.startswith("helmet"))
            dense = np.zeros((len(v), len(rig.names)))
            for bone, share in w.items():
                dense[:, rig.index[bone]] = share
        v2, n, t = carried(to, turn, v, n, t)
        for start, (size, shift) in getattr(module, "REFIT", {}).items():
            if base.startswith(start):  # by the kit's own word: smaller or closer than the body asks for
                v2 = (v2 - v2.mean(0)) * size + v2.mean(0) + np.multiply(shift, (-1 if k.endswith("_R") else 1, 1, 1))
        had, has = a.at(v, 0.4), b.at(v2, 0.4)
        worst[k] = float(np.quantile(np.minimum(had, 1) - np.minimum(has, 1), 0.98))
        if (mount := pack.torso.bind(kit, k, v2, rig)) is not None:
            dense = mount
        ids, q = pack.skinned(dense, rig.names)
        P, N, T = pack.rest(v2, n, t, ids, q, b, rig)
        items.append((k, order.index(group(base)), P, N, T, uv, ids, q, [z[f"{k}.f{i}"] for i in range(3)]))
    pack.save(name, {"BASE": was.encode(), "MESH": pack.pieces_block(items, kit)})
    print("clearance lost (2 % of a plate loses more):", ", ".join(f"{k} {x:.2f}" for k, x in worst.items() if x > 0.08))


if __name__ == "__main__":
    sys.path[:0] = [str(Path(__file__).resolve().parent / "kits")]
    run(*sys.argv[1:])
