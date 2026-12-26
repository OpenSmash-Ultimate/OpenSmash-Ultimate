"""tools/linux/kit.py and install_linux.py's step_kit: the build kit is taken only when its file is the one this source
names, unpacked whole, and then the packages it stands for are not asked for."""
import contextlib
import hashlib
import io
import os
from pathlib import Path
import sys
import tarfile
import tempfile
import types
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools" / "linux"))
import install_linux as i  # noqa: E402
import kit  # noqa: E402

IMAGE_SYSTEM = i.image_system
ADDRESS = kit.URL   # (the tests put "" there, so that none of them downloads)

@unittest.skipUnless(sys.platform.startswith("linux"), "the Linux installer")
class KitTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.top = Path(tmp.name)
        self.file = self.top / "kit.tar.xz"
        with tarfile.open(self.file, "w:xz") as t:
            for name, text in ((kit.STAMP, kit.VERSION + "\n"), ("vkd3d-gen/vkd3d.txt", "vkd3d-2.1\n"), ("KIT.txt", "")):
                m = tarfile.TarInfo("linux-kit/" + name)
                m.size = len(text)
                t.addfile(m, io.BytesIO(text.encode()))
        env = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
        folder = str(self.top / "deps" / "linux-kit")
        for p in (mock.patch.dict(os.environ, {**env, "SSBU_KIT_FILE": str(self.file)}, clear=True),
                  mock.patch.multiple(kit, FOLDER=folder, PARSERS=folder + "/vkd3d-gen", URL="",
                                      SHA256=hashlib.sha256(self.file.read_bytes()).hexdigest()),
                  mock.patch.object(i, "image_system", lambda: True), mock.patch.object(i, "say_vulkan", lambda a: None)):
            p.start()
            self.addCleanup(p.stop)

    def packages(self, **options):
        a = types.SimpleNamespace(**{"dry_run": False, "host_packages": False, "no_packages": False, **options})
        real = i.shutil.which   # (a PC without the build's packages)
        with mock.patch.object(i.shutil, "which", lambda n, *r, **k: None if n in ("bison", "flex") else real(n, *r, **k)), \
                contextlib.redirect_stdout(io.StringIO()) as out:
            i.step_packages(a)
        return out.getvalue()

    def test_read_only_system_of_another_name(self):
        # (a SteamOS that does not call itself steamos: the kit, and never sudo)
        with mock.patch.object(i, "image_system", IMAGE_SYSTEM), mock.patch.object(i, "read_text", lambda p: "ID=holoiso\nID_LIKE=arch\n"), \
                mock.patch.object(i, "in_container", lambda: False), mock.patch.object(i, "read_only", lambda path="/usr": True), \
                mock.patch.object(i, "sudo_run", side_effect=AssertionError("sudo")):
            real = os.path.exists
            with mock.patch.object(i.os.path, "exists", lambda p: p != "/run/ostree-booted" and real(p)):
                self.assertIn("build kit", self.packages())
        self.assertTrue(kit.here())

    def test_unpacked_and_used(self):
        self.assertTrue(kit.offered())
        self.assertFalse(kit.here())
        out = self.packages()
        self.assertTrue(kit.here())
        self.assertIn("build kit", out)
        self.assertEqual(kit.parsers_of(), "vkd3d-2.1")
        self.assertTrue(i.build_ready(i.build_tools()))
        with mock.patch.object(i, "extract_part", side_effect=AssertionError("unpacked twice")):
            self.packages()

    def test_another_file_is_not_used(self):
        with open(self.file, "ab") as f:
            f.write(b"x")
        with self.assertRaises(i.Stop):
            self.packages()
        self.assertFalse(kit.here())

    def test_switched_off(self):
        self.packages()
        os.environ["SSBU_KIT"] = "0"
        self.assertFalse(kit.here() or kit.offered())

    def test_another_version_is_not_here(self):
        self.packages()
        with mock.patch.object(kit, "VERSION", "0"):
            self.assertFalse(kit.here())

    def test_only_where_the_system_is_an_image(self):
        class Asked(Exception):
            pass
        for image, options in ((False, {}), (True, {"host_packages": True})):
            with mock.patch.object(i, "image_system", lambda image=image: image), mock.patch.object(i, "step_kit", side_effect=AssertionError("the kit")), \
                    mock.patch.object(i, "served", side_effect=Asked):
                with self.assertRaises(Asked):
                    self.packages(**options)

    def test_downloaded_from_where_it_is_published(self):   # (no file on the PC: the address this source names)
        self.assertEqual(ADDRESS, "https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/download/linux-kit-test1/" + kit.NAME)
        data = self.file.read_bytes()
        self.file.unlink()
        asked = []

        def download(url, dest, what, sha256=None):
            asked.append((url, sha256))
            Path(dest).parent.mkdir(parents=True, exist_ok=True)
            Path(dest).write_bytes(data)
        with mock.patch.object(kit, "URL", ADDRESS), mock.patch.object(i, "TOOLCHAIN", str(self.top / "toolchain")), \
                mock.patch.object(i, "download", download):
            self.assertTrue(kit.offered())
            self.packages()
        self.assertEqual(asked, [(ADDRESS, kit.SHA256)])
        self.assertTrue(kit.here())

    def test_nowhere_to_have_it_from(self):
        self.file.unlink()
        self.assertFalse(kit.offered())


if __name__ == "__main__":
    unittest.main()
