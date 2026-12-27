"""The Erebus rig as numpy arrays: bind pose, every animation frame, and the arm correction."""

import re
from pathlib import Path
from struct import unpack_from

import numpy as np

import torso

ROOT = Path(__file__).resolve().parents[3]
DONOR = ROOT / "data/core.pk3dir/models/player/erebus.iqm"

# Shoulder to elbow and elbow to wrist. The donor has 9.5 and 13.6, which puts the elbow
# far too close to the shoulder. Shoulders, hands and so weapon grips keep their tracks.
UPPER, FORE = 11.9, 10.7
EASE = 34  # most degrees either elbow is turned down about the line from shoulder to hand

# From the donor's left thumb joints to the joints of the thumb that our bodies have, in the bind pose. The donor's
# run up to two units beside it, and a thumb that turns about points outside itself slides together like a telescope.
THUMB = (("Bone.012", (1.19, 1.41, 1.15)), ("Bone.013", (1.42, 1.11, 0.78)), ("Bone.014", (1.65, 0.99, 0.44)))


# Joints of our own, added behind the donor's. Each sits on a joint of the limb and turns half as far as the limb
# does there, so that a knee cap stays in front of a bent knee and cloth keeps its volume round the bend.
# (name, what it hangs on, the bone that turns, the bones whose share of the cloth it takes part of)
HALVES = [
    (f"{name}_{s}", a.format(s), b.format(s), tuple(c.format(s) for c in near))
    for name, a, b, near in (
        ("mid_knee", "upperleg_{}", "lowerleg_{}", ("upperleg_{}",)),
        ("mid_elbow", "upperarm_{}", "forearm_{}", ("upperarm_{}",)),
        ("mid_hip", "spine1", "upperleg_{}", ("spine1", "spine2", "hip_{}")),
        ("mid_arm", "shoulder_{}", "upperarm_{}", ("shoulder_{}", "spine4", "spine3")),
    )
    for s in "LR"
]


def quat(q):
    q = np.asarray(q, float)
    q = q / np.linalg.norm(q, axis=-1, keepdims=True)
    x, y, z, w = np.moveaxis(q, -1, 0)
    m = np.empty((*q.shape[:-1], 3, 3))
    m[..., 0, 0], m[..., 0, 1], m[..., 0, 2] = 1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)
    m[..., 1, 0], m[..., 1, 1], m[..., 1, 2] = 2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)
    m[..., 2, 0], m[..., 2, 1], m[..., 2, 2] = 2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)
    return m


def affine(c):
    c = np.asarray(c, float)
    m = np.zeros((*c.shape[:-1], 4, 4))
    m[..., :3, :3] = quat(c[..., 3:7]) * c[..., None, 7:10]
    m[..., :3, 3] = c[..., :3]
    m[..., 3, 3] = 1
    return m


def unit(v):
    return v / np.maximum(np.linalg.norm(v, axis=-1, keepdims=True), 1e-9)


def swing(a, b):
    """Shortest rotation taking direction a to direction b (batched)."""
    a = a / np.linalg.norm(a, axis=-1, keepdims=True)
    b = b / np.linalg.norm(b, axis=-1, keepdims=True)
    v = np.cross(a, b)
    c = np.sum(a * b, -1)[..., None, None]
    k = np.zeros((*v.shape[:-1], 3, 3))
    k[..., 0, 1], k[..., 0, 2], k[..., 1, 2] = -v[..., 2], v[..., 1], -v[..., 0]
    k[..., 1, 0], k[..., 2, 0], k[..., 2, 1] = v[..., 2], -v[..., 1], v[..., 0]
    return np.eye(3) + k + k @ k / (1 + c)


def rotation(axis, degrees):
    axis = np.asarray(axis, float) / np.linalg.norm(axis)
    r = np.radians(degrees) / 2
    return quat([*(axis * np.sin(r)), np.cos(r)])


def mirrored(bone):
    """The joint of the right side that answers to a left one. Finger joints are numbered 0-14 left, 15-29 right."""
    if bone == "Bone" or bone.startswith("Bone."):
        return f"Bone.{int(bone[5:] or 0) + 15:03d}"
    return bone[:-2] + "_R" if bone.endswith("_L") else bone


def opposite(weights):
    """A left piece's weights as they are on the right piece."""
    if isinstance(weights, dict):
        return {mirrored(n): x for n, x in weights.items()}
    if weights[0] == "run":
        _, at, w, t0, t1, a, b = weights
        return ["run", (-at[0], *at[1:]), (-w[0], *w[1:]), t0, t1, opposite(a), opposite(b)]
    return weights


class Rig:
    def __init__(self, path=DONOR, arms=True, halves=True):
        d = Path(path).read_bytes()
        h = unpack_from("<27I", d, 16)
        text = lambda o: d[h[4] + o : d.index(0, h[4] + o)].decode()
        rows = [unpack_from("<Ii10f", d, h[14] + 48 * i) for i in range(h[13])]
        self.names = [text(r[0]) for r in rows]
        self.parents = [r[1] for r in rows]
        self.index = {n: i for i, n in enumerate(self.names)}
        self.bind = self.world(affine([r[2:] for r in rows]))
        poses = [unpack_from("<iI20f", d, h[16] + 88 * i) for i in range(h[15])]
        raw = np.frombuffer(d, "<u2", h[19] * h[20], h[21]).reshape(h[19], h[20]).astype(float)
        c = np.empty((h[19], len(poses), 10))
        k = 0
        for j, (_, mask, *v) in enumerate(poses):
            for i in range(10):
                c[:, j, i] = v[i]
                if mask & (1 << i):
                    c[:, j, i] += v[i + 10] * raw[:, k]
                    k += 1
        self.frames = self.world(affine(c))
        self.groups = []
        for line in Path(str(path) + ".framegroups").read_text().splitlines():
            if m := re.match(r"(\d+) (\d+) ([\d.]+) (\d) // (\w+)", line):
                self.groups.append((m[5], int(m[1]), int(m[2]), float(m[3])))
        if arms:
            self.bind = self.rearm(self.bind[None])[0]
            self.frames = self.releg(self.rearm(self.frames, self.bind), self.bind)
            if halves:
                self.bind, self.frames = self.halves(self.bind, self.bind), self.halves(self.frames, self.bind)
                parents = {name: a for name, a, _, _ in HALVES}
                for name, a in (parents | torso.MOUNTS).items():
                    self.index[name] = len(self.names)
                    self.names.append(name)
                    self.parents.append(self.index[a])
        self.inverse = np.linalg.inv(self.bind)
        self.at = {n: self.bind[i, :3, 3] for n, i in self.index.items()}

    def world(self, local):
        out = local.copy()
        for i, p in enumerate(self.parents):
            if p >= 0:
                out[..., i, :, :] = out[..., p, :, :] @ local[..., i, :, :]
        return out

    def rearm(self, m, ref=None, upper=UPPER, fore=FORE):
        """Move the elbow along the arm and re-solve it so that shoulder and hand stay put.

        The elbow is also eased downwards (the donor holds its guns with both elbows at shoulder
        height) and, given a corrected bind pose as ref, both arm bones are rolled so that the
        elbow always bends about the same axis of the bone. Rigid elbow caps rely on that.
        """
        m = m.copy()
        down = np.array([0, 0, -1.0])
        for s in "LR":
            a, b, c = (self.index[n + s] for n in ("upperarm_", "forearm_", "hand_"))
            A, B, C = (m[:, i, :3, 3].copy() for i in (a, b, c))
            reach = C - A
            d = np.linalg.norm(reach, axis=1, keepdims=True)
            axis = reach / d
            side = unit(B - A - np.sum((B - A) * axis, 1, keepdims=True) * axis)
            if ref is not None:
                low = unit(down - np.sum(down * axis, 1, keepdims=True) * axis)
                sin = np.sum(axis * np.cross(side, low), 1, keepdims=True)
                phi = np.radians(EASE) * sin
                side = side * np.cos(phi) + np.cross(axis, side) * np.sin(phi)
            dd = np.minimum(d, upper + fore - 1e-3)
            x = (dd * dd + upper * upper - fore * fore) / (2 * dd)
            y = np.sqrt(np.maximum(upper * upper - x * x, 0))
            E = A + axis * x + side * y
            m[:, a, :3, :3] = swing(B - A, E - A) @ m[:, a, :3, :3]
            m[:, b, :3, :3] = swing(C - B, C - E) @ m[:, b, :3, :3]
            m[:, b, :3, 3] = E
            if ref is not None:
                bend = np.linalg.norm(np.cross(unit(E - A), unit(C - E)), axis=1)
                k = np.clip((bend - 0.08) / 0.25, 0, 1)
                k = k * k * (3 - 2 * k)
                a0, b0, c0 = (ref[i, :3, 3] for i in (a, b, c))
                for j, dirs, dirs0 in ((a, unit(E - A), unit(b0 - a0)), (b, unit(C - E), unit(c0 - b0))):
                    hinge = unit(np.cross(E - A, C - E))
                    hinge0 = unit(np.cross(b0 - a0, c0 - b0))
                    now = m[:, j, :3, :3] @ ref[j, :3, :3].T @ hinge0
                    turn = np.arctan2(np.sum(dirs * np.cross(now, hinge), 1), np.sum(now * hinge, 1)) * k
                    q = np.concatenate([dirs * np.sin(turn / 2)[:, None], np.cos(turn / 2)[:, None]], 1)
                    m[:, j, :3, :3] = quat(q) @ m[:, j, :3, :3]
        return m

    def releg(self, m, ref):
        """Roll thigh and shin so that the knee always bends about the same axis, facing the way the plates do.

        The donor's crouch, jump and idle twist the thigh up to 40 degrees away from the way its knee
        bends. Cloth hides that; a rigid knee cap ends up on the side of the leg.
        """
        m = m.copy()
        for s in "LR":
            a, b, c = (self.index[n + s] for n in ("upperleg_", "lowerleg_", "foot_"))
            A, B, C = (m[:, i, :3, 3].copy() for i in (a, b, c))
            hinge = np.cross(unit(B - A), unit(C - B))
            bend = np.linalg.norm(hinge, axis=1)
            hinge = unit(hinge)
            k = np.clip((bend - 0.08) / 0.25, 0, 1)
            k = k * k * (3 - 2 * k)
            for j, dirs, dirs0 in (
                (a, unit(B - A), unit(ref[b, :3, 3] - ref[a, :3, 3])),
                (b, unit(C - B), unit(ref[c, :3, 3] - ref[b, :3, 3])),
            ):
                side = np.array([1.0, 0, 0])
                now = m[:, j, :3, :3] @ ref[j, :3, :3].T @ unit(side - dirs0 * (side @ dirs0))
                turn = np.arctan2(np.sum(dirs * np.cross(now, hinge), 1), np.sum(now * hinge, 1)) * k
                q = np.concatenate([dirs * np.sin(turn / 2)[:, None], np.cos(turn / 2)[:, None]], 1)
                m[:, j, :3, :3] = quat(q) @ m[:, j, :3, :3]
        return m

    def halves(self, m, ref):
        """World matrices of the donor's joints with those of HALVES behind them; ref is the bind pose."""
        from scipy.spatial.transform import Rotation

        m = np.asarray(m)[..., : len(ref), :, :]
        out = [m]
        for _, a, b, _ in HALVES:
            a, b = self.index[a], self.index[b]
            A, B = (m[..., i, :3, :3] @ ref[i, :3, :3].T for i in (a, b))
            turn = Rotation.from_matrix((np.swapaxes(A, -1, -2) @ B).reshape(-1, 3, 3)).as_rotvec() / 2
            half = Rotation.from_rotvec(turn).as_matrix().reshape(A.shape)
            q = m[..., b, :, :].copy()
            q[..., :3, :3] = A @ half @ ref[b, :3, :3]
            out.append(q[..., None, :, :])
        out.extend(joint[..., None, :, :] for joint in torso.mounts(m, ref, self.index))
        return np.concatenate(out, -3)

    def thumbs(self):
        """Put the joints of both thumbs into the flesh, for rig.iqm and for fitting holds.

        Kits do not need it: they are stored in the bind pose, where the place of a joint makes no difference. What
        turns a mesh from the pose it was made in to the bind pose has to use the bind pose before this (made).
        """
        self.made = old = self.bind.copy()
        for side in (1, -1):
            for name, off in THUMB:
                i = self.index[name if side > 0 else mirrored(name)]
                p = self.parents[i]
                self.bind[i, :3, 3] = old[i, :3, 3] + np.multiply(off, (side, 1, 1))
                self.frames[:, i, :3, 3] = (self.frames[:, p] @ np.linalg.inv(self.bind[p]) @ self.bind[i, :, 3])[:, :3]
        self.inverse = np.linalg.inv(self.bind)
        self.at = {n: self.bind[i, :3, 3] for n, i in self.index.items()}
        return self

    def share(self, w):
        """Weights over the donor's joints -> over ours: where a limb blends into the next, by way of the joint between."""
        w = np.c_[w, np.zeros((len(w), len(self.names) - w.shape[1]))].astype(float)
        for name, _, b, near in HALVES:
            b, near = self.index[b], [self.index[n] for n in near]
            a = w[:, near].sum(1)
            k = np.minimum(a, w[:, b])
            w[:, near] *= (1 - k / np.maximum(a, 1e-9))[:, None]
            w[:, b] -= k
            w[:, self.index[name]] = 2 * k
        return w

    def skin(self, frame):
        """Skin matrices (posed world times inverse bind) of every joint for one frame."""
        return self.frames[frame] @ self.inverse

    def group(self, name):
        return next(g for g in self.groups if g[0] == name)
