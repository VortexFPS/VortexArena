"""Fit the MakeHuman body, and everything worn on it, to the game's skeleton (forge/rig.iqm).

The skeleton is posed to the body rather than the body to the skeleton: every bone of the arms, fingers and feet
takes the direction that the body's own bone has in its natural stance. The body then only has to be stretched along
its limbs to the rig's lengths, joint on joint, and the inverse of the game's own skinning brings it to the bind pose.
Bodies of another build bring their own joints, so no slider moves a limb off the skeleton.
"""

import json
import sys
from pathlib import Path

import numpy as np
from scipy.interpolate import PchipInterpolator

sys.path.append(str(Path(__file__).resolve().parents[1] / "kit"))
from rig import Rig, mirrored, rotation, swing, unit

FLOOR, CROWN = -26.8, 39.2  # under the bare sole and over the scalp; shoes add the rest down to the ground
SOLE = 1.15  # how far the bare sole lies below the rig's foot joint
BACK = 1.75  # the source stands this much in front of the rig's plumb line
HAND, FOOT, LIMB = 1.06, 1.04, 1.07  # sizes across, against a body of this height: the rig has long arms
# The clips turn the left palm up to 100 degrees in and the right one 40, past what the forearm takes over. Making the
# body with a part of that turn leaves less of it for the skin of the wrist.
ROLL = {"L": -42, "R": 18}
CLAVICLE = 5
SLOPE = np.array([0.35, 0, 0.9])  # the rig's shoulder joints sit under armour: a bare shoulder hangs inside and below them

# Joints of the source body, by the name of its marker cubes, for each finger: the rig's chain on the left.
CHAINS = (("Bone.012", "Bone.013", "Bone.014"), ("Bone", "Bone.001", "Bone.002"), ("Bone.003", "Bone.004", "Bone.005"),
          ("Bone.006", "Bone.007", "Bone.008"), ("Bone.009", "Bone.010", "Bone.011"))
BONES = {"pelvis": "spine1", "spine_01": "spine2", "spine_02": "spine3", "spine_03": "spine4", "neck_01": "neck",
         "head": "head", "Root": "spine1"}
LIMBS = {"thigh": "upperleg", "calf": "lowerleg", "foot": "foot", "ball": "toe", "clavicle": "shoulder",
         "upperarm": "upperarm", "lowerarm": "forearm", "hand": "hand"}

RIG = Rig().thumbs()
N = len(RIG.names)
DONOR = next(i for i, n in enumerate(RIG.names) if n.startswith("mid_"))


def smooth(a, b, x):
    t = np.clip((x - a) / (b - a), 0, 1)
    return t * t * (3 - 2 * t)


def influences(root, count):
    """The source's own weights for all 53 bones, on the joints of the rig."""
    data = json.loads((root / "rigs/standard/weights.game_engine.json").read_text())["weights"]
    w = np.zeros((count, N))
    for key, values in data.items():
        if not values:
            continue
        side, bone = key[-1].upper(), BONES.get(key)
        if not bone:
            part = key.split("_")
            if part[0] in LIMBS:
                bone = LIMBS[part[0]] + "_" + side
            else:
                bone = CHAINS[("thumb", "index", "middle", "ring", "pinky").index(part[0])][int(part[1]) - 1]
                bone = bone if side == "L" else mirrored(bone)
        v, x = np.array(values).T
        w[v.astype(int), RIG.index[bone]] += x
    return w / np.maximum(w.sum(1, keepdims=True), 1e-6)


def upright(p):
    """Y up and facing +Z, to Z up and facing -Y."""
    return p[..., [0, 2, 1]] * [1, -1, 1]


class Fit:
    """One build of the source body on the rig. `place` takes its points, and those of clothes on it, to the bind pose."""

    def __init__(self, body, joints):
        q = upright(body)
        self.low, high = q[:, 2].min(), q[:, 2].max()
        self.scale = (CROWN - FLOOR) / (high - self.low)
        J = self.joints = {k: self.world(upright(v)) for k, v in joints.items()}
        A = self._pose(J)
        self.pose = RIG.halves(A, RIG.bind[:DONOR])
        self.skin = self.pose @ np.linalg.inv(RIG.bind)
        at = lambda n: self.pose[RIG.index[n], :3, 3]
        mean = lambda k: (J["l-" + k] + J["r-" + k]) / 2
        self.zmap = PchipInterpolator(
            [FLOOR - 9, FLOOR, mean("ankle")[2], mean("knee")[2], mean("upper-leg")[2], mean("shoulder")[2], J["head"][2], CROWN, CROWN + 9],
            [FLOOR - 9, FLOOR, -24.4, -8.0, 8.2, 26.1, 33.5, CROWN, CROWN + 9],
        )
        self.maps, self.wrist, self.fore = {}, {}, {}
        for s in "LR":
            j = lambda k: J[s.lower() + "-" + k]
            m = self.maps
            arm = at("upperarm_" + s) - SLOPE * [1 if s == "L" else -1, 0, 1]
            shift = arm - self.torso(j("shoulder")[None])[0]
            m["shoulder_" + s] = lambda p, shift=shift: self.torso(p) + shift
            know = np.mean([j(f"finger-{i}-1") for i in (2, 3, 4, 5)], 0)
            want = np.mean([at(self._bone(i, 0, s)) for i in (1, 2, 3, 4)], 0)
            axis = unit(j("hand") - j("elbow"))
            turn = lambda k, axis=axis, s=s: self._turns(axis, ROLL[s] * k)
            wrist = want + (j("hand") - know) @ self._turns(axis, np.array([ROLL[s]]))[0].T * HAND
            self.wrist[s] = wrist
            hand = lambda p, know=know, want=want, turn=turn: want + np.einsum("vij,vj->vi", turn(np.ones(len(p))), p - know) * HAND
            m["hand_" + s] = hand
            m["upperarm_" + s] = self._limb(j("shoulder"), j("elbow"), arm, at("forearm_" + s), LIMB)
            straight = self._limb(j("elbow"), j("hand"), at("forearm_" + s), wrist, LIMB)
            self.fore[s] = (j("elbow"), j("hand"))

            # The roll of the hand runs out towards the elbow, just as the weights share it out.
            def forearm(p, a=j("elbow"), b=j("hand"), axis=axis, turn=turn, straight=straight):
                t = (p - a) @ axis / np.linalg.norm(b - a)
                spun = a + (p - a) @ axis[:, None] * axis
                return straight(spun + np.einsum("vij,vj->vi", turn(self.share(t)), p - spun))

            m["forearm_" + s] = forearm
            for i in range(5):
                own = [j(f"finger-{i + 1}-{k}") for k in (1, 2, 3, 4)]
                ends = np.array([at(self._bone(i, k, s)) for k in range(3)])
                if i == 0:  # a thumb is too short to be stretched; it only comes most of the way
                    flesh = hand(np.array(own[:3]))
                    ends = flesh + 0.6 * (ends - flesh).mean(0)
                ends = list(ends)
                R = turn(np.ones(1))[0]
                ends.append(ends[2] + R @ (own[3] - own[2]) * HAND)
                for k in range(3):
                    m[self._bone(i, k, s)] = self._limb(own[k], own[k + 1], ends[k], ends[k + 1], HAND, R)
            hip, knee, foot = (at(n + s) for n in ("upperleg_", "lowerleg_", "foot_"))
            knee = knee + [0, 0.3, 0.2]
            m["upperleg_" + s] = self._limb(j("upper-leg"), j("knee"), hip - [0, 0.3, 0.75], knee, 1.02)
            m["lowerleg_" + s] = self._limb(j("knee"), j("ankle"), knee, foot + [0, 0, 1.25], 1.02)
            sole = lambda p, a=j("ankle"), foot=foot: (p - [*a[:2], FLOOR]) * FOOT + foot - [0, 0, SOLE]
            m["foot_" + s] = m["toe_" + s] = sole

    @staticmethod
    def share(t):
        """How much of the hand's turn the forearm's skin takes at this part of the way from elbow to wrist."""
        return np.interp(t, (0.30, 0.50, 0.70, 0.85, 1.0, 1.12, 1.25), (0, 0.05, 0.15, 0.28, 0.5, 0.8, 1))

    @staticmethod
    def _bone(finger, k, side):
        return CHAINS[finger][k] if side == "L" else mirrored(CHAINS[finger][k])

    @staticmethod
    def _turns(axis, degrees):
        r = np.radians(np.atleast_1d(degrees))[:, None, None]
        K = np.array([[0, -axis[2], axis[1]], [axis[2], 0, -axis[0]], [-axis[1], axis[0], 0]])
        return np.eye(3) + np.sin(r) * K + (1 - np.cos(r)) * (K @ K)

    @staticmethod
    def _limb(a, b, A, B, across, first=np.eye(3)):
        """From the segment a-b to the segment A-B: longer or shorter along it, `across` as thick."""
        u = b - a
        R = swing((first @ u)[None], (B - A)[None])[0] @ first
        along, k = unit(u), np.linalg.norm(B - A) / np.linalg.norm(u)

        def run(p):
            t = ((p - a) @ along)[:, None]
            return A + (t * k * along + (p - a - t * along) * across) @ R.T

        return run

    def world(self, q):
        return (q - [0, 0, self.low]) * self.scale + [0, BACK, FLOOR]

    def torso(self, p):
        q = p.copy()
        q[:, 2] = self.zmap(p[:, 2])
        return q

    def _pose(self, J):
        """The rig's joints turned to the body's stance, each bone about the joint it hangs on."""
        m, I = RIG.bind[:DONOR].copy(), RIG.index
        rest = RIG.bind
        kids = lambda i: [i] + [k for j, p in enumerate(RIG.parents[:DONOR]) if p == i for k in kids(j)]

        def turn(joint, R):
            o = m[I[joint], :3, 3].copy()
            for i in kids(I[joint]):
                m[i, :3, :3] = R @ m[i, :3, :3]
                m[i, :3, 3] = R @ (m[i, :3, 3] - o) + o

        def aim(joint, child, to, hinge=None, own=None):
            """Point a bone, and turn the axis its next joint bends about to where the body has it."""
            a, b = m[I[joint], :3, 3], m[I[child], :3, 3]
            turn(joint, swing((b - a)[None], to[None])[0])
            if hinge is not None:
                now, axis = m[I[joint], :3, :3] @ rest[I[joint], :3, :3].T @ own, unit(to)
                flat = lambda v: unit(v - axis * (v @ axis))
                now, then = flat(now), flat(hinge)
                turn(joint, rotation(axis, np.degrees(np.arctan2(np.cross(now, then) @ axis, now @ then))))

        for s, k in (("L", 1), ("R", -1)):
            j = lambda n: J[s.lower() + "-" + n]
            turn("shoulder_" + s, rotation((0, 1, 0), k * CLAVICLE))
            up, low, wrist = (rest[I[n + s], :3, 3] for n in ("upperarm_", "forearm_", "hand_"))
            own = unit(np.cross(low - up, wrist - low))
            upper, fore = j("elbow") - j("shoulder"), j("hand") - j("elbow")
            hinge = unit(np.cross(upper, fore))
            aim("upperarm_" + s, "forearm_" + s, upper, hinge, own)
            aim("forearm_" + s, "hand_" + s, fore, hinge, own)

            def frame(wrist, knuckles):
                x = unit(np.mean(knuckles, 0) - wrist)
                z = unit(np.cross(x, knuckles[3] - knuckles[0]))
                return np.stack([x, np.cross(z, x), z], 1)

            here = frame(m[I["hand_" + s], :3, 3], [m[I[self._bone(i, 0, s)], :3, 3] for i in (1, 2, 3, 4)])
            there = frame(j("hand"), [j(f"finger-{i}-1") for i in (2, 3, 4, 5)])
            turn("hand_" + s, self._turns(unit(fore), ROLL[s])[0] @ there @ here.T)
            R = self._turns(unit(fore), ROLL[s])[0]
            for i in range(5):
                own_ = [R @ j(f"finger-{i + 1}-{k}") for k in (1, 2, 3, 4)]
                for k in range(2):
                    aim(self._bone(i, k, s), self._bone(i, k + 1, s), own_[k + 1] - own_[k])
                last = self._bone(i, 2, s)  # has no child: goes on as the one before it does in the bind pose
                before = m[I[self._bone(i, 1, s)], :3, :3] @ rest[I[self._bone(i, 1, s)], :3, :3].T
                line = before @ unit(rest[I[last], :3, 3] - rest[I[self._bone(i, 1, s)], :3, 3])
                turn(last, swing(line[None], (own_[3] - own_[2])[None])[0])
            # Knees are where the body has them; the rig's feet hang on the floor, not on the shins, and point outwards.
            now, to = (q[1] - q[0] for q in ([m[I[n + s], :3, 3] for n in ("foot_", "toe_")], [j("ankle"), j("foot-1")]))
            turn("foot_" + s, rotation((0, 0, 1), np.degrees(np.arctan2(to[1], to[0]) - np.arctan2(now[1], now[0]))))
        return m

    def stand(self, points, w):
        """Source points with weights over the rig's donor joints -> in the pose, joint on joint."""
        p = self.world(upright(points))
        trunk = [RIG.index[n] for n in ("spine1", "spine2", "spine3", "spine4", "neck", "head")]
        out = self.torso(p) * w[:, trunk].sum(1, keepdims=True)
        for n, run in self.maps.items():
            k = w[:, RIG.index[n]]
            use = k > 0
            if use.any():
                out[use] += k[use, None] * run(p[use])
        return out

    def weights(self, points, w):
        """What the game skins with: the wrist's turn spread over the forearm, and the half-way joints at the bends."""
        p, w = self.world(upright(points)), w.copy()
        for s in "LR":
            fore, hand = RIG.index["forearm_" + s], RIG.index["hand_" + s]
            a, b = self.fore[s]
            t = (p - a) @ (b - a) / ((b - a) @ (b - a))
            both = w[:, fore] + w[:, hand]
            # past the thumb's root the palm is the hand's alone; before the elbow nothing is
            part = np.where(w[:, fore] + w[:, hand] > 0, self.share(t), 0)
            w[:, hand], w[:, fore] = both * part, both * (1 - part)
        return RIG.share(w[:, :DONOR])

    def rest(self, stood, bones, amounts):
        """Back to the bind pose, by the exact inverse of the skinning with these four quantised weights."""
        M = np.einsum("vk,vkij->vij", amounts / 255.0, self.skin[bones])
        R = np.linalg.inv(M)
        return np.einsum("vij,vj->vi", R[:, :3, :3], stood) + R[:, :3, 3]
