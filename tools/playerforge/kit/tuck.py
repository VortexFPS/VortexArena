"""tuck.py <kit file> ...: draw the parts of a waist in where another part slides over them.

The waist is a stack of shells round the spine: rib cage and belt outside, lames below them, a rubber core inside. Each
plate turns stiffly with its own mount and the core bends, so in motion an inner part can swell out through the one that
covers it. Here every part is put into the poses that a match shows (falls.npz) and measured, in the space of each part
that lies over it, against the outside of that part. What sticks out is drawn in towards the spine in the file itself:
the pictures stay as they are. The depth is one smooth map over angle and height, so a plate keeps its thickness and
nothing gets a step. It is limited (ORDER): a waist drawn in until nothing ever touches looks hollow at rest.

Run it after `pack.py armour` or `refit.py`, before `lining.py`, and once only: where the limit holds,
a second run would draw the parts in further. `dry` as an argument only prints the depths. Needs no GPU.
"""

import sys

import numpy as np
from scipy import ndimage as nd

import lining
from rig import Rig

AXIS = -0.9  # y of the line that the shells lie round
TURN, STEP = 2.0, 0.1  # degrees, units: the cells of a map
LOW, HIGH = 9.0, 24.0
SLOPE = 0.55  # units of depth per unit along the part
# Outermost first, with the most a part may be drawn in: a plate less than the core, or its outline would change at rest.
# Not every kit gains: Cipher's waist is open in front, and drawn in it leaves a gap at the belt for no fewer crossings.
ORDER = {
    "vesper": {"chest": 0, "back": 0, "belt": 0, "abdomen_lame0": 0.4, "abdomen_lame1": 0.45, "abdomen_spear": 0.45, "abdomen_bone": 0.45, "abdomen": 1.2},
    "wisp": {"chest": 0, "back": 0, "straps": 0, "belt": 0, "abdomen_lame0": 0.75, "abdomen_lame1": 0.75, "abdomen_lame2": 0.75, "abdomen": 1.6},
}
# Per kit: the room between two parts that slide on each other, and the share of the poses that is to be free of
# crossings (the last few can cost too deep a hollow).
ROOM = {"vesper": (0.05, 0.97), "wisp": (0.08, 0.99)}
DEAD = 160  # so many of the moments in falls.npz are falls, where nothing hangs as it should; the rest is a match
SHAPE = int(360 / TURN), int((HIGH - LOW) / STEP)


def polar(p):
    """Angle, height and distance from the axis."""
    x, y = p[..., 0], p[..., 1] - AXIS
    return np.degrees(np.arctan2(x, -y)) % 360, p[..., 2], np.hypot(x, y)


def cells(a, z):
    return (a / TURN).astype(int) % SHAPE[0], np.floor((z - LOW) / STEP).astype(int)


def outside(v, f):
    """How far from the axis a part reaches, for every angle and height; infinite where it is not."""
    a, b, c = v[f[:, 0]], v[f[:, 1]], v[f[:, 2]]
    n = np.ceil(np.maximum(np.linalg.norm(b - a, axis=1), np.linalg.norm(c - a, axis=1)) / 0.07).astype(int).clip(1, 60)
    out = np.full(SHAPE, -np.inf)
    for k in np.unique(n):
        i, j = np.array([(i, j) for i in range(k + 1) for j in range(k + 1 - i)]).T / k
        s = n == k
        p = a[s, None] * (1 - i - j)[:, None] + b[s, None] * i[:, None] + c[s, None] * j[:, None]
        t, z, r = polar(p.reshape(-1, 3))
        u, w = cells(t, z)
        ok = (w >= 0) & (w < SHAPE[1])
        np.maximum.at(out, (u[ok], w[ok]), r[ok])
    out[out < 0] = np.inf
    return nd.minimum_filter(out, (3, 3), mode=("wrap", "nearest"))


def stiff(piece, M):
    """The matrices of a part that moves in one piece."""
    b, q = piece[2][4], piece[2][5] / 255.0
    w = np.zeros(M.shape[1])
    np.add.at(w, b.ravel(), q.ravel())
    return np.tensordot(M, w / w.sum(), (1, 0))


def excess(piece, over, M, room):
    """How far a part sticks out of the one over it: cells of its own map, for every pose."""
    v, b, q = piece[2][0].astype(float), piece[2][4], piece[2][5] / 255.0
    wall = outside(over[2][0].astype(float), over[3][0]) - room
    a, z, _ = polar(v)
    u, w = cells(a, z)
    own = (w >= 0) & (w < SHAPE[1])
    out = np.zeros((len(M), *SHAPE), "f4")
    for k, (m, back) in enumerate(zip(M, np.linalg.inv(stiff(over, M)))):
        t = np.einsum("vk,vkij->vij", q, (back @ m)[b])
        a, z, r = polar(np.einsum("vij,vj->vi", t[:, :3, :3], v) + t[:, :3, 3])
        i, j = cells(a, z)
        ok = own & (j >= 0) & (j < SHAPE[1])
        np.maximum.at(out[k], (u[ok], w[ok]), np.maximum(r[ok] - wall[i[ok], j[ok]], 0))
    return out


def eased(need):
    """The least map that covers the depths and nowhere rises faster than SLOPE."""
    wide = 3 * need.max() / SLOPE
    n = int(wide / STEP) + 1
    out = np.pad(need, ((60, 60), (0, 0)), mode="wrap")
    across = np.radians(TURN) * 4.5  # units per cell, at a usual distance from the axis
    for _ in range(n):
        old = out
        for axis, unit in ((0, across), (1, STEP)):
            for way in (1, -1):
                out = np.maximum(out, np.roll(old, way, axis) - SLOPE * unit)
        if np.abs(out - old).max() < 1e-4:
            break
    return nd.gaussian_filter(out, (0.35 / across, 0.35 / STEP), mode="nearest")[60:-60]


def normals(v, f):
    n = np.zeros_like(v)
    c = np.cross(v[f[:, 1]] - v[f[:, 0]], v[f[:, 2]] - v[f[:, 0]])
    for k in range(3):
        np.add.at(n, f[:, k], c)
    return n


def draw_in(piece, depth):
    """Move the points, and turn normals and tangents as the surface turns."""
    v, uv, n, t, b, q = piece[2]
    p = v.astype(float)
    a, z, r = polar(p)
    at = np.array([(a / TURN - 0.5) % SHAPE[0], np.clip((z - LOW) / STEP - 0.5, 0, SHAPE[1] - 1)])
    d = np.minimum(nd.map_coordinates(depth, at, order=1, mode="grid-wrap"), r * 0.6)
    moved = p.copy()
    moved[:, :2] -= (p[:, :2] - (0, AXIS)) / np.maximum(r, 1e-6)[:, None] * d[:, None]
    f = piece[3][0]
    _, same = np.unique(np.round(p, 3), axis=0, return_inverse=True)
    lines = []
    for x in (p, moved):
        m = np.zeros((same.max() + 1, 3))
        np.add.at(m, same.ravel(), normals(x, f))
        lines.append(m[same.ravel()])
    size = [np.linalg.norm(x, axis=1, keepdims=True) for x in lines]
    ok = (size[0][:, 0] > 1e-9) & (size[1][:, 0] > 1e-9) & (d > 1e-3)
    from torso import swing

    R = np.tile(np.eye(3), (len(p), 1, 1))
    R[ok] = swing(lines[0][ok], lines[1][ok])
    whole = lambda x: np.round(np.einsum("vij,vj->vi", R, x[:, :3].astype(float))).clip(-32767, 32767)
    piece[2] = [moved.astype("<f4"), uv, whole(n).astype("<i2"), np.c_[whole(t), t[:, 3]].astype("<i2"), b, q]


def tuck(name, rig):
    from pack import DATA, blocks_of

    file = DATA / f"{name}.vfk"
    blocks = blocks_of(file)
    pieces = lining.unpack(blocks["MESH"])
    named = {p[0].rstrip(b"\0").decode(): p for p in pieces}
    kit = name.rsplit("_", 1)[0]
    order, (room, often) = ORDER[kit], ROOM[kit]
    M = np.array(lining.moments(rig)[DEAD:])
    rest = np.tile(np.eye(4), (1, len(rig.names), 1, 1))
    over = []
    for part, most in order.items():
        if part not in named:
            continue
        if most:
            need = np.zeros(SHAPE)
            for other in over:
                now = excess(named[part], named[other], np.concatenate((rest, M)), room)
                # what lies outside at rest does so by design: only count what motion adds
                worst = np.maximum(np.quantile(now[1:], often, axis=0) - now[0], 0)
                if worst.max() > 0.05:
                    print(f"  {part} under {other}: out at rest {now[0].max():.2f}, in motion {now[1:].max():.2f}; asks for {worst.max():.2f} of {most} allowed")
                need = np.maximum(need, worst)
            if need.max() > 0.02:
                draw_in(named[part], eased(np.minimum(need, most)))
        over.append(part)
    return blocks, pieces


if __name__ == "__main__":
    rig = Rig().thumbs()
    dry = "dry" in sys.argv
    from pack import save

    for name in sys.argv[1:]:
        if name == "dry":
            continue
        print(f"== {name}")
        blocks, pieces = tuck(name, rig)
        if not dry:
            save(name, {**blocks, "MESH": lining.pack_again(pieces)})
