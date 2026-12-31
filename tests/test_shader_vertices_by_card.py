"""Linux, NVIDIA: the shader preparation makes the vertex programs the game reads there, whose vertices the card fetches
(tools/shader_aot.py vertices_by_card, runtime/gpu_vk.c vertex_input)."""
import os
import re
import sys
import tempfile
import unittest
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import shader_aot as S


class VerticesByCard(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        for patch in (mock.patch.object(S, "HOST_LINUX", True), mock.patch.dict(os.environ)):
            patch.start()
            self.addCleanup(patch.stop)
        os.environ.pop("SSBU_VK_VERTEX_INPUT", None)

    def ask(self, vendors=("10de",), version="580.196.11"):
        driver = os.path.join(self.dir.name, "version")
        with open(driver, "w") as f:
            f.write(version + "\n")
        return S.vertices_by_card(self.dir.name, list(vendors), driver)

    def test_nvidia_with_its_own_driver(self):
        self.assertTrue(self.ask())
        self.assertTrue(self.ask(["8086", "10de"]))   # (a laptop's)
        self.assertFalse(self.ask(version="550.163.01"))
        self.assertFalse(self.ask(["1002"]))
        self.assertFalse(S.vertices_by_card(self.dir.name, ["10de"], os.path.join(self.dir.name, "none")))   # (nouveau)

    def test_by_hand_and_other_systems(self):
        for value in "01":
            with mock.patch.dict(os.environ, SSBU_VK_VERTEX_INPUT=value):
                self.assertFalse(self.ask())   # (the variable itself says it to the tools)
        with mock.patch.object(S, "HOST_LINUX", False):
            self.assertFalse(self.ask())

    def test_a_card_that_refused(self):
        with open(os.path.join(self.dir.name, "vertices_by_program.txt"), "w") as f:
            f.write("580.196.11\n")
        self.assertFalse(self.ask())
        self.assertTrue(self.ask(version="590.10"))   # (another driver is asked again)

    def test_the_game_asks_the_same_driver(self):
        with open(os.path.join(ROOT, "runtime", "gpu_vk.c"), encoding="utf-8") as f:
            self.assertEqual(int(re.search(r"#define VERTEX_INPUT_DRIVER (\d+)", f.read()).group(1)), S.VERTEX_INPUT_DRIVER)


if __name__ == "__main__":
    unittest.main()
