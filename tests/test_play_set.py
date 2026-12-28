"""PLAY's switches (tools/os_mods.py play-set), ARCropolis' mod cache over HDR and Vanilla starts, and the launcher's
presets as ARCropolis workspaces (tools/arc_workspace.py). On made-up trees; ARCropolis' own start is played by boot()."""
from pathlib import Path
import contextlib
import io
import json
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import arc_workspace as aw  # noqa: E402
import hdr  # noqa: E402
import mods  # noqa: E402
import os_mods  # noqa: E402

quiet = lambda *_: None  # noqa: E731
USER = ['A', 'B', 'C', 'D']


class PlaySet(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = root = Path(self.tmp.name)
        for n in USER + list(hdr.MODS):
            (root / 'mods' / n / 'fighter').mkdir(parents=True)
        (root / 'dump' / 'hdr').mkdir(parents=True)
        (root / 'dump' / 'hdr' / 'installed.json').write_text('{"version": "x"}')
        (root / 'skyline' / 'plugins').mkdir(parents=True)
        (root / 'skyline' / 'plugins' / 'libarcropolis.nro').write_bytes(b'NRO')
        (root / 'dump' / 'modules').mkdir(parents=True)
        (root / 'dump' / 'modules' / 'romfs.cfg').write_text('layered\n')
        (root / 'config').mkdir()
        self.sky = root / 'dump' / 'skyline'
        self.d = self.sky / 'sd' / 'ultimate' / 'arcropolis' / 'config' / '1' / '2'
        self.d.mkdir(parents=True)
        (self.d / 'version').write_text('"4"')
        (self.d / 'workspace').write_text('Default')
        (self.d / 'workspace_list').write_text('{"Default":"presets","Mine":"mine"}')
        h = [aw.mod_hash(n) for n in USER]
        (self.d / 'presets').write_text(json.dumps(h[:1]))
        (self.d / 'mine').write_text(json.dumps(h[3:]))
        (self.d / 'mod_cache').write_text(json.dumps(h))
        (self.sky / 'mods_all.txt').write_text(''.join(n + '\n' for n in USER + list(hdr.MODS)))
        (self.sky / 'mods.txt').write_text(''.join(n + '\n' for n in USER))
        (self.sky / 'plugins_all.txt').write_text('')
        self.tree = mods.Tree(str(root))
        state = self.tree.load()
        state['mods']['A']['enabled'] = True
        self.tree.save(state)
        self.presets([('p1', 'no lag', ['B', 'C'])])

    def presets(self, ps, **more):
        (self.root / 'config' / 'launch_presets.json').write_text(json.dumps(
            {'schema': 1, 'default': None, 'last': None, 'applied': None, 'base': None,
             'presets': [{'id': i, 'name': n, 'mods': m, 'code_patches': None} for i, n, m in ps], **more}))

    def launcher(self):
        return json.loads((self.root / 'config' / 'launch_presets.json').read_text())

    def play(self, **req):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            os_mods.play_set(self.tree, {'preset': None, 'mods': None, 'code': 'keep', 'base': None, **req})
        return json.loads(out.getvalue().split('RESULT ')[1])

    def applied(self):
        """what an apply leaves for reapply, without the game's data"""
        mods.vanilla_cfg(self.tree)
        self.tree.work and Path(self.tree.work).mkdir(parents=True, exist_ok=True)
        mods.write_stamp(self.tree, self.tree.load())

    def on(self):
        return mods.on_mods(self.tree.load())

    def names(self, setting):
        by = {aw.mod_hash(n): n for n in USER + list(hdr.MODS)}
        return sorted(by.get(h, h) for h in json.loads((self.d / setting).read_text()))

    def boot(self):
        """ARCropolis at the game's start: every folder it is shown that its cache doesn't have is turned on in the active
        workspace, and the cache is written anew from what it was shown. Returns the mods it loads."""
        lst = json.loads((self.d / 'workspace_list').read_text())
        f = lst[(self.d / 'workspace').read_text()]
        shown = [ln for ln in (self.sky / 'mods.txt').read_text().split('\n') if ln]
        cache, on = set(json.loads((self.d / 'mod_cache').read_text())), set(json.loads((self.d / f).read_text()))
        seen = {aw.mod_hash(n) for n in shown}
        on |= seen - cache
        (self.d / f).write_text(json.dumps(sorted(on)))
        (self.d / 'mod_cache').write_text(json.dumps(sorted(seen)))
        return [n for n in shown if aw.mod_hash(n) in on]

    def hdr_only(self, on):
        with mock.patch.object(hdr, 'bake_motion', return_value=False), mock.patch.object(hdr, 'stage_plugins', return_value=False), \
                mock.patch.object(hdr, 'quickplay'), \
                mock.patch.object(hdr, '_plugin_list', return_value=False):
            hdr.set_only(self.tree, on, quiet)

    def test_leaving_hdr_keeps_the_users_mods_off(self):
        self.applied()
        self.play()
        self.assertEqual(self.boot(), ['A'])
        self.hdr_only(True)
        self.assertEqual(sorted(self.boot()), sorted(hdr.MODS))
        self.hdr_only(False)
        self.play()
        self.assertEqual(self.boot(), ['A'])   # (every one of USER before)
        mods.read_back_switches(self.tree, quiet)
        self.assertEqual(self.on(), ['A'])

    def test_after_vanilla_too(self):
        self.applied()
        self.play()
        mods.play_vanilla(self.tree, quiet)
        self.assertEqual(self.boot(), [])
        r = self.play()
        self.assertFalse(r['needs_apply'])
        self.assertEqual(self.boot(), ['A'])

    def test_a_preset_corrects_every_mod_turned_on(self):
        """The owner's tree: ARCropolis turned every mod on, mods.json followed, the preset is played."""
        state = self.tree.load()
        for n in USER:
            state['mods'][n]['enabled'] = True
        self.tree.save(state)
        r = self.play(preset='p1', mods=['B', 'C'], base=['A'])
        self.assertEqual((r['before'], r['on'], r['missing'], r['needs_apply']), (USER, ['B', 'C'], [], True))
        self.assertEqual(self.on(), ['B', 'C'])
        self.assertEqual((self.d / 'workspace').read_text(), 'no lag')
        self.assertEqual(self.names('os_preset_p1'), ['B', 'C'])
        self.assertEqual(self.names('presets'), ['A'])   # (All my mods' own set back in Default)
        self.assertEqual(self.names('mine'), ['D'])

    def test_a_missing_mod_changes_nothing(self):
        r = self.play(preset='p1', mods=['B', 'gone'])
        self.assertEqual(r['missing'], ['gone'])
        self.assertEqual(self.on(), ['A'])
        self.assertEqual((self.d / 'workspace').read_text(), 'Default')

    def test_the_apply_is_done_once(self):
        self.assertTrue(self.play()['needs_apply'])
        self.applied()
        self.assertFalse(self.play()['needs_apply'])
        self.assertTrue(self.play(preset='p1', mods=['B', 'C'])['needs_apply'])
        self.applied()
        self.hdr_only(True)
        self.hdr_only(False)
        self.assertFalse(self.play(preset='p1', mods=['B', 'C'])['needs_apply'])
        (self.root / 'mods' / 'B' / 'new').mkdir()   # (a mod's folder changed)
        import os
        os.utime(self.root / 'mods' / 'B', (1, 1))
        self.assertTrue(self.play(preset='p1', mods=['B', 'C'])['needs_apply'])

    def test_new_characters_count_only_after_the_same_mods(self):
        self.applied()
        self.play()
        (self.sky / 'csk.json').write_text('[{"kind": "ui_chara_db", "plugin": "x"}]')
        self.assertTrue(self.play()['needs_apply'])
        self.applied()
        (self.root / 'mods' / '.characters').mkdir()
        self.assertFalse(self.play()['needs_apply'])
        self.hdr_only(True)
        (self.sky / 'csk.json').write_text('[]')   # (HDR's start has none of them)
        self.hdr_only(False)
        self.assertFalse(self.play()['needs_apply'])

    def test_a_workspace_picked_in_the_game_is_played_next(self):
        self.applied()
        self.play()
        (self.d / 'workspace').write_text('no lag')
        mods.read_back_switches(self.tree, quiet)
        self.assertEqual(self.on(), ['B', 'C'])
        p = self.launcher()
        self.assertEqual((p['applied'], p['last'], p['base']['mods']), ('p1', 'p1', ['A']))
        (self.d / 'workspace').write_text('Default')
        mods.read_back_switches(self.tree, quiet)
        self.assertEqual(self.on(), ['A'])
        self.assertEqual((self.launcher()['applied'], self.launcher()['last']), (None, 'all'))

    def test_a_mod_turned_on_in_the_game_joins_the_preset(self):
        self.play(preset='p1', mods=['B', 'C'], base=['A'])
        self.applied()
        self.play(preset='p1', mods=['B', 'C'], base=['A'])
        (self.d / 'os_preset_p1').write_text(json.dumps([aw.mod_hash('B'), aw.mod_hash('D')]))
        mods.read_back_switches(self.tree, quiet)
        self.assertEqual(self.launcher()['presets'][0]['mods'], ['B', 'D'])
        self.assertEqual(self.on(), ['B', 'D'])

    def test_presets_renamed_and_deleted(self):
        self.play(preset='p1', mods=['B', 'C'], base=['A'])
        self.presets([('p1', 'fast', ['B']), ('p2', 'Mine', ['C']), ('p3', 'hdr', [])])
        aw.sync_presets(self.tree, quiet)
        lst = json.loads((self.d / 'workspace_list').read_text())
        self.assertEqual(lst, {'Default': 'presets', 'Mine': 'mine', 'fast': 'os_preset_p1', 'Mine (launcher)': 'os_preset_p2',
                               'hdr (launcher)': 'os_preset_p3'})
        self.assertEqual((self.d / 'workspace').read_text(), 'fast')
        self.presets([])
        aw.sync_presets(self.tree, quiet)
        self.assertEqual(json.loads((self.d / 'workspace_list').read_text()), {'Default': 'presets', 'Mine': 'mine'})
        self.assertEqual((self.d / 'workspace').read_text(), 'Default')
        self.assertFalse((self.d / 'os_preset_p1').exists())

    def test_playcheck_is_kept_while_nothing_changed(self):
        for t in ('runtime', 'tools', 'build/plugins'):
            (self.root / t).mkdir(parents=True)
        (self.root / 'runtime' / 'a.c').write_text('1')
        clean = {'needs_build': '', 'needs_build_vanilla': '', 'needs_refresh': '', 'waiting': []}
        os_mods.playcheck_keep(self.tree, True, clean)
        self.assertEqual(os_mods.playcheck_kept(self.tree, True), clean)
        self.assertIsNone(os_mods.playcheck_kept(self.tree, False))
        (self.root / 'runtime' / 'b.c').write_text('2')
        self.assertIsNone(os_mods.playcheck_kept(self.tree, True))
        os_mods.playcheck_keep(self.tree, True, {**clean, 'needs_build': 'why'})
        self.assertIsNone(os_mods.playcheck_kept(self.tree, True))


if __name__ == '__main__':
    unittest.main()
