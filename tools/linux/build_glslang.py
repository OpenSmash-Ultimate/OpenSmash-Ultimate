#!/usr/bin/env python3
"""Build libssbu_glslang.so (HLSL -> SPIR-V, the Vulkan back end's shader translator on Linux).

Usage: build_glslang.py [<folder>]   (default: build-linux/lib)

The Linux half of tools/glslang_lib.py: the same shim (tools/glslang_shim.c, unchanged; glslang/windows.h
here gives it the little it takes from Windows) with the same glslang, Khronos' 16.6.0 release, so both
systems make the same SPIR-V and name its cache files alike. The release's static libraries (glslang and
SPIRV-Tools), which install-opensmash.sh puts in deps/linux-toolchain/glslang, go into the library; its
own functions are the only ones it shows, so it cannot be mixed up with a graphics driver's copy of
SPIRV-Tools. The program loads it from lib/ beside it when the Vulkan back end starts (runtime/gpu_spirv.c).

build_linux.py runs this at each build. Without the release, or when it does not link, that is said and the
build goes on: the Vulkan back end then translates with vkd3d-shader, which is in the program."""
import hashlib
import os
import sys

from toolchain import CLANG, REPO, TARGET, TOOLCHAIN, run

DIR = os.path.join(TOOLCHAIN, "glslang")
INCLUDE = os.path.join(DIR, "include")
LIBS = [os.path.join(DIR, "lib", n) for n in ("libglslang.a", "libglslang-default-resource-limits.a", "libSPIRV-Tools-opt.a",
                                              "libSPIRV-Tools.a")]
SHIM = os.path.join(REPO, "tools", "glslang_shim.c")
COMPAT = os.path.join(REPO, "tools", "linux", "glslang")
SOURCES = (SHIM, os.path.join(COMPAT, "windows.h"), os.path.join(REPO, "runtime", "gpu_spirv.h"))
SO = "libssbu_glslang.so"


def have():
    """Khronos' release is unpacked (tools/linux/install_linux.py PARTS)."""
    return all(os.path.isfile(p) for p in LIBS) and os.path.isfile(os.path.join(INCLUDE, "glslang", "Include", "glslang_c_interface.h"))


def command(so):
    return [CLANG, *TARGET, "-shared", "-fPIC", "-O2", "-w", "-fvisibility=hidden", "-I", COMPAT, "-I", INCLUDE, SHIM, *LIBS, "-o", so,
            "-fuse-ld=lld", "-lstdc++", "-lm", "-lpthread", "-Wl,--exclude-libs,ALL", "-Wl,-z,defs", "-Wl,-z,noexecstack", "-Wl,-s"]


def key():
    """What the library is made from: the command, the sources, and the release's libraries (their sizes and dates)."""
    h = hashlib.sha256("\0".join(command(SO)).encode())
    for p in SOURCES:
        with open(p, "rb") as f:
            h.update(f.read())
    for p in LIBS:
        st = os.stat(p)
        h.update(f"{st.st_size} {st.st_mtime_ns}".encode())
    return h.hexdigest()


def build(folder, log=print):
    """<folder>/libssbu_glslang.so, made again when what it is made from changed (key, kept beside it). False (said) when
    it could not be made: an old one stays only if it is this source's."""
    so = os.path.join(folder, SO)
    stamp = so[:-3] + ".key"
    if not have():
        for p in (so, stamp):   # (one from another source: its SPIR-V may not be what the program expects)
            if os.path.exists(p):
                os.remove(p)
        log(f"glslang is not in {DIR}: the Vulkan renderer will translate its shaders with vkd3d-shader (install-opensmash.sh downloads it)")
        return False
    want = key()
    try:
        with open(stamp) as f:
            if f.read().strip() == want and os.path.isfile(so):
                return True
    except OSError:
        pass
    os.makedirs(folder, exist_ok=True)
    new = so + ".new"
    code, out = run(command(new))
    if code:
        for p in (new, so, stamp):
            if os.path.exists(p):
                os.remove(p)
        log(f"{SO} could not be built: the Vulkan renderer will translate its shaders with vkd3d-shader.\n{out[-2000:]}")
        return False
    os.replace(new, so)   # (put in its place whole: a running game keeps the one it loaded)
    with open(stamp, "w") as f:
        f.write(want + "\n")
    log(f"{SO}: {so} ({os.path.getsize(so) / 1048576:.1f} MB)")
    return True


if __name__ == "__main__":
    sys.exit(0 if build(sys.argv[1] if len(sys.argv) > 1 else os.path.join(REPO, "build-linux", "lib")) else 1)
