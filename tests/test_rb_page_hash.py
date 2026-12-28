"""runtime/hle_rb_state.c, page_hash (SSBU_RB_PHASH): the hash by which a save and a load take a page for unchanged. The function
itself, taken from the source, on made-up pages (no game files): what a game writes is small and alike, so the same change in two
or more places of a page must never leave the hash as it was.

- every pair of 4-byte places of a page: a counter, a number (float) and a flag going up by one in both;
- the page's last 128 bytes again and again, where the first version (one mixing round before two lanes were put together) missed
  one such change in some 130;
- the same change in 2 to 8 places 16 bytes apart;
- the first version, made from the source again, is caught.

And the other hash (SSBU_RB_SM_HASH, for processors without AES), which was never asked for this: off unless it is asked for with 1,
so that a save compares those pages byte for byte."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_rb_shadow_drop import HAVE, STATE, body  # noqa: E402

if HAVE:
    import cc  # noqa: E402

HEAD = '__attribute__((target("aes,sse4.1")))\n#endif\nstatic u64 page_hash(const u8 *p) {'
MIX = '    for (int i = 0; i < 3; i++) { a = _mm_aesenc_si128(a, k); b = _mm_aesenc_si128(b, k); c = _mm_aesenc_si128(c, k); d = _mm_aesenc_si128(d, k); }\n'

BEFORE = r'''#include <stdio.h>
#include <string.h>
#include <emmintrin.h>
#include <smmintrin.h>
#include <wmmintrin.h>
typedef unsigned char u8; typedef unsigned int u32; typedef unsigned long long u64;
'''
MAIN = r'''
static u64 seed = 88172645463325252ull;
static u64 rnd(void) { seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static _Alignas(16) u8 page[0x1000];
static void fill(void) { for (int i = 0; i < 0x1000; i += 8) { u64 r = rnd(); memcpy(page + i, &r, 8); } }
static void values(int kind, u32 *from, u32 *to) {
    if (kind == 0) { *from = (u32)(rnd() % 600); *to = *from + 1; }                                               /* a counter */
    else if (kind == 1) { float f = (float)(rnd() % 60), g = f + 1; memcpy(from, &f, 4); memcpy(to, &g, 4); }     /* a number */
    else { *from = 0; *to = 1; }                                                                                  /* a flag */
}
static long missed, asked;
static void ask(int at, int step, int n, int kind) {   /* n places, step bytes apart, all from one value to the next */
    u32 from, to, was[8];
    values(kind, &from, &to);
    for (int i = 0; i < n; i++) { memcpy(&was[i], page + at + i * step, 4); memcpy(page + at + i * step, &from, 4); }
    u64 before = page_hash(page);
    for (int i = 0; i < n; i++) memcpy(page + at + i * step, &to, 4);
    if (page_hash(page) == before && missed++ < 5) printf("missed: %d places from +%03x, %d bytes apart, kind %d\n", n, at, step, kind);
    asked++;
    for (int i = 0; i < n; i++) memcpy(page + at + i * step, &was[i], 4);
}
int main(void) {
    for (int kind = 0; kind < 3; kind++) {
        fill();
        for (int a = 0; a < 0x1000; a += 4) for (int b = a + 4; b < 0x1000; b += 4) ask(a, b - a, 2, kind);
    }
    for (int t = 0; t < 2000; t++) {
        fill();
        for (int a = 0xf80; a < 0x1000; a += 4) for (int b = a + 4; b < 0x1000; b += 4) ask(a, b - a, 2, t % 3);
        for (int n = 2; n <= 8; n++) for (int a = 0xf80; a + (n - 1) * 16 < 0x1000; a += 4) ask(a, 16, n, t % 3);
    }
    printf("%ld asked, %ld missed\n", asked, missed);
    return missed != 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with the compiler')
class PageHash(unittest.TestCase):
    def run_it(self, code):
        with tempfile.TemporaryDirectory(prefix='page hash ') as tmp:
            src, exe = os.path.join(tmp, 'hash.c'), os.path.join(tmp, 'hash.exe')
            Path(src).write_text(BEFORE + code.replace('#endif\nstatic u64', 'static u64') + MAIN, encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            return subprocess.run([exe], capture_output=True, text=True, timeout=120)

    def test_the_same_change_in_two_places_is_seen(self):
        r = self.run_it(body(STATE, HEAD))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn(' 0 missed', r.stdout)

    def test_the_first_version_is_caught(self):
        code = body(STATE, HEAD)
        self.assertEqual(code.count(MIX), 1)
        r = self.run_it(code.replace(MIX, ''))
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('missed: 2 places', r.stdout)

    def test_the_other_hash_is_off_unless_asked_for(self):
        i = STATE.index('if (sm_hash_want < 0) {')
        line = STATE[i:STATE.index('}', i) + 1]
        code = '#include <stdio.h>\n#include <stdlib.h>\nint main(void) { int sm_hash_want = -1; %s printf("%%d", sm_hash_want); return 0; }\n' % line
        with tempfile.TemporaryDirectory(prefix='other hash ') as tmp:
            src, exe = os.path.join(tmp, 'want.c'), os.path.join(tmp, 'want.exe')
            Path(src).write_text(code, encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            for value, want in ((None, '0'), ('0', '0'), ('x', '0'), ('1', '1')):
                env = {k: v for k, v in os.environ.items() if k != 'SSBU_RB_SM_HASH'}
                if value is not None:
                    env['SSBU_RB_SM_HASH'] = value
                self.assertEqual(subprocess.run([exe], capture_output=True, text=True, env=env, timeout=30).stdout, want, value)


class OtherHash(unittest.TestCase):
    def test_used_only_when_asked_for(self):   # (every system: the one place that gives a page to it asks both)
        self.assertEqual(STATE.count('.hpage = '), 2)
        # (the second is a marked page's place in mk_diff: such a job is done with before a hash would be looked at)
        self.assertIn('if (djobs[i].mk) jobs[njobs - 1].hpage = sm_ap(djobs[i].d2);', STATE)
        work = STATE[STATE.index('static void jobs_work(void) {'):]
        marked = work[work.index('if (q->mk) {'):work.index('if (q->same && q->hpage) {')]
        self.assertEqual(marked[:marked.index('#endif')].split()[-2:], ['continue;', '}'])
        self.assertIn('else if (ph_on <= 0 && sm_hash_want > 0) { jobs[njobs - 1].hpage = ', STATE)
        self.assertIn("getenv(\"SSBU_RB_SM_HASH\"); sm_hash_want = e && *e == '1'; }", STATE)


if __name__ == '__main__':
    unittest.main()
