"""Relay: a slim combat android. Glossy pointed mask with one slanting light, chevron breast, bare mechanical waist."""

from copy import copy

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd

from body import STEP, Body, Limb
from forms import *
from gloves import gloves
from preview import looks
from rig import Rig
import sculpt as SCULPT

SEX = "male"
TITLE = "Relay"
CLASS = "Android"
SHEET = {"front": (311, 0), "side": (768, 90), "back": (1224, 180)}
SCALE, CROWN = 14.27, 18
LOOK = looks({
    "coat": ("3D4B69", 0.36, 0),
    "mark": ("3D4B69", 0.36, 0),
    "coat2": ("9B9C9E", 0.38, 0.8),
    "coat3": ("292C32", 0.48, 0),
    "accent": ("CE9238", 0.38, 0),
    "metal": ("74767A", 0.32, 0.85),
    "steel": ("96979A", 0.36, 1),
    "rubber": ("25262A", 0.8, 0),
    "nylon": ("3A3632", 0.9, 0),
    "leather": ("232428", 0.55, 0),
    "visor": ("101114", 0.09, 0),
    "glow": ("FFA62B", 0.4, 0),
    "suit": ("323338", 0.88, 0),
})

HIPS = ((-8, 1.0), (-3, 0.955), (2, 0.905), (6, 0.9), (10, 0.9), (13, 0.955), (15, 1.0))  # height, how wide the hips are there


def slimmed(b):
    """The mannequin with narrower hips, for the suit and all that lies on it: its distance grid, drawn together across."""
    x, _, z = (b.lo[i] + STEP * np.arange(n) for i, n in enumerate(b.shape))
    k = np.interp(z, *np.array(HIPS).T)
    k = np.convolve(np.pad(k, 7, "edge"), np.ones(15) / 15, "valid")
    wide = 1 + (k - 1) * np.clip((12 - np.abs(x)[:, None]) / 3, 0, 1)  # the arms stay where they are
    at = cp.asarray((x[:, None] / wide - b.lo[0]) / STEP, "f4")
    j, m = cp.arange(b.shape[1], dtype="f4"), cp.arange(b.shape[2], dtype="f4")
    b.sdf = nd.map_coordinates(b.sdf, cp.stack(cp.broadcast_arrays(at[:, None, :], j[None, :, None], m[None, None, :])), order=1, mode="nearest")
    b.soft = {0: b.sdf}
    return b


B = slimmed(Body(SEX))
R = Rig()
F = Fit(B, R)
HIDE = lambda c: (c[:, 2] > 29.0) & (np.abs(c[:, 0]) < 6)
WIDE = 1.2  # the rig's ribs are wider than the sheet's


def worn(q):
    """The game's waist slider stands at -100 for this figure and draws a stiff plate on the pelvis further in than the
    cloth under it, which hangs on the thighs in part. A place on the belt, that much further out."""
    x, y, z = q
    a, b = np.clip(((z - 4) / 9, (z - 15) / 8), 0, 1)
    pull, share = 0.25 * a * a * (3 - 2 * a) * (1 - b * b * (3 - 2 * b)), np.interp(z, (9, 12.5, 16), (0.05, 0.4, 0.95))
    return np.array((x * (1 - pull * share) / (1 - pull), 1 + (y - 1) * (1 - pull * share / 2) / (1 - pull / 2), z))


def S(verts, faces, thick, mirror=True, grow=0.1, inside=None):
    return sheet(verts, faces, thick, mirror, grow, inside)


def shield(limb, t, verts, faces, thick, grow=0.1):
    """A plate on a limb; t is somewhere along the limb behind it."""
    return sheet(verts, faces, thick, False, grow, limb.axis(t))


def bolts(p, l, points, r=0.2, along=(0, 1, 0), sym=True):
    for x, y, z in points:
        for s in (1, -1) if sym else (1,):
            p.bolt(l, (x * s, y, z), r, along=(along[0] * s, *along[1:]))


def flat(a, b, c):
    """The height y over (x, z) of the plane through three corners."""
    a, b, c = (np.array(q, float) for q in (a, b, c))
    n = np.cross(b - a, c - a)
    return lambda x, z: float(a[1] - (n[0] * (x - a[0]) + n[2] * (z - a[2])) / n[1])


def rings(p, frame, r, h=0.45, mat="coat2", deep=0.5):
    """The kit's joint disc: a turned cap with two fine grooves and a screw in the middle."""
    p.layer(drum(frame, r * 1.12, -deep, h * 0.45, taper=0.05), "rubber", 0.03)
    a = p.layer(drum(frame, r, -deep, h, taper=0.09), mat, 0.03)
    q = plane(frame, 1.5)
    a.press(q.disc((0, 0), r * 0.76), 0.07, 0.06, detail=False)
    a.press(q.disc((0, 0), r * 0.6).ring(0.03), 0.07, paint="void")
    a.press(q.disc((0, 0), r * 0.4), -0.06, 0.05)
    a.press(q.disc((0, 0), r * 0.2), 0.12, 0.05, paint="void")
    return a


def turned(frame, profile, n=14):
    """A turned part as a mesh of its own: (radius, height along w) from end to end."""
    a = np.linspace(0, 2 * np.pi, n, endpoint=False)
    v = np.concatenate([frame.o + frame.w * w + r * (np.outer(np.cos(a), frame.v) + np.outer(np.sin(a), frame.u)) for r, w in profile])
    return outward(v, [(i * n + j, i * n + (j + 1) % n, (i + 1) * n + (j + 1) % n, (i + 1) * n + j) for i in range(len(profile) - 1) for j in range(n)])


def piping(points, r, n=8):
    """A round rod along points with rounded ends, as a mesh of its own."""
    q = np.asarray(points, float)
    d = np.gradient(q, axis=0)
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    q, d = np.vstack([q[:1] - d[:1] * r * 0.8, q, q[-1:] + d[-1:] * r * 0.8]), np.vstack([d[:1], d, d[-1:]])
    a = np.cross(d, (0, 0, 1.0))
    a /= np.linalg.norm(a, axis=1, keepdims=True)
    b, t = np.cross(d, a), 2 * np.pi * np.arange(n) / n
    k = np.r_[0.45, np.ones(len(q) - 2), 0.45] * r
    v = np.concatenate([q[i] + k[i] * (np.outer(np.cos(t), a[i]) + np.outer(np.sin(t), b[i])) for i in range(len(q))])
    m = len(q)
    walls = [(i * n + j, i * n + (j + 1) % n, (i + 1) * n + (j + 1) % n, (i + 1) * n + j) for i in range(m - 1) for j in range(n)]
    o = (m - 1) * n
    return outward(v, walls + [(0, j + 1, j, 0) for j in range(1, n - 1)] + [(o, o + j, o + j + 1, o) for j in range(1, n - 1)])


def outward(v, quads):
    """Triangles of the quads, all facing out of the solid."""
    f = np.array([t for a, b, c, d in quads for t in ((a, b, c), (a, c, d)) if len(set(t)) == 3])
    q = v[f] - v.mean(0)
    return v, f if np.einsum("ij,ij->", q[:, 0], np.cross(q[:, 1], q[:, 2])) > 0 else f[:, ::-1]


# ---- head ----------------------------------------------------------------------------------------------------

def helmet(side):
    """A long swept-back shell: faceted black mask, blades along the jaw, overlapping plates that end in a point behind."""
    p = Part("helmet", (-4.4, -5.7, 29.6), (4.4, 5.6, 39.5), 0.03, {"head": 1}, density=1.5)
    M = (0, 0.0, 34.5)
    sv, fv = flank(), front()
    H = lambda v, f, thick, mirror=True, inside=M: S(v, f, thick, mirror, 0.04, inside)

    def egg(c, r, k=2.4):
        c, r = np.array(c, float), np.array(r, float)
        return Field(lambda x, y, z: ((cp.abs((x - c[0]) / r[0]) ** k + cp.abs((y - c[1]) / r[1]) ** k + cp.abs((z - c[2]) / r[2]) ** k) ** (1 / k) - 1) * float(r.min()), c - r, c + r)

    # dark inside, seen under the blades and round the plate behind
    core = egg((0, 0.95, 35.1), (2.62, 2.45, 2.7)) | egg((0, -0.9, 33.6), (1.5, 2.9, 2.7)) | egg((0, -0.3, 36.0), (2.3, 1.9, 1.8))
    l = p.layer(core & sv.poly([(-6, 30.9), (-3.2, 31.0), (-1.5, 31.7), (0.2, 32.6), (2.6, 32.9), (6, 34), (6, 40), (-6, 40)]), "rubber", 0.05)
    for k in range(4):  # ribs behind the jaw
        l.press(sv.line([(1.35 + 0.42 * k, 32.6), (1.95 + 0.42 * k, 35.4)], 0.07) & Field(lambda x, y, z: 1.6 - cp.abs(x)), 0.16, 0.08, paint="void")
    # socket that the neck runs into
    neck = Frame((0, 0.1, 32.0), (0, 0.06, 1), (0, 1, 0))
    l = p.layer(drum(neck, 2.12, -1.3, 1.6), "rubber", 0.05)
    for w in (-0.95, -0.55, -0.15, 0.25):
        l.press(Field(lambda *q, w=w: cp.abs(neck.local(*q)[2] - w) - 0.07), 0.12, 0.1)
    # mask: a fan of flat facets that meet over the light bar, two quiet ones below
    v = {"s1": (2.92, -0.95, 36.15), "s2": (3.0, -1.1, 35.3), "b1": (2.34, -2.38, 34.15), "b2": (1.66, -3.15, 33.0), "b3": (0.98, -3.86, 31.7), "b4": (0.58, -4.2, 30.95), "b0": (0, -4.24, 30.9),
         "c": (0, -5.06, 34.95), "n0": (0, -5.12, 34.0), "n1": (0, -4.78, 32.6), "t2": (2.62, -0.35, 37.25)}
    for i, u in enumerate((0.27, 0.55, 0.8, 1.0)):  # the brow curves, the creases stay straight as seen from the front
        a, b = u ** 1.28, u ** 0.85
        v |= {f"m{i}": (0, -5.06 + 2.6 * a, 34.95 + 2.95 * b), f"k{i}": (1.6 * b, -5.06 + 2.96 * a, 34.95 + 2.8 * b), f"o{i}": (2.62 * b, -5.06 + 4.71 * a, 34.95 + 2.3 * b)}
    c = H(v, ["m0 k0 c", "k0 o0 c", *[f"m{i} m{i + 1} k{i + 1} k{i}" for i in range(3)], *[f"k{i} k{i + 1} o{i + 1} o{i}" for i in range(3)], "c o0 o1 o2 o3 s1", "c s1 s2 b1 b2 n0", "n0 b2 b3 n1", "n1 b3 b4 b0"], 0.4)
    l = p.layer(c, "visor", 0.012)
    l.press(c.cage.rim(0.06), 0.05, 0.05)
    # the light: a slim slot cut into the glass, a round tube lying sunk in it
    way = np.array([l.on((x, -9, z), (0, 1, 0)).o for x, z in zip(np.linspace(-1.7, 2.26, 34), np.linspace(33.5, 35.73, 34))])
    into = np.array((0, 0.4, 0)) - way * (1, 1, 0)
    into /= np.linalg.norm(into, axis=1, keepdims=True)
    slot = lambda r: union(*[polyseg(way + into * d, r) for d in (0, 0.05, 0.1)])
    bare = copy(l)
    bare.base = (l.full if l.base is None else l.base).copy()

    def glass(q, order=1):
        """The oven splits a mirror's triangles until its normals agree and pulls the new points onto it: show it the
        glass as it was before the slot, and nothing within the slot, whose walls and tube it would tear."""
        d = bare.sample(q, order)
        return np.where(cp.asnumpy(slot(0.25)(*g32(np.atleast_2d(q)).T)) < 0, 1.0, d) if order == 1 else d
    l.sample = glass
    l.press(slot(0.18), 0.24, 0.05, detail=False, paint="void")
    l.paint(slot(0.235), "void")
    lie = (way + into * 0.12)[1:-1]
    l_, r_ = lie[lie[:, 0] < -0.2], lie[lie[:, 0] > 0.2]
    fold = np.array([np.mean([np.polyval(np.polyfit(q[:4, 0] if q is r_ else q[-4:, 0], (q[:4] if q is r_ else q[-4:])[:, i], 1), 0) for q in (l_, r_)]) for i in (0, 1, 2)])
    near = [fold + (q - fold) * 0.12 / np.linalg.norm(q - fold) for q in (l_[-1], r_[0])]  # as far on both sides, for an even mitre
    q = np.vstack([l_[np.linspace(0, len(l_) - 1, 5).round().astype(int)], near[0], fold, near[1], r_[np.linspace(0, len(r_) - 1, 6).round().astype(int)]])
    tube = piping(q, 0.1)
    d = near[1] - fold
    ring = slice(7 * 8, 8 * 8)  # the ring in the fold: the cut through two rods that meet at an angle is an ellipse
    tube[0][ring, 1] = fold[1] + (tube[0][ring, 1] - fold[1]) * np.linalg.norm(d[:2]) / abs(d[0])
    p.layer(polyseg(lie, 0.03), "glow", 0.0).shell = tube  # only a thread in the sculpture, or the slot behind the tube would be baked as light
    # blades along the jaw: a bright chamfered upper edge over a long cheek
    c = H({
        "u0": (0.6, -4.34, 31.0), "u1": (1.22, -3.72, 32.2), "u2": (1.74, -3.16, 33.2), "u3": (2.4, -2.42, 34.2), "u4": (3.06, -1.25, 35.2), "u5": (3.42, 0.0, 35.92), "u6": (3.56, 1.25, 36.32), "u7": (3.46, 2.6, 36.5), "tip": (3.05, 4.0, 36.36),
        "r0": (0.86, -4.3, 30.94), "r1": (1.6, -3.62, 31.95), "r2": (2.16, -3.0, 32.95), "r3": (2.86, -2.2, 33.9), "r4": (3.56, -1.0, 34.82), "r5": (3.86, 0.2, 35.45), "r6": (3.92, 1.35, 35.86), "r7": (3.7, 2.65, 36.14),
        "l0": (0.7, -4.2, 30.76), "l1": (1.6, -2.7, 31.35), "l2": (2.42, -1.35, 32.05), "l3": (2.86, -0.95, 32.72), "l5": (3.42, 1.15, 33.45), "l6": (3.5, 1.55, 33.9), "l7": (3.52, 2.25, 34.7), "l8": (3.34, 3.05, 35.4)},
        ["u0 u1 r1 r0", "u1 u2 r2 r1", "u2 u3 r3 r2", "u3 u4 r4 r3", "u4 u5 r5 r4", "u5 u6 r6 r5", "u6 u7 r7 r6", "u7 tip r7",
         "r0 r1 l1 l0", "r1 r2 r3 l3 l2 l1", "r3 r4 r5 l6 l5 l3", "r5 r6 r7 l8 l7 l6", "r7 tip l8"], 0.42)
    out = Field(lambda x, y, z: 1.0 - cp.abs(x))
    low = flank(-9).poly([(-1.35, 30.5), (-1.02, 32.6), (-0.6, 33.5), (0.0, 34.15), (1.0, 34.6), (2.35, 34.98), (4.5, 35.4), (6, 30)])
    k = p.layer(c.grow(-0.15) & low.grow(0.3), "metal", 0.03)
    k.seam(sv.line([(-0.55, 32.2), (0.1, 33.2), (1.5, 33.55)], 0.028) & out, 0.1)
    recess(k, k.on((8, 1.25, 34.15), (-1, 0, 0)), 0.04, 0.4, 0.12, turn=-65)
    recess(k, k.on((-8, 1.25, 34.15), (1, 0, 0)), 0.04, 0.4, 0.12, turn=65)
    l = p.layer(c - low, "coat2", 0.028)
    l.press(c.cage.line("u0 u1 u2 u3 u4 u5 u6 u7 tip", 0.05).sym(), 0.05, 0.1, detail=False)
    l.seam(sv.line([(-2.62, 31.3), (-2.3, 32.1), (-1.25, 33.05), (-0.75, 33.3)], 0.028) & out, 0.12)
    for y, z in ((-0.42, 34.85), (2.55, 35.75)):
        for s in (1, -1):
            recess(l, l.on((8 * s, y, z), (-s, 0, 0)), 0.05, 0.11, 0.13, turn=40 * s)
    # shell over the ears
    c = H({
        "a": (3.0, -0.95, 35.4), "b": (2.94, -0.58, 36.3), "c": (2.7, 0.02, 37.12), "d": (2.56, 0.4, 37.5), "e": (2.44, 1.9, 37.85), "f": (2.25, 3.2, 37.55), "g": (2.02, 4.66, 37.0),
        "h": (2.74, 4.32, 36.12), "i": (3.18, 2.7, 36.25), "j": (3.34, 1.3, 36.1), "k": (3.32, 0.1, 35.7), "l": (3.14, -0.8, 35.15)},
        ["a b k l", "b c d j k", "d e i j", "e f g h i"], 0.4)
    l = plate(p, c, "coat", (0.13, 0.09), sym=True, bevel=0.025)
    for y, z in ((0.55, 37.25), (2.65, 36.75)):
        for s in (1, -1):
            recess(l, l.on((8 * s, y, z), (-s, 0, 0)), 0.09, 0.09, 0.14)
    # wedge between shell and crown
    c = H({"a": (1.9, -1.3, 37.72), "b": (2.2, 0.0, 38.12), "c": (2.24, 1.9, 38.22), "d": (2.16, 3.0, 37.95), "e": (2.6, 1.95, 37.8), "f": (2.7, 0.5, 37.5), "g": (2.5, -0.35, 37.35)}, ["a b f g", "b c d e f"], 0.35)
    l = plate(p, c, "coat3", (0.1, 0.07), sym=True, bevel=0.022)
    for s in (1, -1):
        p.bolt(l, (2.9 * s, -0.25, 38.3), 0.13, along=(-s, 0, -1))
    # crown: one long plate from the lip over the mask to the point behind
    rows_ = [(-2.62, 37.98, 0.85, 1.42, 1.66, 0.04, 0.1, 0.18), (-2.3, 38.24, 0.9, 1.5, 1.8, 0.04, 0.15, 0.36), (-1.3, 38.62, 1.0, 1.72, 2.06, 0.05, 0.22, 0.56), (0.2, 38.88, 1.05, 1.86, 2.22, 0.05, 0.26, 0.62), (1.7, 38.88, 1.05, 1.9, 2.26, 0.05, 0.27, 0.64),
             (3.2, 38.46, 1.0, 1.8, 2.14, 0.05, 0.25, 0.6), (4.95, 37.52, 0.7, 1.32, 1.6, 0.04, 0.16, 0.42)]
    v = {}
    for i, (y, z, x1, x2, x3, d1, d2, d3) in enumerate(rows_):
        back_ = 0.05 * i
        v |= {f"{i},0": (0, y, z), f"{i},1": (x1, y - 0.02 * back_, z - d1), f"{i},2": (x2, y - 0.4 * back_, z - d2), f"{i},3": (x3, y - 0.9 * back_, z - d3)}
    c = H(v, [f"{i},{j} {i},{j + 1} {i + 1},{j + 1} {i + 1},{j}" for i in range(6) for j in range(3)], 0.42)
    l = plate(p, c, "mark", (0.12, 0.08), sym=True, bevel=0.025)
    l.seam(c.cage.line(" ".join(f"{i},2" for i in range(7)), 0.022).sym(), 0.06)
    l.press(top().poly([(-0.55, -1.2), (0.55, -1.2), (0.8, 0.4), (0.55, 3.2), (-0.55, 3.2), (-0.8, 0.4)]) & Field(lambda x, y, z: 37.0 - z), 0.07, 0.07)
    for x in (0, 1.18, -1.18):
        recess(l, l.on((x, -2.42, 40), (0, 0, -1), (0, -1, 0)), 0.075, 0.075, 0.13)
    for s in (1, -1):
        recess(l, l.on((1.5 * s, 3.3, 40), (0, 0, -1), (0, -1, 0)), 0.06, 0.1, 0.13)
    # plate behind: a hexagon with a flat field in the middle
    c = H({"t0": (0, 4.42, 37.25), "t1": (1.5, 4.2, 37.2), "m": (2.78, 3.2, 35.5), "b1": (1.32, 2.95, 33.0), "b0": (0, 3.05, 32.95), "i0": (0, 4.78, 36.45), "i1": (1.06, 4.72, 36.45), "j0": (0, 4.1, 34.0), "j1": (0.78, 4.05, 34.0)},
          ["t0 t1 i1 i0", "i0 i1 j1 j0", "j0 j1 b1 b0", "t1 m i1", "i1 m j1", "j1 m b1"], 0.42)
    l = plate(p, c, "coat", (0.13, 0.09), ("t1 i1 j1 b1", "i1 i0", "j1 j0"), sym=True, bevel=0.025, seam=0.022, depth=0.07)
    for s in (1, -1):
        for x, z in ((1.2, 36.72), (2.3, 35.3), (1.22, 33.55)):
            recess(l, l.on((x * s, 9, z), (0, -1, 0)), 0.08, 0.08, 0.14)
    # ferrules of the neck hoses
    for s in (1, -1):
        for x, y, z, x1, y1 in ((0.72, 2.0, 32.45, 0.95, 2.05), (1.6, 1.25, 32.3, 1.75, 1.3), (2.1, -0.2, 32.45, 2.25, -0.25)):
            a, b = np.array((x * s, y, z + 0.5)), np.array((x1 * s, y1, z - 0.95))
            g = Frame(b, a - b, (0, 1, 0))
            k = p.layer(drum(g, 0.38, 0, 1.5), "coat2", 0.03)
            k.press(Field(lambda *q, g=g: cp.abs(g.local(*q)[2] - 0.28) - 0.05), 0.07, 0.05)
            k.cut(drum(g, 0.27, -1, 0.2))
    # throat block under the chin
    c = H({"a0": (0, -3.55, 31.35), "a": (0.85, -3.3, 31.4), "b0": (0, -2.75, 30.3), "b": (0.72, -2.55, 30.35), "s": (1.05, -2.2, 31.5), "t": (0.95, -1.8, 30.5)}, ["a0 a b b0", "a s t b"], 0.5, inside=(0, 0, 32))
    plate(p, c, "coat3", (0.1, 0.08), sym=True, bevel=0.025)
    return p


def collar(side):
    """Block under the chin, silver pieces over the collar bones, a padded hose ring round the neck."""
    p = Part("collar", (-7, -5.2, 26.2), (7, 4.6, 31), 0.035, {"spine4": 1})
    ring_ = curve([(0, -2.6, 28.75), (1.5, -2.4, 28.9), (2.55, -1.4, 29.2), (3.0, 0.2, 29.65), (2.75, 1.9, 29.95), (1.6, 3.1, 30.05), (0, 3.45, 30.05)], 8)
    step_ = np.linalg.norm(np.diff(ring_, axis=0), axis=1)
    run_ = np.r_[0, np.cumsum(step_)]
    along = lambda s: np.stack([np.interp(s, run_, ring_[:, i]) for i in range(3)], -1)

    def beads(pitch, r, low, thin, mat, dark=False):
        """A hose of short padded lengths, each drawn in where it meets the next."""
        s = np.linspace(0, run_[-1], 1 + 6 * int(round(run_[-1] / pitch)))
        k = r - thin * (1 - np.abs(np.sin(np.pi * s / s[6])) ** 0.45)
        q = along(s) + (0, 0, low)
        l = p.layer(union(*[capsule(q[i], q[i + 1], k[i], k[i + 1]) for i in range(len(q) - 1)]).sym(), mat, 0.03)
        for i in range(6, len(q) - 1, 6):
            a, d = q[i], (q[i + 1] - q[i - 1]) / np.linalg.norm(q[i + 1] - q[i - 1])
            l.press(Field(lambda x, y, z, a=a, d=d: cp.abs((x - a[0]) * d[0] + (y - a[1]) * d[1] + (z - a[2]) * d[2]) - 0.03, a - 0.75, a + 0.75).sym(), 0.07, 0.05, paint="void" if dark else None)
    beads(1.02, 0.47, 0.0, 0.1, "leather", True)
    beads(0.46, 0.48, -0.62, 0.05, "rubber")
    for s in (0.32 * run_[-1], 0.66 * run_[-1]):  # clasps
        g = Frame(along(s), along(s + 0.1) - along(s - 0.1), (0, 0, 1))
        for h in (g, mirrored(g)):
            k = p.layer(drum(h, 0.57, -0.34, 0.34, taper=0.03), "metal", 0.03)
            k.press(Field(lambda *q, h=h: cp.abs(h.local(*q)[2]) - 0.13), 0.08, 0.05, detail=False)
            k.shell = turned(h, [(0.36, -0.34), (0.53, -0.34), (0.57, -0.29), (0.57, -0.15), (0.49, -0.12), (0.49, 0.12), (0.57, 0.15), (0.57, 0.29), (0.53, 0.34), (0.36, 0.34)])
    # block under the chin
    c = S({"t0": (0, -2.95, 29.35), "t1": (0.85, -2.85, 29.35), "t2": (1.2, -2.3, 29.1), "m0": (0, -4.25, 28.05), "m1": (0.98, -4.15, 28.05), "m2": (1.45, -3.3, 28.15), "b0": (0, -4.4, 27.2), "b1": (0.92, -4.3, 27.2), "b2": (1.32, -3.5, 27.25)},
          ["t0 t1 m1 m0", "t1 t2 m2 m1", "m0 m1 b1 b0", "m1 m2 b2 b1"], 0.5)
    l = plate(p, c, "mark", (0.14, 0.1), ("m2 m1 m0",), sym=True, pad=B, inset=0.2)
    l.press(front(0).rect((0, 28.78), 0.36, 0.05, 0.04), 0.13, paint="void")
    l.press(front(0).rect((0, 27.68), 0.55, 0.045, 0.04), 0.1, paint="void")
    # silver over the collar bones and up to the top of the shoulder
    v = {"i0": (1.62, -3.75, 27.45), "i1": (2.7, -3.05, 28.1), "i2": (3.45, -1.7, 29.05), "i3": (3.75, -0.2, 29.55), "i4": (3.75, 1.35, 29.72),
         "c0": (2.35, -3.8, 27.35), "c1": (3.7, -3.0, 27.85), "c2": (4.75, -1.7, 28.55), "c3": (4.95, -0.2, 28.98), "c4": (4.9, 1.35, 29.12),
         "o0": (2.5, -3.72, 26.95), "o1": (4.45, -2.85, 27.05), "o2": (5.85, -1.7, 27.75), "o3": (6.05, -0.3, 28.36), "o4": (5.8, 1.35, 28.58)}
    c = S(v, [f"i{k} i{k + 1} c{k + 1} c{k}" for k in range(4)] + [f"c{k} c{k + 1} o{k + 1} o{k}" for k in range(4)], 0.5, grow=0.05)
    l = plate(p, c, "coat2", (0.16, 0.11), sym=True, pad=B, inset=0.25, bevel=0.03)
    l.seam(polyseg([c.cage.mix("i2", 0.55, "c2", 0.45), c.cage.mix("c2", 0.5, "o2", 0.5), c.cage.mix("c2", 0.2, "o2", 0.8)], 0.026).sym(), 0.1)
    l.seam(polyseg([c.cage.mix("i3", 0.85, "c3", 0.15), c.cage.mix("i3", 0.1, "c3", 0.9), c.cage.mix("c3", 0.3, "o3", 0.7), c.cage.mix("o3", 0.6, "o4", 0.4)], 0.026).sym(), 0.1)
    bolts(p, l, [(3.55, -9, 27.6)], 0.2)
    return p


def cables(side):
    """Hoses and small rods between the collar and the helmet. They bend with the neck."""
    p = Part("collar_cables", (-2.9, -3.4, 28.3), (2.9, 3.4, 33), 0.03, ["run", (0.0, 0.8, 29.2), (0.0, 0.0, 1.0), 0.0, 2.2, {"spine4": 1}, {"head": 1}])
    hoses = [([(0.934, 2.047, 31.6), (1.005, 2.062, 31.15), (1.35, 2.25, 30.4), (1.75, 2.3, 29.2), (1.85, 2.2, 28.6)], 0.26), ([(1.74, 1.297, 31.45), (1.786, 1.312, 31.0), (2.08, 1.4, 30.2), (2.3, 1.3, 29.2), (2.36, 1.2, 28.7)], 0.25),
             ([(2.24, -0.247, 31.6), (2.286, -0.262, 31.15), (2.42, -0.35, 30.2), (2.45, -0.5, 28.8)], 0.26)]
    for q, r in hoses:
        c = curve(q, 10)
        l = p.layer(polyseg(c, r).sym(), "nylon", 0.0)
        # braid: two spirals of fine cords
        run = np.r_[0, np.cumsum(np.linalg.norm(np.diff(c, axis=0), axis=1))]
        t = np.arange(0, run[-1], 0.03)
        at = np.stack([np.interp(t, run, c[:, i]) for i in range(3)], 1)
        d = np.gradient(at, axis=0)
        d /= np.linalg.norm(d, axis=1, keepdims=True)
        a = np.cross(d, (0.3, 1, 0.1))
        a /= np.linalg.norm(a, axis=1, keepdims=True)
        b = np.cross(d, a)
        for k in (1, -1):
            for o in (0, 0.5):
                w = (2 * np.pi * (t / 0.62 + o))[:, None] * k
                l.press(polyseg((at + r * (a * np.cos(w) + b * np.sin(w)))[::2], 0.035).sym(), 0.06, 0.05)
    # rods and pistons
    for x, y0, y1, r in ((0.0, 2.25, 2.3, 0.2), (0.38, 2.2, 2.35, 0.13), (1.0, -2.1, -1.75, 0.2)):
        p.layer(capsule((x * 0.95, y1, 32.3), (x * 1.1, y0, 28.6), r).sym() if x else capsule((0, y1, 32.3), (0, y0, 28.6), r), "rubber" if x < 0.5 else "steel", 0.0)
    p.layer(capsule((1.08, -2.1, 30.1), (1.1, -2.15, 28.6), 0.3).sym(), "metal", 0.03)
    # throat: stepped dark blocks
    for z, w, y in ((30.35, 0.62, -2.35), (29.7, 0.52, -2.45), (29.1, 0.62, -2.5)):
        p.layer(box(Frame((0, y, z), (0, -1, 0.1)), w, 0.29, 0.4, 0.06), "rubber", 0.03)
    return p


# ---- trunk ---------------------------------------------------------------------------------------------------

def chest(side):
    """Three chevrons like the bow of a boat, each over the next, a gold wedge under the first."""
    p = Part("chest", (-6.4, -7.9, 17.0), (6.4, 0.5, 28), 0.04, {"spine4": 1})
    w = WIDE
    # lowest
    c = S({"t0": (0, -5.7, 22.2), "t1": (2.9 * w, -5.0, 22.4), "s1": (3.65 * w, -4.8, 20.85), "s2": (2.1 * w, -5.45, 19.0), "q0": (0, -6.32, 17.6), "m0": (0, -6.5, 19.9)}, ["t0 t1 s1 m0", "m0 s1 s2", "m0 s2 q0"], 0.5)
    l = low = plate(p, c, "coat", (0.18, 0.12), ("m0 s2",), sym=True, pad=B, inset=0.25)
    bolts(p, l, [(3.3 * w, -9, 20.85)], 0.2)
    l.seam(polyseg([c.cage.mix("s2", 0.65, "s1", 0.35), c.cage.mix("s2", 0.45, "t1", 0.35, "m0", 0.2)], 0.025).sym(), 0.09)
    # middle
    b = {"b0": (0, -6.0, 24.6), "b1": (4.5 * w, -3.2, 26.4), "s1": (4.86 * w, -3.35, 25.3), "s2": (5.1 * w, -3.65, 23.25), "p0": (0, -7.02, 20.05), "n0": (0, -6.62, 22.3)}
    f = flat(b["b0"], b["n0"], b["s2"])
    b |= {n: (b[n][0], f(b[n][0], b[n][2]), b[n][2]) for n in ("b1", "s1")}
    c = S(b, ["b0 b1 s1 s2 n0", "n0 s2 p0"], 0.55)
    l = mid = plate(p, c, "coat", (0.2, 0.14), ("n0 s2",), sym=True, pad=B, inset=0.3)
    wedge = [(-1.5, 23.75), (1.5, 23.75), (0, 21.35)]
    l.press(front(0).poly(wedge).grow(0.07), 0.1, 0.06, paint="void")
    bolts(p, l, [(4.72 * w, -9, 23.6)], 0.24)
    l.seam(polyseg([c.cage.mix("s2", 0.45, "p0", 0.55), c.cage.mix("s2", 0.52, "p0", 0.36, "n0", 0.12)], 0.025).sym(), 0.1)
    p.layer(c.grow(0.14) & front(0).poly(wedge), "accent", 0.045)
    # top
    v = {"a0": (0, -4.62, 27.2), "r1": (4.78 * w, -3.75, 25.6), "p0": (0, -7.08, 23.1), "v0": (0, -5.52, 25.9)}
    f = flat(v["v0"], v["p0"], v["r1"])
    v |= {n: (x * w, f(x * w, z), z) for n, (x, z) in {"a2": (4.25, 27.12), "a3": (4.58, 26.82)}.items()}
    c = S(v, ["a0 a2 v0", "a2 a3 r1 p0 v0"], 0.6)
    l = plate(p, c, "coat", (0.22, 0.15), ("a2 v0",), sym=True, pad=B, inset=0.3)
    bolts(p, l, [(4.12 * w, -9, 26.72), (4.3 * w, -9, 25.72)], 0.22)
    l.seam(polyseg([c.cage.mix("p0", 0.42, "r1", 0.58), c.cage.mix("p0", 0.38, "r1", 0.52, "a2", 0.1)], 0.025).sym(), 0.1)
    l.press(front(0).rect((0, 26.72), 0.3, 0.05, 0.04), 0.12, paint="void")
    for q, z0, z1 in ((low, 0, 21.5), (mid, 0, 21.2), (l, 0, 25.9)):  # the plates' halves meet in a groove
        q.press(front(0).rect((0, (z0 + z1) / 2), 0.045, (z1 - z0) / 2), 0.11, 0.06, detail=False)
    l.paint(front(0).text("RLY", (3.15, 25.5), 0.42, flip=True), "print")
    return p


def ribs(side):
    """Two rows of dark blocks that run down round the lower ribs to the front, flared out over the waist."""
    p = Part("harness_ribs", (-9, -6.6, 16.8), (9, 7.4, 25), 0.04, {"spine4": 0.6, "spine3": 0.4})
    T = F.torso
    a = np.array([24, 38, 52, 66, 80, 94, 108, 122, 136, 150, 160])
    dip = np.interp(a, [24, 52, 94, 136, 160], [2.6, 1.5, 0, 0.7, 1.6])
    for t0, h, g in ((8.75, 1.75, (0.6, 0.82, 0.9)), (7.0, 1.95, (0.6, 0.78, 0.85))):
        h = h * np.interp(a, [24, 52], [0.5, 1])  # the front end runs out in a point under the chest
        q = np.array([t0 + dip, t0 + dip + h * 0.6, t0 + dip + h])
        f = rows(T, q.tolist(), a, np.array(g), 0.55, 0.9)
        l = plate(p, f.sym(), "coat3", None, pad=None)
        k = f.cage
        p.layer(rows(T, (q + [[0.25], [0], [-0.22]]).tolist(), a, np.array(g) - 0.2, 0.95, 0.9).sym(), "rubber", 0.05)
        l.press(k.rim(0.08).sym(), 0.09, 0.16, detail=False)
        for j in (3, 5, 7):
            l.press(polyseg([k.at[f"{i},{j}"] for i in range(3)], 0.055).sym(), 0.2, 0.05, paint="void")
        for j in (4, 6):
            for s in (1, -1):
                o = np.array(k.at[f"1,{j}"]) * (s, 1, 1)
                u = np.array(T.ray(a[j])) * (s, 1, 1)
                recess(l, l.on(o + u * 3, -u), 0.05, 0.3, 0.13, turn=90)
    for where in STRUTS:  # lugs that hold the struts
        for s in (1, -1):
            g = bar(where, s)[0]
            bracket(p, g, g.point(0, 1.3, 0), "coat3")
    return p


# upper and lower pivot of the bars at the waist; they stand off the body, so that one sees through behind the bars
STRUTS = {k: tuple(worn(F.torso.on(30 - z, a, g)) if z < 17 else F.torso.on(30 - z, a, g) for z, a, g in q) for k, q in {"front": ((18.85, 60, 1.32), (15.55, 43, 1.3)), "back": ((18.75, 131, 1.35), (15.55, 140, 1.3))}.items()}


def bar(where, s=1):
    """Frames at a strut's upper pivot, its middle and its lower pivot: w points away from the body, u up along the bar."""
    a, b = (q * (s, 1, 1) for q in STRUTS[where])
    d = (a - b) / np.linalg.norm(a - b)
    m = (a + b) / 2
    out = np.array((m[0], m[1] - 0.2, 0.0))
    out = out - d * (out @ d)
    return [Frame(q, out, d) for q in (a, m, b)]


def bracket(p, g, to, mat):
    """A lug behind a strut's end: round about the pivot, with a foot bolted to the plate next to it at the point to."""
    x, y, _ = g.local(*map(float, to))
    n = np.hypot(x, y)
    e, k = np.array((x, y)) / n, np.array((-y, x)) / n
    turn = [e * -0.56 * np.sin(q) + k * 0.56 * np.cos(q) for q in np.radians(np.arange(0, 181, 30))]
    l = p.layer(slab(g, [tuple(q) for q in (*turn, e * (n - 0.5) - k * 0.66, e * (n + 0.42) - k * 0.66, e * (n + 0.42) + k * 0.66, e * (n - 0.5) + k * 0.66)], -0.86, -0.36), mat, 0.05)
    for s in (1, -1):
        p.bolt(l, g.point(*(e * n + k * 0.32 * s), 0.0), 0.16, along=-g.w)
    return l


def struts(side):
    """Four flat bars from the ribs to the belt, with air behind them."""
    p = Part("straps_struts", (-7.4, -6.6, 13.6), (7.4, 7.4, 20.4), 0.035, ["run", (0, 0, 17), (0, 0, 1), -1.3, 1.7, {"spine1": 1}, {"spine4": 0.6, "spine3": 0.4}])  # all of the bar gives a little: in a crouch it is pressed to half its length
    for where in STRUTS:
        for s in (1, -1):
            a, g, b = bar(where, s)
            n = np.linalg.norm(a.o - b.o) / 2
            l = p.layer(slab(g, [(-0.4, n), (0.4, n), (0.36, -n), (-0.36, -n)], -0.26, 0.16), "coat2", 0.045)
            l.press(plane(g, 1).rect((0, 0), 0.2, n - 1.05, 0.06), 0.1, 0.06, detail=False)
            for q, r in ((a, 0.66), (b, 0.62)):
                rings(p, q, r, 0.32, deep=0.34)
                p.layer(drum(q, 0.34, -0.6, 0.0), "steel", 0.02)
    return p


def back(side):
    """Stepped shell behind: a block at the nape, two shoulder-blade plates, the wide plate with its gold wedge, a dark tail."""
    p = Part("back", (-7.2, 0.6, 18.4), (7.2, 7.8, 31), 0.04, {"spine4": 1})
    A = (0, -1, 0)
    # dark panels under the arms
    q = F.back({"a": (4.3, 25.0, 1.0), "b": (5.5, 24.6, 1.15), "c": (6.5, 23.0, 1.15), "d": (6.6, 20.9, 0.95), "e": (4.6, 20.2, 0.8), "f": (5.3, 22.8, 1.15)})
    c = S(q, ["a b c f", "f c d e", "a f e"], 0.8, inside=(0, 0, 23))
    l = plate(p, c, "coat3", (0.15, 0.1), ("f c",), sym=True, pad=B, inset=0.2)
    pins(l, [(5.3, 12, 23.7)], A, turn=20)
    # tail
    c = S({"a0": (0, 5.6, 22.2), "a1": (1.2, 5.6, 22.2), "a2": (2.3, 5.3, 20.9), "a3": (1.35, 5.15, 18.9), "a4": (0, 5.2, 18.9), "m0": (0, 5.75, 20.6), "m1": (0.95, 5.72, 20.6)}, ["a0 a1 m1 m0", "a1 a2 a3 m1", "m0 m1 a3 a4"], 0.45)
    l = plate(p, c, "coat3", (0.16, 0.11), ("m1 a3",), sym=True, pad=B)
    l.press(rear(2).poly([(-0.7, 19.75), (0.7, 19.75), (0.95, 19.25), (-0.95, 19.25)]).ring(0.03), 0.09)
    # wide plate
    w = 1.09
    c = S({"v0": (0, 5.72, 24.72), "v1": (0.62, 5.72, 24.72), "m1": (2.0, 5.5, 26.7), "m2": (3.5 * w, 5.75, 25.3), "m3": (4.6 * w, 5.85, 22.5), "m4": (2.55 * w, 5.85, 20.55), "m5": (1.12, 6.15, 21.72), "m0": (0, 6.2, 21.72),
           "n0": (0, 6.5, 22.75), "n1": (0.95, 6.48, 22.75), "k": (2.75, 6.6, 23.7)},
          ["v0 v1 n1 n0", "n0 n1 m5 m0", "v1 m1 m2 k", "m2 m3 k", "m3 m4 k", "m4 m5 n1 k", "n1 v1 k"], 0.55)
    l = plate(p, c, "coat", (0.2, 0.14), ("v1 n1 m5",), sym=True, pad=B, inset=0.3)
    l.press(rear(2).poly([(-0.52, 22.42), (0.52, 22.42), (0.82, 21.5), (-0.82, 21.5)]).ring(0.03), 0.1)
    bolts(p, l, [(3.3 * w, 14, 24.35), (4.12 * w, 14, 22.55), (2.45 * w, 14, 21.15)], 0.22, along=A)
    # gold wedge in the notch
    c = S({"a0": (0, 5.45, 26.6), "a1": (1.12, 5.4, 26.6), "b1": (0.5, 5.95, 25.05), "b0": (0, 6.0, 25.05)}, ["a0 a1 b1 b0"], 0.5, inside=(0, 3, 26))
    l = plate(p, c, "accent", (0.14, 0.1), sym=True, pad=B, inset=0.0)
    pins(l, [(0, 12, 25.42)], A, w=0.09)
    # collar under the nape
    c = S({"a0": (0, 4.7, 28.0), "a1": (1.7, 4.45, 28.0), "b1": (1.55, 5.35, 26.55), "b0": (0, 5.6, 26.55)}, ["a0 a1 b1 b0"], 0.45, inside=(0, 2, 27))
    plate(p, c, "coat", (0.14, 0.1), sym=True, pad=B, inset=0.2)
    # shoulder blades
    v = {"A": (2.25, 4.35, 29.1), "B": (1.42, 5.55, 26.75), "C": (3.4, 6.3, 25.2), "D": (5.75, 4.7, 27.4), "E": (6.1, 1.75, 28.95), "F": (3.75, 1.55, 30.05), "G": (4.85, 1.55, 29.6)}
    c = S(v, ["F G A", "G E D A", "A D C B"], 0.5, inside=(0, 0, 24))
    l = plate(p, c, "coat", (0.18, 0.13), ("A D",), sym=True, pad=B, inset=0.28)
    bolts(p, l, [(1.95, 14, 26.8), (3.35, 14, 25.85), (5.0, 14, 27.15)], 0.2, along=A)
    l.seam(polyseg([c.cage.mix("A", 0.62, "D", 0.38), c.cage.mix("A", 0.35, "D", 0.35, "C", 0.3), c.cage.mix("D", 0.5, "C", 0.5)], 0.025).sym(), 0.09)
    # nape
    c = S({"t0": (0, 4.05, 30.3), "t1": (1.0, 3.95, 30.3), "t2": (1.62, 3.85, 29.35), "m0": (0, 4.95, 28.35), "m1": (1.05, 4.9, 28.35), "m2": (1.85, 4.35, 28.3), "b0": (0, 5.05, 27.65), "b1": (0.98, 5.0, 27.65), "b2": (1.42, 4.8, 27.65)},
          ["t0 t1 m1 m0", "t1 t2 m2 m1", "m0 m1 b1 b0", "m1 m2 b2 b1"], 0.5, inside=(0, 1, 28))
    l = plate(p, c, "mark", (0.15, 0.1), ("m2 m1 m0", "t1 m1"), sym=True, pad=B, inset=0.2)
    l.press(rear(2).line([(-0.42, 29.95), (-0.25, 29.7), (0.25, 29.7), (0.42, 29.95)], 0.045), 0.12, paint="void")
    for s in (1, -1):
        recess(l, l.on((0.72 * s, 12, 29.75), A), 0.07, 0.07, 0.13)
    return p


def abdomen(which):
    """Dark blocks down the belly and the small of the back, the hard part of the bare waist."""
    def make(side):
        a, b, w, e, spine = [(19.1, 16.85, 1.6, 1.38, {"spine3": 0.7, "spine4": 0.3}), (17.1, 14.95, 1.46, 1.2, {"spine3": 0.5, "spine2": 0.5}), (15.2, 13.0, 1.26, 1.0, {"spine2": 0.8, "spine3": 0.2})][which]
        p = Part(f"abdomen_{which}", (-3, -7, b - 0.7), (3, 6.6, a + 0.7), 0.03, spine)
        z = b + 0.6
        for k, y in ((1, -4.98), (-1, np.interp(z, (13.6, 16, 18), (4.6, 4.8, 5.1)))):
            c = S({"a0": (0, y + 0.3 * k, a), "a1": (w, y + 0.36 * k, a), "a2": (w + 0.36, y + 0.66 * k, a - 0.1), "b0": (0, y, z), "b1": (e + 0.06, y + 0.04 * k, z), "b2": (e + 0.4, y + 0.42 * k, z + 0.15),
                   "c0": (0, y + 0.18 * k, b), "c1": (e - 0.25, y + 0.2 * k, b), "c2": (e + 0.12, y + 0.46 * k, b + 0.45)}, ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 c1 c0", "b1 b2 c2 c1"], 0.38, grow=0.05)
            l = plate(p, c, "coat3", None, sym=True, pad=B, inset=0.08, bevel=0.035)
            l.press(c.cage.rim(0.07).sym(), 0.07, 0.12, detail=False)
            see = front(0) if k > 0 else rear(0)
            if k > 0:
                l.press(see.rect((0, (a + b) / 2), 0.045, 2, 0.0), 0.14, 0.06, carve=True)
            l.press(see.line([(-e * 0.66, b + 0.6), (-e * 0.44, b + 0.4), (e * 0.44, b + 0.4), (e * 0.66, b + 0.6)], 0.03), 0.08)
        return p
    return make


# ---- arms ----------------------------------------------------------------------------------------------------

def screw(p, l, q, r=0.22):
    """A bolt square to the plate at a corner mix."""
    g = l.on(q)
    return p.bolt(l, g.o + g.w, r, along=-g.w)


def clear(limb, points, gap=0.62):
    """Corners pushed out from the limb's axis until they stand clear of the body."""
    for n, q in points.items():
        o = limb.axis(max(0.0, float((q - limb.a) @ limb.w)))
        u = (q - o) / np.linalg.norm(q - o)
        while B.at(q)[0] < gap:
            q = q + u * 0.04
        points[n] = q
    return points


CAP = Frame((7.1, 1.05, 25.63), (np.cos(np.radians(42)), 0, np.sin(np.radians(42))))  # w out of the shoulder, v forward, u up


def pauldron(side):
    """A smooth round dome over the shoulder, a soft crease down either side of its middle, straight edges towards its lower tip."""
    p = Part("pauldron", (3.5, -5.5, 18.5), (15.5, 8.5, 32), 0.035, {"upperarm_L": 0.55, "mid_arm_L": 0.45})
    g = CAP

    def crown(v, u):
        """Height of the dome over its foot plane."""
        h = 2.95 * cp.sqrt(cp.maximum(1 - (v / 3.15) ** 2 - (u / cp.where(u > 0, 3.1, 4.1)) ** 2, 0.02))
        return h - 0.24 * cp.maximum(cp.abs(v + 0.1) - 0.98 - 0.14 * u, 0) - 0.3 * cp.maximum(u - 1.55 + 0.1 * v * v, 0)

    def under(d):
        return Field(lambda *q: (lambda v, u, w: (w - crown(v, u) + d) * 0.8)(*g.local(*q)))
    edge = np.vstack([curve([(2.12, -1.15), (2.42, 0.0), (2.2, 1.3), (1.35, 2.2), (0, 2.5), (-1.35, 2.2), (-2.2, 1.3), (-2.42, 0.0), (-2.12, -1.15)], 6), [(-0.8, -2.8), (0.45, -2.8)]])
    rim_ = plane(g).poly(edge, 0.06)
    floor = Field(lambda *q: -0.05 - g.local(*q)[2])
    p.layer(rim_.grow(-0.42) & under(0.43) & floor & ~B.near(p.lo, p.hi).grow(-0.3), "rubber", 0.05)
    l = p.layer(rim_ & under(0.0) & ~under(0.5) & floor, "mark", 0.045)
    l.press(~rim_.grow(-0.16), 0.13, 0.2, detail=False)
    l.press(Field(lambda *q: (lambda v, u, w: cp.maximum(cp.abs(cp.abs(v + 0.1) - 0.98 - 0.14 * u), u - 1.5) - 0.028)(*g.local(*q))), 0.09, carve=True)
    q = plane(g)
    for v in (1.72, -1.8):
        l.press(q.disc((v, 0.12), 0.36).ring(0.035), 0.09, paint="void")
        p.bolt(l, g.point(v, 0.12, 5), 0.27, along=-g.w)
    for v, u, a in ((1.55, -1.42, 40), (-1.7, -1.42, -40), (-0.18, -2.42, 0), (1.62, 1.52, -50), (-1.62, 1.52, 50)):
        recess(l, l.on(g.point(v, u, 5), -g.w), 0.06, 0.12, 0.14, turn=a)
    return p


def armband(side):
    """Dark shells along the outside of the arm that end in points over the elbow, with a painted tab between them."""
    p = Part("armband", (7, -4, 15.5), (18.5, 6.5, 27), 0.03, {"upperarm_L": 1})
    a = F.upper
    polar = lambda q, soft=0.5: {n: a.on(t, x, g, soft) for n, (x, t, g) in q.items()}
    for k, m in ((1, "coat3"), (-1, "coat3")):
        v = polar({n: (90 + k * x, t, g) for n, (x, t, g) in {"a": (9, 4.3, 0.42), "b": (58, 4.7, 0.42), "c": (66, 6.4, 0.42), "d": (52, 8.3, 0.4), "e": (30, 9.6, 0.42), "f": (13, 8.6, 0.5), "g": (11, 6.4, 0.55), "x": (36, 6.6, 0.66)}.items()})
        c = shield(a, 7, v, ["a b x g", "b c x", "c d e x", "e f g x"], 0.4)
        l = plate(p, c, m, (0.15, 0.1), ("b x e",), pad=B, inset=0.14, bevel=0.03)
        recess(l, l.on(c.cage.mix("e", 0.75, "x", 0.25)), 0.07, 0.07, 0.13)
        recess(l, l.on(c.cage.mix("a", 0.55, "b", 0.2, "x", 0.25)), 0.06, 0.12, 0.13)
    # tab
    v, f = twin({"a0": (0, 4.7, 2.75), "a": (0.62, 4.7, 2.7), "b": (0.72, 5.5, 2.66), "c": (0.62, 7.3, 2.45), "c0": (0, 7.3, 2.5), "m0": (0, 5.3, 3.12), "m": (0.4, 5.3, 3.08), "n0": (0, 6.85, 2.95), "n": (0.36, 6.85, 2.92)},
                ["a0 a m m0", "a b c n m", "m0 m n n0", "n0 n c c0"], lambda s, t, r: a.on(t, 90 + s * 22, (r - 2.5) * 0.9 + 0.55, 0.6))
    c = shield(a, 6, v, f, 0.5, 0.04)
    plate(p, c, "coat", (0.1, 0.07), bevel=0.025, inset=0.0, pad=B)
    # rod down to the elbow
    p.layer(capsule(a.on(7.4, 90, 0.2), a.on(10.2, 90, 0.3), 0.3), "metal", 0.03)
    k = p.layers[-1]
    for t in (8.0, 8.3, 8.6):
        k.press(a.ringline(t).grow(0.04), 0.07, 0.05)
    return p


def elbow(side):
    """The visible joint: a dark barrel about the axis it bends on, a turned cap on either end."""
    p = Part("elbow", (11.5, -2.8, 13), (20, 5.6, 21.8), 0.03, {"mid_elbow_L": 1})
    fr = F.fore.frame(0.1, 92, 0.1, 0.5)
    p.layer(drum(fr, 1.53, -1.9, 0.16), "rubber", 0.04)
    rings(p, fr, 1.25, 0.42, "metal", 1.2)
    # a strap that closes round the joint on a soft lining; its ends run into the socket of the disc
    band(p, F.fore, 0.05, 1.75, -0.2, 0.46, "rubber")
    band(p, F.fore, 0.05, 1.35, 0.2, 0.36, "coat3", ribs=3).cut(drum(fr, 1.45, -1.2, 3))
    return p


def bracer(side):
    """Gold guard in two pieces on the outside of the forearm, dark blocks on the inside."""
    p = Part("bracer", (11, -6, 6), (25, 6, 21), 0.035, {"forearm_L": 1})
    a = F.fore
    put = lambda q, m=90: a.put(m, q)
    # inside: an artificial muscle block, a wide sleeve, ribs
    x = np.arange(168, 373, 17)
    f = rows(a, [[1.9 + 0.35 * np.cos(np.radians(q - 270)) ** 2 for q in x], [3.55] * len(x)], x, 0.34, 0.42)
    l = plate(p, f, "nylon", (0.13, 0.1), ("0,3 1,3", "0,8 1,8"), pad=B, inset=0.1, bevel=0.05)
    f = rows(a, [[3.8] * len(x), [6.5 - 0.5 * np.cos(np.radians(q - 270)) ** 2 for q in x]], x, 0.42, 0.42)
    l = plate(p, f, "coat3", (0.15, 0.1), ("0,3 1,3", "0,8 1,8"), pad=B, inset=0.12, bevel=0.03)
    step(l, f, "0,4 0,7 1,7 1,4", -0.09, 0.05, 0.6, wall=0.06)
    for q in (195, 345):
        recess(l, l.on(a.on(4.4, q, 0.7), -a.ray(q)), 0.07, 0.07, 0.13)
    band(p, a, 7.3, 1.6, 0.05, 0.3, "rubber", ribs=4)
    band(p, a, 8.9, 1.2, 0.12, 0.36, "coat3", crown=0.03)
    k = p.layers[-1]
    for q in (200, 270, 340):
        recess(k, k.on(a.on(8.9, q, 0.7), -a.ray(q)), 0.05, 0.28, 0.13)
    # the dark insert under the slot
    v = put({"a": (-0.72, 2.6, 2.5), "b": (0.72, 2.6, 2.5), "c": (0.6, 7.8, 2.0), "d": (-0.6, 7.8, 2.0)})
    l = p.layer(shield(a, 5, v, ["a b c d"], 0.6, 0.02), "rubber", 0.04)
    for t in (3.7, 4.9, 6.1):
        l.press(a.ringline(t).grow(0.05), 0.12, 0.05)
    # lower piece: two rails round the slot that meet in a cuff
    q = {"f0": (-1.35, 2.35, 2.75), "f1": (-2.25, 2.9, 2.05), "f2": (-2.35, 4.0, 1.75), "f3": (-1.85, 4.9, 1.95), "f4": (-1.75, 6.6, 1.75), "f5": (-2.05, 7.4, 1.6), "f6": (-2.05, 9.3, 1.45), "i0": (-0.78, 3.05, 3.12), "i1": (-0.62, 7.35, 2.62),
         "x": (-1.3, 4.7, 2.75), "y": (-1.2, 7.1, 2.45), "e0": (-0.72, 9.75, 2.2), "e1": (-1.55, 9.75, 1.85), "g0": (-0.5, 8.1, 2.55)}
    v = {**put(q), **{n + "'": w for n, w in put({n: (-s * 0.95, t, r) for n, (s, t, r) in q.items()}).items()}}
    half_ = ["f0 i0 x", "f0 x f3 f2 f1", "i0 i1 y x", "x y f5 f4 f3", "i1 g0 y", "y g0 e0 e1 f6 f5"]
    f = half_ + [" ".join(n + "'" for n in reversed(s.split())) for s in half_] + ["i1 i1' g0' g0", "g0 g0' e0' e0"]
    c = shield(a, 6, v, f, 0.45)
    l = plate(p, c, "accent", (0.15, 0.11), ("x y", "x' y'", "f5 y", "f5' y'"), pad=B, inset=0.2, bevel=0.03, seam=0.022)
    step(l, c, "g0 g0' e0' e0", -0.08, 0.06, 0.5, wall=0.06)
    for n in ("", "'"):
        stud(p, l, a, c.cage.mix("f2" + n, 0.45, "x" + n, 0.3, "f1" + n, 0.25), 0.2)
        recess(l, l.on(c.cage.mix("f6" + n, 0.45, "e1" + n, 0.25, "y" + n, 0.3)), 0.07, 0.07, 0.13)
        recess(l, l.on(c.cage.mix("f3" + n, 0.62, "x" + n, 0.38)), 0.05, 0.11, 0.13)
    # upper piece: a pointed cap over the rails, its nose reaching into the slot
    q = {"p": (-0.42, 0.35, 2.95), "s1": (-1.3, 1.75, 2.75), "s2": (-1.75, 2.5, 2.5), "s3": (-0.95, 3.35, 3.0), "n": (-0.38, 4.0, 3.3), "u": (-0.62, 1.7, 3.4), "w": (-0.5, 3.0, 3.6)}
    v = {**put(q), **{n + "'": w for n, w in put({n: (-s, t, r) for n, (s, t, r) in q.items()}).items()}}
    half_ = ["p u s1", "s1 u w s3 s2", "s3 w n"]
    f = half_ + [" ".join(n + "'" for n in reversed(s.split())) for s in half_] + ["p p' u' u", "u u' w' w", "w w' n' n"]
    c = shield(a, 3, v, f, 0.5, 0.05)
    l = plate(p, c, "accent", (0.15, 0.11), ("u w", "u' w'"), pad=B, inset=0.2, bevel=0.03, seam=0.022)
    l.seam(polyseg([c.cage.mix("s1", 0.7, "s2", 0.3), c.cage.mix("u", 0.75, "w", 0.25), c.cage.mix("u'", 0.75, "w'", 0.25), c.cage.mix("s1'", 0.7, "s2'", 0.3)], 0.024), 0.1)
    recess(l, l.on(c.cage.mix("p", 0.4, "p'", 0.4, "u", 0.1, "u'", 0.1)), 0.1, 0.1, 0.14)
    for n in ("", "'"):
        recess(l, l.on(c.cage.mix("s2" + n, 0.55, "w" + n, 0.45)), 0.05, 0.11, 0.13, turn=30)
    return p


# ---- hips ----------------------------------------------------------------------------------------------------

def belt(side):
    """Silver blocks at the hips, joined to the pelvis plates by a flat bar in front and behind."""
    p = Part("belt", (-9, -7.4, 7.6), (9, 8, 16.8), 0.04, {"spine1": 1})
    T = copy(F.torso)
    T.on = lambda *q, **k: worn(F.torso.on(*q, **k))
    mid_ = rows(T, [[15.45] * 7, [16.75] * 7], [68, 76, 84, 92, 100, 108, 116], 0.1, 1.3, 0.8)
    l = plate(p, mid_.sym(), "coat3", None, pad=None)
    l.press(mid_.cage.rim(0.08).sym(), 0.08, 0.14, detail=False)
    for x in (80, 87, 97, 104):
        l.press(polyseg([T.on(15.4, x, 0.13), T.on(16.8, x, 0.13)], 0.07).sym(), 0.14, 0.06, paint="void")
    for k, q in ((1, {"a": (38, 16.35, 0.42), "b": (49, 15.05, 0.48), "c": (76, 14.95, 0.45), "d": (77, 17.15, 0.45), "e": (47, 17.35, 0.48), "x": (52, 15.6, 0.88), "y": (73, 15.5, 0.87), "z": (73, 16.75, 0.87), "w": (51, 16.85, 0.88), "v": (44, 16.4, 0.8)}),
                 (-1, {"a": (142, 16.35, 0.55), "b": (131, 15.05, 0.55), "c": (106, 14.95, 0.48), "d": (105, 17.15, 0.5), "e": (133, 17.35, 0.6), "x": (128, 15.6, 0.96), "y": (109, 15.5, 0.9), "z": (109, 16.75, 0.92), "w": (129, 16.85, 1.0), "v": (136, 16.4, 0.92)})):
        c = S({n: T.on(t, a, g, 0.8) for n, (a, t, g) in q.items()}, ["a b x v", "b c y x", "c d z y", "d e w z", "e a v w", "x y z w v"], 1.4, inside=(0, 0, 13.5))
        l = plate(p, c, "coat2", None, pad=B, inset=0.12, bevel=0.05)
        l.press(c.cage.rim(0.07).sym(), 0.07, 0.1, detail=False)
        for s in (1, -1):
            o = c.cage.mix("x", 0.42, "w", 0.42, "y", 0.08, "z", 0.08) * (s, 1, 1)
            g = l.on(o + np.array(T.ray(57 if k > 0 else 123)) * (3 * s, 3, 1), -np.array(T.ray(57 if k > 0 else 123)) * (s, 1, 1))
            q_ = plane(g, 0.8)
            l.press(q_.disc((0, 0), 0.44), 0.12, 0.05, paint="void", detail=False)
            p.layer(drum(Frame(g.o, g.w, g.u), 0.36, -0.4, -0.01), "steel", 0.025)
            p.layers[-1].press(q_.rect((0, 0), 0.2, 0.045, 0.02, turn=35), 0.1, paint="void")
            e = c.cage.mix("y", 0.36, "z", 0.42, "w", 0.22) * (s, 1, 1)
            recess(l, l.on(e + np.array(T.ray(70 if k > 0 else 112)) * (3 * s, 3, 1), -np.array(T.ray(70 if k > 0 else 112)) * (s, 1, 1)), 0.055, 0.2, 0.13)
        # flat bar down to the pelvis
        see = F.front if k > 0 else F.back
        e = 0.2 if k > 0 else 0.0
        v = {n: worn(q) for n, q in see({"a": (4.75, 14.35, 0.6), "b": (3.95, 12.65, 0.76), "c": (1.5, 11.95 + e, 0.78), "d": (1.35, 10.35 + e, 0.82)}, 1.2).items()}
        c = S(v, ["a b d c"], 0.7, inside=(0, 0, 12))
        l = plate(p, c, "coat3", (0.14, 0.1), sym=True, pad=B, inset=0.14)
        l.press(polyseg([c.cage.mix("a", 0.36, "b", 0.24, "c", 0.24, "d", 0.16), c.cage.mix("a", 0.18, "b", 0.12, "c", 0.42, "d", 0.28)], 0.045).sym(), 0.12, 0.05, paint="void")
    # a plate on each hip, hung from the block above it
    v = {n: T.on(30 - z, a, g, 0.8) for n, (a, z, g) in {"a": (54, 13.3, 0.98), "b": (96, 13.35, 0.98), "c": (110, 11.6, 0.95), "d": (99, 8.7, 1.25), "e": (68, 8.5, 1.3), "f": (48, 11.0, 1.02), "x": (61, 11.7, 1.4), "y": (95, 11.9, 1.4), "z": (81, 9.6, 1.55)}.items()}
    c = S(v, ["a b y x", "b c y", "c d z y", "d e z", "e f x z", "f a x", "x y z"], 0.45, inside=(0, 0, 11))
    l = plate(p, c, "coat", (0.16, 0.11), ("x y",), sym=True, pad=B, inset=0.2, bevel=0.03, seam=0.022)
    for s in (1, -1):
        for n in (("f", 0.6, "x", 0.4), ("c", 0.55, "y", 0.45)):
            screw(p, l, c.cage.mix(*n) * (s, 1, 1), 0.2)
        recess(l, l.on(c.cage.mix("d", 0.3, "e", 0.3, "z", 0.4) * (s, 1, 1)), 0.16, 0.055, 0.13)
    for where in STRUTS:  # lugs that hold the struts
        for s in (1, -1):
            bracket(p, bar(where, s)[2], T.on(15.75, 46 if where == "front" else 137, 0.9) * (s, 1, 1), "metal")
    return p


def pelvis(side):
    """Small navy plate in front, its lower half a plain keel; a long plate with a raised field behind."""
    p = Part("pelvis", (-3, -6.4, 3), (3, 8, 13.4), 0.035, {"spine1": 1})
    # lip
    c = S({"a0": (0, -5.0, 12.95), "a": (1.35, -4.9, 12.95), "b": (1.5, -5.35, 12.35), "b0": (0, -5.45, 12.35)}, ["a0 a b b0"], 0.6, inside=(0, 0, 12))
    plate(p, c, "coat3", None, sym=True, bevel=0.05, pad=B, inset=0.05)
    c = S({"a0": (0, -5.55, 12.35), "a": (1.3, -5.45, 12.35), "b": (2.5, -4.85, 12.3), "c": (2.2, -4.65, 10.1), "d": (1.05, -5.35, 10.7), "d0": (0, -5.45, 10.7), "e": (1.3, -4.6, 8.9), "f": (1.05, -5.1, 9.7)}, ["a0 a d d0", "a b c d", "d c e f"], 0.5, inside=(0, 0, 11))
    l = plate(p, c, "coat", (0.14, 0.1), ("a d",), sym=True, pad=B, inset=0.18, bevel=0.03, seam=0.022)
    pins(l, [(0.76, -12, 11.05), (1.95, -12, 11.5)], (0, 1, 0))
    c = S({"a0": (0, -5.6, 10.65), "a": (1.02, -5.5, 10.65), "b": (1.45, -4.85, 9.1), "c": (0.95, -4.8, 6.9), "c0": (0, -4.95, 6.6), "m": (0.85, -5.4, 8.4), "m0": (0, -5.5, 8.4)}, ["a0 a m m0", "a b m", "b c m", "m0 m c c0"], 0.5, inside=(0, 0, 9))
    l = plate(p, c, "coat", (0.13, 0.09), ("m m0",), sym=True, pad=B, inset=0.18, bevel=0.03, seam=0.022)
    pins(l, [(0.55, -12, 7.5)], (0, 1, 0))
    # behind
    c = S({"a0": (0, 5.45, 12.75), "a": (1.15, 5.4, 12.7), "b": (2.3, 5.55, 11.5), "c": (1.85, 6.15, 8.7), "d": (0.7, 5.75, 4.9), "d0": (0, 5.75, 4.8), "i0": (0, 6.05, 12.0), "i": (0.95, 6.0, 12.0), "j": (0.95, 6.55, 9.9), "j0": (0, 6.6, 9.9), "k": (1.15, 6.6, 8.8), "k0": (0, 6.65, 8.8), "m": (0.8, 6.2, 6.4), "m0": (0, 6.25, 6.4)},
          ["a0 a i i0", "a b i", "b c k j i", "i0 i j j0", "j0 j k k0", "k c m", "c d m", "k0 k m m0", "m0 m d d0"], 0.55, inside=(0, 0, 9))
    l = plate(p, c, "coat", (0.16, 0.11), ("k k0", "k c", "m m0"), sym=True, pad=B, inset=0.22, bevel=0.03, seam=0.022)
    step(l, c, "i0 i j j0", -0.08, 0.0, 0.7, sym=True, wall=0.06)
    l.press(rear(2).rect((0, 11.55), 0.42, 0.045, 0.04), 0.12, paint="void")
    pins(l, [(0.7, 14, 11.62), (0.7, 14, 10.15)], (0, -1, 0))
    return p


def hanger(side):
    """Dark plate over the hip joint, between belt and thigh."""
    p = Part("hanger", (3.5, -5.5, 3), (11.5, 6.5, 12), 0.04, {"mid_hip_L": 1})
    t = F.thigh
    v = {n: t.on(y, x, g, 0.8) for n, (x, y, g) in {"a": (66, 1.2, 0.92), "b": (92, 0.7, 0.92), "c": (126, 0.9, 0.95), "d": (130, 3.4, 0.85), "e": (92, 4.6, 0.65), "f": (62, 4.0, 0.88), "x": (78, 2.4, 1.16), "y": (108, 2.2, 1.2)}.items()}
    c = shield(t, 3, v, ["a b y x", "b c y", "c d y", "d e f x y", "f a x"], 0.8)
    l = plate(p, c, "coat3", (0.15, 0.1), ("x y",), pad=B, inset=0.16)
    for n in ("a", "c"):
        recess(l, l.on(c.cage.mix(n, 0.7, "x", 0.15, "y", 0.15)), 0.07, 0.07, 0.13)
    return p


# ---- legs ----------------------------------------------------------------------------------------------------

def thigh(side):
    """Long faceted shell on the outside of the leg, a blade inside in front, a blade behind; over the knee they part."""
    p = Part("thigh", (0.5, -7, -8.5), (11.5, 7.5, 11.5), 0.045, {"upperleg_L": 1})
    t = F.thigh
    polar = lambda q, soft=0.6: {n: t.on(y, x, g, soft) for n, (x, y, g) in q.items()}
    # blade inside in front
    v = polar({"a": (-12, 7.0, 0.55), "b": (-42, 9.7, 0.6), "c": (-66, 12.5, 0.52), "d": (-70, 14.6, 0.48), "e": (-56, 15.5, 0.58), "f": (-24, 13.6, 0.7), "g": (-8, 10.8, 0.6), "x": (-42, 12.8, 0.96)})
    c = shield(t, 11, v, ["a b x", "b c x", "c d e x", "e f x", "f g a x"], 0.45)
    l = plate(p, c, "coat", (0.18, 0.12), ("a x e",), pad=B, inset=0.2)
    screw(p, l, c.cage.mix("b", 0.6, "x", 0.25, "c", 0.15), 0.18)
    recess(l, l.on(c.cage.mix("e", 0.6, "d", 0.2, "x", 0.2)), 0.07, 0.07, 0.13)
    # blade behind
    v = polar({"a": (124, 7.6, 0.55), "b": (164, 9.4, 0.6), "c": (164, 11.6, 0.6), "d": (148, 14.4, 0.5), "e": (124, 14.9, 0.5), "f": (112, 11.6, 0.5), "x": (134, 11.4, 0.95)})
    c = shield(t, 11, v, ["a b x", "b c x", "c d x", "d e f x", "f a x"], 0.45)
    l = plate(p, c, "coat", (0.18, 0.12), ("a x d",), pad=B, inset=0.2)
    screw(p, l, c.cage.mix("d", 0.5, "e", 0.2, "x", 0.3), 0.18)
    # main shell
    v = polar({"a": (52, 3.9, 0.95), "n": (23, 4.95, 1.12), "a2": (78, 3.7, 0.72), "b": (-8, 6.2, 1.0), "c": (-20, 8.4, 1.05), "d": (-22, 11.0, 0.98), "e": (3, 11.2, 1.0), "f": (32, 14.0, 0.75), "g": (52, 15.3, 0.62), "h": (82, 14.5, 0.55), "i": (104, 13.6, 0.6), "j": (136, 10.6, 0.9),
               "k": (141, 7.6, 0.98), "l": (108, 4.4, 0.8), "x": (36, 7.4, 1.32), "y": (33, 10.6, 1.3), "z": (90, 7.4, 1.0), "w": (88, 11.4, 1.02)})
    c = shield(t, 9, v, ["a n b x", "b c d y x", "d e y", "e f y", "f g w y", "g h w", "x y w z", "a x z a2", "a2 z l", "l z k", "z w j k", "w h i j"], 0.55)
    l = plate(p, c, "coat", (0.22, 0.15), ("y e", "x y"), pad=B, inset=0.3, reach=3.5, bevel=0.04)
    l.seam(polyseg([c.cage.mix("d", 0.12, "e", 0.88), c.cage.mix("f", 0.72, "y", 0.28), c.cage.mix("g", 0.66, "w", 0.34), c.cage.mix("h", 0.62, "w", 0.38), c.cage.mix("i", 0.62, "w", 0.38), c.cage.mix("j", 0.86, "w", 0.14)], 0.026), 0.1)
    l.seam(polyseg([c.cage.mix("z", 0.55, "w", 0.45), c.cage.mix("j", 0.6, "k", 0.4)], 0.024), 0.09)
    # long recess behind the front edge
    g = l.on(t.axis(6.4) + t.ray(62) * 8, -t.ray(62), -t.w)
    q = plane(g, 1.4)
    hole = [(-0.42, 1.55), (0.42, 1.55), (0.42, -0.95), (0.1, -1.4), (-0.42, -1.4)]
    l.press(q.poly(hole).grow(0.16), 0.06, 0.05)
    l.press(q.poly(hole), 0.22, 0.05, paint="rubber")
    for y in (0.95, 0.35, -0.25, -0.85):
        l.press(q.rect((0, y), 0.27, 0.15, 0.05), -0.12, 0.05, paint="metal")
    for n in (("b", 0.66, "x", 0.24, "c", 0.1), ("a", 0.62, "x", 0.2, "b", 0.18), ("i", 0.7, "w", 0.2, "j", 0.1)):
        screw(p, l, c.cage.mix(*n), 0.23)
    for n in (("g", 0.66, "w", 0.2, "f", 0.14), ("k", 0.7, "z", 0.3)):
        recess(l, l.on(c.cage.mix(*n)), 0.08, 0.08, 0.14)
    q = plane(l.on(t.axis(9.15) + t.ray(62) * 8, -t.ray(62), -t.w), 0.8)
    for n, y in (("T", 0.42), ("8", -0.42)):  # one above the other: the other leg wears it mirrored
        l.paint(q.text(n, (0, y), 0.6), "print")
    return p


KNEE = F.at("lowerleg_L")
HINGE = (-0.25, 0.3, 0)  # the discs' line from the knee joint


def bend(points):
    """Corners round the knee's axis: {name: (sideways, degrees above straight ahead, distance)}."""
    c = KNEE + HINGE
    return {n: c + (x, -r * np.cos(np.radians(a)), r * np.sin(np.radians(a))) for n, (x, a, r) in points.items()}


def poleyn(side):
    """The joint itself: a dark ribbed barrel across the leg with a block over it behind."""
    p = Part("poleyn", (1.2, -5.5, -13), (10.4, 5.2, -3), 0.045, {"mid_knee_L": 1})
    c = KNEE + HINGE
    out = lambda x, y, z: cp.sqrt((y - c[1]) ** 2 + (z - c[2]) ** 2)
    turn = lambda x, y, z: cp.degrees(cp.arctan2(z - c[2], c[1] - y))  # 0 ahead, 90 above

    def size(x, a):
        a = cp.abs(a)
        k = cp.clip((a - 40) / 50, 0, 1)
        far = cp.clip((a - 96) / 44, 0, 1)
        return 2.95 - 0.55 * k * k * (3 - 2 * k) - 0.7 * far * far * (3 - 2 * far) - 0.2 * x * x
    lo, hi = c - (2.9, 3.9, 3.9), c + (2.9, 3.4, 3.9)
    wide = lambda w: Field(lambda x, y, z: cp.abs(x - c[0]) - w)
    # solid all round: a shell would let the eye in under the cap as soon as the leg bends
    l = p.layer(Field(lambda x, y, z: out(x, y, z) - size(x - c[0], turn(x, y, z)), lo, hi) & wide(2.2), "rubber", 0.12)
    for a in range(-99, 101, 11):
        l.press(Field(lambda *q, a=a: cp.abs(turn(*q) - a) / 20 - 0.05) & wide(1.9), 0.16, 0.12)
    p.layer(drum(Frame(c, (1, 0, 0), (0, 0, 1)), 1.25, -2.62, 2.62), "metal", 0.05)
    for x in (-2.35, 2.35):
        p.layers[-1].press(Field(lambda u, v, w, x=x: cp.abs(u - c[0] - x) - 0.06), 0.09, 0.06)
    f = rows(F.shin, [-1.0, 0.0, 0.9], [156, 168, 180, 192, 204], np.array([0.62, 0.8, 0.62]), 0.45, 0.8)
    l = plate(p, f, "metal", (0.16, 0.11), pad=B, inset=0.1, padding="rubber")
    recess(l, l.on(F.shin.on(0.05, 180, 1.0), -F.shin.ray(180)), 0.4, 0.06, 0.13)
    return p


def lame(upper):
    """Dark plates above and under the knee block; one rides on the thigh, the other on the shin with a painted wing each side."""
    def make(side):
        p = Part("lame_upper" if upper else "lame_lower", (1, -6, -14.5), (11, 4, -2.4), 0.035, {"upperleg_L" if upper else "lowerleg_L": 1})
        place = lambda *q: bend({"q": q})["q"]
        if upper:
            v, f = twin({"a0": (0, 56, 5.5), "a": (0.95, 56, 5.42), "b": (1.75, 55, 5.0), "c": (2.0, 34, 3.45), "d": (1.12, 27, 3.72), "d0": (0, 27, 3.82), "m": (1.2, 44, 4.35), "m0": (0, 44, 4.45)}, ["a0 a m m0", "m0 m d d0", "a b c d m"], place)
            v = clear(F.thigh, v, 0.4)
            c = shield(F.thigh, 16, v, f, 0.36)
            under = shield(F.thigh, 16, {n: q - (q - F.thigh.axis(16)) * 0.07 for n, q in v.items()}, f, 1.5, -0.1)
            p.layer(under, "rubber", 0.05)
            l = plate(p, c, "coat3", (0.16, 0.1), ("m m0 m'",), pad=B, inset=0.13, reach=2.5)
            for n in ("", "'"):
                recess(l, l.on(c.cage.mix("d" + n, 0.62, "m0", 0.38)), 0.06, 0.06, 0.12)
            return p
        s = F.shin
        for k in (1, -1):  # wings
            v = {n: s.on(t, k * x, g, 0.7) for n, (x, t, g) in {"a": (30, 0.9, 1.05), "b": (72, 1.0, 0.75), "c": (88, 2.3, 0.62), "d": (56, 4.6, 0.6), "e": (26, 4.7, 0.65), "x": (46, 2.5, 1.12)}.items()}
            c = shield(s, 2.5, v, ["a b x", "b c x", "c d x", "d e x", "e a x"], 0.4)
            l = plate(p, c, "coat", (0.16, 0.11), (), pad=B, inset=0.16)
            for n in (("b", 0.66, "x", 0.34), ("c", 0.72, "x", 0.28)):
                recess(l, l.on(c.cage.mix(*n)), 0.07, 0.07, 0.13)
        v, f = twin({"a0": (0, 1.2, 1.62), "a": (17, 1.2, 1.55), "b": (32, 1.3, 1.1), "c": (30, 5.0, 0.8), "d": (15, 5.0, 1.12), "d0": (0, 5.0, 1.18)}, ["a0 a d d0", "a b c d"], lambda x, t, g: s.on(t, x, g, 0.7))
        c = shield(s, 3, v, f, 0.42)
        l = plate(p, c, "metal", (0.15, 0.1), ("a d", "a' d'"), pad=B, inset=0.14)
        return p
    return make


def knee(side):
    """Grey block in front of the joint and a big disc on either side; all of it turns half as far as the shin."""
    p = Part("knee", (1, -8, -14.5), (12, 6, -2.5), 0.035, {"mid_knee_L": 1})
    s = F.shin
    v, f = twin({"a0": (0, 35, 4.35), "a": (0.78, 35, 4.28), "b": (1.42, 20, 3.55), "c": (1.62, 2, 3.2), "d": (1.3, -24, 3.05), "e": (0.7, -33, 3.55), "e0": (0, -33, 3.6), "m0": (0, -8, 4.12), "m": (0.95, -8, 4.02), "n0": (0, 22, 4.3), "n": (0.88, 22, 4.2)},
                ["a0 a n n0", "n0 n m m0", "m0 m e e0", "a b n", "b c m n", "c d e m"], lambda *q: bend({"q": q})["q"])
    c = shield(s, 0, v, f, 0.5)
    l = plate(p, c, "metal", (0.17, 0.12), ("m m0 m'", "n m", "n' m'"), pad=B, inset=0.22, reach=3.5, bevel=0.035, seam=0.022)
    recess(l, l.on(c.cage.mix("a0", 0.55, "n0", 0.45)), 0.1, 0.13, 0.15)
    recess(l, l.on(c.cage.mix("m0", 0.72, "n0", 0.28)), 0.045, 0.1, 0.12)
    for n in ("", "'"):
        recess(l, l.on(c.cage.mix("m" + n, 0.7, "e0", 0.3)), 0.055, 0.055, 0.12)
        recess(l, l.on(c.cage.mix("b" + n, 0.6, "m" + n, 0.4)), 0.055, 0.09, 0.12)
    for k in (1, -1):
        g = Frame(KNEE + HINGE + (k * 2.55, 0.1, 0), (k, 0, 0), (0, 0, 1))
        p.layer(drum(g, 1.62, -0.7, 0.12, taper=0.06), "rubber", 0.05)
        a = p.layer(drum(g, 1.5, -0.4, 0.46, taper=0.16), "metal", 0.04)
        q = plane(g, 1.5)
        a.press(q.disc((0, 0), 1.18).ring(0.035), 0.09, paint="void")
        a.press(q.disc((0, 0), 0.8), 0.1, 0.06, detail=False)
        a.press(q.disc((0, 0), 0.62), -0.08, 0.05)
        a.press(q.disc((0, 0), 0.13), 0.12, paint="void")
        for w in range(0, 360, 45):
            u = np.radians(w)
            e = np.array((np.cos(u), np.sin(u)))
            a.press(q.line([tuple(e * 0.86), tuple(e * 1.08)], 0.045), 0.12, paint="void")
    return p


front_ = lambda x, t, g: F.shin.on(t, x, g, 0.7)
rear_ = lambda x, t, g: F.shin.on(t, 180 + x, g, 0.7)


def greave(side):
    """Tall shin guard: a flat strip in the middle under a notched top, a broad cheek each side."""
    p = Part("greave", (2.5, -5, -22.6), (12.4, 8, -9), 0.04, {"lowerleg_L": 1})
    s = F.shin
    v, f = twin({"n0": (0, 5.0, 1.45), "n": (15, 5.0, 1.38), "u": (58, 2.75, 0.9), "s": (84, 3.2, 0.75), "r": (90, 6.4, 0.75), "v": (76, 8.2, 0.75), "w": (62, 11.4, 0.72), "b": (17, 11.4, 1.0), "b0": (0, 11.4, 1.05), "x": (48, 6.0, 1.3)},
                ["n0 n b b0", "n u x", "u s r x", "r v x", "n x v w b"], front_)
    c = shield(s, 7, v, f, 0.55)
    l = plate(p, c, "coat", (0.22, 0.15), ("n b", "n' b'"), pad=B, inset=0.28, bevel=0.04)
    for n in ("", "'"):
        l.seam(polyseg([c.cage.mix("u" + n, 0.86, "n" + n, 0.14), c.cage.mix("u" + n, 0.42, "x" + n, 0.38, "s" + n, 0.2), c.cage.mix("s" + n, 0.62, "r" + n, 0.38)], 0.024), 0.09)
        l.seam(polyseg([c.cage.mix("v" + n, 0.9, "x" + n, 0.1), c.cage.mix("v" + n, 0.55, "b" + n, 0.25, "x" + n, 0.2), c.cage.mix("w" + n, 0.6, "b" + n, 0.4)], 0.024), 0.09)
        screw(p, l, c.cage.mix("r" + n, 0.66, "x" + n, 0.34), 0.2)
        for q in (("s", 0.6, "x", 0.4), ("w", 0.62, "b", 0.3, "x", 0.08)):
            recess(l, l.on(c.cage.mix(*[q_ + n if isinstance(q_, str) else q_ for q_ in q])), 0.075, 0.075, 0.14)
    g = l.on(s.axis(10.4) + s.ray(0) * 6, -s.ray(0), -s.w)
    q = plane(g, 0.8)
    l.press(q.rect((0, 0), 0.34, 0.38, 0.2), 0.11, 0.05, paint="void", detail=False)
    p.layer(drum(g, 0.25, -0.4, 0.0), "steel", 0.025)
    # inserts in the gap to the calf, long studs with a groove
    for a in (96, 264):
        g = s.frame(5.4, a, 0.62, 0.7)
        k = p.layer(slab(g, [(-0.34, 0.8), (-0.12, 1.15), (0.12, 1.15), (0.34, 0.8), (0.34, -0.8), (0.12, -1.15), (-0.12, -1.15), (-0.34, -0.8)], -0.6, 0.12), "metal", 0.04)
        k.press(plane(g, 1).line([(0, 0.6), (0, -0.6)], 0.09), 0.13, 0.05)
    return p


def calf(side):
    """Calf shell with a flat hexagon on top, over a narrow strip that runs down the tendon."""
    p = Part("calf", (2.5, -1, -21.5), (12.4, 9.4, -8.4), 0.04, {"lowerleg_L": 1})
    s = F.shin
    v, f = twin({"a0": (0, 8.0, 0.72), "a": (24, 8.0, 0.66), "b": (26, 12.2, 0.62), "b0": (0, 12.5, 0.68)}, ["a0 a b b0"], rear_)
    c = shield(s, 10, v, f, 0.4)
    l = plate(p, c, "coat", (0.13, 0.09), pad=B, inset=0.12)
    recess(l, l.on(rear_(0, 11.7, 1)), 0.07, 0.07, 0.13)
    v, f = twin({"p0": (0, 3.35, 0.95), "p": (30, 3.1, 0.92), "q": (62, 2.4, 0.8), "r": (81, 3.4, 0.75), "r2": (84, 6.3, 0.75), "r3": (64, 7.9, 0.8), "d": (19, 9.7, 0.95), "d0": (0, 9.7, 1.0), "m0": (0, 3.95, 1.32), "m": (29, 3.95, 1.24), "h": (40, 4.8, 1.18), "n": (25, 5.9, 1.36), "n0": (0, 5.9, 1.45)},
                ["p0 p m m0", "p q h m", "m0 m h n n0", "q r r2 h", "h r2 r3 n", "n r3 d", "n0 n d d0"], rear_)
    c = shield(s, 5, v, f, 0.52)
    l = plate(p, c, "mark", (0.2, 0.14), ("n d", "n' d'"), pad=B, inset=0.25, bevel=0.04)
    for n in ("", "'"):
        l.seam(polyseg([c.cage.at["m" + n], c.cage.at["h" + n], c.cage.at["n" + n], c.cage.at["n0"]], 0.024), 0.09)
        l.seam(polyseg([c.cage.at["m" + n], c.cage.at["m0"]], 0.024), 0.09)
        screw(p, l, c.cage.mix("r2" + n, 0.7, "h" + n, 0.18, "r3" + n, 0.12), 0.2)
        recess(l, l.on(c.cage.mix("n" + n, 0.86, "n0", 0.14)), 0.07, 0.07, 0.14)
        recess(l, l.on(c.cage.mix("q" + n, 0.6, "r" + n, 0.2, "h" + n, 0.2)), 0.07, 0.12, 0.14)
        l.press(polyseg([c.cage.mix("r" + n, 0.5, "q" + n, 0.3, "h" + n, 0.2), c.cage.mix("r" + n, 0.4, "q" + n, 0.02, "h" + n, 0.38, "r2" + n, 0.2)], 0.05), 0.14, paint="void")
    return p


def ankle(side):
    """Bell over the instep with a wing to either disc, a collar behind."""
    p = Part("ankle", (4, -4, -26), (13.8, 8, -17.6), 0.04, {"lowerleg_L": 1})
    s = F.shin
    band(p, s, 12.3, 0.95, 0.12, 0.36, "coat3", ribs=2)  # cuff that holds the sleeve's upper end
    v, f = twin({"a0": (0, 13.55, 1.05), "a": (26, 13.55, 1.05), "b": (47, 13.25, 0.95), "c": (42, 14.6, 0.95), "d": (26, 14.75, 1.05), "d0": (0, 14.75, 1.05)}, ["a0 a d d0", "a b c d"], lambda x, t, g: s.on(t, 180 + x, g, 0.8))
    c = shield(s, 14.1, v, f, 0.45)
    l = plate(p, c, "coat", (0.13, 0.09), ("a d", "a' d'"), pad=B, inset=0.14)
    recess(l, l.on(s.axis(14.0) + s.ray(180) * 6, -s.ray(180)), 0.07, 0.07, 0.13)
    v, f = twin({"t0": (0, 11.55, 1.02), "t": (17, 11.55, 0.98), "u": (52, 11.0, 0.62), "s1": (76, 11.9, 0.6), "s2": (64, 13.1, 0.8), "s3": (56, 14.8, 0.95), "b": (42, 15.1, 1.1), "a": (24, 13.9, 1.55), "a0": (0, 13.9, 1.6), "x": (46, 12.9, 0.98)},
                ["t0 t a a0", "t u x a", "u s1 s2 x", "x s2 s3 b", "a x b"], front_)
    c = shield(s, 13.5, v, f, 0.48)
    l = plate(p, c, "coat", (0.16, 0.11), ("t a", "t' a'", "u x b", "u' x' b'"), pad=B, inset=0.2)
    recess(l, l.on(s.axis(12.1) + s.ray(0) * 6, -s.ray(0)), 0.08, 0.08, 0.14)
    for n in ("", "'"):
        for q in (("s1", 0.7, "x", 0.3), ("s2", 0.72, "x", 0.28), ("s3", 0.6, "b", 0.2, "x", 0.2)):
            recess(l, l.on(c.cage.mix(*[q_ + n if isinstance(q_, str) else q_ for q_ in q])), 0.07, 0.07, 0.13)
    for x in (98, 262):
        g = s.frame(14.35, x, 0.5, 0.8)
        p.layer(drum(g, 1.3, -1.0, 0.1, taper=0.05), "rubber", 0.04)
        l = p.layer(drum(g, 1.2, -0.9, 0.4, taper=0.12), "coat2", 0.035)
        q = plane(g, 1.2)
        l.press(q.disc((0, 0), 0.92).ring(0.035), 0.09, paint="void")
        l.press(q.disc((0, 0), 0.72), 0.08, 0.05, detail=False)
        l.press(q.disc((0, 0), 0.09), 0.12, paint="void")
        for e in (1, -1):
            l.press(q.line([(0.76 * e, 0), (1.0 * e, 0)], 0.04), 0.12, paint="void")
    return p


# ---- feet ----------------------------------------------------------------------------------------------------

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
SIDE = [(-2.2, 0.3), (-2.35, 1.2), (-2.3, 2.4), (-2.1, 3.6), (-1.95, 4.7), (-1.9, 6.0), (-1.9, 8.0), (3.1, 8.0), (3.1, 6.2), (3.3, 5.1), (3.95, 4.15), (4.8, 3.4), (5.8, 2.85), (6.8, 2.5), (7.6, 2.2), (8.25, 1.75), (8.5, 1.15), (8.35, 0.3)]
SIDE = np.vstack([curve(SIDE[:7], 6), curve(SIDE[7:], 6)])
PLAN = loop([(0.05, -2.36), (0.95, -2.2), (1.5, -1.45), (1.62, -0.3), (1.66, 1.2), (1.82, 2.8), (2.12, 4.4), (2.3, 5.8), (2.18, 7.1), (1.72, 8.05), (0.9, 8.5), (-0.6, 8.45), (-1.5, 7.9), (-2.05, 7.0), (-2.16, 5.8), (-2.08, 4.4), (-1.85, 2.8), (-1.68, 1.2), (-1.6, -0.3), (-1.45, -1.45), (-0.9, -2.2)])


def last(grow=0.0, round_=1.1):
    """The boot's outer shape: its side view crossed with its plan, the corner between them rounded, narrower upwards."""
    side_, plan = g32(SIDE.ravel()), g32(PLAN.ravel())

    def fn(x, y, z):
        x, y, z = cp.broadcast_arrays(x, y, z)
        v, u, w = SHOE.local(x, y, z)
        k = 1 + 0.07 * cp.clip(u - 1.4, 0, 3.6)
        a = SCULPT._poly(w.astype("f4"), u.astype("f4"), side_, len(SIDE), 1)
        b = SCULPT._poly((v * k).astype("f4"), w.astype("f4"), plan, len(PLAN), 1) / k
        r = round_
        return cp.minimum(cp.maximum(a, b) + r, 0) + cp.sqrt(cp.maximum(a + r, 0) ** 2 + cp.maximum(b + r, 0) ** 2) - r - grow

    return Field(fn)


def shoe(v, w, u):
    return SHOE.point(v, u, w)


COLLAR = [(3.4, 4.9), (2.7, 4.3), (1.8, 3.75), (0.9, 3.4), (0.1, 3.5), (-0.7, 4.1), (-1.3, 4.9), (-4, 5.1)]  # upper edge, front to back


def boot(front_half):
    """Split-toe boot: dark cloth on an arched sole, hard plates over instep, sides and heel, two caps in front.

    It is made in two halves that meet at the ball of the foot; the toe half slides inside the foot half.
    """
    def make(side):
        p = Part("toe" if front_half else "boot", (3.5, -8.8, -28.2), (15.5, 7.5, -20.6 if not front_half else -23), 0.04, {("toe_L" if front_half else "foot_L"): 1})
        sv, pl, fv = seen(SHOE, "w", "u"), seen(SHOE, "v", "w"), seen(SHOE, "v", "u")
        ahead = lambda w0: Field(lambda *q: w0 - SHOE.local(*q)[2])
        behind = lambda w0: Field(lambda *q: SHOE.local(*q)[2] - w0)
        rim = pl.poly(PLAN)
        cut = ahead(4.55) if front_half else behind(FLEX + 0.1)
        thin = -0.07 if front_half else 0.0
        split = pl.poly([(-0.13, 5.75), (0.23, 5.75), (0.27, 9.5), (-0.17, 9.5)])
        # the slot between the toes is cut out whole; the sole closes it below
        whole = ~split if front_half else Field(lambda x, y, z: x * 0 - 9.0)
        # sole: a core, a band that rises in an arch, lugs in front and at the heel
        core = [(-2.5, 0.12), (-2.2, 0.0), (1.2, 0.0), (1.6, 0.42), (3.0, 0.5), (3.4, 0.05), (6.3, 0.0), (7.6, 0.12), (8.6, 0.4), (8.7, 1.0), (-2.5, 1.2)]
        l = p.layer(rim.grow(thin) & sv.poly(core) & cut, "rubber", 0.04)
        for w in np.arange(-2.1, 8.4, 0.62):
            l.press(sv.rect((w, 0), 0.1, 0.22, 0.03), 0.3, 0.06)
        mid = [(-4, 1.3), (0.6, 1.3), (1.9, 1.62), (3.2, 1.28), (4.4, 0.98), (7.0, 0.9), (10, 0.95), (10, 0.45), (6.4, 0.3), (3.4, 0.5), (1.6, 0.62), (0.9, 0.36), (-4, 0.4)]
        l = p.layer(rim.grow(0.16 + thin) & sv.poly(mid) & cut & whole, "rubber", 0.05)
        l.press(~(rim.grow(0.5) & sv.poly(mid).grow(-0.09)), 0.07, 0.1, detail=False)
        l.press(sv.line([(0.5, 0.98), (1.9, 1.22), (3.3, 0.92), (4.4, 0.7), (10, 0.66)], 0.035), 0.09)

        def lug(poly, out=0.36, slots_=(), mat="coat3", within=None):
            f = rim.grow(out + thin) & sv.poly(poly) - rim.grow(-0.45) & cut & whole
            c = p.layer(f & within if within else f, mat, 0.05)
            c.press(~sv.poly(poly).grow(-0.1), 0.08, 0.1, detail=False)
            for w in slots_:
                c.press(sv.rect((w, 0.0), 0.07, 0.24, 0.03), 0.24, detail=False, wall=0.06)
            return c
        # cloth
        edge = sv.poly([(-4, 0.9), (10, 0.7), (10, 9), (3.3, 9)] + COLLAR)
        l = p.layer(last(thin) & edge & cut & rim.grow(0.1 + thin if front_half else 0.3) & whole, "leather", 0.05)

        def shell(region, out=0.26, thick=0.42, mat="coat3", rim_=0.12, bevel=0.035):
            """A hard plate that follows the boot, over a region of a chart."""
            c = p.layer(last(out + thin) & region & cut - last(out + thin - thick), mat, bevel)
            c.press(~region.grow(-rim_), 0.08, rim_, detail=False)
            return c
        aim = lambda v, u, w: SHOE.v * v + SHOE.u * u + SHOE.w * w

        def wedge(g):
            """The toes as a block of flat facets."""
            f = rim.grow(0.2 + thin + g)
            for n, at in (((0, 0.91, 0.41), (0, 3.5, 5.0)), ((0, 0.66, 0.75), (0, 2.16, 7.7)), ((0, 0.2, 0.98), (0, 1.2, 8.62)), ((-0.62, 0.74, 0.26), (-1.42, 2.42, 6.6)), ((0.62, 0.74, 0.26), (1.58, 2.42, 6.6))):
                f = f & half(aim(*n), at=SHOE.point(*at) + aim(*n) * g)
            return f
        if front_half:
            for w in (5.0, 5.35):
                l.press(sv.line([(w, 1.0), (w + 0.25, 4)], 0.05), 0.1, 0.08)
            c = lug([(3, 0.0), (3, 0.9), (5.4, 0.72), (6.6, 0.62), (10, 0.75), (10, 0.05), (7.4, 0.02)], 0.3, (4.95, 5.6, 6.25, 6.9, 7.55))
            for k in (1, -1):
                # cap over each toe: a flat top, a broken nose, a steep front
                a, b = (0.33, 1.42) if k > 0 else (-0.23, -1.26)
                top_ = pl.poly([(a, 6.15), (b, 6.35), (b, 9.5), (a, 9.5)])
                c = p.layer(wedge(0.1) & top_ & sv.poly([(6, 0.78), (6, 5), (10, 5), (10, 0.72)]) - last(-0.35), "metal", 0.04)
                c.press(~(top_.grow(-0.11) & sv.poly([(6.2, 0.9), (6.2, 5), (10, 5), (10, 0.84)])), 0.1, 0.1, detail=False)
                c.press(pl.line([(a, 7.05), (b, 7.12)], 0.03), 0.09)
                c.press(fv.disc(((a + b) / 2, 1.3), 0.1) & ahead(8.0), 0.14, paint="void")
                # panel round the outside of the toes
                e = 1.56 if k > 0 else -1.4
                out_ = pl.poly([(e, 5.6), (4 * k, 5.3), (4 * k, 9.5), (e, 9.5)])
                c = p.layer(wedge(0.0) & out_ & sv.poly([(5, 0.86), (5, 5), (10, 5), (10, 0.86)]) - last(-0.35), "coat3", 0.04)
                c.press(~(out_.grow(-0.1) & sv.poly([(5, 0.98), (5, 5), (10, 5), (10, 0.98)])), 0.07, 0.1, detail=False)
                c.press(sv.line([(6.55, 0.8), (6.8, 1.9), (6.3, 4)], 0.03), 0.09)
            c = shell(sv.poly([(5.05, 1.7), (5.2, 5), (6.0, 5), (5.85, 2.3), (5.6, 1.6)]), 0.24, 0.4, "coat3")
            return p
        c = lug([(3.42, 0.0), (3.46, 0.95), (3.85, 1.22), (4.5, 1.05), (5.4, 0.72), (5.4, 0.0)], 0.38, (4.1, 4.75))
        c.press(sv.disc((4.05, 0.72), 0.13), 0.14, 0.05, paint="void")
        lug([(1.5, 0.0), (1.46, 0.34), (1.0, 1.12), (0.55, 1.38), (-0.95, 1.2), (-1.5, 1.35), (-2.0, 1.95), (-4, 1.95), (-4, 0.0)], 0.38, (0.75, 0.05, -0.65, -1.35),
                within=fv.poly([(-2.6, -0.1), (-2.45, 0.8), (-1.45, 2.0), (1.55, 2.0), (2.55, 0.8), (2.7, -0.1)]) & half(-SHOE.w * 0.94 + SHOE.u * 0.34, at=SHOE.point(0, 0.9, -2.62)))
        heel = p.layers[-1]
        heel.press(fv.poly([(-1.1, 1.62), (-1.3, 1.0), (1.4, 1.0), (1.2, 1.62)]) & behind(-1.7), 0.14, 0.06, detail=False)
        heel.press(fv.line([(-3, 0.72), (3, 0.72)], 0.03) & behind(-1.0), 0.09)
        l.press(sv.line(COLLAR, 0.24), -0.08, 0.07, detail=False)
        # a gathered sock that closes the boot just under its rim, however the ankle turns
        rim_u = np.array(sorted(COLLAR))

        def rise(*q):
            _, u, w = SHOE.local(*q)
            return u - cp.interp(w, *(cp.asarray(rim_u[:, i], "f4") for i in (0, 1)))
        l = p.layer(Field(lambda *q: cp.maximum(last(-0.2)(*q) + 0.62 * cp.maximum(rise(*q) + 0.2, 0), rise(*q) - 1.5)) & behind(-2.6), "rubber", 0.04)
        l.press(Field(lambda *q: 0.09 - cp.abs((rise(*q) / 0.4) % 1 - 0.5) * 0.4), 0.09, 0.1)
        # ribs of the cloth between the plates
        for k in range(7):
            l.press(sv.line([(0.75 + 0.42 * k, 1.5), (0.95 + 0.42 * k, 3.1)], 0.05), 0.08, 0.09)
        c = shell(sv.poly([(2.55, 3.78), (4.3, 2.8), (4.05, 1.72), (3.3, 1.55), (2.55, 2.1), (0.75, 1.72), (0.12, 2.62), (1.95, 3.5)]), 0.3, 0.45, "coat3")
        c.press(sv.poly([(2.75, 3.3), (3.9, 2.68), (3.72, 2.05), (3.3, 1.98), (2.75, 2.5)]), 0.08, 0.07)
        c.seam(sv.line([(2.5, 3.9), (2.5, 2.0)], 0.028), 0.1)
        for w, u in ((3.45, 2.42), (0.62, 2.35)):
            c.press(sv.disc((w, u), 0.08), 0.14, paint="void")
        # silver at the heel
        c = shell(sv.poly([(-0.95, 3.5), (0.32, 2.62), (0.38, 1.5), (-0.5, 1.3), (-1.5, 2.6)]), 0.36, 0.5, "coat2")
        c.press(sv.disc((-0.3, 2.1), 0.26), 0.1, 0.05, paint="void", detail=False)
        for k in (1, -1):
            n = SHOE.v * k
            g = c.on(shoe(5 * k, -0.3, 2.1), -n, SHOE.u)
            p.layer(drum(g, 0.17, -0.3, 0.02, sides=4, turn=45), "steel", 0.02)
        c = shell(fv.poly([(-0.72, 1.5), (-0.5, 3.35), (0.6, 3.35), (0.82, 1.5)]) & behind(-0.9), 0.3, 0.5, "coat3")
        c.press(fv.poly([(-0.36, 2.3), (-0.3, 1.9), (0.4, 1.9), (0.46, 2.3)]).ring(0.03) & behind(-0.9), 0.08)
        # tongue plate, and the bar with its two catches that crosses the instep under it
        v, f = twin({"a0": (0, 5.35, 3.4), "e0": (0, 4.85, 3.78), "a": (1.05, 5.3, 3.34), "e": (1.1, 4.7, 3.74), "c": (1.95, 4.75, 2.5), "d": (1.9, 3.95, 2.75)}, ["a0 a e e0", "a c d e"], lambda a, b, h: shoe(a + 0.05, b, h))
        cage = sheet(v, f, 0.42, False, 0.05, SHOE.point(0.05, 2.0, 3.0))
        c = plate(p, cage, "coat3", (0.13, 0.09), seam=0.022)
        for n in ("", "'"):
            for m in (0.3, 0.62):
                recess(c, c.on(cage.cage.mix("a" + n, 0.5 * (1 - m), "e" + n, 0.5 * (1 - m), "c" + n, 0.5 * m, "d" + n, 0.5 * m)), 0.13, 0.1, 0.16)
        v, f = twin({"a0": (0, 4.95, 3.92), "b0": (0, 3.45, 5.3), "a": (0.7, 4.93, 3.9), "b": (0.6, 3.45, 5.28), "c": (1.25, 4.5, 3.5), "d": (1.2, 3.0, 4.75), "l0": (0, 5.12, 3.6), "l": (0.72, 5.1, 3.58)}, ["a0 a b b0", "a c d b", "l0 l a a0", "l c a"], lambda a, b, h: shoe(a + 0.05, b, h))
        cage = sheet(v, f, 0.42, False, 0.06, SHOE.point(0.05, 2.0, 3.0))
        c = plate(p, cage, "metal", (0.14, 0.1), ("a b", "a' b'"), seam=0.022)
        recess(c, c.on(cage.cage.mix("a0", 0.78, "b0", 0.22)), 0.09, 0.09, 0.14)
        return p
    return make


def gaiter(side):
    """Soft ribbed sleeve between the shin and the boot. Its upper half goes with the shin, its lower half with the foot."""
    p = Part("gaiter", (3.6, -3.4, -26.5), (13, 8, -18), 0.04, ["run", (8, 3.5, -21.0), (0, 0, -1), 0.0, 2.8, {"lowerleg_L": 1}, {"foot_L": 1}])
    skin = B.near(p.lo, p.hi)
    zone = Field(lambda x, y, z: cp.maximum(z + 19.2, -25.5 - z))
    # solid, so that no angle of the foot looks into the boot or up the shin; it lies in folds that draw together over the instep
    turn = lambda y, z: (z + 24.9) / (0.66 + 0.06 * cp.clip(y - 1.5, -3, 5)) + 0.3
    up = lambda z: cp.clip((z + 21.0) / 0.5, 0, 1)  # its upper end is drawn in under the cuff
    fat = Field(lambda x, y, z: skin(x, y, z) - (0.12 + 0.42 * cp.abs(cp.sin(np.pi * turn(y, z))) ** 0.6) * (1 - up(z)) - 0.08 * up(z))
    l = p.layer(fat & zone & (last(-0.1) | above(-23.0)), "rubber", 0.03)
    l.press(Field(lambda x, y, z: 0.25 - cp.abs((turn(y, z) * 4) % 1 - 0.5)), 0.05, 0.2)
    return p


def suit():
    """Artificial muscle: long padded bundles of fine strands that follow the pull of each limb, bellows at the joints."""
    from suit import Cloth, around, inside

    c = Cloth("suit")
    U, A, T, S, X = F.upper, F.fore, F.thigh, F.shin, F.torso
    zone = lambda fn: Field(fn)
    arm = inside(U, 3.6, -2.4, U.length + 1) | inside(A, 3.0, -1, A.length + 2)
    trunk = zone(lambda x, y, z: 9.2 - z) - arm
    leg = zone(lambda x, y, z: z - 9.2)

    def lay(limb, slope=0.0):
        """Counts across strands that run down a limb and wind round it by slope."""
        turn, along = limb.turn(), limb.along()
        return Field(lambda *p: turn(*p) + slope * along(*p))

    def bundle(region, across, mat="suit", pitch=0.36, depth=0.075, lift=0.13, pillow=0.16, cord=True):
        c.panel(region, lift, 0.3, pillow=pillow, mat=mat, reach=0.7, stitch=False, smooth=0.75)
        c.ribs(region.grow(-0.14), across, pitch, depth, 0.3, 0.55, smooth=0.0)
        if cord:
            c.piping(region.grow(0.07), None, 0.045, 0.05, "rubber")

    def muscle(side, run, half_, end, mat="suit", n=7, **more):
        """A bundle whose strands draw together towards both ends. side and run give (distance from its middle line, -1 to 1 along it)."""
        def wide(*p):
            return half_ * (0.34 + 0.66 * (1 - cp.minimum(cp.abs(run(*p)), 1) ** 2.6))
        bundle(Field(lambda *p: cp.maximum(cp.abs(side(*p)) - wide(*p), (cp.abs(run(*p)) - 1) * end)), Field(lambda *p: side(*p) / wide(*p) * n / 2 + (0.5 if n % 2 == 0 else 0)), mat, 1.0, **more)

    def wound(limb, angle, half_, t0, t1, slope=0.0):
        """Middle line and run of a muscle that lies round a limb."""
        m, k = float(np.radians(angle)), (t0 + t1) / 2

        def across(*p):
            t, f, o = limb._polar(*p)
            d = cp.arctan2(o, f) - m - slope * (t - k)
            return (d - 2 * np.pi * cp.round(d / (2 * np.pi))) * limb.radius
        return across, lambda *p: (limb._polar(*p)[0] - k) / ((t1 - t0) / 2), float(np.radians(half_)) * limb.radius, (t1 - t0) / 2

    def laid(q0, q1, half_, bow=0.0, back_=False):
        """The same for one that lies on the front or the back of the hips, from corner to corner in (x, z)."""
        a_, b_ = np.array(q0, float), np.array(q1, float)
        d_, n_ = (b_ - a_) / 2, np.linalg.norm(b_ - a_) / 2
        e, m = d_ / n_, (a_ + b_) / 2
        s_ = lambda x, y, z: ((x - float(m[0])) * float(e[0]) + (z - float(m[1])) * float(e[1])) / float(n_)
        far = (lambda y: 1.0 - y) if back_ else (lambda y: y + 0.5)
        return (lambda x, y, z: (x - float(m[0])) * float(-e[1]) + (z - float(m[1])) * float(e[0]) - bow * (1 - s_(x, y, z) ** 2)), (lambda x, y, z: cp.where(far(y) > 0, 9.0, s_(x, y, z))), half_, n_

    # the waist is drawn in at the sides, between ribs and belt; the struts stand clear of it
    c.bulk(zone(lambda x, y, z: cp.maximum(cp.abs(z - 16.2) - 2.1, 3.9 - x)) - arm, -0.8, 2.2)
    c.bulk(zone(lambda x, y, z: 28.7 - z), -0.75, 1.1)
    c.bulk(arm & around(U, 9.6, U.length + 0.6), 0.16, 1.2)
    c.bulk(arm & around(A, -0.6, 2.2), 0.16, 1.2)
    # the middle of the seat is spanned, and the seat stands off a little
    c.bulk(zone(lambda x, y, z: cp.maximum(cp.maximum(x - 0.15, 3.4 - z), cp.maximum(z - 8.4, 1.5 - y))), 0.75, 1.3)
    c.bulk(zone(lambda x, y, z: cp.maximum(cp.maximum(2.2 - z, z - 7.0), 0.5 - y)) - arm, 0.2, 2.5)
    # a little slack where joints gather the stuff
    c.folds(arm & around(U, -9, 2.6), U.coil(0.5), 0.12, 1.2, seed=3)
    c.folds(leg & around(T, 0.6, 6.0), T.coil(0.45), 0.14, 1.4, seed=6)
    c.folds(leg & around(S, 10.5, 16), S.coil(0.3), 0.1, 1.1, seed=8)
    # waist: slanted bundles from the ribs in towards the belt, in front and behind
    turn, along = X.turn(), X.along()

    def slant(*p):
        t, f, o = X._polar(*p)
        return turn(*p) + 0.42 * (t - 14) * f / cp.sqrt(f * f + o * o + 1e-6)
    # a plain band runs along under the bars of the belt; the strands above and below it fade out towards it
    belt_ = lambda x, z: z - 10.4 - 0.6 * cp.clip(x - 1.4, 0, 4.4)
    waist = trunk & zone(lambda x, y, z: cp.maximum(cp.maximum(0.5 - belt_(x, z), z - 20.8), 1.35 - x))
    c.ribs(waist, slant, 1.12, 0.3, 1.8, 0.72, smooth=0.9)
    c.ribs(waist.grow(-0.1), slant, 0.28, 0.05, 1.8, 0.55, smooth=0.0)
    for z in (18.4, 15.4):  # cords that hold the bundles together
        c.piping(zone(lambda x, y, w, z=z: w - z - 0.16 * (cp.abs(x) - 4)), waist, 0.07, 0.09, "rubber")
    # chest and back beside the plates: arcs round the arm hole
    hole = zone(lambda x, y, z: cp.sqrt((x - 7.6) ** 2 + (z - 24.8) ** 2 + 1e-6))
    ring_ = zone(lambda x, y, z: cp.maximum(cp.maximum(17.8 - z, z - 28.2), cp.maximum(2.6 - x, x - 7.8))) & zone(lambda x, y, z: hole(x, y, z) - 5.6)
    yoke = arm & around(U, -1.4, 3.0)
    caps = yoke & (U.sector(-75, 82) | U.sector(98, 255))
    arcs = zone(lambda x, y, z: cp.sqrt((x - 11.2) ** 2 + (z - 25.6) ** 2 + 1e-6))  # their centre lies out under the cap
    c.ribs(ring_ - caps, arcs, 0.92, 0.22, 0.3, 0.72)
    c.ribs((ring_ - caps).grow(-0.1), arcs, 0.23, 0.04, 0.3, 0.5, smooth=0.0)
    # shoulder: strands that run out along the arm
    bundle(yoke & U.sector(-75, 82), lay(U, 0.2), pitch=0.42)
    bundle(yoke & U.sector(98, 255), lay(U, -0.2), pitch=0.42)
    # upper arm: one muscle in front, one behind, a flat panel inside
    muscle(*wound(U, 4, 52, 3.3, 10.0, 0.04), n=8)
    muscle(*wound(U, 176, 52, 3.3, 10.0, -0.04), n=8)
    f = arm & around(U, 3.8, 9.7) & U.sector(234, 306)
    c.panel(f, 0.1, pillow=0.06, mat="leather", smooth=0.9, stitch=False)
    c.pebble(f.grow(-0.2), U.chart(270), depth=0.016)
    c.ribs(arm & around(U, 10.1, U.length + 0.3), U.along(), 0.62, 0.24, 0.3, 0.7, "rubber")
    c.ribs(arm & around(A, -0.4, 2.2), A.along(), 0.62, 0.24, 0.3, 0.7, "rubber")
    # neck
    c.ribs(zone(lambda x, y, z: cp.maximum(28.6 - z, cp.abs(x) - 4.5)), zone(lambda x, y, z: z - 0.2 * y), 0.5, 0.15, 0.3, 0.7, "rubber")
    # hips in front: strands from the belt down into the groin, a second muscle below, fine cross ribs in between
    c.ribs(zone(lambda x, y, z: cp.maximum(cp.maximum(belt_(cp.abs(x), z) + 0.5, 2.6 - z), y + 0.4)) - arm, zone(lambda x, y, z: z - 0.45 * cp.abs(x)), 0.36, 0.055, 2.0, 0.55, smooth=0.0)
    muscle(*laid((6.3, 10.2), (1.2, 6.8), 1.0, 0.3), "leather", n=7)
    muscle(*laid((6.6, 7.9), (1.4, 4.1), 1.05, 0.3), n=7)
    # seat
    strip = rear(1.0).poly([(-2, 10.5), (0.9, 10.5), (0.7, 4.0), (-2, 4.0)])
    c.panel(strip, 0.1, pillow=0.04, mat="rubber", smooth=0.9, stitch=False)
    pull = zone(lambda x, y, z: x * 0.4 + z * 0.92)
    for i, q in enumerate(([(1.35, 9.7), (4.2, 10.4), (6.6, 9.0), (6.6, 7.2), (1.35, 8.9)], [(1.35, 8.65), (6.6, 6.95), (6.6, 4.7), (1.35, 6.6)], [(1.35, 6.35), (6.6, 4.45), (6.0, 3.3), (3.4, 3.0), (1.35, 3.7)])):
        bundle(rear(1.0).poly(q), pull, "leather" if i == 1 else "suit", 0.46, 0.05, pillow=0.1)
    band_ = zone(lambda x, y, z: cp.abs(belt_(cp.abs(x), z)) - 0.5) - arm
    c.panel(band_, 0.12, 0.2, pillow=0.05, mat="leather", smooth=0.95, stitch=False)
    c.piping(band_, None, 0.05, 0.05, "rubber")
    # thigh: long muscles wound round the inside and the back, each its own bundle
    for i, (mid, half_, t0, t1, k, n) in enumerate(((298, 32, 3.6, 14.7, 0.05, 7), (237, 27, 5.6, 14.4, 0.05, 6), (180, 27, 5.9, 14.4, 0.04, 6), (128, 22, 5.6, 14.4, 0.02, 5), (10, 36, 4.5, 14.5, 0.0, 8))):
        muscle(*wound(T, mid, half_, t0, t1, k), "suit" if i % 2 == 0 else "leather", n=n, pillow=0.2, depth=0.085)
    # knee pit, calf, ankle
    c.ribs(leg & T.sector(64, 296) & around(T, 14.5, T.length + 0.2), T.along(), 0.66, 0.24, 0.3, 0.7, "rubber")
    c.ribs(leg & S.sector(64, 296) & around(S, -0.4, 2.6), S.along(), 0.66, 0.24, 0.3, 0.7, "rubber")
    for a, b in ((92, 134), (138, 176), (184, 222), (226, 268)):
        muscle(*wound(S, (a + b) / 2, (b - a) / 2, 2.8, 12.5), "leather" if a in (138, 184) else "suit", n=6)
    c.ribs(leg & around(S, 12.7, 18), S.along(), 0.62, 0.2, 0.3, 0.7, "rubber")
    # gloves: a tight dark skin with fine cross ribs between the plates
    w, k_ = F.at("hand_L"), F.at("Bone.003")
    d = (k_ - w) / np.linalg.norm(k_ - w)
    glove = zone(lambda x, y, z: cp.maximum(cp.sqrt((x - k_[0]) ** 2 + (y - k_[1]) ** 2 + (z - k_[2]) ** 2) - 6.5, 9.9 - A.along()(x, y, z)))
    c.paint(glove, "leather")
    c.ribs(glove, zone(lambda x, y, z: (x - w[0]) * d[0] + (y - w[1]) * d[1] + (z - w[2]) * d[2]), 0.3, 0.05, 0.3, 0.6, smooth=0.0)
    return c


PIECES = {"helmet": helmet, "collar": collar, "collar_cables": cables, "chest": chest, "harness_ribs": ribs, "straps_struts": struts, "back": back, **{f"abdomen_{i}": abdomen(i) for i in range(3)}, "belt": belt, "pelvis": pelvis}
SIDED = {"pauldron": pauldron, "armband": armband, "elbow": elbow, "bracer": bracer, "hanger": hanger, "thigh": thigh, "poleyn": poleyn, "lame_upper": lame(True), "lame_lower": lame(False), "knee": knee, "greave": greave, "calf": calf, "ankle": ankle,
         "boot": boot(False), "toe": boot(True), "gaiter": gaiter}
SIDED |= gloves(B, F, pad="rubber", hard="metal")
