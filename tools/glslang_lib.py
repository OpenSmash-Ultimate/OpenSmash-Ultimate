#!/usr/bin/env python3
"""glslang for the Windows build: the Vulkan back end's shader translator without vkd3d-shader
(docs/TECHNICAL.md, "A second back end: Vulkan"; runtime/gpu_spirv.c's spirv_from_hlsl).

Usage:
  glslang_lib.py [--zip FILE] [--out DLL]   fetch glslang if missing, build the DLL (beside build\\ssbu.exe)
  glslang_lib.py --status                   say what is there

Khronos' Windows release of glslang 16.6.0 (headers and static libraries, SPIRV-Tools with them),
pinned by its SHA-256, is unpacked into deps/glslang (SSBU_GLSLANG_DIR names another folder; --zip
or SSBU_GLSLANG_ZIP a copy of the archive already on this PC, checked the same way). Its libraries
are built against the DLL C runtime (/MD), the program against the static one, so they go into a
library of their own, ssbu_glslang.dll (tools/glslang_shim.c: two C functions), linked with clang-cl
and put beside the program, which loads it when the Vulkan back end starts. It needs the Visual C++
runtime (vcruntime140.dll, msvcp140.dll: on nearly every PC, graphics drivers install it); without
it, or without the DLL, Vulkan says it has no shader translator and Direct3D 11 draws.

tools/build_game.py runs this after the program is built (a failure is said and is not fatal);
recomp.py's link makes the DLL again when deps/glslang is there. glslang is BSD-3-Clause with
parts under other permissive licences, SPIRV-Tools Apache-2.0 (NOTICE.md).
"""
import argparse
import hashlib
import os
import subprocess
import sys
import tempfile
import zipfile

TOOLS = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, TOOLS)
import patient  # noqa: E402
ROOT = os.path.dirname(TOOLS)
DIR = os.environ.get("SSBU_GLSLANG_DIR") or os.path.join(ROOT, "deps", "glslang")
VERSION = "16.6.0"
ASSET = f"glslang-{VERSION}-windows-x86_64-release.zip"
URL = f"https://github.com/KhronosGroup/glslang/releases/download/{VERSION}/{ASSET}"
SHA256 = "82bf434e69b9bb4829de7e2b4bc2c5e7a7861e53d66cf75e5cc70f5f694a8d9b"
INCLUDE = os.path.join(DIR, "include")
LIBDIR = os.path.join(DIR, "lib")
LIBS = ("glslang.lib", "glslang-default-resource-limits.lib", "SPIRV-Tools-opt.lib", "SPIRV-Tools.lib")
SHIM = os.path.join(TOOLS, "glslang_shim.c")
STL_FALLBACK = os.path.join(TOOLS, "glslang_stl_fallback.c")
STL_MISSING = "__std_find_first_of_trivial_pos_"
HEADERS = [os.path.join(ROOT, "runtime", "gpu_spirv.h"), os.path.join(TOOLS, "spirv_simplify.h"),
           os.path.join(TOOLS, "hlsl_spirv.h")]
DLL_NAME = "ssbu_glslang.dll"
# what the DLL links of the C runtime besides the static libraries the program uses (deps\msvc keeps
# them since tools/msvc_deps.py's VC_LIBS names them; Visual Studio always has them)
DLL_CRT = ("msvcrt.lib", "msvcprt.lib", "vcruntime.lib", "ucrt.lib")


def have():
    """glslang's release is unpacked (what the DLL is built from)."""
    return os.path.isfile(os.path.join(LIBDIR, "glslang.lib")) and \
        os.path.isfile(os.path.join(INCLUDE, "glslang", "Include", "glslang_c_interface.h"))


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def drop(kept):
    """The archive this tool downloaded, unpacked and never read again (30 MB)."""
    try:
        os.remove(kept)
        os.rmdir(os.path.dirname(kept))
    except OSError:
        pass


def fetch(zip_path=None, log=print):
    """deps/glslang from the release archive: zip_path (or SSBU_GLSLANG_ZIP) if given, else downloaded
    from GitHub; either checked against SHA256. Nothing is done when it is there already."""
    kept = os.path.join(DIR, "downloads", ASSET)
    if have():
        drop(kept)   # (left by an install before 0.6.4)
        return True
    archive = zip_path or os.environ.get("SSBU_GLSLANG_ZIP") or kept
    if not os.path.isfile(archive):
        if zip_path:
            raise SystemExit(f"{archive}: no such file")
        sys.path.insert(0, os.path.join(TOOLS, "linux"))
        import install_linux as il   # (its download(): shown as it comes, checked by SHA-256)
        try:
            il.download(URL, archive, f"glslang {VERSION} from GitHub", SHA256)
        except il.Stop as e:
            raise SystemExit(str(e))
    got = sha256(archive)
    if got != SHA256:
        raise SystemExit(f"{archive} is not glslang {VERSION}'s release (SHA-256 {got}, expected {SHA256})")
    tmp = DIR + ".partial"
    with zipfile.ZipFile(archive) as z:
        for m in z.infolist():
            parts = m.filename.replace("\\", "/").split("/")
            if m.is_dir() or parts[0] not in ("include", "lib") or ".." in parts:
                continue   # (the headers and the libraries; not glslang.exe)
            dest = os.path.join(tmp, *parts)
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            with z.open(m) as src, open(dest, "wb") as out:
                out.write(src.read())
    os.makedirs(DIR, exist_ok=True)
    for sub in ("include", "lib"):
        patient.rmtree(os.path.join(DIR, sub), log)
        patient.replace(os.path.join(tmp, sub), os.path.join(DIR, sub), "putting glslang's " + sub + " in place", log)
    os.rmdir(tmp)
    drop(kept)
    log(f"  glslang {VERSION}: {os.path.relpath(DIR, ROOT)}")
    return True


def dll_current(dll):
    if not os.path.isfile(dll):
        return False
    t = os.path.getmtime(dll)
    return all(os.path.getmtime(p) < t for p in [SHIM, STL_FALLBACK, *HEADERS, *(os.path.join(LIBDIR, n) for n in LIBS)])


def build(dll, log=print):
    """ssbu_glslang.dll at `dll` (made again when the shim, the binding map or glslang changed)."""
    if dll_current(dll):
        return True
    import cc
    os.makedirs(os.path.dirname(os.path.abspath(dll)), exist_ok=True)
    obj_dir = os.path.join(os.path.dirname(os.path.abspath(dll)), "glslang_obj")
    os.makedirs(obj_dir, exist_ok=True)
    flags = ["/nologo", "/MD", "/O2", "/LD", "-w", *cc.LINK_FLAGS,   # (LINK_FLAGS: lld, and deps\msvc's root)
             "/I", INCLUDE, "/Fo" + obj_dir + os.sep]
    new = dll[:-4] + ".new.dll"   # (made beside it, then put in its place: a failed link leaves the old one)
    cmd = [cc.CLANG, *flags, SHIM, "/Fe" + new, "/link", *cc.LINK_OPTIONS, "/LIBPATH:" + LIBDIR, *LIBS]
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode and any(n in (r.stdout + r.stderr) for n in DLL_CRT):
        # (a deps\msvc set up before the DLL C runtime's libraries were kept: fetch them, then link again)
        try:
            import msvc_deps
            if msvc_deps.repair_crt_libs(log):
                r = subprocess.run(cmd, capture_output=True, text=True)
        except Exception as e:
            log(f"  (the DLL C runtime's libraries could not be fetched: {e})")
    if r.returncode and STL_MISSING in r.stdout + r.stderr:
        cmd.insert(cmd.index(SHIM) + 1, STL_FALLBACK)
        r = subprocess.run(cmd, capture_output=True, text=True)
    if not r.returncode and os.path.isfile(new):
        try:
            os.replace(new, dll)
        except OSError:   # (a running game holds it open: renamed aside, which Windows allows, then replaced)
            old = dll + ".old"
            try:
                if os.path.isfile(old):
                    os.remove(old)
                if os.path.isfile(dll):
                    os.replace(dll, old)
                patient.replace(new, dll, log=log)   # (the new one can be held too)
            except OSError as e:
                log(f"  {DLL_NAME} could not be replaced ({e}): the old one stays")
                return False
    if r.returncode or not os.path.isfile(dll):
        text = (r.stdout + r.stderr)[-2000:]
        hint = ""
        if any(n in text for n in DLL_CRT):
            hint = ("\n(the DLL C runtime's libraries are missing: deps\\msvc from before they were kept, and fetching them "
                    "did not work either. Run python tools\\msvc_deps.py install, or build with Visual Studio's Build Tools.)")
        log(f"  ssbu_glslang.dll could not be built: Vulkan will have no shader translator.\n{text}{hint}")
        return False
    for leftover in (new[:-4] + ".lib", new[:-4] + ".exp", dll + ".old"):
        try:
            if os.path.isfile(leftover):
                os.remove(leftover)
        except OSError:
            pass
    log(f"  {DLL_NAME}: {os.path.relpath(dll, ROOT) if dll.startswith(ROOT) else dll}")
    return True


def prebuilt_key():
    """What a prebuilt DLL must have been made from: glslang's version, the shim, the binding map, spirv_simplify.h and hlsl_spirv.h."""
    h = hashlib.sha256(VERSION.encode())
    for p in (SHIM, *HEADERS):
        with open(p, "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n"))
    return h.hexdigest()[:12]


def prebuilt_tag():
    return f"glslang-{VERSION}-{prebuilt_key()}"


def fetch_prebuilt(dll, get=None, log=print):
    """ssbu_glslang.dll from OpenSmash-Ultimate's release prebuilt_tag() (.github/workflows/glslang-release.yml),
    checked against its SHA256SUMS; a stamp beside it (ssbu_glslang.key) says which. True when it is there."""
    import runtime_fetch
    get = get or runtime_fetch.download
    stamp = dll[:-4] + ".key"
    key = prebuilt_key()
    try:
        with open(stamp, encoding="ascii") as f:
            if f.read().strip() == key and os.path.isfile(dll):
                return True
    except OSError:
        pass
    tag = prebuilt_tag()
    url = runtime_fetch.URL
    want = runtime_fetch.sums(get(url.format(tag=tag, name="SHA256SUMS")).decode("utf-8", "replace"))
    if DLL_NAME not in want:
        raise runtime_fetch.Error(f"the release {tag} has no {DLL_NAME}")
    data = get(url.format(tag=tag, name=DLL_NAME))
    if hashlib.sha256(data).hexdigest() != want[DLL_NAME]:
        raise runtime_fetch.Error(f"{DLL_NAME} of {tag} does not match its SHA-256")
    os.makedirs(os.path.dirname(os.path.abspath(dll)), exist_ok=True)
    new = dll + ".part"
    with open(new, "wb") as f:
        f.write(data)
    try:
        os.replace(new, dll)
    except OSError:   # (a running game holds it open: renamed aside, which Windows allows)
        old = dll + ".old"
        if os.path.isfile(old):
            os.remove(old)
        if os.path.isfile(dll):
            os.replace(dll, old)
        patient.replace(new, dll, log=log)
    with open(stamp, "w", encoding="ascii") as f:
        f.write(key)
    log(f"  {DLL_NAME}: the prebuilt one of {tag}")
    return True


def ensure(dll, zip_path=None, log=print, get=None):
    """For tools/build_game.py: the prebuilt DLL of this source (no compiler needed), else fetch() and build();
    False (said) when both fail."""
    try:
        if fetch_prebuilt(dll, get=get, log=log):
            return True
    except Exception as e:   # (offline, or no release for this source yet: built here instead)
        log(f"  (no prebuilt {DLL_NAME}: {e}; building it here)")
    try:
        fetch(zip_path, log)
        return build(dll, log)
    except (SystemExit, Exception) as e:   # (never fatal to the game's build: Direct3D 11 draws without it)
        log(f"  glslang could not be set up ({e}): Vulkan will have no shader translator, so Direct3D 11 draws. "
            "Run python tools\\glslang_lib.py to see why.")
        return False


def published(get=None, log=print):
    """For a release (.github/workflows/release.yml; by hand before the tag): whether players can download the library of
    this source. 0.6.4-rc.5 went out without it, and every setup built it on the player's own PC."""
    tag = prebuilt_tag()
    try:
        with tempfile.TemporaryDirectory() as d:
            fetch_prebuilt(os.path.join(d, DLL_NAME), get=get, log=lambda *_: None)
    except Exception as e:
        log(f"{tag}: {DLL_NAME} cannot be downloaded ({e}). Start the workflow \"glslang release\" on this commit's branch "
            "or tag, and go on when it is done.")
        return False
    log(f"{tag}: {DLL_NAME} is out, and its SHA-256 is right")
    return True


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[1])
    ap.add_argument("--zip", help="a copy of " + ASSET + " already on this PC")
    ap.add_argument("--out", default=os.path.join(ROOT, "build", DLL_NAME), help="the DLL to make")
    ap.add_argument("--status", action="store_true")
    ap.add_argument("--key", action="store_true", help="the prebuilt release's tag for this source")
    ap.add_argument("--published", action="store_true", help="fails when the prebuilt release for this source is not out")
    a = ap.parse_args()
    if a.key:
        print(prebuilt_tag())
        return 0
    if a.published:
        return 0 if published() else 1
    if a.status:
        print(f"glslang {VERSION} in {DIR}: {'there' if have() else 'missing'}")
        print(f"{a.out}: {'current' if have() and dll_current(a.out) else 'missing or stale'}")
        return 0
    fetch(a.zip)
    return 0 if build(a.out) else 1


if __name__ == "__main__":
    sys.exit(main())
