"""runtime/plugin_version.h (hle_skyline.c, host.c crash_blame; SSBU_PLUGIN_VERSION_WARN): a plugin one of whose
function hooks was at a 13.0.4 address is known as built for 13.0.4, said once, and named so in crash reports.
Made-up plugin names, no game files."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))

if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False

SOURCE = r'''#include <stdio.h>
#include "plugin_version.h"
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
static PluginVersions t;
int main(void) {
    CHECK(!pv_old(&t, "cupheadplugin", 13) && t.n == 0);                  /* (asking makes no entry) */
    CHECK(pv_moved(&t, "cupheadplugin+0x15a48", 13));                       /* (a part of rt_describe's text) */
    CHECK(!pv_moved(&t, "cupheadplugin", 13) && t.n == 1);                  /* (said once) */
    CHECK(pv_old(&t, "cupheadplugin", 13) && !pv_old(&t, "cupheadplugin_", 14) && !pv_old(&t, "cuphead", 7));
    CHECK(pv_moved(&t, "cupheadplugin_", 14) && pv_old(&t, "cupheadplugin_", 14) && t.n == 2);
    CHECK(!pv_old(&t, "smashline", 9));
    char longname[64]; memset(longname, 'a', sizeof longname);
    CHECK(!pv_moved(&t, longname, sizeof longname) && !pv_old(&t, longname, sizeof longname) && t.n == 2);
    for (int i = 0; i < 70; i++) { char n[16]; int k = snprintf(n, sizeof n, "p%d", i); pv_moved(&t, n, (size_t)k); }
    CHECK(t.n == PV_MAX && pv_old(&t, "p0", 2) && !pv_old(&t, "p69", 3));  /* (a full table: no more, no harm) */
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class PluginVersion(unittest.TestCase):
    def test_table(self):
        with tempfile.TemporaryDirectory(prefix='plugver ') as tmp:
            src, exe = os.path.join(tmp, 'plugver.c'), os.path.join(tmp, 'plugver.exe')
            Path(src).write_text(SOURCE)
            r = subprocess.run([cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe,
                                '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout)

    def test_wiring(self):
        sky = (ROOT / 'runtime' / 'hle_skyline.c').read_text(encoding='utf-8')
        host = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        self.assertIn('getenv("SSBU_PLUGIN_VERSION_WARN")', sky)
        self.assertIn("on = !(e && *e == '0')", sky)
        hook = sky[sky.index('HLE(A64HookFunction) {'):]
        self.assertLess(hook.index('if (target != asked && plugin_version_warn())'), hook.index('\n}\n'))
        self.assertIn('if (skyline_plugin_built_for_1304(d, (size_t)(plus - d))) out(", built for game 13.0.4");', host)


if __name__ == '__main__':
    unittest.main()
