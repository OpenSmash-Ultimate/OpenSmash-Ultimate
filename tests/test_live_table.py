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

    def test_a_moveset_can(self):
        self.check(self.files('Shy Guys', ['fighter/pacman/model/body/c40/model.numdlb', 'fighter/pacman/param/vl.prcxml', 'ui/message/msg_name.xmsbt',
                                           'ui/replace/chara/chara_0/chara_0_shyguy_00.bntx', 'ui/param/standard/standard_route_shyguy.prc',
                                           'stream;/sound/bgm/bgm_z73.nus3audio', 'ui/param/database/ui_tips_db.prcxml'], self.MOVESET))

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
