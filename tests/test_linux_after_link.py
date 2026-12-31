"""tools/linux/after_link.py: the last of a first build done beside the shaders' preparation. What it says is said at the end of that
preparation, a failure too; one cut short is done then; the next build waits for it; and it is only for a first install with room."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tools" / "linux")]
if os.name == "posix":
    import after_link  # noqa: E402
    import objstore  # noqa: E402


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux only")
class AfterLink(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.tree, self.said = Path(tmp.name), []
        (self.tree / "build-linux" / "rt").mkdir(parents=True)
        (self.tree / "runtime").mkdir()
        (self.tree / "runtime" / "a.c").write_text("int a;\n")
        (self.tree / "build-linux" / "ssbu").write_bytes(b"program")
        (self.tree / "build-linux" / "rt" / "a.o").write_bytes(b"object" * 5000)
        self.log = self.tree / "build-linux" / "after_link.log"
        env = mock.patch.dict(os.environ)
        env.start()
        self.addCleanup(env.stop)
        for n in list(os.environ):
            if n.startswith(("SSBU_", "OPENSMASH_")):
                del os.environ[n]

    def finish(self, **kw):
        return after_link.finish(str(self.tree), self.said.append, **kw)

    def whole(self, inputs=True):
        self.assertEqual((self.tree / "build-linux" / "build_inputs.json").exists(), inputs)
        self.assertEqual([p.name for p in (self.tree / "build-linux" / "rt").iterdir()], ["a.o.zst"])
        self.assertFalse(self.log.exists())

    def test_done_beside_and_said_at_the_end(self):
        self.assertTrue(after_link.begin(str(self.tree)))
        self.assertTrue(self.finish())   # (waits for it)
        self.whole()
        self.assertEqual(len(self.said), 1)
        self.assertIn("1 objects stored compressed", self.said[0])
        self.assertFalse(self.finish())   # (once)

    def test_a_failure_is_said_as_by_the_build(self):
        (self.tree / "build-linux" / "rt").chmod(0o500)
        self.addCleanup((self.tree / "build-linux" / "rt").chmod, 0o700)
        if os.access(self.tree / "build-linux" / "rt", os.W_OK):
            self.skipTest("root writes everywhere")
        after_link.begin(str(self.tree))
        self.finish()
        self.assertEqual(len(self.said), 1)
        self.assertIn("(the objects stay as they are:", self.said[0])
        self.assertTrue((self.tree / "build-linux" / "rt" / "a.o").exists())

    def test_cut_short_is_said_and_done_then(self):
        self.log.write_text("half a li")
        self.finish()
        self.assertEqual(self.said[0], "half a li")
        self.assertIn("stopped before its end: done now", self.said[1])
        self.whole(inputs=False)

    def test_an_update_after_one_cut_short_is_still_built(self):
        """The PC went off beside the shaders, the sources were updated, and the shaders were prepared before the build."""
        import skyline
        exe, source = self.tree / "build-linux" / "ssbu", self.tree / "runtime" / "a.c"
        os.utime(exe, (time.time() - 60,) * 2)
        self.log.write_text("")
        source.write_text("int a, b;\n")   # (the update's)
        self.finish()
        self.assertIn("a.c", skyline.changed_source(str(self.tree), str(exe)) or "nothing to build")

    def test_a_traceback_is_not_the_end(self):
        with mock.patch.object(after_link, "work", side_effect=RuntimeError("no disk")):
            self.log.write_text("Traceback (most recent call last):\n")
            self.finish()
        self.assertIn("(it could not be done: no disk)", self.said)

    def test_the_next_build_waits(self):
        holder = subprocess.Popen([sys.executable, "-c", "import fcntl, sys, time\nf = open(sys.argv[1], 'w')\nfcntl.flock(f, fcntl.LOCK_EX)\n"
                                   "print('held', flush=True)\ntime.sleep(1)\nf.write('-- done --\\n')", str(self.log)], stdout=subprocess.PIPE)
        self.addCleanup(holder.stdout.close)
        holder.stdout.readline()
        t0 = time.monotonic()
        objstore.unpack(str(self.tree), self.said.append)
        self.assertGreater(time.monotonic() - t0, 0.7)
        holder.wait()
        self.assertEqual(self.said, [])

    def test_only_where_the_shaders_come_next(self):
        room = mock.patch.object(after_link.shutil, "disk_usage", return_value=mock.Mock(free=20 << 30))
        with room, mock.patch.object(after_link.os.path, "exists", return_value=False):
            self.assertTrue(after_link.beside("x", {"SSBU_SHADERS_EARLY": "1"}))
            self.assertFalse(after_link.beside("x", {}))
            self.assertFalse(after_link.beside("x", {"SSBU_SHADERS_EARLY": "1", "SSBU_AFTER_LINK_BESIDE": "0"}))
        with room, mock.patch.object(after_link.os.path, "exists", return_value=True):   # (a container)
            self.assertFalse(after_link.beside("x", {"SSBU_SHADERS_EARLY": "1"}))
        with mock.patch.object(after_link.shutil, "disk_usage", return_value=mock.Mock(free=3 << 30)), \
                mock.patch.object(after_link.os.path, "exists", return_value=False):
            self.assertFalse(after_link.beside("x", {"SSBU_SHADERS_EARLY": "1"}))

    def test_the_order_in_the_build(self):
        text = (ROOT / "tools" / "linux" / "build_linux.py").read_text(encoding="utf-8")
        body = text[text.index("\ndef main():"):]
        self.assertLess(body.index("after_link.beside("), body.index("early_shaders()"))   # (which takes SSBU_SHADERS_EARLY away)
        self.assertLess(body.index("ok = link()"), body.index("after_link.begin("))
        text = (ROOT / "tools" / "shader_aot.py").read_text(encoding="utf-8")
        self.assertIn("    finally:   # (stopped or failed: that work goes on, and is waited for)\n        build_ended()\n", text)


if __name__ == "__main__":
    unittest.main()
