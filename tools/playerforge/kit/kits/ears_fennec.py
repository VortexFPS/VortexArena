"""Fennec ears: two wide dishes of thin curved shell, carried by ribs that spread from a hub at the hinge."""

from body import Body
from clamp import FOOT, SEAT, Leaf, foot, hinge, rod
from forms import *
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Fennec ears", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"ears": SEAT}
VIEWS = {"gear": dict(angles=((20, 5), (70, 8), (150, 10), (200, 5)), center=(3.8, 0.4, 39.4), height=9.5, width=8, px=1000)}
EAR = Frame((2.86, 0.45, 37.35), (0.34, -1, 0.02), (0.31, 0.10, 1))
LEAF = Leaf(EAR, lambda s, u: (0.17 + 0.36 * cp.exp(-cp.maximum(u, 0) / 1.5)) * (s - 0.06 * u) ** 2 - 0.014 * u * u - 0.27)
RIM = [(-0.62, 0.42), (-1.45, 1.05), (-1.88, 2.15), (-1.78, 3.3), (-1.08, 4.85), (0.08, 6.35), (0.38, 6.62), (0.66, 6.35), (1.52, 4.8), (2.10, 3.25), (2.14, 2.1), (1.66, 1.0), (0.70, 0.42)]
FOLD = [(-2.6, 3.0), (-0.75, 3.95), (0.28, 4.72), (1.0, 3.95), (2.8, 2.75)]  # where the tip is a panel of its own
BOX = (2.6, 7.0)


def ear(side):
    p = Part("ears_fennec", (0.3, -2.8, 34.6), (7.6, 3.4, 45.0), 0.03, {"head": 1})
    q = LEAF.q
    foot(p)
    hinge(p, Frame(EAR.point(-0.03, 0.05, -0.12), EAR.v, EAR.u), reach=0.72, cheek=0.5, barrel=0.36)
    p.layer(hull([EAR.point(-s, u, n) for s in (-0.52, 0.54) for u, n in ((0.0, 0.2), (0.0, -0.5), (0.95, 0.1), (0.95, -0.6))]), "coat3", 0.05)
    rod(p, FOOT.point(-1.22, -0.1, 0.42), EAR.point(0.05, 1.05, -1.0), 0.08)
    rim = LEAF.draw(RIM, 0.06)
    lip = rim & ~rim.grow(-0.27)
    above = LEAF.draw(FOLD + [(2.8, 8), (-2.6, 8)])
    for part, mat in ((rim & ~above.grow(0.045), "coat"), (rim & above.grow(-0.045), "mark")):
        inner = part.grow(-0.2)
        l = p.layer(LEAF.layer(part, -0.17, 0.02, BOX) | LEAF.layer(part & lip, -0.1, 0.17, BOX), mat, 0.035)
        l.press(part.ring(0.07) & half(EAR.w, at=EAR.point(0, 0, 9)), 0.06, 0.10)
        back = LEAF.layer(Field(lambda *x: x[0] * 0 - 1), -0.6, -0.02)
        l.press(inner & back, -0.05, 0.05)  # the back is a raised panel inside its edge
    dish = p.layer(LEAF.layer(rim.grow(-0.24), -0.03, 0.09, BOX), "coat3", 0.02)
    hub = (0.03, 0.92)
    for r in (1.35, 2.2, 3.05, 3.9, 4.75):
        dish.press(Field(lambda *x, r=r: cp.abs(cp.hypot(EAR.local(*x)[0] + hub[0], EAR.local(*x)[1] - hub[1]) - r) - 0.03), 0.08, 0.04, paint="void")
    ribs = []
    for (a, b), c in zip([(-0.95, 1.7), (-0.62, 2.7), (0.14, 3.2), (0.80, 2.7), (1.15, 1.7)], [(-1.38, 3.3), (-0.70, 4.75), (0.36, 6.0), (1.24, 4.7), (1.68, 3.2)]):
        way = [np.array(hub) * (1 - t) ** 2 + np.array((a, b)) * 2 * t * (1 - t) + np.array(c) * t * t for t in np.linspace(0, 1, 7)]
        ribs.append(LEAF.rib(way, (0.125, 0.05), (0.28, 0.14)))
    r = p.layer(union(*ribs), "metal", 0.02)
    front = Frame(q(*hub, 0.18), EAR.w, EAR.u)
    h = p.layer(drum(front, 0.46, -0.5, 0.16, taper=0.05), "metal", 0.03)
    h.press(plane(Frame(front.point(0, 0, 0.16), front.w, front.u), 0.12).disc((0, 0), 0.31).ring(0.05), 0.08, 0.03, paint="glow")
    h.press(plane(Frame(front.point(0, 0, 0.16), front.w, front.u), 0.12).disc((0, 0), 0.17), 0.05, 0.03, paint="accent")
    # behind: a spine with two arms
    spine = p.layer(LEAF.layer(LEAF.draw([(-0.34, 0.6), (0.40, 0.6), (0.44, 2.2), (0.42, 3.9), (0.30, 4.3), (0.18, 3.9), (-0.16, 2.2)]), -0.50, -0.1, BOX), "coat3", 0.04)
    for a, b in ((-1.0, 2.75), (1.32, 2.7)):
        p.layer(LEAF.layer(LEAF.line([(0.04, 1.5), (a, b)], 0.10), -0.36, -0.1, BOX), "coat3", 0.03)
        p.layer(drum(Frame(q(a, b, -0.36), -EAR.w, EAR.u), 0.17, -0.2, 0.05, sides=6), "metal", 0.02)
    for u in (1.2, 3.2):
        p.bolt(spine, q(0.06 + 0.06 * u, u, -3), 0.13, along=EAR.w)
    return p


PIECES = {}
SIDED = {"ears_fennec": ear}


def suit():
    return None
