"""Veteran: a bare head for the helmet slot. Grey beard, an old scar with a patch over the eye, a wool beret."""

import numpy as np

from body import Body
import gear
import strands
from faces import Grow, Head, bend
from forms import Fit
from rig import Rig

TITLE = "Veteran"
CLASS = "Head"
SEX = "male"
SUIT = "meridian"  # any garment will do: they are one mesh
B = Body(SEX)
R = Rig()
F = Fit(B, R)
NECK = 28.9
BARE = lambda p: (p[:, 2] > NECK + 0.15 + 0.12 * (p[:, 1] + 2)) & (np.abs(p[:, 0]) < 4)
HIDE = lambda p: (p[:, 2] > 29.2) & (np.abs(p[:, 0]) < 4)  # the mannequin has a head too

HEAD = Head(SEX, bend(
    ((2.0, -3.0, 31.0), (0.7, 1.1, 0.6), 0.10),  # jowls
    ((1.0, -4.2, 30.6), (1.2, 1.0, 0.8), (0.05, -0.22, -0.10)),
    ((0, -4.7, 30.3), (0.8, 0.9, 0.6), (0, -0.20, -0.22)),
    ((0.75, -4.9, 32.35), (0.6, 0.6, 0.28), (0, -0.08, 0)),  # moustache
    ((0.9, -4.5, 35.1), (1.2, 0.8, 0.4), (0, -0.22, -0.18)),  # a brow that has come down
    ((2.1, -3.4, 33.6), (0.6, 0.9, 0.4), 0.14),
    ((1.8, -3.8, 32.9), (0.6, 0.9, 0.6), -0.18),  # hollow cheeks
    ((0, -5.3, 34.0), (0.35, 0.6, 0.45), (0, -0.32, 0)),  # a big nose with a hump
    ((0, -5.0, 33.2), (1.0, 1.1, 0.7), Grow(1.24, 1.06, 1.10)),
    ((0, -5.6, 33.1), (0.5, 0.6, 0.4), (0, -0.10, -0.22)),  # and a tip that has come down
    ((2.2, -3.2, 35.3), (0.5, 0.8, 0.5), -0.16),  # hollow temples
    ((1.45, -4.3, 33.75), (0.5, 0.6, 0.22), (0, -0.07, -0.05)),  # bags under the eyes
    ((0, -4.8, 31.62), (1.5, 0.9, 0.5), Grow(1.04, 1, 0.60)),  # lips gone thin
    ((0.3, -4.9, 31.62), (0.9, 0.6, 0.5), (0, 0.10, 0)),
    ((3.2, -0.4, 33.6), (0.8, 1.2, 1.2), Grow(1.15, 1.12, 1.14)),  # ears never stop growing
    jaw=1.03, long=1.06, broken=0.10, lids=(17, 5), tilt=-4.0, mouth=-0.09, skew=0.03, angle=0.07, sex=SEX), look=dict(
    arch=[(0.42, 34.92), (0.88, 35.02), (1.4, 35.08), (1.95, 34.94), (2.46, 34.60)], ends=0.8,
    lips=0.45, stubble=1.0, beard=0.30, thick=620, coarse=0.75, shadow=(0.46, 0.43, 0.42), wrinkles=1.6, bulk=0.13,
    folds=[
        ([(0.80, 33.15), (1.10, 32.78), (1.38, 32.28), (1.50, 31.80)], 0.14, 0.060),  # from the nose to the mouth
        ([(0.0, 35.70), (0.6, 35.76), (1.3, 35.78), (1.95, 35.58)], 0.055, 0.035),
        ([(0.0, 36.00), (0.7, 36.08), (1.4, 36.08), (2.0, 35.90)], 0.055, 0.030),
        ([(0.25, 34.84), (0.21, 35.06), (0.26, 35.32)], 0.06, 0.042),  # a frown that stayed
        ([(0.95, 33.86), (1.35, 33.70), (1.85, 33.88)], 0.12, 0.018),  # bags under the eyes
        ([(2.02, 34.44), (2.32, 34.58), (2.62, 34.80)], 0.04, 0.028),
        ([(2.06, 34.30), (2.42, 34.28), (2.74, 34.30)], 0.04, 0.030),
        ([(2.02, 34.16), (2.32, 33.98), (2.55, 33.76)], 0.04, 0.026),
        ([(1.78, 33.15), (1.98, 32.65), (1.98, 32.15)], 0.18, 0.035),
    ],
    buzz=dict(fade=(0.0, 0.8), long=0.16, many=1050, scalp=(0.50, 0.52, 0.55), close=0.0, dark=(0.45, 1.0)), brow=1.2,
), cut=NECK - 0.5)

PIECES = {
    "helmet_skin": lambda side: HEAD.skin(density=1.2),
    "helmet_brows": lambda side: strands.brows(HEAD, many=440, long=0.33, wide=0.0145),
    "helmet_gaiter": lambda side: gear.gaiter(HEAD, mat="suit"),
    "helmet_beard": lambda side: strands.beard(HEAD),
    "helmet_nap": lambda side: strands.cropped(HEAD, many=1400, sides=0.17, top=0.17, wide=0.018, where=lambda p: 1.0 * (p[:, 2] < 35.6)),
    "helmet_beret": lambda side: gear.beret(HEAD),
    "helmet_patch": lambda side: gear.patch(HEAD, -1),
}
SIDED = {
    "helmet_eye": lambda side: HEAD.eye(),
    "helmet_lash": lambda side: HEAD.lash(),
}
