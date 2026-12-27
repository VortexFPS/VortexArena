"""lining.py <kit file> ...: give an inward face to the few triangles whose back a player can see.

Plates are shells: the oven leaves out the inner wall where no pose of the clips shows it. A body that has fallen folds
further than any clip, and one could look through a plate from behind. This draws the packed outfit in moments of the
clips and of falls (falls.npz) from all sides and above, at each level of detail, and adds a reversed copy of every
triangle whose back came into view. Vertices are only added at the end of a piece, so tables that count them stay right.

falls.npz: how far each of the donor's joints is from the bind pose, for moments of 40 falls and of aiming, leaning and
switching weapons as the game's own code poses them. Needs no GPU.
"""

import gzip
import struct
import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np

import torso
from rig import Rig

FALLS = Path(__file__).with_name("falls.npz")
SIDES = [(yaw, 8.0) for yaw in range(0, 360, 45)] + [(yaw, 50.0) for yaw in range(0, 360, 90)]
ENOUGH = 4  # pixels of a tenth of a unit


def moments(rig):
    """Skin matrices of falls, live poses and one frame in five of the clips."""
    import crossings

    kept = np.load(FALLS)["skin"].astype(float)
    m = np.tile(np.eye(4), (len(kept), len(rig.names), 1, 1))
    m[:, :kept.shape[1], :3] = kept
    for name, world in zip(torso.MOUNTS, torso.mounts(m @ rig.bind, rig.bind, rig.index)):
        m[:, rig.index[name]] = world @ rig.inverse[rig.index[name]]
    return [*m, *(skin for i, (_, _, skin) in enumerate(crossings.moments(rig)) if i % 5 == 0)]


def unpack(data):
    """The pieces of a MESH block with everything they hold: [name, slot, arrays of the vertices, three lists of triangles]."""
    data, at, out = gzip.decompress(data), 4, []
    for _ in range(struct.unpack_from("<I", data)[0]):
        name, slot, n = struct.unpack_from("<32sBI", data, at)
        at += 37
        arrays, levels = [], []
        for kind, wide in (("<f4", 3), ("<u2", 2), ("<i2", 3), ("<i2", 4), ("u1", 4), ("u1", 4)):
            arrays.append(np.frombuffer(data, kind, n * wide, at).reshape(n, wide))
            at += arrays[-1].nbytes
        for _ in range(3):
            size = struct.unpack_from("<I", data, at)[0]
            levels.append(np.frombuffer(data, "<u2", size, at + 4).reshape(-1, 3).astype(int))
            at += 4 + size * 2
        out.append([name, slot, arrays, levels])
    return out


def pack_again(pieces):
    from pack import cache_order

    out = [struct.pack("<I", len(pieces))]
    for name, slot, arrays, levels in pieces:
        n = len(arrays[0])
        assert n < 65536
        out += [struct.pack("<32sBI", name, slot, n), *(a.tobytes() for a in arrays)]
        for f in levels:
            out += [struct.pack("<I", f.size), (cache_order(f, n) if len(f) else f).astype("<u2").tobytes()]
    return gzip.compress(b"".join(out), 9, mtime=0)


def backs(worn, cloth, level, poses):
    """For each plate, which of its triangles show their back somewhere."""
    import crossings as c

    v, b, q, f, total = [], [], [], [], 0
    for _, _, a, levels in worn + cloth:
        v.append(a[0].astype(float)), b.append(a[4].astype(int)), q.append(a[5] / a[5].sum(1, keepdims=True, dtype=float))
        f.append(levels[level] + total)
        total += len(a[0])
    v, b, q, sizes, f = np.concatenate(v), np.concatenate(b), np.concatenate(q), [len(x) for x in f], np.concatenate(f)
    own = np.arange(len(f))
    room = threading.local()

    def look(task):
        p, mid, side = task
        if not hasattr(room, "depth"):
            size = c.HIGH, c.WIDE
            room.depth, room.seen, room.back = np.empty(size), np.empty(size, int), np.empty(size, bool)
        c.draw((p - mid) @ c.eye(*side).T + (c.WIDE / 2, 0, c.HIGH / 2), f, own, room.depth, room.seen, room.back)
        return np.bincount(room.seen[room.back & (room.seen >= 0)], minlength=len(f))

    most = np.zeros(len(f), int)
    with ThreadPoolExecutor(6) as crew:
        for M in poses:
            p = c.posed(v, b, q, M)
            for hits in crew.map(look, [(p, (p.min(0) + p.max(0)) / 2, side) for side in SIDES]):
                most = np.maximum(most, hits)
    return np.split(most >= ENOUGH, np.cumsum(sizes)[:-1])[: len(worn)]


def line(name, rig=None):
    """Line the plates of the packed outfit; its garment must have been packed before."""
    from pack import DATA, blocks_of, save

    file, suit = DATA / f"{name}.vfk", DATA / f"{name}_suit.vfk"
    poses = moments(rig or Rig().thumbs())
    blocks = blocks_of(file)
    worn, cloth = unpack(blocks["MESH"]), unpack(blocks_of(suit)["MESH"])
    plates = blocks if "HIDE" in blocks else blocks_of(DATA / f"{blocks['BASE'].decode()}.vfk")
    under = np.frombuffer(gzip.decompress(plates["HIDE"]), "<u2") > 0
    start = 0
    for piece in cloth:  # the game leaves out cloth that lies wholly under plates
        hidden = under if len(under) == len(piece[2][0]) else under[start : start + len(piece[2][0])]
        start += len(piece[2][0])
        piece[3] = [f[~hidden[f].all(1)] for f in piece[3]]
    shown = [backs(worn, cloth, level, poses[:: (1, 3, 5)[level]]) for level in range(3)]
    added = [0, 0, 0]
    for i, piece in enumerate(worn):
        faces = [f[s[i]] for f, s in zip(piece[3], shown)]
        used = np.unique(np.concatenate(faces))
        if not len(used):
            continue
        fresh = np.zeros(len(piece[2][0]), int)
        fresh[used] = len(fresh) + np.arange(len(used))
        v, uv, n, t, b, q = piece[2]
        turned = t[used] * np.array((1, 1, 1, -1), t.dtype)
        piece[2] = [np.concatenate(x) for x in ((v, v[used]), (uv, uv[used]), (n, -n[used]), (t, turned), (b, b[used]), (q, q[used]))]
        for level, f in enumerate(faces):
            piece[3][level] = np.concatenate((piece[3][level], fresh[f][:, ::-1]))
            added[level] += len(f)
    save(name, {**blocks, "MESH": pack_again(worn)})
    print(f"{name}: lined", *added, "triangles at the three levels of detail")


if __name__ == "__main__":
    for name in sys.argv[1:]:
        line(name)
