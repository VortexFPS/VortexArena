"""Tactical monocle: a sensor pod at the left temple, an arm, and a lit display in front of one eye."""

from body import Body
from forms import *
from rig import Rig
from wrap import SEAT, hook

SEX, TITLE, CLASS, ON = "male", "Monocle", "Gear", "trooper"
FACE = True
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"visor": SEAT}
VIEWS = {"gear": dict(angles=(0, (35, 6), 90, (160, 15)), center=(2, -2.6, 34.8), height=5, width=6, px=1000)}
POD = Frame((3.16, -1.75, 35.24), (1, -0.13, 0.04))  # sideways is ahead
EYE = Frame((1.42, -5.25, 34.5), (0.16, -1, 0.05))  # sideways is towards the nose


def mono(side):
    p = Part("visor_mono", (-0.2, -6.4, 33.0), (4.6, 2.0, 36.9), 0.022, {"head": 1})
    # the pod: a soft foot on the temple, a dark body, a shell over it
    out = [(-1.05, -0.12), (-0.75, -0.46), (0.95, -0.50), (1.30, -0.16), (1.30, 0.34), (0.95, 0.60), (-0.45, 0.62), (-1.05, 0.28)]
    at = lambda q, w, k=1.0, by=(0, 0): [POD.point(v * k + by[0], u * k + by[1], w) for v, u in q]
    p.layer(stacked([at(out, -0.55, 0.8), at(out, -0.12, 0.9), at(out, 0.02, 0.9)]), "rubber", 0.05)
    body = p.layer(stacked([at(out, -0.02, 0.97), at(out, 0.22, 0.97)]), "coat3", 0.03)
    shell = p.layer(stacked([at(out, 0.18), at(out, 0.34), at(out, 0.54, 0.74, (-0.05, 0.02))]), "coat", 0.03)
    face = plane(POD, 1.5)
    for k in range(3):
        shell.press(face.poly([(-0.55 + 0.2 * k, -0.18), (-0.45 + 0.2 * k, -0.18), (-0.35 + 0.2 * k, 0.24), (-0.45 + 0.2 * k, 0.24)]), 0.14, 0.03, paint="void")
    shell.press(face.rect((0.42, 0.12), 0.22, 0.05, 0.03), 0.05, 0.03, paint="accent")
    p.bolt(shell, POD.point(0.42, -0.2, 2), 0.1, along=-POD.w)
    hook(p, 1, -0.9, 0.12)
    # a camera that looks ahead beside the arm
    cam = Frame(POD.point(1.12, -0.06, 0.22), (0.05, -1, 0))
    c = p.layer(drum(cam, 0.33, -0.3, 0.62, taper=0.03), "metal", 0.03)
    c.cut(drum(cam, 0.23, 0.5, 1))
    c.press(Field(lambda *q: cp.abs(cam.local(*q)[2] - 0.32) - 0.035), 0.05, 0.03)
    p.layer(ball(cam.point(0, 0, 0.36), 0.24), "visor", 0.0)
    # the arm: an axle on the pod, two bars, a clamp on the display
    a0, a1, a2, a3 = POD.point(0.86, 0.46, 0.30), np.array((3.12, -3.9, 35.95)), np.array((2.72, -4.95, 35.72)), np.array((2.42, -5.18, 35.05))
    bar = lambda a, b, h, t: hull([q + np.array((0, 0, 1)) * i * h + np.cross(b - a, (0, 0, 1)) / np.linalg.norm(np.cross(b - a, (0, 0, 1))) * j * t for q in (a, b) for i in (1, -1) for j in (1, -1)])
    arm = p.layer(bar(a0, a1, 0.15, 0.08) | bar(a1, a2, 0.15, 0.08), "coat3", 0.025)
    p.layer(hull([a + np.array((dx, dy, dz)) for a, r in ((a2, 0.13), (a3, 0.13)) for dx in (-r, r) for dy in (-0.09, 0.09) for dz in (-0.1, 0.1)]), "coat3", 0.025)
    for q, w, r in ((a0, POD.w, 0.27), (a1, (1, -0.3, 0), 0.2), (a2, (0.7, -1, 0), 0.2)):
        j = Frame(q, w)
        d = p.layer(drum(j, r, -0.16, 0.18), "metal", 0.02)
        d.press(plane(j, 0.5).disc((0, 0), r * 0.5), 0.08, 0.03, paint="accent" if r > 0.25 else None)
    # the display
    view = [(-1.0, -0.22), (-0.62, -0.66), (0.62, -0.66), (0.95, -0.34), (0.95, 0.36), (0.72, 0.58), (-0.82, 0.58), (-1.0, 0.42)]
    q = plane(EYE, 0.6)
    rim = q.poly(view, 0.02)
    f = p.layer(Field((rim & ~rim.grow(-0.13)).fn, rim.lo, rim.hi) & Field(lambda *x: cp.abs(EYE.local(*x)[2]) - 0.10), "coat3", 0.02)
    g = p.layer(rim.grow(-0.10) & Field(lambda *x: cp.abs(EYE.local(*x)[2]) - 0.04), "visor", 0.0)
    g.press(rim.grow(-0.15).ring(0.028), 0.03, 0.02, paint="glow")
    g.press(q.line([(-0.55, -0.3), (-0.55, -0.42), (-0.4, -0.42)], 0.016) | q.line([(0.5, 0.2), (0.5, 0.32), (0.35, 0.32)], 0.016) | q.disc((0, -0.04), 0.16).ring(0.014) | q.line([(0.24, -0.04), (0.42, -0.04)], 0.014) | q.line([(-0.24, -0.04), (-0.42, -0.04)], 0.014), 0.01, 0.02, paint="glow")
    # the block at its outer edge that throws the picture on it
    k = p.layer(slab(EYE, [(-1.30, -0.12), (-1.14, -0.34), (-0.90, -0.34), (-0.90, 0.66), (-1.14, 0.66), (-1.30, 0.5)], -0.26, 0.2), "coat", 0.03)
    k.press(q.rect((-1.1, 0.16), 0.03, 0.2, 0.02), 0.08, 0.03, paint="glow")
    return p


PIECES = {"visor_mono": mono}
SIDED = {}


def suit():
    return None
