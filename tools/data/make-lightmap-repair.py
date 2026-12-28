#!/usr/bin/env python3
"""Build .lmrepair files: corrections for faulty luxels in a map pack's external lightmap pages.

Why this exists. The map packs are compiled in a separate repository (VortexFPS/VortexMaps). A compile can
leave light where there should be none: xoylent.pk3 of maps-2026.08 has rings of bright dots on the underside
of the map, lamps of the rooms above whose light q3map2 let through the floor. Xonotic's own compile of the
same source does not have them. Until the pack is compiled again, the game corrects those luxels as it loads
the page (AssetSystem.LoadImageFromVpath, VortexArena.Formats.Images.LightmapRepair).

How it works. For every lightmapped surface that shows when you look up at the map from below, this finds the
same world position in a reference compile of the same map. Where the faulty page is clearly brighter
(--threshold) it takes the reference's luxels, outwards until the two compiles agree (--edge), so that the
correction has no visible border. Rooms are left alone: their light differs between compiles too, but as a
matter of compiler settings, not as stray light. The two compiles need not share an atlas layout. The deluxe
(light direction) page gets the same luxels. Each output names the SHA-256 of the page it corrects, so a newer
pack is left alone.

    python3 tools/data/make-lightmap-repair.py --map xoylent --pack data/maps/xoylent.pk3 \\
        --reference xonotic-xoylent.zip --out data/core.pk3dir/maps/xoylent

--reference is a zip (or pk3) with maps/<map>.bsp and its lm_NNNN pages as 8-bit RGB PNG.
"""
import argparse
import collections
import hashlib
import os
import struct
import zipfile
import zlib
from concurrent.futures import ProcessPoolExecutor

MAGIC = b"VALMREP1"
CELL = 64.0


def png(data):
    pos, idat = 8, b""
    while pos < len(data):
        n, kind = struct.unpack(">I4s", data[pos:pos + 8])
        chunk = data[pos + 8:pos + 8 + n]
        pos += 12 + n
        if kind == b"IHDR":
            w, h, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", chunk)
            if depth != 8 or colour not in (2, 6) or interlace:
                raise SystemExit("only plain 8-bit RGB(A) PNG pages are supported")
        elif kind == b"IDAT":
            idat += chunk
    raw = zlib.decompress(idat)
    bpp = 3 if colour == 2 else 4
    stride, rows, prev, q = w * bpp, [], bytearray(w * bpp), 0
    for _ in range(h):
        f, line = raw[q], bytearray(raw[q + 1:q + 1 + stride])
        q += 1 + stride
        if f == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 255
        elif f == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 255
        elif f == 3:
            for i in range(stride):
                line[i] = (line[i] + (((line[i - bpp] if i >= bpp else 0) + prev[i]) >> 1)) & 255
        elif f == 4:
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                e = a + b - c
                pa, pb, pc = abs(e - a), abs(e - b), abs(e - c)
                line[i] = (line[i] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append(line)
        prev = line
    return w, h, bpp, rows


class Compile:
    """One compile of the map: its down-facing lightmapped triangles and its pages."""

    def __init__(self, path, name):
        self.zip = zipfile.ZipFile(path)
        self.name = name
        b = self.zip.read(f"maps/{name}.bsp")
        lump = [struct.unpack_from("<ii", b, 8 + 8 * i) for i in range(17)]
        solid = [not b[lump[1][0] + 72 * i:].startswith(b"models/") for i in range(lump[1][1] // 72)]
        verts = [struct.unpack_from("<10f", b, lump[10][0] + 44 * i) for i in range(lump[10][1] // 44)]
        elems = struct.unpack_from(f"<{lump[11][1] // 4}i", b, lump[11][0])
        self.tris = []
        self.charts = []    # every lightmapped triangle or patch, as (page, s and t of its corners)
        for i in range(lump[13][1] // 104):
            f = struct.unpack_from("<12i", b, lump[13][0] + 104 * i)
            if f[7] < 0:
                continue
            if f[2] == 2:
                self.charts.append((f[7], [verts[f[3] + k][5:7] for k in range(f[4])]))
            if f[2] not in (1, 3):
                continue
            for k in range(f[5], f[5] + f[6], 3):
                a, b2, c = (verts[f[3] + elems[k + j]] for j in range(3))
                self.charts.append((f[7], [a[5:7], b2[5:7], c[5:7]]))
                area = (b2[0] - a[0]) * (c[1] - a[1]) - (b2[1] - a[1]) * (c[0] - a[0])
                if abs(area) > 1e-3 and max(a[9], b2[9], c[9]) < -0.05:
                    self.tris.append((a, b2, c, f[7], solid[f[0]]))

    def page_bytes(self, i):
        return self.zip.read(f"maps/{self.name}/lm_{i:04d}.png")


def bary(ax, ay, bx, by, cx, cy, x, y):
    d = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
    if d == 0:
        return None
    u = ((bx - x) * (cy - y) - (by - y) * (cx - x)) / d
    v = ((cx - x) * (ay - y) - (cy - y) * (ax - x)) / d
    return u, v, 1 - u - v


def luxel(page, s, t):
    """Bilinear sample, as the renderer reads the page."""
    w, h, bpp, rows = page
    x, y = max(0.0, min(w - 1.0, s * w - 0.5)), max(0.0, min(h - 1.0, t * h - 0.5))
    x0, y0 = int(x), int(y)
    x1, y1, fx, fy = min(w - 1, x0 + 1), min(h - 1, y0 + 1), x - x0, y - y0
    r0, r1 = rows[y0], rows[y1]
    return tuple(
        (r0[x0 * bpp + c] * (1 - fx) + r0[x1 * bpp + c] * fx) * (1 - fy)
        + (r1[x0 * bpp + c] * (1 - fx) + r1[x1 * bpp + c] * fx) * fy for c in range(3))


def columns(tris):
    """Triangles by the 64-unit column they stand in."""
    grid = collections.defaultdict(list)
    for t in tris:
        xs, ys = [v[0] for v in t[:3]], [v[1] for v in t[:3]]
        for gx in range(int(min(xs) // CELL), int(max(xs) // CELL) + 1):
            for gy in range(int(min(ys) // CELL), int(max(ys) // CELL) + 1):
                grid[gx, gy].append(t)
    return grid


def covered(column, x, y, z):
    """Whether the map's brushwork lies under this point. A girder or a lamp (a model) hides it only from
    straight below, so it does not count."""
    for P, Q, R, _, solid in column:
        if not solid or min(P[2], Q[2], R[2]) > z - 1:
            continue
        m = bary(P[0], P[1], Q[0], Q[1], R[0], R[1], x, y)
        if m is not None and min(m) >= 0 and m[0] * P[2] + m[1] * Q[2] + m[2] * R[2] < z - 1:
            return True
    return False


def owned(charts, w, h):
    """The luxels of a page that some surface covers, from a list of its charts."""
    got = set()
    for points in charts:
        xs, ys = [p[0] * w for p in points], [p[1] * h for p in points]
        for y in range(max(0, int(min(ys))), min(h, int(max(ys)) + 1)):
            for x in range(max(0, int(min(xs))), min(w, int(max(xs)) + 1)):
                if len(points) > 3:     # a patch: its whole rectangle
                    got.add((x, y))
                    continue
                m = bary(xs[0], ys[0], xs[1], ys[1], xs[2], ys[2], x + 0.5, y + 0.5)
                if m is not None and min(m) >= 0:
                    got.add((x, y))
    return got


def decode(job):
    path, name, i = job
    return i, png(zipfile.ZipFile(path).read(f"maps/{name}/lm_{i:04d}.png"))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--map", required=True)
    ap.add_argument("--pack", required=True)
    ap.add_argument("--reference", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--threshold", type=int, default=8, help="how much brighter (0-255) counts as faulty")
    ap.add_argument("--edge", type=int, default=2, help="how much brighter still belongs to a faulty patch")
    a = ap.parse_args()

    ours, ref = Compile(a.pack, a.map), Compile(a.reference, a.map)
    jobs = [(a.pack, a.map, i) for i in sorted({t[3] + d for t in ours.tris for d in (0, 1)})]
    ref_jobs = [(a.reference, a.map, i) for i in sorted({t[3] + d for t in ref.tris for d in (0, 1)})]
    with ProcessPoolExecutor(4) as pool:
        got, ref_got = pool.map(decode, jobs), pool.map(decode, ref_jobs)
        pages, ref_pages = dict(got), dict(ref_got)

    grid, below = columns(ref.tris), columns(ours.tris)

    fixed = collections.defaultdict(dict)   # page -> (x, y) -> (colour, direction)
    faulty = collections.defaultdict(set)
    brighter = collections.defaultdict(set)
    seen = missing = 0
    for A, B, C, page, _ in ours.tris:
        w, h, bpp, rows = pages[page]
        (ax, ay), (bx, by), (cx, cy) = ((v[5] * w, v[6] * h) for v in (A, B, C))
        for y in range(max(0, int(min(ay, by, cy)) - 1), min(h, int(max(ay, by, cy)) + 2)):
            for x in range(max(0, int(min(ax, bx, cx)) - 1), min(w, int(max(ax, bx, cx)) + 2)):
                if (x, y) in fixed[page]:
                    continue
                uvw = bary(ax, ay, bx, by, cx, cy, x + 0.5, y + 0.5)
                if uvw is None or min(uvw) < -0.02:
                    continue
                px, py, pz = (uvw[0] * A[i] + uvw[1] * B[i] + uvw[2] * C[i] for i in range(3))
                if covered(below.get((int(px // CELL), int(py // CELL)), ()), px, py, pz):
                    continue
                seen += 1
                for P, Q, R, rp, _ in grid.get((int(px // CELL), int(py // CELL)), ()):
                    m = bary(P[0], P[1], Q[0], Q[1], R[0], R[1], px, py)
                    if m is None or min(m) < -0.02 or abs(m[0] * P[2] + m[1] * Q[2] + m[2] * R[2] - pz) > 1:
                        continue
                    s, t = (m[0] * P[i] + m[1] * Q[i] + m[2] * R[i] for i in (5, 6))
                    colour, way = luxel(ref_pages[rp], s, t), luxel(ref_pages[rp + 1], s, t)
                    fixed[page][x, y] = colour, way
                    by_how_much = max(rows[y][x * bpp + c] - colour[c] for c in range(3))
                    if by_how_much > a.threshold:
                        faulty[page].add((x, y))
                    if by_how_much > a.edge:
                        brighter[page].add((x, y))
                    break
                else:
                    missing += 1
    print(f"{len(ours.tris)} down-facing triangles, {seen} luxels, {missing} without a reference")

    os.makedirs(a.out, exist_ok=True)
    for page, bad in sorted(faulty.items()):
        take, todo = set(bad), list(bad)
        while todo:
            x, y = todo.pop()
            for at in ((x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)):
                if at in brighter[page] and at not in take:
                    take.add(at)
                    todo.append(at)
        # The renderer filters over a surface's border, so the luxels just outside it carry the stray light too.
        # Nothing says where they are in the world: they get the nearest corrected luxel, unless another
        # surface of the map owns them.
        w, h, bpp, rows = pages[page]
        near = [c for c in ours.charts if c[0] == page]
        mine = owned([c[1] for c in near], w, h) | fixed[page].keys()
        for _ in range(2):
            ring = {}
            for x, y in take:
                for at in ((x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)):
                    if at not in mine and at not in take and 0 <= at[0] < w and 0 <= at[1] < h:
                        ring[at] = fixed[page][x, y]
            fixed[page].update(ring)
            take |= ring.keys()
        for which in (0, 1):
            w, h = pages[page + which][:2]
            runs, rgb = [], bytearray()
            for y, x in sorted((y, x) for x, y in take):
                at = y * w + x
                if runs and runs[-1][0] + runs[-1][1] == at and runs[-1][1] < 65535:
                    runs[-1][1] += 1
                else:
                    runs.append([at, 1])
                rgb += bytes(int(v + 0.5) for v in fixed[page][x, y][which])
            body = b"".join(struct.pack("<IH", *r) for r in runs) + bytes(rgb)
            deflate = zlib.compressobj(9, zlib.DEFLATED, -15)
            packed = deflate.compress(body) + deflate.flush()
            out = (MAGIC + hashlib.sha256(ours.page_bytes(page + which)).digest()
                   + struct.pack("<IIII", w, h, len(runs), len(take)) + packed)
            path = os.path.join(a.out, f"lm_{page + which:04d}.lmrepair")
            with open(path, "wb") as f:
                f.write(out)
            print(f"{path}: {len(bad)} faulty luxels, {len(take)} replaced, {len(runs)} runs, {len(out)} bytes")


if __name__ == "__main__":
    main()
