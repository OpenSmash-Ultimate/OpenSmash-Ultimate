"""tools/linux/objstore.py: the Linux build's objects packed between two builds, and the free space the Linux setup asks for.
Made-up objects, on any system."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tools" / "linux")]
import install_linux as il  # noqa: E402
import objstore  # noqa: E402

OBJECTS = {"build/main/g0001_occ.o": 90000, "build/nro/lua2cpp_fox/g0001_occ.o": 50000, "build-linux/main/g_module.o": 70000,
           "build-linux/rt/host.o": 20000, "build-linux/rt/small.o": 100}
OTHERS = {"build/main/g0001.c": 9000, "build/main/occ.tsv": 9000, "build/main/g0002_occ.obj": 9000, "build/other.o": 9000,
          "build-linux/ssbu": 9000, "deps/vkd3d/a.o": 9000}


class Store(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.tree, self.said = Path(d.name), []
        for k, (n, size) in enumerate({**OBJECTS, **OTHERS}.items()):
            p = self.tree / n
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(bytes([k + 1]) * size)
            os.utime(p, ns=(10**18 + k, 10**18 + 1000 * k))
        self.before = self.all()

    def all(self):
        return {p.relative_to(self.tree).as_posix(): (p.read_bytes(), p.stat().st_mtime_ns // 1000) for p in self.tree.rglob("*") if p.is_file()}

    def pack(self):
        return objstore.pack(str(self.tree), self.said.append)

    def unpack(self):
        return objstore.unpack(str(self.tree), self.said.append)

    def test_there_and_back(self):
        self.assertGreater(self.pack(), 200000)
        names = set(self.all())
        big = {n for n, size in OBJECTS.items() if size >= objstore.MIN_SIZE}
        self.assertEqual(names, set(self.before) - big | {n + ".zst" for n in big})
        self.assertEqual(self.pack(), 0)
        self.assertEqual(self.unpack(), len(big))
        self.assertEqual(self.all(), self.before)   # (content and dates: build_linux.py goes by both)
        self.assertEqual(self.unpack(), 0)

    def test_killed_between_the_two(self):
        self.pack()
        packed = self.tree / "build/main/g0001_occ.o.zst"
        plain = packed.with_suffix("")
        plain.write_bytes(b"a newer one")             # (both there: the plain one counts)
        for n in ("build/main/g0001_occ.o.zst.new", "build-linux/rt/host.o.new"):
            (self.tree / n).write_bytes(b"half")
        self.unpack()
        self.assertEqual(plain.read_bytes(), b"a newer one")
        self.assertEqual(set(self.all()), set(self.before))

    def test_one_cut_short_is_made_again(self):
        self.pack()
        packed = self.tree / "build-linux/rt/host.o.zst"
        packed.write_bytes(packed.read_bytes()[:9])
        self.unpack()
        self.assertEqual(set(self.all()), set(self.before) - {"build-linux/rt/host.o"})
        self.assertTrue(any("host.o cannot be read back" in line for line in self.said))

    def test_a_power_cut_while_unpacking(self):
        big = {n for n, size in OBJECTS.items() if size >= objstore.MIN_SIZE}
        packed = {n + ".zst" for n in big}
        rest = set(self.before) - big
        self.pack()
        seen = []
        with mock.patch.object(objstore, "sync", side_effect=lambda: seen.append(set(self.all()))):
            self.unpack()
        # (at the first: no name yet, only the bytes beside the packed ones; at the second: the names, the packed ones still there)
        self.assertEqual(seen, [rest | packed | {n + ".new" for n in big}, rest | packed | big])
        self.assertEqual(self.all(), self.before)
        for stop in (1, 2):   # (cut there; what was not on the disk is empty)
            self.pack()
            calls = []
            def cut():
                calls.append(1)
                if len(calls) == stop:
                    raise KeyboardInterrupt
            with mock.patch.object(objstore, "sync", side_effect=cut), self.assertRaises(KeyboardInterrupt):
                self.unpack()
            for n in big if stop == 1 else ():
                (self.tree / (n + ".new")).write_bytes(b"")
            self.unpack()
            self.assertEqual(self.all(), self.before)

    def test_a_full_disk_loses_nothing(self):
        with mock.patch.object(objstore, "write", side_effect=OSError(28, "No space left on device")):
            self.assertEqual(self.pack(), 0)
            self.assertEqual(self.all(), self.before)
        self.assertIn("stay as they are", self.said[-1])
        self.pack()
        packed = self.all()
        with mock.patch.object(objstore, "write", side_effect=OSError(28, "No space left on device")), self.assertRaises(OSError):
            self.unpack()
        self.assertEqual(self.all(), packed)
        real, calls = objstore.write, []
        def one_too_many(*args):
            calls.append(1)
            if len(calls) == 3:
                raise OSError(28, "No space left on device")
            real(*args)
        with mock.patch.object(objstore, "write", side_effect=one_too_many), self.assertRaises(OSError):
            self.unpack()
        self.assertEqual(self.all(), packed)   # (what it had written is gone again)

    def tidy(self, **env):
        with mock.patch.dict(os.environ):
            for n in ("SSBU_STORE_OBJECTS", "OPENSMASH_SAVE_DISK_DEFAULT"):
                os.environ.pop(n, None)
            os.environ.update(env)
            return objstore.tidy(str(self.tree), self.said.append)

    def test_nothing_to_build_after_a_kill(self):
        self.pack()
        packed = self.all()
        self.said.clear()
        self.assertEqual(self.tidy(), 0)
        self.assertEqual((self.all(), self.said), (packed, []))   # (nothing left behind: nothing done, nothing said)
        big = [n for n, size in OBJECTS.items() if size >= objstore.MIN_SIZE]
        def half(*names):
            for n in names:
                (self.tree / n).write_bytes(b"half")
        half(*(n + ".new" for n in big))                    # (killed while it unpacked, before the names)
        self.tidy()
        self.assertEqual(self.all(), packed)
        for n in big:                                       # (after the names, some of the packed ones gone)
            data, date = self.before[n]
            (self.tree / n).write_bytes(data)
            os.utime(self.tree / n, ns=(date * 1000, date * 1000))
        os.remove(self.tree / (big[0] + ".zst"))
        self.assertGreater(self.tidy(), 0)
        self.assertEqual(self.all(), packed)
        self.unpack()
        half(*(n + ".zst.new" for n in big))                # (while it packed)
        self.tidy()
        self.assertEqual(self.all(), packed)
        self.unpack()
        half(big[0] + ".zst.new")
        self.assertEqual(self.tidy(SSBU_STORE_OBJECTS="0"), 0)   # (not packed: only the half one goes)
        self.assertEqual(self.all(), self.before)
        half(big[0] + ".new")
        with mock.patch.object(objstore.os, "remove", side_effect=PermissionError(13, "x")):
            self.assertEqual(self.tidy(), 0)                # (never a reason to fail)

    def test_the_quick_way_out_tidies(self):
        import build_game as B
        self.pack()
        packed = self.all()
        (self.tree / "build-linux/rt/host.o.new").write_bytes(b"half")
        ahead = mock.Mock()
        with mock.patch.multiple(B, ROOT=str(self.tree), log=self.said.append), mock.patch.dict(os.environ):
            os.environ.pop("SSBU_STORE_OBJECTS", None)
            B.tidy_objects(ahead)
        ahead.finish.assert_called_once_with()
        self.assertEqual(self.all(), packed)
        text = (ROOT / "tools" / "build_game.py").read_text(encoding="utf-8")
        self.assertIn("    if LINUX and current:\n        tidy_objects(ahead)\n", text)

    def test_after_a_link(self):
        with mock.patch.dict(os.environ), mock.patch.object(objstore, "pack", return_value=7) as pack:
            for n in ("SSBU_STORE_OBJECTS", "OPENSMASH_SAVE_DISK_DEFAULT"):
                os.environ.pop(n, None)
            self.assertEqual(objstore.after_link(str(self.tree)), 7)
            os.environ["SSBU_STORE_OBJECTS"] = "0"
            self.assertEqual(objstore.after_link(str(self.tree)), 0)
            os.environ.pop("SSBU_STORE_OBJECTS")
            (self.tree / "config").mkdir()
            (self.tree / "config" / "save_disk.txt").write_text("off\n")
            self.assertEqual(objstore.after_link(str(self.tree)), 0)
            self.assertEqual(pack.call_count, 1)

    def test_unpacked_before_anything_looks(self):
        text = (ROOT / "tools" / "build_game.py").read_text(encoding="utf-8")
        body = text[text.index("def build_linux_program"):]
        self.assertLess(body.index("unpack_objects()"), body.index('"recomp.py"'))
        text = (ROOT / "tools" / "linux" / "build_linux.py").read_text(encoding="utf-8")
        body = text[text.index("\ndef main():"):]
        self.assertLess(body.index("objstore.unpack("), body.index("link_only()"))
        self.assertLess(body.index("ok = link()"), body.index("objstore.after_link("))

    def test_unpacked_before_the_runtime_is_compiled_ahead(self):
        import build_game as B
        self.pack()
        started = []
        with mock.patch.multiple(B, LINUX=True, MACOS=False, ROOT=str(self.tree), linux_toolchain=mock.Mock(), log=self.said.append), \
                mock.patch.dict(os.environ), mock.patch.object(B.atexit, "register"), \
                mock.patch.object(B.subprocess, "Popen", side_effect=lambda *_a, **_k: started.append(self.all())):
            os.environ.pop("SSBU_RUNTIME_AHEAD", None)
            B.RuntimeAhead()
            self.assertEqual(started, [self.before])   # (every object there, no packed one left)
            self.pack()
            with mock.patch.object(objstore, "write", side_effect=OSError(28, "No space left on device")):
                B.RuntimeAhead()                       # (a full disk: nothing ahead, nothing lost, the build says it)
            self.assertEqual(len(started), 1)


class Room(unittest.TestCase):
    def need(self, ready, ours=True, saving=True, **held):
        import occ_build
        import save_disk
        with mock.patch.object(occ_build, "mode", return_value="hot" if ours else ""), mock.patch.object(save_disk, "saving", return_value=saving):
            return il.build_need_gb({k.replace("_", "-"): v for k, v in held.items()}, ready, "x")

    def test_a_first_setup(self):
        self.assertEqual(self.need(False), 14)
        self.assertEqual(self.need(False, ours=False), 20)
        self.assertEqual(self.need(False, saving=False), 30)
        self.assertEqual(self.need(False, dump=4), 10)   # (one stopped on the way)
        self.assertEqual(self.need(False, dump=20), 4)

    def test_an_update(self):
        self.assertEqual(self.need(True, dump=5, build=0.5, build_linux=1.2), 4)               # (23 before)
        self.assertEqual(self.need(True, ours=False, dump=5, build=6, build_linux=3), 6 - 1)   # (14 less what the build holds)
        self.assertEqual(self.need(True, ours=False, dump=18, build=9, build_linux=4), 4)      # (34 GB there: 0 before)


if __name__ == "__main__":
    unittest.main()
