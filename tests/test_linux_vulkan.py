"""Linux draws with the Vulkan back end, as Windows does: which shaders Prepare Shaders makes there (tools/shader_aot.py
dxvk_draws), the locks it shares with a game (runtime/gpu_vk.c), how the driver's pipelines stand (warm.state), the guarded
read of guest memory (runtime/linux/include/read_guard.h), and the names of display.ini's renderer (runtime/renderer.h)."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402

LINUX = sys.platform.startswith("linux")
CC = shutil.which("clang") or shutil.which("cc") or shutil.which("gcc")


class WhichShaders(unittest.TestCase):
    def draws(self, ini="", env=None, host=True, **files):
        with tempfile.TemporaryDirectory() as d:
            cache = Path(d, "dump", "shadercache")
            cache.mkdir(parents=True)
            Path(d, "config").mkdir()
            Path(d, "config", "display.ini").write_text(ini)
            for name, text in files.items():
                (cache / (name + ".txt")).write_text(text)
            clean = {"SSBU_RENDERER": "", "SSBU_DISPLAY": "", "SSBU_LINUX_DXVK": ""}
            with mock.patch.dict(os.environ, dict(clean, **(env or {}))), mock.patch.object(S, "HOST_LINUX", host):
                return S.dxvk_draws(str(cache), d)

    def test_vulkan_unless_it_cannot(self):
        self.assertFalse(self.draws())
        self.assertFalse(self.draws("renderer = auto\n"))
        self.assertFalse(self.draws("renderer = dxvk\n"))   # (what 0.6.3 wrote by itself)
        self.assertFalse(self.draws("renderer = vulkan\n"))
        self.assertFalse(self.draws(vulkan_auto_trial2="strikes 1\n"))

    def test_dxvk_when_asked_or_fallen_back(self):
        self.assertTrue(self.draws("renderer = direct3d11\n"))
        self.assertTrue(self.draws(vulkan_failed="no Vulkan surface\n"))
        self.assertTrue(self.draws(vulkan_auto_trial2="strikes 2\n"))
        self.assertTrue(self.draws(env={"SSBU_LINUX_DXVK": "1"}))
        self.assertFalse(self.draws("renderer = direct3d11\n", env={"SSBU_LINUX_DXVK": "0"}))

    def test_never_on_windows(self):
        self.assertFalse(self.draws("renderer = direct3d11\n", host=False))


class DriverPipelines(unittest.TestCase):
    def test_the_state_the_launcher_reads(self):
        with tempfile.TemporaryDirectory() as d, mock.patch("builtins.print"):
            def run(result):
                with mock.patch.object(S, "pipeline_warm", side_effect=result):
                    try:
                        S.pipelines_linux(d)
                    except KeyboardInterrupt:
                        pass
                return S.warm_state(d)
            self.assertEqual(run([False]), ("pending", 1))
            self.assertEqual(run(KeyboardInterrupt()), ("pending", 1))   # (cut short is no failure)
            self.assertEqual(run([False]), ("pending", 2))
            self.assertEqual(run([False])[0], "failed")
            self.assertEqual(run([True])[0], "done")


@unittest.skipUnless(LINUX, "Linux's flock")
class Locks(unittest.TestCase):
    def test_a_game_that_plays_and_one_that_waits(self):
        import fcntl
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, {"SSBU_AOT_BY_GAME": "", "SSBU_AOT_EARLY": "", "SSBU_SHADER_SHARE": ""}):
            self.assertFalse(S.game_running(d))
            with open(os.path.join(d, S.GAME_LOCK), "w") as game, open(os.path.join(d, S.GAME_WAITS), "w") as waits:
                self.assertFalse(S.game_running(d))   # (the files alone say nothing)
                fcntl.flock(game, fcntl.LOCK_SH)
                self.assertTrue(S.game_running(d))
                with mock.patch.object(S, "PREP", mock.Mock(cache=d)):
                    self.assertTrue(S.game_running(d))
                    fcntl.flock(waits, fcntl.LOCK_EX)
                    self.assertFalse(S.game_running(d))   # (it waits for this very run)


@unittest.skipUnless(LINUX and CC, "Linux with a C compiler")
class GuardedRead(unittest.TestCase):
    def build(self, folder, name, text):
        src, exe = Path(folder, name + ".c"), Path(folder, name)
        src.write_text(text)
        r = subprocess.run([CC, "-O2", "-D_GNU_SOURCE", "-I", str(ROOT / "runtime"), str(src), "-lpthread", "-o", str(exe)], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        return str(exe)

    def test_a_page_that_is_gone(self):
        with tempfile.TemporaryDirectory() as d:
            exe = self.build(d, "guard", GUARD_C)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, "0 wrong"), r.stderr)

    def test_renderer_names(self):
        with tempfile.TemporaryDirectory() as d:
            exe = self.build(d, "names", NAMES_C)
            self.assertEqual(subprocess.run([exe], capture_output=True, text=True).stdout, "auto 0 0 0 0 1 2 2 2 -1 direct3d11\n")


NAMES_C = """#include <stdio.h>
#include "renderer.h"
int main(void) {
    const char *names[] = {"auto", "dxvk", "d3d11", "metal", "vulkan", "direct3d11", "DX11", "direct3d", "opengl"};
    printf("%s", RENDERER_DEFAULT_NAME);
    for (int i = 0; i < 9; i++) printf(" %d", renderer_parse(names[i]));
    printf(" %s\\n", renderer_name(RENDERER_D3D11));
}
"""

GUARD_C = """#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <unistd.h>
#include "linux/include/read_guard.h"
_Thread_local RtReadGuard rt_read_guard;
static void fault(int sig, siginfo_t *si, void *u) { (void)sig; (void)u; rt_read_guard_fault((uintptr_t)si->si_addr); _exit(9); }
static void *run(void *seed_) {
    unsigned seed = (unsigned)(uintptr_t)seed_;
    static _Thread_local char stack[65536];
    stack_t ss = {.ss_sp = stack, .ss_size = sizeof stack};
    sigaltstack(&ss, NULL);
    long page = sysconf(_SC_PAGESIZE), size = page * 16, wrong = 0;
    char *m = mmap(0, size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0), *b = malloc(size);
    memset(m, 7, size);
    munmap(m + page * 3, page);
    for (int i = 0; i < 20000; i++) {
        size_t n = 1 + rand_r(&seed) % (page * 2), at = rand_r(&seed) % (size - page * 2);
        int gone = at < (size_t)page * 4 && at + n > (size_t)page * 3, same = 0;
        memset(b, 7, n);
        int ok = rt_guarded(b, m + at, n, i & 1, &same);
        uintptr_t where = rt_read_guard.fault - (uintptr_t)m;
        wrong += ok == gone || (gone && (where < (uintptr_t)page * 3 || where >= (uintptr_t)page * 4)) || (ok && (i & 1) && !same);
    }
    return (void *)wrong;
}
int main(void) {
    struct sigaction sa = {0};
    sa.sa_sigaction = fault;
    sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigaction(SIGSEGV, &sa, NULL);
    pthread_t t[4];
    long wrong = 0;
    for (long i = 0; i < 4; i++) pthread_create(&t[i], NULL, run, (void *)(i + 1));
    for (int i = 0; i < 4; i++) { void *r; pthread_join(t[i], &r); wrong += (long)r; }
    printf("%ld wrong\\n", wrong);
    return wrong != 0;
}
"""


if __name__ == "__main__":
    unittest.main()
