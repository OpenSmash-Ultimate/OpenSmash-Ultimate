"""What the shared launcher carries: its packages and what it embeds. A launcher is opened to start a game, so each of them
is a choice somebody made, not something that came along with a change.

Source-only. A limit that is reached is no bug: say in the pull request what the addition is for and what it weighs in the
published program (tools/publish_avalonia.py; tests/test_avalonia_published.py prints and limits that size), then raise it here."""
from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parents[1]

# (2026-12-25, published for win-x64: 81 MB in one file. About 18 MB of it are these packages and .NET as programs, 34 MB the
# same compiled ahead of time for the start, 19 MB Skia, ANGLE and HarfBuzz. System.Drawing.Common, which was here for a second
# way of painting on Windows that only served to compare with, made it 2.8 MB more and is gone.)
PACKAGES = {
    "OpenSmash.Avalonia/OpenSmash.csproj": {"Avalonia.Desktop", "Avalonia.Themes.Fluent", "Avalonia.Controls.WebView"},
    "OpenSmash.Core/OpenSmash.Core.csproj": {"System.Security.Cryptography.ProtectedData"},
}
# bytes, as they are in the repository: (now, the most)
ASSETS = (1_173_767, 1_250_000)    # fonts, the emblem and the Browse mods page: OpenSmash.Avalonia/Assets
# (1,200,000 until 2026-12-29: 0.6.4's new texts, in six languages, are the rooms' direct connections and who then sees a
# player's IP address, "Always use the relay", and the shaders' preparation before Play: 12.9 KB, 1% more)
# (1,250,000 until 2027-01-01: 0.6.8's new texts, in six languages, say why a match with different mods can't be played and
# which mods those are, what to do when the installed game's folder can't be found or the launcher is older than the game, and
# that a refused online pass may be the PC's clock: 8.5 KB, 0.7% more)
LOCALES = (1_253_399, 1_300_000)   # every language's texts: locales/*.json


def packages(project):
    return set(re.findall(r'<PackageReference\s+Include="([^"]+)"', (ROOT / project).read_text(encoding="utf-8")))


class LauncherWeightTests(unittest.TestCase):
    def test_no_package_came_along(self):
        for project, known in PACKAGES.items():
            self.assertEqual(packages(project), known,
                             f"{project}: a package was added or removed. CONTRIBUTING.md: no new dependencies without "
                             "discussion; then list it in tests/test_avalonia_weight.py with what it weighs")

    def test_embedded_files_stay_small(self):
        assets = sum(f.stat().st_size for f in (ROOT / "OpenSmash.Avalonia" / "Assets").iterdir()
                     if f.suffix in (".ttf", ".png", ".html"))
        locales = sum(f.stat().st_size for f in (ROOT / "locales").glob("*.json"))
        print(f"embedded: Assets {assets} bytes (limit {ASSETS[1]}), locales {locales} (limit {LOCALES[1]})")
        self.assertLessEqual(assets, ASSETS[1], "OpenSmash.Avalonia/Assets grew past its limit")
        self.assertLessEqual(locales, LOCALES[1], "locales/*.json grew past their limit")

    def test_every_embedded_asset_is_named(self):
        # (a file dropped into Assets is embedded by the project's *.ttf pattern without anybody deciding it)
        fonts = sorted(f.name for f in (ROOT / "OpenSmash.Avalonia" / "Assets").glob("*.ttf"))
        self.assertEqual(fonts, ["Anton-Regular.ttf", "CascadiaMono.ttf", "MPLUS1p-Black.ttf", "MPLUS1p-ExtraBold.ttf",
                                 "MPLUS1p-Medium.ttf"])


if __name__ == "__main__":
    unittest.main()
