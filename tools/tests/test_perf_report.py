"""Frame attribution for the first bot spawn in release captures."""
from pathlib import Path
import runpy
import tempfile
import unittest


report = runpy.run_path(str(Path(__file__).resolve().parents[1] / "perf-report.py"))


class SpawnReportTests(unittest.TestCase):
    def test_only_builds_from_first_spawn_even_below_hitch_threshold(self):
        with tempfile.TemporaryDirectory() as folder:
            log = Path(folder) / "session.log"
            log.with_suffix(".csv").write_text(
                "frame,ms,late_ms,bot_spawn_ms,stream_build_ms\n"
                "20,12,0,0,1\n21,13,0,2,0.6\n22,12,0,1,1\n")
            log.write_text(
                "(t=1.2) [frameprofile] frame=20 stream: previous built (1.000ms)\n"
                "(t=1.2) [frameprofile] frame=21 stream: player model (skin 0) built (0.301ms)\n"
                "(t=1.2) [frameprofile] frame=21 stream: tex glow built (0.200ms)\n"
                "(t=1.2) [frameprofile] frame=22 stream: next built (1.000ms)\n")
            data = report["analyze"](str(log))
            self.assertEqual(data["first_bot_spawn"], {"frame": 21, "ms": 13, "stream_build_ms": 0.6})
            self.assertEqual(data["logdata"]["spawn_builds"], [
                {"asset": "player model (skin 0)", "ms": 0.301}, {"asset": "tex glow", "ms": 0.2}])
            self.assertIn("0.301ms  player model (skin 0)", report["fmt_report"](data))

    def test_capture_without_spawn_columns(self):
        with tempfile.TemporaryDirectory() as folder:
            log = Path(folder) / "session.log"
            log.write_text("")
            log.with_suffix(".csv").write_text("frame,ms,late_ms\n1,10,0\n")
            data = report["analyze"](str(log))
            self.assertNotIn("first_bot_spawn", data)
            self.assertNotIn("first bot spawn", report["fmt_report"](data))
