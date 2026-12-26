"""Vesper: ceremonial strider. Porcelain shells with gold inlay over dark mechanics, a blank egg of a helmet with one gold slit, purple back fins, one golden forearm."""

from functools import lru_cache

import numpy as np
from cupyx.scipy import ndimage as nd
from scipy.interpolate import CubicSpline
from scipy.ndimage import gaussian_filter1d

from body import Body, Limb
from forms import *
from gloves import dye_hands, gloves
from preview import looks
from rig import Rig

SEX, TITLE, CLASS = "female", "Vesper", "Ceremonial strider"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SHEET = {"front": (305, 0), "side": (760, 90), "back": (1233, 180)}
SCALE, CROWN = 14.46, 25
LOOK = looks({
    "coat": ("E3DED4", 0.2, 0),
    "mark": ("E3DED4", 0.2, 0),
    "coat2": ("5F2399", 0.18, 0),
    "coat3": ("B5A0D6", 0.22, 0),
    "accent": ("EDBB5A", 0.28, 0.88),
    "metal": ("55545A", 0.33, 0.9),
    "steel": ("8B8A90", 0.36, 1),
    "rubber": ("242428", 0.78, 0),
    "nylon": ("302F34", 0.9, 0),
    "leather": ("28272C", 0.62, 0),
    "suit": ("35343A", 0.88, 0),
    "visor": ("123450", 0.1, 0.4),
    "glow": ("FFC04A", 0.35, 0),
    "print": ("CB973C", 0.45, 0),
})
HIDE = lambda c: (c[:, 2] > 29.0) & (np.abs(c[:, 0]) < 6)
BARE = lambda p: (p[:, 2] > 29.4 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)  # the bellows stand here


class Part(Part):
    """Large flat faces stop the triangle reduction half way: a breath of noise on the full mesh lets it go on, for the same likeness."""

    def surface(self, base=False, *a, **k):
        v, *rest = super().surface(base, *a, **k)
        return (v + np.random.default_rng(0).normal(0, 0.002, v.shape) if base else v, *rest)


# ---- fair surfaces -----------------------------------------------------------------------------------------
# A cage of flat facets shows in a porcelain reflection. Every big shell here is a piece cut out of a surface that is a
# smooth table of distances, read with cubic splines, so its reflections run without a kink.

class Skin:
    """A surface at distance R(u, v) from a line or a centre. u is an angle in degrees that wraps round, v runs evenly
    from v0 in steps of dv: along the line, or for a ball the height over its middle plane in degrees."""

    DU, PAD = 2.0, 8

    def __init__(self, table, v0, dv, ball=False):
        self.v0, self.dv, self.ball = v0, dv, ball
        P = self.PAD
        a = np.pad(np.asarray(table, float), ((0, 0), (P, P)), mode="wrap")
        a = np.pad(a, ((P, P), (0, 0)), mode="reflect", reflect_type="odd")
        self.coef = nd.spline_filter(cp.asarray(a), order=3).astype("f4")
        rv = np.gradient(a, np.radians(dv) if ball else dv, axis=0)
        ru = np.gradient(a, np.radians(self.DU), axis=1)
        if ball:
            v = v0 + (np.arange(len(a)) - P) * dv
            k = np.maximum(np.cos(np.radians(v)), 0.08)[:, None]
            g = 1 + (rv / a) ** 2 + (ru / a / k) ** 2
        else:
            g = 1 + rv**2 + (ru / a) ** 2
        self.slope = g32(np.sqrt(g))
        self.top = float(a.max())

    def _read(self, u, v, both=True):
        q = cp.stack(cp.broadcast_arrays((v - self.v0) / self.dv + self.PAD, (u % 360) / self.DU + self.PAD))
        r = nd.map_coordinates(self.coef, q, order=3, mode="nearest", prefilter=False)
        return (r, nd.map_coordinates(self.slope, q, order=1, mode="nearest")) if both else r

    def dist(self, x, y, z):
        """Signed distance from the surface, positive outside."""
        u, v, r = self.split(x, y, z)
        a, g = self._read(u, v)
        return (r - a) / g

    def field(self, grow=0.0):
        return Field(lambda *p: self.dist(*p) - grow)

    def between(self, d0, d1):
        """From d0 to d1 off the surface."""
        m, h = (d0 + d1) / 2, (d1 - d0) / 2
        return Field(lambda *p: cp.abs(self.dist(*p) - m) - h)

    def at(self, p):
        p = np.atleast_2d(p)
        return cp.asnumpy(self.dist(*(cp.asarray(p[:, i], "f4") for i in range(3))))

    def normal(self, p, e=0.03):
        n = np.stack([self.at(p + e * d) - self.at(p - e * d) for d in np.eye(3)], 1)
        return n / np.linalg.norm(n, axis=1, keepdims=True)

    def point(self, u, v, lift=0.0):
        u, v = np.broadcast_arrays(np.asarray(u, float), np.asarray(v, float))
        r = cp.asnumpy(self._read(cp.asarray(u.ravel(), "f4"), cp.asarray(v.ravel(), "f4"), False)).astype(float)
        p = self.place(u.ravel(), v.ravel(), r)
        return p + self.normal(p) * lift if lift else p

    def hit(self, p, way, lift=0.0, reach=30.0):
        """Where lines from the points p along `way` first meet the surface."""
        p, way = np.atleast_2d(np.asarray(p, float)), np.asarray(way, float) / np.linalg.norm(way)
        t = np.arange(0, reach, 0.1)
        s = self.at((p[:, None] + t[None, :, None] * way).reshape(-1, 3)).reshape(len(p), -1) - lift
        inside = s < 0
        k = np.where(inside.any(1), inside.argmax(1), s.argmin(1))
        lo, hi = t[np.maximum(k - 1, 0)], t[k]
        for _ in range(12):
            m = (lo + hi) / 2
            d = self.at(p + m[:, None] * way) - lift
            lo, hi = np.where(d > 0, m, lo), np.where(d > 0, hi, m)
        return p + ((lo + hi) / 2)[:, None] * way


class Tube(Skin):
    """Round a limb's line."""

    def __init__(self, limb, table, t0, dt):
        self.limb = limb
        super().__init__(table, t0, dt)

    def split(self, x, y, z):
        t, f, o = self.limb._polar(x, y, z)
        return cp.degrees(cp.arctan2(o, f)), t, cp.sqrt(f * f + o * o)

    def place(self, u, v, r):
        l, a = self.limb, np.radians(u)
        return l.a + v[:, None] * l.w + (r * np.cos(a))[:, None] * l.f + (r * np.sin(a))[:, None] * l.o


class Ball(Skin):
    """Round a centre. u turns about the x axis (0 ahead, 90 up); v is 90 at +x, where the poles lie out of sight."""

    def __init__(self, c, table, dv):
        self.c = np.array(c, float)
        super().__init__(table, -90.0, dv, True)

    def split(self, x, y, z):
        x, y, z = cp.broadcast_arrays(x - float(self.c[0]), y - float(self.c[1]), z - float(self.c[2]))
        r = cp.sqrt(x * x + y * y + z * z) + 1e-6
        return cp.degrees(cp.arctan2(z, -y)), cp.degrees(cp.arcsin(cp.clip(x / r, -1, 1))), r

    def place(self, u, v, r):
        a, b = np.radians(u), np.radians(v)
        return self.c + np.stack([r * np.sin(b), -r * np.cos(b) * np.cos(a), r * np.cos(b) * np.sin(a)], 1)


ANGLES = np.arange(0, 360, Skin.DU)


def reach(limb, ts, angles, soft=0.8, clip=None, far=9.0):
    """The body's radius round a limb's line at every t and angle."""
    r = np.arange(0, far, 0.05)
    a = np.radians(angles)
    d = np.cos(a)[:, None] * limb.f + np.sin(a)[:, None] * limb.o
    out = np.zeros((len(ts), len(angles)))
    for i, t in enumerate(ts):
        p = limb.axis(t) + d[:, None] * r[None, :, None]
        s = B.at(p.reshape(-1, 3), soft)
        if clip is not None:
            s = np.maximum(s, clip(p.reshape(-1, 3)))
        s = s.reshape(len(angles), -1)
        k = np.maximum((s >= 0).argmax(1), 1)
        k[s[:, 0] >= 0] = 1
        j = np.arange(len(angles))
        out[i] = r[k - 1] + 0.05 * np.clip(-s[j, k - 1] / np.maximum(s[j, k] - s[j, k - 1], 1e-6), 0, 1)
    return out


def knots(at, x):
    """A smooth curve through {place: value} read at x."""
    k = sorted(at)
    return CubicSpline(k, np.array([at[i] for i in k], float), axis=0, bc_type="natural")(np.clip(x, k[0], k[-1]))


def sleeve(limb, t0, t1, gap, soft=0.9, waves=4, along=1.1, clip=None, extra=None):
    """The skin of a limb plate: the flesh reduced to its few longest waves round the limb and evened out along it, plus
    a gap. gap: {t: number or {angle: number}}."""
    dt = 0.25
    ts = np.arange(t0, t1 + dt, dt)
    a = reach(limb, ts, ANGLES, soft, clip)
    a = gaussian_filter1d(a, along / dt, axis=0, mode="nearest")
    f = np.fft.rfft(a, axis=1)
    f *= np.exp(-((np.arange(f.shape[1]) / (waves + 0.5)) ** 4))
    a = np.fft.irfft(f, a.shape[1], axis=1)
    rows = {}
    for t, g in gap.items():
        if isinstance(g, dict):
            k = sorted(g)
            s = CubicSpline(k + [k[0] + 360], [g[i] for i in k] + [g[k[0]]], bc_type="periodic")
            rows[t] = s((ANGLES - k[0]) % 360 + k[0])
        else:
            rows[t] = np.full(len(ANGLES), float(g))
    a = a + (knots(rows, ts) if len(rows) > 1 else next(iter(rows.values())))
    if extra is not None:
        a = extra(ts[:, None], ANGLES[None], a)
    return Tube(limb, gaussian_filter1d(a, 0.45 / dt, axis=0, mode="nearest"), t0, dt)


def harmonics(c, target, weight=None, degree=12, calm=2e-6, even=True):
    """A ball skin through target(directions) -> radii, made of its lowest spherical waves; calm irons it out."""
    from scipy.special import lpmv, gammaln

    def basis(u, v):
        s, m_ = np.sin(np.radians(v)), np.radians(u)
        out, size = [], []
        for l in range(degree + 1):
            for m in range(l + 1):
                if even and (l + m) % 2:
                    continue
                k = np.sqrt((2 * l + 1) / (4 * np.pi) * np.exp(gammaln(l - m + 1) - gammaln(l + m + 1)))
                p = k * lpmv(m, l, s)
                for w in (np.cos, np.sin) if m else (np.cos,):
                    out.append(p * w(m * m_))
                    size.append((l * (l + 1)) ** 2)
        return np.stack(out, -1), np.array(size, float)

    dv = 2.0
    v = np.arange(-90, 90 + dv, dv)
    u, w = np.meshgrid(ANGLES, v)
    a, b = np.radians(u), np.radians(w)
    d = np.stack([np.sin(b), -np.cos(b) * np.cos(a), np.cos(b) * np.sin(a)], -1).reshape(-1, 3)
    r = target(d)
    k = np.cos(b).ravel() * (1 if weight is None else weight(d))
    k = np.where(np.isfinite(r), k, 0)
    M, size = basis(u.ravel(), w.ravel())
    A = M.T @ (M * k[:, None]) / k.sum() + calm * np.diag(size)
    x = np.linalg.solve(A, M.T @ (k * np.nan_to_num(r)) / k.sum())
    return Ball(c, (M @ x).reshape(u.shape), dv)


# ---- outlines and plates -----------------------------------------------------------------------------------

def bow(points, closed=True, pace=0.13):
    """A smooth line through points; a third number marks a sharp corner."""
    p = np.array([q[:2] for q in points], float)
    hard = [i for i, q in enumerate(points) if len(q) > 2]

    def run(q, bc):
        d = np.maximum(np.linalg.norm(np.diff(q, axis=0), axis=1), 1e-6)
        s = np.r_[0, np.cumsum(d**0.7)]
        c = CubicSpline(s, q, bc_type=bc)
        n = max(2, int(np.ceil(d.sum() / pace)) + 1)
        fine = c(np.linspace(0, s[-1], 40 * n))
        l = np.r_[0, np.cumsum(np.linalg.norm(np.diff(fine, axis=0), axis=1))]
        return np.stack([np.interp(np.linspace(0, l[-1], n), l, fine[:, i]) for i in (0, 1)], 1)

    if closed:
        if not hard:
            return run(np.vstack([p, p[:1]]), "periodic")[:-1]
        p, hard = np.roll(p, -hard[0], 0), [i - hard[0] for i in hard] + [len(p)]
        p = np.vstack([p, p[:1]])
    else:
        hard = [0] + [i for i in hard if 0 < i < len(p) - 1] + [len(p) - 1]
    out = [run(p[a : b + 1], "natural") if b - a > 1 else straight(p[a], p[b], pace) for a, b in zip(hard, hard[1:])]
    out = np.vstack([q[:-1] for q in out] + ([] if closed else [out[-1][-1:]]))
    return out


def straight(a, b, pace):
    n = max(2, int(np.ceil(np.linalg.norm(b - a) / pace)) + 1)
    return a + (b - a) * np.linspace(0, 1, n)[:, None]


def whole(points):
    """The left half of an outline, from the middle at one end to the middle at the other, and its mirror image."""
    return list(points) + [(-q[0], *q[1:]) for q in points[::-1] if abs(q[0]) > 1e-6]


class View:
    """How outlines are drawn on a skin: 'turn' (angle, length) round a limb about a middle angle and mean radius, or the
    plain 'front', 'rear' (x, z) and 'flank' (y, z)."""

    def __init__(self, skin, kind, middle=90.0, r0=3.0, edge=None):
        self.skin, self.kind, self.mid, self.r0 = skin, kind, middle, r0
        if kind == "turn":
            split = skin.split

            def fn(*p):
                u, t, _ = split(*p)
                return ((u - middle + 180) % 360 - 180) * float(np.pi / 180 * r0), t

            self.chart = Chart(fn)
        else:
            self.chart = {"front": front, "rear": rear, "flank": flank}[kind](edge)

    def flat(self, points):
        if self.kind != "turn":
            return points
        k = np.pi / 180 * self.r0
        return [((q[0] - self.mid) * k, *q[1:]) for q in points]

    def raise_(self, q, lift=0.0):
        """Points of the drawing laid on the skin."""
        s, z = self.skin, np.zeros(len(q))
        if self.kind == "turn":
            return s.point(q[:, 0] / (np.pi / 180 * self.r0) + self.mid, q[:, 1], lift)
        if self.kind == "flank":
            return s.hit(np.stack([z + 16, q[:, 0], q[:, 1]], 1), (-1, 0, 0), lift)
        k = -1 if self.kind == "front" else 1
        return s.hit(np.stack([q[:, 0], z + 16 * k, q[:, 1]], 1), (0, -k, 0), lift)

    def shape(self, points, grow=0.0):
        return Shape(self, bow(self.flat(points)), grow)

    def path(self, points, lift=0.0):
        """An open line on the skin."""
        return self.raise_(bow(self.flat(points), False), lift)

    def line(self, points, r, lift=0.0):
        return polyseg(self.path(points, lift), r)

    def spot(self, a, b, lift=0.0, up=(0, 0, 1)):
        """A frame on the skin."""
        p = self.raise_(np.array(self.flat([(a, b)]), float), lift)
        return Frame(p[0], self.skin.normal(p)[0], up)


def within(q, g):
    """Which of the points g lie inside the polygon q."""
    a, b = q[None], np.roll(q, -1, 0)[None]
    x, y = g[:, None, 0], g[:, None, 1]
    with np.errstate(divide="ignore", invalid="ignore"):
        k = ((a[..., 1] > y) != (b[..., 1] > y)) & (x < (b[..., 0] - a[..., 0]) * (y - a[..., 1]) / (b[..., 1] - a[..., 1]) + a[..., 0])
    return k.sum(1) % 2 == 1


class Shape:
    """A closed outline drawn in a view."""

    def __init__(self, view, q, grow=0.0):
        self.view, self.q = view, q
        self.f = view.chart.poly(q)
        if grow:
            self.f = self.f.grow(grow)
        self._loop = {}
        # bounds: the outline and what lies inside it, on the skin
        lo, hi = q.min(0), q.max(0)
        g = np.stack(np.meshgrid(np.linspace(lo[0], hi[0], 24), np.linspace(lo[1], hi[1], 24)), -1).reshape(-1, 2)
        g = np.vstack([g[within(q, g)], q])
        p = view.raise_(g)
        self.lo, self.hi = p.min(0) - grow, p.max(0) + grow

    def loop(self, lift=0.0):
        if lift not in self._loop:
            p = self.view.raise_(self.q, lift)
            self._loop[lift] = np.vstack([p, p[:1]])
        return self._loop[lift]

    def rim(self, r, lift=0.0):
        return polyseg(self.loop(lift), r)


def near(field, lo, hi):
    return Field(field.fn, lo, hi)


def shell(p, shape, mat="coat", lift=0.0, thick=0.5, rim=(0.2, 0.13), bevel=0.035, trim=None, holes=(), sym=False, pad=0.25, gap=0.0, cut=None):
    """A plate cut out of a skin. trim: (width, drop, material) lays a second, slightly larger and lower plate under it,
    seen as a fine edge. holes: outlines cut out of it. pad: how far the dark filling behind it keeps from the edge."""
    s = shape.view.skin
    both = (lambda f: f.sym()) if sym else (lambda f: f)

    def slab_(d0, d1, grow):
        f = s.between(d0, d1) & shape.f.grow(grow - gap)
        for h in holes:
            f = f - h.f.grow(-grow)
        if cut is not None:
            f = f & cut
        return both(near(f, shape.lo - (thick + 0.25), shape.hi + (0.35 + max(lift, 0) + grow)))

    if pad is not None:
        flesh = B.field(-0.15, 0.4)
        f = Field(lambda *q: cp.maximum(s.dist(*q) - (lift - 0.55 * thick), -flesh(*q))) & shape.f.grow(-pad)
        for h in holes:
            f = f - h.f.grow(-pad)
        if cut is not None:
            f = f & cut
        p.layer(both(near(f, shape.lo - 1.6, shape.hi + 0.3)), "rubber", 0.05)
    if trim:
        w, drop, m = trim
        p.layer(slab_(lift - drop - 0.12, lift - drop, w), m, 0.025)
    l = p.layer(slab_(lift - thick, lift, 0.0), mat, bevel)
    if rim:
        for h in (shape, *holes):
            l.press(both(h.rim(rim[0] / 2 + gap, lift)), rim[1], rim[0], detail=False)
    return l


def liner(p, shape, d0, d1, sym=False, inset=0.07, mat="leather"):
    """Padding right behind a plate, so that its edge never shows an empty shell."""
    f = near(shape.view.skin.between(d0, d1) & shape.f.grow(-inset), shape.lo + min(d0, 0) - 0.3, shape.hi + 0.3)
    return p.layer(f.sym() if sym else f, mat, 0.07)


def inlay(l, path, w=0.05, depth=-0.035, sym=False, mat="accent"):
    """A fine line of gold laid into a plate, standing a hair above it."""
    f = polyseg(path, w)
    l.press(f.sym() if sym else f, depth, 0.04, paint=mat)
    return l


def hair(l, path, w=0.024, depth=0.12, sym=False):
    """A panel gap: narrow, sharp, dark at the bottom."""
    f = polyseg(path, w)
    return l.press(f.sym() if sym else f, depth, 0.03, paint="void")


def pin(p, l, fr, r=0.15, mat="accent", sym=False, socket=6):
    """A small flush fastener."""
    for f in (fr, mirrored(fr)) if sym else (fr,):
        g = l.on(f.o + f.w * 1.2, -f.w, f.u)
        p.bolt(l, g, r, mat, sink=0.07, head=0.07, socket=socket)


def slit(l, fr, w=0.3, h=0.06, turn=0.0, depth=0.16, mat="void", sym=False):
    """A dark slot fastener."""
    for f, k in ((fr, 1), (mirrored(fr), -1)) if sym else ((fr, 1),):
        l.press(plane(f, 0.5).rect((0, 0), w, h, h * 0.9, turn * k), depth, 0.05, paint=mat)


# ---- head --------------------------------------------------------------------------------------------------

EGG = (0.0, 0.1, 34.4)


def egg():
    """The head: one unbroken egg, set by its widths and its profile on the sheet."""
    zs = np.array([30.15, 30.4, 31, 32, 33, 34, 35, 36, 37, 38, 38.5, 38.95])
    X = np.array([0, 0.75, 1.4, 2.12, 2.63, 2.93, 3.05, 3.0, 2.7, 2.03, 1.45, 0.0])
    yf = np.array([-2.3, -2.5, -2.9, -3.42, -3.78, -3.97, -3.9, -3.62, -3.1, -2.12, -1.3, 0.1])
    yb = np.array([-2.2, -1.3, 0.35, 1.95, 2.85, 3.4, 3.68, 3.66, 3.27, 2.38, 1.6, 0.15])
    wide = CubicSpline(zs, X**2)
    ahead, behind = CubicSpline(zs, yf), CubicSpline(zs, yb)

    def target(d):
        t = np.linspace(1.5, 6.5, 401)
        p = np.array(EGG) + d[:, None] * t[None, :, None]
        z = np.clip(p[..., 2], zs[0], zs[-1])
        a, f, b = np.sqrt(np.maximum(wide(z), 1e-4)), ahead(z), behind(z)
        m = f * 0.42 + b * 0.58
        q = np.where(p[..., 1] < m, (p[..., 1] - m) / (f - m), (p[..., 1] - m) / (b - m))
        s = np.hypot(p[..., 0] / a, q) - 1 + 10 * np.abs(p[..., 2] - z)
        k = np.maximum((s >= 0).argmax(1), 1)
        j = np.arange(len(d))
        return t[k - 1] + (t[1] - t[0]) * np.clip(-s[j, k - 1] / (s[j, k] - s[j, k - 1]), 0, 1)

    return harmonics(EGG, target, degree=14, calm=6e-8)


def oval(a, b, n=48):
    t = np.linspace(0, 2 * np.pi, n, endpoint=False)
    return np.stack([a * np.cos(t), b * np.sin(t)], 1)


SEAM = [(3.9, 38.42), (3.05, 37.35), (2.35, 36.4), (1.78, 35.55), (1.3, 34.6), (0.85, 33.55), (0.3, 32.7), (-0.4, 31.92), (-1.25, 31.18), (-2.25, 30.5), (-3.1, 29.9)]  # the back edge of the face, seen from the side


def helmet(side):
    """An egg in two half shells; a flat strip of gold light lies in the dark slit between them. A skull plate behind, a purple band under it."""
    p = Part("helmet", (-3.9, -4.6, 29.4), (3.9, 4.6, 39.6), 0.03, {"head": 1}, density=1.5)
    s = egg()
    v, rv = View(s, "flank"), View(s, "rear", edge=0.6)
    lo, hi = np.array((-3.4, -4.4, 29.8)), np.array((3.4, 4.2, 39.2))
    box_ = lambda f: near(f, lo, hi)
    x_ = lambda a, b: Field(lambda x, y, z: cp.maximum(a - cp.abs(x), cp.abs(x) - b))
    ch = v.chart
    p.layer(box_(s.field(-0.26)), "rubber", 0.05)
    edge = bow(SEAM, False)
    face = ch.poly(np.vstack([edge, [(-6, 29), (-6, 41), (3.9, 41)]]))
    # the slit: wide over the face, narrow over the crown; its floor is dark and carries a strip of light with straight edges, pointed at both ends
    def beside(x, y, z):
        k = cp.clip((z - 35.3) / 2.2, 0, 1)
        return cp.abs(x) - 0.26 + 0.13 * k * k * (3 - 2 * k)
    open_ = Field(beside)
    k = p.layer(box_(s.between(-0.75, -0.1) & x_(-1, 0.4)) & face.grow(-0.1), "void", 0.02)  # any deeper and sight.py takes parts of it for hidden
    k.paint(Field(lambda x, y, z: cp.maximum(cp.maximum(cp.abs(x) - 0.14, y), cp.maximum(z - 36.3 + 6.0 * cp.abs(x), 30.95 - z + 2.0 * cp.abs(x)))), "glow")
    # face
    ear = v.spot(1.5, 34.15)
    ear = Frame(ear.o, ear.w + (0.35, 0, 0), (0, 0.42, 1))
    hole = (slab(ear, oval(1.12, 1.5), -2, 2) | slab(mirrored(ear), oval(1.12, 1.5), -2, 2))
    l = p.layer((box_(s.between(-0.42, 0.0) & face.grow(-0.05)) - box_(open_)) - hole, "coat", 0.03)
    l.press(polyseg_edge(face), 0.09, 0.15, detail=False)
    l.press(Field(lambda *q: cp.abs(open_(*q)) - 0.08), 0.08, 0.12, detail=False)
    p.layer(box_(s.between(-0.42, -0.13) & x_(0.5, 9) & face.grow(0.05) & above(30.75)), "accent", 0.02)
    hair(l, v.path([(1.32, 35.75), (0.75, 36.3), (0.05, 36.45), (-0.45, 35.95), (-0.78, 34.9), (-1.25, 33.2), (-1.85, 31.4), (-2.05, 30.75)]), 0.018, 0.08, sym=True)
    # skull plate behind the seam, let down a little, with two gold rails
    low = [(1.95, 35.4), (2.5, 35.16), (3.1, 35.02), (3.6, 34.98)]
    skull = ch.poly(np.vstack([edge[: len(edge) * 3 // 11], bow([(1.72, 35.42), *low], False), [(5, 34.98), (5, 38.42)]]))
    l = p.layer(box_(s.between(-0.42, -0.02) & skull.grow(-0.05) & x_(0.05, 9)), "mark", 0.03)
    l.press(polyseg_edge(skull), 0.08, 0.14, detail=False)
    p.layer(box_(s.between(-0.42, -0.14) & skull.grow(0.03)), "accent", 0.02)
    inlay(l, rv.path([(1.62, 38.4), (1.5, 37.4), (1.3, 36.3), (1.08, 34.9)], -0.02), 0.065, 0.06, sym=True)
    for x in (0.55, -0.55):
        slit(l, rv.spot(x, 35.62), 0.13, 0.04)
    hair(l, rv.path([(0.0, 36.2), (0.7, 36.2), (1.2, 36.28)], -0.02), 0.018, 0.08, sym=True)
    # band at the nape
    band_ = ch.poly(bow([(1.5, 34.9, 1), (2.4, 34.92), (3.2, 34.8), (5, 34.76, 1), (5, 33.42, 1), (3.3, 33.36), (2.6, 33.2), (1.9, 33.05), (1.35, 33.1, 1), (1.2, 34.0)]))
    p.layer(box_(s.between(-0.5, -0.24) & band_.grow(0.05)), "accent", 0.02)
    l = p.layer(box_(s.between(-0.5, -0.1) & band_.grow(-0.04)), "coat2", 0.03)
    l.press(polyseg_edge(band_), 0.09, 0.14, detail=False)
    for x in (0.95, -0.95):
        hair(l, rv.path([(x, 34.9), (x * 0.8, 33.3)], -0.1), 0.022, 0.1)
    for z in (34.36, 34.1, 33.84):
        l.press(rv.chart.rect((0, z), 0.42, 0.055, 0.05), 0.14, 0.04, paint="void")
    # ear: a purple disc in a gold ring
    for m in (1, -1):
        g = Frame(ear.o * (m, 1, 1), ear.w * (m, 1, 1), (0, 0.42, 1))
        p.layer(slab(g, oval(1.06, 1.44), -1.0, 0.1), "accent", 0.03)
        l = p.layer(slab(g, oval(0.92, 1.3), -1.0, 0.24), "coat2", 0.04)
        l.press(plane(g, 1.5).poly(oval(0.94, 1.32)).ring(0.1), 0.12, 0.2, detail=False)
        l.press(plane(g, 1.5).poly(oval(0.58, 0.92)).ring(0.05), 0.14, 0.05, carve=True, paint="accent")
        l.press(plane(g, 1.5).poly(oval(0.5, 0.84)), -0.07, 0.1, detail=False)
        l.press(plane(g, 1.5).rect((0, 0), 0.05, 0.4, 0.04), 0.12, 0.04, paint="void")
    # jaw: a dark rail behind the lower edge of the face
    rail = bow([(1.0, 33.0), (0.55, 32.35), (-0.1, 31.62), (-0.85, 31.0), (-1.6, 30.55)], False)
    l = p.layer(box_(s.between(-0.62, -0.22)) & ch.line(rail, 0.3) & x_(0.35, 9), "metal", 0.03)
    for q in ((0.62, 32.45), (0.12, 31.86), (-0.42, 31.35)):
        l.press(ch.line([np.array(q) + (-0.12, 0.14), np.array(q) + (0.14, -0.16)], 0.05), 0.12, 0.05, paint="void")
    return p


def polyseg_edge(f, r=0.075):
    """The band along an outline drawn from the side."""
    return Field(lambda *p: cp.abs(f(*p)) - r)


# ---- trunk -------------------------------------------------------------------------------------------------

@lru_cache(None)
def trunk(kind=""):
    """One fair surface for all plates from the throat to the hips: rounded sections with a broad front. Heights are z."""
    rows_ = {  # z: front, side, back, squareness of the front
        30: (-1.6, 2.5, 2.6, 2.2), 29: (-1.95, 3.2, 3.2, 2.2), 28: (-2.45, 4.15, 4.2, 2.3), 27: (-3.15, 4.95, 4.85, 2.45), 26: (-4.0, 5.45, 5.15, 2.6), 25: (-4.85, 5.7, 5.25, 2.75),
        24: (-5.5, 5.82, 5.2, 2.9), 23: (-5.88, 5.85, 5.05, 2.95), 22: (-6.0, 5.8, 4.8, 2.95), 21: (-5.95, 5.68, 4.5, 2.9), 20: (-5.8, 5.5, 4.2, 2.8), 19: (-5.6, 5.3, 3.95, 2.7), 18: (-5.42, 5.18, 3.7, 2.6),
        17: (-5.32, 5.12, 3.52, 2.5), 16: (-5.28, 5.18, 3.45, 2.5), 15: (-5.28, 5.38, 3.55, 2.5), 14: (-5.28, 5.72, 3.9, 2.45), 13: (-5.24, 6.15, 4.5, 2.4), 12: (-5.15, 6.6, 5.1, 2.35), 11: (-5.0, 6.95, 5.6, 2.3),
        10: (-4.74, 7.2, 5.9, 2.3), 9: (-4.38, 7.4, 6.05, 2.3), 8: (-3.84, 7.5, 6.2, 2.3), 7: (-3.2, 7.5, 5.95, 2.3), 6: (-2.5, 7.4, 5.35, 2.3), 5: (-1.86, 7.3, 4.55, 2.3), 4: (-1.4, 7.2, 3.6, 2.3)}
    if kind == "collar":  # the same shoulders, but standing up round the throat instead of closing in
        rows_ |= {31: (-2.75, 3.75, 3.95, 2.1), 30: (-2.5, 3.45, 3.7, 2.1), 29: (-2.45, 3.6, 3.75, 2.15), 28: (-2.7, 4.2, 4.2, 2.3)}
    z = np.array(sorted(rows_), float)
    q = CubicSpline(z, np.array([rows_[int(i)] for i in z]))
    dt = 0.25
    ts = np.arange(30 - z[-1], 26 + dt, dt)
    q = gaussian_filter1d(q(30 - ts), 1.0 / dt, axis=0, mode="nearest")
    f, w, b, n = (q[:, i : i + 1] for i in range(4))
    a = np.radians(ANGLES)[None]
    s, c = np.abs(np.sin(a)) + 1e-9, np.cos(a)
    k = 0.5 + 0.5 * np.tanh(c / 0.35)
    d, m = np.where(c > 0, 0.2 - f, b - 0.2), n * k + 2.6 * (1 - k)
    r = ((s / w) ** m + (np.abs(c) / d + 1e-9) ** m) ** (-1 / m)
    A = (ANGLES + 180) % 360 - 180
    r = gaussian_filter1d(r, 5.0 / Skin.DU, axis=1, mode="wrap")
    if kind in ("chest", "collar"):  # a soft keel, and a chest that stands out a little over the ribs
        up = np.exp(-(((30 - ts) - 22.9) / 2.3) ** 2)[:, None]
        r = r + 0.22 * up * np.exp(-((A / 52) ** 4)) + 0.17 * np.exp(-(np.hypot(A, 2.5) - 2.5) / 9.0) * np.exp(-(((30 - ts) - 21.5) / 4.2) ** 4)[:, None]
        r = gaussian_filter1d(r, 1.6 / Skin.DU, axis=1, mode="wrap")
    if kind == "back":  # a ridge down the spine
        g = (ANGLES - 180 + 180) % 360 - 180
        r = r + 0.2 * np.exp(-(np.hypot(g, 3) - 3) / 10.0)
    return Tube(F.torso, r, ts[0], dt)


@lru_cache(None)
def face(kind="", middle=0.0):
    return View(trunk(kind), "turn", middle, 5.5)


def on_trunk(points, rear=False, full=False):
    """(x, z) read from the front or the rear as (angle, length) on the trunk; numbers over 12 are angles from the middle."""
    out = []
    for q in points:
        x, z = float(q[0]), float(q[1])
        a = abs(x)
        if a <= 12:
            u = np.arange(0, 88, 0.5)
            r = trunk().point(180 - u if rear else u, np.full(len(u), 30 - z))[:, 0]
            k = r.argmax()
            a = np.interp(a, r[: k + 1], u[: k + 1])
        out.append((np.sign(x) * a if x else 0.0, 30 - z, *q[2:]))
    if full:
        out = whole(out)
    return [(180 - q[0], *q[1:]) if rear else q for q in out]


def front_(points, kind="", full=True, grow=0.0):
    return face(kind, 0.0).shape(on_trunk(points, False, full), grow)


def rear_(points, kind="", full=True, grow=0.0):
    return face(kind, 180.0).shape(on_trunk(points, True, full), grow)


def fline(points, lift=0.0, kind=""):
    return face(kind, 0.0).path(on_trunk(points), lift)


def rline(points, lift=0.0, kind=""):
    return face(kind, 180.0).path(on_trunk(points, True), lift)


def fspot(x, z, lift=0.0, kind=""):
    q = on_trunk([(x, z)])[0]
    return face(kind, 0.0).spot(q[0], q[1], lift)


def rspot(x, z, lift=0.0, kind=""):
    q = on_trunk([(x, z)], True)[0]
    return face(kind, 180.0).spot(q[0], q[1], lift)


CHEST = [(0, 25.75), (1.5, 26.45), (2.9, 27.0), (3.75, 26.95, 1), (4.35, 25.6), (4.75, 24.2), (60, 22.9), (76, 21.7), (80, 20.75, 1), (62, 20.75), (46, 20.45), (2.75, 19.4), (1.78, 18.1), (1.42, 16.7), (1.28, 15.7, 1), (0, 15.1)]
LENS = [(1.95, 17.75, 1), (2.45, 18.95), (3.45, 19.75), (57, 20.1), (66, 20.05, 1), (55, 19.1), (3.3, 18.3)]


def chest(side):
    """One breastplate with a soft keel, drawn down into a tabard; pearl ribs with a dark glass eye on either side; two pearl
    wings that stand round the throat and run down into lapels."""
    p = Part("chest", (-6.4, -7.2, 14.4), (6.4, 4.7, 30.6), 0.034, {"spine4": 1})
    lens = front_(LENS, full=False)
    ribs = front_([(1.0, 21.6, 1), (60, 21.9), (97, 21.7, 1), (99, 20.3), (100, 18.7, 1), (80, 18.45), (60, 17.9), (3.0, 16.9), (1.95, 16.2), (1.0, 15.75, 1)], full=False)
    l = shell(p, ribs, "coat", -0.12, 0.42, (0.17, 0.12), trim=(0.05, 0.1, "accent"), holes=(lens,), sym=True)
    p.layer(near(trunk().between(-0.6, -0.3) & lens.f.grow(0.25), lens.lo - 1, lens.hi + 0.5).sym(), "visor", 0.03)
    for k in (0.33, 0.66):  # fins behind the glass
        q = fline([(2.3 + 1.6 * k, 19.9), (2.55 + 2.3 * k, 18.2)], -0.27)
        p.layer(near(polyseg(q, 0.055), q.min(0) - 0.2, q.max(0) + 0.2).sym(), "metal", 0.0)
    hair(l, fline([(60, 21.6), (70, 20.2), (74, 19.4), (72, 18.0)], -0.12), sym=True)
    inlay(l, fline([(2.35, 16.95), (3.6, 17.75), (62, 18.7), (90, 19.2)], -0.12), 0.045, sym=True)
    slit(l, fspot(88, 20.4, -0.12), 0.16, 0.045, sym=True)
    # breastplate
    main = front_(CHEST, "chest")
    k = front_([(0, 24.35, 1), (0.1, 24.0), (0.1, 21.9), (0, 21.5, 1)], "chest")
    pad_ = main.f.grow(0.42)
    q = p.layer(near(trunk("chest").between(-1.05, -0.42) & pad_ & above(21.0), (-6.3, -7.0, 20.9), (6.3, 0.6, 27.4)), "leather", 0.08)
    q.press(near(main.f.grow(0.1).ring(0.03), (-6.3, -7.0, 20.9), (6.3, 0.6, 27.4)), 0.08, 0.06)
    l = shell(p, main, "coat2", 0.2, 0.5, (0.24, 0.16), trim=(0.075, 0.12, "accent"), pad=0.3)
    # flat raised field in the middle, let into the plate with a step
    fld = front_([(0, 24.75), (0.7, 25.0), (1.4, 25.3, 1), (1.62, 24.2), (1.66, 22.4), (1.4, 20.4), (0.98, 18.4), (0.72, 16.6, 1), (0, 16.2)], "chest")
    l.press(near(fld.rim(0.05, 0.2), fld.lo - 0.3, fld.hi + 0.4), 0.13, 0.06, detail=False)
    inlay(l, fline([(1.4, 25.3), (2.4, 25.72), (3.4, 25.82), (4.3, 25.55)], 0.2, "chest"), 0.035, sym=True)
    hair(l, fline([(1.62, 21.9), (3.2, 21.35), (56, 21.3), (74, 21.7)], 0.2, "chest"), 0.022, sym=True)
    # the gold slit that answers the one in the helmet
    l.cut(near(k.f, k.lo - 1, k.hi + 1))
    p.layer(near(trunk("chest").between(-0.45, -0.12) & k.f.grow(0.2), k.lo - 1, k.hi + 1), "void", 0.0)
    p.layer(near(trunk("chest").between(-0.3, 0.17) & k.f.ring(0.045), k.lo - 1, k.hi + 1), "accent", 0.02)
    inlay(l, fline([(0, 20.7), (0, 17.0)], 0.2, "chest"), 0.045)
    for x, z in ((3.45, 26.35), (4.35, 22.6), (66, 21.15)):
        pin(p, l, fspot(x, z, 0.2, "chest"), 0.15, sym=True)
    # the collar's wings and the gem at the throat: part of this piece, so that they lie over the breastplate on every body
    g = front_([(0, 28.45), (0.5, 28.35, 1), (0.98, 27.55, 1), (0.6, 26.4), (0, 25.4, 1)], "collar")
    l = shell(p, g, "metal", 0.06, 0.34, (0.17, 0.12), trim=(0.05, 0.1, "accent"), pad=None)
    k = front_([(0, 27.95, 1), (0.085, 27.6), (0.085, 26.9), (0, 26.55, 1)], "collar")
    l.press(near(k.f, k.lo - 1, k.hi + 1), 0.12, 0.04, paint="glow")
    w = front_([(0, 24.95, 1), (1.4, 25.85), (2.75, 26.55), (3.7, 26.9), (70, 27.35), (84, 27.85), (98, 28.25), (111, 28.4), (124, 28.3, 1), (131, 28.95), (128, 29.95, 1), (108, 29.95), (84, 29.5), (62, 28.7), (44, 27.95), (1.55, 27.0), (0.75, 26.35), (0, 25.85, 1)], "collar", full=False)
    l = shell(p, w, "coat", 0.38, 0.62, (0.17, 0.12), trim=(0.055, 0.1, "accent"), sym=True, pad=0.3)
    hair(l, fline([(3.25, 26.75), (54, 28.35)], 0.38, "collar"), sym=True)
    inlay(l, fline([(0.55, 25.75), (1.75, 26.65), (54, 27.75), (78, 28.6), (104, 29.15), (127, 29.2)], 0.38, "collar"), 0.04, sym=True)
    for x, z in ((66, 27.75), (112, 28.8)):
        pin(p, l, fspot(x, z, 0.38, "collar"), 0.13, sym=True)
    return p


def back(side):
    """A spine of overlapping purple chevrons between two wings, golden shoulder blades and pearl ribs."""
    p = Part("back", (-6.4, -0.6, 14.6), (6.4, 7.0, 28.2), 0.032, {"spine4": 1})
    ribs = rear_([(1.0, 21.0, 1), (3.0, 22.2), (60, 22.4), (77, 21.7, 1), (78, 20.3), (79, 18.75, 1), (60, 18.4), (3.0, 17.75), (1.9, 16.7), (1.0, 15.6, 1)], full=False)
    l = shell(p, ribs, "coat", -0.12, 0.42, (0.17, 0.12), trim=(0.05, 0.1, "accent"), sym=True)
    inlay(l, rline([(2.2, 17.75), (3.3, 18.65), (52, 19.2), (76, 19.7)], -0.12), 0.045, sym=True)
    hair(l, rline([(3.5, 21.3), (4.0, 20.0), (3.6, 18.9)], -0.12), sym=True)
    for x, z in ((4.35, 20.6), (68, 20.6)):
        slit(l, rspot(x, z, -0.12), 0.15, 0.045, sym=True)
    # golden shoulder blades
    s = rear_([(2.6, 26.6, 1), (3.35, 26.1), (4.0, 25.2, 1), (4.3, 24.0), (3.95, 22.4), (3.0, 20.5), (2.3, 19.6, 1), (2.0, 21.5), (2.1, 24.5)], full=False)  # clear of the shoulder when the arm hangs
    l = shell(p, s, "accent", 0.2, 0.55, (0.2, 0.14), sym=True)
    hair(l, rline([(4.25, 24.5), (3.5, 23.9), (2.85, 22.6), (2.6, 21.0)], 0.2), sym=True)
    for x, z in ((3.55, 25.1), (3.65, 23.0), (3.0, 21.5)):
        slit(l, rspot(x, z, 0.2), 0.13, 0.05, 60, sym=True)
    # purple wings beside the spine
    s = rear_([(1.2, 27.2, 1), (2.3, 26.9), (3.05, 25.9, 1), (3.0, 24.2), (2.45, 22.0), (1.75, 19.9), (0.95, 17.9, 1), (0.6, 20.0), (0.7, 24.0)], "back", full=False)
    l = shell(p, s, "coat2", 0.3, 0.5, (0.2, 0.14), trim=(0.05, 0.12, "accent"), sym=True)
    hair(l, rline([(2.3, 25.7), (1.95, 23.4), (1.35, 20.6)], 0.3, "back"), sym=True)
    # chevrons, each lying on the next
    for pts, lift, m in (([(0, 19.6), (0.62, 20.1), (0.9, 20.6, 1), (0.78, 18.6), (0.55, 16.6), (0.3, 15.6, 1), (0, 15.4)], 0.36, "coat2"),
                         ([(0, 22.6), (0.8, 23.1), (1.22, 23.6, 1), (1.05, 21.6), (0.72, 19.9), (0, 18.75, 1)], 0.5, "coat3"),
                         ([(0, 25.6), (0.95, 26.4), (1.65, 27.35, 1), (1.72, 25.6), (1.35, 23.5), (0.8, 22.1), (0, 21.05, 1)], 0.66, "coat2")):
        s = rear_(pts, "back")
        l = shell(p, s, m, lift, 0.42, (0.18, 0.12), trim=(0.045, 0.1, "accent"), pad=0.3)
        z = [q[1] for q in pts]
        if m == "coat2":
            inlay(l, rline([(0, max(z) - 1.9), (0, min(z) + 0.55)], lift, "back"), 0.04)
    for x, z in ((1.25, 26.1), (0.95, 24.0)):
        slit(l, rspot(x, z, 0.66, "back"), 0.13, 0.045, 65, sym=True)
    # side joint between ribs in front and behind
    return p


ROOT = np.array((2.95, 4.75, 26.1))
FIN = Frame(ROOT, np.cross((0.545, 0.455, 0.713), (-0.6, -0.33, 0.68)), (0.545, 0.455, 0.713))


def fin(side):
    """A swept purple blade on a golden root, bolted to the shoulder blade."""
    p = Part("back_fin", (1.4, 3.0, 23.6), (10.8, 11.8, 36.4), 0.034, {"spine4": 1})
    q = bow([(-0.7, -0.6, 1), (0.65, -0.75, 1), (0.95, 0.9), (1.18, 2.6), (1.42, 4.2), (1.2, 6.0), (0.6, 8.5), (-0.12, 10.9), (-0.45, 11.3, 1), (-0.68, 9.4), (-0.86, 7.0), (-0.86, 4.6, 1), (-1.15, 2.6), (-0.98, 0.8)])
    c = plane(FIN)
    f = c.poly(q)
    ridge = lambda h, r, g: Field(lambda *s: cp.maximum(cp.abs(FIN.local(*s)[2]) - cp.minimum(h, 0.07 + r * cp.maximum(g - f(*s), 0)), f(*s) - g))
    P = np.array([FIN.point(v, u, w) for v, u in q for w in (-0.5, 0.5)])
    b = lambda k: near(k, P.min(0) - 0.2, P.max(0) + 0.2)
    p.layer(b(ridge(0.16, 0.6, 0.075) & ~c.rect((0, -1), 3, 1.6)), "accent", 0.02)
    l = p.layer(b(ridge(0.34, 0.62, 0.0)), "coat2", 0.03)
    for h, m, w in (([(0.12, 1.6), (0.2, 3.7), (0.16, 5.8), (-0.12, 9.6)], "accent", 0.045), ([(-0.9, 4.65), (0.16, 5.3), (1.3, 5.9)], None, 0.022), ([(0.95, 2.4), (0.55, 3.6), (1.15, 5.0)], None, 0.022)):
        k = c.line([tuple(i) for i in bow(h, False)], w)
        l.press(b(k), 0.08, 0.04, **({"paint": m} if m else {}))
    # root: a golden shoe with a bolt through it, on a dark block
    s = bow([(-1.02, -0.9, 1), (0.95, -1.0, 1), (1.12, 0.6), (1.0, 1.35, 1), (0.1, 0.85), (-0.9, 1.75, 1), (-1.1, 0.5)])
    l = p.layer(slab(FIN, s, -0.52, 0.52), "accent", 0.05)
    l.press(b(c.poly(s).ring(0.07)) - slab(FIN, s, -0.3, 0.3), 0.08, 0.14, detail=False)
    for m in (1, -1):
        g = Frame(FIN.point(0.0, 0.1, 0.52 * m), FIN.w * m, FIN.u)
        l.press(plane(g, 0.4).disc((0, 0), 0.4), 0.12, 0.04, detail=False)
        k = p.layer(drum(g, 0.34, -0.3, 0.04, taper=0.06), "metal", 0.03)
        k.press(plane(g, 0.4).disc((0, 0), 0.15), 0.14, 0.04, paint="void")
    p.layer(slab(Frame(FIN.point(0, -0.75, 0), FIN.w, FIN.u), oval(0.86, 0.95), -0.4, 0.4), "metal", 0.05)
    return p


def collar(side):
    """A ribbed ring round the root of the neck and a diamond at the nape; the wings in front are part of the chest."""
    p = Part("collar", (-6.2, -6.6, 24.0), (6.2, 6.0, 31.0), 0.032, {"spine4": 1})
    s = trunk("collar")
    p.layer(near(s.between(-0.85, -0.3) & above(26.6) & below(28.5) & Field(lambda x, y, z: cp.abs(x) - 4.15), (-5.6, -4.8, 26.4), (5.6, 5.2, 28.7)), "leather", 0.06).press(Field(lambda x, y, z: cp.abs(((z + 0.12 * y) / 0.42) % 1 - 0.5) * 0.42 - 0.06), 0.14, 0.12, detail=False)
    d = rear_([(0, 29.95, 1), (0.72, 29.2), (1.35, 28.45, 1), (0.75, 27.3), (0, 26.0, 1)], "collar")
    l = shell(p, d, "mark", 0.5, 0.5, (0.18, 0.13), trim=(0.075, 0.1, "accent"), pad=0.3)
    e = d.f.grow(-0.38)
    l.press(near(e.ring(0.025), d.lo - 0.3, d.hi + 0.7), 0.07, 0.04, paint="accent")
    slit(l, rspot(0, 28.3, 0.5, "collar"), 0.17, 0.05)
    return p


def neck(side):
    """Ribbed bellows with two pairs of cords that cross them, behind the ribbed ring of the collar."""
    p = Part("collar_neck", (-3.3, -3.4, 26.4), (3.3, 4.2, 32.4), 0.034, ["run", (0, 1.0, 27.8), (0, 0, 1), 0.0, 3.2, {"spine4": 1}, {"head": 0.8, "neck": 0.2}])
    mid = lambda z: 0.75 - 0.05 * (z - 30)
    def egg_(x, y, z):
        return (cp.sqrt((x / 2.05) ** 2 + ((y - mid(z)) / 2.2) ** 2) - 1) * 2.1
    l = p.layer(Field(egg_) & below(32.3) & above(26.5), "rubber", 0.05)
    for z in np.arange(26.9, 32.2, 0.44):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.1 * (y - 0.5)) - 0.085), 0.16, 0.18, detail=False)
    for s in (1, -1):
        for a, r, m in (([(1.0, -2.35, 26.9), (1.42, -1.75, 28.3), (2.05, -0.35, 30.2), (2.1, 0.9, 32.0)], 0.36, "leather"), ([(1.75, -1.55, 26.8), (2.15, -0.6, 28.2), (2.25, 0.75, 30.0), (1.85, 1.9, 31.9)], 0.3, "nylon"),
                        ([(2.35, 0.9, 27.0), (2.15, 1.6, 28.6), (1.35, 2.55, 30.3), (0.75, 2.65, 32.0)], 0.34, "leather")):
            c = curve([(s * x, y, z) for x, y, z in a], 10)
            k = p.layer(tube(c, r), m, 0.0)
            t = np.linspace(0.12, 0.3, 2)
            for q in (0.16, 0.84):
                i = int(q * (len(c) - 1))
                p.layer(drum(Frame(c[i], c[i + 1] - c[i - 1]), r + 0.07, -0.14, 0.14), "metal", 0.03)
    return p


def abdomen(side):
    """The waist: a ribbed core and three slanting bands over each flank. They bend; the lames down the middle slide."""
    p = Part("abdomen", (-6.6, -6.6, 9.4), (6.6, 5.4, 19.8), 0.034, ["run", (0, 0, 19.0), (0, 0, -1), 0.0, 6.4, {"spine4": 0.6, "spine3": 0.4}, {"spine2": 0.6, "spine1": 0.4}])
    s = trunk()
    core = Field(lambda x, y, z: cp.abs(s.dist(x, y, z) + 0.78 + 0.36 * cp.clip((16.4 - z) / 1.8, 0, 1)) - 0.28)
    l = p.layer(near(core & (Field(lambda x, y, z: 11.6 + 2.4 * cp.clip((cp.abs(x) - 3.6) / 2.2, 0, 1) - z) | Field(lambda x, y, z: cp.maximum(cp.maximum(9.2 - z, cp.abs(x) - 3.0), y + 1.5))) & below(19.4), (-6.2, -5.4, 9.0), (6.2, 4.8, 19.6)), "rubber", 0.05)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(cp.abs(x), -(y - 0.2)))
    l.press(Field(lambda x, y, z: cp.abs(((z + turn(x, y, z) * -0.022) / 0.42) % 1 - 0.5) * 0.42 - 0.07), 0.14, 0.12, detail=False)
    v = face("", 0.0)
    for z0, z1, lift in ((11.75, 14.1, -0.6), (13.35, 15.8, -0.44), (15.0, 17.5, -0.28)):  # flank bands
        x0 = 3.2 if z0 == 15.0 else 2.6  # the highest one ends beside the blade in the middle
        q = v.shape(on_trunk([(x0, z0 + 0.1), (62, z0 + 0.55), (100, z1 - 0.2), (133, z1 + 0.35, 1), (139, z1 + 1.2), (134, z1 + 1.95, 1), (100, z1 + 1.35), (62, z0 + 2.1), (x0, z0 + 1.65, 1)]))
        l = shell(p, q, "leather", lift, 0.34, (0.15, 0.1), sym=True, pad=None)
        for k in (0.36, 0.72):
            l.press(near(polyseg(face().path(on_trunk([(40, z0 + 0.15 + 1.6 * k), (62, z0 + 0.45 + 1.6 * k), (100, z1 - 0.3 + 1.6 * k), (132, z1 + 0.3 + 1.6 * k)]), lift), 0.035), (-6.4, -6, 9), (6.4, 6, 20)).sym(), 0.12, 0.08)
        if z0 == 15.0:  # dives under the ribs, which turn against it
            l.press(near(above(17.55), (-6.4, -6, 17), (6.4, 6, 20)), 0.3, 1.1, detail=False)
    return p


# The lames down the middle: where each ends below and where it runs out behind the one above, and how proud it lies.
LAMES = {"abdomen_lame0": (15.35, 18.0, 0.0), "abdomen_lame1": (13.6, 16.9, -0.12), "abdomen_spear": (8.4, 15.3, -0.26)}


def vertebra(p, z, lift, w, mat):
    q = rear_([(0, z + 2.3), (w * 0.8, z + 2.3), (w * 1.1, z + 1.2), (w * 0.72, z + 0.25), (0, z - 0.05)])
    l = shell(p, q, mat, lift, 0.42, (0.16, 0.12), pad=0.3)
    l.press(rear(0).rect((0, z + 0.62), 0.22, 0.05, 0.045), 0.14, 0.04, paint="void")


def bone(side):
    """The lower vertebra; the upper one is part of the lame in front of it."""
    p = Part("abdomen_bone", (-1.6, 0.0, 12.6), (1.6, 5.6, 16.2), 0.034, {"spine2": 1})
    vertebra(p, 13.3, -0.3, 0.6, "metal")
    return p


def lame(name):
    """A lame of the waist: lilac blades beside a purple one with a raised middle, edged with gold."""
    low, high, lift = LAMES[name]
    last = name == "abdomen_spear"

    def edge(points, z0, z1):
        """What a line of (half width, z), from the top down, does between two heights."""
        x, z = np.array(points).T
        inside = [(float(a), float(b)) for a, b in points if z0 < b < z1]
        at = lambda q: (float(np.interp(-q, -z, x)), q)
        return [at(z1), *inside, at(z0)]

    def make(side):
        p = Part(name, (-3.9, -7.0, low - 0.8), (3.9, 5.6, high + 0.6), 0.034, {"spine2": 1})
        z0 = 10.3 if last else low
        top_ = min(high, 17.4)
        inner, outer = [(1.25, 17.4), (0.9, 15.0), (0.95, 12.6), (0.9, 10.3)], [(2.35, 17.4), (3.05, 17.0), (2.85, 15.2), (2.4, 13.0), (1.95, 11.2), (1.7, 10.3)]
        q = front_(edge(outer, z0 + (0 if last else 0.4), top_) + edge(inner, z0, top_)[::-1], full=False)
        low_ = 1.3 * lift - 0.34  # under the ribs' lower corner, which turns with the chest
        l = shell(p, q, "coat3", low_, 0.4, (0.16, 0.11), sym=True, pad=0.3)
        inlay(l, fline([(2.55, 17.3), (2.35, 15.0), (1.95, 13.0), (1.75, 11.9)], low_), 0.04, sym=True)
        # the middle: the lowest is a spear that ends in the point of the belt
        middle = [(1.22, 18.0), (1.2, 15.0), (1.02, 13.0), (0.72, 11.0), (0.36, 9.4), (0, 8.4)]
        if last:
            pts = [(0, high)] + edge(middle, 8.41, high)[:-1] + [(0, 8.4, 1)]
        else:
            pts = [(0, high)] + edge(middle, low + 0.1, high) + [(0, low - 0.35, 1)]
        q = front_(pts)
        l = shell(p, q, "coat2", lift + 0.1, 0.42, (0.18, 0.12), trim=(0.05, 0.1, "accent"), pad=0.3)
        e = front_([(0, 17.4), (0.74, 17.2, 1), (0.74, 15.3), (0.62, 13.2), (0.4, 11.4), (0, 9.9, 1)])
        l.press(near(e.rim(0.05, 0.1), e.lo - 0.4, e.hi + 0.5), 0.1, 0.06, detail=False)
        inlay(l, fline([(0, 16.6), (0, 11.0)], lift + 0.1), 0.045)
        if name == "abdomen_lame1":
            vertebra(p, 14.25, -0.12, 0.66, "coat2")
        return p
    return make


def belt(side):
    """The pearl V over the hips, edged with gold, one plate in front and one behind, joined by a clasp at each side."""
    p = Part("belt", (-8.6, -6.4, 2.0), (8.6, 7.4, 16.2), 0.036, {"spine1": 1})
    q = front_([(0, 9.7), (0.8, 10.2), (1.5, 11.2), (2.6, 13.1), (3.7, 14.75), (66, 15.75, 1), (78, 15.3), (90, 15.05, 1), (90, 13.55, 1), (74, 13.0), (4.75, 11.6), (3.1, 9.5), (2.0, 7.8), (1.3, 6.6), (0.75, 6.0, 1), (0, 5.9)])
    liner(p, q, -0.98, -0.42)
    l = shell(p, q, "mark", 0.16, 0.6, (0.2, 0.14), trim=(0.065, 0.11, "accent"), pad=0.35)
    inlay(l, fline([(76, 15.0), (3.75, 13.0), (2.45, 10.6), (1.5, 8.6), (0.9, 7.2)], 0.16), 0.045, sym=True)
    pin(p, l, fspot(60, 14.9, 0.16), 0.14, sym=True)
    slit(l, fspot(82, 14.3, 0.16), 0.05, 0.3, sym=True)
    q = rear_([(0, 9.9), (0.9, 10.6), (1.9, 12.2), (3.2, 14.2), (58, 15.25), (74, 15.35), (89, 15.05, 1), (89, 13.55, 1), (70, 13.0), (4.7, 11.2), (3.1, 8.9), (1.9, 6.9), (1.1, 5.6), (0.6, 5.0, 1), (0, 4.9)])
    liner(p, q, -0.98, -0.52)
    l = shell(p, q, "mark", -0.12, 0.44, (0.2, 0.14), trim=(0.065, 0.11, "accent"), pad=0.35)
    inlay(l, rline([(74, 14.7), (3.75, 12.6), (2.35, 10.0), (1.3, 7.7), (0.7, 6.2)], -0.12), 0.045, sym=True)
    pin(p, l, rspot(58, 14.5, -0.12), 0.14, sym=True)
    slit(l, rspot(80, 14.3, -0.12), 0.05, 0.3, sym=True)
    # the tail plate over the seat's upper edge
    q = rear_([(0, 13.2), (0.75, 14.2), (1.35, 15.0, 1), (1.5, 13.2), (1.25, 11.2), (0.75, 9.3), (0, 8.5, 1)])
    l = shell(p, q, "coat2", 0.14, 0.5, (0.2, 0.14), trim=(0.055, 0.12, "accent"), pad=0.35)
    inlay(l, rline([(0, 12.2), (0, 9.4)], 0.14), 0.045)
    for m in (1, -1):  # clasps
        g = face("", 0.0).spot(90.0 * m, 30 - 14.3, 0.06)
        g = Frame(g.o, g.w, (0, 0, 1))
        k = p.layer(slab(g, bow([(-0.5, -1.05, 1), (0.5, -1.05, 1), (0.62, 0), (0.5, 1.05, 1), (-0.5, 1.05, 1), (-0.62, 0)]), -0.5, 0.2), "metal", 0.05)
        k.press(plane(g, 1).poly(bow([(0, 0.62, 1), (0.24, 0), (0, -0.62, 1), (-0.24, 0)])), 0.1, 0.05, detail=False, paint="accent")
    return p


def hanger(side):
    """A lilac leaf over the hip joint, hung below the belt with a dark gap between the two."""
    p = Part("hanger", (3.4, -5.6, 7.6), (9.4, 5.4, 15.0), 0.034, ["run", (0, 0, 13.4), (0, 0, -1), 0.0, 4.2, {"spine1": 1}, {"spine1": 0.3, "mid_hip_L": 0.7}])
    q = front_([(52, 13.6, 1), (47, 12.2), (50, 10.9), (62, 9.75), (74, 9.0, 1), (88, 9.7), (104, 10.8), (112, 12.4), (112, 13.8, 1)], full=False)
    liner(p, q, -1.05, -0.62)
    q = front_([(56, 10.65, 1), (62, 11.2), (74, 12.55), (84, 13.0), (96, 13.0), (106, 12.6), (111, 12.1, 1), (104, 10.8), (88, 9.7), (74, 9.0, 1), (63, 9.7), (57, 10.15)], full=False)
    l = shell(p, q, "coat3", -0.22, 0.46, (0.2, 0.14), trim=(0.06, 0.1, "accent"), pad=0.4)
    inlay(l, fline([(80, 12.45), (77, 11.2), (74, 9.7)], -0.22), 0.045)
    hair(l, fline([(56, 11.2), (76, 11.9), (106, 11.8)], -0.22))
    return p


# ---- arms --------------------------------------------------------------------------------------------------

def drawn(limb, rows_, t0, t1, dt=0.25):
    """A limb skin given outright: {t: {angle: radius}}."""
    ts = np.arange(t0, t1 + dt, dt)
    out = {}
    for t, g in rows_.items():
        k = sorted(g)
        out[t] = CubicSpline(k + [k[0] + 360], [g[i] for i in k] + [g[k[0]]], bc_type="periodic")((ANGLES - k[0]) % 360 + k[0])
    return Tube(limb, knots(out, ts), t0, dt)


class Cap(View):
    """Outlines on a ball skin, laid out from the point where a frame's axis meets it: distance from there is the turn
    away from the axis, in units of the ball's radius r0."""

    def __init__(self, skin, frame, r0=2.65):
        self.skin, self.kind, self.fr, self.r0 = skin, "cap", frame, r0

        def fn(*p):
            v, u, w = frame.local(*p)
            h = cp.sqrt(v * v + u * u) + 1e-6
            k = cp.arctan2(h, w) * r0 / h
            return v * k, u * k

        self.chart = Chart(fn)

    def raise_(self, q, lift=0.0):
        h = np.hypot(q[:, 0], q[:, 1]) + 1e-9
        a, k = h / self.r0, 1 / h
        d = np.cos(a)[:, None] * self.fr.w + (np.sin(a) * k * q[:, 0])[:, None] * self.fr.v + (np.sin(a) * k * q[:, 1])[:, None] * self.fr.u
        u, v, _ = self.skin.split(*(cp.asarray((self.fr.o + d)[:, i], "f4") for i in range(3)))
        p = self.fr.o + d * cp.asnumpy(self.skin._read(u, v, False)).astype(float)[:, None]
        return p + self.skin.normal(p) * lift if lift else p


U, A, T, S = F.upper, F.fore, F.thigh, F.shin
OUT = U.ray(88) + 0.08 * U.w  # up and out
CAP = Frame(U.axis(1.2) + U.ray(90) * 0.22, OUT, -U.w)


@lru_cache(None)
def shoulder():
    c = CAP.o

    def target(d):
        t = np.arange(0.5, 4.4, 0.05)
        p = c + d[:, None] * t[None, :, None]
        s = B.at(p.reshape(-1, 3), 1.0).reshape(len(d), -1)
        k = np.where((s >= 0.62).any(1), (s >= 0.62).argmax(1), len(t) - 1)
        side_ = d @ CAP.w
        return np.where(side_ > -0.15, 0.3 * np.maximum(t[k], 2.6) + 0.7 * 3.12, 3.1)

    return harmonics(c, target, lambda d: np.clip(0.3 + (d @ CAP.w), 0.05, 1), degree=5, calm=3e-6, even=False)


def pauldron(side):
    """A round pearl cap over the shoulder, a second lip under its lower edge, a dark lining."""
    p = Part("pauldron", (3.6, -4.4, 18.4), (13.4, 7.4, 31.4), 0.034, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    s = shoulder()
    v = Cap(s, CAP)
    lip = v.shape([(-3.25, -0.4, 1), (3.3, -0.4, 1), (3.25, -1.55), (2.45, -2.2), (1.2, -2.2), (0, -2.27), (-1.1, -2.45), (-2.3, -2.7), (-3.1, -2.05)])
    cap = v.shape([(0, 3.3), (1.7, 3.2), (2.8, 2.65, 1), (3.35, 1.3), (3.45, 0.2), (3.15, -0.95), (2.3, -1.58), (1.15, -1.65), (0, -1.72), (-1.2, -1.89), (-2.4, -2.08), (-3.1, -1.4), (-3.45, 0), (-3.35, 1.3), (-2.8, 2.65, 1), (-1.7, 3.2)])
    p.layer(near(s.between(-0.75, -0.36) & v.chart.poly(bow([(0, 3.1), (1.6, 3.0), (2.6, 2.45), (3.2, 0.5), (3.05, -1.4), (2.35, -2.0), (1.15, -2.0), (0, -2.07), (-1.1, -2.25), (-2.25, -2.5), (-2.95, -1.9), (-3.2, 0.5), (-2.6, 2.45), (-1.6, 3.0)])), lip.lo - 1.2, cap.hi + 1), "leather", 0.06)
    l = shell(p, lip, "coat", -0.12, 0.34, (0.16, 0.11), trim=(0.05, 0.1, "accent"), pad=None)
    l = shell(p, cap, "mark", 0.12, 0.46, (0.2, 0.14), trim=(0.06, 0.11, "accent"), pad=None)
    for k in (1, -1):
        inlay(l, v.path([(0.7 * k, 3.12), (1.45 * k, 1.9), (1.98 * k, 0.4), (1.95 * k, -0.4), (1.75 * k, -1.3 - 0.25 * (k < 0))], 0.12), 0.045)
        pin(p, l, v.spot(2.75 * k, 1.7, 0.12, -U.w), 0.13)
    slit(l, v.spot(0, 0.9, 0.12, -U.w), 0.055, 0.24)
    hair(l, v.path([(-2.75, -1.1), (-1.9, -1.45), (-1.0, -1.32), (0, -1.18), (1.1, -1.1), (2.1, -1.02), (2.8, -0.55)], 0.12))
    return p


@lru_cache(None)
def upper():
    return sleeve(U, 1.0, 11.5, {1.0: 0.5, 3.0: 0.42, 6.0: {0: 0.5, 90: 0.62, 180: 0.55, 270: 0.4}, 9.0: {0: 0.5, 90: 0.6, 180: 0.6, 270: 0.4}, 11: 0.62}, soft=0.8, waves=3)


def armband(side):
    """The upper arm's shell: long, plain, split into two points over the elbow."""
    p = Part("armband", (7.0, -3.6, 13.4), (17.4, 6.6, 26.2), 0.034, {"upperarm_L": 1})
    s = upper()
    v = View(s, "turn", 95, 1.9)
    q = v.shape([(-34, 4.5, 1), (0, 3.35), (25, 3.2), (50, 3.3), (95, 3.5), (140, 3.6), (190, 3.75), (222, 4.7, 1), (226, 7.2), (212, 9.0), (172, 10.35), (152, 10.75, 1), (126, 9.7), (95, 7.75, 1), (66, 9.6), (42, 10.6, 1), (20, 10.1), (-22, 8.8), (-38, 7.0)])
    l = shell(p, q, "coat", 0.0, 0.4, (0.18, 0.12), trim=(0.05, 0.1, "accent"), pad=0.35)
    inlay(l, v.path([(22, 3.5), (30, 5.2), (52, 7.4), (66, 8.6), (60, 9.7)], 0.0), 0.042)
    inlay(l, v.path([(168, 3.95), (160, 5.2), (138, 7.4), (124, 8.6), (131, 9.7)], 0.0), 0.042)
    hair(l, v.path([(95, 7.6), (95, 5.6), (80, 4.5), (80, 3.45)], 0.0))
    for a, t in ((40, 9.95), (152, 10.05)):
        pin(p, l, v.spot(a, t, 0.0, -U.w), 0.12)
    slit(l, v.spot(112, 4.9, 0.0, -U.w), 0.05, 0.2)
    # the ribbed stem that carries the elbow's barrel: it reaches from inside the sleeve down into the barrel's top
    f = Frame(U.axis(9.9), U.w, U.ray(95))
    l = p.layer(drum(f, 1.16, -1.1, 1.15), "rubber", 0.05)
    l.press(near(Field(lambda *q: cp.abs(((U.along()(*q) - 9.1) / 0.34) % 1 - 0.5) * 0.34 - 0.05), (7, -3.6, 13.4), (17.4, 6.6, 26.2)), 0.1, 0.06, detail=False)
    return p


def elbow(side):
    """A ribbed barrel on the axis the arm bends about, with a gold-ringed disc at each end."""
    p = Part("elbow", (10.8, -2.4, 13.4), (18.8, 5.4, 21.4), 0.034, {"mid_elbow_L": 1})
    f = Frame(A.axis(-0.1), A.ray(95), -A.w)
    l = p.layer(drum(f, 1.38, -1.42, 1.38), "rubber", 0.05)
    l.press(Field(lambda *q: (lambda a, b, c: cp.abs(((c + 0.2) / 0.46) % 1 - 0.5) * 0.46 - 0.07)(*f.local(*q))), 0.13, 0.08, detail=False)
    for s, h in ((1, 1.38), (-1, 1.42)):
        g = Frame(f.point(0, 0, s * h), f.w * s, f.u)
        a = p.layer(drum(g, 1.26, -0.42, 0.2, taper=0.1), "metal", 0.03)
        a.press(plane(g, 1).disc((0, 0), 1.09).ring(0.03), 0.08)
        k = p.layer(drum(g, 0.94, -0.3, 0.29, taper=0.06), "accent", 0.03)
        k.press(plane(g, 1).disc((0, 0), 0.8), 0.14, 0.05, detail=False)
        k = p.layer(drum(g, 0.66, -0.3, 0.3, taper=0.12), "coat2", 0.04)
        k.press(plane(g, 1).disc((0, 0), 0.4).ring(0.03), 0.07, paint="accent")
        k.press(plane(g, 1).disc((0, 0), 0.14), 0.14, paint="void")
    return p


@lru_cache(None)
def fore():
    return drawn(A, {-2.6: {0: 1.6, 90: 1.98, 180: 1.7, 270: 1.5}, -0.5: {0: 1.72, 48: 2.0, 95: 2.04, 142: 2.04, 180: 1.85, 270: 1.6}, 1.5: {0: 1.82, 48: 2.0, 95: 2.0, 142: 2.04, 180: 1.95, 270: 1.7}, 3.2: {0: 1.78, 90: 1.92, 180: 1.9, 270: 1.66},
                     5.2: {0: 1.62, 90: 1.74, 180: 1.7, 270: 1.5}, 7.2: {0: 1.42, 90: 1.5, 180: 1.46, 270: 1.32}, 9.0: {0: 1.36, 90: 1.4, 180: 1.38, 270: 1.26}, 10.4: {0: 1.46, 90: 1.5, 180: 1.48, 270: 1.34}}, -2.6, 10.6)


def bracer(side):
    """One long forearm shell that rises to a point beside the elbow; all gold on the left arm, pearl on the right."""
    p = Part("bracer", (10.8, -5.0, 6.0), (24.6, 5.6, 21.6), 0.034, {"forearm_L": 1})
    gold = side == "L"
    main, line_ = ("accent", "coat") if gold else ("coat", "accent")
    s = fore()
    v = View(s, "turn", 95, 1.75)
    q = v.shape([(97, -1.25, 1), (78, -0.35), (60, 0.75), (24, 1.75), (-18, 1.95), (-42, 2.6, 1), (-46, 4.6), (-42, 7.2), (-34, 9.1, 1), (22, 9.25), (60, 9.5), (95, 9.85, 1), (130, 9.5), (168, 9.25), (222, 9.1, 1), (228, 7.2), (230, 4.6), (224, 2.6, 1), (200, 2.05), (168, 1.75), (133, 0.75), (115, -0.35)])
    l = shell(p, q, main, 0.12, 0.42, (0.18, 0.12), trim=(0.05, 0.1, "accent" if not gold else "metal"), pad=0.35)
    inlay(l, v.path([(8, 1.75), (30, 3.0), (78, 4.3), (112, 5.8), (106, 7.6), (95, 9.3)], 0.12), 0.05, mat=line_)
    if gold:
        hair(l, v.path([(8, 1.75), (30, 3.0), (78, 4.3), (112, 5.8), (106, 7.6), (95, 9.3)], 0.12), 0.02, 0.12)
    hair(l, v.path([(97, -0.7), (108, 0.7), (140, 2.6), (150, 5.2), (128, 8.0), (118, 9.45)], 0.12))
    hair(l, v.path([(30, 3.0), (18, 5.4), (30, 7.6), (52, 9.3)], 0.12))
    hair(l, v.path([(68, 0.4), (97, 1.6), (126, 0.4)], 0.12))
    for a, t in ((-24, 3.0), (206, 3.0), (-20, 8.6), (208, 8.6)):
        pin(p, l, v.spot(a, t, 0.12, -A.w), 0.12, "metal" if gold else "accent")
    slit(l, v.spot(97, 0.85, 0.12, -A.w), 0.05, 0.24)
    # inner shell under it
    w = View(s, "turn", 270, 1.6)
    q = w.shape([(214, 2.2, 1), (270, 1.7), (326, 2.2, 1), (330, 5.0), (326, 8.8, 1), (270, 9.1), (214, 8.8, 1), (210, 5.0)])
    l = shell(p, q, "coat3" if not gold else "metal", -0.06, 0.36, (0.15, 0.1), pad=0.3)
    for t in (3.2, 3.55, 3.9):
        l.press(w.shape([(250, t, 1), (290, t, 1), (290, t + 0.12, 1), (250, t + 0.12, 1)]).f, 0.14, 0.04, paint="void")
    # ring at the wrist
    f = near(s.between(-0.55, -0.12) & A.between(8.3, 9.95), (17, -4, 6), (24, 3, 13))
    l = p.layer(f, "metal", 0.05)
    l.press(near(Field(lambda *k: cp.abs(A.along()(*k) - 9.7) - 0.045), (17, -4, 6), (24, 3, 13)), 0.1, 0.05)
    return p


# ---- legs --------------------------------------------------------------------------------------------------

INNER = lambda p: 0.2 - p[:, 0]


@lru_cache(None)
def thigh_skin():
    return sleeve(T, -0.5, 17.6, {-0.5: 0.5, 2.5: {0: 0.7, 60: 0.6, 90: 0.55, 180: 0.35, 270: 0.4}, 6: {0: 0.62, 90: 0.62, 180: 0.5, 270: 0.4}, 10: {0: 0.55, 90: 0.7, 180: 0.62, 270: 0.45}, 14: {0: 0.6, 90: 0.72, 180: 0.72, 270: 0.5}, 17.6: {0: 0.72, 90: 0.7, 180: 0.66, 270: 0.62}}, soft=1.0, waves=3, along=1.6, clip=INNER)


def thigh(side):
    """A pearl shell over the front and outside of the thigh, one behind it, a dark glass eye between them."""
    p = Part("thigh", (0.3, -6.4, -10.2), (10.6, 7.6, 9.8), 0.04, {"upperleg_L": 1})
    s = thigh_skin()
    v = View(s, "turn", 25, 3.3)
    q = v.shape([(66, 0.7, 1), (46, 1.7), (26, 3.0), (2, 4.4), (-24, 6.0), (-48, 8.2), (-66, 11.0), (-72, 13.8), (-60, 16.9, 1), (-44, 16.4), (-22, 14.8), (0, 12.9, 1), (22, 14.9), (44, 16.5), (60, 17.1, 1), (80, 15.9), (102, 15.3, 1), (104, 13.5), (102, 10.4), (98, 8.9, 1), (87, 7.0), (86, 4.6), (96, 2.3, 1), (84, 1.2)])
    l = shell(p, q, "coat", 0.0, 0.46, (0.2, 0.14), trim=(0.06, 0.11, "accent"), pad=0.4)
    inlay(l, v.path([(66, 1.3), (54, 3.4), (50, 6.4), (58, 9.8), (70, 13.0), (72, 16.1)], 0.0), 0.05)
    hair(l, v.path([(58, 9.8), (30, 10.6), (6, 12.0), (0, 12.8)], 0.0))
    hair(l, v.path([(-46, 8.4), (-34, 11.0), (-36, 13.4), (-46, 16.1)], 0.0))
    for a, t in ((60, 16.0), (-58, 15.7), (92, 14.6), (58, 2.4)):
        pin(p, l, v.spot(a, t, 0.0, -T.w), 0.15)
    slit(l, v.spot(24, 5.2, 0.0, -T.w), 0.055, 0.3, 24)
    r = View(s, "turn", 160, 3.3)
    q = r.shape([(107, 1.9, 1), (124, 2.7), (150, 4.4), (178, 6.1), (206, 7.6), (222, 9.0, 1), (224, 11.0), (214, 13.3), (196, 14.6, 1), (170, 14.4), (140, 15.0), (110, 15.4, 1), (107, 13.5), (107, 10.4), (107, 8.9, 1), (117, 7.0), (118, 4.6)])
    l = shell(p, q, "coat", -0.06, 0.44, (0.2, 0.14), trim=(0.06, 0.11, "accent"), pad=0.4)
    inlay(l, r.path([(212, 8.4), (196, 10.4), (168, 12.0), (146, 13.4), (140, 14.9)], -0.06), 0.05)
    hair(l, r.path([(168, 12.0), (160, 9.0), (150, 4.6)], -0.06))
    slit(l, r.spot(132, 13.6, -0.06, -T.w), 0.055, 0.24)
    # the eye between them
    m = View(s, "turn", 102, 3.3)
    e = m.shape([(96, 1.9), (84, 4.6), (85, 7.0), (102, 9.4), (119, 7.0), (120, 4.6)])
    p.layer(near(s.between(-0.62, -0.3) & e.f, e.lo - 1, e.hi + 0.6), "visor", 0.04)
    for t in (3.6, 5.2, 6.8):
        k = m.path([(84, t + 0.9), (102, t), (120, t + 0.9)], -0.28)
        p.layer(near(polyseg(k, 0.06), k.min(0) - 0.2, k.max(0) + 0.2), "metal", 0.0)
    return p


KNEE = F.at("lowerleg_L")
HINGE = np.array((0.12, 0.35, 0))  # the discs' line from the knee joint


def poleyn(side):
    """The joint itself: a closed ribbed barrel about the knee's axis, so no angle of the leg shows a gap."""
    p = Part("poleyn", (2.4, -3.6, -11.8), (9.4, 4.6, -4.8), 0.042, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above
    size = lambda x, a: 2.72 - 0.34 * cp.clip((cp.abs(a) - 60) / 60, 0, 1) - 0.06 * x * x
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), c - (2.2, 3, 3), c + (2.2, 3, 3)) & wide(1.75), "rubber", 0.1)
    for a in range(-170, 181, 14):
        l.press(Field(lambda *q, a=a: cp.abs((turn(*q) - a + 180) % 360 - 180) / 22 - 0.05) & wide(1.4), 0.15, 0.12, detail=False)
    return p


def knee(side):
    """A smooth pearl lozenge over the joint, a gold-ringed disc on either side."""
    p = Part("knee", (1.6, -5.0, -13), (10.2, 6.2, -3.6), 0.034, {"mid_knee_L": 1})
    c0 = KNEE + HINGE
    X_ = Limb(B, c0 - (3, 0, 0), c0 + (3, 0, 0), (0, -1, 0), (0, 0, 1))
    a, t = (ANGLES + 180) % 360 - 180, np.arange(0.5, 5.6, 0.1)[:, None]
    c = lambda q: 1 / np.maximum(np.cos(np.radians(q)), 0.35)
    r = np.minimum(np.minimum(3.42 * c(a), 3.46 * c(a - 38)), 3.42 * c(a + 40))[None]
    r = gaussian_filter1d(r, 2.0, axis=1, mode="wrap") - gaussian_filter1d(0.42 * np.maximum(np.abs(t - 3) - 0.62, 0), 1.6, axis=0)
    s = Tube(X_, r, 0.5, 0.1)
    v = View(s, "turn", 0, 3.7)
    q = v.shape([(43, 3 - 0.8, 1), (43, 3 + 0.8, 1), (18, 3 + 1.36, 1), (-18, 3 + 1.3, 1), (-50, 3 + 0.66, 1), (-50, 3 - 0.66, 1), (-18, 3 - 1.3, 1), (18, 3 - 1.36, 1)])
    l = shell(p, q, "coat", 0.0, 0.62, (0.2, 0.14), trim=(0.07, 0.14, "accent"), pad=None)
    k = q.f.grow(-0.42)
    l.press(near(k, q.lo - 0.5, q.hi + 0.5), 0.07, 0.07, detail=False)
    l.press(near(k.ring(0.03), q.lo - 0.5, q.hi + 0.5), 0.12, 0.04, paint="accent")
    slit(l, v.spot(30, 3, 0.0, (0, 0, 1)), 0.24, 0.05)
    slit(l, v.spot(-33, 3, 0.0, (0, 0, 1)), 0.05, 0.16)
    p.layer(near(s.between(-1.05, -0.5) & q.f.grow(0.12), q.lo - 1.2, q.hi + 0.5), "metal", 0.06)
    for m in (1, -1):
        g = Frame(c0 + (m * 1.72, 0.05, 0), (m, 0, 0))
        a = p.layer(drum(g, 1.66, -0.7, 0.34, taper=0.1), "metal", 0.035)
        a.press(plane(g, 2).disc((0, 0), 1.42).ring(0.03), 0.08)
        b = p.layer(drum(g, 1.2, -0.4, 0.46, taper=0.06), "accent", 0.03)
        b.press(plane(g, 2).disc((0, 0), 0.94), 0.17, 0.05, detail=False)
        e = p.layer(drum(g, 0.78, -0.4, 0.46, taper=0.12), "metal", 0.04)
        e.press(plane(g, 2).disc((0, 0), 0.5).ring(0.035), 0.09)
        e.press(plane(g, 2).disc((0, 0), 0.17), 0.16, paint="void")
        for i in range(6):
            w = np.radians(60 * i)
            a.press(plane(g, 2).disc((1.31 * np.cos(w), 1.31 * np.sin(w)), 0.06), 0.12, paint="void")
    return p


@lru_cache(None)
def shin_skin():
    q = {-2.2: (2.45, 2.3, 2.0, 2.2), 0: (2.6, 2.55, 2.4, 2.35), 2.5: (2.62, 2.8, 2.8, 2.5), 5: (2.5, 2.82, 3.02, 2.52), 7.5: (2.24, 2.52, 2.72, 2.26), 10: (1.95, 2.08, 2.2, 1.92), 12.2: (1.8, 1.82, 1.9, 1.72), 14.2: (1.88, 1.82, 1.92, 1.74), 16: (2.2, 2.0, 2.2, 1.92), 17.2: (2.55, 2.2, 2.45, 2.12)}
    return drawn(S, {t: dict(zip((0, 90, 180, 270), r)) for t, r in q.items()}, -2.2, 17.2)


def greave(side):
    """Lilac shell with two wings beside the knee; a pearl tongue between them and a pearl guard down to the instep."""
    p = Part("greave", (2.4, -4.4, -25.4), (11.8, 7.6, -5.4), 0.038, {"lowerleg_L": 1})
    s = shin_skin()
    v = View(s, "turn", 0, 2.5)
    low = v.shape([(0, 6.2, 1), (20, 8.6), (40, 10.6), (66, 12.5), (86, 13.7, 1), (74, 14.2), (48, 14.0), (22, 13.45), (0, 13.2), (-22, 13.45), (-48, 14.0), (-74, 14.2), (-86, 13.7, 1), (-66, 12.5), (-40, 10.6), (-20, 8.6)])
    l = shell(p, low, "coat", -0.1, 0.42, (0.18, 0.13), trim=(0.05, 0.1, "accent"), pad=0.4)
    hair(l, v.path([(0, 10.4), (0, 13.0)], -0.1))
    slit(l, v.spot(0, 12.2, -0.1, -S.w), 0.05, 0.22)
    for k in (1, -1):
        pin(p, l, v.spot(62 * k, 13.45, -0.1, -S.w), 0.13)
    tongue = v.shape([(0, 4.4, 1), (22, 3.0), (40, 1.6), (33, 0.45, 1), (0, 0.75), (-33, 0.45, 1), (-40, 1.6), (-22, 3.0)])
    l = shell(p, tongue, "coat", -0.12, 0.42, (0.16, 0.12), trim=(0.05, 0.1, "accent"), pad=0.35)
    slit(l, v.spot(0, 1.7, -0.12, -S.w), 0.05, 0.22)
    q = v.shape([(0, 3.3, 1), (20, 2.2), (36, 1.2), (54, 0.35, 1), (76, 1.75), (106, 2.0, 1), (121, 2.9), (126, 4.4), (112, 6.0, 1), (100, 7.2), (96, 9.0), (100, 11.0), (106, 12.4, 1), (72, 12.2), (40, 10.4), (16, 8.4), (0, 6.9, 1), (-16, 8.4), (-40, 10.4), (-72, 12.2), (-106, 12.4, 1), (-100, 11.0), (-104, 9.0), (-118, 6.4), (-126, 4.4), (-120, 2.9), (-104, 2.1, 1), (-76, 1.85), (-52, 0.75, 1), (-36, 1.4), (-20, 2.3)])
    l = shell(p, q, "coat3", 0.08, 0.44, (0.2, 0.14), trim=(0.06, 0.11, "accent"), pad=0.4)
    for k in (1, -1):
        inlay(l, v.path([(102 * k, 2.7), (76 * k, 2.4), (48 * k, 3.0), (26 * k, 4.6), (12 * k, 6.4), (13 * k, 8.0)], 0.08), 0.05)
        hair(l, v.path([(48 * k, 3.0), (66 * k, 5.2), (74 * k, 8.0), (62 * k, 11.5)], 0.08))
        pin(p, l, v.spot(55 * k, 1.75, 0.08, -S.w), 0.13)
        slit(l, v.spot(88 * k, 3.4, 0.08, -S.w), 0.05, 0.24)
    return p


def calf(side):
    """Pearl shell behind the leg, with a dark glass eye between it and the lilac one."""
    p = Part("calf", (2.4, -2.6, -25.0), (12.0, 8.6, -7.0), 0.038, {"lowerleg_L": 1})
    s = shin_skin()
    v = View(s, "turn", 180, 2.5)
    q = v.shape([(131, 2.4, 1), (152, 2.5), (180, 3.3), (208, 2.5), (229, 2.4, 1), (232, 4.2), (240, 6.6), (252, 9.2), (256, 11.2), (252, 12.9, 1), (262, 14.4, 1), (256, 16.0), (220, 16.3), (180, 15.9), (140, 16.3), (104, 16.0), (98, 14.4, 1), (108, 12.9, 1), (110, 11.0, 1), (128, 9.4), (134, 7.6), (128, 5.9, 1), (133, 4.2)])
    l = shell(p, q, "coat", -0.02, 0.44, (0.2, 0.14), trim=(0.06, 0.11, "accent"), pad=0.4)
    for k in (1, -1):
        inlay(l, v.path([(180 + 36 * k, 3.0), (180 + 28 * k, 5.2), (180 + 10 * k, 8.6), (180 + 7 * k, 11.0), (180 + 34 * k, 13.6), (180 + 62 * k, 15.6)], -0.02), 0.05)
    hair(l, v.path([(180, 3.5), (180, 15.7)], -0.02))
    slit(l, v.spot(180, 13.4, -0.02, -S.w), 0.24, 0.05)
    for a in (118, 242):
        pin(p, l, v.spot(a, 14.9, -0.02, -S.w), 0.13)
    m = View(s, "turn", 112, 2.5)
    e = m.shape([(112, 5.4), (97, 7.2), (94, 9.2), (106, 11.6), (128, 9.8), (136, 7.6)])
    p.layer(near(s.between(-0.6, -0.26) & e.f, e.lo - 1, e.hi + 0.6), "visor", 0.04)
    for t in (6.6, 7.9, 9.2):
        k = m.path([(94, t + 0.8), (114, t), (136, t + 0.4)], -0.24)
        p.layer(near(polyseg(k, 0.055), k.min(0) - 0.2, k.max(0) + 0.2), "metal", 0.0)
    return p


# ---- feet --------------------------------------------------------------------------------------------------

ANKLE = F.at("foot_L")
_d = F.at("toe_L") - ANKLE
_d[2] = 0
SHOE = Frame((ANKLE[0], ANKLE[1], -27.7), _d, (0, 0, 1))  # v inwards, u up, w ahead
FLEX = 5.0  # the ball of the foot, where the toe half turns


def shoe(v, w, u):
    return SHOE.point(v, u, w)


# the boot without its sole, from the side (ahead, up) and from above (inwards, ahead)
SIDE = np.vstack([bow([(-2.12, 0.3), (-2.28, 1.3), (-2.26, 2.3), (-2.1, 3.2), (-1.95, 4.1), (-1.86, 5.0), (-1.8, 8.0)], False, 0.3),
                  bow([(2.3, 8.0), (2.32, 7.0), (2.46, 6.1), (2.82, 5.2), (3.45, 4.4), (4.3, 3.65), (5.25, 3.0), (6.2, 2.5), (7.1, 2.05), (7.85, 1.58), (8.2, 1.05), (8.15, 0.3)], False, 0.3)])
PLAN = bow([(0.05, -2.32), (0.86, -2.05), (1.32, -1.35), (1.46, -0.2), (1.5, 1.2), (1.62, 2.8), (1.84, 4.4), (1.98, 5.8), (1.84, 7.0), (1.26, 7.95), (0.5, 8.3), (-0.33, 8.0), (-1.02, 7.1), (-1.4, 5.8), (-1.55, 4.4), (-1.5, 2.8), (-1.44, 1.2), (-1.4, -0.2), (-1.25, -1.35), (-0.78, -2.05)], True, 0.3)


def last(grow=0.0, round_=1.35):
    """The boot's outer shape: its side view crossed with its plan, the edge between them rounded, narrower upwards."""
    import sculpt

    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = SHOE.local(x, y, z)
        k = 1 + 0.07 * cp.clip(u - 1.6, 0, 3.4)
        a = sculpt._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = sculpt._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        return cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r - grow

    return Field(fn)


# the sleeve in the boot's opening: the front of it goes with the foot sooner than its back, so that a stretched foot shows no hollow
SOCK = ["run", *(tuple(float(i) for i in np.ravel(q)) for q in (shoe(0, 0, 6.1), -0.9 * SHOE.u + 0.44 * SHOE.w)), 0.0, 1.5, {"lowerleg_L": 1}, {"foot_L": 1}]


def sock_height(x, y, z):
    """Along the sleeve: rings that lie across the bend, higher in front."""
    v, u, w = SHOE.local(x, y, z)
    return u - 0.42 * w


# how far up the sleeve fills the boot, from heel to toe: a little under the rim all round
BRIM = ((-2.2, 4.75), (-1.2, 4.25), (0.0, 3.85), (0.9, 4.25), (1.7, 5.2), (2.3, 5.75), (3.0, 5.95))


def sock(shin, clear=5.9):
    """It fills the boot up to its rim and narrows to the shin above, where it ends inside the guard."""
    skin, low = B.near((3.8, -3.4, -25.8), (13, 8, -20.2)), last(-0.22)
    at, high = (g32([q[i] for q in BRIM]) for i in (0, 1))

    def fn(x, y, z):
        v, u, w = SHOE.local(x, y, z)
        t, f, o = S._polar(x, y, z)
        top = cp.minimum(skin(x, y, z) - 0.32, cp.sqrt((f / 1.1) ** 2 + o * o) - 1.42)
        k = cp.clip((u - cp.interp(w.ravel(), at, high).reshape(w.shape)) / 0.9, 0, 1)
        k = k * k * (3 - 2 * k)
        d = low(x, y, z) * (1 - k) + top * k
        d = cp.maximum(d, (shin.dist(x, y, z) + 0.66) * cp.clip((u - clear) / 0.4, 0, 1) - 9 * cp.clip(clear - u, 0, 1))
        return cp.maximum(cp.maximum(d, cp.abs(v - 0.04) - 1.34), cp.maximum(u - 6.5, 2.2 - u))

    return Field(fn)


def sabaton(front_half):
    """A flat, sturdy boot: pearl plates that lap towards the toe over a dark upper, a gold line on a thick rubber sole.

    Two halves meet at the ball of the foot, one for the foot bone and one for the toes; the toe half slides inside."""
    def make(side):
        p = Part("toe" if front_half else "boot", (3.2, -8.9, -28.2), (15.5, 7.8, -20.6 if not front_half else -22.4), 0.04, {("toe_L" if front_half else "foot_L"): 1})
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        rim = pl.poly(PLAN)
        cut = ahead(4.5) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0
        S_ = lambda pts: sv.poly(bow(pts))
        # sole: one thick slab with lugs, turned up a little at the toe
        base = S_([(-2.75, 0.12, 1), (0.8, 0.12, 1), (1.1, 0.38), (2.5, 0.38), (2.95, 0.12, 1), (6.2, 0.12), (7.6, 0.4), (8.8, 0.8, 1), (8.8, 0.98, 1), (4, 0.74), (-2.75, 0.8, 1)])
        foot_ = Field(lambda *q: rim(*q) + 0.4 * cp.clip(0.62 - SHOE.local(*q)[1], 0, 1))  # narrower towards the ground
        l = p.layer(foot_.grow(0.1 if front_half else 0.21) & base & cut, "rubber", 0.06)
        l.press(sv.line([(-4, 0.52), (3, 0.5), (6.6, 0.5), (9.2, 0.82)], 0.04), 0.1, 0.05)
        for w in np.arange(-1.75, 8.6, 0.92):
            if (4.6 < w < 6.6) if front_half else (w < 5.2):
                l.press(pl.line([(-3, w - 0.35), (0.05, w + 0.25), (3, w - 0.35)], 0.13) & below(-27.25), 0.2, 0.08, detail=False)
        g = S_([(-4, 0.72, 1), (4, 0.66), (7.4, 0.76), (9.4, 0.92, 1), (9.4, 1.1, 1), (7.4, 0.94), (4, 0.84), (-4, 0.9, 1)])
        p.layer((last(0.11) & rim.grow(0.08) if front_half else rim.grow(0.18)) & g & cut, "accent", 0.03)
        # upper
        edge = S_([(-4, 0.75, 1), (10, 0.6, 1), (10, 5.75, 1), (2.2, 5.75, 1), (1.95, 5.1), (1.6, 4.3), (1.05, 3.6), (0.3, 3.35), (-0.7, 3.8), (-1.6, 4.55), (-4, 4.7, 1)])
        up = last(-0.2 if front_half else -0.04) & edge & cut & rim.grow(0.24 + thin)
        if not front_half:  # hollow round the ankle, so that a stretched foot opens a dark gap and not a flat lid
            up = up - (last(-0.42) & S_([(-4, 3.3, 1), (-1.5, 3.2), (-0.6, 2.6), (0.3, 2.3), (1.2, 2.4), (2.0, 3.0), (2.7, 4.0), (2.9, 9, 1), (-4, 9, 1)]))
        p.layer(up, "leather", 0.05)

        def lame(pts, grow, mat="coat", under=0.32, trim=True, within=None, cut=cut, lined=None):
            f = S_(pts) if within is None else S_(pts) & within
            if trim:
                p.layer((last(grow - 0.09) - last(grow - 0.2)) & f.grow(0.055) & rim.grow(0.36) & (ahead(5.45) if front_half else lined or cut), "accent", 0.025)
            l = p.layer((last(grow) - last(grow - under)) & f & rim.grow(0.4) & cut, mat, 0.04)
            l.press(~f.grow(-0.085), 0.1, 0.13, detail=False)
            return l

        if front_half:
            l = lame([(4.0, 0.9, 1), (5.4, 0.9), (7.4, 1.0), (9.5, 1.16, 1), (9.5, 6, 1), (4.0, 6, 1)], 0.0, cut=ahead(4.05))
            l.press(sv.line(bow([(9, 1.7), (7.4, 1.55), (6.2, 1.75), (5.4, 2.4), (5.0, 3.5)], False), 0.045), 0.06, 0.04, paint="accent")
            l.press(sv.line(bow([(6.2, 1.75), (5.9, 1.3), (5.8, 0.8)], False), 0.022), 0.09)
            l.press(pl.line([(0.08, 5.0), (0.12, 8.0)], 0.022) & above(-26.3), 0.09)
            l.press(pl.rect((0.1, 6.5), 0.06, 0.24, 0.05) & above(-25.7), 0.14, paint="void")
            return p
        # instep: a plate that laps over the toe cap in a swept edge, and a tongue that comes out from under it
        l = lame([(2.9, 0.9, 1), (5.08, 0.9, 1), (5.06, 1.5), (4.98, 2.2), (4.8, 3.0), (4.5, 4.2), (4.2, 6, 1), (2.9, 6, 1)], 0.27, under=0.21, lined=cut & ahead(3.4))
        for k in (1, -1):
            l.press(pl.line(bow([(1.25 * k, 5.0), (0.8 * k, 4.2), (0.42 * k, 3.0)], False), 0.045) & above(-25.8), 0.06, 0.04, paint="accent")
        slim = fv.poly(bow([(0.05, 6.1), (0.74, 5.8), (1.24, 4.95), (2.0, 4.2), (3.2, 3.7, 1), (3.2, 0, 1), (-3.1, 0, 1), (-3.1, 3.7, 1), (-1.9, 4.2), (-1.14, 4.95), (-0.64, 5.8)]))
        l = lame([(3.95, 1.0, 1), (3.85, 4.1), (3.6, 4.6), (3.3, 5.6, 1), (3.1, 6.6, 1), (1.5, 6.6, 1), (1.72, 5.3), (2.1, 4.1), (2.7, 2.7), (3.15, 1.0, 1)], 0.15, under=0.3, within=slim)
        l.press(pl.line([(0.05, 2.0), (0.05, 5.0)], 0.022) & above(-23.4), 0.09)
        l.press(fv.rect((0.05, 4.7), 0.05, 0.22, 0.045) & ahead(1), 0.14, paint="void")
        # side: a long plate low down, the heel cup
        l = lame([(0.75, 0.94, 1), (4.6, 0.9, 1), (4.45, 1.5), (3.2, 1.8), (2.1, 2.25), (1.3, 2.9, 1), (0.85, 2.1)], 0.42, under=0.38)
        l.press(sv.line(bow([(1.05, 2.1), (2.6, 1.45), (4.5, 1.22)], False), 0.045), 0.06, 0.04, paint="accent")
        l.press(sv.disc((1.3, 1.3), 0.1), 0.12, 0.05, paint="void")
        l = lame([(-4, 0.96, 1), (0.62, 0.94, 1), (0.66, 2.0), (0.15, 2.75), (-0.75, 3.3), (-1.45, 4.15), (-1.7, 4.55, 1), (-4, 4.7, 1)], 0.3, under=0.34)
        l.press(sv.line(bow([(0.6, 1.5), (-0.6, 1.95), (-1.6, 2.9), (-2.6, 3.5)], False), 0.045), 0.06, 0.04, paint="accent")
        l.press(fv.line([(0.05, 1.0), (0.05, 5)], 0.022) & behind(-1), 0.09)
        l.press(fv.rect((0.05, 3.2), 0.05, 0.22, 0.045) & behind(-1), 0.14, paint="void")
        return p
    return make


def ankle(side):
    """A dark fork round the ankle with a purple disc in a gold ring on each side."""
    p = Part("ankle", (4.2, -3.6, -25.4), (13.2, 8.6, -19.4), 0.038, {"lowerleg_L": 1})
    s = shin_skin()
    m = View(s, "turn", 180, 2.2)
    f = m.shape([(130, 15.4, 1), (180, 15.3), (230, 15.4, 1), (225, 16.35, 1), (180, 16.4), (135, 16.35, 1)])
    shell(p, f, "metal", -0.5, 0.3, (0.13, 0.09), pad=None)
    for m in (1, -1):
        g = Frame(shoe(0.04 + 1.52 * m, 0.25, 4.55), SHOE.v * m, SHOE.u + SHOE.w * 0.12)
        top = 2.1 if m < 0 else 1.45
        p.layer(slab(g, bow([(-0.62, top, 1), (0.62, top, 1), (0.95, 0.4), (0.8, -0.7), (0, -1.1), (-0.8, -0.7), (-0.95, 0.4)]), -0.55, 0.22), "metal", 0.05)
        l = p.layer(slab(g, oval(0.8, 1.0), -0.3, 0.42), "accent", 0.035)
        l = p.layer(slab(g, oval(0.66, 0.86), -0.3, 0.52), "coat2", 0.05)
        l.press(plane(g, 1).poly(oval(0.4, 0.58)).ring(0.035), 0.09, 0.04, paint="accent")
        l.press(plane(g, 1).rect((0, 0), 0.045, 0.24, 0.04), 0.13, paint="void")
    return p


def gaiter(side):
    """Closed ribbed sleeve from the shin guard into the boot; its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.8, -3.4, -25.8), (13, 8, -20.2), 0.04, SOCK)
    l = p.layer(sock(shin_skin()), "rubber", 0.06)
    for h in np.arange(2.4, 7.4, 0.5):
        l.press(Field(lambda *q, h=h: cp.abs(sock_height(*q) - h) - 0.07), 0.13, 0.2, detail=False)
    return p


# ---- garment -----------------------------------------------------------------------------------------------

def suit():
    """A dark technical garment: fine mesh between smooth panels, ribbed at every joint, padded at seat, hips and sides."""
    from suit import Cloth, around, inside

    # suit.Loops picks the faces of neck and hands by where they lie and how they are weighted, while the texture
    # layout comes from the male body; both must yield the same corners. Take the order of the corners, the points above
    # the throat and the weights around the wrist from him; the points are slid back onto this body afterwards.
    man, d = Body("male").data, B.data
    k = np.clip((d["v0"][:, 2:] - 29.5) / 0.6, 0, 1)
    d["v0"], d["lv0"], d["uv0"] = (d["v0"] * (1 - k) + man["v0"] * k).astype("f4"), man["lv0"], man["uv0"]
    hold = [i for i, n in enumerate(R.names) if n.startswith("Bone") or n in ("hand_L", "bip01 r hand")]
    a, b = (z["w0"][:, hold].sum(1) for z in (d, man))
    d["w0"] = np.where((((a > 0.02) & (a < 0.98)) | ((b > 0.02) & (b < 0.98)))[:, None], man["w0"], d["w0"])

    c = Cloth("suit")
    X = F.torso
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    body_ = Field(lambda x, y, z: 9.0 - z) - arm
    leg = Field(lambda x, y, z: z - 9.4)
    where = lambda *b: Field(lambda x, y, z: cp.maximum(cp.maximum(cp.maximum(b[0] - x, x - b[1]), cp.maximum(b[2] - y, y - b[3])), cp.maximum(b[4] - z, z - b[5])))
    both_ = lambda f: Field(lambda x, y, z: f(cp.abs(x), y, z))
    # the plates carry the outline: the cloth keeps well under them
    c.bulk(where(-5, 5, -9, 9, 28.7, 60), -1.6, 1.0)
    c.bulk(where(-2.6, 2.6, -5, 1.2, 27.2, 29.6), -0.75, 1.1)
    c.bulk(both_(where(1.6, 5.7, -9, -1.2, 18.6, 23.6)) - arm, -1.25, 1.6)
    c.bulk(where(-9, 9, -9, 9, 10.6, 19.2) - arm, -0.4, 1.4)
    c.bulk(both_(where(4.0, 8, -5, 1.6, 18.8, 22.8)) - arm, -0.75, 1.3)
    c.bulk(both_(where(3.8, 12, -5.2, 4.8, 8.2, 14.2)) - arm, -0.75, 1.3)
    c.bulk(both_(where(4.4, 12, -5.5, 5.5, 3.5, 7.6)) - arm, -0.4, 1.8)
    c.bulk(both_(where(2.8, 8, 1.0, 7, 17.5, 22.8)) - arm, -0.5, 1.4)
    c.bulk(arm & (around(U, 9.6, 14) | around(A, -1.5, 2.0)), -0.45, 1.3)
    c.bulk(arm & around(U, 3.5, 9.6), -0.3, 1.3)
    c.bulk(arm & around(A, A.length - 4.5, A.length - 1.0), -0.36, 1.0)  # inside the bracer when the hand bends
    c.bulk(where(-3.4, 3.4, -9, -0.6, 3.6, 10.6), -0.7, 1.5)  # the belt's point stands clear, on the male body too
    c.bulk(both_(where(1.0, 4.2, 3.0, 12, 4.5, 10.0)), -0.35, 1.6)
    c.bulk(leg & around(T, 3.5, 15.5), -0.22, 1.5)
    c.bulk(leg & inside(T, 9, T.length - 1.6, T.length + 3) | (leg & inside(S, 9, -2.2, 1.5)), -0.5, 1.2)
    c.bulk(where(-0.5, 0.5, 1.2, 12, 3.2, 8.4), 0.6, 1.4)
    c.bulk(leg & inside(S, 9, 9.5, 30), -0.15, 1.5)
    fine = Field(lambda x, y, z: z - 28)
    c.bulk(Field(lambda x, y, z: z + 22.8), -0.6, 1.4)  # the foot stays inside the boot
    # sides of the trunk and armpit: ribs that open when the arm lifts
    flank_ = both_(Field(lambda x, y, z: cp.maximum(cp.maximum(18.6 - z, z - 23.0), 3.9 - x))) - arm
    c.ribs(flank_, Field(lambda x, y, z: z - 0.1 * cp.abs(y - 0.5)), 0.72, 0.14, 0.2, 0.7, "rubber")
    c.piping(flank_, body_ & below(22.6), 0.055, 0.06, "leather")
    yoke = both_(Field(lambda x, y, z: cp.maximum(24.9 - z, 2.6 - x))) - arm
    c.panel(yoke, 0.06, 0.1, mat="leather", stitch=False, smooth=0.4)
    j = F.at("upperarm_L")
    ring_ = lambda x, y, z: cp.sqrt((cp.abs(x) - float(j[0])) ** 2 + (y - float(j[1])) ** 2 + (z - float(j[2])) ** 2)
    c.ribs(both_(Field(lambda x, y, z: cp.maximum(cp.abs(ring_(x, y, z) - 2.85) - 1.65, 23.2 - z))) - (arm & U.sector(200, 340)), Field(ring_), 0.58, 0.18, 0.15, 0.7, "rubber", 0.97)
    c.ribs(arm & around(U, -0.4, 3.4) & U.sector(200, 340), U.along(), 0.62, 0.16, 0.2, 0.7, "rubber", 0.97)
    # arms
    for a in (212, 328):
        c.seam(U.ray_line(a), 0.1, 0.05, None, arm & around(U, 3.2, 9.4))
    c.quilt(arm & around(U, 4.0, 8.8) & U.sector(222, 318), U.chart(270), 0.86, 0.08)
    c.ribs(arm & around(U, 9.4, U.length + 0.3), U.along(), 0.52, 0.2, 0.2, 0.7, "rubber")
    c.ribs(arm & around(A, -0.4, 2.4), A.along(), 0.52, 0.2, 0.2, 0.7, "rubber")
    c.ribs(Field(lambda x, y, z: cp.maximum(27.2 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.1 * y), 0.5, 0.15, 0.3, 0.7, "rubber")
    # hips: a smooth guard on the crease, ribs at the groin's sides, a padded seat
    crease = both_(front(0.4).poly([(1.35, 4.6), (4.6, 9.4), (6.2, 11.6), (7.4, 9.2), (5.2, 6.4), (2.3, 3.4)]))
    c.ribs(crease, Field(lambda x, y, z: (cp.abs(x) * 0.62 + z * 0.78)), 0.6, 0.15, 0.25, 0.7, "rubber")
    seat = both_(rear(1.6).poly([(1.1, 7.6), (2.9, 10.2), (4.6, 10.9), (5.7, 9.2), (5.9, 7.0), (4.7, 5.5), (2.7, 4.6), (1.2, 5.0)]))
    c.panel(seat, 0.14, 0.2, 0.05, "leather", 0.8, False, 0.4)
    c.seam(both_(rear(1.6).line([(3.0, 9.6), (3.5, 7.6), (3.2, 5.2)], 0.0)), 0.08, 0.05, None, seat)
    inner_ = leg & around(T, 3.4, 14.8) & T.sector(214, 306)
    c.quilt(inner_, T.chart(262), 1.05, 0.09)
    for a in (212, 308):
        c.seam(T.ray_line(a), 0.12, 0.06, None, leg & around(T, 3.0, 15.0))
    c.ribs(leg & around(T, 14.0, T.length + 0.4), T.along(), 0.56, 0.2, 0.2, 0.7, "rubber")
    c.ribs(leg & around(S, -0.6, 3.4), S.along(), 0.56, 0.2, 0.2, 0.7, "rubber")
    c.ribs(leg & around(S, 13.2, 18), S.along(), 0.56, 0.18, 0.3, 0.7, "rubber")
    return dye_hands(c, F)


PIECES = {"helmet": helmet, "collar": collar, "collar_neck": neck, "chest": chest, "back": back, "abdomen": abdomen, **{name: lame(name) for name in LAMES}, "abdomen_bone": bone, "belt": belt}
GLOVES = gloves(B, F, "leather", "coat", "accent", "rubber", trim="accent", fine=True)


def hand(side):
    """The shared glove in pearl, with a dark metal guard over the knuckles."""
    p = GLOVES["hand"](side)
    [l for l in p.layers if l.mat == "coat"][1].mat = "metal"  # the back plate is the first of the hard ones
    return p


def cuff(side):
    """A short bellows round the wrist, from inside the forearm shell to the round end of the glove. It bends only below the
    shell's hem and is narrower than the hem, so that it never comes out through the plate."""
    p = Part("cuff", (17.2, -3.8, 7.6), (23.8, 3.2, 13), 0.03, ["run", tuple(A.a.tolist()), tuple(A.w.tolist()), 9.7, 11.2, {"forearm_L": 1}, {"hand_L": 1}])
    at = cp.asarray([8.2, 9.4, 9.8, 10.2, 10.8], "f4")
    along = lambda t, *q: cp.interp(t.ravel(), at, cp.asarray(q, "f4")).reshape(t.shape)

    def fn(x, y, z):
        t, f, o = cp.broadcast_arrays(*A._polar(x, y, z))
        r = cp.sqrt((f - along(t, 0, 0.02, 0.08, 0.2, 0.26)) ** 2 + (o + along(t, 0, 0.02, 0.1, 0.3, 0.55)) ** 2)
        return (r - along(t, 0.92, 0.96, 1.02, 1.12, 1.16) - 0.05 * cp.cos(2 * np.pi * (t - 10.0) / 0.34)).astype("f4")

    p.layer(Field(fn, p.lo, p.hi) & A.between(8.3, 10.75), "rubber", 0.05)
    return p


REFIT = {"elbow": (0.8, (-0.15, -0.55, 0.0))}  # his arms are thicker: a smaller barrel, deeper in the crook, so that it does not hang under the bent arm
YIELDS = {"Back": ("back_fin",), "Wings": ("back_fin",), "Head": ("collar_neck",)}
SIDED = {"back_fin": fin, "hanger": hanger, "pauldron": pauldron, "armband": armband, "elbow": elbow, "bracer": bracer, "thigh": thigh, "poleyn": poleyn, "knee": knee, "greave": greave, "calf": calf,
         "ankle": ankle, "gaiter": gaiter, "boot": sabaton(False), "toe": sabaton(True), **GLOVES, "hand": hand, "cuff": cuff}
