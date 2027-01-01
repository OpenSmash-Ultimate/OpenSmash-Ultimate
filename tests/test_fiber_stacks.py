"""runtime/hle_fiber.c "THE STACKS KEPT FOR THE SAVESTATES, GIVEN BACK" (SSBU_RB_FIBER_FREE): tools/dev/fibertest.c, the real file
with coroutines of its own, and where the runtime asks for the sweeps."""
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

if os.name == 'nt':
    HAVE_CLANG = os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None
else:
    HAVE_CLANG = shutil.which('clang') is not None and platform.machine() in (('arm64',) if sys.platform == 'darwin' else ('x86_64', 'AMD64'))


def build(folder, fiber_c=None):
    """fibertest; fiber_c: another file in place of runtime/hle_fiber.c."""
    src = str(ROOT / 'tools' / 'dev' / 'fibertest.c')
    exe = os.path.join(folder, 'fibertest.exe' if os.name == 'nt' else 'fibertest')
    other = [f'-DFIBER_C="{Path(fiber_c).as_posix()}"'] if fiber_c else []
    if os.name == 'nt':
        cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, '/I' + str(ROOT / 'runtime'), *other, src, '/Fe' + exe,
               '/Fo' + os.path.join(folder, 'fibertest.obj'), '/link', *cc.LINK_OPTIONS]
    else:
        layer = ['runtime/linux/win32.c']   # (the platform layer)
        layer += ['runtime/macos/memory.c', 'runtime/macos/platform.c', 'runtime/macos/fiber.c', 'runtime/macos/fiber_arm64.S'] if sys.platform == 'darwin' else ['-lpthread']
        cmd = ['clang', '-O1', '-w', '-I', 'runtime/macos/include', '-I', 'runtime/linux/include', '-I', 'runtime', *other, src, *layer, '-o', exe]
    r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
    if r.returncode:
        raise AssertionError('fibertest.c did not build:\n' + r.stdout + r.stderr)
    return exe


class FiberStackTests(unittest.TestCase):
    @unittest.skipUnless(HAVE_CLANG, 'needs clang on x86-64 Linux or an Apple silicon Mac, or clang-cl on Windows')
    def test_the_file_itself(self):
        with tempfile.TemporaryDirectory(prefix='fibertest ') as folder:
            r = subprocess.run([build(folder)], capture_output=True, text=True, timeout=120)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-3000:])

    def test_asked_for_at_every_safe_point_outside_a_fight(self):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        at = core.index('static void safe_point(Cpu *c, uintptr_t sp) {')
        outside = core[at:core.index('\n        return;\n', at)]   # (the part of a safe point with no fight on)
        self.assertIn('fiber_rb_sweep(64);', outside)
        self.assertLess(outside.index('rb_ring_drop();'), outside.index('fiber_rb_sweep(64);'), 'the match\'s states go first')
        self.assertEqual(core.count('fiber_rb_sweep(64);'), 1, 'never in a fight')

    def test_in_a_fight_never_in_a_rollback(self):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        step = core[core.index('static void net_step(Cpu *c, u64 frame) {'):]
        call = step.index('fiber_rb_sweep_fight(caught_up || rbn_peek_mismatch());')
        self.assertLess(step.index('\n    if (rb_fast > 0) return;\n    if (net_mode == 2) {'), call, 'not while frames run again')
        self.assertLess(step.index('else net_send(key);'), call, 'the pads go first')

    def test_in_an_offline_fight_with_a_state_too(self):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        at = core.index('\nstatic void savestates(Cpu *c, u64 frame) {')
        body = core[at:core.index('\n}\n', at)]
        call = body.index('fiber_rb_sweep_fight(rb_fast > 0);')
        self.assertIn('if (S.in_fight && !(net_mode == 2 && net_armed) && !ra_engaged) {', body[body.rindex('\n', 0, call):call],
                      'an online fight and run-ahead ask for it themselves')
        for first in ('net_step(c, frame); return; }', 'ring_test(c, frame); return; }', 'rb_ref_capture(c);', 'auto_left--;', 'if (new_save) rb_save(c, frame);'):
            self.assertLess(call, body.index(first), 'before whatever may load a state: a load does not come back here')


if __name__ == '__main__':
    unittest.main()
