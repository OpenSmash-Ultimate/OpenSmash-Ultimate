# SPDX-License-Identifier: GPL-3.0-or-later
"""runtime/debug_perf_session.c, SSBU_PERF_FIGHTS=1 (a pre-release's launcher): a line of reports/perf_fights.jsonl for each fight, with only
that fight's numbers, the second fight of a session too, one with no set-up of its own, one the game is closed in; and without the switch
the session's file as it always was and no other. Windows with clang-cl only (run on its source, without a game); on macOS and Linux
that both files are written in an install that has no reports folder yet."""
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

HAVE = sys.platform == 'win32' and bool(cc.CLANG) and os.path.exists(cc.CLANG)

SOURCE = r'''#include <windows.h>
#include <stdio.h>
#include <string.h>
#include "perf_fight.h"
void perf_frame_shown(void);
void perf_session_clean_exit(void);
void h264_ahead_closed(void) {}   /* (gpu_h264.c) */
void perf_rb_catch(int depth, double ms);
void perf_shader_wait(double ms);
static int key(unsigned long long c, char *out, size_t cap) { snprintf(out, cap, "%s", c == 1 ? "mario" : "fox"); return c != 9; }
static void show(int n) { while (n-- > 0) { Sleep(1); perf_frame_shown(); } }
static void setup(int stage) { perf_fight_setup(0, 1, 0x11aabbccddull + stage); perf_fight_setup(1, 2, 0); perf_fight_setup(2, 9, 0); perf_fight_setup(9, 9, 0); }
extern unsigned long long gfx_stat_card_bytes, (*gfx_card_ask)(void);
extern unsigned perf_stat_pipelines, rt_romfs_blocks_open;
static unsigned long long card(void) { return 900ull << 20; }
int swap_waiting(void) { return 0; }   /* (hle_swap.c) */
int main(int argc, char **argv) {
    int cost = argc > 1 && !strcmp(argv[1], "cost");
    perf_fight_keys(key);
    if (argc > 1 && !strcmp(argv[1], "pipes")) {
        PerfPipe p = {0xabc, 0x1f, 0x11, 0, 0, 3.4, "3.0.0"};
        perf_frame_shown();
        perf_pipe_made(&p);   /* (before the renderer has told its list: not counted) */
        perf_pipe_list(0x5eed);
        setup(0); show(3); perf_fight_flag(1, 0, ~0u); show(5); perf_fight_flag(0, 0, 0); show(100);   /* none missing */
        p.sum = 1; perf_pipe_made(&p);   /* (the menus') */
        setup(0); show(3);
        p.sum = 2; p.listed = 1; perf_pipe_made(&p); p.sum = 3; p.listed = 0; p.ps = 0x22; p.ms = 900.6; perf_pipe_made(&p);   /* (while it loads) */
        perf_fight_flag(1, 0, ~0u); show(5); p.ms = 1; perf_pipe_made(&p); perf_fight_flag(0, 0, 0); show(100);
        setup(0); show(3); perf_fight_flag(1, 0, ~0u); show(5);
        for (int i = 0; i < 200; i++) { p.sum = 0x100 + i; p.listed = i % 4 != 0; p.ms = 1 + i; perf_pipe_made(&p); }
        perf_fight_flag(0, 0, 0); show(100);
        return 0;
    }
    if (argc > 1 && !strcmp(argv[1], "left")) {   /* online fights of the game's own netcode, and why */
        perf_frame_shown();
        setup(0); perf_fight_flag(1, 1, 7); show(5); perf_fight_flag(0, 1, 7); show(100);                                     /* rollback never asked */
        setup(0); perf_fight_left("players", 3, 2); perf_fight_flag(1, 1, 7); show(5); perf_fight_flag(0, 1, 7); show(100);
        setup(0); perf_fight_left("no_answer", 2, 1); perf_fight_flag(1, 0, 7); show(5); perf_fight_flag(0, 0, 7); show(100);   /* (no online one) */
        setup(0); perf_fight_left("", 0, 0); perf_fight_flag(1, 1, 7); show(5);
        PerfFightNet r = {3}; perf_fight_net(&r); perf_fight_flag(0, 1, 7); show(100);                                        /* rollback's */
        return 0;
    }
    if (cost) {   /* what a frame costs with it: the bench's number (tests print it, no limit but a loose one) */
        LARGE_INTEGER f, a, b;
        QueryPerformanceFrequency(&f);
        perf_frame_shown(); setup(0); perf_fight_flag(1, 0, ~0u); perf_frame_shown();
        QueryPerformanceCounter(&a);
        for (int i = 0; i < 1000000; i++) { perf_frame_shown(); perf_rb_catch(2, 3.0); perf_fight_rtt(50); }
        QueryPerformanceCounter(&b);
        printf("%.1f\n", (double)(b.QuadPart - a.QuadPart) * 1e9 / (double)f.QuadPart / 1e6);
        return 0;
    }
    show(20);
    /* the first: rollback, online */
    setup(0); show(10);
    perf_rb_catch(9, 9); perf_fight_rtt(400);   /* (before GO: not the fight's) */
    perf_fight_flag(1, 1, 7); show(30);
    perf_fight_flag(0, 1, 7); show(3); perf_fight_flag(1, 1, 7);   /* (a rollback took the end back) */
    for (int i = 0; i < 100; i++) { perf_rb_catch(i == 7 ? 6 : 2, i < 99 ? 3 : 20); perf_fight_rtt(i < 90 ? 60 : 90); }
    perf_shader_wait(12); show(30);
    perf_fight_flag(0, 1, 7);
    PerfFightNet n = {3, 5, 40, 2, 1, 7, 0x00112233aabbccddull, "normal", 710};
    gfx_stat_card_bytes = 1536ull << 20; perf_stat_pipelines = 15752;   /* (Vulkan's) */
    n.impossible = 2; n.unguarded = 9;
    n.own_same = 812; n.own_diff = 2; n.own_diff_resync = 1; n.own_frame = 9705; n.own_what = 2; n.upper = 3; n.upper_unmarked = 0;
    perf_fight_net(&n);
    n.impossible = n.unguarded = 0; n.own_diff = 0; n.upper = -1;   /* (no Windows; the next fight that has them) */
    show(100);
    /* the second: offline, another stage */
    rt_romfs_blocks_open = 7;   /* (set once at the game's start; here to see both) */
    gfx_stat_card_bytes = 0; perf_stat_pipelines = 0; gfx_card_ask = card;   /* (Direct3D 11's: asked after a fight alone) */
    setup(1); show(10); perf_fight_flag(1, 0, ~0u); show(12); Sleep(90); show(8); perf_fight_flag(0, 0, 0); show(100);
    /* the same match's sudden death */
    perf_fight_flag(1, 0, ~0u); show(10); perf_fight_flag(0, 0, 0); show(100);
    /* a rollback fight left from its pause menu: no word of the rollback's until the next match is set up, and that one not the next fight's */
    n.slipped = 43; n.desyncs = 0; n.end = 0; n.delay = 4;
    setup(0); show(5); perf_fight_flag(1, 1, 7); show(5); perf_fight_live(&n); show(5); perf_fight_flag(0, 0, 0); show(100); perf_fight_net(&n);
    /* offline after it: nothing of the rollback's */
    setup(1); show(5); perf_fight_flag(1, 0, ~0u); show(10); perf_fight_flag(0, 0, 0); show(100);
    /* the last: rollback again, the counters of the skipped refreshes go on; closed in it */
    setup(0); show(5); perf_fight_flag(1, 1, 7); show(10);
    n.slipped = 45; n.desyncs = 0; n.end = 0; n.mem_mb = 0; perf_fight_net(&n);
    if (argc > 1) perf_session_clean_exit();
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class PerfFights(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory(prefix='perffights ')
        tmp = cls.dir.name
        src, cls.exe = os.path.join(tmp, 't.c'), os.path.join(tmp, 't.exe')
        Path(src).write_text(SOURCE)
        r = subprocess.run([cc.CLANG, '/nologo', '/O2', '/W3', '-D_CRT_SECURE_NO_WARNINGS', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src,
                            str(ROOT / 'runtime' / 'debug_perf_session.c'), '/Fe' + cls.exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS],
                           capture_output=True, text=True)
        assert r.returncode == 0, r.stdout + r.stderr
        assert 'warning' not in r.stdout + r.stderr, r.stdout + r.stderr

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_it(self, *args, **env):
        cwd = tempfile.mkdtemp(dir=self.dir.name)
        e = {k: v for k, v in os.environ.items() if not k.startswith(('SSBU_PERF', 'OPENSMASH_CLEAN'))}
        e.update(env)
        r = subprocess.run([self.exe, *args], cwd=cwd, env=e, capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        rep = Path(cwd) / 'reports'
        fights = rep / 'perf_fights.jsonl'
        return (json.loads((rep / 'perf_session.json').read_text()) if (rep / 'perf_session.json').exists() else None,
                [json.loads(x) for x in fights.read_text().splitlines()] if fights.exists() else None, r.stdout)

    def test_off(self):
        s, f, _ = self.run_it('quit')
        self.assertIsNone(f)
        self.assertEqual(sorted(s), sorted(['schema', 'clean_exit', 'session_s', 'frames', 'ft_p50', 'ft_p95', 'ft_p99', 'ft_max', 'late_pct', 'stutters', 'hist', 'shader_compiles',
                                            'shader_hitch_ms', 'rb_fights', 'rb_rollbacks', 'rb_frames_again', 'rb_depth_max', 'rb_tick_p50', 'rb_tick_p99', 'rb_over_pct', 'rb_desyncs',
                                            'commit_peak_mb', 'ram_avail_min_mb']), "a stable launcher's file has the fields of 0.6.3")
        self.assertEqual(self.run_it('quit', SSBU_PERF_FIGHTS='1', SSBU_PERF_SESSION='0')[:2], (None, None))

    def test_missing_pipelines(self):
        """Counted from the fight's set-up on; each named once, those in no list first, the longest wait first, 64 at most: the
        others are only counted."""
        _, f, _ = self.run_it('pipes', SSBU_PERF_FIGHTS='1')
        some = lambda x: [x.get(k) for k in ('pipelines_list', 'pipelines_made', 'pipelines_wait_ms', 'pipelines_max_ms')]
        self.assertEqual([some(x) for x in f], [['00005eed', 0, 0, 0], ['00005eed', 3, 905, 901], ['00005eed', 200, 20100, 200]])
        self.assertNotIn('pipelines_missing', f[0])
        one = {'v': '0000000000000011', 'o': '1f', 'd': '3.0.0'}
        self.assertEqual(f[1]['pipelines_missing'], [dict(one, s='00000003', p='0000000000000022', w=0, ms=901), dict(one, s='00000002', p='0' * 16, w=1, ms=3)])
        m = f[2]['pipelines_missing']
        self.assertEqual([(x['s'], x['w'], x['ms']) for x in m], [('%08x' % (0x100 + i), int(i % 4 != 0), 1 + i) for i in
                                                                  [*range(196, -1, -4), *[i for i in range(199, 0, -1) if i % 4][:14]]])

    def test_why_not_rollback(self):
        _, f, _ = self.run_it('left', SSBU_PERF_FIGHTS='1')
        self.assertEqual([[x['mode'], *(x.get(k) for k in ('rb_left', 'rb_players', 'rb_seen'))] for x in f],
                         [['online', 'off', None, None], ['online', 'players', 3, 2], ['offline', None, None, None], ['rollback', None, None, None]])

    def test_fights(self):
        s, f, _ = self.run_it('quit', SSBU_PERF_FIGHTS='1')
        self.assertEqual([(x['n'], x['mode'], x.get('end')) for x in f], [(1, 'rollback', 'normal'), (2, 'offline', None), (2, 'offline_again', None), (3, 'rollback', 'left'),
                                                                          (4, 'offline', None), (5, 'rollback', 'quit')])
        a, b, c, left, after, d = f
        self.assertEqual((left['delay'], left['slipped'], left['waits'], left['match'], left['online']), (4, 3, 5, '00112233aabbccdd', True))
        self.assertEqual((after['online'], after['rollback'], 'delay' in after), (False, False, False))
        self.assertEqual({k: a[k] for k in ('online', 'rollback', 'stage', 'stage_id', 'fighters', 'rb_rollbacks', 'rb_frames_again', 'rb_depth_max', 'rb_tick_p50', 'rb_tick_p99', 'rb_over',
                                            'rtt_p50', 'rtt_p95', 'delay', 'waits', 'slipped', 'desyncs', 'desync_frame', 'resyncs', 'match', 'shader_compiles')},
                         {'online': True, 'rollback': True, 'stage': '11aabbccdd', 'stage_id': 7, 'fighters': ['mario', 'fox'], 'rb_rollbacks': 100, 'rb_frames_again': 204, 'rb_depth_max': 6,
                          'rb_tick_p50': 3.12, 'rb_tick_p99': 20.12, 'rb_over': 1, 'rtt_p50': 60, 'rtt_p95': 90, 'delay': 3, 'waits': 5, 'slipped': 40, 'desyncs': 2, 'desync_frame': 7, 'resyncs': 1,
                          'match': '00112233aabbccdd', 'shader_compiles': 1})
        self.assertEqual([(x.get('rb_impossible'), x.get('rb_unguarded')) for x in f], [(2, 9), (None, None), (None, None), (0, 0), (None, None), (0, 0)],
                         'the wrong guesses no state could take back and the events with a guess open: every rollback fight, no other')
        own = ('rb_own_same', 'rb_own_diff', 'rb_own_diff_resync', 'rb_own_frame', 'rb_own_what', 'rb_upper', 'rb_upper_unmarked')
        self.assertEqual([x.get(k) for k in own for x in (a,)], [812, 2, 1, 9705, 2, 3, 0], "the split log's: this game's own runs that differ, the faults with upper halves")
        self.assertFalse(any(k in x for k in own for x in f[1:] if not x['rollback']))
        self.assertTrue(55 <= a['frames'] <= 62 and sum(a['hist'].values()) == a['frames'], a)
        self.assertTrue(0 < a['length_s'] < 10 and 0 < a['load_s'] < 5 and a['commit_mb'] >= 0 and a['ram_avail_mb'] > 0, a)
        self.assertTrue(b['stage'] == '11aabbccde' and not b['online'] and not b['rollback'] and 'rb_rollbacks' not in b and 'rtt_p50' not in b and 'match' not in b and b['shader_compiles'] == 0, b)
        self.assertEqual([[x.get(k) for k in ('card_mb', 'rb_mem_mb', 'pipelines')] for x in f], [[1536, 710, 15752], [900, None, None], [900, None, None], [900, 710, None], [900, None, None], [None, None, None]],
                         'what the card, the states and the pipelines hold; Direct3D is not asked as the game closes')
        self.assertEqual([x['blocks_open'] for x in f], [0, 7, 7, 7, 7, 7], 'in every row, offline too, and 0 said')
        self.assertNotIn('load_s', c)
        self.assertEqual((b['ft_max_at'], b['ft_max'] >= 80), (12, True), 'the longest frame, counted from the first after GO')
        self.assertNotIn('stage_id', b, 'not known: left out')
        self.assertEqual((d['slipped'], d['desyncs'], 'desync_frame' in d), (2, 0, False))
        self.assertEqual((s['fights'], s['clean_exit'], sorted(s['screens'])), (5, True, ['fight', 'load', 'menu']))
        self.assertEqual(sum(x['frames'] for x in s['screens'].values()), s['frames'] - 1)
        self.assertGreaterEqual(s['screens']['load']['frames'], 20)

    def test_cost(self):
        off, on = (float(self.run_it('cost', **e)[2]) for e in ({}, {'SSBU_PERF_FIGHTS': '1'}))
        print(f'\na frame, a rollback and a round trip counted: {off:.0f} ns without, {on:.0f} ns with the fights')
        self.assertLess(on, 5000)


HAVE_LAYER = os.name != 'nt' and shutil.which('clang') is not None and platform.machine() in (('arm64',) if sys.platform == 'darwin' else ('x86_64', 'AMD64'))
# (the Mac's vector headers, taken first, would hide the compiler's own on Linux)
MAC_TYPES = ['-I' if sys.platform == 'darwin' else '-idirafter', 'runtime/macos/include']

FRESH = r'''#include <windows.h>
#include "perf_fight.h"
void perf_frame_shown(void);
void perf_session_write(int clean);
void perf_session_clean_exit(void);
void h264_ahead_closed(void) {}   /* (gpu_h264.c) */
int swap_waiting(void) { return 0; }   /* (hle_swap.c) */
static void show(int n) { while (n-- > 0) { Sleep(1); perf_frame_shown(); } }
int main(int argc, char **argv) {
    show(5);
    if (argc > 1) { perf_session_write(0); return 0; }   /* (the write every 30 s, of a game that has no fight yet) */
    for (int i = 0; i < 2; i++) { perf_fight_setup(0, 1, 2); show(5); perf_fight_flag(1, 0, ~0u); show(10); perf_fight_flag(0, 0, 0); show(80); }
    perf_session_clean_exit();
    return 0;
}
'''


@unittest.skipUnless(HAVE_LAYER, 'needs clang on x86-64 Linux or an Apple silicon Mac')
class NoReportsFolder(unittest.TestCase):
    """A fresh install has no reports folder and nothing but the game makes it: without it a Mac's and a Linux PC's sessions and fights
    were lost without a word (0.6.4-rc.4), until a crash or rollback report had made it."""
    def test_written(self):
        with tempfile.TemporaryDirectory(prefix='perffresh ') as tmp:
            src, exe = os.path.join(tmp, 't.c'), os.path.join(tmp, 't')
            Path(src).write_text(FRESH)
            layer = ['runtime/linux/win32.c'] + (['runtime/macos/memory.c', 'runtime/macos/platform.c'] if sys.platform == 'darwin' else ['-lpthread'])
            r = subprocess.run(['clang', '-O1', '-w', *MAC_TYPES, '-I', 'runtime/linux/include', '-I', 'runtime', src,
                                'runtime/debug_perf_session.c', *layer, '-o', exe], cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            env = {k: v for k, v in os.environ.items() if not k.startswith(('SSBU_PERF', 'OPENSMASH_CLEAN'))}
            for args, fights in (((), 2), (('session',), None)):
                cwd = tempfile.mkdtemp(dir=tmp)
                r = subprocess.run([exe, *args], cwd=cwd, env=dict(env, SSBU_PERF_FIGHTS='1'), capture_output=True, text=True, timeout=60)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                rep = Path(cwd) / 'reports'
                self.assertTrue((rep / 'perf_session.json').is_file(), 'the session')
                self.assertEqual(json.loads((rep / 'perf_session.json').read_text())['clean_exit'], not args)
                self.assertEqual((rep / 'perf_fights.jsonl').is_file(), fights is not None, 'the fights')
                if fights:
                    self.assertEqual([json.loads(x)['n'] for x in (rep / 'perf_fights.jsonl').read_text().splitlines()], [1, 2])


BUSY = r'''#include <windows.h>
#include <stdio.h>
void perf_frame_shown(void);
void h264_ahead_closed(void) {}   /* (gpu_h264.c) */
int swap_waiting(void) { return 0; }   /* (hle_swap.c) */
static int written(void) { FILE *f = fopen("reports/perf_session.json", "r"); if (f) fclose(f); return f != NULL; }
int main(void) {   /* 2 s of frames, more until the file is there (a PC busy with other things); the longest time one of them was held */
    LARGE_INTEGER f, a, b, t0;
    double most = 0;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t0);
    do {
        QueryPerformanceCounter(&a);
        perf_frame_shown();
        QueryPerformanceCounter(&b);
        double ms = (double)(b.QuadPart - a.QuadPart) * 1000 / (double)f.QuadPart;
        if (ms > most) most = ms;
        Sleep(2);
    } while (b.QuadPart - t0.QuadPart < 2 * f.QuadPart || (!written() && b.QuadPart - t0.QuadPart < 30 * f.QuadPart));
    printf("%.1f\n", most);
    return 0;
}
'''


@unittest.skipUnless(HAVE or HAVE_LAYER, 'needs clang-cl on Windows, or clang on x86-64 Linux or an Apple silicon Mac')
class BusyDisk(unittest.TestCase):
    def test_frames_go_on(self):
        '''A disk that holds each write of the session's file for 400 ms: the thread that shows the frames does not wait for it, on any
        system (0.6.3 on macOS and Linux: it did, every 30 s). SSBU_PERF_SESSION_ASYNC=0 is the old way, to see that the test sees it.'''
        with tempfile.TemporaryDirectory(prefix='perfbusy ') as tmp:
            src, exe = os.path.join(tmp, 't.c'), os.path.join(tmp, 't.exe')
            Path(src).write_text(BUSY)
            if HAVE:
                cmd = [cc.CLANG, '/nologo', '/O2', '/W3', '-D_CRT_SECURE_NO_WARNINGS', '-DSESSION_EVERY_MS=300', *cc.LINK_FLAGS, '/I', 'runtime', src,
                       'runtime/debug_perf_session.c', '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS]
            else:
                layer = ['runtime/linux/win32.c'] + (['runtime/macos/memory.c', 'runtime/macos/platform.c'] if sys.platform == 'darwin' else ['-lpthread'])
                cmd = ['clang', '-O1', '-w', '-DSESSION_EVERY_MS=300', *MAC_TYPES, '-I', 'runtime/linux/include', '-I', 'runtime', src, 'runtime/debug_perf_session.c', *layer, '-o', exe]
            r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            env = {k: v for k, v in os.environ.items() if not k.startswith(('SSBU_PERF', 'OPENSMASH_CLEAN'))}
            held = {}
            for way in ('0', '1'):
                cwd = tempfile.mkdtemp(dir=tmp)
                r = subprocess.run([exe], cwd=cwd, env=dict(env, SSBU_TEST_SLOW_FILES='400', SSBU_PERF_SESSION_ASYNC=way), capture_output=True, text=True, timeout=60)
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertTrue((Path(cwd) / 'reports' / 'perf_session.json').is_file(), 'written all the same')
                held[way] = float(r.stdout)
            print(f"\na disk that holds each write for 400 ms: a frame held {held['0']:.0f} ms the old way, {held['1']:.1f} ms now")
            self.assertGreaterEqual(held['0'], 390)
            self.assertLess(held['1'], 200)


if __name__ == '__main__':
    unittest.main()
