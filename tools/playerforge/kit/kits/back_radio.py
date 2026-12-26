"""Field radio: a hard case on a tube frame, a blanket roll under it, a battery and a pouch at its sides, a whip antenna."""

from body import Body
from forms import *
from harness import mount
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Field radio", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"back": {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.12, "most": 4.0}}
VIEWS = {"gear": dict(angles=(180, (145, 12), (215, 12), 90), center=(0, 7, 24.5), height=20, width=16, px=1000)}
OUT = (0, 1, 0)
BONE = {"spine4": 1}


def pack(side):
    p = Part("back_radio", (-6.4, 4.6, 14.8), (6.4, 11.2, 30.4), 0.045, BONE)
    mount(p, 3.0, 18.0, 28.3)
    # tube frame, bent back at the foot to carry the roll
    run = [(0, 6.75, 29.55), (1.7, 6.75, 29.55), (2.75, 6.75, 29.1), (3.3, 6.75, 28.1), (3.3, 6.75, 24.0), (3.3, 6.75, 19.0), (3.2, 6.85, 17.6), (3.05, 7.6, 16.6), (2.9, 9.1, 16.35), (2.8, 9.75, 16.75)]
    p.layer(tube(run, 0.25).sym(), "metal", 0.0)
    for z in (27.3, 18.6):
        p.layer(capsule((-3.3, 6.75, z), (3.3, 6.75, z), 0.2), "metal", 0.0)
        for s in (1, -1):
            p.layer(drum(Frame((s * 3.3, 6.75, z), (0, 0, 1), OUT), 0.38, -0.32, 0.32), "coat3", 0.04)
    p.layer(drum(Frame((0, 6.75, 29.55), (1, 0, 0)), 0.36, -1.05, 1.05), "rubber", 0.05).press(flank().poly([(6, 29), (7.5, 29), (7.5, 30), (6, 30)]), 0.0)
    # the case: a dark core and shells round it
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((3.15, 7.0, 27.4), (2.1, 7.0, 28.35), (3.15, 7.0, 19.1), (3.15, 8.7, 27.0), (2.0, 8.4, 28.1), (3.15, 8.7, 19.4), (2.2, 9.6, 26.4), (2.2, 9.6, 20.4))])
    dark = p.layer(core, "coat3", 0.06)
    v = {"t0": (0, 8.35, 28.7), "t1": (1.95, 8.35, 28.7), "t2": (3.05, 8.1, 27.75), "s0": (0, 10.05, 27.0), "s1": (1.75, 10.05, 27.0), "e1": (3.6, 8.75, 26.3),
         "m0": (0, 10.3, 20.9), "m1": (1.95, 10.3, 20.9), "e2": (3.6, 8.75, 20.7), "b0": (0, 9.35, 19.05), "b1": (2.05, 9.35, 19.05), "b2": (3.15, 8.7, 19.55)}
    c = sheet(v, ["t0 t1 s1 s0", "t1 t2 e1 s1", "s0 s1 m1 m0", "s1 e1 e2 m1", "m0 m1 b1 b0", "m1 e2 b2 b1"], 0.55, inside=(0, 5, 23))
    l = plate(p, c, "coat", (0.2, 0.14), ("s0 s1", "m0 m1 e2"), sym=True, bevel=0.05)
    r = rear(8)
    # a raised lid with a cut corner, held by four bolts
    lid = [(-1.55, 26.65), (1.55, 26.65), (1.55, 23.75), (1.1, 23.3), (-1.55, 23.3)]
    l.press(r.poly(lid), -0.14, 0.1, detail=False)
    l.press(r.poly(lid).ring(0.03), 0.1)
    for x, z in ((-1.25, 26.35), (1.25, 26.35), (-1.25, 23.6), (1.25, 24.0)):
        p.bolt(l, (x, 14, z), 0.15, along=(0, -1, 0))
    l.press(r.text("RT-7", (-0.15, 25.55), 0.62), 0.02, paint="print")
    l.press(r.rect((-0.15, 24.75), 0.95, 0.05), 0.02, paint="print")
    l.press(r.rect((-0.62, 24.45), 0.48, 0.05), 0.02, paint="print")
    # the console: a sunk tray with a lit read-out, two knobs and a row of switches
    tray = [(-1.65, 22.85), (0.35, 22.85), (0.35, 21.65), (-0.05, 21.25), (-1.65, 21.25)]
    l.press(r.poly(tray), 0.3, 0.07, paint="void", carve=True)
    l.press(r.poly(tray).ring(0.09), -0.05, 0.05)
    g = Frame((-1.0, 9.95, 22.35), OUT)
    q = p.layer(box(g, 0.45, 0.28, 0.16, 0.05), "rubber", 0.02)
    q.press(plane(g, 1).rect((0, 0), 0.36, 0.19, 0.03), 0.04, paint="glow")
    for x in (-0.28, 0.08):
        f = Frame((x, 9.9, 22.35), OUT)
        p.layer(drum(f, 0.17, -0.1, 0.36, sides=10), "metal", 0.02).press(plane(f, 1).line([(0, 0.02), (0, 0.3)], 0.025), 0.05, paint="print")
    for k in range(4):
        f = Frame((-1.38 + 0.34 * k, 9.9, 21.62), OUT)
        p.layer(drum(f, 0.09, -0.1, 0.14), "steel", 0.01)
        p.layer(capsule(f.point(0, 0, 0), f.point(0, 0.1, 0.34), 0.045), "steel", 0.0)
    slots(l, Frame((1.12, 10.3, 22.0), OUT), 4, 0.42, 0.07, 0.34)
    # sides: a plate each, then the battery on the left and the pouch on the right
    v = {"a": (3.7, 7.25, 26.6), "b": (3.7, 8.45, 25.9), "c": (3.7, 8.45, 21.1), "d": (3.7, 7.25, 20.2)}
    w = plate(p, sheet(v, ["a b c d"], 0.5, mirror=False, inside=(0, 7.8, 23)), "mark", (0.16, 0.12), bevel=0.04)
    v = {k: (-x, y, z) for k, (x, y, z) in v.items()}
    plate(p, sheet(v, ["a b c d"], 0.5, mirror=False, inside=(0, 7.8, 23)), "mark", (0.16, 0.12), bevel=0.04)
    f = Frame((4.55, 7.95, 23.2), (0, 0, 1), OUT)
    can = p.layer(drum(f, 0.86, -2.35, 2.05), "coat2", 0.06)
    for z in (-1.55, 1.25):
        can.press(Field(lambda *q, z=z: cp.abs(f.local(*q)[2] - z) - 0.2), -0.1, 0.05, detail=False).paint(Field(lambda *q, z=z: cp.abs(f.local(*q)[2] - z) - 0.23), "rubber")
    p.layer(drum(f, 0.62, 1.9, 2.4), "coat3", 0.05)
    p.layer(drum(f, 0.3, 2.3, 2.75, sides=6), "accent", 0.03)
    p.layer(drum(f, 0.62, -2.65, -2.2), "coat3", 0.05)
    can.press(flank().rect((7.95, 23.1), 0.3, 0.55), 0.02, paint="accent")
    can.press(flank().text("24V", (7.95, 23.1), 0.36, -90), 0.02, paint="void")
    pouch(p, Frame((-3.62, 7.85, 23.2), (-1, 0, 0)), 0.98, 1.95, 1.25)
    # the roll: canvas wound up, two straps with buckles
    a = Frame((0, 8.35, 16.85), (1, 0, 0), OUT)

    def wound(*q):
        x, y, z = a.local(*q)
        t = cp.arctan2(y, x)
        d = cp.sqrt(x * x + y * y)
        sag = 0.06 * cp.cos(t * 3 + z * 1.9) + 0.045 * cp.cos(z * 4.4 + t) - 0.05 * cp.cos(cp.clip(z, -9, 9) * 1.05)
        return cp.maximum(d - 1.28 - sag, cp.abs(z) - 3.35)

    roll = p.layer(Field(wound, (-3.6, 6.9, 15.4), (3.6, 9.9, 18.4)), "nylon", 0.09)
    k = np.linspace(0, 4.2 * 2 * np.pi, 90)
    for s in (1, -1):
        turns = [(s * 3.4, 8.35 + np.cos(t) * (0.12 + 0.265 * t / 6.283), 16.85 + np.sin(t) * (0.12 + 0.265 * t / 6.283)) for t in k]
        roll.press(polyseg(turns, 0.045), 0.18, 0.06)
    for x in (1.75, -1.75):
        ring = lambda *q, x=x: cp.maximum(cp.abs(cp.sqrt(a.local(*q)[0] ** 2 + a.local(*q)[1] ** 2) - 1.36) - 0.1, cp.abs(q[0] - x) - 0.36)
        s = p.layer(Field(ring, (x - 0.5, 6.7, 15.2), (x + 0.5, 10.1, 18.6)), "leather", 0.03)
        for e in (0.27, -0.27):
            s.press(Field(lambda *q, x=x, e=e: cp.abs(q[0] - x - e) - 0.022), 0.05, 0.04)
        roll.press(Field(lambda *q, x=x: cp.abs(q[0] - x) - 0.42), 0.1, 0.35, detail=False)
        buckle(p, Frame((x, 9.68, 17.2), (0, 1, 0.32)), 0.5, 0.42)
    # straps that hold the case to the frame
    for s in (1, -1):
        webbing(p, [(s * 2.62, 7.0, 28.05), (s * 2.62, 8.45, 28.42), (s * 2.62, 9.48, 27.0), (s * 2.62, 9.72, 24.0), (s * 2.62, 9.72, 20.95), (s * 2.62, 9.15, 19.2), (s * 2.62, 7.0, 18.7)], (1, 0, 0), 0.62, 0.24)
        clasp(p, Frame((s * 2.62, 9.75, 22.1), (s * 0.1, 1, 0.03)), 0.44, 0.5, 0.26)
    return p


def antenna(side):
    p = Part("back_antenna", (1.6, 6.4, 25.8), (5.2, 11.6, 44.2), 0.035, BONE)
    foot = Frame((3.35, 7.9, 28.0), (0.12, 0.06, 1), OUT)
    l = p.layer(box(Frame(foot.point(0, 0, -0.35), foot.w, foot.u), 0.55, 0.62, 0.55, 0.1), "coat3", 0.05)
    p.layer(drum(foot, 0.42, 0.1, 0.6, sides=6), "metal", 0.03)
    p.layer(drum(foot, 0.24, 0.5, 2.0), "rubber", 0.02)
    t = np.linspace(0, 1, 150)
    p.layer(polyseg([foot.point(np.cos(k * 40) * 0.27, np.sin(k * 40) * 0.27, 0.72 + k * 1.1) for k in t], 0.075), "steel", 0.0)
    p.layer(drum(foot, 0.33, 1.85, 2.45, taper=0.3), "metal", 0.03)
    whip = curve([foot.point(0, 0, 2.3), foot.point(0, 0.05, 7), foot.point(0, 0.4, 12), foot.point(0.05, 1.15, 16)], 10)
    n = len(whip) // 2
    p.layer(polyseg(whip[: n + 1], 0.115), "rubber", 0.0)
    p.layer(polyseg(whip[n:], 0.08), "rubber", 0.0)
    p.layer(drum(Frame(whip[n], whip[n + 1] - whip[n]), 0.16, -0.25, 0.25), "metal", 0.02)
    p.layer(ball(whip[-1], 0.17), "accent", 0.0)
    # lead from the case
    p.layer(tube([foot.point(0.1, 0.5, -0.2), foot.point(0.1, 1.1, -0.1), (3.05, 9.55, 27.7), (2.2, 9.75, 27.3)], 0.13), "rubber", 0.0)
    return p


PIECES = {"back_radio": pack, "back_antenna": antenna}
SIDED = {}


def suit():
    return None
