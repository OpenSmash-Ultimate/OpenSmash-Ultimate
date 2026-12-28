"""ARCropolis' settings files looked at before its start (runtime/arc_settings.h, hle_skyline.c), through
tools/dev/arcsettingstest.c: a damaged or missing one is set aside and made new, every other file stays as it is, byte for
byte. No game files; skipped where there is no C compiler."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

if os.name == 'nt':
    COMPILER = cc.CLANG if (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)) else None
else:
    COMPILER = shutil.which('clang') or shutil.which('cc')

LIST = b'{"Default":"presets"}'
GOOD = {'version': b'0.1.0', 'workspace': b'Default', 'workspace_list': LIST, 'presets': b'[11,22]', 'mod_cache': b'[11,22,33]',
        'logging_level': b'Warn', 'auto_update': b'', 'arcadia_help_entry': b''}


@unittest.skipUnless(COMPILER, 'needs a C compiler (clang-cl on Windows, clang or cc elsewhere)')
class ArcSettingsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.build = tempfile.TemporaryDirectory(prefix='arcsettings ')
        d, src = cls.build.name, str(ROOT / 'tools' / 'dev' / 'arcsettingstest.c')
        cls.exe = os.path.join(d, 'arcsettingstest.exe')
        if os.name == 'nt':
            cmd = [COMPILER, '/nologo', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + cls.exe, '/Fo' + os.path.join(d, 'a.obj'),
                   '/link', *cc.LINK_OPTIONS]
        else:
            cmd = [COMPILER, '-O1', '-Wall', src, '-o', cls.exe]
        r = subprocess.run(cmd, capture_output=True, text=True)
        assert r.returncode == 0, r.stdout + r.stderr

    @classmethod
    def tearDownClass(cls):
        cls.build.cleanup()

    def run_on(self, files, mended):
        """The folder's files after a start (and the log), and the same again: nothing more to do."""
        with tempfile.TemporaryDirectory(prefix='arc config ') as d:
            at = Path(d) / '10168833700344844074' / '10477431548415807176'
            at.mkdir(parents=True)
            for name, data in files.items():
                (at / name).write_bytes(data)
            r = subprocess.run([self.exe, d], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, str(mended)), r.stderr)
            self.assertEqual(len(r.stderr.splitlines()), mended, r.stderr)
            after = {p.name: p.read_bytes() for p in at.iterdir()}
            again = subprocess.run([self.exe, d], capture_output=True, text=True, timeout=60)
            self.assertEqual((again.stdout.strip(), again.stderr), ('0', ''))
            self.assertEqual({p.name: p.read_bytes() for p in at.iterdir()}, after)
            return after

    def test_good_files_are_not_touched(self):
        hdr = {**GOOD, 'workspace': b'HDR', 'workspace_list': b'{"Default": "presets", "HDR": "hdr_preset", "\\u00e9": "x"}\n',
               'hdr_preset': b'[ 1 , 2 ]\n', 'workspace_before_hdr': b'Default'}
        for files in (GOOD, hdr, {**GOOD, 'presets': b'[]'}, {**GOOD, 'workspace_list': b'{}'}, {**GOOD, 'presets': b'["a"]'}):
            self.assertEqual(self.run_on(files, 0), files)
        without = {k: v for k, v in GOOD.items() if k != 'mod_cache'}   # (as before the first start with mods)
        self.assertEqual(self.run_on(without, 0), without)

    def test_damaged_files_are_set_aside(self):
        new = {'workspace_list': LIST, 'presets': b'[11,22,33]', 'workspace': b'Default', 'mod_cache': b'[11,22]'}
        bad = {'workspace_list': [b'', b'{"Default":"pre', b'{"Default":"presets"', b'\0' * 21, b'{"Default":"presets"}}', b'{"Default":1}', b'[]'],
               'presets': [b'', b'[11,2', b'[11,', b'[', b'\0\0\0', b'{}', b'[11 22]'],
               'workspace': [b'\0\0\0\0\0\0\0', b'\xff\xfe'], 'mod_cache': [b'', b'[11,2', b'\0\0']}
        for name, texts in bad.items():
            for text in texts:
                with self.subTest(name=name, text=text):
                    self.assertEqual(self.run_on({**GOOD, name: text}, 1), {**GOOD, name: new[name], name + '.damaged': text})

    def test_an_older_damaged_file_is_kept_too(self):
        after = self.run_on({**GOOD, 'presets': b'[1', 'presets.damaged': b'[2', 'presets.damaged2': b'[3'}, 1)
        self.assertEqual((after['presets.damaged'], after['presets.damaged2'], after['presets.damaged3']), (b'[2', b'[3', b'[1'))

    def test_a_first_start_that_was_cut_short(self):
        """version is written first: with it and without the others ARCropolis stops for good (ConfigError(FieldMissing))."""
        self.assertEqual(self.run_on({'version': b'0.1.0'}, 3),
                         {'version': b'0.1.0', 'workspace_list': LIST, 'workspace': b'Default', 'presets': b'[]'})

    def test_a_preset_that_is_not_there(self):
        """ARCropolis 4.1.1 stops without the active workspace's; one that is not active is not needed."""
        self.assertEqual(self.run_on({k: v for k, v in GOOD.items() if k != 'presets'}, 1), {**GOOD, 'presets': b'[11,22,33]'})
        mine = {**GOOD, 'workspace_list': b'{"Default":"presets","Mine":"Mine"}'}
        self.assertEqual(self.run_on(mine, 0), mine)
        self.assertEqual(self.run_on({**mine, 'workspace': b'Mine'}, 1), {**mine, 'workspace': b'Mine', 'Mine': b'[]'})

    def test_all_of_them_damaged(self):
        after = self.run_on({**GOOD, 'workspace_list': b'', 'workspace': b'\0', 'presets': b'', 'mod_cache': b''}, 4)
        self.assertEqual((after['workspace_list'], after['workspace'], after['presets'], after['mod_cache']), (LIST, b'Default', b'[]', b'[]'))

    def test_hdr(self):
        """HDR's mods stay out of the player's own, and the launcher makes HDR's list itself."""
        base = {**GOOD, 'workspace_list': b'{"Default":"presets","HDR":"hdr_preset"}', 'hdr_preset': b'[22]'}
        self.assertEqual(self.run_on({**base, 'presets': b'[1'}, 1)['presets'], b'[11,33]')
        self.assertEqual(self.run_on({**base, 'workspace': b'HDR', 'hdr_preset': b'[2'}, 1)['hdr_preset'], b'[]')
        self.assertEqual(self.run_on({**base, 'presets': b'[11]', 'mod_cache': b''}, 1)['mod_cache'], b'[22,11]')

    def test_in_doubt_nothing_is_touched(self):
        for files in ({**GOOD, 'version': b'', 'presets': b'['},                  # (ARCropolis makes all of them again)
                      {k: v for k, v in {**GOOD, 'presets': b'['}.items() if k != 'version'},
                      {**GOOD, 'workspace': 'été'.encode(), 'presets': b'['},   # (which preset is active is not known here)
                      {**GOOD, 'workspace_list': json.dumps({'Default': '../presets'}).encode(), 'presets': b'['},
                      {**GOOD, 'workspace': b'Mine', 'workspace_list': b'{"Default":"presets","Mine":"Mine"}', 'Mine': b'[1]', 'presets': b'['},
                      {**GOOD, 'logging_level': b''}):                          # (ARCropolis goes on without it)
            self.assertEqual(self.run_on(files, 0), files)

    def test_no_folder(self):
        with tempfile.TemporaryDirectory() as d:
            r = subprocess.run([self.exe, os.path.join(d, 'none')], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip(), r.stderr), (0, '0', ''))


if __name__ == '__main__':
    unittest.main()
