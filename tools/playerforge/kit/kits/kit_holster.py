"""Holster: a sidearm carried flat in the small of the back, grip towards the right hand."""

from body import Body
from forms import *
from harness import LUMBAR, LUMBAR_VIEW, lumbar
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Sidearm", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS, VIEWS = LUMBAR, LUMBAR_VIEW
OUT = (0, 1, 0)


def holster(side):
    p = Part("kit_holster", (-5.4, 4.2, 8.0), (4.4, 9.2, 15.9), 0.03, {"spine1": 1})
    lumbar(p, 2.7)
    # x along the barrel towards the wearer's left, a little down; y up
    f = Frame((0, 7.25, 13.15), OUT, (0.16, 0, 1))
    P = lambda pts: [(-a, b) for a, b in pts]  # a positive = towards the muzzle, at the wearer's left
    c = plane(f, 4)
    # the pistol: slide, frame, grip
    slide = p.layer(slab(f, P([(-2.75, 0.95), (2.7, 0.95), (3.2, 0.6), (3.2, 0.05), (-2.95, 0.05), (-2.95, 0.7)]), -0.42, 0.42), "metal", 0.05)
    for s in (1, -1):
        slide.keep(half(f.w * s + 0.55 * f.u, at=f.point(0, 0.72, s * 0.42)))
    for k in range(6):
        slide.press(c.line(P([(-2.6 + 0.17 * k, 0.75), (-2.68 + 0.17 * k, 0.15)]), 0.035), 0.09)
    slide.press(c.rect((-2.45, 0.42), 0.35, 0.12, 0.08), 0.14, paint="glow")
    p.layer(box(Frame(f.point(2.62, 1.03, 0), f.w, f.u), 0.14, 0.15, 0.2, 0.04), "steel", 0.02)
    p.layer(box(Frame(f.point(-2.85, 1.0, 0), f.w, f.u), 0.09, 0.14, 0.1, 0.03), "steel", 0.02)
    frame_ = p.layer(slab(f, P([(-2.9, 0.08), (3.0, 0.08), (3.0, -0.45), (0.6, -0.5), (-0.9, -0.42), (-2.4, -0.35), (-2.9, -0.1)]), -0.36, 0.36), "coat3", 0.05)
    grip = p.layer(slab(f, P([(-3.0, 0.0), (-1.55, -0.2), (-1.85, -1.2), (-2.35, -2.6), (-3.75, -2.35), (-3.3, -1.1), (-3.25, -0.45)]), -0.4, 0.4), "rubber", 0.1)
    for i in range(7):
        for j in range(3):
            grip.press(c.disc((2.3 + 0.13 * i + 0.27 * j, -0.75 - 0.24 * i), 0.05), 0.06)
    p.layer(slab(f, P([(-2.3, -2.55), (-3.8, -2.28), (-3.86, -2.52), (-2.32, -2.82)]), -0.43, 0.43), "metal", 0.05)
    guard = slab(f, P([(-1.65, -0.3), (-0.3, -0.3), (-0.35, -1.15), (-0.7, -1.4), (-1.75, -1.3)]), -0.17, 0.17, 0.06) - slab(f, P([(-1.5, -0.45), (-0.55, -0.45), (-0.6, -1.05), (-0.8, -1.2), (-1.6, -1.12)]), -1, 1)
    p.layer(guard, "metal", 0.03)
    p.layer(slab(f, P([(-1.3, -0.35), (-1.12, -0.35), (-1.02, -0.95), (-1.14, -0.95)]), -0.1, 0.1), "steel", 0.02)
    # the shell: moulded over the front, open for the slide; its edge follows the trigger guard
    out = [(-0.55, 1.2), (3.3, 1.2), (3.65, 0.85), (3.65, -0.5), (3.2, -0.8), (0.75, -0.85), (0.2, -1.45), (-0.75, -1.62), (-1.05, -1.2), (-1.05, -0.35), (-0.55, 0.15)]
    s_ = p.layer(slab(f, P(out), -0.72, 0.72), "coat", 0.06)
    s_.press(c.poly(P(out)).ring(0.12), 0.09, 0.13, detail=False)
    s_.cut(slab(f, P([(-3, 0.98), (3.24, 0.98), (3.24, 0.1), (3.05, -0.48), (-3, -0.48)]), -0.45, 0.45))
    s_.cut(slab(f, P([(3.0, 0.7), (4, 0.7), (4, 0.15), (3.0, 0.15)]), -0.28, 0.28))
    s_.press(c.poly(P([(0.35, 0.72), (2.95, 0.72), (3.12, 0.5), (3.12, -0.2), (2.85, -0.42), (0.35, -0.42)])), -0.12, 0.09, detail=False)
    s_.press(c.poly(P([(0.6, 0.5), (1.35, 0.5), (1.35, -0.2), (0.6, -0.2)])).ring(0.025), 0.08)
    for k in range(3):
        s_.press(c.rect((-(1.75 + 0.42 * k), 0.15), 0.1, 0.36, 0.09), 0.2, paint="void")
    s_.press(c.rect((-0.98, 0.15), 0.12, 0.28, 0.03), 0.02, paint="accent")
    for a, b in ((-0.75, -1.2), (3.35, 0.85), (3.3, -0.45)):
        p.bolt(s_, Frame(s_.on(f.point(-a, b, 3), -f.w).o, f.w, f.u), 0.13)
    # retention strap over the slide
    webbing(p, [f.point(0.3, 1.0, 0.68), f.point(0.62, 1.22, 0.45), f.point(0.62, 1.24, -0.4)], f.v, 0.5, 0.18, "leather")
    clasp(p, Frame(f.point(0.12, 0.72, 0.74), f.w, f.u), 0.3, 0.34, 0.16, lip=False)
    # block between the shell and the plate
    p.layer(box(Frame((0.2, 6.5, 13.05), OUT), 1.7, 0.85, 0.4, 0.1), "metal", 0.05)
    return p


PIECES = {"kit_holster": holster}
SIDED = {}


def suit():
    return None
