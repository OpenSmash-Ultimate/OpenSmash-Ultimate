#!/usr/bin/env python3
"""OpenSmash on Linux in one go: what install-opensmash.sh runs (the Linux counterpart of
OpenSmash.exe, tools/install_opensmash.ps1).

Usage: bash install-opensmash.sh [--game <dir>] [--keys <dir>] [--firmware <dir> | --no-firmware] [--online-name <name>]
                                   [--jobs N] [--skip-build] [--no-update] [--no-packages] [--yes] [--dry-run]

  1. update     the newest OpenSmash from GitHub: a git checkout of main is pulled; a ZIP
                download gets the files of the newer commit (tools/source_version.txt says which
                commit it is), then this installer starts again as the new version
  2. this PC    x86-64 with SSE4.2 (x86-64-v2; with AVX2 the game is built for AVX2, without it for
                older processors, expected to be slower: tools/isa.py), the memory, the free space
  3. packages   from the distribution, through sudo (apt, dnf, pacman or zypper): clang, lld and
                llvm, bison and flex, SDL2, libopus and libvpx, Vulkan, zenity, Python's venv; and
                the headers the build needs, put back where a package is installed without them
  4. Python     a Python of OpenSmash's own in deps/venv, with requirements.txt and Pillow
  5. parts      DXVK 3.1.1 and its headers, vkd3d 2.1 and SPIRV-Headers, downloaded into
                deps/linux-toolchain (each checked against its SHA-256)
  6. your files the folders with the game, the keys and the firmware (found in yuzu's, its forks'
                and Ryujinx's folders, then asked), and the name other players see online. The
                firmware is optional, for your console's own fonts: without it the game uses the
                open fonts of third_party/fonts_open (no Chinese, Japanese or Korean text)
  7. launchers  OpenSmash in the applications menu (play-ssbu.sh)
  8. build      tools/build_game.py with those folders: the game's program, fonts, data, DLC and
                fighters, then build-linux/ssbu, which compiles the whole game the first time

A step whose result is there already is skipped, so running it again carries on where it stopped.
--yes takes the folders found (or given) without asking; --dry-run says what each step would do.
"""
import argparse
import errno
import glob
import hashlib
import http.client as http_client   # (http is a function here)
import json
import os
import platform
import posixpath
import re
import shlex
import shutil
import subprocess
import sys
import sysconfig
import tarfile
import tempfile
import time
import urllib.error
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, "tools"))   # (isa.py: what the game is compiled for)
import isa  # noqa: E402
sys.path.insert(1, HERE)
import kit  # noqa: E402
REPO_OWNER, REPO_NAME, BRANCH = "OpenSmash-Ultimate", "OpenSmash-Ultimate", "main"
REPO_API = f"https://api.github.com/repos/{REPO_OWNER}/{REPO_NAME}"
SOURCE_VERSION = os.path.join("tools", "source_version.txt")   # "<commit> <date>": GitHub's ZIP fills it in
USER_AGENT = "OpenSmash-installer"
DEPS = os.path.join(ROOT, "deps")
VENV = os.path.join(DEPS, "venv")
TOOLCHAIN = os.path.join(DEPS, "linux-toolchain")
NEED_DISK_GB = 30   # (the C, the objects and the program: 7 GB; the update's data: 4; a game to decrypt first: 17)
# (with "Save disk space", the default: the game's data is read from its own file, nothing is decrypted)
NEED_DISK_IN_PLACE_GB, NEED_DISK_IN_PLACE_SLOW_GB = 14, 20   # (SLOW: clang makes everything, from 6 GB of C)
# An update, the game's data there already: the program again beside the old one, and with clang the C and its objects at most.
# (30 less what is there asked a 7 GB install for 23 GB free at every update: the smaller the install, the more.)
NEED_DISK_READY_GB, NEED_DISK_READY_SLOW_GB = 4, 14
MIN_RAM_GB = 7   # (8 GB machines report a little less)
PY7ZR = "py7zr==1.1.4"   # (the Windows installer's pin)
PYTHON_EXTRA = ["pillow"]   # (the overlay font: tools/linux/make_overlay_font.py)
LAUNCHERS = ["install-opensmash.sh", "install-windowsmash.sh", "play-ssbu.sh", "opensmash-launcher.sh", "tools/linux/askpass.sh",
             "launchers/play-ssbu-offline.sh", "launchers/host-ssbu-netplay.sh", "launchers/join-ssbu-netplay.sh",
             "launchers/unlock-all-fighters.sh", "launchers/prepare-shaders.sh", "tools/linux/rebuild-all.sh"]   # (made runnable: chmod 755)
# The third-party parts of the build (tools/linux/toolchain.py): (what, URL, SHA-256, file, where it goes,
# the archive's folder whose contents go there)
PARTS = [
    ("DXVK 3.1.1", "https://github.com/doitsujin/dxvk/releases/download/v3.1.1/dxvk-native-3.1.1-steamrt-sniper.tar.gz",
     "506fa1ea5bb6ce9a89e11436f7ab5191bc0196e8a577e0cf0b16a45bbc9991b7", "dxvk-native-3.1.1-steamrt-sniper.tar.gz",
     "dxvk-native", ""),
    ("DXVK 3.1.1's headers", "https://codeload.github.com/doitsujin/dxvk/tar.gz/refs/tags/v3.1.1",
     "ef4944134f6c39d0937f265391db2d08bca33cd3a2f0ee9133e1eb55f1cc657c", "dxvk-3.1.1-src.tar.gz",
     "dxvk-headers/include/native", "dxvk-3.1.1/include/native/"),
    ("mingw-directx-headers", "https://codeload.github.com/Joshua-Ashton/mingw-directx-headers/tar.gz/9df86f2341616ef1888ae59919feaa6d4fad693d",
     "9c1b8bbfd2d6c758fac4d93c2808a46bc1eee429fe656b4f21b29e02615aa8aa", "mingw-directx-headers-9df86f2.tar.gz",
     "dxvk-headers/include/native/directx", "mingw-directx-headers-9df86f2341616ef1888ae59919feaa6d4fad693d/"),
    ("vkd3d 2.1", "https://dl.winehq.org/vkd3d/source/vkd3d-2.1.tar.xz",
     "7510146aff2adfb4ae07ab890701a607e5ff7c66e57100cfc9f630ec92eeda6a", "vkd3d-2.1.tar.xz",
     "src/vkd3d-2.1", "vkd3d-2.1/"),
    ("SPIRV-Headers", "https://github.com/KhronosGroup/SPIRV-Headers/archive/refs/tags/vulkan-sdk-1.4.363.0.tar.gz",
     "5b3a0d099f5c7649e29c0938476c462e71d66ad89a0bde42fa1ba3eb476956c9", "SPIRV-Headers-vulkan-sdk-1.4.363.0.tar.gz",
     "src/SPIRV-Headers-vulkan-sdk-1.4.363.0", "SPIRV-Headers-vulkan-sdk-1.4.363.0/"),
]
# What the build and the game need from the distribution, by package manager
PACKAGES = {
    "apt": ["clang", "lld", "llvm", "g++", "bison", "flex", "libsdl2-dev", "libopus-dev", "libvpx-dev", "libvulkan1",
            "mesa-vulkan-drivers", "vulkan-tools", "zenity", "python3-venv", "fontconfig", "fonts-dejavu-core", "libavcodec-dev"],
    "dnf": ["clang", "lld", "llvm", "gcc-c++", "bison", "flex", "SDL2-devel", "opus-devel", "libvpx-devel", "vulkan-loader",
            "mesa-vulkan-drivers", "vulkan-tools", "zenity", "python3", "python3-devel", "fontconfig", "dejavu-sans-mono-fonts"],
    "pacman": ["clang", "lld", "llvm", "gcc", "bison", "flex", "sdl2", "opus", "libvpx", "vulkan-icd-loader",
               "vulkan-tools", "zenity", "python", "fontconfig", "ttf-dejavu", "ffmpeg"],
    "zypper": ["clang", "lld", "llvm", "gcc-c++", "bison", "flex", "SDL2-devel", "libopus-devel", "libvpx-devel",
               "libvulkan1", "vulkan-tools", "zenity", "python3", "fontconfig", "dejavu-fonts"],
}
# Those the build does without (the game needs a Vulkan driver, but which one is the graphics card's; without FFmpeg's
# libavcodec the few H.264 movies stay black: runtime/gpu_h264.c. Not in dnf's and zypper's lists: untested there)
OPTIONAL = {"libvulkan1", "vulkan-loader", "vulkan-icd-loader", "mesa-vulkan-drivers", "vulkan-tools", "zenity",
            "python3-devel",   # (py7zr's parts are compiled where they have no wheel for this Python yet: 3.15)
            "fontconfig", "fonts-dejavu-core", "dejavu-sans-mono-fonts", "ttf-dejavu", "dejavu-fonts",
            "libavcodec-dev", "ffmpeg"}
# Those an update asks no password for when nothing else is missing (0.6.6 put them on the lists of PCs that were set up already)
NOT_ASKED_AGAIN = {"libavcodec-dev", "ffmpeg"}
# In a container (tools/linux/container.sh), also what a desktop has and a container's image has not: the window's and
# the sound's libraries, which SDL and the launcher load as they start. And, where each card has a package of its own,
# the graphics card's Vulkan driver (container_packages; NVIDIA's comes from the system: distrobox --nvidia, Toolbx)
CONTAINER_PACKAGES = {
    "dnf": ["libX11", "libXcursor", "libXext", "libXi", "libXrandr", "libXScrnSaver", "libICE", "libSM", "libxkbcommon",
            "libwayland-client", "libwayland-cursor", "libwayland-egl", "mesa-libGL", "mesa-libEGL", "pulseaudio-libs", "pipewire-libs",
            "alsa-lib", "systemd-libs", "libicu", "openssl-libs", "xdg-utils", "procps-ng"],
    "pacman": ["libx11", "libxcursor", "libxext", "libxi", "libxrandr", "libxss", "libice", "libsm", "libxkbcommon", "wayland",
               "mesa", "libpulse", "libpipewire", "alsa-lib", "icu", "openssl", "xdg-utils", "procps-ng"],
    "apt": ["libx11-6", "libxcursor1", "libxext6", "libxi6", "libxrandr2", "libxss1", "libice6", "libsm6", "libxkbcommon0",
            "libwayland-client0", "libwayland-cursor0", "libwayland-egl1", "libgl1", "libegl1", "libpulse0", "libpipewire-0.3-0",
            "libasound2-plugins", "libicu-dev", "openssl", "xdg-utils", "procps"],
}
PACMAN_VULKAN = {"0x1002": "vulkan-radeon", "0x8086": "vulkan-intel"}
INSTALL = {"apt": ["apt-get", "install", "-y"], "dnf": ["dnf", "install", "-y"],
           "pacman": ["pacman", "-S", "--needed", "--noconfirm"], "zypper": ["zypper", "--non-interactive", "install"],
           "rpm-ostree": ["rpm-ostree", "install", "--idempotent", "--allow-inactive"]}
PACKAGES["rpm-ostree"] = PACKAGES["dnf"]   # (an image-based Fedora: the same packages, layered)
# The headers the build compiles with, from /usr/include, and the package each comes with. A package
# manager can list a package as installed without them: SteamOS, for one, leaves every package's
# headers out of its system image.
INCLUDE = "/usr/include"
HEADERS = {
    "stdio.h": {"apt": "libc6-dev", "dnf": "glibc-devel", "pacman": "glibc", "zypper": "glibc-devel"},
    "linux/userfaultfd.h": {"apt": "linux-libc-dev", "dnf": "kernel-headers", "pacman": "linux-api-headers",
                            "zypper": "linux-glibc-devel"},
    "SDL2/SDL.h": {"apt": "libsdl2-dev", "dnf": "SDL2-devel", "pacman": "sdl2", "zypper": "SDL2-devel"},
    "opus/opus.h": {"apt": "libopus-dev", "dnf": "opus-devel", "pacman": "opus", "zypper": "libopus-devel"},
    "vpx/vpx_decoder.h": {"apt": "libvpx-dev", "dnf": "libvpx-devel", "pacman": "libvpx", "zypper": "libvpx-devel"},
}
REINSTALL = {"apt": ["apt-get", "install", "-y", "--reinstall"], "dnf": ["dnf", "reinstall", "-y"],
             "pacman": ["pacman", "-S", "--noconfirm"], "zypper": ["zypper", "--non-interactive", "install", "--force"]}


class Stop(Exception):
    """A step that cannot go on; the message says why and what to do."""


def step(text):
    print(f"\n{text}", flush=True)


def info(text):
    print(f"  {text}", flush=True)


def would(text):
    info(f"(dry run) would {text}")


# ---- what the steps decide by (tested in tests/test_linux_installer.py) --------------------------
def read_source_version(text):
    """The commit a source_version.txt names, in lower case, or None (a git checkout has the
    $Format placeholder instead)."""
    m = re.search(r"(?<![0-9a-fA-F])([0-9a-fA-F]{40})(?![0-9a-fA-F])", text or "")
    return m.group(1).lower() if m else None


def update_decision(status):
    """What to do, from GitHub's comparison of this copy's commit (the base) with the branch."""
    return {"identical": "current", "ahead": "update", "behind": "newer", "diverged": "diverged"}.get(status, "unknown")


def removed_paths(old, new):
    """The old version's files that the new one no longer has; never a path that could reach
    outside the folder."""
    keep = set(new)
    return [p for p in old if p not in keep and not p.startswith("/") and ".." not in p.split("/") and ":" not in p]


def lobby_line(lines):
    """The line of an online_server.txt the launchers read: (address, code, index), or None."""
    for i, line in enumerate(lines):
        t = line.strip()
        if not t or t.startswith("#"):
            continue
        parts = t.split()
        return parts[0], (parts[1] if len(parts) > 1 else None), i
    return None


def merge_online_server(local, old, new):
    """online_server.txt after an update (as the Windows installer's Merge-OnlineServer). Unchanged by
    you: the new version's. You only added a lobby code to the old version's address: the new
    address with your code. Another address, or "off": yours. No old version to compare with: yours."""
    if not local:
        return new
    l, n = local.replace("\r\n", "\n"), new.replace("\r\n", "\n")
    if l.rstrip() == n.rstrip():
        return new
    if not old:
        return local
    o = old.replace("\r\n", "\n")
    if l.rstrip() == o.rstrip():
        return new
    mine, was = lobby_line(l.split("\n")), lobby_line(o.split("\n"))
    new_lines = n.split("\n")
    now = lobby_line(new_lines)
    if mine and was and now and mine[0] == was[0] and mine[0].lower() != "off":
        if not mine[1]:
            return new
        new_lines[now[2]] = f"{now[0]} {mine[1]}"
        return "\n".join(new_lines)
    return local


def os_release(text):
    """/etc/os-release's fields."""
    out = {}
    for line in text.splitlines():
        key, eq, value = line.partition("=")
        if eq:
            out[key.strip()] = value.strip().strip('"').strip("'")
    return out


def package_manager(fields, have=lambda tool: True, image_based=False):
    """The package manager for this distribution (apt, dnf, pacman or zypper), from os-release's
    ID and ID_LIKE, among those installed (have); None for one it does not know. On an image-based
    system booted by ostree (Fedora Silverblue and Kinoite, and the ones built on them: Bazzite,
    Bluefin, Aurora and others) the system's own folders are read-only: rpm-ostree adds packages."""
    if image_based and have("rpm-ostree"):
        return "rpm-ostree"
    ids = [fields.get("ID", "").lower()] + fields.get("ID_LIKE", "").lower().split()
    by_family = [("apt", {"debian", "ubuntu", "linuxmint", "pop", "elementary", "zorin", "kali", "raspbian"}),
                 ("dnf", {"fedora", "rhel", "centos", "rocky", "almalinux", "nobara", "ultramarine"}),
                 ("pacman", {"arch", "manjaro", "endeavouros", "cachyos", "garuda", "artix"}),
                 ("zypper", {"suse", "opensuse", "opensuse-tumbleweed", "opensuse-leap", "sles"})]
    for name in ids:
        for tool, family in by_family:
            if name in family and have(tool):
                return tool
    return None


def libstdcxx_package(gcc_versions, has_headers):
    """Debian and Ubuntu: clang uses the newest GCC it finds for its C++ library, and that GCC's
    libstdc++-<n>-dev may not be installed (when only its runtime came with something else): the
    package to add, or None."""
    versions = sorted((int(v) for v in gcc_versions if v.isdigit()), reverse=True)
    if versions and not has_headers(versions[0]):
        return f"libstdc++-{versions[0]}-dev"
    return None


def cpu_info(text):
    """(processor name, the build it runs: avx2, x86-64-v2, None below that, "" unknown, what it lacks
    of the next one up) from /proc/cpuinfo (tools/isa.py)."""
    name = next((" ".join(v.split()) for k, _, v in (l.partition(":") for l in text.splitlines()) if k.strip() == "model name"),
                None) or "unknown processor"
    features = isa.cpuinfo_features(text)
    if features is None:
        return name, "", []
    best = isa.best(features)
    return name, best, [] if best == "avx2" else isa.missing("avx2" if best else "x86-64-v2", features)


def mem_total_gb(text):
    m = re.search(r"^MemTotal:\s+(\d+)\s+kB", text, re.M)
    return int(m.group(1)) / (1 << 20) if m else None


def disk_need_gb(need, already):
    """How much free space the build still needs: the full amount, less what it has made already."""
    return max(0.0, need - already)


def build_need_gb(held, ready, tree=None):
    """The free space asked for, of what the folders dump (without its shaders, which no setup's figure counts), build and
    build-linux hold (GB by name). ready: the game's files are set up, only the build is to be done; never more then than a first
    setup would ask."""
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    import occ_build
    import save_disk
    ours = bool(occ_build.mode())
    in_place = NEED_DISK_IN_PLACE_GB if ours else NEED_DISK_IN_PLACE_SLOW_GB
    whole = disk_need_gb(in_place if save_disk.saving(tree or ROOT, write=False) else NEED_DISK_GB, sum(held.values()))
    if not ready:
        return max(NEED_DISK_READY_GB, whole)
    build = held.get("build", 0) + held.get("build-linux", 0)
    again = NEED_DISK_READY_GB if ours else disk_need_gb(NEED_DISK_READY_SLOW_GB, build)
    return max(NEED_DISK_READY_GB, min(again, whole))


def folder_candidates(home, data_home, config_home, flatpak_dirs=()):
    """Where the emulators keep keys, firmware and installed games on Linux, most likely first:
    yuzu and the forks with its layout (in ~/.local/share, or a Flatpak's data folder), Ryujinx
    (~/.config/Ryujinx, or a Flatpak's), ~/.switch for keys. flatpak_dirs: the ~/.var/app folders."""
    keys, firmware, game = [], [], []
    yuzus = []
    for name in ("yuzu", "eden", "sudachi", "citron", "suyu"):
        yuzus.append(os.path.join(data_home, name))
        yuzus += [os.path.join(app, "data", name) for app in flatpak_dirs]
    for d in yuzus:
        keys.append(os.path.join(d, "keys"))
        firmware.append(os.path.join(d, "nand", "system", "Contents", "registered"))
        game.append(os.path.join(d, "nand", "user", "Contents", "registered"))
        game.append(os.path.join(d, "sdmc", "Nintendo", "Contents", "registered"))
    for d in [os.path.join(config_home, "Ryujinx")] + [os.path.join(app, "config", "Ryujinx") for app in flatpak_dirs]:
        keys.append(os.path.join(d, "system"))
        firmware.append(os.path.join(d, "bis", "system", "Contents", "registered"))
        game.append(os.path.join(d, "bis", "user", "Contents", "registered"))
        game.append(os.path.join(d, "sdcard", "Nintendo", "Contents", "registered"))
    keys.append(os.path.join(home, ".switch"))
    return {"keys": keys, "firmware": firmware, "game": game}


def desktop_quote(arg):
    """One argument of a .desktop file's Exec line (the Desktop Entry spec's quoting)."""
    if not re.search(r'[\s"\'\\><~|&;$*?#()`]', arg):
        return arg
    return '"' + re.sub(r'(["`$\\])', r"\\\1", arg) + '"'


def desktop_entry(root):
    """OpenSmash's entry in the applications menu: play-ssbu.sh in a terminal (it shows the log,
    and asks for the online name the first time)."""
    exec_line = " ".join(desktop_quote(a) for a in ("bash", posixpath.join(root, "play-ssbu.sh")))
    return ("[Desktop Entry]\nType=Application\nName=OpenSmash\nGenericName=Super Smash Bros. Ultimate\n"
            "Comment=Super Smash Bros. Ultimate, recompiled from your own copy\n"
            f"Exec={exec_line}\nPath={root}\nIcon={posixpath.join(root, 'media', 'opensmash.ico')}\n"
            "Terminal=true\nCategories=Game;\n")


def launcher_desktop_entry(root):
    """The OpenSmash Launcher's entry in the applications menu (opensmash-launcher.sh: setup, update, Play, settings
    and mods in a window, no terminal); Steam's Add a Non-Steam Game lists it from there."""
    exec_line = " ".join(desktop_quote(a) for a in ("bash", posixpath.join(root, "opensmash-launcher.sh")))
    return ("[Desktop Entry]\nType=Application\nName=OpenSmash Launcher\nGenericName=Super Smash Bros. Ultimate\n"
            "Comment=Set up, update, play and mod OpenSmash (Super Smash Bros. Ultimate, recompiled from your own copy)\n"
            f"Exec={exec_line}\nPath={root}\nIcon={posixpath.join(root, 'media', 'opensmash.ico')}\n"
            "Terminal=false\nCategories=Game;\n")


def write_desktop_entry(path, text):
    """An applications-menu entry, written when it says something else; whether it was written."""
    if read_text(path) == text:
        return False
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    os.chmod(path, 0o755)
    return True


def strip_member(name, prefix):
    """An archive member's path inside the part's folder (prefix: the archive's folder that holds
    the part), or None for a member outside it."""
    while name.startswith("./"):
        name = name[2:]
    if not name.startswith(prefix):
        return None
    rest = name[len(prefix):].strip("/")
    return rest or None


def load_saved_folders(path):
    """The folders build_game.py remembers (dump/build_folders.txt)."""
    saved = {}
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                key, _, value = line.strip().partition("=")
                if key in ("game", "keys", "firmware") and value:
                    saved[key] = value
    except OSError:
        pass
    return saved


def check_keys(folder):
    """(ok, what it says) for a keys folder."""
    if not folder or not os.path.isdir(folder):
        return False, "choose the folder with prod.keys and title.keys"
    if not os.path.isfile(os.path.join(folder, "prod.keys")):
        return False, "there is no prod.keys here"
    if not os.path.isfile(os.path.join(folder, "title.keys")):
        return True, "prod.keys found; no title.keys (needed for games bought from the eShop)"
    return True, "prod.keys and title.keys found"


def nca_count(folder):
    try:
        return sum(1 for f in os.listdir(folder) if f.lower().endswith(".nca"))
    except OSError:
        return 0


def check_firmware(folder):
    """(ok, what it says) for a firmware folder: optional, so none is fine (the open fonts)."""
    if not folder:
        return True, ("optional; without it the game uses the open fonts of third_party/fonts_open: no Chinese, Japanese "
                      "or Korean text")
    if not os.path.isdir(folder):
        return False, "choose the folder with your firmware (a few hundred .nca files)"
    n = nca_count(folder)
    if not n:
        return False, "there are no .nca files here"
    return True, f"{n} .nca files (the game's fonts are taken out of them)"


# ---- step 1: the newest OpenSmash ---------------------------------------------------------------
ASK_LIMIT = 90   # (seconds for one whole answer; urlopen's time-out is for each wait for data)


def http(url, accept="*/*"):
    """(status, body bytes or None, error text or None): a 404 is an answer here, not an error."""
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT, "Accept": accept})
    try:
        end, body = time.monotonic() + ASK_LIMIT, bytearray()
        with urllib.request.urlopen(req, timeout=60) as r:
            while chunk := r.read1(1 << 16):
                body += chunk
                if time.monotonic() > end:
                    return 0, None, f"no whole answer in {ASK_LIMIT} s"
            want = r.headers.get("Content-Length") or ""   # (read1 ends without an error when the line is cut)
            if want.isdigit() and len(body) != int(want):
                return 0, None, f"the answer was cut short ({len(body)} of {want} bytes)"
            return r.status, bytes(body), None
    except urllib.error.HTTPError as e:
        return e.code, None, f"HTTP {e.code}"
    except (urllib.error.URLError, OSError, http_client.HTTPException) as e:
        return 0, None, str(getattr(e, "reason", None) or e or type(e).__name__)


def api(url):
    """GitHub's API: (data, None) or (None, (not found?, error text))."""
    code, body, err = http(url, "application/vnd.github+json")
    if 200 <= code < 300:
        try:
            return json.loads(body), None
        except ValueError:
            return None, (False, "an answer that is not JSON")
    return None, (code == 404, err or f"HTTP {code}")


STALL, TRIES, PAUSE = 60, 3, 3   # (a download: given up for a new connection after so many seconds without a byte; how often)


def download(url, dest, what, sha256=None):
    """A file, shown as it comes; a connection that stands still or ends early is given up for a new one, and that is
    said; with sha256, checked (a mismatch is deleted and stops)."""
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    partial = dest + ".partial"
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    for attempt in range(1, TRIES + 1):
        t0, shown, h = time.time(), 0, hashlib.sha256()
        try:
            with urllib.request.urlopen(req, timeout=STALL) as r, open(partial, "wb") as f:
                total = int(r.headers.get("Content-Length") or 0)
                done = 0
                while chunk := r.read1(1 << 18):   # (what is there: a slow line is shown too)
                    f.write(chunk)
                    h.update(chunk)
                    done += len(chunk)
                    if time.time() - shown > 2:
                        shown = time.time()
                        info(f"{what}: {done / 2**20:.0f}" + (f" of {total / 2**20:.0f}" if total else "") + " MB")
            if total and done != total:   # (read1 ends without an error when the line is cut)
                raise OSError(f"the connection ended early, at {done / 2**20:.0f} of {total / 2**20:.0f} MB")
            break
        except (OSError, http_client.HTTPException) as e:   # (URLError and a time-out are OSErrors)
            why = getattr(e, "reason", None) or e
            if isinstance(why, TimeoutError):
                why = f"nothing came for {STALL} s"
            if isinstance(e, urllib.error.HTTPError):
                why = f"HTTP {e.code}"
            final = isinstance(e, urllib.error.HTTPError) and e.code < 500 and e.code not in (408, 429)
            if final or attempt == TRIES:
                raise Stop(f"Could not download {what} from {url} ({why}). Check the internet "
                           "connection, then run this again.")
            info(f"{what}: {why}; trying again over a new connection ({attempt + 1} of {TRIES})")
            time.sleep(PAUSE)
    if sha256 and h.hexdigest() != sha256:
        os.remove(partial)
        raise Stop(f"The downloaded {what} does not match its SHA-256 ({h.hexdigest()}, expected {sha256}). Run this "
                   "again to download it afresh.")
    os.replace(partial, dest)
    info(f"{what}: {os.path.getsize(dest) / 2**20:.1f} MB in {time.time() - t0:.0f}s")


def local_commit():
    try:
        with open(os.path.join(ROOT, SOURCE_VERSION), encoding="utf-8") as f:
            return read_source_version(f.read())
    except OSError:
        return None


def update_git(dry):
    """A git checkout of main, with no changes of its own: git pull --ff-only. True when it changed."""
    if not shutil.which("git"):
        info("this folder is a git checkout, but git is not installed: not updating")
        return False

    def git(*args):
        return subprocess.run(["git", "-C", ROOT, *args], capture_output=True, text=True).stdout.strip()
    branch, head = git("rev-parse", "--abbrev-ref", "HEAD"), git("rev-parse", "HEAD")
    if branch != BRANCH:
        info(f"this is a git checkout of the branch {branch}, not {BRANCH}: not updating (update it with git)")
        return False
    if git("status", "--porcelain", "--untracked-files=no"):
        info("this git checkout has changes of its own: not updating (update it with git)")
        return False
    remote = (git("ls-remote", "origin", f"refs/heads/{BRANCH}").split() or [""])[0]
    if not remote:
        info("could not reach the git remote: going on with this version")
        return False
    if remote == head:
        info(f"up to date ({head[:7]}, git checkout)")
        return False
    if dry:
        would(f"run git pull --ff-only ({head[:7]} to {remote[:7]})")
        return False
    subprocess.run(["git", "-C", ROOT, "pull", "--ff-only", "origin", BRANCH])
    after = git("rev-parse", "HEAD")
    if after == head:
        info("git pull changed nothing (see above): going on with this version")
        return False
    info(f"updated with git: {head[:7]} to {after[:7]}")
    return True


def write_atomic(path, data):
    """A file replaced whole (a new file renamed over the old): a running script, such as
    install-opensmash.sh itself, keeps reading the old one."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".new"
    with open(tmp, "wb") as f:
        f.write(data)
    if os.path.exists(path):
        shutil.copymode(path, tmp)
    os.replace(tmp, path)


def safe_zip_rel(rel):
    """True when `rel` from an update ZIP stays strictly inside ROOT (no traversal, absolute or Windows paths)."""
    if not rel or "\\" in rel or rel.startswith("/") or "\x00" in rel:
        return False
    parts = rel.split("/")
    if any(p in ("", ".", "..") for p in parts):
        return False
    root = os.path.realpath(ROOT)
    target = os.path.realpath(os.path.join(root, rel))
    try:
        return os.path.commonpath([root, target]) == root and target != root
    except ValueError:
        return False


def update_from_zip(old, new, new_date):
    """This folder's OpenSmash files replaced by those of commit `new` (GitHub's ZIP of it): only
    files whose content changed are written; the old commit's files the new one dropped are removed.
    Nothing else is touched: dump/, build/, save/, deps/ and the settings are not in the ZIP."""
    work = os.path.join(DEPS, "update")
    shutil.rmtree(work, ignore_errors=True)
    zip_path = os.path.join(work, f"OpenSmash-{new}.zip")
    download(f"https://codeload.github.com/{REPO_OWNER}/{REPO_NAME}/zip/{new}", zip_path, f"OpenSmash {new[:7]}")
    with zipfile.ZipFile(zip_path) as z:
        names = [n for n in z.namelist() if not n.endswith("/")]
        tops = {n.split("/", 1)[0] for n in z.namelist()}
        if len(tops) != 1 or f"{next(iter(tops))}/tools/recomp.py" not in names:
            raise Stop("The downloaded OpenSmash does not look complete; nothing was changed. Run this again.")
        top = next(iter(tops)) + "/"
        files = {}
        for n in names:
            rel = n[len(top):]
            if not n.startswith(top) or not safe_zip_rel(rel):
                raise Stop(f"The downloaded OpenSmash has a file with an unsafe path ({n!r}); nothing was changed.")
            if (z.getinfo(n).external_attr >> 16) & 0o170000 == 0o120000:
                raise Stop(f"The downloaded OpenSmash has a link in place of a file ({n!r}); nothing was changed.")
            files[rel] = n
        import launcher_fetch
        said = files.get("tools/release_version.txt")
        if launcher_fetch.older_than_sources(ROOT, z.read(said).decode("utf-8", "replace") if said else None):
            # (0.6.4: an older launcher in this folder asks for its own release's files)
            info(f"OpenSmash {new[:7]} is older than the version in this folder: nothing was changed.")
            info(f"If a launcher asked for this update, it is an older version's: get this version's from "
                 f"https://github.com/{REPO_OWNER}/{REPO_NAME}/releases")
            shutil.rmtree(work, ignore_errors=True)
            return False
        tree, _err = api(f"{REPO_API}/git/trees/{old}?recursive=1")
        removed = []
        if tree and not tree.get("truncated"):
            removed = removed_paths([e["path"] for e in tree["tree"] if e.get("type") == "blob"], files)
        else:
            info("the old version's file list could not be read: files the new version dropped stay")
        _code, old_lobby, _e = http(f"https://raw.githubusercontent.com/{REPO_OWNER}/{REPO_NAME}/{old}/online_server.txt")
        import build_lock   # (its programs would go on with half of the new sources)
        build_lock.wait(ROOT, info)
        changed = 0
        for rel, member in files.items():
            to = os.path.join(ROOT, rel)
            data = z.read(member)
            mode = (z.getinfo(member).external_attr >> 16) & 0o777
            if rel == "online_server.txt" and os.path.isfile(to):
                with open(to, encoding="utf-8", errors="replace", newline="") as f:
                    mine = f.read()
                theirs = data.decode("utf-8", "replace")
                merged = merge_online_server(mine, old_lobby.decode("utf-8", "replace") if old_lobby else None, theirs)
                if merged != theirs:
                    info("online_server.txt: kept your lobby settings")
                if merged != mine:
                    write_atomic(to, merged.encode("utf-8"))
                    changed += 1
                continue
            if os.path.isfile(to):
                with open(to, "rb") as f:
                    if f.read() == data:
                        continue
            write_atomic(to, data)
            if mode & 0o111 or rel.endswith(".sh"):
                os.chmod(to, 0o755)
            changed += 1
    gone = 0
    for rel in removed:
        p = os.path.join(ROOT, rel)
        if os.path.isfile(p):
            os.remove(p)
            gone += 1
    # last: until this is written, a stopped update is simply done again next time
    write_atomic(os.path.join(ROOT, SOURCE_VERSION), f"{new} {new_date}\n".encode())
    shutil.rmtree(work, ignore_errors=True)
    info(f"updated: {changed} file(s) replaced, {gone} removed; your game files, settings, save and builds are as they were")
    return True


def update_ref(env=None, root=None):
    """(ref, problem): what an update brings this copy to. The latest release's tag (GitHub's releases/latest), as the
    Windows installer and the launchers do (issue #329): before, the Linux and macOS updates always took main, so on
    0.5.5's first day two Linux copies got main's e436d79 (a commit after the release) and the launcher called the game
    "not updated" (stale_game C8A6C9FA). OPENSMASH_UPDATE_COMMIT (40 hex, the launcher's release commit) first; main
    when the channel says so (OPENSMASH_UPDATE_CHANNEL=main, or "main" in tools/update_channel.txt) or there is no
    release yet; (None, why) when GitHub does not say - never main then. SSBU_LINUX_UPDATE_RELEASE=0: main, as before."""
    env = os.environ if env is None else env
    root = root or ROOT
    if env.get("SSBU_LINUX_UPDATE_RELEASE", "").strip() == "0":
        return BRANCH, None
    commit = env.get("OPENSMASH_UPDATE_COMMIT", "").strip().lower()
    if re.fullmatch(r"[0-9a-f]{40}", commit):
        return commit, None
    channel = env.get("OPENSMASH_UPDATE_CHANNEL", "").strip()
    if not channel:
        try:
            with open(os.path.join(root, "tools", "update_channel.txt"), encoding="utf-8", errors="replace") as f:
                channel = f.read().strip()
        except OSError:
            channel = ""
    if channel.lower() == "main":
        return BRANCH, None
    import launcher_fetch
    if launcher_fetch.follows_testing(root):   # (0.6.4: the testing channel, as the Windows launcher's)
        try:
            return launcher_fetch.test_release(root)[0], None
        except launcher_fetch.Error as e:
            return None, str(e)
    rel, err = api(f"{REPO_API}/releases/latest")
    tag = (rel or {}).get("tag_name") or ""
    if tag.strip():
        return tag.strip(), None
    if not rel and err and err[0]:   # (404: no release yet)
        return BRANCH, None
    return None, (err[1] if err else "its answer names no release")


def update_straight(a, local, sha, date):
    if a.dry_run:
        would("download it and replace this folder's OpenSmash files (your game files, settings, save and builds stay)")
        return False
    return update_from_zip(local, sha, date)


def step_update(a):
    step("[1/8] Get the newest OpenSmash")
    if a.no_update:
        info("not checking (--no-update)")
        return False
    if os.path.isdir(os.path.join(ROOT, ".git")):
        return update_git(a.dry_run)
    local = local_commit()
    if not local:
        info(f"this folder does not say which version it is ({SOURCE_VERSION} names no commit): not updating.")
        info(f"To get the newest, download the ZIP again from https://github.com/{REPO_OWNER}/{REPO_NAME}")
        return False
    ref, problem = update_ref()
    if not ref:
        info(f"could not ask GitHub which release is the latest ({problem}); going on with this one")
        return False
    release = ref != BRANCH
    named = re.fullmatch(r"[0-9a-f]{40}", ref)   # (the launcher's: it knows the release's commit already)
    if named and ref == local:
        info(f"up to date ({local[:7]}, the release's)")
        return False
    head, err = api(f"{REPO_API}/commits/{ref}")
    if not head and named and not err[0]:
        # (0.6.5: GitHub's API is at its hourly limit for this address; the download comes from another one, which has none)
        info(f"GitHub's API did not answer ({err[1]}): the release's files ({ref[:7]}) all the same")
        return update_straight(a, local, ref, time.strftime("%Y-%m-%d"))
    if not head:
        info(f"could not ask GitHub for a newer version ({err[1]}); going on with this one")
        return False
    sha, date = head["sha"], head["commit"]["committer"]["date"][:10]
    if sha == local:
        info(f"up to date ({local[:7]}, {date}{', release ' + ref if release else ''})")
        return False
    cmp, err = api(f"{REPO_API}/compare/{local}...{sha}")
    if not cmp and named and not err[0]:
        info(f"GitHub's API did not answer ({err[1]}): the release's files ({ref[:7]}) all the same")
        return update_straight(a, local, sha, date)
    if not cmp:
        info(f"this copy ({local[:7]}) is not on GitHub: not updating" if err[0] else
             f"could not ask GitHub for a newer version ({err[1]}); going on with this one")
        return False
    decision = update_decision(cmp.get("status"))
    if release and decision in ("newer", "diverged") and not re.fullmatch(r"[0-9a-f]{40}", ref):
        # (0.6.4) a pre-release's folder is newer than the latest release too: it goes to its own line's newest, never back
        import launcher_fetch
        try:
            test = launcher_fetch.test_release(ROOT, local)
        except launcher_fetch.Error as e:
            info(f"this copy ({local[:7]}) is newer than {ref}, and GitHub did not say whether it is a test version ({e}); going on with this one")
            return False
        if test:
            ref, sha = test
            if sha == local:
                info(f"up to date ({local[:7]}, test version {ref})")
                return False
            head, _ = api(f"{REPO_API}/commits/{sha}")
            date = head["commit"]["committer"]["date"][:10] if head else time.strftime("%Y-%m-%d")
    if release and decision in ("newer", "diverged"):
        # (a copy that followed main - every Linux and macOS copy before this - is brought to the release, as the
        # Windows installer brings it to OPENSMASH_UPDATE_COMMIT: the launcher compares the game with the release)
        info(f"this copy ({local[:7]}) is not the release {ref}'s ({sha[:7]}): putting the release's in place")
        decision = "update"
    if decision != "update":
        info({"current": f"up to date ({local[:7]})", "newer": f"this copy ({local[:7]}) is newer than GitHub's {ref}: not updating",
              "diverged": f"this copy ({local[:7]}) comes from another branch than {ref}: not updating"}.get(
            decision, f"GitHub's answer ({cmp.get('status')}) was not understood: not updating"))
        return False
    n = int(cmp.get("ahead_by", 0))
    if release:
        info(f"OpenSmash {ref} is on GitHub ({local[:7]} to {sha[:7]}, {date})")
    else:
        info(f"a newer OpenSmash is on GitHub: {n} new commit{'s' if n != 1 else ''} ({local[:7]} to {sha[:7]}, {date})")
    titles = [c["commit"]["message"].split("\n")[0] for c in cmp.get("commits", [])]
    titles = [t for t in reversed(titles) if not re.match(r"Merge (pull request|branch) ", t)]
    for t in titles[:8]:
        info(f"  - {t}")
    if len(titles) > 8:
        info(f"  ... and {len(titles) - 8} more")
    if a.dry_run:
        would("download it and replace this folder's OpenSmash files (your game files, settings, save and builds stay)")
        return False
    return update_from_zip(local, sha, date)


# ---- step 2: this PC --------------------------------------------------------------------------------
def read_text(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def config_file(name, root=None):
    """Where the game reads a settings file (runtime/config_folder.h): config/ once the game has made it
    (config/version.ini), else the folder itself; online_server.txt is config/'s only once there is
    one there."""
    root = root or ROOT
    inside = os.path.join(root, "config", name)
    if os.path.isfile(os.path.join(root, "config", "version.ini")) and (name != "online_server.txt" or os.path.isfile(inside)):
        return inside
    return os.path.join(root, name)


def folder_gb(path):
    total = 0
    for root, _dirs, files in os.walk(path):
        for f in files:
            try:
                total += os.lstat(os.path.join(root, f)).st_size
            except OSError:
                pass
    return total / 2**30


def step_check_pc():
    step("[2/8] Check this PC")
    if os.geteuid() == 0:
        raise Stop("Run this as your own user, not as root (not with sudo): it asks for sudo itself when it installs "
                   "packages, and everything else belongs to you.")
    fields = os_release(read_text("/etc/os-release"))
    info(f"{fields.get('PRETTY_NAME', 'Linux')}, kernel {platform.release()}, {platform.machine()}")
    if platform.machine() not in ("x86_64", "AMD64"):
        raise Stop(f"OpenSmash needs an x86-64 (64-bit Intel or AMD) PC; this one is {platform.machine()}.")
    name, best, lacks = cpu_info(read_text("/proc/cpuinfo"))
    if best is None:
        raise Stop(f"The processor ({name}) lacks {', '.join(lacks)}, which the game needs at the least (x86-64-v2: Intel "
                   "processors since 2008, AMD since 2011): OpenSmash cannot run on it. (In a virtual machine, the host's "
                   "processor must have them and pass them through.)")
    if best == "avx2":
        info(f"{name} - has AVX2")
    elif best:
        info(f"{name} - lacks {', '.join(lacks)}: the game is built for older processors (x86-64-v2), expected to be slower. "
             "(In a virtual machine, the host's processor may have AVX2 and not pass it through.)")
    else:
        info(f"{name} - its extensions are unknown: the game is built for older processors (x86-64-v2), expected to be "
             "slower (with AVX2: docs/LINUX.md, SSBU_ISA)")
    ram = mem_total_gb(read_text("/proc/meminfo"))
    if ram is not None and ram < MIN_RAM_GB:
        raise Stop(f"This PC has {ram:.1f} GB of RAM; OpenSmash needs at least 8 GB (16 GB is comfortable).")
    if ram is not None:
        info(f"{ram:.0f} GB of RAM" + (": enough, but the build will be slow (16 GB is comfortable)" if ram < 15 else ""))
    held = {d: folder_gb(os.path.join(ROOT, d)) for d in ("dump", "build", "build-linux") if os.path.isdir(os.path.join(ROOT, d))}
    if held.get("dump"):
        held["dump"] = max(0, held["dump"] - sum(folder_gb(os.path.join(ROOT, "dump", d)) for d in ("shadercache", "aot")))
    free = shutil.disk_usage(ROOT).free / 2**30
    need = build_need_gb(held, os.path.isfile(venv_python()) and files_ready())
    gb = 2**30 / 1e9   # (shown as the guide and the release page count: 1 GB is 1,000,000,000 bytes)
    info(f"{free * gb:,.1f} GB free here, {need * gb:,.1f} GB still needed for the build")
    if free < need:
        raise Stop(f"Only {free * gb:,.1f} GB are free in {ROOT}, and the build still needs {need * gb:,.1f} GB there: free at least "
                   f"{max(0.1, (need - free) * gb):,.1f} GB more, or move OpenSmash to a disk with room.")
    libc = platform.libc_ver()
    if libc[0]:
        info(f"{libc[0]} {libc[1]}")


# ---- step 3: the distribution's packages --------------------------------------------------------------
def installed(manager, pkg):
    """Whether a package (or, for dnf, zypper, rpm-ostree and pacman, something that provides it) is
    installed - in the running system (rpm-ostree: not one layered for the next start)."""
    if manager == "apt":
        r = subprocess.run(["dpkg-query", "-W", "-f=${Status}", pkg], capture_output=True, text=True)
        return r.returncode == 0 and "install ok installed" in r.stdout
    if manager in ("dnf", "zypper", "rpm-ostree"):
        return subprocess.run(["rpm", "-q", "--whatprovides", pkg], capture_output=True).returncode == 0
    if manager == "pacman":
        return subprocess.run(["pacman", "-T", pkg], capture_output=True).returncode == 0
    return False


def in_container():
    return any(os.path.exists(p) for p in ("/run/.containerenv", "/run/.toolboxenv", "/.dockerenv"))


def container_packages(manager, vendors):
    """What a container needs besides PACKAGES (CONTAINER_PACKAGES); vendors: the graphics cards' PCI vendors."""
    own = [PACMAN_VULKAN[v] for v in dict.fromkeys(vendors) if v in PACMAN_VULKAN] if manager == "pacman" else []
    return CONTAINER_PACKAGES.get(manager, []) + own


def gpu_vendors():
    return [(read_text(p) or "").strip() for p in sorted(glob.glob("/sys/class/drm/card*/device/vendor"))]


def build_tools():
    """What the build compiles with that is here already, whichever package (or none) it came from, as the names of
    SERVES: asked by using it. A clang of another version or folder, a -devel package under another name, Homebrew's or
    a container's own would otherwise be installed a second time. (SteamOS lists packages whose headers are not there:
    those are not here either, and step_headers puts them back.)"""
    have = {tool for tool in ("bison", "flex", "zenity") if shutil.which(tool)}
    if shutil.which("kdialog"):
        have.add("zenity")   # (either shows the password dialog)
    if shutil.which("vulkaninfo"):
        have.add("vulkaninfo")
    if vulkan_ready():
        have.add("vulkan")
    if shutil.which("fc-match"):
        have.add("fontconfig")
        font = subprocess.run(["fc-match", "DejaVu Sans Mono"], capture_output=True, text=True).stdout
        if "DejaVuSansMono" in font:
            have.add("font")
    if subprocess.run([sys.executable, "-c", "import venv, ensurepip"], capture_output=True).returncode == 0:
        have.add("python")
    if os.path.isfile(os.path.join(sysconfig.get_path("include"), "Python.h")):
        have.add("python.h")
    if kit.here():
        return have | {"llvm", "c++", "bison", "flex", "sdl2", "opus", "vpx"}
    here = os.path.dirname(os.path.abspath(__file__))
    # (the folder toolchain.py picks, or its SystemExit when clang, ld.lld, llvm-ar and llvm-nm are not all there)
    found = subprocess.run([sys.executable, "-c", "import sys; sys.path.insert(0, sys.argv[1]); import toolchain; print(toolchain.CLANG)",
                            here], capture_output=True, text=True)
    clang = found.stdout.strip().splitlines()[-1] if found.returncode == 0 and found.stdout.strip() else None
    if not clang:
        return have
    have.add("llvm")

    def links(code, *libraries):
        with tempfile.TemporaryDirectory() as tmp:
            src = os.path.join(tmp, "t.cpp")
            with open(src, "w") as f:
                f.write(code + "\nint main() { return 0; }\n")
            return subprocess.run([clang, "-x", "c++", src, "-fuse-ld=lld", "-o", os.path.join(tmp, "t"), "-lstdc++", *libraries],
                                  capture_output=True).returncode == 0
    for name, code, libraries in (("c++", "#include <stdio.h>\n#include <string>\n#include <mutex>", []),
                                  ("sdl2", "#include <SDL2/SDL_version.h>", ["-l:libSDL2-2.0.so.0"]),
                                  ("opus", "#include <opus/opus.h>", ["-lopus"]),
                                  ("vpx", "#include <vpx/vpx_decoder.h>", ["-lvpx"]),
                                  ("avcodec", "#include <libavcodec/avcodec.h>", ["-lavcodec"])):
        if links(code, *libraries):
            have.add(name)
    return have


# The packages each of build_tools' names stands for
SERVES = {
    "llvm": {"clang", "lld", "llvm"}, "c++": {"g++", "gcc-c++", "gcc"}, "bison": {"bison"}, "flex": {"flex"},
    "sdl2": {"libsdl2-dev", "SDL2-devel", "sdl2"}, "opus": {"libopus-dev", "opus-devel", "opus", "libopus-devel"},
    "vpx": {"libvpx-dev", "libvpx-devel", "libvpx"}, "avcodec": {"libavcodec-dev", "ffmpeg"},
    "vulkan": {"libvulkan1", "vulkan-loader", "vulkan-icd-loader", "mesa-vulkan-drivers", "vulkan-radeon", "vulkan-intel"},
    "vulkaninfo": {"vulkan-tools"}, "zenity": {"zenity"}, "python": {"python3-venv", "python3", "python"},
    "python.h": {"python3-devel"},
    "fontconfig": {"fontconfig"}, "font": {"fonts-dejavu-core", "dejavu-sans-mono-fonts", "ttf-dejavu", "dejavu-fonts"},
}


def served(have):
    """The packages that need not be installed, for what build_tools found."""
    return {pkg for name in have for pkg in SERVES[name]}


def build_ready(have):
    """Whether what the build cannot do without is all there."""
    return {"llvm", "c++", "bison", "flex", "sdl2", "opus", "vpx", "python"} <= set(have)


def sudo_command(cmd, euid=None, tty=None, askpass=None):
    """cmd as root: as it is for root; through sudo, which asks for the password in the terminal - or, with no
    terminal (the launcher's setup page runs this), with sudo -A through SUDO_ASKPASS's program (a password
    dialog: tools/linux/askpass.sh)."""
    euid = os.geteuid() if euid is None else euid
    if euid == 0:
        return list(cmd)
    tty = sys.stdin.isatty() if tty is None else tty
    askpass = os.environ.get("SUDO_ASKPASS") if askpass is None else askpass
    return ["sudo", "-A", *cmd] if not tty and askpass else ["sudo", *cmd]


def sudo_run(cmd, dry):
    full = sudo_command(cmd)
    info("$ " + " ".join(full))
    if dry:
        return True
    return subprocess.run(full).returncode == 0


def install_layered(missing, run):
    """rpm-ostree: the packages layered onto the system image and applied to the running one at once
    (--apply-live), so that no restart is needed; where that can't be done (an update waiting for
    the next start, say), the build's own for the next start. One name the repositories don't know
    fails a whole transaction: the second try leaves out those the build does without. Whether
    rpm-ostree took the build's packages (step_packages then sees whether they are there yet)."""
    needed = [p for p in missing if p not in OPTIONAL]
    for pkgs in [missing] + ([needed] if needed != missing else []):
        if pkgs and run([*INSTALL["rpm-ostree"], "--apply-live", *pkgs]):
            return True
    return bool(needed) and run([*INSTALL["rpm-ostree"], *needed])


def layer_failed(needed):
    """What to do when rpm-ostree could not add the build's packages (its own message is above). #464: on Bazzite
    (Fedora 45) SDL2-devel comes from sdl2-compat-devel, which needs mesa-libGLU-devel, and Bazzite leaves Fedora's
    mesa packages out ("filtered out by exclude filtering"): no retry or restart helps there. SSBU_LAYER_HINT=0: only
    the line about another transaction (as v0.5.4)."""
    text = (f"rpm-ostree could not add {', '.join(needed)} (see above). If it says another transaction is running "
            "(an update), wait for it, then run this again.")
    if os.environ.get("SSBU_LAYER_HINT") == "0":
        return text
    return (text + " If it says it could not depsolve, or that a package is \"filtered out by exclude filtering\" "
            "(Bazzite and other images leave some of Fedora's packages out), this system can't take them: run bash "
            "install-opensmash.sh without --host-packages, which sets OpenSmash up in a container (toolbox or distrobox). "
            "docs/LINUX.md, \"Image-based systems\".")


def still_missing(wanted, is_installed):
    """The build's packages that are not installed (the ones it does without left out)."""
    return [p for p in wanted if p not in OPTIONAL and not is_installed(p)]


def missing_headers(manager, exists):
    """The build's headers that are not in /usr/include, each with the package it comes with (None
    for a package manager without a list here)."""
    names = "dnf" if manager == "rpm-ostree" else manager
    return [(h, by.get(names)) for h, by in HEADERS.items() if not exists(posixpath.join(INCLUDE, h))]


def header_fix(manager, pkgs, is_installed):
    """The commands that put back the packages whose headers are missing: reinstalled where the
    package manager has them (the files went after), installed where it doesn't."""
    there = [p for p in pkgs if is_installed(p)]
    rest = [p for p in pkgs if p not in there]
    return ([[*REINSTALL[manager], *there]] if there else []) + ([[*INSTALL[manager], *rest]] if rest else [])


def read_only(path="/usr"):
    """Whether the system's folders are read-only (SteamOS's are, for one). A btrfs volume with its ro property set is not
    mounted read-only: only a write says so, before it says that the folder is not the player's. The file it would make has
    no name and is gone at once."""
    try:
        if os.statvfs(path).f_flag & os.ST_RDONLY:
            return True
        os.close(os.open(path, os.O_TMPFILE | os.O_RDWR))
    except OSError as e:
        return e.errno == errno.EROFS
    except AttributeError:   # (not Linux: the tests)
        pass
    return False


def need_writable_system(names):
    """Before sudo asks for a password that would not help."""
    if read_only():
        kit_off = "" if kit.offered() else "OpenSmash's build kit brings them instead, but it is switched off: leave out SSBU_KIT=0. "
        raise Stop(f"This system is read-only, so packages can't be added or put back, and a password would not help. Missing: {', '.join(names)}. "
                   f"{kit_off}Or run bash install-opensmash.sh in a terminal without --host-packages: it sets OpenSmash up in a "
                   "container, which a system update leaves alone. To add them to the system all the same (SteamOS: sudo steamos-readonly "
                   "disable; its next update removes them), make it writable and run this again with --host-packages.")


def debian_cxx_headers(manager, dry):
    """libstdc++-<n>-dev for the GCC clang picks, when it is missing (libstdcxx_package)."""
    gcc = "/usr/lib/gcc/x86_64-linux-gnu"
    versions = os.listdir(gcc) if os.path.isdir(gcc) else []
    pkg = libstdcxx_package(versions, lambda v: os.path.isdir(f"/usr/include/c++/{v}") or
                            os.path.isdir(f"/usr/include/x86_64-linux-gnu/c++/{v}"))
    if pkg and not installed(manager, pkg):
        info(f"clang uses GCC {pkg.split('-')[1]}'s C++ library: adding its headers")
        if not sudo_run([*INSTALL[manager], pkg], dry):
            raise Stop(f"{pkg} could not be installed (see above). Install it, then run this again.")


def vulkan_ready():
    """The Vulkan loader, and a driver for it."""
    import ctypes.util
    if not ctypes.util.find_library("vulkan") and not any(
            os.path.exists(os.path.join(d, "libvulkan.so.1")) for d in ("/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib")):
        return False
    if os.environ.get("VK_ICD_FILENAMES") or os.environ.get("VK_DRIVER_FILES"):
        return True
    return any(glob.glob(os.path.join(d, "*.json")) for d in ("/usr/share/vulkan/icd.d", "/usr/local/share/vulkan/icd.d",
                                                              "/etc/vulkan/icd.d"))


def step_headers(manager, a):
    """The build's headers, there on disk: the package manager can list a package as installed without
    them (HEADERS), and the build stops at the first one missing. Their packages are put back."""
    gone = missing_headers(manager, os.path.exists)
    if not gone:
        return
    pkgs = list(dict.fromkeys(p for _, p in gone if p))
    names = ", ".join(h for h, _ in gone)
    if manager in REINSTALL and not a.no_packages:
        info(f"missing from {INCLUDE}, although the build needs them: {names}. Putting back {', '.join(pkgs)}")
        if not a.dry_run:
            need_writable_system(pkgs)
        for cmd in header_fix(manager, pkgs, lambda p: installed(manager, p)):
            sudo_run(cmd, a.dry_run)
        if a.dry_run:
            return
        gone = missing_headers(manager, os.path.exists)
        if gone:
            raise Stop(f"{', '.join(h for h, _ in gone)} still missing from {INCLUDE} after putting back "
                       f"{', '.join(pkgs)} (see above). Reinstall them yourself, then run this again.")
        info("there now")
        return
    if a.dry_run:
        info(f"missing from {INCLUDE}, although the build needs them: {names}")
        return
    if manager == "rpm-ostree":
        raise Stop(f"{names} not there yet (they come with {', '.join(pkgs)}). If rpm-ostree added them for the next "
                   "start, restart the PC, then run bash install-opensmash.sh again.")
    what = (f"the package{'s' if len(pkgs) != 1 else ''} they come with: {', '.join(pkgs)}" if pkgs else
            "your distribution's packages for them (Debian calls them "
            f"{', '.join(dict.fromkeys(HEADERS[h]['apt'] for h, _ in gone))})")
    raise Stop(f"{names} missing from {INCLUDE}, and the build needs them. Install (or reinstall) {what}, then run "
               "this again with --no-packages.")


def step_kit(a):
    """The build kit into deps/linux-kit (kit.py), on a system that comes as an image: nothing is added to the system, and
    no container is needed."""
    info("this system comes as an image, so nothing is added to it: the build uses a kit of its own (clang, headers and libraries)")
    if a.dry_run:
        would(f"put it into {os.path.relpath(kit.FOLDER, ROOT)}")
        return
    path = kit.archive()
    if not os.path.isfile(path) or kit.digest(path) != kit.SHA256:
        if not kit.URL:
            raise Stop(f"{path} is not the build kit this OpenSmash uses ({kit.NAME}, SHA-256 {kit.SHA256[:12]}...).")
        path = os.path.join(TOOLCHAIN, "downloads", kit.NAME)
        download(kit.URL, path, "the build kit", kit.SHA256)
    extract_part(path, kit.FOLDER, "linux-kit/")
    if not kit.here():
        raise Stop(f"the build kit did not unpack into {kit.FOLDER}. Run this again.")
    info(f"the build kit: unpacked into {os.path.relpath(kit.FOLDER, ROOT)}")


def step_packages(a):
    step("[3/8] Packages from your distribution")
    fields = os_release(read_text("/etc/os-release"))
    manager = package_manager(fields, lambda tool: shutil.which(INSTALL[tool][0]) is not None,
                              image_based=os.path.exists("/run/ostree-booted"))
    have = build_tools()
    if not build_ready(have) and image_system() and not (a.host_packages or a.no_packages) and kit.offered():
        step_kit(a)
        if a.dry_run:
            return
        have = build_tools()
    if kit.here() and build_ready(have):
        info(f"what the build needs: OpenSmash's build kit ({os.path.relpath(kit.FOLDER, ROOT)}; what is in it: KIT.txt there)")
        say_vulkan(a)
        return
    here = served(have)
    if not manager and build_ready(have):
        info(f"{fields.get('PRETTY_NAME', 'this distribution')}: what the build needs is there")
        step_headers(None, a)
        return
    if not manager:
        info(f"{fields.get('PRETTY_NAME', 'this distribution')}: no package list for it here. Install these (or what "
             "your distribution calls them) yourself, then run this again with --no-packages:")
        info("  " + ", ".join(PACKAGES["apt"]))
        if not a.no_packages:
            raise Stop("Install the packages above, then run this again with --no-packages.")
        step_headers(None, a)
        return
    wanted = list(PACKAGES[manager])
    extra = [p for p in container_packages(manager, gpu_vendors()) if p not in wanted] if in_container() else []
    optional = OPTIONAL | set(extra)
    wanted += extra
    missing = [p for p in wanted if p not in here and not installed(manager, p)]
    other = [p for p in wanted if p in here and not installed(manager, p)]
    if other:
        info(f"there already, from another package or version, so not installed: {', '.join(other)}")
    if not missing:
        info(f"installed ({manager}): {', '.join(p for p in wanted if p not in other)}")
    elif a.no_packages:
        info(f"not installing (--no-packages); missing: {', '.join(missing)}")
    elif NOT_ASKED_AGAIN.issuperset(missing) and getattr(a, "no_update", False):   # (the launcher's build after an update)
        info(f"not installed, and not needed for the build: {', '.join(missing)} (Sephiroth's and Joker's Final Smash movies stay "
             "black without it: docs/LINUX.md)")
        missing = []
    elif manager == "rpm-ostree" and not a.host_packages:
        needed = [p for p in missing if p not in OPTIONAL]
        if needed:
            script = next((p for p in (os.path.join(ROOT, "install-opensmash.sh"), os.path.join(ROOT, "tools", "linux", "install.sh"))
                           if os.path.isfile(p)), "install-opensmash.sh")
            # (the command first: the launcher cuts a long line)
            raise Stop(f"one step needs you: open a terminal, run  bash \"{script}\"  and answer y. Then start the launcher again. "
                       "(It sets OpenSmash up in a container: this system comes as an image, and adding packages to it, rpm-ostree's "
                       f"layering, can hold back or break its updates. Missing: {', '.join(needed)}. To layer them all the same, add "
                       "--host-packages. docs/LINUX.md, \"Image-based systems\".)")
        info(f"not added to the system (an image-based one), and not needed for the build: {', '.join(missing)}")
    elif manager == "rpm-ostree":
        info(f"--host-packages: adding {', '.join(missing)} to the system with rpm-ostree (an image-based system); sudo asks for your "
             "password. This takes some minutes.")
        needed = [p for p in missing if p not in OPTIONAL]
        if not install_layered(missing, lambda cmd: sudo_run(cmd, a.dry_run)):
            if needed:
                raise Stop(layer_failed(needed))
            info(f"not added, and not needed for the build: {', '.join(missing)}")
    elif optional.issuperset(missing) and not a.dry_run and read_only():   # (nothing to stop for)
        info(f"this system is read-only; not installed, and not needed for the build: {', '.join(missing)}")
    else:
        if not a.dry_run:
            need_writable_system(missing)
        info(f"installing {', '.join(missing)} with {manager}; sudo asks for your password")
        if manager == "apt" and not sudo_run(["apt-get", "update"], a.dry_run):
            if not optional.issuperset(missing):
                raise Stop("apt-get update failed (see above). Fix that, then run this again.")
            info("apt-get update failed (see above)")
        # (a container's Arch may be months old, and pacman can't install from an old list: brought up to date with it)
        install = ["pacman", "-Syu", "--needed", "--noconfirm"] if manager == "pacman" and in_container() else INSTALL[manager]
        if not sudo_run([*install, *missing], a.dry_run):
            # (one name this distribution does not know fails them all: each on its own, to say which)
            info("installing them one at a time, to see which one fails")
            failed = [p for p in missing if not sudo_run([*INSTALL[manager], p], a.dry_run)]
            needed = [p for p in failed if p not in optional]
            if needed:
                raise Stop(f"These packages could not be installed (see above): {', '.join(needed)}. Install them (or "
                           "what your distribution calls them) yourself, then run this again with --no-packages.")
            if failed:
                info(f"not installed, and not needed for the build: {', '.join(failed)}")
    if manager == "apt" and not a.no_packages:
        debian_cxx_headers(manager, a.dry_run)
    if missing and not a.no_packages and not a.dry_run:   # (installed, as far as the package manager said: are they there?)
        still = still_missing([p for p in missing if p not in optional], lambda p: installed(manager, p))
        if still and manager == "rpm-ostree":
            raise Stop("The packages are added to the system for its next start (they could not be applied to the "
                       "running one): restart the PC, then run bash install-opensmash.sh again.")
        if still:
            raise Stop(f"These packages are still not installed: {', '.join(still)} (see above). Install them (or what "
                       "your distribution calls them) yourself, then run this again with --no-packages.")
    step_headers(manager, a)
    say_vulkan(a)


def say_vulkan(a):
    if not a.dry_run and not vulkan_ready():
        info("note: no Vulkan driver is installed. The game draws through Vulkan: install your graphics card's driver "
             "(Mesa's covers AMD and Intel, and has a software one, lavapipe; NVIDIA has its own)")


# ---- step 4: Python -------------------------------------------------------------------------------------
def venv_python():
    return os.path.join(VENV, "bin", "python")


# A venv is kept for the Python it was made with (lib/python3.14). Its bin/python is a link to the system's: after an update of the
# system to another version (0.6.5: 3.14 to 3.15) it starts and finds neither the packages nor pip, so nothing can be added: made anew.
VENV_USABLE = "import sys, importlib.util as u; sys.exit(0 if u.find_spec('pip') or u.find_spec('Cryptodome') and u.find_spec('PIL') else 1)"


def step_python(a):
    step("[4/8] Python")
    py = venv_python()
    if not os.path.isfile(py) or subprocess.run([py, "-c", VENV_USABLE], capture_output=True).returncode:
        if a.dry_run:
            would(f"make a Python of OpenSmash's own in {os.path.relpath(VENV, ROOT)}, with requirements.txt and Pillow")
            return
        info(f"making a Python of OpenSmash's own in {os.path.relpath(VENV, ROOT)} (touches nothing else)")
        shutil.rmtree(VENV, ignore_errors=True)
        r = subprocess.run([sys.executable, "-m", "venv", VENV])
        if r.returncode:
            raise Stop("Python could not make its venv (see above). On Debian and Ubuntu that needs python3-venv: "
                       "run this again without --no-packages, or install it yourself.")
    version = subprocess.run([py, "-c", "import sys; print(sys.version.split()[0])"], capture_output=True, text=True).stdout.strip()
    info(f"Python {version}: {os.path.relpath(py, ROOT)}")
    need = subprocess.run([py, "-c", "import Cryptodome, PIL; import sys, importlib.util as u; sys.exit(0 if u.find_spec('zstandard') "
                          "or (sys.version_info >= (3, 14) and u.find_spec('compression.zstd')) else 1)"], capture_output=True)
    if need.returncode == 0:
        info("packages: installed")
        if not a.dry_run:
            step_python_optional(py)
        return
    if a.dry_run:
        would("install requirements.txt and Pillow there with pip")
        return
    info("installing the packages (requirements.txt, and Pillow for the overlay's font)")
    r = subprocess.run([py, "-m", "pip", "install", "--disable-pip-version-check", "-r", os.path.join(ROOT, "requirements.txt"),
                        *PYTHON_EXTRA])
    if r.returncode:
        raise Stop("pip could not install the packages (see above). Check the internet connection, then run this again.")
    step_python_optional(py)


PY7ZR_PIP = None   # the pip that adds py7zr beside the next steps


def step_python_optional(py):
    """py7zr: the mod manager opens .7z mods with it when no 7-Zip or bsdtar is installed (GNU tar can't); as the
    Windows installer adds it. Not needed for the game: a failure is only said, in one line (two of its parts have no wheel for
    a new Python at first, and pip's 100 lines about compiling them look like a broken setup: build/logs/py7zr.log has them)."""
    if subprocess.run([py, "-c", "import py7zr"], capture_output=True).returncode == 0:
        return
    info("adding py7zr beside the next steps (the mod manager opens .7z mods with it)")
    global PY7ZR_PIP
    out = tempfile.TemporaryFile()   # (no pipe: nobody reads it before the end, and a full one would hold pip up)
    PY7ZR_PIP = subprocess.Popen([py, "-m", "pip", "install", "--quiet", "--disable-pip-version-check", PY7ZR],
                                 stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT), out


def python_optional_said():
    """step_python_optional's pip has ended: what is to be said of it. Beside the other steps since 0.6.4: where two of its parts have no
    wheel it took 6 s to fail, with everything waiting."""
    global PY7ZR_PIP
    if not PY7ZR_PIP:
        return
    (pip, out), PY7ZR_PIP = PY7ZR_PIP, None
    failed = pip.wait()
    out.seek(0)
    said = out.read()
    out.close()
    if failed:
        os.makedirs(os.path.join(ROOT, "build", "logs"), exist_ok=True)
        with open(os.path.join(ROOT, "build", "logs", "py7zr.log"), "wb") as f:
            f.write(said)
        own = next((n for n in ("bsdtar", "7zz", "7z", "7za") if shutil.which(n)), None)   # (tools/mods.py's UNPACKERS)
        info(f"py7zr could not be added (build/logs/py7zr.log): .7z mods are opened with this system's {own}" if own else
             "py7zr could not be added (build/logs/py7zr.log): .7z mods need 7-Zip or bsdtar from your distribution (p7zip, 7zip or libarchive-tools)")


# ---- step 5: the build's third-party parts ------------------------------------------------------------
def extract_part(archive, dest, prefix):
    """The archive's files under `prefix` into dest (a folder made afresh), symbolic links kept."""
    tmp = dest + ".partial"
    shutil.rmtree(tmp, ignore_errors=True)
    os.makedirs(tmp)
    with tarfile.open(archive) as t:
        members = []
        for m in t.getmembers():
            rel = strip_member(m.name, prefix)
            if rel is None or m.isdev():
                continue
            if m.islnk():   # (a hard link names another member: inside the part too)
                m.linkname = strip_member(m.linkname, prefix)
                if m.linkname is None:
                    continue
            m.name = rel
            members.append(m)
        if hasattr(tarfile, "data_filter"):
            t.extractall(tmp, members=members, filter="data")
        else:
            for m in members:   # (older Pythons: the same rule by hand)
                if m.name.startswith("/") or ".." in m.name.split("/") or (m.issym() and (m.linkname.startswith("/") or ".." in m.linkname.split("/"))):
                    raise Stop(f"{archive} has a file outside its folder ({m.name}): not used")
            t.extractall(tmp, members=members)
    shutil.rmtree(dest, ignore_errors=True)
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    os.replace(tmp, dest)


def step_parts(a):
    step("[5/8] DXVK and vkd3d (deps/linux-toolchain)")
    downloads = os.path.join(TOOLCHAIN, "downloads")
    stamps = os.path.join(TOOLCHAIN, ".parts")
    redo = set()   # (a part inside another's folder - the directx headers in DXVK's - goes again after it)
    for what, url, sha, name, where, prefix in PARTS:
        dest = os.path.join(TOOLCHAIN, where)
        stamp = os.path.join(stamps, name + ".done")
        if name not in redo and read_text(stamp).strip() == sha and os.path.isdir(dest):
            info(f"{what}: there")
            continue
        if a.dry_run:
            would(f"download {what} ({url}) and unpack it into {os.path.relpath(dest, ROOT)}")
            continue
        archive = os.path.join(downloads, name)
        if not (os.path.isfile(archive) and hashlib.sha256(open(archive, "rb").read()).hexdigest() == sha):
            download(url, archive, what, sha)
        extract_part(archive, dest, prefix)
        os.makedirs(stamps, exist_ok=True)
        with open(stamp, "w") as f:
            f.write(sha + "\n")
        info(f"{what}: unpacked into {os.path.relpath(dest, ROOT)}")
        redo |= {p[3] for p in PARTS if p[4].startswith(where + "/")}


# ---- step 6: your files -----------------------------------------------------------------------------------
def detected_folders():
    """The folders to suggest: last time's, else the emulators', else nothing."""
    home = os.path.expanduser("~")
    c = folder_candidates(home, os.environ.get("XDG_DATA_HOME") or os.path.join(home, ".local", "share"),
                          os.environ.get("XDG_CONFIG_HOME") or os.path.join(home, ".config"),
                          sorted(glob.glob(os.path.join(home, ".var", "app", "*"))))
    saved = load_saved_folders(os.path.join(ROOT, "dump", "build_folders.txt"))
    keys = saved.get("keys") or next((d for d in c["keys"] if os.path.isfile(os.path.join(d, "prod.keys"))), None)
    firmware = saved.get("firmware") or next((d for d in c["firmware"] if nca_count(d)), None)   # (an emulator's, if it has one)
    game = saved.get("game") or next((d for d in c["game"] if os.path.isdir(d)), None)
    return {"game": game, "keys": keys, "firmware": firmware}


def scan_game(folder, keys):
    """(ok, what tools/gamefiles.py finds in the folder)."""
    r = subprocess.run([venv_python(), os.path.join(ROOT, "tools", "gamefiles.py"), folder, "--keys", keys, "--json"],
                       capture_output=True, text=True)
    try:
        scan = json.loads(r.stdout)
    except ValueError:
        return False, "could not read the folder: " + ((r.stdout + r.stderr).strip().splitlines() or ["?"])[-1]
    lines = list(scan.get("summary") or [])
    if os.path.isfile(os.path.join(folder, "romfs.bin")):
        lines.append("romfs.bin found (the game data, used as it is).")
    if scan.get("program"):
        return True, " ".join(lines)
    return False, " ".join([f"Problem: {scan.get('problem')}"] + lines)   # (the problem first, as on Windows: a window shows the start)


def typed(text):
    """An answer as typed, or a folder dragged into the window: the terminal writes it as the shell would, in 'quotes' with
    an apostrophe of the name as '\\'' (KDE's), or My\\ Games. A path that is there as it stands stays as it is."""
    text = text.strip()
    if "/" in text:
        if os.path.exists(os.path.expanduser(text)):
            return text
        try:
            words = shlex.split(text)
        except ValueError:   # (an apostrophe of a name, not a quote)
            words = []
        if len(words) == 1:
            return words[0]
    return text.strip('"').strip("'")


def ask(label, default, interactive):
    if not interactive:
        return default
    try:
        answer = typed(input(f"  {label} [{default or ''}]: "))
    except EOFError:
        print()
        return default
    return os.path.expanduser(answer) if answer else default


def need_folder(key):
    """The line the launcher reads (tools/build_game.py need_folder): the update stops for want of this folder, and it asks for it."""
    if key in ("game", "keys"):
        print(f"__OPENSMASH_NEED_FOLDER__ {key}", flush=True)


def ask_folder(label, value, check, interactive):
    """A folder that passes `check` ((ok, text)), asked until it does (or given and checked once).
    None when there is none and that will do (the firmware: "none" is none too)."""
    while True:
        if label == "firmware" and (value or "").strip().lower() == "none":
            value = None
        ok, text = check(value)
        info(f"{label}: {value or '(none)'} - {text}")
        if ok:
            return os.path.abspath(value) if value else None
        if not interactive and label == "firmware":   # (the launcher's: an emulator's folder that is there but empty)
            info("that is no firmware, and the firmware is optional: going on without it, with the open fonts (no Chinese, "
                 "Japanese or Korean text; fights are the same). To add it later, name its folder with --firmware.")
            return None
        if not interactive:
            why = text.removeprefix("Problem: ").rstrip(".")
            need_folder(label)
            raise Stop(f"The {label} folder cannot be used: {why}. "
                       f"Name it with --{label} (see bash install-opensmash.sh --help), or choose it in the launcher.")
        value = ask(f"{label.capitalize()} folder", value, True)


def files_ready():
    """Whether the build has read everything it needs from the game files already (dump/: the
    program, fonts, game data, DLC; tools/build_game.py --check-ready): then they are not asked for
    again - an update only builds what changed."""
    return subprocess.run([venv_python(), os.path.join(ROOT, "tools", "build_game.py"), "--check-ready"],
                          cwd=ROOT, capture_output=True).returncode == 0


def questions_text(a):
    """What is about to be asked (what was given on the command line is not), before the first question."""
    asked = [text for given, text in (
        (a.keys, "the keys folder: the one with prod.keys and title.keys, for example ~/MyKeys"),
        (a.firmware is not None, "the firmware folder: optional, Enter goes on without it"),
        (a.game, "the game folder: your game's files with the 13.0.5 update, for example ~/MyGame"),
        (a.online_name, "your online name: what other players see")) if not given]
    if not asked:
        return "Nothing to ask: all of it was given."
    return "\n  ".join([("One question" if len(asked) == 1 else f"{len(asked)} questions") + ", then the rest goes on by itself:",
                        *(f"  {n}. {text}" for n, text in enumerate(asked, 1)),
                        *(["Type the folder's path and press Enter. In KDE you can also drag the folder from the file manager into this window."]
                          if any("folder" in text for text in asked) else []),
                        "Enter alone keeps what stands in [brackets]."])


def step_files(a):
    step("[6/8] Your game files")
    if not (a.game or a.keys or a.firmware) and not a.dry_run and os.path.isfile(venv_python()) and files_ready():
        info("already read from your game files (dump/): not asking for them again. To build from other game files, "
             "run: bash install-opensmash.sh --game <folder>")
        name_file = config_file("online_name.txt")
        name = a.online_name or read_text(name_file).strip()
        if name and name != read_text(name_file).strip():
            with open(name_file, "w", encoding="utf-8", newline="\n") as f:
                f.write(name + "\n")
        if name:
            info(f"online name: {name}")
        return {"game": None, "keys": None, "firmware": None, "name": name}
    found = detected_folders()
    for key in ("game", "keys", "firmware"):
        if getattr(a, key):
            found[key] = os.path.abspath(os.path.expanduser(getattr(a, key)))
    if a.firmware == "":   # (--no-firmware)
        found["firmware"] = None
    interactive = sys.stdin.isatty() and not a.yes
    if interactive:
        info(questions_text(a))
    name_file = config_file("online_name.txt")
    default_name = a.online_name or read_text(name_file).strip() or f"Player{int.from_bytes(os.urandom(2), 'big') % 9000 + 1000}"
    if a.dry_run:
        for key in ("game", "keys", "firmware"):
            none = "none (optional: the open fonts without it)" if key == "firmware" else "not found on this PC (to be asked)"
            info(f"{key}: {found[key] or none}")
        would(f"ask for these folders and the online name ('{default_name}'), then build with the answers")
        return {**found, "name": default_name}
    if interactive and not a.keys:
        found["keys"] = ask("Keys folder (with prod.keys)", found["keys"], True)
    keys = ask_folder("keys", found["keys"], check_keys, interactive)
    if interactive and a.firmware is None:
        info("The firmware is optional: the game takes your console's own fonts from it, with Chinese, Japanese and Korean "
             "text. Without it the game uses the open fonts of third_party/fonts_open: Latin text in Open Sans, the button "
             "icons from yuzu's icon font, no Chinese, Japanese or Korean text; fights are the same. Type none for none.")
        found["firmware"] = ask("Firmware folder (.nca files; optional)", found["firmware"], True)
    firmware = ask_folder("firmware", found["firmware"], check_firmware, interactive)
    if interactive and not a.game:
        found["game"] = ask("Game folder (the game's .nca, .nsp or .xci files, with its 13.0.5 update)", found["game"], True)
    game = ask_folder("game", found["game"], lambda p: (False, "choose the folder with your game files")
                      if not p or not os.path.isdir(p) else scan_game(p, keys), interactive)
    name = a.online_name or (ask("Online name (what other players see)", default_name, True) if interactive else default_name)
    if name != read_text(name_file).strip():
        with open(name_file, "w", encoding="utf-8", newline="\n") as f:
            f.write(name + "\n")
    info(f"online name: {name}")
    return {"game": game, "keys": keys, "firmware": firmware, "name": name}


# ---- step 7: launchers ----------------------------------------------------------------------------------
def step_opensmash_launcher(a):
    """(v0.5.0) the OpenSmash launcher (OpenSmash.Avalonia: Windows' launcher, with the account sign-in the official
    lobbies need) into this folder: the published one, or in a git checkout its own build (tools/launcher_fetch.py).
    Not needed to play: when neither works the web launcher stays, and nothing stops."""
    import launcher_fetch
    try:
        launcher_fetch.ensure(ROOT, log=info, dry_run=a.dry_run)
    except Exception as e:   # (never the setup's end: the web launcher is there)
        info(f"the OpenSmash launcher: not now ({type(e).__name__}: {e}); the web launcher stays")


def step_launchers(a):
    step("[7/8] Launchers")
    step_opensmash_launcher(a)
    for name in LAUNCHERS:
        path = os.path.join(ROOT, name)
        if os.path.isfile(path) and not a.dry_run:
            os.chmod(path, 0o755)
    apps = os.path.join(os.environ.get("XDG_DATA_HOME") or os.path.expanduser("~/.local/share"), "applications")
    entry = os.path.join(apps, "opensmash.desktop")
    old_entry = os.path.join(apps, "windowsmash.desktop")   # (its name before the rename)
    if os.path.isfile(old_entry) and not a.dry_run:
        os.remove(old_entry)
    text = desktop_entry(ROOT)
    if read_text(entry) == text:
        info(f"applications menu: OpenSmash ({entry})")
    elif a.dry_run:
        would(f"add OpenSmash to the applications menu ({entry})")
    else:
        os.makedirs(apps, exist_ok=True)
        with open(entry, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        os.chmod(entry, 0o755)
        info(f"applications menu: OpenSmash ({entry})")
    launcher = os.path.join(apps, "opensmash-launcher.desktop")
    if a.dry_run:
        would(f"add the OpenSmash Launcher to the applications menu ({launcher})")
    else:
        write_desktop_entry(launcher, launcher_desktop_entry(ROOT))
        info(f"applications menu: OpenSmash Launcher ({launcher}): setup, updates, Play, settings and mods in a window")
    info("in this folder: play-ssbu.sh (online); in launchers/: play-ssbu-offline.sh, host-ssbu-netplay.sh, "
         "join-ssbu-netplay.sh, unlock-all-fighters.sh, prepare-shaders.sh")
    firewall = None
    if shutil.which("ufw") and "Status: active" in subprocess.run(["ufw", "status"], capture_output=True, text=True).stdout:
        firewall = "sudo ufw allow 39420/udp"
    elif shutil.which("firewall-cmd") and subprocess.run(["firewall-cmd", "--state"], capture_output=True).returncode == 0:
        firewall = "sudo firewall-cmd --permanent --add-port=39420/udp && sudo firewall-cmd --reload"
    if firewall:
        info(f"a firewall is on: playing online works as it is; to host a private room, open UDP port 39420: {firewall}")


# ---- step 8: the build --------------------------------------------------------------------------------------
def step_build(a, files):
    step("[8/8] Build the game")
    cmd = [venv_python(), os.path.join(ROOT, "tools", "build_game.py")]
    for key in ("game", "keys", "firmware"):
        if files.get(key):   # (none when the game files were read already: files_ready)
            cmd += [f"--{key}", files[key]]
    if files.get("game") and not files.get("firmware"):   # (asked for, and none: the open fonts, and not asked again)
        cmd.append("--no-firmware")
    if a.jobs:
        cmd += ["--jobs", str(a.jobs)]
    if a.skip_build:
        cmd.append("--prepare-only")
    if a.dry_run:
        would("run: " + " ".join(cmd))
        return False
    import occ_build
    info("the program, fonts, data, DLC and fighters" + ("; not the build itself (--skip-build)" if a.skip_build else
         f", then the build, the first time {occ_build.first_build()}"))
    env = {**os.environ, "SSBU_LINUX_TOOLCHAIN": TOOLCHAIN}
    if shaders_follow():   # (build_linux.py early_shaders: begun beside the compile; the launcher asks for it itself)
        env.setdefault("SSBU_SHADERS_EARLY", "1")
    if subprocess.run(cmd, cwd=ROOT, env=env).returncode:
        raise Stop("The build stopped (the message above says why). Fix that, then run bash install-opensmash.sh again: it "
                   "carries on where it stopped.")
    return not a.skip_build


LAYOUT = {"tools/linux/" + n: "OpenSmash.Avalonia/Layout/linux/" + n for n in ("install.sh", "play.sh")}


def refresh_layout(root=None):
    """tools/linux/install.sh and play.sh are the launcher's: it wrote them once, from its own copy, and they are not in
    GitHub's ZIP, so no update ever replaced them. One of 0.6.2 or older knows no container: on an image-based system
    each install from the launcher then stopped at the packages (a Bazzite handheld, 0.6.4-rc.3). Those that are there
    are brought to this source's."""
    root = root or ROOT
    for own, source in LAYOUT.items():
        try:
            with open(os.path.join(root, source), "rb") as f:
                new = f.read().replace(b"\r\n", b"\n")
            with open(os.path.join(root, own), "rb") as f:
                old = f.read()
            if old != new:
                write_atomic(os.path.join(root, own), new)
                os.chmod(os.path.join(root, own), 0o755)
        except OSError:
            pass   # (not there: the launcher writes it when it needs it)


def image_system():
    """A system that comes as an image, outside a container: container.sh may have something to ask, and the build kit is
    used. Any with read-only folders too, whatever its name (a SteamOS under another one: sudo pacman asked for a password
    and then could not write)."""
    return not in_container() and (os.path.exists("/run/ostree-booted")
                                   or os_release(read_text("/etc/os-release")).get("ID") == "steamos" or read_only())


def through_install_sh(a, args):
    """The command that starts this again through install-opensmash.sh, which asks about the container first; None when it
    came from there (SSBU_INSTALL_SH) or there is nothing to ask. An older installer that updated itself, or an older
    install.sh, starts this file directly."""
    script = os.path.join(ROOT, "install-opensmash.sh")
    if (os.environ.get("SSBU_INSTALL_SH") or os.environ.get("SSBU_CONTAINER") == "0" or a.update_only or a.dry_run
            or a.no_packages or a.host_packages or not os.path.isfile(script) or not image_system()):
        return None
    return ["bash", script, *args]


def start_install_sh(command):
    """(never returns) install.log: the install.sh this runs under writes it already"""
    sys.stdout.flush()
    os.environ.update(SSBU_INSTALL_SH="1", SSBU_INSTALL_LOG="0")   # (the first also when the script is an older one: no going round)
    os.execvp(command[0], command)


def shaders_follow():
    """Whether this run prepares the shaders itself, right after the build."""
    return os.environ.get("SSBU_GUI_INSTALL") != "1" and os.environ.get("OPENSMASH_SHADERS_AUTO") != "0"


def step_shaders():
    """Every shader before the first start. From the launcher's window (SSBU_GUI_INSTALL) the launcher does it, with its bar and
    PLAY shut until they are made. Stopped or failed: what is made is kept, and the game waits for the rest before its menu."""
    if not shaders_follow():
        return
    print("\nThe game is built. Its shaders are made now, about 5 minutes on a PC with 4 cores (Ctrl+C stops it; what is made is kept).",
          flush=True)
    try:
        made = subprocess.call(["bash", os.path.join(ROOT, "launchers", "prepare-shaders.sh"), "--priority", "high"]) == 0
    except KeyboardInterrupt:   # (the set-up itself is done: this is no "stopped")
        made = False
    print("\nEverything is ready. Start OpenSmash from your applications menu." if made else
          "\nThe game is built, but its shaders are not all made (see above). The next start of the game goes on with them, before its menu.")


def main(argv=None):
    ap = argparse.ArgumentParser(prog="install-opensmash.sh", description="Set up OpenSmash on Linux in one go.")
    ap.add_argument("--game", help="the folder with the game's files (found or asked)")
    ap.add_argument("--keys", help="the folder with prod.keys and title.keys (found or asked)")
    ap.add_argument("--firmware", help="the folder with the firmware's .nca files, for your console's own fonts (optional: "
                                       "found or asked)")
    ap.add_argument("--no-firmware", dest="firmware", action="store_const", const="",
                    help="no firmware: the game uses the open fonts of third_party/fonts_open (no Chinese, Japanese or Korean text)")
    ap.add_argument("--online-name", help="the name other players see online (asked; kept in online_name.txt)")
    ap.add_argument("--jobs", type=int, help="how many files to compile at a time (default: by the RAM)")
    ap.add_argument("--skip-build", action="store_true", help="everything but compiling the game")
    ap.add_argument("--no-update", action="store_true", help="don't look for a newer OpenSmash")
    ap.add_argument("--update-only", action="store_true", help="only get the newest OpenSmash (the launcher's Update)")
    ap.add_argument("--no-packages", action="store_true", help="don't install packages from the distribution")
    ap.add_argument("--container", action="store_true", help="on an image-based system (Fedora Atomic, Universal Blue, SteamOS): "
                    "make OpenSmash's container without asking (tools/linux/container.sh)")
    ap.add_argument("--host-packages", action="store_true", help="on an image-based system: add the packages to the system itself "
                    "instead of a container (rpm-ostree's layering; can break the system's updates)")
    ap.add_argument("--check-packages", action="store_true", help="only say, by the exit code, whether what the build needs is there")
    ap.add_argument("--check-kit", action="store_true", help="only say, by the exit code, whether the build kit can be used here "
                    "(tools/linux/kit.py: no container is needed then)")
    ap.add_argument("--yes", action="store_true", help="take the folders found or given, without asking")
    ap.add_argument("--dry-run", action="store_true", help="say what each step would do, do nothing")
    a = ap.parse_args(argv)
    if a.check_packages:
        return 0 if build_ready(build_tools()) and (kit.here() or not missing_headers(None, os.path.exists)) else 1
    if a.check_kit:
        return 0 if kit.offered() and "python" in build_tools() else 1
    given = list(argv if argv is not None else sys.argv[1:])
    if not a.dry_run:
        refresh_layout()
    again = through_install_sh(a, given)
    if again:
        start_install_sh(again)
    print("OpenSmash setup (Linux)")
    print(f"  {ROOT}")
    if a.dry_run:
        print("  dry run: saying what each step would do, doing nothing")
    try:
        if step_update(a):
            step("Starting the updated installer")
            args = [x for x in given if x != "--no-update"]
            script = os.path.join(ROOT, "install-opensmash.sh")
            if os.path.isfile(script):   # (what the new version asks or needs before this file: the container)
                start_install_sh(["bash", script, *args, "--no-update"])
            os.execv(sys.executable, [sys.executable, "-u", os.path.join(ROOT, "tools", "linux", "install_linux.py"),
                                      *args, "--no-update"])
        if a.update_only:
            step("[7/8] The OpenSmash launcher")   # (its own name: its time stood under "Get the newest OpenSmash")
            step_opensmash_launcher(a)   # (the launcher's Update: a launcher of the updated sources, or a newer release's)
            print("Update done." if not a.dry_run else "")
            return 0
        step_check_pc()
        step_packages(a)
        step_python(a)
        if a.dry_run and not os.path.isfile(venv_python()):
            print("\n(dry run) the later steps need OpenSmash's Python; stopping here")
            return 0
        step_parts(a)
        files = step_files(a)
        step_launchers(a)
        built = step_build(a, files)
        python_optional_said()
        if not built:
            print("\nSetup done.")
        elif shaders_follow():
            step_shaders()
        else:   # (the launcher makes the shaders itself, or OPENSMASH_SHADERS_AUTO=0)
            print("\nThe game is built. Its shaders are made next, or at the first start, before the menu.")
        return 0
    except Stop as e:
        python_optional_said()
        print(f"\nERROR: {e}")
        return 1
    except KeyboardInterrupt:
        python_optional_said()   # (its pip was stopped by the same Ctrl+C)
        print("\nStopped. Run bash install-opensmash.sh again to carry on from here.")
        return 1


if __name__ == "__main__":
    sys.exit(main())
