"""Meridian: vanguard armour. Blue ceramic plates over a ribbed undersuit, gold marks, one wide visor."""

import numpy as np

from body import Body, Limb
from forms import *
from gloves import Wrist, dye_hands, gloves
from preview import looks
from rig import Rig
import sculpt as SCULPT

SEX = "male"
LOOK = looks({"coat2": ("7A7D82", 0.34, 0.85)})
B = Body(SEX)
R = Rig()
F = Fit(B, R)
# the suit ends inside the sleeve round the neck
HIDE = lambda c: (np.abs(c[:, 0]) < 4) & (c[:, 2] > 28.3 + 0.22 * (c[:, 1] + 2.4))
BARE = HIDE  # the same in the game
REFIT = {"pauldron": (0.9, (0, 0, 0.25)), "thigh": (0.93, (-0.4, 0, 0)), "hanger": (0.92, (-0.5, 0, 0.1))}  # smaller plates on narrower shoulders, and closer ones on the hips


def eased(verts, faces, r, mirror=False):
    """The same cage with the corners of its outline rounded: each becomes five points on a curve, at most r along either edge.
    The middle point keeps the corner's name."""
    v = {n: np.array(q, float) for n, q in verts.items()}
    f = [q.split() if isinstance(q, str) else list(q) for q in faces]
    owner = {}
    for i, g in enumerate(f):
        for a, b in zip(g, [*g[1:], g[0]]):
            owner.setdefault(frozenset((a, b)), []).append(i)
    edges = {}
    for e, k in owner.items():
        if len(k) == 1 and not (mirror and all(abs(v[n][0]) < 1e-6 for n in e)):
            for n in e:
                edges.setdefault(n, []).append((next(m for m in e if m != n), k[0]))
    out, swap = dict(v), []
    for n, e in edges.items():
        if len(e) != 2 or (mirror and abs(v[n][0]) < 1e-6):
            continue
        d = [v[m] - v[n] for m, _ in e]
        far = [np.linalg.norm(q) for q in d]
        if d[0] @ d[1] / (far[0] * far[1]) < -np.cos(np.radians(14)):
            continue
        a, b = (v[n] + q * min(r / k, 0.42) for q, k in zip(d, far))
        bend = lambda t: a * (1 - t) ** 2 + 2 * v[n] * t * (1 - t) + b * t * t
        out[n] = bend(0.5)
        for i, t in enumerate((0.0, 0.25, 0.75, 1.0)):
            out[f"{n}~{i}"] = bend(t)
        swap.append((n, e))
    for n, ((ma, fa), (mb, fb)) in swap:
        for i in {fa, fb}:
            g = f[i]
            k = g.index(n)
            row = [f"{n}~0", f"{n}~1", n, f"{n}~2", f"{n}~3"] if fa == fb else [f"{n}~0", f"{n}~1", n] if i == fa else [n, f"{n}~2", f"{n}~3"]
            before = g[k - 1].split("~")[0]  # which way round this face runs
            ahead = before == (ma if i == fa else None) or (i != fa and before != mb)
            f[i] = g[:k] + (row if ahead else row[::-1]) + g[k + 1 :]
    return out, [" ".join(g) for g in f], {n: v[n] - out[n] for n, _ in swap}


def rounded(verts, faces, thick, mirror, grow, inside, ease):
    if not ease:
        return sheet(verts, faces, thick, mirror, grow, inside)
    v, f, off = eased(verts, faces, ease, mirror)
    c = sheet(v, f, {n: thick.get(n.split("~")[0], thick.get("*", 0.4)) for n in v} if isinstance(thick, dict) else thick, mirror, grow, inside)
    for n, d in off.items():  # lines, panels and mixes still count from the sharp corners
        c.cage.at[n] = np.array(c.cage.at[n]) + d
    return c


def S(verts, faces, thick, mirror=True, grow=0.1, inside=None, ease=0.0):
    return rounded(verts, faces, thick, mirror, grow, inside, ease)


def shield(limb, t, verts, faces, thick, grow=0.1, ease=0.0):
    """A plate on a limb; t is somewhere along the limb behind it."""
    return rounded(verts, faces, thick, False, grow, limb.axis(t), ease)


def groove(l, points, r=0.024, depth=0.09):
    """A panel line through points near the plate, cut straight down, so that it is as deep over a rounded crease as beside it."""
    at = [l.on(q) for q in points]
    n = np.mean([f.w for f in at], 0)
    fr = Frame(np.mean([f.o for f in at], 0), n)
    l.seam(plane(fr, 1.0).line([tuple((q - fr.o) @ np.stack([fr.v, fr.u], 1)) for q in np.array(points)], r), depth)


def bolts(p, l, points, r=0.24, along=(0, 1, 0), sym=True):
    for x, y, z in points:
        for s in (1, -1) if sym else (1,):
            p.bolt(l, (x * s, y, z), r, along=(along[0] * s, *along[1:]))


def bellows(skin, gap, phase, pitch, depth, lo, hi):
    """A closed sleeve of round folds with sharp valleys between them; `gap` and `depth` may change from place to place."""
    def fn(x, y, z):
        g = gap(x, y, z)
        fold = cp.abs(cp.sin(cp.pi * phase(x, y, z) / pitch)) ** 0.7
        return skin(x, y, z) - g + cp.clip(g - 0.16, 0, depth) * (1 - fold)
    return Field(fn, lo, hi)


def chest(side):
    p = Part("chest", (-7, -8, 17.4), (7, 1, 28.8), 0.04, {"spine4": 1})
    c = S({
        "a0": (0, -5.15, 25.8), "a1": (0.93, -5.12, 25.8), "a2": (3.0, -4.05, 26.75), "a3": (4.45, -3.15, 26.4),
        "s1": (5.05, -3.75, 24.3), "s2": (5.25, -3.45, 23.0), "r1": (5.34, -2.95, 24.2), "r2": (5.52, -2.65, 23.2), "b4": (4.75, -4.45, 22.35), "b3": (3.9, -5.15, 21.5),
        "b2": (2.2, -6.35, 22.1), "b1": (1.28, -6.55, 22.85), "b0": (0, -6.6, 22.85), "n0": (0, -5.95, 24.1), "n1": (1.08, -5.92, 24.1)},
        ["a0 a1 n1 n0", "n0 n1 b1 b0", "a1 a2 a3 s1 b2 b1 n1", "s1 s2 b4 b3 b2", "s1 r1 r2 s2"], 0.62)
    l = plate(p, c, "coat", (0.24, 0.17), ("a1 n1 b1",), sym=True, pad=B, inset=0.3)
    step(l, c, "s1 s2 b4 b3 b2", 0.11, 0.02, 0.8, sym=True)
    l.seam(polyseg([(4.62, -3.3, 26.1), (4.25, -4.0, 25.55)], 0.028).sym(), 0.1)
    l.press(polyseg([(1.35, -6.4, 23.2), (2.1, -5.4, 24.6)], 0.035).sym(), 0.05)
    for s in (1, -1):
        f = l.on((3.95 * s, -9, 26.2), (0, 1, 0))
        recess(l, f, 0.36, 0.13, 0.22, turn=18 * s)
    bolts(p, l, [(4.75, -9, 23.3)], 0.3)
    # stencils: number on the left breast, rank bars on the right
    l.paint(front(0).text("MRD-07", (3.2, 25.1), 0.52, flip=True), "print")
    l.paint(front(0).rect((3.2, 24.56), 1.2, 0.055), "print")
    for k in range(3):
        l.paint(front(0).line([(-3.95, 24.35 + 0.3 * k), (-3.4, 24.65 + 0.3 * k), (-2.85, 24.35 + 0.3 * k)], 0.075), "accent" if k == 2 else "print")
    # collar plate
    c = S({
        "t0": (0, -3.95, 27.85), "t1": (0.95, -3.95, 27.85), "t2": (2.35, -3.2, 27.75), "e": (2.85, -2.95, 27.15),
        "b0": (0, -4.95, 26.5), "b1": (0.95, -4.92, 26.5), "c0": (0, -4.85, 26.05), "c1": (0.95, -4.82, 26.05), "ce": (2.95, -3.0, 26.75)},
        ["t0 t1 b1 b0", "t1 t2 e b1", "b0 b1 c1 c0", "b1 e ce c1"], 0.42)
    l = plate(p, c, "mark", (0.16, 0.10), ("t1 b1",), sym=True, pad=B, inset=0.22)
    l.press(front(0).rect((0, 26.95), 0.62, 0.05, 0.04), 0.1, paint="void")
    l.press(front(0).rect((0, 26.28), 0.6, 0.12, 0.06), 0.16, paint="void")
    # belly plate, tucked under the chest
    c = S({
        "t0": (0, -5.35, 22.6), "t1": (1.15, -5.3, 22.6), "t2": (3.3, -4.85, 21.25), "s": (4.35, -4.25, 20.3), "b4": (3.95, -4.35, 19.3),
        "b3": (2.9, -5.05, 18.6), "b2": (2.0, -5.65, 19.35), "b1": (1.15, -6.0, 19.75), "b0": (0, -6.05, 19.75)},
        ["t0 t1 b1 b0", "t1 t2 b2 b1", "t2 s b4 b3 b2"], 0.52)
    l = plate(p, c, "coat", (0.22, 0.14), ("t1 b1",), sym=True, pad=B, inset=0.26)
    step(l, c, "t2 s b4 b3 b2", 0.1, 0.02, 0.8, sym=True)
    bolts(p, l, [(3.82, -9, 20.1), (3.5, -9, 19.62)], 0.15)
    return p


def back(side):
    p = Part("back", (-6, 1, 18), (6, 9, 30.8), 0.04, {"spine4": 1})
    A = (0, -1, 0)
    c = S({
        "t0": (0, 5.25, 28.1), "t1": (1.75, 5.25, 28.1), "t2": (2.55, 5.3, 27.2), "t3": (4.0, 5.05, 26.4), "w1": (4.35, 5.25, 24.6),
        "w2": (3.85, 5.75, 23.5), "w3": (4.1, 5.45, 22.2), "w4": (3.4, 5.6, 21.15), "x2": (1.85, 6.35, 22.1), "x1": (1.08, 6.65, 22.65), "x0": (0, 6.7, 22.65),
        "u0": (0, 6.35, 26.3), "u1": (1.1, 6.3, 26.3), "v0": (0, 6.85, 24.6), "v1": (1.1, 6.8, 24.6), "v2": (2.6, 6.45, 24.75)},
        ["t0 t1 u1 u0", "u0 u1 v1 v0", "t1 t2 t3 w1 v2 v1 u1", "v0 v1 x1 x0", "v1 v2 w1 w2 x2 x1", "w2 w3 w4 x2"], 0.62)
    l = plate(p, c, "coat", (0.24, 0.17), ("w1 v2 v1",), sym=True, pad=B, inset=0.3)
    step(l, c, "u0 u1 v1 v0", -0.16, -0.02, 0.5, sym=True, wall=0.12)
    step(l, c, "w2 w3 w4 x2", 0.11, 0.02, 0.8, sym=True)
    l.seam(c.cage.line("t1 u1", 0.028).sym(), 0.1)
    l.press(rear(2).rect((0, 27.45), 0.8, 0.12, 0.08), 0.24, paint="void")
    l.press(rear(2).rect((0, 25.45), 0.78, 0.6, 0.12).ring(0.035), 0.07)
    l.paint(rear(2).poly([(-1.42, 24.42), (1.42, 24.42), (1.62, 23.6), (1.36, 22.8), (-1.36, 22.8), (-1.62, 23.6)]), "accent")
    l.paint(rear(2).text("07", (0, 23.62), 0.95), "coat3")
    bolts(p, l, [(1.9, 14, 24.15)], 0.33, along=A)
    bolts(p, l, [(3.62, 14, 22.05), (3.32, 14, 21.68)], 0.14, along=A)
    c = S({
        "a0": (0, 5.75, 22.9), "a1": (1.05, 5.75, 22.9), "a2": (2.6, 5.35, 22.2), "a3": (2.95, 5.1, 20.8), "a4": (1.45, 5.0, 19.0), "a5": (1.0, 5.05, 19.0), "a6": (0, 5.05, 19.0),
        "m0": (0, 5.85, 20.9), "m1": (1.05, 5.8, 20.9)},
        ["a0 a1 m1 m0", "m0 m1 a5 a6", "a1 a2 a3 a4 a5 m1"], 0.45)
    l = plate(p, c, "coat", (0.19, 0.13), ("a1 m1 a5",), sym=True, pad=B)
    slots(l, l.on((0, 14, 20.7), A), 3, 0.42, 0.06, 0.32)
    c = S({
        "a0": (0, 5.05, 29.2), "a1": (1.55, 4.8, 29.2), "a2": (3.0, 3.65, 28.6), "a3": (2.2, 5.2, 27.5), "a4": (1.4, 5.8, 28.15), "a5": (0, 5.9, 28.15)},
        ["a0 a1 a4 a5", "a1 a2 a3 a4"], 0.4)
    l = plate(p, c, "coat3", (0.14, 0.09), ("a1 a4",), sym=True, pad=B)
    return p


def frames(points, side):
    """A frame per point of a strap: w out of the body, u backwards along the strap."""
    p = np.array(points, float)
    d = np.gradient(p, axis=0)
    s = np.broadcast_to(np.array(side, float), p.shape)
    return [Frame(q, np.cross(k, t), -t) for q, k, t in zip(p, s, d)]


SHOULDER = curve([(3.75, -3.35, 26.35), (3.95, -2.65, 27.5), (4.2, -1.35, 28.95), (4.3, 0.6, 29.6), (4.25, 2.4, 29.45), (4.05, 4.1, 28.45), (3.85, 5.0, 27.3), (3.7, 5.35, 26.3)], 4)
ACROSS = np.array((0.86, 0, -0.5))


def latch(p, f, w, h, d):
    """A strap buckle of three clean parts: a frame round a dark well, a tongue in the well, a bar across the top."""
    c = [(-w, -h + 0.18), (-w + 0.18, -h), (w - 0.18, -h), (w, -h + 0.18), (w, h - 0.12), (w - 0.12, h), (-w + 0.12, h), (-w, h - 0.12)]
    l = p.layer(slab(f, c, -d, d), "metal", 0.05)
    l.press(plane(f, 1.2).rect((0, -0.04), w * 0.74, h * 0.74, 0.1), 0.2, 0.04, detail=False, paint="coat3")
    k = p.layer(box(Frame(f.point(0, -h * 0.12, d - 0.14), f.w, f.u), w * 0.5, h * 0.5, 0.18, 0.06), "metal", 0.045)
    k.press(plane(f, 1.2).rect((0, h * 0.14), w * 0.28, 0.07, 0.05), 0.12, 0.05, paint="void")
    p.layer(capsule(f.point(-w * 0.98, h * 0.98, 0.1), f.point(w * 0.98, h * 0.98, 0.1), 0.17), "steel", 0.0)
    return l


def harness(side):
    """Padded straps over the shoulders with a clasp and a wire loop front and back."""
    p = Part("harness", (-6.4, -6, 25.4), (6.4, 7.5, 31), 0.035, {"spine4": 1})
    fr = frames(SHOULDER, ACROSS)
    if fr[12].w[2] < 0:
        fr = [Frame(f.o, -f.w, f.u) for f in fr]
    out = np.array([f.w for f in fr])
    pad = webbing(p, SHOULDER - out * 0.22, ACROSS, 2.15, 0.65, "rubber", sym=True, stitch=0.2)
    webbing(p, SHOULDER, ACROSS, 1.55, 0.3, "nylon", sym=True)
    for i, ring_ in ((5, 1), (21, 25)):
        f = fr[i]
        up = f.u if f.u[2] > 0 else -f.u
        for m in (0, 1):
            c = Frame(f.o + f.w * 0.16 + up * 0.35, f.w, up)
            r = Frame(fr[ring_].o + fr[ring_].w * 0.12 + up * 0.25, fr[ring_].w * 0.6 + f.w * 0.4, up)
            c, r = (mirrored(c), mirrored(r)) if m else (c, r)
            latch(p, c, 0.98, 1.08, 0.3)
            wire(p, r, 0.92, 0.72, 0.105, mat="metal")
    return p


def links(points, normals, across, pitch):
    """Evenly spaced frames along a strap: w out of the body, u across the strap."""
    run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(points, axis=0), axis=1))]
    n = int(run[-1] // pitch)
    at = np.linspace(0, run[-1], 2 * n + 1)[1::2]
    pick = lambda a, t: np.array([np.interp(t, run, a[:, i]) for i in range(3)])
    return [Frame(pick(points, t), pick(normals, t), pick(across, t)) for t in at]


def straps(side):
    """Two straps under each arm that tie the chest to the back plate, a chain of framed links over one of plain pads."""
    p = Part("straps", (-8.8, -6.5, 15.5), (8.8, 7.5, 23.8), 0.035)
    p.weights = hold = ["suit"]
    T = F.torso
    for ts, a0, a1, w, framed in (((8.2, 9.6, 10.9, 11.4, 10.9, 9.5, 8.2), 41, 149, 1.7, True), ((10.9, 12.0, 12.9, 13.25, 12.9, 11.9, 10.8), 32, 156, 1.3, False)):
        an = np.linspace(a0, a1, 49)
        tt = np.interp(an, np.linspace(a0, a1, 7), ts)
        tt = np.convolve(np.pad(tt, 4, mode="edge"), np.ones(9) / 9, "valid")
        q = np.array([T.on(t, x, 0.34 + 0.12 * np.sin(np.radians(min(max(x, 0), 180))) ** 4, 0.9) for t, x in zip(tt, an)])
        d = np.gradient(q, axis=0)
        out = q - np.array([T.axis(t) for t in tt])
        s = np.cross(out, d)
        s /= np.linalg.norm(s, axis=1, keepdims=True)
        n = np.cross(d, s)
        n /= np.linalg.norm(n, axis=1, keepdims=True)
        n *= np.sign((n * out).sum(1))[:, None]
        webbing(p, q, s, w * 0.8, 0.24, "nylon", sym=True)
        for fr in links(q, n, s, 1.27 if framed else 1.31):
            both = (fr, mirrored(fr))
            hold += [tuple(round(float(x), 3) for x in g.o) for g in both]
            if framed and 70 < np.degrees(np.arctan2(fr.o[0], T.axis(0)[1] - fr.o[1])) < 114:
                continue  # under the arm nothing but soft webbing
            if framed:
                for g in both:
                    o = Frame(g.point(0, 0, 0.12), g.w, g.u)
                    l = p.layer(box(o, 0.6, w / 2 + 0.06, 0.15, 0.08), "metal", 0.03)
                    l.press(~plane(o).rect((0, 0), 0.53, w / 2 - 0.01, 0.1), 0.07, 0.1, detail=False)
                    l.cut(box(o, 0.42, w / 2 - 0.13, 1.0, 0.05))
                    k = p.layer(box(Frame(g.point(0, 0, 0.1), g.w, g.u), 0.4, w / 2 - 0.15, 0.12, 0.05), "nylon", 0.04)
                    for x in (-0.14, 0.14):
                        k.press(plane(o).rect((x, 0), 0.035, w / 2 - 0.26, 0.03), 0.06, 0.06)
            else:
                for g in both:
                    o = Frame(g.point(0, 0, 0.1), g.w, g.u)
                    l = p.layer(box(o, 0.63, w / 2, 0.14, 0.07), "nylon", 0.04)
                    l.press(~plane(o).rect((0, 0), 0.54, w / 2 - 0.09, 0.08), 0.07, 0.1, detail=False)
                    l.press(plane(o).rect((0, 0), 0.44, w / 2 - 0.2, 0.05).ring(0.018), 0.035, 0.04)
    return p


def abdomen(which):
    """Blocks down the middle of the belly and the small of the back: one tapering stack, each block's lower lip
    over the top of the next. Every block has its own share of the spine, so that a twist runs down them evenly."""
    def make(side):
        a, b, w, spine = [
            (19.9, 18.0, 1.72, {"spine3": 0.7, "spine4": 0.3}),
            (18.5, 16.62, 1.42, {"spine3": 0.8, "spine2": 0.2}),
            (17.2, 15.24, 1.12, {"spine3": 0.5, "spine2": 0.5}),
            (15.75, 13.9, 0.86, {"spine2": 0.8, "spine3": 0.2}),
        ][which]
        p = Part(f"abdomen_{which}", (-3.2, -7, b - 0.7), (3.2, 6.6, a + 0.7), 0.03, spine)
        z = b + 0.45  # where the block stands out furthest
        for k, y in (1, np.interp(z, (13.6, 16, 19), (-5.2, -5.32, -5.48))), (-1, np.interp(z, (13.6, 16, 19), (4.62, 4.96, 5.28))):
            c = S({"a0": (0, y + 0.36 * k, a), "a1": (w * 1.04, y + 0.36 * k, a), "a2": (w + 0.6, y + 1.05 * k, a - 0.1),
                   "b0": (0, y, z), "b1": (w, y, z), "b2": (w + 0.58, y + 0.72 * k, z + 0.05),
                   "c0": (0, y + 0.2 * k, b), "c1": (w - 0.14, y + 0.2 * k, b), "c2": (w + 0.36, y + 0.8 * k, b + 0.5)},
                  ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 c1 c0", "b1 b2 c2 c1"], 0.55, grow=0.05)
            l = plate(p, c, "coat3", None, ("a1 b1 c1",), sym=True, pad=B, inset=0.1, bevel=0.035, seam=0.022, depth=0.06)
            see = front(0) if k > 0 else rear(0)
            if which == 0:
                l.press(see.rect((w - 0.32, z + 0.3), 0.05, 0.12, 0.04).sym(), 0.1, paint="void")
        return p
    return make


def belt(side):
    p = Part("belt", (-8.8, -7, 10.4), (8.8, 7.4, 16), 0.04, {"spine1": 1})
    T = F.torso
    mid = lambda a: 16.95 - 1.05 * np.sin(np.radians(a)) ** 2 - 0.25 * (np.cos(np.radians(a)) < 0) * np.cos(np.radians(a)) ** 2
    a = np.arange(0, 360, 10.0)
    f = rows(T, [mid(a) - 0.95, mid(a) + 0.95], a, 0.42, 0.34, 0.8, True)
    l = p.layer(f, "nylon", 0.04)
    for k in (-0.76, 0.76):
        q = np.array([T.on(mid(x) + k, x, 0.42, 0.8) for x in a])
        l.press(polyseg(np.vstack([q, q[:1]]), 0.035), 0.06)

    def on(x, gap=0.42, dt=0.0):
        """Upright frame on the belt; u runs up across the band."""
        n = T.frame(mid(x) + dt, x, gap, 0.8)
        q0, q1 = T.on(mid(x - 6) + dt, x - 6, gap, 0.8), T.on(mid(x + 6) + dt, x + 6, gap, 0.8)
        u = np.cross(n.w * (1, 1, 0), q1 - q0)
        return Frame(n.o, n.w * (1, 1, 0.3), u if u[2] > 0 else -u)

    both = lambda x, *k: [q for f_ in [on(x, *k)] for q in (f_, mirrored(f_))]
    for g in both(31):  # slide with a rivet
        k = p.layer(box(g, 0.3, 1.04, 0.16, 0.08), "coat3", 0.03)
        k.press(plane(g, 1).disc((0, 0.35), 0.17), 0.1, paint="void")
        k.press(plane(g, 1).line([(-0.6, -0.5), (0.6, -0.5)], 0.05), 0.08)
    for x in (120, 137, 154):  # riveted metal keepers behind
        for g in both(x):
            k = p.layer(box(g, 0.42, 1.06, 0.24, 0.1), "metal", 0.035)
            for y in (0.68, -0.68):
                k.press(plane(g, 1).disc((0, y), 0.09), 0.1, paint="void")
            k.press(plane(g, 1).rect((0, 0), 0.24, 0.42, 0.06).ring(0.03), 0.06)
    for x in (50,):  # blue keepers
        for g in both(x, 0.42, 0.15):
            c = [(-0.95, -0.85), (0.8, -0.85), (0.95, -0.65), (0.95, 0.65), (0.8, 0.85), (-0.95, 0.68)]
            k = p.layer(slab(g, c, -0.5, 0.34), "coat", 0.045)
            q = plane(g, 1.2)
            k.press(q.poly(c).ring(0.09), 0.09, 0.14, detail=False)
            k.press(q.rect((0.25, 0), 0.3, 0.3, 0.12), 0.07)
            k.press(q.disc((0.25, 0), 0.15), 0.12, paint="metal")
    # wing plates that carry the pouches
    a = np.array([58, 74, 92, 110])
    f = rows(T, [mid(a) - np.array([1.1, 1.9, 1.95, 1.5]), mid(a) - 0.8], a, [0.55, 0.62], 0.4, 0.8)
    plate(p, f.sym(), "coat3", None)
    p.layers[-1].press(f.cage.rim(0.12).sym(), 0.12, 0.22, detail=False)
    for x, w, h, d, turn, dt in ((82, 0.95, 1.42, 1.1, 0.15, 0.85), (110, 0.95, 1.38, 1.05, 0.08, 0.35)):
        for m in (0, 1):
            g = on(x, 0.5, dt)
            u = np.array((0, 0, 1)) + turn * g.v * np.sign(-g.v[0] or 1)
            g = Frame(g.o, g.w * (1, 1, 0), u)
            pouch(p, mirrored(g) if m else g, w, h, d)
    # buckle: a blue face held by two steel brackets
    y = lambda x, z: -5.85 + 0.09 * x * x + 0.05 * abs(z - 12.8)
    q = lambda **k: {n: (x, y(x, z) + o, z) for n, (x, z, o) in k.items()}
    c = S(q(a0=(0, 13.35, 0), a1=(1.2, 13.35, 0), a2=(1.72, 12.95, 0), b2=(1.72, 12.1, 0), b1=(1.2, 11.55, 0), b0=(0, 11.55, 0), t0=(0, 13.95, 0.45), t1=(1.22, 13.95, 0.45), t2=(1.82, 13.4, 0.48)),
          ["a0 a1 a2 b2 b1 b0", "t0 t1 a1 a0", "t1 t2 a2 a1"], 0.7, grow=0.06)
    l = plate(p, c, "coat", (0.14, 0.11), ("a0 a1 a2",), sym=True, pad=B, inset=0.12)
    l.press(front(-3).poly([(-0.78, 13.1), (0.78, 13.1), (0.78, 12.25), (-0.78, 12.25)]).ring(0.045), 0.1)
    pins(l, [(1.0, -9, 13.12), (0.95, -9, 11.85)], turn=-55, w=0.17)
    for s in (1, -1):
        g = Frame((2.2 * s, -5.26, 12.8), (0.36 * s, -1, 0))
        k = 1 if g.v[0] * s > 0 else -1
        c = [(-0.8, 1.1), (-0.1, 1.4), (0.95, 1.36), (1.0, 0.98), (0.46, 0.94), (0.24, 0.72), (0.24, -0.6), (0.46, -0.84), (1.02, -0.86), (1.02, -1.26), (-0.05, -1.3), (-0.8, -0.86)]
        l = p.layer(slab(g, [(k * u, v) for u, v in c], -0.5, 0.24), "metal", 0.05)
        l.press(plane(g, 1).line([(-0.02 * k, 0.72), (-0.02 * k, -0.6)], 0.045), 0.09)
        for y in (1.02, -0.94):
            l.press(plane(g, 1).disc((0.02 * k, y), 0.09), 0.12, paint="void")
    # tail plate over the spine
    c = S({"a0": (0, 5.15, 14.75), "a1": (1.2, 5.1, 14.75), "a2": (1.9, 4.95, 14.1), "b2": (1.9, 5.25, 12.4), "b1": (1.2, 5.5, 11.8), "b0": (0, 5.55, 11.8)}, ["a0 a1 b1 b0", "a1 a2 b2 b1"], 0.6)
    l = plate(p, c, "coat", (0.17, 0.11), ("a1 b1",), sym=True, pad=B, inset=0.15)
    l.press(rear(3).rect((0, 13.25), 0.98, 0.82, 0.12).ring(0.045), 0.1)
    l.press(rear(3).rect((0, 13.25), 0.62, 0.05, 0.04), 0.12, paint="void")
    return p


def hanger(side):
    """Plate that hangs from the belt over the hip joint and ends under the thigh plate; its top follows the leg halfway, its lower end almost fully."""
    p = Part("hanger", (2.4, -6.8, 6.2), (10.2, 2.4, 14.4), 0.035, ["run", tuple(F.thigh.axis(-4.0).tolist()), tuple(F.thigh.w.tolist()), 0.0, 5.0, {"mid_hip_L": 1}, {"mid_hip_L": 0.15, "upperleg_L": 0.85}])
    c = shield(F.thigh, -1, F.thigh.clear({"a": (3.6, -4.4, 13.7, 0.3), "b": (5.8, -2.0, 13.7, 0.3), "c": (6.2, -2.0, 10.8, 0.9), "d": (6.3, -1.8, 7.9, 0.95), "e": (4.3, -4.0, 7.2, 0.95), "f": (3.95, -4.1, 10.4, 0.9)}, 0.8),
               ["a b c f", "f c d e"], 0.4)
    l = plate(p, c, "coat", (0.17, 0.11), ("f c",), pad=B, inset=0.15)
    stud(p, l, F.thigh, c.cage.mix("f", 0.42, "c", 0.42, "d", 0.16), 0.22)
    recess(l, l.on(c.cage.mix("d", 0.4, "e", 0.42, "f", 0.18)), 0.42, 0.07, 0.16)
    return p


def pelvis(side):
    """Plate over the groin: a raised middle between two wings, hung under the belt."""
    p = Part("pelvis", (-3, -6.8, 4.6), (3, 0, 12.6), 0.035, {"spine1": 1})
    c = S({"a0": (0, -5.15, 12.0), "a1": (1.42, -5.1, 12.0), "a2": (2.05, -4.6, 12.0), "m0": (0, -5.42, 9.0), "m1": (1.0, -5.38, 9.0), "m2": (1.52, -4.82, 9.0),
           "b0": (0, -4.6, 5.6), "b1": (0.56, -4.56, 5.6), "b2": (0.88, -4.2, 5.95)},
          ["a0 a1 m1 m0", "a1 a2 m2 m1", "m0 m1 b1 b0", "m1 m2 b2 b1"], 0.55, grow=0.08)
    l = plate(p, c, "coat", (0.14, 0.10), ("m0 m1 m2",), sym=True, pad=B, inset=0.15)
    step(l, c, "a1 a2 m2 m1", 0.13, 0.03, 0.8, sym=True)
    step(l, c, "m1 m2 b2 b1", 0.13, 0.03, 0.8, sym=True)
    k = p.layer(slab(Frame((0, -5.2, 11.0), (0, -1, 0.09)), [(-1.0, 0.7), (1.0, 0.7), (0.72, -0.45), (-0.72, -0.45)], -0.3, 0.22), "coat", 0.045)
    k.press(front(-3).poly([(-1.0, 11.7), (1.0, 11.7), (0.72, 10.55), (-0.72, 10.55)]).ring(0.09), 0.09, 0.14, detail=False)
    return p


def pauldron(side):
    """Shoulder plate: a cap with a latch, a spine down to the arm, and a lower flange in front and behind."""
    p = Part("pauldron", (3.5, -5.5, 18.5), (15.5, 8.5, 32), 0.04, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    m = "accent" if side == "L" else "mark"
    th = np.radians(12.5)  # drawn with the arm hanging lower than the mannequin's

    def place(dy, x, z):
        x, z = (x - 7.3) * 1.04 + 0.3, (z - 26.0) * 1.05 - 0.15
        return np.array((6.6 + x * np.cos(th) - z * np.sin(th), 0.98 + dy * 1.02, 26.32 + x * np.sin(th) + z * np.cos(th)))

    v, f = twin({"a0": (0, 7.0, 29.0), "a": (1.6, 7.0, 28.78), "b": (2.55, 6.35, 28.0), "c1": (3.45, 6.25, 27.05), "c2": (2.75, 8.35, 25.95), "c3": (2.72, 9.0, 24.4), "c4": (2.35, 9.6, 23.3),
                 "e1": (3.95, 6.15, 26.2), "e2": (4.0, 6.45, 25.4), "e3": (3.15, 8.75, 24.1), "h0": (0, 8.6, 28.4), "h": (1.6, 8.55, 28.24), "q": (1.95, 9.3, 27.0), "i0": (0, 10.5, 26.8), "i": (1.12, 10.42, 26.75),
                 "j0": (0, 11.0, 25.7), "j": (0.95, 10.95, 25.7), "g0": (0, 11.75, 23.2), "g": (0.92, 11.7, 23.2), "l0": (0, 11.25, 22.5), "l": (1.4, 10.95, 22.55)},
                ["a0 a h h0", "h0 h i i0", "i0 i j j0", "j0 j g g0", "a b c1 c2 q h", "h q i", "i q c2 c3 c4 g j", "c1 e1 e2 e3 c3 c2", "g0 g l l0", "g c4 l"], place)
    for n, q in v.items():  # clear of the deltoid all round
        o = F.upper.axis(max(0.0, float((q - F.upper.a) @ F.upper.w)))
        u = (q - o) / np.linalg.norm(q - o)
        while B.at(q)[0] < 0.62:
            q = q + u * 0.04
        v[n] = q
    c = shield(F.upper, 2, v, f, 0.55, ease=0.6)
    l = plate(p, c, m, (0.2, 0.14), pad=B, inset=0.3, reach=4.0, bevel=0.035)
    for n in ("", "'"):
        step(l, c, " ".join(k + n for k in "c1 e1 e2 e3 c3 c2".split()), 0.14, 0.17, 0.8, wall=0.16)
        # one line from the upper edge down to the lower one
        groove(l, [c.cage.mix("a" + n, 0.3, "b" + n, 0.7), c.cage.mix("q" + n, 0.7, "c2" + n, 0.3), c.cage.mix("c4" + n, 0.66, "l" + n, 0.34)])
    # cap: a raised lid between the two corner seams, a square latch across its lower edge
    cap = step(l, c, "h i i' h'", -0.12, 0.04, 0.7, wall=0.08)
    spine = step(l, c, "j g g' j'", -0.1, 0.05, 0.7, wall=0.08)
    q = plane(cap, 0.9)
    l.press(q.line([(-1.6, -0.62), (-0.66, -0.62)], 0.055).__or__(q.line([(1.6, -0.62), (0.66, -0.62)], 0.055)), 0.16, 0.05, paint="void")
    l.press(q.rect((0, -0.55), 0.66, 0.74, 0.12), -0.06, 0.06)
    l.press(q.rect((0, -0.55), 0.62, 0.7, 0.12).ring(0.06), 0.24, 0.05, paint="void")
    l.press(q.rect((0, -0.55), 0.36, 0.42, 0.08), 0.07, 0.06)
    l.press(q.line([(-1.2, 0.82), (-0.45, 0.82), (-0.45, 1.05), (0.45, 1.05), (0.45, 0.82), (1.2, 0.82)], 0.045), 0.12)
    q = plane(spine, 0.8)
    l.press(q.rect((0, -0.1), 0.64, 0.5, 0.1), 0.05, 0.04, paint="coat3", carve=True)
    l.paint(q.text("07", (0, -0.1), 0.62, flip=side == "L"), "print")
    for n in ("", "'"):
        stud(p, l, F.upper, c.cage.mix("e1" + n, 0.2, "e2" + n, 0.26, "c1" + n, 0.16, "e3" + n, 0.2, "c2" + n, 0.18), 0.25)
        for k in (0.52, 0.74):  # a pair at the rear end of the flange
            recess(l, l.on(c.cage.mix("e3" + n, k, "e2" + n, 0.86 - k, "c3" + n, 0.14), None), 0.06, 0.09, 0.14)
    return p


def armband(side):
    """A straight cuff on the outside of the arm with a strap slot at each end and a raised middle."""
    p = Part("armband", (7, -4, 16), (18, 6, 27), 0.03, {"upperarm_L": 1})
    a = [-6, 20, 44, 68, 90, 112, 136, 160, 186]
    e = [0.3, 0.06, 0, 0, 0, 0, 0, 0.06, 0.3]
    f = rows(F.upper, [[6.35 + x for x in e], [8.15 - x for x in e]], a, [[0.36, 0.4, 0.45, 0.49, 0.5, 0.49, 0.45, 0.4, 0.36]] * 2, 0.4)
    l = plate(p, f, "coat", (0.13, 0.1), ("0,3 1,3", "0,5 1,5"), pad=B, inset=0.12, bevel=0.025, seam=0.022)
    step(l, f, "0,3 0,5 1,5 1,3", -0.1, 0.04, 0.6, wall=0.07)
    at = lambda t, x: l.on(F.upper.on(t, x, 0.8), -F.upper.ray(x))
    for x in (12, 168):
        g = at(7.25, x)
        l.press(plane(g, 0.5).rect((0, 0), 0.17, 0.62, 0.05), -0.04, 0.07)
        recess(l, g, 0.15, 0.55, 0.3, r=0.04)
    recess(l, at(7.82, 90), 0.26, 0.09, 0.2)
    for t, x in ((6.65, 122), (7.85, 122)):
        recess(l, at(t, x), 0.055, 0.075, 0.12)
    return p


def elbow(side):
    """A round cap on the outside of the elbow, on the axis it bends about."""
    p = Part("elbow", (12, -2, 13.5), (20, 5, 21.5), 0.03, {"mid_elbow_L": 1})
    fr = F.fore.frame(-0.35, 97, -0.28, 0.5)
    dome = lambda r, h: Field(lambda *q: (lambda a, b, c: (cp.sqrt((a / r) ** 2 + (b / r) ** 2 + (c / h) ** 2) - 1) * h)(*fr.local(*q)), *fr.box(r, r, (-h, h)))
    # a short strap comes out from under the cap and ends in a clip on either side, short of the folds in the bend
    for k in (1, -1):
        webbing(p, [F.fore.on(-0.35, 97 + k * x, y) for x, y in ((26, 0.4), (38, 0.33), (50, 0.27), (57, 0.23))], F.fore.w, 0.95, 0.26)
        g = F.fore.frame(-0.35, 97 + k * 55, 0.25, 0.5)
        e = F.fore.w - g.w * (F.fore.w @ g.w)
        p.layer(box(Frame(g.o, g.w, e / np.linalg.norm(e)), 0.2, 0.6, 0.2, 0.06), "metal", 0.03)
    p.layer(drum(fr, 1.62, -0.3, 0.16, sides=8, turn=22.5) | drum(fr, 1.3, -1.2, -0.2, sides=8, turn=22.5), "rubber", 0.05)
    l = p.layer(dome(1.62, 0.7) & drum(fr, 1.42, -0.4, 1, sides=8, turn=22.5), "coat3", 0.025)
    q = plane(fr, 1)
    l.press(~q.disc((0, 0), 1.12), 0.09, 0.1, detail=False)
    l.press(q.disc((0, 0), 0.62).ring(0.035), 0.07)
    l.press(q.rect((0, 0.86), 0.24, 0.06, 0.05), 0.14, paint="void")
    for k in (45, 135, 225, 315):
        t = np.radians(k)
        l.press(q.disc((1.25 * np.cos(t), 1.25 * np.sin(t)), 0.07), 0.12, paint="void")
    return p


def bracer(side):
    """Forearm guard: a long octagonal shield, a narrower sleeve plate below it and a raised spine over both."""
    p = Part("bracer", (11, -6, 6), (25, 6, 21), 0.035, {"forearm_L": 1})
    m = "accent" if side == "R" else "coat"
    a = F.fore
    # sleeve behind the shield: a painted plate below the elbow, stitched webbing, a metal ring at the wrist
    x = [40, 18, -4, -26, -48, -70, -92, -114, -136, -158, -180, -202, -220]
    band(p, a, 3.55, 0.6, 0.14, 0.34, "rubber")  # the hem that keeps the sleeve's folds out of the plate
    f = rows(a, [[3.8, 3.7, 3.65, 3.6, 3.6, 3.6, 3.6, 3.6, 3.6, 3.6, 3.65, 3.7, 3.8], [5.2, 5.05, 4.95, 4.9, 4.85, 4.8, 4.8, 4.8, 4.85, 4.9, 4.95, 5.05, 5.2]], x, [0.46, 0.38], 0.3)
    l = plate(p, f, "coat", (0.13, 0.1), ("0,3 1,3", "0,6 1,6", "0,9 1,9"), pad=B, inset=0.12, bevel=0.025, seam=0.022)
    for x_ in (276, 260):
        recess(l, l.on(a.on(4.7, x_, 0.7), -a.ray(x_)), 0.07, 0.07, 0.13)
    band(p, a, 6.45, 2.5, 0.05, 0.24, "nylon", ribs=3)
    for x_ in range(0, 360, 24):
        p.layers[-1].press(a.ray_line(x_).ring(0.035) & a.between(5.3, 7.6), 0.07, 0.06)
    band(p, a, 8.85, 1.3, 0.14, 0.32, "coat3", crown=0.04)
    l = p.layers[-1]
    for x_ in (0, 180, 270):
        g = a.frame(8.85, x_, 0.46)
        k = p.layer(box(Frame(g.o, g.w, g.u), 0.55, 0.52, 0.16, 0.05), "metal", 0.02)
        for u_ in (-0.3, 0.3):
            k.press(plane(g, 0.8).disc((u_, -0.3), 0.075), 0.14, paint="void")
            k.press(plane(g, 0.8).line([(u_, 0.35), (u_, -0.05)], 0.045), 0.08)
    band(p, a, 9.68, 0.34, 0.12, 0.26, "rubber")
    # sleeve plate
    v = a.put(90, {"a": (-1.5, 5.4, 2.35), "b": (-0.72, 5.4, 2.6), "c": (0.72, 5.4, 2.6), "d": (1.5, 5.4, 2.35), "e": (1.72, 8.7, 2.0), "f": (1.4, 9.75, 2.0), "g": (0.7, 9.75, 2.2), "h": (-0.7, 9.75, 2.2), "i": (-1.4, 9.75, 2.0), "j": (-1.72, 8.7, 2.0)})
    c = shield(a, 7, v, ["b c g h", "a b h i j", "c d e f g"], 0.5)
    l = plate(p, c, m, (0.17, 0.12), ("b h", "c g"), pad=B, inset=0.18)
    recess(l, l.on(a.axis(9.25) + a.ray(90) * 6, -a.ray(90), -a.w), 0.42, 0.12, 0.16, "metal")
    for s in (-1.28, 1.28):
        stud(p, l, a, a.put(90, {"q": (s, 8.75, 2.3)})["q"], 0.15)
    # shield: it starts below the elbow and leans in there, so that the bent arm shows no edge standing off
    v = a.put(90, {"l0": (-0.95, 2.5, 2.42), "le": (-1.8, 3.1, 2.25), "l1": (-2.2, 4.1, 2.25), "l2": (-1.9, 6.3, 2.1), "l3": (-1.0, 6.7, 2.6), "m0": (-0.45, 2.1, 2.42), "n0": (0.9, 2.2, 2.42), "m1": (-0.64, 4.1, 3.02), "n1": (0.72, 4.1, 3.02),
                   "m2": (-0.8, 6.0, 2.85), "n2": (0.8, 6.0, 2.85), "r0": (1.9, 3.15, 2.25), "r1": (2.2, 4.2, 2.25), "r2": (1.9, 6.3, 2.1), "r3": (1.0, 6.7, 2.6)})
    c = shield(a, 4, v, ["l0 m0 m1 l1 le", "m0 n0 n1 m1", "n0 r0 r1 n1", "l1 m1 m2 l3 l2", "m1 n1 n2 m2", "n1 r1 r2 r3 n2", "m2 n2 r3 l3"], 0.52)
    l = plate(p, c, m, (0.20, 0.14), ("m0 m1", "n0 n1", "l1 m1", "n1 r1"), pad=B, inset=0.2)
    g = Frame(a.axis(5.2) + a.ray(90) * 2.9, a.ray(90), -a.w)
    k = 1 if g.v @ a.ray(180) > 0 else -1
    for n, o in (("l1", "m1"), ("r1", "n1")):
        stud(p, l, a, c.cage.mix(n, 0.72, o, 0.2, "m2" if n == "l1" else "n2", 0.08), 0.26)
    recess(l, l.on(a.axis(3.2) + a.ray(94) * 6, -a.ray(94), -a.w), 0.36, 0.075, 0.13)
    # spine
    v = a.put(90, {"a": (-0.98, 5.0, 3.28), "b": (-0.5, 4.25, 3.28), "c": (0.5, 4.25, 3.28), "d": (0.98, 5.0, 3.28), "e": (0.68, 7.9, 2.62), "f": (-0.68, 7.9, 2.62)})
    c = shield(a, 6, v, ["a b c d e f"], 0.75, 0.04)
    l = plate(p, c, m, (0.13, 0.10))
    q = plane(g, 2)
    for s in (0.36, -0.36):
        l.press(q.line([(s, 0.25), (s * 0.85, -2.1)], 0.05), 0.12, 0.06)
        l.press(q.rect((s, 0.3), 0.09, 0.12, 0.05), 0.16, 0.05, paint="void")
    return p



def thigh(side):
    p = Part("thigh", (0.5, -7, -7.5), (11.5, 7.5, 11.5), 0.045, {"upperleg_L": 1})
    t = F.thigh
    polar = lambda q, soft=0.6: {n: t.on(y, x, g, soft) for n, (x, y, g) in q.items()}
    # front plate, arched over the knee; its top leans in and has cut corners, so that it passes under the belt's plates
    v = t.put(0, {"a": (1.0, 4.2, 3.9), "b": (-0.95, 4.2, 3.86), "c": (-2.05, 5.2, 3.5), "d": (-2.72, 6.5, 3.3), "e": (-2.45, 7.5, 3.45), "f": (-2.45, 9.0, 3.4), "g": (-2.85, 11.5, 3.15), "h": (-3.3, 13.2, 3.1),
                   "i": (-3.25, 14.6, 3.05), "j": (-2.7, 15.2, 3.15), "k": (-1.0, 13.0, 3.55), "l": (1.0, 12.9, 3.68), "m": (2.2, 13.2, 3.62), "n": (2.78, 12.5, 3.4), "o": (2.35, 9.6, 3.68), "p": (2.0, 5.8, 3.85), "x": (-0.75, 9, 4.2), "y": (0.95, 9, 4.2)})
    c = shield(t, 9, v, ["a b x y", "a y o p", "x k l y", "b c d e f x", "x f g k", "g h i j k", "l m n o y"], 0.5)
    l = plate(p, c, "coat", (0.23, 0.15), ("b x k", "f x", "g k"), pad=B, inset=0.28, reach=3.5)
    stud(p, l, t, t.put(0, {"q": (-1.9, 6.9, 4.2)})["q"], 0.28)
    # outer shell in one piece, from the hip to above the knee; its front edge lies on the front plate and steps back halfway
    v = polar({"a": (35, 2.4, 0.9), "b": (17, 4.0, 1.12), "c": (13, 7.1, 1.18), "d": (27, 8.5, 1.18), "e": (32, 11.4, 1.02), "f": (62, 12.7, 0.62), "g": (90, 12.3, 0.55), "h": (114, 11.2, 0.6), "i": (128, 8.6, 0.8), "j": (143, 6.8, 1.0), "k": (138, 4.6, 1.1), "l": (116, 2.3, 0.9), "m": (90, 1.3, 0.25), "n": (60, 1.8, 0.55),
               "p": (46, 4.6, 1.22), "q": (56, 8.6, 1.15), "w": (92, 8.4, 0.98), "x": (118, 7.6, 1.12), "y": (117, 4.6, 1.2)})
    c = shield(t, 7, v, ["a b p", "b c d q p", "d e f q", "q f g w", "w g h i x", "n a p", "n p q w m", "m w x y l", "x i j k y", "y k l"], 0.5)
    l = plate(p, c, "coat", (0.22, 0.14), ("p q", "q f", "w g", "d q"), pad=B, inset=0.25)
    for x, y in ((39, 10.6), (50, 11.25)):
        stud(p, l, t, t.on(y, x, 1), 0.16)
    recess(l, l.on(t.axis(11.3) + t.ray(78) * 8, -t.ray(78), -t.w), 0.3, 0.75, 0.2, "coat3", r=0.2)
    q = plane(l.on(t.axis(5.7) + t.ray(118) * 8, -t.ray(118), -t.w), 0.8)
    l.paint(q.rect((0, 0), 0.7, 0.13), "accent")
    l.paint(q.rect((0, -0.34), 0.7, 0.06), "print")
    # hard case on the hip side, its top leaning in with the hip
    g = t.frame(4.6, 80, 0.42, 0.9)
    lean = np.radians(9)
    g = Frame(g.o, g.w * np.cos(lean) + g.u * np.sin(lean), g.u)
    k = p.layer(slab(g, [(-1.3, 2.6), (-0.95, 3.05), (0.95, 3.05), (1.3, 2.6), (1.3, -2.95), (0.9, -3.45), (-0.9, -3.45), (-1.3, -3.05)], -0.7, 0.82) & half(g.w * 0.9 + g.u * 0.43, at=g.point(0, 3.05, 0.2)), "metal", 0.045)
    q = plane(g, 3)
    k.press(q.rect((0, 0.55), 0.92, 1.6, 0.16), 0.13, 0.08, detail=False)
    k.press(q.rect((0, 0.55), 0.62, 1.2, 0.1).ring(0.035), 0.06)
    k.press(q.line([(-2, -1.45), (2, -1.45)], 0.05), 0.12)
    slots(k, k.on(g.point(0, -2.4, 4), -g.w, g.u), 3, 0.5, 0.07, 0.3)
    k.press(q.disc((-1.02, 2.4), 0.08), 0.12, paint="void")
    k.press(q.disc((1.02, 2.4), 0.08), 0.12, paint="void")
    k = p.layer(box(Frame(g.point(0, 0.1, 0.84), g.w, g.u), 0.32, 1.2, 0.2, 0.08), "rubber", 0.03)
    k.press(q.rect((0, 0.35), 0.18, 0.05, 0.03), 0.08)
    return p


KNEE = F.at("lowerleg_L")


HINGE = (-0.3, 0.35, 0)  # the discs' line from the knee joint


def bend(points):
    """Corners round the knee's axis: {name: (sideways, degrees above straight ahead, distance)}."""
    c = KNEE + HINGE
    return {n: c + (x, -r * np.cos(np.radians(a)), r * np.sin(np.radians(a))) for n, (x, a, r) in points.items()}


def poleyn(side):
    """Housing between cap and leg: a padded barrel about the knee's axis, ribbed in front."""
    p = Part("poleyn", (1.2, -5.5, -13), (10.4, 4.5, -3), 0.045, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above
    def size(x, a):
        a = cp.abs(a)
        k = cp.clip((a - 46) / 50, 0, 1)
        far = cp.clip((a - 96) / 44, 0, 1)
        return 3.25 - 0.8 * k * k * (3 - 2 * k) - 0.75 * far * far * (3 - 2 * far) - 0.3 * x * x
    lo, hi = c - (2.9, 3.9, 3.9), c + (2.9, 3.0, 3.9)
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    # solid all round: a shell would let the eye in under the cap as soon as the leg bends
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), lo, hi) & wide(2.2), "rubber", 0.12)
    mid = wide(1.8)
    for a in range(-99, 101, 11):
        l.press(Field(lambda *q, a=a: cp.abs(turn(*q) - a) / 20 - 0.05) & mid, 0.16, 0.12)
    return p


round_knee = lambda *q: bend({"q": q})["q"]


def lame_upper(side):
    """The charcoal guard above the knee cap. It is fixed to the thigh, follows the round of the knee's core below the cap
    and lies close to it, so that the sliding plate always has something to run over."""
    p = Part("lame_upper", (1, -6, -15), (11, 4, -3), 0.035, {"upperleg_L": 1})
    v, f = twin({"a0": (0, 51, 5.4), "a": (1.2, 51.5, 5.3), "b": (2.1, 56, 4.7), "m0": (0, 37, 4.12), "m": (1.1, 37, 3.95), "n": (1.72, 39, 3.1), "d0": (0, 13, 3.6), "d": (1.05, 13, 3.27), "c": (1.7, 14, 2.72)},
                ["a0 a m m0", "a b n m", "m0 m d d0", "m n c d"], round_knee)
    c = shield(F.thigh, 16, v, f, 0.32)
    l = plate(p, c, "coat3", (0.15, 0.09), ("a m d", "a' m' d'"), pad=B, inset=0.13, reach=2.5)
    for k in (0.36, 0.68):
        l.press(polyseg([c.cage.mix(q + n, 1 - k, r + n, k) if n or q != "a0" else c.cage.mix("a0", 1 - k, "m0", k) for q, r, n in (("b", "n", ""), ("a", "m", ""), ("a", "m", "'"), ("b", "n", "'"))], 0.05), 0.1, 0.07)
    return p


def lame_mid_upper(side):
    """The plate between that guard and the cap. It turns with a quarter of the knee's bend, so the two gaps that open in
    a deep bend are half as wide and never wider than a plate; at rest most of it is under the cap."""
    p = Part("lame_mid_upper", (1.5, -6, -14), (9.5, 4, -3), 0.035, {"upperleg_L": 0.5, "mid_knee_L": 0.5})
    v, f = twin({"a0": (0, 43, 3.95), "a": (1.0, 43, 3.65), "b": (1.5, 43, 3.22), "m0": (0, 24, 3.95), "m": (1.0, 24, 3.65), "n": (1.52, 24, 3.2), "d0": (0, 6, 3.92), "d": (0.95, 6, 3.65), "c": (1.45, 9, 3.25)},
                ["a0 a m m0", "a b n m", "m0 m d d0", "m n c d"], round_knee)
    c = shield(F.shin, 0, v, f, 0.3)
    l = plate(p, c, "coat3", (0.15, 0.09), ("a m d", "a' m' d'"))
    return p


def lame_lower(side):
    """A closed sleeve of thick folds from under the knee cap into the shin shield. Its top goes with a quarter of the
    knee's bend and its foot with the shin, so the folds open like a bellows and the cap never clears the first of them."""
    s = F.shin
    p = Part("lame_lower", (2.2, -3.4, -15), (10.4, 5.5, -7.6), 0.035, ["run", tuple(s.axis(0.6).tolist()), tuple(s.w.tolist()), 0.0, 4.4, {"lowerleg_L": 0.5, "mid_knee_L": 0.5}, {"lowerleg_L": 1}])
    c, near = KNEE + HINGE, B.near(p.lo, p.hi)

    def skin(x, y, z):
        """The leg, filled out in front to the round of the knee's core."""
        leg = near(x, y, z)
        r = cp.sqrt(((x - c[0]) / 1.9) ** 2 + ((y - c[1]) * cp.where(y > c[1], 1.7, 1) / 3.08) ** 2 + ((z - c[2]) / 3.08) ** 2 + 1e-6)
        core = (r - 1) * 1.9
        k = cp.clip(0.5 + (core - leg) / 0.9, 0, 1)
        return core * (1 - k) + leg * k - 0.45 * k * (1 - k)

    def gap(x, y, z):
        t, f, o = s._polar(x, y, z)
        a = cp.abs(cp.degrees(cp.arctan2(o, f)))
        g = cp.interp(a.ravel(), cp.asarray([0, 40, 75, 180.0]), cp.asarray([0.54, 0.47, 0.32, 0.3])).reshape(a.shape)
        return g - 0.16 * cp.clip((t - 3.4) / 1.2, 0, 1) * cp.clip((a - 20) / 22, 0, 1) - 0.4 * cp.clip((t - 5.0) / 0.9, 0, 1) * cp.clip((a - 50) / 25, 0, 1)

    def edge(x, y, z):
        """How far past the seam at the side of the leg, behind which the trousers' own ribs take over."""
        t, f, o = s._polar(x, y, z)
        return (cp.abs(cp.arctan2(o, f)) - np.radians(98)) * cp.sqrt(f * f + o * o)

    ends = below(c[2] + 0.1) & above(-14.7)
    p.layer(bellows(skin, gap, lambda x, y, z: z - 0.2 * (y - 1), 0.86, 0.3, near.lo, near.hi) & Field(edge) & ends, "nylon", 0.04)
    p.layer(Field(lambda x, y, z: cp.sqrt((skin(x, y, z) - gap(x, y, z) + 0.02) ** 2 + edge(x, y, z) ** 2) - 0.13, near.lo, near.hi) & ends, "rubber", 0.03)
    return p


def knee(side):
    """Knee cap, joint discs and the strap behind; all of it turns half as far as the shin."""
    p = Part("knee", (1, -8, -14.5), (12, 6, -2.5), 0.035, {"mid_knee_L": 1})
    s = F.shin
    v, f = twin({"a0": (0, 37, 4.62), "a": (1.12, 37, 4.5), "b0": (0, 11, 4.4), "b": (1.25, 11, 4.28), "c": (2.0, 46, 3.35), "d": (2.38, 23, 2.05), "d2": (2.36, -26, 2.05), "e": (1.92, -50, 3.2), "g0": (0, -30, 4.22), "g": (1.15, -30, 4.1), "h": (0.85, -52, 4.02), "h0": (0, -52, 4.1)},
                ["a0 a b b0", "a c d d2 b", "b d2 e g", "b0 b g g0", "g e h", "g0 g h h0"], round_knee)
    c = shield(s, 0, v, f, 0.44)
    # the painted bar of the left cap runs along one of the lower seams; there it takes the seam's place
    l = plate(p, c, "coat", (0.19, 0.14), ("a b g h", "a' b' g' h'", "b d2") + (() if side == "L" else ("b' d2'",)), pad=B, inset=0.3, reach=3.5)
    if side == "L":
        l.paint(front(1).line([(2.4, -8.95), (9.4, -4.05)], 0.36), "accent")
        l.press(front(1).line([(2.4, -8.95), (9.4, -4.05)], 0.36).ring(0.02), 0.03)
    for n in ("", "'"):
        stud(p, l, s, c.cage.mix("d" + n, 0.62, "b" + n, 0.2, "c" + n, 0.18), 0.23)
    recess(l, l.on(c.cage.mix("b0", 0.45, "h0", 0.55)), 0.3, 0.05, 0.12)
    k0 = c.cage.mix("a0", 0.86, "b0", 0.14)
    n_ = np.cross(np.array(c.cage.at["a"]) - c.cage.at["a'"], np.array(c.cage.at["a0"]) - c.cage.at["b0"])
    g = Frame(k0, n_ * np.sign(-n_[1]))
    k = p.layer(slab(g, [(-0.92, 0.62), (0.92, 0.62), (0.92, 0.2), (0.64, -0.4), (-0.64, -0.4), (-0.92, 0.2)], -0.4, 0.17), "metal", 0.04)
    k.press(plane(g, 1).rect((0, 0.1), 0.5, 0.2, 0.05).ring(0.03), 0.06)
    # hinge discs and strap
    band(p, s, -0.1, 1.5, 0.1, 0.3, angles=np.arange(84, 277, 12), ribs=4)
    for k in (1, -1):
        q = KNEE + HINGE + (k * 2.6, 0, 0)
        dial(p, Frame(q + (0, 0.1, 0), (k, 0, 0)), 1.2)
    return p


def dial(p, g, r, mat="metal"):
    """A plain round joint cap: a dark ring, a bevelled bezel, a stepped centre."""
    p.layer(drum(g, r, -0.9, 0.3, taper=0.08), "rubber", 0.03)
    a = p.layer(drum(g, r * 0.86, -0.6, 0.5, taper=0.14), mat, 0.03)
    a.cut(drum(g, r * 0.66, 0.3, 2), detail=False)
    b = p.layer(drum(g, r * 0.6, -0.4, 0.46, taper=0.1), mat, 0.03)
    b.press(plane(g, 1).disc((0, 0), r * 0.38).ring(0.03), 0.08)
    b.press(plane(g, 1).disc((0, 0), r * 0.16), 0.1, paint="void")
    return a


front_ = lambda x, t, g: F.shin.on(t, x, g, 0.7)
rear_ = lambda x, t, g: F.shin.on(t, 180 + x, g, 0.7)


def greave(side):
    """Shin shield with a notched top, over a strip that runs down to the ankle."""
    p = Part("greave", (2.5, -5, -22), (12, 8, -9.5), 0.04, {"lowerleg_L": 1})
    s = F.shin
    # strap that joins shin and calf; it sinks away behind the calf plate, which moves on its own in the refit
    behind = np.abs(np.arange(0, 360, 7.5) - 180)
    band(p, s, 5.8, 1.0, np.interp(behind, [68, 80], [-0.12, 0.2])[None], 0.26, ribs=2)
    # the strap that hangs the shin plates on the knee, its loop, and the buckle that shuts them
    ts = np.linspace(1.0, 5.6, 6)
    webbing(p, [s.on(t, 97 - 0.9 * t, 0.42) for t in ts], s.ray(180), 0.85, 0.24)
    g = s.frame(2.35, 95, 0.6, 0.6)
    wire(p, g, 0.62, 0.5, 0.1, 0.16)
    p.layer(box(Frame(g.point(0, 0.5, 0.06), g.w, g.u), 0.5, 0.17, 0.16, 0.06), "metal", 0.03)
    g = s.frame(5.0, 97, 0.82, 0.6)
    clasp(p, Frame(g.o, g.w, g.v), 0.5, 0.62, 0.32, lip=False)
    # strip
    v, f = twin({"a0": (0, 7.9, 2.72), "a": (0.7, 7.9, 2.7), "b": (1.5, 7.9, 2.56), "c0": (0, 12.42, 2.32), "c": (0.7, 12.42, 2.29), "d": (1.42, 12.42, 2.16)}, ["a0 a c c0", "a b d c"], lambda x, t, r: s.put(0, {"q": (x, t, r)})["q"])
    c = shield(s, 10, v, f, 0.42)
    l = plate(p, c, "coat", (0.14, 0.10), ("a c", "a' c'"), pad=B, inset=0.16)
    for t in (11.35, 11.75):
        for x in (-1.13, 1.13):
            recess(l, l.on(s.put(0, {"q": (x, t, 2.4)})["q"]), 0.06, 0.09, 0.12)
    # shield
    v, f = twin({"n0": (0, 5.5, 1.22), "n": (21, 5.5, 1.12), "u": (42, 4.2, 0.9), "t": (66, 3.9, 0.8), "s1": (91, 5.2, 0.78), "s2": (80, 6.2, 1.0), "s3": (93, 7.4, 0.85), "b1": (76, 9.6, 0.82), "b2": (36, 10.4, 0.95), "a": (13, 9.0, 1.08), "a0": (0, 9.0, 1.12), "x": (27, 7.1, 1.4)},
                ["n0 n x a a0", "n u t s1 s2 x", "x s2 s3 b1", "x b1 b2 a"], front_)
    c = shield(s, 6.5, v, f, 0.55)
    l = plate(p, c, "coat", (0.22, 0.15), ("n x a", "n' x' a'", "x s2", "x' s2'"), pad=B, inset=0.28)
    for n in ("", "'"):
        stud(p, l, s, c.cage.mix("t" + n, 0.45, "u" + n, 0.2, "x" + n, 0.2, "s1" + n, 0.15), 0.23)
    return p


def calf(side):
    """Calf plate: two tails under a wide plate, a raised panel on top."""
    p = Part("calf", (2.5, -1, -20), (12, 9, -8), 0.04, {"lowerleg_L": 1})
    s = F.shin
    for k in (1, -1):
        v = {n: rear_(x * k, t, g) for n, (x, t, g) in {"a": (30, 7.8, 0.64), "b": (64, 7.8, 0.64), "c": (56, 11.2, 0.68), "d": (36, 11.2, 0.68)}.items()}
        plate(p, shield(s, 8, v, ["a b c d"], 0.36), "coat", (0.18, 0.1), pad=B, inset=0.12)
    v, f = twin({"p0": (0, 4.1, 0.78), "p": (38, 4.1, 0.74), "q": (68, 4.6, 0.72), "r": (85, 6.1, 0.72), "r2": (78, 8.3, 0.7), "d": (36, 9.0, 0.85), "d0": (0, 8.8, 0.9), "m": (37, 6.3, 1.05), "m0": (0, 6.3, 1.12)},
                ["p0 p m m0", "m0 m d d0", "p q r m", "m r r2 d"], rear_)
    c = shield(s, 5, v, f, 0.5)
    l = plate(p, c, "mark", (0.20, 0.13), ("p m d", "p' m' d'", "m r", "m' r'"), pad=B, inset=0.25)
    for n in ("", "'"):
        stud(p, l, s, c.cage.mix("r" + n, 0.72, "m" + n, 0.28), 0.22)
    v, f = twin({"a0": (0, 3.9, 1.1), "a": (31, 3.9, 1.0), "b": (33, 4.5, 1.08), "c": (21, 6.8, 1.4), "c0": (0, 6.8, 1.45)}, ["a0 a b c c0"], rear_)
    c = shield(s, 4, v, f, 0.5)
    l = plate(p, c, "accent" if side == "R" else "coat", (0.16, 0.12))
    for n in ("", "'"):
        recess(l, l.on(c.cage.mix("b" + n, 0.75, "c0", 0.25)), 0.08, 0.1, 0.13)
    return p


def ankle(side):
    """A closed cuff round the foot of the shin with a plate in front, a clasp behind and a joint disc on either side."""
    p = Part("ankle", (4, -4, -26), (13.5, 8, -17), 0.035, {"lowerleg_L": 1})
    s = F.shin
    tube = Wrist(B.near(p.lo, p.hi).grow(0.1), s.axis(13.2), s.w, s.f, -1.2, 1.6, reach=3.0)
    f, mesh = tube.ring([(-0.52, -0.25), (-0.6, 0.3), (-0.44, 0.52), (0.42, 0.52), (0.6, 0.34), (0.52, -0.25)], 48)
    l = p.layer(f, "coat", 0.03)
    l.shell = mesh
    for t in (-0.3, 0.28):  # a line under either edge
        l.press(Field(lambda *q, t=t: cp.abs(dot_(s, *q) - 13.2 - t) - 0.024), 0.07, 0.05)

    def out(t, x, h):
        """Frame at way t and angle x, h over the tube."""
        q = s.axis(t) + s.ray(x)
        r = 1 - float(tube(*(cp.asarray([k], "f4") for k in q))[0])
        return Frame(s.axis(t) + s.ray(x) * (r + h), s.ray(x), -s.w)

    g = out(13.2, 0, 0.5)
    c = [(-0.72, 0.5), (0.72, 0.5), (0.72, -0.24), (0.46, -0.72), (-0.46, -0.72), (-0.72, -0.24)]
    l = p.layer(slab(g, c, -0.6, 0.16), "coat", 0.035)
    l.press(plane(g, 1).poly(c).ring(0.07), 0.07, 0.1, detail=False)
    l.press(plane(g, 1).rect((0, 0.16), 0.34, 0.06, 0.05), 0.14, 0.05, paint="void")
    g = out(13.2, 180, 0.5)
    l = p.layer(slab(g, [(-0.62, 0.42), (0.62, 0.42), (0.62, -0.42), (-0.62, -0.42)], -0.6, 0.14), "coat3", 0.035)
    for x in (0.34, -0.34):
        l.press(plane(g, 1).rect((x, 0), 0.055, 0.24, 0.04), 0.14, 0.05, paint="void")
    for k, v in ((1, 1.36), (-1, -1.87)):  # on the sock, just proud of the cuff
        g = Frame(SHOE.point(v, 5.72, -0.2), SHOE.v * k, -s.w)
        l = p.layer(drum(g, 1.02, -1.0, 0.34, taper=0.1), "coat", 0.03)
        l.press(~plane(g, 1.5).disc((0, 0), 0.86), 0.08, 0.1, detail=False)
        l.press(plane(g, 1.5).disc((0, 0), 0.62), 0.12, 0.04, detail=False, paint="coat3")
        k = p.layer(drum(g, 0.48, 0.0, 0.42, taper=0.08), "metal", 0.03)
        k.press(plane(g, 1).rect((0, 0), 0.26, 0.05, 0.04, 45), 0.12, 0.05, paint="void")
    return p


def dot_(limb, x, y, z):
    """The way along a limb."""
    return limb._polar(x, y, z)[0]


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


# the boot without its sole, seen from the side (ahead, up) and from above (inwards, ahead)
SIDE = [(-2.3, 0.3), (-2.5, 1.2), (-2.56, 2.4), (-2.5, 3.6), (-2.3, 4.7), (-2.05, 6.0), (-1.95, 8.0), (3.1, 8.0), (3.1, 6.4), (3.35, 5.25), (4.1, 4.35), (5.0, 3.6), (6.0, 3.08), (7.0, 2.8), (7.8, 2.5), (8.35, 1.95), (8.55, 1.25), (8.4, 0.3)]
SIDE = np.vstack([curve(SIDE[:7], 6), curve(SIDE[7:], 6)])
PLAN = loop([(0.05, -2.52), (0.95, -2.3), (1.5, -1.55), (1.62, -0.3), (1.66, 1.2), (1.8, 2.8), (2.08, 4.4), (2.28, 5.8), (2.3, 7.1), (1.82, 8.1), (0.6, 8.6), (-0.75, 8.35), (-1.65, 7.4), (-2.1, 5.9), (-2.08, 4.4), (-1.85, 2.8), (-1.68, 1.2), (-1.6, -0.3), (-1.45, -1.55), (-0.9, -2.3)])


def last(grow=0.0, round_=1.35):
    """The boot's outer shape: its side view crossed with its plan, the corner between them rounded, narrower upwards."""
    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = SHOE.local(x, y, z)
        k = 1 + 0.065 * cp.clip(u - 1.6, 0, 3.6)
        a = SCULPT._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = SCULPT._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        return cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r - grow

    return Field(fn)


def shoe(v, w, u):
    return SHOE.point(v, u, w)


COLLAR = [(3.5, 5.0), (2.4, 4.6), (1.2, 4.0), (0.3, 3.62), (-0.5, 3.72), (-1.2, 4.3), (-1.6, 5.1), (-4, 5.1)]  # upper edge, front to back


def boot(front_half):
    """Boot: panelled leather on one unbroken midsole with bolted lugs, two plates over the instep, a framed heel, a plain toe cap.

    It is made in two halves that meet at the ball of the foot, one for the foot bone and one for the toes; the toe half
    slides inside the foot half.
    """
    def make(side):
        p = Part("toe" if front_half else "boot", (3.5, -8.8, -28.2), (15.5, 7.5, -21.2 if not front_half else -23), 0.04, {("toe_L" if front_half else "foot_L"): 1}, density=1.25)
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        near = lambda half: Field(lambda *q: cp.abs(SHOE.local(*q)[0] - 0.05) - half)
        rim = pl.poly(PLAN)
        cut = ahead(4.55) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0  # the sliding part of the toe half is a size smaller
        # a dark core, then one unbroken midsole all round it, with notches along its lower edge for a tread
        core = [(-2.6, 0.26), (-2.2, 0.2), (6.3, 0.2), (7.6, 0.34), (8.6, 0.66), (8.7, 1.0), (-2.6, 1.2)]
        l = p.layer(rim.grow(0.02 + thin) & sv.poly(core) & cut, "rubber", 0.04)
        for w in np.arange(-2.1, 8.4, 0.62):
            l.press(sv.rect((w, 0.1), 0.1, 0.3, 0.03), 0.2, 0.06)
        mid = [(-4, 2.12), (-1.95, 2.04), (-1.25, 1.62), (1.1, 1.56), (2.2, 1.46), (3.4, 1.36), (4.6, 1.3), (6.9, 1.28), (7.6, 1.5), (8.15, 1.88), (10, 1.94)]
        low, foot_ = [(10, 0.86), (8.6, 0.48)], lambda w: float(np.interp(w, [-4, -2.45, -1.9, 6.3, 7.6, 8.7], [0.3, 0.12, 0.0, 0.0, 0.13, 0.5]))
        for a, b, h in ((7.62, 7.36, 0.42), (6.64, 6.38, 0.44), (5.66, 5.4, 0.44), (4.6, 4.34, 0.44), (3.66, 3.4, 0.44), (2.74, 1.3, 0.3), (0.32, 0.06, 0.44), (-0.62, -0.88, 0.44), (-1.56, -1.82, 0.44)):
            low += [(a, foot_(a)), (a - 0.05, foot_(a) + h), (b + 0.05, foot_(b) + h), (b, foot_(b))]
        low += [(-2.45, 0.12), (-4, 0.3)]
        whole = rim.grow(0.3 + thin) & sv.poly(mid + low)
        l = p.layer(whole & cut - rim.grow(-0.5), "rubber", 0.05)
        l.press(~(rim.grow(0.6) & sv.poly(mid + low).grow(-0.1)), 0.08, 0.12, detail=False)
        # one line all the way round, a sunk field at the ball and one at the heel
        l.press(sv.line([(w, u - 0.4) for w, u in mid], 0.05), 0.12)
        if front_half:
            l.press(sv.poly([(5.5, 0.6), (7.1, 0.6), (6.9, 0.78), (5.5, 0.78)]) & ~ahead(7.4), 0.1, 0.05)
            for v in (-0.62, 0.05, 0.72):
                l.press(fv.rect((v, 1.02), 0.2, 0.26, 0.05) & ahead(7.6), 0.16, 0.05)
        else:
            l.press(sv.poly([(-1.4, 0.62), (0.6, 0.62), (0.3, 1.0), (-1.1, 1.04)]), 0.12, 0.05)
            l.press(sv.poly([(3.1, 0.6), (4.7, 0.6), (4.6, 0.82), (3.3, 0.86)]), 0.12, 0.05)
            l.press(fv.poly([(-0.75, 0.2), (-0.6, 0.62), (0.7, 0.62), (0.85, 0.2)]) & behind(-1.7), 0.18, 0.06)
            l.press(fv.rect((0.05, 1.2), 0.62, 0.2, 0.05) & behind(-1.7), 0.12, 0.05)
        # the welt that joins sole and upper, with its stitches
        w_ = [(w, u + 0.05) for w, u in mid]
        l = p.layer((rim.grow(0.2 + thin) & sv.line(w_, 0.13) & cut) - rim.grow(-0.4), "leather", 0.035)
        for w in np.arange(-1.7, 7.3, 0.27):
            l.press(sv.rect((w, float(np.interp(w, *np.array(w_).T)) + 0.03), 0.085, 0.028, 0.02), 0.05, 0.03)
        # leather
        edge = sv.poly([(-4, 0.9), (10, 0.7), (10, 9), (3.5, 9)] + COLLAR)
        l = p.layer(last(thin) & edge & cut & rim.grow(0.1 + thin if front_half else 0.3), "leather", 0.05)
        if not front_half:
            band_ = sv.line(COLLAR, 0.3)
            l.press(band_, -0.07, 0.07, detail=False)
            l.press(sv.line([(w, u - 0.42) for w, u in COLLAR[1:-2]], 0.025), 0.05)
            # one side panel, a window for the vents
            side_ = [(0.62, 1.86), (3.72, 1.58), (4.08, 2.12), (3.36, 2.82), (1.75, 2.5), (0.62, 2.42)]
            l.press(sv.poly(side_), -0.1, 0.09, detail=False)
            l.press(sv.poly(side_).grow(-0.13).ring(0.02), 0.04, 0.04)
            for w in (1.9, 2.4, 2.9):
                l.press(sv.rect((w, 2.13), 0.075, 0.24, 0.05, 20), 0.16, 0.05, paint="void")
        if front_half:
            for w in (5.24, 5.46):  # two folds where the shoe bends
                l.press(sv.line([(w - 0.1, 1.5), (w, 2.4), (w + 0.2, 3.8)], 0.05), 0.07, 0.09)
            # toe cap: one round shell with a clean edge, a line along it and two screws at either end of the edge
            back_ = [(5.72, 0.8), (5.72, 1.7), (6.02, 2.5), (6.42, 3.4), (6.9, 5)]
            cap = back_ + [(12, 5), (12, 0.8)]
            c = p.layer(last(0.2, 1.05) & sv.poly(cap) & rim.grow(0.2) & sv.poly([(w, u + 0.1) for w, u in mid] + [(12, 9), (-4, 9)]), "coat3", 0.03)
            c.press(sv.line(back_, 0.12), 0.1, 0.12, detail=False)
            c.press(sv.line([(w + 0.42, u) for w, u in back_], 0.03), 0.1, 0.05)
            c.press(pl.rect((0.05, 7.35), 0.62, 0.2, 0.1), 0.07, 0.06, detail=False)
            c.press(pl.rect((0.05, 7.35), 0.36, 0.05, 0.04), 0.1, 0.05, paint="void")
            for w, u in ((6.38, 1.78), (6.7, 1.74)):
                c.press(sv.disc((w, u), 0.06), 0.12, 0.05, paint="void")
            return p
        # heel: a frame with a tab behind the ankle, round a smooth leather cup
        frame_ = [(-4, 1.6), (0.2, 1.6), (-0.3, 2.5), (-0.42, 3.2), (-0.3, 3.78), (-0.95, 4.3), (-1.42, 5.35), (-4, 5.35)]
        hole = [(-4, 1.5), (-0.72, 1.5), (-0.86, 2.5), (-1.08, 3.24), (-1.75, 3.72), (-4, 3.9)]
        c = p.layer(last(0.24) & sv.poly(frame_), "coat3", 0.045)
        c.press(~sv.poly(frame_).grow(-0.09), 0.09, 0.12, detail=False)
        c.press(sv.poly(hole).grow(0.08), 0.06, 0.1, detail=False)
        c.press(sv.poly(hole), 0.17, 0.05, paint="leather", detail=False)
        spine_ = fv.poly([(-0.55, 1.5), (-0.55, 3.6), (-0.72, 4.05), (0.82, 4.05), (0.65, 3.6), (0.65, 1.5)]) & behind(-1.2)
        c.press(spine_ & sv.poly(hole).grow(0.02), -0.15, 0.06, paint="coat3", detail=False)
        c.press(fv.poly([(-0.42, 1.6), (-0.36, 2.55), (0.46, 2.55), (0.52, 1.6)]) & behind(-1.2), 0.16, 0.06, paint="void")
        c.press(fv.poly([(-0.5, 4.75), (-0.42, 5.05), (0.52, 5.05), (0.6, 4.75)]) & behind(-1.0), 0.1, 0.05)
        for s in (-0.5, 0.6):
            c.press(fv.disc((s, 4.28), 0.075) & behind(-1.0), 0.12, paint="void")
        c.press(sv.disc((-1.62, 4.0), 0.12), 0.14, 0.05, paint="void")
        # a strap from the heel over the side to the instep, with its buckle
        way = [(-0.3, 2.86), (1.5, 3.12), (3.4, 3.95)]
        c = p.layer(last(0.17) & sv.line(way, 0.28), "nylon", 0.03)
        for k in (0.2, -0.2):
            c.press(sv.line([(w - 0.25 * k, u + k) for w, u in way], 0.02), 0.045, 0.04)
        c = p.layer(last(0.31) & sv.rect((1.62, 3.17), 0.3, 0.37, 0.08, 15), "metal", 0.03)
        c.press(sv.rect((1.62, 3.17), 0.17, 0.22, 0.05, 15), 0.12, 0.05, detail=False, paint="coat3")
        c.press(sv.rect((1.62, 3.17), 0.045, 0.2, 0.03, 15), -0.08, 0.05)
        # two plates over the instep, one over the other, both with the boot's own round
        for grow, a, b in ((0.18, (3.2, 3.5), (4.62, 2.2)), (0.36, (2.68, 4.1), (3.62, 3.06))):
            up = lambda q: (q[0] + 0.68 * 3, q[1] + 0.73 * 3)
            q = [a, b, up(b), up(a)]
            c = p.layer(last(grow, 1.1) & sv.poly(q), "coat3", 0.03)
            c.press(~sv.poly(q).grow(-0.11), 0.09, 0.12, detail=False)
            m = lambda k, h: (a[0] * (1 - k) + b[0] * k + 0.68 * h, a[1] * (1 - k) + b[1] * k + 0.73 * h)
            if grow > 0.3:
                c.press(sv.line([m(0.5, 1.0), m(0.5, 3)], 0.27) & near(0.62), 0.08, 0.06, detail=False)
                c.press(sv.line([m(0.5, 1.0), m(0.5, 3)], 0.055) & near(0.4), 0.1, 0.05, paint="void")
                c.press(sv.disc(m(0.34, 0.3), 0.065), 0.12, 0.05, paint="void")
                c.press(sv.disc(m(0.66, 0.3), 0.065), 0.12, 0.05, paint="void")
            else:
                c.press(sv.line([m(0.8, 0.9), m(0.8, 3)], 0.03) & near(0.9), 0.08, 0.05)
        return p
    return make


SOCK = np.array([  # height in the boot's frame: front, back, inside, outside of the sock there
    (2.6, 2.2, -1.85, 1.25, -1.2), (3.7, 2.3, -1.95, 1.32, -1.32), (4.5, 2.4, -2.0, 1.25, -1.5), (5.0, 2.15, -2.02, 1.2, -1.6), (5.5, 1.8, -2.02, 1.16, -1.64), (6.2, 1.46, -2.02, 1.14, -1.68), (7.4, 1.42, -2.1, 1.16, -1.74)])


def gaiter(side):
    """The sock between the ankle's cuff and the boot. Its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.6, -3.4, -26.5), (13, 8, -18), 0.036, ["run", (8, 3.5, -21.0), (0, 0, -1), 0.0, 2.8, {"lowerleg_L": 1}, {"foot_L": 1}])
    rows_ = [curve(np.c_[SOCK[:, 0], SOCK[:, k]], 6) for k in range(1, 5)]
    pitch = 0.64
    skin = Wrist(B.near(p.lo, p.hi).grow(0.1), SHOE.point(-0.1, 5.6, -0.2), SHOE.u, SHOE.w, -0.9, 1.5, reach=3.2)  # never inside the foot

    def fn(x, y, z):
        v, u, w = cp.broadcast_arrays(*SHOE.local(x, y, z))
        ahead, back_, in_, out_ = (cp.interp(u.ravel(), g32(r[:, 0]), g32(r[:, 1])).reshape(u.shape) for r in rows_)
        a, b = (ahead - back_) / 2, (in_ - out_) / 2
        d = (((cp.abs(w - (ahead + back_) / 2) / a) ** 2.3 + (cp.abs(v - (in_ + out_) / 2) / b) ** 2.3 + 1e-6) ** (1 / 2.3) - 1) * cp.minimum(a, b)
        d = cp.minimum(d, skin(x, y, z))
        return d + 0.24 * (1 - cp.abs(cp.sin(cp.pi * (u - 6.2) / pitch)) ** 0.55)

    ends = Field(lambda *q: (lambda u: cp.maximum(2.7 - u, u - 6.2 - pitch))(SHOE.local(*q)[1]))
    p.layer(Field(fn, *SHOE.box(2.6, 7.5, (-2.4, 2.8))) & ends, "nylon", 0.03)
    return p


def helmet(side):
    """Closed helmet: a low V brow over a recessed visor, a grey mask, open jaw frame, round ear caps, a crest."""
    p = Part("helmet", (-4.6, -5.9, 28.9), (4.6, 5.8, 39.4), 0.03, {"head": 1}, density=1.5)
    M = (0, 0.2, 34.0)
    sv, fv = flank(), front()
    H = lambda v, f, thick, mirror=True, ease=0.16: S(v, f, thick, mirror, 0.05, M, ease)
    away = Field(lambda x, y, z: 1.2 - cp.abs(x))
    within = lambda w: Field(lambda x, y, z: cp.abs(x) - w)

    def egg(c, r, k=2.5):
        c, r = np.array(c, float), np.array(r, float)
        return Field(lambda x, y, z: ((cp.abs((x - c[0]) / r[0]) ** k + cp.abs((y - c[1]) / r[1]) ** k + cp.abs((z - c[2]) / r[2]) ** k) ** (1 / k) - 1) * float(r.min()), c - r, c + r)

    # soft core
    p.layer((egg((0, -0.1, 33.9), (2.72, 3.6, 3.4)) | ball((0, -1.5, 31.4), (2.25, 2.6, 2.1))) & sv.poly([(-6, 29.3), (-1.2, 29.3), (0.4, 30.6), (3.2, 32.0), (6, 32.6), (6, 40), (-6, 40)]), "rubber", 0.05)
    # skull: a high dome, a raised arc from the brow to the tail, a dark fan under the arc
    dome = egg((0, 0.05, 34.15), (3.08, 4.0, 3.8))
    l = p.layer(dome & sv.poly([(-6, 35.3), (0.4, 35.0), (6, 34.6), (6, 40), (-6, 40)]), "coat", 0.02)
    fan = [(-1.55, 36.12), (-0.75, 36.6), (0.1, 36.86), (0.85, 36.92), (1.6, 36.85), (2.35, 36.5), (2.95, 35.9), (3.0, 35.4), (-1.6, 35.4)]
    l.press(sv.poly(fan) & away, 0.3, 0.05, paint="void", detail=False)
    for y in (-0.35, 0.35, 1.05, 1.75, 2.4):
        l.press(sv.line([(0.6 + (y - 0.6) * 0.7, 35.7), (0.6 + (y - 0.6) * 1.05, 37.1)], 0.045) & sv.poly(fan) & away, 0.08, 0.06)
    # a flat rail over the fan from the brow to the tail: a crown between two sloping sides
    def rail(y, z, lift):
        x = (1 - abs((y - 0.05) / 4.0) ** 2.5 - abs((z - 34.15) / 3.8) ** 2.5) ** 0.4
        n = np.array((x**1.5 / 3.08, np.sign(y - 0.05) * abs((y - 0.05) / 4.0) ** 1.5 / 4.0, np.sign(z - 34.15) * abs((z - 34.15) / 3.8) ** 1.5 / 3.8))
        return np.array((3.08 * x, y, z)) + n / np.linalg.norm(n) * lift
    arc = curve([(-2.85, 36.1), (-2.0, 36.83), (-0.95, 37.4), (0.1, 37.66), (1.1, 37.66), (2.05, 37.36), (2.8, 36.74), (3.35, 35.8)], 3)
    c, v = np.array((0.5, 34.6)), {}
    for i, q in enumerate(arc):
        q = np.array(q)
        inn = (c - q) / np.linalg.norm(c - q)
        for name, d, lift in (("o", 0.0, 0.03), ("p", 0.2, 0.25), ("q", 0.52, 0.25), ("r", 0.66, 0.08)):
            v[f"{name}{i}"] = rail(*(q + inn * d), lift)
    c = H(v, [f"{a}{i} {a}{i + 1} {b}{i + 1} {b}{i}" for i in range(len(arc) - 1) for a, b in ("op", "pq", "qr")], 0.4)
    k = plate(p, c, "coat", None, bevel=0.03, inset=0)
    for i in (15, 18):
        for g in (1, -1):
            q = c.cage.mix(f"p{i}", 0.25, f"q{i}", 0.25, f"p{i + 1}", 0.25, f"q{i + 1}", 0.25) * (g, 1, 1)
            recess(k, k.on(q), 0.055, 0.085, 0.12)
    # the painted field in front, between crest and rail, ends at a seam across the dome
    l.press(Field(lambda x, y, z: cp.abs(y + 0.8) - 0.035) & away, 0.1, 0.04)
    l.paint(Field(lambda x, y, z: y + 0.8) & away, "mark")
    for s in (1, -1):
        recess(l, l.on((1.3 * s, -8, 36.45), (0, 1, 0)), 0.055, 0.085, 0.12)
    # band from the temple round the back: an upright face, a narrow top facet, a dark underside
    top_ = [(2.78, -1.95, 36.12), (3.12, -1.1, 36.16), (3.46, 0.35, 36.12), (3.5, 1.7, 36.02), (3.22, 2.95, 35.86), (2.2, 3.98, 36.05), (0.92, 4.3, 36.18)]
    low_ = [(2.72, -2.08, 35.42), (3.16, -1.15, 35.22), (3.52, 0.3, 34.98), (3.58, 1.75, 33.98), (3.34, 3.0, 34.08), (2.28, 4.06, 34.55), (0.92, 4.4, 34.86)]
    inn_ = [(2.5, -1.8, 36.4), (2.82, -1.0, 36.42), (3.08, 0.4, 36.4), (3.1, 1.65, 36.3), (2.85, 2.65, 36.18), (1.98, 3.55, 36.42), (0.92, 3.85, 36.56)]
    # twice the points on the way round, on a curve as seen from above; its steps in height stay straight
    def finer(q):
        q = np.array(q)
        r = np.linspace(0, len(q) - 1, 2 * len(q) - 1)
        return np.c_[curve(q, 2)[:, :2], np.interp(r, range(len(q)), q[:, 2])]
    top_, low_, inn_ = finer(top_), finer(low_), finer(inn_)
    n = range(len(top_) - 1)
    v = {f"t{i}": q for i, q in enumerate(top_)} | {f"b{i}": q for i, q in enumerate(low_)} | {f"i{i}": q for i, q in enumerate(inn_)}
    c = H({f"a{i}": q * (0.94, 0.94, 1) + (0, 0, 0.1) for i, q in enumerate(low_)} | {f"d{i}": q * (0.9, 0.9, 1) - (0, 0, 0.3) for i, q in enumerate(low_)}, [f"a{i} a{i + 1} d{i + 1} d{i}" for i in n], 0.4)
    p.layer(c.sym(), "rubber", 0.04)
    c = H(v, [f"t{i} t{i + 1} b{i + 1} b{i}" for i in n] + [f"i{i} i{i + 1} t{i + 1} t{i}" for i in n], 0.45)
    l = plate(p, c, "coat", (0.13, 0.09), ("i4 t4 b4", "i8 t8 b8"), sym=True, bevel=0.025, seam=0.022)
    step(l, c, "t0 t1 t2 b2 b1 b0", -0.1, 0.08, 0.5, sym=True, wall=0.07)
    for s in (1, -1):
        for x, y, z, d in ((3.1, -1.5, 35.72, (-1, 0.55, 0)), (8, 2.72, 34.6, (-1, 0, 0)), (8, 2.72, 34.98, (-1, 0, 0))):
            recess(l, l.on((x * s, y, z), (d[0] * s, d[1], d[2])), 0.07, 0.09, 0.13)
    # crest
    crest = [(-4.72, 36.3), (-4.5, 36.75), *curve([(-4.2, 36.98), (-2.6, 37.84), (-1.78, 38.24), (-0.5, 38.52)], 4), (-0.42, 38.78), (0.98, 38.84), *curve([(1.28, 38.46), (2.3, 38.1), (3.2, 37.55), (3.95, 36.8), (4.5, 35.92)], 3), (4.42, 35.62), (3.6, 35.62), (3.2, 36.6), (2, 37.3), (0, 37.4), (-1.7, 36.9), (-3.2, 36.0), (-4.3, 35.78)]
    l = p.layer(within(0.88) & sv.poly(crest), "coat3", 0.025)
    l.press(~within(0.72), 0.13, 0.13, detail=False)
    ch = within(0.5)
    l.press(within(0.62) & sv.poly([(-5.2, 36.05), (-4.62, 37.1), (-3.98, 36.85), (-4.0, 35.7), (-5.0, 35.5)]), 0.24, 0.12, paint="void", detail=False)
    l.press(ch & sv.poly([(-3.75, 36.4), (-3.75, 38.2), (-1.95, 38.9), (-1.95, 37.4)]), 0.09, 0.05)
    l.press(within(0.4) & sv.poly([(-3.5, 36.6), (-3.5, 38), (-3.3, 38), (-3.3, 36.6)]), 0.22, 0.04, paint="void")
    l.press(within(0.4) & sv.poly([(-2.35, 37), (-2.35, 39), (-2.15, 39), (-2.15, 37)]), 0.22, 0.04, paint="void")
    l.press(within(0.6) & sv.poly([(-0.5, 38.0), (-0.75, 39.2), (-0.28, 39.2), (-0.3, 38.0)]), 0.24, 0.04, paint="void")
    l.press(ch & sv.poly([(1.6, 37.6), (1.75, 39), (3.0, 38.6), (2.9, 37)]), 0.09, 0.05)
    l.press(within(0.4) & sv.poly([(1.85, 37.6), (1.9, 39), (2.12, 39), (2.05, 37.6)]), 0.22, 0.04, paint="void")
    l.press(ch & sv.poly([(3.55, 36.4), (4.3, 37.5), (5.2, 36.2), (4.2, 35.7)]), 0.09, 0.05)
    side_ = ~within(0.6)
    for a in ([(-1.82, 36.5), (-1.72, 38.6)], [(0.55, 37.3), (1.12, 38.7)], [(2.95, 36.8), (3.35, 37.8)]):
        l.press(sv.line(a, 0.05), 0.12)
    l.press(sv.line([(-3.9, 36.45), (-1.9, 37.6), (0.3, 38.1), (2.0, 37.75), (3.1, 37.05), (3.9, 36.0)], 0.04) & side_, 0.09)
    # tail under the crest: grip block, dark slot with two rivets, a painted block
    g = Frame((0, 4.12, 35.4), (0, 1, 0.05))
    p.layer(box(g, 0.8, 0.95, 0.22, 0.05), "rubber", 0.03)
    p.layer(box(Frame(g.point(0, 0.46, 0.06), g.w, g.u), 0.7, 0.36, 0.3, 0.08), "coat3", 0.025)
    l = p.layer(box(Frame(g.point(0, -0.42, 0.06), g.w, g.u), 0.76, 0.32, 0.32, 0.08), "coat", 0.025)
    for s in (1, -1):
        p.layer(ball(g.point(s * 0.45, 0.0, 0.24), 0.1), "steel", 0.0)
    # brow
    c = H({"l0": (0, -5.26, 34.6), "l1": (0.56, -5.22, 34.6), "l2": (1.75, -4.02, 35.02), "l3": (2.72, -2.12, 35.42),
           "m0": (0, -4.85, 35.3), "m1": (0.56, -4.8, 35.3), "u0": (0, -4.38, 35.98), "u1": (0.62, -4.34, 35.98), "u2": (1.66, -3.32, 36.3), "u3": (2.66, -1.66, 36.3)},
          ["l0 l1 m1 m0", "m0 m1 u1 u0", "l1 l2 u2 u1 m1", "l2 l3 u3 u2"], 0.42)
    l = plate(p, c, "coat", (0.13, 0.09), ("l1 m1 u1", "l2 u2"), sym=True, bevel=0.022, seam=0.022)
    recess(l, l.on((0, -9, 35.38), (0, 1, 0)), 0.47, 0.1, 0.24, r=0.04)
    for s in (1, -1):
        recess(l, l.on((1.2 * s, -8, 35.85), (0, 1, 0)), 0.13, 0.045, 0.12, turn=-14 * s)
    # shade under the brow
    c = H({"a0": (0, -4.98, 34.86), "a1": (0.56, -4.92, 34.86), "a2": (1.66, -3.84, 35.2), "a3": (2.66, -1.95, 35.58), "a4": (3.05, -0.9, 35.3),
           "b0": (0, -4.72, 34.42), "b1": (0.62, -4.68, 34.42), "b2": (1.76, -3.72, 34.84), "b3": (2.72, -1.95, 35.16), "b4": (3.05, -0.85, 34.98)}, [f"a{i} a{i + 1} b{i + 1} b{i}" for i in range(4)], 0.4)
    p.layer(c.sym(), "rubber", 0.03)
    # visor, set back inside its gasket
    lens = egg((0, -0.1, 33.8), (2.96, 4.66, 2.85), 2.2)
    hole = [(-9, 35.6), (-0.86, 35.6), (-0.8, 34.35), (-0.5, 33.98), (-2.25, 32.72), (-9, 31.4)]
    p.layer(lens & sv.poly(hole).grow(0.25), "visor", 0.01)
    low = Field(lambda x, y, z: z - 33.6 - 0.1 * cp.abs(x))  # there the mask covers the gasket and must not let it through
    p.layer((lens.grow(0.12) - lens.grow(-0.3)) & (sv.poly(hole).grow(0.2) - sv.poly(hole)) - low, "rubber", 0.02)
    p.layer((lens.grow(0.05) - lens.grow(-0.3)) & (sv.poly(hole).grow(0.12) - sv.poly(hole)) & low, "rubber", 0.02)
    # upright posts in the temple recess
    p.layer((lens.grow(0.02) - lens.grow(-0.4)) & sv.poly([(-0.62, 34.45), (-0.62, 35.3), (0.1, 35.3), (0.1, 33.6), (-0.2, 33.6), (-0.2, 34.1)]), "coat3", 0.03)
    # jaw: a bar from the ear to the mask, an open frame under it
    c = H({"a": (2.5, -2.36, 32.78), "b": (3.38, -0.2, 34.02), "c": (3.5, 0.12, 33.42), "d": (2.7, -1.98, 32.3)}, ["a b c d"], 0.5)
    l = plate(p, c, "coat", (0.13, 0.09), sym=True, bevel=0.022)
    l.press(polyseg([c.cage.mix("a", 0.78, "b", 0.22), c.cage.mix("d", 0.74, "c", 0.26)], 0.045).sym(), 0.1, 0.05)
    l.press(polyseg([c.cage.mix("a", 0.62, "b", 0.1, "d", 0.28), c.cage.mix("b", 0.72, "a", 0.05, "c", 0.23)], 0.05).sym(), 0.1, 0.05)
    c = H({"a": (2.34, -2.2, 32.4), "b": (2.72, -1.72, 32.12), "c": (3.3, 0.0, 33.0), "d": (3.34, 0.5, 32.7), "e": (3.1, 0.5, 31.7), "f": (2.1, -2.15, 30.6)}, ["a b c d e f"], 0.45)
    l = plate(p, c, "coat", (0.13, 0.09), sym=True, bevel=0.022)
    w = [c.cage.mix("a", 0.5, "f", 0.32, "e", 0.18), c.cage.mix("b", 0.6, "c", 0.3, "e", 0.1), c.cage.mix("d", 0.55, "e", 0.25, "c", 0.2), c.cage.mix("e", 0.8, "f", 0.05, "d", 0.15), c.cage.mix("f", 0.62, "e", 0.24, "a", 0.14)]
    q = sv.poly([(k[1], k[2]) for k in w]) & Field(lambda x, y, z: 1.2 - cp.abs(x))
    l.press(q, 0.22, 0.11, paint="void", detail=False)
    l.press(sv.line([(w[2][1] - 0.62, w[2][2] + 0.4), (w[4][1] + 1.35, w[4][2] - 0.1)], 0.06) & q, -0.1, 0.05)
    for s in (1, -1):
        # guard under the ear
        c = S({"a": (3.12 * s, 0.05, 33.3), "b": (3.42 * s, 0.4, 32.3), "c": (3.4 * s, 0.75, 31.98), "d": (3.3 * s, 1.75, 32.02), "e": (3.42 * s, 2.0, 32.55), "f": (3.45 * s, 2.0, 33.3)}, ["a b c d e f"], 0.55, False, 0.05, M)
        k = plate(p, c, "coat", (0.13, 0.09), bevel=0.022)
        recess(k, k.on((8 * s, 1.3, 32.45), (-s, 0, 0)), 0.1, 0.1, 0.16)
        # ear
        e = Frame((3.2 * s, 1.1, 34.2), (s, 0, 0), (0, 0, 1))
        p.layer(drum(e, 1.36, -0.6, 0.34, taper=0.1), "coat", 0.02)
        h = p.layer(drum(e, 1.1, -0.5, 0.56, taper=0.14), "metal", 0.02)
        h.press(plane(e, 1).disc((0, 0), 0.86), 0.2, 0.04, detail=False, paint="coat3")
        k = p.layer(drum(e, 0.74, 0.0, 0.52, taper=0.1), "coat3", 0.02)
        k.press(plane(e, 1).disc((0, 0), 0.56).ring(0.05), 0.12, paint="void")
        k.press(plane(e, 1).disc((0, 0), 0.3).ring(0.04), 0.1, paint="void")
        k.press(plane(e, 1).disc((0, 0), 0.1), 0.12, paint="void")
        for a in range(6):
            t = np.radians(60 * a + 30)
            h.press(plane(e, 1).disc((0.98 * np.cos(t), 0.98 * np.sin(t)), 0.045), 0.1)
    # nape: a plate over the neck, a bar each side to a block behind the ear
    c = H({"a0": (0, 4.08, 34.32), "a": (1.05, 3.94, 34.3), "b0": (0, 3.95, 33.2), "b": (1.05, 3.8, 33.2), "s": (1.3, 3.7, 34.15), "t": (1.72, 3.52, 33.32), "u": (1.72, 3.42, 32.85), "e0": (0, 3.6, 32.95), "e": (1.05, 3.48, 32.95)},
          ["a0 a b b0", "a s t u b", "b0 b e e0", "b u e"], 0.45)
    l = plate(p, c, "coat", (0.13, 0.09), ("a b",), sym=True, bevel=0.022, seam=0.022)
    for x in (0.86, -0.86):
        recess(l, l.on((x, 9, 33.4), (0, -1, 0)), 0.05, 0.05, 0.12)
    l.press(rear().rect((0, 34.02), 0.3, 0.035, 0.03), 0.09)
    c = H({"a": (1.62, 3.42, 33.24), "b": (2.55, 2.85, 33.1), "c": (2.45, 2.75, 32.48), "d": (1.62, 3.3, 32.75)}, ["a b c d"], 0.4)
    plate(p, c, "coat", (0.11, 0.08), sym=True, bevel=0.022)
    c = H({"a": (2.62, 2.85, 33.68), "b": (3.3, 1.95, 33.72), "c": (3.34, 1.75, 32.7), "d": (2.95, 2.0, 32.1), "e": (2.5, 2.7, 32.28), "f": (2.45, 2.95, 33.0)}, ["a b c d e f"], 0.45)
    plate(p, c, "coat", (0.12, 0.08), sym=True, bevel=0.022)
    # mask: a keel from the nose to the chin and a frame each side that runs back to the jaw, round a dark ribbed window
    c = H({"a": (1.0, -3.6, 32.15), "b": (2.3, -2.0, 32.4), "c": (2.06, -1.85, 30.8), "d": (0.7, -3.5, 30.4)}, ["a b c d"], 0.35)
    l = p.layer(c.sym(), "rubber", 0.03)
    for i in range(6):
        a, b = c.cage.mix("a", 0.84 - 0.14 * i, "d", 0.16 + 0.14 * i), c.cage.mix("b", 0.84 - 0.14 * i, "c", 0.16 + 0.14 * i)
        l.press(polyseg([a, b], 0.05).sym(), 0.1, 0.06)
    c = H({"n0": (0, -4.72, 33.02), "n1": (0.36, -4.68, 33.02), "p0": (0, -5.02, 32.2), "p1": (0.46, -4.97, 32.2), "v": (0.92, -4.44, 32.26), "w1": (2.54, -3.0, 32.74), "w2": (2.14, -3.3, 32.04), "w3": (1.62, -3.84, 31.86),
           "r1": (2.42, -2.56, 31.0), "r2": (2.06, -2.9, 31.22), "r3": (2.16, -2.5, 30.42), "k2": (1.24, -3.72, 30.3),
           "k1": (1.24, -3.94, 31.06), "c0": (0, -4.5, 30.0), "c1": (0.42, -4.45, 30.0), "c2": (0.92, -4.0, 30.12), "d0": (0, -3.9, 29.5), "d1": (0.5, -3.86, 29.5)},
          ["n0 n1 p1 p0", "n1 v w3 p1", "v w1 w2 w3", "w1 r1 r2 w2", "r1 r3 k2 k1 r2", "p0 p1 c1 c0", "p1 w3 k1 k2 c2 c1", "c0 c1 d1 d0", "c1 c2 d1"], 0.45)
    l = plate(p, c, "coat2", (0.12, 0.08), ("v w3", "k1 k2"), sym=True, bevel=0.022, seam=0.022)
    l.press(front(0).poly([(-0.27, 32.62), (0.27, 32.62), (0.27, 29.95), (-0.27, 29.95)]), 0.17, 0.04, paint="coat3", detail=False)
    l.press(front(0).disc((0, 32.3), 0.06), 0.1, 0.04, paint="void")
    l.press(front(0).line([(0, 31.95), (0, 31.05)], 0.05), 0.08, 0.04, paint="void")
    l.press(front(0).rect((0, 30.62), 0.17, 0.1, 0.03), 0.22, 0.04, paint="void")
    for s in (1, -1):
        for x, z in ((0.66, 30.35), (2.2, 32.5), (2.1, 32.2)):
            recess(l, l.on((x * s, -9, z), (0, 1, 0)), 0.055, 0.055, 0.12)
    return p


def collar(side):
    """Padded stand-up collar with a thick rolled edge, open at the throat; the helmet turns inside it."""
    p = Part("collar", (-5.2, -5.2, 25.6), (5.2, 6.2, 31), 0.03, {"spine4": 1})
    top_ = [(0.95, -3.4, 27.35), (1.5, -3.2, 28.0), (2.35, -2.35, 28.65), (3.05, -0.3, 29.3), (3.15, 1.7, 29.85), (1.98, 3.4, 30.0), (0, 4.0, 30.05)]
    mid_ = [(1.0, -3.8, 27.05), (2.05, -3.5, 27.5), (3.1, -2.05, 28.1), (3.75, 0.3, 28.8), (3.65, 2.4, 29.15), (2.3, 4.1, 29.15), (0, 4.6, 29.2)]
    low_ = [(0.95, -3.9, 26.5), (2.4, -3.4, 26.6), (3.75, -1.8, 27.1), (4.3, 0.8, 27.9), (4.0, 2.9, 27.8), (2.4, 4.4, 27.7), (0, 4.9, 27.7)]
    v = {f"{i},{j}": q for i, r in enumerate((top_, mid_, low_)) for j, q in enumerate(r)}
    c = sheet(v, [(f"{i},{j}", f"{i},{j + 1}", f"{i + 1},{j + 1}", f"{i + 1},{j}") for i in (0, 1) for j in range(6)], {f"0,{j}": 0.55 for j in range(7)} | {"*": 0.85})
    k = c.cage
    at = lambda i, j, t: np.array(k.at[f"{i},{j}"]) * (1 - t) + np.array(k.at[f"{i + 1},{j}"]) * t
    unit = lambda i, j: k.n[list(k.at).index(f"{i},{j}")]
    roll = curve([at(0, j, 0.12) - 0.3 * unit(0, j) for j in range(7)], 6)
    f = c | polyseg(roll, 0.46).sym()
    f.cage = k
    l = p.layer(f, "nylon", 0.11)
    for t, r, d in ((0.62, 0.05, 0.14), (0.78, 0.02, 0.05), (1.0, 0.05, 0.12)):  # under the roll, its stitching, the lower pad
        l.press(polyseg(curve([at(0, j, t) for j in range(7)], 6), r).sym(), d, 0.1)
    l.press(polyseg(curve([at(1, j, 0.55) for j in range(7)], 6), 0.04).sym(), 0.1, 0.1)
    for j in (2, 4):
        l.press(polyseg([at(0, j, 0.1), at(0, j, 1), at(1, j, 1)], 0.04).sym(), 0.09, 0.1)
    # piping along the lapels
    q = curve([at(1, 0, 0.95), at(0, 0, 1.0), np.array(top_[0]) + (0.0, -0.05, 0), np.array(top_[1]) + (-0.12, -0.1, 0.1), np.array(top_[2]) + (-0.15, -0.1, 0.18)], 6)
    p.layer(polyseg(q, 0.1).sym(), "rubber", 0.0)
    return p


def neck(side):
    """The sleeve that closes the gap between the collar and the helmet; it sinks into the suit below and ends inside the helmet."""
    p = Part("collar_neck", (-3.6, -3.6, 26.6), (3.6, 4.8, 33.0), 0.032, ["run", (0, 0, 28.0), (0, 0, 1), 0.0, 3.2, {"spine4": 1}, {"neck": 0.35, "head": 0.65}])
    near = B.near(p.lo, p.hi)
    low = lambda y: 26.9 + 0.22 * (y + 2.4)  # the line where it leaves the suit: higher behind
    gap = lambda x, y, z: 0.36 * cp.clip((z - low(y)) / 0.7, 0, 1)
    f = bellows(near, gap, lambda x, y, z: z - 0.22 * y, 0.62, 0.2, near.lo, near.hi)
    p.layer(f & Field(lambda x, y, z: cp.maximum(low(y) - z, z - 31.4 - 0.32 * y)) & Field(lambda x, y, z: cp.sqrt(x * x + (y - 0.7) ** 2) - 3.3), "nylon", 0.04)
    return p


def suit():
    """Undersuit: piped seams that follow the body, pleated flanks, strapped thighs, bellows at the joints."""
    from suit import SOFT, Cloth, around, gradient, inside, ramp

    c = Cloth("suit")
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

    def calm(field, wall, share=1.0):
        """Cloth held flat by the guard that lies on it."""
        k = lambda p: 1 - share * ramp(field(*p), wall)
        c.shapes.append(lambda p, h: h * k(p))
        c.ops.append(lambda p, h, m: (h * k(p), m))

    slant = lambda x, y, z: (z * 0.83 + cp.abs(x) * 0.56, y, cp.abs(x) * 0.83 - z * 0.56)
    flank = lambda a, b: trunk & Field(lambda x, y, z: cp.maximum(cp.maximum(z - b, a - z), 2.9 - cp.abs(x)))  # not the middle, where the two sides would meet in arrows
    # the cut: loose where no plate or strap lies on it
    c.bulk(arm & around(U, 7.6, U.length + 0.6), 0.34, 1.4)
    c.bulk(arm & around(A, -0.6, 1.9), 0.3, 1.2)
    c.bulk(arm & around(U, 2.6, 8) & U.sector(170, 370), 0.22, 1.4)
    c.bulk(flank(15.1, 18.6), 0.14, 1.2)
    c.bulk(leg & around(S, 8.2, 12.0), 0.2, 1.4)
    c.bulk(Field(lambda x, y, z: z + 22.6), -0.32, 1.4)  # the foot stays inside the boot
    gather(arm & around(U, 6.8, 13), U.coil(-0.4), 0.34, 1.7, 14)
    gather(arm & around(U, -9, 2.4), U.coil(0.5), 0.2, 1.9, 13)
    gather(arm & around(A, 0.6, 2.3), A.coil(0.5), 0.26, 1.6, 15)
    gather(flank(14.7, 19.5), slant, 0.24, 1.7, 18)
    # thin in the crook of the elbow, where the bent arm would push it through the forearm guard's hem
    crook = arm & A.sector(-70, 62) & around(A, -1.2, 3.8)
    c.shapes.append(lambda p, h: h * (1 - 0.9 * ramp(crook(*p), 1.0)))
    # trousers, not skin: cloth spans the middle of the seat and stands off a little around it
    grid = B.level(SOFT)

    def span(p, h):
        """Cloth drawn straight across the back: as far out in the middle as it lies on either side."""
        x, y, z = p
        crest = cp.interp(z.ravel(), cp.asarray([4.5, 5.0, 5.5, 6.0, 6.5, 7.0, 7.5, 8.0, 8.5, 9.0, 9.5, 10.0]), cp.asarray([4.5, 4.82, 5.0, 5.18, 5.3, 5.36, 5.4, 5.34, 5.23, 5.11, 4.84, 4.58])).reshape(z.shape)
        d = crest + 0.27 - 0.14 * cp.clip(1 - cp.abs(x) / 2.2, 0, 1) - y
        d = (d + cp.sqrt(d * d + 0.01)) / 2
        out = cp.maximum(gradient(grid, B.lo, cp.stack([a.ravel() for a in p], 1))[:, 1].reshape(y.shape), 0.5)
        k = ramp(cp.maximum(5.65 - z, 2.0 - y), 1.5) * ramp(cp.maximum(z - 9.9, cp.abs(x) - 2.8), 0.9)
        return (h + k * cp.minimum(d / out, 1.4)).astype("f4")

    c.shapes.append(span)
    c.bulk(Field(lambda x, y, z: cp.maximum(cp.maximum(2.2 - z, z - 7.0), 0.5 - y)) - arm, 0.2, 2.5)
    # creases first, and only where a joint gathers the cloth: armpit, elbow, waist, hip, knee
    c.folds(arm & around(U, -9, 3.0), U.coil(0.5), 0.26, 1.2, seed=3)
    c.folds(arm & around(U, 6.5, 13), U.coil(-0.4), 0.3, 0.95, seed=4)
    c.folds(arm & around(A, 0.6, 3.0), A.coil(0.5), 0.24, 1.0, seed=5)
    c.folds(leg & around(T, 0.6, 5.2), T.coil(0.45), 0.26, 1.5, seed=6)
    c.folds(leg & around(T, 12.4, 20), T.coil(-0.3), 0.26, 1.05, seed=7)
    c.folds(leg & around(S, 3.5, 16), S.coil(0.3), 0.2, 1.1, seed=8)
    calm(leg & around(S, 0.6, 9.0), 0.9, 0.85)  # under the shin and calf plates and their straps
    calm(leg & around(S, 11.3, 20), 0.7, 0.9)  # inside the gaiter
    calm(inside(A, 3.4, 2.5, 10.4), 0.7, 0.92)  # under the forearm guard's sleeve
    # waist: between the plates and the pleated flank runs a strip of plain cloth with slanted creases, piped on both sides
    c.folds(flank(11.0, 21.5), slant, 0.27, 1.1, seed=9)
    inner = curve([(5.2, 21.6), (3.75, 18.8), (3.1, 16.2), (3.25, 13.6), (3.9, 11.0)], 8)
    outer = curve([(7.2, 21.0), (5.6, 18.4), (5.0, 16.0), (5.25, 13.6), (6.1, 11.0)], 8)
    c.panel(trunk & Field(lambda x, y, z: cp.maximum(cp.maximum(cp.where(y > 0, 11.25, 10.0) - z, z - 21.0), x - 2.62 - 0.012 * (z - 14.5) ** 2)), 0.12, pillow=0.05, mat="nylon", smooth=0.85)
    side = Field(lambda x, y, z: cp.maximum(cp.maximum(10.0 - z, z - 20.6), 4.85 + 0.022 * (z - 15.6) ** 2 - x)) - arm
    c.ribs(side, Field(lambda x, y, z: z - 0.32 * cp.abs(y) + 0.1 * x), 0.92, 0.2, 0.3, 0.75)
    for see in (front(), rear()):
        for q in (inner, outer):
            c.piping(see.line(q, 0.0), below(21.6) - arm)
    # shoulder yoke: padded all round, where the plates leave it bare
    sh = U.chart(90)
    yoke = arm & around(U, -1.0, 2.9)
    c.quilt(yoke, sh, 1.3, 0.13)
    # bellows round the armhole, front and back, between chest and shoulder plates
    hole = Field(lambda x, y, z: cp.sqrt((x - 7.4) ** 2 + (z - 24.6) ** 2 + 1e-6))
    c.ribs(Field(lambda x, y, z: cp.maximum(cp.maximum(17.8 - z, z - 27.4), cp.maximum(3.3 - x, x - 7.6))) & Field(lambda x, y, z: hole(x, y, z) - 5.2) & Field(lambda x, y, z: 2.4 - hole(x, y, z)) - yoke, hole, 0.86, 0.2, 0.3, 0.75)
    c.piping(U.ringline(3.3, 0.25), arm & U.sector(140, 268))  # behind only, from the sleeve's panel to the seam inside the arm
    # sleeve: one stitched panel outside that narrows to the elbow, piped, and a doubled seam down the triceps
    tab = lambda t: 54 - 3.2 * cp.maximum(t - 5.0, 0) - 1.1 * cp.maximum(t - 8.0, 0)  # half width in degrees
    def wedge(*p):
        t, f, o = U._polar(*p)
        a = cp.degrees(cp.arctan2(o, f))
        return (cp.abs((a - 93 + 180) % 360 - 180) - tab(t)) * 0.0175 * cp.sqrt(f * f + o * o)
    out = arm & Field(wedge) & around(U, 3.4, 10.4)
    c.panel(out, 0.15, pillow=0.07, mat="nylon", smooth=0.4)
    c.piping(out, r=0.06, lift=0.1)
    c.seam(U.ringline(9.0, 0.0), 0.08, 0.05, U.turn(), out.grow(-0.2))
    c.piping(U.ray_line(268), arm & around(U, 3.4, 9.6))
    c.piping(U.ray_line(192), arm & around(U, 3.4, 9.6), r=0.07, lift=0.12)
    c.seam(U.ray_line(212), 0.1, 0.055, U.along(), arm & around(U, 3.5, 9.5))
    calm(arm & U.sector(-24, 204) & around(U, 6.2, 8.3), 0.6, 0.9)  # under the armband
    c.ribs(arm & around(U, 9.8, U.length + 0.3) - out.grow(0.1), U.along(), 0.78, 0.26, 0.3, 0.7, "rubber")
    c.ribs(arm & around(A, -0.4, 2.4), A.along(), 0.78, 0.26, 0.3, 0.7, "rubber")
    pad = F.fore.frame(-0.35, 97, 0.0, 0.5).o
    calm(Field(lambda x, y, z: cp.sqrt((x - pad[0]) ** 2 + (y - pad[1]) ** 2 + (z - pad[2]) ** 2) - 1.9), 0.8, 0.92)  # under the elbow cap
    calm(arm & around(A, -0.95, 0.25), 0.5, 0.9)  # and under its strap
    for a in (28, 268):
        c.piping(A.ray_line(a), arm & around(A, 2.7, 9.2))
    # neck
    c.ribs(Field(lambda x, y, z: cp.maximum(27.6 - z, cp.abs(x) - 4.5)), Field(lambda x, y, z: z - 0.25 * y), 0.72, 0.17, 0.3, 0.7, "rubber")
    # hips in front: a broad sash each side that runs from the belt down into the groin, one panel above, one below
    ahead = Field(lambda x, y, z: y - 0.6)
    sash = front(-0.5).poly([(6.6, 11.5), (4.7, 11.5), (1.0, 7.7), (1.0, 5.9), (1.6, 5.6), (6.6, 9.6)])
    c.panel(sash, 0.14, pillow=0.05, mat="nylon", smooth=0.8, stitch=False)
    c.piping(front(-0.5).line([(4.7, 11.5), (1.0, 7.7)], 0.0), ahead)
    c.piping(front(-0.5).line([(6.6, 9.6), (1.6, 5.6), (1.0, 5.9)], 0.0), ahead)
    c.seam(front(-0.5).line([(5.9, 10.9), (1.0, 6.75)], 0.0), 0.07, 0.05, Field(lambda x, y, z: x * 0.77 + z * 0.64), sash.grow(-0.15))
    c.seam(front(-0.5).line([(0.0, 12), (0.0, 3.0)], 0.0), 0.1, 0.05, Field(lambda x, y, z: z), Field(lambda x, y, z: z - 9.0))
    # seat: one pebbled panel across the middle, wide at the top, under a piped yoke that passes clear of it
    behind = Field(lambda x, y, z: 1.0 - y)
    f = rear(1.0).poly([(-2, 8.9), (3.7, 8.9), (4.1, 8.1), (3.2, 6.1), (2.6, 5.6), (-2, 5.6)]).grow(0.3)
    c.panel(f, 0.13, pillow=0.06, mat="nylon", smooth=0.9)
    c.piping(f, behind, mat="suit")
    c.seam(rear(1.0).line([(0, 10.6), (0, 9.4)], 0.0), 0.1, 0.05, Field(lambda x, y, z: z), behind)
    c.piping(rear(1.0).line(curve([(0.0, 10.75), (2.9, 10.7), (4.6, 9.6), (5.5, 7.3), (6.3, 5.0)], 8), 0.0), behind)
    # thigh: broad wraps round the back, one overlapping the next, clear of the crotch, cut into pads by cross seams
    for i, (t, w) in enumerate(((7.0, 2.2), (9.7, 2.4), (12.3, 1.9))):
        r = leg & T.sector(66, 292) & T.sash(t, w, 0.14)
        c.panel(r, 0.15, pillow=0.08, mat="nylon" if i % 2 == 0 else "leather", smooth=0.8, stitch=False)
        c.piping(r)
        for a in np.arange(84 + 14 * i, 288, 41):
            c.seam(T.ray_line(a), 0.09, 0.05, None, r.grow(-0.16))
    # knee pit
    c.ribs(leg & T.sector(70, 290) & around(T, 14.0, T.length + 0.2), T.along(), 0.8, 0.26, 0.3, 0.7, "rubber")
    c.ribs(leg & S.sector(70, 290) & around(S, -0.4, 2.8), S.along(), 0.8, 0.26, 0.3, 0.7, "rubber")
    # calf: a ladder of pads down the middle, a plain panel on either side
    for a, b, mat in ((60, 160, "nylon"), (200, 300, "nylon")):
        r = leg & S.sector(a, b) & around(S, 4.4, 12.2)
        c.panel(r, 0.1, pillow=0.06, mat=mat, smooth=0.7, stitch=False)
        c.piping(r)
    r = leg & S.sector(163, 197) & around(S, 3.6, 12.6)
    c.panel(r, 0.1, mat="leather", smooth=0.9, stitch=False)
    c.ribs(r.grow(-0.12), S.along(), 1.1, 0.1, 0.15, 0.93)
    c.ribs(leg & around(S, 12.7, 18), S.along(), 0.72, 0.2, 0.3, 0.7, "rubber")
    return dye_hands(c, F)


PIECES = {"helmet": helmet, "collar": collar, "collar_neck": neck, "chest": chest, "back": back, "harness": harness, "straps": straps, **{f"abdomen_{i}": abdomen(i) for i in range(4)},
          "belt": belt, "pelvis": pelvis}
SIDED = {"hanger": hanger, "pauldron": pauldron, "armband": armband, "bracer": bracer, "elbow": elbow, "thigh": thigh, "poleyn": poleyn, "lame_upper": lame_upper, "lame_mid_upper": lame_mid_upper, "lame_lower": lame_lower, "knee": knee, "greave": greave, "calf": calf, "ankle": ankle,
         "boot": boot(False), "toe": boot(True), "gaiter": gaiter}
SIDED |= gloves(B, F)
