"""Receivers: a bolted listening pod over each ear with a swept aerial fin."""

from body import Body
from forms import *
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Receivers", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
AT = (3.4, 0.14, 33.65)
SEATS = {"ears": {"at": AT, "out": (1, 0, 0), "reach": 1.0, "bone": "head", "rest": 0.15, "most": 1.5}}
VIEWS = {"gear": dict(angles=((20, 5), (70, 8), (110, 8), (200, 5)), center=(3.6, 1.2, 35.4), height=8, width=8, px=1000)}
POD = Frame(AT, (1, 0, 0.0), (0, 0.16, 1))  # sideways is ahead (-y), up leans back a little


def turned(points, x, grow=0.0, shift=(0, 0)):
    return [POD.point(v * (1 + grow) + shift[0], u * (1 + grow) + shift[1], x) for v, u in points]


def pod(side):
    p = Part("ears_receiver", (1.6, -2.4, 31.4), (5.2, 5.8, 41.4), 0.03, {"head": 1})
    seen = plane(POD, 3.0)
    # the cushion takes up the head's shape and the ear
    c = [(-1.0, -1.38), (0.55, -1.48), (1.36, -0.82), (1.36, 0.58), (0.76, 1.28), (-0.66, 1.66), (-1.44, 1.42), (-1.50, -0.72)]
    cushion = p.layer(stacked([turned(c, -1.6, -0.48), turned(c, -0.55, -0.16), turned(c, -0.18, -0.01), turned(c, 0.12), turned(c, 0.22, -0.06)]), "rubber", 0.08)
    for x in (-0.28, -0.52):
        cushion.press(Field(lambda *q, x=x: cp.abs(POD.local(*q)[2] - x) - 0.045), 0.08, 0.05)
    # housing: a dark ring, a shell with a broad chamfer, a dial sunk into it
    p.layer(stacked([turned(c, 0.1, -0.02), turned(c, 0.32, -0.02)]), "coat3", 0.03)
    shell = p.layer(stacked([turned(c, 0.29, 0.05), turned(c, 0.47, 0.05), turned(c, 0.76, -0.20, (0.03, -0.06))]), "coat", 0.04)
    shell.cut(drum(Frame(POD.point(0.06, -0.2, 0), POD.w, POD.u), 0.74, 0.42, 1.4))
    shell.press(seen.disc((0.06, -0.2), 0.80).ring(0.035), 0.08, 0.05)
    dial = Frame(POD.point(0.06, -0.2, -0.15), POD.w, POD.u)
    d = p.layer(drum(dial, 0.66, 0.4, 0.80, taper=0.05), "metal", 0.03)
    d.press(plane(dial, 2).disc((0, 0), 0.50).ring(0.04), 0.08, 0.03, paint="glow")
    cap = p.layer(drum(dial, 0.38, 0.5, 0.96, sides=6, taper=0.08), "coat3", 0.03)
    cap.press(plane(dial, 2).rect((0, 0), 0.05, 0.20, 0.03), 0.1, 0.03, paint="void")
    for v, u in ((0.94, 0.72), (0.52, -1.2), (-0.92, -1.1)):
        p.bolt(shell, POD.point(v, u, 3), 0.11, along=-POD.w)
    # the fin stands in a socket behind the dial and sweeps up and back
    base = Frame(POD.point(-0.74, 1.12, 0.42), POD.w, (0, 0.62, 1))
    s = p.layer(slab(base, [(-0.52, -0.62), (0.42, -0.62), (0.52, -0.1), (0.40, 0.72), (-0.34, 0.95), (-0.55, 0.4)], -0.22, 0.34), "metal", 0.04)
    p.bolt(s, base.point(0.02, 0.12, 3), 0.16, along=-base.w)
    fin = [(-0.50, 0.25), (0.34, 0.25), (0.40, 1.1), (-0.30, 4.6), (-0.62, 4.95), (-0.78, 4.7), (-0.86, 1.9)]
    low, high = -0.06, 0.20
    f = p.layer(slab(base, fin, low, high), "coat", 0.03)
    edge = plane(base, 1).poly(fin)
    f.press(edge.ring(0.09), 0.07, 0.10, detail=False)
    tip = plane(base, 1).poly([(-3, 3.55), (2, 3.05), (2, 7), (-3, 7)])
    f.press(tip.ring(0.03), 0.1, 0.04, paint="void").paint(tip, "accent")
    for u in (1.35, 1.75, 2.15):
        f.press(plane(base, 1).poly([(-0.62, u + 0.16), (0.12, u), (0.09, u + 0.17), (-0.64, u + 0.33)], 0.02), 0.14, 0.04, paint="void")
    # a whip in front of the fin
    a, b = base.point(0.62, 0.0, 0.05), base.point(0.32, 3.3, 0.05)
    p.layer(capsule(a, b, 0.075, 0.04), "steel", 0.0)
    p.layer(capsule(a, a * 0.62 + b * 0.38, 0.14), "rubber", 0.0)
    p.layer(drum(Frame(a, b - a), 0.21, -0.25, 0.22, sides=6), "metal", 0.02)
    # a hook that grips behind the ear
    p.layer(tube(curve([POD.point(-0.9, -0.8, -0.2), POD.point(-1.45, -0.8, -0.75), POD.point(-1.6, -0.4, -1.3), POD.point(-1.55, 0.1, -1.75)], 8), 0.16), "rubber", 0.0)
    return p


PIECES = {}
SIDED = {"ears_receiver": pod}


def suit():
    return None
