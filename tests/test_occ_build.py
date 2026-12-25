"""tools/occ_build.py: which functions go to our own compiler (the hot list and the list of untested ones)."""
import hashlib
import os
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import coldcode  # noqa: E402
import occ_build  # noqa: E402
import occ_opt  # noqa: E402

class OnWindows:
    """occ_build's sys as on Windows, where our own compiler is on by itself (occ_build.mode): its lists are tested everywhere."""
    platform = "win32"

    def __getattr__(self, name):
        return getattr(sys, name)


FUNCS = [(a, 0x10) for a in (0x10, 0x20, 0x30, 0x40)]


class Chosen(unittest.TestCase):
    def setUp(self):
        import cc
        isa = mock.patch.object(cc, "ISA", "avx2")   # (the lists' own: this PC's processor may be another, or a Mac's)
        isa.start()
        self.addCleanup(isa.stop)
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
        occ_build._sets.cache_clear()

    def test_other_systems(self):
        """Linux and Windows by themselves, off when told; macOS never (it has a compiler of its own)."""
        for system, value, mode in (("linux", "", "hot"), ("linux", "1", "hot"), ("linux", "all", "all"),
                                    ("linux", "0", ""), ("darwin", "1", ""), ("win32", "", "hot")):
            occ_build.sys = OnWindows()
            occ_build.sys.platform = system
            self.assertEqual(occ_build.mode({"SSBU_OCC": value}), mode, (system, value))
        self.assertEqual(occ_build.suffix(), "_occ.obj")
        occ_build.sys.platform = "darwin"
        self.assertEqual((self.chosen(), occ_build.fingerprint_tag("main", self.env)), (set(), ""))

    def test_instruction_set(self):
        """A processor the list was not made for: clang makes the whole game, and the build says so."""
        import cc
        was = cc.ISA
        try:
            for line, isa, on in (("", "avx2", True), ("", "x86-64-v2", False), ("# instruction sets avx2\n", "x86-64-v2", False),
                                  ("# instruction sets avx2 x86-64-v2\n", "x86-64-v2", True), ("# instruction sets avx2 x86-64-v2\n", "avx2", True)):
                self.untested(occ_opt.digest(), line + f"main {self.sha} 30\n")
                cc.ISA = isa
                self.assertEqual((occ_build.mode({"SSBU_OCC": ""}), occ_build.mode({"SSBU_OCC": "1"})), ("hot", "hot") if on else ("", ""), (line, isa))
                self.assertEqual("AVX2" in occ_build.first_build({"SSBU_OCC": ""}), not on)
                self.assertEqual(bool(self.chosen()), on)
                self.assertEqual(occ_build.mode({"SSBU_OCC": "all"}), "all")
            self.assertNotIn("AVX2", occ_build.first_build({"SSBU_OCC": "0"}))
        finally:
            cc.ISA = was

    def test_linux_objects(self):
        import cc
        occ_build.sys = OnWindows()
        occ_build.sys.platform = "linux"
        self.assertEqual(occ_build.linux_objects(self.dir, cc.ISA), ([], None))        # (a module without any)
        obj = self.write("g0001_occ.o", "an object")
        occ_build.write_listing(self.dir, ["g0001_occ.o"])
        self.assertTrue(occ_build.current(self.dir))
        self.assertEqual(occ_build.linux_objects(self.dir, cc.ISA), ([obj], None))
        self.assertIn("SSBU_ISA", occ_build.linux_objects(self.dir, "another")[1])
        self.write("g0001_occ.o", "cut")
        self.assertIn("cut short", occ_build.linux_objects(self.dir, cc.ISA)[1])
        self.write("occ.tsv", "g0001_occ.obj\t3\n")                                     # (Windows' build of this folder)
        self.assertIn("for Windows", occ_build.linux_objects(self.dir, cc.ISA)[1])

    def write(self, name, text):
        path = os.path.join(self.dir, name)
        with open(path, "w", encoding="ascii", newline="\n") as f:
            f.write(text)
        return path

    def untested(self, compiler, lines):
        occ_build.UNTESTED = self.write(f"untested{len(os.listdir(self.dir))}.txt", f"# compiler {compiler}\n{lines}")   # (the lists read are kept by name)
        occ_build._compiler_listed.cache_clear()
        occ_build._sets.cache_clear()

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
        occ_build._sets.cache_clear()
        self.assertTrue(occ_build._compiler_listed(), "tools/occ_opt.c changed: sweep it, then tools/dev/occuntested.py")
        self.assertEqual({n: e[0] for n, e in hot.items()}, {n: e[0] for n, e in untested.items()})
        for name, some in occ_build.SLOW.items():
            self.assertLessEqual(set(some), hot[name][2])

    def test_shipped_linux_list(self):
        """Linux reads its own list; one that is only the Windows functions (PROVISIONAL) is not for a build that takes our compiler by itself."""
        occ_build.sys.platform = "linux"
        self.assertEqual(occ_build.untested_list(), occ_build.UNTESTED_LINUX)
        occ_build._compiler_listed.cache_clear()
        occ_build._sets.cache_clear()
        self.assertTrue(occ_build._compiler_listed(), "tools/occ_opt.c changed: sweep it with --sysv 1, then tools/dev/occuntested.py --sysv 1")
        hot, untested = coldcode._load(occ_build.HOT), coldcode._load(occ_build.UNTESTED_LINUX)
        self.assertEqual({n: e[0] for n, e in hot.items()}, {n: e[0] for n, e in untested.items()})
        with open(occ_build.UNTESTED_LINUX, encoding="ascii") as f:
            self.assertFalse("PROVISIONAL" in f.read() and occ_build.LINUX_DEFAULT != "0")

    def test_unplayed_functions(self):
        """What clang makes unoptimised: only functions a list of untested ones names, never a hot one, of the same files."""
        hot, idle = coldcode._load(occ_build.HOT), coldcode._load(occ_build.UNPLAYED)
        windows, linux = coldcode._load(self.was), coldcode._load(occ_build.UNTESTED_LINUX)
        self.assertGreater(sum(len(e[2]) for e in idle.values()), 5000)
        for name, (sha, _digest, some) in idle.items():
            self.assertEqual({sha}, {e[name][0] for e in (hot, windows, linux)})
            self.assertFalse(some & hot[name][2], name)
            self.assertLessEqual(some, windows[name][2] | linux[name][2], name)

    def test_unplayed_wants_the_listed_file(self):
        was, occ_build.UNPLAYED = occ_build.UNPLAYED, self.write("unplayed.txt", f"main {self.sha} 30\nsdk {'0' * 64} 30\n")
        try:
            self.assertEqual(occ_build.unplayed("main", self.module, FUNCS, log=lambda *_: None), {0x30})
            self.assertEqual(occ_build.unplayed("sdk", self.module, FUNCS, log=lambda *_: None), set())
            self.assertEqual(occ_build.unplayed("subsdk0", self.module, FUNCS, log=lambda *_: None), set())
            self.assertIn(" unplayed ", occ_build.fingerprint_tag("main", self.env))
        finally:
            occ_build.UNPLAYED = was

    def test_shift_by_zero(self):
        """occ_opt.c does not clear the upper half of a 32-bit register that is shifted by zero: no list lets one through to it."""
        sys.path.insert(0, os.path.join(os.path.dirname(occ_build.__file__), "dev"))
        try:
            import numpy  # noqa: F401
        except ImportError:
            self.skipTest("the list is made with numpy")
        import occuntested
        yes = {"lsr w8, w8, #0": 0x53007D08, "asr w8, w8, #0": 0x13007D08, "bfm w1, w2, #0, #31": 0x33007C41, "ror w1, w2, #0": 0x13820041,
               "orr w1, w2, w3, lsr #0": 0x2A430041, "and w1, w2, w3, ror #0": 0x0AC30041, "add w1, w2, w3, asr #0": 0x0B830041}
        no = {"lsr w8, w8, #1": 0x53017D08, "lsr x8, x8, #0": 0xD340FD08, "uxth w1, w2": 0x53003C41, "lsl w1, w2, #1": 0x531F7841, "mov w1, w2": 0x2A0203E1,
              "add w1, w2, w3": 0x0B030041, "orr x1, x2, x3, lsr #0": 0xAA430041, "ror w1, w2, #4": 0x13821041, "nop": 0xD503201F}
        self.assertEqual({n for n, w in (yes | no).items() if occuntested.zero_shifts([w])[0]}, set(yes))
        image = b"".join(w.to_bytes(4, "little") for w in (0xD503201F, 0xD65F03C0, 0xD503201F, 0x53007D08, 0xD65F03C0, 0x53007D08))
        self.assertEqual(occuntested.refused(image, [(0, 8), (8, 12)]), {8})   # (the last word is in no function)
        for shipped in (self.was, occ_build.UNTESTED_LINUX):   # (13.0.5's only one)
            self.assertIn(0x43A920, coldcode._load(occ_build.HOT)["sdk"][2] | coldcode._load(shipped)["sdk"][2])

    def test_slow_file(self):
        (insns, seconds), other = occ_build.SLOW["main"][0x36924B0], occ_build.slow_file
        self.assertEqual(other("main", insns, insns), seconds)
        self.assertIsNone(other("main", insns + 1, insns))   # (with another function in it)
        self.assertIsNone(other("sdk", insns, insns))


if __name__ == "__main__":
    unittest.main()
