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


class DropUnusedTests(unittest.TestCase):
    def test_only_the_other_translations_spirv_goes(self):
        import tempfile
        exact = S.spirv_siblings("g1002.01100600")
        self.assertEqual(exact, {"g1002.01100600", "g1052.01100600"})
        with tempfile.TemporaryDirectory() as cache:
            names = ["g1002.01100600_ps_a.spv", "g1052.01100600_ps_a.spv", "g1002.01100600_ps_a.dxbc", "g1002.99999999_ps_a.spv",
                     "complete.txt"]
            for n in names:
                Path(cache, n).write_bytes(b"x" * 10)
            Path(cache, S.VULKAN_READY).write_text("spirv g1002.01100600\nspirv g1052.01100600\n", encoding="utf-8")
            files, size = S.drop_unused_translation(cache, "g1052.01100600", log=lambda _m: None)
            self.assertEqual((files, size), (1, 10))
            self.assertEqual(sorted(os.listdir(cache)), sorted(set(names) - {"g1002.01100600_ps_a.spv"} | {S.VULKAN_READY}))
            self.assertEqual(Path(cache, S.VULKAN_READY).read_text(encoding="utf-8"), "spirv g1052.01100600\n")

    def test_setting(self):
        import tempfile
        with mock.patch.dict(os.environ, {"SSBU_SHADER_DROP_UNUSED": "0"}):
            self.assertFalse(S.drop_unused_on("x"))
        with mock.patch.dict(os.environ, {"SSBU_SHADER_DROP_UNUSED": "1"}):
            self.assertTrue(S.drop_unused_on("x"))
        with mock.patch.dict(os.environ, {}):
            os.environ.pop("SSBU_SHADER_DROP_UNUSED", None)
            with tempfile.TemporaryDirectory() as d:
                self.assertTrue(S.drop_unused_on(d))   # (0.6.4: Save disk space on by default in a new install)
                os.makedirs(os.path.join(d, "config"))
                Path(d, "config", "save_disk.txt").write_text("off\n", encoding="utf-8")
                self.assertFalse(S.drop_unused_on(d))
                Path(d, "config", "save_disk.txt").write_text("on\n", encoding="utf-8")
                self.assertTrue(S.drop_unused_on(d))



if __name__ == "__main__":
    unittest.main()
