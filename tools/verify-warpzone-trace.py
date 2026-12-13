"""Check a real Stormkeep --camera-trace, including the frame before and after the eye crosses.

Run Godot with --headless --fixed-fps 144 --cvar sv_threaded 0 --cvar chase_active 0
--camera-trace tools/warpzone-stormkeep.json <trace.json>, then pass that file here.
"""
import json
import math
import sys
from pathlib import Path


def verify(path):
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
    before, after = frames[i-1], frames[i]
    incoming, outgoing = ((0, -1, 0), (-1, 0, 0)) if forward else ((1, 0, 0), (0, 1, 0))
    if i < 3 or i + 5 >= len(frames):
        raise ValueError("Trace ends too close to the crossing")
    for j in range(i-3, i+6):
        sample = frames[j]
        direction = incoming if j < i else outgoing
        values = sample["viewOrigin"] + sample["viewForward"] + sample["velocity"] + [sample["reconcileError"]]
        if not all(math.isfinite(x) for x in values):
            raise ValueError(f"Nonfinite camera or movement value at frame {j}")
        if math.dist(sample["viewForward"], direction) > 0.01:
            raise ValueError(f"Camera facing mismatch at frame {j}")
        if sample["reconcileError"] > 0.25:
            raise ValueError(f"Prediction correction at frame {j}: {sample['reconcileError']}")
        if math.dist(sample["velocity"], [360 * x for x in direction]) > 15:
            raise ValueError(f"Momentum mismatch at frame {j}")
    x, y, z = before["viewOrigin"]
    warped = ((y - 208 - 592, 224 - (x - 1216), z + 48) if forward else
              (1216 - (y - 224), 208 + x + 592, z - 48))
    expected = [p + after["dt"] * v for p, v in zip(warped, after["velocity"])]
    error = math.dist(expected, after["viewOrigin"])
    if error > 0.5:
        raise ValueError(f"Discontinuous eye at frame {i}: {error:.3f} units")
    print(f"{path}  frame {i}, eye error {error:.4f} units, aim and momentum OK")


if __name__ == "__main__":
    if not sys.argv[1:]:
        sys.exit("Pass at least one trace.json")
    for filename in sys.argv[1:]:
        verify(filename)
