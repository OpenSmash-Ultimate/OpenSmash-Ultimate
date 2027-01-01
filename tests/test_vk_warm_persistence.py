from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc


class WarmPersistenceTests(unittest.TestCase):
    def test_rewrite_flag_survives_valid_records(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text()
        start = source.index('    int rewrite = !data || joined')
        end = source.index('    if (rewrite) {', start)
        block = source[start:end]
        harness = r'''
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned int u32;
typedef struct { unsigned int value; } WarmRecord;
static WarmRecord *warm_records;
static u32 warm_nrecords;
static int warm_record_ok(WarmRecord *r) { return r->value != 0; }
static int warm_see(WarmRecord *r) { return 1; }
static int renamed;
static int check(int joined, int recovered_header, int present, int valid) {
    unsigned int head = 42;
    unsigned int bytes[] = {42, valid};
    unsigned char *data = present ? (unsigned char *)bytes : NULL;
    size_t size = present ? sizeof bytes : 0;
''' + block + r'''
    return rewrite;
}
int main(void) {
    if (!check(1, 0, 1, 1)) return 1;
    if (!check(0, 1, 1, 1)) return 2;
    if (!check(0, 0, 0, 1)) return 3;
    if (check(0, 0, 1, 1)) return 4;
    if (!check(0, 0, 1, 0)) return 5;
    renamed = 1;
    if (!check(0, 0, 1, 1)) return 6;
    puts("ok"); return 0;
}
'''
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            src, exe = path / 'warm.c', path / 'warm.exe'
            src.write_text(harness)
            result = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src),
                 '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            result = subprocess.run([str(exe)], capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_a_list_serves_every_translator_but_one_layout(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text()
        header = next(line for line in source.splitlines() if line.startswith('typedef struct WarmHeader'))
        start = source.index('static int warm_head_fits(')
        block = source[start:source.index('\n}\n', start) + 3]
        harness = r'''
#include <stdio.h>
#include <string.h>
typedef unsigned int u32;
''' + header + block + r'''
int main(void) {
    WarmHeader now = {"OSVKWRM", 440, 384, 1002, 11, 1, 0}, list = now;
    if (!warm_head_fits(&list, &now)) return 1;
    list.library = 12; list.spv_version = 1001;
    if (!warm_head_fits(&list, &now)) return 2;
    if (now.library != 11 || list.library != 12) return 3;
    list = now; list.list_version = 2; if (warm_head_fits(&list, &now)) return 4;
    list = now; list.record_size = 448; if (warm_head_fits(&list, &now)) return 5;
    list = now; list.key_size = 392; if (warm_head_fits(&list, &now)) return 6;
    list = now; list.magic[0] = 'X'; if (warm_head_fits(&list, &now)) return 7;
    return 0;
}
'''
        with tempfile.TemporaryDirectory() as directory:
            src, exe = Path(directory) / 'head.c', Path(directory) / 'head.exe'
            src.write_text(harness)
            built = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            self.assertEqual(subprocess.run([str(exe)]).returncode, 0)

    def test_the_cache_is_let_go_by_default_on_every_system(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        pick = lambda name: source[source.index(name):source.index('\n}\n', source.index(name)) + 3]
        block = pick('static int driver_keeps(void) {') + pick('static void pc_mode_read(void) {')
        amd, nvidia = 0x1002, 0x10de
        # (all: every listed pipeline is loaded and kept, so nothing is made again from the cache after a match: 2 everywhere. On Windows AMD's and NVIDIA's drivers keep them all themselves: 2 as well)
        for windows, vendor, switch, want, all_ in ((1, amd, None, 2, 0), (1, nvidia, None, 2, 0), (1, 0x8086, None, 1, 0), (0, amd, None, 1, 0), (0, nvidia, None, 1, 0),
                                                    (1, amd, '', 2, 0), (1, amd, '0', 0, 0), (0, nvidia, '0', 0, 0), (1, amd, '1', 1, 0), (1, nvidia, '2', 2, 0),
                                                    (1, nvidia, None, 2, 1), (0, amd, None, 2, 1), (0, nvidia, '1', 1, 1)):
            harness = ('#include <stdlib.h>\n#undef _WIN32\n' + ('#define _WIN32 1\n' if windows else '') +
                       'static int pc_drop_mode, limits_vendor = %d;\nstatic int load_all(void) { return %d; }\n' % (vendor, all_) +
                       'static char *test_env(const char *n) { (void)n; return %s; }\n#define getenv test_env\n' %
                       ('NULL' if switch is None else '"%s"' % switch) + block +
                       'int main(void) { pc_mode_read(); pc_mode_read(); return 40 + pc_drop_mode; }\n')
            with self.subTest(windows=windows, vendor=vendor, switch=switch, all=all_), tempfile.TemporaryDirectory() as directory:
                src, exe = Path(directory) / 'drop.c', Path(directory) / 'drop.exe'
                src.write_text(harness)
                built = subprocess.run(
                    [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                     '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['cc', '-std=c11', str(src), '-o', str(exe)],
                    capture_output=True, text=True)
                self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
                self.assertEqual(subprocess.run([str(exe)]).returncode, 40 + want)

    def test_the_close_waits_for_a_way_back_whenever_it_begins(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('static int pipeline_cache_back(void) {')
        block = source[start:source.index('\n}\n', start) + 3]
        harness = r'''
#include <stdio.h>
typedef long LONG;
typedef unsigned long long u64;
#define PC_TRIES 12
static LONG pc_state, pc_tries, made_due;
static u64 made, pc_made_drop;
static int restores, fails, slept, steal, busy_until;
static u64 pc_made_now(void) { return made; }
static void warm_note_made(void) {}
static LONG InterlockedExchange(LONG *p, LONG v) { LONG o = *p; *p = v; return o; }
static LONG InterlockedCompareExchange(LONG *p, LONG v, LONG c) {
    if (steal) { steal = 0; *p = 3; busy_until = slept + 200; }   /* (the drawing thread's tick was quicker) */
    LONG o = *p; if (o == c) *p = v; return o;
}
static void Sleep(int ms) { slept += ms; if (pc_state == 3 && busy_until && slept >= busy_until) { pc_state = 0; busy_until = 0; } }
static void pc_restore(int closing) { (void)closing; restores++; pc_state = fails-- > 0 ? 2 : 0; }
''' + block + r'''
static int run(LONG state, u64 n, int f, int s, int until) {
    pc_state = state; made = n; pc_made_drop = 0; restores = slept = 0; fails = f; steal = s; busy_until = until; return pipeline_cache_back();
}
int main(void) {
    if (run(0, 5, 0, 0, 0) || restores || slept) return 1;                       /* in use: nothing to do */
    if (run(2, 0, 0, 0, 0) != 1 || restores) return 2;                           /* nothing made since the drop */
    if (run(2, 5, 0, 0, 0) || restores != 1 || pc_state) return 3;               /* read back once */
    if (run(3, 5, 0, 0, 20000) || restores || pc_state || slept < 20000) return 4;   /* one under way: waited for */
    if (run(2, 5, 0, 1, 0) || restores || pc_state) return 5;                    /* the tick took it first: waited for */
    if (run(2, 5, 3, 0, 0) || restores != 4 || pc_state) return 6;               /* three failures, then back */
    if (run(2, 5, 99, 0, 0) || restores != 12) return 7;                         /* never: it ends */
    if (run(3, 5, 0, 0, 1 << 30) || slept != 60000) return 8;                    /* a minute at most */
    return 0;
}
'''
        with tempfile.TemporaryDirectory() as directory:
            src, exe = Path(directory) / 'back.c', Path(directory) / 'back.exe'
            src.write_text(harness)
            built = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            self.assertEqual(subprocess.run([str(exe)]).returncode, 0)

    def test_headerless_recovery_keeps_backup(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text()
        start = source.index('    int recovered_header = 0;')
        end = source.index('    /* The shipped list', start)
        block = source[start:end]
        harness = r'''
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8;
typedef struct { unsigned int value, checksum; } WarmRecord;
static int warm_record_ok(WarmRecord *r) { return r->checksum == (r->value ^ 123); }
static int result;
static void recover(void) {
    const char *path = "list.warm";
    struct { char magic[8]; unsigned int version; } head = {"OSVKWRM", 1};
    size_t size = 2 * sizeof(WarmRecord);
    u8 *data = malloc(size);
    WarmRecord records[] = {{1, 1 ^ 123}, {2, 2 ^ 123}};
    memcpy(data, records, size);
    FILE *original = fopen(path, "wb");
    fwrite(data, 1, size, original); fclose(original);
''' + block + r'''
    if (!recovered_header || size != sizeof head + sizeof records ||
        memcmp(data, &head, sizeof head) || memcmp(data + sizeof head, records, sizeof records)) return;
    FILE *backup = fopen("list.warm.headerless.bak", "rb");
    WarmRecord saved[2];
    if (!backup) return;
    size_t got = fread(saved, 1, sizeof saved, backup); fclose(backup);
    if (got != sizeof saved || memcmp(saved, records, sizeof records)) return;
    free(data); result = 1;
}
int main(void) { recover(); return result ? 0 : 1; }
'''
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            src, exe = path / 'recover.c', path / 'recover.exe'
            src.write_text(harness)
            run = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src),
                 '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            run = subprocess.run([str(exe)], cwd=directory, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertEqual((path / 'list.warm').read_bytes(),
                             (path / 'list.warm.headerless.bak').read_bytes())

    def test_room_for_the_shipped_list_and_a_name_for_what_has_none(self):
        """The renderer's limits belong together, the shipped list keeps a tenth free, and a record without room is said, not dropped in silence."""
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        number = lambda name: int(source.split('#define %s ' % name)[1].split()[0])
        records = number('WARM_RECORDS')
        self.assertEqual(records & (records - 1), 0)
        self.assertGreaterEqual(number('PIPE_SLOTS'), 2 * records)
        self.assertGreaterEqual(number('DONE_WORDS') * 32, records)
        sweep = (ROOT / 'tools/dev/pipeline_sweep.py').read_text(encoding='utf-8')
        self.assertIn('WARM_MAX = %d * 9 // 10 ' % records, sweep)
        shipped = ((ROOT / 'media/vulkan_pipelines.warm').stat().st_size - 32) // 440
        self.assertLessEqual(shipped, records * 9 // 10)
        start = source.index('static int warm_see(')
        block = source[start:source.index('\n}\n', start) + 3]
        out = self.run_c(r"""
#include <stdio.h>
#include <stddef.h>
typedef unsigned char u8; typedef unsigned int u32; typedef unsigned long long u64;
#define WARM_RECORDS 4
typedef struct { u64 hash; u32 stage; } K;
typedef struct { u32 kind, sum; K vs, ps; } WarmRecord;
static u64 warm_seen[WARM_RECORDS * 4];
static u32 warm_nseen, warm_dropped;
""" + block + r"""
int main(void) {
    for (u32 i = 1; i <= 7; i++) {
        WarmRecord r = {1, i, {i, 0}, {i, 1}};
        if (warm_see(&r) != (i <= 4)) return 1;
        if (i <= 4 && warm_see(&r)) return 2;   /* known: neither new nor dropped */
    }
    return warm_dropped == 3 && warm_nseen == 4 ? 0 : 3;
}
""")
        self.assertEqual(out.returncode, 0, out.stderr)
        self.assertEqual(out.stderr.count('THE LIST IS FULL'), 3)
        self.assertIn('(sum 00000007)', out.stderr)

    def test_a_start_after_a_failure_loads_the_menus_alone(self):
        """load_all puts every record into the group the first frame waits for; a start with .load-safe takes the menus' only, and without the
        groups file none."""
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        pick = lambda a, b: source[source.index(a):source.index(b, source.index(a)) + len(b)]
        block = (pick('enum { WG_BOOT,', '};\n') + pick('typedef struct WarmGroup {', '} WarmGroup;\n') +
                 'static WarmGroup *warm_groups;\nstatic u32 warm_ngroups, warm_grouped;\n' +
                 pick('static u32 warm_group_add(', '\n}\n') + pick('typedef struct SumGroup {', 'SumGroup;\n') +
                 pick('static int sum_group_order(', '\n}\n') + pick('static void warm_groups_open(void) {', '\n}\n'))
        head = r"""
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned int u32; typedef unsigned long long u64; typedef unsigned long DWORD;
#define LONG long
#define MAX_PATH 260
#define DIR_SEP '/'
typedef struct { u32 kind, sum; } WarmRecord;
typedef struct Pipe Pipe;
static WarmRecord warm_records[] = {{1, 0xa1}, {1, 0xa2}, {1, 0xb1}, {1, 0xc1}, {2, 0xd1}, {1, 0xe1}};
static u32 warm_nrecords = 6, *again_buf;
static LONG *warm_taken;
static Pipe **warm_pipe;
static int warm_first_only, all, load_safe, file;
static int load_all(void) { return all; }
static void warm_picks_read(void) {}
static DWORD GetModuleFileNameA(void *m, char *p, DWORD n) { (void)m; (void)p; (void)n; return 0; }
static char *test_env(const char *n) { (void)n; return NULL; }
#define getenv test_env
static u8 *read_file(const char *path, size_t *size) {
    static const char text[] = "boot a1 a2\ncommon b1\nfighter 5 c1\n";
    (void)path;
    if (!file) return NULL;
    u8 *p = malloc(*size = sizeof text - 1);
    memcpy(p, text, *size);
    return p;
}
"""
        main = r"""
static u32 first(int a, int safe, int f) {
    all = a; load_safe = safe; file = f; warm_ngroups = warm_grouped = 0;
    warm_groups_open();
    return warm_groups[WG_BOOT].n;
}
int main(void) {
    if (first(1, 0, 1) != 6) return 1;   /* all of them before the first frame */
    if (first(1, 0, 0) != 6) return 2;
    if (first(1, 1, 1) != 2) return 3;   /* the menus' alone */
    if (first(1, 1, 0) != 0) return 4;   /* nothing says which: none */
    if (first(0, 0, 1) != 2) return 5;
    return 0;
}
"""
        out = self.run_c(head + block + main)
        self.assertEqual(out.returncode, 0, out.stderr)

    def test_the_rounds_of_a_driver_that_stops_at_everything_end(self):
        """A round that only finds one more to leave out is no progress for long, and never more than GIVE_UP_MAX are left out; a driver with a
        few it stops at is prepared to the end."""
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        pick = lambda a, b: source[source.index(a):source.index(b, source.index(a)) + len(b)]
        block = (''.join(pick('#define %s ' % n, '\n') for n in ('PASS_ROUNDS_IDLE', 'PASS_ROUNDS_NAMED', 'GIVE_UP_MAX')) +
                 pick('static int rounds_stuck(', '\n}\n'))
        out = self.run_c(r"""
typedef unsigned int u32;
typedef struct { u32 idle, before, named, most; } AtDriver;
static AtDriver at_driver_was, now, *at_driver = &now;
static u32 nguilty;
""" + block + r"""
/* rounds until it gives up (0: not within n): each makes `gain` records and dies, and names one if `names` */
static int kept = 1;   /* 0: no file holds what a round made, so none counts as done before the next */
static u32 rounds(u32 n, u32 gain, int names, int every) {
    at_driver_was = now = (AtDriver){0};
    nguilty = 0;
    u32 made = 0;
    if (rounds_stuck(0, 0, 0)) return 1;
    for (u32 k = 1; k <= n; k++) {
        at_driver_was = now;
        if (!every || k % every == 0) made += gain;
        nguilty += names;
        if (rounds_stuck(1, (kept ? made : 0) + nguilty, made)) return k;
    }
    return 0;
}
int main(void) {
    if (rounds(1000, 0, 0, 0) != PASS_ROUNDS_IDLE) return 1;       /* nothing at all */
    if (rounds(1000, 0, 1, 0) != PASS_ROUNDS_NAMED) return 2;      /* one thread: each round names one */
    if (rounds(1000, 1, 1, 0) != GIVE_UP_MAX + 1) return 3;        /* each makes some too: until too many are left out */
    if (rounds(100, 1, 1, PASS_ROUNDS_NAMED - 1)) return 4;        /* some neighbours in the list, then further */
    if (rounds(1000, 50, 0, 0)) return 5;
    kept = 0;
    if (rounds(1000, 50, 0, 0)) return 6;                          /* further each time, but no cache file yet */
    if (rounds(1000, 0, 0, 0) != PASS_ROUNDS_IDLE) return 7;
    return 0;
}
""")
        self.assertEqual(out.returncode, 0, out.stderr)

    def run_c(self, text):
        with tempfile.TemporaryDirectory() as directory:
            src, exe = Path(directory) / 'piece.c', Path(directory) / 'piece.exe'
            src.write_text(text, encoding='utf-8')
            built = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            return subprocess.run([str(exe)], capture_output=True, text=True)
