"""suit.py <kit> [size]: the garment under the armour, one skinned mesh over the whole figure with a baked atlas.

The mesh follows the mannequin's own edge loops, so every suit of either sex has the same vertices and the same
texture layout. A kit describes its suit with a Cloth: padded panels, seams, ribs and folds as heights over the
smoothed body. Writes $TMPDIR/oven/<kit>/suit_mesh.npz and suit_maps.npz.
"""

import importlib
import os
import sys
import time
from pathlib import Path

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd

import oven
from body import STEP, Body
from oven import OUT, SLOTS, Piece, openness, pad, raster
from rig import Rig
from sculpt import Field, g32

GROW = 0.2  # how far the garment lies off the skin
SOFT = 0.45


# ---- cloth detail ------------------------------------------------------------------------------------------

def ramp(d, wall):
    """1 inside a field, 0 outside, smooth over wall."""
    k = cp.clip(0.5 - d / wall, 0, 1)
    return k * k * (3 - 2 * k)


def noise(x, y, z, seed=0):
    """Smooth value noise in -1..1 (GPU)."""
    out = 0
    xi, yi, zi = (cp.floor(a) for a in (x, y, z))
    fx, fy, fz = (a - b for a, b in ((x, xi), (y, yi), (z, zi)))
    fx, fy, fz = (a * a * a * (a * (a * 6 - 15) + 10) for a in (fx, fy, fz))
    xi, yi, zi = (a.astype("i4") for a in (xi, yi, zi))
    for i in (0, 1):
        for j in (0, 1):
            for k in (0, 1):
                h = ((xi + i).astype("u4") * 374761393 + (yi + j).astype("u4") * 668265263 + (zi + k).astype("u4") * 2147483647 + seed * 1274126177 % 0xFFFFFFFF) & 0xFFFFFFFF
                h = h.astype("u4")
                h = (h ^ (h >> 13)) * cp.uint32(1274126177)
                h = h ^ (h >> 16)
                v = (h & 0xFFFF).astype("f4") / 32767.5 - 1
                out = out + v * (fx if i else 1 - fx) * (fy if j else 1 - fy) * (fz if k else 1 - fz)
    return out


class Cloth:
    """Heights (units off the smoothed body) and materials, as a list of operations on loose points."""

    def __init__(self, mat="suit"):
        self.mat, self.ops, self.shapes = mat, [], []

    def bulk(self, field, lift, wall=1.0):
        """Thicker cloth inside a field; also moves the mesh."""
        self.shapes.append(lambda p, h: h + ramp(field(*p), wall) * lift)
        return self

    def panel(self, field, lift=0.08, wall=0.2, pillow=0.0, mat=None, reach=0.8, stitch=True, smooth=0.0):
        """A sewn-on panel: a rolled edge that presses into the cloth below, a row of stitches, optional padding.

        smooth takes that share of the creases below out of it.
        """

        def op(p, h, m):
            d = field(*p)
            h = h * (1 - smooth * ramp(d + 0.3, 0.6)) + ramp(d, wall) * lift - 0.6 * lift * cp.exp(-(((d - 0.55 * wall) / 0.055) ** 2))
            if pillow:
                h = h + pillow * (1 - cp.exp(cp.minimum(d + 0.24, 0) / reach))
            if stitch:
                s = (p[0] + 1.3 * p[1] + 0.8 * p[2]) / 0.2
                s = cp.abs(s - cp.floor(s) - 0.5)
                h = h - 0.035 * cp.exp(-(((d + 0.24) / 0.05) ** 2)) + 0.03 * ramp(cp.maximum(cp.abs(d + 0.24) - 0.022, (s - 0.32) * 0.2), 0.03)
            if mat:
                m = cp.where(d < 0.03, SLOTS.index(mat), m)
            return h, m

        self.ops.append(op)
        return self

    def seam(self, line, depth=0.07, width=0.045, along=None, within=None, pitch=0.2, off=0.13):
        """A sewn joint along a line field (its distance), with stitches beside it when along is given."""

        def op(p, h, m):
            d = cp.abs(line(*p))
            if within is not None:
                d = cp.maximum(d, within(*p))
            h = h - depth * cp.exp(-((d / width) ** 2)) + depth * 0.45 * cp.exp(-(((d - 2.4 * width) / (1.6 * width)) ** 2))
            if along is not None:
                s = along(*p) / pitch
                s = cp.abs(s - cp.floor(s) - 0.5)
                h = h + 0.03 * ramp(cp.maximum(cp.abs(d - off) - 0.022, (s - 0.32) * pitch), 0.03)
            return h, m

        self.ops.append(op)
        return self

    def piping(self, line, within=None, r=0.05, lift=0.085, mat="nylon"):
        """A thin round cord sewn into a seam: along a line field, or along the outline of a filled one."""

        def op(p, h, m):
            d = cp.abs(line(*p))
            if within is not None:
                d = cp.maximum(d, within(*p))
            h = h - 0.06 * cp.exp(-(((d - r - 0.05) / 0.045) ** 2)) + lift * cp.sqrt(cp.maximum(1 - (d / r) ** 2, 0))
            return h, cp.where(d < r * 1.1, SLOTS.index(mat), m)

        self.ops.append(op)
        return self

    def pebble(self, field, chart, pitch=0.24, depth=0.035):
        """Rows of small round dimples, every second row shifted by half."""

        def op(p, h, m):
            u, v = chart.fn(*p)
            b = v / (pitch * 0.866)
            row = cp.floor(b)
            a = u / pitch + 0.5 * (row % 2)
            q = cp.sqrt((a - cp.floor(a) - 0.5) ** 2 + ((b - row - 0.5) * 0.866) ** 2)
            return h - ramp(field(*p) + 0.05, 0.1) * depth * ramp((q - 0.3) * pitch, 0.06), m

        self.ops.append(op)
        return self

    def ribs(self, field, coord, pitch=0.5, depth=0.12, fade=0.35, sharp=0.6, mat=None, smooth=0.85):
        """Bellows or pleats: rounded ridges with narrow valleys at every pitch of a coordinate; smooth as in panel."""

        def op(p, h, m):
            d = field(*p)
            k = ramp(d + fade / 2, fade)
            s = coord(*p) / pitch
            s = cp.abs(s - cp.floor(s) - 0.5) * 2  # 1 in the valley
            r = 1 - s ** (1 / max(1e-3, 1 - sharp) + 0.5)
            h = h * (1 - smooth * k) + k * depth * (r - 0.35)
            if mat:
                m = cp.where(d < 0, SLOTS.index(mat), m)
            return h, m

        self.ops.append(op)
        return self

    def quilt(self, field, chart, pitch=0.9, depth=0.08, fade=0.3, turn=45, mat=None):
        """Padded diamonds with stitched grooves."""
        c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))

        def op(p, h, m):
            d = field(*p)
            u, v = chart.fn(*p)
            a, b = (u * c + v * s) / pitch, (v * c - u * s) / pitch
            a, b = (cp.abs(q - cp.floor(q) - 0.5) * 2 for q in (a, b))
            g = cp.maximum((1 - a**6) * (1 - b**6), 0)
            h = h + ramp(d + fade / 2, fade) * depth * (g**0.5 - 0.6)
            if mat:
                m = cp.where(d < 0, SLOTS.index(mat), m)
            return h, m

        self.ops.append(op)
        return self

    def folds(self, field, coord, amp=0.12, across=0.9, fade=1.0, seed=1, slope=0.35, warp=0.5, long=0.16):
        """Creases of bunched cloth: two families of long rounded ridges that cross in flat diamonds.

        coord gives (distance across the folds, two coordinates along them).
        """

        def op(p, h, m):
            a, b, c = coord(*p)
            w = noise(a * 0.4, b * 0.35, c * 0.35, seed + 7) * warp
            best = 0
            for i, (k, f, g) in enumerate(((slope, 1.0, 1.0), (-slope, 0.85, 0.9), (0.0, 1.9, 0.4))):
                n = noise((a + k * b + 0.6 * k * c) * f / across + w, b * long + 31 * i, c * long + 17 * i, seed + i)
                r = g * cp.maximum(1 - cp.sqrt(n * n * 2.2 + 0.03), 0) ** 1.5
                best = r if i == 0 else (cp.maximum(best, r) + 0.25 * cp.minimum(best, r) if i == 1 else best + r * 0.6)
            strength = 0.75 + 0.5 * noise(a * 0.25, b * 0.25, c * 0.25, seed + 3)
            return h + ramp(field(*p) + fade / 2, fade) * amp * strength * (best * 1.5 - 0.6), m

        self.ops.append(op)
        return self

    def paint(self, field, mat):
        self.ops.append(lambda p, h, m: (h, cp.where(field(*p) < 0, SLOTS.index(mat), m)))
        return self

    def shape(self, p):
        h = cp.zeros(p[0].shape, "f4")
        for f in self.shapes:
            h = f(p, h)
        return h

    def __call__(self, p):
        h, m = cp.zeros(p[0].shape, "f4"), cp.full(p[0].shape, SLOTS.index(self.mat), "u1")
        for f in self.ops:
            h, m = f(p, h, m)
        return h, m.astype("u1")


def both(field):
    """A field authored on the left, on both sides."""
    return Field(lambda x, y, z: field(cp.abs(x), y, z))


def around(limb, t0, t1):
    return limb.between(t0, t1)


def inside(limb, r, t0, t1):
    """Within r of a limb's line, between two stations."""

    def fn(*p):
        t, f, o = limb._polar(*p)
        return cp.maximum(cp.sqrt(f * f + o * o) - r, cp.maximum(t0 - t, t - t1))

    return Field(fn)


# ---- mesh --------------------------------------------------------------------------------------------------

class Loops:
    """Left half of the mannequin's quads below the chin and above the ankles, subdivided once except the hands."""

    def __init__(self, body):
        z = body.data
        v, lv, ls, uv = z["v0"], z["lv0"], z["ls0"], z["uv0"]
        start = np.r_[0, np.cumsum(ls)]
        c = np.array([v[lv[a:b]].mean(0) for a, b in zip(start[:-1], start[1:])])
        tile = np.array([np.floor(uv[a:b].mean(0)) for a, b in zip(start[:-1], start[1:])]).astype(int)
        w = z["w0"]
        left = tile[:, 1] >= 2
        head = (tile[:, 0] == 0) & (tile[:, 1] == 2)
        neck = head & (c[:, 2] < 32.0) & ~((c[:, 1] < -3.9) & (c[:, 2] > 30.6))
        inner = (tile[:, 0] == 1) & (tile[:, 1] == 2)  # mouth
        keep = left & (~head | neck) & (tile[:, 0] != 4) & ~inner
        keep &= ~((tile[:, 0] == 0) & (tile[:, 1] == 2) & ~neck)
        names = Rig().names
        grip = w[:, [i for i, n in enumerate(names) if n.startswith("Bone") or n in ("hand_L", "bip01 r hand")]].sum(1)
        hand = keep & (np.array([grip[lv[a:b]].mean() for a, b in zip(start[:-1], start[1:])]) > 0.6)
        points, weights, uvs, ukey = [], [], [], {}
        pid = {}

        def point(key, ids):
            if key not in pid:
                pid[key] = len(points)
                points.append(v[list(ids)].mean(0))
                weights.append(w[list(ids)].mean(0))
            return pid[key]

        def corner(pt, t):
            k = (pt, round(t[0] * 8192), round(t[1] * 8192))
            if k not in ukey:
                ukey[k] = len(uvs)
                uvs.append((pt, *t))
            return ukey[k]

        cut = set()
        for f in np.nonzero(keep & ~hand)[0]:
            q = lv[start[f] : start[f + 1]]
            cut |= {(min(a, b), max(a, b)) for a, b in zip(q, np.roll(q, -1))}
        tris, coarse = [], []
        for f in np.nonzero(keep)[0]:
            q, t = lv[start[f] : start[f + 1]], uv[start[f] : start[f + 1]]
            n = len(q)
            cs = [corner(point((a,), (a,)), t[i]) for i, a in enumerate(q)]
            es = []
            for i in range(n):
                a, b = int(q[i]), int(q[(i + 1) % n])
                e = (min(a, b), max(a, b))
                es.append(corner(point(e, e), (t[i] + t[(i + 1) % n]) / 2) if e in cut else None)
            if hand[f]:
                ring = [x for pair in zip(cs, es) for x in pair if x is not None]
                tris += [(ring[0], ring[i], ring[i + 1]) for i in range(1, len(ring) - 1)]
            else:
                m = corner(point(("f", int(f)), q), t.mean(0))
                for i in range(n):
                    a, b, c_, d = cs[i], es[i], m, es[i - 1]
                    # split along the shorter diagonal
                    pa, pb, pc, pd = (points[uvs[k][0]] for k in (a, b, c_, d))
                    if np.linalg.norm(pa - pc) <= np.linalg.norm(pb - pd):
                        tris += [(a, b, c_), (a, c_, d)]
                    else:
                        tris += [(a, b, d), (b, c_, d)]
        uvs = np.array(uvs)
        self.points, self.weights = np.array(points), np.array(weights)
        self.at, self.uv = uvs[:, 0].astype(int), uvs[:, 1:]  # corner -> point, texture coordinates
        self.tris = np.array(tris)
        self.points[np.abs(self.points[:, 0]) < 0.05, 0] = 0
        self.centre = self.points[:, 0] == 0

    def layout(self, size):
        """Texture coordinates with every island scaled to true size and packed."""
        f, uv = self.tris, self.uv
        g = oven.groups(len(uv), np.r_[f[:, 0], f[:, 1]], np.r_[f[:, 1], f[:, 2]])
        p = self.points[self.at]
        real = np.linalg.norm(np.cross(p[f[:, 1]] - p[f[:, 0]], p[f[:, 2]] - p[f[:, 0]]), axis=1)
        d, e = uv[f[:, 1]] - uv[f[:, 0]], uv[f[:, 2]] - uv[f[:, 0]]
        flat = np.abs(d[:, 0] * e[:, 1] - d[:, 1] * e[:, 0])
        k = np.sqrt(np.bincount(g[f[:, 0]], real) / np.maximum(np.bincount(g[f[:, 0]], flat), 1e-12))
        piece = Piece("suit", "", None, v=p, f=f, uv=uv * k[g][:, None], n=p, t=p)
        scale = oven.pack([piece], size)
        return piece.uv, scale


def gradient(grid, lo, p):
    q = ((p - g32(lo)) / STEP).T
    e = 0.6
    n = cp.stack([nd.map_coordinates(grid, q + e * d[:, None], order=3, mode="nearest", prefilter=False)
                  - nd.map_coordinates(grid, q - e * d[:, None], order=3, mode="nearest", prefilter=False) for d in cp.eye(3, dtype="f4")], 1)
    return n / cp.maximum(cp.linalg.norm(n, axis=1, keepdims=True), 1e-9)


def settle(grid, lo, p, level, rounds=5):
    """Slide points onto a level of a distance grid."""
    for _ in range(rounds):
        d = nd.map_coordinates(grid, ((p - g32(lo)) / STEP).T, order=1, mode="nearest") - level
        p = p - gradient(grid, lo, p) * d[:, None] * 0.9
    return p


def axes():
    n = np.ceil((oven.HI - oven.LO) / oven.STEP).astype(int) + 1
    return [cp.arange(m, dtype="f4").reshape([-1 if i == j else 1 for i in range(3)]) * oven.STEP + float(l) for j, (m, l) in enumerate(zip(n, oven.LO))]


def run(kit, size=2048):
    t0 = time.time()
    module = importlib.import_module(kit)
    body = module.B
    cloth = module.suit()
    loops = Loops(body)
    ref = loops if body.sex == "male" else Loops(Body("male"))
    uv, density = ref.layout(size)
    print(f"{len(loops.points)} points, {len(loops.tris)} triangles a side, {density:.1f} texels per unit, {time.time() - t0:.0f}s", flush=True)
    # the smoothed body, then the garment's own shape on top; hands keep the exact skin
    names = module.R.names
    hand = loops.weights[:, [i for i, n in enumerate(names) if n.startswith("Bone") or n in ("hand_L", "bip01 r hand")]].sum(1)
    grid, lo = body.level(SOFT), body.lo
    p0 = cp.asarray(loops.points, "f4")
    p = settle(grid, lo, p0, GROW)
    n = gradient(grid, lo, p)
    p = p + n * cloth.shape(tuple(p.T))[:, None]
    skin = loops.points.copy()
    tri = loops.at[loops.tris]
    vn = np.zeros_like(skin)
    fn, area, ang = oven.corner_normals(skin, tri)
    np.add.at(vn, tri.ravel(), (fn[:, None] * (area[:, None] * ang)[:, :, None]).reshape(-1, 3))
    vn /= np.maximum(np.linalg.norm(vn, axis=1, keepdims=True), 1e-9)
    k = np.clip(hand * 1.6 - 0.3, 0, 1)[:, None]
    pts = cp.asnumpy(p) * (1 - k) + (skin + vn * 0.07) * k
    # above the throat the neck runs on as a plain tube, so that no helmet has to make room for a chin
    x, y = pts[:, 0], pts[:, 1] + 0.15
    over = np.maximum(np.hypot(x, y) - 2.3, 0) * np.clip((pts[:, 2] - 29.1) / 0.5, 0, 1) * (np.abs(pts[:, 0]) < 4.5)
    keep = 1 - over / np.maximum(np.hypot(x, y), 1e-6)
    pts[:, 0], pts[:, 1], pts[:, 2] = x * keep, y * keep - 0.15, pts[:, 2] + 0.8 * over
    pts[loops.centre, 0] = 0
    # normals of the moved mesh, mirrored across the middle
    fn, area, ang = oven.corner_normals(pts, tri)
    vn = np.zeros_like(pts)
    np.add.at(vn, tri.ravel(), (fn[:, None] * (area[:, None] * ang)[:, :, None]).reshape(-1, 3))
    vn[loops.centre, 0] = 0
    vn /= np.maximum(np.linalg.norm(vn, axis=1, keepdims=True), 1e-9)
    V, N = pts[loops.at], vn[loops.at]
    piece = Piece("suit", "L", None, v=V, f=loops.tris, uv=uv, n=N)
    piece.t = oven.tangents(V, loops.tris, uv, N)
    oven.levels(piece, (0.3, 0.11))
    # texels
    spot = np.empty((0, 3), "f4")
    where, bary = np.full((size, size), -1, np.int64), np.zeros((size, size, 3))
    raster(uv, loops.tris, size, where, bary)
    y, x = np.nonzero(where >= 0)
    f, b = loops.tris[where[y, x]], bary[y, x][:, :, None]
    P, Nt, T = ((a[f] * b).sum(1) for a in (V, N, piece.t[:, :3]))
    B = ((np.cross(N, piece.t[:, :3]) * piece.t[:, 3:])[f] * b).sum(1)
    soft = (k[loops.at][f] * b).sum(1)[:, 0]
    unit = lambda a: a / np.maximum(np.linalg.norm(a, axis=1, keepdims=True), 1e-9)
    Nt, T, B = unit(Nt), unit(T), unit(B)
    maps = {"normal": np.zeros((size, size, 2), "f4"), "ao": np.ones((size, size), "f4"), "edge": np.zeros((size, size), "f4"),
            "bulge": np.zeros((size, size), "f4"), "slot": np.zeros((size, size), "u1"), "seam": np.zeros((size, size), "u1"), "mask": np.zeros((size, size), bool), "height": np.zeros((size, size), "f4")}
    # the figure's own shade only; each armour group adds its share when the outfit is put together
    whole = cp.ascontiguousarray(body.field(GROW - 0.1, SOFT)(*axes()))
    for i in range(0, len(y), 500000):
        s = slice(i, i + 500000)
        p, nt, t, bt = (cp.asarray(a[s], "f4") for a in (P, Nt, T, B))
        kh = cp.asarray(soft[s], "f4")[:, None]
        # true surface normal: the smooth body's, tilted by the garment's shape and detail
        q = settle(grid, lo, p, GROW)
        base = gradient(grid, lo, q)
        base = base * (1 - kh) + nt * kh
        base /= cp.linalg.norm(base, axis=1, keepdims=True)
        side = t - base * (t * base).sum(1, keepdims=True)
        side /= cp.linalg.norm(side, axis=1, keepdims=True)
        up = cp.cross(base, side)
        e = 0.018
        full = lambda a: cloth(tuple(a.T))[0] + cloth.shape(tuple(a.T))
        h, m = cloth(tuple(q.T))
        gu = (full(q + side * e) - full(q - side * e)) / (2 * e)
        gv = (full(q + up * e) - full(q - up * e)) / (2 * e)
        steep = cp.sqrt(gu * gu + gv * gv)
        lim = cp.minimum(1, 2.2 / cp.maximum(steep, 1e-6))
        wn = base - side * (gu * lim)[:, None] - up * (gv * lim)[:, None]
        wn /= cp.linalg.norm(wn, axis=1, keepdims=True)
        c = np.linalg.solve(np.stack([T[s], B[s], Nt[s]], 2), cp.asnumpy(wn)[:, :, None])[:, :, 0]
        c[:, 2] = np.maximum(c[:, 2], 0.12)
        c /= np.linalg.norm(c, axis=1, keepdims=True)
        maps["normal"][y[s], x[s]] = c[:, :2]
        maps["height"][y[s], x[s]] = cp.asnumpy(h)
        assert bool(cp.isfinite(h).all()), "a cloth height is not a number"
        maps["slot"][y[s], x[s]] = cp.asnumpy(m)
        spot = np.r_[spot, cp.asnumpy(q)]
        start = cp.asnumpy(p + nt * 0.16)
        maps["ao"][y[s], x[s]] = openness(start, cp.asnumpy(base), whole)
    slot = maps["slot"][y, x]
    near = oven.borders(slot, y, x, where.shape)
    step = oven.strides(V, loops.tris, uv, size)[where[y[near], x[near]]]
    maps["seam"][y, x] = oven.shares(slot, near, step, lambda off: cp.asnumpy(cloth(tuple(cp.asarray((spot[near] + off).T, "f4")))[1]))
    maps["slot"][y, x] = slot
    maps["mask"][y, x] = True
    pad(maps)
    # hollows and ridges from the height itself
    h = cp.asarray(maps["height"])
    for key, r, gain in (("edge", 0.06, 14.0), ("bulge", 0.25, 5.0)):
        maps[key] = cp.asnumpy((h - nd.gaussian_filter(h, r * density)) * gain)
    maps["ao"] *= np.clip(1 + np.minimum(maps["bulge"], 0) * 0.55 + np.minimum(maps["edge"], 0) * 0.3, 0.25, 1)
    folder = OUT / kit
    np.savez_compressed(folder / "suit_maps.npz", **maps)
    print(f"baked, {time.time() - t0:.0f}s", flush=True)
    save = {"v": V.astype("f4"), "n": N.astype("f4"), "t": piece.t.astype("f4"), "uv": uv.astype("f4"), "w": loops.weights[loops.at].astype("f4"), "names": np.array(names),
            **{f"f{i}": a.astype("u4") for i, a in enumerate(piece.lods)}}
    np.savez_compressed(folder / "suit_mesh.npz", **save)
    print(f"{len(V) * 2} vertices, triangles {[len(a) * 2 for a in piece.lods]}, {time.time() - t0:.0f}s")


if __name__ == "__main__":
    run(sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 2048)
