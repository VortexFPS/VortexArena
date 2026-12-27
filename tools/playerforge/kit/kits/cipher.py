"""Cipher: combat android. Lacquered crimson shells with bone inlays hung on a dark frame of bellows, cables and struts; an egg of a
helmet split by one slit with a cyan light, kinked fins on the shoulder blades, one cyan arm."""

from functools import lru_cache

import numpy as np
from scipy.interpolate import CubicSpline
from scipy.ndimage import gaussian_filter1d

from forms import *
from gloves import axes, dot, dye_hands, gloves, unit
from preview import looks
from vesper import ANGLES, B, F, FLEX, KNEE, PLAN, Part, R, SHOE, SOCK, Cap, Skin, Tube, View, bow, cuff, drawn, harmonics, knots, last, near, oval, shell, shoe, sleeve, sock, sock_height, whole

SEX, TITLE, CLASS = "female", "Cipher", "Quick"
SHEET = {"front": (316.5, 0), "side": (767, 90), "back": (1219, 180)}
SCALE, CROWN = 14.46, 30
LOOK = looks({
    "coat": ("800F17", 0.28, 0),
    "mark": ("800F17", 0.28, 0),
    "coat2": ("E2D8C4", 0.38, 0),
    "accent": ("2A93A4", 0.32, 0),
    "coat3": ("3A3D42", 0.36, 0.6),
    "metal": ("C3C6CB", 0.40, 0.85),
    "steel": ("8E9299", 0.32, 0.95),
    "rubber": ("17181A", 0.72, 0),
    "nylon": ("25272B", 0.8, 0),
    "leather": ("1F2124", 0.55, 0.2),
    "suit": ("222428", 0.8, 0),
    "visor": ("0E2A30", 0.1, 0.4),
    "glow": ("3FE6F2", 0.35, 0),
    "print": ("E2D8C4", 0.42, 0),
})
HIDE = lambda c: (c[:, 2] > 29.0) & (np.abs(c[:, 0]) < 6)
BARE = lambda p: (p[:, 2] > 29.4 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)  # the neck's bellows stand here


class Part(Part):
    """Edges are rounded in the maps only: the game mesh keeps them sharp, which takes a fifth fewer triangles."""

    def layer(self, field, mat, bevel=0.07):
        l = super().layer(field, mat, 0)
        return l.smooth(bevel) if bevel else l


# ---- marks on plates ---------------------------------------------------------------------------------------

def both_(f, sym):
    return f.sym() if sym else f


def hair(l, path, w=0.028, depth=0.12, sym=False):
    """A panel gap: narrow, sharp, dark at the bottom."""
    return l.press(both_(polyseg(path, w), sym), depth, 0.03, paint="void")


def streak(l, shape, lift=0.0, sym=False, mat="coat2"):
    """An inlay of another lacquer, let in flush with a fine groove round it."""
    l.paint(both_(near(shape.f, shape.lo - 0.4, shape.hi + 0.4), sym), mat)
    return l.press(both_(shape.rim(0.022, lift), sym), 0.07, 0.04)


def pin(p, l, fr, r=0.17, mat="steel", sym=False, socket=6):
    """A flush fastener in a countersink."""
    for f in (fr, mirrored(fr)) if sym else (fr,):
        g = l.on(f.o + f.w * 1.2, -f.w, f.u)
        p.bolt(l, g, r, mat, sink=0.08, head=0.06, socket=socket)


def slot(l, fr, w=0.05, h=0.26, turn=0.0, depth=0.16, mat="void", sym=False):
    for f, k in ((fr, 1), (mirrored(fr), -1)) if sym else ((fr, 1),):
        l.press(plane(f, 0.5).rect((0, 0), w, h, min(w, h) * 0.9, turn * k), depth, 0.05, paint=mat)


def step_(l, shape, lift, width=0.05, depth=0.12, sym=False):
    """A drop in the plate along an outline: what lies inside stands a little lower."""
    return l.press(both_(near(shape.f, shape.lo - 0.4, shape.hi + 0.4), sym), depth, width, detail=False)


def clear_of(c, r):
    """All space outside a drum of radius r whose axis runs sideways through c."""
    return Field(lambda x, y, z: r - cp.sqrt((y - float(c[1])) ** 2 + (z - float(c[2])) ** 2))


def hug(l, c, r):
    """The chamfer along the arc in which a plate ends round a pivot."""
    f = clear_of(c, r)
    return l.press(Field(lambda *q: cp.abs(f(*q)) - 0.1), 0.13, 0.17, detail=False)


def piston(p, a, b, r=0.3, share=0.55, body="coat3", rod="metal", ends=True, sym=False):
    """A strut from a to b: a cylinder with a collar, a bright rod, an eye at either end."""
    a, b = np.array(a, float), np.array(b, float)
    for k in (1, -1) if sym else (1,):
        u, v = a * (k, 1, 1), b * (k, 1, 1)
        d = (v - u) / np.linalg.norm(v - u)
        n = np.linalg.norm(v - u)
        f = Frame(u, d, (0, 1, 0.2))
        l = p.layer(drum(f, r, 0.0, share * n), body, 0.04)
        l.press(Field(lambda *q, f=f: cp.abs(f.local(*q)[2] - share * n * 0.18) - 0.05), 0.09, 0.05)
        l.add(drum(f, r * 1.2, share * n - 0.24, share * n))
        p.layer(drum(f, r * 0.55, share * n - 0.1, n), rod, 0.0)
        if ends:
            p.layer(union(ball(u, r * 1.25), ball(v, r * 1.15)), "coat3", 0.0)


# ---- head --------------------------------------------------------------------------------------------------

EGG = (0.0, 0.1, 34.4)
EAR = (0.86, 34.05)


@lru_cache(None)
def egg():
    """The head, by its widths and its profile on the sheet."""
    zs = np.array([30.25, 30.6, 31, 31.43, 32.26, 33.09, 33.92, 34.75, 35.6, 36.41, 37.24, 38.0, 38.42, 38.69, 38.93])
    X = np.array([0, 0.75, 1.2, 1.55, 2.07, 2.45, 2.76, 2.9, 2.91, 2.83, 2.55, 2.0, 1.55, 1.1, 0])
    yf = np.array([-2.6, -2.95, -3.15, -3.34, -3.69, -3.93, -4.03, -4.05, -3.95, -3.7, -3.25, -2.54, -1.93, -1.3, 0.1])
    yb = np.array([-2.2, -1.3, -0.4, 0.5, 1.8, 2.65, 3.22, 3.58, 3.73, 3.62, 3.25, 2.63, 2.07, 1.5, 0.1])
    sq = lambda v: np.sign(v - 0.1) * (v - 0.1) ** 2  # squares run straight into the crown
    un = lambda q: 0.1 + np.sign(q) * np.sqrt(np.abs(q))
    wide, f_, b_ = CubicSpline(zs, X**2), CubicSpline(zs, sq(yf)), CubicSpline(zs, sq(yb))
    ahead, behind = lambda z: un(f_(z)), lambda z: un(b_(z))

    def target(d):
        t = np.linspace(1.5, 6.5, 401)
        p = np.array(EGG) + d[:, None] * t[None, :, None]
        z = np.clip(p[..., 2], zs[0], zs[-1])
        a, f, b = np.sqrt(np.maximum(wide(z), 1e-4)), ahead(z), behind(z)
        m = f * 0.42 + b * 0.58
        q = np.where(p[..., 1] < m, (p[..., 1] - m) / np.minimum(f - m, -1e-3), (p[..., 1] - m) / np.maximum(b - m, 1e-3))
        s = np.hypot(p[..., 0] / a, q) - 1 + 10 * np.abs(p[..., 2] - z)
        k = np.maximum((s >= 0).argmax(1), 1)
        j = np.arange(len(d))
        return t[k - 1] + (t[1] - t[0]) * np.clip(-s[j, k - 1] / (s[j, k] - s[j, k - 1]), 0, 1)

    return harmonics(EGG, target, degree=14, calm=6e-8)


# lines drawn from the side, (y, z)
SEAM = [(-0.15, 39.6), (-0.02, 38.8), (0.28, 37.7), (0.6, 36.7), (0.82, 35.7)]
JAW = [(0.35, 33.25), (-0.1, 32.75), (-0.75, 31.85), (-1.35, 31.1), (-2.0, 30.6), (-2.6, 30.2)]
NAPE = [(1.3, 33.15), (1.9, 33.3), (2.5, 33.65), (3.0, 34.25), (3.35, 34.95), (3.8, 35.3), (4.6, 35.4)]


def helmet(side):
    """Two lacquered half eggs, parted from chin to nape by a dark slit with a cyan light in it; a pivot under each ear plate, the dark skull behind the jaw."""
    p = Part("helmet", (-3.9, -4.6, 29.2), (3.9, 4.6, 39.6), 0.03, {"head": 1}, density=1.4)
    s = egg()
    v = View(s, "flank")
    ch = v.chart
    lo, hi = np.array((-3.5, -4.4, 29.6)), np.array((3.5, 4.3, 39.3))
    box_ = lambda f: near(f, lo, hi)
    x_ = lambda a, b: Field(lambda x, y, z: cp.maximum(a - cp.abs(x), cp.abs(x) - b))
    seam, jaw, nape = (bow(q, False) for q in (SEAM, JAW, NAPE))
    ear = ch.disc(EAR, 1.12)
    face = ch.poly(np.vstack([seam, [(0.82, 34.0)], jaw, [(-6, 29.4), (-6, 41), (-0.15, 41)]]))
    back_ = ch.poly(np.vstack([seam, [(0.82, 33.2)], nape, [(6, 35.4), (6, 41), (-0.15, 41)]]))
    # the skull: ribbed at the nape, with a keel where the slit runs out
    l = p.layer(box_(s.field(-0.42)), "rubber", 0.05)
    l.press(Field(lambda x, y, z: cp.maximum(cp.maximum(cp.abs(((z + 0.12 * x * x + 0.25 * y) / 0.36) % 1 - 0.5) * 0.36 - 0.055, 1.35 - y), 0.34 - cp.abs(x))), 0.12, 0.1)
    p.layer(box_(s.between(-0.6, -0.2) & x_(-1, 0.3) & Field(lambda x, y, z: 1.6 - y) & ~back_.grow(-0.2)), "coat3", 0.05)
    # floor of the slit and the light
    w = 0.125
    k = p.layer(box_(s.between(-0.75, -0.1) & x_(-1, w + 0.12)), "void", 0.02)  # any deeper and sight.py takes parts of it for hidden
    lens = Field(lambda x, y, z: cp.maximum(cp.maximum(cp.abs(x) + 0.22 * ((z - 34.0) / 1.45) ** 2 - 0.22, cp.abs(z - 34.0) - 1.4), y + 2))
    k.paint(box_(lens.grow(0.02)), "glow")
    open_ = Field(lambda *q: cp.minimum(cp.abs(q[0]) - w, lens(*q) - 0.03))
    for f, mat in ((face, "coat"), (back_, "mark")):
        l = p.layer((box_(s.between(-0.42, 0.0) & f.grow(-0.045)) - box_(open_)) - box_(ear), mat, 0.03)
        l.press(Field(lambda *q, f=f: cp.abs(f(*q)) - 0.085), 0.1, 0.15, detail=False)
        l.press(Field(lambda *q: cp.abs(open_(*q)) - 0.09), 0.09, 0.13, detail=False)
        if mat == "coat":
            hair(l, v.path([(-0.1, 34.7), (-0.75, 34.1), (-1.35, 33.1), (-1.6, 32.1), (-1.72, 31.25)]), 0.022, 0.09, sym=True)
            for q in ((-1.72, 31.72), (-0.2, 33.35)):
                pin(p, l, v.spot(*q), 0.11, sym=True)
        else:
            hair(l, v.path([(1.45, 35.4), (2.1, 36.1), (3.0, 36.75), (3.6, 37.0)]), 0.02, 0.09, sym=True)
            pin(p, l, v.spot(2.05, 34.25), 0.12, sym=True)
    # ear: a drop-shaped plate that carries the pivot
    e = v.spot(EAR[0], EAR[1] + 0.35)
    fr = Frame(e.o - (0.06, 0, 0), (1, 0.06, -0.06), (0, 0, 1))
    dy = lambda y, z: (-(y - EAR[0]), z - EAR[1] - 0.35)  # the frame's sideways runs forward
    drop = bow([dy(-0.12, 34.6), dy(0.0, 35.4), dy(0.35, 35.95), dy(0.85, 36.15), dy(1.4, 35.85), dy(1.7, 35.2), dy(1.62, 34.4), dy(1.35, 33.5), dy(0.86, 33.1), dy(0.3, 33.4)])
    for m in (fr, mirrored(fr)):
        q = m if m is fr else Frame(m.o, m.w, m.u)
        k = 1 if m is fr else -1
        d = np.array(drop) * (k, 1)
        l = p.layer(slab(q, d, -1.2, 0.1), "coat", 0.04)
        l.press(plane(q, 1.5).poly(d).ring(0.09), 0.1, 0.16, detail=False)
        pin(p, l, Frame(q.point(-0.02, 1.2, 0.1), q.w, q.u), 0.12)
        g = Frame(q.point(0, -0.35, 0.1), q.w, q.u)
        a = p.layer(drum(g, 0.84, -1.0, 0.06, taper=0.06), "coat3", 0.03)
        a = p.layer(drum(g, 0.68, -0.6, 0.2, taper=0.05), "steel", 0.03)
        a.press(plane(g, 1.5).disc((0, 0), 0.5), 0.13, 0.05, detail=False)
        a = p.layer(drum(g, 0.36, -0.6, 0.17, taper=0.06), "coat3", 0.03)
        a.press(plane(g, 1.5).disc((0, 0), 0.13), 0.1, paint="void")
    # the works behind the jaw: a rail and two short rams
    r = bow([(1.0, 33.3), (0.4, 32.55), (-0.25, 31.75), (-0.9, 31.0), (-1.6, 30.5)], False)
    l = p.layer(box_(s.between(-0.75, -0.3) & ch.line(r, 0.34) & x_(0.35, 9)), "coat3", 0.04)
    for q in ((0.55, 32.55), (0.05, 31.95), (-0.5, 31.35)):
        l.press(ch.line([np.array(q) + (-0.16, 0.16), np.array(q) + (0.18, -0.2)], 0.05), 0.12, 0.05, paint="void")
    return p


# ---- trunk -------------------------------------------------------------------------------------------------

ROWS = {  # z: front, side, back, squareness of the front
    30: (-1.6, 2.4, 2.6, 2.2), 29: (-1.95, 3.1, 3.2, 2.2), 28: (-2.5, 4.1, 4.2, 2.3), 27: (-3.25, 4.95, 4.85, 2.4), 26: (-4.15, 5.4, 5.12, 2.5), 25: (-4.95, 5.65, 5.2, 2.6),
    24: (-5.5, 5.75, 5.12, 2.7), 23: (-5.8, 5.72, 4.95, 2.7), 22: (-5.86, 5.55, 4.65, 2.65), 21: (-5.76, 5.28, 4.3, 2.6), 20: (-5.56, 4.98, 3.95, 2.5), 19: (-5.36, 4.7, 3.6, 2.45), 18: (-5.2, 4.5, 3.32, 2.4),
    17: (-5.1, 4.42, 3.2, 2.35), 16: (-5.06, 4.5, 3.2, 2.35), 15: (-5.06, 4.82, 3.4, 2.35), 14: (-5.06, 5.35, 3.8, 2.35), 13: (-5.02, 5.95, 4.4, 2.3), 12: (-4.92, 6.45, 5.0, 2.3), 11: (-4.76, 6.8, 5.5, 2.3),
    10: (-4.5, 7.02, 5.8, 2.3), 9: (-4.12, 7.16, 5.95, 2.3), 8: (-3.6, 7.2, 6.05, 2.3), 7: (-3.05, 7.2, 5.85, 2.3), 6: (-2.45, 7.2, 5.3, 2.3), 5: (-1.86, 7.2, 4.5, 2.3), 4: (-1.4, 7.1, 3.6, 2.3)}
RIDGE = [(3.45, 27.2), (3.3, 26.2), (3.0, 25.0), (2.45, 23.7), (1.8, 22.4), (1.25, 21.0), (0.95, 19.6), (0.85, 18.4)]  # the breastplate's edge of light, (x, z)


@lru_cache(None)
def trunk(kind=""):
    """The surface all plates from the throat to the hips are cut from: rounded sections with a broad front."""
    z = np.array(sorted(ROWS), float)
    q = CubicSpline(z, np.array([ROWS[int(i)] for i in z]))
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
    zz = (30 - ts)[:, None]
    tent = lambda x, inner, outer: np.maximum(1 - np.where(x < 0, -x / inner, x / outer), 0)
    if kind == "chest":  # flat fields that meet in a keel and in two swept ridges
        e = np.array(on_trunk(RIDGE))
        path = np.interp(ts, e[:, 1], e[:, 0])[:, None]
        far = (np.abs(A)[None] - path) * np.pi / 180 * r
        up = np.interp(zz, [18.0, 19.5, 25.5, 27.2], [0.4, 1, 1, 0])
        r = r + 0.36 * up * tent(far, 2.0, 3.0) + 0.42 * up * tent(np.abs(A)[None] * np.pi / 180 * r, 1, 2.3)
    if kind == "back":  # a ridge down the spine
        g = (ANGLES % 360 - 180)[None]
        r = r + 0.3 * tent(np.abs(g) * np.pi / 180 * r, 1, 1.9)
    if kind == "pelvis":
        up = np.interp(zz, [4.5, 7, 12, 14], [0.0, 1, 1, 0.4])
        r = r + 0.26 * up * tent(np.abs(A)[None] * np.pi / 180 * r, 1, 3.4)
    if kind == "waist":  # one keel through all lames, from the breastplate's to the pelvis plate's
        r = r + 0.3 * tent(np.abs(A)[None] * np.pi / 180 * r, 1, 3.0)
    r = gaussian_filter1d(r, 1.3 / Skin.DU, axis=1, mode="wrap")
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


def front_(points, kind="", full=True):
    return face(kind, 0.0).shape(on_trunk(points, False, full))


def rear_(points, kind="", full=True):
    return face(kind, 180.0).shape(on_trunk(points, True, full))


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


def gap_():
    """The opening between the slats, where the light sits."""
    return front_([(1.7, 17.2), (2.4, 18.6), (3.5, 19.6), (62, 20.3), (72, 20.1), (62, 19.4), (3.4, 18.6), (2.4, 17.4)], full=False)


def chest(side):
    """One breastplate: a keel, a swept ridge to each shoulder, bone inlays along them. Under its lip a cyan slat and a light."""
    p = Part("chest", (-6.4, -7.4, 14.0), (6.4, 2.6, 29.9), 0.032, {"spine4": 1})
    # the upper slat
    top_ = front_([(90, 21.05, 1), (92, 20.3, 1), (66, 20.35), (3.6, 19.95), (2.4, 19.0), (1.5, 17.4, 1), (1.0, 18.0), (1.0, 20.2, 1), (3.0, 21.4), (66, 21.8)], full=False)
    l = shell(p, top_, "accent", 0.14, 0.6, (0.17, 0.12), sym=True, pad=0.3)
    pin(p, l, fspot(85, 20.7, 0.14), 0.13, sym=True)
    # the light in the gap
    eye = gap_()
    k = p.layer(near(trunk().between(-0.9, -0.5) & eye.f.grow(0.3), eye.lo - 1, eye.hi + 0.5).sym(), "rubber", 0.03)
    q = front_([(1.98, 17.55, 1), (2.3, 18.3), (2.95, 19.05), (3.95, 19.75, 1), (3.2, 18.85), (2.55, 18.1)], full=False)
    p.layer(near(trunk().between(-0.75, -0.36) & q.f, q.lo - 1, q.hi + 0.5).sym(), "glow", 0.03)
    # the frame runs on under the breastplate towards the shoulder
    w = front_([(3.3, 26.7, 1), (52, 26.95), (62, 26.6, 1), (70, 25.4), (76, 24.0), (82, 22.9, 1), (84, 22.0, 1), (72, 21.9), (60, 22.4), (4.2, 23.6), (3.7, 25.0)], full=False)
    l = shell(p, w, "coat3", 0.05, 0.45, (0.18, 0.13), sym=True, pad=0.3)
    for z, a, b in ((25.55, 58, 65), (24.75, 61, 69), (23.95, 64, 73)):
        l.press(near(polyseg(fline([(a, z + 0.12), (b, z - 0.12)], 0.05), 0.085), np.array((3.4, -4.6, z - 0.6)), np.array((6.2, 0.4, z + 0.6))).sym(), 0.13, 0.05, paint="void")
    pin(p, l, fspot(77, 22.6, 0.05), 0.14, sym=True)
    # breastplate
    main = front_([(0, 25.5, 1), (0.95, 26.45), (1.95, 27.1), (3.0, 27.5, 1), (3.95, 27.1, 1), (4.2, 26.0), (4.45, 24.9), (4.85, 23.9), (62, 22.9), (74, 22.1), (80, 21.3, 1), (62, 21.0), (3.9, 20.55), (2.7, 19.8), (1.7, 18.6), (1.0, 17.9, 1), (0, 17.65)], "chest")
    l = shell(p, main, "mark", 0.42, 0.62, (0.26, 0.18), pad=0.35)
    fld = front_([(0, 24.98, 1), (1.3, 25.8), (2.75, 26.5, 1), (2.65, 25.1), (2.1, 23.8), (1.5, 22.4), (1.0, 21.0), (0.72, 19.5, 1), (0, 19.3)], "chest")
    step_(l, fld, 0.42, 0.06, 0.1)
    st = front_([(3.62, 26.75, 1), (3.55, 25.7), (3.2, 24.6), (2.55, 23.3), (1.9, 22.0), (1.4, 20.6), (1.22, 19.6, 1), (1.85, 21.1), (2.6, 22.4), (3.5, 23.55), (4.05, 24.7), (4.12, 25.7)], "chest", full=False)
    streak(l, st, 0.42, sym=True)
    hair(l, fline([(3.35, 23.3), (56, 22.6), (76, 22.3)], 0.42, "chest"), sym=True)
    for x, z in ((3.45, 27.0), (68, 21.7)):
        pin(p, l, fspot(x, z, 0.42, "chest"), 0.17, sym=True)
    slot(l, fspot(0, 18.45, 0.42, "chest"), 0.24, 0.05)
    slot(l, fspot(56, 21.7, 0.42, "chest"), 0.22, 0.05, 8, sym=True)
    # clavicles: part of this piece, so that they keep their place over the breastplate on every body
    c = front_([(0.62, 26.8, 1), (1.1, 27.7), (1.75, 28.5), (2.45, 29.35, 1), (3.3, 28.95, 1), (3.72, 28.25), (3.8, 27.72, 1), (3.0, 27.74), (2.2, 27.55), (1.4, 27.2)], full=False)
    l = shell(p, c, "coat2", 0.5, 0.45, (0.18, 0.13), sym=True, pad=None)
    pin(p, l, fspot(2.75, 28.5, 0.5), 0.15, sym=True)
    # notch under the throat
    n = front_([(0, 27.3), (0.5, 27.1, 1), (0.42, 26.2), (0, 25.2, 1)])
    l = shell(p, n, "metal", 0.25, 0.4, (0.15, 0.11), pad=0.2)
    slot(l, fspot(0, 26.5, 0.25), 0.05, 0.22)
    return p


def back(side):
    """A red column down the spine between two crescent blades with bone inlays; a light on either side, gunmetal ribs below."""
    p = Part("back", (-6.4, -0.8, 14.6), (6.4, 7.2, 30.0), 0.032, {"spine4": 1})
    ribs = rear_([(1.0, 18.2, 1), (1.9, 19.4), (3.2, 20.4), (62, 21.2), (84, 21.3, 1), (84, 20.2, 1), (62, 19.9), (3.3, 19.0), (2.2, 17.8), (1.3, 16.4, 1)], full=False)
    l = shell(p, ribs, "coat3", -0.15, 0.42, (0.17, 0.12), sym=True, pad=0.3)
    hair(l, rline([(58, 21.2), (60, 19.8)], -0.15), sym=True)
    slot(l, rspot(72, 20.6, -0.15), 0.05, 0.2, sym=True)
    # lights
    eye = rear_([(1.2, 19.7, 1), (1.2, 21.3), (1.9, 22.3), (3.4, 22.6), (4.3, 21.9, 1), (3.0, 21.0)], full=False)
    l = shell(p, eye, "coat3", -0.12, 0.4, (0.14, 0.1), sym=True, pad=0.25)
    e = rear_([(1.5, 20.2, 1), (1.72, 20.95), (2.25, 21.55), (3.1, 21.9, 1), (2.45, 21.3), (1.95, 20.75)], full=False)
    l.press(near(e.f, e.lo - 0.5, e.hi + 0.5).sym(), 0.12, 0.06, detail=False, paint="glow")
    # blades
    s = rear_([(1.95, 28.75, 1), (3.55, 28.35, 1), (3.35, 27.2), (3.05, 26.1), (2.95, 25.0), (3.3, 24.1), (4.3, 23.4), (60, 22.95), (70, 22.75, 1), (68, 21.6, 1), (56, 21.45), (3.6, 21.8), (2.4, 22.7), (1.65, 24.1), (1.45, 25.7), (1.6, 27.4)], full=False)
    l = shell(p, s, "mark", 0.18, 0.55, (0.22, 0.15), sym=True, pad=0.3)
    st = rear_([(2.75, 28.35, 1), (3.25, 28.2, 1), (3.0, 27.0), (2.72, 25.9), (2.6, 25.0), (2.85, 24.0), (3.6, 23.1, 1), (2.6, 23.6), (2.12, 24.7), (2.1, 25.8), (2.35, 27.1)], full=False)
    streak(l, st, 0.18, sym=True)
    for x, z in ((4.0, 22.55), (64, 22.2)):
        pin(p, l, rspot(x, z, 0.18), 0.16, sym=True)
    # column: a hub at the nape, then two rails with a dark groove between them
    s = rear_([(0, 29.3), (0.75, 29.2), (1.35, 28.7, 1), (1.6, 27.4), (1.5, 25.8), (1.25, 24.2), (1.1, 22.0), (0.98, 19.8), (0.8, 17.9, 1), (0, 17.6)], "back")
    l = shell(p, s, "coat", 0.42, 0.62, (0.22, 0.16), pad=0.35)
    g = rear_([(0, 27.3), (0.17, 27.0), *((0.17, z) for z in range(26, 19, -1)), (0.17, 19.4), (0, 19.1)], "back")
    l.press(near(g.f, g.lo - 1, g.hi + 1), 0.13, 0.05, paint="void")
    hair(l, rline([(1.5, 27.0), (0.95, 26.2), (0.62, 24.6), (0.5, 22.0), (0.45, 18.6)], 0.42, "back"), 0.024, sym=True)
    hair(l, rline([(-0.62, 24.6), (-0.13, 24.3)], 0.42, "back"), 0.024, sym=True)
    for x, z in ((0.62, 28.45), (0.75, 18.75)):
        pin(p, l, rspot(x, z, 0.42, "back"), 0.14, sym=True)
    return p


ROOT = np.array((3.55, 4.55, 25.9))
_up = np.array((0.52, 0.42, 0.74)) / np.linalg.norm((0.52, 0.42, 0.74))
FIN = Frame(ROOT, np.cross(_up, (-0.62, -0.30, 0.68)), _up)


def fin(side):
    """A kinked blade on a clevis: an arm that leaves the shoulder blade, a joint, a long point swept up and back. Cyan on the left, red on the right."""
    p = Part("back_fin", (1.8, 3.0, 23.6), (11.6, 12.0, 37.0), 0.034, {"spine4": 1})
    main = "accent" if side == "L" else "coat"
    q = bow([(-0.7, -0.5, 1), (0.6, -0.6, 1), (0.62, 1.4), (1.05, 2.7), (1.75, 3.7, 1), (2.05, 4.6, 1), (1.5, 6.4), (0.55, 9.2), (-0.35, 11.6, 1), (-0.45, 9.4), (-0.3, 7.0), (0.0, 5.2, 1), (-0.35, 3.8), (-0.75, 2.2), (-0.85, 0.8)])
    c = plane(FIN)
    f = c.poly(q)
    P = np.array([FIN.point(v, u, w) for v, u in q for w in (-0.6, 0.6)])
    b = lambda k: near(k, P.min(0) - 0.2, P.max(0) + 0.2)
    ridge = lambda h, r, g: Field(lambda *s: cp.maximum(cp.abs(FIN.local(*s)[2]) - cp.minimum(h, 0.07 + r * cp.maximum(g - f(*s), 0)), f(*s) - g))
    l = p.layer(b(ridge(0.4, 0.62, 0.0)), main, 0.03)
    # the arm is hollowed, with a dark web in it
    hole = c.poly(bow([(-0.3, 1.5, 1), (0.25, 1.6), (0.62, 2.9), (1.1, 3.75, 1), (0.35, 3.95), (-0.05, 3.2)]))
    l.press(b(hole), 0.2, 0.07, detail=False, paint="rubber")
    for u in (2.15, 2.6, 3.05, 3.5):
        l.press(b(hole.grow(-0.08) & c.line([(-0.5 + 0.1 * u, u), (1.5, u + 0.35)], 0.06)), -0.08, 0.05)
    k = c.line([tuple(i) for i in bow([(0.0, 5.2), (0.9, 5.0), (2.0, 4.5)], False)], 0.028)
    l.press(b(k), 0.12, 0.04, paint="void")
    e = c.poly(bow([(-0.28, 7.2, 1), (0.05, 5.7, 1), (0.42, 5.6, 1), (0.02, 8.3), (-0.32, 11.1, 1)]))  # a bone edge along the blade
    l.paint(b(e), "coat2")
    l.press(b(e.ring(0.022)), 0.06, 0.04)
    for v, u in ((1.3, 5.3), (0.55, 0.9)):
        for m in (1, -1):
            pin(p, l, Frame(FIN.point(v, u, 0.4 * m), FIN.w * m, FIN.u), 0.14)
    # clevis
    s = bow([(-0.95, -0.95, 1), (0.9, -1.0, 1), (1.0, 0.1), (0.55, 0.75), (-0.6, 0.85), (-1.05, 0.2)])
    l = p.layer(slab(FIN, s, -0.62, 0.62) - slab(FIN, [(-2, 0.35), (2, 0.35), (2, 2), (-2, 2)], -0.44, 0.44), "coat3", 0.05)
    for m in (1, -1):
        g = Frame(FIN.point(0.0, 0.0, 0.62 * m), FIN.w * m, FIN.u)
        k = p.layer(drum(g, 0.44, -0.3, 0.12, taper=0.06), "metal", 0.03)
        k.press(plane(g, 0.4).disc((0, 0), 0.18), 0.12, 0.04, paint="void")
    p.layer(slab(Frame(FIN.point(0, -0.95, 0), FIN.w, FIN.u), oval(0.95, 1.0), -0.45, 0.45), "rubber", 0.05)
    return p


def collar(side):
    """A gunmetal ring round the root of the neck."""
    p = Part("collar", (-3.9, -2.9, 25.4), (3.9, 4.9, 30.2), 0.032, {"spine4": 1})
    s = trunk()
    # the ring: a tilted oval, higher behind
    mid = np.array((0, 1.05))
    out = lambda x, y, z: (cp.sqrt((x / 2.9) ** 2 + ((y - mid[1]) / 2.75) ** 2) - 1) * 2.8
    tilt = lambda x, y, z: z - 27.65 - 0.22 * (y - 1.0)
    l = p.layer(Field(lambda *q: cp.maximum(cp.abs(out(*q) + 0.1 + 0.25 * tilt(*q)) - 0.3, cp.abs(tilt(*q)) - 0.95), (-3.6, -2.6, 25.6), (3.6, 4.6, 29.9)), "coat3", 0.06)
    for k in (-0.25, 0.15, 0.55):
        l.press(Field(lambda *q, k=k: cp.abs(tilt(*q) - k) - 0.06), 0.12, 0.08)
    return p


def neck(side):
    """The neck: a ribbed column, cables behind the ears, vertebrae at the back."""
    p = Part("collar_neck", (-3.4, -3.6, 26.0), (3.4, 4.4, 33.0), 0.034, ["run", (0, 1.0, 27.8), (0, 0, 1), 0.0, 3.2, {"spine4": 1}, {"head": 0.8, "neck": 0.2}])
    mid = lambda z: 0.95 - 0.08 * (z - 30)
    col = lambda x, y, z: (cp.sqrt((x / 1.5) ** 2 + ((y - mid(z)) / 1.7) ** 2) - 1) * 1.6
    l = p.layer(Field(col, (-2, -2, 26.4), (2, 4, 32.9)) & below(32.8) & above(26.5), "rubber", 0.05)
    for z in np.arange(26.9, 32.6, 0.5):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.1 * (y - 0.5)) - 0.08), 0.13, 0.14)
    for s in (1, -1):
        for a, r, m in (([(1.95, -1.0, 27.2), (2.05, -0.45, 28.6), (2.1, 0.2, 30.4), (1.45, 0.6, 33.0)], 0.24, "leather"), ([(2.45, 0.1, 27.4), (2.3, 0.65, 28.8), (2.05, 1.05, 30.6), (1.35, 1.2, 33.2)], 0.27, "nylon"),
                        ([(2.3, 1.5, 27.8), (1.95, 2.0, 29.2), (1.55, 2.0, 30.9), (1.1, 1.7, 33.3)], 0.24, "leather"), ([(1.0, -1.75, 26.6), (1.35, -1.35, 28.0), (1.55, -0.6, 29.6), (1.3, 0.0, 31.4)], 0.17, "steel")):
            c = curve([(s * x, y, z) for x, y, z in a], 6)
            p.layer(tube(c, r), m, 0.0)
            for q in (0.8,) if r > 0.2 else ():
                i = int(q * (len(c) - 1))
                p.layer(drum(Frame(c[i], c[i + 1] - c[i - 1]), r + 0.07, -0.17, 0.17), "steel", 0.03)
    for i, z in enumerate((28.7, 29.75, 30.8, 31.85)):
        g = Frame((0, mid(z) + 1.7, z), (0, 1, -0.05), (0, 0, 1))
        l = p.layer(slab(g, [(-0.62, -0.36), (0.62, -0.36), (0.72, 0.1), (0.4, 0.42), (-0.4, 0.42), (-0.72, 0.1)], -0.5, 0.28), "coat3", 0.06)
        l.press(plane(g, 1).rect((0, 0), 0.2, 0.05, 0.045), 0.12, 0.04, paint="void")
    return p


def rams(side):
    """Two rams that meet over the throat."""
    p = Part("collar_neck_ram", (-2.6, -2.8, 26.0), (2.6, 0.6, 33.2), 0.034, {"neck": 1})
    piston(p, (0.42, -1.15, 26.9), (1.3, -0.65, 32.5), 0.36, 0.5, "coat3", "metal", False, sym=True)
    return p


def abdomen(side):
    """The waist: a bellows of deep folds, which lies further in behind the lames."""
    p = Part("abdomen", (-6.6, -6.6, 10.4), (6.6, 5.6, 20.2), 0.034, ["run", (0, 0, 19.0), (0, 0, -1), 0.0, 6.4, {"spine4": 0.6, "spine3": 0.4}, {"spine2": 0.6, "spine1": 0.4}])
    s = trunk()
    fold = lambda x, y, z: cp.abs(((z - 0.06 * cp.abs(x) - 0.1) / 1.56) % 1 - 0.5) * 2  # 1 in the valley

    def front(x, y):
        t = cp.clip((cp.degrees(cp.arctan2(cp.abs(x), 0.2 - y)) - 56) / 16, 0, 1)
        return 1 - t * t * (3 - 2 * t)

    core = Field(lambda x, y, z: s.dist(x, y, z) + 0.26 + 1.1 * front(x, y) + 0.4 * cp.clip((z - 16.4) / 1.2, 0, 1) + 0.6 * cp.clip((14.7 - z) / 0.9, 0, 1) + 0.5 * fold(x, y, z) ** 3, (-6.4, -5.8, 11.2), (6.4, 5.0, 19.8))
    l = p.layer(core & Field(lambda x, y, z: cp.maximum(12.7 - z, z - 18.9) + 0.01 * (x * x + y * y)), "rubber", 0.05)
    l.press(Field(lambda *q: 0.12 - fold(*q)), 0.05, 0.1)
    return p


def claws(side):
    """The lower cyan slats, below the light. They turn half as far as the breastplate, or they would run into the belt."""
    p = Part("abdomen_claw", (-6.4, -7.4, 14.0), (6.4, 2.6, 20.4), 0.032, {"spine3": 1})
    low = front_([(96, 19.7, 1), (97, 18.6, 1), (66, 18.4), (3.55, 17.4), (2.5, 16.1), (1.75, 14.6, 1), (1.55, 16.0), (2.0, 17.3), (3.2, 18.75), (66, 19.6)], full=False)
    l = shell(p, low, "accent", 0.06, 0.36, (0.17, 0.12), sym=True, pad=None)
    slot(l, fspot(80, 19.1, 0.06), 0.05, 0.2, sym=True)
    hair(l, fline([(64, 19.7), (66, 18.3)], 0.06), sym=True)
    return p


LAMES = (  # lower edge, upper edge, lift at either; from the middle outwards
    ([(0, 15.75), (1.0, 16.0), (2.2, 16.85), (3.2, 17.7), (52, 18.35), (63, 19.0, 1)], [(50, 18.9, 1), (3.0, 18.2), (2.1, 17.35), (1.5, 17.3), (1.2, 18.4), (0.9, 19.3), (0, 19.3)], -0.26, -0.46),
    ([(0, 14.45), (1.0, 14.65), (2.2, 15.4), (3.2, 16.15), (52, 16.75), (64, 17.5, 1)], [(52, 18.3, 1), (3.0, 18.0), (1.6, 17.6), (0, 17.6)], -0.52, -0.78),
    ([(0, 12.1), (1.0, 12.2), (2.2, 12.7), (3.2, 13.4), (54, 14.3), (62, 15.0, 1)], [(52, 17.2, 1), (3.0, 16.9), (1.6, 16.6), (0, 16.5)], -0.78, -1.06),
)


def front_lame(i):
    """One of three red chevrons that carry the breastplate's keel down to the pelvis plate. 0 is the highest. Each lies
    on the one below like the tail of a lobster and swells out to its lip, so they slide without meeting."""
    low, high, lip, root = LAMES[i]
    thick = 0.27

    def make(side):
        p = Part(f"abdomen_front{i}", (-5.2, -7.0, 11.4), (5.2, -0.6, 21.0), 0.03, {"spine2": 1})
        shape = front_([*low, *high], "waist")
        s = shape.view.skin
        # the lift at a point, by how far up its own chevron it lies
        edge = np.polyfit([q[0] ** 2 for q in low[:4]], [q[1] for q in low[:4]], 2)
        tall = high[-1][1] - low[0][1]
        up = lambda x, z: cp.clip((z - (edge[0] * x**4 + edge[1] * x * x + edge[2])) / tall, 0, 1)
        off = lambda x, y, z: s.dist(x, y, z) - (lip + (root - lip) * up(x, z))
        f = Field(lambda x, y, z: cp.abs(off(x, y, z) + thick / 2) - thick / 2) & shape.f
        l = p.layer(near(f, shape.lo - 1.4, shape.hi + 0.4), "coat", 0.035)
        l.press(shape.rim(0.1, lip), 0.13, 0.2, detail=False)
        hair(l, fline([(0, high[-1][1]), (0, low[0][1])], lip, "waist"), 0.026)
        # a bone edge along the lip
        if i < 2:
            rise = lambda k: [(q[0], q[1] + k) for q in low]
            streak(l, front_([*rise(0.24)[:-1], (low[-1][0] - 3, low[-1][1] + 0.12, 1), *rise(0.44)[-2::-1]], "waist"), lip)
        if i:
            pin(p, l, fspot(3.35, low[3][1] + 0.85, lip, "waist"), 0.13, sym=True)
        return p
    return make


def lame(i):
    """The gunmetal vertebrae behind the bellows, each lying on the one below and long enough to slide on it. 0 is the highest."""
    def make(side):
        p = Part(f"abdomen_lame{i}", (-2.6, -0.6, 11.4), (2.6, 5.8, 20.6), 0.034, {"spine2": 1})
        k = 2 - i
        z, w, lift = (13.0, 15.05, 17.1)[k], (1.5, 1.35, 1.35)[k], -0.18 + 0.1 * k
        root = [(0, z + 3.3), (0.6, z + 3.3), (0.75, z + 2.6)] if i else [(0, z + 2.3), (0.6, z + 2.3)]
        q = rear_([*root, (w, z + 2.55, 1), (w + 0.4, z + 1.45), (w * 0.95, z + 0.6), (0.65, z + 0.3, 1), (0.45, z - 0.12), (0, z - 0.2)])
        l = shell(p, q, "coat3", lift, 0.5, (0.18, 0.13), pad=0.3)
        l.press(rear(0).rect((0, z + 1.1), 0.26, 0.5, 0.12), 0.12, 0.05, paint="void")
        pin(p, l, rspot(w - 0.1, z + 1.55, lift), 0.13, sym=True)
        return p
    return make


def belt(side):
    """A broad plain plate over the pelvis, a bone band round each hip, a keeled plate behind."""
    p = Part("belt", (-8.4, -6.4, 3.0), (8.4, 7.4, 16.4), 0.036, {"spine1": 1})
    q = front_([(54, 14.05, 1), (60, 14.3), (66, 14.8), (73, 15.25), (90, 15.6), (110, 15.6), (126, 15.2, 1), (128, 14.2, 1), (110, 14.25), (90, 14.2), (72, 13.7), (60, 13.1), (54, 12.8, 1)], full=False)
    l = shell(p, q, "coat2", -0.05, 0.46, (0.18, 0.13), pad=0.35, sym=True)
    hair(l, fline([(84, 15.5), (86, 14.2)], -0.05), sym=True)
    for a in (68, 118):
        pin(p, l, fspot(a, 14.6 if a < 90 else 14.85, -0.05), 0.15, sym=True)
    slot(l, fspot(98, 14.9, -0.05), 0.24, 0.05, sym=True)
    # under it a gunmetal rail
    r = front_([(40, 12.3, 1), (56, 13.0), (72, 13.9), (90, 14.4), (110, 14.45), (128, 14.4), (146, 14.2, 1), (146, 12.6, 1), (126, 13.0), (108, 13.0), (90, 12.8), (74, 12.2), (58, 11.4), (40, 10.6, 1)], full=False)
    l = shell(p, r, "coat3", -0.42, 0.42, (0.15, 0.11), pad=0.3, sym=True)
    # pelvis plate
    q = front_([(0, 13.7), (1.3, 13.75), (2.7, 14.35), (3.9, 15.1, 1), (4.8, 14.5, 1), (4.25, 12.9), (3.4, 11.2), (2.6, 9.5), (2.08, 8.1), (1.78, 7.0), (1.5, 6.35), (0.9, 5.98), (0, 5.9)], "pelvis")
    l = shell(p, q, "coat", 0.2, 0.66, (0.22, 0.16), pad=0.35)
    hair(l, fline([(0, 12.2), (1.5, 12.35), (2.75, 12.9)], 0.2, "pelvis"), sym=True)
    st = front_([(4.32, 14.05, 1), (3.82, 12.9), (3.0, 11.2), (2.24, 9.6), (1.86, 8.5, 1), (2.02, 9.8), (2.5, 11.3), (3.12, 12.75), (3.62, 13.8, 1)], "pelvis", full=False)
    streak(l, st, 0.2, sym=True)
    pin(p, l, fspot(3.5, 14.45, 0.2, "pelvis"), 0.17, sym=True)
    slot(l, fspot(1.0, 13.05, 0.2, "pelvis"), 0.26, 0.05, sym=True)
    # tail plate
    q = rear_([(0, 13.7), (0.9, 13.9), (2.0, 14.7), (3.3, 15.3, 1), (3.6, 14.2), (3.1, 12.4), (2.5, 10.2), (1.85, 8.0), (1.25, 6.3), (0.7, 5.5), (0, 5.3)], "back")
    l = shell(p, q, "mark", 0.05, 0.5, (0.22, 0.16), pad=0.35)
    st = rear_([(2.75, 14.7, 1), (3.15, 14.1), (2.65, 12.2), (2.05, 10.2), (1.55, 8.4, 1), (1.75, 10.4), (2.15, 12.4)], "back", full=False)
    streak(l, st, 0.05, sym=True)
    g = rear_([(0, 12.7), (0.17, 12.4), *((0.17, z) for z in range(12, 7, -1)), (0.17, 7.6), (0, 7.3)], "back")
    l.press(near(g.f, g.lo - 1, g.hi + 1), 0.13, 0.05, paint="void")
    pin(p, l, rspot(1.5, 13.6, 0.05, "back"), 0.15, sym=True)
    return p


def hanger(side):
    """The hip joint: a big pivot disc, and a red plate over the seat."""
    p = Part("hanger", (1.4, -3.4, 4.0), (8.6, 7.4, 13.4), 0.034, {"spine1": 0.5, "mid_hip_L": 0.5})
    g = Frame((6.75, HIP[1], HIP[2]), (1, 0, 0.03), (0, 0, 1))
    a = p.layer(drum(g, 1.75, -1.6, 0.16, taper=0.12), "coat3", 0.04)
    a.press(plane(g, 2).disc((0, 0), 1.5).ring(0.035), 0.09)
    b = p.layer(drum(g, 1.26, -0.4, 0.38, taper=0.06), "accent", 0.03)
    b.press(plane(g, 2).disc((0, 0), 1.02), 0.13, 0.05)
    e = p.layer(drum(g, 0.86, -0.4, 0.4, taper=0.1), "metal", 0.04)
    e.press(plane(g, 2).disc((0, 0), 0.56).ring(0.035), 0.09)
    e.press(plane(g, 2).disc((0, 0), 0.2), 0.14, paint="void")
    for i in range(8):
        w = np.radians(45 * i + 22)
        a.press(plane(g, 2).disc((1.62 * np.cos(w), 1.62 * np.sin(w)), 0.07), 0.12, paint="void")
    q = rear_([(3.55, 12.55, 1), (4.6, 12.6), (5.65, 12.2, 1), (6.1, 10.4), (6.05, 8.3, 1), (5.4, 6.4), (4.5, 5.0, 1), (3.35, 5.15, 1), (2.7, 7.0), (2.75, 9.6)], full=False)
    l = shell(p, q, "coat", 0.16, 0.55, (0.22, 0.15), pad=0.35)
    hair(l, rline([(2.9, 10.3), (4.1, 10.0), (5.95, 10.6)], 0.16))
    for x, z in ((4.5, 11.8), (3.75, 5.75)):
        pin(p, l, rspot(x, z, 0.16), 0.16)
    return p


# ---- arms --------------------------------------------------------------------------------------------------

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
        k = np.where((s >= 0.55).any(1), (s >= 0.55).argmax(1), len(t) - 1)
        return np.where(d @ CAP.w > -0.15, 0.3 * np.maximum(t[k], 2.75) + 0.7 * 3.25, 3.25)

    return harmonics(c, target, lambda d: np.clip(0.3 + (d @ CAP.w), 0.05, 1), degree=5, calm=3e-6, even=False)


class Wide(Cap):
    """The cap's chart with its drawing a little enlarged."""

    BY = 1.09

    def shape(self, points, *a, **k):
        return super().shape([(q[0] * self.BY, q[1] * self.BY, *q[2:]) for q in points], *a, **k)

    def path(self, points, *a, **k):
        return super().path([(q[0] * self.BY, q[1] * self.BY, *q[2:]) for q in points], *a, **k)

    def spot(self, a, b, *r, **k):
        return super().spot(a * self.BY, b * self.BY, *r, **k)


def pauldron(side):
    """Three shells that run over one another: a bridge towards the neck, a round cap with a pivot, a lip over the arm. Cyan on the left."""
    p = Part("pauldron", (3.0, -4.6, 18.4), (13.4, 7.6, 31.4), 0.034, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    main, under = ("accent", "accent") if side == "L" else ("coat", "coat")
    v = Wide(shoulder(), CAP)
    lining = v.shape([(0, 3.3), (1.8, 3.1), (2.9, 2.2), (3.3, 0.5), (3.05, -1.4), (2.35, -2.2), (1.15, -2.3), (0, -2.35), (-1.1, -2.45), (-2.25, -2.6), (-2.95, -1.9), (-3.3, 0.5), (-2.9, 2.2), (-1.8, 3.1)])
    p.layer(near(shoulder().between(-0.75, -0.4) & lining.f, lining.lo - 1.2, lining.hi + 1), "leather", 0.06)
    lip = v.shape([(-3.3, -0.2, 1), (3.35, -0.2, 1), (3.3, -1.5), (2.6, -2.45, 1), (1.2, -2.55), (0, -2.62), (-1.2, -2.72), (-2.6, -2.75, 1), (-3.25, -1.7)])
    l = shell(p, lip, "mark", -0.14, 0.38, (0.17, 0.12), pad=None)
    for k in (1, -1):
        pin(p, l, v.spot(2.3 * k, -2.0, -0.14, -U.w), 0.13)
    slot(l, v.spot(0, -2.05, -0.14, -U.w), 0.22, 0.05)
    bridge = v.shape([(-2.6, 3.0, 1), (-1.4, 3.55), (0, 3.75), (1.4, 3.55), (2.6, 3.0, 1), (3.35, 1.9), (3.55, 0.6, 1), (3.0, 0.3), (2.6, 0.8), (1.5, 1.7), (0, 2.0), (-1.5, 1.7), (-2.6, 0.8), (-3.0, 0.3), (-3.55, 0.6, 1), (-3.35, 1.9)])
    l = shell(p, bridge, under, -0.1, 0.38, (0.18, 0.12), pad=None)
    for k in (1, -1):
        pin(p, l, v.spot(3.0 * k, 1.25, -0.1, -U.w), 0.17)
    cap = v.shape([(0, 2.5), (1.4, 2.25), (2.45, 1.5), (2.95, 0.4), (2.95, -0.7, 1), (2.3, -1.35), (1.2, -1.7), (0, -1.8), (-1.2, -1.75), (-2.3, -1.5), (-2.95, -0.85, 1), (-2.95, 0.4), (-2.45, 1.5), (-1.4, 2.25)])
    l = shell(p, cap, main, 0.16, 0.48, (0.22, 0.15), pad=None)
    hair(l, v.path([(0, 2.45), (0, 0.72)], 0.16))
    st = v.shape([(-2.62, 0.55, 1), (-2.55, -0.35), (-1.9, -0.9), (-0.6, -1.15), (0.9, -1.05), (2.2, -0.62), (2.72, 0.05, 1), (2.0, -0.2), (0.9, -0.5), (-0.6, -0.58), (-1.8, -0.35)])
    streak(l, st, 0.16)
    g = v.spot(0, 0.35, 0.16, -U.w)
    k = p.layer(drum(g, 0.42, -0.4, 0.05), "steel", 0.03)
    l.press(plane(g, 0.6).disc((0, 0), 0.52), 0.12, 0.04, detail=False)
    k.press(plane(g, 0.6).disc((0, 0), 0.17), 0.1, paint="void")
    return p


@lru_cache(None)
def upper():
    return sleeve(U, 1.0, 11.5, {1.0: 0.42, 3.0: 0.36, 6.0: {0: 0.42, 90: 0.55, 180: 0.5, 270: 0.3}, 9.0: {0: 0.4, 90: 0.5, 180: 0.5, 270: 0.3}, 11: 0.5}, soft=0.8, waves=3)


def armband(side):
    """The upper arm's shell in two blades with a dark gap between them, and the stem that carries the elbow."""
    p = Part("armband", (7.0, -3.8, 13.0), (17.6, 6.8, 26.4), 0.034, {"upperarm_L": 1})
    s = upper()
    v = View(s, "turn", 100, 1.9)
    q = v.shape([(56, 3.2, 1), (95, 3.3), (140, 3.4), (184, 3.7), (214, 4.6, 1), (218, 6.6), (204, 8.2), (172, 9.4), (142, 10.6, 1), (112, 10.9), (92, 10.2, 1), (78, 8.4), (62, 6.6), (54, 5.0)])
    l = shell(p, q, "coat", 0.05, 0.42, (0.2, 0.13), pad=0.35)
    hair(l, v.path([(186, 3.9), (160, 5.8), (128, 7.6), (96, 9.4)], 0.05))
    for a, t in ((118, 10.1), (118, 9.3), (118, 4.2)):
        pin(p, l, v.spot(a, t, 0.05, -U.w), 0.13)
    w = View(s, "turn", 10, 1.9)
    q = w.shape([(-38, 4.4, 1), (0, 3.4), (34, 3.0), (46, 3.4, 1), (46, 5.2), (54, 7.0), (68, 8.9), (76, 10.2, 1), (52, 11.0), (30, 11.2, 1), (6, 9.8), (-20, 8.0), (-40, 6.4)])
    l = shell(p, q, "coat", 0.0, 0.42, (0.2, 0.13), pad=0.35)
    pin(p, l, w.spot(30, 3.9, 0.0, -U.w), 0.14)
    hair(l, w.path([(-30, 5.6), (0, 6.2), (30, 8.0), (52, 10.8)], 0.0))
    # stem
    f = Frame(U.axis(9.9), U.w, U.ray(95))
    l = p.layer(drum(f, 1.22, -1.4, 1.15), "rubber", 0.05)
    l.press(near(Field(lambda *q: cp.abs(((U.along()(*q) - 9.1) / 0.6) % 1 - 0.5) * 0.6 - 0.085), p.lo, p.hi), 0.14, 0.1, detail=False)
    return p


def elbow(side):
    """The joint: a ribbed barrel between two gunmetal discs, a silver capsule over the point of the elbow."""
    p = Part("elbow", (10.8, -2.6, 13.2), (19.0, 5.6, 21.6), 0.034, {"mid_elbow_L": 1})
    f = Frame(A.axis(-0.1), A.ray(95), -A.w)
    l = p.layer(drum(f, 1.36, -1.44, 1.4), "rubber", 0.05)
    l.press(Field(lambda *q: (lambda a, b, c: cp.abs(((c - 0.02) / 0.74) % 1 - 0.5) * 0.74 - 0.1)(*f.local(*q))), 0.15, 0.09)
    for s, h in ((1, 1.4), (-1, 1.44)):
        g = Frame(f.point(0, 0, s * h), f.w * s, f.u)
        a = p.layer(drum(g, 1.3, -0.42, 0.2, taper=0.1), "coat3", 0.03)
        a.press(plane(g, 1).disc((0, 0), 1.12).ring(0.03), 0.08)
        k = p.layer(drum(g, 0.98, -0.3, 0.34, taper=0.08), "steel", 0.03)
        k.press(plane(g, 1).disc((0, 0), 0.74), 0.12, 0.05)
        k = p.layer(drum(g, 0.6, -0.3, 0.36, taper=0.1), "coat3", 0.04)
        k.press(plane(g, 1).disc((0, 0), 0.16), 0.14, paint="void")
    return p


@lru_cache(None)
def fore():
    return drawn(A, {-2.6: {0: 1.6, 90: 1.95, 180: 1.7, 270: 1.5}, -0.5: {0: 1.72, 48: 1.95, 95: 2.0, 142: 2.0, 180: 1.82, 270: 1.6}, 1.5: {0: 1.86, 48: 2.02, 95: 2.0, 142: 2.04, 180: 1.95, 270: 1.72}, 3.2: {0: 1.84, 90: 1.95, 180: 1.92, 270: 1.68},
                     5.2: {0: 1.64, 90: 1.76, 180: 1.7, 270: 1.5}, 7.2: {0: 1.4, 90: 1.48, 180: 1.44, 270: 1.3}, 9.0: {0: 1.34, 90: 1.4, 180: 1.38, 270: 1.24}, 10.4: {0: 1.5, 90: 1.56, 180: 1.52, 270: 1.38}}, -2.6, 10.6)


def bracer(side):
    """A forearm shell that rises to a point beside the elbow, parted by one long swept gap; cyan on the left arm, red on the right."""
    p = Part("bracer", (10.8, -5.0, 6.0), (24.6, 5.6, 21.6), 0.034, {"forearm_L": 1})
    main = "accent" if side == "L" else "coat"
    s = fore()
    v = View(s, "turn", 100, 1.75)
    out_ = v.shape([(100, -1.3, 1), (82, -0.5), (64, 0.6), (54, 1.6, 1), (62, 3.4), (76, 5.2), (82, 7.0), (76, 8.8), (70, 9.4, 1), (100, 9.9, 1), (134, 9.55), (172, 9.3), (214, 9.1, 1), (224, 7.2), (228, 4.6), (222, 2.6, 1), (200, 2.0), (168, 1.6), (138, 0.6), (118, -0.5)])
    l = shell(p, out_, main, 0.14, 0.46, (0.2, 0.14), pad=0.35)
    hair(l, v.path([(216, 3.0), (186, 3.6), (156, 5.0), (138, 7.0), (132, 9.45)], 0.14))
    st = v.shape([(108, 0.6, 1), (122, 2.2), (124, 4.2), (114, 6.4), (100, 8.6, 1), (102, 6.4), (106, 4.2), (106, 2.2)])
    streak(l, st, 0.14)
    for a, t in ((100, -0.4), (206, 3.0), (204, 8.6), (100, 9.2)):
        pin(p, l, v.spot(a, t, 0.14, -A.w), 0.14)
    w = View(s, "turn", 0, 1.75)
    in_ = w.shape([(-46, 2.6, 1), (-14, 1.7), (24, 1.4), (46, 1.5, 1), (54, 3.4), (68, 5.2), (74, 7.0), (68, 8.8), (61, 9.35, 1), (20, 9.15), (-36, 9.0, 1), (-44, 7.2), (-50, 4.6)])
    l = shell(p, in_, main, 0.02, 0.42, (0.2, 0.14), pad=0.35)
    pin(p, l, w.spot(-26, 3.0, 0.02, -A.w), 0.13)
    pin(p, l, w.spot(30, 8.7, 0.02, -A.w), 0.13)
    # inside of the arm: a gunmetal panel with vents
    i_ = View(s, "turn", 270, 1.6)
    q = i_.shape([(236, 2.4, 1), (270, 1.9), (306, 2.4, 1), (308, 5.0), (314, 8.6, 1), (270, 9.0), (226, 8.8, 1), (232, 5.0)])
    l = shell(p, q, "coat3", -0.1, 0.36, (0.15, 0.1), pad=0.3)
    for t in (3.2, 3.6, 4.0):
        l.press(i_.shape([(252, t, 1), (288, t, 1), (288, t + 0.13, 1), (252, t + 0.13, 1)]).f, 0.14, 0.04, paint="void")
    # ring at the wrist
    l = p.layer(near(s.between(-0.55, -0.12) & A.between(8.3, 10.0), (17, -4, 6), (24, 3, 13)), "coat3", 0.05)
    l.press(near(Field(lambda *k: cp.abs(A.along()(*k) - 9.75) - 0.045), (17, -4, 6), (24, 3, 13)), 0.1, 0.05)
    return p


# ---- legs --------------------------------------------------------------------------------------------------

INNER = lambda p: 0.2 - p[:, 0]
HINGE = np.array((0.12, 0.35, 0))  # the discs' line from the knee joint
HUB, HUB_R, HIP_R = KNEE + HINGE, 2.02, 1.95
HIP = np.array((0, 1.0, 9.3))


@lru_cache(None)
def thigh_skin():
    return sleeve(T, -3.0, 17.6, {-3.0: 0.35, -0.5: 0.35, 2.5: {0: 0.5, 60: 0.4, 90: 0.3, 180: 0.3, 270: 0.35}, 6: {0: 0.5, 90: 0.42, 180: 0.42, 270: 0.35}, 10: {0: 0.48, 90: 0.55, 180: 0.55, 270: 0.4}, 14: {0: 0.55, 90: 0.7, 180: 0.7, 270: 0.5}, 17.6: {0: 0.72, 90: 0.72, 180: 0.66, 270: 0.62}}, soft=1.0, waves=3, along=1.6, clip=INNER)


def thigh(side):
    """A shell over the front and outside that ends in two prongs beside the knee, one behind it, a dark channel with a strut between them."""
    p = Part("thigh", (0.3, -6.4, -10.6), (10.6, 7.6, 12.4), 0.04, {"upperleg_L": 1})
    s = thigh_skin()
    v = View(s, "turn", 20, 3.3)
    q = v.shape([(116, 1.0, 1), (78, -1.9, 1), (62, -1.5), (48, -0.2), (32, 1.9), (10, 4.2), (-18, 6.4), (-44, 8.6), (-66, 10.9), (-80, 13.4), (-92, 16.6, 1), (-78, 17.1), (-66, 16.4, 1), (-48, 14.5), (-24, 13.3), (0, 13.0), (24, 13.3), (48, 14.5), (66, 16.4, 1), (84, 17.3), (106, 16.6, 1), (109, 14.2), (108, 11.4), (102, 8.2), (100, 5.6), (106, 3.4)])
    free = clear_of(HIP, HIP_R) & clear_of(HUB, HUB_R)
    l = shell(p, q, "coat", 0.0, 0.5, (0.22, 0.15), pad=0.4, cut=free)
    hug(l, HIP, HIP_R)
    hug(l, HUB, HUB_R)
    st = v.shape([(66, -0.6, 1), (48, 2.6), (40, 6.0), (42, 9.4), (52, 12.2), (68, 14.9, 1), (62, 12.0), (58, 9.4), (57, 6.0), (62, 3.0)])
    streak(l, st, 0.0)
    hair(l, v.path([(41, 9.4), (24, 10.6), (8, 11.9), (0, 13.0)], 0.0))
    hair(l, v.path([(-50, 9.2), (-40, 11.6), (-46, 14.3)], 0.0))
    hair(l, v.path([(100, 5.6), (80, 6.4), (57, 7.6)], 0.0))
    for a, t in ((92, 14.6), (-78, 14.7), (56, 0.2), (12, 5.0)):
        pin(p, l, v.spot(a, t, 0.0, -T.w), 0.17)
    slot(l, v.spot(20, 11.7, 0.0, -T.w), 0.05, 0.26, 20)
    # a bright arch in the notch over the knee
    k = View(s, "turn", 0, 3.3).shape([(-32, 13.2, 1), (32, 13.2, 1), (38, 14.6, 1), (18, 14.3), (0, 14.2), (-18, 14.3), (-38, 14.6, 1)])
    l = shell(p, k, "metal", -0.35, 0.4, (0.15, 0.1), pad=None)
    # behind
    r = View(s, "turn", 176, 3.3)
    q = r.shape([(128, 1.9, 1), (143, 1.6), (156, 2.6), (174, 4.5), (200, 7.0), (226, 9.4), (244, 11.8, 1), (250, 14.0), (254, 16.4, 1), (240, 16.6, 1), (218, 14.7), (196, 13.7), (180, 13.5), (164, 13.7), (142, 14.7), (128, 16.4, 1), (118, 16.4, 1), (120, 14.0), (121, 11.0), (125, 8.0), (127, 5.0)])
    l = shell(p, q, "coat", -0.04, 0.48, (0.22, 0.15), pad=0.4, cut=free)
    hug(l, HIP, HIP_R)
    hug(l, HUB, HUB_R)
    st = r.shape([(138, 3.0, 1), (149, 6.0), (149, 9.2), (140, 12.0), (129, 14.4, 1), (133, 11.6), (137, 9.0), (137, 6.0)])
    streak(l, st, -0.04)
    hair(l, r.path([(180, 5.6), (182, 10.0), (180, 13.4)], -0.04))
    for a, t in ((232, 12.0), (158, 3.8)):
        pin(p, l, r.spot(a, t, -0.04, -T.w), 0.15)
    # strut in the channel
    at = lambda a, t, d: s.point(a, t, d)[0]
    piston(p, at(114, 3.4, -0.35), at(114, 12.4, -0.4), 0.3, 0.55, ends=False)
    return p




def poleyn(side):
    """The hinge's core: a drum about the knee's axis with ribs across it, so no angle of the leg shows a gap."""
    p = Part("poleyn", (2.4, -3.8, -12.0), (9.6, 4.8, -4.6), 0.042, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - 2.45, c - (2.2, 3, 3), c + (2.2, 3, 3)) & wide(1.7), "rubber", 0.1)
    for a in range(-168, 181, 24):
        l.press(Field(lambda *q, a=a: cp.abs((turn(*q) - a + 180) % 360 - 180) / 22 - 0.06) & wide(1.5), 0.17, 0.13, detail=False)
    # the middle leaf of the hinge
    l = p.layer(Field(lambda x, y, z: cp.maximum(cp.abs(x - c[0]) - 0.42, out(x, y, z) - 2.62), c - (0.6, 3, 3), c + (0.6, 3, 3)), "coat3", 0.06)
    for a in range(0, 360, 45):
        l.press(Field(lambda *q, a=a: cp.maximum(cp.abs((turn(*q) - a + 180) % 360 - 180) / 22 - 0.07, cp.abs(q[0] - c[0]) - 0.2)), 0.12, 0.05, paint="void")
    return p


def knee(side):
    """A cut silver cap over the joint and a stepped disc on either side of it."""
    p = Part("knee", (1.4, -5.2, -13), (10.4, 6.2, -3.4), 0.034, {"mid_knee_L": 1})
    c0 = KNEE + HINGE
    # the cap: rings of eight corners bent round the joint
    def ring(k, r, tall=1.0):
        out = []
        for x, a in ((0.62, 46), (1.12, 30), (1.3, 4), (0.95, -38), (0.5, -50), (-0.5, -50), (-0.95, -38), (-1.3, 4), (-1.12, 30), (-0.62, 46)):
            t = np.radians(a * tall)
            out.append(c0 + (x * k, -r * np.cos(t), r * np.sin(t)))
        return out

    rings = [ring(0.96, 2.6), ring(1.0, 2.85), ring(1.0, 3.12), ring(0.84, 3.36, 0.9), ring(0.5, 3.56, 0.72)]
    l = p.layer(stacked(rings), "metal", 0.03)
    for z, w in ((1.55, 0.2), (-1.75, 0.16)):
        slot(l, l.on(c0 + (0, -6, z), (0, 1, 0)), w, 0.055)
    for m in (1, -1):
        g = Frame(c0 + (m * 1.72, 0.05, 0), (m, 0, 0))
        a = p.layer(drum(g, 1.85, -0.7, 0.3, taper=0.1), "coat3", 0.035)
        a.press(plane(g, 2).disc((0, 0), 1.6).ring(0.035), 0.09)
        b = p.layer(drum(g, 1.34, -0.4, 0.46, taper=0.06), "steel", 0.03)
        b.press(plane(g, 2).disc((0, 0), 1.08), 0.13, 0.05)
        e = p.layer(drum(g, 0.92, -0.4, 0.48, taper=0.12), "coat3", 0.04)
        e.press(plane(g, 2).disc((0, 0), 0.6).ring(0.035), 0.09)
        e.press(plane(g, 2).disc((0, 0), 0.2), 0.16, paint="void")
        for i in range(6):
            w = np.radians(60 * i)
            a.press(plane(g, 2).disc((1.47 * np.cos(w), 1.47 * np.sin(w)), 0.06), 0.12, paint="void")
    return p


@lru_cache(None)
def shin_skin():
    q = {-2.2: (2.45, 2.35, 2.1, 2.2), 0: (2.6, 2.58, 2.5, 2.35), 2.5: (2.6, 2.84, 2.92, 2.5), 5: (2.44, 2.84, 3.1, 2.5), 7.5: (2.14, 2.5, 2.74, 2.22), 10: (1.86, 2.04, 2.16, 1.88), 12.2: (1.74, 1.78, 1.84, 1.7), 14.2: (1.86, 1.82, 1.9, 1.74), 16: (2.2, 2.02, 2.2, 1.94), 17.2: (2.55, 2.22, 2.45, 2.14)}
    return drawn(S, {t: dict(zip((0, 90, 180, 270), r)) for t, r in q.items()}, -2.2, 17.2)


def greave(side):
    """The shin: a shell with a deep V under the knee, prongs beside its hinge and beside the ankle's; a silver arch over the instep."""
    p = Part("greave", (2.4, -4.6, -25.6), (11.8, 7.8, -5.2), 0.038, {"lowerleg_L": 1})
    s = shin_skin()
    v = View(s, "turn", 0, 2.5)
    # insert in the V, a bright edge round it
    k = v.shape([(-44, 0.9, 1), (0, 1.2), (44, 0.9, 1), (30, 3.0), (12, 5.0), (0, 5.8, 1), (-12, 5.0), (-30, 3.0)])
    l = shell(p, k, "coat3", -0.3, 0.42, (0.16, 0.12), pad=0.3)
    slot(l, v.spot(0, 2.9, -0.3, -S.w), 0.05, 0.3)
    for t in (3.9, 4.25, 4.6):
        l.press(v.shape([(-7, t, 1), (7, t, 1), (7, t + 0.13, 1), (-7, t + 0.13, 1)]).f, 0.12, 0.04, paint="void")
    q = v.shape([(0, 5.0, 1), (14, 3.8), (30, 2.0), (44, 0.4), (56, -0.7, 1), (74, -0.9), (90, 0.2, 1), (112, 1.6), (124, 2.6, 1), (112, 4.4), (103, 6.4), (100, 8.4), (103, 10.6), (110, 12.4), (112, 13.8, 1), (106, 15.0), (94, 15.7, 1), (78, 15.6, 1), (54, 15.0), (28, 14.6), (0, 14.4),
                 (-28, 14.6), (-54, 15.0), (-78, 15.6, 1), (-94, 15.7, 1), (-106, 15.0), (-112, 13.8, 1), (-112, 10.6), (-114, 6.4), (-124, 2.6, 1), (-112, 1.6), (-90, 0.2, 1), (-74, -0.9), (-56, -0.7, 1), (-44, 0.4), (-30, 2.0), (-14, 3.8)])
    notch = v.shape([(-43, 0.5, 1), (43, 0.5, 1), (30, 2.6), (14, 4.6), (0, 5.9, 1), (-14, 4.6), (-30, 2.6)])
    p.layer(near(s.between(-0.25, -0.09) & q.f.grow(0.075) & notch.f, notch.lo - 0.5, notch.hi + 0.5), "metal", 0.025)
    l = shell(p, q, "coat", 0.04, 0.5, (0.22, 0.15), pad=0.4, cut=clear_of(HUB, HUB_R))
    hug(l, HUB, HUB_R)
    st = v.shape([(108, 2.6, 1), (88, 4.0), (66, 6.4), (48, 9.2), (38, 12.2, 1), (56, 9.6), (78, 7.0), (98, 5.0), (110, 4.0, 1)])
    streak(l, st, 0.04)
    hair(l, v.path([(52, 1.6), (30, 5.0), (14, 8.0), (18, 11.0), (40, 13.2), (70, 15.2)], 0.04))
    hair(l, v.path([(-52, 1.6), (-38, 4.4), (-26, 8.0), (-34, 11.6), (-62, 15.0)], 0.04))
    for k in (1, -1):
        pin(p, l, v.spot(66 * k, 2.4, 0.04, -S.w), 0.17)
        pin(p, l, v.spot(90 * k, 14.7, 0.04, -S.w), 0.16)
    slot(l, v.spot(0, 5.9, 0.04, -S.w), 0.05, 0.24)
    # arch over the instep
    k = v.shape([(-52, 14.9, 1), (-26, 14.2), (0, 14.0), (26, 14.2), (52, 14.9, 1), (58, 15.9, 1), (28, 15.3), (0, 15.1), (-28, 15.3), (-58, 15.9, 1)])
    l = shell(p, k, "metal", -0.28, 0.36, (0.16, 0.11), pad=None)
    return p


def calf(side):
    """The shell behind the leg, parted down the middle; between it and the shin a dark window outside."""
    p = Part("calf", (2.4, -2.6, -25.0), (12.0, 8.6, -7.0), 0.038, {"lowerleg_L": 1})
    s = shin_skin()
    v = View(s, "turn", 180, 2.5)
    q = v.shape([(128, 2.2, 1), (152, 1.6), (180, 1.9), (208, 1.6), (232, 2.2, 1), (242, 6.4), (244, 10.6), (243, 13.8, 1), (228, 14.6), (206, 14.2, 1), (194, 13.0), (180, 12.6), (166, 13.0), (154, 14.2, 1), (132, 14.6), (117, 13.8, 1), (122, 12.4, 1), (138, 10.4), (142, 8.2), (134, 6.2, 1), (118, 4.6, 1)])
    l = shell(p, q, "coat", 0.0, 0.48, (0.22, 0.15), pad=0.4, cut=clear_of(HUB, HUB_R))
    hair(l, v.path([(180, 1.9), (180, 12.6)], 0.0), 0.032)
    hair(l, v.path([(130, 2.6), (156, 3.6), (180, 5.4), (204, 3.6), (230, 2.6)], 0.0))
    st = v.shape([(126, 4.2, 1), (146, 6.0), (158, 8.2), (164, 10.6), (164, 12.2, 1), (152, 10.4), (146, 8.0), (136, 5.8)])
    streak(l, st, 0.0)
    for a in (128, 232):
        pin(p, l, v.spot(a, 13.6, 0.0, -S.w), 0.15)
    slot(l, v.spot(180, 2.7, 0.0, -S.w), 0.26, 0.055)
    # the window: cables on a dark floor
    m = View(s, "turn", 118, 2.5)
    e = m.shape([(118, 4.6), (102, 6.4), (100, 8.4), (103, 10.6), (120, 12.6), (138, 10.4), (142, 8.2), (134, 6.2)])
    p.layer(near(s.between(-0.75, -0.5) & e.f.grow(0.1), e.lo - 1, e.hi + 0.6), "rubber", 0.04)
    for a in (110, 119, 128):
        k = m.path([(a, 4.4), (a, 12.6)], -0.42)
        p.layer(near(polyseg(k, 0.15) & e.f.grow(0.12), k.min(0) - 0.3, k.max(0) + 0.3), "steel" if a == 119 else "leather", 0.0)
    return p


def ankle(side):
    """The ankle: a disc on either side in a gunmetal fork, a silver ram behind the heel."""
    p = Part("ankle", (4.0, -3.6, -26.0), (13.4, 8.8, -18.6), 0.038, {"lowerleg_L": 1})
    for m in (1, -1):
        g = Frame(shoe(0.04 + 1.54 * m, 0.25, 4.45), SHOE.v * m, SHOE.u + SHOE.w * 0.12)
        top = 2.1 if m < 0 else 1.5
        p.layer(slab(g, bow([(-0.6, top, 1), (0.6, top, 1), (0.95, 0.4), (0.8, -0.7), (0, -1.1), (-0.8, -0.7), (-0.95, 0.4)]), -0.55, 0.2), "coat3", 0.05)
        l = p.layer(drum(g, 1.0, -0.3, 0.42, taper=0.08), "steel", 0.035)
        l.press(plane(g, 1).disc((0, 0), 0.76), 0.12, 0.05)
        l = p.layer(drum(g, 0.62, -0.3, 0.44, taper=0.1), "coat3", 0.05)
        l.press(plane(g, 1).disc((0, 0), 0.17), 0.13, paint="void")
    top, low = s_at(180, 12.4, -0.62), s_at(180, 16.6, -0.75)
    d = (low - top) / np.linalg.norm(low - top)
    f = Frame(top, d, (1, 0, 0))
    l = p.layer(drum(f, 0.68, 0.6, 2.7), "metal", 0.05)
    for w in (0.95, 2.35):
        l.press(near(Field(lambda *q, w=w: cp.abs(f.local(*q)[2] - w) - 0.05), p.lo, p.hi), 0.1, 0.05, detail=False)
    p.layer(drum(f, 0.42, -0.2, 3.9), "steel", 0.0)
    return p


def s_at(a, t, lift):
    return shin_skin().point(a, t, lift)[0]


def gaiter(side):
    """Closed bellows from the shin into the boot; its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.8, -3.4, -25.8), (13, 8, -20.2), 0.04, SOCK)
    l = p.layer(sock(shin_skin()), "rubber", 0.06)
    for h in np.arange(2.5, 7.4, 0.62):
        l.press(Field(lambda *q, h=h: cp.abs(sock_height(*q) - h) - 0.09), 0.16, 0.22, detail=False)
    return p


def sabaton(front_half):
    """A flat, sturdy boot: red plates over a gunmetal frame on a thick sole with a guard round the toe and the heel.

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
        # sole: rubber lugs under a gunmetal welt
        base = S_([(-2.75, 0.12, 1), (0.9, 0.12, 1), (1.2, 0.4), (2.5, 0.4), (2.9, 0.12, 1), (6.2, 0.12), (7.6, 0.4), (8.8, 0.85, 1), (8.8, 1.1, 1), (4, 0.68), (-2.75, 0.68, 1)])
        foot_ = Field(lambda *q: rim(*q) + 0.4 * cp.clip(0.62 - SHOE.local(*q)[1], 0, 1))
        l = p.layer(foot_.grow(0.09 if front_half else 0.2) & base & cut, "rubber", 0.06)
        for w in np.arange(-1.6, 8.6, 1.3):
            if (4.6 < w < 6.7) if front_half else (w < 5.2):
                l.press(pl.line([(-3, w - 0.35), (0.05, w + 0.25), (3, w - 0.35)], 0.13) & below(-27.05), 0.15, 0.06)
        g = S_([(-4, 0.5, 1), (1.4, 0.54), (4, 0.5), (6.3, 0.5), (9.4, 0.85, 1), (9.4, 1.8, 1), (7.8, 1.5), (6.4, 1.02), (4, 0.98), (1, 1.06), (-1.0, 1.35), (-4, 1.8, 1)])
        l = p.layer(rim.grow(0.13 if front_half else 0.24) & g & cut & (last(0.22) if front_half else last(0.34)), "coat3", 0.05)
        l.press(~g.grow(-0.09), 0.1, 0.13, detail=False)
        # upper
        edge = S_([(-4, 0.75, 1), (10, 0.6, 1), (10, 5.75, 1), (2.2, 5.75, 1), (1.95, 5.1), (1.6, 4.3), (1.05, 3.6), (0.3, 3.35), (-0.7, 3.8), (-1.6, 4.55), (-4, 4.7, 1)])
        up = last(-0.2 if front_half else -0.04) & edge & cut & rim.grow(0.24 + thin)
        if not front_half:  # hollow round the ankle, so that a stretched foot opens a dark gap and not a flat lid
            up = up - (last(-0.42) & S_([(-4, 3.3, 1), (-1.5, 3.2), (-0.6, 2.6), (0.3, 2.3), (1.2, 2.4), (2.0, 3.0), (2.7, 4.0), (2.9, 9, 1), (-4, 9, 1)]))
        p.layer(up, "leather", 0.05)

        def lame(pts, grow, mat="coat", under=0.32, within=None, cut=cut):
            f = S_(pts) if within is None else S_(pts) & within
            l = p.layer((last(grow) - last(grow - under)) & f & rim.grow(0.4) & cut, mat, 0.04)
            l.press(~f.grow(-0.085), 0.1, 0.13, detail=False)
            return l

        if front_half:
            l = lame([(4.0, 0.92, 1), (6.4, 0.96), (7.8, 1.44), (9.5, 1.75, 1), (9.5, 6, 1), (4.0, 6, 1)], 0.0, cut=ahead(4.05))
            l.press(sv.line(bow([(9, 2.2), (7.3, 2.1), (6.1, 1.85), (5.55, 1.45), (5.35, 0.95)], False), 0.026), 0.1, paint="void")
            l.press(pl.line([(0.08, 5.0), (0.12, 7.0)], 0.026) & above(-26.3), 0.1, paint="void")
            return p
        # instep: a plate that laps over the toe cap, a tongue with a silver strap
        l = lame([(2.9, 0.9, 1), (5.08, 0.9, 1), (5.06, 1.5), (4.98, 2.2), (4.8, 3.0), (4.5, 4.2), (4.2, 6, 1), (2.9, 6, 1)], 0.27, under=0.21)
        l.press(sv.line(bow([(3.0, 2.8), (4.1, 2.15), (5.1, 1.85)], False), 0.026), 0.1, paint="void")
        slim = fv.poly(bow([(0.05, 6.1), (0.74, 5.8), (1.24, 4.95), (2.0, 4.2), (3.2, 3.7, 1), (3.2, 0, 1), (-3.1, 0, 1), (-3.1, 3.7, 1), (-1.9, 4.2), (-1.14, 4.95), (-0.64, 5.8)]))
        strap = fv.poly(bow([(0.05, 6.1), (0.72, 5.8), (1.12, 4.9), (1.5, 3.9), (2.0, 2.9), (3.0, 2.1, 1), (3.0, 0, 1), (-2.9, 0, 1), (-2.9, 2.1, 1), (-1.9, 2.9), (-1.4, 3.9), (-1.02, 4.9), (-0.62, 5.8)]))
        l = lame([(3.95, 1.0, 1), (3.85, 4.1), (3.6, 4.6), (3.3, 5.6, 1), (3.1, 6.6, 1), (1.5, 6.6, 1), (1.72, 5.3), (2.1, 4.1), (2.7, 2.7), (3.15, 1.0, 1)], 0.15, under=0.3, within=slim)
        l.press(pl.line([(0.05, 2.0), (0.05, 5.0)], 0.026) & above(-23.4), 0.1, paint="void")
        l = lame([(3.55, 4.65, 1), (3.2, 6.6, 1), (1.2, 6.6, 1), (1.55, 4.65, 1)], 0.42, "metal", 0.5, within=strap.grow(0.1))
        l.press(fv.rect((0.05, 5.0), 0.05, 0.2, 0.045) & ahead(1), 0.14, paint="void")
        # side: a gunmetal plate low down, the heel cup
        l = lame([(0.55, 0.95, 1), (4.7, 0.9, 1), (4.5, 1.5), (3.2, 1.8), (2.1, 2.3), (1.3, 2.95, 1), (0.7, 2.15)], 0.42, "coat3", under=0.38)
        l.press(sv.rect((2.35, 1.4), 0.5, 0.06, 0.055, -10), 0.14, 0.04, paint="void")
        l.press(sv.disc((1.2, 1.7), 0.13), 0.12, 0.05, paint="steel")
        l = lame([(-4, 1.6, 1), (-1.0, 1.25), (0.42, 1.0, 1), (0.52, 2.1), (0.1, 2.85), (-0.75, 3.4), (-1.45, 4.25), (-1.7, 4.65, 1), (-4, 4.8, 1)], 0.3, under=0.34)
        l.press(fv.line([(0.05, 1.0), (0.05, 5)], 0.026) & behind(-1), 0.1, paint="void")
        l = lame([(-4, 3.8, 1), (-1.2, 3.8), (-1.45, 4.35), (-1.7, 4.8, 1), (-4, 5.0, 1)], 0.42, "metal", 0.36)
        return p
    return make


# ---- garment -----------------------------------------------------------------------------------------------

def suit():
    """The frame under the shells: woven sleeves of cable along the limbs, bellows round every joint, smooth guards; no cloth."""
    from suit import Cloth, around, inside

    # suit.Loops picks the faces of neck and hands by where they lie and how they are weighted, while the texture
    # layout comes from the male body; both must yield the same corners. Take the order of the corners, the points above
    # the throat and the weights around the wrist from him; the points are slid back onto this body afterwards.
    from body import Body

    man, d = Body("male").data, B.data
    k = np.clip((d["v0"][:, 2:] - 29.5) / 0.6, 0, 1)
    d["v0"], d["lv0"], d["uv0"] = (d["v0"] * (1 - k) + man["v0"] * k).astype("f4"), man["lv0"], man["uv0"]
    hold = [i for i, n in enumerate(R.names) if n.startswith("Bone") or n in ("hand_L", "bip01 r hand")]
    a, b = (z["w0"][:, hold].sum(1) for z in (d, man))
    d["w0"] = np.where((((a > 0.02) & (a < 0.98)) | ((b > 0.02) & (b < 0.98)))[:, None], man["w0"], d["w0"])

    c = Cloth("suit")
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    leg = Field(lambda x, y, z: z - 9.4)
    where = lambda *b: Field(lambda x, y, z: cp.maximum(cp.maximum(cp.maximum(b[0] - x, x - b[1]), cp.maximum(b[2] - y, y - b[3])), cp.maximum(b[4] - z, z - b[5])))
    twice = lambda f: Field(lambda x, y, z: f(cp.abs(x), y, z))
    # the plates carry the outline: the frame keeps well under them, and the waist is that of a machine
    c.bulk(where(-5, 5, -9, 9, 28.7, 60), -1.6, 1.0)
    c.bulk(where(-2.6, 2.6, -5, 1.2, 27.2, 29.6), -0.75, 1.1)
    c.bulk(twice(where(1.6, 5.7, -9, -1.2, 18.6, 23.6)) - arm, -1.25, 1.6)
    c.bulk(where(-3.6, 3.6, -5, 2.6, 26.4, 29.8), -0.7, 1.1)  # inside the ring round the neck when the head turns
    c.bulk(twice(where(1.6, 4.7, 2.2, 9, 23.0, 29.0)), -0.75, 1.3)  # under the blades when a shoulder goes back
    c.bulk(where(-9, 9, -9, 9, 11.0, 19.4) - arm, -0.95, 2.0)
    c.bulk(twice(where(2.4, 9, -9, 9, 12.8, 19.0)) - arm, -0.45, 1.2)  # below the valleys of the bellows
    c.bulk(arm & around(A, A.length - 4.5, A.length - 1.0), -0.42, 1.0)  # inside the bracer when the hand bends
    c.bulk(twice(where(1.2, 7, -9, 0.5, 16.8, 20.4)) - arm, -0.4, 1.0)
    c.bulk(twice(where(3.8, 8, -5, 2.4, 18.4, 22.8)) - arm, -0.75, 1.4)
    c.bulk(twice(where(4.6, 12, -4.6, 4.6, 8.2, 13.6)) - arm, -0.5, 1.4)
    c.bulk(twice(where(4.4, 12, -5.5, 5.5, 3.5, 7.6)) - arm, -0.45, 1.8)
    c.bulk(twice(where(2.8, 8, 1.0, 7, 17.5, 22.8)) - arm, -0.5, 1.4)
    c.bulk(twice(where(3.9, 6.2, -4.6, 0.4, 21.5, 27)) - arm, -0.4, 1.2)
    c.bulk(arm & (around(U, 9.6, 14) | around(A, -1.5, 2.0)), -0.45, 1.3)
    c.bulk(arm & around(U, 3.5, 9.6), -0.42, 1.3)
    c.bulk(twice(where(1.0, 5.0, 3.0, 12, 4.5, 11.0)), -0.5, 1.6)
    c.bulk(leg & around(T, 3.5, 15.5), -0.3, 1.5)
    c.bulk(leg & inside(T, 9, T.length - 1.6, T.length + 3) | (leg & inside(S, 9, -2.2, 1.5)), -0.5, 1.2)
    c.bulk(where(-0.5, 0.5, 1.2, 12, 3.2, 8.4), 0.6, 1.4)
    c.bulk(where(-2.9, 2.9, -9, 0.0, 3.8, 12.0), -0.8, 1.5)  # the pelvis plate stands clear, on the male body too
    c.bulk(leg & inside(S, 9, 9.5, 30), -0.15, 1.5)
    c.bulk(Field(lambda x, y, z: z + 22.8), -0.6, 1.4)  # the foot stays inside the boot
    turn = lambda limb: Field(lambda *q: (lambda t, f, o: cp.degrees(cp.arctan2(o, f)))(*limb._polar(*q)))
    # trunk: ribs in the armpit, mesh over the shoulder blades, bellows at the throat
    c.ribs(twice(Field(lambda x, y, z: cp.maximum(cp.maximum(18.4 - z, z - 23.4), 3.6 - x))) - arm, Field(lambda x, y, z: z - 0.1 * cp.abs(y - 0.5)), 0.8, 0.2, 0.2, 0.7, "rubber", 0.95)
    yoke = twice(Field(lambda x, y, z: cp.maximum(23.6 - z, 1.6 - x))) - arm
    c.paint(yoke, "nylon").pebble(yoke, rear(), 0.34, 0.05)
    j = F.at("upperarm_L")
    ring_ = lambda x, y, z: cp.sqrt((cp.abs(x) - float(j[0])) ** 2 + (y - float(j[1])) ** 2 + (z - float(j[2])) ** 2)
    c.ribs(twice(Field(lambda x, y, z: cp.maximum(cp.abs(ring_(x, y, z) - 2.85) - 1.65, 22.8 - z))) - (arm & U.sector(200, 340)), Field(ring_), 0.8, 0.26, 0.15, 0.7, "rubber", 0.97)
    c.ribs(arm & around(U, -0.4, 3.0) & U.sector(200, 340), U.along(), 0.7, 0.2, 0.2, 0.7, "rubber", 0.97)
    c.ribs(Field(lambda x, y, z: cp.maximum(27.2 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.1 * y), 0.5, 0.15, 0.3, 0.7, "rubber")
    # arms: cables along the inside, bellows at the elbow
    cable = arm & around(U, 3.2, 9.0)
    c.ribs(cable, turn(U), 24.0, 0.2, 0.15, 0.55, "nylon", 0.97)
    for t in (3.4, 8.6):
        c.panel(arm & around(U, t - 0.28, t + 0.28), 0.1, 0.08, mat="coat3", stitch=False, smooth=1.0)
    c.ribs(arm & around(U, 9.1, U.length + 0.3), U.along(), 0.62, 0.22, 0.2, 0.7, "rubber", 0.97)
    c.ribs(arm & around(A, -0.4, 2.4), A.along(), 0.62, 0.22, 0.2, 0.7, "rubber", 0.97)
    # hips: cables over the crease, a mesh seat
    hip_ = twice(Field(lambda x, y, z: cp.maximum(cp.maximum(2.6 - z, z - 12.6), 0.9 - x))) - arm
    c.paint(hip_, "nylon").pebble(hip_, rear(), 0.34, 0.05)
    # thighs: a sleeve of cables from the belt down the inside of the leg, held by two clamps
    low = Field(lambda x, y, z: cp.maximum(z - 12.8, 0.25 - x)) - arm
    c.ribs((leg & around(T, 3.2, 14.4) & T.sector(196, 330)) | (low & around(T, -6, 4.2) & T.sector(268, 425)), turn(T), 12.0, 0.2, 0.2, 0.55, "rubber", 0.97)
    for t in (6.6, 10.6):
        c.panel(leg & around(T, t - 0.32, t + 0.32) & T.sector(170, 358), 0.12, 0.08, mat="coat3", stitch=False, smooth=1.0)
    c.ribs(leg & around(T, 13.6, T.length + 0.4), T.along(), 0.66, 0.22, 0.2, 0.7, "rubber", 0.97)
    c.ribs(leg & around(S, -0.6, 3.4), S.along(), 0.66, 0.22, 0.2, 0.7, "rubber", 0.97)
    c.ribs(leg & around(S, 13.0, 18), S.along(), 0.62, 0.18, 0.3, 0.7, "rubber", 0.97)
    return dye_hands(c, F, "nylon", "rubber")


PIECES = {"helmet": helmet, "collar": collar, "collar_neck": neck, "collar_neck_ram": rams, "chest": chest, "back": back, "abdomen": abdomen, **{f"abdomen_front{i}": front_lame(i) for i in range(3)}, **{f"abdomen_lame{i}": lame(i) for i in range(3)}, "abdomen_claw": claws, "belt": belt}
GLOVES = gloves(B, F, "rubber", "steel", "metal", "rubber", trim="accent", fine=True)


def hand(side):
    """The shared glove as a machine's hand: a turned gunmetal ring with a bright band at the wrist in place of collar and strap."""
    p = GLOVES["hand"](side)
    del p.layers[-1]  # the band
    wrist, _, along, out = axes(F)
    ax = unit(F.fore.w + along)
    t = dot(wrist, ax)
    band = lambda a, b: Field(lambda *q: cp.maximum(a - t(*q), t(*q) - b))
    skin = B.near(p.lo, p.hi)
    p.layers[-2].mat = "coat3"
    l = p.layer(skin.grow(0.33) & band(-0.62, -0.12), "steel", 0.05)
    l.press(band(-0.42, -0.32), 0.12, 0.05, detail=False)
    g = wrist - ax * 0.37
    for d in (1, -1):
        o = unit(d * (out - (out @ ax) * ax))
        far = next(r for r in np.arange(0.4, 2.5, 0.02) if B.at((g + o * r)[None], 0.0)[0] > 0.3)
        f = Frame(g + o * far, o, -ax)
        k = p.layer(drum(f, 0.3, -0.5, 0.12, taper=0.05), "coat3", 0.03)
        k.press(plane(f, 0.5).disc((0, 0), 0.11), 0.1, paint="void")
    return p


YIELDS = {"Back": ("back_fin",), "Wings": ("back_fin",), "Head": ("collar_neck", "collar_neck_ram")}
SIDED = {"back_fin": fin, "hanger": hanger, "pauldron": pauldron, "armband": armband, "elbow": elbow, "bracer": bracer, "thigh": thigh, "poleyn": poleyn, "knee": knee, "greave": greave, "calf": calf,
         "ankle": ankle, "gaiter": gaiter, "boot": sabaton(False), "toe": sabaton(True), **GLOVES, "hand": hand, "cuff": cuff}
VIEWS = {
    "rear": dict(angles=(-90, (-130, 8), (-50, 25)), center=(0, 0, 18), height=26, width=26, px=900),
    "flank": dict(angles=((60, 8), (10, 10), (-30, 8)), center=(0, 0, 14), height=24, width=22, px=900),
    "low": dict(angles=(90, (45, 0), (-60, 0)), center=(5, 0, -18), height=22, width=20, px=900),
}
