"""(0.6.2, BFDDE6B5) dump/nro holding bases.txt alone after an update: the fighters are taken out again under their
listed names, a plugin's lost copy has its row removed, and the build is not skipped while something is missing."""
import os
import sys
import tempfile
import unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "tools"))
import arc          # noqa: E402
import nro_repair   # noqa: E402


class FakeArc:
    def __init__(self, *_a):
        self.asked = []

    def get(self, path):
        self.asked.append(path)
        return b"NRO0" + path.encode()


def write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


class ExtractNros(unittest.TestCase):
    def test_listed_but_missing_is_taken_out_again(self):
        with tempfile.TemporaryDirectory() as d:
            write(os.path.join(d, "bases.txt"), "lua2cpp_bayonetta 7200000000 7200100000 abcd\n")
            with mock.patch.object(arc, "NRO_NAMES", ("bayonetta", "mario")):
                n = arc.extract_nros(FakeArc(), d)
                self.assertEqual(n, 2)
                self.assertTrue(os.path.isfile(os.path.join(d, "lua2cpp_bayonetta.nro")))
                self.assertEqual(arc.extract_nros(FakeArc(), d), 0)   # (there now: nothing again)
            self.assertFalse(any(f.endswith(".tmp") for f in os.listdir(d)))


class Repair(unittest.TestCase):
    def tree(self, d, bases, files):
        nro = os.path.join(d, "dump", "nro")
        write(os.path.join(nro, "bases.txt"), "".join(f"{n} 71 72 {i:032x}\n" for i, n in enumerate(bases)))
        for f in files:
            write(os.path.join(nro, f + ".nro"), "x")
        write(os.path.join(d, "dump", "modules", "romfs.cfg"), "x")
        return nro

    def test_fighters_back_plugin_row_removed(self):
        with tempfile.TemporaryDirectory() as d:
            nro = self.tree(d, ["lua2cpp_bayonetta", "lua2cpp_mario", "smashline_x"], ["lua2cpp_mario"])
            self.assertEqual(nro_repair.missing(nro), ["lua2cpp_bayonetta", "smashline_x"])
            with mock.patch.object(arc, "Arc", FakeArc), mock.patch.object(arc, "NRO_NAMES", ("bayonetta", "mario")):
                self.assertEqual(nro_repair.fix(d, log=lambda *_: None), [])
            self.assertEqual(nro_repair.missing(nro), [])
            names = [l.split()[0] for l in open(os.path.join(nro, "bases.txt"))]
            self.assertEqual(names, ["lua2cpp_bayonetta", "lua2cpp_mario"])   # (fighters keep their rows: same address)

    def test_no_game_data_says_verify(self):
        with tempfile.TemporaryDirectory() as d:
            self.tree(d, ["lua2cpp_bayonetta"], [])
            def no_data(*_a):
                raise SystemExit("cannot read")
            with mock.patch.object(arc, "Arc", no_data):
                still = nro_repair.fix(d, log=lambda *_: None)
            self.assertEqual(still, ["lua2cpp_bayonetta"])
            self.assertIn("Verify files", nro_repair.message(still))

    def test_whole_is_untouched(self):
        with tempfile.TemporaryDirectory() as d:
            nro = self.tree(d, ["lua2cpp_mario"], ["lua2cpp_mario"])
            before = open(os.path.join(nro, "bases.txt")).read()
            self.assertEqual(nro_repair.fix(d, log=lambda *_: None), [])
            self.assertEqual(open(os.path.join(nro, "bases.txt")).read(), before)


class NeedsBuild(unittest.TestCase):
    def test_platform_files_not_built(self):
        import skyline
        if os.name == "nt":
            self.assertTrue("tools/linux/build_linux.py".startswith(skyline.NOT_BUILT))
            self.assertTrue("runtime/linux/x.c".startswith(skyline.NOT_BUILT))
        self.assertFalse("runtime/kernel.c".startswith(skyline.NOT_BUILT))
        self.assertTrue("tools/nro_repair.py".startswith(skyline.NOT_BUILT))


if __name__ == "__main__":
    unittest.main()
