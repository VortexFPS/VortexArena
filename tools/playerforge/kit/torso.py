"""Armour mounts. Bake rigid transforms once, so ordinary IQM skinning also works in exported packs."""

import numpy as np

# Stacked waist plates. Each turns part way between adjacent joints about their common hinge.
HINGES = {
    "spine_high": ("spine3", "spine4", 0.3),
    "spine_chest": ("spine3", "spine4", 0.6),
    "spine_upper": ("spine2", "spine3", 0.8),
    "spine_middle": ("spine2", "spine3", 0.5),
    "spine_low": ("spine2", "spine3", 0.2),
}

# Local attachment samples, in bind space. Each row describes a pair of rivets, one on
# either side of the centre line (depth, height, half width, spine shares from hips up).
# Fit the whole plate to both ends. When the ends come closer, the excess slides over
# the belt or under the breastplate instead of compressing the raised trim.
BRIDGES = {
    "spine_front": [(-4.9, 13, 0.8, (1, 0, 0, 0)), (-5.2, 19, 1.3, (0, 0, 0, 1)), (-5.4, 24, 1.1, (0, 0, 0, 1))],
    "spine_back": [(4.3, 13.5, 0.8, (1, 0, 0, 0)), (4.6, 19, 1.1, (0, 0, 0, 1)), (5.8, 22, 1, (0, 0, 0, 1))],
    "spine_blade": [(-4.9, 10.2, 1.25, (1, 0, 0, 0)), (-5, 17, 2, (0, 0.15, 0.5, 0.35))],
}
MOUNTS = {**{name: a for name, (a, _, _) in HINGES.items()}, **dict.fromkeys(BRIDGES, "spine3")}


def mounts(m, ref, index):
    """World matrices for the mount joints, for a stance or a batch of animation frames."""
    from scipy.spatial.transform import Rotation

    spine = [index[f"spine{i}"] for i in range(1, 5)]
    skin = m[..., spine, :, :] @ np.linalg.inv(ref[spine])
    for a, b, amount in HINGES.values():
        first, second = (skin[..., spine.index(index[n]), :3, :3] for n in (a, b))
        rotation = Rotation.from_matrix((first.swapaxes(-1, -2) @ second).reshape(-1, 3, 3))
        relative = Rotation.from_rotvec(rotation.as_rotvec() * amount).as_matrix().reshape(first.shape)
        joint = m[..., index[b], :, :].copy()
        joint[..., :3, :3] = first @ relative @ ref[index[b], :3, :3]
        yield joint

    for name, rows in BRIDGES.items():
        points = np.array([(s * w, y, z, 1) for y, z, w, _ in rows for s in (-1, 1)])
        shares = np.repeat([row[3] for row in rows], 2, axis=0)
        target = np.einsum("...bij,pb,pj->...pi", skin[..., :3, :], shares, points)
        center = target.mean(axis=-2)
        # Orthogonal Procrustes fit. Forbid reflections even on folded poses.
        u, _, vt = np.linalg.svd(
            (target - center[..., None, :]).swapaxes(-1, -2) @ (points[:, :3] - points[:, :3].mean(0))
        )
        u[..., :, -1] *= np.sign(np.linalg.det(u @ vt))[..., None]
        joint = np.zeros_like(m[..., 0, :, :])
        joint[..., :3, :3] = u @ vt
        # The straight chord of a twisted torso cuts through its convex surface.
        # Slide it out by the largest normal residual of the paired mounts.
        normal = joint[..., :3, 1] * np.sign(rows[0][0])
        fitted = (points[:, :3] - points[:, :3].mean(0)) @ joint[..., :3, :3].swapaxes(-1, -2)
        residual = ((target - center[..., None, :] - fitted) * normal[..., None, :]).sum(-1)
        lift = residual.reshape(*residual.shape[:-1], -1, 2).mean(-1).max(-1)
        if name == "spine_blade":
            # The blade ends in a V-shaped notch. Seat the tip at the belt
            # and let the other end slide underneath the chest.
            center += (target - center[..., None, :] - fitted)[..., :2, :].mean(-2)
        joint[..., :3, 3] = center + normal * np.minimum(lift[..., None], 1.4)
        if name == "spine_front":
            # In a crouch the bottom runs behind the belt. Tip about the
            # chest end as the two rivet pairs approach, keeping the plate solid.
            ends = target.reshape(*target.shape[:-2], -1, 2, 3).mean(-2)
            distance = np.linalg.norm(ends[..., -1, :] - ends[..., 0, :], axis=-1)
            # Leave three units of travel free for running and jumping.
            angle = np.clip((8 - distance) * 0.07, 0, 0.4)
            tilt = Rotation.from_rotvec(angle.reshape(-1, 1) * [1, 0, 0]).as_matrix()
            basis = joint[..., :3, :3]
            tipped = basis @ tilt.reshape(basis.shape)
            joint[..., :3, 3] += 5 * (basis[..., :, 2] - tipped[..., :, 2])
            basis[...] = tipped
        joint[..., 3, 3] = 1
        yield joint


def bind(kit, piece, v, rig):
    """Dense shares for hard surfaces, keeping the flexible sides of fused meshes continuous."""
    if not piece.startswith("abdomen"):
        return None
    fixed = {
        "meridian": {
            "abdomen_0": "spine_high",
            "abdomen_1": "spine_upper",
            "abdomen_2": "spine_middle",
            "abdomen_3": "spine_low",
        },
        "ranger": {"abdomen_plate": "spine_chest"},
        "relay": {"abdomen_0": "spine_high", "abdomen_1": "spine_middle", "abdomen_2": "spine_low"},
        "zenith": {
            "abdomen_plate": "spine_front",
            "abdomen_tail": "spine_back",
            "abdomen_dart": "spine_back",
            "abdomen_rib0": "spine4",
            "abdomen_tie": "spine_upper",
        },
    }
    weights = np.zeros((len(v), len(rig.names)))
    if name := fixed.get(kit, {}).get(piece):
        weights[:, rig.index[name]] = 1
        return weights
    if piece != "abdomen" or kit != "vesper":
        return None

    x, y, z = v.T
    # Spread the bend down the bellows, through neighbouring joints instead of
    # pulling every vertex between the two most distant ends of the spine.
    t = np.clip((z - 10) / 11, 0, 1)
    for name, share in zip(("spine1", "spine_middle", "spine4"), ((1 - t) ** 2, 2 * t * (1 - t), t**2)):
        weights[:, rig.index[name]] = share
    # The spear and the rubber core share vertices. Lock the centre, then
    # ease the change into the leather flanks beyond the raised inlay.
    fade = np.clip((5.2 - abs(x)) / 3.9, 0, 1) * np.clip((-y - 0.6) / 2.7, 0, 1)
    fade *= np.clip((19.6 - z) / 3, 0, 1)
    weights *= 1 - fade[:, None]
    weights[:, rig.index["spine_blade"]] = fade
    return weights
