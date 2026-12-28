"""Online > 1-on-1 only (runtime/hle_online_delay.c only_two, display.ini online_1v1_only): a Quickplay match of three or four is
left once, as its fight netcode starts, and nothing else is."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which("clang") or shutil.which("cc") or shutil.which("gcc")


def src(name):
    return (ROOT / "runtime" / name).read_text(encoding="utf-8")


HEAD = r"""
#include <stdio.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned short u16; typedef unsigned u32; typedef unsigned long long u64;
typedef struct { u64 x[31]; } Cpu;
static u8 step[256]; static u64 now; static int on, people, others, rolled, quiets, cuts, drops, arms, toasts;
#define ld8(a) ((a) < 256 ? step[a] : 14)
#define ld16(a) ((u16)(step[a] | step[(a) + 1] << 8))
#define st8(a, v) (step[a] = (u8)(v))
#define SCENE_END 0x71016ce7c0ull
static u64 rt_now_ns(void) { return now; }
static int display_online_only_two(void) { return on; }
static int net_recent_peers(u32 *o, int m, u32 t) { (void)m; (void)t; for (int i = 0; i < others; i++) o[i] = 10 + i; return others; }
static void net_quiet_to(const u32 *ip, int n, u32 ms) { (void)ip; (void)ms; quiets += n; }
/* the game's call: quiet first, the stations' mark set, nothing over an end asked */
static void rt_call(Cpu *c, u64 f) { if (f == SCENE_END && c->x[1] == 2 && quiets && step[0x5F] && !step[0x63]) { step[0x63] = 2; step[0x64] = 2; step[0x66] = 30; cuts++; } }
int online_quickplay_people(void) { return people; }
int rb_online_match_now(void) { return rolled; }
int online_drop_server(void) { drops++; return 1; }
"""
TAIL = r"""
void leave_popup_arm(void) { arms++; }
void menu_toast(const char *t) { (void)t; toasts++; }
static Cpu c;
static void go(int state, int n) { step[0x62] = (u8)state; for (int i = 0; i < n; i++) { c.x[0] = 0; c.x[1] = 77; only_two(&c, 0); now += 16666667; if (c.x[1] != 77) cuts = -99; } }
static void match(int p, int o, int r, int set) { memset(step, 0, sizeof step); people = p; others = o; rolled = r; on = set; cuts = quiets = drops = arms = toasts = 0; go(0, 5); go(2, 2); go(4, 60); }
#define CHECK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
int main(void) {
    now = 1000000000;
    match(3, 2, 0, 1); CHECK(cuts == 1 && quiets == 2 && toasts == 1 && arms == 1 && !drops);
    go(5, 30); go(6, 5); CHECK(cuts == 1 && !drops);
    match(4, 3, 0, 1); CHECK(cuts == 1 && quiets == 3); go(6, 1);
    match(2, 1, 0, 1); CHECK(!cuts && !quiets && !step[0x5F]);
    match(2, 3, 0, 1); CHECK(!cuts && !quiets);   /* (addresses of a match before) */
    match(2, 1, 2, 1); CHECK(!cuts);
    match(0, 2, 0, 1); CHECK(!cuts);              /* (a Battle Arena, a room, a table that is not one) */
    match(3, 2, 0, 0); CHECK(!cuts && !quiets);
    on = 1; go(4, 10); CHECK(!cuts);              /* (turned on during a match: from the next) */
    match(3, 2, 0, 1); go(4, 700); CHECK(cuts == 1 && drops == 1);   /* (still on after 10 s) */
    return 0;
}
"""


ROOM = r"""
#include <stdio.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned short u16; typedef unsigned u32; typedef unsigned long long u64;
typedef struct { u64 x[31]; } Cpu; typedef void GuestFn(Cpu *);
static u8 M[0x40000];   /* at 0x1000 on: the machine, its scenes, the session */
static u32 kind = 0x07010101u; static int on = 1, others, quiet, ran, toasts;
#define MACHINE 0x1000ull
#define SCENES 0x2000ull
#define LAST 0x2100ull
#define LIST 0x2200ull
#define ONLINE 0x2300ull
#define SESSION 0x3000ull
#define PENALTY_MGR 0x71052C4C58ull
static void *at_(u64 a) { static u64 g = 0x2400; return a == 0x71053050f0ull ? (void *)&kind : a == PENALTY_MGR ? (void *)&g : (void *)(M + a); }
static u8 ld8(u64 a) { return *(u8 *)at_(a); }
static u32 ld32(u64 a) { u32 v; memcpy(&v, at_(a), 4); return v; }
static u64 ld64(u64 a) { u64 v; memcpy(&v, at_(a), 8); return v; }
static void st8(u64 a, u8 v) { *(u8 *)at_(a) = v; }
static void st32(u64 a, u32 v) { memcpy(at_(a), &v, 4); }
static void st64(u64 a, u64 v) { memcpy(at_(a), &v, 8); }
static int display_online_only_two(void) { return on; }
static int net_recent_peers(u32 *o, int m, u32 t) { (void)m; (void)t; for (int i = 0; i < others; i++) o[i] = 10 + i; return others; }
static double net_heard_ago(u32 ip) { return (int)ip - 10 < others - quiet ? 5 : 1e12; }
void menu_toast(const char *t) { (void)t; toasts++; }
static void state(Cpu *c) { (void)c; ran++; }
static u64 rt_native(GuestFn *f, const char *n) { (void)f; (void)n; return 1; }
static u64 rt_hook_function(u64 a, u64 f) { (void)f; return a; }
static GuestFn *rt_lookup(u64 a) { (void)a; return state; }
"""
ROOM_TAIL = r"""
int online_stages_listed(void) { return 0; }
static Cpu c;
static void set(int st, int frame, int result, int o, int q) {
    memset(M, 0, sizeof M); others = o; quiet = q; ran = toasts = 0;
    st64(0x2408, ONLINE); st64(ONLINE + 0x88, SESSION);
    st32(MACHINE + 0x174, 1); st32(MACHINE + 0x128, 7); st32(MACHINE + 0x12c, st); st32(MACHINE + 0x178, st); st32(MACHINE + 0x17c, frame);
    st64(MACHINE + 0x188, SCENES); st64(SCENES + 0x28, LAST); st64(SCENES + 0x20, LIST); st32(SCENES + 0x40, result);
    st64(LAST + 0x30, 9); st64(LAST + 0x38, 9);
    u32 mask = 0; for (int i = 0; i <= o - q; i++) { mask |= 1u << i; st8(SESSION + 0xa798 + 0x1350ull * i, i); st8(SESSION + 0xa79a + 0x1350ull * i, 1); }
    for (int i = o - q + 1; i < 16; i++) st8(SESSION + 0xa798 + 0x1350ull * i, 0xff);
    st32(SESSION + 0xa000, mask); c.x[0] = MACHINE;
}
#define CHECK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
int main(void) {
    only_two_install();
    set(3, 50, 3, 2, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 4 && ran == 1 && toasts == 1);
    set(3, 50, 3, 3, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 4);
    set(3, 50, 3, 1, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3 && ran == 1 && !toasts);
    set(3, 50, 3, 2, 1); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3);   /* (one of a match before, silent now) */
    set(3, 50, 0, 2, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 0 && ran == 1);
    set(3, 50, 3, 2, 0); st64(LAST + 0x38, 10); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3);   /* (still up) */
    set(3, 0, 3, 2, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3);
    set(4, 0, 3, 2, 0); round_match_hook(&c); CHECK(!ran && ld32(MACHINE + 0x190) == 2 && ld32(MACHINE + 0x12c) == 1 && ld32(MACHINE + 0x128) == 7);
    set(4, 0, 3, 1, 0); round_match_hook(&c); CHECK(ran == 1 && ld32(MACHINE + 0x12c) == 4);
    set(4, 1, 3, 2, 0); round_match_hook(&c); CHECK(ran == 1 && ld32(MACHINE + 0x12c) == 4);
    set(4, 0, 3, 2, 0); kind = 0x07010200u; round_match_hook(&c); CHECK(ran == 1);   /* (an arena) */
    set(3, 50, 3, 2, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3);
    kind = 0x07010101u; on = 0; set(3, 50, 3, 2, 0); round_wait_hook(&c); CHECK(ld32(SCENES + 0x40) == 3);
    return 0;
}
"""


def run(self, text):
    with tempfile.TemporaryDirectory() as d:
        c, exe = Path(d, "t.c"), Path(d, "t.exe")
        c.write_text(text, encoding="utf-8")
        built = subprocess.run([CC, "-w", str(c), "-o", str(exe)], capture_output=True, text=True)
        self.assertEqual(built.returncode, 0, built.stderr)
        ran = subprocess.run([str(exe)], capture_output=True, text=True, timeout=30)
        self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)


RULES_TAIL = r"""
static u8 rules[16]; static u32 kind = 0x07010101u; static int two = 1, list, toasts;
static void *at_(u64 a) { return a == 0x71053050f0ull ? (void *)&kind : (void *)(rules + (a - 0x7105306970ull)); }
static u32 ld32(u64 a) { return *(u32 *)at_(a); }
static u8 ld8(u64 a) { return *(u8 *)at_(a); }
static void st8(u64 a, u8 v) { *(u8 *)at_(a) = v; }
static int display_online_only_two(void) { return two; }
void menu_toast(const char *t) { (void)t; toasts++; }
"""
RULES_MAIN = r"""
int online_stages_listed(void) { return list; }
#define IS(...) do { u8 w[10] = {__VA_ARGS__}; if (memcmp(rules, w, 10)) { printf("line %d:", __LINE__); for (int i = 0; i < 10; i++) printf(" %d", rules[i]); return 1; } } while (0)
#define SET(...) do { u8 w[10] = {__VA_ARGS__}; memcpy(rules, w, 10); } while (0)
int main(void) {
    quickplay_rules(); IS(1, 3, 1, 2, 2, 2, 1, 0, 0x1e, 2);                      /* never set: the game's first ones, 1-on-1 */
    if (toasts) return 2;
    SET(1, 1, 2, 3, 3, 1, 4, 0, 0, 0); quickplay_rules(); IS(1, 3, 2, 3, 3, 1, 4, 0, 0, 0);   /* changed on the game's screen: 1-on-1 again, the rest kept */
    if (toasts != 1) return 3;
    list = 1; quickplay_rules(); IS(1, 3, 2, 3, 3, 1, 2, 0, 0, 0);               /* a list of stages: hazards off */
    kind = 0x07010200u; SET(0, 1, 2, 3, 3, 1, 4, 0, 0, 0); quickplay_rules(); IS(0, 1, 2, 3, 3, 1, 4, 0, 0, 0);   /* an arena: untouched */
    kind = 0x07010100u; toasts = 0; quickplay_rules(); IS(1, 3, 2, 3, 3, 1, 2, 0, 0, 0);
    SET(0, 1, 2, 3, 3, 1, 4, 0, 0, 0); quickplay_rules(); IS(1, 3, 2, 3, 3, 1, 2, 0, 0, 0);   /* read out of the save again: nothing said */
    if (toasts) return 4;
    two = 0; list = 0; SET(0, 1, 2, 3, 3, 1, 4, 0, 0, 0); quickplay_rules(); IS(0, 1, 2, 3, 3, 1, 4, 0, 0, 0);   /* both off: the player's own */
    list = 1; quickplay_rules(); IS(0, 1, 2, 3, 3, 1, 4, 0, 0, 0);               /* rules not used at all: left so */
    return 0;
}
"""


class OnlyTwo(unittest.TestCase):
    @unittest.skipUnless(CC, "a C compiler")
    def test_the_preferred_rules(self):
        s = src("hle_online_delay.c")
        a = s.index("#define RULES 0x7105306970ull")
        body = s[a:s.index("static void only_two_said(", a)]
        run(self, "#include <stdio.h>\n#include <string.h>\ntypedef unsigned char u8; typedef unsigned u32; typedef unsigned long long u64;\n#define ONLINE_KIND 0x71053050f0ull\n"
            + RULES_TAIL + body + RULES_MAIN)

    @unittest.skipUnless(CC, "a C compiler")
    def test_left_from_the_room(self):
        s = src("hle_online_delay.c")
        a = s.index("#define ROUND_WAIT ")
        run(self, ROOM + s[a:s.index("static void only_two(", a)] + ROOM_TAIL)

    @unittest.skipUnless(CC, "a C compiler")
    def test_which_matches_are_left(self):
        s = src("hle_online_delay.c")
        a = s.index("static void only_two(")
        body = "void leave_popup_arm(void); void menu_toast(const char *);\n" + s[a:s.index("\n}\n", a) + 3]
        run(self, HEAD + body + TAIL)

    def test_quickplay_alone(self):
        s = src("hle_rb_core.c")
        f = s[s.rindex("int online_quickplay_people(void) {"):]
        self.assertIn("ld8(MELEE_INFO) != ONLINE_MELEE", f[:f.index("\n}\n")])

    def test_on_by_default_and_in_the_menu(self):
        self.assertTrue('"online_1v1_only = on\\n"' in src("gpu_display.c") and "cfg_online_only_two = 1;" in src("gpu_display.c"))
        self.assertIn('set_display("online_1v1_only", on ? "on" : "off");', src("gpu_menu.c"))


if __name__ == "__main__":
    unittest.main()
