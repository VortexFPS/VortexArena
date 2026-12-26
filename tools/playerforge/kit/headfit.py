"""Cut the heads of Blender Studio's CC0 realistic bodies and lay out their pictures.

blender-python headfit.py <human_base_meshes.blend>

Run mannequin.py first: the heads follow the same fit as the bodies. Writes <sex>_head.npz beside its files, which
faces.py reads: the light cage, the sculpted surface as eight by eight cells to a cage face, and texture islands for
the face, the back of the head and the two ears.
"""

import os
import sys
from pathlib import Path

import bpy  # before bmesh, which it brings along
import bmesh  # noqa: E402, I001
import numpy as np
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components
from scipy.spatial import cKDTree

FOLDER = Path(os.environ.get("FORGE_FIT") or Path(os.environ["TMPDIR"]) / "mann")


def cut(src, fits):
    """Both heads in the kit's space: points, cage faces, the source's texture coordinates, cells."""
    bpy.ops.wm.open_mainfile(filepath=src, use_scripts=False)
    data = {}
    for n in ("male", "female"):
        o = bpy.data.objects[f"GEO-body_{n}_realistic"]
        lv = {}
        for level in (0, 2, 3):
            for m in o.modifiers:
                if m.type == "MULTIRES":
                    m.levels = m.render_levels = level
            dg = bpy.context.evaluated_depsgraph_get()
            dg.update()
            e = o.evaluated_get(dg)
            me = e.to_mesh()
            v = np.empty(len(me.vertices) * 3, "f4")
            me.vertices.foreach_get("co", v)
            v = v.reshape(-1, 3)
            ps = np.empty(len(me.polygons), "i4")
            me.polygons.foreach_get("loop_total", ps)
            l = np.empty(len(me.loops), "i4")
            me.loops.foreach_get("vertex_index", l)
            M = np.array(o.matrix_world)
            v = v @ M[:3, :3].T + M[:3, 3]
            lv[level] = (v.astype(float), ps, l)
            e.to_mesh_clear()
        z = np.load(f"{fits}/{n}_fit.npz")
        raw2, fit2 = lv[2][0], z["v2"].astype(float)
        s = 66.4 / (raw2[:, 2].max() - raw2[:, 2].min())
        c = [(raw2[:, 0].min() + raw2[:, 0].max()) / 2, 0, raw2[:, 2].min()]
        N = lambda v: (v - c) * s + [0, 0, -27.5]
        a2, a3 = N(raw2), N(lv[3][0])
        near = (a3[:, 2] > 22) & (abs(a3[:, 0]) < 9)
        d, i = cKDTree(a2).query(a3[near], k=6)
        w = 1 / (d + 1e-3) ** 2
        w /= w.sum(1, keepdims=True)
        q = np.full((len(a3), 3), np.nan)
        q[near] = a3[near] + ((fit2 - a2)[i] * w[:, :, None]).sum(1)
        ps0, l0 = lv[0][1:]
        st0 = np.r_[0, np.cumsum(ps0)]
        d3 = lv[3][2].reshape(-1, 4)
        # dense faces come cage face by cage face; a face of k corners holds k*16
        st3 = np.r_[0, np.cumsum(ps0 * 16)]
        assert st3[-1] == len(d3)
        uv0 = z["uv0"]
        quad = ps0 == 4
        cage = q[: len(lv[0][0])]
        top = np.array(
            [
                quad[k]
                and np.nanmin(cage[l0[st0[k] : st0[k + 1]], 2]) > 25.6
                and not np.isnan(cage[l0[st0[k] : st0[k + 1]]]).any()
                and abs(cage[l0[st0[k] : st0[k + 1]], 0]).max() < 5
                for k in range(len(ps0))
            ]
        )
        ids = np.nonzero(top)[0]
        f = l0[st0[ids][:, None] + np.arange(4)]
        u = uv0[st0[ids][:, None] + np.arange(4)]
        cells = np.stack([d3[st3[k] : st3[k + 1]] for k in ids])  # faces, 64, 4
        # the corner of the cage face each cell starts from
        print(
            n,
            len(ids),
            "cell 0 corner",
            [(cells[:, 0, j] == f[:, 0]).mean() for j in range(4)],
            "cell 7",
            [(cells[:, 7, j] == f[:, 1]).mean() for j in range(4)],
            "cell 63",
            [(cells[:, 63, j] == f[:, 2]).mean() for j in range(4)],
            "cell 56",
            [(cells[:, 56, j] == f[:, 3]).mean() for j in range(4)],
        )
        print(" not quads near the head:", int((~quad).sum()))
        data[n] = (q, f, u, cells)
    return data


def unwrap(data, out):
    """Islands of true scale with one seam round the back of the ears."""
    xy = (
        [(k % 6 + 1, k // 6 + 1) for k in range(36)]
        + [(x, 0) for x in range(7)]
        + [(7, y) for y in range(7)]
        + [(x, 7) for x in range(7, 0, -1)]
        + [(0, y) for y in range(7, 0, -1)]
    )
    at = np.array(xy)[:, None] + np.array([(0, 0), (1, 0), (1, 1), (0, 1)])
    key = at[..., 1] * 9 + at[..., 0]
    for s in ("male", "female"):
        v, f, u, c = data[s]
        g = np.zeros((len(f), 81), int)
        for k in range(64):
            for j in range(4):
                g[:, key[k, j]] = c[:, k, j]
        lab = np.unique(np.round(np.c_[f.reshape(-1, 1), u.reshape(-1, 2) * 4096]).astype(int), axis=0, return_inverse=True)[1].reshape(
            -1, 4
        )
        n = lab.max() + 1
        e = np.c_[np.repeat(lab[:, 0], 3), lab[:, 1:].ravel()]
        isl = connected_components(coo_matrix((np.ones(len(e)), (e[:, 0], e[:, 1])), (n, n)), directed=False)[1][lab[:, 0]]
        kind = np.zeros(len(f), "U8")
        for i in range(isl.max() + 1):
            q = v[f[isl == i]].reshape(-1, 3)
            lo, hi = q.min(0), q.max(0)
            m = (isl == i).sum()
            kind[isl == i] = (
                "head"
                if m > 1000
                else "socket"
                if m == 225
                else "ear"
                if lo[2] > 32 and abs(q[:, 0]).min() > 2.4
                else "mouth"
                if hi[1] < -1 and lo[2] > 30
                else "neck"
            )
        # rows of faces counted from the lids and from the lips
        ring = np.full(len(f), 99)
        ring[np.isin(kind, ("head", "ear", "neck"))] = 0
        verts = lambda m: np.isin(f, np.unique(f[m])).any(1)
        for r in range(1, 9):
            new = (ring == 99) & np.isin(kind, ("socket", "mouth")) & verts((ring < r) & (ring < 99))
            ring[new] = r
        mid = v[f].mean(1)
        keep = (
            (kind == "head")
            | (kind == "ear")
            | ((kind == "socket") & (ring <= 4))
            | ((kind == "mouth") & (ring <= 1))
            | ((kind == "neck") & (v[f][:, :, 2].min(1) > 26.4))
        )
        print(s, {k: int(((kind == k) & keep).sum()) for k in np.unique(kind)})
        # two islands: what faces forward, and the back of the head with the nape
        line = np.interp(mid[:, 2], [26, 29, 31, 32.3, 34.8, 37, 39], [1.1, 1.1, 0.75, 0.45, 0.55, 0.2, -0.4])
        part = np.where(kind == "ear", 2, np.where(mid[:, 1] < line, 0, 1))
        # no stray faces: every face goes with most of its neighbours
        for _ in range(6):
            k = np.nonzero((part < 2) & keep)[0]
            e = np.sort(np.stack([f[k], np.roll(f[k], -1, 1)], -1).reshape(-1, 2), 1)
            _, ei = np.unique(e, axis=0, return_inverse=True)
            ei = ei.ravel()
            own = np.repeat(k, 4)
            back = np.bincount(ei, part[own])
            cnt = np.bincount(ei)
            other = back[ei] - part[own]
            num = cnt[ei] - 1
            vote = np.bincount(own, other, len(f))
            tot = np.bincount(own, num, len(f))
            part = np.where((part < 2) & keep & (tot == 0), 2, part)
            part = np.where(
                (part == 0) & (vote >= tot * 0.7) & (tot > 0), 1, np.where((part == 1) & (vote <= tot * 0.3) & (tot > 0), 0, part)
            )
        ids = np.nonzero(keep)[0]
        bpy.ops.wm.read_factory_settings(use_empty=True)
        me = bpy.data.meshes.new("h")
        vi, inv = np.unique(f[ids], return_inverse=True)
        q = inv.reshape(-1, 4)
        me.from_pydata(v[vi].tolist(), [], q.tolist())
        assert len(me.polygons) == len(ids)
        ob = bpy.data.objects.new("h", me)
        bpy.context.scene.collection.objects.link(ob)
        bpy.context.view_layer.objects.active = ob
        ob.select_set(True)
        me.uv_layers.new(name="uv")
        bm = bmesh.new()
        bm.from_mesh(me)
        bm.faces.ensure_lookup_table()
        p = part[ids]
        for ed in bm.edges:
            l = [x.index for x in ed.link_faces]
            if len(l) == 2 and p[l[0]] != p[l[1]]:
                ed.seam = True
        bm.to_mesh(me)
        bm.free()
        bpy.ops.object.mode_set(mode="EDIT")
        bpy.ops.mesh.select_all(action="SELECT")
        bpy.ops.uv.unwrap(method="MINIMUM_STRETCH", fill_holes=True, iterations=60, margin=0)
        bpy.ops.object.mode_set(mode="OBJECT")
        uv = np.empty(len(me.loops) * 2, "f4")
        me.uv_layers[0].data.foreach_get("uv", uv)
        uv = uv.reshape(-1, 4, 2).astype(float)
        # every island to true scale
        lab = np.unique(np.round(np.c_[q.reshape(-1, 1), uv.reshape(-1, 2) * 16384]).astype(int), axis=0, return_inverse=True)[1].reshape(
            -1, 4
        )
        n = lab.max() + 1
        e = np.c_[np.repeat(lab[:, 0], 3), lab[:, 1:].ravel()]
        isl = connected_components(coo_matrix((np.ones(len(e)), (e[:, 0], e[:, 1])), (n, n)), directed=False)[1][lab[:, 0]]
        V = v[f[ids]]
        area = np.linalg.norm(np.cross(V[:, 2] - V[:, 0], V[:, 3] - V[:, 1]), axis=1) / 2
        d1, d2 = uv[:, 2] - uv[:, 0], uv[:, 3] - uv[:, 1]
        ua = np.abs(d1[:, 0] * d2[:, 1] - d1[:, 1] * d2[:, 0]) / 2
        for i in range(isl.max() + 1):
            m = isl == i
            k = np.sqrt(area[m].sum() / ua[m].sum())
            uv[m] *= k
            ua[m] *= k * k
            r = np.sqrt(ua[m] / np.maximum(area[m], 1e-9))
            print(
                "  island",
                i,
                m.sum(),
                "area %.0f" % area[m].sum(),
                "box",
                np.ptp(uv[m].reshape(-1, 2), axis=0).round(1),
                "density 5/50/95 %",
                np.quantile(r, (0.05, 0.5, 0.95)).round(2),
                "part",
                np.unique(p[m]),
            )
        dense = np.unique(g[ids])
        where = np.full(len(v), -1)
        where[dense] = np.arange(len(dense))
        cage = np.full(len(v), -1)
        cage[vi] = np.arange(len(vi))
        np.savez(
            f"{out}/{s}_head.npz",
            v=v[dense].astype("f4"),
            grid=where[g[ids]].astype("i4"),
            cage=where[vi].astype("i4"),
            f=q.astype("i4"),
            uv=uv.astype("f4"),
            part=isl.astype("i1"),
            kind=kind[ids],
            ring=ring[ids].astype("i1"),
        )


if __name__ == "__main__":
    unwrap(cut(sys.argv[-1], FOLDER), FOLDER)
