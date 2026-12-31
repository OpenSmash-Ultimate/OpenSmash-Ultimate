"""The published launcher itself (tools/publish_avalonia.py: trimmed, compiled ahead of time, one file) starts, shows its first
page and answers. The checks in tests/desktop run a plain build, which hides a part that the trimming took away.

Needs a window system and a published launcher: dist/avalonia/<rid>, or the program that OPENSMASH_PUBLISHED names. Skipped
without one. Prints how long each start took (docs/AVALONIA-LAUNCHER.md, OPENSMASH_START_TIMES)."""
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import time
import unittest


ROOT = Path(__file__).resolve().parents[1]
STARTS = 5
# The most the one file may weigh, in bytes. 2026-12-25: 81,197,269 on Windows and 86,042,780 on Linux, published on Linux. Past
# it, find what came along (tests/test_avalonia_weight.py lists what is meant to be in it) before raising it. macOS is a folder.
# Raised the same day: 83,507,691 and 88,344,521 with Mods' Downloads page, the Start sign and the new checks of a start. No library came along.
# Raised 2026-12-27 with what 0.6.4 brought to this launcher: 87.1 MB on Windows and 91.4 MB on Linux. Most of the 3.5 MB on Windows is
# our own code, compiled ahead (the shaders before Play, the test version's data, crashes, the launcher that replaces itself); 1.8 MB is
# .NET's XML, which reads a crash in Windows' event log (OpenSmash.Core/FaultEvent.cs), and 0.6 MB the D-Bus of Linux' power profiles.
HEAVIEST = {"win32": 88_200_000, "linux": 92_400_000}


def published():
    if os.environ.get("OPENSMASH_PUBLISHED"):
        return Path(os.environ["OPENSMASH_PUBLISHED"])
    dist = ROOT / "dist" / "avalonia"
    if sys.platform == "win32":
        return dist / "win-x64" / "OpenSmash.Avalonia.exe"
    if sys.platform == "darwin":
        rid = "osx-arm64" if platform.machine() == "arm64" else "osx-x64"
        return dist / rid / "OpenSmash.Avalonia.app" / "Contents" / "MacOS" / "OpenSmash.Avalonia"
    return dist / "linux-x64" / "OpenSmash.Avalonia"


def stand_in(root):
    """a project folder that counts as built, without a game: the launcher opens on Play"""
    for folder in ("tools", "runtime", "config", "mods", "build"):
        (root / folder).mkdir()
    game = {"win32": "build/ssbu.exe", "darwin": "build-mac/OpenSmash.app/Contents/MacOS/ssbu"}.get(sys.platform, "build-linux/ssbu")
    (root / game).parent.mkdir(parents=True, exist_ok=True)
    (root / game).write_bytes(b"stand-in")


class PublishedLauncherTests(unittest.TestCase):
    def setUp(self):
        self.program = published()
        if not self.program.is_file():
            self.skipTest("no published launcher")
        if sys.platform.startswith("linux") and not os.environ.get("DISPLAY"):
            self.skipTest("no display")

    def start(self, root, times):
        """one start; the line it wrote, as {step: milliseconds}"""
        before = times.read_text().count("\n") if times.exists() else 0
        log = root.parent / "output.txt"
        with log.open("wb") as output:
            launcher = subprocess.Popen([str(self.program), "--project", str(root)], stdout=output, stderr=output,
                                        env={**os.environ, "OPENSMASH_START_TIMES": str(times)})
            try:
                end = time.monotonic() + 60
                while not (times.exists() and times.read_text().count("\n") > before):
                    self.assertIsNone(launcher.poll(), "the launcher ended: " + log.read_text(errors="replace")[-2000:])
                    self.assertLess(time.monotonic(), end, "no first page after a minute: " + log.read_text(errors="replace")[-2000:])
                    time.sleep(.05)
                time.sleep(2)   # (the opening, and what is asked for after it)
                self.assertIsNone(launcher.poll(), "the launcher ended after its first page: " + log.read_text(errors="replace")[-2000:])
            finally:
                launcher.kill()
                launcher.wait()
        words = times.read_text().splitlines()[-1].split()
        return dict(zip(words[::2], map(int, words[1::2])))

    def test_starts_and_answers(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            root = Path(temporary) / "project"
            root.mkdir()
            stand_in(root)
            times = Path(temporary) / "times.txt"
            for i in range(STARTS):
                took = self.start(root, times)
                print("start", i + 1, " ".join(f"{step} {ms}" for step, ms in took.items()))
                self.assertIn("answers", took)
            self.assertFalse((root / "build" / "launcher_crash.log").exists())

    def test_weight(self):
        size = self.program.stat().st_size
        print("the published launcher:", size, "bytes")
        if sys.platform in HEAVIEST:
            self.assertLessEqual(size, HEAVIEST[sys.platform], "the published launcher grew past its limit")


if __name__ == "__main__":
    unittest.main()
