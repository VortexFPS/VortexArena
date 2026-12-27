"""Zenith: sleek racing armour. Deep blue lacquer shells with orange flashes and white piping, an egg-shaped helmet with one upright light."""

import functools

import numpy as np
from scipy import ndimage as nds

from body import Body, Limb
from forms import *
from gloves import dye_hands, gloves
from preview import looks
from rig import Rig
import sculpt as SCULPT

SEX, TITLE, CLASS = "male", "Zenith", "Interceptor"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SHEET = {"front": (344.2, 0), "side": (768, 90), "back": (1193.3, 180)}
SCALE, CROWN = 14.14, 19.5
LOOK = looks({
    "coat": ("233A70", 0.23, 0),
    "mark": ("233A70", 0.23, 0),
    "accent": ("DC5816", 0.27, 0),
    "coat3": ("323C4F", 0.4, 0.2),
    "coat2": ("A08A68", 0.5, 0.15),
    "metal": ("83848A", 0.44, 0.6),
    "steel": ("A29784", 0.36, 0.9),
    "rubber": ("232428", 0.76, 0),
    "nylon": ("34353B", 0.86, 0),
    "leather": ("2A2B31", 0.6, 0),
    "suit": ("313238", 0.86, 0),
    "visor": ("1D3676", 0.1, 0.15),
    "glow": ("58A6FF", 0.4, 0),
    "print": ("E4DED0", 0.4, 0),
})
HIDE = lambda c: (c[:, 2] > 29.4) & (np.abs(c[:, 0]) < 6)  # there the corded sleeve stands in for the cloth


# ---- lacquer: fair surfaces and the plates cut out of them ---------------------------------------------------

def C(*points, n=8):
    """A smooth run through points, for use between the corners of an outline."""
    return [tuple(q) for q in curve(points, n)]


class Form(Field):
    """A fair surface round a limb: its distance from the limb's line is a smooth function of station and angle, fitted so
    that it clears the body by gap. No muscle and no cage shows in it, so reflections run through clean.

    Shapes on it are drawn with (angle, station) corners. edit(T, A, r) may reshape it (T and A are grids)."""

    NT, NA, PAD = 96, 180, 8

    def __init__(self, limb, t0, t1, gap=0.3, nt=4, na=2, soft=0.5, edit=None, hard=50.0, reach=11.0, most=99.0):
        super().__init__(self.distance)
        self.limb, self.t0, self.t1 = limb, t0, t1
        ts, an, rr = np.linspace(t0, t1, 40), np.radians(np.arange(0, 360, 6.0)), np.arange(0, reach, 0.05)
        ray = np.cos(an)[:, None] * limb.f + np.sin(an)[:, None] * limb.o
        p = (limb.a + limb.w * ts[:, None, None, None] + ray[None, :, None, :] * rr[None, None, :, None]).reshape(-1, 3)
        d = limb.body.at(p, soft)
        d = (np.maximum(d, limb.clip(p)) if limb.clip else d).reshape(len(ts), len(an), len(rr)) - gap
        ins = d < 0
        first = ins.argmax(2)
        k = ((np.arange(len(rr)) > first[..., None]) & ~ins).argmax(2)
        i, j = np.indices(k.shape)
        k = np.maximum(k, 1)
        a, b = d[i, j, k - 1], d[i, j, k]
        r = rr[k - 1] + 0.05 * np.clip(a / np.where(np.abs(a - b) < 1e-9, 1, a - b), 0, 1)
        ok = ins.any(2) & (k > 1) & (r < most)
        s = 2 * (ts - t0) / (t1 - t0) - 1
        M = lambda s, an: np.stack([np.cos(m * np.arccos(np.clip(s, -1, 1)))[:, None] * g[None] for m in range(nt + 1)
                                    for g in [np.ones_like(an)] + [h(q * an) for q in range(1, na + 1) for h in (np.cos, np.sin)]], 2)
        X, w = M(s, an).reshape(-1, (nt + 1) * (2 * na + 1)), ok.astype(float).ravel()
        for _ in range(25):
            q = np.linalg.lstsq(X * w[:, None], r.ravel() * w, rcond=1e-6)[0]
            over = X @ q - r.ravel()
            w = np.where(ok.ravel(), np.where(over < 0, np.sqrt(hard), 1.0), 0.0)
        self.deep = float(-over[ok.ravel()].min())  # how far the body still stands into the gap
        self.tt, aa = np.linspace(t0, t1, self.NT), np.arange(-self.PAD, self.NA + self.PAD) * 2 * np.pi / self.NA
        self.aa = aa
        self.table(np.minimum(np.einsum("ijk,k->ij", M(2 * (self.tt - t0) / (t1 - t0) - 1, aa), q), most), edit)

    def table(self, r, edit=None):
        if edit:
            r = edit(*np.meshgrid(self.tt, (np.degrees(self.aa) + 180) % 360 - 180, indexing="ij"), r)
        self.r = r
        rt, ra = np.gradient(r, self.tt, self.aa)
        self.k = 1 / np.sqrt(1 + rt**2 + (ra / r) ** 2)
        self._r, self._k = cp.asarray(nds.spline_filter(r, 3), "f4"), cp.asarray(self.k, "f4")
        self.radius = float(np.mean(r))

    def place(self, a, t, xp=cp):
        """Table coordinates of an angle (radians) and a station."""
        u = xp.mod(a * (self.NA / (2 * np.pi)), self.NA) + self.PAD
        v = xp.clip((t - self.t0) * ((self.NT - 1) / (self.t1 - self.t0)), 0, self.NT - 1)
        return xp.stack([v, u])

    def distance(self, x, y, z):
        t, f, o = self.limb._polar(x, y, z)
        t, f, o = cp.broadcast_arrays(t, f, o)
        q = self.place(cp.arctan2(o, f), t)
        nd_ = SCULPT.nd
        return (cp.sqrt(f * f + o * o) - nd_.map_coordinates(self._r, q, order=3, mode="nearest", prefilter=False)) * nd_.map_coordinates(self._k, q, order=1, mode="nearest")

    # numbers for authoring

    def at(self, a, t, lift=0.0):
        shape = np.broadcast_shapes(np.shape(a), np.shape(t))
        a, t = (np.array(np.broadcast_to(np.asarray(k, float), shape)).reshape(-1) for k in (np.radians(a), t))
        q = self.place(a, t, np)
        r = nds.map_coordinates(self.r, q, order=3, mode="nearest") + lift / nds.map_coordinates(self.k, q, order=1, mode="nearest")
        L = self.limb
        return (L.a + L.w * t[:, None] + (np.cos(a)[:, None] * L.f + np.sin(a)[:, None] * L.o) * r[:, None]).reshape(*shape, 3)

    def frame(self, a, t, lift=0.0, turn=0.0):
        """Frame on the surface: w outwards, u back towards the start of the limb, turned by degrees."""
        o = self.at(a, t, lift)
        da, dt = self.at(a + 1, t) - self.at(a - 1, t), self.at(a, t + 0.05) - self.at(a, t - 0.05)
        n = np.cross(da, dt)
        n *= np.sign(n @ (o - self.limb.axis(t)))
        f = Frame(o, n, -self.limb.w)
        if turn:
            c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))
            f = Frame(o, n, f.u * c + f.v * s)
        return f

    def _find(self, points, axis, ahead):
        """(angle, station) of places given by one sideways coordinate and z, on the side of the form that ahead names."""
        out = []
        for q, z in points:
            t = (self.limb.a[2] - z) / -self.limb.w[2]  # good for upright limbs
            a = np.linspace(*ahead, 721)
            p = self.at(a, np.full_like(a, t))[:, axis]
            out.append((float(a[np.argmin(np.abs(p - q))]), float(t)))
        return out

    def az(self, *points):
        """From angles and heights."""
        return [(a, float((self.limb.a[2] - z) / -self.limb.w[2])) for a, z in points]

    def xz(self, *points, back=False):
        """From the sheet's front (or back) view."""
        return self._find(points, 0, (90, 270) if back else (-90, 90))

    def yz(self, *points):
        """From the sheet's side view."""
        return self._find(points, 1, (0, 180))

    # shapes

    def uv(self, mid):
        L, m = self.limb, np.radians(mid)
        f, o = L.f * np.cos(m) + L.o * np.sin(m), L.o * np.cos(m) - L.f * np.sin(m)

        def fn(x, y, z):
            x, y, z = x - float(L.a[0]), y - float(L.a[1]), z - float(L.a[2])
            t, p, q = (x * float(d[0]) + y * float(d[1]) + z * float(d[2]) for d in (L.w, f, o))
            u, t = cp.broadcast_arrays(cp.arctan2(q, p) * self.radius, t)
            return u, t

        return Chart(fn)

    def flat(self, points, mid):
        return [(np.radians(a - mid) * self.radius, t) for a, t in points]

    def poly(self, points, r=0.0, mid=None):
        a = np.array(points, float)
        mid = (a[:, 0].min() + a[:, 0].max()) / 2 if mid is None else mid
        f = self.uv(mid).poly(self.flat(points, mid), r)
        g = self.at(*np.meshgrid(np.linspace(a[:, 0].min(), a[:, 0].max(), 40), np.linspace(a[:, 1].min(), a[:, 1].max(), 12)))
        g = g.reshape(-1, 3)
        f.lo, f.hi = g.min(0) - 1.0 - r, g.max(0) + 1.0 + r
        return f

    def line(self, points, r, mid=None):
        a = np.array(points, float)
        mid = (a[:, 0].min() + a[:, 0].max()) / 2 if mid is None else mid
        f = self.uv(mid).line(self.flat(points, mid), r)
        g = self.at(a[:, 0], a[:, 1])
        f.lo, f.hi = g.min(0) - 0.8 - r, g.max(0) + 0.8 + r
        return f

    def strip(self, points, widths, n=8, shift=0.0):
        """A band of changing width along a smooth run of points, as an outline; shift moves it sideways."""
        a = np.array(points, float)
        mid = (a[:, 0].min() + a[:, 0].max()) / 2
        q = curve(self.flat(points, mid), n)
        w = np.interp(np.linspace(0, 1, len(q)), np.linspace(0, 1, len(widths)), widths)
        d = np.gradient(q, axis=0)
        d /= np.linalg.norm(d, axis=1, keepdims=True)
        side = np.stack([-d[:, 1], d[:, 0]], 1)
        q, side = q + side * shift, side * w[:, None]
        both = np.vstack([q + side, (q - side)[::-1]])
        return self.poly([(np.degrees(u / self.radius) + mid, t) for u, t in both])


def between(form, outline, lo, hi):
    """The solid between two offsets of a form, inside an outline. An offset is a number, or [(station, offset), ...]."""
    f = (raised(form, hi) & outline) - raised(form, lo)
    return Field(f.fn, outline.lo, outline.hi)


def raised(form, by):
    if np.isscalar(by):
        return form.grow(by)
    ts, h = g32([q[0] for q in by]), g32([q[1] for q in by])

    def fn(x, y, z):
        d = form(x, y, z)
        t = cp.broadcast_to(form.limb._polar(x, y, z)[0], d.shape)
        return d - cp.interp(t.ravel(), ts, h).reshape(d.shape)

    return Field(fn)


def shellac(p, form, outline, lo, hi, mat="coat", edge=(0.12, 0.1), bevel=0.03, pad=0.14, deep=None, sym=False):
    """A lacquered plate from a fair form: rolled edge, and dark padding under it that ends short of the rim. The edge is
    drawn in the maps: cut in the mesh it would chip."""
    m = (lambda f: f.sym()) if sym else (lambda f: f)
    if pad is not None:
        under = lo + 0.08 if np.isscalar(lo) else [(t, h + 0.08) for t, h in lo]
        p.layer(m(between(form, outline.grow(-pad), -0.4 if deep is None else -deep, under)), "rubber", 0.03)
    l = p.layer(m(between(form, outline, lo, hi)), mat, bevel)
    if edge:
        l.press(m(outline.ring(edge[0] / 2)), edge[1], wall=edge[0])
    l.sym = m
    return l


def pipe(l, strip, sym=False, mat="print", lift=0.05):
    """White piping: a raised strip with a hard edge, and a black line round it. The line is paint only: dirt gathers for
    a hand's breadth round anything sunk, and would grey the strip's edges."""
    f = strip.sym() if sym else strip
    l.paint(f.grow(0.035), "void")
    l.press(f, -0.06 - lift, 0.03, paint=mat)


def gap(l, line, sym=False, depth=0.16):
    """A panel gap: hair-fine, dark at the bottom."""
    f = line.sym() if sym else line
    l.press(f.grow(-0.011), 0.65 * depth, 0.02, paint="void")


def seam(l, line, depth=0.16, wall=0.07):
    """A main joint: a groove that is really there, dark only at its bottom."""
    l.press(line, depth, wall, carve=True)
    l.paint(line.grow(-0.02), "void")


def screw(l, frame, r=0.13, mat="metal"):
    """A small flush fastener: a dark ring, a metal head, a slot across it. Only in the maps."""
    q = plane(frame, 0.5)
    l.press(q.disc((0, 0), r * 1.28), 0.07, 0.035, paint="void")
    l.press(q.disc((0, 0), r), -0.07, 0.035, paint=mat)
    l.press(q.rect((0, 0), r * 0.55, r * 0.55, 0.01, 30), 0.08, 0.03, paint="void")


# ---- helmet --------------------------------------------------------------------------------------------------

class Egg(Field):
    """A smooth closed surface about a centre: its radius is a low polynomial of the direction, fitted to places it passes."""

    N, PAD = 128, 6

    def __init__(self, c, points, degree=6, ridge=2e-3):
        super().__init__(self.distance)
        self.c = np.array(c, float)
        q = np.array([(x, y, z, *(w or (1,))) for x, y, z, *w in points], float)
        d = q[:, :3] - self.c
        r = np.linalg.norm(d, axis=1)
        self.terms = [(i, j, k) for g in (degree - 1, degree) for i in range(0, g + 1, 2) for j in range(g + 1 - i) for k in [g - i - j]]
        X = self.basis(d / r[:, None])
        w = q[:, 3:4]
        self.q = np.linalg.lstsq(np.vstack([X * w, np.eye(X.shape[1]) * ridge]), np.concatenate([r * w[:, 0], np.zeros(X.shape[1])]), rcond=None)[0]
        self.miss = X @ self.q - r
        n = self.N
        th, ph = (np.arange(-self.PAD, n + self.PAD) + 0.5) * np.pi / n, np.arange(-self.PAD, 2 * n + self.PAD) * np.pi / n
        T, P = np.meshgrid(th, ph, indexing="ij")
        u = np.stack([np.cos(T), np.sin(T) * np.cos(P), np.sin(T) * np.sin(P)], -1)
        tab = (self.basis(u.reshape(-1, 3)) @ self.q).reshape(T.shape)
        rt, rp = np.gradient(tab, th, ph)
        k = 1 / np.sqrt(1 + (rt / tab) ** 2 + (rp / (tab * np.maximum(np.abs(np.sin(T)), 0.02))) ** 2)
        self._r, self._k = cp.asarray(nds.spline_filter(tab, 3), "f4"), cp.asarray(k, "f4")
        self.lo, self.hi = self.c - r.max() - 0.3, self.c + r.max() + 0.3

    def basis(self, u):
        return np.stack([u[:, 0] ** i * u[:, 1] ** j * u[:, 2] ** k for i, j, k in self.terms], 1)

    def distance(self, x, y, z):
        x, y, z = cp.broadcast_arrays(x - float(self.c[0]), y - float(self.c[1]), z - float(self.c[2]))
        r = cp.sqrt(x * x + y * y + z * z) + 1e-6
        n = self.N / np.pi
        q = cp.stack([cp.arccos(cp.clip(x / r, -1, 1)) * n - 0.5 + self.PAD, cp.mod(cp.arctan2(z, y) * n, 2 * self.N) + self.PAD])
        nd_ = SCULPT.nd
        return (r - nd_.map_coordinates(self._r, q, order=3, mode="nearest", prefilter=False)) * nd_.map_coordinates(self._k, q, order=1, mode="nearest")


def ovoid():
    """Places all over the helmet: at each height an ellipse through the outline of the front and of the side view."""
    from scipy.interpolate import CubicSpline, PchipInterpolator

    side = curve([(-2.0, 28.7), (-2.6, 29.4), (-3.1, 30.35), (-3.55, 31.8), (-3.85, 33), (-4.0, 34), (-3.92, 35.4), (-3.42, 36.7), (-2.62, 37.75), (-1.6, 38.42), (-0.2, 38.8), (0.9, 38.86)], 6)
    tail = curve([(0.9, 38.86), (2.2, 38.5), (3.2, 37.8), (3.95, 36.7), (4.28, 35.4), (4.2, 34.2), (3.75, 32.9), (2.9, 31.5), (1.6, 30.2), (0.35, 29.4), (-0.4, 28.7)], 6)
    wide = PchipInterpolator([28.7, 29.4, 30.35, 31.1, 32.0, 33.0, 34.0, 35.0, 36.0, 37.1, 38.05, 38.55, 38.8], [0.6, 1.12, 1.62, 2.0, 2.42, 2.82, 3.04, 3.12, 3.06, 2.72, 1.98, 1.25, 0.5])
    mid = PchipInterpolator([28.7, 29.5, 31, 32, 33, 34, 35, 37, 38.8], [-1.3, -1.25, -1.0, -0.6, -0.1, 0.3, 0.55, 0.75, 0.9])
    out = []
    for z in np.linspace(28.75, 38.8, 34):
        yf, yb = np.interp(z, side[:, 1], side[:, 0]), np.interp(z, tail[::-1, 1], tail[::-1, 0])
        for a in np.radians(np.arange(0, 181, 12)):
            m, c = float(mid(z)), np.cos(a)
            out.append((float(wide(z)) * np.sin(a), m - c * (m - yf if c > 0 else yb - m), z))
    return out


HEAD = Egg((0, 0.1, 34.0), ovoid())


def helmet(side):
    """One smooth egg: a glossy face shield split by an upright light, a crown shell behind it, an orange sweep under a
    white line from chin to nape, and a grey ear plate below. Every seam is a real step between two layers."""
    p = Part("helmet", (-4.1, -4.7, 28.9), (4.1, 5.2, 39.5), 0.03, {"head": 1}, density=1.5)
    sv, fv, rv = flank(), front(0.3), rear(0.3)
    off = Field(lambda x, y, z: 0.6 - cp.abs(x))
    # the sweep's edges, chin to nape
    low = C((-1.95, 29.9), (-1.35, 30.6), (-0.35, 31.55), (0.25, 32.6), (1.0, 33.75), (2.0, 34.65), (2.7, 35.08), (3.3, 35.45))
    top_ = C((-2.05, 30.35), (-1.5, 31.2), (-0.9, 32.1), (-0.25, 33.05), (0.5, 34.05), (1.5, 35.12), (2.4, 35.52), (3.3, 35.62)) + [(4.6, 35.6)]
    rim = C((-1.7, 29.7), (-1.15, 30.4), (-0.1, 31.25), (0.6, 32.25), (1.2, 32.62), (2.5, 32.95), (3.4, 33.2), (4.8, 33.25))
    mid_ = Field(lambda x, y, z: cp.maximum(cp.abs(x) - 2.02 - 0.12 * (z - 34.4), 1.6 - y))  # the middle of the nape stays blue
    # soft core, up into which the neck runs
    p.layer(HEAD.grow(-0.62) & sv.poly([(-6, 29.75), (-1.7, 29.85)] + rim[1:] + [(6, 40), (-6, 40)]), "rubber", 0.04)
    # dark seal that shows as a line round the opening
    p.layer((HEAD.grow(-0.12) - HEAD.grow(-0.9)) & (sv.poly([(-6, 29.2), (-1.75, 29.55)] + rim[1:] + [(6, 40), (-6, 40)]) - sv.poly([(-6, 28), (-1.2, 28), (-1.2, 41), (-6, 41)])), "rubber", 0.04)
    # crown and face shell
    upper = (sv.poly([(-6, 28.0), (-1.75, 28.0), (-2.0, 29.9)] + top_ + [(6, 35.6), (6, 40.5), (-6, 40.5)]) & Field(lambda x, y, z: 29.32 + 0.3 * x * x + 0.35 * (y + 2.7) - z)) | (mid_ & Field(lambda x, y, z: 33.2 - z - 0.09 * x * x))
    # face shield: a glass-smooth layer that runs in under the rim of the crown shell
    face = C((-0.55, 38.9), (-0.75, 37.9), (-1.3, 36.7), (-1.72, 35.4), (-1.86, 34.0), (-1.78, 32.6), (-1.75, 31.2), (-2.0, 30.0))
    shield_ = sv.poly(face + [(-2.0, 28.0), (-6, 28.0), (-6, 40.5), (-0.55, 40.5)])
    crown = upper - shield_
    l = p.layer((HEAD.grow(0.02) - HEAD.grow(-1.1)) & crown, "mark", 0.02)
    l.press(crown.ring(0.05), 0.08, wall=0.1)
    g = p.layer((HEAD - HEAD.grow(-0.8)) & upper & shield_.grow(0.3), "visor", 0.0)
    g.press(upper.ring(0.055), 0.09, wall=0.11)
    g.press(sv.line(face, 0.07), 0.12, 0.05, paint="void")
    # upright light: one flat field behind the glass in a black rim, all drawn in the maps, so that its edge is as sharp as
    # they are; the painter lights its middle line. Over the crown the rim goes on as a dark channel
    half_ = C((0.0, 37.75), (0.1, 37.35), (0.165, 36.5), (0.225, 35.4), (0.265, 34.3), (0.27, 33.4), (0.235, 32.4), (0.175, 31.4), (0.09, 30.45), (0.0, 30.05), n=8)
    lens = fv.poly(half_ + [(-x, z) for x, z in half_[-2:0:-1]])
    channel = Field(lambda x, y, z: cp.maximum(cp.abs(x) - 0.07, cp.maximum(37.72 - z - 100 * (y > 0), 34.6 - z)))
    for k in (g, l):
        k.press(channel, 0.14, 0.05, paint="void")
    g.press(lens.grow(0.15), 0.12, 0.05, paint="void")
    g.press(lens, -0.06, 0.03, paint="glow")
    l.press(Field(lambda x, y, z: cp.maximum(cp.abs(x) - 0.05, cp.maximum(33.0 - z, z - 34.4))) & rv.rect((0, 33.7), 3, 0.75), 0.18, 0.05, paint="void")
    # white line above the sweep
    white = [(-1.95, 30.55), (-1.5, 31.45), (-0.95, 32.45), (-0.55, 33.3), (-0.3, 34.3), (0.12, 35.25), (0.75, 36.05), (1.6, 36.62), (2.5, 36.86), (3.45, 36.8)]
    q = curve(white, 8)
    w = np.interp(np.linspace(0, 1, len(q)), (0, 0.2, 0.45, 0.6, 0.8, 1), (0.03, 0.05, 0.09, 0.14, 0.12, 0.012))
    d = np.gradient(q, axis=0)
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    n = np.stack([-d[:, 1], d[:, 0]], 1) * w[:, None]
    pipe(l, sv.poly(np.vstack([q + n, (q - n)[::-1]])) & off, lift=0.045)
    gap(l, sv.line(C((3.4, 36.8), (3.8, 36.72), (4.6, 36.45)), 0.022) & Field(lambda x, y, z: 0.13 - cp.abs(x)), depth=0.1)
    # two hairlines that follow the light over the temple and the nape
    gap(l, sv.line(C((-0.55, 38.6), (0.4, 37.9), (1.4, 37.55), (2.6, 37.5), (3.6, 37.1)), 0.02) & off, depth=0.09)
    gap(l, sv.line(C((3.15, 36.75), (2.75, 36.2), (2.55, 35.75)), 0.02) & off, depth=0.09)
    for s in (1, -1):
        for y, z in ((-0.05, 34.05), (3.35, 36.35), (-1.35, 31.95)):
            screw(l, l.on((8 * s, y, z), (-s, 0, 0)), 0.1)
        pins(l, [(0.95 * s, 9, 33.75)], (0, -1, 0), w=0.12, h=0.05, sym=False)
    # orange sweep, one layer lower
    band_ = sv.poly(low + top_[::-1]) - mid_.grow(0.05)
    l = p.layer((HEAD.grow(-0.06) - HEAD.grow(-0.7)) & band_, "accent", 0.02)
    l.press(band_.ring(0.05), 0.07, wall=0.1)
    gap(l, sv.line([(-0.62, 31.35), (-1.25, 32.1)], 0.02) & off, depth=0.1)
    gap(l, sv.line([(1.55, 34.35), (1.2, 34.95)], 0.02) & off, depth=0.1)
    for s in (1, -1):
        screw(l, l.on((8 * s, -1.55, 30.75), (-s, 0, 0)), 0.09)
    # ear plate: flat face, stands proud, with a sunk field and one slot
    ear = [(0.62, 33.25), (1.05, 33.72), (2.0, 34.5), (2.7, 34.86), (3.12, 34.98), (3.2, 34.3), (3.1, 33.5), (2.5, 33.1), (1.35, 32.72), (0.75, 32.72)]
    f = sv.poly(ear)
    solid_ = (HEAD.grow(0.3) - HEAD.grow(-0.4)) & f & Field(lambda x, y, z: cp.abs(x) - 3.24) & off
    l = p.layer(solid_, "metal", 0.03)
    l.press(f.ring(0.07), 0.14, wall=0.14)
    l.press(sv.poly([(1.35, 33.35), (2.15, 34.1), (2.75, 34.45), (2.85, 33.85), (2.4, 33.48), (1.5, 33.1)]), 0.1, 0.06, detail=False, paint="coat3")
    l.press(sv.line([(1.85, 33.52), (2.62, 34.02)], 0.055), 0.14, 0.04, paint="void")
    for s in (1, -1):
        for y, z in ((1.02, 33.05), (2.92, 34.72)):
            screw(l, l.on((8 * s, y, z), (-s, 0, 0)), 0.09)
    # link between ear plate and chin
    f = sv.poly([(-0.85, 30.85), (-0.2, 31.5), (0.35, 32.4), (0.55, 32.95), (0.68, 32.7), (0.58, 32.3), (-0.05, 31.32), (-0.7, 30.72)])
    l = p.layer((HEAD.grow(0.02) - HEAD.grow(-0.4)) & f & off, "coat3", 0.025)
    l.press(f.ring(0.04), 0.06, wall=0.08)
    # latch at the end of the crown channel
    g = Frame((0, 4.2, 34.45), (0, 1, 0.12))
    p.layer(slab(g, [(-0.72, 0.42), (-0.5, 0.68), (0.5, 0.68), (0.72, 0.42), (0.66, -0.5), (0.45, -0.66), (-0.45, -0.66), (-0.66, -0.5)], -0.5, 0.12), "coat3", 0.03)
    l = p.layer(slab(g, [(-0.56, 0.3), (-0.4, 0.5), (0.4, 0.5), (0.56, 0.3), (0.5, -0.36), (0.36, -0.5), (-0.36, -0.5), (-0.5, -0.36)], -0.4, 0.27), "steel", 0.03)
    l.press(plane(g, 1).rect((0, 0.02), 0.2, 0.22, 0.03), 0.2, 0.05, paint="void")
    for s in (1, -1):
        l.press(plane(g, 1).disc((0.38 * s, 0.02), 0.06), 0.1, 0.03, paint="void")
    return p


# ---- torso ---------------------------------------------------------------------------------------------------

def rise(x, a, b):
    """0 before a, 1 after b, smooth between."""
    k = np.clip((x - a) / (b - a), 0, 1)
    return k * k * (3 - 2 * k)


# the crest of the breast, in front view: the plate turns under below it, and the white line runs on it
CREST = [(5.75, 24.25), (5.0, 24.2), (3.9, 23.8), (3.05, 23.2), (2.4, 22.3), (1.95, 21.3), (1.62, 20.3), (1.36, 19.2)]


def breast(T, A, r):
    a = np.abs(A)
    q = np.array(_plain.xz(*CREST))[::-1]
    k = np.interp(a, q[:, 0], q[:, 1])
    s = 0.16
    fall = s * np.logaddexp(0, (T - k) / s)
    r = r + (0.1 - 0.46 * np.tanh(0.75 * fall)) * rise(a, 13, 24) * (1 - rise(a, 74, 100)) * (1 - rise(T, 11.0, 13.5))
    r = r + 0.16 * np.exp(-((a / 13) ** 2)) * (1 - rise(T, 11, 14))  # a keel down the middle
    wall = 7.0 / np.maximum(np.abs(np.sin(np.radians(A))), 0.2)  # flat under the arms
    r = -np.logaddexp(-r / 0.25, -wall / 0.25) * 0.25
    return r + 0.5 * np.exp(-(((180 - a) / 24) ** 2)) * (1 - rise(T, 9, 13))  # and the spine's furrow filled


_plain = Form(F.torso, 2, 20, gap=0.3, nt=5)
TORSO = Form(F.torso, 2, 20, gap=0.3, nt=5, edit=breast)
V = lambda *q: TORSO.xz(*q)
W = lambda *q: TORSO.xz(*q, back=True)


def catch(p, g, w=0.62, h=0.58, d=0.3, turn=0.0, mat="metal", face="steel"):
    """The kit's buckle: a cut-cornered frame, a dark well, a pale square key in it."""
    if turn:
        c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))
        g = Frame(g.o, g.w, g.u * c + g.v * s)
    k = 0.34 * min(w, h)
    c = [(-w, -h + k), (-w + k, -h), (w - k, -h), (w, -h + k), (w, h - k), (w - k, h), (-w + k, h), (-w, h - k)]
    l = p.layer(slab(g, c, -0.5, d), mat, 0.03)
    q = plane(g, 1.2)
    l.press(q.poly(c).ring(0.07), 0.09, 0.12)
    l.press(q.rect((0, -0.04 * h), w * 0.62, h * 0.62, 0.08), 0.22, 0.05, paint="void")
    k = p.layer(box(Frame(g.point(0, -0.04 * h, d - 0.16), g.w, g.u), w * 0.47, h * 0.47, 0.17, 0.07), face, 0.025)
    return l


def chest(side):
    """One breastplate: a fair shell with a crest the white line runs on, a closure down the middle, a keel tongue that
    the belly plates go on from, and a flank plate under each arm with its buckle."""
    p = Part("chest", (-7.6, -7.4, 17.6), (7.6, 1.6, 28.6), 0.04, {"spine4": 1})
    # flank plates, under the breastplate
    o = TORSO.poly(V((3.7, 22.6), (4.2, 20.6), (4.6, 19.6)) + TORSO.az((74, 19.5), (80, 19.35), (100, 19.8), (104, 21.0), (98, 22.6), (84, 23.6), (66, 23.6)), 0.08)
    l = shellac(p, TORSO, o, -0.3, 0.28, "coat", sym=True)  # the long strap runs through under it
    gap(l, TORSO.line(TORSO.az((60, 20.9), (88, 20.6), (103, 21.0)), 0.022), True, 0.12)
    for s in (1, -1):
        g = TORSO.frame(70 * s, 11.05, 0.16)
        screw(l, l.on(TORSO.at(80 * s, 10.7, 3), F.torso.axis(10.7) - TORSO.at(80 * s, 10.7, 3)), 0.12)
    # the breastplate
    edge = V((-1.5, 26.4), (-0.6, 25.3), (0.6, 25.3), (1.5, 26.4), (2.5, 27.45), (4.0, 27.7), (4.85, 27.15)) + C(*V((4.85, 27.15), (5.3, 26.0), (5.62, 24.9)), *TORSO.az((67, 23.6), (70, 22.6)), n=6)[1:] + V((5.0, 21.95), (4.1, 21.85)) + C(*V((4.1, 21.85), (3.05, 21.35), (2.3, 20.4), (1.8, 19.4), (1.64, 18.85)), n=6)[1:] + V((-1.64, 18.85))
    o = TORSO.poly(edge, 0.05)
    l = shellac(p, TORSO, o, -0.22, 0.42, "mark", edge=(0.16, 0.13), sym=True, bevel=0.025)
    # white line on the crest, from the armhole to the tongue
    white = V(*[(x, z) for x, z in CREST[1:]])
    white = [TORSO.az((63, 24.32))[0]] + white
    pipe(l, TORSO.strip(white, (0.03, 0.1, 0.13, 0.13, 0.11, 0.08, 0.03)), True)
    # panel lines: one along the collar bone, one on the flank; the long centre plate comes on top
    gap(l, TORSO.line(C(*V((0.95, 25.0), (2.2, 25.9), (3.7, 26.1), (5.3, 25.5)), n=6), 0.024), True, 0.13)
    gap(l, TORSO.line(V((4.35, 24.0), (4.6, 22.6), (4.45, 21.6)), 0.022), True, 0.12)
    for s in (1, -1):
        for x, z in ((3.6, 27.0), (5.05, 22.75), (1.62, 19.35)):
            screw(l, l.on((x * s, -9, z), (0, 1, 0)), 0.15)
        g = l.on((4.35 * s, -9, 26.75), (-0.25 * s, 1, 0))
        recess(l, g, 0.3, 0.05, 0.16, turn=30 * s)
    # throat piece: a small keystone over the closure
    y = TORSO.at(0, 5.0)[1]
    g = Frame((0, y + 0.25, 26.05), (0, -1, 0.42))
    k = p.layer(slab(g, [(-1.05, 0.95), (1.05, 0.95), (0.82, -0.5), (0.45, -0.95), (-0.45, -0.95), (-0.82, -0.5)], -0.7, 0.2), "coat3", 0.035)
    k.press(plane(g, 1.2).poly([(-1.05, 0.95), (1.05, 0.95), (0.82, -0.5), (0.45, -0.95), (-0.45, -0.95), (-0.82, -0.5)]).ring(0.07), 0.08, 0.1)
    # flank buckles, over the edge of the breastplate
    for s in (1, -1):
        g = l.on((5.95 * s, -9, 22.2), (-0.3 * s, 1, 0))
        catch(p, Frame(g.o - g.w * 0.05, g.w, g.u), 0.66, 0.6, 0.3, turn=-18 * s)
    return p


def back(side):
    """Two blade plates and a spine plate over a ribbed channel, with the hinges of the fins and a tongue below."""
    p = Part("back", (-7.4, 0.5, 17.6), (7.4, 8.6, 29.4), 0.04, {"spine4": 1})
    A = (0, -1, 0)
    # ribbed channel
    o = TORSO.poly(W((1.9, 28.0), (3.2, 27.1), (2.6, 24.4), (1.8, 21.4), (-1.8, 21.4), (-2.6, 24.4), (-3.2, 27.1), (-1.9, 28.0)), 0.1)
    l = p.layer(between(TORSO, o, -0.4, 0.12), "rubber", 0.05)
    for z in np.arange(21.9, 28.2, 0.42):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.35 * cp.abs(x)) - 0.05), 0.12, 0.14)
    # tongue
    o = TORSO.poly(W((2.75, 21.9), (2.1, 20.6), (1.45, 18.9), (-1.45, 18.9), (-2.1, 20.6), (-2.75, 21.9), (-1.4, 23.2), (1.4, 23.2)), 0.05)
    l = shellac(p, TORSO, o, -0.22, 0.34, "coat", sym=False)
    gap(l, TORSO.line(W((0, 22.0), (0, 18.8)), 0.022), False, 0.12)
    # blades
    edge = C(*W((1.75, 24.7), (2.4, 25.55), (3.3, 26.0), (4.4, 25.95)), n=5) + W((5.3, 25.55), (5.75, 24.8), (5.6, 23.7), (4.45, 22.35)) + C(*W((4.45, 22.35), (3.35, 21.4), (2.6, 20.3), (2.1, 19.1)), n=5)[1:] + W((1.5, 19.1), (1.3, 21.6), (1.4, 23.4))
    o = TORSO.poly(edge, 0.05)
    l = shellac(p, TORSO, o, -0.2, 0.55, "mark", edge=(0.16, 0.13), sym=True, bevel=0.025)
    white = W((5.7, 24.25), (4.6, 23.95), (3.55, 23.35), (2.75, 22.3), (2.2, 21.0), (1.85, 19.5))
    pipe(l, TORSO.strip(white, (0.03, 0.11, 0.13, 0.12, 0.09, 0.03)), True)
    gap(l, TORSO.line(C(*W((2.3, 25.35), (2.55, 24.0), (2.2, 22.6), (1.6, 21.4)), n=6), 0.024), True, 0.13)
    gap(l, TORSO.line(W((4.35, 23.8), (4.65, 22.9), (4.4, 22.1)), 0.022), True, 0.12)
    for s in (1, -1):
        for x, z in ((4.85, 25.05), (4.85, 23.15), (1.75, 20.15)):
            screw(l, l.on((x * s, 14, z), A), 0.15)
        slots(l, l.on((3.45 * s, 14, 24.75), A), 3, 0.34, 0.05, 0.24, 0.16, turn=-14 * s)
    # spine plate, proud of both
    edge = W((-1.05, 28.75), (1.05, 28.75), (1.95, 27.95), (1.75, 27.0), (0.98, 25.6), (0.82, 23.5), (0.6, 23.1), (-0.6, 23.1), (-0.82, 23.5), (-0.98, 25.6), (-1.75, 27.0), (-1.95, 27.95))
    o = TORSO.poly(edge, 0.05)
    l = shellac(p, TORSO, o, 0.0, 0.72, "coat", edge=(0.16, 0.13), bevel=0.025, deep=0.2)
    pipe(l, TORSO.strip(W((1.62, 27.75), (1.2, 27.25), (0.72, 26.2), (0.55, 24.9), (0.45, 23.7)), (0.09, 0.09, 0.07, 0.06, 0.03)), True)
    gap(l, TORSO.line(W((-1.2, 28.05), (0, 27.75), (1.2, 28.05)), 0.024), False, 0.13)
    l.press(rear(2).line([(0, 26.75), (0, 26.1)], 0.075), 0.2, 0.05, paint="void")
    g = l.on((0, 14, 23.35), A)
    catch(p, Frame(g.o - g.w * 0.12, g.w, g.u), 0.66, 0.62, 0.28)
    return p


def fin(side):
    """A long blade beside the head, its broad face turned halfway to the front, hinged at the root of the collar: lacquer
    over a lens-shaped core, a pale leading edge, an orange field behind it, a barb on the trailing edge."""
    p = Part("back_fin", (2.3, 2.7, 25.6), (11.6, 10.6, 37.8), 0.03, {"spine4": 1})
    o, turn = np.array((3.85, 4.25, 27.5)), np.radians(54)
    n = np.array((np.cos(turn), -np.sin(turn), 0))
    g = Frame(o, n, (0, 0, 1))

    def on(x, z):
        """Place on the blade seen from the front at (x, z)."""
        q = np.array((x, o[1] - n[0] * (x - o[0]) / n[1], z)) - o
        return float(q @ g.v), float(q @ g.u)

    stem = C(*[on(*q) for q in ((3.6, 26.8), (3.95, 28.3), (4.65, 29.95))], n=8)
    lead = C(*[on(*q) for q in ((4.65, 29.95), (6.5, 32.35), (8.7, 34.8), (11.05, 37.1))], n=10)
    trail = C(*[on(*q) for q in ((11.05, 37.1), (10.45, 35.4), (9.75, 33.7), (8.85, 31.85))], n=10)
    foot = C(*[on(*q) for q in ((8.85, 31.85), (7.2, 31.05), (5.75, 29.4), (5.0, 27.8), (4.85, 26.8))], n=10)
    a, b = stem + lead[1:], trail + foot
    q = plane(g, 1.0)
    edge = q.poly(a + b)
    # a lens: thick along the middle, thin to the edges
    lens = Field(lambda *w: cp.abs(g.local(*w)[2]) - cp.clip(0.07 - 0.3 * edge(*w), 0.05, 0.27))
    l = p.layer(Field((edge & lens).fn, p.lo, p.hi), "coat", 0.02)

    # colours: the leading edge pale, an orange band behind it that ends in the tip, the rest blue
    band = (q.line(a[4:], 0.52) | q.line(trail[:-4], 0.13) | q.disc(trail[0], 1.5)) & edge.grow(0.3)
    l.paint(band.grow(0.035), "void")
    l.press(band, -0.08, 0.03, paint="accent")
    l.paint(q.line(a, 0.235) & edge.grow(0.3), "void")
    l.press(q.line(a, 0.2) & edge.grow(0.3), -0.08, 0.03, paint="print")
    l.press(edge.grow(-0.42) - band.grow(0.22), 0.05, 0.12)
    gap(l, q.line([on(5.35, 29.75), on(6.5, 30.05)], 0.024), depth=0.13)
    e = on(7.75, 32.55)
    l.cut(Field(q.disc(e, 0.2).fn), detail=False)
    p.layer(drum(Frame(g.point(*e, 0), g.w, g.u), 0.36, -0.33, 0.33) - Field(q.disc(e, 0.19).fn), "steel", 0.02)
    e = on(6.45, 31.1)
    for s in (1, -1):
        p.bolt(l, g.point(*e, 2 * s), 0.2, along=-g.w * s)
    # hinge: a cut-cornered block that grips the root, with a pin through it
    k = Frame(g.point(*on(4.2, 27.75), 0), n, np.array(on(4.75, 29.6))[0] * g.v * 1.0 + (29.6 - 27.5) * g.u - (on(4.2, 27.75)[0] * g.v + 0.25 * g.u))
    c = [(-0.78, -1.3), (0.78, -1.3), (0.92, -0.6), (0.92, 0.2), (0.62, 0.8), (-0.62, 0.8), (-0.92, 0.2), (-0.92, -0.6)]
    h = p.layer(slab(k, c, -0.5, 0.5), "metal", 0.04)
    f = plane(k, 1.5).poly(c)
    h.press(f.ring(0.07), 0.09, 0.12)
    h.press(plane(k, 1.5).rect((0, 0.52), 0.42, 0.045, 0.02), 0.12, 0.04, paint="void")
    for s in (1, -1):
        p.bolt(h, k.point(0, -0.12, 3 * s), 0.3, along=-k.w * s)
    return p


COLLAR_ = Limb(B, (0, 0.35, 32), (0, 0.35, 26), radius=3)


def loft(rows):
    """r(T, A) through rows {station: [(angle, r), ...]}, the same left and right, smooth both ways."""
    from scipy.interpolate import CubicSpline

    ts = sorted(rows)
    grid = np.arange(0, 181, 5.0)
    ring = []
    for t in ts:
        a, r = np.array(rows[t], float).T
        ring.append(CubicSpline(a, r, bc_type="clamped")(grid))
    along = CubicSpline(ts, np.array(ring), axis=0, bc_type="natural")

    def edit(T, A, r):
        q = along(T[:, 0])
        return np.array([CubicSpline(grid, k, bc_type="clamped")(np.abs(a)) for k, a in zip(q, A)])

    return edit


def collar(side):
    """Stand-up collar: a lacquered shell open at the throat with a pale rolled rim, on a riveted tan band."""
    p = Part("collar", (-6, -5.4, 26.0), (6, 6.4, 32), 0.035, {"spine4": 1})
    f = Form(COLLAR_, 0.4, 5.9, edit=loft({0.4: [(0, 3.0), (90, 3.1), (180, 3.3)], 2.2: [(0, 3.3), (90, 3.35), (180, 3.6)], 3.6: [(0, 3.72), (45, 3.85), (90, 4.0), (180, 4.35)], 5.0: [(0, 3.95), (45, 4.2), (90, 5.0), (180, 5.05)], 5.9: [(0, 3.95), (45, 4.3), (90, 5.4), (180, 5.4)]}))
    z = lambda *q: f.az(*q)
    # tan band with rivets, shut all the way round
    o = f.poly(z((-12, 27.7), (0, 27.6), (12, 27.7), (22, 28.1), (45, 28.85), (90, 29.55), (135, 29.95), (180, 30.0), (200, 30.0), (200, 28.4), (180, 28.4), (135, 28.25), (90, 27.85), (45, 27.15), (25, 26.65), (0, 26.4), (-12, 26.4)), 0.05)
    l = shellac(p, f, o, -0.6, 0.12, "steel", edge=(0.12, 0.09), sym=True, pad=None)
    for a in (34, 54, 74, 94, 114, 134):
        for s in (1, -1):
            zz = np.interp(a, (17, 45, 90, 135), (26.95, 27.65, 28.4, 28.87)) - 0.05
            t = f.az((a, zz))[0][1]
            screw(l, l.on(f.at(a * s, t, 1.5), f.limb.axis(t) - f.at(a * s, t, 1.5)), 0.12)
    # shell, open in a V at the throat; its ends and those of the rim run in under the clasp
    top_ = z((8, 27.3), (13, 27.95), (24, 28.95), (35, 29.6), (48, 29.85), (90, 30.35), (135, 30.8), (180, 30.95), (200, 30.95))
    low_ = z((200, 28.95), (180, 28.95), (135, 28.85), (90, 28.4), (45, 27.8), (24, 27.2), (8, 26.9))
    o = f.poly(top_ + low_, 0.05)
    p.layer(between(f, o.grow(-0.12), -0.75, 0.1).sym(), "nylon", 0.05)
    l = shellac(p, f, o, -0.2, 0.34, "coat", edge=(0.14, 0.11), sym=True, pad=None)
    gap(l, f.line(z((62, 30.1), (66, 28.0)), 0.024), True, 0.13)
    gap(l, f.line(z((128, 30.8), (122, 28.8)), 0.024), True, 0.13)
    for s in (1, -1):
        for a, zz in ((50, 29.2), (76, 29.6)):
            t = f.az((a, zz))[0][1]
            screw(l, l.on(f.at(a * s, t, 1.5), f.limb.axis(t) - f.at(a * s, t, 1.5)), 0.12)
    # pale rim, round the opening too
    run = curve([f.at(a, t, 0.04) for a, t in z((8, 27.3), (13, 27.95), (24, 28.95), (35, 29.6), (48, 29.86), (90, 30.36), (135, 30.82), (180, 30.97))], 8)
    p.layer(polyseg(run, 0.15).sym(), "steel", 0.0)
    # clasp at the throat
    t = f.az((0, 27.0))[0][1]
    g = Frame(f.at(0, t, 0.1), (0, -1, 0.16))
    c = [(-0.98, 0.5), (-0.68, 0.86), (0.68, 0.86), (0.98, 0.5), (0.82, -0.62), (0.5, -0.92), (-0.5, -0.92), (-0.82, -0.62)]
    l = p.layer(slab(g, c, -0.9, 0.36), "coat3", 0.035)
    l.press(plane(g, 1.2).poly(c).ring(0.07), 0.09, 0.12)
    catch(p, Frame(g.point(0, 0, 0.3), g.w, g.u), 0.66, 0.66, 0.26)
    # clip at the nape
    a = f.at(180, 2.2, 0.3)
    g = Frame(a, (0, 1, 0.25))
    c = [(-0.95, 0.75), (-0.6, 1.1), (0.6, 1.1), (0.95, 0.75), (1.05, -0.55), (0.7, -1.0), (-0.7, -1.0), (-1.05, -0.55)]
    l = p.layer(slab(g, c, -0.8, 0.16), "metal", 0.035)
    l.press(plane(g, 1.2).poly(c).ring(0.08), 0.09, 0.12)
    catch(p, Frame(g.point(0, -0.05, 0.05), g.w, g.u), 0.55, 0.62, 0.26)
    return p


def neck(side):
    """Corded sleeve from the collar up into the back of the helmet; it leans back with the head."""
    p = Part("collar_neck", (-3.2, -3.4, 27.0), (3.2, 4.4, 34.2), 0.04, ["run", (0, 1.0, 27.8), (0, 0, 1), 0.2, 3.4, {"spine4": 1}, {"head": 0.9, "neck": 0.1}])

    def egg(x, y, z):
        back_ = 2.35 + 0.22 * (z - 28)  # its line behind; in front it stays close to the throat
        mid, half = (back_ - 2.6) / 2, (back_ + 2.6) / 2
        return (cp.sqrt((x / 2.4) ** 2 + ((y - mid) / half) ** 2 + 1e-6) - 1) * 2.4

    l = p.layer(Field(egg) & below(33.75) & above(27.2), "rubber", 0.05)
    wave = lambda x, y, z: z - 0.16 * y - 0.05 * cp.clip(1.2 - y, 0, 9) ** 2
    l.press(Field(lambda *q: cp.abs((wave(*q) / 0.36) % 1 - 0.5) * 0.36 - 0.045), 0.1, 0.12)
    for s in (1, -1):  # two folds that sweep from behind the ear down to the throat
        for a in (0.0, 1.5):
            l.press(Field(lambda x, y, z, a=a, s=s: cp.maximum(cp.abs(z - 30.9 - a - 0.85 * (y - 1.0) - 0.12 * (y - 1.0) ** 2) - 0.05, 0.4 - s * x)), 0.16, 0.14)
    return p


FRONT_HALF = [(25.5, 0.5), (24.8, 0.72), (23.6, 1.02), (22.2, 1.24), (20.6, 1.26), (18.9, 1.2), (17.4, 1.13), (16.2, 1.07), (15.0, 1.08), (14.1, 1.2), (13.75, 1.16), (13.3, 0.82), (12.45, 0.7)]
BACK_HALF = [(23.0, 0.62), (21.6, 1.0), (20.2, 1.12), (19, 1.1), (17.8, 1.0), (16.4, 0.9), (15.4, 0.94), (14.7, 1.12), (14.35, 1.1), (13.9, 0.82), (13.15, 0.7)]


# Lower ends of the plates of that line, down from the breastbone: in front, behind. Each shows a hand's breadth and runs on
# up behind the one above, far enough that a deep bend never uncovers its top.
ENDS = ((18.5, 17.3, 15.95), (18.5, 17.4, 16.25))
FEET = (15.1, 15.3)
LIFTS = ((0.38, 0.24, 0.1), (0.34, 0.22, 0.1))


def marks(l, back_):
    """The line's own drawing, which goes on from plate to plate: a joint down the middle, a hair each side, white behind."""
    half_, see = (BACK_HALF, rear(0)) if back_ else (FRONT_HALF, front(0))
    seam(l, see.line([(0, half_[0][0] - 0.45), (0, half_[-4][0] - 0.05)], 0.035))
    gap(l, see.line([(w - 0.34, z) for z, w in half_[2:-3]], 0.022).sym(), depth=0.13)
    if back_:
        pipe(l, TORSO.strip(W((0.86, 20.6), (0.84, 19.2), (0.72, 17.9), (0.56, 16.6)), (0.03, 0.08, 0.07, 0.03)).sym())


def wide(back_, z):
    z_, w_ = np.array(BACK_HALF if back_ else FRONT_HALF).T
    return float(np.interp(-z, -z_, w_))


def abdomen(back_):
    """The line of the whole kit: a plate from the breastbone (or the spine plate), three lames that slide behind it and
    each other, and a block in the girdle's notch. This is the plate; it lies on the breastplate's tongue."""
    half_, at_, k = (BACK_HALF, W, 180) if back_ else (FRONT_HALF, V, 0)

    def make(side):
        end = ENDS[back_][0]
        p = Part("abdomen_tail" if back_ else "abdomen_plate", (-2.0, 2.4 if back_ else -7, end - 0.6), (2.0, 7.6 if back_ else -2.6, half_[0][0] + 0.5), 0.03, {"spine4": 1})
        run = curve([(w, z) for z, w in half_[:-4] if z > end + 0.3], 4)
        side_ = [tuple(q) for q in run] + [(wide(back_, end), end + 0.25)]
        o = TORSO.poly(at_(*side_, (0, end), *[(-x, z) for x, z in side_[::-1]]), 0.05, mid=k)
        on_, t = (0.48 if back_ else 0.56), 30 - 18.85
        l = shellac(p, TORSO, o, [(t, on_ - 0.32), (t + 0.3, 0.1)], on_, "coat", edge=(0.13, 0.11), bevel=0.03, pad=None)
        marks(l, back_)
        return p
    return make


def block(p, back_):
    half_, at_, k = (BACK_HALF, W, 180) if back_ else (FRONT_HALF, V, 0)
    top_, end = FEET[back_], half_[-1][0]
    side_ = [(wide(back_, top_) - 0.05, top_ - 0.2)] + [(w, z) for z, w in half_[-4:]]
    o = TORSO.poly(at_((0, top_), *side_, *[(-x, z) for x, z in side_[::-1]]), 0.05, mid=k)
    l = shellac(p, TORSO, o, [(30 - top_, -0.1), (30 - end, 0.02)], [(30 - top_, 0.36), (30 - end, 0.42)], "coat", edge=(0.13, 0.11), bevel=0.03, pad=None)
    marks(l, back_)
    see = rear(0) if back_ else front(0)
    z0, z1 = half_[-3][0] - 0.12, end + 0.2
    f = see.poly([(-wide(back_, z0) + 0.25, z0), (wide(back_, z0) - 0.25, z0), (0.44, z1), (-0.44, z1)])
    l.press(f, -0.09, 0.09)
    l.press(f.grow(0.05).ring(0.025), 0.1, 0.04, paint="void")


def feet(side):
    p = Part("abdomen_foot", (-1.6, -7, 11.8), (1.6, 7.0, 15.8), 0.03, {"spine1": 1})
    for back_ in (False, True):
        block(p, back_)
    return p


def lame_line(i):
    """One lame of the line in front and its fellow behind. They lie on rubber and get narrower where they are hidden."""
    def make(side):
        p = Part(f"abdomen_lame{i}", (-1.9, -7, 13.0), (1.9, 7.4, 20.9), 0.03, {"spine3": 1})
        for back_ in (False, True):
            at_, k = (W, 180) if back_ else (V, 0)
            over = ENDS[back_][i]  # where the plate above ends
            low = ENDS[back_][i + 1] if i < 2 else FEET[back_] - 1.45
            top_, hi = over + (2.3 if back_ else 1.85), LIFTS[back_][i]
            slim = [(wide(back_, over) - 0.02, over - 0.02), (wide(back_, over) - 0.12, over + 0.5), (wide(back_, over) - 0.3, top_)]
            tail = [(wide(back_, low), low + 0.25), (0, low)] if i < 2 else [(0.85, low + 0.6), (0.6, low), (0, low)]
            side_ = [*slim[::-1], *[(wide(back_, z), z) for z in np.arange(over - 0.35, low + 0.5, -0.35)], *tail]
            o = TORSO.poly(at_(*side_, *[(-x, z) for x, z in side_[-2::-1]]), 0.05, mid=k)
            l = shellac(p, TORSO, o, hi - 0.45, [(30 - top_, hi - 0.24), (30 - over - 0.5, hi), (30 - low, hi)], "coat", edge=(0.13, 0.11), bevel=0.03, pad=0.12, deep=0.55)
            marks(l, back_)
        if i == 1:  # straps that run out from it behind
            dart(p)
        return p
    return make


def dart(p):
    o = TORSO.poly(W((0.62, 18.2), (1.1, 18.0), (1.62, 16.6), (1.55, 15.9), (0.95, 14.75), (0.62, 14.7)), 0.05)
    shellac(p, TORSO, o, -0.22, 0.03, "accent", edge=(0.1, 0.09), sym=True)


def rib(name, outline, weights, mat="accent", trim=None, bolt_=None, lift=0.24, low=-0.12, one=False):
    """A flat strap each side of the waist, half as thick as the plates; both ends run in under what is next to it."""
    def make(side):
        p = Part(name, (0.3 if one else -7.6, -6.6, 13.2), (7.6, 6.8, 23.6), 0.035, weights)
        o = outline
        l = shellac(p, TORSO, o, low, lift, mat, edge=(0.1, 0.09), sym=not one)
        if trim:
            pipe(l, trim, True)
        for a, t in bolt_ or ():
            for s in (1,) if one else (1, -1):
                q = TORSO.at(a * s, t, 2)
                p.bolt(l, q, 0.18, along=F.torso.axis(t) - q)
        return p
    return make


SHORT = V((4.35, 21.95), (3.75, 21.0), (2.75, 19.9), (0.8, 17.65))
LONG = V((0.8, 15.9), (2.05, 17.3), (3.3, 18.65), (4.5, 19.9)) + TORSO.az((80, 20.75), (102, 20.6)) + W((4.85, 20.1), (3.95, 20.95), (2.9, 22.4))
RIBS = {
    "abdomen_rib0": rib("abdomen_rib0", TORSO.strip(SHORT, (0.36, 0.36, 0.31, 0.2)), {"spine4": 0.65, "spine3": 0.35}, trim=TORSO.strip(SHORT, (0.08, 0.08, 0.07, 0.03), shift=0.2), lift=0.34),
    "abdomen_tie": rib("abdomen_tie", TORSO.strip(W((4.7, 19.4), (3.0, 17.9), (0.6, 15.8)), (0.3, 0.3, 0.3)), {"spine3": 0.75, "spine2": 0.25}, mat="coat3", lift=0.12),
}
WRAP = rib("abdomen_rib1", TORSO.strip(LONG, (0.3, 0.42, 0.52, 0.55, 0.55, 0.55, 0.55, 0.52, 0.5)), ["run", (0, 0, 20.4), (0, 0, -1), 0.0, 4.4, {"spine4": 1}, {"spine4": 0.4, "spine3": 0.6}], bolt_=[*V((3.95, 19.15)), *W((4.4, 20.55))], lift=0.1, low=-0.24, one=True)


# ---- yoke ----------------------------------------------------------------------------------------------------

TRAP = Form(Limb(B, (2.4, 1.2, 26.2), (6.4, 1.2, 26.0), out=(0, 0, 1)), 0, 4, gap=0.3, nt=3, na=2, most=4.2)


def yoke(side):
    """Plate over the slope of the shoulder, from the collar to the cap, before and behind: blue in a tan frame."""
    p = Part("harness_yoke", (2.2, -4.2, 25.0), (6.4, 5.6, 30.6), 0.035, {"spine4": 0.65, "shoulder_L": 0.35})
    for pts in ([(8, 1.0), (40, 0.95), (66, 1.2), (86, 1.6), (86, 2.75), (66, 2.95), (42, 2.75), (26, 2.35), (8, 1.9)], [(93, 1.6), (112, 1.3), (138, 1.0), (165, 0.9), (165, 2.6), (138, 2.8), (112, 2.95), (93, 2.75)]):
        o = TRAP.poly(pts, 0.05)
        shellac(p, TRAP, o, -0.25, 0.14, "steel", edge=(0.1, 0.08), bevel=0.025)
        l = shellac(p, TRAP, o.grow(-0.17), -0.1, 0.26, "coat", edge=(0.1, 0.08), bevel=0.03, pad=None)
    return p


# ---- arms ----------------------------------------------------------------------------------------------------

def dome(frame, rv, ru, rw, k=2.0, low=1.0):
    """An egg about a frame, with a distance that is nearly true, so that shells cut from it are even. low < 1 draws its
    lower half out downwards."""
    r = (rv, ru, rw)

    def fn(*p):
        v, u, w = frame.local(*p)
        q = [cp.abs(a) / b for a, b in zip((v, cp.where(u < 0, u * low, u), w), r)]
        n = (q[0] ** k + q[1] ** k + q[2] ** k + 1e-9) ** (1 / k)
        g = cp.sqrt(sum((a / n) ** (2 * k - 2) / b**2 for a, b in zip(q, r)) + 1e-9)
        return (n - 1) / g

    return Field(fn, *frame.box(rv + 0.7, ru / low + 0.7, (-rw - 0.7, rw + 0.7)))


TILT = np.radians(27)
CAP = Frame((6.55, 1.5, 25.15), (np.cos(TILT), 0, np.sin(TILT)), (-np.sin(TILT), 0, np.cos(TILT)))


def pauldron(side):
    """Shoulder cap: an orange dome in three panels over a dark lip, with a pale rim that ends in a keystone."""
    p = Part("pauldron", (3.2, -4.0, 20.6), (13.4, 7.0, 31.6), 0.04, {"upperarm_L": 0.7, "mid_arm_L": 0.3})
    d = dome(CAP, 3.45, 3.3, 4.4, 2.25, 0.45)
    q = Chart(lambda x, y, z: (y - 1.5 + 0 * x, CAP.local(x, y, z)[1]))
    out = Field(lambda *w: -0.35 - CAP.local(*w)[2] + 0.28 * cp.clip(CAP.local(*w)[1], 0, 9), p.lo, p.hi)
    both = lambda pts: pts + [(-x, y) for x, y in pts[::-1]]
    shape = lambda pts, g=0.0: q.poly(both(pts), 0.05).grow(g) & out
    shell_ = lambda f, lo, hi: Field(((d.grow(hi) & f) - d.grow(lo)).fn, p.lo, p.hi)
    top = [(-4.6, 4.5), (-4.6, 0.6)]
    orange = top + [(-3.32, 0.45)] + C((-3.32, 0.45), (-2.62, -0.95), (-1.86, -1.85), (-1.15, -2.38), n=5)[1:] + [(-0.78, -2.7)]
    lip = top[:1] + [(-4.6, 0.05), (-3.3, -0.12)] + C((-3.3, -0.12), (-2.72, -1.45), (-2.0, -2.42), (-1.25, -2.95), n=5)[1:] + [(-0.78, -3.2)]
    rim = top[:1] + [(-4.6, -0.32), (-3.3, -0.44)] + C((-3.3, -0.44), (-2.78, -1.8), (-2.1, -2.75), (-1.3, -3.28), n=5)[1:] + [(-0.8, -3.52)]
    p.layer(shell_(shape(lip, -0.1), -0.62, -0.05), "rubber", 0.05)
    l = p.layer(shell_(shape(lip), -0.3, 0.12), "coat3", 0.03)
    # pale rim along the lower edge
    f = Field((shape(rim) - shape(lip, -0.17)).fn, p.lo, p.hi)
    l = p.layer(shell_(f, -0.34, 0.3), "steel", 0.03)
    for x, y in ((-3.0, -0.92), (-1.8, -2.75), (1.8, -2.75), (3.0, -0.92)):
        o = CAP.point(0, y, 8) * (1, 0, 1) + (0, 1.5 + x, 0)
        screw(l, l.on(o, -CAP.w), 0.1)
    # orange dome
    f = shape(orange)
    l = p.layer(shell_(f, -0.24, 0.46), "accent", 0.025)
    l.press(f.ring(0.08), 0.13, wall=0.15)
    ridge = [(-1.42, 3.9), (-1.2, 2.6), (-0.95, 0.6), (-0.72, -1.4), (-0.52, -1.75)]
    mid = q.poly(both(ridge))
    l.press(mid, -0.1, 0.12)
    for m in (1, -1):
        gap(l, q.line([(x * m, y) for x, y in ridge[:4]], 0.03), depth=0.16)
        l.press(q.line([(x * m, y) for x, y in ((-3.6, 1.15), (-2.75, 0.0), (-1.85, -1.05), (-0.95, -1.7))], 0.022), 0.1, 0.04, paint="void")
        o = CAP.point(0, 0.9, 8) * (1, 0, 1) + (0, 1.5 + 2.86 * m, 0)
        h = l.on(o, -CAP.w)
        l.press(plane(h, 0.8).disc((0, 0), 0.4), 0.12, 0.08)
        p.bolt(l, h.point(0, 0, 3), 0.27, along=-h.w)
    # keystone: slot between the lower ends of the seams, and the block on the rim
    l.press(q.rect((0, -2.05), 0.42, 0.1, 0.06), 0.2, 0.05, paint="void")
    f = q.poly([(-0.78, -2.88), (0.78, -2.88), (0.62, -3.78), (-0.62, -3.78)]) & out
    l = p.layer(shell_(f, -0.36, 0.42), "metal", 0.03)
    l.press(f.ring(0.06), 0.08, 0.1)
    l.press(q.rect((0, -3.28), 0.4, 0.16, 0.05), 0.18, 0.05, paint="void")
    return p


FU = Form(F.upper, 3.4, 10.8, gap=0.27, most=3.3, na=2)


def armband(side):
    """Upper arm: one lacquered sleeve plate, open on the inside, white lines before and behind, a pale bracket over the elbow."""
    p = Part("armband", (5, -4, 14.5), (18, 6, 27), 0.035, {"upperarm_L": 1})
    o = FU.poly(C((-46, 5.3), (-28, 4.5), (20, 4.0), (90, 3.9), (160, 4.0), (206, 4.5), (226, 5.3), n=5) + C((228, 6.6), (222, 7.9), (204, 9.0), (178, 9.75), n=5) + [(140, 10.0), (128, 9.2), (52, 9.2), (40, 10.0)] + C((2, 9.75), (-26, 9.0), (-44, 7.9), (-49, 6.6), n=5), 0.05, mid=90)
    l = shellac(p, FU, o, -0.2, 0.3, "coat", edge=(0.14, 0.11), bevel=0.025)
    f = FU.poly(C((58, 3.6), (64, 6.2), (78, 8.55), n=5) + [(102, 8.55)] + C((102, 8.55), (116, 6.2), (122, 3.6), n=5)[1:], mid=90)
    l.press(f, 0.09, 0.08, paint="coat3")
    gap(l, f.ring(0.028), depth=0.12)
    gap(l, FU.line([(90, 5.6), (90, 8.6)], 0.022), depth=0.1)
    pipe(l, FU.strip([(30, 3.9), (38, 5.6), (42, 7.4), (37, 8.8), (18, 9.72)], (0.07, 0.08, 0.1, 0.17, 0.2)))
    pipe(l, FU.strip([(150, 3.9), (142, 5.6), (138, 7.4), (143, 8.8), (162, 9.72)], (0.07, 0.08, 0.1, 0.17, 0.2)))
    gap(l, FU.line(C((-30, 4.6), (-12, 6.4), (-8, 8.2), (-14, 9.4), n=6), 0.022), depth=0.1)
    gap(l, FU.line(C((212, 4.7), (194, 6.4), (190, 8.2), (196, 9.4), n=6), 0.022), depth=0.1)
    for a, t in ((74, 5.0), (106, 5.0), (26, 8.0), (154, 8.0)):
        screw(l, FU.frame(a, t, 0.24), 0.12)
    # bracket
    o = FU.poly([(38, 8.75), (62, 9.3), (118, 9.3), (142, 8.75), (150, 9.6), (120, 10.25), (60, 10.25), (30, 9.6)], 0.06)
    l = shellac(p, FU, o, -0.1, 0.5, "steel", edge=(0.12, 0.1))
    gap(l, FU.line([(75, 9.2), (75, 10.3)], 0.024), depth=0.12)
    gap(l, FU.line([(105, 9.2), (105, 10.3)], 0.024), depth=0.12)
    for a in (48, 132):
        screw(l, FU.frame(a, 9.35, 0.46), 0.12)
    return p


def fore_(T, A, r):
    out = np.exp(-(((A - 90 + 180) % 360 - 180) / 62.0) ** 2)
    return r + 0.42 * out * rise(T, 0.8, 3.4) * (1 - rise(T, 4.0, 8.2)) + 0.05


FA = Form(F.fore, 0.7, 10.4, gap=0.26, most=2.5, edit=fore_)


def elbow(side):
    """An oval lacquered cap on the outside of the elbow, on the axis it bends about."""
    p = Part("elbow", (12, -2, 13.5), (20, 5, 21.5), 0.03, {"mid_elbow_L": 1})
    fr = F.fore.frame(-0.45, 100, -0.22, 0.5)
    p.layer(drum(fr, 1.5, -0.9, 0.08), "rubber", 0.05)
    l = p.layer(dome(fr, 1.55, 1.45, 0.78) & Field(lambda *q: 0.1 - fr.local(*q)[2]), "coat", 0.025)
    q = plane(fr, 1.2)
    l.press(q.disc((0, 0), 0.86).ring(0.03), 0.14, 0.03, paint="void")
    l.press(q.disc((0, 0), 0.42), 0.12, 0.05, paint="coat3")
    screw(l, l.on(fr.point(0, 0, 3), -fr.w), 0.24)
    return p


def bracer(side):
    """Forearm: a sleeve plate with a white edge, an orange arch round a smooth drop-shaped shield, a wide pale wrist band."""
    p = Part("bracer", (10.5, -5, 6.5), (24, 6, 21), 0.035, {"forearm_L": 1})
    a = F.fore
    full = lambda f: Field(f.fn, p.lo, p.hi)
    # sleeve, closed all round; its upper edge drops towards the inside of the arm
    edge = Field(lambda x, y, z: (lambda t, f, o: 2.75 + 0.5 * o / cp.sqrt(f * f + o * o + 1e-6) * -1 + 0.25 * f / cp.sqrt(f * f + o * o + 1e-6) - t)(*a._polar(x, y, z)))
    end = Field(lambda x, y, z: a._polar(x, y, z)[0] - 8.7)
    p.layer(full(between(FA, edge.grow(-0.15) & end, -0.5, 0.0)), "rubber", 0.03)
    l = p.layer(full(between(FA, edge & end, -0.2, 0.2)), "coat", 0.025)
    l.press(Field(lambda *q: cp.abs(edge(*q)) - 0.07), 0.08, wall=0.1)
    pipe(l, Field(lambda *q: cp.abs(edge(*q) + 0.38) - 0.085))
    pipe(l, FA.strip([(246, 3.6), (262, 5.2), (268, 6.8), (258, 8.6)], (0.05, 0.09, 0.1, 0.06)))
    gap(l, FA.line([(300, 3.4), (292, 6.0), (300, 8.7)], 0.022, mid=270), depth=0.1)
    gap(l, FA.line([(214, 3.4), (222, 6.0), (214, 8.7)], 0.022, mid=230), depth=0.1)
    # orange arch
    half_ = [(-92, 7.4), (-88, 5.6), (-78, 4.0), (-60, 2.5), (-36, 1.45), (-14, 0.95), (0, 0.85)]
    inner = [(0, 1.95), (-15, 2.08), (-32, 2.6), (-48, 3.55), (-60, 4.75), (-68, 6.1), (-74, 7.4)]
    o = FA.poly([(90 + x, t) for x, t in C(*half_, n=5) + [(-x, t) for x, t in C(*half_, n=5)[::-1]] + [(-x, t) for x, t in C(*inner, n=5)[::-1]] + C(*inner, n=5)], 0.03, mid=90)
    l = shellac(p, FA, o, -0.12, 0.5, "accent", edge=(0.13, 0.11), bevel=0.025, pad=None)
    p.layer(between(FA, FA.poly([(90 + x, t) for x, t in C(*half_, n=5) + [(-x, t) for x, t in C(*half_, n=5)[::-1]]], 0.0, mid=90).grow(-0.14), -0.5, 0.08), "rubber", 0.03)
    q = FA.at(90, 1.45, 3)
    p.bolt(l, q, 0.3, along=a.axis(1.45) - q)
    for x in (44, 136):
        screw(l, FA.frame(x, 2.65, 0.46), 0.12)
    # shield
    drop = [(-66, 8.75), (-68, 7.4), (-62, 6.1), (-54, 4.75), (-42, 3.6), (-26, 2.72), (-12, 2.25), (0, 2.14)]
    k = C(*drop, n=5)
    o = FA.poly([(90 + x, t) for x, t in k + [(-x, t) for x, t in k[::-1]]], 0.04, mid=90)
    l = shellac(p, FA, o, -0.16, [(2, 0.6), (4, 0.62), (7, 0.5), (9, 0.42)], "mark", edge=(0.14, 0.12), bevel=0.025, pad=None)
    pipe(l, FA.strip([(134, 4.0), (128, 5.0), (110, 6.1), (98, 7.2), (98, 8.75)], (0.03, 0.1, 0.12, 0.11, 0.1)))
    gap(l, FA.line(C((72, 2.5), (54, 4.4), (56, 6.6), (62, 8.7), n=6), 0.022, mid=90), depth=0.12)
    q = FA.at(90, 3.05, 3)
    f = l.on(q, a.axis(3.05) - q)
    l.press(plane(f, 0.8).disc((0, 0), 0.4), 0.1, 0.07, paint="metal")
    p.bolt(l, f.point(0, 0, 3), 0.25, along=-f.w)
    # wrist band
    ring_ = lambda t0, t1: Field(lambda x, y, z: (lambda t: cp.maximum(t0 - t, t - t1))(a._polar(x, y, z)[0]))
    p.layer(full(between(FA, ring_(8.6, 9.95), -0.5, 0.05)), "rubber", 0.03)
    l = p.layer(full(between(FA, ring_(8.62, 9.8), -0.2, 0.5)), "steel", 0.03)
    l.press(ring_(8.62, 9.8).ring(0.06), 0.09, wall=0.12)
    l.press(ring_(8.92, 9.5).ring(0.02), 0.06, 0.03)
    for x in (90, 0, 180, 270):
        screw(l, FA.frame(x, 9.21, 0.46), 0.17)
    for x in (45, 135, 225, 315):
        gap(l, FA.line([(x, 8.5), (x, 9.9)], 0.024), depth=0.12)
    return p


# ---- hips and legs -------------------------------------------------------------------------------------------

def hips(T, A, r):
    a = np.abs(A)
    return r + 0.2 * np.exp(-((a / 16) ** 2)) - 0.6 * np.exp(-(((180 - a) / 17) ** 2)) * rise(T, 16.5, 20)


HIPS = Form(F.torso, 13, 25.4, gap=0.28, nt=6, na=3, edit=hips)


def belt(side):
    """A lacquered girdle that dips to a long plain keel plate in front and to a tail block behind, shut by four buckles."""
    p = Part("belt", (-8.4, -7, 4.2), (8.4, 7.4, 17.6), 0.04, {"spine1": 1})
    T = F.torso
    z = lambda *q: HIPS.az(*q)
    notch, tail = HIPS.xz((0.92, 12.25), (0.98, 13.05), (1.42, 13.6)), HIPS.xz((1.42, 14.15), (0.98, 13.7), (0.92, 12.95), back=True)
    up_ = z((-10, 12.25)) + notch + C(notch[-1], *z((29, 14.35), (42, 15.45), (62, 16.35), (90, 16.55), (118, 16.3), (140, 15.45), (153, 14.75)), tail[0], n=5)[1:] + tail[1:] + z((194, 12.95), (194, 6.9))
    low_ = C(*z((180, 6.6), (174, 7.0), (169, 8.4), (163, 10.2), (153, 12.1), (141, 13.5), (118, 14.35), (90, 14.55), (66, 14.25), (49, 13.1), (38, 11.4), (27, 9.4), (17.5, 7.4), (9.5, 5.9), (0, 5.15), (-9.5, 5.9)), n=5)
    o = HIPS.poly(up_ + low_, 0.05, mid=90)
    l = shellac(p, HIPS, o, -0.2, [(13, 0.36), (17.5, 0.36), (20, 0.47), (25.4, 0.47)], "coat", edge=(0.15, 0.12), sym=True, bevel=0.025)
    # a white line round the notch, before and behind
    for q in (z((0, 12.05)) + HIPS.xz((1.1, 12.05), (1.17, 12.95), (1.62, 13.5), (2.5, 14.1)), z((180, 12.75)) + HIPS.xz((1.1, 12.75), (1.17, 13.6), (1.62, 14.05), (2.4, 14.55), back=True)):
        pipe(l, HIPS.line(q, 0.06), True, lift=0.03)
    gap(l, HIPS.line(C(*z((0, 11.4), (14, 11.6), (28, 12.7), (40, 14.2), (47, 15.95)), n=6), 0.024), True, 0.13)
    gap(l, HIPS.line(C(*z((180, 12.3), (168, 12.35), (154, 13.3), (142, 15.4)), n=6), 0.024), True, 0.13)
    gap(l, HIPS.line(z((84, 16.6), (84, 14.5)), 0.022), True, 0.12)
    for s in (1, -1):
        for a, h, turn in ((44, 14.55, -24), (134, 14.75, 24)):
            t = HIPS.az((a, h))[0][1]
            g = HIPS.frame(a * s, t, 0.3)
            catch(p, Frame(g.o, g.w, (0, 0, 1)), 0.74, 0.7, 0.36, turn=turn * s)
        for a, h in ((72, 15.4), (100, 15.4), (23, 12.85)):
            t = HIPS.az((a, h))[0][1]
            screw(l, HIPS.frame(a * s, t, 0.3), 0.14)
    # panel lines that run down the keel, before and behind
    gap(l, HIPS.line(C(*z((14, 12.0), (12.5, 10.0), (8, 7.8), (0, 6.3)), n=6), 0.022), True, 0.11)
    gap(l, HIPS.line(C(*z((168, 12.2), (170, 10.2), (174, 8.6), (180, 7.7)), n=6), 0.022), True, 0.11)
    # brackets on the hip bones, over the upper ends of the sashes
    o = HIPS.poly(z((66, 14.9), (95, 14.9), (95, 13.3), (91.5, 12.15), (88, 11.8), (74, 11.8), (70.5, 12.15), (66, 13.3)), 0.05)
    k = shellac(p, HIPS, o, -0.1, [(q[1], h) for q, h in zip(z((0, 14.75), (0, 14.2), (0, 13.7), (0, 11.7)), (0.2, 0.24, 0.6, 0.78))], "coat3", edge=(0.13, 0.11), sym=True)
    gap(k, HIPS.line(z((66, 13.35), (95, 13.35)), 0.024), True, 0.13)
    for s in (1, -1):
        q = HIPS.at(*z((81 * s, 12.5))[0], 3)
        p.bolt(k, q, 0.27, along=T.axis(z((81, 12.5))[0][1]) - q)
    # tail block
    t = HIPS.az((180, 11.35))[0][1]
    g = HIPS.frame(180, t, 0.3)
    c = [(-1.0, 0.95), (1.0, 0.95), (0.72, -0.75), (0.45, -1.0), (-0.45, -1.0), (-0.72, -0.75)]
    k = p.layer(slab(Frame(g.o, g.w, (0, 0, 1)), c, -0.4, 0.26), "coat3", 0.035)
    k.press(plane(Frame(g.o, g.w, (0, 0, 1)), 1.2).poly(c).ring(0.08), 0.09, 0.12)
    slots(k, k.on(g.point(0, 0, 3), -g.w), 3, 0.36, 0.055, 0.3)
    return p


def waistband(side):
    """Soft bellows between the girdle and the waist: they fill the girdle's upper edge and die away on the cloth."""
    p = Part("belt_band", (-7.4, -6.6, 13.4), (7.4, 7.2, 18.4), 0.04, {"spine1": 0.5, "spine2": 0.5})
    f = Form(F.torso, 11.6, 16.6, gap=0.06, nt=4, na=5)
    where = Field(lambda x, y, z: (lambda t: cp.maximum(12.35 - t, t - 15.7))(F.torso._polar(x, y, z)[0]), p.lo, p.hi)
    l = p.layer(between(f, where, -0.5, [(12.35, -0.5), (12.8, -0.1), (13.3, 0.18), (14.0, 0.34), (16, 0.36)]), "rubber", 0.16)
    for t in np.arange(12.72, 15.4, 0.42):
        l.press(Field(lambda *q, t=t: cp.abs(F.torso._polar(*q)[0] - t) - 0.06), 0.16, 0.16)
    return p


HIP = Form(F.thigh, -4.2, 4.5, gap=0.3, nt=3, most=5.4)


def hanger(side):
    """Orange sash over the hip joint, before and behind, with a ribbed pad on the outside. It hangs in the girdle's bracket;
    its lower end follows the leg halfway."""
    p = Part("hanger", (1.6, -6.6, 5.6), (10.2, 7.4, 14.2), 0.035, ["run", (4, 0, 12.0), (0, 0, -1), 0.0, 4.2, {"spine1": 1}, {"mid_hip_L": 1}])
    z = lambda *q: HIP.az(*q)
    # pad
    o = HIP.poly(z((62, 11.2), (118, 11.2), (124, 9.2), (113, 7.1), (74, 6.9), (58, 8.9)), 0.25)
    l = shellac(p, HIP, o, -0.25, 0.26, "coat3", edge=(0.16, 0.12))
    for k in np.arange(7.7, 10.9, 0.55):
        l.press(HIP.line(z((72, k), (92, k + 0.12), (112, k)), 0.06), 0.16, 0.1)
    # an angular band before and behind the joint: from the hip bone in towards the groin, then a tail down the thigh
    turn = lambda q: [(180 - a, t) for a, t in q]
    outer = z((78, 11.85), (74, 11.55), (48, 10.65), (32, 9.5), (27, 8.4), (30, 7.5), (33, 6.75))
    inner = z((15, 6.55), (12.5, 7.3), (8, 8.7), (22, 10.8), (46, 12.2), (72, 13.0), (78, 12.75))
    for m, low, sink in ((lambda q: q, [(-4, -0.2), (0.9, -0.2), (2.0, -0.55)], [(-4, 0.16), (-3.2, 0.2), (-2.5, 0.4), (0.9, 0.4), (2.4, -0.08), (4, -0.08)]), (turn, [(-4, -0.2), (0.9, -0.2), (2.0, -0.6), (2.8, -1.25)], [(-4, 0.16), (-3.2, 0.2), (-2.5, 0.4), (0.9, 0.4), (2.0, -0.1), (2.8, -0.8), (4, -0.8)])):
        o = HIP.poly(m(outer + inner), 0.05)
        l = shellac(p, HIP, o, low, sink, "accent", edge=(0.12, 0.1))
        gap(l, HIP.line(m(z((56, 9.6), (56, 13.2))), 0.024), depth=0.13)
        gap(l, HIP.line(m(z((4, 8.35), (32, 8.1))), 0.022), depth=0.12)
        for q in m(z((19.5, 9.15))):
            w = HIP.at(q[0], q[1], 3)
            p.bolt(l, w, 0.21, along=F.thigh.axis(q[1]) - w)
        for q in m(z((67, 12.15))):
            screw(l, HIP.frame(q[0], q[1], 0.36), 0.14)
    return p


FT = Form(F.thigh, 0.6, 15.8, gap=0.27, nt=5, most=4.5)


def thigh(side):
    """One long shell round the front and the outside, white lines that follow the muscle, an orange flash, a dark arch over the knee."""
    p = Part("thigh", (0.2, -6.5, -8.5), (11, 7, 9.8), 0.045, {"upperleg_L": 1})
    t = F.thigh
    up_ = C((-34, 5.0), (-16, 3.6), (8, 2.45), (34, 1.45), (66, 0.85), (90, 0.75), (116, 0.95), (148, 1.75), (172, 3.2), (186, 5.2), n=5)
    back_ = C((190, 7.0), (200, 8.6), (216, 10.0), n=4) + C((216, 11.6), (200, 12.0), (182, 11.4), (164, 11.7), (146, 12.8), (128, 13.9), n=4)
    low_ = C((96, 14.3), (64, 14.2), (40, 13.4), (18, 12.6), (0, 12.4), (-20, 12.6), (-42, 13.4), (-64, 14.1), n=5) + C((-78, 12.6), (-80, 10.6), (-70, 8.8), (-52, 6.8), n=5)
    o = FT.poly(up_ + back_ + low_, 0.05, mid=70)
    l = shellac(p, FT, o, -0.2, 0.36, "mark", edge=(0.16, 0.13), bevel=0.025)
    pipe(l, FT.strip([(2, 3.05), (20, 4.8), (31, 6.8), (33, 9.0), (28, 11.2)], (0.13, 0.14, 0.14, 0.12, 0.1)))
    pipe(l, FT.strip([(176, 3.9), (160, 5.4), (148, 7.4), (147, 9.4), (153, 11.4)], (0.13, 0.14, 0.13, 0.12, 0.1)))
    gap(l, FT.line(C((-40, 5.6), (-22, 7.4), (-16, 9.6), (-24, 12.6), n=6), 0.024, mid=70), depth=0.13)
    gap(l, FT.line(C((62, 1.9), (56, 4.4), (62, 6.6), (84, 8.0), n=6), 0.022, mid=70), depth=0.12)
    gap(l, FT.line(C((112, 1.8), (124, 4.4), (124, 6.4), (112, 7.6), n=6), 0.022, mid=70), depth=0.12)
    gap(l, FT.line(C((160, 11.6), (176, 9.6), (196, 8.4), n=6), 0.022, mid=70), depth=0.12)
    for a, s_ in ((48, 4.0), (134, 4.0), (-52, 8.2), (12, 11.9), (-62, 12.9)):
        screw(l, FT.frame(a, s_, 0.3), 0.15)
    # flash
    o = FT.strip([(114, 6.6), (100, 8.3), (82, 10.0), (74, 11.8), (80, 13.9)], (0.1, 0.55, 0.78, 0.7, 0.6))
    l = shellac(p, FT, o, -0.1, 0.56, "accent", edge=(0.14, 0.12), pad=None)
    gap(l, FT.line([(60, 10.6), (92, 11.1)], 0.024), depth=0.13)
    q = FT.at(79, 13.2, 3)
    p.bolt(l, q, 0.25, along=t.axis(13.2) - q)
    # arch over the knee
    top_ = C((-70, 13.7), (-44, 12.9), (-20, 12.0), n=4) + C((20, 12.0), (44, 12.9), (62, 13.7), n=4)
    bot_ = C((66, 14.7), (42, 14.1), (18, 13.15), n=4) + C((-18, 13.15), (-42, 14.1), (-74, 14.7), n=4)
    o = FT.poly(top_ + bot_, 0.05, mid=0)
    l = shellac(p, FT, o, -0.16, 0.6, "coat3", edge=(0.14, 0.12), pad=0.1)
    for a in (-17, 17):
        gap(l, FT.line([(a, 11.9), (a * 0.9, 13.3)], 0.024), depth=0.13)
    for a in (-48, 48):
        screw(l, FT.frame(a, 13.45, 0.56), 0.14)
    g = FT.frame(26, 11.55, 0.32)
    catch(p, g, 0.56, 0.6, 0.3)
    g = FT.frame(154, 11.3, 0.3)
    catch(p, g, 0.56, 0.62, 0.3)
    return p


KNEE = F.at("lowerleg_L")
HINGE = (-0.3, 0.35, 0)  # the discs' line from the knee joint


def bend(q):
    """A place round the knee's axis: (sideways, degrees above straight ahead, distance)."""
    x, a, r = q
    return KNEE + HINGE + (x, -r * np.cos(np.radians(a)), r * np.sin(np.radians(a)))


def shield(limb, t, verts, faces, thick, grow=0.1):
    """A plate on a limb; t is somewhere along the limb behind it."""
    return sheet(verts, faces, thick, False, grow, limb.axis(t))


def poleyn(side):
    """Housing between cap and leg: a padded barrel about the knee's axis, ribbed in front."""
    p = Part("poleyn", (1.2, -5.5, -13), (10.4, 4.5, -3), 0.045, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above

    def size(x, a):
        a = cp.abs(a)
        k, far = cp.clip((a - 46) / 50, 0, 1), cp.clip((a - 96) / 44, 0, 1)
        return 3.02 - 0.7 * k * k * (3 - 2 * k) - 0.75 * far * far * (3 - 2 * far) - 0.24 * x * x

    lo, hi = c - (2.9, 3.9, 3.9), c + (2.9, 3.0, 3.9)
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), lo, hi) & wide(2.2), "rubber", 0.12)
    for a in range(-99, 101, 9):
        l.press(Field(lambda *q, a=a: cp.abs(turn(*q) - a) / 20 - 0.05) & wide(2.3), 0.14, 0.11)
    return p


def lame(upper):
    """Narrow plates above and under the knee cap: one rides on the thigh, one on the shin; both slide under the cap."""
    def make(side):
        p = Part("lame_upper" if upper else "lame_lower", (1, -6, -13.5), (11, 3, -3), 0.035, {"upperleg_L" if upper else "lowerleg_L": 1})
        if upper:
            v, f = twin({"a0": (0, 57, 5.05), "a": (0.95, 57, 4.95), "b": (2.2, 63, 4.3), "c": (2.25, 38, 2.85), "d": (0.95, 25, 3.36), "d0": (0, 25, 3.46)}, ["a0 a d d0", "a b c d"], lambda *q: bend(q))
        else:
            v, f = twin({"a0": (0, -28, 3.18), "a": (0.8, -28, 3.08), "b": (2.4, -40, 1.9), "c": (2.3, -76, 2.1), "d": (0.8, -66, 3.05), "d0": (0, -66, 3.15)}, ["a0 a d d0", "a b c d"], lambda *q: bend(q))
        c = shield(F.thigh if upper else F.shin, 16 if upper else 2, v, f, 0.34)
        l = plate(p, c, "coat3", (0.15, 0.1), ("a d", "a' d'"), pad=B, inset=0.13, reach=2.5, bevel=0.03)
        for n in ("", "'"):
            screw(l, l.on(c.cage.mix("c" + n, 0.55, "a" + n, 0.3, "d" + n, 0.15)), 0.12)
        return p
    return make


def knee(side):
    """Knee cap: cut like a stone from grey metal, its top facet polished; round pins at the sides. It turns half as far as the shin."""
    p = Part("knee", (1, -8, -14.5), (12, 6, -2.5), 0.035, {"mid_knee_L": 1})
    s = F.shin
    v, f = twin({"a0": (0, 42, 4.34), "a": (0.78, 42, 4.24), "b0": (0, 30, 4.3), "b": (0.94, 30, 4.18), "w": (2.12, 13, 2.75), "x": (1.72, 40, 3.4), "e": (1.6, -29, 2.85), "h": (0.72, -41, 3.52), "h0": (0, -41, 3.6), "m0": (0, -9, 4.02), "m": (0.88, -9, 3.9)},
                ["a0 a b b0", "b0 b m m0", "m0 m h h0", "a x w b", "b w m", "m w e h"], lambda *q: bend(q))
    c = shield(s, 0, v, f, 0.5)
    o = KNEE + HINGE
    q = Chart(lambda x, y, z: (x - o[0] + 0 * y, 3.4 * cp.arctan2(z - o[2], o[1] - y)))
    r_ = C((0.0, 42.5), (0.72, 42.2), (1.3, 39.5), (1.78, 32), (2.07, 21), (2.14, 9), (2.05, -5), (1.82, -18), (1.45, -30), (1.02, -38), (0.55, -41.3), (0.0, -41.6), n=6)
    r_ = [(x, 3.4 * np.radians(a)) for x, a in r_]
    r_ = q.poly(r_ + [(-x, a) for x, a in r_[-2:0:-1]])
    p.layer(liner(c.cage, B, 0.28, reach=3.5) & r_.grow(-0.12), "rubber", 0.05)
    l = p.layer(c & r_, "metal", 0.028)
    l.press(r_.ring(0.085), 0.13, wall=0.17, detail=False)
    for m in ("a b m h", "a' b' m' h'"):
        l.seam(c.cage.line(m, 0.022), 0.09)
    l.paint(c.cage.panel("a0 a b b0", -0.02, 0.6)[0], "steel")
    l.paint(c.cage.panel("a0 a' b' b0", -0.02, 0.6)[0], "steel")
    gap(l, polyseg([c.cage.mix("b'", 1.0), c.cage.mix("b0", 1.0), c.cage.mix("b", 1.0)], 0.03), depth=0.13)
    for n in ("", "'"):
        q = np.array(c.cage.mix("w" + n, 0.72, "b" + n, 0.14, "m" + n, 0.14))
        o = l.on(q)
        dial(p, Frame(o.o - o.w * 0.12, o.w), 0.5)
        screw(l, l.on(c.cage.mix("h" + n, 0.72, "m0", 0.28)), 0.13)
        screw(l, l.on(c.cage.mix("a" + n, 0.62, "b0", 0.38)), 0.09, "coat3")
    for k in (1, -1):
        dial(p, Frame(KNEE + HINGE + (k * 2.42, 0.15, 0.1), (k, 0, 0)), 0.95)
    return p


def dial(p, g, r, mat="metal"):
    """A plain round joint cap: a dark ring, a bevelled bezel, a stepped centre."""
    p.layer(drum(g, r, -0.9 * min(r, 1), 0.3 * min(r, 1), taper=0.08), "rubber", 0.03)
    a = p.layer(drum(g, r * 0.86, -0.6 * min(r, 1), 0.5 * min(r, 1), taper=0.14), mat, 0.03)
    a.cut(drum(g, r * 0.66, 0.3 * min(r, 1), 2), detail=False)
    b = p.layer(drum(g, r * 0.6, -0.4 * min(r, 1), 0.46 * min(r, 1), taper=0.1), "steel", 0.03)
    b.press(plane(g, 1).disc((0, 0), r * 0.38).ring(0.03), 0.08)
    b.press(plane(g, 1).disc((0, 0), r * 0.16), 0.1, paint="void")
    return a


FS = Form(F.shin, 1.2, 14.2, gap=0.27, nt=5, most=3.1)


def greave(side):
    """Shin: a lacquered shell with a deep notch under the knee, white lines that meet in it, an orange sweep that winds from
    the knee round to the heel."""
    p = Part("greave", (2.4, -4.6, -22.6), (12.4, 7.6, -8.2), 0.04, {"lowerleg_L": 1})
    s = F.shin
    # ribbed gusset in the notch
    f = rows(s, [1.7, 5.2], np.arange(-70, 71, 14), 0.2, 0.3, 0.5)
    l = p.layer(f, "rubber", 0.05)
    for t in np.arange(1.9, 5.2, 0.36):
        l.press(Field(lambda *q, t=t: cp.abs(s._polar(*q)[0] - t) - 0.05), 0.12, 0.14)
    up_ = C((-112, 2.0), (-90, 1.7), (-66, 1.75), n=4) + C((-66, 1.75), (-36, 2.6), (-6, 4.1), n=4)[1:] + C((6, 4.1), (36, 2.6), (64, 1.7), n=4) + C((60, 2.4), (38, 3.8), (25, 5.6), (22, 7.6), (32, 9.3), (56, 10.7), (86, 12.0), (103, 13.2), n=5)
    low_ = C((106, 13.7), (70, 13.5), (36, 12.9), (0, 12.5), (-36, 12.9), (-70, 13.4), (-106, 13.6), n=4)
    o = FS.poly(up_ + low_, 0.05, mid=0)
    l = shellac(p, FS, o, -0.2, 0.34, "coat", edge=(0.15, 0.12), bevel=0.025)
    pipe(l, FS.strip([(-64, 2.12), (-34, 3.0), (-3, 4.62)], (0.12, 0.13, 0.12), n=6))
    pipe(l, FS.strip([(-3, 4.62), (3, 6.6), (3, 8.8), (-6, 10.8), (-16, 12.6)], (0.12, 0.11, 0.1, 0.09, 0.05)))
    gap(l, FS.line(C((-88, 1.9), (-58, 4.2), (-40, 7.0), (-46, 10.0), (-60, 13.3), n=6), 0.024, mid=0), depth=0.13)
    gap(l, FS.line(C((-20, 12.6), (-14, 11.4), (12, 10.6), (30, 11.4), (44, 13.0), n=6), 0.022, mid=0), depth=0.12)
    for a, t in ((-52, 2.95), (-78, 12.7), (62, 12.6), (-28, 9.4)):
        screw(l, FS.frame(a, t, 0.3), 0.14)
    # sweep
    o = FS.strip([(74, 1.95), (50, 2.95), (27, 4.6), (19, 6.8), (24, 8.8), (52, 10.4), (84, 11.8), (104, 13.4)], (0.72, 0.74, 0.78, 0.7, 0.56, 0.42, 0.4, 0.36))
    l = shellac(p, FS, o, -0.12, 0.54, "accent", edge=(0.13, 0.11), bevel=0.025, pad=None)
    gap(l, FS.line([(8, 7.6), (38, 8.3)], 0.024), depth=0.13)
    gap(l, FS.line([(62, 9.6), (56, 11.6)], 0.022), depth=0.12)
    q = FS.at(98, 12.95, 3)
    p.bolt(l, q, 0.2, along=s.axis(12.95) - q)
    screw(l, FS.frame(62, 2.45, 0.5), 0.14)
    return p


def calf(side):
    """Calf: a smooth egg of a plate either side of an orange shield, a buckle under it, and an open ribbed slot down to the heel."""
    p = Part("calf", (2.4, -2, -22.6), (12.4, 8.6, -8.4), 0.04, {"lowerleg_L": 1})
    s = F.shin
    both = lambda q: q + [(360 - a, t) for a, t in q[::-1]]
    ring = lambda top, low: both(top) + both(low)[::-1]  # each from the outside to the middle
    # open slot, ribbed
    o = FS.poly(both(C((112, 13.2), (118, 11.8), (124, 10.2), (134, 8.6), (148, 7.2), (166, 6.2), n=4)), 0.05)
    l = p.layer(between(FS, o, -0.45, 0.04), "rubber", 0.05)
    for t in np.arange(6.4, 13.2, 0.34):
        l.press(Field(lambda *q, t=t: (lambda t_, f, o_: cp.abs(t_ - t + 0.22 * f / cp.sqrt(f * f + o_ * o_ + 1e-6)) - 0.05)(*s._polar(*q))), 0.14, 0.13)
    # brow behind the knee: a dark plate under the shells, a white line along the notch it fills
    o = FS.poly(ring(C((106, 1.35), (130, 1.55), (155, 2.0), (178, 2.25), n=5), [(112, 3.3), (150, 4.5), (178, 5.0)]), 0.05)
    l = shellac(p, FS, o, -0.2, 0.3, "coat3", edge=(0.14, 0.11), bevel=0.025)
    notch = [(108, 2.2), (126, 2.62), (146, 3.3), (164, 3.92), (180, 4.12)]
    pipe(l, FS.strip(both(notch)[:5] + both(notch)[6:], (0.09,) * 9, n=6))
    for a in (124, 236):
        screw(l, FS.frame(a, 1.98, 0.26), 0.13)
    gap(l, FS.line([(168, 2.0), (170, 3.7)], 0.022), depth=0.1)
    gap(l, FS.line([(192, 2.0), (190, 3.7)], 0.022), depth=0.1)
    # shells: outside one great egg whose front edge lies under the orange sweep; inside its twin, cut short at the shin plate
    for k in (1, -1):
        m = lambda *q: [(180 + k * (a - 180), t) for a, t in q]
        head_ = C((110, 2.4), (127, 2.85), (147, 3.55), (168, 4.3), n=5)
        tail_ = C((168, 6.0), (160, 6.75), (150, 7.7), (141, 8.9), (134.5, 10.3), (130.5, 11.7), (128, 12.9), n=6)
        fore__ = C((103, 12.9), (84, 11.6), (56, 10.4), (34, 9.0), (24, 7.4), (26, 5.6), (38, 3.8), (60, 2.45), (84, 1.75), n=6) if k > 0 else [(106, 12.9), (98, 11.6), (100, 9), (102, 5), (106, 2.4)]
        o = FS.poly(m(*head_, *tail_, *fore__), 0.05)
        l = shellac(p, FS, o, -0.2, 0.46, "mark", edge=(0.15, 0.12), bevel=0.025)
        pipe(l, FS.strip(m((163, 6.1), (154.5, 6.95), (144.5, 8.05), (137, 9.3), (131, 10.8), (127, 12.4)), (0.05, 0.1, 0.12, 0.12, 0.1, 0.05)))
        gap(l, FS.line(m(*C((60, 8.4), (90, 7.9), (120, 6.8), (149, 6.0), n=6)), 0.022, mid=180 - 90 * k), depth=0.11)
        for a, t in ((116, 3.35), (143, 6.75)) + (((70, 3.1),) if k > 0 else ()):
            screw(l, FS.frame(180 + k * (a - 180), t, 0.42), 0.14)
    # shield: an orange wedge whose upper corners run out along the notch
    o = FS.poly(ring(C((121, 2.92), (134, 3.25), (150, 3.8), (166, 4.3), (179, 4.45), n=4), C((122, 3.2), (139, 4.15), (153, 5.3), (161, 6.4), (165, 7.2), n=4)), 0.03)
    l = shellac(p, FS, o, 0.0, 0.66, "accent", edge=(0.13, 0.12), bevel=0.025, pad=None)
    for a in (160, 200):
        screw(l, FS.frame(a, 5.05, 0.62), 0.13)
    gap(l, FS.line([(180, 4.3), (180, 5.6)], 0.022), depth=0.12)
    catch(p, FS.frame(180, 7.35, 0.5), 0.6, 0.64, 0.32)
    # tab over the heel tendon, badge on the outside
    o = FS.poly([(158, 12.0), (202, 12.0), (204, 13.7), (156, 13.7)], 0.06)
    l = shellac(p, FS, o, -0.1, 0.36, "coat", edge=(0.12, 0.1))
    gap(l, FS.line([(170, 12), (170, 13.7)], 0.022), depth=0.12)
    gap(l, FS.line([(190, 12), (190, 13.7)], 0.022), depth=0.12)
    g = FS.frame(103, 2.7, 0.42, turn=18)
    l = p.layer(box(g, 0.56, 0.56, 0.3, 0.06), "steel", 0.03)
    q = plane(g, 1)
    l.press(q.rect((0, 0), 0.4, 0.4, 0.05).ring(0.025), 0.08, paint="void")
    l.press(q.line([(-0.16, -0.18), (0, 0.18), (0.16, -0.18)], 0.05), 0.12, 0.03, paint="void")
    return p


def ankle(side):
    """Bright chevron collar over the instep and behind the heel, held by big hexagonal hinge discs."""
    p = Part("ankle", (4, -4, -26), (13.5, 8, -17), 0.04, {"lowerleg_L": 1})
    s = F.shin
    front_ = lambda x, t, g: s.on(t, x, g, 0.8)
    rear_ = lambda x, t, g: s.on(t, 180 + x, g, 0.8)
    band(p, s, 14.0, 0.8, 0.2, 0.3, "rubber", angles=np.arange(78, 283, 12))
    for place, pts in ((front_, {"t0": (0, 12.7, 1.0), "t": (26, 12.7, 0.95), "s1": (72, 13.75, 0.72), "s2": (76, 14.75, 0.72), "b": (30, 13.85, 1.32), "b0": (0, 13.8, 1.38)}),
                       (rear_, {"t0": (0, 13.3, 1.0), "t": (32, 13.3, 1.0), "s1": (76, 13.85, 0.8), "s2": (76, 14.75, 0.8), "b": (32, 14.35, 1.05), "b0": (0, 14.35, 1.05)})):
        v, f = twin(pts, ["t0 t b b0", "t s1 s2 b"], place)
        c = shield(s, 13.6, v, f, 0.46)
        l = plate(p, c, "steel" if place is front_ else "metal", (0.15, 0.12), ("t b", "t' b'"), pad=B, inset=0.18, bevel=0.028)
        for n in ("", "'"):
            screw(l, l.on(c.cage.mix("t" + n, 0.42, "b" + n, 0.38, "t0", 0.2)), 0.13)
            gap(l, polyseg([c.cage.mix("t" + n, 0.45, "s1" + n, 0.55), c.cage.mix("b" + n, 0.45, "s2" + n, 0.55)], 0.024), depth=0.12)
    for x in (92, 268):
        g = s.frame(14.35, x, 0.85, 0.8)
        l = p.layer(drum(g, 1.26, -0.9, 0.36, sides=6, turn=0), "metal", 0.035)
        l.press(~drum(g, 1.06, -2, 3, sides=6, turn=0), 0.1, 0.16)
        k = p.layer(drum(g, 0.78, -0.3, 0.56, taper=0.12), "steel", 0.03)
        q = plane(g, 1)
        k.press(q.disc((0, 0), 0.52).ring(0.045), 0.14, 0.04, paint="void")
        k.press(q.disc((0, 0), 0.2), 0.14, 0.04, paint="void")
        for j in range(6):
            y = np.radians(60 * j + 30)
            l.press(q.disc((0.92 * np.cos(y), 0.92 * np.sin(y)), 0.07), 0.12, 0.03, paint="void")
    return p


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


# the boot without its sole, seen from the side (ahead, up) and from above (inwards, ahead)
SIDE = [(-2.3, 0.3), (-2.5, 1.2), (-2.56, 2.4), (-2.5, 3.6), (-2.3, 4.7), (-2.05, 6.0), (-1.95, 8.0), (3.1, 8.0), (3.1, 6.4), (3.35, 5.25), (4.1, 4.35), (5.0, 3.6), (6.0, 3.02), (7.0, 2.62), (7.8, 2.2), (8.4, 1.6), (8.6, 1.1), (8.45, 0.3)]
SIDE = np.vstack([curve(SIDE[:7], 6), curve(SIDE[7:], 6)])
PLAN = loop([(0.05, -2.52), (0.95, -2.3), (1.5, -1.55), (1.62, -0.3), (1.66, 1.2), (1.8, 2.8), (2.08, 4.4), (2.22, 5.8), (2.02, 7.1), (1.4, 8.05), (0.35, 8.55), (-0.75, 8.35), (-1.65, 7.4), (-2.1, 5.9), (-2.08, 4.4), (-1.85, 2.8), (-1.68, 1.2), (-1.6, -0.3), (-1.45, -1.55), (-0.9, -2.3)])


def last(grow=0.0, round_=1.35):
    """The boot's outer shape: its side view crossed with its plan, the corner between them rounded, narrower upwards."""
    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = SHOE.local(x, y, z)
        k = 1 + 0.065 * cp.clip(u - 1.6, 0, 3.6)
        a = SCULPT._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = SCULPT._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        return cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r - grow

    return Field(fn)


def shoe(v, w, u):
    return SHOE.point(v, u, w)


TOP = [(3.3, 5.6), (2.3, 4.85), (1.2, 4.0), (0.3, 3.62), (-0.5, 3.72), (-1.2, 4.3), (-1.6, 4.9), (-4, 4.9)]  # upper edge, front to back


def boot(front_half):
    """Boot: a lacquered toe with an orange flash, stepped tongue plates, a tan rail that climbs to a grey heel cup, a dark lugged sole.

    It is made in two halves that meet at the ball of the foot, one for the foot bone and one for the toes; the toe half
    slides inside the foot half."""
    def make(side):
        p = Part("toe" if front_half else "boot", (3.5, -8.8, -28.2), (15.5, 7.5, -21.2 if not front_half else -23), 0.04, {("toe_L" if front_half else "foot_L"): 1})
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        rim = pl.poly(PLAN)
        cut = ahead(4.55) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0
        # sole: a dark core, lugs round its edge, the tan rail over them
        core = [(-2.6, 0.12), (-2.2, 0.0), (1.4, 0.0), (1.9, 0.34), (2.7, 0.34), (3.1, 0.0), (6.3, 0.0), (7.6, 0.14), (8.7, 0.55), (8.8, 1.1), (-2.6, 1.3)]
        l = p.layer(rim.grow(0.08 + thin) & sv.poly(core) & cut, "rubber", 0.04)
        for w in np.arange(-2.1, 8.4, 0.62):
            l.press(sv.rect((w, 0), 0.1, 0.22, 0.03), 0.3, 0.06)
        lugs = [(5.15, 5.95), (6.2, 7.0), (7.25, 7.95)] if front_half else [(-1.75, -1.0), (-0.75, 0.0), (0.25, 1.0), (3.1, 3.85), (4.1, 4.85)]
        for a, b in lugs:
            rise_ = 0.0 if b < 7 else 0.12
            c = [(a, rise_), (a + 0.04, 0.72), (b - 0.04, 0.72), (b, rise_)]
            k = p.layer((rim.grow(0.34) & sv.poly(c)) - rim.grow(-0.5), "rubber", 0.045)
            k.press(~sv.poly(c).grow(-0.08), 0.08, 0.1)
        ends = (rim.grow(0.36) & fv.poly([(-1.5, 0.05), (-1.3, 0.9), (1.4, 0.9), (1.6, 0.05)]) & (ahead(7.9) if front_half else behind(-1.9))) - rim.grow(-0.5)
        k = p.layer(ends, "rubber", 0.045)
        for v in (-0.5, 0.6):
            k.press(fv.rect((v, 0.15), 0.13, 0.4, 0.04), 0.24, 0.05, paint="void")
        rail = [(-4, 1.36), (0.2, 1.36), (0.1, 2.35), (1.85, 2.42), (2.75, 1.78), (3.6, 1.46), (4.9, 1.32), (7.0, 1.24), (10, 1.3)]
        low = [(10, 0.8), (7.4, 0.62), (3.6, 0.62), (3.0, 0.74), (2.4, 1.0), (1.6, 1.06), (1.0, 0.72), (-4, 0.66)]
        l = p.layer(((rim.grow(0.24 + thin) | (last(0.2) & sv.poly([(0, 1.3), (0, 2.5), (3.4, 2.5), (3.4, 1.3)]))) & sv.poly(rail + low) & cut) - rim.grow(-0.7), "coat2", 0.045)
        l.press(~sv.poly(rail + low).grow(-0.09), 0.08, 0.1)
        if front_half:
            l.press(sv.line([(5.0, 0.98), (7.0, 0.92), (10, 1.04)], 0.03), 0.08, paint="void")
        else:
            l.press(sv.line([(0.45, 1.7), (1.7, 1.74), (2.6, 1.32), (3.6, 1.1), (5.2, 1.0)], 0.03), 0.08, paint="void")
            for w, u in ((0.75, 2.05), (3.35, 0.86)):
                l.press(sv.disc((w, u), 0.09), 0.12, 0.04, paint="void")
        # soft upper
        edge = sv.poly([(-4, 0.9), (10, 0.7), (10, 9), (3.3, 9)] + TOP)
        l = p.layer(last(thin) & edge & cut & rim.grow(0.1 + thin if front_half else 0.3), "leather", 0.05)
        if not front_half:
            for k in np.arange(0.0, 2.6, 0.34):  # creases of the sock round the ankle
                l.press(sv.line([(-1.4, 4.3 - k), (0.4, 3.35 - k), (2.0, 4.3 - k), (3.4, 5.2 - k)], 0.05), 0.1, 0.12)
            # a bellows sock inside the rim, each ring higher and narrower than the one before: it shuts the boot when the foot bends
            for k in range(5):
                up_ = [(3.0 - 0.14 * k, 5.35), (2.3, 4.85), (1.2, 4.05), (0.3, 3.7), (-0.5, 3.8), (-1.2, 4.35), (-1.6, 4.95), (-4, 5.0)]
                f = last(-0.14 - 0.15 * k) & sv.poly([(-4, 1.5), (3.0 - 0.14 * k, 1.5)] + [(w, u + 0.12 + 0.21 * k) for w, u in up_])
                p.layer(f, "rubber", 0.075)
        if front_half:
            cap = [(4.5, 1.1), (4.5, 6), (12, 6), (12, 1.1)]
            c = p.layer(last(0.2, 1.1) & sv.poly(cap) & rim.grow(0.2) & ahead(5.02), "coat", 0.03)
            c.press(~sv.poly([(5.02, 1.1), (5.02, 6), (12, 6), (12, 1.1)]).grow(-0.08), 0.09, 0.1)
            flash = pl.poly([(-1.55, 5.2), (1.62, 5.2), (1.5, 6.7), (0.95, 7.55), (0.05, 7.7), (-0.8, 7.5), (-1.42, 6.6)]) & Field(lambda *q: 1.9 - SHOE.local(*q)[1])
            c.paint(flash, "void")
            c.press(flash.grow(-0.045), -0.08, 0.03, paint="accent")
            c.press(sv.line([(4.9, 1.75), (6.6, 1.72), (8.8, 1.62)], 0.024), 0.12, 0.04, paint="void")
            for s in (-0.95, 1.05):
                screw(c, c.on(shoe(s, 5.6, 6), shoe(0, 0, 0) - shoe(0, 0, 1)), 0.12)
            return p
        # vamp behind the toe
        f = sv.poly([(5.02, 1.2), (3.55, 1.5), (2.75, 1.85), (2.9, 2.6), (3.35, 3.5), (3.6, 5), (5.02, 5)])
        c = p.layer(last(0.26, 1.1) & f & behind(FLEX) & rim.grow(0.24), "coat", 0.03)
        c.press(~f.grow(-0.09), 0.1, 0.1)
        gap(c, sv.line([(4.1, 1.3), (4.0, 2.2), (4.25, 3.1), (4.3, 4.5)], 0.024), depth=0.13)
        # heel cup with a tab behind
        f = sv.poly([(-4, 1.25), (0.35, 1.3), (0.1, 2.3), (-0.5, 3.2), (-1.12, 4.05), (-1.5, 4.8), (-1.75, 5.35), (-4, 5.35)])
        c = p.layer(last(0.27) & f, "metal", 0.035)
        c.press(~f.grow(-0.09), 0.09, 0.12)
        gap(c, sv.line([(-0.6, 1.3), (-0.85, 2.3), (-1.5, 3.4), (-4, 3.5)], 0.024), depth=0.13)
        tab = fv.poly([(-0.42, 4.9), (0.52, 4.9), (0.68, 4.66), (0.62, 3.1), (0.36, 2.8), (-0.26, 2.8), (-0.52, 3.1), (-0.58, 4.66)]) & behind(-1.3)
        c.paint(tab.grow(0.04), "void")
        c.press(tab, -0.11, 0.03, paint="accent")
        c.press(fv.rect((0.05, 4.4), 0.26, 0.07, 0.05) & behind(-1.3), 0.14, 0.04, paint="void")
        # tongue: three stepped plates, each over the top of the one before
        for a, b, w, h in (((5.35, 3.72), (4.35, 4.5), 1.08, 0.3), ((4.55, 4.55), (3.75, 5.4), 1.0, 0.36), ((3.95, 5.35), (3.45, 6.2), 0.9, 0.42)):
            v, f = twin({"a0": (0, *a), "b0": (0, *b), "a": (w * 0.86, a[0] - 0.05, a[1] - 0.04), "b": (w * 0.8, b[0] - 0.05, b[1] - 0.04), "c": (w * 1.62, a[0] - 0.7, a[1] - 0.95), "d": (w * 1.62, b[0] - 0.75, b[1] - 0.95)}, ["a0 a b b0", "a c d b"], lambda q, i, j: shoe(q + 0.05, i, j))
            cage = sheet(v, f, 0.34, False, 0.06, SHOE.point(0.05, 2.0, 3.0))
            p.layer(sheet(v, f, 1.2, False, 0.0, SHOE.point(0.05, 2.0, 3.0)) - cage.cage.rim(0.16) - cage.grow(0.03), "rubber", 0.03)
            c = plate(p, cage, "coat" if h < 0.4 else "coat3", (0.14, 0.11), ("a b", "a' b'"), bevel=0.028)
        # strap over the instep: pale, with a square badge outside and an orange end
        for s in (1, -1):
            o = shoe(0.05 + s * 1.62, 2.55, 3.5)
            n = shoe(s * 0.93, 0.12, 0.34) - shoe(0, 0, 0)
            g = Frame(o, n, SHOE.u * 0.86 + SHOE.w * 0.5)
            p.layer(box(Frame(g.point(0, -0.55, -0.02), g.w, g.u), 0.3, 1.0, 0.2, 0.05), "accent" if s < 0 else "coat3", 0.03)
            k = p.layer(box(g, 0.52, 0.52, 0.32, 0.08), "steel", 0.03)
            q = plane(g, 1)
            k.press(q.rect((0, 0), 0.38, 0.38, 0.06).ring(0.03), 0.1, 0.04, paint="void")
            k.press(q.rect((0, 0), 0.14, 0.14, 0.05), 0.14, 0.04, paint="void")
        return p
    return make


def gaiter(side):
    """Soft ribbed sleeve between the shin and the boot. Its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.6, -3.4, -26.5), (13, 8, -18), 0.04, ["run", (8, 3.5, -21.0), (0, 0, -1), 0.0, 2.8, {"lowerleg_L": 1}, {"foot_L": 1}])
    skin = B.near(p.lo, p.hi)
    zone = Field(lambda x, y, z: cp.maximum(z + 19.0, -25.5 - z))
    l = p.layer(skin.grow(0.34) & zone & (last(-0.14) | above(-22.4)), "rubber", 0.06)
    for z in np.arange(-25.0, -19.5, 0.44):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.09 * (y - 3)) - 0.06), 0.14, 0.18)
    return p


def suit():
    """Undersuit: close black racing cloth, knitted in fine ribs that run along the muscle, bellows at the joints."""
    from suit import Cloth, around, inside

    c = Cloth("suit")
    U, A, T, S = F.upper, F.fore, F.thigh, F.shin
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    trunk = Field(lambda x, y, z: 9.2 - z) - arm
    leg = Field(lambda x, y, z: z - 9.2)
    # cloth, not skin: it spans the middle of the seat and stands off a little around it
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(x - 0.15, 3.4 - z), cp.maximum(z - 8.4, 1.5 - y))), 0.75, 1.3)
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(2.2 - z, z - 7.0), 0.5 - y)) - arm, 0.2, 2.5)
    # the jaw goes well inside the helmet
    c.bulk(Field(lambda x, y, z: cp.maximum(30.2 - z, y - 1.0)), -0.95, 1.2)
    c.bulk(arm & around(U, 9.8, U.length + 0.6), 0.12, 1.2)
    c.bulk(arm & around(A, -0.6, 2.2), 0.12, 1.2)
    # it goes in under the plates above the knee, so that a bent leg does not press it out through them
    c.bulk(leg & around(T, 11.6, T.length + 1.2) & T.sector(-75, 75), -0.24, 1.1)
    # nor does the crease of a leg that swings forward come out over the girdle's keel
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(cp.abs(x) - 2.4, y + 0.5), cp.maximum(5.0 - z, z - 11.5))), -0.12, 1.2)
    # creases, only where a joint gathers the cloth
    c.folds(arm & around(U, -9, 2.6), U.coil(0.5), 0.2, 1.3, seed=3)
    c.folds(arm & around(U, 9.0, 13), U.coil(-0.4), 0.26, 1.0, seed=4)
    c.folds(arm & around(A, 1.4, 4.0), A.coil(0.5), 0.22, 1.05, seed=5)
    c.folds(leg & around(T, 0.6, 5.2), T.coil(0.45), 0.2, 1.5, seed=6)
    c.folds(leg & around(T, 12.4, 20), T.coil(-0.3), 0.24, 1.05, seed=7)
    # waist: knitted ribs that fan from the flank down to the belly, between two cords
    slant = lambda x, y, z: (z * 0.83 + cp.abs(x) * 0.56, y, cp.abs(x) * 0.83 - z * 0.56)
    c.folds(trunk & Field(lambda x, y, z: cp.maximum(z - 21.5, 11.0 - z)), slant, 0.14, 1.3, seed=9)
    flank_ = trunk & Field(lambda x, y, z: cp.maximum(cp.maximum(12.0 - z, z - 21.4), 1.9 - x))
    c.ribs(flank_, Field(lambda x, y, z: z - 0.62 * x - 0.045 * (x - 6) ** 2 + 0.2 * cp.abs(y)), 0.56, 0.12, 0.3, 0.72, "nylon", 0.55)
    inner = curve([(4.9, 21.6), (3.3, 18.8), (2.6, 16.2), (2.7, 13.6), (3.3, 11.0)], 8)
    outer = curve([(7.2, 21.0), (5.4, 18.4), (4.7, 16.0), (4.9, 13.6), (5.9, 11.0)], 8)
    for see in (front(), rear()):
        for q in (inner, outer):
            c.piping(see.line(q, 0.0), below(21.6) - arm)
    # armhole: bellows between chest and shoulder, a padded yoke under the cap
    sh = U.chart(90)
    yoke = arm & around(U, -1.0, 3.2)
    c.quilt(yoke, sh, 1.3, 0.11)
    hole = Field(lambda x, y, z: cp.sqrt((x - 7.4) ** 2 + (z - 24.6) ** 2 + 1e-6))
    c.ribs(Field(lambda x, y, z: cp.maximum(cp.maximum(17.8 - z, z - 28.6), cp.maximum(2.6 - x, x - 7.6))) & Field(lambda x, y, z: hole(x, y, z) - 5.4) & Field(lambda x, y, z: 1.6 - hole(x, y, z)) - yoke, hole, 0.7, 0.18, 0.3, 0.75)
    c.piping(U.ringline(3.4, 0.25), arm)
    # sleeve and elbow
    c.ribs(arm & around(U, 9.9, U.length + 0.3), U.along(), 0.66, 0.24, 0.3, 0.7, "rubber")
    c.ribs(arm & around(A, -0.4, 2.3), A.along(), 0.66, 0.24, 0.3, 0.7, "rubber")
    for a in (28, 268):
        c.piping(A.ray_line(a), arm & around(A, 2.4, 9.2))
    # neck
    c.ribs(Field(lambda x, y, z: cp.maximum(27.6 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.25 * y), 0.62, 0.17, 0.3, 0.7, "rubber")
    # hips in front: ribs that follow the crease of the leg, a cord above and below
    ahead = Field(lambda x, y, z: y - 0.6)
    groin = front(-0.5).poly([(6.4, 13.0), (3.4, 13.0), (1.2, 7.6), (0.9, 5.6), (1.6, 3.4), (3.4, 5.2), (6.6, 9.0)])
    c.ribs(groin, Field(lambda x, y, z: z - 0.95 * x + 0.03 * x * x), 0.56, 0.12, 0.3, 0.72, "nylon", 0.55)
    c.piping(front(-0.5).line(curve([(6.4, 9.6), (3.4, 6.2), (1.9, 4.2), (1.3, 2.2)], 8), 0.0), ahead)
    c.piping(front(-0.5).line(curve([(3.6, 13.0), (2.5, 9.6), (1.45, 7.0), (0.9, 4.6)], 8), 0.0), ahead)
    # seat: ribs in shallow bows across each side
    behind = Field(lambda x, y, z: 1.0 - y)
    seat = rear(1.0).poly([(1.0, 12.4), (4.4, 12.4), (5.4, 9.0), (4.7, 5.4), (3.0, 4.3), (0.9, 5.2)])
    c.ribs(seat, Field(lambda x, y, z: z + 0.07 * (x - 2.9) ** 2), 0.6, 0.12, 0.3, 0.72, "nylon", 0.6)
    c.piping(rear(1.0).line(curve([(4.6, 12.4), (5.5, 9.0), (4.8, 5.3), (3.0, 4.2), (0.3, 3.9)], 8), 0.0), behind)
    # inside of the thigh: long ribs down the leg, a cord along the edge of the shell
    r = leg & T.sector(188, 312) & around(T, 5.0, 12.6)
    c.ribs(r, T.turn(), 0.6, 0.12, 0.3, 0.72, "nylon", 0.6)
    c.piping(r)
    # above the knee behind, and the knee pit
    c.ribs(leg & T.sector(70, 290) & around(T, 12.6, T.length + 0.2), T.along(), 0.68, 0.24, 0.3, 0.7, "rubber")
    c.ribs(leg & S.sector(70, 290) & around(S, -0.4, 3.6), S.along(), 0.68, 0.24, 0.3, 0.7, "rubber")
    c.ribs(leg & around(S, 12.7, 18), S.along(), 0.66, 0.2, 0.3, 0.7, "rubber")
    return dye_hands(c, F)


PIECES = {"helmet": helmet, "collar": collar, "collar_neck": neck, "chest": chest, "back": back, "abdomen_plate": abdomen(False), "abdomen_tail": abdomen(True), **{f"abdomen_lame{i}": lame_line(i) for i in range(3)}, "abdomen_foot": feet, **RIBS, "belt_band": waistband, "belt": belt}
YIELDS = {"Back": ("back_fin",), "Wings": ("back_fin",), "Head": ("collar_neck",)}
SIDED = {"back_fin": fin, "harness_yoke": yoke, "abdomen_rib1": WRAP, "pauldron": pauldron, "armband": armband, "elbow": elbow, "bracer": bracer, "hanger": hanger, "thigh": thigh, "poleyn": poleyn, "lame_upper": lame(True), "lame_lower": lame(False),
         "knee": knee, "greave": greave, "calf": calf, "ankle": ankle, "boot": boot(False), "toe": boot(True), "gaiter": gaiter}
SIDED |= gloves(B, F, hard="metal", stud="steel", trim="accent")
