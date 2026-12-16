"""Online in HDR mode, the random stage from HDR's first stage page (runtime/hle_online_stages.c, tools/hdr.py
online_stages): the list tools write from HDR's stage list, and the wrap of the game's stage-list builder that keeps a
random stage's list (kind 0) to it while online. Read from the sources, as tests/test_elite_smash_off.py does: the wrap
is of a game function, which only a build with the game runs."""
from pathlib import Path
import os
import struct
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


class Wrap(unittest.TestCase):
    def test_signature(self):
        import recomp
        self.assertEqual(recomp.hle_wraps().get(0x7103271490), (16, '3311b18e279b3118'))

    def test_only_random_lists_online(self):
        w = src('hle_online_stages.c')
        w = w[w.index('HLE_WRAP(7103271490) {'):]
        w = w[:w.index('\n}\n')]
        self.assertLess(w.index('f_7103271490_orig(c);'), w.index('st64('))   # (the game's own list first)
        self.assertIn('kind != 0', w)
        self.assertIn('if (from != RANDOM_CALL) {', w)   # (the random decision's list alone: not the stage select's)
        self.assertLess(w.index('from != RANDOM_CALL'), w.index('st64('))
        self.assertIn('!online_streams_open()', w)
        self.assertIn('if (!keep)', w)   # (nothing of the page in it: left whole)

    def test_online_check(self):
        self.assertIn('int online_streams_open(void) {', src('hle_online.c'))


def stage_db(entries):
    """A ui_stage_db.prc: db_root, a list of structs (name_id, ui_stage_id, disp_order, can_select)."""
    import prc
    rows = prc.List()
    for name, order, sel in entries:
        rows.append((prc.STRUCT, prc.Struct([(prc.hash40('name_id'), (prc.STRING, name)),
                                             (prc.hash40('ui_stage_id'), (prc.HASH, prc.hash40('ui_stage_' + name.lower()))),
                                             (prc.hash40('disp_order'), (prc.I8, order)),
                                             (prc.hash40('can_select'), (prc.BOOL, sel))])))
    return prc.write((prc.STRUCT, prc.Struct([(prc.hash40('db_root'), (prc.LIST, rows))])))


class Tools(unittest.TestCase):
    def tree(self, entries):
        d = tempfile.mkdtemp()
        db = Path(d, 'mods', 'hdr-stages', 'ui', 'param', 'database')
        db.mkdir(parents=True)
        (db / 'ui_stage_db.prc').write_bytes(stage_db(entries))
        return type('T', (), {'root': d, 'mods': str(Path(d, 'mods'))})

    def read(self, t):
        p = Path(t.root, 'dump', 'hdr', 'online_stages.txt')
        return [l.split()[1] for l in p.read_text().splitlines() if not l.startswith('#')] if p.exists() else None

    def test_pages_by_display_order(self):
        import hdr
        entries = [('Random', 0, False), ('RandomNormal', 1, True)] + [(f'S{i}', 2 + i, True) for i in range(100)] + \
                  [('Hidden', 5, False), ('Off', -1, True), (hdr.PAGE3_KEPT[0], 110, True)]
        t = self.tree(entries)
        hdr.online_stages(t, True, log=lambda *_: None)
        # (pages 1 and 2: 78 squares, the first Random; then the kept page-3 stage)
        self.assertEqual(self.read(t), [f'S{i}' for i in range(77)] + [hdr.PAGE3_KEPT[0]])
        hdr.online_stages(t, False, log=lambda *_: None)
        self.assertIsNone(self.read(t))

    def test_unreadable_no_file(self):
        import hdr
        t = self.tree([])
        Path(t.mods, 'hdr-stages', 'ui', 'param', 'database', 'ui_stage_db.prc').write_bytes(b'nope')
        said = []
        hdr.online_stages(t, True, log=said.append)
        self.assertIsNone(self.read(t))
        self.assertTrue(any('unreadable' in s for s in said))


if __name__ == '__main__':
    unittest.main()
