"""The effects' compute programs, made by Prepare Shaders (tools/shader_aot.py file_compute, tools/shaderaot.c --compute): how
they are found, and the group size and name read from their own code. Made-up programs; no game files."""
import os
import re
import struct
import subprocess
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc  # noqa: E402
import glslang_lib  # noqa: E402
import shader_aot as S  # noqa: E402

SCHED = 0x001FC000E22007F0
CTAID_X, TID_X, TID_Y = (0xF0C8000000070000 | sr << 20 for sr in (0x25, 0x21, 0x22))
EXIT, HERE = 0xE30000000007000F, 0xE2400FFFFF87000F   # (HERE: the branch to itself after the end)
NOP = 0x50B0000000070F00


def number(shift, d=2, group=0, thread=1):
    """ISCADD d = (group << shift) + thread"""
    return 0x5C18000000070000 | shift << 39 | thread << 20 | group << 8 | d


def program(*words):
    """The instructions with a scheduling word before every three."""
    words = list(words) + [EXIT, HERE]
    out = []
    while words:
        out += [SCHED, *(words[:3] + [NOP] * 3)[:3]]
        words = words[3:]
    return struct.pack(f"<{len(out)}Q", *out)


def whole(code):
    return code[:S.PROGRAM_END.search(code).end()]


PARTICLES = program(CTAID_X, TID_X | 1, number(5))
SKINNING = program(CTAID_X, TID_X | 1, number(8))


class FindTests(unittest.TestCase):
    def test_in_effects_on_256_byte_boundaries(self):
        data = b"\xff" * 0x100 + PARTICLES.ljust(0x100, b"\0") + b"\xff" * 0x80 + PARTICLES.ljust(0x180, b"\0") + SKINNING
        self.assertEqual(S.file_compute(data, 256), [(True, whole(PARTICLES)), (True, whole(SKINNING))])

    def test_in_databases_every_place_it_could_start_at(self):
        data = b"\xff" * 0x108 + PARTICLES
        found = S.file_compute(data, 8)
        self.assertIn((False, whole(PARTICLES)), found)
        self.assertFalse(any(sure for sure, _blob in found))

    def test_the_end_after_a_scheduling_word(self):
        code = program(CTAID_X, TID_X | 1, number(5), NOP, NOP)   # (the branch to itself is then written as one to that word)
        data = code.replace(struct.pack("<Q", HERE), struct.pack("<Q", 0xE2400FFFFF07000F))
        self.assertNotEqual(data, code)
        self.assertEqual(S.file_compute(data + bytes(64), 256), [(True, whole(data))])

    def test_not_without_an_end_or_off_a_boundary(self):
        self.assertEqual(S.file_compute(S.PROGRAM_END.sub(bytes(8), PARTICLES), 256), [])
        self.assertEqual(S.file_compute(b"\0" * 0x101 + PARTICLES, 256), [])

    def test_beside_the_other_programs_which_stay_as_they_are(self):
        data = b"\0" * 0x100 + PARTICLES
        arc = types.SimpleNamespace(read=lambda off, n: data)
        compute = {}
        with mock.patch.object(S, "containers", lambda a: [("eff", (0, len(data), len(data), 0))] * 2):
            programs, unread = S.find_programs(arc, compute=compute)
        self.assertEqual((programs, unread, list(compute.values())), ([], 0, [(True, whole(PARTICLES))]))

    def test_the_shipped_list_names_some(self):
        self.assertGreaterEqual(len(S.listed_compute(str(ROOT / "media" / "vulkan_pipelines.warm"))), 36)


class RunTests(unittest.TestCase):
    def start(self, env=None, **patches):
        with tempfile.TemporaryDirectory() as d:
            pack = os.path.join(d, "programs.pack")
            Path(S.compute_pack(pack)).write_bytes(b"")
            popen = mock.Mock(return_value=mock.Mock(communicate=lambda: ("compute programs: 1 found\n", None), returncode=0))
            with mock.patch.dict(os.environ, env or {}), mock.patch.multiple(S, **{"SPIRV": "g1003.0000000b", "LINUX": False, **patches}), \
                    mock.patch.object(S.subprocess, "Popen", popen), mock.patch.object(S, "_POPEN_PRIORITY", {}), mock.patch("builtins.print"):
                S.start_compute("exe", pack, d)()
        return popen.call_count

    def test_only_where_the_vulkan_files_are_made(self):
        self.assertEqual((self.start(), self.start(SPIRV=None), self.start(LINUX=True), self.start({"SSBU_SHADER_COMPUTE": "0"})), (1, 0, 0, 0))


@unittest.skipUnless(sys.platform == "win32" and glslang_lib.have(), "Windows with deps/glslang")
class MakeTests(unittest.TestCase):
    """shaderaot --compute itself."""

    def test_the_names_it_makes(self):
        with tempfile.TemporaryDirectory() as d:
            exe, cache = os.path.join(d, "shaderaot.exe"), os.path.join(d, "cache")
            os.makedirs(cache)
            S.build_tool(exe)
            glslang_lib.build(os.path.join(d, glslang_lib.DLL_NAME), log=lambda *_: None)
            path = S.compute_pack(os.path.join(d, "programs.pack"))
            left_out = [program(CTAID_X, TID_X | 1), program(CTAID_X, TID_X | 1, number(5), TID_Y | 3)]   # (no size, two dimensions)
            pack = {i: (True, whole(p)) for i, p in enumerate([PARTICLES, SKINNING, *left_out])}
            pack[9] = (False, whole(program(CTAID_X, TID_X | 1, number(6))))   # (not sure, and in no list)
            S.write_compute_pack(pack, path)
            for made in ("0 there already, 2 made", "2 there already, 0 made"):
                r = subprocess.run([exe, path, cache, "--compute"], capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, r.stderr)
                self.assertIn("compute programs: 2 found (0 of the ", r.stdout)
                self.assertIn(made, r.stdout)
            names = sorted(os.listdir(cache))
            infos = [n for n in names if n.startswith("shader_infos")]   # (runtime/gpu_shader_info.h: one file, a record a program)
            names = [n for n in names if n not in infos]
            self.assertEqual(len(infos), 1)
            with open(os.path.join(cache, infos[0]), "rb") as f:
                records, described, at = f.read(), [], 0
            while at < len(records):
                key, _outputs, _sum, stage, size, magic = struct.unpack_from("<QIIHHI", records, at)
                self.assertEqual(magic, 0x31495353)
                described.append((stage, key))
                at += 24 + (size + 7 & ~7)
            wanted, keys = [], []
            for code, size in ((whole(PARTICLES), 32), (whole(SKINNING), 256)):
                h = 1469598103934665603
                for b in code[:-8]:   # (as far as its EXIT)
                    h = (h ^ b) * 1099511628211 % 2 ** 64
                h = (h ^ (size | 1 << 16 | 1 << 32)) * 1099511628211 % 2 ** 64
                keys.append((2, h))   # (SHADER_COMPUTE)
                wanted.append(f"_cs_{h:016x}_00000000_0000000000000000.spv")
            self.assertEqual(sorted(n[n.index("_cs_"):] for n in names), sorted(wanted))
            self.assertEqual(sorted(described), sorted(keys))   # (without one the game translates the program at its first use, in a match too)


# gpu_shader.c's own text of the loads, for 5 storage buffers; then that text as C++, over buffers side by side, apart and empty
LOADS_TEXT = """#include "%s"
int main(void) {
    ShaderInfo info = {.sb_count = 5};
    Ctx c = {.stage = SHADER_COMPUTE, .info = &info, .sb_words = 1, .texel_bufs = 1, .uses_gload2 = 1, .uses_gload4 = 1};
    Str out = {0};
    put_gmem(&c, &out);
    fwrite(out.s, 1, out.n, stdout);
    return 0;
}
"""
LOADS_RUN = """#include <stdio.h>
typedef unsigned uint;
typedef uint uint2 __attribute__((ext_vector_type(2)));
typedef uint uint4 __attribute__((ext_vector_type(4)));
static uint2 u2(uint a, uint b) { uint2 v; v.x = a; v.y = b; return v; }
static uint4 u4(uint a, uint b, uint c, uint d) { uint4 v; v.x = a; v.y = b; v.z = c; v.w = d; return v; }
static uint min(uint a, uint b) { return a < b ? a : b; }
static struct { uint4 sb[32]; } params;
static uint gm0[16], gm1[16], gm2[16], gm3[16], gm4[16];
%s
int main() {
    uint r = 1, bad = 0, across = 0, *gm[5] = {gm0, gm1, gm2, gm3, gm4};
    auto next = [&] { r ^= r << 13; r ^= r >> 17; r ^= r << 5; return r; };
    for (uint n = 0; n < 200000; n++) {
        unsigned long long base = 0x4FFFFFF00ull + (next() %% 64) * 4, at = base;   /* (some across a 4 GB line) */
        uint first = next() %% 5;
        for (uint i = 0; i < 5; i++) {
            uint k = (first + i) %% 5, size = next() %% 9 * 4;
            params.sb[k] = u4((uint)at, (uint)(at >> 32), size, 0u);
            at += size + (next() %% 3 ? 0 : 4 * (next() %% 4));
            for (uint j = 0; j < 16; j++) gm[k][j] = next();
        }
        unsigned long long a = base - 16 + next() %% 44 * 4;
        uint w[4], lo = (uint)a, hi = (uint)(a >> 32);
        for (uint j = 0; j < 4; j++) w[j] = gload_((uint)(a + 4 * j), (uint)((a + 4 * j) >> 32));
        uint2 x = gload2_(lo, hi);
        uint4 y = gload4_(lo, hi);
        bad += x.x != w[0] || x.y != w[1] || y.x != w[0] || y.y != w[1] || y.z != w[2] || y.w != w[3];
        across += w[0] && w[3];
    }
    printf("%%u different, %%s", bad, across > 50000 ? "enough of them whole" : "too few whole");
    return 0;
}
"""


@unittest.skipUnless(os.path.exists(cc.CLANG) and os.name == "nt", "clang (deps/llvm) only")
class LoadTests(unittest.TestCase):
    def test_words_read_together_are_those_read_one_by_one(self):
        with tempfile.TemporaryDirectory() as d:
            def run(name, text, *flags):
                path, exe = os.path.join(d, name), os.path.join(d, name + ".exe")
                Path(path).write_text(text, encoding="utf-8")
                r = subprocess.run([cc.CLANG, "/nologo", "/O1", "-w", *cc.LINK_FLAGS, *flags, path, "/Fe" + exe, "/Fo" + d + os.sep,
                                    "/link", *cc.LINK_OPTIONS], capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                return subprocess.run([exe], capture_output=True, text=True, check=True).stdout
            text = run("text.c", LOADS_TEXT % (ROOT / "runtime" / "gpu_shader.c").as_posix(), *cc.CFLAGS)
            self.assertIn("uint4 gload4_(", text)
            text = re.sub(r"= uint([24])\(", r"= u\1(", text.replace("[loop]", ""))
            self.assertEqual(run("run.cpp", LOADS_RUN % text), "0 different, enough of them whole")


if __name__ == "__main__":
    unittest.main()
