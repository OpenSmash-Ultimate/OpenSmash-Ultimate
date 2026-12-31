"""The pipeline cache's save (runtime/gpu_vk.c pipeline_cache_save, pc_file_has), compiled out of the source against a driver of
the test's own: the same cache is not written again, a changed one always is - with the file gone, cut short, a save that failed
or a game killed in the middle of one."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc

HEAD = r'''
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#undef GetFileAttributesExA
#undef DeleteFileA
#undef MoveFileExA
#undef Sleep
#undef GetCurrentProcessId
static void nap(int ms) { SleepEx(ms, 0); }
#else
#include <unistd.h>
static void nap(int ms) { usleep(ms * 1000); }
typedef unsigned int DWORD;
typedef int LONG;
typedef struct { DWORD nFileSizeHigh, nFileSizeLow; } WIN32_FILE_ATTRIBUTE_DATA;
enum { GetFileExInfoStandard, MOVEFILE_REPLACE_EXISTING };
#define WINAPI
#define THREAD_PRIORITY_LOWEST 0
#define GetCurrentThread() 0
#define SetThreadPriority(t, p) ((void)0)
typedef void *HANDLE;   /* (leftovers_start's thread: its work done at once) */
#define CreateThread(a, b, f, p, c, d) (f(p), (HANDLE)0)
#define CloseHandle(h) ((void)0)
#endif
typedef unsigned int u32; typedef unsigned long long u64; typedef unsigned char u8;
#define VkPipelineCache int
#define VkResult int
#define VK_SUCCESS 0
#define GetFileAttributesExA(p, l, a) file_size(p, a)
#define DeleteFileA(p) remove(p)
#define MoveFileExA(a, b, f) put(a, b)
#define Sleep(ms) nap(ms)
#define GetCurrentProcessId() 7ul
#define InterlockedIncrement(p) (++*(p))
#define InterlockedExchange(p, v) swap((LONG *)(p), v)
static LONG swap(LONG *p, LONG v) { LONG o = *p; *p = v; return o; }
static int file_size(const char *p, WIN32_FILE_ATTRIBUTE_DATA *a) {
    FILE *f = fopen(p, "rb"); if (!f) return 0;
    fseek(f, 0, SEEK_END); a->nFileSizeHigh = 0; a->nFileSizeLow = (DWORD)ftell(f); fclose(f); return 1;
}
static int put_fails, puts_done;
static int put(const char *a, const char *b) { if (put_fails) return 0; remove(b); puts_done++; return !rename(a, b); }
static u8 cache[64]; static size_t cache_size; static int device, asked;   /* (the driver: it only grows) */
static int vkGetPipelineCacheData(int d, int c, size_t *n, void *p) { (void)d; (void)c; if (p) { memcpy(p, cache, cache_size); asked++; } *n = cache_size; return 0; }
static const char *pipeline_cache_path;
static volatile size_t pipeline_cache_kept, pc_covered;
static volatile LONG made_due, pc_saves, pc_state, pc_lost, pc_makes, pass_running;
static int pass_save_left;
static int match_no_save(void) { return 0; } static int fight_now(void) { return 0; }
static int pc_save_begin(u32 ms, int firm) { (void)ms; (void)firm; return 1; } static void pc_save_end(void) {}
static int pc_use(void) { return 1; } static void pc_done(void) {}
static int noted; static void warm_note_made(void) { noted++; } static int pass_apart(void) { return 0; } static int game_started(void) { return 0; }
static const char *cache_dir(void) { return "."; } static int leftovers_remove(const char *d, u64 *n) { (void)d; *n = 0; return 0; }
static u64 rt_clock_ns(void) { return 0; } static u64 rt_now_ns(void) { return 0; }
'''
JOB = r'''
typedef struct { int unused; } Job;
static volatile LONG saving, save_again;
#define SAVE_WAIT_MS 0
'''
MAIN = r'''
static void load(void) { FILE *f = fopen(pipeline_cache_path, "rb"); cache_size = 0; if (f) { cache_size = fread(cache, 1, sizeof cache, f); fclose(f); } pipeline_cache_kept = pc_covered = cache_size; }
static void make(int v) { cache[cache_size++] = (u8)v; }
static int same(void) { u8 b[64]; FILE *f = fopen(pipeline_cache_path, "rb"); if (!f) return 0; size_t n = fread(b, 1, 64, f); fclose(f); return n == cache_size && !memcmp(b, cache, n); }
static int save(void) { int was = puts_done; save_job(NULL); return puts_done - was; }   /* (after a match) */
static int quit(void) { int was = puts_done; pipeline_cache_save(0, 1, 1); return puts_done - was; }
#define WANT(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
int main(int argc, char **argv) {
    pipeline_cache_path = argv[1];
    if (argc > 2) {                                      /* (killed by the test in the middle of this one) */
        load(); make(9); puts("saving"); fflush(stdout); save(); return 0;
    }
    load();
    make(1); make(2);
    WANT(save() == 1 && same());                         /* no file yet: written */
    asked = 0; made_due = 1;
    WANT(save() == 0 && same() && !asked);               /* the same: neither written nor copied */
    WANT(noted == 1 && !made_due);                       /* (what was made is noted as kept all the same) */
    WANT(quit() == 0);
    make(3);
    WANT(save() == 1 && same());                         /* one more: written */
    put_fails = 1; make(4);
    WANT(save() == 0 && !same());
    put_fails = 0;
    WANT(save() == 1 && same());                         /* the save that failed is made up for, with nothing new since */
    remove(pipeline_cache_path);
    WANT(save() == 1 && same());                         /* the file gone */
    remove(pipeline_cache_path);
    WANT(quit() == 1 && same());
    { FILE *f = fopen(pipeline_cache_path, "wb"); fputc(1, f); fclose(f); }
    WANT(save() == 1 && same());                         /* the file cut short */
    load();
    WANT(save() == 0);                                   /* the next start: the same */
    make(5);
    WANT(save() == 1 && same());
    pc_covered = cache_size - 1;                         /* (the driver took less than the file has: what was made since fills it up to the file's size) */
    WANT(save() == 1 && same());
    pc_covered = cache_size - 1;
    WANT(quit() == 1 && same() && quit() == 0);
    pc_covered = pipeline_cache_kept + 1; make(6);       /* (a driver that says more than it took from the file, with nothing new: not written) */
    WANT(save() == 0);
    make(7);
    WANT(save() == 1 && same());
    pass_running = 1; make(8);                           /* (a preparation beside the game: the file is its own until it has ended) */
    WANT(save() == 0 && quit() == 0 && !same());
    pass_running = 0;
    WANT(save() == 1 && same());
#ifdef _WIN32
    _putenv("SSBU_VK_SAVE_SAME=1");
#else
    setenv("SSBU_VK_SAVE_SAME", "1", 1);
#endif
    WANT(save() == 1);
    puts("ok");
    return 0;
}
'''


class CacheSave(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('static u64 pc_file_size(void) {')
        end = source.index('static volatile LONG saving, save_again;', start)
        job = source.index('static void save_job(Job *j) {', end)
        job = source[job:source.index('\n}\n', job) + 3]
        cls.dir = tempfile.TemporaryDirectory()
        path = Path(cls.dir.name)
        src, cls.exe = path / 'save.c', path / 'save.exe'
        src.write_text(HEAD + source[start:end] + JOB + job + MAIN, encoding='utf-8')
        result = subprocess.run(
            [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + cls.dir.name + os.sep, '/Fe' + str(cls.exe), '/link', *cc.LINK_OPTIONS]
            if os.name == 'nt' else ['cc', '-std=gnu11', str(src), '-o', str(cls.exe)], capture_output=True, text=True)
        if result.returncode:
            raise AssertionError(result.stdout + result.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def test_written_when_changed_only(self):
        result = subprocess.run([str(self.exe), str(Path(self.dir.name) / 'a.pipelines')], capture_output=True, text=True)
        self.assertEqual((result.returncode, result.stdout), (0, 'ok\n'), result.stderr)

    def test_killed_in_a_save(self):
        file = Path(self.dir.name) / 'b.pipelines'
        file.write_bytes(b'\x01\x02')
        env = dict(os.environ, SSBU_VK_TEST_SLOW_SAVE='20000')
        game = subprocess.Popen([str(self.exe), str(file), 'slow'], env=env, stdout=subprocess.PIPE)
        try:
            game.stdout.readline()
            half, end = Path(str(file) + '.7.tmp'), time.time() + 10
            while not half.exists() and time.time() < end:
                time.sleep(0.02)
            self.assertTrue(half.exists())
        finally:
            game.kill()
            game.wait()
            game.stdout.close()
        self.assertEqual(file.read_bytes(), b'\x01\x02')   # the file as it was
        subprocess.run([str(self.exe), str(file), 'again'], check=True, stdout=subprocess.DEVNULL)
        self.assertEqual(file.read_bytes(), b'\x01\x02\x09')   # and the next start's save written


if __name__ == '__main__':
    unittest.main()
