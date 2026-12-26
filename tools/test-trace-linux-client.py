#!/usr/bin/env python3
"""Exercise Linux launch tracing without a display or a game installation."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile


def main():
    tracer = Path(__file__).resolve().with_name("trace-linux-client.py")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        # A disposable stand-in speaks just the -displayfd handshake. The
        # client creates a marker when the test needs a mid-run display loss.
        display = root / "Xvfb"
        display.write_text("""#!/usr/bin/env python3
from pathlib import Path
import time
print(57, flush=True)
while not Path("disconnect").exists():
    time.sleep(.01)
raise SystemExit(4)
""")
        display.chmod(0o700)

        def trial(name, script, expected, timeout=8):
            result = subprocess.run(
                [sys.executable, str(tracer), "--out", name, "--timeout", str(timeout),
                 "--", sys.executable, "-c", script], cwd=root, capture_output=True,
                env=dict(os.environ, PATH=tmp + os.pathsep + os.environ["PATH"]), timeout=16)
            assert result.returncode == expected, (name, result)
            rows = [json.loads(line) for line in (root / name / "events.jsonl").read_text().splitlines()]
            assert rows[1]["display"] == ":57"
            assert rows[-1]["event"] == "display-exit"
            assert all(x["elapsed_ms"] <= y["elapsed_ms"] for x, y in zip(rows, rows[1:]))
            return {row["event"]: row for row in rows}

        events = trial("normal", """
import os, pathlib, sys
assert os.environ["DISPLAY"] == ":57"
assert pathlib.Path(os.environ["XAUTHORITY"]).stat().st_mode & 0o077 == 0
print("timing")
print("lifecycle", file=sys.stderr)
""", 0)
        assert (root / "normal/client.log").read_text().strip() == "timing"
        assert (root / "normal/client.stderr.log").read_text().strip() == "lifecycle"
        assert events["client-exit"]["code"] == 0 and "display-stop-request" in events
        events = trial("failure", "raise SystemExit(7)", 7)
        assert events["client-exit"]["code"] == 7 and "display-lost" not in events
        assert trial("failure", "pass", 2) == events  # refuse to overwrite the first failure
        events = trial("deadline", "import time; time.sleep(30)", 124, timeout=1)
        assert events["client-timeout"]["display_alive"] and "client-stop-request" in events
        events = trial("loss", "import pathlib,time; pathlib.Path('disconnect').touch(); time.sleep(30)", 125)
        assert events["display-lost"]["client_running"] and events["display-exit"]["code"] == 4
        print("Client, watchdog, display and trace retention checks passed")


if __name__ == "__main__":
    main()
