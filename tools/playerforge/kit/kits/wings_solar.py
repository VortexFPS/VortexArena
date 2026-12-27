"""Solar wings: five blades a side fan out of one hub, each thick at its lit spine and thin behind, with hexagon cells at the back."""

from body import Body
from forms import *
from harness import mount
from rig import Rig
from wings_kestrel import joint, shrunk

SEX, TITLE, CLASS, ON = "male", "Solar wings", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
_SEAT = {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.4, "most": 4.0}
SEATS = {"wings": _SEAT, "wings_mount": _SEAT}
VIEWS = {"gear": dict(angles=(180, (145, 12), (90, 0), (0, 5)), center=(0, 10, 25.5), height=40, width=46, px=1000)}
BONE = {"spine4": 1}

# A side's vanes lie on a plane that leans out and back: a outwards, b up, n off it to the rear.
_A, _B = np.radians(22), np.radians(9)
_a = np.array((np.cos(_A), np.sin(_A), 0))
_b = np.array((0, -np.sin(_B), np.cos(_B)))
_n = np.cross(_b, _a)
_n /= np.linalg.norm(_n)
_a = np.cross(_n, _b)
HUB = np.array((4.1, 9.6, 25.2))
W = Frame(HUB, _n, _b)

#        angle  reach  width  how far behind the hub's plane
VANES = [(64.0, 18.0, 0.92, 0.35),
         (49.5, 20.8, 1.0, 0.35),
         (35.0, 21.6, 1.04, 0.35),
         (20.5, 20.2, 1.0, 0.35),
         (6.0, 17.0, 0.88, 0.35)]
ROOT = 2.6  # where the blades begin, between the plates of the hub
CURL, LIFT = np.radians(8.5), np.radians(5)  # from joint to joint, in the wing's plane and off it
LEAN = np.radians(13.5)  # every blade is turned about its length, so that its thin edge passes behind the next one's spine

# Along a blade: part of its length, ahead of the middle, behind it, half the thickness of the spine and of the blade at it
SPAN = [(0.0, 0.5, 0.6, 0.3, 0.2),
        (0.36, 1.25, 2.05, 0.4, 0.23),
        (0.68, 1.5, 2.75, 0.36, 0.21),
        (0.87, 1.3, 1.75, 0.28, 0.16),
        (1.0, 0.62, -0.5, 0.1, 0.05)]


def hexes(chart, clip, pitch, r):
    """The lines between hexagon cells `pitch` wide, inside clip; r is their half width, or a function of the place."""
    w, h = pitch, pitch * 3 ** 0.5

    def shape(u, v):
        ax, ay = u % w - w / 2, v % h - h / 2
        bx, by = (u - w / 2) % w - w / 2, (v - h / 2) % h - h / 2
        d = lambda x, y: cp.maximum(cp.abs(x), cp.abs(x) * 0.5 + cp.abs(y) * 0.8660254)
        return w / 2 - cp.minimum(d(ax, ay), d(bx, by)) - (r(u, v) if callable(r) else r)

    f = Field(lambda x, y, z: shape(*chart.fn(x, y, z)), clip.lo, clip.hi)
    return f & clip


class Vane:
    """The places of one blade: across(i, x, h) is x behind its middle and h off its plane at station i."""

    def __init__(self, k):
        angle, reach, wide, off = VANES[k]
        self.wide, long = wide, reach - ROOT
        q, c, z, was = np.radians(angle), None, off, 0.0
        self.at, self.s, self.n, self.t = [], [], [], []
        c = np.array((np.cos(q), np.sin(q))) * ROOT
        for i, (u, *_) in enumerate(SPAN):
            j = min(max(i - 1, 0), 2)  # which of the three straight pieces leads up to this station
            t = q + CURL * (0.4 - j)
            c, z = c + np.array((np.cos(t), np.sin(t))) * (u - was) * long, z + np.sin(LIFT * j) * (u - was) * long
            was = u
            m = q + CURL * (0.4 - {0: 0, 1: 0.5, 2: 1.5}.get(i, 2))  # mitred at the joints
            d, s = _a * np.cos(m) + _b * np.sin(m), _a * np.sin(m) - _b * np.cos(m)
            self.at.append(HUB + _a * c[0] + _b * c[1] + _n * z)
            self.s.append(s * np.cos(LEAN) + _n * np.sin(LEAN))
            self.n.append(_n * np.cos(LEAN) - s * np.sin(LEAN))
            self.t.append(d)

    def across(self, i, x, h=0.0, along=0.0):
        return self.at[i] + self.s[i] * x + self.n[i] * h + self.t[i] * along

    def edge(self, i, x):
        """x from 0 at the nose to 1 at the thin edge."""
        _, a, b, _, _ = SPAN[i]
        return (-a + (a + b) * x) * self.wide

    def between(self, i, u, x, h=0.0):
        return self.across(i, self.edge(i, x), h) * (1 - u) + self.across(i + 1, self.edge(i + 1, x), h) * u


SPINE = 0.34  # the part of the width that is spine


def vane(p, k):
    b = Vane(k)
    last = len(SPAN) - 1

    def body(i):
        t, e = SPAN[i][4], b.edge
        return [b.across(i, e(i, x), s * h) for x, h in ((0.12, t), (SPINE, t), (1.0, 0.08)) for s in (1, -1)]

    def spine(i, grow=0.0, along=0.0):
        t, thin, e = SPAN[i][3], SPAN[i][4], b.edge
        return [b.across(i, e(i, x) + d * grow, s * (h + grow), along) for x, h, d in ((0.0, 0.07, -1), (0.09, t, -0.3), (0.2, t, 0.3), (SPINE, thin + 0.05, 1)) for s in (1, -1)]

    # the blade: thick by its spine, thin at the trailing edge
    l = p.layer(union(*(hull(body(i) + body(i + 1)) for i in range(last))), "coat3", 0.02)
    for i in range(last - 1):
        long = np.linalg.norm(b.at[i + 1] - b.at[i])
        for side in (1, -1):
            d = b.between(i, 1, 0.65) - b.between(i, 0, 0.65)
            w = np.cross(b.between(i, 0.5, 1) - b.between(i, 0.5, 0), d)
            w *= side * np.sign(w @ _n) / np.linalg.norm(w)
            f = Frame(b.between(i, 0.5, 0.65) + w * 0.5, w, d)
            c = plane(f, 0.49)
            on = lambda q: ((q - f.o) @ f.v, (q - f.o) @ f.u)
            m, w = 0.4 / long, 0.2 if i else 0.3
            if side > 0:
                # behind, a dark pane sunk into the blade; the cells on it are the colour of the visor, finer towards the spine
                pane = [on(b.between(i, u, x)) for u, x in ((m, SPINE + 0.09), (1 - m, SPINE + 0.09), (1 - m, 0.93), (m, 0.93 - (0.16 if i == 0 else 0)))]
                l.press(c.poly(pane), 0.07, 0.05, detail=False, paint="void")
                x0, x1 = sorted((pane[0][0], pane[2][0]))
                turn = pane[0][0] < pane[2][0]
                fine = lambda u, v, x0=x0, x1=x1, turn=turn: 0.028 + 0.08 * cp.clip(((u - x0) if turn else (x1 - u)) / (x1 - x0), 0, 1) ** 2
                l.paint(hexes(c, c.poly(shrunk(pane, 0.05)[1]), 0.94, fine), "visor")
            else:
                # ahead, open barbs that run back from the spine
                n = max(3, int(round(long / 0.95)))
                for q in range(1, n):
                    u = q / n
                    ends = [on(b.between(i, u - 0.05, SPINE + 0.12)), on(b.between(i, u + 0.04, 0.87 - 0.05 * (q % 2)))]
                    l.press(c.line(ends, 0.15), 0.09, 0.05, paint="void")
    # a coloured tip behind a groove
    d = b.t[last - 1]
    l.paint(half(-d, at=b.across(last - 1, 0, 0, 0.35)), "coat2")
    l.press(half(-d, at=b.across(last - 1, 0, 0, 0.33)) & half(d, at=b.across(last - 1, 0, 0, 0.39)), 0.06, 0.03)
    l.paint(polyseg([b.across(i, b.edge(i, SPINE + 0.045), s * SPAN[i][4]) for s in (1,) for i in range(1, last)], 0.09) | polyseg([b.across(i, b.edge(i, SPINE + 0.045), -SPAN[i][4]) for i in range(1, last)], 0.09), "accent")
    # the spine: thick, its nose lit
    l = p.layer(union(*(hull(spine(i) + spine(i + 1)) for i in range(last))), "coat", 0.03)
    l.paint(polyseg([b.across(i, b.edge(i, 0.0)) for i in range(1, last)], 0.13), "glow")
    # a steel knuckle round the spine at each joint, with a strap across the blade
    grips = []
    for i in (1, 2):
        grips.append(hull(spine(i, 0.07, -0.34) + spine(i, 0.07, 0.34)))
        strap = [b.across(i, b.edge(i, x), s * h, y) for x, h, y in ((SPINE - 0.05, SPAN[i][4] + 0.09, 0.3), (0.8, SPAN[i][4] * 0.45 + 0.07, 0.16)) for s in (1, -1) for y in (y, -y)]
        grips.append(hull(strap))
    l = p.layer(union(*grips), "steel", 0.03)
    for i in (1, 2):
        for s in (1, -1):
            f = Frame(b.across(i, b.edge(i, 0.19), s * SPAN[i][3]), b.n[i] * s, b.t[i])
            l.press(plane(f, 0.4).disc((0, 0), 0.17).ring(0.035), 0.08, 0.03, paint="void")


def fan(first, last, lo, hi):
    def make(side):
        p = Part(f"wings_vanes{first}", lo, hi, 0.045, BONE)
        for k in range(first, last):
            vane(p, k)
        return p

    return make


def gimbal(side):
    p = Part("wings_gimbal", (0.8, 6.6, 20.8), (11.4, 14.2, 31.8), 0.04, BONE)
    ways = [np.radians(q) for q, *_ in VANES]
    # the hub: every blade runs into it, between a plate ahead and a smaller one behind
    def lobes(r, dip, side=0.17):
        """An outline about the hub with a lobe over the root of each blade."""
        o = []
        for i, q in enumerate(ways):
            o += [(r * np.cos(q + s * side * 0.55), r * np.sin(q + s * side * 0.55)) for s in (1, -1)]
            if i < len(ways) - 1:
                m = (q + ways[i + 1]) / 2
                o.append((dip * np.cos(m), dip * np.sin(m)))
        q0, q1 = ways[0] + 0.42, ways[-1] - 0.42
        return [(1.9 * np.cos(q0), 1.9 * np.sin(q0))] + o + [(1.9 * np.cos(q1), 1.9 * np.sin(q1)), (-1.2, -1.5), (-1.7, 0.4)]

    for lo, hi, r, dip, mat in ((-1.02, -0.5, 6.5, 5.7, "coat2"), (1.12, 1.6, 5.4, 4.7, "coat")):
        s = 1 if lo > 0 else -1
        o = lobes(r, dip)
        l = p.layer(slab(W, o, lo, hi), mat, 0.05)
        f = Frame(HUB + _n * (hi if s > 0 else lo), _n * s, _b)
        c = plane(f, 0.3)
        flip = 1 if f.v @ W.v > 0 else -1
        l.press(c.poly([(x * flip, y) for x, y in o]).ring(0.12), 0.09, 0.1, detail=False)
        for q in ways:
            d = np.array((np.cos(q) * flip, np.sin(q)))
            l.press(c.line([d * 2.7, d * (r - 1.75)], 0.17), 0.14, paint="void")
            g = Frame(f.point(*(d * (r - 0.85)), 0), f.w, f.u)
            p.bolt(l, g, 0.27)
        l.press(c.disc((0, 0), 2.3).ring(0.05), 0.03, paint="accent")
    # between the plates a steel barrel, and stubs in which the blades sit
    core = [drum(W, 1.5, -1.25, 1.75)]
    for q in ways:
        d = _a * np.cos(q) + _b * np.sin(q)
        s = np.cross(_n, d)
        core.append(hull([HUB + d * r + s * x + _n * (0.32 + h) for r, w in ((1.0, 0.45), (4.6, 0.62)) for x in (w, -w) for h in (0.5, -0.5)]))
    p.layer(union(*core), "steel", 0.05)
    joint(p, Frame(HUB + _n * 1.8, _n, _b), 1.25)
    return p


def centre(side):
    p = Part("wings_mount", (-5.6, 4.6, 16.4), (5.6, 12.6, 31.0), 0.04, BONE)
    mount(p, 2.7, 17.8, 28.4)
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.9, 7.0, 28.8), (2.3, 7.0, 27.2), (1.5, 7.0, 18.4), (1.5, 8.4, 28.4), (2.0, 8.6, 26.8), (1.1, 8.2, 18.7))])
    p.layer(core, "coat3", 0.06)
    # cap above and cooler below the disc
    v = {"t0": (0, 8.4, 29.6), "t1": (1.2, 8.4, 29.6), "a0": (0, 9.5, 28.5), "a1": (1.35, 9.4, 28.5), "s": (2.1, 8.4, 28.3), "b0": (0, 9.5, 26.2), "b1": (1.5, 9.4, 26.2), "r": (2.3, 8.4, 26.2)}
    l = plate(p, sheet(v, ["t0 t1 a1 a0", "t1 s a1", "a0 a1 b1 b0", "a1 s r b1"], 0.6, inside=(0, 5, 27)), "coat", (0.16, 0.12), sym=True)
    r = rear(8.2)
    l.press(r.text("SOL-4", (0, 27.95), 0.5), 0.02, paint="print")
    v = {"a0": (0, 9.4, 23.0), "a1": (1.3, 9.3, 23.0), "s": (2.0, 8.3, 23.0), "b0": (0, 9.2, 20.4), "b1": (0.95, 9.1, 20.4), "r": (1.5, 8.2, 20.6), "c0": (0, 8.4, 18.4), "c1": (0.6, 8.4, 18.4), "q": (1.0, 8.0, 18.8)}
    l = plate(p, sheet(v, ["a0 a1 b1 b0", "a1 s r b1", "b0 b1 c1 c0", "b1 r q c1"], 0.6, inside=(0, 5, 21)), "coat", (0.16, 0.12), sym=True)
    for k in range(5):
        l.press(r.rect((0, 21.9 - 0.36 * k), 0.72 - 0.05 * k, 0.09, 0.08), 0.2, paint="void")
    l.press(r.poly([(-0.16, 20.0), (0.16, 20.0), (0.1, 18.9), (-0.1, 18.9)]), 0.12, 0.05, paint="glow")
    # the disc: a lens in a lit ring, in a toothed bezel
    f = Frame((0, 8.6, 24.8), (0, 1, 0))
    l = p.layer(drum(f, 2.35, -1.0, 1.35, sides=24, taper=0.18), "metal", 0.05)
    l.cut(drum(f, 1.72, 0.95, 3, sides=24))
    c = plane(f, 3)
    for k in range(24):
        t = np.radians(15 * k)
        l.press(c.line([(np.cos(t) * 1.92, np.sin(t) * 1.92), (np.cos(t) * 2.16, np.sin(t) * 2.16)], 0.045), 0.1, paint="void")
    l = p.layer(drum(f, 1.75, 0, 1.0, sides=24), "coat3", 0.03)
    l.press(c.disc((0, 0), 1.42).ring(0.11), 0.08, 0.05, paint="glow")
    p.layer(ball((0, 7.9, 24.8), 2.1) & drum(f, 1.3, 0.6, 2, sides=0), "visor", 0.0).press(hexes(c, c.disc((0, 0), 1.1), 0.5, 0.025), 0.05, 0.03, paint="coat3")
    # yokes out to the gimbals
    yoke = []
    for s in (1, -1):
        g = W if s > 0 else mirrored(W)
        a, b = np.array((s * 1.2, 7.9, 24.9)), g.point(0, 0, -0.75)
        y = Frame((a + b) / 2, b - a, (0, 0, 1))
        yoke += [box(y, 0.55, 0.95, np.linalg.norm(b - a) / 2 + 0.25), drum(g, 1.15, -1.5, -0.5, sides=18)]
    p.layer(union(*yoke), "metal", 0.06)
    return p


PIECES = {"wings_mount": centre}
SIDED = {"wings_gimbal": gimbal, "wings_vanes0": fan(0, 3, (3.6, 5.0, 25.0), (25.6, 21.6, 45.6)), "wings_vanes3": fan(3, 5, (5.2, 8.0, 18.6), (26.0, 21.6, 35.6))}


def suit():
    return None
