"""gpu_shader.c writes a program whose branches all go forward as nested ifs for the Vulkan translator (emit_ifs), and keeps
the dispatch loop for the rest. Small vertex programs written here, translated by the real gpu_shader.c."""
import os
import re
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False

MAIN = r'''
#include <setjmp.h>
#include <stdio.h>
#include <stdlib.h>
#include "%s/runtime/gpu_shader.h"
_Noreturn void rt_fatal(const char *fmt, ...) { (void)fmt; puts("fatal"); exit(3); }
static u32 zero(void *user, u32 bank, u32 offset) { (void)user; (void)bank; (void)offset; return 0; }
int main(int argc, char **argv) {
    static u8 program[0x4000];
    FILE *f = fopen(argv[1], "rb");
    u32 n = (u32)fread(program, 1, sizeof program, f);
    ShaderInfo info;
    char *text = shader_translate(SHADER_HLSL_GLSLANG, program, n, SHADER_VERTEX, 0, NULL, 0, &info, zero, NULL);
    puts(text ? text : "none");
    return 0;
}
'''
# r0 *= a constant, o.pos.z = r0, p0 = true, and the flow instructions (their predicates: 7 always, 0 P0, 8 !P0)
MUL, OUT, P0 = 0x38681040a0070000, 0xeff07f800787ff00, 0x50900380e0077007


def flow(op, target, pred=7):
    return lambda at, places: {'exit': 0xE300000000000000, 'sync': 0xF0F8000000000000}[op] | pred << 16 | 15 if target is None else \
        {'bra': 0xE240000000000000, 'ssy': 0xE290000000000000}[op] | pred << 16 | (15 if op == 'bra' else 0) | ((places[target] - at - 8) & 0xFFFFFF) << 20


EXIT, SYNC = (lambda p=7: flow('exit', None, p)), (lambda p=7: flow('sync', None, p))


def program(*code):   # (a string names the next instruction)
    places, at, words = {}, [], []
    a = 0x50
    for x in code:
        if isinstance(x, str):
            places[x] = a + 8 if a % 32 == 0x10 else a
            continue
        if a % 32 == 0x10:   # (every fourth word: scheduling)
            a += 8
        at.append((a, x))
        a += 8
    memory = {k: x(k, places) if callable(x) else x for k, x in at}
    words = [memory.get(k, 0) for k in range(0x50, a, 8)] + [0xE2400FFFFF87000F] * 4
    return bytes(0x50) + struct.pack(f'<{len(words)}Q', *words)


@unittest.skipUnless(HAVE, 'Windows with clang (deps/llvm) only')
class IfsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.mkdtemp(prefix='shaderifs ')
        Path(cls.folder, 'main.c').write_text(MAIN % ROOT.as_posix())
        cls.exe = os.path.join(cls.folder, 'ifs.exe')
        r = subprocess.run([cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, os.path.join(cls.folder, 'main.c'), str(ROOT / 'runtime' / 'gpu_shader.c'),
                            '/Fe' + cls.exe, '/Fo' + cls.folder + os.sep, '/link', *cc.LINK_OPTIONS], cwd=ROOT, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    def text(self, code, **env):
        path = os.path.join(self.folder, 'program.bin')
        Path(path).write_bytes(program(*code))
        r = subprocess.run([self.exe, path], capture_output=True, text=True, env=dict(os.environ, **env))
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return r.stdout

    def shape(self, text):   # main's ifs, outputs and return, in order
        body = text[text.index(' main('):]
        self.assertNotIn('guard_', body)
        self.assertEqual(body.count('return finish(o);'), 1)
        return [m.replace(' ', '') for m in re.findall(r'if \(!?p0\) \{|\} else \{|o\.pos\.z =|return finish', body)]

    def test_if(self):   # the usual: SSY join; @!P0 SYNC; ...; SYNC; join
        code = (P0, flow('ssy', 'join'), SYNC(8), OUT, SYNC(), 'join', MUL, EXIT())
        self.assertEqual(self.shape(self.text(code)), ['if(p0){', 'o.pos.z=', 'returnfinish'])
        self.assertIn('guard_', self.text(code, SSBU_SHADER_IFS='0'))

    def test_if_else(self):
        code = (P0, flow('bra', 'else', 8), OUT, flow('bra', 'join'), 'else', MUL, OUT, 'join', OUT, EXIT())
        self.assertEqual(self.shape(self.text(code)), ['if(p0){', 'o.pos.z=', '}else{', 'o.pos.z=', 'o.pos.z=', 'returnfinish'])

    def test_early_exit(self):   # what follows an exit is in an if: one return, at the end
        code = (P0, flow('ssy', 'join'), EXIT(8), OUT, SYNC(), 'join', EXIT(0), OUT, EXIT())
        self.assertEqual(self.shape(self.text(code)), ['if(p0){', 'o.pos.z=', 'if(!p0){', 'o.pos.z=', 'returnfinish'])

    def test_the_rest_keeps_the_loop(self):
        loop = (P0, 'again', MUL, flow('bra', 'again', 0), OUT, EXIT())
        crossing = (P0, flow('bra', 'b', 0), 'a', OUT, flow('bra', 'c', 0), 'b', MUL, OUT, 'c', OUT, EXIT())   # b has two ways in
        inside = (P0, flow('bra', 'join', 0), OUT, EXIT(0), OUT, 'join', MUL, EXIT())   # an exit from inside an if
        for code in (loop, crossing, inside):
            self.assertIn('guard_', self.text(code))


if __name__ == '__main__':
    unittest.main()
