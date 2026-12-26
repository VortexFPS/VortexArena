"""Kestrel wings: folded mechanical raptor wings. An arm of three hubs carries seven overlapping blades under a
row of coverts; ahead, thick spars and a second, smaller row over the dark roots."""

from body import Body
from forms import *
from harness import mount
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Kestrel wings", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
_SEAT = {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.4, "most": 4.0}
SEATS = {"wings": _SEAT, "wings_mount": _SEAT}
VIEWS = {"gear": dict(angles=(180, (145, 12), (90, 0), (0, 5)), center=(0, 10, 23.5), height=38, width=42, px=1000)}
OUT = (0, 1, 0)
BONE = {"spine4": 1}

# The wing is drawn flat, as (outwards, up, off the plane) from the shoulder hub; the plane leans out and back.
_A, _B = np.radians(24), np.radians(13)
_a = np.array((np.cos(_A), np.sin(_A), 0))
_b = np.array((0, -np.sin(_B), np.cos(_B)))
_n = np.cross(_b, _a)
W = Frame((2.7, 8.9, 25.2), _n, _b)
SHOULDER, ELBOW, WRIST = (0.0, 0.0), (2.0, 6.6), (7.0, 11.4)
FLAT = plane(W, 6)


def at(a, b, n=0.0):
    return W.point(a, b, n)


def shrunk(pts, d):
    """A convex outline moved inwards by d (one number, or one for every edge)."""
    p = np.array(pts, float)
    z = np.roll(p, -1, 0)
    area = (p[:, 0] * z[:, 1] - p[:, 1] * z[:, 0]).sum()
    p = p if area > 0 else p[::-1]
    d = np.broadcast_to(d, len(p)) if area > 0 or np.isscalar(d) else np.roll(np.array(d)[::-1], -1)
    e = np.roll(p, -1, 0) - p
    n = np.c_[-e[:, 1], e[:, 0]] / np.linalg.norm(e, axis=1, keepdims=True)
    out = []
    for i in range(len(p)):
        m = np.array([n[i - 1], n[i]])
        out.append(np.linalg.solve(m, [n[i - 1] @ p[i] + d[i - 1], n[i] @ p[i] + d[i]]))
    return p, np.array(out)


def tile(p, pts, slope, low, high, mat, thick=0.4, chamfer=(0.16, 0.12), bevel=0.05, seams=()):
    """A faceted plate: the outline at height `low`, a flat top at `high`, slopes between them."""
    o, q = shrunk(pts, slope)
    k = len(o)
    v = {f"o{i}": at(*o[i], low) for i in range(k)} | {f"q{i}": at(*q[i], high) for i in range(k)}
    f = [" ".join(f"q{i}" for i in range(k))] + [f"o{i} o{(i + 1) % k} q{(i + 1) % k} q{i}" for i in range(k)]
    c = sheet(v, f, thick, mirror=False, inside=at(*o.mean(0), low - 4 * np.sign(high - low)))
    l = plate(p, c, mat, None, seams, bevel=bevel)
    l.press(c.cage.rim(chamfer[0] / 2), chamfer[1], chamfer[0])  # drawn only: the slopes give the shape
    return l, q


def joint(p, f, r, h=0.42):
    """A hub whose steps are drawn, not modelled, to keep the mesh light."""
    l = p.layer(drum(f, r, -0.6, h, sides=18), "metal", 0.03)
    c = plane(f, 2)
    l.press(c.disc((0, 0), r * 0.68).ring(r * 0.085), 0.2, 0.04, paint="rubber")
    l.press(c.poly([(np.cos(t) * r * 0.27, np.sin(t) * r * 0.27) for t in np.radians(np.arange(0, 360, 60))]), 0.2, 0.04, paint="void")
    for t in np.radians(np.arange(30, 390, 60)):
        l.press(c.disc((np.cos(t) * r * 0.43, np.sin(t) * r * 0.43), 0.05 * r), 0.1, 0.03, paint="void")
    return l


# ---- blades ------------------------------------------------------------------------------------------------

#         root on the arm   length  lean  width
BLADES = [((2.5, 6.9), 12.0, 0.0, 2.7),
          ((3.8, 8.2), 14.8, 2.5, 2.8),
          ((5.2, 9.4), 17.8, 5.5, 2.9),
          ((6.7, 10.2), 20.4, 9.0, 3.0),
          ((8.2, 10.2), 22.4, 13.0, 3.1),
          ((9.7, 9.5), 23.6, 17.5, 3.1),
          ((11.1, 8.5), 23.0, 22.5, 3.0)]


def place(i):
    root, long, lean, wide = BLADES[i]
    q = np.radians(lean)
    down, out = np.array((np.sin(q), -np.cos(q))), np.array((np.cos(q), np.sin(q)))
    tilt = np.tan(np.radians(11))

    def pos(u, v, lift=0.0):
        """u down the blade from 0 to 1, v across it from -1 (inside) to 1 (outside)."""
        s = v * wide / 2
        c = np.array(root) + down * u * long + out * (s - 1.1 * (u * u - u * 0.35))
        return at(*c, s * tilt + lift + 0.7 * u * u)

    return pos, root, long, down


def clasp(i):
    pos, _, long, _ = place(i)
    return hull([pos(0.385 + k * 0.28 / long, v, h) for k in (1, -1) for v, h in ((-1.02, -0.05), (-1.0, -0.7), (-0.8, -0.9), (-0.5, -0.8), (-0.2, -0.27), (-0.2, -0.05))])


def blade(p, i):
    pos, root, long, down = place(i)
    rows = [(-0.02, -0.55, 0.05, 0.6), (0.3, -0.9, 0.12, 0.92), (0.66, -1.0, 0.2, 1.0), (0.8, -0.98, 0.25, 0.98), (0.88, -0.62, 0.32, 0.92), (1.0, None, 0.5, None)]
    v, f = {}, []
    for k, (u, a, r, b) in enumerate(rows):
        if a is not None:
            v[f"a{k}"], v[f"b{k}"] = pos(u, a), pos(u, b)
        v[f"r{k}"] = pos(u, r, 0.26 if 0 < k < 5 else 0.1)
    for k in range(len(rows) - 2):
        f += [f"a{k} a{k + 1} r{k + 1} r{k}", f"r{k} r{k + 1} b{k + 1} b{k}"]
    f += ["a4 r5 r4", "r4 r5 b4"]
    c = sheet(v, f, 0.32, mirror=False, inside=at(*(np.array(root) + down * long / 2), -4))
    l = plate(p, c, "coat3", (0.2, 0.1), bevel=0.035)
    # the tip: a dark shoe behind an accent line that runs on from blade to blade
    cutline = [pos(0.70, -1.3, 0.2), pos(0.725, 0.21, 0.28), pos(0.70, 1.3, 0.2)]
    fr = Frame(pos(0.7, 0), np.cross(pos(0.7, 1) - pos(0.7, -1), pos(0.72, 0) - pos(0.7, 0)) * -1, pos(0.5, 0) - pos(0.7, 0))
    x = lambda q: (lambda e: (e @ fr.v, e @ fr.u))(np.array(q) - fr.o)
    pl = plane(fr, 2.5)
    a, b, c_ = map(x, cutline)
    # behind, the half outside the quill is the leading edge; ahead the spar is
    q0, q1 = x(pos(0, 0.05)), x(pos(1, 0.28))
    l.paint(plane(Frame(fr.o + fr.w * 0.02, fr.w, fr.u)).poly([q0, q1, (q1[0] + 9 * np.sign(c_[0]), q1[1]), (q0[0] + 9 * np.sign(c_[0]), q0[1])]) & half(-fr.w, at=pos(0.5, 0, -0.12)), "coat")
    tip = pl.poly([a, b, c_, (c_[0] * 1.5, c_[1] - 9), (a[0] * 1.5, a[1] - 9)])
    l.paint(tip, "coat2")
    # the roots are dark, up to a slanting line
    r0, r1 = x(pos(0.40, -1)), x(pos(0.34, 1))
    l.paint(plane(fr).poly([r0, r1, (r1[0] * 1.6, r1[1] + 12), (r0[0] * 1.6, r0[1] + 12)]), "rubber")
    l.press(pl.line([a, b, c_], 0.028), 0.1)
    d = np.array((0, 0.3))
    l.paint(pl.line([a + d, b + d, c_ + d], 0.13), "accent")
    # the quill: a flat metal rib along the ridge, thinner towards its end
    r = lambda u: 0.05 + 0.23 * u
    ends = [(-0.01, 0.2, 0.52), (0.6, 0.13, 0.42), (0.645, 0.08, 0.2)]
    rib = p.layer(hull([pos(u, r(u) + s * w, h) for u, w, h in ends for s in (1, -1)] + [pos(u, r(u) + s * (w + 0.1), 0.05) for u, w, h in ends for s in (1, -1)]), "metal", 0.03)
    for u in (0.52, 0.585):
        rib.press(polyseg([pos(u, r(u) - 0.4, 0.4), pos(u, r(u) + 0.4, 0.4)], 0.05), 0.08)
    # a long lightening slot on the inner half, dark inside
    s = [x(pos(u, v)) for u, v in ((0.36, -0.55), (0.36, -0.25), (0.6, -0.22), (0.63, -0.6))]
    l.press(pl.poly(s, 0.06), 0.13, 0.07, paint="void")
    # ahead, a thick spar along the inner edge: what the wing shows of its depth from the front
    rows = [(0.1, 0.5, 0.45), (0.5, 0.46, 0.5), (0.82, 0.3, 0.3)]
    spar = []
    for u, w, h in rows:
        i = -0.97 if u > 0.3 else -0.8
        spar.append([pos(u, i, -0.1), pos(u, i + 0.04, -0.3 - h * 0.6), pos(u, i + 0.2, -0.3 - h), pos(u, i + 0.2 + w * 0.45, -0.3 - h * 0.8), pos(u, i + 0.2 + w, -0.25), pos(u, i + 0.2 + w, -0.1)])
    spar.append([pos(0.93, -0.35, -0.2), pos(0.93, -0.3, -0.3), pos(0.93, -0.2, -0.2)])
    return l, union(*(hull(g + e) for g, e in zip(spar, spar[1:])))


def fan(first, last, lo, hi):
    def make(side):
        p = Part(f"wings_blades{first}", lo, hi, 0.045, BONE)
        spars = [blade(p, i)[1] for i in range(first, last)]
        p.layer(union(*spars), "coat", 0.03)
        # steel clasps where the spars leave the dark roots
        p.layer(union(*(clasp(i) for i in range(first, last))), "steel", 0.03)
        return p

    return make


# ---- arm ---------------------------------------------------------------------------------------------------

def arm(side):
    p = Part("wings_arm", (0.4, 6.0, 20.6), (18.4, 17.6, 41.4), 0.045, BONE)
    S, E, V = map(np.array, (SHOULDER, ELBOW, WRIST))
    # a dark bone from hub to hub
    def beside(r):
        u = [(b - a) / np.linalg.norm(b - a) for a, b in ((S, E), (E, V))]
        u = [u[0], u[0] + u[1], u[1]]
        return [q + np.array((d[1], -d[0])) * r / (np.linalg.norm(d) * (np.linalg.norm(d) / 2 if i == 1 else 1)) for i, (q, d) in enumerate(zip((S, E, V), u))]

    p.layer(slab(W, [*beside(0.6), *beside(-0.6)[::-1]], 0.2, 1.3), "coat3", 0.04)
    # the carrier: what holds the roots of the blades, seen from ahead over the shoulders
    under = [(1.6, 7.4), (3.0, 9.2), (6.6, 11.9), (8.2, 12.0), (12.2, 9.4), (12.5, 7.6), (11.4, 6.5), (8.6, 7.9), (6.4, 7.6), (3.4, 4.9), (1.8, 5.0)]
    f = slab(W, under, -1.25, -0.45)
    c = p.layer(f, "rubber", 0.06)
    c.press(FLAT.poly(under).grow(-0.42).ring(0.028), 0.1)
    # ahead of it a painted cap along the leading edge of the wing, with steel hubs at the elbow and the wrist
    edge = [(1.0, 6.9), (2.4, 9.7), (6.3, 12.7), (8.6, 12.8), (13.0, 9.8), (12.4, 8.7), (8.2, 11.3), (6.8, 11.2), (3.6, 8.7), (2.6, 6.6)]
    parts = [[edge[0], edge[1], edge[8], edge[9]], [edge[1], edge[2], edge[7], edge[8]], [edge[2], edge[3], edge[6], edge[7]], [edge[3], edge[4], edge[5], edge[6]]]
    cap = []
    for q in parts:  # each a wedge, thick at the outer edge
        cap.append(hull([at(*q[k], n) for k, n in ((0, 0.1), (1, 0.1), (0, -1.3), (1, -1.3), (2, -1.62), (3, -1.62), (2, -1.0), (3, -1.0))]))
    l = p.layer(union(*cap), "coat", 0.05)
    l.press(polyseg([at(*(np.array(edge[k]) * 0.45 + np.array(edge[9 - k]) * 0.55), -1.5) for k in range(5)], 0.05), 0.14, paint="accent")
    for k in (1, 2, 3):
        a, b = np.array(edge[k]), np.array(edge[9 - k])
        l.press(polyseg([at(*(a + (b - a) * e), n) for e, n in ((-0.1, -1.0), (0.3, -1.4), (1.1, -1.6))], 0.05), 0.12, 0.03)
    p.layer(union(*(drum(Frame(at(x, y, -1.3), -_n, _b), r, -0.2, 0.55, sides=12, taper=0.12) for x, y, r in ((3.0, 8.9, 0.72), (7.5, 11.95, 0.8)))), "steel", 0.04)
    # the second row: small coverts over the dark roots of the blades
    row = []
    for i, ((x, y), _, lean, wide) in enumerate(BLADES):
        q = np.radians(lean)
        down, out = np.array((np.sin(q), -np.cos(q))), np.array((np.cos(q), np.sin(q)))
        o = np.array((x, y)) + down * 1.5
        k = lambda u, v, n: at(*(o + down * u + out * v), n + v * 0.22)
        w, m = 0.98, 4.4 + 0.12 * i
        row.append(hull([k(u, v, n) for u, v, n in ((0, -w, -0.75), (0, w, -0.75), (0, 0.1, -1.15), (m * 0.62, -w, -0.9), (m * 0.62, w, -0.9), (m * 0.6, 0.0, -1.34), (m, 0.1, -1.0))] + [k(u, v, -0.55) for u, v in ((0, -w), (0, w), (m * 0.62, -w), (m * 0.62, w))]))
    l = p.layer(union(*row), "coat3", 0.04)
    for i, ((x, y), _, lean, wide) in enumerate(BLADES):
        q = np.radians(lean)
        down, out = np.array((np.sin(q), -np.cos(q))), np.array((np.cos(q), np.sin(q)))
        o = np.array((x, y)) + down * 1.5
        l.press(polyseg([at(*(o + down * u - out * 0.45), -1.15) for u in (1.6, 2.7)], 0.1), 0.12, 0.05, paint="void")
    for (x, y), _, lean, wide in BLADES:
        q = np.radians(lean)
        g = Frame(at(x + 0.9 * np.sin(q), y - 0.9 * np.cos(q), -1.25), -_n, _b * np.cos(q) - _a * np.sin(q))
        p.bolt(c, g, 0.24)
    # coverts: short plates over the roots of the blades
    for i, (root, long, lean, wide) in enumerate((((3.1, 7.7), 6.8, 1, 3.4), ((5.3, 9.6), 8.0, 5, 3.5), ((7.6, 10.4), 9.0, 11, 3.6), ((10.0, 9.4), 9.2, 18, 3.5))):
        q = np.radians(lean)
        down, out = np.array((np.sin(q), -np.cos(q))), np.array((np.cos(q), np.sin(q)))
        tilt = np.tan(np.radians(10))

        def pos(u, v, lift=0.0):
            s = v * wide / 2
            return at(*(np.array(root) + down * u * long + out * s), 0.62 + s * tilt + lift)

        v = {"a0": pos(0, -0.9), "r0": pos(0, 0.1, 0.2), "b0": pos(0, 0.95), "a1": pos(0.7, -1), "r1": pos(0.72, 0.15, 0.28), "b1": pos(0.78, 1), "a2": pos(0.86, -0.55), "t": pos(1, 0.35, 0.05), "b2": pos(0.9, 0.85)}
        c = sheet(v, ["a0 a1 r1 r0", "r0 r1 b1 b0", "a1 a2 t r1", "r1 t b2 b1"], 0.34, mirror=False, inside=at(*root, -4))
        l = plate(p, c, "coat2", (0.2, 0.1), ("a1 r1 b1",), bevel=0.04)
        g = l.on(pos(0.62, 0.58, 3), -_n, down[0] * _a + down[1] * _b)
        l.press(plane(g, 0.5).rect((0, 0), 0.09, 0.42, 0.08), 0.14, paint="void")

    # shells on the bones
    def shell(a, b, w0, w1, lo, hi, mat, ends=(1.0, 1.0)):
        d = (b - a) / np.linalg.norm(b - a)
        s = np.array((d[1], -d[0]))
        a, b = a + d * ends[0], b - d * ends[1]
        pts = [a - s * w0 * 0.6, a + s * w0 * 0.6, a + s * w0 + d * 0.5, b + s * w1 - d * 0.5, b + s * w1 * 0.6, b - s * w1 * 0.6, b - s * w1 - d * 0.5, a - s * w0 + d * 0.5]
        l, q = tile(p, pts, 0.42, lo, hi, mat)
        m = (a + b) / 2
        g = Frame(at(*m, hi), _n, d[0] * _a + d[1] * _b)
        l.press(plane(g, 0.6).rect((0, 0), 0.13, np.linalg.norm(b - a) * 0.24, 0.12), 0.16, paint="void")
        return l

    shell(S, E, 1.2, 1.0, 1.0, 1.7, "coat", (1.4, 1.25))
    shell(E, V, 1.05, 1.2, 1.0, 1.7, "coat", (1.25, 1.3))
    # the ram that folds the wing: from the upper arm to the wrist, above the forearm
    a, b = at(0.55, 7.2, 1.0), at(5.4, 12.0, 1.0)
    d = b - a
    n = np.linalg.norm(d)
    p.layer(drum(Frame(a, d, _n), 0.27, n * 0.5, n, sides=8, turn=22.5), "steel", 0.03)
    l = p.layer(drum(Frame(a, d, _n), 0.47, 0.3, n * 0.6, sides=8, turn=22.5), "metal", 0.03)
    l.paint(half(d, at=a + d * 0.52) & ~half(d, at=a + d * 0.45), "accent")
    for q in (a, b):
        p.layer(drum(Frame(q, _n, _b), 0.55, -0.5, 0.45, sides=8, turn=22.5), "metal", 0.04)
    # hubs
    for c, r in ((S, 1.4), (E, 1.25)):
        f = Frame(at(*c, 1.15), _n, _b)
        joint(p, f, r)
    # the wrist's shield
    wrist = [(5.6, 12.4), (7.7, 13.4), (10.4, 12.1), (12.6, 9.6), (12.3, 8.0), (10.2, 8.5), (7.2, 9.7), (5.8, 10.9)]
    l, q = tile(p, wrist, (0.6, 0.6, 0.6, 0.5, 0.5, 0.7, 0.7, 0.6), 1.15, 2.0, "mark", 0.45)
    l.press(FLAT.line([(9.3, 13.4), (8.9, 8.0)], 0.028), 0.1)
    for k in range(3):
        l.press(FLAT.rect((10.0 + 0.62 * k, 10.35 - 0.34 * k), 0.12, 0.62, 0.05, -20), 0.02, paint="accent" if k == 0 else "print")
    joint(p, Frame(at(7.55, 11.5, 1.9), _n, _b), 1.05, 0.35)
    # the thumb: a small blade of its own along the leading edge
    v = {"a": at(10.6, 11.7, 0.75), "b": at(12.7, 10.6, 0.7), "c": at(15.9, 4.0, 0.95), "d": at(13.0, 6.3, 0.75), "r0": at(11.9, 10.0, 1.15), "r1": at(13.9, 6.4, 1.2)}
    l = plate(p, sheet(v, ["a b r0", "b c r1 r0", "c d r1", "d a r0 r1"], 0.46, mirror=False, inside=at(12, 8, -4)), "metal", (0.2, 0.09), bevel=0.035)
    return p


def centre(side):
    p = Part("wings_mount", (-5.6, 4.6, 16.4), (5.6, 12.4, 31.0), 0.045, BONE)
    mount(p, 2.7, 17.8, 28.4)
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.8, 7.0, 28.6), (2.2, 7.0, 27.2), (1.5, 7.0, 18.6), (1.4, 8.3, 28.2), (1.7, 8.5, 26.8), (1.1, 8.1, 18.8))])
    p.layer(core, "coat3", 0.06)
    v = {"t0": (0, 8.2, 29.6), "t1": (0.9, 8.2, 29.6), "t2": (1.75, 7.9, 28.6), "u0": (0, 9.5, 27.8), "u1": (0.8, 9.5, 27.8), "e1": (2.0, 8.3, 27.0), "m0": (0, 9.7, 23.6), "m1": (0.9, 9.7, 23.6), "e2": (1.85, 8.3, 23.4), "c0": (0, 8.6, 18.6), "c1": (0.55, 8.6, 18.6), "e3": (1.0, 8.0, 19.0)}
    c = sheet(v, ["t0 t1 u1 u0", "t1 t2 e1 u1", "u0 u1 m1 m0", "u1 e1 e2 m1", "m0 m1 c1 c0", "m1 e2 e3 c1"], 0.55, inside=(0, 5, 24))
    l = plate(p, c, "coat", (0.18, 0.13), ("m0 m1 e2",), sym=True)
    r = rear(8)
    l.press(r.poly([(-0.42, 27.2), (0.42, 27.2), (0.5, 25.6), (-0.5, 25.6)]).ring(0.028), 0.1)
    l.press(r.text("K7", (0, 26.42), 0.6), 0.02, paint="print")
    for k in range(4):
        l.press(r.rect((0, 25.0 - 0.32 * k), 0.42, 0.07, 0.06), 0.18, paint="void")
    l.press(r.poly([(-0.2, 22.9), (0.2, 22.9), (0.12, 19.6), (-0.12, 19.6)]), 0.14, 0.05, paint="glow")
    # yokes that carry the shoulder hubs
    f = Frame(at(0, 0, 0.2), _n, _b)
    for s in (1, -1):
        g = f if s > 0 else mirrored(f)
        p.layer(drum(g, 1.0, -1.1, 0.9), "metal", 0.05)
        a, b = np.array((s * 1.0, 7.7, 25.0)), g.point(0, 0, -0.4)
        p.layer(box(Frame((a + b) / 2, b - a, (0, 0, 1)), 0.6, 0.95, np.linalg.norm(b - a) / 2 + 0.2, 0.12), "metal", 0.05)
    return p


PIECES = {"wings_mount": centre}
SIDED = {"wings_arm": arm, "wings_blades0": fan(0, 4, (2.2, 7.0, 10.0), (14.0, 17.4, 39.0)), "wings_blades4": fan(4, 7, (7.6, 10.0, 6.0), (23.4, 22.4, 39.0))}


def suit():
    return None
