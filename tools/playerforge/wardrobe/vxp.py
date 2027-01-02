"""The .vxp mesh file of the human wardrobe, its pictures, and its list of items."""

import gzip
import os
from pathlib import Path
import struct

import numpy as np
from PIL import Image
from scipy.ndimage import gaussian_filter

DATA = Path(__file__).resolve().parents[3] / "data/core.pk3dir"
OUT = Path(os.environ.get("FORGE_OUT") or DATA / "forge")
# Items to offer last and to leave out of random designs, one per line: its name, then why. "twin of ..." is one that
# looks like another and is not offered at all; designs that wear it keep it.
SPARE = dict(
    line.split(maxsplit=1) for line in (Path(__file__).parent / "spare.txt").read_text().splitlines() if line.strip()
)


def entry(name, title):
    """An item as `wardrobe.json` lists it."""
    if name not in SPARE:
        return [name, title]
    return [name, title, "twin" if SPARE[name].startswith("twin of ") else "spare"]


def texture(name, image, size=768):
    image.thumbnail((size, size), Image.Resampling.LANCZOS)
    if image.mode == "RGBA" and image.getextrema()[3][0] < 250:
        # Colour runs on under the clear parts, or every hair would have a dark rim at a distance.
        a = np.asarray(image, float)
        cover, rgb = a[..., 3:] / 255, a[..., :3]
        for wide in (2, 8, 32, 128):
            soft = [gaussian_filter(rgb[..., i] * cover[..., 0], wide) for i in range(3)]
            near = gaussian_filter(cover[..., 0], wide)[..., None]
            rgb = np.where(cover > 0.02, rgb, np.stack(soft, 2) / np.maximum(near, 1e-4))
            cover = np.where(near > 0.02, np.maximum(cover, 0.021), cover)
        image = Image.fromarray(np.dstack([np.clip(rgb, 0, 255), a[..., 3]]).astype(np.uint8), "RGBA")
    image.save(OUT / (name + ".webp"), quality=91, method=4, exact=True)


def part(
    name, points, uv, indices, weights, triangles, origin=None, hide=(), morphs=None
):
    """Little-endian blocks, with sparse signed displacements in 1/1024 game units."""
    used, tri = np.unique(triangles.ravel(), return_inverse=True)
    assert len(used) < 65536
    blocks = []
    for label, delta in (morphs or {}).items():
        q = np.rint(delta[used] * 1024)
        ids = np.flatnonzero(np.abs(q).max(1) > 4)
        if len(ids):
            blocks.append(
                label.encode()
                + b"\0"
                + struct.pack("<I", len(ids))
                + np.column_stack((ids, q[ids])).astype("<i2").tobytes()
            )
    if origin is None:
        origin = np.full(len(points), 65535)
    raw = struct.pack("<4s4I", b"VXP1", len(used), len(tri), len(hide), len(blocks))
    for a, dtype in [
        (points[used], "<f4"),
        (uv[used], "<f4"),
        (indices[used], "u1"),
        (weights[used], "u1"),
        (origin[used], "<u2"),
        (tri, "<u2"),
        (hide, "<u2"),
    ]:
        raw += np.asarray(a, dtype=dtype).tobytes()
    (OUT / (name + ".vxp")).write_bytes(
        gzip.compress(raw + b"".join(blocks), 6, mtime=0)
    )
