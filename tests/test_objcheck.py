"""tools/objcheck.py: the damaged objects a failed link leaves are found and removed (a PC that stopped during a
build: an object of zeros; an unstable one: a wrong byte). With made-up objects, and with clang-cl and lld-link
when a folder with them is given (SSBU_TEST_LLVM_BIN, e.g. an install's deps\\llvm\\bin)."""
from pathlib import Path
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import objcheck  # noqa: E402


def coff(code=b'\x90' * 8192, nsym=2):
    """A small x64 COFF object: one code section, `nsym` symbols, a string table."""
    head_size, sec_size = 20, 40
    code_ptr = 4096   # (page-aligned, as the zero-page check reads it)
    sym_ptr = code_ptr + len(code)
    syms = b''.join(struct.pack('<8sIhHBB', b'f%d' % i, 0, 1, 0x20, 2, 0) for i in range(nsym))
    strtab = struct.pack('<I', 4)
    header = struct.pack('<HHIIIHH', 0x8664, 1, 0, sym_ptr, nsym, 0, 0)
    section = struct.pack('<8sIIIIIIHHI', b'.text', 0, 0, len(code), code_ptr, 0, 0, 0, 0, 0x60000020)
    body = header + section
    return body + bytes(code_ptr - len(body)) + code + syms + strtab


class MissingTests(unittest.TestCase):
    MODULES = {'main': 0x7100000000, 'lua2cpp_bayonetta': 0x7200000000, 'lua2cpp_brave': 0x7201000000, 'lua2cpp_kamui': 0x721c000000}

    def test_whose_functions_the_linker_missed(self):
        said = ('lld-link: error: undefined symbol: f_72001cb4c0\n>>> referenced by build\\nro\\lua2cpp_bayonetta\\g_module.obj\n'
                'lld-link: error: undefined symbol: f_72001cb490_orig\nlld-link: error: undefined symbol: f_721c020870\n')
        self.assertEqual(objcheck.owners(said, self.MODULES), ['lua2cpp_bayonetta', 'lua2cpp_kamui'])
        for other in ('', 'lld-link: error: undefined symbol: rt_trap\n', 'lld-link: error: could not open f_72001cb4c0\n'):
            self.assertEqual(objcheck.owners(other, self.MODULES), [])

    def test_the_module_is_made_again_whole(self):
        with tempfile.TemporaryDirectory() as d:
            folders = {}
            for name in self.MODULES:
                folders[name] = os.path.join(d, name)
                os.makedirs(folders[name])
                for n in ('g0000.obj', 'g0002_occ.obj', 'g_module.obj', 'g0000.c', 'module.txt', 'manifest.tsv'):
                    Path(folders[name], n).write_text('x')
            log = []
            said = 'lld-link: error: undefined symbol: f_72001cb4c0\n'
            with mock.patch.dict(os.environ, {'SSBU_DAMAGED_OBJECTS': '0'}):
                self.assertEqual(objcheck.forget(said, self.MODULES, folders, log.append), [])
            self.assertEqual(objcheck.forget(said, self.MODULES, folders, log.append), ['lua2cpp_bayonetta'])
            self.assertEqual(sorted(os.listdir(folders['lua2cpp_bayonetta'])), ['g0000.c', 'manifest.tsv'])
            self.assertEqual(len(os.listdir(folders['lua2cpp_brave'])), 6)
            self.assertIn('lua2cpp_bayonetta', log[0])
            self.assertEqual(objcheck.forget('lld-link: error: undefined symbol: rt_x\n', self.MODULES, folders, log.append), [])


class ZeroedTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.dir, ignore_errors=True)

    def write(self, name, data):
        p = os.path.join(self.dir, name)
        with open(p, 'wb') as f:
            f.write(data)
        return p

    def test_sound_object(self):
        self.assertFalse(objcheck.zeroed(self.write('ok.obj', coff())))

    def test_all_zeros(self):
        self.assertTrue(objcheck.zeroed(self.write('z.obj', bytes(len(coff())))))

    def test_a_zero_page_of_code(self):
        d = bytearray(coff())
        d[4096:8192] = bytes(4096)
        self.assertTrue(objcheck.zeroed(self.write('p.obj', bytes(d))))

    def test_a_zero_symbol(self):
        d = bytearray(coff())
        sym = 4096 + 8192
        d[sym:sym + 18] = bytes(18)
        self.assertTrue(objcheck.zeroed(self.write('s.obj', bytes(d))))

    def test_not_judged(self):
        self.assertFalse(objcheck.zeroed(self.write('empty.obj', b'')))
        self.assertFalse(objcheck.zeroed(self.write('imp.obj', b'\0\0\xff\xff' + bytes(60))))
        self.assertFalse(objcheck.zeroed(os.path.join(self.dir, 'missing.obj')))

    def test_named_by_the_linker(self):
        a, b = os.path.join(self.dir, 'nro', 'g0010.obj'), os.path.join(self.dir, 'g0011.obj')
        out = (f"lld-link: error: unsupported relocation type 0x13 in {a.replace(chr(92), chr(92) * 2)}\n"
               f"lld-link: error: undefined symbol: f_7100000000\n>>> referenced by {b}\n")
        self.assertEqual(objcheck.named(out, [a, b]), [a])
        out = f"lld-link: error: {b}:  should not refer to special section 0\n"
        self.assertEqual(objcheck.named(out, [a, b]), [b])

    def test_damaged_and_removed(self):
        good, bad = self.write('good.obj', coff()), self.write('bad.obj', bytes(len(coff())))
        out = "lld-link: error: undefined symbol: f_1\n"
        self.assertEqual(objcheck.damaged(out, [good, bad, os.path.join(self.dir, 'x.lib')]), [bad])
        self.assertEqual(objcheck.damaged("lld-link: error: duplicate symbol: x\n", [good, bad]), [])   # (no reason to look)
        os.environ['SSBU_DAMAGED_OBJECTS'] = '0'
        try:
            self.assertEqual(objcheck.damaged(out, [good, bad]), [])
        finally:
            del os.environ['SSBU_DAMAGED_OBJECTS']
        note = objcheck.remove([bad])
        self.assertIn('1 damaged object file removed', note)
        self.assertFalse(os.path.exists(bad))
        self.assertTrue(os.path.exists(good))
        self.assertEqual(objcheck.remove([bad]), '')


@unittest.skipUnless(os.environ.get('SSBU_TEST_LLVM_BIN'), 'SSBU_TEST_LLVM_BIN: a folder with clang-cl.exe and lld-link.exe')
class RealLinkTests(unittest.TestCase):
    """An object zeroed in place (name, size and date kept) links with only "undefined symbol"; found and removed."""
    def test_zeroed_object(self):
        bin_dir = os.environ['SSBU_TEST_LLVM_BIN']
        d = tempfile.mkdtemp()
        try:
            with open(os.path.join(d, 'a.c'), 'w') as f:
                f.write('int helper(int x);\nint __cdecl entry(void) { return helper(3); }\n')
            with open(os.path.join(d, 'b.c'), 'w') as f:
                f.write('int helper(int x) { int s = 0; for (int i = 0; i < x; i++) s += i * x; return s; }\n')
            objs = []
            for n in ('a', 'b'):
                obj = os.path.join(d, n + '.obj')
                subprocess.run([os.path.join(bin_dir, 'clang-cl.exe'), '/c', '/O2', os.path.join(d, n + '.c'), '/Fo' + obj],
                               check=True, capture_output=True)
                objs.append(obj)
            size = os.path.getsize(objs[1])
            with open(objs[1], 'r+b') as f:
                f.write(bytes(size))
            r = subprocess.run([os.path.join(bin_dir, 'lld-link.exe'), '/nologo', '/entry:entry', '/subsystem:console', '/nodefaultlib',
                                '/out:' + os.path.join(d, 'x.exe'), *objs], capture_output=True, text=True)
            out = r.stdout + r.stderr
            self.assertNotEqual(r.returncode, 0)
            self.assertIn('undefined symbol', out)
            self.assertEqual(objcheck.damaged(out, objs), [objs[1]])
        finally:
            shutil.rmtree(d, ignore_errors=True)


if __name__ == '__main__':
    unittest.main()
