"""The split log (runtime/hle_rb_core.c, between its INPUT_LOG markers): what each fighter did and remembers of its inputs, for a DESYNC's
report, and whether this game's own runs of a frame agree. The code there is built alone with clang over a made up control module: every
run of a frame has its line, the middle of a catch-up too; the sum is the same for the same inputs and another for one frame of a
command's life; a module of another kind is not read. A frame run again after a load with the same pads that comes out different is
said, by what differs and in whom, a few times a fight and no more; with other pads, or on new ground, nothing is compared. No game."""
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc
from test_rb_net import HAVE_CLANG

SOURCE = r'''
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "hle_rb_net.h"
typedef unsigned char u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64;
#define BOMA 0x1000ull
#define MODULE 0x2000ull
static u8 mem[0x4000];
static void at(u64 a, int n) { if (a < BOMA || a + n > sizeof mem) { printf("read from elsewhere: %llx\n", (unsigned long long)a); exit(1); } }
static u32 ld32(u64 a) { u32 v; at(a, 4); memcpy(&v, mem + a, 4); return v; }
static u64 ld64(u64 a) { u64 v; at(a, 8); memcpy(&v, mem + a, 8); return v; }
static void st32(u64 a, u32 v) { memcpy(mem + a, &v, 4); }
static void st64(u64 a, u64 v) { memcpy(mem + a, &v, 8); }
#define G2H(a) ((void *)(mem + (a)))
static int net_mode = 2, rb_fast, catch_last; static u32 conf;
void rb_upper_get(long long *used, long long *unmarked, char *where, size_t cap) { static int n; *used = 5 + n; *unmarked = n; n += 2; if (cap) snprintf(where, cap, " a.dll+0x10"); }
@@FREC@@
static u64 in_boma[8]; static FFrame now; static u32 pads = 1; static u64 gens = 1;
#define rbn_confirmed() conf
@@INPUT_LOG@@
static void module(u64 table) {
    static const u32 many[4] = {31, 28, 18, 27}, life[4] = {0x154, 0x173, 0x18f, 0x1a1};
    st64(BOMA + 0x48, MODULE); st64(MODULE, table);
    for (int g = 0; g < 4; g++) { st64(MODULE + 0x570 + 0x28 * g, many[g]); st64(MODULE + 0x578 + 0x28 * g, MODULE + life[g]); }
}
static void note(u32 f) { now.f[0].mf = (float)f; in_note(f, &now, gens, pads); }
static void frames(u32 a, u32 b) { for (; a <= b; a++) note(a); }
static void own(const char *what) {   /* (two rollbacks' worth of a fight each) */
    int n = !strcmp(what, "often") ? 9 : 1;
    conf = 1000; frames(100, 110);
    if (!strcmp(what, "resync")) in_resync_ran();
    if (!strcmp(what, "pads")) pads = 2;
    rb_fast = 1;
    while (n--) {
        frames(105, 107);
        if (!strcmp(what, "action") || !strcmp(what, "often") || !strcmp(what, "resync wrong")) now.f[0].st ^= 0x1e6;
        if (!strcmp(what, "pads")) now.f[0].st = 7;
        if (!strcmp(what, "input")) mem[MODULE + 0x154 + 5]++;
        if (!strcmp(what, "generator")) gens++;
        if (!strcmp(what, "body")) now.body[0][3]++;
        frames(108, 110);
    }
    rb_fast = 0; frames(111, 112); in_say(0);
}
int main(int argc, char **argv) {
    module(atoi(argv[2]) ? IN_CTRL_TABLE : 0x7104f00000ull); now.n = 1; in_boma[0] = BOMA; now.f[0].entry = 1; now.f[0].st = 0x1dc;
    in_reset(); in_say(1);
    if (!strcmp(argv[1], "own")) { mem[MODULE + 0x154 + 5] = 7; if (!strcmp(argv[3], "resync wrong")) in_resync = 1; own(argv[3]); return 0; }
    float up = 1; memcpy(mem + MODULE + 0x34, &up, 4); st32(MODULE + 0x568, 0x420); mem[MODULE + 0x154 + 5] = 7; mem[MODULE + 0x154 + 10] = 3;
    conf = 100;
    for (u32 f = 98; f <= 102; f++) note(f);                             /* 98 to 101: real pads behind them; 102: a guess */
    rb_fast = 2; note(101); mem[MODULE + 0x154 + 5] = 6; note(102);   /* run again; one frame of life less */
    rb_fast = 0; catch_last = 1; conf = 102; note(103);
    for (u32 f = 104; f < 2000; f++) if (argc > 3) note(f);              /* (the ring goes round) */
    in_show(argc > 3 ? 1990 : 99, argc > 3 ? 1992 : 103);
    return 0;
}
'''


def block():
    core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
    a = core.index('/* INPUT_LOG begin */')
    return core[a:core.index('/* INPUT_LOG end */', a)]


def records():
    core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
    return '\n'.join(re.search(rf'^typedef struct {n} \{{.*\}} {n};$', core, re.M).group(0) for n in ('FRec', 'FFrame'))


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class InputLog(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix='rbinputlog ')
        src = os.path.join(cls.tmp.name, 'inputlog.c')
        Path(src).write_text(SOURCE.replace('@@INPUT_LOG@@', block()).replace('@@FREC@@', records()), encoding='utf-8')
        cls.exe = os.path.join(cls.tmp.name, 'inputlog.exe' if os.name == 'nt' else 'inputlog')
        if os.name == 'nt':
            cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + cls.exe, '/Fo' + cls.tmp.name + os.sep, '/link', *cc.LINK_OPTIONS]
        else:
            cmd = ['clang', '-O1', '-w', '-I', str(ROOT / 'runtime'), src, '-o', cls.exe]
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def lines(self, *args):
        r = subprocess.run([self.exe, *args], capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertTrue(all(len(l) < 255 for l in r.stderr.splitlines()[1:]))   # (longer ones are cut in testers' reports)
        return re.findall(r'^\[rb\]    (\d+)(a?)(g?) P2 ([0-9a-f]{8}) (.*)$', r.stderr, re.M)

    def test_every_run_in_order(self):
        got = self.lines('1', '1')
        self.assertEqual([l[:3] for l in got], [('99', '', ''), ('100', '', ''), ('101', '', ''), ('102', '', 'g'), ('101', 'a', ''), ('102', 'a', 'g'), ('103', 'a', '')])
        self.assertIn('stick 0.00,1.00 ', got[0][4])
        self.assertTrue(got[0][4].endswith('cmd 420 0 0 0 life 1.5:7 1.10:3'), got[0][4])
        self.assertTrue(got[5][4].endswith('life 1.5:6 1.10:3'), got[5][4])

    def test_the_sum(self):
        s = [l[3] for l in self.lines('1', '1')]
        self.assertEqual(len(set(s[:5])), 1)      # (the same inputs)
        self.assertEqual(s[5], s[6])
        self.assertNotEqual(s[4], s[5])           # (one command lives a frame less)

    def test_the_ring(self):
        self.assertEqual([l[0] for l in self.lines('1', '1', 'round')], ['1990', '1991', '1992'])

    def test_another_module(self):   # (its fighter is still there, without the inputs)
        got = self.lines('1', '0')
        self.assertEqual({l[3] for l in got}, {'00000000'})
        self.assertTrue(got[0][4].endswith('cmd 0 0 0 0 life'), got[0][4])

    def own(self, what):
        r = subprocess.run([self.exe, 'own', '1', what], capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertTrue(all(len(l) < 255 for l in r.stderr.splitlines()), r.stderr)
        total = re.search(r'split log: (\d+) frames run again with the same pads, (\d+) DIFFERENT .* \(after RESYNCs: (\d+), (\d+) different\)', r.stderr)
        return r.stderr, tuple(map(int, total.groups())), re.findall(r'OWN RUN DIFFERS (\d+): logic frame (\d+), player (\d+), ([a-z ]+): (.*) first, (.*) run again \((.*); same pads from frame (\d+)\)', r.stderr)

    def test_own_runs_agree(self):
        text, total, said = self.own('same')
        self.assertEqual((total, said), ((6, 0, 0, 0), []))
        self.assertIn('upper register halves in use: 2; at a 32-byte write with them marked unused: 2; the first ones since the start at a.dll+0x10', text)

    def test_own_run_differs(self):
        for what, name in (('action', 'the action'), ('input', 'the inputs remembered'), ('body', 'the body area')):
            text, total, said = self.own(what)
            self.assertEqual(total, (4, 1, 0, 0))   # (105 to 107 alike, 108 not; what follows from it is not counted)
            self.assertEqual([(s[0], s[1], s[2], s[3], s[6], s[7]) for s in said], [('1', '108', '2', name, 'after a rollback', '105')])
            self.assertEqual(re.findall(r'^\[rb\]    (first|again) (\d+)', text, re.M), [('first', '107'), ('first', '108'), ('again', '107'), ('again', '108')])
        self.assertEqual(self.own('action')[2][0][4:6], ('1dc/0', '3a/0'))
        self.assertEqual([(s[1], s[3]) for s in self.own('generator')[2]], [('108', 'the generators')])

    def test_after_a_resync(self):
        text, total, said = self.own('resync')
        self.assertEqual((total, said), ((6, 0, 6, 0), []))
        self.assertIn('after the RESYNC this game ran logic frames 105..110 again with the same pads: all as before', text)
        text, total, said = self.own('resync wrong')
        self.assertEqual((total, said[0][6]), ((4, 1, 4, 1), 'after a RESYNC'))
        self.assertNotIn('all as before', text)

    def test_other_pads(self):   # (a wrong guess put right: what comes out is another fight, no fault)
        self.assertEqual(self.own('pads')[1:], ((0, 0, 0, 0), []))

    def test_capped(self):
        _, total, said = self.own('often')
        self.assertEqual((total[1], len(said)), (9, 3))


if __name__ == '__main__':
    unittest.main()
