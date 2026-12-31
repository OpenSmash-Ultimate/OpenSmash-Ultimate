"""Every mod's switch and ARCropolis' code patches' (mods/mods.json), as the game's settings menu,
the launcher and the build see them:
  - runtime/mod_switch.h and runtime/mod_diff.h through tools/dev/modswitchtest.c (mods.json read in
    its order, with titles and escapes; the code patches' rule; what differs between two mod sets);
  - tools/os_mods.py: "switch" (the menu's: mods.json only, an apply asked for the next start), "--all",
    enable/disable of ":code_patches" (the launcher's, no apply), and the code patches' rule;
  - tools/lift.py: a code patch lifted both ways behind rt_code_patches_on, the original's form the
    game's own instruction as without patches.
Made-up mods and words only; the C part needs clang-cl on Windows, clang or cc elsewhere."""
from pathlib import Path
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import unittest.mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402
import lift  # noqa: E402
import mods  # noqa: E402
import os_mods  # noqa: E402

if os.name == 'nt':
    COMPILER = cc.CLANG if (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)) else None
else:
    COMPILER = shutil.which('clang') or shutil.which('cc')


@unittest.skipUnless(COMPILER, 'needs a C compiler (clang-cl on Windows, clang or cc elsewhere)')
class Headers(unittest.TestCase):
    def test_modswitchtest(self):
        with tempfile.TemporaryDirectory(prefix='modswitchtest ') as d:
            src = str(ROOT / 'tools' / 'dev' / 'modswitchtest.c')
            if os.name == 'nt':
                exe = os.path.join(d, 'modswitchtest.exe')
                cmd = [COMPILER, '/nologo', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + exe, '/Fo' + os.path.join(d, 'modswitchtest.obj'),
                       '/link', *cc.LINK_OPTIONS]
            else:
                exe = os.path.join(d, 'modswitchtest')
                cmd = [COMPILER, '-O1', '-w', src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertRegex(r.stdout, r'\d+ checks, 0 failed\n$')


class OsMods(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix='os_mods ')
        self.addCleanup(shutil.rmtree, self.dir, True)
        for name in ('Alpha', 'Beta'):
            os.makedirs(os.path.join(self.dir, 'mods', name))
        self.tree = mods.Tree(self.dir)
        state = self.tree.load()
        state['mods']['Alpha'].update(enabled=True, title='The Alpha')
        self.tree.save(state)

    def run_cmd(self, *argv):
        lines = []
        with unittest.mock.patch.object(os_mods.mods, 'Tree', lambda root: self.tree), \
                unittest.mock.patch.object(os_mods.mods, 'apply', lambda tree, log: lines.append('applied')), \
                unittest.mock.patch('builtins.print', lambda *a, **k: lines.append(' '.join(map(str, a)))):
            code = os_mods.main(['os_mods.py', *argv])
        return code, lines

    def state(self):
        with open(os.path.join(self.dir, 'mods', 'mods.json'), encoding='utf-8') as f:
            return json.load(f)

    def pending(self):
        return os.path.exists(os.path.join(self.dir, 'dump', 'mods', 'apply_pending'))

    def test_switch_writes_and_asks_for_an_apply(self):
        code, lines = self.run_cmd('switch', 'Beta', 'on')
        self.assertEqual(code, 0)
        self.assertNotIn('applied', lines)   # (not now: at the game's next start)
        self.assertTrue(self.state()['mods']['Beta']['enabled'])
        self.assertEqual(self.state()['mods']['Alpha']['title'], 'The Alpha')   # (the rest kept)
        self.assertTrue(self.pending())

    def test_vanilla_drops_a_pending_apply(self):
        # (0.6.0) Vanilla after a switch: the game must not apply the mods at its start (hle_mod_switch.c mods_start)
        self.run_cmd('switch', 'Beta', 'on')
        self.assertTrue(self.pending())
        os.makedirs(os.path.join(self.dir, 'dump', 'modules'))
        with open(self.tree.cfg, 'w', encoding='utf-8') as f:
            f.write('romfs.bin\n')
        mods.play_vanilla(self.tree, log=lambda *a: None)
        self.assertFalse(self.pending())
        with open(os.path.join(self.dir, 'dump', 'mods', 'applied.json'), encoding='utf-8') as f:
            self.assertEqual(json.load(f)['mods'], [])
        self.assertTrue(self.state()['mods']['Beta']['enabled'])   # (the list kept for the next Modded start)

    def test_switch_to_the_same_asks_nothing(self):
        self.run_cmd('switch', 'Alpha', 'on')
        self.assertFalse(self.pending())

    def test_all_off(self):
        self.run_cmd('switch', 'Beta', 'on')
        self.run_cmd('switch', '--all', 'off')
        self.assertEqual({n: m['enabled'] for n, m in self.state()['mods'].items()}, {'Alpha': False, 'Beta': False})

    def test_code_patches(self):
        self.assertFalse(os_mods.code_patches_on(self.tree))   # (auto: no mod runs - no dump/skyline/mods.txt)
        os.makedirs(os.path.join(self.dir, 'dump', 'skyline'))
        with open(os.path.join(self.dir, 'dump', 'skyline', 'mods.txt'), 'w') as f:
            f.write('Alpha\n')
        self.assertTrue(os_mods.code_patches_on(self.tree))   # (auto: a mod runs)
        code, lines = self.run_cmd('disable', os_mods.CODE)   # (the launcher's switch)
        self.assertEqual(code, 0)
        self.assertNotIn('applied', lines)
        self.assertIs(self.state()['code_patches'], False)
        self.assertFalse(os_mods.code_patches_on(self.tree))
        self.run_cmd('switch', os_mods.CODE, 'on')   # (the menu's)
        self.assertIs(self.state()['code_patches'], True)
        self.assertFalse(self.pending())   # (read at start: no apply)

    def test_code_patches_shown_is_the_setting(self):
        # (the launcher's row: auto reads ON while a mod is on, even right after a vanilla start ran none)
        self.run_cmd('switch', 'Alpha', 'on')
        self.assertFalse(os_mods.code_patches_on(self.tree))   # (no dump/skyline/mods.txt: the last start ran no mod)
        self.assertTrue(os_mods.code_patches_shown(self.tree))
        self.run_cmd('switch', '--all', 'off')
        self.assertFalse(os_mods.code_patches_shown(self.tree))
        self.run_cmd('switch', 'Alpha', 'on')
        self.run_cmd('disable', os_mods.CODE)
        self.assertFalse(os_mods.code_patches_shown(self.tree))   # (an explicit OFF stays OFF)

    def test_code_patches_not_removed(self):
        code, lines = self.run_cmd('remove', os_mods.CODE)
        self.assertEqual(code, 1)
        self.assertTrue(any('turn them off instead' in line for line in lines))

    def result(self, lines):
        line = [x for x in lines if x.startswith('RESULT ')][-1]
        return json.loads(line[len('RESULT '):])

    def test_conflicts(self):
        """The launcher's Check card: files two turned-on mods both change, the later one's kept."""
        for name in ('Alpha', 'Beta'):
            path = os.path.join(self.dir, 'mods', name, 'fighter', 'mario', 'model', 'body', 'c00')
            os.makedirs(path)
            with open(os.path.join(path, 'def_mario_001_col.nutexb'), 'wb') as f:
                f.write(name.encode())
        self.run_cmd('switch', 'Beta', 'on')
        code, lines = self.run_cmd('conflicts')
        self.assertEqual(code, 0)
        got = self.result(lines)
        self.assertTrue(got['ok'])
        self.assertEqual([c['path'] for c in got['conflicts']], ['fighter/mario/model/body/c00/def_mario_001_col.nutexb'])
        self.assertEqual(got['conflicts'][0]['mods'][-1], got['conflicts'][0]['wins'])

    def test_updates_name_their_page(self):
        found = [{'name': 'Alpha', 'title': 'The Alpha', 'installed': 'a.zip', 'newest': 'b.zip', 'file_id': '9'}]
        state = self.tree.load()
        state['mods']['Alpha']['gamebanana'] = 1234
        self.tree.save(state)
        with unittest.mock.patch.object(os_mods.mods, 'updates', lambda tree: [dict(u) for u in found]):
            code, lines = self.run_cmd('updates')
        self.assertEqual(code, 0)
        self.assertEqual(self.result(lines)['updates'][0]['gamebanana'], '1234')   # (install 1234 9 updates it)

    def test_a_mod_taken_down_does_not_stop_the_update_check(self):
        state = self.tree.load()
        state['mods']['Alpha'].update(gamebanana=1, file_id=5)
        state['mods']['Beta'].update(gamebanana=2, file_id=5)
        self.tree.save(state)
        error = os_mods.mods.urllib.error.HTTPError

        def answer(code):
            def get(path):
                if path.startswith('/Mod/1?'):
                    raise error(path, code, 'no', {}, None)
                return {'_aFiles': [{'_idRow': 9, '_tsDateAdded': 2, '_sFile': 'new.zip'}]}, None
            return unittest.mock.patch.object(os_mods.mods, 'gamebanana_get', get)
        with answer(404):
            self.assertEqual([(u['name'], u['file_id']) for u in os_mods.mods.updates(self.tree)], [('Beta', 9)])
        with answer(503), self.assertRaises(error):   # (GameBanana itself is down: nothing is known)
            os_mods.mods.updates(self.tree)

    def test_add_takes_a_file_and_a_folder(self):
        import zipfile
        with tempfile.TemporaryDirectory() as away:
            packed = os.path.join(away, 'Red Suit.zip')
            with zipfile.ZipFile(packed, 'w') as z:
                z.writestr('Red Suit/fighter/mario/a.nutexb', b'x')
            folder = os.path.join(away, 'Night v1.2')   # (the mod is one level down, as a download unpacks)
            os.makedirs(os.path.join(folder, 'Night', 'stage'))
            with open(os.path.join(folder, 'Night', 'stage', 'b.nutexb'), 'wb') as f:
                f.write(b'x')
            empty = os.path.join(away, 'notes')
            os.makedirs(empty)
            code, lines = self.run_cmd('add', packed, folder)
            self.assertEqual((code, self.result(lines)['names']), (0, ['Red Suit', 'Night v1.2']))
            self.assertIn('applied', lines)
            self.assertTrue(os.path.isfile(os.path.join(self.dir, 'mods', 'Night v1.2', 'stage', 'b.nutexb')))
            self.assertTrue(os.path.isfile(os.path.join(folder, 'Night', 'stage', 'b.nutexb')))   # (the player's own copy stays)
            self.assertTrue(self.state()['mods']['Red Suit']['enabled'])
            code, lines = self.run_cmd('add', empty)
            self.assertEqual(code, 1)
            self.assertEqual(self.result(lines)['error'], 'notes: There is no mod for the game in it.')
            cut = os.path.join(away, 'cut.zip')
            with open(packed, 'rb') as whole, open(cut, 'wb') as f:
                f.write(whole.read()[:40])
            os.rename(packed, os.path.join(away, 'Blue Suit.zip'))
            code, lines = self.run_cmd('add', cut, os.path.join(away, 'Blue Suit.zip'))   # (the other one still comes in)
            self.assertEqual(self.result(lines)['error'],
                             'cut.zip: The file is damaged or did not finish downloading. Download it again.')
            self.assertIn('Blue Suit', self.state()['mods'])

    def test_a_damaged_list_of_mods_is_read_from_its_copy(self):
        self.run_cmd('enable', 'Alpha')
        path = os.path.join(self.dir, 'mods', 'mods.json')
        before = self.state()
        for damaged in ('', '{"order": ["Alpha"', chr(0) * 40, '[]'):
            with open(path, 'w') as f:
                f.write(damaged)
            code, lines = self.run_cmd('disable', 'Alpha')
            self.assertEqual(code, 0, lines)
            after = self.state()
            self.assertEqual((after['order'], sorted(after['mods'])), (before['order'], sorted(before['mods'])))
            self.assertEqual({n: m for n, m in after['mods'].items() if n != 'Alpha'}, {n: m for n, m in before['mods'].items() if n != 'Alpha'})
            self.run_cmd('enable', 'Alpha')
        os.remove(path)   # (taken away on purpose: starts over)
        self.run_cmd('disable', 'Alpha')
        self.assertFalse(any(m['enabled'] for m in self.state()['mods'].values()))

    def test_a_copy_that_stops_half_way_leaves_nothing(self):
        with tempfile.TemporaryDirectory() as away:
            os.makedirs(os.path.join(away, 'Night', 'stage'))
            with open(os.path.join(away, 'Night', 'stage', 'b.nutexb'), 'wb') as f:
                f.write(b'x')
            before, copy = self.state(), shutil.copytree

            def full(source, to, *more, **how):   # (it calls itself for the folders inside)
                copy(source, to, *more, **how)
                raise OSError(28, 'No space left on device')
            with unittest.mock.patch('shutil.copytree', full):
                code, lines = self.run_cmd('add', os.path.join(away, 'Night'))
            self.assertEqual((code, self.state()), (1, before))
            self.assertIn('No space left', self.result(lines)['error'])
            self.assertEqual([n for n in os.listdir(os.path.join(self.dir, 'mods')) if 'ight' in n or n.startswith('.')], [])

    def test_a_mod_in_use_is_not_lost_when_its_download_is_added_again(self):
        tree = mods.Tree(self.dir)
        with tempfile.TemporaryDirectory() as away:
            folder = os.path.join(away, 'Night')
            os.makedirs(os.path.join(folder, 'stage'))

            def write(what):
                with open(os.path.join(folder, 'stage', 'b.nutexb'), 'wb') as f:
                    f.write(what)

            def there():
                with open(os.path.join(tree.mods, 'Night', 'stage', 'b.nutexb'), 'rb') as f:
                    return f.read()
            write(b'old')
            self.assertEqual(mods.install(tree, folder, meta={'md5': 'a'}), ['Night'])
            write(b'new')
            rename = os.rename
            for refused in ('Night', '.new-mod'):   # (Windows, with a file of that folder open: either step)
                def busy(source, to):
                    if os.path.basename(source) == refused:
                        raise PermissionError(13, 'The process cannot access the file')
                    rename(source, to)
                with unittest.mock.patch('os.rename', busy), unittest.mock.patch('time.sleep'):
                    with self.assertRaises(PermissionError):
                        mods.install(tree, folder, meta={'md5': 'a'})
                self.assertEqual((there(), 'Night' in self.state()['mods']), (b'old', True))
            waits = []

            def once(source, to):   # (a virus scanner: a moment later it goes)
                if not waits:
                    raise PermissionError(13, 'The process cannot access the file')
                rename(source, to)
            with unittest.mock.patch('os.rename', once), unittest.mock.patch('time.sleep', waits.append):
                self.assertEqual(mods.install(tree, folder, meta={'md5': 'a'}), ['Night'])
            self.assertEqual((there(), [n for n in os.listdir(tree.mods) if n.startswith('.')]), (b'new', []))

    def test_a_list_held_for_a_moment_is_waited_for(self):
        import builtins
        tree = mods.Tree(self.dir)
        tree.save(tree.load())
        state = tree.load()
        state['mods']['Alpha']['enabled'] = not state['mods']['Alpha']['enabled']
        with open(tree.state_path, 'w', encoding='utf-8') as f:   # (as the game writes it: the copy is older now)
            json.dump(state, f)
        real, tries = builtins.open, []

        def held(path, *more, **how):
            if path == tree.state_path and len(tries) < 2:
                tries.append(path)
                raise PermissionError(13, 'The process cannot access the file')
            return real(path, *more, **how)
        with unittest.mock.patch('builtins.open', held), unittest.mock.patch('time.sleep'):
            self.assertEqual(tree.read_state()['mods']['Alpha'], state['mods']['Alpha'])

    def test_export_then_import_a_list(self):
        listed = os.path.join(self.dir, 'mine.json')
        code, lines = self.run_cmd('export-list', listed)
        self.assertEqual((code, self.result(lines)['count']), (0, 2))
        code, lines = self.run_cmd('import-list', listed)   # (both here already: nothing to download)
        got = self.result(lines)
        self.assertEqual((code, sorted(got['already']), got['installed'], got['missing']), (0, ['Alpha', 'Beta'], [], []))
        self.assertIn('applied', lines)
        code, lines = self.run_cmd('import-list')
        self.assertEqual(code, 1)

    def test_no_such_mod(self):
        code, _ = self.run_cmd('switch', 'Gamma', 'on')
        self.assertEqual(code, 1)


class LiftSwitch(unittest.TestCase):
    """cmp x19, #8 at 0, patched to cmp x19, #256 (Aegis' first, recomp.CODE_PATCHES), then ret."""
    WORDS = (0xF100227F, 0xD65F03C0)

    def lifted(self, patches=None):
        img = struct.pack('<2I', *self.WORDS) + bytes(8)
        text, _reasons, _callees = lift.Lifter(img, {0}, patches=patches).lift_function(0, 8)
        return text

    def test_both_ways(self):
        plain = self.lifted()
        switched = self.lifted({0: ('switch', [0xF104027F])})
        patched = self.lifted({0: [0xF104027F]})   # (a plugin's patch: always)
        self.assertIn('if (rt_code_patches_on()) {', switched)
        # the original's form: the game's own instruction, as lifted without patches; the other the patch's
        own = lift.Lifter(struct.pack('<2I', *self.WORDS) + bytes(8), {0}, patches=None)
        own.fstart, own.fend, own.words, own.i = 0, 8, self.WORDS, 0
        stmt_own = own.insn(self.WORDS[0], 0)[0]
        own.words = (0xF104027F, self.WORDS[1])
        stmt_patch = own.insn(0xF104027F, 0)[0]
        self.assertIn(f'if (rt_code_patches_on()) {{ {stmt_patch} }} else {{ {stmt_own} }}', switched)
        self.assertNotIn('rt_code_patches_on', plain + patched)
        self.assertNotEqual(stmt_own, stmt_patch)


if __name__ == '__main__':
    unittest.main()
