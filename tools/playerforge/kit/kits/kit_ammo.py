"""Ammo rack: four power cells in a stepped cradle, tips up, held by a retention bar."""

from body import Body
from forms import *
from harness import LUMBAR, LUMBAR_VIEW, lumbar
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Ammo rack", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS, VIEWS = LUMBAR, LUMBAR_VIEW
OUT = (0, 1, 0)


def rack(side):
    p = Part("kit_ammo", (-3.9, 4.2, 9.0), (3.9, 9.0, 16.3), 0.03, {"spine1": 1})
    lumbar(p, 3.1)
    r = rear(6)
    for i, x in enumerate((-1.92, -0.64, 0.64, 1.92)):
        lift = 0.0 if i != 2 else 0.35  # one stands proud: it has just been put back
        f = Frame((x, 7.32, 13.2 + lift), (0, -0.05, 1), OUT)
        q = [(-0.5, -0.62), (0.5, -0.62), (0.5, 0.35), (0.28, 0.66), (-0.28, 0.66), (-0.5, 0.35)]
        cell = p.layer(slab(f, q, -1.9, 1.85), "coat2", 0.05)
        cell.press(Field(lambda *a, f=f: cp.abs(cp.abs(f.local(*a)[2] - 0.9) - 0.42) - 0.03), 0.09)
        cell.press(r.rect((x, 14.08 + lift), 0.17, 0.27, 0.06), 0.13, paint="glow")
        for k in range(3):
            cell.press(r.rect((x, 13.4 + lift - 0.2 * k), 0.3, 0.05, 0.03), 0.1, paint="void")
        cap = p.layer(slab(f, [(a * 1.1, b * 1.1) for a, b in q], 1.75, 2.2), "accent" if i == 2 else "metal", 0.05)
        cap.press(Field(lambda *a, f=f: cp.abs(f.local(*a)[2] - 2.0) - 0.03), 0.07)
        p.layer(drum(f, 0.22, 2.1, 2.5, sides=6), "steel", 0.03)
        # cup
        cup = p.layer(slab(f, [(a * 1.24, b * 1.22) for a, b in q], -2.15 - lift, -0.35 - lift), "coat", 0.05)
        cup.cut(slab(f, [(a * 1.06, b * 1.06) for a, b in q], -1.9 - lift, 3))
        cup.press(r.poly([(x - 0.3, 12.5), (x + 0.3, 12.5), (x + 0.3, 11.85), (x + 0.15, 11.6), (x - 0.15, 11.6), (x - 0.3, 11.85)]), 0.12, 0.06, paint="void")
        cup.cut(slab(Frame((x, 7.9, 12.92), OUT), [(-0.2, 0.2), (0.2, 0.2), (0.1, -0.12), (-0.1, -0.12)], -0.5, 1))
    # the bar across, on a cam at each end
    b = p.layer(box(Frame((0, 8.12, 13.32), OUT), 2.72, 0.2, 0.13, 0.08), "metal", 0.03)
    for x in (-1.28, 0, 1.28):
        b.press(r.rect((x, 13.32), 0.3, 0.06, 0.05), 0.09, paint="void")
    for s in (1, -1):
        p.layer(box(Frame((s * 2.72, 7.35, 13.32), (0, 0, 1), OUT), 0.13, 0.85, 0.24, 0.08), "metal", 0.04)
        hub(p, Frame((s * 2.82, 7.75, 13.32), (s, 0, 0)), 0.36, "metal", None, 0.12)
    base = p.layer(hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((2.7, 6.35, 11.5), (2.7, 7.8, 11.5), (2.35, 6.35, 10.8), (2.35, 7.5, 10.8))]), "coat3", 0.06)
    base.press(r.text("CELL 40W", (0, 11.18), 0.26), 0.02, paint="print")
    return p


PIECES = {"kit_ammo": rack}
SIDED = {}


def suit():
    return None
