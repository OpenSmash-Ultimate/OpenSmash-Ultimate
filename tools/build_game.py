#!/usr/bin/env python3
"""Build the game from your own files in one go: what OpenSmash.exe runs to build it.

Usage:
  build_game.py [--game <dir>] [--keys <dir>] [--firmware <dir> | --no-firmware] [--jobs N] [--prepare-only]
  build_game.py --check

It does the setup guide's steps (docs/BUILDING.md) one after the other and stops at the first
that fails, saying why. A step whose result is already there is skipped, so running it again
carries on where it stopped. --check does the first step only (the installer uses it);
--prepare-only all but the last.

The game must be version 13.0.5 (tools/game_version.py): step 4 checks the program, step 6 the
game data, and anything else stops with what to do. A folder set up from another version before
(dump/exefs/main isn't 13.0.5's) is set up again from the game folder once that has 13.0.5: what
the game files made is cleared first (reset_game_files); the save and the settings stay.
  1. tools     Python 3.10 or newer, and clang-cl (found by tools/cc.py: deps\\llvm with deps\\msvc
               from tools/msvc_deps.py, else Visual Studio's) building and running a test program
               with the libraries the game links; it says which toolchain that was. With none
               that works, it gets one that needs no Visual Studio (tools/msvc_deps.py): it asks
               about Microsoft's license terms here, downloads in the background while steps 3
               to 8 run (from the end of step 2: the packages), and waits for it at step 9
  2. packages  requirements.txt, installed with pip unless they are already
  3. folders   where the game files, keys and firmware are: asked (the answers are the defaults
               next time, in dump/build_folders.txt) unless --game, --keys, --firmware say. The
               firmware is optional: it is only for the fonts (step 5)
  4. program   the Program NCA among the game folder's files (tools/gamefiles.py: the guide's
               folder, an emulator's installed-content folder, an update .nsp; of base and
               update, the update's); its ExeFS into dump/exefs, checked to be 13.0.5's (the
               main module's build id), and which game files it came from into
               dump/game_source.txt - a later run with a game folder holding other files of the
               game stops rather than mix the two
  5. fonts     the .bfttf fonts of every firmware NCA into dump/fonts (or the six from a fonts
               folder in the game folder). Without a firmware (--no-firmware, or none answered):
               nothing, the game uses the open fonts of third_party/fonts_open in their place
               (runtime/hle_pl.c), and dump/fonts.none says so, so the firmware isn't asked for
               again; --firmware later takes its fonts after all
  6. data      dump/modules/romfs.cfg: the game folder's romfs.bin, checked and set by
               tools/Configure-Game-Data.ps1; without one, the program NCA's own RomFS, read in
               place when it is decrypted (tools/nca.py romfs-cfg), else decrypted first into
               dump/modules (tools/nca.py decrypt); an update's, which is a patch, is applied
               over the base's next to it (tools/update.py apply: a layered romfs.cfg); then
               data.arc's version is checked to be 13.0.5's (tools/arc.py data_version)
  7. dlc       dump/modules/aoc.cfg from the game folder's dlc folder (DLC .nsp files, or
               installed content), or from the DLC installed next to the game (an emulator's)
  8. fighters  the fighter modules in data.arc into dump/nro (tools/arc.py nro, which skips the
               ones there already)
  9. build     build/ssbu.exe (tools/recomp.py all), unless it is newer than everything it is
               made from and compiled for today's instruction set (tools/isa.py: avx2, or
               x86-64-v2 on a processor without AVX2; step 1 says which); --jobs defaults to what
               the installed RAM allows: 4 under 16 GB, 8 with 16 GB, 16 with 32 GB or more;
               --game-dll links the game's modules into a library of their own beside the
               program (build/ssbu_game.dll; tools/game_dll.py), which the program loads

On Linux (what install-opensmash.sh runs), step 1 checks clang, lld, bison and flex, the parts
tools/linux/toolchain.py names, and a test link with SDL2, libopus and libvpx; step 9 builds
build-linux/ssbu: the C generated into build/ (tools/recomp.py all --generate-only), compiled and
linked for Linux (tools/linux/build_vkd3d.py once, then tools/linux/build_linux.py).

On macOS (what Install OpenSmash.command runs), step 1 checks the Command Line Tools
(tools/mac/toolchain.py), SDL3.framework in deps/SDL3 and the codecs' sources, and builds and runs
a test program as the game is built: C++ exceptions through C, SDL3, a Metal device, then compiles
the runtime's sources for their errors against the SDK (an older SDK lacks parts of them); step 9
builds build-mac/OpenSmash.app: the C generated into build/ (tools/mac/gen_mac.py all:
recomp.py's), compiled and linked for macOS (tools/mac/build_mac.py), with the Mac kept awake
meanwhile.
"""
import argparse
import atexit
import contextlib
import errno
import filecmp
import hashlib
import importlib.util
import os
import platform
import re
import shlex
import shutil
import signal
import struct
import subprocess
import sys
import tempfile
import threading
import time

TOOLS = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, TOOLS)
import again  # noqa: E402
import patient  # noqa: E402
ROOT = os.path.dirname(TOOLS)
# the system the game is built for, on it: Windows, Linux (tools/linux) or macOS (tools/mac)
HOST = "linux" if sys.platform.startswith("linux") else "macos" if sys.platform == "darwin" else "windows"
LINUX, MACOS = HOST == "linux", HOST == "macos"
DUMP = os.path.join(ROOT, "dump")
EXEFS = os.path.join(DUMP, "exefs")
FONTS = os.path.join(DUMP, "fonts")
MODULES = os.path.join(DUMP, "modules")
EXE = os.path.join(ROOT, "build-linux", "ssbu") if LINUX else \
    os.path.join(ROOT, "build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu") if MACOS else os.path.join(ROOT, "build", "ssbu.exe")
SAVED = os.path.join(DUMP, "build_folders.txt")
SOURCE = os.path.join(DUMP, "game_source.txt")   # which game and version dump/ was set up from


def check_dir():
    """Where the tool checks build and run their test programs: in this folder (build/), not the system's temporary
    folder, which can be mounted noexec (a Docker container's /tmp: the test program could not run, #560)."""
    d = os.path.join(ROOT, "build", "checks")
    os.makedirs(d, exist_ok=True)
    return d


@contextlib.contextmanager
def check_folder():
    """A new folder in check_dir(), taken away after the check as far as Windows lets it: the test program was just made, and an
    antivirus that still read it ended the whole build (0.6.4, WinError 32). What stays goes at the next check."""
    d, start = check_dir(), "opensmash-check-"
    for old in os.listdir(d):
        path = os.path.join(d, old)
        with contextlib.suppress(OSError):   # (gone already)
            if old.startswith(start) and time.time() - os.path.getmtime(path) > 3600:   # (not one of a check that is running)
                shutil.rmtree(path, ignore_errors=True)
    tmp = tempfile.mkdtemp(prefix=start, dir=d)
    try:
        yield tmp
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


EXEFS_FILES = ("main", "main.npdm", "rtld", "sdk", "subsdk0")
FONT_FILES = ("nintendo_udsg-r_std_003.bfttf", "nintendo_udsg-r_org_zh-cn_003.bfttf",
              "nintendo_udsg-r_ext_zh-cn_003.bfttf", "nintendo_udjxh-db_zh-tw_003.bfttf",
              "nintendo_udsg-r_ko_003.bfttf", "nintendo_ext_003.bfttf")
# the open fonts the game uses in place of each firmware font that isn't there (runtime/hle_pl.c, which
# finds them from dump/modules: ../../third_party/fonts_open), and what they make of the game (their README.md)
OPEN_FONTS = os.path.join(ROOT, "third_party", "fonts_open")
OPEN_FONT_FILES = tuple(n[:-len(".bfttf")] + ".ttf" for n in FONT_FILES)
WITH_OPEN_FONTS = ("Latin text is in Open Sans and Source Sans Pro instead of the console's typefaces; Chinese, Japanese "
                   "and Korean text and most symbols are missing; the button icons come from yuzu's icon font. Fights are "
                   "not affected.")
PROGRAM = 0   # an NCA's content type (nca.py info's type=Program)


class Failed(Exception):
    """A step that cannot go on; the message says why and what to do."""


class CompilerGone(Failed):
    """The compiler disappeared while the build used it (tools/again.py GONE)."""


def log(msg=""):
    try:
        print(msg, flush=True)
    except UnicodeEncodeError:   # (BFDDE6B5: a name the console's code page cannot write, a DLC file's: replaced)
        enc = getattr(sys.stdout, "encoding", None) or "ascii"
        print(str(msg).encode(enc, "replace").decode(enc), flush=True)


def shown(path):
    """A path as this system writes it (the messages name them the Windows way)."""
    return path.replace("\\", "/") if LINUX or MACOS else path


def run_tool(args):
    """The exit code of a command. (Windows) A tool of ours goes through tools/again.py: begun again when another program had a file it
    needed, and once more, whole, after a value that cannot be."""
    ours = os.name == "nt" and len(args) > 1 and args[0] == sys.executable and args[1].endswith(".py")
    return subprocess.run([args[0], os.path.join("tools", "again.py"), *args[1:]] if ours else args, cwd=ROOT).returncode


def run(args, failure, by_code=None):
    """Run a tool from the port's folder, showing its command; `failure` explains a failed run (by_code {exit code: text}:
    one that ended with that code)."""
    log("  " + subprocess.list2cmdline(["python" if a == sys.executable else a for a in args]))
    code = run_tool(args)
    if code:
        import disk_room
        if code == again.KEPT:
            raise Failed("Another program has a file of OpenSmash open (the message above names it). Close it, or wait until an antivirus is "
                         "done, then go on: it carries on where it stopped.")
        if code == again.VIRUS:
            raise Failed("An antivirus blocked a file of OpenSmash (the message above names it). If you trust OpenSmash, restore the file in the "
                         "antivirus's protection history, then go on: it carries on where it stopped.")
        if code == again.POLICY:
            raise Failed("Windows' application control (Smart App Control) blocked a program of OpenSmash (the message above names it). It has no "
                         "exception for one program: OpenSmash cannot be built or played while it is on.")
        if code == again.GONE:
            raise CompilerGone("An antivirus blocked deps\\llvm\\bin\\clang-cl.exe (the compiler was there and was taken away). If you trust OpenSmash, "
                               "restore the file in the antivirus's protection history, then go on: it carries on where it stopped.")
        raise Failed((by_code or {}).get(code) or
                     (disk_room.said(ROOT) or (disk_room.FULL if MACOS else None) if code == disk_room.EXIT else None) or failure)


# ---- what the steps decide by (also tested: tests/test_build_game.py) ---------------------
def pick_program(ncas):
    """The program to build from, of [(path, content type, title id)]: the one Program NCA, or
    of two, the update's (its title id ends in 800) - gamefiles.pick_program's rule."""
    import gamefiles
    contents = [{"path": path, "name": os.path.basename(path), "container": None, "content_id": None,
                 "type": "program" if kind == PROGRAM else "other", "title_id": f"{title:016X}",
                 "app": f"{gamefiles.app_of(title):016X}", "kind": gamefiles.kind_of(title), "version": None}
                for path, kind, title in ncas]
    try:
        return gamefiles.pick_program(contents)["path"]
    except gamefiles.Error as e:
        raise Failed(str(e))


def marker_applies(marker):
    """Whether a requirement's environment marker holds here: the python_version comparisons
    requirements.txt uses (`python_version < "3.14"`), joined by `and`; anything else: yes."""
    here = tuple(sys.version_info[:2])
    for clause in marker.split(" and "):
        m = re.match(r'\s*python_version\s*(<=|>=|==|!=|<|>)\s*"(\d+)\.(\d+)"\s*$', clause)
        if not m:
            continue
        op, want = m.group(1), (int(m.group(2)), int(m.group(3)))
        holds = {"<": here < want, "<=": here <= want, ">": here > want, ">=": here >= want,
                 "==": here == want, "!=": here != want}[op]
        if not holds:
            return False
    return True


def dlc_folder(game, rec, contents):
    """Where the DLC is: the game folder's dlc folder; else the game folder itself, when DLC of
    this game is next to the game (an emulator's installed content, loose .nsp files); else None."""
    dlc = os.path.join(game, "dlc")
    if os.path.isdir(dlc):
        return dlc
    return game if any(c["kind"] == "dlc" and c["app"] == rec["app"] for c in contents) else None


def jobs_for_ram(gb):
    """recomp.py's --jobs for this much installed RAM, as the setup guide's build step says."""
    return 16 if gb >= 32 else 8 if gb >= 16 else 4


def jobs_for_pc(gb, cpus, budget=True):
    """(compilers at a time, processes writing the C at a time) for this much RAM and this many processor
    threads. The writers are jobs_for_ram's, as before. The compilers too without tools/ladder.py's memory
    budget (SSBU_COMPILE_MEMORY_MB=0); with it they are as many as the processor has threads, up to 16 and to
    what the RAM less 3 GB holds of usual files (0.6 GB each): the budget keeps the few files with very long
    functions from being compiled all at once, which is what the old numbers left room for. Measured on 6
    cores / 12 threads, 16 GB: 12 compilers finish the same files 17 % sooner than 8."""
    old = jobs_for_ram(gb)
    if not budget:
        return old, old
    return max(old, min(cpus or old, 16, int((gb * 1024 - 3072) // 600))), old


def romfs_cfg_ok(cfg):
    """romfs.cfg is there, and so are the files it reads (plain: the file, then the offset;
    layered: the layer map, then its sources - nca.RomfsImage)."""
    try:
        with open(cfg, encoding="utf-8-sig", errors="replace") as f:
            lines = [l.strip() for l in f if l.strip()]
    except OSError:
        return False
    files = lines[1:] if lines[:1] == ["layered"] else lines[:1]
    if not files or not all(os.path.isfile(p) for p in files):
        return False
    import nca
    try:
        nca.crypt_lines(nca.crypt_file(cfg))
    except OSError:
        pass
    except nca.CryptDamaged as e:   # (cut short or changed: the data is set up again)
        log(f"  {e}")
        return False
    try:
        for path in nca.replaced(cfg):   # (another file under the same name: the game refuses it, and only a set-up ends that)
            log(f"  {path} is not the file the game's data was set up with any more")
            return False
    except (OSError, ValueError) as e:
        log(f"  a file the game's data is read from can't be read: {e}")
        return False
    return True


def moved_plain_copy(path, modules):
    """(a folder moved or copied) path, the plain copy of an .nsz in some dump/nsz that is not there, as the same file in this
    folder's own dump/nsz when it is there; else None. Never a player's file: only what lies in our dump/nsz is taken."""
    parts = [p for p in re.split(r"[\\/]+", path) if p]
    if len(parts) < 4 or [p.lower() for p in parts[-3:-1]] != ["dump", "nsz"] or os.path.lexists(path):
        return None
    here = os.path.join(os.path.dirname(os.path.abspath(modules)), "nsz", parts[-1])
    return here if os.path.isfile(here) and not os.path.islink(here) else None


def relocate_plain_copies(modules):
    """The same for the plain copy of a game given as an .nsz (dump/nsz), which the game's data is read from in place: romfs.crypt and
    the cfgs name it, and the runtime matches the two names, so both are changed. Cut short anywhere, the next run ends it: romfs.crypt
    has the new place beside the old one first, the cfgs follow, and only then the old lines go (as OpenSmash.Core GameSource.cs
    Relink, which does it for the launcher). A file that is not the same data is not taken. Returns the cfgs rewritten."""
    crypt = os.path.join(modules, "romfs.crypt")
    if not os.path.isfile(crypt):
        return []
    import nca
    try:
        lines = nca.crypt_lines(crypt)
    except (OSError, nca.CryptDamaged):   # (damaged: romfs_cfg_ok says so)
        return []
    if any("\ufffd" in l for l in lines):   # (a name that is not UTF-8 would not be written back as it was)
        return []
    named = {l.split("\t")[0] for l in lines if "\t" in l}
    moved = {n: here for n in sorted(named) for here in [moved_plain_copy(n, modules)] if here}
    texts = {}
    for name in ("romfs_base.cfg", "romfs_vanilla.cfg", "romfs.cfg"):   # (romfs.cfg last: it is what the game reads)
        try:
            with open(os.path.join(modules, name), encoding="utf-8-sig") as f:
                texts[name] = f.read().splitlines()
        except FileNotFoundError:
            continue
        except (OSError, UnicodeDecodeError):   # (it may name the file too, and romfs.crypt's lines for it must not go then)
            return []
    done = []
    for old, here in moved.items():
        def of(line, path):
            return "\t" in line and nca._same(line.split("\t")[0]) == nca._same(path)
        own = [l.split("\t", 1)[1] for l in lines if of(l, old)]
        regions = [(int(p[0]), int(p[1]), int(p[2]), bytes.fromhex(p[3]), bytes.fromhex(p[4])) for p in (r.split("\t") for r in own) if len(p) == 5]
        at = next((int(t[1]) for t in ([l.strip() for l in x] for x in texts.values())
                   if len(t) > 1 and t[1].isdigit() and nca._same(t[0]) == nca._same(old)), None)
        try:   # (long enough, and the data's header where the cfg has it: its size, 0x50)
            if not regions or os.path.getsize(here) < max(r[1] for r in regions):
                continue
            if at is not None:
                with contextlib.closing(nca.open_source(here, {nca._same(here): regions})) as f:
                    f.seek(at)
                    if f.read(8) != (0x50).to_bytes(8, "little"):
                        log(f"  {here} is not the file the game's data was set up with: left out")
                        continue
        except OSError:
            continue
        try:
            keep = crypt + ".before-move"
            if not os.path.exists(keep):
                shutil.copyfile(crypt, keep)
            lines = [l for l in lines if not of(l, here)] + [f"{here}\t{r}" for r in dict.fromkeys(own)]
            nca.write_crypt(crypt, lines)
            for name, text in texts.items():
                new = [here if l.strip() and nca._same(l.strip()) == nca._same(old) else l for l in text]
                if new == text:
                    continue
                cfg = os.path.join(modules, name)
                if not os.path.exists(cfg + ".before-move"):
                    shutil.copyfile(cfg, cfg + ".before-move")
                with open(cfg + ".tmp", "w", encoding="utf-8", newline="\n") as f:
                    f.write("\n".join(new) + "\n")
                os.replace(cfg + ".tmp", cfg)
                texts[name] = new
                done.append(name)
            lines = [l for l in lines if not of(l, old) or of(l, here)]
            nca.write_crypt(crypt, lines)
        except OSError as e:
            log(f"  the game's data names its file by its old place and that could not be written ({e})")
            break
        log("  the folder was moved or copied: the game's data is read from the plain copy in dump\\nsz here now")
    return done


RELOCATED_CFGS = ("romfs.cfg", "romfs_base.cfg", "romfs_vanilla.cfg")


def moved_path(path, modules):
    """(a folder moved or copied) path, a file of some dump/modules folder that is not there, as the same file in
    modules when it is there; else None. Only dump/modules' own files: the game's files elsewhere are not guessed
    (as the runtime: runtime/hle_fs.c rom_file_open)."""
    parts = [p for p in re.split(r"[\\/]+", path) if p]
    at = None
    for i in range(len(parts) - 2):
        if parts[i].lower() == "dump" and parts[i + 1].lower() == "modules":
            at = i + 2
    if at is None or at >= len(parts):
        return None
    candidate = os.path.join(modules, *parts[at:])
    return candidate if os.path.isfile(candidate) else None


def windows_text(raw):
    """The lines of a cfg written in Windows' own code page (0.6.4 and before, when a name in it has a letter such as "é": the
    game found the dump/modules files by itself, the tools stopped on it), when every file they name is there; else None."""
    if os.name != "nt":
        return None
    try:
        lines = raw.decode("mbcs").splitlines()
    except UnicodeDecodeError:
        return None
    files = [l.strip() for l in lines if l.strip() and l.strip() != "layered" and not l.strip().isdigit()]
    return lines if files and all(os.path.isfile(f) for f in files) else None


def relocate_cfgs(modules=None, env=os.environ):
    """(SSBU_RELOCATE_CFG, on unless 0) The game data's cfgs (romfs.cfg, romfs_base.cfg, romfs_vanilla.cfg) name their
    files by full path. In a folder that was moved, or copied from another PC, the dump/modules files they name are
    under the old path: the game finds them anyway (runtime/hle_fs.c), but step 3 called the game data not set up
    (romfs_cfg_ok) and asked for the game files again - which the update's build cannot ask: "There is no folder ..."
    on 0.5.5's first day (17 PCs with a copied folder, BFDDE6B5/E21F9FFE). Each such line is pointed at this folder's
    dump/modules, when the file is there; the cfg as it was is kept beside it (<name>.before-move). Returns the cfgs
    rewritten. SSBU_RELOCATE_CFG=0: nothing changed, as before. The plain copy of an .nsz in dump/nsz: relocate_plain_copies."""
    if env.get("SSBU_RELOCATE_CFG", "").strip() == "0":
        return []
    modules = modules or MODULES
    done = relocate_plain_copies(modules)
    # (files read in place from the game's own encrypted file: romfs.crypt names them as romfs.cfg does, and the
    # runtime matches the two names - such a line is never rewritten, or its decryption would be lost)
    crypt = set()
    try:
        with open(os.path.join(modules, "romfs.crypt"), encoding="utf-8", errors="replace") as f:
            crypt = {os.path.normcase(l.split("\t")[0].strip()) for l in f.read().splitlines() if "\t" in l}
    except OSError:
        pass
    for name in RELOCATED_CFGS:
        cfg = os.path.join(modules, name)
        try:
            with open(cfg, "rb") as f:
                raw = f.read()
        except OSError:
            continue
        try:   # (strict: a cfg in another encoding is left as it is, so no other line of it is changed by the rewrite)
            lines = raw.decode("utf-8-sig").splitlines()
            other = raw.startswith(b"\xef\xbb\xbf")   # (an editor's mark before the first word: the game does not know the word then)
        except UnicodeDecodeError:
            lines, other = windows_text(raw), True
            if lines is None:
                if b"modules" in raw:
                    log(f"  dump\\modules\\{name} is not UTF-8 text: left as it is")
                continue
        changed = False
        out = []
        for line in lines:
            text = line.strip()
            if (text and text != "layered" and not text.isdigit() and not os.path.isfile(text)
                    and os.path.normcase(text) not in crypt):
                moved = moved_path(text, modules)
                if moved:
                    out.append(moved)
                    changed = True
                    continue
            out.append(line)
        if not changed and not other:
            continue
        try:
            keep = cfg + ".before-move"
            if not os.path.exists(keep):
                shutil.copyfile(cfg, keep)
            with open(cfg + ".tmp", "w", encoding="utf-8", newline="\n") as f:
                f.write("\n".join(out) + "\n")
            os.replace(cfg + ".tmp", cfg)
            done.append(name)
            log(f"  dump\\modules\\{name}: the folder was moved or copied: its files are named by their place here now" if changed
                else f"  dump\\modules\\{name}: the same files, written as UTF-8 text now")
        except OSError as e:
            log(f"  dump\\modules\\{name} names its files by their old place and could not be written ({e})")
    return list(dict.fromkeys(done))


def aoc_done(modules=None):
    """The DLC step is done: aoc.cfg is there, or step 7 found no DLC (aoc.none)."""
    modules = modules or MODULES
    return os.path.exists(os.path.join(modules, "aoc.cfg")) or os.path.exists(os.path.join(modules, "aoc.none"))


def fonts_done():
    """The font step is done: the firmware's fonts are in dump/fonts, or there was no firmware and the
    game uses the open fonts (dump/fonts.none)."""
    return not missing_fonts(FONTS) or os.path.exists(FONTS + ".none")


def prepared():
    """Everything step 3 to 8 make from the game files is there: the program (13.0.5's), the
    fonts (or the open ones), the game data's cfg (and the files it reads) and the DLC step. Then
    the game files are not asked for."""
    relocate_cfgs()   # (a moved or copied folder: SSBU_RELOCATE_CFG)
    return (not [n for n in EXEFS_FILES if not os.path.isfile(os.path.join(EXEFS, n))]
            and old_folder_version() is None
            and fonts_done() and romfs_cfg_ok(os.path.join(MODULES, "romfs.cfg")) and romfs_checked() and aoc_done())


def old_folder_version():
    """The game version this folder was set up from, when that isn't 13.0.5, for a person
    ("version 11.0.0", or "another version"); else None: nothing set up yet, or 13.0.5."""
    import game_version
    main = os.path.join(EXEFS, "main")
    if not os.path.isfile(main):
        return None
    build_id = game_version.main_build_id(main)
    if build_id == game_version.MAIN_BUILD_ID:
        return None
    name = game_version.build_name(build_id)
    return f"version {name}" if name else "another version"


def reset_game_files():
    """Clear what the game files made in this folder, so that steps 4 to 9 make it again from
    13.0.5's: the program, the game data's cfg and what the update made for it, the DLC step, the
    fighters and the game built from them. The save, the settings, the folders asked in step 3,
    the fonts, a decrypted base (the update is applied over it again) and the prepared shaders
    stay; so do the modules' build folders, built again where their build id changed."""
    gone = [EXEFS, os.path.join(DUMP, "nro"), SOURCE, os.path.join(ROOT, "version.txt"),
            os.path.join(ROOT, "module_bases.txt"), EXE]
    if os.path.isdir(MODULES):
        gone += [os.path.join(MODULES, n) for n in os.listdir(MODULES) if not n.startswith("base-")]
    for path in gone:
        if os.path.isdir(path):
            shutil.rmtree(path)
        elif os.path.exists(path):
            os.remove(path)


def missing_packages(requirements):
    """The packages of a requirements file that are not installed."""
    from importlib import metadata
    missing = []
    with open(requirements, encoding="utf-8") as f:
        for line in f:
            name = re.split(r"[\s;<>=!~\[#]", line.strip(), maxsplit=1)[0]
            if not name or name.startswith("-"):
                continue
            if ";" in line and not marker_applies(line.split(";", 1)[1].split("#")[0]):
                continue
            try:
                metadata.version(name)
            except metadata.PackageNotFoundError:
                missing.append(name)
    return missing


# ---- the steps ------------------------------------------------------------------------------
def check_tools(fetch=True, accept=False):
    """Step 1. On Windows with no working compiler, `fetch` (the build, not --check) gets one that
    needs no Visual Studio (tools/msvc_deps.py): Microsoft's license terms are asked now, and the
    CompilerDownload returned downloads it while the game files are prepared (its start() after
    step 2, its finish() at step 9). accept (--accept-license): they were accepted already. Otherwise None."""
    if sys.version_info < (3, 10):
        raise Failed(f"this is Python {sys.version.split()[0]}: OpenSmash needs Python 3.10 or newer "
                     + ("(Install OpenSmash.command makes deps/venv with one: docs/MACOS.md)." if MACOS else "(setup guide step 3)."))
    log(f"  Python {sys.version.split()[0]}: {sys.executable}")
    if not MACOS:
        log("  instruction set: {}: {}".format(*instruction_set()))
    if LINUX:
        check_linux_tools()
        return None
    if MACOS:
        if os.environ.pop("SSBU_TOOLS_CHECKED", "") == "1":   # (Install OpenSmash.command's step 5, a moment ago)
            log("  the compiler, SDL3 and Metal: checked above")
        else:
            check_mac_tools()
        return None
    import cc
    problem = windows_compiler_problem(cc)
    if not problem:
        return None
    if os.environ.get("SSBU_COMPILER_CHECK_SOFT") == "1" and not os.environ.get("SSBU_CLANG"):
        # (the installer's, after a release's update whose check failed on a PC where this compiler built the game:
        # install_opensmash.ps1 Test-SoftCompilerCheck. Nothing downloaded; a compile that fails says why.)
        log(f"  the compiler check failed; going on, as the update's build may compile nothing: {problem.splitlines()[0]}")
        major, _version = cc.clang_version(cc.CLANG)
        if (major and major < cc.MIN_CLANG) or not cc.WINSYSROOT:
            # (cc.want_newer: one of ours once something is to be compiled, build_with_newer. 0.6.4: also in place of a Visual Studio
            # whose Windows SDK is gone, "'windows.h' file not found": the whole game's C failed instead. Ours was mended already.)
            os.environ["SSBU_COMPILER_OLD"] = "1"
        return None
    if not fetch or os.environ.get("SSBU_CLANG"):
        raise Failed(problem)
    log(f"  {problem.splitlines()[0]}")
    return CompilerDownload.ask(broken=bool(cc.WINSYSROOT), accept=accept)


def instruction_set():
    """(target, why): what the game is compiled for on Windows and Linux (tools/isa.py), or Failed for
    an SSBU_ISA that names none, or for a processor below x86-64-v2 unless SSBU_ISA chose."""
    import isa
    try:
        target, told, why = isa.target(os.path.dirname(EXE))
    except SystemExit as e:
        raise Failed(str(e))
    features = isa.cpu_features()
    if not told and features is not None and isa.best(features) is None:
        raise Failed(f"this PC's processor lacks {', '.join(isa.missing('x86-64-v2', features))}, which OpenSmash needs "
                     "(at the least SSE4.2 and POPCNT: x86-64-v2, Intel processors since 2008 and AMD since 2011).")
    return target, why


def windows_compiler_problem(cc):
    """Why cc's compiler can't build the game, or None (and its lines logged): it is tried on a
    test program now, as the generated C is compiled long after the build starts: compiled as the
    game's C is, linked with cc.link's command (every library the game links), and run."""
    clang = cc.CLANG if os.path.isfile(cc.CLANG) else shutil.which(cc.CLANG)
    if not clang:
        return ("No compiler (clang-cl.exe) was found. OpenSmash.exe gets one by itself (or python "
                "tools\\msvc_deps.py install), or install Visual Studio with Desktop development with C++ and C++ Clang tools "
                "for Windows (setup guide step 4).")
    major, version = cc.clang_version(clang)
    if major and major < cc.MIN_CLANG:
        return (f"The compiler on this PC is too old: {version} ({cc.TOOLCHAIN}). OpenSmash needs clang {cc.MIN_CLANG} or newer. " +
                ("The setting SSBU_CLANG names it: remove that setting, or name a newer one." if os.environ.get("SSBU_CLANG") else
                 "OpenSmash.exe gets one of its own by itself (or python tools\\msvc_deps.py install); the old one can stay."))
    if cc.WINSYSROOT:
        fix = "Set it up again: python tools\\msvc_deps.py remove, then python tools\\msvc_deps.py install (setup guide step 4)."
    else:
        fix = ("Check that Visual Studio has Desktop development with C++ (with a Windows SDK) and C++ Clang tools "
               "for Windows (setup guide step 4).")
    with check_folder() as tmp:
        src, obj, rsp, exe = (os.path.join(tmp, "check" + ext) for ext in (".c", ".obj", ".rsp", ".exe"))
        with open(src, "w") as f:
            f.write("#include <windows.h>\n#include <stdio.h>\n#include <d3d11.h>\n#include <d3dcompiler.h>\n"
                    "double rounded(double x) { return __builtin_roundeven(x); }\n"   # (the generated C's: cc.MIN_CLANG)
                    "int main(void) { printf(\"%lu %d\\n\", GetCurrentProcessId(), D3DCompile != 0); return 0; }\n")
        r = subprocess.run([clang, "/c", *cc.CFLAGS, src, "/Fo" + obj], capture_output=True, text=True)
        if not r.returncode:
            cc.write_response_file(rsp, [obj])
            r = subprocess.run(cc.link_command(rsp, exe), capture_output=True, text=True)
        if r.returncode:
            return f"{clang} could not build a test program. {fix}\n" + (r.stdout + r.stderr)[-2000:]
        r = subprocess.run([exe], capture_output=True, text=True)
        if r.returncode:
            return f"the test program {clang} built does not run. {fix}\n" + (r.stdout + r.stderr)[-1000:]
    log(f"  clang-cl ({version}): {clang}")   # (the version first: a tester's log is sent with the paths taken out)
    log(f"  toolchain: {cc.TOOLCHAIN}")
    return None


class CompilerFailed(Failed):
    """No compiler could be had (exit status COMPILER_FAILED: the installer then tries its other ways)."""


COMPILER_FAILED = 3
NEED_LICENSE = "__OPENSMASH_NEED_LICENSE__"


def build_with_newer(recomp, accept):
    """run(*recomp), the game's build. In an update whose compiler is too old (SSBU_COMPILER_OLD) it stops before the
    first compile: then our own compiler is downloaded, as an install does, and it runs again (every object of the old
    compiler is compiled again: their keys name it). Without the download it goes on with the old one, and says so.
    A compiler that disappears during the build is got again the same way, once (the same version: what is compiled stays). So is one
    that is not ours and crashes on a file each time (cc.others)."""
    import cc
    args, failure, by_code = recomp
    old, crashed = "the compiler is too old for this update", "the compiler on this PC crashed"
    try:
        return run_linked(args, failure, {**by_code, cc.COMPILER_OLD: old, cc.COMPILER_CRASHED: crashed})
    except CompilerGone as e:
        if os.environ.get("SSBU_CLANG"):   # (the player's own choice: not replaced)
            raise
        gone = e
        log("  the compiler disappeared during the build: getting it again, once")
    except Failed as e:
        if str(e) not in (old, crashed):
            raise
        gone = None
        if str(e) == crashed:
            log(f"  this PC's compiler ({cc.others()}) cannot build the game: getting OpenSmash's own, once")
    os.environ.pop("SSBU_COMPILER_OLD", None)
    major, version = cc.clang_version(cc.CLANG)
    import msvc_deps
    accept = accept or bool((msvc_deps.read_record(msvc_deps.MSVC_DIR) or {}).get("license_accepted"))
    if not accept and not can_ask() and os.environ.get("OPENSMASH_ASKS_LICENSE") == "1":
        # (the launcher's update: it reads this line, asks, and runs the update again with the answer)
        print(NEED_LICENSE, flush=True)
        raise Failed("The update needs a newer compiler, and for it your answer to Microsoft's license terms.")
    try:
        if not accept and not can_ask():
            raise Failed("Microsoft's license terms were not accepted")
        download = CompilerDownload.ask(accept=accept)
        download.start()
        download.finish()
    except Failed as e:
        if gone:
            log(f"  it could not be put back: {str(e).splitlines()[0]}")
            raise gone from e
        log(f"  no newer compiler: {str(e).splitlines()[0]}")
        if not major or major >= cc.MIN_CLANG:   # (not old: broken)
            raise Failed(f"The compiler on this PC does not work, and OpenSmash's own could not be downloaded: {str(e).splitlines()[0]}. Open "
                         "Setup and press Set up and build again.") from e
        log(f"  WARNING: going on with {version}, older than the clang {cc.MIN_CLANG} OpenSmash needs. Mods may stop working: "
            "ARCropolis, which loads them, does not compile with it. To mend it, open Setup and press Set up and build again.")
    return run_linked(args, failure, by_code)


def run_linked(args, failure, by_code):
    """run, again when the link stopped at objects that were removed for it (cc.LINK_AGAIN, tools/objcheck.py), twice at most."""
    import cc
    again_text = "the link is done again"
    for _try in range(2):
        try:
            return run(args, failure, {**by_code, cc.LINK_AGAIN: again_text})
        except Failed as e:
            if str(e) != again_text:
                raise
        log("  what the linker could not use is made again")
    return run(args, failure, {**by_code, cc.LINK_AGAIN: by_code.get(cc.LINK_FAILED, failure)})


class CompilerDownload:
    """The compiler without Visual Studio (tools/msvc_deps.py: LLVM, and Microsoft's C runtime and
    Windows SDK, into deps\\llvm and deps\\msvc), downloaded in the background while steps 3 to 8
    prepare the game files, so that step 9 can start compiling at once. Microsoft's license terms
    are asked first, before anything is downloaded (ask)."""

    def __init__(self, deps, agreed):
        self.deps, self.agreed = deps, agreed
        self.lines, self.code, self.error, self.thread, self.started = [], None, None, None, None

    @classmethod
    def ask(cls, broken=False, accept=False):
        import msvc_deps
        # (F2B74FAB, 0.5.7) the terms were accepted when deps\msvc was made (its record says when): set up afresh, they are
        # not asked again. Asked again, a launcher's build - nobody to answer, or nobody seeing the question - stopped
        # with deps\llvm and deps\msvc already removed, and the next update found no compiler and nothing to repair from.
        accepted = bool((msvc_deps.read_record(msvc_deps.MSVC_DIR) or {}).get("license_accepted"))
        if broken:   # (deps\llvm and deps\msvc there, but no good: set up afresh)
            log("  the compiler in deps\\llvm and deps\\msvc does not work: downloading it again")
            try:
                msvc_deps.remove()
            except OSError as e:   # (a traceback until 0.6.4)
                raise CompilerFailed(f"The compiler in deps\\llvm and deps\\msvc does not work, and it could not be removed to set it up again: {e}")
        log("  getting a compiler that needs no Visual Studio: LLVM's clang from GitHub, and Microsoft's C runtime and")
        log("  Windows SDK from Microsoft's servers, into deps\\llvm and deps\\msvc (about 570 MB, while the game files are prepared)")
        try:
            agreed = msvc_deps.agree(accept=accepted or accept)
        except msvc_deps.Failed as e:
            raise CompilerFailed(f"{e} Check the internet connection and run this again, or install Visual Studio (setup guide step 4).")
        if not agreed[0]:
            raise Failed("Microsoft's license terms were not accepted, so the C runtime and the Windows SDK the game is built with "
                         "cannot be downloaded (Visual Studio comes under the same terms). Run this again to accept them, or "
                         "install Visual Studio yourself (setup guide step 4).")
        return cls(msvc_deps, agreed)

    def start(self):
        self.started, self.log = time.time(), self.deps.log
        self.deps.log = self.lines.append   # (its lines are shown at step 9, not among the other steps')
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()
        log("  the compiler is being downloaded in the background meanwhile")

    def run(self):
        try:
            self.code = self.deps.install(agreed=self.agreed)
        except Exception as e:   # (shown at step 9)
            self.error = e

    def finish(self):
        """At step 9: waits for the download, shows what it did, and checks the compiler again."""
        if self.thread.is_alive():
            log("  waiting for the compiler download to finish")
            while self.thread.is_alive():
                self.thread.join(30)
                progress = [l for l in self.lines if "% of" in l]
                if self.thread.is_alive() and progress:
                    log(progress[-1])
        self.deps.log = self.log
        log(f"  the compiler download ({time.time() - self.started:.0f} s since it started):")
        for line in self.lines:
            if "% of" not in line:
                log(line if line.startswith("  ") else "  " + line)
        if self.error is not None or self.code != 0:
            # (not "could not be downloaded": it may be there whole and Windows refuse to put it in its place)
            raise CompilerFailed(f"The compiler could not be set up: {str(self.error or 'see above').rstrip('. ')}. If running this again "
                                 "does not help, install Visual Studio (setup guide step 4).")
        import cc
        importlib.reload(cc)   # (it chose its compiler when imported: deps\llvm is there now)
        problem = windows_compiler_problem(cc)
        if problem:
            raise CompilerFailed(problem)


class DataCheck:
    """The updated game data's blocks checked (tools/update.py check --apart) beside the build: 16 GB read and hashed, half a
    minute or more of the disk while the C generator and the compiler use the processors, and over a merged base the few
    blocks not confirmed yet searched for, minutes. It only reads: what it finds waits in a file, and finish() puts it in
    the map in one step, when the build has ended and before the game ever starts. SSBU_VERIFY_LATER=0: in step 6, as before. Until it is done romfs.verify_pending is there and the data does not count as set up (romfs_checked),
    so a build cut short checks it at the next run."""
    def __init__(self, args):
        self.args, self.lines, self.code, self.freed = args, [], None, None
        import update
        self.layers = update.map_of(MODULES)
        self.found = os.path.join(MODULES, "romfs.found.json")   # (update.APART)

    def merged(self):
        """Over a merged base: blocks are known to be missing (update.MERGED)."""
        try:
            with open(verify_pending(), encoding="utf-8") as f:
                return "over a base that is not the original release" in f.read()
        except OSError:
            return False

    @staticmethod
    def wanted():
        return os.environ.get("SSBU_VERIFY_LATER", "1").strip() != "0"

    def start(self):
        self.started, self.before = time.time(), self.digest()
        if os.path.exists(self.found):   # (of a build cut short)
            os.remove(self.found)
        env = dict(os.environ)
        env.setdefault("SSBU_VERIFY_JOBS", "2")   # (the disk is its limit; the processors are the build's)
        self.proc = subprocess.Popen(self.args, cwd=ROOT, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                     encoding="utf-8", errors="replace", **({"start_new_session": True} if MACOS or LINUX else {}))
        atexit.register(self.stop)   # (a build that fails does not leave it running)
        self.thread = threading.Thread(target=self.follow, daemon=True)
        self.thread.start()
        log("  the updated game data's blocks are checked in the background meanwhile")

    def digest(self):
        try:
            with open(self.layers, "rb") as f:
                return hashlib.sha256(f.read()).hexdigest()
        except OSError:
            return None

    def follow(self):
        for line in self.proc.stdout:
            self.lines.append(line.rstrip())
        self.code = self.proc.wait()
        self.seconds = time.time() - self.started
        if self.code == 0 and self.digest() == self.before and not os.path.exists(self.found):
            self.confirm()   # (as good as checked in step 6 from here on, whatever becomes of the build)

    def confirm(self):
        """The data counts as set up; the plain copy of the package, which the check read, can go."""
        if not romfs_checked():
            import update
            if not update.to_disk(MODULES):
                return
            os.remove(verify_pending())
            update.drop_copy(MODULES)
        self.freed = trim_plain_copy()

    def stop(self):
        if self.proc.poll() is None:   # (with its worker processes)
            if MACOS or LINUX:   # (a session of its own: start)
                with contextlib.suppress(OSError):
                    os.killpg(self.proc.pid, signal.SIGTERM)
                return
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(self.proc.pid)], stdout=subprocess.DEVNULL,
                           stderr=subprocess.DEVNULL)

    def finish(self):
        """Waits for the check and shows what it found. True when fighters taken out of the data before it was mended
        were replaced: the build has to run again for them."""
        if self.thread.is_alive():
            log("  waiting for the game data's check to finish")
        self.thread.join()
        log(f"  the game data's check ({self.seconds:.0f} s, beside the build):")
        for line in self.lines:
            log("  " + line)
        if self.code:
            raise Failed("The updated game data could not be checked (see above). Run this again.")
        import update
        try:
            mended = update.mend(os.path.join(MODULES, "romfs.cfg"), self.found)
        except (OSError, ValueError, SystemExit) as e:
            raise Failed(f"The updated game data could not be mended ({e}). Run this again.")
        if mended:
            log("  the blocks found are in the map of the game's data now")
        changed = (mended or self.digest() != self.before) and replace_changed_nros()
        if not romfs_checked():   # (mended data: only once the fighters are its own too)
            self.confirm()
        if self.freed:
            log(self.freed)
        warning = unverified_warning(os.path.join(MODULES, "romfs.unverified.txt"))
        if warning:
            log(warning)
        return changed


def verify_pending():
    return os.path.join(MODULES, "romfs.verify_pending")   # (update.VERIFY_PENDING)


def romfs_checked():
    """No check of the updated game data is left over from a build cut short (tools/update.py apply --verify-later)."""
    return not os.path.exists(verify_pending())


def replace_changed_nros():
    """The fighters taken out of the game data again; whether any differs from dump/nro's (then replaced)."""
    import arc
    changed = []
    with tempfile.TemporaryDirectory(prefix="nro-again-", dir=DUMP) as again:
        arc.extract_nros(arc.Arc(os.path.join(MODULES, "romfs.cfg")), again)
        for n in sorted(os.listdir(again)):
            new, old = os.path.join(again, n), os.path.join(DUMP, "nro", n)
            if not os.path.isfile(old) or not filecmp.cmp(new, old, shallow=False):
                shutil.copyfile(new, old)
                changed.append(n)
    if changed:
        log("  fighters replaced from the mended game data: " + ", ".join(changed))
    return bool(changed)


def trim_after_build():
    """(SSBU_TRIM=c,nsp,map,img - the installer's -Slim, or "Save disk space") The disk a finished build no longer needs given
    back (tools/trim.py); never a reason to fail a build that worked. On Linux and macOS all but the C (trim.OFF_WINDOWS):
    nothing was done there, and a Linux install kept 0.3 GB of module images - a test install the 3.9 GB plain copy of the
    update too, which trim_plain_copy had left. SSBU_TRIM_AFTER=0: nothing there, as before."""
    if not os.environ.get("SSBU_TRIM", "").strip():
        return
    if (LINUX or MACOS) and os.environ.get("SSBU_TRIM_AFTER", "").strip() == "0":
        return
    try:
        import trim
        what = {w for w in os.environ["SSBU_TRIM"].replace(",", " ").split()}
        what = set(trim.WHAT) if "all" in what else what & set(trim.WHAT)
        if LINUX or MACOS:
            what &= set(trim.OFF_WINDOWS)
        if what and os.path.isfile(EXE):
            log("  giving back the disk the build no longer needs (SSBU_TRIM: " + ", ".join(sorted(what)) + ")")
            freed = trim.trim(ROOT, what, log=log)
            log(f"  {freed / 2**30:.1f} GB freed")
    except Exception as e:
        log(f"  (nothing trimmed: {e})")


def trim_plain_copy():
    """(SSBU_TRIM with nsp; 0.6.4) The plain copy of an .nsz (dump\\nsz, about 3.7 GB) is not read by the build:
    given back before the compile instead of after it - the install's peak is that much lower. The line that says so,
    or None. Never a reason to fail the build."""
    if "nsp" not in {w.strip().lower() for w in os.environ.get("SSBU_TRIM", "").replace(",", " ").split()}:
        return None
    try:
        import trim
        freed, count, why = trim.trim_nsp(ROOT)
        if why:
            return f"  (the plain package copy stays for now: {why})"
        return f"  the plain copy of the compressed package given back before the build: {freed / 2**30:.1f} GB" if count else None
    except Exception as e:
        return f"  (the plain package copy stays until after the build: {e})"


LINUX_CHECK = r"""#include <SDL.h>
#include <stdio.h>
#include <vpx/vpx_decoder.h>
extern "C" const char *opus_get_version_string(void);
int main(int argc, char **argv) {
    try { if (argc > 99) throw argc; } catch (int) { return 1; }
    printf("SDL2 %d.%d, %s, %s\n", SDL_MAJOR_VERSION, SDL_MINOR_VERSION, opus_get_version_string(), vpx_codec_version_str());
    return 0;
}
"""

# (with the build kit, tools/linux/kit.py: the codecs are made from third_party/ at the link)
LINUX_CHECK_KIT = LINUX_CHECK.replace("#include <vpx/vpx_decoder.h>\n", "").replace(", %s, %s", ", the build kit").replace(
    ", opus_get_version_string(), vpx_codec_version_str()", "")


def linux_toolchain():
    """tools/linux/toolchain.py, or Failed saying what is missing."""
    sys.path.insert(0, os.path.join(TOOLS, "linux"))
    try:
        import toolchain
    except SystemExit as e:
        raise Failed(f"{e}. Run install-opensmash.sh: it installs them.")
    return toolchain


def check_linux_tools():
    """clang and lld, bison and flex, DXVK and vkd3d's source (install-opensmash.sh downloads them
    into deps/linux-toolchain), and a test program linked as the game is: C++ with exceptions,
    SDL2, libopus and libvpx."""
    tc = linux_toolchain()
    import cc
    major = tc.clang_major(tc.LLVM)
    if 0 < major < cc.MIN_CLANG:
        raise Failed(f"{tc.CLANG} is clang {major}: OpenSmash needs clang {cc.MIN_CLANG} or newer. Install a newer clang, lld and "
                     "llvm, or name their folder in SSBU_LLVM_BIN, or build with OpenSmash's own kit (without SSBU_KIT=0 and "
                     "SSBU_LLVM_BIN). Nothing on this system was changed.")
    missing = [n for n in ("bison", "flex") if not shutil.which(n)]
    if missing and not tc.KIT:
        raise Failed(f"{' and '.join(missing)} not found (vkd3d's shader compiler is made with them). Run "
                     "install-opensmash.sh: it installs them.")
    parts = {"DXVK": os.path.join(tc.DXVK_LIBS, "libdxvk_d3d11.so.0"), "DXVK's headers": os.path.join(tc.DXVK_INCLUDE, "windows"),
             "vkd3d's source": tc.VKD3D_SRC}
    absent = [name for name, path in parts.items() if not path or not os.path.exists(path)]
    if absent:
        raise Failed(f"{', '.join(absent)} not found in {tc.TOOLCHAIN}. Run install-opensmash.sh: it downloads them.")
    import install_linux   # (beside toolchain.py)
    gone = [] if tc.KIT else [h for h, _ in install_linux.missing_headers(None, os.path.exists)]
    if gone:
        raise Failed(f"{', '.join(gone)} missing from {install_linux.INCLUDE}, and the build needs them (a package can be "
                     "installed without its headers). Run install-opensmash.sh: it puts back the packages they come with.")
    with check_folder() as tmp:
        src, exe = os.path.join(tmp, "check.cpp"), os.path.join(tmp, "check")
        with open(src, "w") as f:
            f.write(LINUX_CHECK_KIT if tc.KIT else LINUX_CHECK)
        r = subprocess.run([tc.CLANG, *tc.TARGET, "-std=gnu++20", "-I" + os.path.join(tc.SYSROOT, "usr", "include", "SDL2"),
                            "-D_REENTRANT", src, "-o", exe, "-fuse-ld=lld", "-no-pie", "-l:libSDL2-2.0.so.0",
                            *([] if tc.KIT else ["-lopus", "-lvpx"]), "-lstdc++", "-lm", "-lpthread"],
                           capture_output=True, text=True)
        if r.returncode:
            raise Failed(f"{tc.CLANG} could not build a test program with SDL2, libopus and libvpx. Run "
                         "install-opensmash.sh: it installs what is missing.\n" + (r.stdout + r.stderr)[-2000:])
        r = subprocess.run([exe], capture_output=True, text=True)
        if r.returncode:
            raise Failed(f"the test program built with {tc.CLANG} does not run:\n" + (r.stdout + r.stderr)[-2000:])
    log(f"  clang: {tc.CLANG}; {r.stdout.strip()}")


# A C++ exception thrown through a C function's frame (the generated C's landing sites), SDL3, a
# Metal device, and the codecs' headers: what the game's build and the game itself need of the Mac.
MAC_CHECK = {
    "check.cpp": r"""#include <SDL3/SDL.h>
#include <stdio.h>
#include "opus.h"
#include <vpx/vp8dx.h>
#include <vpx/vpx_decoder.h>
extern "C" void check_through_c(void (*f)(void));
extern "C" const char *check_metal(void);
static void thrower(void) { throw 42; }
int main(void) {
    int caught = 0;
    try { check_through_c(thrower); } catch (int v) { caught = v; }
    if (caught != 42) { puts("a C++ exception did not pass through a C function"); return 1; }
    const char *gpu = check_metal();
    if (!gpu) { puts("no Metal device"); return 1; }
    int v = SDL_GetVersion();
    (void)OPUS_OK;
    printf("SDL %d.%d.%d, Metal on the %s, the codecs' headers (VP9 decoder ABI %d)\n", SDL_VERSIONNUM_MAJOR(v),
           SDL_VERSIONNUM_MINOR(v), SDL_VERSIONNUM_MICRO(v), gpu, VPX_DECODER_ABI_VERSION);
    return 0;
}
""",
    "check_c.c": "void check_through_c(void (*f)(void)) { f(); }\n",
    "check_metal.m": r"""#import <Metal/Metal.h>
#include <string.h>
const char *check_metal(void) {
    id<MTLDevice> device = MTLCreateSystemDefaultDevice();
    return device ? strdup(device.name.UTF8String) : NULL;
}
""",
}


def mac_toolchain():
    """tools/mac/toolchain.py, or Failed saying what is missing."""
    sys.path.insert(0, os.path.join(TOOLS, "mac"))
    try:
        import toolchain
    except SystemExit as e:
        raise Failed(f"{e}.")
    return toolchain


def check_mac_runtime(tc, tmp):
    """The runtime's sources compiled for their errors only (-fsyntax-only), as build_mac.py
    compiles them, against this SDK: what an older one lacks shows now rather than after the
    hours of turning the game into C."""
    import build_mac
    with open(os.path.join(tmp, "overlay_font.h"), "w") as f:   # (build_mac.py makes it: its fallback)
        f.write("static const unsigned char overlay_font[%d] = {0};\n" % build_mac.OVERLAY_FONT_SIZE)
    # (#488) tmp first: a stale build-mac/gen/overlay_font.h of another size (an update that changed the atlas) is on
    # RUNTIME_INCLUDES too, and the first -I wins; it failed this check before build_mac.py could draw it again (#384)
    flags = ["-I", tmp] + build_mac.RUNTIME_INCLUDES + build_mac.RUNTIME_DEFINES
    jobs = [(src, os.path.join(tmp, "syntax.o"), "-O0", flags) for src, _obj in build_mac.runtime_sources()
            if not src.endswith(".S")]
    failures = tc.compile_each(jobs, max(4, os.cpu_count() or 4), extra=("-fsyntax-only",))
    if failures:
        src, err = failures[0]
        version = ".".join(map(str, tc.SDK_VERSION or ())) or "?"
        raise Failed(f"The Command Line Tools (macOS SDK {version}: {tc.SDK}) cannot compile the game's runtime: "
                     f"{os.path.relpath(src, ROOT)} (below){' and ' + str(len(failures) - 1) + ' more' if len(failures) > 1 else ''}. "
                     "A newer SDK may be needed: update the Command Line Tools in System Settings > General > Software "
                     "Update, or install the newest Command Line Tools for Xcode from https://developer.apple.com/download/all/, "
                     "then run this again.\n" + err[-2000:])


def check_mac_tools():
    """The Command Line Tools (clang, the macOS SDK), SDL3.framework in deps/SDL3 (Install
    OpenSmash.command downloads it), the codecs' sources, a test program built as the game
    is - C with C++ exceptions, Objective-C, SDL3, Metal - that runs, and the runtime's sources
    compiled for their errors against the SDK."""
    tc = mac_toolchain()
    if not os.path.isfile(os.path.join(tc.SDL3_FRAMEWORK, "Headers", "SDL.h")):
        raise Failed(f"SDL3.framework is not in {tc.SDL3_DIR}. Run Install OpenSmash.command: it downloads it.")
    import codec_libs
    if not codec_libs.have_opus() or not codec_libs.have_vpx("config-arm64"):
        raise Failed("third_party/opus or third_party/libvpx is missing: this OpenSmash folder is incomplete. "
                     "Download it again.")
    includes = ["-F", tc.SDL3_DIR, "-I", os.path.join(codec_libs.OPUS, "include"), "-I", codec_libs.VPX]
    with check_folder() as tmp:
        jobs = []
        for name, text in MAC_CHECK.items():
            with open(os.path.join(tmp, name), "w") as f:
                f.write(text)
            jobs.append((os.path.join(tmp, name), os.path.join(tmp, name.rsplit(".", 1)[0] + ".o"), "-O2", includes))
        failures = tc.compile_each(jobs, len(jobs))
        exe = os.path.join(tmp, "check")
        if not failures:
            code, out = tc.run([tc.CLANG, *tc.TARGET, *[j[1] for j in jobs], "-o", exe, "-F", tc.SDL3_DIR,
                                "-framework", "SDL3", "-framework", "Metal", "-framework", "Foundation", "-lc++",
                                "-Wl,-rpath," + tc.SDL3_DIR])
            failures = [("the link", out)] if code else []
        if failures and "license" in failures[0][1].lower():
            raise Failed(tc.LICENCE + ".")
        if failures:
            raise Failed(f"{tc.CLANG} could not build a test program with SDL3 and Metal. Run Install "
                         "OpenSmash.command: it installs what is missing.\n" + failures[0][1][-2000:])
        try:
            r = subprocess.run([exe], capture_output=True, text=True, timeout=120)
        except subprocess.TimeoutExpired:
            raise Failed("the test program built with the Command Line Tools did not finish.")
        if r.returncode:
            raise Failed(f"the test program built with {tc.CLANG} does not run:\n" + (r.stdout + r.stderr)[-2000:])
        check_mac_runtime(tc, tmp)
    log(f"  clang: {tc.CLANG}; macOS SDK {'.'.join(map(str, tc.SDK_VERSION or ())) or '?'}: {tc.SDK}")
    log(f"  {r.stdout.strip()}")


def install_packages():
    requirements = os.path.join(ROOT, "requirements.txt")
    missing = missing_packages(requirements)
    if not missing:
        log("  already installed")
        return
    run([sys.executable, "-m", "pip", "install", "-r", "requirements.txt"],
        "pip could not install " + ", ".join(missing) + " (see above)."
        + (" On Linux, install-opensmash.sh installs them in a Python of OpenSmash's own (deps/venv)." if LINUX else
           " On macOS, Install OpenSmash.command installs them in a Python of OpenSmash's own (deps/venv)." if MACOS
           else ""))
    importlib.invalidate_caches()


FOLDERS = {
    "game": ("Folder with your game files", "~/MyDump" if LINUX or MACOS else r"D:\MyDump",
             lambda p: None if os.path.isdir(p) else f"There is no folder {p}."),
    "keys": ("Folder with your keys", "~/MyKeys" if LINUX or MACOS else r"D:\MyKeys",
             lambda p: None if os.path.isfile(os.path.join(p, "prod.keys")) else f"There is no prod.keys in {p}."),
    # (optional: "none", the default without last time's answer, is no firmware: the open fonts)
    "firmware": ("Folder with your firmware, for your console's own fonts (optional; none: the open fonts, without "
                 "Chinese, Japanese or Korean text)", "none",
                 lambda p: None if os.path.isdir(p) and any(f.lower().endswith(".nca") for f in os.listdir(p))
                 else f"There are no .nca files in {p}."),
}


def typed_folder(text):
    """A folder as typed, or dragged into the window: Windows puts a dragged folder in quotes; a
    Mac's Terminal (and most Linux ones) escapes it as the shell would (My\\ Games, or in 'quotes')."""
    text = text.strip()
    if (LINUX or MACOS) and text and not os.path.exists(os.path.expanduser(text)):
        try:
            words = shlex.split(text)
        except ValueError:   # (an apostrophe of a name, not a quote)
            words = []
        if len(words) == 1:
            return words[0]
    return text.strip('"')


NO_INPUT = False   # --no-input: nobody is there to answer a question (the launcher's build)


def can_ask():
    """Whether a question can be answered here: not with --no-input, and only from a terminal. The launcher runs this
    build with its output read and no window to type in; input() there waited forever at "Press Enter to keep the
    folder in [brackets]" (Discord, 2026-11-18)."""
    if NO_INPUT:
        return False
    try:
        return bool(sys.stdin) and sys.stdin.isatty()
    except (AttributeError, ValueError, OSError):
        return False


def unattended_hint(key):
    setup = ("the setup (tools/install_opensmash.ps1)" if HOST == "windows" else
             "the setup (install-opensmash.sh)" if LINUX else "the setup (Install OpenSmash.command)")
    if NO_INPUT:   # (the launcher's: it reads need_folder's line and asks)
        return " The build needs it: start OpenSmash again and choose the folder when it asks."
    return (f" Nobody can answer here, so the build stops: run {setup} once, or tools/build_game.py in a terminal, "
            f"and give the folder (it is remembered in dump/build_folders.txt); or pass --{key} FOLDER.")


NEED_FOLDER = "__OPENSMASH_NEED_FOLDER__"


def need_folder(key):
    """(--no-input) A line the launcher reads: the build stops for want of this folder (game, keys or firmware), so
    the launcher asks for it and runs the build again with it, instead of the update ending on "Nobody can answer
    here" (0.5.7's reports: the keys or the game files moved or deleted after the first build)."""
    print(f"{NEED_FOLDER} {key}", flush=True)


def usable_folders(game, keys, saved):
    """(--no-input: the launcher's build after an update) The game is set up already - dump/exefs is 13.0.5's, and
    romfs.cfg (with the files it reads) and the DLC step are done - so the game files are looked at only for DLC
    added since the last build. A game or keys folder that can no longer be read (moved, deleted, emptied: 0.5.7's
    "There is no prod.keys in ..." and "no Program NCA" after an update) is then left out with a note instead of
    stopping the update. Returns (game, keys, find_program's answer or None)."""
    if not game:
        return None, keys, None
    keys_dir = keys or saved.get("keys")
    problem = FOLDERS["keys"][2](keys_dir) if keys_dir else "no keys folder is saved"
    found = None
    if not problem:
        try:
            found = find_program(game, keys_dir, quick=True)   # (set up already: no plain copy of an .nsz for this)
        except Failed as e:
            problem = str(e).split("\n")[0]
    if found and not problem and update_gone(found[2]):   # (0.6.4's 0CB30B71: the base game still reads, its update was deleted)
        problem = f"the game's {(set_up_from()[1] + ' update').strip()} is not in {game} any more"
    if found and not problem and set_up_from()[0] and not same_game(set_up_from()[0], game_identity(found[2])):
        # (another copy or version in its place: nothing is mixed, as nothing of it is read. 0.6.5 stopped there at every opening)
        problem = f"{game} now has {describe_identity(game_identity(found[2]), found[2].get('display_version'))}, another copy than this folder's"
    if problem:
        log(f"  the game files are not read again ({problem}): not needed, the game is set up already "
            "(dump\\exefs, dump\\modules). DLC added since the last build is turned on once the folders are there again")
        return None, None, None
    return game, keys_dir, found


def ask_folder(key, given, saved):
    """A folder from the command line, or asked, with last time's answer as the default. The
    firmware's may be "none": None, no firmware. With nobody to answer (can_ask), last time's
    answer is taken as given (the firmware: none), and without one the build stops, naming the folder."""
    label, default, check = FOLDERS[key]
    default = saved.get(key, default)
    unattended = not given and not can_ask()
    if unattended:
        # (as an Enter would: last time's folder, else the default when it is one - the firmware's "none" always is)
        problem = None if key == "firmware" or key in saved else check(os.path.expanduser(default))
        if problem:
            need_folder(key)
            raise Failed(f"{label}: none was given and none is saved from last time ({problem})" + unattended_hint(key))
        given = default
    while True:
        if given:
            answer = given
        else:
            if not saved.get("hinted"):
                log("  Press Enter to keep the folder in [brackets], or type another.")
                saved["hinted"] = True
            try:
                answer = typed_folder(input(f"  {label} [{default}]: ")) or default
            except EOFError:   # nobody to answer: the default
                log()
                answer = given = default
        answer = os.path.expanduser(answer)
        if key == "firmware" and answer.strip().lower() == "none":
            return None
        problem = check(answer)
        if not problem:
            saved[key] = os.path.abspath(answer)
            with open(SAVED, "w", encoding="utf-8", newline="\n") as f:
                f.writelines(f"{k}={v}\n" for k, v in saved.items() if k in FOLDERS)
            return saved[key]
        if given and key == "firmware":   # (optional: a wrong folder is none, it does not stop a build)
            log(f"  {problem} The firmware is optional: going on without it, with the open fonts (no Chinese, Japanese or Korean text).")
            return None
        if given:
            if NO_INPUT:
                need_folder(key)
            raise Failed(problem + (unattended_hint(key) if unattended else ""))
        log(f"  {problem} Try again, or close this window to stop.")


def load_saved():
    saved = {}
    if os.path.exists(SAVED):
        with open(SAVED, encoding="utf-8") as f:
            for line in f:
                key, _, value = line.strip().partition("=")
                if key in FOLDERS and value:
                    saved[key] = value
    return saved


def find_program(game, keys, quick=False):
    """(path, title id, record, scan) of the program to build from, among the game folder's
    files (tools/gamefiles.py: the guide's folder, an emulator's installed-content folder, update
    and DLC .nsp packages). quick: an .nsz is read as it is, without its plain copy (dump/nsz, about 4 GB and
    minutes) - for a folder set up already, where only which game it is and its DLC are looked at
    (SSBU_NSZ_QUICK_LOOK=0: the copy is made, as 0.6.3)."""
    import gamefiles
    quick = quick and os.environ.get("SSBU_NSZ_QUICK_LOOK", "1").strip() != "0"
    try:
        result = gamefiles.scan(game, keys, convert_nsz=not quick)
    except ValueError as e:   # (tools/nsz.py convert: an .nsz cut short)
        raise Failed(f"A compressed package could not be read ({e}): most often a copy or a download cut short. Get the whole "
                     "file again.")
    contents, unread = result["contents"], result["unread"]
    for line in gamefiles.summary(result):
        log(f"  {line}")
    try:
        program = gamefiles.pick_program(contents)
    except gamefiles.Error as e:
        why = [f"Looked for the game's program among the {len(contents) + len(unread)} game files in {game}: {e}."]
        if unread:
            why.append("These could not be read (keys missing or too old?):\n    " + "\n    ".join(unread[:8]))
        if not contents and not unread:
            why.append("Copy the game's program .nca there (setup guide step 2).")
        raise Failed("\n  ".join(why))
    title = int(program["title_id"], 16)
    log(f"  program: {gamefiles.where(program)} (title id {title:016X})")
    return program["path"], title, program, result


def nca_ref(rec):
    """nca.py's arguments naming the NCA of a scan record: its file, or its package and --inner."""
    return [rec["path"], "--inner", rec["name"]] if rec["container"] else [rec["path"]]


def game_identity(rec):
    """What the build is of: the game, base or update, and the version (game_source.txt's first line)."""
    return f"{rec['app']} {rec['kind']} {rec['version'] if rec['version'] is not None else '-'}"


def describe_identity(line, display=None):
    """For a person: the version as the game shows it (13.0.5) when known, else the title version. (An update's title version decides:
    one called itself 13.0.2 and had another number than the 13.0.2 before it.)"""
    import game_version
    _app, kind, version = (line.split() + ["-", "-", "-"])[:3]
    what = "the game's update" if kind == "update" else "the game"
    if display and kind == "update" and version.isdigit():
        display = game_version.program_version({"kind": kind, "version": int(version), "display_version": display})
    if display:
        return f"{display} ({what})"
    return f"{what} (title version v{int(version) >> 16})" if version.isdigit() else what


def same_game(was, now):
    """Whether two game_identity lines name the same build source; a version unknown on either
    side (a renamed file without its metadata) is not held against it."""
    w, n = (was.split() + ["-", "-", "-"])[:3], (now.split() + ["-", "-", "-"])[:3]
    return w[:2] == n[:2] and (w[2] == n[2] or "-" in (w[2], n[2]))


def set_up_from():
    """(the game_identity line, the version shown) this folder was set up from (dump/game_source.txt), or two empty ones."""
    if not os.path.isfile(SOURCE):
        return "", ""
    with open(SOURCE, encoding="utf-8") as f:
        return f.readline().strip(), f.readline().split("\t")[0].strip()


def update_gone(rec):
    """Whether the folder was set up from the game's update and the game folder now has only the base game of the same title:
    the update's file was deleted or moved. Not a base with the update already merged in, nor another update: another copy."""
    import game_version
    w, n = (set_up_from()[0].split() + ["-", "-"])[:2], game_identity(rec).split()[:2]
    return w[1] == "update" and n[1] == "base" and w[0] == n[0] and rec.get("data_version") != game_version.REQUIRED


def check_same_game(rec):
    """This folder was set up from one copy of the game's files (dump/game_source.txt); refuse to
    mix in another: its program, data and fighters would no longer match."""
    was, was_display = set_up_from()
    now = game_identity(rec)
    if was and was.split()[0].lower() != now.split()[0].lower():   # (0.6.5: "now has 1.0.0 (the game)", and it was another game's 1.0.0)
        import gamefiles
        import game_version
        raise Failed(f"The game folder has another game ({gamefiles.where(rec)}), not Super Smash Bros. Ultimate. Put the game and its "
                     f"{game_version.REQUIRED} update back in that folder, or choose the folder they are in. This OpenSmash folder stays as it is: no new one is needed.")
    if update_gone(rec):
        import game_version
        version = was_display or game_version.REQUIRED
        raise Failed(f"The game folder has the game, but no longer its {version} update, and the update is needed again. "
                     f"Put the {version} update (.nsp) back in that folder. This OpenSmash folder stays as it is: no new one is needed.")
    if was and not same_game(was, now):
        import game_version
        if game_version.scan_problem(rec):   # (no new folder helps there: that version is played nowhere)
            raise Failed(f"The game folder now has {describe_identity(now, rec.get('display_version'))}, and OpenSmash needs {game_version.REQUIRED}. "
                         f"Put the {game_version.REQUIRED} update (.nsp) in that folder. This OpenSmash folder stays as it is: no new one is needed.")
        before, after = describe_identity(was, was_display), describe_identity(now, rec.get("display_version"))
        if before == after:   # (never "from 13.0.5, but now 13.0.5")
            before, after = describe_identity(was), f"another copy, {describe_identity(now)}"
        raise Failed(f"This OpenSmash folder was set up from {before}, but the game "
                     f"folder now has {after} to build from. One folder is "
                     "set up from one copy of the game: set up the other one in a new OpenSmash folder.")


def write_game_source(rec):
    with open(SOURCE, "w", encoding="utf-8", newline="\n") as f:
        f.write(game_identity(rec) + "\n")
        f.write(f"{rec['display_version'] or ''}\t{rec['path']}\t{rec['name'] if rec['container'] else ''}\n")


def upgrade_old_folder(old, game, program, keys):
    """This folder was set up from another game version (old): with 13.0.5 in the game folder,
    clear what the old one made (reset_game_files) and go on; else stop before clearing anything.
    When the game folder's files don't say their version (renamed ones), its program is copied
    out on the side first and its main module looked at."""
    import game_version
    import gamefiles
    problem = game_version.scan_problem(program)
    if not problem and game_version.program_version(program) is None:
        probe = os.path.join(DUMP, "exefs.probe")
        shutil.rmtree(probe, ignore_errors=True)
        try:
            run([sys.executable, os.path.join("tools", "nca.py"), "exefs", *nca_ref(program), "--keys", keys,
                 "--out", os.path.join("dump", "exefs.probe")],
                f"Could not copy the program out of {gamefiles.where(program)} (see above).")
            problem = program_problem(program, game, os.path.join(probe, "main"))
        finally:
            shutil.rmtree(probe, ignore_errors=True)
    if problem:
        raise Failed(f"This OpenSmash folder was set up from {old} of the game. {problem}")
    if in_use(EXE):
        raise Failed(f"The game is running from {shown(os.path.relpath(EXE, ROOT))}: close it, then run this again.")
    log(f"\n  This folder was set up from {old} of the game. OpenSmash needs {game_version.REQUIRED} now: "
        f"setting it up again from {game}. Your save, settings and prepared shaders stay.")
    try:
        reset_game_files()
    except OSError as e:
        raise Failed(f"The old game files could not all be cleared ({e}). Close the game and anything else using "
                     "this folder's files, then run this again: it carries on where it stopped.")
    trees = sorted(n for n in os.listdir(ROOT) if re.fullmatch(r"v\d+(\.\d+)*", n) and os.path.isdir(os.path.join(ROOT, n)))
    for tree in trees:   # (made by the version tool OpenSmash had before)
        log(f"  {tree}{os.sep} is not used any more. To play on from the save in it, copy {os.path.join(tree, 'save')} "
            f"over this folder's save{os.sep} before starting the game; then {tree}{os.sep} can be deleted.")


def extract_exefs(rec, keys):
    import gamefiles
    partial = EXEFS + ".partial"
    run([sys.executable, os.path.join("tools", "nca.py"), "exefs", *nca_ref(rec), "--keys", keys,
         "--out", os.path.join("dump", "exefs.partial")],
        f"Could not copy the program out of {gamefiles.where(rec)} (see above).")
    missing = [n for n in EXEFS_FILES if not os.path.isfile(os.path.join(partial, n))]
    if missing:
        raise Failed(f"{gamefiles.where(rec)} has no {', '.join(missing)}: it is not the game's program.")
    os.makedirs(EXEFS, exist_ok=True)
    for n in os.listdir(partial):
        patient.replace(os.path.join(partial, n), os.path.join(EXEFS, n), log=log)
    os.rmdir(partial)
    write_game_source(rec)


def extract_fonts(firmware, keys):
    """What `nca.py romfs-get <nca> --match .bfttf --flat` gets from each firmware NCA, read in
    this one process; an NCA it cannot read (no RomFS, no key) has no fonts for the game."""
    from nca import Nca, copy_out, romfs_entries
    import gamefiles
    partial = FONTS + ".partial"
    ncas, _nsps = gamefiles.list_ncas(firmware, depth=0)   # (files, or Ryujinx's <id>.nca\00)
    log(f"  reading the {len(ncas)} .nca files in {firmware}")
    for path, _name in ncas:
        nca = None
        try:
            nca = Nca(path, keys)
            sec = nca.section(0)
            for path, off, size in romfs_entries(sec) if sec else ():
                if ".bfttf" in path:
                    log(f"  {os.path.basename(path)} ({size})")
                    copy_out(sec, off, size, os.path.join(partial, os.path.basename(path)))
        except (SystemExit, Exception):
            continue
        finally:
            if nca:
                nca.f.close()
    if os.path.isdir(partial):
        os.makedirs(FONTS, exist_ok=True)
        for n in os.listdir(partial):
            patient.replace(os.path.join(partial, n), os.path.join(FONTS, n), log=log)
        os.rmdir(partial)


def missing_fonts(folder):
    return [n for n in FONT_FILES if not os.path.isfile(os.path.join(folder, n))]


def use_open_fonts():
    """Step 5 without a firmware: the game uses the open fonts, which must be there (without a
    font the game stops); dump/fonts.none records it (nothing goes into dump/fonts)."""
    gone = [n for n in OPEN_FONT_FILES if not os.path.isfile(os.path.join(OPEN_FONTS, n))]
    folder = shown(os.path.relpath(OPEN_FONTS, ROOT))
    if gone:
        raise Failed(f"Without your firmware the game uses the open fonts of {folder}, and these of them are not there: "
                     f"{', '.join(gone)}. Restore that folder (run the installer again, or git), or give your firmware "
                     "folder (--firmware).")
    if os.path.exists(FONTS + ".none"):
        log(f"  already done: no firmware, so the game uses the open fonts of {folder}")
        return
    again = ("run  bash install-opensmash.sh --firmware <folder>" if LINUX else
             "run Install OpenSmash.command again and choose it" if MACOS else
             "run OpenSmash.exe again and fill it in")
    log(f"  no firmware: the game uses the open fonts of {folder} in place of your console's "
        f"({shown(os.path.join(folder, 'README.md'))})")
    log(f"  {WITH_OPEN_FONTS}")
    log(f"  For your console's own fonts, give your firmware's folder (its .nca files): {again}.")
    os.makedirs(DUMP, exist_ok=True)
    with open(FONTS + ".none", "w", newline="\n") as f:   # (so that the firmware is not asked for again for this)
        f.write("no firmware was given: the game uses the open fonts of third_party/fonts_open; give --firmware to take "
                "your firmware's\n")


def program_problem(rec, game, main):
    """None when the main module at `main` (copied out of the program `rec`) is 13.0.5's, else
    what to say. A build id it doesn't know is named by the files' metadata, unless that says
    13.0.5 (then it is "another version": a changed or mislabelled program)."""
    import game_version
    import gamefiles
    if game_version.main_build_id(main) == game_version.MAIN_BUILD_ID:
        return None
    said = rec and game_version.program_version(rec)
    name = game_version.build_name(game_version.main_build_id(main)) or (said if said != game_version.REQUIRED else None)
    where = gamefiles.where(rec) if rec else shown("dump\\exefs")
    return game_version.needs(f"the program in {where} is " + (f"version {name}" if name else "another version"), game)


def check_program(rec, game):
    """The program step 4 copied out is 13.0.5's (its main module's build id). One that isn't is
    removed again, so that the folder isn't left set up from it."""
    import game_version
    problem = program_problem(rec, game, os.path.join(EXEFS, "main"))
    if not problem:
        log(f"  game version {game_version.REQUIRED} (main module {game_version.MAIN_BUILD_ID[:16]})")
        return
    shutil.rmtree(EXEFS, ignore_errors=True)
    if os.path.exists(SOURCE):
        os.remove(SOURCE)
    raise Failed(problem)


def check_game_data(cfg, game):
    """The game data step 6 connected is 13.0.5's: its data.arc's version (tools/arc.py)."""
    import arc
    import game_version
    try:
        version = arc.game_data_version(cfg)
    except (SystemExit, OSError, ValueError, struct.error) as e:
        raise Failed(f"The game data in {cfg} can't be read: {e}")
    if version != game_version.DATA_ARC_VERSION:
        found = f"version {game_version.version_text(version)}" if version is not None else "an early release's"
        by_hand = os.path.isfile(os.path.join(game, "romfs.bin")) if game else False
        raise Failed(game_version.needs(f"the game data connected in step 6 is {found}", game)
                     + (" Make romfs.bin again too, with the 13.0.5 update applied (setup guide part 2)." if by_hand else ""))
    log(f"  game data version {game_version.REQUIRED}")


def write_romfs_cfg(game, keys, the_program):
    """Step 6. Returns a DataCheck to start after step 8 when the data's check is left for later, else None."""
    romfs_bin = os.path.join(game, "romfs.bin")
    if os.path.isfile(romfs_bin) and (LINUX or MACOS):   # (Configure-Game-Data.ps1's checks are Windows-only: the format's here)
        from nca import is_plain_romfs
        if not is_plain_romfs(romfs_bin):
            raise Failed(f"{romfs_bin} is not the game's data as a plain RomFS image (unencrypted, with the 13.0.5 "
                         "update applied). Remove it, and OpenSmash reads the data from the game's own files instead.")
        os.makedirs(MODULES, exist_ok=True)
        with open(os.path.join(MODULES, "romfs.cfg"), "w", encoding="utf-8", newline="\n") as f:
            f.write(f"{os.path.abspath(romfs_bin)}\n0\n")
        log(f"  {romfs_bin}: the game's data, read in place")
        return
    if os.path.isfile(romfs_bin):
        run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
             os.path.join("tools", "Configure-Game-Data.ps1"), "-NonInteractive", "-RomfsPath", romfs_bin,
             *(["-FontsDirectory", FONTS] if not missing_fonts(FONTS) else [])],   # (none: the open fonts, step 5)
            f"{romfs_bin} could not be used (see above): it must be the game's data, unencrypted and with "
            "the 13.0.5 update applied (setup guide part 2).")
        return
    import game_version
    import gamefiles
    path, _title, program, result = the_program()
    problem = game_version.scan_problem(program)   # (told by the scan: no decrypting a version that can't be used)
    if problem:
        raise Failed(problem + gamefiles.other_update(result["contents"]))
    cfg = os.path.join("dump", "modules", "romfs.cfg")
    state = program["romfs"]
    if state == "plain":   # readable in place
        run([sys.executable, os.path.join("tools", "nca.py"), "romfs-cfg", *nca_ref(program), "--keys", keys, "--out", cfg],
            f"The game data inside {gamefiles.where(program)} can't be read in place (see above). Put the game's data in "
            f"{game} as romfs.bin: unencrypted, with the 13.0.5 update applied (setup guide part 2).")
    elif state == "encrypted" and (data_in_place() or plain_copy_of_ours(program)) and not decrypted_copy(program):   # (no decrypted copy: read where it is, decrypted as read)
        log(f"  {gamefiles.where(program)}: the game's data read in place, decrypted as it is read (SSBU_DATA_IN_PLACE=1: "
            "no copy; the file must stay where it is)")
        run([sys.executable, os.path.join("tools", "nca.py"), "romfs-cfg", *nca_ref(program), "--keys", keys, "--out", cfg, "--in-place"],
            f"The game data inside {gamefiles.where(program)} can't be read in place (see above); without SSBU_DATA_IN_PLACE a "
            "decrypted copy is made instead.")
    elif state == "encrypted":   # the game (or a release with its update merged in), as the Switch stores it
        plain = decrypt_once(program, keys)
        run([sys.executable, os.path.join("tools", "nca.py"), "romfs-cfg", plain, "--keys", keys, "--out", cfg],
            f"The game data inside {os.path.basename(plain)} can't be read (see above).")
    elif state == "patch":   # an update: its data is a patch over the game's own, applied by update.py
        base = gamefiles.base_program(result["contents"], program)
        if not base:
            hint = gamefiles.EMULATOR_HINT.get(gamefiles.emulator_store(game))
            raise Failed(f"{gamefiles.where(program)} is the game's update, whose data is a patch over the game's own: "
                         f"OpenSmash also needs the game itself (its program .nca, or its .nsp) in {game}, next to it."
                         + (" " + hint if hint else ""))
        base_cfg = os.path.join("dump", "modules", "romfs_base.cfg")
        if base["romfs"] != "plain" and (data_in_place() or plain_copy_of_ours(base)) and not decrypted_copy(base):   # (the base read where it is: no decrypted copy of it)
            log(f"  {gamefiles.where(base)}: the game's own data read in place, decrypted as it is read (SSBU_DATA_IN_PLACE=1: "
                "no copy; the file must stay where it is)")
            base_ref = [*nca_ref(base), "--in-place"]
        else:
            base_ref = nca_ref(base) if base["romfs"] == "plain" else [decrypt_once(base, keys)]
        run([sys.executable, os.path.join("tools", "nca.py"), "romfs-cfg", *base_ref, "--keys", keys, "--out", base_cfg],
            f"The game data inside {gamefiles.where(base)} can't be read (see above).")
        log("  applying the update over the game's data (a few minutes; every block of the result is checked)")
        inner = ["--inner", program["name"]] if program["container"] else []   # (the package may hold the game too)
        run([sys.executable, os.path.join("tools", "update.py"), "apply", path, *inner, "--base", base_cfg, "--keys", keys,
             *(["--verify-later"] if DataCheck.wanted() else [])],
            "The update could not be applied over the game's data (see above). Most often a file of the game or of "
            "the update is incomplete: a copy cut short, a download in parts not joined into one file, or an archive "
            "not unpacked to the end. Compare each file's size with the original's, copy or dump it again, and run "
            "this again.")
        if not romfs_checked():
            return DataCheck([sys.executable, os.path.join("tools", "update.py"), "check", path, *inner, "--keys", keys, "--apart"])
        warning = unverified_warning(os.path.join(MODULES, "romfs.unverified.txt"))
        if warning:
            log(warning)
    else:
        raise Failed(f"There is no romfs.bin in {game}, and {gamefiles.where(program)} holds no game data. Put the game's "
                     "data there as romfs.bin: unencrypted, with the 13.0.5 update applied (setup guide part 2).")


SAVE_DISK_FILE = os.path.join("config", "save_disk.txt")
SAVE_DISK = {"SSBU_DATA_IN_PLACE": "1", "SSBU_UPDATE_IN_PLACE": "new", "SSBU_TRIM": "c,nsp,map,img", "SSBU_LINK_MAP": "0"}
if sys.platform != "win32":   # (the update's data read in place: only on Windows so far; SSBU_UPDATE_IN_PLACE=new by hand)
    del SAVE_DISK["SSBU_UPDATE_IN_PLACE"]


def save_disk_setting(root=ROOT):
    """The launcher's "Save disk space" (Settings > Storage; OpenSmash.Core DiskSpace.cs): config/save_disk.txt
    says "on". With no file: on, the default since 0.6.4 (tools/save_disk.py)."""
    import save_disk
    return save_disk.saving(root)


def save_disk_apply(root=ROOT, env=None):
    """With the setting on, the build runs as with SSBU_DATA_IN_PLACE=1 (the game's data read from the game's own
    file: about 14 GB less, the game files must stay where they are), SSBU_UPDATE_IN_PLACE=new (Windows: an .nsp update's data as well, 3.8 GB,
    but where the install has its own copy, or one was asked for: tools/update.py left_where_it_is), SSBU_TRIM=c,nsp,map,img (the disk a finished
    build no longer needs given back) and SSBU_LINK_MAP=0 (no map written at all: 0.8 GB less at the build's peak).
    tools/compact.py reads the same setting (objects, compiler and shaders stored compressed). A variable already set, to anything, is left as it is: by hand wins.
    Returns what it set."""
    env = os.environ if env is None else env
    if not save_disk_setting(root):
        return {}
    made = {k: v for k, v in SAVE_DISK.items() if k not in env}
    if env.get("SSBU_DATA_IN_PLACE", "1").strip() != "1":   # (copies wanted, by hand: the update's data too)
        made.pop("SSBU_UPDATE_IN_PLACE", None)
    env.update(made)
    return made


def data_in_place():
    """SSBU_DATA_IN_PLACE=1 (off unless set; Windows and Linux on x86-64, macOS on Apple silicon): the game's encrypted data is not
    decrypted into a copy in dump/modules (14 GB and over a minute of a first install) but read from the game's own
    file, decrypted as it is read (tools/nca.py romfs.crypt, runtime/hle_fs.c). The price: the game's file must
    stay where it was at install (as a romfs.bin read in place must), and each read costs its decryption (AES
    instructions: measured per GB in the handoff)."""
    return os.environ.get("SSBU_DATA_IN_PLACE", "").strip() == "1"


def plain_copy_of_ours(record):
    """Whether the game was given as an .nsz, and this NCA lies in the plain copy tools/nsz.py made of it (dump/nsz). That copy is
    OpenSmash's own and stays, so with "Save disk space" off too the data is read from it: a decrypted copy beside it was
    14 GB more, and nothing read the first one again. SSBU_DATA_IN_PLACE=0, by hand: decrypted all the same."""
    if os.environ.get("SSBU_DATA_IN_PLACE", "").strip() == "0":
        return False
    ours = os.path.normcase(os.path.realpath(os.path.join(ROOT, "dump", "nsz"))) + os.sep
    return os.path.normcase(os.path.realpath(record["path"])).startswith(ours)


def unverified_warning(report):
    """The build's warning when update.py left 16 KB blocks of the game's data unconfirmed (its
    romfs.unverified.txt: a "<block> <image offset>" line each, what each holds indented below,
    and a "# N blocks, M inside files the game loads" note), or None. Not an error: a base with an
    earlier update merged in is what most players have (a console dumps the game updated)."""
    try:
        with open(report, encoding="utf-8") as f:
            lines = f.read().splitlines()
    except OSError:
        return None
    blocks = sum(1 for line in lines if line[:1].isdigit())
    if not blocks:
        return None
    loaded = next((line.split(", ")[1].split()[0] for line in lines
                   if line.startswith("# ") and line.endswith("inside files the game loads")), "?")
    return (f"  WARNING: {blocks} blocks of 16 KB of the game's data ({loaded} of them inside files the game loads) "
            "could not be confirmed against the update's hashes: the game given as the base has an earlier update "
            f"merged in. {shown(report)} lists them and what each holds. The game is installed all the same; if it "
            "crashes while loading the game's data, the crash may come from these blocks (every crash report says "
            "so). The game's original release (1.0.0) with the 13.0.5 update next to it, or a dump with 13.0.5 "
            "merged in, gives data with every block confirmed.")


def decrypted_copy(record):
    """The whole decrypted copy of this NCA an older set-up made in dump/modules, or None. The data set up again (a check cut
    short, a repair) reads it as before, whatever "Save disk space" says: read from the game's own file instead, its 14 GB
    would stay there, read by nothing."""
    out = os.path.join(MODULES, f"{record['kind']}-{record['title_id'].lower()}.nca")
    return out if os.path.isfile(out) and os.path.getsize(out) == record["size"] else None


def decrypt_once(record, keys):
    """The NCA decrypted into dump/modules, for reading in place; kept once it is complete."""
    import gamefiles
    out = os.path.join(MODULES, f"{record['kind']}-{record['title_id'].lower()}.nca")
    if decrypted_copy(record):
        log(f"  {os.path.relpath(out, ROOT)}: already decrypted")
        return out
    log(f"  decrypting {gamefiles.where(record)} into {os.path.relpath(out, ROOT)} ({record['size'] / 2**30:.1f} GB: "
        "some minutes; if it stops, run this again to carry on)")
    run([sys.executable, os.path.join("tools", "nca.py"), "decrypt", *nca_ref(record), "--keys", keys, "--out", out],
        f"Could not decrypt {gamefiles.where(record)} (see above).")
    return out


def write_version():
    """version.txt: the game version of this folder, data.arc's, which the game's settings menu
    shows. Once (reset_game_files removes it with the rest). Only a label: one that can't be read
    doesn't stop the build."""
    path = os.path.join(ROOT, "version.txt")
    if os.path.isfile(path):
        return
    try:
        from arc import Arc
        from nso import build_id
        v = Arc(os.path.join(MODULES, "romfs.cfg")).version
        data = f"{v >> 16}.{(v >> 8) & 0xFF}.{v & 0xFF}"
        text = (f"{data}\n# game version of this folder (tools/build_game.py): the version, then what it is made of\n"
                f"main {build_id(os.path.join(EXEFS, 'main'))}\ndata.arc {data}\n")
    except (SystemExit, Exception) as e:   # (arc.py says what it can't read with SystemExit)
        log(f"  (the game version could not be read for version.txt: {e})")
        return
    with open(path, "w", newline="\n") as f:
        f.write(text)
    log(f"  game version {data} (version.txt)")


def game_library():
    """--game-dll's library, beside EXE (on macOS in the app's Frameworks): tools/game_dll.py."""
    if MACOS:
        return os.path.join(os.path.dirname(os.path.dirname(EXE)), "Frameworks", "ssbu_game.dylib")
    return os.path.join(os.path.dirname(EXE), "ssbu_game.so" if LINUX else "ssbu_game.dll")


def build_is_current(dll=False):
    """build/ssbu.exe is newer than the modules it is built from, was built from the runtime and the tools
    as they are (tools/skyline.py changed_source: this system's), and has SDL3.dll beside it if SDL3 is
    there to build with (on Linux: build-linux/ssbu; on macOS: build-mac/OpenSmash.app's program, with
    SDL3.framework in the app). Not
    on Windows and Linux when it was compiled for another instruction set than today's (tools/isa.py).
    dll (--game-dll): with game_library(), and both are newer than all of that; without it, with
    none (the builds remove it when they link the game into the program)."""
    library = game_library()
    if not os.path.isfile(EXE) or os.path.isfile(library) != dll:
        return False
    if not os.path.getsize(EXE):   # (an empty file, as a full disk or a power cut leaves it: the launcher asks for a build)
        return False
    if not MACOS:
        import isa
        if isa.built_for(os.path.dirname(EXE)) != isa.target(os.path.dirname(EXE))[0]:
            return False
    if MACOS and not os.path.isfile(os.path.join(os.path.dirname(os.path.dirname(EXE)), "Frameworks", "SDL3.framework", "SDL3")):
        return False
    if MACOS:
        import skyline
        if skyline.unfinished(ROOT):
            return False
    if not LINUX and not MACOS:
        import cc
        if cc.SDL3_DLL and not os.path.isfile(os.path.join(ROOT, "build", "SDL3.dll")):
            return False
    built = min(os.path.getmtime(p) for p in ([EXE, library] if dll else [EXE]))
    inputs = [os.path.join(EXEFS, n) for n in os.listdir(EXEFS)]
    nro = os.path.join(DUMP, "nro")
    inputs += [os.path.join(nro, n) for n in os.listdir(nro) if n.endswith(".nro")] if os.path.isdir(nro) else []
    if any(os.path.getmtime(p) >= built for p in inputs if os.path.isfile(p)):
        return False
    # the runtime and the tools: the files tools/skyline.py's check goes by, so both say the same. With a library their
    # dates decide: build_inputs.json is written for the program, which tools/runtime_fetch.py replaces alone, and so
    # says nothing of what an older library was made from
    import skyline
    why = skyline.changed_source(ROOT, EXE, than=built, by_date=dll,
                                 skip=skyline.not_built("linux" if LINUX else "macos" if MACOS else "windows"))
    if why:
        log(f"  {why}")
        return False
    # (SSBU_BUILD_COMMIT_CHECK, on unless 0) and the commit the program says it was built from is the sources' one,
    # or what it was built from is the same (tools/build_commit.py): the dates alone passed a program an update never built
    import build_commit
    return not build_commit.reason(ROOT, EXE, log=log)


def installed_ram_gb():
    if LINUX or MACOS:
        try:
            return os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES") / (1 << 30)
        except (ValueError, OSError):
            return None
    import ctypes
    kb = ctypes.c_ulonglong()
    if not ctypes.windll.kernel32.GetPhysicallyInstalledSystemMemory(ctypes.byref(kb)):
        return None
    return kb.value / (1 << 20)


def running_from(path):
    """Whether a process runs the program at `path` (macOS: libproc's processes and the file each
    one runs; without libproc, whether any process has the program's name)."""
    import ctypes
    try:
        libproc = ctypes.CDLL("/usr/lib/libproc.dylib")
        count = libproc.proc_listallpids(None, 0)
    except (OSError, AttributeError):
        libproc, count = None, -1
    if count < 0:
        return subprocess.run(["pgrep", "-x", os.path.basename(path)], capture_output=True).returncode == 0
    pids = (ctypes.c_int * (count + 256))()
    count = libproc.proc_listallpids(pids, ctypes.sizeof(pids))
    want = os.path.realpath(path)
    buf = ctypes.create_string_buffer(4096)
    for pid in pids[:max(count, 0)]:
        if pid <= 0 or libproc.proc_pidpath(pid, buf, len(buf)) <= 0:
            continue   # (another user's: not this folder's game)
        running = os.fsdecode(buf.value)
        try:
            if running == want or os.path.samefile(running, path):
                return True
        except OSError:
            pass
    return False


def in_use(path):
    """A running program's file can't be opened for writing (on Linux: "text file busy"; on
    macOS it can, so: whether a process runs it)."""
    if MACOS:
        return os.path.isfile(path) and running_from(path)
    try:
        with open(path, "r+b"):
            return False
    except FileNotFoundError:
        return False
    except PermissionError:
        return True
    except OSError as e:
        return e.errno == errno.ETXTBSY


HUNG_MIN_AGE = 60.0   # (seconds: a game younger than this may be booting, its window not made yet - never ended)


def _win32():
    """(Windows) kernel32 and user32 with the argument types used here (64-bit handles kept whole)."""
    import ctypes
    from ctypes import wintypes
    k32, u32 = ctypes.WinDLL("kernel32", use_last_error=True), ctypes.WinDLL("user32", use_last_error=True)
    k32.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    k32.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    k32.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    k32.GetSystemTimeAsFileTime.argtypes = [ctypes.POINTER(wintypes.FILETIME)]
    k32.ProcessIdToSessionId.argtypes = [wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
    k32.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
    k32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    k32.WaitForSingleObject.restype = wintypes.DWORD
    return ctypes, wintypes, k32, u32


def _image_path(ctypes, wintypes, k32, h):
    buf, size = ctypes.create_unicode_buffer(32768), wintypes.DWORD(32768)
    return os.path.normcase(buf.value) if k32.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)) else None


def windows_game_processes(path, min_age=None):
    """(Windows) [(pid, kept)] of the processes running the program at path: Toolhelp's process list, each one's image
    path (QueryFullProcessImageNameW) compared with path itself, and the top-level windows (EnumWindows). kept: the
    process may be a game someone uses, so it is never ended - it has a visible window, or it runs in another Windows
    session (another user's), or it started less than min_age seconds ago (HUNG_MIN_AGE: still booting, its window not
    made yet), or its age or session cannot be read. [] elsewhere, or when the list cannot be read."""
    if os.name != "nt":
        return []
    min_age = HUNG_MIN_AGE if min_age is None else min_age
    ctypes, wintypes, k32, u32 = _win32()

    class Entry(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD), ("cntThreads", wintypes.DWORD),
                    ("th32ParentProcessID", wintypes.DWORD), ("pcPriClassBase", ctypes.c_long), ("dwFlags", wintypes.DWORD),
                    ("szExeFile", ctypes.c_wchar * 260)]
    k32.Process32FirstW.argtypes = k32.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(Entry)]
    snap = k32.CreateToolhelp32Snapshot(0x2, 0)   # (TH32CS_SNAPPROCESS)
    if not snap or snap == wintypes.HANDLE(-1).value:
        return []
    want = os.path.normcase(os.path.abspath(path))
    name = os.path.basename(want)
    my_session = wintypes.DWORD()
    if not k32.ProcessIdToSessionId(os.getpid(), ctypes.byref(my_session)):
        my_session = None
    now = wintypes.FILETIME()
    k32.GetSystemTimeAsFileTime(ctypes.byref(now))
    now = (now.dwHighDateTime << 32) | now.dwLowDateTime
    pids, kept = [], set()
    try:
        e = Entry()
        e.dwSize = ctypes.sizeof(Entry)
        ok = k32.Process32FirstW(snap, ctypes.byref(e))
        while ok:
            if e.szExeFile.lower() == name:
                pid = e.th32ProcessID
                h = k32.OpenProcess(0x1000, False, pid)   # (PROCESS_QUERY_LIMITED_INFORMATION)
                if h:
                    try:
                        if _image_path(ctypes, wintypes, k32, h) == want:
                            pids.append(pid)
                            times = [wintypes.FILETIME() for _ in range(4)]
                            session = wintypes.DWORD()
                            if not k32.GetProcessTimes(h, *[ctypes.byref(t) for t in times]):
                                kept.add(pid)
                            else:
                                started = (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime
                                if (now - started) / 1e7 < min_age:
                                    kept.add(pid)
                            if my_session is None or not k32.ProcessIdToSessionId(pid, ctypes.byref(session)) \
                                    or session.value != my_session.value:
                                kept.add(pid)
                    finally:
                        k32.CloseHandle(h)
            ok = k32.Process32NextW(snap, ctypes.byref(e))
    finally:
        k32.CloseHandle(snap)
    proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def each(hwnd, _):
        pid = wintypes.DWORD()
        u32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids and u32.IsWindowVisible(hwnd):
            kept.add(pid.value)
        return True
    u32.EnumWindows(proc(each), 0)
    return [(pid, pid in kept) for pid in pids]


def end_process(pid, path):
    """(Windows) The process pid, if it still runs the program at path (checked again on the handle that ends it, so a
    pid used again by another program is never touched): TerminateProcess, then up to 10 s for it to end. True when
    it ended."""
    ctypes, wintypes, k32, _u32 = _win32()
    h = k32.OpenProcess(0x0001 | 0x00100000 | 0x1000, False, pid)   # (TERMINATE | SYNCHRONIZE | QUERY_LIMITED_INFORMATION)
    if not h:
        return False
    try:
        if _image_path(ctypes, wintypes, k32, h) != os.path.normcase(os.path.abspath(path)):
            return False
        k32.TerminateProcess(h, 1)
        return k32.WaitForSingleObject(h, 10000) == 0
    finally:
        k32.CloseHandle(h)


def program_holders_plan(processes, unattended, env=os.environ):
    """What to do about a program that can't be written (processes: windows_game_processes'): "end" the game
    processes when the launcher's build runs them over (unattended: --no-input, which only the launcher's update and
    maintenance builds pass; SSBU_END_HUNG_GAME not 0) and none is kept (a visible window, another session, younger
    than HUNG_MIN_AGE): a game that hangs after it was quit (0.5.5's first day: 10 updates stopped on "The game is
    running" hours after the last match); "close" when a kept game runs (the player's to close); "wait" when no
    process runs it (an antivirus reading the new file, the read-only attribute)."""
    if not processes:
        return "wait"
    if unattended and env.get("SSBU_END_HUNG_GAME", "").strip() != "0" and not any(kept for _pid, kept in processes):
        return "end"
    return "close"


def set_aside(path, shown_name, tries=3, pause=1.0, env=os.environ):
    """(Windows) A program or library still held - the game, or an antivirus reading it - can be renamed though not
    written: it becomes <name>.old, so the link writes a new one (0.5.7: 7 PCs whose build after the update stopped on
    "permission denied" for build\\ssbu.exe or ssbu_game.dll). An older .old is removed first when it can be; tried
    `tries` times. True when path is free now. SSBU_SET_ASIDE_PROGRAM=0: not tried, as 0.5.7."""
    if LINUX or MACOS or env.get("SSBU_SET_ASIDE_PROGRAM", "").strip() == "0":
        return False
    old = path + ".old"
    for i in range(tries):
        try:
            if os.path.exists(old):
                try:
                    os.remove(old)
                except OSError:   # (the last one still held as well: a numbered name)
                    old = f"{path}.{int(time.time())}.old"
            os.replace(path, old)
            log(f"  {shown_name} is held by another program: renamed to {os.path.basename(old)}, and a new one is built "
                "(the old one is removed by a later build)")
            return True
        except OSError:
            if i + 1 < tries:
                time.sleep(pause)
    return False


def free_program(path, shown_name, wait=10.0, recheck=2.0):
    """The game's program at path is to be built over and cannot be written (in_use): what holds it is ended, waited
    for or named (program_holders_plan). Raises Failed when it stays held."""
    if LINUX or MACOS:   # (in_use there is the running program's own ETXTBSY: the game runs, as before)
        raise Failed(f"The game is running from {shown_name}: close it, then run this again.")
    processes = windows_game_processes(path)
    plan = program_holders_plan(processes, NO_INPUT)
    if plan == "end":   # (looked at once more a moment later: ended only if still windowless then)
        time.sleep(recheck)
        processes = windows_game_processes(path)
        plan = program_holders_plan(processes, NO_INPUT)
    if plan == "end":
        pids = ", ".join(str(p) for p, _s in processes)
        log(f"  {shown_name} still runs with no window (process {pids}): a game that did not end when it was quit; "
            "ending it (SSBU_END_HUNG_GAME=0: not)")
        for pid, _kept in processes:
            end_process(pid, path)
    elif plan == "wait" and os.name == "nt":
        try:   # (the read-only attribute: what a copy from some archives or drives leaves)
            import stat
            if not os.stat(path).st_mode & stat.S_IWRITE:
                os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
                log(f"  {shown_name} was read-only: made writable")
        except OSError:
            pass
    end = time.time() + wait
    while in_use(path) and time.time() < end:
        time.sleep(0.5)
    if not in_use(path):
        return
    if plan in ("wait", "end") and set_aside(path, shown_name):   # (a game with its window open: closed by the player)
        return
    if plan == "wait":
        raise Failed(f"{shown_name} can't be written, though no game runs from it: another program holds it (most often "
                     "an antivirus reading it). Wait a minute, then run this again; if it stays, restart the PC.")
    pids = ", ".join(str(p) for p, _s in processes)
    raise Failed(f"The game is running from {shown_name}" + (f" (process {pids})" if pids else "") + ": close it, then "
                 "run this again. If no game window is open, end ssbu.exe in the Task Manager (Details tab).")


PLUGINS_FIRST_STAMP = os.path.join(DUMP, "skyline", "plugins_first.txt")


class PluginsFetch:
    """The standard plugins' downloads (tools/std_plugins.py fetch) while the game files are prepared; plugins_first waits
    for them. A first install's only (wanted)."""
    @staticmethod
    def wanted(a):
        return (getattr(a, "std_plugins", False) and not a.prepare_only and not LINUX and not MACOS and not os.path.exists(EXE)
                and os.environ.get("SSBU_PLUGINS_FIRST", "1").strip() != "0")

    def __init__(self, then=None):
        self.proc = subprocess.Popen([sys.executable, os.path.join("tools", "std_plugins.py"), "fetch"], cwd=ROOT,
                                     stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        self.said, self.then = b"", then   # (then: what is started once they are there)
        self.thread = threading.Thread(target=self.read, daemon=True)
        self.thread.start()

    def read(self):
        self.said = self.proc.stdout.read()
        if self.proc.wait() == 0 and self.then:
            self.then()

    def finish(self):
        """Whether it worked; what it said is shown now."""
        self.thread.join()
        code = self.proc.wait()
        for line in self.said.decode("utf-8", "replace").splitlines():
            log(line)
        return code == 0


class BootC:
    """main's C (and the SDK's) written while the game data is prepared (tools/boot_c.py), once the standard plugins are
    there: the first minute of the build, and the data's steps leave most of the processor idle. It runs at a lower
    priority than theirs. Whatever comes of it the build that follows is the same: a module whose C is not there, or was
    written for other hook points, is written then. SSBU_BOOT_C_EARLY=0: all in the build, as before."""
    def __init__(self, jobs, compiler=None):
        self.jobs, self.compiler, self.proc, self.lines = jobs, compiler, None, b""   # (compiler: its CompilerDownload)

    @staticmethod
    def wanted():
        return not LINUX and not MACOS and os.environ.get("SSBU_BOOT_C_EARLY", "1").strip() != "0"

    def start(self):
        self.proc = subprocess.Popen([sys.executable, os.path.join("tools", "boot_c.py"), os.path.join("dump", "exefs"),
                                      "--out", "build", "--jobs", str(self.jobs),
                                      *(["--compiler-coming"] if self.compiler else [])], cwd=ROOT,
                                     stdin=subprocess.PIPE if self.compiler else None, stdout=subprocess.PIPE,
                                     stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0))
        atexit.register(self.stop)   # (a build that fails does not leave it running)
        self.thread = threading.Thread(target=self.read, daemon=True)
        self.thread.start()
        if self.compiler:
            threading.Thread(target=self.say_ready, daemon=True).start()

    def read(self):
        self.lines = self.proc.stdout.read()

    def say_ready(self):
        """(SSBU_OCC: the program's C needs the compiler, tools/boot_c.py compiler_there) Once it is downloaded."""
        self.compiler.thread.join()
        try:
            if self.compiler.code == 0:
                self.proc.stdin.write(b"ready\n")
            self.proc.stdin.close()
        except OSError:   # (it ended before)
            pass

    stop = DataCheck.stop

    def finish(self):
        """Waits for it (the build would write what is left with the same processors) and shows what it wrote."""
        if not self.proc:   # (the plugins could not be fetched)
            return
        self.thread.join()
        said = [line for line in self.lines.decode("utf-8", "replace").splitlines() if line.strip()]
        if self.proc.wait():
            log("  (the program's C could not be written beside the data; the build writes it: "
                + (said[-1].strip() if said else "no reason given") + ")")
            return
        for line in said:
            if " files, " in line and not line.lstrip().startswith("["):
                log("  " + line)


def plugins_first(jobs=None, fetching=None):
    """(--std-plugins, the installer's way; SSBU_PLUGINS_FIRST=0: not here, after the build as before) The
    standard Skyline plugins fetched and listed BEFORE the game is built (tools/std_plugins.py fetch, tools/skyline.py
    sync), so the build writes main, the SDK and the shared scripts once, with the plugins' hook points and code
    patches in them (tools/skyline_seed). Fetched after it, as the installer did, the first build wrote and compiled
    them without, and the plugin build wrote them all again: 16 minutes of a first install, about 1 this way. A stamp
    (dump/skyline/plugins_first.txt) tells the installer the fetch is done. Never a reason to stop the build: on
    any failure the plugins are fetched after it, as before. fetching: the PluginsFetch begun earlier. The plugins' own C
    is not written here: the build writes it with the rest (skyline.sync c_later)."""
    if os.environ.get("SSBU_PLUGINS_FIRST", "1").strip() == "0":
        return False
    try:
        if os.path.exists(PLUGINS_FIRST_STAMP):
            os.remove(PLUGINS_FIRST_STAMP)
        log("  the standard Skyline plugins first, so the game's C is written once with their hooks in it")
        # (first the game's own fighter modules get their addresses, dump/nro/bases.txt, as the build has always
        # given them: before any plugin's. Listed after a plugin they would each sit one slot higher than in every
        # install made the old way, and two players' games must lay their modules out alike.)
        for cmd in ([sys.executable, os.path.join("tools", "skyline.py"), "bases"],
                    [sys.executable, os.path.join("tools", "std_plugins.py"), "fetch"],
                    [sys.executable, os.path.join("tools", "skyline.py"), "sync", "--c-later",
                     *(["--jobs", str(jobs)] if jobs else [])]):
            if fetching and "fetch" in cmd:
                if fetching.finish():
                    continue
                log("  (once more:)")
            if subprocess.run(cmd, cwd=ROOT).returncode:
                log("  (that did not work: the plugins are fetched and built in after the game, as before)")
                return False
        os.makedirs(os.path.dirname(PLUGINS_FIRST_STAMP), exist_ok=True)
        with open(PLUGINS_FIRST_STAMP, "w", newline="\n") as f:
            f.write("the standard plugins were fetched and listed before the build\n")
        return True
    except OSError as e:
        log(f"  (the plugins could not be fetched first: {e}; after the game, as before)")
        return False


RELEASE_TAG = re.compile(r"v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?")


def prebuilt_runtime_first(dll, env=os.environ):
    """(Windows, --game-dll, a release install: the launcher names its tag in OPENSMASH_RELEASE_TAG) Tell
    tools/recomp.py the release whose prebuilt runtime to take when only the runtime is to be made again
    (SSBU_PREBUILT_RUNTIME): the game library stays, the release's runtime is put in place, nothing is compiled.
    The installer put that runtime over the one built here after every build anyway (tools/runtime_fetch.py).
    SSBU_PREBUILT_RUNTIME=0: the runtime is compiled here first, as before. Returns the tag, or None."""
    if not dll or LINUX or MACOS:
        return None
    if env.get("SSBU_PREBUILT_RUNTIME", "").strip():   # (0: off; a tag: that one)
        return None if env["SSBU_PREBUILT_RUNTIME"].strip() == "0" else env["SSBU_PREBUILT_RUNTIME"].strip()
    tag = env.get("OPENSMASH_RELEASE_TAG", "").strip()
    if not RELEASE_TAG.fullmatch(tag):
        return None
    env["SSBU_PREBUILT_RUNTIME"] = tag
    return tag


def shaders_early(gb, data_check):
    """Whether the shaders may be begun beside the link (tools/recomp.py early_shaders): not over an install that was; the link
    itself wants the memory; not where blocks of the game's data are still searched for (a merged base), since that run reads the
    data and goes on past DataCheck.finish(), which changes the map."""
    return not os.path.exists(EXE) and (gb or 0) >= 12 and not (data_check and data_check.merged())


class Lap:
    """Where the time between "[9/9] Build the game" and the compiler goes, in one line of the log: 47 s of a tester's install
    (0.6.4-rc.3) passed there without one."""
    def __init__(self, now=time.monotonic):
        self.now, self.at, self.parts = now, now(), []

    def __call__(self, name):
        t = self.now()
        self.parts.append((name, t - self.at))
        self.at = t

    def line(self):
        return f"  (before the compile: {sum(s for _, s in self.parts):.0f} s: " + ", ".join(f"{n} {s:.0f}" for n, s in self.parts) + ")"


def build(a):
    log("[1/9] Check the tools")
    compiler = check_tools(accept=getattr(a, "accept_license", False))   # (a CompilerDownload when there is no compiler yet: it downloads during steps 3-8)

    log("\n[2/9] Install the Python packages")
    install_packages()
    if compiler:   # (after the packages: unpacking LLVM needs zstandard before Python 3.14)
        compiler.start()

    cfg, aoc, no_aoc = os.path.join(MODULES, "romfs.cfg"), os.path.join(MODULES, "aoc.cfg"), os.path.join(MODULES, "aoc.none")
    old = old_folder_version()   # (set up from another version before: set up again from 13.0.5's files)
    relocate_cfgs()   # (a moved or copied folder: its cfgs name dump/modules by the old path - SSBU_RELOCATE_CFG)
    exefs_done = not old and not [n for n in EXEFS_FILES if not os.path.isfile(os.path.join(EXEFS, n))]
    romfs_done = not old and romfs_cfg_ok(cfg) and romfs_checked()
    log("\n[3/9] Your folders")
    os.makedirs(DUMP, exist_ok=True)
    saved = load_saved()
    game = keys = firmware = fonts_from = None
    found = None   # (find_program's answer, once asked; the steps below read it, never set it)
    # (the launcher's build after an update, with the game set up already: a folder that can no longer be read is
    # left out rather than stopping the update - usable_folders. SSBU_UPDATE_NEEDS_GAME_FILES=1: as 0.5.7, it stops)
    if (NO_INPUT and a.game and exefs_done and romfs_done and aoc_done()
            and os.environ.get("SSBU_UPDATE_NEEDS_GAME_FILES", "").strip() != "1"):
        a.game, a.keys, found = usable_folders(a.game, a.keys, saved)
    if a.game and os.path.exists(no_aoc):   # (a game folder named now may have DLC that the last one hadn't)
        os.remove(no_aoc)
    # (a game folder named on the command line is always looked at: it may hold another version now)
    if a.game or old or not (exefs_done and romfs_done and aoc_done()):
        if not a.game and os.environ.get("SSBU_SAY_WHY_GAME_FILES", "").strip() != "0":
            # (said before the question: a launcher's build that cannot ask stops on it, and its report shows this line)
            why = []
            if old:
                why.append(f"the game was set up from {old}")
            else:
                if not exefs_done:
                    why.append("its program (dump\\exefs)")
                if not romfs_done:
                    why.append("its data (dump\\modules\\romfs.cfg, or a file it reads, is not there)")
            if not aoc_done():
                why.append("the DLC step (dump\\modules\\aoc.cfg)")
            log("  the game files are needed again for: " + ", ".join(why))
        game = ask_folder("game", a.game, saved)
    if missing_fonts(FONTS):
        # (no firmware: --no-firmware (a.firmware ""), or none last time (dump/fonts.none) unless --firmware names one now)
        if game and not missing_fonts(os.path.join(game, "fonts")):
            fonts_from = "game"
        elif a.firmware == "" or (a.firmware is None and os.path.exists(FONTS + ".none")):
            fonts_from = "open"
        else:
            fonts_from = "firmware"
    if game:
        keys = ask_folder("keys", a.keys, saved)
    if fonts_from == "firmware":
        firmware = ask_folder("firmware", a.firmware, saved)   # (None: none, the open fonts)
        if not firmware:
            fonts_from = "open"
        elif not keys:
            keys = ask_folder("keys", a.keys, saved)
    if not keys:
        log("  none needed: the steps that read them are done")

    def the_program():
        nonlocal found
        # (the program and data set up already: only which game it is and its DLC are read - no plain .nsz copy)
        found = found or find_program(game, keys, quick=exefs_done and romfs_done and not old)
        return found

    if old:
        upgrade_old_folder(old, game, the_program()[2], keys)

    ahead = RuntimeAhead(getattr(a, "game_dll", False)) if (MACOS or LINUX) and not a.prepare_only and not (exefs_done and romfs_done) else None
    log(shown("\n[4/9] Copy the game's program (dump\\exefs)"))
    if exefs_done:
        if game:
            check_same_game(the_program()[2])
        log("  already done")
    else:
        import game_version
        problem = game_version.scan_problem(the_program()[2])   # (the files say so: nothing copied out)
        if problem:
            raise Failed(problem)
        extract_exefs(the_program()[2], keys)
        check_program(the_program()[2], game)

    boot_c = fetching = None
    if PluginsFetch.wanted(a):
        if BootC.wanted() and not romfs_done:   # (nothing to do it beside otherwise)
            gb = installed_ram_gb()
            boot_c = BootC(min(a.jobs or 99, jobs_for_ram(gb) if gb else 4), compiler)   # (as many writers as the build's: gen_jobs)
        fetching = PluginsFetch(then=boot_c.start if boot_c else None)

    log(shown("\n[5/9] The fonts: your firmware's (dump\\fonts), or the open ones without it"))
    if fonts_from is None:
        log("  already done")
    elif fonts_from == "open":
        use_open_fonts()
    elif fonts_from == "game":
        os.makedirs(FONTS, exist_ok=True)
        for n in FONT_FILES:
            shutil.copyfile(os.path.join(game, "fonts", n), os.path.join(FONTS, n))
        log(f"  copied the six fonts from {os.path.join(game, 'fonts')}")
    else:
        extract_fonts(firmware, keys)
        missing = missing_fonts(FONTS)
        if missing:
            # (the most common setup stop on the Discord: a firmware newer than the keys, whose .nca files the
            # keys cannot open. The build goes on with the open fonts; the runtime takes the firmware's font of
            # each type that was found and the open one for the rest - runtime/hle_pl.c.)
            log(f"  WARNING: these fonts were not in {firmware}: {', '.join(missing)}. Most often the firmware is "
                "newer than your keys (keys dumped before your Switch's latest system update cannot open it), or "
                "the folder lacks some of the firmware's .nca files.")
            log("  The build goes on with the open fonts in their place. For your console's own fonts, fix the keys "
                "or the firmware folder and run the installer again with the firmware (--firmware here).")
            use_open_fonts()
            fonts_from = "open"
    if fonts_from in ("game", "firmware") and os.path.exists(FONTS + ".none"):   # (the firmware's now, not the open ones)
        os.remove(FONTS + ".none")

    log(shown("\n[6/9] Connect your game data (dump\\modules\\romfs.cfg)"))
    data_check = None   # (a DataCheck: the updated data's blocks, checked beside the build)
    if romfs_done:
        log("  already done")
    else:
        if os.path.exists(cfg):
            log(f"  {cfg} reads a file that is not there any more: setting it again")
        data_check = write_romfs_cfg(game, keys, the_program)
        if not data_check and not romfs_checked():   # (left by a build cut short, of data set up another way since)
            os.remove(verify_pending())
    try:
        check_game_data(cfg, game or saved.get("game"))
    except Failed:
        if not data_check:
            raise
        log("  the game data is checked first, then read again")   # (a block to mend, perhaps: DataCheck)
        data_check.start()
        data_check.finish()
        data_check = None
        check_game_data(cfg, game or saved.get("game"))

    log(shown("\n[7/9] Turn on your DLC (dump\\modules\\aoc.cfg)"))
    # (DLC added to the game folder after the first build was never seen: with a game folder named, its DLC is
    # read again - only the packages' headers and metadata, quick - unless it has none: then an aoc.cfg made
    # by hand from another folder stays)
    again = bool(a.game) and os.path.exists(aoc)
    if aoc_done() and not again:
        log("  already done")
    else:
        _path, title, rec, result = the_program()
        dlc = dlc_folder(game, rec, result["contents"])
        if not dlc and again:
            log(f"  no DLC in {game}: dump\\modules\\aoc.cfg stays as it is")
        elif not dlc:
            log(f"  no dlc folder in {game}, and no DLC among its files: no DLC")
            with open(no_aoc, "w", newline="\n") as f:   # (so that the game files are not asked for again for this)
                f.write("no DLC was found in the game files; give --game to look again\n")
        else:
            # (read again over an aoc.cfg already there: --merge keeps the DLC added since from another folder, by the
            # launcher's Settings > DLC, and adds what the game folder holds)
            run([sys.executable, os.path.join("tools", "nca.py"), "aoc-cfg", dlc, "--keys", keys,
                 "--out", os.path.join("dump", "modules", "aoc.cfg"), "--app", f"{title & ~0xFFF:016X}"]
                + (["--merge"] if again else []),
                f"Could not read the DLC in {dlc} (see above).")

    log(shown("\n[8/9] Take out the fighters (dump\\nro)"))
    fighters = ([sys.executable, os.path.join("tools", "arc.py"), "nro"],
                "Could not read the fighters from the game data (see above). Check that the game data from step 6 is "
                "the game's, with your update applied.")
    try:
        run(*fighters)
    except Failed:
        if not data_check:
            raise
        log("  the game data is checked first, then read again")   # (a block to mend, perhaps: DataCheck)
        data_check.start()
        data_check.finish()
        data_check = None
        run(*fighters)
    # (0.6.2, BFDDE6B5) fighters bases.txt lists whose file is gone: taken out again; a plugin copy gone: its row removed
    import nro_repair
    still = nro_repair.fix(ROOT, log=log)
    if still:
        raise Failed(nro_repair.message(still))
    write_version()
    if data_check:
        data_check.start()   # (after the fighters are out: both read the disk; it gives the plain copy back itself)
    else:
        given_back = trim_plain_copy()
        if given_back:
            log(given_back)

    exe = os.path.relpath(EXE, ROOT)
    if MACOS:   # (the app the program is in)
        exe = os.path.relpath(os.path.dirname(os.path.dirname(os.path.dirname(EXE))), ROOT)
    log(f"\n[9/9] Build the game ({exe})")
    lap = Lap()
    # (a first install whose compiler is still being downloaded: the plugins are listed meanwhile)
    listed = bool(compiler) and getattr(a, "std_plugins", False) and not a.prepare_only and not os.path.exists(EXE)
    if listed:
        plugins_first(a.jobs, fetching)
    if compiler:
        compiler.finish()
    lap("plugins and compiler" if listed else "compiler")
    if a.prepare_only:
        if data_check:
            data_check.finish()
        log("  not now (--prepare-only): everything the build needs is ready")
        online_files(log)   # (issue #389: a prepare-only run, an update's, left them out)
        return
    dll = getattr(a, "game_dll", False)
    current = build_is_current(dll)
    lap("what is there")
    if current:
        log(f"  {exe} is newer than everything it is built from: nothing to do (delete it to build again)")
    else:
        if in_use(EXE):
            free_program(EXE, exe)
        if dll and in_use(game_library()):   # (the game's library: held the same way - an antivirus, a game not ended)
            free_program(game_library(), os.path.relpath(game_library(), ROOT))
        lap("files in use")
        if getattr(a, "std_plugins", False) and not LINUX and not MACOS:
            if not listed:
                plugins_first(a.jobs, fetching)
            lap("plugins")
            if boot_c:
                boot_c.finish()
            lap("the program's C")
        if not MACOS:
            log("  for {}: {}".format(*instruction_set()))
        jobs = gen_jobs = a.jobs
        gb = installed_ram_gb()
        if not jobs:
            budget = os.environ.get("SSBU_COMPILE_MEMORY_MB", "").strip() != "0"
            jobs, gen_jobs = jobs_for_pc(gb, os.cpu_count(), budget) if gb else (4, 4)
            log(f"  {jobs} jobs at a time, for {gb:.0f} GB of RAM" + (f" and {os.cpu_count()} processor threads" if jobs != gen_jobs else "")
                if gb else f"  {jobs} jobs at a time (the RAM size is unknown)")
        if LINUX:
            if data_check and data_check.merged():   # (its search reads the data and may change the map: shaders_early)
                os.environ.pop("SSBU_SHADERS_EARLY", None)
            build_linux_program(jobs, dll, gen_jobs, ahead)
            if data_check and data_check.finish():
                build_linux_program(jobs, dll, gen_jobs)
            data_check = None
        elif MACOS:
            build_mac_program(jobs, dll, gen_jobs if a.jobs else mac_writers(gen_jobs), ahead)
            if data_check and data_check.finish():
                build_mac_program(jobs, dll, gen_jobs if a.jobs else mac_writers(gen_jobs))
            data_check = None
        else:
            lap("processor and memory")
            import cc
            lap("compiler's files")
            if not cc.SDL3_DLL:
                log("  (no SDL3 in deps\\SDL3: Xbox controllers and the keyboard only - setup guide's SDL3 step)")
            import occ_build
            log(f"  the first build takes {occ_build.first_build()}; later ones take minutes unless the compiler, its flags or "
                "runtime/recomp.h changed; if it stops, run this again to carry on")
            prebuilt_runtime_first(dll)
            recomp = ([sys.executable, os.path.join("tools", "recomp.py"), "all", os.path.join("dump", "exefs"),
                       "--out", "build", "--jobs", str(jobs), *(["--gen-jobs", str(gen_jobs)] if gen_jobs != jobs else []),
                       *(["--game-dll"] if dll else [])],
                      "The build failed (see above). If the PC ran out of memory, build with fewer jobs at a time: open "
                      "OpenSmash.exe, set Compiler jobs to 4, and press Set up and build again.",
                      {cc.LINK_FAILED: "The game compiled, but the linker could not put it together: the message above says why."})
            if os.environ.get("SSBU_SHADERS_EARLY") == "1":   # (the installer's, before the shaders: recomp.py early_shaders)
                if not shaders_early(gb, data_check):
                    del os.environ["SSBU_SHADERS_EARLY"]
                else:
                    import glslang_lib
                    glslang_lib.ensure(os.path.join(os.path.dirname(EXE), glslang_lib.DLL_NAME), log=log)
            lap("shader translator")
            log(lap.line())
            build_with_newer(recomp, getattr(a, "accept_license", False))
            if data_check and data_check.finish():
                build_with_newer(recomp, getattr(a, "accept_license", False))
            data_check = None
    if data_check:   # (nothing was built)
        data_check.finish()
    if MACOS and current:
        mac_shader_texts()
    if LINUX and current:
        tidy_objects(ahead)
    if not LINUX and not MACOS:
        # the Vulkan renderer's shader translator (glslang, ssbu_glslang.dll beside the program): fetched once,
        # made again when stale; without it Vulkan does not start and Direct3D 11 draws, so a failure is not fatal
        import glslang_lib
        glslang_lib.ensure(os.path.join(os.path.dirname(EXE), glslang_lib.DLL_NAME), log=log)
    trim_after_build()
    if not LINUX and not MACOS and os.path.isfile(EXE):
        # (SSBU_COMPACT, or "Save disk space": the objects and the compiler stored compressed by Windows, tools/compact.py;
        # never a reason to fail a build that worked; the shaders are done by tools/shader_aot.py when it finishes)
        try:
            import compact
            if compact.put_off(ROOT):   # (a slow disk: compact.py LATER)
                log("  (this disk is slow: the files are stored compressed once the game can be played)")
            elif os.environ.get("SSBU_COMPACT_LATER") != "1":   # (1: the installer runs it beside the shaders' preparation)
                compact.run_from_env(ROOT, only=("obj", "c", "deps", "nro", "images", "dll"), log=log)
        except Exception as e:   # (an update cut short that left tools/compact.py out, say: the build still worked)
            log(f"  (nothing compressed: {e})")
    if MACOS and os.path.isfile(EXE):
        mac_space_and_shaders()
    # (Discord's files: tools/online_files.py)
    online_files(log)
    if LINUX:
        log(f"\nThe game's program is built: {exe}")   # (no "ready": the shaders come after it)
    elif MACOS:
        log(f"\nThe game's program is built: {exe}")
    else:
        log("\nDone: build\\ssbu.exe is ready. Start the game with OpenSmash.exe.")


def mac_space_and_shaders():
    """macOS: the shaders, and beside their first seconds the files stored compressed (some 5 s, at a low priority; nothing of the
    preparation reads them). With little room (4 GB) one after the other: the preparation counts the free space as it begins."""
    import disk_room
    free = disk_room.free_gb(ROOT)
    if free is not None and free < 4:
        mac_disk_space()
        mac_shaders_made()
        return
    said = []
    beside = threading.Thread(target=mac_disk_space, args=(None, said.append), daemon=True)
    beside.start()
    mac_shaders_made()
    beside.join()
    for line in said:
        log(line)


def mac_disk_space(tree=None, log=None):
    """macOS, after a build that worked, with "Save disk space" on: the modules' images and the fighters' files stored compressed
    (the objects are by then: tools/tidy.py), and the shader texts an older version made removed. Never a reason to fail the build."""
    tree, log = tree or ROOT, log or globals()["log"]
    try:
        import compact
        compact.run_from_env(tree, only=("nro", "images"), log=log)
        import shader_aot
        cache = os.path.join(tree, "dump", "shadercache")
        if os.path.isdir(cache) and shader_aot.drop_unused_on(tree):
            shader_aot.drop_old_versions(cache, log)
    except Exception as e:
        log(f"  (disk space: {e})")


def online_files(log):
    """Discord's files (runtime/net_discord.c: sign-in and Rich Presence; off Windows the id alone, for the web launcher's
    sign-in), beside the program: tools/online_files.py, which the updates and the launchers' Play run too. Never fatal."""
    import online_files as of
    of.ensure(os.path.dirname(EXE), log=log)


def build_linux_program(jobs, dll=False, gen_jobs=None, ahead=None):
    """build-linux/ssbu: the game's C generated into build/ (gen_jobs processes, else jobs), then compiled and linked
    for Linux (dll: --game-dll). ahead: a RuntimeAhead."""
    retry = (f"If the PC ran out of memory, build with fewer jobs at a time: bash install-opensmash.sh --jobs "
             f"{max(1, jobs // 2)}")
    import occ_build
    log(f"  the first build takes {occ_build.first_build()}; later ones take minutes unless the compiler, its flags or "
        "runtime/recomp.h changed; if it stops, run this again to carry on")
    unpack_objects()
    log("  the game's code, as C:")
    run([sys.executable, os.path.join("tools", "recomp.py"), "all", os.path.join("dump", "exefs"), "--out", "build",
         "--jobs", str(gen_jobs or jobs), "--generate-only"],
        "The game's code could not be turned into C (see above). " + retry)
    if ahead:
        ahead.finish()
    tc = linux_toolchain()
    # (built again for another instruction set or with another C library's headers; and without a record, as an older version
    # built it: with its flags, isa.LEGACY_CLANG, which are no target's today)
    if not tc.vkd3d_current():
        log(f"  the shader compiler (vkd3d-shader), once (for {tc.ISA}):")
        run([sys.executable, os.path.join("tools", "linux", "build_vkd3d.py"), "linux"],
            "vkd3d-shader could not be built (see above).")
    log("  compiling it for Linux:")
    run([sys.executable, os.path.join("tools", "linux", "build_linux.py"), "--port", ROOT, "--out", "build-linux",
         "--jobs", str(jobs), *(["--game-dll"] if dll else [])],
        "The build failed (see above). " + retry)


def unpack_objects():
    """Linux: the objects of the last build there again (tools/linux/objstore.py), before anything looks whether one is."""
    linux_toolchain()   # (tools/linux on the path)
    import objstore
    objstore.unpack(ROOT, log=lambda line: log("  " + line))


def tidy_objects(ahead=None):
    """Linux, the program up to date: what a build killed while it packed or unpacked its objects left (hundreds of MB) goes now,
    not at the next one that has something to do (tools/linux/objstore.py tidy)."""
    if ahead:   # (it unpacked them, and may still write some)
        ahead.finish()
    here = os.path.join(ROOT, "tools", "linux")
    if here not in sys.path:
        sys.path.insert(0, here)
    try:
        import objstore
        objstore.tidy(ROOT, log=lambda line: log("  " + line))
    except Exception as e:
        log(f"  (disk space: {e})")


class RuntimeAhead:
    """macOS and Linux: the part of the build that no game file changes (the runtime and the codecs, on Linux vkd3d-shader too:
    build_mac.py --ahead, build_linux.py --ahead) compiled while the game's files are read, which leaves most processors idle. Whatever comes of it the build is the same: what is not
    there, or not up to date, it compiles as before. SSBU_RUNTIME_AHEAD=0: nothing ahead."""
    def __init__(self, dll=False):
        self.proc = None
        if os.environ.get("SSBU_RUNTIME_AHEAD", "").strip() == "0":
            return
        try:
            if LINUX:   # (now, not while it runs: an old object would take the place of the one it had just made)
                unpack_objects()
            script = [os.path.join("tools", "linux", "build_linux.py"), "--out", "build-linux"] if LINUX else [os.path.join("tools", "mac", "build_mac.py")]
            self.proc = subprocess.Popen([sys.executable, *script, "--ahead", "--port", ROOT,
                                          *(["--game-dll"] if dll else [])],
                                         cwd=ROOT, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        except OSError:
            return
        atexit.register(self.stop)
        log("  the program's own part is compiled in the background meanwhile")

    def stop(self):
        if self.proc and self.proc.poll() is None:   # (with its compilers)
            with contextlib.suppress(OSError):
                os.killpg(self.proc.pid, signal.SIGTERM)

    def finish(self):
        if self.proc:
            self.proc.wait()


def mac_writers(gen_jobs):
    """The processes writing the game's C: a processor each with our own compiler (tools/mac/gen_mac.py), whose twenty take 2 GB
    together (measured); as many as the memory holds of clang's (gen_jobs)."""
    ours = platform.machine() == "arm64" and os.environ.get("SSBU_OCC", "").strip() != "0"
    return max(gen_jobs, os.cpu_count() or 1) if ours else gen_jobs


def mac_shader_texts():
    """The shaders' texts (tools/mac/shader_ahead.py, which build_mac.py runs beside its link) when the program is up to date: a build
    stopped after the link, or a full disk, left them out, and no later one would have made them. Nothing to do where they are there.
    Never a reason to fail: without them the game makes each shader at its first draw."""
    if os.environ.get("SSBU_SHADER_AHEAD") == "0" or not os.path.isfile(os.path.join(MODULES, "romfs.cfg")):
        return
    if subprocess.run([sys.executable, os.path.join("tools", "mac", "shader_ahead.py"), "--tree", ROOT, "--if-needed"], cwd=ROOT).returncode:
        log("  the shaders were not prepared: the game makes each at its first draw, and the next setup tries again")


def mac_shaders_made(tree=None):
    """Every listed shader compiled for this Mac's GPU (tools/mac/shader_state.py: ssbu --warm-shaders), so that the game has them
    all before its menu and makes none in a match. The longest step on a Mac without a fan (six and a half minutes on an M4 the first time);
    later ones make only what is new, or all after macOS was updated; one stopped halfway goes on where it was. The same command as the
    launcher's before Play, which finds them made then, or makes what is missing. Never a reason to fail. SSBU_SHADER_READY=0: not made."""
    import bigdir
    tree = tree or ROOT
    cache = os.path.join(tree, "dump", "shadercache")
    if os.environ.get("SSBU_SHADER_READY") == "0" or not os.path.isdir(cache) or not any(n.startswith("ahead_m") and n.endswith(".pack") for n in bigdir.listdir(cache)):
        return
    log("  the shaders, compiled for this Mac's graphics (the first time some minutes; if it stops, run this again to carry on):")
    try:
        if subprocess.run([sys.executable, os.path.join(tree, "tools", "shader_aot.py"), "--priority", "high"], cwd=tree).returncode:
            log("  not all shaders were compiled: OpenSmash prepares the rest before the game starts")
    except OSError as e:
        log(f"  the shaders were not compiled: {e}")


def build_mac_program(jobs, dll=False, gen_jobs=None, ahead=None):
    """build-mac/OpenSmash.app: the game's C generated into build/, then compiled and linked for
    macOS, with the Mac kept from sleeping while this runs (an idle Mac would stop the build). dll:
    --game-dll. gen_jobs: the processes writing the C, where they are not as many as the compilers. ahead: a RuntimeAhead."""
    import disk_room
    rebuild = '"launchers/Build OpenSmash.command"'
    if not os.path.isfile(os.path.join(ROOT, "launchers", "Build OpenSmash.command")):
        rebuild = (os.path.relpath(sys.executable, ROOT) if sys.executable.startswith(ROOT + os.sep) else sys.executable) + \
            " tools/build_game.py"
    retry = (f"If the Mac ran out of memory, build with fewer jobs at a time: in Terminal, in this folder, run  "
             f"{rebuild} --jobs {max(1, jobs // 2)}")
    try:
        subprocess.Popen(["caffeinate", "-i", "-w", str(os.getpid())], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    except OSError:
        pass
    log("  this takes a few minutes, more on an older Mac; if it stops, run this again to carry on")
    # (Discord's file is part of what the app's signature covers: there before build_mac.py signs, fetched meanwhile)
    said = []
    online = threading.Thread(target=online_files, args=(said.append,), daemon=True)
    online.start()
    log("  the game's code, as C and by OpenSmash's own compiler:")
    run([sys.executable, os.path.join("tools", "mac", "gen_mac.py"), "all", os.path.join("dump", "exefs"), "--out", "build",
         "--jobs", str(gen_jobs or jobs)],
        "The game's code could not be turned into C (see above). " + retry)
    if ahead:
        ahead.finish()
    online.join()
    for line in said:
        log(line)
    log("  compiling it for macOS:")
    run([sys.executable, os.path.join("tools", "mac", "build_mac.py"), "--port", ROOT, "--jobs", str(jobs),
         *(["--game-dll"] if dll else [])],
        "The build failed (see above). " + retry, {disk_room.EXIT: disk_room.FULL})


def main():
    launcher = "Install OpenSmash.command" if MACOS else "OpenSmash.exe"
    ap = argparse.ArgumentParser(description=f"Build the game from your own files ({launcher}).")
    ap.add_argument("--game", help=f"the folder with the game's files (asked; default {FOLDERS['game'][1]})")
    ap.add_argument("--keys", help=f"the folder with prod.keys and title.keys (asked; default {FOLDERS['keys'][1]})")
    ap.add_argument("--firmware", help="the folder with the firmware's .nca files, for your console's own fonts "
                                       "(optional: asked; without one the game uses the open fonts of third_party/fonts_open)")
    ap.add_argument("--no-firmware", dest="firmware", action="store_const", const="",
                    help="no firmware, and not asked for: the game uses the open fonts of third_party/fonts_open (no Chinese, "
                         "Japanese or Korean text); fonts taken from a firmware before stay")
    ap.add_argument("--jobs", type=int, help="how many files to compile at a time (default: by the RAM)")
    ap.add_argument("--check", action="store_true", help="only check the tools (step 1) and stop")
    ap.add_argument("--prepare-only", action="store_true", help="do every step but the build itself (9)")
    ap.add_argument("--game-dll", action="store_true",
                    help="link the game's modules into a library of their own beside the program, which the program "
                         "loads at start, rather than into the program (tools/game_dll.py)")
    ap.add_argument("--std-plugins", action="store_true",
                    help="fetch and list the standard Skyline plugins before the build, so the game's C is written once "
                         "(the installer's way; SSBU_PLUGINS_FIRST=0 turns it off)")
    ap.add_argument("--no-input", action="store_true",
                    help="never ask (the launcher's build): last time's folders (dump/build_folders.txt) are used, and "
                         "a folder still needed and not saved stops the build with a message instead of a question")
    ap.add_argument("--accept-license", action="store_true",
                    help="accept Microsoft's license terms for the compiler's download without asking (only if you have read "
                         "and accept them)")
    ap.add_argument("--check-ready", action="store_true",
                    help="only say (exit status 0) whether steps 3 to 8 are done, so that no game files are needed")
    a = ap.parse_args()
    global NO_INPUT
    NO_INPUT = a.no_input
    saving = save_disk_apply()
    if saving:
        log("Save disk space is on (the launcher's Settings > Storage): " + ", ".join(f"{k}={v}" for k, v in sorted(saving.items())))
    if a.check_ready:
        return 0 if prepared() else 1
    try:
        if a.check:
            log("[1/9] Check the tools")
            check_tools(fetch=False)
            log("\nThe tools are ready.")
        else:
            import build_lock
            with build_lock.hold(ROOT, log):   # (another build of this folder ends first)
                build(a)
    except Failed as e:
        import disk_room
        full = disk_room.when_full(ROOT)   # (what failed for want of space says something else, or nothing)
        if str(e) == disk_room.FULL:   # (the step said so as it failed)
            full = None
        what = str(e).split(" If the Mac ran out of memory")[0] if MACOS else e   # (build_mac_program's advice: not for a full disk)
        log(f"\nERROR: {full} (What failed: {what})" if full else f"\nERROR: {e}")
        return COMPILER_FAILED if isinstance(e, CompilerFailed) else 1
    except OSError as e:
        import disk_room
        full = disk_room.when_full(ROOT)
        blocked = patient.blocked(e)
        if blocked and not full:   # (0.6.5: the compiler's test program, and only Python's own trace said so)
            import traceback
            traceback.print_exc()
            log(f"\nERROR: {blocked}")
            return 1
        if not full:
            raise
        log(f"\nERROR: {full} ({e})")
        return 1
    except KeyboardInterrupt:
        log("\nStopped. Run this again to carry on from here.")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
