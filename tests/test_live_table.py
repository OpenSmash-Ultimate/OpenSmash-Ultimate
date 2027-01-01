"""live_table.py: a mod's files for a game that is already open; motion_list.py: a motion_list.yml as the game reads it."""
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import live_table  # noqa: E402
import mods  # noqa: E402
import mod_share  # noqa: E402
import motion_list  # noqa: E402
import prc  # noqa: E402
from prc import hash40  # noqa: E402


class FileFlagTests(unittest.TestCase):
    def test_what_the_graphics_chip_reads_starts_at_a_page(self):
        """An effect file at any address had its textures' memory refused, and the game stopped as the match loaded."""
        for path in ('effect/fighter/mario/ef_mario_c40.eff', 'effect/fighter/mario/trail_c40/tex_sword1.nutexb',
                     'ui/replace/chara/chara_1/chara_1_sceptile_00.bntx', 'ui/layout/menu/main_menu/main_menu/layout.arc'):
            self.assertEqual(live_table.own_flags(path), live_table.ALONE | 0x1000, path)

    def test_other_files_are_only_read_by_themselves(self):
        for path in ('fighter/mario/model/body/c40/model.numdlb', 'fighter/mario/param/vl.prc', 'sound/bank/fighter/se_mario_c40.nus3audio'):
            self.assertEqual(live_table.own_flags(path), live_table.ALONE, path)


def table_of(dirs, with_data=()):
    """A file table in memory: {directory: [its files]}, each directory a folder, each file one of its own. with_data: the
    directories whose folder has their files' data."""
    files = [(d, f) for d in dirs for f in dirs[d]]
    names = list(dirs)
    header = [0, len(files), len(files), len(names), len(names), 0, len(files), len(files), len(files), 0, 0] + [0] * 11
    paths = infos = to_datas = datas = b''
    for i, (d, f) in enumerate(files):
        h, ext, parent, name = mods.path_parts(f)
        paths += struct.pack('<4Q', h | i << 40, ext | 0xFFFFFF << 40, parent, name)
        infos += struct.pack('<4I', i, i, i, 0x10)
        to_datas += struct.pack('<3I', names.index(d), i, mods.OWN_FILE)
        datas += struct.pack('<4I', i * 4, 16, 16, 0)
    start, dir_table = 0, b''
    for i, d in enumerate(names):
        up = hash40(d.rsplit('/', 1)[0]) if '/' in d else 0
        dir_table += struct.pack('<QQQ7I', hash40(d) | i << 40, hash40(d.rsplit('/', 1)[-1]), up, 0, 0, start, len(dirs[d]), 0, 0, 0)
        start += len(dirs[d])
    return b''.join((struct.pack('<22I', *header), struct.pack('<4I', 0, 0, 0, 0), struct.pack('<2I', len(files), 1), struct.pack('<2I', 0, len(files)),
                     b''.join(struct.pack('<Q', v) for v in sorted((mods.path_hash(f) | i << 40 for i, (_d, f) in enumerate(files)), key=lambda v: v & mods.LOW40)),
                     paths, b''.join(struct.pack('<2I', names.index(d), i) for i, (d, _f) in enumerate(files)),
                     b''.join(struct.pack('<Q', hash40(d) | i << 40) for i, d in enumerate(names)), dir_table,
                     b''.join(struct.pack('<QIIIII', 0, *(0x40 if d in with_data else 0,) * 2, 0, 0, 0xFFFFFF) for d in names), infos, to_datas, datas))


class DirectoryTests(unittest.TestCase):
    """Which directories get a mod's files: the same as when ARCropolis puts them in as the game starts."""
    GAME = {'fighter': [], 'effect': ['effect/x.bin'], 'fighter/a': [], 'fighter/a/cmn': ['fighter/a/param/vl.prc', 'fighter/a/param/two.prc'],
            'fighter/a/c00': ['fighter/a/model/body/c00/m.numdlb'], 'fighter/a/c00/camera': ['camera/fighter/a/c00/win.nuanmb'], 'fighter/a/camera': [],
            'fighter/a/camera/c00': [], 'fighter/luigi/c00': []}   # (Luigi's: what a new costume's directory is made like)

    def add(self, config, files, with_data=()):
        table = live_table.LiveTable(live_table.MemoryArc(table_of(self.GAME, with_data)))
        table.use_config({'new-dir-infos': [], 'new-dir-infos-base': {}, 'share-to-vanilla': {}, 'share-to-added': {}, 'new-dir-files': {}, **config})
        for f in files:
            self.assertIsNone(table.add_file(f, b'data'), f)
        table.commit_files()
        return table

    def run_of(self, table, d):
        """[(a file's hash40, its flags, whether this entry is the file's own)] of a directory."""
        i = table.dir_index(hash40(d))
        start, n = table.entry('dirs', i, '<QQQ7I')[5:7]
        out = []
        for k in range(start, start + n):
            p, ii, _to_data, flags = table.entry('infos', k, '<4I')
            out.append((table.entry('paths', p, '<Q')[0] & mods.LOW40, flags, table.entry('info_indices', ii, '<2I')[1] == k))
        return out

    def test_a_directory_the_game_has_gets_the_listed_files(self):
        """Without them the game had no data for an effect's picture, and stopped as the match loaded."""
        new = 'fighter/a/param/new.prc'
        table = self.add({'new-dir-files': {'fighter/a/cmn': [new, 'fighter/a/param/vl.prc'], 'effect': [new]}}, [new])
        want = [(mods.path_hash(f), 0x10, True) for f in self.GAME['fighter/a/cmn']] + [(mods.path_hash(new), live_table.ALONE, True)]
        self.assertEqual(self.run_of(table, 'fighter/a/cmn'), want)
        self.assertEqual(table.longer, [3])   # (its number: not while the game has it loaded)
        self.assertEqual(self.run_of(table, 'effect'), [(mods.path_hash('effect/x.bin'), 0x10, True)])   # (never read as one)

    def test_a_directory_read_as_one_says_the_new_files_are_elsewhere(self):
        """Else the game looked for them in the directory's data, and loaded nothing more: the match never started."""
        new = 'fighter/a/param/new.prc'
        table = self.add({'new-dir-files': {'fighter/a/cmn': [new, 'fighter/a/model/body/c00/m.numdlb']}}, [new], with_data=['fighter/a/cmn'])
        run = {h: flags for h, flags, _own in self.run_of(table, 'fighter/a/cmn')}
        self.assertEqual(run, {**{mods.path_hash(f): 0x10 for f in self.GAME['fighter/a/cmn']}, mods.path_hash(new): live_table.ALONE | live_table.ELSEWHERE,
                               mods.path_hash('fighter/a/model/body/c00/m.numdlb'): 0x10 | live_table.COPIED | live_table.ELSEWHERE})

    def test_a_directory_listed_with_nothing_new_stays(self):
        table = self.add({'new-dir-files': {'fighter/a/cmn': ['fighter/a/param/vl.prc']}}, [])
        self.assertEqual([h for h, _f, own in self.run_of(table, 'fighter/a/cmn') if own], [mods.path_hash(f) for f in self.GAME['fighter/a/cmn']])
        self.assertEqual(table.longer, [])

    def test_a_costumes_camera(self):
        win = 'camera/fighter/a/c80/win.nuanmb'
        table = self.add({'new-dir-infos': ['fighter/a/c80', 'fighter/a/camera/c80'], 'new-dir-infos-base': {'fighter/a/c80/camera': 'fighter/a/c00/camera'},
                          'new-dir-files': {'fighter/a/c80/camera': [win]}}, [win])
        old = (mods.path_hash('camera/fighter/a/c00/win.nuanmb'), 0x10, False)
        got = self.run_of(table, 'fighter/a/c80/camera')
        self.assertEqual((got[0], got[1][:2]), (old, (mods.path_hash(win), live_table.ALONE)))
        self.assertEqual([h for h, _f, _own in self.run_of(table, 'fighter/a/camera/c80')], [mods.path_hash(win)])
        self.assertEqual([own for _h, _f, own in self.run_of(table, 'fighter/a/c00/camera')], [True])   # (the game's own keeps its files)

    def test_a_file_of_all_the_games_costumes_is_the_mods_costumes_only(self):
        """Vegito's cameras are over Captain Falcon's own, which his other costumes read too: the whole mod was refused."""
        table = live_table.LiveTable(live_table.MemoryArc(table_of(self.GAME, ('fighter/a/c00/camera',))))
        c00, c80 = 'camera/fighter/a/c00/win.nuanmb', 'camera/fighter/a/c80/win.nuanmb'
        table.use_config({'new-dir-infos': ['fighter/a/camera/c80'], 'new-dir-infos-base': {}, 'share-to-vanilla': {}, 'share-to-added': {c00: [c80]},
                          'new-dir-files': {'fighter/a/camera/c80': [c80]}})
        was = table.file_of(table.path_index(c00))
        self.assertFalse(table.own_file(c00, b'mod'))
        self.assertEqual(live_table.for_its_costumes(table, c00, b'mod', [c80]), [c80])
        self.assertIsNone(live_table.for_its_costumes(table, c00, b'mod', []))   # (no costume of its own has it: all get the mod's)
        self.assertIsNone(live_table.for_its_costumes(table, 'fighter/a/model/body/c00/m.numdlb', b'mod', ['fighter/a/model/body/c80/m.numdlb']))
        table.commit_files()
        self.assertEqual(table.file_of(table.path_index(c00)), was)
        self.assertNotEqual(table.file_of(table.path_index(c80))[1], was[1])
        self.assertEqual([h for h, _flags, _own in self.run_of(table, 'fighter/a/camera/c80')], [mods.path_hash(c80)])

    def test_a_file_others_share_says_so(self):
        first, second = 'fighter/a/model/body/c80/m.numdlb', 'fighter/a/model/body/c81/m.numdlb'
        table = self.add({'new-dir-infos': ['fighter/a/c80', 'fighter/a/c81'], 'share-to-added': {first: [second]},
                          'new-dir-files': {'fighter/a/c80': [first], 'fighter/a/c81': [second]}}, [first])
        self.assertEqual(self.run_of(table, 'fighter/a/c80'), [(mods.path_hash(first), live_table.ALONE, True)])
        self.assertEqual(self.run_of(table, 'fighter/a/c81'), [(mods.path_hash(second), live_table.ALONE, False)])


class OpenGameTests(unittest.TestCase):
    """Which mods can join a game that is open, and which need one started with them."""

    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.tree = mods.Tree(self.dir.name)

    def mod(self, name, **files):
        for path, data in files.items():
            at = Path(self.tree.mods, name, path)
            at.parent.mkdir(parents=True, exist_ok=True)
            at.write_bytes(data)

    def files(self, name, paths, code=None):
        self.mod(name, **{p: b'x' for p in paths}, **({'plugin.nro': code} if code is not None else {}))
        return live_table.Mod(self.tree.mods, name)

    def check(self, *new, running=(), tiles=91):
        live_table.check(self.tree, list(new), list(running), tiles)

    MOVESET = b'\0smashline_installer\0add_chara_db_entry_info\0'

    def test_borrowed_moveset_checked_in_memory_before_first_install(self):
        import json
        key = bytes(range(32))
        encrypted = mod_share.session_xor(key, 0, self.MOVESET)
        fighter = self.files('Borrowed', ['fighter/test/model/body/c00/model.numdlb'], encrypted)
        with self.assertRaises(live_table.NewGame):
            self.check(fighter)
        live_table.check(self.tree, [fighter], [], 91, session_key=key)
        self.assertEqual(Path(fighter.folder, 'plugin.nro').read_bytes(), encrypted)
        other = self.files('Other', [], mod_share.session_xor(key, 0, b'not a moveset'))
        with self.assertRaises(live_table.NewGame):
            live_table.check(self.tree, [other], [], 91, session_key=key)

        # Opaque encrypted borrow store (b_<hash>/m.dat + d/<hash>.dat)
        broot = Path(self.dir.name) / 'borrowed'
        bdir = mod_share.borrow_dir(broot, '(Moveset) Shy Guys')
        (bdir / 'd').mkdir(parents=True)
        files = {
            'plugin.nro': self.MOVESET,
            'config.json': json.dumps({'new-dir-infos': ['fighter/pacman/c40']}).encode(),
            'fighter/pacman/model/body/c40/model.numdlb': b'secret-model-bytes',
        }
        for rel, raw in files.items():
            mod_share.borrow_file(bdir, rel).write_bytes(mod_share.session_xor(key, 0, raw))
        meta = {'name': '(Moveset) Shy Guys', 'files': list(files)}
        (bdir / 'm.dat').write_bytes(mod_share.session_xor(key, 0, json.dumps(meta).encode()))
        # Confirm neither mod name nor plaintext bytes appear on disk anywhere under borrowed/
        for p in broot.rglob('*'):
            self.assertNotIn('shy', p.name.lower())
            if p.is_file():
                self.assertNotIn(b'secret-model-bytes', p.read_bytes())
                self.assertNotIn(b'smashline_installer', p.read_bytes())
        bmod = live_table.Mod(str(broot), '(Moveset) Shy Guys', session_key=key)
        live_table.check(self.tree, [bmod], [], 91, session_key=key)
        cfg = live_table.borrowed_mod_config(str(broot), ['(Moveset) Shy Guys'], key)
        self.assertEqual(cfg['new-dir-infos'], ['fighter/pacman/c40'])

    def test_a_moveset_can(self):
        self.check(self.files('Shy Guys', ['fighter/pacman/model/body/c40/model.numdlb', 'fighter/pacman/param/vl.prcxml', 'ui/message/msg_name.xmsbt',
                                           'ui/replace/chara/chara_0/chara_0_shyguy_00.bntx', 'ui/param/standard/standard_route_shyguy.prc',
                                           'stream;/sound/bgm/bgm_z73.nus3audio', 'ui/param/database/ui_tips_db.prcxml'], self.MOVESET))

    def test_one_with_classic_modes_routes_can(self):
        self.check(self.files('Thwomp', ['ui/param/standard/standard_common.prcx', 'ui/param/standard/standard_route_dossun.prc'], self.MOVESET))

    def test_one_with_its_own_damage_meters_can(self):
        self.check(self.files('Potemkin', ['fighter/kamui/model/body/c128/model.numdlb', 'ui/layout/info/info_melee/info_melee/layout.arc'], self.MOVESET))

    def test_what_the_game_reads_as_it_starts_cannot(self):
        for path in ('ui/layout/menu/main_menu/main_menu/layout.arc', 'ui/message/msg_name.msbt', 'ui/param/database/ui_chara_db.prcxml',
                     'fighter/common/param/fighter_param.prcxml', 'database/fighter.json', 'ui/message/msg_menu+us_en.msbt'):
            mod = path.replace('/', ' ')
            with self.assertRaises(live_table.NewGame, msg=path):
                self.check(self.files(mod, [path], self.MOVESET))

    def test_a_plugin_that_is_no_movesets_cannot(self):
        with self.assertRaises(live_table.NewGame):
            self.check(self.files('Hud', ['ui/replace/chara/chara_0/chara_0_mario_00.bntx'], b'\0skyline\0'))

    def test_one_tile_each(self):
        """The game's screen has 4 to spare."""
        for n in range(5):
            self.files(f'Fighter {n}', ['fighter/mario/param/a.prc'], self.MOVESET)
        names = [f'Fighter {n}' for n in range(5)]
        def one(n):
            return live_table.Mod(self.tree.mods, names[n])
        self.check(one(3), running=names[:3])
        self.check(one(3), one(4), running=names[:2])
        with self.assertRaises(live_table.NewGame):
            self.check(one(4), running=names[:4])
        self.check(one(4), running=names[:4], tiles=92)
        self.check(self.files('Skin', ['fighter/mario/model/body/c00/def_mario_001_col.nutexb']), running=names)
        # what the plugins said they added counts too, but for a fighter that is only another one's form
        entry = {'kind': 'ui_chara_db', 'set': {}}
        hidden = {'kind': 'ui_chara_db', 'set': {'disp_order': ['sbyte', -1]}}
        at = Path(self.tree.root, 'dump', 'skyline', 'csk.json')
        at.parent.mkdir(parents=True)
        for entries, fits in (([entry] * 3, True), ([entry] * 3 + [hidden] * 5, True), ([entry] * 4, False)):
            at.write_text(json.dumps(entries))
            if fits:
                self.check(one(4), running=names[:1])
            else:
                with self.assertRaises(live_table.NewGame):
                    self.check(one(4), running=names[:1])

    def test_the_screens_tiles(self):
        def screen(n):
            row = prc.Struct([(prc.hash40('chara_num'), (prc.U8, 1))])
            rows = prc.List([(prc.STRUCT, row)] * n)
            return prc.write((prc.STRUCT, prc.Struct([(prc.hash40('layout_param'), (prc.LIST, rows))])))
        self.mod('a', **{'ui/param/menu/chara_icon_arrangement.prc': screen(122)})
        self.mod('b', **{'ui/param/menu/chara_icon_arrangement.prc': b'broken'})
        at = [str(Path(self.tree.mods, n)) for n in ('none', 'b', 'a')]
        self.assertEqual(live_table.screen_tiles(at), 122)
        self.assertEqual(live_table.screen_tiles(at[:2]), 91)

    def test_another_regions_files_are_left(self):
        mod = self.files('Texts', ['ui/message/msg_name+jp_ja.xmsbt', 'ui/message/msg_name+us_en.xmsbt', 'ui/message/msg_name+eu_fr.msbt'])
        self.assertEqual([Path(t).name for t in mod.texts], ['msg_name+us_en.xmsbt'])
        self.assertEqual(mod.files, {})


YML = """motion_path: fighter/mario/motion/stick/c40
list:
  fly:
    game_script: game_fly
    flags:
      turn: false
      loop: true
      move: false
      fix_trans: false
      fix_rot: false
      fix_scale: false
      unk_40: false
      unk_80: true
      unk_100: false
      unk_200: false
      unk_400: false
      unk_800: false
      unk_1000: false
      unk_2000: true
    blend_frames: 5
    animations:
    - name: main.nuanmb
      unk: 3
    scripts:
    - sound_fly
    - 0x0a1d55a9fc
    extra:
      xlu_start: 1
      xlu_end: 2
      cancel_frame: 49
      no_stop_intp: true
"""


class MotionListTests(unittest.TestCase):
    def test_as_the_game_reads_it(self):
        want = struct.pack('<3Q', motion_list.MAGIC, hash40('fighter/mario/motion/stick/c40'), 1)
        want += struct.pack('<2QH2BI', hash40('fly'), hash40('game_fly'), 0x2082, 5, 1, 20)
        want += struct.pack('<QB3x2Q4B', hash40('main.nuanmb'), 3, hash40('sound_fly'), 0x0a1d55a9fc, 1, 2, 49, 1)
        self.assertEqual(motion_list.make(YML), want)
        self.assertEqual(list(motion_list.motions(want)), [hash40('fly')])

    def test_with_nothing_in_it(self):
        text = YML.replace("""    animations:
    - name: main.nuanmb
      unk: 3
    scripts:
    - sound_fly
    - 0x0a1d55a9fc
    extra:
      xlu_start: 1
      xlu_end: 2
      cancel_frame: 49
      no_stop_intp: true
""", "    animations: []\n    scripts: []\n    extra: null\n")
        self.assertEqual(motion_list.make(text)[24:], struct.pack('<2QH2BI', hash40('fly'), hash40('game_fly'), 0x2082, 5, 0, 0))

    def test_one_it_cannot_read(self):
        for text in ('', YML.replace('      unk_800: false\n', ''), YML.replace('      turn', '       turn'), YML.replace('blend_frames: 5', 'blend_frames: 900'),
                     YML.replace('unk: 3', 'unk: x'), 'list: 3\n', YML.replace('  fly:', '  fly')):
            with self.assertRaises(motion_list.Error, msg=text[:80]):
                motion_list.make(text)


if __name__ == '__main__':
    unittest.main()
