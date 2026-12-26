"""tools/os_mods.py's picture_of: the picture a mod brings, whole, for the launcher's large view of the picked mod."""
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools"))
import os_mods  # noqa: E402


class Picture(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.folder = self.temporary.name

    def add(self, name):
        path = os.path.join(self.folder, name)
        with open(path, "wb") as f:
            f.write(b"x")
        return path

    def test_none(self):
        self.add("info.toml")
        self.assertEqual(os_mods.picture_of(self.folder), "")

    def test_webp_comes_first(self):
        self.add("preview.png")
        webp = self.add("preview.webp")
        self.assertEqual(os_mods.picture_of(self.folder), webp)

    def test_a_folder_is_no_picture(self):
        os.mkdir(os.path.join(self.folder, "preview.webp"))
        jpg = self.add("preview.jpg")
        self.assertEqual(os_mods.picture_of(self.folder), jpg)


if __name__ == "__main__":
    unittest.main()
