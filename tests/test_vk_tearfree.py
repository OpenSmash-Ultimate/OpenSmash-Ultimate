"""#691: Vulkan without mailbox (AMD's and Intel's Windows drivers) presents clock / display pacing's frames with FIFO on a
borderless or full-screen window when the monitor is clearly faster than display.ini's frame_rate, instead of immediate
(which tore there). SSBU_VK_TEARFREE=0 keeps immediate."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent

sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402


def block(source, start_token, end_token):
    start = source.index(start_token)
    return source[start:source.index(end_token, start)]


class TearfreeFifoTests(unittest.TestCase):
    def test_wanted_mode_order(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        wanted = block(source, 'static VkPresentModeKHR wanted_mode(void) {', '\n}')
        # vrr / SSBU_SPEED first, then the vblank-failed sync, mailbox, display's odd rate, then the new FIFO, then immediate
        order = ['display_present_flags() & 0x200u', 'display_present_sync()', 'if (have_mailbox)', 'display_present_odd_rate()',
                 'display_fifo_tearfree()', 'have_immediate ? VK_PRESENT_MODE_IMMEDIATE_KHR']
        at = [wanted.index(token) for token in order]
        self.assertEqual(at, sorted(at))
        # the swap chain follows a change at the next present (a move to borderless, F11)
        self.assertIn('if (swapchain && wanted_mode() != present_mode) recreate = 1;', source)

    def test_switch_and_window_mode(self):
        source = (ROOT / 'runtime/gpu_display.c').read_text(encoding='utf-8')
        fn = block(source, 'int display_fifo_tearfree(void) {', '\n}')
        self.assertIn('getenv("SSBU_VK_TEARFREE")', fn)
        self.assertIn("current_mode == MODE_WINDOWED", fn)
        self.assertIn('cfg.pacing == PACING_VRR', fn)
        self.assertIn('display_frame_rate()', fn)
        # the rate is looked at on the vsync thread, not on every present
        tick = block(source, 'void display_wait_tick(void) {', '\n}')
        self.assertIn('int hz = rate_hz();', tick)   # (monitor_rate.h: Windows is asked on a thread of its own)
        self.assertIn('InterlockedExchange(&tf_hz, hz > 0 ? hz : 0)', tick)
        header = (ROOT / 'runtime/display.h').read_text(encoding='utf-8')
        self.assertIn('int display_fifo_tearfree(void);', header)

    def test_decision_table(self):
        source = (ROOT / 'runtime/gpu_display.c').read_text(encoding='utf-8')
        fn = block(source, 'static int tearfree_fifo_wanted(', '\n}') + '\n}\n'
        cases = [
            # on, speed, vrr, windowed, hz, frame_rate -> FIFO?
            (1, 1.0, 0, 0, 165, 60, 1),
            (1, 1.0, 0, 0, 144, 60, 1),
            (1, 1.0, 0, 0, 120, 60, 1),
            (1, 1.0, 0, 0, 75, 60, 1),
            (1, 1.0, 0, 0, 60, 60, 0),    # a 60 Hz monitor: FIFO would keep a late frame's refresh: immediate as before
            (1, 1.0, 0, 0, 59, 60, 0),
            (1, 1.0, 0, 0, 165, 240, 0),  # frame_rate 240 on 165 Hz: the game is faster than the monitor
            (1, 1.0, 0, 0, 144, 120, 1),  # 1.2x
            (1, 1.0, 0, 0, 240, 240, 0),
            (1, 1.0, 0, 1, 165, 60, 0),   # windowed: the desktop composes it, no tearing to remove
            (1, 1.0, 1, 0, 165, 60, 0),   # vrr pacing: immediate on purpose
            (1, 2.0, 0, 0, 165, 60, 0),   # SSBU_SPEED
            (0, 1.0, 0, 0, 165, 60, 0),   # SSBU_VK_TEARFREE=0
            (1, 1.0, 0, 0, 0, 60, 0),     # rate not known yet
            (2, 1.0, 0, 0, 60, 60, 1),    # SSBU_VK_TEARFREE=2: FIFO at 60 Hz too
            (2, 1.0, 0, 0, 0, 60, 1),     # ... rate not known yet
            (2, 1.0, 0, 1, 60, 60, 0),    # ... but never windowed
            (2, 1.0, 1, 0, 60, 60, 0),    # ... nor with vrr pacing
        ]
        checks = '\n'.join(
            f'    if (tearfree_fifo_wanted({on}, {speed}, {vrr}, {win}, {hz}, {rate}) != {want}) return {i + 1};'
            for i, (on, speed, vrr, win, hz, rate, want) in enumerate(cases))
        harness = fn + '\nint main(void) {\n' + checks + '\n    return 0;\n}\n'
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            src, exe = path / 'tearfree.c', path / 'tearfree.exe'
            src.write_text(harness)
            run = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + directory + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            run = subprocess.run([str(exe)], cwd=directory, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, 'case %d of the table is wrong' % run.returncode)


if __name__ == '__main__':
    unittest.main()
