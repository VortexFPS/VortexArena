"""Cable tail: a thick corrugated hose out of a split clamp, a signal line wound along it, two collars, and a plug with a lit eye."""

from body import Body
from forms import *
from rig import Rig
from tail_spine import Way

SEX, TITLE, CLASS, ON = "male", "Cable tail", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"tail": {"at": (0, 5.6, 12.6), "reach": 2.1, "bone": "spine1", "rest": 0.1, "most": 3.0}}
VIEWS = {"gear": dict(angles=(180, (145, 15), (90, 0), (215, 25)), center=(9, 14, 1), height=32, width=32, px=1000)}
BONE = {"spine1": 1}
# Over the feet that kick up behind in Run, then down outside the left leg; the plug looks back at whoever follows.
PATH = [(0, 6.6, 12.6), (0.2, 10.4, 13.2), (2.4, 14.2, 13.4), (7.2, 16.8, 11.2), (11.2, 17.8, 6.2), (12.6, 18.6, 0), (12.2, 19.6, -5.4), (13.4, 21.0, -9.8), (16.4, 23.0, -11.8), (19.4, 25.6, -10.8)]
WAY = Way(PATH, face=(0.25, 1, 0.25))
END = WAY.long - 5.0  # where the plug begins
THICK = 1.26
PITCH = 1.86


def hose(way, a, b, radius, x=0.0, d=0.0, steps=None):
    """Everything within radius(s) of the line from a to b; x and d put it beside the line and may change with s."""
    n = steps or max(8, int((b - a) * 1.4))
    s = np.linspace(a, b, n + 1)
    fx, fd = (x if callable(x) else lambda q: x), (d if callable(d) else lambda q: d)
    q = np.array([way.at(k, fx(k), fd(k)) for k in s])

    def fn(X, Y, Z):
        best = along = None
        for i in range(n):
            o, e = q[i], q[i + 1] - q[i]
            px, py, pz = X - o[0], Y - o[1], Z - o[2]
            t = cp.clip((px * e[0] + py * e[1] + pz * e[2]) / float(e @ e), 0, 1)
            r = (px - t * e[0]) ** 2 + (py - t * e[1]) ** 2 + (pz - t * e[2]) ** 2
            k = s[i] + t * (s[i + 1] - s[i])
            if best is None:
                best, along = r, k
            else:
                near = r < best
                best, along = cp.where(near, r, best), cp.where(near, k, along)
        return (cp.sqrt(best) - radius(along)) * 0.9

    big = float(cp.max(radius(cp.linspace(a, b, 200)))) + 0.05
    return Field(fn, q.min(0) - big, q.max(0) + big)


def wave(s):
    """The corrugation: broad crests, narrow valleys."""
    k = cp.abs((s / PITCH) % 1 - 0.5) * 2
    return THICK - 0.21 * cp.clip((k - 0.5) / 0.42, 0, 1)


# the signal line winds slowly round the hose
turn = lambda s: 0.9 - 0.075 * s
LINE = dict(x=lambda s: (THICK + 0.1) * np.sin(turn(s)), d=lambda s: (THICK + 0.1) * np.cos(turn(s)))


def cable(p, a, b):
    l = p.layer(hose(WAY, a, b, wave), "rubber", 0.03)
    for i in range(int(np.ceil(a / PITCH)), int(b / PITCH) + 1):  # two fine lines round every crest
        g = WAY.ring((i + 0.5) * PITCH)
        l.press(Field(lambda *q, g=g: cp.abs(cp.abs(g.local(*q)[2]) - 0.17) - 0.045, *g.box(THICK + 0.1, THICK + 0.1, (-0.3, 0.3))), 0.07, 0.05)
    p.layer(hose(WAY, a, b, lambda s: 0.24 + 0 * s, **LINE), "accent", 0.0)
    return l


def tie(p, s):
    """A steel band that holds the line to the hose."""
    f = WAY.ring(s)
    g = Frame(WAY.at(s, LINE["x"](s) * 1.05, LINE["d"](s) * 1.05), f.w, WAY.at(s, LINE["x"](s), LINE["d"](s)) - WAY.at(s))
    p.layer(drum(f, THICK + 0.09, -0.17, 0.17, sides=12) | box(g, 0.36, 0.34, 0.26), "steel", 0.03)


def collar(p, s, big=1.0):
    """A two part collar: dark core between two rims, armour over it, a bolted lug at each side."""
    f = WAY.ring(s)
    r = (THICK + 0.24) * big
    l = p.layer(union(drum(f, r, -1.05, 1.05, sides=12), *[drum(f, r + 0.17, w - 0.14, w + 0.14, sides=12) for w in (-0.95, 0.95)]), "metal", 0.04)
    l.paint(drum(f, r + 0.05, -0.8, 0.8), "coat3")
    l = p.layer(drum(f, r + 0.36, -0.72, 0.72, sides=8, turn=22.5) - drum(f, r - 0.1, -2, 2, sides=8, turn=22.5), "coat", 0.05)
    c = plane(WAY.back(s, 0, r), 0.9)
    l.press(c.rect((0, 0), 0.42, 0.13, 0.08), 0.18, paint="void")
    for q in (1, -1):
        l.paint(c.rect((0, q * 0.5), 3, 0.07), "accent")
    g = [Frame(WAY.at(s, q * (r + 0.32), 0), WAY.axes(s)[2] * q, WAY.axes(s)[0]) for q in (1, -1)]
    m = p.layer(union(*[box(k, 0.42, 0.5, 0.3) for k in g]), "metal", 0.05)
    for k in g:
        p.bolt(m, Frame(k.point(0, 0, 0.3), k.w, k.u), 0.24)


def plug(p):
    """Nut, housing with three keys, and an eye behind a guard."""
    f = WAY.ring(END)
    across = lambda w, h, r=2.8: Field(lambda *q: cp.abs(f.local(*q)[2] - w) - h, *f.box(r, r, (0, 5.4)))
    p.layer(drum(f, THICK + 0.12, -0.8, 0.3, sides=18, taper=-0.1), "rubber", 0.05)
    l = p.layer(drum(f, THICK + 0.4, 0.1, 1.1, sides=12), "metal", 0.05)
    for w in (0.35, 0.6, 0.85):
        l.press(across(w, 0.035), 0.1)
    p.layer(drum(f, THICK + 0.1, 0.9, 1.6, sides=16), "coat3", 0.04)
    o = 2.05
    l = p.layer(drum(f, o, 1.4, 4.5, sides=8, turn=22.5, taper=-0.16) & drum(f, o + 0.5, 1.4, 4.6, sides=8, turn=22.5, taper=0.64), "coat", 0.06)
    l.cut(drum(f, 1.5, 3.8, 6, sides=20))
    for w in (1.85, 3.5):
        l.press(across(w, 0.028), 0.1)
    l.paint(across(2.12, 0.15), "accent")
    # keys along the housing
    keys = []
    for t in (90, 210, 330):
        c, s = np.cos(np.radians(t)), np.sin(np.radians(t))
        keys.append(Frame(f.point(c * (o - 0.02), s * (o - 0.02), 3.35), f.v * c + f.u * s, f.w))
    k = p.layer(union(*[box(g, 0.4, 1.45, 0.28) for g in keys]), "metal", 0.05)
    for g in keys:
        k.press(plane(Frame(g.point(0, 0, 0.28), g.w, g.u), 0.3).rect((0, -0.2), 0.12, 0.72, 0.1), 0.14, paint="void")
    # the eye
    e = p.layer(drum(f, 1.52, 3.4, 4.1, sides=20), "coat3", 0.03)
    c = plane(Frame(f.point(0, 0, 4.1), f.w, f.u), 0.4)
    e.press(c.disc((0, 0), 1.24).ring(0.12), 0.06, 0.04, paint="glow")
    b = Frame(f.point(0, 0, 4.0), f.w, f.u)
    p.layer(drum(b, 1.1, 0, 0.3, sides=16, taper=0.08), "metal", 0.03)
    p.layer(ball(f.point(0, 0, 3.06), 1.5) & drum(f, 0.95, 3.6, 5.2), "visor", 0.0)


TIES = (11.2, 24.8)
RINGS = (17.2, 32.4)


def run(name, a, b):
    def make(side):
        p = Part(name, *WAY.box(a, b, 2.6), 0.045, BONE)
        cable(p, a, b)
        for s in TIES:
            if a < s <= b:
                tie(p, s)
        for s, big in zip(RINGS, (1.0, 0.96)):
            if a < s <= b:
                collar(p, s, big)
        return p

    return make


def head(side):
    p = Part("tail_plug", *WAY.box(END - 0.8, END + 5.4, 3.9), 0.04, BONE)
    plug(p)
    return p


def seat(side):
    """Pad and plate on the back, a clamp in two halves about the hose, a boot that keeps it from kinking."""
    p = Part("tail_root", (-4.6, 3.4, 8.6), (4.8, 14.6, 17.4), 0.04, BONE)
    p.layer(box(Frame((0, 5.0, 12.7), (0, 1, 0)), 2.5, 1.75, 1.0, 0.4), "rubber", 0.1)
    v = {"a": (0, 6.0, 15.4), "b": (1.7, 6.0, 15.4), "c": (3.3, 5.9, 13.9), "d": (3.3, 5.9, 11.5), "e": (2.0, 6.0, 10.0), "f": (0, 6.0, 10.0)}
    p.layer(sheet(v, ["a b c d e f"], 0.45, inside=(0, 0, 12.8)), "coat3", 0.05)
    h = {"a0": (0, 6.35, 15.7), "b0": (1.5, 6.35, 15.7), "c0": (2.95, 6.25, 14.1), "d0": (2.95, 6.25, 11.4), "e0": (1.6, 6.35, 9.9), "f0": (0, 6.35, 9.9),
         "a1": (0, 7.35, 14.9), "b1": (1.25, 7.35, 14.9), "c1": (2.2, 7.3, 13.8), "d1": (2.2, 7.3, 11.6), "e1": (1.3, 7.35, 10.6), "f1": (0, 7.35, 10.6)}
    l = plate(p, sheet(h, ["a0 b0 b1 a1", "b0 c0 c1 b1", "c0 d0 d1 c1", "d0 e0 e1 d1", "e0 f0 f1 e1", "a1 b1 c1 d1 e1 f1"], 0.5, inside=(0, 5.5, 12.6)), "coat", (0.18, 0.12), sym=True)
    for s in (1, -1):
        for z in (14.35, 10.95):
            p.bolt(l, l.on((s * 1.9, 7.6, z), (0, -1, 0)), 0.24)
    r = Frame((0, 6.9, 15.35), (0, 0.6, 0.8), (0, -1, 0))
    l.press(plane(r, 0.8).text("C-9", (0, 0.05), 0.46), 0.02, paint="print")
    f = WAY.ring(1.6)
    p.layer(drum(f, 1.75, -1.4, 1.1, sides=18), "coat3", 0.05)
    o = drum(f, 2.12, -0.35, 0.95, sides=8, turn=22.5)
    l = p.layer(o, "metal", 0.06)
    l.press(Field(lambda *q: cp.abs(f.local(*q)[1]) - 0.07, *f.box(3, 3, (-1, 2))), 0.2, 0.05, paint="void")
    for q in (1, -1):
        g = Frame(f.point(q * 2.2, 0, 0.3), f.u, f.w)
        m = p.layer(box(g, 0.5, 0.52, 0.46, 0.08) - box(g, 1, 1, 0.07), "steel", 0.03)
        p.bolt(m, Frame(g.point(0, 0, 0.46), g.w, g.u), 0.27)
    b = p.layer(drum(f, 1.72, 0.9, 1.6, sides=18), "accent", 0.04)
    k = p.layer(hose(WAY, 2.6, 7.2, lambda s: THICK + 0.5 - 0.09 * (s - 2.6)), "rubber", 0.05)
    for j in range(5):
        k.press(Field(lambda *q, g=WAY.ring(3.65 + 0.62 * j): cp.maximum(cp.abs(g.local(*q)[2]) - 0.1, cp.abs(g.local(*q)[0]) - 1.12), *WAY.ring(3.65 + 0.62 * j).box(2, 2, (-0.2, 0.2))), 0.22, 0.05, paint="void")
    return p


PIECES = {"tail_root": seat, "tail_hose0": run("tail_hose0", 6.4, 17.2 + 1.1), "tail_hose1": run("tail_hose1", 18.0, 28.6), "tail_hose2": run("tail_hose2", 28.4, END + 0.2), "tail_plug": head}
SIDED = {}


def suit():
    return None
