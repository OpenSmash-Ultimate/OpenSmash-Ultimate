import importlib.util
from pathlib import Path
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


class SideBySideTests(unittest.TestCase):
    def test_builder_puts_the_launcher_in_opensmash_exe(self):
        spec = importlib.util.spec_from_file_location("build_avalonia", ROOT / "tools/build_avalonia.py")
        builder = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(builder)
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            builder.ROOT = root
            production = root / "OpenSmash.exe"
            production.write_bytes(b"the old launcher")
            package = root / "package"
            package.mkdir()
            (package / "OpenSmash.Avalonia.exe").write_bytes(b"the new launcher")
            installed = builder.install(package, "win-x64")
            self.assertEqual(installed, production)
            self.assertEqual(production.read_bytes(), b"the new launcher")
            self.assertEqual(sorted(p.name for p in root.iterdir()), ["OpenSmash.exe", "package"])

    def test_existing_frontends_and_tests_are_retained(self):
        for name in [
            "OpenSmash.Launcher/LauncherForm.cs",
            "OpenSmash.Launcher/InstallerForm.cs",
            "OpenSmash.Launcher/FirstRunForm.cs",
            "OpenSmash.Launcher/RemapPage.cs",
            "OpenSmash.Launcher/ProjectSetup.cs",
            "tools/weblauncher/launcher.py",
            "tools/launcher.ps1",
            ".github/workflows/launcher-release.yml",
            ".github/ISSUE_TEMPLATE/bug_report.yml",
            "tests/launcher_settings/Program.cs",
            "tests/launcher_localization/Program.cs",
            "tests/test_weblauncher.py",
            "tests/test_launcher_ini.py",
        ]:
            with self.subTest(path=name):
                self.assertTrue((ROOT / name).is_file())
