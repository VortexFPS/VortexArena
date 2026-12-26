"""Trooper: a bare head for the helmet slot. Buzz cut, two days of stubble, a radio headset and a fabric gaiter."""

import numpy as np

from body import Body, Limb
import gear
import strands
from faces import Grow, Head, bend
from forms import *
from rig import Rig

TITLE = "Trooper"
CLASS = "Head"
SEX = "male"
SUIT = "meridian"  # any garment will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too
LINE = [[0, 14, 24, 31, 36, 40, 45, 52, 60, 66, 71, 76, 83, 87, 90, 100, 106, 116, 130, 150, 180],  # lower on the brow than most
        [36.72, 36.75, 36.75, 36.45, 35.95, 35.55, 35.25, 35.05, 34.7, 34.2, 33.5, 33.0, 32.95, 33.5, 34.6, 34.5, 33.4, 32.3, 31.4, 31.0, 31.0]]
HEAD = Head(SEX, bend(
    ((0, -4.9, 30.4), (1.1, 0.9, 0.6), (0, -0.28, -0.12)),  # a firm chin, cleft
    ((0, -5.1, 30.55), (0.16, 0.6, 0.28), (0, 0.08, 0)),
    ((0.9, -4.5, 35.0), (1.2, 0.8, 0.4), (0, -0.20, -0.14)),  # heavy brow, drawn together
    ((0.32, -4.8, 34.95), (0.30, 0.5, 0.35), (-0.05, -0.09, -0.05)),
    ((2.2, -3.4, 33.4), (0.6, 0.9, 0.5), 0.12),  # cheekbones
    ((2.0, -3.6, 32.2), (0.6, 0.9, 0.6), -0.10),  # lean below them
    ((0, -5.2, 34.2), (0.35, 0.6, 0.6), (0, -0.14, 0)),  # a straight nose, wide at the bridge
    ((0, -5.0, 33.9), (0.7, 0.8, 0.9), Grow(1.18)),
    ((0, -5.6, 33.3), (0.5, 0.6, 0.4), (0, 0.16, 0.05)),
    ((0, -4.8, 31.62), (1.5, 0.9, 0.5), Grow(0.95, 1, 0.78)),  # a thin mouth
    ((0.3, -4.9, 31.62), (0.9, 0.6, 0.5), (0, 0.08, 0)),
    jaw=1.01, long=1.02, lids=(8, 5), tilt=-1.5, mouth=-0.075, angle=0.08, apart=-0.05, nose=0.08, sex=SEX), look=dict(
    arch=[(0.60, 34.84), (0.95, 34.92), (1.4, 35.05), (1.95, 35.12), (2.44, 34.94)], brow=1.10, ends=0.85, nicks=[(1.80, 0.09)],
    scars=[([(1.55, 35.75), (1.72, 35.35), (1.80, 35.08), (1.86, 34.88)], 0.05), ([(2.02, 33.78), (2.08, 33.50), (2.05, 33.22)], 0.045)],  # a blade once missed the eye
    folds=[([(0.22, 34.80), (0.19, 35.02), (0.25, 35.30)], 0.05, 0.030), ([(0.98, 33.05), (1.22, 32.65), (1.42, 32.15)], 0.13, 0.022)],
    lips=0.5, stubble=0.9, beard=0.06, thick=330,
    buzz=dict(line=LINE, fade=(-0.05, 0.75), long=0.19, many=950, body=0.6, scalp=(0.40, 0.42, 0.46), close=0.0, dark=(0.35, 1.0)),
), cut=NECK - 0.5)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.3),
    "helmet_brows": lambda side: strands.brows(HEAD),
    "helmet_nap": lambda side: strands.cropped(HEAD, many=10500, sides=0.15, top=0.25, wide=0.012, where=lambda p: 1.0 - (np.abs(p[:, 1] + 0.35) < 1.0) * (p[:, 2] < 34.7)),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD),
    "helmet_headset": lambda side: gear.headset(HEAD),
    "helmet_wires": lambda side: gear.wires(HEAD, hair=0.10),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}

YIELDS = {slot: ("helmet_headset", "helmet_wires") for slot in ("Ear gear", "Mask")}
