#!/usr/bin/env python3
"""Which of the game's functions clang copied into their callers, still known once the generated C is gone.

A plugin's function hook is patched into the function's start when the game starts (runtime/hle_detour.c). Where clang
copied that function into a caller of the same file, the patch does not reach the copy, so the module has to be written
again with the function behind its dispatcher (tools/skyline.py copied_hooks). skyline.py finds that out by compiling
the file again with -Rpass=inline, for which it needs the C - and "Save disk space" removes the C once it is compiled
(tools/trim.py). Until 0.6.4-rc.4 the check then found no C and said that nothing was copied.

So trim.py writes here, before the C goes, who calls whom inside each file (calls.json.gz beside the objects: a few
bytes a call, nothing is compiled for it). The answer is then read from the objects, which stay: every function is a
section of its own there, so a call that was not copied is a relocation against the called function. A caller with fewer
of them than its C has calls had one copied (or merged or dropped: told apart from the object alone it cannot be, and
the answer is "copied" then - one update too many is harmless, a hook that misses calls is not).

Our own compiler (tools/occ_build.py) copies nothing into a caller, and writes no C to lose: its functions are not here."""
import gzip
import json
import os
import re
import struct
import zlib

RECORD = "calls.json.gz"
VERSION = 1
# a definition's first line (one the build forwards ends in "}" and is none: no rebuild gives it a dispatcher), or a call
WORD = re.compile(rb"^void f_([0-9a-f]+)(_orig|_body)?\(Cpu \*c\) \{\r?$|\bf_([0-9a-f]+)(?:\(c\)|\))", re.M)


def calls_in(text):
    """{function: {caller: calls}} of a generated file's text (bytes): the functions it defines that others of its
    functions (or they themselves) call. Names as the C has them, without f_: "7100001000", a hook target's own body
    "7100001000_orig"."""
    defined, calls, caller = set(), {}, None
    for m in WORD.finditer(text):
        name, form, called = m.groups()
        if name:
            caller = (name + (form or b"")).decode()
            defined.add(caller)
        elif caller:
            by = calls.setdefault(called.decode(), {})
            by[caller] = by.get(caller, 0) + 1
    return {f: by for f, by in calls.items() if f in defined}


def write(folder, names):
    """The record of a module folder whose generated files are `names`, before its C is removed. A file whose C is gone
    already keeps what an earlier record says of it (a module compiled again in part)."""
    kept, files = load(folder) or {}, {}
    for name in names:
        try:
            with open(os.path.join(folder, name), "rb") as f:
                files[name] = calls_in(f.read())
        except FileNotFoundError:
            if name in kept:
                files[name] = kept[name]
    path = os.path.join(folder, RECORD)
    with gzip.open(path + ".tmp", "wb", 6) as f:
        f.write(json.dumps({"version": VERSION, "files": files}, separators=(",", ":")).encode())
    os.replace(path + ".tmp", path)


def load(folder):
    """{generated file: calls_in} of a module folder, or None without a record, or with one the disk damaged (c_needed in tools/recomp.py
    then writes the module's C again, and tools/trim.py the record)."""
    try:
        with gzip.open(os.path.join(folder, RECORD), "rb") as f:
            saved = json.loads(f.read())
        files = saved["files"] if saved["version"] == VERSION else None
        return files if isinstance(files, dict) else None
    except (OSError, EOFError, zlib.error, ValueError, KeyError, TypeError):   # (zlib's is none of the others: it stopped the build, 0.6.5)
        return None


def object_calls(data):
    """{function: {function: relocations against it}} of a COFF object's code as clang-cl writes it (its names without
    f_); the functions of an object."""
    if data[:4] == b"\0\0\xff\xff":   # (the big-object form: more than 65,279 sections)
        nsec, symptr, nsym = struct.unpack_from("<III", data, 44)
        sec_at, sym_size, sym_form = 56, 20, "<8sIiHBB"
    else:
        _machine, nsec, _time, symptr, nsym, opt, _flags = struct.unpack_from("<HHIIIHH", data, 0)
        sec_at, sym_size, sym_form = 20 + opt, 18, "<8sIhHBB"
    strings, names, starts, i = symptr + sym_size * nsym, {}, {}, 0
    while i < nsym:
        raw, value, sec, typ, _cls, aux = struct.unpack_from(sym_form, data, symptr + sym_size * i)
        if raw[:4] == b"\0\0\0\0":
            at = strings + struct.unpack_from("<I", raw, 4)[0]
            raw = data[at:data.index(b"\0", at)]
        if raw.startswith(b"f_"):
            names[i] = raw.rstrip(b"\0")[2:].decode()
            if typ == 0x20 and sec > 0:
                starts.setdefault(sec, []).append((value, names[i]))
        i += 1 + aux
    out = {}
    for sec, here in starts.items():
        here.sort()
        _n, _vs, _va, _size, _raw, relocs, _ln, nrel, _nln, flags = struct.unpack_from("<8sIIIIIIHHI", data, sec_at + 40 * (sec - 1))
        first = 0
        if flags & 0x01000000 and nrel == 0xFFFF:   # (more than 65,535 relocations: the count is in the first)
            nrel, first = struct.unpack_from("<I", data, relocs)[0], 1
        for _v, n in here:
            out.setdefault(n, {})
        for at, sym, _type in struct.iter_unpack("<IIH", data[relocs + 10 * first:relocs + 10 * nrel]):
            if sym in names:
                owner = here[0][1] if len(here) == 1 else next((n for v, n in reversed(here) if v <= at), None)
                if owner:
                    by = out[owner]
                    by[names[sym]] = by.get(names[sym], 0) + 1
    return out


def among(calls, left, wanted):
    """Those of `wanted` that may sit in a caller as a copy. calls: the file's calls_in; left: its object's
    object_calls. A caller that was itself copied carries what it calls along, so its own copies count too."""
    known = {}

    def copied(f):
        if f not in known:
            known[f] = False   # (a circle of calls: decided by the others)
            known[f] = any(left.get(caller, {}).get(f, 0) < n for caller, n in calls.get(f, {}).items()) \
                or any(copied(caller) for caller in calls.get(f, {}) if caller != f)
        return known[f]
    return {f for f in wanted if copied(f)}


def functions(folder, wanted):
    """Of the functions `wanted` (names without f_), those clang copied into a caller, by the record and the objects;
    None: not known (no record, one that misses a file, or an object that cannot be read)."""
    files = load(folder)
    if files is None:
        return None
    try:
        with open(os.path.join(folder, "manifest.tsv")) as f:
            names = [line.split("\t")[0] for line in f.read().splitlines() if line.strip()]
    except OSError:
        return None
    if any(n not in files for n in names):
        return None
    out = set()
    for name in names:
        here = {f for f in wanted if f in files[name]}
        if not here:
            continue
        try:
            with open(os.path.join(folder, name[:-2] + ".obj"), "rb") as f:
                left = object_calls(f.read())
        except (OSError, struct.error, ValueError, IndexError):
            return None
        out |= among(files[name], left, here)
    return out
