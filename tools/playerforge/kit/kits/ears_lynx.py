"""Lynx ears: two pointed sensor vanes on a hinge, a dark dish with a lit slit inside, a blade for the tuft."""

from body import Body
from clamp import FOOT, SEAT, foot, hinge, rod
from forms import *
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Lynx ears", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"ears": SEAT}
VIEWS = {"gear": dict(angles=((20, 5), (70, 8), (150, 10), (200, 5)), center=(2.8, 0.4, 39.4), height=9.5, width=7, px=1000)}
EAR = Frame((2.82, 0.45, 37.3), (0.36, -1, 0.06), (0.17, 0.13, 1))  # looks ahead and a little outwards, leans back


def q(s, u, n=0.0):
    """A point of the ear: s outwards across it, u up along it, n towards the front."""
    return EAR.point(-s, u, n)


def ear(side):
    p = Part("ears_lynx", (0.3, -2.6, 34.6), (6.0, 3.6, 45.4), 0.03, {"head": 1})
    foot(p)
    hinge(p, Frame(q(0.03, 0.05, -0.12), EAR.v, EAR.u))
    p.layer(hull([q(s, u, n) for s in (-0.5, 0.52) for u, n in ((0.1, 0.12), (0.1, -0.45), (0.8, 0.0), (0.8, -0.5))]), "coat3", 0.05)
    rod(p, FOOT.point(-1.22, -0.1, 0.42), q(-0.05, 1.05, -1.0), 0.08)
    # the vane: a folded shell that opens to the front, its back a ridge
    rows = {  # height, inner lip, inner back, ridge, outer back, outer lip as (across, ahead)
        "a": (0.35, (-1.14, 0.40), (-0.74, -0.40), (0.0, -0.74), (0.78, -0.40), (1.22, 0.34)),
        "b": (1.45, (-1.40, 0.46), (-0.86, -0.46), (0.0, -0.82), (0.96, -0.44), (1.58, 0.36)),
        "c": (3.05, (-0.80, 0.34), (-0.46, -0.32), (0.02, -0.56), (0.56, -0.30), (0.98, 0.26)),
        "d": (4.75, (-0.13, 0.12), (-0.07, -0.12), (0.03, -0.20), (0.12, -0.12), (0.18, 0.10)),
    }
    v = {f"{r}{i}": q(s, h, n) for r, (h, *c) in rows.items() for i, (s, n) in enumerate(c)}
    f = [f"{a}{i} {a}{i + 1} {b}{i + 1} {b}{i}" for a, b in ("ab", "bc", "cd") for i in range(4)]
    c = sheet(v, f, 0.26, mirror=False, inside=q(0.1, 2.0, 3))
    l = plate(p, c, "coat", (0.13, 0.07), ("c0 c1 c2 c3 c4",), bevel=0.035, seam=0.024, depth=0.1)
    # the dark dish inside it
    v = {"a0": q(-0.80, 0.42, 0.06), "a1": q(0.0, 0.42, -0.34), "a2": q(0.88, 0.42, 0.06),
         "b0": q(-0.96, 1.45, 0.08), "b1": q(0.0, 1.45, -0.38), "b2": q(1.10, 1.45, 0.06),
         "c0": q(-0.46, 3.05, 0.09), "c1": q(0.03, 3.05, -0.17), "c2": q(0.58, 3.05, 0.06), "d": q(0.04, 4.35, 0.03)}
    dish = p.layer(sheet(v, ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 c1 c0", "b1 b2 c2 c1", "c0 c1 d", "c1 c2 d"], 0.22, mirror=False, inside=q(0, 2, -3)), "coat3", 0.03)
    face = plane(EAR, 1.2)
    for k in range(5):  # louvres that rise from the middle to the lips
        u = 0.62 + 0.5 * k
        for s in (1, -1):
            dish.press(face.line([(s * 0.24, u), (s * 1.5, u + 0.72)], 0.045), 0.12, 0.05, paint="void")
    slit = p.layer(hull([q(s * w, u, n) for s in (1, -1) for u, w, n in ((0.8, 0.14, -0.45), (0.8, 0.14, -0.14), (3.2, 0.10, -0.34), (3.2, 0.10, -0.04), (3.55, 0.02, -0.06), (0.5, 0.03, -0.14))]), "metal", 0.02)
    slit.press(face.poly([(-0.06, 0.85), (0.06, 0.85), (0.045, 3.12), (-0.045, 3.12)]), 0.06, 0.03, paint="glow")
    # a second plate wraps the outer edge at the back: the fold every cat has low on its ear
    back = lambda s, u, n: q(s, u, n - 0.15)
    v = {"a1": back(-0.62, 0.80, -0.43), "a2": back(0.0, 0.70, -0.78), "a3": back(0.86, 0.62, -0.42), "a4": back(1.46, 0.72, 0.36),
         "b1": back(-0.80, 1.45, -0.46), "b2": back(0.0, 1.45, -0.84), "b3": back(1.02, 1.45, -0.44), "b4": back(1.74, 1.45, 0.40),
         "c1": back(-0.52, 2.45, -0.38), "c2": back(0.0, 2.85, -0.62), "c3": back(0.70, 2.62, -0.36), "c4": back(1.42, 2.2, 0.36)}
    c = sheet(v, ["a1 a2 b2 b1", "a2 a3 b3 b2", "a3 a4 b4 b3", "b1 b2 c2 c1", "b2 b3 c3 c2", "b3 b4 c4 c3"], 0.2, mirror=False, inside=q(0.1, 2.0, 3))
    m = plate(p, c, "mark", (0.12, 0.07), ("b3 b4",), bevel=0.03)
    for s, u in ((0.5, 1.0), (0.42, 2.35)):
        p.bolt(m, q(s, u, -5), 0.12, along=EAR.w)
    # the tuft: a blade that carries the aerial, held by a tapered ferrule
    t = np.linspace(0, 1, 8)
    way = [(0.03 + 0.30 * x ** 2, 4.3 + 3.0 * x, -0.80 * x ** 2.2) for x in t]
    wide = 0.05 + 0.27 * np.interp(t, [0, 0.35, 0.7, 1], [0.8, 1.0, 0.62, 0.0])
    a, b = [np.array([q(s + d * w, u, n + d * 0.2 * w) for (s, u, n), w in zip(way, wide)]) for d in (-1, 1)]
    leaf = [hull([x + EAR.w * k * h for j, h in ((i, hi), (i + 1, lo)) for x in (a[j], b[j]) for k in (1, -1)]) for i, (hi, lo) in enumerate(zip(0.09 - 0.05 * t, 0.09 - 0.05 * t[1:]))]
    blade = p.layer(union(*leaf), "coat3", 0.02)
    blade.press(polyseg([q(*w) for w in way], 0.035), 0.06, 0.04)
    ring = lambda u, w, d, n: [q(0.035 + s * w, u, n + t * d) for s, t in ((1, 0.5), (0.5, 1), (-0.5, 1), (-1, 0.5), (-1, -0.5), (-0.5, -1), (0.5, -1), (1, -0.5))]
    g = p.layer(stacked([ring(3.95, 0.50, 0.30, 0.0), ring(4.45, 0.36, 0.25, 0.0), ring(5.05, 0.30, 0.17, -0.02)]), "metal", 0.03)
    g.press(Field(lambda *x: cp.abs(EAR.local(*x)[1] - 4.62) - 0.09), 0.04, 0.04, paint="accent")
    p.bolt(g, q(0.04, 4.25, 5), 0.10, along=-EAR.w)
    return p


PIECES = {}
SIDED = {"ears_lynx": ear}


def suit():
    return None
