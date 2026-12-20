"""On a PC whose display adapters are all AMD's, the launcher's Prepare Shaders makes the Vulkan translation an AMD
card's game reads (#353's exact-f32tof16 SPIR-V), not the plain one it never reads (tools/shader_aot.py amd_only_auto),
and the launcher counts that translation as prepared (LauncherForm.cs ShadersDone)."""
from pathlib import Path
import os
import sys
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402


class AmdAutoTests(unittest.TestCase):
    def setUp(self):
        self.env = mock.patch.dict(os.environ, {}, clear=False)
        self.env.start()
        os.environ.pop("SSBU_EXACT_F16", None)
        os.environ.pop("SSBU_SHADER_AMD_AUTO", None)

    def tearDown(self):
        self.env.stop()

    def test_all_amd(self):
        self.assertEqual(S.amd_only_auto(["1002"]), not S.LINUX)
        self.assertEqual(S.amd_only_auto(["1002", "1002"]), not S.LINUX)

    def test_another_vendor_or_unknown_keeps_the_plain_one(self):
        self.assertFalse(S.amd_only_auto(["1002", "10de"]))   # (an AMD APU beside an NVIDIA card)
        self.assertFalse(S.amd_only_auto(["8086"]))
        self.assertFalse(S.amd_only_auto([]))

    def test_by_hand_wins_and_the_switch(self):
        os.environ["SSBU_EXACT_F16"] = "0"
        self.assertFalse(S.amd_only_auto(["1002"]))
        del os.environ["SSBU_EXACT_F16"]
        os.environ["SSBU_SHADER_AMD_AUTO"] = "0"
        self.assertFalse(S.amd_only_auto(["1002"]))

    def test_the_launcher_counts_either_translation(self):
        cs = (ROOT / "OpenSmash.Launcher" / "LauncherForm.cs").read_text(encoding="utf-8-sig")
        self.assertIn("SHADER_CACHE_SPV_EXACT_F16", cs)
        self.assertIn("!text.Contains(want) && !text.Contains(wantExact)", cs)
        header = (ROOT / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")
        self.assertIn("#define SHADER_CACHE_SPV_EXACT_F16 ", header)


if __name__ == "__main__":
    unittest.main()
