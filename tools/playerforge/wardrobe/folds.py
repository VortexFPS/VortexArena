"""Folds, hems and seams for clothes that come without any, as relief in their texture space.

Folds are strokes laid over the garment: fans that pull from the armpits and the crotch, slack around the waist, creases
at elbow and knee, drapes in a skirt. They lie on the garment itself, so one recipe serves every cut; strokes that find
no cloth (a sleeve on a vest) fall away.
"""

import zlib

import numpy as np
from scipy.ndimage import binary_erosion, distance_transform_edt, gaussian_filter, label
from scipy.spatial import cKDTree

REACH = 1.7  # how far off the cloth a stroke may start, in game units of 27 mm


def raster(uv, tri, values, size):
    """Interpolates values of the triangle corners (F, 3, C) over the texture. Returns them and where there are any."""
    out, on = np.zeros((size, size, values.shape[2]), np.float32), np.zeros((size, size), bool)
    q = uv[tri] * size - 0.5
    for t, val in zip(q, values):
        lo = np.maximum(np.floor(t.min(0)).astype(int), 0)
        hi = np.minimum(np.ceil(t.max(0)).astype(int) + 1, size)
        (ax, ay), (bx, by), (cx, cy) = t
        area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(area) < 1e-9 or (hi <= lo).any():
            continue
        x, y = np.meshgrid(np.arange(lo[0], hi[0]), np.arange(lo[1], hi[1]))
        v = ((x - ax) * (cy - ay) - (y - ay) * (cx - ax)) / area
        w = ((bx - ax) * (y - ay) - (by - ay) * (x - ax)) / area
        u = 1 - v - w
        use = (u > -0.02) & (v > -0.02) & (w > -0.02)
        if use.any():
            yy, xx = y[use], x[use]
            out[yy, xx] = u[use][:, None] * val[0] + v[use][:, None] * val[1] + w[use][:, None] * val[2]
            on[yy, xx] = True
    return out, on


def _strokes(J, rng, low, high, skirt):
    """Start, end, sag, height, half width, fade: "fan" is strongest at its start."""
    rows = []

    def add(a, b, sag=(0, 0, 0), high=0.2, wide=0.42, kind="even"):
        # Pulls start around a point, never in it.
        loose = rng.normal(0, 0.75, 3) if kind == "fan" else 0
        rows.append((np.array(a, float) + loose, np.array(b, float), np.array(sag, float), high, wide, kind))

    r = lambda a, b: rng.uniform(a, b)
    for s, k in (("l", 1), ("r", -1)):
        sh, el, ha, hip, knee, ank = (J[f"{s}-{n}"] for n in ("shoulder", "elbow", "hand", "upper-leg", "knee", "ankle"))
        arm, fore = el - sh, ha - el
        pit = sh + arm * 0.16 + np.array([-k * 1.2, 0, -2.3])
        for face in (-1, 1):  # the front of the body looks to -y
            for i in range(6):  # from the armpit over chest and shoulder blade
                turn = np.radians(-68 + 118 * (i + r(-0.3, 0.3)) / 5)
                far = r(4, 8.5) * (1.1 if turn < 0 else 0.7)
                to = pit + np.array([-k * np.cos(turn) * far, face * r(2.0, 3.2), np.sin(turn) * far])
                add(pit + [0, face * 1.4, 0], to, [0, 0, -r(0.2, 0.9)], r(0.12, 0.26), r(0.3, 0.52), "fan")
            for i in range(3):  # and out into the sleeve
                to = sh + arm * r(0.45, 0.8) + np.array([k * r(0.5, 1.6), face * r(0.8, 1.8), r(0.2, 1.4)])
                add(pit + [k * 0.5, face * 1.0, 0], to, [0, 0, 0], r(0.12, 0.22), r(0.28, 0.42), "fan")
        across = np.cross(arm / np.linalg.norm(arm), [0, 1, 0])
        for i in range(9):  # creases in the bend of the elbow, open towards its point
            at = el + (arm if i % 2 else -fore) * -r(0.0, 0.22) * (1 if i % 2 else -1)
            side = 1 if rng.random() < 0.5 else -1
            add(at + [0, -1.6, 0] + across * r(-0.8, 0.8), at + across * side * 1.5 + [0, r(0.2, 1.2), 0] + fore * r(-0.1, 0.1),
                [0, -0.5, 0], r(0.12, 0.24), r(0.24, 0.38), "fan")
        for i in range(8):  # slack above the cuff
            at = el + fore * r(0.62, 0.98)
            turn = r(0, 2 * np.pi)
            d1 = across * np.cos(turn) + np.array([0, np.sin(turn), 0])
            d2 = across * np.cos(turn + 1.7) + np.array([0, np.sin(turn + 1.7), 0])
            add(at + d1 * 1.2, at + d2 * 1.2 + fore * r(-0.1, 0.1), (d1 + d2) * 0.7, r(0.07, 0.16), r(0.2, 0.34))
        crotch = np.array([k * 0.7, hip[1], hip[2] - 3.6])
        if not skirt:
            for face in (-1, 1):
                for i in range(6):  # whiskers from the crotch to the hip, and down the inner thigh
                    turn = np.radians(-80 + 125 * (i + r(-0.3, 0.3)) / 5)
                    far = r(4, 7) if turn > -0.7 else r(5, 10)
                    to = crotch + np.array([k * np.cos(turn) * far, face * 3.2, np.sin(turn) * far])
                    add(crotch + [0, face * 2.2, 0], to, [0, 0, -r(0, 0.8)], r(0.12, 0.26), r(0.32, 0.55), "fan")
            for i in range(10):  # behind and beside the knee
                z, turn = knee[2] + r(-2.6, 2.6), r(-0.4, np.pi + 0.4)
                d = lambda t: np.array([np.cos(t) * 2.4, np.sin(t) * 2.4, 0])
                add([knee[0], knee[1], z] + d(turn), [knee[0], knee[1], z + r(-1.8, 1.8)] + d(turn + r(0.9, 1.8)), d(turn + 0.7) * 0.4,
                    r(0.12, 0.26), r(0.28, 0.46))
            for i in range(4):  # long pulls down the front of thigh and shin
                x = r(-1.4, 1.4)
                add(knee + [x, -2.6, r(1.5, 3)], hip + [k * r(-1, 2), -3.4, -r(3, 7)], [r(-0.6, 0.6), 0, 0], r(0.08, 0.17), r(0.35, 0.6), "fan")
            for i in range(14):  # cloth resting on the shoe
                z, turn = ank[2] + r(0.2, 5.5), r(0, 2 * np.pi)
                d = lambda t: np.array([np.cos(t) * 1.9, np.sin(t) * 1.9, 0])
                add([ank[0], ank[1], z] + d(turn), [ank[0], ank[1], z + r(-1.1, 1.1)] + d(turn + r(1.0, 2.2)), d(turn + 0.8) * 0.5,
                    r(0.1, 0.22), r(0.24, 0.4))
    waist, hips = J["pelvis"], (J["l-upper-leg"] + J["r-upper-leg"]) / 2
    chest = (J["l-shoulder"] + J["r-shoulder"]) / 2
    for i in range(14 if skirt else 34):  # slack in the lower half of a top: most of it at the sides and in the back
        turn = r(0, 2 * np.pi)
        z = hips[2] + (chest[2] - hips[2]) * r(-0.02, 0.5)
        d = lambda t, wide=1.0: np.array([np.cos(t) * 5.2, np.sin(t) * 3.6, 0]) * wide
        long = r(0.5, 1.3)
        add([0, chest[1], z] + d(turn), [0, chest[1], z + r(-2.0, 2.0)] + d(turn + long), d(turn + long / 2) * 0.25 - [0, 0, r(0, 0.8)],
            r(0.08, 0.2), r(0.32, 0.6))
    if skirt:
        count = 22
        for i in range(count):  # drapes, deeper towards the hem
            turn = 2 * np.pi * (i + r(-0.35, 0.35)) / count
            wide, drop = r(1.0, 1.25), r(0.0, 0.3)
            top, end = hips[2] + r(0, 3), low
            d = lambda t, w: np.array([np.cos(t) * 5.4 * w, np.sin(t) * 4.2 * w, 0])
            add([0, hips[1], end] + d(turn, wide), [0, hips[1], top - drop * (top - end)] + d(turn, 1), [0, 0, 0], r(0.16, 0.34), r(0.4, 0.75), "fan")
    return rows


def _slack(where, rng, skirt):
    """Weak, wide unevenness between the folds; no cloth lies as smooth as a mesh."""
    out = np.zeros(len(where))
    for _ in range(26):
        run = rng.normal(0, 1, 3) * ([1, 1, 0.12] if skirt else [0.35, 0.35, 1])
        run *= rng.uniform(0.7, 2.0) / np.linalg.norm(run)
        out += np.sin(where @ run + rng.uniform(0, 6.3) + 0.8 * np.sin(where @ rng.normal(0, 0.4, 3))) * 0.02
    return 0.42 * (np.abs(out) + 0.6 * out)


def _draw(rows, tree, where, normal, n):
    height = np.zeros(n, np.float32)
    for a, b, sag, high, wide, kind in rows:
        t = np.linspace(0, 1, max(6, int(np.linalg.norm(b - a) / 0.35)))[:, None]
        line = a * (1 - t) + b * t + sag * 4 * t * (1 - t)
        away, at = tree.query(line)
        if np.median(away) > REACH * 1.6 or away[:3].min() > REACH * 2.4:
            continue
        line = where[at]
        for _ in range(3):  # onto the cloth, without the steps between texels and layers
            line[1:-1] = (line[:-2] + 2 * line[1:-1] + line[2:]) / 4
        near = tree.query_ball_point(line, 2.8 * wide)
        ids = np.unique(np.concatenate([np.asarray(i, int) for i in near])) if len(near) else []
        if len(ids) == 0:
            continue
        p = where[ids]
        best, at = np.full(len(ids), 1e9), np.zeros(len(ids))
        for i in range(len(line) - 1):
            s = line[i + 1] - line[i]
            f = np.clip((p - line[i]) @ s / max(s @ s, 1e-9), 0, 1)
            v = p - line[i] - f[:, None] * s
            v -= (v * normal[ids]).sum(1, keepdims=True) * normal[ids] * 0.75
            d = (v * v).sum(1)
            use = d < best
            best[use], at[use] = d[use], (i + f[use]) / (len(line) - 1)
        shape = np.minimum(at / 0.22, 1) ** 0.9 * (1 - at) ** 0.7 * 1.3 if kind == "fan" else np.sin(np.pi * at) ** 0.7
        w = wide * (0.7 + 0.5 * at if kind == "fan" else 0.65 + 0.45 * np.sin(np.pi * at))
        q = best / w**2
        height[ids] += high * shape * (np.exp(-q) - 0.42 * np.exp(-q / 3.4))
    return height


def _outline(p, uv, faces):
    """Points along open edges, which are hemmed, and along the seams between two pieces of the pattern."""
    sides = np.concatenate([faces[:, [0, 1]], faces[:, [1, 2]], faces[:, [2, 0]]])
    turn = sides[:, 0, 0] > sides[:, 1, 0]
    sides[turn] = sides[turn][:, ::-1]
    _, of, count = np.unique(sides[:, :, 0], axis=0, return_inverse=True, return_counts=True)
    of = of.reshape(-1)
    # The source numbers some texture points twice, so their places have to tell.
    texture = np.unique(np.column_stack([of, np.rint(uv[sides[:, :, 1]].reshape(-1, 4) * 2048).astype(int)]), axis=0)
    split = np.bincount(texture[:, 0], minlength=len(count)) > 1
    t = np.linspace(0, 1, 9)[None, :, None]

    def points(use):
        e = p[sides[use][:, :, 0]]
        return (e[:, :1] * (1 - t) + e[:, 1:] * t).reshape(-1, 3)

    return points(count[of] == 1), points(split[of] & (count[of] == 2))


def folds(key, fit, p, uv, faces, size, slot, given=None):
    """Normal x, normal y (green up) and occlusion as tiles from 0 to 255. `given` are the tiles of the source: a piece
    of the pattern that has relief of its own keeps it."""
    p = fit.world(np.stack([p[:, 0], -p[:, 2], p[:, 1]], 1))
    uv = uv % 1.0000001
    tri = faces[:, :, 0]
    flat = np.cross(p[tri[:, 1]] - p[tri[:, 0]], p[tri[:, 2]] - p[tri[:, 0]])
    n = np.zeros_like(p)
    for k in range(3):
        np.add.at(n, tri[:, k], flat)
    n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-9)
    data, on = raster(uv, faces[:, :, 1], np.concatenate([p, n], 1)[tri], size)
    place, where, normal = np.nonzero(on), data[on][:, :3].astype(float), data[on][:, 3:].astype(float)
    J, rng = fit.joints, np.random.default_rng(zlib.crc32(key.encode()))
    legs = np.abs(p[(p[:, 2] < J["l-knee"][2] + 6) & (p[:, 2] > J["l-knee"][2] - 1)][:, 0])
    # Cloth right between the knees belongs to a skirt.
    low = p[:, 2].min()
    skirt = slot != "Top" and (("skirt" in key or "dress" in key or "tunic" in key or "kimono" in key) or (len(legs) > 0 and legs.min() < 0.3))
    height = _draw(_strokes(J, rng, low, p[:, 2].max(), skirt), cKDTree(where), where, normal, len(where))
    height = 0.42 * np.tanh(height / 0.42) + _slack(where, rng, skirt)
    hem, seam = _outline(p, uv, faces)
    if len(hem):
        d = cKDTree(hem).query(where)[0]
        height += 0.035 * np.exp(-((d / 0.5) ** 4)) - 0.03 * np.exp(-(((d - 0.62) / 0.06) ** 2))
    if len(seam):
        d = cKDTree(seam).query(where)[0]
        height -= 0.035 * np.exp(-((d / 0.07) ** 2))
    # Beyond the edge of each piece of the pattern everything runs on, or every seam would be a step.
    _, (iy, ix) = distance_transform_edt(~on, return_indices=True)
    h, P = np.zeros((size, size)), np.zeros((size, size, 3))
    h[place], P[place] = height, where
    h, P = h[iy, ix], P[iy, ix]
    inner = lambda f, axis: np.gradient(f, axis=axis)
    long = lambda axis: np.linalg.norm(gaussian_filter(inner(P, axis), (1.5, 1.5, 0)), axis=2)
    du, dv = long(1), long(0)
    floor = np.median(du[on]) * 0.35, np.median(dv[on]) * 0.35
    x, y = -inner(h, 1) / np.maximum(du, floor[0]), inner(h, 0) / np.maximum(dv, floor[1])
    steep = np.sqrt(1 + x * x + y * y)
    x, y = x / steep, y / steep
    texel = np.sqrt(np.median(du[on]) * np.median(dv[on]))
    hollow = gaussian_filter(h, 0.55 / texel) - h
    ao = 255 * np.clip(1 - 2.6 * np.maximum(hollow, 0), 0.45, 1)
    # The outermost texels saw the step at the edge; they and all beyond take after those inside.
    out, (iy, ix) = distance_transform_edt(~binary_erosion(on, iterations=2), return_indices=True)
    out = np.clip(2 - out / 10, 0, 1)
    x, y, ao = x[iy, ix] * out, y[iy, ix] * out, 255 + (ao[iy, ix] - 255) * out
    if given is not None:
        gx, gy, shade = given
        soft = np.hypot(gaussian_filter(gx - 128, 3 * size / 1024), gaussian_filter(gy - 128, 3 * size / 1024)) / 127
        island, count = label(on, np.ones((3, 3)))
        share = np.ones(count + 1)
        for i in range(1, count + 1):
            share[i] = 1 - np.clip((soft[island == i].mean() - 0.02) / 0.03, 0, 1)
        share = share[island]
        x, y, ao = x * share + (gx - 128) / 127, y * share + (gy - 128) / 127, (255 + (ao - 255) * share) * shade / 255
    return 128 + 127 * np.clip(x, -0.9, 0.9), 128 + 127 * np.clip(y, -0.9, 0.9), ao
