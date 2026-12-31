"""Builds a program out of pieces of the rollback's C (runtime/hle_rb_state.c, runtime/hle_rb_core.c) taken from the source, for the tests
that run them on made-up memory: clang-cl on Windows; elsewhere clang with the platform layer the game has there (runtime/linux/win32.c, with
runtime/macos/'s memory and platform parts on macOS), as tests/test_kernel_map_memory.py builds maptest.c."""
from pathlib import Path
import os
import platform
import shutil
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
WINDOWS = os.name == 'nt'

if WINDOWS:
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = shutil.which('clang') is not None and platform.machine() in (('arm64',) if sys.platform == 'darwin' else ('x86_64', 'AMD64'))
NEEDS = 'needs clang-cl on Windows, or clang on x86-64 Linux or an Apple silicon Mac'


def build(code, folder, name):
    """(the compiler's result, the program's path)"""
    src = os.path.join(folder, name + '.c')
    if WINDOWS:
        exe = os.path.join(folder, name + '.exe')
        cmd = [cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + folder + os.sep, '/link', *cc.LINK_OPTIONS]
    else:
        exe = os.path.join(folder, name)
        code = code.replace('#include <intrin.h>\n', '')
        mac = sys.platform == 'darwin'   # (runtime/macos/include has Arm's <emmintrin.h>: on x86-64 looked in last, for <windows_base.h> alone)
        layer = ['runtime/linux/win32.c'] + (['runtime/macos/memory.c', 'runtime/macos/platform.c'] if mac else ['-lpthread'])
        cmd = ['clang', '-O2', '-w', *(['-I', 'runtime/macos/include'] if mac else ['-idirafter', 'runtime/macos/include']), '-I', 'runtime/linux/include', '-I', 'runtime', src, *layer, '-o', exe]
    Path(src).write_text(code, encoding='utf-8')
    return subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True), exe
