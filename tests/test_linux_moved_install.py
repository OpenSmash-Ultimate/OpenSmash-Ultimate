"""An OpenSmash folder that was moved, renamed or copied keeps its compiled game on Linux (tools/linux/toolchain.py
moved_tree, build_linux.py use_tree): an update of one stopped with "The build failed". Made-up folders."""
import ast
import os
import tempfile
import unittest
from pathlib import Path

SOURCE = Path(__file__).resolve().parent.parent / 'tools' / 'linux' / 'toolchain.py'


def functions(*names):
    """These functions of toolchain.py alone (the file looks for a compiler when it loads)."""
    text, g = SOURCE.read_text(encoding='utf-8'), {'os': os}
    for node in ast.parse(text).body:
        if isinstance(node, ast.FunctionDef) and node.name in names:
            exec(ast.get_source_segment(text, node), g)
    return g


class MovedInstall(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='moved-')
        self.addCleanup(temp.cleanup)
        self.top = Path(temp.name)
        self.g = functions('same_path', 'read_port_stamp', 'write_port_stamp', 'moved_tree')
        self.old, self.new = str(self.top / 'old'), str(self.top / 'new')

    def moved(self, out=None):
        out = out or os.path.join(self.new, 'build-linux')
        return self.g['moved_tree'](self.g['read_port_stamp'](out), self.new, out)

    def test_moved_or_renamed(self):
        self.g['write_port_stamp'](os.path.join(self.new, 'build-linux'), self.old)
        self.assertTrue(self.moved())

    def test_only_what_is_in_it_moved(self):
        os.makedirs(os.path.join(self.old, 'logs'))   # (the old folder stayed, with neither the game's code nor its build)
        self.g['write_port_stamp'](os.path.join(self.new, 'build-linux'), self.old)
        self.assertTrue(self.moved())

    def test_copied(self):
        for folder in (self.old, self.new):
            self.g['write_port_stamp'](os.path.join(folder, 'build-linux'), self.old)
        self.assertTrue(self.moved())

    def test_another_tree_s_game_is_not_this_one_s(self):
        os.makedirs(os.path.join(self.old, 'build'))   # (a tree compiled into this one's folder with --port)
        self.g['write_port_stamp'](os.path.join(self.new, 'build-linux'), self.old)
        self.assertFalse(self.moved())
        elsewhere = str(self.top / 'out')
        self.g['write_port_stamp'](elsewhere, str(self.top / 'gone'))
        self.assertFalse(self.moved(elsewhere))

    def test_no_stamp(self):
        self.assertFalse(self.moved())


if __name__ == '__main__':
    unittest.main()
