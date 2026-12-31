"""The Mac's shader step (tools/mac/shader_ahead.py): made again after a build that was stopped, and what a full disk says."""
import builtins
import errno
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
if sys.platform != "darwin":
    raise unittest.SkipTest("macOS (Metal, fcntl, the Command Line Tools)")
_saved = list(sys.path), sys.modules.get("toolchain")
sys.path[:0] = [str(ROOT / "tools" / "mac"), str(ROOT / "tools")]
try:
    import build_game  # noqa: E402
    import build_mac  # noqa: E402
    import disk_room  # noqa: E402
    import shader_ahead  # noqa: E402
finally:   # (tools/linux has a toolchain too, and other tests stand one in for both)
    sys.path[:] = _saved[0]
    sys.modules.pop("build_mac", None)
    sys.modules.pop("toolchain", None)
    if _saved[1]:
        sys.modules["toolchain"] = _saved[1]


class ShaderTexts(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)

    def step(self, code=0, env=None, game=True):
        """(what mac_shader_texts runs, what it says)"""
        if game:
            (self.folder / "romfs.cfg").touch()
        with mock.patch.object(build_game, "MODULES", str(self.folder)), mock.patch.object(build_game, "log") as log, \
                mock.patch.dict(build_game.os.environ, env or {}), \
                mock.patch.object(build_game.subprocess, "run", return_value=mock.Mock(returncode=code)) as run:
            build_game.mac_shader_texts()
        return [c.args[0][1:] for c in run.call_args_list], " ".join(c.args[0] for c in log.call_args_list)

    def test_made_when_needed(self):
        ran, said = self.step()
        self.assertEqual((len(ran), ran[0][-1], said), (1, "--if-needed", ""))
        self.assertTrue(ran[0][0].endswith("shader_ahead.py"))
        self.assertIn("the next setup tries again", self.step(code=1)[1])   # (and the setup goes on)

    def test_not_asked_for(self):
        self.assertEqual(self.step(env={"SSBU_SHADER_AHEAD": "0"})[0], [])

    def test_no_game(self):
        self.assertEqual(self.step(game=False)[0], [])

    def test_a_program_up_to_date_does_not_leave_it_out(self):
        source = (ROOT / "tools" / "build_game.py").read_text(encoding="utf-8")
        self.assertIn("\n    if MACOS and current:\n        mac_shader_texts()\n", source)
        self.assertLess(source.index("    if data_check:   # (nothing was built)"), source.index("    if MACOS and current:\n"))

    def test_pack_on_a_full_disk(self):
        """No pack, half or whole: the renderer would take it, and --if-needed too."""
        names = []
        for i in range(3):
            (self.folder / f"{i}.metal").write_bytes(b"float4 " * 100)
            names.append((f"{i}.metal", bytes(24)))
        pack, real = str(self.folder / "ahead_m1.pack"), builtins.open

        def small(path, how="r", *a, **k):
            f = real(path, how, *a, **k)
            if "w" not in how:
                return f
            held, count = mock.MagicMock(wraps=f), [0]
            held.__enter__.return_value = held
            held.__exit__.side_effect = lambda *e: f.close()

            def write(data):
                count[0] += 1
                if count[0] > 2:
                    raise OSError(errno.ENOSPC, "No space left on device")
                return f.write(data)
            held.write.side_effect = write
            return held
        with mock.patch.object(shader_ahead, "open", small, create=True), self.assertRaises(OSError) as e:
            shader_ahead.write_texts(str(self.folder), names, pack, 2)
        self.assertEqual(e.exception.errno, errno.ENOSPC)
        self.assertFalse(Path(pack).exists())
        shader_ahead.write_texts(str(self.folder), names, pack, 2)
        self.assertEqual(Path(pack).read_bytes()[:12], b"OSMSLPK1\x03\0\0\0")


    def main(self, translator, free=50.0, unread=0):
        """shader_ahead.py --if-needed with this translator, on a tree of its own: (how it ended, the packs then there)"""
        cache = self.folder / "dump" / "shadercache"
        (self.folder / "dump" / "modules").mkdir(parents=True, exist_ok=True)
        cfg = self.folder / "dump" / "modules" / "romfs.cfg"
        if not cfg.exists():
            cfg.write_text("layered\n")
        exe = self.folder / "translator"
        exe.write_text("#!/bin/sh\n[ \"$3\" = --compute ] && exit 0\n" + translator)
        exe.chmod(0o755)
        keys = [(f"vs {i:016x}", f"vs_{i:016x}", bytes([i]) * 24) for i in range(40)]

        def pack(_programs, path):
            Path(path).write_bytes(b"-")
        self.ends, self.made = [], 0

        def find(*_a, **_k):
            self.made += 1
            return [], unread
        try:
            with mock.patch.object(shader_ahead, "build"), mock.patch.object(shader_ahead, "listed", return_value=keys), \
                    mock.patch.object(shader_ahead, "make", lambda _exe, *a, real=shader_ahead.make: real(str(exe), *a)), \
                    mock.patch.object(shader_ahead.subprocess, "run", return_value=mock.Mock(returncode=0, stdout="", stderr="")), \
                    mock.patch.object(shader_ahead.A, "Arc"), mock.patch.object(shader_ahead.S, "find_programs", side_effect=find), \
                    mock.patch.object(shader_ahead.S, "module_images"), mock.patch.object(shader_ahead.S, "write_pack", side_effect=pack), \
                    mock.patch.object(shader_ahead.S, "write_compute_pack", side_effect=pack), \
                    mock.patch.object(shader_ahead.D, "free_gb", return_value=free), \
                    mock.patch.object(shader_ahead.atexit, "register", side_effect=lambda f, *a: self.ends.append((f, a))), \
                    mock.patch.object(shader_ahead, "print", create=True), \
                    mock.patch.object(sys, "argv", ["shader_ahead.py", "--tree", str(self.folder), "--if-needed", "--jobs", "3"]):
                how = shader_ahead.main()
        except (SystemExit, OSError) as e:
            how = e
        for f, a in self.ends:
            f(*a)
        while shader_ahead.HELD:
            shader_ahead.HELD.pop().close()
        return how, sorted(p.name for p in cache.glob("*"))

    WHOLE = """while read kind hash; do echo text > "$2/m9_vs_$hash.metal"; echo "done vs $hash compiled 1"; done"""
    FAILS = """while read kind hash; do echo "done vs $hash failed 1"; done"""
    STOPS = "exit 3"
    ONE_BAD = """while read kind hash; do case $hash in *7) exit 3;; esac; echo text > "$2/m9_vs_$hash.metal"; echo "done vs $hash compiled 1"; done"""

    def test_one_program_that_stops_the_translator(self):
        """(0x07, 0x17 and 0x27 here: left out, and the other 37 are there)"""
        self.assertEqual(self.main(self.ONE_BAD), (0, ["ahead_m9.pack"]))
        self.assertEqual((self.folder / "dump" / "shadercache" / "ahead_m9.pack").read_bytes()[8:12], bytes([37, 0, 0, 0]))
        self.assertEqual((self.main(self.ONE_BAD)[0], self.made), (0, 0))

    def test_a_file_that_could_not_be_read(self):
        """(a disk's passing fault: what is there is packed, and the next setup looks again)"""
        self.assertEqual(self.main(self.WHOLE, unread=1), (0, ["ahead_m9.pack"]))
        self.assertEqual((self.main(self.WHOLE)[0], self.made), (0, 1))
        self.assertEqual((self.main(self.WHOLE)[0], self.made), (0, 0))

    def test_killed_with_a_file_that_could_not_be_read(self):
        """Wherever a run is killed while the programs are written, the next one does not take what is there for whole."""
        work, real = self.folder / "dump" / "aot", os.replace
        for at in ("before", "after"):
            work.mkdir(parents=True, exist_ok=True)
            (work / "programs.compute.pack").write_bytes(b"-")      # (an earlier one's, newer than the game's files)

            def killed(src, dst):
                if at == "after":
                    real(src, dst)
                raise KeyboardInterrupt
            with mock.patch.object(shader_ahead.S, "compute_pack", return_value=str(work / "programs.compute.pack")), \
                    mock.patch.object(shader_ahead.os, "replace", side_effect=killed), \
                    mock.patch.object(shader_ahead, "leave_nothing"), self.assertRaises(KeyboardInterrupt):
                self.main(self.WHOLE, unread=1)
            while shader_ahead.HELD:
                shader_ahead.HELD.pop().close()
            both = [work / "programs.pack", work / "programs.compute.pack"]
            self.assertFalse(all(p.exists() and p.stat().st_mtime > 0 for p in both), at)

    def test_no_pack_when_a_text_is_missing(self):
        """(it would be taken for a whole one, and the shaders left out made at their first draw for good)"""
        how, packs = self.main(self.FAILS, free=0.0)
        self.assertEqual((how.errno, packs), (errno.ENOSPC, []))
        for translator in (self.FAILS, self.STOPS):
            how, packs = self.main(translator)
            self.assertIsInstance(how, SystemExit)
            self.assertIn("could not be translated", str(how))
            self.assertEqual(packs, [])
        self.assertEqual(sorted(os.listdir(self.folder / "dump" / "aot")), ["shader_ahead.lock"])

    def test_made_once(self):
        self.assertEqual(self.main(self.WHOLE), (0, ["ahead_m9.pack"]))
        self.assertEqual(self.made, 1)
        cfg, pack = self.folder / "dump" / "modules" / "romfs.cfg", self.folder / "dump" / "shadercache" / "ahead_m9.pack"
        later = pack.stat().st_mtime + 60
        os.utime(cfg, (later, later))                   # (the mods' step: the same words, a newer date)
        self.assertEqual((self.main(self.WHOLE)[0], self.made), (0, 0))
        cfg.write_text("layered\nmore\n")
        os.utime(cfg, (0, 0))                           # (changed while the pack was being made: an older date)
        self.assertEqual((self.main(self.WHOLE)[0], self.made), (0, 1))

    def test_what_a_killed_run_left(self):
        self.main(self.WHOLE)
        left = self.folder / "dump" / "aot" / "texts.noindex"
        left.mkdir()
        (self.folder / "dump" / "shadercache" / "ahead_m8.pack.tmp").touch()
        self.assertEqual((self.main(self.WHOLE), self.made, left.exists()), ((0, ["ahead_m9.pack"]), 0, False))

    def test_two_at_once(self):
        """The second waits for the first, whose files stay."""
        import fcntl
        work = self.folder / "dump" / "aot"
        work.mkdir(parents=True)
        shader_ahead.alone(str(work))
        self.addCleanup(lambda: shader_ahead.HELD.pop().close())
        with open(work / "shader_ahead.lock", "w") as f, self.assertRaises(BlockingIOError):
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)


class ShadersMade(unittest.TestCase):
    """The set-up's last step: every listed shader compiled, by the launcher's own command (tests/test_mac_shader_state.py has the rest)."""
    def step(self, code=0, env=None, pack=True):
        with tempfile.TemporaryDirectory() as tree:
            cache = os.path.join(tree, "dump", "shadercache")
            os.makedirs(cache)
            if pack:
                open(os.path.join(cache, "ahead_m9.pack"), "wb").close()
            with mock.patch.object(build_game, "log") as log, mock.patch.dict(build_game.os.environ, env or {}), \
                    mock.patch.object(build_game.subprocess, "run", return_value=mock.Mock(returncode=code)) as run:
                build_game.mac_shaders_made(tree)
            for c in run.call_args_list:
                self.assertEqual((c.args[0][1:], c.kwargs["cwd"]), ([os.path.join(tree, "tools", "shader_aot.py"), "--priority", "high"], tree))
            return run.call_count, " ".join(c.args[0] for c in log.call_args_list)

    def test_made(self):
        ran, said = self.step()
        self.assertEqual(ran, 1)
        self.assertNotIn("not all", said)
        self.assertIn("before the game starts", self.step(code=10)[1])   # (and the setup goes on)

    def test_left_out(self):
        self.assertEqual(self.step(env={"SSBU_SHADER_READY": "0"}), (0, ""))
        self.assertEqual(self.step(pack=False), (0, ""))   # (no texts to compile)

    def test_after_the_rest(self):
        source = (ROOT / "tools" / "build_game.py").read_text(encoding="utf-8")
        self.assertIn("        mac_space_and_shaders()\n", source)

    def test_beside_the_files_stored_compressed(self):
        """Both at once, what the one says said after the other; with little room one after the other, and a fault of the one is not the other's."""
        for free, want in ((50.0, ["shaders", "space", "shaders over"]), (None, ["shaders", "space", "shaders over"]),
                           (3.0, ["space", "shaders", "shaders over"])):
            did, begun, spaced = [], threading.Event(), threading.Event()

            def space(tree=None, log=None):
                if log:
                    begun.wait(10)
                did.append("space")
                (log or build_game.log)("space said")
                spaced.set()

            def shaders():
                did.append("shaders")
                begun.set()
                self.assertTrue(spaced.wait(10))
                build_game.log("shaders said")
                did.append("shaders over")
            with mock.patch.object(disk_room, "free_gb", return_value=free), mock.patch.object(build_game, "mac_disk_space", space), \
                    mock.patch.object(build_game, "mac_shaders_made", shaders), mock.patch.object(build_game, "log") as log:
                build_game.mac_space_and_shaders()
            self.assertEqual(did, want, free)
            self.assertEqual([c.args[0] for c in log.call_args_list], ["space said", "shaders said"] if free == 3.0 else ["shaders said", "space said"])


class FullDisk(unittest.TestCase):
    ADVICE = "The build failed (see above). If the Mac ran out of memory, build with fewer jobs at a time: --jobs 3"

    def said(self, free):
        with mock.patch.object(sys, "argv", ["build_game.py"]), mock.patch.object(build_game, "MACOS", True), \
                mock.patch.object(build_game, "save_disk_apply", return_value={}), mock.patch.object(build_game, "log") as log, \
                mock.patch.object(build_game, "build", side_effect=build_game.Failed(self.ADVICE)), \
                mock.patch.object(disk_room, "on", return_value=True), mock.patch.object(disk_room, "free_gb", return_value=free):
            self.assertEqual(build_game.main(), 1)
        return log.call_args.args[0]

    def test_not_told_as_a_lack_of_memory(self):
        said = self.said(0.3)
        self.assertIn("The disk is full: only 0.3 GB are free", said)
        self.assertIn("The build failed", said)
        self.assertNotIn("memory", said)

    def link(self, out, free, there=50.0):
        """build_mac.py's exit code after a link that failed so, with this much room as it fails; there: before."""
        room = iter([there, free, 50.0, 50.0])
        texts = mock.Mock()
        with tempfile.TemporaryDirectory() as t, mock.patch.multiple(
                build_mac, OUT=t, FULL=False, SDL3_FRAMEWORK=t, modules=lambda: [1], use_tree=mock.Mock(), codecs=lambda: [],
                runtime_objects=lambda: [], library_sources=lambda: [], landing_source=lambda: ("", __file__), game_objects=lambda *a: [],
                run=lambda cmd: (1, out), shader_texts=mock.Mock(return_value=texts), print=mock.Mock(), create=True), \
                mock.patch.object(build_mac, "link", side_effect=lambda: build_mac.failed(out)), \
                mock.patch.object(sys, "argv", ["build_mac.py", "--link-only"]), mock.patch.object(disk_room, "on", return_value=True), \
                mock.patch.object(disk_room, "free_gb", side_effect=lambda _p: next(room)):
            (Path(t) / "Headers").mkdir()
            (Path(t) / "Headers" / "SDL.h").touch()
            code = build_mac.ended()
            self.assertEqual(build_mac.shader_texts.called, there > 4)
            self.assertEqual(texts.wait.called, there > 4)   # (not left running)
        return code

    def test_the_program_started_once_beside_the_texts(self):
        """(macOS looks it over then) after a link that worked, with the texts still being made; not waited for without end"""
        for there, linked, starts, slow in ((50.0, True, 1, False), (50.0, True, 1, True), (50.0, False, 0, False), (3.0, True, 1, False)):
            texts, first = mock.Mock(), mock.Mock()
            texts.wait.return_value = 0
            first.wait.side_effect = [build_mac.subprocess.TimeoutExpired("x", 30), 0] if slow else [0]
            with tempfile.TemporaryDirectory() as t, mock.patch.multiple(
                    build_mac, OUT=t, EXE="exe", FULL=False, SDL3_FRAMEWORK=t, modules=lambda: [1], use_tree=mock.Mock(), link=lambda: linked,
                    shader_texts=mock.Mock(return_value=texts), print=mock.Mock(), create=True), \
                    mock.patch.object(build_mac.subprocess, "Popen", return_value=first) as popen, \
                    mock.patch.object(sys, "argv", ["build_mac.py", "--link-only"]), mock.patch.object(disk_room, "free_gb", return_value=there):
                (Path(t) / "Headers").mkdir()
                (Path(t) / "Headers" / "SDL.h").touch()
                self.assertEqual(build_mac.ended(), 0 if linked else 1)
            self.assertEqual(popen.call_count, starts)
            self.assertEqual(first.kill.called, slow)
            if starts:
                self.assertEqual(popen.call_args.args[0][:2], ["exe", "--warm-shaders"])
                self.assertEqual(popen.call_args.args[0][-1], "check")

    def test_noted_as_the_link_fails(self):
        """(what is taken away after it leaves room: build_game.py would see a disk with space)"""
        self.assertEqual(self.link("ld: write() failed, errno=28 (No space left on device)", 5.0), disk_room.EXIT)
        self.assertEqual(self.link("ld: failed", 0.1), disk_room.EXIT)
        self.assertEqual(self.link("ld: symbol not found", 20.0), 1)
        self.assertEqual(self.link("ld: symbol not found", 3.0, there=3.0), 1)   # (little room: not both at once)

    def test_said_by_the_setup(self):
        with mock.patch.object(build_game.subprocess, "run", return_value=mock.Mock(returncode=disk_room.EXIT)), \
                mock.patch.object(build_game, "log"), mock.patch.object(disk_room, "said", return_value="an earlier run's"), \
                self.assertRaises(build_game.Failed) as e:
            build_game.run(["x"], self.ADVICE, {disk_room.EXIT: disk_room.FULL})
        self.ADVICE = str(e.exception)
        with mock.patch.object(build_game.subprocess, "run", return_value=mock.Mock(returncode=disk_room.EXIT)), \
                mock.patch.object(build_game, "log"), mock.patch.object(build_game, "MACOS", True), self.assertRaises(build_game.Failed) as e:
            for there in ("its own words", None):       # (the step that writes the C: recomp.py's text first)
                with mock.patch.object(disk_room, "said", return_value=there):
                    try:
                        build_game.run(["x"], "")
                    except build_game.Failed as f:
                        if there is None:
                            raise
                        self.assertEqual(str(f), there)
        self.assertEqual(str(e.exception), disk_room.FULL)
        for free in (0.2, 30):
            self.assertEqual(self.said(free).strip(), "ERROR: " + disk_room.FULL)

    def test_with_room_the_advice_stays(self):
        self.assertEqual(self.said(20).strip(), "ERROR: " + self.ADVICE)


if __name__ == "__main__":
    unittest.main()
