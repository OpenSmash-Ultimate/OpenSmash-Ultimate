"""tools/occ_build.py: which functions go to our own compiler (the hot list and the list of untested ones)."""
import hashlib
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import coldcode  # noqa: E402
import occ_build  # noqa: E402
import occ_opt  # noqa: E402

class OnWindows:
    """occ_build's sys as on Windows, the one system our own compiler is for (occ_build.mode): its lists are tested everywhere."""
    platform = "win32"

    def __getattr__(self, name):
        return getattr(sys, name)


FUNCS = [(a, 0x10) for a in (0x10, 0x20, 0x30, 0x40)]


class Chosen(unittest.TestCase):
    def setUp(self):
        self.dir, self.was = tempfile.mkdtemp(), occ_build.UNTESTED
        occ_build.sys = OnWindows()
        self.module = os.path.join(self.dir, "main")
        with open(self.module, "wb") as f:
            f.write(b"module bytes")
        self.sha = hashlib.sha256(b"module bytes").hexdigest()
        self.env = {"SSBU_OCC": "1", "SSBU_OCC_HOT": self.write("hot.txt", f"main {self.sha} 10\nsdk {self.sha} 10\n")}
        self.untested(occ_opt.digest(), f"main {self.sha} 30\n")

    def tearDown(self):
        occ_build.UNTESTED, occ_build.sys = self.was, sys
        occ_build._compiler_listed.cache_clear()

    def test_not_on_another_system(self):
        occ_build.sys = OnWindows()
        occ_build.sys.platform = "linux"
        self.assertEqual((self.chosen(), occ_build.fingerprint_tag("main", self.env)), (set(), ""))

    def write(self, name, text):
        path = os.path.join(self.dir, name)
        with open(path, "w", encoding="ascii", newline="\n") as f:
            f.write(text)
        return path

    def untested(self, compiler, lines):
        occ_build.UNTESTED = self.write(f"untested{len(os.listdir(self.dir))}.txt", f"# compiler {compiler}\n{lines}")   # (the lists read are kept by name)
        occ_build._compiler_listed.cache_clear()

    def chosen(self, name="main"):
        return occ_build.chosen(name, self.module, FUNCS, log=lambda *_: None, env=self.env)

    def test_hot_and_untested_stay_on_clang(self):
        self.assertEqual(self.chosen(), {0x20, 0x40})

    def test_another_compiler_takes_nothing(self):
        self.untested("0" * 16, f"main {self.sha} 30\n")
        self.assertEqual(self.chosen(), set())
        self.assertEqual(occ_build.fingerprint_tag("main", self.env), "")

    def test_module_not_in_the_untested_list(self):
        self.assertEqual(self.chosen("sdk"), set())
        self.assertEqual(occ_build.fingerprint_tag("sdk", self.env), "")

    def test_another_file(self):
        self.untested(occ_opt.digest(), f"main {'0' * 64} 30\n")
        self.assertEqual(self.chosen(), set())

    def test_fingerprint_follows_the_untested_line(self):
        tag = occ_build.fingerprint_tag("main", self.env)
        self.untested(occ_opt.digest(), f"main {self.sha} 40\n")
        self.assertNotEqual(occ_build.fingerprint_tag("main", self.env), tag)

    def test_shipped_lists(self):
        hot, untested = coldcode._load(occ_build.HOT), coldcode._load(self.was)
        occ_build.UNTESTED = self.was
        occ_build._compiler_listed.cache_clear()
        self.assertTrue(occ_build._compiler_listed(), "tools/occ_opt.c changed: sweep it, then tools/dev/occuntested.py")
        self.assertEqual({n: e[0] for n, e in hot.items()}, {n: e[0] for n, e in untested.items()})
        for name, some in occ_build.SLOW.items():
            self.assertLessEqual(set(some), hot[name][2])

    def test_slow_file(self):
        (insns, seconds), other = occ_build.SLOW["main"][0x36924B0], occ_build.slow_file
        self.assertEqual(other("main", insns, insns), seconds)
        self.assertIsNone(other("main", insns + 1, insns))   # (with another function in it)
        self.assertIsNone(other("sdk", insns, insns))


if __name__ == "__main__":
    unittest.main()
