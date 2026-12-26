"""What the game's replay playback does with a recorded frame (runtime/replay_script.h), run on made-up recordings.

    python -m unittest tests.test_replay_script
"""
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLANG = shutil.which('clang')
LIBM = [] if sys.platform in ('darwin', 'win32') else ['-lm']   # (there it is part of the system's own library)

PROGRAM = r'''
#include "replay_script.h"
int main(int n, char **a) {
    ReplayScript s;
    const char *why = replay_read(&s, a[1]);
    if (why) { printf("%s\n", why); return 0; }
    if (n > 2 && !strcmp(a[2], "which")) {      /* category, kind, owner, born, frame, one that is taken */
        uint8_t taken[8] = {0};
        if (atoi(a[8]) >= 0) taken[atoi(a[8])] = 1;
        int i = replay_which(&s, taken, atoi(a[3]), atoi(a[4]), atoi(a[5]), atoi(a[6]), atoi(a[7]), n > 9 ? (float)atof(a[9]) : 0, 0);
        const ReplaySpot *at = replay_spot(&s, i, atoi(a[7]));
        printf("%d %g\n", i, at ? at->x : -1);
        return 0;
    }
    if (n > 2 && !strcmp(a[2], "stops")) {      /* recorded now and next, the game's status, the one asked for */
        ReplayStep now = {0}, next = {0};
        now.there = next.there = 1; now.status = (int16_t)atoi(a[3]); next.status = (int16_t)atoi(a[4]);
        printf("%d\n", replay_stops(&now, &next, atoi(a[5]), atoi(a[6])));
        return 0;
    }
    if (n > 2 && !strcmp(a[2], "on")) {         /* frame, the game's status, air or ground, motion and its frame */
        printf("%d\n", replay_goes_on(&s, 0, atoi(a[3]), atoi(a[4]), atoi(a[5]), strtoull(a[6], NULL, 10), (float)atof(a[7])));
        return 0;
    }
    if (n > 2 && !strcmp(a[2], "told")) {
        char text[64], *line[3];
        snprintf(text, sizeof text, "%s", a[3]);
        if (replay_told(text, line)) printf("%s|%s|%s\n", line[0], line[1], line[2]); else printf("no\n");
        return 0;
    }
    if (n > 2 && !strcmp(a[2], "over")) { printf("%d\n", replay_over(atoi(a[3]), atoi(a[4]), atoi(a[5]))); return 0; }
    if (n == 6) { printf("%d%d%d\n", replay_held(atoi(a[2]), atoi(a[3])), replay_after_hold(atoi(a[2]), atoi(a[3])), replay_damage(atoi(a[4]), atoi(a[5]), 1)); return 0; }
    if (n == 3) { ReplayStep now = {0}; now.status = (int16_t)atoi(a[2]); printf("%d%d%d\n", replay_other_motion(&now, now.status, 99, 0) || now.status > 55, replay_other_motion(&now, 0, 99, 1), replay_other_motion(&now, 0, 99, 9)); return 0; }
    if (n == 5 || n == 8) {
        ReplayStep at[3] = {{0}};
        for (int i = 0; i < 3; i++) { at[i].there = 1; at[i].status = n > 6 ? 73 : 11; at[i].y = (float)atof(a[2 + i]); }
        printf("%d\n", replay_sudden(&at[0], &at[1], &at[2]) + 2 * replay_sudden(NULL, &at[1], &at[2]));
        return 0;
    }
    if (n == 4) { printf("%d\n", replay_far((float)atof(a[2]), (float)atof(a[3]), &s.step[0])); return 0; }
    printf("%u %u\n", s.players, s.frames);
    for (int i = 2; i + 4 < n; i += 5) {        /* player, frame, status, since, plain */
        int p = atoi(a[i]);
        long long f = atoll(a[i + 1]);
        const ReplayStep *now = replay_step(&s, p, f), *next = replay_step(&s, p, f + 1);
        if (!now || !next) { printf("none\n"); continue; }
        printf("%d %g\n", replay_want(now, next, atoi(a[i + 2]), atoll(a[i + 3]), atoi(a[i + 4])), replay_rate(now->motion_frame, now->motion_frame, next->motion_frame));
    }
    return 0;
}
'''
KEEP, ASK, LEAVE = '0', '1', '2'


def step(status, motion_frame=0.0, there=1, motion=0x123456789a, situation=0):
    return struct.pack('<QfffffhbBBB6x', motion, 1, 2, motion_frame, 30, 50, status, 1, situation, 3, there)


@unittest.skipUnless(CLANG, 'needs clang')
class ReplayScriptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp()
        cls.addClassCleanup(shutil.rmtree, cls.dir, ignore_errors=True)
        source, cls.exe = os.path.join(cls.dir, 'try.c'), os.path.join(cls.dir, 'try.exe')
        Path(source).write_text(PROGRAM)
        r = subprocess.run([CLANG, '-O1', '-Wall', '-Werror', '-D_CRT_SECURE_NO_WARNINGS', '-I', str(ROOT / 'runtime'), source, *LIBM, '-o', cls.exe], capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    def play(self, steps, *asked, head=None):
        """steps: one player's frames; asked: (frame, status, since, plain) -> what it says about each"""
        file = os.path.join(self.dir, 'match.osrp')
        Path(file).write_bytes((head or struct.pack('<4sIII', b'OSRP', 1, 1, len(steps))) + b''.join(steps))
        r = subprocess.run([self.exe, file] + [str(v) for a in asked for v in (0,) + a], capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.splitlines()

    def wants(self, steps, *asked):
        return [line.split()[0] for line in self.play(steps, *asked)[1:]]

    def test_read(self):
        self.assertEqual(self.play([step(0)] * 3), ['1 3'])
        self.assertEqual(self.play([], head=b'nothing of it, but long'), ['is no recorded match'])
        self.assertEqual(self.play([step(0)], head=struct.pack('<4sIII', b'OSRP', 3, 1, 1)), ['is of another version'])
        self.assertEqual(self.play([step(0)], head=struct.pack('<4sIII', b'OSRP', 2, 1, 1)), ['is cut short'], 'without its items')
        wrong = struct.pack('<II', 1, 1) + struct.pack('<HBBIII', 7, 4, 0, 1, 2, 0) + bytes(12)
        self.assertEqual(self.play([step(0), wrong], head=struct.pack('<4sIII', b'OSRP', 2, 1, 1)), ['is damaged'], 'an item of more places than there are')
        self.assertEqual(self.play([step(0)], head=struct.pack('<4sIII', b'OSRP', 1, 9, 1)), ['is damaged'])
        self.assertEqual(self.play([step(0)], head=struct.pack('<4sIII', b'OSRP', 1, 1, 2)), ['is cut short'])
        self.assertEqual(self.play([step(0)], (0, 0, 9, 0), (1, 0, 9, 0))[1:], ['none', 'none'])

    def test_a_move_is_asked_for_the_frame_before(self):
        self.assertEqual(self.wants([step(0), step(0), step(39), step(39)], (1, 0, 99, 0), (2, 0, 99, 0), (3, 39, 1, 0)), [KEEP, ASK, KEEP])
        self.assertEqual(self.wants([step(0), step(14)], (1, 14, 99, 0)), [KEEP], 'the game got there by itself')

    def test_what_needs_the_other_fighter_is_not(self):
        for status in (71, 73, 65, 70, 118, 182, 64, 230):
            self.assertEqual(self.wants([step(0), step(status), step(status)], (1, 0, 99, 0), (2, 0, 99, 0)), [KEEP, KEEP], status)
        self.assertEqual(self.wants([step(73), step(181)], (1, 73, 99, 0)), [ASK], 'a knockout is')

    def test_a_status_lost_is_asked_for_again_but_not_all_the_time(self):
        self.assertEqual(self.wants([step(4)] * 2, (1, 0, 99, 0), (1, 0, 3, 0), (1, 0, 0, 0)), [ASK, KEEP, LEAVE])
        self.assertEqual(self.wants([step(181)] * 2, (1, 470, 99, 0)), [KEEP], 'nobody is knocked out twice')
        self.assertEqual(self.wants([step(73), step(181)], (1, 470, 99, 0), (1, 181, 99, 0)), [KEEP, KEEP], 'nor when the game was a little early')

    def test_who_is_too_far_away_to_have_walked(self):
        file = os.path.join(self.dir, 'far.osrp')
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, 1) + step(0))      # (at 1, 2)
        far = [subprocess.run([self.exe, file, x, y], capture_output=True, text=True, timeout=30).stdout.strip() for x, y in (('1', '2'), ('9', '-4'), ('1', '26'), ('-40', '2'))]
        self.assertEqual(far, ['0', '0', '1', '1'])

    def test_nobody_is_thrown_alone(self):
        file = os.path.join(self.dir, 'thrown.osrp')
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, 1) + step(0))
        says = {s: subprocess.run([self.exe, file, str(s)], capture_output=True, text=True, timeout=30).stdout.strip() for s in (39, 61, 64, 67, 70, 73, 143, 230)}
        self.assertEqual(says, {39: '111', 61: '101', 64: '101', 67: '101', 70: '100', 73: '111', 143: '111', 230: '100'}, 'in the same status, just in another one, for long in another one')

    def test_holds_and_damage(self):
        file = os.path.join(self.dir, 'holds.osrp')
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, 1) + step(0))
        def says(*of):
            return subprocess.run([self.exe, file] + [str(v) for v in of], capture_output=True, text=True, timeout=30).stdout.strip()
        self.assertEqual([says(now, game, 0, 9)[:2] for now, game in ((67, 65), (67, 71), (118, 117), (118, 14), (61, 56), (64, 55), (121, 119), (121, 0))],
                         ['10', '00', '10', '00', '01', '00', '01', '00'], 'held in the game too; what comes after a hold')
        self.assertEqual([says(0, 0, off, game)[2] for off, game in ((0, 1), (1, 99), (3, 99), (4, 99), (1, 1))], ['0', '0', '0', '1', '1'], 'not at once, but once both have the hit')

    def test_a_launch_and_a_throw(self):
        file = os.path.join(self.dir, 'launch.osrp')
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, 1) + step(0))
        def says(*of):
            return subprocess.run([self.exe, file] + [str(v) for v in of], capture_output=True, text=True, timeout=30).stdout.strip()
        self.assertEqual([says(0, 0, 3), says(3, 6, 8.9), says(0, 4, 4)], ['1', '0', '1'], 'a jump and its end, not one that goes on')
        self.assertEqual(says(0, 0, 3, 'hit', 'hit', 'hit'), '0', 'not a launch')
        self.assertEqual([says(s)[0] for s in (64, 70)], ['1', '1'], 'which throw it is, is set at once')

    def test_when_there_is_nothing_more_to_watch(self):
        file = os.path.join(self.dir, 'over.osrp')
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, 1) + step(0))
        says = [subprocess.run([self.exe, file, 'over'] + [str(v) for v in of], capture_output=True, text=True, timeout=30).stdout.strip() for of in ((900, 900, 0), (946, 900, 0), (500, 900, 180), (500, 900, 181))]
        self.assertEqual(says, ['0', '1', '0', '1'], 'a moment after the recording, or after a match that was over before it')

    def says(self, name, *of, things=()):
        file = os.path.join(self.dir, name + '.osrp')
        tail, at = b'', 0
        for kind, category, owner, first, places in things:
            tail, at = tail + struct.pack('<HBBIII', kind, category, owner, first, len(places), at), at + len(places)
        spots = b''.join(struct.pack('<ffb3x', x, 0, 1) for t in things for x in t[4])
        Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 2, 1, 1) + step(0) + struct.pack('<II', len(things), at) + tail + spots)
        return subprocess.run([self.exe, file, name] + [str(v) for v in of], capture_output=True, text=True, timeout=30).stdout.strip()

    def test_which_item_it_is(self):
        things = [(7, 4, 0, 100, [1, 2, 3]), (7, 4, 0, 110, [10, 11, 12]), (7, 4, 1, 108, [20] * 30), (8, 1, 0, 108, [30] * 30)]
        def which(*of, taken=-1, x=0):
            return self.says('which', *of, taken, x, things=things)
        self.assertEqual(which(4, 7, 0, 101, 101), '0 2')
        self.assertEqual(which(4, 7, 0, 108, 108), '1 -1', 'the next one, which comes two frames later there; the first is gone')
        self.assertEqual(which(4, 7, 0, 101, 101, taken=0), '1 -1', 'not one that another is already')
        self.assertEqual([which(4, 7, 1, 108, 110), which(1, 8, 0, 108, 110)], ['2 20', '3 30'], 'its player, its kind')
        self.assertEqual([which(4, 9, 0, 108, 108), which(4, 7, 1, 20, 20)], ['-1 -1', '-1 -1'], 'none of that kind; none about that time')
        things = [(7, 4, 255, 100, [0] * 90), (7, 4, 255, 104, [40] * 90)]
        self.assertEqual([which(4, 7, 0, 102, 102, x=38), which(4, 7, 1, 102, 102, x=2), which(4, 7, 255, 102, 102, x=2)], ['1 -1', '0 0', '0 0'], 'nobody is named for an item: the nearest')

    def test_what_is_held_is_not_let_go_of_early(self):
        self.assertEqual(self.says('stops', 476, 476, 476, 495), '1', 'a grenade that is held is not thrown')
        self.assertEqual(self.says('stops', 476, 27, 476, 495), '1', 'nor in the frame in which a shield follows')
        self.assertEqual([self.says('stops', 476, 495, 476, 495), self.says('stops', 28, 28, 28, 29)], ['0', '1'], 'when it was thrown it is; a shield stays')
        self.assertEqual([self.says('stops', 28, 28, 28, 71), self.says('stops', 28, 71, 28, 29)], ['0', '0'], 'being hit is not stopped, nor what leads to it')
        self.assertEqual(self.says('stops', 476, 476, 0, 476), '0', 'somebody who is elsewhere may come back')
        self.assertEqual([self.says('stops', 28, 28, 27, 29), self.says('stops', 476, 476, 494, 495), self.says('stops', 28, 28, 27, 28)], ['1', '1', '0'], 'also when the game is behind')
        self.assertEqual(self.says('stops', 73, 73, 0, 4), '0', 'nor where they can not be brought back')

    def test_a_move_that_lands_goes_on(self):
        file = os.path.join(self.dir, 'on.osrp')
        air, ground, other = 1, 2, 3
        def says(status, frame, *of, lands=True):
            steps = [step(status, i, motion=air, situation=2) for i in range(5)] + [step(status, 5 + i, motion=ground, situation=0 if lands else 2) for i in range(5)]
            Path(file).write_bytes(struct.pack('<4sIII', b'OSRP', 1, 1, len(steps)) + b''.join(steps))
            return subprocess.run([self.exe, file, 'on'] + [str(v) for v in (frame,) + of], capture_output=True, text=True, timeout=30).stdout.strip()
        self.assertEqual([says(476, 7, 476, 0, air, 5), says(476, 4, 476, 2, ground, 4)], ['1', '1'], 'a grenade is not pulled a second time, whichever of the two lands first')
        self.assertEqual([says(476, 7, 476, 0, other, 5, lands=False), says(476, 7, 476, 2, other, 5, lands=False)], ['1', '0'], 'only the game lands')
        self.assertEqual([says(143, 7, 143, 2, air, 5), says(476, 7, 476, 2, air, 5, lands=False)], ['0', '0'], 'an item is let go of; the next part of a move')
        self.assertEqual([says(476, 7, 476, 0, other, 5), says(476, 7, 476, 2, air, 1), says(476, 7, 0, 2, air, 5)], ['0'] * 3, 'another motion, another place in it, another move')

    def test_what_a_waiting_game_is_told(self):
        self.assertEqual(self.says('told', 'a b.osrp\np1=mario\r\n945\n'), 'a b.osrp|p1=mario|945')
        self.assertEqual([self.says('told', 'a\nb\n9'), self.says('told', 'a\n\n9\n'), self.says('told', '')], ['no'] * 3)

    def test_plain_or_away(self):
        self.assertEqual(self.wants([step(0), step(39)], (1, 0, 99, 1)), [KEEP])
        self.assertEqual(self.wants([step(0, there=0), step(39)], (1, 0, 99, 0)), [KEEP])

    def test_a_motion_runs_as_fast_as_it_did(self):
        frames = [step(39, f) for f in (0, 1, 1, 3, 0)]
        self.assertEqual([line.split()[1] for line in self.play(frames, *((f, 39, 99, 0) for f in (1, 2, 3, 4)))[1:]], ['1', '0', '2', '1'])


if __name__ == '__main__':
    unittest.main()
