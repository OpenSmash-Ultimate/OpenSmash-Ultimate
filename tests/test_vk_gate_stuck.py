"""The shader loading that stands still (runtime/gpu_vk.c vk_warm_gate): given up when nothing was finished for two minutes, however long it
takes as long as one is finished now and then; what a close and a kill leave behind meanwhile. The gate's own code, on a clock of the test's."""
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
class GateStuckTests(unittest.TestCase):
    def test_gate(self):
        source = (ROOT / "runtime" / "gpu_vk.c").read_text(encoding="utf-8")

        def part(first, last):
            at = source.index(first)
            return source[at:source.index(last, at)]
        still = part("#define PASS_STILL_MS", "\n") + "\n" + part("typedef struct PassRound", "\n") + "\n" + part("static int pass_stuck(", "typedef struct PassText")
        gate = part("#define GATE_STILL_MS", "\n/* ---- a match's groups")
        closing = part("static void vk_closing(void) {", "\n}\n") + "\n}\n"   # (whole: the save itself is a stub)
        trial = part("#define TRIAL_STRIKES", "static int trial_count(") + part("static int trial_count(", "#ifndef _WIN32\nvoid vk_window_closed")
        harness = r"""
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned u32; typedef unsigned long long u64;
static u64 now = 1000; static void tick(void);
static u64 clock_ms(void) { return now; }
static void nap(u32 ms) { now += ms; tick(); }
#define GetTickCount64 clock_ms
#define Sleep nap
static u64 rt_clock_ns(void) { return now * 1000000; }
static volatile u64 gfx_stat_presented = 1, shown_last;
static const char *cache_dir(void) { return "."; }
#define MAKING_SLOTS 4
static struct { volatile LONG alone, ended; u64 last_alone, sum[MAKING_SLOTS]; } at_file, *at_driver = &at_file;
typedef struct WarmGroup { u32 n; volatile LONG done; } WarmGroup;
enum { WG_BOOT, WG_COMMON };
static WarmGroup warm_groups[2];
static int vk_gated;
static volatile LONG warm_running, warm_stopped, warm_ndone, warm_urgent, suspects_left;
static u32 warm_ngroups = 2, warm_nrecords = 100, warm_threads_all = 4, warm_threads_wait, warm_threads_bg = 1;
static int load_tries, load_no_room, pass_failed, load_safe, not_kept; static u64 warm_t0;
#define WARM_RETRIES 3
#define WARM_NOTE_AFTER_MS 2000
static long long vk_stat_warm_pipelines;
static int vk_warm_only(void) { return 0; } static void vk_warm_only_run(void) {}
static void prepare_wait(void) {} static void warm_note_end(void) {} static int load_all(void) { return 1; }
static int warm_group_left(const WarmGroup *g) { return g->done < (LONG)g->n; }
static int paused, reported, began, listed; static char shown[200];
void watchdog_pause(int on) { paused += on ? 1 : -1; }
void display_loading_note(const char *n) { if (n) strcpy(shown, n); }
""" + still + gate + trial + r"""
void watchdog_report(const char *what, unsigned long long ms) { reported++; }
void watchdog_present(void) { began++; }
static void vk_report_compiles(void (*line)(const char *text)) { listed++; }
static u32 closes_at; static void vk_closing(void);
static u32 every, stops_at, goes_on; static u64 next; static int look_n, strikes_seen[4];   /* (one finished each `every` ms; none from stops_at records on, until the clock says goes_on) */
static void tick(void) {
    static int at_look;
    if (gate_still == 1 && !strikes_seen[1]) strikes_seen[1] = 1 + trial_read();
    if (closes_at && now >= closes_at && !warm_stopped) vk_closing();
    if (now < next || warm_groups[0].done >= (LONG)warm_groups[0].n) return;
    if (warm_groups[0].done >= (LONG)stops_at && (!goes_on || now < goes_on)) return;
    warm_groups[0].done++; warm_ndone++; next = now + every;
}
static u32 gate(u32 n, u32 each, u32 stop, u32 again) {   /* (seconds it took) */
    trial_path_make(); trial_forget(); trial_before = 0; trial_open = trial_write(1);
    memset(strikes_seen, 0, sizeof strikes_seen); trial_shut = 0; warm_stopped = 0; at_file.ended = 0; reported = began = listed = 0; gate_still = 0; at_file.last_alone = 0;
    warm_groups[0].n = n; warm_groups[0].done = 0; warm_ndone = 0; warm_running = 1; every = each; stops_at = stop; next = now + each; goes_on = again ? (u32)now + again : 0;
    u64 t = now; vk_warm_gate(); return (u32)((now - t) / 1000);
}
/* the close itself, its save as long as a real one: the gate goes on meanwhile, on the same clock */
static char warm_marker[] = "marker"; static volatile LONG saving, pc_ending;
#define SAVE_CLOSE_MS 10000
static int saves; static int pipeline_cache_save(int ms, int a, int b) { saves++; return 1; }
static int pipeline_cache_back(void) { return 0; } static void pc_session_told(void) {}
static void at_driver_over(void) { at_driver->ended = 1; }
""" + closing + r"""
int main(int argc, char **argv) {
    if (argc > 1) {   /* (a process of its own each: a close is once) */
        int stands = *argv[1] == 's';
        closes_at = (u32)now + (stands ? 40000 : 500);
        gate(50, 20, stands ? 49 : 99, stands ? 40020 : 0);                   /* (stands: one more is finished right after the close, and the gate ends) */
        vk_closing();                                                         /* (closed twice, the gate over by now: the Quit, then the window's X) */
        if (!saves || gate_still) return 20;
        return stands ? (trial_open || trial_read() || at_file.ended ? 21 : 0) : (trial_open || trial_read() || !at_file.ended ? 22 : 0);   /* (stood still: no strike, the note kept; a close of a loading that goes on: no strike either, and clean) */
    }
    u32 s = gate(50, 20, 99, 0);                                              /* (a good start) */
    if (s > 3 || reported || began || gate_still || trial_read() != 1 || paused) return 1;
    s = gate(20, 100000, 99, 0);                                              /* (a slow PC, one each 100 s: 33 minutes, never cut off) */
    if (s < 1900 || reported || gate_still || warm_groups[0].done != 20 || trial_read() != 1) return 2;
    if (strikes_seen[1] != 1) return 3;                                       /* (killed while none comes: no strike) */
    at_file.sum[2] = 0xabc; at_file.alone = 0;
    s = gate(50, 20, 49, 0);                                                  /* (one never comes back) */
    if (s < 120 || s > 130 || reported != 1 || began != 1 || listed != 1 || gate_still != 2) return 4;
    if (strikes_seen[1] != 1 || trial_read() != 1 || !trial_open || paused) return 5;   /* (none while it stands, there again as the game goes on) */
    if (at_file.last_alone || !strstr(shown, "does not finish a shader")) return 6;     /* (several at once: none is named yet) */
    at_file.alone = 1; s = gate(50, 20, 49, 0);                               /* (alone: the next start leaves it out) */
    if (gate_still != 2 || at_file.last_alone != 0xabc) return 7;
    s = gate(50, 20, 49, 60000);                                              /* (a stall of a minute that ends) */
    if (s < 59 || s > 62 || reported || began || gate_still || trial_read() != 1 || !trial_open) return 8;
    trial_passed(); if (trial_read()) return 9;                               /* (the 600th frame takes it away as ever) */
    return 0;
}
"""
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d, "gate.c"), Path(d, "gate.exe")
            src.write_text(harness, encoding="utf-8")
            built = subprocess.run([cc.CLANG, "/nologo", "-Wno-everything", *cc.LINK_FLAGS, str(src), "/Fo" + d + os.sep, "/Fe" + str(exe),
                                    "/link", *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            env = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
            for how in ([], ["stands"], ["loads"]):
                self.assertEqual(subprocess.run([str(exe), *how], cwd=d, env=env, timeout=60).returncode, 0, how)


if __name__ == "__main__":
    unittest.main()
