"""The plugins' inline hooks (runtime/hle_skyline.c add_inline_hook): HewDraw Remix with its plugins asks for
about 600, and every one is kept (with 512 places the last ~85 were left out without a word, Smashline's hook
in lua2cpp_common among them, and its first replaced script in a fight stopped the game). When the table is
full, the hook left out is named in the log. No game files needed: the function is compiled from the runtime's
source with a made-up Cpu."""
from pathlib import Path
import os
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]


def source_between(head, end):
    source = (ROOT / "runtime/hle_skyline.c").read_text(encoding="utf-8")
    begin = source.index(head)
    return source[begin:source.index(end, begin) + len(end)]


HARNESS = r'''
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
typedef uint64_t u64; typedef uint32_t u32;
typedef struct { u64 x[31]; u64 sp; } Cpu;
#define LOG(...) do { fprintf(stdout, "[skyline] " __VA_ARGS__); fputc('\n', stdout); } while (0)
static const char *rt_describe(u64 a, char *buf, size_t n) { snprintf(buf, n, "%%#llx", (unsigned long long)a); return buf; }
typedef void InlineNative(Cpu *c, u64 arg);
%(table)s
static u32 inline_n;
static u32 points;
static void note_inline_point(u64 at) { (void)at; points++; }
#ifdef _WIN32
static int live_ranged(u64 at) { (void)at; return 0; }   /* (hle_live.c: a plugin run as it is) */
#endif
%(function)s
/* argv: how many hooks to add; prints the table's size, how many it kept and how many points were noted */
int main(int argc, char **argv) {
    (void)argc; (void)rt_describe;
    u32 n = (u32)strtoul(argv[1], 0, 10);
    for (u32 i = 0; i < n; i++) add_inline_hook(0x7100000000ull + 4ull * i, 0x7265000000ull + i, NULL, 0);
    int kept = 1;
    for (u32 i = 0; i < inline_n; i++)
        if (inline_hooks[i].at != 0x7100000000ull + 4ull * i || inline_hooks[i].callback != 0x7265000000ull + i) kept = 0;
    printf("size %%u kept %%u points %%u %%s\n", (u32)(sizeof inline_hooks / sizeof *inline_hooks), inline_n, points,
           kept ? "in-order" : "wrong");
    return 0;
}
'''


class InlineHookTableTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        compiler = shutil.which("clang") or shutil.which("cc")
        if not compiler:
            raise unittest.SkipTest("C compiler not installed")
        cls.tmp = tempfile.TemporaryDirectory(prefix="inline hook table test ")
        src = Path(cls.tmp.name) / "table.c"
        src.write_text(HARNESS % {
            "table": source_between("static struct { u64 at, callback; InlineNative *native; u64 arg; } inline_hooks[",
                                    "];"),
            "function": source_between("static void add_inline_hook(", "\n}\n"),
        }, encoding="utf-8")
        cls.exe = Path(cls.tmp.name) / ("table.exe" if os.name == "nt" else "table")
        subprocess.run([compiler, "-std=c11", "-Wall", "-Werror", "-o", str(cls.exe), str(src)], check=True)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def add(self, n):
        out = subprocess.run([str(self.exe), str(n)], check=True, capture_output=True, text=True).stdout
        return out.strip().split("\n")

    def size(self):
        return int(self.add(0)[-1].split()[1])

    def test_hewdraw_remix_hooks_are_all_kept(self):
        lines = self.add(600)
        self.assertEqual(lines, [f"size {self.size()} kept 600 points 600 in-order"])

    def test_a_hook_past_a_full_table_is_named_in_the_log(self):
        size = self.size()
        lines = self.add(size + 2)
        self.assertEqual(lines[-1], f"size {size} kept {size} points {size + 2} in-order")
        dropped = [line for line in lines if "DROPPED" in line]
        self.assertEqual(len(dropped), 2)
        self.assertIn(f"{0x7100000000 + 4 * size:#x}", dropped[0])
        self.assertIn(f"({size})", dropped[0])


if __name__ == "__main__":
    unittest.main()
