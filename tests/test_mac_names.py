"""What the macOS tools take from the shared ones is there: a name changed for another system shows here, on any system, and
not first when a Mac builds the game (occ_build.SUFFIX became suffix(), and no Mac could)."""
import ast
import glob
import os
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOOLS = os.path.join(ROOT, "tools")


def parsed(path):
    with open(path, encoding="utf-8") as f:
        return ast.parse(f.read())


def names(tree):
    """The module's own names, wherever in the file they are given (but for what functions and classes hold)."""
    found, left = set(), list(tree.body)
    while left:
        n = left.pop()
        if isinstance(n, (ast.FunctionDef, ast.ClassDef)):
            found.add(n.name)
            found.update(g for x in ast.walk(n) if isinstance(x, ast.Global) for g in x.names)
            continue
        if isinstance(n, (ast.Import, ast.ImportFrom)):
            found.update((a.asname or a.name).split(".")[0] for a in n.names)
        elif isinstance(n, ast.Name) and isinstance(n.ctx, ast.Store):
            found.add(n.id)
        left += ast.iter_child_nodes(n)
    return found


def missing(tree, there):
    """(line, "module.name") of each name the tree takes from a module of `there` ({module: names}) that is not one of its."""
    called = {}
    for n in ast.walk(tree):
        if isinstance(n, ast.Import):
            called.update({a.asname or a.name: a.name for a in n.names if a.name in there})
    out = [(n.lineno, f"{n.module}.{a.name}") for n in ast.walk(tree) if isinstance(n, ast.ImportFrom) and n.module in there
           for a in n.names if a.name not in there[n.module]]
    given = {(n.value.id, n.attr) for n in ast.walk(tree) if isinstance(n, ast.Attribute) and isinstance(n.value, ast.Name)
             and isinstance(n.ctx, ast.Store)}
    return out + [(n.lineno, f"{called[n.value.id]}.{n.attr}") for n in ast.walk(tree)
                  if isinstance(n, ast.Attribute) and isinstance(n.value, ast.Name) and n.value.id in called
                  and isinstance(n.ctx, ast.Load) and n.attr not in there[called[n.value.id]] | {"__file__", "__doc__", "__name__"}
                  and (n.value.id, n.attr) not in given]


class MacNames(unittest.TestCase):
    def test_all_there(self):
        there = {os.path.basename(p)[:-3]: names(parsed(p)) for p in glob.glob(os.path.join(TOOLS, "*.py"))}
        for path in sorted(glob.glob(os.path.join(TOOLS, "mac", "*.py"))):
            with self.subTest(os.path.basename(path)):
                self.assertEqual(missing(parsed(path), there), [])

    def test_a_name_gone_is_seen(self):
        there = {"occ_build": names(ast.parse("def suffix():\n    return 1\nif 1:\n    LISTING = 2\n"))}
        self.assertEqual(missing(ast.parse("import occ_build as o\no.suffix(), o.LISTING, o.SUFFIX"), there), [(2, "occ_build.SUFFIX")])


if __name__ == "__main__":
    unittest.main()
