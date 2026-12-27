"""Ranger: hooded field scout. A waxed canvas hood over a one-eyed mask, tan plates, one orange shoulder, a heavy field garment."""

import numpy as np

from body import Body, Limb
from forms import *
from gloves import dye_hands, gloves
from preview import looks
from rig import Rig
import sculpt as SCULPT

SEX = "male"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
HIDE = lambda c: ((c[:, 2] > 31) & (np.abs(c[:, 0]) < 6)) | ((c[:, 2] > 29.0) & (c[:, 1] < -1.9) & (np.abs(c[:, 0]) < 3))
SHEET = {"front": (355, 0), "side": (768, 90), "back": (1194, 180)}
SCALE, CROWN = 14.5, 30
TITLE = "Ranger"
CLASS = "Field scout"
# coat, mark: tan ceramic. accent: orange. coat3: charcoal shell. coat2: grey-brown moulding. leather: tan canvas
# of the thigh pouches. nylon: olive canvas of the garment. suit: charcoal cloth. rubber: black webbing and padding.
LOOK = looks({
    "coat": ("B09A7D", 0.45, 0.0), "mark": ("B09A7D", 0.45, 0.0), "accent": ("CC6A2C", 0.42, 0.0), "coat2": ("4B4740", 0.5, 0.0), "coat3": ("2C2C2E", 0.45, 0.0),
    "print": ("D8D6CE", 0.45, 0.0), "leather": ("8C7B61", 0.93, 0.0), "nylon": ("5E5946", 0.88, 0.0), "suit": ("343230", 0.9, 0.0), "rubber": ("302E2B", 0.72, 0.0),
    "metal": ("5D5A53", 0.34, 0.85), "steel": ("8F8B81", 0.36, 0.95), "visor": ("1F7A34", 0.08, 0.9), "glow": ("50A131", 0.4, 0.0)})


def S(verts, faces, thick, mirror=True, grow=0.1, inside=None):
    return sheet(verts, faces, thick, mirror, grow, inside)


def shield(limb, t, verts, faces, thick, grow=0.1):
    """A plate on a limb; t is somewhere along the limb behind it."""
    return sheet(verts, faces, thick, False, grow, limb.axis(t))


def bolts(p, l, points, r=0.24, along=(0, 1, 0), sym=True, mat="metal"):
    for x, y, z in points:
        for s in (1, -1) if sym else (1,):
            p.bolt(l, (x * s, y, z), r, mat, along=(along[0] * s, *along[1:]))


def links(points, normals, across, pitch):
    """Evenly spaced frames along a strap: w out of the body, u across the strap."""
    run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(points, axis=0), axis=1))]
    n = int(run[-1] // pitch)
    at = np.linspace(0, run[-1], 2 * n + 1)[1::2]
    pick = lambda a, t: np.array([np.interp(t, run, a[:, i]) for i in range(3)])
    return [Frame(pick(points, t), pick(normals, t), pick(across, t)) for t in at]


def broad(k, points):
    return {n: (x * k, y, z) for n, (x, y, z) in points.items()}


class Drape:
    """A smooth closed form through measured points, seen from a centre inside it, with folds laid on.

    points: (x, y, z) with x >= 0, mirrored. folds: (points, height, width); a negative height is a hollow.
    """

    def __init__(self, centre, points, folds=(), smoothing=0.002):
        from scipy.interpolate import RBFInterpolator

        self.c = np.array(centre, float)
        q = np.array(points, float)
        q = np.vstack([q, q[q[:, 0] > 0.02] * (-1, 1, 1)]) - self.c
        r = np.linalg.norm(q, axis=1)
        self.rbf = RBFInterpolator(q / r[:, None], r, kernel="thin_plate_spline", smoothing=smoothing)
        nt, nf = 361, 721
        th, ph = np.meshgrid(np.linspace(0, np.pi, nt), np.linspace(-np.pi, np.pi, nf), indexing="ij")
        d = np.stack([np.sin(th) * np.cos(ph), np.sin(th) * np.sin(ph), np.cos(th)], -1).reshape(-1, 3)
        t = self.rbf(d)
        t = t + self.wrinkle(self.c + d * t[:, None], folds)
        t = t.reshape(nt, nf)
        gt = np.gradient(t, np.pi / (nt - 1), axis=0)
        gf = np.gradient(t, 2 * np.pi / (nf - 1), axis=1) / np.maximum(np.sin(th), 0.02)
        self.table = t
        self.slope = 1 / np.sqrt(1 + (gt * gt + np.minimum(gf * gf, 60)) / (t * t))
        self.n = nt, nf
        self.lo, self.hi = [np.array(k) for k in ((self.c + d * t.reshape(-1, 1)).min(0) - 0.6, (self.c + d * t.reshape(-1, 1)).max(0) + 0.6)]

    @staticmethod
    def wrinkle(p, folds):
        out = np.zeros(len(p))
        for pts, amp, width in folds:
            for m in (1, -1):
                q = curve(np.array(pts, float) * (m, 1, 1), 6)
                near = np.nonzero(((p > q.min(0) - 3 * width - 0.6) & (p < q.max(0) + 3 * width + 0.6)).all(1))[0]
                whole, p = p, p[near]
                best = np.full(len(p), 1e9)
                a, b = q[:-1], q[1:]
                run = np.linspace(0, 1, len(q))
                where = np.zeros(len(p))
                for i, (u, v) in enumerate(zip(a, b)):
                    k = np.clip(((p - u) @ (v - u)) / max((v - u) @ (v - u), 1e-9), 0, 1)
                    e = np.linalg.norm(p - u - k[:, None] * (v - u), axis=1)
                    j = e < best
                    best[j] = e[j]
                    where[j] = run[i] + k[j] * (run[1] - run[0])
                out[near] += amp * np.exp(-((best / width) ** (1.25 if amp > 0 else 2))) * np.clip(np.sin(np.pi * np.clip(where, 0.04, 0.96)) * 1.6, 0, 1)
                p = whole
        return out

    def field(self, grow=0.0):
        from cupyx.scipy.ndimage import map_coordinates

        t, s = cp.asarray(self.table, "f4"), cp.asarray(self.slope, "f4")
        nt, nf = self.n
        c = [float(x) for x in self.c]

        def fn(x, y, z):
            x, y, z = cp.broadcast_arrays(x - c[0], y - c[1], z - c[2])
            r = cp.sqrt(x * x + y * y + z * z) + 1e-6
            k = cp.stack([cp.arccos(cp.clip(z / r, -1, 1)) * ((nt - 1) / np.pi), (cp.arctan2(y, x) + np.pi) * ((nf - 1) / (2 * np.pi))])
            return (r - map_coordinates(t, k, order=1, mode="nearest")) * map_coordinates(s, k, order=1, mode="nearest") - grow

        return Field(fn, self.lo - abs(grow), self.hi + abs(grow))

    def cling(self, points, lift=0.0):
        """The points on the surface straight out from the centre."""
        q = np.array(points, float) - self.c
        d = q / np.linalg.norm(q, axis=1, keepdims=True)
        from scipy.ndimage import map_coordinates as mc

        nt, nf = self.n
        r = mc(self.table, [np.arccos(d[:, 2]) * ((nt - 1) / np.pi), (np.arctan2(d[:, 1], d[:, 0]) + np.pi) * ((nf - 1) / (2 * np.pi))], order=1)
        return self.c + d * (r + lift)[:, None]


# ---------------------------------------------------------------- the hood
HOOD = Drape((0, 0.6, 35.0), [
    # the ridge, front to back
    (0, -6.15, 36.7), (0, -5.0, 37.6), (0, -3.5, 38.45), (0, -1.9, 39.1), (0, -0.3, 39.75), (0, 1.5, 40.05), (0, 3.0, 39.85), (0, 4.1, 39.3), (0, 4.65, 38.5), (0, 5.0, 37.5), (0, 5.2, 36.0), (0, 5.12, 34.2), (0, 5.3, 32.8), (0, 5.6, 31.6), (0, 5.62, 30.6), (0, 5.45, 29.6), (0, 4.6, 28.5),
    # the outline from the front: it falls on to the shoulders and is gathered there
    (1.3, 1.5, 39.68), (1.9, 1.5, 38.98), (2.4, 1.5, 38.05), (3.02, 1.4, 37.05), (3.45, 1.3, 36.1), (4.1, 1.2, 34.9), (4.6, 1.1, 33.8), (4.9, 1.05, 32.8), (5.0, 1.05, 31.8), (4.75, 1.1, 30.8), (4.4, 1.1, 29.9), (3.9, 1.1, 29.1),
    # along the opening
    (1.35, -4.75, 36.75), (2.6, -2.95, 35.75), (3.3, -2.0, 34.7), (3.95, -1.35, 33.6), (4.45, -0.95, 32.55), (4.4, -0.6, 31.6), (3.95, -0.3, 30.7), (3.4, -0.1, 29.9),
    # the quarters
    (1.6, -2.9, 38.0), (1.62, -0.9, 38.85), (1.45, 0.3, 39.35), (2.55, 3.9, 36.6), (1.7, 3.9, 38.5), (3.0, 4.1, 34.9), (3.7, 4.0, 33.2), (3.85, 4.1, 31.8), (3.8, 4.1, 30.7), (3.5, 3.95, 29.5), (4.65, 2.3, 32.9), (4.95, 2.5, 31.6), (4.9, 2.6, 30.6), (4.5, 2.5, 29.7),
    # what the opening cuts away
    (0, -5.5, 35.2), (1.9, -4.2, 35.0), (2.5, -3.2, 33.4), (0, -4.4, 33.0), (0, -3.4, 31.0), (2.2, -2.6, 31.0), (0, -1.6, 29.2), (2.4, -1.4, 29.3), (0, 0.8, 28.3), (2.2, 1.2, 28.4)],
    folds=[
        # six soft folds of heavy cloth: it hangs from the crown and gathers where it rests on the collar
        ([(1.5, 3.9, 38.7), (2.3, 4.2, 37.0), (3.0, 4.2, 35.3), (3.7, 3.7, 33.6), (3.9, 3.3, 32.6)], 0.34, 0.52),
        ([(1.1, 4.9, 37.2), (1.7, 5.0, 35.6), (2.5, 4.7, 33.9), (3.0, 4.2, 32.7)], -0.3, 0.46),
        ([(2.3, 2.2, 38.2), (3.1, 2.3, 36.5), (3.9, 2.1, 34.7), (4.7, 1.7, 33.1)], -0.32, 0.5),
        ([(2.6, 0.6, 37.7), (3.3, 0.9, 36.2), (4.0, 0.9, 34.6), (4.9, 0.8, 33.2)], 0.24, 0.46),
        ([(4.9, 1.2, 33.0), (4.4, 2.8, 33.3), (3.1, 4.3, 33.5), (1.6, 5.0, 33.9)], -0.2, 0.36),
        ([(1.0, 5.1, 34.9), (1.9, 5.0, 33.7), (3.2, 4.3, 32.8), (4.3, 2.7, 32.4)], 0.2, 0.36),
        # gathers that rise from the lower edge
        ([(3.7, 0.3, 29.8), (4.3, 0.4, 30.9), (4.75, 0.3, 32.4)], 0.34, 0.3),
        ([(4.3, 1.7, 29.0), (4.85, 1.8, 31.0), (4.8, 1.8, 33.0)], 0.44, 0.34),
        ([(4.1, 3.4, 28.8), (4.5, 3.5, 31.1), (4.3, 3.2, 32.6)], 0.44, 0.34),
        ([(2.7, 4.9, 28.8), (2.9, 5.1, 31.0), (2.5, 4.9, 32.4)], 0.42, 0.34),
        ([(1.0, 5.5, 28.8), (1.1, 5.7, 31.0), (1.3, 5.4, 32.2)], 0.32, 0.32),
        ([(4.3, -0.4, 31.4), (4.95, 1.0, 31.5), (4.9, 2.6, 31.4), (3.9, 4.2, 31.5)], -0.18, 0.3),
    ])
# the opening and the lower edge, seen from the side (y, z)
MOUTH = curve([(0, -6.05, 36.9), (0, -5.3, 36.72), (0, -4.1, 36.35), (0, -3.0, 35.72), (0, -2.05, 34.75), (0, -1.4, 33.65), (0, -1.0, 32.55), (0, -0.62, 31.6), (0, -0.28, 30.7), (0, -0.05, 29.95)], 6)[:, 1:]
MOUTH[:, 0] += 0.07 * np.sin(2.4 * MOUTH[:, 1] + 0.8) * np.clip((37 - MOUTH[:, 1]) / 1.5, 0, 1)  # cloth never hangs in a true line
HEM = curve([(0, -0.05, 29.95), (0, 0.9, 29.75), (0, 2.2, 29.45), (0, 3.8, 29.25), (0, 8, 29.1)], 6)[:, 1:]
HEM[:, 1] += 0.11 * np.sin(2.9 * HEM[:, 0] + 0.6) * np.clip((HEM[:, 0] - 0.1) / 0.8, 0, 1)


def mouth(back=0.0):
    """The part of the hood behind the opening, moved back by some distance, and above the lower edge."""
    pts = [tuple(q) for q in MOUTH] + [tuple(q) for q in HEM[1:]] + [(8, 42), (-8, 42)]
    f = flank().poly(pts)
    return f if not back else f & Field(lambda x, y, z: f.fn(x, y - back, z))


def dyed(q):
    """The garment's cloth in the hood's green: a multiplier of its colour, a little uneven, paler where it is worn."""
    from suit import noise

    n = cp.asnumpy(noise(*(cp.asarray(q[:, k], "f4") * 0.55 for k in range(3)), 5))
    return np.array((1.12, 1.62, 1.28)) * (1 + 0.1 * n)[:, None]


def helmet_hood(side):
    p = Part("helmet_hood", (-6.2, -7.0, 29.2), (6.2, 7.0, 40.7), 0.037, ["run", (0, 1, 29.9), (0, 0, 1), 0.0, 3.6, {"spine4": 0.75, "neck": 0.25}, {"head": 1}], density=1.1)
    out = HOOD.field()
    zone = mouth()
    k = [(0.0, *MOUTH[0])] + [(0.9 + 0.12 * i, *q) for i, q in enumerate(MOUTH[1:])]
    # where the surface meets the opening: walk out sideways from the middle at each point of the edge
    rim = []
    for y, z in MOUTH:
        x = np.linspace(0, 6.2, 480)
        d = cp.asnumpy(out(cp.asarray(x, "f4"), cp.full(480, y, "f4"), cp.full(480, z, "f4")))
        i = np.nonzero(d > 0)[0]
        rim.append((x[i[0]] if len(i) else 6.0, y, z))
    rim = np.array(rim)
    rim[0, 0] = 0
    lower = []
    for a in np.radians([74, 92, 118, 142, 162, 180]):
        k = np.linspace(2, 7, 500)
        q = np.stack([k * np.sin(a), 1.5 - k * np.cos(a), np.zeros(500)], 1)
        q[:, 2] = np.interp(q[:, 1], HEM[:, 0], HEM[:, 1])
        d = cp.asnumpy(out(*(cp.asarray(q[:, i], "f4") for i in range(3))))
        lower.append(q[np.nonzero(d > 0)[0][0]])
    lower = np.array(lower)
    edge = curve(np.vstack([rim[::3], lower]), 4)
    inner = edge + (HOOD.c - edge) / np.linalg.norm(HOOD.c - edge, axis=1, keepdims=True) * 0.12
    roll = polyseg(inner, 0.135).sym()
    l = p.layer(((out & ~HOOD.field(-0.26)) & zone) | roll, "suit", 0.05)
    l.stain = dyed
    # the hem along the opening: a doubled strip with two rows of stitches and brass rivets
    y0 = lambda back: Field(lambda x, y, z: flank().poly([tuple(q) for q in MOUTH] + [(8, 29.0), (8, 42), (-8, 42)]).fn(x, y - back, z))
    l.press(~y0(1.0) & Field(lambda x, y, z: 1.95 - cp.abs(x)), -0.07, 0.07, detail=False)
    for b in (0.2, 0.86):
        l.press(y0(b).ring(0.02) & Field(lambda x, y, z: cp.abs((z + 0.4 * y) % 0.3 - 0.15) - 0.1), 0.05, 0.03)
    # the panel seam over the ear, two rows of stitches beside it
    ear = HOOD.cling(curve([(2.6, -2.7, 36.1), (3.1, -0.75, 36.6), (3.0, 0.6, 37.25), (2.8, 2.0, 38.0), (2.0, 4.2, 38.4), (1.0, 4.9, 38.45)], 8))
    l.seam(polyseg(ear, 0.035).sym(), 0.09)
    l.press(polyseg(ear + (0, 0, 0.17), 0.02).sym(), 0.04, 0.04)
    nape = HOOD.cling(curve([(1.0, 4.9, 34.5), (2.6, 4.4, 34.9), (3.9, 2.6, 34.4), (4.8, 0.95, 33.6)], 8))
    l.press(polyseg(nape, 0.03).sym(), 0.06, 0.05)
    for q in ((2.4, -3.0, 36.05), (3.0, -1.95, 35.2), (3.4, -1.4, 34.55), (4.0, -0.92, 33.7), (4.55, -0.42, 32.4)):
        for m in (1, -1):
            rivet(p, HOOD, np.array(q) * (m, 1, 1), 0.105, 0.1)
    # the middle: two riveted strips from the brow that close up into one band over the crown and down the nape
    path = HOOD.cling(curve([(1.62, -4.3, 37.0), (1.62, -2.6, 37.7), (1.6, -1.0, 38.8), (1.45, 0.4, 39.5), (1.1, 1.8, 39.95), (0.82, 3.2, 39.7), (0.72, 4.3, 39.1), (0.7, 4.9, 37.8), (0.7, 5.2, 36.0), (0.7, 5.15, 34.2), (0.7, 5.3, 32.8), (0.7, 4.8, 32.0)], 6))
    skin = lambda a, b: HOOD.field(a) & ~HOOD.field(b)
    lane = rear().poly([(-1, 41)] + [(x, z) for x, z in ((1.62, 41), (1.62, 41))] + [(1, 30), (-1, 30)])
    inside_ = Field(lambda x, y, z: cp.abs(x) - (0.72 + 0.9 * cp.clip((2.6 - y) / 3.2, 0, 1)))
    m = p.layer(skin(0.055, -0.2) & y0(0.05) & zone.grow(0.05) & inside_ & Field(lambda x, y, z: y - 3.0), "nylon", 0.03)
    m.seam(Field(lambda x, y, z: cp.abs(x) - 0.03) & Field(lambda x, y, z: y - 1.5), 0.07)
    m.press(Field(lambda x, y, z: cp.abs(cp.abs(x) - 0.17) - 0.018) & Field(lambda x, y, z: y - 1.5), 0.04, 0.04)
    m = p.layer(skin(0.05, -0.2) & y0(0.05) & zone.grow(0.05) & Field(lambda x, y, z: cp.abs(x) - 0.6) & Field(lambda x, y, z: 2.4 - y), "rubber", 0.03)
    strip = p.layer(skin(0.13, -0.2) & y0(0.02) & zone.grow(0.12) & Field(lambda x, y, z: cp.abs(cp.abs(x) - (0.74 + 0.9 * cp.clip((2.8 - y) / 3.4, 0, 1))) - 0.31), "coat3", 0.035)
    strip.press(Field(lambda x, y, z: cp.abs(cp.abs(cp.abs(x) - (0.74 + 0.9 * cp.clip((2.8 - y) / 3.4, 0, 1))) - 0.23) - 0.016), 0.04, 0.04)
    for q in ((1.64, -4.3, 37.2), (1.64, -3.5, 37.65), (1.62, -1.75, 38.4), (1.6, -0.9, 38.9), (1.6, -0.35, 39.2), (0.74, 4.1, 39.2), (0.74, 4.65, 38.4), (0.74, 5.2, 35.9), (0.74, 5.5, 31.1), (0.74, 5.5, 30.45)):
        for s in (1, -1):
            rivet(p, HOOD, np.array(q) * (s, 1, 1), 0.105, 0.13)
    return p


def rivet(p, form, q, r=0.1, lift=0.02, mat="steel"):
    """A domed rivet on a cloth form."""
    a = form.cling([q], lift)[0]
    p.layer(ball(a, r) if r < 0.09 else ball(a - (a - form.c) / np.linalg.norm(a - form.c) * 0.04, r), mat, 0.0)


# ---------------------------------------------------------------- the mask
def helmet_mask(side):
    """Matt black face in flat facets, a light insert on the brow, tan rails along the jaw, one big lens, three lamps."""
    p = Part("helmet_mask", (-4.2, -5.6, 29.9), (4.2, 1.4, 38), 0.028, {"head": 1}, density=1.7)
    c = S({
        "v0": (0, -3.5, 36.3), "v1": (1.35, -3.3, 36.3), "vb": (0, -3.78, 35.35), "k": (1.0, -3.68, 34.6), "q": (0.92, -3.52, 33.0),
        "t1": (2.42, -2.55, 35.75), "t2": (2.5, -2.3, 34.2), "ch": (2.05, -2.5, 33.2), "j1": (1.35, -2.8, 32.2), "c1": (0.6, -3.05, 31.05), "c0": (0, -3.12, 31.0),
        "u1": (2.95, -1.0, 35.9), "u2": (3.0, -0.8, 34.0), "u3": (2.6, -1.0, 33.0), "u4": (1.85, -2.0, 31.95), "u5": (0.9, -2.5, 31.0)},
        ["v0 v1 vb", "vb v1 t1 k", "vb k q c1 c0", "k t1 t2 ch q", "q ch j1 c1", "t1 u1 u2 t2", "t2 u2 u3 ch", "ch u3 u4 j1", "j1 u4 u5 c1"], 0.5, inside=(0, 0.6, 34))
    l = plate(p, c, "coat3", (0.12, 0.08), ("vb v1", "vb k t1", "ch q", "t1 t2 ch j1 c1"), sym=True, bevel=0.035, seam=0.028, depth=0.1)
    l.seam(front(0).line([(0, 35.3), (0, 31.0)], 0.022), 0.08)
    l.press(polyseg([c.cage.mix("k", 0.86, "t2", 0.14), c.cage.mix("q", 0.8, "ch", 0.2)], 0.02).sym(), 0.05)
    # brow: a light insert that runs up under the hood
    b = S({"a0": (0, -2.7, 37.3), "a1": (1.7, -2.5, 37.2), "b1": (1.32, -3.4, 36.25), "b0": (0, -3.9, 35.42), "m": (0, -3.62, 36.25)}, ["a0 a1 b1 m", "m b1 b0"], 0.4, inside=(0, 0.6, 34))
    l = plate(p, b, "coat2", (0.09, 0.07), sym=True, bevel=0.03)
    l.seam(front(0).line([(0, 38), (0, 35.3)], 0.02), 0.06)
    # chin cap with a filter slot
    g = Frame((0, -2.95, 30.75), (0, -1, -0.25))  # its back stays clear of the neck, or the bake takes the neck behind it for hidden
    l = p.layer(slab(g, [(-0.78, 0.3), (-0.55, 0.46), (0.55, 0.46), (0.78, 0.3), (0.6, -0.36), (-0.6, -0.36)], -0.1, 0.32), "rubber", 0.07)
    for k in (-0.1, 0.1):
        l.press(plane(g, 1).rect((0, k), 0.42, 0.035, 0.03), 0.12, 0.05, paint="void")
    # tan rails from the ear to the chin
    c = S({"a": (2.42, -2.0, 33.55), "b": (2.8, -1.35, 33.2), "c": (1.5, -2.62, 32.35), "d": (1.92, -1.85, 31.95), "e": (0.62, -3.1, 31.12), "f": (1.0, -2.45, 30.62)}, ["a b d c", "c d f e"], 0.42, grow=0.09, inside=(0, 0.6, 33))
    l = plate(p, c, "coat", (0.1, 0.08), ("c d",), sym=True, bevel=0.035)
    pins(l, [(1.95, -9, 32.6)], w=0.1, h=0.05, turn=45)
    # ear guards: a tan crescent round a dark disc
    for m in (1, -1):
        g = Frame((2.98 * m, -0.78, 33.85), (0.86 * m, -0.6, 0.0))
        k = 1 if g.v[1] < 0 else -1  # k points ahead
        arc = [(0.05, 1.15), (0.5, 0.95), (0.78, 0.42), (0.78, -0.4), (0.5, -0.95), (0.0, -1.2), (-0.12, -0.85), (0.26, -0.55), (0.36, 0.0), (0.26, 0.5), (-0.1, 0.78)]
        d = p.layer(drum(g, 0.72, -0.7, 0.1), "rubber", 0.05)
        d.press(plane(g, 1).disc((0, 0), 0.42).ring(0.04), 0.1)
        l = p.layer(slab(g, [(k * u, v) for u, v in arc], -0.5, 0.26, 0.04), "coat", 0.05)
        l.press(plane(g, 1).disc((k * 0.36, -0.72), 0.09), 0.12, 0.04, paint="void")
        l.press(plane(g, 1).line([(k * 0.57, 0.5), (k * 0.6, -0.35)], 0.022), 0.06)
    # the lens over the right eye
    g = Frame((-1.66, -3.3, 34.9), (-0.2, -1, 0.02))
    l = p.layer(drum(g, 1.42, -0.9, 0.12, sides=8, turn=22.5), "coat3", 0.05)
    l.press(~drum(g, 1.26, -2, 2, sides=8, turn=22.5), 0.08, 0.1, detail=False)
    for a in (-62, -31, 0, 31, 62, 118, 180, 242):
        t = np.radians(a)
        p.layer(drum(Frame(g.point(np.cos(t) * -1.2, np.sin(t) * 1.2, 0.1), g.w, g.u), 0.115, -0.2, 0.14, sides=6), "steel", 0.02)
    l = p.layer(drum(g, 1.12, -0.6, 0.62, taper=0.05), "rubber", 0.05)
    for k in (0.22, 0.4):
        l.press(Field(lambda *q, k=k: cp.abs(g.local(*q)[2] - k) - 0.03), 0.07, 0.05, detail=False)
    l = p.layer(drum(g, 1.03, 0.3, 0.86, taper=0.08) - drum(g, 0.765, 0.5, 2), "steel", 0.035)
    l.press(plane(g, 1.4).disc((0, 0), 0.92).ring(0.016), 0.05)
    p.layer(drum(g, 0.84, 0.2, 0.62), "void", 0.02)
    # a deep green orb: dark towards its rim, a dark ring round a small dim pupil, and one soft highlight of its own
    l = p.layer(ball(g.point(0, 0, -0.06), 0.985) & drum(g, 0.79, 0.3, 2), "visor", 0.0)
    l.paint(plane(g, 2).disc((0, 0), 0.34), "void")
    l.paint(plane(g, 2).disc((0, 0), 0.17), "glow")
    l.paint(plane(g, 2).disc((0, 0), 0.72).ring(0.03), "void")
    # a bridge from the lens housing up to the brow
    p.layer(capsule((-1.7, -3.55, 36.0), (-1.7, -2.6, 36.9), 0.2), "rubber", 0.0)
    # three lamps on the other cheek, each in its own socket
    for x, z, r in ((1.42, 33.78, 0.27), (1.12, 33.06, 0.25), (1.78, 34.42, 0.17)):
        g = Frame((x, -3.36 + 0.14 * (x - 1.1) - (0.1 if r < 0.2 else 0), z), (0.42, -1, 0))
        l = p.layer(drum(g, r + 0.13, -0.5, 0.13, taper=0.05), "rubber", 0.03)
        p.layer(ball(g.point(0, 0, -0.02), r) & drum(g, r - 0.02, -0.2, 1), "glow", 0.0)
    return p


# ---------------------------------------------------------------- neck and collar
def collar_neck(side):
    """The ribbed gaiter round the neck with its zip; it goes from the shoulders up into the hood."""
    p = Part("collar_neck", (-4.2, -3.2, 26.6), (4.2, 5.2, 33.2), 0.035, ["run", (0, 0, 28.4), (0, 0, 1), 0.0, 3.2, {"spine4": 1}, {"neck": 0.4, "head": 0.6}])
    at = lambda z, v: cp.interp(z.ravel(), cp.asarray([26.0, 27.4, 28.6, 29.4, 30.2, 33.5]), cp.asarray(v)).reshape(z.shape)

    def fn(x, y, z):
        # the front lies before the garment's own neck (y -2.45): the bake takes that for cover and would drop what is behind it
        x, y, z = cp.broadcast_arrays(x, y, z)
        w = at(z, [3.7, 3.4, 2.75, 2.55, 2.5, 2.4])
        c = 1.35 - 0.12 * (z - 27)
        k = (z - 0.055 * x * x + 0.1 * (y - 1) - 27.2) / 0.56  # the gathers are real
        g = (0.15 * cp.abs(cp.sin(np.pi * k)) ** 0.7 - 0.02) * cp.clip((z - 28.0) / 1.0, 0.25, 1)
        ahead = y < c
        deep = cp.where(ahead, c - at(z, [-2.75, -2.6, -2.5, -2.58, -2.6, -2.55]), 1.14 * w)
        m = cp.where(ahead, 2.35, 2.0)
        n = (cp.abs(x / w) ** m + cp.abs((y - c) / deep) ** m) ** (1 / m) + 1e-6
        r = cp.sqrt(x * x + (y - c) ** 2)
        return cp.where(n > 0.3, r * (1 - 1 / n), -1.5) - g

    l = p.layer(Field(fn, (-3.9, -3.1, 26.8), (3.9, 5, 32.9)) & Field(lambda x, y, z: cp.abs(z - 29.8) - 3.0), "rubber", 0.1)
    sag = lambda x, y, z: z - 0.055 * x * x + 0.1 * (y - 1)
    for k, z in enumerate(np.arange(27.2, 32.8, 0.56)):
        l.press(Field(lambda *q, z=z, k=k: cp.abs(sag(*q) - z - 0.07 * cp.sin(1.7 * q[0] + 2 * k)) - 0.05), 0.17, 0.24)
    z0 = p.layer(Field(fn, (-3.9, -3.1, 26.8), (3.9, 5, 32.9)).grow(0.07) & front(0).rect((0, 28.6), 0.24, 1.75, 0.1), "suit", 0.03)
    for z in np.arange(27.0, 30.2, 0.17):
        z0.press(front(0).rect((0, z), 0.1, 0.05, 0.03), -0.07, 0.03, paint="steel")
    p.layer(box(Frame((0, -2.78, 29.95), (0, -1, 0.05)), 0.15, 0.24, 0.12, 0.05), "steel", 0.02)
    return p


def collar(side):
    """Stand-up collar of the field jacket: olive behind, charcoal at the sides, a stiff tan-edged guard on either side of the throat."""
    p = Part("collar", (-5.2, -4, 27.2), (5.2, 6.2, 32.6), 0.034, {"spine4": 1})
    top_ = [(2.35, -0.6, 30.5), (2.7, 0.75, 31.1), (2.85, 2.0, 31.75), (1.95, 3.45, 31.9), (0, 4.1, 31.95)]
    mid_ = [(2.85, -1.0, 29.9), (3.45, 0.6, 30.4), (3.3, 2.3, 30.6), (2.3, 3.95, 30.75), (0, 4.6, 30.8)]
    low_ = [(3.3, -1.5, 28.4), (4.0, 0.6, 28.7), (3.85, 2.7, 28.8), (2.7, 4.45, 28.7), (0, 5.05, 28.6)]
    v = {f"{i},{j}": q for i, r in enumerate((top_, mid_, low_)) for j, q in enumerate(r)}
    c = sheet(v, [(f"{i},{j}", f"{i},{j + 1}", f"{i + 1},{j + 1}", f"{i + 1},{j}") for i in (0, 1) for j in range(4)], 0.5)
    k = c.cage
    at = lambda i, j, t: np.array(k.at[f"{i},{j}"]) * (1 - t) + np.array(k.at[f"{i + 1},{j}"]) * t
    roll = curve([at(0, j, 0.08) + (0, 0, -0.05) for j in range(5)], 6)
    f = c | polyseg(roll - (HOOD.c - roll) * (0, 0, 0), 0.3).sym()
    f.cage = k
    l = p.layer(f, "nylon", 0.1)
    for t in (0.42, 0.95):
        l.press(polyseg(curve([at(0, j, t) for j in range(5)], 6), 0.03).sym(), 0.07, 0.07)
    for q in ([(1.9, 6, 32.4), (2.1, 6, 30.7), (2.3, 6, 28)],):
        l.paint(rear(1.5).poly([(x, z) for x, _, z in q] + [(9, 28), (9, 32.4)]).sym() | Field(lambda x, y, z: y - 1.5), "suit")
        l.press(rear(1.5).line([(x, z) for x, _, z in q], 0.03).sym(), 0.08, 0.05)
    l.press(rear(1.5).line([(0, 32.5), (0, 28)], 0.025), 0.06, 0.05)
    # piping of the yoke: from the shoulders down to the strap on the spine
    q = B.drape
    yoke = curve([(4.1, 2.2, 29.35), (3.2, 3.75, 29.2), (2.0, 4.6, 28.95), (0.9, 5.0, 28.75), (0, 5.12, 28.7)], 6)
    p.layer(polyseg(yoke, 0.24).sym(), "nylon", 0.05)
    # guards
    c = S({"a": (3.7, -1.1, 31.45), "b": (2.15, -2.3, 30.5), "c": (1.62, -2.85, 29.4), "d": (2.25, -3.15, 28.1), "e": (3.1, -2.75, 28.45), "h": (4.45, -0.75, 29.95), "g": (4.65, 0.35, 30.95),
           "m1": (3.2, -1.85, 30.35), "m2": (2.65, -2.5, 29.3)}, ["a b m1 g", "b c m2 m1", "c d e m2", "m1 m2 e h g"], 0.5, inside=(0, 1.5, 29.5))
    l = plate(p, c, "nylon", (0.13, 0.1), ("m1 m2 e",), sym=True, pad=B, inset=0.2, padding="suit", reach=1.6)
    p.layers[-2].cut(Field(lambda x, y, z: 29.1 - z))
    l.paint((c.cage.line("a b c d", 0.34) | c.cage.panel("c d e m2", 0.0, 0.8)[0]).sym(), "coat")
    l.press(c.cage.line("a b c d", 0.34).ring(0.025).sym(), 0.07, 0.04)
    step(l, c, "m1 m2 e h g", 0.1, 0.32, 0.8, sym=True, paint="suit")
    for q in (("b", 0.72, "m1", 0.28), ("d", 0.5, "e", 0.3, "m2", 0.2), ("c", 0.55, "m2", 0.45)):
        a = c.cage.mix(*q)
        for m in (1, -1):
            fr = l.on(a * (m, 1, 1), (-0.3 * m, 1, 0))
            l.press(plane(fr, 0.4).disc((0, 0), 0.1), 0.12, 0.04, paint="void")
    return p


# ---------------------------------------------------------------- chest and back
def chest(side):
    """One tan breastplate: a light upper facet over a darker lower one, wings to the sides, a notch at the collar."""
    p = Part("chest", (-5.9, -6.6, 20.8), (5.9, -0.6, 27.2), 0.036, {"spine4": 1})
    c = S(broad(1.12, {
        "t0": (0, -3.95, 25.55), "t1": (1.15, -3.92, 25.55), "t2": (2.0, -3.6, 26.22), "t3": (2.88, -3.4, 26.22), "t4": (3.38, -3.55, 25.45), "s1": (4.2, -4.0, 23.85), "s2": (3.4, -4.75, 23.2),
        "s3": (3.2, -4.85, 22.1), "s4": (2.55, -5.05, 21.75), "b1": (1.52, -5.6, 22.68), "b0": (0, -5.72, 22.68), "n0": (0, -5.55, 23.85), "n1": (2.12, -5.32, 23.9), "r": (2.92, -4.3, 25.0)}),
        ["t0 t1 t2 r n1 n0", "t2 t3 t4 r", "n0 n1 b1 b0", "n1 s2 s3 s4 b1", "r t4 s1 s2 n1"], 0.6)
    l = plate(p, c, "coat", (0.2, 0.15), ("n0 n1 b1", "n1 r"), sym=True, pad=B, inset=0.3)
    step(l, c, "n1 s2 s3 s4 b1", 0.08, 0.02, 0.9, sym=True)
    l.seam(front(0).line([(0, 25.6), (0, 24.85)], 0.022), 0.1)
    l.seam(front(0).line([(0, 23.9), (0, 23.3)], 0.022), 0.1)
    l.press(front(0).rect((0, 24.4), 0.2, 0.46, 0.08).ring(0.03), 0.1)
    l.press(front(0).poly([(-0.28, 23.12), (0.28, 23.12), (0.2, 22.8), (-0.2, 22.8)], 0.03), 0.2, 0.06, paint="void")
    for m in (1, -1):
        f = l.on((4.16 * m, -9, 24.5), (0, 1, 0))
        recess(l, f, 0.13, 0.36, 0.2, turn=-22 * m)
    bolts(p, l, [(2.78, -9, 25.72), (2.98, -9, 22.3)], 0.2)
    pins(l, [(0.95, -9, 25.3), (1.4, -9, 23.72), (3.7, -9, 23.62)], w=0.1, h=0.06, turn=30)
    l.paint(front(0).text("R-04", (1.95, 24.75), 0.42, flip=True), "coat3")
    # side clips between breast and belly plate
    c = S(broad(1.12, {"a": (3.9, -4.6, 23.0), "b": (4.35, -4.3, 23.05), "c": (4.95, -3.85, 22.35), "d": (3.55, -4.85, 20.75), "e": (2.75, -5.25, 21.45), "f": (3.6, -4.95, 22.0)}), ["a b c d f", "f d e"], 0.42)
    l = plate(p, c, "coat3", (0.1, 0.08), sym=True, pad=B, inset=0.2)
    pins(l, [(3.85, -9, 21.3)], w=0.09, h=0.07)
    l.press(front(0).line([(5.05, 22.85), (4.4, 22.2)], 0.03).sym(), 0.08)
    return p


def abdomen_plate(side):
    """The small belly plate: a raised hexagon in a notched frame, tucked under the breastplate."""
    p = Part("abdomen_plate", (-3.7, -6.4, 18.2), (3.7, -2, 23), 0.034, {"spine4": 0.6, "spine3": 0.4})
    c = S(broad(1.12, {
        "t0": (0, -4.95, 22.35), "t1": (1.35, -4.9, 22.35), "u": (2.35, -4.75, 21.25), "v": (2.08, -4.95, 20.72), "w": (2.5, -4.75, 20.1), "x": (2.42, -4.75, 19.25), "y": (2.05, -4.8, 18.7), "z": (1.22, -5.05, 19.45), "z0": (0, -5.1, 19.5),
        "h0": (0, -5.32, 21.0), "h1": (1.0, -5.3, 21.0), "h2": (1.55, -5.12, 20.45)}),
        ["t0 t1 h1 h0", "t1 u v h2 h1", "h0 h1 h2 z z0", "h2 v w x y z"], 0.5)
    l = plate(p, c, "coat", (0.16, 0.12), ("t1 h1", "h2 v"), sym=True, pad=B, inset=0.25)
    step(l, c, "h0 h1 h2 z z0", -0.12, 0.05, 0.8, sym=True, wall=0.1, detail=False)
    l.seam(front(0).line([(0, 22.4), (0, 21.0)], 0.02), 0.07)
    bolts(p, l, [(1.95, -9, 21.5), (2.22, -9, 19.5)], 0.17)
    pins(l, [(1.05, -9, 22.0), (1.15, -9, 19.75)], w=0.08, h=0.06)
    return p


def abdomen_placket(side):
    """The flap over the garment's zip, from the collar down behind the belt buckle; two rows of stitches."""
    p = Part("abdomen_placket", (-0.7, -6.4, 12.6), (0.7, -1.6, 27.4), 0.032)
    z = np.linspace(26.9, 13.0, 40)
    y = np.array([B.drape(0, k, np.interp(k, (14, 16, 18.5, 20, 26.9), (0.5, 0.56, 0.56, 0.4, 0.34)), soft=0.8)[1] for k in z])
    y = np.convolve(np.pad(y, 3, mode="reflect", reflect_type="odd"), np.ones(7) / 7, "valid")
    q = np.c_[0 * z, y, z]
    webbing(p, q, (1, 0, 0), 0.62, 0.2, "suit", stitch=0.12)
    d = np.gradient(q, axis=0)
    n = np.cross((1, 0, 0), d)
    n *= -np.sign(n[:, 1:2])
    p.weights = ["suit"] + leg_chain(p, q, n / np.linalg.norm(n, axis=1, keepdims=True), 1.3)
    return p


def back(side):
    """Back plate: broad at the shoulders, waisted, a carrying handle in a well and a vent at the foot."""
    p = Part("back", (-4.4, 2.4, 21), (4.4, 7.4, 28.6), 0.036, {"spine4": 1})
    A = (0, -1, 0)
    c = S({
        "t0": (0, 5.35, 27.95), "t1": (1.9, 5.25, 27.95), "t2": (2.38, 5.4, 27.0), "t3": (1.72, 6.0, 26.1), "u0": (0, 6.25, 26.1), "v0": (0, 6.6, 24.55), "v1": (1.64, 6.4, 24.55),
        "w1": (1.58, 6.35, 23.5), "w2": (2.05, 5.95, 22.9), "w3": (1.72, 5.75, 21.85), "w0": (0, 6.0, 21.85), "x0": (0, 6.55, 23.4)},
        ["t0 t1 t2 t3 u0", "u0 t3 v1 v0", "v0 v1 w1 x0", "x0 w1 w2 w3 w0"], 0.6)
    l = plate(p, c, "mark", (0.2, 0.15), ("u0 t3", "v0 v1"), sym=True, pad=B, inset=0.3)
    step(l, c, "x0 w1 w2 w3 w0", 0.08, 0.02, 0.9, sym=True)
    well = [(-1.05, 28.2), (-0.72, 27.15), (0.72, 27.15), (1.05, 28.2)]
    l.press(rear(3).poly(well), 0.12, 0.06, detail=False)
    l.press(rear(3).rect((0, 27.45), 0.62, 0.1, 0.06), 0.24, 0.05, paint="void")
    l.seam(rear(3).line([(1.0, 27.2), (1.62, 26.2)], 0.022).sym(), 0.09)
    l.press(rear(3).poly([(-0.26, 24.6), (0, 24.9), (0.26, 24.6)]), -0.08, 0.05)
    l.press(rear(3).rect((0, 22.42), 0.5, 0.08, 0.05), 0.24, 0.05, paint="void")
    l.seam(rear(3).line([(0, 23.4), (0, 22.7)], 0.02), 0.07)
    bolts(p, l, [(1.75, 14, 27.35), (1.5, 14, 22.35)], 0.23, along=A)
    pins(l, [(1.35, 12, 25.9), (1.3, 12, 24.35), (0.5, 12, 24.75)], A, w=0.09, h=0.06)
    # olive pads, riveted, where the shoulder straps come down
    c = S({"a": (2.0, 5.65, 25.95), "b": (3.45, 5.55, 26.1), "c": (3.7, 5.6, 24.4), "d": (2.55, 5.75, 23.6), "e": (1.85, 5.85, 24.0)}, ["a b c d e"], 0.42)
    l = plate(p, c, "nylon", (0.1, 0.09), sym=True, pad=B, inset=0.15)
    l.press(c.cage.rim(0.24).ring(0.02).sym(), 0.05, 0.04)
    bolts(p, l, [(2.3, 14, 25.65), (3.2, 14, 25.75), (3.35, 14, 24.6), (2.35, 14, 24.0)], 0.1, along=A, mat="steel")
    # strap from the collar down to the plate
    q = np.array([B.drape(0, z, g, back=True) for z, g in ((28.75, 1.35), (28.2, 1.35), (27.6, 1.0))])
    webbing(p, q, (1, 0, 0), 1.2, 0.34, "nylon")
    return p


# ---------------------------------------------------------------- webbing
def release(p, g, w, h, mat="metal"):
    """A side-release buckle: w is half its breadth across the strap, h half its length along it (the frame's up)."""
    c = 0.14
    l = p.layer(slab(g, [(-w, -h + c), (-w + c, -h), (w - c, -h), (w, -h + c), (w, h - c), (w - c, h), (-w + c, h), (-w, h - c)], -0.28, 0.26), mat, 0.045)
    q = plane(g, 1.2)
    for s in (1, -1):
        l.press(q.rect((0, s * h * 0.68), w * 0.76, h * 0.12, 0.05), 0.24, 0.05, paint="void")
    l.press(q.rect((0, 0), w * 0.8, h * 0.42, 0.08), -0.09, 0.08)
    l.press(q.rect((0, 0), w * 0.6, h * 0.26, 0.05).ring(0.025), 0.05)
    for s in (1, -1):
        l.press(q.rect((s * w * 0.99, 0), 0.07, h * 0.3, 0.05), 0.12, 0.06)
    return l


def slide(p, g, w, h, mat="metal"):
    """A three-bar slide: a bright rim, the strap sunk in the middle over one bar."""
    l = p.layer(box(g, w, h, 0.17, 0.09), mat, 0.035)
    q = plane(g, 1.0)
    for s in (1, -1):
        l.press(q.rect((0, s * h * 0.5), w * 0.8, h * 0.27, 0.06), 0.2, 0.05, paint="rubber")
    p.layer(box(Frame(g.point(0, 0, 0.1), g.w, g.u), w * 0.86, 0.09, 0.1, 0.05), "steel", 0.02)
    return l


def pairs(frs):
    for g in frs:
        yield g
        yield mirrored(g)


def along_strap(q, out, at):
    """Frames at shares of a strap's length: w out of the body, u along the strap."""
    q, out = np.array(q, float), np.array(out, float)
    run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1))]
    run /= run[-1]
    pick = lambda a, t: np.array([np.interp(t, run, a[:, i]) for i in range(3)])
    d = np.gradient(q, axis=0)
    return [Frame(pick(q, t), pick(out, t), pick(d, t)) for t in at]


OVER = curve([(3.85, -3.4, 26.2), (3.65, -3.12, 27.2), (3.8, -2.4, 28.4), (4.2, -1.2, 29.25), (4.42, 0.4, 29.65), (4.35, 2.2, 29.5), (4.05, 3.9, 28.6), (3.6, 5.05, 27.5), (3.2, 5.6, 26.5), (3.05, 5.85, 25.7)], 5)


def harness(side):
    """Shoulder straps on olive pads, tied across the breastbone; the straps end at the clips beside the breastplate."""
    p = Part("harness", (-6.4, -6, 24.2), (6.4, 7.5, 31), 0.036, {"spine4": 1})
    across = np.array((0.88, 0, -0.47))
    d = np.gradient(OVER, axis=0)
    out = np.cross(d, across)
    out /= np.linalg.norm(out, axis=1, keepdims=True)
    out *= np.sign(out[len(out) // 2, 2])
    s = np.cross(d, out)
    s *= np.sign(s[:, :1])
    n = len(OVER)
    i0, i1 = 6, n - 9
    pad = webbing(p, (OVER - out * 0.3)[i0:i1], s[i0:i1], 2.35, 0.6, "nylon", sym=True, stitch=0.17)
    l = webbing(p, OVER, s, 1.45, 0.3, "rubber", sym=True)
    # a second, doubled run of webbing over the top of the shoulder
    webbing(p, (OVER + out * 0.13)[17:29], s[17:29], 1.42, 0.24, "rubber", sym=True)
    fr = along_strap(OVER, out, (0.105, 0.225, 0.72, 0.835))
    for g in pairs((fr[0],)):
        slide(p, Frame(g.point(0, 0, 0.12), g.w, g.u), 0.9, 0.52)
    for g in pairs((fr[1],)):
        release(p, Frame(g.point(0, 0, 0.2), g.w, g.u), 0.92, 0.62)
    for g in pairs((fr[2],)):
        slide(p, Frame(g.point(0, 0, 0.14), g.w, g.u), 0.92, 0.42)
    for g in pairs((fr[3],)):
        wire(p, Frame(g.point(0, 0, 0.18), g.w, g.u), 0.94, 0.62, 0.1, mat="steel")
    # sternum strap with the big buckle in the middle
    x = np.linspace(-3.7, 3.7, 25)
    q = np.array([(a, -2.98 - 0.32 * (1 - (a / 3.7) ** 2), 26.92 - 0.02 * abs(a)) for a in x])
    webbing(p, q, (0, 0, 1), 0.92, 0.3, "rubber")
    release(p, Frame((0, -3.42, 26.92), (0, -1, 0), (1, 0, 0)), 0.6, 0.86)
    for g in pairs((Frame((2.02, -3.32, 26.9), (0.1, -1, 0), (1, 0, 0)),)):
        k = release(p, g, 0.52, 0.55, "metal")
    # clips below the shoulder straps
    for m in (1, -1):
        g = Frame((4.35 * m, -3.5, 25.5), (0.36 * m, -1, 0), (0.6 * m, 0, -1))
        release(p, g, 0.72, 0.6)
    return p


def straps(side):
    """The band under the breastplate all round, and on each side the strap that runs under the arm to the back pads.

    Straps are carried link by link by the cloth beneath them.
    """
    p = Part("straps", (-8.8, -6.9, 17.6), (8.8, 7.5, 25.6), 0.036)
    p.weights = hold = ["suit"]
    T = F.torso

    def run(ts, an, gap, width, mat, close, sym, thick=0.28):
        q = np.array([T.on(t, x, g, 0.9) for t, x, g in zip(ts, an, np.broadcast_to(gap, np.shape(an)))])
        d = np.gradient(q, axis=0)
        if close:
            d[0] = d[-1] = q[1] - q[-2]
        o = q - np.array([T.axis(t) for t in ts])
        s = np.cross(o, d)
        s /= np.linalg.norm(s, axis=1, keepdims=True)
        n = np.cross(d, s)
        n /= np.linalg.norm(n, axis=1, keepdims=True)
        n *= np.sign((n * o).sum(1))[:, None]
        webbing(p, q, s, width, thick, mat, sym=sym)
        for g in links(q, n, s, 1.3):
            for f in (g, mirrored(g)) if sym else (g,):
                hold.append(tuple(round(float(v), 3) for v in f.o))
        return q, n

    smooth_ = lambda t: np.convolve(np.pad(t, 5, mode="reflect", reflect_type="odd"), np.ones(11) / 11, "valid")
    a = np.linspace(0, 360, 97)
    t = 10.15 - 0.35 * (np.cos(np.radians(a)) < 0) * np.cos(np.radians(a)) ** 2 * 2.2
    q, n = run(smooth_(t), a, 0.54, 1.02, "rubber", True, False)
    at = lambda x: next(iter(along_strap(q, n, (np.interp(x, a, np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1))] / np.linalg.norm(np.diff(q, axis=0), axis=1).sum()),))))
    for g in pairs((at(42.0),)):
        slide(p, Frame(g.point(0, 0, 0.13), g.w, g.u), 0.66, 0.34)
    for g in pairs((at(159.0),)):
        release(p, Frame(g.point(0, 0, 0.16), g.w, g.u), 0.68, 0.5)
    for g in pairs((at(143.0),)):
        k = p.layer(box(Frame(g.point(0, 0, 0.12), g.w, g.u), 0.56, 0.78, 0.16, 0.08), "nylon", 0.05)
        k.press(~plane(g, 1).rect((0, 0), 0.47, 0.68, 0.06), 0.06, 0.08, detail=False)
    # under the arms
    key = np.array([(47.5, 3.95), (50.5, 5.4), (55, 7.4), (68, 8.55), (90, 8.95), (110, 8.85), (125, 8.45), (138, 7.45), (153, 5.6)])
    an = np.linspace(key[0, 0], key[-1, 0], 49)
    q2, n2 = run(smooth_(np.interp(an, key[:, 0], key[:, 1])), an, np.interp(an, (118, 134, 147), (0.62, 0.72, 1.2)), 0.95, "rubber", False, True)
    fr = along_strap(q2, n2, (0.17, 0.27, 0.71, 0.8, 0.9))
    for g in pairs((fr[0], fr[2])):
        slide(p, Frame(g.point(0, 0, 0.13), g.w, g.u), 0.64, 0.36)
    for g in pairs((fr[1], fr[3])):
        k = p.layer(box(Frame(g.point(0, 0, 0.1), g.w, g.u), 0.53, 0.42, 0.15, 0.07), "nylon", 0.05)
        k.press(~plane(g, 1).rect((0, 0), 0.44, 0.33, 0.05), 0.06, 0.08, detail=False)
    for g in pairs((fr[4],)):
        release(p, Frame(g.point(0, 0, 0.15), g.w, g.u), 0.62, 0.55)
    return p


def back_radio(side):
    """The radio behind the right shoulder: a ribbed box in a carrier, its whip antenna with an orange tip."""
    p = Part("back_radio", (-8, 2.8, 25.8), (-3, 8.6, 35.6), 0.034, {"spine4": 1})
    up = np.array((-0.2, 0.12, 1.0))
    g = Frame((-4.85, 5.75, 28.2), (-0.32, 1, -0.05), up)
    # carrier against the strap
    l = p.layer(slab(Frame(g.point(0, -0.2, -0.55), g.w, g.u), [(-0.85, 1.0), (0.85, 1.0), (0.85, -1.15), (0.5, -1.45), (-0.5, -1.45), (-0.85, -1.15)], -0.9, 0.2), "nylon", 0.06)
    b = p.layer(box(g, 0.72, 1.2, 0.56, 0.14), "coat3", 0.06)
    q = plane(g, 1.2)
    b.press(q.rect((0, 0.45), 0.46, 0.42, 0.06), 0.09, 0.08, detail=False)
    for k in range(4):
        b.press(q.rect((0, 0.7 - 0.17 * k), 0.36, 0.035, 0.03), 0.1, 0.04, paint="void")
    b.press(q.rect((0, -0.55), 0.42, 0.3, 0.06).ring(0.025), 0.06)
    b.press(q.disc((0.28, -0.98), 0.08), 0.06, 0.04, paint="accent")
    for s in (1, -1):
        for k in (-0.6, -0.2, 0.2):
            b.press(plane(Frame(g.point(0.7 * s, k, 0), g.v * s, g.u), 0.4).rect((0, 0), 0.4, 0.07, 0.05), 0.12, 0.05, detail=False)
    st = p.layer(box(Frame(g.point(0, -0.12, 0), g.w, g.u), 0.8, 0.17, 0.66, 0.08), "rubber", 0.05)
    k = p.layer(drum(Frame(g.point(-0.42, 1.25, 0.05), g.u), 0.2, -0.2, 0.2, sides=10), "metal", 0.03)
    # antenna: a knurled foot, a spring, the whip, the orange band and a black cap
    a = g.point(0.18, 1.1, 0)
    u = Frame(a, up, (0, 1, 0))
    p.layer(drum(u, 0.36, -0.2, 0.55, sides=8), "metal", 0.04)
    m = p.layer(drum(u, 0.29, 0.4, 2.0, taper=0.03), "rubber", 0.04)
    for z in np.arange(0.68, 1.95, 0.2):
        m.press(Field(lambda *q, z=z: cp.abs(u.local(*q)[2] - z) - 0.04), 0.08, 0.06, detail=False)
    p.layer(drum(u, 0.17, 1.9, 5.9), "rubber", 0.03)
    p.layer(drum(u, 0.225, 2.9, 3.15), "metal", 0.03)
    p.layer(drum(u, 0.235, 4.75, 5.35), "accent", 0.03)
    p.layer(drum(u, 0.215, 5.33, 6.15, taper=0.1), "rubber", 0.05)
    return p


# ---------------------------------------------------------------- arms
def polar(limb, points):
    """Corners on a limb: {name: (along, angle, distance from the axis)}."""
    return {n: limb.axis(t) + limb.ray(a) * r for n, (t, a, r) in points.items()}


def along_field(limb, slope=0.0):
    """How far along the limb a point is; slope shifts it with the distance ahead of the axis."""
    def fn(*p):
        t, f, o = limb._polar(*p)
        return t + slope * f
    return Field(fn)


def pauldron(side):
    """The shoulder shell: a broad dome in flat facets that comes to a corner beside the chest, arched over the arm below.

    The right one is orange with a white band, the left one tan with grey lobes.
    """
    p = Part("pauldron", (2.6, -5.5, 19.5), (13.5, 8, 31.4), 0.038, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    U = F.upper
    c = shield(U, 1.5, polar(U, {
        "a1": (-1.05, 38, 4.45), "a2": (-1.65, 72, 3.45), "a3": (-1.6, 108, 3.05), "a4": (-1.0, 142, 3.1),
        "f1": (0.1, 12, 4.95), "f2": (1.35, 7, 4.95), "f3": (3.1, 20, 4.3), "g1": (4.6, 32, 3.75), "g2": (4.7, 47, 3.65),
        "k1": (0.0, 164, 3.4), "k2": (1.3, 168, 3.7), "k3": (3.1, 158, 3.45), "h1": (4.6, 150, 3.2), "h2": (4.7, 136, 3.2),
        "e1": (3.95, 70, 3.65), "e2": (3.95, 112, 3.5),
        "m1": (0.8, 43, 5.0), "m2": (0.35, 74, 4.3), "m3": (0.35, 106, 4.0), "m4": (0.75, 140, 3.95),
        "n1": (2.9, 45, 4.35), "n2": (2.7, 73, 4.12), "n3": (2.7, 107, 3.92), "n4": (2.9, 137, 3.78)}),
        ["a1 a2 m2 m1", "a2 a3 m3 m2", "a3 a4 m4 m3", "f1 a1 m1 f2", "a4 k1 k2 m4", "m1 m2 n2 n1", "m2 m3 n3 n2", "m3 m4 n4 n3", "f2 m1 n1 f3", "m4 k2 k3 n4",
         "n1 n2 e1 g2", "n2 n3 e2 e1", "n3 n4 h2 e2", "f3 n1 g2 g1", "n4 k3 h1 h2"], 0.55)
    k = c.cage
    l = plate(p, c, "accent" if side == "R" else "mark", (0.2, 0.14), ("a1 m1 n1 g2", "a4 m4 n4 h2"), bevel=0.06, pad=B, inset=0.35, seam=0.024)
    t = along_field(U, 0.13)
    if side == "R":
        b = Field(lambda *q: cp.abs(t.fn(*q) - 2.0) - 0.82)
        l.paint(b, "print")
        l.press(b.ring(0.018), 0.05, 0.04)
    else:
        for n in ("f1 a1 m1 n1 f3 f2", "a4 k1 k2 k3 n4 m4"):
            step(l, c, n, 0.1, 0.1, 0.9, wall=0.1, paint="coat2")
    # a round boss outside, a dark hinge on the upper edge, a stud with a washer ring in front
    fr = l.on(U.axis(0.0) + U.ray(90) * 8, -U.ray(90), -U.w)
    q = plane(fr, 0.9)
    l.press(q.poly([(-0.85, 0.9), (0.85, 0.9), (0.85, -0.1), (0.5, -0.75), (-0.5, -0.75), (-0.85, -0.1)], 0.1).ring(0.022), 0.08)
    l.press(q.disc((0, 0.1), 0.42).ring(0.018), 0.04)
    h = U.axis(-1.3) + U.ray(90) * 3.2
    o = p.layer(box(Frame(h, U.ray(90) - U.w * 0.25, -U.w), 0.62, 0.34, 0.28, 0.1), "rubber", 0.05)
    o.press(plane(Frame(h, U.ray(90) - U.w * 0.25, -U.w), 1).rect((0, 0), 0.4, 0.07, 0.05), 0.1, 0.05, paint="void")
    for a, tt in ((44, 1.7), (138, 1.7)) if side == "R" else ((59, 1.75), (121, 1.75)):
        fr = l.on(U.axis(tt) + U.ray(a) * 8, -U.ray(a))
        l.press(plane(fr, 0.6).disc((0, 0), 0.42).ring(0.05), 0.09)
        p.bolt(l, fr, 0.24, "metal")
    at = [("f1", 0.6, "m1", 0.4), ("g1", 0.6, "n1", 0.2, "g2", 0.2), ("h1", 0.6, "n4", 0.2, "h2", 0.2)]
    at += [("f2", 0.7, "m1", 0.3), ("k2", 0.75, "m4", 0.25)] if side == "R" else [("f3", 0.5, "f2", 0.25, "n1", 0.25), ("k3", 0.5, "k2", 0.25, "n4", 0.25)]
    for n in at:
        stud(p, l, U, k.mix(*n), 0.19)
    for a, tt, w, turn in ((63, 3.45, 0.22, 20), (118, 3.45, 0.22, -20), (90, 3.3, 0.45, 0), (92, 1.0, 0.16, 90), (60, 0.9, 0.14, 90)):
        recess(l, l.on(U.axis(tt) + U.ray(a) * 8, -U.ray(a), -U.w), w, 0.055, 0.14, turn=turn)
    if side == "L":
        fr = l.on(U.axis(2.0) + U.ray(90) * 8, -U.ray(90), -U.w)
        l.paint(plane(fr, 0.8).text("07", (0, 0), 0.95), "print")
    return p


def pauldron_lame(side):
    """The dark leaf that slides out from under the shoulder shell."""
    p = Part("pauldron_lame", (5, -4, 17), (14, 7, 28.5), 0.038, {"upperarm_L": 0.85, "mid_arm_L": 0.15})
    U = F.upper
    c = shield(U, 4, polar(U, {"a": (3.0, 48, 3.45), "b": (3.0, 90, 3.35), "c": (3.0, 134, 3.05), "d": (5.05, 56, 3.05), "e": (4.75, 90, 3.15), "f": (5.05, 126, 2.95)}), ["a b e d", "b c f e"], 0.4)
    l = plate(p, c, "coat3", (0.13, 0.1), pad=B, inset=0.15, bevel=0.05)
    recess(l, l.on(U.axis(4.3) + U.ray(90) * 8, -U.ray(90), -U.w), 0.24, 0.07, 0.1)
    return p


def armband(side):
    """Plate on the outside of the upper arm: a flat middle, a wing in front and behind that reaches lower."""
    p = Part("armband", (6, -4, 15), (16, 6.5, 25.5), 0.038, {"upperarm_L": 1})
    U = F.upper
    c = shield(U, 6.3, polar(U, {
        "a": (5.15, 36, 3.05), "b": (5.0, 60, 3.3), "c": (5.0, 120, 3.2), "d": (5.15, 143, 3.0), "e": (7.9, 40, 2.72), "f": (8.0, 54, 2.75), "g": (7.35, 63, 2.95), "h": (7.35, 117, 2.85), "i": (8.0, 126, 2.7), "j": (7.9, 140, 2.7)}),
        ["a b g f e", "b c h g", "c d j i h"], 0.5)
    k = c.cage
    l = plate(p, c, "coat", (0.17, 0.13), ("b g", "c h"), bevel=0.05, pad=B, inset=0.25)
    for n in (("a", 0.72, "g", 0.28), ("f", 0.5, "e", 0.3, "b", 0.2), ("d", 0.72, "h", 0.28), ("i", 0.5, "j", 0.3, "c", 0.2)):
        stud(p, l, U, k.mix(*n), 0.16)
    for a in (78, 104):
        recess(l, l.on(U.axis(5.5) + U.ray(a) * 8, -U.ray(a), -U.w), 0.1, 0.05, 0.12)
    l.paint(plane(l.on(U.axis(6.4) + U.ray(90) * 8, -U.ray(90), -U.w), 0.6).text("SCT", (0, 0), 0.42, flip=side == "R"), "coat3")
    return p


def elbow(side):
    """A small six-sided cap over the point of the elbow, clear of the sleeve, on a padded strap."""
    U = F.upper
    p = Part("elbow", (10.6, -3.2, 12.4), (18.4, 6, 21.8), 0.036, ["suit", tuple(float(k) for k in U.on(11.7, 104, 0.0, 0.5))])  # it stays stiff and goes where the point of the elbow goes
    # a unit thick and curved both ways: its ends dive into the straight sleeve, so that they still touch the bent one
    v = {n: U.on(*q, 0.5) for n, q in {
        "a": (10.2, 86, 0.27), "b": (10.2, 122, 0.27), "c": (11.05, 154, 0.38), "d": (12.5, 154, 0.38), "e": (13.2, 121, 0.29), "f": (13.2, 87, 0.29), "g": (12.5, 54, 0.38), "h": (11.05, 54, 0.38),
        "i": (11.1, 87, 0.92), "j": (11.1, 121, 0.92), "k": (12.3, 121, 0.94), "l": (12.3, 87, 0.94)}.items()}
    ring = {"a": (9.95, 84, 0.02), "b": (9.95, 124, 0.02), "c": (10.95, 161, 0.12), "d": (12.6, 161, 0.12), "e": (13.45, 123, 0.04), "f": (13.45, 85, 0.04), "g": (12.6, 47, 0.12), "h": (10.95, 47, 0.12), "m": (11.7, 104, 0.5)}
    p.layer(shield(U, 11.7, {n: U.on(*q, 0.5) for n, q in ring.items()}, [f"{x} {y} m" for x, y in zip("abcdefgh", "bcdefgha")], 0.8), "rubber", 0.08)
    c = shield(U, 11.7, v, ["i j k l", "a b j i", "b c j", "c d k j", "d e k", "e f l k", "f g l", "g h i l", "h a i"], 1.0)
    l = plate(p, c, "accent" if side == "L" else "coat", (0.15, 0.11), ("i j k l i",), bevel=0.05, pad=B, inset=0.3)
    for n, o in (("a", "j"), ("e", "l")):  # one in the middle of each end facet
        stud(p, l, U, c.cage.mix(n, 0.5, o, 0.5), 0.13)
    return p


def elbow_strap(side):
    """The two straps of the elbow cap, all the way round the sleeve; they bend with the cloth."""
    p = Part("elbow_strap", (10.2, -3.6, 11.6), (18.6, 6.2, 22.4), 0.036, "suit")
    U = F.upper
    for t, tilt in ((10.95, 0.12), (12.5, -0.12)):
        band(p, U, t, 0.72, 0.16, 0.2, "rubber", soft=0.6, tilt=tilt, ribs=2)
    g = U.frame(10.95, 24, 0.4, 0.6)
    p.layer(box(g, 0.34, 0.46, 0.13, 0.06), "metal", 0.03).press(plane(g, 1).rect((0, 0), 0.18, 0.3, 0.05), 0.12, 0.05, detail=False)
    return p


def bracer(side):
    """Forearm guard in three long facets with a pointed top, a stud flange towards the front, a notch and a lower lobe."""
    p = Part("bracer", (11, -4.5, 7.5), (22.5, 6, 20), 0.036, {"forearm_L": 1})
    A = F.fore
    band(p, A, 3.75, 1.15, 0.06, 0.22, "rubber", ribs=2)
    band(p, A, 7.35, 0.95, 0.1, 0.26, "rubber", ribs=2)
    m = "accent" if side == "L" else "mark"
    c = shield(A, 4, polar(A, {
        "a": (1.4, 50, 2.86), "b": (2.35, 76, 2.62), "c": (2.35, 108, 2.42), "d": (1.6, 134, 2.42), "e": (2.75, 28, 2.86), "f": (3.3, 1, 2.62), "g": (4.45, -1, 2.48), "h": (4.4, 26, 2.5), "i": (6.3, 27, 2.15), "j": (6.6, 8, 2.0),
        "k": (7.75, 14, 1.95), "l": (7.95, 48, 2.0), "m": (7.35, 70, 2.05), "n": (7.35, 106, 1.95), "o": (7.95, 126, 1.85), "p": (4.8, 152, 2.32), "q": (2.75, 153, 2.46), "r1": (3.9, 73, 2.88), "r2": (3.9, 108, 2.72)}),
        ["a b r1 e", "e r1 h g f", "r1 m i h", "m l k j i", "b c r2 r1", "r1 r2 n m", "c d q r2", "r2 q p o n"], 0.5)
    k = c.cage
    # the way in from the elbow is lined: a dark wall a unit deep between the guard and the sleeve
    lip = polar(A, {"a": (1.62, 54, 2.34), "b": (2.55, 77, 2.12), "c": (2.55, 107, 1.94), "d": (1.82, 131, 1.92), "a1": (2.75, 52, 2.36), "b1": (3.6, 77, 2.2), "c1": (3.6, 107, 2.04), "d1": (2.95, 133, 1.96), "e": (2.95, 32, 2.36), "e1": (3.9, 30, 2.3), "q": (2.95, 149, 1.96), "q1": (3.9, 149, 1.9)})
    p.layer(shield(A, 3, lip, ["a b b1 a1", "b c c1 b1", "c d d1 c1", "e a a1 e1", "d q q1 d1"], 0.62), "rubber", 0.06)
    l = plate(p, c, m, (0.17, 0.13), ("e r1", "b r1 m", "c r2 n"), bevel=0.045, pad=B, inset=0.25)
    for n in (("f", 0.42, "g", 0.4, "r1", 0.18), ("k", 0.5, "l", 0.25, "i", 0.25), ("a", 0.7, "r1", 0.3), ("o", 0.6, "r2", 0.12, "p", 0.28), ("d", 0.7, "r2", 0.3)):
        stud(p, l, A, k.mix(*n), 0.17)
    # a long slot down the middle facet, two small marks across its ends
    ray = A.ray(90)
    at = lambda t, a=90: l.on(A.axis(t) + A.ray(a) * 7, -A.ray(a), -A.w)
    recess(l, at(5.25), 0.07, 0.66, 0.16)
    l.press(plane(at(5.25), 0.7).rect((0, 0), 0.2, 0.9, 0.12).ring(0.02), 0.05, 0.04)
    recess(l, at(2.8), 0.24, 0.05, 0.12)
    recess(l, at(6.8), 0.24, 0.05, 0.12)
    l.paint(plane(at(3.42), 0.7).text("R4", (0, 0), 0.5, flip=side == "R"), "coat3" if side == "R" else "print")
    # the strip of webbing in the notch
    g = A.frame(5.3, 14, 0.42, 0.5)
    w = p.layer(box(g, 0.42, 0.98, 0.17, 0.08), "coat2", 0.05)
    for z in np.arange(-0.7, 0.71, 0.28):
        w.press(plane(g, 0.8).rect((0, z), 0.24, 0.07, 0.05), 0.09, 0.05, paint="rubber")
    # buckle of the upper strap on the inside
    release(p, Frame(A.on(3.75, 250, 0.42, 0.4), A.ray(250), np.cross(A.w, A.ray(250))), 0.66, 0.5)
    return p


def bracer_band(side):
    """The separate little plate at the wrist with its strap."""
    p = Part("bracer_band", (16.8, -3.6, 6.6), (24, 3.8, 13.4), 0.034, {"forearm_L": 0.7, "hand_L": 0.3})
    A = F.fore
    band(p, A, 9.15, 0.95, 0.42, 0.24, "rubber", soft=0.6)
    c = shield(A, 9, polar(A, {"a": (8.3, 62, 2.05), "b": (8.3, 116, 1.95), "c": (8.7, 140, 1.8), "d": (9.8, 136, 1.75), "e": (10.35, 114, 1.95), "f": (10.35, 66, 2.0), "g": (9.8, 42, 1.85), "h": (8.7, 38, 1.9)}),
               ["a b e f", "b c d e", "a f g h"], 0.42)
    l = plate(p, c, "accent" if side == "L" else "mark", (0.14, 0.11), ("a f", "b e"), bevel=0.045, pad=B, inset=0.2, reach=2)
    for n in (("h", 0.5, "g", 0.2, "a", 0.3), ("d", 0.5, "c", 0.2, "e", 0.3)):
        stud(p, l, A, c.cage.mix(*n), 0.13)
    recess(l, l.on(A.axis(9.35) + A.ray(90) * 6, -A.ray(90), -A.w), 0.3, 0.05, 0.12)
    return p


# ---------------------------------------------------------------- waist
belt_at = lambda a: 15.75 + 0.5 * np.cos(np.radians(a)) + 0.8 * np.cos(np.radians(a)) ** 2  # the belt's middle, along the torso


def on_belt(x, gap=0.42, dt=0.0, lean=0.0, flat=0.3):
    """An upright frame on the belt; u runs up across the band, leaned outwards by some degrees."""
    T = F.torso
    n = T.frame(belt_at(x) + dt, x, gap, 0.8)
    q0, q1 = T.on(belt_at(x - 6) + dt, x - 6, gap, 0.8), T.on(belt_at(x + 6) + dt, x + 6, gap, 0.8)
    u = np.cross(n.w * (1, 1, 0), q1 - q0)
    u = u if u[2] > 0 else -u
    s = np.cross(u, n.w)
    s = s * np.sign(s[0] or 1) / np.linalg.norm(s)
    u = u / np.linalg.norm(u)
    return Frame(n.o, n.w * (1, 1, flat), u * np.cos(np.radians(lean)) + s * np.sin(np.radians(lean)))


def big_buckle(p, g, k=1.0):
    """The belt's side-release buckle: a waisted body between two bright-edged bars, dark gaps, a sunk face."""
    half_ = [(1.4, 1.0), (0.72, 1.0), (0.5, 0.8), (0, 0.8)]
    c = [(x * k, y * k) for x, y in half_]
    c = c + [(-x, y) for x, y in c[::-1][1:]]
    c = c + [(x, -y) for x, y in c[::-1]]
    q = plane(g, 1.2)
    p.layer(slab(g, [(-1.3 * k, -0.86 * k), (1.3 * k, -0.86 * k), (1.3 * k, 0.86 * k), (-1.3 * k, 0.86 * k)], -0.3, 0.08), "rubber", 0.03)
    l = p.layer(slab(g, c, -0.3, 0.42, 0.05), "metal", 0.05)
    l.press(~q.poly(c).grow(-0.11), 0.1, 0.12)
    for s in (1, -1):
        l.press(q.rect((s * 1.0 * k, 0), 0.11 * k, 0.76 * k, 0.05), 0.25, 0.05, paint="void")
        l.press(q.rect((0, s * 0.74 * k), 0.3 * k, 0.07, 0.03), 0.16, 0.05, paint="void")
        for t in (1, -1):
            l.press(q.disc((s * 0.6 * k, t * 0.56 * k), 0.055), 0.08, 0.04, paint="void")
    l.press(q.poly([(-0.62 * k, 0.4 * k), (0.62 * k, 0.4 * k), (0.74 * k, 0.2 * k), (0.74 * k, -0.2 * k), (0.62 * k, -0.4 * k), (-0.62 * k, -0.4 * k), (-0.74 * k, -0.2 * k), (-0.74 * k, 0.2 * k)]), -0.07, 0.06, detail=False)
    l.press(q.rect((0, 0), 0.36 * k, 0.05, 0.04), 0.06, 0.04)
    return l


def belt(side):
    """Web belt with a big buckle in front and behind; grey keepers, tan clips on wire rings, the hanger loops in front."""
    p = Part("belt", (-8.2, -7.2, 9.8), (8.2, 7.6, 16.2), 0.038, {"spine1": 1})
    T = F.torso
    a = np.arange(0, 360, 7.5)
    f = rows(T, [belt_at(a) - 0.93, belt_at(a) + 0.93], a, 0.42, 0.34, 0.8, True)
    l = p.layer(f, "rubber", 0.05)
    for k in (-0.72, 0.72):
        q = np.array([T.on(belt_at(x) + k, x, 0.42, 0.8) for x in a])
        l.press(polyseg(np.vstack([q, q[:1]]), 0.03), 0.07, 0.06)
    # the doubled end of the web beside each buckle
    for x in (26, 158):
        for g in pairs((on_belt(x, 0.42),)):
            k = p.layer(box(g, 0.44, 0.88, 0.13, 0.05), "rubber", 0.04)
            for s in (1, -1):
                k.press(plane(g, 1).line([(s * 0.3, -0.75), (s * 0.3, 0.75)], 0.025), 0.05, 0.05)
    big_buckle(p, Frame(on_belt(0.01, 0.5).o * (0, 1, 1), (0, -1, 0.05)))
    big_buckle(p, Frame(on_belt(180, 0.42).o * (0, 1, 1), (0, 1, 0.1)), 0.98)
    # grey folded keepers, front ones longer: they carry the hangers' buckles
    for g in pairs((on_belt(37.5, 0.5),)):
        k = p.layer(slab(g, [(-0.56, 1.05), (-0.46, 1.18), (0.46, 1.18), (0.56, 1.05), (0.56, -1.15), (-0.56, -1.15)], -0.3, 0.3), "coat2", 0.06)
        q = plane(g, 1.2)
        k.press(~q.rect((0, 0.1), 0.48, 1.12, 0.06), 0.07, 0.09)
        for x in (-0.2, 0.2):
            k.press(q.rect((x, -0.42), 0.12, 0.045, 0.03), 0.1, 0.04, paint="void")
        k.press(q.line([(-0.5, 0.72), (0.5, 0.72)], 0.025), 0.06, 0.05)
        b = Frame(g.point(0, -1.5, 0.02), g.w - g.u * 0.12, g.u)
        wire(p, b, 0.56, 0.4, 0.09, 0.14)
        k = p.layer(box(Frame(b.point(0, -0.42, 0.0), b.w, b.u), 0.46, 0.3, 0.12, 0.05), "metal", 0.04)
        k.press(plane(b, 1).rect((0, -0.42), 0.26, 0.05, 0.03), 0.08, 0.05, paint="void")
    for g in pairs((on_belt(149, 0.42, lean=-6),)):
        k = p.layer(box(g, 0.36, 1.04, 0.24, 0.09), "coat2", 0.05)
        k.press(~plane(g, 1).rect((0, 0), 0.27, 0.95, 0.06), 0.06, 0.08)
    # tan clips: a block over the web, a wire ring that shows above and below it
    for x, lean, dt in ((56, 13, -0.12), (134, 10, -0.1)):
        for g in pairs((on_belt(x, 0.42, dt, lean),)):
            r = [(-0.5, -0.9), (0.5, -0.9), (0.52, 0.55), (0.22, 1.32), (-0.22, 1.32), (-0.52, 0.55)]
            p.layer(polyseg([g.point(u, v, 0.16) for u, v in r + r[:1]], 0.1), "coat", 0.0)
            c = [(-0.5, 0.78), (0.5, 0.78), (0.54, 0.62), (0.54, -0.62), (0.4, -0.72), (-0.4, -0.72), (-0.54, -0.62), (-0.54, 0.62)]
            k = p.layer(slab(g, c, -0.3, 0.5), "coat", 0.05)
            q = plane(g, 1.2)
            k.press(q.poly([(-1, -0.28), (1, -0.28), (1, -2), (-1, -2)]), 0.13, 0.1)
            k.press(q.rect((0, 0.25), 0.34, 0.28, 0.06).ring(0.025), 0.06)
            k.press(q.disc((-0.28, 0.6), 0.07), 0.1, 0.04, paint="void")
            k.press(q.rect((0.1, -0.5), 0.26, 0.045, 0.03), 0.1, 0.04, paint="void")
    return p


def satchel(p, g, w, h, d, mat="nylon", lid=0.42, strap="rubber", pocket=True, puff=0.2):
    """A soft canvas pouch standing d proud of the frame: a filled bag with a pleat down its sides, a flap that sags
    over the front, a strap with a buckle that ties it in."""
    f = Frame(g.point(0, 0, d / 2), g.w, g.u)
    side_, q = seen(g, "w", "u"), plane(g, d + 1.4)
    low = lambda v: np.clip(1 - ((v + 0.2 * h) / (1.15 * h)) ** 2, 0, 1)  # fullest below the middle
    full = lambda v: puff * low(v)

    def filled(shape, share=1.0):
        """The shape on the filled bag: its front and sides pushed out."""
        def fn(x, y, z):
            u, v, e = g.local(x, y, z)
            b = cp.clip(1 - ((v + 0.2 * h) / (1.15 * h)) ** 2, 0, 1) * share
            s = puff * b * cp.clip(1 - (u / w) ** 2, 0, 1) ** 0.7 * cp.clip(e / d, 0, 1.2)
            t = 0.55 * puff * b * cp.clip(u / w, -1, 1) * cp.clip(1 - (2 * e / d - 1.1) ** 2, 0, 1)
            return shape.fn(x - s * g.w[0] - t * g.v[0], y - s * g.w[1] - t * g.v[1], z - s * g.w[2] - t * g.v[2])

        lo, hi = g.box(w + 0.5, h + 0.6, (-0.5, d + 0.9))
        return Field(fn, lo, hi)

    k = p.layer(filled(box(f, w, h, d / 2 + 0.15, min(0.4, d * 0.3))), mat, 0.07)
    for s in (1, -1):
        z = Field(lambda *t, s=s: w - 0.3 - s * g.local(*t)[0])
        k.press(side_.line([(d * 0.5, h * 0.8), (d * 0.46, 0), (d * 0.5, -h * 0.86)], 0.035) & z, 0.14, 0.16)  # the pleat
        k.press(side_.line([(d * 0.82, h), (d * 0.82, -h * 0.8)], 0.022) & z, 0.05, 0.05)
        k.press(side_.line([(d * 0.5, -h * 0.3), (d * 0.8, -h * 0.55)], 0.05) & z, 0.05, 0.36)
    y = h * (1 - 2 * lid)
    if pocket:
        k.press(q.poly([(-w * 0.72, y), (w * 0.72, y), (w * 0.72, -h * 0.5), (w * 0.55, -h * 0.64), (-w * 0.55, -h * 0.64), (-w * 0.72, -h * 0.5)], 0.12), -0.09, 0.16)
        k.press(q.line([(-w * 0.6, -h * 0.5), (w * 0.6, -h * 0.5)], 0.022), 0.05, 0.05)
    # the cloth pulls from the buckle down to the corners
    for s, a, b in ((1, -0.34, -0.7), (-1, -0.3, -0.62), (1, -0.1, -0.24), (-1, -0.02, -0.2)):
        k.press(q.line([(s * w * 0.32, h * a), (s * w * 0.6, h * (a * 0.6 + b * 0.4) - 0.04), (s * w * 0.93, h * b)], 0.03), 0.055, 0.42)
    path = curve([(-0.2, h + 0.02), (d * 0.45, h + 0.1), (d * 0.76, h + 0.02), (d + 0.0, h - 0.28), (d + 0.12, h - 0.65), (d + 0.15, y - 0.2)], 6)
    e = np.linspace(-1, 1, 25)
    edge = np.c_[e * (w + 0.12), y - 0.14 * (1 - e * e) + 0.62 * min(w, 1) * np.abs(e) ** 5 + 0.03 * np.sin(5 * e + 1)]  # it sags in the middle
    face = q.poly([(w + 0.12, h + 1), (-w - 0.12, h + 1), *map(tuple, edge)])
    wide = lambda e: Field(lambda *t: cp.abs(g.local(*t)[0]) - e)
    behind_ = Field(lambda *t: g.local(*t)[2] - d * 0.62)
    lo, hi = g.box(w + 0.2, h + 0.5, (-0.4, d + 0.5))
    bound = Field(lambda *t: side_.line(path, 0.085).fn(*t), lo, hi)
    t = p.layer(filled(bound & wide(w + 0.1) & (face | behind_)), mat, 0.05)
    hem = [(u * (w - 0.06) / (w + 0.12), v + 0.16) for u, v in edge]
    t.press(q.line(hem, 0.022), 0.05, 0.05)
    for s in (1, -1):
        t.press(q.line([(s * w * 0.34, y + 0.2), (s * w * 0.62, y + 0.3 * h), (s * w * 0.8, h * 0.8)], 0.05), 0.05, 0.4)
    if strap:
        o = path + np.c_[np.interp(path[:, 1], [h - 0.4, h + 0.1], [0.14, 0.0]), np.interp(path[:, 0], [0, d], [0.14, 0.0])]
        e = w * 0.25
        o = np.vstack([o, [(d + 0.25, y - 0.36), (d + 0.14, y - h * 0.34), (d + 0.1, -h * 0.76)]])
        m = p.layer(filled(Field(lambda *t: side_.line(o, 0.07).fn(*t), lo, hi) & wide(e)), strap, 0.03)
        for s in (1, -1):
            m.press(Field(lambda *t, s=s: cp.abs(g.local(*t)[0] - s * (e - 0.09)) - 0.02), 0.04, 0.04)
        b = Frame(g.point(0, y + 0.1, d + 0.29 + full(y)), g.w, g.u)
        m = p.layer(box(b, e + 0.1, 0.24, 0.12, 0.06), "metal", 0.035)
        m.press(plane(b, 1).rect((0, 0.02), e * 0.72, 0.09, 0.04), 0.12, 0.05, paint="void")
        b = Frame(g.point(0, -h * 0.52, d + 0.15 + full(-h * 0.52)), g.w, g.u)
        wire(p, b, e + 0.07, 0.17, 0.055, 0.08, "metal")
    return k


def belt_pouches(side):
    """Two pouches on the back quarters of the belt, the right one larger."""
    p = Part("belt_pouches", (-9.8, -1.6, 11), (9.8, 8, 16.8), 0.038, {"spine1": 1})
    for s, w, h, d, dt, x in ((1, 0.98, 1.3, 1.25, -0.1, 114), (-1, 1.12, 1.75, 1.5, 0.05, 114)):
        g = on_belt(x, 0.62, dt, 7, 0.0)
        g = g if s > 0 else mirrored(g)
        satchel(p, g, w, h, d, "nylon", lid=0.4, pocket=s < 0, puff=0.16)
        # the sleeve that holds it on the belt
        p.layer(box(Frame(g.point(0, 0, -0.1), g.w, g.u), w * 0.8, 1.02, 0.2, 0.08), "rubber", 0.04)
    # a small tool pocket behind the larger one
    g = mirrored(on_belt(134, 0.5, 0.65, -8, 0.0))
    return p


def hanger(side):
    """Tan plate that hangs from the belt in front of the hip and carries the drop-leg rig."""
    p = Part("hanger", (1.6, -7, 7.4), (7.6, 0, 13.2), 0.035, {"mid_hip_L": 0.6, "spine1": 0.4})
    c = shield(F.thigh, -1, F.thigh.clear({"a": (2.5, -4.4, 12.6, 0.62), "b": (4.3, -3.8, 12.6, 0.62), "c": (4.75, -3.5, 11.8, 0.66), "d": (5.75, -2.9, 10.2, 0.72), "e": (4.3, -3.9, 9.3, 0.78), "f": (2.75, -4.4, 10.9, 0.72)}, 0.9),
               ["a b c f", "f c d e"], 0.4)
    l = plate(p, c, "coat", (0.15, 0.11), ("f c",), pad=B, inset=0.15)
    k = c.cage
    for n in (("a", 0.65, "f", 0.2, "c", 0.15), ("f", 0.72, "c", 0.28), ("e", 0.68, "c", 0.2, "f", 0.12), ("c", 0.65, "f", 0.25, "d", 0.1), ("d", 0.72, "f", 0.28)):
        fr = l.on(k.mix(*n), (-0.3, 1, 0))
        l.press(plane(fr, 0.4).disc((0, 0), 0.1), 0.12, 0.04, paint="void")
    return p


def leg_chain(p, q, out, pitch=1.1):
    """Weights for a strap that runs over a joint: it goes with the cloth under each of its links."""
    s = np.cross(out, np.gradient(q, axis=0))
    return [tuple(round(float(v), 3) for v in g.o) for g in links(q, out, s, pitch)]


def hanger_rear(side):
    """The straps from the plate in front and from the belt behind down to the thigh pouches, each with its slide."""
    p = Part("hanger_rear", (1.4, -6.5, 6.8), (9.6, 7.5, 14.4), 0.035)
    p.weights = hold = ["suit"]
    T = F.thigh
    # in front
    a = [T.on(*v, 0.9) for v in ((-0.6, 33, 0.72), (0.0, 38, 0.6), (0.8, 45, 0.5), (1.6, 53, 0.5), (2.4, 60, 0.6))]
    # behind
    b = [B.drape(x, z, g, back=True, soft=1.0) for x, z, g in ((2.7, 13.0, 0.7), (3.35, 12.2, 0.6), (4.05, 11.35, 0.55), (4.75, 10.5, 0.55), (5.4, 9.7, 0.5))]
    b += [T.on(*v, 0.9) for v in ((0.4, 118, 0.5), (1.6, 108, 0.6))]
    for q, w, at in ((a, 1.1, (0.08, 0.55)), (b, 1.15, (0.1, 0.62))):
        q = curve(q, 4)
        d = np.gradient(q, axis=0)
        mid = np.array([T.axis(np.clip((8.99 - z) / 0.99, -9, 9)) for z in q[:, 2]])
        o = q - mid
        s = np.cross(o, d)
        s /= np.linalg.norm(s, axis=1, keepdims=True)
        n = np.cross(d, s)
        n /= np.linalg.norm(n, axis=1, keepdims=True)
        n *= np.sign((n * o).sum(1))[:, None]
        webbing(p, q, s, w, 0.28, "rubber")
        hold += leg_chain(p, q, n)
        for k, g in enumerate(along_strap(q, n, at)):
            slide(p, Frame(g.point(0, 0, 0.12), g.w, g.u), w / 2 + 0.17, 0.46 if k else 0.38)
    return p


# ---------------------------------------------------------------- thighs
def thigh(side):
    """The narrow stiff leaf down the outside of the thigh that the pouches sit on."""
    p = Part("thigh", (4.5, -3.5, 0), (10.4, 4.5, 10.6), 0.035, {"upperleg_L": 1})
    T = F.thigh
    c = shield(T, 3, T.over(90, {"a": (-1.0, 0.2, 0.5), "b": (1.0, 0.2, 0.5), "c": (1.0, 6.6, 0.5), "d": (0.4, 7.7, 0.45), "e": (-0.4, 7.7, 0.45), "f": (-1.0, 6.6, 0.5)}, 0.8), ["a b c f", "f c d e"], 0.34)
    l = plate(p, c, "coat2", (0.12, 0.09), pad=B, inset=0.12)
    l.press(c.cage.rim(0.24).ring(0.022), 0.05, 0.05)
    p.bolt(l, l.on(c.cage.mix("d", 0.4, "e", 0.4, "c", 0.1, "f", 0.1), -T.ray(90)), 0.15, "steel")
    return p


def thigh_pouch(side):
    """Two tan pouches side by side on the outside of the thigh."""
    p = Part("thigh_pouch", (4.8, -5.2, 2.0), (12.4, 4.6, 9.8), 0.036, {"upperleg_L": 1})
    T = F.thigh
    for a, t, w, h, d in ((62, 3.0, 1.06, 2.72, 1.72), (103, 3.0, 1.0, 2.66, 1.6)):
        n = T.frame(t, a, 0.55, 1.2)
        g = Frame(n.o, n.w * (1, 1, 0), (0, 0, 1))
        satchel(p, g, w, h, d, "leather", lid=0.33, puff=0.26)
        # stiff back plate that both hang on
        p.layer(box(Frame(g.point(0, 0, -0.06), g.w, g.u), w * 0.96, h * 0.95, 0.2, 0.1), "rubber", 0.05)
    return p


THIGH_STRAP = lambda a: 6.25 - 1.75 * np.sin(np.radians(a))  # the station of the drop-leg strap at an angle round the thigh


def thigh_strap(side):
    """The drop-leg strap: high outside, low inside, a big buckle in front and a slide behind."""
    p = Part("thigh_strap", (-0.4, -5.6, 0.6), (9.0, 5.8, 7), 0.036)
    T = F.thigh
    a = np.arange(0, 360, 7.5)
    lie = THIGH_STRAP
    air = lambda x: 0.36 + 0.12 * np.sin(np.radians(x)) - 0.22 * np.clip(-np.sin(np.radians(x)), 0, 1) ** 6  # thin between the legs
    mid, gap = lie(a), air(a)
    f = rows(T, [mid - 0.62, mid + 0.62], a, np.array([gap + 0.26, gap + 0.26]), 0.26, 0.4, True)
    l = p.layer(f, "rubber", 0.045)
    for k in (-0.46, 0.46):
        q = np.array([T.on(mid[j] + k, x, gap[j] + 0.26, 0.4) for j, x in enumerate(a)])
        l.press(polyseg(np.vstack([q, q[:1]]), 0.028), 0.06, 0.05)

    def on(x, lift=0.0):
        j = lambda x: T.on(lie(x), x, air(x) + 0.26 + lift, 0.4)
        d = j(x + 5) - j(x - 5)
        o = np.cross(d, T.w)
        return Frame(j(x), o * np.sign(o @ T.ray(x)), d)

    p.weights = "suit"  # it goes with the cloth: a stiff ring would cut into the thigh of a lifted leg
    g = on(17, 0.1)
    big_buckle(p, Frame(g.o, g.w, np.cross(g.w, g.u)), 0.78)
    slide(p, on(150, 0.06), 0.82, 0.44)
    for x in (42, 126):
        g = on(x, 0.02)
        k = p.layer(box(g, 0.68, 0.34, 0.12, 0.05), "nylon", 0.04)
        k.press(plane(g, 1).rect((0, 0), 0.54, 0.22, 0.04).ring(0.02), 0.05, 0.05)
    return p


# ---------------------------------------------------------------- knees
KNEE = F.at("lowerleg_L")
HINGE = (-0.3, 0.35, 0)  # the knee's turning line from the joint


def bend(points):
    """Corners round the knee's axis: {name: (sideways, degrees above straight ahead, distance)}."""
    c = KNEE + HINGE
    return {n: c + (x, -r * np.cos(np.radians(a)), r * np.sin(np.radians(a))) for n, (x, a, r) in points.items()}


def poleyn(side):
    """The quilted housing under the knee pad: a padded barrel about the knee's axis, solid all round."""
    p = Part("poleyn", (1.2, -5.5, -13), (10.4, 4.5, -3), 0.042, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above

    def size(x, a):
        k = cp.clip((cp.abs(a) - 52) / 48, 0, 1)
        far = cp.clip((cp.abs(a) - 98) / 44, 0, 1)
        q = cp.clip(cp.abs(x) / 1.6, 0, 1)
        r = (3.1 - 0.75 * k * k * (3 - 2 * k) - 0.7 * far * far * (3 - 2 * far)) * cp.sqrt(1 - 0.72 * q ** 4)
        # below the pad it keeps half a unit away from the pad's outer face
        x, a = cp.broadcast_arrays(x, a)
        at = lambda *v: cp.interp(a.ravel(), cp.asarray([-56.0, -43.0, -15.0, 10.0, 33.0, 40.0]), cp.asarray(v)).reshape(a.shape)
        w = cp.clip((cp.abs(x) - 0.95) / 1.0, 0, 1)
        lid = at(3.1, 3.36, 3.78, 3.86, 3.8, 3.5) * (1 - w) + at(1.7, 1.7, 1.8, 1.9, 1.9, 1.8) * w - 0.5
        below = cp.clip((-54 - a) / 26, 0, 1)
        return cp.maximum(cp.minimum(r, lid + 3.5 * cp.clip((a - 44) / 14, 0, 1)) * (1 - below) + 1.1 * below, 1.1)

    lo, hi = c - (2.9, 3.9, 3.9), c + (2.9, 3.0, 3.9)
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), lo, hi) & wide(1.56), "suit", 0.2)
    for a in range(-96, 101, 16):
        l.press(Field(lambda *q, a=a: cp.abs(turn(*q) - a) / 20 - 0.045) & Field(lambda *q: 1.3 - out(*q)), 0.15, 0.2)
    l.press(Field(lambda *q: cp.abs(out(*q) - 1.3) - 0.03) & ~wide(1.2), 0.1, 0.1)
    for s in (1, -1):
        l.press(Field(lambda x, y, z, s=s: cp.abs(x - c[0] - 1.2 * s) - 0.03), 0.09, 0.08)
    return p


def knee(side):
    """The orange knee pad: a wrapped octagon with a crease below its middle, one raised square, dark discs at the sides."""
    p = Part("knee", (1.5, -6.5, -13), (10, 4.6, -4), 0.034, {"mid_knee_L": 1})
    s = F.shin
    v, f = twin({"a0": (0, 33, 3.86), "a": (0.84, 33.5, 3.8), "m0": (0, 10, 3.98), "m": (1.04, 10, 3.84), "b0": (0, -15, 3.92), "b": (1.04, -15, 3.76), "g0": (0, -43, 3.42), "g": (0.8, -43, 3.34),
                 "c": (1.34, 38.5, 3.2), "d": (2.0, 51, 1.5), "n": (2.05, 0, 1.55), "e": (1.98, -53, 1.25), "f": (1.5, -57, 2.5)},
                ["a0 a m m0", "m0 m b b0", "b0 b g g0", "a c d n m", "m n b", "b n e f g"], lambda *q: bend({"q": q})["q"])
    c = shield(s, 0, v, f, 0.55)
    k = c.cage
    l = plate(p, c, "accent", (0.2, 0.15), ("a m b g", "a' m' b' g'", "b0 b n", "b0 b' n'"), pad=B, inset=0.3, reach=3.5, bevel=0.05)
    m = lambda *q: k.mix(*q)
    up = np.array(k.at["m0"]) - k.at["b0"]
    fr = l.on(m("m0", 0.5, "b0", 0.5), (0, 1, 0), up)
    q = plane(fr, 1.0)
    l.press(q.poly([(-0.68, 0.6), (0.68, 0.6), (0.64, -0.6), (-0.64, -0.6)], 0.05), -0.11, 0.09, detail=False)
    l.press(q.poly([(-0.5, 0.42), (0.5, 0.42), (0.34, 0.16), (-0.34, 0.16)]), 0.1, 0.12, detail=False)
    fr = l.on(m("b0", 0.42, "g0", 0.58), (0, 1, 0), np.array(k.at["b0"]) - k.at["g0"])
    l.press(plane(fr, 1.0).poly([(-0.6, 0.5), (0.6, 0.5), (0.54, -0.45), (-0.54, -0.45)], 0.05), -0.09, 0.09, detail=False)
    l.press(plane(fr, 1.0).rect((0, 0.26), 0.3, 0.04, 0.03), 0.1, 0.04, paint="void")
    for e in ("", "'"):
        for n in (("a", 0.46, "c", 0.4, "n", 0.14), ("d", 0.7, "m", 0.2, "c", 0.1), ("f", 0.62, "b", 0.22, "e", 0.16)):
            n = [x + e if isinstance(x, str) else x for x in n]
            stud(p, l, s, m(*n), 0.13)
    for x in (1, -1):
        g = Frame(KNEE + HINGE + (x * 1.72, -0.86, 0.02), (x, -0.08, 0))
        d = p.layer(drum(g, 0.74, -0.8, 0.46, taper=0.1), "coat3", 0.05)
        d.press(plane(g, 1).disc((0, 0), 0.5).ring(0.035), 0.08)
        d.press(plane(g, 1).rect((0, 0), 0.3, 0.06, 0.05, 40), 0.1, 0.05, paint="void")
    return p


# ---------------------------------------------------------------- shins
front_ = lambda x, t, g: F.shin.on(t, x, g, 0.7)


def greave(side):
    """The long split shin guard: two rails with a dark slot between them, arms flared under the knee, side lobes, a joined foot."""
    p = Part("greave", (1.8, -4.6, -22.4), (12.2, 8, -9), 0.036, {"lowerleg_L": 1})
    s = F.shin
    # the dark strip in the slot
    v, f = twin({"a0": (0, 3.85, 0.42), "a": (17, 3.85, 0.4), "b0": (0, 4.6, 0.52), "b": (18, 4.6, 0.5), "c0": (0, 7.4, 0.48), "c": (18, 7.4, 0.46), "d0": (0, 11.2, 0.42), "d": (16, 11.2, 0.4)}, ["a0 a b b0", "b0 b c c0", "c0 c d d0"], front_)
    l = plate(p, shield(s, 7, v, f, 0.4), "rubber", None, bevel=0.06, pad=B, inset=0.1)
    for t in (5.3, 5.9, 7.0):
        o = l.on(s.axis(t) + s.ray(0) * 6, -s.ray(0), -s.w)
        l.press(plane(o, 0.8).rect((0, 0), 0.6, 0.05, 0.03), 0.12, 0.07, detail=False)
    g = s.frame(6.45, 0, 0.52, 0.7)
    k = p.layer(box(g, 0.32, 0.42, 0.22, 0.08), "metal", 0.05)
    k.press(plane(g, 1).rect((0, 0), 0.18, 0.05, 0.03), 0.1, 0.05, paint="void")
    # guard
    v, f = twin({
        "i1": (11, 3.7, 1.1), "i0": (22, 3.2, 1.14), "i2": (10.5, 5.2, 1.02), "i3": (10, 7.3, 1.0), "i4": (9.5, 9.0, 0.95), "i5": (9, 10.85, 0.9), "c5": (0, 10.85, 0.92), "c6": (0, 12.15, 1.0),
        "p1": (46, 2.75, 1.22), "p2": (66, 2.55, 1.24), "pb": (82, 2.85, 1.24), "p3": (84, 3.5, 1.22), "w": (50, 4.25, 1.12), "j2": (33, 5.2, 1.08), "j3": (32, 7.3, 1.05), "k4": (33, 9.0, 0.82), "k5": (31, 10.7, 0.78),
        "l1": (68, 4.55, 1.12), "l2": (97, 5.5, 0.85), "l3": (99, 7.0, 0.82), "l4": (58, 8.1, 0.8),
        "q1": (80, 11.35, 0.78), "q2": (82, 12.45, 0.78), "q3": (58, 13.0, 0.88), "q0": (72, 13.0, 0.84), "q4": (31, 12.2, 0.98)},
        ["i1 i0 p1 p2 pb p3 w", "i1 w j2 i2", "i2 j2 j3 i3", "i3 j3 l4 k4 i4", "i4 k4 k5 i5", "w l1 l2 j2", "j2 l2 l3 j3", "j3 l3 l4", "c5 i5 k5 q4 c6", "k5 q1 q2 q0 q3 q4"], front_)
    c = shield(s, 7, v, f, 0.52)
    k = c.cage
    l = plate(p, c, "coat", (0.17, 0.13), ("i1 w", "i1' w'", "w j2 j3 l4", "w' j2' j3' l4'", "k5 q4", "k5' q4'", "i5 q4", "i5' q4'"), pad=B, inset=0.28, bevel=0.045)
    if side == "L":  # the outer rail has a name of its own ("mark", tan like the rest), so that a preset can paint one shin orange
        l.paint(Field(lambda *q: -s._polar(*q)[2]) & Field(lambda *q: s._polar(*q)[0] - 10.78), "mark")
        l.paint(k.panel("w l1 l2 l3 l4 j3 j2", 0.0, 0.9)[0], "coat")
    for e in ("", "'"):
        for n, r in ((("pb", 0.4, "p1", 0.32, "w", 0.28), 0.2), (("l2", 0.8, "j2", 0.2), 0.19), (("l3", 0.8, "j3", 0.2), 0.19), (("q1", 0.56, "q4", 0.3, "k5", 0.14), 0.17), (("q3", 0.5, "q2", 0.3, "q4", 0.2), 0.17), (("c6", 0.4, "q4", 0.5, "i5", 0.1), 0.13)):
            stud(p, l, s, k.mix(*[x + e if isinstance(x, str) and x != "c6" else x for x in n]), r)
        for n in (("i1", 0.68, "w", 0.32), ("i2", 0.6, "j3", 0.4), ("i3", 0.75, "j3", 0.25), ("i4", 0.6, "k4", 0.4), ("i5", 0.7, "k4", 0.3), ("l4", 0.6, "j3", 0.25, "k4", 0.15)):
            fr = l.on(k.mix(*[x + e if isinstance(x, str) else x for x in n]), -s.ray(0))
            l.press(plane(fr, 0.4).disc((0, 0), 0.075), 0.1, 0.04, paint="void")
    return p


def calf(side):
    """The two straps that hold the shin guard, a buckle outside on the upper one and a slide on the lower."""
    p = Part("calf", (2.2, -4, -22), (12.6, 8.6, -9), 0.036, {"lowerleg_L": 1})
    s = F.shin
    for t, w, a0, a1, tilt in ((3.65, 1.25, 56, 304, 0.0), (11.95, 1.12, 66, 294, 0.0)):
        a = np.arange(a0, a1 + 1, 7.75)
        top = 0.55 + 0.35 * np.abs(np.cos(np.radians(a / 1.0))) * (np.cos(np.radians(a)) > 0)
        f = rows(s, [t - w / 2, t + w / 2], a, np.array([top + 0.02, top + 0.02]), 0.28, 0.9)
        l = p.layer(f, "rubber", 0.045)
        for k in (t - w / 2 + 0.16, t + w / 2 - 0.16):
            l.press(polyseg([s.on(k, x, g, 0.9) for x, g in zip(a, top)], 0.028), 0.06, 0.05)
    on = lambda t, x, g: Frame(s.on(t, x, g, 0.9), s.ray(x), np.cross(s.w, s.ray(x)))
    release(p, on(3.65, 128, 0.62), 0.74, 0.66)
    k = p.layer(box(on(3.65, 152, 0.58), 0.7, 0.42, 0.14, 0.06), "nylon", 0.045)
    k.press(plane(on(3.65, 152, 0.58), 1).rect((0, 0), 0.55, 0.28, 0.05).ring(0.02), 0.05, 0.05)
    slide(p, on(3.65, 236, 0.62), 0.76, 0.42)
    slide(p, on(11.95, 118, 0.62), 0.7, 0.42)
    release(p, on(11.95, 238, 0.62), 0.66, 0.5)
    return p


# ---------------------------------------------------------------- boots
ANKLE = F.at("foot_L")
_d = F.at("toe_L") - ANKLE
_d[2] = 0
SHOE = Frame((ANKLE[0], ANKLE[1], -27.7), _d, (0, 0, 1))  # v inwards, u up, w ahead
FLEX = 5.0  # the ball of the foot, where the toe half turns


def loop(points, n=6):
    """A closed smooth outline through points."""
    p = [tuple(q) for q in points]
    k = len(p)
    q = curve(p[-3:] + p + p[:3], n)
    return q[3 * n : (3 + k) * n]


# the shoe without its sole, seen from the side (ahead, up) and from above (inwards, ahead)
SIDE = [(-2.0, 0.3), (-2.3, 1.2), (-2.42, 2.3), (-2.3, 3.4), (-2.05, 4.5), (-1.9, 6.0), (-1.9, 8.0), (2.25, 8.0), (2.35, 6.9), (2.65, 6.1), (3.15, 5.42), (3.9, 4.7), (4.8, 3.95), (5.7, 3.3), (6.7, 2.95), (7.6, 2.72), (8.25, 2.25), (8.5, 1.5), (8.4, 0.3)]
SIDE = np.vstack([curve(SIDE[:7], 6), curve(SIDE[7:], 6)])
PLAN = loop([(0.05, -2.4), (0.95, -2.2), (1.5, -1.5), (1.62, -0.3), (1.62, 1.2), (1.75, 2.8), (2.05, 4.4), (2.2, 5.8), (2.02, 7.1), (1.4, 8.05), (0.35, 8.5), (-0.75, 8.3), (-1.65, 7.4), (-2.1, 5.9), (-2.05, 4.4), (-1.8, 2.8), (-1.64, 1.2), (-1.6, -0.3), (-1.45, -1.5), (-0.9, -2.2)])


def last(grow=0.0, round_=1.35):
    """The shoe's outer shape: its side view crossed with its plan, the corner between them rounded, narrower upwards."""
    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = SHOE.local(x, y, z)
        k = 1 + 0.065 * cp.clip(u - 1.6, 0, 3.6) + 0.13 * cp.clip(u - 4.3, 0, 2.2)
        a = SCULPT._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = SCULPT._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        return cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r - grow

    return Field(fn)


def instep(v, w, lift=0.0):
    """The point on top of the shoe at v, w."""
    u = np.linspace(7.5, 1.0, 500)
    q = np.array([SHOE.point(v, k, w) for k in u], "f4")
    d = cp.asnumpy(last().fn(*[cp.asarray(q[:, i]) for i in range(3)]))
    i = np.nonzero(d < 0)[0][0]
    return np.array(SHOE.point(v, u[i] + lift, w))


def beside(s, u, w, lift=0.0):
    """The point on the side of the shoe (s 1 inwards, -1 outwards) at height u."""
    v = np.linspace(3.2, 0.2, 400)
    q = np.array([SHOE.point(0.05 + s * k, u, w) for k in v], "f4")
    d = cp.asnumpy(last().fn(*[cp.asarray(q[:, i]) for i in range(3)]))
    return np.array(SHOE.point(0.05 + s * (v[np.nonzero(d < 0)[0][0]] + lift), u, w))


COLLAR = [(3.4, 5.72), (2.3, 5.62), (1.75, 5.2), (1.1, 4.72), (0.35, 4.45), (-0.35, 4.6), (-0.95, 5.1), (-1.45, 5.5), (-4, 5.55)]  # upper edge, front to back


def boot(front_half):
    """Trail shoe: dark mesh under grey stitched panels, laces and an instep strap, an olive heel cup, a dark lugged sole.

    Two halves that meet at the ball of the foot, one for the foot bone and one for the toes; the toe half slides inside.
    """
    def make(side):
        p = Part("toe" if front_half else "boot", (3.5, -8.8, -28.2), (15.5, 7.5, -20.4 if not front_half else -23), 0.038, {("toe_L" if front_half else "foot_L"): 1})
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        near = lambda half: Field(lambda *q: cp.abs(SHOE.local(*q)[0] - 0.05) - half)
        rim = pl.poly(PLAN)
        cut = ahead(4.55) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0  # the sliding part of the toe half is a size smaller
        # sole: dark core, layered midsole with a grey line
        core = [(-2.5, 0.42), (-1.9, 0.14), (1.0, 0.14), (1.3, 0.5), (2.2, 0.5), (2.5, 0.14), (6.6, 0.14), (7.7, 0.26), (8.5, 0.6), (8.7, 1.0), (-2.5, 1.2)]
        l = p.layer(rim.grow(0.02 + thin) & sv.poly(core) & cut, "rubber", 0.05)
        top_ = [(-4, 1.98), (-0.6, 1.92), (0.8, 1.86), (1.7, 1.66), (2.7, 1.3), (3.7, 1.18), (4.6, 1.3), (5.5, 1.14), (6.8, 1.12), (8.2, 1.3), (10, 1.5)]
        low = [(10, 0.62), (7.8, 0.5), (6.6, 0.42), (2.6, 0.42), (2.1, 0.72), (1.3, 0.72), (0.9, 0.42), (-4, 0.46)]
        l = p.layer(rim.grow(0.2 + thin) & sv.poly(top_ + low) & cut, "rubber", 0.05)
        strip = lambda pts, r: sv.line(pts, r)
        ridge = [(w, u - 0.09) for w, u in top_]
        l.press(strip(ridge, 0.075), -0.07, 0.06, paint="coat2")
        l.press(strip([(w, u - 0.36) for w, u in top_], 0.035), 0.1, 0.07)
        tan_ = [(-4, 1.12), (-1.4, 1.02), (-0.4, 1.12), (0.5, 0.95)] if not front_half else [(4.4, 0.78), (5.6, 0.7), (6.8, 0.72), (8.2, 0.9), (10, 1.0)]
        l.press(strip(tan_, 0.085), -0.06, 0.05, paint="coat2")
        if not front_half:
            l.press(strip([(2.4, 0.86), (3.4, 0.72), (4.4, 0.8), (5.4, 0.7)], 0.085), -0.06, 0.05, paint="coat2")
        # lugs: blocks round the edge, all of the sole's dark rubber
        for i, (a, b, u) in enumerate([(5.24, 5.8, 0.52), (6.16, 6.76, 0.54), (7.12, 7.7, 0.62)] if front_half else [(4.1, 4.74, 0.52), (3.08, 3.7, 0.5), (2.14, 2.7, 0.46), (0.24, 0.98, 0.62), (-0.84, -0.14, 0.62), (-1.98, -1.22, 0.7)]):
            k = 0.05
            q = sv.poly([(a, 0.0), (a - k, u * 0.6), (a + 0.08, u), (b - 0.08, u), (b + k, u * 0.6), (b, 0.0)])
            c = p.layer(rim.grow(0.32 + thin) & q - rim.grow(-0.7), "rubber", 0.05)
            c.press(sv.rect(((a + b) / 2, 0.2), 0.04, 0.2, 0.02), 0.09, 0.05)
        # upper: mesh
        edge = sv.poly([(-4, 0.9), (10, 0.7), (10, 9), (3.7, 9)] + COLLAR)
        l = p.layer(last(thin) & edge & cut & rim.grow(0.1 + thin if front_half else 0.3), "suit", 0.06)
        if front_half:
            cap = [(5.42, 0.9), (5.5, 1.45), (5.75, 1.9), (6.4, 2.08), (7.1, 2.12), (7.45, 2.5), (7.5, 5), (12, 5), (12, 0.9)]
            c = p.layer(last(0.12) & sv.poly(cap) & rim.grow(0.2), "coat2", 0.07)
            c.press(~sv.poly(cap).grow(-0.1), 0.05, 0.08)
            c.press(sv.line([(5.72, 0.9), (5.78, 1.4), (5.98, 1.72), (6.5, 1.86), (7.25, 1.9), (7.68, 2.4), (7.72, 5)], 0.022), 0.05, 0.05)
            # the strip over the toes, and the overlay that runs back to the laces
            c = p.layer(last(0.09) & (near(0.42) | sv.poly([(4, 1.0), (5.55, 1.0), (5.3, 1.95), (4, 2.35)])) & behind(7.6) & cut, "coat2", 0.05)
            c.press(near(0.3).ring(0.02) & Field(lambda *q: 2.2 - SHOE.local(*q)[1]), 0.05, 0.05)
            shape = [(8.02, 1.62), (7.75, 0.8), (7.5, 0.1), (10, 0.1), (10, 1.7)]
            face_ = [(-0.62, 0.1), (-0.58, 0.8), (-0.34, 1.36), (0.44, 1.36), (0.68, 0.8), (0.72, 0.1)]
            c = p.layer(rim.grow(0.24) & sv.poly(shape, 0.16) & fv.poly(face_, 0.12) - rim.grow(-0.5), "rubber", 0.12)
            c.press(~(fv.poly(face_).grow(-0.12)), 0.07, 0.1)
            for u in (0.55, 0.85, 1.15):
                c.press(fv.rect((0.05, u), 0.42, 0.045, 0.03), 0.1, 0.05)
            for s in (-1, 1):
                w = 7.62
                q = fv.poly([(0.05 + s * 1.12, 0), (0.05 + s * 1.08, 0.62), (0.05 + s * 1.65, 0.62), (0.05 + s * 1.78, 0)])
                p.layer(rim.grow(0.3) & q & ahead(7.4) & sv.poly([(6, 0.02), (6, 0.66), (10, 0.7), (10, 0.02)]) - rim.grow(-0.6), "rubber", 0.05)
            return p
        # grey panels from the sole up to the laces, with windows on the mesh
        lace = near(0.86) & Field(lambda *q: 3.0 - SHOE.local(*q)[1])
        quarter = [(6, 0.9), (6, 1.9), (5.0, 2.1), (4.55, 2.6), (4.7, 3.3), (5.4, 3.4), (5.4, 4.4), (4.0, 5.8), (3.4, 6.4), (2.5, 5.3), (1.9, 4.5), (1.35, 3.7), (1.2, 2.9), (1.45, 1.9), (1.7, 0.9)]
        w1 = [(4.1, 2.0), (4.05, 2.85), (2.75, 3.1), (2.45, 2.55), (2.6, 2.0)]
        w2 = [(3.95, 3.3), (3.9, 3.75), (3.25, 4.1), (2.75, 3.65), (2.9, 3.4)]
        q = sv.poly(quarter) - sv.poly(w1, 0.05) - sv.poly(w2, 0.05)
        c = p.layer(last(0.11) & q & cut & edge & rim.grow(0.4) - lace, "coat2", 0.06)
        c.press(~sv.poly(quarter).grow(-0.1) | sv.poly(w1).grow(0.13) | sv.poly(w2).grow(0.1), 0.045, 0.07)
        c.press(sv.poly(quarter).grow(-0.17).ring(0.02), 0.045, 0.05)
        c.press(sv.line([(4.35, 1.0), (4.3, 2.0), (4.35, 2.9), (4.6, 3.6)], 0.028), 0.07, 0.06)
        c.press(sv.line([(2.35, 1.0), (2.2, 2.4), (2.5, 3.3), (3.3, 4.6)], 0.028), 0.07, 0.06)
        c.press(sv.line([(5, 1.72), (3.4, 1.72), (1.4, 2.35)], 0.022), 0.05, 0.05)
        # heel cup and the collar behind the ankle
        cup = [(-4, 1.6), (0.62, 1.7), (0.05, 2.8), (-0.35, 3.5), (-1.0, 3.9), (-1.8, 4.25), (-4, 4.3)]
        c = p.layer(last(0.17) & sv.poly(cup) & rim.grow(0.3), "nylon", 0.07)
        c.press(~sv.poly(cup).grow(-0.1), 0.06, 0.08)
        c.press(sv.poly(cup).grow(-0.2).ring(0.022), 0.05, 0.05)
        c.press(sv.poly([(-1.5, 2.2), (-0.62, 2.2), (-0.98, 3.2), (-1.62, 3.5)], 0.08), -0.07, 0.09)
        c.press(sv.line([(-1.42, 2.5), (-0.98, 2.95)], 0.05), 0.07, 0.05, paint="void")
        c.press(fv.poly([(-0.6, 1.5), (-0.42, 3.3), (0.52, 3.3), (0.7, 1.5)]).ring(0.03) & behind(-1.6), 0.07, 0.06)
        c.press(fv.poly([(-0.32, 3.5), (0.42, 3.5), (0.3, 3.74), (-0.2, 3.74)]) & behind(-1.4), 0.09, 0.05, paint="void")
        back_ = [(-4, 4.2), (-1.7, 4.15), (-0.85, 3.72), (-0.2, 3.3), (0.4, 3.6), (0.5, 4.3), (0.35, 4.5), (-0.35, 4.62), (-0.95, 5.1), (-1.45, 5.5), (-4, 5.55)]
        c = p.layer(last(0.1) & sv.poly(back_) & edge & rim.grow(0.3), "coat2", 0.06)
        c.press(sv.poly(back_).grow(-0.16).ring(0.022), 0.045, 0.05)
        c.press(sv.line([(-0.72, 3.6), (-0.8, 5.0)], 0.028), 0.07, 0.06)
        # the padded collar: a fat roll along the opening that closes in to a fifth of a unit off the ankle's cloth
        ankle = B.near(p.lo, p.hi)
        roll = sv.line(COLLAR, 0.3) & behind(3.1)
        c = p.layer(last(0.17) & roll & ~ankle.grow(0.52), "suit", 0.16)
        c.press(sv.line([(w, u - 0.27) for w, u in COLLAR], 0.03) & ~last(0.0), 0.08, 0.07)
        # tongue in soft bands under the laces
        t = p.layer(last(0.1) & near(0.84) & sv.poly([(5.05, 2.0), (5.05, 9), (2.8, 9), (2.8, 4.0)]) & edge & cut, "coat2", 0.06)
        for k in np.arange(3.3, 5.1, 0.34):
            t.press(sv.line([(k - 0.6, 7), (k + 0.5, 2.2)], 0.045), 0.1, 0.12)
        for w in np.linspace(3.55, 4.95, 5):
            a, b = [instep(0.05 + s * 0.95, w, 0.14) for s in (1, -1)]
            m1, m2 = [instep(0.05 + s * 0.4, w + 0.12 * s, 0.2) for s in (1, -1)]
            p.layer(tube(curve([a, m1, m2, b], 5), 0.085), "rubber", 0.0)
            for q in (a, b):
                s = 1 if q is a else -1
                e = Frame(q - SHOE.u * 0.03, SHOE.u + SHOE.v * s * 0.9 + SHOE.w * 0.4, SHOE.v)
                o = p.layer(box(e, 0.1, 0.17, 0.1, 0.04), "steel", 0.02)
        # instep strap with its buckle outside
        lay = [(3.62, 4.9), (2.62, 5.95), (1.3, 4.95), (0.55, 4.25), (1.0, 3.2), (1.9, 3.72), (2.65, 4.4)]
        c = p.layer(last(0.26) & sv.poly(lay) & rim.grow(0.5), "rubber", 0.06)
        c.press(sv.poly(lay).grow(-0.16).ring(0.028), 0.06, 0.06)
        for s in (-1, 1):
            g = Frame(beside(s, 4.3, 1.55, 0.26), SHOE.v * s + SHOE.u * 0.3, SHOE.u * 0.8 + SHOE.w * 0.75)
            if s < 0:
                m = p.layer(box(g, 0.62, 0.55, 0.2, 0.08), "metal", 0.05)
                m.press(plane(g, 1.2).rect((0, 0), 0.42, 0.36, 0.05).ring(0.035), 0.09, 0.06)
                m.press(plane(g, 1.2).rect((0, 0), 0.24, 0.05, 0.04), 0.1, 0.05, paint="void")
        # pull loop behind
        q = curve([SHOE.point(0.05, u, w) for w, u in ((-1.75, 4.5), (-2.12, 5.2), (-2.42, 6.0), (-2.36, 6.42), (-2.1, 6.45), (-1.92, 6.0), (-1.7, 5.4))], 5)
        webbing(p, q, SHOE.v, 0.42, 0.16, "rubber", stitch=0.08)
        return p
    return make


def gaiter(side):
    """The gathered end of the trouser leg between the shin guard and the shoe; upper half goes with the shin, lower with the foot."""
    p = Part("gaiter", (3.4, -3.6, -26.5), (13.2, 8.2, -18), 0.038, ["run", (8, 3.5, -20.2), (0, 0, -1), 0.0, 2.4, {"lowerleg_L": 1}, {"foot_L": 1}])
    skin = B.near(p.lo, p.hi)
    zone = Field(lambda x, y, z: cp.maximum(z + 18.6, -25.5 - z))
    s = F.shin

    def puff(x, y, z):
        """A knitted cuff: six thick ribs with narrow valleys, squeezed a little closer in front, where the foot bends up."""
        x, y, z = cp.broadcast_arrays(x, y, z)
        t, f, o = s._polar(x, y, z)
        a = cp.arctan2(o, f)
        k = (t - 12.2 + 0.1 * cp.cos(a) + 0.05 * cp.cos(2 * a - 0.7)) / 0.54
        k = cp.abs(2 * (k - cp.floor(k)) - 1)
        out = 0.24 + 0.34 * (1 - k ** 3.2) * cp.clip((t - 11.9) / 0.4, 0, 1)
        return out

    f = Field(lambda x, y, z: skin.fn(x, y, z) - puff(x, y, z), p.lo, p.hi)
    over = ~seen(SHOE, "w", "u").poly([(-6, -3), (9, -3), (9, 6.2)] + [(w, u + 0.12) for w, u in COLLAR] + [(-6, 5.9)])
    l = p.layer(f & zone & (last(-0.14) | over), "suit", 0.1)
    return p


# ---------------------------------------------------------------- the field garment
def suit():
    """Heavy canvas overalls: charcoal cloth with olive panels, sewn and gathered, ribbed behind the knees."""
    from suit import Cloth, around, inside, ramp

    stroke = lambda chart, pts, r=0.0: chart.line(pts, r)

    c = Cloth("suit")
    sew = c.seam
    # the atlas has 48 points to a unit: a joint steeper than this shows as a jagged bright line
    c.seam = lambda line, depth=0.07, width=0.045, along=None, within=None: sew(line, min(depth, 0.075), max(width, 0.07) if depth > 0.06 else max(width, 0.05), along, within, off=0.18)
    U, A, T, S, X = F.upper, F.fore, F.thigh, F.shin, F.torso
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    trunk = Field(lambda x, y, z: 9.2 - z) - arm
    leg = Field(lambda x, y, z: z - 9.2)

    def gather(field, coord, amp, across, seed, **k):
        """Large folds that move the cloth itself, not only its shading."""
        t = Cloth()
        t.folds(field, coord, amp, across, seed=seed, **k)
        op = t.ops[0]
        c.shapes.append(lambda p, h: op(p, h, None)[0])

    def pull(limb, points, amp, width, on=0.8, fine=False):
        """One fold drawn by hand: a ridge along points (angle, station) with a hollow on either side, strongest near its start."""
        q = curve(np.array([p if len(p) == 3 else limb.on(p[1], p[0], 0.2, on) for p in points], float), 4)
        run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1))]
        a, b, at = g32(q[:-1]), g32(q[1:]), g32(run / run[-1])
        d = b - a
        size = (d * d).sum(1)
        lo, hi = q.min(0) - 3.2 * width, q.max(0) + 3.2 * width

        def lift(p, h):
            near = cp.nonzero((p[0] > lo[0]) & (p[0] < hi[0]) & (p[1] > lo[1]) & (p[1] < hi[1]) & (p[2] > lo[2]) & (p[2] < hi[2]))
            if not len(near[0]):
                return h
            v = cp.stack([k[near] for k in p], -1)[:, None] - a[None]
            t = cp.clip((v * d[None]).sum(2) / size[None], 0, 1)
            e = ((v - t[:, :, None] * d[None]) ** 2).sum(2)
            i = e.argmin(1)
            j = cp.arange(len(i))
            e, s = cp.sqrt(e[j, i]) / width, at[i] + t[j, i] * (at[i + 1] - at[i])
            k = cp.minimum(s / 0.24, 1) * cp.minimum((1 - s) / 0.55, 1)
            k = k * k * (3 - 2 * k)
            # drawn cloth is narrow where it hangs and flattens out towards the loose end
            e = e / (0.75 + 0.5 * s)
            h = h.copy()
            h[near] += amp * k * (cp.exp(-(e ** 1.6) * 1.2) - 0.42 * cp.exp(-(((e - 1.75) / 0.75) ** 2)))
            return h

        if fine:
            c.ops.append(lambda p, h, m: (lift(p, h), m))
        else:
            c.shapes.append(lift)

    def calm(field, wall, share=1.0):
        """Cloth held flat, by a guard or by its own weight."""
        k = lambda p: 1 - share * ramp(field(*p), wall)
        c.shapes.append(lambda p, h: h * k(p))
        c.ops.append(lambda p, h, m: (h * k(p), m))

    # the cut: loose where no plate or strap lies on it
    c.bulk(arm & around(U, 7.6, U.length + 0.6), 0.34, 1.4)
    c.bulk(arm & around(A, -0.6, 2.4), 0.3, 1.2)
    c.bulk(arm & around(U, 2.6, 8) & U.sector(170, 370), 0.24, 1.4)
    # the cloth spans the seat: the middle is filled up to the height of either side, no further, and fades out towards the belt
    span = lambda p: cp.interp(cp.ascontiguousarray(p[2]), g32([3.0, 4.5, 6.0, 7.6, 8.4, 9.1, 10.2]), g32([0, 0.35, 0.55, 0.55, 0.4, 0.2, 0])) * cp.exp(-((p[0] / 0.42) ** 2)) * ramp(1.5 - p[1], 1.0)
    c.shapes.append(lambda p, h: h + span(p))
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(2.2 - z, z - 8.0), 0.5 - y)) - arm, 0.22, 2.5)
    c.bulk(leg & around(T, 9.4, 14.6), 0.22, 1.9)
    c.bulk(leg & around(S, 0.6, 3.6), 0.4, 0.9)  # a padded sleeve between the knee and the shin guard
    c.bulk(leg & around(S, 4.9, 10.9) & S.sector(75, 285), 0.36, 1.2)
    c.bulk(leg & around(S, 8.2, 10.6) & S.sector(-32, 32), 0.38, 0.6)  # and close behind the blade
    c.bulk(leg & around(S, 5.0, 7.4) & S.sector(66, 112), -0.2, 0.7)  # room for the side lobe of the guard
    c.bulk(trunk & Field(lambda x, y, z: cp.maximum(z - 18.6, 15.1 - z)), 0.24, 1.2)
    c.bulk(Field(lambda x, y, z: z + 22.6), -0.32, 1.4)  # the foot stays inside the shoe
    slant = lambda x, y, z: (z * 0.83 + cp.abs(x) * 0.56, y, cp.abs(x) * 0.83 - z * 0.56)
    gather(arm & around(U, 6.8, 13), U.coil(-0.4), 0.34, 1.7, 14)
    gather(arm & around(A, 0.6, 3.2), A.coil(0.5), 0.26, 1.6, 15)
    gather(leg & around(S, 7.0, 11.3) & S.sector(60, 300), S.coil(0.4), 0.3, 1.7, 17)
    gather(trunk & Field(lambda x, y, z: cp.maximum(z - 19.5, 14.7 - z)), slant, 0.26, 1.7, 18)
    # creases
    c.folds(arm & around(U, -9, 3.0), U.coil(0.5), 0.26, 1.2, seed=3)
    c.folds(arm & around(U, 6.5, 13), U.coil(-0.4), 0.3, 0.95, seed=4)
    c.folds(arm & around(A, 0.6, 9), A.coil(0.5), 0.24, 1.0, seed=5)
    c.folds(leg & around(S, 3.5, 18), S.coil(0.35), 0.24, 1.05, seed=8)
    c.folds(trunk & Field(lambda x, y, z: cp.maximum(z - 22, 13.4 - z)), slant, 0.26, 1.1, seed=9)
    # the sleeve lies flat under the elbow cap and under the forearm guard, and is loose between them and inside the bend
    calm((U.sector(38, 170) & around(U, 9.9, U.length + 1.2)) | (A.sector(18, 172) & around(A, -0.4, 2.0)) | (inside(A, 3.4, 1.5, 8.6)) | (inside(U, 3.2, 10.6, 12.5)), 1.1, 0.94)
    # trousers: cloth drawn from the crotch over the thigh and from the knee upwards, squeezed behind the knee, quiet between
    for q, amp, w in (
        # from under the strap, down and out over the front of the thigh
        ([(330, 7.3), (350, 8.3), (14, 9.8), (30, 11.4)], 0.34, 0.42),
        ([(292, 6.9), (312, 8.0), (335, 9.7), (352, 11.6)], 0.28, 0.38),
        ([(318, 4.6), (344, 4.9), (12, 5.6), (36, 6.7), (52, 8.0)], 0.30, 0.42),
        ([(286, 8.6), (300, 10.0), (314, 11.8)], 0.18, 0.34),
        # from the crotch up to the hip bone
        ([(1.05, -2.9, 6.6), (2.2, -2.75, 7.6), (3.5, -2.45, 8.9), (4.9, -1.9, 10.3)], 0.26, 0.4),
        ([(1.0, -3.0, 8.0), (2.0, -3.1, 9.1), (3.2, -2.9, 10.4)], 0.16, 0.34),
        # from the sides of the knee upwards and across
        ([(62, 15.6), (44, 14.2), (22, 13.0), (358, 12.2)], 0.24, 0.46),
        ([(300, 15.8), (318, 14.3), (338, 13.2)], 0.2, 0.46),
        ([(78, 15.2), (74, 13.4), (62, 11.4), (50, 9.6)], 0.26, 0.42),
        ([(330, 15.0), (356, 14.5), (24, 14.9)], 0.13, 0.42),
        # under the seat and down the back of the thigh
        ([(236, 5.9), (212, 6.7), (186, 8.0), (164, 9.8)], 0.28, 0.44),
        ([(250, 7.4), (232, 8.8), (214, 10.6)], 0.22, 0.4),
        ([(120, 5.2), (138, 6.6), (152, 8.6)], 0.2, 0.42),
        # squeezed behind the knee: short thick rolls that run out to the sides
        ([(128, 13.9), (152, 13.45), (182, 13.3), (212, 13.5), (238, 14.0)], 0.32, 0.34),
        ([(140, 12.5), (166, 12.25), (196, 12.35), (222, 12.8)], 0.24, 0.34),
        ([(236, 12.9), (252, 12.0), (266, 10.6)], 0.2, 0.34),
        ([(126, 12.9), (112, 11.8), (104, 10.3)], 0.2, 0.36)):
        pull(T, q, amp * 1.35, w)
    # smaller creases beside them
    for q, amp, w in (
        ([(330, 8.0), (350, 9.2), (6, 10.6)], 0.09, 0.2),
        ([(330, 4.9), (354, 5.5), (18, 6.5)], 0.08, 0.2),
        ([(52, 15.3), (34, 14.1), (14, 13.4)], 0.09, 0.18),
        ([(306, 15.4), (322, 14.6), (336, 14.2)], 0.08, 0.17),
        ([(146, 12.95), (178, 12.75), (208, 12.95)], 0.1, 0.17),
        ([(228, 6.8), (206, 7.7), (190, 8.8)], 0.08, 0.2)):
        pull(T, q, amp * 1.35, w, fine=True)
    # hollows of neighbouring folds add up to pits where they meet: no hollow on the thigh goes deeper than this
    def filled(p, h, most=0.1):
        k = ramp((leg & around(T, -3, 16.2))(*p), 0.8)
        return h + k * (cp.where(h < 0, most * cp.tanh(h / most), h) - h)

    c.shapes.append(filled)
    # the drop-leg strap presses the cloth flat under itself
    def pressed(x, y, z):
        t, f, o = T._polar(x, y, z)
        return cp.abs(t - 6.25 + 1.75 * o / cp.sqrt(f * f + o * o + 1e-6)) - 1.1

    calm(leg & around(T, 3, 9.4) & Field(pressed), 0.7, 0.95)
    drift = lambda x, y, z: (z * 0.6 + x * 0.8, y, x * 0.6 - z * 0.8)
    c.folds(leg & around(T, 3, 16), drift, 0.07, 2.6, seed=6)
    # the bare front below the belt is drawn flat over the body
    c.bulk(Field(lambda x, y, z: cp.sqrt((x / 1.7) ** 2 + ((z - 7.6) / 2.4) ** 2) * 1.7 - 1.7) & Field(lambda x, y, z: y + 0.8), -0.3, 1.6)
    ahead, behind = Field(lambda x, y, z: y - 0.6), Field(lambda x, y, z: 1.0 - y)
    fr, re = front(0.4), rear(0.8)
    run = Field(lambda x, y, z: z + 0.3 * cp.abs(x))
    # belly: a charcoal placket between olive panels, slanted pleats at the flank
    olive = fr.poly([(1.72, 21.5), (4.0, 21.5), (3.55, 18.6), (3.1, 16.0), (3.0, 13.0), (1.68, 13.0), (1.62, 16.5)]) & ahead
    c.panel(olive, 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    c.seam(stroke(fr, [(2.45, 21), (2.3, 16.5), (2.35, 13)]), 0.09, 0.05, run, olive.grow(-0.1))
    c.panel(fr.poly([(0.62, 22), (0.62, 13), (-1, 13), (-1, 22)]) & ahead, 0.08, smooth=0.5)
    c.seam(stroke(fr, [(0, 22), (0, 13)]), 0.1, 0.05, run, ahead)
    side_ = Field(lambda x, y, z: cp.maximum(cp.maximum(12.0 - z, z - 21.0), 3.75 + 0.03 * (z - 15.6) ** 2 - x)) - arm
    c.ribs(side_ & Field(lambda x, y, z: cp.abs(y + 0.4) - 2.0), Field(lambda x, y, z: z * 0.86 + x * 0.55), 0.55, 0.17, 0.35, 0.72)
    c.panel(side_ & Field(lambda x, y, z: cp.abs(y - 2.25) - 0.55), 0.1, mat="nylon", smooth=0.4)
    # back: a charcoal middle, olive strips that run up outside the back plate
    olive = re.poly([(1.9, 12.8), (3.55, 12.8), (3.6, 16.8), (4.5, 20.5), (4.7, 27.5), (3.0, 27.5), (2.9, 21), (1.95, 18)]) & behind
    c.panel(olive, 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    c.seam(stroke(re, [(0, 22), (0, 13)]), 0.1, 0.05, run, behind)
    for z in (15.6, 18.4):
        c.seam(stroke(re, [(0, z), (1.95, z - 0.35)]), 0.08, 0.05, Field(lambda x, y, z: x), behind)
    # breast and shoulders: olive under the harness, a stitched yoke
    c.panel((fr.poly([(3.3, 27.6), (5.6, 27.6), (6.2, 23.5), (5.6, 19.6), (3.9, 19.6), (3.7, 23)]) & ahead) - arm, 0.1, mat="nylon", smooth=0.3)
    c.seam(U.ringline(0.2, 0.0), 0.1, 0.05, U.turn(), arm)
    # sleeve: olive strips in front and behind, a leather patch inside, rows of stitches round the cuff of each
    k = U.chart(35)
    c.panel(k.poly([(-1.05, -1.5), (1.1, -1.5), (1.05, 6), (0.85, 8.6), (-0.8, 8.6), (-1.0, 5)]) & arm, 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    k = U.chart(142)
    c.panel(k.poly([(-0.9, -1.5), (0.8, -1.5), (0.7, 6.2), (0.2, 8.4), (-0.6, 7.2)]) & arm, 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    c.panel(U.chart(232).poly([(-1.5, 4.0), (1.5, 4.0), (1.35, 7.8), (0.6, 8.8), (-1.1, 8.3)]) & arm, 0.13, pillow=0.05, mat="suit", smooth=0.5)
    c.seam(U.ray_line(268), 0.1, 0.05, U.along(), arm & around(U, -2, 4))
    c.seam(U.ringline(9.0, 0.06), 0.08, 0.05, U.turn(), arm & U.sector(150, 420))
    c.panel(A.chart(215).poly([(-1.2, 4.55), (1.4, 4.55), (1.4, 6.75), (-1.2, 6.75)]) & arm, 0.1, mat="suit", smooth=0.6)
    c.seam(A.ray_line(290), 0.1, 0.05, A.along(), arm & around(A, 0.5, 8))
    c.seam(A.ray_line(165), 0.1, 0.05, A.along(), arm & around(A, 0.5, 8))
    # neck
    c.ribs(Field(lambda x, y, z: cp.maximum(27.6 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.25 * y), 0.72, 0.17, 0.3, 0.7, "rubber")
    # hips: curved pocket seams in front, a yoke and olive strips round the seat
    c.seam(stroke(fr, curve([(1.9, 12.2), (2.5, 10.6), (3.9, 9.5), (6.2, 9.1)], 8)), 0.1, 0.055, run, ahead)
    c.seam(stroke(fr, curve([(2.2, 12.2), (2.8, 10.9), (4.1, 9.9), (6.2, 9.5)], 8)), 0.05, 0.04, None, ahead)
    # the fly: a covered placket that ends in a rounded point, bartacked, with the seam of the crotch below it
    fly = fr.poly(np.vstack([[(-1, 13.2), (0.62, 13.2), (0.62, 9.4)], curve([(0.6, 9.2), (0.5, 8.75), (0.26, 8.4), (-0.1, 8.3)], 5), [(-1, 8.3)]])) & ahead
    c.panel(fly, 0.1, wall=0.1, smooth=0.6)
    c.seam(stroke(fr, [(0.4, 13), (0.4, 9.45), (0.28, 8.95), (0, 8.75)]), 0.035, 0.04, run, ahead)
    c.seam(stroke(fr, [(0, 8.3), (0, 6.4)]), 0.09, 0.05, run, ahead)
    # the seam down the inside of the leg
    c.seam(T.ray_line(270), 0.1, 0.05, T.along(), leg & around(T, 6.6, 14.2))
    c.seam(S.ray_line(270), 0.09, 0.05, S.along(), leg & around(S, 2.6, 11))
    c.panel(Field(lambda x, y, z: cp.maximum(cp.maximum(9.6 - z, z - 13.6), cp.abs(y + 0.2) - 1.7)) & Field(lambda x, y, z: 4.0 - x) - arm, 0.1, pillow=0.05, mat="nylon", smooth=0.3)
    olive = re.poly(np.vstack([curve([(3.2, 11.0), (4.7, 9.4), (4.5, 7.6), (3.4, 5.4), (2.5, 4.0)], 6), curve([(1.0, 4.0), (2.2, 6.2), (2.9, 8.2), (3.0, 9.6)], 6)])) & behind
    c.panel(olive, 0.12, pillow=0.06, mat="nylon", smooth=0.4)
    yoke = curve([(0.0, 11.75), (1.8, 11.65), (3.2, 11.0), (4.7, 9.4), (5.6, 8.6)], 8)
    c.seam(stroke(re, yoke), 0.11, 0.055, Field(lambda x, y, z: x), behind)
    c.seam(stroke(re, yoke - (0, 0.28)), 0.05, 0.04, None, behind)
    c.seam(stroke(re, [(0, 11.7), (0, 4.0)]), 0.11, 0.055, run, behind)
    for q in ([(2.35, 10.7), (2.3, 8.6), (1.75, 6.4)],):
        c.seam(stroke(re, curve(q, 6)), 0.05, 0.04, run, behind)
    # thighs: the olive wedge inside in front, a leather band across the outside, the olive back
    olive = Field(lambda x, y, z: z - 9.6) & ahead & fr.poly([(3.55, 9.2), (3.95, 7.6), (4.3, 5.6), (4.05, 3.0), (3.7, 0.2), (3.2, -3.4), (2.75, -4.6), (2.35, -3.4), (2.15, 0.2), (2.15, 3.2), (2.45, 5.0), (3.05, 7.4)])
    c.panel(olive, 0.13, pillow=0.06, mat="nylon", smooth=0.3)
    k = T.chart(50)
    lane = leg & stroke(k, curve([(-3.0, 6.4), (-0.9, 8.0), (1.2, 10.2), (3.0, 13.6)], 8), 0.62)
    c.panel(lane, 0.13, pillow=0.05, mat="suit", smooth=0.55)
    c.seam(T.ray_line(88), 0.1, 0.05, T.along(), leg & around(T, 7, 14) - lane)
    c.seam(stroke(k, curve([(-3.6, 2.0), (-1.4, 3.2), (-0.2, 5.4)], 8)), 0.1, 0.05, T.along(), leg)
    k = T.chart(180)
    olive = leg & k.poly([(-3.6, 6.4), (3.8, 6.4), (4.3, 9.0), (3.0, 10.6), (-2.6, 12.4), (-3.8, 9.4)])
    c.panel(olive, 0.13, pillow=0.06, mat="nylon", smooth=0.3)
    c.seam(stroke(k, [(0.3, 12), (0.1, 15)]), 0.09, 0.05, T.along(), leg)
    # knee pit
    c.ribs(leg & T.sector(66, 294) & around(T, 14.3, T.length + 0.2), T.along(), 0.62, 0.3, 0.3, 0.6, "rubber")
    c.ribs(leg & S.sector(66, 294) & around(S, -0.4, 2.5), S.along(), 0.62, 0.3, 0.3, 0.6, "rubber")
    c.ribs(leg & S.sector(-68, 68) & around(S, 1.0, 3.6), S.along(), 0.62, 0.3, 0.3, 0.6, "rubber")
    # a knitted cuff between the shin guard and the shoe
    cuff = leg & around(S, 10.9, 16.0)
    calm(cuff, 0.5, 0.9)
    c.ribs(cuff, S.along(), 0.5, 0.2, 0.3, 0.6)
    # calf
    k = S.chart(180)
    pad_ = leg & k.poly([(-1.7, 4.5), (1.9, 4.5), (2.2, 7.6), (1.5, 9.3), (-1.5, 9.0), (-2.2, 7.2)])
    c.panel(pad_, 0.12, pillow=0.06, smooth=0.4)
    c.seam(stroke(k, [(0, 4.4), (0, 11.4)]), 0.09, 0.05, S.along(), leg)
    c.seam(stroke(k, [(-1.9, 6.6), (0, 7.7), (1.9, 6.6)]), 0.07, 0.05, None, pad_.grow(-0.1))
    c.panel(leg & S.chart(262).poly([(-1.2, 4.4), (0.6, 4.4), (0.9, 7.0), (-0.3, 8.8), (-1.0, 8.4)]), 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    for a in (128, 232):
        c.panel(leg & S.chart(a).poly([(-0.8, 9.3), (0.8, 9.0), (0.6, 12.6), (-0.6, 12.6)]), 0.12, pillow=0.05, mat="nylon", smooth=0.35)
    return dye_hands(c, F, cloth="suit", tips="rubber")


PIECES = {"helmet_hood": helmet_hood, "helmet_mask": helmet_mask, "collar_neck": collar_neck, "collar": collar, "chest": chest, "abdomen_plate": abdomen_plate, "abdomen_placket": abdomen_placket, "back": back, "back_radio": back_radio, "harness": harness, "straps": straps, "belt": belt, "belt_pouches": belt_pouches}
YIELDS = {"Head": ("collar_neck",)}  # a bare head brings its own
SIDED = {"hanger": hanger, "hanger_rear": hanger_rear, "pauldron": pauldron, "pauldron_lame": pauldron_lame, "armband": armband, "elbow": elbow, "elbow_strap": elbow_strap, "bracer": bracer, "bracer_band": bracer_band, "thigh": thigh, "thigh_pouch": thigh_pouch, "thigh_strap": thigh_strap, "poleyn": poleyn, "knee": knee, "greave": greave, "calf": calf, "gaiter": gaiter, "boot": boot(False), "toe": boot(True)}
SIDED |= gloves(B, F, pad="rubber", hard="coat3", stud="steel", trim="coat2")
