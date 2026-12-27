"""Gunner: a bare head for the helmet slot. A heavy man of forty with a crooked smirk, his hair in rows up to a knot of curls."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Gunner"
CLASS = "Head"
SEX = "male"
SUIT = "meridian"  # any garment will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

# higher and rounder than most men's: everything is drawn up to the knot
LINE = gear.over_ears(([0, 12, 22, 30, 38, 46, 54, 61, 67, 72, 77, 83, 87, 90, 100, 106, 116, 130, 150, 180],
                       [37.55, 37.45, 37.20, 36.80, 36.30, 35.80, 35.30, 34.80, 34.20, 33.50, 33.0, 32.95, 33.5, 34.6, 34.5, 33.5, 32.7, 32.2, 32.0, 32.0]))
HEAD = Head(SEX, bend(
    ((2.1, -3.4, 33.15), (0.8, 1.0, 0.65), 0.26),  # full cheeks
    ((1.60, -4.0, 32.75), (0.7, 0.8, 0.55), (0.05, -0.13, 0.12), 1),  # the smirk is on the left
    ((1.32, -4.4, 31.7), (0.3, 0.5, 0.35), (0.07, 0.05, 0.07), 1),
    ((2.15, -2.8, 31.4), (0.9, 1.3, 0.8), 0.12),  # heavy jaws
    ((1.0, -3.6, 29.9), (1.4, 1.2, 0.55), (0, -0.22, -0.10)),  # and a second chin
    ((0, -4.7, 30.35), (0.95, 0.9, 0.6), (0, -0.14, -0.04)),
    ((0, -5.0, 33.15), (1.1, 1.1, 0.7), Grow(1.34, 0.96, 1.04)),  # a broad, low nose
    ((0, -5.3, 34.0), (0.5, 0.6, 0.5), (0, 0.12, 0)),
    ((0, -5.0, 33.9), (0.8, 0.8, 0.8), Grow(1.25, 1, 1)),
    ((0.9, -4.5, 35.05), (1.3, 0.8, 0.45), (0, -0.16, -0.04)),
    ((0, -4.8, 31.62), (1.5, 0.9, 0.55), Grow(1.0, 1, 1.10)),  # full lips
    ((3.2, -0.3, 33.9), (0.8, 1.2, 1.3), Grow(1.0, 1.04, 0.96)),
    jaw=1.01, long=1.0, lids=(8, 8), tilt=1.5, mouth=0.02, skew=0.12, angle=0.03, apart=0.05, nose=-0.03, sex=SEX), look=dict(
    arch=[(0.50, 35.02), (0.95, 35.20), (1.45, 35.38), (1.98, 35.36), (2.50, 35.06)], brow=1.25, ends=0.85,
    folds=[
        ([(1.02, 33.10), (1.36, 32.72), (1.60, 32.22), (1.66, 31.80)], 0.13, 0.050, 1),
        ([(1.02, 33.10), (1.30, 32.74), (1.50, 32.30)], 0.14, 0.026, -1),
        ([(2.10, 34.40), (2.44, 34.42), (2.72, 34.50)], 0.04, 0.016),
        ([(1.0, 33.88), (1.4, 33.76), (1.85, 33.92)], 0.10, 0.014),
    ],
    lips=0.7, lipstick=(0.80, 0.56, 0.56), stubble=1.0, beard=0.09, thick=420, coarse=0.55, shadow=(0.50, 0.48, 0.48), wrinkles=0.35,
    buzz=dict(line=LINE, fade=(-0.12, 0.40), long=0.16, many=900, body=0.6, to=(0, 1.0, 39.6), close=0.30, scalp=(0.56, 0.50, 0.48)),
), cut=NECK - 0.5)
COMB = gear.Comb((0, 1.0, 39.1), seed=21)
KNOT = (0, 1.25, 39.55)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=460, long=0.28, wide=0.013),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, seed=7, thick=0.30),
    "helmet_hair": lambda side: hair(),
    "helmet_locks": lambda side: locks(),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    p = gear.Part("helmet_hair", (-4.0, -5.4, 30.4), (4.0, 4.8, 41.2), 0.035, gear.HEAD)
    gear.cornrows(p, HEAD, LINE, COMB)
    gear.bun(p, COMB, KNOT, 0.92)
    return gear.own_mesh(p, (7500, 700, 300))


def locks():
    b = strands.edges(HEAD, hair(), COMB, LINE)
    return strands.curls(b, hair(), KNOT, 0.95, many=200, where=lambda p: 1.0 * (p[:, 2] > 38.95))
