"""runtime/hle_rb_core.c, the arena's rollback note, asked twice a second in every menu and offline fight, and the results after a
rollback match, looked at each frame: they must not ask
Windows how far an area of the game's memory reaches (readable(): 33-42 ms on the write-watched heap, a late frame each
time in 0.6.6). Checked against the source; the measurement is in the commit."""
from pathlib import Path
import unittest

C = (Path(__file__).resolve().parent.parent / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')


def body(name):
    i = C.index(name)
    return C[i:C.index('\n}\n', i)]


class ArenaNote(unittest.TestCase):
    def test_nothing_slow_is_asked(self):
        for name in ('static int arena_names(char (*out)[33], int max) {', 'static void arena_name_rest(RbmHere *h, int n) {',
                     'void rb_off_note(void) {', 'static void online_arena_note(void) {', 'static void online_here(void) {',
                     'static void online_here_busy(void) {', 'static int cd_part_is(u64 o) {', 'static void results_skip(long long frames) {',
                     'static void net_results_frame(Cpu *c) {'):
            for slow in ('readable(', 'VirtualQuery('):
                self.assertNotIn(slow, body(name), name)
        line = next(x for x in C.splitlines() if x.startswith('static int note_fighters(void)'))
        self.assertNotIn('readable(', line)

    def test_nobody_here_asks_nothing(self):
        self.assertIn('if (kind >= 0 && note_fighters()) kind = -1;', body('static void online_arena_note(void) {'))

        b = body('static void arena_name_rest(RbmHere *h, int n) {')
        self.assertLess(b.index('left += !h[i].name[0];'), b.index('if (!left || !(k = arena_names(all, 8))) return;'))

    def test_the_safe_read(self):
        p = body('static int peek(u64 a, void *out, size_t n) {')
        self.assertIn('ReadProcessMemory(GetCurrentProcess(), P(void, a), out, n, &got) && got == n', p.split('#else')[0])
        self.assertNotIn('readable(', p.split('#else')[0])
        linux = p.split('#ifdef __linux__')[1].split('#endif')[0]
        self.assertIn('process_vm_readv(getpid(), &to, 1, &from, 1, 0)', linux)
        self.assertNotIn('readable(', linux)


if __name__ == '__main__':
    unittest.main()
