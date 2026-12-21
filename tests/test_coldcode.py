"""tools/coldcode.py: the coverage list and the long-function rule (SSBU_COLD_O0, SSBU_BIG_O0)."""
import hashlib
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import coldcode  # noqa: E402


class ColdCode(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.nro = os.path.join(self.dir, "lua2cpp_test.nro")
        with open(self.nro, "wb") as f:
            f.write(b"module bytes")
        sha = hashlib.sha256(b"module bytes").hexdigest()
        self.list = os.path.join(self.dir, "list.txt")
        with open(self.list, "w", newline="\n") as f:
            f.write("# comment\n")
            f.write(f"lua2cpp_test {sha} 10 20 30\n")   # (hex offsets)
            f.write(f"lua2cpp_other {'0' * 64} 10\n")
        self.env = {"SSBU_COLD_LIST": self.list, "SSBU_COLD_MODULES": "all"}

    def test_shipped_list_reads(self):
        rows = coldcode._load(coldcode.LIST)
        self.assertGreater(len(rows), 80)
        self.assertTrue(all(len(sha) == 64 for sha, _d, _o in rows.values()))
        self.assertGreater(sum(len(o) for _s, _d, o in rows.values()), 60000)

    def test_executed(self):
        self.assertEqual(coldcode.executed("lua2cpp_test", self.nro, [0x10, 0x20, 0x30, 0x40], env=self.env), {0x10, 0x20, 0x30})

    def test_off(self):
        env = dict(self.env, SSBU_COLD_O0="0")
        self.assertIsNone(coldcode.executed("lua2cpp_test", self.nro, [10, 20, 30], env=env))
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_test", env), f"\nbig {coldcode.BIG_DEFAULT}")
        env["SSBU_BIG_O0"] = "0"
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_test", env), "")

    def test_other_module_bytes(self):
        self.assertIsNone(coldcode.executed("lua2cpp_other", self.nro, [10], log=lambda *_: None, env=self.env))

    def test_not_listed(self):
        self.assertIsNone(coldcode.executed("lua2cpp_none", self.nro, [10], env=self.env))
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_none", self.env), f"\nbig {coldcode.BIG_DEFAULT}")

    def test_another_lift(self):
        said = []
        self.assertIsNone(coldcode.executed("lua2cpp_test", self.nro, [0x10, 0x21, 0x31], log=said.append, env=self.env))
        self.assertTrue(said)

    def test_only_script_modules(self):
        self.assertEqual(coldcode.fingerprint_tag("main", self.env), "")
        self.assertEqual(coldcode.marks("arcropolis", self.nro, [10], env=self.env), (None, 0))
        executed, big = coldcode.marks("lua2cpp_test", self.nro, [0x10, 0x20, 0x30], env=self.env)
        self.assertEqual((executed, big), ({0x10, 0x20, 0x30}, coldcode.BIG_DEFAULT))

    def test_fingerprint_follows_the_line(self):
        a = coldcode.fingerprint_tag("lua2cpp_test", self.env)
        with open(self.list, "a", newline="\n") as f:
            f.write("lua2cpp_new " + "1" * 64 + " 5\n")
        coldcode._parsed.clear()
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_test", self.env), a)
        self.assertNotEqual(coldcode.fingerprint_tag("lua2cpp_new", self.env), coldcode.fingerprint_tag("lua2cpp_none", self.env))

    def test_modules_scope(self):
        env = dict(self.env, SSBU_COLD_MODULES="other, test", SSBU_BIG_MODULES="test")
        self.assertTrue(coldcode.cold_scope("lua2cpp_test", env))
        self.assertTrue(coldcode.cold_scope("lua2cpp_other", env))
        self.assertFalse(coldcode.cold_scope("lua2cpp_none", env))
        self.assertFalse(coldcode.cold_scope("main", env))
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_none", env), "")
        self.assertEqual(coldcode.marks("lua2cpp_none", self.nro, [0x10], env=env), (None, 0))
        self.assertEqual(coldcode.marks("lua2cpp_other", self.nro, [0x10], log=lambda *_: None, env=env), (None, 0))
        self.assertEqual(coldcode.marks("lua2cpp_test", self.nro, [0x10, 0x20, 0x30], env=env),
                         ({0x10, 0x20, 0x30}, coldcode.BIG_DEFAULT))
        self.assertTrue(coldcode.cold_scope("lua2cpp_none", self.env))

    def test_default_scope_item_only(self):
        env = {"SSBU_COLD_LIST": self.list}
        self.assertTrue(coldcode.cold_scope("lua2cpp_item", env))
        self.assertFalse(coldcode.cold_scope("lua2cpp_test", env))
        self.assertTrue(coldcode.big_scope("lua2cpp_test", env))
        self.assertEqual(coldcode.marks("lua2cpp_test", self.nro, [0x10, 0x20, 0x30], env=env), (None, coldcode.BIG_DEFAULT))
        self.assertEqual(coldcode.fingerprint_tag("lua2cpp_test", env), f"\nbig {coldcode.BIG_DEFAULT}")

    def test_big_threshold(self):
        self.assertEqual(coldcode.big_threshold({}), coldcode.BIG_DEFAULT)
        self.assertEqual(coldcode.big_threshold({"SSBU_BIG_O0": "50000"}), 50000)
        self.assertEqual(coldcode.big_threshold({"SSBU_BIG_O0": "0"}), 0)
        self.assertEqual(coldcode.big_threshold({"SSBU_BIG_O0": "x"}), coldcode.BIG_DEFAULT)


class GenOrder(unittest.TestCase):
    def test_biggest_script_module_first_plugins_last(self):
        import recomp
        d = tempfile.mkdtemp()
        paths = {}
        for name, size in (("small", 10), ("big", 1000), ("plugin", 5000)):
            p = os.path.join(d, name + ".nro")
            with open(p, "wb") as f:
                f.write(b"x" * size)
            paths[name] = p
        nro_was, recomp.NRO_DIR = recomp.NRO_DIR, d
        try:
            order = [n for n, _ in recomp.gen_order({"main": os.path.join(d, "exefs", "main"), **paths}, {"plugin"})]
            self.assertEqual(order, ["main", "big", "small", "plugin"])
            os.environ["SSBU_GEN_BIGGEST_FIRST"] = "0"
            self.assertEqual([n for n, _ in recomp.gen_order(paths, {"plugin"})], ["small", "big", "plugin"])
        finally:
            os.environ.pop("SSBU_GEN_BIGGEST_FIRST", None)
            recomp.NRO_DIR = nro_was


if __name__ == "__main__":
    unittest.main()
