"""Hard-surface sculpting on dense signed-distance grids (GPU, cupy).

A Part is a box of voxels holding one or more Layers (one material each). Shapes are Fields: functions of
x, y, z that can be evaluated on a grid or on loose points, so paint regions stay exact at bake time.
Lengths are game units (27 mm). Negative is inside.
"""

import cupy as cp
import numpy as np
from cupyx.scipy import ndimage as nd

INF = 1e9


def g32(a):
    return cp.asarray(np.asarray(a, "f4"))


class Field:
    """A signed distance (or close to it) with bounds outside which it cannot be negative."""

    def __init__(self, fn, lo=(-INF,) * 3, hi=(INF,) * 3):
        self.fn, self.lo, self.hi = fn, np.array(lo, float), np.array(hi, float)

    def __call__(self, x, y, z):
        return self.fn(x, y, z)

    def __or__(self, o):
        return Field(lambda *p: cp.minimum(self(*p), o(*p)), np.minimum(self.lo, o.lo), np.maximum(self.hi, o.hi))

    def __and__(self, o):
        return Field(lambda *p: cp.maximum(self(*p), o(*p)), np.maximum(self.lo, o.lo), np.minimum(self.hi, o.hi))

    def __sub__(self, o):
        return Field(lambda *p: cp.maximum(self(*p), -o(*p)), self.lo, self.hi)

    def __invert__(self):
        return Field(lambda *p: -self(*p))

    def grow(self, r):
        return Field(lambda *p: self(*p) - r, self.lo - r, self.hi + r)

    def ring(self, r):
        """A band of half width r about the outline."""
        return Field(lambda *p: cp.abs(self(*p)) - r, self.lo - r, self.hi + r)

    def sym(self):
        """Mirrored to both sides; author it on the character's left (+x)."""
        m = max(abs(self.lo[0]), abs(self.hi[0]))
        out = Field(lambda x, y, z: self(cp.abs(x), y, z), (-m, *self.lo[1:]), (m, *self.hi[1:]))
        if hasattr(self, "cage"):
            out.cage = self.cage
        return out

    def flip(self):
        return Field(lambda x, y, z: self(-x, y, z), (-self.hi[0], *self.lo[1:]), (-self.lo[0], *self.hi[1:]))


def union(*f):
    out = f[0]
    for g in f[1:]:
        out = out | g
    return out


# ---- solids ------------------------------------------------------------------------------------------------

class Frame:
    """Local axes: w is the main axis (out of a surface, along a limb), u points roughly along `up`."""

    def __init__(self, at, w=(0, 0, 1), up=(0, 0, 1)):
        self.o = np.array(at, float)
        self.w = np.array(w, float) / np.linalg.norm(w)
        up = np.array(up, float)
        v = np.cross(self.w, up)
        if np.linalg.norm(v) < 1e-3:
            v = np.cross(self.w, (0, 1, 0))
        self.v = v / np.linalg.norm(v)  # sideways
        self.u = np.cross(self.v, self.w)  # up

    def local(self, x, y, z):
        o = self.o
        x, y, z = x - o[0], y - o[1], z - o[2]
        return tuple(x * float(a[0]) + y * float(a[1]) + z * float(a[2]) for a in (self.v, self.u, self.w))

    def point(self, v, u, w):
        return self.o + self.v * v + self.u * u + self.w * w

    def box(self, v, u, w):
        """Bounds of the local box +-v, +-u, w0..w1."""
        e = np.array([self.point(a, b, c) for a in (-v, v) for b in (-u, u) for c in w])
        return e.min(0), e.max(0)


def half(n, d=None, at=None):
    n = np.array(n, float)
    n /= np.linalg.norm(n)
    d = float(n @ np.array(at, float)) if d is None else d
    return Field(lambda x, y, z: x * float(n[0]) + y * float(n[1]) + z * float(n[2]) - d)


def ball(c, r):
    c, r = np.array(c, float), np.broadcast_to(np.array(r, float), 3)
    k = float(r.min())

    def fn(x, y, z):
        q = cp.sqrt(((x - c[0]) / r[0]) ** 2 + ((y - c[1]) / r[1]) ** 2 + ((z - c[2]) / r[2]) ** 2)
        return (q - 1) * k

    return Field(fn, c - r, c + r)


def capsule(a, b, ra, rb=None):
    a, b = np.array(a, float), np.array(b, float)
    rb = ra if rb is None else rb
    d = b - a
    l2 = float(d @ d)

    def fn(x, y, z):
        px, py, pz = x - a[0], y - a[1], z - a[2]
        t = cp.clip((px * d[0] + py * d[1] + pz * d[2]) / l2, 0, 1)
        return cp.sqrt((px - t * d[0]) ** 2 + (py - t * d[1]) ** 2 + (pz - t * d[2]) ** 2) - (ra + (rb - ra) * t)

    r = max(ra, rb)
    return Field(fn, np.minimum(a, b) - r, np.maximum(a, b) + r)


def tube(points, r):
    """A round hose through points (Catmull-Rom)."""
    p = curve(points, 8)
    return polyseg(p, r)


def curve(points, n=8):
    p = np.array(points, float)
    if len(p) < 3:
        return p
    q = np.vstack([2 * p[0] - p[1], p, 2 * p[-1] - p[-2]])
    out = []
    for i in range(1, len(q) - 2):
        for t in np.linspace(0, 1, n, endpoint=False):
            a, b, c, d = q[i - 1 : i + 3]
            out.append(0.5 * (2 * b + (c - a) * t + (2 * a - 5 * b + 4 * c - d) * t * t + (3 * b - a - 3 * c + d) * t**3))
    out.append(p[-1])
    return np.array(out)


_seg = cp.ElementwiseKernel(
    "T x, T y, T z, raw T p, int32 n",
    "T d",
    """
    T best = 1e18f;
    for (int i = 0; i < n - 1; i++) {
        T ax = p[3*i], ay = p[3*i+1], az = p[3*i+2];
        T bx = p[3*i+3] - ax, by = p[3*i+4] - ay, bz = p[3*i+5] - az;
        T qx = x - ax, qy = y - ay, qz = z - az;
        T t = (qx*bx + qy*by + qz*bz) / (bx*bx + by*by + bz*bz + 1e-12f);
        t = t < 0 ? 0 : (t > 1 ? 1 : t);
        T dx = qx - t*bx, dy = qy - t*by, dz = qz - t*bz;
        T q = dx*dx + dy*dy + dz*dz;
        if (q < best) best = q;
    }
    d = sqrtf(best);
    """,
    "polyseg",
)


def polyseg(p, r):
    p = np.array(p, float)
    a = g32(p.ravel())
    return Field(lambda x, y, z: _seg(x, y, z, a, len(p)) - r, p.min(0) - r, p.max(0) + r)


def box(frame, v, u, w, r=0.0):
    """Oriented box with half sizes v (sideways), u (up) and w (out), corners rounded by r."""

    def fn(*p):
        a, b, c = frame.local(*p)
        qa, qb, qc = cp.abs(a) - (v - r), cp.abs(b) - (u - r), cp.abs(c) - (w - r)
        out = cp.sqrt(cp.maximum(qa, 0) ** 2 + cp.maximum(qb, 0) ** 2 + cp.maximum(qc, 0) ** 2)
        return out + cp.minimum(cp.maximum(qa, cp.maximum(qb, qc)), 0) - r

    return Field(fn, *frame.box(v, u, (-w, w)))


def drum(frame, r, w0, w1, sides=0, turn=0.0, taper=0.0):
    """A cylinder (or a prism with that many sides) about the frame's w axis; taper narrows the outer end."""

    def fn(*p):
        a, b, c = frame.local(*p)
        if sides:
            t = cp.arctan2(b, a) - np.radians(turn)
            s = 2 * np.pi / sides
            q = cp.sqrt(a * a + b * b) * cp.cos((t + s / 2) % s - s / 2) - r * np.cos(s / 2)
        else:
            q = cp.sqrt(a * a + b * b) - r
        if taper:
            q = (q + taper * (c - w0) / (w1 - w0)) / np.hypot(1, taper / (w1 - w0))
        return cp.maximum(q, cp.maximum(w0 - c, c - w1))

    return Field(fn, *frame.box(r, r, (w0, w1)))


_tri = cp.ElementwiseKernel(
    "T x, T y, T z, raw T v, int32 n",
    "T d",
    """
    T best = 1e18f, wind = 0;
    for (int i = 0; i < n; i++) {
        const int o = 9 * i;
        T ax = v[o]-x, ay = v[o+1]-y, az = v[o+2]-z;
        T bx = v[o+3]-x, by = v[o+4]-y, bz = v[o+5]-z;
        T cx = v[o+6]-x, cy = v[o+7]-y, cz = v[o+8]-z;
        T la = sqrtf(ax*ax+ay*ay+az*az), lb = sqrtf(bx*bx+by*by+bz*bz), lc = sqrtf(cx*cx+cy*cy+cz*cz);
        T det = ax*(by*cz-bz*cy) - ay*(bx*cz-bz*cx) + az*(bx*cy-by*cx);
        T den = la*lb*lc + (ax*bx+ay*by+az*bz)*lc + (bx*cx+by*cy+bz*cz)*la + (cx*ax+cy*ay+cz*az)*lb;
        wind += atan2f(det, den);
        T e0x=bx-ax,e0y=by-ay,e0z=bz-az, e1x=cx-bx,e1y=cy-by,e1z=cz-bz, e2x=ax-cx,e2y=ay-cy,e2z=az-cz;
        T nx=e0y*(-e2z)-e0z*(-e2y), ny=e0z*(-e2x)-e0x*(-e2z), nz=e0x*(-e2y)-e0y*(-e2x);
        T s0=(ny*e0z-nz*e0y)*(-ax)+(nz*e0x-nx*e0z)*(-ay)+(nx*e0y-ny*e0x)*(-az);
        T s1=(ny*e1z-nz*e1y)*(-bx)+(nz*e1x-nx*e1z)*(-by)+(nx*e1y-ny*e1x)*(-bz);
        T s2=(ny*e2z-nz*e2y)*(-cx)+(nz*e2x-nx*e2z)*(-cy)+(nx*e2y-ny*e2x)*(-cz);
        T q;
        T nn = nx*nx+ny*ny+nz*nz;
        if (nn > 1e-12f && s0 >= 0 && s1 >= 0 && s2 >= 0) {
            T k = nx*ax+ny*ay+nz*az;
            q = k*k/nn;
        } else {
            q = 1e18f;
            for (int e = 0; e < 3; e++) {
                T px=e==0?ax:e==1?bx:cx, py=e==0?ay:e==1?by:cy, pz=e==0?az:e==1?bz:cz;
                T ex=e==0?e0x:e==1?e1x:e2x, ey=e==0?e0y:e==1?e1y:e2y, ez=e==0?e0z:e==1?e1z:e2z;
                T t = -(px*ex+py*ey+pz*ez)/(ex*ex+ey*ey+ez*ez+1e-20f);
                t = t<0?0:(t>1?1:t);
                T dx=px+t*ex, dy=py+t*ey, dz=pz+t*ez;
                T r = dx*dx+dy*dy+dz*dz;
                if (r<q) q=r;
            }
        }
        if (q<best) best=q;
    }
    d = sqrtf(best) * (fabsf(wind) > 3.14159265f ? -1 : 1);
    """,
    "trisdf",
)


def solid(v, tris):
    """Exact distance to a closed triangle mesh."""
    v = np.asarray(v, float)
    t = v[np.asarray(tris)]
    a = g32(t.reshape(-1))
    n = len(t)
    return Field(lambda x, y, z: _tri(x, y, z, a, n), v.min(0), v.max(0))


_near = cp.ElementwiseKernel(
    "T x, T y, T z, raw T v, raw int32 from, raw T ball, int32 m",
    "T d",
    """
    T best = 1e18f, wind = 0;
    int first = 0; T low = 1e18f;
    for (int c = 0; c < m; c++) {
        T gx = ball[8*c]-x, gy = ball[8*c+1]-y, gz = ball[8*c+2]-z;
        T g = sqrtf(gx*gx+gy*gy+gz*gz);
        if (g < low) { low = g; first = c; }
    }
    for (int k = -1; k < m; k++) {
        int c = k < 0 ? first : k;
        if (k == first) continue;
        T gx = ball[8*c]-x, gy = ball[8*c+1]-y, gz = ball[8*c+2]-z, r = ball[8*c+3];
        T g = sqrtf(gx*gx+gy*gy+gz*gz);
        int close = g - r < 0 || (g-r)*(g-r) < best;
        int solid = g < 2.5f * r;
        if (!solid) wind += (gx*ball[8*c+4]+gy*ball[8*c+5]+gz*ball[8*c+6]) / (2*g*g*g);
        if (!close && !solid) continue;
        for (int i = from[c]; i < from[c+1]; i++) {
            const int o = 9 * i;
            T ax = v[o]-x, ay = v[o+1]-y, az = v[o+2]-z;
            T bx = v[o+3]-x, by = v[o+4]-y, bz = v[o+5]-z;
            T cx = v[o+6]-x, cy = v[o+7]-y, cz = v[o+8]-z;
            if (solid) {
                T la = sqrtf(ax*ax+ay*ay+az*az), lb = sqrtf(bx*bx+by*by+bz*bz), lc = sqrtf(cx*cx+cy*cy+cz*cz);
                T det = ax*(by*cz-bz*cy) - ay*(bx*cz-bz*cx) + az*(bx*cy-by*cx);
                T den = la*lb*lc + (ax*bx+ay*by+az*bz)*lc + (bx*cx+by*cy+bz*cz)*la + (cx*ax+cy*ay+cz*az)*lb;
                wind += atan2f(det, den);
            }
            if (!close) continue;
            // closest point on the triangle (Ericson)
            T abx=bx-ax, aby=by-ay, abz=bz-az, acx=cx-ax, acy=cy-ay, acz=cz-az;
            T d1=-(abx*ax+aby*ay+abz*az), d2=-(acx*ax+acy*ay+acz*az);
            T d3=-(abx*bx+aby*by+abz*bz), d4=-(acx*bx+acy*by+acz*bz);
            T d5=-(abx*cx+aby*cy+abz*cz), d6=-(acx*cx+acy*cy+acz*cz);
            T va=d3*d6-d5*d4, vb=d5*d2-d1*d6, vc=d1*d4-d3*d2, s, t;
            if (d1<=0 && d2<=0) { s=0; t=0; }
            else if (d3>=0 && d4<=d3) { s=1; t=0; }
            else if (vc<=0 && d1>=0 && d3<=0) { s=d1/(d1-d3); t=0; }
            else if (d6>=0 && d5<=d6) { s=0; t=1; }
            else if (vb<=0 && d2>=0 && d6<=0) { s=0; t=d2/(d2-d6); }
            else if (va<=0 && (d4-d3)>=0 && (d5-d6)>=0) { t=(d4-d3)/((d4-d3)+(d5-d6)); s=1-t; }
            else { T q=1/(va+vb+vc); s=vb*q; t=vc*q; }
            T px=ax+s*abx+t*acx, py=ay+s*aby+t*acy, pz=az+s*abz+t*acz;
            T q=px*px+py*py+pz*pz;
            if (q<best) best=q;
        }
    }
    d = sqrtf(best) * (fabsf(wind) > 3.14159265f ? -1 : 1);
    """,
    "nearsdf",
)


def patches(groups):
    """Exact distance to a closed mesh given as patches (n, 3, 3) of triangles, skipping far patches."""
    ball = []
    for t in groups:
        c = (t.reshape(-1, 3).min(0) + t.reshape(-1, 3).max(0)) / 2
        a = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0]).sum(0) / 2
        ball.append((*c, np.linalg.norm(t.reshape(-1, 3) - c, axis=1).max(), *a, 0))
    v = np.concatenate(groups)
    start = cp.asarray(np.cumsum([0] + [len(t) for t in groups]), "i4")
    a, b, m = g32(v.reshape(-1)), g32(np.array(ball).reshape(-1)), len(groups)
    p = v.reshape(-1, 3)
    return Field(lambda x, y, z: _near(x, y, z, a, start, b, m), p.min(0), p.max(0))


def meanvalue(ring, p):
    """Mean value coordinates of points p in a flat polygon: smooth inside, linear along its edges."""
    d = ring[None] - p[:, None]
    r = np.linalg.norm(d, axis=2)
    e = np.roll(d, -1, 1)
    q = np.roll(r, -1, 1)
    cross, dot = d[..., 0] * e[..., 1] - d[..., 1] * e[..., 0], (d * e).sum(2)
    tan = np.where(np.abs(cross) > 1e-9, (r * q - dot) / np.where(np.abs(cross) > 1e-9, cross, 1), 0)
    w = (np.roll(tan, 1, 1) + tan) / np.maximum(r, 1e-9)
    w /= w.sum(1, keepdims=True)
    n = len(ring)
    span = np.linalg.norm(np.roll(ring, -1, 0) - ring, axis=1)
    for i in range(n):  # on an edge
        j = (i + 1) % n
        on = np.abs(r[:, i] + r[:, j] - span[i]) < 1e-6 * max(span[i], 1)
        w[on] = 0
        w[on, i], w[on, j] = r[on, j] / span[i], r[on, i] / span[i]
    return w


def smooth(corners, steps=16):
    """Weights (points x corners) and triangles that fill a polygon without creases between its edges."""
    p = np.asarray(corners, float)
    n = len(p)
    f = Frame(p.mean(0), facenormal(p))
    flat = (p - f.o) @ np.stack([f.v, f.u], 1)
    lift = np.abs((p - f.o) @ f.w).max()
    if n == 3 or lift < 0.012:
        return np.eye(n), fan(range(n))
    bary = [(i / steps, j / steps) for i in range(steps + 1) for j in range(steps + 1 - i)]
    at = {(i, j): k for k, (i, j) in enumerate((i, j) for i in range(steps + 1) for j in range(steps + 1 - i))}
    pts, tris = [], []
    for a, b, c in fan(range(n)):
        o = len(pts)
        pts += [flat[a] * (1 - s - t) + flat[b] * s + flat[c] * t for s, t in bary]
        for i in range(steps):
            for j in range(steps - i):
                tris.append((o + at[i, j], o + at[i + 1, j], o + at[i, j + 1]))
                if i + j < steps - 1:
                    tris.append((o + at[i + 1, j], o + at[i + 1, j + 1], o + at[i, j + 1]))
    return meanvalue(flat, np.array(pts)), tris


def fan(face):
    face = list(face)
    return [(face[0], face[i], face[i + 1]) for i in range(1, len(face) - 1)]


class Cage:
    """What sheet() was made of: named corner positions, faces and outline, to hang details on."""

    def __init__(self, at, v, faces, loops, n, thick):
        self.at, self.v, self.faces, self.loops, self.n, self.thick = at, v, faces, loops, n, thick
        self.rims = [v[k] for k in loops]

    def p(self, *names):
        return [np.array(self.at[n]) if isinstance(n, str) else np.array(n, float) for n in names]

    def line(self, names, r=0.05):
        return polyseg(self.p(*(names.split() if isinstance(names, str) else names)), r)

    def rim(self, r):
        """Everything within r of the plate's outline."""
        return union(*(polyseg(np.vstack([loop, loop[:1]]), r) for loop in self.rims))

    def mix(self, *weighted):
        """Weighted corner: mix('a', .3, 'b', .7)."""
        w = np.array(weighted[1::2], float)
        return (np.array(self.p(*weighted[::2])) * w[:, None]).sum(0) / w.sum()

    def panel(self, names, margin=0.3, reach=1.0):
        """The flat area of one face (or any ring of corners), shrunk by margin."""
        p = np.array(self.p(*(names.split() if isinstance(names, str) else names)))
        c, n = p.mean(0), facenormal(p)
        f = Frame(c, n)
        q = (p - c) @ np.stack([f.v, f.u], 1)
        return plane(f, reach).poly(q).grow(-margin), f


def sheet(verts, faces, thick, mirror=True, grow=0.0, inside=None):
    """A plate of given thickness whose outer surface is the polygon cage `verts`, `faces`.

    verts: dict name -> (x, y, z); faces: strings of names or tuples, any winding (they are turned to face
    away from the inside). mirror: reflect the cage about x = 0, welding vertices that lie on the plane.
    thick may be a dict name -> thickness for plates that thin out towards an edge. grow moves the outline out
    along the surface, to make up for what beveling takes off. inside: a point behind the plate, for shallow ones
    whose own bulge does not tell which side is out.
    """
    names = list(verts)
    v = [np.array(verts[n], float) for n in names]
    t = [thick.get(n, thick.get("*", 0.4)) if isinstance(thick, dict) else thick for n in names]
    idx = {n: i for i, n in enumerate(names)}
    f = [[idx[n] for n in (s.split() if isinstance(s, str) else s)] for s in faces]
    if mirror:
        m = {}
        for i in range(len(names)):
            if abs(v[i][0]) < 1e-6:
                m[i] = i
            else:
                m[i] = len(v)
                v.append(v[i] * (-1, 1, 1))
                t.append(t[i])
        f += [g for g in ([m[i] for i in reversed(h)] for h in f) if sorted(g) not in [sorted(h) for h in f]]
    v, t = np.array(v), np.array(t)
    f = orient(v, f, inside)
    n = np.zeros_like(v)
    fn = [facenormal(v[g]) for g in f]
    # the offset that keeps every face at its distance (least squares per vertex, limited)
    for i in range(len(v)):
        rows = np.array([fn[k] for k, g in enumerate(f) if i in g])
        if len(rows) == 0:
            continue
        a, *_ = np.linalg.lstsq(np.vstack([rows, 0.08 * np.eye(3)]), np.concatenate([np.ones(len(rows)), 0.08 * rows.mean(0)]), rcond=None)
        n[i] = a * min(1, 1.9 / np.linalg.norm(a))
    if grow:
        v = inset(v, n, outline(f), -grow)
    out, loops = shell(v, v - n * t[:, None], f)
    out.cage = Cage({n_: v[idx[n_]] for n_ in names}, v, f, loops, n, t)
    return out


def outline(f):
    """Corner loops round the open edges of a cage, in the winding of its faces."""
    edges = {(a, b) for g in f for a, b in zip(g, [*g[1:], g[0]])}
    after = {a: b for a, b in edges if (b, a) not in edges}
    loops = []
    while after:
        a, b = after.popitem()
        loop = [a]
        while b != a and b in after:
            loop.append(b)
            b = after.pop(b)
        loops.append(loop)
    return loops


def shell(v, inner, f):
    """The closed solid between two copies of a polygon cage, and the corner loops round its open edges."""
    groups = []
    for g in f:
        w, q = smooth(v[g])
        q = np.array(q)
        groups += [(w @ v[g])[q], (w @ inner[g])[q[:, ::-1]]]
    loops = outline(f)
    for loop in loops:
        for a, b in zip(loop, [*loop[1:], loop[0]]):
            groups.append(np.array([(v[b], v[a], inner[a]), (v[b], inner[a], inner[b])]))
    return patches(groups), loops


def inset(v, n, loops, amount):
    """Move the outline of a cage inwards along its surface (outwards when negative)."""
    out = v.copy()
    unit = n / np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-9)
    for loop in loops:
        p = v[loop]
        for i, k in enumerate(loop):
            e = [np.cross(unit[k], b - a) for a, b in ((p[i - 1], p[i]), (p[i], p[(i + 1) % len(p)]))]
            e = [q / max(np.linalg.norm(q), 1e-9) for q in e]  # inwards, off each of the two edges
            m = e[0] + e[1]
            m /= max(np.linalg.norm(m), 1e-9)
            out[k] = p[i] + m * amount / max(m @ e[0], 0.5)
    return out


def liner(cage, body, margin=0.2, deep=0.15, reach=3.0, start=0.55, soft=0.4):
    """Padding that fills the gap between a plate and the body, set back from the plate's outline by margin."""
    n = cage.n
    v = inset(cage.v, n, cage.loops, margin)
    unit = n / np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-9)
    outer = v - n * (cage.thick * start)[:, None]
    s = np.arange(0, reach, 0.05)
    d = body.at((outer[:, None] - unit[:, None] * s[None, :, None]).reshape(-1, 3), soft).reshape(len(v), -1)
    hit = d < -deep
    far = np.where(hit.any(1), s[hit.argmax(1)], 0.35)
    return shell(outer, outer - unit * np.maximum(far, 0.2)[:, None], cage.faces)[0]


def facenormal(p):
    n = np.zeros(3)
    for a, b in zip(p, np.roll(p, -1, 0)):
        n += np.cross(a, b)
    return n / max(np.linalg.norm(n), 1e-12)


def orient(v, faces, inside=None):
    """Make winding consistent across shared edges, then outward from `inside` (default: a point behind)."""
    faces = [list(f) for f in faces]
    edges = {}
    for k, f in enumerate(faces):
        for a, b in zip(f, [*f[1:], f[0]]):
            edges.setdefault((min(a, b), max(a, b)), []).append(k)
    seen = set()
    for s in range(len(faces)):
        if s in seen:
            continue
        seen.add(s)
        stack, island = [s], [s]
        while stack:
            k = stack.pop()
            f = faces[k]
            for a, b in zip(f, [*f[1:], f[0]]):
                for o in edges[(min(a, b), max(a, b))]:
                    if o in seen:
                        continue
                    g = faces[o]
                    if any((p, q) == (a, b) for p, q in zip(g, [*g[1:], g[0]])):
                        g.reverse()
                    seen.add(o)
                    stack.append(o)
                    island.append(o)
        c = np.mean([v[i] for k in island for i in faces[k]], 0) if inside is None else np.array(inside, float)
        ref = c if inside is not None else c - 0  # centroid of a bulging plate lies behind its surface
        s = sum(facenormal(v[faces[k]]) @ (v[faces[k]].mean(0) - ref) for k in island)
        if s < 0:
            for k in island:
                faces[k].reverse()
    return faces


def hull(points):
    from scipy.spatial import ConvexHull

    p = np.array(points, float)
    h = ConvexHull(p)
    c = p[h.vertices].mean(0)
    tris = []
    for s, eq in zip(h.simplices, h.equations):
        a, b, d = p[s]
        tris.append(s if np.cross(b - a, d - a) @ eq[:3] > 0 else s[::-1])
    return solid(p, tris)


def facets(rings, smooth=(), lid=True, up=None):
    """A mesh of stacked rings with the same number of points, from the foot to the top: (vertices, triangles).

    The faces of a band share no points with each other or with the next band, so every edge stays hard; the bands named
    in `smooth` are round. The last band is the bevel: it shares its points with the top. `lid=False` leaves the top open.
    `up` is a direction the top looks in."""
    r = np.array(rings, float)
    n, v, f = r.shape[1], [], []
    for k in range(len(r) - 1):
        o, last = sum(map(len, v)), lid and k == len(r) - 2
        if k in smooth:
            v.append(r[k])
            low = lambda i: o + i % n
            if last:
                continue_ = lambda i: -1 - i % n
            else:
                v.append(r[k + 1])
                continue_ = lambda i: o + n + i % n
            for i in range(n):
                f += [(low(i), low(i + 1), continue_(i + 1)), (low(i), continue_(i + 1), continue_(i))]
        else:
            v.append(np.array([r[k][(i + g) % n] for i in range(n) for g in (0, 1)]))
            if not last:
                v.append(np.array([r[k + 1][(i + g) % n] for i in range(n) for g in (0, 1)]))
            for i in range(n):
                a, b = o + 2 * i, o + 2 * i + 1
                c, d = (-1 - (i + 1) % n, -1 - i) if last else (b + 2 * n, a + 2 * n)
                f += [(a, b, c), (a, c, d)]
    if lid:  # points counted from -1 are the top's
        o = sum(map(len, v))
        f = [tuple(o - 1 - i if i < 0 else i for i in t) for t in f]
        v.append(r[-1])
        f += [(o, o + i, o + i + 1) for i in range(1, n - 1)]
    v, f = np.concatenate(v), np.array(f)
    a, b, c = r[-1][0] - r[-1].mean(0), r[-1][1] - r[-1].mean(0), up if up is not None else r[-1].mean(0) - r[0].mean(0)
    return (v, f) if np.cross(a, b) @ np.asarray(c, float) > 0 else (v, f[:, ::-1])


def stacked(rings):
    """The solid inside the rings of `facets`."""
    r = np.array(rings, float)
    m, n = r.shape[:2]
    p = lambda k, i: k * n + i % n
    f = [t for k in range(m - 1) for i in range(n) for t in ((p(k, i), p(k, i + 1), p(k + 1, i + 1)), (p(k, i), p(k + 1, i + 1), p(k + 1, i)))]
    f += [(p(m - 1, 0), p(m - 1, i), p(m - 1, i + 1)) for i in range(1, n - 1)] + [(p(0, 0), p(0, i + 1), p(0, i)) for i in range(1, n - 1)]
    a, b, c = r[-1][0] - r[-1].mean(0), r[-1][1] - r[-1].mean(0), r[-1].mean(0) - r[0].mean(0)
    f = np.array(f)
    return solid(r.reshape(-1, 3), f if np.cross(a, b) @ c > 0 else f[:, ::-1])


# ---- flat shapes seen through a chart ----------------------------------------------------------------------

_poly = cp.ElementwiseKernel(
    "T x, T y, raw T p, int32 n, int32 closed",
    "T d",
    """
    T best = 1e18f; int in = 0;
    for (int i = 0; i < n - 1 + closed; i++) {
        int j = (i + 1) % n;
        T ax = p[2*i], ay = p[2*i+1], bx = p[2*j], by = p[2*j+1];
        T ex = bx-ax, ey = by-ay, qx = x-ax, qy = y-ay;
        T t = (qx*ex+qy*ey)/(ex*ex+ey*ey+1e-12f);
        t = t<0?0:(t>1?1:t);
        T dx = qx-t*ex, dy = qy-t*ey, q = dx*dx+dy*dy;
        if (q<best) best=q;
        if (closed && ((ay>y)!=(by>y)) && (x < (bx-ax)*(y-ay)/(by-ay)+ax)) in ^= 1;
    }
    d = sqrtf(best) * (in ? -1 : 1);
    """,
    "polysdf",
)


class Chart:
    """Maps space to two coordinates; draw flat shapes with poly, line, disc and rect."""

    def __init__(self, fn, bounds=None, where=None):
        self.fn, self.bounds, self.where = fn, bounds, where

    def _field(self, shape, lo, hi):
        b = self.bounds(lo, hi) if self.bounds else ((-INF,) * 3, (INF,) * 3)
        w = self.where

        def fn(x, y, z):
            d = shape(*self.fn(x, y, z))
            return cp.maximum(d, w(x, y, z)) if w else d

        return Field(fn, *b)

    def poly(self, pts, r=0.0):
        p = np.array(pts, float)
        a, n = g32(p.ravel()), len(p)
        return self._field(lambda u, v: _poly(u.astype("f4"), v.astype("f4"), a, n, 1) - r, p.min(0) - r, p.max(0) + r)

    def line(self, pts, r):
        p = np.array(pts, float)
        a, n = g32(p.ravel()), len(p)
        return self._field(lambda u, v: _poly(u.astype("f4"), v.astype("f4"), a, n, 0) - r, p.min(0) - r, p.max(0) + r)

    def disc(self, c, r):
        return self._field(lambda u, v: cp.sqrt((u - c[0]) ** 2 + (v - c[1]) ** 2) - r, np.array(c) - r, np.array(c) + r)

    def rect(self, c, w, h, r=0.0, turn=0.0):
        """Rounded rectangle with half sizes w, h turned by degrees."""
        co, si = np.cos(np.radians(turn)), np.sin(np.radians(turn))

        def fn(u, v):
            a, b = u - c[0], v - c[1]
            a, b = a * co + b * si, b * co - a * si
            qa, qb = cp.abs(a) - (w - r), cp.abs(b) - (h - r)
            return cp.sqrt(cp.maximum(qa, 0) ** 2 + cp.maximum(qb, 0) ** 2) + cp.minimum(cp.maximum(qa, qb), 0) - r

        m = np.hypot(w, h)
        return self._field(fn, np.array(c) - m, np.array(c) + m)

    def text(self, words, c, size, turn=0.0, flip=False, font="NimbusSansNarrow-Bold"):
        """Stencilled words centred on c, capitals `size` high. flip for charts whose first axis runs to the viewer's right."""
        from PIL import Image, ImageDraw, ImageFont
        from scipy.ndimage import distance_transform_edt

        px, edge = 64, 24
        f = ImageFont.truetype(font + ".otf", px)
        x0, y0, x1, y1 = f.getbbox(words)
        im = Image.new("L", (x1 - x0 + 2 * edge, y1 - y0 + 2 * edge))
        ImageDraw.Draw(im).text((edge - x0, edge - y0), words, fill=255, font=f)
        a = np.asarray(im) / 255.0
        k = size / (0.72 * px)  # units per pixel
        d = g32(np.where(a > 0.5, -distance_transform_edt(a > 0.5) + 0.5, distance_transform_edt(a <= 0.5) - 0.5) * k)
        co, si = np.cos(np.radians(turn)), np.sin(np.radians(turn))
        s = 1 if flip else -1

        def fn(u, v):
            x, y = (u - c[0]) * s, v - c[1]
            x, y = x * co + y * si, y * co - x * si
            q = cp.stack([(a.shape[0] - 1) / 2 - y / k, x / k + (a.shape[1] - 1) / 2])
            return nd.map_coordinates(d, q, order=1, mode="nearest")

        m = np.hypot(*a.shape) / 2 * k
        return self._field(fn, np.array(c) - m, np.array(c) + m)


def _flat(axes, where):
    i, j = axes

    def bounds(lo, hi):
        a, b = [-INF] * 3, [INF] * 3
        a[i], a[j], b[i], b[j] = lo[0], lo[1], hi[0], hi[1]
        return a, b

    def fn(*p):
        return cp.broadcast_arrays(p[i], p[j]) if p[i].ndim == 1 else (p[i] + 0 * p[j], p[j] + 0 * p[i])

    return Chart(fn, bounds, where)


def front(back=None):
    """(x, z), limited to what lies in front of y = back."""
    return _flat((0, 2), None if back is None else (lambda x, y, z: y - back))


def rear(ahead=None):
    return _flat((0, 2), None if ahead is None else (lambda x, y, z: ahead - y))


def flank(inner=None):
    """(y, z), limited to x > inner."""
    return _flat((1, 2), None if inner is None else (lambda x, y, z: inner - x))


def top(below=None):
    return _flat((0, 1), None if below is None else (lambda x, y, z: below - z))


def plane(frame, reach=None):
    """The (sideways, up) coordinates of a frame, optionally within reach along its axis."""
    w = None if reach is None else (lambda *p: cp.abs(frame.local(*p)[2]) - reach)

    def bounds(lo, hi):
        if reach is None:
            return (-INF,) * 3, (INF,) * 3
        e = np.array([frame.point(a, b, c) for a in (lo[0], hi[0]) for b in (lo[1], hi[1]) for c in (-reach, reach)])
        return e.min(0), e.max(0)

    return Chart(lambda *p: frame.local(*p)[:2], bounds, w)


# ---- voxels ------------------------------------------------------------------------------------------------

class Layer:
    """One material's solid, kept only in the box around it. `base` lacks the fine details and becomes the
    low-polygon mesh."""

    ROOM = 0.7  # kept around the solid

    def __init__(self, part, field, mat, bevel=0.07):
        self.part, self.mat, self.paints, self.marks = part, mat, [], []
        self.minor = False  # only in the normal map, such as bolts
        self.shell = None  # its own low-polygon mesh (vertices, triangles), for shapes too small to be reduced well
        self.stain = None  # points -> multipliers of the colour, for hair on the helmet's tile
        s = part.window(field, 0.4)
        a = cp.clip(field(*part.grid(s)), -2, 2)
        a = cp.broadcast_to(a, tuple(i.stop - i.start for i in s))
        near = a < self.ROOM
        self.box = []
        for k in range(3):
            i = cp.nonzero(near.any(tuple(j for j in range(3) if j != k)))[0]
            m, n = (int(i[0]), int(i[-1]) + 1) if len(i) else (0, 1)
            self.box.append(slice(s[k].start + m, s[k].start + n))
        self.full = a[tuple(slice(i.start - j.start, i.stop - j.start) for i, j in zip(self.box, s))].astype("f4")
        self.base = None
        if bevel:
            self.bevel(bevel)

    def _both(self):
        return [a for a in (self.full, self.base) if a is not None]

    def _near(self, field):
        """Where a field matters: slices of this layer's own arrays, and the field there."""
        s = self.part.window(field, 0.4)
        s = [slice(max(i.start, j.start), min(i.stop, j.stop)) for i, j in zip(s, self.box)]
        if any(i.stop <= i.start for i in s):
            return None, None
        return tuple(slice(i.start - j.start, i.stop - j.start) for i, j in zip(s, self.box)), field(*self.part.grid(s))

    def _widen(self, s):
        box = [slice(min(i.start, j.start), max(i.stop, j.stop)) for i, j in zip(s, self.box)]
        if box == self.box:
            return
        inner = tuple(slice(j.start - i.start, j.stop - i.start) for i, j in zip(box, self.box))

        def grown(a):
            b = cp.full(tuple(i.stop - i.start for i in box), 2.0, "f4")
            b[inner] = a
            return b

        self.full = grown(self.full)
        if self.base is not None:
            self.base = grown(self.base)
        self.box = box

    def bevel(self, sigma):
        """Round all edges made so far."""
        for a in self._both():
            a[...] = nd.gaussian_filter(a, sigma / self.part.h, mode="nearest", truncate=3)
        return self

    def add(self, field, bevel=0.0):
        self._widen(self.part.window(field, 0.4))
        s, f = self._near(field)
        for a in self._both():
            a[s] = cp.minimum(a[s], f)
        return self

    def cut(self, field, detail=False):
        """Remove a shape; a detail stays out of the low-polygon mesh."""
        self.split() if detail else None
        s, f = self._near(field)
        if s is not None:
            for a in [self.full] if detail else self._both():
                a[s] = cp.maximum(a[s], -f)
        return self

    def keep(self, field):
        f = field(*self.part.grid(self.box))
        for a in self._both():
            cp.maximum(a, f, out=a)
        return self

    def split(self):
        if self.base is None:
            self.base = self.full.copy()

    MARK = 0.25  # details up to this deep are drawn at every texel instead of carved into the voxels

    def press(self, field, depth, wall=0.06, detail=True, paint=None, carve=False):
        """Sink (or raise, with negative depth) the surface inside a region by depth, with steep walls.

        A detail is only in the maps: a shallow one is worked out for each texel, as sharp as the picture is, unless
        carve asks for real voxels because something else has to fit into it."""
        if detail and not carve and abs(depth) <= self.MARK:
            self.marks.append((field, depth, wall))
            return self if paint is None else self.paint(field, paint)
        self.split() if detail else None
        s, f = self._near(field)
        if s is not None:
            k = cp.clip(0.5 - f / wall, 0, 1) * depth
            for a in [self.full] if detail else self._both():
                a[s] += k
        if paint is not None:
            self.paint(field, paint)
        return self

    def chamfer(self, cage, w=0.3, depth=0.14):
        """Slope the last w units towards the plate's outline down by depth."""
        return self.press(cage.rim(w / 2), depth, wall=w, detail=False)

    def seam(self, line, depth=0.1, wall=0.06):
        """A panel line."""
        return self.press(line, depth, wall)

    def paint(self, field, mat, soft=0.0):
        """Another material on the surface inside a region."""
        self.paints.append((field, mat))
        return self

    def smooth(self, sigma=0.045):
        """Soften the fine details so that they catch light."""
        self.split()
        self.full = nd.gaussian_filter(self.full, sigma / self.part.h, mode="nearest", truncate=3)
        return self

    # surface queries, for placing details

    def sample(self, p, order=1):
        q = (g32(np.atleast_2d(p)) - g32(self.part.lo)) / self.part.h - g32([i.start for i in self.box])
        return cp.asnumpy(nd.map_coordinates(self.base if self.base is not None else self.full, q.T, order=order, mode="nearest"))

    def normal(self, p, e=0.12):
        p = np.asarray(p, float)
        d = np.array([self.sample(p + e * a) - self.sample(p - e * a) for a in np.eye(3)])[:, 0]
        return d / max(np.linalg.norm(d), 1e-9)

    def on(self, p, along=None, up=(0, 0, 1)):
        """Frame on this layer's surface nearest p, or first hit when marching from p along a direction."""
        p = np.array(p, float)
        if along is not None:
            along = np.array(along, float) / np.linalg.norm(along)
            t = np.arange(0, 40, self.part.h / 2)
            s = self.sample(p + t[:, None] * along)
            hit = np.nonzero(s < 0)[0]
            if len(hit) == 0:
                raise ValueError(f"nothing of this layer lies along {along} from {p}")
            p = p + t[hit[0]] * along
        for _ in range(12):
            p = p - self.normal(p) * self.sample(p)[0]
        return Frame(p, self.normal(p, 0.25), up)


class Part:
    """One rigid (or single-weighted) piece: a voxel box with material layers."""

    def __init__(self, name, lo, hi, h=0.05, weights=None, density=1.0):
        self.name, self.h, self.weights, self.density = name, h, weights or {}, density
        self.lo = np.array(lo, float)
        self.shape = tuple(int(np.ceil((b - a) / h)) + 1 for a, b in zip(lo, hi))
        self.hi = self.lo + (np.array(self.shape) - 1) * h
        self.layers = []

    def window(self, field, pad):
        a = np.clip(np.floor((field.lo - pad - self.lo) / self.h), 0, np.array(self.shape) - 1).astype(int)
        b = np.clip(np.ceil((field.hi + pad - self.lo) / self.h) + 1, 1, self.shape).astype(int)
        return tuple(slice(i, max(i + 1, j)) for i, j in zip(a, b))

    def grid(self, s=None):
        s = s or tuple(slice(0, n) for n in self.shape)
        out = []
        for k in range(3):
            q = cp.arange(s[k].start, s[k].stop, dtype="f4") * self.h + float(self.lo[k])
            out.append(q.reshape([-1 if i == k else 1 for i in range(3)]))
        return out

    def layer(self, field, mat, bevel=0.07):
        l = Layer(self, field, mat, bevel)
        self.layers.append(l)
        return l

    def bolt(self, layer, p, r=0.32, mat="metal", along=None, sink=0.1, head=0.12, socket=6):
        """A socket-head bolt sunk in a countersink on a layer's surface."""
        f = p if isinstance(p, Frame) else layer.on(p, along)
        layer.press(plane(f, 1.0).disc((0, 0), r * 1.35), sink, carve=True)
        l = self.layer(drum(f, r, -0.5, head - sink + 0.02, taper=0.05), mat, 0.03)
        l.minor = True
        l.cut(drum(f, r * 0.55, head - sink - 0.13, 1, sides=socket), detail=True)
        return l

    # surfaces

    def merged(self, base=False):
        out = cp.full(self.shape, 2.0, "f4")
        for l in self.layers:
            if base and (l.minor or l.shell):
                continue
            s = tuple(l.box)
            out[s] = cp.minimum(out[s], l.base if base and l.base is not None else l.full)
        return out

    def surface(self, base=False, step=2, soften=0.0):
        """Marching cubes on a coarser copy: vertices, triangles, normals from the fine grid, layer index."""
        from skimage.measure import marching_cubes

        full = self.merged(base)
        a = nd.gaussian_filter(full, step * 0.42, mode="nearest") if step > 1 else full
        a = a[::step, ::step, ::step]
        a = cp.pad(a, 1, constant_values=1)
        v, f, _, _ = marching_cubes(cp.asnumpy(a), 0, method="lewiner")
        v = (v - 1) * step * self.h + self.lo
        f = f[:, ::-1] if self._inward(full, v, f) else f
        return v, f, self.normals(full, v), self.owner(v)

    def lost(self, deep=0.3, share=0.08):
        """Layers whose fine details ate the solid away: [(number, material, share of the surface lost)].

        The low-polygon mesh still shows such a layer, and its texels then land on whatever lies behind it.
        """
        bad = []
        for i, l in enumerate(self.layers):
            if l.base is None or l.minor or l.shell:
                continue
            skin = cp.abs(l.base) < self.h * 0.6
            gone = float((l.full[skin] > deep).mean()) if bool(skin.any()) else 0
            if gone > share:
                bad.append((i, l.mat, round(gone, 2)))
        return bad

    def _inward(self, a, v, f):
        k = np.random.default_rng(0).integers(0, len(f), 400)
        t = v[f[k]]
        n = np.cross(t[:, 1] - t[:, 0], t[:, 2] - t[:, 0])
        return (n * self.normals(a, t.mean(1))).sum() < 0

    def lookup(self, a, p, order=1):
        q = (cp.asarray(p, "f4") - g32(self.lo)) / self.h
        return nd.map_coordinates(a, q.T, order=order, mode="nearest", prefilter=False)

    def _far(self, l, q):
        """A layer's distance at grid coordinates; far away outside its box."""
        q = q - g32([i.start for i in l.box])
        return nd.map_coordinates(l.full, q.T, order=1, mode="constant", cval=2.0, prefilter=False)

    def normals(self, a, p, e=None):
        e = e or self.h
        n = cp.stack([self.lookup(a, np.asarray(p) + e * d, 3) - self.lookup(a, np.asarray(p) - e * d, 3) for d in np.eye(3)], 1)
        n /= cp.maximum(cp.linalg.norm(n, axis=1, keepdims=True), 1e-9)
        return cp.asnumpy(n)

    def marked(self, p, n, own=None, texel=1 / 42):
        """What the shallow details do to surface points p with normals n: new normals, how much light still gets in,
        how much sharper or hollower than the bare surface each point is, and how near a groove it lies (dirt).
        texel: how long one texel is there, for all points or for each; nothing may be thinner than it can show."""
        own = self.owner(p) if own is None else own
        P, N = cp.asarray(p, "f4"), cp.asarray(n, "f4")
        slope, light, edge, wash = cp.zeros_like(P), cp.ones(len(P), "f4"), cp.zeros(len(P), "f4"), cp.zeros(len(P), "f4")
        texel = cp.broadcast_to(cp.asarray(texel, "f4"), (len(p),))
        a = cp.where(cp.abs(N[:, :1]) < 0.7, cp.asarray([[1, 0, 0]], "f4"), cp.asarray([[0, 1, 0]], "f4"))
        a = cp.cross(N, a)
        a /= cp.linalg.norm(a, axis=1, keepdims=True)
        b = cp.cross(N, a)
        for i, l in enumerate(self.layers):
            for field, depth, wall in l.marks:
                room = wall + 0.4
                k = np.nonzero((own == i) & (p > field.lo - room).all(1) & (p < field.hi + room).all(1))[0]
                if not len(k):
                    continue
                q, ka, kb, fine = P[k], a[k], b[k], texel[k]
                wall = cp.maximum(wall, fine * 1.9)  # a steeper wall would fall between two texels and leave a dashed line
                at = lambda x: cp.broadcast_to(field(x[:, 0], x[:, 1], x[:, 2]), (len(x),))
                f = at(q)
                # How far down the wall: 0 on the plate, 1 on the floor.
                down = lambda x: (lambda t: t * t * (3 - 2 * t))(cp.clip(0.5 - x / wall, 0, 1))
                e = 0.006
                for d in (ka, kb):
                    g = (down(at(q + e * d)) - down(at(q - e * d))) * depth / (2 * e)
                    slope[k] += g[:, None] * d
                # Light: a point near a wall sees half the sky or less, on whichever side is the lower one.
                off = cp.maximum(-f if depth > 0 else f, 0)
                low = down(f) if depth > 0 else 1 - down(f)
                deep = abs(depth)
                see = 0.5 + 0.5 * off / cp.sqrt(off * off + deep * deep)
                near = cp.exp(-off / (3 * deep))
                light[k] *= 1 - (1 - see * see) * low * near
                sharp = min(deep / 0.08, 1)
                top, foot = (f - 0.5 * wall, f + 0.5 * wall) if depth > 0 else (f + 0.5 * wall, f - 0.5 * wall)
                if depth > 0:
                    wash[k] = cp.maximum(wash[k], sharp * cp.exp(-((f / 0.13) ** 2)))
                edge[k] += sharp * ((0.05 if deep < 0.13 else 0.14) * cp.exp(-((top / cp.maximum(1.7 * fine, 0.03)) ** 2)) - 0.8 * low * cp.exp(-((foot / cp.maximum(2.2 * fine, 0.05)) ** 2)))
        N = N + slope
        N /= cp.linalg.norm(N, axis=1, keepdims=True)
        return cp.asnumpy(N), cp.asnumpy(light), cp.asnumpy(edge), cp.asnumpy(wash)

    def owner(self, p):
        q = (cp.asarray(p, "f4") - g32(self.lo)) / self.h
        return cp.asnumpy(cp.argmin(cp.stack([self._far(l, q) for l in self.layers]), 0))

    def material(self, p, own=None):
        """Material name per point, paints included."""
        own = self.owner(p) if own is None else own
        out = np.array([l.mat for l in self.layers], object)[own]
        xyz = [cp.asarray(p[:, i], "f4") for i in range(3)]
        for i, l in enumerate(self.layers):
            for field, mat in l.paints:
                out[(own == i) & (cp.asnumpy(field(*xyz)) < 0)] = mat
        return out
