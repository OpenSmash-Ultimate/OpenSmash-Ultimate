#!/usr/bin/env python3
"""The Linux runtime's sources checked as the newest compilers check them: what clang 21+ and GCC 14+
make errors (a pointer of another type, an integer for a pointer, a function called undeclared) is an
error here too, whatever this clang's own default. A player's build only warns of these
(build_linux.py's RUNTIME_LENIENT), so that a compiler newer than CI's never stops it; this check is
what keeps them out of the sources. 0.6.1: 0.6.0's hle_rb_state.c passed long long * for Linux's
LONG64 * (long *), which Steam Deck and CachyOS players' clang refused.

The sources and flags are build_linux.py's (no -w, no RUNTIME_LENIENT; every other warning off, so
that only these show). Syntax only: no objects, no link. What .github/workflows/runtime-compile.yml
runs on Linux, after the runtime's build (deps/linux-toolchain and the packages in place).

Usage: strict_c_check.py [--jobs N]
Exit status: 0 every source passes, 1 one does not (its errors are printed)."""
import os
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import build_linux  # noqa: E402
from toolchain import CFLAGS, CLANG, REPO, RUNTIME  # noqa: E402

STRICT = ["-Wno-everything", "-Werror=incompatible-pointer-types", "-Werror=int-conversion",
          "-Werror=implicit-function-declaration", "-Werror=incompatible-function-pointer-types",
          "-Werror=implicit-int"]


def main():
    jobs = int(sys.argv[sys.argv.index("--jobs") + 1]) if "--jobs" in sys.argv else (os.cpu_count() or 4)
    gen = tempfile.mkdtemp(prefix="strict-gen-")
    header = os.path.join(gen, "overlay_font.h")   # (gpu_overlay.c's: a zero atlas will do for a syntax check)
    sys.path.insert(0, os.path.join(REPO, "tools"))
    from localization import font_layout
    fw, fh, cols, rows, _ = font_layout()
    with open(header, "w", newline="\n") as f:
        f.write("static const unsigned char overlay_font[%d] = {0};\n" % (fw * fh * cols * rows))
    includes = [gen if x == build_linux.GEN else x for x in build_linux.RUNTIME_INCLUDES]
    defines = [d for d in build_linux.RUNTIME_DEFINES if d not in build_linux.RUNTIME_LENIENT]
    base = [f for f in CFLAGS if f != "-w"]
    sources = build_linux.runtime_sources() + [os.path.join(RUNTIME, "cpu_check.c")]

    def one(src):
        lang = ["-x", "c++", "-std=gnu++20", "-fexceptions"] if src.endswith((".cpp", ".cc")) else []
        r = subprocess.run([CLANG, "-fsyntax-only", *base, *lang, *includes, *defines, *STRICT, src],
                           capture_output=True, text=True)
        return src, r.returncode, r.stdout + r.stderr

    failed = 0
    with ThreadPoolExecutor(jobs) as pool:
        for src, code, out in pool.map(one, sources):
            if code:
                failed += 1
                print(f"FAILED {os.path.relpath(src, REPO)}:\n{out.strip()}\n")
    print(f"{len(sources) - failed} of {len(sources)} runtime sources pass the strict check ({os.path.basename(CLANG)})")
    return failed == 0


if __name__ == "__main__":
    sys.exit(0 if main() else 1)
