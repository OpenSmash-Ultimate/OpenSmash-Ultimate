"""Direct3D 11's prewarm makes the programs any fight draws (media/shader_prewarm_common.txt, the common group of
tools/dev/pipeline_sweep.py groups) after the played ones and before the rest of shader_prewarm.txt, whose sweep order
says nothing about use: the queue's total and the memory budget cut it there (runtime/gpu_d3d11.c
prewarm_queue_common). SSBU_SHADER_PREWARM_COMMON=0: not read, the order before."""
from pathlib import Path
import importlib.util
import re
import struct
import unittest

ROOT = Path(__file__).resolve().parent.parent
MEDIA = ROOT / "media"


def keys(name):
    return [line.strip() for line in (MEDIA / name).read_text(encoding="utf-8").splitlines()
            if line.strip() and not line.startswith("#")]


def sweep():
    spec = importlib.util.spec_from_file_location("pipeline_sweep", ROOT / "tools" / "dev" / "pipeline_sweep.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def record(total, vs, ps):
    """A warm list record as record_programs reads it: its sum at 4, then two programs (hash, tables, vs outputs, stage)."""
    r = bytearray(440)
    struct.pack_into("<I", r, 4, total)
    for off, (h, table, outputs, stage) in ((8, vs), (32, ps)):
        struct.pack_into("<QQII", r, off, h, table, outputs, stage)
    return bytes(r)


class CommonList(unittest.TestCase):
    def test_the_shipped_file(self):
        common, first, shipped = keys("shader_prewarm_common.txt"), set(keys("shader_prewarm_first.txt")), set(keys("shader_prewarm.txt"))
        self.assertGreater(len(common), 1000)
        self.assertEqual(len(common), len(set(common)), "once each")
        for k in common:
            self.assertRegex(k, r"^(vs|ps)_[0-9a-f]{16}_[0-9a-f]{8}_[0-9a-f]{16}$", "a prewarm key, no compute program")
        self.assertFalse(set(common) & first, "the menus' are made before, from their own list")
        self.assertTrue(set(common) <= shipped, "a reordering of the shipped list: nothing new is made")

    def test_generator(self):
        S = sweep()
        recs = {1: record(1, (0xA, 0, 0, 0), (0xB, 0, 0x1F, 1)),
                2: record(2, (0xA, 0, 0, 0), (0xC, 0, 0x1F, 1)),     # (the vertex program again: once)
                3: record(3, (0xD, 0, 0, 2), (0, 0, 0, 3))}          # (a compute program, and no second one)
        first = ["ps_000000000000000c_0000001f_0000000000000000"]  # (the menus': left out)
        out = S.common_programs({3, 2, 1, 9}, recs, first)          # (9: a record not in the lists, skipped)
        self.assertEqual(out, ["vs_000000000000000a_00000000_0000000000000000",
                               "ps_000000000000000b_0000001f_0000000000000000"])
        src = (ROOT / "tools" / "dev" / "pipeline_sweep.py").read_text(encoding="utf-8")
        body = src[src.index("def groups_write("):src.index("# ---- assign")]
        self.assertIn('"shader_prewarm_common.txt"', body, "groups writes it with the other two")
        self.assertIn("common_programs(common, recs, first)", body)


class Runtime(unittest.TestCase):
    def test_order_and_switch(self):
        src = (ROOT / "runtime" / "gpu_d3d11.c").read_text(encoding="utf-8")
        self.assertIn('getenv("SSBU_SHADER_PREWARM_COMMON")', src)
        self.assertIn('prewarm_queue_named("shader_prewarm_common.txt", prewarm_list_total()', src,
                      "within the shipped lists' total (SSBU_SHADER_PREWARM_LIST)")
        main = src[src.index("static DWORD WINAPI prewarm_main("):src.index("static int prewarm_status(")]
        played = main.index("int played = found[i].written >= SHADER_CACHE_PLAYED;")
        common = main.index("prewarm_queue_common(&head")
        rest = main.index("prewarm_queue_list(&head")
        self.assertLess(main.index('prewarm_queue_named("shader_prewarm_first.txt"'), played)
        self.assertLess(played, common, "the played programs first")
        self.assertLess(common, rest, "then the common ones, then the rest of the shipped list")
        # (the first line keeps its form for the log readers: the common ones counted in "more from the shipped list")
        self.assertTrue(re.search(r"%u more from the shipped list \(%u programs played\)", main))
        self.assertIn("shipped + common, listed", main)


if __name__ == "__main__":
    unittest.main()
