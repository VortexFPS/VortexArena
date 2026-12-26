"""Smuggler: a bare head for the helmet slot. A gaunt young man with hair to his shoulders, a broken nose and a crooked smirk."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Smuggler"
CLASS = "Head"
SEX = "male"
SUIT = "meridian"  # any garment will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

LINE = gear.over_ears(gear.HAIRLINE[SEX])
HEAD = Head(SEX, bend(
    ((1.85, -3.6, 32.5), (0.8, 1.2, 1.0), -0.34),  # hollow cheeks
    ((2.2, -3.4, 33.55), (0.55, 0.9, 0.42), 0.16),
    ((2.3, -1.6, 32.0), (0.8, 1.6, 1.2), -0.14),
    ((2.15, -3.2, 35.3), (0.5, 0.8, 0.5), -0.12),
    ((0, -4.7, 30.4), (0.65, 0.85, 0.55), (0, -0.12, -0.12)),
    ((0, -5.2, 34.0), (0.32, 0.6, 0.55), (0, -0.24, 0)),
    ((0, -5.0, 33.2), (0.9, 1.0, 0.7), Grow(0.84, 1.02, 1.06)),
    ((0, -5.5, 33.15), (0.4, 0.55, 0.35), (0, -0.05, -0.05)),
    ((0, -4.8, 31.62), (1.5, 0.9, 0.5), Grow(0.92, 1, 0.90)),
    ((1.50, -4.1, 32.70), (0.6, 0.8, 0.5), (0.04, -0.12, 0.10), -1),  # smirks on the right
    ((1.30, -4.4, 31.7), (0.3, 0.5, 0.35), (0.06, 0.05, 0.07), -1),
    ((1.4, -4.3, 35.35), (1.0, 0.9, 0.45), (0, -0.04, 0.11), -1),
    ((3.2, -0.2, 34.0), (0.8, 1.3, 1.5), Grow(0.95, 0.98, 1.0)),
    jaw=0.86, long=1.09, broken=-0.24, lids=(10, 7), tilt=4.0, mouth=0.0, skew=-0.11, angle=0.10, apart=-0.03, nose=0.14, sex=SEX), look=dict(
    arch=[(0.46, 34.92), (0.92, 35.06), (1.45, 35.24), (1.98, 35.26), (2.46, 35.00)], brow=0.95, ends=0.6,
    folds=[([(0.90, 33.02), (1.16, 32.66), (1.36, 32.20), (1.42, 31.85)], 0.10, 0.045, -1), ([(0.90, 33.02), (1.12, 32.68), (1.26, 32.30)], 0.10, 0.020, 1),
           ([(0.95, 33.84), (1.35, 33.70), (1.85, 33.86)], 0.11, 0.016)],
    lips=0.55, stubble=0.45, beard=0.10, thick=170, coarse=0.5, moustache=0.60, scars=[([(-1.05, 35.30), (-1.18, 35.05), (-1.24, 34.90)], 0.035)],
    buzz=dict(line=LINE, fade=(-0.12, 0.40), long=0.50, many=1000, body=0.42, to=(0.25, 4.2, 34.0), full=0.45),
), cut=NECK - 0.5)
COMB = gear.Comb((0.25, 5.0, 33.5), seed=31)  # combed back from the brow

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=400, long=0.25, wide=0.012),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="leather", seed=13),
    "helmet_hair": lambda side: hair(),
    "helmet_fall": lambda side: fall()[0],
    "helmet_locks": lambda side: locks(),
    "helmet_moustache": lambda side: strands.moustache(HEAD, many=120, long=0.72, wide=0.018, clear=True, deep=(1.9, 1.25, 0.9)),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    p = gear.Part("helmet_hair", (-4.0, -5.4, 30.8), (4.0, 4.6, 40.2), 0.035, gear.HEAD)
    gear.pelt(p, HEAD, LINE, COMB, thick=0.42, rise=1.3, wave=0.10)
    return p


@functools.lru_cache
def fall():
    p = gear.Part("helmet_fall", (-4.0, -4.2, 28.9), (4.0, 4.3, 38.4), 0.035, gear.HEAD)
    lines = gear.curtain(p)
    front = [(-0.9, -3.35, 38.0), (-2.0, -3.35, 37.0), (-2.85, -2.75, 35.5), (-3.2, -2.35, 33.9), (-3.0, -2.35, 32.4), (-3.12, -2.2, 31.0)]  # one lock has slipped forward
    gear.lock(p, front, [0.04, 0.20, 0.30, 0.32, 0.25, 0.10], flat=0.45, seed=77, side=(0.5, -0.85, 0), wave=0.05)
    return p, lines + [gear.curve(front, 6)]


def locks():
    b = strands.tied(HEAD, hair(), COMB, LINE, near=2.0, many=0.55, where=lambda p: 1.0 * (p[:, 2] > 35.0))
    b = strands.hanging(b, *fall(), many=330, wide=0.032, where=lambda p: 1.0 * (p[:, 2] < 37.2))
    return b
