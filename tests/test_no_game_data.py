"""The repository's "no game data" check (.github/scripts/check_no_game_data.py), on small repositories made here: the 10 MB
limit, its one exception by name (media/vulkan_pipelines.warm, up to 20 MB), and that every other rule holds for that file too."""
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent.parent / ".github" / "scripts" / "check_no_game_data.py"
LIST = "media/vulkan_pipelines.warm"
MAGIC = b"OSVKWRM\0"
KEY = b"\nheader_key = " + b"0123456789abcdef" * 4 + b"\n"   # (made up)


def big(size, begins=MAGIC, end=b""):
    return begins + bytes(size - len(begins) - len(end)) + end


class NoGameData(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(t.cleanup)
        self.d = Path(t.name)
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        self.git("init", "-q")

    def git(self, *a):
        subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "core.autocrlf=false", *a],
                       cwd=self.d, env=self.env, check=True, capture_output=True)

    def commit(self, files=None, gone=()):
        for name, data in (files or {}).items():
            p = self.d / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
        for name in gone:
            (self.d / name).unlink()
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "x")

    def check(self):
        r = subprocess.run([sys.executable, "-B", str(SCRIPT)], cwd=self.d, env={**self.env, "PYTHONIOENCODING": "utf-8"},
                           capture_output=True, encoding="utf-8")
        self.assertIn(r.returncode, (0, 1), r.stderr)
        return r.returncode, r.stdout

    def refused(self, *words):
        code, out = self.check()
        self.assertEqual(code, 1, out)
        for w in words:
            self.assertIn(w, out)
        return out

    def test_the_list_may_be_over_10_mb(self):
        self.commit({LIST: big(12_301_552), "a.txt": b"a"})
        code, out = self.check()
        self.assertEqual(code, 0, out)

    def test_the_list_up_to_its_limit_and_not_over(self):
        self.commit({LIST: big(20_000_000)})
        self.assertEqual(self.check()[0], 0)
        self.commit({LIST: big(20_000_001)})
        self.refused(LIST, "20,000,001 bytes")
        self.commit({LIST: big(1000)})   # (small again: it is still in the history)
        self.refused(LIST, "20,000,001 bytes")

    def test_a_second_big_file(self):
        self.commit({LIST: big(12_000_000), "media/other.warm": big(10_000_001)})
        self.assertNotIn(LIST, self.refused("media/other.warm", "10,000,001 bytes"))

    def test_the_limit_of_every_other_file(self):
        self.commit({"media/other.bin": big(10_000_000)})
        self.assertEqual(self.check()[0], 0)

    def test_the_same_name_elsewhere(self):
        for i, name in enumerate(("vulkan_pipelines.warm", "tools/media/vulkan_pipelines.warm", "media/x/vulkan_pipelines.warm")):
            with self.subTest(name):
                self.commit({name: big(12_000_000 + i)})
                self.refused(name)

    def test_a_copy_of_the_list_elsewhere(self):   # (one blob, two paths: git names one of them only)
        for name in ("a/vulkan_pipelines.warm", "zz.bin"):   # (before it and after it in the tree)
            with self.subTest(name):
                self.commit({LIST: big(12_000_000), name: big(12_000_000)})
                self.refused("12,000,000 bytes")
                self.commit(gone=[name])   # (gone from the tree, not from the history)
                self.refused("12,000,000 bytes")

    def test_another_file_under_the_lists_name(self):   # (a game file renamed)
        self.commit({LIST: big(12_000_000, begins=b"PFS0")})
        self.refused(LIST)

    def test_a_key_in_the_list(self):
        self.commit({LIST: big(12_000_000, end=KEY)})
        self.refused(LIST, "console key lines")

    def test_a_name_with_a_unicode_line_separator(self):   # (git writes U+2028 as it is: not the end of a line)
        self.commit({"a\u2028b.nro": b"x"})
        self.refused("b.nro: a Switch game file")

    def test_the_other_rules_stay(self):
        self.commit({LIST: big(12_000_000), "a.nro": b"x", "prod.keys": b"x", "notes.txt": KEY})
        self.refused("a.nro: a Switch game file", "prod.keys: a key or ticket file", "notes.txt: console key lines")


if __name__ == "__main__":
    unittest.main()
