"""Regression tests for path traversal, Zip-Slip, and CI expression-injection hardening."""
import os
import sys
import tempfile
import unittest
import unittest.mock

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
        for bad in ("..", "../outside", "a/b", "a\\b", ".", "/tmp/evil", ""):
            code, removed = self._run_remove(bad)
            self.assertNotEqual(code, 0, f"expected non-zero exit for {bad!r}")
            self.assertEqual(removed, [], f"must not remove anything for {bad!r}")
            self.assertTrue(os.path.isdir(self.outside))

    def test_allows_normal_mod_folder_name(self):
        os.makedirs(os.path.join(self.tree.mods, "cool_skin"), exist_ok=True)
        code, removed = self._run_remove("cool_skin")
        self.assertEqual(code, 0)
        self.assertEqual(removed, [os.path.join(self.tree.mods, "cool_skin")])


class InstallLinuxSafeZipRelTest(unittest.TestCase):
    def test_rejects_unsafe_zip_paths(self):
        for bad in ("", ".", "..", "../outside.txt", "a/../b", "/etc/passwd", "a\\b", "a\x00b", "a//b"):
            self.assertFalse(install_linux.safe_zip_rel(bad), f"should reject {bad!r}")

    def test_accepts_normal_repo_paths(self):
        for good in ("README.md", "tools/recomp.py", "runtime/linux/win32.c"):
            self.assertTrue(install_linux.safe_zip_rel(good), f"should accept {good!r}")


if __name__ == "__main__":
    unittest.main()
