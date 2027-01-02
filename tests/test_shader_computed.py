"""The pipelines nobody was seen to draw (tools/shaders/), and how the game gets one it has not loaded (runtime/gpu_vk_ask.c). Every file here
is made up: no byte of the game's."""
from pathlib import Path
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc
from shaders import computed as C
from shaders import effects, models, stored

FIGHT = (effects.TRIANGLES, 2, 1, 1, 4, 0, 6, 7)   # (an effect's own state: a model, back sides left out, depth read and written, blended)


def effect_file(emitters, programs):
    """An effect file: emitters are (variation, render bytes, model?), programs the places (in the file) of each variation's two headers."""
    out = bytearray(0x40)
    out[:4] = b'VFXB'

    def section(tag, child, following, own, body):
        return tag + struct.pack('<5I', 0x20 + len(body), child, following, 0, own) + bytes(8) + body
    parts = []
    for number, render, model in emitters:
        body = bytearray(0x920)
        struct.pack_into('<I', body, effects.VARIATION, number)
        body[effects.RENDER:effects.RENDER + 8] = render
        body[effects.PRIMITIVE:effects.PRIMITIVE + 8] = bytes(8) if model else b'\xff' * 8
        parts.append(section(b'EMTR', effects.NONE, 0x20 + len(body), 0x20, bytes(body)))
    parts[-1] = parts[-1][:12] + struct.pack('<I', effects.NONE) + parts[-1][16:]
    sets = section(b'ESET', 0x20, effects.NONE, 0x20, b''.join(parts))
    listed = section(b'ESTA', 0x20, 0x20 + len(sets), 0x20, sets)
    out += listed
    # (the variations: a table of them, then for each a program, two codes and where their headers are)
    base = len(out) + 0x20
    n = len(programs)
    body = bytearray(0x100 + n * 0x40 + n * 0x100)
    struct.pack_into('<I', body, 0x7C, n)
    struct.pack_into('<Q', body, 0x80, 0x100)
    for i, pair in enumerate(programs):
        program = 0x100 + n * 0x40 + i * 0x100
        struct.pack_into('<Q', body, 0x100 + i * 0x40 + 0x10, program)
        for k, (slot, place) in enumerate(zip((0x08, 0x28), pair)):
            code = program + 0x40 + k * 0x40
            struct.pack_into('<Q', body, program + slot, code)
            struct.pack_into('<Q', body, code + 0x10, place - 0x30 - base)
    out += section(b'GRSN', effects.NONE, effects.NONE, 0x20, bytes(body))
    return bytes(out)


def record(vs, ps, state, outputs=3):
    return b'\1\0\0\0\0\0\0\0' + C.KEY.pack(vs, 0, 0, 0) + C.KEY.pack(ps, 0, outputs, 1) + bytes(16) + C.STATE.pack(*state) + bytes(4)


class FilesTests(unittest.TestCase):
    def test_an_effect_file_says_its_pairs_and_their_state(self):
        solid, added = bytes((0, 1, 0, 1, 0, 0, 0, 1)), bytes((0, 1, 0, 0, 0, 0, 1, 0))
        data = effect_file([(0, solid, True), (1, added, False), (0, solid, True)], [(0x9000, 0x9100), (0x9200, 0x9300)])
        self.assertEqual(effects.drawn(data), {(0x9000, 0x9100, (effects.TRIANGLES, 2, 1, 1, 4, 0, 6, 7)), (0x9200, 0x9300, (effects.STRIP, 0, 1, 0, 4, 0, 6, 1))})

    def test_what_is_not_known_is_left_out_not_guessed(self):
        odd = bytes((0, 1, 0, 1, 0, 0, 9, 0))   # (a blending no file was seen with)
        self.assertEqual(effects.drawn(effect_file([(0, odd, True)], [(0x9000, 0x9100)])), set())
        self.assertEqual(effects.drawn(effect_file([(7, bytes(8), True)], [(0x9000, 0x9100)])), set())   # (a variation that is not there)
        whole = effect_file([(0, bytes(8), True)], [(0x9000, 0x9100)])
        for cut in range(0, len(whole), 97):   # (cut anywhere: nothing, or what it says, and no error)
            self.assertLessEqual(effects.drawn(whole[:cut]), effects.drawn(whole))
        for not_one in (b'', b'VFXB', os.urandom(0x400)):
            self.assertEqual(effects.drawn(not_one), set())
            self.assertEqual(models.pairs(not_one), set())
            self.assertEqual(models.named(not_one), [])


class ListTests(unittest.TestCase):
    PROGRAMS = [(0x10, 3, 0), (0x20, 0, 1), (0x30, 5, 0), (0x40, 0, 1), (0x50, 0, 2)]   # (two of each kind, and one with jump tables)

    def states(self, found, vs, ps):
        return [C.STATE.unpack_from(r, C.AT) for r in found if C.KEY.unpack_from(r, C.VS)[0] == vs and C.KEY.unpack_from(r, C.PS)[0] == ps]

    def test_an_effect_seen_in_one_picture_is_made_for_the_other(self):
        seen = C.effect_state(FIGHT, C.RGB10A2, C.KEEP_ALPHA)
        found = C.compute(C.Said(), self.PROGRAMS, [record(0x10, 0x20, seen)])
        self.assertEqual(len(found), 1)
        state, = self.states(found, 0x10, 0x20)
        self.assertEqual(state[C.COLOUR], C.RGBA8)
        self.assertEqual([i for i in range(91) if state[i] != seen[i]], [C.COLOUR])

    def test_an_effect_never_seen_is_made_for_both_pictures(self):
        said = C.Said()
        said.effects = {(2, 3, FIGHT), (2, 4, FIGHT), (4, 3, FIGHT)}
        found = C.compute(said, self.PROGRAMS, [])
        self.assertEqual({(s[C.COLOUR], s[C.ALPHA_DESTINATION]) for s in self.states(found, 0x30, 0x40)},
                         {(c, a) for c in (C.RGBA8, C.RGB10A2) for a in (C.KEEP_ALPHA, FIGHT[7])})
        self.assertEqual(len(found), 4)   # (none for the program that no record can name)
        self.assertEqual({C.KEY.unpack_from(r, C.PS)[2] for r in found}, {5})   # (the pixel program's version is the one for its vertex program's outputs)

    def test_a_model_is_made_with_the_alpha_test_too(self):
        said = C.Said()
        said.library = {(0, 1)}
        solid = C.effect_state((effects.TRIANGLES, 2, 1, 1, 4, 0, 1, 0), C.RGB10A2, 0)
        solid[C.STENCIL], solid[C.FACES:C.FACES + 8] = 1, C.FACES_ON
        found = C.compute(said, self.PROGRAMS, [record(0x10, 0x20, solid)])
        self.assertEqual(len(self.states(found, 0x10, 0x20)), 3)   # (two pictures, with and without the stencil buffer: one of the four was seen)
        self.assertEqual(len(self.states(found, 0x10, C.alpha_tested(0x20))), 4)

    def test_nothing_twice_and_nothing_that_is_listed(self):
        said = C.Said()
        said.effects = {(0, 1, FIGHT)}
        first = C.compute(said, self.PROGRAMS, [])
        self.assertEqual(len(first), len(set(first)))
        self.assertEqual(C.compute(said, self.PROGRAMS, first), [])

    def test_what_the_files_said_is_kept(self):
        said = C.Said()
        said.effects, said.library = {(2, 3, FIGHT)}, {(0, 1)}
        with tempfile.TemporaryDirectory() as folder:
            self.assertIsNone(C.Said.load(folder))
            said.save(folder)
            again = C.Said.load(folder)
            self.assertEqual((again.effects, again.library), (said.effects, said.library))
            path = Path(folder, C.SAID)
            path.write_bytes(path.read_bytes()[:-1])   # (cut: not taken)
            self.assertIsNone(C.Said.load(folder))

    def test_the_games_records_are_these(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        self.assertIn('typedef struct WarmRecord { u32 kind, sum; WarmKey vs, ps; PipeKey key; } WarmRecord;', source)
        self.assertEqual(C.AT + C.STATE.size + 4, C.RECORD)
        most = int(source.split('#define WARM_RECORDS ')[1].split()[0])
        head, shipped = C.records(ROOT / 'media/vulkan_pipelines.warm')
        self.assertIsNotNone(head)
        self.assertLess(len(shipped) + C.MOST, most)
        self.assertEqual(len(shipped), len(set(shipped)))


class StoredTests(unittest.TestCase):
    """The files are looked at once, not at the end of every preparation."""

    def test_only_what_nobody_has_seen_to(self):
        with tempfile.TemporaryDirectory() as cache:
            def names(how, began):
                return sorted(os.path.basename(p) for p in stored.left(cache, how, began))
            for n in ('a.spv', 'b.dxbc', 'prepared.json'):
                Path(cache, n).write_bytes(b'x')
            made = os.stat(Path(cache, 'a.spv')).st_ctime
            self.assertEqual(names('xpress8k', made + 60), ['a.spv', 'b.dxbc'])
            self.assertEqual(names('xpress8k', made - 60), ['b.dxbc'])   # (this run's own SPIR-V is stored as it is made)
            stored.note(cache, 'xpress8k', made + 30)
            self.assertEqual(names('xpress8k', made + 60), [])
            self.assertEqual(names('xpress16k', made + 60), ['a.spv', 'b.dxbc'])   # (stored in another way now)
            stored.note(cache, 'xpress8k', made - 30)
            self.assertEqual(names('xpress8k', made + 60), ['a.spv', 'b.dxbc'])   # (a game wrote them since)
            Path(cache, stored.NOTE).write_text('cut')
            self.assertEqual(names('xpress8k', made + 60), ['a.spv', 'b.dxbc'])


@unittest.skipUnless(os.path.exists(cc.CLANG) if os.name == 'nt' else shutil.which('clang'), 'needs clang')
class AskTests(unittest.TestCase):
    """The drawing thread asks the driver for what was prepared and not loaded: for a short while in each frame, and no driver that is slow at it."""

    def run_ask(self, body, env=None, part='ask', before=''):
        with tempfile.TemporaryDirectory() as folder:
            Path(folder, 't.c').write_text(f'#include "gpu_vk_{part}.h"\n{before}\n#include <stdio.h>\nint main(void) {{\n' + body + '\n    return 0;\n}\n')
            exe = Path(folder, 't.exe')
            src, ask, runtime = Path(folder, 't.c'), ROOT / f'runtime/gpu_vk_{part}.c', str(ROOT / 'runtime')
            line = [cc.CLANG, '/nologo', '/O2', '-w', '-I' + runtime, *cc.LINK_FLAGS, str(src), str(ask), '/Fo' + folder + os.sep, '/Fe' + str(exe), '/link',
                    *cc.LINK_OPTIONS] if os.name == 'nt' else [
                        'clang', '-O2', '-w', '-idirafter', runtime + '/macos/include', '-I' + runtime + '/linux/include', '-I' + runtime, str(src), str(ask), '-o', str(exe)]
            made = subprocess.run(line, capture_output=True, text=True)
            self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
            return subprocess.run([str(exe)], capture_output=True, text=True, env={**os.environ, **(env or {})})

    def test_a_frame_has_an_end(self):
        run = self.run_ask('''    vk_ask_open(1);
    int n = 0;
    while (n < 100 && vk_ask_may(VK_ASK_PIPELINE, 1)) { vk_ask_took(VK_ASK_PIPELINE, 500000, 1); n++; }
    int same = vk_ask_may(VK_ASK_PROGRAM, 1), next = vk_ask_may(VK_ASK_PIPELINE, 2);
    printf("%d %d %d", n, same, next);''')
        self.assertEqual(run.stdout.split(), ['6', '0', '1'])

    def test_a_driver_that_compiles_is_not_asked_again(self):
        run = self.run_ask('''    vk_ask_open(1);
    int n = 0;
    for (u64 f = 0; f < 100; f++) if (vk_ask_may(VK_ASK_PIPELINE, f)) { vk_ask_took(VK_ASK_PIPELINE, 50000000, 1); n++; }
    printf("%d %d", n, vk_ask_may(VK_ASK_PROGRAM, 200));''')
        self.assertEqual(run.stdout.split(), ['4', '1'])
        self.assertIn('not asked for as they are drawn any more', run.stderr)

    def test_off(self):
        body = '    vk_ask_open(%d); printf("%%d %%d", vk_ask_may(VK_ASK_PIPELINE, 1), vk_ask_may(VK_ASK_PROGRAM, 1));'
        self.assertEqual(self.run_ask(body % 0).stdout, '0 1')
        self.assertEqual(self.run_ask(body % 1, {'SSBU_VK_ASK': '0'}).stdout, '0 0')

    def test_ready_is_what_the_driver_says_of_some(self):
        """One of the records in `bad` is not there (or has no file): evenly spread ones are asked for, and a few missing are no sign."""
        before = """static u32 bad, asked[64], n; static int kind;
static int ask(const void *r) { u32 i = *(const u32 *)r; asked[n++] = i; return i % 2 && kind == 9 ? VK_READY_NOT_ASKED : i % 100 < bad ? kind : VK_READY_THERE; }"""
        body = """    static u32 all[3200]; VkReady r = {0};
    for (u32 i = 0; i < 3200; i++) all[i] = i;
    bad = %d; kind = %s;
    vk_ready_ask(&r, all, %d, 4, ask);
    printf("%%u %%u %%u %%d", r.asked, r.there, asked[1], vk_ready_said(&r));"""
        for bad, kind, of, said in ((0, 'VK_READY_GONE', 3200, '32 32 100 0'), (100, 'VK_READY_GONE', 3200, '32 0 100 1'), (100, 'VK_READY_NO_FILE', 3200, '32 0 100 2'),
                                    (4, 'VK_READY_GONE', 32, '32 28 1 0'), (5, 'VK_READY_GONE', 32, '32 27 1 1'), (100, 'VK_READY_GONE', 5, '5 0 1 0')):
            self.assertEqual(self.run_ask(body % (bad, kind, of), part='ready', before=before).stdout, said, (bad, kind, of))

    def test_a_game_that_prepared_starts_once_more_and_only_once(self):
        """The driver reads its cache as a process begins: without a new one, all that was just prepared was compiled a second time in the game."""
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        prep = source.split('static DWORD WINAPI prep_main(void *arg) {')[1].split('\n}\n')[0]
        self.assertLess(prep.index('pass_run();'), prep.index('if (!pass_failed && !passed_before && ready_read(NULL)) start_again();'))
        again = source.split('static void start_again(void) {')[1].split('\n}\n')[0]
        restart = again.index('settings_restart_as_is();')   # (Host and Join are kept)
        self.assertLess(again.index('SSBU_SHADERS_PREPARED'), restart)
        self.assertLess(again.index('trial_closed();'), restart)   # (no strike against Vulkan)
        self.assertLess(again.index('DeleteFileA(warm_marker);'), restart)   # (nor a loading that failed)
        self.assertIn('passed_before != 1', source.split('static int pass_wanted(void) {')[1].split('\n}\n')[0])

    def test_a_driver_that_does_not_keep_them_is_not_given_them_at_every_start(self):
        """Lost: prepared once. Still gone at the next start (a shader cache that is turned off): said, and left alone until a start finds them."""
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        lost = source.split('static int ready_lost(void) {')[1].split('\n}\n')[0]
        found, taken, noted, left, gone = (lost.index(t) for t in (
            'if (said == VK_READY_YES) { if (passed_before != 1) DeleteFileA(path); return said; }', 'nv_cache_taken()', 'write_file(path, &now, sizeof now);',
            'if (!once) {', 'ready_path(path, sizeof path);'))
        self.assertTrue(found < taken < noted < left < gone)
        self.assertIn('return VK_READY_YES;', lost[left:gone])

    def test_a_draw_asks_before_a_maker_is_given_it(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        ask = source.split('static int pipe_ask(Pipe *e) {')[1].split('\n}\n')[0]
        self.assertLess(ask.index('!pc_hold'), ask.index('pipe_make_as(e, 1)'))   # (never while the cache is being written)
        self.assertIn('if (!there) job_add(&e->job);', ask)
        make = source.split('static int pipe_make_as(Pipe *e, int ask) {')[1].split('\n}\n')[0]
        self.assertLess(make.index('VK_PIPELINE_CREATE_FAIL_ON_PIPELINE_COMPILE_REQUIRED_BIT'), make.index('vkCreateGraphicsPipelines('))
        self.assertLess(make.index('if (ask && r != VK_SUCCESS) return 0;'), make.index('cannot make a pipeline'))


if __name__ == '__main__':
    unittest.main()
