"""tools/hdr.py, HewDraw Remix as a switch: installed or not, turned on (its mods first in the order,
its stage plugins among the standard ones) and off (they go), removed; the download refused when
the disk hasn't room. On made-up trees, without the real package."""
from pathlib import Path
import io
import json
import os
import shutil
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import hdr  # noqa: E402
import hdr_menu  # noqa: E402
import hdr_queue  # noqa: E402
import mods  # noqa: E402


def arc_config(root, shown=('My Skin', 'Moveset'), workspace='Default'):
    """ARCropolis' settings as it leaves them after a start (one user's folder), and the mods.txt it was shown."""
    import arc_workspace as aw
    d = root / 'dump' / 'skyline' / 'sd' / 'ultimate' / 'arcropolis' / 'config' / '1' / '2'
    d.mkdir(parents=True, exist_ok=True)
    (d / 'version').write_text('"4.1.1"')
    (d / 'workspace').write_text(workspace)
    (d / 'workspace_list').write_text('{"Default":"presets"}')
    (d / 'presets').write_text(json.dumps(sorted(aw.mod_hash(n) for n in shown)))
    (d / 'mod_cache').write_text(json.dumps(sorted(aw.mod_hash(n) for n in shown)))
    (root / 'dump' / 'skyline' / 'mods.txt').write_text(''.join(n + '\n' for n in shown))
    return d


class HdrSwitch(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root / 'mods' / 'My Skin' / 'fighter').mkdir(parents=True)
        self.tree = mods.Tree(str(self.root))
        state = self.tree.load()
        state['mods']['My Skin']['enabled'] = True   # (a folder just found starts off: the user turned it on)
        self.tree.save(state)

    def tearDown(self):
        self.tmp.cleanup()

    def install(self):
        """What download leaves: the three mods, the kept plugins and installed.json."""
        for m in hdr.MODS:
            (self.root / 'mods' / m / 'fighter').mkdir(parents=True)
        keep = self.root / 'dump' / 'hdr' / 'plugins'
        keep.mkdir(parents=True)
        for p in hdr.PLUGINS:
            (keep / p).write_bytes(b'NRO')
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': hdr.VERSION}))

    def plugins(self):
        d = self.root / 'skyline' / 'plugins'
        return sorted(os.listdir(d)) if d.is_dir() else []

    def test_not_installed(self):
        st = hdr.status(self.tree)
        self.assertIsNone(st['installed'])
        self.assertFalse(st['on'])
        with self.assertRaises(hdr.Error):
            hdr.set_on(self.tree, True, lambda s: None)

    def test_on_puts_hdr_first_and_its_plugins_in(self):
        self.install()
        st = hdr.set_on(self.tree, True, lambda s: None)
        self.assertTrue(st['on'])
        state = self.tree.load()
        self.assertEqual(state['order'][:3], list(hdr.MODS))
        self.assertTrue(state['mods']['My Skin']['enabled'])   # (the user's own stay as they are)
        self.assertEqual(self.plugins(), sorted(hdr.PLUGINS))

    def test_off_turns_its_mods_off_and_keeps_the_rest(self):
        self.install()
        hdr.set_on(self.tree, True, lambda s: None)
        (self.root / 'skyline' / 'plugins' / 'libarcropolis.nro').write_bytes(b'NRO')
        st = hdr.set_on(self.tree, False, lambda s: None)
        self.assertFalse(st['on'])
        # (its stage plugins stay while it is installed: the plugins the game is built with don't change with it)
        self.assertEqual(self.plugins(), sorted(['libarcropolis.nro'] + list(hdr.PLUGINS)))
        state = self.tree.load()
        self.assertFalse(any(state['mods'][m]['enabled'] for m in hdr.MODS))
        self.assertTrue(state['mods']['My Skin']['enabled'])

    def test_switched_on_elsewhere_stays_off_in_play(self):
        """HDR's folders switched on by another launcher's resync (not hdr.py on): off again, so Play has no HDR and
        its select screen is not hidden in dump/skyline/hidden.txt."""
        self.install()
        state = self.tree.load()
        for m in hdr.MODS:
            state['mods'][m]['enabled'] = True
        self.tree.save(state)
        state = self.tree.load()
        self.assertFalse(any(state['mods'][m]['enabled'] for m in hdr.MODS))
        self.assertTrue(state['mods']['My Skin']['enabled'])
        with open(self.tree.state_path, encoding='utf-8') as f:   # (written back: a launcher reading the file sees it off)
            saved = json.load(f)
        self.assertFalse(any(saved['mods'][m]['enabled'] for m in hdr.MODS))
        hdr.set_on(self.tree, True, lambda s: None)   # (asked for: HDR with the user's mods)
        self.assertTrue(all(self.tree.load()['mods'][m]['enabled'] for m in hdr.MODS))
        hdr.set_on(self.tree, False, lambda s: None)
        self.assertNotIn('hdr_in_play', self.tree.load())

    def test_remove(self):
        self.install()
        hdr.set_on(self.tree, True, lambda s: None)
        st = hdr.remove(self.tree, lambda s: None)
        self.assertIsNone(st['installed'])
        self.assertFalse(any((self.root / 'mods' / m).exists() for m in hdr.MODS))
        self.assertEqual(self.plugins(), [])
        self.assertEqual(list(self.tree.load()['mods']), ['My Skin'])

    def test_no_room_for_the_download(self):
        full = shutil._ntuple_diskusage(100, 100, 1 << 20)
        with mock.patch.object(hdr.shutil, 'disk_usage', return_value=full), mock.patch.object(hdr, 'fetch_asset') as fetch:
            with self.assertRaises(hdr.Error) as e:
                hdr.download(self.tree, None, lambda s: None)
        fetch.assert_not_called()
        self.assertIn('disk space', str(e.exception))


class HdrOnly(unittest.TestCase):
    """The launcher's HDR mode (hdr.set_only): HDR's mods the only ones on, the community plugins only HDR's,
    and every switch back as it was afterwards; installing from a package already downloaded."""
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        for n in ('My Skin', 'Moveset', 'Off Skin'):
            (self.root / 'mods' / n / 'fighter').mkdir(parents=True)
        self.tree = mods.Tree(str(self.root))
        state = self.tree.load()
        state['mods']['My Skin']['enabled'] = True
        state['mods']['Moveset']['enabled'] = True
        self.tree.save(state)
        plugins = self.root / 'skyline' / 'plugins'
        plugins.mkdir(parents=True)
        for p in ('libarcropolis.nro', 'libsmashline_plugin.nro', 'libthe_csk_collection.nro', 'libone_slot_eff.nro', 'libtraining_modpack.nro'):
            (plugins / p).write_bytes(b'NRO')

    def tearDown(self):
        self.tmp.cleanup()

    def package(self, top, plugin_dir='skyline/plugins'):
        """A made-up switch-package, unpacked at top (the layout of the user's extracted one)."""
        for m in hdr.MODS:
            (top / 'ultimate' / 'mods' / m / 'fighter').mkdir(parents=True)
            (top / 'ultimate' / 'mods' / m / 'fighter' / 'x.bin').write_bytes(m.encode())
        (top / 'ultimate' / 'mods' / 'hdr' / 'ui').mkdir()
        (top / 'ultimate' / 'mods' / 'hdr' / 'ui' / 'hdr_version.txt').write_text('v0.50.11-prerelease\n')
        (top / 'ultimate' / 'stage-alts').mkdir(parents=True)
        (top / 'ultimate' / 'stage-alts' / 'Hashes_all').write_bytes(b'H')
        d = top.joinpath(*plugin_dir.split('/'))
        d.mkdir(parents=True)
        for p in hdr.PLUGINS + ('hdr-launcher.nro', 'libarcropolis.nro', 'libnro_hook.nro'):
            (d / p).write_bytes(b'NRO')

    def enabled(self):
        return {n for n, m in self.tree.load()['mods'].items() if m.get('enabled')}

    def test_install_from_a_folder_one_level_down(self):
        self.package(self.root / 'dl' / 'switch-package')
        st = hdr.install(self.tree, str(self.root / 'dl'), lambda s: None)
        self.assertEqual(st['installed'], 'v0.50.11-prerelease')
        self.assertTrue((self.root / 'mods' / 'hdr-assets' / 'fighter' / 'x.bin').is_file())
        self.assertTrue((self.root / 'dump' / 'skyline' / 'sd' / 'ultimate' / 'stage-alts' / 'Hashes_all').is_file())
        self.assertEqual(sorted(os.listdir(self.root / 'dump' / 'hdr' / 'plugins')), sorted(hdr.PLUGINS))   # (not its launcher, ARCropolis, nro_hook)
        self.assertTrue((self.root / 'dl' / 'switch-package' / 'ultimate' / 'mods' / 'hdr').is_dir())   # (copied, the source kept)
        self.assertFalse(st['on'])

    def test_install_from_the_zip_in_the_console_layout(self):
        self.package(self.root / 'pkg', hdr.PLUGIN_DIR.strip('/'))
        z = self.root / 'switch-package.zip'
        shutil.make_archive(str(z.with_suffix('')), 'zip', self.root / 'pkg')
        st = hdr.install(self.tree, str(z), lambda s: None)
        self.assertEqual(st['installed'], 'v0.50.11-prerelease')
        self.assertEqual(sorted(os.listdir(self.root / 'dump' / 'hdr' / 'plugins')), sorted(hdr.PLUGINS))

    def test_not_a_package(self):
        (self.root / 'empty').mkdir()
        with self.assertRaises(hdr.Error):
            hdr.install(self.tree, str(self.root / 'empty'), lambda s: None)

    def test_only_and_back(self):
        import arc_workspace as aw
        import skyline
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        d = arc_config(self.root)
        before = self.enabled()
        self.assertTrue(hdr.set_only(self.tree, True, lambda s: None))   # (the first time: HDR not shown to ARCropolis yet)
        self.assertEqual(self.enabled(), before)   # (every switch stays)
        self.assertTrue(hdr.status(self.tree)['only'])
        # every plugin: HDR's stage plugins among them, and its nro_hook (OpenSmash had none); its ARCropolis the same as ours
        self.assertEqual(len(skyline.standard(str(self.root))), 8)
        with mock.patch.object(skyline, 'cache_mod_plugins'), mock.patch.object(skyline, 'generate_image', return_value=False), \
                mock.patch.object(skyline, 'module_of', lambda p, src, r, pr: (os.path.basename(src),) * 2):
            skyline.sync(str(self.root), lambda s: None)   # (what the apply does: mods.txt, then the workspaces)
        shown = (self.root / 'dump' / 'skyline' / 'mods.txt').read_text().split()
        self.assertEqual([x for x in shown if x.startswith('hdr')], list(hdr.MODS))
        aw.activate(str(self.root), True)
        self.assertEqual((d / 'workspace').read_text(), 'HDR')
        self.assertEqual(json.loads((d / 'workspace_list').read_text()), {'Default': 'presets', 'HDR': 'hdr_preset'})
        self.assertEqual(set(json.loads((d / 'hdr_preset').read_text())), {aw.mod_hash(m) for m in hdr.MODS})
        self.assertEqual(set(json.loads((d / 'presets').read_text())), {aw.mod_hash(n) for n in ('My Skin', 'Moveset')})
        self.assertTrue({aw.mod_hash(m) for m in hdr.MODS} <= set(json.loads((d / 'mod_cache').read_text())))
        # a mod turned on meanwhile: its switch saved, in the Play workspace, not HDR's
        state = self.tree.load()
        state['mods']['Off Skin']['enabled'] = True
        self.tree.save(state)
        with mock.patch.object(skyline, 'cache_mod_plugins'), mock.patch.object(skyline, 'generate_image', return_value=False), \
                mock.patch.object(skyline, 'module_of', lambda p, src, r, pr: (os.path.basename(src),) * 2):
            skyline.sync(str(self.root), lambda s: None)
        self.assertIn(aw.mod_hash('Off Skin'), json.loads((d / 'presets').read_text()))
        self.assertNotIn(aw.mod_hash('Off Skin'), json.loads((d / 'hdr_preset').read_text()))
        self.assertFalse(hdr.set_only(self.tree, True, lambda s: None))   # (already: nothing to apply)
        applied = json.loads((self.root / 'dump' / 'mods' / 'applied.json').read_text())
        self.assertEqual(applied['mods'], list(hdr.MODS))   # (online: HDR's set)
        self.assertFalse(hdr.set_only(self.tree, False, lambda s: None))   # (no apply: the workspace switched)
        self.assertEqual((d / 'workspace').read_text(), 'Default')
        self.assertFalse(hdr.status(self.tree)['only'])
        applied = json.loads((self.root / 'dump' / 'mods' / 'applied.json').read_text())
        self.assertEqual(set(applied['mods']), {'My Skin', 'Moveset', 'Off Skin'})

    def test_the_setting_makes_the_workspace_without_making_it_active(self):
        """Settings > Mods > HDR on (os_mods.py hdr-setup): ARCropolis' HDR workspace there to pick, Default still active."""
        import arc_workspace as aw
        import skyline
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        d = arc_config(self.root)
        self.assertTrue(hdr.make_workspace(self.tree, lambda s: None))   # (HDR not shown to ARCropolis yet: apply first)
        with mock.patch.object(skyline, 'cache_mod_plugins'), mock.patch.object(skyline, 'generate_image', return_value=False), \
                mock.patch.object(skyline, 'module_of', lambda p, src, r, pr: (os.path.basename(src),) * 2):
            skyline.sync(str(self.root), lambda s: None)
        self.assertFalse(hdr.make_workspace(self.tree, lambda s: None))
        self.assertEqual(json.loads((d / 'workspace_list').read_text()), {'Default': 'presets', 'HDR': 'hdr_preset'})
        self.assertEqual(set(json.loads((d / 'hdr_preset').read_text())), {aw.mod_hash(m) for m in hdr.MODS})
        self.assertNotEqual((d / 'workspace').read_text() if (d / 'workspace').exists() else 'Default', 'HDR')
        self.assertFalse(hdr.status(self.tree)['only'])
        self.assertEqual(self.enabled(), {'My Skin', 'Moveset'})   # (no switch changed)

    def test_the_mode_from_before_the_workspaces_gives_the_switches_back(self):
        arc_config(self.root)
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        state = self.tree.load()
        state['hdr_only'] = {'enabled': {'My Skin': True, 'Moveset': True}, 'hdr_was_on': False, 'mods': list(hdr.MODS),
                             'plugins': ['libarcropolis.nro']}
        for n, m in state['mods'].items():
            m['enabled'] = n in hdr.MODS
        self.tree.save(state)
        self.assertTrue(hdr.set_only(self.tree, True, lambda s: None))
        self.assertEqual(self.enabled(), {'My Skin', 'Moveset'})
        self.assertTrue(self.tree.load()['hdr_only']['workspace'])

    def test_play_after_hdr_mode_has_no_hdr_even_if_it_was_on(self):
        arc_config(self.root)
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        hdr.set_on(self.tree, True, lambda s: None)   # (HDR with the user's mods, from the Mods app)
        hdr.set_only(self.tree, True, lambda s: None)
        hdr.set_only(self.tree, False, lambda s: None)
        # (0.6.2: a start that isn't HDR's - PLAY MODDED, Vanilla - never has HDR: its switch among the mods goes off)
        self.assertEqual(self.enabled(), {'My Skin', 'Moveset'})
        self.assertNotIn('hdr_in_play', self.tree.load())

    def test_only_needs_hdr(self):
        with self.assertRaises(hdr.Error):
            hdr.set_only(self.tree, True, lambda s: None)
        self.assertFalse(hdr.set_only(self.tree, False, lambda s: None))

    def test_first_start_without_arcropolis_settings(self):
        """No settings of ARCropolis' yet (the game never started with mods - the HDR card's first GIOCA): HDR mode's
        first start shows ARCropolis HDR's folders alone, so its first start turns on HDR alone; going back (Play's
        apply) shows the rest again and makes HDR's workspace of its own, HDR left out of Default."""
        import arc_workspace as aw
        import skyline
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        quiet = lambda s: None

        def sync():
            with mock.patch.object(skyline, 'cache_mod_plugins'), mock.patch.object(skyline, 'generate_image', return_value=False), \
                    mock.patch.object(skyline, 'module_of', lambda p, src, r, pr: (os.path.basename(src),) * 2):
                skyline.sync(str(self.root), quiet)
        self.assertTrue(hdr.set_only(self.tree, True, quiet))   # (an apply is due: HDR's folders alone shown)
        self.assertTrue(self.tree.load()['hdr_only'].get('first'))
        sync()
        shown = (self.root / 'dump' / 'skyline' / 'mods.txt').read_text().splitlines()
        self.assertEqual(shown, list(hdr.MODS))   # (the user's own mods not shown this time)
        # the game's first start: ARCropolis makes its settings, everything it sees turned on in Default
        d = arc_config(self.root, shown=tuple(shown))
        self.assertTrue(hdr.set_only(self.tree, True, quiet) is not None)   # (HDR again: "first" kept until Play's apply)
        self.assertTrue(self.tree.load()['hdr_only'].get('first'))
        self.assertTrue(hdr.set_only(self.tree, False, quiet))   # (back: an apply, which shows every folder again)
        sync()
        shown = (self.root / 'dump' / 'skyline' / 'mods.txt').read_text().splitlines()
        # (0.6.2: Play mounts no folder of HDR's; a mod turned off is shown too, its switch in ARCropolis' preset -
        # mods.every_mod_shown)
        self.assertEqual(set(shown), {'My Skin', 'Moveset', 'Off Skin'})
        every = (self.root / 'dump' / 'skyline' / 'mods_all.txt').read_text().splitlines()
        self.assertTrue({'My Skin', 'Moveset'} <= set(every) and set(hdr.MODS) <= set(every))
        self.assertEqual(json.loads((d / 'workspace_list').read_text()), {'Default': 'presets', 'HDR': 'hdr_preset'})
        self.assertEqual(set(json.loads((d / 'hdr_preset').read_text())), {aw.mod_hash(m) for m in hdr.MODS})
        self.assertEqual(set(json.loads((d / 'presets').read_text())), {aw.mod_hash(n) for n in ('My Skin', 'Moveset')})
        self.assertEqual((d / 'workspace').read_text(), 'Default')
        self.assertFalse(hdr.set_only(self.tree, True, quiet))   # (now the workspace: no apply)
        self.assertNotIn('first', self.tree.load()['hdr_only'])
        self.assertEqual((d / 'workspace').read_text(), 'HDR')
        self.assertFalse(hdr.set_only(self.tree, False, quiet))
        self.assertEqual((d / 'workspace').read_text(), 'Default')

    def test_first_start_with_no_other_mods(self):
        """A player with HDR and no mods of their own: ARCropolis' cache holds HDR's folders alone - enough to keep
        the workspace (arc_workspace.form_any)."""
        import arc_workspace as aw
        for n in ('My Skin', 'Moveset', 'Off Skin'):
            shutil.rmtree(self.root / 'mods' / n)
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        d = arc_config(self.root, shown=tuple(hdr.MODS))
        self.assertTrue(aw.ready(str(self.root), [], list(hdr.MODS)))
        self.assertFalse(aw.ready(str(self.root), []))
        hdr.set_only(self.tree, True, lambda s: None)
        self.assertNotIn('first', self.tree.load()['hdr_only'])

    def test_hdr_mode_leaves_the_mods_own_plugins_out(self):
        """A mod's plugin with a name of its own runs whatever ARCropolis' workspace says (Mother Smash FX's: HDR's
        matches crashed in Smashline): in HDR mode the game's list has only the standard plugins and HDR's."""
        import skyline
        arc_config(self.root)
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        sky = self.root / 'dump' / 'skyline'
        (sky / 'plugins_all.txt').write_text('arcropolis\t(standard) libarcropolis.nro\nsmashline\t(standard) libsmashline_plugin.nro\n'
                                             'training_modpack\t(standard) libtraining_modpack.nro\n'
                                             'one_slot_eff\t(standard) libone_slot_eff.nro\nmother_smash_fx\tMother Smash FX\n')
        (sky / 'plugins.txt').write_text('arcropolis\nsmashline\ntraining_modpack\none_slot_eff\nmother_smash_fx\n')
        (self.root / 'dump' / 'hdr' / 'plugins_extra.txt').write_text('one_slot_eff  # picked for HDR mode\n')
        hdr.set_only(self.tree, True, lambda s: None)
        self.assertEqual((sky / 'plugins.txt').read_text().split(), ['arcropolis', 'smashline', 'one_slot_eff'])
        hdr.set_only(self.tree, False, lambda s: None)
        self.assertEqual((sky / 'plugins.txt').read_text().split(),
                         ['arcropolis', 'smashline', 'training_modpack', 'one_slot_eff', 'mother_smash_fx'])
        # Play: HDR's stage plugins out (online, the other player's game has none), unless HDR's switch is on
        (sky / 'plugins_all.txt').write_text('arcropolis\t(standard) libarcropolis.nro\nstage_alts\t(standard) libstage_alts.nro\n'
                                             'stage_config\t(standard) libstage_config.nro\n')
        skyline.write_list(str(self.root), lambda s: None)
        self.assertEqual((sky / 'plugins.txt').read_text().split(), ['arcropolis'])
        hdr.set_on(self.tree, True, lambda s: None)
        skyline.write_list(str(self.root), lambda s: None)
        self.assertEqual((sky / 'plugins.txt').read_text().split(), ['arcropolis', 'stage_alts', 'stage_config'])


    def test_a_plugin_placed_a_second_time_is_still_hdrs(self):
        """(rc.5's reports, 26/12) recomp.py calls a plugin whose name is taken stage_alts_: HDR mode keeps it, and Play
        leaves it out, as under its own name. A mod's plugin of such a name is not let into HDR mode."""
        import skyline
        sky = self.root / 'dump' / 'skyline'
        sky.mkdir(parents=True, exist_ok=True)
        (sky / 'plugins_all.txt').write_text('arcropolis\t(standard) libarcropolis.nro\nsmashline_\t(standard) libsmashline_plugin.nro\n'
                                             'stage_alts__\t(standard) libstage_alts.nro\nnro_hook_\tSome Mod\nthe_csk_collection_\t(standard) libthe_csk_collection.nro\n')
        listed = lambda: (sky / 'plugins.txt').read_text().split()
        state = self.tree.load()
        state['hdr_only'] = {'workspace': True}
        self.tree.save(state)
        skyline.write_list(str(self.root), lambda s: None)
        self.assertEqual(listed(), ['arcropolis', 'smashline_', 'stage_alts__'])
        state.pop('hdr_only')
        self.tree.save(state)
        with mock.patch.object(mods, 'hdr_seen', return_value=list(hdr.MODS)):
            skyline.write_list(str(self.root), lambda s: None)
        self.assertEqual(listed(), ['arcropolis', 'smashline_', 'nro_hook_', 'the_csk_collection_'])
        # (the game keeps its own stand-in out when the real Smashline is listed, under either name)
        source = (ROOT / 'runtime' / 'hle_skyline.c').read_text(encoding='utf-8')
        self.assertIn('strncmp(line, "smashline", 9) && !line[9 + strspn(line + 9, "_")]', source)
    def test_os_mods_switches_play_mods_in_hdr_mode(self):
        import os_mods
        arc_config(self.root)
        self.package(self.root / 'pkg')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        hdr.set_only(self.tree, True, lambda s: None)
        os_mods.set_switches(self.tree, ['Off Skin'], True)   # (Play's set: HDR's workspace doesn't have it)
        self.assertIn('Off Skin', self.enabled())

    def test_a_newer_standard_plugin_in_the_package_replaces_opensmash_s(self):
        self.package(self.root / 'pkg')
        d = self.root / 'pkg' / 'skyline' / 'plugins'
        (d / 'libarcropolis.nro').write_bytes(b'\0ARCropolis v4.2.0\0')
        (d / 'libsmashline_plugin.nro').write_bytes(b'\0smashline 1.9.0\0')
        std = self.root / 'skyline' / 'plugins'
        (std / 'libarcropolis.nro').write_bytes(b'\0ARCropolis v4.1.1\0')
        (std / 'libsmashline_plugin.nro').write_bytes(b'\0smashline 2.0.0\0')
        hdr.install(self.tree, str(self.root / 'pkg'), lambda s: None)
        self.assertEqual((std / 'libarcropolis.nro').read_bytes(), b'\0ARCropolis v4.2.0\0')   # (newer: HDR's)
        self.assertEqual((std / 'libsmashline_plugin.nro').read_bytes(), b'\0smashline 2.0.0\0')   # (older: ours)
        hdr.remove(self.tree, lambda s: None)
        self.assertEqual((std / 'libarcropolis.nro').read_bytes(), b'\0ARCropolis v4.1.1\0')   # (ours back)


class Stopped(BaseException):
    """The launcher's Cancel (the process killed): nothing after it runs, no except clause catches it."""


class HdrStoppedHalfWay(unittest.TestCase):
    """An install over an HDR already there, stopped at the download, at the unpacking and during the folders'
    swap (13/12: a Cancel there left mods/hdr and hdr-assets gone): the next HDR job or status finds either the HDR
    from before or the new one whole, never half. A made-up package of a few files."""
    def setUp(self):
        import zipfile
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.tree = mods.Tree(str(self.root))
        (self.root / 'skyline' / 'plugins').mkdir(parents=True)
        (self.root / 'skyline' / 'plugins' / 'libarcropolis.nro').write_bytes(b'NRO')
        old = self.root / 'old'
        HdrOnly.package(self, old)
        (old / 'ultimate' / 'mods' / 'hdr' / 'ui' / 'hdr_version.txt').write_text('v0.50.11\n')
        hdr.install(self.tree, str(old), lambda s: None)
        self.assertEqual(hdr.installed(self.tree), 'v0.50.11')
        new = self.root / 'newpkg'
        HdrOnly.package(self, new, hdr.PLUGIN_DIR.strip('/'))
        for m in hdr.MODS:
            (new / 'ultimate' / 'mods' / m / 'fighter' / 'x.bin').write_bytes(b'NEW ' + m.encode())
        self.zip = self.root / 'switch-package.zip'
        shutil.make_archive(str(self.zip.with_suffix('')), 'zip', new)
        self.pin = {'version': 'v0.50.12', 'package': {'name': 'switch-package.zip', 'url': 'https://example/p.zip',
                                                       'size': 1, 'sha256': '0' * 64}, 'deltas': []}

    def tearDown(self):
        self.tmp.cleanup()

    def files(self):
        return {m: (self.root / 'mods' / m / 'fighter' / 'x.bin').read_bytes() if (self.root / 'mods' / m / 'fighter' / 'x.bin').is_file() else None
                for m in hdr.MODS}

    def old_whole(self):
        self.assertEqual(self.files(), {m: m.encode() for m in hdr.MODS})
        self.assertEqual(hdr.installed(self.tree), 'v0.50.11')
        self.assertEqual(sorted(os.listdir(self.root / 'dump' / 'hdr' / 'plugins')), sorted(hdr.PLUGINS))
        self.assertTrue((self.root / 'dump' / 'skyline' / 'sd' / 'ultimate' / 'stage-alts' / 'Hashes_all').is_file())
        self.assertFalse(any(p.name.endswith(hdr.OLD) for p in (self.root / 'mods').iterdir()))
        self.assertFalse(os.path.exists(hdr.journal_path(self.tree)))

    def new_whole(self):
        self.assertEqual(self.files(), {m: b'NEW ' + m.encode() for m in hdr.MODS})
        self.assertEqual(hdr.installed(self.tree), 'v0.50.12')
        self.assertFalse(any(p.name.endswith(hdr.OLD) for p in (self.root / 'mods').iterdir()))
        self.assertFalse(os.path.exists(hdr.journal_path(self.tree)))

    def fetch(self, info, target, progress=None, log=None, **k):
        shutil.copyfile(self.zip, target)

    def dead(self):
        """The stopped process is gone: its id in the journal no longer runs."""
        path = hdr.journal_path(self.tree)
        if os.path.exists(path):
            j = json.loads(Path(path).read_text())
            j['pid'] = 0
            Path(path).write_text(json.dumps(j))

    def test_stopped_while_downloading(self):
        def fetch(*a, **k):
            raise Stopped()
        with mock.patch.object(hdr, 'fetch_asset', fetch), self.assertRaises(Stopped):
            hdr.download(self.tree, log=lambda s: None, pin=self.pin)
        hdr.status(self.tree)
        self.old_whole()

    def test_stopped_while_unpacking(self):
        real = __import__('zipfile').ZipFile.extract
        calls = [0]

        def extract(z, *a, **k):
            calls[0] += 1
            if calls[0] == 3:
                raise Stopped()
            return real(z, *a, **k)
        with mock.patch.object(hdr, 'fetch_asset', self.fetch), mock.patch('zipfile.ZipFile.extract', extract), self.assertRaises(Stopped):
            hdr.download(self.tree, log=lambda s: None, pin=self.pin)
        hdr.status(self.tree)
        self.old_whole()
        with mock.patch.object(hdr, 'fetch_asset', self.fetch):   # (the next try installs it whole)
            hdr.download(self.tree, log=lambda s: None, pin=self.pin)
        self.new_whole()

    def test_stopped_during_the_swap_at_every_step(self):
        real = hdr._rename
        steps = 2 * (len(hdr.MODS) + len(hdr.SD) + 1)
        for stop in range(1, steps + 1):
            with self.subTest(stop=stop):
                n = [0]

                def rename(src, dst, *a):
                    n[0] += 1
                    if n[0] == stop:
                        raise Stopped()
                    return real(src, dst, *a)
                with mock.patch.object(hdr, 'fetch_asset', self.fetch), mock.patch.object(hdr, '_rename', rename), \
                        self.assertRaises(Stopped):
                    hdr.download(self.tree, log=lambda s: None, pin=self.pin)
                self.assertTrue(os.path.exists(hdr.journal_path(self.tree)))
                self.assertFalse(any(n.endswith(hdr.OLD) for n in self.tree.load()['mods']))   # (never listed as a mod)
                hdr.status(self.tree)   # (a status of the running job undoes nothing)
                self.assertTrue(os.path.exists(hdr.journal_path(self.tree)))
                self.dead()
                hdr.status(self.tree)   # (the launcher's next look: the HDR from before back)
                self.old_whole()

    def test_stopped_after_the_swap_is_finished(self):
        def finish(tree, journal, log=print):
            raise Stopped()
        with mock.patch.object(hdr, 'fetch_asset', self.fetch), mock.patch.object(hdr, '_finish', finish), \
                self.assertRaises(Stopped):
            hdr.download(self.tree, log=lambda s: None, pin=self.pin)
        self.dead()
        hdr.status(self.tree)
        self.new_whole()

    def test_a_fresh_install_stopped_in_the_swap_leaves_none(self):
        hdr.remove(self.tree, lambda s: None)
        n = [0]
        real = hdr._rename

        def rename(src, dst, *a):
            n[0] += 1
            if n[0] == 2:
                raise Stopped()
            return real(src, dst, *a)
        with mock.patch.object(hdr, 'fetch_asset', self.fetch), mock.patch.object(hdr, '_rename', rename), self.assertRaises(Stopped):
            hdr.download(self.tree, log=lambda s: None, pin=self.pin)
        self.dead()
        hdr.status(self.tree)
        self.assertEqual(self.files(), {m: None for m in hdr.MODS})
        self.assertIsNone(hdr.installed(self.tree))


class HdrMotion(unittest.TestCase):
    """tools/hdr_motion.py: HDR's motion_patch.yaml applied to the game's motion lists ahead of time (on the
    console its plugin does it as the lists load; here that never ran, and HDR's new moves T-posed)."""
    PATCH = """\
# Ridley
attack_air_lw:
  extra:
    cancel_frame: 40   # (a comment)
special_air_lw_pogo:
  game_script: game_specialairlwpogo
  flags:
    loop: false
    unk_80: true
  blend_frames: 0
  animations:
  - name: d03specialairlwpogo.nuanmb
  scripts:
  - expression_specialairlwpogo
  - sound_specialairlwpogo
  extra:
    intangible_start_frame: 0
    intangible_end_frame: 0
    cancel_frame: 70
    freeze_during_hitstop: false
wait:
  flags:
    loop: true
attack_air_lw:
  extra:
    cancel_frame: 41
"""

    def setUp(self):
        import hdr_motion
        self.hm = hdr_motion
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root / 'mods' / 'My Skin' / 'fighter').mkdir(parents=True)
        self.tree = mods.Tree(str(self.root))
        for m in hdr.MODS:
            (self.root / 'mods' / m / 'fighter').mkdir(parents=True)
        body = self.root / 'mods' / 'hdr' / 'fighter' / 'ridley' / 'motion' / 'body'
        body.mkdir(parents=True)
        (body / 'motion_patch.yaml').write_text(self.PATCH)
        anims = self.root / 'mods' / 'hdr-assets' / 'fighter' / 'ridley' / 'motion' / 'body' / 'c00'
        anims.mkdir(parents=True)
        (anims / 'd03specialairlwpogo.nuanmb').write_bytes(b'ANIM')
        keep = self.root / 'dump' / 'hdr' / 'plugins'
        keep.mkdir(parents=True)
        for p in hdr.PLUGINS:
            (keep / p).write_bytes(b'NRO')
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': hdr.VERSION}))
        h = hdr_motion.hash40
        m = hdr_motion.default_motion
        wait = dict(m(), game_script=h('game_wait'), animations=[(h('a00wait1.nuanmb'), 0)])
        air = dict(m(), game_script=h('game_attackairlw'), flags=0x80, animations=[(h('c05attackairlw.nuanmb'), 1)],
                   scripts=[h('effect_attackairlw'), h('sound_attackairlw')], extra=(0, 0, 54, False))
        arc_config(self.root, ('My Skin',))
        self.vanilla = hdr_motion.write(h('fighter/ridley/motion/body'), {h('wait'): wait, h('attack_air_lw'): air})
        self.asked = []

        def get(path):
            self.asked.append(path)
            return self.vanilla if path == 'fighter/ridley/motion/body/c00/motion_list.bin' else None
        self.games = mock.patch.object(hdr_motion, 'game_files', lambda tree: get)
        self.games.start()

    def tearDown(self):
        self.games.stop()
        self.tmp.cleanup()

    def enabled(self):
        return {n for n, m in self.tree.load()['mods'].items() if m.get('enabled')}

    def test_the_file_format_round_trips(self):
        path, motions = self.hm.read(self.vanilla)
        self.assertEqual(self.hm.write(path, motions), self.vanilla)

    def test_the_patch_as_the_console_applies_it(self):
        h = self.hm.hash40
        _path, motions = self.hm.read(self.vanilla)
        new = self.hm.apply(motions, self.hm.load_patch(self.PATCH))
        self.assertEqual(list(new), sorted(new))   # (sorted by hash40, as motion-patch leaves it)
        pogo = new[h('special_air_lw_pogo')]   # (a new move: its animation, scripts and frame data)
        self.assertEqual(pogo['game_script'], h('game_specialairlwpogo'))
        self.assertEqual(pogo['animations'], [(h('d03specialairlwpogo.nuanmb'), 0)])
        self.assertEqual(pogo['scripts'], [h('expression_specialairlwpogo'), h('sound_specialairlwpogo')])
        self.assertEqual(pogo['flags'], 0x80)
        self.assertEqual(pogo['extra'], (0, 0, 70, False))
        air = new[h('attack_air_lw')]   # (a key twice: the last one; the rest of the motion as it was)
        self.assertEqual(air['extra'], (0, 0, 41, False))
        self.assertEqual(air['animations'], [(h('c05attackairlw.nuanmb'), 1)])
        self.assertEqual(new[h('wait')]['flags'], 0x2)   # (one flag changed, the others kept)

    def test_remove_leaves_a_default_motion_as_motion_patch_does(self):
        h = self.hm.hash40
        _path, motions = self.hm.read(self.vanilla)
        new = self.hm.apply(motions, self.hm.load_patch("wait:\n  remove: true\n"))
        self.assertEqual(new[h('wait')], self.hm.default_motion())

    def test_hdr_mode_writes_and_turns_on_the_motion_lists(self):
        self.assertTrue(hdr.set_only(self.tree, True, lambda s: None))
        lists = self.root / 'mods' / 'hdr-motion' / 'fighter' / 'ridley' / 'motion' / 'body'
        self.assertEqual(sorted(os.listdir(lists)), [f'c{i:02d}' for i in range(8)])
        _p, motions = self.hm.read((lists / 'c03' / 'motion_list.bin').read_bytes())
        self.assertIn(self.hm.hash40('special_air_lw_pogo'), motions)
        self.assertEqual(self.tree.load()['order'][:4], list(hdr.MODS) + ['hdr-motion'])   # (after HDR's: it wins)
        self.assertIn('hdr-motion', mods.hdr_seen(self.tree))   # (shown to ARCropolis with HDR's, in its workspace)
        self.assertFalse(hdr.bake_motion(self.tree, lambda s: None))   # (as it is: not written again)
        n = len(self.asked)
        y = self.root / 'mods' / 'hdr' / 'fighter' / 'ridley' / 'motion' / 'body' / 'motion_patch.yaml'
        y.write_text(self.PATCH + "fall:\n  blend_frames: 3\n")
        self.assertTrue(hdr.bake_motion(self.tree, lambda s: None))   # (HDR updated: again)
        self.assertGreater(len(self.asked), n)
        self.assertFalse(hdr.set_only(self.tree, False, lambda s: None))
        self.assertNotIn('hdr-motion', self.enabled())   # (Play: off with HDR's mods)

    def test_already_in_hdr_mode_before_this(self):
        """HDR mode switched on by an OpenSmash without hdr_motion.py: hdr-only on writes the lists and allows them."""
        import os_mods
        state = self.tree.load()
        state['hdr_only'] = {'enabled': {}, 'hdr_was_on': False, 'mods': list(hdr.MODS), 'plugins': ['libarcropolis.nro']}
        for m in hdr.MODS:
            state['mods'][m]['enabled'] = True
        self.tree.save(state)
        with mock.patch.object(mods, 'apply') as applied, mock.patch.object(os_mods, 'ROOT', str(self.root)), \
                mock.patch.object(sys, 'stdout'):
            os_mods.main(['os_mods.py', 'hdr-only', 'on'])
        self.assertTrue(applied.called)
        self.assertIn('hdr-motion', mods.hdr_seen(self.tree))
        self.assertTrue(self.tree.load()['hdr_only']['workspace'])


class HdrQuickplayMenu(unittest.TestCase):
    """tools/hdr_menu.py: HDR's online pop-up's Smash starts Quickplay."""
    SCRIPT = ("local value = {}\n"
              "    self.selector_initial_id = button.ONLINE_MELEE_ROOM\n"
              '    self.button_table[button.ONLINE_MELEE_ROOM] = {\n        parts = "set_parts_btn_00",\n        sequence = SEQUENCE_ONLINE_MELEE_ROOM\n    }\n'
              '    self.footer_table[button.ONLINE_MELEE_ROOM] = {\n        label = "mnu_onl_mel_top_help_room"\n    }\n')

    def test_smash_starts_quickplay(self):
        out = hdr_menu.patch_script(self.SCRIPT)
        self.assertIn("sequence = SEQUENCE_ONLINE_MELEE_ANYONE", out)
        self.assertNotIn("SEQUENCE_ONLINE_MELEE_ROOM", out)
        self.assertIn('"mnu_onl_mel_top_help_any"', out)
        self.assertIsNone(hdr_menu.patch_script(out))
        with self.assertRaises(hdr_menu.Error):
            hdr_menu.patch_script("local value = {}\n")

    def tree(self, root, script):
        tree = mods.Tree(root)
        Path(root, *hdr.QUICKPLAY_SETTING).parent.mkdir(parents=True, exist_ok=True)
        Path(root, *hdr.QUICKPLAY_SETTING).write_text("on\n")
        lua = Path(tree.mods, *hdr_menu.SCRIPT)
        lua.parent.mkdir(parents=True)
        lua.write_text(script, encoding="utf-8")
        return tree, lua

    def test_on_and_off(self):
        with tempfile.TemporaryDirectory() as root:
            tree, lua = self.tree(root, self.SCRIPT)
            self.assertTrue(hdr.quickplay(tree, lambda s: None))
            self.assertIn("SEQUENCE_ONLINE_MELEE_ANYONE", lua.read_text(encoding="utf-8"))
            self.assertFalse(hdr.quickplay(tree, lambda s: None))
            self.assertTrue(hdr_menu.restore(root, tree.mods, lambda s: None))
            self.assertEqual(lua.read_text(encoding="utf-8"), self.SCRIPT)

    def test_the_earlier_version_is_undone(self):
        with tempfile.TemporaryDirectory() as root:
            tree, lua = self.tree(root, hdr_menu.OLD_MARK + "the earlier version's\n")
            keep = Path(root, "dump", "hdr", "menu_original")
            keep.mkdir(parents=True)
            (keep / "main_menu_layer_online.lua").write_text(self.SCRIPT, encoding="utf-8")
            lay = Path(tree.mods, *hdr_menu.LAYOUT)
            lay.parent.mkdir(parents=True)
            lay.write_bytes(b"SARC" + bytes(64) + hdr_menu.OLD_LAYOUT_PART)
            (keep / "layout.arc").write_bytes(b"SARC HDR's own")
            self.assertTrue(hdr.quickplay(tree, lambda s: None))
            self.assertEqual(lay.read_bytes(), b"SARC HDR's own")
            self.assertFalse((keep / "layout.arc").exists())
            text = lua.read_text(encoding="utf-8")
            self.assertTrue(text.startswith(hdr_menu.MARK))
            self.assertIn("SEQUENCE_ONLINE_MELEE_ANYONE", text)
            self.assertEqual((keep / "main_menu_layer_online.lua").read_text(encoding="utf-8"), self.SCRIPT)

    def test_on_unless_turned_off(self):
        """(0.6.0) on by default (HDR mode sets HDR's own lobby code with it: tools/hdr_queue.py); `quickplay off` keeps it off."""
        with tempfile.TemporaryDirectory() as root:
            tree, lua = self.tree(root, self.SCRIPT)
            Path(root, *hdr.QUICKPLAY_SETTING).write_text("off\n")
            self.assertFalse(hdr.quickplay(tree, lambda s: None))
            self.assertEqual(lua.read_text(encoding="utf-8"), self.SCRIPT)
            Path(root, *hdr.QUICKPLAY_SETTING).unlink()
            self.assertTrue(hdr.quickplay(tree, lambda s: None))
            self.assertIn("SEQUENCE_ONLINE_MELEE_ANYONE", lua.read_text(encoding="utf-8"))

    def test_a_script_it_does_not_know_is_left_alone(self):
        with tempfile.TemporaryDirectory() as root:
            tree, lua = self.tree(root, "local value = {}\n")
            said = []
            self.assertFalse(hdr.quickplay(tree, said.append))
            self.assertEqual(lua.read_text(encoding="utf-8"), "local value = {}\n")
            self.assertTrue(said)

class HdrQueue(unittest.TestCase):
    """(0.6.0) tools/hdr_queue.py: HDR mode plays Quickplay on HDR's own lobby code (hdr1 NA, hdr2 EU, hdr3 SA: the
    convention of HDR's community, zigzagulouszagger), and every other mode on the lobby from before."""
    LOBBY = hdr_queue.OFFICIAL_LOBBY

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        (self.root / 'config').mkdir()
        (self.root / 'config' / 'version.ini').write_text('[v]\n')
        self.server = self.root / 'config' / 'online_server.txt'
        self.server.write_text('# the lobby\nauto\n')

    def tearDown(self):
        self.tmp.cleanup()

    def line(self):
        return [x for x in self.server.read_text().splitlines() if x and not x.startswith('#')][0]

    def region(self, auto=None, chosen=None):
        if auto:
            (self.root / 'config' / 'server_region_auto.txt').write_text(auto + ' 31 1765700000\n')
        if chosen:
            (self.root / 'config' / 'server_region.txt').write_text(chosen + '\n')

    def test_codes_by_region(self):
        self.assertEqual(hdr_queue.code(str(self.root)), 'hdr2')   # (nothing known: EU, the game's own fallback)
        self.region(auto='na-east')
        self.assertEqual(hdr_queue.code(str(self.root)), 'hdr1')
        self.region(chosen='sa')   # (a region picked wins over Auto's last pick)
        self.assertEqual(hdr_queue.code(str(self.root)), 'hdr3')

    def test_enter_and_leave_put_the_line_back(self):
        self.region(auto='eu')
        st = hdr_queue.enter(str(self.root), lambda s: None)
        self.assertEqual(self.line(), self.LOBBY + ' hdr2')
        self.assertEqual(st, {'kind': 'queue', 'code': 'hdr2', 'region': 'eu'})
        self.assertTrue(self.server.read_text().startswith('# the lobby\n'))   # (comments kept)
        hdr_queue.enter(str(self.root), lambda s: None)   # (again: the same)
        self.assertEqual(self.line(), self.LOBBY + ' hdr2')
        self.assertTrue(hdr_queue.leave(str(self.root), lambda s: None))
        self.assertEqual(self.line(), 'auto')
        self.assertFalse((self.root / 'dump' / 'hdr' / 'queue.json').exists())
        self.assertFalse(hdr_queue.leave(str(self.root), lambda s: None))   # (nothing to do)
        self.assertEqual(self.line(), 'auto')

    def test_a_region_changed_in_hdr_mode_gets_its_code(self):
        self.region(chosen='eu')
        hdr_queue.enter(str(self.root), lambda s: None)
        self.region(chosen='na-east')
        hdr_queue.enter(str(self.root), lambda s: None)
        self.assertEqual(self.line(), self.LOBBY + ' hdr1')
        hdr_queue.leave(str(self.root), lambda s: None)
        self.assertEqual(self.line(), 'auto')

    def test_the_players_own_choices_are_kept(self):
        for line, kind in ((self.LOBBY + ' friends', 'own'), ('myserver.example:39420', 'none'), ('lan', 'none'), ('off', 'none')):
            self.server.write_text(line + '\n')
            st = hdr_queue.enter(str(self.root), lambda s: None)
            self.assertEqual(self.line(), line)
            self.assertEqual(st['kind'], kind)
            self.assertFalse(hdr_queue.leave(str(self.root), lambda s: None))
            self.assertEqual(self.line(), line)

    def test_a_choice_made_in_hdr_mode_stays(self):
        hdr_queue.enter(str(self.root), lambda s: None)
        self.server.write_text(self.LOBBY + ' friends\n')   # (the game's settings menu, meanwhile)
        self.assertFalse(hdr_queue.leave(str(self.root), lambda s: None))
        self.assertEqual(self.line(), self.LOBBY + ' friends')
        self.assertFalse((self.root / 'dump' / 'hdr' / 'queue.json').exists())

    def test_the_port_folder_before_config_exists(self):
        (self.root / 'config' / 'version.ini').unlink()
        top = self.root / 'online_server.txt'
        top.write_text('auto\n')
        hdr_queue.enter(str(self.root), lambda s: None)
        self.assertEqual(top.read_text().strip(), self.LOBBY + ' hdr2')
        self.assertEqual(self.line(), 'auto')   # (config/'s is not the game's yet: untouched)
        hdr_queue.leave(str(self.root), lambda s: None)
        self.assertEqual(top.read_text().strip(), 'auto')

    def test_hdr_mode_sets_it_and_every_other_mode_takes_it_back(self):
        """hdr.set_only (os_mods.py hdr-only on|off: the HDR card's PLAY, and Vanilla / Play / Ranked after it)."""
        tree = mods.Tree(str(self.root))
        with mock.patch.object(hdr, 'installed', return_value='v0.50.12'), \
                mock.patch.object(hdr, 'bake_motion', return_value=False), mock.patch.object(hdr, 'stage_plugins', return_value=False), \
                mock.patch.object(hdr, 'quickplay'), mock.patch.object(hdr, '_plugin_list', return_value=False), \
                mock.patch.object(hdr, '_shown', return_value=None), mock.patch('arc_workspace.ready', return_value=True), \
                mock.patch('arc_workspace.activate', return_value=True), mock.patch('arc_workspace.active_is', return_value=True):
            hdr.set_only(tree, True, lambda s: None)
            self.assertEqual(self.line(), self.LOBBY + ' hdr2')
            self.assertEqual(hdr.status(tree)['quickplay'], {'kind': 'queue', 'code': 'hdr2', 'region': 'eu'})
            hdr.set_only(tree, False, lambda s: None)
            self.assertEqual(self.line(), 'auto')   # (Vanilla / Play: the public queue, never HDR's)
            Path(self.root, *hdr.QUICKPLAY_SETTING).parent.mkdir(parents=True, exist_ok=True)
            Path(self.root, *hdr.QUICKPLAY_SETTING).write_text('off\n')   # (`hdr.py quickplay off`: no code either)
            hdr.set_only(tree, True, lambda s: None)
            self.assertEqual(self.line(), 'auto')
            self.assertFalse(hdr.status(tree)['quickplay'])


class ArcWorkspace(unittest.TestCase):
    """tools/arc_workspace.py: the hashes as smash-arc's hash40, and the folder names as the runtime shows them."""
    def test_hash40(self):
        import arc_workspace as aw
        self.assertEqual(aw.hash40('motion'), (6 << 32) | __import__('zlib').crc32(b'motion'))
        self.assertEqual(aw.flat('Pack/(Moveset) X'), 'Pack - (Moveset) X')
        self.assertEqual(aw.flat('.hdr-shares'), 'WindowSmash hdr-shares')

    def test_hands_off_a_cache_it_cannot_read(self):
        import arc_workspace as aw
        with tempfile.TemporaryDirectory() as t:
            d = Path(t) / 'dump' / 'skyline' / 'sd' / 'ultimate' / 'arcropolis' / 'config' / '1' / '2'
            d.mkdir(parents=True)
            (d / 'version').write_text('x')
            (d / 'workspace_list').write_text('{"Default":"presets"}')
            (d / 'mod_cache').write_text('[1, 2, 3]')
            self.assertEqual(aw.prepare(t, ['hdr'], ['hdr', 'My Skin'], False, lambda s: None), [])
            self.assertFalse((d / 'hdr_preset').exists())

    def test_the_spelling_the_cache_holds_is_used(self):
        import arc_workspace as aw
        form = aw.FORMS[1]
        with tempfile.TemporaryDirectory() as t:
            d = Path(t) / 'dump' / 'skyline' / 'sd' / 'ultimate' / 'arcropolis' / 'config' / '1' / '2'
            d.mkdir(parents=True)
            (d / 'version').write_text('x')
            (d / 'workspace').write_text('Default')
            (d / 'workspace_list').write_text('{"Default":"presets"}')
            (d / 'presets').write_text(json.dumps([aw.mod_hash('My Skin', form), aw.mod_hash('hdr', form)]))
            (d / 'mod_cache').write_text(json.dumps([aw.mod_hash('My Skin', form)]))
            self.assertTrue(aw.ready(t, ['My Skin']))
            self.assertEqual(len(aw.prepare(t, ['hdr'], ['hdr', 'My Skin', 'New'], False, lambda s: None)), 1)
            self.assertEqual(json.loads((d / 'hdr_preset').read_text()), [aw.mod_hash('hdr', form)])
            self.assertEqual(set(json.loads((d / 'presets').read_text())), {aw.mod_hash(n, form) for n in ('My Skin', 'New')})
            self.assertTrue(aw.activate(t, True))
            self.assertEqual((d / 'workspace').read_text(), 'HDR')
            self.assertTrue(aw.activate(t, False))
            self.assertEqual((d / 'workspace').read_text(), 'Default')


class HdrUpdate(unittest.TestCase):
    """hdr.check / hdr.update: a newer prerelease on HDR's releases page, its upgrade package (to-beta.zip) over the
    release before it, the whole package otherwise. The page and the downloads are made up."""
    def setUp(self):
        import zipfile
        self.zipfile = zipfile
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.tree = mods.Tree(str(self.root))
        for m in hdr.MODS:
            (self.root / 'mods' / m / 'fighter').mkdir(parents=True)
            (self.root / 'mods' / m / 'fighter' / 'x.bin').write_bytes(b'old')
        (self.root / 'mods' / 'hdr' / 'fighter' / 'gone.bin').write_bytes(b'old')
        keep = self.root / 'dump' / 'hdr' / 'plugins'
        keep.mkdir(parents=True)
        for p in hdr.PLUGINS:
            (keep / p).write_bytes(b'NRO')
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.50.10-prerelease'}))
        self.zips = {}

    def tearDown(self):
        self.tmp.cleanup()

    def delta(self, name='to-beta.zip'):
        path = self.root / name
        with self.zipfile.ZipFile(path, 'w') as z:
            z.writestr('ultimate/mods/hdr/fighter/x.bin', b'new')
            z.writestr('ultimate/mods/hdr/ui/hdr_version.txt', 'v0.50.11-prerelease\n')
            z.writestr('ultimate/mods/hdr-stages/fighter/y.bin', b'added')
            z.writestr(hdr.PLUGIN_DIR + 'libstage_alts.nro', b'NRO2')
            z.writestr(hdr.PLUGIN_DIR + 'hdr-launcher.nro', b'NOT US')
            z.writestr('deletions.json', json.dumps(['sd:/ultimate/mods/hdr/fighter/gone.bin', 'sd:/atmosphere/../../evil']))
        return path

    def pin(self, delta=True, deletions=False):
        """A pin for v0.50.11 (tools/hdr_pin.json's layout), with a delta package over v0.50.10."""
        mk = lambda n: {'name': n, 'url': 'https://example/' + n, 'size': 0, 'sha256': '0' * 64}
        d = dict(mk('to-beta.zip'), **{'from': 'v0.50.10-prerelease'})
        if deletions:
            d['deletions'] = mk('deleted_files.json')
        return {'version': 'v0.50.11-prerelease', 'package': mk('switch-package.zip'), 'deltas': [d] if delta else []}

    def test_check(self):
        c = hdr.check(self.tree, self.pin())
        self.assertTrue(c['newer'])
        self.assertTrue(c['delta'])
        self.assertEqual(c['asset'], 'to-beta.zip')
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.50.9-prerelease'}))
        c = hdr.check(self.tree, self.pin())
        self.assertFalse(c['delta'])   # (not the release the delta starts from: the whole package)
        self.assertEqual(c['asset'], 'switch-package.zip')
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.50.11-prerelease'}))
        self.assertFalse(hdr.check(self.tree, self.pin())['newer'])

    def test_check_offers_the_pin_also_when_the_install_is_newer(self):
        """Everyone online plays the pinned HDR: a newer one installed (by hand, say) is brought back to it."""
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.51.0'}))
        c = hdr.check(self.tree, self.pin())
        self.assertTrue(c['newer'])
        self.assertFalse(c['delta'])

    def test_the_same_number_from_another_channel_is_updated(self):
        """installed.json keeps the pinned package's checksum: HDR-PreReleases' v0.50.11 against a pin of HDR-Releases'
        v0.50.11 (same number, other files) is an update; the pin's own is not."""
        pin = self.pin(delta=False)
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.50.11-prerelease', 'pin': '1' * 64}))
        self.assertTrue(hdr.check(self.tree, pin)['newer'])
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': 'v0.50.11', 'pin': '0' * 64}))
        self.assertFalse(hdr.check(self.tree, pin)['newer'])

    def test_the_pin_file_shipped(self):
        pin = hdr.load_pin()
        self.assertEqual(hdr.VERSION, pin['version'])
        self.assertTrue(pin['package']['url'].startswith('https://github.com/HDR-Development/HDR-Releases/releases/download/'))   # (the stable release)
        self.assertIn(pin['version'], pin['package']['url'])
        self.assertEqual(len(pin['package']['sha256']), 64)
        self.assertGreater(pin['package']['size'], 1 << 30)

    def test_update_with_the_upgrade_package(self):
        src = self.delta()

        def fetch(info, target, progress=None, log=None, **k):
            shutil.copyfile(src, target)
        with mock.patch.object(hdr, 'fetch_asset', fetch), mock.patch.object(hdr, 'bake_motion'):
            self.assertTrue(hdr.update(self.tree, None, lambda s: None, self.pin()))
        self.assertEqual((self.root / 'mods' / 'hdr' / 'fighter' / 'x.bin').read_bytes(), b'new')
        self.assertEqual((self.root / 'mods' / 'hdr-assets' / 'fighter' / 'x.bin').read_bytes(), b'old')   # (unchanged)
        self.assertTrue((self.root / 'mods' / 'hdr-stages' / 'fighter' / 'y.bin').is_file())
        self.assertFalse((self.root / 'mods' / 'hdr' / 'fighter' / 'gone.bin').exists())
        self.assertEqual((self.root / 'dump' / 'hdr' / 'plugins' / 'libstage_alts.nro').read_bytes(), b'NRO2')
        self.assertEqual((self.root / 'skyline' / 'plugins' / 'libstage_alts.nro').read_bytes(), b'NRO2')
        self.assertFalse((self.root / 'skyline' / 'plugins' / 'hdr-launcher.nro').exists())
        self.assertEqual(hdr.installed(self.tree), 'v0.50.11-prerelease')
        self.assertFalse(list((self.root / 'dump' / 'hdr').glob('update-*.zip')))

    def test_the_release_s_deleted_files_list(self):
        """The release's deleted-files JSON (pinned beside the delta): those files removed from HDR's folders."""
        src = self.delta()
        (self.root / 'mods' / 'hdr-assets' / 'fighter' / 'old.nuanmb').write_bytes(b'old')
        listed = json.dumps({'deleted': ['sd:/ultimate/mods/hdr-assets/fighter/old.nuanmb', 'mods/../../escape.txt']})

        def fetch(info, target, progress=None, log=None, **k):
            if info['name'] == 'deleted_files.json':
                Path(target).write_text(listed)
            else:
                shutil.copyfile(src, target)
        with mock.patch.object(hdr, 'fetch_asset', fetch), mock.patch.object(hdr, 'bake_motion'):
            self.assertTrue(hdr.update(self.tree, None, lambda s: None, self.pin(deletions=True)))
        self.assertFalse((self.root / 'mods' / 'hdr-assets' / 'fighter' / 'old.nuanmb').exists())
        self.assertFalse((self.root / 'mods' / 'hdr' / 'fighter' / 'gone.bin').exists())   # (the zip's own list too)
        self.assertTrue((self.root / 'mods' / 'hdr-assets' / 'fighter' / 'x.bin').exists())

    def test_a_download_that_is_not_the_pinned_one_is_refused(self):
        """fetch_asset: the right size but another SHA-256 - removed, tried again, then an error; nothing installed."""
        body = b'PK\x05\x06' + b'\0' * 18   # (an empty zip)

        class Answer(io.BytesIO):
            status = 200

            def __enter__(self):
                return self

            def __exit__(self, *a):
                return False
        info = {'url': 'https://example/x.zip', 'size': len(body), 'sha256': '0' * 64}
        target = self.root / 'x.zip'
        with mock.patch.object(hdr.urllib.request, 'urlopen', lambda *a, **k: Answer(body)), mock.patch.object(hdr.time, 'sleep'):
            with self.assertRaises(hdr.Error):
                hdr.fetch_asset(info, str(target), None, lambda s: None, tries=2)
        self.assertFalse(target.exists())
        import hashlib
        info['sha256'] = hashlib.sha256(body).hexdigest()
        with mock.patch.object(hdr.urllib.request, 'urlopen', lambda *a, **k: Answer(body)):
            hdr.fetch_asset(info, str(target), None, lambda s: None)
        self.assertEqual(target.read_bytes(), body)

    def test_without_a_connection_the_download_gives_up_soon(self):
        """fetch_asset: nothing arrives - said after two tries; a connection that drops half way is waited for, all six."""
        info = {'url': 'https://example/x.zip', 'size': 100, 'sha256': '0' * 64}
        asked = []

        def offline(*a, **k):
            asked.append(1)
            raise OSError('no route')

        class Drops(io.BytesIO):
            status = 206

            def __enter__(self):
                return self

            def __exit__(self, *a):
                return False

            def read(self, n=-1):
                if self.tell():
                    raise OSError('dropped')
                return super().read(1)

        def dropping(*a, **k):
            asked.append(1)
            return Drops(b'xy')
        for answer, tries in ((offline, 2), (dropping, 6)):
            asked.clear()
            with mock.patch.object(hdr.urllib.request, 'urlopen', answer), mock.patch.object(hdr.time, 'sleep'), self.assertRaises(hdr.Error):
                hdr.fetch_asset(info, str(self.root / 'y.zip'), None, lambda s: None)
            self.assertEqual(len(asked), tries)

    def test_a_zip_without_hdr_s_files_changes_nothing(self):
        bad = self.root / 'bad.zip'
        with self.zipfile.ZipFile(bad, 'w') as z:
            z.writestr('readme.txt', 'hi')
        with self.assertRaises(hdr.Error):
            hdr.apply_delta(self.tree, str(bad), 'v0.50.11-prerelease', lambda s: None)
        self.assertEqual(hdr.installed(self.tree), 'v0.50.10-prerelease')


class HdrDownload(unittest.TestCase):
    """hdr.download: the release pinned in tools/hdr_pin.json, not HDR's newest."""
    def test_the_pinned_release(self):
        import zipfile
        with tempfile.TemporaryDirectory() as t:
            root = Path(t)
            tree = mods.Tree(str(root))
            pkg = root / 'pkg.zip'
            with zipfile.ZipFile(pkg, 'w') as z:
                for m in hdr.MODS:
                    z.writestr(f'ultimate/mods/{m}/fighter/x.bin', m)
                z.writestr('ultimate/stage-alts/Hashes_all', 'H')
                for p in hdr.PLUGINS:
                    z.writestr(hdr.PLUGIN_DIR + p, b'NRO')
            pin = {'version': 'v0.51.0-prerelease', 'package': {'name': 'switch-package.zip', 'url': 'u', 'size': 10, 'sha256': 'a' * 64}}
            got = []

            def fetch(info, target, progress=None, log=None, **k):
                got.append(info)
                shutil.copyfile(pkg, target)
            with mock.patch.object(hdr, 'fetch_asset', fetch):
                st = hdr.download(tree, None, lambda s: None, pin)
            self.assertEqual(got, [pin['package']])
            self.assertEqual(st['installed'], 'v0.51.0-prerelease')
            rec = json.loads((root / 'dump' / 'hdr' / 'installed.json').read_text())
            self.assertEqual((rec['sha256'], rec['pin']), ('a' * 64, 'a' * 64))
            self.assertTrue((root / 'mods' / 'hdr-stages' / 'fighter' / 'x.bin').is_file())


class Fix062(unittest.TestCase):
    """(0.6.2, Discord 15/12) HDR a profile of its own: PLAY MODDED never mounts HDR's folders and HDR mode mounts them
    alone (E3); netplay version 2 and HDR's queue code forced in HDR mode and put back after (E5); Smashline 1.x found and
    fetched again, HDR's plugins checked before its start (E1, E2)."""
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.quiet = lambda s: None
        (self.root / 'config').mkdir()
        (self.root / 'config' / 'version.ini').write_text('[v]\n')
        for n in ('My Skin',) + hdr.MODS:
            (self.root / 'mods' / n / 'fighter').mkdir(parents=True)
        (self.root / 'dump' / 'hdr').mkdir(parents=True)
        (self.root / 'dump' / 'hdr' / 'installed.json').write_text(json.dumps({'version': hdr.VERSION}))
        (self.root / 'dump' / 'skyline').mkdir(parents=True)
        self.tree = mods.Tree(str(self.root))
        state = self.tree.load()
        state['mods']['My Skin']['enabled'] = True
        self.tree.save(state)

    def tearDown(self):
        self.tmp.cleanup()

    def mounted(self):
        return (self.root / 'dump' / 'skyline' / 'mods.txt').read_text().splitlines()

    def test_play_never_mounts_hdr_and_hdr_mode_mounts_it_alone(self):
        import skyline
        every = ['hdr', 'hdr-assets', 'hdr-stages', 'My Skin', '.hdr-shares']
        (self.root / 'mods' / '.hdr-shares').mkdir()
        (self.root / 'dump' / 'skyline' / 'mods_all.txt').write_text(''.join(r + '\n' for r in every))
        skyline.write_mods_list(str(self.root), self.quiet)
        self.assertEqual(self.mounted(), ['My Skin'])
        state = self.tree.load()
        state['hdr_only'] = {'workspace': True}
        self.tree.save(state)
        skyline.write_mods_list(str(self.root), self.quiet)
        self.assertEqual(self.mounted(), ['hdr', 'hdr-assets', 'hdr-stages', '.hdr-shares'])
        state = self.tree.load()
        state.pop('hdr_only')
        self.tree.save(state)
        skyline.write_mods_list(str(self.root), self.quiet)
        self.assertEqual(self.mounted(), ['My Skin'])

    def test_an_apply_from_before_loses_hdr_s_folders_in_play(self):
        import skyline
        (self.root / 'dump' / 'skyline' / 'mods.txt').write_text('hdr\nhdr-assets\nhdr-stages\nMy Skin\n')
        self.assertEqual(skyline.write_mods_list(str(self.root), self.quiet), ['My Skin'])
        self.assertEqual(self.mounted(), ['My Skin'])
        for n in hdr.MODS:   # (the folders themselves stay: nothing deleted)
            self.assertTrue((self.root / 'mods' / n).is_dir())

    def test_hdr_mode_off_turns_the_old_hdr_with_mods_switch_off(self):
        state = self.tree.load()
        state['hdr_in_play'] = True
        for m in hdr.MODS:
            state['mods'][m]['enabled'] = True
        state['hdr_only'] = {'workspace': True}
        self.tree.save(state)
        with mock.patch.object(hdr, '_plugin_list', return_value=False), mock.patch('arc_workspace.activate', return_value=False):
            hdr.set_only(self.tree, False, self.quiet)
        state = self.tree.load()
        self.assertNotIn('hdr_in_play', state)
        self.assertFalse(any(state['mods'][m]['enabled'] for m in hdr.MODS))
        self.assertTrue(state['mods']['My Skin']['enabled'])

    def test_the_mod_list_s_switch_says_hdr_is_play_hdr_s(self):
        import os_mods
        with self.assertRaises(mods.Error) as e:
            os_mods.set_switches(self.tree, ['hdr'], True)
        self.assertIn('PLAY HDR', str(e.exception))
        os_mods.set_switches(self.tree, ['hdr'], False)   # (off: fine)

    def test_hdr_is_in_no_list_of_the_players_mods(self):
        """Not on the mods page, nor in a list or a code to share; its folders, order and mount stay as they are."""
        import contextlib
        import os_mods
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            os_mods.status(self.tree, fetch=False)
        page = json.loads(said.getvalue().splitlines()[-1])
        self.assertEqual([m['name'] for m in page['mods']], ['My Skin', os_mods.CODE])
        self.assertTrue(page['hdr']['installed'])
        self.assertEqual([m['name'] for m in mods.export_list(self.tree, str(self.root / 'list.json'))], ['My Skin'])
        said = io.StringIO()
        with mock.patch.object(os_mods, 'ROOT', str(self.root)), contextlib.redirect_stdout(said):
            self.assertEqual(os_mods.main(['os_mods.py', 'export-code']), 0)
        self.assertEqual(json.loads(said.getvalue().split('RESULT ', 1)[1])['count'], 1)
        state = self.tree.load()
        self.assertLessEqual(set(hdr.MODS), set(state['order']))
        self.assertLessEqual(set(hdr.MODS), set(mods.seen(self.tree, state)))
        # (while its folders are swapped, before installed.json is there; and without HDR such a folder is a mod like any other)
        record = self.root / 'dump' / 'hdr' / 'installed.json'
        record.rename(record.with_name('replace.json'))
        self.assertEqual(mods.players_mods(self.tree, self.tree.load()), ['My Skin'])
        record.with_name('replace.json').unlink()
        self.assertIn('hdr', mods.players_mods(self.tree, self.tree.load()))

    def test_netplay_version_2_in_hdr_mode_and_back(self):
        proto = self.root / 'config' / 'online_protocol.txt'
        proto.write_text('3\n')
        self.assertTrue(hdr_queue.protocol_enter(str(self.root), self.quiet))
        self.assertEqual(proto.read_text().strip(), '2')
        self.assertTrue(hdr_queue.protocol_enter(str(self.root), self.quiet) is False)   # (again: already 2)
        self.assertTrue(hdr_queue.protocol_leave(str(self.root), self.quiet))
        self.assertEqual(proto.read_text(), '3\n')
        self.assertFalse((self.root / 'dump' / 'hdr' / 'protocol.json').exists())
        proto.unlink()   # (no file: version 2 is the game's default - nothing written)
        self.assertFalse(hdr_queue.protocol_enter(str(self.root), self.quiet))
        self.assertFalse(proto.exists())

    def test_a_version_picked_in_hdr_mode_stays(self):
        proto = self.root / 'config' / 'online_protocol.txt'
        proto.write_text('3\n')
        hdr_queue.protocol_enter(str(self.root), self.quiet)
        proto.write_text('3\n')   # (the game's menu, meanwhile)
        self.assertFalse(hdr_queue.protocol_leave(str(self.root), self.quiet))
        self.assertEqual(proto.read_text(), '3\n')

    def test_set_only_forces_and_restores_the_version(self):
        proto = self.root / 'config' / 'online_protocol.txt'
        proto.write_text('3\n')
        with mock.patch.object(hdr, 'bake_motion', return_value=False), mock.patch.object(hdr, 'quickplay'), \
                mock.patch.object(hdr, '_plugin_list', return_value=False), mock.patch('arc_workspace.ready', return_value=True), \
                mock.patch('arc_workspace.activate', return_value=True), mock.patch('arc_workspace.active_is', return_value=True):
            hdr.set_only(self.tree, True, self.quiet)
            self.assertEqual(proto.read_text().strip(), '2')
            hdr.set_only(self.tree, False, self.quiet)
        self.assertEqual(proto.read_text(), '3\n')

    def test_hdr_queue_without_a_lobby_file(self):
        server = self.root / 'online_server.txt'   # (config/ has none: the port folder's, which isn't there either)
        hdr_queue.enter(str(self.root), self.quiet)
        self.assertEqual(server.read_text().strip(), hdr_queue.OFFICIAL_LOBBY + ' hdr2')
        self.assertTrue(hdr_queue.leave(str(self.root), self.quiet))
        self.assertFalse(server.exists())   # (the file it made, and only that, gone: the default again)

    def smashline(self, data):
        d = self.root / 'skyline' / 'plugins'
        d.mkdir(parents=True, exist_ok=True)
        (d / 'libsmashline_plugin.nro').write_bytes(data)

    def test_smashline_1_6_is_found_and_fetched_again(self):
        import os_mods
        import std_plugins
        self.smashline(b'NRO0 smashline 1.6.8 smashline_replace_status')
        self.assertEqual(std_plugins.outdated(str(self.root)), ['libsmashline_plugin.nro'])
        self.assertEqual(hdr.plugins_reason(self.tree)['fix'], 'build')
        got = []
        with mock.patch.object(std_plugins, 'fetch', lambda root, name, log=None: got.append(name)):
            os_mods.fetch_plugins(self.tree, False, self.quiet)
        self.assertIn('libsmashline_plugin.nro', got)
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        self.assertEqual(std_plugins.outdated(str(self.root)), [])

    def test_a_failed_smashline_download_says_so(self):
        import os_mods
        import std_plugins
        self.smashline(b'NRO0 old')

        def fail(root, name, log=None):
            if name == 'libsmashline_plugin.nro':
                raise OSError('no network')
        with mock.patch.object(std_plugins, 'fetch', fail):
            with self.assertRaises(mods.Error) as e:
                os_mods.fetch_plugins(self.tree, False, self.quiet)
        self.assertIn('HDR needs it', str(e.exception))

    def test_remove_does_not_put_an_old_smashline_back(self):
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        kept = self.root / 'dump' / 'hdr' / 'replaced'
        kept.mkdir(parents=True)
        (kept / 'libsmashline_plugin.nro').write_bytes(b'NRO0 1.6')
        hdr.remove(self.tree, self.quiet)
        self.assertIn(b'smashline_replace_fighter_vtable', (self.root / 'skyline' / 'plugins' / 'libsmashline_plugin.nro').read_bytes())
        for n in ('My Skin',):
            self.assertTrue((self.root / 'mods' / n).is_dir())

    def test_the_probe_names_smashline_2(self):
        import skyline
        log = self.root / 'probe.log'
        log.write_text("[skyline] LookupSymbol smashline_replace_fighter_vtable: 0\n"
                       "thread has panicked at 'Failed to lookup 'smashline_replace_fighter_vtable''\n")
        msg = skyline.probe_failure(str(log), 3)
        self.assertIn('Smashline 2.0', msg)
        self.assertIn('code 3', msg)
        log.write_text('something else\n')
        self.assertEqual(skyline.probe_failure(str(log), 3), 'The plugin probe failed (code 3; dump/skyline/probe.log)')

    def lists(self, *names):
        (self.root / 'dump' / 'skyline' / 'plugins.txt').write_text(''.join(n + '\n' for n in names))

    def hdr_ready(self):
        import contextlib
        import os_mods
        said = io.StringIO()
        with mock.patch.object(os_mods, 'ROOT', str(self.root)), contextlib.redirect_stdout(said):
            self.assertEqual(os_mods.main(['os_mods.py', 'hdr-ready']), 0)
        return json.loads(said.getvalue().split('RESULT ', 1)[1])

    def test_a_needed_plugin_the_game_does_not_load_is_a_reason(self):
        """(rc.5's reports, 26/12) Smashline's file there, but not in the list the game loads: the check said ready, and HDR
        stopped at its start."""
        import skyline
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        with mock.patch.object(skyline, 'game_link_reason', return_value=None), mock.patch.object(skyline, 'plugin_state', return_value=[]):
            self.lists('arcropolis', 'nro_hook', 'stage_config')
            why = hdr.plugins_reason(self.tree)
            self.assertEqual(why['fix'], 'build')
            self.assertIn('smashline', why['reason'])
            self.lists('arcropolis', 'nro_hook', 'smashline_', 'stage_config')   # (placed a second time: the same plugin)
            self.assertIsNone(hdr.plugins_reason(self.tree))

    def test_a_plugin_turned_off_by_hand_is_asked_about_and_stays_off_in_play(self):
        import os_mods
        import skyline
        import std_plugins
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        sky = self.root / 'dump' / 'skyline'
        (sky / 'plugins_all.txt').write_text('arcropolis\t(standard) libarcropolis.nro\nnro_hook\t(standard) libnro_hook.nro\n'
                                             'smashline\t(standard) libsmashline_plugin.nro\n')
        for line in ('smashline  # not now', '../skyline/plugins/libsmashline_plugin.nro'):
            (sky / 'skip.txt').write_text(line + '\n')
            self.lists('arcropolis', 'nro_hook')
            with mock.patch.object(skyline, 'game_link_reason', return_value=None), mock.patch.object(skyline, 'plugin_state', return_value=[]), \
                    mock.patch.object(std_plugins, 'fetch') as fetch:
                said = self.hdr_ready()
                self.assertEqual((said['ready'], said['fix'], said['off']), (False, 'turn-on', ['smashline']))
                fetch.assert_not_called()
                self.assertFalse((self.root / 'dump' / 'hdr' / 'plugins_on.txt').exists())   # (nothing turned on by the check)
                with mock.patch.object(os_mods, 'ROOT', str(self.root)):
                    self.assertEqual(os_mods.main(['os_mods.py', 'hdr-turn-on']), 0)
                self.assertEqual(self.hdr_ready()['off'], [])
                self.assertEqual((sky / 'skip.txt').read_text(), line + '\n')
                state = self.tree.load()
                state['hdr_only'] = {'workspace': True}
                self.tree.save(state)
                skyline.write_list(str(self.root), self.quiet)
                self.assertTrue(self.hdr_ready()['ready'])
                state.pop('hdr_only')
                self.tree.save(state)
                skyline.write_list(str(self.root), self.quiet)
                self.assertEqual((sky / 'plugins.txt').read_text().split(), ['arcropolis', 'nro_hook'])
            (self.root / 'dump' / 'hdr' / 'plugins_on.txt').unlink()

    def test_the_plugin_lists_keep_one_turned_on_for_hdr(self):
        """sync leaves a plugin of skip.txt out of every list, but one turned on for HDR."""
        import skyline
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        sky = self.root / 'dump' / 'skyline'
        (sky / 'skip.txt').write_text('smashline\n')
        source = str(self.root / 'skyline' / 'plugins' / 'libsmashline_plugin.nro')
        with mock.patch.object(skyline, 'turned_on', return_value=[('(standard) libsmashline_plugin.nro', source)]), \
                mock.patch.object(skyline, 'hook_lists'), mock.patch.object(skyline, 'module_of', return_value=('ID', 'smashline')), \
                mock.patch.object(skyline, 'generate_image', return_value=False), mock.patch.object(skyline, 'write_c'), \
                mock.patch.object(skyline, 'prune_patches'), mock.patch.object(skyline, 'built_in', return_value=True):
            self.assertEqual(skyline.sync(str(self.root), self.quiet), [])
            (self.root / 'dump' / 'hdr' / 'plugins_on.txt').write_text('smashline\n')
            self.assertEqual(skyline.sync(str(self.root), self.quiet), ['smashline'])
        self.assertEqual((sky / 'plugins_all.txt').read_text(), 'smashline\t(standard) libsmashline_plugin.nro\n')
        self.assertEqual(skyline.write_list(str(self.root), self.quiet), [])   # (Play: still off)

    def test_arcropolis_menu_files_come_back_and_nothing_else_changes(self):
        import hashlib
        import std_plugins
        import zipfile
        d = self.root / 'skyline' / 'plugins'
        d.mkdir(parents=True)
        (d / 'libarcropolis.nro').write_bytes(b'a newer one, from HDR')
        there = Path(std_plugins.menu_path(str(self.root), std_plugins.MENU + 'config.json'))
        there.parent.mkdir(parents=True)
        there.write_bytes(b"the player's")
        _v, url, member, _sha, source, status = std_plugins.PLUGINS['libarcropolis.nro']
        pack = io.BytesIO()
        with zipfile.ZipFile(pack, 'w') as z:
            z.writestr(member, b'the pinned one')
            for m in std_plugins.MENU_FILES:
                z.writestr(m, b'menu')
        pinned = {'libarcropolis.nro': ('4.1.1', url, member, hashlib.sha256(b'the pinned one').hexdigest(), source, status)}
        with mock.patch.dict(std_plugins.PLUGINS, pinned), mock.patch.object(std_plugins, 'download', side_effect=OSError('no network')):
            hdr.menu_files(self.tree, self.quiet)   # (no connection: said, HDR goes on)
        with mock.patch.dict(std_plugins.PLUGINS, pinned), mock.patch.object(std_plugins, 'download', return_value=pack.getvalue()) as got:
            self.assertEqual(len(std_plugins.menu_files_missing(str(self.root))), len(std_plugins.MENU_FILES) - 1)
            hdr.menu_files(self.tree, self.quiet)
            self.assertEqual(std_plugins.menu_files_missing(str(self.root)), [])
            hdr.menu_files(self.tree, self.quiet)
            self.assertEqual(got.call_count, 1)
        self.assertEqual(there.read_bytes(), b"the player's")
        self.assertEqual((d / 'libarcropolis.nro').read_bytes(), b'a newer one, from HDR')

    def test_a_reason_a_build_left_is_not_built_again_each_start(self):
        import skyline
        self.lists('arcropolis', 'nro_hook', 'smashline')
        self.smashline(b'NRO0 smashline_replace_fighter_vtable')
        for p in hdr.PLUGINS:
            (self.root / 'skyline' / 'plugins' / p).write_bytes(b'NRO')
        with mock.patch.object(skyline, 'game_link_reason', return_value='a plugin hooks a function the game has no slot for'), \
                mock.patch.object(skyline, 'program', return_value=str(self.root / 'mods' / 'My Skin')):
            self.assertEqual(hdr.plugins_reason(self.tree)['fix'], 'build')
            hdr.note_build(self.tree)   # (the build ran; the reason stayed)
            self.assertIsNone(hdr.plugins_reason(self.tree))
