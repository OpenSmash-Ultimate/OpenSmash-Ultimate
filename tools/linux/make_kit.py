#!/usr/bin/env python3
"""Make the Linux build kit: what the build needs besides OpenSmash, for systems whose packages can't be added to (the ones
that come as an image: Bazzite, Silverblue, SteamOS). install_linux.py unpacks it into deps/linux-kit; tools/linux/kit.py
says when it is used. It is made once, by us, not on a player's PC:

  make_kit.py <work folder> <kit.tar.xz>      (needs ar, make, pkg-config, wayland-scanner, bison, flex and xz, and 2 GB)

In it (KIT.txt names each part's version, licence and source, from kit_parts.json):
  llvm/       clang, ld.lld, llvm-ar and llvm-nm: kernel.org's slim LLVM without the rest of its tools, and the two
              libraries it loads that a system could lack (zlib, zstd)
  sysroot/    glibc 2.35's, the kernel's and GCC 12's headers and what a program is linked with (Ubuntu 22.04's packages):
              the game made with it runs on glibc 2.35 and newer. SDL2, made here from its source against them; it loads
              the desktop's libraries as it starts, so it needs none to be there
  vkd3d-gen/  vkd3d's parsers, already made with bison and flex
libopus and libvpx are not in it: the build makes them from third_party/ (tools/codec_libs.py)."""
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import install_linux  # noqa: E402  (PARTS: vkd3d's source)
import kit  # noqa: E402

TRIPLE = "x86_64-linux-gnu"
TOOLS = ("clang", "ld.lld", "llvm-ar", "llvm-nm")
with open(os.path.join(HERE, "kit_parts.json"), encoding="utf-8") as f:
    P = json.load(f)
# of GCC's and glibc's packages, only what a link of the game takes
GCC_FILES = ("crtbegin.o", "crtbeginS.o", "crtbeginT.o", "crtend.o", "crtendS.o", "libgcc.a", "libgcc_eh.a", "libgcc_s.so",
             "libstdc++.so")
LIBC_FILES = ("crt1.o", "crti.o", "crtn.o", "Scrt1.o", "libc.so", "libc_nonshared.a", "libm.so", "libpthread.a", "libdl.a",
              "librt.a", "libutil.a")
# what others wrote of SDL2's source and is in the library made of it (LICENSE.txt is SDL2's own)
SDL2_PARTS = ("src/video/yuv2rgb/LICENSE", "src/hidapi/LICENSE-bsd.txt", "src/events/imKStoUCS.c", "src/video/x11/edid-parse.c",
              "src/video/x11/SDL_x11opengl.c", "src/render/software/SDL_rotate.c", "src/stdlib/SDL_qsort.c", "src/libm/e_fmod.c",
              "src/core/linux/SDL_evdev_capabilities.c", "src/core/linux/SDL_sandbox.c", "src/joystick/controller_type.c",
              "src/joystick/hidapi/SDL_hidapi_steamdeck.c", "src/joystick/hidapi/steam/controller_constants.h",
              "src/joystick/hidapi/steam/controller_structs.h", "src/video/khronos/vulkan/vk_icd.h",
              "src/video/khronos/EGL/eglplatform.h", "wayland-protocols/")


def fetch(work, url, sha):
    to = os.path.join(work, "downloads", os.path.basename(url))
    if not (os.path.isfile(to) and kit.digest(to) == sha):
        os.makedirs(os.path.dirname(to), exist_ok=True)
        with urllib.request.urlopen(url, timeout=120) as r, open(to, "wb") as f:
            shutil.copyfileobj(r, f)
        if kit.digest(to) != sha:
            sys.exit(f"{url}: not the file expected (SHA-256 {kit.digest(to)})")
    return to


def run(cmd, **kw):
    r = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, **kw)
    if r.returncode:
        sys.exit(" ".join(cmd) + "\n" + r.stdout[-4000:])
    return r.stdout


def fresh(path):
    shutil.rmtree(path, ignore_errors=True)
    os.makedirs(path)
    return path


def undeb(deb, to):
    """A package's files into `to`, its links made relative (a sysroot is not at /)."""
    tmp = fresh(to + ".deb")
    run(["ar", "x", os.path.abspath(deb)], cwd=tmp)
    data = next(n for n in os.listdir(tmp) if n.startswith("data.tar"))
    run(["tar", "xf", os.path.join(tmp, data), "-C", to])
    shutil.rmtree(tmp)
    for folder, dirs, files in os.walk(to):
        for n in dirs + files:
            p = os.path.join(folder, n)
            if os.path.islink(p) and os.readlink(p).startswith("/"):
                target = to + os.readlink(p)
                os.remove(p)
                os.symlink(os.path.relpath(target, folder), p)


def make_llvm(work, out):
    top = f"llvm-{P['llvm']['version']}-x86_64/"
    with tarfile.open(fetch(work, P["llvm"]["url"], P["llvm"]["sha256"])) as t:
        members = [m for m in t if m.name.startswith(top + "lib/clang/") and "/include/" in m.name
                   or m.name[len(top):] in ("bin/llvm", *("bin/" + n for n in TOOLS), "bin/lld")]
        for m in members:
            m.name = m.name[len(top):]
        t.extractall(out, members=members, filter="data")
    run([os.path.join(out, "bin", "clang"), "--version"])


def trim(root):
    """The sysroot without what no build of the game reads."""
    usr = os.path.join(root, "usr")
    for d in ("share", "bin", "sbin", "lib64", "libexec"):
        shutil.rmtree(os.path.join(usr, d), ignore_errors=True)
    for d in ("etc", "var", "sbin", "bin"):
        shutil.rmtree(os.path.join(root, d), ignore_errors=True)
    libs = os.path.join(usr, "lib", TRIPLE)
    for n in os.listdir(libs):
        p = os.path.join(libs, n)
        if n not in LIBC_FILES and not n.startswith("libstdc++.so.6"):
            shutil.rmtree(p) if os.path.isdir(p) and not os.path.islink(p) else os.remove(p)
    gcc = os.path.join(usr, "lib", "gcc", TRIPLE, "12")
    for n in os.listdir(gcc):
        p = os.path.join(gcc, n)
        if n not in GCC_FILES and n != "include":
            shutil.rmtree(p) if os.path.isdir(p) and not os.path.islink(p) else os.remove(p)
    for d in ("audit", "gconv", "bfd-plugins"):
        shutil.rmtree(os.path.join(usr, "lib", d), ignore_errors=True)
    lib = os.path.join(root, "lib", TRIPLE)
    for n in os.listdir(lib):
        if not n.startswith(("libc.so", "libm.so", "libmvec.so", "ld-linux", "libgcc_s", "libpthread.so", "libdl.so", "librt.so")):
            p = os.path.join(lib, n)
            shutil.rmtree(p) if os.path.isdir(p) and not os.path.islink(p) else os.remove(p)
    # (links left pointing at what went)
    for folder, dirs, files in os.walk(root):
        for n in dirs + files:
            p = os.path.join(folder, n)
            if os.path.islink(p) and not os.path.exists(p):
                os.remove(p)


def make_sdl2(work, clang, full, out):
    """SDL2 compiled against `full` (the sysroot before it is trimmed, with the desktop's headers); into the sysroot `out`."""
    src = fresh(os.path.join(work, "sdl2"))
    run(["tar", "xzf", fetch(work, P["sdl2"]["url"], P["sdl2"]["sha256"]), "-C", src, "--strip-components=1"])
    pc = os.path.join(full, "usr", "lib", TRIPLE, "pkgconfig")
    env = {k: v for k, v in os.environ.items() if not k.startswith(("SSBU_", "PKG_CONFIG", "CFLAGS", "LDFLAGS"))}
    env.update(CC=f"{clang} --target={TRIPLE} --sysroot={full}", CXX=f"{clang}++ --target={TRIPLE} --sysroot={full}",
               CFLAGS="-O2 -msse3 -ffile-prefix-map=" + work + "=.", LDFLAGS="-fuse-ld=lld -Wl,--build-id=none", PKG_CONFIG_SYSROOT_DIR=full,
               PKG_CONFIG_LIBDIR=pc + ":" + os.path.join(full, "usr", "share", "pkgconfig"),
               LC_ALL="C")
    scanner = os.path.join(full, "usr", "bin", "wayland-scanner")   # (where wayland's .pc file says it is: this PC's)
    os.makedirs(os.path.dirname(scanner), exist_ok=True)
    os.symlink(shutil.which("wayland-scanner") or sys.exit("wayland-scanner is needed"), scanner)
    log = run(["./configure", "--host=" + TRIPLE, "--build=" + TRIPLE, "--prefix=/usr", "--libdir=/usr/lib/" + TRIPLE, "--disable-static",
               "--enable-shared", "--disable-rpath", "--disable-sndio", "--disable-esd", "--disable-arts", "--disable-nas",
               "--disable-jack", "--disable-fcitx", "--disable-ibus", "--disable-ime", "--x-includes=" + full + "/usr/include",
               "--x-libraries=" + full + "/usr/lib/" + TRIPLE], cwd=src, env=env)
    with open(os.path.join(work, "sdl2-configure.txt"), "w") as f:
        f.write(log)
    run(["make", "-j4"], cwd=src, env=env)
    stage = fresh(os.path.join(work, "sdl2-out"))
    run(["make", "install", "DESTDIR=" + stage], cwd=src, env=env)
    real = os.path.realpath(os.path.join(stage, "usr", "lib", TRIPLE, "libSDL2-2.0.so.0"))
    to = os.path.join(out, "usr", "lib", TRIPLE, "libSDL2-2.0.so.0")
    shutil.copy2(real, to)
    run(["strip", "--strip-unneeded", to])
    shutil.copytree(os.path.join(stage, "usr", "include", "SDL2"), os.path.join(out, "usr", "include", "SDL2"))
    shutil.copy2(os.path.join(src, "LICENSE.txt"), os.path.join(os.path.dirname(out), "licences", "SDL2.txt"))


def sdl2_parts(read, names):
    """The notices of SDL2_PARTS, one after the other: a licence file whole, of a source file the comments at its top that
    name an author, of a protocol its <copyright>."""
    text = [b"Parts of SDL2's source with a notice of their own, each under the name of its file there.\n"]
    for n in sorted(n for n in names if n in SDL2_PARTS or n.startswith("wayland-protocols/") and n.endswith(".xml")):
        data = read(n).replace(b"\r\n", b"\n")
        if n.endswith(".xml"):
            found = re.findall(rb"<copyright>(.*?)</copyright>", data, re.S)
        elif n.endswith((".c", ".h")):
            found = [c for c in re.findall(rb"/\*(.*?)\*/", data[:8000], re.S) if re.search(rb"copyright", c, re.I)]
        else:
            found = [data]
        if not found:
            sys.exit(f"SDL2's {n}: no notice found")
        text += [b"\n======== " + n.encode() + b" ========\n"] + [c.strip(b"\n") + b"\n" for c in found]
    return b"".join(text)


def more_licences(work, licences):
    """The texts the packages do not carry: the kernel headers' exception, vkd3d's own files, SDL2's parts."""
    shutil.copy2(fetch(work, P["syscall_note"]["url"], P["syscall_note"]["sha256"]), os.path.join(licences, "Linux-syscall-note.txt"))
    part = next(p for p in install_linux.PARTS if p[4].startswith("src/vkd3d-"))
    with tarfile.open(fetch(work, part[1], part[2])) as t:
        for name in ("AUTHORS", "COPYING", "LICENSE"):
            with open(os.path.join(licences, f"vkd3d-{name}.txt"), "wb") as f:
                f.write(t.extractfile(part[5] + name).read())
    with tarfile.open(fetch(work, P["sdl2"]["url"], P["sdl2"]["sha256"])) as t:
        files = {m.name.split("/", 1)[1]: m for m in t if m.isfile()}
        with open(os.path.join(licences, "SDL2-parts.txt"), "wb") as f:
            f.write(sdl2_parts(lambda n: t.extractfile(files[n]).read(), files))


def make_parsers(work, out):
    part = next(p for p in install_linux.PARTS if p[4].startswith("src/vkd3d-"))
    src = os.path.join(work, "vkd3d")
    install_linux.extract_part(fetch(work, part[1], part[2]), src, part[5])
    os.makedirs(out)
    for name in ("hlsl", "preproc"):   # (as build_vkd3d.py's generate)
        grammar = os.path.join(src, "libs", "vkd3d-shader", name)
        run(["bison", "-l", "-d", "-o", name + ".tab.c", grammar + ".y"], cwd=out)
        run(["flex", "-L", "-o", os.path.join(os.path.abspath(out), name + ".yy.c"), "libs/vkd3d-shader/" + name + ".l"],
            cwd=src)   # (its first line keeps the grammar's path as given: not this PC's folder)
    with open(os.path.join(out, "vkd3d.txt"), "w") as f:
        f.write(os.path.basename(part[4]) + "\n")   # (the version they are of)


def notes(out, licences):
    deb = lambda p: P["ubuntu"] + p["file"]   # noqa: E731
    lines = [f"OpenSmash's Linux build kit, version {kit.VERSION}: made by tools/linux/make_kit.py of OpenSmash's source.",
             "Every part is as its makers published it, but for the files left out, and SDL2, compiled from its source as it is.",
             "Licence texts: licences/. Sources: the addresses below. A .dsc is an Ubuntu source package: it names its other files,",
             "which are in the same folder.", ""]
    rows = [("LLVM (clang, lld, llvm-ar, llvm-nm)", P["llvm"]["version"], P["llvm"]["licence"], P["llvm"]["url"], P["llvm"]["source"]),
            ("SDL2", P["sdl2"]["version"], P["sdl2"]["licence"], P["sdl2"]["url"], P["sdl2"]["url"])]
    for p in P["shipped"]:
        folder = p["file"].split("/")[2]   # (Ubuntu's folder letter; the sources of a universe package can be in main)
        dsc = f"pool/main/{folder}/{p['source']}/{p['source']}_{p['version'].split(':')[-1]}.dsc"
        rows.append((p["name"], p["version"], p["licence"], deb(p), P["ubuntu"] + dsc))
    part = next(p for p in install_linux.PARTS if p[4].startswith("src/vkd3d-"))
    rows.append((f"vkd3d's parsers ({part[0]}, made with GNU Bison and flex)", part[0].split()[-1],
                 "LGPL-2.1-or-later; Bison's skeleton GPL-3.0-or-later WITH Bison-exception-2.2; flex's BSD-2-Clause", part[1], part[1]))
    for name, version, licence, url, source in rows:
        lines += [name, f"  version  {version}", f"  licence  {licence}", f"  from     {url}", f"  source   {source}", ""]
    with open(os.path.join(out, "KIT.txt"), "w", newline="\n") as f:
        f.write("\n".join(lines))
    shutil.copytree(licences, os.path.join(out, "licences"), dirs_exist_ok=True)


def pack(out, to):
    """A .tar.xz with nothing in it of the PC or the moment it is made at."""
    def plain(m):
        m.uid = m.gid = 0
        m.uname = m.gname = ""
        m.mtime = 0
        m.mode = 0o755 if m.isdir() or m.mode & 0o111 else 0o644
        return m
    tar = to[:-3] if to.endswith(".xz") else to + ".tar"
    names = sorted(os.path.relpath(os.path.join(d, n), out) for d, dirs, files in os.walk(out)
                   for n in files + [x for x in dirs if os.path.islink(os.path.join(d, x))])
    with tarfile.open(tar, "w") as t:
        for n in names:
            t.add(os.path.join(out, n), "linux-kit/" + n, recursive=False, filter=plain)
    run(["xz", "-f", "-6e", "-T4", "--block-size=33554432", tar])


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    work, to = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    out = fresh(os.path.join(work, "linux-kit"))
    llvm, root, full = os.path.join(out, "llvm"), os.path.join(out, "sysroot"), os.path.join(work, "full")
    licences = fresh(os.path.join(work, "licences"))
    os.makedirs(os.path.join(out, "licences"))
    print("LLVM", flush=True)
    os.makedirs(llvm)
    make_llvm(work, llvm)
    print("Ubuntu's packages", flush=True)
    fresh(full), os.makedirs(root)
    for p in P["shipped"] + P["sdl2_headers"]:
        deb = fetch(work, P["ubuntu"] + p["file"], p["sha256"])
        undeb(deb, full)
        if "licence" in p:
            undeb(deb, root)
            text = os.path.join(root, "usr", "share", "doc", p["name"], "copyright")
            if os.path.isfile(text):   # (a link to another package's when it is the same one)
                shutil.copy2(text, os.path.join(licences, p["name"] + ".txt"))
    os.makedirs(os.path.join(llvm, "lib"), exist_ok=True)
    for name in ("libz.so.1", "libzstd.so.1"):   # (clang looks in ../lib first: its RUNPATH)
        found = next(p for p in (os.path.join(root, d, TRIPLE, name) for d in ("lib", "usr/lib")) if os.path.exists(p))
        shutil.copy2(os.path.realpath(found), os.path.join(llvm, "lib", name))
    with open(os.path.join(licences, "LLVM.txt"), "wb") as f, urllib.request.urlopen(
            f"https://raw.githubusercontent.com/llvm/llvm-project/llvmorg-{P['llvm']['version']}/llvm/LICENSE.TXT", timeout=60) as r:
        f.write(r.read())
    texts = fresh(os.path.join(work, "texts"))   # (the texts the others' name: GCC's packages', and the GPL's and LGPL's own)
    for p in P["licence_texts"]:
        undeb(fetch(work, P["ubuntu"] + p["file"], p["sha256"]), texts)
    shutil.copy2(os.path.join(texts, "usr", "share", "doc", "gcc-12-base", "copyright"), os.path.join(licences, "gcc-12.txt"))
    for name in ("GPL-2", "GPL-3", "LGPL-2.1", "Apache-2.0"):
        shutil.copy2(os.path.join(texts, "usr", "share", "common-licenses", name), os.path.join(licences, name + ".txt"))
    more_licences(work, licences)
    trim(root)
    print("SDL2", flush=True)
    make_sdl2(work, os.path.join(llvm, "bin", "clang"), full, root)
    print("vkd3d's parsers", flush=True)
    make_parsers(work, os.path.join(out, "vkd3d-gen"))
    notes(out, licences)
    with open(os.path.join(out, kit.STAMP), "w") as f:
        f.write(kit.VERSION + "\n")
    print("packing", flush=True)
    pack(out, to)
    print(f"{to}: {os.path.getsize(to) / 1e6:.0f} MB, SHA-256 {kit.digest(to)}")


if __name__ == "__main__":
    main()
