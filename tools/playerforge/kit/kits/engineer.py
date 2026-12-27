"""Engineer: a bare head for the helmet slot. A field cap with a ponytail through its strap, a smear of grease."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Engineer"
CLASS = "Head"
SEX = "female"
SUIT = "wisp"  # any garment for this body will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

HEAD = Head(SEX, bend(
    ((2.1, -3.5, 33.15), (0.75, 0.95, 0.6), 0.20),  # a broad face with full cheeks
    ((1.55, -4.0, 32.80), (0.55, 0.7, 0.45), (0.03, -0.08, 0.06)),  # lifted by a smile
    ((1.95, -3.2, 31.7), (0.7, 1.1, 0.7), -0.06),
    ((0, -5.3, 33.4), (0.4, 0.5, 0.4), (0, 0.16, 0.04)),  # a short nose
    ((0, -5.0, 33.1), (0.9, 1.0, 0.6), Grow(1.30, 1, 0.94)),  # and a broad one
    ((0.3, -4.6, 34.3), (0.35, 0.5, 0.6), (0.04, 0.14, 0)),  # low bridge
    ((0, -4.7, 30.4), (0.7, 0.8, 0.5), (0, -0.05, 0.02)),
    ((0.60, -4.4, 30.45), (0.45, 0.8, 0.5), (0.10, -0.06, 0.02)),  # a wide round chin
    ((0, -4.8, 31.77), (1.4, 0.9, 0.55), Grow(1.12, 1, 1.26)),  # full lips
    ((0.35, -4.9, 31.7), (0.65, 0.5, 0.45), (0, -0.12, 0)),
    ((3.15, -0.2, 34.0), (0.8, 1.3, 1.5), Grow(0.95, 0.90, 0.88)),
    jaw=1.07, long=0.96, lids=(11, 7), tilt=2.5, mouth=0.12, skew=0.02, angle=0.06, apart=0.05, sex=SEX), look=dict(
    arch=[(0.56, 35.20), (0.95, 35.42), (1.42, 35.60), (1.88, 35.52), (2.30, 35.18)], ends=0.6,
    folds=[([(0.90, 33.05), (1.18, 32.72), (1.40, 32.30)], 0.13, 0.018)],
    freckles=0.35, lips=0.75, brow=0.80, smears=[([(1.55, 33.35), (1.95, 33.05), (2.35, 32.55), (2.5, 32.2)], 0.16, 0.75), ([(1.75, 33.05), (2.1, 32.75), (2.4, 32.3)], 0.10, 0.6)],
    buzz=dict(fade=(-0.22, 0.32), long=0.50, many=1250, body=0.6, to=(0, 3.4, 35.4), full=0.45),
), cut=NECK - 0.5)
COMB = gear.Comb((0, 3.3, 35.3), seed=8)
under = gear.brow()  # the edge of the cap

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=340, long=0.21, wide=0.0105),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="suit"),
    "helmet_hair": lambda side: hair(),
    "helmet_tail": lambda side: tail(),
    "helmet_locks": lambda side: locks(),
    "helmet_cap": lambda side: gear.cap(HEAD),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    p = gear.Part("helmet_hair", (-4.0, -5.4, 27.0), (4.0, 4.6, 39.6), 0.035, gear.HEAD)
    gear.pelt(p, HEAD, gear.HAIRLINE[SEX], COMB, thick=0.24, rise=1.1, more=lambda x, y, z, q: -0.8 * gear.ramp_up(0.5 - 1.5 * gear.cp.maximum(z - 34.5, 0) - y, -0.3, 0.3) - 0.26 * gear.ramp_up(z - under(y), -0.15, 0.2) * gear.ramp_up(gear.cp.sqrt(x * x + (z - 35.4) ** 2) + 9 * (y < 0).astype('f4'), 0.75, 1.1))
    return p


@functools.lru_cache
def tail():
    p = gear.Part("helmet_tail", (-1.8, 2.4, 28.8), (1.8, 7.0, 37.2), 0.03, gear.HEAD)
    root = [(0, 2.9, 35.35), (0, 3.95, 35.75), (0.10, 4.95, 35.1)]
    gear.lock(p, root + [(0.26, 5.45, 33.7), (0.24, 5.2, 32.3), (0.02, 5.15, 31.1)], [0.42, 0.60, 0.78, 0.82, 0.74, 0.50, 0.12], flat=0.8, seed=5)
    gear.lock(p, root + [(0.50, 5.35, 33.5), (0.56, 5.1, 31.9), (0.26, 5.25, 30.5)], [0.30, 0.42, 0.50, 0.52, 0.46, 0.30, 0.05], flat=0.75, seed=9)
    gear.lock(p, root + [(-0.12, 5.5, 33.5), (-0.20, 5.25, 32.0), (-0.20, 5.3, 30.8)], [0.30, 0.42, 0.50, 0.50, 0.44, 0.28, 0.05], flat=0.75, seed=14)
    f = gear.Frame((0, 3.55, 35.56), (0, 1, 0.2), (0, 0, 1))
    p.layer(gear.polyseg([f.point(np.cos(a) * 0.5, np.sin(a) * 0.46, 0) for a in np.linspace(0, 2 * np.pi, 21)], 0.14), "rubber", 0.02)
    return p


TAIL = [(0, 3.95, 35.75), (0.10, 4.95, 35.1), (0.26, 5.45, 33.7), (0.24, 5.2, 32.3), (0.02, 5.15, 31.1), (-0.12, 5.45, 30.2)]  # it swings out at its end


def locks():
    bare = lambda p: 1.0 * (p[:, 2] < under(p[:, 1]) + 0.25)
    b = strands.tied(HEAD, hair(), COMB, gear.HAIRLINE[SEX], near=0.6, many=0.62, where=bare)
    g = strands.Ground(HEAD, hair(), soft=0.09)
    for x in (1, -1):  # they have come out from under the cap
        strands.wisp(b, g, [(1.0 * x, 3.0, 32.3), (1.05 * x, 3.1, 31.8), (0.9 * x, 3.05, 31.2)], 9, 0.011, 0.12)
    return strands.tail(b, tail(), TAIL)
