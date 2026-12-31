"""OpenSmash's own compiler for Apple silicon (tools/mac/occ_arm.c) and its place in the macOS build (tools/mac/gen_mac.py), on
made-up code. The long runs are tools/dev/mac/occarm.py's, and tools/mac/boottest/boottest.py --generated starts a whole game."""
import os
import re
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PATHS = [os.path.join(ROOT, 'tools', 'mac'), os.path.join(ROOT, 'tools')]
sys.path[:0] = [os.path.join(ROOT, 'tools', 'dev', 'mac'), *PATHS, os.path.join(ROOT, 'tests')]

import occ_arm  # noqa: E402
from own_toolchain import toolchain_of  # noqa: E402

HERE = occ_arm.supported()
if HERE:
    import occarm  # noqa: E402
    import occarm_programs as programs  # noqa: E402


@unittest.skipUnless(HERE, 'for Apple silicon')
class SameAsTheC(unittest.TestCase):
    """Its code and the lifter's C, statement by statement, on the same registers and memory."""
    maxDiff = None   # (the first differences whole)

    def compared(self, kind, count, fault=0, stops=False, seed=11):
        with tempfile.TemporaryDirectory() as d:
            b = occarm.build(programs.sample(kind, seed, count), d, fault, stops=stops)
            total, _how, lines, _marks = occarm.run(b, 3, 2)
        self.assertGreater(total['same'], 300 if fault else 1000)
        return total['wrong'], lines

    def test_single_instructions(self):
        self.assertEqual(self.compared('words', 6), (0, []))

    def test_programs(self):
        self.assertEqual(self.compared('mix', 80), (0, []))

    def test_programs_stopped_at_each_block(self):
        self.assertEqual(self.compared('mix', 80, stops=True), (0, []))

    def test_landing_pads(self):
        self.assertEqual(self.compared('pads', 80), (0, []))

    def test_a_plugin(self):   # (its flags cross calls)
        self.assertEqual(self.compared('plugin', 80), (0, []))

    def test_two_functions_that_each_catch(self):
        """The least there is: bl, return, and a landing pad that returns, twice. The second's exception lands by its own table,
        whatever the linker (Xcode 16.4's gave every function of the object the first's)."""
        a, b, callee = 4096, 4096 + 5 * 4, 4096 + 11 * 4
        call = lambda pc: 0x94000000 | (callee - pc) // 4
        first = [call(a), programs.RET, 0x91000400, programs.RET, programs.NOP]                     # (the pad: add x0, x0, #1)
        second = [0x91000421, 0x91000421, 0x91000421, call(b + 12), programs.RET, programs.RET]     # (another place, another pad)
        with tempfile.TemporaryDirectory() as d:
            img, funcs = programs.pack([first, second, [programs.RET]], programs.random.Random(1))
            pads = {a: [(a, a + 4, a + 8)], b: [(b + 12, b + 16, b + 20)]}
            made = occarm.build(programs.Sample(img, funcs, pads=pads), d)
            total, how, lines, _marks = occarm.run(made, 100, 1)
        self.assertGreater(total['threw'], 20)
        self.assertGreater(how['return/return'], 200)
        self.assertEqual((total['wrong'], lines), (0, []))

    def test_a_jump_too_far_for_its_form(self):
        """A test-and-branch reaches 32 KB: a function where one does not is made again, with long jumps."""
        with tempfile.TemporaryDirectory() as d:
            b = occarm.build(programs.sample('mix', 5, 2, 9000), d, 100)
            self.assertGreater(b['stats']['again'], 0)
            total, _how, lines, _marks = occarm.run(b, 3, 1)
        self.assertGreater(total['same'], 300)
        self.assertEqual((total['wrong'], lines), (0, []))

    def test_a_planted_mistake_is_seen(self):
        for fault, kind in ((1, 'pads'), (13, 'mix'), (40, 'plugin'), (41, 'plugin')):
            self.assertGreater(self.compared(kind, 80, fault)[0], 0, occarm.FAULTS[fault])

    def test_the_object(self):
        """x18 is the system's; the same code twice is the same object; a build's object has no more than the runtime's names."""
        s = programs.sample('pads', 12, 60)
        with tempfile.TemporaryDirectory() as d:
            made = []
            for n in ('a_occ.obj', 'b_occ.obj'):
                path = os.path.join(d, n)
                done, left, _missing, stats = occ_arm.Module(s.lifter(), s.funcs, {a for a, _ in s.funcs}).compile(path)
                self.assertEqual((len(done), left), (len(s.funcs), {}))
                self.assertEqual(stats['insns'], sum(z for _a, z in s.funcs) // 4)
                with open(path, 'rb') as f:
                    made.append(f.read())
            self.assertEqual(*made)
            code = subprocess.run(['xcrun', 'llvm-objdump', '-d', '--no-show-raw-insn', path], capture_output=True, text=True, check=True).stdout
            names = subprocess.run(['nm', '-u', path], capture_output=True, text=True, check=True).stdout.split()
            local = subprocess.run(['nm', '-m', path], capture_output=True, text=True, check=True).stdout
            info = subprocess.run(['xcrun', 'llvm-objdump', '--macho', '--unwind-info', path], capture_output=True, text=True, check=True).stdout
        self.assertGreater(len(re.findall(r'\bx17\b', code)), 10)
        self.assertEqual(re.findall(r'\b[xw]18\b', code), [])
        # (each function's exception table begins at a symbol of its own, as clang's do)
        tables = [int(x, 16) for x in re.findall(r'LSDA: +(0x\w+)', info)]
        self.assertGreater(len(tables), 10)
        self.assertEqual(sorted(tables), sorted(int(x, 16) for x in re.findall(r'(?m)^(\w+) \(__TEXT,__gcc_except_tab\) non-external GCC_except_table\d+$', local)))
        self.assertEqual([n for n in names if not n.startswith(('_f_71', '_rt_', '_occ_', '__ZT', '___gxx'))], [])


@unittest.skipUnless(HERE, 'for Apple silicon')
class InTheBuild(unittest.TestCase):
    """gen_mac.py's part of the generator, in a process of its own: importing it patches tools/occ_build.py."""

    def run_there(self, code, **env):
        env = {**{k: v for k, v in os.environ.items() if not k.startswith('SSBU_')}, **env}
        r = subprocess.run([sys.executable, '-c', f'import sys; sys.path[:0] = {PATHS!r}\nimport gen_mac, occ_build, coldcode, os\n' + code],
                           env=env, capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.split('\n')[:-1]

    def test_the_switch(self):
        say = 'print(occ_build.mode(), bool(occ_build.fingerprint_tag("main")))'
        self.assertEqual(self.run_there(say), ['hot True'])
        self.assertEqual(self.run_there(say, SSBU_OCC='split'), ['hot True'])
        self.assertNotEqual(*(self.run_there('print(occ_build.fingerprint_tag("main"))', SSBU_OCC=w) for w in ('1', 'split')))
        self.assertEqual(self.run_there(say, SSBU_OCC='0'), [' False'])
        self.assertEqual(self.run_there(say, SSBU_OCC='all'), ['all True'])
        # (recomp.py's build_all sets SSBU_OCC to 0 when it writes the C alone: the word given at the start holds)
        self.assertEqual(self.run_there(say, SSBU_OCC='0', SSBU_OCC_MAC='1'), ['hot True'])

    def test_who_makes_what(self):
        """Ours takes all of a module the lists hold but what its own list names; with split, Windows' hot and untested ones are
        clang's too. A module the lists do not hold, or whose file is another, is clang's whole."""
        code = '''
funcs = [(16 * i, 16) for i in range(8)]
real, asked = coldcode.listed, []
occ_build._entry = lambda name, env=None: (1, "h", {0, 16}) if name == "known" else None
occ_build._untested = lambda name: (1, "u", {32}) if name == "known" else None
coldcode.listed = lambda name, path, starts, e, log=print: e[2] if e and path == "right" else None
gen_mac.coldcode_load = coldcode._load
coldcode._load = lambda path: {"known": (1, "m", {48})} if path == gen_mac.UNTESTED else gen_mac.coldcode_load(path)
quiet = lambda *a: None
print(sorted(occ_build.chosen("known", "right", funcs, quiet)))
print(sorted(occ_build.chosen("known", "another file", funcs, quiet)))
print(sorted(occ_build.chosen("unknown", "right", funcs, quiet)))
os.environ["SSBU_FLAGS_XFER"] = "1"
print(sorted(occ_build.chosen("known", "right", funcs, quiet)))
'''
        every = '[0, 16, 32, 64, 80, 96, 112]'
        self.assertEqual(self.run_there(code), [every, '[]', '[]', every])   # (the last one a plugin: the same)
        self.assertEqual(self.run_there(code, SSBU_OCC='split'), ['[64, 80, 96, 112]', '[]', '[]', '[64, 80, 96, 112]'])

    def test_no_compiler(self):
        """Ours cannot be made: the build goes on with clang alone and says so."""
        lines = self.run_there('''
def no(*a, **k): raise RuntimeError("made up")
gen_mac.occ_arm.dll = no
occ_build.prepare()
print(occ_build.mode() or "off")''')
        self.assertEqual(lines[-1], 'off')
        self.assertIn('made up', lines[-2])

    def test_no_compiler_and_no_room(self):
        """Ours cannot be made: clang's C and objects take more than the installer asked for, which stops the build before the
        first of the C is written; with ours, or with the room, it goes on."""
        lines = self.run_there('''
import tempfile, types, disk_room, recomp as rc
out = tempfile.mkdtemp()
told = lambda n: disk_room.__dict__.update(free_gb=lambda path: n, SAID=os.path.join(out, "said.txt"))
text = types.SimpleNamespace(mem=0, end=1000)
rc.module_paths = lambda exefs: {"main": os.path.join(exefs, "main")}
rc.boot_module = rc.Module = lambda path: types.SimpleNamespace(text=text, build_id="made up")
rc.check = lambda *a: None
rc.module_fingerprints = lambda names: {n: ("f", None) for n in names}
class Written(Exception): pass
def kept_imports(*a): raise Written()   # (the next thing build_all does)
rc.kept_imports = kept_imports
occ_build.stay_on_clang = lambda *a, **k: False
def go(free):
    told(free)
    try: rc.build_all(out, out, 4, False)
    except SystemExit as e: print("stopped", e.code, "9.0 GB there" in disk_room.said(), os.listdir(out))
    except Written: print("goes on")
os.environ["SSBU_COMPACT"], os.environ[gen_mac.VAR] = "obj", "1"
gen_mac.occ_arm.dll = lambda: None
from_env = rc.tidy.from_env
rc.tidy.from_env = lambda tree, log=print: from_env(out)
go(5)
def no(*a, **k): raise RuntimeError("made up")
gen_mac.occ_arm.dll = no
go(5)
go(9.5)''')
        self.assertEqual([x for x in lines if x.startswith(('stopped', 'goes on'))], ['goes on', "stopped 28 True []", 'goes on'])

    def test_tail_calls(self):
        """The jumps from function to function, found by our library as tools/lift.py finds them."""
        lines = self.run_there('''
import lift, random, struct
r, found = random.Random(5), 0
for _ in range(40):
    n = 4000
    def word(i):
        t = r.randrange(-300, 300)
        return r.choice([lambda: 5 << 26 | t & 0x3FFFFFF, lambda: 0x54 << 24 | (t & 0x7FFFF) << 5 | r.randrange(32), lambda: r.choice([0x34, 0x35, 0xB4, 0xB5]) << 24 | (t & 0x7FFFF) << 5,
                         lambda: r.choice([0x36, 0x37, 0xB6, 0xB7]) << 24 | (t & 0x3FFF) << 5, lambda: r.getrandbits(32), lambda: 0xD65F03C0, lambda: 0xD4000001, lambda: 0xD4200000, lambda: 0, lambda: 0xE7FFDEFE])()
    image, at, funcs = struct.pack(f"<{n}I", *map(word, range(n))), 0, []
    while at < 4 * n - 400:
        size = 4 * r.randrange(0, 40) + (r.randrange(4) if r.random() < .1 else 0)
        funcs.append((at, size)); at += (size + 3 & ~3) + 4 * (r.random() < .3)
    entries = {a for a, _ in funcs if r.random() < .8} | {r.randrange(-50, 5 * n) for _ in range(50)}
    ours, there = gen_mac.occ_arm.tail_calls(image, funcs, entries), gen_mac.tail_calls_there(image, funcs, entries)
    assert ours == there and lift.tail_calls is gen_mac.tail_calls
    found += sum(map(len, ours.values()))
print(found > 500, gen_mac.occ_arm.tail_calls(image, [(0, 4 * n + 4)], entries))''')
        self.assertEqual(lines, ['True None'])

    def test_the_shared_generator_is_as_it_is(self):
        """recomp.py by itself (what Windows and Linux run) knows nothing of it."""
        import occ_build
        self.assertNotIn('gen_mac', occ_build.emit.__module__)
        for name in ('recomp.py', 'occ_build.py', 'modcache.py', 'lift.py'):
            with open(os.path.join(ROOT, 'tools', name), encoding='utf-8') as f:
                self.assertNotRegex(f.read(), r'occ_arm|gen_mac', name)


@unittest.skipUnless(HERE, 'for Apple silicon')
class MachineCodeGame(unittest.TestCase):
    """The boot test's modules as machine code (tools/mac/boottest/assemble.py) read back by the generator's own readers."""

    def test_modules(self):
        sys.path.insert(0, os.path.join(ROOT, 'tools', 'mac', 'boottest'))
        import assemble
        import boottest
        import eh
        import recomp
        with toolchain_of('mac'):
            import toolchain
        with tempfile.TemporaryDirectory() as d:
            for name, functions in (('main', 14), ('subsdk0', 2), ('sdk', 6)):
                assemble.module(name, d, os.path.join(d, 'exefs'), boottest.image(name), toolchain.CLANG)
                mod = recomp.Module(os.path.join(d, 'exefs', name))
                found, funcs = recomp.functions(mod)
                self.assertEqual(len(funcs), functions, name)
                self.assertFalse(recomp.plugin_like(mod, found, recomp.sizes_of(mod)))
                self.assertEqual(bool(eh.landing_pads(mod)), name == 'main')


if __name__ == '__main__':
    unittest.main()
