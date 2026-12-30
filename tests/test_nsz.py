"""tools/nsz.py: compressed packages (.nsz) made plain again, on made-up packages with no game data:
an NCA with an AES-CTR section and a plain one, compressed as NCZ in both forms (one zstd stream,
and NCZBLOCK blocks, one of them stored), next to a ticket; the plain package must hold the very
NCA and ticket, and plain_nsp must make its copy once and again only when the .nsz changes."""
from pathlib import Path
import errno
import os
import struct
import sys
import tempfile
import threading
import time
import types
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import nsz  # noqa: E402
import update  # noqa: E402
from Cryptodome.Cipher import AES  # noqa: E402
from Cryptodome.Util import Counter  # noqa: E402

try:
    from compression.zstd import compress as zstd_compress
except ImportError:
    import zstandard

    def zstd_compress(data):
        return zstandard.ZstdCompressor().compress(data)

KEY, CTR = bytes(range(16)), bytes(range(16, 32))
BODY = 0x30000                                   # the NCA's body, from 0x4000
SECS = [(0x4000, 0x10000, 1, bytes(16), bytes(16)),          # plain
        (0x14000, BODY - 0x10000, 3, KEY, CTR)]               # AES-CTR


def plain_body():
    return bytes((i * 7 + (i >> 9)) & 0xFF for i in range(BODY))


def nca_bytes():
    """The NCA as it is: a header, then the body with the second section encrypted."""
    head = b'NCA3' + bytes(0x4000 - 4)
    body = bytearray(plain_body())
    lo = SECS[1][0] - 0x4000
    c = Counter.new(64, prefix=CTR[:8], initial_value=SECS[1][0] >> 4)
    body[lo:] = AES.new(KEY, AES.MODE_CTR, counter=c).encrypt(bytes(body[lo:]))
    return head + bytes(body)


def ncz_bytes(blocks):
    out = b'NCA3' + bytes(0x4000 - 4) + struct.pack('<8sQ', b'NCZSECTN', len(SECS))
    for o, s, crypto, key, ctr in SECS:
        out += struct.pack('<QQQQ', o, s, crypto, 0) + key + ctr
    body = plain_body()
    if not blocks:
        return out + zstd_compress(body)
    exp = 16
    parts = [body[i:i + (1 << exp)] for i in range(0, len(body), 1 << exp)]
    packed = [p if i == 1 else zstd_compress(p) for i, p in enumerate(parts)]   # (block 1 stored)
    out += b'NCZBLOCK' + struct.pack('<BBBBIQ', 2, 1, 0, exp, len(parts), len(body))
    out += struct.pack('<%dI' % len(parts), *[len(p) for p in packed])
    return out + b''.join(packed)


def pfs0(entries):
    strings = b''.join(n.encode() + b'\0' for n, _ in entries)
    strings += b'\0' * ((-(16 + 24 * len(entries) + len(strings))) % 0x20)
    table, at, name_off = b'', 0, 0
    for n, data in entries:
        table += struct.pack('<QQII', at, len(data), name_off, 0)
        at += len(data)
        name_off += len(n) + 1
    return struct.pack('<4sIII', b'PFS0', len(entries), len(strings), 0) + table + strings + b''.join(d for _, d in entries)


def entries_of(path):
    with open(path, 'rb') as f:
        out = {}
        for name, off, size in nsz.pfs0(f):
            f.seek(off)
            out[name] = f.read(size)
        return out


class NszTests(unittest.TestCase):
    def test_both_forms(self):
        tik = bytes(range(256)) * 2
        with tempfile.TemporaryDirectory(prefix='nsztest ') as d:
            for blocks in (False, True):
                src = os.path.join(d, 'game%d.nsz' % blocks)
                with open(src, 'wb') as f:
                    f.write(pfs0([('abcd.ncz', ncz_bytes(blocks)), ('t.tik', tik)]))
                out = os.path.join(d, 'game%d.nsp' % blocks)
                nsz.convert(src, out, log=lambda line: None)
                got = entries_of(out)
                self.assertEqual(sorted(got), ['abcd.nca', 't.tik'], blocks)
                self.assertEqual(got['abcd.nca'], nca_bytes(), 'the NCA, %s' % ('blocks' if blocks else 'one stream'))
                self.assertEqual(got['t.tik'], tik)

    def test_beside(self):
        """What is made ahead comes in order and whole; an error where it is made, or where it is used, ends both."""
        self.assertEqual(list(nsz.beside(nsz.beside(iter(range(50))))), list(range(50)))
        self.assertEqual(list(nsz.beside([])), [])

        def breaks():
            yield 1
            raise ValueError('made up')
        got = []
        with self.assertRaisesRegex(ValueError, 'made up'):
            got.extend(iter(nsz.beside(breaks())))
        before, left = threading.active_count(), nsz.beside(iter(range(10 ** 9)))
        self.assertEqual([next(left), next(left)], [0, 1])
        left.close()
        self.assertEqual(threading.active_count(), before)

    def test_plain_copy_made_once(self):
        with tempfile.TemporaryDirectory(prefix='nsztest ') as d:
            src = os.path.join(d, 'pkg.nsz')
            with open(src, 'wb') as f:
                f.write(pfs0([('abcd.ncz', ncz_bytes(True))]))
            said = []
            cache = os.path.join(d, 'cache')
            first = nsz.plain_nsp(src, cache, log=said.append)
            made = len(said)
            again = nsz.plain_nsp(src, cache, log=said.append)
            self.assertEqual(first, again)
            self.assertEqual(len(said), made, 'not made again for the same .nsz')
            t = time.time() + 10
            os.utime(src, (t, t))
            nsz.plain_nsp(src, cache, log=said.append)
            self.assertGreater(len(said), made, 'made again once the .nsz changed')


class SplitTests(unittest.TestCase):
    """A split plain copy: one section decrypted in a file of its own, a hole in its place (nsz.Split)."""
    END = 0x4000 + 0x28000   # (the hole ends inside the encrypted section: both kinds of piece)

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='nsz-split-test-')
        self.addCleanup(temp.cleanup)
        self.top = Path(temp.name)
        self.cache = str(self.top / 'cache')
        self.src = str(self.top / 'game.nsz')
        self.asked = 0

    def make(self, blocks=False, split=True):
        data = pfs0([('aa.ncz', ncz_bytes(blocks)), ('aa.tik', b'ticket')])
        if not os.path.exists(self.src) or Path(self.src).read_bytes() != data:   # (written again, its date is another)
            Path(self.src).write_bytes(data)

        def ask():
            self.asked += 1
            return 'aa.ncz', self.END
        return nsz.plain_nsp(self.src, self.cache, log=lambda _l: None, split=ask if split else None)

    def check(self, out):
        with open(out, 'rb') as f:
            at = {n: o for n, o, _s in nsz.pfs0(f)}['aa.nca']
        split, body, whole = nsz.Split.of(out, at), plain_body(), nca_bytes()
        self.addCleanup(split.close)
        for off, size in ((0x4000, 16), (0x4000, self.END - 0x4000), (0x14321, 0x9999), (self.END - 5, 5)):
            self.assertEqual(split.read(off, size), body[off - 0x4000:off - 0x4000 + size])
        got = entries_of(out)
        self.assertEqual(got['aa.nca'][:0x4000], whole[:0x4000])
        self.assertEqual(got['aa.nca'][self.END:], whole[self.END:])
        self.assertEqual(got['aa.nca'][0x4000:self.END], bytes(self.END - 0x4000))
        self.assertEqual(got['aa.tik'], b'ticket')
        self.assertIsNone(nsz.Split.of(out, at + 1))
        return split

    def test_both_forms(self):
        for blocks in (False, True):
            self.check(self.make(blocks)).close()

    def test_taken(self):
        out = self.make()
        split, dest = self.check(out), self.top / 'patch.bin'
        self.assertTrue(split.take(str(dest), 0x20000))
        self.assertEqual(dest.read_bytes(), plain_body()[:0x20000])
        self.check(out).close()                                # (read from it and from the tail now)
        again = nsz.Split(out)
        self.assertEqual(len(again.read(0x4000, 16)), 16)      # (the file open, as while it is copied)
        self.assertTrue(again.take(str(dest), 0x20000))        # (applied again: it is there. Copied, Windows refused to replace it)
        self.assertEqual(dest.read_bytes(), plain_body()[:0x20000])
        self.assertFalse(nsz.Split(out).take(str(self.top / 'other.bin'), 0x20000))   # (wanted elsewhere: copied)
        self.check(out).close()
        split.close()
        self.assertEqual(self.make(), out)                    # (the same .nsz, whole: not made again)
        self.assertEqual(self.asked, 1)
        dest.unlink()
        self.check(self.make()).close()                       # (the data gone: made again)
        self.assertEqual(self.asked, 2)

    def test_killed_while_taken(self):
        """Stopped before the move (with an older file in that place too), and between the move and the cut to size: the
        next run ends with the same file."""
        for step in ('replace', 'older', 'truncate'):
            with self.subTest(step):
                for old in self.top.rglob('*.src'):
                    old.unlink()   # (a copy of its own each time)
                out, dest = self.make(), self.top / ('patch-%s.bin' % step)
                if step == 'older':
                    dest.write_bytes(b'\x5a' * 0x20000)   # (as long as the new one)
                real = os.replace

                def replace(a, b):
                    if str(a).endswith('.body'):
                        if step == 'truncate':
                            real(a, b)
                        raise KeyboardInterrupt
                    real(a, b)
                split = nsz.Split(out)
                with mock.patch.object(nsz.os, 'replace', side_effect=replace), self.assertRaises(KeyboardInterrupt):
                    split.take(str(dest), 0x20000)
                split.close()
                self.assertEqual(dest.exists() and dest.stat().st_size, self.END - 0x4000 if step == 'truncate' else False)
                again = nsz.Split(self.make())   # (the next run: the copy as it is, or made anew)
                patch = types.SimpleNamespace(nca=types.SimpleNamespace(split=again), sec=types.SimpleNamespace(start=0x4000),
                                              storage=lambda at, n: again.read(0x4000 + at, n))
                update.write_patch_data(patch, str(dest), 0x20000)
                self.assertEqual(dest.read_bytes(), plain_body()[:0x20000])
                again.close()
                self.check(self.make()).close()

    def test_damaged_description(self):
        """An empty or cut .split (a power cut) is said, and the copy is made again at the next try."""
        for broken in ('', '{"nca": 0', '[]', '{}'):
            with self.subTest(broken):
                out = self.make()
                with open(out + '.split', 'w', encoding='utf-8') as f:
                    f.write(broken)
                with self.assertRaisesRegex(ValueError, 'is damaged. Try again'):
                    nsz.Split(out)
                self.check(self.make()).close()

    def test_taken_file_cut_short(self):
        """A file shorter than it was made is not filled up with zeros and called good."""
        dest, split = self.top / 'patch.bin', nsz.Split(self.make())
        self.addCleanup(split.close)
        self.assertTrue(split.take(str(dest), 0x20000))
        self.assertTrue(split.take(str(dest), 0x20000))   # (there already, and whole)
        os.truncate(dest, 0x1ffff)
        with self.assertRaises(ValueError):
            split.take(str(dest), 0x20000)
        self.assertEqual(dest.stat().st_size, 0x1ffff)

    def test_a_whole_copy_after_a_split_one(self):
        out = self.make()
        self.assertTrue((Path(out + '.src')).read_text().strip().endswith(' split'))
        Path(out + '.body').unlink()
        self.assertEqual(entries_of(self.make(split=False))['aa.nca'], nca_bytes())
        self.assertFalse(os.path.exists(out + '.split'))

    def test_after_another_start_of_the_pc(self):
        out = self.make()
        self.assertTrue(nsz.Split(out).take(str(self.top / 'patch.bin'), 0x20000))
        with mock.patch.object(nsz, '_boot', return_value=' another'):
            self.make()
        self.assertEqual(self.asked, 2)   # (made again: what the disk holds of the first is not known)

    def test_switched_off_with_a_split_copy_there(self):
        self.make()
        with mock.patch.dict(os.environ, SSBU_NSZ_SPLIT='0'):
            self.assertEqual(entries_of(self.make(split=False))['aa.nca'], nca_bytes())

    def test_another_disk(self):
        out = self.make()
        split = nsz.Split(out)
        self.addCleanup(split.close)
        with mock.patch.object(nsz.os, 'replace', side_effect=self.no_move(os.replace)):
            self.assertFalse(split.take(str(self.top / 'patch.bin'), 0x20000))
        self.assertEqual(split.read(0x4000, 0x20000), plain_body()[:0x20000])   # (copied from there, then)
        self.check(out).close()

    def test_refused_for_a_moment(self):
        """Something (an antivirus) holds the new file open just after it was written: tried again, then moved, not copied."""
        out, real, refused = self.make(), os.replace, []

        def replace(a, b):
            if str(a).endswith('.body') and len(refused) < 3:
                refused.append(a)
                raise PermissionError(errno.EACCES, 'made up')
            return real(a, b)
        split = nsz.Split(out)
        self.addCleanup(split.close)
        with mock.patch.object(nsz.os, 'replace', side_effect=replace), self.quick():
            self.assertTrue(split.take(str(self.top / 'patch.bin'), 0x20000))
        self.assertEqual(len(refused), 3)
        self.assertEqual((self.top / 'patch.bin').read_bytes(), plain_body()[:0x20000])
        self.check(out).close()

    def test_refused_for_good(self):
        """Held open all the time: not moved (it is copied then), and the split copy is as it was."""
        out, real = self.make(), os.replace

        def replace(a, b):
            if str(a).endswith('.body'):
                raise PermissionError(errno.EACCES, 'made up')
            return real(a, b)
        split = nsz.Split(out)
        self.addCleanup(split.close)
        was = [list(p) for p in split.parts]
        with mock.patch.object(nsz.os, 'replace', side_effect=replace), self.quick() as sleep:
            self.assertFalse(split.take(str(self.top / 'patch.bin'), 0x20000))
        self.assertGreater(sleep.call_count, 30)
        self.assertEqual([list(p) for p in nsz.Split(out).parts], was)
        self.assertEqual(split.read(0x4000, 0x20000), plain_body()[:0x20000])
        self.check(out).close()

    def test_list_refused_for_a_moment(self):
        out, real, refused = self.make(), os.replace, []

        def replace(a, b):
            if str(a).endswith('.split.partial') and len(refused) < 2:
                refused.append(a)
                raise PermissionError(errno.EACCES, 'made up')
            return real(a, b)
        split = nsz.Split(out)
        self.addCleanup(split.close)
        with mock.patch.object(nsz.os, 'replace', side_effect=replace), self.quick():
            self.assertTrue(split.take(str(self.top / 'patch.bin'), 0x20000))
        self.assertEqual(len(refused), 2)
        self.check(out).close()

    def test_cut_refused_for_a_moment(self):
        """The cut to size, just after the move and when the file was there already."""
        out, dest = self.make(), self.top / 'patch.bin'
        for step in ('moved', 'there'):
            with self.subTest(step):
                refused, real = [], open

                def opened(path, mode='r', *a, **k):
                    if mode == 'r+b' and len(refused) < 2:
                        refused.append(path)
                        raise PermissionError(errno.EACCES, 'made up')
                    return real(path, mode, *a, **k)
                if step == 'there':
                    with open(dest, 'ab') as f:
                        f.write(b'more')   # (stopped before the cut)
                split = nsz.Split(out)
                self.addCleanup(split.close)
                with mock.patch.object(nsz, 'open', opened, create=True), self.quick():
                    self.assertTrue(split.take(str(dest), 0x20000))
                self.assertEqual(len(refused), 2)
                self.assertEqual(dest.read_bytes(), plain_body()[:0x20000])
        self.check(out).close()

    def test_cut_refused_for_good(self):
        """The file is moved and whole, with bytes too many at its end: used as it is, and cut by the next run."""
        out, dest, real = self.make(), self.top / 'patch.bin', open

        def opened(path, mode='r', *a, **k):
            if mode == 'r+b':
                raise PermissionError(errno.EACCES, 'made up')
            return real(path, mode, *a, **k)
        split = nsz.Split(out)
        self.addCleanup(split.close)
        with mock.patch.object(nsz, 'open', opened, create=True), self.quick():
            for _ in range(2):   # (just moved, and there already)
                self.assertTrue(split.take(str(dest), 0x20000))
                self.assertEqual(dest.stat().st_size, self.END - 0x4000)
                self.assertEqual(dest.read_bytes()[:0x20000], plain_body()[:0x20000])
                self.check(out).close()
        self.assertTrue(split.take(str(dest), 0x20000))
        self.assertEqual(dest.stat().st_size, 0x20000)
        self.check(out).close()

    def test_list_refused_for_good(self):
        """The list can't be written: nothing is moved, and what is on the disk is as it was."""
        out, real, asked = self.make(), os.replace, []

        def replace(a, b):
            if str(a).endswith('.split.partial'):
                asked.append(a)
                raise PermissionError(errno.EACCES, 'made up')
            return real(a, b)
        split = nsz.Split(out)
        self.addCleanup(split.close)
        with mock.patch.object(nsz.os, 'replace', side_effect=replace), self.quick():
            self.assertFalse(split.take(str(self.top / 'patch.bin'), 0x20000))
        self.assertEqual(len(asked), 40)
        self.assertEqual(split.read(0x4000, 0x20000), plain_body()[:0x20000])
        self.check(out).close()

    @staticmethod
    def quick():
        return mock.patch.object(nsz.time, 'sleep')

    @staticmethod
    def no_move(real):
        def replace(a, b):
            if str(a).endswith('.body'):
                raise OSError(errno.EXDEV, 'made up')
            return real(a, b)
        return replace

    def test_wanted(self):
        self.assertTrue(nsz.split_wanted({'SSBU_TRIM': 'c,nsp,map'}))
        self.assertFalse(nsz.split_wanted({}))
        self.assertFalse(nsz.split_wanted({'SSBU_TRIM': 'c,map'}))
        self.assertFalse(nsz.split_wanted({'SSBU_TRIM': 'c,nsp', 'SSBU_NSZ_SPLIT': '0'}))


if __name__ == '__main__':
    unittest.main()
