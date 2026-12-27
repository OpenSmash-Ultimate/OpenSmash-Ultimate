"""The Linux setup's py7zr (tools/linux/install_linux.py step_python_optional): not needed for the game, so a failure is one plain
line, and what pip said is in build/logs/py7zr.log; and a .7z mod opens with the system's 7-Zip without it (tools/mods.py)."""
import contextlib
import io
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
import unittest.mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path[:0] = [os.path.join(ROOT, "tools"), os.path.join(ROOT, "tools", "linux")]
import install_linux as il  # noqa: E402
import mods  # noqa: E402

PIP = b"  error: subprocess-exited-with-error\n" * 80 + b"ERROR: Failed to build 'inflate64' 'pybcj'\n"


class Py7zr(unittest.TestCase):
    def step(self, which, pip=1):
        """(what the player reads, what pip was given for its output, the log)"""
        kept = {}

        def run(cmd, **kw):
            return subprocess.CompletedProcess(cmd, 1)   # (py7zr is not there yet)

        def popen(cmd, **kw):
            kept.update(kw)
            kw["stdout"].write(PIP if pip else b"")
            return unittest.mock.Mock(wait=lambda: ended.append(1) or pip)
        ended = []

        with tempfile.TemporaryDirectory() as t, contextlib.redirect_stdout(io.StringIO()) as out, \
                unittest.mock.patch.object(il, "ROOT", t), unittest.mock.patch.object(il.subprocess, "run", run), \
                unittest.mock.patch.object(il.subprocess, "Popen", popen), \
                unittest.mock.patch.object(il.shutil, "which", lambda n: "/usr/bin/" + n if n in which else None):
            il.step_python_optional("python")
            self.assertEqual((ended, len(out.getvalue().splitlines())), ([], 1))   # (the next steps do not wait for it)
            il.python_optional_said()
            il.python_optional_said()                                              # (said once)
            log = os.path.join(t, "build", "logs", "py7zr.log")
            text = None
            if os.path.exists(log):
                with open(log, "rb") as f:
                    text = f.read()
        return out.getvalue().splitlines(), kept, text

    def test_a_failure_is_one_plain_line(self):
        for which, words in ((("unar",), "need 7-Zip or bsdtar from your distribution"), (("7z",), "opened with this system's 7z")):
            lines, kept, log = self.step(which)
            self.assertEqual(len(lines), 2, lines)
            self.assertIn(words, lines[1])
            self.assertNotIn("error", " ".join(lines).lower())
            self.assertEqual(kept["stderr"], subprocess.STDOUT)   # (nothing of pip's on the screen)
            self.assertEqual(log, PIP)

    def test_added_says_nothing_more(self):
        lines, _kept, log = self.step((), pip=0)
        self.assertEqual((len(lines), log), (1, None))

    @unittest.skipUnless(os.name == "posix" and any(map(shutil.which, ("7zz", "7z", "7za"))), "needs a 7-Zip")
    def test_a_7z_mod_opens_with_the_systems_7zip(self):
        seven = next(filter(None, map(shutil.which, ("7zz", "7z", "7za"))))
        with tempfile.TemporaryDirectory() as t, unittest.mock.patch.dict(sys.modules, py7zr=None):   # (None: not to be imported)
            file = os.path.join("My Mod", "ui", "message", "msg_test.msbt")
            os.makedirs(os.path.join(t, "in", os.path.dirname(file)))
            os.makedirs(os.path.join(t, "out"))
            with open(os.path.join(t, "in", file), "wb") as f:
                f.write(b"words" * 1000)
            subprocess.run([seven, "a", os.path.join(t, "mod.7z"), "My Mod"], cwd=os.path.join(t, "in"), check=True, capture_output=True)
            mods.extract(os.path.join(t, "mod.7z"), os.path.join(t, "out"))
            with open(os.path.join(t, "out", file), "rb") as f:
                self.assertEqual(f.read(), b"words" * 1000)
            self.assertEqual(mods.find_roots(os.path.join(t, "out")), [os.path.join(t, "out", "My Mod")])


if __name__ == "__main__":
    unittest.main()
