"""A mod's Skyline plugin on each system (tools/skyline.py): on Windows its own DLL (cache_mod_plugins,
dll_current); on macOS and Linux compiled into the program, so no DLL is made (cache_mod_plugins
runs no clang-cl there), "built" means the program has it (built_in), and a plugin it doesn't have is
a reason to link it again (game_link_reason). On made-up trees, with each system's answer mocked."""
from pathlib import Path
import json
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import mods  # noqa: E402,F401   (before a test gives this system another name: ctypes goes by it)
import os_mods  # noqa: E402
import skyline  # noqa: E402

MOD = 'Gogeta Moveset'


class ModPlugins(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = self.tmp.name
        self.nro = os.path.join(self.tree, 'mods', MOD, 'plugin.nro')
        os.makedirs(os.path.dirname(self.nro))
        open(self.nro, 'wb').write(b'not read')
        patches = [mock.patch.object(skyline, 'load_record', lambda p: {'BID': {'module': 'gogeta'}}),
                   mock.patch.object(skyline, 'nro_build_id', lambda path: 'BID'),
                   mock.patch.object(skyline, 'turned_on', lambda tree: [(MOD, self.nro)])]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)

    def tearDown(self):
        self.tmp.cleanup()

    def on(self, system):
        p = mock.patch.object(skyline.os, 'name', system)
        p.start()
        self.addCleanup(p.stop)

    def test_no_dll_is_made_off_windows(self):
        self.on('posix')
        with mock.patch('subprocess.run') as run:
            self.assertEqual(skyline.cache_mod_plugins(self.tree, 1, lambda s: None), [])
        run.assert_not_called()

    def test_built_is_the_programs_copy_off_windows(self):
        self.on('posix')
        with mock.patch.object(skyline, 'built_in', return_value=True) as b, \
                mock.patch.object(skyline, 'dll_current', side_effect=AssertionError('no DLL off Windows')):
            state = skyline.plugin_state(self.tree, MOD, ['plugin.nro'])
        self.assertEqual(state, [{'file': 'plugin.nro', 'module': 'gogeta', 'built': True}])
        b.assert_called_with(self.tree, 'gogeta')

    def test_built_is_the_dll_on_windows(self):
        self.on('nt')
        with mock.patch.object(skyline, 'dll_current', return_value=False), \
                mock.patch.object(skyline, 'built_in', side_effect=AssertionError('the DLL on Windows')):
            state = skyline.plugin_state(self.tree, MOD, ['plugin.nro'])
        self.assertFalse(state[0]['built'])

    def test_a_plugin_the_program_lacks_is_a_reason_to_link(self):
        with mock.patch.object(skyline, 'built_in', return_value=False):
            self.assertEqual(skyline.unbuilt_mod_plugin(self.tree), f"{MOD}'s plugin isn't in the game")
        with mock.patch.object(skyline, 'built_in', return_value=True):
            self.assertIsNone(skyline.unbuilt_mod_plugin(self.tree))

    def test_play_without_mods_links_only_for_the_game(self):
        # (30 mods turned on but not built in don't make the plain game wait for a link; an update does)
        self.on('posix')
        exe = os.path.join(self.tree, 'build-linux', 'ssbu')
        os.makedirs(os.path.dirname(exe))
        open(exe, 'wb').close()
        os.utime(exe, (1e9, 1e9))
        with mock.patch.object(skyline, 'program', return_value=exe), \
                mock.patch.object(skyline, 'unbuilt_standard', return_value=None), \
                mock.patch.object(skyline, 'built_in', return_value=False), \
                mock.patch.object(skyline, 'stale_hooks', return_value=['main']), \
                mock.patch.dict('std_plugins.PLUGINS', clear=True):
            self.assertEqual(skyline.game_link_reason(self.tree), f"{MOD}'s plugin isn't in the game")
            self.assertIsNone(skyline.game_link_reason(self.tree, mods=False))
            os.makedirs(os.path.join(self.tree, 'runtime'))
            open(os.path.join(self.tree, 'runtime', 'host.c'), 'w').close()
            self.assertEqual(skyline.game_link_reason(self.tree, mods=False), 'runtime/host.c is newer than the game')

    def test_a_new_game_without_mods_asks_for_no_plugins(self):
        """macOS and Linux: the installers fetch no community plugins. No mod on: no question at the launcher's first opening;
        a mod on: the build that fetches them. Windows: its installer fetches them, asked for as before."""
        exe = os.path.join(self.tree, 'build-linux', 'ssbu')
        os.makedirs(os.path.dirname(exe))
        open(exe, 'wb').close()
        os.utime(exe, (1e9, 1e9))
        for system in ('mac', 'linux'):   # (what the launcher writes at its first opening, newer than the game)
            os.makedirs(os.path.join(self.tree, 'tools', system))
            for name in ('install.sh', 'play.sh'):
                open(os.path.join(self.tree, 'tools', system, name), 'w').close()
        state = os.path.join(self.tree, 'mods', 'mods.json')
        plugin = {'libmade_up.nro': ('1.0', '', '', '', '', 'runs')}
        with mock.patch.object(skyline, 'program', return_value=exe), mock.patch.object(skyline, 'unbuilt_standard', return_value=None), \
                mock.patch.object(skyline, 'unbuilt_mod_plugin', return_value=None), mock.patch.object(skyline, 'stale_hooks', return_value=[]), \
                mock.patch('std_plugins.outdated', return_value=[]), mock.patch.dict('std_plugins.PLUGINS', plugin, clear=True):
            asked = "libmade_up.nro isn't fetched"
            for enabled, unix in ((False, None), (True, asked)):
                with open(state, 'w', encoding='utf-8') as f:
                    json.dump({'order': [MOD], 'mods': {MOD: {'enabled': enabled}}}, f)
                for system, want in (('posix', unix), ('nt', asked)):
                    with self.subTest(enabled=enabled, system=system), mock.patch.object(skyline.os, 'name', system):
                        self.assertEqual(skyline.game_link_reason(self.tree), want)
                with mock.patch.object(skyline.os, 'name', 'posix'):   # (Play without mods)
                    self.assertIsNone(skyline.game_link_reason(self.tree, mods=False))

    def fetched_by_a_build(self, system):
        got = []
        with mock.patch.object(os_mods, 'ROOT', self.tree), mock.patch.object(os_mods, 'recomp_busy', return_value=False), \
                mock.patch.object(skyline, 'build', return_value=0) as build, mock.patch.object(os_mods.hdr, 'note_build'), \
                mock.patch('std_plugins.fetch', lambda root, name, log=None: got.append(name)), mock.patch('builtins.print'), \
                mock.patch.object(skyline.os, 'name', system):
            self.assertEqual(os_mods.main(['os_mods.py', 'build']), 0)
        build.assert_called_once()
        return got

    def test_a_build_fetches_no_plugins_for_a_game_without_mods(self):
        # (macOS and Linux: "Update the game" after a stopped update put the five standard plugins into a game that had none:
        # 106 modules in place of 101, all of it built again)
        import std_plugins
        every = [n for n, p in std_plugins.PLUGINS.items() if p[5] == 'runs']
        own, state = std_plugins.folder(self.tree), os.path.join(self.tree, 'mods', 'mods.json')

        def mod(on):
            with open(state, 'w', encoding='utf-8') as f:
                json.dump({'order': [MOD], 'mods': {MOD: {'enabled': on}}}, f)

        def put(name, data=b'synthetic'):
            with open(os.path.join(own, name), 'wb') as f:
                f.write(data)
        mod(False)
        self.assertEqual(self.fetched_by_a_build('posix'), [])
        self.assertEqual(self.fetched_by_a_build('nt'), every)   # (its installer puts them in every game)
        mod(True)
        self.assertEqual(self.fetched_by_a_build('posix'), every)
        mod(False)
        os.makedirs(own)
        put('libnro_hook.nro')   # (one of them alone asks for no other)
        self.assertEqual(self.fetched_by_a_build('posix'), [])
        put('libsmashline_plugin.nro', b'smashline 1.6')   # (an older release is still replaced)
        self.assertEqual(self.fetched_by_a_build('posix'), ['libsmashline_plugin.nro'])
        os.remove(os.path.join(own, 'libsmashline_plugin.nro'))
        put('put_in_by_hand.nro')   # (it may need any of them)
        self.assertEqual(self.fetched_by_a_build('posix'), [n for n in every if n != 'libnro_hook.nro'])

    def test_a_mac_build_that_was_killed_is_a_reason(self):
        """tools/mac/build_mac.py's mark, there from the program's change until the app is signed."""
        exe = os.path.join(self.tree, 'build-mac', 'OpenSmash.app', 'Contents', 'MacOS', 'ssbu')
        os.makedirs(os.path.dirname(exe))
        open(exe, 'wb').close()
        with mock.patch.object(skyline, 'program', return_value=exe), mock.patch.object(skyline, 'unbuilt_standard', return_value=None), \
                mock.patch.object(skyline, 'stale_hooks', return_value=[]), mock.patch.dict('std_plugins.PLUGINS', clear=True):
            self.assertIsNone(skyline.game_link_reason(self.tree, mods=False))
            open(os.path.join(self.tree, 'build-mac', 'ssbu.unfinished'), 'w').close()
            with mock.patch.object(sys, 'platform', 'darwin'):
                self.assertIn('stopped', skyline.game_link_reason(self.tree, mods=False))
                self.assertIn('stopped', skyline.needs_build(self.tree))
            with mock.patch.object(sys, 'platform', 'linux'):   # (the folder brought there: no build of theirs takes the mark away)
                self.assertIsNone(skyline.game_link_reason(self.tree, mods=False))


if __name__ == '__main__':
    unittest.main()
