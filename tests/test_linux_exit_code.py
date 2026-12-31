"""The Linux launchers (tools/linux/bundle) end with the game's own exit code, so that the OpenSmash launcher can say when the
game crashed; a normal close, an end from outside and a game that started itself again are no crash."""
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
BASH = shutil.which("bash")
if BASH and "system32" in BASH.lower():   # (Windows' own is another system's)
    BASH = None
STOPPED = "The game stopped with an error"


@unittest.skipUnless(BASH, "needs bash")
class ExitCodeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="exit code ")
        self.addCleanup(self.tmp.cleanup)
        self.top = Path(self.tmp.name)
        shutil.copytree(ROOT / "tools" / "linux" / "bundle", self.top / "bundle")
        common = self.top / "bundle" / "scripts" / "common.sh"
        with open(common, "a", encoding="utf-8", newline="\n") as f:   # (no game data and no libraries here)
            f.write("\nfind_game_data() { :; }\ncheck_libraries() { :; }\ngo_online() { :; }\n")

    def run_game(self, body, script="run.sh", stdin="", args=()):
        """script on a made-up game: what it returned, what it said, and the game's log."""
        game = self.top / "game.sh"
        game.write_bytes(b"#!/usr/bin/env bash\n" + body.encode() + b"\n")
        game.chmod(0o755)
        r = subprocess.run([BASH, str(self.top / "bundle" / script).replace(os.sep, "/"), *args], capture_output=True, text=True, input=stdin, timeout=60,
                           env={**os.environ, "SSBU_GAME_DIR": self.top.as_posix(), "SSBU_EXE": "./game.sh", "USER": "tester"})
        return r.returncode, r.stdout, (self.top / "build" / "play.log").read_text()

    def test_the_games_own_code(self):
        for script in ("run.sh", "run-offline.sh"):
            for code in (0, 1, 3, 5, 6):   # (closed; a missing file; it stopped itself; it crashed: runtime/host.c)
                with self.subTest(script=script, code=code):
                    got, said, log = self.run_game(f'echo "the game: $*"; echo "to stderr" >&2; exit {code}', script, args=("--trace",))
                    self.assertEqual(got, code)
                    self.assertIn("--status 30", log)
                    self.assertIn("--trace", log)
                    self.assertIn("to stderr", log)
                    self.assertIn("to stderr", said)   # (the terminal, or the OpenSmash launcher's log, too)
                    self.assertEqual(STOPPED in said, code != 0)
                    self.assertNotIn(STOPPED, log)

    def test_ended_by_a_signal(self):
        for name, code, crash in (("SEGV", 139, True), ("ABRT", 134, True), ("KILL", 137, False), ("TERM", 143, False), ("INT", 130, False), ("HUP", 129, False)):
            with self.subTest(name):
                got, said, _log = self.run_game(f"kill -{name} $$; sleep 5; exit 0")
                self.assertEqual(got, code)
                self.assertEqual(STOPPED in said, crash)

    def test_started_again_from_its_settings(self):
        """A changed language: the game puts itself in its own place (runtime/hle_settings.c settings_restart: execv)."""
        again = 'if [ -z "$SECOND" ]; then echo "starting the game again"; SECOND=1 exec "$0" "$@"; fi; echo "second start"; exit '
        got, said, log = self.run_game(again + "0")
        self.assertEqual((got, STOPPED in said), (0, False))
        self.assertEqual(log.split("\n")[:2], ["starting the game again", "second start"])
        self.assertEqual(self.run_game(again + "5")[0], 5)   # (and a crash after it is the second one's)

    def test_host_and_join(self):
        (self.top / "netplay_address.txt").write_text("stale")
        ask = "\n\n\n"
        for script in ("host-netplay.sh", "join-netplay.sh"):
            for code in (0, 5):
                with self.subTest(script=script, code=code):
                    got, said, _log = self.run_game(f'echo x > netplay_address.txt; exit {code}', script, "203.0.113.7\n" + ask if script[0] == "j" else ask)
                    self.assertEqual((got, STOPPED in said), (code, code != 0))


if __name__ == "__main__":
    unittest.main()
