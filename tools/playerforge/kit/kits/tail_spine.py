"""Spine tail: tapering scales of armour lapped over a rubber core, in an S down and back, with a blade at its end."""

from body import Body
from forms import *
from rig import Rig
from wings_serrated import ground

SEX, TITLE, CLASS, ON = "male", "Spine tail", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"tail": {"at": (0, 5.6, 12.6), "reach": 2.1, "bone": "spine1", "rest": 0.1, "most": 3.0}}
VIEWS = {"gear": dict(angles=(180, (145, 15), (90, 0), (215, 25)), center=(-6, 14, 3), height=30, width=32, px=1000)}
BONE = {"spine1": 1}
# Feet kick up to z 11 behind the figure in Run: the tail arches over them and drops outside its right leg.
PATH = [(0, 6.6, 12.6), (-0.2, 10.4, 13.4), (-2.6, 14.4, 13.6), (-6.6, 17.4, 11.2), (-9.6, 19.6, 5.8), (-10.0, 21.2, 0), (-11.6, 22.8, -5), (-15.8, 24.6, -7.4)]


class Way:
    """A line through points with a frame that rides along it: s along it, x to the side, d to its back.

    Its back looks up at the root and turns, between the lengths in `turn`, to look at whoever stands behind the figure."""

    def __init__(self, points, up=(0, 0, 1), face=(-0.25, 1, 0.25), turn=(4, 17)):
        p = curve(points, 40)
        self.s = np.r_[0, np.cumsum(np.linalg.norm(np.diff(p, axis=0), axis=1))]
        t = np.gradient(p, axis=0)
        self.p, self.t = p, t / np.linalg.norm(t, axis=1, keepdims=True)
        k = np.clip((self.s - turn[0]) / (turn[1] - turn[0]), 0, 1)[:, None]
        k = k * k * (3 - 2 * k)
        d = np.array(up, float) * (1 - k) + np.array(face, float) / np.linalg.norm(face) * k
        d -= self.t * (self.t * d).sum(1)[:, None]
        self.d = d / np.linalg.norm(d, axis=1, keepdims=True)
        self.long = self.s[-1]

    def look(self, a, s):
        q = np.array([np.interp(s, self.s, a[:, k]) for k in range(3)])
        return q

    def axes(self, s):
        t = self.look(self.t, np.clip(s, 0, self.long))
        d = self.look(self.d, np.clip(s, 0, self.long))
        t /= np.linalg.norm(t)
        d -= t * (t @ d)
        d /= np.linalg.norm(d)
        return t, d, np.cross(d, t)

    def at(self, s, x=0.0, d=0.0):
        t, e, side = self.axes(s)
        c = self.look(self.p, np.clip(s, 0, self.long)) + t * (s - np.clip(s, 0, self.long))
        return c + side * x + e * d

    def ring(self, s, x=0.0, d=0.0):
        """A frame that looks along the line."""
        t, e, _ = self.axes(s)
        return Frame(self.at(s, x, d), t, e)

    def back(self, s, x=0.0, d=0.0):
        """A frame that looks out of the line's back, up towards its end."""
        t, e, _ = self.axes(s)
        return Frame(self.at(s, x, d), e, t)


    def box(self, a, b, r):
        """The corners of what lies within r of the line from a to b."""
        q = np.array([self.at(s) for s in np.linspace(a, b, 24)])
        return tuple(q.min(0) - r), tuple(q.max(0) + r)


def stations(start, end, n, shrink):
    """Lengths that shrink evenly from the first to the last: the n + 1 places between them."""
    k = np.linspace(1, shrink, n)
    return start + (end - start) * np.r_[0, np.cumsum(k) / k.sum()]


def scale(p, way, s, long, w, end, accent=False, crest=1.0):
    """One vertebra: a dark body, a plate over its back that laps over the next one, a crest and a pin at each side."""
    a = lambda k, x, d: way.at(s + k * long, x * w, d * w)
    body = [a(k, x * i, d) for i in (1, -1) for k, m in ((0.06, 0.86), (0.84, 1.0)) for x, d in ((0.3 * m, -0.66 * m), (0.72 * m, -0.4 * m), (0.8 * m, 0.1), (0.4 * m, 0.55 * m))]
    p.layer(hull(body), "coat3", 0.05)
    v = {"k0": a(-0.06, 0, 0.84), "k1": a(1.2, 0, 1.08)}
    for n, k, x, d in (("s0", -0.02, 0.5, 0.64), ("e0", 0.02, 0.84, 0.06), ("l0", 0.1, 0.72, -0.36), ("s1", 0.98, 0.64, 0.82), ("e1", 0.8, 1.06, 0.12), ("l1", 0.62, 0.9, -0.42)):
        v[n], v[n + "'"] = a(k, x, d), a(k, -x, d)
    f = ["k0 s0 s1 k1", "s0 e0 e1 s1", "e0 l0 l1 e1"]
    f += [" ".join(q if q[0] == "k" else q + "'" for q in g.split()) for g in f]
    c = sheet(v, f, 0.2 * w, mirror=False, inside=a(0.5, 0, -0.5))
    l = plate(p, c, "coat", (0.11 + 0.05 * w, 0.05 + 0.04 * w), bevel=0.03)
    g = way.back(s + 0.5 * long, 0, w)
    back = plane(g, 1.2 * w)
    # the flanks are dark, and a hairline follows the edge that laps over
    for i in (1, -1):
        e = a(0.45, i, -0.1) - a(0.45, 0, -0.1)
        q = [a(0, i * 0.84, -0.02), a(0.12, i * 0.72, -0.9), a(0.9, i * 0.9, -0.9), a(0.84, i * 1.06, 0.02)]
        fr = Frame(a(0.45, i, -0.1), e, a(1, 0, 0) - a(0, 0, 0))
        l.paint(plane(fr, 0.8 * w).poly([((x - fr.o) @ fr.v, (x - fr.o) @ fr.u) for x in q]), "coat3")
    y = lambda k: (k - 0.5) * long
    l.press(back.line([(-1.3 * w, y(0.33)), (-0.6 * w, y(0.56)), (0, y(0.78)), (0.6 * w, y(0.56)), (1.3 * w, y(0.33))], 0.026), 0.1)
    if accent:
        y = lambda k: (k - 0.5) * long
        l.paint(back.line([(-1.3 * w, y(0.56)), (-0.64 * w, y(0.74)), (0, y(0.96)), (0.64 * w, y(0.74)), (1.3 * w, y(0.56))], 0.09 + 0.03 * w), "accent")
    if crest:
        h = crest
        q = [a(k, x, d) for x in (0.07, -0.07) for k, d in ((0.2, 0.8), (0.4, 0.98 + 0.16 * h), (1.16, 1.02 + 0.42 * h), (1.0, 0.9))]
        q += [a(k, x, d) for x in (0.13, -0.13) for k, d in ((0.16, 0.8), (1.04, 0.92))]
        p.layer(hull(q), "metal", 0.03)
    if w > 0.8:
        for i in (1, -1):
            e = np.array(a(0.45, i * 0.96, -0.1)) - a(0.45, 0, -0.1)
            p.bolt(l, l.on(a(0.42, i * 2, -0.12), -e), 0.17 * w)


def joints(p, way, s, w, long):
    """The rubber core where it shows between two vertebrae."""
    f = way.ring(s)
    l = p.layer(drum(f, 0.66 * w, -0.32 * long, 0.32 * long), "rubber", 0.05)
    for k in (-0.13, 0.0, 0.13):
        l.press(Field(lambda *q, k=k: cp.abs(f.local(*q)[2] - k * long) - 0.035 * long, *f.box(w, w, (-long, long))), 0.08, 0.08)


WAY = Way(PATH)
N = 14
S = stations(3.6, WAY.long - 0.4, N, 0.62)
WIDE = np.linspace(1.95, 0.92, N + 1)


def bones(first, last):
    def make(side):
        p = Part(f"tail_bones{first}", *WAY.box(S[first] - 0.4, S[last] + (8.4 if last == N else 0.6), 3.2 if first == 0 else 2.6), 0.045, BONE)
        for i in range(first, last):
            long = S[i + 1] - S[i]
            joints(p, WAY, S[i], WIDE[i], long)
            scale(p, WAY, S[i], long, WIDE[i], None, accent=i % 4 == 1)
        if last == N:
            tip(p)
        return p

    return make


def tip(p):
    """A leaf shaped blade with a ridge, in a collar."""
    s, w = S[-1], WIDE[-1]
    f = WAY.ring(s)
    joints(p, WAY, s, w, 1.2)
    l = p.layer(drum(f, 0.92 * w, 0.1, 1.15, sides=8, turn=22.5, taper=-0.1), "metal", 0.04)
    p.layer(drum(f, 0.98 * w, 0.42, 0.72, sides=8, turn=22.5), "accent", 0.03)
    g = WAY.back(s + 0.9)
    o = [(0.55, -0.2), (0.6, 0.7), (1.55, 1.7), (1.62, 2.2), (1.2, 4.6), (0.0, 8.2)]
    o += [(-x, y) for x, y in o[-2::-1]]
    l = p.layer(ground(g, o, 0.5, 0.04, 0.36), "steel", 0.02)
    c = plane(g, 1.5)
    l.paint(c.poly([(0.5, -0.3), (0.55, 0.8), (0.9, 1.9), (0.72, 4.1), (0, 6.0), (-0.72, 4.1), (-0.9, 1.9), (-0.55, 0.8), (-0.5, -0.3)]), "coat3")
    l.press(c.poly([(0.16, 1.5), (0.22, 2.4), (0, 4.2), (-0.22, 2.4), (-0.16, 1.5)]), 0.12, 0.05, paint="void")


def root(p, way, w, title="VT-3"):
    """The seat of a tail on the lower back: pad, plate, a housing with a collar, two rams that steer the first bones."""
    p.layer(box(Frame((0, 5.0, 12.7), (0, 1, 0)), 2.5, 1.75, 1.0, 0.4), "rubber", 0.1)
    v = {"a": (0, 6.0, 15.2), "b": (1.9, 6.0, 15.2), "c": (3.0, 5.9, 14.2), "d": (3.0, 5.9, 11.5), "e": (2.0, 6.0, 10.4), "f": (0, 6.0, 10.4)}
    p.layer(sheet(v, ["a b c d e f"], 0.45, inside=(0, 0, 12.8)), "coat3", 0.05)
    h = {"t0": (0, 6.3, 15.9), "t1": (1.0, 6.3, 15.9), "u0": (0, 8.3, 15.2), "u1": (1.05, 8.2, 15.1), "s0": (2.35, 6.2, 14.7), "s1": (2.15, 8.0, 14.0), "m0": (2.6, 6.2, 12.4), "m1": (2.35, 8.1, 12.4), "l0": (2.0, 6.2, 10.7), "l1": (1.85, 7.9, 11.0)}
    l = plate(p, sheet(h, ["t0 t1 u1 u0", "t1 s0 s1 u1", "s0 m0 m1 s1", "m0 l0 l1 m1"], 0.5, inside=(0, 6.8, 12.6)), "coat", (0.2, 0.13), sym=True)
    f = way.ring(1.5)
    p.layer(drum(f, 2.05, -1.2, 0.35, taper=0.12), "metal", 0.05)
    k = p.layer(drum(f, 1.72, 0, 0.75), "coat3", 0.04)
    k.press(plane(f).disc((0, 0), 1.6).ring(0.06), 0.1)
    p.layer(union(drum(way.ring(2.4), 1.3, -1, 1.5, sides=18), *[drum(way.ring(2.45 + 0.42 * i), 1.45, -0.12, 0.12, sides=18) for i in range(3)]), "rubber", 0.05)
    rods, ends = [], []
    for s in (1, -1):
        a, b = np.array((s * 2.75, 7.2, 12.2)), way.at(S[0] + 0.5, s * 1.75, -0.35)
        d = b - a
        n = np.linalg.norm(d)
        rods.append(drum(Frame(a, d), 0.22, 0, n, sides=8))
        ends += [drum(Frame(a, d), 0.38, -0.1, n * 0.55, sides=10), drum(Frame(a, (1, 0, 0)), 0.5, -0.42, 0.42, sides=12), drum(Frame(b, (1, 0, 0)), 0.36, -0.36, 0.36, sides=10)]
    p.layer(union(*rods), "steel", 0.02)
    p.layer(union(*ends), "metal", 0.04)
    return l


def seat(side):
    p = Part("tail_root", (-4.4, 3.4, 8.8), (4.4, 12.6, 17.0), 0.04, BONE)
    l = root(p, WAY, WIDE[0])
    r = Frame((0, 7.4, 15.55), (0, 0.35, 0.94), (0, -1, 0))
    l.press(plane(r, 0.8).text("VT-3", (0, 0.1), 0.42), 0.02, paint="print")
    return p


PIECES = {"tail_root": seat, "tail_bones0": bones(0, 5), "tail_bones5": bones(5, 10), "tail_bones10": bones(10, N)}
SIDED = {}


def suit():
    return None
