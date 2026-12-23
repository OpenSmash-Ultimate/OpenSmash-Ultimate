"""0.6.4: the one line that says which part of the Vulkan present step blocks, on a PC where every frame is late in it (an Arc B580 at
15 frames a second). It must stay silent on a healthy PC: loading, another window in front, a slow game with a quick present."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent

sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

HARNESS = r'''
#include <string.h>
typedef unsigned long long u64;
%s
static u64 now;
static PresentSlow s;
/* a frame `apart` ms after the one before, `step` ms of it in vkQueuePresentKHR */
static int frame(double apart, double step, int away) {
    u64 t[1 + PS_PARTS];
    now += (u64)(apart * 1e6);
    for (int i = 0; i <= PS_PARTS; i++) t[i] = i > PS_SHOW ? now : now - (u64)(step * 1e6);
    return present_slow_add(&s, t, 0, away);
}
/* how many of n such frames until it speaks, 0: never */
static int run(int n, double apart, double step, int away) {
    for (int i = 1; i <= n; i++) if (frame(apart, step, away)) return i;
    return 0;
}
#define NEW memset(&s, 0, sizeof s); now = 1000000000
int main(void) {
    NEW; int at = run(2000, 59, 43, 0); if (at < 165 || at > 175) return 1;             /* the B580: after 10 s */
    if (s.n != 170 || s.sum[PS_SHOW] / s.n != 43000000 || s.most[PS_SHOW] != 43000000 || s.sum[PS_ACQUIRE]) return 2;
    NEW; if (run(20000, 16.67, 0.5, 0)) return 3;                                      /* a healthy PC */
    NEW; if (run(20000, 16.67, 16, 0)) return 4;                                       /* ... whose present waits for the monitor */
    NEW; if (run(5000, 33.4, 32, 0) == 0) return 5;                                    /* 30 frames a second, all of it in the present */
    NEW; if (run(5000, 60, 1, 0)) return 6;                                            /* a slow game, a quick present: not this line's */
    NEW; if (run(5000, 59, 43, 1)) return 7;                                           /* not in front, or loading */
    NEW; for (int k = 0; k < 50; k++) { if (run(150, 59, 43, 0)) return 8; if (frame(59, 43, 1)) return 9; }   /* never 10 s in a row */
    NEW; for (int k = 0; k < 50; k++) { if (run(150, 59, 43, 0)) return 10; if (frame(900, 890, 0)) return 11; }   /* long stops between */
    NEW; if (run(20000, 4.2, 4, 0)) return 12;                                         /* 240 frames a second */
    NEW; for (int k = 0; k < 200; k++) { if (run(120, 16.67, 1, 0)) return 13; if (run(5, 100, 95, 0)) return 14; }   /* hitches */
    return 0;
}
'''


class SlowPresentTests(unittest.TestCase):
    def test_when_it_speaks(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('#define PS_WINDOW')
        code = source[start:source.index('static u64 ps_t[', start)]
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            src, exe = path / 'slow.c', path / 'slow.exe'
            src.write_text(HARNESS.replace('%s', code, 1))
            run = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            run = subprocess.run([str(exe)], cwd=directory, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, 'check %d is wrong' % run.returncode)

    def test_every_part_is_timed(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('static void vk_present_(u64 guest, u32 width, u32 height) {')
        body = source[start:source.index('\n}\n', start)]
        order = ['ps_t[1 + PS_BEFORE]', 'vkAcquireNextImageKHR(', 'ps_t[1 + PS_ACQUIRE]', 'ps_t[1 + PS_RECORD]', 'submit(f->acquired',
                 'ps_t[1 + PS_SUBMIT]', 'vkQueuePresentKHR(', 'ps_t[1 + PS_SHOW]']
        at = [body.index(token) for token in order]
        self.assertEqual(at, sorted(at))


if __name__ == '__main__':
    unittest.main()
