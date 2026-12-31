"""tools/gamefiles.py: what a folder of game files holds, with made-up records and empty files."""
from pathlib import Path
import os
import sys
import tempfile
import types
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import gamefiles  # noqa: E402

APP = 0x01006A800016E000
OTHER = 0x0100000000010000


def record(name, kind, app=APP, type='program', container=None, version=None):
    title = app if kind == 'base' else app + 0x800 if kind == 'update' else app + 0x1001
    return {'path': f'D:\\MyDump\\{name}', 'name': name, 'container': container, 'type': type,
            'title_id': f'{title:016X}', 'app': f'{app:016X}', 'kind': kind, 'version': version,
            'romfs': 'plain', 'content_id': None, 'size': 1, 'display_version': None, 'game': None}


class OtherUpdateTests(unittest.TestCase):
    def test_another_games_update_is_named(self):
        """13.0.5 is asked for and the folder has another game's update (0.6.4): said, with its file. Not when the game's own is there too."""
        other = record('u.nca', 'update', 0x0100152000022000, container='someone.nsp')
        said = gamefiles.other_update([record('b.nca', 'base'), other])
        self.assertIn("The update that is there, someone.nsp, is another game's (0100152000022000), not Super Smash Bros. Ultimate's (01006A800016E000).", said)
        self.assertEqual(gamefiles.other_update([record('b.nca', 'base'), record('v.nca', 'update'), other]), '')
        self.assertEqual(gamefiles.other_update([record('b.nca', 'base'), record('c.nca', 'base', 0x0100152000022000)]), '')


class TitleIdTests(unittest.TestCase):
    def test_kinds(self):
        self.assertEqual(gamefiles.kind_of(APP), 'base')
        self.assertEqual(gamefiles.kind_of(APP + 0x800), 'update')
        self.assertEqual(gamefiles.kind_of(0x01006A800016F001), 'dlc')
        self.assertEqual(gamefiles.kind_of(0x01006A800016F063), 'dlc')

    def test_app(self):
        for title in (APP, APP + 0x800, 0x01006A800016F001, 0x01006A800016F063):
            self.assertEqual(gamefiles.app_of(title), APP, hex(title))
        self.assertEqual(gamefiles.app_of(OTHER + 0x800), OTHER)

    def test_version_string(self):
        self.assertEqual(gamefiles.version_string(917504), 'v14')
        self.assertEqual(gamefiles.version_string(0), 'v0')


class PickProgramTests(unittest.TestCase):
    def test_base_alone(self):
        self.assertEqual(gamefiles.pick_program([record('program.nca', 'base'), record('control.nca', 'base', type='control')])['name'], 'program.nca')

    def test_update_over_base(self):
        got = gamefiles.pick_program([record('base.nca', 'base'), record('update.nca', 'update')])
        self.assertEqual(got['name'], 'update.nca')

    def test_newest_of_several_updates(self):
        got = gamefiles.pick_program([record('u12.nca', 'update', version=12 << 16), record('u13.nca', 'update', version=14 << 16),
                                      record('base.nca', 'base')])
        self.assertEqual(got['name'], 'u13.nca')

    def test_13_0_5_of_several_updates(self):
        got = gamefiles.pick_program([record('u13.nca', 'update', version=2031616), record('u14.nca', 'update', version=32 << 16),
                                      record('base.nca', 'base')])
        self.assertEqual(got['name'], 'u13.nca')

    def test_a_dump_with_13_0_5_merged_in_over_an_older_update(self):
        merged = dict(record('merged.nca', 'base'), data_version='13.0.5')
        got = gamefiles.pick_program([merged, record('u12.nca', 'update', version=12 << 16)])
        self.assertEqual(got['name'], 'merged.nca')
        # (an update that is 13.0.5, or that doesn't say, still goes first)
        got = gamefiles.pick_program([merged, record('u13.nca', 'update', version=2031616)])
        self.assertEqual(got['name'], 'u13.nca')
        got = gamefiles.pick_program([merged, record('program.nca', 'update')])
        self.assertEqual(got['name'], 'program.nca')
        older = dict(record('base.nca', 'base'), data_version='11.0.0')
        self.assertEqual(gamefiles.pick_program([older, record('u12.nca', 'update', version=12 << 16)])['name'], 'u12.nca')

    def test_13_0_5_beside_13_0_4_whose_title_version_is_unknown(self):
        # (F17684EE: 13.0.4 and 13.0.5 in the game folder, one package without its title version: 13.0.5 is taken)
        u135 = dict(record('u135.nca', 'update', container='sub\\13.0.5.nsp'), display_version='13.0.5')
        u134 = record('u134.nca', 'update', version=30 << 16)
        self.assertEqual(gamefiles.pick_program([u134, u135, record('base.nca', 'base')])['name'], 'u135.nca')
        u134 = dict(record('u134.nca', 'update'), display_version='13.0.4')
        self.assertEqual(gamefiles.pick_program([u134, u135])['name'], 'u135.nca')
        u135 = record('u135.nca', 'update', version=2031616)
        self.assertEqual(gamefiles.pick_program([u134, u135])['name'], 'u135.nca')
        # a 13.0.5 dump merged into the base beside an old update that only names its version
        merged = dict(record('merged.nca', 'base'), data_version='13.0.5')
        self.assertEqual(gamefiles.pick_program([merged, u134])['name'], 'merged.nca')

    def test_several_updates_without_versions(self):
        with self.assertRaises(gamefiles.Error):
            gamefiles.pick_program([record('a.nca', 'update'), record('b.nca', 'update')])

    def test_the_games_own_among_other_games(self):
        got = gamefiles.pick_program([record('other.nca', 'base', app=OTHER), record('ours.nca', 'base'), record('theirs.nca', 'update', app=OTHER)])
        self.assertEqual(got['name'], 'ours.nca')

    def test_another_game_alone_is_taken(self):
        self.assertEqual(gamefiles.pick_program([record('x.nca', 'base', app=OTHER)])['name'], 'x.nca')

    def test_several_other_games(self):
        with self.assertRaises(gamefiles.Error):
            gamefiles.pick_program([record('x.nca', 'base', app=OTHER), record('y.nca', 'base', app=OTHER + 0x1000000)])

    def test_update_in_a_package(self):
        got = gamefiles.pick_program([record('base.nca', 'base'), record('prog.nca', 'update', container='update.nsp', version=2031616),
                                      record('meta.nca', 'base', type='meta')])
        self.assertEqual((got['name'], got['container']), ('prog.nca', 'update.nsp'))
        self.assertEqual(gamefiles.where(got), 'prog.nca in update.nsp')
        with self.assertRaises(gamefiles.Error):
            gamefiles.pick_program([])

    def test_the_same_program_twice(self):
        loose, packed = record('prog.nca', 'update', version=5), record('prog.nca', 'update', container='u.nsp', version=5)
        self.assertIs(gamefiles.pick_program([packed, loose]), loose)          # one known version: the file of its own
        a, b = dict(loose, content_id='ab' * 16), dict(packed, content_id='ab' * 16, version=None)
        self.assertIs(gamefiles.pick_program([b, a]), a)                      # one content id
        with self.assertRaises(gamefiles.Error):
            gamefiles.pick_program([record('x.nca', 'base'), record('y.nca', 'base')])   # two bases, versions unknown

    def test_base_for_an_update(self):
        contents = [record('base.nca', 'base'), record('update.nca', 'update'), record('other.nca', 'base', app=OTHER)]
        self.assertEqual(gamefiles.base_program(contents, contents[1])['name'], 'base.nca')
        self.assertIsNone(gamefiles.base_program([contents[1], contents[2]], contents[1]))
        packed = record('packed.nca', 'base', container='game.nsp')
        self.assertEqual(gamefiles.base_program([packed, contents[0], contents[1]], contents[1])['name'], 'base.nca')
        self.assertEqual(gamefiles.base_program([packed, contents[1]], contents[1])['name'], 'packed.nca')


class MetadataTests(unittest.TestCase):
    def test_kinds_and_versions_from_the_metadata(self):
        # an update's program and control data carry the game's own title id; only its .cnmt lists them
        prog = dict(record('aa' * 16 + '.nca', 'base', container='update.nsp'), content_id='aa' * 16)
        ctrl = dict(record('bb' * 16 + '.nca', 'base', type='control', container='update.nsp'), content_id='bb' * 16,
                    display_version='13.0.5', game='Super Smash Bros. Ultimate')
        base = dict(record('cc' * 16 + '.nca', 'base'), content_id='cc' * 16)
        base_ctrl = dict(record('dd' * 16 + '.nca', 'base', type='control'), content_id='dd' * 16, display_version='11.0.0')
        renamed = record('program.nca', 'base')
        metas = [(APP + 0x800, 2031616, 0x81, ['aa' * 16, 'bb' * 16]), (APP, 0, 0x80, ['cc' * 16, 'dd' * 16])]
        gamefiles.apply_metadata([prog, ctrl, base, base_ctrl, renamed], metas)
        self.assertEqual((prog['kind'], prog['version'], prog['display_version']), ('update', 2031616, '13.0.5'))
        self.assertEqual(ctrl['kind'], 'update')
        self.assertEqual((base['kind'], base['version'], base['display_version']), ('base', 0, '11.0.0'))
        self.assertEqual((renamed['kind'], renamed['version']), ('base', 0))   # by its title's metadata

    def test_a_patch_is_an_update_without_metadata(self):
        nca = types.SimpleNamespace(content_type=0, title_id=APP, size=1, plaintext=False,
                                    section=lambda fs_type: types.SimpleNamespace(enc_type=4))
        self.assertEqual(gamefiles.describe_nca(nca, 'u.nca', 'u.nca')['kind'], 'update')


class SummaryTests(unittest.TestCase):
    def test_lines(self):
        contents = [record('base.nca', 'base'), record('update.nca', 'update', version=2031616),
                    record('dlc1.nca', 'dlc', type='data'), record('other.nca', 'base', app=OTHER)]
        contents[1]['display_version'] = '13.0.5'
        contents[2]['title_id'] = f'{APP + 0x1002:016X}'
        contents.append(dict(record('dlc2.nca', 'dlc', type='data'), title_id=f'{APP + 0x1003:016X}'))
        lines = gamefiles.summary({'contents': contents, 'unread': ['bad.nca: cut off']})
        text = '\n'.join(lines)
        self.assertIn("the game (base)", text)
        self.assertIn("update: 13.0.5", text)
        self.assertIn('DLC: 2 add-on contents', text)
        self.assertIn('1 other game here, ignored', text)
        self.assertIn('1 file could not be read', text)
        self.assertEqual(gamefiles.summary({'contents': [], 'unread': []}), ['No game files (.nca, .nsp or .xci) found here.'])


class FolderProblemTests(unittest.TestCase):
    RYU = 'C:\\Users\\x\\AppData\\Roaming\\Ryujinx\\bis\\user\\Contents\\registered'
    EDEN = 'C:\\Users\\x\\AppData\\Roaming\\eden\\nand\\user\\Contents\\registered'

    def test_emulator_store(self):
        self.assertEqual(gamefiles.emulator_store(self.RYU), 'ryujinx')
        self.assertEqual(gamefiles.emulator_store(self.EDEN + '\\'), 'yuzu')
        self.assertEqual(gamefiles.emulator_store('C:\\Users\\x\\AppData\\Roaming\\citron\\sdmc\\Nintendo\\Contents\\registered'), 'yuzu')
        self.assertIsNone(gamefiles.emulator_store('D:\\Games\\Smash'))
        self.assertIsNone(gamefiles.emulator_store('C:\\Users\\x\\AppData\\Roaming\\eden\\nand\\system\\Contents\\registered'))

    def test_no_game_files(self):
        got = gamefiles.folder_problem({'folder': self.RYU, 'contents': [], 'unread': []}, None)
        self.assertIn('there are no game files here', got)
        self.assertIn('Ryujinx does not keep games in this folder', got)
        got = gamefiles.folder_problem({'folder': 'D:\\Empty', 'contents': [], 'unread': []}, None)
        self.assertNotIn('Ryujinx', got)
        # files there but unreadable
        got = gamefiles.folder_problem({'folder': 'D:\\X', 'contents': [], 'unread': ['a.nca: key']}, None)
        self.assertEqual(got, 'none of the game files here could be opened: they are damaged, or the keys are too old.')

    def test_dlc_without_the_game(self):
        dlc = [record('dlc1.nca', 'dlc', type='data'), record('dlc2.nca', 'dlc', type='meta')]
        got = gamefiles.folder_problem({'folder': self.EDEN, 'contents': dlc, 'unread': []}, None)
        self.assertIn("this folder has the game's DLC, but not the game itself", got)
        self.assertIn('copied next to it', got)

    def test_update_without_the_game(self):
        update = dict(record('update.nca', 'update', version=2031616), romfs='patch')
        result = {'folder': self.EDEN, 'contents': [update], 'unread': []}
        got = gamefiles.folder_problem(result, gamefiles.pick_program(result['contents']))
        self.assertIn("this folder has the game's update, but not the game itself", got)
        base = record('base.nca', 'base', container='game.xci')
        result = {'folder': self.EDEN, 'contents': [update, base], 'unread': []}
        self.assertIsNone(gamefiles.folder_problem(result, gamefiles.pick_program(result['contents'])))

    def test_a_usable_folder_has_no_problem(self):
        result = {'folder': 'D:\\G', 'contents': [record('base.nca', 'base')], 'unread': []}
        self.assertIsNone(gamefiles.folder_problem(result, result['contents'][0]))

    def test_another_game_alone_is_a_problem(self):
        # (0.6.3) pick_program still takes it (the build tool's own use), the installers' check says it
        other = [record('x.nca', 'base', app=OTHER, container='Other Game [0100000000010000][v0].nsp')]
        result = {'folder': 'D:\\Downloads', 'contents': other, 'unread': []}
        program = gamefiles.pick_program(other)
        got = gamefiles.folder_problem(result, program)
        self.assertIn("another game's files here (0100000000010000)", got)
        self.assertIn('01006A800016E000', got)
        old = os.environ.get('OPENSMASH_OTHER_GAME')
        os.environ['OPENSMASH_OTHER_GAME'] = '1'
        try:
            self.assertIsNone(gamefiles.folder_problem(result, program))
        finally:
            if old is None:
                os.environ.pop('OPENSMASH_OTHER_GAME', None)
            else:
                os.environ['OPENSMASH_OTHER_GAME'] = old
        # beside the game's own files another game changes nothing
        result = {'folder': 'D:\\G', 'contents': other + [record('base.nca', 'base')], 'unread': []}
        self.assertIsNone(gamefiles.folder_problem(result, gamefiles.pick_program(result['contents'])))

    def test_an_incomplete_program_is_a_problem(self):
        cut = dict(record('prog.nca', 'base', container='Smash [01006A800016E000][v0].nsp'), incomplete=True)
        got = gamefiles.folder_problem({'folder': 'D:\\G', 'contents': [cut], 'unread': []}, cut)
        self.assertIn('prog.nca in Smash [01006A800016E000][v0].nsp is incomplete', got)
        update = dict(record('update.nca', 'update', version=2031616), romfs='patch')
        result = {'folder': 'D:\\G', 'contents': [update, cut], 'unread': []}
        got = gamefiles.folder_problem(result, gamefiles.pick_program(result['contents']))
        self.assertIn('prog.nca in Smash [01006A800016E000][v0].nsp is incomplete', got)


class IncompleteTests(unittest.TestCase):
    """describe_nca's "incomplete": the file ends before the NCA its header describes."""
    def _nca(self, base, size, ncz=False):
        nca = types.SimpleNamespace(content_type=3, title_id=APP, size=size, base=base)
        if ncz:
            nca.ncz = True
        return nca

    def test_sizes(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, 'game.nsp')
            with open(p, 'wb') as f:
                f.write(bytes(0x3000))
            self.assertFalse(gamefiles.describe_nca(self._nca(0x1000, 0x2000), p, 'a.nca', 'game.nsp')['incomplete'])
            self.assertTrue(gamefiles.describe_nca(self._nca(0x1000, 0x2001), p, 'a.nca', 'game.nsp')['incomplete'])
            self.assertFalse(gamefiles.describe_nca(self._nca(0x1000, 0x9000, ncz=True), p, 'a.nca', 'game.nsz')['incomplete'])
            self.assertFalse(gamefiles.describe_nca(self._nca(0, 0x10), os.path.join(d, 'gone.nca'), 'gone.nca')['incomplete'])

    def test_nca_py_says_the_file_ends(self):
        import nca
        short = types.SimpleNamespace(index=0, read=lambda off, size: b'')
        with self.assertRaises(SystemExit) as e:
            list(nca.pfs0_entries(short))
        self.assertIn('incomplete', str(e.exception))
        wrong = types.SimpleNamespace(index=0, read=lambda off, size: bytes(range(16)))
        with self.assertRaises(SystemExit) as e:
            list(nca.pfs0_entries(wrong))
        self.assertIn('wrong key?', str(e.exception))

    def test_scan_records_looping_romfs_as_unread(self):
        import struct as st
        with tempfile.TemporaryDirectory(prefix='gamefiles-loop-') as tmp:
            root = Path(tmp)
            (root / 'prod.keys').write_text('header_key = ' + '00' * 32 + '\n')
            start = 0xC00
            romfs = st.pack('<10Q', 0x50, 0x50, 0, 0x50, 0x18, 0x68, 0, 0x68, 0x20, 0x100) + bytes(0x38)
            hdr = bytearray(start)
            hdr[0x200:0x204] = b'NCA3'
            hdr[0x205] = 2   # Control NCA (plaintext)
            st.pack_into('<QQ', hdr, 0x208, start + len(romfs), APP)
            st.pack_into('<II', hdr, 0x240, start // 0x200, (start + len(romfs)) // 0x200)
            fsh = 0x400
            hdr[fsh + 0x02], hdr[fsh + 0x03], hdr[fsh + 0x04] = 0, 3, 1   # RomFS, IVFC, None
            st.pack_into('<QQ', hdr, fsh + 0x18 + 5 * 0x18, 0, len(romfs))
            (root / 'control.nca').write_bytes(bytes(hdr) + romfs)
            result = gamefiles.scan(str(root), str(root))
            self.assertEqual(result['contents'], [])
            self.assertEqual(len(result['unread']), 1)
            self.assertIn('control.nca', result['unread'][0])


class FolderTests(unittest.TestCase):
    def test_list_ncas_files_folders_and_packages(self):
        with tempfile.TemporaryDirectory(prefix='gamefiles-test-') as tmp:
            root = Path(tmp)
            (root / 'a.nca').write_bytes(b'')
            (root / 'B.NCA').write_bytes(b'')
            (root / '0123456789abcdef0123456789abcdef.nca').mkdir()
            (root / '0123456789abcdef0123456789abcdef.nca' / '00').write_bytes(b'')
            (root / 'empty.nca').mkdir()
            (root / 'meta.cnmt.nca').write_bytes(b'')
            (root / 'dlc').mkdir()
            (root / 'dlc' / 'pack.nsp').write_bytes(b'')
            (root / 'dlc' / 'c.nca').write_bytes(b'')
            (root / 'dlc' / 'deeper').mkdir()
            (root / 'dlc' / 'deeper' / 'd.nca').write_bytes(b'')
            (root / 'notes.txt').write_bytes(b'')
            ncas, nsps = gamefiles.list_ncas(str(root))
            names = [n for _p, n in ncas]
            self.assertEqual(sorted(names), ['0123456789abcdef0123456789abcdef.nca', 'B.NCA', 'a.nca', 'c.nca', 'meta.cnmt.nca'])
            self.assertEqual(names[:3], ['0123456789abcdef0123456789abcdef.nca', 'B.NCA', 'a.nca'])   # a folder's own files in name order
            self.assertTrue(ncas[0][0].endswith(os.sep + '00'))
            self.assertEqual([n for _p, n in nsps], ['pack.nsp'])
            ncas0, _ = gamefiles.list_ncas(str(root), depth=0)
            self.assertNotIn('c.nca', [n for _p, n in ncas0])

    def test_describe_nca(self):
        nca = types.SimpleNamespace(content_type=0, title_id=APP + 0x800, size=123, plaintext=False,
                                    section=lambda fs_type: types.SimpleNamespace(enc_type=4))
        rec = gamefiles.describe_nca(nca, r'D:\x\0123456789abcdef0123456789abcdef.nca\00', '0123456789abcdef0123456789abcdef.nca')
        self.assertEqual((rec['type'], rec['kind'], rec['romfs'], rec['content_id']), ('program', 'update', 'patch', '0123456789abcdef0123456789abcdef'))
        plain = types.SimpleNamespace(content_type=0, title_id=APP, size=5, plaintext=True, section=lambda fs_type: types.SimpleNamespace(enc_type=3))
        rec = gamefiles.describe_nca(plain, r'D:\MyDump\program.nca', 'program.nca')
        self.assertEqual((rec['kind'], rec['romfs'], rec['content_id']), ('base', 'plain', None))
        control = types.SimpleNamespace(content_type=2, title_id=APP, size=5, plaintext=False, section=lambda fs_type: None)
        self.assertEqual(gamefiles.describe_nca(control, 'c', 'c.nca')['type'], 'control')

    def test_an_nsz_is_read_in_place_without_converting(self):
        # (the installers' check: making an .nsz plain took minutes and the window sat on "Checking...")
        import struct as st
        import nca as nca_mod
        def pfs0(entries):
            strings = b''.join(n.encode() + b'\0' for n, _ in entries)
            strings += b'\0' * ((-(16 + 24 * len(entries) + len(strings))) % 0x20)
            table, at, off = b'', 0, 0
            for n, data in entries:
                table += st.pack('<QQII', at, len(data), off, 0)
                at += len(data); off += len(n) + 1
            return st.pack('<4sIII', b'PFS0', len(entries), len(strings), 0) + table + strings + b''.join(d for _, d in entries)
        opened = []
        class FakeNca:
            def __init__(self, path, keys, offset=0, title_keys=None):
                opened.append(offset)
                self.content_type, self.title_id, self.size, self.plaintext = 0, APP, 10, False
                self.f = open(path, 'rb')
            def section(self, fs_type):
                return types.SimpleNamespace(enc_type=3)
        with tempfile.TemporaryDirectory(prefix='gamefiles-nsz-') as tmp:
            pkg = os.path.join(tmp, 'Game.nsz')
            with open(pkg, 'wb') as f:
                f.write(pfs0([('0123456789abcdef0123456789abcdef.ncz', b'x' * 64), ('t.tik', b'')]))
            ncas, nsps = gamefiles.list_ncas(tmp, convert_nsz=False)
            self.assertEqual(nsps, [(pkg, 'Game.nsz')])   # (itself: no plain copy made)
            saved = (nca_mod.Nca, nca_mod.nsp_title_keys, gamefiles.data_arc_version)
            nca_mod.Nca, nca_mod.nsp_title_keys = FakeNca, lambda path: {}
            gamefiles.data_arc_version = lambda sec: self.fail('a compressed body must not be read')
            try:
                result = gamefiles.scan(tmp, tmp, convert_nsz=False)
            finally:
                nca_mod.Nca, nca_mod.nsp_title_keys, gamefiles.data_arc_version = saved
            self.assertEqual(result['unread'], [])
            [rec] = result['contents']
            self.assertEqual((rec['type'], rec['name'], rec['container'], rec['data_version']),
                             ('program', '0123456789abcdef0123456789abcdef.nca', 'Game.nsz', None))


if __name__ == '__main__':
    unittest.main()
