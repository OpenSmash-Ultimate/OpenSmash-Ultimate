"""The Vulkan renderer's shader translator on Linux: tools/linux/build_glslang.py makes libssbu_glslang.so from
tools/glslang_shim.c and Khronos' release, and runtime/gpu_spirv.c loads it from lib/ beside the program. And
runtime/gpu_vk.c's guarded reads of guest memory that is gone, with host.c's part of them. Linux with clang; the
library's tests need deps/linux-toolchain/glslang (install-opensmash.sh). No game files."""
from pathlib import Path
import ctypes
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools' / 'linux'))

LINUX = sys.platform == 'linux' and shutil.which('clang') is not None
if LINUX:
    import build_glslang as bg  # noqa: E402

VERTEX = '''
cbuffer b0 : register(b0) { float4 c0[4]; };
Buffer<uint> t0 : register(t0);
float4 main(uint id : SV_VertexID) : SV_Position { return c0[id & 3] + asfloat(t0[id]); }
'''


def spirv(lib, stage, hlsl):
    """(the SPIR-V words, or None, and glslang's messages) of ssbu_hlsl_to_spirv, as gpu_spirv.c calls it."""
    words, count, log = ctypes.POINTER(ctypes.c_uint)(), ctypes.c_size_t(), ctypes.create_string_buffer(2000)
    ok = lib.ssbu_hlsl_to_spirv(stage, hlsl.encode(), ctypes.byref(words), ctypes.byref(count), log, ctypes.c_size_t(len(log)))
    if not ok:
        return None, log.value.decode()
    got = words[:count.value]
    lib.ssbu_spirv_free(words)
    return got, log.value.decode()


@unittest.skipUnless(LINUX, 'Linux with clang only')
class WithoutTheRelease(unittest.TestCase):
    def test_said_and_not_fatal(self):
        """No release unpacked: said, False, and a library of another source does not stay."""
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(bg, 'LIBS', [os.path.join(tmp, 'none.a')]):
            for name in (bg.SO, bg.SO[:-3] + '.key'):
                Path(tmp, name).write_bytes(b'old')
            said = []
            self.assertFalse(bg.build(tmp, log=said.append))
            self.assertIn('vkd3d-shader', said[0])
            self.assertEqual(os.listdir(tmp), [])


@unittest.skipUnless(LINUX and bg.have(), 'Linux with deps/linux-toolchain/glslang only')
class Library(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.mkdtemp(prefix='linux glslang ')   # (a path with a space)
        cls.said = []
        if not bg.build(cls.folder, log=cls.said.append):
            raise AssertionError('\n'.join(cls.said))
        cls.so = os.path.join(cls.folder, bg.SO)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.folder, ignore_errors=True)

    def test_translates(self):
        lib = ctypes.CDLL(self.so)
        lib.ssbu_glslang_version.restype = ctypes.c_uint32
        version = lib.ssbu_glslang_version()   # (in the SPIR-V cache files' names, as on Windows: tests/test_glslang.py)
        self.assertGreaterEqual(version >> 24, 1)
        self.assertEqual((version >> 16 & 0xFF, version >> 8 & 0xFF, version & 0xFF), (16, 6, 0))
        words, log = spirv(lib, 0, VERTEX)
        self.assertIsNotNone(words, log)
        self.assertEqual(words[:2], [0x07230203, 0x00010300])   # (SPIR-V 1.3)
        words, log = spirv(lib, 0, 'float4 main() : SV_Position { return nothing; }')
        self.assertIsNone(words)
        self.assertIn('nothing', log)

    def test_shows_only_its_functions(self):
        """A graphics driver has a SPIRV-Tools of its own in the same process: neither may take the other's."""
        out = subprocess.run(['nm', '-D', '--defined-only', self.so], capture_output=True, text=True, check=True).stdout
        self.assertEqual(sorted(line.split()[-1] for line in out.splitlines()),
                         ['ssbu_glslang_version', 'ssbu_hlsl_to_spirv', 'ssbu_spirv_free'])

    def test_made_again_only_when_something_changed(self):
        before = os.stat(self.so).st_mtime_ns
        self.assertTrue(bg.build(self.folder, log=self.fail))
        self.assertEqual(os.stat(self.so).st_mtime_ns, before)
        with mock.patch.object(bg, 'key', lambda: 'another'):
            self.assertTrue(bg.build(self.folder, log=lambda *_: None))
        self.assertNotEqual(os.stat(self.so).st_mtime_ns, before)
        self.assertTrue(bg.build(self.folder, log=lambda *_: None))   # (this source's again, for the other tests)

    def test_the_program_finds_it(self):
        """gpu_spirv.c in a small program: lib/ beside it, wherever it is started from; without it, why."""
        folder = Path(tempfile.mkdtemp(dir=self.folder))
        main = folder / 'main.c'
        main.write_text('#include <stdio.h>\n#include "gpu_spirv.h"\nint main(void) {\n    char why[300] = "";\n'
                        '    printf("%d %s\\n", spirv_have_glslang(why, sizeof why), why);\n    return 0;\n}\n')
        exe = folder / 'prog'
        # (tools/linux/glslang's windows.h has all but TRUE of what gpu_spirv.c takes from it; the runtime's own needs DXVK's headers)
        r = subprocess.run(['clang', '-w', '-D_GNU_SOURCE', '-DTRUE=1', '-I', bg.COMPAT, '-I', str(ROOT / 'runtime'), str(main),
                            str(ROOT / 'runtime' / 'gpu_spirv.c'), '-o', str(exe), '-ldl', '-lpthread'], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr[-3000:])
        said = subprocess.run([str(exe)], cwd='/', capture_output=True, text=True).stdout
        self.assertTrue(said.startswith('0 no libssbu_glslang.so in lib/ beside the program'), said)
        (folder / 'lib').mkdir()
        shutil.copy2(self.so, folder / 'lib')
        self.assertEqual(subprocess.run([str(exe)], cwd='/', capture_output=True, text=True).stdout.strip(), '1')


GUARD_MAIN = r'''
#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
#define __declspec(x) __attribute__((x))
__thread sigjmp_buf *rt_probe_env;
__thread u64 rt_probe_fault;
static u64 gpu_stat_batches = 1;
/* host.c's part (test_host_fault_handler checks that it is this there) */
static void on_fault(int sig, siginfo_t *si, void *uc) {
    (void)uc;
    if (rt_probe_env && (sig == SIGSEGV || sig == SIGBUS)) { rt_probe_fault = (u64)si->si_addr; siglongjmp(*rt_probe_env, 1); }
    _exit(3);
}
%s
int main(void) {
    struct sigaction sa = {0};
    sa.sa_sigaction = on_fault;
    sa.sa_flags = SA_SIGINFO | SA_NODEFER;
    sigaction(SIGSEGV, &sa, NULL);
    u8 *p = mmap(NULL, 3 * 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0), out[8192], same[64];
    memset(p, 7, 3 * 4096);
    memset(same, 7, sizeof same);
    printf("%%d %%d ", guest_read(out, p, sizeof out), out[8191]);
    printf("%%d ", guest_same(same, p, sizeof same));
    p[3] = 1;
    printf("%%d ", guest_same(same, p, sizeof same));
    munmap(p + 4096, 4096);
    for (int i = 0; i < 1000; i++) {   /* (again and again: the handler blocks no signal) */
        gpu_stat_batches++;
        if (guest_read(out, p, sizeof out) || guest_same(same, p + 4096, sizeof same)) return 1;
    }
    printf("%%d ", (int)((rt_probe_fault >> 12) - ((u64)p >> 12)));
    printf("%%d ", rt_probe_env == NULL);
    printf("%%d\n", guest_read(out, p + 8192, 4096));
    fflush(stdout);
    return *(volatile u8 *)(p + 4096);   /* (outside a guarded read a fault is still a crash) */
}
'''


@unittest.skipUnless(LINUX, 'Linux with clang only')
class GuardedReads(unittest.TestCase):
    def test_memory_that_is_gone(self):
        text = (ROOT / 'runtime' / 'gpu_vk.c').read_text()
        start, end = text.index('static __declspec(noinline) void guest_copy_raw'), text.index("/* Copy guest GPU memory [va, va + size) into dst")
        part = text[start:end]
        with tempfile.TemporaryDirectory() as tmp:
            Path(tmp, 'main.c').write_text(GUARD_MAIN % part.replace('%%', '%'))
            for level in ('-O0', '-O2'):
                exe = os.path.join(tmp, 'guard' + level)
                r = subprocess.run(['clang', '-w', '-D_GNU_SOURCE', level, os.path.join(tmp, 'main.c'), '-o', exe], capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, r.stderr[-3000:])
                r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
                self.assertEqual((r.stdout, r.returncode), ('1 7 1 0 1 1 1\n', 3), level)

    def test_host_fault_handler(self):
        """host.c: a read's fault only, after the write watch's turn, and the handler installed so that it may be left by a jump."""
        text = (ROOT / 'runtime' / 'host.c').read_text()
        body = text[text.index('static void on_fault('):]
        watch, probe = body.index('rt_ww_fault(si->si_addr)'), body.index('siglongjmp(*rt_probe_env, 1)')
        self.assertLess(watch, probe)
        self.assertRegex(body[:probe], r'if \(rt_probe_env && !writing && \(sig == SIGSEGV \|\| sig == SIGBUS\)\)')
        self.assertTrue(re.search(r'SA_NODEFER', text))


if __name__ == '__main__':
    unittest.main()
