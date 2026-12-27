"""Bare heads: ready-made pieces for a kit's helmet slot, cut from Blender Studio's CC0 sculpts.

headfit.py writes the <sex>_head.npz files that this module reads.

A Head holds the light cage of one sculpt and its full surface, eight by eight cells to a cage face. A kit bends it
into a person of its own (shape), says how the skin and hair are painted (look), and offers skin() and eye() as pieces
beside whatever it sculpts: caps, goggles, hair. oven.py bakes them from the full surface, texel for texel.

All painting happens in the coordinates of the sculpt before it was bent, so lips and brows stay on their places.
"""

import functools
import hashlib
import os
import sys
from pathlib import Path

import cupy as cp
import cv2
import numpy as np
from cupyx.scipy import ndimage as nd
from scipy.spatial import cKDTree

from rig import Rig

FOLDER = Path(os.environ.get("FORGE_FIT") or Path(os.environ["TMPDIR"]) / "mann")
FINE = 0.05
# middle of the eyeball, as the lids were sculpted round it (left side), and its radius
EYE = {"male": (1.298, -3.735, 34.391), "female": (1.346, -3.887, 34.482)}
BALL, IRIS, PUPIL = 0.5, 0.178, 0.064
# the sculpts have small eyes: lids and eyeball are enlarged together by OPEN, about the foremost place of the ball, and
# the corner at the nose is drawn out by NOSEWARD more (Head.widen)
OPEN, NOSEWARD = 1.19, 0.065
# front view (x, z): the border of the lips on the left side, from the bow over the corner to the middle below
LIPS = {
    "male": [(0, 31.98), (0.16, 32.06), (0.3, 32.09), (0.55, 31.98), (0.85, 31.8), (1.16, 31.62), (0.9, 31.42), (0.6, 31.26), (0.3, 31.18), (0, 31.17)],
    "female": [(0, 32.1), (0.14, 32.18), (0.27, 32.2), (0.5, 32.1), (0.78, 31.94), (1.03, 31.77), (0.8, 31.55), (0.52, 31.38), (0.26, 31.3), (0, 31.29)],
}
BROW = {
    "male": [(0.46, 34.98), (0.88, 35.05), (1.38, 35.14), (1.9, 35.14), (2.4, 34.94)],
    "female": [(0.55, 35.12), (0.9, 35.32), (1.4, 35.52), (1.85, 35.48), (2.3, 35.16)],
}


def smooth(x, a, b):
    t = np.clip((x - a) / (b - a), 0, 1)
    return t * t * (3 - 2 * t)


def noise(p, size, seed=0):
    """Smooth noise in -1..1 at points, features about size wide."""
    from suit import noise as fn

    q = cp.asarray(p, "f4") / size
    return cp.asnumpy(fn(q[:, 0] + 31.7, q[:, 1] + 11.3, q[:, 2] + 5.9, seed))


def bay(n=4):
    """Threshold pattern: the painter averages four by four samples, which gives back the coverage exactly."""
    m = np.array([[0]])
    while len(m) < n:
        m = np.block([[4 * m, 4 * m + 2], [4 * m + 3, 4 * m + 1]])
    return (m + 0.5) / m.size


def polyline(points, q):
    """Distance from points q to an open line, and how far along it (0..1) the nearest place is."""
    a, b = np.array(points[:-1], float), np.array(points[1:], float)
    long = np.linalg.norm(b - a, axis=1)
    start = np.r_[0, np.cumsum(long)]
    best, at = np.full(len(q), 1e9), np.zeros(len(q))
    for i in range(len(a)):
        d = b[i] - a[i]
        t = np.clip(((q - a[i]) @ d) / (d @ d), 0, 1)
        r = np.linalg.norm(q - a[i] - t[:, None] * d, axis=1)
        k = r < best
        best[k], at[k] = r[k], (start[i] + t[k] * long[i]) / start[-1]
    return best, at


def within(points, q):
    """Signed distance to a closed outline in the plane, negative inside."""
    ring = np.array(points + points[:1], float)
    d, _ = polyline(ring, q)
    inside = np.zeros(len(q), bool)
    for (x0, y0), (x1, y1) in zip(ring[:-1], ring[1:]):
        hit = (y0 > q[:, 1]) != (y1 > q[:, 1])
        with np.errstate(divide="ignore", invalid="ignore"):
            inside ^= hit & (q[:, 0] < (x1 - x0) * (q[:, 1] - y0) / (y1 - y0) + x0)
    return np.where(inside, -d, d)


def round_(p):
    """Compass angle round the skull, 0 in front to 180 at the back, the same on both sides."""
    return np.degrees(np.arctan2(np.abs(p[:, 0]), -(p[:, 1] + 0.4)))


class Grow(tuple):
    """A push for bend that stretches what lies round the place, by a factor along each axis."""

    def __new__(cls, x=1.0, y=1.0, z=1.0):
        return super().__new__(cls, (x, y, z))


def bend(*moves, lids=(0, 0), jaw=1.0, long=1.0, broken=0.0, tilt=0.0, mouth=0.0, skew=0.0, angle=0.12, apart=0.0, nose=0.0, sex="male"):
    """A shape for Head: moves = (place, size, push), each a soft swelling on both sides of the face, in units;
    a push may be a number for the way out from the skull, or a Grow; a fourth entry 1 or -1 keeps it to the wearer's
    left or right side. lids = degrees the upper and the lower lid close.
    jaw and long stretch the lower face sideways and downwards. People differ by a quarter of a unit and more
    in every one of these; less than a tenth is not seen. broken = how far a nose was once knocked to the left.
    tilt = degrees the outer corners of the eyes lie higher; mouth = how far its corners turn up, skew = how much
    further on the left; angle = how far the corner of the jaw stands out over the neck; apart = how much further out
    each eye lies; nose = how much longer the nose is."""
    eye = np.array((apart, 0.0, 0.0))

    def shape(p):
        out = p.copy()
        left = np.where(p[:, 0] < 0, -1.0, 1.0)
        q = np.c_[np.abs(p[:, 0]), p[:, 1:]]
        # the eyes keep their places between the lids
        calm = smooth(np.linalg.norm(q - np.array(EYE[sex]), axis=1), 0.55, 1.15)[:, None]
        for place, size, push, *side in moves:
            k = np.exp(-(((q - np.array(place, float)) / np.array(size, float)) ** 2).sum(1))[:, None]
            if side:
                k = k * smooth(p[:, :1] * side[0], -0.25, 0.25)
            if isinstance(push, Grow):
                d = (q - np.array(place, float)) * (np.array(push) - 1) * calm
            elif np.isscalar(push):
                d = q - np.array((0, 0.3, 34.2))
                d = d / np.linalg.norm(d, axis=1, keepdims=True) * push
            else:
                d = np.tile(np.array(push, float), (len(q), 1))
            # nothing crosses the middle
            d[:, 0] *= smooth(q[:, 0], 0, 0.35) if place[0] < 0.4 and not isinstance(push, Grow) else 1
            out += d * k * np.c_[left, np.ones((len(q), 2))]
        if nose:
            k = np.exp(-(((q - (0, -5.1, 33.1)) / (0.85, 1.0, 0.75)) ** 2).sum(1)) * smooth(q[:, 2], 32.0, 32.6)
            out[:, 2] -= nose * k
        # the lower face, dying out on the neck under the collar
        z = q[:, 2]
        low = smooth(z, 33.4, 31.4) * smooth(z, 28.6, 30.2)
        out[:, 0] *= 1 + (jaw - 1) * low
        # the jaw has a corner below the ear, and the neck goes in under it
        for place, size, much in (((2.35, -1.35, 31.45), (0.55, 0.95, 0.55), (angle, -0.3 * angle, -0.5 * angle)), ((2.0, -1.5, 30.15), (0.8, 1.3, 0.42), (-1.1 * angle, 0.9 * angle, 0.9 * angle))):
            k = np.exp(-(((q - np.array(place)) / np.array(size)) ** 2).sum(1))[:, None]
            out += np.array(much) * k * np.c_[left, np.ones((len(q), 2))]
        out[:, 2] -= (long - 1) * np.clip(33.2 - z, 0, 3.2) * smooth(z, 33.6, 32.6) * smooth(z, 28.2, 29.9) * smooth(q[:, 1], 2.0, -1.0)
        if broken:
            out[:, 0] += broken * np.exp(-((p[:, 0] / 0.7) ** 2 + ((p[:, 1] + 5.2) / 0.7) ** 2 + ((z - 33.45) / 0.5) ** 2))
            out[:, 0] -= broken * 0.5 * np.exp(-((p[:, 0] / 0.5) ** 2 + ((p[:, 1] + 5.0) / 0.7) ** 2 + ((z - 34.2) / 0.35) ** 2))
        if any(lids):
            at = np.array(EYE[sex])
            d = np.c_[np.abs(out[:, 0]), out[:, 1:]] - at
            far = np.linalg.norm(d, axis=1)
            k = smooth(far, 0.85, 0.56) * (d[:, 1] < 0.1)
            up = smooth(d[:, 2], -0.02, 0.16)
            # full in the middle of the opening, nothing at its corners
            k = k * np.clip(1 - (d[:, 0] / 0.5) ** 2, 0, 1)
            a = np.radians(k * (lids[0] * up - lids[1] * (1 - up)))
            y, z = d[:, 1] * np.cos(a) - d[:, 2] * np.sin(a) * 1.0, d[:, 1] * np.sin(a) + d[:, 2] * np.cos(a)
            out[:, 1], out[:, 2] = y + at[1], z + at[2]
        at = np.array(EYE[sex])
        # the lids meet further forward than they were sculpted, or the eyeball turns away in front of an open corner
        x, a = np.abs(p[:, 0]), np.radians(78)
        corner = at + 0.55 * np.array((np.sin(a), -np.cos(a), -0.10))
        k = np.exp(-(((np.c_[x, p[:, 1:]] - corner) / (0.17, 0.22, 0.17)) ** 2).sum(1))
        out[:, 1] -= 0.13 * k
        out[:, 0] -= left * 0.03 * k
        if tilt:
            d = np.c_[x, p[:, 1:]] - at
            out[:, 2] += np.tan(np.radians(tilt)) * d[:, 0] * np.exp(-((d / (1.1, 1.1, 0.75)) ** 2).sum(1))
        # no mouth closes in a straight line: it dips in the middle, rises beside it and ends in a corner of its own
        line = 31.62 if sex == "male" else 31.77
        k = np.exp(-(((p[:, 2] - line) / 0.42) ** 2)) * smooth(p[:, 1], -3.0, -3.6)
        end = mouth + skew * np.sign(p[:, 0])
        out[:, 2] += k * (-0.035 * np.exp(-((x / 0.24) ** 2)) + 0.030 * np.exp(-(((x - 0.45) / 0.26) ** 2)) + end * smooth(x, 0.45, 1.15) * smooth(x, 2.0, 1.2))
        out += smooth(np.linalg.norm(q - at, axis=1), 1.5, 0.75)[:, None] * eye * np.c_[left, np.ones((len(q), 2))]
        return out

    shape.eye = eye
    return shape


class Head:
    def __init__(self, sex, shape=None, look=None, cut=None, folder=None):
        z = np.load(Path(folder or FOLDER) / f"{sex}_head.npz")
        self.sex, self.look = sex, look or {}
        self.p0 = z["v"].astype(float)
        self.grid, self.uv, self.part = z["grid"].astype(int), z["uv"].astype(float), z["part"].astype(int)
        self.kind, self.ring = z["kind"], z["ring"]
        self._mend()
        self.p = shape(self._shut(self.p0.copy())) if shape else self.p0
        if "open" in self.look:
            self._open(*self.look["open"])
        if self.look.get("bulk") or self.look.get("folds"):
            self.p = self.p + self._normals() * self._bulk()[:, None]
        self.eye_at = np.array(EYE[sex]) + (shape.eye if shape else 0)
        if shape:
            self._ease()
        self.tight = self.p  # the lids as they fit a ball of the size BALL
        self.p = self.widen(self.p)
        # the neck ends under the collar, not far below the edge of the gaiter
        c = self.p0[self.grid[:, 40]]
        a = np.radians(np.minimum(round_(c), 180))
        rim = 29.2 + 0.95 * np.sin(np.minimum(a, np.pi / 2)) ** 2 + 0.8 * np.maximum(-np.cos(a), 0)
        self.used = (c[:, 2] > np.maximum((cut or 28.3) + 0.12 * (c[:, 1] + 2), rim - 0.5)) & ((np.abs(c[:, 0]) < 2.75) | (c[:, 2] > 30.3))
        self.n = self._normals()
        self.pieces()

    # ---- shapes ----

    def widen(self, p):
        """Places round the eyes as they lie once the eyes have been enlarged; on either side of the face."""
        left = np.where(p[:, :1] < 0, -1.0, 1.0)
        d = np.c_[np.abs(p[:, 0]), p[:, 1:]] - self.eye_at
        far = np.linalg.norm(d, axis=1)
        move = (OPEN - 1) * (d + np.array((0, BALL, 0))) * smooth(far, 1.45, 0.72)[:, None]
        move[:, 0] -= NOSEWARD * smooth(-d[:, 0], 0.12, 0.44) * smooth(far, 1.15, 0.62)
        return p + move * np.c_[left, np.ones((len(p), 2))]

    def _mend(self):
        """Three places at each ear were triangles in the sculpt and got lost, which leaves holes one can look through.
        Each is closed by a face whose last side is a single point."""
        corners = [0, 8, 80, 72]
        ears = np.nonzero(self.kind == "ear")[0]
        tri = self.grid[ears][:, self.cells(ears)[1]].reshape(-1, 3)
        side = np.r_[tri[:, :2], tri[:, 1:], tri[:, [2, 0]]]
        _, k, many = np.unique(np.sort(side, 1), axis=0, return_inverse=True, return_counts=True)
        rim = {int(b): int(a) for a, b in side[many[k.ravel()] == 1]}  # the other way round, as the new face needs it
        ends = {int(v): (int(self.part[f]), self.uv[f][j]) for f in ears for j, v in enumerate(self.grid[f][corners])}
        done = set()
        for start in ends:
            loop = [start]
            while (q := rim.get(loop[-1])) is not None and q != start and len(loop) < 25:
                loop.append(q)
            if q != start or len(loop) != 24 or start in done or not all(v in ends for v in loop[::8]):
                continue
            done.update(loop)
            a, b, c = loop[:9], loop[8:17], (loop[16:] + loop[:1])[::-1]
            p, t, s = self.p0, np.linspace(0, 1, 9)[:, None], np.linspace(0, 1, 9)[None, :, None]
            q = p[c][:, None] * (1 - s) + p[b][:, None] * s + (1 - t)[:, None] * (p[a] - p[a[0]] * (1 - s[0]) - p[a[8]] * s[0])[None]
            g = np.arange(81).reshape(9, 9) + len(p)
            g[0], g[:, 0], g[:, 8], g[8] = a, c, b, b[8]
            inside = np.unique(g[g >= len(p)])
            self.p0 = np.r_[p, q.reshape(-1, 3)[inside - len(p)]]
            g[g >= len(p)] = np.searchsorted(inside, g[g >= len(p)]) + len(p)
            part, uv = ends[loop[0]][0], [ends[v][1] for v in (loop[0], loop[8], loop[16], loop[16])]
            for name, new in (("grid", g.ravel()), ("uv", uv), ("part", part), ("kind", "ear"), ("ring", 0)):
                old = getattr(self, name)
                setattr(self, name, np.concatenate([old, np.array([new], old.dtype)]))

    def _shut(self, p):
        """The lips were sculpted a tenth of a unit apart, which shows as a black slit: let them meet halfway."""
        rim = np.intersect1d(self.grid[self.kind == "mouth"], self.grid[self.kind != "mouth"])
        x, z = np.abs(p[rim, 0]), p[rim, 2]
        at = np.linspace(0, x.max(), 24)
        near = [np.abs(x - a) < 0.05 for a in at]
        lo, hi = (np.array([f(z[k]) for k in near]) for f in (np.min, np.max))
        a, x = np.abs(p[:, 0]), p[:, 2]
        lo, hi = np.interp(a, at, lo), np.interp(a, at, hi)
        middle, half = (lo + hi) / 2, (hi - lo) / 2 + 0.004
        k = smooth(p[:, 1], -3.5, -4.0) * smooth(a, at[-1] + 0.12, at[-1] - 0.05)
        d = x - middle
        p[:, 2] -= k * np.sign(d) * half * smooth(np.abs(d) - half, 0.30, 0.0) * smooth(np.abs(d), 0.0, 0.8 * half.max())
        return p

    def _open(self, up, down, deep=1.1):
        """Part the lips by so much upwards and downwards, the most in the middle. The strip that closes the sculpt's mouth
        becomes a hollow behind them; gear.teeth goes in there."""
        p, inside = self.p0, np.unique(self.grid[self.kind == "mouth"])
        rim = np.intersect1d(inside, self.grid[self.kind != "mouth"])
        x, half = np.abs(p[:, 0]), np.abs(p[rim, 0]).max()
        at = np.linspace(0, half, 14)
        middle = np.interp(x, at, [p[rim[np.abs(x[rim] - a) < 0.07], 2].mean() for a in at])
        d = p[:, 2] - middle
        wide = np.clip(1 - (x / half) ** 2, 0, 1)
        front = smooth(p[:, 1], -3.0, -3.8)
        move = np.where(d > 0, up * smooth(d, 1.15, 0.30), -down * smooth(-d, 1.6, 0.35)) * wide * front
        self.p[:, 2] += move
        # it is two sheets, one behind either lip, with a free edge at the back: roll them out until those edges meet
        upper, lower = (rim[(d[rim] > 0) == u] for u in (True, False))
        f, c, _ = self.cells(self.kind == "mouth")
        tri = self.grid[f][:, c].reshape(-1, 3)
        (a, b), many = (lambda q: (q[0].T, q[1]))(np.unique(np.sort(np.r_[tri[:, :2], tri[:, 1:], tri[:, ::2]], 1), axis=0, return_counts=True))
        free = np.setdiff1d(np.r_[a[many == 1], b[many == 1]], rim)
        long, far = np.linalg.norm(p[a] - p[b], axis=1), []
        for start in (upper, lower, free):
            e = np.full(len(p), 9.0)
            e[start] = 0
            while True:
                was = e[inside].sum()
                np.minimum.at(e, a, e[b] + long)
                np.minimum.at(e, b, e[a] + long)
                if e[inside].sum() > was - 1e-6:
                    break
            far.append(e[inside])
        near = np.minimum(far[0], far[1])
        t = 0.5 * near / np.maximum(near + far[2], 1e-6)
        t = np.where(far[0] < far[1], t, 1 - t)
        ends = []
        for k in (upper, lower):
            k = k[np.argsort(x[k])]
            ends.append([np.interp(x[inside], x[k], self.p[k, m]) for m in (1, 2)])
        (y0, z0), (y1, z1) = ends
        new = np.c_[self.p[inside, 0], y0 + (y1 - y0) * t + deep * np.sin(np.pi * t) * np.sqrt(wide[inside]), (z0 + z1) / 2 + np.cos(np.pi * t) * (z0 - z1) / 2]
        k = ~np.isin(inside, rim)
        self.p[inside[k]] = new[k]

    def _ease(self, turns=40):
        """The fold over the lid was sculpted as a sharp crease that ends in a pit beside the outer corner: iron both out."""
        at = np.array(EYE[self.sex])
        d = np.c_[np.abs(self.p0[:, 0]), self.p0[:, 1:]] - at
        e = np.linalg.norm(d, axis=1)
        beside = np.exp(-(((d - (0.72, 0.05, -0.02)) / (0.17, 0.30, 0.20)) ** 2).sum(1)) * smooth(d[:, 0], 0.50, 0.60)
        fold = (0.35 + 0.65 * smooth(d[:, 0], 0.05, 0.50)) * smooth(d[:, 2], 0.08, 0.20) * smooth(e, 0.615, 0.68) * smooth(e, 1.05, 0.80) * (d[:, 1] < 0.1)
        w = np.clip(np.maximum(1.3 * beside * smooth(e, 0.60, 0.66), 0.6 * fold), 0, 1)
        near = np.nonzero(e < 1.6)[0]
        w[e > 1.4] = 0
        f, t, _ = self.cells(np.isin(self.grid, near).any(1))
        tri = self.grid[f][:, t].reshape(-1, 3)
        a, b = np.unique(np.sort(np.r_[tri[:, :2], tri[:, 1:], tri[:, ::2]], 1), axis=0).T
        many = np.bincount(np.r_[a, b], minlength=len(w))[:, None]
        for _ in range(turns):
            s = np.stack([np.bincount(np.r_[a, b], np.r_[self.p[b, k], self.p[a, k]], len(w)) for k in range(3)], 1) / np.maximum(many, 1)
            k = w > 0
            self.p[k] += (s[k] - self.p[k]) * w[k, None]

    def _bulk(self):
        """How far the skin stands out: a beard's body, and folds as (points of (x, z), width, depth); a
        fourth entry 1 or -1 keeps a fold to the wearer's left or right."""
        p, out = self.p0, np.zeros(len(self.p0))
        if b := self.look.get("bulk"):
            d = beardline(p, self.sex) + 0.10 * noise(p, 0.5, 16)
            out += b * smooth(d, 0.0, 0.8) * (1 + 0.35 * noise(p * (1, 1, 0.5), 0.45, 91))
        q = np.stack([np.abs(p[:, 0]), p[:, 2]], 1) + 0.03 * np.stack([noise(p, 0.5, 92), noise(p, 0.45, 93)], 1)
        for points, wide, deep, *side in self.look.get("folds", ()):
            d, t = polyline(points, q)
            deep = deep * smooth(p[:, 0] * side[0], -0.1, 0.1) if side else deep
            ends = np.clip(np.minimum(t + (0.4 if points[0][0] < 0.02 else 0), 1 - t) / 0.35, 0, 1) ** 1.3 * (p[:, 1] < -1.0)
            # a crease with the skin swelling beside it
            out -= deep * ends * (np.exp(-((d / wide) ** 2)) - 0.45 * np.exp(-(((d - 1.9 * wide) / (1.1 * wide)) ** 2)))
        return out

    def cells(self, keep=None, step=1):
        """Triangles of the full surface over (face, corner number in its nine by nine grid)."""
        k = np.arange(0, 9, step)
        n = len(k)
        a = (k[:, None] * 9 + k[None]).astype(int)
        q = np.stack([a[:-1, :-1], a[:-1, 1:], a[1:, 1:], a[1:, :-1]], -1).reshape(-1, 4)
        t = np.r_[q[:, [0, 1, 2]], q[:, [0, 2, 3]]]
        f = np.nonzero(self.used if keep is None else keep)[0]
        return f, t, n

    def _normals(self):
        q = self.p[self.grid]
        f, t, _ = self.cells(np.ones(len(self.grid), bool))
        tri = self.grid[:, t].reshape(-1, 3)
        a = self.p[tri]
        c = np.cross(a[:, 1] - a[:, 0], a[:, 2] - a[:, 0])
        n = np.stack([np.bincount(tri.ravel(), np.repeat(c[:, k], 3), len(self.p)) for k in range(3)], 1)
        n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
        assert (n * (self.p - self.p.mean(0))).sum(1).mean() > 0
        return n

    def corner(self):
        """Weights of a face's four corners at each of its 81 places."""
        i = np.arange(81)
        x, y = (i % 9) / 8, (i // 9) / 8
        return np.stack([(1 - x) * (1 - y), x * (1 - y), x * y, (1 - x) * y], 1)

    @functools.lru_cache
    def pieces(self):
        """The number of the connected texture island every face lies on; faces that are cut away have none."""
        from oven import groups

        f = np.nonzero(self.used)[0]
        key = np.unique(np.c_[self.grid[f][:, [0, 8, 80, 72]].ravel(), np.repeat(self.part[f], 4)], axis=0, return_inverse=True)[1].reshape(-1, 4)
        g = groups(key.max() + 1, np.repeat(key[:, 0], 3), key[:, 1:].ravel())[key[:, 0]]
        few = np.bincount(g)[g] < 12
        out = np.full(len(self.grid), -1)
        out[f] = np.where(few, -1, g)
        self.used = out >= 0
        return out

    @functools.lru_cache
    def distance(self):
        """The head as a distance grid: (grid, lo, h), eyeballs included. Takes a minute, so it is kept on disk."""
        h = 0.06
        ids = np.unique(self.grid[self.used])
        store = Path(os.environ["TMPDIR"]) / "oven" / "heads" / (hashlib.md5(self.p[ids].tobytes()).hexdigest()[:12] + ".npz")
        if store.exists():
            z = np.load(store)
            return cp.asarray(z["a"]), z["lo"], h
        lo, hi = self.p[ids].min(0) - 0.6, self.p[ids].max(0) + 0.6
        shape = (np.ceil((hi - lo) / h / 4).astype(int) + 1) * 4 + 1
        ax = [np.arange(n) * h + l for n, l in zip(shape, lo)]
        g = np.stack(np.meshgrid(*ax, indexing="ij"), -1)
        tree = cKDTree(self.p[ids])

        def far(q):
            d, i = tree.query(q, 3, workers=-1)
            w = 1 / (d + 0.01)
            n = (self.n[ids][i] * w[:, :, None]).sum(1)
            return np.where(np.einsum("ij,ij->i", q - self.p[ids][i[:, 0]], n) < 0, -d[:, 0], d[:, 0])

        # every fourth place first, then all of them near the skin
        rough = g[::4, ::4, ::4]
        a = cp.asarray(far(rough.reshape(-1, 3)).reshape(rough.shape[:3]), "f4")
        at = cp.stack(cp.meshgrid(*[cp.arange(n, dtype="f4") / 4 for n in shape], indexing="ij"))
        a = cp.asnumpy(nd.map_coordinates(a, at, order=1)).ravel().astype(float)
        del at
        g = g.reshape(-1, 3)
        k = np.abs(a) < 0.45
        a[k] = far(g[k])
        for m in (1, -1):
            a = np.minimum(a, np.linalg.norm(g - (self.eye_at + (0, (OPEN - 1) * BALL, 0)) * (m, 1, 1), axis=1) - OPEN * BALL)
        a = np.clip(a, -1.5, 2.0).reshape(shape).astype("f4")
        store.parent.mkdir(parents=True, exist_ok=True)
        np.savez(store, a=a, lo=lo)
        return cp.asarray(a), lo, h

    def skin(self, name="helmet_skin", density=1.0, faces=10500):
        return Skin(self, name, density, faces)

    def eye(self, name="helmet_eye", density=2.4):
        return Eye(self, name, density)

    def lash(self, name="helmet_lash", density=1.6, long=None):
        return lashes(self, name, density, long or (0.11 if self.sex == "male" else 0.18))


@functools.lru_cache
def _body(sex):
    from body import Body

    b, rig = Body(sex), Rig()
    k = b.data["v2"][:, 2] > 24
    return rig, (cKDTree(b.data["v2"][k]), b.data["w2"][k].astype(float))


def weights(sex, v):
    """The skin follows the bones as the garment's collar does; the skull above the jaw is stiff."""
    rig, (tree, w) = _body(sex)
    d, i = tree.query(v, 6)
    f = 1 / (d + 0.03) ** 2
    w = (w[i] * f[:, :, None]).sum(1) / f.sum(1, keepdims=True)
    stiff = smooth(v[:, 2] - np.interp(v[:, 1], [-4, -1, 1.5, 3], [29.6, 30.6, 31.2, 31.4]), 0, 1.1)[:, None]
    only = np.zeros(w.shape[1])
    only[rig.index["head"]] = 1
    return w * (1 - stiff) + only * stiff


class Ready:
    """What oven.py needs of a piece that is not sculpted from voxels: its own mesh, distance grid and bake."""

    ready = True
    layers = ()

    def merged(self, base=False):
        return self.solid[0]

    lo = property(lambda s: s.solid[1])
    h = property(lambda s: s.solid[2])
    hi = property(lambda s: s.solid[1] + (np.array(s.solid[0].shape) - 1) * s.solid[2])
    shape = property(lambda s: s.solid[0].shape)

    def lost(self):
        return []

    def region(self, p, size):
        """Texel, low-polygon frame and island coordinates in units for every texel of the piece."""
        import oven

        corner = np.maximum(np.floor(p.uv.min(0) * size).astype(int) - 12, 0)
        far = np.minimum(np.ceil(p.uv.max(0) * size).astype(int) + 12, size)
        m = int((far - corner).max())
        tri, bary = np.full((m, m), -1, np.int64), np.zeros((m, m, 3))
        oven.raster((p.uv * size - corner) / m, p.f, m, tri, bary)
        return corner, m, tri, bary

    @staticmethod
    def frame(p, f, b):
        N, T = ((a[f] * b).sum(1) for a in (p.n, p.t[:, :3]))
        B = ((np.cross(p.n, p.t[:, :3]) * p.t[:, 3:])[f] * b).sum(1)
        return [a / np.maximum(np.linalg.norm(a, axis=1, keepdims=True), 1e-9) for a in (T, B, N)]


class Skin(Ready):
    def __init__(self, head, name, density, faces):
        self.head, self.name, self.density, self.faces = head, name, density, faces
        self.weights = ["skin", head.sex]
        self.solid = head.distance()

    def surface(self, base=False, step=1, soften=0):
        h = self.head
        f, t, _ = h.cells(step=2)
        tri = h.grid[f][:, t].reshape(-1, 3)
        tri = tri[(tri != tri[:, [1, 2, 0]]).all(1)]
        k, tri = np.unique(tri, return_inverse=True)
        return h.p[k], tri.reshape(-1, 3), h.n[k], None

    def material(self, p):
        return np.full(len(p), "skin", object)

    def mesh(self, p):
        """Vertices split at texture seams; the finest level keeps the triangles where the face needs them."""
        import oven
        from meshoptimizer import simplifier as mo

        h = self.head
        f, t, _ = h.cells(step=4)
        uv = np.einsum("kc,fcd->fkd", h.corner(), h.uv)
        places = np.unique(t)
        comp = h.pieces()
        ids = np.stack([h.grid[f][:, places].ravel(), np.repeat(comp[f], len(places))], 1)
        U = uv[f][:, places].reshape(-1, 2)
        _, first, inv = np.unique(ids, axis=0, return_index=True, return_inverse=True)
        inv = inv.reshape(len(f), len(places))
        tri = inv[:, np.searchsorted(places, t)].reshape(-1, 3)
        tri = tri[(tri != tri[:, [1, 2, 0]]).all(1)]
        p.v, p.uv = h.p[ids[first, 0]], U[first]
        # fan out from the surface as it was sculpted: the baked normals only add what the light mesh lacks
        p.n = h.n[ids[first, 0]]
        a = np.ascontiguousarray(np.c_[p.n, p.uv * 0.2], "f4")
        idx = np.ascontiguousarray(tri.ravel(), "u4")
        out = np.zeros_like(idx)
        # seen through a lens over each eye and the mouth, errors there count double
        v = p.v.copy()
        for at, size, much in ((h.eye_at, 0.8, 1.3), (h.eye_at * (-1, 1, 1), 0.8, 1.3), ((0, -4.7, 31.7), (1.35, 1.0, 0.42), 2.2)):
            d = p.v - np.array(at)
            v += d * much * np.exp(-((d / np.array(size)) ** 2).sum(1))[:, None]
        k = mo.simplify_with_attributes(out, idx, np.ascontiguousarray(v, "f4"), a, np.array([0.05, 0.05, 0.05, 0.02, 0.02], "f4"),
                                        target_index_count=self.faces * 3, target_error=0.05, options=4)
        tri = out[:k].reshape(-1, 3).astype(int)
        keep, tri = np.unique(tri, return_inverse=True)
        p.f = tri.reshape(-1, 3)
        p.v, p.uv, p.n = p.v[keep], p.uv[keep], p.n[keep]
        p.t = oven.tangents(p.v, p.f, p.uv, p.n)
        self.own, self.comp = p.uv.copy(), ids[first, 1][keep]

    def bake(self, p, whole, size, maps):
        import oven

        h = self.head
        corner, m, tri, bary = self.region(p, size)
        # the full surface goes through the same moves as the light mesh's islands
        f, t, _ = h.cells()
        comp = h.pieces()[f]
        moved = np.einsum("kc,fcd->fkd", h.corner(), h.uv[f])
        for i in np.unique(self.comp):
            k = self.comp == i
            A = np.linalg.lstsq(np.c_[self.own[k], np.ones(k.sum())], p.uv[k], rcond=None)[0]
            moved[comp == i] = moved[comp == i] @ A[:2] + A[2]
            scale = float(np.sqrt(abs(np.linalg.det(A[:2])))) * size
        n = len(f)
        dense = (np.arange(n)[:, None, None] * 81 + t[None]).reshape(-1, 3)
        full, fb = np.full((m, m), -1, np.int64), np.zeros((m, m, 3))
        oven.raster(((moved * size - corner) / m).reshape(-1, 2), dense, m, full, fb)
        full[tri < 0] = -1
        y, x = np.nonzero(full >= 0)
        b = fb[y, x][:, :, None]
        ids = h.grid[f].ravel()[dense[full[y, x]]]
        P, N, P0 = ((a[ids] * b).sum(1) for a in (h.p, h.n, h.p0))
        N /= np.linalg.norm(N, axis=1, keepdims=True)
        low = tri[y, x]
        T, B, L = self.frame(p, p.f[low], bary[y, x][:, :, None])
        ring = h.ring[f][full[y, x] // len(t)]
        kind = h.kind[f][full[y, x] // len(t)]
        ear, inner = kind == "ear", kind == "mouth"
        art = Canvas(h, m, y, x, P0, ear, ring, scale, moved.reshape(n, 81, 2) * size - corner, f, comp[full[y, x] // len(t)], P)
        paint = h.look.get("paint", person)
        paint(art, h.look)
        ao = oven.openness(P, N, whole, self.solid, 64)
        # relief drawn in texture space
        H = cv2.GaussianBlur(art.relief, (0, 0), 0.7)
        gx, gy = (cv2.Sobel(H, cv2.CV_32F, a, 1 - a, ksize=3) / 8 * scale for a in (1, 0))
        M = np.stack([T, B, L], 2)
        c = np.linalg.solve(M, N[:, :, None])[:, :, 0]
        c[:, 0] -= gx[y, x]
        c[:, 1] -= gy[y, x]
        c[:, 2] = np.maximum(c[:, 2], 0.12)
        c /= np.linalg.norm(c, axis=1, keepdims=True)
        # the fold over the lid is finer than the distance grid: it would come out as black pits
        near = np.linalg.norm(np.c_[np.abs(P0[:, 0]), P0[:, 1:]] - EYE[h.sex], axis=1)
        ao = np.maximum(ao, 0.62 * smooth(near, 1.0, 0.75))
        ao = np.maximum(ao, 0.42 * ear)
        # beside the nose and in the cheeks the light goes round: half as deep, or it looks like dirt
        soft = np.clip(1.2 * spot(P0, (0.95, -4.5, 33.3), (0.55, 0.9, 0.9)) + spot(P0, (1.9, -3.6, 32.8), (1.1, 1.3, 1.1)), 0, 1)
        dim, ao = ao, 1 - (1 - ao) * (1 - 0.5 * soft)
        ao = np.maximum(ao, 0.45 * np.clip(art.hair[y, x], 0, 1))  # and light gets about between hairs
        # light that comes back out of skin is red, so no fold is black
        warm = np.clip(1 - dim, 0, 1)[:, None] * (np.array((0.03, 0.10, 0.12)) + soft[:, None] * np.array((-0.03, 0.09, 0.12)))
        tint = art.tint[y, x] * (1 - warm)
        # nostrils and the inside of the mouth: dark red brown, and nothing shines in there
        sex = h.sex == "male"
        deep = np.exp(-(((np.abs(P0[:, 0]) - 0.45) / 0.34) ** 2 + ((P0[:, 1] + (4.75 if sex else 4.9)) / 0.5) ** 2 + ((P0[:, 2] - (33.0 if sex else 33.15)) / 0.34) ** 2))
        hole = smooth(dim, 0.56, 0.32) * smooth(deep, 0.30, 0.65)
        tint = tint * (1 - hole[:, None]) + np.array((0.045, 0.027, 0.023)) * hole[:, None]
        line = 31.62 if sex else 31.77
        gap = np.exp(-(((P0[:, 2] - line) / 0.10) ** 2)) * (P0[:, 1] < -3.4) * (np.abs(P0[:, 0]) < 1.25)
        lips = np.maximum(smooth(dim, 0.52, 0.25) * gap, inner)
        tint = tint * (1 - lips[:, None]) + np.array((0.085, 0.043, 0.038)) * lips[:, None]
        tint *= 1 - (0.12 * smooth(dim, 0.42, 0.15) * (P0[:, 2] < 33.6) * ~ear * (1 - np.maximum(hole, lips)))[:, None]
        ao = ao * (1 - 0.9 * np.maximum(hole, lips))
        Y, X = y + corner[1], x + corner[0]
        maps["normal"][Y, X] = c[:, :2]
        maps["ao"][Y, X] = ao * art.shade[y, x]
        maps["edge"][Y, X] = art.sheen[y, x]
        maps["bulge"][Y, X] = art.thin[y, x]
        maps["tint"][Y, X] = tint
        maps["slot"][Y, X] = oven.SLOTS.index("skin")
        maps["strand"][Y, X] = np.stack([art.hair[y, x], art.tone[y, x]], 1)
        maps["mask"][Y, X] = True
        return len(y)


class Canvas:
    """One texel sheet being painted: per texel its place on the sculpt, and pictures for tint, hair and relief."""

    def __init__(self, head, m, y, x, p, ear, ring, scale, places, faces, island, now=None):
        self.head, self.sex, self.m, self.y, self.x, self.p, self.ear, self.ring, self.scale = head, head.sex, m, y, x, p, ear, ring, scale
        self.now = p if now is None else now  # p is the place on the sculpt, this one the place on this head
        self.places, self.faces = places, faces  # texel position of each of a face's 81 places
        self.tint = np.ones((m, m, 3), "f4")
        self.hair, self.relief = np.zeros((m, m), "f4"), np.zeros((m, m), "f4")
        self.shade, self.bald = np.ones((m, m), "f4"), np.ones((m, m), "f4")  # bald: 0 where no hair grows
        # sheen: +1 dull .. -1 oily; thin: how much light comes through from behind
        self.sheen, self.thin = np.zeros((m, m), "f4"), np.zeros((m, m), "f4")
        self.tone = np.ones((m, m), "f4")  # lightness of the hair where there is any
        self.rng = np.random.default_rng(7)
        # one entry per cell of the full surface, for scattering hairs
        k = np.arange(64)
        self.cell = (k // 8) * 9 + k % 8
        g = head.grid[faces]
        a, b, d = (head.p0[g[:, self.cell + o]].reshape(-1, 3) for o in (0, 1, 9))
        self.at, self.du, self.dv = a + (b - a) / 2 + (d - a) / 2, b - a, d - a
        self.area = np.linalg.norm(np.cross(self.du, self.dv), axis=1)
        q = places
        self.px = q[:, self.cell].reshape(-1, 2)
        self.pu = (q[:, self.cell + 1] - q[:, self.cell]).reshape(-1, 2)
        self.pv = (q[:, self.cell + 9] - q[:, self.cell]).reshape(-1, 2)
        self.flesh = ((head.ring[faces] == 0) & (head.kind[faces] != "ear")).repeat(64)
        # the texture islands: which one a texel and a cell belong to, and where the cells of each are
        self.island = np.full((m, m), -1)
        self.island[y, x] = island
        self.home = head.pieces()[faces].repeat(64)
        self.ground = {i: (k, cKDTree(self.at[k])) for i in np.unique(island) if len(k := np.nonzero(self.flesh & (self.home == i))[0])}
        # hair stops at the ears, but runs out softly over the skin just in front of them: the seam is a straight line
        seam = head.p0[np.intersect1d(head.grid[head.kind == "ear"], head.grid[head.kind == "head"])]
        self.beside = 1.0 - ear
        if ear.any():
            q = p[ear]
            self.beside[ear] = smooth(cKDTree(seam[seam[:, 1] < -0.9]).query(q)[0], 0.22, 0.0) * smooth(q[:, 2], 34.3, 33.7)

    def put(self, picture, values):
        picture[self.y, self.x] = values

    def wash(self, amount, colour):
        """Shift the skin towards a multiplier where amount (0..1) says so."""
        self.tint[self.y, self.x] *= 1 + np.asarray(amount, "f4")[:, None] * (np.asarray(colour, "f4") - 1)

    def sheet(self, c, d):
        """A step d in space, told in the sides of cell c: d = a du + b dv."""
        U, V = self.du[c], self.dv[c]
        uu, uv, vv, ud, vd = (np.einsum("ij,ij->i", a, b)[:, None] for a, b in ((U, U), (U, V), (V, V), (U, d), (V, d)))
        det = np.maximum(uu * vv - uv * uv, 1e-12)
        return (ud * vv - vd * uv) / det, (vd * uu - ud * uv) / det

    def strands(self, density, heading, length, width=1.0, dark=(0.75, 1.25), lift=0.02, bow=0.25, body=1.0, even=0.0):
        """Scatter hairs: density(p) per square unit, heading(p) a direction in space, length(p) in units.

        width is in texels of the double-size sheet, body how much of a texel one hair covers: real hairs are thinner
        than a texel. Each hair varies in lightness and stands out a little. even: for a close coat, where a place is any
        part of a hair and not always its root. A hair that crosses a seam goes on in the next texture island."""
        rng = self.rng
        count = rng.poisson(density(self.at) * self.area * self.flesh)
        k = np.repeat(np.arange(len(count)), count)
        rng.shuffle(k)
        s, t = rng.random((2, len(k), 1)) - 0.5
        p, U, V = self.at[k], self.du[k], self.dv[k]
        root = p + s * U + t * V
        d = heading(p)
        n = np.cross(U, V)
        n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
        d = d - n * (d * n).sum(1, keepdims=True)
        side = np.cross(n, d)
        d = d + side * rng.normal(0, 0.16, len(k))[:, None]
        d /= np.maximum(np.linalg.norm(d, axis=1, keepdims=True), 1e-9)
        most = length(p)
        long = most * rng.uniform(0.7, 1.2, len(k))
        lean, value = rng.normal(0, bow * 0.3, len(k)), rng.uniform(*dark, len(k))
        if even:
            root = root - d * (long * rng.random(len(k)))[:, None]
        cover, tone = np.zeros((self.m, self.m), "f4"), np.ones((self.m, self.m), "f4")
        w = max(int(round(width)), 1)
        for i, (cells, tree) in self.ground.items():
            far, near = tree.query(root)
            on = np.nonzero((self.home[k] == i) | (far < long + 0.05))[0]
            c = np.where(self.home[k[on]] == i, k[on], cells[near[on]])
            a, b = self.sheet(c, root[on] - self.at[c])
            q = self.px[c] + (a + 0.5) * self.pu[c] + (b + 0.5) * self.pv[c]
            a, b = self.sheet(c, d[on])
            go = (a * self.pu[c] + b * self.pv[c]) * long[on, None]
            bend = np.stack([-go[:, 1], go[:, 0]], 1) * lean[on, None]
            # where the sheet is stretched a hair would run on as a scratch
            go *= np.minimum(1, 1.6 * self.scale * most[on] / np.maximum(np.linalg.norm(go, axis=1), 1e-6))[:, None]
            lines = np.round(np.stack([q, q + go * 0.55 + bend, q + go], 1) * 16).astype(np.int32)
            some, light = np.zeros((self.m, self.m), np.uint8), np.ones((self.m, self.m), "f4")
            for l, v in zip(lines, value[on]):
                cv2.polylines(some, [l], False, 255, w, cv2.LINE_AA, 4)
                cv2.polylines(light, [l], False, float(v), w, cv2.LINE_8, 4)
            here = self.island == i
            cover[here], tone[here] = some[here] / 255, light[here]
        cover *= self.bald
        self.hair = 1 - (1 - self.hair) * (1 - cover * body)
        self.tone = np.where(cover > 0.3, tone, self.tone)
        self.relief = np.maximum(self.relief, cover * lift * (0.6 + 0.4 * tone))
        return cover


# ---- a person's skin and hair ------------------------------------------------------------------------------

# the outline of a lens (gear.shades): sideways from the middle of the face, up from the middle of the eye
LENS = [(0.50, 0.30), (0.62, 0.52), (0.95, 0.62), (1.35, 0.65), (1.8, 0.63), (2.2, 0.55), (2.48, 0.37), (2.58, 0.10), (2.52, -0.20), (2.33, -0.50), (2.03, -0.74), (1.65, -0.86),
        (1.26, -0.82), (0.95, -0.63), (0.72, -0.34), (0.56, 0.0)]


def dimmed(p, head, colour):
    """What lies behind tinted glasses: the lens itself cannot be seen through, so its shade is painted here, and the pale
    slanting bands of a window that it mirrors."""
    u = np.arctan2(np.abs(p[:, 0]), -(p[:, 1] + 1.0)) * 4.2
    v = p[:, 2] - head.eye_at[2] + 0.04
    d = within(LENS, np.stack([u, v], 1))
    k = smooth(d, 0.05, -0.10) * (p[:, 1] < -2.0)
    s = u * np.sign(p[:, 0]) * 0.55 + v - np.where(p[:, 0] < 0, -0.55, 1.05)
    band = smooth(np.abs(s), 0.20, 0.13) + 0.7 * smooth(np.abs(s + 0.36), 0.075, 0.03)
    band = band * smooth(d, -0.06, -0.12) * np.interp(v, [-0.8, 0.0, 0.6], [0.25, 0.7, 1.0])
    return 1 + k[:, None] * (np.array(colour) * (1 + 0.42 * band[:, None]) - 1)


def spot(p, at, r):
    """A soft round patch, on both sides."""
    q = p * (1, 1, 1)
    q[:, 0] = np.abs(q[:, 0])
    return np.exp(-(((q - np.array(at)) / np.array(r)) ** 2).sum(1))


# the edge of the hair: compass angle from the front, height (it comes forward over the end of the brow, at 45 degrees;
# further back and the head looks bald at the temples)
HAIRLINE = {
    "male": ([0, 14, 24, 31, 36, 40, 45, 52, 60, 66, 71, 76, 83, 87, 90, 100, 106, 116, 130, 150, 180],
             [37.12, 37.15, 37.15, 36.75, 36.05, 35.55, 35.25, 35.05, 34.7, 34.2, 33.5, 33.0, 32.95, 33.5, 34.6, 34.5, 33.4, 32.3, 31.4, 31.0, 31.0]),
    "female": ([0, 15, 26, 33, 39, 44, 50, 57, 64, 69, 74, 82, 87, 90, 100, 106, 116, 130, 150, 180],
               [37.05, 37.1, 37.1, 36.75, 36.2, 35.7, 35.4, 35.1, 34.7, 34.2, 33.6, 33.4, 33.9, 34.4, 34.3, 33.4, 32.6, 32.15, 31.95, 31.7]),
}


def hairline(p, line):
    """Height above the edge of the hair round the head; line = a sex or a table like the ones above."""
    return p[:, 2] - np.interp(round_(p), *(HAIRLINE[line] if isinstance(line, str) else line))


def hair_edge(line):
    """The edge of the hair laid out flat, as close points: along the skull, up."""
    a, z = (np.asarray(v, float) for v in (HAIRLINE[line] if isinstance(line, str) else line))
    q = np.c_[np.radians(a) * 3.7, z]
    s = np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1))]
    t = np.linspace(0, s[-1], int(s[-1] / 0.08))
    return np.stack([np.interp(t, s, q[:, k]) for k in (0, 1)], 1)


def within_hair(p, line):
    """How far inside the edge of the hair, along the skull: where that edge is steep, the height above it says little."""
    d = hairline(p, line)
    far = cKDTree(hair_edge(line)).query(np.c_[np.radians(round_(p)) * 3.7, p[:, 2]])[0]
    return np.sign(d) * np.minimum(far, np.abs(d))


def beardline(p, sex="male"):
    """How far a point lies inside the beard, about a unit to full growth; negative outside."""
    x, y, z = np.abs(p[:, 0]), p[:, 1], p[:, 2]
    a = round_(p)
    top = np.interp(a, [0, 17, 22, 30, 45, 60, 74, 84, 90], [32.62, 32.58, 32.35, 32.05, 32.0, 32.5, 33.4, 34.0, 31.6])
    down = np.interp(a, [0, 40, 80, 95], [29.0, 29.1, 30.0, 31.2])
    d = np.minimum(np.minimum(top - z, (z - down) * 0.6), (92 - a) * 0.07)  # it thins out below the ear
    q = np.stack([x, z], 1)
    lip = within(LIPS[sex] + [(-0.2, LIPS[sex][-1][1]), (-0.2, LIPS[sex][0][1])], q)
    front = y < -3.6
    d = np.where(front, np.minimum(d, lip * 2.2), d)
    # the bare notches beside the lower lip
    return d - 0.35 * np.exp(-(((x - 0.62) / 0.22) ** 2 + ((z - 30.95) / 0.16) ** 2)) * front


def browline(q, sex, look):
    """1 inside the brows, 0 outside: thick at the nose, thin at the temple. look["arch"] = their middle line where it is
    not the usual one, look["brow"] = how thick, look["ends"] = how thin at the nose, look["nicks"] = (x, half width)
    where a scar has left a gap."""
    d, t = polyline(look.get("arch", BROW[sex]), np.stack([np.abs(q[:, 0]), q[:, 2]], 1))
    first = look.get("ends", 0.64)
    half = np.interp(t, [0, 0.12, 0.5, 1], [0.14 * first, 0.14 * (0.4 + 0.6 * first ** 0.5), 0.115, 0.03]) * look.get("brow", 1.0) * (1 if sex == "male" else 0.72)
    whole = (q[:, 1] < -2.6) * smooth(d, half + 0.07, half - 0.05) * np.interp(t, [0, 0.12, 0.35, 1], [0.12, 0.55, 1, 0.9])
    for x, wide in look.get("nicks", ()):
        whole = whole * smooth(np.abs(q[:, 0] - x + 0.35 * (q[:, 2] - 35.1)), 0.5 * wide, wide)
    return whole


def browlie(q, sex, look):
    """The way their hairs lie: upright at the nose, along the brow further out."""
    line = np.array(look.get("arch", BROW[sex]), float)
    _, t = polyline(line, np.stack([np.abs(q[:, 0]), q[:, 2]], 1))
    slope = np.degrees(np.arctan2(np.gradient(line[:, 1]), np.gradient(line[:, 0])))
    far = np.r_[0, np.cumsum(np.linalg.norm(np.diff(line, axis=0), axis=1))]
    a = np.radians(np.interp(t, far / far[-1], slope) + np.interp(t, [0, 0.25, 0.6, 1], [48, 26, 10, -4]))
    return np.stack([np.sign(q[:, 0]) * np.cos(a), np.full(len(q), 0.1), np.sin(a)], 1)


def rims(head, place, upper=True, at=None):
    """The front edge of a lid as (sideways, up) from the eyeball's middle, from the nose outwards."""
    d = place - (head.eye_at if at is None else at)
    e = np.linalg.norm(d, axis=1)
    k = (d[:, 1] < -0.05) & (e > 0.545) & (e < 0.60) & ((d[:, 2] > 0.0) == upper) & (np.abs(d[:, 2]) < 0.4)
    d = d[k]
    xs = np.linspace(-0.46, 0.46, 24)
    near = [d[np.abs(d[:, 0] - x) < 0.035] for x in xs]
    z = np.array([(np.percentile(q[:, 2], 4) if upper else np.percentile(q[:, 2], 96)) if len(q) else np.nan for q in near])
    ok = np.isfinite(z)
    return xs[ok], np.polyval(np.polyfit(xs[ok], z[ok], 4), xs[ok])


def lid(head, p, upper=True):
    """(distance beyond the lid's edge, 1 where the place is on that lid) for places of the undisturbed face."""
    at = np.array(EYE[head.sex])
    q = np.c_[np.abs(p[:, 0]), p[:, 1:]] - at
    x, z = rims(head, head.p0, upper, at)
    off = (q[:, 2] - np.interp(q[:, 0], x, z)) * (1 if upper else -1)
    e = np.linalg.norm(q, axis=1)
    side = smooth(np.abs(q[:, 0]), 0.56, 0.46)
    return np.maximum(off, 0), (q[:, 1] < 0) * (e < 0.72) * (e > 0.485) * side * (off > -0.12)


def person(c, look):
    """Skin with its reds and blues, lips, brows, lashes, and whatever hair the look asks for."""
    p, sex, x = c.p, c.sex, np.abs(c.p[:, 0])
    at = np.array(EYE[sex])
    male = sex == "male"
    q = np.stack([x, p[:, 2]], 1)
    front = p[:, 1] < -3.4
    lip = within(LIPS[sex] + [(-0.2, LIPS[sex][-1][1]), (-0.2, LIPS[sex][0][1])], q)
    # broad colour: warm middle, pale brow, cool jaw, red where blood is close
    c.wash(0.5 * spot(p, (0, -4.5, 36.6), (2.6, 2.5, 1.0)), (1.06, 1.03, 0.94))
    patchy = 0.8 + 0.5 * noise(p, 0.75, 6)
    c.wash(0.50 * look.get("blush", 1.0) * patchy * spot(p, (1.75, -4.1, 33.1), (0.95, 1.2, 0.75)), (1.05, 0.79, 0.73))
    c.wash(0.9 * patchy * spot(p, (0, -5.5, 33.15), (0.80, 0.7, 0.55)), (1.05, 0.74, 0.68))
    if male:  # where the beard grows the skin is cooler, shaved or not
        c.wash(0.45 * smooth(beardline(p), -0.3, 0.6) * ~c.ear, (0.86, 0.93, 0.99))
    c.wash(0.45 * spot(p, (0, -4.6, 30.4), (0.9, 0.9, 0.5)), (1.02, 0.86, 0.83))
    c.wash(0.9 * c.ear, (1.05, 0.75, 0.69))
    e = np.linalg.norm(np.c_[x, p[:, 1:]] - at, axis=1)
    c.wash(0.7 * np.exp(-(((e - 0.6) / 0.32) ** 2)), (0.90, 0.76, 0.76))
    c.wash(0.5 * spot(p, (1.25, -4.1, 33.72), (0.6, 0.6, 0.24)), (0.92, 0.80, 0.81))
    # mottling
    for size, much, seed in ((1.3, 0.05, 3), (0.45, 0.045, 4), (0.13, 0.05, 5)):
        k = noise(p, size, seed)
        c.wash(np.clip(k, 0, 1) * much * 4, (1.02, 0.90, 0.88))
        c.wash(np.clip(-k, 0, 1) * much * 3, (1.04, 1.04, 1.02))
    if f := look.get("freckles"):
        k = noise(p, 0.12, 9) + 0.6 * noise(p, 0.07, 10)
        where = spot(p, (1.4, -4.4, 33.3), (1.5, 1.6, 0.9)) + 0.5 * spot(p, (0, -4.6, 36), (2, 2, 1))
        c.wash(f * smooth(k, 0.55, 0.95) * np.clip(where, 0, 1), (0.72, 0.56, 0.46))
    # lips
    much = smooth(-lip, -0.05, 0.07) * front * (p[:, 1] < at[1] - 0.35)
    c.wash(much * look.get("lips", 0.8), look.get("lipstick", (0.86, 0.52, 0.52)))
    crease = noise(np.c_[p[:, 0] * 1, p[:, 2] * 0.12, p[:, 2] * 0], 0.045, 21)
    relief = np.zeros(len(p))
    relief += much * crease * 0.0045
    # pores and fine lines
    # pits on nose and cheeks, a net of short creases elsewhere, finest round the eyes
    # small and close on the nose, large and scattered on the cheeks, hardly any on the temples and the jaw
    pit = -smooth(noise(p, 0.044, 12), 0.10, 0.62)
    wide_ = -smooth(noise(p, 0.070, 13), 0.28, 0.70)
    at_nose = np.clip(1.2 * spot(p, (0, -5.3, 33.4), (0.75, 0.9, 1.0)), 0, 1)
    pit = pit * at_nose + (1 - at_nose) * (0.4 * pit + 0.8 * wide_)
    net = -np.exp(-((noise(p * (1, 1, 1.5), 0.10, 17) / 0.16) ** 2)) - 0.7 * np.exp(-((noise(p * (1.3, 1, 1), 0.075, 18) / 0.16) ** 2))
    cheek = np.clip(spot(p, (1.3, -4.4, 33.2), (1.2, 1.2, 0.9)) + 0.4 * spot(p, (0, -5.2, 33.6), (0.8, 1.0, 1.0)) + 0.7 * spot(p, (0, -4.6, 36.0), (1.8, 1.8, 0.8)), 0, 1)
    age = look.get("rough", 1.0)
    # the sides of the nose and the top of the cheeks catch the light and would glitter
    calm = (1 - 0.7 * spot(p, (0.45, -5.0, 33.7), (0.45, 0.9, 1.1))) * (1 - 0.55 * spot(p, (1.95, -3.9, 33.6), (0.75, 1.0, 0.55)))
    some = np.clip(0.75 + 0.9 * noise(p, 0.9, 16), 0.2, 1.5)  # nowhere as even as paper
    relief += age * (pit * (0.0010 + 0.0050 * cheek * some) + net * 0.0012 * (1.6 - 0.8 * some)) * (1 - much) * ~c.ear * calm
    # and broader unevenness, which breaks up the light on a cheek
    relief += age * 0.0025 * noise(p, 0.42, 19) * (1 - much) * ~c.ear
    c.put(c.relief, c.relief[c.y, c.x] + relief)
    # oil on brow, nose and lips; the rest is dry; light through ears, nostrils and lids
    pores = noise(p, 0.075, 14)
    c.put(c.sheen, np.clip(0.12 + 0.10 * pores + 0.10 * noise(p, 0.6, 15)
                           - 0.20 * spot(p, (0, -4.6, 36.0), (2.0, 2.0, 1.0)) - 0.20 * spot(p, (0, -5.4, 33.6), (0.55, 0.9, 0.9))
                           - 0.2 * spot(p, (1.9, -3.9, 33.6), (0.7, 1.0, 0.4)) - 0.55 * much
                           - 0.5 * np.exp(-(((e - 0.52) / 0.06) ** 2)) + 0.7 * c.ear, -1, 1))
    c.put(c.thin, np.clip(c.ear * 1.0 + 0.6 * spot(p, (0.7, -4.9, 32.95), (0.25, 0.5, 0.35)) + 0.3 * np.exp(-(((e - 0.55) / 0.1) ** 2)), 0, 1))
    if much_ := look.get("wrinkles"):
        wrinkles(c, much_)
    for line_, wide in look.get("scars", ()):
        scar(c, line_, wide)
    # stubble and beard: skin first shifts to blue-grey, hairs thinner than a texel lie over it
    if s := look.get("stubble", 0):
        d = beardline(p) + 0.12 * noise(p, 0.5, 16) - 2.0 * c.ear
        grow = look.get("beard", 0.07)
        c.wash(min(s, 1) * smooth(d, -0.25, 0.7), look.get("shadow", (0.60, 0.62, 0.68)))
        fall = lambda q: np.stack([np.sign(q[:, 0]) * 0.25, np.zeros(len(q)), -np.ones(len(q))], 1)
        many = look.get("thick", 230)
        if grow > 0.15:  # a full beard: hair under the hairs, or the skin would show through in pits
            full = smooth(d, 0.12, 0.75) * 0.96 * ~c.ear
            lie = noise(np.c_[p[:, 0], p[:, 1], p[:, 2] * 0.16], 0.035, 35) * 0.5 + noise(np.c_[p[:, 0], p[:, 1], p[:, 2] * 0.22], 0.10, 36) * 0.8
            c.hair[c.y, c.x] = np.maximum(c.hair[c.y, c.x], full)
            c.tone[c.y, c.x] = np.clip(0.62 + 0.46 * lie, 0.25, 1.4)
            c.put(c.relief, c.relief[c.y, c.x] + full * 0.010 * lie)
        c.strands(lambda q: many * s * smooth(beardline(q), 0, 0.55), fall, lambda q: np.full(len(q), grow), dark=(0.7, 1.4), lift=0.004 + grow * 0.03,
                  body=look.get("coarse", 0.4))
    if m := look.get("moustache"):  # the same on the upper lip alone
        zone = smooth(beardline(p) + 0.10 * noise(p, 0.3, 16), 0.05, 0.40) * smooth(x, 1.45, 1.05) * smooth(p[:, 2], 31.60, 31.85) * (p[:, 1] < -3.6)
        c.hair[c.y, c.x] = np.maximum(c.hair[c.y, c.x], m * zone)
        c.wash(m * zone, (0.60, 0.58, 0.60))
        c.tone[c.y, c.x] = np.where(zone > 0.05, 0.62 + 0.30 * noise(np.c_[p[:, 0], p[:, 1], p[:, 2] * 0.2], 0.05, 38), c.tone[c.y, c.x])
    # brows, under the loose hairs of strands.brows
    brow = lambda q: browline(q, sex, look)
    combed = lambda q: browlie(q, sex, look)
    c.wash(0.9 * brow(p), (0.52, 0.46, 0.44))
    for many, body, dark in ((420, 0.45, (0.9, 1.6)), (260, 0.8, (0.6, 1.2))):
        c.strands(lambda q: many * brow(q), combed, lambda q: np.full(len(q), 0.21 if male else 0.17), dark=np.multiply(dark, look.get("browtone", 1.0)), lift=0.01, body=body)
    # the cap of short hair; natural = how dark it is where it has not been dyed like the rest
    if h := look.get("buzz"):
        dyed = c.hair, c.tone
        if "natural" in h:
            c.hair, c.tone = np.zeros_like(c.hair), np.ones_like(c.tone)
        low, high = h.get("fade", (0.0, 0.5))
        line = lambda q: hairline(q, h.get("line", sex)) + 0.12 * noise(q, 0.35, 31) + 0.06 * noise(q, 0.12, 32)
        cover = smooth(line(p), low, high) * c.beside
        c.wash(cover, h.get("scalp", (0.34, 0.30, 0.29)))
        c.shade[c.y, c.x] *= 1 - 0.2 * cover
        # scalp is dull between the hairs too, or it glitters through them against the light
        c.put(c.sheen, np.clip(c.sheen[c.y, c.x] + 0.9 * smooth(line(p), low - 0.45, low + 0.25) * c.beside, -1, 1))
        # away from the edge the hairs lie so close that no skin shows
        full = smooth(line(p), high * 0.6, high * 0.6 + h.get("full", 1.6)) * c.beside * h.get("close", 0.94)
        c.hair[c.y, c.x] = np.maximum(c.hair[c.y, c.x], full * (0.8 + 0.2 * noise(p, 0.1, 33)))
        lie = grain(p, h.get("to", (0.5, 1.6, 38.6)))
        c.tone[c.y, c.x] = np.where(full > 0.05, 0.74 + h.get("streak", 0.36) * lie, c.tone[c.y, c.x])
        c.put(c.relief, c.relief[c.y, c.x] + full * 0.005 * lie)

        grown = lambda q: growth(q, h)
        long = h.get("long", 0.14)
        root = lambda q: h.get("many", 1050) * smooth(line(q), low - 0.05, high) * (round_(q) < 400)
        size = lambda q: long * (0.55 + 0.45 * smooth(line(q), 0, 1.5))
        c.strands(root, grown, size, dark=h.get("dark", (0.4, 1.0)), lift=0.004, body=h.get("body", 0.75), even=long)
        c.strands(lambda q: 0.35 * root(q), grown, size, dark=np.multiply(h.get("dark", (0.4, 1.0)), (1.6, 1.25)), lift=0.008, body=0.85, even=long)
        if "natural" in h:
            k = c.hair[c.y, c.x][:, None]
            c.tint[c.y, c.x] *= 1 - k + k * c.tone[c.y, c.x][:, None] * np.array(h["natural"], "f4")
            c.put(c.sheen, np.clip(c.sheen[c.y, c.x] + 0.6 * k[:, 0], -1, 1))
            c.hair, c.tone = dyed
    if half := look.get("strip"):  # dark roots under a crest: half its width
        t = np.arctan2(p[:, 1] + 0.4, p[:, 2] - 34.6)
        k = smooth(x + 0.10 * noise(p, 0.16, 38) + 0.08 * noise(p, 0.5, 39), half * 1.25, half * 0.7) * smooth(t, -1.12, -0.98) * smooth(t, 1.95, 1.75)
        c.hair[c.y, c.x] = np.maximum(c.hair[c.y, c.x], 0.95 * k)
        c.tone[c.y, c.x] = np.where(k > 0.3, 0.26 + 0.14 * grain(p, (0, 3.0, 33.0)), c.tone[c.y, c.x])
        c.wash(k, (0.45, 0.36, 0.34))
    for colour, shapes in look.get("paints", ()):
        warpaint(c, colour, shapes)
    for points, wide, much in look.get("smears", ()):  # grease wiped on with a finger, on one side only
        d, t = polyline(points, np.stack([p[:, 0], p[:, 2]], 1) + 0.05 * np.stack([noise(p, 0.3, 43), noise(p, 0.26, 44)], 1))
        streak = 0.5 + 0.5 * noise(np.c_[d * 6, t * 1.2, t * 0], 0.45, 41) + 0.35 * noise(p, 0.10, 42)
        k = smooth(d + 0.05 * noise(p, 0.12, 45), wide, wide * 0.35) * np.interp(t, [0, 0.12, 0.5, 1], [0.3, 1, 0.75, 0.0]) * front
        c.wash(much * k * np.clip(streak, 0, 1), (0.42, 0.38, 0.37))
    if g := look.get("lens"):
        c.tint[c.y, c.x] *= dimmed(c.now, c.head, g)
    # skin under hair does not shine
    c.put(c.sheen, np.clip(c.sheen[c.y, c.x] + 1.1 * smooth(c.hair[c.y, c.x], 0.05, 0.5), -1, 1))
    # the rims of the lids: wet and red below, darkened by the roots of the lashes above
    for up, above in ((True, 1.0), (False, 0.45)):
        off, inner = lid(c.head, p, up)
        dark = look.get("lash", 0.85 if male else 1.0) * above
        c.wash(smooth(off, 0.05, 0.02) * inner * dark, (0.13, 0.10, 0.09))
        c.wash(smooth(off, 0.10, 0.03) * inner * 0.5 * dark, (0.45, 0.36, 0.34))


def growth(q, h):
    """The way short hair grows: from the crown outwards and down, or, tied back, towards the knot h["to"]."""
    if "to" in h:
        return np.array(h["to"], float) - q
    d = q - np.array((0.5, 1.6, 38.6))
    return np.stack([d[:, 0], d[:, 1], d[:, 2] * 0.9 - 0.4], 1)


def grain(p, pole, middle=(0, 0.1, 35.2)):
    """Streaks over the skull that run towards one place: the lie of combed or cropped hair, about -1..1."""
    w = np.array(pole, float) - middle
    w /= np.linalg.norm(w)
    u = np.cross(w, (1, 0, 0))
    u /= np.linalg.norm(u)
    q = p - middle
    a = np.arctan2(q @ np.cross(u, w), q @ u)
    t = np.arccos(np.clip(q @ w / np.linalg.norm(q, axis=1), -1, 1))
    r = np.c_[np.cos(a), np.sin(a), t * 0]
    return 0.6 * noise(r * 40 + np.c_[t * 0, t * 0, t * 5], 1.0, 34) + 0.6 * noise(r * 14 + np.c_[t * 0, t * 0, t * 3], 1.0, 37)


def groove(c, points, wide, deep, fade=0.25, mirror=True):
    """A crease along a line of (x, z), thinning out towards its ends: a soft fold with a finer line in its depth.

    It wanders and comes and goes along its length, or it would look drawn on."""
    q = np.stack([np.abs(c.p[:, 0]) if mirror else c.p[:, 0], c.p[:, 2]], 1)
    q = q + 0.030 * np.stack([noise(c.p, 0.35, 53), noise(c.p, 0.30, 54)], 1)
    d, t = polyline(points, q)
    ends = np.clip(np.minimum(t, 1 - t) / fade, 0, 1) ** 1.5
    ends = ends * (c.p[:, 1] < -1.5) * ~c.ear * (0.75 + 0.45 * noise(c.p, 0.45, 55))
    fold, line = np.exp(-((d / wide) ** 2)), np.exp(-((d / (wide * 0.32)) ** 2))
    c.put(c.relief, c.relief[c.y, c.x] - ends * deep * (0.8 * fold + 0.35 * line))
    c.wash(np.clip(ends, 0, 1) * (0.28 * fold + 0.30 * line), (0.80, 0.62, 0.57))


def wrinkles(c, much):
    """The lines of an older face: across the brow, between the brows, crow's feet, beside the mouth."""
    for z, x0, x1 in ((35.98, 0.0, 1.75), (36.40, 0.0, 1.95), (36.80, 0.0, 1.45)):
        xs = np.linspace(x0, x1, 9)
        groove(c, [(x, z + 0.07 * np.sin(x * 1.9 + z * 3) - 0.03 * x * x) for x in xs], 0.10, 0.030 * much, fade=0.4, mirror=True)
    groove(c, [(0.24, 34.78), (0.21, 35.05), (0.25, 35.35)], 0.08, 0.030 * much, fade=0.45)
    for a, far in ((24, 0.42), (2, 0.55), (-22, 0.45)):
        r = np.radians(a)
        groove(c, [(2.16 + s * np.cos(r), 34.33 + s * np.sin(r) - 0.22 * s * s) for s in np.linspace(0.04, far, 5)], 0.055, 0.018 * much, fade=0.5)
    groove(c, [(0.82, 33.05), (1.12, 32.65), (1.36, 32.15), (1.42, 31.7)], 0.15, 0.024 * much, fade=0.35)
    groove(c, [(0.95, 33.72), (1.3, 33.58), (1.7, 33.66)], 0.08, 0.022 * much, fade=0.4)
    # skin that has been out in the weather
    p = c.p
    c.wash(much * 0.16 * smooth(noise(p, 0.5, 51) + 0.6 * noise(p, 0.17, 52), 0.1, 1.0), (0.84, 0.70, 0.64))


def scar(c, points, wide=0.05):
    """An old cut across (x, z) points: pale, shiny, a little sunken, with a raised edge. No hair grows on it."""
    d, t = polyline(points, np.stack([c.p[:, 0], c.p[:, 2]], 1))
    d = d + 0.35 * wide * noise(c.p, 0.12, 61)
    w = wide * (0.35 + 0.65 * np.sin(np.pi * np.clip(t, 0.02, 0.98)) ** 0.5)
    k = smooth(d, w * 1.3, w * 0.5) * (c.p[:, 1] < -1)
    ridge = np.exp(-(((d - w * 1.5) / (w * 0.6)) ** 2)) * (c.p[:, 1] < -1)
    c.put(c.relief, c.relief[c.y, c.x] - k * 0.028 + ridge * 0.012)
    c.wash(k * 0.9, (1.16, 0.98, 0.95))
    c.wash(ridge * 0.6, (0.96, 0.72, 0.68))
    c.put(c.sheen, c.sheen[c.y, c.x] - 0.5 * k)
    c.bald[c.y, c.x] *= 1 - k


def warpaint(c, colour, shapes):
    """Greasepaint put on with the fingers: shapes of (x, z), solid in the middle, broken where the skin folds."""
    p = c.p
    d = np.min([within(s, np.stack([p[:, 0], p[:, 2]], 1)) for s in shapes], 0)
    drag = noise(p * (0.35, 0.6, 2.2), 0.09, 71)  # drawn sideways by the fingers
    # and lifted off towards the temples: it thins out, further along some streaks than others
    lift = smooth(p[:, 1] + 0.30 * noise(p * (0.3, 0.22, 1.5), 0.22, 74) + 0.12 * noise(p * (0.3, 0.2, 1.6), 0.12, 75), -4.2, -2.1)
    k = smooth(d + 0.018 * drag + 0.03 * noise(p, 0.30, 72), 0.009, -0.009) * ~c.ear
    k = k * smooth(0.8 - lift + 0.45 * drag, 0.05, 0.25)  # in streaks with an edge, not in a mist
    k = k * (0.96 - 0.10 * smooth(noise(p, 0.16, 73) + 0.6 * drag, 0.3, 1.1))
    t = c.tint[c.y, c.x]
    c.put(c.tint, t + k[:, None] * (np.asarray(colour, "f4") * (0.92 + 0.08 * t) - t))
    c.put(c.sheen, c.sheen[c.y, c.x] * (1 - k) + 0.85 * k)


class Eye(Ready):
    """The part of an eyeball between the lids; both eyes share their texels."""

    def __init__(self, head, name, density):
        self.head, self.name, self.density = head, name, density
        self.weights = {"head": 1}
        self.at = head.eye_at
        turn = np.radians(head.look.get("gaze", (1.0, -1.0)))  # outwards, up
        self.axis = np.array([np.sin(turn[0]), -np.cos(turn[0]) * np.cos(turn[1]), np.sin(turn[1])])
        up = np.array([0, 0, 1.0])
        self.u = np.cross(self.axis, up)
        self.u /= np.linalg.norm(self.u)
        self.u *= np.sign(self.u[0])
        self.w = np.cross(self.u, self.axis)
        self.w *= np.sign(self.w[2])
        h = 0.06
        lo = self.at - BALL - 0.4
        ax = [cp.arange(int((2 * BALL + 0.9) / h) + 1, dtype="f4") * h + float(l) for l in lo]
        x, y, z = cp.meshgrid(*ax, indexing="ij")
        self.solid = cp.sqrt((x - self.at[0]) ** 2 + (y - self.at[1] - (OPEN - 1) * BALL) ** 2 + (z - self.at[2]) ** 2) - OPEN * BALL, lo, h

    def reach(self, n):
        """How far the wet surface lies from the middle of the ball in a direction. Towards both corners of the lids it
        leaves the ball and runs straight on to meet the skin; at the nose it carries the little pink lump."""
        a, e = np.degrees(np.arctan2(n[:, 0], -n[:, 1])), np.degrees(np.arcsin(np.clip(n[:, 2], -1, 1)))
        out, inner = np.radians(np.clip(a - 50, 0, 34)), np.radians(np.clip(-a - 40, 0, 26))
        r = np.minimum(BALL / np.cos(np.maximum(out, inner)), 0.588)
        r = BALL + (r - BALL) * smooth(np.abs(e + 3), 34, 18)
        return r + 0.030 * np.exp(-(((a + 51) / 6.5) ** 2) - ((e + 7) / 8.5) ** 2)

    def cap(self, spokes=32):
        a = np.radians([7, 13.3, 22, 30.5, 38, 45, 52, 59, 66, 73, 81, 92])
        rings = len(a)
        b = np.arange(spokes) * 2 * np.pi / spokes
        out = [np.zeros((1, 2))] + [np.stack([np.cos(b), np.sin(b)], 1) * r for r in a]
        q = np.concatenate(out)  # angle from the axis, in two directions
        r = np.linalg.norm(q, axis=1)
        d = q / np.maximum(r, 1e-9)[:, None]
        n = self.axis * np.cos(r)[:, None] + (self.u * d[:, :1] + self.w * d[:, 1:]) * np.sin(r)[:, None]
        f = [(0, 1 + i, 1 + (i + 1) % spokes) for i in range(spokes)]
        for k in range(rings - 1):
            for i in range(spokes):
                j = (i + 1) % spokes
                A, B, C, D = 1 + k * spokes + i, 1 + k * spokes + j, 1 + (k + 1) * spokes + i, 1 + (k + 1) * spokes + j
                f += [(A, C, D), (A, D, B)]
        f = np.array(f)
        behind = np.interp(np.degrees(r), [74, 81, 92], [1, 0.96, 0.86])  # its rim stays well under the skin beside the lids
        v = self.head.widen(self.at + n * (self.reach(n) * behind)[:, None])
        t = v[f]
        if (np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0]) * n[f[:, 0]]).sum() < 0:
            f = f[:, ::-1]
        t = v[f]
        c = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
        n = np.stack([np.bincount(f.ravel(), np.repeat(c[:, k], 3), len(v)) for k in range(3)], 1)
        n /= np.linalg.norm(n, axis=1, keepdims=True)
        return v, n, f, q

    def surface(self, base=False, step=1, soften=0):
        v, n, f, _ = self.cap()
        return v, f, n, None

    def material(self, p):
        d = p - self.at
        d /= np.linalg.norm(d, axis=1, keepdims=True)
        return np.where(d @ self.axis > np.cos(IRIS / BALL), "iris", "eye").astype(object)

    def mesh(self, p):
        import oven

        p.v, p.n, p.f, q = self.cap()
        p.uv = q * BALL
        p.t = oven.tangents(p.v, p.f, p.uv, p.n)
        self.own = p.uv.copy()

    def bake(self, p, whole, size, maps):
        import oven

        corner, m, tri, bary = self.region(p, size)
        y, x = np.nonzero(tri >= 0)
        f, b = p.f[tri[y, x]], bary[y, x][:, :, None]
        T, B, L = self.frame(p, f, b)
        q = (self.own[f] * b).sum(1)
        r, a = np.linalg.norm(q, axis=1), np.arctan2(q[:, 1], q[:, 0])
        n = self.axis * np.cos(r / BALL)[:, None] + (self.u * np.cos(a)[:, None] + self.w * np.sin(a)[:, None]) * np.sin(r / BALL)[:, None]
        P = self.at + n * self.reach(n)[:, None]
        # shade from lids and brow; an eyeball glows a little from inside, so it never goes dark
        there = self.head.widen(P)
        ao = oven.openness(there + n * 0.02, n, whole, self.head.distance(), 96)
        # the cornea stands out as a smaller ball
        middle = self.at + self.axis * 0.225
        bent = P + n * 0.03 - middle
        bent /= np.linalg.norm(bent, axis=1, keepdims=True)
        k = smooth(r, IRIS * 1.12, IRIS * 0.8)[:, None]
        # tears stand along the lower lid and catch the light
        s, low = rims(self.head, self.head.tight, False)
        over = (P[:, 2] - self.at[2]) - np.interp(P[:, 0] - self.at[0], s, low)
        wet = 0.45 * np.exp(-(((over - 0.014) / 0.012) ** 2)) * smooth(np.abs(P[:, 0] - self.at[0]), 0.34, 0.20)
        n = L * (1 - k) + bent * k + wet[:, None] * np.array((0, -0.2, 0.9))
        c = np.linalg.solve(np.stack([T, B, L], 2), n[:, :, None])[:, :, 0]
        c /= np.linalg.norm(c, axis=1, keepdims=True)
        rng = np.random.default_rng(3)
        fibre = np.zeros(len(r))
        for waves in (23, 37, 61, 97):
            fibre += np.sin(a * waves + rng.uniform(0, 6) + 0.8 * np.sin(a * 5 + r * 14)) / 4
        t = np.clip((r - PUPIL) / (IRIS - PUPIL), 0, 1)
        iris = (0.95 + 0.42 * fibre * smooth(t, 0.05, 0.4)) * (0.75 + 0.75 * np.exp(-(((t - 0.35) / 0.28) ** 2))) * (1 - 0.8 * smooth(t, 0.72, 1.0))
        iris = 0.8 * iris * smooth(r, PUPIL - 0.008, PUPIL + 0.012) + 0.012
        warm = np.exp(-(((t - 0.12) / 0.2) ** 2))[:, None]
        coloured = iris[:, None] * (1 + warm * np.array((0.35, 0.1, -0.1)))
        # the white is not white: red towards the corners, threads of blood, a dark edge round the iris
        turn = np.degrees(np.arctan2(P[:, 0] - self.at[0], self.at[1] - P[:, 1]))
        far = smooth(r, 0.22, 0.44)
        thread = np.clip(1 - np.abs(noise(np.c_[a * 1.3, r * 0.5, r * 0], 0.09, 5)) * 9, 0, 1) * smooth(r, 0.28, 0.42)
        white = np.array((0.47, 0.435, 0.400)) * (1 - 0.22 * smooth(r, 0.24, 0.50))[:, None] * (1 - far[:, None] * np.array((0.16, 0.34, 0.36))) * (1 - 0.35 * thread[:, None] * np.array((0.15, 0.8, 0.8)))
        # flesh in both corners
        for k_, c_ in ((smooth(turn, 58, 74), (0.36, 0.135, 0.115)), (smooth(-turn, 39, 47), (0.46, 0.185, 0.165))):
            white = white * (1 - k_[:, None]) + np.array(c_) * k_[:, None]
        white = white + (np.array((0.62, 0.36, 0.33)) - white) * 0.5 * smooth(over, 0.035, 0.0)[:, None]
        k = smooth(r, IRIS + 0.014, IRIS - 0.012)[:, None]
        tint = white * (1 - k * 0.55)
        inside = r < IRIS
        tint = np.where(inside[:, None], coloured, tint)
        # the upper lid and its lashes always throw a soft shadow
        s, top = rims(self.head, self.head.tight, True)
        below = np.interp(P[:, 0] - self.at[0], s, top) - (P[:, 2] - self.at[2])
        tint = tint * (1 - 0.40 * smooth(below, 0.24, 0.06) - 0.34 * smooth(below, 0.09, 0.01))[:, None]
        # and the tears on the lower one a thin bright line, broken here and there
        line = np.exp(-(((over - 0.017) / 0.008) ** 2)) * smooth(np.abs(P[:, 0] - self.at[0] - 0.02), 0.36, 0.22) * (0.75 + 0.5 * noise(P, 0.09, 27))
        tint = tint + 0.30 * np.clip(line, 0, 1)[:, None] * np.array((1.0, 0.93, 0.90))
        if g := self.head.look.get("lens"):
            tint = tint * dimmed(there, self.head, g)
        Y, X = y + corner[1], x + corner[0]
        maps["normal"][Y, X] = c[:, :2]
        maps["ao"][Y, X] = 0.25 + 0.75 * ao
        maps["edge"][Y, X] = maps["bulge"][Y, X] = 0
        maps["tint"][Y, X] = np.clip(tint, 0, 2) * (0.25 + 0.75 * smooth(ao, 0.05, 0.75))[:, None]
        maps["slot"][Y, X] = np.where(inside, oven.SLOTS.index("iris"), oven.SLOTS.index("eye"))
        maps["mask"][Y, X] = True
        return len(y)


def lashes(head, name, density, long):
    """Eyelashes: thin curved hairs in little clumps of uneven length along the lids, dark whatever the hair's colour."""
    from strands import Blades

    piece = Blades(name, seed=11, density=density, mat="rubber", dye=(1.0, 0.62, 0.50))
    rng = np.random.default_rng(12)
    up = np.array([0, 0, 1.0])
    for upper in (True, False)[: 1 if head.sex == "male" else 2]:
        x, z = rims(head, head.tight, upper)
        n = 104 if upper else 26
        s = np.sort(np.linspace(-0.38, 0.46, n) + rng.normal(0, 0.004, n)) if upper else np.linspace(-0.12, 0.42, n) + rng.normal(0, 0.008, n)
        h = np.interp(s, x, z) + (0.010 if upper else -0.012)
        r = 0.574 if upper else 0.578
        root = head.eye_at + np.stack([s, -np.sqrt(np.maximum(r * r - s * s - h * h, 0.02)), h], 1)
        out = root - head.eye_at
        out /= np.linalg.norm(out, axis=1, keepdims=True)
        t = (s + 0.38) / 0.84
        # longest and swept outwards at the outer corner
        size = long * np.interp(t, [0, 0.15, 0.7, 1], [0.4, 0.75, 1.1, 0.9]) * rng.uniform(0.5, 1.2, n) * (1 if upper else 0.26)
        clump = np.repeat(np.arange(n), rng.integers(2, 7, n))[:n]
        middle = np.array([s[clump == k].mean() for k in range(clump.max() + 1)])[clump]
        sweep = np.interp(t, [0, 0.4, 1], [-0.35, 0.05, 0.8]) + (middle - s) / long * 0.55 + rng.normal(0, 0.07, n)
        ahead = out + sweep[:, None] * np.array([1.0, 0, 0]) - (0.30 if upper else 0.45) * up
        ahead /= np.linalg.norm(ahead, axis=1, keepdims=True)
        curl = (up * 0.62 if upper else -up * 0.25)
        line = np.stack([root + ahead * (k * size)[:, None] + curl * (k * k * size)[:, None] for k in (0, 0.4, 0.75, 1.0)], 1)
        nr = np.repeat((out + (0.6 if upper else -0.6) * up)[:, None], 4, 1)
        line = head.widen(line.reshape(-1, 3)).reshape(line.shape)
        piece.strew(line, nr, 0.0105 if upper else 0.0065, 0.5, both=True, roll=0.0, root=1.0)
    return piece
