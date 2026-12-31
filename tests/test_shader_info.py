"""The stored descriptions of the shader programs (runtime/gpu_shader_info.h): what is read back is what was written, and a record
that is cut, changed, or of another translator is not taken - its program is then translated as before."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

CLANG = shutil.which('clang')
HAVE = (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None) if os.name == 'nt' else CLANG is not None

SOURCE = r'''
#include "host.h"
#include "gpu_shader_info.h"
#define N 300
static ShaderInfo made[N], got;
static u32 seen, bad;
static unsigned long long s = 88172645463325252ull;
static u32 rnd(void) { s ^= s << 13; s ^= s >> 7; s ^= s << 17; return (u32)(s >> 20); }
static void one(const InfoRecord *r, const u8 *data, void *user) {
    (void)user;
    seen++;
    if (r->hash >= N || r->vs_outputs != r->hash * 3 || !info_unpack(data, r->bytes, &got) || memcmp(&got, &made[r->hash], sizeof got) || !info_fits(&got, r->stage)) bad++;
}
static u32 count(const u8 *p, size_t n, unsigned v, unsigned g) { seen = bad = 0; info_each(p, n, v, g, one, NULL); return seen; }
#define CHECK(x) do { if (!(x)) { printf("line %d: %s (seen %u, bad %u)\n", __LINE__, #x, seen, bad); return 1; } } while (0)
int main(int argc, char **argv) {
    (void)argc;
    char path[1200];
    info_path(path, sizeof path, argv[1], 1053, 0x1100600);
    for (u32 i = 0; i < N; i++) {
        u8 *b = (u8 *)&made[i];
        u32 fill = i % 5 == 4 ? sizeof made[i] * 2 : rnd() % 400;   /* (few bytes set, or nearly all) */
        for (u32 k = 0; k < fill; k++) b[rnd() % sizeof made[i]] = (u8)rnd();
        made[i].stage = i % 2 ? SHADER_PIXEL : SHADER_VERTEX;
        made[i].ntables = 0;
        made[i].ntex = i % 33;
        made[i].sb_count = i % 17;
        made[i].cbuf_mask &= 0x3FFFF;
        made[i].unsupported[sizeof made[i].unsupported - 1] = 0;
        for (u32 t = 0; t < made[i].ntex; t++) { made[i].tex[t].type = 0; made[i].tex[t].shadow = t & 1; }
        CHECK(info_add(path, 1053, 0x1100600, i, i * 3, &made[i]));
    }
    ShaderInfo tables = made[1];
    tables.ntables = 1;
    CHECK(!info_add(path, 1053, 0x1100600, 1, 3, &tables));   /* (depends on a draw's constant buffers: no record) */
    FILE *f = fopen(path, "rb");
    CHECK(f);
    fseek(f, 0, SEEK_END);
    size_t n = (size_t)ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *p = malloc(n);
    CHECK(p && fread(p, 1, n, f) == n);
    fclose(f);
    CHECK(count(p, n, 1053, 0x1100600) == N && !bad);
    CHECK(count(p, n, 1003, 0x1100600) == 0);                 /* (another translator's) */
    CHECK(count(p, n, 1053, 0x1100601) == 0);                 /* (another glslang's) */
    CHECK(count(p, n - 9, 1053, 0x1100600) == N - 1 && !bad); /* (cut) */
    CHECK(count(p + 5, n - 5, 1053, 0x1100600) == N - 1 && !bad);
    for (u32 i = 0; i < 2000; i++) {                          /* (one bit changed: that record alone is gone; the fill after its bytes says nothing) */
        size_t at = rnd() % n;
        u8 bit = (u8)(1 << rnd() % 8);
        p[at] ^= bit;
        u32 c = count(p, n, 1053, 0x1100600);
        CHECK((c == N || c == N - 1) && !bad);
        p[at] ^= bit;
    }
    printf("ok\n");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'needs clang')
class ShaderInfoTests(unittest.TestCase):
    def test_records(self):
        with tempfile.TemporaryDirectory() as d:
            src, exe = os.path.join(d, 't.c'), os.path.join(d, 't.exe')
            Path(src).write_text(SOURCE, encoding='utf-8')
            inc = str(ROOT / 'runtime')
            if os.name == 'nt':
                cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, '/I' + inc, src, '/Fe' + exe, '/Fo' + d + os.sep, '/link', *cc.LINK_OPTIONS]
            else:
                # (the Windows types host.h names: the platform layer's own headers, as tests/test_fs_journal.py takes them)
                cmd = [CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I' + os.path.join(inc, 'macos', 'include'), '-I' + os.path.join(inc, 'linux', 'include'), '-I' + inc, src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe, d], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout), (0, 'ok\n'), r.stdout + r.stderr)


if __name__ == '__main__':
    unittest.main()
