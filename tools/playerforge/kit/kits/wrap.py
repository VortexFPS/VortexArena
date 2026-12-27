"""What the face gear has in common: a surface that wraps the face from ear to ear, the seat on the brow, and the hook behind an ear.

All six bare heads agree within .05 at the brow, so the seat moves such a piece only a little."""

from forms import *

SEAT = {"at": (0, -4.75, 35.1), "out": (0, -1, 0), "reach": 0.4, "bone": "head", "rest": 0.4, "most": 0.8}


class Wrap:
    """An elliptic cylinder in front of y0 that runs straight back behind it. Shapes are drawn on it as (arc from the middle, height);
    n is the distance outwards. lean moves the surface ahead per unit of height, bulge shrinks it away from z0."""

    def __init__(self, a, b, y0, lean=0.0, bulge=0.0, z0=34.4):
        self.a, self.b, self.y0, self.lean, self.bulge, self.z0 = a, b, y0, lean, bulge, z0
        self.r = (a + b) / 2
        self.chart = Chart(lambda *p: self.local(*p)[:2])

    def local(self, x, y, z):
        h = z - self.z0
        k = 1 - self.bulge * h * h
        a, b, c = self.a * k, self.b * k, y + self.lean * h - self.y0
        u, v = x / a, -c / b
        r = cp.sqrt(u * u + v * v) + 1e-6
        ahead = c < 0
        n = cp.where(ahead, (r - 1) * r / cp.sqrt((u / a) ** 2 + (v / b) ** 2 + 1e-9), cp.abs(x) - a)
        s = cp.where(ahead, cp.arctan2(u, cp.maximum(v, 0)) * self.r, cp.sign(x) * (self.r * np.pi / 2 + c))
        return s, z + 0 * s, n

    def q(self, s, z, n=0.0):
        h = z - self.z0
        k, t = 1 - self.bulge * h * h, abs(s) / self.r
        side = 1 if s >= 0 else -1
        if t > np.pi / 2:
            return np.array((side * (self.a * k + n), self.y0 + abs(s) - self.r * np.pi / 2 - self.lean * h, z))
        w = np.array((np.sin(t) / self.a, -np.cos(t) / self.b))
        w /= np.linalg.norm(w)
        x, y = self.a * k * np.sin(t) + w[0] * n, self.y0 - self.b * k * np.cos(t) + w[1] * n
        return np.array((side * x, y - self.lean * h, z))

    def on(self, s, z, n=0.0, up=(0, 0, 1)):
        """A frame on the surface, w outwards."""
        o = self.q(s, z, n)
        return Frame(o, self.q(s, z, n + 0.2) - o, up)

    def draw(self, half, r=0.0):
        """The outline whose left half runs from the middle above to the middle below."""
        return self.chart.poly([(s, z) for s, z in half] + [(-s, z) for s, z in reversed(half) if s], r)

    def both(self, points, r):
        """The same line on both sides."""
        return self.chart.line(points, r) | self.chart.line([(-s, z) for s, z in points], r)

    def spots(self, points, r=0.0):
        return self.chart.poly(points, r) | self.chart.poly([(-s, z) for s, z in points], r)

    def layer(self, shape, lo, hi, z=(28, 38), back=2.0):
        f = Field(lambda *p: cp.abs(self.local(*p)[2] - (lo + hi) / 2) - (hi - lo) / 2)
        m = self.a + max(hi, 0) + 0.1
        return Field((shape & f).fn, (-m, self.y0 - self.b - max(hi, 0) - 0.8, z[0]), (m, back, z[1]))


def hook(p, side=1, y=-0.4, r=0.13, mat="rubber"):
    """The soft end of a temple arm: over the ear and down behind it."""
    k = np.array((side, 1, 1))
    way = curve([np.array(q) * k for q in ((3.19, y, 34.98), (3.17, 0.45, 34.98), (3.02, 1.05, 34.62), (2.80, 1.42, 33.95), (2.62, 1.5, 33.55))], 6)
    return p.layer(tube(way, r), mat, 0.0)


def strap(p, y=-0.1, z=(35.12, 35.2), wide=0.55, thick=0.16, mat="nylon"):
    """A band round the back of the head from temple to temple, laid over the thickest hair."""
    a = np.radians([100, 110, 120, 135, 150, 165, 180])
    r = np.array([3.34, 3.36, 3.44, 3.55, 3.68, 3.81, 3.85])
    half = [(3.36, y, z[0])] + [(q * np.sin(t), -0.6 - q * np.cos(t), z[0] + (z[1] - z[0]) * (t - a[0]) / (a[-1] - a[0])) for t, q in zip(a, r) if -0.6 - q * np.cos(t) > y + 0.1]
    way = curve(half + [(-x, y, h) for x, y, h in half[-2::-1]], 3)
    return webbing(p, way, (0, 0, 1), wide, thick, mat, stitch=0.09)
