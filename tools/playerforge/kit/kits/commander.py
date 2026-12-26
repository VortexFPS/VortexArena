"""Commander: a bare head for the helmet slot. A woman of nearly sixty: silver hair in a braid, a hooked nose, a half-smile."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Commander"
CLASS = "Head"
SEX = "female"
SUIT = "wisp"  # any garment for this body will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

LINE = gear.over_ears(gear.HAIRLINE[SEX])
HEAD = Head(SEX, bend(
    ((0, -5.2, 33.95), (0.34, 0.6, 0.48), (0, -0.25, 0.02)),  # a narrow nose with a high hook
    ((0, -5.1, 33.2), (0.9, 1.0, 0.6), Grow(0.90, 1.0, 1.0)),
    ((0, -5.6, 33.1), (0.42, 0.55, 0.36), (0, -0.03, -0.11)),
    ((2.2, -3.3, 33.55), (0.65, 0.95, 0.45), 0.24),  # strong cheekbones
    ((1.75, -3.8, 32.45), (0.6, 0.9, 0.6), -0.24),  # hollow under them
    ((1.62, -3.6, 31.05), (0.50, 0.9, 0.42), 0.15),  # jowls: the jaw is no longer one clean line
    ((1.05, -4.2, 30.85), (0.30, 0.7, 0.40), -0.08),
    ((0, -4.7, 30.4), (0.55, 0.9, 0.55), (0, -0.09, -0.04)),
    ((0.95, -4.4, 34.95), (1.1, 0.8, 0.4), (0, 0.09, 0.05)),  # no ridge over the eyes
    ((2.15, -3.3, 35.3), (0.5, 0.8, 0.5), -0.16),
    ((1.40, -4.3, 33.78), (0.45, 0.6, 0.18), (0, -0.09, -0.05)),  # bags under the eyes
    ((0, -4.8, 31.77), (1.4, 0.9, 0.5), Grow(1.02, 1, 0.80)),
    ((1.50, -4.2, 32.75), (0.6, 0.8, 0.5), (0.03, -0.10, 0.09), 1),  # half a smile, on the left
    ((3.15, -0.3, 33.7), (0.8, 1.2, 1.3), Grow(1.05, 1.08, 1.14)),
    jaw=0.94, long=1.015, lids=(18, 8), tilt=1.0, mouth=0.03, skew=0.085, angle=0.08, apart=0.03, nose=0.02, sex=SEX), look=dict(
    arch=[(0.62, 35.06), (0.98, 35.24), (1.45, 35.47), (1.90, 35.45), (2.38, 35.08)], ends=0.55,
    lips=0.9, lipstick=(0.76, 0.44, 0.43), brow=0.76, browtone=0.26, wrinkles=1.25, rough=1.25,
    folds=[
        ([(0.84, 33.10), (1.14, 32.74), (1.40, 32.26), (1.50, 31.85)], 0.13, 0.060),  # laugh lines
        ([(1.22, 31.50), (1.30, 31.20), (1.26, 30.88)], 0.09, 0.034),  # and those that run down from the mouth
        ([(1.50, 32.60), (1.72, 32.15), (1.74, 31.75)], 0.12, 0.022, 1),
        ([(2.06, 34.52), (2.36, 34.66), (2.66, 34.90)], 0.04, 0.024),
        ([(2.10, 34.38), (2.46, 34.36), (2.78, 34.40)], 0.04, 0.026),
        ([(2.06, 34.24), (2.36, 34.06), (2.60, 33.84)], 0.04, 0.022),
        ([(0.92, 33.86), (1.36, 33.66), (1.90, 33.84)], 0.09, 0.030),
        ([(0.0, 35.85), (0.7, 35.92), (1.4, 35.92), (2.0, 35.72)], 0.055, 0.020),
    ],
    buzz=dict(line=LINE, fade=(-0.26, 0.20), long=0.60, many=620, body=0.42, dark=(0.3, 1.1), scalp=(0.66, 0.58, 0.55), to=(0, 3.2, 35.6), full=0.24, streak=0.6),
), cut=NECK - 0.5)
LOBE = np.array((2.98, -1.15, 32.42))
COMB = gear.Comb((0, 3.1, 35.7), seed=12)
# down from the back of the head, clear of any collar
BRAID = [(0, 2.95, 36.2), (0.02, 3.75, 35.5), (0.06, 4.05, 34.2), (0.12, 3.95, 32.8), (0.22, 3.95, 31.4), (0.34, 4.15, 30.0), (0.40, 4.35, 29.0)]

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=230, long=0.21, wide=0.010),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="suit", seed=5),
    "helmet_hair": lambda side: hair(),
    "helmet_tail": lambda side: plait()[0],
    "helmet_locks": lambda side: locks(),
    "helmet_rings": lambda side: rings(),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    p = gear.Part("helmet_hair", (-4.0, -5.4, 30.4), (4.0, 4.8, 40.0), 0.035, gear.HEAD)
    gear.pelt(p, HEAD, LINE, COMB, thick=0.36, rise=1.3, inset=0.18, frayed=0.34)
    return p


@functools.lru_cache
def plait():
    p = gear.Part("helmet_tail", (-1.4, 2.2, 28.2), (1.8, 5.4, 37.2), 0.03, gear.HEAD)
    lines = gear.braid(p, BRAID, wide=0.60, thick=0.62, step=1.7)
    return gear.own_mesh(p, (1400, 1400, 1400, 260)), lines


def rings():
    """A small hoop in each ear."""
    g = gear.Rods(HEAD, "helmet_rings")
    a = np.linspace(0, 2 * np.pi, 28, endpoint=False)[:, None]
    for x in (1, -1):
        g.rod(LOBE * (x, 1, 1) + (0.06 * x, 0, -0.27) + 0.36 * (np.cos(a) * (0.12 * x, 0.99, 0) + np.sin(a) * (0.10 * x, 0, 0.99)), (x, 0, 0), 0.05, mat="metal", closed=True)
    return g


def locks():
    b = strands.tied(HEAD, hair(), COMB, LINE, near=0.65, many=0.66, fine=0.65, calm=0.5)
    g = strands.Ground(HEAD, hair(), soft=0.09)
    for x, many in ((1, 6), (-1, 5)):
        strands.wisp(b, g, [(2.45 * x, -2.0, 35.75), (2.88 * x, -2.25, 35.0), (3.0 * x, -1.9, 34.2), (2.95 * x, -1.35, 33.7)], many, 0.010, 0.10, broad=1.4)
    p, lines = plait()
    return strands.braid(b, p, lines, many=145, end=(BRAID[-1], (0.05, 0.12, -1.0)))
