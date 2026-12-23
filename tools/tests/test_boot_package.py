"""Check the release package before starting the game."""
import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location("boot", Path(__file__).resolve().parents[1] / "boot-package.py")
boot = importlib.util.module_from_spec(spec)
spec.loader.exec_module(boot)


class BootPackageTests(unittest.TestCase):
    @patch.object(boot.platform, "system", return_value="Linux")
    def test_native_image_is_required_only_for_composite_servers(self, _system):
        with tempfile.TemporaryDirectory() as work:
            program = Path(work) / "VortexArena.x86_64"
            folder = program.parent / "data_VortexArena_linuxbsd_x86_64"
            folder.mkdir()
            (folder / "VortexArena.dll").touch()
            (folder / "libhostfxr.so").touch()
            server = folder / "VortexArena.Server.dll"
            image = folder / "VortexArena.r2r.dll"

            with self.assertRaisesRegex(SystemExit, "VortexArena.Server.dll is missing"):
                boot.check_dotnet(program)
            server.write_bytes(b"standalone")
            boot.check_dotnet(program)
            server.write_bytes(b"component\0VortexArena.r2r.dll\0")
            with self.assertRaisesRegex(SystemExit, "VortexArena.r2r.dll is missing"):
                boot.check_dotnet(program)
            image.touch()
            with self.assertRaisesRegex(SystemExit, "missing or empty"):
                boot.check_dotnet(program)
            image.write_bytes(b"image")
            boot.check_dotnet(program)
