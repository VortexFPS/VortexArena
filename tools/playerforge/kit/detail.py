"""detail.py: the tiled close-up surface detail shared by every outfit, written to forge/detail.webp.

Eight square tiles stacked in one strip. Red and green tilt the surface, blue scales the colour and alpha shifts
the roughness; 128 changes nothing. Every tile repeats without a seam.
"""

import sys
from pathlib import Path

import numpy as np
from PIL import Image

from rig import ROOT

N = 512
Y, X = np.mgrid[0:N, 0:N] / N
rng = np.random.default_rng(7)


def cloud(lo, hi, stretch=(1, 1), seed=0):
    """Repeating noise with wavelengths from 1/hi to 1/lo of the tile, zero mean, unit spread."""
    f = np.fft.fft2(np.random.default_rng(seed).normal(size=(N, N)))
    k = np.hypot(np.fft.fftfreq(N)[:, None] * N * stretch[1], np.fft.fftfreq(N)[None] * N * stretch[0])
    a = np.fft.ifft2(f * ((k >= lo) & (k <= hi)) / np.maximum(k, 1)).real
    return (a - a.mean()) / a.std()


def strokes(turns, lo, hi, seed=0):
    """Repeating long marks that run down the tile and change across it with wavelengths from 1/hi to 1/lo of its
    side; along it they come and go about ``turns`` times."""
    f = np.fft.fft2(np.random.default_rng(seed).normal(size=(N, N)))
    along, across = np.abs(np.fft.fftfreq(N))[:, None] * N, np.abs(np.fft.fftfreq(N))[None] * N
    a = np.fft.ifft2(f * np.exp(-((along / turns) ** 2)) * ((across >= lo) & (across <= hi)) / np.sqrt(np.maximum(across, 1))).real
    return (a - a.mean()) / a.std()


def dots(count, radius, seed=0, jitter=0.5):
    """Distance to the nearest of a jittered hexagonal set of points, as a repeating height of bumps."""
    r = np.random.default_rng(seed)
    out = np.zeros((N, N))
    rows = int(round(count * 1.1547 / 2)) * 2
    for i in range(count):
        for j in range(rows):
            x = (i + 0.5 * (j % 2) + r.uniform(-jitter, jitter) * 0.5) / count
            y = (j + r.uniform(-jitter, jitter) * 0.5) / rows
            s = radius * (1 + jitter * r.uniform(-0.5, 0.5)) / count
            m = int(np.ceil(s * N)) + 1
            cx, cy = int(x * N), int(y * N)
            ix, iy = np.arange(cx - m, cx + m + 1), np.arange(cy - m, cy + m + 1)
            d = np.hypot((ix[None] + 0.5) / N - x, (iy[:, None] + 0.5) / N - y) / s
            at = np.ix_(iy % N, ix % N)
            out[at] = np.maximum(out[at], np.clip(1 - d * d, 0, 1))
    return out


def weave(count, over=1, twist=0.0):
    """Threads passing over and under each other."""
    u, v = X * count, Y * count
    i, j = np.floor(u), np.floor(v)
    a, b = u - i - 0.5, v - j - 0.5
    warp = ((i + j * over) % (2 * over)) < over
    ha = np.sqrt(np.clip(1 - (a * 2.05) ** 2, 0, 1)) * (0.62 + 0.38 * np.cos(b * np.pi))
    hb = np.sqrt(np.clip(1 - (b * 2.05) ** 2, 0, 1)) * (0.62 + 0.38 * np.cos(a * np.pi))
    h = np.where(warp, ha, hb)
    return h, warp


def tile(height, strength, colour=0.0, rough=0.0):
    """Height in thousandths of the tile's side."""
    h = np.asarray(height, float)
    gx = (np.roll(h, -1, 1) - np.roll(h, 1, 1)) / 2 * N / 1000 * strength
    gy = (np.roll(h, -1, 0) - np.roll(h, 1, 0)) / 2 * N / 1000 * strength
    s = 1 / np.sqrt(1 + gx * gx + gy * gy)
    out = np.dstack([-gx * s, -gy * s, np.broadcast_to(colour, h.shape), np.broadcast_to(rough, h.shape)])
    return np.clip(np.round(out * [127, 127, 127, 127] + 128), 0, 255).astype("u1")


def scratches(count, longest, seed=0, bend=0.15, heading=None):
    """Hairlines of random length and direction, 0 to 1, repeating."""
    from PIL import ImageDraw

    r = np.random.default_rng(seed)
    big = np.zeros((N, N))
    for level in np.linspace(1, 0.25, 6):
        im = Image.new("L", (6 * N, 6 * N))
        d = ImageDraw.Draw(im)
        for _ in range(count // 6):
            x, y = r.uniform(2, 4, 2) * N
            a = r.uniform(0, np.pi) if heading is None else np.radians(heading) + r.normal() * 0.35
            n = N * 2 * longest * r.uniform(0.1, 1) ** 1.6
            t = np.linspace(-0.5, 0.5, 7)
            b = r.normal() * bend * n
            q = [(x + n * k * np.cos(a) - b * k * k * np.sin(a), y + n * k * np.sin(a) + b * k * k * np.cos(a)) for k in t]
            d.line(q, fill=255, width=int(r.choice([1, 1, 2, 3])))
        g = np.asarray(im, float).reshape(3, 2 * N, 3, 2 * N).max((0, 2))
        big = np.maximum(big, g.reshape(N, 2, N, 2).mean((1, 3)) / 255 * level)
    return big


def tiles():
    # the first two are seen on big smooth plates, so they stay quiet: hairlines, a few dings, no all-over texture
    hair, dings = scratches(420, 0.22, 1), dots(5, 0.055, 2, 1.0)
    peel = cloud(30, 110, seed=1)
    yield tile(peel * 0.10 - hair * 0.55 - dings * 1.6, 0.8, hair * 0.075 - dings * 0.10 + cloud(4, 200, seed=3) * 0.022, hair * 0.10 + cloud(3, 120, seed=4) * 0.022)  # paint
    hair, pits = scratches(300, 0.18, 5), dots(40, 0.3, 5, 1.0)
    yield tile(cloud(60, 220, seed=6) * 0.10 - pits * 0.3 - hair * 0.5, 0.9, cloud(90, 250, seed=7) * 0.012 - pits * 0.03 + hair * 0.08, cloud(2, 9, seed=8) * 0.022 - hair * 0.05)  # cast metal
    # Brushing shows in the shine, hardly in the colour or the shape: deep strokes would look like fur.
    lines = strokes(1.5, 20, 256, 9) + 0.6 * strokes(4, 60, 256, 10)
    yield tile(lines * 0.10, 0.6, lines * 0.014, lines * 0.026 + strokes(1.5, 2, 14, 11) * 0.02)  # brushed metal
    bumps = dots(34, 0.46, 12, 0.0)
    yield tile(np.sqrt(bumps) * 5.5 + cloud(60, 220, seed=13) * 0.3, 0.8, bumps * 0.1 - 0.04, 0.06 - bumps * 0.12)  # rubber
    h, _ = weave(24, 2)
    rib = 0.5 + 0.5 * np.cos(X * 2 * np.pi * 6)
    yield tile(h * 7 + rib * 1.5 + cloud(80, 256, seed=14) * 0.6, 0.9, h * 0.3 - 0.2 + cloud(60, 256, seed=15) * 0.05, 0.05 - h * 0.08)  # webbing
    a, b = dots(26, 0.62, 16, 1.0), dots(47, 0.62, 17, 1.0)
    grain = np.sqrt(np.maximum(a, b * 0.8))
    yield tile(grain * 3.6 + cloud(6, 20, seed=18) * 0.8, 0.7, grain * 0.16 - 0.11, 0.05 - grain * 0.08)  # leather
    h, w = weave(64)
    rip = np.maximum(np.exp(-((((X * 8) % 1) - 0.5) / 0.05) ** 2), np.exp(-((((Y * 8) % 1) - 0.5) / 0.05) ** 2))
    yield tile(h * 2.6 + rip * 1.0 + cloud(60, 256, seed=19) * 0.25, 0.9, h * 0.32 - 0.21 + rip * 0.06 + cloud(20, 250, seed=20) * 0.04, 0.05 - h * 0.05)  # weave
    pores = np.maximum(dots(44, 0.40, 21, 1.0), dots(66, 0.34, 25, 1.0) * 0.7)
    yield tile(cloud(20, 90, seed=22) * 0.8 - pores * 1.6, 0.6, cloud(5, 60, seed=23) * 0.03 - pores * 0.05, cloud(10, 60, seed=24) * 0.05 + pores * 0.04)  # skin


if __name__ == "__main__":
    strip = np.concatenate(list(tiles()))
    path = Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "data/core.pk3dir/forge/detail.webp"
    Image.fromarray(strip, "RGBA").save(path, "WEBP", quality=93, exact=True, method=6)
    print(path, strip.shape, path.stat().st_size // 1024, "KB")
