"""The fitted mannequins as solids to build armour around: distance grids, draping and limb coordinates."""

import os
from pathlib import Path

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd

from rig import Rig
from sculpt import INF, Chart, Field, Frame, g32

STEP = 0.2


class Body:
    def __init__(self, sex="male", folder=None):
        folder = Path(folder or os.environ.get("FORGE_FIT") or Path(os.environ["TMPDIR"]) / "mann")
        self.sex = sex
        z = dict(np.load(folder / f"{sex}_fit.npz"))
        rig = Rig()
        if z["w0"].shape[1] < len(rig.names):
            z["pose"] = rig.halves(z["pose"], rig.bind[: z["w0"].shape[1]])
            z["w0"], z["w2"] = (rig.share(z[k]) for k in ("w0", "w2"))
        shape = self._slim(z, rig) if sex == "male" else self._full(z)
        self.data = z
        self.v, self.pose = z["v0"], z["pose"]
        ends = np.cumsum(z["ls0"])
        self.faces = np.split(z["lv0"], ends[:-1])  # mostly quads
        cache = folder / f"{sex}_sdf{shape}.npy"
        self.lo = np.floor(self.v.min(0)) - 4
        self.shape = tuple(int(n) for n in np.ceil((self.v.max(0) + 4 - self.lo) / STEP))
        if not cache.exists():
            np.save(cache, self._distance(z["v2"]).astype("f4"))
        a = cp.asarray(np.load(cache))
        self.sdf = a
        self.soft = {0: a}

    # the sculpted man is a strongman; the armour wants an athlete: narrower across below the chest
    WAIST = ((2, 1.0), (6, 0.97), (9, 0.94), (13, 0.88), (16, 0.835), (20, 0.86), (23, 0.93), (26, 0.965), (29, 1.0))

    def _slim(self, z, rig):
        import hashlib

        from scipy.interpolate import PchipInterpolator

        k = np.array(self.WAIST)
        across = PchipInterpolator(k[:, 0], k[:, 1])
        arm = [i for i, n in enumerate(rig.names) if n.startswith(("mid_arm", "mid_elbow", "upperarm", "forearm", "hand", "Bone", "bip01"))]
        for v, w in (("v0", "w0"), ("v2", "w2")):
            p = z[v].astype(float)
            s = np.where((p[:, 2] > 2) & (p[:, 2] < 29), across(np.clip(p[:, 2], 2, 29)), 1.0)
            s = 1 + (s - 1) * (1 - np.clip(z[w][:, arm].sum(1), 0, 1))
            p[:, 0] *= s
            z[v] = p.astype("f4")
        return "_" + hashlib.md5(k.tobytes()).hexdigest()[:6]

    # the sculpted woman's legs start far apart under a flat arch; the thighs meet below the hips and part in a V:
    # height, how far inside of the skin was, where it is to be
    THIGH = ((-14, 5.1, 5.1), (-12, 4.75, 4.70), (-8, 3.58, 3.3), (-6, 3.17, 2.76), (-4, 2.93, 2.3), (-2, 2.69, 1.75), (0, 2.14, 1.05),
             (1, 1.84, 0.74), (2, 1.48, 0.48), (3, 1.02, 0.3), (4, 0.62, 0.2), (5, 0.1, 0.1))  # fmt: skip

    def _full(self, z):
        import hashlib

        from scipy.interpolate import PchipInterpolator

        k = np.array(self.THIGH)
        skin, aim = (PchipInterpolator(k[:, 0], k[:, i]) for i in (1, 2))
        for v in ("v0", "v2"):
            p = z[v].astype(float)
            at = np.clip(p[:, 2], k[0, 0], k[-1, 0])
            x, was = np.abs(p[:, 0]), skin(at)
            inner = np.clip(1 - (x - was) / 5.2, 0, 1)
            inner = inner * inner * (3 - 2 * inner)
            leg = (p[:, 2] < k[-1, 0]) & (p[:, 2] > k[0, 0]) & (x < 9.5)
            # what lies at the middle stays there
            near = np.clip(x / np.maximum(was, 0.05), 0, 1)
            p[:, 0] -= np.sign(p[:, 0]) * np.where(leg, (was - aim(at)) * inner * near, 0)
            z[v] = p.astype("f4")
        return "_" + hashlib.md5(k.tobytes()).hexdigest()[:6]

    def _distance(self, fine):
        """Nearest-surface distance from the dense vertices, signed by the coarse mesh's winding number."""
        from scipy.spatial import cKDTree

        from sculpt import fan, solid

        ax = [self.lo[i] + STEP * np.arange(self.shape[i]) for i in range(3)]
        tris = [t for q in self.faces for t in fan(q)]
        f = solid(self.v, tris)
        out = np.empty(self.shape, "f4")
        g = [g32(a) for a in ax]
        for i in range(0, self.shape[0], 8):
            out[i : i + 8] = cp.asnumpy(f(g[0][i : i + 8, None, None], g[1][None, :, None], g[2][None, None, :]))
        near = np.abs(out) < 1.5
        p = np.stack([ax[k][i] for k, i in enumerate(np.nonzero(near))], 1)
        d, _ = cKDTree(fine).query(p, workers=-1)
        out[near] = np.sign(out[near]) * d
        return out

    def level(self, soft):
        if soft not in self.soft:
            self.soft[soft] = nd.gaussian_filter(self.sdf, soft / STEP, mode="nearest")
        return self.soft[soft]

    def field(self, grow=0.0, soft=0.4):
        """The body swollen by grow, with muscle detail below `soft` units blurred away."""
        a, lo = self.level(soft), g32(self.lo)

        def fn(x, y, z):
            x, y, z = cp.broadcast_arrays(x, y, z)
            q = cp.stack([(x - lo[0]) / STEP, (y - lo[1]) / STEP, (z - lo[2]) / STEP])
            return nd.map_coordinates(a, q, order=1, mode="nearest") - grow

        return Field(fn)

    def near(self, lo, hi, grow=0.0):
        """Exact distance to the skin inside a small box, for fingers and other fine parts."""
        from sculpt import fan, solid

        lo, hi = np.array(lo, float), np.array(hi, float)
        keep = [q for q in self.faces if ((self.v[q] > lo - 2.5) & (self.v[q] < hi + 2.5)).all(1).any()]
        f = solid(self.v, [t for q in keep for t in fan(q)])
        return Field(lambda *p: f(*p) - grow, lo, hi)

    def at(self, p, soft=0.4):
        q = (np.atleast_2d(p) - self.lo) / STEP
        return cp.asnumpy(nd.map_coordinates(self.level(soft), g32(q).T, order=1, mode="nearest"))

    def cast(self, start, direction, gap=0.0, soft=0.4, reach=16.0, clip=None):
        """Outermost point along a ray from inside the body where the surface plus gap is crossed."""
        d = np.array(direction, float) / np.linalg.norm(direction)
        t = np.arange(0, reach, 0.05)
        p = np.array(start, float) + t[:, None] * d
        s = self.at(p, soft)
        s = (np.maximum(s, clip(p)) if clip else s) - gap
        inside = np.nonzero(s < 0)[0]
        if len(inside) == 0:
            raise ValueError(f"ray from {start} never enters the body")
        i = inside[0]
        k = np.nonzero(s[i:] >= 0)[0]  # first exit
        i = i + k[0] if len(k) else len(t) - 1
        a, b = s[i - 1], s[i]
        return p[i - 1] + (p[i] - p[i - 1]) * (-a / (b - a) if b != a else 0)

    def drape(self, x, z, gap=0.5, back=False, soft=0.4):
        """The point in front of (or behind) the body at x, z, clear of the skin by gap."""
        d = 1 if back else -1
        t = np.arange(14, -10, -0.05)
        p = np.stack([np.full_like(t, x), d * t, np.full_like(t, z)], 1)
        s = self.at(p, soft) - gap
        i = np.nonzero(s < 0)[0]
        if len(i) == 0:
            raise ValueError(f"nothing at x {x}, z {z}")
        i = i[0]
        a, b = s[i - 1], s[i]
        return p[i - 1] + (p[i] - p[i - 1]) * (a / (a - b))


class Limb:
    """Coordinates round a line from a to b: t along it in units from a, angle in degrees from `ahead`.

    Angles grow from ahead (0) towards `out` (90): on the left arm and leg that is front, outside, back, inside.
    """

    def __init__(self, body, a, b, ahead=(0, -1, 0), out=(1, 0, 0), radius=3.0):
        self.body, self.a, self.b = body, np.array(a, float), np.array(b, float)
        d = self.b - self.a
        self.length = np.linalg.norm(d)
        self.w = d / self.length
        f = np.array(ahead, float)
        f -= (f @ self.w) * self.w
        self.f = f / np.linalg.norm(f)
        o = np.cross(self.w, self.f)
        self.o = o if o @ np.array(out, float) > 0 else -o
        self.radius = radius
        self.clip = None  # extra distance function that trims the body, such as |x| - 6.6 to leave off the arms

    def centred(self, t0=0.15, t1=0.85, n=9):
        """The same limb with its line moved to the middle of the flesh (bones run close to the skin)."""
        ts, mids = np.linspace(t0, t1, n) * self.length, []
        g = np.linspace(-6, 6, 49)
        for t in ts:
            p = self.axis(t) + (g[:, None, None] * self.f + g[None, :, None] * self.o).reshape(-1, 3)
            d = self.body.at(p).reshape(49, 49)
            from scipy.ndimage import label

            lab, _ = label(d < 0)
            k = lab[24, 24] or lab[np.unravel_index(np.argmin(d + (np.hypot(*np.meshgrid(g, g)) > 3) * 9), d.shape)]
            mids.append(p[(lab == k).ravel()].mean(0))
        c = np.polyfit(ts, np.array(mids), 1)
        return Limb(self.body, c[1], c[1] + c[0] * self.length, self.f, self.o, self.radius)

    def axis(self, t):
        return self.a + self.w * t

    def ray(self, angle):
        r = np.radians(angle)
        return self.f * np.cos(r) + self.o * np.sin(r)

    def on(self, t, angle, gap=0.5, soft=0.4):
        return self.body.cast(self.axis(t), self.ray(angle), gap, soft, clip=self.clip)

    def put(self, middle, points):
        """{name: (s, t, r)} -> positions r from the axis, s sideways of the angle `middle` as seen from there."""
        side = self.ray(middle + 90)
        out = {}
        for n, (s, t, r) in points.items():
            out[n] = self.axis(t) + side * s + self.ray(middle) * np.sqrt(max(r * r - s * s, 0.0))
        return out

    def over(self, middle, points, soft=0.4):
        """{name: (s, t, gap)} -> positions clear of the skin by gap, s sideways as seen from the angle `middle`."""
        side, d = self.ray(middle + 90), self.ray(middle)
        out = {}
        for n, (s, t, gap) in points.items():
            p = self.axis(t) + side * s
            q = p + d * np.arange(9, -2, -0.05)[:, None]
            f = self.body.at(q, soft)
            f = (np.maximum(f, self.clip(q)) if self.clip else f) - gap
            i = np.nonzero(f < 0)[0]
            if len(i) == 0:
                raise ValueError(f"{n}: nothing at s {s}, t {t}")
            i = i[0]
            out[n] = q[i - 1] + (q[i] - q[i - 1]) * (f[i - 1] / (f[i - 1] - f[i]))
        return out

    def clear(self, points, soft=0.4):
        """{name: (x, y, z, gap)} -> the same places, pushed out from (or in to) the limb's line to clear the skin by gap."""
        out = {}
        for n, (x, y, z, gap) in points.items():
            q = np.array((x, y, z), float) - self.a
            t = float(q @ self.w)
            out[n] = self.on(t, np.degrees(np.arctan2(q @ self.o, q @ self.f)), gap, soft)
        return out

    def frame(self, t, angle, gap=0.5, soft=0.4):
        return Frame(self.on(t, angle, gap, soft), self.ray(angle), -self.w)

    def cage(self, rows, angles, gaps, soft=0.4, close=False):
        """A sheet cage of rows (t) by columns (angle). gaps: number, per-row list, or rows by columns.

        A row may be a list with one t per column, for slanted edges.
        """
        g = np.array(gaps, float)
        g = np.broadcast_to(g[:, None] if g.ndim == 1 else g, (len(rows), len(angles)))
        verts, faces = {}, []
        n = len(angles)
        for i, row in enumerate(rows):
            t = np.broadcast_to(np.array(row, float), n)
            for j, a in enumerate(angles):
                verts[f"{i},{j}"] = self.on(t[j], a, g[i, j], soft)
        for i in range(len(rows) - 1):
            for j in range(n if close else n - 1):
                k = (j + 1) % n
                faces.append((f"{i},{j}", f"{i},{k}", f"{i + 1},{k}", f"{i + 1},{j}"))
        return verts, faces

    def chart(self, middle=0.0, span=180.0):
        """Unrolled surface: u = arc length at `radius` from angle `middle`, v = t."""
        a, w, f, o, r = self.a, self.w, self.ray(middle), None, self.radius
        o = np.cross(self.w, f)
        o = o if o @ self.ray(middle + 90) > 0 else -o

        def fn(x, y, z):
            x, y, z = x - a[0], y - a[1], z - a[2]
            p, q = (x * float(d[0]) + y * float(d[1]) + z * float(d[2]) for d in (f, o))
            return cp.arctan2(q, p) * r, x * float(w[0]) + y * float(w[1]) + z * float(w[2])

        return Chart(fn)

    def between(self, t0, t1):
        a, w = self.a, self.w

        def fn(x, y, z):
            t = (x - a[0]) * float(w[0]) + (y - a[1]) * float(w[1]) + (z - a[2]) * float(w[2])
            return cp.maximum(t0 - t, t - t1)

        return Field(fn)

    # fields and coordinates for cloth, on loose points

    def _polar(self, x, y, z):
        q = [x - float(self.a[0]), y - float(self.a[1]), z - float(self.a[2])]
        return [sum(c * float(k) for c, k in zip(q, d)) for d in (self.w, self.f, self.o)]

    def along(self):
        return Field(lambda *p: self._polar(*p)[0])

    def turn(self):
        """Arc length round the limb."""
        return Field(lambda *p: cp.arctan2(*self._polar(*p)[:0:-1]) * self.radius)

    def coil(self, slope=0.0):
        """(across, along, depth) for folds that run round the limb, wound by slope."""

        def fn(x, y, z):
            t, f, o = self._polar(x, y, z)
            a = cp.arctan2(o, f)
            r = self.radius
            # the seam of the angle is hidden by running the noise over a circle
            return t + slope * r * cp.sin(a), r * 1.3 * cp.sin(a), r * 1.3 * cp.cos(a)

        return fn

    def sector(self, a0, a1):
        """Between two angles, as a distance measured along the arc."""
        m, h = np.radians((a0 + a1) / 2), np.radians((a1 - a0) / 2)

        def fn(*p):
            t, f, o = self._polar(*p)
            d = cp.arctan2(o, f) - float(m)
            d = cp.abs(d - 2 * np.pi * cp.round(d / (2 * np.pi)))
            return (d - float(h)) * self.radius

        return Field(fn)

    def ray_line(self, a):
        """Distance from the line that runs down the limb at an angle."""

        def fn(*p):
            t, f, o = self._polar(*p)
            d = cp.arctan2(o, f) - float(np.radians(a))
            return (d - 2 * np.pi * cp.round(d / (2 * np.pi))) * self.radius

        return Field(fn)

    def sashline(self, t0, tilt=0.0):
        """Distance from a ring round the limb at t0 that drops by tilt per unit towards the outside."""

        def fn(*p):
            t, f, o = self._polar(*p)
            return t - t0 - tilt * self.radius * cp.sin(cp.arctan2(o, f))

        return Field(fn)

    ringline = sashline

    def sash(self, t0, width, tilt=0.0):
        g = self.sashline(t0, tilt)
        return Field(lambda *p: cp.abs(g(*p)) - width / 2)
