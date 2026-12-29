"""sight.py: which faces of the armour anybody can ever see.

In the A pose a knee barrel, the inside of a cuff or the back of an elbow lies hidden, and comes into view as soon as
the limb bends. So the pieces and the suit are put into the poses that the game shows, and looked at from all around:
a face that no view shows is left out, a face that only a bent joint shows is kept and gets some light in its shade.
"""

import cupy as cp
import numpy as np

POSES = ("stance", "idle:0", "run:0", "run:4", "run:8", "run:13", "run:17", "runbackwards:4", "strafeleft:3", "straferight:3", "duckidle:0", "duckwalk:2",
         "duckwalk:7", "jump:4", "melee:2", "melee:6")
VIEWS, CELL, APART = 60, 0.13, 0.055


def dots(v, f, apart=APART):
    """Points spread over triangles: which face, and where in it."""
    t = v[f]
    area = np.linalg.norm(np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0]), axis=1) / 2
    n = np.maximum(np.ceil(area / apart**2), 3).astype(int)
    face = np.repeat(np.arange(len(f)), n)
    k = np.arange(len(face)) - np.repeat(np.cumsum(n) - n, n)
    a, b = np.modf((k + 0.5) / n[face])[0], np.modf(k * 0.6180339887 + 0.5)[0]
    r = np.sqrt(a)
    return face, np.c_[1 - r, r * (1 - b), r * b].astype("f4")


def ways(n):
    i = np.arange(n) + 0.5
    z, a = 1 - 2 * i / n, np.pi * (1 + 5**0.5) * i
    r = np.sqrt(1 - z * z)
    return np.c_[r * np.cos(a), r * np.sin(a), z]


def seen(kit, body, pieces):
    """For every piece (name, vertices, faces, weights on its own side) the faces that some view of some pose shows, and
    those of them that show while the figure just stands."""
    from preview import Posed

    start = np.cumsum([0] + [len(f) for _, _, f, _ in pieces])
    poses = [Posed(kit, p, body) for p in POSES]
    cloth = poses[0]
    marks = [dots(v, f) for _, v, f, _ in pieces]
    face = cp.asarray(np.concatenate([m[0] + a for m, a in zip(marks, start)]))
    count = cp.bincount(face, minlength=start[-1])
    shown = cp.zeros(int(start[-1]), bool)
    extra = dots(cloth.v, cloth.f)
    for number, pose in enumerate(poses):
        P, N = [], []
        for (name, v, f, w), (i, b) in zip(pieces, marks):
            q = pose.piece(name, v, np.zeros_like(v), w)[0]
            t = q[f]
            n = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
            N.append((n / np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12))[i].astype("f4"))
            P.append(np.einsum("nkc,nk->nc", t[i], b).astype("f4"))
        q = pose.move(cloth.v, np.zeros_like(cloth.v), cloth.w)[0]
        rest = cp.asarray(np.einsum("nkc,nk->nc", q[cloth.f][extra[0]], extra[1]), "f4")
        P, N = cp.asarray(np.concatenate(P)), cp.asarray(np.concatenate(N))
        every = cp.concatenate([P, rest])
        for way in ways(VIEWS):
            w = np.array(way)
            u = np.cross(w, (0, 0, 1.0) if abs(w[2]) < 0.9 else (1.0, 0, 0))
            u /= np.linalg.norm(u)
            r = np.cross(w, u)
            x = every @ cp.asarray(np.c_[u, r, w], "f4")
            low = x[:, :2].min(0)
            at = ((x[:, :2] - low) / CELL).astype("i4")
            wide = int(at[:, 1].max()) + 1
            cell = at[:, 0] * wide + at[:, 1]
            near = cp.full((int(at[:, 0].max()) + 1) * wide, -1e9, "f4")
            cp.maximum.at(near, cell, x[:, 2])  # towards the eye is up; the points lie too close together to leave pinholes
            k = cp.nonzero((x[: len(P), 2] > near[cell[: len(P)]] - 0.16) & (N @ cp.asarray(w, "f4") > 0.05))[0]
            hits = cp.bincount(face[k], minlength=len(count))
            shown |= (hits >= 3) & (hits > 0.12 * count)
        if number == 1:
            still = cp.asnumpy(shown)
    shown = cp.asnumpy(shown)
    return [(shown[a:b], still[a:b]) for a, b in zip(start, start[1:])]


def ringed(f, keep):
    """The faces, and those that share an edge with them."""
    e = np.sort(f[:, [0, 1, 1, 2, 2, 0]].reshape(-1, 2), 1)
    _, i = np.unique(e, axis=0, return_inverse=True)
    i = i.reshape(-1)
    return keep | (np.bincount(i, np.repeat(keep, 3))[i].reshape(-1, 3) > 0).any(1)
