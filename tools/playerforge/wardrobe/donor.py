"""The rest joints of an IQM v2 player model."""

from math import sqrt
from struct import unpack_from


def affine(channels):
    tx, ty, tz, x, y, z, w, sx, sy, sz = channels
    length = sqrt(x * x + y * y + z * z + w * w)
    x, y, z, w = (v / length for v in (x, y, z, w))
    return (
        (
            (1 - 2 * (y * y + z * z)) * sx,
            2 * (x * y - z * w) * sy,
            2 * (x * z + y * w) * sz,
            tx,
        ),
        (
            2 * (x * y + z * w) * sx,
            (1 - 2 * (x * x + z * z)) * sy,
            2 * (y * z - x * w) * sz,
            ty,
        ),
        (
            2 * (x * z - y * w) * sx,
            2 * (y * z + x * w) * sy,
            (1 - 2 * (x * x + y * y)) * sz,
            tz,
        ),
    )


def compose(a, b):
    return tuple(
        tuple(
            sum(row[k] * b[k][j] for k in range(3)) + (row[3] if j == 3 else 0)
            for j in range(4)
        )
        for row in a
    )


class Rig:
    def __init__(self, path):
        self.data = path.read_bytes()
        h = unpack_from("<27I", self.data, 16)
        if self.data[:16] != b"INTERQUAKEMODEL\0" or h[0] != 2:
            raise ValueError("Expected an IQM v2 rig")
        self.names, self.parents, rest = [], [], []
        for idx in range(h[13]):
            name, parent, *channels = unpack_from("<Ii10f", self.data, h[14] + 48 * idx)
            start = h[4] + name
            self.names.append(self.data[start : self.data.index(0, start)].decode())
            self.parents.append(parent)
            rest.append(affine(channels))
        world = self.world(rest)
        self.joints = dict(zip(self.names, (tuple(row[3] for row in m) for m in world)))

    def world(self, local):
        result = []
        for parent, transform in zip(self.parents, local):
            result.append(
                transform if parent < 0 else compose(result[parent], transform)
            )
        return result
