#!/usr/bin/env python3
"""A mod's new files for a game that is already open: its file table and search section as they are in the game's memory,
with the mod's files and directories added (runtime/hle_open_add.c writes the first and takes the second).

  live_table.py <work folder> <mod folder> <where the data go> <where the game's start>

<work>/table.bin   the file table as the game's memory has it (ARCropolis' additions in it), laid out as data.arc's
<work>/search.bin  the search section, the same
gives
<work>/new_table.bin, new_search.bin   both with the mod's entries at the end of each table: no entry the game has moves
<work>/new_data.bin   the new files' data: the table has them from <where the data go> in data.arc on, past its end
                      (runtime/hle_fs.c reads this file there; a folder's offset counts from where the game's files start)
<work>/new_files.txt  what was added, and what was left out and why
"""
import os
import re
import struct
import sys
import xml.etree.ElementTree as ET

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import arc as arc_mod  # noqa: E402
import mods  # noqa: E402
import msbt  # noqa: E402



class MemoryArc(arc_mod.Arc):
    """The table a game has in memory, read as data.arc's (no data behind it: only new files' data are laid out)."""

    def __init__(self, table, file_section=0):
        # (the lookup's own count, before its buckets, stays the game's in ARCropolis' longer one: the paths' is right)
        fs = struct.unpack_from("<22I", table, 0)
        at = 0x58 + table[0x38] * 12
        quick, streams, indices, datas = struct.unpack_from("<4I", table, at)
        at += 16 + quick * 12 + streams * 20 + indices * 4 + datas * 16
        self.t = table[:at] + struct.pack("<I", fs[1]) + table[at + 4:]
        self.file_section = file_section
        self.header = (0,) * 7
        self.read = None
        self.parse()
        if self.extra_at != len(table):
            raise mods.Error(f"the game's file table is {len(table)} bytes, its counts say {self.extra_at}")


NO_DIR = 0xFFFFFF
ALONE = 0xC00000    # a file info's flags for a file read by itself, not with its directory's folder
COPIED = 0x1400000  # ... for a directory's entry of a file that is another's
WHOLE_PAGES = 0x1000   # ... for a file the graphics chip reads where it is: it must start at a 4 KB page, or its pictures fail
WHOLE_PAGE_KINDS = (".nutexb", ".eff", ".bntx", ".arc")   # (as the game's own table has them)


def own_flags(path):
    """The flags of a file a mod adds."""
    return ALONE | (WHOLE_PAGES if path.endswith(WHOLE_PAGE_KINDS) else 0)


class LiveTable(mods.Table):
    """The table of a game that is open, added to as ARCropolis adds a mod's files when the game starts, so the game and
    ARCropolis take them as those: each new file is read by itself (ALONE; all are in one new folder), and a file that is
    another's is an entry with that one's data. No folder the game has is laid out again."""

    def __init__(self, arc):
        super().__init__(arc)
        self.loose = []   # [(directory, path, bytes)]: files no directory lists

    def costume_of(self, path):
        """The new directory of the costume a path is of (fighter/cloud/model/thing/c80/x -> fighter/cloud/c80), or None."""
        m = re.match(r"(fighter/[^/]+)/.*(/c\d{2,3})/", path)
        d = self.dir_index(mods.hash40(m.group(1) + m.group(2))) if m else None
        return d if d in self.new_dirs else None

    def commit_files(self):
        folder = self.append("folder_offsets", "<QIIIII", 0, 0, 0, self.count("datas"), 0, mods.NO_CHILD)
        news = [(d, path, raw) for d in sorted(self.new_files) for path, raw in sorted(self.new_files[d])] + self.loose
        files = {}   # hash40 -> (path index, info index index, info-to-data, flags): the mod's files, then the shared ones
        for _d, path, raw in news:
            h = mods.path_hash(path)
            if h in files:
                continue
            fflags = own_flags(path)
            stored = mods.game_compress(raw)
            data = self.append("datas", "<4I", 0, len(stored), len(raw), 3)
            to_data = self.append("info_to_datas", "<3I", folder, data, mods.OWN_FILE)
            ii = self.append("info_indices", "<2I", NO_DIR, self.count("infos"))
            files[h] = (self.new_path(path, ii), ii, to_data, fflags)
            self.append("infos", "<4I", *files[h])
            self.added.setdefault(folder, []).append((data, stored, len(raw), 3))
        for nh, (np, th) in sorted(self.shares.items()):
            if nh in files or self.path_index_of(nh) is not None:
                continue   # (the mod's own file, or the game's, wins)
            target = files.get(th) or self.file_of(self.path_index_of(th))
            if target is None:
                self.notes.append(f"{np}: the file it shares isn't the game's or the mod's")
                continue
            _p, ii, to_data, fflags = target
            files[nh] = (self.new_path(np, ii), ii, to_data, fflags if fflags & ALONE == ALONE else fflags | COPIED)

        # each directory's files: the ones config.json lists, then the mod's others in its folders
        plans = {d: [h for h, _p in sorted(set(self.listed[d]), key=lambda x: (x[1] or "", x[0]))] for d in self.listed}
        for d, path, _raw in news:
            if d in self.new_dirs:   # (a directory the game has stays as it is: a portrait, a voice line, a route are read one by one)
                plans.setdefault(d, []).append(mods.path_hash(path))
        placed = set()
        for d, plan in sorted(plans.items()):
            dir_path, name, parent, re1, re2, start, n, cstart, ccount, flags = self.entry("dirs", d, "<QQQ7I")
            if d in self.based or d not in self.new_dirs:
                self.notes.append(f"{self.dir_names_new.get(d) or hex(dir_path & mods.LOW40)}: its files are found by name only")
                continue
            new_start = self.count("infos")
            for h in dict.fromkeys(plan):
                f = files.get(h) or self.file_of(self.path_index_of(h))
                if f is None:
                    self.notes.append(f"{hex(h)}: listed in a new directory, but the mod doesn't have it")
                    continue
                info = self.append("infos", "<4I", f[0], f[1], f[2], f[3] if h in files else f[3] | COPIED)
                if f[3] & ALONE == ALONE and f[1] not in placed:   # (the file's own entry is the one in its directory)
                    placed.add(f[1])
                    self.put("info_indices", f[1], "<2I", NO_DIR, info)
            self.put("dirs", d, "<QQQ7I", dir_path, name, parent, re1, re2, new_start, self.count("infos") - new_start, cstart, ccount, flags)
        self.new_files, self.loose, self.listed, self.shares = {}, [], {}, {}
        self.slots = {}   # (a slot has the files config.json gives it, as with ARCropolis)
        super().commit_files()

    def file_of(self, p):
        """(path index, info index index, info-to-data, flags) of a file the game has, by its path index."""
        if p is None:
            return None
        ii = self.entry("paths", p, "<Q")[0] >> 40
        _p, _ii, to_data, fflags = self.entry("infos", self.entry("info_indices", ii, "<2I")[1], "<4I")
        return p, ii, to_data, fflags

    def to_bytes(self):
        """The counts grown where ARCropolis grows them (it asks for the tables' lengths by these): each table's own count, not
        its extra entries' - no matter to the game, which made its pointers to the extra ones when it started."""
        old = struct.unpack_from("<22I", self.head, 0)
        t = bytearray(super().to_bytes())
        fs = list(struct.unpack_from("<22I", t, 0))
        for own, extra in ((6, 19), (7, 20), (8, 21)):
            fs[own] += fs[extra] - old[extra]
            fs[extra] = old[extra]
        struct.pack_into("<22I", t, 0, *fs)
        return bytes(t)


def memory_search(blob):
    s = mods.Search.__new__(mods.Search)
    s.parse(blob)
    return s


def mod_files(folder):
    """[(data.arc path, file)] of a mod's folder."""
    out = []
    for base, dirs, names in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if not d.startswith("."))
        rel = os.path.relpath(base, folder).replace("\\", "/")
        if rel == "." or rel.split("/")[0].lower() not in mods.TOP:
            if rel != ".":
                dirs[:] = []
            continue
        for n in sorted(names):
            if os.path.splitext(n)[1].lower() not in mods.PATCHES and not n.startswith("."):
                out.append(((rel + "/" + n).replace(";", ":").lower(), os.path.join(base, n)))
    return out


def mod_texts(folder, log=print):
    """The texts a mod's .xmsbt files set, by label: label, 0, the text's size (u32), the text (UTF-16 and its 0)."""
    out = {}
    base = os.path.join(folder, "ui", "message")
    for n in sorted(os.listdir(base)) if os.path.isdir(base) else ():
        if not n.lower().endswith(".xmsbt"):
            continue
        try:
            with open(os.path.join(base, n), "rb") as f:
                entries = msbt.read_xmsbt(f.read())
        except (msbt.Error, ValueError, ET.ParseError) as e:
            log(f"{n} left out: {e}")
            continue
        for label, text in entries:
            out[label] = text if isinstance(text, bytes) else text.encode("utf-16-le") + b"\0\0"
    return b"".join(label.encode() + b"\0" + struct.pack("<I", len(t)) + t for label, t in out.items())


class _Tree:
    def __init__(self, folder):
        self.mods = os.path.dirname(os.path.abspath(folder))


def add(work, folder, data_at, file_section, log=print):
    with open(os.path.join(work, "table.bin"), "rb") as f:
        table = LiveTable(MemoryArc(f.read(), file_section))
    with open(os.path.join(work, "search.bin"), "rb") as f:
        search = memory_search(f.read())
    before = {n: table.count(n) for n in mods.TABLES}
    mods.ONE_SLOT_PLUGIN = True   # (the plugins run: a costume's own effect file goes in as ARCropolis adds it)
    table.use_config(mods.mod_config(_Tree(folder), [os.path.basename(os.path.normpath(folder))]))
    added, left = [], []
    for path, src in mod_files(folder):
        if path.startswith("stream:/"):
            left.append((path, "music"))
        elif table.path_index(path) is not None:
            left.append((path, "the game has it"))
        else:
            with open(src, "rb") as f:
                raw = f.read()
            why = table.add_file(path, raw)
            if why and table.costume_of(path) is not None and "." in path.rsplit("/", 1)[-1]:
                table.loose.append((table.costume_of(path), path, raw))
                why = None
            if why:
                left.append((path, why))
            else:
                added.append(path)
    table.commit_files()
    with open(os.path.join(work, "new_data.bin"), "wb") as out:
        def place(data, a):
            at = mods.align(out.tell(), a)
            out.write(b"\0" * (at - out.tell()))
            out.write(data)
            return data_at + at

        def alias(*_):
            raise mods.Error("a folder the game has was to be laid out again")
        table.owned = {}   # (new folders only: the game's own files are not laid out here)
        table.rebuild_folders(alias, place)
        out.write(b"\0" * (mods.align(out.tell(), 16) - out.tell()))
    for path in table.path_names:
        search.add_file(path)
    for like in table.like_paths:
        search.add_like(*like)
    for name, data in (("new_table.bin", table.to_bytes()), ("new_search.bin", search.to_bytes()),
                       ("new_texts.bin", mod_texts(folder, log))):
        with open(os.path.join(work, name), "wb") as f:
            f.write(data)
    with open(os.path.join(work, "new_files.txt"), "w", encoding="utf-8") as f:
        f.write("".join(f"+ {p}\n" for p in added) + "".join(f"- {p}: {why}\n" for p, why in left) + "".join(f"# {n}\n" for n in table.notes))
    log(f"{len(added)} files added, {len(left)} left out; " + ", ".join(f"{n} +{table.count(n) - before[n]}" for n in mods.TABLES))


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    add(sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]))
