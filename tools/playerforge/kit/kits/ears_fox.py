"""Fox ears: swept-back folded vanes in two colours, parted by a lit joint, slats inside."""

from body import Body
from clamp import FOOT, SEAT, Leaf, foot, hinge
from forms import *
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Fox ears", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"ears": SEAT}
VIEWS = {"gear": dict(angles=((20, 5), (70, 8), (150, 10), (200, 5)), center=(3.4, 0.9, 38.4), height=8, width=7, px=1000)}
EAR = Frame((2.84, 0.62, 37.2), (0.72, -0.82, 0.08), (0.16, 0.78, 1))
LEAF = Leaf(EAR, lambda s, u: 0.62 * cp.sqrt((s - 0.05 * u) ** 2 + 0.03) - 0.02 * u * u - 0.36)
RIM = [(-0.60, 0.42), (-1.14, 1.05), (-1.12, 1.9), (-0.16, 4.35), (0.12, 4.75), (0.32, 4.35), (1.24, 2.3), (1.42, 1.3), (1.06, 0.62), (0.64, 0.42)]
JOINT = [(-2.4, 1.75), (0.12, 3.05), (2.6, 1.85)]
BOX = (2.0, 5.2)


def ear(side):
    p = Part("ears_fox", (0.3, -2.2, 34.6), (6.2, 5.6, 42.6), 0.03, {"head": 1})
    q = LEAF.q
    foot(p, tail=0.45)
    hinge(p, Frame(EAR.point(0, 0.05, -0.15), EAR.v, EAR.u), reach=0.6, cheek=0.42, drop=0.8, barrel=0.3)
    p.layer(hull([EAR.point(-s, u, n) for s in (-0.42, 0.44) for u, n in ((-0.1, 0.34), (0.0, -0.5), (0.62, 0.16), (0.8, -0.62))]), "coat3", 0.05)
    rim = LEAF.draw(RIM, 0.03)
    lip = rim & ~rim.grow(-0.2)
    above = LEAF.draw(JOINT + [(2.6, 8), (-2.4, 8)])
    for part, mat in ((rim & ~above.grow(0.06), "coat"), (rim & above.grow(-0.06), "accent")):
        l = p.layer(LEAF.layer(part, -0.2, 0.02, BOX) | LEAF.layer(part & lip, -0.1, 0.2, BOX), mat, 0.03)
        l.press(part.ring(0.06), 0.05, 0.08)
    p.layer(LEAF.layer(rim.grow(-0.1) & above.ring(0.09), -0.12, -0.04, BOX), "glow", 0.0)
    dish = p.layer(LEAF.layer(rim.grow(-0.17), -0.04, 0.05, BOX), "coat3", 0.0)
    dish.paint(half(-EAR.w, at=EAR.point(0, 0, -9)), "void")
    slats = [LEAF.layer(LEAF.line([(-1.6, u + 0.30), (0.05 * u, u), (1.8, u + 0.30)], 0.11) & rim.grow(-0.23), 0.0, 0.15, BOX) for u in np.arange(1.05, 4.0, 0.42)]
    p.layer(union(*slats), "coat3", 0.025)
    # behind: the ridge is held by a keel
    keel = p.layer(LEAF.layer(LEAF.draw([(-0.26, 0.5), (0.30, 0.5), (0.30, 1.7), (0.13, 2.65), (0.05, 2.65), (-0.20, 1.7)]), -0.52, -0.1, BOX), "metal", 0.035)
    for u in (0.95, 1.75):
        p.bolt(keel, q(0.05 * u, u, -3), 0.12, along=EAR.w)
    return p


PIECES = {}
SIDED = {"ears_fox": ear}


def suit():
    return None
