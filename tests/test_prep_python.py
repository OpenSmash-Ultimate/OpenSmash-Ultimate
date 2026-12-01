"""The Python a game's own shader preparation runs tools/shader_aot.py with (runtime/gpu_vk.c prep_run): the installer's
deps\\venv first (it has zstandard and the other packages the tool imports), then deps\\python, then the installer's choice
in build\\python_path.txt, then the PATH's. An AMD card's game is the one that runs this preparation (its exact-f32tof16
SPIR-V, #353), and with only the PATH's Python the tool ended at once (#510, #606). SSBU_VK_PREP_VENV=0: as before."""
import os
import re
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def prep_run_text():
    text = open(os.path.join(ROOT, "runtime", "gpu_vk.c"), encoding="utf-8").read()
    start = text.index("static int prep_run(const char *root)")
    return text[start:text.index("\n}\n", start)]


class PrepPython(unittest.TestCase):
    def test_order(self):
        body = prep_run_text()
        body = body[body.index("int have_py = 0;"):]   # (the code, not the comment above it)
        venv = body.index("deps\\\\venv\\\\Scripts\\\\python.exe")
        own = body.index("deps\\\\python\\\\python.exe")
        chosen = body.index("build\\\\python_path.txt")
        path = body.index('have_py ? py : "python.exe"')
        self.assertLess(venv, own)
        self.assertLess(own, chosen)
        self.assertLess(chosen, path)

    def test_switch(self):
        body = prep_run_text()
        self.assertEqual(len(re.findall(r'getenv\("SSBU_VK_PREP_VENV"\)', body)), 2)
        self.assertIn("*e == '0'", body)

    def test_logged(self):
        self.assertIn("[vulkan] preparing shaders: Python %s", prep_run_text())


if __name__ == "__main__":
    unittest.main()
