"""tools/mac/landing_tables.py: the check after the link that each function that catches the game's exceptions has its own table."""
import contextlib
import io
import os
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / 'tests'), str(ROOT / 'tools' / 'mac')]
import landing_tables  # noqa: E402
from test_mac_build import load_build_mac, real_toolchain  # noqa: E402

CATCH = '''struct E { int v; };
__attribute__((noinline)) void thrower() { throw E{7}; }
extern "C" __attribute__((noinline)) int first() { try { thrower(); return 1; } catch (const E &e) { return e.v; } }
extern "C" __attribute__((noinline)) int second(int x) { volatile int a[40] = {x, 2}; for (int i = 1; i < 40; i++) a[i] += a[i - 1] * x;
    try { thrower(); return a[39]; } catch (const E &e) { return e.v + 1; } }
int main(int n, char **) { return first() == 7 && second(n) == 8 ? 0 : 5; }
'''


@unittest.skipUnless(sys.platform == 'darwin' and os.uname().machine == 'arm64', 'needs the Command Line Tools, on Apple silicon')
class LandingTables(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tc = real_toolchain()

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='landing tables test ')
        self.addCleanup(temp.cleanup)
        self.top = Path(temp.name)

    def sh(self, *args):
        code, out = self.tc.run([self.tc.CLANG, *self.tc.TARGET, '-O1', *map(str, args)])
        self.assertEqual(code, 0, out)

    def made(self, named=True):
        """(object, program) of the two functions that each catch; not named: without clang's symbol for each table."""
        src, asm, obj, exe = (self.top / f'{named}{e}' for e in ('.cpp', '.s', '_occ.obj', ''))
        src.write_text(CATCH)
        self.sh('-S', src, '-o', asm)
        if not named:   # (L: the assembler's own, not in the object)
            asm.write_text(asm.read_text().replace('GCC_except_table', 'LGCC_except_table'))
        self.sh('-c', asm, '-o', obj)
        self.sh(obj, '-lc++', '-o', exe)
        return str(obj), str(exe)

    def spoil(self, exe, change):
        """The linked program's list of tables changed: change(its place in the file, how many are in it), given the bytes."""
        with open(exe, 'r+b') as f:
            data = bytearray(f.read())
            at = landing_tables.section(data, b'__unwind_info')[0]
            index, count = struct.unpack_from('<2I', data, at + 20)
            first, last = (struct.unpack_from('<I', data, at + index + 12 * i + 8)[0] for i in (0, count - 1))
            change(data, at + first, (last - first) // 8, at + index + 12 * (count - 1) + 8)
            f.seek(0)
            f.write(data)

    def test_right_and_mixed_up(self):
        obj, exe = self.made()
        self.assertEqual(landing_tables.wanted(obj), 2)
        self.assertEqual(len(set(landing_tables.linked(exe))), 2)
        self.assertIsNone(landing_tables.mixed_up(exe, [obj]))
        self.assertEqual(subprocess.run([exe]).returncode, 0)

        def same(data, at, n, _end):   # (what Xcode 16.4's linker did)
            data[at + 12:at + 16] = data[at + 4:at + 8]
        self.spoil(exe, same)
        self.assertEqual(landing_tables.mixed_up(exe, [obj]), '2 functions have a table, and only 1 of the tables are separate')

    def test_lost(self):
        obj, exe = self.made()

        def shorter(data, _at, _n, end):
            struct.pack_into('<I', data, end, struct.unpack_from('<I', data, end)[0] - 8)
        self.spoil(exe, shorter)
        self.assertEqual(landing_tables.mixed_up(exe, [obj]), '1 of 2 functions have lost their table')

    def test_it_says_what_the_program_does(self):
        """Tables without symbols: whatever this linker makes of them, the check calls right what runs right."""
        obj, exe = self.made(named=False)
        runs = subprocess.run([exe], capture_output=True).returncode == 0
        self.assertEqual(landing_tables.mixed_up(exe, [obj]) is None, runs)

    def test_in_the_build(self):
        """build_mac.py: a right program goes on; a mixed-up one stops the build with a line that says so."""
        obj, exe = self.made()
        for flags, name in (([], 'EXE'), (['--game-dll'], 'LIBRARY')):
            ns = load_build_mac(['--port', str(self.top), *flags], self.tc)
            ns[name] = exe
            self.assertTrue(ns['tables_apart']([obj]))
        self.spoil(exe, lambda data, at, n, _end: data.__setitem__(slice(at + 12, at + 16), data[at + 4:at + 8]))
        with contextlib.redirect_stdout(io.StringIO()) as said:
            self.assertFalse(ns['tables_apart']([obj]))
        self.assertRegex(said.getvalue(), r"^link failed: Apple's linker \(ld-[\d.]+\) mixed up .*only 1 of the tables are separate\. Update Apple's Command Line Tools")
        Path(exe).write_bytes(b'not a program at all, by far')
        with contextlib.redirect_stdout(io.StringIO()) as said:
            self.assertFalse(ns['tables_apart']([obj]))
        self.assertIn('could not be read', said.getvalue())


if __name__ == '__main__':
    unittest.main()
