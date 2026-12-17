"""Check a real Stormkeep --camera-trace, including the frame before and after the eye crosses.

Run Godot with --headless --fixed-fps 144 --cvar sv_threaded 0 --cvar chase_active 0
--camera-trace tools/warpzone-stormkeep.json <trace.json>, then pass that file here.
"""
import argparse
import json
import math
from pathlib import Path


def verify(path, chase=False, images=None, turn=False):
    frames = json.loads(Path(path).read_text(encoding="utf-8"))["frames"]
    # Ignore the initial spawn and placement. Only count jumps between the two windows.
    a, b = (1216, 208, -8), (-592, 224, 40)
    crossings = [(i, start == a) for i in range(1, len(frames))
                 for start, end in ((a, b), (b, a))
                 if math.dist(frames[i-1]["physicsOrigin"], start) < 32
                 and math.dist(frames[i]["physicsOrigin"], end) < 32]
    if len(crossings) != 1:
        raise ValueError(f"Expected one crossing, got {crossings}")
    i, forward = crossings[0]
    # With chase_active the player and the eye cross on different ticks.
    # Locate each independently and check both sides of *both* crossings.
    eye = i
    if chase:
        eye_jumps = [j for j in range(i, len(frames))
                     if math.dist(frames[j-1]["viewOrigin"], frames[j]["viewOrigin"]) > 1000]
        if len(eye_jumps) != 1 or eye_jumps[0] <= i:
            raise ValueError(f"Expected one delayed chase crossing, got {eye_jumps}")
        eye = eye_jumps[0]
    before, after = frames[eye-1], frames[eye]
    incoming, outgoing = ((0, -1, 0), (-1, 0, 0)) if forward else ((1, 0, 0), (0, 1, 0))
    if i < 3 or eye + 5 >= len(frames):
        raise ValueError("Trace ends too close to the crossing")
    for j in range(i-3, eye+6):
        sample = frames[j]
        direction = incoming if j < i else outgoing
        values = sample["viewOrigin"] + sample["viewForward"] + sample["velocity"] + [sample["reconcileError"]]
        if not all(math.isfinite(x) for x in values):
            raise ValueError(f"Nonfinite camera or movement value at frame {j}")
        if turn:
            if not forward or chase:
                raise ValueError("Use the forward first-person turn scenario")
            # Unfold the quarter turn. The mouse input sweeps 165 degrees/sec
            # while the strafe holds a steady diagonal velocity.
            def yaw(k):
                x, y, _ = frames[k]["viewForward"]
                return math.degrees(math.atan2(y, x)) + (90 if k >= eye else 0)
            if j <= eye + 2 and abs(yaw(j) - yaw(j-1) - 165 / 72) > 0.1:
                raise ValueError(f"Turn stalled or jumped at frame {j}")
            vx, vy, _ = frames[i-3]["velocity"]
            if abs(math.hypot(vx, vy) - 360) > 5 or not (40 < vx < 100 and vy < 0):
                raise ValueError("Expected a running diagonal approach")
            direction = (vx/360, vy/360, 0) if j < i else (vy/360, -vx/360, 0)
        elif math.dist(sample["viewForward"], incoming if j < eye else outgoing) > 0.01:
            raise ValueError(f"Camera facing mismatch at frame {j}")
        if sample["reconcileError"] > 0.25:
            raise ValueError(f"Prediction correction at frame {j}: {sample['reconcileError']}")
        # A spawn up to a unit above the floor settles under normal gravity
        # after the crossing. Still reject any impulse at the portal itself.
        expected_velocity = [360 * x for x in direction]
        if j > i and not sample["onground"]:
            expected_velocity[2] = frames[j-1]["velocity"][2] - 800 * sample["dt"]
        if math.dist(sample["velocity"], expected_velocity) > 15:
            raise ValueError(f"Momentum mismatch at frame {j}")
    x, y, z = before["viewOrigin"]
    warped = ((y - 208 - 592, 224 - (x - 1216), z + 48) if forward else
              (1216 - (y - 224), 208 + x + 592, z - 48))
    expected = [p + after["dt"] * v for p, v in zip(warped, after["velocity"])]
    error = math.dist(expected, after["viewOrigin"])
    if error > 0.5:
        raise ValueError(f"Discontinuous eye at frame {eye}: {error:.3f} units")
    print(f"{path}  body {i}, eye {eye}, eye error {error:.4f} units, aim and momentum OK")
    if images:
        check_images(Path(images), eye, turn)


def check_images(folder, eye, turn=False):
    """Look for a single soft or blank frame in the static hallway above the weapon/HUD."""
    from PIL import Image, ImageChops, ImageStat

    scores, corner = [], []
    for j in range(eye-3, eye+4):
        with Image.open(folder / f"{j:04}.png") as image:
            w, h = image.size
            def region(left, top, right, bottom):
                return image.crop((round(w*left/1920), round(h*top/1080),
                                   round(w*right/1920), round(h*bottom/1080))).convert("L")
            if turn:
                crop = region(1030, 170, 1730, 590)
                corner.append(ImageStat.Stat(region(55, 170, 315, 550)).mean[0])
            else:
                crop = region(490, 200, 1420, 635)
        w, h = crop.size
        def contrast(dx, dy):
            left = crop.crop((0, 0, w-dx, h-dy))
            right = crop.crop((dx, dy, w, h))
            return ImageStat.Stat(ImageChops.difference(left, right)).mean[0]
        scores.append(contrast(1, 0) + contrast(0, 1))
    print("  hallway edge contrast:", " ".join(f"{v:.2f}" for v in scores))
    if turn:
        # The old plane-normal projection softened *several* successive
        # frames. Compare against the direct view, allowing one draw of lag.
        print("  return corner brightness:", " ".join(f"{v:.2f}" for v in corner))
        if min(scores[1:4]) < 0.7 * min(scores[-2:]):
            raise ValueError("Detail lost before the turn completed")
        if min(corner) < max(5, 0.5 * min(corner[0], corner[-1])):
            raise ValueError("Dark return window during turn")
    for k in range(1, len(scores)-1):
        if scores[k] < max(1, 0.7 * min(scores[k-1], scores[k+1])):
            raise ValueError(f"Hallway detail lost at capture {eye-3+k}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("traces", nargs="+")
    parser.add_argument("--turn", action="store_true", help="check warpzone-stormkeep-turn.json at 72 Hz")
    parser.add_argument("--chase", action="store_true", help="check the default chase_active 1 camera")
    parser.add_argument("--frames", help="directory of VORTEX_TRACE_FRAMES PNGs for a single trace")
    args = parser.parse_args()
    if args.frames and len(args.traces) != 1:
        parser.error("--frames needs a single trace")
    for filename in args.traces:
        verify(filename, args.chase, args.frames, args.turn)
