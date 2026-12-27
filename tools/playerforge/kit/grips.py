"""Close both hands of the rig round every weapon and write the poses down for PlayerFingers.cs.

    TMPDIR=<folder with mann/> python grips.py              all weapons, and write WeaponGrasp.g.cs (minutes)
    TMPDIR=<folder with mann/> python grips.py nex uzi      only try these and say how well the hands fit

A pose is searched for, not modelled. HOLDS says roughly what a hand should hold: the middle line of a handle
or fore-end. From there the palm and all joints move together until the skin of palm and fingers rests on the
weapon and none of it is inside (damped least squares on the glove's points in the weapon's distance field),
while joints stay near a natural curl and the wrist near its forearm. Many starts, best one wins.

Everything about a hand is said in its own axes, so that one table fits hands of any size and both sides:
    f    from the wrist to the middle of the two middle knuckles
    s    towards the index finger along the knuckles
    out  the back of the hand
A finger is a splay and three bends added up from the knuckle; a thumb is a turn of its first bone and two
bends. Weapon space is that of WeaponGrip.cs: forward, left, up from the weapon's socket.
"""

import copy
import os
import struct
import sys
from pathlib import Path

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd
from scipy.spatial.transform import Rotation

from mannequin import CHAINS
from rig import ROOT, Rig, unit

WEAPONS = ROOT / "data/core.pk3dir/models/weapons"
TABLE = ROOT / "src/VortexArena.Engine/Simulation/WeaponGrasp.g.cs"
CELL = 0.1
SIZE = 0.75  # of the guns players hold, cl_player_weapon_scale; HOLDS and GIVES below are for the whole mesh

# Right hand: middle line of the handle from the index finger's end to the little finger's, and the trigger's face:
# None if the mesh has none to put a finger on (the finger squeezes the handle), False if nothing is pulled at all.
# Left hand: the same line of what it holds, and where the back of the hand looks.
HOLDS = {
    "arc": (((1, 1, 3.5), (-3.5, 1, 1), (1.6, 1, 2.0)), ((12, 1, -2.6), (6, 1, -2.6), (0, 0, -1))),
    "campingrifle": (((2, 0, 0.6), (0, 0, -3), (3.1, 0, 0.9)), ((12, 0, 1.2), (6, 0, 1.2), (0, 0, -1))),
    "crylink": (((4.2, 0, 2.4), (-1, 0, 0.8), None), ((14, -0.8, 0.9), (8, -0.8, 0.7), (0, 0, -1))),
    "electro": (((3.8, 0, 2.5), (2, 0, -2), (6, 0, 2)), ((11.3, 0, -0.7), (7.4, 0, -0.6), (0, 0, -1))),
    "fireball": (((3.5, 0, 2.5), (0.5, 0, -2), (5, 0, 2)), ((12, 0, 0.9), (6, 0, 1.2), (0, 0, -1))),
    "gl": (((0.7, 0.2, 1.2), (0.7, 0.2, -2.7), (2.4, 0.2, 0.8)), ((12.5, -1, -0.1), (7.5, -1, -0.1), (0, 0, -1))),
    "hagar": (((1, 0, 4), (-1, 0, -1.5), None), ((11, 0, 0), (5, 0, 0), (0, 0, -1))),
    "hlac": (((3, 0, -2), (1, 0, -7.5), (5, 0, -2.6)), ((12, 0, -1), (12, 0, -6), (0.3, 1, 0))),
    "hookgun": (((5, 0.5, 0), (4.5, 0.5, -3), (6.7, 0.5, 0)), ((13, 0.45, 2.4), (8, 0.45, 2.4), (0, 0, -1))),
    "laser": (((2.5, 1, 4), (0.7, 1, -0.5), (5.3, 1, 3)), ((11, 1, -1.5), (5.5, 1, -1.5), (0, 0, -1))),
    "minelayer": (((-3.6, 0, 6.2), (-3.6, 0, 1.5), (-1.9, 0, 5)), ((8, 0, -3), (3, 0, -1), (-0.2, 0, -1))),
    "minstanex": (((1, 0, 0.5), (-1, 0, -3), (3, 0, 0.3)), ((15, 0, 0.2), (9, 0, 0.2), (0, 0, -1))),
    "nex": (((2, 0, 2), (0, 0, -2.2), (4, 0, 1.2)), ((14.5, 0, -3.9), (10.5, 0, -0.6), (-0.65, 0, -0.76))),
    "ok_hmg": (((1.2, 0, 0), (1, 0, -4), (4, 0, -0.6)), ((15, -2.6, -3), (10.4, -2.6, -3), (0, 0, -1))),
    "ok_mg": (((3.6, 2.1, 1), (3.4, 2.1, -3), (5.3, 2.1, -0.4)), ((17, 2, -0.5), (11, 2, -0.5), (0, 0, -1))),
    "ok_rl": (((2.7, 2.4, 4), (2.7, 2.4, -1.5), (4.8, 2.4, 2)), ((16.5, 2.4, -1.1), (12.8, 2.4, -1.1), (0, 0, -1))),
    "ok_shotgun": (((4, 1.9, 0), (1.7, 1.9, -5), (6.2, 1.9, -0.5)), ((14, 1.9, 0.6), (9, 1.9, 0.6), (0, 0, -1))),
    "ok_sniper": (((6.3, 2.1, 1.5), (3, 2.1, -3.5), None), ((14, 2, -4.2), (9, 2, -4.2), (0, 0, -1))),
    "porto": (((3.7, 0, 1), (3, 0, -2.8), (5.3, 0, 0.2)), ((13, 0, 1.3), (8, 0, 1.3), (0, 0, -1))),
    "rl": (((2.5, 0, 1.5), (-0.2, 0, -3.5), (4.2, 0, 1)), ((14, 0, 4), (8, 0, 4), (0, 0, -1))),
    "seeker": (((3, 0, 3), (2.7, 0, -3.5), None), ((12.5, 0, 4.2), (8.3, 0, 3.8), (0, 0, -1))),
    "shotgun": (((2.5, 1, 1), (1, 1, -5), (4.3, 1, 0.8)), ((12, 0.9, -1.5), (6, 0.9, -1.5), (0, 0, -1))),
    "uzi": (((1.6, 0.55, 1), (0.3, 0.55, -2.8), (3.3, 0.55, 0.3)), ((9.5, 0.55, 0.6), (9.5, 0.55, -4.4), (0.4, 1, 0))),
    "tuba": (((7.5, 3.5, 3), (7.5, 3.5, -4), False), ((5, 3.5, -4), (5, 3.5, -10), (0.3, 1, 0))),
}
# Holes that take two gloved fingers and not three: the frame under them, a box from corner to corner, gives way to
# the right hand's last ones. A finger that goes into the frame looks better than an open hand over the hole.
GIVES = {
    "electro": ((3.7, -3, -7), (8, 3, -1.1)),
    "gl": ((-1.4, -3, -5), (7, 3, -1.9)),
    "hagar": ((1.2, -3, -4), (6, 3, -0.4)),
    "ok_mg": ((4.9, -1, -6), (9, 5, -1.9)),
}


# ---- weapons ----


def mesh(name):
    """Vertices and triangles of the first frame, as large as in the hand."""
    v, f = read(name)
    return v * SIZE, f


def read(name):
    """Half of the .md3 files are IQM inside."""
    d = (WEAPONS / f"v_{name}.md3").read_bytes()
    if d[:4] == b"INTE":
        h = struct.unpack_from("<27I", d, 16)
        for i in range(h[7]):
            kind, _, _, _, at = struct.unpack_from("<5I", d, h[9] + 20 * i)
            if kind == 0:
                v = np.frombuffer(d, "<f4", h[8] * 3, at).reshape(-1, 3).astype(float)
        return v, np.frombuffer(d, "<u4", h[10] * 3, h[11]).reshape(-1, 3).astype(int)
    *_, count, _, _, _, at, _ = struct.unpack_from("<4si64s9i", d, 0)
    V, F, n = [], [], 0
    for _ in range(count):
        *_, nv, nt, tris, _, _, verts, size = struct.unpack_from("<4s64s10i", d, at)
        V.append(np.frombuffer(d, "<i2", nv * 4, at + verts).reshape(-1, 4)[:, :3] / 64.0)
        F.append(np.frombuffer(d, "<i4", nt * 3, at + tris).reshape(-1, 3) + n)
        n += nv
        at += size
    return np.concatenate(V), np.concatenate(F)


NEAREST = cp.RawKernel(
    r"""
typedef float3 v3;
static __device__ v3 S(v3 a, v3 b) { return make_float3(a.x-b.x, a.y-b.y, a.z-b.z); }
static __device__ float D(v3 a, v3 b) { return a.x*b.x + a.y*b.y + a.z*b.z; }
static __device__ v3 X(v3 a, v3 b) { return make_float3(a.y*b.z-a.z*b.y, a.z*b.x-a.x*b.z, a.x*b.y-a.y*b.x); }
static __device__ float E(v3 p, v3 d) { float t = D(p,d)/fmaxf(D(d,d),1e-12f); t = fminf(fmaxf(t,0.f),1.f);
    v3 q = make_float3(p.x-t*d.x, p.y-t*d.y, p.z-t*d.z); return D(q,q); }
extern "C" __global__ void nearest(const float* P, const float* T, float* out, int np, int nt) {
    int i = blockIdx.x*blockDim.x + threadIdx.x; if (i >= np) return;
    v3 p = make_float3(P[3*i], P[3*i+1], P[3*i+2]); float best = 1e12f, turn = 0;
    for (int k = 0; k < nt; k++) {
        const float* t = T + 9*k;
        v3 a = make_float3(t[0]-p.x, t[1]-p.y, t[2]-p.z), b = make_float3(t[3]-p.x, t[4]-p.y, t[5]-p.z),
           c = make_float3(t[6]-p.x, t[7]-p.y, t[8]-p.z);
        float la = sqrtf(D(a,a)), lb = sqrtf(D(b,b)), lc = sqrtf(D(c,c));
        turn += atan2f(D(a, X(b,c)), la*lb*lc + D(a,b)*lc + D(b,c)*la + D(c,a)*lb);
        v3 ab = S(b,a), bc = S(c,b), ca = S(a,c), n = X(ab, S(c,a)), o = make_float3(0,0,0);
        float d;
        if (D(X(ab,n), S(o,a)) <= 0 && D(X(bc,n), S(o,b)) <= 0 && D(X(ca,n), S(o,c)) <= 0 && D(n,n) > 1e-12f)
            { d = D(n,a); d = d*d/D(n,n); }
        else d = fminf(E(S(o,a),ab), fminf(E(S(o,b),bc), E(S(o,c),ca)));
        best = fminf(best, d);
    }
    out[2*i] = sqrtf(best); out[2*i+1] = turn / 6.2831853f;
}""",
    "nearest",
)


class Solid:
    """Signed distance to a weapon, on a grid over the part of it that hands can reach."""

    def __init__(self, name, cache=None):
        self.v, self.f = mesh(name)
        file = cache and Path(cache) / f"{name}.npz"
        if file and file.exists():
            z = np.load(file)
            self.lo, self.d = cp.asarray(z["lo"]), cp.asarray(z["d"], "f4")
            return
        lo = np.maximum(self.v.min(0) - 3, (-9, -7, -14))
        hi = np.minimum(self.v.max(0) + 3, (22, 10, 11))
        n = np.ceil((hi - lo) / CELL).astype(int) + 1
        p = np.stack(np.meshgrid(*(lo[i] + CELL * np.arange(n[i]) for i in range(3)), indexing="ij"), -1)
        d, turn = self.nearest(p.reshape(-1, 3)).T
        # quake meshes wind clockwise, the others the other way; open shells count from half a turn
        turn = turn * np.sign(np.sum(np.linalg.det(self.v[self.f])))
        d = np.where(turn > 0.5, -d, d).reshape(n).astype("f4")
        self.lo, self.d = cp.asarray(lo, "f4"), cp.asarray(d)
        if file:
            file.parent.mkdir(parents=True, exist_ok=True)
            np.savez_compressed(file, lo=lo.astype("f4"), d=d.astype("f2"))

    def without(self, box):
        """The same weapon with a box cut out of it."""
        out = copy.copy(self)
        axes = [self.lo[i] + CELL * cp.arange(self.d.shape[i], dtype="f4") for i in range(3)]
        inside = [cp.minimum(x - box[0][i], box[1][i] - x) for i, x in enumerate(axes)]
        out.d = cp.maximum(self.d, cp.minimum(cp.minimum(inside[0][:, None, None], inside[1][:, None]), inside[2]))
        return out

    def nearest(self, p):
        tris = cp.asarray(self.v[self.f], "f4").ravel()
        out = []
        for i in range(0, len(p), 1 << 18):
            q = cp.asarray(p[i : i + (1 << 18)], "f4")
            r = cp.empty((len(q), 2), "f4")
            NEAREST(((len(q) + 127) // 128,), (128,), (q.ravel(), tris, r, np.int32(len(q)), np.int32(len(self.f))))
            out.append(cp.asnumpy(r))
        return np.concatenate(out)

    def __call__(self, p):
        q = (p - self.lo) / CELL
        # past the grid's edge, the distance back to the grid is added
        top = cp.asarray(self.d.shape, "f4") - 1
        far = cp.linalg.norm(q - cp.clip(q, 0, top), axis=-1) * CELL
        return nd.map_coordinates(self.d, cp.moveaxis(q, -1, 0), order=1, mode="nearest") + far


# ---- hands ----


def axes(hand, knuckles, right):
    """Columns f, s, out of the hand with this wrist and these four knuckles (index to little finger)."""
    f = unit((knuckles[1] + knuckles[2]) / 2 - hand)
    out = unit(np.cross(f, knuckles[0] - knuckles[3])) * (1 if right else -1)
    return np.stack([f, np.cross(out, f) * (1 if right else -1), out], 1)


def rotvec(r):
    """Rotation matrices of rotation vectors in radians (batched, on the GPU)."""
    a = cp.linalg.norm(r, axis=-1)[..., None, None]
    k = cp.zeros((*r.shape[:-1], 3, 3), "f4")
    k[..., 0, 1], k[..., 0, 2], k[..., 1, 2] = -r[..., 2], r[..., 1], -r[..., 0]
    k[..., 1, 0], k[..., 2, 0], k[..., 2, 1] = r[..., 2], -r[..., 1], r[..., 0]
    s = cp.sinc(a / np.pi)
    c = 0.5 * cp.sinc(a / 2 / np.pi) ** 2
    return cp.eye(3, dtype="f4") + s * k + c * (k @ k)


def turn(a, b):
    """Shortest rotation from unit vectors a to b (batched, on the GPU)."""
    v = cp.cross(a, b)
    k = cp.zeros((*v.shape[:-1], 3, 3), "f4")
    k[..., 0, 1], k[..., 0, 2], k[..., 1, 2] = -v[..., 2], v[..., 1], -v[..., 0]
    k[..., 1, 0], k[..., 2, 0], k[..., 2, 1] = v[..., 2], -v[..., 1], v[..., 0]
    return cp.eye(3, dtype="f4") + k + k @ k / (1.0001 + cp.sum(a * b, -1))[..., None, None]


class Hand:
    """One hand of the rig in its own axes, about its wrist: joints, directions of the bones and gloved skin."""

    def __init__(self, rig, right, data=None, count=900):
        self.right = right
        side = "LR"[right]
        self.hand = rig.index["hand_" + side]
        self.bones = [[rig.index[n] for n in chain] for chain in CHAINS[side]]
        at = lambda b: rig.bind[b][:3, 3]
        self.C = axes(at(self.hand), [at(c[0]) for c in self.bones[:4]], right)
        own = lambda v: np.asarray(v) @ self.C
        self.joint = np.array([[own(at(b) - at(self.hand)) for b in c] for c in self.bones])
        self.along = np.array([[own(unit(rig.bind[b][:3, 1])) for b in c] for c in self.bones])
        self.knuckle = (self.joint[1, 0] + self.joint[2, 0]) / 2
        # where the idle clip has the hand, in weapon space
        idle = rig.frames[rig.group("idle")[1]]
        socket = np.linalg.inv(idle[rig.index["bip01 r hand"]])
        place = lambda n: (socket @ idle[rig.index[n]])[:3, 3]
        self.idle = (socket @ idle[self.hand])[:3, :3] @ rig.bind[self.hand][:3, :3].T @ self.C
        self.wrist, self.elbow, self.shoulder = place("hand_" + side), place("forearm_" + side), place("upperarm_" + side)
        if data is not None:
            self._skin(rig, data, count)

    def _skin(self, rig, z, count):
        w, v, tri = z["w2"], z["v2"], z["t2"]
        ids = [self.hand] + [b for c in self.bones for b in c]
        keep = w[:, ids].sum(1) > 0.6
        M = rig.made[: w.shape[1]] @ np.linalg.inv(z["pose"][: w.shape[1]])
        v = np.einsum("vj,jab,vb->va", w, M, np.c_[v, np.ones(len(v))])[:, :3]
        v = (v - rig.bind[self.hand][:3, 3]) @ self.C
        t = np.r_[-1, np.arange(keep.sum())][(np.where(keep, np.cumsum(keep), 0))]
        tri = t[tri[keep[tri].all(1)]]
        v, w = v[keep], w[keep][:, ids]
        if self.right != (np.linalg.det(self.C) > 0):
            raise ValueError("the hand's axes are mirrored")
        n = np.zeros_like(v)
        face = np.cross(v[tri[:, 1]] - v[tri[:, 0]], v[tri[:, 2]] - v[tri[:, 0]]) * np.sign(np.linalg.det(self.C))
        for i in range(3):
            np.add.at(n, tri[:, i], face)
        n = unit(n)
        w = w / w.sum(1, keepdims=True)
        self.skin = (v, tri, w)  # dense, for pictures
        part = w.argmax(1)
        bone = np.r_[-1, np.arange(15) // 3]
        # which way a point's pad looks: under the hand for palm and fingers, away from the nail for the thumb
        nail = np.where((bone[part] == 4)[:, None], self.nail(), np.array([0, 0, 1.0]))
        pad = -np.sum(n * nail, 1)
        v = v + n * np.where(pad > 0.2, 0.13, 0.19)[:, None]
        pick = [np.random.default_rng(1).integers(len(v))]
        d = np.full(len(v), 1e9)
        for _ in range(count - 1):  # farthest point first, so that they are spread evenly
            d = np.minimum(d, np.sum((v - v[pick[-1]]) ** 2, 1))
            pick.append(int(d.argmax()))
        self.points, self.pad, self.part = v[pick], pad[pick], part[pick]
        self.share = w[pick]

    def nail(self):
        """The nail side of the straight thumb: square to it and towards the index finger."""
        d = self.along[4, 0]
        s = np.array([0, 1.0, 0])
        return unit(s - d * (d @ s))

    def rest(self):
        """The turn of the first thumb bone as it is bound: its direction, nail and hinge as columns."""
        d, n = self.along[4, 0], self.nail()
        return np.stack([d, n, np.cross(d, n)], 1)

    def bend(self, q):
        """Finger joints from angles. q: (batch, 21) radians: splay and three added-up bends for each finger,
        the first thumb bone's turn as a rotation vector and two added-up bends. Returns turns and new places
        of the wrist and all 15 bones, in the hand's axes."""
        n = len(q)
        R = cp.empty((n, 16, 3, 3), "f4")
        P = cp.zeros((n, 16, 3), "f4")
        R[:, 0] = cp.eye(3)
        base = rotvec(q[:, 16:19])
        along, joint = cp.asarray(self.along, "f4"), cp.asarray(self.joint, "f4")
        for d in range(5):
            if d < 4:
                side, up = q[:, 4 * d], q[:, 4 * d + 1 : 4 * d + 4]
                out = cp.asarray([0, 0, 1], "f4")
                ahead = cp.stack([cp.cos(side), cp.sin(side), 0 * side], 1)
                goal = [ahead * cp.cos(up[:, k : k + 1]) - out * cp.sin(up[:, k : k + 1]) for k in range(3)]
            else:
                g, nail, up = base[:, :, 0], base[:, :, 1], q[:, 19:21]
                goal = [g] + [g * cp.cos(up[:, k : k + 1]) - nail * cp.sin(up[:, k : k + 1]) for k in range(2)]
            T, at = None, cp.broadcast_to(joint[d, 0], (n, 3))
            for k in range(3):
                b = 1 + 3 * d + k
                if k:
                    at = at + (T @ (joint[d, k] - joint[d, k - 1])[:, None])[:, :, 0]
                    now = (T @ along[d, k][:, None])[:, :, 0]
                    T = turn(now, goal[k]) @ T
                elif d < 4:
                    T = turn(cp.broadcast_to(along[d, 0], (n, 3)), goal[0])
                else:
                    T = base @ cp.asarray(self.rest().T, "f4")
                R[:, b], P[:, b] = T, at
        return R, P

    def basis(self, points, share):
        """Every point as 64 numbers: its place about each bone, and 1, times the bone's share of it."""
        home = np.concatenate([np.zeros((1, 3)), self.joint.reshape(-1, 3)])
        own = np.concatenate([points[:, None] - home, np.ones((len(points), 16, 1))], 2)
        return cp.asarray((own * share[:, :, None]).reshape(len(points), 64).T, "f4")


# ---- the search ----

DEG = np.pi / 180
CURL = np.array([[62, 72, 42]] * 4) * DEG  # bend of each joint of a hand closed round a handle
TRIGGER = np.array([22, 32, 18]) * DEG  # the index finger laid along the guard
PRESS = np.array([30, 58, 30]) * DEG
SPLAY = np.array([7, 1, -5, -10]) * DEG
THUMB = {True: np.array([-10, 32, 32, 8, 32]) * DEG, False: np.array([-30, 48, 40, 8, 28]) * DEG}  # opposed to the fingers
ROUND = np.array([24, 20, 20]) * DEG  # how far its first bone turns from there
LOW, HIGH = np.array([-4, 4, 2]) * DEG, np.array([86, 100, 70]) * DEG
CENTRE = np.array([0.25, 0, -1.45])  # middle of a closed fist from the middle of its knuckles
ROLL = {True: (-65 * DEG, 5 * DEG), False: (-5 * DEG, 125 * DEG)}  # right and left hand about the forearm, from the idle clip
WRIST = np.array([28, 45]) * DEG  # towards thumb or little finger, and up or down
REACH = 0.92  # share of the arm's length after which PlayerArmIk draws the gun in
FAR = 23.3  # the left wrist's farthest place from its shoulder: the stock women, with shorter arms, let go beyond it


class Search:
    """Fits one hand to one weapon from many starts at once."""

    def __init__(self, hand, solid, hold, shift=np.zeros(3), other=None):
        self.hand, self.solid, self.other = hand, solid, other
        a, b, last = hold
        self.a, self.b = np.array(a, float), np.array(b, float)
        self.trigger = np.array(last, float) if hand.right and last else None
        self.squeeze = last is None
        self.back = None if hand.right else unit(np.array(last, float))
        g = lambda v: cp.asarray(v, "f4")
        self.basis = hand.basis(hand.points, hand.share)
        self.elbow, self.shoulder, self.wrist = hand.elbow + shift, hand.shoulder + shift, hand.wrist + shift
        # how much each point wants to touch
        part, pad, p = hand.part, hand.pad, hand.points
        touch = np.zeros(len(p))
        free = self.trigger is not None
        for k in range(16):
            mine = (part == k) & (pad > 0.45)
            if k == 0:
                mine &= p[:, 0] > 0.9
                w = 1.5
            else:
                w = (0.6, 1.0, 1.4)[(k - 1) % 3] * (0.45 if free and k < 4 else 1)
            touch[mine] = w / np.sqrt(max(mine.sum(), 1))
        self.touch = g(touch)
        self.press_in = g([1 / np.sqrt((part == k).sum()) for k in part])
        self.far = cp.asarray(np.flatnonzero(part >= 14))  # the thumb past its first bone
        curl = CURL.copy()
        if free:
            curl[0] = TRIGGER
        self.curl = g(curl)
        self.thumb = THUMB[hand.right]

    # -- starts --

    def starts(self):
        """Places (batch, 3), axes (batch, 3, 3) and joint angles (batch, 21) to begin from."""
        line = unit(self.a - self.b)
        out = []
        if self.back is None:
            base = np.array([0, -1.0, 0])
            turns = (-35, -10, 15, 40)
        else:
            base = self.back
            turns = (-60, -30, 0, 30, 60)
        for t in (0.25, 0.4, 0.55, 0.75):
            for angle in turns:
                for tip in (-15, 15):
                    back = unit(base - line * (base @ line))
                    back = Rotation.from_rotvec(line * angle * DEG).apply(back)
                    M = np.stack([np.cross(line, back) * (1 if self.hand.right else -1), line, back], 1)
                    M = Rotation.from_rotvec(back * tip * DEG).as_matrix() @ M
                    c = self.a + (self.b - self.a) * t
                    for off, closed in ((0.0, 0.55), (0.6, 0.55), (0.3, 1.0)):
                        out.append((c - M @ (CENTRE + [0, 0, -off]), M, closed))
        n = len(out)
        q = np.zeros((n, 21))
        for d in range(4):
            q[:, 4 * d] = SPLAY[d]
            q[:, 4 * d + 1 : 4 * d + 4] = np.cumsum(cp.asnumpy(self.curl[d]) * np.array([o[2] for o in out])[:, None], 1)
        q[:, 16:19], q[:, 19:21] = self.thumb[:3] * 0.8, np.cumsum(self.thumb[3:] * 0.4)
        return np.array([o[0] for o in out]), np.array([o[1] for o in out]), q

    # -- cost --

    def forearm(self, wrist):
        """Direction of the forearm once PlayerArmIk has moved this wrist there."""
        if self.hand.right:
            return cp.broadcast_to(cp.asarray(unit(self.wrist - self.elbow), "f4"), wrist.shape)
        U, E, H = (cp.asarray(v, "f4") for v in (self.shoulder, self.elbow, self.wrist))
        up, low = E - U, H - E
        a, b = cp.linalg.norm(up), cp.linalg.norm(low)
        to = wrist - U
        d = cp.linalg.norm(to, axis=-1, keepdims=True)
        axis = to / d
        d = cp.clip(d, abs(a - b) + 0.1, REACH * (a + b))
        x = (d * d + a * a - b * b) / (2 * d)
        y = cp.sqrt(cp.maximum(a * a - x * x, 0))
        pole = cp.broadcast_to(up / a - low / b, axis.shape)
        pole = pole - axis * cp.sum(pole * axis, -1, keepdims=True)
        pole = pole / cp.linalg.norm(pole, axis=-1, keepdims=True)
        lower = axis * (d - x) - pole * y
        return lower / cp.linalg.norm(lower, axis=-1, keepdims=True)

    def place(self, x, M0):
        """x: (batch, 27) place of the knuckles, small turn of M0, joint angles."""
        M = rotvec(x[:, 3:6]) @ M0
        R, P = self.hand.bend(x[:, 6:])
        k = cp.asarray(self.hand.knuckle, "f4")
        return x[:, :3], M, R, P, k

    def world(self, v, K, M, k):
        return ((v - k) @ cp.swapaxes(M, 1, 2)) + K[:, None]

    def skin(self, basis, K, M, R, P, k):
        """The hand's points on the weapon."""
        at = self.world(P, K, M, k)
        A = cp.concatenate([M[:, None] @ R, at[..., None]], 3)  # batch, bone, xyz, 4
        A = cp.moveaxis(A, 2, 1).reshape(-1, 64)
        return cp.moveaxis((A @ basis).reshape(len(K), 3, -1), 1, 2)

    def residuals(self, x, M0, soft, full=False):
        K, M, R, P, k = self.place(x, M0)
        q = x[:, 6:]
        skin = self.skin(self.basis, K, M, R, P, k)
        d = self.solid(skin)
        if full:
            return d, skin, K, M
        out = [cp.maximum(-d - 0.02, 0) * self.press_in / 0.045]
        gap = cp.maximum(d, 0) / 0.22
        out.append(self.touch * gap / cp.sqrt(1 + (gap / soft) ** 2))

        # joints: near a natural curl, inside their limits, tendons shared, neighbours alike
        side = q[:, [0, 4, 8, 12]]
        up = cp.stack([q[:, 4 * i + 1 : 4 * i + 4] for i in range(4)], 1)
        bend = cp.concatenate([up[:, :, :1], up[:, :, 1:] - up[:, :, :-1]], 2)
        g = lambda v: cp.asarray(v, "f4")
        n = len(x)
        out.append(((bend - self.curl) / (55 * DEG)).reshape(n, -1))
        out.append((side - g(SPLAY)) / (5 * DEG))
        out.append(((cp.maximum(bend - g(HIGH), 0) + cp.maximum(g(LOW) - bend, 0)) / (4 * DEG)).reshape(n, -1))
        out.append((bend[:, :, 2] - 0.6 * bend[:, :, 1]) / (22 * DEG))
        first = 1 if self.trigger is not None else 0
        out.append(((bend[:, first:-1] - bend[:, first + 1 :]) / (22 * DEG)).reshape(n, -1))
        t = cp.stack([q[:, 19], q[:, 20] - q[:, 19]], 1)
        out.append((q[:, 16:19] - g(self.thumb[:3])) / (22 * DEG))
        out.append(cp.maximum(cp.abs(q[:, 16:19] - g(self.thumb[:3])) - g(ROUND), 0) / (5 * DEG))
        out.append((t - g(self.thumb[3:])) / (40 * DEG))
        out.append((cp.maximum(t - 50 * DEG, 0) + cp.maximum(-6 * DEG - t, 0)) / (4 * DEG))

        # the wrist: nearly straight, and rolled about the forearm only the way that takes the clip's twist out
        wrist = self.world(cp.zeros((n, 1, 3), "f4"), K, M, k)[:, 0]
        arm = self.forearm(wrist)
        before = g(unit(self.wrist - self.elbow))
        off = M @ cp.swapaxes(turn(cp.broadcast_to(before, arm.shape), arm) @ g(self.hand.idle), 1, 2)
        spin = cp.stack([off[:, 2, 1] - off[:, 1, 2], off[:, 0, 2] - off[:, 2, 0], off[:, 1, 0] - off[:, 0, 1]], 1) / 2
        roll = 2 * cp.arctan2(cp.sum(spin * arm, 1), (cp.trace(off, axis1=1, axis2=2) + 1) / 2)[:, None]
        low, high = ROLL[self.hand.right]
        out.append((roll - (low + high) / 2) / (100 * DEG))
        out.append((cp.maximum(roll - high, 0) + cp.maximum(low - roll, 0)) / (12 * DEG))
        if not self.hand.right:
            out.append(cp.maximum(cp.linalg.norm(wrist - g(self.shoulder), axis=1, keepdims=True) - FAR, 0) / 0.1)
        ahead = (cp.swapaxes(M, 1, 2) @ arm[:, :, None])[:, :, 0]
        out.append(ahead[:, 1:] / g(np.sin(WRIST)))
        out.append(cp.maximum(cp.abs(ahead[:, 1:]) - g(np.sin(WRIST)), 0) / 0.12)
        out.append(cp.maximum(0.5 - ahead[:, :1], 0) / 0.12)  # and not folded back

        # the fist is round the line, and level with the trigger
        a, b = g(self.a), g(self.b)
        c = K + (M @ g(CENTRE)[:, None])[:, :, 0]
        line = b - a
        size = cp.linalg.norm(line)
        margin = float(min(1.4 / size, 0.4))
        f = cp.clip(((c - a) @ line) / size**2, margin, 1 - margin)
        out.append((c - a - f[:, None] * line) / 0.8)
        out.append(cp.cross(M[:, :, 1], cp.broadcast_to(-line / size, K.shape)) / np.sin(24 * DEG))
        if self.trigger is not None:
            j = self.world(P[:, 1:2], K, M, k)[:, 0]
            out.append(((j - g(self.trigger)) @ (line / size))[:, None] / 0.9)

        if self.back is not None:
            out.append(cp.maximum(0.4 - M[:, :, 2] @ g(self.back), 0)[:, None] / 0.12)

        # bones keep clear of each other: thumb and fingertips, fingertips and palm
        ends = cp.concatenate([P[:, [3, 6, 9, 12, 15]] + 1.25 * self.tips(R)], 1)
        thumb = cp.stack([P[:, 13], P[:, 14], P[:, 15], ends[:, 4]], 1)
        T = cp.concatenate([thumb[:, :-1] + (thumb[:, 1:] - thumb[:, :-1]) * h for h in (0.35, 0.7, 1.0)], 1)
        low = -1.35 * cp.clip((1.4 - T[:, 2:, 1]) / 0.6, 0, 1) + 0.1  # under the palm, not in it nor behind it
        out.append(cp.maximum(T[:, 2:, 2] - low, 0) / 0.2)
        h = (skin[:, self.far] - K[:, None]) @ M
        out.append(cp.maximum(h[:, :, 2] - 0.4, 0) * cp.clip((2 - h[:, :, 1]) / 0.3, 0, 1) * self.press_in[self.far] / 0.05)
        for i in range(4):
            c = cp.stack([P[:, 1 + 3 * i], P[:, 2 + 3 * i], P[:, 3 + 3 * i], ends[:, i]], 1)
            F = cp.concatenate([c[:, :-1] + (c[:, 1:] - c[:, :-1]) * h for h in (0.35, 0.7, 1.0)], 1)
            gap = cp.linalg.norm(F[:, :, None] - T[:, None], axis=-1).reshape(n, -1).min(1)
            out.append(cp.maximum(1.0 - gap, 0)[:, None] / 0.15)
            low = -0.95 - ends[:, i, 2]
            near = cp.clip(3.4 - ends[:, i, 0], 0, 1)
            out.append((cp.maximum(-low, 0) * near)[:, None] / 0.15)

        # the forearm passes the stock
        h = cp.linspace(0.12, 0.9, 7, dtype="f4")
        length = float(np.linalg.norm(self.wrist - self.elbow))
        F = wrist[:, None] - arm[:, None] * (h * length)[None, :, None]
        out.append(cp.maximum(1.25 + 0.5 * h - self.solid(F), 0) / 0.5)
        if self.other is not None:  # and the left hand keeps off the right one
            p = skin[:, ::4]
            o = cp.asarray(self.other[::4], "f4")
            near = [cp.sqrt(((p[i : i + 512, :, None] - o) ** 2).sum(-1)).min(2) for i in range(0, n, 512)]
            gap = cp.concatenate(near)
            out.append(cp.maximum(0.5 - gap, 0) / 0.2)
        return cp.concatenate(out, 1)

    def tips(self, R):
        along = cp.asarray(self.hand.along[:, 2], "f4")
        return (R[:, [3, 6, 9, 12, 15]] @ along[None, :, :, None])[..., 0]

    # -- damped least squares --

    def solve(self, fn, x, steps, free=None):
        free = np.arange(x.shape[1]) if free is None else free
        n, m, eps = len(x), len(free), 0.01
        damp = cp.full(n, 1.0, "f8")
        nudge = cp.zeros((m, x.shape[1]), "f4")
        nudge[cp.arange(m), cp.asarray(free)] = eps
        r = fn(x, cp.arange(n))
        cost = (r * r).sum(1)
        for _ in range(steps):
            y = cp.repeat(x, m, 0) + cp.tile(nudge, (n, 1))
            J = cp.swapaxes((fn(y, cp.repeat(cp.arange(n), m)) - cp.repeat(r, m, 0)).reshape(n, m, -1), 1, 2) / eps
            A = (cp.swapaxes(J, 1, 2) @ J).astype("f8")
            b = (cp.swapaxes(J, 1, 2) @ r[:, :, None]).astype("f8")
            D = cp.einsum("nii->ni", A) + 1e-3
            step = cp.linalg.solve(A + cp.eye(m)[None] * (D * damp[:, None])[:, None], b)[:, :, 0]
            y = x.copy()
            y[:, cp.asarray(free)] -= cp.clip(step, -0.35, 0.35).astype("f4")
            s = fn(y, cp.arange(n))
            new = (s * s).sum(1)
            good = new < cost
            x, r = cp.where(good[:, None], y, x), cp.where(good[:, None], s, r)
            cost = cp.where(good, new, cost)
            damp = cp.clip(cp.where(good, damp * 0.35, damp * 3), 1e-4, 1e4)
        return x, cost

    def run(self):
        place, M0, q = self.starts()
        x = cp.asarray(np.c_[place, np.zeros((len(q), 3)), q], "f4")
        M0 = cp.asarray(M0, "f4")
        for soft, steps, keep in ((6.0, 14, 48), (2.5, 14, 20), (1.6, 30, 1)):
            x, cost = self.solve(lambda y, i: self.residuals(y, M0[i], soft), x, steps)
            best = cp.argsort(cost)[:keep]
            x, M0 = x[best], M0[best]
        # a thumb that found nothing to rest on looks once more, from all sides
        starts = np.array([self.thumb / DEG + [a, b, c, 0, 0] for a in (-25, 0, 25) for b in (-20, 0, 20) for c in (-20, 0, 20)]) * DEG
        starts[:, 4] += starts[:, 3]
        y = cp.repeat(x, len(starts) + 1, 0)
        y[1:, 22:27] = cp.asarray(starts, "f4")
        y, cost = self.solve(lambda y, i: self.residuals(y, cp.repeat(M0, len(i), 0), 3.0), y, 25, np.arange(22, 27))
        self.x, self.M0 = y[cp.argmin(cost)][None], M0
        self.cost = float((self.residuals(self.x, M0, 1.6) ** 2).sum())
        return self

    def pull(self):
        """The index finger's angles with its pad on the trigger; the rest of the hand stays."""
        if self.trigger is None:
            if self.squeeze:
                return cp.asnumpy(self.x[0, 6:10]) + np.array([0, 6, 12, 18]) * DEG
            return None
        tip = cp.asarray((self.hand.part == 3) & (self.hand.pad > 0.6))
        mine = cp.asarray((self.hand.part <= 3) & (self.hand.part > 0))
        goal = cp.asarray(self.trigger, "f4")

        def fn(x, i):
            d, skin, *_ = self.residuals(x, self.M0[i], 1, True)
            p = skin[:, tip].mean(1)
            q = x[:, 6:10]
            bend = cp.concatenate([q[:, 1:2], q[:, 2:] - q[:, 1:-1]], 1)
            g = lambda v: cp.asarray(v, "f4")
            return cp.concatenate([
                (p - goal) / 0.25, cp.maximum(-d - 0.02, 0) * self.press_in * mine / 0.045,
                (bend - g(PRESS)) / (45 * DEG), (q[:, :1] - SPLAY[0]) / (8 * DEG),
                (cp.maximum(bend - g(HIGH), 0) + cp.maximum(g(LOW) - bend, 0)) / (1.5 * DEG),
            ], 1)

        starts = [np.r_[SPLAY[0], np.cumsum(np.array(s) * DEG)] for s in ((30, 40, 20), (10, 50, 30), (50, 30, 20), (20, 80, 40))]
        x = cp.repeat(self.x, len(starts), 0)
        x[:, 6:10] = cp.asarray(np.array(starts), "f4")
        M0, self.M0 = self.M0, cp.repeat(self.M0, len(starts), 0)
        x, cost = self.solve(fn, x, 40, np.arange(6, 10))
        self.M0 = M0
        self.pressed = x[cp.argmin(cost)][None]
        return cp.asnumpy(self.pressed[0, 6:10])

    # -- results --

    def result(self):
        d, skin, K, M = self.residuals(self.x, self.M0, 1, True)
        d, M = cp.asnumpy(d[0]), cp.asnumpy(M[0])
        wrist = cp.asnumpy(K[0]) - M @ self.hand.knuckle
        part, pad = self.hand.part, self.hand.pad
        gaps = [d[(part == i) & (pad > 0.45)].min() for i in range(16)]
        deep = [max(0, -d[part == i].min()) for i in range(16)]
        return dict(knuckles=cp.asnumpy(K[0]), M=M, wrist=wrist, q=cp.asnumpy(self.x[0, 6:]), gaps=np.array(gaps),
                    deep=np.array(deep), cost=self.cost, points=cp.asnumpy(skin[0]))


def grasp(name, right, left, cache=None):
    """Both hands on one weapon."""
    solid = Solid(name, cache)
    holds = [[p and tuple(SIZE * np.array(p)) for p in hold] for hold in HOLDS[name]]
    a = Search(right, solid.without(SIZE * np.array(GIVES[name])) if name in GIVES else solid, holds[0]).run()
    ra = a.result()
    ra["press"] = a.pull()
    # the gun moves in the fist until the handle fits, and the left arm's shoulder moves the other way
    shift = ra["wrist"] - right.wrist
    b = Search(left, solid, holds[1], shift, ra["points"]).run()
    return ra, b.result()


HEAD = """\
using System.Numerics;

namespace VortexArena.Engine.Simulation;

// Written by tools/playerforge/kit/grips.py from the v_*.md3 meshes and the Forge rig. Change HOLDS there, not this.
internal sealed partial class WeaponGrasp
{{
    // The thumb of the hand they were fitted to: its root from the middle of the knuckles, ahead, across and out of
    // the back of the hand, and the lengths of its first two bones.
    public static readonly Vector3 ThumbRoot = {root};
    public static readonly Vector2 ThumbLengths = {lengths};

    private static readonly Dictionary<string, WeaponGrasp> All = new()
    {{
"""


def vec(v, n):
    return "new(" + ", ".join(t if float(t) == int(float(t)) else t + "f" for t in (f"{round(x, n) + 0:g}" for x in v)) + ")"


def head(hands):
    root = np.mean([h.joint[4, 0] - h.knuckle for h in hands], 0)
    lengths = np.linalg.norm(np.diff(hands[0].joint[4], axis=0), axis=1)
    return HEAD.format(root=vec(root, 2), lengths=vec(lengths, 2))


def entry(name, right, left):
    """One weapon of the C# table."""
    def hand(r):
        angles = ", ".join(str(int(round(a))) for a in r["q"] / DEG)
        return f"new({vec(r['knuckles'] / SIZE, 2)}, {vec(r['M'][:, 0], 3)}, {vec(r['M'][:, 1], 3)},\n                [{angles}])"

    press = right["press"]
    press = "null" if press is None else "[" + ", ".join(str(int(round(a))) for a in press / DEG) + "]"
    return f'        ["v_{name}.md3"] = new(\n            {hand(right)},\n            {hand(left)},\n            {press}),\n'


def report(name, right, left):
    """What is left between glove and weapon, in units: palm and fingertips from it, and the deepest point in it."""
    for side, r in ("right", right), ("left", left):
        tips = " ".join(f"{g:5.2f}" for g in r["gaps"][3::3])
        print(f"{name:13s} {side:5s} cost {r['cost']:5.1f}  palm {r['gaps'][0]:5.2f}  tips {tips}  deep {r['deep'].max():.2f}", flush=True)


def main():
    folder = os.environ["TMPDIR"]
    rig, data = Rig().thumbs(), dict(np.load(f"{folder}/mann/male_fit.npz"))
    hands = Hand(rig, True, data), Hand(rig, False, data)
    names = sys.argv[1:] or list(HOLDS)
    table = head(hands)
    for name in names:
        pair = grasp(name, *hands, f"{folder}/grips{SIZE:g}")
        report(name, *pair)
        table += entry(name, *pair)
    if names == list(HOLDS):  # some weapons only: a trial
        TABLE.write_text(table + "    };\n}\n")


if __name__ == "__main__":
    main()
