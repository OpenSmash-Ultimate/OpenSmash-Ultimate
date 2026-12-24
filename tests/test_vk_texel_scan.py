"""gpu_vk.c's blocks_need_punch looks at a few bits of a BC3 or BC7 block to say whether decoding it and mending its
clear texels (punch_clear_texels) would change one. Its answer must be the full decode's, for every block."""
from pathlib import Path
import os
import re
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc

DECODER = ROOT / 'ssbu-recomp/runtime/tex_decode.c'
SOURCE = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
NEVER = {0x41, 0x42, 0x43, 0x45, 0x46, 0x47}   # BC1 and BC2, plain and sRGB: shown below never to need mending


def cut(marker, last=None):
    """The function that starts with marker (to the end of the one that starts with last)."""
    for m in (marker, last or marker):
        if SOURCE.count(m) != 1:
            raise AssertionError(f'{m!r} is in gpu_vk.c {SOURCE.count(m)} times, not once')
    return SOURCE[SOURCE.index(marker):SOURCE.index('\n}\n', SOURCE.index(last or marker)) + 3]


HARNESS = r'''
#include <stdint.h>
#include <stdio.h>
#include <string.h>
typedef uint8_t u8;
typedef uint32_t u32;
typedef uint64_t u64;
int tex_decode_block_rgba8(int nvn_format, const uint8_t *blk, uint8_t *out, int pitch);
''' + cut('static int punch_clear_texels(') + cut('static u32 block_bits(', 'static int blocks_need_punch(') + r'''
static u64 seed = 0x9E3779B97F4A7C15ull;   /* (fixed: every run has the same blocks) */
static u64 rnd(void) { seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed * 0x2545F4914F6CDD1Dull; }
static u32 below(u32 n) { return (u32)((rnd() >> 32) % n); }

/* what is counted: BC7 mode 0-7 and 8 (no mode bit), 9/10 BC3 (a0 > a1, a0 <= a1), 11-16 BC1 and BC2 */
enum { BC3_KIND = 9, OLD_KIND = 11, KINDS = 17 };
static const char *const kind_name[KINDS] = {"bc7_0", "bc7_1", "bc7_2", "bc7_3", "bc7_4", "bc7_5", "bc7_6", "bc7_7", "bc7_none",
    "bc3_gt", "bc3_le", "bc1_41", "bc1_42", "bc1_45", "bc1_46", "bc2_43", "bc2_47"};
static const int old_format[6] = {0x41, 0x42, 0x45, 0x46, 0x43, 0x47};
static u32 counts[KINDS][2][2];   /* [kind][random][answer] */
static u32 turned[2][4][2][2];    /* modes 4 and 5: [mode][rotation][index selection][answer] */
static u32 parted[64][2];         /* mode 7: [partition][answer] */
static u32 black[KINDS][2];       /* BC1, BC2: black texels, [alpha not 0] */
static u8 kept[2][2][16][16];     /* some blocks of each answer, for runs(): [BC7][answer] */
static u32 nkept[2][2], wrong, failed;
static int is_random;

static void check(int nvn, const u8 *b) {
    u8 px[64], was[64];
    u32 kind, bc7 = nvn == 0x4E;
    int fail = tex_decode_block_rgba8(nvn, b, px, 16);
    memcpy(was, px, 64);
    int want = fail || punch_clear_texels(px, 16);
    int got = nvn == 0x48 || bc7 ? blocks_need_punch(nvn, b, 1) != 0 : 0;   /* (the others are never asked: "no") */
    failed += fail != 0;
    if (bc7) for (kind = 0; kind < 8 && !(b[0] >> kind & 1); kind++) {}
    else if (nvn == 0x48) kind = BC3_KIND + (b[0] <= b[1]);
    else for (kind = OLD_KIND; old_format[kind - OLD_KIND] != nvn; kind++) {}
    counts[kind][is_random][want]++;
    if (kind == 4) turned[0][b[0] >> 5 & 3][b[0] >> 7][want]++;
    if (kind == 5) turned[1][b[0] >> 6][0][want]++;
    if (kind == 7) parted[b[1] & 63][want]++;
    if (kind >= OLD_KIND)
        for (int i = 0; i < 64; i += 4) if (was[i] <= 1 && was[i + 1] <= 1 && was[i + 2] <= 1) black[kind][was[i + 3] != 0]++;
    if (nvn == 0x48 || bc7) memcpy(kept[bc7][want][nkept[bc7][want]++ & 15], b, 16);
    if (got == want || wrong++ >= 8) return;
    printf("wrong %s format 0x%02X block", kind_name[kind], (u32)nvn);
    for (int i = 0; i < 16; i++) printf(" %02X", b[i]);
    printf(": scan says %d, decoding says %d", got, want);
    for (int i = 0; i < 16; i++)
        if (memcmp(was + i * 4, px + i * 4, 4)) {
            printf(", texel %d is (%d,%d,%d,%d)", i, was[i * 4], was[i * 4 + 1], was[i * 4 + 2], was[i * 4 + 3]);
            break;
        }
    puts("");
}

/* BC7 from the specification: the mode's number of 0 bits and a 1, partition, rotation, index selection, every
 * endpoint's red, then green, blue, alpha, the p-bits, the indices; the first bit is byte 0's lowest */
static const u32 subsets[8] = {3, 2, 3, 2, 1, 1, 1, 2}, part_bits[8] = {4, 6, 6, 6, 0, 0, 0, 6}, colour_bits[8] = {4, 6, 5, 7, 5, 7, 7, 5},
                 alpha_bits[8] = {0, 0, 0, 0, 6, 8, 7, 5}, p_bits[8] = {6, 2, 0, 4, 0, 0, 2, 4};
typedef struct { u32 mode, part, rot, sel, p, e[4][6]; } Make;   /* e: [red green blue alpha][endpoint] */
static void put(u64 *w, u32 *at, u32 n, u32 v) {
    u32 o = *at & 63;
    w[*at >> 6] |= (u64)v << o;
    if (o + n > 64) w[1] |= (u64)v >> (64 - o);
    *at += n;
}
static void bytes_of(const u64 *w, u8 *b) { for (int i = 0; i < 16; i++) b[i] = (u8)(w[i >> 3] >> (i & 7) * 8); }
/* index bits: all 0, all 1, stripes, or random */
static u64 some_indices(void) {
    switch (below(8)) { case 0: return 0; case 1: return ~0ull; case 2: return 0xAAAAAAAAAAAAAAAAull; case 3: return 0x5555555555555555ull; default: return rnd(); }
}
static void build(const Make *k, u64 i0, u64 i1, u8 *b) {
    u64 w[2] = {0, 0};
    u32 at = 0, m = k->mode;
    put(w, &at, m + 1, 1u << m);
    if (part_bits[m]) put(w, &at, part_bits[m], k->part);
    if (m == 4 || m == 5) put(w, &at, 2, k->rot);
    if (m == 4) put(w, &at, 1, k->sel);
    for (u32 c = 0; c < 4; c++)
        for (u32 i = 0, n = c < 3 ? colour_bits[m] : alpha_bits[m]; n && i < subsets[m] * 2; i++) put(w, &at, n, k->e[c][i]);
    if (p_bits[m]) put(w, &at, p_bits[m], k->p);
    if (at < 64) { w[0] |= i0 << at; w[1] |= i1; } else w[1] |= i1 << (at - 64);
    bytes_of(w, b);
}

/* Is build() right? With every index 0 (or its highest) the decoder must show each subset's first (or second) endpoint. */
static u32 layout_errors(void) {
    u32 errors = 0;
    for (u32 n = 0; n < 8 * 512; n++) {
        Make k = {n & 7, 0, below(4), below(2), 0, {{0}}};
        u32 m = k.mode, high = n >> 3 & 1;
        u8 b[16], px[64];
        k.part = below(1u << part_bits[m]); k.p = below(1u << p_bits[m]);
        if (m != 4 && m != 5) k.rot = 0;
        for (u32 c = 0; c < 4; c++) for (u32 i = 0; i < 6; i++) k.e[c][i] = below(1u << (c < 3 ? colour_bits[m] : alpha_bits[m]));
        build(&k, high ? ~0ull : 0, high ? ~0ull : 0, b);
        if (tex_decode_block_rgba8(0x4E, b, px, 16)) errors++;
        for (u32 s = 0; s < subsets[m]; s++) {
            u32 i = s * 2 + high, found = 0;
            u8 want[4];
            for (u32 c = 0; c < 4; c++) {
                u32 bits = c < 3 ? colour_bits[m] : alpha_bits[m], v = k.e[c][i];
                if (!bits) { want[c] = 255; continue; }
                if (p_bits[m]) { v = v << 1 | (k.p >> (m == 1 ? s : i) & 1); bits++; }   /* (mode 1: one a subset) */
                want[c] = (u8)(v << (8 - bits) | v >> (2 * bits - 8));
            }
            if (k.rot) { u8 t = want[3]; want[3] = want[k.rot - 1]; want[k.rot - 1] = t; }
            for (u32 t = 0; t < 16; t++) found |= !memcmp(px + t * 4, want, 4);
            errors += !found;
        }
    }
    return errors;
}

/* an endpoint at or near an edge, now and then any */
static u32 edge(u32 bits, int dark) {
    u32 top = (1u << bits) - 1, r = below(dark ? 4 : 8);
    if (dark) return r == 3;
    return r < 3 ? r : r == 3 ? top : r == 4 ? 3 + below(5) : r == 5 ? below(top + 1) : 0;
}
static void loose(u32 mode, u32 times) {   /* every partition, rotation, index selection and p-bit */
    u32 turns = mode == 4 ? 8 : mode == 5 ? 4 : 1;
    for (u32 part = 0; part < 1u << part_bits[mode]; part++)
        for (u32 p = 0; p < 1u << p_bits[mode]; p++)
            for (u32 n = 0; n < times * turns; n++) {
                Make k = {mode, part, n & 3, n >> 2 & 1, p, {{0}}};
                u8 b[16];
                u32 dark = below(8);   /* (a bit a subset) */
                for (u32 c = 0; c < 4; c++)
                    for (u32 i = 0; i < subsets[mode] * 2; i++) k.e[c][i] = edge(c < 3 ? colour_bits[mode] : alpha_bits[mode], dark >> i / 2 & 1);
                if (turns == 1) k.rot = 0;
                build(&k, some_indices(), some_indices(), b);
                check(0x4E, b);
            }
}
static void every(u32 mode) {   /* one subset: all of 0, 1, 2 and the top value in the eight endpoints */
    u32 turns = mode == 4 ? 8 : 4;
    for (u32 set = 0; set < 65536; set++)
        for (u32 n = 0; n < turns * 2; n++) {
            Make k = {mode, 0, mode == 6 ? 0 : n & 3, mode == 4 ? n >> 2 & 1 : 0, mode == 6 ? n & 3 : 0, {{0}}};
            u8 b[16];
            for (u32 c = 0; c < 4; c++)
                for (u32 i = 0; i < 2; i++) {
                    u32 v = set >> (c * 4 + i * 2) & 3;
                    k.e[c][i] = v < 3 ? v : (1u << (c < 3 ? colour_bits[mode] : alpha_bits[mode])) - 1;
                }
            if (n < turns) build(&k, rnd(), rnd(), b); else build(&k, some_indices(), some_indices(), b);
            check(0x4E, b);
        }
}

/* 5:6:5 colours: black, one step from it in each channel, white, any */
static u32 near_black(void) {
    static const u32 some[8] = {0, 0, 0x0001, 0x0020, 0x0800, 0x0821, 0x0040, 0xFFFF};
    u32 r = below(9);
    return r < 8 ? some[r] : below(65536);
}
static u64 colour_block(void) { return (u64)near_black() | (u64)near_black() << 16 | some_indices() << 32; }
static void bc3(u32 a0, u32 a1) {
    u64 w[2] = {(u64)a0 | (u64)a1 << 8 | some_indices() << 16, colour_block()};
    u8 b[16];
    bytes_of(w, b);
    check(0x48, b);
}
static void bc1_bc2(int nvn) {
    u64 w[2] = {colour_block(), 0};
    u8 b[16];
    if (nvn == 0x43 || nvn == 0x47) {   /* (BC2: 4 bits of alpha a texel, then the colours) */
        w[1] = w[0];
        w[0] = below(2) ? some_indices() : rnd() & rnd() & rnd();
        if (!below(4)) w[0] &= 0x1111111111111111ull;   /* (alphas 0 and 1 of 15) */
    }
    bytes_of(w, b);
    check(nvn, b);
}

/* Many blocks in one call: one that needs mending is found wherever it is, and not past the end */
static u32 run_errors(void) {
    u32 errors = 0;
    for (u32 bc7 = 0; bc7 < 2; bc7++) {
        int nvn = bc7 ? 0x4E : 0x48;
        if (nkept[bc7][0] < 16 || nkept[bc7][1] < 16) return 1;
        for (u32 at = 0; at < 16; at++) {
            u8 run[16][16];
            memcpy(run, kept[bc7][0], sizeof run);
            errors += blocks_need_punch(nvn, run[0], 16) != 0;
            memcpy(run[at], kept[bc7][1][at], 16);
            errors += blocks_need_punch(nvn, run[0], 16) != 1;
            errors += blocks_need_punch(nvn, run[0], at) != 0;
        }
    }
    return errors;
}

int main(void) {
    static const u32 edges[4] = {0, 1, 2, 255};
    u64 w[2];
    u8 b[16];
    printf("layout %u\n", layout_errors());
    loose(0, 48); loose(1, 192); loose(2, 768); loose(3, 48); loose(4, 30000); loose(5, 60000); loose(6, 60000); loose(7, 400);
    every(4); every(5); every(6);
    for (u32 n = 0; n < 50000; n++) {   /* no mode bit */
        w[0] = some_indices() & ~0xFFull; w[1] = some_indices();
        bytes_of(w, b);
        check(0x4E, b);
    }
    for (u32 n = 0; n < 65536 * 4; n++) bc3(n & 255, n >> 8 & 255);   /* every pair */
    for (u32 n = 0; n < 65536 * 4; n++) bc3(edges[n & 3], edges[n >> 2 & 3]);
    for (u32 n = 0; n < 65536 * 6; n++) bc1_bc2(old_format[n % 6]);
    is_random = 1;
    for (u32 n = 0; n < 3000000; n++) {
        w[0] = rnd(); w[1] = rnd();
        if (n % 4 == 1) w[0] = (w[0] & ~0xFFull) | (w[0] & 0xFF) << (n >> 2 & 7);   /* (high modes are rare otherwise) */
        bytes_of(w, b);
        check(n % 4 < 2 ? 0x4E : n % 4 == 2 ? 0x48 : old_format[(n >> 2) % 6], b);
    }
    for (u32 k = 0; k < KINDS; k++)
        printf("count %s %u %u %u %u\n", kind_name[k], counts[k][0][1], counts[k][0][0], counts[k][1][1], counts[k][1][0]);
    for (u32 n = 0; n < 12; n++) printf("turned mode%u_rotation%u_selection%u %u %u\n", n < 8 ? 4 : 5, n & 3, n < 8 ? n >> 2 : 0,
                                        turned[n >> 3][n & 3][n < 8 ? n >> 2 : 0][1], turned[n >> 3][n & 3][n < 8 ? n >> 2 : 0][0]);
    for (u32 n = 0; n < 64; n++) printf("parted partition%u %u %u\n", n, parted[n][1], parted[n][0]);
    for (u32 k = OLD_KIND; k < KINDS; k++) printf("black %s %u %u\n", kind_name[k], black[k][1], black[k][0]);
    printf("runs %u\nfailed %u\nwrong %u\n", run_errors(), failed, wrong);
    return 0;
}
'''


class TexelScanTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with tempfile.TemporaryDirectory() as directory:
            src, exe = Path(directory) / 'scan.c', Path(directory) / 'scan.exe'
            src.write_text(HARNESS, encoding='utf-8')
            built = subprocess.run(
                [cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, str(src), str(DECODER), '/Fo' + directory + os.sep,
                 '/Fe' + str(exe), '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-O2', '-std=gnu11', str(src), str(DECODER), '-o', str(exe), '-lm'],
                capture_output=True, text=True, errors='replace')
            if built.returncode:
                raise AssertionError(built.stdout + built.stderr)
            ran = subprocess.run([str(exe)], capture_output=True, text=True)
            if ran.returncode:
                raise AssertionError(f'the harness ended with {ran.returncode}\n{ran.stdout}{ran.stderr}')
        cls.said = ran.stdout
        cls.rows = {}   # {'count': {'bc7_0': [built yes, built no, random yes, random no], ...}, ...}
        cls.totals = {}
        for line in ran.stdout.splitlines():
            word, *rest = line.split()
            if word in ('count', 'turned', 'parted', 'black'):
                cls.rows.setdefault(word, {})[rest[0]] = [int(n) for n in rest[1:]]
            elif len(rest) == 1:
                cls.totals[word] = int(rest[0])
        if os.environ.get('SSBU_TEST_COUNTS'):
            print(ran.stdout)

    def test_the_scan_says_what_the_full_decode_says(self):
        self.assertEqual(self.totals['wrong'], 0, '\n' + '\n'.join(
            line for line in self.said.splitlines() if line.startswith('wrong')))
        self.assertEqual(self.totals['failed'], 0)

    def test_many_blocks_in_one_call(self):
        self.assertEqual(self.totals['runs'], 0)

    def test_the_built_blocks_are_what_they_claim(self):
        self.assertEqual(self.totals['layout'], 0)

    def test_both_answers_came_up_often(self):
        counts = self.rows['count']
        for kind in ('bc7_4', 'bc7_5', 'bc7_6', 'bc7_7', 'bc3_gt', 'bc3_le'):
            self.assertGreater(min(counts[kind][:2]), 5000, (kind, counts[kind]))
        for kind in ('bc7_0', 'bc7_1', 'bc7_2', 'bc7_3', 'bc7_none'):   # (alpha always 255, or always 0)
            self.assertEqual((counts[kind][0], counts[kind][2]), (0, 0), kind)
            self.assertGreater(counts[kind][1], 40000, kind)
        self.assertEqual((len(self.rows['turned']), len(self.rows['parted'])), (12, 64))
        for kind, answers in {**self.rows['turned'], **self.rows['parted']}.items():
            if re.fullmatch('mode4_rotation[123]_selection0', kind):
                # (alpha is then a 5-bit colour, 0 or 8 and up, in steps of 21/64: 0 or 3 and up, never 1)
                self.assertEqual(answers[0], 0, kind)
                answers = answers[1:]
            self.assertGreater(min(answers), 100, (kind, answers))
        self.assertGreater(sum(sum(row[2:]) for row in counts.values()), 2999999)

    def test_bc1_and_bc2_never_need_mending(self):
        for kind, (built_yes, built_no, random_yes, random_no) in self.rows['count'].items():
            if not kind.startswith(('bc1', 'bc2')):
                continue
            self.assertEqual((built_yes, random_yes), (0, 0), kind)
            self.assertGreater(min(built_no, random_no), 60000, kind)
            solid, clear = self.rows['black'][kind]
            self.assertGreater(solid, 10000, kind)   # (black texels, the only ones that could need it)
            if kind not in ('bc1_41', 'bc1_45'):     # (these two have no alpha)
                self.assertGreater(clear, 10000, kind)

    def test_get_texture_asks_for_the_formats_tested_here(self):
        formats = re.findall(r'int nvn = want1d \? 0 :([^;]*);', SOURCE)
        self.assertEqual(len(formats), 1)
        formats = {int(n, 16) for n in re.findall(r'0x[0-9A-Fa-f]+', formats[0])}
        loops = [line for line in SOURCE.splitlines() if '&& !need &&' in line]
        self.assertEqual(len(loops), 1)
        not_asked = {int(n, 16) for n in re.findall(r'nvn != (0x[0-9A-Fa-f]+)', loops[0])}
        self.assertLessEqual(not_asked, NEVER)
        self.assertEqual(formats - not_asked, {0x48, 0x4E})


if __name__ == '__main__':
    unittest.main()
