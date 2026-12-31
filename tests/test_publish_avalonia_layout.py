"""tools/publish_avalonia.py's layout when --layout is not given (#542): folder for macOS, where a compressed
single-file .NET 8 launcher crashed at start on Apple Silicon, single-file elsewhere; OPENSMASH_MAC_SINGLE_FILE=1
keeps the single file on macOS too. No publish is run."""
import importlib.util
from pathlib import Path
import shutil
import sys
import tarfile
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("publish_avalonia", ROOT / "tools" / "publish_avalonia.py")
publish = importlib.util.module_from_spec(spec)
spec.loader.exec_module(publish)


class DefaultLayout(unittest.TestCase):
    def test_macos_gets_the_folder(self):
        for rid in ("osx-arm64", "osx-x64"):
            self.assertEqual(publish.default_layout(rid, {}), "folder", rid)

    def test_windows_and_linux_keep_the_single_file(self):
        for rid in ("win-x64", "linux-x64"):
            self.assertEqual(publish.default_layout(rid, {}), "single-file", rid)
            self.assertEqual(publish.default_layout(rid, {"OPENSMASH_MAC_SINGLE_FILE": "1"}), "single-file", rid)

    def test_switch_keeps_the_old_default_on_macos(self):
        self.assertEqual(publish.default_layout("osx-arm64", {"OPENSMASH_MAC_SINGLE_FILE": "1"}), "single-file")
        self.assertEqual(publish.default_layout("osx-arm64", {"OPENSMASH_MAC_SINGLE_FILE": "0"}), "folder")

    def test_every_rid_has_a_layout(self):
        for rid in publish.RIDS:
            self.assertIn(publish.default_layout(rid, {}), ("single-file", "folder"), rid)


class MacSignature(unittest.TestCase):
    """The app of a release is signed whole, and a signature that is not right stops the publish."""

    def test_signed_then_checked(self):
        asked = []
        publish.sign_mac("X.app", lambda *a: asked.append(a))
        self.assertEqual(asked, [("--force", "--deep", "--sign", "-", "X.app"), ("--verify", "X.app")])

    def test_a_wrong_signature_stops_the_publish(self):
        for bad in ("--force", "--verify"):
            with self.assertRaisesRegex(ValueError, "not right"):
                publish.sign_mac("X.app", lambda *a: "no" if a[0] == bad else None)

    def test_the_archive_is_checked_unpacked(self):
        with tempfile.TemporaryDirectory() as d:
            program = Path(d) / "in" / "OpenSmash.Avalonia.app" / "Contents" / "MacOS" / "OpenSmash.Avalonia"
            program.parent.mkdir(parents=True)
            program.write_bytes(b"x")
            archive = Path(d) / "a.tar.gz"
            with tarfile.open(archive, "w:gz") as t:
                t.add(Path(d) / "in", arcname=".")
            seen = []

            def there(*a):
                seen.append((a[0], (Path(a[1]) / "Contents" / "MacOS" / "OpenSmash.Avalonia").read_bytes()))
            publish.check_mac_archive(archive, there)
            self.assertEqual(seen, [("--verify", b"x")])
            with self.assertRaisesRegex(ValueError, "did not come through"):
                publish.check_mac_archive(archive, lambda *a: "no")

    def test_the_program_is_alone_in_macos(self):
        with tempfile.TemporaryDirectory() as d:
            made, target = Path(d) / "made", Path(d) / "X.app" / "Contents" / "MacOS"
            (made / "sub").mkdir(parents=True)
            for name in ("OpenSmash.Avalonia.dll", "a.dylib", "sub/OpenSmash.Avalonia"):
                (made / name).write_bytes(b"x")
            (made / "OpenSmash.Avalonia").write_bytes(b"..OpenSmash.Avalonia.dll\0\0")
            with self.assertRaisesRegex(ValueError, "does not look"):
                publish.place_mac(made, "OpenSmash.Avalonia", target)
            self.assertFalse(target.exists())
            (made / "OpenSmash.Avalonia").write_bytes(b"..../Resources/app/OpenSmash.Avalonia.dll\0\0")
            publish.place_mac(made, "OpenSmash.Avalonia", target)
            contents = target.parent
            self.assertEqual(sorted(p.relative_to(contents).as_posix() for p in contents.rglob("*") if p.is_file()),
                             ["MacOS/OpenSmash.Avalonia", "Resources/app/OpenSmash.Avalonia.dll", "Resources/app/a.dylib", "Resources/app/sub/OpenSmash.Avalonia"])

    @unittest.skipUnless(sys.platform == "darwin", "needs macOS's codesign")
    def test_with_codesign_itself(self):
        import plistlib
        with tempfile.TemporaryDirectory() as d:
            contents = Path(d) / "X.app" / "Contents"
            (contents / "MacOS").mkdir(parents=True)
            (contents / "Resources").mkdir()
            shutil.copyfile("/bin/echo", contents / "MacOS" / "x")
            (contents / "MacOS" / "x").chmod(0o755)
            (contents / "Resources" / "a.txt").write_text("a")
            with (contents / "Info.plist").open("wb") as f:
                plistlib.dump({"CFBundleExecutable": "x", "CFBundleIdentifier": "org.x", "CFBundlePackageType": "APPL"}, f)
            publish.sign_mac(contents.parent)
            (contents / "Resources" / "a.txt").write_text("b")
            self.assertIsNotNone(publish.codesign("--verify", str(contents.parent)))


if __name__ == "__main__":
    unittest.main()
