"""Respirator: a hard muzzle on a rubber seal, two filters swept back along the jaw, straps over and under the ears."""

from body import Body
from forms import *
from rig import Rig
from wrap import SEAT, Wrap, strap

SEX, TITLE, CLASS, ON = "male", "Respirator", "Gear", "trooper"
FACE = True
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"mask": SEAT}
VIEWS = {"gear": dict(angles=(0, (35, 6), 90, (160, 15)), center=(0, -2.4, 32.4), height=7, width=9, px=1000)}
W = Wrap(2.80, 3.16, -2.0, z0=32)
SEAL = [(0, 34.22), (0.42, 34.08), (0.95, 33.42), (1.9, 33.02), (3.0, 32.9), (3.75, 32.45), (4.0, 31.7), (3.6, 30.95), (2.5, 30.3), (1.2, 29.95), (0, 29.85)]


def two(points):
    return hull([(s * x, y, z) for x, y, z in points for s in (1, -1)])


def mask(side):
    p = Part("mask_respirator", (-4.3, -7.2, 29.2), (4.3, 3.9, 36.0), 0.035, {"head": 1})
    edge = W.draw(SEAL, 0.05)
    seal = p.layer(W.layer(edge, -1.1, 0.10, z=(28.5, 35)), "rubber", 0.07)
    seal.press(edge.ring(0.10), 0.10, 0.12, detail=False)
    seal.press(edge.grow(-0.28).ring(0.035), 0.08, 0.05)
    # the muzzle
    core = p.layer(two([(0.36, -5.10, 34.02), (0.34, -6.02, 33.42), (0.46, -6.38, 32.7), (0.50, -6.36, 31.5), (0.52, -5.85, 30.5), (0.6, -5.0, 30.1),
                        (0.80, -5.05, 33.5), (1.55, -5.05, 33.0), (1.95, -4.85, 32.3), (1.95, -4.75, 31.2), (1.45, -4.6, 30.35), (2.55, -3.6, 32.62), (2.72, -3.1, 31.95), (2.55, -3.2, 31.1), (1.75, -3.6, 30.4)]), "rubber", 0.05)
    # hard plates on it: a ridge down the middle, a cheek piece on either side
    ridge = p.layer(two([(0.24, -5.22, 34.06), (0.40, -5.95, 33.62), (0.62, -6.50, 32.82), (0.24, -6.62, 32.82), (0.30, -5.6, 33.0), (0.62, -6.1, 32.55), (0.3, -6.3, 32.5)]), "coat", 0.04)
    ridge.press(front(-5).line([(0, 33.0), (0, 33.75)], 0.05), 0.09, 0.05, paint="void")
    for s in (1, -1):
        k = np.array((s, 1, 1))
        cheek = p.layer(hull([np.array(q) * k for q in ((0.98, -5.32, 33.3), (1.68, -5.12, 33.02), (2.62, -3.65, 32.7), (2.80, -3.12, 32.1), (2.12, -4.86, 32.0), (0.98, -5.92, 32.52), (1.0, -4.9, 32.9), (1.6, -4.5, 32.0), (2.4, -3.2, 32.3))]), "coat", 0.04)
        cheek.press(flank(0.5).line([(-4.75, 32.82), (-3.75, 32.52)], 0.045) if s > 0 else Chart(lambda x, y, z: (y + 0 * z, z + 0 * y), None, lambda x, y, z: x + 0.5).line([(-4.75, 32.82), (-3.75, 32.52)], 0.045), 0.1, 0.04, paint="void")
        # the filter: a neck, an eight-sided can, a grille at its end
        can = Frame(np.array((1.52, -5.12, 31.42)) * k, np.array((0.80, 0.52, -0.26)) * k)
        p.layer(drum(can, 0.60, -0.8, 0.30), "metal", 0.03)
        c = p.layer(drum(can, 0.86, 0.22, 1.98, sides=8, turn=np.pi / 8, taper=0.06), "coat", 0.05)
        c.press(Field(lambda *q, f=can: cp.abs(f.local(*q)[2] - 0.62) - 0.10), 0.10, 0.05, detail=False, paint="accent")
        c.press(Field(lambda *q, f=can: cp.abs(f.local(*q)[2] - 1.62) - 0.035), 0.08, 0.05)
        e = p.layer(drum(can, 0.66, 1.4, 2.10), "coat3", 0.04)
        g = plane(can, 3)
        for h in (-0.36, -0.12, 0.12, 0.36):
            e.press(g.rect((0, h), 0.42, 0.055, 0.04) & half(-can.w, at=can.point(0, 0, 1.9)), 0.14, 0.03, paint="void")
        for t in (0.9, 1.12, 1.34):  # slots along the can
            c.press(g.poly([(-3, -0.3), (3, -0.3), (3, 0.3), (-3, 0.3)]) & Field(lambda *q, f=can, t=t: cp.abs(f.local(*q)[2] - t) - 0.05), 0.12, 0.04, paint="void")
    # the outlet valve in front
    v = Frame((0, -6.36, 31.62), (0, -1, -0.12))
    p.layer(drum(v, 0.74, -0.7, 0.16), "metal", 0.04)
    lid = p.layer(drum(v, 0.62, 0.0, 0.34, sides=6, turn=np.pi / 6, taper=0.12), "coat3", 0.04)
    for h in (-0.24, 0.0, 0.24):
        lid.press(plane(v, 1).rect((0, h), 0.34, 0.05, 0.04), 0.14, 0.03, paint="void")
    # straps: one from the cheeks over the ears round the crown of the neck, one under the ears
    for s in (1, -1):
        k = np.array((s, 1, 1))
        up = curve([np.array(q) * k for q in ((2.74, -3.35, 32.55), (2.94, -2.7, 33.15), (3.12, -1.75, 34.1), (3.30, -0.85, 34.88), (3.38, -0.1, 35.12), (3.37, 0.3, 35.15))], 3)
        d = np.gradient(up, axis=0)
        n = up * (1, 1, 0) + (0, 0.6, 0)
        webbing(p, up, np.cross(d, n), 0.46, 0.15, "nylon", stitch=0.09)
        b = Frame(np.array((2.98, -2.42, 33.42)) * k, np.array((1, -0.32, 0.0)) * k, (0, 0.65, 0.75))
        clasp(p, b, 0.36, 0.30, 0.17, lip=False)
    low = [(2.76, -2.9, 31.75), (2.86, -1.9, 31.72), (2.82, -0.9, 31.82), (2.68, 0.1, 32.0), (2.24, 1.08, 32.18), (1.33, 1.9, 32.28), (0, 2.25, 32.32)]
    way = curve(low + [(-x, y, z) for x, y, z in low[-2::-1]], 3)
    webbing(p, way, (0, 0, 1), 0.42, 0.15, "nylon", stitch=0.09)
    strap(p, 0.2, (35.14, 35.25), 0.46, 0.15)
    return p


PIECES = {"mask_respirator": mask}
SIDED = {}


def suit():
    return None
