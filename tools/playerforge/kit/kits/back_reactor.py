"""Fusion pack: a turbine ring lit from inside, sunk between two shells, over a stack of cooling fins."""

from body import Body
from forms import *
from harness import mount
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Fusion pack", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"back": {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.12, "most": 4.0}}
VIEWS = {"gear": dict(angles=(180, (145, 12), (215, 12), 90), center=(0, 7, 23.5), height=18, width=16, px=1000)}
OUT = (0, 1, 0)
DOWN = (0, -1, 0)


def pack(side):
    p = Part("back_reactor", (-6.2, 4.6, 14.6), (6.2, 11.4, 31.2), 0.045, {"spine4": 1})
    mount(p, 3.0, 17.4, 28.4)
    mid = Frame((0, 9.0, 24.1), OUT)
    # the dark body behind everything
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((2.3, 7.0, 28.6), (3.5, 7.0, 27.2), (3.5, 7.0, 20.8), (2.4, 7.0, 18.2), (2.0, 8.7, 28.0), (3.1, 8.3, 26.4), (3.1, 8.3, 21.6), (2.1, 8.6, 18.4))])
    p.layer(core, "coat3", 0.06)
    # shells left and right of the ring; the ring's seat is cut out of them
    v = {"t0": (0, 8.1, 29.2), "t1": (1.55, 8.1, 29.2), "t2": (3.35, 7.9, 28.0), "u0": (0, 9.5, 27.75), "u1": (1.25, 9.5, 27.75), "e1": (4.1, 8.35, 26.3), "k1": (2.75, 9.75, 25.7),
         "k2": (2.75, 9.75, 22.3), "e2": (4.1, 8.35, 21.7), "w0": (0, 9.5, 20.6), "w1": (1.35, 9.5, 20.6), "b2": (3.1, 8.2, 19.7), "b1": (1.75, 8.7, 19.5), "b0": (0, 8.7, 19.5)}
    c = sheet(v, ["t0 t1 u1 u0", "t1 t2 e1 k1 u1", "k1 e1 e2 k2", "u0 u1 k1 k2 w1 w0", "w1 k2 e2 b2 b1", "w0 w1 b1 b0"], 0.6, inside=(0, 5, 24))
    l = plate(p, c, "coat", (0.2, 0.14), ("k1 e1", "k2 e2", "t1 u1"), sym=True, bevel=0.05)
    l.cut(drum(mid, 2.42, -1.5, 3))
    rim = plane(mid, 3)
    l.press(rim.disc((0, 0), 2.72), 0.12, 0.08, detail=False)
    for a in (45, 135, 225, 315):
        q = np.radians(a)
        p.bolt(l, (3.0 * np.sin(q), 14, 24.1 + 3.0 * np.cos(q)), 0.17, along=DOWN)
    # a mark on each cheek, the right one with print
    side_ = flank(3)
    l.press(side_.poly([(8.55, 25.9), (9.35, 25.5), (9.35, 22.5), (8.55, 22.1)]), -0.1, 0.07)
    l.paint(side_.poly([(8.55, 25.9), (9.35, 25.5), (9.35, 22.5), (8.55, 22.1)]), "mark")
    r = rear(8)
    l.press(r.text("F-04", (0, 20.15), 0.42), 0.02, paint="print")
    l.press(r.poly([(-2.75, 21.6), (-1.95, 21.6), (-1.75, 21.35), (-2.55, 21.35)]), 0.02, paint="accent")
    l.press(r.poly([(-2.45, 21.25), (-1.65, 21.25), (-1.45, 21.0), (-2.25, 21.0)]), 0.02, paint="accent")
    slots(l, Frame((0, 9.0, 28.5), (0, 1, 1)), 3, 0.7, 0.07, 0.3)
    # the ring: a stepped bezel, light behind a cage of vanes, a hub
    bez = p.layer(drum(mid, 2.4, -1.2, 0.95), "metal", 0.04)
    bez.cut(drum(mid, 1.86, 0.1, 2))
    bez.press(rim.disc((0, 0), 2.12).ring(0.03), 0.09)
    for k in range(12):
        q = np.radians(30 * k + 15)
        bez.press(rim.disc((2.12 * np.cos(q), 2.12 * np.sin(q)), 0.075), 0.1, paint="void")
        bez.press(rim.rect((2.3 * np.cos(q + 0.26), 2.3 * np.sin(q + 0.26)), 0.03, 0.12, 0.01, np.degrees(q + 0.26) - 90), 0.05)
    lamp = p.layer(drum(mid, 1.84, -0.4, 0.22), "void", 0.02)
    lamp.press(rim.disc((0, 0), 1.42).ring(0.2), -0.08, 0.05, paint="glow")
    for k in range(9):
        q = np.radians(40 * k)
        a, b = mid.point(0.75 * np.cos(q), 0.75 * np.sin(q), 0.42), mid.point(1.95 * np.cos(q + 0.35), 1.95 * np.sin(q + 0.35), 0.42)
        d = (b - a) / np.linalg.norm(b - a)
        p.layer(box(Frame((a + b) / 2, d, OUT), 0.09, 0.2, np.linalg.norm(b - a) / 2, 0.03), "steel", 0.02)
    boss = p.layer(drum(mid, 0.92, -0.3, 0.72, taper=0.16), "coat2", 0.04)
    boss.cut(drum(mid, 0.5, 0.52, 2, sides=6))
    boss.press(rim.disc((0, 0), 0.72).ring(0.025), 0.07)
    p.layer(drum(mid, 0.34, 0.2, 0.62), "accent", 0.04)
    # cooling fins below, narrower towards the foot
    p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.9, 7.0, 19.9), (1.9, 8.2, 19.9), (1.2, 7.0, 15.7), (1.2, 7.7, 15.7))]), "void", 0.03)
    for i in range(7):
        z, w = 19.1 - 0.52 * i, 2.75 - 0.17 * i
        y = 8.95 - 0.13 * i
        q = [(-w, 6.9), (w, 6.9), (w, y - 0.55), (w - 0.5, y), (0.55, y), (0.4, y - 0.3), (-0.4, y - 0.3), (-0.55, y), (-w + 0.5, y), (-w, y - 0.55)]
        p.layer(slab(Frame((0, 0, z), (0, 0, 1), OUT), q, -0.13, 0.13), "metal", 0.035)
    foot = {"a0": (0, 8.25, 15.85), "a1": (1.35, 8.2, 15.85), "b1": (1.05, 7.75, 15.0), "b0": (0, 7.8, 15.0)}
    plate(p, sheet(foot, ["a0 a1 b1 b0"], 1.1, inside=(0, 5, 15.4)), "coat", (0.14, 0.1), sym=True)
    # pipes from the ring's cheeks into the foot of the fins
    for s in (1, -1):
        way = [(s * 3.35, 8.3, 20.9), (s * 3.75, 8.35, 19.8), (s * 3.55, 8.2, 18.0), (s * 2.6, 7.95, 16.5), (s * 1.4, 7.6, 15.9)]
        m = curve(way, 10)
        hose = p.layer(polyseg(m, 0.36), "rubber", 0.0)
        steps = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(m, axis=0), axis=1))])
        for d in np.arange(0.9, steps[-1] - 0.5, 0.24):
            q = np.array([np.interp(d, steps, m[:, k]) for k in range(3)])
            w = np.array([np.interp(d + 0.1, steps, m[:, k]) for k in range(3)]) - q
            hose.press(slab(Frame(q, w, OUT), [(-0.7, -0.7), (0.7, -0.7), (0.7, 0.7), (-0.7, 0.7)], -0.05, 0.05), 0.09, 0.05)
        p.layer(drum(Frame(m[3], m[4] - m[3]), 0.52, -0.3, 0.3, sides=8), "metal", 0.03)
        p.layer(drum(Frame(m[-6], m[-5] - m[-6]), 0.5, -0.25, 0.25, sides=8), "metal", 0.03)
        # vents on the shoulders, open and lit deep inside
        f = Frame((s * 2.55, 7.75, 28.3), (s * 0.42, 0.3, 1), OUT)
        e = p.layer(drum(f, 0.82, -1.2, 1.45, sides=8, turn=22.5, taper=0.12), "coat3", 0.05)
        e.cut(drum(f, 0.52, 0.2, 3, sides=8, turn=22.5))
        e.press(Field(lambda *q, f=f: cp.abs(f.local(*q)[2] - 0.95) - 0.05), 0.09, 0.05)
        p.layer(drum(f, 0.5, -0.4, 0.45), "glow", 0.0)
        for k in (-0.26, 0, 0.26):
            p.layer(box(Frame(f.point(k, 0, 1.0), f.w, f.u), 0.035, 0.6, 0.2), "metal", 0.0)
    return p


PIECES = {"back_reactor": pack}
SIDED = {}


def suit():
    return None
