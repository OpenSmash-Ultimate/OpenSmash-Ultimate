"""tools/skyline.py SAME_PROGRAM: an update to a file named there is no reason to build the game again, any other edit is."""
import hashlib
import sys
import tempfile
import unittest
from pathlib import Path

TOOLS = Path(__file__).resolve().parent.parent / 'tools'
sys.path.insert(0, str(TOOLS))
import skyline  # noqa: E402


class SameProgram(unittest.TestCase):
    def test_the_list_is_this_versions(self):
        """Red after an edit to one of them: does it change what the program is made of? Then take the file off the list; else name
        its new SHA-256 there."""
        for rel, digest in skyline.SAME_PROGRAM.items():
            now = hashlib.sha256((TOOLS.parent / rel).read_bytes().replace(b'\r\n', b'\n')).hexdigest()
            self.assertEqual(digest, now, rel)
            self.assertIn(rel, skyline.NOT_BUILT)

    def test_another_edit_is_a_reason(self):
        with tempfile.TemporaryDirectory() as tmp:
            rel = 'tools/build_game.py'
            source = (TOOLS.parent / rel).read_bytes()
            Path(tmp, 'tools').mkdir()
            Path(tmp, rel).write_bytes(source.replace(b'\r\n', b'\n').replace(b'\n', b'\r\n'))
            self.assertEqual(skyline._same_program(tmp), (rel,))
            Path(tmp, rel).write_bytes(source + b'# one more\n')
            self.assertEqual(skyline._same_program(tmp), ())
            self.assertEqual(skyline._same_program(tmp + '/none'), ())

    def test_a_new_version_number_is_no_reason(self):
        """Every release changes tools/release_version.txt: only the launchers and the installers read it, on every system."""
        for system in ('windows', 'linux', 'macos'):
            self.assertIn('tools/release_version.txt', skyline.not_built(system))


if __name__ == '__main__':
    unittest.main()
