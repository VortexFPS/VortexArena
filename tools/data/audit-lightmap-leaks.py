#!/usr/bin/env python3
"""Offline auditor for lightmap floor-leak artifacts across compiled .pk3 map packs.

Why this exists.
Every map pack in VortexMaps release maps-2026.08 was compiled with q3map2 light flags that differ
from Xonotic 0.8.6 (notably omitting `-fast` while adding `-fastallocate -nobouncestore -dirtdepth 64
-dirtscale 0.8`). On `xoylent.pk3`, angled `q3map_surfacelight` perimeter strips above a thin 12-16u
floor slab punch through to the dark exterior underside of the hull, baking rings of isolated bright
warm dots (with strong radial deluxemap dipoles) into `maps/xoylent/lm_0000.png`, `lm_0002.png`,
`lm_0004.png`, and `lm_0006.png`. See `planning/xoylent-underside-lights-2026-12-27.md`.

What this checks on every .pk3 pack:
  1. Compiler metadata (`_q3map2_version` and `-light` flags from the BSP worldspawn entity).
  2. Exposed exterior underside surfaces (`nz < -0.5`, opaque non-sky/non-model/non-transparent
     brushwork with no solid geometry beneath them) for isolated high-contrast bright luxel spikes
     or dot rings (local luminance contrast against a radius 4-5 ring, FWHM compactness, and
     converging deluxemap dipole strength when paired `lm_{N+1}` pages exist).
  3. Thin-floor backsplash punch-through geometry across ALL opaque downward-facing surfaces
     (exterior undersides AND interior ceilings): downward-angled `q3map_surfacelight` strips whose
     normal-offset backsplash point (`P + backsplash_dist * N`, default 23u) crosses a solid
     upward-facing floor slab (1-48u thick) onto a downward-facing lightmapped face with no front-side
     light source below it, verified directly against the baked lightmap and deluxemap.

Supports both `.png` and `.tga` external lightmap pages (`maps/<map>/lm_NNNN.{png,tga}`) using only
the Python standard library.

Examples:
    python3 tools/data/audit-lightmap-leaks.py
    python3 tools/data/audit-lightmap-leaks.py --maps-dir data/maps --json audit.json
    python3 tools/data/audit-lightmap-leaks.py --maps-dir data/maps --fail-on-confirmed
    python3 tools/data/audit-lightmap-leaks.py --pack data/maps/xoylent.pk3 --render-undersides _scratch/lm-check
"""
from __future__ import annotations

import argparse
import collections
import glob
import json
import os
import pathlib
import re
import struct
import sys
import zipfile
import zlib
from concurrent.futures import ProcessPoolExecutor

CELL = 64.0
DEFAULT_BACKSPLASH_DIST = 23.0
DEFAULT_BACKSPLASH_PCT = 5.0

# Q3 BSP surface flags (surfaceflags.h)
SURF_SKY = 0x4
SURF_NODRAW = 0x80
SURF_NOLIGHTMAP = 0x400

TRANS_NAME_RE = re.compile(
    r"(grate|glass|fence|chain|mesh|bars|lattice|window|wire|net|alpha|decals?/|skies/|common/)",
    re.I,
)


def decode_png(data: bytes) -> tuple[int, int, int, list[bytearray]]:
    """Decode an 8-bit RGB, RGBA, or grayscale non-interlaced PNG into (w, h, bpp, rows)."""
    if len(data) < 24 or data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("not a PNG image")
    pos = 8
    idat = bytearray()
    w = h = depth = colour = interlace = 0
    while pos + 8 <= len(data):
        n, kind = struct.unpack(">I4s", data[pos:pos + 8])
        chunk = data[pos + 8:pos + 8 + n]
        pos += 12 + n
        if kind == b"IHDR":
            w, h, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", chunk)
            if depth != 8 or colour not in (0, 2, 6) or interlace:
                raise ValueError(f"unsupported PNG format depth={depth} colour={colour} interlace={interlace}")
        elif kind == b"IDAT":
            idat.extend(chunk)
        elif kind == b"IEND":
            break
    raw = zlib.decompress(bytes(idat))
    bpp = 3 if colour == 2 else (4 if colour == 6 else 1)
    stride = w * bpp
    rows: list[bytearray] = []
    prev = bytearray(stride)
    q = 0
    for _ in range(h):
        flt = raw[q]
        line = bytearray(raw[q + 1:q + 1 + stride])
        q += 1 + stride
        if flt == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 255
        elif flt == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 255
        elif flt == 3:
            for i in range(bpp):
                line[i] = (line[i] + (prev[i] >> 1)) & 255
            for i in range(bpp, stride):
                line[i] = (line[i] + ((line[i - bpp] + prev[i]) >> 1)) & 255
        elif flt == 4:
            for i in range(bpp):
                line[i] = (line[i] + prev[i]) & 255
            for i in range(bpp, stride):
                a = line[i - bpp]
                b = prev[i]
                c = prev[i - bpp]
                p = a + b - c
                pa = p - a
                if pa < 0:
                    pa = -pa
                pb = p - b
                if pb < 0:
                    pb = -pb
                pc = p - c
                if pc < 0:
                    pc = -pc
                line[i] = (line[i] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append(line)
        prev = line
    return w, h, bpp, rows


def decode_tga(data: bytes) -> tuple[int, int, int, list[bytearray]]:
    """Decode uncompressed or RLE 8/24/32-bit TGA into RGB(A) top-down (w, h, bpp, rows)."""
    if len(data) < 18:
        raise ValueError("truncated TGA header")
    id_len, cmap_type, img_type = data[0], data[1], data[2]
    w, h, pixel_depth, desc = struct.unpack_from("<HHBB", data, 12)
    if cmap_type != 0 or img_type not in (2, 3, 10, 11) or pixel_depth not in (8, 24, 32):
        raise ValueError(f"unsupported TGA type={img_type} depth={pixel_depth}")
    bpp = pixel_depth // 8
    pos = 18 + id_len
    total_px = w * h
    buf = bytearray(total_px * bpp)
    if img_type in (2, 3):
        buf[:] = data[pos:pos + total_px * bpp]
    else:
        out_px = 0
        while out_px < total_px and pos < len(data):
            hdr = data[pos]
            pos += 1
            count = (hdr & 0x7F) + 1
            if hdr & 0x80:
                px = data[pos:pos + bpp]
                pos += bpp
                for _ in range(count):
                    if out_px >= total_px:
                        break
                    buf[out_px * bpp:(out_px + 1) * bpp] = px
                    out_px += 1
            else:
                nbytes = min(count, total_px - out_px) * bpp
                buf[out_px * bpp:out_px * bpp + nbytes] = data[pos:pos + nbytes]
                pos += count * bpp
                out_px += nbytes // bpp

    # Swap BGR(A) -> RGB(A) for truecolor images
    if bpp >= 3:
        for i in range(0, len(buf), bpp):
            buf[i], buf[i + 2] = buf[i + 2], buf[i]

    top_origin = bool(desc & 0x20)
    stride = w * bpp
    rows = [bytearray(buf[y * stride:(y + 1) * stride]) for y in range(h)]
    if not top_origin:
        rows.reverse()
    return w, h, bpp, rows


def decode_image(name: str, data: bytes) -> tuple[int, int, int, list[bytearray]]:
    low = name.lower()
    if low.endswith(".png"):
        return decode_png(data)
    if low.endswith(".tga"):
        return decode_tga(data)
    raise ValueError(f"unsupported lightmap image extension: {name}")


def encode_png_rgb(w: int, h: int, rgb: bytes) -> bytes:
    """Minimal pure-Python 8-bit RGB PNG encoder (used by --render-undersides)."""
    def chunk(kind: bytes, payload: bytes) -> bytes:
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF)
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    raw = bytearray()
    stride = w * 3
    for y in range(h):
        raw.append(0)
        raw.extend(rgb[y * stride:(y + 1) * stride])
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")


def parse_shaders_from_zip(z: zipfile.ZipFile) -> tuple[dict[str, tuple[float, float, float]], set[str]]:
    """Extract q3map_surfacelight definitions and transparent/non-solid shader names from scripts/*.shader."""
    surfacelights: dict[str, tuple[float, float, float]] = {}
    transparent: set[str] = set()
    for n in z.namelist():
        nl = n.lower()
        if not nl.startswith("scripts/") or not nl.endswith(".shader"):
            continue
        txt = re.sub(r"//.*", "", z.read(n).decode("latin1", "replace"))
        i, length = 0, len(txt)
        while i < length:
            m = re.search(r"([A-Za-z0-9_/\.\-]+)\s*\{", txt[i:])
            if not m:
                break
            sname = m.group(1).lower()
            start = i + m.end()
            depth, j = 1, start
            while j < length and depth > 0:
                if txt[j] == "{":
                    depth += 1
                elif txt[j] == "}":
                    depth -= 1
                j += 1
            body = txt[start:j - 1]
            sl = re.search(r"q3map_surfacelight\s+([0-9\.]+)", body, re.I)
            if sl:
                bs = re.search(r"q3map_backsplash\s+([0-9\.\-]+)\s+([0-9\.\-]+)", body, re.I)
                bs_pct = float(bs.group(1)) if bs else DEFAULT_BACKSPLASH_PCT
                bs_dist = float(bs.group(2)) if bs else DEFAULT_BACKSPLASH_DIST
                surfacelights[sname] = (float(sl.group(1)), bs_pct, bs_dist)
            if (
                re.search(
                    r"surfaceparm\s+(trans|alphashadow|nonsolid|nodraw|sky|playerclip|clip|trigger|slick|water|slime|lava|fog)",
                    body,
                    re.I,
                )
                or re.search(r"alphaFunc\s+", body, re.I)
            ):
                transparent.add(sname)
            i = j
    return surfacelights, transparent


def bary(ax: float, ay: float, bx: float, by: float, cx: float, cy: float, x: float, y: float):
    d = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
    if d == 0.0:
        return None
    u = ((bx - x) * (cy - y) - (by - y) * (cx - x)) / d
    v = ((cx - x) * (ay - y) - (cy - y) * (ax - x)) / d
    return u, v, 1.0 - u - v


def lum_rgb(r: int, g: int, b: int) -> float:
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def find_lightmap_entry(znames_lower: dict[str, str], bsp_name: str, page_idx: int) -> str | None:
    prefix = f"maps/{bsp_name.lower()}/lm_{page_idx:04d}"
    for ext in (".png", ".tga"):
        hit = znames_lower.get(prefix + ext)
        if hit is not None:
            return hit
    return None


def patch_triangles(verts, fv: int, pw: int, ph: int):
    """Tessellate a Q3 Bezier patch control mesh into coarse triangles for coverage checks."""
    tris = []
    if pw < 2 or ph < 2:
        return tris
    for r in range(ph - 1):
        for c in range(pw - 1):
            v00 = verts[fv + r * pw + c]
            v10 = verts[fv + r * pw + c + 1]
            v01 = verts[fv + (r + 1) * pw + c]
            v11 = verts[fv + (r + 1) * pw + c + 1]
            tris.append((v00, v10, v11))
            tris.append((v00, v11, v01))
    return tris


def deluxe_dipole_strength(dpage, x: int, y: int) -> float:
    """Measure radial deluxemap convergence across a +/-2 luxel stencil around (x, y).

    A sub-light punched through a thin floor sits a few units outside the down-facing underside,
    causing opposing horizontal light directions on opposite sides of the bright dot.
    """
    if dpage is None:
        return 0.0
    dw, dh, dbpp, drows = dpage
    if dbpp < 3 or x < 2 or x >= dw - 2 or y < 2 or y >= dh - 2:
        return 0.0
    rl = drows[y][(x - 2) * dbpp] - 128.0
    rr = drows[y][(x + 2) * dbpp] - 128.0
    gu = drows[y - 2][x * dbpp + 1] - 128.0
    gd = drows[y + 2][x * dbpp + 1] - 128.0
    dx_dip = abs(rl - rr) / 255.0 if (rl * rr < 0.0) else 0.0
    dy_dip = abs(gu - gd) / 255.0 if (gu * gd < 0.0) else 0.0
    return max(dx_dip, dy_dip)


def render_underside_image(tris, pages, out_path: str, size: int = 512) -> None:
    if not tris:
        return
    xs = [v[0] for t in tris for v in t[:3]]
    ys = [v[1] for t in tris for v in t[:3]]
    minx, maxx, miny, maxy = min(xs), max(xs), min(ys), max(ys)
    s = min((size - 20) / max(maxx - minx, 1.0), (size - 20) / max(maxy - miny, 1.0))
    ox = (size - (maxx - minx) * s) * 0.5 - minx * s
    oy = (size - (maxy - miny) * s) * 0.5 - miny * s
    zbuf = [1e30] * (size * size)
    img = bytearray([28, 28, 48] * (size * size))
    for A, B, C, lm_i in tris:
        if lm_i not in pages:
            continue
        pw, ph, bpp, rows = pages[lm_i]
        ax, ay = A[0] * s + ox, size - 1 - (A[1] * s + oy)
        bx, by = B[0] * s + ox, size - 1 - (B[1] * s + oy)
        cx, cy = C[0] * s + ox, size - 1 - (C[1] * s + oy)
        d = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(d) < 1e-4:
            continue
        invd = 1.0 / d
        x0, x1 = max(0, int(min(ax, bx, cx))), min(size - 1, int(max(ax, bx, cx)))
        y0, y1 = max(0, int(min(ay, by, cy))), min(size - 1, int(max(ay, by, cy)))
        for py in range(y0, y1 + 1):
            for px in range(x0, x1 + 1):
                u = ((bx - px) * (cy - py) - (by - py) * (cx - px)) * invd
                v = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) * invd
                w0 = 1.0 - u - v
                if u < -1e-4 or v < -1e-4 or w0 < -1e-4:
                    continue
                zz = u * A[2] + v * B[2] + w0 * C[2]
                idx = py * size + px
                if zz < zbuf[idx]:
                    zbuf[idx] = zz
                    lu = max(0, min(pw - 1, int((u * A[5] + v * B[5] + w0 * C[5]) * pw)))
                    lv = max(0, min(ph - 1, int((u * A[6] + v * B[6] + w0 * C[6]) * ph)))
                    row = rows[lv]
                    if bpp >= 3:
                        img[idx * 3] = row[lu * bpp]
                        img[idx * 3 + 1] = row[lu * bpp + 1]
                        img[idx * 3 + 2] = row[lu * bpp + 2]
                    else:
                        g = row[lu]
                        img[idx * 3] = g
                        img[idx * 3 + 1] = g
                        img[idx * 3 + 2] = g
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "wb") as fp:
        fp.write(encode_png_rgb(size, size, bytes(img)))


def audit_pack(job: tuple[str, dict, set, str | None]) -> dict | None:
    pk3_path, shared_sl, shared_tr, render_dir = job
    pack_name = os.path.basename(pk3_path)
    if pack_name.lower().endswith(".pk3"):
        pack_name = pack_name[:-4]

    with zipfile.ZipFile(pk3_path) as z:
        znames = z.namelist()
        znames_lower = {n.lower(): n for n in znames}
        bsps = [n for n in znames if n.lower().endswith(".bsp")]
        if not bsps:
            return None
        bsp_entry = bsps[0]
        bsp_name = os.path.basename(bsp_entry)[:-4]

        msl, mtr = parse_shaders_from_zip(z)
        sl_map = {**shared_sl, **msl}
        tr_set = shared_tr | mtr

        b = z.read(bsp_entry)
        if b[:4] != b"IBSP":
            return None
        lump = [struct.unpack_from("<ii", b, 8 + 8 * i) for i in range(17)]

        # Parse worldspawn compiler info & light entities
        ent_str = b[lump[0][0]:lump[0][0] + lump[0][1]].decode("latin1", "replace")
        ws_match = re.search(r"\{([^}]*)\}", ent_str)
        ws = ws_match.group(1) if ws_match else ""
        ver_m = re.search(r'"_q3map2_version"\s+"([^"]*)"', ws)
        cmd_m = re.search(r'"_q3map2_cmdline"\s+"([^"]*)"', ws)
        q3_ver = ver_m.group(1) if ver_m else ""
        q3_cmd = cmd_m.group(1) if cmd_m else ""
        light_stage = ""
        for part in q3_cmd.split(";"):
            ps = part.strip()
            if ps.startswith("-light"):
                light_stage = ps
                break
        has_fast_flag = bool(re.search(r"(?:^|\s)-fast(?:\s|$)", light_stage))

        light_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = collections.defaultdict(list)
        light_count = 0
        for m in re.finditer(r"\{([^}]*)\}", ent_str):
            kv = dict(re.findall(r'"([^"]+)"\s+"([^"]*)"', m.group(1)))
            if kv.get("classname") == "light" and "origin" in kv:
                try:
                    ox, oy, oz = map(float, kv["origin"].split()[:3])
                    light_grid[(int(ox // CELL), int(oy // CELL))].append((ox, oy, oz))
                    light_count += 1
                except ValueError:
                    pass

        textures = []
        for i in range(lump[1][1] // 72):
            tn = b[lump[1][0] + 72 * i:lump[1][0] + 72 * i + 64].split(b"\x00", 1)[0].decode("latin1")
            fl, ct = struct.unpack_from("<ii", b, lump[1][0] + 72 * i + 64)
            textures.append((tn, fl, ct))

        verts = [struct.unpack_from("<10f", b, lump[10][0] + 44 * i) for i in range(lump[10][1] // 44)]
        elems = struct.unpack_from(f"<{lump[11][1] // 4}i", b, lump[11][0])
        nfaces = lump[13][1] // 104

        any_solid_grid: dict[tuple[int, int], list] = collections.defaultdict(list)
        up_solid_grid: dict[tuple[int, int], list] = collections.defaultdict(list)
        sl_grid: dict[tuple[int, int], list] = collections.defaultdict(list)
        sl_down_faces = []
        down_faces = []
        render_tris = []
        used_pages: set[int] = set()

        for fi in range(nfaces):
            f = struct.unpack_from("<12i", b, lump[13][0] + 104 * fi)
            tex_i, _eff, ftype, fv, nv, fm, nm, lm_i = f[:8]
            if ftype not in (1, 2, 3) or nv == 0:
                continue
            tname, tflags, _tcontents = textures[tex_i]
            tl = tname.lower()
            is_sky = bool(tflags & SURF_SKY) or "skies/" in tl or "common/" in tl
            is_nodraw = bool(tflags & SURF_NODRAW)
            is_model = tl.startswith("models/")
            is_trans = (tl in tr_set) or bool(TRANS_NAME_RE.search(tl))
            is_opaque_world = (not is_sky) and (not is_nodraw) and (not is_model) and (not is_trans)
            sl_info = sl_map.get(tl)

            fverts = [verts[fv + k] for k in range(nv)]
            nz_avg = sum(v[9] for v in fverts) / nv

            if sl_info is not None and not is_sky:
                xs = [v[0] for v in fverts]
                ys = [v[1] for v in fverts]
                zs = [v[2] for v in fverts]
                eb = (min(xs), max(xs), min(ys), max(ys), min(zs), max(zs), nz_avg, sl_info[0], sl_info[1], sl_info[2], tname)
                for gx in range(int(eb[0] // CELL), int(eb[1] // CELL) + 1):
                    for gy in range(int(eb[2] // CELL), int(eb[3] // CELL) + 1):
                        sl_grid[(gx, gy)].append(eb)
                if ftype in (1, 3) and nz_avg < -0.1 and sl_info[1] > 0.0 and sl_info[2] > 0.0:
                    nx_avg = sum(v[7] for v in fverts) / nv
                    ny_avg = sum(v[8] for v in fverts) / nv
                    cx = sum(xs) / nv
                    cy = sum(ys) / nv
                    cz = sum(zs) / nv
                    sl_down_faces.append((fi, tl, sl_info[0], sl_info[2], cx, cy, cz, nx_avg, ny_avg, nz_avg, fverts))

            # Collect triangles for coverage grid (include patches so patch floors cover rooms above them!)
            if ftype == 2:
                if is_opaque_world:
                    pw, ph = struct.unpack_from("<ii", b, lump[13][0] + 104 * fi + 96)
                    for A, B, C in patch_triangles(verts, fv, pw, ph):
                        xs = (A[0], B[0], C[0])
                        ys = (A[1], B[1], C[1])
                        for gx in range(int(min(xs) // CELL), int(max(xs) // CELL) + 1):
                            for gy in range(int(min(ys) // CELL), int(max(ys) // CELL) + 1):
                                any_solid_grid[(gx, gy)].append((A, B, C))
                continue

            if nm == 0:
                continue

            tris = []
            for k in range(fm, fm + nm, 3):
                A, B, C = (verts[fv + elems[k + j]] for j in range(3))
                area = (B[0] - A[0]) * (C[1] - A[1]) - (B[1] - A[1]) * (C[0] - A[0])
                if abs(area) <= 1e-3:
                    continue
                if is_opaque_world:
                    xs = (A[0], B[0], C[0])
                    ys = (A[1], B[1], C[1])
                    gxs = range(int(min(xs) // CELL), int(max(xs) // CELL) + 1)
                    gys = range(int(min(ys) // CELL), int(max(ys) // CELL) + 1)
                    for gx in gxs:
                        for gy in gys:
                            any_solid_grid[(gx, gy)].append((A, B, C))
                    if lm_i >= 0 and min(A[9], B[9], C[9]) > 0.05:
                        for gx in gxs:
                            for gy in gys:
                                up_solid_grid[(gx, gy)].append((A, B, C))
                if lm_i >= 0 and is_opaque_world and max(A[9], B[9], C[9]) < -0.2:
                    if render_dir is not None:
                        render_tris.append((A, B, C, lm_i))
                    if sl_info is None and max(A[9], B[9], C[9]) < -0.5:
                        tris.append((A, B, C))

            if tris:
                used_pages.add(lm_i)
                xs = [v[0] for v in fverts]
                ys = [v[1] for v in fverts]
                zs = [v[2] for v in fverts]
                down_faces.append((fi, lm_i, tname, (min(xs), max(xs), min(ys), max(ys), min(zs), max(zs)), tris))

        # Decode external lightmap and deluxemap pages (.png or .tga)
        pages = {}
        delux = {}
        lm_formats = set()
        for p in sorted(used_pages):
            lm_entry = find_lightmap_entry(znames_lower, bsp_name, p)
            if lm_entry is not None:
                lm_formats.add(os.path.splitext(lm_entry)[1].lower())
                pages[p] = decode_image(lm_entry, z.read(lm_entry))
            dl_entry = find_lightmap_entry(znames_lower, bsp_name, p + 1)
            if dl_entry is not None:
                delux[p] = decode_image(dl_entry, z.read(dl_entry))

        if render_dir is not None and render_tris:
            render_underside_image(render_tris, pages, os.path.join(render_dir, f"{pack_name}_underside.png"))

        def is_covered_below(x: float, y: float, z0: float) -> bool:
            for P, Q, R in any_solid_grid.get((int(x // CELL), int(y // CELL)), ()):
                if min(P[2], Q[2], R[2]) > z0 - 1.5:
                    continue
                m = bary(P[0], P[1], Q[0], Q[1], R[0], R[1], x, y)
                if m is not None and min(m) >= 0.0 and m[0] * P[2] + m[1] * Q[2] + m[2] * R[2] < z0 - 1.5:
                    return True
            return False

        def thin_floor_above(x: float, y: float, z0: float, max_thick: float = 48.0) -> float | None:
            best = None
            for P, Q, R in up_solid_grid.get((int(x // CELL), int(y // CELL)), ()):
                if max(P[2], Q[2], R[2]) < z0 + 1.0 or min(P[2], Q[2], R[2]) > z0 + max_thick:
                    continue
                m = bary(P[0], P[1], Q[0], Q[1], R[0], R[1], x, y)
                if m is not None and min(m) >= 0.0:
                    dz = (m[0] * P[2] + m[1] * Q[2] + m[2] * R[2]) - z0
                    if 1.0 <= dz <= max_thick and (best is None or dz < best):
                        best = dz
            return best

        def front_or_back_sources(x: float, y: float, z0: float) -> tuple[int, int, int, int]:
            """Count (sl_down_above, sl_below, light_above, light_below) across the 3x3 cell neighborhood."""
            gx0, gy0 = int(x // CELL), int(y // CELL)
            sl_down_abv = sl_blw = lt_abv = lt_blw = 0
            seen_eb = set()
            for dy in (-1, 0, 1):
                for dx in (-1, 0, 1):
                    cell = (gx0 + dx, gy0 + dy)
                    for eb in sl_grid.get(cell, ()):
                        eid = id(eb)
                        if eid in seen_eb:
                            continue
                        seen_eb.add(eid)
                        if eb[0] - 48.0 <= x <= eb[1] + 48.0 and eb[2] - 48.0 <= y <= eb[3] + 48.0:
                            if z0 + 1.0 <= eb[5] and eb[4] <= z0 + 64.0 and eb[6] <= 0.05:
                                sl_down_abv += 1
                            if z0 - 160.0 <= eb[5] and eb[4] <= z0 - 0.5:
                                sl_blw += 1
                    for lx, ly, lz in light_grid.get(cell, ()):
                        if abs(lx - x) <= 96.0 and abs(ly - y) <= 96.0:
                            if 1.0 <= lz - z0 <= 64.0:
                                lt_abv += 1
                            elif 0.5 <= z0 - lz <= 160.0:
                                lt_blw += 1
            return sl_down_abv, sl_blw, lt_abv, lt_blw

        # --- Pass 1: Direct backsplash punch-through verification across ALL down-facing opaque faces ---
        down_by_cell: dict[tuple[int, int], list] = collections.defaultdict(list)
        for df in down_faces:
            bb = df[3]
            for gx in range(int((bb[0] - 8.0) // CELL), int((bb[1] + 8.0) // CELL) + 1):
                for gy in range(int((bb[2] - 8.0) // CELL), int((bb[3] + 8.0) // CELL) + 1):
                    down_by_cell[(gx, gy)].append(df)

        punchthrough_faces: dict[int, list] = collections.defaultdict(list)
        for sfi, stl, inten, bdist, cx, cy, cz, nx, ny, nz, svs in sl_down_faces:
            pts = [(cx, cy, cz)] + [(v[0], v[1], v[2]) for v in svs[::max(1, len(svs) // 4)]]
            for px, py, pz in pts:
                bx, by, bz = px + nx * bdist, py + ny * bdist, pz + nz * bdist
                for df in down_by_cell.get((int(bx // CELL), int(by // CELL)), ()):
                    dfi, dlm, dtn, dbb, dtris = df
                    if dlm not in pages:
                        continue
                    if not (dbb[0] - 4.0 <= bx <= dbb[1] + 4.0 and dbb[2] - 4.0 <= by <= dbb[3] + 4.0):
                        continue
                    if not (bz - 3.0 <= dbb[5] and dbb[4] <= pz - 1.0):
                        continue
                    for A, B, C in dtris:
                        m = bary(A[0], A[1], B[0], B[1], C[0], C[1], bx, by)
                        if m is not None and min(m) >= -0.01:
                            tz = m[0] * A[2] + m[1] * B[2] + m[2] * C[2]
                            if bz - 2.0 <= tz <= pz - 1.0:
                                thick = thin_floor_above(bx, by, tz, max_thick=min(48.0, (pz - tz) + 4.0))
                                if thick is None:
                                    break
                                # Must have NO front-side light source below
                                _sda, slb, _la, ltb = front_or_back_sources(bx, by, tz)
                                if slb > 0 or ltb > 0:
                                    break
                                u = m[0] * A[5] + m[1] * B[5] + m[2] * C[5]
                                v = m[0] * A[6] + m[1] * B[6] + m[2] * C[6]
                                w, h, bpp, rows = pages[dlm]
                                ux, uy = max(0, min(w - 1, int(u * w))), max(0, min(h - 1, int(v * h)))
                                pk = 0.0
                                pk_xy = (ux, uy)
                                for dy in range(-2, 3):
                                    for dx in range(-2, 3):
                                        xx, yy = ux + dx, uy + dy
                                        if 0 <= xx < w and 0 <= yy < h:
                                            row = rows[yy]
                                            L = lum_rgb(row[xx * bpp], row[xx * bpp + 1], row[xx * bpp + 2]) if bpp >= 3 else float(row[xx])
                                            if L > pk:
                                                pk = L
                                                pk_xy = (xx, yy)
                                dip = deluxe_dipole_strength(delux.get(dlm), pk_xy[0], pk_xy[1])
                                punchthrough_faces[dfi].append({
                                    "pos": (bx, by, tz),
                                    "lm_page": dlm,
                                    "peak_lum": pk,
                                    "dipole": dip,
                                    "floor_thickness": thick,
                                    "sl_shader": stl,
                                    "sl_intensity": inten,
                                    "exposed": not is_covered_below(bx, by, tz),
                                })
                                break

        # --- Pass 2: Blind isolated high-contrast spike / dot-ring scan on exposed undersides ---
        confirmed_face_records = []
        suspect_face_records = []
        exposed_faces_count = 0
        exposed_luxels_count = 0
        affected_pages_confirmed: set[int] = set()
        affected_pages_suspect: set[int] = set()

        for fi, lm_i, tname, _dbb, tris in down_faces:
            if lm_i not in pages:
                continue
            w, h, bpp, rows = pages[lm_i]
            dpage = delux.get(lm_i)
            lux: dict[tuple[int, int], tuple[float, tuple[float, float, float], bool]] = {}
            for A, B, C in tris:
                (ax, ay), (bx, by), (cx, cy) = ((v[5] * w, v[6] * h) for v in (A, B, C))
                y0, y1 = max(0, int(min(ay, by, cy))), min(h, int(max(ay, by, cy)) + 1)
                x0, x1 = max(0, int(min(ax, bx, cx))), min(w, int(max(ax, bx, cx)) + 1)
                for y in range(y0, y1):
                    row = rows[y]
                    for x in range(x0, x1):
                        if (x, y) in lux:
                            continue
                        uvw = bary(ax, ay, bx, by, cx, cy, x + 0.5, y + 0.5)
                        if uvw is None or min(uvw) < -0.02:
                            continue
                        px = uvw[0] * A[0] + uvw[1] * B[0] + uvw[2] * C[0]
                        py = uvw[0] * A[1] + uvw[1] * B[1] + uvw[2] * C[1]
                        pz = uvw[0] * A[2] + uvw[1] * B[2] + uvw[2] * C[2]
                        L = lum_rgb(row[x * bpp], row[x * bpp + 1], row[x * bpp + 2]) if bpp >= 3 else float(row[x])
                        exp = not is_covered_below(px, py, pz)
                        lux[(x, y)] = (L, (px, py, pz), exp)
            if len(lux) < 25:
                continue

            exp_items = [(xy, v) for xy, v in lux.items() if v[2]]
            if exp_items:
                exposed_faces_count += 1
                exposed_luxels_count += len(exp_items)

            # Face median luminance (over exposed luxels if exposed, else all face luxels)
            ref_items = exp_items if len(exp_items) >= 25 else list(lux.items())
            ref_lums = sorted(v[0] for _, v in ref_items)
            face_med = ref_lums[len(ref_lums) // 2]

            confirmed_peaks = []
            suspect_peaks = []

            if len(exp_items) >= 25:
                for (x, y), (lum, pos, _) in exp_items:
                    if lum < 40.0 or lum < face_med + 20.0:
                        continue
                    # Ignore luxels right on atlas/chart boundaries
                    if not all((x + dx, y + dy) in lux for dx, dy in ((-2, 0), (2, 0), (0, -2), (0, 2))):
                        continue
                    # Strict local maximum in 5x5 neighborhood
                    is_max = True
                    for dy in range(-2, 3):
                        for dx in range(-2, 3):
                            if dx == 0 and dy == 0:
                                continue
                            nb = lux.get((x + dx, y + dy))
                            if nb is not None and nb[0] > lum:
                                is_max = False
                                break
                        if not is_max:
                            break
                    if not is_max:
                        continue
                    # Local background ring at Chebyshev radius 4..5
                    ring = []
                    for dy in (-5, -4, 0, 4, 5):
                        for dx in (-5, -4, 0, 4, 5):
                            if max(abs(dx), abs(dy)) < 4:
                                continue
                            nb = lux.get((x + dx, y + dy))
                            if nb is not None:
                                ring.append(nb[0])
                    if len(ring) < 6:
                        continue
                    ring.sort()
                    ring_med = ring[len(ring) // 2]
                    diff = lum - ring_med
                    ratio = lum / max(ring_med, 4.0)
                    face_ratio = lum / max(face_med, 4.0)
                    if diff < 28.0 or ratio < 2.0:
                        continue

                    half_h = ring_med + diff * 0.5
                    fwhm_px = sum(
                        1
                        for dy in range(-3, 4)
                        for dx in range(-3, 4)
                        if (x + dx, y + dy) in lux and lux[(x + dx, y + dy)][0] >= half_h
                    )
                    dip = deluxe_dipole_strength(dpage, x, y)
                    thick = thin_floor_above(pos[0], pos[1], pos[2], max_thick=48.0)
                    sda, slb, la, ltb = front_or_back_sources(pos[0], pos[1], pos[2])

                    # Skip peaks that have a real light entity or surfacelight on the visible (below) side
                    if slb > 0 or ltb > 0:
                        continue

                    peak_rec = {
                        "pos": [round(pos[0], 1), round(pos[1], 1), round(pos[2], 1)],
                        "uv": [x, y],
                        "peak_lum": round(lum, 1),
                        "ring_med": round(ring_med, 1),
                        "face_med": round(face_med, 1),
                        "diff": round(diff, 1),
                        "ring_ratio": round(ratio, 2),
                        "face_ratio": round(face_ratio, 2),
                        "dipole": round(dip, 3),
                        "fwhm_px": fwhm_px,
                        "floor_thickness": round(thick, 1) if thick is not None else None,
                        "sl_down_above": sda,
                        "lights_above": la,
                    }

                    # Confirmed floor-leak dot: thin solid floor above + downward surfacelight above + crisp dipole
                    if thick is not None and sda > 0 and dip >= 0.30 and fwhm_px <= 25:
                        confirmed_peaks.append(peak_rec)
                    # Suspect isolated unlit spike on exposed underside: strong dipole + compact spot, or thin floor above
                    elif (dip >= 0.35 and fwhm_px <= 22) or (thick is not None and fwhm_px <= 22 and dip >= 0.20):
                        suspect_peaks.append(peak_rec)

            # Check if Pass 1 (direct backsplash punch-through) confirmed this face too
            pt_hits = punchthrough_faces.get(fi, [])
            pt_strong = [
                h for h in pt_hits
                if (h["peak_lum"] - face_med) >= 25.0
                and (h["peak_lum"] / max(face_med, 4.0)) >= 2.0
                and h["dipole"] >= 0.30
            ]

            if confirmed_peaks or pt_strong:
                affected_pages_confirmed.add(lm_i)
                best_pk = (
                    max(confirmed_peaks, key=lambda p: (p["diff"], p["face_ratio"]))
                    if confirmed_peaks
                    else max(
                        (
                            {
                                "pos": [round(h["pos"][0], 1), round(h["pos"][1], 1), round(h["pos"][2], 1)],
                                "peak_lum": round(h["peak_lum"], 1),
                                "face_med": round(face_med, 1),
                                "diff": round(h["peak_lum"] - face_med, 1),
                                "ring_ratio": round(h["peak_lum"] / max(face_med, 4.0), 2),
                                "face_ratio": round(h["peak_lum"] / max(face_med, 4.0), 2),
                                "dipole": round(h["dipole"], 3),
                                "floor_thickness": round(h["floor_thickness"], 1),
                                "sl_shader": h["sl_shader"],
                            }
                            for h in pt_strong
                        ),
                        key=lambda p: (p["diff"], p["face_ratio"]),
                    )
                )
                confirmed_face_records.append({
                    "face": fi,
                    "lm_page": lm_i,
                    "texture": tname,
                    "confirmed_peaks": len(confirmed_peaks),
                    "punchthrough_hits": len(pt_strong),
                    "face_med_lum": round(face_med, 1),
                    "worst": best_pk,
                })
            elif suspect_peaks:
                affected_pages_suspect.add(lm_i)
                best_sp = max(suspect_peaks, key=lambda p: (p["diff"], p["face_ratio"]))
                suspect_face_records.append({
                    "face": fi,
                    "lm_page": lm_i,
                    "texture": tname,
                    "suspect_peaks": len(suspect_peaks),
                    "face_med_lum": round(face_med, 1),
                    "worst": best_sp,
                })

        confirmed_face_records.sort(key=lambda r: (r["confirmed_peaks"] + r["punchthrough_hits"], r["worst"]["diff"]), reverse=True)
        suspect_face_records.sort(key=lambda r: (r["suspect_peaks"], r["worst"]["diff"]), reverse=True)

        total_confirmed_peaks = sum(r["confirmed_peaks"] for r in confirmed_face_records)
        total_pt_hits = sum(r["punchthrough_hits"] for r in confirmed_face_records)
        total_suspect_peaks = sum(r["suspect_peaks"] for r in suspect_face_records)

        if confirmed_face_records and (total_confirmed_peaks >= 3 or len(confirmed_face_records) >= 2 or total_pt_hits >= 3):
            severity = "CONFIRMED"
        elif confirmed_face_records or suspect_face_records:
            severity = "SUSPECT"
        else:
            severity = "CLEAN"

        all_flagged = confirmed_face_records + suspect_face_records
        peak_ratio = max((r["worst"]["face_ratio"] for r in all_flagged), default=0.0)
        peak_ring_ratio = max((r["worst"]["ring_ratio"] for r in all_flagged), default=0.0)
        peak_lum = max((r["worst"]["peak_lum"] for r in all_flagged), default=0.0)
        worst_spot = all_flagged[0]["worst"]["pos"] if all_flagged else None
        worst_tex = all_flagged[0]["texture"] if all_flagged else None
        affected_pages = sorted(affected_pages_confirmed | affected_pages_suspect)

        return {
            "map": pack_name,
            "bsp": bsp_entry,
            "severity": severity,
            "q3map2_version": q3_ver,
            "has_fast_flag": has_fast_flag,
            "light_flags": light_stage,
            "lm_formats": sorted(lm_formats),
            "lm_pages_total": len(pages),
            "light_entities": light_count,
            "down_faces_total": len(down_faces),
            "exposed_faces": exposed_faces_count,
            "exposed_luxels": exposed_luxels_count,
            "confirmed_faces": len(confirmed_face_records),
            "confirmed_peaks": total_confirmed_peaks,
            "punchthrough_hits": total_pt_hits,
            "suspect_faces": len(suspect_face_records),
            "suspect_peaks": total_suspect_peaks,
            "peak_lum": round(peak_lum, 1),
            "peak_face_ratio": round(peak_ratio, 2),
            "peak_ring_ratio": round(peak_ring_ratio, 2),
            "affected_pages": [f"lm_{p:04d}" for p in affected_pages],
            "worst_pos": worst_spot,
            "worst_texture": worst_tex,
            "confirmed_details": confirmed_face_records[:12],
            "suspect_details": suspect_face_records[:8],
        }


SEVERITY_ORDER = {"CONFIRMED": 0, "SUSPECT": 1, "CLEAN": 2}


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--maps-dir", default="data/maps", help="Directory containing compiled .pk3 map packs")
    ap.add_argument("--pack", action="append", default=None, help="Audit specific .pk3 file(s) instead of all packs in --maps-dir")
    ap.add_argument("--shared", default=None, help="Path to shared.pk3 for shader lookup (auto-detected in --maps-dir)")
    ap.add_argument("--jobs", type=int, default=min(6, os.cpu_count() or 1), help="Parallel worker processes")
    ap.add_argument("--json", dest="json_out", default=None, help="Write full structured audit results to JSON")
    ap.add_argument("--render-undersides", default=None, help="Directory to save bottom-up underside lightmap PNGs")
    ap.add_argument("--fail-on-confirmed", action="store_true", help="Exit with code 1 if any CONFIRMED leak is found")
    args = ap.parse_args()

    if args.pack:
        packs = sorted(args.pack)
        shared_path = args.shared or os.path.join(os.path.dirname(packs[0]), "shared.pk3")
    else:
        packs = sorted(glob.glob(os.path.join(args.maps_dir, "*.pk3")))
        shared_path = args.shared or os.path.join(args.maps_dir, "shared.pk3")

    if not packs:
        print(f"error: no .pk3 packs found in {args.maps_dir}", file=sys.stderr)
        return 2

    shared_sl: dict[str, tuple[float, float, float]] = {}
    shared_tr: set[str] = set()
    if shared_path and os.path.isfile(shared_path):
        with zipfile.ZipFile(shared_path) as sz:
            shared_sl, shared_tr = parse_shaders_from_zip(sz)

    jobs = [(p, shared_sl, shared_tr, args.render_undersides) for p in packs]
    if args.jobs <= 1 or len(jobs) == 1:
        raw_results = [audit_pack(j) for j in jobs]
    else:
        with ProcessPoolExecutor(args.jobs) as pool:
            raw_results = list(pool.map(audit_pack, jobs))

    results = [r for r in raw_results if r is not None]
    results.sort(
        key=lambda r: (
            SEVERITY_ORDER[r["severity"]],
            -(r["confirmed_peaks"] + r["punchthrough_hits"]),
            -r["suspect_peaks"],
            -r["peak_face_ratio"],
            r["map"],
        )
    )

    confirmed_n = sum(1 for r in results if r["severity"] == "CONFIRMED")
    suspect_n = sum(1 for r in results if r["severity"] == "SUSPECT")
    clean_n = sum(1 for r in results if r["severity"] == "CLEAN")
    missing_fast_n = sum(1 for r in results if not r["has_fast_flag"])

    print(
        f"Audited {len(results)} compiled maps: "
        f"{confirmed_n} CONFIRMED, {suspect_n} SUSPECT, {clean_n} CLEAN "
        f"({missing_fast_n}/{len(results)} compiled without -fast)\n"
    )
    print(
        f"{'MAP':18s} {'STATUS':9s} {'CFAC':>4s} {'CPKS':>4s} {'PT':>3s} {'SFAC':>4s} {'SPKS':>4s} "
        f"{'PKLUM':>5s} {'RATIO':>6s} {'PAGES':18s} {'WORST_POS'}"
    )
    print("-" * 112)
    for r in results:
        pages_s = ",".join(r["affected_pages"][:4]) if r["affected_pages"] else "-"
        pos_s = f"({r['worst_pos'][0]:.0f},{r['worst_pos'][1]:.0f},{r['worst_pos'][2]:.0f})" if r["worst_pos"] else "-"
        ratio_s = f"{r['peak_face_ratio']:.1f}x" if r["peak_face_ratio"] > 0 else "-"
        lum_s = f"{r['peak_lum']:.0f}" if r["peak_lum"] > 0 else "-"
        print(
            f"{r['map']:18s} {r['severity']:9s} {r['confirmed_faces']:4d} {r['confirmed_peaks']:4d} "
            f"{r['punchthrough_hits']:3d} {r['suspect_faces']:4d} {r['suspect_peaks']:4d} "
            f"{lum_s:>5s} {ratio_s:>6s} {pages_s:18s} {pos_s}"
        )

    if args.json_out:
        out_p = pathlib.Path(args.json_out)
        out_p.parent.mkdir(parents=True, exist_ok=True)
        out_p.write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
        print(f"\nWrote JSON report to {args.json_out}")

    if args.fail_on_confirmed and confirmed_n > 0:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
