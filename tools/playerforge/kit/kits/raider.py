"""Raider: a bare head for the helmet slot. Shaved sides under a ragged crest, goggles on the brow, war paint."""

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Raider"
CLASS = "Head"
SEX = "male"
SUIT = "meridian"  # any garment will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

# two fingers of paint along each cheekbone, clear of the shadow of the goggles
STRIPES = [[(x * a, z + k) for a, z in ((0.98, 32.98), (1.6, 33.16), (2.45, 33.52), (2.62, 33.48), (2.55, 33.36), (1.75, 32.94), (1.05, 32.78))] for x in (-1, 1) for k in (0.0, -0.32)]
HEAD = Head(SEX, bend(
    ((0, -4.8, 30.5), (0.7, 0.9, 0.7), (0, -0.20, -0.16)),  # long chin
    ((2.2, -3.4, 33.5), (0.65, 0.95, 0.5), 0.20),  # high cheekbones
    ((1.85, -3.7, 32.4), (0.8, 1.2, 0.95), -0.22),
    ((1.3, -4.4, 35.15), (0.9, 0.8, 0.35), (0, -0.10, 0.02)),
    ((0, -5.3, 33.9), (0.3, 0.6, 0.5), (0, -0.34, 0)),  # hooked nose, once broken
    ((0, -5.1, 33.1), (0.9, 1.0, 0.6), Grow(0.86, 1, 1.10)),
    ((0, -5.6, 33.2), (0.4, 0.5, 0.35), (0, -0.10, -0.14)),
    ((0, -4.8, 31.62), (1.5, 0.9, 0.5), Grow(1.10, 1, 0.80)),  # a long mouth that smirks
    ((0.4, -4.9, 31.62), (0.9, 0.6, 0.5), (0, 0.10, 0)),
    ((1.60, -4.1, 32.75), (0.6, 0.8, 0.5), (0.05, -0.13, 0.11), 1),
    ((1.35, -4.4, 31.7), (0.3, 0.5, 0.35), (0.06, 0.04, 0.06), 1),
    ((3.2, -0.2, 34.0), (0.8, 1.3, 1.5), Grow(1.30, 1.10, 1.10)),  # ears that stand off
    jaw=0.90, long=1.06, broken=0.15, lids=(8, 9), tilt=5.0, mouth=0.02, skew=0.12, angle=0.09, apart=0.07, nose=0.15, sex=SEX), look=dict(
    arch=[(0.52, 34.84), (0.95, 35.04), (1.5, 35.34), (2.0, 35.42), (2.46, 35.16)], ends=0.45,
    folds=[([(0.92, 33.05), (1.22, 32.70), (1.44, 32.25), (1.50, 31.90)], 0.10, 0.045, 1)],
    strip=0.50, lips=0.5, stubble=0.55, beard=0.07, thick=260, brow=0.85, browtone=0.38, paints=[((0.12, 0.12, 0.14), STRIPES)],
    buzz=dict(fade=(0.0, 0.9), long=0.12, many=900, body=0.55, scalp=(0.60, 0.61, 0.65), close=0.0, dark=(0.6, 1.4), natural=(0.17, 0.17, 0.19)),
), cut=NECK - 0.5)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="suit", loose=0.15, seed=9),
    "helmet_crest": lambda side: gear.crest(HEAD, tall=0.50, wide=0.20),
    "helmet_locks": lambda side: strands.crest(HEAD),
    "helmet_goggles": lambda side: gear.goggles(HEAD),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}

YIELDS = {"Visor": ("helmet_goggles",)}
