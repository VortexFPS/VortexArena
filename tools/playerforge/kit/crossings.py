"""crossings.py <kit file> ...: where the parts of a packed outfit run into each other, or show their inside, in motion.

A still picture shows one moment. This plays every clip a match uses, draws the outfit from eight sides into a small
buffer of depths and part numbers, and looks for two faults that a player would see:

cross   two parts meet along a line without a step in depth, which they do not do at rest: one has gone through the other
inside  the back of a surface is in view: an open end, or a hole one looks into

Each line of the report names the parts, the worst moment, the length in units (or the area in square units), how many of
the frames have it, and the picture to take of it, as a line for the shot list of ForgeShoot.cs.
A name such as `zenith_m` stands for that file and its suit in data/core.pk3dir/forge. Needs no GPU.
"""

import gzip
import sys
from pathlib import Path

import numpy as np
from numba import njit, prange

from pack import blocks_of, geometry
from rig import Rig

FORGE = Path(__file__).parents[3] / "data/core.pk3dir/forge"
PIXEL = 0.11
WIDE, HIGH = 760, 860
SIDES = [(yaw, 8.0) for yaw in range(0, 360, 45)]
# clip: how many frames to skip between two looks, and its name in the shot list
CLIPS = {
    "idle": (10, "Idle"), "run": (1, "Run"), "runbackwards": (2, "Backpedal"), "strafeleft": (2, "Strafe_left"),
    "straferight": (2, "Strafe_right"), "duckwalk": (2, "Crouch_walk"), "duckidle": (7, "Crouch"), "jump": (12, "Jump"),
    "duckjump": (5, "Crouch_jump"), "melee": (3, "Melee"), "shoot": (1, "Fire"), "draw": (4, "Draw"),
}  # fmt: skip


@njit(cache=True, fastmath=True, nogil=True)
def draw(p, tri, part, depth, seen, back):
    """Nearest surface for every pixel: its depth, its part, and whether its back is what one sees. The figure is looked at along +y."""
    depth[:] = 1e9
    seen[:] = -1
    back[:] = False
    for k in range(len(tri)):
        a, b, c = p[tri[k, 0]], p[tri[k, 1]], p[tri[k, 2]]
        x0, y0, x1, y1, x2, y2 = a[0], a[2], b[0], b[2], c[0], c[2]
        area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0)
        if abs(area) < 1e-9:
            continue
        lo_x, hi_x = max(int(np.ceil(min(x0, x1, x2))), 0), min(int(np.floor(max(x0, x1, x2))), WIDE - 1)
        lo_y, hi_y = max(int(np.ceil(min(y0, y1, y2))), 0), min(int(np.floor(max(y0, y1, y2))), HIGH - 1)
        for y in range(lo_y, hi_y + 1):
            for x in range(lo_x, hi_x + 1):
                u = ((x1 - x) * (y2 - y) - (x2 - x) * (y1 - y)) / area
                v = ((x2 - x) * (y0 - y) - (x0 - x) * (y2 - y)) / area
                w = 1 - u - v
                if u < 0 or v < 0 or w < 0:
                    continue
                d = u * a[1] + v * b[1] + w * c[1]
                # A lined shell has coincident triangles with opposite winding.
                # At equal depth keep the side the renderer actually draws.
                if d < depth[y, x] - 1e-7 or (abs(d - depth[y, x]) <= 1e-7 and area > 0 and back[y, x]):
                    depth[y, x], seen[y, x], back[y, x] = d, part[k], area < 0


@njit(cache=True)
def touching(depth, seen, back, parts, line, place):
    """Adds up, for every pair of parts, the border along which they meet without a step (carried on from both sides), and for each part how much of its back shows."""
    for y in range(2, HIGH - 2):
        for x in range(2, WIDE - 2):
            i = seen[y, x]
            if i < 0:
                continue
            if back[y, x]:
                line[i, i] += 1
                place[i, i, 0] += x
                place[i, i, 1] += y
                continue
            for dx, dy in ((1, 0), (0, 1)):
                j = seen[y + dy, x + dx]
                if j < 0 or j == i or back[y + dy, x + dx]:
                    continue
                if seen[y - dy, x - dx] != i or seen[y + 2 * dy, x + 2 * dx] != j:
                    continue
                a, b = depth[y, x], depth[y + dy, x + dx]
                sa, sb = a - depth[y - dy, x - dx], depth[y + 2 * dy, x + 2 * dx] - b
                # Where the two surfaces really meet, each carried on by one pixel lies on the other.
                if abs(sa) > 3 or abs(sb) > 3 or abs(sa - sb) < 0.35:
                    continue
                if abs((a + 0.5 * sa) - (b - 0.5 * sb)) > 0.3 + 0.25 * abs(sa - sb):
                    continue
                m, n = min(i, j), max(i, j)
                line[m, n] += 1
                place[m, n, 0] += x
                place[m, n, 1] += y


@njit(cache=True, parallel=True, fastmath=True)
def posed(v, b, q, M):
    out = np.empty_like(v)
    for i in prange(len(v)):
        x = y = z = 0.0
        for k in range(4):
            w = q[i, k]
            if w > 0:
                m = M[b[i, k]]
                x += w * (m[0, 0] * v[i, 0] + m[0, 1] * v[i, 1] + m[0, 2] * v[i, 2] + m[0, 3])
                y += w * (m[1, 0] * v[i, 0] + m[1, 1] * v[i, 1] + m[1, 2] * v[i, 2] + m[1, 3])
                z += w * (m[2, 0] * v[i, 0] + m[2, 1] * v[i, 1] + m[2, 2] * v[i, 2] + m[2, 3])
        out[i] = x, y, z
    return out


def eye(yaw, tilt):
    """Turns the figure so that the viewer looks along +y; in pixels. In the clips it faces +x, and the shot list counts the other way."""
    a, t = np.radians(yaw), np.radians(tilt)
    turn = np.array([[np.cos(a), np.sin(a), 0], [-np.sin(a), np.cos(a), 0], [0, 0, 1]])
    nod = np.array([[1, 0, 0], [0, np.cos(t), -np.sin(t)], [0, np.sin(t), np.cos(t)]])
    return nod @ turn / PIXEL


def load(name):
    """Points, joints, shares, triangles, the part of each triangle and the parts' names, armour first."""
    v, b, q, f, part, names = [], [], [], [], [], []
    total = 0
    for file in (FORGE / f"{name}.vfk", FORGE / f"{name}_suit.vfk"):
        if not file.exists():
            continue
        for piece, _, p, joints, shares, tri in geometry(file):
            if tri is None:
                continue
            if file.stem.endswith("_suit"):  # the game leaves out cloth that lies wholly under plates
                plates = blocks_of(FORGE / f"{name}.vfk")
                if "BASE" in plates:  # a refitted outfit borrows all but its shape
                    plates = blocks_of(FORGE / f"{plates['BASE'].decode()}.vfk")
                under = np.frombuffer(gzip.decompress(plates["HIDE"]), "<u2") > 0
                tri = tri[~under[tri].all(1)]
            names.append(piece if not file.stem.endswith("_suit") else "SUIT")
            part.append(np.full(len(tri), len(names) - 1))
            v.append(p), b.append(joints), q.append(shares / shares.sum(1, keepdims=True)), f.append(tri + total)
            total += len(p)
    return np.concatenate(v), np.concatenate(b), np.concatenate(q), np.concatenate(f), np.concatenate(part), names


def moments(rig, clips=CLIPS):
    """Everything that a match shows: what the shot list calls it, the frame, and the skin matrices."""
    for clip, first, number, _ in rig.groups:
        if clip in clips:
            step, title = clips[clip]
            for k in range(0, number, step):
                yield title, k, rig.skin(first + k)


def sweep(name, rig, shown=None):
    v, b, q, f, part, names = load(name)
    eyes = [eye(*s) for s in SIDES]
    depth, seen, back = np.empty((HIGH, WIDE)), np.empty((HIGH, WIDE), int), np.empty((HIGH, WIDE), bool)
    count = len(names)

    def look(M):
        p, out = posed(v, b, q, M), []
        mid = np.array([p[:, 0].mean(), p[:, 1].mean(), 5.7])
        for E in eyes:
            s = (p - mid) @ E.T + (WIDE / 2, 0, HIGH / 2)
            line, place = np.zeros((count, count)), np.zeros((count, count, 2))
            draw(s, f, part, depth, seen, back)
            touching(depth, seen, back, count, line, place)
            place = place / np.maximum(line, 1)[..., None]
            out.append((line, (place - (WIDE / 2, HIGH / 2)) * PIXEL + (0, mid[2])))
        return out, mid

    rest, _ = look(np.tile(np.eye(4), (len(rig.names), 1, 1)))
    calm = np.max([line for line, _ in rest], 0)
    worst, often, frames = {}, {}, 0
    for title, k, M in shown or moments(rig):
        frames += 1
        views, mid = look(M)
        found = set()
        for (yaw, _), (line, place) in zip(SIDES, views):
            more = line - calm
            for i, j in np.argwhere(more > 6):
                size = more[i, j] * (PIXEL**2 if i == j else PIXEL)
                if size < (0.35 if i == j else 0.7):
                    continue
                found.add((i, j))
                if size > worst.get((i, j), (0,))[0]:
                    worst[i, j] = size, title, k, yaw, place[i, j]
        for x in found:
            often[x] = often.get(x, 0) + 1
    rows = []
    for (i, j), (size, title, k, yaw, at) in worst.items():
        share = often[i, j] / frames
        kind = "inside" if i == j else "cross "
        who = names[i] if i == j else f"{names[i]} x {names[j]}"
        rows.append((size * (0.3 + share), f"{kind} {who:34s} {size:5.1f}  {share:4.0%}  action={title} frame={k} yaw={(90 - yaw) % 360} x={at[0]:.1f} y={at[1]:.1f} span=14"))
    return [text for _, text in sorted(rows, reverse=True)]


if __name__ == "__main__":
    rig = Rig().thumbs()
    for name in sys.argv[1:]:
        print(f"== {name}", flush=True)
        rows = sweep(name, rig)
        # cloth lies on plates and plates on cloth all the time: only what shows its back counts there
        rows = [r for r in rows if " x SUIT" not in r]
        print("\n".join(rows[:40]), flush=True)
