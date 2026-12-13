from pathlib import Path
import hashlib
import os
import runpy
import sys
import struct
import subprocess
import tempfile
import unittest

WORK = Path(__file__).resolve().parent
PS = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
SCRIPT = WORK.parent / 'tools/Unlock-All-Fighters.ps1'
ORIGINAL = runpy.run_path(str(WORK.parent / 'tools/unlock_all.py'), run_name='unlock_reference')
# The tools check the game version by its main module: 13.0.5's build ID.
BUILD_ID = '21450C647B8C5940ED5B68218EA128FD3C5D597D'
_VERSION, SAVE_SIZE, FLAGS, MILESTONES, REACHED = ORIGINAL['LAYOUTS'][BUILD_ID]
FIGHTER_MILESTONES = ORIGINAL['FIGHTER_MILESTONES']
OLD_RECORDS = 0x54FEA8      # (where the tools before 0.6.0 put a record per fighter: 6 milestones early)
OLD_DARK_SAMUS = OLD_RECORDS + 8 * 4
CORE = (WORK.parent / 'OpenSmash.Core/CompleteSave.cs').read_text(encoding='utf-8')


def old_tool(data):
    """data as the unlock tool before 0.6.0 left it: every fighter selectable, a "joined" record (how 3) per
    unlocked fighter at OLD_RECORDS + 8 * save_no"""
    rec = 2026 | 11 << 12 | 1 << 16 | 9 << 21 | 3 << 48 | 1 << 63
    for n in set(range(74)) - ORIGINAL['STARTERS']:
        data[FLAGS + 8 * n] = 1
        data[FLAGS + 8 * n + 1:FLAGS + 8 * n + 4] = b'\0\0\0'
        struct.pack_into('<Q', data, OLD_RECORDS + 8 * n, rec)
    return data


def reached(data, m):
    return data[REACHED + m // 8] >> (m % 8) & 1


def write_main(tree, build_id):
    """A stand-in for <tree>/dump/exefs/main: just the NSO header fields the tools read."""
    path = tree / 'dump/exefs/main'
    path.parent.mkdir(parents=True, exist_ok=True)
    head = bytearray(0x100)
    head[:4] = b'NSO0'
    head[0x40:0x40 + len(build_id) // 2] = bytes.fromhex(build_id)
    path.write_bytes(head)


def write_save(tree):
    """A made-up <tree>/save/user/save_data/system_data.bin of the known layout; (its path, its bytes)."""
    save = tree / 'save/user/save_data/system_data.bin'
    save.parent.mkdir(parents=True)
    data = bytearray(SAVE_SIZE)
    struct.pack_into('<I', data, 0, len(data))
    for n in ORIGINAL['STARTERS']:
        data[FLAGS + n * 8] = 1
    # A locked rematch candidate with an existing encounter order.
    data[FLAGS + 10 * 8 + 1] = 3
    data[FLAGS + 10 * 8 + 4] = 1
    save.write_bytes(data)
    return save, bytes(data)


class SameLayoutAsCompleteSave(unittest.TestCase):
    def test_offsets(self):
        # (the tools and the launcher's complete save write the same tables)
        for name, value in (('Flags', FLAGS), ('Milestones', MILESTONES), ('MilestonesReached', REACHED), ('OldDarkSamus', OLD_DARK_SAMUS)):
            self.assertRegex(CORE, r'\b%s = 0x%X\b' % (name, value))
        self.assertIn('new[] { 0 }.Concat(Enumerable.Range(2, 64))', CORE)
        self.assertEqual(FIGHTER_MILESTONES, [0] + list(range(2, 66)))


def py_unlock(root, save):
    return subprocess.run([sys.executable, str(WORK.parent / 'tools/unlock_all.py'), '--root', str(root), '--save', str(save)],
                          capture_output=True, text=True)


class OldToolSaveTests(unittest.TestCase):
    """A save the tool before 0.6.0 unlocked: run again, only its misplaced record (before the milestone table) is
    cleared and the milestones get their "already shown" bits; its records inside the table stay.
    OPENSMASH_TEST_REAL_SAVE=<a copy of such a save>: the same on that copy."""

    def check(self, before):
        temp = tempfile.TemporaryDirectory(prefix='unlock-test-', dir=WORK)
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        write_main(root, BUILD_ID)
        saves = []
        for tool in ('py', 'ps'):
            save = root / tool / 'save/user/save_data/system_data.bin'
            save.parent.mkdir(parents=True)
            save.write_bytes(before)
            if tool == 'py':
                result = py_unlock(root, save)
            elif PS.exists():
                result = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
                                         f"function Get-Process {{ @() }}; & '{SCRIPT}' -Root '{root}' -SavePath '{save}'"], capture_output=True, text=True)
            else:
                continue
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            after = save.read_bytes()
            changed = {i for i, (a, b) in enumerate(zip(before, after)) if a != b}
            allowed = set(range(OLD_DARK_SAMUS, OLD_DARK_SAMUS + 8)) | set(range(REACHED, REACHED + 9))
            for m in FIGHTER_MILESTONES:
                if not struct.unpack_from('<Q', before, MILESTONES + 8 * m)[0]:
                    allowed |= set(range(MILESTONES + 8 * m, MILESTONES + 8 * m + 8))
            self.assertLessEqual(changed, allowed, tool)
            self.assertEqual(after[OLD_DARK_SAMUS:OLD_DARK_SAMUS + 8], bytes(8), tool)
            self.assertEqual(after[OLD_RECORDS:OLD_DARK_SAMUS], before[OLD_RECORDS:OLD_DARK_SAMUS], tool)
            for m in FIGHTER_MILESTONES:
                self.assertTrue(reached(after, m) and struct.unpack_from('<Q', after, MILESTONES + 8 * m)[0] >> 63, (tool, m))
            saves.append(after)
            again = py_unlock(root, save)
            self.assertEqual(again.returncode, 0, again.stdout + again.stderr)
            self.assertEqual(save.read_bytes(), after, tool)
        if len(saves) == 2:
            self.assertEqual([i for i in range(len(before)) if saves[0][i] != saves[1][i] and not (MILESTONES <= i < REACHED)], [],
                             'python and PowerShell agree (but for the record dates)')

    def test_made_up(self):
        data = bytearray(SAVE_SIZE)
        struct.pack_into('<I', data, 0, len(data))
        for n in ORIGINAL['STARTERS']:
            data[FLAGS + n * 8] = 1
        self.check(bytes(old_tool(data)))

    @unittest.skipUnless(os.environ.get('OPENSMASH_TEST_REAL_SAVE'), 'OPENSMASH_TEST_REAL_SAVE not set')
    def test_real_copy(self):
        before = Path(os.environ['OPENSMASH_TEST_REAL_SAVE']).read_bytes()
        self.assertEqual(struct.unpack_from('<Q', before, OLD_DARK_SAMUS)[0] >> 48 & 0xFF, 3, 'not a save the old tool wrote')
        self.check(before)


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class UnlockTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='unlock-test-', dir=WORK)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        write_main(self.root, BUILD_ID)
        self.save, self.before = write_save(self.root)

    def invoke(self, *args, mock_processes=True):
        # Only the process listing is mocked: the user's real running game stays untouched.
        command = 'function Get-Process { @() }; ' if mock_processes else ''
        command += (f"& '{str(SCRIPT).replace(chr(39), chr(39)*2)}' -Root '{self.root}' -SavePath '{self.save}' "
                    + ' '.join(args))
        return subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command], capture_output=True, text=True)

    def test_dry_run_preserves_save(self):
        result = self.invoke('-DryRun')
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('Fighters to unlock: 66', result.stdout)
        self.assertEqual(self.save.read_bytes(), self.before)
        self.assertFalse((self.root / 'save_backups').exists())

    def test_unlock_matches_reference_and_preserves_other_bytes(self):
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        data = self.save.read_bytes()
        flags = FLAGS
        changed = {i for i, (a, b) in enumerate(zip(self.before, data)) if a != b}
        allowed = set(range(REACHED, REACHED + 9))
        for n in range(len(ORIGINAL['FIGHTERS'])):
            allowed.update(range(flags + 8 * n, flags + 8 * n + 5))
            self.assertEqual(data[flags + 8 * n], 1)
        for m in FIGHTER_MILESTONES:
            allowed.update(range(MILESTONES + 8 * m, MILESTONES + 8 * m + 8))
        self.assertLessEqual(changed, allowed)
        self.assertEqual(data[flags + 10 * 8 + 1:flags + 10 * 8 + 4], b'\0\0\0')
        self.assertEqual(data[flags + 10 * 8 + 4], 1)
        self.assertEqual(data[OLD_RECORDS:MILESTONES], bytes(MILESTONES - OLD_RECORDS))   # (nothing before the table)
        for m in FIGHTER_MILESTONES:
            record = struct.unpack_from('<Q', data, MILESTONES + 8 * m)[0]
            self.assertTrue(record & (1 << 63))
            self.assertEqual((record >> 48) & 255, 4)
            self.assertGreaterEqual(record & 4095, 2026)
            self.assertTrue(reached(data, m))
        self.assertEqual(struct.unpack_from('<Q', data, MILESTONES + 8 * 1)[0], 0)
        self.assertEqual(struct.unpack_from('<Q', data, MILESTONES + 8 * 66)[0], 0)
        backups = list((self.root / 'save_backups').iterdir())
        self.assertEqual(len(backups), 1)
        self.assertEqual(backups[0].read_bytes(), self.before)
        reference = self.root / 'reference/save/user/save_data/system_data.bin'
        reference.parent.mkdir(parents=True)
        reference.write_bytes(self.before)
        comparison = subprocess.run([sys.executable, str(WORK.parent / 'tools/unlock_all.py'), '--root', str(self.root),
                                     '--save', str(reference)], capture_output=True, text=True)
        self.assertEqual(comparison.returncode, 0, comparison.stdout + comparison.stderr)
        self.assertEqual(reference.read_bytes()[flags:flags + 8 * 74], data[flags:flags + 8 * 74])
        self.assertEqual(bytes(reference.read_bytes()[REACHED:REACHED + 9]), bytes(data[REACHED:REACHED + 9]))
        again = self.invoke()
        self.assertEqual(again.returncode, 0, again.stdout + again.stderr)
        self.assertEqual(self.save.read_bytes(), data)
        self.assertEqual(len(list((self.root / 'save_backups').iterdir())), 1)

    def test_invalid_layout_rejected(self):
        data = bytearray(self.before)
        data[FLAGS] = 0
        self.save.write_bytes(data)
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.save.read_bytes(), data)
        self.assertFalse((self.root / 'save_backups').exists())

    def test_unknown_game_version_rejected(self):
        # Another game version (11.0.0's main): both refuse and change nothing.
        write_main(self.root, '4A3F8ED7DCCE3AD4541A3A2F7622B5B57FC8A55C')
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('knows the save layout', result.stdout + result.stderr)
        python = subprocess.run([sys.executable, str(WORK.parent / 'tools/unlock_all.py'), '--root', str(self.root),
                                 '--save', str(self.save)], capture_output=True, text=True)
        self.assertNotEqual(python.returncode, 0)
        self.assertEqual(self.save.read_bytes(), self.before)
        self.assertFalse((self.root / 'save_backups').exists())

    def test_running_game_guard_preserves_save(self):
        # A deterministic process-list mock with one item tests the refusal path.
        command = f"function Get-Process {{ [pscustomobject]@{{Id=1}} }}; & '{SCRIPT}' -Root '{self.root}' -SavePath '{self.save}'"
        result = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command], capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Close every SSBU', result.stdout)
        self.assertEqual(self.save.read_bytes(), self.before)

    def test_unfinished_save_refused(self):
        (self.root / 'save/user.commit').write_text('ssbu-save-journal 1\n')
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('stopped while it saved', result.stdout)
        self.assertEqual(self.save.read_bytes(), self.before)
        self.assertFalse((self.root / 'save_backups').exists())


class UnfinishedSaveTests(unittest.TestCase):
    """The game stopped mid-commit leaves save/<user>.commit, and its next start finishes that commit
    (runtime/hle_fs.c), which could write over an unlock made before: unlock_all.py refuses."""

    def test_refused(self):
        temp = tempfile.TemporaryDirectory(prefix='unlock-test-', dir=WORK)
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        write_main(root, BUILD_ID)
        save, before = write_save(root)
        (root / 'save/user.commit').write_text('ssbu-save-journal 1\n')
        result = subprocess.run([sys.executable, str(WORK.parent / 'tools/unlock_all.py'), '--root', str(root), '--save', str(save)],
                                capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('stopped while it saved', result.stdout + result.stderr)
        self.assertEqual(save.read_bytes(), before)
        self.assertFalse((root / 'save_backups').exists())
        (root / 'save/user.commit').unlink()
        result = subprocess.run([sys.executable, str(WORK.parent / 'tools/unlock_all.py'), '--root', str(root), '--save', str(save)],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotEqual(save.read_bytes(), before)


if __name__ == '__main__':
    unittest.main(verbosity=2)
