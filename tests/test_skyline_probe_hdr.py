"""The build after HDR's install tests HDR's own plugins too (tools/skyline.py probe_hdr), and leaves everything as it was."""
from pathlib import Path
import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import mods
import skyline

QUIET = lambda _line: None


class ProbeHdrTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="skyline probe hdr ")
        self.addCleanup(self.tmp.cleanup)
        self.tree = Path(self.tmp.name)
        self.sky, self.hdr = self.tree / "dump/skyline", self.tree / "dump/hdr"
        self.sky.mkdir(parents=True)
        for n in ("hdr", "hdr-assets", "hdr-stages", "Mine"):
            (self.tree / "mods" / n).mkdir(parents=True)
        (self.sky / "mods_all.txt").write_text("Mine\nhdr\nhdr-assets\nhdr-stages\n")
        (self.sky / "plugins_all.txt").write_text("".join(f"{n}\t(standard) lib{n}.nro\n" for n in (
            "arcropolis", "stage_alts", "the_csk_collection")))
        (self.sky / "csk.json").write_text('["play"]')
        self.install("v1")
        skyline.write_list(str(self.tree), QUIET)
        skyline.write_mods_list(str(self.tree), QUIET)

    def install(self, version):
        self.hdr.mkdir(exist_ok=True)
        (self.hdr / "installed.json").write_text(json.dumps({"version": version}))

    def lists(self):
        return [(self.sky / n).read_text().split() for n in ("mods.txt", "plugins.txt")] + [(self.sky / "csk.json").read_text()]

    def run_it(self, fail=None):
        seen = []

        def probe(_tree, _log):
            seen.append(self.lists()[:2] + [mods.hdr_mode(mods.Tree(str(self.tree)).load())])
            (self.sky / "csk.json").write_text('["hdr"]')
            if fail:
                raise fail
        with mock.patch.object(skyline, "probe", probe):
            skyline.probe_hdr(str(self.tree), QUIET)
        return seen

    def test_once_a_release_in_hdr_mode_and_all_put_back(self):
        before = self.lists()
        self.assertEqual(before[0], ["Mine"])
        self.assertNotIn("stage_alts", before[1])
        want = [["hdr", "hdr-assets", "hdr-stages"], ["arcropolis", "stage_alts"], True]
        self.assertEqual(self.run_it(), [want])
        self.assertEqual(self.lists(), before)
        self.assertFalse(mods.hdr_mode(mods.Tree(str(self.tree)).load()))
        self.assertEqual(self.run_it(), [])
        self.install("v2")
        self.assertEqual(self.run_it(), [want])

    def test_a_failed_test_start_does_not_stop_the_build_and_is_tried_again(self):
        before = self.lists()
        for fail in (RuntimeError("synthetic"), OSError("synthetic"), mods.Error("synthetic")):
            self.assertEqual(len(self.run_it(fail)), 1)
            self.assertEqual(self.lists(), before)
            self.assertFalse(mods.hdr_mode(mods.Tree(str(self.tree)).load()))
        self.assertEqual(len(self.run_it()), 1)

    def test_hdr_mode_left_on_is_not_touched(self):
        # (an old version's marker holds every mod's switch from before HDR: hdr.py _restore_legacy puts them back)
        tree = mods.Tree(str(self.tree))
        for marker in ({"enabled": {"Mine": True, "hdr": False}}, {"workspace": True, "mods": ["hdr"]}):
            tree.save({**tree.load(), "hdr_only": marker})
            before = (self.tree / "mods/mods.json").read_bytes(), self.lists()
            self.assertEqual(self.run_it(), [])
            self.assertEqual(((self.tree / "mods/mods.json").read_bytes(), self.lists()), before)

    def test_any_other_stop_puts_all_back_too(self):
        before = self.lists()
        with self.assertRaises(KeyboardInterrupt):
            self.run_it(KeyboardInterrupt())
        self.assertEqual(self.lists(), before)

    def test_a_stop_at_any_write_is_seen_and_undone_before_a_plain_start(self):
        """The process ends for good at its n-th file change: what HdrInstall.cs MustLeave looks at is there, or nothing of
        HDR's is on; and what the launcher runs then (hdr-only off) puts the lists and the workspace back."""
        import arc_workspace as arc
        import hdr
        conf = self.tree / "dump/skyline/sd/ultimate/arcropolis/config/1/2"
        conf.mkdir(parents=True)
        for name, text in {"version": "1", "workspace": "Mine", "mod_cache": json.dumps([arc.mod_hash("Mine")]),
                           "workspace_list": json.dumps({"Default": "presets", "Mine": "mine"})}.items():
            (conf / name).write_text(text)
        view = mods.Tree(str(self.tree))
        view.save(view.load())
        arc.update(view, ["Mine", "hdr", "hdr-assets", "hdr-stages"], view.load(), QUIET)
        code = ("import os, sys; sys.path.insert(0, sys.argv[1]); import skyline\n"
                "left, real = [int(sys.argv[3])], os.replace\n"
                "def replace(a, b):\n    real(a, b); left[0] -= 1\n    if not left[0]: os._exit(9)\n"
                "os.replace = replace; skyline.probe = lambda *a: None\n"
                "skyline.probe_hdr(sys.argv[2], lambda _l: None)")
        play = lambda: (self.lists()[:2], (conf / "workspace").read_text())
        before, seen = play(), 0
        for n in range(1, 40):
            (self.hdr / "plugins_tested.txt").unlink(missing_ok=True)
            ended = subprocess.run([sys.executable, "-c", code, str(ROOT / "tools"), str(self.tree), str(n)], capture_output=True, text=True)
            must_leave = mods.hdr_mode(view.load()) or "hdr" in self.lists()[0]
            if ended.returncode == 0:
                break
            self.assertEqual(ended.returncode, 9, ended.stderr)
            self.assertTrue(must_leave or play() == before, f"stopped at write {n}: {play()}")
            if must_leave:
                seen += 1
                hdr.set_only(view, False, QUIET)
            self.assertEqual(play(), before, f"stopped at write {n}")
            self.assertFalse(mods.hdr_mode(view.load()))
        self.assertEqual(ended.returncode, 0, ended.stderr)
        self.assertEqual(play(), before)
        self.assertGreater(seen, 6)

    def test_without_hdr_nothing_is_started_or_written(self):
        (self.hdr / "installed.json").unlink()
        files = {f: f.read_bytes() for f in self.tree.rglob("*") if f.is_file()}
        self.assertEqual(self.run_it(), [])
        self.assertEqual({f: f.read_bytes() for f in self.tree.rglob("*") if f.is_file()}, files)

    def test_the_build_tests_hdr_before_it_asks_for_a_second_link(self):
        calls = []
        stale = iter([["main"], []])
        with mock.patch.multiple(skyline, sync=mock.DEFAULT, cache_mod_plugins=mock.DEFAULT, _note_left=mock.DEFAULT,
                                 game_link_reason=mock.Mock(return_value=None), stale_hooks=lambda _t: next(stale),
                                 probe_and_apply=lambda *_a: calls.append("play"), probe_hdr=lambda *_a: calls.append("hdr")):
            self.assertEqual(skyline.build(str(self.tree), 1, QUIET), 0)
        self.assertEqual(calls, ["play", "hdr", "play"])

    def test_a_build_cut_in_the_middle_leaves_its_file_and_one_that_ends_does_not(self):
        there = Path(self.tree, skyline.CHECK_OPEN)
        for end, raised, left in ((None, None, False), (RuntimeError("synthetic"), RuntimeError, False), (KeyboardInterrupt(), KeyboardInterrupt, True)):
            seen = []

            def start(*_a):
                seen.append(there.is_file())
                if end:
                    raise end
            with self.subTest(end=end), mock.patch.multiple(skyline, sync=mock.DEFAULT, cache_mod_plugins=mock.DEFAULT, _note_left=mock.DEFAULT, probe_hdr=mock.DEFAULT,
                                                            game_link_reason=mock.Mock(return_value=None), stale_hooks=mock.Mock(return_value=[]), probe_and_apply=start):
                if raised:
                    self.assertRaises(raised, skyline.build, str(self.tree), 1, QUIET)
                else:
                    self.assertEqual(skyline.build(str(self.tree), 1, QUIET), 0)
                self.assertEqual((seen, there.exists()), ([True], left))

    # What a start in HDR mode prints, in its order (HDR 0.50.12): the modules' lines come before the hooks in them.
    COMMON = "[ro] loaded lua2cpp_common at 0x72: 1 functions\n"
    HOOKS = "[skyline] A64HookFunction lua2cpp_common+0x10 -> hdr+0x20\n"
    ITEM = "[ro] loaded lua2cpp_item at 0x73: 1 functions\n"
    TITLE = "[skyline] A64HookFunction lua2cpp_item+0x10 -> hdr+0x30\nTransitioning to scene: 'TitleScene'\n"
    WHOLE = COMMON + HOOKS + ITEM + TITLE

    def test_a_test_start_that_fell_at_the_title_does_not_stop_play_hdr(self):
        tree, on = mods.Tree(str(self.tree)), {"workspace": True, "mods": ["hdr"]}
        fell = skyline.ProbeFell("synthetic")
        for marker, said, error, goes_on in (
                (on, self.WHOLE, fell, True),
                (on, self.COMMON, fell, False),   # (between the module's line and its last hook: the lists are partial)
                (on, self.COMMON + self.HOOKS, fell, False),
                (on, self.COMMON + self.HOOKS + self.ITEM, fell, False),
                (on, "LookupSymbol smashline_x: 0\n", fell, False),
                (on, self.WHOLE, RuntimeError("not from the start: the log is an older one's"), False),
                (None, self.WHOLE, fell, False)):
            state = tree.load()
            state.pop("hdr_only", None)
            tree.save({**state, **({"hdr_only": marker} if marker else {})})
            (self.sky / "probe.log").write_text(said)
            with self.subTest(said=said, error=error, marker=marker), \
                    mock.patch.multiple(skyline, sync=mock.DEFAULT, cache_mod_plugins=mock.DEFAULT, _note_left=mock.DEFAULT, probe_hdr=mock.DEFAULT,
                                        game_link_reason=mock.Mock(return_value=None), stale_hooks=mock.Mock(return_value=[]),
                                        probe_and_apply=mock.Mock(side_effect=error)):
                if goes_on:
                    self.assertEqual(skyline.build(str(self.tree), 1, QUIET), 0)
                else:
                    self.assertRaises(RuntimeError, skyline.build, str(self.tree), 1, QUIET)

    def test_after_the_install_a_start_that_fell_at_the_title_is_not_repeated(self):
        for said, error, again in ((self.COMMON + self.HOOKS, skyline.ProbeFell("synthetic"), 1), (self.WHOLE, RuntimeError("synthetic"), 1),
                                   (self.WHOLE, skyline.ProbeFell("synthetic"), 0)):
            before = self.lists()
            (self.sky / "probe.log").write_text(said)
            self.assertEqual(len(self.run_it(error)), 1)
            self.assertEqual(self.lists(), before)
            self.assertFalse(mods.hdr_mode(mods.Tree(str(self.tree)).load()))
            self.assertEqual((self.hdr / "plugins_tested.txt").exists(), not again)
        self.assertEqual(self.run_it(), [])

    def test_only_a_start_that_ended_with_a_code_is_one_that_fell(self):
        (self.sky / "plugins.txt").write_text("arcropolis\t(standard) libarcropolis.nro\n")
        exe = self.tree / "game.exe"
        exe.write_text("")
        for ran, kind in ((mock.Mock(return_value=mock.Mock(returncode=5)), skyline.ProbeFell),
                          (mock.Mock(side_effect=subprocess.TimeoutExpired("game", 180)), RuntimeError)):
            with mock.patch.object(skyline, "program", lambda _t: str(exe)), mock.patch.object(skyline.subprocess, "run", ran):
                with self.assertRaises(RuntimeError) as e:
                    skyline.probe(str(self.tree), QUIET)
            self.assertIs(type(e.exception), kind)


if __name__ == "__main__":
    unittest.main()
