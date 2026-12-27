"""Specter visor: a hard band over the eyes from temple to temple, a dark strip in it and one lit line."""

from body import Body
from forms import *
from rig import Rig
from wrap import SEAT, Wrap, strap

SEX, TITLE, CLASS, ON = "male", "Specter visor", "Gear", "trooper"
FACE = True
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"visor": SEAT}
VIEWS = {"gear": dict(angles=(0, (35, 6), 90, (160, 15)), center=(0, -1, 34.6), height=6, width=9, px=1000)}
W = Wrap(3.24, 3.30, -2.0, lean=0.07, bulge=0.008)
BAND = [(0, 35.44), (2.2, 35.58), (4.6, 35.60), (6.2, 35.50), (7.1, 35.42), (7.25, 35.0), (6.6, 34.8), (5.6, 34.2), (4.4, 33.78), (3.0, 33.4), (1.62, 33.28), (0.9, 33.66), (0.45, 34.0), (0, 34.1)]


def band(side):
    p = Part("visor_specter", (-4.1, -6.3, 32.6), (4.1, 3.9, 36.5), 0.03, {"head": 1})
    whole = W.draw(BAND, 0.04)
    seal = p.layer(W.layer(whole.grow(-0.16), -1.05, 0.04), "rubber", 0.05)
    seal.press(Field(lambda *q: cp.abs(W.local(*q)[2] + 0.16) - 0.04), 0.08, 0.05)
    s = p.layer(W.layer(whole, -0.3, 0.26), "coat", 0.03)
    s.press(whole.ring(0.13), 0.12, 0.26, detail=False)
    # the dark strip with the line in it
    line = [(0, 34.62), (0.55, 34.86), (3.4, 34.84), (4.9, 35.0), (5.6, 35.06)]
    strip = W.draw([(0, 34.86), (0.45, 35.06), (3.4, 35.12), (5.1, 35.26), (5.95, 35.24), (5.8, 34.94), (4.95, 34.72), (3.4, 34.5), (0.75, 34.52), (0, 34.22)])
    s.cut(strip)
    p.layer(W.layer(strip.grow(0.1), -0.4, 0.11), "visor", 0.03)
    p.layer(W.layer(W.both(line, 0.062), 0.0, 0.17), "glow", 0.02)
    # a brow plate above it and the joint that parts the cheeks from it
    top = W.draw([(0, 35.52), (2.2, 35.68), (4.5, 35.68), (5.3, 35.58), (4.8, 35.36), (3.4, 35.22), (1.1, 35.18), (0.55, 35.1), (0, 34.88)])
    b = p.layer(W.layer(top, 0.12, 0.40), "coat2", 0.03)
    b.press(top.ring(0.08), 0.09, 0.14, detail=False)
    b.press(W.chart.line([(0, 34), (0, 37)], 0.024), 0.09, 0.05)
    b.press(W.spots([(3.5, 35.39), (4.3, 35.46), (4.24, 35.57), (3.5, 35.52)]), 0.1, 0.03, paint="void")
    s.press(W.both([(1.9, 34.5), (2.35, 33.3)], 0.024), 0.09, 0.05)
    s.press(W.both([(5.05, 34.74), (5.4, 34.0)], 0.024), 0.09, 0.05)
    s.press(W.spots([(3.9, 34.1), (4.75, 34.36), (4.68, 34.48), (3.84, 34.22)]), 0.05, 0.03, paint="accent")
    for k in (1, -1):
        p.bolt(s, W.on(k * 6.42, 35.12, 0.26), 0.15)
        p.layer(slab(W.on(k * 6.95, 35.2, 0.12), [(-0.16, -0.36), (0.16, -0.36), (0.16, 0.36), (-0.16, 0.36)], -0.18, 0.22), "metal", 0.04)
    strap(p, -0.12, (35.2, 35.3), 0.5)
    return p


PIECES = {"visor_specter": band}
SIDED = {}


def suit():
    return None
