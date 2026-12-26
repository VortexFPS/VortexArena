"""Jump jets: two splayed thrusters with an intake above and a petal nozzle below, on a slim spine."""

from body import Body
from forms import *
from harness import mount
from rig import Rig

SEX, TITLE, CLASS, ON = "male", "Jump jets", "Gear", "meridian"
B = Body(SEX)
R = Rig()
F = Fit(B, R)
SEATS = {"back": {"at": (0, 6.45, 23.0), "reach": 3.4, "bone": "spine4", "rest": 0.12, "most": 4.0}}
VIEWS = {"gear": dict(angles=(180, (145, 12), (215, 12), 90), center=(0, 7, 21.5), height=20, width=18, px=1000)}
OUT = (0, 1, 0)


def spine(side):
    p = Part("back_spine", (-5.4, 4.6, 16.4), (5.4, 11.0, 30.6), 0.045, {"spine4": 1})
    mount(p, 2.7, 17.8, 28.4)
    core = hull([(s * x, y, z) for s in (1, -1) for x, y, z in ((1.7, 7.0, 29.0), (2.1, 7.0, 27.6), (1.7, 7.0, 18.2), (1.3, 8.6, 28.7), (1.7, 8.9, 27.2), (1.2, 8.4, 18.4))])
    p.layer(core, "coat3", 0.06)
    v = {"t0": (0, 8.4, 29.8), "t1": (0.95, 8.4, 29.8), "t2": (1.95, 8.0, 28.9), "u0": (0, 9.75, 28.2), "u1": (0.8, 9.75, 28.2), "e1": (2.3, 8.3, 27.4), "m0": (0, 9.95, 24.6), "m1": (0.95, 9.9, 24.6), "e2": (2.2, 8.4, 24.0), "c0": (0, 9.4, 23.5), "c1": (1.3, 9.0, 23.5)}
    c = sheet(v, ["t0 t1 u1 u0", "t1 t2 e1 u1", "u0 u1 m1 m0", "u1 e1 e2 m1", "m0 m1 c1 c0", "m1 e2 c1"], 0.6, inside=(0, 5, 27))
    l = plate(p, c, "coat", (0.18, 0.13), ("u0 u1 e1",), sym=True)
    r = rear(8)
    l.press(r.poly([(-0.55, 27.7), (0.55, 27.7), (0.7, 25.2), (-0.7, 25.2)]), 0.12, 0.07)
    l.press(r.text("J2", (0, 27.15), 0.5), 0.02, paint="print")
    for k in range(4):
        l.press(r.rect((0, 26.35 - 0.3 * k), 0.36, 0.065, 0.05), 0.16, paint="void")
    v = {"a0": (0, 9.15, 23.1), "a1": (1.35, 8.75, 23.1), "a2": (1.95, 8.2, 22.9), "b0": (0, 9.0, 19.2), "b1": (0.95, 8.7, 19.2), "b2": (1.45, 8.1, 19.4), "d0": (0, 8.4, 17.6), "d1": (0.7, 8.3, 17.6)}
    c = sheet(v, ["a0 a1 b1 b0", "a1 a2 b2 b1", "b0 b1 d1 d0", "b1 b2 d1"], 0.55, inside=(0, 5, 20.5))
    l = plate(p, c, "mark", (0.17, 0.12), sym=True)
    l.press(r.poly([(-0.6, 22.6), (0.6, 22.6), (0.42, 19.8), (-0.42, 19.8)]).ring(0.03), 0.1)
    l.press(r.poly([(-0.32, 22.2), (0.32, 22.2), (0.22, 20.3), (-0.22, 20.3)]), 0.1, paint="accent")
    # arms that carry the thrusters
    for s in (1, -1):
        for z in (26.6, 20.6):
            a, b = np.array((s * 1.5, 7.7, z)), np.array((s * 3.7, 8.05, z - 0.25))
            w = b - a
            p.layer(box(Frame((a + b) / 2, w, (0, 0, 1)), 0.42, 0.62, np.linalg.norm(w) / 2, 0.12), "metal", 0.04)
            p.layer(drum(Frame(a + w * 0.35, (0, 0, 1), OUT), 0.4, -0.85, 0.85), "coat3", 0.04)
        p.layer(tube([(s * 1.3, 8.6, 24.2), (s * 2.0, 9.4, 23.9), (s * 2.7, 9.55, 23.2), (s * 3.2, 9.3, 22.6)], 0.2), "rubber", 0.0)
        p.layer(tube([(s * 1.25, 8.7, 23.5), (s * 2.0, 9.25, 23.2), (s * 2.7, 9.3, 22.5), (s * 3.2, 9.1, 21.9)], 0.13), "accent", 0.0)
    return p


def jet(side):
    p = Part("back_jet", (1.0, 4.6, 12.0), (8.2, 13.0, 31.4), 0.045, {"spine4": 1})
    ax = Frame((4.15, 8.35, 23.6), (-0.13, -0.10, 1), OUT)
    a = lambda t: ax.point(0, 0, t)
    turn = lambda *q: (lambda x, y, z: (cp.arctan2(x, y), cp.sqrt(x * x + y * y), z))(*ax.local(*q))

    def lathe(profile, lo=0.0):
        """A round solid from (station, radius) pairs."""
        z = [q[0] for q in profile]
        rr = [q[1] for q in profile]
        m = max(rr)
        fn = lambda *q: (lambda g: cp.maximum(g[1] - cp.interp(g[2].ravel(), g32(z), g32(rr)).reshape(g[2].shape), cp.maximum(z[0] - g[2], g[2] - z[-1])))(turn(*q))
        return Field(lambda *q: fn(*[cp.broadcast_to(i, np.broadcast_shapes(*[j.shape for j in q])) for i in q]) * 0.92, *ax.box(m, m, (z[0], z[-1])))

    # inner tube, seen at the intake, at the waist and above the nozzle
    p.layer(lathe([(-5.6, 1.05), (5.2, 1.3)]), "void", 0.0)
    # intake: a lip, a cone and vanes
    lip = p.layer(lathe([(3.9, 1.72), (4.9, 1.78), (5.5, 1.66), (5.75, 1.42)]), "metal", 0.05)
    lip.cut(lathe([(4.6, 1.1), (5.1, 1.24), (5.8, 1.4), (7, 1.6)]))
    p.layer(lathe([(4.2, 0.6), (4.9, 0.5), (5.5, 0.26), (5.85, 0.02)]), "coat2", 0.04)
    for k in range(10):
        q = np.radians(36 * k)
        p.layer(box(Frame(ax.point(0.85 * np.cos(q), 0.85 * np.sin(q), 4.9), ax.w + 0.5 * (ax.v * -np.sin(q) + ax.u * np.cos(q)), ax.v * np.cos(q) + ax.u * np.sin(q)), 0.04, 0.5, 0.3), "steel", 0.0)
    # shells: one long housing, open at the back between two edges, over a ribbed body
    ribs = p.layer(lathe([(-3.4, 1.42), (4.0, 1.5)]), "coat3", 0.03)
    for t in np.arange(-3.1, 3.9, 0.34):
        ribs.press(Field(lambda *q, t=t: cp.abs(ax.local(*q)[2] - t) - 0.08), 0.12, 0.06)
    hull_ = lathe([(-2.6, 1.72), (-1.9, 1.98), (1.2, 2.08), (3.2, 1.98), (3.75, 1.8)])
    outer = p.layer(hull_, "coat", 0.05)
    # eight facets, so that the housing is not a barrel
    for g in range(0, 360, 45):
        q, d = np.radians(g), 1.84
        w = ax.v * np.sin(q) + ax.u * np.cos(q)
        outer.keep(half(w, at=ax.o + w * d))
    slot = [(-0.5, 2.9), (0.5, 2.9), (0.5, -1.0), (0.25, -1.6), (-0.25, -1.6), (-0.5, -1.0)]
    back = Frame(ax.o, OUT, ax.w)
    outer.cut(slab(back, slot, 1.2, 4))
    sl = plane(back, 5)
    outer.press(sl.poly(slot).ring(0.13), 0.09, 0.08)
    for t in (2.95, -1.75):
        outer.press(Field(lambda *q, t=t: cp.abs(ax.local(*q)[2] - t) - 0.026), 0.1)
    s_ = plane(Frame(ax.o, (1, 0, 0), ax.w), 5)
    outer.press(s_.poly([(-0.75, 2.3), (0.75, 2.3), (0.75, 0.2), (0.45, -0.2), (-0.75, -0.2)]), -0.1, 0.07)
    outer.paint(s_.poly([(-0.75, 2.3), (0.75, 2.3), (0.75, 0.2), (0.45, -0.2), (-0.75, -0.2)]), "mark")
    outer.press(s_.rect((0, -0.95), 0.75, 0.11), 0.02, paint="accent")
    # swept fin on the outside
    v = {"a": (6.2, 8.5, 25.9), "b": (7.75, 9.35, 23.0), "c": (7.6, 9.4, 21.3), "d": (5.9, 8.6, 21.6)}
    c = sheet(v, ["a b c d"], 0.34, mirror=False, inside=(6.5, 7.0, 23))
    l = plate(p, c, "coat2", (0.2, 0.09), bevel=0.04)
    l.press(polyseg([(6.7, 8.8, 24.2), (6.9, 8.95, 21.5)], 0.03), 0.09)
    # nozzle: a collar, then petals round a lit throat
    col = p.layer(lathe([(-3.6, 1.45), (-3.3, 1.66), (-2.7, 1.66), (-2.45, 1.5)]), "metal", 0.04)
    for k in range(12):
        q = np.radians(30 * k)
        w = ax.v * np.cos(q) + ax.u * np.sin(q)
        col.press(drum(Frame(a(-3.0) + w * 1.6, w), 0.1, -0.3, 0.3), 0.1, paint="void")
    bell = p.layer(lathe([(-6.6, 1.62), (-5.4, 1.5), (-4.2, 1.22), (-3.4, 1.3)]), "coat3", 0.03)
    bell.cut(lathe([(-8, 1.6), (-6.6, 1.42), (-5.4, 1.2), (-4.6, 0.9)]))
    p.layer(lathe([(-5.0, 1.15), (-4.7, 1.15)]), "glow", 0.0)
    p.layer(lathe([(-5.7, 0.05), (-5.2, 0.42), (-4.6, 0.5)]), "metal", 0.02)
    for k in range(8):
        q = np.radians(45 * k + 22.5)
        w = ax.v * np.cos(q) + ax.u * np.sin(q)
        f = Frame(a(-5.2) + w * 1.4, w + 0.17 * ax.w, ax.w)
        petal = p.layer(slab(f, [(-0.42, 1.3), (0.42, 1.3), (0.55, -0.9), (0.38, -1.45), (-0.38, -1.45), (-0.55, -0.9)], 0.0, 0.26), "metal", 0.04)
        petal.press(plane(f, 1).line([(0, 0.95), (0, -0.7)], 0.05), 0.1, paint="void")
        p.layer(capsule(a(-3.3) + w * 1.62, f.point(0, 0.6, 0.3), 0.11), "steel", 0.0)
    return p


PIECES = {"back_spine": spine}
SIDED = {"back_jet": jet}


def suit():
    return None
