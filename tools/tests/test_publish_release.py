"""publish-release.py against a pretend GitHub that keeps its releases in memory."""
import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location("publish_release", Path(__file__).parents[1] / "publish-release.py")
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)


class FakeGitHub:
    def __init__(self):
        self.releases = {}   # tag -> {file name: checksum}
        self.drafts = set()
        self.calls = []
        self.fail_on = None  # a file name whose upload fails

    def __call__(self, *args):
        verb, rest = args[1], list(args[2:])
        self.calls.append(args)
        if verb == "list":
            return json.dumps([{"tagName": t, "isDraft": t in self.drafts} for t in self.releases])
        tag = rest[0]
        if verb == "view":
            return json.dumps({"assets": [{"name": n, "digest": d} for n, d in self.releases[tag].items()]})
        files = [Path(a) for a in rest[1:rest.index("--repo")]]
        if verb == "create":
            assert tag not in self.releases, "gh refuses a second release for one tag"
            self.releases[tag] = {}
        for f in files:
            if f.name == self.fail_on:
                raise subprocess.CalledProcessError(1, "gh")
            assert "--clobber" in args or f.name not in self.releases[tag], "gh refuses to replace a file"
            self.releases[tag][f.name] = tool.sha256(f)
        return ""


class PublishReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.dir = Path(temp.name)
        self.github = FakeGitHub()
        self.write(**{"game-linux.zip": "linux", "game-windows.zip": "windows",
                      "latest.json": "two platforms", "latest.json.minisig": "signature of two"})

    def write(self, **files):
        for name, text in files.items():
            (self.dir / name).write_text(text)

    def publish(self, tag="v1.0.0"):
        argv = ["publish-release.py", "--tag", tag, "--repo", "o/r", "--dir", str(self.dir),
                "--title", "t", "--notes-file", "n"]
        with patch.object(tool, "gh", self.github), patch("sys.argv", argv):
            tool.main()

    def ours(self):
        return {p.name: tool.sha256(p) for p in self.dir.iterdir()}

    def uploads(self):
        return [c for c in self.github.calls if c[1] in ("create", "upload")]

    def test_first_run_creates_the_release(self):
        self.publish()
        self.assertEqual(self.github.releases["v1.0.0"], self.ours())
        self.assertNotIn("--prerelease", self.uploads()[0])

    def test_a_version_with_a_suffix_is_a_prerelease(self):
        self.publish("v1.0.0-alpha")
        self.assertIn("--prerelease", self.uploads()[0])

    def test_a_late_macos_zip_is_added_before_the_new_latest_json(self):
        self.publish()
        self.github.calls.clear()
        self.write(**{"game-macos.zip": "mac", "latest.json": "three", "latest.json.minisig": "signature of three"})
        self.publish()
        self.assertEqual(self.github.releases["v1.0.0"], self.ours())
        first, second = self.uploads()
        self.assertEqual([Path(a).name for a in first if a.endswith(".zip")], ["game-macos.zip"])
        self.assertNotIn("--clobber", first)
        self.assertFalse([a for a in second if a.endswith(".zip")])

    def test_running_again_changes_nothing(self):
        self.publish()
        self.github.calls.clear()
        self.publish()
        self.assertEqual(self.uploads(), [])

    def test_a_different_build_of_the_same_version_is_refused(self):
        self.publish()
        before = dict(self.github.releases["v1.0.0"])
        self.write(**{"game-linux.zip": "another linux build", "game-macos.zip": "mac"})
        with self.assertRaises(SystemExit):
            self.publish()
        self.assertEqual(self.github.releases["v1.0.0"], before)

    def test_a_build_without_a_published_zip_is_refused(self):
        self.write(**{"game-macos.zip": "mac"})
        self.publish()
        before = dict(self.github.releases["v1.0.0"])
        (self.dir / "game-macos.zip").unlink()
        with self.assertRaises(SystemExit):
            self.publish()
        self.assertEqual(self.github.releases["v1.0.0"], before)

    def test_a_run_that_broke_off_halfway_is_finished_by_the_next(self):
        self.publish()
        self.write(**{"game-macos.zip": "mac", "latest.json": "three", "latest.json.minisig": "signature of three"})
        self.github.fail_on = "latest.json"
        with self.assertRaises(subprocess.CalledProcessError):
            self.publish()
        self.github.fail_on = None
        self.publish()
        self.assertEqual(self.github.releases["v1.0.0"], self.ours())


if __name__ == "__main__":
    unittest.main()
