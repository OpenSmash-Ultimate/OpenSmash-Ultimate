"""runtime/hle_fighter_registry.c answers a module request for a new fighter whose donor image is not loaded by handing the
game's formatter (main+0x1ea04d0) the donor's name in x4, which the game reads as a GUEST address. nm->f.donor is host
memory (g_nm): no guest address on macOS (RT_MEMBASE, recomp.h), the mastery panel's bus error. The name goes to the guest's
stack instead, with the 64 bytes at sp copied down (stack arguments past x7) and sp given back after the call."""
from pathlib import Path
import re
import unittest

SRC = (Path(__file__).resolve().parent.parent / "runtime" / "hle_fighter_registry.c").read_text(encoding="utf-8")


def handler():
    s = SRC[SRC.index("static void nm_h_fmt(Ctx *c, void *user)"):]
    return s[:s.index("\n}\n")]


class GuestCopy(unittest.TestCase):
    def test_no_host_pointer_in_a_guest_register(self):
        self.assertIsNone(re.search(r"c->x\[\d+\]\s*=\s*\(u64\)\(uintptr_t\)", handler()))

    def test_copy_on_the_guest_stack_and_sp_given_back(self):
        h = handler()
        self.assertIn("st8(copy + 64 + i, (u8)nm->f.donor[i])", h)
        self.assertIn("st64(copy + i, ld64(sp + i))", h)
        self.assertIn("c->x[4] = copy + 64;", h)
        self.assertIn("c->sp = copy;\n                g_nm_o_fmt(c);\n                c->sp = sp;", h)

    def test_copy_layout(self):
        # (simulated: 64 bytes of stack arguments then the NUL-ended name, 16-aligned, never over the caller's sp)
        for sp in (0x7fff0000, 0x7fff0008, 0x7fff000c):
            for nlen in (1, 5, 16, 32):
                copy = (sp - 64 - ((nlen + 15) & ~15)) & ~15
                self.assertEqual(copy % 16, 0)
                self.assertLessEqual(copy + 64 + nlen, sp)


if __name__ == "__main__":
    unittest.main()
