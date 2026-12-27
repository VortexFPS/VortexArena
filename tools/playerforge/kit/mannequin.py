"""Fit Blender Studio's CC0 realistic bodies to the arena rig in a relaxed A-pose.

Armour and suits are modelled around the result. Vertices are kept in the A-pose, where
gameplay deformation is mild, and unposed to the rig's T bind only on export.

blender-python mannequin.py <human_base_meshes.blend>   writes <sex>_fit.npz to $FORGE_FIT, or else $TMPDIR/mann
"""

import os
import sys
from pathlib import Path

import numpy as np
from scipy.interpolate import PchipInterpolator
from scipy.spatial import cKDTree

from rig import Rig, rotation, swing

FLOOR, HEIGHT = -27.5, 66.4
FORWARD = 1.0  # the source stands one unit in front of the rig's plumb line
FINGERS = ("index", "middle", "ring", "little", "thumb")
CHAINS = {
    "L": (("Bone", "Bone.001", "Bone.002"), ("Bone.003", "Bone.004", "Bone.005"), ("Bone.006", "Bone.007", "Bone.008"),
          ("Bone.009", "Bone.010", "Bone.011"), ("Bone.012", "Bone.013", "Bone.014")),
    "R": (("Bone.015", "Bone.016", "Bone.017"), ("Bone.018", "Bone.019", "Bone.020"), ("Bone.021", "Bone.022", "Bone.023"),
          ("Bone.024", "Bone.025", "Bone.026"), ("Bone.027", "Bone.028", "Bone.029")),
}
TIPS = 1.25  # length of the last finger segment, which has no child joint

# Joint centres read off the source meshes at rig scale (left side, before the forward shift).
MARKS = {
    "male": dict(
        shoulder=(7.2, 0.9, 25.3), elbow=(11.9, 0.5, 15.9), wrist=(14.6, -2.5, 7.2), hip=(3.7, -0.4, 6.8),
        knee=(5.5, 0.5, -9.2), ankle=(6.9, 2.2, -24.2), ball=(9.1, -2.2, -26.6),
        fingers=(((-4.9, 4.5), (-5.7, 3.5), (-6.2, 2.7), (-6.6, 1.95)), ((-4.1, 4.3), (-4.85, 3.0), (-5.3, 1.9), (-5.65, 1.1)),
                 ((-3.3, 4.1), (-3.8, 2.9), (-4.15, 1.8), (-4.4, 0.9)), ((-2.5, 4.2), (-2.4, 2.9), (-2.45, 2.0), (-2.45, 1.2)),
                 ((-3.5, 6.2), (-4.9, 5.95), (-6.0, 5.25), (-6.85, 4.6))),
        z=((-27.5, -27.5), (-24.2, -24.6), (-9.2, -8.0), (2.4, 4.5), (6.8, 8.2), (12.4, 13.0), (20, 20.6), (27, 27.3), (30, 30.0), (38.9, 38.9)),
    ),
    "female": dict(
        shoulder=(6.6, 0.4, 25.7), elbow=(9.9, 1.3, 15.4), wrist=(14.0, -1.1, 7.2), hip=(3.6, -0.2, 7.0),
        knee=(4.3, 0.3, -9.3), ankle=(5.0, 1.8, -24.2), ball=(6.6, -2.6, -26.6),
        fingers=(((-3.8, 4.6), (-4.5, 3.5), (-5.0, 2.6), (-5.3, 1.85)), ((-2.9, 4.3), (-3.5, 3.0), (-3.9, 1.8), (-4.15, 0.95)),
                 ((-2.0, 4.2), (-2.35, 2.8), (-2.65, 1.7), (-2.9, 0.85)), ((-1.1, 4.2), (-0.95, 2.9), (-1.0, 1.9), (-1.1, 1.2)),
                 ((-2.4, 6.3), (-3.9, 6.05), (-4.9, 5.25), (-5.7, 4.6))),
        z=((-27.5, -27.5), (-24.2, -24.6), (-9.3, -8.0), (3.4, 4.8), (7, 8.4), (13, 13.6), (20, 20.6), (27, 27.2), (30, 30.0), (38.9, 38.9)),
    ),
}
FLIP = np.array([-1.0, 1, 1])


def a_pose(rig, drop=47, elbow=8, clavicle=5):
    """World matrices of the authoring pose: arms down and out, elbows just bent."""
    m = rig.bind.copy()
    I = rig.index
    kids = lambda i: [i] + [k for j, p in enumerate(rig.parents) if p == i for k in kids(j)]

    def turn(joint, R):
        o = m[I[joint], :3, 3].copy()
        for i in kids(I[joint]):
            m[i, :3, :3] = R @ m[i, :3, :3]
            m[i, :3, 3] = R @ (m[i, :3, 3] - o) + o

    for s, k in (("L", 1), ("R", -1)):
        turn("shoulder_" + s, rotation((0, 1, 0), k * clavicle))
        for joint, child, down, fwd in (("upperarm_", "forearm_", drop, 0.0), ("forearm_", "hand_", drop + elbow, 0.22)):
            a, b = (m[I[n + s], :3, 3] for n in (joint, child))
            d = np.array([k * np.cos(np.radians(down)), -fwd, -np.sin(np.radians(down))])
            turn(joint + s, swing((b - a)[None], d[None])[0])
    return m


def heat(name, v, quads, starts, marks, spine):
    """Blender's bone-heat weights on the source mesh, one bone per rig joint."""
    import bpy

    bpy.ops.wm.read_factory_settings(use_empty=True)
    me = bpy.data.meshes.new(name)
    me.from_pydata((v * 0.03).tolist(), [], [quads[a:b].tolist() for a, b in zip(starts[:-1], starts[1:])])
    o = bpy.data.objects.new(name, me)
    ad = bpy.data.armatures.new("a")
    ao = bpy.data.objects.new("a", ad)
    for x in (o, ao):
        bpy.context.scene.collection.objects.link(x)
    bpy.context.view_layer.objects.active = ao
    bpy.ops.object.mode_set(mode="EDIT")
    for n, (a, b) in {**marks, **spine}.items():
        e = ad.edit_bones.new(n)
        e.head, e.tail = np.asarray(a) * 0.03, np.asarray(b) * 0.03
    bpy.ops.object.mode_set(mode="OBJECT")
    o.select_set(True)
    ao.select_set(True)
    bpy.ops.object.parent_set(type="ARMATURE_AUTO")
    w = {g.name: np.zeros(len(v)) for g in o.vertex_groups}
    names = [g.name for g in o.vertex_groups]
    for i, p in enumerate(me.vertices):
        for g in p.groups:
            w[names[g.group]][i] = g.weight
    return w


def sources(blend):
    """Both bodies of the file at the levels that are used: points, triangles, corners and corner counts."""
    import bpy

    bpy.ops.wm.open_mainfile(filepath=blend, use_scripts=False)

    def column(items, name, kind, width=1):
        a = np.empty(len(items) * width, kind)
        items.foreach_get(name, a)
        return a.reshape(-1, width) if width > 1 else a

    for name in ("male", "female"):
        body, d = bpy.data.objects[f"GEO-body_{name}_realistic"], {}  # the file has to stay open meanwhile
        for level in (0, 2):
            for m in body.modifiers:
                if m.type == "MULTIRES":
                    m.levels = m.render_levels = level
            graph = bpy.context.evaluated_depsgraph_get()
            graph.update()
            shown = body.evaluated_get(graph)
            mesh, place = shown.to_mesh(), np.array(body.matrix_world)
            mesh.calc_loop_triangles()
            d[f"v{level}"] = column(mesh.vertices, "co", "f4", 3) @ place[:3, :3].T + place[:3, 3]
            d[f"t{level}"] = column(mesh.loop_triangles, "vertices", "i4", 3)
            d[f"ls{level}"] = column(mesh.polygons, "loop_total", "i4")
            d[f"lv{level}"] = column(mesh.loops, "vertex_index", "i4")
            if level == 0:
                d["uv0"] = column(mesh.uv_layers[0].data, "uv", "f4", 2)
            shown.to_mesh_clear()
        yield name, d


def fit(name, d, rig):
    K = MARKS[name]
    raw = {l: d[f"v{l}"].astype(float) for l in (0, 2)}
    lo, hi = raw[2].min(0), raw[2].max(0)
    s = HEIGHT / (hi[2] - lo[2])
    raw = {l: (v - [(lo[0] + hi[0]) / 2, 0, lo[2]]) * s + [0, 0, FLOOR] for l, v in raw.items()}
    shift = np.array([0, FORWARD, 0])
    dense = raw[2]
    A = a_pose(rig)
    at = lambda n: A[rig.index[n], :3, 3]

    # Finger landmarks give (y, z); x is the middle of the flesh there.
    def flesh(y, z):
        k = (np.hypot(dense[:, 1] - y, dense[:, 2] - z) < 0.18) & (dense[:, 0] > 12)
        x = dense[k, 0]
        return np.array([(x.min() + x.max()) / 2, y, z])

    fingers = [[flesh(*p) for p in f] for f in K["fingers"]]
    J = {k: np.array(K[k]) for k in ("shoulder", "elbow", "wrist", "hip", "knee", "ankle", "ball")}
    toe = J["ball"] + [0.6, -2.6, 0]
    spine = {
        "spine1": ((0, 0.3, 6.5), (0, 0.6, 11)), "spine2": ((0, 0.6, 11), (0, 0.6, 15.5)),
        "spine3": ((0, 0.6, 15.5), (0, 0.8, 20)), "spine4": ((0, 0.8, 20), (0, 0.6, 27)),
        "neck": ((0, 0.4, 27), (0, -0.4, 31)), "head": ((0, -0.6, 31), (0, -1.6, 38)),
    }
    bones = {}
    for side, f in (("L", 1.0), ("R", FLIP)):
        for n, a, b in (("shoulder_", (1.0, 0.0, 26.6), J["shoulder"]), ("upperarm_", J["shoulder"], J["elbow"]),
                        ("forearm_", J["elbow"], J["wrist"]), ("upperleg_", J["hip"], J["knee"]), ("lowerleg_", J["knee"], J["ankle"]),
                        ("foot_", J["ankle"], J["ball"]), ("toe_", J["ball"], toe),
                        ("hand_", J["wrist"], np.mean([q[0] for q in fingers[:4]], 0))):
            bones[n + side] = (np.asarray(a) * f, np.asarray(b) * f)
        for chain, pts in zip(CHAINS[side], fingers):
            for i, n in enumerate(chain):
                bones[n] = (pts[i] * f, pts[i + 1] * f)
    starts = np.r_[0, np.cumsum(d["ls0"])]
    w = heat(name, raw[0], d["lv0"], starts, bones, spine)

    # Dense weights: smooth interpolation from the cage.
    dist, near = cKDTree(raw[0]).query(dense, k=8)
    kern = np.exp(-((dist / (dist[:, 3:4] + 1e-6)) ** 2))
    kern /= kern.sum(1, keepdims=True)
    names = list(w)
    W0 = np.stack([w[n] for n in names], 1)
    W0 /= np.maximum(W0.sum(1, keepdims=True), 1e-6)
    W2 = np.einsum("ij,ijk->ik", kern, W0[near])

    # Map each source bone onto the rig's bone.
    zmap = PchipInterpolator(*zip(*K["z"]))

    def torso(p):
        q = p + shift
        q[:, 2] = zmap(np.clip(p[:, 2], FLOOR, 38.9))
        return q

    def limb(p, a, b, A0, B0, cross=1.0, R0=None):
        u, U = b - a, B0 - A0
        k = np.linalg.norm(U) / np.linalg.norm(u)
        u = u / np.linalg.norm(u)
        r = p - a
        t = r @ u
        side = r - t[:, None] * u
        if R0 is None:
            R = swing(u[None], U[None])[0]
        else:
            R = swing((R0 @ u)[None], U[None])[0] @ R0
        return A0 + (t[:, None] * k * u + side * cross) @ R.T

    out = {}
    marks = {}
    for level, P, W in ((0, raw[0], W0), (2, dense, W2)):
        q = np.zeros_like(P)
        base = torso(P)
        for side, f in (("L", 1.0), ("R", FLIP)):
            m = {k: v * f for k, v in J.items()}
            fp = [[p * f for p in g] for g in fingers]
            # Hand: the four knuckles land on the rig's knuckles, a little larger than life for gloves.
            know = np.stack([g[0] for g in fp[:4]])
            want = np.stack([at(c[0]) for c in CHAINS[side][:4]])

            def frame(k, wrist):
                x = k.mean(0) - wrist
                y = k[3] - k[0]
                x /= np.linalg.norm(x)
                z = np.cross(x, y)
                z /= np.linalg.norm(z)
                return np.stack([x, np.cross(z, x), z], 1)

            size = 1.1
            R = frame(want, at("hand_" + side)) @ frame(know, m["wrist"]).T
            hand = lambda p: want.mean(0) + (p - know.mean(0)) @ R.T * size
            wrist = hand(m["wrist"][None])[0]
            tf = {
                "upperarm_" + side: lambda p: limb(p, m["shoulder"], m["elbow"], at("upperarm_" + side), at("forearm_" + side)),
                "forearm_" + side: lambda p: limb(p, m["elbow"], m["wrist"], at("forearm_" + side), wrist),
                "hand_" + side: hand,
                "upperleg_" + side: lambda p: limb(p, m["hip"], m["knee"], at("upperleg_" + side) - [0, 0.6, 0.75], at("lowerleg_" + side) + [0, 0.5, 0], 1.02),
                "lowerleg_" + side: lambda p: limb(p, m["knee"], m["ankle"], at("lowerleg_" + side) + [0, 0.5, 0], np.r_[at("foot_" + side)[:2], -24.4], 1.02),
            }
            sh = at("upperarm_" + side) - torso(m["shoulder"][None])[0]
            tf["shoulder_" + side] = lambda p, sh=sh: torso(p) + sh
            tail = m["ball"] - m["ankle"]
            aim = at("toe_" + side) - at("foot_" + side)
            turn = np.arctan2(aim[1], aim[0]) - np.arctan2(tail[1], tail[0])
            Rz = rotation((0, 0, 1), np.degrees(turn))
            foot = lambda p: ((p - [*m["ankle"][:2], FLOOR]) * 1.08) @ Rz.T + [*at("foot_" + side)[:2], FLOOR]
            tf["foot_" + side] = tf["toe_" + side] = foot
            for c, (chain, g) in enumerate(zip(CHAINS[side], fp)):
                ends = [at(n) for n in chain]
                if c == 4:  # the rig's thumb root lies inside the palm; follow its direction only
                    ends = [hand(g[0][None])[0]]
                    for i, n in enumerate(chain[1:]):
                        dirn = at(n) - at(chain[i])
                        ends.append(ends[-1] + dirn / np.linalg.norm(dirn) * np.linalg.norm(g[i + 1] - g[i]) * size)
                last = ends[-1] - ends[-2]
                ends.append(ends[-1] + last / np.linalg.norm(last) * np.linalg.norm(g[3] - g[2]) * size)
                for i, n in enumerate(chain):
                    tf[n] = lambda p, i=i, g=g, ends=ends: limb(p, g[i], g[i + 1], ends[i], ends[i + 1], size, R)
                marks[side + FINGERS[c]] = np.array(ends)
            marks["wrist" + side] = wrist
            for n, fn in tf.items():
                k = W[:, names.index(n)]
                q += k[:, None] * fn(P)
        k = sum(W[:, names.index(n)] for n in spine)
        q += k[:, None] * base
        out[level] = q
    full = np.zeros((len(dense), len(rig.names)))
    full0 = np.zeros((len(raw[0]), len(rig.names)))
    for i, n in enumerate(names):
        full[:, rig.index[n]] = W2[:, i]
        full0[:, rig.index[n]] = W0[:, i]
    return dict(v0=out[0], v2=out[2], w0=full0, w2=full, t0=d["t0"], t2=d["t2"], lv0=d["lv0"], ls0=d["ls0"], uv0=d["uv0"],
                pose=A, joints=A[:, :3, 3], **{"m_" + k: v for k, v in marks.items()})


if __name__ == "__main__":
    folder = Path(os.environ.get("FORGE_FIT") or Path(os.environ["TMPDIR"]) / "mann")
    folder.mkdir(parents=True, exist_ok=True)
    r = Rig(halves=False)
    for n, d in list(sources(sys.argv[-1])):
        np.savez(folder / f"{n}_fit.npz", **fit(n, d, r))
