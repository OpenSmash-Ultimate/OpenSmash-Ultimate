"""The Linux build kit (deps/linux-kit, made by make_kit.py): clang, headers and libraries for a system whose packages
OpenSmash does not add to (Bazzite, Silverblue, SteamOS). install_linux.py puts it there only when the packages are missing;
where it is, the build uses it. SSBU_KIT=0: as if it were not there."""
import hashlib
import os
import sys

VERSION = "test1"
NAME = f"opensmash-linux-kit-{VERSION}-x86_64.tar.xz"
SHA256 = "457ab970793eacfabe8c32589cff6178668641ae0a8387bda316c160dd9cba28"
URL = "https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/download/linux-kit-test1/" + NAME   # ("": only a file already in deps/linux-toolchain/downloads or SSBU_KIT_FILE is used)
STAMP = "version.txt"
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FOLDER = os.path.join(REPO, "deps", "linux-kit")
SYSROOT = os.path.join(FOLDER, "sysroot")
LLVM = os.path.join(FOLDER, "llvm", "bin")
PARSERS = os.path.join(FOLDER, "vkd3d-gen")
SDL2 = "libSDL2-2.0.so.0"
SDL2_LIB = os.path.join(SYSROOT, "usr", "lib", "x86_64-linux-gnu", SDL2)


def digest(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def archive():
    """The kit's file on this PC, or where it is downloaded to."""
    return os.environ.get("SSBU_KIT_FILE") or os.path.join(REPO, "deps", "linux-toolchain", "downloads", NAME)


def offered():
    """Whether this PC can have the kit: it has it, its file is there, or it can be downloaded."""
    return os.environ.get("SSBU_KIT") != "0" and (here() or bool(URL) or os.path.isfile(archive()))


def here():
    """Whether the kit is there, whole and of this version (its stamp is unpacked last), and not switched off."""
    if not sys.platform.startswith("linux") or os.environ.get("SSBU_KIT") == "0" or os.environ.get("SSBU_LLVM_BIN"):
        return False
    try:
        with open(os.path.join(FOLDER, STAMP)) as f:
            return f.read().strip() == VERSION
    except OSError:
        return False


def parsers_of():
    """The vkd3d whose parsers are in the kit ("vkd3d-2.1"), or None."""
    try:
        with open(os.path.join(PARSERS, "vkd3d.txt")) as f:
            return f.read().strip()
    except OSError:
        return None
