"""On a PC whose display adapters are all AMD's, the launcher's Prepare Shaders makes the Vulkan translation an AMD
card's game reads (#353's exact-f32tof16 SPIR-V), not the plain one it never reads (tools/shader_aot.py amd_only_auto),
and what says whether the shaders are prepared looks at that translation (shader_aot.py --state, which both launchers ask)."""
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

    @unittest.skipUnless(sys.platform.startswith("linux"), "reads /sys/class/drm")
    def test_an_intel_processors_own_graphics_beside_another_card(self):
        import tempfile

        def cards(*those):   # ((PCI address, vendor), ...)
            with tempfile.TemporaryDirectory() as folder:
                for i, (address, vendor) in enumerate(those):
                    device = Path(folder, "pci", address)
                    device.mkdir(parents=True)
                    (device / "vendor").write_text(f"0x{vendor}\n")
                    Path(folder, "drm", f"card{i}").mkdir(parents=True)
                    Path(folder, "drm", f"card{i}", "device").symlink_to(device)
                return S.display_vendors(os.path.join(folder, "drm"))
        intel = ("0000:00:02.0", "8086")
        self.assertEqual(cards(intel), ["8086"])
        self.assertEqual(cards(intel, ("0000:03:00.0", "1002")), ["1002"])   # (the game draws with the AMD card)
        self.assertEqual(cards(intel, ("0000:01:00.0", "10de")), ["10de"])
        self.assertEqual(cards(("0000:03:00.0", "8086"), ("0000:0c:00.0", "1002")), ["8086", "1002"])   # (a separate Intel card)
        self.assertEqual(cards(("0000:01:00.0", "10de"), ("0000:06:00.0", "1002")), ["10de", "1002"])

    def test_by_hand_wins_and_the_switch(self):
        os.environ["SSBU_EXACT_F16"] = "0"
        self.assertFalse(S.amd_only_auto(["1002"]))
        del os.environ["SSBU_EXACT_F16"]
        os.environ["SSBU_SHADER_AMD_AUTO"] = "0"
        self.assertFalse(S.amd_only_auto(["1002"]))

    def test_prepared_is_asked_of_the_translation_the_card_reads(self):
        import tempfile
        with tempfile.TemporaryDirectory() as cache:
            exact = lambda *makers: S.state_parts(str(ROOT), cache, [(m + ":0001", "1.0") for m in makers])["files"][2]
            self.assertEqual(exact("1002"), not S.LINUX)
            self.assertFalse(exact("10de"))
            self.assertFalse(exact("1002", "10de"))
        header = (ROOT / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")
        self.assertIn("#define SHADER_CACHE_SPV_EXACT_F16 ", header)


class DropUnusedTests(unittest.TestCase):
    def test_only_the_other_translations_spirv_goes(self):
        import tempfile
        expected = int(S.SPV_VERSION.search((ROOT / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")).group(1)) + 1000
        plain, amd = f"g{expected}.01100600", f"g{expected + 50}.01100600"
        exact = S.spirv_siblings(plain)
        self.assertEqual(exact, {plain, amd})
        with tempfile.TemporaryDirectory() as cache:
            names = [f"{plain}_ps_a.spv", f"{amd}_ps_a.spv", f"{plain}_ps_a.dxbc", plain[:6] + "99999999_ps_a.spv",
                     "complete.txt"]
            for n in names:
                Path(cache, n).write_bytes(b"x" * 10)
            Path(cache, S.VULKAN_READY).write_text(f"spirv {plain}\nspirv {amd}\n", encoding="utf-8")
            files, size = S.drop_unused_translation(cache, amd, log=lambda _m: None)
            self.assertEqual((files, size), (1, 10))
            self.assertEqual(sorted(os.listdir(cache)), sorted(set(names) - {f"{plain}_ps_a.spv"} | {S.VULKAN_READY}))
            self.assertEqual(Path(cache, S.VULKAN_READY).read_text(encoding="utf-8"), f"spirv {amd}\n")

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



class DxbcSkipTests(unittest.TestCase):
    """0.6.4: Prepare Shaders leaves Direct3D 11's pass out on a PC that draws with Vulkan (shader_aot.dxbc_skip)."""

    def run_skip(self, files=None, env=None, linux=False):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            cache = os.path.join(d, "dump", "shadercache")
            os.makedirs(cache)
            os.makedirs(os.path.join(d, "build"))
            os.makedirs(os.path.join(d, "config"))
            for name, text in (files or {}).items():
                Path(d, name).write_text(text, encoding="utf-8")
            with mock.patch.dict(os.environ, env or {}), mock.patch.object(S, "LINUX", linux), mock.patch.object(S, "HOST_LINUX", linux):
                for k in ("SSBU_SHADER_DXBC", "SSBU_RENDERER", "SSBU_DISPLAY"):
                    if k not in (env or {}):
                        os.environ.pop(k, None)
                return S.dxbc_skip(cache, d)

    def test_left_out_on_a_vulkan_pc(self):
        self.assertTrue(self.run_skip())
        self.assertTrue(self.run_skip({"config/display.ini": "renderer = vulkan\n", "build/play.log": "[gfx] Vulkan ready\n"}))

    def test_made_when_the_game_draws_with_direct3d11(self):
        self.assertEqual(self.run_skip({"config/display.ini": "renderer = direct3d11\n"}), "")
        self.assertEqual(self.run_skip({"build/play.log": "x\n[gfx] Direct3D 11 ready\n"}), "")
        self.assertEqual(self.run_skip({"dump/shadercache/vulkan_auto_trial2.txt": "strikes 2\n"}), "")
        self.assertTrue(self.run_skip({"dump/shadercache/vulkan_auto_trial2.txt": "strikes 1\n"}))   # (one strike: still Vulkan)

    def test_left_out_where_the_next_game_tries_vulkan_once_more(self):
        old, new = "dump/shadercache/vulkan_auto_trial.txt", "dump/shadercache/vulkan_auto_trial2.txt"
        by_count = ("[gfx] renderer = auto: the Vulkan renderer stopped before showing its first 600 frames the last 2 times (x): "
                    "Direct3D 11. Direct3D 11 draws\n[gfx] Direct3D 11 ready\n")
        self.assertIn(S.TRIAL_SAID.decode(), (ROOT / "runtime" / "gpu_vk.c").read_text(encoding="utf-8"))
        self.assertTrue(self.run_skip({old: "strikes 2\n", "build/play.log": by_count}))
        self.assertEqual(self.run_skip({old: "strikes 2\n", "build/play.log": "[gfx] Direct3D 11 ready\n"}), "")   # (for another reason)
        self.assertEqual(self.run_skip({old: "strikes 2\n", "build/play.log": by_count, "config/display.ini": "renderer = direct3d11\n"}), "")
        self.assertEqual(self.run_skip({new: "strikes 2\n", "build/play.log": by_count}), "")   # (tried again, and stopped early again)

    def test_the_switch(self):
        self.assertEqual(self.run_skip(env={"SSBU_SHADER_DXBC": "1"}), "")
        self.assertTrue(self.run_skip({"config/display.ini": "renderer = direct3d11\n"}, env={"SSBU_SHADER_DXBC": "0"}))
        self.assertEqual(self.run_skip(linux=True), "")   # (Linux drawing with DXVK: vkd3d-shader's own pass)

    def test_the_marker_leaves_dxbc_out(self):
        self.assertNotIn("dxbc", S.marker_text(10, "g1052.01100600", None))
        self.assertIn("spirv g1052.01100600", S.marker_text(10, "g1052.01100600", None))

    def test_the_launcher_and_the_file_check_read_the_same_signs(self):
        core = (ROOT / "OpenSmash.Core" / "ShaderParts.cs").read_text(encoding="utf-8")
        self.assertIn("[gfx] Direct3D 11 ready", core)
        for sign in (S.TRIAL_FILE, S.TRIAL_OLD, S.TRIAL_SAID.decode()):
            self.assertIn(f'"{sign}"', core)
        launcher = (ROOT / "OpenSmash.Launcher" / "LauncherForm.cs").read_text(encoding="utf-8")
        self.assertIn("ShaderGate", launcher)   # (it asks shader_aot.py --state, which has the rule from dxbc_skip)

    @unittest.skipIf(S.HOST_LINUX, "Windows' renderers")
    def test_what_draws_is_part_of_what_was_prepared(self):
        import tempfile
        with tempfile.TemporaryDirectory() as cache:
            for why, draws in (("Vulkan draws", "vulkan"), ("", "direct3d11")):
                with mock.patch.object(S, "dxbc_skip", return_value=why), mock.patch.object(S, "dxvk_draws", return_value=False):
                    self.assertEqual(S.state_parts(str(ROOT), cache, [("1002:0001", "1.0")])["draws"], draws)


if __name__ == "__main__":
    unittest.main()
