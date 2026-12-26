"""Scabbard: a long blade across the back, hilt over the right shoulder, held by two clamps on a slim carrier."""

from body import Body
from forms import *
from harness import mount
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Scabbard", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"back": {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.12, "most": 4.0}}
VIEWS = {"gear": dict(angles=(180, (145, 12), (215, 12), 90), center=(0, 7, 24.0), height=28, width=20, px=1100)}
OUT = (0, 1, 0)


def pack(side):
    p = Part("back_scabbard", (-9.4, 4.6, 9.8), (7.4, 10.2, 38.2), 0.045, {"spine4": 1})
    mount(p, 1.9, 19.4, 27.6, pads=((1.35, 26.0, 1.0), (1.35, 20.9, 0.95)))
    # x runs across the blade, y along it towards the hilt
    ax = Frame((0.15, 8.1, 23.3), OUT, (-0.44, 0.03, 0.9))
    at = lambda v, u, w=0.0: ax.point(-v, u, w)  # v to the wearer's left
    flat = plane(ax, 4)
    P = lambda pts: [(-v, u) for v, u in pts]
    # the sheath: a dark inner, two shells with a gap between them, a shoe at the tip and a throat
    inner = [(-0.95, 5.9), (0.95, 5.9), (0.95, -10.4), (0.2, -12.1), (-0.95, -11.2)]
    p.layer(slab(ax, P(inner), -0.42, 0.42, 0.0), "coat3", 0.08)
    up = [(-1.18, 4.6), (1.18, 4.6), (1.18, 0.2), (0.62, -0.5), (-1.18, -0.5)]
    lo = [(-1.18, -0.8), (0.52, -0.8), (1.18, -0.1), (1.18, -8.4), (0.5, -9.2), (-1.18, -9.2)]
    tip = [(-1.22, -9.6), (0.42, -9.6), (1.22, -8.8), (1.22, -10.6), (0.35, -12.55), (0.0, -12.55), (-1.22, -11.5)]
    shells = []
    for pts, mat in ((up, "mark"), (lo, "coat"), (tip, "metal")):
        l = p.layer(slab(ax, P(pts), -0.62, 0.62), mat, 0.05)
        for s in (1, -1):  # a ridge along the middle: the faces fall away to both edges
            l.keep(half(ax.w * s + 0.17 * ax.v, at=ax.o + ax.w * s * 0.6))
            l.keep(half(ax.w * s - 0.17 * ax.v, at=ax.o + ax.w * s * 0.6))
        l.press(flat.poly(P(pts)).ring(0.09), 0.08, 0.1, detail=False)
        shells.append(l)
    a, b, t = shells
    a.press(flat.poly(P([(-0.62, 3.9), (0.62, 3.9), (0.62, 0.7), (0.2, 0.2), (-0.62, 0.2)])).ring(0.028), 0.1)
    a.press(flat.text("VX", (0, 3.2), 0.55, 180), 0.02, paint="print")
    a.press(flat.rect((0, 1.7), 0.16, 0.95, 0.08), 0.02, paint="accent")
    for k in range(6):
        b.press(flat.rect((0, -2.6 - 0.62 * k), 0.42, 0.13, 0.1), 0.24, paint="void")
    b.press(flat.line(P([(0.0, -6.5), (0.0, -8.8)]), 0.03), 0.09)
    b.press(flat.line(P([(-1.2, -6.2), (0.0, -6.5), (1.2, -6.2)]), 0.026), 0.09)
    for v, u in ((-0.8, -8.75), (0.8, -8.0), (-0.8, -1.25), (0.8, -0.9)):
        p.bolt(b, Frame(b.on(at(v, u, 3), -ax.w).o, ax.w, ax.u), 0.14)
    p.bolt(t, Frame(t.on(at(-0.7, -10.2, 3), -ax.w).o, ax.w, ax.u), 0.16)
    # a light along the edge shows the blade is live
    edge = Frame(at(1.18, -4.6), -ax.v, ax.u)
    b.press(plane(edge, 1).rect((0, 0), 0.09, 3.1, 0.08), 0.12, paint="glow")
    throat = p.layer(slab(ax, P([(-1.3, 5.9), (1.3, 5.9), (1.3, 4.85), (1.05, 4.5), (-1.05, 4.5), (-1.3, 4.85)]), -0.78, 0.78), "metal", 0.05)
    throat.press(flat.line(P([(-1.3, 5.25), (1.3, 5.25)]), 0.03), 0.1)
    for v in (-0.7, 0.7):
        throat.press(flat.disc((-v, 5.58), 0.1), 0.12, paint="void")
    # hilt: guard, wrapped grip, pommel
    g = p.layer(slab(ax, P([(-1.95, 6.55), (-1.6, 6.95), (1.6, 6.95), (1.95, 6.55), (1.75, 6.12), (0.7, 5.98), (-0.7, 5.98), (-1.75, 6.12)]), -0.62, 0.62), "steel", 0.05)
    g.press(flat.poly(P([(-1.5, 6.62), (1.5, 6.62), (1.35, 6.28), (-1.35, 6.28)])), 0.08, paint="coat3")

    def grip(*q):
        v, u, w = ax.local(*q)
        k = 1 + 0.08 * cp.cos((u - 9.4) * 1.05)
        d = cp.sqrt((v / 1.32) ** 2 + w**2) / k - 0.5
        return cp.maximum(d, cp.abs(u - 9.4) - 2.6)

    h = p.layer(Field(grip, *ax.box(0.9, 12.2, (-0.7, 0.7))), "leather", 0.05)
    h.press(Field(lambda *q: (lambda v, u, w: cp.abs((u + cp.sign(w) * v * 0.62 + 40) % 0.62 - 0.31) - 0.07)(*ax.local(*q)), *ax.box(1, 12.1, (-1, 1))), 0.09, 0.09)
    h.press(Field(lambda *q: (lambda v, u, w: cp.abs((u - cp.sign(w) * v * 0.62 + 40) % 0.62 - 0.31) - 0.07)(*ax.local(*q)), *ax.box(1, 12.1, (-1, 1))), 0.09, 0.09)
    for u in (7.15, 11.75):
        p.layer(slab(ax, [(-0.78, u - 0.2), (0.78, u - 0.2), (0.78, u + 0.2), (-0.78, u + 0.2)], -0.6, 0.6), "metal", 0.08)
    m = p.layer(slab(ax, P([(-0.62, 11.95), (0.62, 11.95), (0.95, 12.5), (0.6, 13.2), (-0.6, 13.2), (-0.95, 12.5)]), -0.6, 0.6), "steel", 0.09)
    m.press(flat.disc((0, 12.55), 0.28), 0.12, 0.06, paint="accent")
    # clamps: a block on the carrier, a jaw round the sheath, a cam lever
    for u in (2.6, -5.0):
        f = Frame(at(0, u), ax.w, ax.u)
        jaw = slab(f, [(-1.55, 0.55), (1.55, 0.55), (1.55, -0.55), (-1.55, -0.55)], -1.2, 0.92) - slab(f, [(-1.22, 1), (1.22, 1), (1.22, -1), (-1.22, -1)], -0.66, 0.66)
        l = p.layer(jaw, "coat3", 0.06)
        l.press(plane(f, 3).rect((0, 0), 0.9, 0.28, 0.08), 0.1, 0.07)
        for s in (1, -1):
            p.bolt(l, Frame(f.point(s * 1.25, 0, 0.92), f.w, f.u), 0.17)
        p.layer(box(Frame(f.point(0.1, 0, 1.0), f.w, f.u), 0.72, 0.2, 0.13, 0.08), "accent", 0.03)
    return p


PIECES = {"back_scabbard": pack}
SIDED = {}


def suit():
    return None
