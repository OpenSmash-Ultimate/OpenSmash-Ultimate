"""macOS draws with Metal: tools/shader_aot.py prepares there too - the tool translates to the
renderer's MSL, writes the .metal files its prewarm reads and compiles each with Metal (which fills
Metal's own system cache; before it ended with 'nothing to prepare' before building anything)."""
from pathlib import Path
import sys
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402


class MacosPrepares(unittest.TestCase):
    def test_main_prepares_on_macos(self):
        lock = mock.MagicMock()
        lock.wait.return_value = True
        with mock.patch.object(S, "MACOS", True), mock.patch.object(sys, "argv", ["shader_aot.py"]), \
                mock.patch.object(S, "apply_priority", return_value={}), \
                mock.patch.object(S, "PrepareLock", return_value=lock), \
                mock.patch.object(S, "prepare", return_value=0) as prep:
            self.assertEqual(S.main(), 0)
            prep.assert_called_once()

    def test_cache_files_are_metal_on_macos(self):
        key = S.Key("ps", "0123456789abcdef", "0000003f", 0)
        with mock.patch.object(S, "MACOS", True):
            name = S.cache_file_name(key, 1003)
            self.assertEqual(name, "m1003_ps_0123456789abcdef_0000003f_0000000000000000.metal")
            self.assertEqual(S.parse_cache_file_name(name, 1003), key.key)
            self.assertEqual(S.marker_text(10, None, 1003), "version 10\nmsl v1003\n")

    def test_setup_still_skips_the_launcher_step_on_macos(self):
        src = (ROOT / "OpenSmash.Avalonia" / "MainWindow.cs").read_text(encoding="utf-8")
        self.assertIn("p.Platform!=DesktopPlatform.Windows&&p.Platform!=DesktopPlatform.MacOS", src)


if __name__ == "__main__":
    unittest.main()
