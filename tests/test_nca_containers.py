"""tools/nca.py's packages: the NCAs inside an .nsp (PFS0) and an .xci (HFS0), with made-up files,
and an NCA under a title key: read with its NSP's ticket, then decrypted and read without it."""
from pathlib import Path
import contextlib
import io
import os
import struct
import subprocess
import sys
import tempfile
import types
import unittest

from Cryptodome.Cipher import AES

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import nca  # noqa: E402


def partition(files, hfs):
    """A PFS0 (0x18-byte entries) or HFS0 (0x40-byte entries) of (name, data)."""
    strings, entries, data = b'', b'', b''
    for name, body in files:
        entry = struct.pack('<QQI', len(data), len(body), len(strings))
        entries += entry + bytes((0x40 if hfs else 0x18) - len(entry))
        strings += name.encode() + b'\0'
        data += body
    head = (b'HFS0' if hfs else b'PFS0') + struct.pack('<II', len(files), len(strings)) + bytes(4)
    return head + entries + strings + data


def xci(secure_files, prefix=0x200):
    """A game card image: its header ("HEAD" at 0x100, the root partition's place at 0x130), then
    the root HFS0 with the update, normal and secure partitions."""
    root = partition([('update', partition([], True)), ('normal', partition([], True)),
                      ('secure', partition(secure_files, True))], True)
    head = bytearray(prefix)
    head[0x100:0x104] = b'HEAD'
    struct.pack_into('<Q', head, 0x130, prefix)
    return bytes(head) + root


def xts_encrypt(key32, data, sector_size=0x200):
    """nca.xts_decrypt's inverse (sectors numbered from 0)."""
    k1 = AES.new(key32[:16], AES.MODE_ECB)
    k2 = AES.new(key32[16:], AES.MODE_ECB)
    out = bytearray()
    for s in range(len(data) // sector_size):
        t = int.from_bytes(k2.encrypt(s.to_bytes(16, 'big')), 'little')
        for b in range(s * sector_size, (s + 1) * sector_size, 16):
            p = int.from_bytes(data[b:b + 16], 'little') ^ t
            out += (int.from_bytes(k1.encrypt(p.to_bytes(16, 'little')), 'little') ^ t).to_bytes(16, 'little')
            t <<= 1
            if t >> 128:
                t = (t & ((1 << 128) - 1)) ^ 0x87
    return bytes(out)


HEADER_KEY = bytes(range(32))
TITLEKEK = bytes(range(0x40, 0x50))
TITLE_KEY = bytes(range(0x80, 0x90))
RIGHTS_ID = bytes.fromhex('01006a800016f00c000000000000000b')


def title_key_nca(payload):
    """An NCA whose one RomFS section (AES-CTR) is under a title key, as an eShop dump has them."""
    start = 0xC00
    hdr = bytearray(0xC00)
    hdr[0x200:0x204] = b'NCA3'
    hdr[0x205] = 5                                     # PublicData
    struct.pack_into('<QQ', hdr, 0x208, start + len(payload), 0x01006A800016F00C)
    hdr[0x230:0x240] = RIGHTS_ID
    struct.pack_into('<II', hdr, 0x240, start // 0x200, (start + len(payload)) // 0x200)
    fsh = 0x400
    hdr[fsh + 0x02], hdr[fsh + 0x03], hdr[fsh + 0x04] = 0, 3, 3   # RomFS, IVFC, CTR
    struct.pack_into('<QQ', hdr, fsh + 0x18 + 5 * 0x18, 0, len(payload))
    ctr_hi = bytes.fromhex('0000000100000000')
    hdr[fsh + 0x140:fsh + 0x148] = bytes(reversed(ctr_hi))
    iv = int.from_bytes(ctr_hi + (start >> 4).to_bytes(8, 'big'), 'big')
    body = AES.new(TITLE_KEY, AES.MODE_CTR, nonce=b'', initial_value=iv).encrypt(payload)
    return xts_encrypt(HEADER_KEY, bytes(hdr)) + body


def common_ticket():
    """A common ticket (RSA-2048 signature: the body at 0x140) holding the encrypted title key."""
    t = bytearray(0x140 + 0x180)
    struct.pack_into('<I', t, 0, 0x10004)
    t[0x140 + 0x40:0x140 + 0x50] = AES.new(TITLEKEK, AES.MODE_ECB).encrypt(TITLE_KEY)
    t[0x140 + 0x160:0x140 + 0x170] = RIGHTS_ID
    return bytes(t)


class ContainerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='nca-containers-')
        self.addCleanup(self.temp.cleanup)
        self.dir = Path(self.temp.name)

    def write(self, name, data):
        path = self.dir / name
        path.write_bytes(data)
        return str(path)

    def read(self, path, off, size):
        with open(path, 'rb') as f:
            f.seek(off)
            return f.read(size)

    def test_xci_secure_partition(self):
        path = self.write('game [v0].xci', xci([('aa.nca', b'PROGRAM-NCA'), ('bb.cnmt.nca', b'META'), ('cert', b'x')]))
        self.assertEqual(nca.container_kind(path), 'xci')
        files = nca.xci_files(path)
        self.assertEqual([n for n, _o, _s in files], ['aa.nca', 'bb.cnmt.nca', 'cert'])
        name, off, size = files[0]
        self.assertEqual(self.read(path, off, size), b'PROGRAM-NCA')
        self.assertEqual([n for n, _o, _s in nca.container_files(path)], ['aa.nca', 'bb.cnmt.nca'])   # NCAs only
        self.assertEqual(nca.nsp_title_keys(path), {})   # a game card's NCAs need no tickets

    def test_nsp(self):
        path = self.write('update.nsp', partition([('cc.nca', b'UPDATE-PROGRAM'), ('dd.tik', b'')], False))
        self.assertEqual(nca.container_kind(path), 'nsp')
        files = nca.container_files(path)
        self.assertEqual([n for n, _o, _s in files], ['cc.nca'])
        self.assertEqual(self.read(path, files[0][1], files[0][2]), b'UPDATE-PROGRAM')

    def test_bare_nca_and_bad_xci(self):
        path = self.write('program.nca', bytes(0x400))
        self.assertEqual(nca.container_kind(path), 'nca')
        self.assertEqual(nca.container_files(path), [('program.nca', 0, 0x400)])
        no_secure = bytearray(xci([]))
        bad = self.write('bad.xci', bytes(no_secure).replace(b'secure', b'normaL'))
        with self.assertRaises(SystemExit):
            nca.xci_files(bad)

    def test_aoc_cfg_reads_dlc_in_an_xci(self):
        # an "incl. all DLC" game card dump holds the DLC's metadata NCAs in its secure partition:
        # aoc-cfg must list them as it does an .nsp's (it skipped .xci files, and the DLC stayed off)
        app = 0x01006A800016E000
        cnmt = bytearray(0x2C)
        struct.pack_into('<QIB', cnmt, 0, app + 0x1000 + 7, 1 << 16, 0x82)   # AddOnContent 7, v1
        struct.pack_into('<QI', cnmt, 0x20, app, 15 << 16)
        pfs0 = partition([('AddOnContent_07.cnmt', bytes(cnmt))], False)

        class Section:
            index = 1
            def read(self, off, size):
                return pfs0[off:off + size]

        class Meta:
            content_type = 1
            def section(self, i):
                return Section()

        path = self.write('game incl. dlc.xci', xci([('ee.cnmt.nca', b'META')]))
        seen = []
        def fake_ncas(p, keydir, suffix='.nca'):
            seen.append(p)
            return [('ee.cnmt.nca', Meta())]
        real, nca.nsp_ncas = nca.nsp_ncas, fake_ncas
        try:
            out = self.dir / 'aoc.cfg'
            nca.aoc_cfg(str(self.dir), str(self.dir), str(out), app)
        finally:
            nca.nsp_ncas = real
        self.assertEqual(seen, [path])
        self.assertEqual(out.read_text().splitlines()[1:], ['7 01006A800016F007 v1 needs application v15'])

    def aoc_meta(self, *packages):
        """nsp_ncas stubbed: each package's file name -> the (index, version) of the AddOnContent
        metadata it holds; returns the stub's undo and the files it was asked for."""
        app = 0x01006A800016E000
        by_name = dict(packages)

        def meta_nca(index, version):
            cnmt = bytearray(0x2C)
            struct.pack_into('<QIB', cnmt, 0, app + 0x1000 + index, version << 16, 0x82)
            struct.pack_into('<QI', cnmt, 0x20, app, 15 << 16)
            pfs0 = partition([(f'AddOnContent_{index:02}.cnmt', bytes(cnmt))], False)

            class Section:
                def read(self, off, size):
                    return pfs0[off:off + size]

            class Meta:
                content_type = 1
                def section(self, i):
                    return Section()
            return Meta()

        seen = []
        def fake_ncas(p, keydir, suffix='.nca'):
            seen.append(os.path.basename(p))
            return [('x.cnmt.nca', meta_nca(*v)) for v in by_name.get(os.path.basename(p), [])]
        real, nca.nsp_ncas = nca.nsp_ncas, fake_ncas
        self.addCleanup(setattr, nca, 'nsp_ncas', real)
        return seen

    def test_aoc_cfg_merge_adds_picked_files(self):
        # the launcher's Settings > DLC: package files picked one by one (an .nsp and an .nsz), added to
        # the list already there; the one already listed keeps its newest version, nothing is dropped
        seen = self.aoc_meta(('joker.nsp', [(7, 1)]), ('hero.nsz', [(8, 0)]), ('notes.txt', [(9, 0)]))
        out = self.dir / 'modules' / 'aoc.cfg'
        out.parent.mkdir()
        out.write_text('# earlier\n3 01006A800016F003 v0 needs application v15\n7 01006A800016F007 v2 needs application v15\n12\n')
        a = self.write('joker.nsp', b'x')
        b = self.write('hero.nsz', b'x')
        nca.aoc_cfg([str(a), str(b)], str(self.dir), str(out), 0x01006A800016E000, merge=True)
        self.assertEqual(sorted(seen), ['hero.nsz', 'joker.nsp'])
        self.assertEqual([l.split()[0] + ' ' + (l.split() + ['', '', ''])[2] for l in out.read_text().splitlines()[1:]],
                         ['3 v0', '7 v2', '8 v0', '12 '])
        self.assertFalse(Path(str(out) + '.tmp').exists())

    def test_aoc_cfg_merge_without_dlc_changes_nothing(self):
        # a file with no DLC of the game in it (the game itself, another game's DLC): the list stays as it was
        self.aoc_meta(('game.nsp', []))
        out = self.dir / 'aoc.cfg'
        out.write_text('# earlier\n3 01006A800016F003 v0 needs application v15\n')
        before = out.read_bytes()
        nca.aoc_cfg([str(self.write('game.nsp', b'x'))], str(self.dir), str(out), 0x01006A800016E000, merge=True)
        self.assertEqual(out.read_bytes(), before)
        with self.assertRaises(SystemExit):   # (a path that is not there: an error, not "no DLC")
            nca.aoc_cfg([str(self.dir / 'gone.nsp')], str(self.dir), str(out), 0x01006A800016E000, merge=True)

    def test_aoc_cfg_names_a_file_it_cannot_read_and_goes_on(self):
        # (0.6.4-rc.4: a package cut short - its ticket past the end - stopped a whole install with a struct.error)
        folder = self.dir / 'dlc'
        folder.mkdir()
        whole = partition([('dd.tik', b't' * 0x300)], False)
        (folder / 'cut.nsp').write_bytes(whole[:-0x300])
        (folder / 'empty.nsp').write_bytes(b'')
        (folder / 'hero.nsp').write_bytes(b'x')
        real = nca.nsp_ncas
        self.aoc_meta(('hero.nsp', [(8, 0)]))
        stub = nca.nsp_ncas
        nca.nsp_ncas = lambda p, *a: (stub if p.endswith('hero.nsp') else real)(p, *a)
        out, said = self.dir / 'aoc.cfg', io.StringIO()
        with contextlib.redirect_stdout(said):
            nca.aoc_cfg(str(folder), str(self.dir), str(out), 0x01006A800016E000)
        self.assertEqual([l.split()[0] for l in out.read_text().splitlines()[1:]], ['8'])
        self.assertRegex(said.getvalue(), r'WARNING: left out .*cut\.nsp: it is incomplete or damaged')
        self.assertRegex(said.getvalue(), r'WARNING: left out .*empty\.nsp: it is empty')
        self.assertNotIn('hero.nsp', said.getvalue())
        before = out.read_bytes()   # (picked in the launcher, and it is the only one: an error with its name)
        with contextlib.redirect_stdout(said), self.assertRaisesRegex(SystemExit, r'cut\.nsp: it is incomplete or damaged'):
            nca.aoc_cfg([str(folder / 'cut.nsp')], str(self.dir), str(out), 0x01006A800016E000, merge=True)
        self.assertEqual(out.read_bytes(), before)

    def test_aoc_cfg_names_a_package_cut_before_its_description(self):
        # (its table is whole, the .cnmt.nca at its end is gone: that is an NCA with no magic, which was passed over in silence)
        whole = partition([('data.nca', b'd' * 0x1000), ('meta.cnmt.nca', b'm' * 0x1000)], False)
        cut, full = self.dir / 'cut.nsp', self.dir / 'full.nsp'
        cut.write_bytes(whole[:-0x1000])
        full.write_bytes(whole)
        self.assertEqual((nca.container_cut(str(cut)), nca.container_cut(str(full))), (True, False))
        out, said = self.dir / 'aoc.cfg', io.StringIO()
        with contextlib.redirect_stdout(said), self.assertRaisesRegex(SystemExit, r'cut\.nsp: it is incomplete'):
            nca.aoc_cfg([str(cut)], str(self.dir), str(out), 0x01006A800016E000, merge=True)
        self.assertRegex(said.getvalue(), r'WARNING: .*cut\.nsp is incomplete')
        said = io.StringIO()
        with contextlib.redirect_stdout(said):   # (whole, but no NCA of ours: as before, nothing said of it)
            nca.aoc_cfg([str(full)], str(self.dir), str(out), 0x01006A800016E000, merge=True)
        self.assertNotIn('WARNING', said.getvalue())

    def test_aoc_cfg_reads_a_package_whose_path_is_over_260_characters(self):
        # (Windows opens such a path only in its \\\\?\\ form: the package was left out, "No such file or directory")
        self.aoc_meta(('hero.nsp', [(8, 0)]))
        top = self.dir / 'dlc'
        deep = os.path.join(nca.long_path(str(top)), *['a folder with a long name ' + 'x' * 60 + str(n) for n in range(4)])
        os.makedirs(deep)
        with open(os.path.join(deep, 'hero.nsp'), 'wb') as f:
            f.write(b'x')
        picked = nca.plain_path(os.path.join(deep, 'hero.nsp'))
        self.assertGreater(len(picked), 300)
        for given in (str(top), [picked]):   # (the folder looked through, and the file picked in the launcher)
            out, said = self.dir / 'aoc.cfg', io.StringIO()
            with contextlib.redirect_stdout(said):
                nca.aoc_cfg(given, str(self.dir), str(out), 0x01006A800016E000)
            self.assertEqual([l.split()[0] for l in out.read_text().splitlines()[1:]], ['8'], said.getvalue())
            self.assertNotIn('WARNING', said.getvalue())

    def test_long_paths_there_and_back(self):
        if os.name == 'nt':
            self.assertEqual(nca.long_path('C:/a/../b'), '\\\\?\\C:\\b')
            self.assertEqual(nca.long_path('\\\\pc\\share\\x'), '\\\\?\\UNC\\pc\\share\\x')
        else:
            self.assertEqual(nca.long_path('/a/b'), '/a/b')
        for path in ('C:\\b\\c', '\\\\pc\\share\\x') if os.name == 'nt' else ('/a/b',):
            self.assertEqual(nca.plain_path(nca.long_path(path)), path)
            self.assertEqual(nca.long_path(nca.long_path(path)), nca.long_path(path))

    def test_aoc_cfg_without_merge_writes_anew(self):
        # the build's first step 7: only what the folder holds
        self.aoc_meta(('hero.nsp', [(8, 0)]))
        out = self.dir / 'aoc.cfg'
        out.write_text('# earlier\n3 01006A800016F003 v0 needs application v15\n')
        folder = self.dir / 'dlc'
        folder.mkdir()
        (folder / 'hero.nsp').write_bytes(b'x')
        nca.aoc_cfg(str(folder), str(self.dir), str(out), 0x01006A800016E000)
        self.assertEqual([l.split()[0] for l in out.read_text().splitlines()[1:]], ['8'])

    def test_decrypted_copy_needs_no_title_key(self):
        # the game from an eShop .nsp: its title key is in the NSP's ticket, which the copy
        # `decrypt` writes leaves behind; step 6 (romfs-cfg) and update.py then read that copy
        keys = self.dir / 'keys'
        keys.mkdir()
        (keys / 'prod.keys').write_text(f'header_key = {HEADER_KEY.hex()}\ntitlekek_00 = {TITLEKEK.hex()}\n')
        payload = os.urandom(0x400)
        path = self.write('game [v0].nsp', partition([('aa.nca', title_key_nca(payload)), ('rights.tik', common_ticket())], False))
        (_name, packaged), = nca.nsp_ncas(path, str(keys))
        self.assertTrue(packaged.has_rights)
        self.assertEqual(packaged.section(0).read(0, len(payload)), payload)   # (with the ticket)
        copy = str(self.dir / 'base.nca')
        nca.decrypt_nca(packaged, copy)
        packaged.f.close()
        plain = nca.Nca(copy, str(keys))   # no title.keys, no ticket
        self.assertTrue(plain.plaintext)
        self.assertEqual(plain.section(0).read(0, len(payload)), payload)
        plain.f.close()
        cfg = self.dir / 'romfs_base.cfg'
        r = subprocess.run([sys.executable, str(ROOT / 'tools/nca.py'), 'romfs-cfg', copy, '--keys', str(keys), '--out', str(cfg)],
                           capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertEqual(cfg.read_text().split('\n')[:2], [os.path.abspath(copy), str(0xC00)])


class RomfsEntriesTests(unittest.TestCase):
    @staticmethod
    def _sec(data):
        return types.SimpleNamespace(index=0, read=lambda off, size: data[off:off + size])

    def test_valid_romfs_tree_with_first_file_at_zero(self):
        none = 0xFFFFFFFF
        # root at 0 -> child sub at 0x18, ffile = 0; sub at 0x18 -> ffile = 0x28
        dirs = (struct.pack('<6I', 0, none, 0x18, 0, none, 0)
                + struct.pack('<6I', 0, none, none, 0x28, none, 3) + b'sub\x00')
        files = (struct.pack('<IIQQII', 0, none, 0, 12, none, 5) + b'a.bin\x00\x00\x00'
                 + struct.pack('<IIQQII', 0x18, none, 16, 4, none, 5) + b'b.bin\x00\x00\x00')
        hdr = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(dirs), 0x50 + len(dirs), 0,
                          0x50 + len(dirs), len(files), 0x200)
        got = list(nca.romfs_entries(self._sec(hdr + dirs + files)))
        self.assertEqual(got, [('a.bin', 0x200, 12), ('sub/b.bin', 0x210, 4)])

    def test_zeroed_romfs_tables_raise_instead_of_looping(self):
        # issue #897: header with hsz=0x50 pointing to zero-filled dirs/files tables looped forever
        hdr = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, 0x18, 0x68, 0, 0x68, 0x20, 0x100)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr + bytes(0x18 + 0x20))))

    def test_file_sibling_cycle_raises(self):
        none = 0xFFFFFFFF
        dirs = struct.pack('<6I', 0, none, none, 0, none, 0)
        files = (struct.pack('<IIQQII', 0, 0x28, 0, 1, none, 5) + b'a.bin\x00\x00\x00'
                 + struct.pack('<IIQQII', 0, 0, 1, 1, none, 5) + b'b.bin\x00\x00\x00')
        hdr = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(dirs), 0x50 + len(dirs), 0,
                          0x50 + len(dirs), len(files), 0x200)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr + dirs + files)))

    def test_directory_cycles_raise(self):
        none = 0xFFFFFFFF
        # child cycle back to root (0)
        dirs_child = struct.pack('<6I', 0, none, 0, none, none, 0)
        hdr = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(dirs_child), 0x50 + len(dirs_child), 0,
                          0x50 + len(dirs_child), 0, 0x200)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr + dirs_child)))

        # sibling cycle between child directories
        dirs_sib = (struct.pack('<6I', 0, none, 0x18, none, none, 0)
                    + struct.pack('<6I', 0, 0x34, none, none, none, 1) + b'a\x00\x00\x00'
                    + struct.pack('<6I', 0, 0x18, none, none, none, 1) + b'b\x00\x00\x00')
        hdr_sib = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(dirs_sib), 0x50 + len(dirs_sib), 0,
                              0x50 + len(dirs_sib), 0, 0x200)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr_sib + dirs_sib)))

    def test_truncated_header_and_tables_raise(self):
        with self.assertRaises(SystemExit) as e:
            list(nca.romfs_entries(self._sec(b'\x50' + bytes(10))))
        self.assertIn('incomplete', str(e.exception))

        hdr = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, 0x40, 0x90, 0, 0x90, 0x20, 0x100)
        with self.assertRaises(SystemExit) as e:
            list(nca.romfs_entries(self._sec(hdr + bytes(0x18))))
        self.assertIn('incomplete', str(e.exception))

        # out-of-bounds directory name length
        bad_name = struct.pack('<6I', 0, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 999)
        hdr2 = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(bad_name), 0x50 + len(bad_name), 0,
                           0x50 + len(bad_name), 0, 0x100)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr2 + bad_name)))

        # directory table smaller than one entry
        hdr3 = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, 8, 0x58, 0, 0x58, 0, 0x100)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr3 + bytes(8))))

        # out-of-bounds file offset
        dirs_bad_file = struct.pack('<6I', 0, 0xFFFFFFFF, 0xFFFFFFFF, 0x100, 0xFFFFFFFF, 0)
        hdr4 = struct.pack('<10Q', 0x50, 0x50, 0, 0x50, len(dirs_bad_file), 0x50 + len(dirs_bad_file), 0,
                           0x50 + len(dirs_bad_file), 0x20, 0x200)
        with self.assertRaises(ValueError):
            list(nca.romfs_entries(self._sec(hdr4 + dirs_bad_file + bytes(0x20))))


if __name__ == '__main__':
    unittest.main()
