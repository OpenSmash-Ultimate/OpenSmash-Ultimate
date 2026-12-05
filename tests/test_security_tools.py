"""Regression tests for path traversal, Zip-Slip, and CI expression-injection hardening."""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
import unittest.mock
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
sys.path.insert(0, os.path.join(ROOT, "tools", "linux"))

import install_linux  # noqa: E402
import os_mods  # noqa: E402


class FakeTree:
    def __init__(self, root):
        self.root = root
        self.mods = os.path.join(root, "mods")
        os.makedirs(self.mods, exist_ok=True)
        self._state = {"mods": {}}

    def load(self):
        return self._state

    def save(self, state):
        self._state = state


class OsModsRemoveTraversalTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="os_mods_sec_")
        self.tree = FakeTree(self.tmp)
        self.outside = os.path.join(self.tmp, "outside")
        os.makedirs(self.outside, exist_ok=True)

    def _run_remove(self, name):
        removed = []
        with unittest.mock.patch.object(os_mods.mods, "Tree", lambda root: self.tree), \
             unittest.mock.patch.object(os_mods.mods, "remove_folder", lambda p: removed.append(p)), \
             unittest.mock.patch.object(os_mods.mods, "apply", lambda tree, log: None), \
             unittest.mock.patch.object(os_mods, "ROOT", self.tmp):
            code = os_mods.main(["os_mods.py", "remove", name])
        return code, removed

    def test_rejects_traversal_and_separators(self):
        for bad in ("..", "../outside", "a/b", "a\\b", ".", "/tmp/evil", "", ".. ", "...") + (("C:outside",) if os.name == "nt" else ()):
            code, removed = self._run_remove(bad)
            self.assertNotEqual(code, 0, f"expected non-zero exit for {bad!r}")
            self.assertEqual(removed, [], f"must not remove anything for {bad!r}")
            self.assertTrue(os.path.isdir(self.outside))

    def test_allows_normal_mod_folder_name(self):
        os.makedirs(os.path.join(self.tree.mods, "cool_skin"), exist_ok=True)
        code, removed = self._run_remove("cool_skin")
        self.assertEqual(code, 0)
        self.assertEqual(removed, [os.path.join(self.tree.mods, "cool_skin")])


    def test_a_linked_mod_is_taken_out_and_its_folder_stays(self):
        kept = os.path.join(self.outside, "kept.txt")
        open(kept, "w").close()
        link = os.path.join(self.tree.mods, "linked")
        if os.name == "nt":
            subprocess.run(["cmd", "/c", "mklink", "/J", link, self.outside], check=True, capture_output=True)
        else:
            os.symlink(self.outside, link, target_is_directory=True)
        with unittest.mock.patch.object(os_mods.mods, "Tree", lambda root: self.tree), \
             unittest.mock.patch.object(os_mods.mods, "apply", lambda tree, log: None), \
             unittest.mock.patch.object(os_mods, "ROOT", self.tmp):
            self.assertEqual(os_mods.main(["os_mods.py", "remove", "linked"]), 0)
        self.assertFalse(os.path.lexists(link))
        self.assertTrue(os.path.isfile(kept))


class UpdateFromZipTest(unittest.TestCase):
    """The whole step on a made-up ZIP: a bad entry stops it before anything is written."""

    def run_update(self, extra):
        tmp = tempfile.mkdtemp(prefix="zip_sec_")
        self.addCleanup(shutil.rmtree, tmp, True)
        root = os.path.join(tmp, "game")
        os.makedirs(os.path.join(root, "tools"))
        il = install_linux

        def download(_url, path, *_a):
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with zipfile.ZipFile(path, "w") as z:
                z.writestr("top/", "")
                z.writestr("top/tools/", "")
                z.writestr("top/tools/recomp.py", "new")
                for info, data in extra:
                    z.writestr(info, data)
        with unittest.mock.patch.multiple(il, ROOT=root, DEPS=os.path.join(root, "deps"), download=download,
                                          api=lambda *_a: (None, (0, "off")), http=lambda *_a: (404, b"", None)):
            try:
                il.update_from_zip("a" * 40, "b" * 40, "2026-12-27")
                said = ""
            except il.Stop as e:
                said = str(e)
        there = sorted(os.path.relpath(os.path.join(d, f), tmp).replace(os.sep, "/") for d, _s, fs in os.walk(tmp) for f in fs if "update" not in d)
        return said, there

    def test_a_good_one(self):
        said, there = self.run_update([("top/README.md", "hello")])
        self.assertEqual(said, "")
        self.assertEqual(there, ["game/README.md", "game/tools/recomp.py", "game/tools/source_version.txt"])

    def test_bad_ones_change_nothing(self):
        link = zipfile.ZipInfo("top/link")
        link.create_system, link.external_attr = 3, 0o120777 << 16
        for entry in ("top/../../outside.txt", "top//etc/passwd", link):
            said, there = self.run_update([(entry, "x")])
            self.assertIn("nothing was changed", said, entry)
            self.assertEqual(there, [], entry)


class InstallLinuxSafeZipRelTest(unittest.TestCase):
    def test_rejects_unsafe_zip_paths(self):
        for bad in ("", ".", "..", "../outside.txt", "a/../b", "/etc/passwd", "a\\b", "a\x00b", "a//b"):
            self.assertFalse(install_linux.safe_zip_rel(bad), f"should reject {bad!r}")

    def test_accepts_normal_repo_paths(self):
        for good in ("README.md", "tools/recomp.py", "runtime/linux/win32.c"):
            self.assertTrue(install_linux.safe_zip_rel(good), f"should accept {good!r}")


if __name__ == "__main__":
    unittest.main()
