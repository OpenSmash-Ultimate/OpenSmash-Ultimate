"""gpu_vk.c leaves the arc of Zelda's down smash (pipeline 77f31e8d) out on GeForce RTX 50 cards: which cards, told by their PCI
device numbers alone, the switch SSBU_VK_ZELDA_ARC, the shipped list's record it means, and that nothing counts it as missing."""
from pathlib import Path
import os
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc

SOURCE = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
NV, AMD, INTEL = 0x10de, 0x1002, 0x8086
# (the PCI ID Repository's list of 25/12/2026; NVIDIA's open-gpu-kernel-modules 620.85.02 names the same ones)
RTX50 = {0x2b85: '5090', 0x2b87: '5090 D', 0x2b8c: '5090 D v2', 0x2c02: '5080', 0x2c05: '5070 Ti', 0x2c09: '5070 (GB203)', 0x2c18: '5090 laptop',
         0x2c19: '5080 laptop', 0x2c58: '5090 laptop', 0x2c59: '5080 laptop', 0x2d04: '5060 Ti', 0x2d05: '5060', 0x2d18: '5070 laptop', 0x2d19: '5060 laptop',
         0x2d58: '5070 laptop', 0x2d59: '5060 laptop', 0x2d83: '5050', 0x2d98: '5050 laptop', 0x2dd8: '5050 laptop', 0x2f02: '5070 SUPER', 0x2f04: '5070',
         0x2f06: '5060 (GB205)', 0x2f18: '5070 Ti laptop', 0x2f58: '5070 Ti laptop', 0x2bb1: 'RTX PRO 6000', 0x2c38: 'RTX PRO 5000 laptop', 0x2dd9: 'GB207'}
OTHERS = [(NV, 0x2684, '4090'), (NV, 0x2704, '4080'), (NV, 0x2786, '4070'), (NV, 0x2882, '4060'), (NV, 0x28a0, '4060 laptop'), (NV, 0x2204, '3090'), (NV, 0x2206, '3080'),
          (NV, 0x2484, '3070'), (NV, 0x2503, '3060'), (NV, 0x2507, '3050'), (NV, 0x1e04, '2080 Ti'), (NV, 0x1f02, '2070'), (NV, 0x1f08, '2060'), (NV, 0x2184, '1660'),
          (NV, 0x1f82, '1650'), (NV, 0x1b06, '1080 Ti'), (NV, 0x1c82, '1050 Ti'), (NV, 0x1eb0, 'Quadro RTX 5000'), (NV, 0x26b2, 'RTX 5000 Ada'), (NV, 0x28ba, 'RTX 500 Ada laptop'),
          (NV, 0x2901, 'B200'), (NV, 0x2b00, 'Jetson Thor'), (NV, 0x2e12, 'GB10'), (NV, 0x2e03, 'RTX Spark'), (NV, 0x2f80, 'a GB205 card sound device'),
          (AMD, 0x73bf, 'RX 6800 XT'), (AMD, 0x7550, 'RX 9070 XT'), (AMD, 0x2c02, 'an AMD number like a 5080'), (INTEL, 0x56a0, 'Arc A770'), (INTEL, 0xe20b, 'Arc B580'),
          (INTEL, 0x2f04, 'an Intel number like a 5070'), (0, 0, 'none')]


def block(start, end):
    a = SOURCE.index(start)
    return SOURCE[a:SOURCE.index(end, a)]


class Card(unittest.TestCase):
    def run_program(self, code, **env):
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d) / 't.c', Path(d) / ('t.exe' if os.name == 'nt' else 't')
            src.write_text('#define _CRT_SECURE_NO_WARNINGS\n#include <stdio.h>\n#include <stdlib.h>\ntypedef unsigned int u32;\ntypedef unsigned long long u64;\n' + code)
            line = [cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, str(src), '/Fo' + d + os.sep, '/Fe' + str(exe), '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['cc', '-O2', str(src), '-o', str(exe)]
            made = subprocess.run(line, capture_output=True, text=True)
            self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
            clean = {k: v for k, v in os.environ.items() if k != 'SSBU_VK_ZELDA_ARC'}
            return [subprocess.run([str(exe)], capture_output=True, text=True, env={**clean, **e}) for e in env.get('envs', [{}])]

    def test_the_cards(self):
        cards = [(NV, i, n) for i, n in RTX50.items()] + OTHERS
        code = block('#define ZELDA_ARC_PS', '/* What each compiling thread is making') + 'int main(void) {\n' \
            + ''.join(f'    printf("%d\\n", rtx50_card({v}u, {i}u));\n' for v, i, _ in cards) \
            + '    u32 n = 0; for (u32 i = 0; i < 0x10000; i++) n += rtx50_card(0x10de, i);\n    printf("%u\\n", n);\n    arc_out_set(0x10de, 0x2c02); printf("%d\\n", arc_out);\n    arc_out_set(0x1002, 0x73bf); printf("%d\\n", arc_out);\n' \
            + '    arc_asked += arc_asked_at + ZELDA_ARC_PS;\n    return 0;\n}\n'
        as_it_is, drawn, out = self.run_program(code, envs=[{}, {'SSBU_VK_ZELDA_ARC': '1'}, {'SSBU_VK_ZELDA_ARC': '0'}])
        said = as_it_is.stdout.split()
        for (vendor, device, name), got in zip(cards, said):
            self.assertEqual(got, '1' if vendor == NV and device in RTX50 else '0', f'{name} ({vendor:04x}:{device:04x})')
        self.assertEqual(said[len(cards):], [str(5 * 128), '1', '0'])
        self.assertEqual(as_it_is.stderr.count('\n'), 1)
        self.assertIn('left out on this card (10de:2c02): the arc of Zelda\'s down smash, pipeline 77f31e8d: GeForce RTX 50 cards lost', as_it_is.stderr)
        self.assertEqual(drawn.stdout.split()[-2:], ['0', '0'])
        self.assertIn('SSBU_VK_ZELDA_ARC=1', drawn.stderr)
        self.assertEqual(out.stdout.split()[-2:], ['1', '1'])

    def test_the_shipped_list_names_it_once(self):
        # (the pixel program's hash is what the list knows the pipeline by; another state of it would be the arc too)
        data, sums = (ROOT / 'media/vulkan_pipelines.warm').read_bytes(), []
        for at in range(32, len(data) - 439, 440):
            kind, total, vs = struct.unpack_from('<IIQ', data, at)
            if 0x66030d9d1ae9eecb in (vs, struct.unpack_from('<Q', data, at + 32)[0]):
                sums.append((kind, f'{total:08x}', f'{vs:016x}'))
        self.assertEqual(sums, [(1, '77f31e8d', '4ad57adbdfd50e81')])
        self.assertIn('#define ZELDA_ARC_PS 0x66030d9d1ae9eecbull', SOURCE)

    def test_neither_made_nor_missing(self):
        one = block('static LONG warm_one(u32 i, int keep) {', '/* ---- the suspects')
        self.assertLess(one.index('r->ps.hash == ZELDA_ARC_PS) { made = LEFT_OUT; goto out; }'), one.index('pipe_make('))
        draw = SOURCE.index('if (arc_out && ps && ps->hash == ZELDA_ARC_PS) {   /* (before the lookup')
        self.assertLess(draw, SOURCE.index(': get_pipeline(&key, vs, ps);'))   # (no pipeline made in play, no failed one)
        told = block('static void load_all_told(void) {', '/* (Prepare Shaders\' pass) A record another thread')
        numbers = ''.join(l + '\n' for l in SOURCE.splitlines() if l.startswith(('#define SUSPECT ', '#define LEFT_OUT ')))
        code = numbers + r'''
typedef int LONG;
#define SHADER_COMPUTE 2
typedef struct { u64 hash; u32 stage, vs_outputs; } K; typedef struct { u32 kind, sum; K vs, ps; } WarmRecord; typedef struct { int refused; } WarmShader; typedef struct { int state; } Pipe;
static WarmRecord warm_records[5] = {{1, 1, {1, 0, 0}, {2, 1, 0}}, {1, 2, {3, 0, 0}, {4, 1, 0}}, {1, 0x77f31e8d, {5, 0, 0}, {6, 1, 0}}, {1, 4, {7, 0, 0}, {8, 1, 0}}, {1, 5, {9, 0, 0}, {10, 1, 0}}};
static LONG warm_taken[5] = {2, 3, LEFT_OUT, 2, SUSPECT};
static Pipe made = {1}, *warm_pipe[5] = {&made, 0, 0, &made, 0};
static u32 warm_nrecords = 5, warm_dropped, compiled_anew, computed_from = ~0u; static struct { u32 n; } computed; static int pass_failed, load_safe; static u64 warm_bytes0;
static u64 private_bytes(void) { return 0; }
static WarmShader *warm_find(const K *k) { (void)k; return 0; }
''' + told + 'int main(void) { load_all_told(); return 0; }\n'
        run, = self.run_program(code)
        # (the arc is no part of the count; one of those made last and alone, SUSPECT, that was never made is still missing)
        self.assertIn('3 of 4 listed are ready; 0 without a file, 0 refused, 0 the driver stops at, 1 not loaded', run.stderr)
        self.assertEqual(run.stderr.count('missing pipeline'), 1)
        self.assertIn('(sum 00000005): no room for it', run.stderr)

    def test_a_lost_device_says_whether_it_was_asked_for(self):
        report = block('static void lost_report(const char *doing) {', 'static void vk_status_lines(void)')
        self.assertIn('is left out on this card: asked for %llu times, the last in frame %llu', report)


if __name__ == '__main__':
    unittest.main()
