"""Wisp: scrappy scout robot. A folded sheet-metal hood over three lenses, tan packs and canvas pouches, teal and orange plates."""

import copy

import numpy as np
from scipy.interpolate import CubicSpline

from body import STEP, Body, Limb
from forms import *
from gloves import dye_hands, gloves
from preview import looks
from rig import Rig

SEX, TITLE, CLASS = "female", "Wisp", "Scout"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SHEET = {"front": (317, 0), "side": (768, 90), "back": (1187.5, 180)}
SCALE, CROWN = 14.4, 27
LOOK = looks({
    "coat": ("3C6366", 0.42, 0),
    "mark": ("3C6366", 0.42, 0),
    "accent": ("E0630C", 0.4, 0),
    "coat2": ("9C876B", 0.45, 0),
    "coat3": ("565049", 0.45, 0),
    "metal": ("6B645B", 0.35, 0.85),
    "steel": ("94908A", 0.37, 1),
    "rubber": ("272A2D", 0.78, 0),
    "nylon": ("8E785B", 0.88, 0),
    "leather": ("36332F", 0.86, 0),
    "suit": ("33322F", 0.86, 0),
    "visor": ("FFA01C", 0.12, 0.0),
    "glow": ("FF8A1E", 0.35, 0),
    "print": ("D9D3C4", 0.55, 0),
})
HIDE = lambda c: (c[:, 2] > 29.0) & (np.abs(c[:, 0]) < 6)


def lean(x, y, z):
    """How far the clothes lie inside the figure's own legs, which are too full for a scout, and the shins for slim guards."""
    from suit import around, inside, ramp

    T, S_, p = F.thigh, F.shin, (cp.abs(x), y, z)
    at = lambda f, wall: ramp(f(*p), wall)
    return at(around(T, 5.2, 15.4), 2.6) * 0.48 + at(around(T, 6.0, 13.0) & T.sector(200, 330), 2.0) * 0.18 + at(around(T, 3.6, 9.5) & T.sector(30, 150), 2.0) * 0.12 + at(around(S_, -1.6, 13.0) & below(-7.0), 2.4) * 0.46


def leaner(T=F.thigh):
    """The figure and a limb of its left leg with that much taken off, to lay the armour on."""
    b = copy.copy(B)
    x, y, z = (g32(b.lo[i] + STEP * np.arange(b.shape[i])).reshape([-1 if k == i else 1 for k in range(3)]) for i in range(3))
    b.sdf = b.sdf + cp.concatenate([lean(*cp.broadcast_arrays(x[i : i + 16], y, z)).astype("f4") for i in range(0, b.shape[0], 16)])
    b.soft = {0: b.sdf}
    return b, Limb(b, T.a, T.b, T.f, T.o, T.radius)


def S(verts, faces, thick, mirror=True, grow=0.05, inside=None):
    return sheet(verts, faces, thick, mirror, grow, inside)


def shield(limb, t, verts, faces, thick, grow=0.05):
    """A plate on a limb; t is somewhere along the limb behind it."""
    return sheet(verts, faces, thick, False, grow, limb.axis(t))


def bolts(p, l, points, r=0.24, along=(0, 1, 0), sym=True, mat="metal"):
    for x, y, z in points:
        for s in (1, -1) if sym else (1,):
            p.bolt(l, (x * s, y, z), r, along=(along[0] * s, *along[1:]), mat=mat)


def turned(fr, out, n, close=None):
    """A body turned about the frame's w axis: out = its visible outline as (radius, height) from the outside inwards,
    close = the corners behind. Returns the field and a mesh of n sides that is exactly round and smooth."""
    import sculpt

    ring_ = g32(np.array([*out, *(close or [(0, out[0][1])])]).ravel())
    m = len(out) + len(close or [0])
    hi = max(r for r, _ in out)

    def fn(*q):
        v, u, w = cp.broadcast_arrays(*fr.local(*q))
        return sculpt._poly(cp.sqrt(v * v + u * u).astype("f4"), w.astype("f4"), ring_, m, 1)

    a = np.linspace(0, 2 * np.pi, n, endpoint=False)
    rows_ = [[fr.point(r * np.cos(t), r * np.sin(t), w) for t in a] if r else [fr.point(0, 0, w)] for r, w in out]
    v, f, start = np.vstack(rows_), [], np.cumsum([0] + [len(k) for k in rows_])
    for i in range(len(out) - 1):
        for j in range(n):
            k = (j + 1) % n
            c, d = start[i] + j, start[i] + k
            if len(rows_[i + 1]) == 1:
                f.append((c, d, start[i + 1]))
            else:
                f += [(c, d, start[i + 1] + k), (c, start[i + 1] + k, start[i + 1] + j)]
    f = np.array(f)
    # faces look to the left of the outline's way inwards
    (r0, w0), (r1, w1) = out[0], out[1]
    t = v[f[0]]
    want = fr.v * (w1 - w0) - fr.w * (r1 - r0)
    if np.cross(t[1] - t[0], t[2] - t[0]) @ want < 0:
        f = f[:, ::-1]
    return Field(fn, *fr.box(hi, hi, (min(w for _, w in out) - 0.1, max(w for _, w in out)))), (v, f)


def lens(p, fr, r, deep=0.6, ring=1.32, n=36, blades=8):
    """A camera eye: a dark bezel, a black bore with a step, a flat dome of amber glass set back in it, and inside a ring
    an iris of overlapping blades that falls away to a small hot core. All of it turned, so every edge is a clean circle."""
    R, q = r * ring, plane(fr, 2)
    f, m = turned(fr, [(R, -deep), (R, 0.06), (R - 0.09 * r, 0.16), (r * 1.17, 0.16), (r * 1.13, 0.11), (r * 1.1, -0.02), (r * 1.05, -0.03), (r * 1.02, -0.2)], n, [(r * 0.9, -0.3), (r * 0.9, -deep)])
    a = p.layer(f, "coat3", 0.0)
    a.shell = m
    a.paint(q.disc((0, 0), r * 1.145), "void")
    # glass: its top lies .15 behind the bezel's face
    dome = lambda x: 0.0 - 0.17 * (x / 1.02) ** 2 * r
    glass = lambda *k: turned(fr, [(r * x, dome(x)) for x in k], n, [(r * k[-1], -0.5), (r * k[0], -0.5)])
    g = p.layer(glass(1.16, 1.0, 0.85, 0.7, 0.62)[0], "coat3", 0.0)  # the solid runs on under both rings
    g.shell = glass(1.04, 0.93, 0.81, 0.69)[1]
    g.paint(q.disc((0, 0), R), "visor")  # painted: a layer of visor would be cut finer and finer, and this mesh is round enough
    # ring, blades and core
    k = min(1.0, r)
    f, m = turned(fr, [(r * 0.7, -0.2), (r * 0.7, -0.03), (r * 0.67, 0.0), (r * 0.6, 0.0), (r * 0.57, -0.04), (r * 0.25, -0.26 * k), (r * 0.22, -0.3 * k), (r * 0.12, -0.26 * k), (0, -0.245 * k)], n, [(0, -0.5)])
    l = p.layer(f, "metal", 0.0)
    l.shell = m
    l.paint(q.disc((0, 0), r * 0.575), "visor")
    turn = np.radians(62)
    for i in range(blades):
        t = 2 * np.pi * i / blades + turn * np.linspace(0, 1, 6)
        x = np.linspace(0.59, 0.235, 6) * r
        l.press(q.line(np.c_[x * np.cos(t), x * np.sin(t)], 0.016 + 0.008 * r), 0.07, 0.05, paint="void")
    l.paint(q.disc((0, 0), r * 0.245), "void")
    l.paint(q.disc((0, 0), r * 0.205), "glow")
    return a


# ---- head --------------------------------------------------------------------------------------------------

HOOD = {
    "t0": (0, -6.95, 35.82), "t1": (1.4, -6.75, 35.76), "a0": (0, -4.1, 37.3), "a1": (1.4, -4.1, 37.25), "b0": (0, 0.0, 38.88), "b1": (1.38, 0.0, 38.84),
    "c0": (0, 2.6, 38.92), "c1": (1.38, 2.6, 38.88), "d0": (0, 3.3, 38.08), "d1": (1.5, 3.3, 38.05), "e0": (0, 6.1, 32.85), "e1": (1.68, 6.05, 32.85), "f0": (0, 4.7, 31.45), "f1": (1.6, 4.65, 31.45),
    "P": (1.95, -3.7, 36.35), "A": (2.95, 0.45, 36.7), "B": (4.65, 2.0, 33.2), "D": (4.72, 0.5, 32.3), "K": (3.35, 4.0, 34.6), "G": (4.25, 4.3, 32.9),
    "D2": (4.15, 0.6, 31.1), "D3": (3.1, -0.3, 30.1), "D4": (2.25, -1.05, 29.6), "N": (3.95, 2.7, 31.4), "M1": (2.75, 1.3, 30.1), "M2": (3.0, 3.1, 30.8)}
HOOD_FACES = ["t0 t1 a1 a0", "a0 a1 b1 b0", "b0 b1 c1 c0", "c0 c1 d1 d0", "d0 d1 e1 e0", "e0 e1 f1 f0",
              "t1 a1 P", "t1 P A B D", "a1 b1 A P", "b1 c1 A", "c1 d1 K A", "A K G B", "d1 e1 G K",
              "D B N D2", "B G N", "G e1 f1 M2 N", "D2 N M2 M1 D3", "D3 M1 D4"]


def helmet(side):
    """A hood folded from sheet metal, open in front and below, over a black face with three lenses."""
    p = Part("helmet", (-5.0, -7.2, 29.0), (5.0, 6.7, 39.3), 0.032, {"head": 1}, density=1.5)
    M = (0, 0.3, 34.0)
    sv, fv = flank(), front()
    away = Field(lambda x, y, z: 1.55 - cp.abs(x))
    # dark core and face
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.2, -3.2, 36.0), (1.2, 2.4, 38.2), (1.4, 5.2, 33.0), (2.4, 0.3, 36.2), (3.7, 1.2, 33.0), (3.4, 3.6, 33.0), (2.3, -1.6, 33.0), (2.2, 0.4, 31.0), (1.5, 4.0, 31.9), (2.5, 1.6, 30.7), (1.2, 3.3, 30.9), (1.1, -0.4, 29.9))])
    p.layer(core, "void", 0.05)
    face = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((0.75, -3.95, 32.9), (0.95, -4.0, 34.9), (0.42, -2.8, 29.95), (0.38, -2.25, 29.4), (2.5, -1.75, 33.6), (2.45, -1.6, 31.9), (0.9, -1.5, 29.6), (2.5, 0.5, 33), (0.9, 0.5, 30))])
    l = p.layer(face, "rubber", 0.05)
    l.press(fv.line([(0.62, 33.0), (0.5, 31.9), (0.36, 30.1)], 0.03).sym() & Field(lambda x, y, z: y), 0.1)
    l.press(fv.line([(1.5, 31.5), (1.05, 30.8)], 0.05).sym() & Field(lambda x, y, z: y), 0.12)
    l.press(fv.rect((0, 32.75), 0.17, 0.035, 0.03) & Field(lambda x, y, z: y), 0.08)
    big = Frame((0, -4.35, 34.12), (0, -1, -0.08))
    lens(p, big, 1.02, 1.6, 1.3)
    k = p.layer(drum(Frame((0, -3.95, 34.12), (0, -1, -0.08)), 1.62, -1, 0.0, taper=0.2), "rubber", 0.03)
    k.press(plane(big, 2).disc((0, 0), 1.48).ring(0.035), 0.1)
    for s in (1, -1):
        lens(p, Frame((1.72 * s, -2.98, 32.45), (0.62 * s, -0.78, -0.08)), 0.5, 0.9, 1.5, 18, 6)
    # jaw struts and chin
    c = S({"a": (2.6, -0.55, 32.8), "d": (2.85, 0.4, 32.2), "b": (2.35, -1.55, 31.7), "e": (2.5, -0.65, 30.95), "c": (0.78, -2.7, 29.98), "f": (0.85, -2.1, 29.5)}, ["a b e d", "b c f e"], 0.32, inside=(0, 0, 31.5))
    l = plate(p, c, "metal", (0.12, 0.08), sym=True, bevel=0.025)
    l.press(polyseg([c.cage.mix("b", 0.55, "c", 0.45), c.cage.mix("e", 0.5, "f", 0.5)], 0.03).sym(), 0.09)
    for s in (1, -1):
        recess(l, l.on((1.22 * s, -9, 30.62), (0, 1, 0)), 0.07, 0.07, 0.12)
    p.layer(box(Frame((0, -2.5, 29.66), (0, -1, -0.35)), 0.62, 0.3, 0.35, 0.08), "coat3", 0.03)
    # hood
    c = S(HOOD, HOOD_FACES, 0.42, inside=M)
    l = p.layer(c, "coat", 0.03)
    k = c.cage
    l.press(k.rim(0.08).sym(), 0.08, wall=0.16, detail=False)
    for a, b in (("P", "A"), ("A", "B"), ("A", "c1"), ("d1", "K"), ("t1", "a1"), ("a1", "b1"), ("b1", "c1"), ("B", "G"), ("G", "e1")):  # folded edges stay a little proud and flat
        l.press(k.line([a, b], 0.1).sym(), 0.05, 0.14, detail=False)
    hood = hull([np.array(q) * (s, 1, 1) for s in (1, -1) for q in HOOD.values()])
    l.paint(hood.grow(-0.27), "void")
    # the hood is closed close behind its rim: one dark surface from sheet to sheet, the face, the neck and its hoses stand in it.
    # No deep corners anywhere: the oven leaves out what its views do not reach, and the backdrop would show there
    p.layer(hood.grow(-0.2) & sv.poly([(-6.28, 36.75), (-4.42, 35.86), (-4.36, 35.08), (0.3, 32.87), (0.6, 32.3), (0.75, 31.3), (0.5, 29.9), (3.1, 30.3), (4.9, 31.2), (8, 32.2), (8, 41), (-8, 41)]), "void", 0.05)
    # no pocket behind the big lens's barrel, nor between the jaw struts and the face: what lies in one gets left out as unseen
    p.layer((hood.grow(-0.36) & sv.poly([(-4.35, 34.0), (-1.5, 34.0), (-1.5, 39), (-4.75, 39)]) & Field(lambda x, y, z: cp.abs(x) - 2.3)) - drum(big, 1.24, -9, 9), "void", 0.05)
    p.layer(hull([np.array(q) * (0.9 * s, 1, 1) + (0, 0.18, 0) for s in (1, -1) for q in ((2.6, -0.55, 32.8), (2.85, 0.4, 32.2), (2.35, -1.55, 31.7), (2.5, -0.65, 30.95), (0.78, -2.7, 29.98), (0.85, -2.1, 29.5))]), "rubber", 0.05)
    # sunk facet under the ridge, border along the opening, panel lines
    sunk = sv.poly([(-3.55, 36.24), (0.35, 36.6), (0.42, 36.28), (-2.15, 35.72)]) & away
    l.press(sunk, 0.4, 0.26, detail=False)  # through the sheet; a second one closes it from behind
    p.layer((hood.grow(-0.17) - hood.grow(-0.55)) & sunk.grow(0.3), "coat", 0.03)
    lip = [(-6.55, 35.95), (-5.6, 35.62), (-2.6, 34.42), (0.95, 32.82), (1.2, 32.55), (1.2, 30.4)]
    l.press(sv.poly(lip + [(-1.5, 29), (-7.2, 34.5)]) & Field(lambda x, y, z: 1.0 - cp.abs(x)), -0.06, 0.05, detail=False)
    l.press(sv.line(lip[1:], 0.03) & Field(lambda x, y, z: 1.38 - cp.abs(x)), 0.1)
    l.press(fv.line([(0, 36.0), (1.3, 36.0), (1.62, 35.55)], 0.03).sym() & Field(lambda x, y, z: y + 5.2), 0.1)
    for a in ([(-3.98, 37.2), (-3.72, 36.4), (-4.7, 35.3)], [(-2.18, 35.75), (-2.75, 34.6)]):
        l.press(sv.line(a, 0.025) & Field(lambda x, y, z: 1.36 - cp.abs(x)), 0.09)
    l.press(k.line("b0 b1", 0.028).sym(), 0.1)
    l.press(k.line("a0 a1", 0.028).sym(), 0.1)
    l.press(k.line("a1 b1 c1", 0.022).sym(), 0.07)
    # raised panel behind the ear, down to the aerial's mount
    for s in (1, -1):
        g = lambda f: f if s > 0 else f.flip()
        l.press(g(sv.poly([(3.05, 37.7), (1.85, 36.7), (2.0, 36.05), (4.0, 35.15), (4.3, 35.4)]) & Field(lambda x, y, z: 1.6 - x)), -0.08, 0.05, detail=False)
    # rear plate
    r = S({"a0": (0, 3.68, 38.0), "a1": (1.4, 3.68, 37.98), "b0": (0, 5.36, 34.85), "b1": (1.46, 5.36, 34.85), "c0": (0, 6.38, 32.95), "c1": (1.54, 6.36, 32.95)}, ["a0 a1 b1 b0", "b0 b1 c1 c0"], 0.4, inside=M)
    l.press(r.cage.rim(0.17).sym(), 0.09, 0.05, detail=False)
    m = plate(p, r, "mark", (0.14, 0.1), ("b0 b1",), sym=True, bevel=0.025)
    bolts(p, m, [(1.15, 14, 37.4), (1.22, 14, 33.4)], 0.2, (0, -1, 0))
    recess(l, l.on((0, 14, 32.15), (0, -1, 0.0)), 1.05, 0.2, 0.24, r=0.05)
    l.press(sv.line([(2.0, 31.2), (2.2, 32.9)], 0.025) & away, 0.09)
    l.press(rear(2.5).line([(2.35, 32.75), (1.75, 31.4)], 0.025).sym(), 0.09)
    # the front of the roof carries the team colour too
    f = k.panel("a0 a1 b1 b0", 0.0, 0.5)[0]
    l.paint(f.sym() - k.line("a1 b1", 0.05).sym(), "mark")
    for s in (1, -1):
        for x, y, z, d, w in ((9, 0.15, 33.75, (-1, 0, 0), 0.17), (9, 1.9, 32.35, (-1, 0, 0), 0.17), (9, 2.85, 37.2, (-1, 0, -0.1), 0.15), (1.12, -9, 36.35, (0, 1, 0), 0.13)):
            p.bolt(l, (x * s, y, z), w, along=(d[0] * s, d[1], d[2]))
    return p


def aerial(side):
    """A whip aerial on a round mount at the hood's back corner."""
    p = Part("helmet_aerial", (0.9, 3.0, 32.9), (5.0, 6.9, 39.6), 0.03, {"head": 1}, density=1.4)
    f = Frame((3.22, 4.45, 34.2), (1, 0.12, 0.05))
    p.layer(drum(f, 1.0, -2.1, 0.0, taper=0.06), "coat", 0.03)
    l = p.layer(drum(f, 0.86, -0.3, 0.98, taper=0.08), "coat3", 0.03)
    l.press(Field(lambda *q: cp.abs(f.local(*q)[2] - 0.5) - 0.05), 0.1, 0.05)
    l.press(plane(f, 2).disc((0, 0), 0.52), 0.12, 0.05)
    p.bolt(l, l.on(f.point(0, 0, 3), -f.w), 0.3)
    a, b = np.array((3.82, 4.75, 34.7)), np.array((4.3, 6.0, 39.0))
    d = b - a
    g = Frame(a, d)
    n = np.linalg.norm(d)
    p.layer(drum(g, 0.37, -0.3, 1.15), "coat3", 0.03).press(Field(lambda *q: cp.abs(g.local(*q)[2] - 0.85) - 0.04), 0.07, 0.05)
    p.layer(capsule(a, b, 0.26), "rubber", 0.0)
    p.layer(drum(g, 0.3, n - 1.35, n - 0.45), "accent", 0.03)
    return p


# ---- torso -------------------------------------------------------------------------------------------------

def case(k, face, zt, zb, top, bottom, inner):
    """A hard box pack on the chest (k = -1) or the back (1): flat face, bevelled round, open to the body behind."""
    q = [(2.85, face, zt), (2.85, face, zb), (3.36, face - 0.75 * k, zt + 0.1), (3.36, face - 0.75 * k, zb - 0.05), (2.7, face - 0.6 * k, bottom),
         (3.2, face - 1.75 * k, top), (3.36, face - 1.95 * k, top - 0.22), (3.2, inner, top + 0.1), (3.36, inner, top - 0.2), (3.36, inner, zb), (2.7, inner, bottom)]
    return hull([(s * x, y, z) for s in (1, -1) for x, y, z in q])


def latch(p, k, face, z0, z1, w, inner):
    """The small box under a pack: two raised ears, a grip bar in a pocket."""
    h = (z1 - z0) / 2
    m = (z0 + z1) / 2
    l = p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((w - 0.45, face, z1 - 0.12), (w - 0.6, face, z0 + 0.45), (w, face - 0.5 * k, z1 - 0.1), (w - 0.05, face - 0.5 * k, z0 + 0.5), (w - 0.5, face - 0.45 * k, z0), (w - 0.1, inner, z1), (w - 0.5, inner, z0))]), "coat2", 0.04)
    see = front(0) if k < 0 else rear(0)
    l.press(see.poly([(w - 0.42, z1 + 1), (0.95, z1 + 1), (1.1, m - 0.1), (1.1, z0 + 0.3), (w - 0.75, z0 + 0.3), (w - 0.42, z0 + 0.6)]).sym(), -0.14, 0.09)
    l.press(see.rect((0, m + 0.12), 0.86, 0.34, 0.08), 0.42, 0.05, detail=False, paint="void")
    p.layer(box(Frame((0, face - 0.12 * k, m + 0.2), (0, k, 0)), 0.8, 0.17, 0.12, 0.05), "metal", 0.03)
    bolts(p, l, [(w - 0.95, 14 * k, z0 + 0.52)], 0.16, (0, -k, 0))
    return l


def wing(p, k, pts, pad=0.2):
    """The teal plate beside a pack: a flat face, a top facet, a side that folds back towards the ribs."""
    c = S(pts, ["a b c d", "a d e f g", "d c2 e2 e", "c c2 d", "e e2 f2 f"], 0.45, inside=(0, 0, 23))
    l = plate(p, c, "mark", (0.14, 0.1), ("a d",), sym=True, pad=B, inset=pad, bevel=0.03)
    for n, w in (("c", 0.16), ("e", 0.16), ("f", 0.15)):
        q = c.cage.mix(n, 0.72, "a", 0.1, "g", 0.18)
        bolts(p, l, [(q[0], 14 * k, q[2])], w, (0, -k, 0))
    return l


def chest(side):
    """One box-shaped pack with its latch box, and a plate on either side of it."""
    p = Part("chest", (-6.4, -7.6, 18.2), (6.4, 0.5, 27.4), 0.036, {"spine4": 1})
    y = -6.65
    l = p.layer(case(-1, y, 25.0, 21.2, 26.5, 20.7, -1.6) - front(-1).poly([(-1.85, 27.5), (-1.4, 26.02), (1.4, 26.02), (1.85, 27.5)]), "coat2", 0.045)
    bolts(p, l, [(2.5, -9, 24.62), (2.5, -9, 21.62)], 0.27)
    bolts(p, l, [(2.62, -9, 27.05)], 0.14, (0, 1, -0.4))
    f = front(-2)
    l.seam(f.line([(-2.85, 25.0), (2.85, 25.0)], 0.02), 0.05)
    l.press(f.rect((0, 23.1), 2.05, 1.62, 0.12).ring(0.022), 0.07)
    l.paint(f.text("W-03", (-1.05, 24.15), 0.5, flip=True), "coat3")
    l.paint(f.rect((-1.05, 23.72), 0.72, 0.04), "coat3")
    for i in range(3):
        l.press(f.line([(0.9 + 0.3 * i, 21.8), (1.05 + 0.3 * i, 22.12)], 0.045), 0.1, paint="void")
    latch(p, -1, -6.15, 18.75, 20.62, 2.6, -3.4)
    wing(p, -1, {"a": (3.72, -5.15, 25.2), "b": (4.05, -4.1, 26.0), "c": (4.8, -3.7, 25.95), "d": (5.15, -4.7, 25.2), "e": (5.25, -5.2, 22.7), "f": (4.5, -5.95, 20.45), "g": (3.72, -6.1, 20.85),
                "c2": (5.55, -2.75, 25.3), "e2": (5.95, -3.75, 22.7), "f2": (5.12, -5.2, 20.6)})
    for s in (1, -1):  # clips that tie the plates to the pack
        g = Frame((3.62 * s, -5.55, 23.1), (0.25 * s, -1, 0))
        b = p.layer(box(g, 0.34, 0.27, 0.42, 0.06), "metal", 0.03)
        b.press(plane(g, 2).rect((0, 0), 0.12, 0.13, 0.03), 0.12, paint="void")
    return p


def back(side):
    p = Part("back", (-6.4, 1.4, 18.4), (6.4, 6.4, 27.8), 0.036, {"spine4": 1})
    y = 5.55
    r = rear(2)
    l = p.layer(case(1, y, 25.6, 21.75, 27.05, 21.25, 2.4) - r.poly([(-2.15, 28.2), (-1.7, 26.42), (1.7, 26.42), (2.15, 28.2)]), "coat2", 0.045)
    bolts(p, l, [(2.5, 9, 25.22), (2.5, 9, 22.15)], 0.27, (0, -1, 0))
    bolts(p, l, [(2.62, 9, 28.1)], 0.14, (0, -1, -0.4))
    l.seam(r.line([(-2.85, 25.6), (2.85, 25.6)], 0.02), 0.05)
    # carrying handle: a pocket in the face, a ribbed grip across it between two feet
    l.press(r.rect((0, 22.4), 1.32, 0.36, 0.12), 0.34, 0.08, detail=False, paint="coat3")
    p.layer(drum(Frame((0, y + 0.04, 22.4), (1, 0, 0)), 0.17, -1.05, 1.05), "rubber", 0.03).press(Field(lambda x, y_, z: cp.abs((cp.abs(x) / 0.2) % 1 - 0.5) * 0.2 - 0.035) & Field(lambda x, y_, z: cp.abs(x) - 0.72), 0.05, 0.05)
    for s in (1, -1):
        b = p.layer(box(Frame((1.02 * s, y - 0.1, 22.4), (0, 1, 0)), 0.2, 0.25, 0.32, 0.07), "metal", 0.03)
        b.press(plane(Frame((1.02 * s, y, 22.4), (0, 1, 0)), 1).disc((0, 0), 0.075), 0.12, paint="void")
    l.press(r.rect((0, 24.05), 1.7, 0.95, 0.12), 0.1, 0.05)
    for i in range(4):
        l.press(r.rect((0, 24.62 - 0.38 * i), 1.35, 0.075, 0.07), 0.24, 0.05, paint="void")
    latch(p, 1, 4.85, 18.85, 20.95, 2.05, 1.8)
    wing(p, 1, {"a": (3.72, 5.3, 25.1), "b": (4.05, 4.85, 26.0), "c": (4.6, 4.75, 25.95), "d": (4.85, 5.12, 25.1), "e": (4.92, 5.18, 23.4), "f": (4.4, 5.05, 21.15), "g": (3.72, 5.2, 21.2),
               "c2": (5.18, 4.62, 25.05), "e2": (5.3, 4.6, 23.3), "f2": (4.82, 4.5, 21.2)})
    for s in (1, -1):
        g = Frame((3.62 * s, 4.95, 23.6), (0.25 * s, 1, 0))
        b = p.layer(box(g, 0.34, 0.24, 0.4, 0.06), "metal", 0.03)
        b.press(plane(g, 2).rect((0, 0), 0.12, 0.12, 0.03), 0.12, paint="void")
    return p


RING = [((1.55, -2.7, 28.25), (1.85, -3.35, 27.05)), ((2.15, -1.6, 28.75), (2.85, -2.25, 27.35)), ((2.45, 0.0, 29.5), (3.4, -0.1, 27.95)), ((2.38, 1.6, 29.9), (3.45, 1.9, 28.35)), ((2.05, 2.9, 30.15), (2.95, 3.6, 28.6)), ((1.5, 3.5, 30.2), (1.8, 4.35, 28.75))]


def collar(side):
    """A ring of blocks round the neck, open at the throat, with a block at the nape and a teal plate under it."""
    p = Part("collar", (-4.2, -4.6, 25.8), (4.2, 5.8, 30.9), 0.032, {"spine4": 1})
    M = (0, 0.5, 28.0)
    unit = lambda a: np.array(a) / np.linalg.norm(a)
    for i in range(5):
        (a, b), (c, d) = np.array(RING[i], float), np.array(RING[i + 1], float)
        hard = i % 2 == 0
        g = 0.06 if hard else -0.05
        t = c - a
        t, e = unit(t) * g, unit(d - b) * g
        o = np.array((0, 0, 0)) if hard else (np.array((0, 0.5, 28.0)) - (a + d) / 2) * (0.055, 0.055, 0) + (0, 0, -0.06)
        m1, m2 = a * 0.68 + b * 0.32, c * 0.68 + d * 0.32
        n = unit(np.cross(c - a, b - a))
        n = n if n @ ((a + d) / 2 - M) > 0 else -n
        q = S({"a": a + t + o, "c": c - t + o, "m": m1 + n * 0.16 + t + o, "n": m2 + n * 0.16 - t + o, "b": b + e + o, "d": d - e + o}, ["a c n m", "m n d b"], 0.62, inside=M)
        l = plate(p, q, "metal" if hard else "leather", (0.13, 0.09), sym=True, bevel=0.035)
        if hard:
            step(l, q, "m n d b", 0.08, 0.2, 0.5, sym=True, wall=0.05, detail=True)
        else:
            for k in (0.3, 0.7):
                l.press(polyseg([q.cage.mix("a", 1 - k, "c", k), q.cage.mix("m", 1 - k, "n", k), q.cage.mix("b", 1 - k, "d", k)], 0.05).sym(), 0.1, 0.08)
    # nape block
    l = p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.25, 4.75, 30.0), (1.25, 4.8, 29.3), (1.7, 4.2, 30.0), (1.72, 4.2, 29.1), (1.3, 4.0, 30.42), (1.15, 1.6, 30.45), (1.35, 1.6, 30.4), (1.3, 4.3, 28.95), (1.5, 1.6, 29.0))]), "metal", 0.035)
    l.press(rear(3).rect((0, 29.65), 0.7, 0.14, 0.05), 0.2, paint="void")
    bolts(p, l, [(1.0, 9, 29.62)], 0.16, (0, -1, 0))
    # dark padding behind both, so that nobody looks through under the collar
    p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.5, 3.5, 29.3), (1.9, 3.0, 28.6), (2.5, 3.5, 27.7), (2.7, 4.0, 26.7), (1.5, 1.2, 29.3), (2.5, 1.2, 27.7), (2.7, 1.2, 26.4))]), "leather", 0.05)
    # teal plate between it and the back pack
    c = S({"a0": (0, 4.6, 28.5), "a1": (0.85, 4.55, 28.5), "a2": (1.05, 4.5, 28.75), "a3": (1.6, 4.25, 28.75), "a4": (1.95, 4.05, 28.2), "b0": (0, 5.2, 27.55), "b1": (1.35, 5.1, 27.55), "b2": (1.9, 4.6, 27.6), "c0": (0, 5.05, 26.7), "c1": (1.3, 4.95, 26.7)},
          ["a0 a1 a2 a3 b1 b0", "a3 a4 b2 b1", "b0 b1 c1 c0", "b1 b2 c1"], 0.45, inside=M)
    l = plate(p, c, "coat", (0.13, 0.09), sym=True, pad=B, bevel=0.03)
    bolts(p, l, [(1.05, 9, 27.85), (1.3, 9, 28.5)], 0.14, (0, -1, 0))
    # throat: a cross tube in two clamps, a small plate under it
    x = Frame((0, -2.55, 28.35), (1, 0, 0))
    p.layer(drum(x, 0.46, -1.7, 1.7), "steel", 0.03)
    for s in (1, -1):
        b = Frame((0.98 * s, -2.55, 28.35), (1, 0, 0))
        l = p.layer(drum(b, 0.62, -0.38, 0.38, sides=8, turn=22.5), "coat3", 0.04)
        p.bolt(l, (0.98 * s, -9, 28.3), 0.15, along=(0, 1, 0))
        p.layer(box(Frame((1.62 * s, -2.2, 27.9), (s, -0.5, 0)), 0.55, 0.62, 0.4, 0.12), "leather", 0.04)
    p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.9, -3.1, 27.3), (1.9, -1.0, 27.6), (1.5, -3.4, 26.4), (1.5, -1.0, 26.4))]), "leather", 0.05)
    c = S({"a": (0, -3.62, 27.35), "b": (1.0, -3.6, 27.35), "c": (0, -4.15, 26.3), "d": (1.0, -4.12, 26.3)}, ["a b d c"], 0.4, inside=M)
    l = plate(p, c, "coat", (0.12, 0.08), sym=True, bevel=0.03)
    bolts(p, l, [(0.78, -9, 27.05), (0.78, -9, 26.55)], 0.1)
    return p


def neck(side):
    """Ribbed bellows with a hose on each side, from the collar up into the hood."""
    p = Part("collar_neck", (-3.2, -3.6, 26.8), (3.2, 4.2, 31.9), 0.034, ["run", (0, 1.0, 27.8), (0, 0, 1), 0.0, 3.2, {"spine4": 1}, {"head": 0.8, "neck": 0.2}])
    ax = lambda z: 0.55 + 0.02 * (z - 28)
    def egg(x, y, z):
        return (cp.sqrt((x / 2.15) ** 2 + ((y - 0.45) / 2.3) ** 2) - 1) * 2.2
    l = p.layer(Field(egg) & below(31.8) & above(27.0), "rubber", 0.05)
    for z in np.arange(27.5, 31.8, 0.46):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.1 * (y - 0.5)) - 0.09), 0.16, 0.2)
    for s in (1, -1):
        h = tube(curve([(2.35 * s, 0.2, 27.2), (2.55 * s, 0.4, 28.6), (2.3 * s, 0.5, 30.2), (2.0 * s, 0.6, 31.6)], 8), 0.3)
        k = p.layer(h, "leather", 0.0)
        k.press(Field(lambda x, y, z: cp.abs((z / 0.24) % 1 - 0.5) * 0.24 - 0.045), 0.07, 0.05)
        b2 = Frame((1.42 * s, 2.12, 29.2), (0.5 * s, 1, 0))
        p.layer(box(b2, 0.45, 2.2, 0.25, 0.1), "metal", 0.04)
    return p


def rams(side):
    """The two pistons beside the bellows of the neck."""
    p = Part("collar_neck_ram", (-2.6, -2.6, 26.6), (2.6, -0.6, 31.6), 0.034, {"neck": 1})
    for s in (1, -1):
        a, b = np.array((1.75 * s, -1.75, 27.4)), np.array((1.5 * s, -1.65, 31.2))
        p.layer(capsule(a, a * 0.45 + b * 0.55, 0.36), "coat3", 0.0)
        e = a * 0.18 + b * 0.82
        p.layer(capsule(a, e, 0.2), "steel", 0.0)
        p.layer(capsule(e, e + (-0.12 * s, 0.3, 0.05), 0.34), "metal", 0.03)
    return p


def harness(side):
    """The yoke: a standing collar flap and two bands of quilted canvas over each shoulder, each lying under the one before."""
    p = Part("harness", (-7.2, -4.4, 23.6), (7.2, 6.4, 30.4), 0.036, {"spine4": 1})
    c0 = lambda x: np.array((x, 1.35, 24.6))
    ray = lambda x, r, gap: B.cast(c0(x), (0, np.sin(r), np.cos(r)), gap, 0.8)
    for i, (x0, x1, g0, g1, a0, a1, m) in enumerate(((2.4, 3.55, 0.8, 0.8, -58, 66, "coat3"), (3.35, 4.7, 0.6, 0.58, -74, 88, "leather"), (4.5, 5.95, 0.42, 0.34, -82, 98, "leather"))):
        an = np.radians(np.linspace(a0, a1, 15))
        v = {}
        for j, r in enumerate(an):
            v[f"1,{j}"] = ray(x1, r, g1)
            if i:
                v[f"0,{j}"] = ray(x0, r, g0)
            else:  # beside the neck there is nothing to lie on: take the slope of the shoulder up to the throat, under the hood
                q = ray(3.05, r, g0)
                v[f"0,{j}"] = np.array((x0, q[1], min(q[2] + 0.1, 29.62)))
        n = len(an)
        f = S(v, [(f"0,{j}", f"0,{j + 1}", f"1,{j + 1}", f"1,{j}") for j in range(n - 1)], 0.42 if i else 0.6, inside=(x0, 1.35, 24.6))
        l = p.layer(f.sym(), m, 0.06 if i else 0.12)
        k = f.cage
        l.press(k.rim(0.09).sym(), 0.07, 0.12, detail=False)
        for t in (0.2, 0.8) if i else (0.24,):  # rows of stitching
            l.press(polyseg([k.mix(f"0,{j}", 1 - t, f"1,{j}", t) for j in range(1, n - 1)], 0.022).sym(), 0.045, 0.05, paint="nylon")
        for j in (3, 7, 11) if i else (2, 4, 6, 8, 10, 12):  # sewn folds across; the collar flap is a row of pads
            l.press(polyseg([k.at[f"0,{j}"], k.at[f"1,{j}"]], 0.05).sym(), 0.12 if i else 0.16, 0.2 if i else 0.12, detail=False)
        for j in (1, n - 3) if i else (0, 5, 9, n - 2):  # a riveted tab at each end
            q = k.mix(f"0,{j}", 0.25, f"1,{j}", 0.25, f"0,{j + 1}", 0.25, f"1,{j + 1}", 0.25)
            if not i and j in (5, 9):
                for z in (q, q * (-1, 1, 1)):
                    p.bolt(l, l.on(z), 0.15)
                continue
            fr = l.on(q)
            for g in (fr, mirrored(fr)):
                b = p.layer(box(g, 0.42, 0.26, 0.09, 0.06), "metal", 0.03)
                for u in (1, -1):
                    b.press(plane(g, 1).disc((0.24 * u, 0), 0.07), 0.09, paint="void")
    return p


def slide(p, g, w, h, mat="coat2", d=0.2):
    """A box buckle on a strap that runs along the frame's v: two slots with the strap through them, a ribbed grip between."""
    c = [(-w, -h + 0.14), (-w + 0.14, -h), (w - 0.14, -h), (w, -h + 0.14), (w, h - 0.14), (w - 0.14, h), (-w + 0.14, h), (-w, h - 0.14)]
    l = p.layer(slab(g, c, -d - 0.1, d), mat, 0.04)
    q = plane(g, 1)
    for s in (1, -1):
        l.press(q.rect((s * w * 0.68, 0), w * 0.11, h * 0.66, 0.05), 0.24, 0.05, paint="void")
    l.press(q.rect((0, 0), w * 0.42, h * 0.62, 0.08), 0.08, 0.05)
    for k in (-1, 0, 1):
        l.press(q.line([(k * w * 0.2, -h * 0.4), (k * w * 0.2, h * 0.4)], 0.035), -0.05, 0.05)
    return l


def straps(side):
    """Tan strap from the back pack round the ribs to a buckle in front."""
    p = Part("straps", (-6.9, -6.6, 17.6), (6.9, 5.8, 22.8), 0.036, {"spine4": 0.75, "spine3": 0.25})
    T = F.torso
    an = np.array([36, 44, 54, 64, 76, 90, 104, 118, 132, 144, 154])
    ts = np.array([10.5, 10.52, 10.58, 10.66, 10.75, 10.8, 10.75, 10.55, 10.2, 9.7, 9.1])
    q = np.array([T.on(t, x, 0.42, 1.2) for t, x in zip(ts, an)])
    d = np.gradient(q, axis=0)
    out = q - np.array([T.axis(t) for t in ts])
    s = np.cross(out, d)
    s /= np.linalg.norm(s, axis=1, keepdims=True)
    webbing(p, q, s, 1.3, 0.28, "nylon", sym=True)
    n = np.cross(d, s)
    n /= np.linalg.norm(n, axis=1, keepdims=True)
    n *= np.sign((n * out).sum(1))[:, None]
    for i, w in ((2, 0.0), (8, 0.15), (9, 0.15)):
        up = s[i] * np.sign(s[i][2])
        g = Frame(q[i] + n[i] * (0.08 if w else 0.16), n[i], up)
        for fr in (g, mirrored(g)):
            if w:
                p.layer(box(fr, w, 0.78, 0.17, 0.06), "metal", 0.03)
            else:
                slide(p, fr, 0.72, 0.84, "coat2")
    return p


# How far forward or back (y) the mechanics of the waist lie at a height, in front (k = -1) and behind; d is outwards.
def waist(k, z, d=0.0):
    return (np.interp(z, (14, 19), (-4.75, -4.85)) if k < 0 else np.interp(z, (13.5, 15, 17, 19.5), (2.75, 2.35, 2.75, 3.2))) + k * d


def anchors(k, s):
    """The two ends of a piston, torso.STRUTS: the eye it hangs in above and the one that holds it below."""
    return np.array((2.02 * s, waist(k, 18.25, 0.32), 18.25)), np.array((2.05 * s, waist(k, 14.75, 0.32), 14.75))


def abdomen(side):
    """The soft part of the waist: bellows in front and behind, and the hoses beside them."""
    p = Part("abdomen", (-6.2, -6.2, 13.0), (6.2, 4.6, 20.4), 0.036, {"spine2": 1})
    for k in (-1, 1):
        # Short folds, because one long flat face would count as hidden: hose, piston and chest cover most of it.
        folds = [(z, -0.05 if i % 2 else 0.05) for i, z in enumerate(np.linspace(13.4, 19.8, 7 if k < 0 else 4))]
        core = union(*[hull([(s * x, waist(k, z, d + o), z) for s in (1, -1) for z, o in two for x, d in ((3.4, -0.5), (1.0, 0.0))]) for two in zip(folds, folds[1:])])
        p.layer(core, "rubber", 0.04)
        for s in (1, -1):
            h = p.layer(tube(curve([(3.2 * s, waist(k, 19.6, -0.35), 19.8), (3.3 * s, waist(k, 18, 0.12), 18.2), (3.15 * s, waist(k, 16.4, 0.12), 16.4), (3.25 * s, waist(k, 14.8, 0.1), 14.8), (2.9 * s, waist(k, 13.4), 13.3)], 8), 0.3), "leather", 0.0)
            h.press(Field(lambda x, y_, z: cp.abs((z / 0.25) % 1 - 0.5) * 0.25 - 0.05), 0.08, 0.05)
    return p


def ram(k):
    """A piston, one stiff piece. It is held below and points at the eye above, through which its rod slides up behind the
    chest: the ends come within half its length of each other and move half as far again apart."""
    def make(side):
        u, w = anchors(k, 1)
        d = (u - w) / np.linalg.norm(u - w)
        p = Part(f"abdomen_ram{int(k > 0)}", (1.2, min(u[1], w[1]) - 0.8, 14.0), (2.9, max(u[1], w[1]) + 0.8, 20.4), 0.034, {"spine2": 1})
        p.layer(capsule(w, w + d * 4.9, 0.29), "steel", 0.0)
        e = w + (u - w) * 0.36
        p.layer(tube([w, e], 0.43) | drum(Frame(e, d), 0.5, -0.12, 0.06), "coat3", 0.03)
        return p
    return make


def blocks(i):
    """What is bolted to each level of the waist, 0 the highest: the eyes of the pistons, a stack of blocks down the middle
    in front and behind, ribbed blocks at the sides."""
    def make(side):
        p = Part(f"abdomen_lame{i}", (-6.2, -6.2, 12.4), (6.2, 4.8, 20.0), 0.036, {"spine2": 1})
        for k in (-1, 1):
            see = front(-2) if k < 0 else rear(1)
            A = (0, k, 0)
            y = lambda z, d=0.0: waist(k, z, d)
            for s in (1, -1) if i != 1 else ():
                u, w = anchors(k, s)
                q, r, reach = (u, 0.74, (w - u) * 0.24) if i == 0 else (w, 0.7, (w - u) * -0.1)
                e = Frame(q, A)
                l = p.layer(capsule(q, q + reach, r, 0.44) & Field(lambda *c, e=e: cp.abs(e.local(*c)[2] - 0.05) - 0.4), "coat3", 0.06)
                l.press(plane(e, 2).disc((0, 0), r * 0.62).ring(0.04), 0.12)
                p.bolt(l, l.on(q + np.array(A) * 4, -np.array(A)), 0.22, mat="metal")
            if i < 2:  # the lower block runs up behind the higher one
                z1, z0, w_, d, m = ((19.0, 16.95, 0.95, 0.5, "coat3"), (17.7, 15.3, 0.86, 0.38, "metal"))[i]
                l = p.layer(hull([(s * x, y_, z) for s in (1, -1) for x, y_, z in ((w_ - 0.2, y(z1, d), z1 - 0.3), (w_ - 0.2, y(z0, d), z0 + 0.35), (w_, y(z1, d - 0.35), z1), (w_, y(z0, d - 0.35), z0 + 0.1), (w_ - 0.15, y(z0, 0), z0), (w_, y(z1, -0.4), z1), (w_, y(z0, -0.4), z0))]), m, 0.04)
                seen = min(z1, 16.8) if i else z1
                l.press(see.rect((0, (z0 + seen) / 2 + 0.05), w_ - 0.42, (seen - z0) / 2 - 0.55, 0.06), 0.14, 0.05)
            else:
                p.layer(drum(Frame((0, y(14.4, 0.22), 14.4), (1, 0, 0)), 0.46, -1.35, 1.35), "steel", 0.03)
                for s in (1, -1):
                    p.layer(drum(Frame((0.98 * s, y(14.4, 0.22), 14.4), (1, 0, 0)), 0.55, -0.2, 0.2), "coat3", 0.03)
                p.layer(box(Frame((0, y(14.0, 0.3), 14.0), A), 0.5, 0.35, 0.3, 0.06), "coat3", 0.03)
        # side blocks; the one of leather lies lower and runs on behind both others
        t0, t1, g, m = ((11.45, 13.05, 0.55, "coat3"), (12.3, 15.2, 0.3, "leather"), (14.4, 16.4, 0.6, "coat3"))[i]
        f = rows(F.torso, [t0, t0 + 0.25, t1 - 0.25, t1], [50, 64, 82, 98, 116, 132], np.array([g - 0.22, g, g, g - 0.22]), 0.45, 0.9)
        l = p.layer(f.sym(), m, 0.05)
        for j in (1, 3, 4):
            l.press(f.cage.line([f"0,{j}", f"3,{j}"], 0.045).sym(), 0.12, 0.06)
        return p
    return make


# ---- arms --------------------------------------------------------------------------------------------------

def stand(limb, middle, points, gap=0.5, k=1.0, soft=0.4, body=None):
    """{name: (s, t, h)} -> positions h out from the limb's line towards `middle`, s sideways of it (h may be negative).

    Corners that would come nearer the skin than gap are pushed out from the line; k scales t.
    """
    side, d = limb.ray(middle + 90), limb.ray(middle)
    out = {}
    for n, (s, t, h) in points.items():
        o = limb.axis(t * k)
        q = o + side * s + d * h
        u = (q - o) / np.linalg.norm(q - o)
        for _ in range(60):
            if (body or B).at(q, soft)[0] >= gap:
                break
            q = q + u * 0.05
        out[n] = q
    return out


def pauldron(side):
    """A small orange dome that sits on the shoulder like a cap: one centre panel, seams from its corners to the rim."""
    p = Part("pauldron", (4.4, -3.6, 20.4), (13.4, 6.2, 29.6), 0.034, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    U = F.upper
    ahead, out = U.ray(0), U.ray(90)
    g = Frame(U.axis(1.0), out, -U.w)
    k = 1 if g.v @ ahead > 0 else -1
    c = g.o + ahead * 0.45 + U.w * 0.45 - out * 1.0  # middle and radii come from a fit to the shoulder

    def egg(grow):
        size = np.array((2.7, 4.2, 3.3)) + grow

        def fn(x, y, z):
            q = [(x - c[0]) * float(d[0]) + (y - c[1]) * float(d[1]) + (z - c[2]) * float(d[2]) for d in (ahead, U.w, out)]
            a = cp.sqrt(sum((v / float(s)) ** 2 for v, s in zip(q, size)) + 1e-6)
            b = cp.sqrt(sum((v / float(s) ** 2) ** 2 for v, s in zip(q, size)) + 1e-6)
            return a * (a - 1) / b

        return Field(fn, p.lo, p.hi)

    q = plane(g, 4)
    rim = [(-1.45, 1.95), (1.55, 1.95), (2.5, 0.95), (2.45, -0.2), (1.1, -2.45), (-1.05, -2.45), (-2.25, -0.2), (-2.3, 0.95)]
    mid = [(-0.8, 1.0), (0.9, 1.0), (1.2, 0.35), (0.62, -1.3), (-0.55, -1.3), (-1.05, 0.35)]
    turn = lambda pts: [(x * k, y) for x, y in pts]
    edge = q.poly(turn(rim), 0.3)
    outer = Field(lambda *x: -1.0 - g.local(*x)[2])
    l = p.layer((egg(0.4) - egg(0.0)) & edge & outer, "accent", 0.035)
    l.press(edge.ring(0.17), 0.13, wall=0.2, detail=False)
    centre = q.poly(turn(mid), 0.08)
    l.press(centre, -0.06, 0.08, detail=False)
    l.press(centre.ring(0.022), 0.1)
    for a, b in ((mid[0], rim[0]), (mid[1], rim[1]), (mid[2], rim[3]), (mid[5], rim[6]), (mid[3], rim[4]), (mid[4], rim[5])):
        l.press(q.line(turn([a, b]), 0.022), 0.09)
    for x, y in ((-1.95, 0.75), (2.1, 0.75), (-0.78, -2.05), (0.85, -2.05), (0.05, 1.55)):
        p.bolt(l, g.point(x * k, y, 6), 0.18, along=-g.w)
    if side == "L":
        for y in (0.45, 0.17):
            l.paint(q.rect((0.05 * k, y), 0.55, 0.085), "print")
    # dark padding between the cap and the sleeve, a little inside its rim
    skin, inner = egg(0.0), q.poly(turn(rim), 0.3)
    taper = Field(lambda *x: inner(*x) + 0.2 + 0.7 * cp.maximum(-skin(*x), 0), p.lo, p.hi)
    p.layer((egg(0.12) - egg(-1.2)) & taper & outer, "rubber", 0.05)
    return p


def hem(side):
    """The bound edge of the opening the cap sits in: one clean loop on the sleeve, which moves with the cloth."""
    p = Part("pauldron_hem", (4.4, -3.6, 20.4), (13.4, 6.2, 29.6), 0.036, "suit")
    U = F.upper
    o, w, v = U.axis(1.0), U.ray(90), U.ray(0)
    u = -U.w
    # how far down from the top of the shoulder the loop lies, all the way round (0 in front, 90 towards the neck)
    turn = np.arange(0, 361, 30)
    down = CubicSpline(turn, [80, 80, 67, 61, 80, 110, 116, 100, 75, 58, 62, 70, 80], bc_type="periodic")(np.arange(0, 361, 3))
    a, b = cp.asarray(np.arange(0, 361, 3), "f4"), cp.asarray(down, "f4")

    def fn(x, y, z):
        q = [(x - float(o[0])) * float(d[0]) + (y - float(o[1])) * float(d[1]) + (z - float(o[2])) * float(d[2]) for d in (v, u, w)]
        r = cp.sqrt(q[0] ** 2 + q[1] ** 2 + q[2] ** 2 + 1e-6)
        t = cp.mod(cp.degrees(cp.arctan2(q[1], q[0])), 360)
        return (cp.degrees(cp.arccos(cp.clip(q[2] / r, -1, 1))) - cp.interp(t.ravel(), a, b).reshape(t.shape)) * r / 57.3

    loop = Field(fn, p.lo, p.hi)
    near = B.near(p.lo, p.hi)

    def lap(x, y, z):  # a welt at the edge; from there it slopes down and runs in under the cap, well below its rim
        k = cp.clip((loop(x, y, z) + 0.62) / 0.42, 0, 1)
        return near(x, y, z) - 0.12 - 0.2 * k * k * (3 - 2 * k)

    l = p.layer(Field(lap, p.lo, p.hi) & loop & ~loop.grow(-2.0), "leather", 0.06)
    l.press(loop.grow(-0.15).ring(0.02), 0.06, 0.05)
    return p


def chain(limb, t, angles):
    """Weights of a strap round a limb: a link at each angle, stiff in itself, that goes with the cloth under it."""
    return ["suit"] + [tuple(round(float(v), 3) for v in limb.on(t, a, 0.2, 0.6)) for a in angles]


def armband(side):
    """Teal plate on the biceps: a flat middle, two flanks, a lipped foot, and a strap that holds it."""
    p = Part("armband", (7, -4, 14.5), (17.2, 6, 26), 0.036, {"upperarm_L": 1})
    U = F.upper
    band(p, U, 6.4, 1.15, -0.6, 0.9, "leather", ribs=2)  # its sides run on into the arm: no daylight inside it when the elbow bends
    p.layer(capsule(U.axis(9.6), elbow_axis().o, 1.38, 1.24) & U.between(9.75, 99), "rubber", 0.0)  # the sleeve's end, on into the elbow's barrel
    k = p.layer(B.near(p.lo, p.hi).grow(0.45) & U.between(9.45, 10.45), "leather", 0.05)  # a bound edge where the cloth ends
    for t in (9.62, 10.28):
        k.press(Field(lambda *q, t=t: cp.abs(U.along()(*q) - t) - 0.02), 0.06, 0.05)
    # the plate's bed: a bound patch on the sleeve with one clean edge all round
    bed = U.chart(90).poly([(-2.45, 3.8), (-1.0, 3.4), (1.2, 3.4), (2.65, 3.85), (3.05, 5.6), (2.9, 8.0), (1.75, 9.3), (-1.3, 9.3), (-2.5, 8.8), (-2.8, 5.9)], 0.1)
    k = p.layer(B.near(p.lo, p.hi).grow(0.34) & bed, "leather", 0.05)
    k.press(bed.grow(-0.15).ring(0.02), 0.06, 0.05)
    v = stand(U, 90, {"a": (-0.75, 3.7, 2.22), "b": (1.0, 3.7, 2.22), "c": (1.0, 8.2, 2.12), "d": (-0.75, 8.2, 2.12), "e": (-1.55, 4.0, 1.35), "f": (-1.75, 5.9, 1.2), "g": (-1.5, 8.7, 1.25), "h": (-1.05, 9.3, 1.7),
                      "i": (1.75, 3.9, 1.35), "j": (2.0, 5.6, 1.1), "k": (1.85, 7.8, 1.15), "l": (1.35, 9.25, 1.65)}, 0.5)
    c = shield(U, 6.4, v, [n.split() for n in ("a b c d", "a d f e", "d h g f", "b i j c", "c j k l")], 0.42)
    pad = stand(U, 90, {"a": (-0.7, 3.95, 1.84), "b": (0.95, 3.95, 1.84), "c": (0.95, 8.1, 1.76), "d": (-0.7, 8.1, 1.76), "e": (-1.35, 4.2, 1.05), "f": (-1.55, 5.9, 0.9), "g": (-1.3, 8.5, 0.92), "h": (-0.95, 9.05, 1.36),
                        "i": (1.55, 4.1, 1.05), "j": (1.8, 5.6, 0.8), "k": (1.65, 7.7, 0.85), "l": (1.25, 9.0, 1.32)}, 0.5)
    p.layer(shield(U, 6.4, pad, [n.split() for n in ("a b c d", "a d f e", "d h g f", "b i j c", "c j k l")], 0.9), "rubber", 0.03)  # it lies on a pad, so nothing shows through behind it
    l = plate(p, c, "mark", (0.16, 0.11), ("a d", "b c"), pad=B, inset=0.2, reach=3)
    k = c.cage
    for q in (k.mix("e", 0.6, "a", 0.25, "f", 0.15), k.mix("i", 0.6, "b", 0.25, "j", 0.15), k.mix("h", 0.45, "d", 0.35, "g", 0.2), k.mix("l", 0.45, "c", 0.35, "k", 0.2)):
        recess(l, l.on(q), 0.1, 0.1, 0.13)
        l.press(plane(l.on(q), 0.6).disc((0, 0), 0.17).ring(0.03), 0.05)
    step(l, c, "a b c d", 0.07, 0.24, 0.6, wall=0.06)
    fr = l.on(k.mix("c", 0.5, "d", 0.5) - U.w * 0.75, -U.ray(90), -U.w)
    l.press(plane(fr, 0.6).rect((0, 0), 0.42, 0.075, 0.06), 0.18, paint="void")
    # webbing tab from the foot of the plate to the cuff of the sleeve
    q = [U.on(t, 92, g, 0.6) for t, g in ((7.6, 0.55), (8.8, 0.62), (9.6, 0.42), (10.3, 0.34))]
    webbing(p, q, U.ray(182), 0.95, 0.22, "leather")
    g = U.frame(9.75, 92, 0.46, 0.6)
    k = p.layer(box(g, 0.62, 0.24, 0.12, 0.06), "metal", 0.03)
    k.press(plane(g, 1).rect((0, 0), 0.38, 0.08, 0.05), 0.12, paint="void")
    return p


def elbow_axis():
    """The line the forearm turns about: w along it, outward."""
    return Frame(F.fore.axis(-0.1), F.fore.ray(95), -F.fore.w)


def elbow(side):
    """A barrel of rounded ribs on a closed core, on the axis the arm bends about, capped with a stepped hub at each end."""
    p = Part("elbow", (10.6, -2.4, 12.6), (19.6, 5.6, 21.6), 0.034, {"mid_elbow_L": 1})
    f = elbow_axis()

    def ribs(*q):
        a, b, c = f.local(*q)
        r = cp.sqrt(a * a + b * b)
        return cp.maximum(r - 1.48 - 0.2 * cp.abs(cp.cos(np.pi * c / 0.58)) ** 0.6, cp.abs(c) - 1.5)  # no groove so deep and narrow that its floor is never seen

    p.layer(Field(ribs, *f.box(1.8, 1.8, (-1.6, 1.6))), "rubber", 0.02)
    for s in (1, -1):
        g = Frame(f.point(0, 0, s * 1.48), f.w * s, f.u)
        a = p.layer(drum(g, 1.44, -0.3, 0.18, taper=0.1), "coat3", 0.03)
        a.press(plane(g, 1).disc((0, 0), 1.02), 0.14, 0.06)
        k = p.layer(drum(g, 0.92, -0.3, 0.23, taper=0.1), "metal", 0.03)
        k.press(plane(g, 1).disc((0, 0), 0.6).ring(0.035), 0.09)
        k.press(plane(g, 1).disc((0, 0), 0.24), 0.14, paint="void")
        for i in range(4):
            r = np.radians(45 + 90 * i)
            a.press(plane(g, 1).disc((1.21 * np.cos(r), 1.21 * np.sin(r)), 0.07), 0.12, paint="void")
    # two shoes that hold the barrel on the sleeve's side
    for a in (58, -58):
        d = f.u * np.cos(np.radians(a)) + f.v * np.sin(np.radians(a))
        g = Frame(f.o + d * 1.66, d, np.cross(d, f.w))
        k = p.layer(box(g, 0.72, 0.6, 0.26, 0.1), "metal", 0.04)
        k.press(plane(g, 1).rect((0, 0), 0.42, 0.26, 0.08), 0.12, 0.05)
    return p


def bracer(side):
    """Orange shell folded round the outer half of the forearm: a crest that covers the elbow's hub, a dark break, a long
    main plate with a wing to the front and the back; two half shells and a cuff close the inner side."""
    p = Part("bracer", (10.6, -5.6, 6.0), (24.8, 6.0, 22.0), 0.036, {"forearm_L": 1})
    A = F.fore
    p.layer(capsule(A.axis(-0.1), A.axis(3.2), 1.24, 1.32), "rubber", 0.0)  # runs into the barrel, closed however far the arm bends
    at = lambda q: {n: A.axis(t) + A.ray(a) * h for n, (t, a, h) in q.items()}
    near = lambda q: {n: A.on(t, a, g, 0.4) for n, (t, a, g) in q.items()}
    v = near({"B0": (1.5, 38, 0.62), "B1": (1.5, 66, 0.68), "B2": (1.5, 114, 0.7), "B3": (1.5, 142, 0.64), "W0": (2.4, 8, 0.6), "W1": (4.3, 8, 0.6), "V0": (2.4, 172, 0.6), "V1": (4.3, 172, 0.6),
              "C0": (5.0, 24, 0.62), "C1": (5.0, 64, 0.72), "C2": (5.0, 116, 0.72), "C3": (5.0, 156, 0.62)}) | at({"D0": (9.05, 24, 1.8), "D1": (9.2, 64, 1.62), "D2": (9.2, 116, 1.6), "D3": (9.05, 156, 1.68)})
    c = shield(A, 4, v, [n.split() for n in ("B1 B2 C2 C1", "B0 B1 C1 C0", "B0 C0 W1 W0", "B2 B3 C3 C2", "B3 V0 V1 C3", "C1 C2 D2 D1", "C0 C1 D1 D0", "C2 C3 D3 D2")], 0.4)
    l = plate(p, c, "accent", (0.16, 0.11), ("B1 C1 D1", "B2 C2 D2", "B0 C0"), pad=B, inset=0.2, reach=3)
    k = c.cage
    step(l, c, "C1 C2 D2 D1", 0.06, 0.26, 0.6, wall=0.06, detail=True)
    fr = l.on(k.mix("C1", 0.32, "C2", 0.32, "D1", 0.18, "D2", 0.18), -A.ray(90), -A.w)
    for i in range(3):
        l.press(plane(fr, 0.8).rect((0, 0.3 - 0.3 * i), 0.22, 0.055, 0.05), 0.14, paint="void")
    for h in (k.mix("W0", 0.62, "B0", 0.2, "W1", 0.18), k.mix("V0", 0.62, "B3", 0.2, "V1", 0.18), k.mix("W1", 0.62, "C0", 0.22, "W0", 0.16), k.mix("V1", 0.62, "C3", 0.22, "V0", 0.16),
              k.mix("D0", 0.66, "D1", 0.2, "C0", 0.14), k.mix("D3", 0.66, "D2", 0.2, "C3", 0.14)):
        stud(p, l, A, h, 0.16)
    # crest over the elbow's hub, tucked a little under the main plate
    low = {n: A.axis(1.2) + (v[m] - A.axis(1.5)) * 0.97 for n, m in (("M0", "B0"), ("M1", "B1"), ("M2", "B2"), ("M3", "B3"))}
    c = shield(A, 1, at({"K0": (-0.8, 74, 2.5), "K1": (-0.8, 106, 2.4), "L0": (0.3, 51.5, 2.66), "L1": (0.3, 138.5, 2.66)}) | low, [n.split() for n in ("K0 K1 M2 M1", "K0 M1 M0 L0", "K1 L1 M3 M2")], 0.4)
    m = plate(p, c, "accent", (0.16, 0.11), pad=B, inset=0.2, reach=1.2)
    k = c.cage
    fr = m.on(k.mix("K0", 0.22, "K1", 0.22, "M1", 0.28, "M2", 0.28), -A.ray(90), -A.w)
    m.press(plane(fr, 0.8).rect((0, 0), 0.46, 0.5, 0.16), 0.07, 0.06)
    m.press(plane(fr, 0.8).rect((0, -0.22), 0.24, 0.055, 0.05), 0.12, paint="void")
    for h in (k.mix("L0", 0.62, "K0", 0.24, "M0", 0.14), k.mix("L1", 0.62, "K1", 0.24, "M3", 0.14)):
        stud(p, m, A, h, 0.16)
    # inner side: two grey half shells, one tucked under the other, that reach under the orange on both sides
    for t0, t1, g in ((3.6, 5.7, 0.42), (1.5, 3.9, 0.58)):
        f = rows(A, [t0, t0 + 0.3, t1 - 0.3, t1], [186, 212, 246, 282, 318, 352], np.array([g - 0.14, g, g, g - 0.14]), 0.36, 0.7)
        s = p.layer(f, "coat3", 0.045)
        s.press(f.cage.rim(0.07), 0.08, 0.14)
        s.press(A.sash(t1 - 0.62, 0.06) & A.sector(222, 312), 0.12, 0.05)
    # cuff
    b = band(p, A, 9.5, 1.5, 0.06, 0.3, "coat3", soft=0.5)
    b.press(A.sash(9.5, 0.8), 0.09, 0.07)
    p.layer(B.near(p.lo, p.hi).grow(0.24) & A.sash(9.45, 1.1) & Field(lambda *q: (lambda t, f, o: cp.sqrt(f * f + o * o) - 2.2)(*A._polar(*q))), "rubber", 0.04)  # closes it
    for a in (0, 255, 300):
        g = A.frame(9.5, a, 0.3, 0.5)
        s = p.layer(box(g, 0.34, 0.62, 0.18, 0.06), "metal", 0.03)
        s.press(plane(g, 1).rect((0, 0), 0.14, 0.3, 0.05), 0.1, paint="void")
    return p


# ---- waist -------------------------------------------------------------------------------------------------

MID = 17.3  # where the belt runs along F.torso


def jut(a):
    """How much further out the belt runs behind each hip, where a raised leg pushes the cloth out."""
    d = np.minimum(np.mod(a, 360), 360 - np.mod(a, 360))
    t = np.clip(np.minimum(d - 80, 156 - d) / 12, 0, 1)
    return 0.8 * t * t * (3 - 2 * t)


def onbelt(a, gap=0.5, dt=0.0):
    """Upright frame on the belt at an angle; v runs round the waist, u up."""
    n = F.torso.frame(MID + dt, a, gap + float(jut(a)), 1.0)
    return Frame(n.o, n.w * (1, 1, 0), (0, 0, 1))


def belt(side):
    """Broad webbing belt: dark three-part buckle in front and behind, tan keepers, a thick padded loop at each hip."""
    p = Part("belt", (-9.6, -7.2, 9.6), (9.6, 8.4, 15.4), 0.038, {"spine1": 1})
    T = F.torso
    a = np.arange(0, 360, 8.0)
    f = rows(T, [MID - 0.86, MID + 0.86], a, np.tile(0.62 + jut(a), (2, 1)), 0.42, 1.0, True)
    l = p.layer(f, "nylon", 0.05)
    c = f.cage
    n = len(a)
    for k in (0.12, 0.88):
        q = np.array([c.mix(f"0,{j}", 1 - k, f"1,{j}", k) for j in range(n)])
        l.press(polyseg(np.vstack([q, q[:1]]), 0.03), 0.06, 0.06)
    q = np.array([c.mix(f"0,{j}", 0.5, f"1,{j}", 0.5) for j in range(n)])
    l.press(polyseg(np.vstack([q, q[:1]]), 0.3), -0.05, 0.12)
    both = lambda x, *k: [q for f_ in [onbelt(x, *k)] for q in (f_, mirrored(f_))]
    # dark liner that shows above and below
    p.layer(rows(T, [MID - 1.08, MID + 1.05], a, 0.3, 0.3, 1.0, True), "leather", 0.05)
    for s in (1, -1):  # and a thick pad behind each hip that carries it over the moving cloth
        c = np.arange(80, 161, 8.0)[::s] * s
        p.layer(rows(T, [MID - 1.22, MID + 1.22], c, np.tile(0.3 + jut(c), (2, 1)), 1.3, 1.0), "leather", 0.2)
    p.layer(B.near(p.lo, p.hi).grow(-0.12) & above(9.8) & below(12.4), "leather", 0.2)  # the hips under it, for when the legs draw the cloth away
    for back in (0, 180):  # buckle: a waisted middle between two side pieces, in one flat plane
        y = T.on(MID, back, 0.9, 1.0)[1]
        k = -1 if back == 0 else 1
        g = Frame((0, y, 30 - MID), (0, k, 0))
        c = [(-0.98, 0.98), (-0.5, 0.98), (-0.36, 0.8), (0.36, 0.8), (0.5, 0.98), (0.98, 0.98), (0.98, -0.98), (0.5, -0.98), (0.36, -0.82), (-0.36, -0.82), (-0.5, -0.98), (-0.98, -0.98)]
        l = p.layer(slab(g, c, -0.8, 0.3), "coat3", 0.05)
        q = plane(g, 1)
        l.press(~q.poly(c).grow(-0.12), 0.09, 0.12)
        l.press(q.rect((0, 0), 0.52, 0.42, 0.08), 0.1, 0.06)
        l.press(q.line([(-0.3, 0), (0.3, 0)], 0.05), 0.12, paint="void")
        for s in (1, -1):
            l.press(q.disc((0.76 * s, 0), 0.1), 0.12, paint="void")
            c2 = [(1.04, 0.92), (1.55, 0.92), (1.86, 0.62), (1.86, -0.62), (1.55, -0.92), (1.04, -0.92)]
            o = Frame(g.point(0, 0, -0.06), g.w, g.u)
            m = p.layer(slab(o, [(x * s, z) for x, z in c2], -0.8, 0.24), "coat3", 0.045)
            m.press(q.rect((1.5 * s, 0), 0.09, 0.52, 0.05), 0.2, 0.05, paint="void")
    for x, w in ((36, 0.42), (150, 0.4), (128, 0.36)):  # tan keepers
        for g in both(x, 0.72):
            slide(p, g, w, 1.02, "coat2", 0.18)
    for g in both(90, 0.78):  # padded loop over the hip
        h = [(-1.15, 1.02), (-0.85, 1.24), (0.85, 1.24), (1.15, 1.02), (1.15, -1.0), (0.85, -1.2), (-0.85, -1.2), (-1.15, -1.0)]
        l = p.layer(slab(g, h, -0.6, 0.2), "nylon", 0.12)
        q = plane(g, 1.4)
        l.press(q.poly(h).grow(-0.2).ring(0.025), 0.06, 0.05)
        k = p.layer(box(g, 0.36, 1.32, 0.36, 0.1), "coat3", 0.04)
        k.press(q.rect((0, 0.1), 0.18, 0.62, 0.06), 0.1, 0.05)
        k.press(q.disc((0, -0.95), 0.12), 0.12, paint="void")
    # straps over the belt that the pouches hang on
    for x in (57, 118):
        for g in both(x, 0.86, -0.02):
            l = p.layer(box(g, 0.5, 1.16, 0.2, 0.1), "nylon", 0.05)
            q = plane(g, 1.2)
            for s in (1, -1):
                l.press(q.line([(0.38 * s, -1.2), (0.38 * s, 1.2)], 0.022), 0.05, 0.05)
            l.press(q.rect((0, 0.62), 0.3, 0.2, 0.03).ring(0.022), 0.04)
    return p


def pelvis(side):
    """A flat teal plate under the buckle that narrows down to the fork of the legs and folds in below it; one behind."""
    p = Part("pelvis", (-3, -6.6, 3.2), (3, 7.8, 12.6), 0.035, {"spine1": 1})
    for k in (-1, 1):
        y = lambda x, z, o: k * max(k * B.drape(x, z, 0.6, back=k > 0, soft=1.2)[1], k * B.drape(0.9, z, 0.6, back=k > 0, soft=1.2)[1] - 0.1) + k * o
        v = {n: (x, y(x, z, o), z) for n, (x, z, o) in {"a0": (0, 11.1, 0.05), "a1": (1.35, 11.1, 0.02), "a2": (2.05, 10.6, -0.15), "b2": (2.05, 9.0, -0.12), "b1": (1.3, 9.2, 0.12), "b0": (0, 9.2, 0.18)}.items()}
        # straight on from there, however far the body falls away
        z1, z2 = (6.7, 5.8) if k < 0 else (7.0, 6.4)  # the one behind ends higher: it must not show between the legs in a crouch
        yb = v["b0"][1]
        y1, y2 = (yb + 0.5, yb + 1.7) if k < 0 else (max(yb - 0.35, y(1.0, z1, -0.1)), yb - 0.75)
        v |= {"c0": (0, y1, z1), "c1": (1.02, y1 - k * 0.05, z1), "d0": (0, y2, z2), "d1": (0.84, y2, z2)}
        c = S(v, ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 c1 c0", "b1 b2 c1", "c0 c1 d1 d0"], 0.5, grow=0.06)
        l = plate(p, c, "coat", (0.15, 0.1), sym=True, pad=B, inset=0.16)
        see = front(1) if k < 0 else rear(-1)
        bolts(p, l, [(1.4, 9 * k, 10.6), (0.72, 9 * k, z1 + 0.62)], 0.17, (0, -k, 0))
        l.press(see.line([(-0.8, 8.9), (0.8, 8.9)], 0.04), 0.1, 0.05)
    # tongue that carries the plate up to the belt
    for k in (-1, 1):
        y = F.torso.on(18.6, 0 if k < 0 else 180, 0.35, 1.0)[1]
        p.layer(box(Frame((0, y, 11.4), (0, k, 0)), 1.0, 0.8, 0.22, 0.1), "leather", 0.05)
    return p


def bag(p, g, w, h, d, fl=0.42, strap=-0.3, front_pocket=True, seed=0.0, flip=1):
    """A canvas pouch, w by h half sizes and d deep, that stands out of the frame: it fills out towards the bottom, sags
    between its seams, and shuts with a flap, a webbing strap and a side-release buckle."""
    f = Frame(g.point(0, 0, d / 2), g.w, g.u)

    def body(*q):
        a, b, c = f.local(*q)
        s = b / h
        low = cp.exp(-(((s + 0.42) / 0.55) ** 2))
        ww = w * (0.95 + 0.07 * low) - 0.05 * cp.cos(2.6 * b + seed) * low
        dd = d / 2 * (0.84 + 0.2 * low - 0.12 * cp.clip(s, 0, 1) ** 2) * (1.03 - 0.11 * (a / w) ** 2)
        hh = h + 0.1 * (1 - (a / w) ** 2) * (s < 0)
        r = 0.3
        x, y, z = cp.abs(a) - ww + r, cp.abs(b) - hh + r, cp.abs(c) - dd + r
        e = cp.sqrt(cp.maximum(x, 0) ** 2 + cp.maximum(y, 0) ** 2 + cp.maximum(z, 0) ** 2) + cp.minimum(cp.maximum(x, cp.maximum(y, z)), 0) - r
        # cloth: shallow diagonal hollows that gather at the lower corners and under the flap
        m = cp.exp(-(((cp.abs(a) / w - 0.75) / 0.4) ** 2)) * (0.4 + 0.6 * low)
        return e + 0.055 * m * cp.sin(3.4 * (b + 0.7 * cp.abs(a)) + seed + 0.8 * cp.sin(1.9 * a + seed))

    lo, hi = f.box(w + 0.5, h + 0.5, (-d / 2 - 0.4, d / 2 + 0.7))
    sack = Field(body, lo, hi)
    q = plane(f, d + 1)
    out = Field(lambda *k: -f.local(*k)[2])  # the outer half
    l = p.layer(sack, "nylon", 0.05)
    edge = q.rect((0, 0), w * 0.86, h * 0.9, 0.5)
    l.press(edge.ring(0.055) & out, -0.055, 0.07)  # piped edge of the front panel
    l.press(edge.grow(-0.2).ring(0.018) & out, 0.045, 0.05)
    side_ = Field(lambda *k: cp.abs(f.local(*k)[2] + d * 0.12) - 0.03)
    l.press(side_, 0.07, 0.09)  # seam round the side wall
    y0 = h * (1 - 2 * fl)
    if front_pocket:
        l.press(q.line([(-w, -h * 0.44), (w, -h * 0.44)], 0.03) & out, 0.1, 0.14)
        l.press(q.line([(-w, -h * 0.5), (w, -h * 0.5)], 0.018) & out, 0.045, 0.05)
    # flap over the top, with rounded corners, a rolled edge and a row of stitches
    lid = [(-w - 1, h + 1), (w + 1, h + 1), (w + 1, y0 + 0.5), (w * 0.93, y0 + 0.42), (w * 0.72, y0), (-w * 0.72, y0), (-w * 0.93, y0 + 0.42), (-w - 1, y0 + 0.5)]
    r = q.poly(lid)
    t = p.layer((sack.grow(0.17) - sack.grow(-0.12)) & r & Field(lambda *k: -d * 0.36 - f.local(*k)[2]), "nylon", 0.05)
    t.press(r.ring(0.1) & out, -0.05, 0.08)
    t.press(r.grow(-0.26).ring(0.018) & out, 0.045, 0.05)
    t.press(q.line([(-w, h * 0.72), (w, h * 0.7)], 0.05), 0.07, 0.3)  # fold where it turns over
    # strap and buckle
    x = strap * w
    tail = y0 - 0.95
    s = p.layer((sack.grow(0.29) - sack.grow(0.0)) & q.rect((x, (h + 0.5 + tail) / 2), 0.36, (h + 0.5 - tail) / 2, 0.06) & Field(lambda *k: -d * 0.3 - f.local(*k)[2]), "nylon", 0.04)
    for e in (1, -1):
        s.press(q.line([(x + 0.27 * e, -9), (x + 0.27 * e, 9)], 0.018) & out, 0.04, 0.05)
    e = s.on(f.point(x, y0 - 0.12, 3), -f.w, f.u)
    k = p.layer(slab(Frame(e.o, e.w, f.u), [(-0.52, 0.5), (0.52, 0.5), (0.52, -0.2), (0.4, -0.52), (-0.4, -0.52), (-0.52, -0.2)], -0.16, 0.2), "coat3", 0.045)
    m = plane(Frame(e.o, e.w, f.u), 1)
    k.press(m.rect((0, 0.32), 0.36, 0.055, 0.04), 0.16, paint="void")
    k.press(m.poly([(-0.3, 0.12), (0.3, 0.12), (0.22, -0.36), (-0.22, -0.36)]), 0.07, 0.05)
    k.press(m.line([(-0.12, -0.1), (0.12, -0.1)], 0.04), 0.09)
    return sack


def dring(p, g, w=0.56, h=0.42):
    wire(p, g, w, h, 0.085, 0.2, "steel")


def hung():
    """The plane the hip bag's back lies in, a little turned forward and leaning with the hip; +1 if v runs backwards."""
    n = np.array((0.975, -0.2, 0.09))
    n /= np.linalg.norm(n)
    x = max(B.cast((3.5, y, z), (1, 0, 0), 0, 1.0)[0] + (y + 0.6) * n[1] / n[0] + (z - 8) * n[2] / n[0] for y in (-2.4, -0.6, 1.4) for z in (5.4, 7.0, 8.6, 10.2)) - 0.62
    g = Frame((x, 0.15, 7.7), n, (0, 0, 1))
    return g, 1 if g.v[1] > 0 else -1


def hanger(side):
    """The pouch at the hip: a big one with a narrower one stitched to its front end. It swings with the leg."""
    p = Part("hanger", (3.4, -6.4, 3.6), (12.4, 6.4, 13.4), 0.038, {"spine1": 0.18, "mid_hip_L": 0.82})
    g, k = hung()
    bag(p, g, 2.25, 2.95, 2.35, 0.36, -0.46 * k, seed=0.6)
    e = Frame(g.point(-2.95 * k, -0.35, -0.15), g.w + np.array((-0.05, -0.32, 0)), (0, 0, 1))
    bag(p, e, 0.95, 2.35, 2.0, 0.3, 0.0, False, seed=2.0)
    return p


def loops(side):
    """The two straps it hangs on, each through a ring. They stay with the belt and end deep inside the bag, so the bag
    turns round them and nothing is stretched."""
    p = Part("hanger_loops", (3.4, -6.4, 7.6), (12.4, 6.4, 13.4), 0.038, {"spine1": 1})
    g, k = hung()
    for a, s in ((57, -2.1), (118, 1.5)):
        o = onbelt(a, 0.98, 0)
        top_ = o.point(0, -1.05, 0)
        low = g.point(s * k, 2.75, 0.95)
        mid = top_ * 0.55 + low * 0.45 + o.w * 0.12
        d = low - top_
        across = np.cross(d, o.w)
        webbing(p, [mid, mid * 0.45 + low * 0.55 + o.w * 0.06, low, g.point(s * k * 0.95, 0.9, 0.9)], across, 0.68, 0.24, "nylon")
        u = d / np.linalg.norm(d)
        webbing(p, [top_ - u * 0.55 - o.w * 0.2, top_ - o.w * 0.08, mid], across, 0.68, 0.24, "nylon")  # out from under the belt's loop
        r = Frame(mid + o.w * 0.05, np.cross(across, d) * np.sign(np.cross(across, d) @ o.w), -d)
        dring(p, r)
    return p


def rear_pouch(side):
    """A smaller pouch behind the right hip."""
    p = Part("hanger_rear", (-7.4, 2.4, 6.2), (-0.8, 10.6, 14.0), 0.038, {"spine1": 1})
    n = np.array((-0.36, 1, 0.1))
    n /= np.linalg.norm(n)
    c = np.array((-3.95, 0, 9.35))
    y = max(B.drape(c[0] + dx, c[2] + dz, 0, back=True, soft=1.0)[1] + (dx * n[0] + dz * n[2]) / n[1] for dx in (-1.2, 0, 1.2) for dz in (-1.6, 0, 1.6)) - 0.45
    g = Frame((c[0], y, c[2]), n, (0, 0, 1))
    bag(p, g, 1.4, 2.35, 1.75, 0.42, 0.0, False, seed=1.2)
    for s in (0.62, -0.62):
        a = g.point(s, 2.2, 1.0)
        b = np.array((a[0], 0, 13.0))
        b[1] = B.drape(b[0], 13.0, 0.95, back=True, soft=1.0)[1]
        webbing(p, [b, a * 0.4 + b * 0.6 + n * 0.12, a, g.point(s, 1.5, 1.5)], g.v, 0.6, 0.22, "leather")
    return p


# ---- legs --------------------------------------------------------------------------------------------------


def girdle(side):
    """The strap round the thigh with a tan buckle in front. It goes with the cloth, link by link."""
    T = leaner()[1]
    p = Part("thigh_strap", (-0.2, -6.4, -3.6), (12, 7.8, 4.4), 0.04, chain(T, 8.55, np.arange(-6, 354, 20)))
    # flat where the thighs meet, so the two straps do not cut each other
    a = np.arange(0, 360, 7.5)
    gap = 0.08 - 0.1 * np.clip(1.5 - np.abs(a - 270) / 50, 0, 1)
    # its sides run on into the leg, so no daylight shows inside the strap when the leg moves
    l = band(p, T, 8.55, 1.55, np.array([gap, gap]) - 0.55, 0.87, "leather", soft=0.6, ribs=2)
    l.press(Field(lambda x, y, z: x - 0.1), 0.5, 0.05, detail=False)
    # buckle in front: two tan halves held by a dark tongue
    g = T.frame(8.55, -6, 0.54, 1.0)
    g = Frame(g.o, g.w, -T.w)
    m = [(-0.95, 0.72), (-0.42, 0.72), (-0.3, 0.42), (0.3, 0.42), (0.42, 0.72), (0.95, 0.72), (0.95, -0.72), (0.42, -0.72), (0.3, -0.42), (-0.3, -0.42), (-0.42, -0.72), (-0.95, -0.72)]
    l = p.layer(slab(g, m, -0.3, 0.26), "coat2", 0.05)
    q = plane(g, 1)
    for s in (1, -1):
        l.press(q.rect((0.68 * s, 0), 0.09, 0.44, 0.05), 0.24, 0.05, paint="void")
    l.press(q.rect((0, 0), 0.24, 0.24, 0.05), 0.09, 0.05)
    for a in (34, 118, 236):  # keepers
        g = T.frame(8.55, a, 0.48, 1.0)
        g = Frame(g.o, g.w, -T.w)
        k = p.layer(box(g, 0.34, 0.92, 0.2, 0.07), "coat3", 0.035)
        k.press(plane(g, 1).rect((0, 0), 0.15, 0.48, 0.05), 0.14, 0.05, paint="void")
    return p


def thigh(side):
    """The teal plate that hangs from the strap on the outside of the thigh, on its dark pad."""
    p = Part("thigh", (-0.2, -6.4, -8.0), (12, 7.8, 4.4), 0.04, {"upperleg_L": 1})
    body, T = leaner()
    points = {"a": (-2.1, 9.3, 1.6), "b": (-0.9, 9.2, 2.4), "c": (0.95, 9.2, 2.25), "d": (1.7, 9.3, 1.5), "e": (-2.05, 12.2, 1.15), "f": (-1.4, 14.2, 1.4), "g": (-0.85, 13.2, 2.05), "h": (0.75, 13.2, 1.9), "i": (0.4, 14.3, 1.65), "j": (1.45, 12.9, 1.1)}
    v = stand(T, 74, points, 0.66, soft=0.8, body=body)
    # it lies on a pad, so nothing shows through behind it
    pad = stand(T, 74, {n: (0.9 * q[0], 11.7 + 0.94 * (q[1] - 11.7), q[2] - 0.34) for n, q in points.items()}, 0.34, soft=0.8, body=body)
    p.layer(shield(T, 11, pad, [n.split() for n in ("b c h g", "a b g e", "e g f", "g h i f", "c d j h", "h j i")], 0.95), "rubber", 0.03)
    c = shield(T, 11, v, [n.split() for n in ("b c h g", "a b g e", "e g f", "g h i f", "c d j h", "h j i")], 0.44)
    l = plate(p, c, "mark", (0.17, 0.12), ("b g", "c h"), pad=body, inset=0.22, reach=3)
    k = c.cage
    for q in (k.mix("f", 0.65, "g", 0.2, "e", 0.15), k.mix("i", 0.65, "h", 0.2, "j", 0.15), k.mix("e", 0.3, "a", 0.4, "b", 0.3), k.mix("j", 0.3, "d", 0.4, "c", 0.3)):
        stud(p, l, T, q, 0.17)
    step(l, c, "b c h g", 0.07, 0.28, 0.6, wall=0.06)
    fr = l.on(k.mix("g", 0.42, "h", 0.42, "b", 0.08, "c", 0.08), -T.ray(74), -T.w)
    l.press(plane(fr, 0.6).rect((0, 0), 0.36, 0.07, 0.05), 0.16, paint="void")
    return p


KNEE = F.at("lowerleg_L")
HINGE = (0.12, 0.35, 0)  # the discs' line from the knee joint


def bend(points):
    """Corners round the knee's axis: {name: (sideways, degrees above straight ahead, distance)}."""
    c = KNEE + HINGE
    return {n: c + (x, -r * np.cos(np.radians(a)), r * np.sin(np.radians(a))) for n, (x, a, r) in points.items()}


def poleyn(side):
    """The joint itself: a closed ribbed barrel about the knee's axis, so no angle of the leg shows a gap."""
    p = Part("poleyn", (2.4, -3.6, -11.8), (9.4, 4.6, -4.8), 0.042, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above
    size = lambda x, a: 2.56 - 0.32 * cp.clip((cp.abs(a) - 60) / 60, 0, 1) - 0.06 * x * x
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), c - (2.2, 3, 3), c + (2.2, 3, 3)) & wide(1.5), "rubber", 0.1)
    for a in range(-170, 181, 14):
        l.press(Field(lambda *q, a=a: cp.abs((turn(*q) - a + 180) % 360 - 180) / 22 - 0.05) & wide(1.2), 0.15, 0.12, detail=False)
    return p


def knee(side):
    """Grey block over the joint, a big round hinge disc on either side, two rollers and a link behind."""
    p = Part("knee", (1.6, -4.6, -13), (10.2, 6.2, -3.6), 0.035, {"mid_knee_L": 1})
    c0 = KNEE + HINGE
    v, f = twin({"a0": (0, 40, 3.62), "a": (1.0, 40, 3.55), "b0": (0, 14, 3.85), "b": (1.32, 14, 3.75), "c0": (0, -8, 3.8), "c": (1.12, -8, 3.72), "d0": (0, -41, 3.55), "d": (0.86, -41, 3.5),
                 "e": (1.5, 44, 2.75), "g": (1.78, 15, 2.75), "h": (1.62, -10, 2.7), "i": (1.3, -46, 2.72)},
                ["a0 a b b0", "b0 b c c0", "c0 c d d0", "a e g b", "b g h c", "c h i d"], lambda x, a, r: bend({"q": (x * 0.85, a, r * 0.95)})["q"])
    c = sheet(v, f, 0.62, False, 0.05, c0)
    l = plate(p, c, "coat3", (0.17, 0.12), ("b c d", "b' c' d'"), bevel=0.04)
    k = c.cage
    q = np.vstack([k.at["g"], k.at["b"], k.at["b0"], k.at["b'"], k.at["g'"]]) + (0, 0, -1.0)
    l.press(polyseg(q, 0.05), 0.15, 0.08)  # split between the two blocks
    fr = l.on(k.mix("a0", 0.55, "b0", 0.45), (0, 1, -0.5))
    l.press(plane(fr, 0.6).rect((0, 0), 0.36, 0.06, 0.05), 0.18, paint="void")
    for s in ("", "'"):
        recess(l, l.on(k.mix("a" + s, 0.7, "b0", 0.3)), 0.09, 0.09, 0.13)
        recess(l, l.on(k.mix("d" + s, 0.72, "c0", 0.28)), 0.09, 0.09, 0.13)
    step(l, c, "c0 c d d0", 0.08, 0.16, 0.6, wall=0.07, detail=True)
    step(l, c, "c0 c' d' d0", 0.08, 0.16, 0.6, wall=0.07, detail=True)
    # hinge discs
    for s in (1, -1):
        g = Frame(c0 + (s * 1.45, 0.1, 0), (s, 0, 0))
        a = p.layer(drum(g, 1.5, -0.6, 0.35, taper=0.09), "coat3", 0.035)
        a.press(plane(g, 2).disc((0, 0), 1.13), 0.17, 0.06, detail=False, paint="void")
        b = p.layer(drum(g, 1.05, -0.4, 0.45, taper=0.09) - drum(g, 0.68, 0.05, 2), "metal", 0.03)
        b.press(plane(g, 2).disc((0, 0), 0.865).ring(0.03), 0.06)
        e = p.layer(drum(g, 0.53, -0.4, 0.43, taper=0.13), "coat3", 0.03)
        e.press(plane(g, 2).disc((0, 0), 0.2), 0.16, paint="void")
        for i in range(6):
            r = np.radians(60 * i + 30)
            a.press(plane(g, 2).disc((1.31 * np.cos(r), 1.31 * np.sin(r)), 0.055), 0.1, paint="void")
    # rollers and link behind
    for a in (146, 214):
        o = bend({"o": (0, a, 2.2)})["o"]
        g = Frame(o, (1, 0, 0))
        l = p.layer(drum(g, 0.78, -1.1, 1.1), "coat3", 0.05)
        for s in (0.62, -0.62):
            l.press(Field(lambda *q, s=s: cp.abs(g.local(*q)[2] - s) - 0.05), 0.12, 0.06)
        p.layer(drum(g, 0.4, -1.28, 1.28), "metal", 0.03)
    o = bend({"o": (0, 180, 2.78)})["o"]
    l = p.layer(box(Frame(o, (0, 1, 0)), 0.46, 0.92, 0.4, 0.12), "metal", 0.04)
    l.press(rear(0).rect((o[0], o[2]), 0.24, 0.52, 0.08), 0.12, 0.05)
    return p


SK = 0.87  # the sheet's shin is longer than this one


def greave(side):
    """Orange shin guard: two prongs beside the knee, wings swept back at the sides, one long slot down the front."""
    p = Part("greave", (2.8, -4.4, -23.4), (13.4, 7.4, -8.6), 0.036, {"lowerleg_L": 1})
    b_, s = leaner(F.shin)
    pts = {"a": (1.15, 2.7, 2.95), "b": (2.0, 2.5, 2.3), "c": (2.55, 3.2, 1.2), "d": (1.0, 7.0, 2.8), "d0": (0, 7.6, 2.92), "e": (2.2, 5.5, 1.95), "w": (2.85, 5.5, -0.35), "w2": (2.8, 7.2, -0.6), "w3": (2.25, 9.4, 0.45),
           "g": (1.28, 8.6, 2.62), "h": (1.08, 14.0, 2.3), "h0": (0, 14.3, 2.45), "k": (0.95, 15.6, 2.2), "k0": (0, 15.6, 2.35), "m": (1.85, 13.8, 0.5), "n": (1.8, 16.2, 0.5), "n2": (1.45, 16.2, 1.5)}
    pts = {n: (a * 0.85, t, h * 0.95) for n, (a, t, h) in pts.items()}
    pts = pts | {n + "'": (-q[0], *q[1:]) for n, q in pts.items() if q[0]}
    v = stand(s, 0, pts, 0.46, SK, body=b_)
    f = [n.split() for n in ("a b e d", "b c w e", "e w w2 w3 g", "d e g", "d0 d g h h0", "g w3 m h", "h0 h k k0", "h m n n2 k")]
    f += [[n + "'" if n + "'" in pts else n for n in q] for q in f]
    c = shield(s, 7, v, f, 0.46)
    l = plate(p, c, "accent", (0.16, 0.11), ("d g h", "d' g' h'", "e g w3", "e' g' w3'"), pad=b_, inset=0.24, reach=3.2)
    k = c.cage
    fr = l.on(k.mix("d0", 0.45, "h0", 0.55), -s.ray(0), -s.w)
    q = plane(fr, 1)
    l.press(q.rect((0, 0.0), 0.36, 2.72, 0.2), 0.07, 0.06, detail=False)
    l.press(q.rect((0, 0.0), 0.19, 2.52, 0.12), 0.24, 0.04, paint="void")
    for e in ("", "'"):
        stud(p, l, s, k.mix("k" + e, 0.55, "h" + e, 0.3, "k0", 0.15), 0.18)
        stud(p, l, s, k.mix("a" + e, 0.4, "b" + e, 0.4, "e" + e, 0.2), 0.17)
        stud(p, l, s, k.mix("w2" + e, 0.5, "w" + e, 0.2, "g" + e, 0.3), 0.17)
        stud(p, l, s, k.mix("n" + e, 0.45, "n2" + e, 0.2, "m" + e, 0.35), 0.15)
        fr = l.on(k.mix("w" + e, 0.4, "e" + e, 0.3, "g" + e, 0.3), None, -s.w)
        l.press(plane(fr, 0.7).rect((0, 0), 0.38, 0.07, 0.05), 0.16, paint="void")
    # grey blocks between the prongs
    for t0, t1, w, h, m in ((3.3, 5.0, 0.87, 2.42, "coat3"), (5.15, 8.0, 0.83, 2.3, "coat3")):
        a, b = s.axis(t0 * SK), s.axis(t1 * SK)
        fw, sd = s.ray(0), s.ray(90)
        l = p.layer(hull([o + sd * w * x + fw * d for o, e in ((a, 0.16), (b, 0.0)) for x, d in ((1, 0.8), (-1, 0.8), (1, h - 0.3 - e), (-1, h - 0.3 - e), (0.72, h - e), (-0.72, h - e))]), m, 0.05)
        fr = l.on((a + b) / 2 + fw * 5, -fw, -s.w)
        q = plane(fr, 0.8)
        if t0 < 4:
            l.press(q.rect((0, 0), 0.34, 0.07, 0.05), 0.16, paint="void")
        for x in (0.47, -0.47):
            l.press(q.disc((x, 0.25 if t0 > 4 else 0), 0.1), 0.12, paint="void")
    return p


def sling(side):
    """The strap across the back of the calf, with bright bars. Its ends lie under the guards and it goes with the cloth."""
    s = leaner(F.shin)[1]
    p = Part("calf_strap", (2.8, -2.2, -16.4), (13.4, 8.6, -8.4), 0.036, chain(s, 5.0 * SK, np.arange(122, 263, 20)))
    band(p, s, 5.0 * SK, 1.5, -0.45, 1.11, "leather", angles=np.arange(120, 262, 10), soft=0.7, ribs=2)
    for a in (150, 214):
        g = s.frame(5.0 * SK, a, 0.68, 0.7)
        g = Frame(g.o, g.w, -s.w)
        k = p.layer(box(g, 0.24, 0.86, 0.2, 0.07), "metal", 0.035)
        k.press(plane(g, 1).rect((0, 0), 0.08, 0.5, 0.04), 0.12, paint="void")
    g = s.frame(5.0 * SK, 182, 0.72, 0.7)
    k = p.layer(box(Frame(g.o, g.w, -s.w), 0.62, 0.6, 0.18, 0.08), "coat3", 0.04)
    k.press(plane(Frame(g.o, g.w, -s.w), 1).rect((0, 0), 0.36, 0.3, 0.05), 0.09, 0.05)
    return p


def calf(side):
    """Behind the shin guard: a teal panel, a second orange plate, a link down the side."""
    p = Part("calf", (2.8, -2.2, -23.4), (13.4, 8.6, -8.4), 0.036, {"lowerleg_L": 1})
    b_, s = leaner(F.shin)
    v = stand(s, 118, {"a": (-0.88, 2.7, 2.1), "b": (0.7, 2.5, 2.5), "c": (1.4, 3.6, 2.15), "d": (1.35, 5.6, 2.1), "e": (0.65, 6.7, 2.45), "f": (-0.65, 6.5, 2.1)}, 0.6, SK, body=b_)
    c = shield(s, 4, v, [n.split() for n in ("a b e f", "b c d e")], 0.42)
    l = plate(p, c, "mark", (0.15, 0.1), ("b e",), pad=b_, inset=0.16, reach=3)
    for q in (c.cage.mix("a", 0.55, "b", 0.25, "f", 0.2), c.cage.mix("f", 0.55, "e", 0.25, "a", 0.2), c.cage.mix("c", 0.4, "d", 0.4, "b", 0.2)):
        recess(l, l.on(q), 0.085, 0.085, 0.12)
    # orange plate
    pts = {"a0": (0, 7.9, 2.8), "a": (0.85, 7.9, 2.75), "b": (1.15, 6.6, 2.7), "c": (2.25, 6.7, 1.7), "d": (2.3, 8.5, 1.3), "e": (1.2, 9.4, 2.65), "f": (0.95, 14.2, 2.15), "f0": (0, 14.2, 2.25), "g": (1.65, 12.4, 1.2), "k": (1.55, 16.4, 1.0), "k1": (0.95, 15.6, 1.95), "k0": (0, 15.6, 2.05)}
    pts = {n: (a * 0.85, t, h * 0.94) for n, (a, t, h) in pts.items()}
    pts = pts | {n + "'": (-q[0], *q[1:]) for n, q in pts.items() if q[0]}
    v = stand(s, 180, pts, 0.48, SK, body=b_)
    f = [n.split() for n in ("a0 a e f f0", "a b e", "b c d e", "e d g f", "f0 f k1 k0", "f g k k1")]
    f += [[n + "'" if n + "'" in pts else n for n in q] for q in f]
    c = shield(s, 9, v, f, 0.44)
    l = plate(p, c, "accent", (0.16, 0.11), ("a e f", "a' e' f'"), pad=b_, inset=0.22, reach=3)
    k = c.cage
    fr = l.on(k.mix("a0", 0.22, "f0", 0.78), -s.ray(180), -s.w)
    q = plane(fr, 1)
    l.press(q.rect((0, 0), 0.42, 1.15, 0.24), 0.07, 0.06, detail=False)
    l.press(q.rect((0, 0), 0.22, 0.92, 0.12), 0.24, 0.04, paint="void")
    for e in ("", "'"):
        stud(p, l, s, k.mix("c" + e, 0.45, "b" + e, 0.3, "d" + e, 0.25), 0.17)
        stud(p, l, s, k.mix("k1" + e, 0.4, "f" + e, 0.3, "k" + e, 0.3), 0.15)
    # link down the outside, from the wing to the foot of the leg
    q = [s.on(t * SK, a, g, 0.6) for t, a, g in ((8.0, 118, 0.62), (9.2, 126, 0.62), (12.6, 126, 0.6), (14.2, 112, 0.56))]
    f = ribbon(q, s.ray(205), 0.72, 0.4)
    l = p.layer(f, "metal", 0.05)
    l.press(f.cage.rim(0.07), 0.07, 0.12)
    for i in (0, 3):
        g = Frame(q[i], s.ray(118), -s.w)
        k = p.layer(drum(g, 0.46, -0.4, 0.14, taper=0.1), "coat3", 0.03)
        k.press(plane(g, 1).disc((0, 0), 0.16), 0.14, paint="void")
    # strap at the foot of the guards
    band(p, s, 14.6 * SK, 0.7, 0.18, 0.3, "leather", soft=0.6)
    return p


# ---- feet --------------------------------------------------------------------------------------------------

ANKLE = F.at("foot_L")
_d = F.at("toe_L") - ANKLE
_d[2] = 0
SHOE = Frame((ANKLE[0], ANKLE[1], -27.7), _d, (0, 0, 1))  # v inwards, u up, w ahead
FLEX = 5.0  # the ball of the foot, where the toe half turns


def shoe(v, w, u):
    return SHOE.point(v, u, w)


def loop(points, n=6):
    """A closed smooth outline through points."""
    p = [tuple(q) for q in points]
    k = len(p)
    q = curve(p[-3:] + p + p[:3], n)
    return q[3 * n : (3 + k) * n]


# the trainer without its sole, seen from the side (ahead, up) and from above (inwards, ahead)
HEEL = [(-2.2, 0.3), (-2.32, 1.2), (-2.3, 2.2), (-2.12, 3.0), (-1.95, 3.8), (-1.8, 4.6), (-1.7, 8.0)]
INSTEP = [(2.9, 8.0), (2.95, 6.2), (3.2, 5.15), (3.9, 4.42), (4.9, 3.74), (5.9, 3.2), (6.9, 2.86), (7.75, 2.45), (8.28, 1.85), (8.45, 1.2), (8.3, 0.3)]
SIDE = np.vstack([curve(HEEL, 6), curve(INSTEP, 6)])
PLAN = loop([(0.05, -2.4), (1.0, -2.15), (1.55, -1.4), (1.68, -0.2), (1.72, 1.2), (1.88, 2.8), (2.15, 4.4), (2.26, 5.8), (2.02, 7.2), (1.38, 8.08), (0.35, 8.46), (-0.75, 8.28), (-1.62, 7.4), (-2.06, 5.9), (-2.06, 4.4), (-1.86, 2.8), (-1.7, 1.2), (-1.65, -0.2), (-1.5, -1.4), (-0.9, -2.15)])
COLLAR = [(3.5, 5.6), (2.7, 4.85), (1.9, 3.95), (1.0, 3.5), (0.2, 3.48), (-0.5, 3.8), (-1.1, 4.4), (-1.6, 4.5), (-4, 4.3)]  # upper edge, front to back


def last(grow=0.0, round_=1.25):
    """The trainer's outer shape: its side view crossed with its plan, the edge between them rounded, narrower upwards."""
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


def trainer(front_half):
    """Chunky trainer: panelled upper, tan toe wrap and heel cup, one unbroken midsole on square lugs.

    Made in two halves that meet at the ball of the foot, one for the foot bone and one for the toes; the toe half slides
    inside the foot half.
    """
    def make(side):
        p = Part("toe" if front_half else "boot", (3.2, -8.8, -28.2), (15.5, 7.8, -21.6 if not front_half else -23.4), 0.04, {("toe_L" if front_half else "foot_L"): 1})
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        over = lambda half_: Field(lambda *q: cp.abs(SHOE.local(*q)[0] - 0.05) - half_)
        rim = pl.poly(PLAN)
        cut = ahead(4.5) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0  # the sliding part of the toe half is a size smaller
        hollow = rim.grow(-0.55)
        # outsole: a dark core with square tan lugs let into it
        core = [(-2.3, 0.14), (1.1, 0.14), (1.4, 0.4), (2.5, 0.4), (2.8, 0.14), (7.2, 0.14), (8.3, 0.5), (8.8, 1.0), (-2.4, 1.2)]
        p.layer(rim.grow(0.12 + thin) & sv.poly(core) & cut, "rubber", 0.05)
        for a, b in ((6.92, 6.26), (5.68, 4.98), (4.42, 3.76), (3.3, 2.74), (0.9, 0.2), (-0.3, -1.0), (-1.42, -2.1)):
            if (a + b) / 2 > 4.8 if front_half else (a + b) / 2 < 5.0:
                k = p.layer((rim.grow(0.32) & sv.poly([(a, 0.0), (a + 0.03, 0.62), (b - 0.03, 0.62), (b, 0.0)])) - (rim.grow(-0.9) & sv.poly([(20, 0.1), (20, 2), (-20, 2), (-20, 0.1)])), "coat2", 0.05)
                k.press(pl.line([(0.05, -9), (0.05, 12)], 0.12) & below(-27.0), 0.12, 0.08)
        # midsole
        fore = [(10, 1.24), (5.5, 1.24), (5.25, 1.36), (4.7, 1.36), (4.5, 1.24), (3.6, 1.3), (3.05, 1.42), (2.72, 0.94), (2.1, 0.86), (1.4, 1.04), (0.95, 0.96), (1.05, 0.62), (2.5, 0.42), (2.9, 0.5), (10, 0.5)]
        l = p.layer(rim.grow(0.3 + thin) & sv.poly(fore) & cut, "coat2", 0.06)
        l.press(~(rim.grow(1) & sv.poly(fore).grow(-0.1)), 0.09, 0.12)
        l.press(sv.line([(10, 0.9), (4.2, 0.88), (3.3, 0.96)], 0.035), 0.09)
        if not front_half:
            shank = [(3.1, 1.46), (0.9, 1.74), (-0.4, 1.76), (-0.4, 0.95), (2.7, 0.8)]
            l = p.layer(rim.grow(0.16) & sv.poly(shank), "coat3", 0.05)
            l.press(sv.line([(3.1, 1.2), (0.6, 1.42)], 0.04), 0.1)
            heel_ = [(1.2, 0.66), (1.0, 1.06), (0.47, 1.38), (-0.4, 1.46), (-1.4, 1.64), (-5, 1.76), (-5, 0.2), (1.0, 0.2)]
            l = p.layer(rim.grow(0.36) & sv.poly(heel_), "coat3", 0.06)
            l.press(~sv.poly(heel_).grow(-0.1), 0.09, 0.12)
            l.press(sv.line([(0.5, 0.86), (-1.6, 1.0), (-5, 1.02)], 0.05), 0.11)
            wrap = [(1.42, 1.06), (0.78, 1.76), (-1.05, 1.84), (-1.55, 2.5), (-5, 2.62), (-5, 1.66), (-1.4, 1.54), (-0.4, 1.36), (0.5, 1.28)]
            l = p.layer(rim.grow(0.42) & sv.poly(wrap) - rim.grow(-0.2), "coat2", 0.06)
            l.press(~sv.poly(wrap).grow(-0.08), 0.08, 0.12)
            # lug at the back of the heel
            k = p.layer(rim.grow(0.5) & fv.poly([(-0.95, 0.0), (-0.72, 0.95), (0.82, 0.95), (1.05, 0.0)]) & behind(-1.6) - rim.grow(-0.3), "rubber", 0.06)
            k.press(fv.rect((0.05, 0.3), 0.36, 0.4, 0.05) & behind(-1.6), 0.14, 0.06)
        # upper: dark cloth, then the panels that lie on it
        edge = sv.poly([(-4, 0.9), (10, 0.7), (10, 9), (3.5, 9)] + COLLAR)
        l = p.layer(last(thin) & edge & cut & rim.grow(0.24 + thin), "leather", 0.05)
        flank_ = over(9) & Field(lambda *q: 0.62 - cp.abs(SHOE.local(*q)[0] - 0.05))  # clear of the middle, where the laces are
        def patch(poly, mat, lift=0.09, within=None, line=True):
            f = sv.poly(poly).grow(-0.045)
            f = f & within if within else f
            l.press(f, -lift, 0.09, paint=mat)
            if line:
                l.press(f.grow(-0.12).ring(0.018), 0.04, 0.04)
        for q, m in (
            ([(5.98, 1.1), (6.02, 1.85), (5.32, 2.12), (5.22, 1.1)], "coat"), ([(5.16, 1.1), (5.26, 2.1), (4.5, 2.36), (4.36, 1.1)], "coat"), ([(4.3, 1.1), (4.44, 2.36), (3.66, 2.46), (3.5, 1.1)], "coat"),
            ([(5.36, 2.2), (5.42, 3.05), (4.62, 3.3), (4.52, 2.44)], "coat3"), ([(4.46, 2.46), (4.56, 3.34), (3.74, 3.74), (3.62, 2.54)], "coat"), ([(3.44, 1.2), (3.6, 2.5), (3.7, 3.3), (2.96, 3.0), (2.62, 1.5)], "coat3"),
        ):
            patch(q, m, within=flank_)
        # tongue: padded bars across the instep
        for w0, w1 in ((3.1, 3.55), (3.65, 4.15), (4.25, 4.8), (4.95, 5.5), (5.62, 6.1)):
            f = Field(lambda *q, a=w0, b=w1: cp.abs(SHOE.local(*q)[2] - 0.42 * (SHOE.local(*q)[1] - 4.2) * -0.6 - (a + b) / 2) - (b - a) / 2) & over(0.56) & Field(lambda *q: 2.6 - SHOE.local(*q)[1])
            l.press(f, -0.07, 0.12, paint="rubber")
        if front_half:
            # teal toe with a dark window either side, under the tan wrap
            patch([(7.6, 2.0), (7.4, 3.4), (6.15, 3.6), (6.25, 2.45), (6.9, 2.2)], "coat", 0.08)
            shape = [(9, 0.9), (9, 2.3), (7.95, 2.66), (7.5, 2.42), (7.32, 2.02), (6.3, 1.86), (5.98, 1.2), (5.98, 0.9)]
            c = p.layer(last(0.17, 1.0) & sv.poly(shape) & rim.grow(0.34) - last(-0.3), "coat2", 0.06)
            c.press(~sv.poly(shape).grow(-0.1), 0.08, 0.12)
            c.press(sv.line([(9, 1.72), (7.6, 1.62), (6.6, 1.46)], 0.03), 0.08)
            # bumper: a tan arch over a dark lug
            arch = [(-1.62, 0.0), (-1.5, 0.75), (-0.98, 1.62), (1.08, 1.62), (1.6, 0.75), (1.72, 0.0), (1.05, 0.0), (0.98, 0.62), (0.66, 1.08), (-0.56, 1.08), (-0.88, 0.62), (-0.95, 0.0)]
            c = p.layer(rim.grow(0.44) & fv.poly(arch) & ahead(7.2) - rim.grow(-0.4), "coat2", 0.05)
            c.press(~fv.poly(arch).grow(-0.08), 0.07, 0.1)
            c = p.layer(rim.grow(0.38) & fv.poly([(-0.84, 0.06), (-0.8, 0.6), (-0.52, 1.0), (0.62, 1.0), (0.9, 0.6), (0.94, 0.06)]) & ahead(7.4) - rim.grow(-0.4), "rubber", 0.05)
            c.press(fv.rect((0.05, 0.42), 0.3, 0.34, 0.05) & ahead(7.4), 0.14, 0.06)
            c = p.layer(rim.grow(0.38) & sv.poly([(8.9, 0.0), (8.9, 0.9), (7.4, 0.9), (7.46, 0.0)]) & over(9) & Field(lambda *q: 1.0 - cp.abs(SHOE.local(*q)[0] - 0.05)) - rim.grow(-0.6), "coat2", 0.06)
            return p
        l.press(sv.line(COLLAR, 0.26), -0.08, 0.1)  # padded collar
        l.press(sv.line([(w, u - 0.4) for w, u in COLLAR[1:-2]], 0.022), 0.05)
        patch([(-0.05, 2.62), (-0.35, 3.45), (-1.0, 3.98), (-2.6, 3.95), (-2.6, 2.3), (-1.4, 2.4), (-0.9, 2.98)], "coat", 0.1)
        patch([(2.3, 1.7), (1.55, 2.75), (0.2, 2.9), (-0.02, 2.5), (0.5, 1.8)], "leather", 0.07)
        cup = [(0.62, 1.6), (0.0, 2.74), (-0.9, 2.9), (-1.52, 2.0), (-1.4, 1.6)]
        patch(cup, "coat2", 0.15)
        # heel: a dark shell with a framed window between two ridges
        shell = fv.poly([(-1.05, 2.3), (-0.72, 4.3), (0.82, 4.3), (1.15, 2.3)]) & behind(-1.2)
        l.press(shell, -0.14, 0.08, paint="coat3")
        l.press(fv.rect((0.05, 3.2), 0.46, 0.42, 0.06) & behind(-1.2), 0.1, 0.05)
        l.press(fv.rect((0.05, 3.2), 0.3, 0.27, 0.05).ring(0.03) & behind(-1.2), 0.05)
        l.press(fv.line([(-0.34, 4.0), (0.44, 4.0)], 0.05) & behind(-1.2), 0.1)
        # strap over the instep, down to the sole on both sides, with a tab and a tan slider
        diag = [(3.72, 4.9), (2.72, 4.55), (1.62, 2.9), (1.95, 1.5), (2.95, 1.5), (3.0, 2.6)]
        s = p.layer((last(0.2) - last(-0.1)) & sv.poly(diag) & rim.grow(0.42), "metal", 0.045)
        s.press(~sv.poly(diag).grow(-0.09), 0.06, 0.1)
        s.press(sv.poly(diag).grow(-0.2).ring(0.02), 0.045, 0.04, paint="nylon")
        for x in (1, -1):
            e = s.on(shoe(0.05 + 4 * x, 2.55, 3.05), -SHOE.v * x, SHOE.u + SHOE.w * 0.5)
            k = p.layer(box(e, 0.42, 0.2, 0.13, 0.06), "coat2", 0.035)
            k.press(plane(e, 1).rect((0, 0), 0.25, 0.06, 0.04), 0.1, paint="void")
        # lace frame: a tan loop over the tongue with two bars, and a lower block
        a, b = shoe(0.05, 4.92, 3.86), shoe(0.05, 3.82, 4.62)
        up = b - a
        g = Frame((a + b) / 2 + np.cross(SHOE.v, up) / np.linalg.norm(up) * (-0.02), np.cross(SHOE.v, up) * np.sign(np.cross(SHOE.v, up)[2]), up)
        o, i = [(-0.95, 0.62), (0.95, 0.62), (1.12, -0.62), (-1.12, -0.62)], [(-0.68, 0.36), (0.68, 0.36), (0.8, -0.34), (-0.8, -0.34)]
        c = p.layer(slab(g, o, -0.45, 0.24) - slab(g, i, -2, 2), "coat2", 0.05)
        for x in (1, -1):
            c.press(plane(g, 1).rect((0.92 * x, 0), 0.07, 0.24, 0.04), 0.16, paint="void")
        for y in (0.17, -0.14):
            p.layer(capsule(g.point(-0.85, y, 0.02), g.point(0.85, y, 0.02), 0.1), "rubber", 0.0)
        return p
    return make


def yoke(grow=0.0, low=4.62, high=6.05, r=0.3):
    """What fills the ankle's yoke: a closed oval block just inside its plates."""
    def fn(*q):
        v, u, w = SHOE.local(*q)
        k = cp.sqrt((v / 1.92) ** 2 + ((w - 0.48) / 2.16) ** 2)
        a, b = (k - 1) * 1.92 - grow + r, cp.maximum(low - u, u - high) + r
        return cp.minimum(cp.maximum(a, b), 0) + cp.sqrt(cp.maximum(a, 0) ** 2 + cp.maximum(b, 0) ** 2) - r
    return Field(fn)


def ankle(side):
    """Yoke round the ankle: a grey plate over the instep, a bar behind, both hung on a big disc at either side."""
    p = Part("ankle", (4.2, -3.6, -25.2), (13.2, 8.6, -19.6), 0.038, {"lowerleg_L": 1})
    place = lambda v, w, u: shoe(v, w, u)
    M = shoe(0, 0.4, 5.0)
    l = p.layer(yoke(), "rubber", 0.05)
    l.press(Field(lambda *q: cp.abs(SHOE.local(*q)[1] - 5.33) - 0.06), 0.1, 0.1)
    v, f = twin({"m0": (0, 2.7, 6.3), "m": (0.72, 2.66, 6.3), "n0": (0, 3.38, 5.0), "n": (0.72, 3.34, 5.0), "s": (1.66, 1.9, 6.15), "t": (1.74, 2.42, 4.72), "e": (2.05, 0.62, 5.5), "b": (2.08, 0.72, 4.5)},
                ["m0 m n n0", "m s t n", "s e b t"], place)
    c = sheet(v, f, 0.42, False, 0.05, M)
    l = plate(p, c, "metal", (0.13, 0.09), ("m n", "m' n'"), bevel=0.035)
    g = l.on(c.cage.mix("m0", 0.5, "n0", 0.5), None, SHOE.u)
    l.press(plane(g, 0.7).rect((0, 0), 0.48, 0.42, 0.06), -0.07, 0.06)
    l.press(plane(g, 0.7).rect((0, 0), 0.3, 0.05, 0.04), 0.12, paint="void")
    for e in ("", "'"):
        g = l.on(c.cage.mix("s" + e, 0.35, "t" + e, 0.35, "n" + e, 0.3))
        l.press(plane(g, 0.6).disc((0, 0), 0.17).ring(0.035), 0.09)
    v, f = twin({"a0": (0, -1.72, 6.2), "a": (0.8, -1.66, 6.2), "b0": (0, -1.86, 4.72), "b": (0.8, -1.8, 4.72), "c": (1.7, -0.85, 6.0), "d": (1.76, -0.95, 4.62), "e": (2.05, -0.2, 5.5), "g": (2.08, -0.3, 4.5)},
                ["a0 a b b0", "a c d b", "c e g d"], place)
    c = sheet(v, f, 0.4, False, 0.05, M)
    l = plate(p, c, "coat3", (0.13, 0.09), bevel=0.035)
    g = Frame(shoe(0, -1.8, 5.45), -SHOE.w, SHOE.u)
    k = p.layer(box(g, 0.52, 0.86, 0.28, 0.1), "metal", 0.045)
    k.press(plane(g, 1).rect((0, 0), 0.32, 0.6, 0.06), 0.08, 0.05)
    k.press(plane(g, 1).rect((0, 0.3), 0.18, 0.05, 0.04), 0.12, paint="void")
    for s in (1, -1):
        g = Frame(shoe(1.92 * s, 0.2, 4.95), SHOE.v * s, SHOE.u)
        a = p.layer(drum(g, 1.05, -0.6, 0.42, taper=0.12), "coat3", 0.035)
        a.press(plane(g, 1).disc((0, 0), 0.78).ring(0.06), 0.13, 0.05)
        b = p.layer(drum(g, 0.58, -0.3, 0.52, taper=0.14), "metal", 0.03)
        b.press(plane(g, 1).disc((0, 0), 0.38).ring(0.035), 0.08)
        b.press(plane(g, 1).disc((0, 0), 0.14), 0.12, paint="void")
    return p


def gaiter(side):
    """Closed ribbed sleeve from the shin guard into the shoe. Its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.8, -3.2, -26.0), (13, 8, -18.2), 0.04, ["run", (8, 3.5, -22.5), (0, 0, -1), 0.0, 2.0, {"lowerleg_L": 1}, {"foot_L": 1}])
    bare = B.near(p.lo, p.hi)
    skin = Field(lambda *q: bare(*q) + lean(*q) * 0.7, bare.lo, bare.hi)
    s = F.shin
    tube_ = Field(lambda *q: (lambda t, f, o: cp.sqrt((f / 1.1) ** 2 + o * o) - 1.5)(*s._polar(*q)))
    zone = Field(lambda x, y, z: cp.maximum(z + 19.0, -25.4 - z))
    l = p.layer((skin.grow(0.32) | tube_) & zone & (last(-0.14) | above(-23.2)) & (yoke(-0.06, -9, 99) | above(-21.0) | Field(lambda x, y, z: z + 23.5)), "rubber", 0.06)
    for z in np.arange(-24.8, -19.4, 0.5):
        l.press(Field(lambda x, y, w, z=z: cp.abs(w - z - 0.1 * (y - 3)) - 0.07), 0.13, 0.2)
    return p


# ---- garment -----------------------------------------------------------------------------------------------

def suit():
    """Work clothes of dark canvas: loose trousers with tan stitching and a hem above the knee, a sleeve with a cuff, a quilted vest."""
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
    U, A, T, S, X = F.upper, F.fore, F.thigh, F.shin, F.torso
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    trunk = Field(lambda x, y, z: 9.0 - z) - arm
    leg = Field(lambda x, y, z: z - 9.4)
    where = lambda *b: Field(lambda x, y, z: cp.maximum(cp.maximum(cp.maximum(b[0] - x, x - b[1]), cp.maximum(b[2] - y, y - b[3])), cp.maximum(b[4] - z, z - b[5])))

    def stitch(line, along, within, off=0.0, r=0.017, pitch=0.2):
        """A row of tan thread."""
        dash = Field(lambda *p: (lambda s: (cp.abs(s - cp.floor(s) - 0.5) - 0.33) * pitch)(along(*p) / pitch))
        c.piping(Field(lambda *p: cp.abs(line(*p)) - off) if off else line, within & dash, r, 0.035, "nylon")

    def sewn(line, along, within, off=0.14):
        """A flat seam with a row of thread on both sides."""
        c.seam(line, 0.08, 0.035, None, within)
        stitch(line, along, within, off)

    # slimmer where other things lie: throat, waist, under the pouches, knee, foot of the shin
    c.bulk(where(-5, 5, -9, 9, 28.7, 60), -1.6, 1.0)
    c.bulk(where(-9, 5.2, -9, 9, 13.6, 18.4) - arm, -0.35, 1.6)
    c.bulk(where(5.2, 12, -4.6, 3.2, 3.0, 11.0) - arm, -0.5, 3.2)
    c.bulk(leg & inside(T, 9, T.length - 1.2, T.length + 3) | (leg & inside(S, 9, -2.2, 1.5)), -0.5, 1.2)
    c.bulk(leg & inside(S, 9, 9.5, 30), -0.15, 1.5)
    # trousers, not skin: cloth spans the seat, hangs straight from it and ends in a loose hem above the knee
    c.bulk(where(-0.15, 0.2, 1.5, 12, 3.2, 8.8), 0.85, 1.4)
    c.bulk(where(-0.5, 0.5, -1.0, 0.6, 2.6, 4.6), -0.4, 1.0)  # the fork drawn up: pinched between the thighs its edge turns over and shines in a crouch
    c.bulk(where(1.6, 5.2, 3.0, 12, 4.6, 8.4), -0.35, 3.0)
    c.bulk(where(0.0, 9.0, 0.6, 12, 0.0, 4.4) & leg, 0.3, 2.4)
    c.bulk(leg & inside(T, 9, 3.0, 9.4), -0.2, 1.6)
    c.bulk(leg & inside(T, 9, 11.6, 15.0), 0.1, 1.2)
    c.bulk(leg & inside(T, 9, 13.9, 15.0), 0.05, 0.2)
    c.bulk(leg & T.sector(30, 118) & around(T, 7.6, 13.6), -0.3, 1.0)  # the plate lies here
    c.bulk(leg & around(T, 7.6, 9.5), -0.08, 0.4)  # drawn in by the strap
    c.bulk(arm & around(U, 8.0, 10.1), 0.05, 0.7)
    c.bulk(arm & (around(U, 10.4, U.length + 2) | around(A, -2, 0.9)), -0.4, 0.8)  # inside the elbow's barrel
    c.bulk(arm & around(A, 1.4, 9.0) & A.sector(4, 176), -0.2, 0.5)  # under the bracer
    c.bulk(around(U, -1.0, 3.2) & inside(U, 4.5, -1.5, 4) & U.sector(-20, 200), -0.15, 1.0)  # under the shoulder's cap
    c.shapes.append(lambda p, h: h - lean(*p))
    # creases, only where a joint gathers the cloth
    c.folds(arm & around(U, -9, 3.2), U.coil(0.5), 0.26, 1.3, seed=3)
    c.folds((arm & around(U, 6.8, 9.4)) - U.sector(15, 165), U.coil(-0.4), 0.28, 1.0, seed=4)
    c.folds(leg & around(T, 1.0, 6.4) & T.sector(12, 205), T.coil(0.45), 0.24, 1.5, seed=6)
    c.folds(leg & around(T, 10.6, 14.2), T.coil(-0.35), 0.26, 1.15, seed=7)
    c.folds(leg & around(S, 3.0, 13.0), S.coil(0.35), 0.24, 1.2, seed=8)
    slant = lambda x, y, z: (z * 0.83 + cp.abs(x) * 0.56, y, cp.abs(x) * 0.83 - z * 0.56)
    side = Field(lambda x, y, z: cp.maximum(cp.maximum(9.5 - z, z - 23.4), 4.55 + 0.02 * (z - 15.6) ** 2 - x)) - arm
    c.folds((trunk & where(-9, 9, -9, 9, 9.0, 24.0)) - side.grow(0.4), slant, 0.18, 1.3, seed=9)
    # vest: plain front and back, pleated sides, piped along the edge between them
    c.ribs(side, Field(lambda x, y, z: z - 0.12 * cp.abs(y - 0.5)), 0.95, 0.12, 0.2, 0.75, "rubber")
    c.piping(side, trunk & below(23.0), 0.05, 0.08, "leather")
    hole = Field(lambda x, y, z: cp.sqrt((x - 7.6) ** 2 + (z - 24.4) ** 2 + 1e-6))
    ring = lambda r: Field(lambda *p: hole(*p) - r)
    front_ = where(2.0, 7.4, -9, 9, 18.0, 27.6)
    c.seam(ring(3.4), 0.11, 0.06, None, front_ - side)
    stitch(ring(3.7), U.turn(), front_ - side)
    c.seam(ring(4.6), 0.09, 0.05, None, front_ - side)
    # sleeve
    c.quilt(arm & around(U, -1.2, 3.2) & U.sector(20, 175), U.chart(90), 1.25, 0.11)
    sewn(U.ringline(3.3, 0.25), U.turn(), arm)
    for a in (8, 188):
        sewn(U.ray_line(a), U.along(), arm & around(U, 3.4, 9.0))
    c.seam(U.ringline(9.28), 0.12, 0.05, None, arm)
    stitch(U.ringline(9.85), U.turn(), arm)
    stitch(U.ringline(9.55), U.turn(), arm)
    c.ribs(arm & around(U, 10.1, U.length + 0.3), U.along(), 0.6, 0.2, 0.2, 0.7, "rubber")
    c.ribs(arm & around(A, -0.4, 1.8), A.along(), 0.6, 0.2, 0.2, 0.7, "rubber")
    c.folds(arm & around(A, 2.0, 8.6), A.coil(0.4), 0.2, 1.0, seed=5)
    for a in (20, 178):
        sewn(A.ray_line(a), A.along(), arm & around(A, 1.8, 9.0))
    c.ribs(Field(lambda x, y, z: cp.maximum(27.2 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.1 * y), 0.5, 0.15, 0.3, 0.7, "rubber")
    # trousers: fly and seat seams, slanted hip pockets, a yoke behind, long seams down the leg, a patch over the knee
    up = Field(lambda x, y, z: z)
    ahead, behind = Field(lambda x, y, z: y - 0.6), Field(lambda x, y, z: 0.8 - y)
    pocket = front(-0.5).line([(3.0, 11.6), (3.5, 9.6), (6.4, 7.4), (9.5, 5.1)], 0.0)
    c.seam(pocket, 0.12, 0.06, None, ahead)
    stitch(pocket, Field(lambda x, y, z: x - z), ahead, 0.17)
    yoke = rear(-1.2).line([(0.0, 7.7), (2.8, 9.0), (6.6, 9.7), (10.5, 10.4)], 0.0)
    sewn(yoke, Field(lambda x, y, z: x), Field(lambda x, y, z: -1.0 - y))
    legs = leg & around(T, -1.5, 15.0)
    for a, top in ((-42, 9.2), (104, 4.5)):
        sewn(T.ray_line(a), T.along(), legs & below(top))
    sewn(T.ray_line(214), T.along(), legs & below(4.0))
    knee_ = T.sector(-34, 62) & around(T, 11.4, 14.6)
    c.panel(knee_ & leg, 0.1, 0.12, stitch=False, smooth=0.3)
    stitch(knee_.grow(-0.2), Field(lambda *p: T.along()(*p) + T.turn()(*p)), leg)
    c.seam(T.ringline(13.86), 0.13, 0.05, None, leg)
    stitch(T.ringline(14.2), T.turn(), leg)
    stitch(T.ringline(14.75), T.turn(), leg)
    c.ribs(leg & around(T, 15.15, T.length + 0.4), T.along(), 0.6, 0.18, 0.2, 0.7, "rubber")
    c.ribs(leg & around(S, -0.6, 2.4), S.along(), 0.6, 0.18, 0.2, 0.7, "rubber")
    for a in (100, 262):
        sewn(S.ray_line(a), S.along(), leg & around(S, 2.4, 13.2))
    c.ribs(leg & around(S, 13.2, 18), S.along(), 0.6, 0.18, 0.3, 0.7, "rubber")
    return dye_hands(c, F, "leather", "rubber")


PIECES = {"helmet": helmet, "collar": collar, "collar_neck": neck, "collar_neck_ram": rams, "chest": chest, "back": back, "harness": harness, "straps": straps, "abdomen": abdomen, **{f"abdomen_lame{i}": blocks(i) for i in range(3)}, "belt": belt, "pelvis": pelvis, "hanger_rear": rear_pouch}
# A bare head brings its own neck.
YIELDS = {"Head": ("collar_neck", "collar_neck_ram")}

SIDED = {"helmet_aerial": aerial, "abdomen_ram0": ram(-1), "abdomen_ram1": ram(1), "pauldron": pauldron, "pauldron_hem": hem, "armband": armband, "elbow": elbow, "bracer": bracer, "hanger": hanger, "hanger_loops": loops, "thigh": thigh, "thigh_strap": girdle, "poleyn": poleyn, "knee": knee, "greave": greave, "calf": calf, "calf_strap": sling, "ankle": ankle, "gaiter": gaiter, "boot": trainer(False), "toe": trainer(True), **gloves(B, F, "leather", "coat3", "metal", "rubber", trim="coat2")}
