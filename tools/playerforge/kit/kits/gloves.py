"""Armoured gloves and the soft sleeve at the wrist, fitted to a body. Every kit can use them, or replace some of the pieces.

The glove itself is the suit's own mesh, dyed and sewn by `dye_hands()`; the pieces here are what is moulded and riveted
on top: a pad on every finger bone, folds over the joints, a guard over the knuckles, a plate on the back, the collar."""

import numpy as np

from forms import *

FINGERS = ("index", "middle", "ring", "little", "thumb")
THUMB = (-0.5, -0.85, 0.1)  # out of the back of the thumb
CLOTH = 0.07  # the suit's own mesh lies this far off the skin of the hand (`suit.run`)


def unit(v):
    return np.asarray(v, float) / np.linalg.norm(v)


def dot(o, d):
    """Coordinate along d, from o."""
    o, d = np.asarray(o, float), np.asarray(d, float)
    k = float(o @ d)
    return lambda x, y, z: x * float(d[0]) + y * float(d[1]) + z * float(d[2]) - k


def march(skin, o, d, far=1.2):
    """How far the skin is from a point inside it, along d."""
    q = np.asarray(o)[:, None] + np.asarray(d)[:, None] * np.arange(0, far, 0.01)
    s = np.nonzero(cp.asnumpy(skin(*cp.asarray(q, "f4"))) > 0)[0]
    return s[0] * 0.01 if len(s) else far


def axes(F):
    """Wrist, knuckles, and the unit vectors along the hand and out of its back."""
    wrist = F.at("hand_L")
    knuckles = [F.at(b) for b in ("Bone", "Bone.003", "Bone.006", "Bone.009")]
    along = unit(knuckles[1] - wrist)
    out = np.cross(along, knuckles[-1] - knuckles[0])
    return wrist, knuckles, along, unit(out) * np.sign(out[0])


def palm(F):
    """A frame over the back of the hand: across it, towards the wrist, out of it."""
    wrist, knuckles, _, out = axes(F)
    mid = (knuckles[0] + knuckles[-1]) / 2
    return Frame((wrist + mid) / 2 + out * 0.6, out, wrist - mid)


def cushion(at, rows, rise, bevel=0.05, foot=-0.1, cols=3, crown=0.0):
    """A moulded pad on a curved surface: (closed solid, its mesh without the bottom). `at(v, u, w)` is the surface, w
    off it; `rows` are (v, u from, u to) from one end to the other; `foot` is where its wall ends, a height or a
    function of (v, u). All its edges are round."""
    v_, a_, b_ = np.array(rows, float).T
    n = len(v_)
    s, mid, half = np.abs(v_ - v_[0]), (a_ + b_) / 2, (b_ - a_) / 2
    way, lean = np.sign(v_[-1] - v_[0]), np.minimum(np.hypot(1, np.gradient(half, s)), 1.7)

    def inset(e):
        """The outline drawn in by e, row by row, so that a narrow end never folds over itself."""
        end = min(e, 0.3 * s[-1])
        t = end + s * (1 - 2 * end / s[-1])
        w = np.maximum(np.interp(t, s, half) - e * np.interp(t, s, lean), 0.3 * half)
        v, c = v_[0] + way * t, np.interp(t, s, mid)
        over = np.linspace(1, -1, cols + 2)[1:-1]  # both ends follow the curve of the surface too
        ends = [np.c_[np.full(cols, v[i]), c[i] + w[i] * k] for i, k in ((-1, over), (0, -over))]
        return np.r_[np.c_[v, c + w], ends[0], np.c_[v, c - w][::-1], ends[1]]

    rings = [(inset(0.0), foot), (inset(0.0), rise - 0.75 * bevel), (inset(0.45 * bevel), rise - 0.2 * bevel), (inset(1.3 * bevel), rise)]
    v = [at(p[0], p[1], w(p[0], p[1]) if callable(w) else w) for r, w in rings for p in r]
    m, top = 2 * (n + cols), rings[-1][0]
    f = [t for k in range(len(rings) - 1) for i in range(m) for a, b in [(k * m + i, k * m + (i + 1) % m)] for t in ((a, b, b + m), (a, b + m, a + m))]
    right, left, last, first = np.arange(n), 2 * n + cols - 1 - np.arange(n), n + np.arange(cols), m - 1 - np.arange(cols)
    grid, base = np.zeros((n, cols + 2), int), (len(rings) - 1) * m
    grid[:, 0], grid[:, -1], grid[-1, 1:-1], grid[0, 1:-1] = base + right, base + left, base + last, base + first
    for i in range(1, n - 1):
        a, b = top[right[i]], top[left[i]]
        for j in range(1, cols + 1):
            k = j / (cols + 1)
            p = a + (b - a) * k
            grid[i, j] = len(v)
            v.append(at(p[0], p[1], rise + crown * 4 * k * (1 - k)))
    lid = [t for i in range(n - 1) for j in range(cols + 1) for a, b, c, d in [(grid[i, j], grid[i + 1, j], grid[i + 1, j + 1], grid[i, j + 1])] for t in ((a, b, c), (a, c, d))]
    floor = [t for i in range(n - 1) for a, b, c, d in [(right[i], left[i], left[i + 1], right[i + 1])] for t in ((a, b, c), (a, c, d))]
    for i, mids, way_ in ((n - 1, last, 1), (0, first, -1)):  # and the slivers between the ends' chords and their curves
        fan = [right[i], *mids, left[i]]
        floor += [(fan[0], fan[j + 1], fan[j])[::way_] for j in range(1, len(fan) - 1)]
    v = np.array(v)
    turn = lambda t, out: t if out > 0 else np.array(t)[:, ::-1].tolist()
    up = lambda t: sum(np.cross(v[b] - v[a], v[c] - v[a]) for a, b, c in t)
    sky = np.mean([at(p[0], p[1], rise + 0.2) - at(p[0], p[1], rise) for p in top], 0)
    lid = turn(lid, up(lid) @ sky)
    floor = turn(floor, -(up(floor) @ sky))
    mid = v[:m].mean(0)
    wall = f[: 2 * m]
    f = turn(f, sum(np.cross(v[b] - v[a], v[c] - v[a]) @ ((v[a] + v[b] + v[c]) / 3 - mid) for a, b, c in wall))
    return solid(v, np.array(f + lid + floor)), (v, np.array(f + lid))


def digits(F):
    """The fingers as lines through their joints. For loose points: (distance to the nearest finger's line, height over it
    towards the back of that finger, way along it from where the finger leaves the hand, way to its next joint)."""
    out = axes(F)[3]
    bones = []
    for name in FINGERS:
        m, way = F.b.data["m_L" + name].astype(float), -0.8 if name == "thumb" else -0.2
        for i in range(3):
            L = np.linalg.norm(m[i + 1] - m[i])
            d = (m[i + 1] - m[i]) / L
            up = np.array(THUMB) if name == "thumb" else out
            n = unit(up - (up @ d) * d)
            bones.append((dot(m[i], d), dot(m[i], n), dot(m[i], np.cross(d, n)), L, way, i))
            way += L

    def fn(*q):
        far, up, along, joint = [], [], [], []
        for d, n, s, L, way, i in bones:
            r, u, o = d(*q), n(*q), s(*q)
            far.append(cp.sqrt((r - cp.clip(r, 0, L)) ** 2 + u * u + o * o))
            up.append(u)
            along.append(r + way)
            joint.append(cp.abs(L - r) if i == 0 else cp.minimum(cp.abs(r), cp.abs(L - r)) if i == 1 else cp.abs(r))
        far = cp.stack(far)
        k = cp.exp((far.min(0) - far) / 0.05)
        k /= k.sum(0)
        mix = lambda a: (cp.stack(a) * k).sum(0)
        return far.min(0), mix(up), mix(along), mix(joint)

    return fn


def dye_hands(c, F, cloth="nylon", tips="leather"):
    """Dyes the hands of a suit (`suit.Cloth`) as a sewn glove: fabric on the back, `tips` over the palm and the inner half
    of every finger, a stitched seam between them down both sides of the fingers, creases at the inner joints, a padded
    heel and a patch between thumb and index finger."""
    wrist, knuckles, along, out = axes(F)
    t = dot(wrist, unit(F.fore.w + along))
    k = knuckles[1]
    near = lambda x, y, z: cp.sqrt((x - k[0]) ** 2 + (y - k[1]) ** 2 + (z - k[2]) ** 2) - 6.5
    glove = Field(lambda *q: cp.maximum(near(*q), -0.9 - t(*q)))
    c.paint(glove, cloth)
    high = dot((knuckles[0] + knuckles[-1]) / 2, out)
    finger = digits(F)

    def split(*q):
        """Below 0 on the inner side: under the level of the palm's edge, and under the middle of a finger."""
        far, up, way, _ = finger(*q)
        k = cp.clip(way / 0.35, 0, 1) * cp.clip((1.2 - far) / 0.3, 0, 1)
        return (high(*q) + 0.45) * (1 - k) + (up + 0.02) * k

    inner = Field(split)
    c.paint(glove & inner, tips)
    pitch = lambda x, y, z: z - 0.35 * y + 0.2 * x
    c.seam(inner, 0.085, 0.05, pitch, glove, 0.17, 0.125)

    def bent(*q):
        far, up, way, joint = finger(*q)
        return joint, cp.maximum(cp.maximum(up + 0.16, 0.1 - way), far - 1)

    fold = glove & Field(lambda *q: bent(*q)[1])
    c.seam(lambda *q: bent(*q)[0], 0.09, 0.05, None, fold)
    c.seam(lambda *q: bent(*q)[0] - 0.17, 0.06, 0.04, None, fold)
    pl = plane(palm(F))
    under = glove & Field(lambda *q: high(*q) + 0.75)
    c.panel(pl.poly([(-1.75, -0.15), (-0.35, -0.15), (-0.3, 1.45), (-1.35, 1.45)], 0.25) & under, 0.07, 0.12, 0.05, stitch=False)
    c.panel(pl.poly([(-1.75, -1.0), (1.35, -1.15), (1.3, -0.4), (-1.7, -0.35)], 0.2) & under, 0.07, 0.12, 0.05, stitch=False)
    return c


class Wrist:
    """The glove round the wrist as a smooth tube a little wider than the cloth: ways along `ax`, angles from the back of the
    hand. Rings that are turned on it have clean edges, whatever the coarse cloth below does."""

    def __init__(self, cloth, o, ax, out, t0=-1.95, t1=0.45, nt=25, ng=48, reach=2.6):
        self.o, self.ax, self.nt, self.ng, self.t0, self.dt = o, ax, nt, ng, t0, (t1 - t0) / (nt - 1)
        self.x = unit(out - (out @ ax) * ax)
        self.y = np.cross(ax, self.x)
        t, g, r = np.linspace(t0, t1, nt)[:, None, None], np.arange(ng)[None, :, None] * 2 * np.pi / ng, np.arange(0.3, reach, 0.01)
        q = o + ax * t[..., None] + (self.x * np.cos(g)[..., None] + self.y * np.sin(g)[..., None]) * r[None, None, :, None]
        out_ = cp.asnumpy(cloth(*cp.asarray(np.moveaxis(q, -1, 0), "f4")) > 0)
        h = np.where(out_.any(-1), r[out_.argmax(-1)], 2.0)
        from scipy.ndimage import gaussian_filter1d, maximum_filter1d

        h = gaussian_filter1d(maximum_filter1d(h, 3, 1, mode="wrap"), 1.3, axis=1, mode="wrap")
        self.h = gaussian_filter1d(h, 1.0, axis=0, mode="nearest")
        self.grid = cp.asarray(np.c_[self.h, self.h[:, :1]], "f4")

    def __call__(self, *q):
        """Height over the tube."""
        x, y, t = dot(self.o, self.x)(*q), dot(self.o, self.y)(*q), dot(self.o, self.ax)(*q)
        x, y, t = cp.broadcast_arrays(x, y, t)
        at = cp.stack([(t - self.t0) / self.dt, (cp.arctan2(y, x) / (2 * np.pi) % 1) * self.ng])
        return cp.sqrt(x * x + y * y) - nd.map_coordinates(self.grid, at, order=1, mode="nearest")

    def ring(self, profile, n=40):
        """A ring turned from a profile of (way, height over the tube), whose two ends lie in the cloth: (solid, its mesh
        without the side that nobody sees)."""
        m, v = len(profile), []
        for g in np.arange(n) * 2 * np.pi / n:
            for t, w in profile:
                h = nd.map_coordinates(self.grid, cp.asarray([[(t - self.t0) / self.dt], [g / (2 * np.pi) * self.ng]]), order=1, mode="nearest")
                v.append(self.o + self.ax * t + (self.x * np.cos(g) + self.y * np.sin(g)) * (float(h[0]) + w))
        v = np.array(v)
        quad = lambda i, j: [i * m + j, (i + 1) % n * m + j, (i + 1) % n * m + (j + 1) % m, i * m + (j + 1) % m]
        f = np.array([(a, b, c) for j in range(m) for i in range(n) for p, q, r, s in [quad(i, j)] for a, b, c in ((p, q, r), (p, r, s))])
        if np.einsum("ij,ij->", v[f[:, 0]], np.cross(v[f[:, 1]], v[f[:, 2]])) < 0:
            f = f[:, ::-1]
        return solid(v, f), (v, f[: -2 * n])


def gloves(B, F, pad="leather", hard="coat3", stud="metal", sleeve="rubber", trim=None, fine=False):
    """The pieces for SIDED: hand, cuff and finger_00 to finger_14, on body B with fit F. The names are materials: `pad`
    is the fingertips and the collar, `hard` the guards and plates, `stud` the bolts and the strap's slider, `trim` the
    inlay of the back plate. `fine`: slimmer, one long shell on each finger bone and no strap.

    Everything is measured from the cloth of the glove, not from the skin below it."""
    wrist, knuckles, ALONG, OUT = axes(F)
    soft = "rubber"

    def finger(name, k, bone):
        """One finger bone: soft folds over its joint and a moulded pad on its back; the last has a sewn cap instead."""

        def make(side):
            a, b = B.data["m_L" + name][k : k + 2].astype(float)  # joints of the flesh; the rig's thumb runs beside it
            L = np.linalg.norm(b - a)
            d = (b - a) / L
            out = np.array(THUMB) if name == "thumb" else OUT
            n = unit(out - (out @ d) * d)
            s = np.cross(d, n)
            tip, first = k == 2, k == 0
            c, e = (a + b) / 2, L / 2 + 0.85
            p = Part("finger", c - e, c + e, 0.02, {bone: 1}, density=1.15)
            skin = B.near(c - e, c + e).grow(CLOTH)
            run, up, over = dot(a, d), dot(a, n), dot(a, s)
            lo, hi = (0.40 if first else 0.17) * L, (0.93 if not tip else 0.70) * L

            # the finger as a smooth tube: height and both half widths at two stations, straight in between
            ends = [min(max(lo, 0.28 * L), 0.6 * L), min(hi, 0.8 * L)]
            tall = [np.clip(march(skin, a + d * t, n), 0.25, 0.7) for t in ends]
            wide = [[np.clip(march(skin, a + d * t, s * g), 0.27, 0.52) for t in ends] for g in (1, -1)]
            mean = float(np.mean(tall) + np.mean(wide)) / 2
            lerp = lambda v, t: float(v[0]) + float(v[1] - v[0]) * float(np.clip((t - ends[0]) / (ends[1] - ends[0]), -0.6, 1.6))

            def tube(t, u, w):
                """The point at t along the bone and u round it from its back, w off the cloth."""
                g = u / mean
                x, y = np.sin(g), np.cos(g)
                r = 1 / np.hypot(x / lerp(wide[0 if u >= 0 else 1], t), y / lerp(tall, t))
                return a + d * t + (s * x + n * y) * (r + w)

            # ---- soft folds over the joint, from seam to seam and from one bone to the next; the thumb's root is covered by the glove itself
            if not first and not (name == "thumb" and k == 1):
                prev = 3 * FINGERS.index(name) + k - 1
                p.weights = ["run", tuple(a.tolist()), tuple(d.tolist()), -0.2, 0.08, {f"Bone.{prev:03d}" if prev else "Bone": 1}, {bone: 1}]
                x0, x1, turns, high = -0.27, 0.15, 3, 0.055
                lift = lambda x: high * abs(np.sin(np.pi * turns * np.clip((x - x0) / (x1 - x0), 0, 1))) ** 0.7
                fade = lambda deg: np.clip((92 - abs(deg)) / 22, 0, 1) ** 0.5
                def folds(*q):
                    x, u, v = run(*q), up(*q), over(*q)
                    g = cp.degrees(cp.abs(cp.arctan2(v, u)))
                    h = high * cp.abs(cp.sin(np.pi * turns * cp.clip((x - x0) / (x1 - x0), 0, 1))) ** 0.7 * cp.clip((92 - g) / 22, 0, 1) ** 0.5 - 0.06 * (g > 91)
                    return cp.maximum(skin(*q) - h.astype("f4"), cp.maximum(x0 - x, x - x1))
                l = p.layer(Field(folds, c - e, c + e) - skin.grow(-0.08), soft, 0)
                xs, turnsdeg = np.linspace(x0, x1, 4 * turns + 1), np.array([-92, -86, -76, -50, -25, 0, 25, 50, 76, 86, 92.0])
                grid = []
                for x in xs:
                    ways = [np.sin(np.radians(deg)) * s + np.cos(np.radians(deg)) * n for deg in turnsdeg]
                    thick = np.array([march(skin, a + d * x, w) for w in ways])
                    thick = np.minimum(thick, 1.15 * np.median(thick))  # not into the web between two fingers
                    for deg, w, r in zip(turnsdeg, ways, thick):
                        rim = abs(deg) > 91 or x in (xs[0], xs[-1])
                        grid.append(a + d * x + w * (r + (-0.05 if rim else lift(x) * fade(deg))))
                v, m = np.array(grid), len(turnsdeg)
                t = np.array([q for i in range(len(xs) - 1) for j in range(m - 1) for o in [i * m + j] for q in ((o, o + 1, o + m + 1), (o, o + m + 1, o + m))])
                g = np.cross(v[t[:, 1]] - v[t[:, 0]], v[t[:, 2]] - v[t[:, 0]])
                l.shell = (v, t if (g * (v[t].mean(1) - a)).sum() > 0 else t[:, ::-1])
            if tip:  # a sewn cap with a rolled hem, a row of stitches behind it and a seam over the end of the finger
                edge = lambda *q: 0.2 * L - run(*q) - 0.12 * up(*q)
                near = lambda *q: cp.sqrt(up(*q) ** 2 + over(*q) ** 2) - 0.78  # the finger beside it is not its own
                l = p.layer((skin.grow(0.045) & Field(edge) & Field(near)) - skin.grow(-0.05), pad, 0.03)
                l.press(Field(lambda *q: cp.abs(edge(*q) + 0.05) - 0.03), -0.03, 0.04, detail=False)
                l.press(Field(lambda *q: cp.abs(edge(*q) + 0.12) - 0.012), 0.03, 0.03)
                dash = lambda *q: cp.abs((cp.arctan2(over(*q), up(*q)) * mean / 0.11) % 1 - 0.5) * 0.11 - 0.034
                l.press(Field(lambda *q: cp.maximum(cp.abs(edge(*q) + 0.18) - 0.013, dash(*q))), -0.02, 0.02)
                l.press(Field(lambda *q: cp.maximum(cp.abs(up(*q) + 0.02) - 0.014, edge(*q) + 0.12)), 0.035, 0.035)
                if not fine:
                    return p

            # ---- the pad: a stiff shell on a softer base that shows all round it
            most = 0.92 if fine else 1.02  # half its width, as an angle
            if first:  # the web between the fingers reaches up beside the pad: stay above it
                foot = max(march(skin, a + d * t + s * g * (lerp(row, t) + 0.1), n) for g, row in zip((1, -1), wide) for t in ends)
                most = float(np.clip(np.arccos(np.clip((foot - 0.05) / min(tall), 0, 1)), 0.6, most))
            shape = [(0, 0.42), (0.05, 0.68), (0.14, 0.88), (0.32, 1.0), (0.7, 0.95), (0.88, 0.78), (0.96, 0.58), (1, 0.36)] if not tip else [(0, 0.62), (0.12, 0.9), (0.45, 0.95), (0.8, 0.72), (1, 0.36)]
            row = lambda grow: [(lo - grow + (hi - lo + 2 * grow) * t, -(most * mean * w + grow), most * mean * w + grow) for t, w in shape]
            # as high as the cloth reaches below it
            proud = max(march(skin, a + d * t, unit(tube(t, u, 0) - a - d * t)) - np.linalg.norm(tube(t, u, 0) - a - d * t) for t, u0, u1 in row(0)[1:-1] for u in (u0, 0, u1))
            rise = 0.04 + float(np.clip(proud, 0, 0.07)) + (0.05 if tip else 0)
            if not fine:
                body, mesh = cushion(tube, row(0.045), rise, 0.05, -0.1, 1)
                l = p.layer(body, soft, 0)
                l.shell = mesh
            body, mesh = cushion(tube, row(-0.03 if not fine else 0.0), rise + 0.075, 0.075, -0.1 if fine else 0.0, 3)
            l = p.layer(body, hard, 0.02)
            l.shell = mesh
            if not fine:  # a groove across it, where it gives
                l.press(Field(lambda *q: cp.abs(run(*q) - lo - 0.3 * (hi - lo) - 0.25 * cp.abs(over(*q))) - 0.018), 0.035, 0.03)
            return p

        return make

    fr = palm(F)
    pl = plane(fr)
    line = np.array([(1.62, -1.02), (0.6, -1.33), (-0.48, -1.22), (-1.52, -0.86)])  # the knuckles: across, along

    def hand(side):
        p = Part("hand", (18.0, -6, 4.3), (24, 3.2, 12), 0.03, {"hand_L": 1}, density=1.15)
        skin = B.near(p.lo, p.hi).grow(CLOTH)
        flesh = lambda v, u: march(skin, fr.point(v, u, -0.9), OUT, 2.0) - 0.9

        # ---- back: one moulded plate over a smooth dome, on a soft base, with an inlay and two slots
        terms = lambda v, u: np.array([1, v, u, v * v, v * u, u * u])
        shape = [(-0.62, 0.62), (-0.5, 0.86), (-0.1, 0.98), (0.45, 0.84), (0.85, 0.62), (1.02, 0.4)]
        if fine:
            shape = [(-0.66, 0.5), (-0.52, 0.78), (-0.1, 0.86), (0.5, 0.6), (1.0, 0.3), (1.2, 0.1)]
        spots = [(-0.2 + k * w, u) for u, w in shape for k in (-1, -0.5, 0, 0.5, 1)]
        h = np.array([flesh(*q) for q in spots])
        fit = np.linalg.lstsq(np.array([terms(*q) for q in spots]), h, rcond=None)[0]
        fit[0] += float(np.percentile(h - np.array([terms(*q) for q in spots]) @ fit, 90)) + 0.02
        dome = lambda u, v, w: fr.point(v, u, float(terms(v, u) @ fit) + w)
        sunk = lambda u, v: min(flesh(v, u) - float(terms(v, u) @ fit) - 0.06, -0.06)  # its wall ends in the cloth
        rows_ = lambda grow: [(u + grow * (1 if i == len(shape) - 1 else -1 if i == 0 else 0), -0.2 - w - grow, -0.2 + w + grow) for i, (u, w) in enumerate(shape)]
        body, mesh = cushion(dome, rows_(0.07), 0.05, 0.05, sunk, 1)
        p.layer(body, soft, 0).shell = mesh
        body, mesh = cushion(dome, rows_(0.0), 0.15, 0.11, 0.0, 4, 0.03)
        l = p.layer(body, hard, 0.02)
        l.shell = mesh
        inlay = pl.poly([(-0.62, -0.34), (0.22, -0.34), (0.34, 0.02), (0.2, 0.34), (-0.6, 0.34), (-0.74, 0.02)], 0.08)
        if fine:
            inlay = pl.poly([(-0.52, -0.3), (0.12, -0.3), (0.06, 0.4), (-0.2, 0.85), (-0.46, 0.4)], 0.05)
        l.press(inlay, 0.045, 0.035, **({"paint": trim} if trim else {}))
        if not fine:
            for v in (-0.42, 0.02):
                l.press(pl.rect((v, 0.58), 0.14, 0.045, 0.04), 0.1, 0.03, paint="void")

        # ---- knuckles: one moulded guard with a hump over each joint, whose round ends bend down the sides of the hand
        way = np.poly1d(np.polyfit(line[:, 0], line[:, 1], 2))
        vs = np.linspace(line[-1, 0], line[0, 0], 49)  # from the little finger to the index finger
        walk = np.r_[0, np.cumsum(np.hypot(np.diff(vs), np.diff(way(vs))))]
        full, joints = walk[-1], np.interp(line[:, 0], vs, walk)
        raw = np.array([max(flesh(v, way(v) + u) for u in (-0.14, 0, 0.14)) for v in vs])
        kernel = np.exp(-((np.arange(-6, 7) / 3.0) ** 2))
        ridge = np.convolve(np.pad(np.maximum(raw, np.r_[raw[1:], raw[-1]]), 6, mode="edge"), kernel / kernel.sum(), "valid") + 0.01
        level = lambda k: float(np.interp(k, walk, ridge))
        fall = np.mean([(flesh(v, way(v) - 0.3) + flesh(v, way(v) + 0.3)) / 2 - flesh(v, way(v)) for v in line[:, 0]]) / 0.09
        fall = float(np.clip(fall, -1.2, 0))
        lobe = lambda k: float(np.exp(-((np.abs(joints - k).min() / 0.33) ** 2)))
        past, deep = 0.52, 0.45  # how far the ends go on; the depth of the line they bend round
        flat = lambda a, b: fr.point(a, b, 0) - fr.point(0, 0, 0)

        def spot(k, u):
            """For a point k along the guard and u from its middle: where to measure from, the way out, and the level there."""
            on = float(np.clip(k, 0, full))
            v = float(np.interp(on, walk, vs))
            tan = unit([1, way.deriv()(v)])
            foot = fr.point(v - tan[1] * u, way(v) + tan[0] * u, 0)
            if on == k:
                slope = (level(k + 0.08) - level(k - 0.08)) / 0.16
                return foot + OUT * (level(k) - deep), OUT, deep, unit(OUT - slope * flat(*tan))
            g = (k - on) / 0.5
            d = OUT * np.cos(g) + flat(*tan) * np.sin(g)
            return foot + OUT * (level(on) - deep), d, None, d

        turns = np.linspace(0, past, 8)
        bend = {}
        for side_, start in ((-1, 0), (1, full)):
            r = [deep]
            for k in turns[1:]:
                r.append(max(march(skin, *spot(start + side_ * k, u)[:2]) for u in (-0.14, 0, 0.14)) + 0.01)
            r = np.clip(r, 0.25, 0.75)
            bend[side_] = np.r_[r[0], (r[:-2] + 2 * r[1:-1] + r[2:]) / 4, r[-1]]

        def bar(k, u, w):
            o, d, r, n = spot(k, u)
            if r is None:
                r = float(np.interp(max(-k, k - full), turns, bend[1 if k > 0 else -1]))
            hump = (0.16 if fine else 0.2) * lobe(k) * max(1 - (u / 0.6) ** 2, 0) * float(w > 0)
            return o + d * (r + fall * u * u) + n * (w + hump)

        def lies(k, u):
            """How far below the guard the cloth is."""
            o, d, r, _ = spot(k, u)
            r = float(np.interp(max(-k, k - full), turns, bend[1 if k > 0 else -1])) if r is None else r
            return float(np.clip(march(skin, o, d) - r - fall * u * u - 0.06, -0.35, -0.06))

        more = past * np.array([0.25, 0.5, 0.72, 0.9, 1.0])
        z = np.r_[full + more[::-1], np.concatenate([np.linspace(joints[i], joints[i + 1], 5)[: 5 if i == 2 else 4] for i in range(3)]), -more]
        end = lambda k: max(k - full, -k, 0) / past
        half = lambda k: ((0.2 + 0.22 * lobe(k)) if end(k) == 0 else 0.42 * max(1 - end(k) ** 2.2, 0.08) ** 0.5) * (0.85 if fine else 1)
        for grow, rise, foot, mat, cols in ((0.055, 0.05, lies, soft, 1), (0.0, 0.12, 0.0, hard, 3)):
            r = [(full / 2 + (k - full / 2) * (1 + grow / (full / 2 + past)), -half(k) - grow, half(k) + grow) for k in z]
            body, mesh = cushion(bar, r, rise, 0.05 if cols == 1 else 0.08, foot, cols)
            l = p.layer(body, mat, 0 if cols == 1 else 0.02)
            l.shell = mesh
        for i in range(3):  # a groove between two humps
            v = (line[i, 0] + line[i + 1, 0]) / 2
            u, tan = way(v), unit([1, way.deriv()(v)])
            l.press(pl.line([(v + 0.6 * tan[1], u - 0.6 * tan[0]), (v - 0.6 * tan[1], u + 0.6 * tan[0])], 0.022), 0.04, 0.03)

        # ---- collar: the glove's end, square to the wrist and close to it, with a rolled binding and its strap
        ax = unit(F.fore.w + ALONG)
        t = dot(wrist, ax)
        between = lambda a, b: Field(lambda *q: cp.maximum(a - t(*q), t(*q) - b))
        tube = Wrist(skin, wrist, ax, OUT)
        around = lambda pitch: lambda *q: cp.abs((cp.arctan2(dot(wrist, tube.y)(*q), dot(wrist, tube.x)(*q)) * 1.45 / pitch) % 1 - 0.5) * pitch
        body, mesh = tube.ring([(-0.74, -0.12), (-0.75, 0.1), (-0.71, 0.14), (-0.64, 0.14), (-0.59, 0.09), (-0.04, 0.08), (0.02, 0.085), (0.05, 0.125), (0.1, 0.145), (0.15, 0.125), (0.18, 0.07), (0.18, -0.12)])
        l = p.layer(body, pad, 0)
        l.shell = mesh
        l.press(Field(lambda *q: cp.maximum(cp.abs(t(*q) + 0.04) - 0.013, around(0.13)(*q) - 0.042)), -0.02, 0.02)  # its stitches
        # behind it the sleeve goes on as a round end that turns with the hand: a bent wrist opens on cloth, not on a flat disc
        p.layer(Field(lambda *q: tube(*q) - 0.03 + 0.75 * cp.clip((-0.6 - t(*q)) / 1.25, 0, 2) ** 2, p.lo, p.hi) & between(-1.9, -0.5), sleeve, 0.05)
        if fine:  # a narrow polished band in place of the strap
            body, mesh = tube.ring([(-0.45, 0.0), (-0.45, 0.1), (-0.42, 0.14), (-0.2, 0.14), (-0.17, 0.1), (-0.17, 0.0)])
            p.layer(body, trim or stud, 0).shell = mesh
            return p
        body, mesh = tube.ring([(-0.54, 0.0), (-0.54, 0.125), (-0.52, 0.145), (-0.14, 0.145), (-0.12, 0.125), (-0.12, 0.0)])
        l = p.layer(body, "nylon", 0)
        l.shell = mesh
        for a in (-0.47, -0.19):
            l.press(Field(lambda *q, a=a: cp.maximum(cp.abs(t(*q) - a) - 0.012, around(0.12)(*q) - 0.04)), 0.03, 0.03)
        # the strap's end on the back of the wrist: a metal slider and a rubber pull tab
        q = wrist - ax * 0.33
        o = tube.x
        tab = plane(Frame(q + o * march(skin, q, o, 2.5), o, -ax), 0.8)
        over = Field(tube, p.lo, p.hi)
        f = tab.poly([(-0.1, -0.17), (0.66, -0.17), (0.78, -0.07), (0.78, 0.07), (0.66, 0.17), (-0.1, 0.17)])
        l = p.layer((over.grow(0.21) & f) - over.grow(0.1), "rubber", 0.025)
        for x in (0.42, 0.53, 0.64):
            l.press(tab.rect((x, 0), 0.025, 0.2, 0.02), 0.04, 0.03, detail=False)
        l = p.layer((over.grow(0.25) & tab.rect((-0.16, 0), 0.17, 0.27, 0.06)) - over.grow(0.1), stud, 0.025)
        l.press(tab.rect((-0.16, 0), 0.06, 0.17, 0.03), 0.1, 0.03, paint="void")
        return p

    def cuff(side):
        """Pleated sleeve from inside the bracer's ring to the glove. It bends with the wrist, but only below the bracer's
        hem, and gets narrower there, so that no pleat comes out through the plate."""
        a = F.fore
        p = Part("cuff", (17.2, -3.8, 7.6), (23.8, 3.2, 13), 0.03, ["run", tuple(a.a.tolist()), tuple(a.w.tolist()), 9.4, 11.0, {"forearm_L": 1}, {"hand_L": 1}])
        skin, t = B.near(p.lo, p.hi), a.along()
        way = [7.9, 8.5, 9.4, 10.6] if fine else [7.9, 8.5, 9.2, 9.6, 9.9, 10.6]  # the slim kits take theirs in themselves
        out = cp.asarray([0.12, 0.28, 0.28, 0.06] if fine else [0.12, 0.2, 0.2, 0.3, 0.3, 0.06], "f4")
        full = lambda *q: cp.interp(t(*q).ravel(), cp.asarray(way, "f4"), out).reshape(t(*q).shape).astype("f4")
        l = p.layer(Field(lambda *q: skin(*q) - full(*q), p.lo, p.hi) & a.between(7.7, 10.7), sleeve, 0.05)
        l.press(Field(lambda *q: 0.055 - cp.abs(((t(*q) - 8.75) / 0.4) % 1 - 0.5) * 0.4), 0.12 if fine else 0.1, 0.14, detail=False)
        return p

    pieces = {"hand": hand, "cuff": cuff}
    for k, name in enumerate(FINGERS):
        for j in range(3):
            if name != "thumb" or j:
                pieces[f"finger_{3 * k + j:02d}"] = finger(name, j, f"Bone.{3 * k + j:03d}" if k + j else "Bone")
    return pieces
