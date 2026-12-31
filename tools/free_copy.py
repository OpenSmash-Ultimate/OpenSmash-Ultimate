# SPDX-License-Identifier: GPL-3.0-or-later
"""The 14 GB copy of the game's data an older set-up made, given back ("Save disk space", Settings > Storage).

Up to 0.6.3 the set-up decrypted the game's own NCA into dump/modules/base-01006a800016e000.nca (tools/build_game.py decrypt_once), and
the game reads that. Since 0.6.4 a new install reads the player's own file where it lies, decrypted as it is read (tools/nca.py
romfs.crypt). This tool takes an install that was updated from the first way to the second, with nothing set up or built again:

    python tools/free_copy.py [--arena <SSBU Arena's folder>]...      the last line is what came of it, as JSON

  1. the player's file is looked for in the folder the set-up was run from (dump/build_folders.txt). It has to be the same game, whole,
     encrypted (an .nsz is compressed: it cannot be read in place), on a disk inside this computer (tools/drives.py not_sure);
  2. every byte of the game's data in it is compared with the copy (paused while a game runs; a run cut short goes on where it was);
  3. romfs.crypt, the layer maps and the three cfgs are pointed at it, romfs.cfg last, each in one step, with both files there;
  4. the game is started once with no window on a data folder of its own, until it has written its first save;
  5. SSBU Arena, when it reads the copy too, makes its link again (its own scripts/shared_gamedata.py), and no longer names the copy;
  6. only then the copy is deleted, when no program has it open.

Stopped anywhere, by a power cut too, the game reads the copy or the player's file, whole, and the next run goes on. Where a condition is
not met, or a step fails, the cfgs are as they were, the copy stays, and dump/free_copy.json says why (OpenSmash.Core CopyCleanup.cs has
the sentences). Only files OpenSmash made, by their exact names, in this install's dump/modules, are ever removed; never through a link.
With the setting off nothing is looked at. OPENSMASH_FREE_COPY=0: never."""
import contextlib
import json
import os
import random
import re
import shutil
import stat
import struct
import subprocess
import sys
import threading
import time
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
import build_game   # noqa: E402
import drives   # noqa: E402
import gamefiles   # noqa: E402
import nca as N   # noqa: E402
import save_disk   # noqa: E402
import trim   # noqa: E402
import update   # noqa: E402

COPY = re.compile(r"(?:base|update)-01006a800016e[08]00\.nca")   # (build_game.decrypt_once's names, and no other)
CFGS = ("romfs_base.cfg", "romfs_vanilla.cfg", "romfs.cfg")   # (romfs.cfg last: what the game reads)
MODDED = "romfs_mods.layers"   # (tools/mods.py MODDED_MAP: a cfg with this in it is one with mods)
OURS = re.compile(r"romfs_mods\.layers\.[0-9a-f]{8}\.layers")
BEFORE = ".before-cleanup"
STATE = "free_copy.json"
PIECE = 32 << 20
PAUSE = 1.0
PATIENCE = 300.0   # (seconds the game may take to its first save: 10 to 20 on an SSD)
SAVE_SIZE = 0x5B4AF8   # (OpenSmash.Core CompleteSave.cs Size)


class Keep(Exception):
    """The copy stays: `why` is one of CopyCleanup.cs' words, `detail` a file or a reason."""

    def __init__(self, why, detail=""):
        super().__init__(f"{why}: {detail}")
        self.why, self.detail = why, detail


class Later(Exception):
    """Not now (a game runs, a program has the file open): the next run."""


def step(name):
    """(the tests stop a run here)"""


# ---- small things --------------------------------------------------------------------------------
def modules_of(root):
    return os.path.join(root, "dump", "modules")


def linked(path):
    """A symbolic link, a junction, or any other reparse point but a file Windows stores compressed (which os.lstat does not show)."""
    st = os.lstat(path)
    return stat.S_ISLNK(st.st_mode) or getattr(st, "st_reparse_tag", 0) in (0xA000000C, 0xA0000003)


def own_file(path):
    """A regular file under this one name alone."""
    try:
        st = os.lstat(path)
    except OSError:
        return False
    return stat.S_ISREG(st.st_mode) and not linked(path) and st.st_nlink == 1


def stamp(path):
    st = os.stat(path)
    return [st.st_size, st.st_mtime_ns]


def same(a, b):
    try:
        return os.path.normcase(os.path.realpath(a)) == os.path.normcase(os.path.realpath(b))
    except (OSError, ValueError):
        return False


def read_text(path):
    """A cfg's text. UTF-8; up to 0.6.4 tools/nca.py and tools/update.py wrote it in Windows' own code page (a name with an accent)."""
    with open(path, "rb") as f:
        raw = f.read()
    try:
        return raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        if os.name != "nt":
            raise
        return raw.decode("mbcs", "strict")


def in_utf8(modules):
    """The cfgs an older set-up wrote in Windows' own code page, in UTF-8, as every reader has them (the same words)."""
    for name in CFGS:
        path = os.path.join(modules, name)
        try:
            with open(path, "rb") as f:
                f.read().decode("utf-8-sig")
        except FileNotFoundError:
            pass
        except UnicodeDecodeError:
            write_text(path, "\n".join(lines_of(read_text(path))) + "\n")


def write_text(path, text):
    """Whole or not at all, also when the PC stops in the middle."""
    with open(path + ".partial", "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
        f.flush()
        os.fsync(f.fileno())
    N.put_in_place(path + ".partial", path)


def names_on_disk(folder):
    """(Linux, macOS) The renames in this folder really written."""
    if os.name != "nt":
        f = os.open(folder, os.O_RDONLY)
        try:
            os.fsync(f)
        finally:
            os.close(f)


def lines_of(text):
    return [l.strip() for l in text.splitlines() if l.strip()]


def read_state(root):
    try:
        with open(os.path.join(root, "dump", STATE), encoding="utf-8") as f:
            state = json.load(f)
        return state if isinstance(state, dict) else {}
    except (OSError, ValueError):
        return {}


def write_state(root, state):
    write_text(os.path.join(root, "dump", STATE), json.dumps(state, indent=1) + "\n")


@contextlib.contextmanager
def alone(root):
    """One run at a time."""
    with open(os.path.join(root, "dump", "free_copy.lock"), "a+b") as f:
        try:
            if os.name == "nt":
                import msvcrt
                f.seek(0)
                msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            raise Later("another run is at it") from None
        yield


def game_program(root):
    """As OpenSmash.Avalonia/Core/Project.cs GameExecutable."""
    if os.name == "nt":
        return os.path.join(root, "build", "ssbu.exe")
    if sys.platform == "darwin":
        apps = [os.path.join(root, "build-mac", n + ".app", "Contents", "MacOS", "ssbu") for n in ("OpenSmash", "WindowSmash")]
        return next((a for a in apps if os.path.exists(a)), apps[0])
    return os.path.join(root, "build-linux", "ssbu")


def playing(root):
    if sys.platform == "darwin":
        return build_game.running_from(game_program(root))
    import shader_aot
    return shader_aot.game_running(os.path.join(root, "dump", "shadercache"))


def held(path):
    """Whether a program has the file open."""
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes
        k = ctypes.WinDLL("kernel32", use_last_error=True)
        k.CreateFileW.restype = wintypes.HANDLE
        h = k.CreateFileW(N.long_path(path), 0x80000000, 0, None, 3, 0, None)   # (GENERIC_READ, shared with nobody)
        if h == wintypes.HANDLE(-1).value:
            return True
        k.CloseHandle(wintypes.HANDLE(h))
        return False
    want = os.stat(path)
    if sys.platform == "darwin":
        return subprocess.run(["/usr/sbin/lsof", "-t", "--", path], capture_output=True, timeout=60).stdout.strip() != b""
    for pid in filter(str.isdigit, os.listdir("/proc")):
        folder = f"/proc/{pid}/fd"
        try:
            for fd in os.listdir(folder):
                with contextlib.suppress(OSError):
                    st = os.stat(os.path.join(folder, fd))
                    if (st.st_dev, st.st_ino) == (want.st_dev, want.st_ino):
                        return True
        except OSError:   # (ended meanwhile, or another user's)
            pass
    return False


def open_somewhere(path):
    """held, and not only for the moment a scanner looks at it."""
    for _ in range(4):
        if not held(path):
            return False
        time.sleep(PAUSE)
    return True


# ---- 1. the player's file ----------------------------------------------------------------------------
class Source:
    """The game's NCA in the player's file: where it is, and its data's section."""

    def __init__(self, record, nca):
        section = nca.section(0)
        self.path, self.nca, self.section = os.path.abspath(record["path"]), nca, section
        self.base, self.start, self.end, self.data_off = nca.base, section.start, section.end, section.data_off

    def crypt_line(self):
        return (f"{self.path}\t{self.base + self.start}\t{self.base + self.end}\t{self.base}\t"
                f"{self.nca.body_key.hex()}\t{self.section.ctr_hi.hex()}")


def folders(root):
    out = {}
    with contextlib.suppress(OSError, UnicodeDecodeError):
        for line in read_text(os.path.join(root, "dump", "build_folders.txt")).splitlines():
            key, _, value = line.strip().partition("=")
            out[key] = value
    return out


def why_not_in_place(root, path):
    """Why the player's file is not one to read from for good, or None."""
    if path.lower().endswith((".nsz", ".xcz")) or os.path.exists(path + ".split"):
        return Keep("compressed", path)
    if any(c in path for c in "\t\r\n") or len(os.fsencode(path)) > 900:   # (runtime/hle_fs.c reads the names into 1024 bytes)
        return Keep("name", path)
    folder = os.path.dirname(path)
    while folder != os.path.dirname(folder):
        if gamefiles.emulator_store(folder):
            return Keep("emulator", path)
        folder = os.path.dirname(folder)
    away = drives.not_sure(path)
    return Keep("drive", path) if away else None


def player_file(root, copy):
    """The Source the copy was made from, open."""
    said = folders(root)
    game, keys = said.get("game", ""), said.get("keys", "")
    if not game or not os.path.isdir(game):
        raise Keep("no_file", game)
    if not keys or not os.path.isfile(os.path.join(keys, "prod.keys")):
        raise Keep("keys", keys)
    name, size, dump = os.path.basename(copy), os.path.getsize(copy), os.path.realpath(os.path.join(root, "dump"))
    found = []
    for rec in gamefiles.scan(game, keys, convert_nsz=False)["contents"]:
        if rec["type"] == "program" and f"{rec['kind']}-{rec['title_id'].lower()}.nca" == name and rec["size"] == size:
            if not os.path.normcase(os.path.realpath(rec["path"])).startswith(os.path.normcase(dump) + os.sep):
                found.append(rec)
    if not found:
        raise Keep("no_file", game)
    first = None
    for rec in sorted(found, key=lambda r: r["container"] is not None):
        why = Keep("cut", rec["path"]) if rec.get("incomplete") else why_not_in_place(root, os.path.abspath(rec["path"]))
        if why is None and rec["romfs"] != "encrypted":
            why = Keep("no_file", game)
        if why is None:
            try:
                ncas = [n for inner, n in N.container_ncas(rec["path"], keys) if inner == rec["name"]] if rec["container"] else [N.Nca(rec["path"], keys)]
            except (SystemExit, OSError, ValueError, struct.error) as e:
                why, ncas = Keep("no_file", f"{rec['path']} ({e})"), []
            for one in ncas:
                section = one.section(0)
                if section is not None and section.enc_type == 3 and one.body_key and not one.split:
                    return Source(rec, one)
        first = first or why or Keep("no_file", game)
    raise first


# ---- 2. the same data ----------------------------------------------------------------------------------
def journal_of(copy, src):
    return {"copy": [os.path.basename(copy), *stamp(copy)], "source": [src.path, *stamp(src.path)], "at": [src.base, src.start, src.end]}


def compare(root, copy, src, state, say):
    """Every byte of the game's data in the player's file against the copy's. Keep("different") at the first that is not the same."""
    now = journal_of(copy, src)
    if any(state.get(k) != v for k, v in now.items()):
        for k in ("done", "proved"):
            state.pop(k, None)
        state.update(now)
    done, said, kept = min(max(int(state.get("done", 0)), 0), src.end - src.start), -1, time.monotonic()
    total = src.end - src.start
    with open(copy, "rb") as f:
        while done < total:
            while playing(root):
                time.sleep(1.0)
            n = min(PIECE, total - done)
            f.seek(src.start + done)
            mine, theirs = f.read(n), src.section.read_raw(done, n)
            if len(mine) != n or mine != theirs:
                raise Keep("different", src.path)
            done += n
            state["done"] = done
            if done == total or time.monotonic() - kept > 10:
                kept = time.monotonic()
                write_state(root, state)
            step(f"compared {done}")
            if done * 100 // total != said:
                said = done * 100 // total
                say({"progress": said})
    if journal_of(copy, src) != now:
        raise Later("a file changed while it was read")


# ---- 3. the cfgs --------------------------------------------------------------------------------------------
def names_copy(line, copy):
    return os.path.basename(line.replace("\\", "/")).lower() == os.path.basename(copy).lower()


def readers(modules, copy):
    """{cfg: its text} of the cfgs that name the copy. Keep("other") for a file that is none of ours, or a copy that is another folder's."""
    out = {}
    for name in sorted(os.listdir(modules)):
        if not name.lower().endswith(".cfg"):
            continue
        try:
            text = read_text(os.path.join(modules, name))
        except UnicodeDecodeError:
            raise Keep("other", name) from None
        mine = [l for l in lines_of(text) if names_copy(l, copy)]
        if mine and (name not in CFGS or not all(same(l, copy) for l in mine)):
            raise Keep("other", name)
        if mine:
            out[name] = text
    return out


def turned(modules, text, copy, src, maps):
    """A cfg's text with the player's file in the copy's place. The maps it needs go into `maps`: {path: (size, entries)}."""
    lines = lines_of(text)

    def moved(at, size):
        if not src.start <= at or at + size > src.end:
            raise Keep("other", "the game's data is read outside its section")
        return at + src.base
    if lines[0] != "layered":
        if len(lines) != 2:
            raise Keep("other", "romfs.cfg")
        return f"{src.path}\n{moved(int(lines[1]), 1)}\n"
    size, entries = N.read_layers(lines[1])
    mine = {k for k, l in enumerate(lines[2:]) if names_copy(l, copy)}
    ends = [e[0] for e in entries[1:]] + [size]
    entries = [(at, s, moved(off, end - at) if s in mine else off) for (at, s, off), end in zip(entries, ends)]
    packed = N.LAYER_MAGIC + struct.pack("<QII", size, len(entries), 0) + b"".join(struct.pack("<QQII", at, off, s, 0) for at, s, off in entries)
    mark = f"{zlib.crc32(packed):08x}"
    path = os.path.join(os.path.abspath(modules), f"{MODDED}.{mark}.layers" if MODDED in os.path.basename(lines[1]) else f"romfs_inplace_{mark}.layers")
    maps[path] = packed
    return "\n".join(["layered", path, *(src.path if k in mine else l for k, l in enumerate(lines[2:]))]) + "\n"


def crypt_with(modules, src):
    """romfs.crypt's lines with the player's file: what is there stays. Lines of a file that had its name before, and that nothing reads, go."""
    path = os.path.join(modules, N.CRYPT_FILE)
    try:
        lines = N.crypt_lines(path)
    except FileNotFoundError:
        lines = []
    except N.CryptDamaged:
        raise Keep("other", N.CRYPT_FILE) from None
    line, read = src.crypt_line(), any(N._same(src.path) in N.named_by(os.path.join(modules, c)) for c in CFGS)
    if line in lines:
        return lines
    out = []
    for l in lines:
        p = l.split("\t")
        if N._same(p[0]) != N._same(src.path):
            out.append(l)
        elif read:
            if len(p) == 6 and int(p[1]) < src.base + src.end and int(p[2]) > src.base + src.start:
                raise Keep("other", N.CRYPT_FILE)
            out.append(l)
    return [*out, line]


def put(path, packed):
    with open(path + ".partial", "wb") as f:
        f.write(packed)
        f.flush()
        os.fsync(f.fileno())
    N.put_in_place(path + ".partial", path)


def alike(before, after, end, tries=300):
    """Pieces of the game's image, as the tools and the game read it, through the cfg of before and the new one. end: of the
    game's data in the copy."""
    old, new = N.RomfsImage(before), N.RomfsImage(after)
    try:
        if old.entries is None:
            places = [(0, 0x50)] + [(random.randrange(end - old.base - 4096), 4096) for _ in range(tries)]
        else:
            if (old.size, old.at) != (new.size, new.at):
                return False
            places = [(0, 0x50), (max(0, old.size - 4096), 4096)] + [(random.randrange(old.size), 4096) for _ in range(tries // 2)]
            places += [(at, 256) for at in random.sample(old.at, min(tries // 2, len(old.at)))]
        return all(old.read(at, n) == new.read(at, n) for at, n in places)
    finally:
        old.close()
        new.close()


def keep_before(path):
    """The file as it is now, beside itself, its date too (SSBU Arena's link goes by it)."""
    shutil.copy2(path, path + BEFORE + ".partial")
    N.put_in_place(path + BEFORE + ".partial", path + BEFORE)


def switch(root, copy, src, state):
    """The cfgs that name the copy read the player's file. Nothing to do when none does (a run cut short after it)."""
    modules, was, maps = modules_of(root), readers(modules_of(root), copy), {}
    if not was:
        return
    new = {name: turned(modules, text, copy, src, maps) for name, text in was.items()}
    crypt, lines = os.path.join(modules, N.CRYPT_FILE), crypt_with(modules, src)
    if os.path.exists(crypt):
        if not os.path.exists(crypt + BEFORE):
            keep_before(crypt)
    if not os.path.exists(crypt) or N.crypt_lines(crypt) != lines:
        N.write_crypt(crypt, lines)
    step("crypt")
    for path, packed in maps.items():
        put(path, packed)
    step("maps")
    base = os.path.join(modules, "romfs_base.cfg")
    if not os.path.exists(base):   # (the launcher knows a moved file by the place of the game's data in it: GameSource.cs Fits)
        state["made_base"] = True
        write_state(root, state)
        write_text(base, f"{src.path}\n{src.base + src.start + src.data_off}\n")
    for name in was:
        half, before = os.path.join(modules, name + ".look"), os.path.join(modules, name + ".was")   # (no .cfg: nothing else reads them)
        try:
            write_text(before, was[name])   # (tools/nca.py reads UTF-8 alone)
            write_text(half, new[name])
            if not alike(before, half, src.end):
                raise Keep("different", src.path)
        finally:
            for path in (half, before):
                with contextlib.suppress(OSError):
                    os.remove(path)
    state["wrote"] = {name: zlib.crc32(text.encode("utf-8")) for name, text in new.items()}
    write_state(root, state)
    for name in (n for n in CFGS if n in was):
        path = os.path.join(modules, name)
        keep_before(path)
        step("kept " + name)
        if read_text(path) != was[name]:
            raise Later(f"{name} was written meanwhile")
        mark = shader_mark(root) if name == "romfs.cfg" else None
        write_text(path, new[name])
        shader_mark(root, mark)
        step("wrote " + name)
    names_on_disk(modules)


def shader_mark(root, was=None):
    """(macOS) The pack of the shaders made ahead knows the game's data by romfs.cfg's words (tools/mac/shader_ahead.py game_mark): it is the
    same data, so a pack that was of the cfg of before is of the new one. Called before and after the change."""
    if sys.platform != "darwin":
        return None
    try:
        sys.path.insert(0, os.path.join(HERE, "mac"))
        import shader_ahead
        cfg = os.path.join(modules_of(root), "romfs.cfg")
        if was is None:
            return shader_ahead.game_mark(cfg)
        for pack in shader_ahead.packs(os.path.join(root, "dump", "shadercache")):
            with open(pack, "r+b") as f:
                if struct.unpack("<I", f.read(16)[12:16])[0] == was:
                    f.seek(12)
                    f.write(struct.pack("<I", shader_ahead.game_mark(cfg)))
    except (Exception, SystemExit) as e:   # (the shaders are prepared again then)
        print(f"the prepared shaders' mark: {e}", flush=True)
    return None


def undo(root, state):
    """The cfgs as they were before the switch, to the date. One that was written since (a mod applied) stays: it reads the player's file."""
    modules, wrote = modules_of(root), state.get("wrote") or {}
    names = [n for n in reversed(CFGS) if n in wrote]

    def ours(name):
        try:
            return zlib.crc32(read_text(os.path.join(modules, name)).encode("utf-8")) == wrote[name]
        except (OSError, UnicodeDecodeError):
            return False
    left = False
    for name in names:
        path = os.path.join(modules, name)
        if ours(name) and os.path.exists(path + BEFORE):
            mark = shader_mark(root) if name == "romfs.cfg" else None
            shutil.copy2(path + BEFORE, path + ".partial")
            N.put_in_place(path + ".partial", path)
            shader_mark(root, mark)
            step("undid " + name)
        elif os.path.exists(path + BEFORE) and not same_text(path, path + BEFORE):
            left = True
    if not left:
        crypt = os.path.join(modules, N.CRYPT_FILE)
        if os.path.exists(crypt + BEFORE):
            os.replace(crypt + BEFORE, crypt)
        elif wrote and os.path.exists(crypt):
            os.remove(crypt)   # (there was none)
        if state.get("made_base"):
            with contextlib.suppress(OSError):
                os.remove(os.path.join(modules, "romfs_base.cfg"))
    for k in ("wrote", "made_base", "proved"):
        state.pop(k, None)
    write_state(root, state)
    tidy(modules)


def same_text(a, b):
    try:
        return read_text(a) == read_text(b)
    except (OSError, UnicodeDecodeError):
        return False


def tidy(modules):
    """What this tool put beside the cfgs, once nothing needs it: the cfgs of before, and maps no cfg names."""
    named = set()
    try:
        for name in os.listdir(modules):
            if name.lower().endswith(".cfg"):
                named |= {os.path.basename(l.replace("\\", "/")).lower() for l in lines_of(read_text(os.path.join(modules, name)))}
    except (OSError, UnicodeDecodeError):
        return
    for name in os.listdir(modules):
        path, whole = os.path.join(modules, name), name.removesuffix(".partial")
        beside = any(whole == n + end for n in (*CFGS, N.CRYPT_FILE) for end in (BEFORE, ".look", ".was"))
        unnamed = (OURS.fullmatch(whole) or update.MAP_IN_PLACE.fullmatch(whole)) and name.lower() not in named
        if (beside or unnamed) and own_file(path):
            with contextlib.suppress(OSError):
                os.remove(path)


# ---- 4. the game reads it ----------------------------------------------------------------------------------
def save_made(data):
    """Whether the game that uses this data folder has written its first save, whole (OpenSmash.Core CompleteSave.cs Made)."""
    saves = os.path.join(data, "save")
    try:
        for user in os.listdir(saves):
            path = os.path.join(saves, user, "save_data", "system_data.bin")
            if os.path.isfile(path) and os.path.getsize(path) == SAVE_SIZE:
                return not any(n.endswith(".commit") or ".journal" in n for n in os.listdir(saves))
    except OSError:
        pass
    return False


def starts(root):
    """The game started with no window, sound or network, on a data folder of its own, until it has made its first save; as
    OpenSmash.Avalonia/Core/FirstSave.cs. "" when it did and said that it reads the player's file in place, else why not."""
    data, game = os.path.join(root, "build", "free_copy_test"), game_program(root)
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("SSBU_")}
    env.update(SSBU_HEADLESS="1", SSBU_ERROR_DIALOG="0", SDL_AUDIO_DRIVER="dummy", SSBU_VOLUME="0", SSBU_SKIP_MOVIES="1", SSBU_DATA_ROOT=data,
               SSBU_CWD=root, SSBU_POWER_PROFILE="0", SSBU_DISCORD="0", SSBU_BETA_DATA="0", SSBU_PERF_SESSION="0", SSBU_MAKES_SAVE="1",
               SSBU_ONLINE="off", SSBU_VK_LOAD_ALL="0", SSBU_VK_WARM="0", SSBU_VK_WARM_BG="0")
    if os.path.lexists(data):
        if linked(data):
            return "build/free_copy_test is a link"
        shutil.rmtree(data)
    os.makedirs(data)
    seen, said = [False], []
    from shader_aot import goes_with_us
    flags = getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0) | getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        p = subprocess.Popen([game, os.path.join(root, "dump", "modules")], cwd=root, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                             stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace", creationflags=flags)
    except OSError as e:
        return f"the game could not be started: {e}"
    tied = goes_with_us(p)

    def read():
        for line in p.stdout:
            seen[0] = seen[0] or line.startswith("[fs] RomFS: ") and "read in place" in line
            if len(said) < 4000:
                said.append(line)
    reader = threading.Thread(target=read, daemon=True)
    reader.start()
    try:
        began = time.monotonic()
        while not save_made(data):
            if p.poll() is not None:
                return f"the game ended first (exit {p.returncode})"
            if time.monotonic() - began > PATIENCE:
                return f"no save after {PATIENCE:.0f} s"
            time.sleep(0.2)
        return "" if seen[0] else "the game did not read the player's file"
    finally:
        with contextlib.suppress(OSError):
            p.kill()
        with contextlib.suppress(subprocess.TimeoutExpired):
            p.wait(30)
        if tied:   # (what the game may have started too)
            tied()
        reader.join(5)
        with contextlib.suppress(OSError):
            os.makedirs(os.path.join(root, "build", "logs"), exist_ok=True)
            with open(os.path.join(root, "build", "logs", "free_copy_game.log"), "w", encoding="utf-8") as f:
                f.writelines(said)
        shutil.rmtree(data, ignore_errors=True)


# ---- 5. SSBU Arena -------------------------------------------------------------------------------------------
class Arena:
    """An install of SSBU Arena whose data is this install's (docs/ARENA.md): <build>/dump_shared/romfs/data.arcl."""

    def __init__(self, folder):
        self.folder = os.path.abspath(folder)
        self.windows = os.path.isdir(os.path.join(self.folder, "scripts"))
        self.code = self.folder if self.windows else os.path.join(self.folder, "current")
        self.build = os.path.join(self.folder, "build" if self.windows else "data")
        self.link = os.path.join(self.build, "dump_shared")

    def sources(self):
        """The files its link reads, or None without a link (magic, size, counts, then "size, date, length, name" of each)."""
        try:
            with open(os.path.join(self.link, "romfs", "data.arcl"), "rb") as f:
                d = f.read()
        except FileNotFoundError:
            return None
        try:
            if d[:8] not in (b"SSBUARCL", b"SSBUARCK"):
                raise ValueError
            at, out = 24, []
            for _ in range(struct.unpack_from("<I", d, 16)[0]):
                n = struct.unpack_from("<I", d, at + 16)[0]
                out.append(d[at + 20:at + 20 + n].decode("utf-8"))
                at += 20 + n
            return out
        except (ValueError, struct.error):
            raise Keep("arena", self.folder) from None

    def root(self):
        try:
            with open(os.path.join(self.link, "shared_from.json"), encoding="utf-8") as f:
                return json.load(f).get("root") or ""
        except (OSError, ValueError, AttributeError):
            return ""

    def reads(self, root, copy):
        found = self.sources()
        return found is not None and (same(self.root(), root) or any(same(p, copy) for p in found))

    def knows(self):
        """Whether it can read the player's encrypted file (0.2.95 on; before, it refuses a romfs.crypt)."""
        try:
            with open(os.path.join(self.code, "tools", "nro", "arc_file.py"), encoding="utf-8") as f:
                return "SSBUARCK" in f.read()
        except (OSError, UnicodeDecodeError):
            return False

    def busy(self):
        """Its setup is making the link just now."""
        with contextlib.suppress(OSError):
            return any(n.startswith("dump_shared.part") and time.time() - os.path.getmtime(os.path.join(self.build, n)) < 600 for n in os.listdir(self.build))
        return False

    def python(self):
        tries = [os.path.join(self.folder, "deps", "python", "python.exe"), os.path.join(self.folder, "deps", "venv", "bin", "python")]
        with contextlib.suppress(OSError, IndexError, UnicodeDecodeError):
            tries.insert(1, read_text(os.path.join(self.folder, "build", "python_path.txt")).splitlines()[0].strip())
        return next((p for p in tries if p and os.path.isfile(p)), None)

    def relink(self, root, copy):
        """Its own tool makes the link again; "" when it says so and the copy is not in it any more."""
        python = self.python()
        if not python:
            return "its Python is not there"
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("PYTHON", "SSBU_"))}
        env["PYTHONIOENCODING"] = "utf-8"
        try:
            r = subprocess.run([python, "-u", os.path.join("scripts", "shared_gamedata.py"), "relink", self.build, os.path.abspath(root)], cwd=self.code, env=env,
                               stdin=subprocess.DEVNULL, capture_output=True, timeout=900, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            said = json.loads((r.stdout.decode("utf-8", "replace").strip().splitlines() or [""])[-1])
            if not said.get("ok"):
                return str(said.get("why"))
        except (OSError, ValueError, AttributeError, subprocess.SubprocessError) as e:
            return f"{type(e).__name__}: {e}"
        found = self.sources()
        return "" if found and same(self.root(), root) and not any(same(p, copy) for p in found) else "its link still reads the copy"


def arena_folders(given):
    """The installs the launcher named, and the one SSBU Arena itself says is on this PC."""
    out = [os.path.abspath(g) for g in given if g]
    said = os.environ.get("OPENSMASH_ARENA_INSTALL_PATH_FILE", "").strip()
    if not said and os.environ.get("LOCALAPPDATA"):
        said = os.path.join(os.environ["LOCALAPPDATA"], "SSBU Arena", "install_path.txt")
    with contextlib.suppress(OSError, IndexError, UnicodeDecodeError):
        out.append(os.path.abspath(read_text(said).splitlines()[0].strip().strip('"')))
    return [d for k, d in enumerate(out) if os.path.isdir(d) and not any(same(d, e) for e in out[:k])]


def arenas_on(root, copy, given):
    """Those that read this install's data. Keep("arena_old") for one that could not go along."""
    out = [a for a in map(Arena, arena_folders(given)) if a.reads(root, copy)]
    for a in out:
        if not a.knows():
            raise Keep("arena_old", a.folder)
        if a.busy():
            raise Later("SSBU Arena is being set up")
    return out


# ---- 6. the copy goes -----------------------------------------------------------------------------------------
def delete(root, copy, src, state, arenas):
    """The last look, then the one file."""
    modules = modules_of(root)
    if readers(modules, copy) or journal_of(copy, src) != {k: state.get(k) for k in ("copy", "source", "at")}:
        raise Later("something changed")
    if not build_game.romfs_cfg_ok(os.path.join(modules, "romfs.cfg")):
        raise Keep("other", "romfs.cfg")
    if any(same(p, copy) for a in arenas for p in a.sources() or []):
        raise Later("SSBU Arena reads the copy")
    if linked(modules) or not own_file(copy) or not COPY.fullmatch(os.path.basename(copy)):
        raise Keep("other", os.path.basename(copy))
    if playing(root) or open_somewhere(copy):
        raise Later("a program has the copy open")
    size = trim.on_disk(copy)
    state.update(state="deleting", freed=size)
    write_state(root, state)
    step("deleting")
    try:
        os.remove(copy)
    except PermissionError:
        raise Later("a program has the copy open") from None
    step("deleted")
    return size


def partials(modules):
    """A decryption cut short by an older set-up, that nothing goes on with any more: its size, once it is removed."""
    freed = 0
    for name in os.listdir(modules):
        path = os.path.join(modules, name)
        if name.endswith(".partial") and COPY.fullmatch(name[:-8]) and own_file(path) and not open_somewhere(path):
            size = trim.on_disk(path)
            os.remove(path)
            freed += size
    return freed


# ---- the whole ------------------------------------------------------------------------------------------------------
def finished(root, state, freed, path):
    modules = modules_of(root)
    tidy(modules)
    update.drop_maps(modules)
    out = {"state": "done", "freed": freed, "file": path}
    write_state(root, out)
    return out


def version():
    """What a try that failed is not made again with: this tool, as it is."""
    with open(__file__, "rb") as f:
        return f"{zlib.crc32(f.read()):08x}"


def run(root, arena=(), say=lambda _d: None):
    """{"state": "done" (freed, file) | "kept" (why, detail) | "later" | "nothing"}"""
    modules = modules_of(root)
    if os.environ.get("OPENSMASH_FREE_COPY", "").strip() == "0" or not save_disk.saving(root):
        return {"state": "nothing"}
    if not os.path.isfile(os.path.join(modules, "romfs.cfg")) or linked(modules):
        return {"state": "nothing"}
    with alone(root):
        return _run(root, modules, arena, say)


def _run(root, modules, arena, say):
    state = read_state(root)
    copies = [os.path.join(modules, n) for n in sorted(os.listdir(modules)) if COPY.fullmatch(n)]
    if not copies and state.get("state") == "deleting":   # (stopped just after it)
        return finished(root, state, state.get("freed", 0), (state.get("source") or [""])[0])
    if os.path.exists(os.path.join(modules, update.VERIFY_PENDING)):
        raise Later("the game's data is not checked yet")
    in_utf8(modules)
    build_game.relocate_cfgs(modules)
    if not build_game.romfs_cfg_ok(os.path.join(modules, "romfs.cfg")):
        raise Later("the game's data is not set up")
    if playing(root):
        raise Later("a game runs")
    if not copies:
        freed = partials(modules)
        return finished(root, state, freed, "") if freed else {"state": "nothing"}
    copy = copies[0]
    src, tried = None, None
    try:
        if len(copies) > 1 or not own_file(copy):
            raise Keep("other", os.path.basename(copy))
        arenas = arenas_on(root, copy, arena)   # (what can be told in a moment comes first)
        readers(modules, copy)
        src = player_file(root, copy)
        tried = [version(), journal_of(copy, src), [stamp(os.path.join(a.code, "tools", "nro", "arc_file.py")) for a in arenas]]
        failed = state.get("failed")
        if failed and failed.get("with") == tried:
            raise Keep(failed["why"], failed.get("detail", ""))
        there = N.Nca(copy, folders(root)["keys"])
        try:
            section = there.section(0) if there.plaintext else None
            if section is None or (section.start, section.end, section.data_off) != (src.start, src.end, src.data_off):
                raise Keep("different", src.path)
        finally:
            there.f.close()
        state.pop("failed", None)
        state["state"] = "working"
        compare(root, copy, src, state, say)
        if open_somewhere(copy):   # (a game or SSBU Arena that runs keeps the link it has)
            raise Later("a program has the copy open")
        step("compared")
        try:
            switch(root, copy, src, state)
            step("switched")
            now = zlib.crc32(b"".join(open_bytes(os.path.join(modules, n)) for n in (N.CRYPT_FILE, "romfs.cfg")))
            if state.get("proved") != now:
                say({"progress": 100, "step": "start"})
                why = starts(root)
                if why:
                    raise Keep("start", why)
                state["proved"] = now
                write_state(root, state)
            step("proved")
            for a in arenas:
                why = a.relink(root, copy)
                if why:
                    raise Keep("arena", why)
                step("relinked")
        except Keep:
            undo(root, state)
            raise
        freed = delete(root, copy, src, state, arenas)
        return finished(root, state, freed + partials(modules), src.path)
    except Keep as e:
        out = {k: v for k, v in state.items() if k in ("copy", "source", "at", "done", "wrote", "made_base")}
        out.update(state="kept", why=e.why, detail=e.detail)
        if e.why in ("different", "start", "arena") and tried:   # (minutes of work: not again until something changed)
            out["failed"] = {"why": e.why, "detail": e.detail, "with": tried}
        write_state(root, out)
        return {"state": "kept", "why": e.why, "detail": e.detail}
    finally:
        if src:
            src.nca.f.close()


def open_bytes(path):
    with open(path, "rb") as f:
        return f.read()


def quiet():
    """After everything else on this PC."""
    with contextlib.suppress(Exception):
        if os.name == "nt":
            import ctypes
            k = ctypes.WinDLL("kernel32")
            k.GetCurrentProcess.restype = ctypes.c_void_p
            k.SetPriorityClass(ctypes.c_void_p(k.GetCurrentProcess()), 0x40)
        else:
            os.nice(10)


def main(argv):
    for out in (sys.stdout, sys.stderr):
        out.reconfigure(encoding="utf-8", errors="replace")
    arena = [argv[k + 1] for k, a in enumerate(argv[:-1]) if a == "--arena"]
    quiet()

    def say(what):
        print(json.dumps(what), flush=True)
    try:
        say(run(ROOT, arena, say))
    except Later as e:
        say({"state": "later", "why": str(e)})
    except (OSError, ValueError, KeyError, IndexError, struct.error, subprocess.SubprocessError, SystemExit) as e:
        say({"state": "later", "why": f"{type(e).__name__}: {e}"})
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
