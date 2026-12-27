"""Things worn on a bare head (faces.py): gaiter, radio headset, caps, goggles, glasses, sculpted hair.

Every maker takes the Head it has to fit and returns a Part. All of it lies on the helmet's tile, so the names start
with helmet_. Units and axes are the rig's: z up, the face looks along -y, crown at 38.9.
"""

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd
from scipy.interpolate import PchipInterpolator
from scipy.spatial import ConvexHull, cKDTree

from body import Body
from faces import HAIRLINE, LENS, Ready, hair_edge
from forms import *
from sculpt import *
from sculpt import _poly
from suit import noise, ramp

HEAD = {"head": 1}


def skull(head, soft=0.0):
    """The head as a Field: exact near the surface, clipped at -1.5 and 2."""
    key = f"_skull{soft}"
    if not hasattr(head, key):
        a, lo, h = head.distance()
        setattr(head, key, (nd.gaussian_filter(a, soft / h, mode="nearest") if soft else a, g32(lo), h))
    a, lo, h = getattr(head, key)

    def fn(x, y, z):
        q = [(c - lo[k]) / h for k, c in enumerate(cp.broadcast_arrays(x, y, z))]
        c = [cp.clip(v, 0, n - 1) for v, n in zip(q, a.shape)]
        off = h * cp.sqrt(sum((u - v) ** 2 for u, v in zip(q, c)))  # beyond the grid
        return nd.map_coordinates(a, cp.stack(c), order=1, mode="nearest") + off

    return Field(fn, head.distance()[1], head.distance()[1] + np.array(a.shape) * h)


# the throat without the jaw: height, front, side, back
NECK = {
    "male": ((27.6, -1.95, 2.75, 3.0), (28.6, -2.15, 2.5, 2.7), (29.4, -2.45, 2.32, 2.35), (30.2, -2.72, 2.28, 2.05), (31.0, -2.9, 2.38, 1.95), (32.2, -3.0, 2.6, 2.1)),
    "female": ((27.6, -1.75, 2.5, 2.8), (28.6, -2.0, 2.28, 2.5), (29.4, -2.3, 2.12, 2.15), (30.2, -2.6, 2.08, 1.85), (31.0, -2.8, 2.18, 1.8), (32.2, -2.9, 2.45, 2.0)),
}


def throat(sex):
    """(distance from the skin of the neck, angle from the front) of a point, jaw and shoulders left out."""
    t = g32(NECK[sex])

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        q = cp.interp(z.ravel(), t[:, 0], t[:, 1]).reshape(z.shape), cp.interp(z.ravel(), t[:, 0], t[:, 2]).reshape(z.shape), cp.interp(z.ravel(), t[:, 0], t[:, 3]).reshape(z.shape)
        c = (q[0] + q[2]) / 2
        b = (q[2] - q[0]) / 2
        k = cp.sqrt((x / q[1]) ** 2 + ((y - c) / b) ** 2 + 1e-6)
        r = cp.sqrt(x * x + (y - c) ** 2 + 1e-6)
        return (k - 1) * r / k, cp.arctan2(cp.abs(x), -(y - c)), z

    return fn


def gaiter(head, front=29.2, side=30.15, back=30.95, low=27.5, thick=0.26, mat="nylon", name="helmet_gaiter", seed=3, loose=0.0):
    """A knitted tube pushed together round the neck: soft rolls that run round it and a turned-over edge. Behind and at
    the sides it runs out over the shoulders, because some armour leaves a gap there without its own neck piece."""
    p = Part(name, (-4.6, -4.2, 25.9), (4.6, 5.0, back + 0.5), 0.035, ["skin", head.sex])
    at, flesh = throat(head.sex), Body(head.sex).field(0.0, 0.4)
    # how low the jaw comes down over it, by the same angle: the edge stays clear of that, or the jaw cuts through it
    q = head.p[np.unique(head.grid[head.used & (head.kind == "head")])]
    d, a, _ = (cp.asnumpy(v) for v in at(*g32(q).T))
    turn = np.radians(np.arange(0, 181, 4.0))
    out = d > thick + 0.12
    jaw = np.array([q[k, 2].min() if (k := out & (np.abs(a - t) < 0.09) & (q[:, 2] > 29.0)).any() else 40.0 for t in turn])
    jaw = np.minimum.reduce([np.roll(np.pad(jaw, 2, mode="edge"), k)[2:-2] for k in (-1, 0, 1)])
    jaw = g32(np.convolve(np.pad(np.minimum(jaw, 31.2), 2, mode="edge"), np.ones(5) / 5, "valid") - 0.14)

    def top(a):  # height of the edge by the angle from the front
        s = (1 - cp.cos(a)) / 2
        e = front + (side - front) * cp.sin(cp.minimum(a, np.pi / 2)) ** 2 + (back - side) * cp.maximum(2 * s - 1, 0)
        return cp.minimum(e, cp.interp(a.ravel(), g32(turn), jaw).reshape(a.shape))

    def body(x, y, z):
        d, a, z = at(x, y, z)
        e = top(a) + 0.09 * noise(a * 2.2, z * 0, z * 0, seed + 5)
        n = noise(a * 1.1, (e - z) * 0.35, x * 0.25, seed) * 0.55 + 0.12 * noise(a * 3.1, z * 1.3, x * 0.2, seed + 1)
        s = (e - z) / 0.78 + n  # rolls, counted down from the edge
        r = cp.abs(cp.sin(np.pi * s)) ** 0.75
        out = thick + loose * cp.clip((e - z) / 2, 0, 1) + 0.2 * r * cp.clip((e - z) / 0.25, 0, 1)
        shell = cp.maximum(d - out, -d - 0.18)
        q = cp.maximum(shell, cp.maximum(z - e, low - z))
        hem = cp.sqrt((d - thick * 0.75) ** 2 + (z - e + 0.12) ** 2) - 0.2  # the turned edge
        g = flesh(x, y, z)
        rim = cp.interp(a.ravel(), cp.asarray(np.radians([0, 55, 80, 115, 180])), cp.asarray([28.9, 28.3, 27.4, 26.7, 26.2])).reshape(a.shape) + 0.12 * noise(a * 1.6, z * 0, z * 0, seed + 7)
        # further out it dives under whatever armour is worn
        off = 0.33 + 0.05 * noise(a * 3.4, z * 0.5, z * 0, seed + 6) - 0.16 * ramp_up(cp.sqrt(x * x + (y - 0.6) ** 2), 2.7, 3.7)
        cape = cp.maximum(cp.maximum(g - off, 0.02 - g), cp.maximum(rim - z, z - 29.4))
        cape = cp.maximum(cape, cp.sqrt(x * x + (y - 0.6) ** 2) - 4.2)
        q = cp.minimum(q, hem)
        k = cp.clip(0.5 + 0.5 * (q - cape) / 0.35, 0, 1)  # run together softly
        return (q * (1 - k) + cape * k - 0.35 * k * (1 - k)) * 0.8

    l = p.layer(Field(body, p.lo + 0.05, p.hi - 0.05), mat, 0.05)

    def stitch(x, y, z):
        d, a, z = at(x, y, z)
        e = top(a) + 0.09 * noise(a * 2.2, z * 0, z * 0, seed + 5)
        s = a * 2.4 / 0.17
        return cp.maximum(cp.abs(z - e + 0.36) - 0.022, (cp.abs(s - cp.floor(s) - 0.5) - 0.32) * 0.17)

    l.press(Field(stitch, p.lo, p.hi), 0.035, 0.03)
    return p


def over(head, points, gap, soft=0.25):
    """Points pushed out of (or on to) the head until they are gap away from it."""
    f = skull(head, soft)
    p = np.array(points, float)
    for _ in range(25):
        q = [cp.asarray(p[:, k], "f4") for k in range(3)]
        d = cp.asnumpy(f(*q))
        g = np.stack([cp.asnumpy(f(*[c + (0.08 if i == k else 0) for i, c in enumerate(q)]) - f(*[c - (0.08 if i == k else 0) for i, c in enumerate(q)])) for k in range(3)], 1)
        g /= np.maximum(np.linalg.norm(g, axis=1, keepdims=True), 1e-6)
        p -= g * (d - gap)[:, None] * 0.7
    return p


def arch(y, start, off=0.0, wide=3.5, top=39.28, n=21, lean=0.0):
    """Places on a sprung band from the left side at height start over the crown to the right side."""
    c, e = 35.2, 2.35
    out = []
    for a in np.linspace(0, np.pi, 181):
        x, z = np.cos(a), np.sin(a)
        r = (abs(x) ** e + abs(z) ** e) ** (-1 / e)
        out.append((x * r * (wide + off), y + lean * z * r, c + z * r * (top - c + off)))
    out = np.array([q for q in out if q[2] >= start])
    s = np.r_[0, np.cumsum(np.linalg.norm(np.diff(out, axis=0), axis=1))]
    return np.stack([np.interp(np.linspace(0, s[-1], n), s, out[:, k]) for k in range(3)], 1)


CUP = (2.92, -0.35, 33.55)


def _boom(f):
    """The microphone's arm, from the cup's Frame to the corner of the mouth."""
    s = f.point(-0.75, -0.72, 0.7)
    return s, curve([s + f.w * 0.25, (3.6, -2.1, 32.1), (3.1, -3.6, 31.4), (2.4, -4.75, 31.05), (1.8, -5.2, 30.98)], 10)


def wires(head, mic=True, name="helmet_wires", cup=CUP, hair=0.0):
    """What is thin on the headset: two steel wires from each cup up into the sleeves on the band, clear of the hair, and
    the microphone's arm."""
    g = Rods(head, name)
    c = np.array(cup, float)
    f = Frame(c, (1, -0.02, 0.05), (0, 0.10, 1))
    top = arch(c[1], 36.2, -0.1)[0]
    for s in (-0.42, 0.42):
        pin = f.point(s * 1.5, 0.55, 1.0)
        ahead = np.sign(pin[1] - c[1])
        w = np.array([pin, f.point(s * 1.5, 1.15, 1.0), top + (0.12, ahead * 0.36, -0.75), top + (0.02, ahead * 0.34, 0.1)])
        free = over(head, w, 0.16 + hair, 0.1)
        w[1:3, 0] = np.maximum(w[1:3, 0], free[1:3, 0])
        for x in (-1, 1):
            g.rod(curve(w, 6) * (x, 1, 1), (x, 0, 0), 0.062, mat="steel", sides=12)
    if mic:
        _, q = _boom(f)
        g.rod(q[::2], (1, -0.5, 0), 0.058, mat="rubber", sides=12)
        for k in (0.12, 0.30):  # two clips that carry its lead
            i = int(k * (len(q) - 1))
            d = q[i + 1] - q[i]
            g.rod(q[i] + d / np.linalg.norm(d) * np.linspace(-0.07, 0.07, 3)[:, None], (1, -0.5, 0), 0.085, mat="metal", sides=12)
    return g


def headset(head, shell="coat", mic=True, name="helmet_headset", band=0.42, cup=CUP):
    """Tactical ear defenders: padded cups that cover the ears, a sprung band over the crown, a foam microphone. They hang
    together by wires()."""
    p = Part(name, (-5.0, -6.6, 30.5), (5.0, 2.0, 39.9), 0.035, HEAD)
    c = np.array(cup, float)
    f = Frame(c, (1, -0.02, 0.05), (0, 0.10, 1))
    g = Frame(c, (1, -0.02, 0.05), (0, 0.10, 1))
    pl = plane(f, 6)
    shape = [(-0.74, -1.12), (0.74, -1.12), (1.0, -0.78), (1.02, 0.72), (0.66, 1.2), (-0.66, 1.2), (-1.02, 0.72), (-1.0, -0.78)]
    big = lambda k: [(a * k, b * k) for a, b in shape]
    # cushion: a fat ring that sits on the head round the ear
    pad = slab(f, big(1.0), -0.75, 0.42, 0.3) - skull(head).grow(-0.12)
    p.layer(pad.sym(), "leather", 0.12)
    # shell: a stepped cup with a dished face
    a = p.layer((slab(f, big(0.93), 0.34, 0.8, 0.16) | slab(f, big(0.74), 0.6, 1.02, 0.14)).sym(), shell, 0.05)
    a.press(pl.poly(big(0.6), 0.1).sym(), 0.07, 0.05, detail=False)
    a.press(pl.poly(big(0.83), 0.1).ring(0.022).sym(), 0.05, 0.04)
    a.press(pl.line([(-0.36, 0.02), (0.36, 0.02)], 0.055).sym(), 0.1, 0.04, paint="void")
    a.press(pl.line([(-0.36, -0.2), (0.36, -0.2)], 0.055).sym(), 0.1, 0.04, paint="void")
    a.press(pl.line([(-0.36, -0.42), (0.36, -0.42)], 0.055).sym(), 0.1, 0.04, paint="void")
    a.paint(pl.rect((0, 0.42), 0.3, 0.1, 0.03).sym(), "accent")
    for s, t in ((0.62, 0.86), (-0.62, 0.86), (0.72, -0.72), (-0.72, -0.72)):
        q = f.point(s, t, 0.9)
        p.bolt(a, a.on(q, -f.w), 0.09, "steel", head=0.05, sink=0.03)
    # what the wires turn in
    top = arch(c[1], 36.2, -0.1)[0]
    for s in (-0.42, 0.42):
        pin = f.point(s * 1.5, 0.55, 1.0)
        p.layer(drum(Frame(pin - 0.02 * f.w, f.w, f.u), 0.17, -0.3, 0.14).sym(), "metal", 0.03)
    # band: spring steel in a padded sleeve
    m = arch(c[1], 36.0)
    side = np.array((0, 1.0, 0))
    p.layer(ribbon(m, side, band * 2, 0.34), "nylon", 0.1)
    b = p.layer(ribbon(arch(c[1], 36.9, 0.08), side, band * 2.4, 0.42), "leather", 0.13)
    for s in (-1, 1):
        q = arch(c[1] + s * band * 0.95, 36.9, 0.08)
        b.press(polyseg(q, 0.03), 0.06, 0.05)
    for x in (-1, 1):  # sleeves the wires slide into
        k = Frame(top * (x, 1, 1), (x * 0.96, 0, 0.27), (0, 0, 1))
        p.layer(box(k, band + 0.2, 0.3, 0.26, 0.1), shell, 0.04)
    if mic:
        s, q = _boom(f)
        j = Frame(s, f.w, f.u)
        p.layer(drum(j, 0.3, -0.25, 0.42, taper=0.05), "metal", 0.04)
        d = q[-1] - q[-4]
        d /= np.linalg.norm(d)
        foam = p.layer(capsule(q[-1] - 0.05 * d, q[-1] + 0.42 * d, 0.25, 0.23), "rubber", 0.0)
        p.layer(capsule(q[-1] - 0.32 * d, q[-1] - 0.12 * d, 0.13), "metal", 0.02)
    return p


# ---- hair --------------------------------------------------------------------------------------------------

def edge(line):
    """How far inside the edge of the hair, a table of compass angles and heights (faces.HAIRLINE), along the skull."""
    h, lo = 0.05, np.array([-0.5, 22.0])
    u, v = np.meshgrid(*(np.arange(a, b, h) for a, b in zip(lo, (12.2, 44.0))), indexing="ij")
    far = cKDTree(hair_edge(line)).query(np.stack([u, v], -1))[0]
    far = g32(far * np.sign(v - np.interp(np.degrees(np.abs(u) / 3.7), *line)))

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        q = cp.stack([(cp.arctan2(cp.abs(x), -(y + 0.4)) * 3.7 - lo[0]) / h, (z - lo[1]) / h])
        return nd.map_coordinates(far, q, order=1, mode="nearest")

    return fn


def over_ears(line):
    """The same hairline for longer hair: it comes down to the top of the ears instead of staying clear of them."""
    return line[0], [min(z, 33.9) if 70 < a < 104 else z for a, z in zip(*line)]


def ears(head):
    """Distance from the outline of the ears seen from the side, negative within it: hair parts around them."""
    p = head.p[np.unique(head.grid[head.kind == "ear"])]
    q = p[p[:, 0] > 0][:, 1:]
    q = g32(q[ConvexHull(q).vertices].ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        return _poly(y.astype("f4"), z.astype("f4"), q, len(q) // 2, 1) + 3 * cp.maximum(2.2 - cp.abs(x), 0)

    return fn


class Comb:
    """Hair that runs over the skull in great circles towards one place, the knot (or away from it, from a crown)."""

    def __init__(self, knot, middle=(0, 0.1, 35.2), seed=1, turn=0.0):
        self.knot, self.middle = np.array(knot, float), np.array(middle, float)
        w = self.knot - self.middle
        self.w = w / np.linalg.norm(w)
        u = np.cross(self.w, (1, 0, 0))
        self.u = u / np.linalg.norm(u)
        self.v = np.cross(self.u, self.w)
        self.seed, self.turn = seed, turn

    def at(self, x, y, z):
        """(cosine and sine of the strand's own angle, how far from the knot in radians)."""
        x, y, z = (c - m for c, m in zip(cp.broadcast_arrays(x, y, z), self.middle))
        a, b, c = (x * float(e[0]) + y * float(e[1]) + z * float(e[2]) for e in (self.u, self.v, self.w))
        r = cp.sqrt(a * a + b * b + c * c + 1e-6)
        t = cp.arccos(cp.clip(c / r, -1, 1))
        s = cp.arctan2(b, a) + self.turn * t
        return cp.cos(s), cp.sin(s), t

    def flow(self, p, away=False):
        """The way the strands run at points, towards the knot or away from it."""
        n = np.asarray(p, float) - self.middle
        n /= np.linalg.norm(n, axis=1, keepdims=True)
        c = n @ self.w
        s = np.sqrt(np.maximum(1 - c * c, 1e-6))[:, None]
        d = (n * c[:, None] - self.w) / s - self.turn * np.cross(n, self.w)
        return d if away else -d

    def noise(self, x, y, z, many, along=1.0, k=0):
        """Noise drawn out along the strands; many = strands across one radian."""
        c, s, t = self.at(x, y, z)
        return noise(c * many, s * many, t * along, self.seed + k)


def tone(comb, tips=0.0):
    """Colour of combed hair: every lock and strand a little different, dark between the locks."""

    def fn(p):
        q = [cp.asarray(p[:, k], "f4") for k in range(3)]
        lock_, hair = comb.noise(*q, 16, 1.0, 1), comb.noise(*q, 48, 1.6, 2)
        a = lock_ * 0.16 + hair * 0.20 + comb.noise(*q, 110, 2.4, 3) * 0.30
        # and the dark between them
        deep = cp.exp(-(((lock_ + 0.25) / 0.10) ** 2)) * 0.30 + cp.exp(-(((hair + 0.3) / 0.12) ** 2)) * 0.22
        return cp.asnumpy(cp.clip((0.80 + a) * (1 - deep), 0.42, 1.9))[:, None] * np.ones(3)

    return fn


def comb_marks(layer, comb, deep=0.03):
    """Fine strands, only in the maps."""
    layer.press(Field(lambda *q: comb.noise(*q, 16, 1.0, 1) * 0.6 + comb.noise(*q, 48, 1.6, 2) * 0.6, layer.part.lo, layer.part.hi), deep, 1.7)
    layer.press(Field(lambda *q: comb.noise(*q, 100, 2.2, 3), layer.part.lo, layer.part.hi), deep * 0.85, 1.6)
    layer.stain = tone(comb)
    return layer


def pelt(p, head, line, comb, thick=0.45, rise=1.2, wave=0.06, frayed=0.16, more=None, bevel=0.03, inset=0.26):
    """Hair that lies on the skull: nothing at its edge, thick further in. more(x, y, z, d) adds to the thickness.

    It begins a little inside the hairline and thickens slowly: the edge itself is hairs painted on the skin
    (faces.py, look["buzz"]) and loose blades (strands.py), or the hair would end like a bathing cap."""
    d, h, ear = skull(head, 0.1), edge(line), ears(head)

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        e = cp.minimum(h(x, y, z) - inset, 1.7 * ear(x, y, z))
        e = e + frayed * comb.noise(x, y, z, 9, 0.7, 4) + 0.6 * frayed * comb.noise(x, y, z, 26, 1.0, 5)
        s = cp.clip(e / rise, 0, 1)
        out = -0.05 + (thick + 0.05) * s ** 1.4
        out = out + s * (wave * comb.noise(x, y, z, 4, 0.7, 6) + wave * 0.3 * comb.noise(x, y, z, 11, 1.0, 7))
        q = d(x, y, z)
        if more:
            out = out + s * more(x, y, z, q)
        return cp.maximum(cp.maximum(q - out, -0.16 - q), -e * 0.8) * 0.75

    return comb_marks(p.layer(Field(fn, p.lo + 0.05, p.hi - 0.05), "hair", bevel), comb)


def cornrows(p, head, line, comb, many=46, thick=0.23, step=0.36, inset=0.0):
    """Hair plaited close to the skull in rows that run to the comb's knot, the scalp bare between them. step = the length
    of one stitch of a plait."""
    d, h, ear, seed = skull(head, 0.1), edge(line), ears(head), comb.seed

    def rows(x, y, z):
        """(-1..1 across a row, which row, how far from the knot)."""
        c, s, t = comb.at(x, y, z)
        u = ((cp.arctan2(s, c) + 0.035 * noise(c * 2.5, s * 2.5, t * 2.2, seed)) / (2 * np.pi) + 0.5) * many  # no parting is quite straight
        i = cp.floor(u)
        return 2 * (u - i) - 1, i % many, t

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        u, i, t = rows(x, y, z)
        e = cp.minimum(h(x, y, z) - inset, 1.7 * ear(x, y, z)) + 0.18 * noise(i * 7.3, i * 0, i * 0 + 3, seed)  # none begins where the next one does
        s = cp.clip(e / 0.5, 0, 1) ** 0.7
        high = cp.minimum(thick, 0.95 * np.pi * 4 * cp.sin(t) / many)
        plump = 1 + 0.10 * cp.cos(2 * np.pi * t * 4 / step + 3 * i)
        wide = 0.92 * (0.45 + 0.55 * cp.clip(e / 1.3, 0, 1) ** 0.7)  # thin at first: more hair is taken in as it goes
        out = -0.08 + s * (0.08 + high * plump * (wide / 0.92) ** 0.7) * cp.sqrt(cp.clip(1 - (u / wide) ** 2, 0, 1))
        q = d(x, y, z)
        return cp.maximum(cp.maximum(q - out, -0.16 - q), -e * 0.8) * 0.55

    def plait(x, y, z):  # the stitches: slanting lobes on either side of the middle, in turn
        u, i, t = rows(*cp.broadcast_arrays(x, y, z))
        w = t * 4 / step + 0.75 * cp.abs(u) + 0.5 * (u > 0) + 0.3 * i
        return cp.sqrt(cp.sin(np.pi * (w - cp.floor(w)))) * cp.sqrt(cp.clip(cp.abs(u) / 0.16, 0, 1)), w, u, i

    l = p.layer(Field(fn, p.lo + 0.05, p.hi - 0.05), "hair", 0.02)
    l.press(Field(lambda *q: plait(*q)[0] - 0.5, p.lo, p.hi), 0.05, 1.0)

    def hairs(x, y, z):  # they follow the slant of their lobe
        _, w, u, i = plait(x, y, z)
        return noise(w * 5.5, u * 0.8, i * 3.1, seed + 1)

    l.press(Field(hairs, p.lo, p.hi), 0.018, 1.6)

    def stain(q):
        q = [cp.asarray(q[:, k], "f4") for k in range(3)]
        lobe = plait(*q)[0]
        return cp.asnumpy(cp.clip((0.45 + 0.55 * lobe) * (1 + 0.5 * hairs(*q)), 0.25, 1.8))[:, None] * np.ones(3)

    l.stain = stain
    return l


def lock(p, points, radii, flat=1.0, seed=1, side=(1, 0, 0), wave=0.09, twist=0.6, bevel=0.03):
    """A tail of hair along points: radii per point, flat squeezes it across `side`."""
    c = curve(points, 6)
    r = np.interp(np.linspace(0, 1, len(c)), np.linspace(0, 1, len(radii)), radii)
    d = np.gradient(c, axis=0)
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    u = np.array(side, float) - d * (d @ np.array(side, float))[:, None]
    u /= np.linalg.norm(u, axis=1, keepdims=True)
    v = np.cross(d, u)
    long = np.r_[0, np.cumsum(np.linalg.norm(np.diff(c, axis=0), axis=1))]

    def at(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        best = cp.full(x.shape, 1e9, "f4")
        A, B, R, S = (cp.zeros(x.shape, "f4") for _ in range(4))
        for i in range(len(c) - 1):
            e = c[i + 1] - c[i]
            l = float(e @ e)
            t = cp.clip(((x - c[i][0]) * e[0] + (y - c[i][1]) * e[1] + (z - c[i][2]) * e[2]) / l, 0, 1)
            q = [w - (c[i][k] + t * e[k]) for k, w in enumerate((x, y, z))]
            f = sum(w * w for w in q)
            k = f < best
            best = cp.where(k, f, best)
            A = cp.where(k, sum(w * float(m) for w, m in zip(q, u[i])), A)
            B = cp.where(k, sum(w * float(m) for w, m in zip(q, v[i])), B)
            R = cp.where(k, r[i] + (r[i + 1] - r[i]) * t, R)
            S = cp.where(k, long[i] + t * (long[i + 1] - long[i]), S)
        return cp.sqrt(best + 1e-9), cp.arctan2(B, A), R, S, A, B

    def strands(x, y, z, many, along, k):
        _, a, _, s, _, _ = at(x, y, z)
        a = a + twist * s * 0.2
        return noise(cp.cos(a) * many, cp.sin(a) * many, s * along, seed + k)

    def fn(x, y, z):
        _, a, R, s, A, B = at(x, y, z)
        a = a + twist * s * 0.2
        n = wave * (noise(cp.cos(a) * 2.2, cp.sin(a) * 2.2, s * 0.35, seed) + 0.6 * noise(cp.cos(a) * 5, cp.sin(a) * 5, s * 0.5, seed + 1))
        return (cp.sqrt(A * A + (B / flat) ** 2 + 1e-9) - R * (1 + 1.6 * n)) * min(flat, 1) * 0.8

    m = max(radii) * 1.4
    l = p.layer(Field(fn, c.min(0) - m, c.max(0) + m), "hair", bevel)
    l.press(Field(lambda *q: strands(*q, 9, 0.7, 2) * 0.6 + strands(*q, 24, 1.0, 3) * 0.6, c.min(0) - m, c.max(0) + m), 0.05, 1.7)

    def stain(q):
        q = [cp.asarray(q[:, k], "f4") for k in range(3)]
        return cp.asnumpy(cp.clip(0.95 + 0.25 * strands(*q, 9, 0.7, 2) + 0.35 * strands(*q, 26, 1.0, 3), 0.25, 1.9))[:, None] * np.ones(3)

    l.stain = stain
    return l


def braid(p, points, wide=0.42, thick=0.40, step=1.15, thin=0.62, bevel=0.03):
    """Three strands plaited along points: every strand swings from side to side and passes over and under the others.
    step = the length of one full turn, thin = its width at the end. Returns the strands' middle lines for strands.braid."""
    c = curve(points, 14)
    far = np.r_[0, np.cumsum(np.linalg.norm(np.diff(c, axis=0), axis=1))]
    s = np.linspace(0, far[-1], int(far[-1] / 0.09))
    c = np.stack([np.interp(s, far, c[:, k]) for k in range(3)], 1)
    d = np.gradient(c, axis=0)
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    u = np.array((1.0, 0, 0)) - d * d[:, :1]
    u /= np.linalg.norm(u, axis=1, keepdims=True)
    v = np.cross(u, d)
    size = np.interp(s / far[-1], [0, 0.15, 1], [0.95, 1.0, thin])[:, None]
    lines = []
    for k in range(3):
        a = (2 * np.pi * (s / step + k / 3))[:, None]
        line = c + size * wide * (0.62 * np.sin(a) * u + 0.33 * np.sin(2 * a) * v)
        lines.append(line)
        f = Field(tube_along(line, size[:, 0] * thick), line.min(0) - 0.7, line.max(0) + 0.7)
        l = p.layer(f, "hair", bevel)
        l.stain = along_tone(line, 30 + k)
        l.press(Field(along_marks(line, 40 + k), p.lo, p.hi), 0.035, 1.7)
    f = Frame(c[-1], d[-1], u[-1])
    p.layer(polyseg([f.point(np.cos(a) * 0.17, np.sin(a) * 0.17, 0) for a in np.linspace(0, 2 * np.pi, 17)], 0.11), "leather", 0.02)
    return lines


def _nearest(line, x, y, z):
    """(squared distance, share of the way, side, up) to a line of close points, from its own frame."""
    x, y, z = cp.broadcast_arrays(x, y, z)
    best, at = cp.full(x.shape, 1e9, "f4"), cp.zeros(x.shape, "i4")
    for i, q in enumerate(line):
        f = (x - float(q[0])) ** 2 + (y - float(q[1])) ** 2 + (z - float(q[2])) ** 2
        k = f < best
        best, at = cp.where(k, f, best), cp.where(k, i, at)
    d = np.gradient(line, axis=0)
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    u = np.cross(d, (0.3, 0.1, 1.0))
    u /= np.linalg.norm(u, axis=1, keepdims=True)
    w = np.cross(d, u)
    q = cp.stack([x, y, z], -1) - g32(line)[at]
    return q, at, *((q * g32(e)[at]).sum(-1) for e in (d, u, w))


def tube_along(line, radii):
    """A soft strand along a line of close points: a little flat, thinner at the ends."""
    r = g32(radii)

    def fn(x, y, z):
        _, at, l, a, b = _nearest(line, x, y, z)
        end = cp.where((at == 0) | (at == len(line) - 1), l, 0)  # beyond its ends it is round
        return (cp.sqrt(a * a + b * b + end * end + 1e-9) - 0.5 * r[at]) * 0.8

    return fn


def _hairs(line, seed, x, y, z):
    _, at, l, a, b = _nearest(line, x, y, z)
    t = cp.arctan2(b, a) + 0.05 * at
    s = 0.09 * at + l
    return [noise(cp.cos(t) * many, cp.sin(t) * many, s * along, seed + many) for many, along in ((3, 0.6), (8, 1.0))]


def along_marks(line, seed):
    return lambda x, y, z: sum(k * m for k, m in zip(_hairs(line, seed, x, y, z), (0.5, 0.6)))


def along_tone(line, seed):
    def fn(p):
        q = _hairs(line, seed, *(cp.asarray(p[:, k], "f4") for k in range(3)))
        return cp.asnumpy(cp.clip(0.82 + 0.22 * q[0] + 0.34 * q[1], 0.25, 1.7))[:, None] * np.ones(3)

    return fn


def curtain(p, low=29.5, start=(110, 106), wide=(3.02, 3.02), many=18, seed=11):
    """Long hair that hangs from the skull past the ears to the shoulders: wavy locks side by side and a few more over them,
    each drawn to a point. start = compass angle of the first lock on the wearer's left and right. Goes on a pelt; returns
    the middle lines for strands.hanging."""
    rng = np.random.default_rng(seed)
    span = np.radians(360 - start[0] - start[1])
    lines = []
    for k in range(many + many // 2):
        over = k >= many
        u = (rng.uniform(0.04, 0.96) if over else (k + 0.5) / many + rng.normal(0, 0.012))
        z = np.linspace(37.4, low + rng.uniform(-0.2, 0.9) + (0.4 if over else 0), 9)
        phase, bend = rng.uniform(0, 6.3), rng.uniform(0.6, 1.2)
        loose = np.clip((35.5 - z) / 3, 0, 1)  # it lies close on the skull and waves below
        a = np.radians(start[0]) + span * u + 0.085 * bend * loose * np.sin(1.5 * (36 - z) + phase)
        r = np.interp(z, [29.4, 30.6, 32.0, 33.5, 35.0, 36.0, 36.8, 37.4], [0.99, 0.94, 0.96, 1.01, 1.035, 1.00, 0.92, 0.80])  # its roots are under the hair above
        r = r + 0.035 * bend * loose * np.sin(1.5 * (36 - z) + phase + 1.6) + (0.045 if over else 0) * loose
        q = np.stack([wide[0] * r * np.sin(a), 0.15 - wide[1] * r * np.cos(a), z], 1)
        side = (np.cos(a.mean()), np.sin(a.mean()), 0)
        size = rng.uniform(0.42, 0.62) if over else rng.uniform(0.62, 0.84)
        lock(p, q, np.array([0.10, 0.30, 0.42, 0.45, 0.43, 0.36, 0.23, 0.04]) * size, flat=0.46, seed=seed + 7 * k, side=side, wave=0.05)
        lines.append(curve(q, 6))
    return lines


def bun(p, comb, at, r=1.0, seed=5):
    """A knot of hair wound round itself, and the band that holds it."""
    at = np.array(at, float)
    w = comb.w
    swirl = Comb(at + w, at, seed, turn=2.4)

    def fn(x, y, z):
        q = [c - m for c, m in zip(cp.broadcast_arrays(x, y, z), at)]
        up = sum(c * float(m) for c, m in zip(q, w))
        d = cp.sqrt(sum(c * c for c in q) + (up * up) * 0.35 + 1e-6)
        return (d - r * (1 + 0.10 * swirl.noise(x, y, z, 2.6, 0.8, 0) + 0.05 * swirl.noise(x, y, z, 6, 1.0, 8))) * 0.75

    l = p.layer(Field(fn, at - r * 1.3, at + r * 1.3), "hair", 0.03)
    comb_marks(l, swirl)
    f = Frame(at - w * r * 0.72, w, comb.u)
    ring = [f.point(np.cos(a) * r * 0.62, np.sin(a) * r * 0.62, 0) for a in np.linspace(0, 2 * np.pi, 25)]
    p.layer(polyseg(ring, 0.13), "rubber", 0.02)
    return l


# ---- things on the hair ------------------------------------------------------------------------------------

class Round:
    """Places round the head: u = arc length from the front (left positive), z = height, d = distance from the skin."""

    def __init__(self, head, soft=0.35, size=3.35):
        self.d, self.size = skull(head, soft), size

    def __call__(self, x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        return cp.arctan2(x, -(y - 0.1)) * self.size, z, self.d(x, y, z)

    def pad(self, at, half, r, deep, lean=0.0, notch=None):
        """A cushion of rounded rectangular outline (middle, half sizes, corner), from deep[0] to deep[1] off the skin."""

        def fn(x, y, z):
            u, h, d = self(x, y, z)
            a, b = cp.abs(u - at[0]) - (half[0] - r), cp.abs(h - at[1] - lean * u * u) - (half[1] - r)
            q = cp.sqrt(cp.maximum(a, 0) ** 2 + cp.maximum(b, 0) ** 2) + cp.minimum(cp.maximum(a, b), 0) - r
            if notch:  # room for the nose
                q = cp.maximum(q, notch[1] - cp.sqrt((u - at[0]) ** 2 + ((h - at[1] + half[1] + notch[1] * 0.45) * 1.0) ** 2))
            m = (deep[0] + deep[1]) / 2
            w = cp.abs(d - m) - (deep[1] - deep[0]) / 2
            return cp.sqrt(cp.maximum(q, 0) ** 2 + cp.maximum(w, 0) ** 2) + cp.minimum(cp.maximum(q, w), 0)

        return Field(fn, (-5, -7, at[1] - half[1] - 1), (5, 4.5, at[1] + half[1] + 1))

    def belt(self, height, half, deep):
        """A strap round the whole head; height(angle from the front) in rig units."""

        def fn(x, y, z):
            u, h, d = self(x, y, z)
            q = cp.abs(h - height(cp.abs(u) / self.size)) - half
            w = cp.abs(d - (deep[0] + deep[1]) / 2) - (deep[1] - deep[0]) / 2
            return cp.sqrt(cp.maximum(q, 0) ** 2 + cp.maximum(w, 0) ** 2) + cp.minimum(cp.maximum(q, w), 0)

        return Field(fn, (-5, -6, 30.5), (5, 5, 39.5))


def goggles(head, z=36.45, name="helmet_goggles", frame="coat", lift=0.0, back=35.0):
    """Ski-type goggles pushed up on the forehead: a foam cushion on the skin, a frame, a beaded lens, and a strap that
    runs through a buckle on each side."""
    p = Part(name, (-4.6, -6.6, 33.2), (4.6, 4.6, 38.6), 0.032, HEAD, density=1.25)
    r = Round(head)
    lean = 0.055
    belt = lambda a: z + (back - z) * ramp_up(a, 0.9, 2.6)
    s = p.layer(r.belt(belt, 0.42, (-0.05 + lift, 0.13 + lift)), "nylon", 0.03)
    for k in (-0.29, 0.29):
        s.press(r.belt(lambda a, k=k: belt(a) + k, 0.03, (-0.3, 0.6)), 0.05, 0.05)
    s.press(r.belt(belt, 0.10, (-0.3, 0.6)), -0.02, 0.08, paint="accent")
    # foam: soft, a little wider than the frame, squeezed where it meets the brow
    foam = r.pad((0, z), (2.76, 0.95), 0.52, (-0.14, 0.34 + lift), lean, (0, 0.58))
    k = p.layer(Field(lambda *q: foam(*q) - 0.035 * noise(*(cp.asarray(c) * 2.2 for c in cp.broadcast_arrays(*q)), 5), foam.lo, foam.hi), "suit", 0.09)
    k.stain = lambda q: np.full((len(q), 3), 0.30)
    k.press(Field(lambda *q: noise(*(cp.asarray(c) * 13 for c in cp.broadcast_arrays(*q)), 6), p.lo, p.hi), 0.02, 1.2)
    k.press(r.pad((0, z), (4, 2), 0.5, (0.12, 0.15), lean), 0.05, 0.06)  # glued from two sheets
    # frame: a deep shell with a step, open for the lens
    f = p.layer(r.pad((0, z), (2.68, 0.88), 0.48, (0.27 + lift, 0.66 + lift), lean, (0, 0.55)) | r.pad((0, z), (2.56, 0.77), 0.42, (0.5 + lift, 0.84 + lift), lean, (0, 0.6)), frame, 0.045)
    f.cut(r.pad((0, z), (2.36, 0.58), 0.34, (0.60 + lift, 1.8), lean, (0, 0.66)))
    # the lens stands in a rubber bead and bulges
    lens = r.pad((0, z), (2.46, 0.68), 0.38, (0.40 + lift, 0.70 + lift), lean, (0, 0.60))
    p.layer(Field(lambda x, y, z_: lens(x, y, z_), lens.lo, lens.hi), "visor", 0.05)
    hole, d = r.pad((0, z), (2.35, 0.57), 0.33, (-3, 5), lean, (0, 0.67)), r
    p.layer(Field(lambda *q: cp.sqrt(hole(*q) ** 2 + (d(*q)[2] - 0.76 - lift) ** 2) - 0.075, f.part.lo + 0.05, f.part.hi - 0.05), "rubber", 0.02)
    for u in (-1.5, -0.75, 0, 0.75, 1.5):  # air slots over the lens
        f.press(r.pad((u, z + 0.815), (0.24, 0.035), 0.03, (0.3, 1.4), lean), 0.12, 0.03, paint="void")
    # buckles: a flat ring, the strap comes up through it, over the bar in its middle and down again
    for x in (-1, 1):
        u, h = x * 3.16, z + lean * 8.4 - 0.03
        ring = r.pad((u, h), (0.46, 0.56), 0.14, (0.10 + lift, 0.27 + lift))
        c = p.layer(ring, "metal", 0.03)
        for k in (-0.2, 0.2):
            c.cut(r.pad((u + k, h), (0.10, 0.44), 0.05, (-1, 2)))
        tongue = r.pad((u, h), (0.30, 0.40), 0.08, (0.22 + lift, 0.37 + lift))
        p.layer(tongue, "nylon", 0.05)
        p.layer(r.pad((x * 2.72, h), (0.20, 0.34), 0.08, (0.05 + lift, 0.52 + lift)), frame, 0.04)
    return p


def ramp_up(x, a, b):
    t = cp.clip((x - a) / (b - a), 0, 1)
    return t * t * (3 - 2 * t)


def dyed(colour, layer):
    """Cloth of its own colour: a multiplier on the garment's."""
    layer.stain = lambda q: np.ones((len(q), 1)) * np.asarray(colour, float) * (1 + 0.05 * cp.asnumpy(noise(*(cp.asarray(q[:, k], "f4") * 2.2 for k in range(3)), 3)))[:, None]
    return layer


def brow(front=36.05, back=34.75):
    """The lower edge of a hat: height by depth."""
    return lambda y: front + (back - front) / 6.8 * (y + 3.7)


def cap(head, name="helmet_cap", cloth="suit", colour=(1.75, 1.45, 0.80), front=36.05, back=34.75, patch="accent"):
    """A field cap: six stitched panels, a band, a curved peak and a strap at the back."""
    p = Part(name, (-4.6, -8.3, 33.9), (4.6, 4.9, 40.2), 0.035, HEAD, density=1.0)
    d = skull(head, 0.35)
    rim = brow(front, back)

    def dome(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        up = cp.clip((z - rim(y)) / 2.4, 0, 1)
        stand = cp.clip(-(y + 0.3) / 3.2, 0, 1) * cp.exp(-(((z - 37.7) / 0.9) ** 2))  # the front panels stand up
        loose = 0.09 * noise(x * 0.75, y * 0.75, z * 1.3, 11) + 0.04 * noise(x * 1.7, y * 1.7, z * 2.6, 12)
        return d(x, y, z) - (0.17 + 0.10 * up + 0.30 * stand + loose * up)

    def crown(x, y, z):
        q = dome(x, y, z)
        return cp.maximum(cp.maximum(q, -q - 0.3), rim(y) - z) * 0.8

    l = dyed(colour, p.layer(Field(crown, p.lo + 0.05, p.hi - 0.05), cloth, 0.04))
    around = Field(lambda x, y, z: cp.abs(z - rim(y) - 0.3) - 0.3, p.lo, p.hi)
    l.press(around, -0.05, 0.08)
    for h in (0.09, 0.5):
        l.press(stitches(lambda x, y, z, h=h: (z - rim(y) - h, cp.arctan2(x, -(y - 0.1)) * 3.5)), 0.035, 0.03)
    for a in (0, 60, 120):  # seams from the button down
        c, s = np.cos(np.radians(a)), np.sin(np.radians(a))
        high = lambda y, z, a=a: (0.62 + (1.62 if a == 0 else 0) * (y < 0)) - (z - rim(y))
        l.press(Field(lambda x, y, z, c=c, s=s: cp.maximum(cp.abs(x * c + (y - 0.1) * s) - 0.03, high(y, z)), p.lo, p.hi), 0.09, 0.06)
        for e in (-0.13, 0.13):
            l.press(stitches(lambda x, y, z, c=c, s=s, e=e: (cp.maximum(cp.abs(x * c + (y - 0.1) * s - e), high(y, z)), z * 0.8 + (y * c - x * s) * 0.8)), 0.035, 0.03)
    for a in (30, 90, 150, 210, 270, 330):  # eyelets
        t = np.radians(a)
        q = over(head, [(np.sin(t) * 2.2, 0.1 - np.cos(t) * 2.2, 38.4)], 0.6, 0.5)[0]
        f = Frame(q, q - (0, 0.1, 35.6), (0, 0, 1))
        l.press(plane(f, 0.8).disc((0, 0), 0.12), -0.05, 0.05)
        l.press(plane(f, 0.8).disc((0, 0), 0.05), 0.15, 0.03, paint="void")
    dyed(colour, p.layer(ball(over(head, [(0, 0.1, 38.9)], 0.24, 0.35)[0], 0.2), cloth, 0.03))
    if patch:
        f = Frame((0, -4.6, 37.2), (0, -1, 0.25), (0, 0.25, 1))
        c = plane(f, 1.6)
        sewn = c.rect((0, 0), 0.95, 0.42, 0.10)
        b = p.layer(Field(lambda *q: cp.maximum(sewn(*q), cp.abs(dome(*q) - 0.02) - 0.07), (-1.3, -6, 36.3), (1.3, -3, 38.2)), patch, 0.03)
        b.press(c.rect((0, 0), 0.87, 0.34, 0.06).ring(0.035), -0.03, 0.04)
        b.press(c.rect((0, 0), 0.79, 0.26, 0.04).ring(0.014), 0.04, 0.03)
        b.paint(c.poly([(-0.35, -0.12), (0, 0.16), (0.35, -0.12), (0.2, -0.12), (0, 0.03), (-0.2, -0.12)]), "print")

    # the peak: a bent plate that dips at its sides and towards its front edge
    def peak(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        root = 0.1 - 5.0 * cp.sqrt(cp.clip(1 - (x / 3.5) ** 2, 0.05, 1))  # where it leaves the band
        h = rim(root) + 0.13 + 0.17 * (y - root) - 0.03 * x * x * cp.clip(root - y, 0, 2)
        plan = (cp.sqrt((x / 2.85) ** 2 + ((y + 3.35) / 3.75) ** 2 + 1e-6) - 1) * 2.9
        return cp.maximum(cp.maximum(cp.abs(z - h) - 0.1, plan), cp.maximum(y + 2.2, 0.12 - d(x, y, z))) * 0.85

    b = dyed(colour, p.layer(Field(peak, (-3.1, -7.3, 33.9), (3.1, -2.0, 36.9)), cloth, 0.05))
    for k in (0.12, 0.42, 0.72, 1.02):
        b.press(stitches(lambda x, y, z, k=k: ((cp.sqrt((x / 2.85) ** 2 + ((y + 3.35) / 3.75) ** 2 + 1e-6) - 1) * 2.9 + k, cp.arctan2(x, -(y + 3.35)) * 3)), 0.03, 0.03)
    # opening and strap at the back
    q = Frame((0, 3.6, back + 0.1), (0, 1, 0), (0, 0, 1))
    l.cut(plane(q, 1.6).disc((0, 0.25), 0.95))
    p.layer(Field(
        lambda x, y, z: cp.maximum(cp.maximum(cp.abs(dome(x, y, z) + 0.06) - 0.11, cp.abs(z - rim(y) - 0.24) - 0.21), cp.maximum(cp.abs(x) - 1.35, 1.5 - y)),
        (-1.6, 1.5, back - 0.5), (1.6, 5, back + 1.2)), "nylon", 0.03)
    k = over(head, [(0.55, 3.4, rim(3.4) + 0.24)], 0.36, 0.5)[0]
    p.layer(box(Frame(k, k - (0, 0.1, k[2]), (0, 0, 1)), 0.2, 0.27, 0.09, 0.04), "metal", 0.03)
    return p


def stitches(at, step=0.17, half=0.022):
    """A dashed line: at(x, y, z) gives (distance across, length along)."""

    def fn(x, y, z):
        a, s = at(*cp.broadcast_arrays(x, y, z))
        s = s / step
        return cp.maximum(cp.abs(a) - half, (cp.abs(s - cp.floor(s) - 0.5) - 0.32) * step)

    return Field(fn, (-INF,) * 3, (INF,) * 3)


def beret(head, name="helmet_beret", cloth="suit", colour=(1.9, 0.42, 0.46), band="leather", badge="metal", front=36.2, back=35.0):
    """A wool beret worn the way soldiers do: flat over the skull, stiff behind the badge over the left eye, the slack
    drawn over to the right and hanging down to the ear."""
    p = Part(name, (-5.2, -5.4, 33.6), (4.6, 4.9, 40.2), 0.035, HEAD)
    d = skull(head, 0.5)
    rim = brow(front, back)

    def hat(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        q = d(x, y, z)
        # folds run from the badge over the top and down the other side
        across = 0.75 * (y + 0.6) + 0.30 * (z - 37.5) + 0.16 * x
        slack = ramp_up(-x, -1.6, 2.6)
        fold = 0.105 * cp.cos(across * 2.3 + 0.9 * noise(across * 0.4, x * 0.22, z * 0.2, 7) + 0.6) * (0.25 + 0.75 * slack)
        near = q - 0.22 - fold * (0.4 + 0.6 * slack) - 0.08 * ramp_up(z, 36.4, 37.6)
        # the bag of loose wool: a thick disc that has slid down on the right
        u, v = x + 1.05, y - 0.25
        w = z - 37.35 - 0.52 * u + 0.38 * cp.logaddexp(0, (u - 0.7) * 3) / 3 + 0.05 * v + 0.24 * cp.logaddexp(0, (v - 0.4) * 1.6) / 1.6
        bag = (cp.sqrt((u / 3.42) ** 2 + (v / 3.55) ** 2 + (w / 0.98) ** 2 + 1e-6) - 1) * 0.98 - fold * 1.2
        # the stiffener stands up behind the badge
        flash = cp.sqrt(((x - 1.25) / 1.35) ** 2 + ((y + 3.35) / 0.80) ** 2 + ((z - 37.15) / 1.12) ** 2 + 1e-6)
        flash = (flash - 1) * 0.75
        k = 0.55
        for b in (bag, flash):
            t = cp.clip(0.5 + 0.5 * (near - b) / k, 0, 1)
            near = near * (1 - t) + b * t - k * t * (1 - t)
        low = rim(y) + 0.30 - 0.95 * ramp_up(-x, 2.7, 3.7) * ramp_up(y, -2.6, -0.8) * (1 - ramp_up(y, 0.9, 2.4))
        return cp.maximum(cp.maximum(near, -(q + 0.05)), low - z) * 0.7

    l = dyed(colour, p.layer(Field(hat, p.lo + 0.05, p.hi - 0.05), cloth, 0.07))
    l.press(Field(lambda *q: noise(*(cp.asarray(c) * 7 for c in cp.broadcast_arrays(*q)), 14), p.lo, p.hi), 0.005, 1.6)  # felt
    e = Field(lambda x, y, z: cp.maximum(cp.abs(d(x, y, z) - 0.11) - 0.17, cp.abs(z - rim(y) - 0.2) - 0.18), p.lo + 0.05, p.hi - 0.05)
    b = p.layer(e, band, 0.07)
    for h in (0.07, 0.33):
        b.press(stitches(lambda x, y, z, h=h: (z - rim(y) - h, cp.arctan2(x, -(y - 0.1)) * 3.5)), 0.035, 0.03)
    # the badge lies on the cloth, bent like it, with a lip and a chevron
    f = l.on((1.42, -5.3, 37.28), (0, 1, 0.05))
    f = Frame(f.point(0, 0, 0), f.w + (0, -0.25, 0), (0, 0.2, 1))
    c = plane(f, 0.8)
    shield = [(-0.42, 0.5), (0.42, 0.5), (0.46, 0.1), (0.3, -0.35), (0, -0.62), (-0.3, -0.35), (-0.46, 0.1)]
    g = c.poly(shield, 0.05)
    k = p.layer(Field(lambda *q: cp.maximum(g(*q), cp.abs(hat(*q) / 0.7 - 0.03) - 0.10), f.point(0, 0, 0) - 1, f.point(0, 0, 0) + 1), badge, 0.03)
    k.press(c.poly([(a * 0.80, b * 0.80) for a, b in shield], 0.03), 0.05, 0.04, paint="accent")
    k.press(c.poly([(-0.24, 0.02), (0, 0.24), (0.24, 0.02), (0.24, -0.14), (0, 0.08), (-0.24, -0.14)]), -0.05, 0.03, paint=badge)
    return p


class Rods(Ready):
    """Wire work: smooth tubes swept along lines, each of one material. Out of voxels a frame this thin gets corners."""

    weights = HEAD

    def __init__(self, head, name, density=1.8):
        self.head, self.name, self.density, self.made = head, name, density, []

    def rod(self, line, out, wide, deep=None, mat="metal", closed=False, sides=10, square=2.0, ends=True):
        """A tube along line (n, 3). wide = half its width, deep = half its depth towards `out`; both may change along the
        way. square 2 = round, more = with flats. ends = rounded off."""
        line = np.asarray(line, float)
        n = len(line)
        wide, deep = (np.broadcast_to(np.asarray(k, float), n).copy() for k in (wide, wide if deep is None else deep))
        along = np.roll(line, -1, 0) - np.roll(line, 1, 0) if closed else np.gradient(line, axis=0)
        along /= np.linalg.norm(along, axis=1, keepdims=True)
        out = np.broadcast_to(np.asarray(out, float), line.shape)
        out = out - along * (out * along).sum(1, keepdims=True)
        out = out / np.linalg.norm(out, axis=1, keepdims=True)
        side = np.cross(along, out)
        if closed:
            line, side, out, wide, deep = (np.r_[a, a[:1]] for a in (line, side, out, wide, deep))
        elif ends:
            r = np.minimum(wide, deep)
            more = lambda k, s, at: [(line[at] + s * along[at] * r[at] * e, side[at], out[at], wide[at] * f, deep[at] * f) for e, f in k]
            head_ = more(((0.8, 0.02), (0.68, 0.55), (0.4, 0.86)), -1, 0)
            tail_ = more(((0.4, 0.86), (0.68, 0.55), (0.8, 0.02)), 1, -1)
            line, side, out, wide, deep = (np.r_[np.array([q[i] for q in head_]), a, np.array([q[i] for q in tail_])] for i, a in enumerate((line, side, out, wide, deep)))
        t = np.arange(sides + 1) / sides * 2 * np.pi
        bow = lambda c: np.sign(c) * np.abs(c) ** (2 / square)
        v = line[:, None] + side[:, None] * (wide[:, None] * bow(np.cos(t)))[:, :, None] + out[:, None] * (deep[:, None] * bow(np.sin(t)))[:, :, None]
        round_ = np.roll(v[:, :-1], -1, 1) - np.roll(v[:, :-1], 1, 1)
        round_ = np.concatenate([round_, round_[:, :1]], 1)
        if closed:
            go = np.roll(v[:-1], -1, 0) - np.roll(v[:-1], 1, 0)
            go = np.concatenate([go, go[:1]])
        else:
            go = np.gradient(v, axis=0)
        m = np.cross(round_, go)
        m /= np.maximum(np.linalg.norm(m, axis=2, keepdims=True), 1e-9)
        flip = (m * (v - line[:, None])).sum() < 0
        m = -m if flip else m
        far = np.r_[0, np.cumsum(np.linalg.norm(np.diff(line, axis=0), axis=1) + 1e-3)]
        reach = np.r_[0, np.cumsum(np.linalg.norm(np.diff(v, axis=1), axis=2).max(0))]
        uv = np.stack(np.broadcast_arrays(reach[None], far[:, None]), 2)
        lods, rows, base = [], len(line), sum(len(q[0]) for q in self.made)
        for step in (1, 2, 4):
            i, j = (np.unique(np.r_[np.arange(0, k, step), k - 1]) for k in (rows, sides + 1))
            j = j if len(j) > 3 else np.array([0, sides // 3, 2 * sides // 3, sides])
            a = i[:, None] * (sides + 1) + j[None]
            q = np.stack([a[:-1, :-1], a[:-1, 1:], a[1:, 1:], a[1:, :-1]], -1).reshape(-1, 4)
            f = np.r_[q[:, [0, 1, 2]], q[:, [0, 2, 3]]]
            lods.append((f[:, ::-1] if flip else f) + base)
        self.made.append((v.reshape(-1, 3), m.reshape(-1, 3), uv.reshape(-1, 2), lods, mat))
        return self

    @property
    def solid(self):
        a = cp.full((4, 4, 4), 2, "f4")
        a[0, 0, 0] = -1e-3  # nothing to speak of, but not empty
        return a, np.min([m[0].min(0) for m in self.made], 0) - 0.2, 0.06

    def _all(self, level=0):
        v, n, uv = (np.concatenate([m[k] for m in self.made]) for k in range(3))
        return v, n, uv, np.concatenate([m[3][level] for m in self.made])

    def surface(self, base=False, step=1, soften=0):
        v, n, _, f = self._all()
        return v, f, n, None

    def material(self, p):
        from scipy.spatial import cKDTree

        v = np.concatenate([m[0] for m in self.made])
        what = np.concatenate([np.full(len(m[0]), m[4], object) for m in self.made])
        return what[cKDTree(v).query(p)[1]]

    def mesh(self, p):
        import oven

        p.v, p.n, p.uv, p.f = self._all()
        p.t = oven.tangents(p.v, p.f, p.uv, p.n)

    def bake(self, p, whole, size, maps):
        import oven

        corner, m, tri, bary = self.region(p, size)
        y, x = np.nonzero(tri >= 0)
        f = p.f[tri[y, x]]
        b = bary[y, x][:, :, None]
        P, N = (p.v[f] * b).sum(1), (p.n[f] * b).sum(1)
        N /= np.maximum(np.linalg.norm(N, axis=1, keepdims=True), 1e-9)
        what = np.concatenate([np.full(len(q[0]), oven.SLOTS.index(q[4])) for q in self.made])
        Y, X = y + corner[1], x + corner[0]
        maps["normal"][Y, X] = 0
        maps["ao"][Y, X] = oven.openness(P, N, whole, self.head.distance(), 48)
        maps["edge"][Y, X] = maps["bulge"][Y, X] = 0
        maps["slot"][Y, X] = what[f[:, 0]]
        maps["mask"][Y, X] = True
        p.lods = [p.f] + [self._all(k)[3] for k in (1, 2)]
        return len(y)


def shades(head, name="helmet_shades", frame="metal", z=-0.04):
    """Flying glasses. Nothing in the game is see-through, so the lenses are only there as their thin ground edge inside
    the frame; what lies behind them is painted a little darker (faces.py, look["lens"])."""
    from scipy.interpolate import CubicSpline

    g = Rods(head, name)
    e = head.eye_at

    def at(u, v, r=0.0):  # on a cone round the face: along it, up, away from it
        a = np.asarray(u) / 4.2
        r = 4.24 + 0.13 * np.asarray(v) + r
        return np.stack(np.broadcast_arrays(1.06 * r * np.sin(a), -1.0 - r * np.cos(a), v + e[2] + z), -1)

    # where the left ear grows out of the head
    seam = head.p[np.intersect1d(head.grid[head.kind == "ear"], head.grid[head.used & (head.kind == "head")])]
    seam = seam[seam[:, 0] > 0]
    away = lambda u: np.stack([np.sin(np.asarray(u) / 4.2), -np.cos(np.asarray(u) / 4.2), 0 * np.asarray(u) - 0.12], -1)
    q = np.array(LENS + LENS[:1])
    s = np.r_[0, np.cumsum(np.linalg.norm(np.diff(q, axis=0), axis=1) ** 0.5)]
    rim = CubicSpline(s, q, bc_type="periodic")(np.linspace(0, s[-1], 45)[:-1])
    way = np.roll(rim, -1, 0) - np.roll(rim, 1, 0)
    inner = np.stack([-way[:, 1], way[:, 0]], 1) / np.linalg.norm(way, axis=1, keepdims=True)
    inner *= -np.sign((inner * (rim - rim.mean(0))).sum())
    for x in (-1, 1):
        u, v = x * rim[:, 0], rim[:, 1]
        g.rod(at(u, v), away(u), 0.052, 0.080, frame, closed=True, sides=8, square=2.6)
        u, v = x * (rim + 0.062 * inner)[:, 0], (rim + 0.062 * inner)[:, 1]
        g.rod(at(u, v, 0.012), away(u), 0.020, 0.034, "visor", closed=True, sides=4)
        # pads on the nose, each on a bent wire
        n = over(head, [(x * 0.50, -5.0, e[2] - 0.50)], 0.025, 0.05)[0]
        up = np.array((x * -0.25, -0.35, 1.0))
        up /= np.linalg.norm(up)
        k = np.linspace(-1, 1, 7)
        g.rod(n + 0.17 * k[:, None] * up, (x, -0.8, 0), 0.085 * np.sqrt(1 - 0.75 * k**2), 0.045 * np.sqrt(1 - 0.6 * k**2), "rubber", sides=8)
        g.rod(curve([n + (x * 0.03, -0.03, 0), n + (x * 0.17, -0.17, 0.10), at(x * 0.60, 0.02)], 5), (0, -1, 0.3), 0.024, mat="steel", sides=6)
        # arms: a hinge at the frame, down to the notch over the ear, and hooked down behind it
        root = at(x * 2.60, 0.26)
        notch = seam[seam[:, 2].argmax()] + (0.07, 0.0, 0.07)
        way_ = lambda y: root[2] + (notch[2] - root[2]) * (y - root[1]) / (notch[1] - root[1])
        run = list(over(head, [(3.0, y, way_(y)) for y in (-2.9, -1.75)], 0.075, 0.05) * (x, 1, 1))
        run = [root + (x * 0.05, 0.12, 0)] + run + [notch * (x, 1, 1)]
        for z_, out in ((0.24, 0.06), (0.60, 0.05), (1.0, 0.03)):
            near = seam[np.abs(seam[:, 2] - (notch[2] - z_)) < 0.12]
            run.append((near[near[:, 1].argmax()] + (out, 0.10, 0)) * (x, 1, 1))
        c = curve(run, 4)
        k = len(c) * 3 // 6
        flat = np.interp(np.linspace(0, 1, len(c)), [0, 0.12, 0.5, 0.6, 1], [0.105, 0.070, 0.058, 0.075, 0.085])
        g.rod(c[: k + 1], (x, 0, 0), flat[: k + 1], 0.034, frame, sides=8, square=3)
        g.rod(c[k - 1 :], (x, 0, 0), flat[k - 1 :], 0.055, "rubber", sides=8)
        # the hinge: a block let into the rim, and its screw
        turn = np.array((x * 0.75, 0.66, 0.0))
        g.rod(root + turn * np.linspace(-0.05, 0.20, 4)[:, None], (x, -0.9, 0), 0.115, 0.060, frame, sides=8, square=5)
        g.rod(root + (x * 0.03, 0.03, 0) + np.array((x * 0.66, -0.75, 0)) * np.linspace(0.02, 0.085, 3)[:, None], (0, 0, 1), 0.036, mat="accent", sides=8)
    # two bridges
    for pts, wide, deep in (([(-1.04, 0.635), (-0.5, 0.605), (0, 0.595), (0.5, 0.605), (1.04, 0.635)], 0.052, 0.060), ([(-0.53, 0.10), (-0.28, 0.21), (0, 0.25), (0.28, 0.21), (0.53, 0.10)], 0.040, 0.050)):
        c = CubicSpline(np.linspace(0, 1, 5), pts)(np.linspace(0, 1, 11))
        g.rod(at(c[:, 0], c[:, 1], 0.03), away(c[:, 0]), wide, deep, frame, sides=8, square=2.6)
    return g


PATCH = [(-0.94, 0.38), (-0.5, 0.53), (0, 0.58), (0.5, 0.53), (0.94, 0.38), (0.96, 0.10), (0.86, -0.24), (0.66, -0.54), (0.36, -0.74), (0, -0.81), (-0.36, -0.74), (-0.66, -0.54), (-0.86, -0.24), (-0.96, 0.10)]


TEETH = (0.31, 0.55, 0.82, 1.06, 1.30, 1.55)  # how far from the middle each ends, along the row


def teeth(head, name="helmet_teeth", drop=0.17, back=0.12, colour=(0.86, 0.80, 0.70)):
    """The upper row behind parted lips (faces.py, look["open"]). drop = how far it shows below the line of the closed mouth."""
    p0, inside = head.p0, np.unique(head.grid[head.kind == "mouth"])
    rim = np.intersect1d(inside, head.grid[head.kind != "mouth"])
    q = head.p[rim]
    bow = np.polyfit(q[:, 0] ** 2, q[:, 1], 2)  # the lips' own curve, seen from above
    line = float(np.median(p0[rim][np.abs(p0[rim, 0]) < 0.4, 2]))
    lift = float(np.mean(q[np.abs(q[:, 0]) > 0.85, 2])) - line  # the row follows the corners of the mouth
    xs = np.linspace(0, 1.35, 60)
    ys = np.polyval(bow, xs**2)
    long = np.r_[0, np.cumsum(np.hypot(np.diff(xs), np.diff(ys)))]
    p = Part(name, (-1.3, float(ys.min()) - 0.1, line - 0.5), (1.3, float(ys.max()) + 0.9, line + 0.75), 0.02, HEAD, density=2.0)
    ends = np.r_[0, TEETH]
    X, L, Y = g32(xs), g32(long), g32(ys)

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        a = cp.abs(x).ravel()
        s, front = cp.interp(a, X, L).reshape(x.shape), cp.interp(a, X, Y).reshape(x.shape) + back
        k = cp.clip(cp.searchsorted(g32(ends), s.ravel(), side="right") - 1, 0, len(ends) - 2).reshape(x.shape)
        lo, hi = g32(ends)[k], g32(ends)[k + 1]
        u = (s - (lo + hi) / 2) / ((hi - lo) / 2)
        size = g32([0.0, 0.035, 0.015, 0.045, 0.055, 0.07])[k]
        edge = line - drop + size + (lift * 0.75) * (s / 1.1) ** 2
        round_ = 0.04 * cp.abs(u) ** 3 + 0.05 * cp.clip(1 - (z - edge) / 0.12, 0, 1) ** 2
        face = front + 0.055 * u * u + round_ + 0.05 * (z - edge) * (z > edge)  # they lean in towards the gum
        q = cp.maximum(face - y, y - face - 0.26)
        q = cp.maximum(q, edge + 0.05 * cp.abs(u) ** 4 - z)
        q = cp.maximum(q, z - line - 0.6)
        return cp.maximum(q, 0.010 - (1 - cp.abs(u)) * (hi - lo) / 2) * 0.8

    l = p.layer(Field(fn, p.lo + 0.03, p.hi - 0.03), "eye", 0.012)

    def stain(q):
        x, z = np.abs(q[:, 0]), q[:, 2]
        s = np.interp(x, xs, long)
        gap = np.min([np.abs(s - e) for e in ends[1:]] + [np.abs(q[:, 0])], 0)
        k = (0.55 + 0.45 * np.clip(gap / 0.045, 0, 1)) * np.interp(s, [0, 0.5, 1.2], [1.0, 0.92, 0.5]) * np.interp(z, [line - 0.1, line + 0.25], [1.0, 0.75])
        return k[:, None] * np.array(colour)

    l.stain = stain
    return own_mesh(p, (2600,))


def own_mesh(p, many):
    """For what is small and close to the eye: more triangles per layer than its size would earn it, or every edge gets
    corners."""
    import oven

    made = []
    for l, n in zip(p.layers, many):
        for o in p.layers:
            o.shell = o is not l  # leaves the others out
        v, f, _, _ = p.surface(True, 1)
        made.append(oven.gentle(v, f, n))
    for l, m in zip(p.layers, made):
        l.shell = m
    return p


def patch(head, side=-1, name="helmet_patch"):
    """An eyepatch on its strap; side 1 = the wearer's left."""
    p = Part(name, (-4.0, -6.0, 31.0), (4.0, 4.4, 37.6), 0.035, HEAD)
    e = head.eye_at * (side, 1, 1)
    d = skull(head, 0.45)
    f = Frame(e + (side * 0.08, -0.6, 0.02), (side * 0.22, -1, 0.0), (0, 0, 1))
    c = plane(f, 2)
    cut = np.array(PATCH)
    for _ in range(3):  # its corners cut off, so that its outline is round
        cut = np.stack([0.75 * cut + 0.25 * np.roll(cut, -1, 0), 0.25 * cut + 0.75 * np.roll(cut, -1, 0)], 1).reshape(-1, 2)
    g = c.poly(cut, 0.1)
    l = p.layer(Field(lambda *q: cp.maximum(g(*q), cp.abs(d(*q) - 0.12) - 0.16), e - 1.6, e + 1.6), "leather", 0.06)
    l.press(c.poly(cut, 0.0).ring(0.03), 0.05, 0.05)
    # the strap is a loop pulled tight, so it lies in one plane: over the ear and up under the cap
    a = np.array([-180, -150, -118, -96, -76, -50, -30, -14, 0, 14, 30, 60, 110, 150, 180])
    h = np.array([36.45, 35.85, 35.30, 35.12, 35.02, 34.93, 34.86, 34.92, 35.25, 35.72, 36.2, 36.65, 36.8, 36.75, 36.45])
    turn = np.linspace(-180, 180, 145)
    a, h = g32(turn), g32(PchipInterpolator(a, h)(turn))
    close = skull(head, 0.25)

    def strap(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        t = cp.degrees(cp.arctan2(-x * side, -(y - 0.1)))  # negative on the side of the patch
        at = lambda t: cp.interp(t.ravel(), a, h).reshape(t.shape)
        up, slope = at(t), (at(t + 3) - at(t - 3)) / 0.35
        return cp.maximum(cp.abs(z - up) / cp.sqrt(1 + slope**2) - 0.13, cp.abs(close(x, y, z) - 0.06) - 0.08)

    s = p.layer(Field(strap, p.lo + 0.05, p.hi - 0.05), "leather", 0.03)
    s.press(Field(lambda *q: cp.abs(strap(*q) + 0.05) - 0.012, p.lo, p.hi), 0.03, 0.04)
    return own_mesh(p, (900, 1400))


def crest(head, name="helmet_crest", tall=1.5, wide=0.85, seed=21):
    """A swept-back strip of hair over the crown, made of ragged locks."""
    p = Part(name, (-2.4, -5.6, 32.0), (2.4, 5.6, 41.2), 0.035, HEAD)
    d = skull(head, 0.15)
    cb = Comb((0, 3.2, 33.5), (0, -0.2, 34.6), seed)

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        a = cp.arctan2(y + 0.4, z - 34.6)  # from the brow over the crown to the nape
        q = d(x, y, z)
        # locks lean back: the same lock is found further back the higher one looks
        s = a * 3.6 - 0.55 * q
        l = noise(s * 1.25, x * 0.7 + 3, s * 0 + 1, seed) * 0.35
        for many, much, k in ((1.5, 0.55, 5), (2.6, 0.45, 6)):  # tufts, each rising to a point at its back
            t = s * many + 0.8 * noise(x * 1.3, s * 0.4, s * 0, seed + k)
            l = l + much * ((t - cp.floor(t)) ** 1.6 - 0.45)
        ends = ramp_up(a, -1.02, -0.55) * (1 - ramp_up(a, 1.5, 2.1))
        high = tall * ends * (1 + 0.55 * l) * (1 - 0.35 * ramp_up(a, 0.4, 1.8))
        w = wide * (1 - 0.82 * cp.clip(q / cp.maximum(high, 0.05), 0, 1) ** 1.2) * (0.35 + 0.65 * ends) + 0.10 * noise(s * 2.2, q * 2, x * 0 + 5, seed + 2)
        mid = x + 0.12 * noise(s * 0.8, q * 0.8, x * 0, seed + 3) * q
        return cp.maximum(cp.maximum(cp.maximum(cp.abs(mid) - w, q - high), -0.15 - q), 0.08 - ends) * 0.55

    l = p.layer(Field(fn, p.lo + 0.05, p.hi - 0.05), "hair", 0.03)

    def strands(x, y, z, many, along, k):
        x, y, z = cp.broadcast_arrays(x, y, z)
        a, q = cp.arctan2(y + 0.4, z - 34.6), d(x, y, z)
        s = a * 3.6 - 0.55 * q
        return noise(s * many, q * along, cp.sign(x) * 3 + 0.5, seed + k)

    l.press(Field(lambda *q: strands(*q, 4.5, 0.6, 2) * 0.45 + strands(*q, 13, 0.8, 3) * 0.7, p.lo, p.hi), 0.045, 1.7)
    l.press(Field(lambda *q: strands(*q, 26, 1.2, 4), p.lo, p.hi), 0.028, 1.6)

    def stain(q):
        q = [cp.asarray(q[:, k], "f4") for k in range(3)]
        up = cp.clip(d(*q) / tall, 0, 1)
        k = 0.28 + 0.75 * up ** 0.7 + 0.22 * strands(*q, 4.5, 0.6, 2) + 0.30 * strands(*q, 13, 0.8, 3) + 0.30 * strands(*q, 26, 1.2, 4)
        return cp.asnumpy(cp.clip(k, 0.12, 1.9))[:, None] * np.ones(3)  # dyed, but not at the roots

    l.stain = stain
    return p


SWEPT = Comb((6.0, -0.9, 35.6), (0, 0.2, 34.4), 31, turn=0.30)


def swept(head, name="helmet_hair", tall=0.62):
    """Hair kept long on top and combed over to the wearer's right, on closely cropped sides. The strands run in arcs over
    the skull from one temple to the other: both ends of the comb lie on the cropped sides, out of sight."""
    p = Part(name, (-4.6, -6.0, 33.6), (4.2, 5.0, 40.8), 0.035, HEAD)
    d = skull(head, 0.12)
    cb = SWEPT

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        q = d(x, y, z)
        # the long part: a cap above a slanted line, lower on the side it falls to; its edge is the ends of locks
        low = 37.0 + 0.45 * x * (x > 0) + 0.40 * x * (x <= 0) + 0.05 * (y + 0.4) - 0.06 * cp.clip(y - 0.5, 0, 9) ** 2
        e = z - low + (0.34 * cb.noise(x, y, z, 5, 0.3, 4) + 0.34 * cb.noise(x, y, z, 14, 0.4, 5) + 0.16 * cb.noise(x, y, z, 34, 0.5, 9)) * cp.clip(0.9 - x, 0.25, 1)
        part = cp.exp(-(((x - 1.8 - 0.1 * y) / 0.13) ** 2)) * (y < 1.8)  # the parting
        s = cp.clip(e / cp.where(x > 1.2, 1.5, 1.6), 0, 1) ** 1.25  # the ends thin out, they do not stand off like a shelf
        wave = 0.14 * cb.noise(x, y, z, 3.0, 0.7, 6) + 0.07 * cb.noise(x, y, z, 8, 0.8, 7)
        over_ = tall * (0.45 + 0.55 * cp.clip((1.8 - x) / 2.0, 0, 1)) * (0.70 + 0.45 * cp.clip(-(y + 0.3) / 3.6, 0, 1))
        out = -0.05 + s * (over_ + wave) * (1 - 0.6 * part)
        return cp.maximum(cp.maximum(q - out, -0.16 - q), -e * 0.6) * 0.62

    comb_marks(p.layer(Field(fn, p.lo + 0.05, p.hi - 0.05), "hair", 0.03), cb)
    return p
