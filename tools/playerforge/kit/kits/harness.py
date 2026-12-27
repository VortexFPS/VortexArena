"""What every back pack has in common: soft pads that reach into the back, and the plate that carries them."""

from forms import *


def mount(p, half=2.6, low=18.0, high=28.2, y=7.0, pads=((2.05, 26.2, 1.25), (1.95, 19.8, 1.15))):
    """Pads are (x, z, half height). The plate's outer face lies at y; everything else of a pack stands on it."""
    for x, z, h in pads:
        l = p.layer(box(Frame((x, y - 1.25, z), (0, 1, 0)), 1.1, h, 1.15, 0.35).sym(), "rubber", 0.08)
        for k in (-0.4, 0, 0.4):
            l.press(flank().line([(y - 3, z + k * h), (y + 0.2, z + k * h)], 0.06), 0.08, 0.1)
    v = {"a0": (0, y, high), "a1": (half * 0.65, y, high), "b": (half, y, high - 1.2), "c": (half, y, low + 0.9), "d1": (half * 0.72, y, low), "d0": (0, y, low)}
    return p.layer(sheet(v, ["a0 a1 b c d1 d0"], 0.5, inside=(0, 0, 23)), "coat3", 0.05)


# What hangs on the belt sits in the small of the back, clear of the pouches that outfits have at their sides.
LUMBAR = {"kit": {"at": (0, 6.0, 13.0), "reach": 2.3, "bone": "spine1", "rest": 0.1, "most": 3.0}}
LUMBAR_VIEW = {"gear": dict(angles=(180, (145, 15), (215, 15), 90), center=(0, 6, 13), height=9, width=11, px=900)}


def lumbar(p, half=2.7, low=11.6, high=14.4, y=6.35):
    """A soft pad against the back and a stiff plate with two belt loops at its ends; gear stands on y."""
    z = (low + high) / 2
    p.layer(box(Frame((0, y - 0.95, z), (0, 1, 0)), half * 0.86, (high - low) * 0.42, 0.9, 0.35), "rubber", 0.1)
    v = {"a": (0, y, high), "b": (half - 0.5, y, high), "c": (half, y - 0.08, high - 0.5), "d": (half, y - 0.08, low + 0.5), "e": (half - 0.5, y, low), "f": (0, y, low)}
    l = p.layer(sheet(v, ["a b c d e f"], 0.35, inside=(0, 0, z)), "coat3", 0.05)
    for s in (1, -1):
        webbing(p, [(s * (half - 0.35), y - 0.9, high + 0.05), (s * (half - 0.35), y - 0.1, high + 0.22), (s * (half - 0.35), y + 0.2, high - 0.25), (s * (half - 0.35), y + 0.2, low + 0.25), (s * (half - 0.35), y - 0.1, low - 0.22), (s * (half - 0.35), y - 0.9, low - 0.05)], (1, 0, 0), 0.62, 0.2)
    return l
