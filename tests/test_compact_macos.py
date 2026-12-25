"""Files stored compressed on macOS (tools/mac/fscomp.c through tools/compact.py) and the build's tidying there (tools/tidy.py)."""
import os
import platform
import random
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / 'tools'), str(ROOT / 'tests')]
import compact  # noqa: E402
import tidy  # noqa: E402
from own_toolchain import toolchain_of  # noqa: E402

WORDS = b'the same words again and again, '


@unittest.skipUnless(sys.platform == 'darwin' and platform.machine() == 'arm64', 'macOS')
class CompactMac(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dir = Path(tmp.name)
        if subprocess.run(['stat', '-f', '%T', tmp.name], capture_output=True).returncode:
            self.skipTest('no stat')

    def make(self, name, data, mode=0o644):
        p = self.dir / name
        p.write_bytes(data)
        p.chmod(mode)
        os.utime(p, ns=(1_600_000_000_123_456_789, 1_600_000_001_987_654_321))
        return p

    def test_the_same_file_to_whoever_reads_it(self):
        r = random.Random(1)
        # (sizes around the 64 KB blocks; blocks that do not shrink among some that do)
        cases = {f'n{n}': (WORDS * (n // 32 + 1))[:n] for n in (8192, 65535, 65536, 65537, 131072, 1_000_001)}
        cases['mixed'] = b''.join(r.randbytes(65536) if k % 3 == 0 else WORDS * 2048 for k in range(24)) + r.randbytes(77)
        files = {self.make(n, d, 0o755 if n == 'mixed' else 0o640): d for n, d in cases.items()}
        compact.compress([str(p) for p in files])
        for p, data in files.items():
            s = p.stat()
            self.assertTrue(compact.stored(str(p)), p)
            self.assertLess(compact.allocated(str(p)), len(data), p) if len(data) > 8192 else None
            self.assertEqual(p.read_bytes(), data)
            self.assertEqual((s.st_size, s.st_mtime_ns, stat.S_IMODE(s.st_mode)), (len(data), 1_600_000_001_987_654_321, 0o755 if p.name == 'mixed' else 0o640))
            with open(p, 'rb') as f:   # (from the middle, over a block's edge)
                f.seek(len(data) // 2 - 3)
                self.assertEqual(f.read(70000), data[len(data) // 2 - 3:][:70000])
        self.assertEqual(sorted(p.name for p in self.dir.iterdir()), sorted(cases))   # (nothing left beside them)

    def test_flushed_to_the_disk_first(self):
        p, data = self.make('module.reloc.bin', WORDS * 9000), WORDS * 9000
        compact.compress([str(p)], flush=True)
        self.assertTrue(compact.stored(str(p)))
        self.assertEqual((p.read_bytes(), p.stat().st_mtime_ns), (data, 1_600_000_001_987_654_321))
        self.assertEqual([q.name for q in self.dir.iterdir()], [p.name])

    def test_what_stays_plain(self):
        noise, small, linked = self.make('noise', random.Random(2).randbytes(200_000)), self.make('small', WORDS), self.make('linked', WORDS * 5000)
        os.link(linked, self.dir / 'other')
        compact.compress([str(p) for p in (noise, small, linked)])
        self.assertEqual([compact.stored(str(p)) for p in (noise, small, linked)], [False] * 3)

    def test_written_again_it_is_plain_and_right(self):
        p = self.make('a', WORDS * 5000)
        compact.compress([str(p)])
        with open(p, 'r+b') as f:
            f.seek(70000)
            f.write(b'!')
        want = bytearray(WORDS * 5000)
        want[70000] = ord('!')
        self.assertEqual(p.read_bytes(), bytes(want))
        p.write_bytes(b'new')
        self.assertEqual(p.read_bytes(), b'new')

    def test_link_and_signature(self):
        with toolchain_of('mac'):
            import toolchain
        text = '\n'.join(f'int f{i}(int x) {{ return x * {i} + {i * 7}; }}' for i in range(3000))
        src = self.make('a.c', (text + '\nint main(void) { return f7(1) - 56; }\n').encode())
        obj, one, two = (str(self.dir / n) for n in ('a.o', 'one', 'two'))
        self.assertEqual(toolchain.run([toolchain.CLANG, *toolchain.CFLAGS, '-c', str(src), '-o', obj])[0], 0)

        def link(out):
            self.assertEqual(toolchain.run([toolchain.CLANG, *toolchain.TARGET, obj, '-o', out])[0], 0)
            return Path(out).read_bytes()
        plain = link(one)
        compact.compress([obj, one])
        self.assertTrue(compact.stored(obj) and compact.stored(one))
        self.assertEqual(subprocess.run([one]).returncode, 0)
        self.assertEqual(subprocess.run([toolchain.CODESIGN, '--verify', '--strict', one]).returncode, 0)
        os.remove(two) if os.path.exists(two) else None
        self.assertEqual(len(link(two)), len(plain))
        self.assertEqual(subprocess.run([two]).returncode, 0)

    def test_the_build_gives_the_disk_back_on_the_way(self):
        c = self.dir / 'build' / 'main'
        c.mkdir(parents=True)
        for k in range(3):
            (c / f'g{k:04}.c').write_bytes(WORDS * 5000)
        image = self.dir / 'build' / 'image-0123456789abcdef.img'
        image.write_bytes(WORDS * 5000)
        obj = self.dir / 'g0000.o'
        obj.write_bytes(WORDS * 5000)
        with mock.patch.dict(os.environ, {'SSBU_TRIM': 'c,nsp,map,img'}):
            for k in ('SSBU_COMPACT', 'SSBU_TIDY', 'OPENSMASH_SAVE_DISK_DEFAULT'):
                os.environ.pop(k, None)
            t = tidy.from_env(str(self.dir), log=lambda _m: None)
        t.written(str(c))
        t.compiled(str(obj))
        t.all_written()
        t.finish()
        self.assertIsNone(t.problem)
        self.assertFalse(image.exists())
        self.assertTrue(all(compact.stored(str(p)) and p.read_bytes() == WORDS * 5000 for p in [obj, *c.iterdir()]))


if __name__ == '__main__':
    unittest.main()
