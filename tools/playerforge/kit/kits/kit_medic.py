"""Medic case: a hard shell with a cross, two latches, and a pair of injectors in clips on its lid."""

from body import Body
from forms import *
from harness import LUMBAR, LUMBAR_VIEW, lumbar
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Medic case", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS, VIEWS = LUMBAR, LUMBAR_VIEW
OUT = (0, 1, 0)


def case(side):
    p = Part("kit_medic", (-3.9, 4.2, 9.2), (3.9, 9.4, 15.9), 0.03, {"spine1": 1})
    lumbar(p, 3.1)
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((2.35, 6.3, 14.3), (2.35, 6.3, 11.7), (2.2, 7.9, 14.05), (2.2, 7.9, 11.95))])
    p.layer(core, "rubber", 0.05)
    v = {"a0": (0, 7.0, 14.7), "a1": (1.95, 7.0, 14.7), "a2": (2.6, 6.95, 14.15), "b0": (0, 8.35, 14.25), "b1": (1.75, 8.35, 14.25), "b2": (2.2, 8.3, 13.85), "c0": (0, 8.5, 12.05), "c1": (1.75, 8.5, 12.05), "c2": (2.2, 8.4, 12.4),
         "d0": (0, 7.0, 11.4), "d1": (1.95, 7.0, 11.4), "d2": (2.6, 6.95, 11.9)}
    c = sheet(v, ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 b2 c2 c1 c0", "a2 d2 c2 b2", "c0 c1 d1 d0", "c1 c2 d2 d1"], 0.4, inside=(0, 6.6, 13.05))
    l = plate(p, c, "coat", (0.12, 0.08), ("a0 a1 a2 d2 d1 d0",), sym=True, bevel=0.045)
    r = rear(7)
    l.press(Field(lambda x, y, z: cp.abs(z - 13.72) - 0.035), 0.16, 0.05)  # the lid's joint
    disc = r.poly([(-0.78, 13.42), (0.78, 13.42), (0.98, 13.22), (0.98, 12.32), (0.78, 12.12), (-0.78, 12.12), (-0.98, 12.32), (-0.98, 13.22)])
    l.press(disc, -0.09, 0.06, detail=False)
    l.paint(disc.grow(0.03), "print")
    cross = r.rect((0, 12.77), 0.5, 0.16, 0.0) | r.rect((0, 12.77), 0.16, 0.5, 0.0)
    l.press(cross, 0.02, paint="accent")
    l.press(r.text("MED 2", (1.52, 12.3), 0.3), 0.02, paint="print")
    for s in (1, -1):
        clasp(p, Frame((s * 1.5, 8.43, 13.65), (0, 1, 0.05)), 0.32, 0.42, 0.2, lip=False)
        q = p.layer(drum(Frame((s * 2.62, 7.5, 13.05), (s, 0, 0)), 0.42, -0.3, 0.12), "metal", 0.04)
        q.press(flank().disc((7.5, 13.05), 0.2), 0.1, paint="void")
    # injectors lie across the top
    for k, y in enumerate((7.28, 7.86)):
        f = Frame((0.15 - 0.3 * k, y, 15.02), (1, 0, 0), (0, 0, 1))
        p.layer(drum(f, 0.24, -1.15, 0.75), "metal", 0.03)
        p.layer(drum(f, 0.205, 0.7, 1.35), "glow", 0.02)
        p.layer(drum(f, 0.24, 1.3, 1.55), "steel", 0.03)
        p.layer(drum(f, 0.28, -1.55, -1.1, sides=8), "accent", 0.03)
        p.layer(drum(f, 0.1, 1.5, 1.8), "steel", 0.02)
    for x in (-0.85, 0.5):
        l = p.layer(box(Frame((x, 7.57, 14.85), (0, 0, 1), OUT), 0.17, 0.66, 0.3, 0.1), "rubber", 0.05)
    return p


PIECES = {"kit_medic": case}
SIDED = {}


def suit():
    return None
