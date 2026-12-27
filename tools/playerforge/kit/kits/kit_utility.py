"""Tool kit: a canvas pouch between a torch and a coil of line on a carabiner."""

from body import Body
from forms import *
from harness import LUMBAR, LUMBAR_VIEW, lumbar
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Tool kit", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS, VIEWS = LUMBAR, LUMBAR_VIEW
OUT = (0, 1, 0)


def tools(side):
    p = Part("kit_utility", (-4.7, 4.2, 7.9), (4.7, 9.4, 16.1), 0.03, {"spine1": 1})
    lumbar(p, 3.3)
    pouch(p, Frame((0.1, 6.3, 12.95), OUT), 1.35, 1.35, 1.35)
    # torch on the wearer's right, lens down, in two spring clips
    f = Frame((-2.55, 7.15, 13.2), (0.04, 0, -1), OUT)
    t = p.layer(drum(f, 0.42, -1.9, 1.2), "metal", 0.04)
    for k in range(9):
        t.press(Field(lambda *q, k=k: cp.abs(f.local(*q)[2] + 0.1 - 0.13 * k) - 0.035), 0.07, 0.04)
    head = p.layer(drum(f, 0.62, 1.15, 2.2, taper=-0.12), "coat3", 0.05)
    head.cut(drum(f, 0.5, 2.02, 3))
    for k in range(10):
        q = np.radians(36 * k)
        w = f.v * np.cos(q) + f.u * np.sin(q)
        head.press(box(Frame(f.point(0, 0, 1.65) + w * 0.64, w, f.w), 0.06, 0.28, 0.2), 0.1, 0.05)
    p.layer(drum(f, 0.5, 1.7, 2.08), "glow", 0.02)
    p.layer(drum(f, 0.36, -2.15, -1.8), "rubber", 0.05)
    for z in (-1.2, 0.75):
        c = p.layer(box(Frame(f.point(0, -0.12, z), f.w, f.u), 0.56, 0.52, 0.2, 0.1), "coat3", 0.05)
        c.cut(slab(Frame(f.point(0, 0, z), f.w, f.u), [(-0.3, 0.2), (0.3, 0.2), (0.3, 1), (-0.3, 1)], -1, 1))
    # coil of line on the left, on a carabiner
    o = np.array((2.75, 7.1, 12.5))
    for k in range(5):
        a = 0.09 * (k - 2)
        g = Frame(o + np.array((0.08 * (k % 2), 0.2 * (k - 2), 0.05 * ((k * 2) % 3))), (0.12 * (k - 2) * 0.4, 1, a * 0.4), (0, 0, 1))
        ring = [g.point(np.cos(t) * (0.78 + 0.03 * k), np.sin(t) * (1.35 - 0.03 * k), 0.05 * np.sin(3 * t + k)) for t in np.linspace(0, 2 * np.pi, 40)]
        r = p.layer(polyseg(ring, 0.125), "accent" if k % 2 == 0 else "nylon", 0.0)
    wrap = p.layer(box(Frame(o + (0, 0, 0.2), (0, 0, 1), OUT), 1.05, 0.72, 0.2, 0.2) - box(Frame(o + (0, 0, 0.2), (0, 0, 1), OUT), 0.62, 0.3, 1, 0.1), "nylon", 0.05)
    k = wire(p, Frame((2.75, 7.2, 14.05), OUT), 0.45, 0.72, 0.11, 0.42, "steel")
    p.layer(drum(Frame((2.31, 7.2, 14.05), (0, 0, 1)), 0.17, -0.3, 0.3), "metal", 0.03)
    # screwdriver and pliers' handles stick out of a sleeve behind the pouch
    for x, r_, h, m in ((-1.0, 0.2, 1.05, "accent"), (-0.42, 0.17, 0.85, "coat3"), (1.05, 0.22, 0.75, "metal")):
        g = Frame((x, 6.75, 14.4), (0.05 * np.sign(x), 0.04, 1), OUT)
        s = p.layer(drum(g, r_, -0.6, h, sides=6), m, 0.05)
        p.layer(drum(g, r_ * 0.75, h - 0.05, h + 0.12), "rubber", 0.04)
    sl = p.layer(box(Frame((0, 6.6, 13.9), OUT), 1.55, 0.7, 0.32, 0.1), "leather", 0.06)
    sl.press(rear(6).line([(-1.5, 14.45), (1.5, 14.45)], 0.03), 0.06)
    return p


PIECES = {"kit_utility": tools}
SIDED = {}


def suit():
    return None
