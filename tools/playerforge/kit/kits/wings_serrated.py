"""Serrated wings: three short knives a side, swept back, ground to bare metal along the cutting edge and toothed behind."""

from body import Body
from forms import *
from harness import mount
from rig import Rig
from wings_kestrel import joint, shrunk

SEX, TITLE, CLASS, ON = "male", "Serrated wings", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
_SEAT = {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.4, "most": 4.0}
SEATS = {"wings": _SEAT, "wings_mount": _SEAT}
VIEWS = {"gear": dict(angles=(180, (145, 12), (90, 0), (0, 5)), center=(0, 10, 25), height=34, width=38, px=1000)}
BONE = {"spine4": 1}

# A side's knives grow from a carrier that leans out and back: a outwards, b up, n off it to the rear.
_A, _B = np.radians(33), np.radians(10)
_a = np.array((np.cos(_A), np.sin(_A), 0))
_b = np.array((0, -np.sin(_B), np.cos(_B)))
_n = np.cross(_b, _a)
_n /= np.linalg.norm(_n)
_a = np.cross(_n, _b)
HUB = np.array((3.0, 8.9, 24.6))
W = Frame(HUB, _n, _b)

#          root (a, b)  angle  length  size  roll
KNIVES = [((1.9, 3.3), 60, 16.5, 1.08, 14),
          ((2.5, 0.2), 27, 15.0, 1.0, 14),
          ((1.9, -2.7), -7, 11.5, 0.84, 14)]


def grip(k):
    """The frame of a knife's root: up along the blade, sideways to its toothed side, out to the rear."""
    (a, b), angle, long, size, roll = KNIVES[k]
    q, r = np.radians(angle), np.radians(roll)
    d = _a * np.cos(q) + _b * np.sin(q)
    s = np.cross(_n, d)  # towards the teeth
    return Frame(HUB + _a * a + _b * b, _n * np.cos(r) + s * np.sin(r), d)


def ground(frame, outline, thick, edge, slope):
    """A blade: a flat of half thickness `thick` that falls off to `edge` towards the whole outline."""
    chart = plane(frame)
    flat = chart.poly(outline)
    q = np.array(outline, float)

    def fn(*p):
        d = flat.fn(*p)
        w = cp.abs(frame.local(*p)[2])
        return cp.maximum(d, (w - cp.minimum(thick, edge - d * slope)) / np.hypot(1, slope))

    m = np.abs(q).max(0)
    return Field(fn, *frame.box(m[0], m[1], (-thick, thick)))


def knife(p, k):
    _, _, long, z, _ = KNIVES[k]
    f = grip(k)
    c = lambda y, x: (x * z, y * long)  # y along the blade 0..1, x across it, + to the teeth
    lead = [c(-0.06, -1.15), c(0.12, -1.45), c(0.36, -1.62), c(0.58, -1.38), c(0.78, -0.62), c(0.92, 0.55), c(1.0, 1.75)]
    back = [c(0.86, 1.18), c(0.72, 1.05)]
    teeth = []
    for i in range(4):  # raked towards the root
        y = 0.70 - 0.115 * i
        teeth += [c(y - 0.012, 1.12 + 0.02 * i), c(y - 0.085, 1.82 - 0.06 * i), c(y - 0.105, 1.1 + 0.02 * i)]
    root = [c(0.16, 1.35), c(-0.06, 1.1)]
    edge = [tuple(q) for q in curve(lead, 3)]
    o = edge + back + teeth + root
    l = p.layer(ground(f, o, 0.27, 0.045, 0.3), "coat3", 0.02)
    chart = plane(f, 1.5)
    l.paint(chart.line([*edge, *back], 0.8), "steel")
    l.press(chart.line(edge, 0.88).ring(0.03), 0.08)
    # the teeth are touched up with a stone, the flat behind them has a fuller
    l.paint(chart.line([back[-1], *teeth], 0.16), "steel")
    l.press(chart.poly([c(0.22, -0.28), c(0.5, -0.32), c(0.7, 0.18), c(0.64, 0.4), c(0.22, 0.36)], 0.04), 0.12, 0.08, paint="void")
    # the clamp that holds the root
    g = Frame(f.point(0, 0, 0), f.w, f.u)
    w = 1.72 * z
    q = [(-w * 0.72, -1.7), (w * 0.62, -1.7), (w * 0.9, -0.6), (w * 0.84, 1.5), (0.1, 2.35), (-w * 0.8, 1.7), (-w * 0.94, -0.4)]
    h = p.layer(slab(g, q, -0.5, 0.52), "coat", 0.03)
    h.press(plane(g).poly(q).ring(0.09), 0.09, 0.18, detail=False)
    r = plane(g, 1.2)
    top = [(-w * 1.1, 1.06), (-w * 0.55, 1.2), (0.12, 1.62), (w * 0.6, 1.1), (w * 1.1, 0.78)]
    h.paint(r.line(top, 0.2), "accent")
    for t in (0.26, -0.26):
        h.press(r.line([(x, y + t) for x, y in top], 0.028), 0.1)
    h.press(r.rect((0.02, -0.1), 0.15, 0.75, 0.14), 0.18, paint="void")
    for x, y in ((-w * 0.52, -1.1), (w * 0.42, -1.05)):
        p.bolt(h, Frame(g.point(x, y, 0.52), g.w, g.u), 0.2)


def knives(side):
    p = Part("wings_knives", (2.6, 6.4, 18.0), (21.4, 24.4, 45.0), 0.045, BONE)
    for k in range(3):
        knife(p, k)
    return p


def carrier(side):
    """What the knives are bolted to: a plate like a shoulder blade over a dark frame, and the pivot that folds it."""
    p = Part("wings_carrier", (0.8, 6.0, 17.6), (8.4, 14.6, 32.0), 0.04, BONE)
    dark = [(-0.7, 2.2), (0.4, 4.3), (2.3, 4.6), (3.6, 2.4), (3.9, 0.0), (3.4, -2.6), (2.0, -4.0), (0.3, -3.6), (-0.7, -1.8)]
    p.layer(slab(W, dark, -0.75, -0.2), "coat3", 0.05)
    for k in range(3):  # a bracket under each clamp
        g = grip(k)
        a = HUB + _n * -0.45
        d = g.point(0, -0.4, -0.35) - a
        p.layer(box(Frame(a + d / 2, _n, d), 0.55, np.linalg.norm(d) / 2 + 0.3, 0.32, 0.05), "metal", 0.04)
    o = [(-0.9, 1.7), (-0.2, 3.7), (0.7, 4.1), (1.25, 2.7), (1.55, 0.5), (1.25, -1.6), (0.6, -3.3), (-0.2, -3.0), (-0.9, -1.4)]
    q = shrunk(o, 0.36)[1]
    v = {f"o{i}": W.point(x, y, 0.55) for i, (x, y) in enumerate(shrunk(o, 0)[0])} | {f"q{i}": W.point(x, y, 1.05) for i, (x, y) in enumerate(q)}
    n = len(o)
    l = plate(p, sheet(v, [" ".join(f"q{i}" for i in range(n))] + [f"o{i} o{(i + 1) % n} q{(i + 1) % n} q{i}" for i in range(n)], 0.6, mirror=False, inside=W.point(0.3, 0.3, -4)), "coat", None, bevel=0.05)
    c = plane(Frame(W.point(0, 0, 1.0), W.w, W.u), 0.8)
    for y in (2.55, 2.15, 1.75):
        l.press(c.line([(-0.25, y - 0.2), (0.75, y + 0.1)], 0.07), 0.16, paint="void")
    l.press(c.line([(-1.2, -1.55), (1.6, -1.2)], 0.028), 0.1)
    joint(p, Frame(W.point(0.3, 0, 1.0), W.w, W.u), 1.0, 0.36)
    return p


def centre(side):
    p = Part("wings_mount", (-5.6, 4.6, 16.4), (5.6, 12.4, 31.0), 0.04, BONE)
    mount(p, 2.7, 17.8, 28.4)
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.6, 7.0, 28.9), (2.2, 7.0, 27.0), (1.5, 7.0, 18.2), (1.2, 8.3, 28.6), (1.8, 8.5, 26.6), (1.0, 8.1, 18.5))])
    p.layer(core, "coat3", 0.06)
    # three keeled plates down the spine, each lapping over the next
    for z0, z1, w0, w1, y in ((29.9, 25.9, 1.15, 1.75, 9.5), (26.5, 22.5, 1.55, 1.45, 9.35), (23.1, 18.0, 1.3, 0.6, 9.2)):
        m = z1 + (z0 - z1) * 0.28
        v = {"a0": (0, y - 0.55, z0), "a1": (w0 * 0.6, y - 0.75, z0 - 0.2), "k0": (0, y + 0.25, m), "b1": (max(w0, w1), y - 0.95, m + 0.5), "c0": (0, y - 0.1, z1), "c1": (w1 * 0.55, y - 0.55, z1 + 0.8)}
        l = plate(p, sheet(v, ["a0 a1 k0", "a1 b1 k0", "k0 b1 c1", "k0 c1 c0"], 0.5, inside=(0, 4, m)), "coat", (0.16, 0.12), sym=True, bevel=0.035)
        r = rear(8)
        l.press(r.line([(0, m + 1.3), (0, m + 0.25)], 0.1), 0.14, 0.05, paint="glow")
        for s in (1, -1):
            l.press(r.line([(s * 0.1, z1 + 0.42), (s * w1 * 0.52, z1 + 1.22)], 0.09), 0.02, paint="accent")
    # arms to the carriers
    for s in (1, -1):
        g = W if s > 0 else mirrored(W)
        a, b = np.array((s * 0.9, 7.8, 24.4)), g.point(0.1 * s, 0, -0.6)
        for z in (1.5, -1.5):
            d = b - a
            p.layer(box(Frame((a + b) / 2 + (0, 0, z), d, (0, 0, 1)), 0.5, 0.62, np.linalg.norm(d) / 2 + 0.2, 0.08), "metal", 0.05)
        p.layer(drum(Frame(g.point(0, 0, -0.75), g.u), 0.55, -2.7, 2.7), "metal", 0.05)
    return p


PIECES = {"wings_mount": centre}
SIDED = {"wings_carrier": carrier, "wings_knives": knives}


def suit():
    return None
