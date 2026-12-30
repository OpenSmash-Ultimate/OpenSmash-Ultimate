from pathlib import Path
import io
import os
import platform
import runpy
import shutil
import subprocess
import sys
import tempfile
import types
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
BUILD = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_reference')
sys.path.insert(0, str(ROOT / 'tests'))
import test_arc_table as arc_table  # noqa: E402  (made-up data.arc's)
pick_program, jobs_for_ram, romfs_cfg_ok = BUILD['pick_program'], BUILD['jobs_for_ram'], BUILD['romfs_cfg_ok']
Failed = BUILD['Failed']
FONT_FILES = BUILD['FONT_FILES']
PROGRAM, META, CONTROL = 0, 1, 2
BASE, UPDATE = 0x01006A800016E000, 0x01006A800016E800
MAIN_13 = '21450C647B8C5940ED5B68218EA128FD3C5D597D'   # (13.0.5's main module; 11.0.0's below)
MAIN_11 = '4A3F8ED7DCCE3AD4541A3A2F7622B5B57FC8A55C'


def write_main(path, build_id):
    """A stand-in for dump/exefs/main: just the NSO header the build id is read from."""
    head = bytearray(0x100)
    head[:4] = b'NSO0'
    head[0x40:0x40 + len(build_id) // 2] = bytes.fromhex(build_id)
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    Path(path).write_bytes(head)


class PickProgramTests(unittest.TestCase):
    def test_the_one_program(self):
        ncas = [('meta.cnmt.nca', META, BASE), ('program.nca', PROGRAM, BASE), ('control.nca', CONTROL, BASE)]
        self.assertEqual(pick_program(ncas), 'program.nca')

    def test_of_two_the_update(self):
        ncas = [('base.nca', PROGRAM, BASE), ('update.nca', PROGRAM, UPDATE), ('control.nca', CONTROL, UPDATE)]
        self.assertEqual(pick_program(ncas), 'update.nca')

    def test_no_program(self):
        with self.assertRaises(Failed):
            pick_program([('meta.cnmt.nca', META, BASE), ('control.nca', CONTROL, BASE)])
        with self.assertRaises(Failed):
            pick_program([])

    def test_ambiguous(self):
        with self.assertRaises(Failed):
            pick_program([('a.nca', PROGRAM, BASE), ('b.nca', PROGRAM, BASE)])
        with self.assertRaises(Failed):
            pick_program([('a.nca', PROGRAM, UPDATE), ('b.nca', PROGRAM, UPDATE)])


class LogEncodingTests(unittest.TestCase):
    def test_a_name_the_code_page_cannot_write_does_not_stop_the_build(self):
        # (BFDDE6B5: UnicodeEncodeError in log() on a cp1252 pipe, a DLC file's name)
        raw = io.BytesIO()
        out = io.TextIOWrapper(raw, encoding='cp1252', errors='strict', newline='\n')
        with mock.patch.object(sys, 'stdout', out):
            BUILD['log']('dlc\\a\x84b š 中.nsp')
            BUILD['log']('plain')
        out.flush()
        self.assertEqual(raw.getvalue().decode('cp1252'), 'dlc\\a?b š ?.nsp\nplain\n')


class GameSourceTests(unittest.TestCase):
    def test_same_game(self):
        same_game, describe = BUILD['same_game'], BUILD['describe_identity']
        identity = BUILD['game_identity']
        update = {'app': '01006A800016E000', 'kind': 'update', 'version': 2031616}
        base = {'app': '01006A800016E000', 'kind': 'base', 'version': 0}
        self.assertEqual(identity(update), '01006A800016E000 update 2031616')
        self.assertEqual(identity(dict(base, version=None)), '01006A800016E000 base -')
        self.assertTrue(same_game(identity(update), identity(update)))
        self.assertFalse(same_game(identity(base), identity(update)))              # 11.0.0 folder, 13.0.5 files
        self.assertFalse(same_game(identity(update), identity(dict(update, version=1966080))))
        self.assertTrue(same_game(identity(base), identity(dict(base, version=None))))   # unknown: not held against it
        self.assertEqual(describe(identity(update)), "the game's update (title version v31)")
        self.assertEqual(describe(identity(update), '13.0.5'), "13.0.5 (the game's update)")
        self.assertEqual(describe('01006A800016E000 base -'), 'the game')
        # an update's title version decides, not the name it gives itself (0.6.5: "set up from 13.0.2, but now has 13.0.2")
        self.assertEqual(describe(identity(update), '13.0.2'), "13.0.5 (the game's update)")
        self.assertEqual(describe('01006A800016E000 update 1835008', '13.0.2'), "13.0.2 (the game's update)")


class BuildStepsTests(unittest.TestCase):
    """build() from the folders to the fighters, with what reads game files stubbed: which tools it
    runs, and with what."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='build-steps-test-')
        self.addCleanup(self.temp.cleanup)
        top = Path(self.temp.name)
        self.game, keys, firmware = top / 'game', top / 'keys', top / 'firmware'
        for d in (self.game, keys, firmware):
            d.mkdir()
        dump = top / 'port' / 'dump'
        exefs = dump / 'exefs'
        exefs.mkdir(parents=True)
        (dump / 'modules').mkdir()
        for n in ('main.npdm', 'rtld', 'sdk', 'subsdk0'):   # (the program is copied out already: 13.0.5's)
            (exefs / n).write_bytes(b'')
        write_main(exefs / 'main', MAIN_13)
        self.top, self.exefs = top, exefs
        self.program = {'path': str(self.game / 'update.nsp'), 'name': 'prog.nca', 'container': 'update.nsp',
                        'app': '01006A800016E000', 'kind': 'update', 'version': 2031616, 'title_id': '01006A800016E000'}
        self.contents = [self.program]
        self.calls = []
        self.logged = []
        # (the module's own globals, which build() reads: run_path returns a copy of them)
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_steps')['build'].__globals__
        self.check_game_data = self.ns['check_game_data']
        self.cfg = dump / 'modules' / 'romfs.cfg'
        folders = {'game': str(self.game), 'keys': str(keys), 'firmware': str(firmware)}
        self.ns.update(
            ROOT=str(top / 'port'), DUMP=str(dump), EXEFS=str(exefs), FONTS=str(dump / 'fonts'), MODULES=str(dump / 'modules'),
            SAVED=str(dump / 'build_folders.txt'), SOURCE=str(dump / 'game_source.txt'), EXE=str(top / 'port' / 'build' / 'ssbu.exe'),
            log=lambda msg='': self.logged.append(msg), check_tools=lambda **_kw: None, install_packages=lambda: None,
            ask_folder=lambda key, given, saved: folders[key],
            find_program=lambda game, keys, quick=False: (self.program['path'], BASE, self.program, {'contents': self.contents}),
            romfs_cfg_ok=lambda cfg: True, missing_fonts=lambda folder: [], check_same_game=lambda rec: None,
            check_game_data=lambda cfg, game: None,
            run=lambda args, failure, by_code=None: self.calls.append([str(a) for a in args]))
        self.args = types.SimpleNamespace(game=str(self.game), keys=str(keys), firmware=str(firmware), jobs=None,
                                          prepare_only=True)

    def aoc_call(self):
        calls = [c for c in self.calls if 'aoc-cfg' in c]
        return calls[0] if calls else None

    def test_dlc_next_to_the_game(self):
        # an emulator's folder, or loose DLC .nsp files: no dlc folder (this raised KeyError: 1)
        self.contents.append({'kind': 'dlc', 'app': '01006A800016E000'})
        self.ns['build'](self.args)
        call = self.aoc_call()
        self.assertEqual(call[call.index('aoc-cfg') + 1], str(self.game))
        self.assertEqual(call[call.index('--app') + 1], '01006A800016E000')
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))   # and on to the fighters

    # ---- the update's file is gone from the game folder (0.6.4's setup report 0CB30B71)
    BASE_ONLY = {'path': 'base.xci', 'name': 'base.nca', 'container': 'base.xci', 'app': '01006A800016E000', 'kind': 'base',
                 'version': 0, 'display_version': '1.0.0', 'title_id': '01006A800016E000', 'data_version': None}

    def launcher_update(self, now, romfs=True):
        """The launcher's build after an update (--no-input), in a folder set up from the 13.0.5 update; now: what the game folder holds."""
        before = {k: self.ns[k] for k in ('check_same_game', 'NO_INPUT', 'aoc_done', 'find_program', 'romfs_cfg_ok', 'FOLDERS')}
        self.addCleanup(self.ns.update, before)
        Path(self.ns['SOURCE']).write_text('01006A800016E000 update 2031616\n13.0.5\tupdate.nsp\tprog.nca\n', encoding='utf-8')
        real = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_steps')['check_same_game']
        real.__globals__.update(SOURCE=self.ns['SOURCE'])
        asked = []
        self.ns.update(check_same_game=real, NO_INPUT=True, aoc_done=lambda: True, romfs_cfg_ok=lambda cfg: romfs,
                       FOLDERS=dict(self.ns['FOLDERS'], keys=(*self.ns['FOLDERS']['keys'][:2], lambda d: None)),
                       write_romfs_cfg=lambda *_a: asked.append('romfs'),
                       find_program=lambda game, keys, quick=False: (now['path'], BASE, now, {'contents': [now]}))
        real.__globals__['Failed'] = self.ns['Failed']
        self.ns['build'](self.args)
        return asked

    def test_another_game_in_the_folder_is_named(self):
        """0.6.5: "the game folder now has 1.0.0 (the game)", and it was another game's 1.0.0."""
        real = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_steps')['check_same_game']
        real.__globals__.update(SOURCE=str(self.top / 'source.txt'))
        (self.top / 'source.txt').write_text('01006A800016E000 update 2031616\n13.0.5\tupdate.nsp\tprog.nca\n', encoding='utf-8')
        with self.assertRaises(real.__globals__['Failed']) as said:
            real(dict(self.BASE_ONLY, app='0100D9F01D474000', container='Another Game.xci'))
        self.assertIn('another game (base.nca in Another Game.xci), not Super Smash Bros. Ultimate', str(said.exception))

    def test_update_deleted_after_the_set_up_is_not_needed(self):
        self.assertEqual(self.launcher_update(self.BASE_ONLY), [])
        said = '\n'.join(self.logged)
        self.assertIn("the game files are not read again (the game's 13.0.5 update is not in", said)
        self.assertIsNone(self.aoc_call())   # (nothing of that folder is used)
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))   # and on to the fighters

    def test_whole_game_folder_is_read_as_before(self):
        self.launcher_update(dict(self.program, display_version='13.0.5'))
        self.assertNotIn('are not read again', '\n'.join(self.logged))

    OLDER = dict(app='01006A800016E000', kind='update', version=1835008, display_version='13.0.2', path='u.nsp', name='u.nca', container='u.nsp',
                 title_id='01006A800016E000')
    MERGED = dict(BASE_ONLY, version=2031616, display_version='13.0.5', data_version='13.0.5')   # (a base with the update merged in)

    def test_another_copy_is_not_needed_once_all_is_set_up(self):
        """0.6.5: the folder is whole and only its program is to be built again, and the update stopped at every opening because the game folder had
        another update in it. Nothing of it is read, so nothing is mixed."""
        for other, said in ((self.OLDER, "now has 13.0.2 (the game's update), another copy"), (self.MERGED, 'now has 13.0.5 (the game), another copy')):
            with self.subTest(said):
                self.logged.clear()
                self.args.game, self.args.keys = str(self.game), str(self.top / 'keys')   # (build() took them back the first time)
                self.assertEqual(self.launcher_update(other), [])
                self.assertIn(said, '\n'.join(self.logged))
                self.assertIsNone(self.aoc_call())

    def test_another_copy_of_the_game_is_still_refused(self):
        with self.assertRaises(self.ns['Failed']) as e:   # (its data would be mixed with the program of the first)
            self.launcher_update(self.MERGED, romfs=False)
        self.assertIn("was set up from 13.0.5 (the game's update), but the game folder now has 13.0.5 (the game) to", str(e.exception))
        self.assertIn('set up the other one in a new OpenSmash folder', str(e.exception))

    def test_an_older_update_is_named_with_the_one_that_is_needed(self):
        with self.assertRaises(self.ns['Failed']) as e:
            self.launcher_update(self.OLDER, romfs=False)
        self.assertIn("now has 13.0.2 (the game's update), and OpenSmash needs 13.0.5. Put the 13.0.5 update (.nsp) in that folder", str(e.exception))
        self.assertNotIn('in a new', str(e.exception))

    def test_damaged_data_asks_for_the_update_not_for_a_new_folder(self):
        with self.assertRaises(self.ns['Failed']) as e:
            self.launcher_update(self.BASE_ONLY, romfs=False)
        self.assertIn('Put the 13.0.5 update (.nsp) back in that folder', str(e.exception))
        self.assertNotIn('set up the other one in a new', str(e.exception))

    def test_data_still_checked_that_cannot_be_read_is_checked_first(self):
        # (a merged base whose bad block is data.arc's own header: its version reads wrong until the block is found)
        (self.top / 'port' / 'dump' / 'modules').mkdir(parents=True, exist_ok=True)
        told = []
        check = types.SimpleNamespace(start=lambda: told.append('start'), finish=lambda: told.append('finish'))

        def version(cfg, game):
            told.append('read')
            if 'finish' not in told:
                raise self.ns['Failed']('another version')
        self.ns.update(write_romfs_cfg=lambda *a: check, romfs_cfg_ok=lambda cfg: False, check_game_data=version)
        self.ns['build'](self.args)
        self.assertEqual(told, ['read', 'start', 'finish', 'read'])   # (and not a second time at the build)
        told.clear()
        self.ns.update(write_romfs_cfg=lambda *a: None)   # (nothing left to check: a real other version stops it)
        with self.assertRaises(self.ns['Failed']):
            self.ns['build'](self.args)

    def test_no_shaders_beside_the_link_while_blocks_are_searched_for(self):
        early, merged = self.ns['shaders_early'], types.SimpleNamespace(merged=lambda: True)
        self.assertTrue(early(16, None))
        self.assertTrue(early(16, types.SimpleNamespace(merged=lambda: False)))
        self.assertFalse(early(16, merged))
        self.assertFalse(early(8, None))
        self.assertFalse(early(None, None))

    def test_compiler_downloaded_while_the_game_files_are_prepared(self):
        # no compiler: step 1 hands back the download, started once the packages are in (step 2),
        # running through the game-file steps, waited for at step 9 (also with --prepare-only)
        download = types.SimpleNamespace(start=lambda: self.calls.append(['compiler start']),
                                         finish=lambda: self.calls.append(['compiler finish']))
        self.ns.update(check_tools=lambda **_kw: download, install_packages=lambda: self.calls.append(['packages']))
        self.ns['build'](self.args)
        order = [' '.join(c) for c in self.calls]
        start, finish = order.index('compiler start'), order.index('compiler finish')
        self.assertEqual(order.index('packages'), start - 1)
        self.assertTrue(any('arc.py' in c for c in order[start + 1:finish]))   # the fighters (step 8) in between
        self.assertEqual(finish, len(order) - 1)

    def test_dlc_folder(self):
        (self.game / 'dlc').mkdir()
        self.ns['build'](self.args)
        call = self.aoc_call()
        self.assertEqual(call[call.index('aoc-cfg') + 1], str(self.game / 'dlc'))
        self.assertNotIn('--merge', call)   # (the first time: the list as the folder has it)

    def test_dlc_added_after_the_first_build(self):
        # aoc.cfg made before; DLC added to the game folder since: with the game folder named, it is read again,
        # added to the list (--merge): DLC the launcher's Settings > DLC added from another folder stays
        aoc = self.top / 'port' / 'dump' / 'modules' / 'aoc.cfg'
        aoc.write_text('# earlier DLC\n')
        (self.game / 'dlc').mkdir()
        self.ns['build'](self.args)
        call = self.aoc_call()
        self.assertEqual(call[call.index('aoc-cfg') + 1], str(self.game / 'dlc'))
        self.assertIn('--merge', call)
        # no game folder named: as before, already done
        self.calls.clear()
        self.args.game = None
        self.ns['build'](self.args)
        self.assertIsNone(self.aoc_call())

    def test_hand_made_aoc_cfg_stays(self):
        # an aoc.cfg made by hand from another folder, and a game folder without DLC: it is kept
        aoc = self.top / 'port' / 'dump' / 'modules' / 'aoc.cfg'
        aoc.write_text('# by hand\n')
        self.ns['build'](self.args)
        self.assertIsNone(self.aoc_call())
        self.assertEqual(aoc.read_text(), '# by hand\n')
        self.assertFalse((self.top / 'port' / 'dump' / 'modules' / 'aoc.none').exists())

    def test_no_dlc(self):
        self.contents.append({'kind': 'dlc', 'app': '0100000000010000'})   # another game's
        self.ns['build'](self.args)
        self.assertIsNone(self.aoc_call())
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))

    def game_data(self, parts):
        """romfs.cfg (step 6's, done) reading a RomFS that holds this data.arc (tests/test_arc_table.py)."""
        image = Path(self.temp.name) / 'romfs.bin'
        image.write_bytes(arc_table.romfs(arc_table.flat(parts)))
        self.cfg.write_text(f'{image}\n0\n')
        self.ns['check_game_data'] = self.check_game_data

    def test_an_early_release_stops_at_step_6(self):
        self.game_data(arc_table.EARLY[('uncompressed', 'v1')])
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        text = str(e.exception)
        self.assertIn("OpenSmash needs version 13.0.5 of the game, and the game data connected in step 6 is an early "
                      "release's", text)
        self.assertIn(f"Put the game's 13.0.5 update (an .nsp file) in {self.game}, next to the game.", text)
        self.assertNotIn('romfs.bin', text)
        steps = [m.strip() for m in self.logged if m.lstrip().startswith('[')]
        self.assertTrue(steps[-1].startswith('[6/9]'), steps[-1])
        self.assertEqual(self.calls, [])   # (no DLC, no fighters)

    def test_another_version_stops_at_step_6(self):
        parts = arc_table.readable_arc(version=0x0B0000)   # (11.0.0's data.arc)
        self.game_data(parts)
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('the game data connected in step 6 is version 11.0.0', str(e.exception))
        self.assertEqual(self.calls, [])

    def test_13_0_5_goes_on(self):
        self.game_data(arc_table.readable_arc())
        self.ns['write_version'] = lambda: None
        self.ns['build'](self.args)
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))
        self.assertIn('  game data version 13.0.5', self.logged)

    def test_unreadable_game_data(self):
        self.game_data({0: bytes(0x38)})   # (no data.arc as the game's begins)
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('damaged or incomplete', str(e.exception))

    def test_told_by_the_scan_before_decrypting(self):
        self.ns['romfs_cfg_ok'] = lambda cfg: False   # (step 6 to do)
        self.program.update(kind='base', romfs='encrypted', data_version='', display_version='1.0.0')
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('this is the game at 1.0.0 without its 13.0.5 update', str(e.exception))
        self.assertFalse(any('decrypt' in c for c in self.calls))

    # ---- the program's version (step 4), and a folder set up from another version before

    def extracted(self, build_id):
        """extract_exefs, as if it copied out a program whose main module has this build id."""
        def extract(rec, keys):
            self.exefs.mkdir(parents=True, exist_ok=True)
            for n in ('main.npdm', 'rtld', 'sdk', 'subsdk0'):
                (self.exefs / n).write_bytes(b'')
            write_main(self.exefs / 'main', build_id)
            (self.top / 'port' / 'dump' / 'game_source.txt').write_text('01006A800016E000 base 0\n\t\t\n')
            self.calls.append(['extract'])
        return extract

    def old_folder(self):
        """This folder as one set up from 11.0.0 left it: what the game files made, and the player's own."""
        port = self.top / 'port'
        write_main(self.exefs / 'main', MAIN_11)
        files = {'dump/modules/romfs.cfg': 'x', 'dump/modules/aoc.cfg': 'x', 'dump/modules/main.reloc.bin': 'x',
                 'dump/modules/romfs_patch.bin': 'x', 'dump/modules/update-01006a800016e000.nca': 'x',
                 'dump/modules/base-01006a800016e000.nca': 'base', 'dump/nro/bases.txt': 'x', 'dump/game_source.txt': 'x',
                 'version.txt': '11.0.0\n', 'module_bases.txt': 'x', 'build/ssbu.exe': 'x', 'build/main/g0000.c': 'c',
                 'save/user/save_data/system_data.bin': 'save', 'dump/fonts/a.bfttf': 'font',
                 'dump/shadercache/v1_ps_a.dxbc': 'shader', 'display.ini': 'mine', 'v13.0.5/save/x.bin': 'tree save'}
        for name, text in files.items():
            (port / name).parent.mkdir(parents=True, exist_ok=True)
            (port / name).write_text(text)
        return port

    def test_a_fresh_program_of_another_version_is_refused(self):
        for n in os.listdir(self.exefs):
            os.remove(self.exefs / n)
        self.ns['extract_exefs'] = self.extracted(MAIN_11)
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        text = str(e.exception)
        self.assertIn('OpenSmash needs version 13.0.5 of the game, and the program in prog.nca in update.nsp is '
                      'version 11.0.0', text)
        self.assertFalse(self.exefs.exists())   # (the folder is not left set up from it)
        self.assertFalse((self.top / 'port' / 'dump' / 'game_source.txt').exists())

    def test_a_fresh_program_of_13_0_5_goes_on(self):
        for n in os.listdir(self.exefs):
            os.remove(self.exefs / n)
        self.ns['extract_exefs'] = self.extracted(MAIN_13)
        self.ns['build'](self.args)
        self.assertEqual(self.calls[0], ['extract'])
        self.assertTrue(any(m.startswith('  game version 13.0.5 (main module 21450C647B8C5940)') for m in self.logged))

    def test_an_old_folder_is_set_up_again(self):
        port = self.old_folder()
        self.assertFalse(self.ns['prepared']())
        self.ns['extract_exefs'] = self.extracted(MAIN_13)
        self.ns['write_romfs_cfg'] = lambda game, keys, the_program: self.calls.append(['romfs'])
        self.args.game = None   # (not named: asked, as the folders' answers are there)
        self.ns['build'](self.args)
        shown = '\n'.join(self.logged)
        self.assertIn('This folder was set up from version 11.0.0 of the game. OpenSmash needs 13.0.5 now: setting it '
                      f'up again from {self.game}. Your save, settings and prepared shaders stay.', shown)
        self.assertIn(f"v13.0.5{os.sep} is not used any more", shown)
        self.assertEqual([c[0] for c in self.calls[:2]], ['extract', 'romfs'])
        for gone in ('dump/modules/romfs.cfg', 'dump/modules/aoc.cfg', 'dump/modules/main.reloc.bin',
                     'dump/modules/romfs_patch.bin', 'dump/modules/update-01006a800016e000.nca', 'dump/nro',
                     'version.txt', 'module_bases.txt', 'build/ssbu.exe'):
            self.assertFalse((port / gone).exists(), gone)
        for kept in ('dump/modules/base-01006a800016e000.nca', 'build/main/g0000.c', 'save/user/save_data/system_data.bin',
                     'dump/fonts/a.bfttf', 'dump/shadercache/v1_ps_a.dxbc', 'display.ini', 'v13.0.5/save/x.bin'):
            self.assertTrue((port / kept).exists(), kept)

    def test_an_old_folder_is_left_as_it_is_while_the_game_runs(self):
        port = self.old_folder()
        before = sorted(str(p) for p in port.rglob('*'))
        self.ns['in_use'] = lambda path: True
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('close it, then run this again', str(e.exception))
        self.assertEqual(sorted(str(p) for p in port.rglob('*')), before)

    def test_an_old_folder_with_unlabelled_files_is_checked_first(self):
        """Renamed files (no metadata): the program is copied out on the side and looked at before
        anything is cleared."""
        port = self.old_folder()
        self.program.update(version=None)
        probe = self.top / 'port' / 'dump' / 'exefs.probe'
        for build_id, refused in (('1234567890ABCDEF1234567890ABCDEF12345678', True), (MAIN_13, False)):
            def run(args, failure, by_code=None, build_id=build_id):
                self.calls.append([str(a) for a in args])
                if 'exefs.probe' in ' '.join(map(str, args)):
                    write_main(probe / 'main', build_id)
            self.ns['run'] = run
            self.ns['extract_exefs'] = self.extracted(MAIN_13)
            self.ns['write_romfs_cfg'] = lambda game, keys, the_program: None
            before = sorted(str(p) for p in port.rglob('*'))
            if refused:
                with self.assertRaises(self.ns['Failed']) as e:
                    self.ns['build'](self.args)
                self.assertIn('the program in prog.nca in update.nsp is another version', str(e.exception))
                self.assertEqual(sorted(str(p) for p in port.rglob('*')), before)   # (nothing cleared)
            else:
                self.ns['build'](self.args)
                self.assertFalse((port / 'dump' / 'modules' / 'romfs_patch.bin').exists())   # (set up again)
            self.assertFalse(probe.exists())

    def test_a_program_labelled_13_0_5_that_is_not(self):
        for n in os.listdir(self.exefs):
            os.remove(self.exefs / n)
        self.ns['extract_exefs'] = self.extracted('1234567890ABCDEF1234567890ABCDEF12345678')
        with self.assertRaises(self.ns['Failed']) as e:   # (the metadata says v31; the program isn't 13.0.5's)
            self.ns['build'](self.args)
        self.assertIn('the program in prog.nca in update.nsp is another version', str(e.exception))

    def test_an_old_folder_without_13_0_5_is_left_as_it_is(self):
        port = self.old_folder()
        self.program.update(kind='base', version=0, data_version='11.0.0', romfs='plain')
        before = sorted(str(p) for p in port.rglob('*'))
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('This OpenSmash folder was set up from version 11.0.0 of the game. OpenSmash needs version '
                      '13.0.5, and this is the game at 11.0.0 without its 13.0.5 update: put that update (.nsp) in '
                      'this folder.', str(e.exception))
        self.assertEqual(sorted(str(p) for p in port.rglob('*')), before)   # (nothing cleared)
        self.assertEqual(self.calls, [])

    # ---- the fonts (step 5): the firmware's, the game folder's, or without a firmware the open ones

    def fonts_for_real(self, open_fonts=FONT_FILES):
        """The font step as it is (missing_fonts not stood in for), with made-up open fonts in the
        port's third_party/fonts_open and extract_fonts standing in for reading the firmware."""
        self.ns['missing_fonts'] = BUILD['missing_fonts']
        self.open_dir = self.top / 'port' / 'third_party' / 'fonts_open'
        self.open_dir.mkdir(parents=True)
        for n in open_fonts:
            (self.open_dir / n.replace('.bfttf', '.ttf')).write_bytes(b'open-font-fixture')
        self.ns['OPEN_FONTS'] = str(self.open_dir)
        self.fonts, self.marker = self.top / 'port' / 'dump' / 'fonts', self.top / 'port' / 'dump' / 'fonts.none'
        self.extracted_from = []

        def extract(firmware, keys, fonts=FONT_FILES):
            self.extracted_from.append(firmware)
            self.fonts.mkdir(parents=True, exist_ok=True)
            for n in fonts:
                (self.fonts / n).write_bytes(b'firmware-font-fixture')
        self.ns['extract_fonts'] = extract
        self.asked = []
        folders = {'game': str(self.game), 'keys': str(self.top / 'keys'), 'firmware': str(self.top / 'firmware')}
        self.ns['ask_folder'] = lambda key, given, saved: self.asked.append(key) or folders[key]
        return folders

    def test_no_firmware_the_open_fonts(self):
        # --no-firmware: the firmware is not asked for, nothing goes into dump/fonts, and the log says what it means
        self.fonts_for_real()
        self.args.firmware = ''
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['game', 'keys'])
        self.assertEqual(self.extracted_from, [])
        self.assertFalse(self.fonts.exists())
        self.assertTrue(self.marker.is_file())
        shown = '\n'.join(self.logged)
        self.assertIn(f"  no firmware: the game uses the open fonts of third_party{os.sep}fonts_open in place of your console's", shown)
        self.assertIn("Chinese, Japanese and Korean text and most symbols are missing; the button icons come from yuzu's icon "
                      "font. Fights are not affected.", shown)
        self.assertIn("For your console's own fonts, give your firmware's folder", shown)
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))   # (and on to the fighters)
        self.assertTrue(self.ns['fonts_done']())
        # the next run asks for no firmware, and says so
        self.args.firmware = None
        self.logged.clear()
        self.asked.clear()
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['game', 'keys'])
        self.assertIn('  already done: no firmware, so the game uses the open fonts of third_party' + os.sep + 'fonts_open',
                      self.logged)
        self.assertFalse(self.fonts.exists())

    def test_no_firmware_answered(self):
        # asked, and none given (Enter on [none]): the open fonts; only the game needed the keys
        self.fonts_for_real()
        self.args.firmware = None
        self.ns['ask_folder'] = lambda key, given, saved: self.asked.append(key) or (None if key == 'firmware' else str(self.top))
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['game', 'keys', 'firmware'])
        self.assertEqual(self.extracted_from, [])
        self.assertTrue(self.marker.is_file())
        self.assertFalse(self.fonts.exists())

    def test_update_build_with_the_game_files_gone(self):
        # (0.5.7: BuildAfterUpdate stopped on "There is no prod.keys in ..." or "no Program NCA" though dump\ was complete)
        (self.top / 'port' / 'dump' / 'modules' / 'aoc.none').write_text('')
        self.ns['NO_INPUT'] = True
        asked = []
        self.ns['ask_folder'] = lambda key, given, saved: asked.append(key) or given

        def no_program(game, keys, quick=False):
            raise self.ns['Failed']('Looked for the game\'s program among the 0 game files in X: there is no Program NCA among them.')
        for keys_there, find in ((False, self.ns['find_program']), (True, no_program)):
            asked.clear()
            self.logged.clear()
            self.args.game, self.args.keys = str(self.game), str(self.top / 'keys')
            (self.top / 'keys' / 'prod.keys').unlink(missing_ok=True)
            if keys_there:
                (self.top / 'keys' / 'prod.keys').write_text('')
            self.ns['find_program'] = find
            self.ns['build'](self.args)
            self.assertEqual(asked, [], (keys_there, self.logged))
            self.assertTrue(any('the game files are not read again' in m for m in self.logged), self.logged)
            self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))
        # the game files readable: read for DLC as before, scanned once
        scans = []
        self.ns['find_program'] = lambda game, keys, quick=False: scans.append(game) or (self.program['path'], BASE, self.program, {'contents': self.contents})
        self.args.game, self.args.keys = str(self.game), str(self.top / 'keys')
        self.ns['build'](self.args)
        self.assertEqual(asked, ['game', 'keys'])
        self.assertEqual(scans, [str(self.game)])
        # not set up yet (no program copied out): the folders are needed, and asked for as before
        asked.clear()
        (self.exefs / 'sdk').unlink()
        self.ns['extract_exefs'] = lambda rec, keys: (self.exefs / 'sdk').write_bytes(b'')
        self.ns['check_program'] = lambda rec, game: None
        self.ns['find_program'] = no_program
        with self.assertRaises(self.ns['Failed']):
            self.ns['build'](self.args)
        self.assertEqual(asked, ['game', 'keys'])

    def test_no_game_and_no_firmware_no_keys(self):
        # the game files read already, the fonts not: without a firmware the keys are not needed either
        self.fonts_for_real()
        self.args.game = None
        (self.top / 'port' / 'dump' / 'modules' / 'aoc.none').write_text('')
        self.ns['ask_folder'] = lambda key, given, saved: self.asked.append(key) or None
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['firmware'])
        self.assertIn('  none needed: the steps that read them are done', self.logged)
        self.assertTrue(self.marker.is_file())

    def test_firmware_fonts_as_before(self):
        folders = self.fonts_for_real()
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['game', 'keys', 'firmware'])
        self.assertEqual(self.extracted_from, [folders['firmware']])
        self.assertEqual(sorted(os.listdir(self.fonts)), sorted(FONT_FILES))
        self.assertFalse(self.marker.exists())
        self.assertFalse(any('open fonts' in m for m in self.logged))

    def test_firmware_given_after_the_open_fonts(self):
        # set up without one first; --firmware later takes the firmware's fonts, and the open ones are not used
        folders = self.fonts_for_real()
        self.marker.write_text('no firmware\n')
        self.args.firmware = folders['firmware']
        self.ns['build'](self.args)
        self.assertEqual(self.extracted_from, [folders['firmware']])
        self.assertEqual(sorted(os.listdir(self.fonts)), sorted(FONT_FILES))
        self.assertFalse(self.marker.exists())

    def test_firmware_without_the_fonts_falls_back(self):
        # a firmware folder whose fonts can't be read (most often newer than the keys) no longer stops the
        # build: a warning says why, the open fonts stand in, and a later run with the firmware tries again
        folders = self.fonts_for_real()
        self.ns['extract_fonts'] = lambda firmware, keys: self.extracted_from.append(firmware)
        self.ns['build'](self.args)
        shown = '\n'.join(self.logged)
        self.assertIn(f"WARNING: these fonts were not in {folders['firmware']}: nintendo_udsg-r_std_003.bfttf", shown)
        self.assertIn('Most often the firmware is newer than your keys', shown)
        self.assertIn("no firmware: the game uses the open fonts of third_party", shown)
        self.assertTrue(self.marker.is_file())
        self.assertTrue(self.ns['fonts_done']())
        self.assertTrue(any('arc.py' in ' '.join(c) for c in self.calls))   # (and on to the fighters)
        # the keys fixed, the firmware given again: its fonts, and the open ones no longer
        self.ns['extract_fonts'] = lambda firmware, keys, fonts=FONT_FILES: (
            self.fonts.mkdir(parents=True, exist_ok=True), [(self.fonts / n).write_bytes(b'f') for n in fonts])
        self.args.firmware = folders['firmware']
        self.ns['build'](self.args)
        self.assertEqual(sorted(os.listdir(self.fonts)), sorted(FONT_FILES))
        self.assertFalse(self.marker.exists())

    def test_game_folder_fonts_as_before(self):
        self.fonts_for_real()
        (self.game / 'fonts').mkdir()
        for n in FONT_FILES:
            (self.game / 'fonts' / n).write_bytes(b'game-folder-font')
        self.marker.write_text('no firmware\n')   # (even after the open fonts: the game folder's come first)
        self.ns['build'](self.args)
        self.assertEqual(self.asked, ['game', 'keys'])
        self.assertEqual((self.fonts / FONT_FILES[0]).read_bytes(), b'game-folder-font')
        self.assertFalse(self.marker.exists())

    def test_no_firmware_and_no_open_fonts_stops(self):
        self.fonts_for_real(open_fonts=FONT_FILES[:-1])
        self.args.firmware = ''
        with self.assertRaises(self.ns['Failed']) as e:
            self.ns['build'](self.args)
        self.assertIn('the game uses the open fonts of third_party' + os.sep + 'fonts_open, and these of them are not there: '
                      'nintendo_ext_003.ttf', str(e.exception))
        self.assertFalse(self.marker.exists())
        self.assertEqual(self.calls, [])   # (no game data step, no fighters)

    def test_prepared_without_firmware(self):
        # the installers ask for the game files again unless this says the steps are done
        self.fonts_for_real()
        (self.top / 'port' / 'dump' / 'modules' / 'aoc.none').write_text('')
        self.assertFalse(self.ns['prepared']())
        self.marker.write_text('no firmware\n')
        self.assertTrue(self.ns['prepared']())

    def test_romfs_bin_on_windows_without_fonts(self):
        # Configure-Game-Data.ps1 is given the fonts only when there are some: without, it sets up the data alone
        self.fonts_for_real()
        self.ns.update(LINUX=False, MACOS=False)
        (self.game / 'romfs.bin').write_bytes(b'romfs')
        self.ns['write_romfs_cfg'](str(self.game), None, None)
        self.assertNotIn('-FontsDirectory', self.calls[-1])
        self.assertIn('Configure-Game-Data.ps1', ' '.join(self.calls[-1]))
        self.fonts.mkdir()
        for n in FONT_FILES:
            (self.fonts / n).write_bytes(b'firmware-font-fixture')
        self.ns['write_romfs_cfg'](str(self.game), None, None)
        self.assertEqual(self.calls[-1][self.calls[-1].index('-FontsDirectory') + 1], str(self.fonts))


class FirmwareQuestionTests(unittest.TestCase):
    """Step 3's firmware question: optional, "none" for none."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='firmware-question-test-')
        self.addCleanup(self.temp.cleanup)
        self.top = Path(self.temp.name)
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_firmware')['build'].__globals__
        self.ns.update(SAVED=str(self.top / 'build_folders.txt'), log=lambda msg='': None)
        self.ns['can_ask'] = lambda: True   # (a terminal: these tests type the answers)
        self.firmware = self.top / 'My Firmware'
        self.firmware.mkdir()
        (self.firmware / 'a.nca').write_bytes(b'')

    def answer(self, typed, saved=None, given=None):
        saved = dict(saved or {}, hinted=True)
        answers = iter(typed)

        def typing(prompt):
            self.prompts.append(prompt)
            text = next(answers)
            if text is EOFError:
                raise EOFError
            return text
        self.prompts = []
        with mock.patch('builtins.input', typing):
            return self.ns['ask_folder']('firmware', given, saved)

    def test_optional(self):
        self.assertIsNone(self.answer(['']))   # (Enter: the default, none)
        self.assertIn('optional', self.prompts[0])
        self.assertTrue(self.prompts[0].endswith('[none]: '))
        self.assertIsNone(self.answer([EOFError]))   # (nobody to answer)
        self.assertIsNone(self.answer(['None']))
        self.assertFalse((self.top / 'build_folders.txt').exists())   # (nothing to remember)
        self.assertEqual(self.answer([str(self.firmware)]), str(self.firmware))
        self.assertIn('firmware=' + str(self.firmware), (self.top / 'build_folders.txt').read_text())
        # last time's folder is the default; none is still an answer
        self.assertEqual(self.answer([''], saved={'firmware': str(self.firmware)}), str(self.firmware))
        self.assertIsNone(self.answer(['none'], saved={'firmware': str(self.firmware)}))

    def test_a_folder_without_nca_files(self):
        empty = self.top / 'empty'
        empty.mkdir()
        self.assertEqual(self.answer([str(empty), str(self.firmware)]), str(self.firmware))   # (asked again)
        self.assertIsNone(self.answer([], given=str(empty)))   # (given: optional, so none - it does not stop the build)
        self.assertIsNone(self.answer([], given=str(self.top / 'gone')))

    def test_no_firmware_argument(self):
        # (build() tells "not given" (None, asked) from --no-firmware ("") and a folder)
        given = []
        self.ns['build'] = given.append
        for argv, firmware in (([], None), (['--no-firmware'], ''), (['--firmware', 'F'], 'F')):
            # (patch.dict: main() applies "Save disk space", on by default since 0.6.4, to os.environ - not left for the next tests)
            with mock.patch.object(sys, 'argv', ['build_game.py', *argv]), mock.patch.dict(os.environ):
                self.assertEqual(self.ns['main'](), 0)
            self.assertEqual(given[-1].firmware, firmware)


class UnattendedFolderTests(unittest.TestCase):
    """Nobody to answer (the launcher's build, --no-input, no terminal): never input(), which waited forever at
    "Press Enter to keep the folder in [brackets]"; last time's folders are used, and one missing stops the build."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='unattended-folder-test-')
        self.addCleanup(self.temp.cleanup)
        self.top = Path(self.temp.name)
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_unattended')['build'].__globals__
        self.ns.update(SAVED=str(self.top / 'build_folders.txt'), log=lambda msg='': None)
        self.game = self.top / 'My Dump'
        self.game.mkdir()

    def ask(self, key, saved, given=None):
        def never(prompt=''):
            raise AssertionError('input() called with nobody to answer: ' + prompt)
        with mock.patch('builtins.input', never):
            return self.ns['ask_folder'](key, given, dict(saved))

    def test_no_input_flag(self):
        self.ns['NO_INPUT'] = True
        self.assertFalse(self.ns['can_ask']())
        self.assertEqual(self.ask('game', {'game': str(self.game)}), str(self.game))   # (last time's folder)
        with self.assertRaises(self.ns['Failed']) as stop:   # (none saved: stops, naming the folder and the way out)
            self.ask('keys', {})
        self.assertIn('Folder with your keys', str(stop.exception))
        self.assertIn('start OpenSmash again and choose the folder', str(stop.exception))
        self.assertIsNone(self.ask('firmware', {}))   # (optional: none, the open fonts)
        self.ns['FOLDERS'] = dict(self.ns['FOLDERS'], game=(self.ns['FOLDERS']['game'][0], str(self.game), self.ns['FOLDERS']['game'][2]))
        self.assertEqual(self.ask('game', {}), str(self.game))   # (nothing saved, the default is a folder: as Enter takes it)
        self.assertEqual(self.ask('game', {}, given=str(self.game)), str(self.game))   # (a folder given still works)
        gone = str(self.top / 'gone')
        with self.assertRaises(self.ns['Failed']) as stop:   # (last time's folder is not there any more)
            self.ask('game', {'game': gone})
        self.assertIn('start OpenSmash again and choose the folder', str(stop.exception))   # (the launcher asks: need_folder)
        self.assertNotIn('Nobody can answer', str(stop.exception))

    def test_the_launcher_is_told_which_folder(self):
        # (0.5.7's update builds: the build names the folder it stops for, and the launcher asks for it)
        self.ns['NO_INPUT'] = True
        for saved, key in (({}, 'keys'), ({'game': str(self.top / 'gone')}, 'game')):
            with mock.patch('sys.stdout', new_callable=io.StringIO) as out, self.assertRaises(self.ns['Failed']):
                self.ask(key, saved)
            self.assertIn(f'__OPENSMASH_NEED_FOLDER__ {key}\n', out.getvalue())
        launcher = (ROOT / 'OpenSmash.Launcher/LauncherForm.cs').read_text(encoding='utf-8')
        self.assertIn('__OPENSMASH_NEED_FOLDER__ (game|keys)', launcher)
        installer = (ROOT / 'tools/install_opensmash.ps1').read_text(encoding='utf-8')
        start = installer.index('function Get-UpdateBuildAnswers')
        self.assertIn('if ($Keys) { $folders.Keys = $Keys }', installer[start:start + 1500])

    def test_no_terminal(self):
        # (no --no-input, but stdin is not a terminal (a pipe, as the launcher's), or there is none at all)
        for stdin in (None, io.StringIO('')):
            with mock.patch.object(sys, 'stdin', stdin):
                self.assertFalse(self.ns['can_ask']())
                with self.assertRaises(self.ns['Failed']):
                    self.ask('game', {})

    def test_what_windows_blocks_is_said_with_its_file(self):
        def refused(_args):
            error = OSError(22, 'Una directiva de Control de aplicaciones bloqueó este archivo', str(ROOT / 'build' / 'checks' / 'check.exe'))
            error.winerror = 4551
            raise error
        said = []
        self.ns.update(build=refused, log=lambda text='': said.append(text))
        with mock.patch.object(sys, 'argv', ['build_game.py', '--no-input']), mock.patch.dict(os.environ), mock.patch('sys.stderr', new_callable=io.StringIO) as trace:
            self.assertEqual(self.ns['main'](), 1)
        self.assertIn("ERROR: Windows' application control blocked " + os.path.join('build', 'checks', 'check.exe') + ' (WinError 4551)', said[-1])
        self.assertIn('Traceback', trace.getvalue())   # (for the report)

    def test_flag_parsed_and_passed_by_the_launcher_build(self):
        given = []
        self.ns['build'] = given.append
        with mock.patch.object(sys, 'argv', ['build_game.py', '--no-input']), mock.patch.dict(os.environ):
            self.assertEqual(self.ns['main'](), 0)
        self.assertTrue(self.ns['NO_INPUT'])
        script = (ROOT / 'tools/rebuild-all.ps1').read_text(encoding='utf-8')
        self.assertIn('"--no-input"', script)
        launcher = (ROOT / 'OpenSmash.Launcher/LauncherForm.cs').read_text(encoding='utf-8')
        start = launcher.index('void StartMaintenanceBuild()')
        self.assertIn('RedirectStandardInput = true', launcher[start:start + 3000])

    @unittest.skipUnless(os.name == 'nt', 'Windows only')
    def test_only_the_game_with_the_launcher_open(self):
        # (Settings > Update > Rebuild OpenSmash: the launcher that asks is this folder's OpenSmash.exe and stays open)
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'tools').mkdir()
            for name in ('rebuild-all.ps1', 'find_python.ps1'):
                shutil.copy(ROOT / 'tools' / name, root / 'tools')
            (root / 'tools/build_game.py').write_text("print('GAME BUILT')", encoding='utf-8')
            (root / 'tools/build_launcher.ps1').write_text("Write-Output 'LAUNCHER BUILT'", encoding='utf-8')
            shutil.copy(Path(os.environ['SystemRoot'], 'System32', 'PING.EXE'), root / 'OpenSmash.exe')
            launcher = subprocess.Popen([str(root / 'OpenSmash.exe'), '-n', '120', '127.0.0.1'], stdout=subprocess.DEVNULL)
            try:
                run = lambda *more: subprocess.run(
                    ['powershell.exe', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(root / 'tools/rebuild-all.ps1'), *more],
                    capture_output=True, text=True, timeout=100)
                only, whole = run('-GameOnly'), run()
            finally:
                launcher.kill()
                launcher.wait()
        self.assertEqual(only.returncode, 0, only.stdout + only.stderr)
        self.assertIn('GAME BUILT', only.stdout)
        self.assertNotIn('LAUNCHER BUILT', only.stdout)
        self.assertNotEqual(whole.returncode, 0, whole.stdout)   # (run by hand, it still asks to close the launcher)


class CompilerDownloadTests(unittest.TestCase):
    """Step 1 with no working compiler (Windows): the build gets one without Visual Studio (a made-up
    msvc_deps here: no downloads)."""

    def setUp(self):
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_compiler')['build'].__globals__
        self.logged = []
        self.deps = types.ModuleType('msvc_deps')
        self.deps.Failed = type('Failed', (Exception,), {})
        self.deps.log = print
        self.deps.answer, self.deps.result, self.deps.removed = (True, {'license': 'https://x/license'}), 0, False
        self.deps.accepted = []
        self.deps.agree = lambda accept=False: self.deps.accepted.append(accept) or self.deps.answer
        self.deps.remove = lambda: setattr(self.deps, 'removed', True)
        self.deps.MSVC_DIR, self.deps.record = 'deps/msvc', None
        self.deps.read_record = lambda folder: self.deps.record

        def install(agreed):
            self.deps.log('  deps\\llvm: LLVM 23.1.3, 326 files, 226 MB')
            self.deps.log('    LLVM: 50% of 276 MB')
            if isinstance(self.deps.result, Exception):
                raise self.deps.result
            return self.deps.result
        self.deps.install = install
        self.problems = []
        self.ns.update(LINUX=False, MACOS=False, log=lambda msg='': self.logged.append(msg),
                       windows_compiler_problem=lambda cc: self.problems.pop(0) if self.problems else None)
        patcher = mock.patch.dict(sys.modules, {'msvc_deps': self.deps})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_check_only_says_so(self):
        self.problems = ['No compiler (clang-cl.exe) was found.']
        with self.assertRaisesRegex(self.ns['Failed'], 'No compiler'):
            self.ns['check_tools'](fetch=False)   # (--check: the installer decides what to get)
        self.assertIsNone(self.ns['check_tools'](fetch=False))   # a compiler that works: nothing to do

    def test_broken_compiler_set_up_again_without_asking_the_terms_again(self):
        # (F2B74FAB: a launcher's build removed deps\llvm and deps\msvc, then waited on the terms nobody saw, and stopped)
        self.problems = ['clang-cl.exe could not build a test program.']
        import cc
        self.deps.record = {'license_accepted': '2026-12-01T10:00:00'}
        with mock.patch.object(cc, 'WINSYSROOT', 'deps/msvc'):
            self.assertIsNotNone(self.ns['check_tools']())
        self.assertTrue(self.deps.removed)
        self.assertEqual(self.deps.accepted, [True])
        self.deps.record, self.deps.accepted = None, []
        self.problems = ['No compiler (clang-cl.exe) was found.']
        with mock.patch.object(cc, 'WINSYSROOT', None):
            self.ns['check_tools']()
        self.assertEqual(self.deps.accepted, [False])   # (never set up here: asked, as before)

    def test_soft_check_after_a_release_update(self):
        # (F2B74FAB: install_opensmash.ps1's Test-SoftCompilerCheck sets SSBU_COMPILER_CHECK_SOFT=1 after a release's
        # update whose check failed: the build warns and goes on, nothing downloaded; with SSBU_CLANG it still stops)
        self.problems = ['clang-cl.exe could not build a test program.']
        with mock.patch.dict(os.environ, {'SSBU_COMPILER_CHECK_SOFT': '1'}):
            os.environ.pop('SSBU_CLANG', None)
            self.assertIsNone(self.ns['check_tools']())
            self.assertTrue(any('compiler check failed; going on' in m for m in self.logged))
            self.assertEqual(self.deps.accepted, [])
            self.problems = ['clang-cl.exe could not build a test program.']
            os.environ['SSBU_CLANG'] = 'C:\\x\\clang-cl.exe'
            with self.assertRaisesRegex(self.ns['Failed'], 'could not build'):
                self.ns['check_tools']()

    def update_with_an_old_compiler(self, compiles, accept=False, asks='', download=0, version=(10, 'clang version 10.0.0')):
        """build_with_newer after the soft check, with a made-up recomp.py that stops before its first compile as
        cc.want_newer does: (its runs' exit codes, the error or None)"""
        import cc
        codes, error = [], None

        def recomp(args, **kw):
            codes.append(cc.COMPILER_OLD if compiles and os.environ.get('SSBU_COMPILER_OLD') == '1' else 0)
            return subprocess.CompletedProcess(args, codes[-1])
        self.deps.result = download
        env = {'SSBU_COMPILER_CHECK_SOFT': '1', 'OPENSMASH_ASKS_LICENSE': asks}
        self.ns['NO_INPUT'] = True
        with mock.patch.dict(os.environ, env), mock.patch.object(cc, 'clang_version', lambda clang: version), \
                mock.patch.object(cc, 'WINSYSROOT', None), \
                mock.patch('importlib.reload', lambda module: module), mock.patch.object(subprocess, 'run', recomp), \
                mock.patch('sys.stdout', new_callable=io.StringIO) as out:
            for name in ('SSBU_CLANG', 'SSBU_COMPILER_OLD'):
                os.environ.pop(name, None)
            self.problems = ['The compiler on this PC is too old: clang version 10.0.0.']
            self.assertIsNone(self.ns['check_tools']())
            self.assertEqual(os.environ.get('SSBU_COMPILER_OLD'), '1')
            try:
                self.ns['build_with_newer']((['recomp'], 'the build failed', {}), accept)
            except self.ns['Failed'] as e:
                error = str(e)
        self.said = out.getvalue() + '\n'.join(self.logged)
        return codes, error

    def test_an_update_with_an_old_compiler(self):
        import cc
        old = cc.COMPILER_OLD
        self.assertEqual(self.update_with_an_old_compiler(False, accept=True), ([0], None))   # (compiles nothing)
        self.assertEqual(self.deps.accepted, [])   # (so nothing was asked or downloaded)
        self.assertNotIn('WARNING', self.said)
        self.assertEqual(self.update_with_an_old_compiler(True, accept=True), ([old, 0], None))
        self.assertEqual(self.deps.accepted, [True])
        self.assertNotIn('WARNING', self.said)
        for kw in ({'accept': True, 'download': 1}, {'accept': True, 'download': OSError('no network')}, {}, {'asks': '0'}):
            self.logged.clear()
            self.assertEqual(self.update_with_an_old_compiler(True, **kw), ([old, 0], None), kw)   # (it goes on, with the warning)
            for word in ('WARNING', 'clang version 10.0.0', 'ARCropolis'):
                self.assertIn(word, self.said, kw)

    def test_a_compiler_that_disappears_is_got_again_once(self):
        """(0.6.4, WinError 2 at the game's first file: an antivirus had taken clang-cl.exe away, and the text blamed the PC's memory)"""
        import again
        import cc

        def build(ends, download=0, env=None):
            left, runs = list(ends), []
            self.deps.result, self.deps.accepted[:] = download, []
            self.deps.record, self.problems = {'license_accepted': '2026-12-30'}, []
            with mock.patch.dict(os.environ, env or {}), mock.patch('importlib.reload', lambda module: module), \
                    mock.patch.object(cc, 'clang_version', lambda clang: (None, '')), \
                    mock.patch.object(subprocess, 'run', lambda args, **kw: runs.append(1) or subprocess.CompletedProcess(args, left.pop(0))):
                try:
                    self.ns['build_with_newer']((['recomp'], 'the build failed', {}), False)
                except self.ns['Failed'] as e:
                    return len(runs), len(self.deps.accepted), str(e)
            return len(runs), len(self.deps.accepted), None
        gone, name = again.GONE, 'An antivirus blocked deps\\llvm\\bin\\clang-cl.exe ('
        self.assertEqual(build([gone, 0]), (2, 1, None))
        for ends, kw, count in (([gone, gone], {}, (2, 1)), ([gone], {'download': OSError('no network')}, (1, 1)),
                                ([gone], {'env': {'SSBU_CLANG': 'C:\\x\\clang-cl.exe'}}, (1, 0))):
            runs, asked, error = build(ends, **kw)
            self.assertEqual((runs, asked), count, kw)
            self.assertIn(name, error)
            self.assertNotIn('memory', error)

    def test_a_compiler_that_is_not_ours_and_crashes_is_replaced_once(self):
        """(0.6.5: Swift's clang on the PATH) and a link that stopped at what could be removed is done again, twice at most"""
        import cc

        def build(ends, download=0):
            left, runs = list(ends), []
            self.deps.result, self.deps.accepted[:] = download, []
            self.deps.record, self.problems = {'license_accepted': '2026-12-30'}, []
            with mock.patch.dict(os.environ), mock.patch('importlib.reload', lambda module: module), \
                    mock.patch.object(cc, 'clang_version', lambda clang: (21, 'clang version 21.1.6')), \
                    mock.patch.object(subprocess, 'run', lambda args, **kw: runs.append(1) or subprocess.CompletedProcess(args, left.pop(0))):
                os.environ.pop('SSBU_CLANG', None)
                try:
                    self.ns['build_with_newer']((['recomp'], 'the build failed', {cc.LINK_FAILED: 'the linker stopped'}), False)
                except self.ns['Failed'] as e:
                    return len(runs), len(self.deps.accepted), str(e)
            return len(runs), len(self.deps.accepted), None
        crash, link = cc.COMPILER_CRASHED, cc.LINK_AGAIN
        self.assertEqual(build([crash, 0]), (2, 1, None))
        self.assertEqual(build([crash, crash])[:2], (2, 1))
        runs, asked, error = build([crash], OSError('no network'))
        self.assertEqual((runs, asked), (1, 1))
        self.assertIn("OpenSmash's own could not be downloaded", error)
        self.assertEqual(build([link, 0]), (2, 0, None))
        self.assertEqual(build([link, link, 0]), (3, 0, None))
        self.assertEqual(build([link, link, link]), (3, 0, 'the linker stopped'))
        self.assertEqual(build([crash, link, 0]), (3, 1, None))

    def test_an_update_with_a_broken_visual_studio(self):
        """(0.6.4: its Windows SDK gone, the check failed, the build went on, and every file of the game's C failed)"""
        import cc
        old = cc.COMPILER_OLD
        for version in ((19, 'clang version 19.1.5'), (None, '')):   # (the second: no compiler there at all)
            self.deps.accepted.clear()
            self.assertEqual(self.update_with_an_old_compiler(False, accept=True, version=version), ([0], None))
            self.assertEqual(self.deps.accepted, [])
            self.assertEqual(self.update_with_an_old_compiler(True, accept=True, version=version), ([old, 0], None))
            self.assertEqual(self.deps.accepted, [True])
            codes, error = self.update_with_an_old_compiler(True, accept=True, download=OSError('no network'), version=version)
            self.assertEqual(codes, [old])
            self.assertIn('does not work', error)

    def test_the_launcher_asks_for_the_license(self):
        import cc
        codes, error = self.update_with_an_old_compiler(True, asks='1')
        self.assertEqual(codes, [cc.COMPILER_OLD])
        self.assertIn("Microsoft's license terms", error)
        self.assertIn('__OPENSMASH_NEED_LICENSE__\n', self.said)
        launcher = (ROOT / 'OpenSmash.Launcher/LauncherForm.cs').read_text(encoding='utf-8')
        self.assertIn('__OPENSMASH_NEED_LICENSE__', launcher)
        self.assertIn('"OPENSMASH_ASKS_LICENSE", "1"', launcher)
        setup = (ROOT / 'OpenSmash.Launcher/InstallerForm.cs').read_text(encoding='utf-8')
        question = "The compiler needs Microsoft's C runtime and the Windows SDK (about 570 MB)."
        self.assertTrue(question in launcher and question in setup)

    def test_nothing_is_removed_before_a_newer_compiler(self):
        """cc.want_newer: ends the program only with SSBU_COMPILER_OLD=1"""
        import cc
        with mock.patch.dict(os.environ, {'SSBU_COMPILER_OLD': '1'}), mock.patch('sys.stdout', new_callable=io.StringIO):
            with self.assertRaises(SystemExit) as stop:
                cc.want_newer()
        self.assertEqual(stop.exception.code, cc.COMPILER_OLD)
        with mock.patch.dict(os.environ):
            os.environ.pop('SSBU_COMPILER_OLD', None)
            self.assertIsNone(cc.want_newer())

    def test_downloaded(self):
        self.problems = ['No compiler (clang-cl.exe) was found.']
        import cc
        with mock.patch.object(cc, 'WINSYSROOT', None):   # (this PC's own choice aside: no deps\msvc)
            download = self.ns['check_tools']()
        self.assertIsNotNone(download)
        self.assertFalse(self.deps.removed)
        self.assertTrue(any('about 570 MB' in m for m in self.logged))
        download.start()
        download.finish()
        shown = '\n'.join(self.logged)
        self.assertIn('deps\\llvm: LLVM 23.1.3', shown)
        self.assertNotIn('50% of', shown)   # (progress only while it is waited for)
        self.assertIs(self.deps.log, print)   # its own log again

    def test_broken_deps_set_up_afresh(self):
        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop('SSBU_CLANG', None)
            self.problems = ['the test program does not run.']
            with mock.patch.object(self.ns['CompilerDownload'], 'ask', classmethod(lambda cls, broken=False, accept=False: broken)):
                import cc
                with mock.patch.object(cc, 'WINSYSROOT', 'C:\\x\\deps\\msvc'):
                    self.assertIs(self.ns['check_tools'](), True)   # (asked with broken=True)

    def test_declined_or_offline(self):
        self.deps.answer = (False, {'license': 'https://x/license'})
        with self.assertRaisesRegex(self.ns['Failed'], "Microsoft's license terms were not accepted"):
            self.ns['CompilerDownload'].ask()

        def offline(accept=False):
            raise self.deps.Failed("Microsoft's Visual Studio channel list could not be read: no network.")
        self.deps.agree = offline
        with self.assertRaisesRegex(self.ns['Failed'], 'Check the internet connection'):
            self.ns['CompilerDownload'].ask()

    def test_download_failed(self):
        # (the reason as it is: a tester was told "could not be downloaded" of a compiler that was there whole and that
        # Windows refused to put in its place)
        for result, said in ((1, 'set up: see above. '), (OSError('disk full'), 'set up: disk full. '),
                             (PermissionError('Windows refused putting deps\\llvm in place for 30 s.'), r'set up: Windows refused putting deps.llvm in place for 30 s\. ')):
            self.deps.result = result
            download = self.ns['CompilerDownload'].ask()
            download.start()
            with self.assertRaisesRegex(self.ns['CompilerFailed'], 'The compiler could not be ' + said):
                download.finish()
            self.assertIs(self.deps.log, print)

    def test_broken_deps_that_cannot_be_removed(self):
        # (row 3951 of the testers' reports: a traceback; now the installer's other ways come next)
        def refused():
            raise PermissionError('Windows refused deleting msvc for 30 s.')
        self.deps.remove = refused
        with self.assertRaisesRegex(self.ns['CompilerFailed'], 'could not be removed to set it up again: Windows refused deleting msvc'):
            self.ns['CompilerDownload'].ask(broken=True)

    def test_ssbu_clang_is_not_replaced(self):
        self.problems = ['SSBU_CLANG\'s compiler could not build a test program.']
        with mock.patch.dict(os.environ, {'SSBU_CLANG': 'C:\\mine\\clang-cl.exe'}):
            with self.assertRaisesRegex(self.ns['Failed'], 'could not build'):
                self.ns['check_tools']()


class OldCompilerTests(unittest.TestCase):
    """windows_compiler_problem with a clang older than cc.MIN_CLANG (a tester's LLVM in Program Files knew neither
    __builtin_roundeven nor /MAP:): refused before anything is compiled, so check_tools gets one of ours."""
    def problem(self, said, env=None):
        import cc
        ran = []

        def run(args, **kw):
            ran.append(args)
            if '--version' in args:
                return subprocess.CompletedProcess(args, 0, said, '')
            return subprocess.CompletedProcess(args, 1, '', 'made up: not compiled')
        with mock.patch.object(subprocess, 'run', run), mock.patch.object(cc, 'CLANG', sys.executable), \
                mock.patch.dict(os.environ, env or {}):
            if not env:
                os.environ.pop('SSBU_CLANG', None)
            return BUILD['windows_compiler_problem'](cc), ran

    def test_versions(self):
        for said, old in (('clang version 10.0.0\nTarget: x86_64-pc-windows-msvc\n', True), ('clang version 16.0.6\n', True),
                          ('clang version 17.0.1\n', False), ('clang version 23.1.3 (https://github.com/llvm/llvm-project 1234)\n', False),
                          ('clang version 9.0.1 (tags/RELEASE_901/final)\n', True), ('something else\n', False)):
            problem, ran = self.problem(said)
            self.assertEqual('too old' in problem, old, said)
            self.assertEqual(len(ran), 1 if old else 2, said)   # (an old one: nothing compiled)
        self.assertIn('clang version 10.0.0', self.problem('clang version 10.0.0\n')[0])
        self.assertIn('SSBU_CLANG', self.problem('clang version 10.0.0\n', {'SSBU_CLANG': 'C:\\mine\\clang-cl.exe'})[0])


class RunTests(unittest.TestCase):
    def test_a_failed_link_does_not_blame_the_memory(self):
        """run(): the text for the exit code that has one of its own, else the general one"""
        ns = dict(BUILD, log=lambda *a: None)
        run = types.FunctionType(BUILD['run'].__code__, ns, 'run', BUILD['run'].__defaults__)
        for code, said in ((29, 'the linker'), (1, 'fewer jobs')):
            with mock.patch.object(subprocess, 'run', lambda args, **kw: subprocess.CompletedProcess(args, code)):
                with self.assertRaisesRegex(BUILD['Failed'], said):
                    run(['x'], 'fewer jobs', {29: 'the linker'})


class MarkerTests(unittest.TestCase):
    def test_python_version_markers(self):
        marker_applies = BUILD['marker_applies']
        here = sys.version_info[:2]
        self.assertEqual(marker_applies('python_version < "3.14"'), here < (3, 14))
        self.assertEqual(marker_applies(' python_version >= "3.14" '), here >= (3, 14))
        self.assertTrue(marker_applies('python_version >= "3.10"'))
        self.assertFalse(marker_applies('python_version < "3.0"'))
        self.assertFalse(marker_applies('python_version >= "3.10" and python_version < "3.1"'))
        self.assertTrue(marker_applies('platform_system == "Linux"'))   # (unknown clauses are taken as holding)


class JobsTests(unittest.TestCase):
    def test_by_installed_ram(self):
        for gb, jobs in ((4, 4), (8, 4), (12, 4), (15.9, 4), (16, 8), (24, 8), (32, 16), (64, 16)):
            self.assertEqual(jobs_for_ram(gb), jobs, gb)


class RomfsCfgTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='build-game-test-')
        self.addCleanup(self.temp.cleanup)
        self.folder = Path(self.temp.name)
        self.image = self.folder / 'romfs.bin'
        self.image.write_bytes(b'image')
        self.cfg = self.folder / 'romfs.cfg'

    def test_plain(self):
        self.assertFalse(romfs_cfg_ok(self.cfg))
        self.cfg.write_text(f'{self.image}\n0\n')
        self.assertTrue(romfs_cfg_ok(self.cfg))
        self.image.unlink()
        self.assertFalse(romfs_cfg_ok(self.cfg))

    def test_layered(self):
        layers = self.folder / 'romfs.layers'
        layers.write_bytes(b'layers')
        self.cfg.write_text(f'layered\n{layers}\n{self.image}\n{self.folder / "patch.bin"}\n')
        self.assertFalse(romfs_cfg_ok(self.cfg))
        (self.folder / 'patch.bin').write_bytes(b'patch')
        self.assertTrue(romfs_cfg_ok(self.cfg))


class RelocateCfgTests(unittest.TestCase):
    """A folder moved, or copied from another PC (0.5.5's first day, BFDDE6B5/E21F9FFE): romfs.cfg names dump/modules'
    files by the old full path; step 3 must not call the game data missing (and ask for the game files) when the files
    are in this folder's dump/modules."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='build-game-test-')
        self.addCleanup(self.temp.cleanup)
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_relocate')['relocate_cfgs'].__globals__
        self.logged = []
        self.ns['log'] = lambda msg='': self.logged.append(msg)
        self.modules = Path(self.temp.name) / 'new place' / 'dump' / 'modules'
        (self.modules / 'base-0100').mkdir(parents=True)
        (self.modules / 'romfs.layers').write_bytes(b'map')
        (self.modules / 'base-0100' / 'romfs.bin').write_bytes(b'base')
        (self.modules / 'romfs_update.bin').write_bytes(b'patch')
        self.old = 'D:\\Super Smash Bros. Ultimate\\dump\\modules'
        self.game = 'E:\\my game\\update.nsp'   # (a game file read in place: elsewhere, never guessed)
        self.cfg = self.modules / 'romfs.cfg'

    def write(self, *lines):
        self.cfg.write_text('\n'.join(lines) + '\n', encoding='utf-8')

    def test_moved_layered_cfg_points_here(self):
        self.write('layered', f'{self.old}\\romfs.layers', f'{self.old}\\base-0100\\romfs.bin', f'{self.old}/romfs_update.bin')
        self.assertFalse(self.ns['romfs_cfg_ok'](str(self.cfg)))
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), ['romfs.cfg'])
        self.assertTrue(self.ns['romfs_cfg_ok'](str(self.cfg)))
        lines = self.cfg.read_text(encoding='utf-8').split('\n')
        self.assertEqual(lines[0], 'layered')
        self.assertEqual(Path(lines[2]), self.modules / 'base-0100' / 'romfs.bin')
        self.assertIn(self.old, (self.modules / 'romfs.cfg.before-move').read_text(encoding='utf-8'))
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])   # (once: then nothing to do)

    def test_plain_cfg_keeps_its_offset(self):
        self.write(f'{self.old}\\base-0100\\romfs.bin', '0')
        self.ns['relocate_cfgs'](str(self.modules), env={})
        lines = self.cfg.read_text(encoding='utf-8').split('\n')
        self.assertEqual((Path(lines[0]), lines[1]), (self.modules / 'base-0100' / 'romfs.bin', '0'))

    def test_game_files_elsewhere_are_not_guessed(self):
        self.write('layered', f'{self.old}\\romfs.layers', self.game)
        self.ns['relocate_cfgs'](str(self.modules), env={})
        lines = self.cfg.read_text(encoding='utf-8').split('\n')
        self.assertEqual(Path(lines[1]), self.modules / 'romfs.layers')
        self.assertEqual(lines[2], self.game)
        self.assertFalse(self.ns['romfs_cfg_ok'](str(self.cfg)))   # (still asks for the game files: they are needed)

    def test_missing_here_too_is_left(self):
        self.write(f'{self.old}\\gone.bin', '0')
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])
        self.assertFalse((self.modules / 'romfs.cfg.before-move').exists())

    def test_crypt_named_line_is_left(self):
        old = f'{self.old}\\base-0100\\romfs.bin'
        self.write(old, '0')
        (self.modules / 'romfs.crypt').write_text(f'{old}\t0\t10\t0\t{"0" * 32}\t{"0" * 16}\n', encoding='utf-8')
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])
        self.assertIn(self.old, self.cfg.read_text(encoding='utf-8'))

    # ---- a game given as an .nsz: its plain copy in dump/nsz, read in place (romfs.crypt names it too)
    def plain_copy(self, old='D:\\Super Smash Bros. Ultimate\\dump\\nsz\\Gam\u00e9.nsp', folder='nsz'):
        """The copy in this folder's dump/<folder>, its data's header at 512 encrypted; the crypt and the cfgs name `old`."""
        from Cryptodome.Cipher import AES
        import nca
        key, counter = b'k' * 16, b'c' * 8
        body = bytearray(4096)
        clear = (0x50).to_bytes(8, 'little') + bytes(8)
        stream = AES.new(key, AES.MODE_ECB).encrypt(counter + (512 // 16).to_bytes(8, 'big'))
        body[512:528] = bytes(a ^ b for a, b in zip(clear, stream))
        here = self.modules.parent / folder / old.replace('\\', '/').split('/')[-1]
        here.parent.mkdir(exist_ok=True)
        here.write_bytes(body)
        self.other = f'{self.game}\t0\t16\t0\t{"1" * 32}\t{"2" * 16}'
        self.region = f'256\t4096\t0\t{key.hex()}\t{counter.hex()}'
        nca.write_crypt(str(self.modules / 'romfs.crypt'), [f'{old}\t{self.region}', self.other])
        (self.modules / 'romfs_base.cfg').write_text(f'{old}\n512\n', encoding='utf-8')
        self.write('layered', f'{self.modules / "romfs.layers"}', old, f'{self.modules / "romfs_update.bin"}')
        return old, here

    def state(self):
        return {n: (self.modules / n).read_text(encoding='utf-8') for n in ('romfs.cfg', 'romfs_base.cfg', 'romfs.crypt')}

    def assertMoved(self, here):
        import nca
        said = self.state()
        self.assertEqual(said['romfs_base.cfg'], f'{here}\n512\n')
        self.assertEqual(said['romfs.cfg'].split('\n')[2], str(here))
        self.assertEqual(sorted(nca.crypt_lines(str(self.modules / 'romfs.crypt'))), sorted([f'{here}\t{self.region}', self.other]))
        self.assertTrue(self.ns['romfs_cfg_ok'](str(self.cfg)))

    def test_the_plain_copy_of_an_nsz_moves_with_the_folder(self):
        _old, here = self.plain_copy()
        self.assertFalse(self.ns['romfs_cfg_ok'](str(self.cfg)))
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), ['romfs_base.cfg', 'romfs.cfg'])
        self.assertMoved(here)
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])

    def test_the_plain_copy_cut_short_at_each_write(self):
        import nca
        for stop in range(1, 5):
            with self.subTest(stop=stop):
                _old, here = self.plain_copy()
                left, write, replace = [stop], nca.write_crypt, os.replace

                def count():
                    left[0] -= 1
                    if not left[0]:
                        raise KeyboardInterrupt

                def crypt(*a):
                    count()
                    write(*a)

                def put(a, b):
                    if str(a).endswith('.tmp'):
                        count()
                    replace(a, b)
                with mock.patch.object(nca, 'write_crypt', crypt), mock.patch.object(os, 'replace', put), self.assertRaises(KeyboardInterrupt):
                    self.ns['relocate_cfgs'](str(self.modules), env={})
                crypted = {l.split('\t')[0] for l in nca.crypt_lines(str(self.modules / 'romfs.crypt'))}
                self.assertIn(self.state()['romfs.cfg'].split('\n')[2], crypted)   # (never read without its lines)
                self.ns['relocate_cfgs'](str(self.modules), env={})
                self.assertMoved(here)

    def test_a_plain_copy_that_is_not_ours_or_not_the_same_is_left(self):
        # (a player's file, whatever its folder is called; one of another folder; other data; cut short; the switch)
        for what in ('player', 'player nsz', 'elsewhere', 'other data', 'short', 'switch', 'not utf-8'):
            with self.subTest(what=what):
                old = {'player': 'E:\\my game\\Game.nsp', 'player nsz': 'E:\\nsz\\Game.nsp'}.get(what, 'D:\\OpenSmash\\dump\\nsz\\Game.nsp')
                _old, here = self.plain_copy(old)
                if what == 'elsewhere':
                    here.unlink()
                elif what == 'other data':
                    here.write_bytes(bytes(4096))
                elif what == 'short':
                    here.write_bytes(here.read_bytes()[:-1])
                was = self.state()
                if what == 'not utf-8':   # (a cfg that cannot be read may name the file too: nothing is changed)
                    (self.modules / 'romfs_vanilla.cfg').write_bytes(b'layered\nD:\\Gam\xe9s\\x\n')
                self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={'SSBU_RELOCATE_CFG': '0'} if what == 'switch' else {}), [])
                self.assertEqual(self.state(), was)

    def test_a_copied_folder_whose_first_is_still_there_is_left(self):
        first = Path(self.temp.name) / 'first' / 'dump' / 'nsz' / 'Game.nsp'
        first.parent.mkdir(parents=True)
        _old, here = self.plain_copy(str(first))
        first.write_bytes(here.read_bytes())
        was = self.state()
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])
        self.assertEqual(self.state(), was)

    def test_not_utf8_is_left(self):
        raw = f'{self.old}\\base-0100\\romfs.bin\n0\n'.encode('utf-8').replace(b'Ultimate', b'Ultim\xe0te')
        self.cfg.write_bytes(raw)
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), [])
        self.assertEqual(self.cfg.read_bytes(), raw)

    @unittest.skipUnless(os.name == 'nt', "Windows' own code page")
    def test_a_name_in_windows_code_page(self):
        # as 0.6.4 and before wrote it under C:\\Users\\Jos\u00e9: the game ran on it, the tools stopped ("UnicodeDecodeError")
        here = self.modules.parent.parent.parent / 'Jos\u00e9 \u00f1 \u00fc' / 'dump' / 'modules'
        shutil.copytree(self.modules, here)
        lines = ['layered', str(here / 'romfs.layers'), str(here / 'base-0100' / 'romfs.bin'), str(here / 'romfs_update.bin')]
        cfg = here / 'romfs.cfg'
        try:
            raw = ('\n'.join(lines) + '\n').encode('mbcs', 'strict')
        except UnicodeEncodeError:
            self.skipTest("these letters are not in this Windows' code page")
        cfg.write_bytes(raw)
        with self.assertRaises(UnicodeDecodeError):
            cfg.read_text(encoding='utf-8-sig')
        self.assertEqual(self.ns['relocate_cfgs'](str(here), env={}), ['romfs.cfg'])
        self.assertEqual(cfg.read_bytes().decode('utf-8').splitlines(), lines)
        self.assertEqual((here / 'romfs.cfg.before-move').read_bytes(), raw)
        self.assertTrue(self.ns['romfs_cfg_ok'](str(cfg)))
        self.assertEqual(self.ns['relocate_cfgs'](str(here), env={}), [])   # (once)

    def test_an_editors_mark_goes(self):
        lines = ['layered', str(self.modules / 'romfs.layers'), str(self.modules / 'base-0100' / 'romfs.bin')]
        self.cfg.write_text('\n'.join(lines) + '\n', encoding='utf-8-sig')
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={}), ['romfs.cfg'])
        self.assertEqual(self.cfg.read_bytes().decode('utf-8').splitlines(), lines)

    def test_switch_off(self):
        self.write(f'{self.old}\\base-0100\\romfs.bin', '0')
        self.assertEqual(self.ns['relocate_cfgs'](str(self.modules), env={'SSBU_RELOCATE_CFG': '0'}), [])
        self.assertIn(self.old, self.cfg.read_text(encoding='utf-8'))


class ProgramHoldersTests(unittest.TestCase):
    """0.5.5's first day: 10 update builds stopped on "The game is running from build\\ssbu.exe" hours after the last
    match. A game process of this folder with no window, under the launcher's build (nobody to ask), is ended."""

    plan = staticmethod(BUILD['program_holders_plan'])

    def test_plans(self):
        self.assertEqual(self.plan([], True, env={}), 'wait')
        self.assertEqual(self.plan([(10, False)], True, env={}), 'end')
        self.assertEqual(self.plan([(10, False), (11, True)], True, env={}), 'close')
        self.assertEqual(self.plan([(10, False)], False, env={}), 'close')   # (a person at the terminal: theirs to close)
        self.assertEqual(self.plan([(10, False)], True, env={'SSBU_END_HUNG_GAME': '0'}), 'close')

    def test_no_process_of_another_path(self):
        if os.name != 'nt':
            self.skipTest('Windows')
        self.assertEqual(BUILD['windows_game_processes'](str(ROOT / 'build' / 'no-such-program.exe')), [])
        me = BUILD['windows_game_processes'](sys.executable)   # (this Python: found, by its own path)
        self.assertIn(os.getpid(), [pid for pid, _shown in me])

    def test_young_or_other_session_is_kept(self):
        if os.name != 'nt':
            self.skipTest('Windows')
        # (this Python: younger than a very long min_age, so kept; with min_age 0 it is listed, kept only for a window)
        me = dict(BUILD['windows_game_processes'](sys.executable, min_age=10 ** 9))
        self.assertTrue(me[os.getpid()])
        self.assertIn(os.getpid(), dict(BUILD['windows_game_processes'](sys.executable, min_age=0)))

    def test_end_process_checks_the_path(self):
        if os.name != 'nt':
            self.skipTest('Windows')
        # (a pid that runs another program is never ended: this Python, asked as some game's ssbu.exe)
        self.assertFalse(BUILD['end_process'](os.getpid(), str(ROOT / 'build' / 'ssbu.exe')))

    def test_free_program_names_the_process(self):
        ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_free')['free_program'].__globals__
        ended = []
        ns.update(windows_game_processes=lambda path: [(4242, True)], in_use=lambda path: True, LINUX=False, MACOS=False, NO_INPUT=True,
                  end_process=lambda pid, path: ended.append(pid), log=lambda msg='': None)
        with self.assertRaises(ns['Failed']) as e:
            ns['free_program']('x', 'build\\ssbu.exe', wait=0, recheck=0)
        self.assertIn('process 4242', str(e.exception))
        self.assertIn('close it, then run this again', str(e.exception))
        self.assertEqual(ended, [])
        state = {'held': True}
        ns.update(windows_game_processes=lambda path: [(4243, False)], in_use=lambda path: state['held'],
                  end_process=lambda pid, path: (ended.append(pid), state.update(held=False)))
        ns['free_program']('x', 'build\\ssbu.exe', wait=0, recheck=0)
        self.assertEqual(ended, [4243])

    def test_only_the_launchers_build_ends(self):
        # (no --no-input: a terminal, or any other caller without one - never ended, only named)
        ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_free2')['free_program'].__globals__
        ended = []
        ns.update(windows_game_processes=lambda path: [(4244, False)], in_use=lambda path: True, LINUX=False, MACOS=False, NO_INPUT=False,
                  can_ask=lambda: False, end_process=lambda pid, path: ended.append(pid), log=lambda msg='': None)
        with self.assertRaises(ns['Failed']):
            ns['free_program']('x', 'build\\ssbu.exe', wait=0, recheck=0)
        self.assertEqual(ended, [])

    def test_held_program_set_aside(self):
        # (0.5.7: 7 PCs whose update build stopped on "permission denied" for build\ssbu.exe or ssbu_game.dll, held by no
        # game - an antivirus: renamed to .old, which Windows allows for a file in use, and built anew)
        ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_free4')['free_program'].__globals__
        with tempfile.TemporaryDirectory() as tmp:
            exe = os.path.join(tmp, 'ssbu.exe')
            Path(exe).write_bytes(b'new-held')
            Path(exe + '.old').write_bytes(b'older')
            ns.update(windows_game_processes=lambda path: [], in_use=lambda path: os.path.exists(path), LINUX=False, MACOS=False,
                      NO_INPUT=True, log=lambda msg='': None)
            ns['free_program'](exe, 'build\\ssbu.exe', wait=0, recheck=0)
            self.assertFalse(os.path.exists(exe))
            self.assertEqual(Path(exe + '.old').read_bytes(), b'new-held')
            # a game with its window open: not set aside, the player closes it
            Path(exe).write_bytes(b'running')
            ns.update(windows_game_processes=lambda path: [(4246, True)])
            with self.assertRaises(ns['Failed']):
                ns['free_program'](exe, 'build\\ssbu.exe', wait=0, recheck=0)
            self.assertTrue(os.path.exists(exe))
            # switched off: as 0.5.7
            self.assertFalse(ns['set_aside'](exe, 'build\\ssbu.exe', env={'SSBU_SET_ASIDE_PROGRAM': '0'}))
        launcher = (ROOT / 'tools/build_game.py').read_text(encoding='utf-8')
        self.assertIn('if dll and in_use(game_library()):', launcher)

    def test_window_seen_at_the_second_look_is_kept(self):
        ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_free3')['free_program'].__globals__
        ended, looks = [], iter([[(4245, False)], [(4245, True)]])
        ns.update(windows_game_processes=lambda path: next(looks), in_use=lambda path: True, LINUX=False, MACOS=False, NO_INPUT=True,
                  end_process=lambda pid, path: ended.append(pid), log=lambda msg='': None)
        with self.assertRaises(ns['Failed']):
            ns['free_program']('x', 'build\\ssbu.exe', wait=0, recheck=0)
        self.assertEqual(ended, [])


class VersionFileTests(unittest.TestCase):
    """version.txt, the game version the launcher window and the game's settings menu show."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='version-test-')
        self.addCleanup(self.temp.cleanup)
        self.top = Path(self.temp.name)
        self.logged = []
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_version')['build'].__globals__
        self.ns.update(ROOT=str(self.top), MODULES=str(self.top / 'dump' / 'modules'), EXEFS=str(self.top / 'dump' / 'exefs'),
                       log=self.logged.append)
        self.arc = types.ModuleType('arc')
        self.arc.Arc = lambda cfg: types.SimpleNamespace(version=0x0D0005)   # (data.arc 13.0.5)
        nso = types.ModuleType('nso')
        nso.build_id = lambda path: 'ABCD'
        patcher = mock.patch.dict(sys.modules, {'arc': self.arc, 'nso': nso})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_written_once(self):
        self.ns['write_version']()
        text = (self.top / 'version.txt').read_text()
        self.assertEqual(text.splitlines()[0], '13.0.5')
        self.assertTrue(text.endswith('main ABCD\ndata.arc 13.0.5\n'))
        (self.top / 'version.txt').write_text('13.0.5 (mine)\n')
        self.ns['write_version']()   # (a version.txt there is kept: reset_game_files removes it)
        self.assertEqual((self.top / 'version.txt').read_text(), '13.0.5 (mine)\n')

    def test_unreadable_does_not_stop_the_build(self):
        def broken(cfg):
            raise OSError('no game data')
        self.arc.Arc = broken
        self.ns['write_version']()
        self.assertFalse((self.top / 'version.txt').exists())
        self.assertIn('could not be read', self.logged[-1])



class MacWritersTests(unittest.TestCase):
    """The processes writing the C on macOS: a processor each with our own compiler, what the memory holds with clang's."""
    def test_writers(self):
        def writers(machine, **env):
            with mock.patch.object(platform, 'machine', lambda: machine), \
                    mock.patch.object(os, 'cpu_count', lambda: 8), mock.patch.dict(os.environ, env):
                if not env:
                    os.environ.pop('SSBU_OCC', None)
                return BUILD['mac_writers'](4)
        self.assertEqual([writers('arm64'), writers('arm64', SSBU_OCC='0'), writers('x86_64')], [8, 4, 4])


if __name__ == '__main__':
    unittest.main()
