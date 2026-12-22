"""The register cache (tools/regcache.py) and calls with a landing pad (runtime/recomp.h rt_call_pad) against
the unicorn AArch64 emulator, without the game. tools/dev/difftest.py compares single instructions and
functest.py functions without calls, so neither sees what is stored before a call and read back after it. Here
made-up programs of functions that call each other (random arithmetic, forward branches, loops,
conditional selects, with frames that keep x19-x22 as the ABI asks) are lifted, compiled with the game build's flags and run
from random registers: x0-x30 and SP must be the emulator's when the first function returns.

SSBU_REGCACHE_PROGRAMS sets how many programs (100)."""
import importlib.util
import os
from pathlib import Path
import random
import struct
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import lift  # noqa: E402
from test_isa import CAN_RUN_X86, WHY_NOT, compile_x86, link_x86, run_x86  # noqa: E402

PROGRAMS = int(os.environ.get('SSBU_REGCACHE_PROGRAMS', '100'))
FUNCTIONS, SIZE = 5, 0x400   # functions a program, bytes each is given
STACK, STACK_SIZE = 0x7200000000, 0x10000
RETURN = lift.BASE + 0xF00000   # (where the first function returns to: nothing is there)
RET, NOP = 0xD65F03C0, 0xD503201F
CALLER, CALLEE = [*range(16)], [19, 20, 21, 22]


def frame():
    """(prologue, epilogue): x29, x30 and x19-x22 kept on the stack."""
    return ([0xA9BC7BFD, 0xA90153F3, 0xA9025BF5, 0x910003FD],   # stp x29, x30, [sp, #-64]!; stp x19.., x21..; mov x29, sp
            [0xA94153F3, 0xA9425BF5, 0xA8C47BFD, RET])


def function(rng, index, at):
    """The words of one function at image offset `at`, and its call sites. It calls only later ones."""
    head, tail = frame()
    words = head + [0xD2800000 | rng.randrange(1 << 16) << 5 | r for r in CALLEE]   # movz: written before they are read
    regs, calls, open_branches, loop = CALLER + CALLEE[:3], [], [], None   # (x22 counts a loop)

    def some():
        return rng.choice(regs)
    for _ in range(rng.randrange(12, 50)):
        for branch in [b for b in open_branches if rng.random() < 0.3]:
            open_branches.remove(branch)
            words[branch] |= (len(words) - branch) << 5
        kind = rng.random()
        if kind < 0.45:     # add, sub, eor, orr x, x, x
            words.append(rng.choice((0x8B000000, 0xCB000000, 0xCA000000, 0xAA000000)) | some() << 16 | some() << 5 | some())
        elif kind < 0.55:   # movz x, #n
            words.append(0xD2800000 | rng.randrange(1 << 16) << 5 | some())
        elif kind < 0.65:   # cmp x, x; csel x, x, x, cond
            words += [0xEB00001F | some() << 16 | some() << 5, 0x9A800000 | some() << 16 | rng.randrange(14) << 12 | some() << 5 | some()]
        elif kind < 0.78:   # cbz / cbnz x, forward
            open_branches.append(len(words))
            words.append(rng.choice((0xB4000000, 0xB5000000)) | some())
        elif kind < 0.84 and loop is None and not open_branches:   # (nothing jumps in past the count)
            words.append(0xD2800000 | rng.randrange(1, 4) << 5 | 22)
            loop = len(words)
        elif kind < 0.90 and loop and not open_branches:   # subs-free countdown: sub x22, x22, #1; cbnz x22, back
            words.append(0xD10006D6)
            words.append(0xB5000000 | (loop - len(words) & 0x7FFFF) << 5 | 22)
            loop = 0
        elif index + 1 < FUNCTIONS:   # bl
            to = rng.randrange(index + 1, FUNCTIONS) * SIZE
            calls.append(at + 4 * len(words))
            words.append(0x94000000 | (to - calls[-1]) >> 2 & 0x3FFFFFF)
    for branch in open_branches:
        words[branch] |= (len(words) - branch) << 5
    end = at + 4 * len(words)
    return words + tail, calls, end


def program(seed):
    """(image, function sizes, landing pads, exact callers) of a made-up program."""
    rng = random.Random(seed)
    image, sizes, pads, exact = bytearray(struct.pack('<I', NOP) * (FUNCTIONS * SIZE // 4)), {}, {}, set()
    for i in range(FUNCTIONS):
        at = i * SIZE
        words, calls, end = function(rng, i, at)
        assert 4 * len(words) <= SIZE
        struct.pack_into(f'<{len(words)}I', image, at, *words)
        sizes[at] = 4 * len(words)
        if calls and rng.random() < 0.4:   # (the pad is never landed in here, but makes the function careful)
            pads[at] = [(c, c + 4, end) for c in calls if rng.random() < 0.7]
        elif rng.random() < 0.2:
            exact.add(at)
    return bytes(image), sizes, pads, exact


def start(seed):
    rng = random.Random(~seed)
    return [rng.choice((0, 1, rng.getrandbits(16), rng.getrandbits(64))) for _ in range(30)]


def emulated(image, regs):
    """x0-x30 and SP when the emulator gets to RETURN."""
    from unicorn import Uc, UC_ARCH_ARM64, UC_MODE_ARM, arm64_const as a
    uc = Uc(UC_ARCH_ARM64, UC_MODE_ARM)
    uc.mem_map(lift.BASE, (len(image) + 0xFFF) & ~0xFFF)
    uc.mem_write(lift.BASE, image)
    uc.mem_map(STACK, STACK_SIZE)
    names = [getattr(a, f'UC_ARM64_REG_X{i}') for i in range(31)]
    for name, value in zip(names, [*regs, RETURN]):
        uc.reg_write(name, value)
    uc.reg_write(a.UC_ARM64_REG_SP, STACK + STACK_SIZE)
    uc.emu_start(lift.BASE, RETURN, count=1000000)
    assert uc.reg_read(a.UC_ARM64_REG_PC) == RETURN
    return [uc.reg_read(n) for n in names] + [uc.reg_read(a.UC_ARM64_REG_SP)]


def lifted(seed, image, sizes, pads, exact):
    """The program's C, its functions named for it (every program is at the same addresses)."""
    lifter = lift.Lifter(image, set(sizes), pads=pads, exact_callers=exact)
    out = [f'GuestFn f_{lift.BASE + at:x};' for at in sizes]
    for at, size in sizes.items():
        text, reasons, _callees = lifter.lift_function(at, size)
        assert not reasons, reasons
        out.append(text)
    text = '\n'.join(out)
    return text.replace(f'f_{lift.BASE >> 16:x}', f'p{seed}_{lift.BASE >> 16:x}')


MAIN = r'''
#include <stdio.h>
#ifdef _WIN32
__declspec(dllimport) void *__stdcall VirtualAlloc(void *, size_t, unsigned long, unsigned long);
#else
#include <sys/mman.h>
#endif
int main(void) {
    static Cpu cpu;
#ifdef _WIN32
    if (VirtualAlloc((void *)STACK, STACK_SIZE, 0x3000, 4) != (void *)STACK) return 2;
#else
    if (mmap(RT_HOST(STACK), STACK_SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON | MAP_FIXED, -1, 0) != RT_HOST(STACK)) return 2;
#endif
    for (unsigned i = 0; i < sizeof programs / sizeof *programs; i++) {
        for (int r = 0; r < 30; r++) cpu.x[r] = starts[i][r];
        cpu.x[30] = RETURN;
        cpu.sp = STACK + STACK_SIZE;
        programs[i](&cpu);
        for (int r = 0; r < 31; r++) printf("%llx ", (unsigned long long)cpu.x[r]);
        printf("%llx\n", (unsigned long long)cpu.sp);
    }
    return 0;
}
'''
# (the runtime's side of an exception: none is raised here)
FILTER = '''#include "recomp.h"
#ifdef _WIN32
int rt_eh_filter(struct _EXCEPTION_POINTERS *e, u64 sp, u64 lp) { return 0; }
#else
int rt_eh_filter(const RtEhSignal *e, u64 sp, u64 lp) { return 0; }
#endif
'''


@unittest.skipUnless(CAN_RUN_X86, WHY_NOT)
@unittest.skipUnless(importlib.util.find_spec('unicorn'), 'needs unicorn (tests/requirements-dev.txt)')
class RegcacheUnicornTests(unittest.TestCase):
    def test_programs_of_functions_that_call_each_other(self):
        nt = os.name == 'nt'
        cxx = [] if nt else ['-x', 'c++', '-std=gnu++20', '-fexceptions']
        made = {seed: program(seed) for seed in range(PROGRAMS)}
        want = {seed: emulated(p[0], start(seed)) for seed, p in made.items()}
        starts = ',\n'.join('{' + ', '.join(f'{v:#x}ull' for v in start(seed)) + '}' for seed in made)
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / 'filter.c').write_text(FILTER)
            compile_x86(d / 'filter.c', d / 'filter.o', 'x86-64-v2')
            for regcache in (True, False):
                with mock.patch.object(lift, 'REGCACHE', regcache):
                    code = '\n'.join(lifted(seed, *p) for seed, p in made.items())
                self.assertIn('rt_call_pad(', code)
                text = (code + f'\n#define STACK {STACK:#x}ull\n#define STACK_SIZE {STACK_SIZE:#x}ull\n#define RETURN {RETURN:#x}ull\n'
                        f'static const u64 starts[][30] = {{\n{starts}}};\n'
                        'static GuestFn *const programs[] = {' + ', '.join(f'p{seed}_{lift.BASE:x}' for seed in made) + '};\n')
                (d / 'g.c').write_text(('#include "recomp.h"\n' if nt else '#include "recomp.h"\nextern "C" {\n')
                                       + text + ('' if nt else '}\n') + MAIN)
                for opt in ('-O2', '-Od' if nt else '-O0'):
                    with self.subTest(regcache=regcache, opt=opt):
                        compile_x86(d / 'g.c', d / 'g.o', 'x86-64-v2', *cxx, opt=opt)
                        link_x86([d / 'g.o', d / 'filter.o', *([] if nt else ['-lc++' if sys.platform == 'darwin' else '-lstdc++'])],
                                 d / 'g.exe')
                        r = run_x86(d / 'g.exe')
                        self.assertEqual(r.returncode, 0, r.stderr)
                        got = [[int(v, 16) for v in line.split()] for line in r.stdout.splitlines()]
                        self.assertEqual(len(got), len(made))
                        wrong = {seed: [i for i in range(32) if g[i] != want[seed][i]] for seed, g in zip(made, got) if g != want[seed]}
                        self.assertEqual(wrong, {}, 'program: the registers that differ (31: SP)')


if __name__ == '__main__':
    unittest.main()
