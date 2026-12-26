"""Scout: a bare head for the helmet slot. Dark hair tied in a knot, freckles, a radio headset."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Scout"
CLASS = "Head"
SEX = "female"
SUIT = "wisp"  # any garment for this body will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

# as every woman's, but closed over the ears, which are out of sight
LINE = gear.over_ears(gear.HAIRLINE[SEX])
HEAD = Head(SEX, bend(
    ((2.25, -3.2, 33.75), (0.7, 0.95, 0.55), 0.26),  # a heart: wide, high cheeks
    ((1.9, -3.4, 32.0), (0.75, 1.0, 0.7), -0.10),
    ((0, -4.7, 30.4), (0.45, 0.8, 0.5), (0, -0.30, -0.04)),  # over a small pointed chin
    ((0, -5.1, 33.3), (0.9, 1.0, 0.7), Grow(0.94, 0.98, 0.94)),  # a small nose with a round tip
    ((0, -5.5, 33.25), (0.45, 0.6, 0.4), (0, 0.12, -0.05)),
    ((0, -5.1, 34.05), (0.35, 0.5, 0.5), (0, 0.10, 0)),  # its bridge is scooped
    ((0, -4.8, 31.77), (1.4, 0.9, 0.5), Grow(0.96, 1, 1.24)),  # full lips
    ((0.55, -4.6, 34.98), (0.5, 0.7, 0.35), (-0.04, -0.12, -0.12)),  # a determined brow
    ((3.15, -0.3, 34.1), (0.8, 1.3, 1.6), Grow(0.55, 0.8, 0.66)),  # the ears lie flat in the headset
    jaw=0.90, long=0.93, lids=(13, 8), tilt=5.0, mouth=0.03, angle=0.08, apart=0.075, nose=0.0, sex=SEX), look=dict(
    arch=[(0.56, 34.94), (0.98, 35.10), (1.45, 35.27), (1.92, 35.26), (2.32, 35.08)], ends=0.85,
    freckles=0.55, lips=0.85, brow=1.05,
    buzz=dict(fade=(-0.22, 0.32), long=0.50, many=1000, body=0.42, to=(0, 3.4, 36.4), full=0.45, line=LINE),
), cut=NECK - 0.5)
COMB = gear.Comb((0, 3.2, 36.5), seed=4)
NOD = 4  # degrees she looks down (pack.py)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=360, long=0.22, wide=0.0105),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD),
    "helmet_hair": lambda side: hair(),
    "helmet_locks": lambda side: locks(),
    "helmet_headset": lambda side: gear.headset(HEAD, cup=(2.85, -0.45, 33.45)),
    "helmet_wires": lambda side: gear.wires(HEAD, cup=(2.85, -0.45, 33.45), hair=0.30),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    p = gear.Part("helmet_hair", (-4.0, -5.4, 30.4), (4.0, 6.2, 40.0), 0.035, gear.HEAD)
    gear.pelt(p, HEAD, LINE, COMB, thick=0.32, rise=1.3)
    gear.bun(p, COMB, (0, 3.72, 36.72), 0.95)
    return p


def locks():
    b = strands.tied(HEAD, hair(), COMB, LINE, near=0.75, many=0.76)
    g = strands.Ground(HEAD, hair(), soft=0.09)
    for x, many in ((1, 13), (-1, 8)):  # some have come loose before the ears and at the nape
        strands.wisp(b, g, [(2.3 * x, -2.2, 36.3), (2.75 * x, -2.55, 35.3), (2.85 * x, -2.45, 34.2), (2.55 * x, -2.75, 33.1 + 0.1 * x)], many)
        strands.wisp(b, g, [(0.9 * x, 3.0, 32.2), (0.95 * x, 3.1, 31.7), (0.8 * x, 3.05, 31.1)], 9, 0.011, 0.12)
    return strands.knot(b, hair(), (0, 3.72, 36.72), COMB.w, 0.95)

YIELDS = {slot: ("helmet_headset", "helmet_wires") for slot in ("Ear gear", "Mask")}
