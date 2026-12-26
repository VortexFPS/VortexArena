"""Drifter: a wanderer in cloth and leather. An open, cropped field jacket over a ribbed henley, a bump helmet with
goggles and a half mask, cargo trousers gathered into gaiters, laced boots."""

import os

import numpy as np

from body import Body, Limb
from forms import *
from gloves import axes, dot, dye_hands, gloves, march, unit
from preview import looks
from rig import Rig
from suit import GROW, SOFT, gradient, settle
import sculpt as SCULPT

SEX = "male"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
HIDE = lambda c: (c[:, 2] > 29.4) & (np.abs(c[:, 0]) < 6)
TITLE = "Drifter"
CLASS = "Light"
# coat, mark: waxed canvas. coat2: rust leather of the yoke. coat3: slate shells. nylon: near-black knit, webbing and
# lining. suit: charcoal twill of the trousers. leather: straps, gaiters, boots.
LOOK = looks({
    "coat": ("6A5F48", 0.86, 0.0), "mark": ("6A5F48", 0.86, 0.0), "coat2": ("4A2418", 0.7, 0.0), "coat3": ("3F444A", 0.42, 0.0), "accent": ("C8641E", 0.5, 0.0),
    "leather": ("33211A", 0.55, 0.0), "nylon": ("2E2F2C", 0.9, 0.0), "suit": ("45433C", 0.9, 0.0), "rubber": ("232323", 0.72, 0.0), "print": ("CFC9B8", 0.6, 0.0),
    "metal": ("55575A", 0.33, 0.9), "steel": ("9C9A94", 0.28, 0.95), "visor": ("4A2A0F", 0.1, 0.9), "glow": ("E08A3A", 0.4, 0.0)})
DRAFT = float(os.environ.get("DRAFT", 1))  # coarser cells while the big shapes are found


class Loose(Part):
    """The oven reduces a mesh until it strays too far from the sculpture. Cloth may stray further than armour: its
    distances are given a little shorter than they are, only for that measurement."""

    slack = 1.0

    def merged(self, base=False):
        a = super().merged(base)
        return a * self.slack if base else a


def P(name, lo, hi, h, weights, density=1.0):
    p = Loose(name, lo, hi, h * DRAFT, weights, density)
    p.slack = 0.72 if name.startswith("helmet") else 0.6
    return p


# ---------------------------------------------------------------- cloth forms
def rise(x, a, b):
    t = np.clip((np.asarray(x, float) - a) / (b - a), 0, 1)
    return t * t * (3 - 2 * t)


def wrinkle(p, folds):
    """Height of folds at points: each a ridge along a line with a hollow on both sides, pinched at its start and
    running out softly. A negative height is a crease."""
    q = cp.asarray(p, "f4")
    out = cp.zeros(len(q), "f4")
    for pts, amp, width in folds:
        c = curve(np.array(pts, float), 6)
        run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(c, axis=0), axis=1))]
        near = cp.nonzero(((q > g32(c.min(0) - 3.4 * width)) & (q < g32(c.max(0) + 3.4 * width))).all(1))[0]
        if not len(near):
            continue
        w = q[near]
        best, s = cp.full(len(w), 1e9, "f4"), cp.zeros(len(w), "f4")
        for u, v, r0, r1 in zip(c[:-1], c[1:], run[:-1] / run[-1], run[1:] / run[-1]):
            d = g32(v - u)
            k = cp.clip(((w - g32(u)) @ d) / float(d @ d + 1e-9), 0, 1)
            e = cp.linalg.norm(w - g32(u) - k[:, None] * d, axis=1)
            j = e < best
            best = cp.where(j, e, best)
            s = cp.where(j, r0 + k * (r1 - r0), s)
        t = cp.minimum(s / 0.2, 1) * cp.minimum((1 - s) / 0.45, 1)
        t = t * t * (3 - 2 * t)
        e = best / width / (0.75 + 0.5 * s)
        out[near] += amp * t * (cp.exp(-(e ** 1.6) * 1.2) - 0.35 * cp.exp(-(((e - 1.75) / 0.75) ** 2)))
    return cp.asnumpy(out)


class Form:
    """A cloth surface kept as a table of distances from a centre or an axis."""

    def field(self, grow=0.0):
        """Signed distance to the surface moved outwards by grow."""
        from cupyx.scipy.ndimage import map_coordinates

        t, s = cp.asarray(self.table, "f4"), cp.asarray(self.slope, "f4")

        def fn(x, y, z):
            r, i, j = self.where(*cp.broadcast_arrays(x, y, z))
            k = cp.stack([i, j])
            return (r - map_coordinates(t, k, order=1, mode="nearest")) * map_coordinates(s, k, order=1, mode="nearest") - grow

        return Field(fn, self.lo - abs(grow), self.hi + abs(grow))

    def cloth(self, outer=0.0, inner=-0.35):
        """The cloth between two distances from the surface."""
        return self.field(outer) & ~self.field(inner)

    def bounds(self, p):
        self.lo, self.hi = p.min(0) - 0.8, p.max(0) + 0.8


def fluted(limb, n, r=0.04, turn=0.0):
    """Grooves that run along a limb, n round it."""
    def fn(*p):
        t, f, o = limb._polar(*p)
        a = cp.arctan2(o, f) * (n / (2 * np.pi)) + turn
        return cp.abs(a - cp.floor(a) - 0.5) * (2 * np.pi / n) * cp.sqrt(f * f + o * o) - r

    return Field(fn)


def stripes(coord, pitch, r):
    """Lines at every pitch of a coordinate, r half wide."""
    def fn(*p):
        s = coord(*p) / pitch
        return cp.abs(s - cp.floor(s) - 0.5) * pitch - r

    return Field(fn)


class Husk(Form):
    """A smooth closed form through points, seen from a centre inside it."""

    def __init__(self, centre, points, folds=(), sym=True, clear=0.0, clip=None, smoothing=0.002, n=(361, 721)):
        from scipy.interpolate import RBFInterpolator

        self.c = np.array(centre, float)
        q = np.array(points, float)
        q = (np.vstack([q, q[q[:, 0] > 0.02] * (-1, 1, 1)]) if sym else q) - self.c
        r = np.linalg.norm(q, axis=1)
        rbf = RBFInterpolator(q / r[:, None], r, kernel="thin_plate_spline", smoothing=smoothing)
        nt, nf = self.n = n
        th, ph = np.meshgrid(np.linspace(0, np.pi, nt), np.linspace(-np.pi, np.pi, nf), indexing="ij")
        d = np.stack([np.sin(th) * np.cos(ph), np.sin(th) * np.sin(ph), np.cos(th)], -1).reshape(-1, 3)
        t = rbf(d)
        for _ in range(4 if clear else 0):  # never closer to the body than this
            p = self.c + d * t[:, None]
            s = B.at(p, 0.6)
            s = np.maximum(s, clip(p)) if clip else s
            t = t + np.clip(clear - s, 0, 0.6)
        if clear:
            from scipy.ndimage import gaussian_filter

            t = gaussian_filter(t.reshape(nt, nf), 3, mode=("nearest", "wrap")).ravel()
        self.table = t.reshape(nt, nf)
        if folds:
            both = [(self.cling(np.array(f, float) * (m, 1, 1)), a, w) for f, a, w in folds for m in ((1, -1) if sym else (1,))]
            self.table = (t + wrinkle(self.c + d * t[:, None], both)).reshape(nt, nf)
        t = self.table
        gt = np.gradient(t, np.pi / (nt - 1), axis=0)
        gf = np.gradient(t, 2 * np.pi / (nf - 1), axis=1) / np.maximum(np.sin(th), 0.02)
        self.slope = 1 / np.sqrt(1 + (gt * gt + np.minimum(gf * gf, 60)) / (t * t))
        self.bounds(self.c + d * t.reshape(-1, 1))

    def where(self, x, y, z):
        nt, nf = self.n
        x, y, z = (v - float(c) for v, c in zip((x, y, z), self.c))
        r = cp.sqrt(x * x + y * y + z * z) + 1e-6
        return r, cp.arccos(cp.clip(z / r, -1, 1)) * ((nt - 1) / np.pi), (cp.arctan2(y, x) + np.pi) * ((nf - 1) / (2 * np.pi))

    def cling(self, points, lift=0.0):
        """The points moved on to the surface, straight out from the centre."""
        from scipy.ndimage import map_coordinates

        q = np.atleast_2d(np.array(points, float)) - self.c
        d = q / np.linalg.norm(q, axis=1, keepdims=True)
        nt, nf = self.n
        r = map_coordinates(self.table, [np.arccos(d[:, 2]) * ((nt - 1) / np.pi), (np.arctan2(d[:, 1], d[:, 0]) + np.pi) * ((nf - 1) / (2 * np.pi))], order=1)
        return self.c + d * (r + lift)[:, None]

    def frame(self, point, lift=0.0, up=(0, 0, 1)):
        """A frame on the cloth where the ray to a point leaves it: w out, u as near to up as it goes."""
        o = self.cling([point])[0]
        d = (o - self.c) / np.linalg.norm(o - self.c)
        e = np.cross(d, up)
        e = e / np.linalg.norm(e) * 0.35
        g = np.cross(d, e)
        a, b, i, j = self.cling([o + e, o - e, o + g, o - g])
        n = np.cross(a - b, i - j)
        n = n * np.sign(n @ d) / np.linalg.norm(n)
        return Frame(o + n * lift, n, np.array(up, float) - (n @ np.array(up, float)) * n)


class Tube(Form):
    """Cloth round a limb. size: radius by (station, angle in degrees), given as arrays; `gap` instead lays it that far
    off the flesh, no further than `most` from the axis. `over` keeps it at least that far off the garment below;
    `tuck` lists stretches (from, to) along which it runs in under the garment's surface."""

    def __init__(self, limb, t0, t1, size=None, gap=None, most=9.0, folds=(), soft=1.0, blur=1.5, nt=260, na=361, over=None, tuck=()):
        from scipy.ndimage import gaussian_filter, zoom

        self.limb, self.t0, self.t1, self.n = limb, t0, t1, (nt, na)
        ts, an = np.linspace(t0, t1, nt), np.linspace(-180, 180, na)
        tt, aa = np.meshgrid(ts, an, indexing="ij")
        if gap is not None:
            kt, ka = np.linspace(t0, t1, 34), np.linspace(-180, 180, 37)
            soft = soft if isinstance(soft, tuple) else (soft, soft, t0, t1)
            one, two = (self.flesh(limb, kt, ka, k, most) for k in soft[:2])
            flesh = one + (two - one) * rise(kt, *soft[2:])[:, None]
            flesh = gaussian_filter(flesh, blur, mode=("nearest", "wrap"))
            from scipy.interpolate import RectBivariateSpline

            size = lambda t, a: np.minimum(RectBivariateSpline(kt, ka, flesh, kx=3, ky=3)(ts, an), most) + gap(t, a)
        self.table = size(tt, aa) * np.ones_like(tt)
        ray = limb.f * np.cos(np.radians(aa))[..., None] + limb.o * np.sin(np.radians(aa))[..., None]
        place = lambda: limb.a + limb.w * tt[..., None] + ray * self.table[..., None]
        if folds:
            put = [(np.array([self.at(t, a) for a, t in f]), h, w) for f, h, w in folds]
            self.table = self.table + wrinkle(place().reshape(-1, 3), put).reshape(nt, na)
        if over is not None:
            under = self.garment(limb, ts, an, 6.0)
            t = np.maximum(self.table, under + over)
            for u, v in tuck:
                k = rise((tt - u) / (v - u), 0, 1)
                t = t * (1 - k) + (under - 0.14) * k
            self.table = gaussian_filter(t, 2.5, mode=("nearest", "wrap"))
        t = self.table
        gt = np.gradient(t, (t1 - t0) / (nt - 1), axis=0)
        ga = np.gradient(t, 2 * np.pi / (na - 1), axis=1) / np.maximum(t, 0.3)
        self.slope = 1 / np.sqrt(1 + gt * gt + ga * ga)
        self.bounds(place().reshape(-1, 3))

    @staticmethod
    def garment(limb, ts, angles, most):
        """The distance from the axis to the outside of the garment."""
        from scipy.interpolate import RectBivariateSpline

        kt, ka = np.linspace(ts[0], ts[-1], 80), np.linspace(-180, 180, 73)
        r = Tube.flesh(limb, kt, ka, SOFT, most, GROW)
        ray = np.array([limb.ray(a) for a in ka])
        q = np.array([limb.axis(t) for t in kt])[:, None] + ray[None] * r[..., None]
        grid = B.level(SOFT)
        q = settle(grid, B.lo, cp.asarray(q.reshape(-1, 3), "f4"), GROW)
        n = cp.asnumpy(gradient(grid, B.lo, q)).reshape(len(kt), len(ka), 3)
        r = r + cp.asnumpy(WORN.shape(tuple(q.T))).reshape(r.shape) / np.maximum((n * ray[None]).sum(-1), 0.7)
        r = np.where(r < most - 0.02, r, 0)  # a ray that meets no cloth
        return RectBivariateSpline(kt, ka, r, kx=1, ky=1)(ts, angles)

    @staticmethod
    def flesh(limb, ts, angles, soft, most, level=0.0):
        """The skin's distance from the axis, no more than `most`."""
        r = np.arange(0, most + 0.1, 0.05)
        p = np.array([[limb.axis(t) + np.outer(r, limb.ray(a)) for a in angles] for t in ts])
        s = B.at(p.reshape(-1, 3), soft) - level
        s = (np.maximum(s, limb.clip(p.reshape(-1, 3))) if limb.clip else s).reshape(p.shape[:3])
        s[..., 0] = np.minimum(s[..., 0], -1e-3)
        out = s >= 0
        i = np.where(out.any(-1), out.argmax(-1), len(r) - 1)[..., None]
        lo, hi = np.take_along_axis(s, i - 1, -1)[..., 0], np.take_along_axis(s, i, -1)[..., 0]
        return np.minimum(r[i[..., 0] - 1] + 0.05 * np.clip(lo / np.minimum(lo - hi, -1e-6), 0, 1), most)

    def where(self, x, y, z):
        t, f, o = self.limb._polar(x, y, z)
        nt, na = self.n
        return cp.sqrt(f * f + o * o) + 1e-6, (t - self.t0) * ((nt - 1) / (self.t1 - self.t0)), (cp.arctan2(o, f) + np.pi) * ((na - 1) / (2 * np.pi))

    def at(self, t, a, lift=0.0):
        from scipy.ndimage import map_coordinates

        nt, na = self.n
        r = map_coordinates(self.table, [[(t - self.t0) * (nt - 1) / (self.t1 - self.t0)], [((a + 180) % 360) / 360 * (na - 1)]], order=1, mode="nearest")[0]
        return self.limb.axis(t) + self.limb.ray(a) * (r + lift)

    def frame(self, t, a, lift=0.0, turn=0.0):
        """A frame on the cloth: w out, u back along the limb, turned by some degrees."""
        d, e = self.at(t + 0.4, a) - self.at(t - 0.4, a), self.at(t, a + 8) - self.at(t, a - 8)
        n = np.cross(d, e)
        n *= np.sign(n @ self.limb.ray(a)) / np.linalg.norm(n)
        g = Frame(self.at(t, a) + n * lift, n, -d)
        c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))
        return Frame(g.o, g.w, g.u * c + g.v * s)

    def line(self, points, lift=0.0, n=6):
        """A smooth run of points (angle, station) on the cloth."""
        q = curve(np.array(points, float), n)
        return np.array([self.at(t, a, lift) for a, t in q])

    def ring(self, t, lift=0.0, slant=0.0, n=73):
        """A closed ring; slant shifts it by the cosine of the angle."""
        a = np.linspace(0, 360, n)
        return np.array([self.at(t + slant * np.cos(np.radians(x)), x, lift) for x in a])


def spread(points, scale=2.5):
    """A smooth function of (station, angle) through {(station, angle): value}."""
    from scipy.interpolate import RBFInterpolator

    k = lambda t, a: np.stack([np.asarray(t, float) / scale, np.cos(np.radians(a)), np.sin(np.radians(a))], -1)
    q = np.array([(t, a, v) for (t, a), v in points.items()], float)
    f = RBFInterpolator(k(q[:, 0], q[:, 1]), q[:, 2], kernel="thin_plate_spline", smoothing=0.002)
    return lambda t, a: f(k(t, a).reshape(-1, 3)).reshape(np.shape(t))


def after(limb, t0, slope=0.0, turn=0.0):
    """The part of a limb beyond a station; slope leans the cut, turn is the angle where it lies furthest out."""
    def fn(*p):
        t, f, o = limb._polar(*p)
        a = np.radians(turn)
        return t0 - t + slope * (f * float(np.cos(a)) + o * float(np.sin(a)))

    return Field(fn)


def flat(q, step=1):
    return q[::step]


# ---------------------------------------------------------------- the garment
def suit():
    """A dark ribbed henley with a buttoned placket, and loose cargo trousers of charcoal twill."""
    from suit import Cloth, around, inside, ramp

    c = Cloth("suit")
    U, A, T, S, X = F.upper, F.fore, F.thigh, F.shin, F.torso
    stroke = lambda chart, pts, r=0.0: chart.line(pts, r)
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    leg = Field(lambda x, y, z: z - 9.2)
    trunk = Field(lambda x, y, z: 12.6 - z) - arm
    ahead, behind = Field(lambda x, y, z: y - 0.6), Field(lambda x, y, z: 1.0 - y)
    fr, re = front(0.4), rear(0.8)

    def pull(limb, points, amp, width, on=0.8, fine=False):
        """One fold drawn by hand: a ridge along points (angle, station) with a hollow on either side, strongest near its start."""
        q = curve(np.array([p if len(p) == 3 else limb.on(p[1], p[0], 0.2, on) for p in points], float), 4)
        run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1))]
        a, b, at = g32(q[:-1]), g32(q[1:]), g32(run / run[-1])
        d = b - a
        size = (d * d).sum(1)
        lo, hi = q.min(0) - 3.2 * width, q.max(0) + 3.2 * width

        def lift(p, h):
            near = cp.nonzero((p[0] > lo[0]) & (p[0] < hi[0]) & (p[1] > lo[1]) & (p[1] < hi[1]) & (p[2] > lo[2]) & (p[2] < hi[2]))
            if not len(near[0]):
                return h
            v = cp.stack([k[near] for k in p], -1)[:, None] - a[None]
            t = cp.clip((v * d[None]).sum(2) / size[None], 0, 1)
            e = ((v - t[:, :, None] * d[None]) ** 2).sum(2)
            i = e.argmin(1)
            j = cp.arange(len(i))
            e, s = cp.sqrt(e[j, i]) / width, at[i] + t[j, i] * (at[i + 1] - at[i])
            k = cp.minimum(s / 0.24, 1) * cp.minimum((1 - s) / 0.55, 1)
            k = k * k * (3 - 2 * k)
            e = e / (0.75 + 0.5 * s)
            h = h.copy()
            h[near] += amp * k * (cp.exp(-(e ** 1.6) * 1.2) - 0.42 * cp.exp(-(((e - 1.75) / 0.75) ** 2)))
            return h

        if fine:
            c.ops.append(lambda p, h, m: (lift(p, h), m))
        else:
            c.shapes.append(lift)

    # the cut: trousers loose at hip, seat, thigh and calf; the shirt close
    hips = Field(lambda x, y, z: cp.maximum(z - 12.4, 1.5 - z)) - arm
    c.bulk(hips, 0.2, 1.2)
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(z - 11.6, 2.0 - z), 5.0 - x)) - arm, -0.16, 1.4)  # and slim at the sides
    # the cloth spans the seat: the middle is filled up to the height of either side, no further, and fades out towards the belt
    span = lambda p: cp.interp(cp.ascontiguousarray(p[2]), g32([3.0, 4.5, 6.0, 7.6, 8.4, 9.1, 10.2]), g32([0, 0.35, 0.55, 0.55, 0.4, 0.2, 0])) * cp.exp(-((p[0] / 0.42) ** 2)) * ramp(1.5 - p[1], 1.0)
    c.shapes.append(lambda p, h: h + span(p))
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(z - 4.6, -1.5 - z), 1.2 - y)) - arm, 0.45, 2.2)  # and hangs from it
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(z - 12.6, 8.8 - z), 0.5 - y)) - arm, 0.3, 1.6)
    c.bulk(leg & around(T, 9.0, T.length + 2), 0.2, 1.8)
    c.bulk(leg & around(S, -1, 5.0), 0.3, 1.6)
    c.bulk(Field(lambda x, y, z: z + 20.5), -0.32, 1.4)  # the foot stays inside the boot
    c.bulk(arm & around(U, 6.0, U.length + 0.6), 0.16, 1.4)
    c.bulk(trunk & Field(lambda x, y, z: cp.maximum(z - 17.6, 13.6 - z)), 0.2, 1.2)
    def skin(points, back=False):
        """Places on the cloth given by (x, z), seen from the front or from behind."""
        y = np.linspace(9 if back else -9, 1, 500)
        out = []
        for x, z in points:
            d = B.at(np.stack([np.full(500, float(x)), y, np.full(500, float(z))], 1), SOFT) - GROW
            out.append((x, y[int(np.argmax(d < 0))] + (0.2 if back else -0.2), z))
        return out

    # the pelvis: folds drawn from the crotch towards the hips, short gathers under the belt
    for q, amp, w in (
        ([(0.75, 5.1), (1.9, 5.3), (3.6, 6.1), (5.3, 7.6)], 0.34, 0.42),
        ([(0.7, 6.0), (1.7, 6.8), (3.1, 8.0), (4.7, 9.3)], 0.32, 0.4),
        ([(0.9, 7.2), (1.7, 8.4), (2.7, 9.7)], 0.24, 0.34),
        ([(1.1, 4.2), (2.4, 4.1), (4.1, 4.5), (5.8, 5.6)], 0.3, 0.42),
        ([(1.55, 11.9), (1.65, 10.8), (1.5, 9.4)], 0.2, 0.26),
        ([(4.1, 11.9), (4.5, 10.6), (5.2, 9.2)], 0.22, 0.3),
        ([(5.6, 11.6), (5.9, 10.2), (5.9, 8.6)], 0.2, 0.3)):
        pull(X, skin(q), amp, w)
    for q, amp, w in (
        ([(0.7, 5.4), (2.0, 5.0), (3.8, 5.2), (5.4, 6.4)], 0.3, 0.42),
        ([(4.9, 11.6), (5.3, 10.2), (5.4, 8.4)], 0.2, 0.3)):
        pull(X, skin(q, True), amp, w)
    # trousers: cloth drawn from the crotch over the thigh and from the knee upwards, squeezed behind the knee
    for q, amp, w in (
        ([(330, 7.3), (350, 8.3), (14, 9.8), (30, 11.4)], 0.34, 0.42),
        ([(292, 6.9), (312, 8.0), (335, 9.7), (352, 11.6)], 0.28, 0.38),
        ([(318, 4.6), (344, 4.9), (12, 5.6), (36, 6.7), (52, 8.0)], 0.30, 0.42),
        ([(62, 15.6), (44, 14.2), (22, 13.0), (358, 12.2)], 0.24, 0.46),
        ([(300, 15.8), (318, 14.3), (338, 13.2)], 0.2, 0.46),
        ([(78, 15.2), (74, 13.4), (62, 11.4), (50, 9.6)], 0.26, 0.42),
        ([(330, 15.0), (356, 14.5), (24, 14.9)], 0.13, 0.42),
        ([(236, 5.9), (212, 6.7), (186, 8.0), (164, 9.8)], 0.28, 0.44),
        ([(250, 7.4), (232, 8.8), (214, 10.6)], 0.22, 0.4),
        ([(0.4, 4.6, 5.4), (1.8, 5.2, 4.6), (3.6, 5.2, 4.4), (5.4, 4.2, 5.0)], 0.26, 0.4),
        ([(0.5, 4.6, 7.6), (2.0, 5.4, 6.6), (3.9, 5.0, 6.4), (5.8, 3.6, 7.4)], 0.2, 0.42),
        ([(6.6, 1.0, 9.4), (6.4, 2.8, 8.2), (5.4, 4.3, 7.2)], 0.2, 0.42),
        ([(120, 5.2), (138, 6.6), (152, 8.6)], 0.2, 0.42),
        ([(128, 13.9), (152, 13.45), (182, 13.3), (212, 13.5), (238, 14.0)], 0.32, 0.34),
        ([(140, 12.5), (166, 12.25), (196, 12.35), (222, 12.8)], 0.24, 0.34),
        ([(236, 12.9), (252, 12.0), (266, 10.6)], 0.2, 0.34),
        # squeezed between the two straps behind the knee
        ([(105, 16.3), (150, 15.95), (200, 16.05), (250, 16.5)], 0.26, 0.34),
        ([(250, 17.2), (215, 16.85), (170, 16.95), (125, 17.4)], 0.26, 0.34),
        ([(126, 12.9), (112, 11.8), (104, 10.3)], 0.2, 0.36)):
        pull(T, q, amp * 0.8, w)
    for q, amp, w in (
        ([(100, 0.7), (150, 0.35), (200, 0.45), (250, 0.8)], 0.22, 0.34),
        ([(40, 3.4), (80, 3.9), (120, 3.6)], 0.24, 0.36),
        ([(120, 5.0), (170, 5.4), (220, 5.0)], 0.26, 0.36),
        ([(210, 3.6), (260, 4.1), (310, 3.7)], 0.22, 0.36),
        ([(-40, 5.2), (10, 4.8), (60, 5.3)], 0.22, 0.36),
        ([(100, 7.0), (150, 7.6), (200, 7.2)], 0.2, 0.36)):
        pull(S, q, amp * 1.2, w)
    # the shirt: drawn from the armpit to the button, slack over the belt; the sleeve bunched at the elbow
    for q, amp, w in (
        ([(5.9, -2.6, 23.2), (4.4, -4.0, 22.2), (2.6, -4.4, 20.8)], 0.17, 0.4),
        ([(5.7, -2.2, 21.4), (4.2, -3.3, 19.9), (2.4, -3.8, 18.6)], 0.15, 0.38),
        ([(5.2, -2.0, 15.4), (3.4, -3.3, 15.9), (1.2, -3.8, 15.3)], 0.17, 0.36),
        ([(5.0, -2.0, 17.6), (3.2, -3.3, 17.2), (0.9, -3.8, 17.7)], 0.14, 0.34),
        ([(5.6, 3.6, 22.8), (4.0, 4.6, 21.4), (2.2, 4.6, 19.6)], 0.17, 0.42),
        ([(5.0, 2.6, 15.6), (3.0, 3.4, 16.2), (0.8, 3.5, 15.5)], 0.17, 0.38)):
        pull(X, q, amp, w)
    c.folds(arm & around(U, 5.8, 13), U.coil(-0.4), 0.26, 1.1, seed=4)
    c.folds(arm & around(U, -9, 3.0), U.coil(0.5), 0.18, 1.2, seed=3)
    c.folds(arm & around(A, 0.4, 5), A.coil(0.5), 0.2, 1.0, seed=5)

    def filled(p, h, most=0.1):
        """No pit where the hollows of neighbouring folds meet."""
        k = ramp((leg & around(T, -3, 16.2))(*p), 0.8)
        return h + k * (cp.where(h < 0, most * cp.tanh(h / most), h) - h)

    c.shapes.append(filled)
    c.bulk(Field(lambda x, y, z: cp.sqrt((x / 1.7) ** 2 + ((z - 7.6) / 2.4) ** 2) * 1.7 - 1.7) & Field(lambda x, y, z: y + 0.8), -0.3, 1.6)  # drawn flat in front
    drift = lambda x, y, z: (z * 0.6 + x * 0.8, y, x * 0.6 - z * 0.8)
    c.folds(leg & around(T, 3, 16), drift, 0.07, 2.6, seed=6)
    # knit: fine ribs up the shirt and round the sleeve, a smooth placket with three buttons, a neckband
    round_ = Field(lambda x, y, z: cp.arctan2(x, 0.8 - y) * (108 * 0.27 / (2 * np.pi)))

    def wale(x, y, z, flat=2.6, deep=0.3, r=3.0):
        """How far round a box with round corners: in front and behind the lines keep their distance up to the neck."""
        u, v = cp.abs(x), 0.8 - y
        k = cp.minimum(u, flat) + r * cp.arctan2(cp.maximum(u - flat, 0), cp.maximum(cp.abs(v) - deep, 1e-4)) + cp.clip(deep - cp.abs(v), 0, deep)
        return cp.where(v >= 0, k, 2 * (flat + deep) + np.pi * r - k)

    grid = B.level(SOFT)

    def hung(*q):
        """The lines keep their distance on the cloth as it hangs: counted on the body below they wander with every fold."""
        a = cp.stack([v.ravel() for v in cp.broadcast_arrays(*q)], 1)
        a = a + gradient(grid, B.lo, a) * c.shape(tuple(a.T))[:, None]
        return wale(*a.T).reshape(q[0].shape)

    c.ribs(trunk, Field(hung), 0.27, 0.04, 0.3, 0.5, "nylon", smooth=0.0)
    c.paint(trunk | arm, "nylon")
    c.ribs(arm, U.turn(), 0.27, 0.045, 0.3, 0.5, "nylon", smooth=0.0)
    c.seam(U.ringline(0.4, 0.0), 0.07, 0.07, None, arm)
    c.seam(U.ray_line(268), 0.07, 0.07, None, arm & around(U, -2, 12))
    c.ribs(arm & around(A, 8.2, A.length + 1), A.turn(), 0.34, 0.1, 0.25, 0.6, "nylon")
    slip = fr.poly([(0.62, 28), (0.62, 21.4), (0.4, 21.1), (-1, 21.1), (-1, 28)]) & ahead
    c.panel(slip, 0.08, mat="nylon", stitch=False, smooth=0.8)
    for z in (26.0, 24.2, 22.4):
        c.panel(fr.disc((0, z), 0.2) & ahead, 0.09, wall=0.06, mat="leather", stitch=False, smooth=1.0)
    c.ribs(Field(lambda x, y, z: cp.maximum(27.9 - z, cp.abs(x) - 4.5)), round_, 0.54, 0.1, 0.25, 0.6, "nylon")
    # hips: the middle seam and slanted pockets in front, a yoke, a pocket and the seat seam behind
    c.seam(stroke(fr, [(0, 12.6), (0, 4.0)]), 0.09, 0.08, None, ahead)
    c.seam(stroke(fr, curve([(2.1, 12.2), (3.0, 10.6), (4.6, 8.8)], 8)), 0.09, 0.085, None, ahead)
    c.seam(stroke(fr, curve([(2.4, 12.2), (3.3, 10.8), (4.9, 9.0)], 8)), 0.04, 0.06, None, ahead)
    yoke = curve([(0.0, 10.9), (1.8, 10.95), (3.4, 10.6), (5.0, 9.7), (6.0, 9.2)], 8)
    c.seam(stroke(re, yoke), 0.08, 0.075, None, behind)
    c.seam(stroke(re, yoke - (0, 0.28)), 0.04, 0.055, None, behind)
    c.seam(stroke(re, [(0, 13), (0, 4.0)]), 0.08, 0.075, None, behind)
    back_ = re.poly([(1.35, 9.7), (4.3, 9.5), (4.2, 6.5), (2.8, 5.8), (1.5, 6.4)], 0.1) & behind
    c.panel(back_, 0.1, pillow=0.05, stitch=False, smooth=0.5)
    c.panel(re.poly([(1.25, 10.0), (4.4, 9.8), (4.35, 8.7), (2.8, 8.2), (1.3, 8.8)], 0.06) & behind, 0.1, pillow=0.03, stitch=False, smooth=0.6)
    c.panel(re.disc((2.8, 8.65), 0.17) & behind, 0.08, wall=0.05, mat="metal", stitch=False, smooth=1.0)
    # legs: outer and inner seam, a doubled front, a doubled knee
    for limb, a, z in ((T, 94, (1.5, 14)), (T, 270, (6.6, 14)), (S, 94, (2.8, 15)), (S, 270, (2.8, 14))):
        c.seam(limb.ray_line(a), 0.075, 0.075, None, leg & around(limb, *z))
    k = T.chart(8)
    c.panel(leg & k.poly([(-1.9, 6.9), (2.4, 6.9), (2.6, 8), (2.5, 13.6), (-2.3, 13.6), (-2.4, 8)], 0.2), 0.1, pillow=0.04, mat="nylon", stitch=False, smooth=0.3)
    c.seam(stroke(S.chart(180), [(-2.4, 4.6), (0, 5.6), (2.4, 4.6)]), 0.08, 0.05, None, leg)
    return dye_hands(c, F, cloth="nylon", tips="leather")


WORN = suit()


# ---------------------------------------------------------------- the jacket
TRUNK = lambda p: np.abs(p[:, 0]) - 7.5
JACKET = Husk((0, 0.8, 21.0), [
    # under the hem, and the band that draws it in
    (0, -4.7, 14.3), (3.0, -4.75, 14.3), (5.3, -3.1, 14.3), (6.25, 0.1, 14.3), (5.3, 3.1, 14.3), (2.9, 4.5, 14.3), (0, 4.6, 14.3),
    (0, -4.9, 15.7), (3.0, -5.0, 15.7), (5.4, -3.3, 15.7), (6.35, 0.1, 15.7), (5.4, 3.3, 15.7), (3.0, 4.7, 15.7), (0, 4.75, 15.7),
    # it hangs over the band
    (0, -5.6, 17.4), (3.0, -6.0, 17.4), (6.0, -4.3, 17.4), (7.15, 0.1, 17.4), (6.45, 4.1, 17.4), (3.3, 5.9, 17.4), (0, 5.7, 17.4),
    (0, -5.7, 19.6), (3.0, -6.05, 19.6), (6.0, -4.4, 19.6), (7.3, 0.2, 19.6), (6.6, 4.6, 19.6), (3.4, 6.0, 19.6), (0, 5.8, 19.6),
    (0, -5.4, 22.3), (3.0, -5.9, 22.3), (6.0, -4.5, 22.3), (7.85, 0.4, 22.3), (7.0, 5.1, 22.3), (3.6, 6.3, 22.3), (0, 5.7, 22.3),
    # chest and shoulders
    (0, -4.3, 25.0), (3.0, -4.9, 25.0), (5.8, -4.1, 25.0), (8.0, 0.5, 25.0), (7.1, 5.1, 25.0), (3.6, 6.15, 25.0), (0, 5.5, 25.0),
    (0, -3.1, 27.0), (3.0, -3.5, 27.0), (5.4, -3.0, 27.0), (7.4, 0.8, 27.0), (6.3, 4.2, 27.0), (3.3, 5.2, 27.0), (0, 5.0, 27.0),
    (2.8, 1.2, 29.6), (4.4, 1.1, 29.15), (6.0, 0.9, 28.75), (5.0, -1.4, 28.4), (5.0, 3.0, 28.5), (3.0, -1.5, 28.9), (3.0, 3.4, 29.0), (1.4, 4.1, 28.9), (0, 4.4, 28.9), (0, 1.0, 30.6)],
    folds=[
        # drawn from the armpit across the chest, and down the side to the band
        ([(6.3, -4.0, 23.9), (5.2, -5.0, 23.1), (4.0, -5.9, 21.6), (3.4, -6.0, 20.0)], 0.26, 0.5),
        ([(6.6, -3.6, 22.6), (5.9, -4.5, 21.0), (5.0, -5.2, 19.0)], 0.24, 0.45),
        ([(7.4, -2.0, 21.8), (7.5, -1.6, 19.8), (7.2, -2.2, 17.8)], 0.22, 0.5),
        # the bag over the band
        ([(3.2, -5.9, 17.0), (4.6, -5.4, 17.6), (6.0, -4.4, 17.2), (7.2, -2.4, 17.7)], 0.3, 0.46),
        ([(7.5, 0.6, 17.3), (7.2, 2.8, 17.8), (6.0, 4.6, 17.2), (4.2, 5.6, 17.7)], 0.3, 0.48),
        ([(3.6, 5.8, 17.2), (2.2, 5.9, 17.8), (0.6, 5.7, 17.2)], 0.24, 0.42),
        ([(6.9, -3.0, 18.9), (7.6, -0.6, 18.4), (7.5, 1.6, 19.0)], 0.2, 0.42),
        # behind: from the armpit in and down
        ([(7.0, 4.0, 23.9), (5.8, 5.2, 22.6), (4.2, 5.9, 21.0), (2.8, 6.0, 19.2)], 0.26, 0.5),
        ([(7.4, 3.2, 22.2), (6.6, 4.6, 20.6), (5.2, 5.5, 18.9)], 0.24, 0.46)],
    clear=0.78, clip=TRUNK)
# the front edges by height; the left one carries the storm flap and reaches further in
EDGE_L = [(2.05, 29.6), (2.2, 28.0), (2.3, 26.0), (2.3, 23.0), (2.45, 20.0), (2.75, 17.2), (2.95, 14.0)]
EDGE_R = [(-2.05, 29.6), (-2.3, 28.0), (-2.6, 26.0), (-2.8, 23.0), (-3.0, 20.0), (-3.35, 17.2), (-3.55, 14.0)]
ahead = lambda y0=1.0: Field(lambda x, y, z: y - y0)
behind = lambda y0=1.0: Field(lambda x, y, z: y0 - y)
HEM = 14.9
ARMHOLE = (6.75, 1.0, 25.4), (0.985, 0.0, 0.17)  # the plane where the sleeve is set in


def opening(grow=0.0):
    l, r = curve(EDGE_L, 8), curve(EDGE_R, 8)
    f = front(1.0).poly([(2.05, 32.5)] + [tuple(q) for q in l] + [tuple(q) for q in r[::-1]] + [(-2.05, 32.5)])
    return f.grow(grow) if grow else f


def beyond_arm(shift=0.0, r=1.0):
    """The armhole: what lies past its plane, down to a rounded end under the arm."""
    o, n = np.array(ARMHOLE[0]), np.array(ARMHOLE[1]) / np.linalg.norm(ARMHOLE[1])
    k = float(o @ n) + shift

    def fn(x, y, z):
        a = k - (cp.abs(x) * float(n[0]) + y * float(n[1]) + z * float(n[2]))
        b = 22.4 + shift - z
        return cp.minimum(cp.maximum(a, b), -r) + cp.hypot(cp.maximum(a + r, 0), cp.maximum(b + r, 0))

    return Field(fn)


def neckline(grow=0.0):
    """What lies inside the collar; the jacket ends within its wall."""
    return COLLAR.field(grow - 0.26) & Field(lambda x, y, z: 27.7 - z)


def snap(p, g, r=0.17, mat="metal"):
    """A snap fastener."""
    l = p.layer(drum(g, r, -0.12, 0.08, taper=0.25), mat, 0.03)
    l.press(plane(g, 0.5).disc((0, 0), r * 0.42), 0.05, 0.04)
    return l


def ladder(p, g, w, h, mat="metal"):
    """A ladder-lock buckle for a strap that runs along the frame's up: two windows, a raised lip to pull it loose."""
    l = p.layer(slab(g, [(-w, -h + 0.1), (-w + 0.1, -h), (w - 0.1, -h), (w, -h + 0.1), (w * 0.94, h - 0.08), (w * 0.86, h), (-w * 0.86, h), (-w * 0.94, h - 0.08)], -0.16, 0.13), mat, 0.035)
    q = plane(g, 1.0)
    for s in (1, -1):
        l.press(q.rect((0, s * h * 0.42), w * 0.72, h * 0.2, 0.05), 0.2, 0.05, paint="nylon")
    p.layer(slab(Frame(g.point(0, h * 0.95, 0.1), g.w + g.u * 0.5, g.u), [(-w * 0.8, -0.1), (w * 0.8, -0.1), (w * 0.7, 0.16), (-w * 0.7, 0.16)], -0.1, 0.08), mat, 0.03)
    return l


def ringed(l, zone, *at, depth=0.05, r=0.02, wall=0.045):
    """Rows of stitching along the inside of a shape's edge."""
    for k in at:
        l.press(zone.grow(-k).ring(r), depth, wall)


def chest_jacket(side):
    """The body of the jacket: open in front, cropped at the waist, drawn in by a band, with a quilted yoke."""
    p = P("chest_jacket", (-8.8, -7.4, 14.2), (8.8, 7.2, 30.6), 0.042, "suit")
    fr, re = front(1.0), rear(1.0)
    keep = ~opening() & ~beyond_arm() & ~neckline() & Field(lambda x, y, z: HEM - z)
    l = p.layer(JACKET.cloth(0, -0.36) & keep, "coat", 0.1)
    l.paint(JACKET.field(-0.2), "nylon")
    # seams: a dart from the pocket down, side seams, two long seams behind
    for s in (1, -1):
        for d, r, k in ((0.0, 0.032, 0.1), (0.16, 0.02, 0.045)):
            l.press(fr.line([(s * (6.55 + d), 24.4), (s * (6.75 + d), 20.5), (s * (6.35 + d), 16.4)], r), k, 0.06)
            l.press(re.line(curve([(s * (4.7 + d), 24.8), (s * (4.45 + d), 21.0), (s * (3.6 + d), 16.4)], 6), r), k, 0.06)
    l.press(opening(0.2).ring(0.02) & Field(lambda x, y, z: x), 0.05, 0.045)  # stitching along the right edge
    # half the zip shows on that edge
    e = curve(EDGE_R, 8)
    e = e[(e[:, 1] < 25.2) & (e[:, 1] > 15.0)]
    t = p.layer(JACKET.cloth(-0.06, -0.24) & fr.poly([tuple(q - (0.4, 0)) for q in e] + [tuple(q + (0.3, 0)) for q in e[::-1]]), "nylon", 0.04)
    t.press(fr.line([tuple(q + (0.2, 0)) for q in e], 0.1) & stripes(lambda x, y, z: z, 0.24, 0.07), -0.07, 0.05, paint="metal")
    # the band at the waist: gathered at the sides, an adjuster in front of each
    zone = Field(lambda x, y, z: cp.maximum(HEM - 0.1 - z, z - 16.35))
    b = p.layer(JACKET.cloth(0.13, -0.2) & zone & ~opening(0.1), "coat", 0.08)
    for z in (HEM + 0.14, 16.1):
        b.press(Field(lambda x, y, z, k=z: cp.abs(z - k) - 0.02), 0.05, 0.045)
    b.press(stripes(lambda x, y, z: y + 0.15, 0.42, 0.05) & Field(lambda x, y, z: cp.maximum(cp.abs(y - 1.6) - 1.75, 4 - cp.abs(x))) & zone.grow(-0.25), 0.12, 0.16, detail=False)
    for s in (1, -1):
        k = flank(4.0)
        tab = k.poly([(-3.4, 15.15), (-0.7, 15.15), (-0.35, 15.6), (-0.7, 16.05), (-3.4, 16.05)], 0.06) & Field(lambda x, y, z, s=s: -s * x)
        m = p.layer(JACKET.cloth(0.3, 0.05) & tab, "coat", 0.06)
        ringed(m, tab, 0.13)
        snap(p, JACKET.frame((s * 6.2, -0.85, 15.6), 0.3), 0.16)
        snap(p, JACKET.frame((s * 6.2, -1.6, 15.6), 0.3), 0.16)
    # the yoke: channels of quilting over both shoulders
    f = fr.poly([(-9, 31), (9, 31), (9, 24.3), (6.0, 24.5), (4.1, 25.3), (2.6, 26.1), (-2.6, 26.1), (-4.1, 25.3), (-6.0, 24.5), (-9, 24.3)])
    r = re.poly([(-9, 31), (9, 31), (9, 24.6), (5.0, 25.0), (0, 24.4), (-5.0, 25.0), (-9, 24.6)])
    y = p.layer(JACKET.cloth(0.16, -0.15) & (f | r) & ~opening(0.25) & ~beyond_arm(-0.12) & ~neckline(0.12), "coat2", 0.07)
    y.press(stripes(lambda x, y, z: z + 0.3 * cp.sqrt(x * x + 0.6) + 0.2, 0.86, 0.03) & (f | r).grow(-0.42) & ~opening(0.7) & ~beyond_arm(-0.45), 0.11, 0.26, detail=False)
    y.press(((f | r).grow(-0.32) & ~opening(0.6) & ~beyond_arm(-0.35)).ring(0.03), 0.09, 0.1, detail=False)
    # a leather patch where the rifle's stock rests
    a = fr.poly([(-6.5, 27.6), (-4.4, 28.0), (-3.75, 27.3), (-3.6, 25.7), (-4.2, 24.75), (-6.3, 24.3)], 0.15)
    m = p.layer(JACKET.cloth(0.3, 0) & a & ~beyond_arm(-0.2), "leather", 0.06)
    ringed(m, a, 0.14, 0.26)
    # storm flap on the left edge, closed with snaps
    e = curve(EDGE_L, 8)
    e = e[(e[:, 1] < 25.6) & (e[:, 1] > 16.6)]
    a = fr.poly([tuple(q - (0.12, 0)) for q in e] + [tuple(q + (1.25, 0)) for q in e[::-1]], 0.15)
    m = p.layer(JACKET.cloth(0.34, -0.1) & a, "coat", 0.08)
    ringed(m, a, 0.14)
    for z in (24.6, 22.0, 19.4, 17.2):
        snap(p, JACKET.frame((float(np.interp(z, e[::-1, 1], e[::-1, 0])) + 0.55, -5, z), 0.33), 0.19)
    # lapels: the top corners turned back on the chest, dark lining outwards
    for s in (1, -1):
        e = curve(EDGE_L if s > 0 else EDGE_R, 8)
        at = lambda z: float(np.interp(z, e[::-1, 1], np.abs(e[::-1, 0])))
        q = [(at(28.4) + 0.2, 28.5), (3.3, 28.6), (4.5, 27.2), (4.35, 26.2), (3.6, 24.4), (at(22.6) - 0.1, 22.4), (at(24) - 0.12, 24.0), (at(26) - 0.12, 26.0)]
        a = fr.poly([(s * x, z) for x, z in q], 0.1)
        m = p.layer(JACKET.cloth(0.6, 0.14) & a & ~neckline(0.2), "nylon", 0.1)
        ringed(m, a, 0.16)
        snap(p, JACKET.frame((s * 4.0, -4, 26.85), 0.6), 0.17)
    return p


NECK = Limb(B, (0, 1.25, 27.0), (0, 1.25, 33.0), radius=3.5)
COLLAR = Tube(NECK, 0.0, 6.0, size=spread({
    (0.5, 0): 3.9, (0.5, 45): 4.4, (0.5, 90): 4.3, (0.5, 135): 3.3, (0.5, 180): 2.6, (0.5, 225): 3.3, (0.5, 270): 4.3, (0.5, 315): 4.4,
    (2.5, 0): 4.1, (2.5, 45): 4.3, (2.5, 90): 4.05, (2.5, 135): 3.7, (2.5, 180): 3.3, (2.5, 225): 3.7, (2.5, 270): 4.05, (2.5, 315): 4.3,
    (4.6, 0): 4.9, (4.6, 45): 4.9, (4.6, 90): 4.55, (4.6, 135): 4.3, (4.6, 180): 3.95, (4.6, 225): 4.3, (4.6, 270): 4.55, (4.6, 315): 4.9}))


def collar(side):
    """Stand-up collar: open at the throat, higher behind, rows of stitching outside, ribbed knit inside."""
    p = P("collar", (-5.8, -4.6, 27.4), (5.8, 6.2, 32.4), 0.036, {"spine4": 1})
    top_ = curve([(-4.5, 27.7), (-3.2, 27.95), (-2.4, 28.6), (-1.3, 29.6), (0.6, 30.5), (2.8, 30.85), (4.4, 30.95), (6.2, 30.95)], 8)
    rim = flank().poly([tuple(q) for q in top_] + [(6.5, 27.6), (-4.6, 27.6)])
    gap = front(1.0).poly([(-1.95, 27.0), (1.95, 27.0), (3.0, 30.4), (-3.0, 30.4)])  # its ends run out behind the lapels
    l = p.layer(COLLAR.cloth(0, -0.46) & rim & ~gap, "coat", 0.13)
    l.paint(COLLAR.field(-0.26), "nylon")
    within = COLLAR.field(-0.3)
    l.press(fluted(NECK, 84, 0.05) & within & rim.grow(-0.16), 0.08, 0.09, detail=False)
    for k in (0.2, 0.62, 1.04, 1.46):
        l.press(rim.grow(-k).ring(0.02) & ~COLLAR.field(-0.2), 0.05, 0.05)
    l.press(gap.grow(0.18).ring(0.02) & ~COLLAR.field(-0.2), 0.05, 0.05)
    return p


# ---------------------------------------------------------------- sleeves
SLEEVE = Limb(B, F.upper.axis(0.0), F.fore.axis(5.0), radius=2.9)  # one line from the shoulder to the middle of the forearm
SL = SLEEVE.length
ELBOW = 12.1
ARM = Tube(SLEEVE, -1.5, SL + 0.5, gap=spread({
    (0, 90): 1.0, (0, 0): 1.0, (0, 180): 1.0, (0, 270): 0.8, (4, 90): 0.95, (4, 0): 0.9, (4, 180): 0.95, (4, 270): 0.8, (8, 90): 0.8, (8, 0): 0.85, (8, 180): 0.9, (8, 270): 0.8,
    (12, 90): 1.0, (12, 0): 0.95, (12, 180): 0.9, (12, 270): 0.8, (15, 90): 0.75, (15, 0): 0.7, (15, 180): 0.7, (15, 270): 0.65, (18, 0): 0.6, (18, 180): 0.6}),
    most=3.35, soft=(1.0, 0.35, 6, 13), folds=[
        # pushed up: rolls stacked above and below the elbow, tilted against one another
        ([(-60, 9.6), (-10, 9.2), (40, 9.5), (90, 10.0), (130, 9.8)], 0.24, 0.52),
        ([(150, 9.0), (200, 9.3), (250, 9.8), (300, 9.4)], 0.24, 0.52),
        ([(60, 11.0), (110, 11.3), (160, 10.8), (210, 11.0), (250, 11.6)], 0.25, 0.52),
        ([(260, 11.0), (310, 11.4), (0, 10.9), (45, 10.7)], 0.25, 0.52),
        ([(-40, 13.0), (10, 12.6), (60, 13.0), (110, 13.6)], 0.24, 0.52),
        ([(120, 12.7), (170, 13.1), (230, 12.8), (290, 13.3)], 0.24, 0.52),
        ([(30, 14.5), (90, 14.8), (150, 14.3), (200, 14.6)], 0.24, 0.38),
        ([(210, 14.9), (270, 14.4), (330, 14.7), (380, 14.3)], 0.24, 0.38),
        # from the armpit out over the arm
        ([(300, 3.6), (330, 4.6), (10, 5.8), (40, 7.4)], 0.24, 0.46),
        ([(240, 3.6), (215, 4.8), (180, 6.2), (150, 7.6)], 0.24, 0.46)])


def spot(tube, middle, u, t, lift=0.0, turn=0.0):
    """A frame on a cloth tube at the place (u, t) of its limb's chart."""
    return tube.frame(t, middle + np.degrees(u / tube.limb.radius), lift, turn)


def station(limb):
    """How far along a limb, as a coordinate."""
    return lambda *q: limb._polar(*q)[0]


def down(limb, angle, r=0.024):
    """A line along a limb at an angle."""
    return limb.ray_line(angle).ring(r)


def pauldron(side):
    """The head of the sleeve. Left a quilted leather panel over the shoulder, right a light hard cap."""
    p = P("pauldron", (3.4, -4.6, 17.6), (14.6, 7.0, 30.4), 0.04, "suit")
    head = after(SLEEVE, 0.9, -0.42, 90)
    l = p.layer(ARM.cloth(0.0, -0.36) & head & ~after(SLEEVE, 6.7), "coat", 0.1)
    for k in (0.16, 0.32):
        l.press(head.grow(-k).ring(0.02), 0.05, 0.045)
    for a in (205, 211):
        l.press(down(SLEEVE, a), 0.07, 0.05)
    k = SLEEVE.chart(90)
    if side == "R":
        cap = k.poly([(-3.3, 0.0), (-2.2, -1.2), (2.2, -1.2), (3.3, 0.0), (3.1, 2.5), (1.9, 4.4), (-1.9, 4.4), (-3.1, 2.5)])
        p.layer(ARM.cloth(0.34, 0.0) & cap.grow(0.24), "rubber", 0.1)
        c = p.layer(ARM.cloth(0.66, 0.1) & cap, "coat3", 0.13)
        c.press(cap.grow(-0.4).ring(0.026), 0.1, 0.05, detail=False)
        for s in (1, -1):
            c.press(k.line([(s * 1.15, -0.8), (s * 1.15, 4.0)], 0.026), 0.1, 0.05, detail=False)
            g = spot(ARM, 90, s * 2.35, 0.55, 0.64)
            b = p.layer(drum(g, 0.24, -0.1, 0.1, taper=0.2), "metal", 0.03)
            b.press(plane(g, 0.6).disc((0, 0), 0.11), 0.08, 0.03, paint="void")
        m = p.layer(ARM.cloth(0.76, 0.5) & k.poly([(-0.72, -0.7), (0.72, -0.7), (0.72, 3.5), (0, 4.0), (-0.72, 3.5)]), "mark", 0.06)
        m.press(k.text("07", (0, 0.35), 0.85, 180, flip=True), 0.02, 0.03, paint="print")
    else:
        pad = k.poly([(-4.0, 0.4), (-2.6, -1.3), (2.6, -1.3), (4.0, 0.4), (3.5, 3.3), (0, 5.0), (-3.5, 3.3)], 0.3)
        c = p.layer(ARM.cloth(0.28, -0.1) & pad, "coat2", 0.1)
        c.press(stripes(station(SLEEVE), 0.86, 0.035) & pad.grow(-0.46), 0.13, 0.26, detail=False)
        c.press(pad.grow(-0.38).ring(0.03), 0.1, 0.1, detail=False)
        ringed(c, pad, 0.13)
    return p


def armband(side):
    """A webbing band round the sleeve with a panel in the team's colour."""
    p = P("armband", (6.5, -3.6, 15.4), (15.5, 6.0, 25.0), 0.036, "suit")
    on = after(SLEEVE, 6.15) & ~after(SLEEVE, 7.75)
    l = p.layer(ARM.cloth(0.16, -0.3) & on, "nylon", 0.06)
    l.press(on.grow(-0.16).ring(0.02), 0.05, 0.045)
    k = SLEEVE.chart(80)
    a = k.rect((0, 6.95), 2.3, 0.92, 0.15)
    m = p.layer(ARM.cloth(0.36, 0.0) & a, "mark", 0.07)
    ringed(m, a, 0.13)
    m.press(k.rect((-1.45, 6.95), 0.13, 0.5, 0.03) | k.rect((-1.0, 6.95), 0.13, 0.5, 0.03), 0.015, 0.03, paint="print")
    ladder(p, ARM.frame(6.95, 172, 0.24, 90), 0.62, 0.4)
    return p


def elbow(side):
    """The sleeve pushed up over the elbow: folds stacked above it, a stitched patch, a ribbed cuff below."""
    p = P("elbow", (8.6, -3.8, 11.6), (19.6, 5.6, 22.6), 0.04, "suit", 1.5)
    p.slack = 0.85  # its folds are the outline of the arm
    l = p.layer(ARM.cloth(0.0, -0.34) & after(SLEEVE, 7.3) & ~after(SLEEVE, 15.7), "coat", 0.1)
    for a in (205, 211):
        l.press(down(SLEEVE, a), 0.07, 0.05)
    l.press(after(SLEEVE, 15.5).ring(0.02), 0.05, 0.045)
    c = p.layer(ARM.cloth(-0.1, -0.5) & after(SLEEVE, 15.5) & ~after(SLEEVE, 17.0), "nylon", 0.1)
    c.press(fluted(SLEEVE, 34, 0.045), 0.11, 0.1, detail=False)
    k = SLEEVE.chart(118)
    a = k.poly([(-1.5, 10.4), (0, 9.9), (1.5, 10.4), (1.7, 12.2), (1.3, 14.0), (0, 14.6), (-1.3, 14.0), (-1.7, 12.2)], 0.2)
    m = p.layer(ARM.cloth(0.14, -0.1) & a, "leather", 0.07)
    ringed(m, a, 0.13, 0.25)
    return p


def bracer(side):
    """Left a wrist computer on a cuff, right a laced leather guard under a wrapped strap."""
    p = P("bracer", (14.4, -4.2, 7.6), (23.4, 4.6, 16.2), 0.032, {"forearm_L": 1})
    A = F.fore
    t = Tube(A, 3.0, 10.0, gap=lambda t, a: 0.36 + 0 * t, soft=0.3)
    if side == "R":
        on = after(A, 4.9) & ~after(A, 9.0)
        slot = down(A, 18, 0.13)
        l = p.layer(t.cloth(0.12, -0.3) & on & ~slot, "leather", 0.07)
        ringed(l, on & ~slot, 0.12)
        l.press(down(A, 95), 0.08, 0.05)
        l.press(stripes(station(A), 0.62, 0.03) & A.sector(110, 330) & on.grow(-0.75), 0.09, 0.12, detail=False)
        p.layer(t.cloth(-0.1, -0.34) & on.grow(-0.1) & down(A, 18, 0.4), "nylon", 0.04)  # the tongue under the laces
        ts = np.arange(5.95, 8.1, 0.42)
        hit = [[t.at(k, 18 + s * 20, 0.2) for s in (1, -1)] for k in ts]
        for i in range(len(ts)):
            for s in (0, 1):
                b = p.layer(drum(t.frame(ts[i], 18 + (20, -20)[s], 0.1), 0.12, -0.1, 0.06), "steel", 0.02)
                if i + 1 < len(ts):
                    m = t.at((ts[i] + ts[i + 1]) / 2, 18, 0.24 + 0.08 * s)
                    p.layer(tube(curve([hit[i][s], m, hit[i + 1][1 - s]], 5), 0.06), "rubber", 0.0)
        for q in (5.35, 8.55):
            z = after(A, q - 0.32) & ~after(A, q + 0.32)
            l = p.layer(t.cloth(0.3, 0.0) & z, "nylon", 0.05)
            l.press(z.grow(-0.1).ring(0.016), 0.04, 0.04)
            ladder(p, t.frame(q, 62, 0.36, 90), 0.4, 0.34)
    else:
        on = after(A, 4.9) & ~after(A, 8.7)
        l = p.layer(t.cloth(0.0, -0.3) & on, "nylon", 0.07)
        ringed(l, on, 0.12)
        for q in (5.5, 8.1):
            z = after(A, q - 0.3) & ~after(A, q + 0.3)
            p.layer(t.cloth(0.16, -0.1) & z, "leather", 0.05)
            ladder(p, t.frame(q, 190, 0.2, 90), 0.4, 0.32)
        g = t.frame(6.8, 62, 0.0)
        b = p.layer(box(Frame(g.point(0, 0, 0.2), g.w, g.u), 1.05, 1.5, 0.42, 0.14), "coat3", 0.07)
        k = plane(g, 1.6)
        b.press(box(Frame(g.point(0, 0, 0.32), g.w, g.u), 3, 3, 0.03), 0.09, 0.05)
        b.press(k.rect((0, 0.32), 0.88, 0.98, 0.1), -0.08, 0.06, detail=False)
        for x in (-0.5, 0.0, 0.5):
            c = p.layer(box(Frame(g.point(x, -1.04, 0.6), g.w, g.u), 0.17, 0.13, 0.12, 0.05), "accent" if x < 0 else "rubber", 0.03)
        for s in (1, -1):
            for u in (1.2, -1.2):
                p.bolt(b, Frame(g.point(s * 0.84, u * 1.08, 0.62), g.w, g.u), 0.09, "steel")
        c = p.layer(box(Frame(g.point(0, 0.32, 0.5), g.w, g.u), 0.72, 0.8, 0.24, 0.06), "visor", 0.03)
        lines = [k.line([(-0.5, u), (x, u)], 0.035) for u, x in ((0.85, 0.1), (0.66, 0.42), (0.47, -0.1))]
        c.press(union(*lines) | k.rect((0.0, -0.05), 0.5, 0.2, 0.03).ring(0.025) | k.line([(-0.4, -0.12), (-0.15, 0.02), (0.05, -0.1), (0.4, 0.06)], 0.025), 0.01, 0.02, paint="glow")
        q = [g.point(0.8, 1.35, 0.3), g.point(0.8, 1.75, 0.36), g.point(0.8, 2.5, 0.5)]
        p.layer(tube(np.array(q), 0.09), "rubber", 0.0)
    return p


# ---------------------------------------------------------------- the helmet
HEAD = {"head": 1}
SHELL = Husk((0, -0.4, 35.2), [
    (0, -5.05, 35.4), (0, -5.3, 36.5), (0, -5.05, 37.9), (0, -4.2, 39.1), (0, -2.6, 40.05), (0, -0.5, 40.4), (0, 1.7, 40.05), (0, 3.3, 38.9), (0, 4.25, 37.2), (0, 4.45, 35.3), (0, 4.2, 33.4), (0, 3.6, 32.0),
    (2.0, -4.75, 36.6), (1.9, -4.3, 38.2), (1.8, -2.4, 39.5), (1.9, -0.4, 39.85), (1.9, 1.8, 39.4), (1.9, 3.2, 38.0), (2.1, 3.9, 35.6), (2.0, 3.6, 33.2),
    (3.3, -3.2, 36.4), (3.15, -2.8, 38.0), (3.2, -0.4, 38.7), (3.15, 1.8, 38.1), (3.3, 2.9, 35.8), (3.0, 2.9, 33.4),
    (3.85, -1.4, 36.0), (3.95, 0.0, 36.2), (3.8, 1.4, 35.9), (3.8, -1.2, 37.3), (3.7, 1.2, 37.3), (3.6, 0.0, 34.0), (0, -4.2, 32.0), (2.6, -2.6, 32.0), (3.2, 0.0, 32.0)], smoothing=0.004)
CUT = [(-6, 36.55), (-4.4, 36.55), (-3.4, 36.45), (-2.5, 36.05), (-1.7, 35.75), (1.1, 35.75), (1.7, 35.4), (2.1, 34.6), (2.35, 33.7), (2.9, 33.25), (6, 33.15)]


def helmet_shell(side):
    """A bump helmet cut high over the ears: rails, a mount in front, a dial behind, velcro and a stripe on top."""
    p = P("helmet_shell", (-4.8, -6.2, 32.6), (4.8, 5.8, 41.2), 0.034, HEAD)
    zone = flank().poly(CUT + [(6, 42), (-6, 42)])
    l = p.layer(SHELL.cloth(0, -0.42) & zone, "coat3", 0.09)
    l.paint(SHELL.field(-0.25), "rubber")
    # panel lines: one round the crown, one down each side behind
    f, t = flank(), top()
    crown = Field(lambda x, y, z: cp.abs(x) - 2.35 + 0.05 * (y + 0.5) ** 2)
    l.press(crown.ring(0.028) & Field(lambda x, y, z: 36.4 - z), 0.1, 0.05, detail=False)
    l.press(f.line([(-4.8, 37.05), (-2.8, 37.0)], 0.026), 0.08, 0.05)
    for s in (1, -1):
        for y in (-1.5, -0.3, 0.9):  # vents
            l.press(t.line([(s * 1.55, y - 0.35), (s * 1.75, y + 0.35)], 0.17), 0.24, 0.07, paint="void", detail=False)
    p.layer(SHELL.cloth(0.1, -0.5) & (zone.grow(0.05) - zone.grow(-0.17)), "rubber", 0.07)  # the bound edge
    # the stripe
    a = t.rect((0, 0), 0.62, 9) & Field(lambda x, y, z: cp.where(y < 0, 38.75 - z, 35.7 - z))
    m = p.layer(SHELL.cloth(0.07, -0.1) & a, "mark", 0.04)
    # rails
    for s in (1, -1):
        r = flank(0.0).poly([(-2.9, 36.75), (-2.2, 37.35), (1.6, 37.35), (2.5, 36.3), (2.3, 35.75), (1.3, 36.25), (-1.6, 36.25)], 0.08)
        only = Field(lambda x, y, z, s=s: 1.0 - s * x)
        q = p.layer(SHELL.cloth(0.34, -0.1) & r & only, "rubber", 0.06)
        q.press(f.line([(-2.3, 36.8), (1.7, 36.8)], 0.09), 0.16, 0.05, detail=False)
        for y in (-1.7, 1.3):
            g = SHELL.frame((s * 4, y, 36.8), 0.3)
            b = p.layer(drum(g, 0.2, -0.2, 0.1, taper=0.2), "metal", 0.03)
            b.press(plane(g, 0.6).disc((0, 0), 0.09), 0.08, 0.03, paint="void")
        # velcro behind the rail
        a = rear(0.8).poly([(s * 1.1, 38.3), (s * 2.6, 37.7), (s * 2.7, 35.9), (s * 1.1, 35.9)], 0.12)
        q = p.layer(SHELL.cloth(0.08, -0.1) & a, "nylon", 0.03)
        ringed(q, a, 0.1)
    # the mount in front
    k = front(-2)
    a = k.poly([(-0.85, 38.6), (0.85, 38.6), (0.95, 37.0), (0.6, 36.7), (-0.6, 36.7), (-0.95, 37.0)], 0.06)
    m = p.layer(SHELL.cloth(0.3, -0.1) & a, "metal", 0.06)
    m.press(k.poly([(-0.42, 38.3), (0.42, 38.3), (0.5, 37.3), (-0.5, 37.3)], 0.05), 0.18, 0.06, paint="rubber", detail=False)
    for x, z in ((-0.72, 38.35), (0.72, 38.35), (0.0, 36.95)):
        g = SHELL.frame((x, -5, z), 0.28)
        p.layer(drum(g, 0.11, -0.1, 0.07, taper=0.2), "steel", 0.02)
    # the dial that draws the headband tight
    g = SHELL.frame((0, 5, 34.35), 0.0)
    p.layer(box(g, 1.15, 0.62, 0.22, 0.2), "rubber", 0.08)
    d = p.layer(drum(g, 0.52, 0.0, 0.52, sides=12), "metal", 0.05)
    d.press(plane(g, 1.2).disc((0, 0), 0.3).ring(0.03), 0.08, 0.05)
    return p


def helmet_hood(side):
    """The knitted hood under the helmet; what shows of the head is cloth."""
    p = P("helmet_hood", (-4.0, -6.2, 27.8), (4.0, 4.2, 39.2), 0.036, ["run", (0, 1, 29.0), (0, 0, 1), 0.0, 2.4, {"neck": 0.6, "head": 0.4}, {"head": 1}])
    skin = B.near(p.lo, p.hi)
    # the neck is a plain sleeve that takes in the shirt's collar; the flesh's own flare would bend its ribs
    neck = Field(lambda x, y, z: (cp.sqrt((x / 2.78) ** 2 + ((y - 0.05) / 2.95) ** 2) - 1) * 2.85)
    high = Field(lambda x, y, z: 30.4 - z)
    blend = Field(lambda *q: (lambda a, b: cp.minimum(a, b) - cp.maximum(0.5 - cp.abs(a - b), 0) ** 2 / 2)(cp.maximum(skin(*q) - 0.2, high(*q)), cp.maximum(neck(*q), q[2] - 32.2)))
    l = p.layer(blend & Field(lambda x, y, z: cp.maximum(28.75 - z + 0.1 * y, z - 37.5)), "nylon", 0.14)
    l.press(fluted(FACE, 104, 0.03), 0.05, 0.07)
    for a, b, k in ((30.2, 0.3, 0.16), (31.3, 0.22, 0.12)):
        l.press(Field(lambda x, y, z, a=a, b=b: cp.abs(z - a - b * y - 0.25 * cp.sin(x * 1.3)) - 0.06) & Field(lambda x, y, z: -0.6 - y), k, 0.3, detail=False)
    return p


FACE = Limb(B, (0, -0.9, 28.0), (0, -0.9, 38.0), radius=4.4)
BROW = Tube(FACE, 0.0, 10.0, size=spread({
    **{(t, a): r for t in (4.5, 6.6, 8.6) for a, r in ((0, 4.85), (15, 4.82), (-15, 4.82), (32, 4.62), (-32, 4.62), (50, 4.2), (-50, 4.2), (70, 3.75), (-70, 3.75), (90, 3.55), (-90, 3.55), (130, 3.6), (-130, 3.6), (180, 3.6))}}))
LENS = [(-2.95, 7.55), (-1.4, 7.95), (0, 8.0), (1.4, 7.95), (2.95, 7.55), (3.45, 6.7), (3.2, 5.85), (2.1, 5.45), (1.0, 5.55), (0.42, 6.05), (0, 6.2), (-0.42, 6.05), (-1.0, 5.55), (-2.1, 5.45), (-3.2, 5.85), (-3.45, 6.7)]


def helmet_goggles(side):
    """Goggles over the eyes: a foam gasket on the face, a deep vented frame, one bulging lens, and an orange strap
    that runs up over the rails and round the back of the helmet."""
    p = P("helmet_goggles", (-4.8, -6.8, 32.8), (4.8, 5.4, 39.2), 0.03, HEAD, 1.2)
    k = FACE.chart(0)
    lens = k.poly(LENS, 0.25)
    p.layer(BROW.cloth(-0.3, -1.25) & lens.grow(0.28), "suit", 0.1)
    f = p.layer(BROW.cloth(0.3, -0.42) & lens.grow(0.36) & ~(lens.grow(-0.1) & ~BROW.field(-0.3)), "coat3", 0.08)
    f.press(BROW.field(-0.1).ring(0.03) & ~lens.grow(0.3), 0.08, 0.05)
    for x in (-2.35, -1.4, -0.47, 0.47, 1.4, 2.35):
        f.press(k.rect((x, 8.24 - 0.045 * x * x), 0.33, 0.055, 0.04, -x * 5), 0.14, 0.04, paint="void")
    p.layer(BROW.cloth(0.0, -0.36) & lens.grow(-0.02), "visor", 0.02)
    b = p.layer(BROW.cloth(0.22, -0.36) & k.poly([(-0.34, 8.1), (0.34, 8.1), (0.17, 7.5), (0.17, 6.7), (0.4, 6.0), (-0.4, 6.0), (-0.17, 6.7), (-0.17, 7.5)]), "coat3", 0.07)
    for s in (1, -1):
        o = Frame((s * 3.72, -2.05, 34.95), (s, -0.75, 0.05), (0, 0.1, 1))
        b = p.layer(box(o, 0.42, 0.6, 0.26, 0.08), "metal", 0.05)
        b.press(plane(o, 1.0).rect((0, 0), 0.24, 0.42, 0.05).ring(0.025), 0.08, 0.05)
    way = [(3.75, -1.95, 35.2), (3.95, -1.75, 36.2), (3.9, -1.0, 37.7), (3.6, 0.6, 38.1), (2.9, 2.6, 37.7), (1.5, 3.9, 37.3), (0, 4.4, 37.1)]
    q = curve(way + [(-x, y, z) for x, y, z in way[-2::-1]], 6)
    d = np.linalg.norm(q[:, None] - np.array([way[0], (-way[0][0], *way[0][1:])])[None], axis=2).min(1)
    c = SHELL.cling(q, 0.14)
    over = np.array([max(0.0, 0.32 * np.exp(-((z - 36.9) / 0.6) ** 2)) for z in q[:, 2]]) * (q[:, 1] < 0.4)  # over the rail
    c = c + unit_rows(c - SHELL.c) * over[:, None]
    m = np.clip(d / 0.9, 0, 1)[:, None]
    c = q * (1 - m) + c * m
    webbing(p, c, np.cross(np.gradient(c, axis=0), c - SHELL.c), 0.95, 0.17, "accent", stitch=0.11)
    for s in (1, -1):
        i = int(np.argmin(np.linalg.norm(c - np.array([s * 3.4, 1.4, 38.0]), axis=1)))
        w = c[i] - SHELL.c
        along_ = c[i + 1] - c[i - 1]
        w = w - (w @ along_) * along_ / (along_ @ along_)
        ladder(p, Frame(c[i] + 0.04 * w / np.linalg.norm(w), w, along_), 0.62, 0.36, "coat3")
    return p


def helmet_mask(side):
    """A half mask of cloth and rubber over nose and mouth, a filter on its left side, a chin strap below."""
    p = P("helmet_mask", (-4.2, -6.8, 29.0), (4.2, 0.8, 34.9), 0.03, HEAD, 1.2)
    m = Husk((0, -2.0, 32.0), [(0, -5.75, 33.5), (0, -6.0, 32.7), (0, -5.9, 31.6), (0, -5.6, 30.6), (0, -4.6, 29.8), (0, -3.0, 29.6), (1.0, -5.3, 33.3), (1.4, -5.3, 32.0), (1.3, -5.0, 30.7), (2.3, -4.1, 32.9), (2.5, -3.9, 31.7), (2.1, -3.6, 30.5),
                               (3.0, -2.6, 32.7), (3.05, -2.4, 31.7), (2.6, -2.2, 30.5), (3.15, -0.8, 32.8), (3.1, -0.6, 31.8), (2.7, -0.6, 30.7), (1.5, -3.0, 29.7), (0, -2.0, 35.5), (0, 1.5, 32)])
    zone = flank().poly([(-6.6, 34.0), (-4.9, 33.75), (-3.6, 33.1), (-2.0, 32.9), (0.0, 33.0), (0.0, 31.6), (-1.4, 30.6), (-2.6, 29.5), (-6.6, 29.3)])
    l = p.layer(m.cloth(0, -0.4) & zone, "suit", 0.1)
    ringed(l, zone, 0.13, 0.25)
    l.press(flank().line(curve([(-4.2, 33.0), (-3.1, 32.3), (-2.4, 31.2), (-2.5, 29.8)], 6), 0.026), 0.08, 0.06)
    k = front(-2)
    a = k.poly([(-1.0, 33.4), (-0.5, 33.75), (0.5, 33.75), (1.0, 33.4), (1.55, 32.2), (1.15, 30.6), (0.5, 30.1), (-0.5, 30.1), (-1.15, 30.6), (-1.55, 32.2)], 0.1)
    c = p.layer(m.cloth(0.24, -0.2) & a, "rubber", 0.09)
    c.press(a.grow(-0.2).ring(0.026), 0.08, 0.05)
    c.press(k.line([(-0.5, 33.2), (0, 33.35), (0.5, 33.2)], 0.04), 0.08, 0.06)
    b = k.poly([(-0.72, 32.35), (0.72, 32.35), (0.55, 31.0), (0.3, 30.75), (-0.3, 30.75), (-0.55, 31.0)], 0.08)
    v = p.layer(m.cloth(0.42, 0.1) & b, "coat3", 0.08)
    for z, w in ((32.05, 0.52), (31.7, 0.46), (31.35, 0.4), (31.0, 0.3)):
        v.press(k.line([(-w, z), (w, z)], 0.075), 0.12, 0.08, paint="void")
    # the filter: a rubber seat, a fluted metal can, a grille
    g = Frame(m.cling([(1.75, -4.8, 31.6)], 0.1)[0], (0.72, -0.8, -0.18))
    p.layer(drum(g, 1.0, -0.5, 0.22), "rubber", 0.06)
    f = p.layer(drum(g, 0.88, 0.1, 0.74, taper=0.06), "metal", 0.06)
    k = plane(g, 2.0)
    f.press(k.disc((0, 0), 0.66).ring(0.03), 0.08, 0.05)
    for i in range(5):
        x = (i - 2) * 0.22
        h = np.sqrt(0.5 ** 2 - x * x)
        f.press(k.line([(x, -h), (x, h)], 0.055), 0.12, 0.04, paint="void")
    f.press(Field(lambda *q: cp.abs(g.local(*q)[2] - 0.42) - 0.035), 0.09, 0.05)
    # the helmet's chin strap over the lower edge of the mask
    way = [(3.45, -1.45, 34.9), (3.2, -1.75, 33.4), (2.95, -2.35, 31.7), (2.1, -3.2, 30.3), (1.0, -3.9, 29.75), (0, -4.1, 29.6)]
    q = curve(way + [(-x, y, z) for x, y, z in way[-2::-1]], 5)
    c = m.cling(q, 0.1)
    up = np.clip((q[:, 2] - 32.6) / 1.4, 0, 1)[:, None]
    c = c * (1 - up) + q * up
    webbing(p, c, np.cross(np.gradient(c, axis=0), c - m.c), 0.62, 0.14, "nylon", stitch=0.09)
    return p


def helmet_cups(side):
    """Ear defenders on arms from the rails."""
    p = P("helmet_cups", (-5.2, -2.6, 31.8), (5.2, 2.4, 38.6), 0.034, HEAD)
    for s in (1, -1):
        g = Frame((s * 3.0, -0.1, 33.95), (s, -0.12, 0.05), (0, 0.12, 1))
        p.layer(box(g, 1.0, 1.3, 0.55, 0.3), "rubber", 0.1)
        c = p.layer(box(Frame(g.point(0, 0, 0.75), g.w, g.u), 0.92, 1.2, 0.5, 0.3), "coat3", 0.12)
        k = plane(g, 2.4)
        a = k.rect((0, 0), 0.62, 0.86, 0.2)
        c.press(a, 0.08, 0.06, detail=False)
        c.press(k.rect((0, -0.25), 0.36, 0.05, 0.04) | k.rect((0, -0.45), 0.36, 0.05, 0.04), 0.1, 0.04, paint="void")
        c.press(Field(lambda *q, g=g: cp.abs(g.local(*q)[2] - 0.85) - 0.03), 0.08, 0.05)
        q = curve([(s * 3.95, 0.35, 34.3), (s * 4.35, 0.4, 35.4), (s * 4.25, 0.4, 36.6)], 6)
        webbing(p, q, (0, 1, 0), 0.5, 0.2, "metal", stitch=0)
        b = p.layer(drum(Frame(g.point(0, 0.42, 1.2), g.w, g.u), 0.3, -0.1, 0.22, taper=0.15), "metal", 0.04)
        b.press(plane(Frame(g.point(0, 0.42, 1.2), g.w, g.u), 0.8).disc((0, 0), 0.12), 0.09, 0.04, paint="void")
        if s > 0:  # the aerial of the radio in the left cup
            q = [g.point(-0.62, 0.7, 0.75), g.point(-0.72, 1.5, 0.8), g.point(-0.85, 3.6, 0.95)]
            p.layer(tube(np.array([q[0], q[1]]), 0.15), "rubber", 0.0)
            p.layer(tube(np.array([q[1], q[2]]), 0.07), "rubber", 0.0)
    return p


# ---------------------------------------------------------------- pockets, sling
def chest_pockets(side):
    """On its left breast a bellows pocket with a flap, on its right a slanted pocket with a zip."""
    p = P("chest_pockets", (-7.6, -7.8, 16.6), (7.6, -1.0, 25.4), 0.036, "suit")
    k = front(1.0)
    a = k.poly([(3.85, 23.0), (6.2, 23.2), (6.25, 19.4), (5.85, 19.0), (4.3, 18.85), (3.9, 19.2)], 0.2)
    l = p.layer(JACKET.cloth(0.62, -0.1) & a, "coat", 0.12)
    l.press(JACKET.field(0.3).ring(0.05), 0.12, 0.12, detail=False)  # the bellows
    l.press(k.line([(4.95, 22), (5.0, 18.5)], 0.03), 0.1, 0.1, detail=False)
    ringed(l, a, 0.14)
    a = k.poly([(3.7, 23.55), (6.4, 23.75), (6.45, 21.95), (5.05, 21.35), (3.7, 21.75)], 0.08)
    f = p.layer(JACKET.cloth(0.92, 0.5) & a, "mark", 0.09)
    ringed(f, a, 0.13)
    snap(p, JACKET.frame((5.05, -5, 21.85), 0.92), 0.2)
    # the zip: a welt round a dark opening, the slider with its cord at the upper end
    b = k.poly([(-6.6, 22.6), (-4.0, 21.3), (-3.85, 18.0), (-4.3, 17.6), (-6.2, 17.9), (-6.75, 18.6)], 0.3)
    l = p.layer(JACKET.cloth(0.2, -0.1) & b, "coat", 0.09)
    ringed(l, b, 0.14)
    z = [(-6.15, 21.75), (-4.3, 20.75)]
    m = p.layer(JACKET.cloth(0.3, 0.1) & k.line(z, 0.3), "nylon", 0.07)
    m.press(k.line(z, 0.1), 0.12, 0.05, paint="void")
    m.press(k.line(z, 0.09) & stripes(lambda x, y, z: x, 0.2, 0.055), -0.03, 0.04, paint="metal")
    g = JACKET.frame((-4.45, -5, 20.85), 0.36)
    p.layer(box(g, 0.13, 0.2, 0.1, 0.05), "metal", 0.03)
    p.layer(drum(Frame(g.point(0, -0.24, 0.1), g.w, g.u), 0.13, -0.08, 0.08), "metal", 0.02)
    t = p.layer(slab(Frame(g.point(0, -0.72, 0.1), g.w, g.u), [(-0.16, 0.4), (0.16, 0.4), (0.21, -0.36), (0.13, -0.46), (-0.13, -0.46), (-0.21, -0.36)], -0.12, 0.1), "accent", 0.05)
    t.press(plane(g, 1.0).rect((0, -0.78), 0.09, 0.2, 0.04), 0.05, 0.04, detail=False)
    return p


SLING = JACKET.cling(curve([(2.7, 5.8, 24.6), (3.9, 5.0, 26.2), (5.0, 3.6, 27.6), (4.85, 1.2, 28.9), (4.45, -1.2, 28.6), (3.5, -3.4, 27.0), (1.9, -4.9, 24.6), (0.0, -5.7, 22.0), (-2.2, -6.0, 19.6), (-4.4, -5.4, 17.9), (-6.4, -3.6, 17.0), (-7.5, -0.6, 16.9), (-7.0, 2.4, 17.6), (-5.4, 4.7, 18.6), (-3.2, 5.8, 19.7), (-1.4, 5.9, 20.3)], 5), 0.0)


def unit_rows(v):
    return v / np.linalg.norm(v, axis=1, keepdims=True)


def harness(side):
    """The cross-body sling: over the left shoulder, across the open jacket, under the right arm to the pouch behind."""
    p = P("harness", (-9.0, -7.8, 15.4), (6.8, 7.6, 31.0), 0.04, "suit")
    run = np.linspace(0, 1, len(SLING))
    lift = np.interp(run, [0, 0.229, 0.293, 0.421, 0.469, 1], [0.42, 0.42, 0.86, 0.9, 0.5, 0.36])
    q = SLING + unit_rows(SLING - JACKET.c) * lift[:, None]
    n = q - JACKET.c
    way = np.vstack([JACKET.cling([(1.5, 5.9, 22.9), (1.9, 5.9, 23.5), (2.3, 5.85, 24.05)], 0.42), q])
    webbing(p, way, np.cross(np.gradient(way, axis=0), way - JACKET.c), 1.5, 0.22, "nylon")
    along_ = np.gradient(q, axis=0)

    def on(t, up=0.0):
        i = int(round(t * (len(q) - 1)))
        w = n[i] - (n[i] @ along_[i]) * along_[i] / (along_[i] @ along_[i])
        w = w / np.linalg.norm(w)
        return Frame(q[i] + w * up, w, along_[i])

    # the quick release on the breast, a slider below it with the strap's loose end
    g = on(0.493, 0.06)
    c = [(-0.95, -0.95), (-0.6, -1.25), (0.6, -1.25), (0.95, -0.95), (0.95, 0.95), (0.6, 1.25), (-0.6, 1.25), (-0.95, 0.95)]
    l = p.layer(slab(g, c, -0.22, 0.24), "metal", 0.06)
    k = plane(g, 1.2)
    l.press(k.rect((0, 0), 1.2, 0.3, 0.05), 0.08, 0.06, detail=False)
    l.press(k.rect((0, 0), 0.52, 0.44, 0.1), -0.13, 0.07, detail=False)
    l.press(k.rect((0, 0), 0.34, 0.2, 0.06), 0.06, 0.04, paint="accent")
    for s in (1, -1):
        l.press(k.rect((0, s * 0.98), 0.62, 0.08, 0.04), 0.2, 0.05, paint="void")
    ladder(p, on(0.581, 0.06), 0.92, 0.42)
    m = on(0.629, 0.12)
    p.layer(box(m, 0.62, 0.55, 0.09, 0.05), "nylon", 0.04)
    ladder(p, on(0.773, 0.06), 0.92, 0.42)
    return p


def back_pouch(side):
    """The slim pouch of the sling, slanted across the back: a zipped bag, a canvas flap held by a strap, webbing below."""
    p = P("back_pouch", (-5.8, 3.6, 15.4), (6.4, 9.2, 27.6), 0.04, "suit")
    k = rear(1.0)
    c, s = np.cos(np.radians(-34)), np.sin(np.radians(-34))
    at = lambda q: [(0.55 + x * c - y * s, 21.6 + x * s + y * c) for x, y in q]
    a = k.poly(at([(-2.0, -3.7), (2.0, -3.7), (2.1, 3.0), (1.5, 3.9), (-1.5, 3.9), (-2.1, 3.0)]), 0.35)
    l = p.layer(JACKET.cloth(1.75, 0.1) & a, "nylon", 0.26)
    l.press(JACKET.field(0.95).ring(0.09) & ~a.grow(-0.4), 0.05, 0.05)
    l.press(JACKET.field(0.95).ring(0.045) & ~a.grow(-0.4), 0.1, 0.05, paint="metal")
    # rows of webbing on the lower half
    for y in (-2.9, -1.9, -0.9):
        m = p.layer(JACKET.cloth(1.88, 1.4) & k.line(at([(-1.9, y), (1.9, y)]), 0.3), "nylon", 0.05)
        for x in (-1.25, -0.42, 0.42, 1.25):
            m.press(k.line(at([(x, y - 0.32), (x, y + 0.32)]), 0.03), 0.09, 0.07)
    a = k.poly(at([(-2.15, 0.3), (0, -0.35), (2.15, 0.3), (2.2, 3.1), (1.6, 4.0), (-1.6, 4.0), (-2.2, 3.1)]), 0.25)
    f = p.layer(JACKET.cloth(2.0, 1.2) & a, "mark", 0.12)
    ringed(f, a, 0.15, 0.28)
    b = k.line(at([(0, 3.7), (0, -1.5)]), 0.42)
    f = p.layer(JACKET.cloth(2.14, 1.4) & b, "leather", 0.05)
    ringed(f, b, 0.1)
    q = at([(0, -0.35)])[0]
    g = JACKET.frame((q[0], 6, q[1]), 2.2)
    u = np.array([-s, 0, c])
    ladder(p, Frame(g.o, g.w, u - (u @ g.w) * g.w), 0.58, 0.42)
    return p


# ---------------------------------------------------------------- waist
belt_at = lambda a: 16.75 + 0.45 * np.cos(np.radians(a)) + 0.35 * np.cos(np.radians(a)) ** 2  # the belt's middle, along the torso


def on_belt(x, gap=0.42, dt=0.0, lean=0.0, flat=0.3):
    """An upright frame on the belt; u runs up across the band, leaned outwards by some degrees."""
    T = F.torso
    n = T.frame(belt_at(x) + dt, x, gap, 0.8)
    q0, q1 = T.on(belt_at(x - 6) + dt, x - 6, gap, 0.8), T.on(belt_at(x + 6) + dt, x + 6, gap, 0.8)
    u = np.cross(n.w * (1, 1, 0), q1 - q0)
    u = u if u[2] > 0 else -u
    s = np.cross(u, n.w)
    s = s * np.sign(s[0] or 1) / np.linalg.norm(s)
    u = u / np.linalg.norm(u)
    return Frame(n.o, n.w * (1, 1, flat), u * np.cos(np.radians(lean)) + s * np.sin(np.radians(lean)))


def on_band(limb, at):
    """How far below the middle of a band that lies at a station given by the angle in degrees."""
    def fn(*p):
        t, f, o = limb._polar(*p)
        c = f / cp.sqrt(f * f + o * o + 1e-6)
        return t - at(c)

    return Field(fn)


def belt(side):
    """A wide webbing belt."""
    # soft: it goes with the trousers, or they swallow it when a thigh lifts
    p = P("belt", (-8.2, -7.2, 9.6), (8.2, 7.6, 16.2), 0.038, "suit")
    T = F.torso
    a = np.arange(0, 360, 7.5)
    l = p.layer(rows(T, [belt_at(a) - 0.95, belt_at(a) + 0.95], a, 0.5, 0.36, 0.8, True), "nylon", 0.06)
    m = on_band(T, lambda c: 16.75 + 0.45 * c + 0.35 * c * c)
    for k in (-0.7, 0.7):
        l.press(Field(lambda *q, k=k: cp.abs(m(*q) - k) - 0.02), 0.05, 0.045)
    for k in (-0.3, 0.3):
        l.press(Field(lambda *q, k=k: cp.abs(m(*q) - k) - 0.03), 0.08, 0.07)
    # the strap's end, folded back under the buckle, a keeper on it
    for x, w in ((-2.35, 0.75), (2.35, 0.75)):
        p.layer(box(Frame(on_belt(np.degrees(x / 5.2), 0.6).o, on_belt(np.degrees(x / 5.2), 0.6).w, (0, 0, 1)), w, 0.84, 0.1, 0.06), "nylon", 0.05)
    return p


def belt_fly(side):
    """The fly's flap, lapped over the middle seam from the wearer's left, with the curved double row of stitches."""
    p = P("belt_fly", (-0.8, -7.2, 6.4), (2.0, -1.0, 12.6), 0.034, "suit")
    front_ = Tube(F.torso, 15.0, 23.6, gap=lambda t, a: -1.0 + 0 * t, over=0.0)
    a = front(1.0).poly([(-0.08, 12.4), (1.08, 12.4), (1.08, 9.2), (0.92, 8.3), (0.5, 7.55), (-0.08, 7.2)], 0.05)
    l = p.layer(front_.cloth(0.1, -0.16) & a, "suit", 0.05)
    out = Field(lambda x, y, z: 0.2 - x)
    for k in (0.16, 0.3):
        l.press(a.grow(-k).ring(0.02) & out, 0.05, 0.045)
    l.press(front(1.0).line([(0.12, 7.62), (0.42, 7.85)], 0.045), -0.03, 0.03)
    return p


LOOPS = (28, 72, 152, 180.01, 208, 250, 288, 332)


def belt_loops(side):
    """The loops of the trousers' cloth over the belt, each stiff by itself."""
    p = P("belt_loops", (-8.2, -7.2, 9.6), (8.2, 7.6, 16.2), 0.036, ["suit"] + [tuple(map(float, on_belt(x, 0.6).o)) for x in LOOPS])
    T = F.torso
    for x in LOOPS:
        a, b = (T.on(belt_at(x) + d, x, 0.5, 0.8) for d in (0.95, -0.95))
        w = np.cross(b - a, T.on(belt_at(x + 5), x + 5, 0.5, 0.8) - T.on(belt_at(x - 5), x - 5, 0.5, 0.8))
        w = w * np.sign(w @ T.ray(x)) / np.linalg.norm(w)
        o = Frame((a + b) / 2 + 0.06 * w, w, b - a)
        q = p.layer(box(o, 0.3, 1.16, 0.09, 0.05), "suit", 0.05)
        for u in (0.95, -0.95):
            q.press(plane(o, 0.6).line([(-0.25, u), (0.25, u)], 0.02), 0.05, 0.04)
    return p


def belt_buckle(side):
    """The cobra buckle, stiff on the soft belt."""
    g = Frame(on_belt(0.01, 0.55).o * (0, 1, 1), (0, -1, 0.05))
    p = P("belt_buckle", (-2.2, -7.4, 10.4), (2.2, -4.2, 14.4), 0.036, ["suit", tuple(map(float, g.o))])
    c = [(-1.55, -0.7), (-1.15, -1.05), (1.15, -1.05), (1.55, -0.7), (1.55, 0.7), (1.15, 1.05), (-1.15, 1.05), (-1.55, 0.7)]
    b = p.layer(slab(g, c, -0.3, 0.36), "metal", 0.08)
    k = plane(g, 1.4)
    b.press(k.poly([(-0.78, -0.72), (0.78, -0.72), (0.98, 0), (0.78, 0.72), (-0.78, 0.72), (-0.98, 0)], 0.05), 0.1, 0.07, detail=False)
    b.press(k.poly([(-0.4, -0.3), (0.4, -0.3), (0.55, 0), (0.4, 0.3), (-0.4, 0.3), (-0.55, 0)], 0.03).ring(0.03), 0.07, 0.05)
    for s in (1, -1):
        b.press(k.rect((s * 1.28, 0), 0.07, 0.5, 0.05), 0.2, 0.05, paint="void", detail=False)
        for u in (0.86, -0.86):
            b.press(k.disc((s * 1.02, u), 0.075), 0.08, 0.04, paint="void")
    return p


def belt_pouches(side):
    """Two flat leather pouches on the left of the belt, each with a flap, a strap and a snap."""
    p = P("belt_pouches", (2.4, -7.6, 9.6), (9.8, 7.0, 16.6), 0.036, ["suit"] + [tuple(map(float, on_belt(x, 0.66).o)) for x in (46, 102)])
    for x, w, h, d in ((46, 1.05, 1.35, 0.95), (102, 1.25, 1.6, 1.05)):
        g = on_belt(x, 0.66, 0.2, 0, 0.0)
        k = plane(g, 2.6)
        l = p.layer(box(Frame(g.point(0, 0, d / 2), g.w, g.u), w, h, d / 2 + 0.1, 0.25), "leather", 0.12)
        l.press(Field(lambda *q, g=g, d=d: cp.abs(g.local(*q)[2] - d * 0.62) - 0.03), 0.08, 0.06)
        l.press(k.rect((0, -0.1), w - 0.16, h - 0.1, 0.2).ring(0.02), 0.05, 0.045)
        lid = k.poly([(-w - 0.1, h + 0.2), (w + 0.1, h + 0.2), (w + 0.1, 0.05), (w * 0.62, -h * 0.28), (-w * 0.62, -h * 0.28), (-w - 0.1, 0.05)])
        f = p.layer((box(Frame(g.point(0, 0, d / 2), g.w, g.u), w + 0.13, h + 0.13, d / 2 + 0.23, 0.2) & lid) - box(Frame(g.point(0, 0, d / 2), g.w, g.u), w - 0.05, h - 0.05, d / 2 + 0.08, 0.2), "leather", 0.06)
        ringed(f, lid, 0.13)
        o = Frame(g.point(0, -h * 0.12, d + 0.2), g.w, g.u)
        q = p.layer(slab(Frame(g.point(0, 0, d + 0.2), g.w, g.u), [(-0.24, h * 0.75), (0.24, h * 0.75), (0.24, -h * 0.4), (0, -h * 0.56), (-0.24, -h * 0.4)], -0.1, 0.1), "leather", 0.04)
        snap(p, Frame(g.point(0, -h * 0.3, d + 0.29), g.w, g.u), 0.15)
        b = p.layer(box(Frame(g.point(0, h * 0.42, d + 0.28), g.w, g.u), 0.4, 0.2, 0.08, 0.04), "metal", 0.03)
        b.press(plane(Frame(g.point(0, h * 0.42, d + 0.28), g.w, g.u), 0.5).rect((0, 0), 0.24, 0.07, 0.03), 0.1, 0.03, paint="void")
    return p


LIE_MID, LIE_TILT = 5.3, 0.6
LIE = lambda a: LIE_MID - LIE_TILT * np.sin(np.radians(a))  # the station of the strap round the thigh at an angle
T_KNEE = float((F.at("lowerleg_L") - F.thigh.a) @ F.thigh.w)  # the knee's station on the thigh
THIGH = Tube(F.thigh, -2.0, 16.5, gap=spread({
    (-2, 0): 0.3, (-2, 90): 0.4, (-2, 180): 0.4, (-2, 270): 0.0, (0.5, 0): 0.4, (0.5, 90): 0.5, (0.5, 180): 0.6, (0.5, 270): 0.0,
    (5.0, 0): 0.74, (4.3, 90): 0.85, (5.0, 180): 0.95, (6.1, 270): 0.3,
    (7.2, 0): 0.85, (7.0, 90): 0.85, (7.2, 180): 1.05, (7.6, 270): 0.5, (10, 0): 0.95, (10, 90): 0.9, (10, 180): 1.2, (10, 270): 0.75,
    (13, 0): 1.0, (13, 90): 0.95, (13, 180): 1.2, (13, 270): 0.9, (15, 0): 0.45, (15, 90): 0.65, (15, 180): 0.75, (15, 270): 0.55, (16.5, 0): 0.2, (16.5, 90): 0.2, (16.5, 180): 0.3, (16.5, 270): 0.2}),
    soft=0.8, most=4.4, blur=1.6, over=0.16, tuck=[(T_KNEE - 3.25, T_KNEE - 1.95)], folds=[
        # hanging from the strap, drawn in at the crotch
        ([(300, 6.6), (322, 7.4), (350, 8.8), (15, 10.6)], 0.4, 0.5),
        ([(282, 8.0), (300, 9.4), (322, 11.4)], 0.3, 0.45),
        ([(340, 5.7), (8, 6.3), (34, 7.6), (50, 9.6)], 0.32, 0.48),
        ([(250, 6.8), (228, 7.8), (200, 9.4), (176, 11.4)], 0.4, 0.5),
        ([(225, 6.0), (196, 6.6), (168, 7.8), (146, 9.6)], 0.32, 0.48),
        # bagging over the knee
        ([(300, 13.6), (335, 13.0), (10, 13.3), (45, 12.6), (70, 11.6)], 0.36, 0.5),
        ([(60, 14.2), (95, 13.6), (130, 13.9), (165, 13.0)], 0.38, 0.48),
        ([(120, 12.4), (155, 12.0), (190, 12.5), (225, 12.0)], 0.32, 0.46),
        ([(180, 14.2), (215, 13.7), (250, 14.0), (285, 13.2)], 0.36, 0.46)])


def hanger(side):
    """Right: the leg panel with the holster and a pistol, hung from the belt. Left: a small torch in a sleeve on the belt."""
    if side == "L":
        g = on_belt(134, 0.64, 0.0, 0, 0.0)
        p = P("hanger", (2.8, 0.0, 9.0), (8.6, 7.4, 17.0), 0.034, ["suit", tuple(map(float, g.o))])
        l = p.layer(box(Frame(g.point(0, -0.1, 0.36), g.w, g.u), 0.52, 0.95, 0.5, 0.3), "nylon", 0.07)
        for y in (0.72, -0.92):
            l.press(Field(lambda *q, y=y: cp.abs(g.local(*q)[1] - y) - 0.02), 0.05, 0.04)
        l.press(Field(lambda *q: cp.abs(g.local(*q)[1] + 0.1) - 0.24), -0.06, 0.05)
        o = Frame(g.point(0, 0, 0.42), g.u, g.w)
        t = p.layer(drum(o, 0.36, -1.45, 1.2), "rubber", 0.07)
        for k in (-1.3, -1.16):
            t.press(Field(lambda *q, k=k: cp.abs(o.local(*q)[2] - k) - 0.035), 0.06, 0.04)
        b = p.layer(drum(o, 0.46, 0.98, 1.62, taper=0.05), "metal", 0.06)
        b.press(Field(lambda *q: cp.abs(o.local(*q)[2] - 1.2) - 0.04), 0.06, 0.04)
        p.layer(drum(o, 0.36, 1.5, 1.66), "visor", 0.02)
        snap(p, Frame(g.point(0, -0.1, 0.9), g.w, g.u), 0.13)
        return p
    p = P("hanger", (2.6, -6.2, 2.0), (11.4, 6.2, 14.8), 0.036, {"upperleg_L": 0.75, "mid_hip_L": 0.25})
    k = F.thigh.chart(88)
    a = k.poly([(-1.75, 0.2), (1.6, 0.2), (1.9, 1.2), (1.7, 5.6), (1.2, 6.2), (-1.3, 6.2), (-1.8, 5.4), (-2.0, 1.0)], 0.2)
    l = p.layer(THIGH.cloth(0.42, 0.05) & a, "nylon", 0.09)
    ringed(l, a, 0.14, 0.26)
    g = THIGH.frame(2.7, 86, 0.42, 6)
    s = float(np.sign(g.v @ np.array((0, -1.0, 0))))  # which way is ahead on this frame
    at = lambda q: [(s * x, y) for x, y in q]
    # the holster: a shell with an open mouth, screwed to the panel
    o = Frame(g.point(0, 0, 0.7), g.w, g.u)
    shell = at([(-0.95, 1.9), (-0.2, 2.2), (0.75, 2.5), (1.05, 2.3), (1.1, 0.6), (0.72, -2.7), (0.45, -3.0), (-0.5, -3.0), (-0.8, -2.7)])
    h = p.layer(slab(o, shell, -0.8, 0.7), "coat3", 0.16)
    m = plane(o, 2.0)
    h.press(m.poly(shell).grow(-0.3).ring(0.028), 0.09, 0.05, detail=False)
    h.press(m.line(at([(-0.1, 1.9), (-0.05, -2.3)]), 0.12), 0.1, 0.12, detail=False)
    for x, y in ((0.62, 1.5), (-0.55, 0.9), (0.42, -1.9), (-0.45, -1.9)):
        c = Frame(o.point(s * x, y, 0.68), g.w, g.u)
        b = p.layer(drum(c, 0.15, -0.1, 0.08, taper=0.2), "metal", 0.03)
        b.press(plane(c, 0.5).disc((0, 0), 0.07), 0.07, 0.03, paint="void")
    # the pistol: the slide's end over the mouth, the grip to the rear
    f = Frame(o.point(0, 0, 0.0), g.w, g.u)
    q = p.layer(slab(f, at([(0.72, 1.5), (0.72, 3.35), (0.6, 3.5), (0.05, 3.5), (0.05, 1.5)]), -0.36, 0.36), "metal", 0.07)
    for y in (2.75, 2.93, 3.11, 3.29):
        q.press(plane(f, 1.0).line(at([(0.2, y), (0.62, y)]), 0.035), 0.07, 0.04)
    b = p.layer(slab(f, at([(0.1, 1.7), (0.1, 3.3), (-0.45, 3.35), (-2.05, 2.95), (-2.2, 2.75), (-2.0, 1.75), (-1.8, 1.65), (-0.8, 1.9)]), -0.31, 0.31), "rubber", 0.1)
    b.press(plane(f, 1.0).poly(at([(-0.6, 3.0), (-1.8, 2.7), (-1.68, 2.0), (-0.75, 2.15)]), 0.06), 0.06, 0.05, paint="leather")
    # the thumb strap
    q = [f.point(s * 0.35, 1.9, 0.75), f.point(s * 0.2, 2.6, 0.7), f.point(s * -0.1, 3.4, 0.52), f.point(s * -0.12, 3.66, 0.2), f.point(s * -0.12, 3.68, -0.2), f.point(s * -0.1, 3.3, -0.5)]
    webbing(p, curve(q, 5), g.v, 0.5, 0.13, "leather", stitch=0.08)
    snap(p, Frame(f.point(s * 0.3, 2.15, 0.82), g.w, g.u), 0.15)
    return p


def hanger_strap(side):
    """The strap that holds the holster to the right thigh, high outside and low inside, and the one it hangs by."""
    p = P("hanger_strap", (-10.2, -6.4, 1.0), (0.4, 6.2, 14.6), 0.036, "suit")
    far = Field(lambda *q: (lambda t, f, o: t - LIE_MID + LIE_TILT * o / cp.sqrt(f * f + o * o + 1e-6))(*F.thigh._polar(*q)))
    l = p.layer((THIGH.cloth(0.34, -0.3) & far.ring(0.55) & Field(lambda x, y, z: 0.03 - x)).flip(), "nylon", 0.05)
    for k in (-0.4, 0.4):
        l.press(Field(lambda *q, k=k: cp.abs(far(*q) - k) - 0.02).flip(), 0.05, 0.045)
    ladder(p, mirrored(THIGH.frame(float(LIE(38)), 38, 0.4, 90)), 0.75, 0.42)
    T = F.torso
    q = [T.on(belt_at(88) + d, 88, g, 0.8) for d, g in ((-0.6, 0.3), (-1.08, 0.42), (-0.95, 0.66), (0.4, 0.68), (1.5, 0.66), (3.0, 0.66))]
    q = curve(q + [THIGH.at(0.4, 88, 0.52), THIGH.at(1.4, 88, 0.5)], 5) * (-1, 1, 1)
    webbing(p, q, (0, 1, 0), 1.3, 0.2, "nylon")
    n = q[21] - q[19]
    w = np.cross(n, (0, 1, 0))
    w = w * np.sign(-w[0])
    ladder(p, Frame(q[20] + 0.06 * w / np.linalg.norm(w), w, n), 0.85, 0.42)
    return p


# ---------------------------------------------------------------- legs
def thigh(side):
    """The cargo pocket: a bellows with a box pleat and a buttoned flap, low on the outside of the thigh."""
    p = P("thigh", (3.6, -5.6, -6.2), (12.2, 6.2, 5.2), 0.038, {"upperleg_L": 1})
    k = F.thigh.chart(94)
    a = k.poly([(-2.2, 6.1), (2.2, 6.1), (2.35, 11.4), (1.9, 11.9), (-1.9, 11.9), (-2.35, 11.4)], 0.25)
    l = p.layer(THIGH.cloth(0.62, -0.2) & a, "suit", 0.2)
    # the bellows: a fold round the sides; the pleat down the middle; stitching round the face
    l.press(THIGH.field(0.3).ring(0.06) & ~a.grow(-0.6), 0.14, 0.11, detail=False)
    for s in (1, -1):
        l.press(k.line([(s * 0.55, 7), (s * 0.55, 12)], 0.05), 0.12, 0.12, detail=False)
    ringed(l, a, 0.42)
    b = k.poly([(-2.45, 5.7), (2.45, 5.7), (2.5, 7.6), (0, 8.5), (-2.5, 7.6)], 0.1)
    f = p.layer(THIGH.cloth(0.94, 0.4) & b, "suit", 0.1)
    ringed(f, b, 0.14, 0.27)
    for x in (-1.7, 1.7):
        snap(p, spot(THIGH, 94, x, 7.45, 0.93), 0.2)
    q = [THIGH.at(t, 94, d) for t, d in ((8.0, 1.0), (8.6, 1.04), (9.1, 0.94), (8.9, 0.82), (8.3, 0.82))]
    webbing(p, curve(q, 5), F.thigh.ray(184), 0.62, 0.12, "accent", stitch=0.09)
    return p


def thigh_leg(side):
    """The trouser leg from the strap to the knee: loose twill that bags over the knee pad."""
    p = P("thigh_leg", (-0.6, -6.6, -7.4), (11.6, 6.8, 7.0), 0.042, "suit")
    end = Field(lambda *q: (lambda t, f, o: cp.maximum(5.5 - 0.4 * o / cp.sqrt(f * f + o * o + 1e-6) - t, t - T_KNEE + 1.9))(*F.thigh._polar(*q)))
    l = p.layer(THIGH.cloth(0.0, -0.36) & end & Field(lambda x, y, z: 0.03 - x), "suit", 0.07)
    l.press(end.grow(-0.16).ring(0.024) & ~after(F.thigh, 8), 0.06, 0.05)
    l.press(end.grow(-0.62).ring(0.024) & ~after(F.thigh, 8), 0.06, 0.05)
    for a in (94, 270):
        l.press(down(F.thigh, a, 0.03), 0.1, 0.07)
        l.press(down(F.thigh, a + 3.6, 0.02), 0.05, 0.045)
    # a dart over the knee, and the seam of the doubled seat behind
    k = F.thigh.chart(0)
    for s in (1, -1):
        l.press(k.line([(s * 2.6, 12.6), (s * 1.4, 13.3)], 0.03), 0.09, 0.09)
    l.press(F.thigh.chart(180).line(curve([(-3.4, 5.6), (0, 7.4), (3.4, 6.2)], 8), 0.026), 0.08, 0.06)
    return p


def thigh_front(side):
    """The reinforcement panel in front of the thigh."""
    p = P("thigh_front", (0.6, -6.0, -7.0), (8.6, -0.4, 5.6), 0.04, "suit")
    k = F.thigh.chart(8)
    a = k.poly([(-1.7, 6.3), (2.0, 5.7), (2.3, 8.0), (2.1, 13.4), (-2.0, 13.4), (-2.1, 8.0)], 0.2)
    l = p.layer(THIGH.cloth(0.24, -0.24) & a, "nylon", 0.07)
    ringed(l, a, 0.2, 0.34)
    for t in (7.6, 10.4):
        l.press(k.line([(-1.75, t + 0.25), (1.85, t)], 0.026), 0.08, 0.07)
    return p


KNEE = F.at("lowerleg_L")
LEG = Limb(B, F.thigh.axis(11.4), F.shin.axis(6.0), radius=3.2)  # through the knee
KT = float((KNEE - LEG.a) @ LEG.w)
dome = lambda t, a, t0, ht, ha: np.clip(1 - ((t - t0) / ht) ** 2, 0, 1) * np.clip(1 - (((np.asarray(a) + 180) % 360 - 180) / ha) ** 2, 0, 1)
PAD = Tube(LEG, 0, LEG.length, gap=lambda t, a: 0.5 + 0.75 * dome(t, a, KT, 3.6, 80) ** 0.7, soft=1.2, over=0.1)


def poleyn(side):
    """The soft pad of the knee with a ribbed hard cap."""
    p = P("poleyn", (2.0, -6.0, -12.6), (9.8, 2.0, -4.0), 0.038, {"mid_knee_L": 1})
    k = LEG.chart(0)
    c = lambda q: [(x, KT + y) for x, y in q]
    a = k.poly(c([(-1.9, -2.9), (1.9, -2.9), (2.5, -2.0), (2.55, 0.8), (1.9, 2.0), (-1.9, 2.0), (-2.55, 0.8), (-2.5, -2.0)]), 0.5)
    l = p.layer(PAD.cloth(0.25, -0.5) & a, "nylon", 0.22)
    ringed(l, a, 0.34)
    h = [(-1.35, -2.1), (1.35, -2.1), (1.85, -1.3), (1.75, 0.4), (1.15, 1.35), (-1.15, 1.35), (-1.75, 0.4), (-1.85, -1.3)]
    a = k.poly(c(h), 0.2)
    m = p.layer(PAD.cloth(0.64, 0.1) & a, "coat3", 0.13)
    for y in (-1.05, -0.35, 0.35):
        m.press(k.line(c([(-1.15, y), (1.15, y)]), 0.12), 0.1, 0.13)
    m.press(a.grow(-0.26).ring(0.026), 0.08, 0.05)
    for s in (1, -1):
        g = spot(PAD, 0, s * 1.05, KT - 1.72, 0.62)
        b = p.layer(drum(g, 0.17, -0.1, 0.08, taper=0.2), "metal", 0.03)
        b.press(plane(g, 0.6).disc((0, 0), 0.08), 0.07, 0.03, paint="void")
    return p


def knee(side):
    """The two straps of the knee pad."""
    p = P("knee", (2.0, -4.6, -13), (10.2, 5.2, -3.6), 0.036, "suit")
    for t in (-2.15, 1.45):
        z = after(LEG, KT + t - 0.42) & ~after(LEG, KT + t + 0.42)
        l = p.layer(PAD.cloth(0.14, -0.12) & z & LEG.sector(34, 326), "nylon", 0.05)
        l.press(z.grow(-0.12).ring(0.018), 0.05, 0.045)
        ladder(p, PAD.frame(KT + t, 74, 0.2, 90), 0.54, 0.36)
    return p


SHIN = Tube(F.shin, 1.0, 13.5, gap=lambda t, a: 0.42 + 0.25 * np.clip((t - 10) / 2.4, 0, 1), soft=0.3, most=3.0)


def greave(side):
    """The gaiter: canvas round the shin over the top of the boot, leather in front, three buckled straps outside."""
    p = P("greave", (3.0, -3.8, -21.6), (12.2, 7.4, -12.0), 0.036, {"lowerleg_L": 1})
    s = F.shin
    zone = after(s, 5.2) & ~after(s, 11.9, -0.28)
    l = p.layer(SHIN.cloth(0.12, -0.28) & zone, "coat", 0.09)
    ringed(l, zone, 0.62, 0.74)
    l.press(down(s, 180), 0.08, 0.05)
    l.press(down(s, 186, 0.02), 0.05, 0.045)
    # both ends bound
    for z in (after(s, 5.15) & ~after(s, 5.65), after(s, 11.45, -0.28) & ~after(s, 11.95, -0.28)):
        p.layer(SHIN.cloth(0.2, -0.32) & z, "nylon", 0.07)
    # the flap that closes it, and its straps
    k = s.chart(100)
    a = k.poly([(-0.9, 5.7), (0.45, 5.7), (0.45, 11.2), (-0.9, 11.2)])
    f = p.layer(SHIN.cloth(0.24, 0.0) & a & zone.grow(-0.4), "coat", 0.06)
    ringed(f, a, 0.12)
    for t in (6.5, 8.3, 10.1):
        a = k.poly([(-1.75, t - 0.28), (1.0, t - 0.28), (1.35, t), (1.0, t + 0.28), (-1.75, t + 0.28)])
        b = p.layer(SHIN.cloth(0.38, 0.1) & a, "leather", 0.05)
        ringed(b, a, 0.08)
        ladder(p, spot(SHIN, 100, -0.35, t, 0.4, 90), 0.42, 0.34)
    # the shin's leather: a stiff panel with two stitched ridges
    k = s.chart(0)
    a = k.poly([(-1.3, 4.9), (1.3, 4.9), (1.5, 7.0), (1.2, 10.2), (0.7, 11.1), (-0.7, 11.1), (-1.2, 10.2), (-1.5, 7.0)], 0.2)
    m = p.layer(SHIN.cloth(0.44, 0.0) & a, "leather", 0.11)
    ringed(m, a, 0.14, 0.26)
    for t in (6.6, 8.2, 9.8):
        m.press(k.line([(-0.85, t), (0.85, t)], 0.04), 0.12, 0.14, detail=False)
    return p


BLOUSE = Tube(F.shin, 1.5, 8.0, over=0.1, tuck=[(3.15, 1.85)], gap=spread({
    (1.5, 0): 0.35, (1.5, 90): 0.5, (1.5, 180): 0.6, (1.5, 270): 0.4, (3.4, 0): 0.5, (3.4, 90): 0.8, (3.4, 180): 0.8, (3.4, 270): 0.6,
    (5.0, 0): 1.12, (5.0, 90): 1.2, (5.0, 180): 1.15, (5.0, 270): 1.0, (6.1, 0): 1.14, (6.1, 90): 1.05, (6.1, 180): 1.0, (6.1, 270): 0.96, (7.5, 0): 1.0, (7.5, 90): 0.9, (7.5, 180): 0.9, (7.5, 270): 0.9}), soft=0.4,
    folds=[([(-30, 4.4), (20, 4.9), (70, 5.1), (120, 4.7)], 0.24, 0.4), ([(100, 3.6), (150, 4.1), (200, 4.4), (250, 4.0)], 0.24, 0.4), ([(210, 5.2), (260, 4.8), (310, 5.2), (350, 5.4)], 0.22, 0.4)])


def calf(side):
    """The trouser leg that bags over the top of the gaiter."""
    p = P("calf", (2.6, -4.4, -15.6), (11.6, 7.0, -9.0), 0.04, "suit")
    l = p.layer(BLOUSE.cloth(0.0, -0.52) & after(F.shin, 1.75) & ~after(F.shin, 6.2), "suit", 0.13)
    for a in (94, 270):
        l.press(down(F.shin, a, 0.03), 0.09, 0.07)
    return p


# ---------------------------------------------------------------- boots
ANKLE = F.at("foot_L")
_d = F.at("toe_L") - ANKLE
_d[2] = 0
SHOE = Frame((ANKLE[0], ANKLE[1], -27.7), _d, (0, 0, 1))  # v inwards, u up, w ahead
FLEX = 5.0  # the ball of the foot, where the toe half turns


def loop(points, n=6):
    """A closed smooth outline through points."""
    p = [tuple(q) for q in points]
    k = len(p)
    q = curve(p[-3:] + p + p[:3], n)
    return q[3 * n : (3 + k) * n]


SIDE = curve([(-2.35, 0.3), (-2.55, 1.2), (-2.6, 2.3), (-2.45, 3.6), (-1.9, 4.8), (-0.6, 5.7), (1.1, 5.85), (2.4, 5.3), (3.4, 4.6), (4.4, 3.95), (5.4, 3.5), (6.4, 3.3), (7.4, 3.15), (8.2, 2.7), (8.7, 1.9), (8.75, 1.1), (8.6, 0.3)], 6)
PLAN = loop([(0.05, -2.6), (1.05, -2.35), (1.65, -1.5), (1.75, -0.3), (1.75, 1.2), (1.9, 2.8), (2.2, 4.4), (2.35, 5.8), (2.2, 7.1), (1.55, 8.2), (0.4, 8.7), (-0.8, 8.5), (-1.75, 7.6), (-2.25, 5.9), (-2.2, 4.4), (-1.95, 2.8), (-1.78, 1.2), (-1.72, -0.3), (-1.55, -1.5), (-0.95, -2.35)])
MID = lambda u, m=np: 0.05 + 0.11 * m.maximum(u - 4.0, 0)  # the leg leaves the foot leaning inwards
TOP = 8.2  # the shaft's upper edge


def boot_form(grow=0.0, round_=1.2):
    """The boot's outer surface: a last made of its side view and its plan, and a shaft round the leg, blended."""
    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = (q.astype("f4") for q in SHOE.local(x, y, z))  # half the memory: this field fills the whole box
        k = 1 + 0.05 * cp.clip(u - 1.6, 0, 5)
        a = SCULPT._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = SCULPT._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        foot = cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r
        # the shaft: an oval that follows the leg, a little wider at its upper edge
        c = cp.clip(u, 1.0, 10.0)
        rw, rv = 1.95 + 0.018 * (c - 5.4) ** 2, 1.6 + 0.018 * (c - 5.4) ** 2
        p, q = (w + 0.22) / rw, (v - MID(c, cp)) / rv
        e = cp.sqrt(p * p + q * q) + 1e-6
        shaft = cp.minimum((e - 1) * e / cp.sqrt((p / rw) ** 2 + (q / rv) ** 2 + 1e-9), 3.0)
        shaft = cp.maximum(shaft, 2.4 - u)
        m = cp.clip(0.5 + 0.5 * (shaft - foot) / 1.0, 0, 1)
        return shaft * (1 - m) + foot * m - 0.9 * m * (1 - m) - grow

    return Field(fn)


def boot_hit(w, u, nw, nu, dv, lift=0.0, side=0.0):
    """The point on the boot's surface from a place inside it, along (w, u), dv beside the middle."""
    r = np.arange(0, 5, 0.01)
    p = np.array([SHOE.point(MID(u) + dv + side * k, u + nu * k, w + nw * k) for k in r])
    d = cp.asnumpy(boot_form().fn(*[cp.asarray(p[:, i], "f4") for i in range(3)]))
    k = r[np.nonzero(d > 0)[0][0]] + lift
    return np.array(SHOE.point(MID(u) + dv + side * k, u + nu * k, w + nw * k))


# where the laces cross the instep: a place inside the boot and the way out from there (ahead, up)
ROWS = [(3.0, 1.9, 0.42, 0.9), (2.35, 2.25, 0.5, 0.87), (1.7, 2.7, 0.62, 0.78), (1.1, 3.4, 0.8, 0.6), (0.6, 4.3, 0.95, 0.3), (0.3, 5.3, 1, 0.08), (0.2, 6.2, 1, 0.0), (0.2, 7.1, 1, 0.0)]


def boot(front_half):
    """A lace-up combat boot in two halves that meet at the ball of the foot: leather below, a webbing shaft with a
    leather stay, a padded collar, a tongue under crossed laces, a stitched toe cap, a deep lug sole."""
    def make(side):
        name = "toe" if front_half else "boot"
        w8 = {"toe_L": 1} if front_half else ["run", tuple(float(x) for x in ANKLE), (0, 0, 1), 1.4, 4.6, {"foot_L": 1}, {"lowerleg_L": 1}]
        p = P(name, *(((6.4, -7.8, -28.2), (15.4, 1.8, -22.6)) if front_half else ((4.0, -3.6, -28.2), (13.8, 7.8, -18.6))), 0.036, w8)
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        beside = Field(lambda *q: (lambda v, u, w: cp.abs(v - MID(u, cp)))(*SHOE.local(*q)))
        near = lambda half: beside.grow(half)
        cut = Field(lambda *q: 4.55 - SHOE.local(*q)[2]) if front_half else Field(lambda *q: SHOE.local(*q)[2] - FLEX - 0.1)
        thin = -0.07 if front_half else 0.0
        rim = pl.poly(PLAN)
        # ---- sole: a welt, a midsole with a groove, lugs as blocks round the edge, a heel
        l = p.layer(rim.grow(0.26 + thin) & sv.poly([(-4, 1.3), (12, 1.18), (12, 1.52), (-4, 1.66)]) & cut, "rubber", 0.05)
        l.press(sv.line([(-4, 1.66), (12, 1.52)], 0.05), 0.0, 0.05)
        l = p.layer(rim.grow(0.2 + thin) & sv.poly([(-4, 0.5), (0.95, 0.5), (1.3, 0.85), (2.3, 0.85), (2.7, 0.42), (7.2, 0.46), (10, 0.85), (10, 1.4), (-4, 1.5)]) & cut, "rubber", 0.05)
        l.press(sv.line([(-4, 1.02), (0.8, 1.02), (1.4, 1.12), (2.4, 1.1), (3.0, 0.82), (7.2, 0.84), (10, 1.1)], 0.045), 0.12, 0.06, detail=False)
        for a, b in ([(5.2, 5.82), (6.14, 6.74), (7.04, 7.6)] if front_half else [(4.12, 4.78), (3.1, 3.76), (0.4, 1.06), (-0.62, 0.04), (-1.8, -0.98)]):
            c = p.layer((rim.grow(0.32 + thin) - rim.grow(-0.8)) & sv.poly([(a, 0.02), (a - 0.05, 0.72), (a + 0.1, 0.86), (b - 0.1, 0.86), (b + 0.05, 0.72), (b, 0.02)]), "rubber", 0.05)
            c.press(sv.rect(((a + b) / 2, 0.2), 0.05, 0.3, 0.02), 0.1, 0.05)
        up = sv.poly([(-6, 1.35), (12, 1.3), (12, 12), (-6, 12)])
        edge = [(-6, TOP - 0.25), (-1.9, TOP - 0.2), (-0.6, TOP - 0.1), (0.6, TOP + 0.12), (4, TOP + 0.3)]
        below_ = sv.poly(edge + [(12, TOP + 0.3), (12, 0), (-6, 0)])
        slit = near(0.62) & sv.poly([(4.2, 2.2), (4.35, 3.4), (4.7, 6), (4.7, 12), (0.4, 12), (0.4, 5.4), (1.6, 3.6)])  # where the tongue shows
        # ---- the vamp, all leather
        l = p.layer(boot_form(thin) & up & below_ & cut - (slit if not front_half else near(-9)), "leather" if front_half else "nylon", 0.06)
        if front_half:
            cap = sv.poly([(6.0, 0), (6.12, 1.6), (6.5, 2.4), (6.62, 3.2), (6.55, 5), (12, 5), (12, 0)])
            c = p.layer(boot_form(0.13) & up & cap, "leather", 0.07)
            for k in (0.14, 0.26):
                c.press(sv.line([(6.0 + k, 1.2), (6.12 + k, 1.6), (6.5 + k, 2.4), (6.62 + k, 3.2), (6.55 + k, 5)], 0.02), 0.05, 0.04)
            for a in (5.35, 5.75):
                l.press(sv.line([(a - 0.1, 2.0), (a, 2.9), (a - 0.05, 4)], 0.05), 0.07, 0.22)
            return p
        # quarters: leather from the sole up to the laces, and the stay beside them up to the top
        stay = sv.poly([(-6, 0), (-6, 3.7), (-1.6, 3.55), (-0.9, 3.9), (-0.5, 4.6), (0.05, 5.6), (0.35, 6.6), (0.4, 12), (6, 12), (6, 0)])
        c = p.layer(boot_form(0.12) & up & below_ & stay & cut - slit.grow(0.1), "leather", 0.06)
        line = curve([(-1.6, 3.55), (-0.9, 3.9), (-0.5, 4.6), (0.05, 5.6), (0.35, 6.6), (0.4, 9)], 5)
        for k in (0.13, 0.24):
            c.press(sv.line(line + (k, -k * 0.6), 0.02), 0.05, 0.04)
        c.press(slit.grow(0.24).ring(0.02), 0.05, 0.04)
        c.press(sv.line(curve([(0.75, 1.2), (0.9, 2.2), (1.5, 3.0), (2.4, 3.4)], 5), 0.026), 0.08, 0.05)
        for a in (4.72, 4.86):
            c.press(sv.line([(a, 1.0), (a, 5.4)], 0.02), 0.05, 0.04)
        for a in (4.2, 3.7):
            c.press(sv.line([(a + 0.1, 1.7), (a + 0.05, 2.6), (a - 0.35, 3.6)], 0.06), 0.07, 0.25)
        # heel counter, back stay
        cup = [(-6, 0), (0.35, 0), (0.25, 1.9), (-0.35, 2.7), (-1.2, 3.1), (-6, 3.2)]
        c = p.layer(boot_form(0.24) & up & sv.poly(cup, 0.1), "leather", 0.07)
        for k in (0.13, 0.24):
            c.press(sv.poly(cup, 0.1).grow(-k).ring(0.02), 0.05, 0.04)
        c = p.layer(boot_form(0.2) & up & below_ & near(0.42) & sv.poly([(-6, 2.6), (-0.6, 2.6), (-0.6, 12), (-6, 12)]), "leather", 0.06)
        c.press(near(0.3).ring(0.02), 0.05, 0.04)
        # the ankle's patch: a round of rubber
        for s in (1, -1):
            g = Frame(boot_hit(-0.55, 4.75, 0, 0, 0, 0.0, s), SHOE.v * s, SHOE.u)
            c = p.layer(boot_form(0.2) & plane(g, 1.2).disc((0, 0), 0.62), "rubber", 0.07)
            c.press(plane(g, 1.2).disc((0, 0), 0.46).ring(0.03), 0.07, 0.05)
        # padded collar
        l = p.layer(boot_form(0.24) & sv.line(edge, 0.34) - slit.grow(0.05), "nylon", 0.2)
        l.press(sv.line([(w, u - 0.4) for w, u in edge], 0.03), 0.1, 0.08)
        # tongue: bands of padding, higher than the shaft
        t = p.layer(boot_form(0.0) & near(0.78) & sv.poly([(4.4, 2.0), (4.6, 3.6), (4.7, 6), (4.7, TOP + 0.62), (0.4, TOP + 0.62), (0.3, 5.4), (1.0, 3.4)]) & cut, "nylon", 0.12)
        for u in np.arange(4.4, TOP + 0.3, 0.62):
            t.press(sv.line([(-1, u + 0.2), (4, u)], 0.05), 0.1, 0.16)
        # laces between eyelets, hooks at the top
        hits = [[boot_hit(*r_, s * 0.92, 0.17) for s in (1, -1)] for r_ in ROWS]
        mids = [boot_hit(*r_, 0.0, 0.16) for r_ in ROWS]
        p.layer(tube(curve([hits[0][0], mids[0] + 0.02 * SHOE.u, hits[0][1]], 6), 0.085), "rubber", 0.0)
        for i in range(len(ROWS) - 1):
            for s in (0, 1):
                m = (mids[i] + mids[i + 1]) / 2 + (0.07 * s + 0.02) * (SHOE.w + SHOE.u * 0.4)
                p.layer(tube(curve([hits[i][s], m, hits[i + 1][1 - s]], 6), 0.085), "rubber", 0.0)
        for i, r_ in enumerate(ROWS):
            for j, s in enumerate((1, -1)):
                n = SHOE.w * r_[2] + SHOE.u * r_[3] + SHOE.v * s * 0.75
                g = Frame(hits[i][j] - n * 0.06, n, SHOE.u)
                if i < 4:
                    c = p.layer(drum(g, 0.17, -0.1, 0.07), "steel", 0.025)
                    c.press(plane(g, 0.6).disc((0, 0), 0.07), 0.1, 0.03, paint="void")
                else:
                    p.layer(box(g, 0.2, 0.13, 0.12, 0.05), "steel", 0.03)
        # the bow, tucked to the outside
        a, b = mids[-1], hits[-1][1]
        for q in ([a, a + SHOE.w * 0.25 - SHOE.u * 0.5 - SHOE.v * 0.5, a + SHOE.w * 0.1 - SHOE.u * 1.15 - SHOE.v * 0.85, a - SHOE.u * 0.9 - SHOE.v * 0.45 + SHOE.w * 0.1, a],
                  [a, a + SHOE.w * 0.22 - SHOE.u * 0.5 + SHOE.v * 0.45, a + SHOE.w * 0.12 - SHOE.u * 1.1 + SHOE.v * 0.7, a - SHOE.u * 0.85 + SHOE.v * 0.35 + SHOE.w * 0.08, a]):
            p.layer(tube(curve(q, 6), 0.075), "rubber", 0.0)
        # pull tab
        q = curve([SHOE.point(MID(u) , u, w) for w, u in ((-2.15, TOP - 1.0), (-2.42, TOP - 0.3), (-2.5, TOP + 0.4), (-2.36, TOP + 0.7), (-2.12, TOP + 0.4), (-1.95, TOP - 0.3))], 5)
        webbing(p, q, SHOE.v, 0.6, 0.14, "accent", stitch=0.1)
        return p
    return make


def hand(side):
    """A leather work glove: soft back, one padded bar over the knuckles, a short flared cuff with a strap."""
    wrist, knuckles, along, out = axes(F)
    p = P("hand", (18.0, -6, 4.3), (24, 3.2, 12), 0.03, {"hand_L": 1}, density=1.15)
    skin = B.near(p.lo, p.hi)
    mid = (knuckles[0] + knuckles[-1]) / 2
    fr = Frame((wrist + mid) / 2 + out * 0.6, out, wrist - mid)
    pl = plane(fr)
    high = lambda *q: fr.local(*q)[2]
    # palm: leather, a pad at the heel and one under the fingers
    rim = Field(lambda *q: high(*q) + 0.68)
    l = p.layer((skin.grow(0.07) & pl.poly([(-2.6, -0.95), (2.6, -0.95), (2.6, 1.7), (-2.6, 1.7)]) & rim) - skin.grow(-0.06), "leather", 0.035)
    under = Field(lambda *q: high(*q) + 0.95)
    for poly in ([(-1.7, -0.8), (1.0, -0.8), (0.95, -0.15), (-1.65, -0.15)], [(-1.7, 0.1), (-0.5, 0.1), (-0.5, 1.4), (-1.3, 1.4)]):
        l = p.layer((skin.grow(0.15) & pl.poly(poly, 0.14) & under) - skin.grow(0.0), "rubber", 0.05)
    # back: a stitched leather saddle that leaves the cloth free towards the thumb
    top_ = Field(lambda *q: -0.75 - high(*q))
    a = pl.poly([(-1.75, -0.8), (-0.6, -1.0), (0.7, -0.95), (1.75, -0.7), (1.3, 0.3), (0.95, 1.5), (-1.2, 1.5), (-1.45, 0.4)], 0.15)
    l = p.layer((skin.grow(0.13) & a & top_) - skin.grow(-0.06), "leather", 0.05)
    l.press(a.grow(-0.12).ring(0.016), 0.04, 0.03)
    for v in (-0.62, 0.0, 0.62):
        l.press(pl.line([(v * 1.25, -0.8), (v, 0.35), (v * 0.8, 1.1)], 0.03), 0.06, 0.12)
    # knuckles: one padded bar, sewn down between the joints
    pads = []
    for v, u in [(1.62, -1.02), (0.6, -1.33), (-0.48, -1.22), (-1.52, -0.86)]:
        o = fr.point(v, u, -0.62)
        q = o + out * march(skin, o, out, 1.6)
        pads.append((q - along * 0.34 + out * -0.12, q + along * 0.16 + out * -0.16))
    f = union(*[capsule(a_, b_, 0.42, 0.38) for a_, b_ in pads])
    link = polyseg([(a_ + b_) / 2 - out * 0.05 for a_, b_ in pads], 0.3)
    l = p.layer(f | link, "leather", 0.1)
    for a_, b_ in pads:
        n = unit(np.cross(b_ - a_, out))
        c_ = (a_ + b_) / 2 + out * 0.4
        g = Frame(c_, out, unit(-along))
        l.press(plane(g, 0.8).rect((0, 0), 0.26, 0.3, 0.12).ring(0.016), 0.04, 0.03)
    # cuff
    ax = unit(F.fore.w + along)
    t = dot(wrist, ax)
    between = lambda a, b: Field(lambda *q: cp.maximum(a - t(*q), t(*q) - b))
    flare = lambda *q: 0.12 + 0.3 * cp.clip((-0.45 - t(*q)) / 1.2, 0, 1) ** 1.3
    l = p.layer(Field(lambda *q: skin(*q) - flare(*q), p.lo, p.hi) & between(-1.75, 0.2) & ~Field(lambda *q: skin(*q) - flare(*q) + 0.16, p.lo, p.hi), "leather", 0.05)
    l.press(between(-1.76, -1.58), -0.04, 0.05, detail=False, paint="nylon")
    l.press(Field(lambda *q: cp.abs(t(*q) + 1.45) - 0.014), 0.04, 0.03)
    p.layer(Field(lambda *q: skin(*q) - 0.12 + 0.75 * cp.clip((-0.8 - t(*q)) / 1.25, 0, 2) ** 2, p.lo, p.hi) & between(-2.1, -0.4), "nylon", 0.05)
    p.layer(Field(lambda *q: skin(*q) - flare(*q) - 0.13, p.lo, p.hi) & between(-0.72, -0.14) & ~skin, "nylon", 0.04)
    o = unit(out - (out @ ax) * ax)
    q = wrist - ax * 0.43
    g = Frame(q + o * (march(skin, q, o, 2.5) + 0.25), o, -ax)
    l = p.layer(box(g, 0.24, 0.42, 0.12, 0.06), "metal", 0.03)
    l.press(plane(g, 0.8).rect((0, 0), 0.09, 0.28, 0.03), 0.12, 0.03, paint="void")
    return p


YIELDS = {"Back": ("back_pouch",), "Wings": ("back_pouch",)}  # the sling stays, its pouch makes room
PIECES = {"helmet_hood": helmet_hood, "helmet_shell": helmet_shell, "helmet_goggles": helmet_goggles, "helmet_mask": helmet_mask, "helmet_cups": helmet_cups, "collar": collar, "chest_jacket": chest_jacket, "chest_pockets": chest_pockets, "harness": harness, "back_pouch": back_pouch, "hanger_strap": hanger_strap, "belt": belt, "belt_fly": belt_fly, "belt_loops": belt_loops, "belt_buckle": belt_buckle, "belt_pouches": belt_pouches}
SIDED = {"pauldron": pauldron, "armband": armband, "elbow": elbow, "bracer": bracer, "hanger": hanger, "thigh": thigh, "thigh_leg": thigh_leg, "thigh_front": thigh_front, "poleyn": poleyn, "knee": knee, "greave": greave, "calf": calf, "boot": boot(False), "toe": boot(True)}
SIDED |= gloves(B, F, pad="leather", hard="leather", stud="metal", sleeve="nylon", trim="leather") | {"hand": hand}
