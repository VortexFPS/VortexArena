"""Rounder outlines: splits the edges of a mesh where its surface bends, and puts the new points on the bend."""

import numpy as np

BEND = 0.022  # how far a new point has to leave the straight edge to be worth it, in game units of 27 mm


def _unit(v):
    return v / np.maximum(np.linalg.norm(v, axis=-1, keepdims=True), 1e-12)


def _normals(p, tri):
    """Smooth normals, and how round each vertex is: 0 on a hard edge, which stays as it is, to 1."""
    a, b, c = (p[tri[:, k]] for k in range(3))
    flat = np.cross(b - a, c - a)
    n = np.zeros_like(p)
    for k in range(3):
        np.add.at(n, tri[:, k], flat)
    n = _unit(n)
    worst = np.ones(len(p))
    for k in range(3):
        np.minimum.at(worst, tri[:, k], (n[tri[:, k]] * _unit(flat)).sum(1))
    t = np.clip((worst - 0.5) / 0.35, 0, 1)
    return n, t * t * (3 - 2 * t)


def _outline(p, rim):
    """How far the middle of each of these edges lies off the straight line, on a curve through the whole outline."""
    d = p[rim[:, 1]] - p[rim[:, 0]]
    along, long = _unit(d), np.linalg.norm(d, axis=1, keepdims=True)
    at = np.zeros((len(p), 2), int)
    count = np.zeros(len(p), int)
    for i, pair in enumerate(rim.tolist()):
        for v in pair:
            at[v, min(count[v], 1)] = i
            count[v] += 1
    run, soft = [], np.ones((len(rim), 1))
    for side in (0, 1):
        v = rim[:, side]
        o = np.where(at[v, 0] == np.arange(len(rim)), at[v, 1], at[v, 0])
        next_ = along[o] * np.where(rim[o, 1 - side] == v, 1, -1)[:, None]  # may be numbered the other way round
        run.append(_unit(along + next_))
        t = np.where(count[v] == 2, np.clip(((along * next_).sum(1) - 0.5) / 0.3, 0, 1), 0)  # corners stay corners
        soft *= (t * t * (3 - 2 * t))[:, None]
    return (run[0] - run[1]) * long / 8 * soft


class Curve:
    """One way to split, for every shape of one mesh. `faces` are its triangles as (position, texture) index pairs."""

    def __init__(self, p, faces, scale, bend=BEND):
        """`scale` takes the source's lengths to game units."""
        self.count, self.tri = len(p), faces[:, :, 0]
        v = self.tri
        edges = np.sort(np.stack([v, v[:, [1, 2, 0]]], 2).reshape(-1, 2), 1)
        edges, of, sides = np.unique(edges, axis=0, return_inverse=True, return_counts=True)
        self.rim = edges[sides == 1]
        cut = np.linalg.norm(self._bend(p, edges), axis=1) * scale > bend
        self.edges = edges[cut]
        self._split(faces, np.where(cut, np.cumsum(cut) - 1, -1)[of.reshape(-1, 3)])

    def _bend(self, p, edges):
        n, soft = _normals(p, self.tri)
        a, b = edges.T
        d = p[b] - p[a]
        long = np.linalg.norm(d, axis=1, keepdims=True)
        out = (d * n[b]).sum(1, keepdims=True) * n[b] - (d * n[a]).sum(1, keepdims=True) * n[a]
        out *= (soft[a] * soft[b])[:, None] / 8
        # Hems and collars follow their own line.
        if len(self.rim):
            key = lambda e: e[:, 0].astype(np.int64) * self.count + e[:, 1]
            order = np.argsort(key(self.rim))
            i = np.minimum(np.searchsorted(key(self.rim), key(edges), sorter=order), len(order) - 1)
            i = order[i]
            own = key(self.rim)[i] == key(edges)
            out[own] = _outline(p, self.rim)[i[own]]
        return out * np.minimum(1, 0.16 * long / np.maximum(np.linalg.norm(out, axis=1, keepdims=True), 1e-9))

    def _split(self, faces, cut):
        """One to four triangles from each, without cracks: an edge is cut on both of its sides or on none."""
        seams, rows = {}, []

        def seam(i, j):  # texture coordinates in between, for now with negative numbers
            return -1 - seams.setdefault((min(i, j), max(i, j)), len(seams))

        for f, own in zip(faces.tolist(), cut.tolist()):
            mid = [None if own[k] < 0 else [self.count + own[k], seam(f[k][1], f[(k + 1) % 3][1])] for k in range(3)]
            cuts = sum(m is not None for m in mid)
            if cuts == 0:
                rows.append(f)
            elif cuts == 3:
                rows += [[f[k], mid[k], mid[k - 1]] for k in range(3)] + [mid]
            else:  # turned until the first edge is cut and, with two cuts, the last one is not
                k = next(k for k in range(3) if mid[k] and (cuts == 1 or not mid[k - 1]))
                a, b, c = (f[(k + i) % 3] for i in range(3))
                ab, bc = mid[k], mid[(k + 1) % 3]
                rows += [[a, ab, c], [ab, b, c]] if cuts == 1 else [[ab, b, bc], [a, ab, bc], [a, bc, c]]
        self.faces, self.seams = np.array(rows), np.array(list(seams), int).reshape(-1, 2)

    def points(self, p):
        a, b = self.edges.T
        return np.concatenate([p, (p[a] + p[b]) / 2 + self._bend(p, self.edges)])

    def mix(self, values):
        """Whatever else belongs to the vertices: half of each end."""
        a, b = self.edges.T
        return np.concatenate([values, (values[a] + values[b]) / 2])

    def uv(self, uv):
        """All texture coordinates, and the triangles with their final numbers."""
        faces = self.faces.copy()
        t = faces[:, :, 1]
        faces[:, :, 1] = np.where(t < 0, len(uv) - 1 - t, t)
        return np.concatenate([uv, uv[self.seams].mean(1)]), faces

    def both(self, ids):
        """These vertices, and every new one that lies between two of them."""
        use = np.zeros(self.count, bool)
        use[list(ids)] = True
        a, b = self.edges.T
        return np.concatenate([np.flatnonzero(use), self.count + np.flatnonzero(use[a] & use[b])])
