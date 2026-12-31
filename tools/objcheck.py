"""Damaged objects after a failed link (tools/cc.py link and link_library): remove them, so the next
build compiles them again.

The build's record (tools/objcache.py) keys an object on what it was compiled from and takes it as
current when it is there with that key: it never reads the object itself. Two things leave an
object that is there, recorded, and wrong:
  - the PC stopped (a crash, a power cut, a forced reset) during a build: a file written seconds
    before keeps its name, size and date, but its data can read back as zeros (Windows had not
    written its cache yet; NTFS had already logged the file). lld-link takes an object of zeros as
    an empty object without a word of its own: only "undefined symbol" for what it should define;
    zeros in its symbol table give "should not refer to special section 0";
  - a PC that is not stable (the compiler crashing with access violations on file after file, as
    the compile ladder sees them) writes an object with a wrong byte: "unsupported relocation type
    0x13 in build\\nro\\lua2cpp_edge\\g0010.obj".
Either way every later build linked the same objects and stopped the same way.

damaged(output, objs): the objects the linker's words name as unreadable, and, when it says
"undefined symbol", the linked objects with zeros where an object always has data (zeroed): the
header, a section header, a 4 KB page of code, the string table, a symbol. Only x64 COFF objects are
judged (not bigobj, import objects or libraries). remove(paths): removed; the build's record then
finds them missing (objcache.NEW) and compiles them again. SSBU_DAMAGED_OBJECTS=0: nothing removed,
as before.

forget(output, ...): the modules whose functions the linker missed, made again. Either way recomp.py ends with cc.LINK_AGAIN, and
build_game.py runs it again by itself, twice at most."""
import bisect
import os
import re
import struct

# an object the linker could not read: lld-link names it (a doubled backslash in some messages)
NAMED = re.compile(r"(?:lld-link|ld\.lld|LINK)\s*:\s*(?:error|fatal error)[^\n]*?"
                   r"(?:unsupported relocation type \S+ in |unknown file type|invalid or corrupt|not a COFF|file is too small|"
                   r"truncated|bad file|should not refer to special section|getSectionName failed|Invalid data was encountered|"
                   r"invalid section|broken object|unexpected end of file)", re.I)
OBJ = re.compile(r"([A-Za-z]:)?[^\s'\"<>|:*?]*?\.obj\b", re.I)
_ZERO_PAGE = bytes(4096)


def enabled():
    return os.environ.get("SSBU_DAMAGED_OBJECTS", "1") != "0"


def _zero_page_in(d, start, end):
    """a 4 KB page of the file (offsets aligned to 4096, as the cache writes them) inside [start, end) that is all zeros"""
    p = (start + 4095) // 4096 * 4096
    while p + 4096 <= end:
        if d[p:p + 4096] == _ZERO_PAGE:
            return True
        p += 4096
    return False


def zeroed(path):
    """True when the x64 COFF object at path has zeros where an object always has data. False for a sound object, a
    file that is not an x64 COFF object (an import object, bigobj, a library: not judged) and one that cannot be read."""
    try:
        with open(path, "rb") as f:
            d = f.read()
    except OSError:
        return False
    n = len(d)
    if not n:
        return False                                    # (empty: the linker says "unknown file type" itself, NAMED)
    if not any(d[:64]):
        return True                                     # zeros from its start: a COFF header never is
    if n < 20 or d[:4] == b"\0\0\xff\xff":
        return False
    machine, nsec, _, symptr, nsym, opthdr, _ = struct.unpack_from("<HHIIIHH", d, 0)
    if machine != 0x8664:
        return False
    sec = 20 + opthdr
    if sec + 40 * nsec > n:
        return True
    for i in range(nsec):
        h = d[sec + 40 * i:sec + 40 * i + 40]
        if not any(h):
            return True                                 # a section header has at least a name
        size, ptr = struct.unpack_from("<II", h, 16)
        flags = struct.unpack_from("<I", h, 36)[0]
        if ptr and size:
            if ptr + size > n:
                return True
            if flags & 0x20 and _zero_page_in(d, ptr, ptr + size):         # IMAGE_SCN_CNT_CODE
                return True
    if not nsym:
        return False
    strtab = symptr + 18 * nsym
    if strtab + 4 > n:
        return True
    strsize = struct.unpack_from("<I", d, strtab)[0]
    if strsize < 4 or strtab + strsize > n or _zero_page_in(d, strtab + 4, strtab + strsize):
        return True
    zero18, i = bytes(18), 0
    while i < nsym:
        e = d[symptr + 18 * i:symptr + 18 * i + 18]
        if e == zero18:
            return True                                 # (an aux record may be zeros; a symbol never is)
        i += 1 + e[17]
    return False


def named(output, objs):
    """The linked objects (of objs) that the linker's error lines name as unreadable."""
    by_path = {os.path.normcase(os.path.abspath(o)): o for o in objs}
    found = []
    for line in (output or "").splitlines():
        if not NAMED.search(line):
            continue
        for m in OBJ.finditer(line.replace("\\\\", "\\")):
            o = by_path.get(os.path.normcase(os.path.abspath(m.group(0))))
            if o and o not in found:
                found.append(o)
    return found


def damaged(output, objs):
    """The objects to remove after a link that failed with this output (see the module's words)."""
    if not enabled():
        return []
    found = named(output, objs)
    if re.search(r"undefined symbol|should not refer to special section", output or "", re.I):
        found += [o for o in objs if o.lower().endswith(".obj") and o not in found and zeroed(o)]
    return found


MISSING = re.compile(r"undefined symbol[^\n]*?\bf_([0-9a-f]{8,})", re.I)   # (a function of the game: f_<its address>)
AGAIN = "damaged object file"    # (remove's line has it: what is gone can be made again)


def owners(output, modules):
    """The modules (of modules: {name: base}) that the game's functions the linker did not find belong to."""
    placed = sorted((base, name) for name, base in modules.items())
    found = {bisect.bisect_right(placed, (int(a, 16), "\uffff")) - 1 for a in MISSING.findall(output or "")}
    return [placed[i][1] for i in sorted(found) if i >= 0]


def forget(output, modules, folders, log=print):
    """After a link that lacks functions of the game: the modules they belong to are written and compiled again whole by the next
    run. (An object that is there and current by the record, and lacks them: two builds in one folder left one, 0.6.5. Nothing in it
    is zeros, so damaged() has nothing to say.) Their names."""
    import modcache
    gone = []
    for name in owners(output, modules) if enabled() else []:
        folder = folders.get(name)
        if folder and os.path.isdir(folder):
            for n in os.listdir(folder):
                if n.startswith("g") and n.lower().endswith(".obj"):
                    try:
                        os.remove(os.path.join(folder, n))
                    except OSError:
                        pass
            modcache.clear_stamp(folder)
            gone.append(name)
    if gone:
        log(f"functions of {', '.join(gone)} are missing from what is compiled: written and compiled again")
    return gone


def remove(paths):
    """Removes them; returns the line for the build's error (empty when none could be removed)."""
    gone = []
    for p in paths:
        try:
            os.remove(p)
            gone.append(p)
        except OSError:
            pass
    if not gone:
        return ""
    names = ", ".join(os.path.relpath(p) if not os.path.isabs(p) or os.path.splitdrive(p)[0] == os.path.splitdrive(os.getcwd())[0]
                      else p for p in gone[:6]) + (f" and {len(gone) - 6} more" if len(gone) > 6 else "")
    return (f"{len(gone)} damaged object file{'s' if len(gone) != 1 else ''} removed ({names}): a PC that stopped or "
            "crashed during an earlier build, or one that is not stable, leaves such files. Build again (OpenSmash.exe): "
            "only these are compiled again. If it happens again, check the PC's stability (temperatures, overclock or XMP, "
            "memory).")
