"""Exercise the camera and release-profile validation with small, isolated files."""

from base64 import b64decode
from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import tempfile
import unittest


def load(name):
    spec = spec_from_file_location(name, Path(__file__).resolve().parents[1] / (name + ".py"))
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


review = load("decor-review")
perf = load("decor-perf")
report = load("perf-report")


class DecorationTools(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_survey_requires_same_cameras_and_recipe_as_the_audit(self):
        view = dict(kind="room", source="room 2", eye=[1, 2, 3], target=[80, 2, 3])
        solution = dict(theme="hive", pieces=67, views=[view])
        row = dict(name="test", faces=41, solution=solution, issues=[])
        audit = self.root / "audit.json"
        audit.write_text(json.dumps(dict(schema=1, errors=[], maps=[row])))
        shot = dict(name="test", faces=41, spawn=0, variant="hive", seed=47, **solution)
        manifest = self.root / "decor-cycle.json"
        for stem in ("labels", "hive", "hive-room"):
            (self.root / f"cycle-test-{stem}.png").write_bytes(b64decode(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
        manifest.write_text(json.dumps([shot]))
        self.assertIn("room", review.collect(audit, self.root, require_survey=True)[0]["views"])
        retakes = self.root / "decor-cycle-partial.json"
        manifest.write_text(json.dumps([dict(shot, views=[])]))
        retakes.write_text(json.dumps([shot]))
        self.assertIn("room", review.collect(audit, self.root, require_survey=True, retakes=True)[0]["views"])
        for invalid in ([dict(shot, spawn=1)], [dict(shot, name="other")], [shot, shot]):
            retakes.write_text(json.dumps(invalid))
            with self.assertRaises(ValueError):
                review.collect(audit, self.root, require_survey=True, retakes=True)
        for change in (dict(seed=48), dict(pieces=68), dict(views=[]),
                       dict(views=[dict(view, target=[81, 2, 3])])):
            manifest.write_text(json.dumps([dict(shot, **change)]))
            with self.assertRaises(ValueError):
                review.collect(audit, self.root, require_survey=True)

    def test_profile_reads_current_report_and_rejects_invalid_runs(self):
        log = self.root / "session-test.log"
        log.write_text("env: godot-context=release csharp=Release(optimized)\n")
        log.with_suffix(".csv").write_text("time_s,ms,late_ms,draw_calls,gpu_ms\n" +
                                          "".join(f"{i / 100},10,0,500,4\n" for i in range(4000)))
        capture = self.root / "run.json"
        data = report.analyze(str(log))
        capture.write_text(json.dumps(data))
        measured = perf.metrics(capture)
        self.assertEqual((measured["frames"], measured["avg_fps"], measured["draws_p50"]), (2000, 100, 500))
        self.assertAlmostEqual(measured["util_gpu_busy"], .4)
        for change in (dict(logdata={}), dict(logdata=dict(data["logdata"], debug_build=True)),
                       dict(postload_secs=2), dict(postload=dict(data["postload"], draws_p50=0)),
                       dict(postload=dict(data["postload"], frames=100))):
            capture.write_text(json.dumps(dict(data, **change)))
            with self.assertRaises(ValueError):
                perf.metrics(capture)


if __name__ == "__main__":
    unittest.main()
