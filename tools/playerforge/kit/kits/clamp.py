"""What all mechanical ears have in common: a rubber foot that takes up the shape of any helmet, a bolted flange on it, a fairing,
and the hinge the ear turns on. The seat lies high on the side of the head, where all heads and helmets agree to half a unit."""

from forms import *

OUT = (0.72, 0, 0.69)
AT = (2.6, 0.4, 36.9)
SEAT = {"at": AT, "out": OUT, "reach": 0.95, "bone": "head", "rest": 0.3, "most": 1.6}
FOOT = Frame(AT, OUT)  # sideways is towards the face, up is up the head


def eight(x, y, cx, cy):
    return [(-x, -y + cy), (-x + cx, -y), (x - cx, -y), (x, -y + cy), (x, y - cy), (x - cx, y), (-x + cx, y), (-x, y - cy)]


def foot(p, long=1.42, wide=0.92, tail=0.0, mat="coat"):
    """tail stretches the fairing towards the back of the head."""
    pad = p.layer(box(Frame(FOOT.point(0, -0.04, -0.72), FOOT.w, FOOT.u), long * 0.93, wide * 0.93, 0.9, 0.24), "rubber", 0.06)
    for k in (-0.02, -0.26):
        pad.press(Field(lambda *x, k=k: cp.abs(FOOT.local(*x)[2] - k) - 0.045), 0.08, 0.05)
    flange = p.layer(slab(FOOT, eight(long, wide, 0.42, 0.36), 0.08, 0.26), "coat3", 0.035)
    for x, y in ((long - 0.24, -wide + 0.44), (-long + 0.24, -wide + 0.44), (long - 0.24, wide - 0.44), (-long + 0.24, wide - 0.44)):
        p.bolt(flange, FOOT.point(x, y, 3), 0.115, along=-FOOT.w)
    low = [(x - tail * (x < 0), y - 0.04) for x, y in eight(long - 0.42, wide - 0.10, 0.34, 0.30)]
    high = [(x - tail * 0.4 * (x < 0), y + 0.08) for x, y in eight(long - 0.78, wide - 0.34, 0.24, 0.2)]
    f = p.layer(stacked([[FOOT.point(x, y, w) for x, y in r] for r, w in ((low, 0.2), (low, 0.42), (high, 0.72))]), mat, 0.04)
    return pad, flange, f


def hinge(p, axle, reach=0.7, cheek=0.46, drop=0.95, barrel=0.34, over=0.27, cap="accent"):
    """An axle along the frame's w axis between two cheeks that stand on the foot; the frame's up axis points up the ear."""
    for w in (-reach, reach):
        c = p.layer(drum(Frame(axle.point(0, 0, w), axle.w, axle.u), cheek, -0.13, 0.13), "metal", 0.03)
        k = cheek * 0.88
        c.add(hull([axle.point(x, y, w + z) for x, y in ((-k, 0.0), (k, 0.0), (k * 1.6, -drop), (-k * 1.6, -drop)) for z in (-0.13, 0.13)])).bevel(0.02)
        c.press(plane(Frame(axle.point(0, 0, w), axle.w, axle.u), 0.3).disc((0, 0), cheek * 0.8).ring(0.025), 0.06)
    b = p.layer(drum(axle, barrel, -reach - over, reach + over), "coat3", 0.03)
    for w in np.linspace(-reach + 0.25, reach - 0.25, 4):
        b.press(Field(lambda *x, w=w: cp.abs(axle.local(*x)[2] - w) - 0.04), 0.07, 0.04)
    for w in (-reach - over, reach + over):
        b.press(plane(Frame(axle.point(0, 0, w), axle.w, axle.u), 0.1).disc((0, 0), barrel * 0.5), 0.1, paint=cap)
    return b


def rod(p, lo, hi, r=0.09):
    """The actuator: a cylinder below, a bright rod above, a ball at each end."""
    lo, hi = np.array(lo, float), np.array(hi, float)
    p.layer(capsule(lo, hi, r), "steel", 0.0)
    c = p.layer(capsule(lo, lo * 0.45 + hi * 0.55, r * 1.8), "coat3", 0.0)
    d = (hi - lo) / np.linalg.norm(hi - lo)
    p.layer(drum(Frame(lo * 0.5 + hi * 0.5, d), r * 2.1, -0.06, 0.06), "metal", 0.01)
    p.layer(ball(hi, r * 1.9), "metal", 0.0)
    p.layer(ball(lo, r * 2.2), "metal", 0.0)
    return c


class Leaf:
    """A curved ear over a frame's plane. Shapes are drawn as (across, up), across is outwards; rise(s, u) is how far the middle surface
    stands to the front there. Behind and before it, everything is measured square to that surface."""

    def __init__(self, frame, rise):
        self.frame, self.rise = frame, rise

    def q(self, s, u, n=0.0):
        """A point at (across, up), n in front of the curved surface."""
        return self.frame.point(-s, u, float(self.rise(cp.float32(s), cp.float32(u))) + n)

    def draw(self, points, r=0.0):
        return plane(self.frame).poly([(-s, u) for s, u in points], r)

    def line(self, points, r):
        return plane(self.frame).line([(-s, u) for s, u in points], r)

    def layer(self, shape, lo, hi, box=None):
        """The part of a shape between two depths. box: how far it reaches across and up."""

        def fn(x, y, z):
            v, u, w = self.frame.local(x, y, z)
            s, e = -v, 0.02
            n = self.rise(s, u)
            a, b = (self.rise(s + e, u) - n) / e, (self.rise(s, u + e) - n) / e
            return cp.abs(w - n - (lo + hi) / 2) / cp.sqrt(1 + a * a + b * b) - (hi - lo) / 2

        f = shape & Field(fn)
        return Field(f.fn, *(self.frame.box(*box, (-3, 3)) if box else (f.lo, f.hi)))

    def rib(self, points, wide, high):
        """A bar along points on the surface, tapering evenly in width and height from its root to its tip (each a pair)."""
        a = np.array(points, float)
        d = a[1:] - a[:-1]
        l = np.linalg.norm(d, axis=1)
        at = np.concatenate([[0], np.cumsum(l)]) / l.sum()

        def fn(x, y, z):
            v, u, w = self.frame.local(x, y, z)
            s, e = -v, 0.02
            n = self.rise(s, u)
            g = cp.sqrt(1 + ((self.rise(s + e, u) - n) / e) ** 2 + ((self.rise(s, u + e) - n) / e) ** 2)
            best, where = None, None
            for i in range(len(d)):
                t = cp.clip(((s - a[i, 0]) * d[i, 0] + (u - a[i, 1]) * d[i, 1]) / float(l[i] ** 2), 0, 1)
                q = cp.hypot(s - a[i, 0] - t * d[i, 0], u - a[i, 1] - t * d[i, 1])
                t = at[i] + t * (at[i + 1] - at[i])
                where = t if best is None else cp.where(q < best, t, where)
                best = q if best is None else cp.minimum(q, best)
            n = (w - n) / g
            return cp.maximum(best - wide[0] - (wide[1] - wide[0]) * where, cp.maximum(n - high[0] - (high[1] - high[0]) * where, -n))

        m = np.abs(a).max(0) + max(wide)
        return Field(fn, *self.frame.box(*m, (-3, 3)))
