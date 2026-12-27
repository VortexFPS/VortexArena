"""oven.py <kit> [size] [again=<slot>,…]: cut every sculpted piece of a kit down to a game mesh and bake its detail.

Writes $TMPDIR/oven/<kit>/: mesh.npz (pieces with positions in the authoring pose, normals, tangents, texture
coordinates and three levels of detail) and maps.npz (tangent-space normal, occlusion, edge, material slot).
Left and right pieces share texels, with mirrored tangents, unless they differ in shape or paint.
"""

import ast
import ctypes
import gc
import importlib
import os
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

import cupy as cp
import fast_simplification as fs
import meshoptimizer.simplifier as mo
import numba as nb
import numpy as np
import xatlas
from cupyx.scipy import ndimage as nd
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components
from scipy.spatial import cKDTree

from rig import opposite

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE / "kits")]
OUT = Path(os.environ["TMPDIR"]) / "oven"
SLOTS = ["coat", "coat2", "accent", "metal", "steel", "rubber", "nylon", "leather", "visor", "glow", "suit", "skin", "coat3", "void", "mark", "print", "eye", "iris", "hair"]
PAD = 6  # texels between charts while baking, which happens at twice the shipped size

# what the player picks separately, and the pieces that belong to it
GROUPS = {
    "helmet": ("helmet",),
    "chest": ("collar", "chest", "back", "harness", "straps", "abdomen"),
    "shoulders": ("pauldron", "armband"),
    "arms": ("bracer", "elbow", "cuff"),
    "gloves": ("hand", "finger"),
    "waist": ("belt", "pelvis", "hanger"),
    "thighs": ("thigh",),
    "knees": ("poleyn", "knee", "lame"),
    "shins": ("greave", "calf", "ankle"),
    "boots": ("boot", "toe", "gaiter"),
}

# where each of them sits in the 2048 texture (left, top, width, height): the same for every kit,
# so an outfit mixed from several kits still needs one texture
REGIONS = {
    "helmet": (0, 0, 1024, 944),
    "chest": (1024, 0, 1024, 816),
    "waist": (0, 944, 1024, 384),
    "knees": (0, 1328, 512, 720),
    "boots": (512, 1328, 512, 720),
    "thighs": (1024, 816, 512, 560),
    "shins": (1536, 816, 512, 560),
    "arms": (1024, 1376, 512, 512),
    "shoulders": (1536, 1376, 512, 512),
    "gloves": (1024, 1888, 1024, 160),
}


# Gear goes on top of any outfit and has a texture of its own. A kit with CLASS = "Gear" fills one of these.
GEAR_GROUPS = {"back": ("back",), "wings": ("wings",), "tail": ("tail",), "ears": ("ears",), "visor": ("visor",), "mask": ("mask",), "kit": ("kit",)}
GEAR_REGIONS = {
    "back": (0, 0, 1024, 1024),
    "wings": (1024, 0, 1024, 1024),
    "tail": (0, 1024, 1024, 512),
    "ears": (1024, 1024, 512, 512),
    "visor": (1536, 1024, 512, 512),
    "mask": (0, 1536, 512, 512),
    "kit": (512, 1536, 1024, 512),
}
GEAR = ("Back", "Wings", "Tail", "Ear gear", "Visor", "Mask", "Belt kit")  # what the game calls them


def load(kit):
    """The kit's module. Gear swaps the table of slots, for this whole process, and needs more room behind the body."""
    module = importlib.import_module(kit)
    if getattr(module, "CLASS", "") == "Gear" and "back" not in GROUPS:
        GROUPS.clear(), GROUPS.update(GEAR_GROUPS)
        REGIONS.clear(), REGIONS.update(GEAR_REGIONS)
        LO[:], HI[:] = (-30.0, -12.0, -29.0), (30.0, 29.0, 50.0)
    return module


def group(piece):
    """The slot a piece belongs to."""
    return next(g for g, names in GROUPS.items() if any(piece.startswith(n) for n in names))

LO, HI, STEP = np.array((-28.0, -12.0, -29.0)), np.array((28.0, 13.0, 43.0)), 0.15


def free():
    gc.collect()
    cp.get_default_memory_pool().free_all_blocks()


@dataclass
class Piece:
    name: str
    side: str
    make: object
    twin: str = ""  # shares the texels of this piece
    weights: dict = field(default_factory=dict)
    density: float = 1.0
    v: np.ndarray = None  # low-polygon mesh, always on the left side
    f: np.ndarray = None
    uv: np.ndarray = None  # one per final vertex
    n: np.ndarray = None
    t: np.ndarray = None
    lods: list = None
    bent: tuple = None  # a tree of points, and for each whether only a bent joint shows it
    worth: np.ndarray = None  # one per final face: the share of the full texel density it deserves
    part: object = None  # only for pieces that do not come from a sculpt
    glass: tuple = None  # trees of the mirror's face centres and of its vertices, and the exact normals of the latter


# ---- low-polygon mesh --------------------------------------------------------------------------------------

def groups(n, a, b):
    return connected_components(coo_matrix((np.ones(len(a), bool), (a, b)), (n, n)), directed=False)[1]


def crumbs(v, f, least=0.02):
    """Drop specks and closed-in cavities left by the voxels."""
    g = groups(len(v), np.r_[f[:, 0], f[:, 1]], np.r_[f[:, 1], f[:, 2]])[f[:, 0]]
    t = v[f]
    vol = np.bincount(g, np.einsum("ij,ij->i", t[:, 0], np.cross(t[:, 1], t[:, 2])) / 6)
    return f[vol[g] > least]


def compact(v, f):
    k, i = np.unique(f, return_inverse=True)
    return v[k], i.reshape(f.shape)


def spread(v, f, n, seed=0):
    r = np.random.default_rng(seed)
    t = v[f]
    a = np.linalg.norm(np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0]), axis=1)
    k = r.choice(len(f), n, p=a / a.sum())
    return (t[k] * r.dirichlet((1, 1, 1), n)[:, :, None]).sum(1)


def gentle(v, f, target, scale=1.0):
    """Quadric reduction that would rather stop early than fold a surface over; a smaller scale lets it go further."""
    a, b = np.asarray(v, "f4") * scale, np.asarray(f, "i4")
    for _ in range(8):
        n = len(b)
        if n > target * 1.02:
            a, b = fs.simplify(a, b, target_count=int(target), agg=3)
            a, b = a.astype("f4"), b.astype("i4")
        if len(b) > 0.985 * n:
            break
    return compact(a.astype(float) / scale, b)


def collapsed(v, f, target):
    """Blender's reduction, the cheapest edge first: the best for one solid, useless for many small ones."""
    import bpy

    m = bpy.data.meshes.new("low")
    m.from_pydata(v.tolist(), [], f.tolist())
    o = bpy.data.objects.new("low", m)
    bpy.context.scene.collection.objects.link(o)
    d = o.modifiers.new("low", "DECIMATE")
    d.ratio, d.use_collapse_triangulate = target / len(f), True
    e = o.evaluated_get(bpy.context.evaluated_depsgraph_get()).to_mesh()
    e.calc_loop_triangles()
    a, b = np.empty(len(e.vertices) * 3, "f4"), np.empty(len(e.loop_triangles) * 3, "i4")
    e.vertices.foreach_get("co", a)
    e.loop_triangles.foreach_get("vertices", b)
    o.to_mesh_clear()
    bpy.data.objects.remove(o)
    bpy.data.meshes.remove(m)
    return compact(a.reshape(-1, 3).astype(float), b.reshape(-1, 3))


def misfit(part, base, v, f):
    """How far a mesh is from the sculpture: distance (95 and 99.7 % of samples) and mean angle of its faces in degrees."""
    t = v[f]
    n = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
    area = np.linalg.norm(n, axis=1)
    t, n, area = t[area > 1e-8], n[area > 1e-8] / area[area > 1e-8][:, None], area[area > 1e-8]
    w = np.array([(1, 1, 1), (4, 1, 1), (1, 4, 1), (1, 1, 4)], float)
    q = np.einsum("kc,fcd->fkd", w / w.sum(1, keepdims=True), t).reshape(-1, 3)
    turn = np.degrees(np.arccos(np.clip((part.normals(base, q).reshape(len(t), 4, 3) * n[:, None]).sum(2), -1, 1))).mean(1)
    e = np.abs(cp.asnumpy(part.lookup(base, q)))
    return np.percentile(e, 95), np.percentile(e, 99.7), (turn * area).sum() / area.sum()


SIZES = (7500, 6000, 4800, 3800, 3000, 2400, 1900, 1500, 1200, 950, 750, 590, 460, 350, 260, 180)


def lowpoly(part, tol=None):
    """The fewest triangles that still follow the sculpture, closer on the helmet than elsewhere. They start from the full
    grid: a coarser one has to be pulled onto the surface first, and that folds it over at every sharp corner. Layers with
    a shell come with a mesh of their own."""
    v, f = np.zeros((0, 3)), np.zeros((0, 3), int)
    if any(not (l.shell or l.minor) for l in part.layers):
        v, f = turned(part, *reduced(part, tol))
    for l in part.layers:
        if l.shell:
            v, f = np.r_[v, l.shell[0]], np.r_[f, l.shell[1] + len(v)]
    return v, f


def reduced(part, tol=None):
    tol = tol or (0.012 if part.name.startswith("helmet") else 0.017)
    base = part.merged(True)
    v, f, _, _ = part.surface(True, 1)
    # Dead flat plates leave the reduction nothing to rank by, and it stops early: a hair of noise frees it.
    v = v + np.random.default_rng(0).normal(0, 0.002, v.shape)
    v, f = gentle(*compact(v, crumbs(v, f)), 24000)

    def attempt(target):
        best, least = None, 1e9
        for make in (*(lambda s=s: gentle(v, f, target, s) for s in (1.0, 0.5, 0.2)), lambda: collapsed(v, f, target)):
            a, b = make()
            if not len(b) or len(b) > 1.06 * target:
                continue
            e = misfit(part, base, a, b)
            if (cost := e[0] / tol + e[1] / (5 * tol) + e[2] / 5) < least:
                best, least = (a, b, e[0] < tol and e[1] < 6.5 * tol), cost
        return best

    sizes = [n for n in SIZES if n < len(f)]
    if not sizes:
        return v, f
    lo, hi, found = 0, len(sizes) - 1, {}
    while lo < hi:  # the last size that is good enough
        mid = (lo + hi + 1) // 2
        found[mid] = attempt(sizes[mid])
        if found[mid] and found[mid][2]:
            lo = mid
        else:
            hi = mid - 1
    a, b, _ = found.get(lo) or attempt(sizes[lo]) or (*gentle(v, f, sizes[lo], 0.1), True)
    t = a[b]
    good = np.linalg.norm(np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0]), axis=1) > 1e-7
    return compact(a, b[good])


def divided(v, f, on):
    """Triangles cut at the middles of their edges: on[t, j] is the new point on the edge from corner j, or -1.
    Returns the triangles and which old one each came from."""
    out, source = [], []
    for i, (t, k) in enumerate(zip(f, on)):
        some = [j for j in range(3) if k[j] >= 0]
        if len(some) == 0:
            add = [t]
        elif len(some) == 3:
            add = [(t[0], k[0], k[2]), (k[0], t[1], k[1]), (k[2], k[1], t[2]), (k[0], k[1], k[2])]
        elif len(some) == 1:
            j = some[0]
            a, b, c = t[j], t[(j + 1) % 3], t[(j + 2) % 3]
            add = [(a, k[j], c), (k[j], b, c)]
        else:
            j = next(j for j in range(3) if k[j] < 0)  # the edge that stays whole
            a, b, c = t[j], t[(j + 1) % 3], t[(j + 2) % 3]
            x, y = k[(j + 1) % 3], k[(j + 2) % 3]
            if np.linalg.norm(v[a] - v[x]) < np.linalg.norm(v[b] - v[y]):
                add = [(x, c, y), (a, b, x), (a, x, y)]
            else:
                add = [(x, c, y), (a, b, y), (b, x, y)]
        out += add
        source += [i] * len(add)
    return np.array(out), np.array(source)


def turned(part, v, f, tol=0.012, more=0.4, rounds=4):
    """The reduction cuts the corners of round outlines: a hub ends up with ten sides. Split the edges whose middle lies
    off the true edge by more than `tol` and move the new points onto it, the worst first, for up to `more` new triangles.
    Hard edges come before gentle ones, which the normal map hides everywhere but in the outline."""
    base, most, refused = part.merged(True), int(len(f) * (1 + more)), np.zeros((0, 3))

    def plane(q):
        """The surface next to q: a point on it and its normal."""
        for _ in range(3):
            n = part.normals(base, q)
            q = q - n * cp.asnumpy(part.lookup(base, q))[:, None]
        return q, n

    def drift(m, along, t1, t2, soft):
        """From a point on an edge to the true edge, square to the edge: where the surfaces on both sides meet."""
        (p1, n1), (p2, n2) = plane(m + t1 * 0.11), plane(m + t2 * 0.11)
        a = np.stack([n1, n2, along], 1)
        b = np.stack([(n1 * (p1 - m)).sum(1), (n2 * (p2 - m)).sum(1), np.zeros(len(m))], 1)
        flat = soft | (np.abs(np.linalg.det(a)) < 0.3)
        a[flat] = np.eye(3)
        go = np.linalg.solve(a, b[..., None])[..., 0]
        p, _ = plane(m[flat])
        go[flat] = p - m[flat]
        return go

    for _ in range(rounds):
        room = (most - len(f)) // 2
        if room < 1:
            break
        ends = np.sort(f[:, [0, 1, 1, 2, 2, 0]].reshape(-1, 2), 1)
        e, i, count = np.unique(ends, axis=0, return_inverse=True, return_counts=True)
        i = i.reshape(-1)
        order = np.argsort(i, kind="stable")
        first = np.r_[0, np.cumsum(count)[:-1]]
        pair = np.nonzero(count == 2)[0]
        fa, fb = order[first[pair]] // 3, order[first[pair] + 1] // 3
        a, b = v[e[pair, 0]], v[e[pair, 1]]
        size = np.linalg.norm(b - a, axis=1)
        fn = np.cross(v[f[:, 1]] - v[f[:, 0]], v[f[:, 2]] - v[f[:, 0]])
        fn /= np.maximum(np.linalg.norm(fn, axis=1, keepdims=True), 1e-12)
        long = size > 0.16
        pair, fa, fb, a, b, size = pair[long], fa[long], fb[long], a[long], b[long], size[long]
        along = (b - a) / size[:, None]
        soft = (fn[fa] * fn[fb]).sum(1) > np.cos(np.radians(25))
        side = []
        for g in (fa, fb):
            s = np.cross(fn[g], along)
            s *= np.sign(((v[f[g]].mean(1) - a) * s).sum(1))[:, None]
            side.append(s)
        mid, near, far = (drift(a + (b - a) * t, along, *side, soft) for t in (0.5, 0.12, 0.88))
        # a bevel puts the true edge a little off everywhere; only what the middle has more than the ends is a cut corner
        bow = (mid - (near + far) / 2) / 0.58
        sag = np.linalg.norm(bow, axis=1)
        steady = np.linalg.norm(near - far, axis=1) < 0.6 * sag + 0.01
        good = (sag > tol) & (sag < 0.22 * size) & (sag < 0.25) & steady
        if len(refused):
            good &= cKDTree(refused).query((a + b) / 2)[0] > 1e-6
        k = np.nonzero(good)[0]
        k = k[np.argsort(-(sag * np.where(soft, 0.35, 1.0))[k])][:room]
        while len(k):  # leave out what would turn a triangle over
            new = np.full(len(e), -1)
            new[pair[k]] = len(v) + np.arange(len(k))
            w = np.r_[v, (a[k] + b[k]) / 2 + bow[k]]
            on = new[i].reshape(-1, 3)
            g, source = divided(w, f, on)
            n = np.cross(w[g[:, 1]] - w[g[:, 0]], w[g[:, 2]] - w[g[:, 0]])
            n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
            bad = source[(n * fn[source]).sum(1) < 0.7]
            drop = np.isin(new[pair[k]], on[bad])
            if not drop.any():
                break
            refused = np.r_[refused, (a[k[drop]] + b[k[drop]]) / 2]
            k = k[~drop]
        if len(k):
            v, f = w, g
    return v, f


def polish(part, v, f, turn=9.0, least=0.12):
    """A mirror shows every flat face and every step of a normal map. Split the triangles of a visor until the exact
    normals at their corners are enough; returns the mesh and what `finish` needs to put those normals in."""
    glass = [i for i, l in enumerate(part.layers) if l.mat == "visor"]
    if not glass:
        return v, f, None

    def exact(p):
        """Distance to the nearest visor, and the normal of its bare shape."""
        d, n = np.full(len(p), 9.0), np.zeros((len(p), 3))
        for i in glass:
            l = part.layers[i]
            a = l.sample(p)
            g = np.stack([l.sample(p + e, 3) - l.sample(p - e, 3) for e in 0.1 * np.eye(3)], 1)
            g /= np.maximum(np.linalg.norm(g, axis=1, keepdims=True), 1e-9)
            k = np.abs(a) < np.abs(d)
            d[k], n[k] = a[k], g[k]
        return d, n

    kind = np.isin(part.owner(v[f].mean(1)), glass) & (np.abs(exact(v[f].mean(1))[0]) < 0.15)
    for _ in range(9):
        n = exact(v)[1]
        e = np.sort(f[:, [0, 1, 1, 2, 2, 0]].reshape(-1, 2), 1)
        e, i = np.unique(e, axis=0, return_inverse=True)
        i = i.reshape(-1, 3)
        all_glass = np.ones(len(e), bool)
        np.logical_and.at(all_glass, i.ravel(), np.repeat(kind, 3))
        bend = np.degrees(np.arccos(np.clip((n[e[:, 0]] * n[e[:, 1]]).sum(1), -1, 1)))
        # an edge at the rim is split too, or the triangles beside it would stay long
        some = np.zeros(len(e), bool)
        some[i[kind].ravel()] = True
        cut = some & (bend > turn) & (np.linalg.norm(v[e[:, 0]] - v[e[:, 1]], axis=1) > least)
        if not cut.any():
            break
        new = np.full(len(e), -1)
        new[cut] = len(v) + np.arange(cut.sum())
        mid = v[e[cut]].mean(1)
        for _ in range(4):
            d, m = exact(mid)
            mid = mid - (m * d[:, None]) * (all_glass[cut] & (np.abs(d) < 0.3))[:, None]
        v = np.r_[v, mid]
        f, flag = divided(v, f, new[i])
        kind = kind[flag]
    k = np.unique(f[kind])
    if not len(k):
        return v, f, None
    return v, f, (cKDTree(v[f[kind]].mean(1)), cKDTree(v[k]), exact(v[k])[1])


# ---- occlusion ---------------------------------------------------------------------------------------------

_march = cp.RawKernel(
    r"""
    inline __device__ float tri(const float* a, int nx, int ny, int nz, float x, float y, float z) {
        x = fminf(fmaxf(x, 0), nx - 1.001f); y = fminf(fmaxf(y, 0), ny - 1.001f); z = fminf(fmaxf(z, 0), nz - 1.001f);
        int i = (int)x, j = (int)y, k = (int)z; x -= i; y -= j; z -= k;
        const float* p = a + ((size_t)i * ny + j) * nz + k; int sx = ny * nz, sy = nz;
        float c0 = p[0]*(1-z)+p[1]*z, c1 = p[sy]*(1-z)+p[sy+1]*z, d0 = p[sx]*(1-z)+p[sx+1]*z, d1 = p[sx+sy]*(1-z)+p[sx+sy+1]*z;
        return (c0*(1-y)+c1*y)*(1-x) + (d0*(1-y)+d1*y)*x;
    }
    extern "C" __global__ void march(int n, const float* P, const float* N, float* out, int rays, float reach, float start,
            const float* a, int ax, int ay, int az, float alx, float aly, float alz, float ah,
            const float* b, int bx, int by, int bz, float blx, float bly, float blz, float bh) {
        int i = blockIdx.x * blockDim.x + threadIdx.x;
        if (i >= n) return;
        float px = P[3*i], py = P[3*i+1], pz = P[3*i+2], nx = N[3*i], ny = N[3*i+1], nz = N[3*i+2];
        float s = nz >= 0 ? 1 : -1, q = -1 / (s + nz), r = nx * ny * q;
        float tx = 1 + s*nx*nx*q, ty = s*r, tz = -s*nx, ux = r, uy = s + ny*ny*q, uz = -ny;
        unsigned h = (unsigned)i * 2654435761u; h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
        float spin = (h & 0xffff) / 65536.0f, lift = (h >> 16) / 65536.0f, open = 0;
        for (int k = 0; k < rays; k++) {
            float e = (k + lift) / rays, w = 6.2831853f * (spin + k * 0.61803399f);
            float c = sqrtf(1 - e), g = sqrtf(e), cs = cosf(w) * g, sn = sinf(w) * g;
            float dx = tx*cs + ux*sn + nx*c, dy = ty*cs + uy*sn + ny*c, dz = tz*cs + uz*sn + nz*c;
            float t = ah > 0 ? start : 0.45f, see = 1;
            if (ah > 0) for (int m = 0; m < 48 && t < 2.5f; m++) {
                float x = (px + dx*t - alx) / ah, y = (py + dy*t - aly) / ah, z = (pz + dz*t - alz) / ah;
                if (x < 0 || y < 0 || z < 0 || x > ax-1 || y > ay-1 || z > az-1) break;
                float d = tri(a, ax, ay, az, x, y, z);
                if (d < 0.0f) { see = 0; break; }
                t += fmaxf(d * 0.85f, ah * 0.6f);
            }
            if (see > 0) {
                t = fmaxf(t, 0.45f);
                for (int m = 0; m < 64 && t < reach; m++) {
                    float x = (px + dx*t - blx) / bh, y = (py + dy*t - bly) / bh, z = (pz + dz*t - blz) / bh;
                    if (x < 0 || y < 0 || z < 0 || x > bx-1 || y > by-1 || z > bz-1) break;
                    float d = tri(b, bx, by, bz, x, y, z);
                    if (d < 0.0f) { float far = t / reach; see = far * far; break; }
                    t += fmaxf(d * 0.9f, bh * 0.6f);
                }
            }
            open += see;
        }
        out[i] = open / rays;
    }
    """,
    "march",
)


def openness(p, n, whole, part=None, rays=96, reach=11.0):
    """Cosine-weighted share of open directions; hits fade out with distance. part = (grid, lo, h)."""
    out = cp.empty(len(p), "f4")
    g, lo, h = part if part else (cp.zeros((1, 1, 1), "f4"), np.zeros(3), 0.0)
    block = 1 << 18
    for i in range(0, len(p), block):
        P, N = (cp.ascontiguousarray(cp.asarray(a[i : i + block], "f4")) for a in (p, n))
        o = cp.empty(len(P), "f4")
        P = P + N * 0.02
        f, w = np.float32, np.int32
        _march(((len(P) + 255) // 256,), (256,), (
            w(len(P)), P, N, o, w(rays), f(reach), f(h * 1.2),
            g, *map(w, g.shape), *map(f, lo), f(h), whole, *map(w, whole.shape), *map(f, LO), f(STEP)))
        out[i : i + block] = o
    return cp.asnumpy(out)


class Whole:
    """The complete dressed figure as one coarse distance grid."""

    def __init__(self, body):
        self.shape = tuple(np.ceil((HI - LO) / STEP).astype(int) + 1)
        ax = [cp.arange(n, dtype="f4") * STEP + float(l) for n, l in zip(self.shape, LO)]
        self.a = cp.empty(self.shape, "f4")
        f = body.field(0.22, 0.3)
        for i in range(0, self.shape[0], 32):
            x, y, z = ax[0][i : i + 32, None, None], ax[1][None, :, None], ax[2][None, None, :]
            # no head under a helmet: the garment ends at the throat
            face = cp.minimum(31.0 - z, cp.maximum(y + 2.4, 29.2 - z))
            self.a[i : i + 32] = cp.maximum(f(x, y, z), -face)

    def add(self, part, sides, keep=None):
        g = part.merged()
        for s in sides:
            lo, hi = part.lo.copy(), part.hi.copy()
            if s < 0:
                lo[0], hi[0] = -part.hi[0], -part.lo[0]
            i0 = np.maximum(np.ceil((lo - LO) / STEP), 0).astype(int)
            i1 = np.minimum(np.floor((hi - LO) / STEP) + 1, self.shape).astype(int)
            w = tuple(slice(a, b) for a, b in zip(i0, i1))
            q = [(cp.arange(a, b, dtype="f4") * STEP + float(l)) for a, b, l in zip(i0, i1, LO)]
            q[0] = q[0] * s
            q = [(c - float(l)) / part.h for c, l in zip(q, part.lo)]
            m = cp.stack(cp.meshgrid(*q, indexing="ij"))
            block = nd.map_coordinates(g, m, order=1, mode="nearest")
            self.a[w] = cp.minimum(self.a[w], block)
            if keep is not None:
                keep.append((i0, cp.asnumpy(block)))

    def finish(self):
        """Replace the clipped distances by true ones away from surfaces, for long marching steps."""
        from scipy.ndimage import distance_transform_edt

        a = cp.asnumpy(self.a)
        d = distance_transform_edt(a > 0).astype("f4") * STEP
        self.a = cp.asarray(np.where(a > 0.25, np.maximum(d - 0.5 * STEP, 0.05), np.minimum(a, d + 0.01)).astype("f4"))
        return self


def cull(v, f, whole, limit=0.03):
    """Leave out faces that nothing outside can see."""
    keep = open_faces(v, f, whole) > limit
    # and leave no lone holes: a face whose neighbours all stay, stays
    e = np.sort(f[:, [0, 1, 1, 2, 2, 0]].reshape(-1, 2), 1)
    _, i = np.unique(e, axis=0, return_inverse=True)
    i = i.reshape(-1)
    count = np.bincount(i, np.repeat(keep, 3))
    keep |= (count[i].reshape(-1, 3) >= 1).sum(1) == 3
    return compact(v, f[keep])


def open_faces(v, f, whole):
    """How much of the surroundings each face sees at its most open point."""
    t = v[f]
    n = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
    n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
    w = np.array([(1, 1, 1), (4, 1, 1), (1, 4, 1), (1, 1, 4), (3, 3, 0.3), (0.3, 3, 3), (3, 0.3, 3)], float)
    w /= w.sum(1, keepdims=True)
    p = np.einsum("kc,fcd->fkd", w, t).reshape(-1, 3)
    return openness(p, np.repeat(n, len(w), 0), whole, None, 64).reshape(len(f), -1).max(1)


def worth(p, whole):
    """What each face deserves of the full texel density: the backs and undersides of plates, which are only ever seen
    at a slant and in the dark, get by with a third."""
    share = np.clip(open_faces(p.v, p.f, whole) / 0.3, 0.34, 1)
    if p.bent:
        far, k = p.bent[0].query(p.v[p.f].mean(1))
        share = np.where((far < 0.5) & (p.bent[1][k] > 0.2), np.maximum(share, 0.7), share)
    return share


def cull_posed(kit, body, todo, whole, beside=()):
    """The same, judged by what the game's poses show (sight.py): a joint shows more when it bends. `beside` are
    finished pieces that only stand in the way."""
    import sight

    lists, by = [], {p.name: p for p in todo}
    for p in todo:
        q = by[p.twin or p.name]
        right = p.side == "R"
        lists.append((p.name, q.v * (-1.0 if right else 1.0, 1, 1), q.f[:, ::-1] if right else q.f, opposite(q.weights) if right else q.weights))
    marks = {}
    for p, (shown, still) in zip(todo, sight.seen(kit, body, [*lists, *beside])):
        name = p.twin or p.name
        old = marks.get(name, (False, False))
        marks[name] = shown | old[0], still | old[1]
    for p in (p for p in todo if not p.twin):
        w = whole if p.side != "R" else cp.ascontiguousarray(whole[::-1])
        shown, still = marks[p.name]
        shut = np.clip(1.3 - open_faces(p.v, p.f, w) / 0.25, 0, 1) * (shown & ~still)
        keep = sight.ringed(p.f, shown)
        near, count = np.zeros(len(p.v)), np.bincount(p.f.ravel(), minlength=len(p.v))
        np.add.at(near, p.f.ravel(), np.repeat(shut, 3))
        at, value = p.v, near / np.maximum(count, 1)
        if keep.any():
            p.v, p.f = compact(p.v, p.f[keep])
        if (value > 0.2).any():
            p.bent = cKDTree(at), value
    free()


# ---- charts, normals, tangents -----------------------------------------------------------------------------

def numbers(names):
    """Material names as numbers."""
    names, k = np.unique(names.astype("U12"), return_inverse=True)
    return np.array([SLOTS.index(m) for m in names], "u1")[k.reshape(-1)]


def corner_normals(v, f):
    t = v[f]
    fn = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
    area = np.linalg.norm(fn, axis=1, keepdims=True)
    fn = fn / np.maximum(area, 1e-12)
    ang = np.empty(f.shape)
    for k in range(3):
        a, b = t[:, (k + 1) % 3] - t[:, k], t[:, (k + 2) % 3] - t[:, k]
        c = (a * b).sum(1) / np.maximum(np.linalg.norm(a, axis=1) * np.linalg.norm(b, axis=1), 1e-12)
        ang[:, k] = np.arccos(np.clip(c, -1, 1))
    return fn, area[:, 0], ang


def chart(v, f):
    """Texture islands in units of length: per corner uv, per corner island vertex."""
    n = np.zeros_like(v)
    fn, area, ang = corner_normals(v, f)
    np.add.at(n, f.ravel(), np.repeat(fn * area[:, None], 3, 0))
    n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
    a = xatlas.Atlas()
    a.add_mesh(v.astype("f4"), f.astype("u4"), n.astype("f4"))
    c = xatlas.ChartOptions()
    c.max_cost, c.max_iterations = 8.0, 4
    c.normal_deviation_weight, c.normal_seam_weight, c.roundness_weight, c.straightness_weight = 1.0, 2.0, 0.02, 5.0
    o = xatlas.PackOptions()
    o.texels_per_unit, o.padding = 40.0, 1
    a.generate(c, o)
    m, i, uv = a.get_mesh(0)
    uv = np.asarray(uv, float) * (a.width, a.height) / 40.0
    return np.asarray(m, int), np.asarray(i, int).reshape(-1, 3), uv, a.chart_count


def tangents(V, tri, U, N, w=None):
    """Per vertex tangent with a sign so that binormal = cross(n, t) * sign points along growing v."""
    if w is None:
        _, area, ang = corner_normals(V, tri)
        w = area[:, None] * ang
    t, u = V[tri], U[tri]
    e1, e2, d1, d2 = t[:, 1] - t[:, 0], t[:, 2] - t[:, 0], u[:, 1] - u[:, 0], u[:, 2] - u[:, 0]
    det = d1[:, 0] * d2[:, 1] - d1[:, 1] * d2[:, 0]
    T = (e1 * d2[:, 1:] - e2 * d1[:, 1:]) * np.sign(det)[:, None]
    T /= np.maximum(np.linalg.norm(T, axis=1, keepdims=True), 1e-12)
    acc = np.stack([np.bincount(tri.ravel(), (w * T[:, None, k]).ravel(), len(V)) for k in range(3)], 1)
    acc -= (acc * N).sum(1, keepdims=True) * N
    bad = np.linalg.norm(acc, axis=1) < 1e-9
    acc[bad] = np.cross(N[bad], (0.36, 0.48, 0.8))
    acc /= np.linalg.norm(acc, axis=1, keepdims=True)
    B = (e2 * d1[:, :1] - e1 * d2[:, :1]) * np.sign(det)[:, None]
    s = np.bincount(tri.ravel(), (w * (np.cross(N[tri], acc[tri]) * B[:, None]).sum(2)).ravel(), len(V))
    return np.c_[acc, np.where(s < 0, -1.0, 1.0)]


def finish(p, crease=50):
    """Split vertices at islands and hard edges, then give each its normal and tangent."""
    v, f = p.v, p.f
    m, i, uv, count = chart(v, f)
    f = m[i]  # xatlas may turn faces
    fn, area, ang = corner_normals(v, f)
    # corners that share an edge share a normal, unless the edge is both sharp and an island border
    F = len(f)
    c = np.arange(3 * F).reshape(-1, 3)
    ea, eb = c[:, [0, 1, 2]].ravel(), c[:, [1, 2, 0]].ravel()
    ka, kb = f.ravel()[ea], f.ravel()[eb]
    key = np.minimum(ka, kb) * len(v) + np.maximum(ka, kb)
    order = np.argsort(key, kind="stable")
    same = np.nonzero(key[order][1:] == key[order][:-1])[0]
    x, y = order[same], order[same + 1]
    iv = i.ravel()
    lowx = np.where(ka[x] < kb[x], ea[x], eb[x]); highx = np.where(ka[x] < kb[x], eb[x], ea[x])
    lowy = np.where(ka[y] < kb[y], ea[y], eb[y]); highy = np.where(ka[y] < kb[y], eb[y], ea[y])
    seam = (iv[lowx] != iv[lowy]) | (iv[highx] != iv[highy])
    sharp = (fn[ea[x] // 3] * fn[ea[y] // 3]).sum(1) < np.cos(np.radians(crease))
    glass = p.glass[0].query(v[f].mean(1))[0] < 1e-3 if p.glass else np.zeros(F, bool)
    soft = ~(seam & sharp) & (glass[ea[x] // 3] == glass[ea[y] // 3])
    g = groups(3 * F, np.r_[lowx[soft], highx[soft]], np.r_[lowy[soft], highy[soft]])
    w = area[:, None] * ang
    nrm = np.stack([np.bincount(g, (w * fn[:, None, k]).ravel()) for k in range(3)], 1)
    nrm /= np.maximum(np.linalg.norm(nrm, axis=1, keepdims=True), 1e-12)
    if glass.any():
        k = np.nonzero(glass)[0][:, None] * 3 + np.arange(3)
        nrm[g[k.ravel()]] = p.glass[2][p.glass[1].query(v[f.ravel()[k.ravel()]])[1]]
    _, first, inv = np.unique(iv * (g.max() + 1) + g, return_index=True, return_inverse=True)
    tri = inv.reshape(-1, 3)
    V, U, N = v[f.ravel()[first]], uv[iv[first]], nrm[g[first]]
    p.v, p.f, p.uv, p.n, p.t = V, tri, U, N, tangents(V, tri, U, N, w)
    return count


@nb.njit(cache=True)
def _place(grid, cells, spans, size):
    """First free spot, lowest row first, for any of the turned masks; returns turn, row, column."""
    best = (-1, 1 << 30, 0)
    for r in range(len(spans) - 1):
        c = cells[spans[r] : spans[r + 1]]
        h, w = c[:, 0].max() + 1, c[:, 1].max() + 1
        if w > size:
            continue
        for y in range(0, min(best[1], grid.shape[0] - h)):
            found = False
            for x in range(0, size - w + 1):
                free = True
                for k in range(len(c)):
                    if grid[y + c[k, 0], x + c[k, 1]]:
                        free = False
                        break
                if free:
                    best = (r, y, x)
                    found = True
                    break
            if found:
                break
    return best


def islands(pieces):
    """Every texture island, turned to its narrowest box: piece, vertices, faces, coordinates in units."""
    import cv2

    out = []
    for i, p in enumerate(pieces):
        g = groups(len(p.uv), np.r_[p.f[:, 0], p.f[:, 1]], np.r_[p.f[:, 1], p.f[:, 2]])
        for k in range(g.max() + 1):
            v = np.nonzero(g == k)[0]
            own = g[p.f[:, 0]] == k
            q = p.uv[v] * p.density
            if p.worth is not None:
                a, b, c = p.v[p.f[own]].transpose(1, 0, 2)
                area = np.linalg.norm(np.cross(b - a, c - a), axis=1)
                order = np.argsort(p.worth[own])
                most_of_it = np.searchsorted(np.cumsum(area[order]), 0.8 * area.sum())
                q *= p.worth[own][order[min(most_of_it, len(order) - 1)]]
            (_, _), _, angle = cv2.minAreaRect(q.astype("f4"))
            c, s = np.cos(np.radians(-angle)), np.sin(np.radians(-angle))
            q = q @ np.array(((c, s), (-s, c)))
            where = np.full(len(p.uv), -1)
            where[v] = np.arange(len(v))
            out.append([i, v, where[p.f[own]], q - q.min(0)])
    return out


def pack(pieces, size, region=None, cell=2, most=1e9):
    """Lay every island out in one rectangle, as large as fits; returns texels per unit."""
    from scipy.ndimage import binary_dilation

    charts = islands(pieces)
    left, top0, wide, high = region or (0, 0, size, size)
    n, rows = wide // cell, high // cell
    reach = PAD // 2
    disc = np.hypot(*np.mgrid[-reach : reach + 1, -reach : reach + 1]) <= reach + 0.3

    def attempt(scale):
        grid = np.zeros((6 * rows, n), np.uint8)
        jobs = []
        for c in charts:
            q = c[3] * scale + reach + 1
            m = int(np.ceil(q.max())) + reach + 2
            m += -m % cell
            tri, bary = np.full((m, m), -1, np.int64), np.zeros((m, m, 3))
            raster(q / m, c[2], m, tri, bary)
            hit = tri >= 0
            hit[tuple(q[:, ::-1].astype(int).T)] = True
            mask = binary_dilation(hit, disc).reshape(m // cell, cell, m // cell, cell).any((1, 3))
            jobs.append((mask, m))
        order = np.argsort([-j[0].sum() for j in jobs])
        spots, top = [None] * len(charts), 0
        rng = np.random.default_rng(0)
        for k in order:
            mask, m = jobs[k]
            cells, spans, shifts = [], [0], []
            for r in range(4):
                e = np.argwhere(np.rot90(mask, r))
                shifts.append(e.min(0))
                e = rng.permutation(e - e.min(0))
                far = np.argsort(-np.abs(e - e.mean(0)).max(1), kind="stable")[:8]
                cells.append(np.r_[e[far], e])
                spans.append(spans[-1] + len(cells[-1]))
            c = np.concatenate(cells).astype(np.int64)
            r, y, x = _place(grid, c, np.array(spans), n)
            if r < 0:
                return None, 1 << 30
            e = cells[r]
            grid[y + e[:, 0], x + e[:, 1]] = 1
            top = max(top, y + e[:, 0].max() + 1)
            spots[k] = r, (y - shifts[r][0]) * cell, (x - shifts[r][1]) * cell, m
        return spots, top

    area = sum(len(c[2]) and np.abs(np.linalg.det(np.stack([c[3][c[2][:, 1]] - c[3][c[2][:, 0]], c[3][c[2][:, 2]] - c[3][c[2][:, 0]]], 1))).sum() / 2 for c in charts)
    scale, best = min(np.sqrt(0.62 * wide * high / area), most), None
    low, high_ = 0.0, np.inf
    for _ in range(14):
        spots, top = attempt(scale)
        if top <= rows:
            best, low = (scale, spots), scale
            if scale >= most:
                break
        else:
            high_ = scale
        if best and high_ / low < 1.012:
            break
        scale = np.sqrt(low * high_) if low and high_ < np.inf else scale * (1.06 if low else np.clip(np.sqrt(rows / min(top, 6 * rows)), 0.75, 0.97))
        scale = min(scale, most)
    scale, spots = best
    for p in pieces:
        p.uv = p.uv * 0
    for (i, v, _, q), (r, y, x, m) in zip(charts, spots):
        q = q * scale + reach + 1
        for _ in range(r):  # np.rot90 takes (row, column) to (last column - column, row)
            q = np.stack([q[:, 1], m - q[:, 0]], 1)
        pieces[i].uv[v] = (q + (x + left, y + top0)) / size
    return scale


# the wrapper forgets to declare these, so the float would be refused
_u, _s, _p = ctypes.c_uint, ctypes.c_size_t, ctypes.c_void_p
mo.lib.meshopt_simplifyWithAttributes.argtypes = [_p, _p, _s, _p, _s, _s, _p, _s, _p, _s, _p, _s, ctypes.c_float, _u, _p]
mo.lib.meshopt_simplifyWithAttributes.restype = _s


def levels(p, shares=(0.4, 0.14)):
    """Coarser triangle lists over the same vertices."""
    p.lods = [p.f]
    v, idx = np.ascontiguousarray(p.v, "f4"), np.ascontiguousarray(p.f.ravel(), "u4")
    at = np.ascontiguousarray(np.c_[p.n, p.uv * 4], "f4")
    for share, slack in zip(shares, (0.12, 0.35)):
        out = np.zeros_like(idx)
        k = mo.simplify_with_attributes(out, idx, v, at, np.array([0.25, 0.25, 0.25, 0.05, 0.05], "f4"),
                                        target_index_count=int(len(p.f) * share) * 3, target_error=slack,
                                        options=4 | 8)  # absolute error, drop small loose parts
        p.lods.append(out[:k].reshape(-1, 3).astype(int))


# ---- texels ------------------------------------------------------------------------------------------------

@nb.njit(cache=True)
def raster(uv, f, size, tri, bary):
    """Triangle and barycentric coordinates of every texel centre; slivers claim the texels they touch."""
    for k in range(len(f)):
        a, b, c = uv[f[k, 0]] * size - 0.5, uv[f[k, 1]] * size - 0.5, uv[f[k, 2]] * size - 0.5
        det = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])
        if abs(det) < 1e-12:
            continue
        x0, x1 = max(int(np.floor(min(a[0], b[0], c[0]))), 0), min(int(np.ceil(max(a[0], b[0], c[0]))), size - 1)
        y0, y1 = max(int(np.floor(min(a[1], b[1], c[1]))), 0), min(int(np.ceil(max(a[1], b[1], c[1]))), size - 1)
        edge = max(np.hypot(b[0] - a[0], b[1] - a[1]), np.hypot(c[0] - a[0], c[1] - a[1]), np.hypot(c[0] - b[0], c[1] - b[1]))
        slack = 0.75 * edge / abs(det)  # three quarters of a texel beyond the edges
        for y in range(y0, y1 + 1):
            for x in range(x0, x1 + 1):
                v = ((x - a[0]) * (c[1] - a[1]) - (y - a[1]) * (c[0] - a[0])) / det
                w = ((b[0] - a[0]) * (y - a[1]) - (b[1] - a[1]) * (x - a[0])) / det
                u = 1 - v - w
                inside = min(u, v, w)
                if inside >= -min(slack, 0.6) and (tri[y, x] < 0 or inside > min(bary[y, x, 0], bary[y, x, 1], bary[y, x, 2])):
                    tri[y, x] = k
                    bary[y, x, 0], bary[y, x, 1], bary[y, x, 2] = u, v, w


def land(part, full, p, n, reach=0.42):
    """Walk along the normal from just outside to the sculpted surface."""
    P, N = cp.asarray(p, "f4"), cp.asarray(n, "f4")
    t = cp.full(len(P), 0.14, "f4")
    d = part.lookup(full, P + N * t[:, None])
    # start further out where the surface is raised
    for _ in range(6):
        up = d < 0
        t = cp.where(up, t + 0.05, t)
        d = cp.where(up, part.lookup(full, P + N * t[:, None]), d)
    done = cp.zeros(len(P), bool)
    for _ in range(40):
        step = cp.clip(d * 0.8, 0.004, 0.1)
        t2 = t - step
        d2 = part.lookup(full, P + N * t2[:, None])
        hit = (d2 <= 0) & ~done
        t = cp.where(done, t, cp.where(hit, t - step * d / cp.maximum(d - d2, 1e-6), t2))
        d = cp.where(done | hit, d, d2)
        done |= hit | (t2 < -reach)
        if bool(done.all()):
            break
    q = P + N * t[:, None]
    miss = (t < -reach) | (cp.abs(part.lookup(full, q)) > 0.05)
    if bool(miss.any()):
        s = P[miss]
        for _ in range(6):
            g = cp.asarray(part.normals(full, cp.asnumpy(s)), "f4")
            s = s - g * part.lookup(full, s)[:, None] * 0.9
        q[miss] = s
    return cp.asnumpy(q)


def texel(p, size):
    """How long one texel is on the surface, for every vertex: the same all over an island."""
    g = groups(len(p.uv), np.r_[p.f[:, 0], p.f[:, 1]], np.r_[p.f[:, 1], p.f[:, 2]])
    a, b, c = p.v[p.f].transpose(1, 0, 2)
    d, e = p.uv[p.f[:, 1]] - p.uv[p.f[:, 0]], p.uv[p.f[:, 2]] - p.uv[p.f[:, 0]]
    k = g[p.f[:, 0]]
    real = np.bincount(k, np.linalg.norm(np.cross(b - a, c - a), axis=1), g.max() + 1)
    flat = np.bincount(k, np.abs(d[:, 0] * e[:, 1] - d[:, 1] * e[:, 0]), g.max() + 1)
    return (np.sqrt(real / np.maximum(flat, 1e-12)) / size)[g]


def strides(v, f, uv, size):
    """Per triangle, how far one texel to the right and one down lead over the surface."""
    t, u = v[f], uv[f] * size
    e1, e2, d1, d2 = t[:, 1] - t[:, 0], t[:, 2] - t[:, 0], u[:, 1] - u[:, 0], u[:, 2] - u[:, 0]
    det = d1[:, 0] * d2[:, 1] - d1[:, 1] * d2[:, 0]
    k = np.where(np.abs(det) > 1e-9, 1 / np.where(det == 0, 1, det), 0)[:, None]
    out = np.stack([(e1 * d2[:, 1:] - e2 * d1[:, 1:]) * k, (e2 * d1[:, :1] - e1 * d2[:, :1]) * k], 1)
    return out / np.maximum(np.linalg.norm(out, axis=2, keepdims=True) / 0.08, 1)  # a sliver's own directions mean little


SHARE = 9  # a border texel holds: its second material times this, plus how many of its 16 parts that one fills (1 to 8)


def borders(slot, y, x, shape):
    """Which of these texels touch one of another material."""
    grid = np.full((shape[0] + 2, shape[1] + 2), 255, "u1")
    grid[y + 1, x + 1] = slot
    out = np.zeros(len(y), bool)
    for j in (0, 1, 2):
        for i in (0, 1, 2):
            near = grid[y + j, x + i]
            out |= (near != slot) & (near != 255)
    return np.nonzero(out)[0]


def shares(slot, k, step, look):
    """Look at border texels k in 4 by 4 parts. Sets the material that fills most of each one, returns the second one
    and its share. `look` names the materials at an offset from the middle of those texels; without this a painted
    line two texels wide would be a flight of steps."""
    votes = np.zeros((len(k), len(SLOTS)), "u1")
    for j in range(4):
        for i in range(4):
            m = look(step[:, 0] * ((i + 0.5) / 4 - 0.5) + step[:, 1] * ((j + 0.5) / 4 - 0.5))
            votes[np.arange(len(k)), m] += 1
    order = np.argsort(-votes.astype(int), axis=1, kind="stable")
    first, second = order[:, 0], order[:, 1]
    n = votes[np.arange(len(k)), second].astype(int)
    n = np.round(16 * n / np.maximum(n + votes[np.arange(len(k)), first], 1)).astype(int)
    slot[k] = first
    seam = np.zeros(len(slot), "u1")
    seam[k] = np.where(n > 0, second * SHARE + np.minimum(n, 8), 0)
    return seam


def bake_piece(p, part, whole, size, maps):
    # only the box this piece fills
    corner = np.maximum(np.floor(p.uv.min(0) * size).astype(int) - 2, 0)
    m = int((np.ceil(p.uv.max(0) * size).astype(int) + 2 - corner).max())
    tri = np.full((m, m), -1, np.int64)
    bary = np.zeros((m, m, 3))
    raster((p.uv * size - corner) / m, p.f, m, tri, bary)
    tri[size - corner[1] :] = -1
    tri[:, size - corner[0] :] = -1
    y, x = np.nonzero(tri >= 0)
    if len(y) == 0:
        return 0
    f = p.f[tri[y, x]]
    b = bary[y, x][:, :, None]
    P, N, T = ((a[f] * b).sum(1) for a in (p.v, p.n, p.t[:, :3]))
    N, T = (a / np.maximum(np.linalg.norm(a, axis=1, keepdims=True), 1e-9) for a in (N, T))
    B = np.cross(p.n, p.t[:, :3]) * p.t[:, 3:]
    B = (B[f] * b).sum(1)
    B /= np.maximum(np.linalg.norm(B, axis=1, keepdims=True), 1e-9)
    # A shell's own bevels say more than a few texels could: there the mesh gives the normal, and only grooves are drawn.
    # Its texels belong to its layer, whatever else is near.
    shells = {i: l.shell[0][l.shell[1]].mean(1) for i, l in enumerate(part.layers) if l.shell}
    plain = None
    if shells:
        d, k = cKDTree(np.concatenate(list(shells.values()))).query(p.v[p.f].mean(1))
        plain = np.where(d < 1e-3, np.repeat(list(shells), [len(c) for c in shells.values()])[k], -1)[tri[y, x]]
    minor = np.array([l.minor for l in part.layers])
    full = part.merged()
    cubic = nd.spline_filter(full, order=3, mode="nearest")
    fine = nd.gaussian_filter(full, 0.05 / part.h, mode="nearest")
    broad = nd.gaussian_filter(full, 0.22 / part.h, mode="nearest")
    n = len(y)
    out = np.empty((n, 6), "f4")
    slot = np.empty(n, "u1")
    spot = np.empty((n, 3), "f4")
    wide = (texel(p, size)[f] * b[:, :, 0]).sum(1)
    tint = np.ones((n, 3), "f4")
    for i in range(0, n, 400000):
        s = slice(i, i + 400000)
        q = land(part, full, P[s], N[s])
        wn = part.normals(cubic, q, part.h * 0.75)
        own, at = part.owner(q), q
        if plain is not None:
            on = (plain[s] >= 0) & ~minor[own]  # a bolt is sculpted even on a shell
            own, wn, at = np.where(on, plain[s], own), np.where(on[:, None], N[s], wn), np.where(on[:, None], P[s], q)
        ao = openness(q, wn, whole, (full, part.lo, part.h), 64)
        if p.bent:  # shut in the A pose, in the light when the limb bends
            d, k = p.bent[0].query(P[s], 3)
            d = 1 / (d + 0.02)
            ao = np.maximum(ao, 0.42 * (p.bent[1][k] * d).sum(1) / d.sum(1))
        wn, light, sharp, wash = part.marked(at, wn, own, wide[s])
        spot[s] = at
        # exact inverse of the shader's basis
        m = np.stack([T[s], B[s], N[s]], 2)
        c = np.linalg.solve(m, wn[:, :, None])[:, :, 0]
        c[:, 2] = np.maximum(c[:, 2], 0.12)
        c /= np.linalg.norm(c, axis=1, keepdims=True)
        out[s, 0], out[s, 1], out[s, 2] = c[:, 0], c[:, 1], ao * light
        out[s, 3] = cp.asnumpy(part.lookup(fine, q)) / 0.05 + sharp
        out[s, 4] = cp.asnumpy(part.lookup(broad, q)) / 0.22 - 0.7 * wash
        slot[s] = numbers(part.material(at, own))
        if any(l.stain for l in part.layers):
            for j, l in enumerate(part.layers):
                if l.stain and (own == j).any():
                    tint[s][own == j] = l.stain(at[own == j])
    k = borders(slot, y, x, tri.shape)
    step = strides(p.v, p.f, p.uv, size)[tri[y[k], x[k]]]

    def look(off):
        at = spot[k] + off
        own = part.owner(at)
        if plain is not None:
            own = np.where((plain[k] >= 0) & ~minor[own], plain[k], own)
        return numbers(part.material(at, own))

    seam = shares(slot, k, step, look)
    y, x = y + corner[1], x + corner[0]
    if any(l.stain for l in part.layers):
        maps.setdefault("tint", np.ones((size, size, 3), "f4"))[y, x] = tint
    maps["normal"][y, x] = out[:, :2]
    maps["ao"][y, x] = out[:, 2]
    maps["edge"][y, x] = out[:, 3]
    maps["bulge"][y, x] = out[:, 4]
    maps["slot"][y, x], maps["seam"][y, x] = slot, seam
    maps["mask"][y, x] = True
    return n


def pad(maps):
    """Grow the islands over the empty texels."""
    from scipy.ndimage import distance_transform_edt

    i = distance_transform_edt(~maps["mask"], return_distances=False, return_indices=True)
    for k in maps:
        if k != "mask":
            maps[k] = maps[k][tuple(i)]


# ---- all of it ---------------------------------------------------------------------------------------------

def same(a, b):
    """Do two builds of a sided piece have the same shape and paint?"""
    if a.shape != b.shape or len(a.layers) != len(b.layers):
        return False
    if float(cp.abs(a.merged() - b.merged()).max()) > 1e-3:
        return False
    v, _, _, _ = a.surface(step=3)
    return (a.material(v) != b.material(v)).mean() < 0.002


def half(a):
    """Half the size, each texel a soft mean of four by four: a plain mean of two by two leaves thin slanted lines beaded."""
    for axis in (0, 1):
        a = np.moveaxis(a, axis, 0)
        q = np.concatenate([a[:1], a, a[-1:]])
        a = np.moveaxis((q[0:-3:2] + 3 * q[1:-2:2] + 3 * q[2:-1:2] + q[3::2]) / 8, 0, axis)
    return a


def soft(a):
    """A little of the neighbours in every texel, at the same size: takes the steps off slanted grooves."""
    for axis in (0, 1):
        a = np.moveaxis(a, axis, 0)
        q = np.concatenate([a[:1], a, a[-1:]])
        a = np.moveaxis((q[:-2] + 4 * q[1:-1] + q[2:]) / 6, 0, axis)
    return a


def run(kit, size=4096, only=None, again=()):
    """Bake at twice the shipped size: averaged down, shades and edges are free of steps. Normals and materials keep
    the full size, for close views and so that the painter can blend materials where they meet. With `again`, only these slots are made anew and
    everything else comes from the last bake."""
    from body import Body
    from preview import pieces as listed

    t0 = time.time()
    module = load(kit)
    body = module.B
    whole = Whole(body)
    todo = []
    makers, blocks = {}, {}
    for name, (make, side) in listed(kit).items():
        if again and group(name) not in again:
            continue
        if not only or name in only or name[:-2] in only:
            makers.setdefault(name[:-2] if side else name, {})[side] = make
    for name, sides in makers.items():
        first = next(iter(sides))
        part = sides[first](first)
        p = Piece(name + (f"_{first}" if first else ""), first, sides[first], weights=part.weights, density=part.density)
        if getattr(part, "ready", False):  # brings its own mesh and bakes itself (faces.py)
            part.mesh(p)
            p.part = part
        else:
            p.v, p.f, p.glass = polish(part, *lowpoly(part))
        todo.append(p)
        if first and len(sides) > 1:
            other = sides["R"]("R")
            if same(part, other):
                todo.append(Piece(name + "_R", "R", sides["R"], twin=p.name, weights=part.weights))
                whole.add(part, (1, -1), blocks.setdefault(name, []))
            else:
                q = Piece(name + "_R", "R", sides["R"], weights=other.weights, density=other.density)
                q.v, q.f, q.glass = polish(other, *lowpoly(other))
                todo.append(q)
                whole.add(part, (1,), blocks.setdefault(name, []))
                whole.add(other, (-1,), blocks[name])
            del other
        else:
            whole.add(part, (1,), blocks.setdefault(name, []))
        del part
        free()
    folder, old = OUT / kit, {}
    if again:
        with np.load(folder / "mesh.npz") as z:
            old = {k: z[k] for k in z.files}
        with np.load(folder / "blocks.npz") as z:
            for k in (k for k in z.files if k.endswith("|at")):
                name = k.split("|")[0]
                if group(name) not in again:
                    at, d = z[k], z[k[:-2] + "d"]
                    blocks.setdefault(name, []).append((at, d))
                    w = tuple(slice(a, a + n) for a, n in zip(at, d.shape))
                    whole.a[w] = cp.minimum(whole.a[w], cp.asarray(d))
    whole.finish()
    print(f"shapes {time.time() - t0:.0f}s", flush=True)
    own = [p for p in todo if not p.twin]
    before = {p.name: len(p.f) for p in own}
    posed = (OUT / kit / "suit_mesh.npz").exists() and not only and not any(p.part for p in own)
    if posed:
        beside = [(k, old[k + ".v"], old[k + ".f0"], ast.literal_eval(str(old[k + ".w"]))) for k in old.get("names", ()) if group(k) not in again]
        cull_posed(kit, body, todo, cp.ascontiguousarray(whole.a), beside)
        print(f"looked at from all round, {time.time() - t0:.0f}s", flush=True)
    for p in own:
        if p.part:
            print(f"  {p.name}: {len(p.f)} triangles, {len(p.v)} vertices", flush=True)
            continue
        if not posed:
            p.v, p.f = cull(p.v, p.f, cp.ascontiguousarray(whole.a if p.side != "R" else whole.a[::-1]))
        count = finish(p)
        p.worth = worth(p, cp.ascontiguousarray(whole.a if p.side != "R" else whole.a[::-1]))
        print(f"  {p.name}: {before[p.name]} -> {len(p.f)} triangles, {len(p.v)} vertices, {count} islands", flush=True)
    density = {}
    for g, (x, y, w, h) in REGIONS.items():
        k = size // 256
        if some := [p for p in own if group(p.name) == g]:
            density[g] = pack(some, size, tuple(a * k // 8 for a in (x, y, w, h)), most=42.0 * size / 2048)
    print("texels per unit:", ", ".join(f"{g} {d:.1f}" for g, d in density.items()), f"{time.time() - t0:.0f}s", flush=True)
    maps = {"normal": np.zeros((size, size, 2), "f4"), "ao": np.ones((size, size), "f4"), "edge": np.zeros((size, size), "f4"),
            "bulge": np.zeros((size, size), "f4"), "slot": np.zeros((size, size), "u1"), "seam": np.zeros((size, size), "u1"), "mask": np.zeros((size, size), bool)}
    filled = 0
    for p in own:
        levels(p)
        if p.part:
            maps.setdefault("tint", np.ones((size, size, 3), "f4"))
            maps.setdefault("strand", np.zeros((size, size, 2), "f4"))
            filled += p.part.bake(p, whole.a, size, maps)
            continue
        part = p.make(p.side)
        filled += bake_piece(p, part, cp.ascontiguousarray(whole.a if p.side != "R" else whole.a[::-1]), size, maps)
        del part
        free()
    print(f"baked {filled / size / size:.0%} of the texels, {time.time() - t0:.0f}s", flush=True)
    pad(maps)
    maps = {k: a if a.dtype == np.uint8 else soft(a) if k == "normal" else half(a) for k, a in maps.items() if k != "mask"}
    folder.mkdir(parents=True, exist_ok=True)
    if again:
        with np.load(folder / "maps.npz") as z:
            for k in {*z.files, "seam"}:
                a = z[k] if k in z.files else np.zeros((size, size), "u1")  # a bake from before there were seams
                if k in maps and len(a) * 2 == len(maps[k]):  # normals of an older, coarser bake
                    a = a.repeat(2, 0).repeat(2, 1)
                n = len(a) // 256
                if k not in maps:
                    maps[k] = np.ones_like(a) if k == "tint" else np.zeros_like(a)
                for x, y, w, h in (tuple(c * n // 8 for c in REGIONS[g]) for g in again):
                    a[y : y + h, x : x + w] = maps[k][y : y + h, x : x + w]
                maps[k] = a
    np.savez_compressed(folder / "maps.npz", **{k: a if a.dtype == np.uint8 else a.astype("f2") for k, a in maps.items()})
    data, table = {}, []
    by = {p.name: p for p in own}
    for p in todo:
        q = by[p.twin or p.name]
        m = np.array((-1.0 if p.side == "R" else 1.0, 1, 1))
        k = p.name
        data[k + ".v"], data[k + ".n"], data[k + ".uv"] = (q.v * m).astype("f4"), (q.n * m).astype("f4"), q.uv.astype("f4")
        data[k + ".t"] = np.c_[q.t[:, :3] * m, q.t[:, 3] * m[0]].astype("f4")
        for i, f in enumerate(q.lods):
            data[f"{k}.f{i}"] = (f[:, ::-1] if p.side == "R" else f).astype("u4")
        w = opposite(q.weights) if p.side == "R" else q.weights
        data[k + ".w"] = np.array(repr(w))
        table.append(k)
    if again:
        for g, d in zip(REGIONS, old["density"]):
            density.setdefault(g, d)
        kept = [k for k in old["names"] if group(k) not in again]
        data |= {k: a for k, a in old.items() if k.rsplit(".", 1)[0] in kept}
        table = [k for k in old["names"] if k in table or k in kept] + [k for k in table if k not in old["names"]]
    np.savez_compressed(folder / "mesh.npz", names=np.array(table), size=size, density=np.array([density.get(g, 0) for g in REGIONS]), **data)
    np.savez_compressed(folder / "blocks.npz", **{f"{n}|{i}|{'at' if j == 0 else 'd'}": a for n, l in blocks.items() for i, b in enumerate(l) for j, a in enumerate(b)})
    tris = [sum(len(data[f"{k}.f{i}"]) for k in table) for i in range(3)]
    print(f"{len(table)} pieces, {sum(len(data[k + '.v']) for k in table)} vertices, triangles {tris}, {time.time() - t0:.0f}s")


if __name__ == "__main__":
    slots = [s for a in sys.argv[2:] if a.startswith("again=") for s in a[6:].split(",")]
    rest = [a for a in sys.argv[2:] if not a.startswith("again=")]
    run(sys.argv[1], int(rest[0]) if rest else 4096, rest[1:] or None, slots)
