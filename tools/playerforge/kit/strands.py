"""Loose hair for bare heads: thin tapered blades that lie along a flow over the skull or over sculpted hair.

The game draws characters without transparency, so every tuft is a solid strip that ends in a point. All blades of a
piece share one small sheet of texels: columns of different lightness, dark at the root. A dense, dull shell under them
(gear.pelt and friends) closes the gaps.
"""

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd
from scipy.interpolate import CubicSpline
from scipy.spatial import cKDTree

from faces import BROW, LIPS, Ready, beardline, browlie, browline, growth, hairline, noise, polyline, round_, smooth, within_hair

COLUMNS, WIDE, LONG = 16, 2.6, 1.7  # of the sheet, in units
FINE = 4  # hairs painted side by side on one blade


def unit(a):
    return a / np.maximum(np.linalg.norm(a, axis=-1, keepdims=True), 1e-9)


class Ground:
    """What the hair lies on: distance from the head and, if given, from a sculpted part."""

    def __init__(self, head, *parts, soft=0.1):
        self.head = head  # none: only the parts
        grids = ([head.distance()] if head else []) + [(p.merged(), p.lo, p.h) for p in parts]
        self.grids = [(nd.gaussian_filter(a, soft / h, mode="nearest"), np.asarray(lo, float), h) for a, lo, h in grids]

    def __call__(self, p):
        out = np.full(len(p), 9.0)
        for a, lo, h in self.grids:
            q = (np.asarray(p) - lo) / h
            c = np.clip(q, 0, np.array(a.shape) - 1)
            d = cp.asnumpy(nd.map_coordinates(a, cp.asarray(c.T, "f4"), order=1, mode="nearest"))
            out = np.minimum(out, d + h * np.linalg.norm(q - c, axis=1))
        return out

    def slope(self, p, e=0.07):
        return np.stack([self(p + d) - self(p - d) for d in np.eye(3) * e], 1) / (2 * e)

    def normal(self, p):
        return unit(self.slope(p))

    def settle(self, p, gap=0.0, turns=5):
        """Move points straight out or in until they are gap away from the ground."""
        for _ in range(turns):
            g = self.slope(p)
            m = np.maximum(np.linalg.norm(g, axis=1), 0.35)[:, None]
            p = p - g / m * np.clip((self(p) - gap)[:, None] / m, -0.4, 0.4)
        return p

    def roots(self, many, where, rng, middle=None, reach=4.0):
        """About `many` places on the ground, evenly spread where where(p) is 1 and sparser where it is less; never on the
        ears. middle, reach = the box to look in, or none for the whole head."""
        out, have = [], 0
        lo, hi = np.array((-4.4, -6.0, 27.0)), np.array((4.4, 5.2, 40.5))
        if middle is not None:
            lo, hi = np.array(middle) - reach, np.array(middle) + reach
        for _ in range(60):
            p = rng.uniform(lo, hi, (40 * many, 3))
            p = p[np.abs(self(p)) < 0.12]  # a thin skin of even depth, so even by area
            p = p[self._bare(p)]
            p = self.settle(p, 0.0, 4)
            p = p[np.abs(self(p)) < 0.05]
            p = p[rng.random(len(p)) < where(p)]
            out.append(p)
            have += len(p)
            if have >= many:
                break
        return np.concatenate(out)[:many]

    def _bare(self, p):
        h = self.head
        if not h or not len(p):
            return np.ones(len(p), bool)
        return self.ear(p) > 0.15

    def ear(self, p):
        """Distance from the nearest ear."""
        h = self.head
        if not h:
            return np.full(len(p), 9.0)
        if not hasattr(self, "ears"):
            self.ears = cKDTree(h.p[np.unique(h.grid[h.kind == "ear"])])
        return self.ears.query(p)[0]


class Blades(Ready):
    """A piece made of blades; add them with comb() or strew()."""

    def __init__(self, name, weights=None, seed=1, density=1.5, mat="hair", dye=None, deep=1.0):
        """dye = a colour of its own; deep = how much of the hair colour is left, one number or one for each colour."""
        self.name, self.weights, self.density, self.mat, self.dye, self.deep = name, weights or {"head": 1}, density, mat, dye, np.asarray(deep, float)
        self.rng = np.random.default_rng(seed)
        self.made = []

    def strew(self, lines, normals, wide, tone, both=False, roll=0.35, root=0.7, far=0.4, mid=1.0, start=0.0):
        """Blades along lines (blades, rows, 3): full width a quarter of the way up, a long point at the end. tone 0..1
        picks a column of the sheet; both = seen from behind as well; mid, far = the share left in the coarser
        meshes; start = where on the painted strand they begin, 0 being its dark root."""
        n, rows = lines.shape[:2]
        along = unit(np.gradient(lines, axis=1))
        N = unit(normals - along * (normals * along).sum(2, keepdims=True))
        S = np.cross(along, N)
        a = self.rng.normal(0, roll, n)[:, None, None]
        even = N  # they are lit mostly like the head under them, or every blade would flash on its own
        S, N = S * np.cos(a) - N * np.sin(a), N * np.cos(a) + S * np.sin(a)
        N = unit(0.24 * N + 0.76 * even)
        lie = np.cross(along, N)
        t = np.linspace(0, 1, rows)
        half = 0.5 * np.interp(t, [0, 0.25, 0.6, 1], [root, 1, 0.80, 0.0])[None, :, None] * np.broadcast_to(wide, n)[:, None, None]
        column = np.clip((np.broadcast_to(tone, n) * COLUMNS).astype(int), 0, COLUMNS - 1)
        k = 2 * rows - 1  # the last row is a single vertex
        v, m, uv = np.zeros((n, k, 3)), np.zeros((n, k, 3)), np.zeros((n, k, 2))
        T = np.zeros((n, k, 4))
        for r in range(rows):
            for j, side in enumerate((-1, 1) if r < rows - 1 else (0,)):
                i = 2 * r + j
                v[:, i], m[:, i] = lines[:, r] + side * half[:, r] * S[:, r], N[:, r]
                share = 0.5 + side * 0.42 * np.interp(t[r], [0, 0.25, 0.6, 1], [root, 1, 0.8, 0])
                uv[:, i] = np.stack([(column + share) / COLUMNS * WIDE, np.full(n, (start + (1 - start) * t[r]) * LONG)], 1)
                T[:, i, :3] = lie[:, r]
        # cross(normal, side) points back down the strand
        T[:, :, 3] = np.sign((np.cross(m, T[:, :, :3]) * np.repeat(along, 2, 1)[:, :k]).sum(2))
        fine, coarse = [], []
        for rows_, out in ((list(range(rows)), fine), (sorted({0, rows // 2, rows - 1}), coarse)):
            for a_, b_ in zip(rows_[:-1], rows_[1:]):
                q = 2 * a_, 2 * a_ + 1, 2 * b_, 2 * b_ + 1
                out += [(q[0], q[1], q[2])] if b_ == rows - 1 else [(q[0], q[1], q[3]), (q[0], q[3], q[2])]
        fine, coarse = np.array(fine), np.array(coarse)
        # wound so that the front looks along the normal
        e = v[0][fine[0]]
        if np.cross(e[1] - e[0], e[2] - e[0]) @ N[0, 0] < 0:
            fine, coarse = fine[:, ::-1], coarse[:, ::-1]
        self.made.append((v, m, uv, T, fine, coarse, both, mid, far))
        return self

    def comb(self, ground, roots, flow, long, wide, lift=(0.02, 0.07), tip=(0.0, 0.05), clump=5, spread=0.16, stray=0.14, curl=0.0,
             rows=5, tone=(0.2, 0.9), both=False, roll=0.35, gather=0.6, fall=0.0, own=0.3, root=0.15, vary=(0.75, 1.2), far=0.4):
        """Clumps of blades that start at roots and follow flow(p) over the ground. long and wide = numbers or functions
        of a root; spread = half the width of a clump, which draws together by `gather` towards its tips; fall bends
        what stands off the ground downwards; root = their width where they begin, against the widest place; vary = how
        uneven in length."""
        rng, n = self.rng, len(roots)
        size = (long(roots) if callable(long) else np.full(n, float(long))) * rng.uniform(*vary, n)
        fat = wide(roots) if callable(wide) else np.full(n, float(wide))
        steps = 9
        p = ground.settle(np.array(roots, float), 0.0)
        turn, bow = rng.normal(0, stray, n), rng.normal(0, 1, n) * curl
        P, N = [p], [ground.normal(p)]
        for k in range(steps):
            d = np.asarray(flow(p), float)
            nn = N[-1]
            d = unit(d - nn * (d * nn).sum(1, keepdims=True))
            a = (turn + bow * (k / steps - 0.4))[:, None]
            d = d * np.cos(a) + np.cross(nn, d) * np.sin(a)
            p = ground.settle(p + d * (1.25 * size / steps)[:, None], 0.0, 3)
            P.append(p)
            N.append(ground.normal(p))
        P, N = np.stack(P, 1), np.stack(N, 1)
        side = np.cross(unit(np.gradient(P, axis=1)), N)
        m = np.repeat(np.arange(n), clump)
        b = len(m)
        first = rng.uniform(0, 0.3, b)
        last = np.minimum(first + rng.uniform(0.55, 1.0, b), 1.0)
        t = np.linspace(0, 1, rows)
        s = (first[:, None] + (last - first)[:, None] * t) * steps
        i = np.minimum(s.astype(int), steps - 1)
        f = (s - i)[:, :, None]
        at = lambda a: a[m[:, None], i] * (1 - f) + a[m[:, None], i + 1] * f
        q, nn, ss = at(P), unit(at(N)), unit(at(side))
        off = rng.uniform(-1, 1, b) * spread
        high = rng.uniform(*lift, b)
        end = rng.uniform(*tip, b)
        # tucked in at the root
        h = np.where(t < 0.3, -0.03 + (high[:, None] + 0.03) * t / 0.3, high[:, None] + (end - high)[:, None] * (np.maximum(t - 0.3, 0) / 0.7) ** 1.5)
        q = q + ss * (off[:, None] * (1 - gather * t ** 1.3))[:, :, None] + nn * h[:, :, None]
        if fall:
            q[:, :, 2] -= fall * t**2 * np.maximum(h, 0)
        tones = tone(P[m, 0]) if callable(tone) else tone[0] + (tone[1] - tone[0]) * rng.random(n)[m]
        tones = np.clip(tones + rng.normal(0, own * 0.5, b), 0, 0.999)
        ok = ground.ear(q.reshape(-1, 3)).reshape(b, rows).min(1) > 0.08  # none lies across an ear
        return self.strew(q[ok], nn[ok], (fat[m] * rng.uniform(0.7, 1.25, b))[ok], tones[ok], both, roll, root, far)

    def nap(self, ground, roots, flow, long, wide=0.02, rise=0.42, stray=0.30, tone=(0.1, 0.8), roll=0.5, mid=0.45, far=0.08):
        """Cropped hair: a single thin triangle for each, standing off the skin at `rise` radians. long = a number or a
        function of a root."""
        rng, n = self.rng, len(roots)
        size = (long(roots) if callable(long) else np.full(n, float(long))) * rng.uniform(0.65, 1.3, n)
        p = ground.settle(np.array(roots, float), 0.0)
        nn = ground.normal(p)
        d = np.asarray(flow(p), float)
        d = unit(d - nn * (d * nn).sum(1, keepdims=True))
        a = rng.normal(0, stray, n)[:, None]
        d = d * np.cos(a) + np.cross(nn, d) * np.sin(a)
        a = np.clip(rng.normal(rise, 0.16, n), 0.12, 1.3)[:, None]
        way = d * np.cos(a) + nn * np.sin(a)
        lines = np.stack([p - 0.015 * nn, p + way * size[:, None]], 1)
        tones = rng.uniform(*tone, n)
        return self.strew(lines, np.repeat(nn[:, None], 2, 1), wide * rng.uniform(0.75, 1.25, n), tones, False, roll, 1.0, far, mid, 0.32)

    # ---- what oven.py asks for ----

    def _all(self):
        """Vertices, faces at three levels and the rest, with a sheet-sized scrap that keeps the texels together."""
        V, M, U, T, lods, start = [], [], [], [], [[], [], []], 0
        rng = np.random.default_rng(5)
        for v, m, uv, t, fine, coarse, both, mid, far in self.made:
            n, k = v.shape[:2]
            base = start + np.arange(n)[:, None, None] * k
            some = rng.random(n)
            for level, f in enumerate((fine[None] + base, (coarse[None] + base)[some < mid], (coarse[None] + base)[some < far])):
                f = f.reshape(-1, 3)
                lods[level] += [f, f[:, ::-1]] if both else [f]
            V.append(v.reshape(-1, 3)), M.append(m.reshape(-1, 3)), U.append(uv.reshape(-1, 2)), T.append(t.reshape(-1, 4))
            start += n * k
        c = np.repeat(V[0][:1], 4, 0)
        V.append(c), M.append(np.repeat(M[0][:1], 4, 0)), T.append(np.repeat(T[0][:1], 4, 0))
        U.append(np.array([(0, 0), (WIDE, 0), (WIDE, LONG), (0, LONG)], float))
        s = start
        heads = np.array(sorted({int(x) for f in lods[0] for x in f[:, 0]}))
        scrap = np.r_[[(s, s + 1, s + 2), (s, s + 2, s + 3)], np.stack([np.full(len(heads), s), heads, heads], 1)]
        return np.concatenate(V), unit(np.concatenate(M)), np.concatenate(U), np.concatenate(T), [np.concatenate(l) for l in lods], scrap

    @property
    def solid(self):
        lo = self.made[0][0].reshape(-1, 3).min(0) - 0.2
        a = cp.full((4, 4, 4), 2, "f4")
        a[0, 0, 0] = -1e-3  # nothing to speak of, but not empty
        return a, lo, 0.06

    def surface(self, base=False, step=1, soften=0):
        v, n, _, _, lods, _ = self._all()
        return v, lods[0], n, None

    def material(self, p):
        return np.full(len(p), self.mat, object)

    def mesh(self, p):
        p.v, p.n, p.uv, p.t, self.lods, scrap = self._all()
        p.f = np.r_[self.lods[0], scrap]
        self.own, self.scrap = p.uv.copy(), scrap[:2]

    def bake(self, p, whole, size, maps):
        import oven

        corner, m, tri, bary = self._sheet(p, size)
        y, x = np.nonzero(tri >= 0)
        q = (self.own[self.scrap[tri[y, x]]] * bary[y, x][:, :, None]).sum(1)
        c = np.clip(q[:, 0] / WIDE * COLUMNS, 0, COLUMNS - 1e-3)
        s, t = c % 1, np.clip(q[:, 1] / LONG, 0, 1)
        k = np.floor(c)
        # every blade carries a few hairs, each of its own lightness and hue, dark at the root and in the gaps between them
        k_ = k.astype(int)
        at = np.clip(s * FINE + 0.45 * noise(np.stack([k * 5.1, t * 0.5, k], 1), 0.16, 4), 0, FINE - 1e-3)
        j, u = at.astype(int), at % 1
        rng = np.random.default_rng(8)
        light, hue = rng.uniform(0.74, 1.26, (COLUMNS, FINE)), rng.uniform(-1, 1, (COLUMNS, FINE)) * 0.6 + rng.uniform(-1, 1, (COLUMNS, 1)) * 0.4
        fine = noise(np.stack([s * 1.0 + k * 7.3, t * 0.12, k * 3.1], 1), 0.13, 3)
        tone = (0.55 + 0.9 * (k + 0.5) / COLUMNS) * light[k_, j]
        tone = tone * np.interp(t, [0, 0.15, 0.5, 1], [0.42, 0.58, 0.96, 1.15]) * (1 + 0.16 * fine) * (1 - 0.40 * np.abs(2 * u - 1) ** 3)
        Y, X = y + corner[1], x + corner[0]
        maps["normal"][Y, X] = np.stack([np.clip(0.35 * (2 * s - 1) + 0.35 * (2 * u - 1), -0.8, 0.8), 0 * s], 1)
        maps["ao"][Y, X] = np.interp(t, [0, 0.35, 1], [0.45, 0.9, 1.0])
        maps["edge"][Y, X] = -0.88  # tells the shader that these are strands
        maps["bulge"][Y, X] = 0
        maps["tint"][Y, X] = np.clip(self.deep * np.maximum(tone[:, None] * (1 + hue[k_, j][:, None] * np.array((0.13, 0.0, -0.15))), 0.12), 0, 1.95)
        maps["slot"][Y, X] = oven.SLOTS.index(self.mat)
        if self.dye:  # eyelashes: dark and dull, against the light a glossy one turns white
            maps["normal"][Y, X], maps["edge"][Y, X], maps["ao"][Y, X] = 0, 0, 0.35
            maps["tint"][Y, X] = np.asarray(self.dye)
        maps["mask"][Y, X] = True
        # the scrap has done its work
        p.f, p.lods = self.lods[0], self.lods
        return len(y)

    def _sheet(self, p, size):
        import oven

        uv = p.uv[-4:]
        corner = np.maximum(np.floor(uv.min(0) * size).astype(int) - 12, 0)
        far = np.minimum(np.ceil(uv.max(0) * size).astype(int) + 12, size)
        m = int((far - corner).max())
        tri, bary = np.full((m, m), -1, np.int64), np.zeros((m, m, 3))
        oven.raster((p.uv * size - corner) / m, self.scrap.astype(np.int64), m, tri, bary)
        return corner, m, tri, bary


# ---- heads of hair -----------------------------------------------------------------------------------------

def tied(head, shell, comb, line, name="helmet_locks", seed=41, near=1.0, many=1.0, where=None, fine=1.0, calm=1.0):
    """Hair combed back to a knot: fine strands over the shell, a hairline that wanders and thins out into short hairs of
    its own, and a few strands that have come loose. where(p) = 1 where it can be seen; fine = how wide the strands are;
    calm = how much they differ in tone."""
    b = Blades(name, seed=seed)
    ground, rng = Ground(head, shell, soft=0.09), b.rng
    e = lambda p: within_hair(p, line) + 0.24 * noise(p, 0.55, 61) + 0.14 * noise(p, 0.17, 62)
    away = lambda p: np.linalg.norm(p - comb.knot, axis=1)
    seen = where or (lambda p: np.ones(len(p)))
    tones = (0.475 - 0.375 * calm, 0.475 + 0.375 * calm)
    main = ground.roots(int(330 * many / fine), lambda p: seen(p) * (e(p) > 0.22) * (away(p) > near), rng)
    b.comb(ground, main, comb.flow, lambda p: np.clip(away(p) - 0.55 * near, 0.5, 1.5), 0.058 * fine, lift=(0.015, 0.075), tip=(0.0, 0.03), clump=4, spread=0.15, stray=0.08, rows=4 if fine == 1 else 3, roll=0.25, tone=tones, own=0.5 * calm, vary=(0.6, 1.25))
    # two rows of short thin hairs over the step where the solid hair begins: one from the skin before it, one on it
    edge = ground.roots(int(560 * many), lambda p: seen(p) * smooth(e(p), -0.30, 0.02) * (e(p) < 0.16), rng)
    b.comb(ground, edge, comb.flow, 0.62, lambda p: 0.0085 + 0.0065 * smooth(e(p), -0.20, 0.10), lift=(0.012, 0.05), tip=(0.0, 0.05), clump=2, spread=0.06, stray=0.20, curl=0.35, rows=3, roll=0.2, tone=(0.05, 0.65), own=0.5, vary=(0.5, 1.4))
    edge = ground.roots(int(400 * many), lambda p: seen(p) * (e(p) > 0.10) * (e(p) < 0.62), rng)
    b.comb(ground, edge, comb.flow, 0.95, 0.019, lift=(0.02, 0.06), tip=(0.0, 0.04), clump=3, spread=0.10, stray=0.14, curl=0.25, rows=3, roll=0.2, tone=tones, own=0.5 * calm, vary=(0.55, 1.3))
    baby = ground.roots(int(130 * many), lambda p: seen(p) * smooth(e(p), -0.60, -0.10) * (e(p) < 0.10), rng)
    b.comb(ground, baby, comb.flow, 0.36, 0.0085, lift=(0.008, 0.04), tip=(0.0, 0.07), clump=1, stray=0.6, curl=0.9, rows=3, roll=0.2, tone=(0.3, 0.8), vary=(0.5, 1.5), far=0.0)
    loose = ground.roots(int(26 * many), lambda p: seen(p) * (e(p) > -0.1) * (away(p) > near), rng)
    b.comb(ground, loose, comb.flow, 1.4, 0.020, lift=(0.08, 0.20), tip=(0.02, 0.2), clump=1, stray=0.45, curl=0.9, tone=(0.4, 0.8), both=True)
    return b


def edges(head, shell, comb, line, name="helmet_locks", seed=41, many=1.0, long=0.30):
    """For hair that is plaited to the skull: only the short, curled hairs at its edge, too short to be caught, and the
    fuzz on the rows."""
    b = Blades(name, seed=seed)
    ground, rng = Ground(head, shell, soft=0.06), b.rng
    e = lambda p: within_hair(p, line) + 0.30 * noise(p, 0.55, 61) + 0.16 * noise(p, 0.17, 62)
    p = ground.roots(int(700 * many), lambda p: smooth(e(p), -0.30, 0.05) * (e(p) < 0.40), rng)
    b.comb(ground, p, comb.flow, long, 0.0085, lift=(0.008, 0.035), tip=(0.0, 0.05), clump=2, spread=0.05, stray=0.45, curl=0.8, rows=3, roll=0.2, tone=(0.1, 0.7), own=0.5, vary=(0.5, 1.4), far=0.0)
    p = ground.roots(int(300 * many), lambda p: 1.0 * (e(p) > 0.3), rng)
    b.comb(ground, p, comb.flow, long, 0.0075, lift=(0.01, 0.06), tip=(0.0, 0.08), clump=1, stray=0.9, curl=1.2, rows=3, tone=(0.2, 0.9), both=True, vary=(0.5, 1.5), far=0.0)
    return b


def knot(b, shell, at, w, r, seed=5):
    """Locks wound round a bun that sticks out along w."""
    ground, rng = Ground(None, shell, soft=0.05), b.rng
    at, w = np.array(at, float), unit(np.array(w, float))

    def flow(p):
        n = unit(p - at)
        return unit(np.cross(w, n) + 1e-6) + 0.55 * (w - n * (n @ w)[:, None])

    where = lambda p: ((p - at) @ w > -0.45 * r) * (np.linalg.norm(p - at, axis=1) < 1.5 * r) * 1.0
    b.comb(ground, ground.roots(110, where, rng, middle=at, reach=1.6 * r), flow, 1.25 * r, 0.062, lift=(0.015, 0.09), tip=(0.0, 0.04), clump=4, spread=0.15, stray=0.14, rows=4, tone=(0.1, 0.9), own=0.5, vary=(0.6, 1.2))
    b.comb(ground, ground.roots(12, where, rng, middle=at, reach=1.6 * r), flow, 0.9 * r, 0.020, lift=(0.08, 0.2), tip=(0.12, 0.4), clump=1, stray=0.6, curl=1.0, tone=(0.5, 0.95), both=True)
    return b


def tail(b, shell, points, seed=5, many=110):
    """Locks that hang along the middle line of a pony tail, looser towards its end."""
    ground, rng = Ground(None, shell, soft=0.06), b.rng
    c = np.array(points, float)
    t = np.linspace(0, 1, len(c))
    c = np.stack([np.interp(np.linspace(0, 1, 60), t, c[:, k]) for k in range(3)], 1)
    d = unit(np.gradient(c, axis=0))
    near = lambda p: np.linalg.norm(p[:, None] - c[None], axis=2).argmin(1)
    flow = lambda p: d[near(p)]
    k = rng.random(4 * many) ** 1.2 * 0.8
    i = (k * 59).astype(int)
    p = ground.settle(c[i] + unit(rng.normal(size=(len(i), 3)) * (1, 1, 0.3)) * 0.7, 0.0, 9)
    p = p[np.abs(ground(p)) < 0.05][:many]
    b.comb(ground, p, flow, lambda p: 1.5 + 0.5 * rng.random(len(p)), 0.062, lift=(0.02, 0.11), tip=(0.0, 0.12), clump=5, spread=0.18, stray=0.12, curl=0.35, rows=4, tone=(0.08, 0.9), own=0.5, vary=(0.6, 1.2))
    # the end: thin points of uneven length instead of a cut
    n = 170
    root = c[rng.integers(38, 56, n)] + rng.normal(0, 0.24, (n, 3)) * (1, 1, 0.5)
    way = unit(d[-1] + rng.normal(0, 0.16, (n, 3)) + (0, -0.05, -0.2))
    size = rng.uniform(0.7, 1.7, n)
    lines = np.stack([root + way * (s * size)[:, None] + (c[-1] - root) * (0.35 * s) * (1, 1, 0) for s in np.linspace(0, 1, 5)], 1)
    out = np.repeat(unit((root - c[-1]) * (1, 1, 0) + (0, 0.05, 0) + rng.normal(0, 0.1, (n, 3)))[:, None], 5, 1)
    return b.strew(lines, out, rng.uniform(0.030, 0.065, n), rng.random(n) * 0.75 + 0.12, both=True, roll=0.6)


def braid(b, shell, lines, end, seed=5, many=250):
    """Hairs along the three strands of a braid (gear.braid) and a loose brush below its band. end = where the band sits and
    the way the brush hangs."""
    ground, rng = Ground(None, shell, soft=0.04), b.rng
    c = np.concatenate(lines)
    d = np.concatenate([unit(np.gradient(l, axis=0)) for l in lines])
    tree = cKDTree(c)
    flow = lambda p: d[tree.query(p)[1]]
    k = rng.integers(0, len(c), 5 * many)
    p = ground.settle(c[k] + unit(rng.normal(size=(len(k), 3))) * 0.35, 0.0, 9)
    p = p[np.abs(ground(p)) < 0.04][:many]
    b.comb(ground, p, flow, 0.75, 0.036, lift=(0.008, 0.05), tip=(-0.02, 0.02), clump=4, spread=0.10, stray=0.08, rows=4, tone=(0.1, 0.9), own=0.5, vary=(0.6, 1.2))
    b.comb(ground, p[: many // 5], flow, 0.5, 0.010, lift=(0.03, 0.10), tip=(0.03, 0.14), clump=1, stray=0.5, curl=0.8, rows=3, tone=(0.4, 0.95), both=True)
    at, way = np.array(end[0], float), unit(np.array(end[1], float))
    n = 150
    root = at + rng.normal(0, 0.075, (n, 3))
    go = unit(way + rng.normal(0, 0.17, (n, 3)))
    size = rng.uniform(0.5, 1.15, n)
    lines = np.stack([root + go * (s * size)[:, None] - (go - way) * (0.4 * s * s * size)[:, None] for s in np.linspace(0, 1, 5)], 1)
    out = np.repeat(unit((root - at) + 0.25 * (go - way) + (0, 0.03, 0))[:, None], 5, 1)
    return b.strew(lines, out, rng.uniform(0.022, 0.045, n), rng.random(n) * 0.75 + 0.15, both=True, roll=0.6)


def curls(b, shell, at, r, many=420, size=(0.10, 0.20), long=(0.55, 1.1), wide=(0.020, 0.040), where=None, seed=5):
    """Locks that wind like springs and stand off a knot of curly hair in every direction."""
    ground, rng = Ground(None, shell, soft=0.05), b.rng
    at = np.array(at, float)
    p = ground.settle(at + unit(rng.normal(size=(3 * many, 3))) * r, -0.05, 9)
    p = p[np.linalg.norm(p - at, axis=1) < 1.6 * r]
    p = p[where(p) > 0.5][:many] if where else p[:many]
    n, rows = len(p), 9
    out = ground.normal(p)
    a = unit(np.cross(out, rng.normal(size=(n, 3))))  # each lies over the knot first, then turns outwards
    c = np.cross(out, a)
    s = np.linspace(0, 1, rows)[None, :, None]
    l, w = rng.uniform(*long, n)[:, None, None], rng.uniform(*size, n)[:, None, None]
    turns, phase = rng.uniform(1.0, 1.9, n)[:, None, None] * rng.choice([-1, 1], n)[:, None, None], rng.uniform(0, 6.28, n)[:, None, None]
    line = p[:, None] + a[:, None] * l * s * 0.75 + out[:, None] * (0.10 + 0.30 * l * s**1.5)
    f = 2 * np.pi * turns * s + phase
    line = line + (c[:, None] * np.cos(f) + out[:, None] * np.sin(f)) * w * np.minimum(3 * s, 1) - np.array((0, 0, 1.0)) * 0.12 * s**2
    face = unit(np.repeat(out[:, None], rows, 1) + 0.9 * (c[:, None] * np.cos(f) + out[:, None] * np.sin(f)))
    b.strew(line, face, rng.uniform(*wide, n), rng.random(n) * 0.85 + 0.05, both=True, roll=0.3, root=0.8)
    return b


def hanging(b, shell, lines, many=420, long=1.5, wide=0.042, where=None):
    """Hairs that run down locks of long hair (gear.curtain), and the uneven ends of those locks."""
    ground, rng = Ground(None, shell, soft=0.06), b.rng
    c = np.concatenate(lines)
    d = np.concatenate([unit(np.gradient(l, axis=0)) for l in lines])
    tree = cKDTree(c)
    flow = lambda p: d[tree.query(p, 4)[1]].mean(1)
    seen = where or (lambda p: np.ones(len(p)))
    p = ground.roots(many, lambda p: seen(p) * (tree.query(p)[0] < 0.75), rng)
    b.comb(ground, p, flow, long, wide, lift=(0.012, 0.08), tip=(0.0, 0.06), clump=4, spread=0.13, stray=0.07, curl=0.25, rows=4, tone=(0.08, 0.88), own=0.5, vary=(0.6, 1.2))
    b.comb(ground, p[: many // 7], flow, long, 0.012, lift=(0.05, 0.16), tip=(0.03, 0.22), clump=1, stray=0.22, curl=0.7, rows=4, tone=(0.4, 0.85), both=True)
    s = np.linspace(0, 1, 4)[:, None]
    ends, out = [], []
    for l in lines:
        way, n = unit(l[-1] - l[-6]), unit(l[-4] * (1, 1, 0) - (0, 0.15, 0))
        for _ in range(6):
            q = l[-rng.integers(4, 12)] + rng.normal(0, 0.10, 3) * (1, 1, 0.5) + n * 0.05
            ends.append(q + unit(way + rng.normal(0, 0.15, 3)) * rng.uniform(0.7, 1.5) * s), out.append(np.repeat(n[None], 4, 0))
    return b.strew(np.array(ends), np.array(out), rng.uniform(0.018, 0.042, len(ends)), rng.random(len(ends)) * 0.7 + 0.1, both=True, roll=0.4)


def combed_over(head, shell, comb, low, name="helmet_locks", seed=43):
    """Long hair on top that falls to one side. low(p) = height above the edge of the long part."""
    b = Blades(name, seed=seed)
    ground, rng = Ground(head, shell, soft=0.09), b.rng
    flow = lambda p: comb.flow(p, away=True)
    b.comb(ground, ground.roots(540, lambda p: 1.0 * (low(p) > 0.15), rng), flow, lambda p: np.clip(0.55 + 0.9 * low(p), 0.6, 1.7), 0.030, lift=(0.02, 0.12), tip=(0.0, 0.05), clump=4, spread=0.13, stray=0.10, curl=0.22, rows=3, roll=0.25, tone=(0.08, 0.85), own=0.5, vary=(0.6, 1.25))
    # the short ends at the back of the head stand against the light and would glitter: darker ones
    tones = lambda lo, hi: lambda p: rng.uniform(lo, hi, len(p)) * (1 - 0.75 * smooth(p[:, 1], 0.6, 2.2))
    # the fringe and the ends at the side stand off a little
    b.comb(ground, ground.roots(200, lambda p: 1.0 * (low(p) > 0.05) * (low(p) < 0.6), rng), flow, 0.95, 0.022, lift=(0.05, 0.16), tip=(0.02, 0.12), clump=4, spread=0.14, stray=0.18, curl=0.4, rows=3, roll=0.3, tone=tones(0.05, 0.70), own=0.5, vary=(0.55, 1.35))
    b.comb(ground, ground.roots(170, lambda p: 1.0 * (low(p) > -0.10) * (low(p) < 0.22), rng), flow, 0.75, 0.016, lift=(0.012, 0.06), tip=(0.0, 0.06), clump=3, spread=0.10, stray=0.18, curl=0.3, rows=3, roll=0.25, tone=tones(0.0, 0.5), own=0.5, vary=(0.5, 1.4))
    # short hairs that grow out of the skin into the long ones, or the edge would be that of a wig
    into = lambda p: unit(np.stack([low(p + d) - low(p - d) for d in np.eye(3) * 0.05], 1))
    b.comb(ground, ground.roots(320, lambda p: smooth(low(p), -0.60, -0.05) * (low(p) < 0.03), rng), lambda p: unit(flow(p)) + 0.8 * into(p), 0.42, 0.011, lift=(0.012, 0.05), tip=(0.0, 0.05), clump=2, spread=0.08, stray=0.3, curl=0.4, rows=3, roll=0.25, tone=tones(0.0, 0.45), vary=(0.5, 1.4))
    b.comb(ground, ground.roots(24, lambda p: 1.0 * (low(p) > 0.3), rng), flow, 1.5, 0.018, lift=(0.10, 0.26), tip=(0.06, 0.30), clump=1, stray=0.4, curl=0.9, tone=(0.45, 0.8), both=True)
    return b


def crest(head, name="helmet_locks", tall=1.55, wide=0.62, seed=45):
    """A strip of stiff hair over the crown in three layers: short dark hair at its foot, the tufts, which lean back and are
    each drawn to a point, and thin ends that stand out from them."""
    b = Blades(name, seed=seed)
    ground, rng = Ground(head, soft=0.12), b.rng
    middle = np.array((0, -0.4, 34.6))
    ends = lambda a: np.interp(a, [-1, -0.5, 1.2, 1.8], [0.55, 1, 1, 0.5])

    def tufts(a, x, each, high, thin, spread, rows, tone, scatter, draw):
        a = a + rng.normal(0, 0.03, len(a))
        root = ground.settle(middle + np.stack([x, np.sin(a) * 3.9, np.cos(a) * 3.9], 1), -0.02, 9)
        n = ground.normal(root)
        back = unit(np.stack([0 * a, np.cos(a), -np.sin(a)], 1))
        lean = np.interp(a, [-1.0, -0.6, 0.3, 1.8], [0.25, 0.45, 0.85, 1.22]) + rng.normal(0, 0.10 + scatter, len(a)) * np.interp(a, [0, 1.2], [1, 0.5])
        size = tall * np.interp(a, [-1.0, -0.7, -0.1, 0.9, 1.8], [0.62, 0.95, 1.0, 0.72, 0.4]) * rng.uniform(0.66, 1.18, len(a)) * high
        way = unit(n * np.cos(lean)[:, None] + back * np.sin(lean)[:, None] + np.stack([x * 0.35 + rng.normal(0, 0.10 + scatter, len(a)), 0 * a, 0 * a], 1))
        m = np.repeat(np.arange(len(a)), each)
        k = len(m)
        off = back[m] * rng.uniform(-spread, spread, (k, 1)) + np.array((1, 0, 0)) * rng.uniform(-spread, spread, (k, 1))
        l = size[m] * rng.uniform(0.55, 1.12, k)
        s = np.linspace(0, 1, rows)[None, :, None]
        lines = (root[m] + off)[:, None] - 0.06 * n[m][:, None] + (way[m] * l[:, None])[:, None] * s + (back[m] * (l * 0.30)[:, None])[:, None] * s**2 - off[:, None] * draw * s**1.3
        lines = lines + rng.normal(0, 0.05 + 0.5 * scatter, (k, 1, 3)) * s**2
        # sides look sideways, the middle looks up and forward
        face = unit(np.stack([np.sign(x[m] + off[:, 0]) * (0.35 + np.abs(x[m] + off[:, 0]) * 2.2), 0 * l, 0 * l], 1) + 0.45 * n[m] - 0.35 * back[m])
        tones = np.clip(tone[0] + (tone[1] - tone[0]) * rng.random(len(a))[m] + rng.normal(0, 0.16, k), 0, 0.99)
        b.strew(lines, np.repeat(face[:, None], rows, 1), rng.uniform(*thin, k), tones, both=True, roll=0.5, root=0.85)

    n = 380
    a = rng.uniform(-1.08, 1.85, n)
    tufts(a, rng.uniform(-1, 1, n) * wide * 0.72 * ends(a), 1, 0.45, (0.018, 0.034), 0.05, 3, (0.0, 0.35), 0.10, 0.2)
    a = np.concatenate([np.linspace(-1.02, 1.75, 36) + k for k in (0, 0.04, 0, 0.04)])
    tufts(a, np.repeat([-1.0, -0.35, 0.35, 1.0], 36) * wide * 0.55 * ends(a) + rng.normal(0, 0.06, len(a)), 5, 1.0, (0.028, 0.058), 0.21, 4, (0.1, 0.85), 0.03, 0.7)
    n = 380
    a = rng.uniform(-1.02, 1.75, n)
    tufts(a, rng.uniform(-1, 1, n) * wide * 0.60 * ends(a), 1, 1.12, (0.012, 0.024), 0.10, 3, (0.35, 0.95), 0.10, 0.3)
    # its foot: hairs that lie back over the shaved skin beside it, fewer and fewer, or it would sit there like a brush
    turn = lambda p: np.arctan2(p[:, 1] + 0.4, p[:, 2] - 34.6)
    beside = lambda p: smooth(np.abs(p[:, 0]) + 0.10 * noise(p, 0.3, 64), wide * 1.30, wide * 0.80) * (np.abs(p[:, 0]) > 0.45 * wide * ends(turn(p))) * (turn(p) > -1.05) * (turn(p) < 1.85)
    way = lambda p: np.stack([0.55 * np.sign(p[:, 0]), np.cos(turn(p)), -np.sin(turn(p))], 1)
    b.comb(ground, ground.roots(330, beside, rng), way, 0.42, 0.016, lift=(0.03, 0.16), tip=(0.0, 0.14), clump=2, spread=0.07, stray=0.28, curl=0.3, rows=3, roll=0.3, tone=(0.0, 0.55), own=0.5, vary=(0.5, 1.4))
    return b


def wisp(b, ground, points, many=14, wide=0.013, spread=0.07, gap=0.05, tone=(0.2, 0.8), broad=2.6):
    """A few hairs that have come loose together and hang along points, clear of the ground. They grow out of it at the first."""
    rng = b.rng
    c, s = np.array(points, float), np.linspace(0, 1, 9)
    c[:1] = ground.settle(c[:1], 0.0)
    c = CubicSpline(np.linspace(0, 1, len(c)), c)
    n = ground.normal(c(s))
    along = unit(c(s, 1))
    side = unit(np.cross(along, n))
    off, high, bow, phase = rng.normal(0, spread, many), rng.uniform(0, 1.3 * spread, many), rng.normal(0, 0.6 * spread, many), rng.uniform(-0.5, 0.5, many)
    long, fat = rng.uniform(0.6, 1.05, many), np.where(np.arange(many) < many // 3, broad, 1.0)  # a few broad ones hold it together
    off[: many // 3] *= 0.4
    lines, out = [], []
    for k in range(many):
        t = np.clip(s * long[k], 0, 1)
        i = lambda a: np.stack([np.interp(t, s, a[:, j]) for j in range(3)], 1)
        w = (0.3 + 1.1 * np.sin(np.pi * np.minimum(t, 1) ** 0.8) * (1 - 0.55 * t))[:, None]  # loose in the middle, drawn together at the end
        q = c(t) + i(side) * off[k] * w + i(n) * high[k] * w + i(side) * (bow[k] * np.sin(np.pi * (1.6 * t + phase[k])) * t)[:, None]
        for _ in range(3):
            q = q + ground.normal(q) * np.maximum(gap * np.minimum(6 * t, 1) - ground(q), 0)[:, None]
        lines.append(q), out.append(unit(ground.normal(q) + rng.normal(0, 0.15, 3)))
    return b.strew(np.array(lines), np.array(out), wide * fat * rng.uniform(0.7, 1.3, many), rng.uniform(*tone, many), both=True, roll=0.4, root=0.8, far=0.2)


def cropped(head, name="helmet_nap", many=5000, sides=0.10, top=0.20, wide=0.015, seed=53, where=None, tone=(0.1, 0.9), piece=None):
    """The hair of a close cut, over the hairs painted on the scalp (faces.py): a fine nap that softens the outline of the
    head. sides, top = how long. where(p) = 1 where any may grow; piece = Blades to add it to."""
    b = piece or Blades(name, seed=seed)
    h, ground = head.look["buzz"], Ground(head, soft=0.05)
    ids = np.unique(head.grid[head.used])
    tree = cKDTree(head.p[ids])
    back = lambda p: head.p0[ids[tree.query(p)[1]]]  # the hairline is known on the sculpt as it was
    low, high = h.get("fade", (0.0, 0.5))

    def grows(p):
        k = smooth(hairline(back(p), h.get("line", head.sex)) + 0.16 * noise(p, 0.35, 31) + 0.08 * noise(p, 0.12, 32), low - 0.05, high)
        return k * (where(p) if where else 1.0)

    p = ground.roots(many, grows, b.rng)
    long = lambda p: (sides + (top - sides) * smooth(p[:, 2], 34.6, 37.4)) * (0.55 + 0.45 * grows(p))
    return b.nap(ground, p, lambda p: growth(p, h), long, wide, tone=tone)


def brows(head, name="helmet_brows", seed=49, many=400, long=0.25, wide=0.0115):
    """The hairs of the brows, over the painted ones (faces.py): the lower ones lean up, the upper ones down, and they meet
    along the middle."""
    b = Blades(name, seed=seed, density=1.0, deep=head.look.get("browtone", 1.0))
    ground, rng = Ground(head, soft=0.05), b.rng
    look = {**head.look, "brow": 0.9 * head.look.get("brow", 1.0)}
    ids = np.unique(head.grid[head.used & (head.kind == "head")])
    p = head.p0[ids]
    # the sculpt's own points are too far apart to carry a hair each: scatter between them
    ids = ids[(p[:, 1] < -2.6) & (np.abs(p[:, 2] - 35.0) < 1.2)]
    k = np.repeat(ids, 24)
    find = cKDTree(head.p0[ids])
    far, at = find.query(head.p0[k], 6)
    w = rng.dirichlet(np.ones(6) * 0.5, len(k))
    q, p = ((w[:, :, None] * a[ids[at]]).sum(1) for a in (head.p0, head.p))
    k = np.nonzero(browline(q, head.sex, look) > rng.random(len(q)))[0]
    k = rng.permutation(k)
    # evenly on both sides, whatever the sculpt's mesh does there
    taken = []
    for side in (-1, 1):
        mine = k[q[k, 0] * side > 0]
        got = []
        for i in mine:
            if len(got) == many // 2:
                break
            if not got or np.linalg.norm(q[got] - q[i], axis=1).min() > 0.021:
                got.append(i)
        taken += got
    q, p = q[taken], ground.settle(p[taken], 0.0, 4)
    n = len(q)
    way = browlie(q, head.sex, look)
    d, t = polyline(look.get("arch", BROW[head.sex]), np.stack([np.abs(q[:, 0]), q[:, 2]], 1))
    e = np.stack([np.abs(q[:, 0]), q[:, 2]], 1)
    line = np.array(look.get("arch", BROW[head.sex]), float)
    above = np.sign(e[:, 1] - np.interp(e[:, 0], line[:, 0], line[:, 1]))
    nn = ground.normal(p)
    way = unit(way - nn * (way * nn).sum(1, keepdims=True))
    turn = -above * np.radians(np.interp(t, [0, 0.3, 1], [6, 20, 10])) * np.sign(q[:, 0]) + rng.normal(0, 0.11, n)
    over = np.cross(nn, way)  # to the left of the hair, seen from outside
    way = way * np.cos(turn)[:, None] + over * np.sin(turn)[:, None]
    over = np.cross(nn, way)
    size = long * np.interp(t, [0, 0.2, 0.7, 1], [0.52, 0.9, 1.0, 0.72]) * rng.uniform(0.7, 1.2, n)
    bow = rng.normal(0, 0.10, n) - 0.12 * np.sign(q[:, 0])  # they all sag a little outwards
    s = np.linspace(0, 1, 4)
    lines = p[:, None] + (way * size[:, None])[:, None] * s[None, :, None] + (over * (bow * size)[:, None])[:, None] * s[None, :, None] ** 2
    high = np.interp(s, [0, 0.33, 0.67, 1], [-0.004, 0.020, 0.026, 0.016]) * rng.uniform(0.6, 1.5, n)[:, None]
    flat = ground.settle(lines.reshape(-1, 3), 0.0, 4)
    up = ground.normal(flat)
    lines = (flat + up * high.reshape(-1, 1)).reshape(n, 4, 3)
    return b.strew(lines, up.reshape(n, 4, 3), wide * rng.uniform(0.75, 1.25, n), rng.uniform(0.0, 0.55, n), False, 0.2, 0.9, far=0.5)


def moustache(head, b=None, name="helmet_moustache", many=200, long=0.44, wide=0.022, seed=47, clear=False, deep=1.0):
    """Hair on the upper lip, combed out to both sides. b = Blades to add it to. clear = combed down over the whole lip,
    the middle too, and cut a hair's breadth above its red."""
    b = b or Blades(name, seed=seed, density=1.2, deep=deep)
    ground, rng = Ground(head, soft=0.07), b.rng
    ids = np.unique(head.grid[head.used])
    tree = cKDTree(head.p[ids])
    back = lambda p: head.p0[ids[tree.query(p)[1]]]
    lip = lambda q: (np.abs(q[:, 0]) < 1.25) * (q[:, 1] < -3.6) * (q[:, 2] > 31.75)
    p = ground.roots(many, lambda p: smooth(beardline(back(p)), 0.02, 0.4) * lip(back(p)), rng, middle=(0, -4.8, 32.4), reach=1.8)
    over = lambda p: np.stack([np.sign(p[:, 0]) * (0.35 + 0.6 * np.abs(p[:, 0])), 0 * p[:, 0], 0 * p[:, 0] - 0.75], 1)
    if clear:
        lips = np.array(LIPS[head.sex][:6])
        over = lambda p: np.stack([0.95 * p[:, 0], 0 * p[:, 0], 0 * p[:, 0] - 0.85], 1)

        def size(p):
            q = back(p)
            x = np.abs(q[:, 0])
            room = q[:, 2] - np.interp(x, lips[:, 0], lips[:, 1]) - 0.04
            return np.clip(room * np.sqrt(1 + (0.95 * x / 0.85) ** 2) / 1.05 + 0.38 * smooth(x, 0.7, 1.1), 0.12, long)

        lip = lambda q: (np.abs(q[:, 0]) < 1.22) * (q[:, 1] < -3.6) * (q[:, 2] > np.interp(np.abs(q[:, 0]), lips[:, 0], lips[:, 1]) + 0.10)
        p = ground.roots(many, lambda p: smooth(beardline(back(p)) + 0.25 * (np.abs(p[:, 0]) < 0.4), 0.02, 0.3) * lip(back(p)), rng, middle=(0, -4.8, 32.4), reach=1.8)
        thin = lambda p: wide * (1 - 0.45 * smooth(np.abs(p[:, 0]), 0.55, 1.15))  # and finer towards its ends
        return b.comb(ground, p, over, size, thin, lift=(0.0, 0.055), tip=(0.0, 0.03), clump=3, spread=0.07, stray=0.12, curl=0.2, rows=4, tone=(0.1, 0.95), own=0.5, gather=0.2, vary=(0.7, 1.0))
    b.comb(ground, p, over, long, wide, lift=(0.03, 0.10), tip=(0.01, 0.09), clump=3, spread=0.10, stray=0.14, curl=0.2, rows=4, tone=(0.1, 0.95), own=0.5, gather=0.4, vary=(0.65, 1.2))
    return b


def beard(head, name="helmet_beard", seed=47, long=0.5, many=570):
    """A full beard and moustache in fine locks that lie forward and down and part from each other at their ends."""
    b = Blades(name, seed=seed, density=1.4)
    ground, rng = Ground(head, soft=0.07), b.rng
    back = lambda p: head.p0[near(p)]  # the beard's outline is known on the sculpt as it was
    ids = np.unique(head.grid[head.used])
    tree = cKDTree(head.p[ids])
    near = lambda p: ids[tree.query(p)[1]]
    chin = lambda p: np.exp(-(((p - (0, -4.4, 30.3)) / (1.3, 1.6, 1.0)) ** 2).sum(1))

    def flow(p):
        q = np.array((0, -5.0, 28.6)) - p
        return unit(q) * 0.55 + np.stack([np.sign(p[:, 0]) * 0.16, 0 * p[:, 0] - 0.12, 0 * p[:, 0] - 0.85], 1)

    lip = lambda q: (np.abs(q[:, 0]) < 1.25) * (q[:, 1] < -3.6) * (q[:, 2] > 31.75)
    line = lambda p: beardline(back(p)) - 9 * smooth(round_(back(p)), 74, 78)  # clear of the earlobe
    grown = lambda p: smooth(line(p), 0.02, 0.4) * (p[:, 2] > 29.0)  # not inside the gaiter
    p = ground.roots(many, lambda p: grown(p) * ~lip(back(p)), rng)
    b.comb(ground, p, flow, lambda p: long * (0.75 + 0.8 * chin(p)), 0.026, lift=(0.03, 0.12), tip=(0.01, 0.13), clump=3, spread=0.12, stray=0.20, curl=0.45, rows=4, tone=(0.05, 0.95), own=0.5, gather=0.45, vary=(0.65, 1.25))
    # more of it on the chin, or the skin shows there
    p = ground.roots(110, lambda p: grown(p) * ~lip(back(p)) * smooth(chin(p), 0.15, 0.6), rng)
    b.comb(ground, p, flow, long * 1.2, 0.028, lift=(0.05, 0.16), tip=(0.02, 0.16), clump=3, spread=0.12, stray=0.18, curl=0.4, rows=4, tone=(0.1, 0.95), own=0.5, gather=0.5, vary=(0.65, 1.25))
    moustache(head, b)
    # the soft edge towards cheek and neck: single short hairs that lie close
    p = ground.roots(260, lambda p: smooth(line(p), -0.20, 0.10) * (line(p) < 0.35) * ~lip(back(p)), rng)
    b.comb(ground, p, flow, 0.26, 0.013, lift=(0.01, 0.03), tip=(0.0, 0.04), clump=1, stray=0.35, curl=0.4, rows=3, tone=(0.2, 0.9), vary=(0.5, 1.3), far=0.0)
    return b
