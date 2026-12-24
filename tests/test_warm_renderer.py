"""#665: Prepare Shaders' windowless warm start (tools/shader_aot.py pipeline_warm) is made only for a game that may
draw with Vulkan, and such a start ends at once when it draws with Direct3D 11 and opens no controller
(runtime/gpu_backend.c, runtime/hle_pad.c). SSBU_WARM_STRICT=0: as v0.5.4."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402

CLEAN = {"SSBU_RENDERER": "", "SSBU_DISPLAY": "", "SSBU_WARM_STRICT": "", "SSBU_SHADER_WARM": "", "SSBU_AOT_BY_GAME": "", "SSBU_VK_REST_OUTSIDE": ""}


def display_ini(root, text, folder="config"):
    d = os.path.join(root, folder) if folder else root
    os.makedirs(d, exist_ok=True)
    with open(os.path.join(d, "display.ini"), "w", encoding="utf-8") as f:
        f.write(text)


class RendererTests(unittest.TestCase):
    def setUp(self):
        p = mock.patch.dict(os.environ, CLEAN)
        p.start()
        self.addCleanup(p.stop)
        p = mock.patch.object(S, "LINUX", False)
        p.start()
        self.addCleanup(p.stop)

    def check(self, text, want, folder="config"):
        with tempfile.TemporaryDirectory() as d:
            display_ini(d, text, folder)
            self.assertIs(S.renderer_is_d3d11(d), want, text)

    def test_direct3d11_names(self):
        for name in ("direct3d11", "Direct3D11", "direct3d", "dx11"):
            self.check("; comment\nrenderer = %s\n" % name, True)

    def test_auto_vulkan_and_the_old_d3d11_spelling_may_draw_with_vulkan(self):
        for name in ("auto", "vulkan", "d3d11", "", "nonsense"):
            self.check("renderer = %s\n" % name, False)

    def test_renderer_menu_stands_under_the_old_spelling(self):
        self.check("renderer = d3d11\nrenderer_menu = direct3d11\n", True)
        self.check("renderer = d3d11\nrenderer_menu = vulkan\n", False)
        self.check("renderer = vulkan\nrenderer_menu = direct3d11\n", False)

    def test_the_ports_own_display_ini_before_config(self):
        self.check("renderer = direct3d11\n", True, folder="")

    def test_no_file(self):
        with tempfile.TemporaryDirectory() as d:
            self.assertFalse(S.renderer_is_d3d11(d))

    def test_ssbu_renderer_wins(self):
        with tempfile.TemporaryDirectory() as d:
            display_ini(d, "renderer = vulkan\n")
            with mock.patch.dict(os.environ, {"SSBU_RENDERER": "direct3d11"}):
                self.assertTrue(S.renderer_is_d3d11(d))
            display_ini(d, "renderer = direct3d11\n")
            with mock.patch.dict(os.environ, {"SSBU_RENDERER": "auto"}):
                self.assertFalse(S.renderer_is_d3d11(d))

    def test_linux_reads_it_too(self):
        """direct3d11 is DXVK there; dxvk, every older display.ini's default, is auto."""
        self.check("renderer = dxvk\n", False)
        with tempfile.TemporaryDirectory() as d, mock.patch.object(S, "HOST_LINUX", True):
            display_ini(d, "renderer = direct3d11\n")
            self.assertTrue(S.dxvk_draws(os.path.join(d, "dump", "shadercache"), d))


class WarmTests(unittest.TestCase):
    def setUp(self):
        p = mock.patch.dict(os.environ, CLEAN)
        p.start()
        self.addCleanup(p.stop)

    def warm(self, d3d11, env=None):
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, env or {}), mock.patch.object(S, "LINUX", False), \
                mock.patch.object(S, "renderer_is_d3d11", return_value=d3d11), mock.patch.object(S, "game_running", return_value=False), \
                mock.patch.object(S.subprocess, "Popen", side_effect=OSError("not started in a test")) as popen, \
                mock.patch("builtins.print"):
            self.assertFalse(S.pipeline_warm(d, game=__file__))
            return popen

    def test_a_game_set_to_direct3d11_never_starts_the_windowless_game(self):
        self.warm(True).assert_not_called()

    def test_a_game_that_may_draw_with_vulkan_starts_it(self):
        self.warm(False).assert_called_once()

    def test_done_for_a_path_and_a_version_of_the_shaders(self):
        """An update that made other shaders (AMD cards, 0.6.4) kept the marker of the version before: no pipelines were made."""
        def starts(marker, spirv):
            with tempfile.TemporaryDirectory() as d, mock.patch.object(S, "LINUX", False), mock.patch.object(S, "SPIRV", spirv), \
                    mock.patch.object(S, "renderer_is_d3d11", return_value=False), mock.patch.object(S, "game_running", return_value=False), \
                    mock.patch.object(S.subprocess, "Popen", side_effect=OSError("not started in a test")) as popen, \
                    mock.patch.object(S, "state_parts", return_value={"list": "a"}), mock.patch("builtins.print"):
                with open(os.path.join(d, S.PIPELINE_DONE), "w", encoding="utf-8", newline="\n") as f:
                    f.write(marker)
                self.assertEqual(S.pipeline_warm(d, game=__file__), not popen.called)
                return popen.called
        path = os.path.normcase(os.path.abspath(__file__)) + "\n"
        made_for = f"for {S.R.key_of({'list': 'a'})}\n"
        self.assertFalse(starts(path + "spirv g1053.01100600\n" + made_for, "g1053.01100600"))
        self.assertTrue(starts(path + "spirv g1053.01100600\n" + f"for {S.R.key_of({'list': 'b'})}\n", "g1053.01100600"))   # (a new list)
        self.assertTrue(starts(path + "spirv g1053.01100600\n", "g1053.01100600"))   # (0.6.4-rc.4's: without the pairs)
        self.assertTrue(starts(path + "spirv g1052.01100600\n", "g1053.01100600"))
        self.assertTrue(starts(path, "g1053.01100600"))   # (0.6.3's marker)
        self.assertTrue(starts("c:\\other\\ssbu.exe\nspirv g1053.01100600\n", "g1053.01100600"))

    def test_the_marker_a_whole_pass_writes(self):
        game = mock.Mock(returncode=0, stderr=iter(["[vulkan] warm only: 5 pipelines made in 1 s\n"]))
        with tempfile.TemporaryDirectory() as d, mock.patch.object(S, "ROOT", d), mock.patch.object(S, "LINUX", False), \
                mock.patch.object(S, "SPIRV", "g1053.01100600"), mock.patch.object(S, "renderer_is_d3d11", return_value=False), \
                mock.patch.object(S, "game_running", return_value=False), mock.patch.object(S.subprocess, "Popen", return_value=game) as popen, \
                mock.patch("builtins.print"):
            self.assertTrue(S.pipeline_warm(d, game=__file__))
            self.assertTrue(S.pipeline_warm(d, game=__file__))
            popen.assert_called_once()

    def passes(self, codes, env=None):
        """pipeline_warm over windowless starts that end with these codes: its answer, the starts, the lines and the marker."""
        left = list(codes)

        def start(*args, **kw):
            code = left.pop(0)
            return mock.Mock(returncode=code, stderr=iter(["[vulkan] warm only: 5 pipelines made in 1 s\n"] if code == 0 else []))
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, env or {}), mock.patch.object(S, "ROOT", d), \
                mock.patch.object(S, "LINUX", False), mock.patch.object(S, "renderer_is_d3d11", return_value=False), \
                mock.patch.object(S, "game_running", return_value=False), mock.patch.object(S.subprocess, "Popen", side_effect=start) as popen, \
                mock.patch("builtins.print") as said:
            ok = S.pipeline_warm(d, game=__file__)
            return ok, popen.call_count, [str(c.args[0]) for c in said.call_args_list], os.path.exists(os.path.join(d, S.PIPELINE_DONE))

    def test_a_crash_of_the_driver_does_not_end_the_pass(self):
        ok, starts, lines, marker = self.passes([0xC0000005, 3, 0])   # (a crash, a game played meanwhile, through)
        self.assertEqual((ok, starts, marker), (True, 3, True))
        self.assertEqual(sum("the pass crashed (code 0xc0000005)" in x for x in lines), 1)

    def test_crashes_without_end_do(self):
        for code in (0xC0000005, -11):   # (Windows, Linux)
            ok, starts, lines, marker = self.passes([code] * 9)
            self.assertEqual((ok, starts, marker), (False, 1 + S.PASS_CRASHES, False))
            self.assertEqual(sum("the pass stopped" in x for x in lines), 1)

    def test_switched_off_a_crash_ends_it_as_before(self):
        ok, starts, lines, marker = self.passes([0xC0000005, 0], {"SSBU_VK_REST_OUTSIDE": "0"})
        self.assertEqual((ok, starts, marker), (False, 1, False))

    def test_switched_off_it_starts_as_before(self):
        self.warm(True, {"SSBU_WARM_STRICT": "0"}).assert_called_once()


class RuntimeSourceTests(unittest.TestCase):
    """The runtime's side, read from its sources (the real build runs in CI)."""

    def test_the_warm_only_start_ends_on_direct3d11(self):
        src = (ROOT / "runtime" / "gpu_backend.c").read_text(encoding="utf-8")
        i = src.index("getenv(\"SSBU_VK_WARM_ONLY\")")
        self.assertIn("b == &D3D11", src[i - 600:i])
        self.assertIn("SSBU_WARM_STRICT", src[i:i + 300])
        self.assertIn("ExitProcess(0)", src[i:i + 600])
        # (no "[vulkan] warm only:" line: shader_aot.py reads that one as a finished pass and writes its marker)
        self.assertNotIn("[vulkan] warm only:", src)

    def test_the_warm_only_start_opens_no_controller(self):
        src = (ROOT / "runtime" / "hle_pad.c").read_text(encoding="utf-8")
        start = src.index("static BOOL CALLBACK start_once")
        body = src[start:src.index("\n}", start)]
        self.assertLess(body.index("SSBU_VK_WARM_ONLY"), body.index("CreateThread(NULL, 0, input_thread"))
        self.assertIn("SSBU_WARM_STRICT", body)


if __name__ == "__main__":
    unittest.main()
