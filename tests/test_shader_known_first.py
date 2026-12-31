"""Prepare Shaders' order (tools/shader_aot.py run_queue): the programs the shipped pipeline list names, the first pipelines,
and only then the rest, behind; and how a SPIR-V file is stored as it is made (stored_as)."""
from pathlib import Path
from types import SimpleNamespace
import os
import struct
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402

RECORD = 440
VS, PS, TABLE, OTHER = 0x11, 0x22, 0x33, 0x44


def warm_list(records, magic=b"OSVKWRM\0"):
    out = struct.pack("<8s6I", magic, RECORD, 384, 1002, 11, 1, 0)
    for vs, ps in records:
        body = struct.pack("<II", 1, 0) + struct.pack("<QQII", *vs) + struct.pack("<QQII", *ps)
        out += body.ljust(RECORD, b"\0")
    return out


def key(stage, hash_, outputs):
    return S.Key(stage, f"{hash_:016x}", f"{outputs:08x}", 1)


class KnownFirstTests(unittest.TestCase):
    def test_a_lists_programs(self):
        with tempfile.TemporaryDirectory() as d:
            good, bad = Path(d, "a.warm"), Path(d, "b.warm")
            good.write_bytes(warm_list([((VS, 0, 0, 0), (PS, 0, 7, 1)), ((VS, 0, 0, 0), (TABLE, 5, 7, 1)), ((TABLE, 6, 0, 0), (PS, 0, 7, 1)),
                                        ((TABLE, 9, 0, 0), (PS, 0, 7, 1))]) + b"torn")
            bad.write_bytes(warm_list([((OTHER, 0, 0, 0), (OTHER, 0, 7, 1))], magic=b"another\0"))
            found = S.listed_keys([str(good), str(bad), os.path.join(d, "none.warm")])
            # (a vertex program with jump tables is one of the pack's; a pixel program's is left to the game)
            self.assertEqual(found, {key("vs", VS, 0).key, key("vs", TABLE, 0).key, key("ps", PS, 7).key})
            self.assertEqual(S.listed_tables([str(good), str(bad)]), ",".join(f"{TABLE:016x}:{t:016x}" for t in (5, 6, 9)))

    def test_the_translator_is_told_the_listed_jump_tables(self):
        """Those of the shipped list: without them the preparation leaves these programs out, and the first start's draws with them."""
        told = {}

        def serve(*_a, popen, **_k):
            with mock.patch.object(S.subprocess, "Popen", side_effect=lambda *_b, env, **_c: told.update(env)):
                popen()
            return {}
        with tempfile.TemporaryDirectory() as d, mock.patch.object(S, "serve", side_effect=serve), mock.patch.object(S, "SPIRV", "g1.2"), \
                mock.patch("builtins.print"):
            S.run_spirv_pass("exe", "pack", d, [key("vs", TABLE, 0)], 1)
        listed = told["SSBU_SHADER_TABLES"].split(",")
        self.assertGreaterEqual(len(listed), 6)
        self.assertTrue(all(len(x) == 33 and x[16] == ":" for x in listed))

    def test_the_shipped_list_names_programs(self):
        found = S.listed_keys([str(ROOT / "media" / "vulkan_pipelines.warm")])
        self.assertGreater(len(found), 5000)

    def split(self, env, listed):
        keys = [key("vs", VS, 0), key("vs", OTHER, 0), key("ps", PS, 7)]
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, env), mock.patch.object(S, "listed_keys", return_value=listed), \
                mock.patch.object(S, "drawn_keys", return_value=[key("ps", PS, 7)]):
            first, rest = S.known_first(d, keys)
        return [k.key for k in first], [k.key for k in rest], [k.key for k in keys]

    def test_the_known_ones_and_the_others(self):
        first, rest, keys = self.split({"SSBU_SHADER_KNOWN_FIRST": "1"}, {key("vs", VS, 0).key})
        self.assertEqual((first, rest), ([keys[0], keys[2]], [keys[1]]))

    def test_all_at_once_when_off_or_nothing_is_known(self):
        for env, listed in (("0", {key("vs", VS, 0).key}), ("1", set())):
            first, rest, keys = self.split({"SSBU_SHADER_KNOWN_FIRST": env}, listed)
            self.assertEqual((first, rest), (keys, []))

    def test_a_lists_alpha_tested_variants(self):
        """Named by their file's hash, which no program has: asked for as their programs' variants (Linux)."""
        alpha = S.key_of("ps", S.alpha_file_hash(f"{PS:016x}"), "00000104")
        listed = {alpha, key("ps", PS, 7).key, key("ps", OTHER, 7).key}
        with mock.patch.object(S, "listed_keys", return_value=listed), mock.patch.dict(os.environ, {"SSBU_SHADER_KNOWN_FIRST": "1"}):
            made = S.listed_alpha("none", [key("vs", VS, 0), key("ps", PS, 7)])
        self.assertEqual(made, [S.Key("pa", f"{PS:016x}", "00000104", 1)])
        self.assertTrue(S.cached(made[0], {alpha}))

    def test_what_the_lists_name_and_the_files_do_not(self):
        """The alpha-tested variants and a known program with a set of outputs its files don't pair it with, on every system;
        a program in no file is left out."""
        alpha = S.key_of("ps", S.alpha_file_hash(f"{PS:016x}"), "00000104")
        listed = {alpha, key("ps", PS, 7).key, key("ps", PS, 0x1F).key, key("ps", OTHER, 7).key}
        with mock.patch.object(S, "listed_keys", return_value=listed), mock.patch.dict(os.environ, {"SSBU_SHADER_KNOWN_FIRST": "1"}):
            made = S.listed_more("none", [key("vs", VS, 0), key("ps", PS, 7)])
        self.assertEqual(made, [S.Key("pa", f"{PS:016x}", "00000104", 1), S.Key("ps", f"{PS:016x}", "0000001f", 1)])

    def order(self, env=None, fail=()):
        done = []
        keys = [key("vs", VS, 0), key("vs", OTHER, 0)]

        def spirv(_exe, _pack, _cache, some, _jobs, rest=False):
            done.append("rest" if rest else "known" if len(some) == 1 else "all")
            return done[-1] not in fail
        with tempfile.TemporaryDirectory() as d, \
                mock.patch.dict(os.environ, dict({"SSBU_AOT_BY_GAME": "", "SSBU_SHADER_SPIRV_FIRST": "1", "SSBU_SHADER_SHARE": "1",
                                                  "SSBU_SHADER_VULKAN_ONLY": "1", "SSBU_SHADER_KNOWN_FIRST": "1"}, **(env or {}))), \
                mock.patch.object(S, "LINUX", False), mock.patch.object(S, "SPIRV", "g1002.0000000b"), \
                mock.patch.object(S, "discover", return_value=(keys, 0)), mock.patch.object(S, "drawn_keys", return_value=[]), \
                mock.patch.object(S, "listed_keys", return_value={keys[0].key}), mock.patch.object(S, "run_spirv_pass", side_effect=spirv), \
                mock.patch.object(S, "likely_only", side_effect=lambda _e, _p, _c, _first, rest: rest), \
                mock.patch.object(S, "write_vulkan_ready", side_effect=lambda *_a: done.append("ready")), \
                mock.patch.object(S, "pipeline_warm", side_effect=lambda _c, first=False: done.append("first pipelines" if first else "pipelines")), \
                mock.patch("builtins.print"):
            S.run_queue("exe", os.path.join(d, "programs.pack"), d, 2, False)
        return done

    def test_what_a_player_waits_for_comes_first(self):
        self.assertEqual(self.order(), ["known", "ready", "rest", "pipelines"])

    def test_the_old_order(self):
        self.assertEqual(self.order({"SSBU_SHADER_KNOWN_FIRST": "0"}), ["all", "ready", "pipelines"])

    def test_a_games_own_run_stops_at_what_it_needs(self):
        self.assertEqual(self.order({"SSBU_AOT_BY_GAME": "1"}), ["known", "ready"])

    def test_a_failed_pass_goes_no_further(self):
        self.assertEqual(self.order(fail=("known",)), ["known"])


def ps(hash_, *masks):
    return [S.Key("ps", f"{hash_:016x}", f"{m:08x}", 1) for m in masks]


class LikelyTests(unittest.TestCase):
    """Which of the programs in no list get a file before the game asks (likely_keys), and what a run says of the others."""
    def masks(self, keys):
        return [int(k.mask, 16) for k in keys]

    def choose(self, keys, inputs, listed=(), d3d11=()):
        return S.likely_keys(keys, {f"{h:016x}" for h in listed}, {f"{h:016x}": v for h, v in inputs.items()}, {k.key for k in d3d11})

    def test_the_smallest_set_that_holds_what_it_reads(self):
        likely, left = self.choose(ps(PS, 0x3, 0x7F, 0x3F, 0x1F7), {PS: 0x31})
        self.assertEqual((self.masks(likely), self.masks(left)), ([0x3F], [0x3, 0x7F, 0x1F7]))

    def test_none_holds_it_all(self):
        likely, _left = self.choose(ps(PS, 0x1, 0x1F, 0x3F, 0x100), {PS: 0x13F})   # (0x3F lacks one of them)
        self.assertEqual(self.masks(likely), [0x3F])

    def test_a_small_effect_has_the_smaller_sets_too(self):
        likely, left = self.choose(ps(PS, 0x2, 0x6, 0xF, 0x1F), {PS: 0xE})
        self.assertEqual((self.masks(likely), self.masks(left)), ([0x2, 0x6, 0xF], [0x1F]))

    def test_a_listed_programs_other_sets_are_left_but_for_the_direct3d_11_lists(self):
        keys = ps(PS, 0x3, 0x7, 0xF)
        likely, left = self.choose(keys, {PS: 0x3}, listed=(PS,), d3d11=keys[2:])
        self.assertEqual((self.masks(likely), self.masks(left)), ([0xF], [0x3, 0x7]))

    def test_nothing_known_of_it_makes_all(self):
        likely, left = self.choose(ps(PS, 0x3, 0x7, 0x1F), {})
        self.assertEqual((len(likely), left), (3, []))

    def test_every_vertex_program_and_other_kinds(self):
        keys = [S.Key("vs", "0" * 16, None, 1), S.Key("pa", "1" * 16, "00000003", 1)]
        self.assertEqual(self.choose(keys, {}), (keys, []))

    def test_the_shipped_direct3d_11_list(self):
        found = S.d3d11_listed_keys()
        self.assertGreater(len(found), 2000)
        self.assertEqual({k[0] for k in found}, {"ps"})
        self.assertEqual(S.d3d11_listed_keys("no such file"), set())

    def d3d11(self, env=None, listed=None, host_linux=False):
        keys = [key("vs", VS, 0), key("vs", OTHER, 0), *ps(PS, 0x3, 0x7)]
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, {"SSBU_SHADER_ALL": "", "SSBU_SHADER_DXBC": "", "SSBU_SHADER_KNOWN_FIRST": "1", **(env or {})}), \
                mock.patch.object(S, "HOST_LINUX", host_linux), mock.patch.object(S, "listed_keys", return_value={keys[0].key} if listed is None else listed), \
                mock.patch.object(S, "drawn_keys", return_value=[]), \
                mock.patch.object(S, "d3d11_listed_keys", side_effect=lambda kind="ps": {keys[3].key} if kind == "ps" else set()):
            return [keys.index(k) for k in S.d3d11_known(d, keys)]

    def test_direct3d_11_gets_the_known_ones_before_the_game(self):
        """0.6.4-rc.5: all 65,308 of them, 4 h 45 min on 4 processors, with Play shut."""
        self.assertEqual(self.d3d11(), [0, 3])
        for env in ({"SSBU_SHADER_ALL": "1"}, {"SSBU_SHADER_DXBC": "1"}):
            self.assertEqual(self.d3d11(env), [0, 1, 2, 3])
        self.assertEqual(self.d3d11(listed=set()), [0, 1, 2, 3])   # (no list: nothing to choose by)
        self.assertEqual(self.d3d11(host_linux=True), [0, 1, 2, 3])
        self.assertGreater(len(S.d3d11_listed_keys(kind="vs")), 10000)

    def test_the_translator_is_fetched_once_more_where_vulkan_may_draw(self):
        import glslang_lib
        for chosen, env, system, asked in ((False, {}, "win32", 1), (True, {}, "win32", 0), (False, {"SSBU_AOT_EARLY": "1"}, "win32", 0), (False, {}, "linux", 0)):
            with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, {"SSBU_AOT_SPIRV": "", "SSBU_AOT_BY_GAME": "", "SSBU_AOT_EARLY": "", **env}), \
                    mock.patch.object(S, "LINUX", False), mock.patch.object(S, "HOST_LINUX", False), mock.patch.object(S.sys, "platform", system), \
                    mock.patch.object(S, "renderer_is_d3d11", return_value=chosen), mock.patch.object(glslang_lib, "ensure", return_value=True) as ensure, \
                    mock.patch("builtins.print"):
                self.assertEqual((S.translator_again(os.path.join(d, "shaderaot.exe")), ensure.call_count), (bool(asked), asked))

    def only(self, env=None, there=()):
        keys, said = ps(PS, 0x3, 0x7F, 0x3F), []
        with mock.patch.dict(os.environ, {"SSBU_SHADER_ALL": "", **(env or {})}), mock.patch.object(S, "spirv_keys", return_value={keys[i].key for i in there}), \
                mock.patch.object(S, "program_inputs", return_value={f"{PS:016x}": 0x31}) as asked, \
                mock.patch.object(S, "d3d11_listed_keys", return_value=set()), mock.patch("builtins.print", side_effect=lambda *a, **_k: said.append(a[0])):
            return self.masks(S.likely_only("exe", "pack", "cache", [], keys)), said, asked.called

    def test_the_run_says_how_many_are_left_to_the_game(self):
        made, said, _asked = self.only()
        self.assertEqual(made, [0x3F])
        self.assertTrue(said[0].startswith("2 less likely"), said)

    def test_the_switch_makes_them_all(self):
        self.assertEqual(self.only({"SSBU_SHADER_ALL": "1"}), ([0x3, 0x7F, 0x3F], [], False))

    def test_an_install_that_has_them_all_is_told_nothing(self):
        self.assertEqual(self.only(there=(0, 1, 2)), ([0x3, 0x7F, 0x3F], [], False))
        self.assertEqual(self.only(there=(0, 1)), ([0x3F], [], True))   # (only the likely one is missing)

    def test_a_tool_that_cannot_say_makes_all(self):
        self.assertEqual(S.program_inputs(sys.executable, "-c", "raise SystemExit(2)"), {})
        self.assertEqual(S.program_inputs("no such program", "pack", "cache"), {})


@unittest.skipUnless(sys.platform == "win32", "Windows stores files compressed")
class StoreBesideTests(unittest.TestCase):
    def run_it(self, env=None, skip="Vulkan", store=None, game=lambda _c=None: False):
        said = []
        with mock.patch.dict(os.environ, env or {}), mock.patch.object(S, "LINUX", False), mock.patch.object(S, "STORED", None), \
                mock.patch.object(S, "dxbc_skip", return_value=skip), mock.patch.object(S, "game_running", side_effect=game), \
                mock.patch.object(S, "store_shaders", side_effect=store or (lambda _t, _c, log, _b: (log("stored"), True)[1])) as call, \
                mock.patch("builtins.print", side_effect=lambda *a, **_k: said.append(a[0])):
            S.store_beside("tree", "cache")()
            return call.call_count, S.STORED, said

    def test_beside_the_last_pipelines_and_said_after_them(self):
        self.assertEqual(self.run_it(), (1, True, ["stored"]))

    def test_not_before_the_direct3d_11_pass_nor_when_off(self):
        self.assertEqual(self.run_it(skip=""), (0, None, []))
        self.assertEqual(self.run_it({"SSBU_SHADER_STORE_BESIDE": "0"}), (0, None, []))

    def test_a_game_ends_it_and_it_counts_as_not_done(self):
        def store(_tree, _cache, _log, busy):
            for _ in range(200):   # (compact.py's wait for the game to close)
                try:
                    busy()
                except InterruptedError:
                    return True
                S.time.sleep(0.05)
            return False
        self.assertEqual(self.run_it(store=store, game=lambda _c=None: True), (1, False, []))


@unittest.skipUnless(sys.platform == "win32", "Windows stores files compressed")
class StoredAsTests(unittest.TestCase):
    def test_as_compact_would_when_it_is_quick(self):
        for env, want in (({"SSBU_COMPACT": "shaders", "SSBU_COMPACT_ALGO": "xpress16k"}, "xpress16k"),
                          ({"SSBU_COMPACT": "obj", "SSBU_COMPACT_ALGO": "xpress16k"}, ""),
                          ({"SSBU_COMPACT": "", "SSBU_COMPACT_ALGO": "xpress16k"}, ""),
                          ({"SSBU_COMPACT": "shaders", "SSBU_COMPACT_ALGO": "lzx"}, "")):
            with mock.patch.dict(os.environ, env):
                self.assertEqual(S.stored_as(), want, env)


if __name__ == "__main__":
    unittest.main()
