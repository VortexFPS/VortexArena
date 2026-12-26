"""Pilot: a bare head for the helmet slot. Short hair swept to one side, shaved below, mirrored flying glasses."""

import functools

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Pilot"
CLASS = "Head"
SEX = "female"
SUIT = "wisp"  # any garment for this body will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

# the shaved side: the hair comes further forward at the corner of the brow than most women's
LINE = [[0, 15, 26, 33, 39, 44, 50, 57, 64, 69, 74, 82, 87, 90, 100, 106, 116, 130, 150, 180],
        [36.75, 36.75, 36.65, 36.25, 35.80, 35.45, 35.2, 34.95, 34.6, 34.1, 33.6, 33.4, 33.9, 34.4, 34.3, 33.4, 32.6, 32.15, 31.95, 31.7]]
HEAD = Head(SEX, bend(
    ((2.3, -1.6, 31.5), (0.6, 1.5, 0.7), (0.03, 0, -0.03)),  # a sharp corner to the jaw
    ((0, -4.7, 30.4), (0.8, 0.9, 0.6), (0, -0.24, -0.04)),
    ((0.62, -4.5, 30.35), (0.40, 0.8, 0.45), (0.13, -0.10, 0)),  # and a broad chin
    ((2.2, -3.3, 33.35), (0.6, 0.9, 0.5), 0.13),  # flat cheekbones
    ((1.85, -3.6, 32.4), (0.8, 1.2, 0.95), -0.16),
    ((0, -5.2, 34.15), (0.30, 0.6, 0.6), (0, -0.30, 0)),  # a long straight nose with a high bridge and a blunt tip
    ((0, -5.1, 33.2), (0.9, 1.0, 0.7), Grow(0.95, 1, 0.98)),
    ((0, -5.4, 33.2), (0.45, 0.6, 0.4), (0, 0.07, 0.05)),
    ((0, -4.8, 31.77), (1.4, 0.9, 0.5), Grow(1.15, 1, 0.92)),
    ((0.4, -4.9, 31.50), (0.6, 0.5, 0.25), (0, -0.07, -0.02)),  # the lower lip is the fuller one
    ((0.55, -4.6, 34.95), (0.5, 0.7, 0.35), (-0.03, -0.09, -0.08)),  # brows drawn together
    ((1.4, -4.3, 35.55), (1.0, 0.9, 0.55), (0, -0.05, 0.17), 1),  # one brow asks a question
    ((1.2, -4.4, 35.2), (1.0, 0.9, 0.45), (0, -0.07, -0.08), -1),
    ((3.15, -0.2, 34.0), (0.8, 1.3, 1.5), Grow(1.0, 1.04, 1.10)),
    jaw=1.0, long=1.10, lids=(15, 8), tilt=-1.5, mouth=-0.01, skew=0.05, angle=0.13, apart=-0.05, nose=0.10, sex=SEX), look=dict(
    arch=[(0.46, 34.98), (0.90, 35.21), (1.38, 35.46), (1.82, 35.48), (2.38, 35.12)], ends=0.5,
    lens=(0.60, 0.53, 0.44), lips=0.95, lipstick=(0.72, 0.36, 0.36), brow=0.95,
    buzz=dict(line=LINE, fade=(0.0, 1.5), long=0.17, many=1300, scalp=(0.68, 0.64, 0.60), close=0.0, dark=(0.28, 0.80)),
), cut=NECK - 0.5)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=340, long=0.22, wide=0.0105),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="leather"),
    "helmet_hair": lambda side: hair(),
    "helmet_locks": lambda side: strands.combed_over(HEAD, hair(), gear.SWEPT, low),
    "helmet_nap": lambda side: strands.cropped(HEAD, many=5200, sides=0.12, top=0.17, wide=0.012, tone=(0.0, 0.7), where=lambda p: 1.0 * (low(p) < 0.1)),
    "helmet_shades": lambda side: gear.shades(HEAD),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}


@functools.lru_cache
def hair():
    return gear.swept(HEAD)


def low(p):
    """Height above the edge of the long hair (see gear.swept)."""
    x, y, z = p.T
    return z - (37.0 + np.where(x > 0, 0.45, 0.40) * x + 0.05 * (y + 0.4) - 0.06 * np.clip(y - 0.5, 0, 9) ** 2)

YIELDS = {"Visor": ("helmet_shades",)}  # one pair of glasses is enough
