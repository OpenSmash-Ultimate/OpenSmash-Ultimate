"""An Online match left to the game's own netcode: what the other game is told, by its version (runtime/hle_rb_relay.c
rbl_relay_match). A build before RBL_MATCH_SINCE takes a message it does not know for a sign that rollback is coming and holds
its match set-up up to 45 s for it (2026-12-28, a player's log): it gets a HERE of this version, which it does not wait for."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which("clang") or shutil.which("gcc") or shutil.which("cc")
HEAD = r"""
#include <stdio.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned u32;
#define SEEN_N 16
#define AcquireSRWLockShared(x) (void)0
#define ReleaseSRWLockShared(x) (void)0
#define AcquireSRWLockExclusive(x) (void)0
#define ReleaseSRWLockExclusive(x) (void)0
#include "hle_rb_link.h"
static int here_version = -1, online = 1, ops, *rbl_relay_ = &ops;
#define rbl_relay rbl_relay_
static struct { u32 ip; double at; int version; double said_at; RblMatch said; } seen_ip[SEEN_N];
static u8 out[64]; static u32 out_n, out_ip;
static void net_rb_send(u32 ip, const void *d, u32 n) { memcpy(out, d, n); out_n = n; out_ip = ip; }
"""
TAIL = r"""
/* up to 0.6.4-rc.4 (message version 14): does this message keep that game waiting? (its sink) */
static int old_waits(int its) { return !(out_n == RBL_HERE_BYTES && out[0] == RBL_HERE_MSG && !memcmp(out + 1, "HERE", 4)) || out[5] == its; }
#define CHECK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
int main(void) {
    RblMatch m = {RBL_MATCH_LEFT, 10, 2, 1, 77};
    for (int v = 14; v <= 15; v++) {
        memset(seen_ip, 0, sizeof seen_ip); seen_note(5, 0, v, NULL);
        rbl_relay_match(5, 17, &m);
        CHECK(out_ip == 5 && out[5] == 17 && !old_waits(v));
    }
    for (int v = 0; v <= 18; v = v ? v + 1 : 16) {   /* (not known yet, and the ones that know the message) */
        memset(seen_ip, 0, sizeof seen_ip); seen_note(5, v == 17 ? 1 : 0, v, NULL);
        rbl_relay_match(5, 17, &m);
        CHECK(out_n == RBL_MATCH_BYTES && !memcmp(out + 1, "MTCH", 4) && out[6] == RBL_MATCH_LEFT && out[7] == 10);
    }
    seen_note(6, 0, 14, NULL);   /* (another game's version is not this one's) */
    rbl_relay_match(5, 17, &m); CHECK(out_n == RBL_MATCH_BYTES);
    return 0;
}
"""


def func(s, head):
    a = s.index(head)
    return s[a:s.index("\n}\n", a) + 3]


class LeftOld(unittest.TestCase):
    @unittest.skipUnless(CC, "a C compiler")
    def test_what_an_older_game_hears(self):
        s = (ROOT / "runtime" / "hle_rb_relay.c").read_text(encoding="utf-8")
        body = "".join(func(s, h) for h in ("static void seen_note(", "int rbl_relay_other_version(", "void rbl_relay_here(", "void rbl_relay_match("))
        with tempfile.TemporaryDirectory() as d:
            c, exe = Path(d, "t.c"), Path(d, "t.exe")
            c.write_text(HEAD + body + TAIL, encoding="utf-8")
            r = subprocess.run([CC, "-w", "-I", str(ROOT / "runtime"), str(c), "-o", str(exe)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            r = subprocess.run([str(exe)], capture_output=True, text=True, timeout=30)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main()
