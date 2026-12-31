"""renderer = auto's trial (runtime/gpu_vk.c vk_backend_start, vulkan_auto_trial.txt): a start that shows no 600 frames is a
strike, two give Direct3D 11; a game its player closes while it loads or draws, Prepare Shaders' windowless passes and the
plugins' test start are none. A PC that a
version up to 0.6.4-rc.4 gave Direct3D 11 to by its count starts again from none, once; one whose player chose it does not."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc  # noqa: E402


@unittest.skipUnless(os.name == "nt", "the renderer's own code, built for Windows")
class AutoTrialTests(unittest.TestCase):
    def test_strikes(self):
        source = (ROOT / "runtime" / "gpu_vk.c").read_text(encoding="utf-8")
        start = source.index("#define TRIAL_STRIKES")
        block = source[start:source.index("\nstatic const GfxBackend *start_backend(char *why, size_t size, int automatic) {", start)]
        backend = (ROOT / "runtime" / "gpu_backend.c").read_text(encoding="utf-8")   # (the choice itself: which renderer is started at all)
        choice = backend[backend.index("static BOOL CALLBACK choose("):backend.index("static void start(void)")]
        harness = r"""
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
typedef struct GfxBackend { void *x; } GfxBackend;
static int warm_only, fails, vk_gated;
static int vk_warm_only(void) { return warm_only; }
static void vk_warm_only_go(void) {}
static const char *cache_dir(void) { return "."; }
static void start_undo(void) {}
typedef unsigned long long u64;
static volatile u64 gfx_stat_presented, shown_last;
static u64 now;
static u64 rt_clock_ns(void) { return now; }
""" + block + r"""
static const GfxBackend *start_backend(char *why, size_t size, int automatic) { static GfxBackend b; return fails ? NULL : &b; }
enum { RENDERER_DEFAULT, RENDERER_VULKAN, RENDERER_D3D11 };
static int asked, drew;
static GfxBackend D3D11, gfx_backend;
static int display_renderer(void) { return asked; }
static unsigned d3d11_card_vendor(char *name, size_t n) { snprintf(name, n, "a card"); return 0x1002; }
static void gfx_renderer_chosen(int renderer, const char *why) { drew = renderer; }
""" + choice + r"""
static int there(const char *name) { FILE *f = fopen(name, "r"); if (f) fclose(f); return f != NULL; }
static void old_count(int n) {   /* (as a version up to 0.6.4-rc.4 left it) */
    FILE *f = fopen("vulkan_auto_trial.txt", "w"); fprintf(f, "strikes %d\nrenderer = auto ...\n", n); fclose(f);
    DeleteFileA("vulkan_auto_trial2.txt");
}
static int game(int renderer) { asked = renderer; drew = RENDERER_DEFAULT; warm_only = trial_open = 0; choose(NULL, NULL, NULL); return drew == RENDERER_VULKAN; }
static int start(int warm, int automatic) { char why[600]; warm_only = warm; trial_open = 0; return vk_backend_start(why, sizeof why, automatic) != NULL; }
int main(void) {
    for (int i = 0; i < 3; i++) if (!start(1, 1) || trial_read()) return 1;   /* (passes: never a strike) */
    _putenv("SSBU_SKYLINE_PROBE=1");
    for (int i = 0; i < 3; i++) if (!start(0, 1) || trial_read()) return 10;  /* (the plugins' test start: neither) */
    _putenv("SSBU_SKYLINE_PROBE=");
    if (!start(0, 1) || trial_read() != 1) return 2;                          /* (a game closed early) */
    if (!start(1, 1) || trial_read() != 1) return 3;
    if (!start(0, 1) || trial_read() != 2) return 4;
    if (start(0, 1) || start(1, 1) || trial_read() != 2) return 5;            /* (given up: Direct3D 11) */
    if (!start(0, 0) || trial_read()) return 6;                               /* (asked for by name) */
    if (!start(0, 1)) return 7;
    trial_passed();
    if (trial_read()) return 8;
    fails = 1;
    if (start(0, 1) || trial_read()) return 9;                                /* (declined: no strike) */
    fails = 0;
    old_count(2);                                                             /* (the switch made by the count) */
    if (!start(1, 1) || !there("vulkan_auto_trial.txt")) return 20;           /* (a pass does not use the try up) */
    if (!game(RENDERER_DEFAULT)) return 21;                                   /* (from none again ...) */
    if (there("vulkan_auto_trial.txt") || trial_read() != 1) return 22;
    if (!game(RENDERER_DEFAULT) || trial_read() != 2) return 28;              /* (... once only: two that stop early ...) */
    if (game(RENDERER_DEFAULT) || game(RENDERER_DEFAULT)) return 23;          /* (... give Direct3D 11 as ever) */
    old_count(7);
    if (!game(RENDERER_DEFAULT)) return 24;
    trial_passed();                                                           /* (600 frames: Vulkan from now on) */
    if (there("vulkan_auto_trial.txt") || there("vulkan_auto_trial2.txt") || trial_read()) return 25;
    for (int i = 0; i < 3; i++) { if (!game(RENDERER_DEFAULT)) return 26; trial_passed(); }
    old_count(1);                                                             /* (one: it had not been switched) */
    if (trial_read() || !game(RENDERER_DEFAULT) || trial_read() != 1) return 27;
    old_count(2);                                                             /* (the player's own choice: stays, and nothing is counted) */
    for (int i = 0; i < 3; i++) if (game(RENDERER_D3D11)) return 30;
    if (!there("vulkan_auto_trial.txt") || there("vulkan_auto_trial2.txt")) return 31;
    if (!game(RENDERER_VULKAN) || there("vulkan_auto_trial.txt")) return 32;  /* (Vulkan by name: every count goes) */
    fails = 1; old_count(2);
    if (game(RENDERER_DEFAULT) || trial_read()) return 33;                    /* (no Vulkan on this PC: no strike) */
    fails = 0; old_count(2); now = 100000000000ull;                           /* (an old version's count before them, too) */
    for (int i = 0; i < 3; i++) {                                             /* (closed by the player: no strike, however often ...) */
        vk_gated = 0; gfx_stat_presented = 0; if (!start(0, 1)) return 40; trial_closed(); if (trial_read()) return 41;                    /* (... while it loads) */
        gfx_stat_presented = 1; if (!start(0, 1)) return 49; trial_closed(); if (trial_read()) return 50;                                  /* (... at "Shaders N%": the first picture is counted, and waits) */
        vk_gated = 1; gfx_stat_presented = 300; shown_last = now - 16000000; if (!start(0, 1)) return 42; trial_closed(); if (trial_read()) return 43;   /* (... while it draws) */
    }
    gfx_stat_presented = 300; shown_last = now - 3000000000ull;               /* (nothing shown any more for 3 s, and closed for that) */
    if (!start(0, 1)) return 44;
    trial_closed(); if (trial_read() != 1) return 45;
    trial_forget(); gfx_stat_presented = 1; if (!start(0, 1)) return 52;      /* (still after its first picture was shown: the same) */
    trial_closed(); if (trial_read() != 1) return 53;
    gfx_stat_presented = 300;
    shown_last = now; if (!start(0, 1)) return 46;                            /* (a close that is none leaves the strike before it) */
    trial_closed(); if (trial_read() != 1) return 47;
    if (!start(0, 1) || trial_read() != 2 || start(0, 1)) return 48;          /* (a crash: the second) */
    trial_forget(); vk_gated = 0; gfx_stat_presented = 1;                     /* (a crash or a kill while it loads: nobody closed it, so they count) */
    if (!start(0, 1) || trial_read() != 1 || !start(0, 1) || trial_read() != 2 || start(0, 1)) return 51;
    return 0;
}
"""
        closing = source[source.index("static void vk_closing(void) {"):]
        self.assertLess(closing.index("trial_closed();"), closing.index("warm_running"))   # (every close by the player comes there, and before the save)
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d, "trial.c"), Path(d, "trial.exe")
            src.write_text(harness, encoding="utf-8")
            built = subprocess.run([cc.CLANG, "/nologo", "-Wno-everything", *cc.LINK_FLAGS, str(src), "/Fo" + d + os.sep, "/Fe" + str(exe),
                                    "/link", *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            env = {k: v for k, v in os.environ.items() if k != "SSBU_SKYLINE_PROBE"}
            self.assertEqual(subprocess.run([str(exe)], cwd=d, env=env).returncode, 0)


if __name__ == "__main__":
    unittest.main()
