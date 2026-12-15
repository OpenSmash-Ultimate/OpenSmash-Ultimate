"""runtime/linux/dxvk_cache.h: DXVK's shader cache mended after a run that was cut short, one writer at a time, and
Mesa's cache in the game's own folder. The table's format is DXVK 3.1.1's (src/dxvk/dxvk_shader_cache.cpp). The parts
that need Linux (flock, /proc) run there only."""
from pathlib import Path
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
LINUX = sys.platform.startswith("linux")
HEADER = b"DXVK" + struct.pack("<H", 6) + b"v3.1.1"


def entry(name, offset, binary, metadata, xfb=0):
    name = name.encode()
    return (struct.pack("<H", len(name)) + name + bytes(24) + struct.pack("<IiI", 0, 0, xfb)
            + struct.pack("<QIIQ", offset, binary, metadata, 0x1234))


def compiler():
    own = os.environ.get("SSBU_LLVM_BIN")
    for name in ([os.path.join(own, "clang")] if own else []) + ["clang", "gcc", "cc"]:
        found = shutil.which(name)
        if found:
            return found
    return None


@unittest.skipUnless(compiler(), "no C compiler (clang, gcc or cc) on PATH, nor in SSBU_LLVM_BIN")
class DxvkCache(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.exe = os.path.join(cls.tmp.name, "ssbu" if LINUX else "t.exe")
        subprocess.run([compiler(), "-O1", "-Wall", "-Werror", "-Wno-unused-function", "-Wno-deprecated-declarations",
                        str(ROOT / "tests" / "test_dxvk_cache.c"), "-o", cls.exe]
                       + (["-fuse-ld=lld"] if os.name == "nt" and "clang" in compiler() else []), check=True)

    def run_it(self, *args, env=None):
        r = subprocess.run([self.exe, *map(str, args)], capture_output=True, text=True, timeout=60,
                           env=None if env is None else {**os.environ, **env})
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.split(), r.stderr

    def whole(self, lut, bin_size):
        with tempfile.TemporaryDirectory() as d:
            src, out = os.path.join(d, "lut"), os.path.join(d, "out")
            Path(src).write_bytes(lut)
            (n, count), _ = self.run_it("whole", src, bin_size, out)
            return int(n), int(count)

    def test_a_whole_table_stays(self):
        lut = HEADER + entry("vs.aa", 0, 100, 20) + entry("fs.bb", 120, 50, 10)
        self.assertEqual(self.whole(lut, 180), (len(lut), 2))
        self.assertEqual(self.whole(HEADER, 0), (len(HEADER), 0))

    def test_an_entry_cut_anywhere_is_dropped(self):
        first = HEADER + entry("vs.aa", 0, 100, 20)
        second = entry("fs.bb", 120, 50, 10)
        for cut in range(1, len(second)):
            self.assertEqual(self.whole(first + second[:cut], 180), (len(first), 1), cut)

    def test_an_entry_past_the_data_is_dropped(self):
        first = HEADER + entry("vs.aa", 0, 100, 20)
        self.assertEqual(self.whole(first + entry("fs.bb", 120, 50, 10), 179), (len(first), 1))
        self.assertEqual(self.whole(first + entry("fs.bb", 1 << 63, 50, 10), 180), (len(first), 1))

    def test_other_tables_are_left_alone(self):
        for lut in (b"", b"DXVK", b"DXVK" + struct.pack("<H", 6) + b"v3.2.0" + entry("a", 0, 1, 1)[:9],
                    b"XXXX" + HEADER[4:], HEADER + entry("gs.x", 0, 1, 1, xfb=1)):
            self.assertEqual(self.whole(lut, 1000)[0], -1, lut)

    def test_the_file_name_is_dxvks(self):
        # (the name a player's log shows for build-linux/ssbu, wherever the game is)
        for exe in ("/home/x/OpenSmash/build-linux/ssbu", "/ssbu"):
            self.assertEqual(self.run_it("name", exe)[0], ["8a5eeab158cb928d"])

    def test_the_version_is_the_pinned_dxvks(self):
        sys.path.insert(0, str(ROOT / "tools" / "linux"))
        import install_linux
        pinned = [p[0] for p in install_linux.PARTS if p[0].startswith("DXVK ") and "headers" not in p[0]]
        self.assertEqual(pinned, ["DXVK 3.1.1"], "a new DXVK: check its dxvk_shader_cache.cpp, then DXVK_CACHE_VERSION")

    @unittest.skipUnless(LINUX, "Linux only")
    def test_a_torn_cache_is_mended_in_place(self):
        with tempfile.TemporaryDirectory() as d:
            base = os.path.join(d, "dxvk", "8a5eeab158cb928d.dxvk")
            os.makedirs(os.path.dirname(base))
            good = HEADER + entry("vs.aa", 0, 100, 20)
            Path(base + ".lut").write_bytes(good + b"\x05\x00fs")
            Path(base + ".bin").write_bytes(bytes(130))
            out, err = self.run_it("open", 0, 0, env={"XDG_CACHE_HOME": d, "DXVK_SHADER_CACHE_PATH": ""})
            self.assertEqual(out, ["1", "-"])
            self.assertIn("1 shaders kept, 4 bytes", err)
            self.assertEqual(Path(base + ".lut").read_bytes(), good)

    @unittest.skipUnless(LINUX, "Linux only")
    def test_one_process_at_a_time(self):
        with tempfile.TemporaryDirectory() as d:
            env = {"XDG_CACHE_HOME": d, "DXVK_SHADER_CACHE_PATH": ""}
            holder = subprocess.Popen([self.exe, "open", "0", "1"], env={**os.environ, **env}, text=True,
                                      stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            try:
                self.assertEqual(holder.stdout.readline().split(), ["1", "-"])
                self.assertEqual(self.run_it("open", 200, 0, env=env)[0], ["0", "0"])
            finally:
                holder.communicate("\n", timeout=30)
            self.assertEqual(self.run_it("open", 200, 0, env=env)[0], ["1", "-"])

    @unittest.skipUnless(LINUX, "Linux only")
    def test_mesas_folder(self):
        with tempfile.TemporaryDirectory() as d:
            clean = {"XDG_CACHE_HOME": d, "MESA_SHADER_CACHE_DIR": "", "MESA_GLSL_CACHE_DIR": "", "MESA_SHADER_CACHE_MAX_SIZE": "",
                     "MESA_SHADER_CACHE_DISABLE": "", "SSBU_MESA_CACHE": "", "SSBU_MESA_CACHE_GB": ""}
            own = os.path.join(d, "opensmash", "mesa")
            self.assertNotIn(own, self.run_it("mesa", 0, env=clean)[0])          # the game: not before a warm pass made it
            self.assertEqual(self.run_it("mesa", 1, env=clean)[0][:2], [own, "4G"])
            self.assertEqual(self.run_it("mesa", 0, env=clean)[0][:2], [own, "4G"])
            steam = {**clean, "MESA_SHADER_CACHE_DIR": "/x/steamapps/shadercache/123", "MESA_DISK_CACHE_SINGLE_FILE": "1"}
            self.assertEqual(self.run_it("mesa", 0, env=steam)[0], [own, "4G", "-", "-"])
            mine = {**clean, "MESA_SHADER_CACHE_DIR": "/mine"}
            self.assertEqual(self.run_it("mesa", 0, env=mine)[0][0], "/mine")
            self.assertNotIn(own, self.run_it("mesa", 0, env={**clean, "SSBU_MESA_CACHE": "0"})[0])


if __name__ == "__main__":
    unittest.main()
