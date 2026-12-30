"""A module that asks for nothing (a homebrew program left in a mod's folder): its table compiles, the C 0.6.5 wrote for one is written
again though the recompiler's fingerprint stays, and the program is no plugin. A mod's plugin that does not compile is left out of the
Linux and macOS program instead of stopping the build (tools/mod_code.py)."""
import ast
import json
import os
import shutil
import subprocess
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402
import mod_code  # noqa: E402
import modcache  # noqa: E402
import recomp  # noqa: E402
import skyline  # noqa: E402

CLANG = (cc.CLANG if os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) else None) if os.name == 'nt' else shutil.which('clang')


def table(symbols=(), relocs=()):
    mod = types.SimpleNamespace(relocs=list(relocs), symbols=list(symbols), exports=[], path='x', mem_end=0x3000, dyn={12: 0x100},
                                text=types.SimpleNamespace(end=0x1000), build_id='AB')
    return recomp.module_table(mod, 'tool', 0x7200000000, [(0x100, 0x140)], [])[0]


class Damaged(unittest.TestCase):
    def test_a_damaged_file_is_written_again(self):
        """(0.6.5: "'utf-8' codec can't decode byte 0x8b in position 2" stopped the build at every try)"""
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp, 'g0000.c')
            src.write_bytes(b'\x00\x00\x8b\x00')
            self.assertTrue(recomp.write_if_changed(str(src), 'int x;\n'))
            self.assertEqual(src.read_bytes(), b'int x;\n')
            self.assertFalse(recomp.write_if_changed(str(src), 'int x;\n'))


class Table(unittest.TestCase):
    def test_words(self):
        self.assertIn('import_weak[] = {0};', table())
        two = [('', 0, 0, 0, 0), ('a', 0, 0, 0x10, 0), ('b', 0, 0, 0x20, 0)]
        self.assertIn('import_weak[] = {0,1,0};', table(two, [(8, 257, 1, 0), (16, 257, 2, 0)]))   # (as before)

    @unittest.skipUnless(CLANG, 'needs clang')
    def test_it_compiles(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp, 'g_module.c')
            src.write_text(table())
            flags = ['/nologo', '/Zs', '/I'] if os.name == 'nt' else ['-fsyntax-only', '-I']
            r = subprocess.run([CLANG, *flags, str(ROOT / 'runtime'), str(src)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_fingerprint_stays(self):
        data = old = (ROOT / 'tools' / 'recomp.py').read_bytes().replace(b'\r\n', b'\n')
        for now, before in modcache.SAME_C['recomp.py']:
            self.assertEqual(data.count(now.encode()), 1)
            old = old.replace(now.encode(), before.encode())
        ast.parse(old)
        self.assertEqual(modcache.as_before('recomp.py', data), old)

    def test_the_old_one_is_written_again(self):
        with tempfile.TemporaryDirectory() as tmp:
            modcache.write_stamp(tmp, 'AB', 0x7200000000, 'tool', 'fp')
            c = Path(tmp, 'g_module.c')
            c.write_text('static const u8 import_weak[] = {0};\n')
            self.assertEqual(modcache.build_info(tmp), ('AB', 0x7200000000, 'tool', 'fp'))
            c.write_text('static const u8 import_weak[] = {,0};\n')
            self.assertIsNone(modcache.build_info(tmp))
            self.assertTrue(skyline.c_stale(str(c)))


class Homebrew(unittest.TestCase):
    def test_no_plugin(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp, 'tool.nro')
            path.write_bytes(b'x')
            for imports, said in (([], True), ([('nnMain', 0, 0, 0, 0)], False)):
                skyline._imports.cache_clear()
                with mock.patch('nso.Module', lambda p: types.SimpleNamespace(imports=imports)):
                    self.assertEqual(skyline.homebrew(str(path)), said)
            skyline._imports.cache_clear()
            self.assertFalse(skyline.homebrew(str(path)))   # (cannot be read: as before, its plugin's build says why)


class LeftOut(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.tree = tmp.name
        record = skyline.Paths(self.tree).record
        os.makedirs(os.path.dirname(record))
        Path(record).write_text(json.dumps({'A': {'module': 'kratos', 'mod': '(Moveset) Kratos'}, 'B': {'module': 'smashline', 'mod': '(standard) x.nro'}}))
        env = mock.patch.dict(os.environ)
        env.start()
        self.addCleanup(env.stop)
        os.environ.pop(mod_code.LEFT, None)

    def src(self, *parts):
        return os.path.join(self.tree, 'build', *parts, 'g_module.c')

    def test_whose(self):
        self.assertEqual(mod_code.only_mods(self.tree, [self.src('nro', 'kratos')]), {'kratos': '(Moveset) Kratos'})
        for other in (self.src('main'), self.src('nro', 'smashline'), self.src('nro', 'lua2cpp_mario')):   # (the game's own: the build stops)
            self.assertEqual(mod_code.only_mods(self.tree, [self.src('nro', 'kratos'), other]), {})
        self.assertEqual(mod_code.only_mods(self.tree, []), {})

    def test_once_more_without_it(self):
        ran = []
        with mock.patch.object(mod_code.subprocess, 'call', lambda cmd, env: ran.append((cmd, env[mod_code.LEFT])) or 0), mock.patch('builtins.print'):
            self.assertEqual(mod_code.again(self.tree, [self.src('nro', 'kratos')]), 0)
            self.assertEqual(ran, [([sys.executable, *sys.argv], 'kratos')])
            os.environ[mod_code.LEFT] = 'kratos'
            self.assertEqual(mod_code.left_out(), {'kratos'})
            self.assertIsNone(mod_code.again(self.tree, [self.src('nro', 'kratos')]))   # (never twice for the same one)
            self.assertIsNone(mod_code.again(self.tree, [self.src('main')]))
        self.assertEqual(len(ran), 1)

    def test_both_builds_ask(self):
        for name in ('linux/build_linux.py', 'mac/build_mac.py'):
            text = (ROOT / 'tools' / name).read_text(encoding='utf-8')
            self.assertIn('mod_code.left_out()', text)
            self.assertIn('return mod_code.again(PORT, FAILED) == 0', text)


if __name__ == '__main__':
    unittest.main()
