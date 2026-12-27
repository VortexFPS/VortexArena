"""Barbed tail: heavy hooped shells with a raked barb at each side, and a sting that curls up from an armoured bulb."""

from body import Body
from forms import *
from rig import Rig
from tail_spine import Way, joints, root, stations

SEX, TITLE, CLASS, ON = "male", "Barbed tail", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"tail": {"at": (0, 5.6, 12.6), "reach": 2.1, "bone": "spine1", "rest": 0.1, "most": 3.0}}
VIEWS = {"gear": dict(angles=(180, (145, 15), (90, 0), (215, 25)), center=(-9, 14, 7), height=26, width=32, px=1000)}
BONE = {"spine1": 1}
# Over the feet that kick up behind in Run, down outside the right leg, and up again into the sting.
PATH = [(0, 6.6, 12.6), (-0.2, 10.4, 13.6), (-2.8, 14.4, 14.0), (-7.4, 17.5, 11.5), (-11.0, 19.6, 5.4), (-13.2, 21.4, 0.8), (-17.4, 23.0, 0.4), (-20.6, 23.8, 4.0), (-20.4, 24.2, 8.6), (-17.6, 24.6, 11.6)]
WAY = Way(PATH)
N = 9
S = stations(3.7, WAY.long - 11.6, N, 0.72)
WIDE = np.linspace(2.35, 1.4, N + 1)


def segment(p, i):
    way, s, long, w = WAY, S[i], S[i + 1] - S[i], WIDE[i]
    a = lambda k, x, d: way.at(s + k * long, x * w, d * w)
    # what carries the shell: a dark block between rubber
    body = [a(k, x * i, d) for i in (1, -1) for k, m in ((0.12, 0.88), (0.8, 0.96)) for x, d in ((0.36 * m, -0.7 * m), (0.76 * m, -0.38 * m), (0.84 * m, 0.1), (0.4 * m, 0.55 * m))]
    p.layer(hull(body), "coat3", 0.05)
    # the shell: narrow in front, a shoulder in the middle, cut back behind
    v = {}
    for n, k, x, d in (("k0", 0.0, 0, 0.8), ("k1", 0.46, 0, 1.12), ("k2", 1.06, 0, 1.0), ("s0", 0.02, 0.52, 0.66), ("s1", 0.46, 0.66, 0.9), ("s2", 1.0, 0.56, 0.84), ("e0", 0.06, 0.84, 0.04), ("e1", 0.5, 1.12, 0.1), ("e2", 0.86, 0.94, 0.08), ("l0", 0.14, 0.68, -0.44), ("l1", 0.48, 0.86, -0.52), ("l2", 0.76, 0.72, -0.46)):
        v[n] = a(k, x, d)
        if x:
            v[n + "'"] = a(k, -x, d)
    f = [f"{x}{j} {y}{j} {y}{j + 1} {x}{j + 1}" for x, y in ("ks", "se", "el") for j in (0, 1)]
    f += [" ".join(q if q[0] == "k" else q + "'" for q in g.split()) for g in f]
    l = plate(p, sheet(v, f, 0.24 * w, mirror=False, inside=a(0.5, 0, -0.4)), "coat", (0.12 + 0.05 * w, 0.06 + 0.04 * w), bevel=0.03)
    back = plane(way.back(s + 0.5 * long, 0, w), 1.3 * w)
    y = lambda k: (k - 0.5) * long
    # a channel along the back between two dark rails
    l.press(back.poly([(-0.2 * w, y(0.16)), (0.2 * w, y(0.16)), (0.15 * w, y(0.82)), (-0.15 * w, y(0.82))], 0.04), 0.16, 0.08, paint="coat3")
    for x in (-0.08, 0.08) if w > 1.7 else (0,):
        l.press(back.line([(x * w, y(0.26)), (x * w, y(0.7))], 0.035 * w), 0.14, paint="void")
    if i % 3 == 1:
        for s_ in (1, -1):
            l.paint(back.poly([(s_ * 0.3 * w, y(0.62)), (s_ * 1.25 * w, y(0.42)), (s_ * 1.25 * w, y(0.6)), (s_ * 0.3 * w, y(0.8))]), "accent")
    l.press(back.line([(-1.3 * w, y(0.24)), (-0.5 * w, y(0.36)), (-0.3 * w, y(0.36))], 0.026), 0.1)
    l.press(back.line([(1.3 * w, y(0.24)), (0.5 * w, y(0.36)), (0.3 * w, y(0.36))], 0.026), 0.1)
    # barbs, raked towards the sting
    cuffs, spikes, bare = [], [], []
    r = 0.9 - 0.02 * i
    for q in (1, -1):
        g = lambda *t, q=q: [a(k, q * x, d) for k, x, d in t]
        cuffs.append(hull(g((0.22, 0.9, 0.05), (0.72, 0.9, 0.05), (0.3, 0.92, 0.36), (0.66, 0.92, 0.36), (0.3, 0.92, -0.24), (0.66, 0.92, -0.24), (0.3, 1.24, 0.06), (0.8, 1.2, 0.06), (0.4, 1.24, 0.26), (0.72, 1.22, 0.26), (0.4, 1.24, -0.14), (0.72, 1.22, -0.14))))
        mid = g((0.3, 1.2, 0.06), (0.8, 1.18, 0.06), (0.55, 1.2, 0.25), (0.55, 1.2, -0.13))
        far = g((0.66, 1.72 * r + 0.1, 0.07), (0.98, 1.56 * r + 0.1, 0.07), (0.83, 1.64 * r + 0.1, 0.18), (0.83, 1.64 * r + 0.1, -0.04))
        spikes += [hull(mid + far), hull(far + g((1.5, 2.2 * r + 0.1, 0.1)))]
        bare.append(hull(g((0.1, 1.0, 0.5), (0.1, 1.0, -0.5), (0.9, 1.0, 0.5), (0.9, 1.0, -0.5), (0.4, 1.52, 0.5), (0.4, 1.52, -0.5), (1.0, 1.4, 0.5), (1.0, 1.4, -0.5))))
    p.layer(union(*cuffs), "coat3", 0.04)
    p.layer(union(*spikes), "steel", 0.02).paint(union(*bare), "metal")


def sting(p):
    """The bulb: a shell in two halves about a lit vial. The sting: a curved spike, ground to an edge inside and out."""
    s, w = S[-1], WIDE[-1]
    a = lambda k, x, d: WAY.at(s + k, x, d)
    joints(p, WAY, s, w, 1.5)
    f = WAY.ring(s)
    p.layer(drum(f, 0.98 * w, 0.2, 0.95, sides=8, turn=22.5), "metal", 0.04)
    core = [a(k, x * q, d) for q in (1, -1) for k, r in ((0.7, 0.8), (2.4, 1.35), (4.6, 0.7)) for x, d in ((0.45 * r, -0.95 * r), (0.95 * r, -0.4 * r), (0.95 * r, 0.4 * r), (0.45 * r, 0.95 * r))]
    k = p.layer(hull(core), "coat3", 0.05)
    # vials at the sides, in the gap between the halves
    p.layer(union(*[capsule(a(1.7, q * 1.22, 0), a(3.3, q * 1.12, 0), 0.3, 0.24) for q in (1, -1)]), "glow", 0.0)
    p.layer(union(*[drum(Frame(a(j, q * (1.2 - 0.05 * (j - 1.5)), 0), WAY.axes(s + j)[0]), 0.4, -0.1, 0.1, sides=8) for q in (1, -1) for j in (1.55, 2.5, 3.45)]), "metal", 0.02)
    for h, big in ((1, 1.0), (-1, 0.94)):
        v = {}
        for n, k, x, d in (("k0", 0.8, 0, 1.12), ("k1", 2.3, 0, 1.86), ("k2", 4.3, 0, 1.22), ("k3", 5.5, 0, 0.74), ("s0", 0.8, 0.62, 0.94), ("s1", 2.2, 1.02, 1.5), ("s2", 4.2, 0.62, 1.0), ("s3", 5.3, 0.34, 0.64), ("e0", 1.0, 1.12, 0.42), ("e1", 2.2, 1.62, 0.52), ("e2", 4.0, 1.06, 0.4), ("e3", 5.0, 0.62, 0.3)):
            v[n] = a(k, x * big, h * d * big)
            if x:
                v[n + "'"] = a(k, -x * big, h * d * big)
        g = [f"{x}{j} {y}{j} {y}{j + 1} {x}{j + 1}" for x, y in ("ks", "se") for j in (0, 1, 2)]
        g += [" ".join(q if q[0] == "k" else q + "'" for q in t.split()) for t in g]
        l = plate(p, sheet(v, g, 0.34, mirror=False, inside=a(2.5, 0, 0)), "coat", (0.2, 0.13), bevel=0.035)
        if h > 0:
            c = plane(WAY.back(s + 2.4, 0, 1.4), 1.2)
            l.press(c.poly([(-0.24, -0.9), (0.24, -0.9), (0.16, 1.2), (-0.16, 1.2)], 0.05), 0.16, 0.08, paint="void")
            l.paint(c.line([(-2, 1.0), (-0.5, 1.6), (0.5, 1.6), (2, 1.0)], 0.13) - c.rect((0, 1), 0.3, 2), "accent")
    p.layer(drum(WAY.ring(s + 4.9), 0.86, -0.3, 0.5, sides=8, turn=22.5, taper=0.14), "metal", 0.04)
    # the sting hooks over harder than the line of the tail
    t = np.linspace(0, 1, 7)
    r = 0.86 * (1 - t) ** 0.85 + 0.02
    ring = []
    for u, q in zip(t, r):
        c = lambda x, d, u=u: a(5.1 + 6.6 * u, x, d)
        ring.append([c(0, q * 1.35), c(q * 0.72, q * 0.2), c(-q * 0.72, q * 0.2), c(0, -q * 1.2)])
    l = p.layer(union(*[hull(x + y) for x, y in zip(ring, ring[1:])]), "steel", 0.02)
    l.paint(hull([WAY.at(s + 5.1 + j, x, d) for j, e in ((-0.4, 1.0), (1.7, 0.85)) for x in (e, -e) for d in (1.4, 0.16)]), "metal")


def bones(first, last):
    def make(side):
        p = Part(f"tail_bones{first}", *WAY.box(S[first] - 0.4, S[last] + 1.4, 4.6 if first == 0 else 4.0), 0.05, BONE)
        for i in range(first, last):
            long = S[i + 1] - S[i]
            joints(p, WAY, S[i] + 0.04 * long, WIDE[i] * 1.06, long * 1.2)
            segment(p, i)
        return p

    return make


def tip(side):
    p = Part("tail_sting", *WAY.box(S[-1] - 0.6, S[-1] + 12.2, 3.0), 0.042, BONE)
    sting(p)
    return p


def seat(side):
    p = Part("tail_root", (-4.4, 3.4, 8.8), (4.4, 12.6, 17.4), 0.04, BONE)
    l = root(p, WAY, WIDE[0])
    r = Frame((0, 7.4, 15.55), (0, 0.35, 0.94), (0, -1, 0))
    l.press(plane(r, 0.8).text("SCORPIO", (0, 0.1), 0.36), 0.02, paint="print")
    return p


PIECES = {"tail_root": seat, "tail_bones0": bones(0, 3), "tail_bones3": bones(3, 6), "tail_bones6": bones(6, N), "tail_sting": tip}
SIDED = {}


def suit():
    return None
