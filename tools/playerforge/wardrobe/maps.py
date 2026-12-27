"""What the wardrobe's materials need besides a colour picture: relief, shade in the folds, and which way hair runs."""

import re

import numpy as np
from PIL import Image
from scipy.ndimage import binary_dilation, gaussian_filter, sobel

from vxp import OUT

Image.MAX_IMAGE_PIXELS = None


def prop(text, key, default=""):
    m = re.search(r"^" + key + r"[ \t]+(.+)", text, re.M)
    return m[1].strip() if m else default


def strip(key, *tiles, quality=90):
    """Greyscale pictures side by side: lossy compression would halve the resolution of anything in colour."""
    wide = np.concatenate([np.clip(np.rint(t), 0, 255) for t in tiles], 1).astype(np.uint8)
    Image.fromarray(wide).save(OUT / (key + ".webp"), quality=quality, method=4)


def slopes(path, size):
    """The x and y of a normal map, green up. Some of the sources have it down: a relief has no curl, which tells."""
    im = Image.open(path).convert("RGB")
    im = im.resize((size, size), Image.Resampling.BOX if min(im.size) >= size else Image.Resampling.BICUBIC)
    n = np.asarray(im, float) / 127.5 - 1
    bad = abs(np.linalg.norm(n, axis=2) - 1) > 0.35  # nothing was painted there
    n[bad] = (0, 0, 1)
    x, y = gaussian_filter(n[..., 0], 1.5), gaussian_filter(n[..., 1], 1.5)
    a, b = np.gradient(x, axis=0), np.gradient(y, axis=1)
    inside = gaussian_filter(bad.astype(float), 3) < 0.01
    down = ((a - b)[inside] ** 2).mean() < ((a + b)[inside] ** 2).mean()
    return n[..., 0], n[..., 1] * (-1 if down else 1)


def relief(look, size, gain=1.0):
    """Normal x, normal y and occlusion as tiles from 0 to 255. None when the source has no normal map."""
    text = look.read_text(errors="replace") if look.is_file() else ""
    bump, shade = (look.parent / prop(text, k, "?") for k in ("normalmapTexture", "aomapTexture"))
    if not bump.is_file():
        return None
    x, y = (128 + 127 * np.clip(v * gain, -0.9, 0.9) for v in slopes(bump, size))
    ao = np.full((size, size), 255.0)
    if shade.is_file():
        ao = np.asarray(Image.open(shade).convert("L").resize((size, size), Image.Resampling.BOX), float)
        ao = 100 + ao * 155 / 255  # black below the shirt it was made with, but it may be worn with a shorter one
    return x, y, ao


def plain(image, boxes):
    """Takes prints off a cloth of one colour. Each box, in fractions of the picture, holds one with cloth all round."""
    a = np.asarray(image.convert("RGB"), float).copy()
    size = np.array(image.size * 2)
    for x0, y0, x1, y1 in (np.array(boxes) * size).astype(int):
        b = a[y0:y1, x0:x1]
        away = np.abs(b - np.median(b, (0, 1))).max(2)
        clean = 1 - binary_dilation(away > 14, iterations=max(2, size[0] // 400)).astype(float)
        wide = (y1 - y0) / 8
        soft = np.stack([gaussian_filter(b[..., i] * clean, wide) for i in range(3)], 2)
        soft /= np.maximum(gaussian_filter(clean, wide), 1e-4)[..., None]
        k = gaussian_filter(clean, 1.5)[..., None] * clean[..., None]
        b[:] = b * k + soft * (1 - k)
    return Image.fromarray(a.astype(np.uint8))


def strands(key, image, size=256):
    """`<key>_s`: cosine and sine of twice the angle at which the hairs run, from u towards minus v."""
    a = np.asarray(image.convert("RGBA").resize((4 * size,) * 2, Image.Resampling.LANCZOS), float)
    cover = (a[..., 3] > 60).astype(float)
    fill = gaussian_filter(cover, 4)
    grey = a[..., :3].mean(2) * cover
    grey = np.where(cover > 0, grey, gaussian_filter(grey, 4) / np.maximum(fill, 1e-3))
    gx, gy = sobel(grey, 1) * cover, -sobel(grey, 0) * cover
    blur = lambda v: gaussian_filter(v, 12)
    c, s = blur(gx * gx - gy * gy), blur(2 * gx * gy)  # twice the angle of the slope, which is across the strands
    long = np.maximum(np.hypot(c, s), 1e-9)
    c, s = -c / long, -s / long
    tile = lambda v: 127.5 + 127 * v.reshape(size, 4, size, 4).mean((1, 3))
    strip(key + "_s", tile(c), tile(s), quality=80)
