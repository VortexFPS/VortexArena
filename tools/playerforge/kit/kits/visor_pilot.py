"""Ballistic glasses: one curved lens under a slim brow bar, on arms that hook behind the ears."""

from body import Body
from forms import *
from rig import Rig
from wrap import SEAT, Wrap, hook

SEX, TITLE, CLASS, ON = "male", "Ballistic glasses", "Gear", "trooper"
FACE = True
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"visor": SEAT}
VIEWS = {"gear": dict(angles=(0, (35, 6), 90, (160, 15)), center=(0, -2.4, 34.6), height=6, width=8, px=1000)}
W = Wrap(3.22, 3.38, -2.05, lean=0.10, bulge=0.012)
LENS = [(0, 35.14), (1.5, 35.28), (3.2, 35.26), (4.5, 35.06), (4.62, 34.6), (4.15, 34.0), (3.05, 33.28), (1.95, 33.0), (1.18, 33.2), (0.78, 33.78), (0.42, 34.2), (0, 34.32)]


def glasses(side):
    p = Part("visor_pilot", (-3.9, -6.2, 32.4), (3.9, 2.0, 36.1), 0.03, {"head": 1})
    lens = p.layer(W.layer(W.draw(LENS, 0.04), -0.07, 0.05), "visor", 0.02)
    lens.press(W.draw(LENS, 0.04).ring(0.07), 0.04, 0.08)
    lens.press(W.both([(4.3, 34.05), (3.12, 33.42), (2.0, 33.16), (1.3, 33.36)], 0.02), 0.03, 0.03)
    # the bar along the brow, thicker towards the hinges
    bar = [(0, 35.30), (1.5, 35.46), (3.2, 35.47), (4.55, 35.36), (5.05, 35.28), (5.05, 34.52), (4.72, 34.42), (4.35, 34.82), (3.2, 35.02), (1.5, 35.02), (0.5, 34.92), (0, 34.82)]
    b = p.layer(W.layer(W.draw(bar), -0.16, 0.15), "coat", 0.03)
    b.press(W.draw(bar).ring(0.07), 0.06, 0.09)
    for k in range(3):
        s = 1.9 + 0.42 * k
        b.press(W.spots([(s, 35.15), (s + 0.26, 35.15), (s + 0.34, 35.33), (s + 0.08, 35.33)]), 0.14, 0.03, paint="void")
    b.press(W.spots([(3.42, 35.14), (4.2, 35.03), (4.28, 35.2), (3.5, 35.31)]), 0.04, 0.03, paint="accent")
    # soft parts: a brow pad behind the bar, a saddle on the nose
    p.layer(W.layer(W.draw([(0, 35.22), (1.5, 35.37), (3.2, 35.36), (4.3, 35.24), (4.3, 35.0), (3.2, 35.12), (1.5, 35.14), (0, 35.0)]), -0.55, -0.1), "rubber", 0.05)
    p.layer(W.layer(W.draw([(0, 34.6), (0.42, 34.46), (0.84, 33.95), (1.12, 33.36), (0.92, 33.26), (0.62, 33.68), (0.34, 34.08), (0, 34.22)]), -0.75, -0.02), "rubber", 0.05)
    for s in (1, -1):
        k = np.array((s, 1, 1))
        flat = Frame((0, 0, 0), (s, 0, 0))  # sideways is ahead, on either side
        poly = lambda q: [(-y * s, z) for y, z in q]
        # the hinge and the arm
        h = p.layer(slab(flat, poly([(-2.62, 34.5), (-2.62, 35.3), (-1.95, 35.24), (-1.95, 34.56)]), 3.0, 3.42), "metal", 0.035)
        h.press(plane(Frame((3.42 * s, -2.28, 34.9), (s, 0, 0)), 0.2).rect((0, 0), 0.025, 0.6), 0.1, 0.03)
        p.bolt(h, (3.8 * s, -2.1, 34.9), 0.10, along=(-s, 0, 0))
        a = p.layer(hull([(x * s, y, z) for x, y, z in ((3.12, -2.0, 34.62), (3.40, -2.0, 34.62), (3.12, -2.0, 35.2), (3.40, -2.0, 35.2), (3.14, -0.35, 34.84), (3.30, -0.35, 34.84), (3.14, -0.35, 35.14), (3.30, -0.35, 35.14))]), "coat3", 0.03)
        a.press(plane(flat, 9).poly(poly([(-1.8, 34.78), (-1.8, 35.05), (-0.9, 35.06), (-0.75, 34.93), (-0.9, 34.84)])), -0.05, 0.05)
        hook(p, s, -0.6)
    return p


PIECES = {"visor_pilot": glasses}
SIDED = {}


def suit():
    return None
