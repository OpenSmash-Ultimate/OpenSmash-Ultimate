"""The generator's work shared between its steps (tools/recomp.py, tools/boot_c.py, tools/nso.py), with small made-up modules."""
import hashlib
import io
import os
import struct
import sys
import tempfile
import types
import unittest
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))

import boot_c  # noqa: E402
import nso  # noqa: E402
import occ  # noqa: E402
import occ_build  # noqa: E402
import recomp  # noqa: E402


def small_nso(path):
    """An uncompressed NSO with its segments' hashes and an empty dynamic table."""
    text = bytearray(0x1000)
    struct.pack_into('<I', text, 4, 0x1000)   # MOD0 in rodata
    rodata, data = bytearray(0x1000), bytearray(0x1000)
    struct.pack_into('<4Q', data, 0, 6, 0x2800, 5, 0x2800)   # (no symbols)
    struct.pack_into('<4s6i', rodata, 0, b'MOD0', 0x1000, 0x2000, 0x2000, 0, 0, 0)   # (the dynamic table: data's start)
    raw = bytearray(0x100)
    raw[:4], raw[0x40:0x60] = b'NSO0', bytes(range(1, 33))
    struct.pack_into('<I', raw, 0x0C, 0x38)
    at = 0x100
    for i, (seg, mem) in enumerate(((text, 0), (rodata, 0x1000), (data, 0x2000))):
        struct.pack_into('<III', raw, 0x10 + i * 0x10, at, mem, len(seg))
        struct.pack_into('<I', raw, 0x60 + i * 4, len(seg))
        raw[0xA0 + i * 0x20:0xC0 + i * 0x20] = hashlib.sha256(seg).digest()
        at += len(seg)
    with open(path, 'wb') as f:
        f.write(raw + text + rodata + data)


class Unpacked(unittest.TestCase):
    def test_the_kept_image_is_taken_only_when_it_is_the_modules(self):
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, 'main')
            small_nso(path)
            plain = nso.Module(path)
            self.assertEqual(nso.build_id(path), plain.build_id)
            img = os.path.join(d, f'image-{plain.build_id[:16]}.img')
            real = nso.Module._load_unpacked
            took = []

            def spy(self, *a):
                took.append(real(self, *a))
                return took[-1]
            with mock.patch.object(nso.Module, '_load_unpacked', spy):
                nso.Module(path, d)                       # none there
                with open(img, 'wb') as f:
                    f.write(plain.image)
                kept = nso.Module(path, d)
                bad = bytearray(plain.image)
                bad[0x20] ^= 1
                with open(img, 'wb') as f:                # another one's bytes
                    f.write(bad)
                other = nso.Module(path, d)
            self.assertEqual(took, [False, True, False])
            for m in (kept, other):
                for what in ('image', 'build_id', 'file_end', 'mem_end', 'symbols', 'relocs', 'dyn', 'verified', 'bss_size'):
                    self.assertEqual(getattr(m, what), getattr(plain, what), what)


class Kept(unittest.TestCase):
    def test_imports_are_kept_for_the_same_modules_and_tools(self):
        mods = {n: types.SimpleNamespace(build_id=n * 2) for n in recomp.BOOT_MODULES}
        known = {n: ('fp' + n, ()) for n in recomp.BOOT_MODULES}
        with tempfile.TemporaryDirectory() as d, mock.patch.object(recomp, 'ROOT', d), \
                mock.patch.object(recomp, 'hook_imports', return_value={'a': 1}) as made:
            self.assertIsNone(recomp.kept_imports(mods, known, make=False))
            self.assertEqual(recomp.kept_imports(mods, known), {'a': 1})
            self.assertEqual(recomp.kept_imports(mods, known), {'a': 1})
            self.assertEqual(made.call_count, 1)
            self.assertIsNone(recomp.kept_imports(mods, {**known, 'sdk': ('new', ())}, make=False))
            mods['main'].build_id = 'other'
            self.assertIsNone(recomp.kept_imports(mods, known, make=False))

    def test_tail_graph_is_asked_again_for_other_functions(self):
        mod = types.SimpleNamespace(image=struct.pack('<4I', 0x14000002, 0xD65F03C0, 0xD65F03C0, 0xD65F03C0))   # b +8
        self.assertEqual(recomp.tail_graph(mod, {0: 4, 8: 4}), {0: {8}})
        self.assertEqual(recomp.tail_graph(mod, {0: 4, 8: 4}), {0: {8}})
        self.assertEqual(recomp.tail_graph(mod, {0: 4, 8: 4}, native={0}), {})


class Beside(unittest.TestCase):
    def test_the_early_c_is_waited_for_only_while_it_runs(self):
        with tempfile.TemporaryDirectory() as d:
            marker = os.path.join(d, 'boot_c.running')
            with mock.patch.dict(os.environ, SSBU_BOOT_C_RUNNING=marker):
                self.assertFalse(recomp.boot_c_running())
                open(marker, 'w').close()
                self.assertTrue(recomp.boot_c_running())
            os.environ.pop('SSBU_BOOT_C_RUNNING', None)
            self.assertFalse(recomp.boot_c_running())


class Eligible(unittest.TestCase):
    def test_eligible(self):
        lifter = types.SimpleNamespace(xfer=False, forward={}, hookable=set(), patches={0x14: [0]}, inline={0x40, 0x20})
        self.assertEqual([occ.eligible(lifter, a, 0x10) for a in (0, 0x10, 0x20, 0x30, 0x40, 0x50)],
                         [None, 'code patch', 'inline hook point', None, 'inline hook point', None])


class CompilerComing(unittest.TestCase):
    def test_waits_only_for_our_compiler(self):
        with mock.patch.object(occ_build, 'prepare') as prepare, mock.patch.object(occ_build, 'mode', return_value='hot'):
            self.assertFalse(boot_c.compiler_there(io.BytesIO(b'')))         # the download failed
            prepare.assert_not_called()
            self.assertTrue(boot_c.compiler_there(io.BytesIO(b'ready\n')))
            self.assertTrue(boot_c.compiler_there(None))                     # it was there
        with mock.patch.object(occ_build, 'prepare'), mock.patch.object(occ_build, 'mode', return_value=''):
            self.assertTrue(boot_c.compiler_there(io.BytesIO(b'')))          # C only: no compiler needed

    @unittest.skipUnless(sys.platform == 'win32', 'SSBU_OCC is for Windows builds')
    def test_without_our_compiler_the_build_is_clangs(self):
        import occ_opt
        with mock.patch.dict(os.environ, SSBU_OCC='1'), mock.patch.object(occ_opt, 'dll', side_effect=OSError('blocked')):
            os.environ.pop('SSBU_OCC_TIER', None)
            said = []
            occ_build.prepare(said.append)
            self.assertEqual(occ_build.mode(), '')
            self.assertIn('blocked', said[0])


if __name__ == '__main__':
    unittest.main()
