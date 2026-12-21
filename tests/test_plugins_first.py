"""The standard plugins fetched beside the data and listed before the game's build (tools/build_game.py plugins_first)."""
import os
import runpy
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))


class PluginsFirstTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='plugins-first-test-')
        self.addCleanup(temp.cleanup)
        self.top = Path(temp.name)
        self.first = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_plugins')['plugins_first']
        self.g, self.ran, self.logged, self.fails = self.first.__globals__, [], [], set()
        self.stamp = self.top / 'dump' / 'skyline' / 'plugins_first.txt'

        def run(cmd, cwd=None):
            self.ran.append(' '.join(os.path.basename(c) for c in cmd[1:]))
            return types.SimpleNamespace(returncode=int(cmd[2] in self.fails))
        self.g.update(ROOT=str(self.top), EXE=str(self.top / 'build' / 'ssbu.exe'), PLUGINS_FIRST_STAMP=str(self.stamp),
                      log=self.logged.append, subprocess=types.SimpleNamespace(run=run))

    def test_the_order(self):
        """The game's own modules placed before any plugin; the plugins' C left to the build that follows."""
        self.assertTrue(self.first(8))
        self.assertEqual(self.ran, ['skyline.py bases', 'std_plugins.py fetch', 'skyline.py sync --c-later --jobs 8'])
        self.assertTrue(self.stamp.exists())

    def test_fetched_already(self):
        self.assertTrue(self.first(None, types.SimpleNamespace(finish=lambda: True)))
        self.assertEqual(self.ran, ['skyline.py bases', 'skyline.py sync --c-later'])

    def test_a_download_that_failed_is_tried_again(self):
        fetching = types.SimpleNamespace(finish=lambda: False)
        self.assertTrue(self.first(None, fetching))
        self.assertEqual(self.ran, ['skyline.py bases', 'std_plugins.py fetch', 'skyline.py sync --c-later'])
        self.fails.add('fetch')
        self.assertFalse(self.first(None, fetching))
        self.assertFalse(self.stamp.exists())   # (the installer then fetches them after the build)

    @unittest.skipUnless(os.name == 'nt', 'Windows only')
    def test_only_a_first_install_fetches_ahead(self):
        wanted = self.g['PluginsFetch'].wanted
        a = types.SimpleNamespace(std_plugins=True, prepare_only=False)
        self.assertTrue(wanted(a))
        with mock.patch.dict(os.environ, {'SSBU_PLUGINS_FIRST': '0'}):
            self.assertFalse(wanted(a))
        self.assertFalse(wanted(types.SimpleNamespace(std_plugins=False, prepare_only=False)))
        self.assertFalse(wanted(types.SimpleNamespace(std_plugins=True, prepare_only=True)))
        (self.top / 'build').mkdir()
        (self.top / 'build' / 'ssbu.exe').write_bytes(b'')
        self.assertFalse(wanted(a))


if __name__ == '__main__':
    unittest.main()
