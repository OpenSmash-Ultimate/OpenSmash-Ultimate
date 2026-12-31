"""macOS' answer to `shader_aot.py --state`, and the preparation the launcher runs for it (tools/mac/shader_state.py). Made-up files, and a
stand-in for the game's program: runs on every system."""
import contextlib
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tools" / "mac")]
import shader_aot as A  # noqa: E402
import shader_ready as R  # noqa: E402
import shader_state as S  # noqa: E402

MAC = (("Apple M2", "25C56"),)


class MacState(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.d = Path(folder.name)
        for name in ("runtime/gpu_shader_cache.h", "media/vulkan_pipelines.warm", "media/metal_pipelines.more"):
            (self.d / name).parent.mkdir(exist_ok=True)
            (self.d / name).write_bytes((ROOT / name).read_bytes() if name.endswith(".h") else b"x")
        self.program = Path(S.program(str(self.d)))
        self.program.parent.mkdir(parents=True)
        self.program.write_bytes(b"..metal_ready_%02d.marc..")
        self.cache = self.d / "dump" / "shadercache"
        self.cache.mkdir(parents=True)
        self.free = 9 << 30
        for p in (mock.patch.object(A, "ROOT", str(self.d)), mock.patch.object(A, "MACOS", True), mock.patch.object(R, "cards", lambda: list(self.mac)),
                  mock.patch.object(S, "free", lambda cache: self.free)):
            p.start()
            self.addCleanup(p.stop)
        self.mac = MAC
        if os.name == "nt":   # (no fcntl)
            p = mock.patch.object(S, "alone", lambda cache, waiting: contextlib.nullcontext(time.time()))
            p.start()
            self.addCleanup(p.stop)

    def said(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(A.say_state(), 0)
        return json.loads(out.getvalue())

    def prepare(self, body, texts="", **more):
        """The preparation, with `body` as the game's program."""
        with contextlib.redirect_stdout(io.StringIO()) as out:
            code = S.prepare(str(self.d), str(self.cache), command=[sys.executable, "-c", body], texts=[sys.executable, "-c", texts], **more)
        self.out = out.getvalue()
        return code

    ALL = "print('shaders: 512 of 1000 (51 %), about 1 min left', flush=True); print('shaders: 1000 of 1000 (100 %)'); print('1000 made, 0 not made')"

    def test_made_once_then_a_macos_update(self):
        s = self.said()
        self.assertEqual((s["state"], s["why"]), ("needed", "the shaders were not prepared yet"))
        self.assertEqual(self.prepare(self.ALL), 0)
        s = self.said()
        self.assertEqual((s["state"], s["missing"]), ("ready", {}))
        self.assertEqual(R.load(str(self.cache))["total"], 1000)
        self.mac = (("Apple M2", "25D10"),)
        s = self.said()
        self.assertEqual((s["state"], s["why"]), ("needed", "macOS is another version"))
        self.assertEqual(self.prepare(self.ALL), 0)
        self.assertEqual(self.said()["state"], "ready")
        self.mac = (("Apple M3", "25D10"),)
        self.assertEqual(self.said()["why"], "it is another Mac")

    def test_another_list_or_translator(self):
        for name in ("media/metal_pipelines.more", "media/vulkan_pipelines.warm", "runtime/gpu_shader_cache.h"):
            self.prepare(self.ALL)
            self.assertEqual(self.said()["state"], "ready", name)
            path = self.d / name
            path.write_bytes(path.read_bytes().replace(b"* 100 + 4)", b"* 100 + 5)") if name.endswith(".h") else b"y")
            self.assertEqual(self.said()["state"], "needed", name)

    def test_the_mac_cannot_be_asked_just_now(self):
        self.prepare(self.ALL)
        self.mac = ()
        self.assertEqual(self.said()["state"], "ready")

    def test_what_metal_refuses_is_counted_and_not_tried_at_every_start(self):
        self.assertEqual(self.prepare("print('shaders: 1000 of 1000 (100 %)'); print('997 made, 3 not made')"), 0)
        s = self.said()
        self.assertEqual((s["state"], s["missing"]), ("ready", {"refused": 3}))

    def test_a_disk_too_full_says_so_and_starts_nothing(self):
        self.free = 1 << 30
        self.assertEqual(self.prepare("open('ran', 'w')"), 10)
        self.assertFalse((self.d / "ran").exists())
        s = self.said()
        self.assertEqual((s["state"], s["code"], s["tries"]), ("failed", "disk_full", 1))
        self.assertIn("3 GB of free space are needed", s["why"])
        self.assertEqual(self.prepare(self.ALL), 10)
        self.assertEqual(self.said()["tries"], 2)
        self.free = 9 << 30
        self.assertEqual(self.prepare(self.ALL), 0)
        self.assertEqual((self.said()["state"], self.said()["tries"]), ("ready", 0))

    def test_failures_and_a_disk_that_fills_meanwhile(self):
        self.assertEqual(self.prepare("raise SystemExit(1)"), 1)
        self.assertEqual((self.said()["state"], self.said()["code"]), ("failed", "other"))
        self.assertEqual(self.prepare("import os; os._exit(134)"), 1)
        self.assertEqual(self.said()["tries"], 2)
        real, left = S.steps, iter([9 << 30, 1 << 20])
        with mock.patch.object(S, "free", lambda cache: next(left, 1 << 20)):
            self.assertEqual(self.prepare("raise SystemExit(1)"), 10)
        self.assertIs(S.steps, real)
        self.assertEqual(self.said()["code"], "disk_full")
        self.assertEqual(self.prepare(self.ALL, texts="raise SystemExit(1)"), 1)
        self.assertIn("texts", self.said()["why"])
        self.assertEqual(self.prepare(self.ALL, ), 0)

    def test_archives_that_stop_a_start(self):
        """(Apple's driver ended the program as it opened them: they go, the game makes the shaders itself, and nothing is tried again)"""
        body = f"import os, sys; open(r'{self.cache / 'metal_ready_00.marc'}', 'ab').close(); 'check' in sys.argv and STOP"
        with mock.patch.object(S.subprocess.Popen, "wait", autospec=True, side_effect=lambda p, *a, **k: -9 if "check" in p.args else 0):
            self.assertEqual(self.prepare(body.replace("STOP", "sys.exit(9)")), 0)
        self.assertFalse((self.cache / "metal_ready_00.marc").exists())
        self.assertEqual((self.said()["state"], self.said()["missing"]), ("ready", {"not_opened": 1}))
        self.assertEqual(self.prepare(body.replace("STOP", "0")), 0)
        self.assertTrue((self.cache / "metal_ready_00.marc").exists())
        self.assertEqual(self.said()["missing"], {})

    def test_a_check_that_says_not_all(self):
        body = "import sys; print('9 made, 2 not made'); sys.exit('check' in sys.argv)"
        self.assertEqual(self.prepare(body), 0)
        self.assertEqual((self.said()["state"], self.said()["missing"]), ("ready", {"refused": 2, "check": 1}))
        self.assertIn("not every shader came from", self.out)

    def test_a_check_that_hangs(self):
        """(the files stay, the log says why, and the player can play)"""
        with mock.patch.object(S, "STUCK_S", 0.5):
            self.assertIsNone(S.opened([sys.executable, "-c", "import time; time.sleep(30)"], str(self.d)))
        (self.cache / "metal_ready_00.marc").touch()
        with mock.patch.object(S, "opened", return_value=None):
            self.assertEqual(self.prepare(self.ALL), 0)
        self.assertTrue((self.cache / "metal_ready_00.marc").exists())
        self.assertEqual((self.said()["state"], self.said()["missing"]), ("ready", {"check_slow": 1}))
        self.assertIn("they are kept", self.out)

    def test_its_program_says_what_is_read_here(self):
        """(the pass's own words and codes, runtime/macos/gpu_metal_ready.h)"""
        source = (ROOT / "runtime" / "macos" / "gpu_metal_ready.h").read_text(encoding="utf-8")
        for words in ('"%s/metal_ready_%02u.%s"', '"shaders: %u of %u (%u %%), about', '%u not made\\n"', '"check"', '"rewarm"', '(%u %%), estimating the time left', 'ready_job.told >= 5000000000ull'):
            self.assertIn(words, source)
        self.assertEqual(S.NOT_MADE.search("shaders: all made in 382 s, 39 archives, 2 not made").group(1), "2")
        self.assertIsNone(S.LINE.search("shaders: 1024 pipelines are there, 20 to make, 8 threads"))
        self.assertEqual(S.LINE.search("shaders: 1024 of 19759 (5 %), about 7 min left").groups(), ("1024", "19759"))

    def test_switched_off(self):
        with mock.patch.dict(os.environ, {"SSBU_SHADER_READY": "0"}):
            self.assertEqual(self.said()["state"], "none")

    def test_no_metal_3_is_asked_about_once_for_each_macos(self):
        self.assertEqual(self.prepare("raise SystemExit(2)"), 0)
        s = self.said()
        self.assertEqual((s["state"], s["missing"]), ("ready", {"no_metal3": 1}))
        self.mac = (("Apple M2", "26A1"),)
        self.assertEqual(self.said()["state"], "needed")

    def test_a_program_without_the_pass(self):
        self.program.write_bytes(b"an older one")
        self.assertEqual(self.said()["state"], "none")
        self.assertEqual(self.prepare("open('ran', 'w')"), 0)
        self.assertFalse((self.d / "ran").exists())
        self.assertFalse((self.cache / "prepared.json").exists())

    def test_one_that_hangs_is_ended_and_one_that_writes_is_not(self):
        class Steps:
            steps = {"pipelines": [0, 0]}

            def progress(self, step, done, total, new):
                self.steps[step] = [done, total]
        with contextlib.redirect_stdout(io.StringIO()):
            t = time.time()
            self.assertEqual(S.make([sys.executable, "-c", "import time; print('shaders: 1 of 9', flush=True); time.sleep(30)"], str(self.d), str(self.cache), Steps(), 1.5, 0.2), (None, 0))
            self.assertLess(time.time() - t, 15)
            grows = ("import time\nf = open(r'" + str(self.cache / "metal_ready_00.marc") + "', 'wb', 0)\n"
                     "for i in range(30): f.write(b'x' * 100); time.sleep(0.1)\n")
            self.assertEqual(S.make([sys.executable, "-c", grows], str(self.d), str(self.cache), Steps(), 1.5, 0.2), (0, 0))

    def test_a_run_that_is_on_is_waited_for(self):
        run = R.Run(str(self.cache), S.parts(str(self.d), str(self.cache)))
        self.assertEqual(self.said()["state"], "running")
        run.stopped()
        s = self.said()
        self.assertEqual((s["state"], s["why"]), ("needed", "the preparation was not finished"))

    def test_the_tools_own_command(self):
        with mock.patch.object(sys, "argv", ["shader_aot.py", "--priority", "high"]), mock.patch.object(S, "prepare", return_value=0) as made, \
                mock.patch.object(A, "apply_priority"):
            self.assertEqual(A.main(), 0)
        made.assert_called_once_with(str(self.d), str(self.cache), False)


@unittest.skipUnless(sys.platform == "darwin", "macOS")
class ThisMac(unittest.TestCase):
    def test_its_name_and_a_process(self):
        [(name, build)] = R.cards_mac()
        self.assertTrue(name)
        self.assertRegex(build, r"^\d+[A-Z]\d+")
        me = R.born(os.getpid())
        self.assertLess(abs(time.time() - me), 86400)
        self.assertEqual(R.born(os.getpid()), me)
        self.assertEqual(R.born(999999), 0)


if __name__ == "__main__":
    unittest.main()
