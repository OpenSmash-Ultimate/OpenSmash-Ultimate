"""Prepare Shaders starts the Direct3D 11 driver warm pass (ssbu --warm-shaders, tools/shader_aot.py start_driver_warm) at its
end when the game draws with Direct3D 11 - set so, or the last game fell back to it - instead of only when a game closes
(d3d11_first_warm). Never for a game that draws with Vulkan, never on Linux; SSBU_D3D11_FIRST_WARM=0: as before."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402

CLEAN = {"SSBU_RENDERER": "", "SSBU_DISPLAY": "", "SSBU_D3D11_FIRST_WARM": "", "SSBU_SHADER_WARM": ""}


def write(root, rel, text):
    p = os.path.join(root, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8") as f:
        f.write(text)


class FirstWarmTests(unittest.TestCase):
    def setUp(self):
        for p in (mock.patch.dict(os.environ, CLEAN), mock.patch.object(S, "LINUX", False), mock.patch.object(S, "HOST_LINUX", False)):
            p.start()
            self.addCleanup(p.stop)

    def why(self, display=None, log=None, prev=None, env=None):
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, env or {}):
            if display is not None:
                write(d, "config/display.ini", display)
            if log is not None:
                write(d, "build/play.log", log)
            if prev is not None:
                write(d, "build/play.prev.log", prev)
            return S.d3d11_first_warm(d)

    def test_set_to_direct3d11(self):
        self.assertIn("set to draw with Direct3D 11", self.why("renderer = direct3d11\n"))

    def test_auto_that_fell_back(self):
        log = "[gfx] renderer = auto: no Vulkan driver. Direct3D 11 draws\n[gfx] Direct3D 11 ready\n"
        self.assertIn("last game drew with Direct3D 11", self.why("renderer = auto\n", log=log))

    def test_the_previous_log_when_there_is_no_current_one(self):
        self.assertTrue(self.why("renderer = auto\n", prev="[gfx] Direct3D 11 ready\n"))

    def test_vulkan_never(self):
        self.assertEqual(self.why("renderer = auto\n", log="[gfx] renderer = auto: the Vulkan back end draws\n"), "")
        self.assertEqual(self.why("renderer = vulkan\n"), "")
        self.assertEqual(self.why("renderer = auto\n"), "")   # (a new install: no log yet)

    def test_switched_off(self):
        self.assertEqual(self.why("renderer = direct3d11\n", env={"SSBU_D3D11_FIRST_WARM": "0"}), "")

    def test_linux_never(self):
        with mock.patch.object(S, "HOST_LINUX", True):
            self.assertEqual(self.why("renderer = direct3d11\n"), "")


class PrepareSourceTests(unittest.TestCase):
    """prepare()'s Windows branch starts the pass through start_driver_warm (build\\ssbu.exe, the game's own path: AMD keys
    its cache by it; idle priority, no window, no wait), only when d3d11_first_warm gives a reason."""

    def test_the_windows_branch(self):
        src = (ROOT / "tools" / "shader_aot.py").read_text(encoding="utf-8")
        body = src[src.index("def prepare("):src.index("def main_files(")]
        i = body.index("elif not LINUX:")
        branch = body[i:i + 600]
        self.assertIn("d3d11_first_warm(tree)", branch)
        self.assertLess(branch.index("d3d11_first_warm"), branch.index("start_driver_warm(cache)"))
        warm = src[src.index("def start_driver_warm("):src.index("STOPPED = ")]
        self.assertIn('os.path.join(ROOT, "build", "ssbu.exe")', warm)
        self.assertIn("IDLE_PRIORITY_CLASS", warm)
        self.assertNotIn(".wait(", warm)


class WarmDeviceSourceTests(unittest.TestCase):
    """runtime/gpu_d3d11.c's Windows warm pass makes its devices as the game makes its own (SSBU_WARM_GAME_DEVICE, on
    unless 0): with PREVENT_INTERNAL_THREADING_OPTIMIZATIONS AMD's driver cached no vertex program the game could use."""

    def test_the_windows_warm_worker(self):
        src = (ROOT / "runtime" / "gpu_d3d11.c").read_text(encoding="utf-8")
        start = src.index("static DWORD WINAPI warm_worker")
        body = src[start:src.index("\n}\n", start)]
        self.assertIn('getenv("SSBU_WARM_GAME_DEVICE")', body)
        create = body.index("D3D11CreateDevice(")
        self.assertIn("flags | debug", body[create:create + 300])
        self.assertIn("D3D11_CREATE_DEVICE_BGRA_SUPPORT", body[:create])


if __name__ == "__main__":
    unittest.main()
