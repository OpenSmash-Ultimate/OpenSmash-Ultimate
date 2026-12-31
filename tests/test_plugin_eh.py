"""tools/plugin_eh.py: the unwind tables made for a mod's plugin. A made-up module, no game files."""
import struct
import sys
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / 'tools'))
import plugin_eh  # noqa: E402

PUSH, SET_FP, RET = 0xA9BF7BFD, 0x910003FD, 0xD65F03C0   # stp x29, x30, [sp, #-16]!; mov x29, sp; ret
FP_ABOVE = 0x910083FD                                    # add x29, sp, #32


def module(*functions):
    code = b''.join(struct.pack('<I', w) for f in functions for w in f)
    text = types.SimpleNamespace(mem=0, end=len(code))
    funcs, at = [], 0
    for f in functions:
        funcs.append((at, 4 * len(f)))
        at += 4 * len(f)
    return types.SimpleNamespace(text=text, mem_end=len(code), u32=lambda a: struct.unpack_from('<I', code, a)[0]), funcs


class Tables(unittest.TestCase):
    def test_a_frame_below_the_stack_pointer_ends(self):
        """(0.6.4: x29 set above the frame that was seen gave a negative offset, uleb() never ended, and the build of anyone with
        such a plugin stopped with "MemoryError")"""
        mod, funcs = module((FP_ABOVE, RET), (PUSH, SET_FP, RET))
        self.assertEqual(plugin_eh.describe(mod, *funcs[0])[:3], (4, plugin_eh.FP, -32))
        at, data, hdr = plugin_eh.tables(mod, funcs)
        size = struct.unpack_from('<I', data, 8)[0]
        self.assertEqual(size, 2)
        plain = plugin_eh.fde(0x100, 0x80, 0, 8, 0, plugin_eh.SP, 0, {})
        self.assertEqual(plugin_eh.fde(0x100, 0x80, 0, 8, 4, plugin_eh.FP, -32, {19: -16}), plain)   # (as one without a prologue)

    def test_a_prologue_is_described_as_before(self):
        mod, funcs = module((PUSH, SET_FP, RET))
        self.assertEqual(plugin_eh.describe(mod, *funcs[0]), (8, plugin_eh.FP, 16, {29: -16, 30: -8}))
        self.assertIn(bytes([0x42, 0x0C, 29, 16, 0x9D, 2, 0x9E, 1]), plugin_eh.tables(mod, funcs)[1])

    def test_uleb(self):
        self.assertEqual([plugin_eh.uleb(v) for v in (0, 127, 128, 624485)], [b'\0', b'\x7f', b'\x80\x01', b'\xe5\x8e\x26'])
        with self.assertRaises(ValueError):
            plugin_eh.uleb(-1)


if __name__ == '__main__':
    unittest.main()
