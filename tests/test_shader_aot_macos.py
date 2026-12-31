"""macOS draws with Metal: tools/shader_aot.py prepares nothing of the other systems' there and never builds its tool (it
used to fall into the Windows branch and look for clang-cl, and the Mac setup stopped at 99%). Metal's own: test_mac_shader_state.py."""
from pathlib import Path
import sys
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402


class MacosSkips(unittest.TestCase):
    def test_main_ends_with_zero_and_builds_nothing(self):
        with mock.patch.object(S, "MACOS", True), mock.patch.object(sys, "argv", ["shader_aot.py", "--early", "--priority", "low"]), \
                mock.patch.object(S, "build_tool", side_effect=AssertionError("built the tool")), \
                mock.patch.object(S, "prepare", side_effect=AssertionError("prepared")), \
                mock.patch.object(S.subprocess, "run", side_effect=AssertionError("ran a compiler")):
            self.assertEqual(S.main(), 0)


if __name__ == "__main__":
    unittest.main()
