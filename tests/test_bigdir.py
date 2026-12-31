"""Listing big folders without the files' short 8.3 names (one player folder took 200 s to give them): tools/bigdir.py, the
installer's Get-FolderBytes and runtime/find_files.h each give what the ordinary way gives, on a small folder."""
from pathlib import Path
import ast
import json
import os
import re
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


LISTS = {"os.listdir", "os.scandir", "os.walk", "glob.glob", "glob.iglob", "shutil.rmtree", "shutil.copytree"}
BIG = "shadercache"   # (dump/shadercache, 27,000 files and more; and dump whole, which holds it)


def slow_listings(source):
    """[(line, text)] of what lists the shaders' folder, or dump, the slow way in a Python source. Followed within the file: a name
    given that path, and a function called with it."""
    tree = ast.parse(source)
    functions = {n.name: n for n in ast.walk(tree) if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef))}
    known = {None: set(), **{name: set() for name in functions}}   # (the names that hold the path: the file's own, each function's)

    def body(owner):   # (without the functions in it: each is looked at by itself)
        left = list(ast.iter_child_nodes(functions[owner] if owner else tree))
        while left:
            n = left.pop()
            if not isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)):
                yield n
                left += ast.iter_child_nodes(n)

    def holds(node, owner):   # (the folder itself, or a path in it)
        return any(isinstance(n, ast.Constant) and isinstance(n.value, str) and BIG in n.value.replace("\\", "/").split("/")
                   or isinstance(n, ast.Name) and n.id in known[None] | known[owner] for n in ast.walk(node))

    def whole(node, owner):   # (dump itself: what is joined to it is another folder)
        last = node.args[-1] if isinstance(node, ast.Call) and node.args else node.right if isinstance(node, ast.BinOp) else node
        return isinstance(last, ast.Constant) and last.value == "dump" or isinstance(node, ast.Name) and "dump " + node.id in known[None] | known[owner]

    def big(node, owner):
        return holds(node, owner) or whole(node, owner)

    def give(name, value, owner, to):
        if holds(value, owner):
            known[to].add(name)
        elif whole(value, owner):
            known[to].add("dump " + name)

    def assign(target, value, owner):
        if isinstance(target, ast.Tuple) and isinstance(value, ast.Tuple) and len(target.elts) == len(value.elts):
            for t, v in zip(target.elts, value.elts):
                assign(t, v, owner)
        elif isinstance(target, ast.Name):
            give(target.id, value, owner, owner)

    size = -1
    while size != sum(map(len, known.values())):
        size = sum(map(len, known.values()))
        for owner in known:
            for n in body(owner):
                if isinstance(n, ast.Assign):
                    for t in n.targets:
                        assign(t, n.value, owner)
                elif isinstance(n, (ast.AnnAssign, ast.NamedExpr)) and n.value is not None:
                    assign(n.target, n.value, owner)
                elif isinstance(n, ast.Call) and isinstance(n.func, ast.Name) and n.func.id in functions:
                    called = functions[n.func.id].args
                    names = [a.arg for a in called.posonlyargs + called.args]
                    for a, v in [*zip(names, n.args), *((k.arg, k.value) for k in n.keywords if k.arg)]:
                        give(a, v, owner, n.func.id)
    out = []
    for owner in known:
        for n in body(owner):
            if isinstance(n, ast.Call) and (
                    ast.unparse(n.func) in LISTS and any(big(a, owner) for a in n.args)
                    or isinstance(n.func, ast.Attribute) and n.func.attr in ("iterdir", "glob", "rglob") and big(n.func.value, owner)):
                out.append((n.lineno, ast.unparse(n)))
    return sorted(out)


class NobodyListsItSlowlyTests(unittest.TestCase):
    """27/12: one os.listdir of dump/shadercache was left, in the plugins' test start, and an update stood still for 11 minutes, twice."""
    def test_python(self):
        found = []
        for f in sorted((ROOT / "tools").rglob("*.py")):   # (Linux's and macOS' own tools have no short names to wait for)
            if not {"linux", "mac"} & set(f.relative_to(ROOT).parts):
                found += [f"{f.relative_to(ROOT).as_posix()}:{line}: {text}" for line, text in slow_listings(f.read_text(encoding="utf-8"))]
        self.assertEqual(found, [], "\n".join(found) + "\nbigdir.listdir, bigdir.walk or bigdir.entries lists this folder")

    def test_the_search_finds_them(self):
        for text in ("os.listdir(os.path.join(tree, 'dump', 'shadercache'))", "f, out = os.path.join(t, 'dump', 'shadercache'), {}\nos.listdir(f)",
                     "D = 'dump/shadercache'\ndef a():\n    os.scandir(D)", "def a(p):\n    return glob.glob(os.path.join(p, '*.spv'))\na(os.path.join(t, 'shadercache'))",
                     "for d in (Path(t) / 'dump' / 'shadercache').iterdir(): pass", "os.walk(os.path.join(tree, 'dump'))", "D = os.path.join(tree, 'dump')\nos.walk(D)",
                     "def a(c=1):\n    b(c)\ndef b(x):\n    shutil.rmtree(x)\na(c='x/shadercache')"):
            self.assertEqual(len(slow_listings(text)), 1, text)
        for text in ("bigdir.listdir(os.path.join(tree, 'dump', 'shadercache'))", "os.listdir(os.path.join(tree, 'dump', 'modules'))",
                     "D = os.path.join(tree, 'dump')\nM = os.path.join(D, 'modules')\nos.listdir(M)",
                     "f = os.path.join(t, 'shadercache')\ndef a(f):\n    pass\nos.listdir(t)"):
            self.assertEqual(slow_listings(text), [], text)

    def test_game_and_installer(self):
        for f in sorted((ROOT / "runtime").glob("gpu*.[ch]")):   # (what reads the shaders' folder: find_files.h's find_first_file)
            self.assertNotIn("FindFirstFile", f.read_text(encoding="utf-8", errors="replace").replace("FindFirstFileExA(pattern, FindExInfoBasic", ""), f.name)
        for f in sorted((ROOT / "tools").glob("*.ps1")):
            for i, line in enumerate(f.read_text(encoding="utf-8-sig").splitlines(), 1):
                if re.search(r"Get-ChildItem|\bgci\b|EnumerateF|GetFiles\(", line):
                    self.assertNotRegex(line, r"(?i)shadercache|'dump'|\\dump\b(?!\\)", f"{f.name}:{i}")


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
            f.seek(5 * 2**30 + 2 if not WINDOWS or cls.sparse(top / "sparse.bin") else 2)   # (not truncate: on Windows it writes every zero, 5 GB)
            f.write(b"\0")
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
