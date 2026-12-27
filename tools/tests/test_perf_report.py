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

    def test_gpu_telemetry_parse_report_and_clock_diff_warning(self):
        with tempfile.TemporaryDirectory() as folder:
            base_dir = Path(folder)
            log = base_dir / "session.log"
            log.write_text("")
            log.with_suffix(".csv").write_text("frame,time_s,ms,proc_ms,rcpu_ms,gpu_ms,rest_ms,late_ms\n1,0.1,5.0,1.0,0.5,0.8,3.5,2.0\n")
            gpu_low = base_dir / "gpu_low.csv"
            gpu_low.write_text("870, 2100, P5, 22\n910, 2100, P5, 24\n890, 2100, P5, 21\n")
            gpu_hi = base_dir / "gpu_hi.csv"
            gpu_hi.write_text("1840, 2100, P2, 48\n1850, 2100, P2, 52\n1830, 2100, P2, 45\n")

            a = report["analyze"](str(log), 20.0, gpu_low)
            b = report["analyze"](str(log), 20.0, gpu_hi)
            self.assertAlmostEqual(a["gpu_telemetry"]["avg_clk_mhz"], 890.0, places=1)
            self.assertEqual(a["gpu_telemetry"]["pstates"], {"P5": 3})
            self.assertIn("gpu clocks: avg 890 MHz", report["fmt_report"](a))
            diff = report["fmt_diff"](a, b)
            self.assertIn("GPU CLOCKS DIFFER (890 vs 1840 MHz", diff)
            self.assertIn("gpu avg MHz", diff)

            # Symmetric >20% threshold (e.g. 1220 vs 1000 MHz = 1.22x > 1.20x must also warn).
            a_fast = dict(a, gpu_telemetry={"avg_clk_mhz": 1220.0})
            b_ref  = dict(b, gpu_telemetry={"avg_clk_mhz": 1000.0})
            self.assertIn("GPU CLOCKS DIFFER (1220 vs 1000 MHz", report["fmt_diff"](a_fast, b_ref))

            # Non-finite values (NaN / Inf) in nvidia-smi CSV must be skipped cleanly and never break JSON.
            bad_csv = base_dir / "gpu_nan.csv"
            bad_csv.write_text("NaN, 2100, P0, 50\ninf, 2100, P0, 50\n900, 2100, P3, 35\n", encoding="utf-8")
            clean = report["parse_gpu_telemetry"](bad_csv)
            self.assertIsNotNone(clean)
            self.assertEqual(clean["samples"], 1)
            self.assertAlmostEqual(clean["avg_clk_mhz"], 900.0)
            import json as _json
            _json.dumps(clean, allow_nan=False)
