"""A plugin's function hook on Windows (tools/skyline.py stale_hooks, copied_hooks): patched in when
the game starts (runtime/hle_detour.c), so no rebuild, unless clang copied the function into a
caller in its file, which the patch does not reach. On a made-up module compiled with clang-cl."""
from pathlib import Path
import json
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import copied  # noqa: E402
import skyline  # noqa: E402

if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False

# f_7100000010 is small and called by f_7100000020 in the same file: clang copies it there.
SOURCE = '''typedef struct Cpu { unsigned long long x[4]; } Cpu;
typedef void GuestFn(Cpu *c);
void f_7100000010(Cpu *c) {
    c->x[0] += 1;
}
void f_7100000020(Cpu *c) {
    f_7100000010(c);
    c->x[1] = c->x[0] * 3;
}
void f_7100000030(Cpu *c) {
    c->x[2] ^= c->x[3];
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class CopiedHooks(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = self.tmp.name
        self.main = os.path.join(self.tree, 'build', 'main')
        os.makedirs(self.main)
        os.makedirs(os.path.join(self.tree, 'dump', 'skyline'))
        Path(self.main, 'g0000.c').write_text(SOURCE)
        self.table('')

    def tearDown(self):
        self.tmp.cleanup()

    def table(self, text):
        Path(self.main, 'g_module.c').write_text('#include "module.h"\n' + text)
        os.utime(Path(self.main, 'g_module.c'), ns=(os.stat(Path(self.main, 'g0000.c')).st_mtime_ns + 10**9,) * 2)

    def hooks(self, *offsets):
        Path(self.tree, 'dump', 'skyline', 'hooks.txt').write_text(''.join(f'main {o:x}\n' for o in offsets))

    def test_copied_function_needs_rebuild(self):
        self.hooks(0x10)
        self.assertEqual(skyline.stale_hooks(self.tree), ['main'])
        self.assertEqual(skyline.copied_hooks(self.tree), ['main'])
        saved = json.loads(Path(self.tree, 'build', 'work', 'inlined.json').read_text())
        self.assertIn('7100000010', saved['main/g0000.c']['copied'])

    def test_function_not_copied_needs_none(self):
        self.hooks(0x30)
        self.assertEqual(skyline.stale_hooks(self.tree), [])

    def test_forwarded_function_needs_none(self):
        # (a runtime wrap: the build forwards it, so no rebuild gives it a dispatcher; it asked after every update)
        Path(self.main, 'g0000.c').write_text(SOURCE + 'GuestFn hle_wrap_7100000040;\n'
                                              'void f_7100000040(Cpu *c) { hle_wrap_7100000040(c); }\n'
                                              'void f_7100000050(Cpu *c) { f_7100000040(c); c->x[1] = 2; }\n')
        self.table('')
        self.hooks(0x40)
        self.assertEqual(skyline.stale_hooks(self.tree), [])

    def test_answer_of_an_earlier_check_not_kept(self):
        self.hooks(0x30)
        cache = Path(self.tree, 'build', 'work', 'stale_hooks.json')
        cache.parent.mkdir(parents=True, exist_ok=True)
        sig = skyline._hooks_sig(self.tree).replace(f'v{skyline.HOOKS_CHECK_VERSION}|', 'v1|')
        cache.write_text(json.dumps({'sig': sig, 'mods': ['main'], 'copied': ['main']}))
        self.assertEqual(skyline.stale_hooks(self.tree), [])

    def test_page_asks_without_compiling(self):
        # (os_mods.status: the mods page never waits on the compiler; the build's check still finds it)
        self.hooks(0x10)
        with skyline.cached_inlining_only():
            self.assertEqual(skyline.stale_hooks(self.tree), [])
            self.assertEqual(skyline.stale_hooks(self.tree), [])   # (kept for the page: no second scan needed)
        self.assertFalse(Path(self.tree, 'build', 'work', 'inlined.json').exists())
        self.assertEqual(skyline.stale_hooks(self.tree), ['main'])
        with skyline.cached_inlining_only():   # (now the compiler's answer is kept: the page has it too)
            self.assertEqual(skyline.copied_hooks(self.tree), ['main'])

    def test_dispatcher_already_there_needs_none(self):
        self.hooks(0x10)
        self.table('GuestFn f_7100000010_orig;\n')
        self.assertEqual(skyline.stale_hooks(self.tree), [])


CALLS = b"""void f_7100000010(Cpu *c) {
    c->x[0] += 1;
}
void f_7100000020(Cpu *c) {
    X(30) = 0x7100000024ull; f_7100000010(c);
    TAIL(f_7100000010)
}
GuestFn hle_wrap_7100000040;
void f_7100000040(Cpu *c) { hle_wrap_7100000040(c); }
void f_7100000050_orig(Cpu *c) {
    f_7100000040(c); f_7100000090(c);
}
"""


class CallsRecord(unittest.TestCase):
    """tools/copied.py: what is kept of a module's C when "Save disk space" removes it."""
    def test_calls_of_a_file(self):
        # (called twice, once as a tail call; a function the build forwards or another file defines is not listed)
        self.assertEqual(copied.calls_in(CALLS), {'7100000010': {'7100000020': 2}})
        self.assertEqual(copied.calls_in(CALLS.replace(b'\n', b'\r\n')), copied.calls_in(CALLS))

    def test_who_was_copied(self):
        calls = {'a': {'b': 2}, 'b': {'c': 1}, 'd': {'c': 1}, 'e': {'e': 1}}
        left = {'b': {'a': 2}, 'c': {'d': 1}, 'e': {'e': 1}}
        # (b sits in c, and what b calls with it; d and the function that calls itself are called as the C has it)
        self.assertEqual(copied.among(calls, left, set('abde')), {'a', 'b'})
        self.assertEqual(copied.among({'a': {'b': 2}}, {'b': {'a': 1}}, {'a'}), {'a'})

    def test_no_record_or_half_a_one(self):
        with tempfile.TemporaryDirectory() as folder:
            Path(folder, 'manifest.tsv').write_text('g0000.c\t1\t1\ng0001.c\t1\t1\n')
            self.assertIsNone(copied.functions(folder, {'7100000010'}))
            Path(folder, copied.RECORD).write_bytes(b'not a record')
            self.assertIsNone(copied.functions(folder, {'7100000010'}))
            Path(folder, 'g0000.c').write_bytes(CALLS)
            copied.write(folder, ['g0000.c'])
            self.assertIsNone(copied.functions(folder, {'7100000010'}))
            Path(folder, 'g0001.c').write_bytes(b'')
            copied.write(folder, ['g0000.c', 'g0001.c'])
            self.assertIsNone(copied.functions(folder, {'7100000010'}))   # (its object is missing)
            self.assertEqual(copied.functions(folder, {'7100000090'}), set())
            os.remove(os.path.join(folder, 'g0000.c'))
            record = Path(folder, copied.RECORD)
            whole = record.read_bytes()
            for damaged in (b'', whole[:20], whole[:10] + b'\x00' + bytes(len(whole) - 11), whole[:10] + b'\xff' * (len(whole) - 10), whole[:-8] + bytes(8), b'\x00' * len(whole)):
                record.write_bytes(damaged)   # (0.6.5: zlib's own error, on a list the disk damaged, stopped the build at each try)
                self.assertIsNone(copied.load(folder), damaged)
                self.assertIsNone(copied.functions(folder, {'7100000010'}))
            record.write_bytes(whole)
            copied.write(folder, ['g0000.c', 'g0001.c'])   # (what was known of a file whose C is gone stays)
            self.assertIn('7100000010', copied.load(folder)['g0000.c'])


class CopiedHooksWithoutC(CopiedHooks):
    """The same questions once tools/trim.py removed the C."""
    def gone(self, record=True):
        src = os.path.join(self.main, 'g0000.c')
        r = subprocess.run(cc.compile_command(src, os.path.join(self.main, 'g0000.obj'), '/O2', cc.GAME_CFLAGS), capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        Path(self.main, 'manifest.tsv').write_text('g0000.c\t9\t3\n')
        if record:
            copied.write(self.main, ['g0000.c'])
        os.remove(src)
        Path(self.main, 'c_trimmed.txt').write_text('')

    def hooks(self, *offsets):
        super().hooks(*offsets)
        if os.path.exists(os.path.join(self.main, 'g0000.c')):
            self.gone()

    def table(self, text):
        if os.path.exists(os.path.join(self.main, 'g0000.c')):
            super().table(text)
        else:
            Path(self.main, 'g_module.c').write_text('#include "module.h"\n' + text)

    def test_copied_function_needs_rebuild(self):
        self.hooks(0x10)
        self.assertEqual(skyline.stale_hooks(self.tree), ['main'])
        self.assertEqual(skyline.copied_hooks(self.tree), ['main'])
        self.assertEqual(skyline.unknown_hooks(self.tree), [])

    def test_page_asks_without_compiling(self):
        self.hooks(0x10)
        with skyline.cached_inlining_only():   # (nothing to compile: the page has the answer at once)
            self.assertEqual(skyline.copied_hooks(self.tree), ['main'])

    def test_not_known_is_said(self):
        self.gone(record=False)
        self.hooks(0x30)
        self.assertEqual(skyline.stale_hooks(self.tree), ['main'])
        self.assertEqual(skyline.unknown_hooks(self.tree), ['main'])
        self.assertTrue(skyline.copies_unknown(self.tree, self.main))

    def test_standard_hooks_are_known(self):
        # (in the list before the game is first written: without a dispatcher, no rebuild gives them one)
        self.gone(record=False)
        with open(os.path.join(skyline.SEED, 'hooks.txt'), encoding='utf-8') as f:
            seed = [int(p[1], 16) for p in map(str.split, f) if len(p) == 2 and p[0] == 'main']
        self.assertGreater(len(seed), 20)
        self.hooks(*seed)
        self.assertEqual(skyline.stale_hooks(self.tree), [])
        self.assertFalse(skyline.copies_unknown(self.tree, self.main))

    def test_known_after_the_update(self):
        self.gone(record=False)
        self.hooks(0x30)
        self.assertEqual(skyline.unknown_hooks(self.tree), ['main'])
        Path(self.main, 'g0000.c').write_text(SOURCE)
        copied.write(self.main, ['g0000.c'])
        os.remove(os.path.join(self.main, 'g0000.c'))
        self.assertEqual(skyline.stale_hooks(self.tree), [])
        self.assertFalse(skyline.copies_unknown(self.tree, self.main))


class LongIdentity(unittest.TestCase):
    def test_long_names_cut_before_choosing(self):
        class M:
            build_id = 'b2'
            def module_name(self):
                return 'smashline_test'
        with tempfile.TemporaryDirectory() as tree:
            p = skyline.Paths(tree)
            os.makedirs(p.nro, exist_ok=True)
            Path(p.nro, 'bases.txt').write_text('a_very_long_ch 7200000000 1000 b1\n')
            name = skyline.identity(M(), 'a_very_long_character', p)
            self.assertLessEqual(len(name), len('smashline_test'))
            self.assertEqual(name, 'a_very_long_c_')
            self.assertEqual(skyline.identity(M(), 'gogeta', p), 'gogeta')


if __name__ == '__main__':
    unittest.main()
