"""runtime/hle_mastery_panel.c hands the GSP panel's setter (main+0x7101a1c070) its copy of the values through x1, which the
game reads as a GUEST address. A host pointer is not one on macOS (RT_MEMBASE, recomp.h): the copy goes to the guest's
stack instead (the Online select's bus error at "reading address 0x14xxxxd0c", 0.6.0/0.6.1 Macs)."""
from pathlib import Path
import re
import unittest

SRC = (Path(__file__).resolve().parent.parent / "runtime" / "hle_mastery_panel.c").read_text(encoding="utf-8")


def wrapper():
    return SRC[SRC.index("HLE_WRAP(7101a1c070)"):]


class GuestCopy(unittest.TestCase):
    def test_no_host_pointer_in_a_guest_register(self):
        self.assertIsNone(re.search(r"c->x\[\d+\]\s*=\s*\(u64\)\(uintptr_t\)", wrapper()))
        self.assertNotIn("static u32 mine", wrapper())

    def test_copy_on_the_guest_stack_and_sp_given_back(self):
        w = wrapper()
        self.assertIn("copy = (sp - sizeof mine) & ~15ull", w)
        self.assertIn("st32(copy + 4ull * (u64)i, mine[i])", w)
        self.assertIn("c->x[1] = copy;", w)
        self.assertLess(w.index("f_7101a1c070_orig(c);\n    c->sp = sp;"), len(w))

    def test_copy_layout(self):
        # (simulated: the 8 words the setter reads, at a 16-aligned guest address below sp, never over sp)
        for sp in (0x7fff0000, 0x7fff0008, 0x7fff000c):
            copy = (sp - 32) & ~15
            self.assertEqual(copy % 16, 0)
            self.assertLessEqual(copy + 32, sp)


if __name__ == "__main__":
    unittest.main()
