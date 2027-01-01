"""Whether Play may open: dump/shadercache/prepared.json and `tools/shader_aot.py --state` (tools/shader_ready.py)."""
import collections
import contextlib
import errno
import io
import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S   # noqa: E402
import shader_ready as R   # noqa: E402

PARTS = {"files": [["SHADER_CACHE_VERSION", "10"]], "list": "aaaa", "cards": ["1002:73bf"], "driver": ["32.0"], "draws": "vulkan", "exe": "c:/x/ssbu.exe"}


class Folder(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.d = d.name

    def path(self):
        return os.path.join(self.d, R.FILE)

    def state(self, **parts):
        return R.answer(self.d, dict(PARTS, **parts))


class Answers(Folder):
    def test_nothing_there(self):
        self.assertEqual(self.state()["state"], "needed")

    def test_a_run_and_its_end(self):
        run = R.Run(self.d, PARTS)
        self.assertEqual(self.state()["state"], "running")
        self.assertEqual(run.end(), 0)
        self.assertEqual(self.state()["state"], "ready")
        self.assertEqual(os.path.getsize(self.path()), R.SIZE)

    def test_whatever_changes_it_is_needed_again_and_says_why(self):
        R.Run(self.d, PARTS).end()
        for part, new, word in (("driver", ["33.0"], "driver"), ("cards", ["10de:2489"], "card"), ("list", "bbbb", "list"),
                                ("files", [], "files"), ("draws", "direct3d11", "renderer"), ("exe", "d:/ssbu.exe", "folder")):
            s = self.state(**{part: new})
            self.assertEqual(s["state"], "needed", part)
            self.assertIn(word, s["why"])

    def test_a_file_cut_in_half_or_not_ours(self):
        R.Run(self.d, PARTS).end()
        data = Path(self.path()).read_bytes()
        for bad in (data[:40], b"", b"\0" * 1024, b"[1, 2]", b'{"state": "what"}', b"\xff\xfe\x00"):
            Path(self.path()).write_bytes(bad)
            self.assertEqual(self.state()["state"], "needed", bad[:20])

    def test_what_could_not_be_made_is_counted_by_its_cause(self):
        """--state says ready with it, and how many and why; the names are in a file of their own; the next preparation that finds
        nothing missing takes both away."""
        run = R.Run(self.d, PARTS)
        run.missing({"no_file": 2, "refused": 0, "driver_stops": 1, "not_loaded": 0}, ["pipeline a", "pipeline b", "pipeline c"])
        self.assertEqual(self.state()["missing"], {})   # (not while it runs)
        run.end()
        s = self.state()
        self.assertEqual((s["state"], s["missing"]), ("ready", {"no_file": 2, "driver_stops": 1}))
        names = os.path.join(self.d, R.NAMES)
        with open(names, encoding="utf-8") as f:
            self.assertEqual(f.read(), "pipeline a\npipeline b\npipeline c\n")
        R.Run(self.d, PARTS).end()   # (a run that finds the pipelines made)
        self.assertEqual(self.state()["missing"], {"no_file": 2, "driver_stops": 1})
        run = R.Run(self.d, PARTS)
        run.missing({"no_file": 0, "refused": 0, "driver_stops": 0, "not_loaded": 0}, [])
        run.end()
        self.assertEqual((self.state()["missing"], os.path.exists(names)), ({}, False))

    def test_programs_that_cannot_be_translated_have_a_count_of_their_own(self):
        run = R.Run(self.d, PARTS)
        run.missing({R.UNTRANSLATED: 1}, ["vs 1"])
        run.missing({"no_file": 2}, ["pipeline a", "pipeline b"])
        run.end()
        self.assertEqual((self.state()["state"], self.state()["missing"]), ("ready", {R.UNTRANSLATED: 1, "no_file": 2}))
        names = Path(self.d, R.NAMES)
        self.assertEqual(names.read_text(encoding="utf-8").splitlines(), ["program vs 1", "pipeline a", "pipeline b"])
        run = R.Run(self.d, PARTS)   # (the translator is asked each time: it can now, and the pipelines were not made again)
        run.missing({R.UNTRANSLATED: 0}, [])
        run.end()
        self.assertEqual(self.state()["missing"], {"no_file": 2})
        self.assertEqual(names.read_text(encoding="utf-8").splitlines(), ["pipeline a", "pipeline b"])

    def pass_with(self, outcomes):
        """A pass of the SPIR-V in which each key gets this outcome, and how the run then ends: (its exit code, --state's answer)."""
        keys = [S.Key("vs", f"{i:016x}", None, 1) for i in range(len(outcomes))]
        cache = os.path.join(self.d, "dump", "shadercache")
        os.makedirs(cache)

        def serve(_exe, _pack, _cache, todo, *_a, answered, **_k):
            for k, o in zip(todo, outcomes):
                answered(k.key, o)
            return dict(collections.Counter(outcomes))
        self.said = io.StringIO()
        with mock.patch.multiple(S, ROOT=self.d, SPIRV="g1.2", serve=serve, RUN=R.Run(cache, PARTS), FAILED=None, UNWRITTEN=0, UNTRANSLATED={},
                                 state_parts=lambda **_k: PARTS), contextlib.redirect_stdout(self.said):
            self.assertTrue(S.run_spirv_pass("exe", "pack", cache, keys, 1))
            S.untranslated_told()
            code = S.run_end(cache, 0)
        return code, R.answer(cache, PARTS)

    def test_a_file_that_could_not_be_written_fails_the_run(self):
        code, s = self.pass_with(["compiled", "unwritten", "unwritten"])
        self.assertEqual((code, s["state"], s["code"], s["why"], s["tries"]), (1, "failed", "other", "2 shader files could not be written", 1))

    def test_a_program_that_cannot_be_translated_is_named_and_does_not(self):
        code, s = self.pass_with(["compiled", "untranslated", "failed"])
        self.assertEqual((code, s["state"], s["missing"]), (0, "ready", {R.UNTRANSLATED: 2}))
        self.assertEqual(self.said.getvalue().count("cannot be translated: vs "), 2)

    def describing(self, have, outcomes):
        """Files that are all there, these of them with a description; each asked-for one gets its next outcome. (what was asked for, the count, --state)"""
        keys = [S.Key("vs", f"{1:016x}", None, 1), S.Key("ps", f"{2:016x}", "0000000f", 1), S.Key("pa", f"{2:016x}", "0000000f", 1)]
        asked = []

        def serve(_exe, _pack, _cache, todo, *_a, answered, popen, **_k):
            with mock.patch.object(S.subprocess, "Popen") as started:
                popen()
            self.assertIn("--infos-only", started.call_args[0][0])
            asked.append([k.line for k in todo])
            said = [outcomes.pop(0) for _ in todo]
            for k, o in zip(todo, said):
                answered(k.key, o)
            return dict(collections.Counter(said))
        with mock.patch.multiple(S, ROOT=self.d, SPIRV="g1.2", serve=serve, described=have, RUN=R.Run(self.d, PARTS), FAILED=None, UNWRITTEN=0, UNTRANSLATED={},
                                 state_parts=lambda **_k: PARTS, spirv_keys=lambda *_a: {S.key_of("vs", f"{1:016x}", None), S.key_of("ps", f"{2:016x}", "0000000f"),
                                                                                          S.key_of("ps", S.alpha_file_hash(f"{2:016x}"), "0000000f")}), \
                contextlib.redirect_stdout(io.StringIO()):
            self.assertTrue(S.run_spirv_pass("exe", "pack", self.d, keys, 1))
            S.untranslated_told()
            S.run_end(self.d, 0)
        return asked, R.answer(self.d, PARTS)

    ALPHA = (int(S.alpha_file_hash(f"{2:016x}"), 16), 1, 15)

    def test_the_descriptions_missing_beside_files_are_made(self):
        """0.6.4-rc.4 made files of the same names and no descriptions: the game would translate each at its first draw."""
        asked, s = self.describing(lambda *_a: {(1, 0, 0), self.ALPHA}, ["made"])
        self.assertEqual((asked, s["state"], s["missing"]), ([[f"ps {2:016x} 0000000f"]], "ready", {}))

    def test_nothing_is_started_when_all_are_described(self):
        asked, s = self.describing(lambda *_a: {(1, 0, 0), (2, 1, 15), self.ALPHA}, [])
        self.assertEqual((asked, s["state"]), ([], "ready"))

    def test_descriptions_that_cannot_be_looked_at_are_all_made(self):
        asked, s = self.describing(mock.Mock(side_effect=OSError("no")), ["made", "died", "made", "made"])
        self.assertEqual((len(asked[0]), len(asked[1]), s["state"], s["missing"]), (3, 1, "ready", {}))   # (one worker ended: asked again)

    def test_a_translator_that_answers_nothing_ends_it(self):
        with mock.patch.object(S, "GIVE_UP_MAX", 1):
            asked, s = self.describing(lambda *_a: {self.ALPHA}, ["died"] * 4)
        self.assertEqual((len(asked), s["state"], s["why"]), (2, "failed", "2 programs' descriptions could not be made"))

    def test_an_answer_that_cannot_be_read_ends_the_worker_at_once(self):
        """Not after two minutes at each program: the descriptions' answer for a vertex program once had another form."""
        proc = mock.Mock(stdout=io.StringIO("serving 1 programs\ndone vs 156b55e7c85a2cce 00000000 made 0\n"), stderr=io.StringIO(""))
        w = S.Worker(proc)
        self.assertIsNone(w.receive())
        proc.kill.assert_called_once()
        self.assertIn("cannot be read", w.errors[0])

    def test_the_tool_answers_in_one_place(self):
        self.assertEqual((ROOT / "tools" / "shaderaot.c").read_text(encoding="utf-8").count('printf("done '), 2)   # (a vertex program's, a pixel program's)

    def test_a_description_that_cannot_be_made_or_written(self):
        _asked, s = self.describing(lambda *_a: {self.ALPHA}, ["made", "unfit"])
        self.assertEqual((s["state"], s["missing"]), ("ready", {R.UNTRANSLATED: 1}))
        _asked, s = self.describing(lambda *_a: {self.ALPHA}, ["made", "unwritten"])
        self.assertEqual((s["state"], s["why"]), ("failed", "1 shader files could not be written"))

    def test_what_the_windowless_start_says_is_missing(self):
        """The words of runtime/gpu_vk.c, as the preparation reads them."""
        source = (ROOT / "runtime" / "gpu_vk.c").read_text(encoding="utf-8")
        for words in ("[vulkan] load all: missing %s vs", "listed are ready; %u without a file, %u refused, %u the driver stops at, %u not loaded", "[vulkan] warm only: ready, %u given up",
                      "[vulkan] warm start: passed over, "):
            self.assertIn(words, source)
        said = {"names": [], "over": []}
        for line in ("[vulkan] warm start: passed over, the graphics driver stops at it: pipeline vs 3 ps 4 (sum 5)", "[vulkan] load all: missing pipeline vs 1 ps 2/7 (sum 3): its program has no file",
                     "[vulkan] load all: missing pipeline vs 3 ps 4/7 (sum 5): the driver stops at it",
                     "[vulkan] load all: 8 of 10 listed are ready; 1 without a file, 0 refused, 1 the driver stops at, 0 not loaded; 0 compiled anew; private memory 1 MB more"):
            S.note_missing(said, line)
        self.assertEqual(said["missing"], {"no_file": 1, "refused": 0, "driver_stops": 1, "not_loaded": 0})
        self.assertEqual(len(said["names"]), 2)
        said = {"names": [], "over": []}
        for line in ("[vulkan] warm start: passed over, the graphics driver stops at it: pipeline vs 3 ps 4 (sum 5)", "[vulkan] warm only: ready, 1 given up: the graphics driver stops at them each time"):
            S.note_missing(said, line)
        self.assertEqual((said["missing"], len(said["names"])), ({"driver_stops": 1}, 1))

    def test_a_missing_file_of_the_program(self):
        s = R.answer(self.d, None)
        self.assertEqual((s["state"], s["code"]), ("needed", "program"))

    def test_the_drivers_part_still_to_do(self):
        R.Run(self.d, PARTS).end()
        self.assertEqual(R.answer(self.d, PARTS, "not all of them")["state"], "needed")

    def test_failures_are_counted_until_it_is_ready(self):
        for n in (1, 2):
            self.assertEqual(R.Run(self.d, PARTS).end("driver", "it stopped"), 11)
            s = self.state()
            self.assertEqual((s["state"], s["code"], s["tries"]), ("failed", "driver", n))
        self.assertEqual(self.state(driver=["33.0"])["state"], "needed")   # (another driver: it is tried)
        R.Run(self.d, PARTS).end()
        R.Run(self.d, PARTS).end("disk_full", "x")
        self.assertEqual(self.state()["tries"], 1)

    def test_closed_is_no_failure(self):
        for _ in range(5):
            self.assertEqual(R.Run(self.d, PARTS).stopped(), 20)
            s = self.state()
            self.assertEqual((s["state"], s["tries"]), ("needed", 0))


class Killed(Folder):
    """A run that ends without a word (a real process, killed)."""
    def killed(self, new=0):
        code = ("import sys, time; sys.path.insert(0, sys.argv[1]); import shader_ready as R, json\n"
                "r = R.Run(sys.argv[2], json.loads(sys.argv[3])); r.expect('files', 100); r.progress('files', 1, new=int(sys.argv[4])); r.say('x')\n"
                "print('go', flush=True); time.sleep(60)")
        p = subprocess.Popen([sys.executable, "-c", code, str(ROOT / "tools"), self.d, json.dumps(PARTS), str(new)], stdout=subprocess.PIPE, text=True)
        self.assertEqual(p.stdout.readline().strip(), "go")
        during = self.state()["state"]
        p.kill()
        p.wait()
        p.stdout.close()
        return during

    def test_running_only_while_it_lives(self):
        self.assertEqual(self.killed(), "running")
        self.assertEqual(self.state()["state"], "needed")

    def test_three_that_got_nowhere_have_failed(self):
        for want in ("needed", "needed", "failed"):
            self.killed()
            self.assertEqual(self.state()["state"], want)
        self.assertEqual(self.state()["code"], "other")
        run = R.Run(self.d, PARTS)   # (tried again)
        self.assertEqual((run.r["tries"], run.r["dead"]), (1, 0))

    def test_not_when_each_got_further(self):
        for _ in range(4):
            self.killed(new=R.NEW_ENOUGH)
            self.assertEqual(self.state()["state"], "needed")

    def test_another_process_with_its_number_is_not_it(self):
        R.Run(self.d, PARTS)
        r = R.load(self.d)
        R.save(self.d, dict(r, born=r["born"] + 1))
        self.assertEqual(self.state()["state"], "needed")

    def test_a_start_that_nobody_can_tell_is_not_running_for_ever(self):
        with mock.patch.object(R, "born", return_value=0):
            R.Run(self.d, PARTS)
            self.assertEqual(self.state()["state"], "needed")


class Writing(Folder):
    def test_a_full_disk_writes_over_what_is_there(self):
        run = R.Run(self.d, PARTS)
        real = open

        def full(path, mode="r", *a, **k):
            if str(path).endswith(".tmp"):
                raise OSError(errno.ENOSPC, "No space left on device")
            return real(path, mode, *a, **k)
        with mock.patch("builtins.open", full):
            self.assertEqual(run.end("disk_full", "the disk is full"), 10)
        self.assertEqual((self.state()["state"], self.state()["code"]), ("failed", "disk_full"))

    def test_nothing_can_be_written(self):
        with mock.patch("builtins.open", side_effect=OSError(errno.ENOSPC, "x")):
            self.assertEqual(R.Run(self.d, PARTS).end("disk_full", "x"), 10)
        self.assertEqual(self.state()["state"], "needed")

    def test_long_words_fit(self):
        R.Run(self.d, PARTS).end("other", "\u00e9" * 900)
        self.assertEqual(os.path.getsize(self.path()), R.SIZE)
        self.assertEqual(self.state()["state"], "failed")

    def test_the_time_left_is_both_steps(self):
        now = [1000.0]
        run = R.Run(self.d, PARTS, now=lambda: now[0])
        run.expect("files", 1000)
        run.expect("pipelines", 1000)
        self.assertIsNone(run.r["left_s"])
        run.progress("files", 0)
        now[0] += 10
        run.progress("files", 100)
        self.assertEqual(run.r["left_s"], int(90 + 1000 * R.PIPELINE_S + 0.5))
        self.assertEqual((run.r["done"], run.r["total"]), (100, 2000))
        run.progress("files", 50)   # (never back)
        self.assertEqual(run.r["done"], 100)

    def test_the_wait_for_the_first_pipelines_is_no_pace(self):
        # (0.6.4, 4 processors: "about 53 min left" with 4 to go. As its log had it: seconds, how many of 20,930)
        now, of = [502.8], 20930
        run = R.Run(self.d, PARTS, now=lambda: now[0])
        run.progress("pipelines", 0, of)
        run.progress("pipelines", 0, new=0)
        for at, done in ((544.9, 323), (546.9, 455), (548.9, 633), (552.9, 906), (573.0, 2445), (647.4, 8490), (722.0, 18292)):
            now[0] = at
            run.progress("pipelines", done, of)
            self.assertLess(abs(run.r["left_s"] - (754 - at)), 90, (at, run.r["left_s"]))

    def test_an_update_does_not_guess_the_time_of_what_the_driver_has(self):
        # (0.6.4: "about 6 min left" in an update whose 31,083 pipelines took 58 s: the driver had most of them from the install)
        now, of = [0.0], 31083
        first = R.Run(self.d, PARTS, now=lambda: now[0])
        first.expect("pipelines", of)
        self.assertEqual(first.r["left_s"], int(of * R.PIPELINE_S + 0.5))   # (a first install: nothing is there yet)
        first.progress("pipelines", of)
        first.end()
        update = R.Run(self.d, dict(PARTS, spirv="another"), now=lambda: now[0])
        update.expect("pipelines", of)
        self.assertIsNone(update.r["left_s"])
        for at in range(1, 58):
            now[0] = at
            update.progress("pipelines", of * at // 58)
            if at < 4:
                self.assertIsNone(update.r["left_s"])
            else:
                self.assertLess(abs(update.r["left_s"] - (58 - at)), 3, at)
        update.end("other", "stopped")
        again = R.Run(self.d, dict(PARTS, driver=["another"]), now=lambda: now[0])   # (a new driver has none of them)
        again.expect("pipelines", of)
        self.assertEqual(again.r["left_s"], int(of * R.PIPELINE_S + 0.5))

    def test_a_long_wait_is_seen_to_go_on(self):
        now = [0.0]
        run = R.Run(self.d, PARTS, now=lambda: now[0])
        seen = set()
        for now[0] in range(0, 600, 20):
            run.waiting("Waiting", 0)
            seen.add(run.r["what"])
        self.assertEqual(len(seen), 10)


class LinuxProgress(Folder):
    """#869: with Direct3D 11 (DXVK) the launcher stood at the same words and percent for as long as the shaders were drawn."""

    def draw(self, lines, code=0):
        run = R.Run(self.d, PARTS)
        run.expect("direct3d11", 65253, 65253)
        run.expect("warm", 65253)
        seen = []

        def said():
            for line in lines:
                yield line + "\n"
                seen.append((run.r["what"], run.r["done"] - 65253, run.r["total"] - 65253, run.r["new"]))
        proc = mock.Mock(stdout=said())
        proc.wait.return_value = code
        with mock.patch.object(S, "RUN", run), mock.patch.object(S.os.path, "isfile", return_value=True), mock.patch.object(S, "game_running", return_value=False), \
                mock.patch.object(S.subprocess, "Popen", return_value=proc), contextlib.redirect_stdout(io.StringIO()):
            self.assertTrue(S.warm_shaders(self.d, False))
        run.over = True
        return seen

    def test_the_drawing_moves_the_bar(self):
        part = "The graphics driver's part"
        self.assertEqual(self.draw(["[gfx] graphics cards: one", "[warm] 50433 shaders drawn by an earlier run",
                                    "[warm] 14820 shaders to draw on NVIDIA GeForce RTX 3070 (50433 already done), up to 6 threads",
                                    "[warm] 50761/65253 drawn (50433 finished, 0 failed)", "[warm] 58790/65253 drawn (57089 finished, 0 failed)",
                                    "[warm] all 65253 drawn; waiting for the last batch (65000 finished, 0 failed, 1 s)",
                                    "[warm] all 65253 drawn; writing the shader caches (2 s, 0 failed)"]),
                         [(part, 0, 65253, 0), (part, 0, 65253, 0), (part, 50433, 65253, 0), (part, 50433, 65253, 0), (part, 57089, 65253, 6656),
                          (part, 65000, 65253, 14567), (part, 65253, 65253, 14820)])

    def test_the_lines_are_the_programs_own(self):
        source = (ROOT / "runtime" / "gpu_d3d11.c").read_text(encoding="utf-8")
        for words in ("[warm] %ld/%u drawn (%ld finished,", "[warm] all %ld drawn; waiting for the last batch (%ld finished,", "[warm] all %ld drawn; writing the shader caches",
                      "[warm] %u shaders to draw on %s (%u already done)", "[warm] all %u shaders were drawn by an earlier run"):
            self.assertIn(words, source)

    @unittest.skipUnless(sys.platform.startswith("linux"), "Linux")
    def test_a_launcher_ended_by_force_does_not_end_the_count(self):
        code = "import sys, time; sys.path.insert(0, sys.argv[1]); import shader_aot as S\n" \
               "sys.stdout = S.Said(sys.stdout); print('one', flush=True); sys.stdin.read()\n" \
               "print('two', flush=True); print('three', flush=True); open(sys.argv[2], 'w').write('went on')"
        end = os.path.join(self.d, "end")
        p = subprocess.Popen([sys.executable, "-c", code, str(ROOT / "tools"), end], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.assertEqual(p.stdout.readline(), b"one\n")
        p.stdout.close()
        p.stdin.close()
        self.assertEqual((p.wait(60), p.stderr.read()), (0, b""))
        p.stderr.close()
        self.assertEqual(Path(end).read_text(), "went on")
        self.assertIn("sys.stdout, sys.stderr = Said(sys.stdout), Said(sys.stderr)", (ROOT / "tools" / "shader_aot.py").read_text(encoding="utf-8").split('if __name__ == "__main__":')[1])


class StateCall(Folder):
    """shader_aot.py --state: one line whatever is wrong, and the cases both launchers had rules of their own for."""
    CLEAN = {"SSBU_EXACT_F16": "", "SSBU_VK_VERTEX_INPUT": "", "SSBU_RENDERER": "", "SSBU_DISPLAY": "", "SSBU_LINUX_DXVK": "", "SSBU_SHADER_DXBC": "",
             "SSBU_SHADER_AMD_AUTO": "", "SSBU_AOT_BY_GAME": "", "SSBU_AOT_EARLY": ""}

    def setUp(self):
        super().setUp()
        for name in ("runtime/gpu_shader_cache.h", "tools/glslang_shim.c"):
            os.makedirs(os.path.join(self.d, os.path.dirname(name)), exist_ok=True)
            Path(self.d, name).write_bytes((ROOT / name).read_bytes())
        os.makedirs(os.path.join(self.d, "media"))
        Path(self.d, "media", "vulkan_pipelines.warm").write_bytes(b"x")
        self.cache = os.path.join(self.d, "dump", "shadercache")
        os.makedirs(self.cache)
        env = {k: v for k, v in os.environ.items() if k not in self.CLEAN}
        for p in (mock.patch.dict(os.environ, env, clear=True), mock.patch.object(S, "ROOT", self.d), mock.patch.object(S, "game_running", return_value=False),
                  mock.patch.object(S, "MACOS", False)):
            p.start()
            self.addCleanup(p.stop)

    def said(self, cards=(("1002:73bf", "32.0"),), linux=False):
        out = io.StringIO()
        with mock.patch.object(R, "cards", return_value=list(cards)), mock.patch.object(S, "HOST_LINUX", linux), contextlib.redirect_stdout(out):
            self.assertEqual(S.say_state(), 0)
        lines = out.getvalue().splitlines()
        self.assertEqual(len(lines), 1)
        return json.loads(lines[0])

    def ready(self, cards=(("1002:73bf", "32.0"),), linux=False):
        with mock.patch.object(S, "HOST_LINUX", linux):
            R.Run(self.cache, S.state_parts(self.d, self.cache, list(cards))).end()

    def test_ready_then_another_driver_card_or_list(self):
        self.assertEqual(self.said()["state"], "needed")
        self.ready()
        self.assertEqual(self.said()["state"], "ready")
        self.assertEqual(self.said((("1002:73bf", "33.0"),))["state"], "needed")
        self.assertEqual(self.said((("10de:2489", "32.0"),))["state"], "needed")
        Path(self.d, "media", "vulkan_pipelines.warm").write_bytes(b"y")
        self.assertEqual(self.said()["state"], "needed")

    def test_the_card_cannot_be_asked_just_now(self):
        self.ready()
        self.assertEqual(self.said(())["state"], "ready")

    def test_the_games_last_starts_ended_while_they_loaded(self):
        self.ready()
        path = Path(self.cache, "vulkan_1002_73bf.warm.load-safe")
        path.write_text("driver 1\n")
        said = self.said()
        self.assertEqual((said["state"], said["why"]), ("needed", "the last starts of the game ended while the shaders loaded"))
        path.unlink()
        self.assertEqual(self.said()["state"], "ready")

    def test_direct3d11_chosen_later(self):
        self.ready()
        Path(self.d, "display.ini").write_text("renderer = direct3d11\n")
        self.assertEqual(self.said()["state"], "needed")

    def test_linux(self):
        nvidia = (("10de:1c82", "580.1"),)
        self.ready(nvidia, True)
        self.assertEqual(self.said(nvidia, True)["state"], "ready")
        self.assertEqual(self.said((("1002:73bf", "x"),), True)["state"], "needed")   # (files another maker's card reads)
        S.warm_state(self.cache, "pending 1")
        self.assertEqual(self.said(nvidia, True)["state"], "needed")
        S.warm_state(self.cache, "done")
        self.assertEqual(self.said(nvidia, True)["state"], "ready")
        for name, text in ((S.VULKAN_FAILED, "no surface\n"), (S.TRIAL_FILE, "strikes 2\n")):   # (DXVK draws: its own shaders)
            path = Path(self.cache, name)
            path.write_text(text)
            self.assertEqual(self.said(nvidia, True)["state"], "needed", name)
            path.unlink()

    def test_files_missing_or_an_error_inside(self):
        self.ready()
        with mock.patch.object(S, "state_parts", side_effect=RuntimeError("boom")):
            s = self.said()
        self.assertEqual((s["state"], s["code"]), ("needed", "other"))
        os.remove(os.path.join(self.d, "runtime", "gpu_shader_cache.h"))
        self.assertEqual(self.said()["state"], "needed")

    def test_macos_without_a_pass_of_its_own(self):
        with mock.patch.object(S, "MACOS", True):
            self.assertEqual(self.said()["state"], "none")

    def test_the_folder_was_renamed(self):
        """(romfs.cfg names the files in dump/modules by the old folder: put right before they are read, a second time nothing changes)"""
        modules = Path(self.d, "dump", "modules")
        modules.mkdir(parents=True)
        for name in ("romfs_patch.bin", "x.layers"):
            (modules / name).write_bytes(b"x")
        old = "/home/x/Old Name/dump/modules/"
        (modules / "romfs.cfg").write_text(f"layered\n{old}x.layers\n{old}romfs_patch.bin\n", encoding="utf-8")
        for _ in range(2):
            with contextlib.redirect_stdout(io.StringIO()):
                S.folder_moved()
            lines = (modules / "romfs.cfg").read_text(encoding="utf-8").splitlines()
            self.assertEqual(lines, ["layered", str(modules / "x.layers"), str(modules / "romfs_patch.bin")])

    def test_a_game_is_on(self):
        with mock.patch.object(S, "game_running", return_value=True):
            self.assertTrue(self.said()["game"])


class Cards(unittest.TestCase):
    @unittest.skipUnless(sys.platform == "win32", "Windows")
    def test_this_pc(self):
        t0 = time.time()
        found = R.cards_windows()
        self.assertLess(time.time() - t0, 0.5)
        for card, _version in found:   # (none on a build machine)
            self.assertRegex(card, r"^[0-9a-f]{4}:[0-9a-f]{4}$")

    @unittest.skipIf(sys.platform == "win32", "needs links as Linux has them")
    def test_every_card(self):
        with tempfile.TemporaryDirectory() as d:
            for i, (bus, vendor) in enumerate((("0000:00:02.0", "0x8086"), ("0000:01:00.0", "0x10de"))):
                os.makedirs(os.path.join(d, bus))
                Path(d, bus, "vendor").write_text(vendor + "\n")
                Path(d, bus, "device").write_text("0x1c82\n")
                os.makedirs(os.path.join(d, "drm", f"card{i}"))
                os.symlink(os.path.join(d, bus), os.path.join(d, "drm", f"card{i}", "device"))
            Path(d, "nv").write_text("580.95\n")
            self.assertEqual(R.cards_linux(os.path.join(d, "drm"), os.path.join(d, "nv"), ()), [("10de:1c82", "580.95"), ("8086:1c82", "?")])


class ExitCodes(Folder):
    def ended(self, code=0, failed=None, low=False):
        with mock.patch.object(S, "RUN", R.Run(self.d, PARTS)), mock.patch.object(S, "FAILED", failed), mock.patch.object(S, "state_parts", return_value=PARTS), \
                mock.patch.object(S, "disk_low", return_value=low), mock.patch("builtins.print"):
            return S.run_end(self.d, code), self.state()["state"]

    def test_each(self):
        self.assertEqual(self.ended(), (0, "ready"))
        self.assertEqual(self.ended(failed=("driver", "x")), (11, "failed"))
        self.assertEqual(self.ended(1), (1, "failed"))
        self.assertEqual(self.ended(1, low=True), (10, "failed"))
        self.assertEqual(self.ended(failed=("no_vulkan", "x")), (13, "failed"))


class OnlyTheDriver(Folder):
    """A run that finds the shader files made from what is there now gives them to the graphics driver, and reads nothing."""

    def setUp(self):
        super().setUp()
        self.cache = os.path.join(self.d, "dump", "shadercache")
        os.makedirs(os.path.join(self.d, "dump", "modules"))
        os.makedirs(self.cache)
        Path(self.d, "dump", "modules", "romfs.cfg").write_text("x", encoding="utf-8")
        S.write_vulkan_ready(self.cache, "g1.2")

    def run_with(self, parts, warm=lambda: None, files=None):
        """(what it returned, whether the driver was asked, --state)"""
        made = lambda *_a, **_k: warm() or True   # noqa: E731
        with mock.patch.multiple(S, ROOT=self.d, HOST_LINUX=False, state_parts=lambda **_k: parts, FAILED=None, SPIRV="", STORED=True, DXBC_SKIPPED=False,
                                 dxbc_skip=lambda *_a: "Vulkan", build_tool=lambda _e: None, spirv_names=lambda _e: "g1.2", listed_count=lambda: 5,
                                 pipeline_warm=mock.Mock(side_effect=made), marker_text=lambda *_a: "made", cache_version=lambda: "1"), \
                contextlib.redirect_stdout(io.StringIO()):
            with mock.patch.object(S, "RUN", R.Run(self.cache, parts)):
                self.run = S.RUN
                if files:   # (as a whole run does once its files are there)
                    S.RUN.files_made(S.files_of(self.cache))
                got = S.only_the_driver(mock.Mock(dry=False, parts=False, jobs=0), self.d, self.cache, time.time())
                asked = S.pipeline_warm.called
                S.run_end(self.cache, got or 0)
        return got, asked, R.answer(self.cache, parts)["state"]

    def test_a_first_run_makes_the_files(self):
        self.assertEqual(self.run_with(PARTS)[:2], (None, False))

    def test_another_driver_card_or_folder(self):
        self.run_with(PARTS, files=True)
        for part in ({"driver": ["33.0"]}, {"cards": ["1002:744c"]}, {"exe": "d:/y/ssbu.exe"}, {}):
            self.assertEqual(self.run_with(dict(PARTS, **part)), (0, True, "ready"), part)

    def test_another_translator_list_renderer_or_game_makes_them_again(self):
        self.run_with(PARTS, files=True)
        for part in ({"files": []}, {"list": "bbbb"}, {"draws": "direct3d11"}):
            self.assertEqual(self.run_with(dict(PARTS, **part))[:2], (None, False), part)
        Path(self.d, "dump", "modules", "romfs.cfg").write_text("another", encoding="utf-8")
        self.assertEqual(self.run_with(PARTS)[:2], (None, False))

    def test_files_that_are_gone_are_made_again(self):
        self.run_with(PARTS, files=True)
        got = self.run_with(PARTS, warm=lambda: S.RUN.missing({"no_file": 3}, ["a", "b", "c"]))
        self.assertEqual(got[:2], (None, True))
        self.run_with(PARTS, files=True)
        S.forget_vulkan_ready(self.cache, "g9.9")   # (the game found them gone)
        self.assertEqual(self.run_with(PARTS)[:2], (None, False))

    def test_a_repair_that_is_ended_is_not_taken_for_done(self):
        self.run_with(PARTS, files=True)
        self.run_with(PARTS, warm=lambda: S.RUN.missing({"no_file": 3}, ["a", "b", "c"]))   # (gone; and the run ends before they are made)
        self.assertEqual(self.run_with(PARTS)[:2], (None, False))

    def test_a_folder_that_moved_with_its_game_files(self):
        """The list of the game's files is written anew for the new place: they are the same files."""
        cfg, old, new = Path(self.d, "dump", "modules", "romfs.cfg"), Path(self.d, "old"), Path(self.d, "new place")
        old.mkdir()
        (old / "base.nca").write_bytes(b"game")
        cfg.write_text(f"layered\n{old / 'base.nca'}\n", encoding="utf-8")
        self.run_with(PARTS, files=True)
        old.rename(new)
        cfg.write_text(f"layered\n{new / 'base.nca'}\n", encoding="utf-8")
        self.assertEqual(self.run_with(PARTS)[:2], (0, True))
        (new / "base.nca").write_bytes(b"another game")
        self.assertEqual(self.run_with(PARTS)[:2], (None, False))

    def test_a_driver_that_fails_fails_the_run(self):
        self.run_with(PARTS, files=True)
        self.assertEqual(self.run_with(PARTS, warm=lambda: S.fail("driver", "it stopped"))[::2], (1, "failed"))


if __name__ == "__main__":
    unittest.main()
