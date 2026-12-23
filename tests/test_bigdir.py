"""Listing big folders without the files' short 8.3 names (one player folder took 200 s to give them): tools/bigdir.py, the
installer's Get-FolderBytes and runtime/find_files.h each give what the ordinary way gives, on a small folder."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import bigdir  # noqa: E402
import cc  # noqa: E402
import shader_aot as S  # noqa: E402

WINDOWS = sys.platform == "win32"
PS = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32/WindowsPowerShell/v1.0/powershell.exe"
HAVE_CLANG = WINDOWS and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None)

C_TEST = r"""
#include <stdio.h>
#include "find_files.h"
int main(int argc, char **argv) {   /* every file both ways: its name, attributes, size and time */
    for (int fast = 0; fast < 2; fast++) {
        WIN32_FIND_DATAA fd;
        HANDLE h = fast ? find_first_file(argv[1], &fd) : FindFirstFileA(argv[1], &fd);
        if (h == INVALID_HANDLE_VALUE) { printf("%d none %lu\n", fast, GetLastError()); continue; }
        do printf("%d %s %lx %lu %lu %lx %lx\n", fast, fd.cFileName, fd.dwFileAttributes, fd.nFileSizeHigh, fd.nFileSizeLow,
                  fd.ftLastWriteTime.dwHighDateTime, fd.ftLastWriteTime.dwLowDateTime);
        while (FindNextFileA(h, &fd));
        printf("%d end %lu\n", fast, GetLastError());
        FindClose(h);
    }
    return 0;
}
"""


class BigFolderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory(prefix="bigdir test ")
        top = Path(cls.temp.name, "dump")
        cache = top / "shadercache"
        cache.mkdir(parents=True)
        for i in range(700):   # (more than one of Windows' answers holds)
            (cache / f"g1052_{'vp'[i % 2]}s_{i * 7919 % 1000003:016x}_{'0' * 8}_{'0' * 16}.spv").write_bytes(b"x" * (i % 5))
        for name in ("Ünï côdé 漢字.txt", "vulkan_1002_73bf.warm", "Vulkan_10de_2204.WARM", "vulkan_1002_73bf.warm.warming", "no ending",
                     "v1002_vs_1.dxbc", "v1002_ps_2.dxbc", ".hidden"):
            (cache / name).write_bytes(b"abc")
        (top / "empty").mkdir()
        (top / "nro" / "deep").mkdir(parents=True)
        (top / "nro" / "deep" / "a.nro").write_bytes(b"y" * 100000)
        cls.outside = Path(cls.temp.name, "outside")
        cls.outside.mkdir()
        (cls.outside / "not ours.bin").write_bytes(b"z" * 777)
        cls.linked = False
        if WINDOWS:
            r = subprocess.run(["cmd", "/c", "mklink", "/J", str(top / "junction"), str(cls.outside)], capture_output=True)
            cls.linked = r.returncode == 0
        with open(top / "sparse.bin", "wb") as f:   # (over 4 GB: both halves of a size; no room taken)
            if WINDOWS:
                subprocess.run(["fsutil", "sparse", "setflag", str(top / "sparse.bin")], capture_output=True)
            f.truncate(5 * 2**30 + 3 if not WINDOWS or cls.sparse(top / "sparse.bin") else 3)
        cls.top, cls.cache = top, cache

    @staticmethod
    def sparse(path):
        return bool(os.stat(path).st_file_attributes & 0x200)

    @classmethod
    def tearDownClass(cls):
        if cls.linked:
            os.rmdir(cls.top / "junction")   # (the link alone)
        cls.temp.cleanup()

    def test_names_as_listdir(self):
        for folder in (self.cache, self.top, self.top / "empty", str(self.cache) + os.sep):
            self.assertEqual(bigdir.listdir(folder), os.listdir(folder))   # (the order too)
        self.assertEqual(len(bigdir.listdir(self.cache)), 708)

    def test_here(self):
        self.assertEqual(sorted(bigdir.listdir(".")), sorted(os.listdir(".")))

    def test_errors_as_listdir(self):
        for path in (self.top / "gone", self.cache / "no ending", self.top / "gone" / "deeper"):
            with self.assertRaises(OSError) as ours:
                bigdir.listdir(path)
            with self.assertRaises(OSError) as python:
                os.listdir(path)
            self.assertIs(type(ours.exception), type(python.exception))
            self.assertEqual((ours.exception.errno, ours.exception.filename), (python.exception.errno, python.exception.filename))
            self.assertEqual(getattr(ours.exception, "winerror", None), getattr(python.exception, "winerror", None))

    def test_walk_as_os_walk(self):
        self.assertEqual(list(bigdir.walk(str(self.top))), list(os.walk(str(self.top))))
        self.assertEqual(list(bigdir.walk(str(self.top / "gone"))), [])
        seen = []
        for d, dirs, _files in bigdir.walk(str(self.top)):   # (the folders cut in place)
            seen.append(os.path.basename(d))
            dirs[:] = [n for n in dirs if n == "nro"]
        self.assertEqual(seen, ["dump", "nro"])

    def test_warm_lists(self):
        import glob
        self.assertEqual(S.warm_lists(str(self.cache)), glob.glob(os.path.join(glob.escape(str(self.cache)), "vulkan_*.warm")))
        self.assertEqual(S.warm_lists(str(self.top / "gone")), [])

    @unittest.skipUnless(WINDOWS, "the Windows installer")
    def test_installer_size_both_ways(self):
        size = sum(os.path.getsize(os.path.join(d, n)) for d, _dirs, files in os.walk(self.top) for n in files
                   if os.path.basename(d) != "junction")   # (what is behind a link is not the install's)
        path = str(self.top).replace("'", "''")
        script = (f". '{ROOT / 'tools' / 'install_opensmash.ps1'}'; $a = Get-FolderBytes '{path}'; $type = [string](Get-FileSearch); "
                  f"$gone = Get-FolderBytes '{path}\\gone'; $Script:FileSearch = $false; "
                  f"@($a, (Get-FolderBytes '{path}'), $gone, (Get-FolderBytes '{path}\\gone'), $type) | ConvertTo-Json -Compress")
        r = subprocess.run([str(PS), "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", script], capture_output=True, text=True)
        self.assertEqual(json.loads(r.stdout), [size, size, 0, 0, "OpenSmashSetup.FileSearch"], r.stderr)

    @unittest.skipUnless(HAVE_CLANG, "Windows with clang-cl only")
    def test_game_both_ways(self):
        with tempfile.TemporaryDirectory(prefix="bigdir test ") as d:
            Path(d, "t.c").write_text(C_TEST, encoding="utf-8")
            r = subprocess.run([cc.CLANG, "/nologo", "/O1", *cc.LINK_FLAGS, *cc.CFLAGS, "/I" + str(ROOT / "runtime"), os.path.join(d, "t.c"),
                                "/Fe" + os.path.join(d, "t.exe"), "/Fo" + d + os.sep, "/link", *cc.LINK_OPTIONS], cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            for pattern, files in ((f"{self.cache}/v1002_*.dxbc", 2), (f"{self.cache}\\*", 710), (f"{self.cache}\\none*", 0)):
                lines = subprocess.run([os.path.join(d, "t.exe"), pattern], capture_output=True).stdout.splitlines()
                lines = [l.decode("latin-1") for l in lines]   # (names in the PC's code page: this program has no manifest)
                plain, fast = ([l[2:] for l in lines if l[0] == way] for way in "01")
                self.assertEqual(plain, fast)
                self.assertEqual(len(plain), files + 1)


if __name__ == "__main__":
    unittest.main()
