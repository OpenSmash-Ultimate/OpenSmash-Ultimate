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
    return SimpleNamespace(key=S.key_of(stage, f"{hash_:016x}", f"{outputs:08x}"), size=1)


class KnownFirstTests(unittest.TestCase):
    def test_a_lists_programs(self):
        with tempfile.TemporaryDirectory() as d:
            good, bad = Path(d, "a.warm"), Path(d, "b.warm")
            good.write_bytes(warm_list([((VS, 0, 0, 0), (PS, 0, 7, 1)), ((VS, 0, 0, 0), (TABLE, 5, 7, 1))]) + b"torn")
            bad.write_bytes(warm_list([((OTHER, 0, 0, 0), (OTHER, 0, 7, 1))], magic=b"another\0"))
            found = S.listed_keys([str(good), str(bad), os.path.join(d, "none.warm")])
            self.assertEqual(found, {key("vs", VS, 0).key, key("ps", PS, 7).key})   # (not a program with jump tables)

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
                mock.patch.object(S, "write_vulkan_ready", side_effect=lambda *_a: done.append("ready")), \
                mock.patch.object(S, "pipeline_warm", side_effect=lambda _c, first=False: done.append("first pipelines" if first else "pipelines")), \
                mock.patch("builtins.print"):
            S.run_queue("exe", os.path.join(d, "programs.pack"), d, 2, False)
        return done

    def test_what_a_player_waits_for_comes_first(self):
        self.assertEqual(self.order(), ["known", "ready", "first pipelines", "rest", "pipelines"])

    def test_the_old_order(self):
        self.assertEqual(self.order({"SSBU_SHADER_KNOWN_FIRST": "0"}), ["all", "ready", "pipelines"])

    def test_a_games_own_run_stops_at_what_it_needs(self):
        self.assertEqual(self.order({"SSBU_AOT_BY_GAME": "1"}), ["known", "ready"])

    def test_a_failed_pass_goes_no_further(self):
        self.assertEqual(self.order(fail=("known",)), ["known"])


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
