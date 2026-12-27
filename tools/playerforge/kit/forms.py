"""Armour vocabulary shared by the kits: plates, straps, buckles, pouches, joint discs, vents."""

import numpy as np

from body import Limb
from sculpt import *


class Fit:
    """A mannequin with named limbs. Everything is authored on the character's left."""

    def __init__(self, body, rig):
        self.b = body
        at = lambda n: body.pose[rig.index[n]][:3, 3]
        self.at = at
        self.torso = Limb(body, (0, 0.2, 30), (0, 0.2, 8), radius=6)
        arms = 6.9 if body.sex == "male" else 5.6
        self.torso.clip = lambda p: np.abs(p[:, 0]) - arms
        self.thigh = Limb(body, at("upperleg_L"), at("lowerleg_L"), radius=4)
        if body.sex == "male":
            self.thigh = self.thigh.centred(0.35, 0.95)
        else:  # the middle without what Body adds on the inside, so that plates stay in front of the bone
            a, w = np.array((4.376, -0.155, 9.057)), np.array((0.0773, 0.0749, -0.9942))
            self.thigh = Limb(body, a, a + w * 17.38, self.thigh.f, self.thigh.o, 4)
        self.shin = Limb(body, at("lowerleg_L"), at("foot_L"), radius=2.8).centred(0.1, 0.8)
        self.upper = Limb(body, at("upperarm_L"), at("forearm_L"), radius=2.4).centred(0.4, 0.95)
        self.fore = Limb(body, at("forearm_L"), at("hand_L"), radius=1.9).centred(0.1, 0.8)

    def front(self, points, soft=0.6, sx=1.0):
        """{name: (x, z, gap)} -> positions in front of the body."""
        return {n: self.b.drape(q[0] * sx, q[1], q[2], soft=soft) for n, q in points.items()}

    def back(self, points, soft=0.6, sx=1.0):
        return {n: self.b.drape(q[0] * sx, q[1], q[2], back=True, soft=soft) for n, q in points.items()}


def seen(frame, i, j, where=None):
    """Chart of two frame axes: 'v' sideways, 'u' up, 'w' out/ahead."""
    k = ["vuw".index(i), "vuw".index(j)]

    def fn(*p):
        q = frame.local(*p)
        return q[k[0]], q[k[1]]

    return Chart(fn, None, where)


def below(z):
    return Field(lambda x, y, w: w - z)


def above(z):
    return Field(lambda x, y, w: z - w)


def plate(part, cage, mat="coat", chamfer=(0.32, 0.17), seams=(), bevel=0.04, sym=False, seam=0.022, depth=0.09, pad=None, inset=0.22, padding="rubber", reach=3.0):
    """A beveled plate with a chamfered outline and panel lines along the named corner paths.

    pad: the body to fill the gap to, so that a plate never shows daylight behind its rim.
    """
    k = cage.cage
    if pad is not None:
        low = [n for n, q in k.at.items() if pad.at(q)[0] < 0.12]
        if low:
            print(f"  {part.name}: corners in the body: {' '.join(low)}")
        f = liner(k, pad, inset, reach=reach)
        part.layer(f.sym() if sym == "both" else f, padding, 0.05)
    l = part.layer(cage.sym() if sym == "both" else cage, mat, bevel)
    if chamfer:
        f = k.rim(chamfer[0] / 2)
        l.press(f.sym() if sym else f, chamfer[1], wall=chamfer[0], detail=False)
    for s in seams:
        f = k.line(s, seam)
        l.seam(f.sym() if sym else f, depth)
    return l


def twin(points, faces, place):
    """Corners and faces of a plate that is the same on both sides: {name: (side, ...)} gains name' at -side.

    place turns the numbers into a position; corners with side 0 are shared.
    """
    v = {n: place(*q) for n, q in points.items()} | {n + "'": place(-q[0], *q[1:]) for n, q in points.items() if q[0]}
    f = [s.split() for s in faces]
    f += [g for g in ([n + "'" if points[n][0] else n for n in h] for h in f) if g not in f]
    return v, f


def stud(part, layer, limb, q, r=0.22):
    """A bolt on a limb plate, driven towards the limb's line."""
    q = np.array(q, float)
    d = limb.axis(float((q - limb.a) @ limb.w)) - q
    d /= np.linalg.norm(d)
    return part.bolt(layer, q - d * 3, r, along=d)


def step(layer, cage, names, depth=0.09, margin=0.0, reach=0.7, sym=False, wall=0.07, paint=None, detail=False):
    """Sink (or with a negative depth raise) one panel of a plate."""
    f, fr = cage.cage.panel(names, margin, reach)
    layer.press(f.sym() if sym else f, depth, wall, detail=detail, paint=paint)
    return fr


def pins(layer, points, along=(0, 1, 0), w=0.13, h=0.075, turn=0.0, sym=True, depth=0.14):
    """Small dark slots at the ends of panel lines, where plates are pinned together."""
    for q in points:
        for s in (1, -1) if sym and abs(q[0]) > 1e-6 else (1,):
            fr = layer.on(np.array(q) * (s, 1, 1), np.array(along) * (s, 1, 1))
            layer.press(plane(fr, 0.5).rect((0, 0), w, h, h * 0.8, turn * s), depth, 0.05, paint="void")


def recess(layer, frame, w, h, depth=0.18, mat="void", turn=0.0, r=0.06, reach=0.7):
    """A rounded rectangular pocket."""
    layer.press(plane(frame, reach).rect((0, 0), w, h, r, turn), depth, 0.06, paint=mat)


def ribbon(points, side, width, thick):
    """A flat strap along points; side is the direction across it (one vector or one per point)."""
    p = np.array(points, float)
    s = np.broadcast_to(np.array(side, float), p.shape)
    s = s / np.linalg.norm(s, axis=1, keepdims=True)
    w = np.broadcast_to(np.array(width, float), len(p))[:, None]
    v = {f"{i},{j}": p[j] + (i - 0.5) * w[j] * s[j] for i in (0, 1) for j in range(len(p))}
    f = [(f"0,{j}", f"0,{j + 1}", f"1,{j + 1}", f"1,{j}") for j in range(len(p) - 1)]
    return sheet(v, f, thick, mirror=False)


def webbing(part, points, side, width, thick=0.28, mat="nylon", sym=False, stitch=0.14):
    """A strap with a stitched groove along each edge."""
    f = ribbon(points, side, width, thick)
    l = part.layer(f.sym() if sym else f, mat, 0.04)
    c = f.cage
    n = len(points)
    for k in (stitch / np.mean(width), 1 - stitch / np.mean(width)):
        q = polyseg([np.array(c.at[f"0,{j}"]) * (1 - k) + np.array(c.at[f"1,{j}"]) * k for j in range(n)], 0.035)
        l.press(q.sym() if sym else q, 0.05, 0.06)
    return l


def wire(part, frame, w, h, r=0.1, corner=0.25, mat="steel", bend=0.0):
    """A rounded rectangular loop of round bar; bend bows it towards the body across its width."""

    def fn(*p):
        a, b, c = frame.local(*p)
        qa, qb = cp.abs(a) - (w - corner), cp.abs(b) - (h - corner)
        d = cp.sqrt(cp.maximum(qa, 0) ** 2 + cp.maximum(qb, 0) ** 2) + cp.minimum(cp.maximum(qa, qb), 0) - corner
        return cp.sqrt(d * d + (c + bend * a * a) ** 2) - r

    m = abs(bend) * w * w + r
    return part.layer(Field(fn, *frame.box(w + r, h + r, (-m, m))), mat, 0.0)


def slab(frame, poly, w0, w1, r=0.0):
    """A flat shape drawn in the frame's (sideways, up) plane, from depth w0 to w1."""
    q = np.array(poly, float)
    a = plane(frame).poly(q, r) & Field(lambda *p: cp.abs(frame.local(*p)[2] - (w0 + w1) / 2) - (w1 - w0) / 2)
    m = np.abs(q).max(0) + r
    lo, hi = frame.box(m[0], m[1], (w0, w1))
    return Field(a.fn, lo, hi)


def mirrored(frame):
    k = np.array((-1, 1, 1))
    f = Frame(frame.o * k, frame.w * k, frame.u * k)
    return f


def clasp(part, frame, w, h, d=0.4, mat="metal", lip=True):
    """A chunky strap buckle: side rails, a raised plate between two slots, a bar across the top."""
    c = [(-w, -h + 0.18), (-w + 0.18, -h), (w - 0.18, -h), (w, -h + 0.18), (w, h - 0.12), (w - 0.12, h), (-w + 0.12, h), (-w, h - 0.12)]
    l = part.layer(slab(frame, c, -d, d), mat, 0.045)
    p = plane(frame, 1.2)
    l.press(p.rect((0, 0), w * 0.8, h * 2, 0.02), 0.11, 0.08, detail=False)
    l.press(p.rect((0, 0.02 * h), w * 0.72, h * 0.52, 0.06), -0.12, 0.08, detail=False)
    l.press(p.rect((0, h * 0.74), w * 0.7, h * 0.12, 0.05), 0.3, 0.06, paint="rubber")
    l.press(p.rect((0, -h * 0.72), w * 0.66, 0.07, 0.05), 0.2, 0.05, paint="rubber")
    l.press(p.rect((0, h * 0.02), w * 0.5, h * 0.3, 0.05).ring(0.03), 0.05)
    for s in (1, -1):
        l.press(p.disc((s * w * 0.89, -h * 0.55), 0.055), 0.09)
        l.press(p.disc((s * w * 0.89, h * 0.6), 0.055), 0.09)
    if lip:
        b = part.layer(capsule(frame.point(-w * 0.98, h * 0.98, 0.1), frame.point(w * 0.98, h * 0.98, 0.1), 0.17), "steel", 0.0)
    return l


def rows(limb, ts, angles, gaps, thick, soft=0.4, close=False):
    """sheet() over a limb cage."""
    v, f = limb.cage(ts, angles, gaps, soft, close)
    return sheet(v, f, thick, mirror=False)


def band(part, limb, t, width, gap=0.25, thick=0.3, mat="nylon", angles=None, soft=0.3, tilt=0.0, ribs=0, crown=0.0):
    """A strap round a limb; tilt lowers its outside edge, ribs adds stitched grooves along it."""
    a = np.arange(0, 360, 7.5) if angles is None else np.array(angles)
    close = angles is None
    mid = t + tilt * np.sin(np.radians(a))
    ts = [mid - width / 2, mid, mid + width / 2] if crown else [mid - width / 2, mid + width / 2]
    g = [gap + thick, gap + thick + crown, gap + thick] if crown else gap + thick
    f = rows(limb, ts, a, g if np.isscalar(g) else np.array(g), thick, soft, close)
    l = part.layer(f, mat, 0.035)
    if ribs:
        c = f.cage
        n = len(a)
        top, low = [np.array([c.at[f"{r},{j}"] for j in range(n)]) for r in (0, len(ts) - 1)]
        for k in np.linspace(0.14, 0.86, ribs):
            p = top * (1 - k) + low * k
            l.press(polyseg(np.vstack([p, p[:1]]) if close else p, 0.035), 0.06, 0.05)
    return l


def buckle(part, frame, w=0.75, h=0.55, mat="metal", bar="steel"):
    """A side-release style buckle: frame, centre bar and two tongues. w is across the strap's run."""
    l = part.layer(box(frame, w, h, 0.24, 0.08), mat, 0.03)
    p = plane(frame, 1.0)
    l.press(p.rect((0, 0), w * 0.62, h * 0.6, 0.06), 0.2)
    for s in (-1, 1):
        l.press(p.rect((s * w * 0.8, 0), 0.05, h * 0.55, 0.03), 0.09)
    b = part.layer(box(Frame(frame.point(0, 0, 0.1), frame.w, frame.u), w * 0.5, 0.09, 0.09, 0.04), bar, 0.02)
    return l, b


def pouch(part, frame, w, h, d, mat="nylon", flap=0.52, clip="metal", taper=0.12, tongue=0.45):
    """A gear pouch standing d proud of the frame: tapered and pillowed, with a lid, a strap and a clip."""
    f = Frame(frame.point(0, 0, d / 2), frame.w, frame.u)

    def body(*p):
        a, b, c = f.local(*p)
        k = 1 + taper * (b / h - 1) / 2  # narrower at the bottom
        return box(Frame((0, 0, 0), (0, 0, 1), (0, 1, 0)), w, h, d / 2 + 0.25, 0.24)(-a / k, b, c)

    lo, hi = f.box(w + 0.1, h + 0.1, (-d / 2 - 0.3, d / 2 + 0.3))
    l = part.layer(Field(body, lo, hi), mat, 0.06)
    p = plane(f, d + 1)
    l.press(p.rect((0, -h * 0.35), w * 0.62, h * 0.42, 0.2), -0.1, 0.45, detail=False)  # filled
    for s in (1, -1):
        l.press(p.line([(s * w * 0.84, -h * 1.1), (s * w * 0.9, h)], 0.035), 0.07, 0.07)
    l.press(p.line([(-w, -h * 0.82), (w, -h * 0.82)], 0.035), 0.06, 0.07)
    y = h * (1 - 2 * flap)
    lid = [(-w - 0.07, h + 0.1), (w + 0.07, h + 0.1), (w + 0.07, y + tongue), (w * 0.55, y), (-w * 0.55, y), (-w - 0.07, y + tongue)]
    t = part.layer(slab(f, lid, -d / 2 - 0.2, d / 2 + 0.4) - Field(lambda *q: body(*q) + 0.02), mat, 0.05)
    t.press(p.poly([(x * 0.86, y + 0.12 + (v - y) * 0.84) for x, v in lid]).ring(0.028), 0.05, 0.05)
    s_ = part.layer(slab(f, [(-w * 0.26, h + 0.16), (w * 0.26, h + 0.16), (w * 0.26, y - h * 0.24), (-w * 0.26, y - h * 0.24)], -d / 2, d / 2 + 0.5), mat, 0.04)
    c = part.layer(box(Frame(f.point(0, y + 0.04, d / 2 + 0.5), f.w, f.u), w * 0.36, h * 0.15, 0.13, 0.05), clip, 0.03)
    c.press(plane(f, d + 1).rect((0, y + 0.04), w * 0.22, 0.05, 0.03), 0.1, paint="rubber")
    return l


def hub(part, frame, r, mat="metal", ring="rubber", h=0.55):
    """A stepped joint disc: outer ring, groove, inner boss with a hex recess."""
    a = part.layer(drum(frame, r, -0.6, h, taper=0.12), mat, 0.035)
    a.cut(drum(frame, r * 0.74, h - 0.2, h + 1), detail=False)
    b = part.layer(drum(frame, r * 0.6, -0.4, h - 0.02, taper=0.1), mat, 0.03)
    b.cut(drum(frame, r * 0.3, h - 0.2, h + 1, sides=6), detail=True)
    p = plane(frame, 2)
    for k in range(6):
        t = np.radians(60 * k + 30)
        b.press(p.disc((np.cos(t) * r * 0.45, np.sin(t) * r * 0.45), 0.05 * r), 0.08)
    if ring:
        part.layer(drum(frame, r * 0.72, -0.4, h - 0.28), ring, 0.02)
    return a


def slots(layer, frame, n, w, h, pitch, depth=0.22, mat="void", turn=0.0):
    """A row of n vents stacked along the frame's up axis."""
    p = plane(frame, 0.8)
    c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))
    for i in range(n):
        o = (i - (n - 1) / 2) * pitch
        f = p.rect((-s * o, c * o), w, h, h * 0.6, turn)
        layer.press(f, depth, 0.05, paint=mat)


def rivets(part, layer, points, r=0.09, along=None):
    for q in points:
        f = layer.on(q, along)
        layer.press(ball(f.o, r), -0.05, 0.05)
