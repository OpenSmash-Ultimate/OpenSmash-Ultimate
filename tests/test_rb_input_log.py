"""The remembered inputs a DESYNC's report shows (runtime/hle_rb_core.c, between its INPUT_LOG markers). The code there is built alone
with clang over a made up control module: every run of a frame has its line, the middle of a catch-up too; the sum is the same for
the same inputs and another for one frame of a command's life; without SSBU_RB_LOG, and for a module of another kind, nothing is
read or said. No game."""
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
typedef unsigned char u8; typedef uint32_t u32; typedef uint64_t u64;
#define BOMA 0x1000ull
#define MODULE 0x2000ull
static u8 mem[0x4000];
static void at(u64 a, int n) { if (a < BOMA || a + n > sizeof mem) { printf("read from elsewhere: %llx\n", (unsigned long long)a); exit(1); } }
static u32 ld32(u64 a) { u32 v; at(a, 4); memcpy(&v, mem + a, 4); return v; }
static u64 ld64(u64 a) { u64 v; at(a, 8); memcpy(&v, mem + a, 8); return v; }
static void st32(u64 a, u32 v) { memcpy(mem + a, &v, 4); }
static void st64(u64 a, u64 v) { memcpy(mem + a, &v, 8); }
#define G2H(a) ((void *)(mem + (a)))
static int rb_log, net_mode = 2, rb_fast, catch_last; static u32 conf;
static u64 in_boma[8]; static u8 in_entry[8]; static u32 in_n;
#define rbn_confirmed() conf
@@INPUT_LOG@@
static void module(u64 table) {
    static const u32 many[4] = {31, 28, 18, 27}, life[4] = {0x154, 0x173, 0x18f, 0x1a1};
    st64(BOMA + 0x48, MODULE); st64(MODULE, table);
    for (int g = 0; g < 4; g++) { st64(MODULE + 0x570 + 0x28 * g, many[g]); st64(MODULE + 0x578 + 0x28 * g, MODULE + life[g]); }
}
int main(int argc, char **argv) {
    rb_log = atoi(argv[1]); module(atoi(argv[2]) ? IN_CTRL_TABLE : 0x7104f00000ull); in_n = 1; in_boma[0] = BOMA; in_entry[0] = 1;
    float up = 1; memcpy(mem + MODULE + 0x34, &up, 4); st32(MODULE + 0x568, 0x420); mem[MODULE + 0x154 + 5] = 7; mem[MODULE + 0x154 + 10] = 3;
    conf = 100;
    for (u32 f = 98; f <= 102; f++) in_note(f);                             /* 98 to 101: real pads behind them; 102: a guess */
    rb_fast = 2; in_note(101); mem[MODULE + 0x154 + 5] = 6; in_note(102);   /* run again; one frame of life less */
    rb_fast = 0; catch_last = 1; conf = 102; in_note(103);
    for (u32 f = 104; f < 2000; f++) if (argc > 3) in_note(f);              /* (the ring goes round) */
    in_show(argc > 3 ? 1990 : 99, argc > 3 ? 1992 : 103);
    return 0;
}
'''


def block():
    core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
    a = core.index('/* INPUT_LOG begin */')
    return core[a:core.index('/* INPUT_LOG end */', a)]


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class InputLog(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix='rbinputlog ')
        src = os.path.join(cls.tmp.name, 'inputlog.c')
        Path(src).write_text(SOURCE.replace('@@INPUT_LOG@@', block()), encoding='utf-8')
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

    def test_off(self):
        self.assertEqual(self.lines('0', '1'), [])
        self.assertEqual(self.lines('1', '0'), [])


if __name__ == '__main__':
    unittest.main()
