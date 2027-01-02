"""Nothing is prepared again and again (runtime/gpu_vk.c ready_lost): the function itself, taken from the source, played through starts of the game on
PCs that lose what was prepared in different ways."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc

HAVE_CLANG = os.name == 'nt' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None)

PROGRAM = r'''
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stddef.h>
#include <time.h>
#include "gpu_vk_ready.h"
typedef struct MadeHead { char magic[8]; u32 spv, glslang, vendor, device, driver, path, n, nofile; } MadeHead;
typedef struct WarmRecord { u32 list; } WarmRecord;
typedef struct WarmHeader { char magic[8]; u32 a, b, c, d, e, f; } WarmHeader;
typedef struct PipeKey { u32 a; } PipeKey;
typedef struct VkComputed { void *records; u32 n; } VkComputed;
#define WARM_LIST_VERSION 1
static int driver_answers = 1, load_safe, passed_before, listed, computed, files, taken, days;
static u32 limits_vendor = 0x10de, limits_device = 1;
static WarmRecord warm_records[640]; static u32 warm_nrecords = 640;
static const char *cache_dir(void) { return "."; }
static int load_all(void) { return 1; }
static int vk_warm_only(void) { return 0; }
static int nv_cache_taken(void) { return taken; }
static u64 rt_clock_ns_(void) { return 0; }
#define rt_clock_ns rt_clock_ns_
static u32 spv_version(void) { return 1; }
static u32 spirv_glslang_version(void) { return 1; }
static time_t now_(time_t *t) { (void)t; return 1800000000 + days * 86400; }
#define time now_
static void ready_path(char *p, size_t n) { snprintf(p, n, "ready"); }
static void ready_head(MadeHead *h) { memset(h, 0, sizeof *h); memcpy(h->magic, "OSREADY", 8); h->driver = 7; }
static int there(const char *p) { return GetFileAttributesA(p) != INVALID_FILE_ATTRIBUTES; }
static int ready_read(u32 *made) { *made = 640; return there("ready"); }
static u8 *read_file(const char *path, size_t *size) {
    FILE *f = fopen(path, "rb"); if (!f) return NULL;
    u8 *b = malloc(4096); *size = fread(b, 1, 4096, f); fclose(f); return b;
}
static int computed_here(void) { return 1; }   /* (a card whose driver keeps them: gpu_vk.c) */
static void write_file(const char *path, const void *b, size_t n) { FILE *f = fopen(path, "wb"); fwrite(b, 1, n, f); fclose(f); }
static VkComputed vk_computed_open(const char *d, const WarmHeader *h, size_t n, size_t r) {
    VkComputed c = {calloc(640, sizeof(WarmRecord)), 640};
    for (u32 i = 0; i < 640; i++) ((WarmRecord *)c.records)[i].list = 1;
    return c;
}
static int ready_one(const void *r) { return !files ? VK_READY_NO_FILE : (((const WarmRecord *)r)->list ? computed : listed) ? VK_READY_THERE : VK_READY_GONE; }
%s
/* Each argument is a start: <listed><computed><files><passed_before><taken>[+days since the first]. Answers 1 where it prepares. */
int main(int argc, char **argv) {
    for (int i = 1; i < argc; i++) {
        const char *a = argv[i];
        listed = a[0] - '0'; computed = a[1] - '0'; files = a[2] - '0'; passed_before = a[3] - '0'; taken = a[4] - '0'; days = a[5] ? atoi(a + 6) : 0;
        write_file("ready", "x", 1); write_file("prepared.json", "x", 1);
        ready_lost();
        printf("%%d", !there("ready"));
    }
    return 0;
}
'''
THERE, GONE, NO_FILES = '111', '001', '110'
LISTED = '101'   # the listed ones alone
START, AGAIN = '00', '10'   # an ordinary start; the one the game makes itself after its own preparation


@unittest.skipUnless(HAVE_CLANG, 'Windows with clang-cl only (deps\\llvm, or Visual Studio\'s C++ Clang tools)')
class NotKept(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        begin = source.index('typedef struct NotKept {')
        body = source[begin:source.index('\n}\n', source.index('static int ready_lost(void) {', begin)) + 3]
        cls.folder = tempfile.TemporaryDirectory()
        c, cls.exe = Path(cls.folder.name, 't.c'), Path(cls.folder.name, 't.exe')
        c.write_text(PROGRAM % body, encoding='utf-8')
        made = subprocess.run([cc.CLANG, '/nologo', '/O1', '-w', '-I' + str(ROOT / 'runtime'), *cc.LINK_FLAGS, str(c), str(ROOT / 'runtime/gpu_vk_ready.c'),
                               '/Fo' + cls.folder.name + os.sep, '/Fe' + str(cls.exe), '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
        if made.returncode:
            raise AssertionError(made.stdout + made.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    def starts(self, *starts):
        with tempfile.TemporaryDirectory() as cwd:
            run = subprocess.run([str(self.exe), *starts], cwd=cwd, capture_output=True, text=True, timeout=30)
            self.assertEqual(run.returncode, 0, run.stderr)
            return run.stdout

    def test_nothing_is_missing(self):
        self.assertEqual(self.starts(*[THERE + START] * 4), '0000')

    def test_emptied_once(self):
        self.assertEqual(self.starts(GONE + START, THERE + AGAIN, THERE + START, THERE + START, GONE + START), '10001')   # (much later once more: again prepared)

    def test_a_driver_that_keeps_nothing(self):
        self.assertEqual(self.starts(GONE + START, *[GONE + AGAIN], *[GONE + START] * 5), '1000000')
        self.assertEqual(self.starts(GONE + AGAIN, *[GONE + START] * 5), '000000')   # (its very first preparation was the game's own)

    def test_a_cache_that_is_cleaned_after_every_play(self):
        self.assertEqual(self.starts(GONE + START, THERE + AGAIN, *[GONE + START] * 5), '1000000')

    def test_the_cause_is_mended(self):
        self.assertEqual(self.starts(GONE + START, GONE + AGAIN, GONE + START, LISTED + START, THERE + AGAIN, THERE + START), '100100')

    def test_a_cache_too_small_for_all(self):
        self.assertEqual(self.starts(GONE + START, GONE + AGAIN, *[LISTED + START] * 5), '1010000')

    def test_after_two_weeks_once_more(self):
        self.assertEqual(self.starts(LISTED + START, LISTED + START, LISTED + START + '+13', LISTED + START + '+15', LISTED + START + '+16'), '10010')

    def test_files_that_go_as_well(self):
        self.assertEqual(self.starts(GONE + START, GONE + START, *[NO_FILES + START] * 4), '101000')
        self.assertEqual(self.starts(*[NO_FILES + START, GONE + START] * 3), '100000')   # (in turns: no more than once for each)

    def test_another_game_has_the_cache(self):
        self.assertEqual(self.starts('00101', '00101', THERE + START), '000')


if __name__ == '__main__':
    unittest.main()
