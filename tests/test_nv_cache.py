"""NVIDIA's shader caches (runtime/gpu_nvcache.c) through tools/dev/nvcachetest.c: the game's own folder for the
Vulkan driver's cache, trimmed oldest set first (a .bin and its .toc go together, a set written in the last
minutes stays), the variable the driver reads set for the process and its C runtime (a player's own setting
kept), and the words for the driver's Shader Cache Size. Windows only; skipped where there is no clang-cl."""
from pathlib import Path
import contextlib
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

HAVE_CLANG = os.name == 'nt' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None)
MB = 1 << 20


@unittest.skipUnless(HAVE_CLANG, 'Windows with clang-cl only (deps\\llvm, or Visual Studio\'s C++ Clang tools)')
class NvCache(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.mkdtemp(prefix='nvcachetest ')
        cls.exe = os.path.join(cls.folder, 'nvcachetest.exe')
        cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, 'tools/dev/nvcachetest.c', '/Fe' + cls.exe,
               '/Fo' + cls.folder + os.sep, '/link', *cc.LINK_OPTIONS]
        r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('nvcachetest.c did not build:\n' + r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.folder, ignore_errors=True)

    def run_test(self, *args, **env_more):
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith(('SSBU_', '__GL_'))}
        env.update(env_more)
        r = subprocess.run([self.exe, *args], env=env, capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return r.stdout.splitlines(), r.stderr

    def make_set(self, d, name, mb, age_s, toc=True):
        """A driver set like GLCache's: <name>.bin of mb megabytes (and a small .toc), written age_s seconds ago."""
        sub = Path(d) / 'GLCache' / '38af177a636d64eb6428bd306291f7a8' / '6654e9322393e267'
        sub.mkdir(parents=True, exist_ok=True)
        when = time.time() - age_s
        for ext, size in (('.bin', mb * MB), ('.toc', 4096)) if toc else (('.bin', mb * MB),):
            p = sub / (name + ext)
            with open(p, 'wb') as f:
                f.truncate(size)
            os.utime(p, (when, when))
        return sub

    def test_trim_oldest_sets_first(self):
        d = tempfile.mkdtemp(dir=self.folder)
        sub = self.make_set(d, 'aaaa', 3, 3 * 86400)
        self.make_set(d, 'bbbb', 3, 2 * 86400)
        self.make_set(d, 'cccc', 3, 86400)
        out, _ = self.run_test('trim', d, '7', '600000')
        left, removed, gone = out[0].split()[1:]
        self.assertEqual(int(removed), 1)
        self.assertEqual(int(gone), 3 * MB + 4096)
        self.assertEqual(int(left), 6 * MB + 2 * 4096)
        self.assertEqual(sorted(p.name for p in sub.iterdir()), ['bbbb.bin', 'bbbb.toc', 'cccc.bin', 'cccc.toc'])

    def test_a_set_in_use_stays(self):
        """A set written in the last minutes is a game running now: kept even over the cap."""
        d = tempfile.mkdtemp(dir=self.folder)
        sub = self.make_set(d, 'old0', 2, 86400)
        self.make_set(d, 'new0', 4, 5)
        out, _ = self.run_test('trim', d, '1', '600000')
        self.assertEqual(out[0].split()[2], '1')
        self.assertEqual(sorted(p.name for p in sub.iterdir()), ['new0.bin', 'new0.toc'])

    def test_a_set_is_as_new_as_its_newest_file(self):
        """The .toc rewritten at a later start keeps its .bin's set from looking old."""
        d = tempfile.mkdtemp(dir=self.folder)
        sub = self.make_set(d, 'used', 3, 5 * 86400)
        now = time.time() - 3600
        os.utime(sub / 'used.toc', (now, now))
        self.make_set(d, 'idle', 3, 2 * 86400)
        out, _ = self.run_test('trim', d, '4', '600000')
        self.assertEqual(sorted(p.name for p in sub.iterdir()), ['used.bin', 'used.toc'])

    def test_under_the_cap_nothing_goes(self):
        d = tempfile.mkdtemp(dir=self.folder)
        sub = self.make_set(d, 'only', 2, 86400)
        out, _ = self.run_test('trim', d, '3072', '600000')
        self.assertEqual(out[0].split()[2:], ['0', '0'])
        self.assertEqual(len(list(sub.iterdir())), 2)

    def first(self, sizes, held=None, how='first', ages=None):
        """Sets of these megabytes, numbered one after the other as the driver does (over a hex carry): (how many moved, what is there then)."""
        d = tempfile.mkdtemp(dir=self.folder)
        for k, mb in enumerate(sizes):
            sub = self.make_set(d, f'{0xbd1551256dd9fd0f + k:016x}', mb, ages[k] if ages else 60)
        with open(sub / held, 'rb') if held else contextlib.nullcontext():
            out, _ = self.run_test(how, d)
        return out[0], {p.name[12:16]: p.stat().st_size // MB for p in sorted(sub.iterdir()) if p.suffix == '.bin'}, len(list(sub.glob('*.toc')))

    def test_what_was_prepared_beside_an_open_game_is_put_first(self):
        """The driver reads a program's first set alone: a fuller second one was lost to every game after it."""
        self.assertEqual(self.first([1, 4]), ('first 1', {'fd0f': 4}, 1))
        self.assertEqual(self.first([1, 2, 4]), ('first 1', {'fd0f': 4, 'fd10': 2}, 2))
        self.assertEqual(self.first([4, 1]), ('first 0', {'fd0f': 4, 'fd10': 1}, 2))
        self.assertEqual(self.first([4]), ('first 0', {'fd0f': 4}, 1))

    def test_a_game_that_prepared_takes_what_was_just_written(self):
        """Its preparation filled the second set; the first is an older version's, and bigger."""
        self.assertEqual(self.first([4, 1], how='newest', ages=[600, 60]), ('first 1', {'fd0f': 1}, 1))
        self.assertEqual(self.first([1, 4], how='newest', ages=[60, 600]), ('first 0', {'fd0f': 1, 'fd10': 4}, 2))

    def test_an_empty_set_is_never_what_was_prepared(self):
        """A process that only looked at the cards leaves one of 32 bytes, newer than the 473 MB beside it: it took their place (two cards, the
        game drawing with AMD's: PR #932)."""
        self.assertEqual(self.first([4, 0], how='newest', ages=[600, 60]), ('first 0', {'fd0f': 4, 'fd10': 0}, 2))
        self.assertEqual(self.first([0, 4], how='newest', ages=[60, 600]), ('first 1', {'fd0f': 4}, 1))
        self.assertEqual(self.first([4, 1, 0], how='newest', ages=[600, 120, 60]), ('first 1', {'fd0f': 1, 'fd11': 0}, 2))   # (the prepared one is still found)

    def test_sets_that_a_process_has_open_stay(self):
        for held in ('bd1551256dd9fd0f.toc', 'bd1551256dd9fd10.bin'):
            self.assertEqual(self.first([1, 4], held), ('first 0', {'fd0f': 1, 'fd10': 4}, 2))

    def test_another_game_that_has_the_first_set_open_is_seen(self):
        """The driver gives this one an empty set then: nothing was lost, and nothing is prepared again for it."""
        d = tempfile.mkdtemp(dir=self.folder)
        for k in range(2):
            sub = self.make_set(d, f'{0xbd1551256dd9fd0f + k:016x}', 1, 60)
        self.assertEqual(self.run_test('used', d)[0], ['used 0'])
        for held, said in (('bd1551256dd9fd0f.bin', 'used 1'), ('bd1551256dd9fd10.bin', 'used 0')):   # (the second alone: the first is free)
            with open(sub / held, 'rb'):
                self.assertEqual(self.run_test('used', d)[0], [said])

    def test_a_game_that_starts_itself_again_hands_on_no_choice_of_the_players(self):
        """It gives the new one its own environment: taken for the player's, the set just prepared stayed where nobody looks."""
        d = tempfile.mkdtemp(dir=self.folder)
        want = os.path.join(d, 'nvidia')
        for k, (mb, age) in enumerate(((4, 600), (1, 60))):
            sub = self.make_set(want, f'{0xbd1551256dd9fd0f + k:016x}', mb, age)
        self.run_test('setup', d, __GL_SHADER_DISK_CACHE_PATH=self.folder, SSBU_SHADERS_PREPARED='1')   # (the player's)
        self.assertEqual(len(list(sub.glob('*.bin'))), 2)
        self.run_test('setup', d, __GL_SHADER_DISK_CACHE_PATH=want, SSBU_SHADERS_PREPARED='1')
        self.assertEqual([p.stat().st_size // MB for p in sub.glob('*.bin')], [1])

    def test_setup_points_the_driver_at_the_game_folder(self):
        d = tempfile.mkdtemp(dir=self.folder)
        out, err = self.run_test('setup', d)
        want = os.path.join(d, 'nvidia')
        self.assertTrue(out[0].startswith('setup '))
        process, crt = out[0][len('setup '):].split('|')
        self.assertTrue(os.path.isdir(want))
        self.assertTrue(os.path.samefile(process, want), process)
        self.assertEqual(crt, process)
        self.assertIn("NVIDIA's shader cache: the game's own folder", err)

    def test_setup_trims_with_the_cap(self):
        d = tempfile.mkdtemp(dir=self.folder)
        sub = self.make_set(os.path.join(d, 'nvidia'), 'gone', 2, 86400)
        self.make_set(os.path.join(d, 'nvidia'), 'kept', 2, 3600)
        _, err = self.run_test('setup', d, SSBU_NV_CACHE_MB='3')
        self.assertEqual(sorted(p.name for p in sub.iterdir()), ['kept.bin', 'kept.toc'])
        self.assertIn('1 old sets removed', err)

    def test_the_players_own_path_is_kept(self):
        d = tempfile.mkdtemp(dir=self.folder)
        out, _ = self.run_test('setup', d, __GL_SHADER_DISK_CACHE_PATH='D:\\mine')
        self.assertTrue(out[0].startswith('setup D:\\mine|'))
        self.assertFalse(os.path.exists(os.path.join(d, 'nvidia')))

    def test_off(self):
        d = tempfile.mkdtemp(dir=self.folder)
        out, err = self.run_test('setup', d, SSBU_NV_CACHE='0')
        self.assertEqual(out[0], 'setup -|-')
        self.assertIn('SSBU_NV_CACHE=0', err)

    def test_setting_words(self):
        out, _ = self.run_test('words', '0', '0', 'words', '1', '0', 'words', '1', '10240', 'words', '1', '0xFFFFFFFF',
                               'words', '1', '512', 'words', '1', '102400')
        self.assertEqual(out, ['words Driver Default', 'words Driver Default', 'words 10 GB', 'words Unlimited', 'words 512 MB',
                               'words 100 GB'])


if __name__ == '__main__':
    unittest.main()
