"""pack.py rig | armour <kit> [name] | suit <kit> [name]: write what oven.py and suit.py baked as game data.

rig      forge/rig.iqm, the donor's skeleton and every animation frame with the corrected arms
armour   forge/<name>.vfk, the plates of one kit for one body, or a piece of gear
suit     forge/<name>_suit.vfk, the garment under them

A .vfk file is a tagged list of blocks (4 letters, length, bytes). MESH is gzipped geometry in the rig's bind
pose; the others are grey WebP pictures of the baked detail and one lossless picture of the materials.
"""

import ast
import functools
import gzip
import io
import os
import struct
import sys
from pathlib import Path

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd
from PIL import Image

import torso
import clear
import oven
from body import Body
from emblems import EMBLEMS
from oven import GROUPS, OUT, group, openness, raster
from rig import DONOR, ROOT, Rig, mirrored

DATA = ROOT / "data/core.pk3dir/forge"
SHADE = 512  # side of one tile of the shade that armour throws on the suit


# ---- skeleton ----------------------------------------------------------------------------------------------

def quats(m):
    """Rotation matrices to quaternions, batched."""
    from scipy.spatial.transform import Rotation

    return Rotation.from_matrix(m.reshape(-1, 3, 3)).as_quat().reshape(*m.shape[:-2], 4)


def write_rig():
    """The donor file without its mesh; the limbs' joints and their children get new tracks, and ours are added."""
    d = DONOR.read_bytes()
    h = list(struct.unpack_from("<27I", d, 16))
    old, new = Rig(arms=False), Rig().thumbs()
    joints = [list(struct.unpack_from("<Ii10f", d, h[14] + 48 * i)) for i in range(h[13])]
    poses = [list(struct.unpack_from("<iI20f", d, h[16] + 88 * i)) for i in range(h[15])]
    raw = np.frombuffer(d, "<u2", h[19] * h[20], h[21]).reshape(h[19], h[20])

    def local(m):
        out = m.copy()
        for i, p in enumerate(new.parents):
            if p >= 0:
                out[..., i, :, :] = np.linalg.inv(m[..., p, :, :]) @ m[..., i, :, :]
        return out

    count = len(old.names)
    text = d[h[4] : h[4] + h[3]]
    for i in range(count, len(new.names)):
        joints.append([len(text), new.parents[i], *[0.0] * 10])
        poses.append([new.parents[i], 0, *[0.0] * 20])
        text += new.names[i].encode() + b"\0"
    moved = [i for i in range(len(new.names)) if i >= count or np.abs(new.frames[:, i] - old.frames[:, i]).max() > 1e-6 or
             (new.parents[i] >= 0 and np.abs(new.frames[:, new.parents[i]] - old.frames[:, new.parents[i]]).max() > 1e-6)]
    lb, lf = local(new.bind[None])[0], local(new.frames)
    columns, k = [], 0
    for j, p in enumerate(poses):
        n = bin(p[1]).count("1")
        if j not in moved:
            columns.append(raw[:, k : k + n])
        else:
            scale = np.linalg.norm(lf[:, j, :3, :3], axis=1)
            q = quats(lf[:, j, :3, :3] / scale[:, None])
            q = np.where((q[:, 3:] > 0), -q, q)  # the format keeps w negative
            for i in range(1, len(q)):  # no jumps between neighbouring frames of a clip
                if (q[i] * q[i - 1]).sum() < 0 and abs(q[i, 3]) < 0.02:
                    q[i] = -q[i]
            c = np.c_[lf[:, j, :3, 3], q, scale]
            assert np.abs(scale - 1).max() < 2e-3, (new.names[j], np.abs(scale - 1).max())
            c[:, 7:] = 1
            lo, hi = c.min(0), c.max(0)
            use = hi - lo > 1e-5
            p[1] = int(sum(1 << i for i in range(10) if use[i]))
            for i in range(10):
                p[2 + i] = float(lo[i] if use[i] else c[0, i])
                p[12 + i] = float((hi[i] - lo[i]) / 65535 if use[i] else 0)
            columns.append(np.round((c[:, use] - lo[use]) / ((hi - lo)[use] / 65535)).astype("<u2"))
            s = np.linalg.norm(lb[j, :3, :3], axis=0)
            r = quats(lb[j, :3, :3] / s)
            joints[j][2:] = [*map(float, lb[j, :3, 3]), *map(float, -r if r[3] > 0 else r), 1.0, 1.0, 1.0]
        k += n
    frames = np.concatenate(columns, 1).astype("<u2")
    out = io.BytesIO()
    out.write(b"\0" * 124)
    H = [0] * 27
    H[0] = 2

    def put(b, n, count, at):
        while out.tell() % 4:
            out.write(b"\0")
        H[count], H[at] = n, out.tell()
        out.write(b)

    put(text, len(text), 3, 4)
    put(b"".join(struct.pack("<Ii10f", *j) for j in joints), len(joints), 13, 14)
    put(b"".join(struct.pack("<iI20f", *p) for p in poses), len(poses), 15, 16)
    put(d[h[18] : h[18] + 20 * h[17]], h[17], 17, 18)
    put(frames.tobytes(), len(frames), 19, 21)
    H[20] = frames.shape[1]
    H[1] = out.tell()
    out.seek(0)
    out.write(b"INTERQUAKEMODEL\0" + struct.pack("<27I", *H))
    (DATA / "rig.iqm").write_bytes(out.getvalue())
    # read it back with the same reader and compare
    import shutil, tempfile

    with tempfile.TemporaryDirectory() as t:
        path = Path(t) / "rig.iqm"
        path.write_bytes(out.getvalue())
        shutil.copy(str(DONOR) + ".framegroups", str(path) + ".framegroups")
        back = Rig(path, arms=False)
    e = np.abs(back.frames[..., :3, 3] - new.frames[..., :3, 3]).max()
    r = np.abs(back.frames[..., :3, :3] - new.frames[..., :3, :3]).max()
    b = np.abs(back.bind - new.bind).max()
    print(f"rig: {len(moved)} joints re-tracked, {len(out.getvalue()) / 1024:.0f} KB; position error {e:.4f}, rotation {r:.5f}, bind {b:.6f}")
    assert e < 0.02 and r < 2e-3 and b < 1e-4


# ---- geometry ----------------------------------------------------------------------------------------------

def skinned(w, names):
    """Dense weights to four bytes of joints and four bytes of shares that sum to 255."""
    k = np.argsort(-w, axis=1)[:, :4]
    s = np.take_along_axis(w, k, 1)
    s = s / s.sum(1, keepdims=True)
    q = np.floor(s * 255 + 0.5).astype(int)
    q[:, 0] += 255 - q.sum(1)
    k[q == 0] = 0
    return k.astype("u1"), q.astype("u1")


def rest(v, n, t, b, q, body, rig):
    """From the A pose the kit was made in to the rig's bind pose, by the exact inverse of the game's skinning."""
    M = body.pose @ np.linalg.inv(rig.bind)
    m = np.einsum("vk,vkij->vij", q / 255.0, M[b])
    r = np.linalg.inv(m)
    p = np.einsum("vij,vj->vi", r[:, :3, :3], v) + r[:, :3, 3]
    n = np.einsum("vji,vj->vi", m[:, :3, :3], n)
    x = np.einsum("vij,vj->vi", r[:, :3, :3], t[:, :3])
    nl = np.linalg.norm(n, axis=1, keepdims=True)
    n = np.where(nl > 1e-9, n / np.maximum(nl, 1e-9), np.array((0.0, 0.0, 1.0)))
    x -= n * (x * n).sum(1, keepdims=True)
    xl = np.linalg.norm(x, axis=1, keepdims=True)
    x = np.where(xl > 1e-9, x / np.maximum(xl, 1e-9), np.cross(n, np.where(np.abs(n[:, :1]) < 0.9, (1.0, 0.0, 0.0), (0.0, 0.0, 1.0))))
    return p, n, np.c_[x, t[:, 3]]


def cache_order(faces, count):
    """Keep neighbouring triangles together in the GPU vertex cache. Preserve winding and UV seams."""
    from meshoptimizer import optimize_vertex_cache

    indices = np.ascontiguousarray(faces, dtype=np.uint32).ravel()
    ordered = np.empty_like(indices)
    if indices.size:
        optimize_vertex_cache(ordered, indices, indices.size, count)
    return ordered


def pieces_block(items, kit=None):
    """Every piece: name, slot, vertices, three lists of triangles."""
    out = io.BytesIO()
    out.write(struct.pack("<I", len(items)))
    small = lambda a: np.clip(np.round(a * 32767), -32767, 32767).astype("<i2")
    for name, slot, v, n, t, uv, b, q, lods in items:
        if kit == "zenith" and name in ("abdomen_plate", "abdomen_tail"):
            # The long plates lift clear of the cloth on deep bends. Give just
            # these two shells an inward face without disabling culling for the kit.
            lods = [np.vstack((f, f[:, ::-1].astype(int) + len(v))) for f in lods]
            v, uv, b, q = (np.vstack((x, x)) for x in (v, uv, b, q))
            n = np.vstack((n, -n))
            t = np.vstack((t, t * (1, 1, 1, -1)))
        assert len(v) < 65536 and len(name) < 32
        # Keep vertex numbers stable: the cover and grip tables reference suit vertices.
        out.write(struct.pack("<32sBI", name.encode(), slot, len(v)))
        out.write(v.astype("<f4").tobytes())
        out.write(np.clip(np.round(uv * 65535), 0, 65535).astype("<u2").tobytes())
        out.write(small(n).tobytes())
        out.write(small(t).tobytes())
        out.write(b.tobytes() + q.tobytes())
        for f in lods:
            out.write(struct.pack("<I", f.size))
            out.write(cache_order(f, len(v)).astype("<u2").tobytes())
    return gzip.compress(out.getvalue(), 9, mtime=0)


def grey(a, quality=90):
    """One grey picture as WebP: at the same error it takes little more than half of what JPEG takes."""
    b = io.BytesIO()
    Image.fromarray(a).convert("RGB").save(b, "WEBP", quality=quality, method=6)
    return b.getvalue()


def exact(a):
    """A picture of numbers, which must come back unchanged."""
    b = io.BytesIO()
    Image.fromarray(np.dstack([a] * 3), "RGB").save(b, "WEBP", lossless=True, quality=90, method=6)
    return b.getvalue()


def byte(a, lo, hi):
    return np.clip(np.round((a - lo) / (hi - lo) * 255), 0, 255).astype("u1")


def pictures(m):
    m = {k: m[k] for k in m.files}
    m = {k: a.astype("f4") if a.dtype == np.float16 else a for k, a in m.items()}
    tint = {}
    if "tint" in m:  # colour variation of skin, eyes and dyed cloth: a multiplier in linear light, 0..2, of the helmet's tile only
        _, _, w, h = oven.REGIONS["helmet"]
        a = m["tint"][: h * len(m["ao"]) // 2048, : w * len(m["ao"]) // 2048]
        a = byte(np.sqrt(np.clip(a, 0, 2) / 2), 0, 1)
        # hairs over the skin: how much of a texel they cover, how light they are; none on dyed cloth
        k = m["strand"][: a.shape[0], : a.shape[1]] if "strand" in m else np.dstack([np.zeros(a.shape[:2]), np.ones(a.shape[:2])])
        hair = byte(k[:, :, 0], 0, 1), byte(np.sqrt(np.clip(k[:, :, 1], 0, 2) / 2), 0, 1)
        tint["TINT"] = grey(np.concatenate([a[:, :, i] for i in range(3)] + list(hair)), 90)
    return {
        **tint,
        "NRMX": grey(byte(m["normal"][:, :, 0], -1, 1), 95),
        "NRMY": grey(byte(m["normal"][:, :, 1], -1, 1), 95),
        "SHAD": grey(byte(m["ao"], 0, 1), 90),
        "EDGE": grey(byte(m["edge"], -1, 1), 88),
        "BULG": grey(byte(m["bulge"], -1, 1), 88),
        "SLOT": exact(m["slot"]),
        **({"SEAM": exact(m["seam"])} if "seam" in m else {}),
    }


def save(name, blocks):
    DATA.mkdir(parents=True, exist_ok=True)
    out = b"VFK1" + b"".join(k.encode() + struct.pack("<I", len(b)) + b for k, b in blocks.items())
    (DATA / f"{name}.vfk").write_bytes(out)
    print(f"{name}.vfk: {len(out) / 1048576:.2f} MB  " + ", ".join(f"{k} {len(b) // 1024}" for k, b in blocks.items()))


# ---- the plates --------------------------------------------------------------------------------------------

def nodded(v, n, t, turn):
    """A head that looks down by so many degrees: all of it turns about a line through the ears, the neck less and less."""
    a = np.radians(turn) * np.clip((v[:, 2] - 29.6) / 1.8, 0, 1) ** 1.5
    c, s = np.cos(a), np.sin(a)
    roll = lambda p: np.c_[p[:, 0], c * p[:, 1] - s * p[:, 2], s * p[:, 1] + c * p[:, 2]]
    at = np.array((0, 0.4, 32.6))
    return roll(v - at) + at, roll(n), np.c_[roll(t[:, :3]), t[:, 3]]


def armour(kit, name=None):
    module = oven.load(kit)
    rig, body = module.R, module.B
    z, m = np.load(OUT / kit / "mesh.npz"), np.load(OUT / kit / "maps.npz")
    order = list(GROUPS)
    gear = getattr(module, "CLASS", "") == "Gear"
    if not gear:
        over = getattr(module, "SUIT", kit)  # a kit of heads only is worn over any garment; they are all one mesh
        cover, grip, shade = over_suit(kit, body, over, getattr(module, "BARE", None))
        worn = cloth_weights(over, grip, rig)
    items = []
    for k in z["names"]:
        k = str(k)
        v, n, t, uv = (z[f"{k}.{a}"].astype(float) for a in ("v", "n", "t", "uv"))
        w = ast.literal_eval(str(z[k + ".w"]))
        if hasattr(module, "NOD") and k != "helmet_gaiter":
            v, n, t = nodded(v, n, t, module.NOD)
        dense = np.zeros((len(v), len(rig.names)))
        if not isinstance(w, dict):  # webbing lies on the cloth and moves with it
            dense[:] = lying(worn, v, w)
        else:
            for bone, share in w.items():
                dense[:, rig.index[bone]] = share
        if (mount := torso.bind(kit, k, v, rig)) is not None:
            dense = mount
        b, q = skinned(dense, rig.names)
        p, n, t = rest(v, n, t, b, q, body, rig)
        base = k[:-2] if k.endswith(("_L", "_R")) else k
        items.append((k, order.index(group(base)), p, n, t, uv, b, q, [z[f"{k}.f{i}"] for i in range(3)]))
    if gear:
        return save(name or kit, {"MESH": pieces_block(items), **pictures(m)})
    hold = b"".join(struct.pack("<I", len(g)) + g.tobytes() for g in grip)
    save(name or kit, {"MESH": pieces_block(items, kit), "HIDE": gzip.compress(cover.astype("<u2").tobytes(), 9, mtime=0),
                       "GRIP": gzip.compress(hold, 9, mtime=0),
                       **pictures(m), "OVER": grey(byte(shade, 0, 1), 88)})


@functools.lru_cache
def NAMES():
    """The rig's joints in order."""
    return Rig().names


def across(names):
    """For every joint, the index of the one on the other side."""
    names = [str(a) for a in names]
    left = {mirrored(a): a for a in names if mirrored(a) != a and mirrored(a) in names}
    return [names.index(left.get(a) or (mirrored(a) if mirrored(a) in names else a)) for a in names]


def sewn(kit):
    """A garment's half mesh, made to meet its mirror image: along the middle both halves must move as one.

    Between the legs the nearest bone changes sides from one stitch to the next. Left so, the two halves go with one
    leg each and daylight shows through the seam; the middle goes with both, and the cloth beside it eases over."""
    with np.load(OUT / kit / "suit_mesh.npz") as z:
        s = {k: z[k] for k in z.files}
    v, n, w, swap = s["v"].copy(), s["n"].astype(float), s["w"].astype(float), across(s["names"])
    far = np.abs(v[:, 0])
    k = np.clip(1 - far / 1.4, 0, 1)
    k = (k * k * (3 - 2 * k))[:, None]
    w = w * (1 - k) + (w + w[:, swap]) / 2 * k
    seam = np.nonzero(far < 5e-3)[0]
    v[seam, 0] = n[seam, 0] = 0
    n[seam] /= np.linalg.norm(n[seam], axis=1, keepdims=True)
    for i in seam:  # four bones to a vertex, in whole bytes, the same on both sides
        row, room, keep = w[i], 4, {}
        for j in np.argsort(-row):
            pair = {int(j), swap[j]}
            if row[j] > 0.01 and not pair & keep.keys() and len(pair) <= room:
                keep.update({a: row[j] for a in pair})
                room -= len(pair)
        total = sum(keep.values())
        q = {a: round(x / total * 255) for a, x in keep.items()}
        middle = [a for a in q if swap[a] == a]
        if middle:
            q[max(middle, key=q.get)] += 255 - sum(q.values())
        w[i] = 0
        for a, x in q.items():
            w[i, a] = x / sum(q.values())
    # Older cloth bakes predate the plate mounts, which only append joints.
    assert list(s["names"]) == NAMES()[:w.shape[1]]
    s["names"] = np.array(NAMES())
    w = np.pad(w, ((0, 0), (0, len(NAMES()) - w.shape[1])))
    s["v"], s["n"], s["w"] = v, n.astype("f4"), w.astype("f4")
    return s


HELD = np.dtype([("vertex", "<u2"), ("a", "u1"), ("b", "u1"), ("share", "u1"), ("amount", "u1"), ("press", "u1")])


def gripped(w, grip):
    """The suit's dense weights (both halves) after the plates over it have taken hold, as ForgeMesh.Equip does it."""
    total, pull = np.zeros(len(w)), np.zeros_like(w)
    for g in grip:
        k, share = g["amount"] / 255, g["share"] / 255
        np.add.at(total, g["vertex"], k)
        np.add.at(pull, (g["vertex"], g["a"]), k * share)
        np.add.at(pull, (g["vertex"], g["b"]), k * (1 - share))
    f = np.maximum(total, 1)[:, None]
    return w * (1 - total[:, None] / f) + pull / f


def cloth_weights(kit, grip, rig):
    """A function that gives points the weights of the suit next to them."""
    from scipy.spatial import cKDTree

    s = sewn(kit)
    v, w = s["v"].astype(float), s["w"].astype(float)
    assert list(s["names"]) == rig.names
    tree = cKDTree(np.r_[v, v * (-1, 1, 1)])
    w = gripped(np.r_[w, w[:, across(s["names"])]], grip)

    def at(p):
        d, i = tree.query(p, 8)
        f = 1 / (d + 0.05) ** 2
        return (w[i] * f[:, :, None]).sum(1) / f.sum(1, keepdims=True)

    return at


def lying(worn, v, weights):
    """Weights of a piece that bends. "suit": every point goes with the cloth next to it. A list of "suit" and points: a
    chain whose links each stay stiff round their point, with a little of what their neighbours do. A list of "run", a
    point, a direction, two stations along it and two sets of bones: a sleeve that goes with the first set up to the
    first station, with the second set from the second one on, and turns evenly between them."""
    from scipy.spatial import cKDTree

    if weights[0] == "skin":
        import faces

        return faces.weights(weights[1], v)
    if weights[0] == "run":
        _, at, w, t0, t1, *ends = weights
        t = np.clip(((v - np.array(at)) @ np.array(w, float) - t0) / (t1 - t0), 0, 1)
        t = t * t * (3 - 2 * t)
        out = np.zeros((len(v), len(NAMES())))
        for share, bones in zip((1 - t, t), ends):
            for bone, x in bones.items():
                out[:, NAMES().index(bone)] += share * x
        return out
    dense = worn(v)
    if weights == "suit":
        return dense
    at = np.array(weights[1:], float)
    own = cKDTree(at).query(v)[1]
    mean = np.zeros((len(at), dense.shape[1]))
    np.add.at(mean, own, dense)
    count = np.bincount(own, minlength=len(at))
    near = np.exp(-(((at[:, None] - at[None]) ** 2).sum(2)) / (2 * 1.3 ** 2)) * (count > 0)
    mean /= np.maximum(count, 1)[:, None]
    return (near @ mean / near.sum(1, keepdims=True))[own]


def over_suit(kit, body, over=None, bare=None):
    """What each armour slot does to the suit under it: vertices out of sight, vertices it takes hold of (they move
    with the plate and are pressed inward, so cloth cannot swell through when the body turns), and shade as a
    stack of tiles.

    Only cloth that moves with the plate anyway is hidden or taken hold of. At a joint the cloth belongs to two
    bones: tied to one plate it would be torn off its neighbour, and gone it would leave a hole when the limb bends.
    """
    from scipy.spatial import cKDTree

    rig = Rig()
    parts = np.load(OUT / kit / "mesh.npz")
    s = sewn(over or kit)
    blocks = np.load(OUT / kit / "blocks.npz")
    shape = tuple(np.ceil((oven.HI - oven.LO) / oven.STEP).astype(int) + 1)
    V, N, uv, F = s["v"].astype(float), s["n"].astype(float), s["uv"], s["f0"].astype(int)
    loose = s["w"].astype(float)
    loose = loose, loose[:, across(s["names"])]
    where, bary = np.full((SHADE, SHADE), -1, np.int64), np.zeros((SHADE, SHADE, 3))
    raster(uv.astype(float), F, SHADE, where, bary)
    y, x = np.nonzero(where >= 0)
    f, b = F[where[y, x]], bary[y, x][:, :, None]
    P, Nt = (V[f] * b).sum(1), (N[f] * b).sum(1)
    Nt /= np.maximum(np.linalg.norm(Nt, axis=1, keepdims=True), 1e-9)
    same = {}  # vertices at one place, across texture seams
    for i, key in enumerate(map(tuple, np.round(V * 512).astype(int))):
        same.setdefault(key, []).append(i)
    first = np.arange(len(V))
    for ids in same.values():
        first[ids] = ids[0]
    e = first[F]
    e = np.unique(np.sort(np.r_[e[:, :2], e[:, 1:], e[:, [2, 0]]], 1), axis=0)
    cover, grip = np.zeros((2, len(V)), int), []
    tiles = np.ones((len(GROUPS), SHADE, SHADE), "f4")
    from scipy.ndimage import distance_transform_edt

    mask = np.zeros((SHADE, SHADE), bool)
    mask[y, x] = True
    near = tuple(distance_transform_edt(~mask, return_distances=False, return_indices=True))
    for g, names in enumerate(GROUPS):
        grid = cp.full(shape, 4.0, "f4")
        for key in blocks.files:
            piece, i, what = key.split("|")
            if what != "at" or group(piece) != names:
                continue
            at, d = blocks[key], cp.asarray(blocks[f"{piece}|{i}|d"])
            w = tuple(slice(a, a + k) for a, k in zip(at, d.shape))
            grid[w] = cp.minimum(grid[w], d)
        grip.append(np.zeros(0, HELD))
        if float(grid.min()) >= 0:
            continue
        at, bones = [], []  # what the plates of this slot hang on
        for k in map(str, parts["names"]):
            w = ast.literal_eval(str(parts[k + ".w"]))
            if group(k[:-2] if k.endswith(("_L", "_R")) else k) != names:
                continue
            at.append(parts[k + ".v"])
            if not isinstance(w, dict):  # webbing and leather move with the cloth under them
                bones.append(np.tile((255, 255, 0), (len(at[-1]), 1)))
                continue
            (a, i), (b, j) = (sorted(((-x, rig.index[bone]) for bone, x in w.items())) + [(0, 0)])[:2]
            bones.append(np.tile((i, j, round(-a / -(a + b) * 255) if a + b else 255), (len(at[-1]), 1)))
        at, bones = cKDTree(np.concatenate(at)), np.concatenate(bones)
        a = cp.asnumpy(grid)
        d = distance_transform_edt(a > 0).astype("f4") * oven.STEP
        true = cp.asarray(np.where(a > 0.25, np.maximum(d - 0.5 * oven.STEP, 0.05), np.minimum(a, d + 0.01)).astype("f4"))
        for side, flip in ((0, 1), (1, -1)):
            G = true if flip > 0 else cp.ascontiguousarray(true[::-1])
            # only plates close by count, never the far side of the body
            free = openness(V + N * 0.1, N, G, reach=3.0, rays=128)
            free = (np.bincount(first, free, len(V)) / np.maximum(np.bincount(first, None, len(V)), 1))[first]
            inside = cp.asnumpy(nd.map_coordinates(G, cp.asarray(((V + N * 0.35 - oven.LO) / oven.STEP).T, "f4"), order=1, mode="nearest")) < -0.05
            inside = (np.bincount(first, inside, len(V)) > 0)[first]
            hold = np.where(inside, 1, np.clip((0.75 - free) / 0.35, 0, 1))
            for _ in range(3):
                t, c = hold.copy(), np.ones(len(V))
                for i, j in ((0, 1), (1, 0)):
                    np.add.at(t, e[:, i], hold[e[:, j]])
                    np.add.at(c, e[:, i], 1)
                hold = np.maximum(t / c, inside)[first]
            i, j, share = bones[at.query(V * (flip, 1, 1))[1]].T
            soft = i == 255
            i, j = np.where(soft, 0, i), np.where(soft, 0, j)
            own, r = loose[side], np.arange(len(V))
            alike = np.minimum(own[r, i], share / 255) + np.where(j != i, np.minimum(own[r, j], 1 - share / 255), 0)
            alike = np.where(soft, 1, alike)
            take = np.clip((alike - 0.55) / 0.4, 0, 1)
            take = np.where(soft, 0, hold * take * take * (3 - 2 * take))
            q = np.nonzero(hold > 0.02)[0]
            k = np.zeros(len(q), HELD)
            k["vertex"], k["amount"], k["press"] = q + side * len(V), np.round(take[q] * 255), np.round(hold[q] * 255)
            k["a"], k["b"], k["share"] = i[q], j[q], share[q]
            grip[g] = np.r_[grip[g], k]
            # Shaded is not hidden: the space under a shoulder plate is dark, yet the eye reaches into it.
            shut = ((free < 0.04) | inside) & (alike > 0.88)
            for _ in range(2):  # keep two rows inside every plate's border: from the side one can look under it
                bad = np.zeros(len(V), bool)
                bad[e[:, 0]] |= ~shut[e[:, 1]]
                np.logical_or.at(bad, e[:, 0], ~shut[e[:, 1]])
                np.logical_or.at(bad, e[:, 1], ~shut[e[:, 0]])
                shut = (shut & ~bad)[first]
            cover[side] |= shut.astype(int) << g
        tile = np.zeros((SHADE, SHADE), "f4")
        o = [openness(P * (s_, 1, 1), Nt * (s_, 1, 1), true, reach=7.0) for s_ in (1, -1)]
        tile[y, x] = (o[0] + o[1]) / 2  # both sides share the texels
        tiles[g] = tile[near]
    # Where the plates of a slot would let cloth through in some pose, it goes deeper.
    both = np.r_[loose[0], loose[1]]
    mirror = (-1, 1, 1)
    need = clear.depths(kit, np.r_[V, V * mirror], np.r_[N, N * mirror], gripped(both, grip), body, rig, near=3.0)
    for g, held in enumerate(grip):
        deep = np.r_[tuple(clear.eased(need[g][h], V, e, first) for h in (slice(0, len(V)), slice(len(V), None)))]
        full = np.zeros(2 * len(V), HELD)
        full["vertex"] = np.arange(2 * len(V))
        full[held["vertex"]] = held
        full["press"] = np.round(np.clip(np.maximum(full["press"] / 255 * 0.45, deep) / clear.DEEPEST, 0, 1) * 255)
        # both halves of the seam down the middle are held and pressed alike
        c = np.nonzero(V[:, 0] == 0)[0]
        l, r, swap = full[c], full[c + len(V)], np.array(across(s["names"]))
        alike = (swap[l["a"]] == l["a"]) & (swap[l["b"]] == l["b"]) & (l["a"] == r["a"]) & (l["b"] == r["b"])
        for field in ("amount", "share"):
            l[field] = np.where(alike, np.minimum(l[field], r[field]), 0)
        l["press"] = np.maximum(l["press"], r["press"])
        for field in ("a", "b"):
            l[field] = np.where(alike, l[field], 0)
        full[c] = l
        full[c + len(V)] = l
        full["vertex"] = np.arange(2 * len(V))
        grip[g] = full[(full["press"] > 3) | (full["amount"] > 0)]
    if bare:  # no garment there with this helmet on
        for side, flip in ((0, 1), (1, -1)):
            cover[side] |= bare(V * (flip, 1, 1)).astype(int) << list(GROUPS).index("helmet")
    print("suit vertices out of sight:", {g: int((cover[0] >> i & 1).sum()) for i, g in enumerate(GROUPS)}, "of", len(V))
    return cover, grip, tiles.reshape(-1, SHADE)


# ---- the suit ----------------------------------------------------------------------------------------------

def suit(kit, name=None):
    import importlib

    module = importlib.import_module(kit)
    rig, body = module.R, module.B
    s, m = sewn(kit), np.load(OUT / kit / "suit_maps.npz")
    left = s["w"].astype(float)
    names = [str(a) for a in s["names"]]
    swap = across(names)
    # the right hand hangs on the weapon joint in this rig
    items = []
    for side, k, w in (("L", 1, left), ("R", -1, left[:, swap])):
        v, n = s["v"] * (k, 1, 1.0), s["n"] * (k, 1, 1.0)
        t = np.c_[s["t"][:, :3] * (k, 1, 1), s["t"][:, 3] * k]
        b, q = skinned(w, names)
        p, n, t = rest(v.astype(float), n.astype(float), t.astype(float), b, q, body, rig)
        items.append((f"suit_{side}", 255, p, n, t, s["uv"], b, q, [s[f"f{i}"][:, ::k] for i in range(3)]))
    pose = (body.pose @ np.linalg.inv(rig.bind)).transpose(0, 2, 1).astype("<f4")  # row vectors, as System.Numerics has them
    save(name or kit + "_suit", {"MESH": pieces_block(items), "POSE": pose.tobytes(), **pictures(m)})


# ---- the list of outfits -----------------------------------------------------------------------------------

def seats(k):
    """Where a kit of gear touches the outfit, in the bind pose. SEATS names the pieces by the start of their name:
    at, out (away from the body), reach (radius of the footprint), bone, rest (0 lies on the highest point under it, 1
    sinks to the lowest) and most (how far the game may move it either way)."""
    out = []
    for name, s in k.SEATS.items():
        s = {"out": (0, 1, 0), "reach": 2.0, "bone": "spine4", "rest": 0.1, "most": 5.0, **s}
        middle = s["at"][0] == 0 == s["out"][0]  # one seat for both sides and whatever is between them
        sided = not middle and any(n.startswith(name) for n in k.SIDED)
        for side in ("_L", "_R") if sided else ("",):
            flip = (-1 if side == "_R" else 1, 1, 1)
            bone = k.R.index[mirrored(s["bone"]) if side == "_R" else s["bone"]]
            at, w, _ = rest(np.array([s["at"]], float) * flip, np.array([s["out"]], float) * flip, np.array([(0.0, 0, 1, 1)]),
                            np.array([[bone, 0, 0, 0]]), np.array([[255, 0, 0, 0]]), k.B, k.R)
            out.append({"Piece": name, "Side": side, "At": [round(float(x), 3) for x in at[0]], "Out": [round(float(x), 4) for x in w[0]],
                        "Reach": s["reach"], "Rest": s["rest"], "Most": s["most"]})
    return out


def blocks_of(file):
    """The tagged blocks of a packed kit, as they lie in the file."""
    raw, at, blocks = file.read_bytes(), 4, {}
    while at < len(raw):
        tag, size = raw[at:at + 4].decode(), struct.unpack_from("<I", raw, at + 4)[0]
        blocks[tag] = raw[at + 8:at + 8 + size]
        at += 8 + size
    return blocks


def geometry(file):
    """The pieces of a packed kit: name, slot, places in the bind pose, joints and shares, triangles."""
    data, out = gzip.decompress(blocks_of(file)["MESH"]), []
    at = 4
    for _ in range(struct.unpack_from("<I", data)[0]):
        name, slot, n = struct.unpack_from("<32sBI", data, at)
        at += 37

        def take(kind, wide):
            nonlocal at
            a = np.frombuffer(data, kind, n * wide, at).reshape(n, wide)
            at += a.nbytes
            return a

        v, _, _, _, b, q = take("<f4", 3), take("<u2", 2), take("<i2", 3), take("<i2", 4), take("u1", 4), take("u1", 4)
        levels = []
        for _ in range(3):
            size = struct.unpack_from("<I", data, at)[0]
            at += 4
            levels.append(take("<u2", 1).reshape(-1, 3).astype(int) if (n := size) else None)
        out.append((name.rstrip(b"\0").decode(), slot, v.astype(float), b.astype(int), q.astype(int), levels[0]))
    return out


def emblems(k, spots, file, sex):
    """Where an outfit takes a painted emblem, in the bind pose. See emblems.py for
    the spots; each is moved along the way it faces until it lies on the plate."""
    body, rig = Body(sex), k.R
    M = body.pose @ np.linalg.inv(rig.bind)
    pieces, out = geometry(file), []
    for place, (at, away, size) in spots.items():
        slot = list(GROUPS).index({"Chest": "chest", "Shoulders": "shoulders", "Arms": "arms"}[place])
        for side in ("",) if place == "Chest" else ("_L", "_R"):
            flip = np.array((-1.0 if side == "_R" else 1.0, 1, 1))
            a, w = np.array(at, float) * flip, np.array(away, float) * flip
            w /= np.linalg.norm(w)
            up = np.array((0, 0, 1.0)) if place != "Arms" else -np.array(k.F.fore.w) * flip
            up -= w * (up @ w)
            up /= np.linalg.norm(up)
            best = None
            for name, own, v, b, q, f in pieces:
                if own != slot or not name.endswith(side):
                    continue
                m = np.einsum("vk,vkij->vij", q / 255.0, M[b])
                p = np.einsum("vij,vj->vi", m[:, :3, :3], v) + m[:, :3, 3]
                # the outermost triangle on the line through the spot
                right = np.cross(up, w)
                flat = np.c_[(p - a) @ right, (p - a) @ up, (p - a) @ w][f]
                (x0, y0), (x1, y1), (x2, y2) = (flat[:, i, :2].T for i in range(3))
                area = (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0)
                area[np.abs(area) < 1e-9] = np.inf
                s1, s2 = (y0 * x2 - x0 * y2) / area, (x0 * y1 - y0 * x1) / area
                hit = np.nonzero((s1 >= 0) & (s2 >= 0) & (s1 + s2 <= 1) & (np.abs(area) < 1e9))[0]
                for h in hit:
                    deep = flat[h, 0, 2] * (1 - s1[h] - s2[h]) + flat[h, 1, 2] * s1[h] + flat[h, 2, 2] * s2[h]
                    if abs(deep) < 6 and (best is None or deep > best[0]):
                        best = (deep, b[f[h, 0]], q[f[h, 0]])
            if best is None:
                raise SystemExit(f"{file.name}: no plate for the emblem at {place}{side}")
            deep, b, q = best
            p, n, t = rest((a + w * deep)[None], w[None], np.append(up, 1.0)[None], b[None], q[None], body, rig)
            row = lambda x: [round(float(c), 4) for c in x]
            out.append({"Place": place, "Side": side, "At": row(p[0]), "Out": row(n[0]), "Up": row(t[0, :3]), "Size": size})
    return out


# Slots that may not be empty over a garment: these were sculpted slim to go under their own shells, and the neck of most
# hangs on the chest. Gloves and boots are never optional (ForgeCatalog.Needs).
NEEDS = {
    "relay": ["Chest"],
    "wisp": ["Chest"],
    "zenith": ["Chest"],
    "vesper": ["Chest", "Waist"],
    "cipher": ["Chest", "Waist", "Thighs"],
}


def kits(*names):
    """forge/kits.json: what the game may offer, and each outfit's factory paint."""
    import importlib
    import json

    from preview import LOOK

    def shown(c):
        c = np.asarray(c, float)
        c = np.where(c <= 0.0031308, c * 12.92, 1.055 * c ** (1 / 2.4) - 0.055)
        return "".join(f"{int(round(255 * x)):02x}" for x in np.clip(c, 0, 1))

    out = {}
    for kit in names:
        k = importlib.import_module(kit)
        out[kit] = {
            "Title": getattr(k, "TITLE", kit.capitalize()),
            "Class": getattr(k, "CLASS", "Armor"),
            "Frames": [name for name, mark in (("male", "m"), ("female", "f")) if (DATA / f"{kit}_{mark}.vfk").exists()],
            "Look": {m: {"Color": shown(c), "Rough": r, "Metal": g} for m, (c, r, g) in {**LOOK, **getattr(k, "LOOK", {})}.items()},
        }
        if hasattr(k, "YIELDS"):  # pieces that make room for gear: {"Back": ("back_fin",), ...}
            out[kit]["Yields"] = {slot: list(pieces) for slot, pieces in k.YIELDS.items()}
        if kit in NEEDS:
            out[kit]["Needs"] = NEEDS[kit]
        if kit in EMBLEMS:
            out[kit]["Emblems"] = {
                sex: emblems(k, EMBLEMS[kit], DATA / f"{kit}_{sex[0]}.vfk", sex) for sex in out[kit]["Frames"] if (DATA / f"{kit}_{sex[0]}.vfk").exists()
            }
        if out[kit]["Class"] == "Gear":  # one file for both bodies
            first = next(iter({**k.PIECES, **k.SIDED}))
            slot = next(i for i, starts in enumerate(oven.GEAR_GROUPS.values()) if first.startswith(starts))
            out[kit] |= {"Frames": ["male", "female"], "Slot": oven.GEAR[slot], "Face": getattr(k, "FACE", False), "Seats": seats(k)}
    (DATA / "kits.json").write_text(json.dumps(out, indent=1) + "\n")
    print("kits.json:", {k: v["Frames"] for k, v in out.items()})


if __name__ == "__main__":
    what, *names = sys.argv[1:]
    sys.path[:0] = [str(Path(__file__).resolve().parent / "kits")]
    {"rig": write_rig, "armour": armour, "suit": suit, "kits": kits}[what](*names)
