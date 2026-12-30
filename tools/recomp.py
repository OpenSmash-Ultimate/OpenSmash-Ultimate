#!/usr/bin/env python3
"""Static recompiler driver.

Usage:
  recomp.py coverage <nso> [--jobs N]
  recomp.py emit     <nso> --roots <off>[,<off>...] --out <file.c> [--depth N]
  recomp.py emit     <nso> --sample N --out <file.c>
  recomp.py image    <nso> --out <file.bin>
  recomp.py build    <nso> --out <dir> [--jobs N] [--per-file INSNS] [--exefs <dir>]
  recomp.py compile  <dir> [--jobs N]
  recomp.py link     --dirs <dir>[,<dir>...] --out <exe> [--game-dll]
  recomp.py all      <exefs dir> --out <build dir> [--jobs N] [--generate-only] [--game-dll]
  recomp.py check    <exefs dir>
  recomp.py wrap-sig <nso> <address | exported name>

The game is version 13.0.5 (tools/game_version.py); its modules are this folder's dump/exefs
and dump/nro (the fighter modules).

coverage  lift every function and report what the lifter cannot translate yet
emit      write C for the given functions and everything they call directly
image     write the module image with base relocations applied for its load address
build     write C for a whole module, split across many files, plus its loader tables
compile   compile a build directory to objects (incremental: objcache.py; reports per-file failures)
link      compile the host runtime and link module build directories into an executable; each
          directory's objects compiled already, for this build (compile): else it stops
all       image + build + compile every module of an ExeFS, then link; a module whose C is
          current (same build id, address and tools: modcache.py) is not generated again;
          --generate-only stops before compiling (the Linux build compiles the C itself:
          tools/linux/build_linux.py; so does the macOS one, tools/mac/build_mac.py, and on
          macOS all always stops there)
          --game-dll (link, all): the modules linked into a library of their own, ssbu_game.dll
          beside the exe, which the exe loads at start; the exe is then the runtime alone
          (tools/game_dll.py)
check     list each module's imports that no module exports and the runtime does not implement
wrap-sig  print the code signature (a hash) of a guest function, for an HLE_WRAP (see hle_wraps),
          an HLE_WRAP_EXPORT (by its exported name: hle_export_wraps) or a tools/hooks.txt entry

Each module is recompiled for a fixed load address (see MODULES); a function is named after
its guest address, so names are unique across modules. A module function whose exported
name has a native implementation - `HLE(name)` in runtime/*.c - is emitted as a forwarder to
it, so the replacement is reached by every caller, including direct calls inside the module.
tools/hooks.txt lists functions whose callers' whole register state a hook needs (hook_list),
and the hookable ones, which every caller reaches through a slot a hook can take over
(runtime/hookable.h). When it has an exact-callee or a hookable function, build reads main,
subsdk0 and sdk from --exefs (dump/exefs if not given) for the names other modules reach it by
(hook_imports).
"""
import bisect
import hashlib
import json
import mmap
import os
import re
import struct
import sys
import time
from collections import Counter
from multiprocessing import Pool

# this folder, for the modules below: a Python with a ._pth file (the embeddable one the installer
# sets up when the PC has none) does not put a script's own folder on the path
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import bigdir  # noqa: E402
import disk_room  # noqa: E402
import game_dll  # noqa: E402
import isa  # noqa: E402
import ladder  # noqa: E402
import modcache  # noqa: E402
import objcache  # noqa: E402
import occ_build  # noqa: E402
import progress  # noqa: E402
import tidy  # noqa: E402
from funcs import discover  # noqa: E402
from lift import Lifter  # noqa: E402
from nso import Module  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TREE = ROOT   # (the tree whose dump/skyline/hooks.txt is read: tools/skyline.py points it at another)
# Load addresses, in the order the console's loader places (and searches) the modules.
MODULES = {"main": 0x7100000000, "subsdk0": 0x7108000000, "sdk": 0x7109000000}
# Modules the game loads at run time (NROs). The runtime saves each one it is handed that is
# not compiled in yet as dump/nro/<build id>.nro; each is then given a load address of its
# own for good, recorded in dump/nro/bases.txt, so that rebuilding never moves a module
# (modcache.place).
NRO_DIR = os.path.join(ROOT, "dump", "nro")
# --game-dll (link, all; the command line sets it): link() links the modules into game_dll.DLL beside the
# exe, which the exe's runtime, compiled to (game_dll.DEFINE), loads (tools/game_dll.py).
GAME_DLL = False
_state = {}
COLD_SUFFIX = "_cold.c"   # (a generated file's functions marked unoptimised: tools/coldcode.py; compiled at /Od)


def module_key(path):
    return os.path.splitext(os.path.basename(path))[0]


def nro_modules():
    """name -> base for every harvested NRO, naming and placing new arrivals."""
    manifest = os.path.join(NRO_DIR, "bases.txt")
    rows = modcache.read_bases(manifest)
    known = {r[3]: r for r in rows}
    added = False
    for f in sorted(os.listdir(NRO_DIR)) if os.path.isdir(NRO_DIR) else []:
        path = os.path.join(NRO_DIR, f)
        if not f.endswith(".nro") or module_key(f) in {r[0] for r in rows}:
            continue
        mod = Module(path)
        if mod.build_id in known:   # saved again under its id before it was compiled in
            os.remove(path)
            continue
        name = re.sub(r"\W", "_", module_key(mod.module_name().replace("\\", "/")).lower()) or "nro"
        if not name[0].isalpha():
            name = "nro_" + name
        base = modcache.place(name, mod.mem_end, rows)
        while name in MODULES or name in {r[0] for r in rows}:
            name += "_"
        row = [name, f"{base:x}", f"{base + mod.mem_end:x}", mod.build_id]
        rows.append(row)
        known[mod.build_id] = row
        os.replace(path, os.path.join(NRO_DIR, name + ".nro"))
        print(f"new NRO {name}: {mod.mem_end:,} bytes at {base:#x}")
        added = True
    if added:
        with open(manifest, "w", newline="\n") as f:
            f.writelines(" ".join(r) + "\n" for r in rows)
    return {r[0]: int(r[1], 16) for r in rows}


def base_of(path):
    if arg("--base"):
        return int(arg("--base"), 16)
    key = module_key(path)
    if key not in MODULES and path.endswith(".nro"):
        MODULES.update(nro_modules())
    return MODULES[key]


def hle_names():
    """Exported names that have a native implementation in the runtime sources."""
    names = set()
    runtime = os.path.join(ROOT, "runtime")
    for name in os.listdir(runtime):
        if name.endswith(".c") and not name.startswith("._"):   # (not macOS's ._* files on exFAT)
            with open(os.path.join(runtime, name), encoding="utf-8") as f:
                names |= set(re.findall(r"^HLE\((\w+)\)", f.read(), re.M))
    return names


# `/* signature: 16 words, sha256 0123456789abcdef */`, then `HLE_WRAP(<address>)` or
# `HLE_WRAP_EXPORT(<exported name>)` on the next line
WRAP = re.compile(r"^(?:/\* signature: (\d+) words?, sha256 ([0-9a-f]{16}) \*/\r?\n)?"
                  r"HLE_WRAP(?:\(([0-9a-fA-F]+)\)|_EXPORT\(([A-Za-z_][A-Za-z0-9_]*)\))", re.M)
# any signature comment on the line before an HLE_WRAP, well-formed or not
ANY_SIGNATURE = re.compile(r"^/\* signature:.*\r?\nHLE_WRAP(?:_EXPORT)?\(", re.M)
# the old form, the masked words themselves (`/* signature: 0123abcd 4567ef89 9....... */`): the game's code
WORDS_SIGNATURE = re.compile(r"/\* signature: [0-9a-f.]{8}(?: |\*/)")
# C's comments, strings and characters (each one's text, which may seem to open another)
C_COMMENT = re.compile(r'"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\\n])*\'|/\*.*?\*/|//[^\n]*', re.S)
# any name that starts as the macros' do, in code: `HLE_WRAP_EXPORT (x)`, indented, after
# `static`, `#define W HLE_WRAP_EXPORT`, `HLE_WRAP_##k`, a name a line splice cuts in two...
ANY_WRAP = re.compile(r"\bHLE_WRAP\w*")


def wrap_uses_unread(text):
    """Whether text names an HLE_WRAP macro in code (not in a comment or a string) other than
    at the start of a line in one of WRAP's forms, or has one of those forms inside a comment.
    Each compiles, or could, with the function left unwrapped without a word (an export's:
    nothing fails to link either). Not followed: the preprocessor's conditions (`#if 0`) and a
    line splice that makes a comment of the next line, under which a form WRAP reads is no wrap
    to the compiler (the build then fails to link, where a module has the function)."""
    code = C_COMMENT.sub(lambda m: re.sub(r"[^\n]", " ", m.group()), text)
    return ({text.rindex("HLE_WRAP", m.start(), m.end()) for m in WRAP.finditer(text)}
            != {m.start() for m in ANY_WRAP.finditer(code)})


def runtime_wraps():
    """The runtime's wraps, ({address: signature}, {exported name: signature}): `HLE_WRAP(<address>)`
    and `HLE_WRAP_EXPORT(<name>)` in its sources (hle_wraps, hle_export_wraps), in the order of the
    sources (file names', then lines'). A signature is (word count, hash), or None. A use of
    either macro not in its form at the start of a line, or another name in code that starts as
    theirs do (wrap_uses_unread), one wrapped twice and a name both replaced (HLE) and wrapped
    stop the build."""
    by_address, by_name, replaced = {}, {}, set()
    runtime = os.path.join(ROOT, "runtime")
    for name in sorted(os.listdir(runtime)):
        if name.endswith(".c") and not name.startswith("._"):
            with open(os.path.join(runtime, name), encoding="utf-8") as f:
                text = f.read()
            if WORDS_SIGNATURE.search(text):
                raise SystemExit(f"runtime/{name}: an HLE_WRAP signature spells out the game's instruction words; "
                                 "give its hash instead (`tools/recomp.py wrap-sig <module> <address>` prints it)")
            wraps = WRAP.findall(text)
            if len(ANY_SIGNATURE.findall(text)) != sum(1 for n, _d, _a, _s in wraps if n):
                raise SystemExit(f"runtime/{name}: an HLE_WRAP signature is not in the form "
                                 "`/* signature: <n> words, sha256 <16 hex digits> */`")
            if "HLE_WRAP" in text and wrap_uses_unread(text):
                raise SystemExit(f"runtime/{name}: an HLE_WRAP is not `HLE_WRAP(<hex address>)` or "
                                 "`HLE_WRAP_EXPORT(<exported name>)` at the start of a line, outside comments "
                                 "(and code names no other that starts as they do: a string or comment may)")
            replaced |= set(re.findall(r"^HLE\((\w+)\)", text, re.M))
            for n, digest, a, symbol in wraps:
                key, found = (int(a, 16), by_address) if a else (symbol, by_name)
                if key in found:
                    raise SystemExit(f"runtime/{name}: {f'HLE_WRAP({a})' if a else f'HLE_WRAP_EXPORT({symbol})'} "
                                     "is wrapped twice")
                found[key] = (int(n), digest) if n else None
    both = sorted(replaced & set(by_name))
    if both:
        raise SystemExit(f"runtime: {both[0]} is both replaced (HLE) and wrapped (HLE_WRAP_EXPORT): one or the other")
    return by_address, by_name


def hle_wraps():
    """Guest functions (not exported) wrapped natively: `HLE_WRAP(<address>)` in the runtime
    sources, address -> (word count, hash) of its code signature, or None. The function stays,
    as f_<address>_orig; its callers reach the native wrapper. The address is 13.0.5's; a
    comment `/* signature: <n> words, sha256 <16 hex digits> */` on the line before
    (`recomp.py wrap-sig` prints one) says what the function there begins with, which
    resolve_wraps checks. Only the hash goes in the source: the words themselves are the
    game's code (CONTRIBUTING.md, rule 1), so a comment that spells them out stops the build.
    A build of modules that lack it (a made-up game's: tools/mac/boottest) links its
    f_<address>_orig to rt_wrap_missing (link)."""
    return runtime_wraps()[0]


def hle_export_wraps():
    """Exported guest functions wrapped natively by name: `HLE_WRAP_EXPORT(<name>)` in the runtime
    sources, name -> signature as hle_wraps has it. For a function whose address is not the same
    in every install (a fighter module's: each install places those modules itself). Every
    module that exports a function under that name has it wrapped as an HLE_WRAP is: the
    function stays, as f_<address>_orig, and every caller reaches the wrapper. The wrapper is
    handed the original it was reached through (HLE_WRAP_EXPORT in host.h), so it names no
    module's function: two modules that define the name each keep their own, and a build in
    which no module defines it (until that module is compiled in, or a made-up game's) links
    as it is, with nothing for rt_wrap_missing to stand in for. A function exported under
    several of the names has each one's wrapper, one inside the other (resolve_wraps)."""
    return runtime_wraps()[1]


def signature(mod, off, size, n=16):
    """The code signature of the function at module offset `off`: its first n instructions as
    hex words, with the nibbles that depend on where code and data lie ('.') - the immediates
    of branches, adr/adrp and literal loads, and the page offsets added to an adrp's result."""
    out, pages = [], set()
    for i in range(min(n, size // 4)):
        w = mod.u32(off + 4 * i)
        mask = 0xFFFFFFFF
        if w & 0x7C000000 == 0x14000000:                                  # b, bl
            mask = 0xFC000000
        elif w & 0xFF000010 == 0x54000000 or w & 0x7E000000 == 0x34000000 or w & 0x3B000000 == 0x18000000:
            mask = 0xFF00001F                                             # b.cond, cbz/cbnz, ldr literal
        elif w & 0x7E000000 == 0x36000000:                                # tbz/tbnz
            mask = 0xFFF8001F
        elif w & 0x1F000000 == 0x10000000:                                # adr, adrp
            mask = 0x9F00001F
            if w >> 31:
                pages.add(w & 31)
        elif (w >> 5) & 31 in pages and (w & 0x7F800000 == 0x11000000 or w & 0x3B000000 == 0x39000000):
            mask = 0xFFC003FF                                             # add / load / store at an adrp page
        out.append("".join(f"{w >> s & 15:x}" if mask >> s & 15 == 15 else "." for s in range(28, -4, -4)))
    return out


def signature_hash(words):
    """What an HLE_WRAP's signature comment holds: the first 16 hex digits of the SHA-256 of
    signature()'s masked words, space-separated. A check of the code, not a copy of it."""
    return hashlib.sha256(" ".join(words).encode("ascii")).hexdigest()[:16]


def signature_comment(words):
    """The comment `recomp.py wrap-sig` prints for the line before an HLE_WRAP."""
    return f"/* signature: {len(words)} word{'s' if len(words) != 1 else ''}, sha256 {signature_hash(words)} */"


def signature_matches(mod, off, size, sig):
    """Whether the function at module offset `off` begins as sig, (word count, hash), says. None: no check."""
    return sig is None or (len(words := signature(mod, off, size, sig[0])) == sig[0] and signature_hash(words) == sig[1])


def resolve_wraps(mod, base, sizes, name):
    """This module's wraps: {offset: ("wrap", wrapper)} for each HLE_WRAP at an address in it, and
    {offset: ("wrap", wrapper, "export", *inner)} for each function it exports under HLE_WRAP_EXPORT
    names. A function exported under several of them (aliases, or identical code folded into
    one) has each name's wrapper, in the order of the runtime's sources: callers reach the
    first, and each is handed the next (inner) as its original, the last the function itself.
    Each wrapped function must start at its address and begin as its signature says: the
    addresses are 13.0.5's, and one that isn't there (the runtime wrapping a function that moved)
    stops the build rather than leave a hook out. So do a wrapped name this module exports as
    something other than a function, and a function wrapped both by address and by name."""
    forward, by_export = {}, {}
    by_address, by_name = runtime_wraps()
    for a, sig in sorted(by_address.items()):
        if max((b for b in MODULES.values() if b <= a), default=None) != base:
            continue   # another module's
        off = a - base
        if off not in sizes:
            raise SystemExit(f"{name}: HLE_WRAP({a:x}): no function starts there in this module "
                             "(the runtime's hooks are for game version 13.0.5)")
        if not signature_matches(mod, off, sizes[off], sig):
            raise SystemExit(f"{name}: HLE_WRAP({a:x}): the function there does not begin as its signature says "
                             "(the runtime's hooks are for game version 13.0.5)")
        forward[off] = ("wrap", f"hle_wrap_{a:x}")
    for n, off, _size, info, _shndx in mod.exports if by_name else ():
        if n not in by_name:
            continue
        if info & 0xF != 2:
            raise SystemExit(f"{name}: HLE_WRAP_EXPORT({n}): this module exports that name, but not as a function")
        if off not in sizes:
            raise SystemExit(f"{name}: HLE_WRAP_EXPORT({n}): no function starts at its address {base + off:#x}")
        if not signature_matches(mod, off, sizes[off], by_name[n]):
            raise SystemExit(f"{name}: HLE_WRAP_EXPORT({n}): the function does not begin as its signature says "
                             "(the runtime's hooks are for game version 13.0.5)")
        if off in forward:
            raise SystemExit(f"{name}: HLE_WRAP_EXPORT({n}): the function at {base + off:#x} is wrapped already "
                             f"({forward[off][1]})")
        names = by_export.setdefault(off, [])
        if n not in names:   # (a name the symbol table has twice for it: one wrapper, once)
            names.append(n)
    order = {n: i for i, n in enumerate(by_name)}
    for off, names in by_export.items():
        first, *inner = (f"hle_wrap_{n}" for n in sorted(names, key=order.get))
        forward[off] = ("wrap", first, "export", *inner)
    return forward


HOOKS = os.path.join(ROOT, "tools", "hooks.txt")
HOOK_KINDS = ("exact-callee", "exact-caller", "hookable")
# (a hookable function is an exact-callee too: a hook in its slot sees its callers' registers)
EXACT_CALLEES = ("exact-callee", "hookable")
# `<kind> <address> [<n> words, sha256 <16 hex digits>] <name>`
HOOK_LINE = re.compile(r"(\S+)\s+(?:0x)?([0-9a-fA-F]+)(?:\s+(\d+) words?, sha256 ([0-9a-f]{16}))?\s+(\S+)")
HOOK_NAME = re.compile(r"[A-Za-z_]\w*(?:::~?[A-Za-z_]\w*)*")
# What could be the game's instruction words (word_like), anywhere in a line: a run of hex
# digits, to count, maybe with digit separators (C++'s ', or _ after 0x: unprefixed, _ is a
# name's); 8 hex digits and dots, not inside a longer word, the form HLE_WRAP signatures once
# spelled the game's code in when the dots are a run of 4 or more (signature masks at least
# that much); and 4 or more bytes in a row, as hex dumps, C arrays and strings write them
# (`ff 83 00 d1`, `0xff, 0x83, ...`, `\xff\x83...`).
HEX_RUN = re.compile(r"(?<![0-9A-Fa-f])(?:(?<=0[xX])[0-9A-Fa-f]+(?:[_'][0-9A-Fa-f]+)*|[0-9A-Fa-f]+(?:'[0-9A-Fa-f]+)*)")
MASKED_WORD = re.compile(r"(?<![0-9A-Za-z])(?:0[xX])?([0-9A-Fa-f.]{8})(?![0-9A-Za-z])")
BYTE_ROW = re.compile(r"(?<![0-9A-Za-z])(?:(?:0[xX]|\\x)?[0-9A-Fa-f]{2}(?:, ?| |(?=\\x))){3,}(?:0[xX]|\\x)?[0-9A-Fa-f]{2}"
                      r"(?![0-9A-Za-z])")


def word_like(text):
    """What in text could be one of the game's instruction words, or None: a run of 8 or more
    hex digits (a word, or words run together as a hex editor copies them), a masked word, or a
    row of bytes. The only runs that long the list needs are an address (10 digits, 7xxxxxxxxx)
    and a signature's hash (16 digits, after `sha256 `)."""
    for m in HEX_RUN.finditer(text):
        run = m.group()
        if len(re.sub(r"[_']", "", run)) < 8 or (len(run) == 10 and run[0] == "7") or (
                len(run) == 16 and text[:m.start()].endswith("sha256 ")):
            continue
        return run
    for m in MASKED_WORD.finditer(text):
        if "...." in m.group(1) and re.search(r"[0-9A-Fa-f]", m.group(1)):
            return m.group()
    m = BYTE_ROW.search(text)
    return m.group() if m else None


def hook_list(path=None):
    """tools/hooks.txt: {(kind, address): (word count, hash) of its signature, or None}. The
    functions whose callers' whole register state a hook needs (resolve_hooks); see the file.
    Read strictly: a line that isn't an entry, a comment or blank, or that holds anything like
    an instruction word (CONTRIBUTING.md, rule 1: word_like), stops the build."""
    path = path or HOOKS
    if not os.path.exists(path):
        return {}
    found = {}
    try:
        with open(path, encoding="utf-8-sig") as f:   # (as some Windows editors save it: with a BOM)
            lines = f.read().splitlines()
    except UnicodeDecodeError as e:
        raise SystemExit(f"tools/hooks.txt: not UTF-8 ({e.reason} at byte {e.start}): save it as UTF-8") from None
    for n, line in enumerate(lines, 1):
        where = f"tools/hooks.txt line {n}"
        if found_word := word_like(line):
            raise SystemExit(f"{where}: `{found_word}` could be the game's instruction words, which never go in the "
                             "repository (CONTRIBUTING.md, rule 1). Hex digits go only in an address (13.0.5's, "
                             "71xxxxxxxx) and a signature's hash (`<n> words, sha256 <16 hex digits>`, as "
                             "`tools/recomp.py wrap-sig <module> <address>` prints it)")
        text = line.split("#", 1)[0].strip()
        if not text:
            continue
        m = HOOK_LINE.fullmatch(text)
        if not m or m.group(1) not in HOOK_KINDS:
            raise SystemExit(f"{where}: not `exact-callee|exact-caller|hookable <address> [<n> words, sha256 <16 hex "
                             f"digits>] <name>`: {text}")
        kind, a, count, digest, name = m.groups()
        a = int(a, 16)
        if not MODULES["main"] <= a < modcache.NRO_BASE or a & 3:
            raise SystemExit(f"{where}: {a:#x} is not a function address in main, subsdk0 or sdk (a fighter "
                             "module's address is each install's own: dump/nro/bases.txt)")
        if count is not None and int(count) < 1:
            raise SystemExit(f"{where}: a signature covers at least one word")
        if not HOOK_NAME.fullmatch(name) or re.fullmatch(r"[0-9a-fA-F]{8,}", name):
            raise SystemExit(f"{where}: `{name}` is not a function name")
        if (kind, a) in found:
            raise SystemExit(f"{where}: {kind} {a:x} is listed twice")
        if kind in EXACT_CALLEES and any((k, a) in found for k in EXACT_CALLEES):
            raise SystemExit(f"{where}: {a:x} is both hookable and an exact-callee: a hookable function is an "
                             "exact-callee already, so list it once, as hookable")
        found[(kind, a)] = (int(count), digest) if count else None
    return found


# The modules loaded at start, in the order runtime/host.c publishes their exports
BOOT_MODULES = ("main", "subsdk0", "sdk")


def hook_imports(mods, graphs=None):
    """{symbol: address} for each name the loader binds to code that returns into the caller of
    an exact-callee of tools/hooks.txt (a hookable function is one too): the exact-callee
    itself, or a function that reaches one by tail calls (an exported wrapper ending in
    `b impl`), maybe through import stubs bound to
    such a name in turn. Other modules call these by name, through an import stub, so those
    stubs are exact-callees too (resolve_hooks); and a module's stub joining its tail calls can
    bring in more of its exports, so this goes round until nothing more is added.

    The first of main, subsdk0 and sdk to export a name defines it (runtime/host.c
    publish_exports). The NROs come later and define only names none of those does, each the
    first of them loaded, so their exports are not followed here. mods: name -> nso.Module;
    graphs: name -> (stub_symbols, tail_graph) of main, subsdk0 and sdk (by default
    module_graph)."""
    listed = {a for kind, a in hook_list() if kind in EXACT_CALLEES}
    boot = [name for name in BOOT_MODULES if name in mods] if listed else []
    bound = {}
    for name in boot:
        for n, v, _s, _info, _x in mods[name].exports:
            bound.setdefault(n, MODULES[name] + v)
    if graphs is None:
        graphs = {name: module_graph(name, mods[name]) for name in boot}
    names = set()
    while True:
        reached = set(listed)
        for name in boot:
            base, (stubs, tails) = MODULES[name], graphs[name]
            seeds = {a - base for a in listed if module_base(a) == base} | {s for s, sym in stubs.items() if sym in names}
            reached |= {base + f for f in close_over_tail_calls(seeds, tails)}
        more = {n for n, a in bound.items() if a in reached}
        if more == names:
            return {n: bound[n] for n in sorted(names)}
        names = more


def module_base(a):
    """The load address of the module (main, subsdk0, sdk or an NRO) address a is in."""
    return max((b for b in MODULES.values() if b <= a), default=None)


def import_stub_symbols(mod):
    """{import stub offset: the symbol its GOT slot is bound to}."""
    from funcs import import_stubs
    slots = {r[0]: mod.symbols[r[2]][0] for r in mod.relocs if r[2]}
    return {stub: slots[slot] for stub, slot in import_stubs(mod).items() if slot in slots}


def native_only(forward):
    """The functions of a module's forward (forwards) whose code never runs: replaced by a
    native function (a wrap's original still runs, called by its wrapper)."""
    return {a for a, v in forward.items() if isinstance(v, str)}


def stub_symbols(mod, sizes):
    """{import stub offset: the symbol it is bound to}, for the stubs that are functions here."""
    return {stub: sym for stub, sym in import_stub_symbols(mod).items() if stub in sizes}


def tail_graph(mod, sizes, entries=None, native=()):
    """{function: the functions it jumps to without a call} (lift.tail_calls, with the Lifter's
    entries: by default the function starts). A function replaced natively (native:
    native_only) runs none of its own code, so its jumps are left out: they would only make
    more calls exact than need be."""
    from lift import tail_calls
    asked = (dict(sizes), set(entries or sizes), set(native))
    known = getattr(mod, "tail_graph", None)   # (hook_imports asks for it, then the module's build: read once)
    if not known or known[0] != asked:
        known = asked, tail_calls(mod.image, sorted((a, s) for a, s in sizes.items() if a not in native), entries or set(sizes))
        try:
            mod.tail_graph = known
        except AttributeError:
            pass
    return known[1]


def module_graph(name, mod):
    """How a module (main, subsdk0, sdk) reaches an exact-callee without a call of its own, for
    hook_imports: (stub_symbols, tail_graph), from its functions as build lifts them."""
    found, funcs = functions(mod)
    sizes = dict(funcs)
    native = native_only(forwards(mod, MODULES[name], found, funcs, name))
    return stub_symbols(mod, sizes), tail_graph(mod, sizes, set(found), native)


def close_over_tail_calls(callees, tails):
    """callees and every function that reaches one of them by tail calls ({function: the
    functions it jumps to}, lift.tail_calls)."""
    jumpers = {}
    for f, targets in tails.items():
        for t in targets:
            jumpers.setdefault(t, set()).add(f)
    out, work = set(callees), list(callees)
    while work:
        for f in jumpers.get(work.pop(), ()):
            if f not in out:
                out.add(f)
                work.append(f)
    return out


def resolve_hooks(mod, base, sizes, name, entries=None, imports=None, native=()):
    """This module's entries of tools/hooks.txt: (exact-callee offsets, exact-caller offsets),
    for the Lifter. As with a wrap, each must be a function start that begins as its signature
    (if any) says: one that isn't stops the build rather than leave a hook's registers stale.

    A hook's registers are those of the call it returns to (its LR), so exact-callees are also:
    this module's import stubs bound to a name in imports (hook_imports: the exact-callees'
    names, and those of functions that reach one), which calls from another module go through;
    and every function that reaches one by tail calls (tail_graph, with the Lifter's entries,
    by default the function starts, and the functions replaced natively: native_only), since
    what it reaches returns to the caller of the function that jumped. A hookable function is
    an exact-callee (hookables gives the Lifter its slots)."""
    exact = {kind: set() for kind in HOOK_KINDS}
    for (kind, a), sig in sorted(hook_list().items()):
        if module_base(a) != base:
            continue   # another module's
        off = a - base
        if off not in sizes:
            raise SystemExit(f"{name}: tools/hooks.txt: {kind} {a:x}: no function starts there in this module "
                             "(the list is for game version 13.0.5)")
        if not signature_matches(mod, off, sizes[off], sig):
            raise SystemExit(f"{name}: tools/hooks.txt: {kind} {a:x}: the function there does not begin as its "
                             "signature says (the list is for game version 13.0.5)")
        exact[kind].add(off)
    callees = exact["exact-callee"] | exact["hookable"]
    if imports:
        callees |= {stub for stub, sym in stub_symbols(mod, sizes).items() if sym in imports}
    if callees:
        callees = close_over_tail_calls(callees, tail_graph(mod, sizes, entries, native))
    return callees, exact["exact-caller"]


def hookables(base, setjmp=()):
    """This module's hookable functions of tools/hooks.txt (offsets), each reached only through
    its slot (lift.Lifter.entry; runtime/hookable.h). resolve_hooks checks they are functions.
    A call to setjmp becomes the host's setjmp (setjmp_targets), which no slot could stand in
    for, so listing one stops the build."""
    found = {a - base for kind, a in hook_list() if kind == "hookable" and module_base(a) == base}
    if found & set(setjmp):
        raise SystemExit(f"tools/hooks.txt: hookable {base + min(found & set(setjmp)):x}: calls to it become the "
                         "host's setjmp, which cannot go through a slot")
    return found

def hookable(name):
    """Offsets in module `name` that Skyline plugins hook (dump/skyline/hooks.txt, which the runtime
    writes: "<module> <offset>" a line). Each becomes a function its direct callers also reach
    through the dispatch table, where a hook goes (lift.py)."""
    path = os.path.join(TREE, "dump", "skyline", "hooks.txt")
    out = set()
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                p = line.split()
                if len(p) == 2 and p[0] == name:
                    out.add(int(p[1], 16))
    return sorted(out)


def inline_points(name):
    """Offsets in module `name` where Skyline plugins put inline hooks (hooks.txt lines "<module>
    <offset> inline"): rt_inline_hook runs there (lift.py), with the registers to read and change."""
    path = os.path.join(TREE, "dump", "skyline", "hooks.txt")
    out = set()
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                p = line.split()
                if len(p) == 3 and p[0] == name and p[2] == "inline":
                    out.add(int(p[1], 16))
    return sorted(out)


def module_fingerprint(fp, name, legacy=None):
    """tools_fingerprint, with the module's hook targets: a new one generates its C again. legacy: modcache.fingerprint's."""
    import coldcode
    hooks, inline, patches = hookable(name), inline_points(name), plugin_patches(name)
    cold = coldcode.fingerprint_tag(name)   # (SSBU_COLD_O0 / SSBU_BIG_O0: a script module's C has functions marked unoptimised)
    cold += occ_build.fingerprint_tag(name)   # (SSBU_OCC: some functions by our own compiler)
    if not hooks and not inline and not patches:
        return modcache.fingerprint(fp + cold, legacy) if cold else fp
    return modcache.fingerprint(fp + cold + "\nhooks " + " ".join(f"{h:x}" for h in hooks) + "\ninline " + " ".join(f"{h:x}" for h in inline) +
                                "\npatches " + " ".join(f"{o:x}:{w:x}" for o, _v, w in patches), legacy)


def module_fingerprints(names):
    """{name: (its module_fingerprint, the other fingerprints its stamp may hold for the same C)}: a stamp written
    under the fingerprint by the bytes (modcache.by_meaning off, or a build from before it) is current while those
    bytes are today's, so turning it on writes no C again."""
    fp = tools_fingerprint()
    fps = {name: module_fingerprint(fp, name) for name in names}
    if not modcache.by_meaning():
        return {name: (f, ()) for name, f in fps.items()}
    old = tools_fingerprint(legacy=True)
    return {name: (f, (module_fingerprint(old, name, legacy=True),)) for name, f in fps.items()}


def c_current(target, build_id, name, fps):
    """A module folder's C is this module's, at its address, by these tools (fps: module_fingerprints' pair)."""
    info = modcache.build_info(target)
    return (info is not None and tuple(info[:3]) == (build_id, MODULES[name], name) and info[3] in (fps[0], *fps[1])
            and occ_build.current(target))


def tools_fingerprint(legacy=None):
    """What the generated C depends on besides the module and its address (modcache). legacy: modcache.fingerprint's."""
    import lift
    by_address, by_name = runtime_wraps()
    wraps = sorted(by_address.items())
    hooks = sorted(hook_list().items())
    return modcache.fingerprint("\n".join(sorted(hle_names())) + "\n" + repr(wraps) + "\n" + repr(hooks)
                                + f"\nregcache {int(lift.REGCACHE)}"
                                + (f"\nvcache {int(lift.VCACHE)}" if lift.VCACHE else "")   # (SSBU_VCACHE: off, the fingerprint as before it)
                                + ("\nicache 1" if lift.ICACHE else "")   # (SSBU_ICACHE: the same)
                                + ("\nstore marks" if lift.store_marks() else "")
                                # (in the sources' order: the order of the wrappers of a function exported under several)
                                + (f"\nexport wraps {list(by_name.items())!r}" if by_name else ""), legacy)


def write_if_changed(path, text):
    """Leave an identical file untouched so its object stays up to date. A changed one is
    written as a new file (modcache.replace_file)."""
    if os.path.exists(path):
        # (undecodable: a file a full disk or a PC that went off left damaged is another one, no reason to stop - 0.6.5)
        with open(path, encoding="utf-8", errors="replace", newline="") as f:
            if f.read() == text:
                return False
    modcache.replace_file(path, text)
    return True


def _init(image_path, entries, base, forward, setjmp=None, pads=None, exact_callees=None, exact_callers=None,
          hookable=None, patches=None, inline=None, executed=None, big=0, defined=()):
    import lift
    # (tools/coldcode.py: SSBU_COLD_O0's functions executed in play, or None; SSBU_BIG_O0's length, or 0)
    _state["executed"], _state["big"] = executed, big
    _state["defined"] = defined   # (every function offset the module's build defines: tools/occ_build.py)
    lift.REGCACHE = os.environ.get("SSBU_REGCACHE", "1") != "0"
    lift.VCACHE = {"", "0"}.isdisjoint({os.environ.get("SSBU_VCACHE", "0")}) and (2 if os.environ.get("SSBU_VCACHE") == "2" else 1)
    lift.ICACHE = os.environ.get("SSBU_ICACHE", "0") not in ("", "0")
    lift.DYNAMIC_JUMPS = os.environ.get("SSBU_DYNAMIC_JUMPS") == "1"
    with open(image_path, "rb") as f:
        _state["img"] = mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ)
    _state["args"] = (entries, base, forward, setjmp, pads, exact_callees, exact_callers, hookable, patches, inline)


# Code patches, as ARCropolis (github.com/Raytwo/ARCropolis, src/fixes.rs) makes them on the
# console, for costume slots a mod adds (c08 and up, tools/mods.py): the game checks a color
# against 8 in places, and aborts (or Inkling reads past its ink table) for a higher one.
# {module build id: [(offset, original word, [words], what)]}: one word replaces the instruction
# at that offset; with several, the first ones run before the last, as an inline hook would (a
# branch to the offset runs them too). A patch whose original word is not there is left out.
CODE_PATCHES = {
    "21450C647B8C5940ED5B68218EA128FD3C5D597D": [   # main, 13.0.5 (ARCropolis' list is for 13.0.5, though it says 13.0.2)
        # Pyra/Mythra (Aegis): cmp xN, #8 -> #256. ARCropolis' 0x183527c, a b.eq, is a slip for 0x183526c.
        (0x183526C, 0xF100227F, [0xF104027F], "cmp x19, #256 (Aegis)"),
        (0x18355BC, 0xF100227F, [0xF104027F], "cmp x19, #256 (Aegis)"),
        (0x18355D8, 0xF100211F, [0xF104011F], "cmp x8, #256 (Aegis)"),
        (0x18359A8, 0xF10022FF, [0xF10402FF], "cmp x23, #256 (Aegis)"),
        (0x1835E3C, 0xF100211F, [0xF104011F], "cmp x8, #256 (Aegis)"),
        (0x1836594, 0xF100227F, [0xF104027F], "cmp x19, #256 (Aegis)"),
        (0x18368B0, 0xF100213F, [0xF104013F], "cmp x9, #256 (Aegis)"),
        (0x1A1CDF0, 0xF100211F, [0xF104011F], "cmp x8, #256 (Aegis)"),
        (0x1A1CE34, 0xF100211F, [0xF104011F], "cmp x8, #256 (Aegis)"),
        # Terry
        (0x14DE31C, 0x7100213F, [0x7104013F], "cmp w9, #256 (Terry)"),
        (0x14E1624, 0x710022FF, [0x710402FF], "cmp w23, #256 (Terry)"),
        (0x14E17B0, 0x7100211F, [0x7104011F], "cmp w8, #256 (Terry)"),
        # Tourney Mode
        (0x1A56084, 0x94603F7B, [0x52800020], "mov w0, #1 (Tourney)"),
        (0x1A561B4, 0xF100211F, [0xF104011F], "cmp x8, #256 (Tourney)"),
        (0x1A55A74, 0x7100215F, [0x7104015F], "cmp w10, #256 (Tourney)"),
        (0x1A55B0C, 0x7100201F, [0x7104001F], "cmp w0, #256 (Tourney)"),
        (0x1A55B38, 0xF100201F, [0xF104001F], "cmp x0, #256 (Tourney)"),
        (0x1A55AA0, 0xF100201F, [0xF104001F], "cmp x0, #256 (Tourney)"),
        (0x1A55AD4, 0x7100217F, [0x7104017F], "cmp w11, #256 (Tourney)"),
        # A player whose color is over 7 is taken for a cheat ("An error has been detected.
        # Disconnecting.", pop_online_cheat_error) when Classic Mode starts: not in ARCropolis' list
        (0x1799ACC, 0x71001D1F, [0x7103FD1F], "cmp w8, #255 (the player check)"),
        # Classic Mode: the color it keeps for the run, modulo 8 (set_global_color_for_classic_mode)
        (0x23DA5CC, 0xB9001AA9, [0x12000929, 0xB9001AA9], "and w9, w9, #7 before str w9, [x21, #0x18] (Classic)"),
        # Inkling: no color check before the ink table (inkling_patch), the ink cleared with
        # color modulo 8 (clear_ink_patch), and two calls skipped for c10+ (inkling_c10plus)
        (0x35BC504, 0x7100229F, [0xD503201F], "nop: cmp w20, #8 (Inkling)"),
        (0x35BC508, 0x54003D62, [0xD503201F], "nop: b.hs (Inkling)"),
        (0x35BCF90, 0x7100231F, [0x12000B18, 0x7100231F], "and w24, w24, #7 before cmp w24, #8 (Inkling ink)"),
        (0xB0B614, 0xF9400008, [0x1400000E], "b +0x38 (Inkling c10+)"),
        # ARCropolis writes that branch as 8 bytes, a zero word after it (the plugin's patch list has
        # it: a udf). The branch skips it with the patches on; off, the game's own word must run there
        (0xB0B618, 0xF9402908, [0xF9402908], "the game's own word after b +0x38 (Inkling c10+)"),
        # Inkling's ink color list (8 colors), read with the color in three places: the index wraps
        # instead of aborting past the end (not in ARCropolis' list; with Inkling c08 the match
        # stopped loading, and refilling ink stopped the game)
        (0x46D904, 0x93407E68, [0x93407E68, 0x9ACA090B, 0x9B0AA168], "sxtw x8, w19; udiv x11, x8, x10; msub x8, x11, x10, x8 (ink color)"),
        (0x46DA04, 0x93407E88, [0x93407E88, 0x9ACA090B, 0x9B0AA168], "sxtw x8, w20; udiv x11, x8, x10; msub x8, x11, x10, x8 (ink color)"),
        (0x69378C, 0x2A1303E8, [0x2A1303E8, 0x9ACA090B, 0x9B0AA168], "mov w8, w19; udiv x11, x8, x10; msub x8, x11, x10, x8 (ink color)"),
    ],
}


# Bugs of the game's own, put right in its code: always on, unlike CODE_PATCHES (a mod's, with a switch).
# {module build id: {offset: ([words], what)}}: the build id says which code is there, so the game's own words are
# not needed here.
GAME_FIXES = {
    "21450C647B8C5940ED5B68218EA128FD3C5D597D": {   # main, 13.0.5
        # main+0x3af040 takes an object (a fighter, a weapon, an item) out of the battle objects' list and clears the
        # entry's own links (previous +0x28, next +0x30). The job main+0x3ab590 walks that list every frame and holds
        # the list's mutex only to read each next link, not while it is at an entry. As a match loads, a background
        # thread (the loading job, main+0x135dd50) takes objects out while that job already runs: at an entry just
        # taken out it read a null next link and locked a mutex in it (access violation reading 0x41). The entry now
        # keeps its next link, which leads back into the list; inserting it again (main+0x3aeef0) sets both links.
        0x3AF090: ([0xB4000109], "cbz x9, 0x3af0b0: an entry already out (no previous one) leaves the list as it is, as before"),
        0x3AF0AC: ([0xF90016BF], "str xzr, [x21, #0x28]: only the previous link cleared"),
    },
}


def local_patches(name):
    """[(offset, old word, new word)] of dump/patches/<module>.txt, this PC's own patches of a module's code:
    one `<offset or main address> <old word> <new word>` a line, `#` a comment (ssbu-recomp's
    RECOMP_PATCHES form, e.g. the new fighter kinds' tables: plan/phases/R9_fighter_registry.md). They hold
    the game's instruction words, so they are made from the player's own dump and never committed."""
    path = os.path.join(TREE, "dump", "patches", name + ".txt")
    out = []
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                p = line.split("#", 1)[0].split()
                try:
                    at, old, new = (int(x, 16) for x in p) if len(p) == 3 else (None, 0, 0)
                except ValueError:
                    at = None
                if at is None:
                    continue
                if at >= 0x7100000000 and name == "main":   # (a main address, as ssbu-recomp's lists give them)
                    at -= 0x7100000000
                out.append((at, old, new))
    return out


def skyline_patches(name):
    """[(offset, old word, new word)] from dump/skyline/patches.txt only (written by Skyline plugins via
    sky_memcpy, or seeded from tools/skyline_seed/patches.txt)."""
    path = os.path.join(TREE, "dump", "skyline", "patches.txt")
    out = []
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                p = line.split()
                if len(p) in (4, 5) and p[0] == name:
                    out.append((int(p[1], 16), int(p[2], 16), int(p[3], 16)))
    return out


def plugin_patches(name):
    """[(offset, old word, new word)] the Skyline plugins write into module `name`'s code
    (dump/skyline/patches.txt, which the runtime writes: sky_memcpy; a fifth field names the plugin), and this PC's
    own (local_patches)."""
    return skyline_patches(name) + local_patches(name)


ANY_SP = 1 << 62   # (a landing pad that sets its own sp: whatever sp the unwinder resumes it with - lift.py landing)


def adr_landing_pads(mod, funcs):
    """{function start: [(range start, range end, landing pad)]} for plugin code that resumes an
    exception at a label of its own, not through an LSDA: a function that takes the address of a
    label inside itself (`adr xN, label`) has it as the landing pad of each call after that - as
    Smashline's interpreter does (__smashline_interpreter_landing_pad, which its libunwind patch
    resumes at)."""
    out = {}
    for start, size in funcs:
        words = struct.unpack_from(f"<{size // 4}I", mod.image, start)
        pad = None
        for i, w in enumerate(words):
            pc = start + 4 * i
            if w & 0x9F000000 == 0x10000000:   # adr
                imm = ((w >> 5) & 0x7FFFF) << 2 | (w >> 29) & 3
                t = pc + (imm - (1 << 21) if imm & (1 << 20) else imm)
                if start <= t < start + size and t > pc:
                    pad = t + 4 if words[(t - start) // 4] == 0xD503201F else t   # (resumed past a leading nop)
            elif pad is not None and w & 0xFC000000 == 0x94000000 and pc < pad:   # bl, before the pad
                out.setdefault(start, []).append((pc, pc + 4, pad | ANY_SP))
    return out


def code_patches(mod, name):
    """offset -> [words] or ("switch", [words][, guard]) of CODE_PATCHES, Skyline plugins' patches,
    and local_patches for this module, each checked against its code, and of its GAME_FIXES."""
    out = {}
    sky = skyline_patches(name)
    loc = local_patches(name)
    # Smashline's inline hooks: a `bl` to a code cave at the hooked call, the cave nops and a `b` to
    # the original target; the runtime puts the hook before the call instead (hle_skyline.c
    # A64InlineHook), so a call site with an inline point keeps its code and the cave stays as it was
    inline, caves = set(inline_points(name)), set()
    for off, _was, now in sky + loc:
        if now & 0xFC000000 == 0x94000000 and off in inline:
            cave = off + (((now & 0x3FFFFFF) ^ 0x2000000) - 0x2000000) * 4
            caves |= {off} | set(range(cave, cave + 0x18, 4))
    words = {}
    for off, was, now in sky:
        if off in caves:
            continue
        if off + 4 <= len(mod.image) and mod.u32(off) == was:
            words[off] = now
        else:
            print(f"{name}: a plugin's code patch at {off:#x} left out: not {was:08x} there")
    # On only while the plugin has written its words this run (lift.py "words": the guest's code holds them):
    # without the plugin, or with one that writes them only in some set-ups (the CSK Collection's added-character
    # tables), the game's own instructions run. Adjacent words are one patch (an adrp/add pair made mov/nop):
    # each checks them all, so a pair is never half the plugin's and half the game's.
    for off in sorted(words):
        if off - 4 in words:
            continue
        run = []
        while off + 4 * len(run) in words:
            run.append((off + 4 * len(run), words[off + 4 * len(run)]))
        for o, w in run:
            out[o] = ("switch", [w], ("words", tuple(run)))
    for off, was, now in loc:
        if off in caves:
            continue
        if off + 4 <= len(mod.image) and mod.u32(off) == was:
            out[off] = [now]
        else:
            print(f"{name}: a local code patch at {off:#x} left out: not {was:08x} there")
    for off, was, words, what in CODE_PATCHES.get(mod.build_id, []):
        if mod.u32(off) == was:
            out[off] = ("switch", words)   # (lift.py: on or off as the game starts, rt_code_patches_on)
        else:
            print(f"{name}: code patch at {off:#x} ({what}) left out: {mod.u32(off):08x} is there, not {was:08x}")
    out.update((off, words) for off, (words, _what) in GAME_FIXES.get(mod.build_id, {}).items())
    return out


def unwind_jumpto(mod, found):
    """libunwind's Registers_arm64::jumpto: loads every register from the context it is given
    and returns into the frame being resumed. That cannot work as a host return, so it is
    replaced natively; found by its code (ldp x2, x3, [x0, #0x10] ... ldr x30, [x0, #0x100])."""
    text = bytes(mod.image[mod.text.mem:mod.text.end])
    for m in re.finditer(re.escape(struct.pack("<I", 0xA9410C02)), text):
        if m.start() % 4:
            continue
        a = mod.text.mem + m.start()
        if a in found and struct.pack("<I", 0xF940801E) in text[m.start():m.start() + 0x40]:
            return {a: "rt_unwind_jumpto"}
    return {}


SETJMP_NAMES = {"setjmp", "_setjmp", "__setjmp"}


def setjmp_targets(mod):
    """Where calls to setjmp land in this module: its own definitions and its import stubs."""
    targets = {v for n, v, _s, info, _x in mod.exports if n in SETJMP_NAMES}
    targets |= {stub for stub, sym in import_stub_symbols(mod).items() if sym in SETJMP_NAMES}
    return targets


class _Here:
    """multiprocessing.Pool for one job: the work done in this process (build_all's own pool has a process a module)."""
    def __init__(self, _jobs, init, args):
        init(*args)

    def __enter__(self):
        return self

    def __exit__(self, *_exc):
        _state.pop("img").close()

    def imap_unordered(self, f, tasks):
        return map(f, tasks)


def _lifter():
    return Lifter(_state["img"], *_state["args"])


def _cover(funcs):
    lifter = _lifter()
    ok = ok_insns = insns = bad_insns = 0
    reasons = Counter()
    blocked = Counter()
    for start, size in funcs:
        _code, why, _callees = lifter.lift_function(start, size)
        insns += size // 4
        if why:
            bad_insns += sum(why.values())
            reasons.update(why)
            kinds = {r for r, _w in why}
            if len(kinds) == 1:
                blocked[next(iter(kinds))] += 1
        else:
            ok += 1
            ok_insns += size // 4
    return (ok, ok_insns, insns, bad_insns, reasons, blocked, lifter.tables, lifter.indirect_tail,
            lifter.table_like, lifter.unresolved, lifter.assumed)


def _emit(args):
    index, funcs, outdir, to_occ = (*args, False)[:4]   # (to_occ: for our own compiler; COLD_SUFFIX: a file compiled unoptimised, whole)
    lifter = _lifter()
    if to_occ and to_occ != COLD_SUFFIX:   # (a chunk for our own compiler: what it leaves, if anything, goes on as C)
        obj = f"g{index:04d}{occ_build.suffix()}"
        path = os.path.join(outdir, obj)
        done, left, helpers, stats = occ_build.emit(lifter, funcs, _state["defined"], path + ".tmp")
        if done:
            occ_build.keep_if_same(path + ".tmp", path)
        compiled = (obj if done else None, helpers, sum(s for a, s in funcs if a not in left) // 4, len(done), left)
        rest = [f for f in funcs if f[0] in left]
        if not rest:
            return None, stats["callees"] - {a for a, _ in funcs}, 0, 0, stats["traps"], lifter.unresolved, [], compiled, []
        r = _emit((index, rest, outdir, False))
        return (r[0], (r[1] | stats["callees"]) - {a for a, _ in funcs}, r[2], r[3], r[4] + stats["traps"], *r[5:7], compiled, r[8])
    own = {a for a, _ in funcs}
    bodies, ext, bad = [], set(), 0
    for start, size in funcs:
        code, why, callees = lifter.lift_function(start, size)
        bad += sum(why.values())
        bodies.append(code)
        ext |= callees
    name = f"g{index:04d}" + (COLD_SUFFIX if to_occ else ".c")
    slots = sorted(lifter.hookable & (ext | own))   # (the hookable functions it calls or defines)
    executed, big = _state.get("executed"), _state.get("big") or 0
    # (tools/coldcode.py: never executed in play, or longer than SSBU_BIG_O0; a hookable function is left optimised:
    # tools/hook_inline_check.py wants its body named only where it is defined)
    cold = sorted(a for a, size in funcs if ((executed is not None and a not in executed) or (big and size // 4 > big))
                  and a not in lifter.hookable)
    import vcache
    head = ('#include "recomp.h"\n' + ('#include "hookable.h"\n' if slots else "") + "\n"
            + (vcache.PRELUDE + "\n" if lifter.vcached else "")
            + "".join(f"GuestFn f_{lifter.base + a:x};\n" for a in sorted(ext | own))
            + "".join(f"extern RtHook rt_hook_{lifter.base + a:x};\n" for a in slots))
    # (SSBU_COLD_O0 / SSBU_BIG_O0, tools/coldcode.py: the marked functions go to <name>_cold.c, compiled whole at /Od
    # (plan); the rest stays in <name>, compiled as before. Every function is defined in exactly one of the two, and
    # both have the same head, so moving one changes nothing but which object holds it. A file with nothing marked is
    # written as before, and no _cold.c is left beside it.)
    marked = set(cold)
    parts = [(name, [b for (a, _), b in zip(funcs, bodies) if a not in marked], [f for f in funcs if f[0] not in marked])]
    cold_name = name[:-2] + COLD_SUFFIX
    if marked:
        parts.append((cold_name, [b for (a, _), b in zip(funcs, bodies) if a in marked], [f for f in funcs if f[0] in marked]))
    elif not to_occ and os.path.exists(os.path.join(outdir, cold_name)):
        os.remove(os.path.join(outdir, cold_name))
    rows, problems, listed = [], [], lifter.hookable | hookables(lifter.base)
    for fname, part, pfuncs in parts:
        text = head + "\n" + "\n\n".join(part) + "\n"
        # Each listed function reached only through its slot. The list is read again here, not taken
        # from the Lifter, so a build that lost the Lifter's hookable set (build's Pool arguments out
        # of step with _init's) stops rather than generate plain calls.
        if listed:
            import hook_inline_check
            problems += hook_inline_check.check_c({fname: text}, {lifter.base + a for a in listed}, whole=False)
        write_if_changed(os.path.join(outdir, fname), text)
        rows.append((fname, sum(s for _, s in pfuncs) // 4, max((s for _, s in pfuncs), default=0) // 4))
    # (name, ... problems last: as before the split, for the callers that read only those)
    return name, ext - own, rows[0][1], rows[0][2], bad, lifter.unresolved, rows, None, problems


def branch_target(w, pc):
    """Where a direct branch (b, b.cond, cbz/cbnz, tbz/tbnz) at pc goes; None for anything else."""
    if w & 0x7C000000 == 0x14000000 and not w >> 31:                    # b
        imm, bits = w & 0x3FFFFFF, 26
    elif w & 0xFF000010 == 0x54000000 or w & 0x7E000000 == 0x34000000:  # b.cond, cbz/cbnz
        imm, bits = (w >> 5) & 0x7FFFF, 19
    elif w & 0x7E000000 == 0x36000000:                                  # tbz/tbnz
        imm, bits = (w >> 5) & 0x3FFF, 14
    else:
        return None
    return pc + (imm - (1 << bits) if imm >> (bits - 1) else imm) * 4


def sizes_of(mod):
    from funcs import eh_frame_functions
    return dict(eh_frame_functions(mod))


def plugin_like(mod, found, sizes):
    """A module built the way Skyline plugins are (Rust, panic=abort): with no unwind table, or one
    that describes hardly any of its code (a debug build's: just its assembly stubs)."""
    covered = sum(sizes.get(a, 0) for a, src in found.items() if "eh" in src)
    return covered * 4 < mod.text.end - mod.text.mem


def tail_entries(mod, found):
    """A module without an unwind table (a Skyline plugin: Rust built with panic=abort) has its
    functions only from calls, symbols and relocations; a function reached by tail branches
    alone is not among them. Each function runs to the next entry, so a branch that leaves the
    stretch it is in goes to another function: its target is one, until no branch leaves."""
    lo, hi = mod.text.mem, mod.text.end
    branches = []
    for pc in range(lo, hi, 4):
        t = branch_target(mod.u32(pc), pc)
        if t is not None and lo <= t < hi:
            branches.append((pc, t))
    # Functions whose address the code takes itself (adr, or adrp + add: fn pointers handed to
    # Smashline, Skyline's hooks, closures) are reached only by indirect calls. Not a jump
    # table's anchor (adr xA, then add xA, xA, wE, lsl #2 a few instructions on).
    for pc in range(lo, hi, 4):
        w = mod.u32(pc)
        if w & 0x1F000000 != 0x10000000:
            continue
        rd, imm = w & 31, (((w >> 5) & 0x7FFFF) << 2) | ((w >> 29) & 3)
        imm -= (1 << 21) if imm >> 20 else 0
        if w >> 31:   # adrp: with the add that follows
            nxt = next((mod.u32(q) for q in range(pc + 4, min(pc + 16, hi), 4)
                        if mod.u32(q) & 0xFFC003E0 == 0x91000000 | rd << 5), None)
            if nxt is None or (nxt >> 22) & 1:
                continue
            t = (pc & ~0xFFF) + (imm << 12) + ((nxt >> 10) & 0xFFF)
        else:
            t = pc + imm
            # (a jump table's anchor: added to the entry it loads, shifted or not - a debug build's
            # is the adr's own address)
            if t == pc or any(mod.u32(q) & 0xFF200000 == 0x8B000000 and rd in ((mod.u32(q) >> 5) & 31, (mod.u32(q) >> 16) & 31)
                              for q in range(pc + 4, min(pc + 24, hi), 4)):
                continue
        if lo <= t < hi and not t & 3 and t not in found:
            found[t] = {"adr"}
    while True:
        marks = sorted(set(found) | {lo, hi})
        added = 0
        for pc, t in branches:
            k = bisect.bisect_right(marks, pc) - 1
            if not marks[k] <= t < marks[k + 1] and t not in found:
                found[t] = {"b"}
                added += 1
        if not added:
            return


def load(path):
    """(module, {entry: sources}, [(entry, size)]) with every function that has code."""
    mod = Module(path)
    return (mod, *functions(mod))


def functions(mod):
    """({entry: sources}, [(entry, size)]) with every function of a module that has code (found once a Module)."""
    known = getattr(mod, "functions", None)
    if known is None:
        known = mod.functions = _functions(mod)
    return known


def _functions(mod):
    found, sizes = discover(mod)
    if plugin_like(mod, found, sizes):
        tail_entries(mod, found)
    funcs = sorted((a, sizes[a]) for a, src in found.items() if "eh" in src or "plt" in src)
    # Hand-written assembly (system-call wrappers, memcpy, setjmp, ...) has no unwind entry.
    # Such a routine runs from its entry to the next known entry or described function,
    # less any trailing padding.
    starts = [a for a, _ in funcs]
    ends = [a + s for a, s in funcs]

    def described(a):
        k = bisect.bisect_right(starts, a) - 1
        return k >= 0 and a < ends[k]

    # Compiled code also reaches such routines by tail-jump alone; a `b` out of a described
    # function to somewhere no description covers is an entry too. (A `b` inside an assembly
    # routine is left alone: those are its own internal labels.)
    text = bytes(mod.image[mod.text.mem:mod.text.end])
    for m in re.finditer(rb"[\x14-\x17]", text[3::4]):
        src = mod.text.mem + m.start() * 4
        imm = struct.unpack_from("<I", text, m.start() * 4)[0] & 0x3FFFFFF
        target = src + (imm - 0x4000000 if imm & 0x2000000 else imm) * 4
        if mod.text.mem <= target < mod.text.end and target not in found and described(src) and not described(target):
            found[target] = {"b"}
    marks = sorted(set(found) | set(starts) | {mod.text.end})
    extra = []
    for a in sorted(found):
        if "eh" in found[a] or "plt" in found[a] or not mod.text.mem <= a < mod.text.end or a & 3:
            continue
        if described(a):
            continue   # an address inside a described function: a data pointer, not an entry
        end = marks[bisect.bisect_right(marks, a)]
        while end > a and mod.u32(end - 4) in (0, 0xD503201F, 0xE7FFDEFE):
            end -= 4
        if end > a:
            extra.append((a, end - a))
    return found, sorted(funcs + extra)


def boot_module(path):
    """The Module of main, subsdk0 or sdk, from the unpacked image a build before it left (image_file), if it is there."""
    return Module(path, os.path.join(ROOT, "build"))


def image_file(mod):
    build_dir = os.path.join(ROOT, "build")
    os.makedirs(build_dir, exist_ok=True)
    path = os.path.join(build_dir, f"image-{mod.build_id[:16]}.img")
    same = os.path.exists(path) and os.path.getsize(path) == len(mod.image)
    if same:   # (same size, other bytes: a plugin ported in place, tools/port_plugin.py)
        with open(path, "rb") as f:
            same = f.read() == mod.image
    if not same:
        with open(path, "wb") as f:
            f.write(mod.image)
    return path


def coverage(path, jobs):
    import capstone
    mod, found, funcs = load(path)
    step = 400
    chunks = [funcs[i:i + step] for i in range(0, len(funcs), step)]
    ok = ok_insns = insns = bad = tables = tails = table_like = assumed = 0
    reasons, blocked, unresolved = Counter(), Counter(), []
    with Pool(jobs, _init, (image_file(mod), set(found), base_of(path), {})) as pool:
        for r in pool.imap_unordered(_cover, chunks):
            ok += r[0]; ok_insns += r[1]; insns += r[2]; bad += r[3]
            reasons.update(r[4]); blocked.update(r[5])
            tables += r[6]; tails += r[7]; table_like += r[8]; unresolved += r[9]; assumed += r[10]

    cs = capstone.Cs(capstone.CS_ARCH_ARM64, capstone.CS_MODE_ARM)
    by_kind, by_mnem = Counter(), Counter()
    for (why, w), n in reasons.items():
        by_kind[why] += n
        d = next(cs.disasm_lite(struct.pack("<I", w), 0), None)
        by_mnem[(why, d[2] if d else "?")] += n

    print(f"functions lifted completely : {ok:,} / {len(funcs):,} ({ok * 100 / len(funcs):.1f}%)")
    print(f"instructions lifted         : {insns - bad:,} / {insns:,} ({(insns - bad) * 100 / insns:.2f}%)")
    print(f"instructions in clean funcs : {ok_insns:,} ({ok_insns * 100 / insns:.1f}%)")
    print(f"jump tables resolved        : {tables:,} of {table_like:,} table-style dispatches"
          f" ({assumed:,} by validation rather than proof)    br treated as indirect tail call: {tails:,}")
    if unresolved:
        print("unresolved table dispatches   : " + " ".join(f"{a:#x}" for a in sorted(unresolved)[:40]))
    if by_kind:
        print("\nunsupported instructions by reason:")
        for why, n in by_kind.most_common():
            print(f"  {n:>9,}  {why:<42} sole blocker of {blocked[why]:,} functions")
        print("\ntop unsupported mnemonics:")
        for i, ((why, m), n) in enumerate(by_mnem.most_common(48)):
            print(f"  {m:<9}{n:>8,}", end="\n" if i % 6 == 5 else "")
        print()


def emit(path, roots, out, depth, sample=0):
    mod, found, funcs = load(path)
    sizes = dict(funcs)
    lifter = Lifter(mod.image, set(found), base_of(path))
    base = lifter.base
    if sample:   # every k-th function that lifts cleanly, callees left as stubs
        clean = [a for a, size in funcs[::max(1, len(funcs) // (sample * 2))]
                 if not lifter.lift_function(a, size)[1]]
        roots, depth = clean[:sample], 0
    bodies, stubs, seen = {}, set(), set()
    frontier = list(roots)
    for _ in range(depth + 1):
        nxt = []
        for a in frontier:
            if a in seen:
                continue
            seen.add(a)
            if a not in sizes:
                stubs.add(a)
                continue
            code, why, callees = lifter.lift_function(a, sizes[a])
            if why:
                print(f"  f_{base + a:x}: {sum(why.values())} unsupported instruction(s) -> traps at runtime")
            bodies[a] = code
            nxt.extend(callees)
        frontier = nxt
    stubs |= {a for a in frontier if a not in seen}
    with open(out, "w") as f:
        f.write('#include "recomp.h"\n\n')
        if lifter.vcached:
            import vcache
            f.write(vcache.PRELUDE + "\n")
        for a in sorted(set(bodies) | stubs):
            f.write(f"void f_{base + a:x}(Cpu *c);\n")
        f.write("\n")
        for a in sorted(stubs):
            f.write(f'void f_{base + a:x}(Cpu *c) {{ rt_trap(c, 0x{base + a:X}ull, "function not recompiled"); }}\n')
        for a in sorted(bodies):
            f.write("\n" + bodies[a] + "\n")
        f.write("\nconst struct RtFunc { u64 addr; GuestFn *fn; } rt_funcs[] = {\n")
        for a in sorted(bodies):
            f.write(f"    {{0x{base + a:X}ull, f_{base + a:x}}},\n")
        f.write(f"}};\nconst u32 rt_func_count = {len(bodies)};\n")
    print(f"wrote {out}: {len(bodies)} functions, {len(stubs)} stubs")


def unwind_tables(path, mod=None):
    """For a module without an unwind table (a Skyline plugin): (offset, bytes, header size) of
    the ones tools/plugin_eh.py makes, which go after its image; else None."""
    mod = mod or Module(path)
    found, funcs = functions(mod)
    if not plugin_like(mod, found, sizes_of(mod)):
        return None
    import plugin_eh
    return plugin_eh.tables(mod, funcs)


def image(path, out, mod=None):
    mod, base = mod or Module(path), base_of(path)
    img = bytearray(mod.image) + bytes(mod.mem_end - len(mod.image))
    eh = unwind_tables(path, mod) if path.endswith(".nro") else None
    if eh:
        import plugin_eh
        at, data, hdr_size = eh
        img = img.ljust(at, b"\0") + data
        o, patch = plugin_eh.mod0_patch(mod, at, hdr_size)
        img[o:o + len(patch)] = patch
        print(f"{module_key(path)}: unwind tables made for it ({len(data):,} bytes after its image)")
    n = 0
    for off, typ, _sym, addend in mod.relocs:
        if typ == 1027:
            struct.pack_into("<Q", img, off, base + addend)
            n += 1
    with open(out + ".tmp", "wb") as f:   # (put in place whole: half of one, left by a full disk, was newer than its module and stayed)
        f.write(img)
    os.replace(out + ".tmp", out)
    print(f"wrote {out}: {len(img):,} bytes, {n:,} base relocations applied for {base:#x}")


def module_table(mod, name, base, funcs, missing, hooks=()):
    """C source for a module's loader tables: functions, exports, and symbol relocations; a
    Skyline hook target's function under the name its dispatcher calls (`_orig`)."""
    imports, relocs = {}, []
    for off, typ, sym, addend in mod.relocs:
        if typ == 1027:
            continue
        sname, _value, _size, info, _shndx = mod.symbols[sym]
        index = imports.setdefault(sname, (len(imports), info >> 4 == 2))[0]
        relocs.append((off, addend, index))
    defined = [a for a, _ in funcs]
    hooks = set(hooks)
    out = ['#include "module.h"\n\n']
    out += [f"GuestFn f_{base + a:x}{'_orig' if a in hooks else ''};\n" for a in defined]
    out += [f'void f_{base + a:x}(Cpu *c) {{ rt_trap(c, 0x{base + a:X}ull, "no code at call target"); }}\n'
            for a in sorted(missing)]
    out.append("\nstatic const RtFunc funcs[] = {\n")
    out += [f"    {{0x{base + a:X}ull, f_{base + a:x}{'_orig' if a in hooks else ''}}},\n" for a in defined]
    out.append("};\nstatic const RtSym exports[] = {\n")
    out += [f'    {{"{n}", 0x{base + v:X}ull}},\n' for n, v, _s, _i, _x in mod.exports]
    out.append("};\nstatic const char *const imports[] = {\n")
    out += [f'    "{n}",\n' for n in imports]
    out.append("    0\n};\nstatic const u8 import_weak[] = {" + "".join(f"{int(w)}," for _i, w in imports.values()) + "0};\n")
    out.append("static const RtReloc relocs[] = {\n")
    out += [f"    {{0x{o:X}ull, {a}, {i}}},\n" for o, a, i in relocs]
    out.append("    {0, 0, 0}\n};\n\n")
    eh = unwind_tables(mod.path, mod) if mod.path.endswith(".nro") else None
    size = eh[0] + len(eh[1]) if eh else mod.mem_end
    out.append(f"const RtModule rt_module_{name} = {{\n"
               f'    "{name}", 0x{base:X}ull, 0x{size:X}ull, 0x{mod.text.end:X}ull, 0x{base + mod.dyn.get(12, 0):X}ull,\n'
               f"    funcs, {len(defined)}, exports, {len(mod.exports)}, imports, import_weak, {len(imports)}, "
               f'relocs, {len(relocs)}, "{mod.build_id}",\n}};\n')
    return "".join(out), len(imports), len(relocs)


def forwards(mod, base, found, funcs, name):
    """{offset: what replaces the function there}: the native function of an exported name
    the runtime implements (hle_names), libunwind's jumpto, and the wraps (resolve_wraps). A
    function both replaced and wrapped (two names for it) stops the build."""
    hle = hle_names()
    forward = {v: f"hle_{n}" for n, v, _s, info, _x in mod.exports if n in hle and info & 0xF == 2}
    forward.update(unwind_jumpto(mod, found))
    for off, wrap in sorted(resolve_wraps(mod, base, dict(funcs), name).items()):
        if off in forward:
            raise SystemExit(f"{name}: the function at {base + off:#x} is both replaced ({forward[off]}) "
                             f"and wrapped ({wrap[1]})")
        forward[off] = wrap
    return forward


def build(path, outdir, jobs, per_file, imports=None, mod=None):
    """imports: hook_imports, for this module's import stubs (none: the stubs are not exact). mod: its Module, when it
    was read already."""
    mod = mod or Module(path)
    found, funcs = functions(mod)
    # A module without an unwind table (a Skyline plugin) is LLVM's code with its machine
    # outliner's helpers, which a `bl` reaches and which use the caller's callee-saved registers
    # as their own: lift.py's register cache (callee-saved registers kept in C locals across a
    # call) does not hold for those. Every register in the context, as with SSBU_REGCACHE=0.
    plain = plugin_like(mod, found, sizes_of(mod))
    regcache_was = os.environ.get("SSBU_REGCACHE")
    if plain:
        os.environ["SSBU_REGCACHE"] = "0"
        os.environ["SSBU_DYNAMIC_JUMPS"] = "1"
        os.environ["SSBU_FLAGS_XFER"] = "1"
    import lift
    lift.REGCACHE = os.environ.get("SSBU_REGCACHE", "1") != "0"
    lift.DYNAMIC_JUMPS = os.environ.get("SSBU_DYNAMIC_JUMPS") == "1"
    try:
        _build(mod, found, funcs, path, outdir, jobs, per_file, imports)
    finally:
        if plain:
            os.environ.pop("SSBU_DYNAMIC_JUMPS", None)
            os.environ.pop("SSBU_FLAGS_XFER", None)
            if regcache_was is None:
                del os.environ["SSBU_REGCACHE"]
            else:
                os.environ["SSBU_REGCACHE"] = regcache_was
        lift.REGCACHE = os.environ.get("SSBU_REGCACHE", "1") != "0"
        lift.DYNAMIC_JUMPS = os.environ.get("SSBU_DYNAMIC_JUMPS") == "1"


def plugin_modules():
    """The module names of every Skyline plugin placed (tools/skyline.py's record, dump/skyline/plugins.json)."""
    try:
        with open(os.path.join(ROOT, "dump", "skyline", "plugins.json"), encoding="utf-8") as f:
            return {r["module"] for r in json.load(f).values()}
    except (OSError, ValueError):
        return set()


def standard_plugins():
    """The module names of the standard plugins (tools/skyline.py's record, dump/skyline/plugins.json)."""
    try:
        with open(os.path.join(ROOT, "dump", "skyline", "plugins.json"), encoding="utf-8") as f:
            record = json.load(f)
    except (OSError, ValueError):
        return set()
    return {r["module"] for r in record.values() if str(r.get("mod", "")).startswith("(standard) ")}


def _build(mod, found, funcs, path, outdir, jobs, per_file, imports):
    name, base = module_key(path), base_of(path)
    os.makedirs(outdir, exist_ok=True)
    modcache.clear_stamp(outdir)   # (until generated and compiled again)
    if os.path.exists(os.path.join(outdir, objcache.TRIMMED)):   # (its C is all there again from here on: tools/trim.py)
        os.remove(os.path.join(outdir, objcache.TRIMMED))
    own = os.environ.get("SSBU_OWN_EXPORTS") == "1" or name in standard_plugins()
    if own:
        # a standard plugin keeps its own exports (the real Smashline, the CSK Collection)
        forward = {}
        forward.update(unwind_jumpto(mod, found))
        forward.update(resolve_wraps(mod, base, dict(funcs), name))
    else:
        forward = forwards(mod, base, found, funcs, name)
    sizes = dict(funcs)
    hooks = [off for off in hookable(name) if off in sizes and off not in forward]
    forward.update({off: ("hook", None) for off in hooks})
    exact_callees, exact_callers = resolve_hooks(mod, base, dict(funcs), name, set(found), imports, native_only(forward))
    setjmp = setjmp_targets(mod)
    slots = hookables(base, setjmp)
    from eh import landing_pads
    pads = landing_pads(mod)
    if os.environ.get("SSBU_FLAGS_XFER") == "1":   # (a plugin: see adr_landing_pads)
        for f, sites in adr_landing_pads(mod, funcs).items():
            pads.setdefault(f, []).extend(sites)
    patches = code_patches(mod, name)
    write_if_changed(os.path.join(outdir, "plugin_patches.txt"),   # (tools/skyline.py stale_hooks compares)
                     "".join(f"{o:x} {v:08x} {w:08x}\n" for o, v, w in plugin_patches(name)))
    def split(some, budget, alone=()):   # (a function bigger than the budget, or of alone, gets a file to itself)
        chunks, cur, count = [], [], 0
        for a, size in some:
            if cur and (count + size // 4 > budget or a in alone or cur[-1][0] in alone):
                chunks.append(cur)
                cur, count = [], 0
            cur.append((a, size))
            count += size // 4
        if cur:
            chunks.append(cur)
        return chunks
    # (SSBU_OCC, tools/occ_build.py: the functions our own compiler takes, in objects of their own)
    to_occ = occ_build.chosen(name, path, funcs)
    if occ_build.tier() == 1 and os.environ.get("SSBU_FLAGS_XFER") == "1":   # (a plugin's flags: only tools/occ_opt.c)
        to_occ = set()
    hot = bool(to_occ) and occ_build.mode() == "hot"
    # (what clang makes only for the list of untested functions and no counted fight ran: unoptimised, in files of their own,
    # those with landing sites apart, as they are C++ on Linux and take longer. A hookable function stays where it was: _emit)
    idle = occ_build.unplayed(name, path, funcs) - to_occ - set(slots) if hot else set()
    chunks = split([f for f in funcs if f[0] not in to_occ and f[0] not in idle], min(per_file, occ_build.HOT_PER_FILE) if hot else per_file,
                   occ_build.SLOW.get(name, ()) if hot else ())
    own_chunks = split([f for f in funcs if f[0] in to_occ], occ_build.PER_FILE[occ_build.tier()])
    idle_chunks = [c for sites in (False, True) for c in split([f for f in funcs if f[0] in idle and bool(pads.get(f[0])) == sites], occ_build.UNPLAYED_PER_FILE)]
    defined = {a for a, _ in funcs}
    missing, manifest, bad, unresolved, problems = set(), [], 0, [], []
    points = sorted(set(inline_points(name)))   # (those at an instruction of a function)
    inline = {pc for a, size in funcs for pc in points[bisect.bisect_left(points, a):bisect.bisect_left(points, a + size)]
              if not (pc - a) & 3}
    # (the inline hook points this C is written with: tools/skyline.py stale_hooks reads them here rather than in
    # every generated file, which may be gone - tools/trim.py)
    write_if_changed(os.path.join(outdir, "inline_hooks.txt"), "".join(f"{o:x}\n" for o in sorted(inline)))
    executed, big = None, 0
    # (with the hot list what is left to clang is hot: all of it optimised, whatever the coverage list says)
    if not hot and os.path.dirname(os.path.abspath(path)) == os.path.abspath(NRO_DIR):
        import coldcode
        executed, big = coldcode.marks(name, path, [a for a, _ in funcs])
        if executed is not None:
            print(f"{name}: {len(set(executed) & defined):,} of {len(defined):,} functions executed in play (coverage list); "
                  "the others compiled unoptimised (SSBU_COLD_O0)")
    with (Pool if jobs > 1 else _Here)(jobs, _init, (image_file(mod), set(found), base, forward, setjmp, pads, exact_callees, exact_callers,
                            slots, patches, inline, executed, big, defined if to_occ else ())) as pool:
        kinds = [False] * len(chunks) + [COLD_SUFFIX] * len(idle_chunks) + [True] * len(own_chunks)
        tasks = [(i, c, outdir, kinds[i]) for i, c in enumerate(chunks + idle_chunks + own_chunks)]
        objects, helpers, own_insns, own_funcs, own_left = [], {}, 0, 0, Counter()
        done, total, started, last = 0, max(1, len(tasks)), time.time(), 0.0
        for _name, ext, _insns, _biggest, b, unres, rows, own, probs in pool.imap_unordered(_emit, tasks):
            if own:
                objects += [own[0]] if own[0] else []
                helpers.update(own[1])
                own_insns, own_funcs = own_insns + own[2], own_funcs + own[3]
                own_left.update(own[4].values())
            missing |= ext - defined
            manifest += rows
            bad += b
            unresolved += unres
            problems += probs
            done += 1
            now = time.time()
            if done == total or now - last >= 0.4:
                last = now
                frac = done / total
                left = ((now - started) / done) * (total - done) if done < total else 0
                print(progress.line_text(frac, left, f"writing {name}'s C, {done} of {total} files"), flush=True)
    if problems:   # (the stamp stays cleared: the next build generates the C again)
        raise SystemExit(f"{name}: a hookable function is reached other than through its slot (tools/hook_inline_check.py): "
                         + "; ".join(sorted(problems)[:5]))
    if objects:
        import occ
        tag = occ.module_tag(base)
        for file, text, n in occ_build.helper_files(tag, helpers):
            write_if_changed(os.path.join(outdir, file), text)
            manifest.append((file, 20 * n + 50, 10))
    occ_build.write_listing(outdir, objects)
    table, imports, relocs = module_table(mod, name, base, funcs, missing, hooks)
    write_if_changed(os.path.join(outdir, "g_module.c"), table)
    keep = {n for n, _i, _b in manifest} | {"g_module.c"}
    for old in bigdir.listdir(outdir):   # drop files left over from a different partitioning
        if (old.startswith("g") and old.endswith((".c", ".obj", ".o")) and os.path.splitext(old)[0] + ".c" not in keep
                and old not in objects):
            os.remove(os.path.join(outdir, old))
    write_if_changed(os.path.join(outdir, "manifest.tsv"), "".join(f"{n}\t{i}\t{b}\n" for n, i, b in sorted(manifest)))
    size = sum(os.path.getsize(os.path.join(outdir, n)) for n, _i, _b in manifest)
    print(f"{name}: {len(manifest)} files, {size / 1048576:,.0f} MB of C, {len(defined):,} functions, "
          f"{sum(i for _n, i, _b in manifest):,} instructions; {bad} untranslated, {len(missing)} calls to nowhere, "
          f"{len(unresolved)} unresolved jump tables, {len(forward)} replaced natively, {len(patches)} code patches, "
          f"{len(hooks)} plugin hooks, {len(inline)} inline hooks; "
          f"{imports:,} symbols referenced by {relocs:,} relocations" + (f"; {len(slots)} hookable" if slots else "")
          + (f"; {own_funcs:,} functions, {own_insns:,} instructions by our own compiler in {len(objects)} objects, "
             f"{len(helpers):,} helpers" + "".join(f", {n} left ({why})" for why, n in own_left.items()) if own_chunks else ""))


def build_folder(outdir):
    """The build folder a module folder is in (build_all's <out>/<module> or <out>/nro/<module>), whose
    record (tools/isa.py: isa.txt, which link writes) says what its objects are compiled for."""
    out = os.path.dirname(os.path.abspath(outdir))
    return os.path.dirname(out) if os.path.basename(out) == "nro" else out


def scripts_level(outdir):
    """SSBU_SCRIPTS_OPT=/Od (off unless set; a test of SSBU Arena's "code that is not hot, unoptimised"): the level
    the fighters' script modules (build/nro/lua2cpp_*: three quarters of the compile) are compiled at instead of
    their own, or None. Measured (handoff, round 5): a script file compiles 1.65 times faster at /Od and its object
    is 3.7 times the size. The level is in each object's key, so setting or clearing it compiles those modules
    again; every install with the same setting compiles the same code, and no floating-point result depends on
    the level (no contraction, no fast-math at any level)."""
    level = os.environ.get("SSBU_SCRIPTS_OPT", "").strip()
    if level not in ("/Od", "/O1", "/O2"):
        return None
    folder = os.path.normpath(outdir)
    in_nro = os.path.basename(os.path.dirname(folder)) == "nro"
    return level if in_nro and os.path.basename(folder).startswith("lua2cpp_") else None


def plan(outdir, times=None):
    """(stale_files, the folder's objcache.Record, {object: (its key, key_for(step): its key compiled a
    ladder step's way)}, Counter of why each stale one is, {object: its ladder.Info}). A generated file
    includes recomp.h, one with hook slots hookable.h too, g_module.c module.h (_emit, module_table;
    objcache.game_headers). The key's command names the file and its object by their names in the
    folder: the folder spelled another way (build/main, .\\build\\main, a full path), or moved,
    or the whole install moved (objcache.placed), compiles nothing again. times: the build
    folder's ladder.Times (read when not given), which the estimates go by. In the manifest's
    order (with SSBU_LONGEST_FIRST=1, once one of them is measured, the longest first:
    ladder.longest_first)."""
    import cc
    with open(os.path.join(outdir, "manifest.tsv")) as f:
        rows = [line.split("\t") for line in f.read().splitlines()]
    # (a folder an older version built, without a record: its objects that the date said were current are kept -
    # only if they were compiled with today's flags, for today's instruction set: isa.adopts, which no target is today)
    adopt = (objcache.header_files(cc.RUNTIME, "recomp.h", "module.h")
             if isa.adopts(build_folder(outdir), cc.ISA, isa.CLANG_CL[cc.ISA], isa.LEGACY_CLANG_CL) else None)
    record = objcache.Record(outdir, scan=(objcache.HOOK_SLOTS,), adopt_by_date=adopt,
                             adopt_found={objcache.HOOK_SLOTS: objcache.header_files(cc.RUNTIME, "hookable.h")})
    compiler = cc.compiler_key()
    headers = {h: objcache.digest_files(objcache.header_files(cc.RUNTIME, *h)) for h in objcache.GAME_HEADERS}
    times = times or ladder.Times(build_folder(outdir))
    above = ladder.optnone_setting()
    scripts = scripts_level(outdir)
    todo, keys, infos, why = [], {}, {}, Counter()
    for name, insns, biggest in rows + [["g_module.c", "0", "0"]]:
        src = os.path.join(outdir, name)
        obj = src[:-2] + ".obj"
        insns, biggest = int(insns), int(biggest)
        own = ladder.eager(src, biggest, above) if name != "g_module.c" else None   # (SSBU_OPTNONE_ABOVE's)
        left = own.left if own else biggest
        # very large functions make the optimiser superlinear; build those at a lower level
        opt = "/O1" if left > 20000 or name == "g_module.c" else "/O2"
        if name.endswith(COLD_SUFFIX):   # (tools/coldcode.py's functions: unoptimised, whole)
            opt = "/Od"
        if scripts and name != "g_module.c":
            opt = scripts
        key = game_key(record, src, compiler, headers[objcache.game_headers(name, record.source(src)[1])])
        start = own.above if own else 0
        keys[obj] = (key(opt, own.header if own else None),
                     lambda step, key=key, start=start: ladder.ladder_entry(key(step.level, step.header), step, start))
        reason = ladder.check(record, obj, *keys[obj], src, start)
        if reason:
            why[reason] += 1
            model = progress.TABLE if name == "g_module.c" else occ_build.slow_file(os.path.basename(outdir), insns, biggest) or progress.level_cost(insns, left, opt)
            rel = os.path.relpath(src, build_folder(outdir)).replace(os.sep, "/")
            digest = record.source(src)[0]
            measured = times.measured(rel, digest, opt)
            estimate = model if measured is None else measured
            infos[obj] = ladder.Info(src, rel, insns, biggest, False, model, estimate, digest,
                                     *((own.above, own.header, own.names, own.left) if own else ()),
                                     measured=measured is not None)
            todo.append((src, obj, opt, estimate))
    record.save()   # (the sources' digests: the next look reads only the files that changed)
    # (SSBU_LONGEST_FIRST=1, for benchmarking: the longest first, once they have been measured)
    todo = ladder.longest_first(todo, infos) or todo
    return todo, record, keys, why, infos


def game_key(record, src, compiler, headers):
    """key(level, header): a generated file's objcache key compiled at that level, with that optnone
    header's text (or None: tools/ladder.py), its command naming it and its object by their names in
    their folder."""
    import cc
    name = os.path.basename(src)
    obj = name[:-2] + ".obj"
    return lambda level, header: record.entry(
        [src], ladder.key_command(cc.compile_command(name, obj, level, cc.GAME_CFLAGS, ladder.header_name(obj) if header else None),
                                  header), compiler, headers)


def c_needed(outdir):
    """Whether a module folder whose C was removed after it compiled (tools/trim.py --c, objcache.TRIMMED)
    needs it back: an object of it is to be compiled (a flag, a header or the compiler changed) and its
    source is gone, or the record no longer knows a source; or a plugin hooks a function of which nobody knows
    whether clang copied it (removed by a version before tools/copied.py: written again, it is known). build_all then
    writes the module's C again (the same C: the objects whose source and command did not change stay)."""
    if not os.path.exists(os.path.join(outdir, objcache.TRIMMED)):
        return False
    if os.name == "nt":
        import skyline
        if skyline.copies_unknown(TREE, outdir):
            return True
    try:
        return any(not os.path.isfile(src) for src, _obj, _opt, _cost in plan(outdir)[0])
    except (FileNotFoundError, KeyError, ValueError):
        return True


def stale_files(outdir):
    """What compile_dir compiles, in order (plan's): (source, object, optimisation level,
    estimated seconds: what it took last time, else progress.file_cost) of each file whose object is
    missing or not current: compiled from other C, headers or flags, or by another compiler (objcache.py)."""
    return plan(outdir)[0]


def compile_dir(outdir, jobs, shown=None, steps=None):
    """Compile a module's stale files; `shown`, a progress.Build, follows them. steps: the build's
    ladder.Ladder (tools/ladder.py), else one of its own, whose report is said at the end."""
    return not compile_dirs([outdir], jobs, shown, steps)


def compile_dirs(outdirs, jobs, shown=None, steps=None, fatal=None, done=None, longest=False, made=None):
    """Compile the stale files of these module folders (of one build folder) in one pool, folder after
    folder: the next folder's files start as soon as a compiler is free. (Compiled one folder at a time,
    each waited for its slowest file: most fighters have 8 to 10 files, so most of the 12 to 16
    compilers sat idle at the end of every folder.) Returns the folders that did not compile.

    A folder whose failure ends the build (fatal(outdir); default: every one) ends it as when each
    folder was compiled on its own: its files and the folders' before it are compiled, the folders
    after it are not started (the files already compiling finish). done(outdir) is called (from a
    compiler's thread) as soon as a folder's files have all compiled, at once for one with none:
    a build stopped later keeps it. made(object) is called for each one compiled and recorded. `shown` (a progress.Build) follows them as one step, the module's
    own when there is one folder.

    longest (build_all's): the pool's files start the longest first, by what each took last time or the
    cost model's estimate, rather than folder after folder: the longest file of the whole build (minutes)
    starts at once instead of when its module's turn comes, so the build ends when the last of them does.
    Each file is compiled exactly as in the other order (the same command, level, ladder and record): the
    objects are the same. The compilers stay within tools/ladder.py's memory budget (SSBU_COMPILE_MEMORY)
    either way."""
    import cc
    import threading
    ladder.settings()
    fatal = fatal or (lambda d: True)
    times = ladder.Times(build_folder(outdirs[0]))   # (the build folder's: the same for all of them)
    todo, keys, infos, owner, records = [], {}, {}, {}, {}   # (owner: source -> its folder)
    for d in outdirs:
        files, records[d], k, why, i = plan(d, times)
        if files:
            cc.want_newer()
        if files and objcache.summary(why):
            print(f"{os.path.basename(d)}: {objcache.summary(why)}")
        records[d].forget([obj for _src, obj, _opt, _cost in files])
        for src, obj, _opt, _cost in files:   # a new file, not one written through (it may be a hard link: modcache.replace_file)
            if os.path.exists(obj):
                os.remove(obj)
            owner[src] = d
        todo += files
        keys.update(k)
        infos.update(i)
    stale = Counter(owner.values())
    left = Counter(stale)   # (each folder's files not compiled yet)
    for d in outdirs:
        if not stale[d] and done:
            done(d)
    if not todo:
        return []
    # (SSBU_LONGEST_FIRST=1, for benchmarking: plan sorts each folder; the pool goes by all of them)
    todo = ladder.longest_first(todo, infos) or todo
    if longest and not ladder.longest_first_setting():   # (stable: equal ones keep the build's order)
        todo = sorted(todo, key=lambda job: job[3], reverse=True)
    t0 = time.time()
    label = os.path.basename(outdirs[0]) if len(outdirs) == 1 else None   # (the bar's step: one pool for several)
    if shown:
        shown.begin("compile", label, [(src, cost) for src, _obj, _opt, cost in todo])
    index = {d: n for n, d in enumerate(outdirs)}
    lock, stop = threading.Lock(), [len(outdirs)]   # (stop: the first folder whose failure ended the build)

    def compiled(job, _level, step=None):
        # under the key of its own level even when a crash had it compiled at /O1 instead (cc.RETRY): kept until what
        # it is built from changes, rather than compiled again at every build in case the compiler no longer crashes;
        # one the ladder compiled another way, under the key of that way (ladder.check)
        d = owner[job[0]]
        key, key_for = keys[job[1]]
        records[d].compiled(job[1], key if step is None else key_for(step))
        if made:
            made(job[1])
        with lock:
            left[d] -= 1
            last = not left[d]
        if last:   # (nothing of this folder compiles any more: what is left half written is a killed build's)
            ladder.remove_abandoned(d)
        if last and done:
            done(d)

    def failed(job):
        d = owner[job[0]]
        if fatal(d):
            with lock:
                stop[0] = min(stop[0], index[d])
    own = steps is None
    steps = steps or ladder.Ladder(progress.level_cost, "clang-cl", memory=ladder.memory_setting())
    failures = cc.compile_each([t[:3] for t in todo], jobs, *((shown.started, shown.finished) if shown else ()),
                               compiled=compiled, flags=cc.GAME_CFLAGS, shown=shown, infos=infos, steps=steps, times=times,
                               failed=failed, skip=lambda job: index[owner[job[0]]] > stop[0])
    if shown:
        shown.end("compile", label)
    bad = {}
    for src, err in failures:
        bad.setdefault(owner[src], []).append((src, err))
    for d in outdirs:
        if not stale[d] or index[d] > stop[0]:
            continue
        objs = [n for n in bigdir.listdir(d) if n.endswith(".obj")]
        total = sum(os.path.getsize(os.path.join(d, n)) for n in objs)
        print(f"{os.path.basename(d)}: compiled {stale[d] - left[d]} of {stale[d]} stale files; "
              f"{len(objs)} objects, {total / 1048576:,.0f} MB")
        for src, err in bad.get(d, [])[:5]:
            print(f"FAILED {os.path.basename(src)}:\n{err[:1500]}")
    if stop[0] < len(outdirs) - 1:
        print(f"{os.path.basename(outdirs[stop[0]])} did not compile: the modules after it were not compiled")
    print(f"compiled {len(todo) - sum(left.values())} of {len(todo)} stale files in {time.time() - t0:,.0f}s")
    if own:
        steps.end(build_folder(outdirs[0]))
    return [d for d in outdirs if d in bad]


def gen_order(paths, plugins=()):
    """(name, path) of the modules in the order build_all writes their C: as given, but with SSBU_GEN_BIGGEST_FIRST (on
    unless 0) the fighters' modules (dump/nro) the biggest first, after the others, and the plugins (written one at a
    time in this process, while the pool writes the fighters') after them. Each module's C is made from that module
    alone, so the order changes nothing in it; only when each is written. (Measured on a fresh install: lua2cpp_item,
    2.6 million instructions with one function of 210,000 that one worker writes for minutes, was the 30th sent to the
    pool and ended the generation ~3 minutes after the others, with ~10 % of the processors busy.)"""
    items = list(paths.items())
    if os.environ.get("SSBU_GEN_BIGGEST_FIRST", "1").strip() == "0":
        return items

    def size(path):
        try:
            return os.path.getsize(path)
        except OSError:
            return 0
    nro = os.path.abspath(NRO_DIR)

    def key(kv):
        here = os.path.dirname(os.path.abspath(kv[1])) == nro
        return (here, here and kv[0] in plugins, -size(kv[1]) if here else 0)
    return sorted(items, key=key)


def parallel_gen():
    """SSBU_PARALLEL_GEN: the fighters' modules' C written several modules at a time (build_all). On by
    default; 0: one module after the other, as before."""
    return os.environ.get("SSBU_PARALLEL_GEN", "1").strip() != "0"


def _generate(args):
    """(a process of build_all's module pool) build() for one module; what it printed but its progress lines."""
    import contextlib
    import io
    nso, target, jobs, per_file, imports = args
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        mod = Module(nso)
        module_image(nso, mod)
        build(nso, target, jobs, per_file, imports, mod)
    return "".join(line + "\n" for line in text.getvalue().splitlines() if line and not line.lstrip().startswith("["))


def module_image(nso, mod=None):
    """dump/modules/<module>.reloc.bin (image), made unless it is there and newer than the module."""
    img = os.path.join(ROOT, "dump", "modules", module_key(nso) + ".reloc.bin")
    if not os.path.exists(img) or os.path.getmtime(img) < os.path.getmtime(nso):
        image(nso, img, mod)


def kept_imports(mods, known, make=True):
    """hook_imports of main, subsdk0 and sdk, kept in build/hook_imports.json for the next process of the same build
    (tools/boot_c.py, then recomp.py all). It is made from the three modules and by what their fingerprints cover, so
    those name it. make: whether to work it out when it is not there (else None)."""
    path = os.path.join(ROOT, "build", "hook_imports.json")
    key = [[name, mods[name].build_id, known[name][0]] for name in BOOT_MODULES if name in mods]
    try:
        with open(path, encoding="utf-8") as f:
            kept = json.load(f)
        if kept["key"] == key:
            return kept["imports"]
    except (OSError, ValueError, KeyError, TypeError):
        pass
    if not make:
        return None
    return keep_imports(mods, known, hook_imports(mods))


def keep_imports(mods, known, imports):
    path = os.path.join(ROOT, "build", "hook_imports.json")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    key = [[name, mods[name].build_id, known[name][0]] for name in BOOT_MODULES if name in mods]
    with open(path + ".tmp", "w", encoding="utf-8", newline="\n") as f:
        json.dump({"key": key, "imports": imports}, f)
    os.replace(path + ".tmp", path)
    return imports


def one_queue():
    """SSBU_ONE_QUEUE: every module's stale files compiled in ONE pool, the longest first (compile_dirs),
    instead of module after module. On by default; 0: module after module, as before."""
    return os.environ.get("SSBU_ONE_QUEUE", "1").strip() != "0"


def main_kind_room(dirs):
    """tools/fighter_kinds.py room of the main build folder among `dirs` (its plugin_patches.txt: the code patches
    it was lifted with); -1 when there is none or it does not say (a folder from before the file)."""
    import fighter_kinds
    for d in dirs:
        path = os.path.join(d, "plugin_patches.txt")
        if os.path.basename(os.path.normpath(d)) != "main" or not os.path.isfile(path):
            continue
        with open(path, encoding="utf-8") as f:
            rows = [tuple(int(x, 16) for x in p) for p in (line.split() for line in f) if len(p) == 3]
        return fighter_kinds.room(rows)
    return -1


def library_objects(dirs, rt_dir):
    """What the game library (--game-dll) is linked from, in link's order: its side of the interface
    (game_tables.obj), the NROs' list (nro_table.obj), then each module folder's objects (not a mod's own
    plugin's: that is a DLL of its own)."""
    skip = plugin_modules() - standard_plugins()
    game = []
    for d in dirs:
        n = os.path.normpath(d)
        if os.path.basename(os.path.dirname(n)) == "nro" and os.path.basename(n) in skip:
            continue
        game += sorted(os.path.join(d, f) for f in bigdir.listdir(d) if f.endswith(".obj"))
    return [os.path.join(rt_dir, game_dll.TABLES[:-2] + ".obj"), os.path.join(rt_dir, "nro_table.obj")] + game


def _without_date(obj):
    """An object file's bytes without the time its COFF header records (clang-cl writes the time of the compile there):
    the same code compiled again reads the same."""
    with open(obj, "rb") as f:
        b = bytearray(f.read())
    if b[:4] == bytes((0, 0, 0xFF, 0xFF)) and len(b) >= 12:   # (/bigobj's header)
        b[8:12] = bytes(4)
    elif len(b) >= 8 and b[:2] in (bytes((0x64, 0x86)), bytes((0x4C, 0x01)), bytes((0x64, 0xAA))):   # (x64, x86, arm64)
        b[4:8] = bytes(4)
    return bytes(b)


def _library_inputs(objs, lib):
    """A digest of what the game library is linked from: the link command, and each object's path from the library's
    folder (a moved install links nothing again) with its size and time (an object is only ever written by its
    compile), or for the library's two own small ones their content."""
    import cc
    h = hashlib.sha256("\0".join(map(objcache.placed, cc.library_command("objects.rsp", lib))).encode("utf-8", "surrogateescape"))
    folder = os.path.dirname(os.path.abspath(lib))
    for n, o in enumerate(objs):
        st = os.stat(o)
        if n < 2:   # (game_tables.obj, nro_table.obj: compiled again whenever a runtime header changes, to the same code)
            what = hashlib.sha256(_without_date(o)).hexdigest()
        else:
            what = f"{st.st_size}\0{st.st_mtime_ns}"
        h.update(f"\n{objcache.place(os.path.abspath(o), folder)}\0{what}".encode("utf-8", "surrogateescape"))
    return h.hexdigest()


def _library_record(lib):
    return os.path.join(os.path.dirname(os.path.abspath(lib)), "ssbu_game.link.txt")


def library_stamp(lib, objs):
    """Record what the game library `lib` was just linked from (objs; None: forget it)."""
    path = _library_record(lib)
    if objs is None:
        try:
            os.remove(path)
        except OSError:
            pass
        return
    st = os.stat(lib)
    modcache.replace_file(path, f"{_library_inputs(objs, lib)} {st.st_size} {st.st_mtime_ns}\n")


def library_kept(objs, lib):
    """(SSBU_KEEP_GAME_DLL, on unless 0) The game library need not be linked again: it is there, as its last link
    left it, and that link was from these same objects with the same command (library_stamp). An update that
    changes only the runtime then relinks only the program (4 MB), not the library (950 MB, 30 to 60 s). 0: the
    library is linked at every link, as before."""
    if os.environ.get("SSBU_KEEP_GAME_DLL", "1").strip() == "0":
        return False
    try:
        with open(_library_record(lib)) as f:
            digest, size, mtime = f.read().split()
        st = os.stat(lib)
        return (int(size), int(mtime)) == (st.st_size, st.st_mtime_ns) and digest == _library_inputs(objs, lib)
    except (OSError, ValueError):
        return False


def library_touch(lib, objs):
    """A kept library dated now, as a link would have left it (tools/build_game.py's build_is_current goes by the
    dates), and its record with that date."""
    os.utime(lib)
    library_stamp(lib, objs)


def link(dirs, exe, rt_dir=None, steps=None):
    """Compile the host runtime and link it with the given module build directories. The
    runtime's objects go to rt_dir (default: rt beside the exe). steps: the build's ladder.Ladder
    (a runtime file the compiler crashed on is in its report), else one of its own, whose report
    is said once the runtime is compiled (and written beside the exe). With GAME_DLL the modules
    are linked into game_dll.DLL beside the exe instead, with the library's side of the interface
    (game_tables.c) and the NROs' list, and the exe is the runtime with the program's side
    (game_funcs.c): tools/game_dll.py. The game's objects are the same either way."""
    import cc
    import build_commit   # (here, not at the top: link is not part of the generator's fingerprint, modcache DRIVER_ONLY)
    t0 = time.time()
    rt_dir = os.path.abspath(rt_dir or os.path.join(os.path.dirname(exe), "rt"))   # (one spelling: its objects' keys name it)
    os.makedirs(rt_dir, exist_ok=True)
    # An object is compiled again when its source, a runtime header, the compiler or its compile command
    # changes (objcache.py): cc.CFLAGS change as SDL3, libopus or libvpx come and go.
    record, compiler = objcache.Record(rt_dir), cc.compiler_key()
    headers = objcache.digest_files([os.path.join(cc.RUNTIME, n) for n in os.listdir(cc.RUNTIME) if n.endswith(".h")])
    jobs, keys, why = {}, {}, Counter()   # (jobs: by their flags, None for cc.CFLAGS)
    print(f"instruction set: {cc.ISA} ({cc.ISA_WHY})")

    def want(src, obj, opt, flags=None):
        # (with the .inc files it includes: objcache.included_files - a change to one alone compiled nothing again)
        keys[obj] = record.entry([src, *objcache.included_files(src)], cc.compile_command(src, obj, opt, flags), compiler, headers)
        reason = record.check(obj, keys[obj])
        if reason:
            why[reason] += 1
            jobs.setdefault(None if flags is None else tuple(flags), []).append((src, obj, opt))
    # (the runtime has the marks' table, tools/marks.py, when the game's stores set them; with GAME_DLL it loads the library: runtime/host.c)
    more = [*cc.STORE_MARKS, *(["/D" + game_dll.DEFINE] if GAME_DLL else [])]
    rt_flags = [*cc.CFLAGS, *more] if more else None
    sources = [n for n in os.listdir(cc.RUNTIME) if re.fullmatch(r"(host|kernel|gpu\w*|hle\w*|ipc\w*|debug\w*|net\w*)\.c", n)]
    for n in sources:
        want(os.path.join(cc.RUNTIME, n), os.path.join(rt_dir, n[:-2] + ".obj"), "/O2", rt_flags)
    # BC7 and the other block formats, decoded on the CPU for UI icons (runtime/gpu_d3d11.c). Found beside
    # the runtime being built (cc.RUNTIME's tree), not the checkout's, so a runtime elsewhere (a test's) has its own.
    decode_src = os.path.join(os.path.dirname(os.path.abspath(cc.RUNTIME)), "ssbu-recomp", "runtime", "tex_decode.c")
    decode_obj = os.path.join(rt_dir, "tex_decode.obj")
    if os.path.isfile(decode_src):
        decode_flags = [*(rt_flags if rt_flags is not None else cc.CFLAGS), "/I" + os.path.dirname(decode_src)]
        want(decode_src, decode_obj, "/O2", decode_flags)
    # the processor check, for any x64 processor (it runs before the rest: runtime/cpu_check.c)
    check = os.path.join(rt_dir, "cpu_check.obj")
    want(os.path.join(cc.RUNTIME, "cpu_check.c"), check, "/O2", cc.CHECK_CFLAGS)
    # Native implementations by name, for symbols no module defines.
    names = sorted(hle_names())
    table = os.path.join(rt_dir, "hle_table.c")
    write_if_changed(table, '#include "host.h"\n\n' + "".join(f"GuestFn hle_{n};\n" for n in names)
                     + "const HleEntry hle_table[] = {\n" + "".join(f'    {{"{n}", hle_{n}}},\n' for n in names)
                     + f"    {{0, 0}}\n}};\nconst u32 hle_count = {len(names)};\n")
    want(table, table[:-2] + ".obj", "/O1", rt_flags)
    # The run-time loadable modules (NROs) linked in, for nn::ro to find by build id.
    # A mod's own plugin is not one of them: it is translated once into build/plugins/<name>.dll
    # and loaded at start (runtime/host.c). ARCropolis, Smashline and the CSK Collection stay here.
    skip = plugin_modules() - standard_plugins()
    def mod_plugin(d):
        return os.path.basename(os.path.dirname(os.path.normpath(d))) == "nro" and os.path.basename(os.path.normpath(d)) in skip
    nros = [os.path.basename(os.path.normpath(d)) for d in dirs if os.path.basename(os.path.dirname(os.path.normpath(d))) == "nro" and not mod_plugin(d)]
    nro_table = os.path.join(rt_dir, "nro_table.c")
    write_if_changed(nro_table, '#include "module.h"\n\n'
                     + "".join(f"extern const RtModule rt_module_{n};\n" for n in nros)
                     + "const RtModule *const rt_nro_modules[] = {"
                     + "".join(f"&rt_module_{n}, " for n in nros) + "0};\n"
                     + f"const u32 rt_nro_count = {len(nros)};\n")
    want(nro_table, nro_table[:-2] + ".obj", "/O1")
    # The fighter kinds main's code has room for (tools/fighter_kinds.py room: its build folder's plugin_patches.txt,
    # the patches it was lifted with), for the fighter registry (runtime/hle_fighter_registry.c rt_main_kind_room)
    kind_room = os.path.join(rt_dir, "kind_room.c")
    write_if_changed(kind_room, f"const int rt_main_kind_room = {main_kind_room(dirs):#x};\n")
    want(kind_room, kind_room[:-2] + ".obj", "/O1", rt_flags)
    funcs, tables = os.path.join(rt_dir, game_dll.FUNCS), os.path.join(rt_dir, game_dll.TABLES)
    if GAME_DLL:   # (the program's side of the interface, and the library's, compiled as the game is)
        write_if_changed(funcs, game_dll.funcs_text(cc.RUNTIME))
        write_if_changed(tables, game_dll.tables_text(cc.RUNTIME))
        want(funcs, funcs[:-2] + ".obj", "/O1", rt_flags)
        want(tables, tables[:-2] + ".obj", "/O1", cc.GAME_CFLAGS)
    game_lib = os.path.join(os.path.dirname(os.path.abspath(exe)), game_dll.DLL)
    library_side = {nro_table[:-2] + ".obj", tables[:-2] + ".obj"}
    every = [job for group in jobs.values() for job in group]
    # (SSBU_PREBUILT_RUNTIME=<release tag>, tools/build_game.py's for a release install) Only the runtime is to be
    # made again - the game library would be linked from the very objects it was linked from - so the release's
    # prebuilt runtime is put in place now (tools/runtime_fetch.py, which the installer ran after this build anyway,
    # over the one made here) and nothing is compiled. If it can't be (offline, or it does not take this library),
    # the runtime is compiled here as before.
    tag = os.environ.get("SSBU_PREBUILT_RUNTIME", "").strip()
    library = library_objects(dirs, rt_dir)
    failures, own = [], steps is None
    steps = steps or ladder.Ladder(progress.level_cost, "clang-cl", memory=ladder.memory_setting())

    # (the build's compilers are done by now. 4 at a time, whatever the PC, until 0.6.4; at most one for 1.5 GB of RAM)
    workers = max(4, min(os.cpu_count() or 4, 12, int((ladder.installed_mb() or 0) // 1536)))

    def compile_now(chosen):   # (as compile_dir: a file that fails to compile leaves no old object)
        if chosen:
            cc.want_newer()
        record.forget([obj for _src, obj, _opt in chosen])
        for _src, obj, _opt in chosen:
            if os.path.exists(obj):
                os.remove(obj)
        for flags, group in jobs.items():
            group = [job for job in group if job in chosen]
            if group:
                group.sort(key=lambda job: -os.path.getsize(job[0]))   # (the longest first: the last to end is not one of them)
                failures.extend(cc.compile_each(group, workers, compiled=lambda job, _level: record.compiled(job[1], keys[job[1]]),
                                                flags=None if flags is None else list(flags), steps=steps))
    def say_clang():
        # which clang made the library's objects, for a desync's report (runtime/hle_rb_core.c game_code_made): every player's
        # PC compiles the game with its own, and until now only the objects' keys knew which
        try:
            with open(os.path.join(os.path.dirname(os.path.abspath(game_lib)), "clang.txt"), "w", encoding="utf-8", newline="\n") as f:
                f.write((cc.clang_version(cc.CLANG)[1] or "not known") + "\n")
        except OSError:
            pass
    def link_game():   # (the library: from the modules' objects, and its two small ones, alone)
        try:
            cc.link_library(library, game_lib)
        except Exception:
            # a program without its library does not start, yet it would pass for a finished build (tools/skyline.py
            # needs_build, the installer's "nothing that goes into the game changed": a run after this one skipped
            # the link and said it was done): no program, so that run links again
            if os.path.exists(exe):
                os.remove(exe)
            raise
        say_clang()

    def beside():   # (what the program needs next to it)
        isa.record(os.path.dirname(os.path.abspath(exe)), cc.ISA, cc.ISA_TOLD)   # (what build_game.py's build_is_current compares)
        # the controllers' SDL3.dll, which the runtime loads from the exe's own folder
        if cc.SDL3_DLL:
            import shutil
            dll = os.path.join(os.path.dirname(exe), "SDL3.dll")
            if not os.path.exists(dll) or os.path.getsize(dll) != os.path.getsize(cc.SDL3_DLL) or \
                    os.path.getmtime(dll) < os.path.getmtime(cc.SDL3_DLL):
                shutil.copy2(cc.SDL3_DLL, dll)
        # the Vulkan back end's shader translator, ssbu_glslang.dll, when deps/glslang is there (tools/glslang_lib.py)
        if sys.platform == "win32":
            import glslang_lib
            if glslang_lib.have():
                glslang_lib.build(os.path.join(os.path.dirname(os.path.abspath(exe)), glslang_lib.DLL_NAME))
    linking = None   # (the library's link, beside the runtime's compile)
    try:
        if GAME_DLL:
            # the library's two small objects first (compiled again when a runtime header changed, to the same bytes,
            # which library_kept goes by), then whether the library stays as it is
            first = [job for job in every if job[1] in library_side]
            compile_now(first)
            every = [job for job in every if job not in first]
        if GAME_DLL and not failures:
            kept = library_kept(library, game_lib)
            if kept:   # (its objects are this clang's: another one's would have been compiled again)
                say_clang()
            if not kept:
                library_stamp(game_lib, None)
                if os.path.exists(game_lib):   # (made again now)
                    os.remove(game_lib)
                if tag not in ("", "0"):
                    # (a release's first build) the library, then the release's runtime: none is compiled here to be
                    # replaced by it right after (the runtime, opus, libvpx: 20 s)
                    link_game()
                    build_commit.record_library(game_lib)   # (before library_stamp: it changes the library's date)
                    library_stamp(game_lib, library)
                    isa.record(os.path.dirname(os.path.abspath(exe)), cc.ISA, cc.ISA_TOLD)   # (runtime_fetch.isa_of)
                    print(f"linked {len(library)} objects into {game_lib} ({os.path.getsize(game_lib) / 1048576:,.0f} MB)")
                    had = os.path.exists(exe)
                    try:
                        import runtime_fetch
                        runtime_fetch.fetch(tag, build=os.path.dirname(os.path.abspath(exe)))
                        beside()
                        print(f"{tag}'s prebuilt runtime is in place: none compiled here ({time.time() - t0:,.0f}s)")
                        return True
                    except Exception as e:   # (as below)
                        if not had and os.path.exists(exe):   # (one that did not take this library)
                            os.remove(exe)
                        print(f"the prebuilt runtime of {tag} could not be put in place ({e}): the runtime is compiled here")
                else:
                    from concurrent.futures import ThreadPoolExecutor
                    pool = ThreadPoolExecutor(1)
                    linking = pool.submit(link_game)
                    pool.shutdown(wait=False)
            elif tag not in ("", "0"):
                try:
                    import runtime_fetch
                    runtime_fetch.fetch(tag, build=os.path.dirname(os.path.abspath(exe)))
                    library_touch(game_lib, library)
                    print(f"the game library is the one linked from these objects, and {tag}'s prebuilt runtime is in place: "
                          f"nothing else compiled or linked ({time.time() - t0:,.0f}s)")
                    return True
                except Exception as e:   # (runtime_fetch.Error, OSError, a check that timed out: never a reason to stop the build)
                    print(f"the prebuilt runtime of {tag} could not be put in place ({e}): the runtime is compiled here")
        if objcache.summary(why):
            print(f"runtime: {objcache.summary(why)}")
        compile_now(every)
    finally:
        if own:
            steps.end(os.path.dirname(os.path.abspath(exe)))
    for src, err in failures:
        print(f"FAILED {os.path.basename(src)}:\n{err[:4000]}")
    if failures:
        if linking:   # (no error of its own is said over the compiler's; without its stamp it is made again)
            linking.exception()
        return False
    ladder.remove_abandoned(rt_dir)   # (as compile_dirs: what a killed build's compilers left)
    objs = [os.path.join(rt_dir, n[:-2] + ".obj") for n in sources] + [check, table[:-2] + ".obj", kind_room[:-2] + ".obj"]
    if os.path.isfile(decode_src):
        objs.append(decode_obj)
    objs.append(nro_table[:-2] + ".obj")   # (last: a --game-dll build moves it into the library)
    game = library[2:]
    if os.path.exists(game_lib) and not GAME_DLL:   # (a --game-dll build's: not wanted)
        os.remove(game_lib)
        library_stamp(game_lib, None)
    if GAME_DLL:   # (the NROs' list is the library's)
        objs = objs[:-1] + [funcs[:-2] + ".obj"]
        try:
            cc.link(objs, exe)
        finally:
            failed = linking.exception() if linking else None   # (waited for, whatever became of the program)
        if not linking:
            library_touch(game_lib, library)
            build_commit.record(exe)   # (the library keeps the commit of its last link)
            print(f"{game_dll.DLL}: linked from these same {len(library)} objects already: kept as it is")
        else:
            if failed:   # (link_game: the program was linked after it)
                if os.path.exists(exe):
                    os.remove(exe)
                raise failed
            build_commit.record(exe, game_lib)   # (before library_stamp: it records the library's size and date)
            library_stamp(game_lib, library)
    else:
        objs += game
        # a wrap no module has (a made-up game's modules, tools/mac/boottest): its original is a stub nothing calls
        # (one alias, straight to the stub: lld-link does not follow an alias to another alias)
        cc.link(objs, exe, [f"/alternatename:f_{a:x}_orig=rt_wrap_missing" for a in sorted(hle_wraps())])
        build_commit.record(exe)   # (the commit the program is built from, written into it: SSBU_BUILD_COMMIT_CHECK)
    beside()
    print(f"linked {len(objs)} objects into {exe} ({os.path.getsize(exe) / 1048576:,.0f} MB) in {time.time() - t0:,.0f}s")
    if linking:
        print(f"linked {len(library)} objects into {game_lib} ({os.path.getsize(game_lib) / 1048576:,.0f} MB)")
    return True


def link_compiled(dirs, exe, rt_dir=None):
    """recomp.py link: link(), when every module folder's objects are current (plan: compiled with this
    build's command, so for its instruction set, cc.ISA). link compiles the runtime for it and writes
    it into isa.txt beside the exe (tools/isa.py), which must name what every object it links is
    compiled for: avx2 objects linked as x86-64-v2 would pass the processor check on a processor
    without AVX2 (it checks for what the runtime is compiled for), and build_game.py would take the
    program as current. (build_all links the folders it has just compiled.)"""
    import cc
    for d in dirs:
        if not os.path.isfile(os.path.join(d, "manifest.tsv")):
            print(f"{d}: not a folder recomp.py generated (no manifest.tsv): recomp.py link links only those")
            return False
        todo, _record, _keys, why, _infos = plan(d)
        if todo:
            built = isa.built_for(build_folder(d))
            print(f"{os.path.basename(d)}: {len(todo)} object{'s' if len(todo) != 1 else ''} not compiled for this build"
                  + (f" (the folder is built for {built}, this build is for {cc.ISA})" if built != cc.ISA else "")
                  + f": compile them first (recomp.py compile {d}, or recomp.py all)")
            if objcache.summary(why):
                print(f"{os.path.basename(d)}: {objcache.summary(why)}")
            return False
    return link(dirs, exe, rt_dir)


def module_paths(exefs):
    """name -> module file, for the ExeFS's modules and dump/nro's NROs (placing new NROs)."""
    nros = nro_modules()
    MODULES.update(nros)
    return {name: os.path.join(NRO_DIR, name + ".nro") if name in nros else os.path.join(exefs, name) for name in MODULES}


def check(exefs, mods=None):
    """The imports no module exports and the runtime does not implement, listed before
    anything is compiled. mods: the modules, if loaded already (name -> Module)."""
    mods = mods or {name: Module(path) for name, path in module_paths(exefs).items()}
    return modcache.report_imports(mods, hle_names(), os.path.join(ROOT, "build", "imports.unresolved.txt"))


def build_all(exefs, out, jobs, compile_c=True, gen_jobs=None):
    """Every module's C first, then every module's files in one pool (compile_dirs), then the link: once the C is there,
    what is left to compile is known, and the progress bar's time left (progress.Build) can say
    how long it takes. compile_c False (--generate-only): the C only. gen_jobs (--gen-jobs): how many
    processes write the C when that is fewer than `jobs` (a writer holds more memory than a compiler
    of a usual file: tools/build_game.py gives the compilers more, within tools/ladder.py's budget)."""
    if not compile_c and not occ_build.linux():
        os.environ["SSBU_OCC"] = "0"   # (the C alone, for another platform's build: all of it)
    gen = max(1, min(jobs, gen_jobs or jobs))
    ladder.settings()   # (SSBU_COMPILE_LIMIT, SSBU_OPTNONE_ABOVE, SSBU_LONGEST_FIRST: one that is not a number stops the build now)
    paths = module_paths(exefs)
    mods = {name: boot_module(path) if name in BOOT_MODULES else Module(path) for name, path in paths.items()}
    check(exefs, mods)
    targets = {name: os.path.join(out, "nro", name) if os.path.dirname(nso) == NRO_DIR else os.path.join(out, name)
               for name, nso in paths.items()}

    def current_now(names):
        if not any(modcache.build_info(targets[name]) for name in names):
            return False   # (a first build)
        known = module_fingerprints(names)
        return any(c_current(targets[name], mods[name].build_id, name, known[name]) for name in names)
    occ_build.stay_on_clang(mods, current_now, out=out)
    occ_build.prepare()
    shown = progress.Build(min(jobs, 16), compile=compile_c, link=progress.LINK if compile_c else None)
    known = module_fingerprints(mods)   # (each module's fingerprint, and the older one its stamp may hold)
    fps = {name: f for name, (f, _older) in known.items()}

    def stale(target):   # (for the bar; none when the C is compiled elsewhere: --generate-only)
        return [(t[0], t[3]) for t in stale_files(target)] if compile_c else []
    generate, again, code = False, 0, 0
    for name, mod in mods.items():
        current = c_current(targets[name], mod.build_id, name, known[name]) and not (compile_c and c_needed(targets[name]))
        generate |= not current
        code += mod.text.end - mod.text.mem
        again += 0 if current else mod.text.end - mod.text.mem
        shown.module(name, (mod.text.end - mod.text.mem) // 4, stale(targets[name]) if current else None)
    ours = bool(occ_build.mode())
    clean = tidy.from_env(ROOT if compile_c else None)
    if compile_c or sys.platform == "darwin":   # (now that it is known who compiles the game, and how much of it: tools/disk_room.py)
        disk_room.before_build(again / max(1, code), not ours, clean.objects, ROOT)
    build_ids = {name: mod.build_id for name, mod in mods.items()}
    # (for the modules whose C is generated again; the names come from the boot modules, 13.0.5's,
    # so a module whose C is current has them already)
    imports = kept_imports(mods, known) if generate else {}
    boot = {name: mod for name, mod in mods.items() if name in BOOT_MODULES}
    del mods   # (the compilers want the memory)
    exe = os.path.join(out, "ssbu.exe")
    with progress.Line(shown.status, title=f"building {os.path.basename(exe)}" if compile_c else "writing the game's C"):
        reused = 0

        def written(name):
            if not compile_c:
                modcache.write_stamp(targets[name], build_ids[name], MODULES[name], name, fps[name])
            shown.written(name, stale(targets[name]))
            shown.end("gen", name)
            if not ours:
                clean.written(targets[name])
        # (SSBU_PARALLEL_GEN, on unless 0) The fighters' modules (dump/nro: ~100 small ones, and a few with one very long
        # function, which one process writes for minutes) are written several at a time, each by a process of its own
        # with 2 workers, instead of one after the other with every worker waiting for the slowest file. The C written
        # is the same: each module's is made from that module alone, by the same code.
        # (SSBU_OCC: a plugin too, and each fighter by one process, with no workers of its own to start)
        pool, waiting, own_way = None, {}, plugin_modules()   # (a plugin is written its own way: one at a time, as before)
        occ = bool(occ_build.mode())
        for name, nso in gen_order(paths, () if occ else own_way):
            target, build_id, base = targets[name], build_ids[name], MODULES[name]
            current = c_current(target, build_id, name, known[name]) and not (compile_c and c_needed(target))
            # An up-to-date fighter is not named on the bar. A plugin build links every module, but
            # only the ones whose hooks changed (main, the shared lua, the mod's own plugin) are rewritten.
            if not current:
                if parallel_gen() and gen >= 4 and os.path.dirname(nso) == NRO_DIR and (occ or name not in own_way):
                    if pool is None:
                        from concurrent.futures import ProcessPoolExecutor
                        pool = ProcessPoolExecutor(min(gen, 16) if occ else max(2, min(gen, 16) // 2))
                    # (mostly our own compiler's: a module is a second or two of one process, a plugin a few more)
                    waiting[name] = pool.submit(_generate, (nso, target, 1 if occ and occ_build.fingerprint_tag(name) else 2, 40000, imports))
                    continue
                shown.begin("gen", name)
                mod = boot.pop(name, None) or Module(nso)
                module_image(nso, mod)
                build(nso, target, gen, 40000, imports, mod)
                del mod
            else:
                module_image(nso, boot.pop(name, None))
                print(f"{name}: C up to date (build id {build_id[:16]}, same tools)")
                reused += 1
            written(name)
        try:
            for name, job in waiting.items():   # (in the build's order: the bar names each as it is waited for)
                shown.begin("gen", name)
                sys.stdout.write(job.result())
                written(name)
        finally:
            if pool is not None:
                pool.shutdown(wait=True, cancel_futures=True)
        print(f"{reused} of {len(paths)} modules reused without generating their C again")
        if not compile_c:
            print(f"the C of {len(paths)} modules is in {out} (--generate-only: not compiled here)")
            return True
        return compile_and_link(paths, targets, build_ids, fps, jobs, shown, exe, out, clean)


def early_shaders():
    """(SSBU_SHADERS_EARLY=1, tools/build_game.py's for a first install that prepares the shaders next) The link, the new
    library's first load and the plugins' test boot leave most processors idle for the better part of a minute: the
    shaders' list and the known ones (tools/shader_aot.py --early) are made meanwhile, at idle priority. The
    installer's own run waits for this one and goes on from what it made. Never a reason to fail a build."""
    if os.environ.pop("SSBU_SHADERS_EARLY", "") != "1" or sys.platform != "win32":
        return
    import subprocess
    try:
        with open(os.path.join(ROOT, "build", "shaders_early.log"), "w", encoding="utf-8") as log:
            subprocess.Popen([sys.executable, os.path.join(ROOT, "tools", "shader_aot.py"), "--early", "--priority", "low"], cwd=ROOT,
                             stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                             env=dict(os.environ, PYTHONIOENCODING="utf-8"), creationflags=0x00000040)   # (IDLE_PRIORITY_CLASS)
    except OSError as e:
        print(f"(the shaders are not begun beside the link: {e})")


def compile_and_link(paths, targets, build_ids, fps, jobs, shown, exe, out, clean):
    """build_all's compile and link, once every module's C is written: every module's stale files in one pool, each
    module's stamp (fps) as soon as its files are compiled, then the link. (A function of its own, out of the
    generator's fingerprint: modcache.DRIVER_ONLY.) clean: the build's tidy.Tidy, which gives back the disk on the way."""
    import cc
    plugins, left_out = plugin_modules(), []
    # (one pace and one report for the whole build)
    steps = ladder.Ladder(progress.level_cost, "clang-cl", memory=ladder.memory_setting(), others=cc.others() if sys.platform == "win32" else None)

    def not_compiled():   # (another compiler than OpenSmash's own that crashed: build_game.py gets ours, and runs this again)
        if steps.gave_up and steps.others:
            sys.stdout.flush()
            raise SystemExit(cc.COMPILER_CRASHED)
        return False
    try:
        clean.all_written()
        clean.wait()
        # every module's files in one pool, the longest first (module after module with SSBU_ONE_QUEUE=0);
        # each module's stamp as soon as its files are compiled
        names = {targets[name]: name for name in paths}

        def fatal(d):
            return names[d] not in plugins

        def stamp(d):
            modcache.write_stamp(d, build_ids[names[d]], MODULES[names[d]], names[d], fps[names[d]])
            clean.finished(d)
        if one_queue():
            failed = compile_dirs(list(names), min(jobs, 16), shown, steps, fatal=fatal, done=stamp, longest=True, made=clean.compiled)
        else:
            failed = []
            for d in names:
                failed += compile_dirs([d], min(jobs, 16), shown, steps, fatal=fatal, done=stamp, made=clean.compiled)
                if failed and fatal(failed[-1]):
                    break
        for d in failed:
            if names[d] not in plugins:
                return not_compiled()
            # (a mod's plugin that doesn't compile: the game is built without it, not stopped)
            print(f"{names[d]}: this plugin did not compile (above): the game is built without it, so its mod's "
                  "moves or character won't work - send the message above to OpenSmash")
            left_out.append(names[d])
        shown.begin("link")
        early_shaders()
        clean.finish()
        import cc
        try:
            ok = link([t for n, t in targets.items() if n not in left_out], exe, steps=steps)
        except cc.LinkFailed as e:   # (its text without a traceback, and an exit code of its own: tools/build_game.py)
            sys.stdout.flush()
            print(e, file=sys.stderr, flush=True)
            import objcheck
            made_again = objcheck.forget(str(e), MODULES, targets) or objcheck.AGAIN in str(e)
            raise SystemExit(cc.LINK_AGAIN if made_again else cc.LINK_FAILED)
        shown.end("link")
        return ok or not_compiled()
    finally:
        clean.finish()
        steps.end(out)


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


if __name__ == "__main__":
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    cmd, nso = sys.argv[1], sys.argv[2]
    GAME_DLL = "--game-dll" in sys.argv
    if cmd == "coverage":
        coverage(nso, int(arg("--jobs", "20")))
    elif cmd == "emit":
        roots = [int(r, 16) for r in arg("--roots", "").split(",") if r]
        emit(nso, roots, arg("--out"), int(arg("--depth", "8")), int(arg("--sample", "0")))
    elif cmd == "image":
        image(nso, arg("--out"))
    elif cmd == "build":
        imports = None
        if any(kind in EXACT_CALLEES for kind, _a in hook_list()):   # (this module's import stubs: hook_imports)
            exefs = arg("--exefs", os.path.join(ROOT, "dump", "exefs"))
            if not all(os.path.isfile(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")):
                sys.exit(f"tools/hooks.txt has exact-callees (or hookable functions, which are exact-callees too), and "
                         f"finding the import stubs bound to them needs "
                         f"main, subsdk0 and sdk: not all in {exefs} (--exefs <dir>)")
            imports = hook_imports({n: Module(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")})
        build(nso, arg("--out"), int(arg("--jobs", "20")), int(arg("--per-file", "40000")), imports)
    elif cmd in ("compile", "link") and sys.platform == "darwin":
        sys.exit(f"recomp.py {cmd} builds with clang-cl, for Windows: on macOS, tools/mac/build_mac.py compiles and links")
    elif cmd == "compile":
        sys.exit(0 if compile_dir(nso, int(arg("--jobs", "16"))) else 1)
    elif cmd == "link":
        sys.exit(0 if link_compiled(arg("--dirs").split(","), arg("--out"), arg("--rt", None)) else 1)
    elif cmd == "all":
        # (on macOS the C is compiled by tools/mac/build_mac.py, the compiling and linking here being clang-cl's)
        compile_c = "--generate-only" not in sys.argv and sys.platform != "darwin"
        sys.exit(0 if build_all(nso, arg("--out"), int(arg("--jobs", "20")), compile_c,
                                int(arg("--gen-jobs", "0")) or None) else 1)
    elif cmd == "check":
        check(nso)
    elif cmd == "wrap-sig":   # (an address, or for HLE_WRAP_EXPORT the exported name)
        m = Module(nso)
        if re.fullmatch(r"(?:0x)?[0-9a-fA-F]+", sys.argv[3]):
            a = int(sys.argv[3], 16)
            off = a - base_of(nso)
        else:
            off = next((v for n, v, _s, info, _x in m.exports if n == sys.argv[3] and info & 0xF == 2), None)
            if off is None:
                sys.exit(f"{nso} exports no function named {sys.argv[3]}")
            a = base_of(nso) + off
        sizes = dict(load(nso)[2])
        if off not in sizes:
            sys.exit(f"{a:x} is not a function start in {nso}")
        print(signature_comment(signature(m, off, sizes[off])))
    else:
        sys.exit(__doc__)
