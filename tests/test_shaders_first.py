"""The installers make every shader before the first start and ask nothing: tools/install_opensmash.ps1 Step-Shaders, tools/linux/install_linux.py
step_shaders. The preparation itself is not run."""
import os
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / "tools" / "linux"), str(ROOT / "tools")]
import install_linux  # noqa: E402


class Linux(unittest.TestCase):
    def run_step(self, code=0, **env):
        with mock.patch.dict(os.environ, env), mock.patch.object(install_linux.subprocess, "call", side_effect=code if isinstance(code, type) else [code]) as call, \
                mock.patch("builtins.print") as say:
            for name in ("SSBU_GUI_INSTALL", "OPENSMASH_SHADERS_AUTO"):
                if name not in env:
                    os.environ.pop(name, None)
            install_linux.step_shaders()
        return call, " ".join(str(c.args[0]) for c in say.call_args_list)

    def test_a_terminal_install_makes_them(self):
        call, _ = self.run_step()
        line = call.call_args.args[0]
        self.assertTrue(line[1].replace("\\", "/").endswith("launchers/prepare-shaders.sh"))
        self.assertEqual(line[2:], ["--priority", "high"])

    def test_the_launcher_does_it_itself(self):
        self.assertFalse(self.run_step(SSBU_GUI_INSTALL="1")[0].called)
        self.assertFalse(self.run_step(OPENSMASH_SHADERS_AUTO="0")[0].called)

    def test_a_failure_is_said_and_stops_nothing(self):
        self.assertIn("not all made", self.run_step(code=10)[1])

    def test_ctrl_c_ends_them_and_not_the_finished_set_up(self):
        self.assertIn("not all made", self.run_step(code=KeyboardInterrupt)[1])


class Windows(unittest.TestCase):
    TEXT = (ROOT / "tools" / "install_opensmash.ps1").read_text(encoding="utf-8")

    def test_nobody_is_asked_and_nothing_says_it_can_be_played_before(self):
        self.assertNotIn("SHADER_PRIORITY?", self.TEXT)
        self.assertNotIn("can be played from now on", self.TEXT)
        self.assertNotIn("$checks['Shaders']", self.TEXT)
        self.assertRegex(self.TEXT, r"\$answers = Step-GameFiles\s+\$answers\['Shaders'\] = \[string\]\$env:OPENSMASH_SHADERS_AUTO -ne '0'")
        self.assertIn("'--priority', 'high'", self.TEXT)


if __name__ == "__main__":
    unittest.main()
