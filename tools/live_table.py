#!/usr/bin/env python3
"""Mods for a game that is already open: its file table and search section as they are in the game's memory, with the mods'
files and directories added (runtime/hle_open_add.c writes the first and takes the second).

  live_table.py <the game's folder> <work folder> <where the data go> <where the game's files start>

<work>/mods.txt    the mods folders: "s <name>" there when the game started, "l <name>" added since, "n <name>" to add now
<work>/table.bin   the file table as the game's memory has it (ARCropolis' additions in it), laid out as data.arc's
<work>/search.bin  the search section, the same
gives
<work>/new_table.bin, new_search.bin   both with the mods' entries at the end of each table: no entry the game has moves
<work>/new_data.bin   the new files' data: the table has them from <where the data go> in data.arc on, past its end
                      (runtime/hle_fs.c reads this file there; a folder's offset counts from where the game's files start)
<work>/new_texts.bin  the .xmsbt files' texts by label
<work>/new_reads.txt  the files the game has that the mods replace, for ARCropolis' callbacks:
                      "f <hash40> <size> <file>", music "m <hash40> <size> <sd:/ultimate/mods/...>"
<work>/new_wait.txt   the game's directories that got files (their numbers): none of them may be loaded as the table changes
                      (the game would not read the new files until it has let go of the directory); "f <number>": a file, the same
<work>/new_files.txt  what was added, and what was left out and why

It ends with code 3, and says why, when a mod can't be added whole to a game that is open (one the game reads as it starts:
its menus, its texts, a plugin that is no moveset's): then a new game takes it in, as before (runtime/hle_swap.c)."""
import os
import re
import struct
import sys
import xml.etree.ElementTree as ET

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import arc as arc_mod  # noqa: E402
import csk  # noqa: E402
import css_layout  # noqa: E402
import mods  # noqa: E402
import motion_list  # noqa: E402
import msbt  # noqa: E402
import prc  # noqa: E402


class NewGame(Exception):
    """Why a mod needs a game started with it."""


# What the game reads for a match or a picture as it comes: a mod's file of these counts from its next read on. The rest
# (menus, texts, parameters, what every fighter shares) is read once, as the game starts.
READ_LATER = re.compile(r"(fighter/(?!common/)|effect/(?!system/)|camera/fighter/|stage/|assist/|item/|pokemon/|boss/|enemy/|sp_enemy/|"
                        r"standard/|snapshot/|finding/|ui/replace(_patch)?/|ui/param/standard/standard_route_|sound/bank/(?!common/|narration/|menu/|system/)|stream:/|prebuilt:/movie/)")
# ... what a mode reads as the player goes into it, once: not while the player is in it
IN_A_MODE = {"ui/param/standard/standard_common.prc",   # (Classic Mode's routes: main 13.0.5, f_71023e8db0)
             "ui/layout/info/info_melee/info_melee/layout.arc"}   # (a match's damage meters)
# ... and what may stay the game's until its next start: nothing is missing without it
CAN_WAIT = {"ui/param/database/ui_tips_db.prc"}
# What a match's rules don't count on
SEEN_OR_HEARD = re.compile(r"(camera|effect|sound|ui)/")
# Folders in a mod that some plugin reads as the game starts (Dionysus' fighters: database/*.json)
AT_START = {"database"}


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
TOPS = {mods.hash40(t) for t in (*mods.TOP, "stream:", "stream:/sound", "stream:/sound/bgm")}   # (directories that only hold others)
ALONE = 0xC00000    # a file info's flags for a file read by itself, not with its directory's folder
COPIED = 0x1400000  # ... for a directory's entry of a file that is another's
ELSEWHERE = 0x100000   # ... whose data are not in its directory's folder: read as one, that folder is only gone through for the others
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
        self.owned_now = []   # [(path index, its info, path, bytes)]: own_file's
        self.longer = []   # the game's directories that got files

    def costume_of(self, path):
        """The new directory of the costume a path is of (fighter/cloud/model/thing/c80/x -> fighter/cloud/c80; camera/fighter/cloud/c80/x
        -> fighter/cloud/camera/c80), or None."""
        m = re.match(r"(camera/)?(fighter/[^/]+)/(?:.*/)?(c\d{2,3})/", path)
        d = self.dir_index(mods.hash40(f"{m.group(2)}/{m.group(1) or ''}{m.group(3)}")) if m else None
        return d if d in self.new_dirs else None

    def add_file(self, path, raw):
        """As a table's: why it can't be, or None; a new costume's file in a folder the game doesn't have goes with the costume."""
        why, d = super().add_file(path, raw), self.costume_of(path)
        if why and d is not None and "." in path.rsplit("/", 1)[-1]:
            self.loose.append((d, path, raw))
            why = None
        return why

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
        unplaced = {f[1] for f in files.values()}
        self.commit_owned(folder)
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
            for to in {d, self.costume_of(path)}:
                if to in self.new_dirs and to not in self.based:   # (one the game has gets listed ones only: a portrait, a voice line are read one by one)
                    plans.setdefault(to, []).append(mods.path_hash(path))
        for d, plan in sorted(plans.items()):
            dir_path, name, parent, re1, re2, start, n, cstart, ccount, flags = self.entry("dirs", d, "<QQQ7I")
            old = range(start, start + n)
            if d not in self.new_dirs and (dir_path & mods.LOW40 in TOPS or not plan):
                continue   # (never read as one)
            have = {self.entry("paths", self.entry("infos", i, "<4I")[0], "<Q")[0] & mods.LOW40 for i in old}
            plan = [h for h in dict.fromkeys(plan) if h not in have]
            new_start = self.count("infos")
            # (the game looks for all a directory lists in its folder's data, where a new file isn't: it stops loading anything then)
            elsewhere = ELSEWHERE if self.entry("folder_offsets", dir_path >> 40, "<QIIIII")[2] else 0
            if plan:
                for i in old:   # (its files are in one run: that is made again, longer, at the end)
                    info = self.entry("infos", i, "<4I")
                    moved = self.append("infos", "<4I", *info)
                    at = self.entry("info_indices", info[1], "<2I")
                    if at[1] == i and d not in self.new_dirs:
                        self.put("info_indices", info[1], "<2I", at[0], moved)
                if d not in self.new_dirs:
                    self.longer.append(d)
            for h in plan:
                f = files.get(h) or self.file_of(self.path_index_of(h))
                if f is None:
                    self.notes.append(f"{hex(h)}: listed in a new directory, but the mod doesn't have it")
                    continue
                info = self.append("infos", "<4I", f[0], f[1], f[2], (f[3] if h in files else f[3] | COPIED) | elsewhere)
                if f[1] in unplaced:   # (a new file's own entry is the one in its directory)
                    unplaced.remove(f[1])
                    self.put("info_indices", f[1], "<2I", NO_DIR, info)
            if self.count("infos") != new_start:
                self.put("dirs", d, "<QQQ7I", dir_path, name, parent, re1, re2, new_start, self.count("infos") - new_start, cstart, ccount, flags)
        self.new_files, self.loose, self.listed, self.shares = {}, [], {}, {}
        self.slots = {}   # (a slot has the files config.json gives it, as with ARCropolis)
        super().commit_files()

    def own_file(self, path, raw):
        """A costume's file that is another's, made its own (ARCropolis unshares it as the game starts): the path's entry in
        its directory is a file read by itself. False when that can't be: the others have it from this path."""
        self.unshare(None, None)   # (builds path_infos)
        p = self.path_index(path)
        if p not in self.path_infos:
            return False
        d, i = self.path_infos[p]
        _p, ii, to_data, fflags = self.entry("infos", i, "<4I")
        full = self.entry("paths", p, "<Q")[0]
        if ii != full >> 40 or fflags & mods.REGIONAL_INFO:
            return False
        if self.entry("info_to_datas", to_data, "<3I")[0] == self.entry("dirs", d, "<Q")[0] >> 40:
            return False   # (its data are in its directory's own folder, read as one)
        self.owned_now.append((p, i, path, raw))
        return True

    def commit_owned(self, folder):
        for p, i, path, raw in self.owned_now:
            stored = mods.game_compress(raw)
            data = self.append("datas", "<4I", 0, len(stored), len(raw), 3)
            to_data = self.append("info_to_datas", "<3I", folder, data, mods.OWN_FILE)
            ii = self.append("info_indices", "<2I", NO_DIR, i)
            self.put("infos", i, "<4I", p, ii, to_data, own_flags(path))
            self.put("paths", p, "<Q", self.entry("paths", p, "<Q")[0] & mods.LOW40 | ii << 40)
            self.added.setdefault(folder, []).append((data, stored, len(raw), 3))
        self.owned_now = []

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
    """[(data.arc path, file)] of a mod's folder, its patches too."""
    out = []
    for base, dirs, names in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if not d.startswith("."))
        rel = os.path.relpath(base, folder).replace("\\", "/")
        if rel == "." or rel.split("/")[0].lower() not in mods.TOP:
            if rel != ".":
                dirs[:] = []
            continue
        for n in sorted(names):
            if not n.startswith("."):
                out.append((mods.arc_path(rel + "/" + n).lower(), os.path.join(base, n)))
    return out


def texts_of(sources, log=print, session_key=None, borrowed_root=None):
    """The texts .xmsbt files set, by label: label, 0, the text's size (u32), the text (UTF-16 and its 0)."""
    import mod_share
    out = {}
    broot = os.path.abspath(borrowed_root) + os.sep if borrowed_root else None
    for src in sources:
        try:
            with open(src, "rb") as f:
                raw = f.read()
            if session_key is not None and broot and os.path.abspath(src).startswith(broot):
                raw = mod_share.session_xor(session_key, 0, raw)
            entries = msbt.read_xmsbt(raw)
        except (msbt.Error, ValueError, ET.ParseError, OSError) as e:
            log(f"{os.path.basename(src)} left out: {e}")
            continue
        for label, text in entries:
            out[label] = text if isinstance(text, bytes) else text.encode("utf-16-le") + b"\0\0"
    return b"".join(label.encode() + b"\0" + struct.pack("<I", len(t)) + t for label, t in out.items())


def borrowed_mod_config(borrowed_base, names, session_key):
    """Merge ARCropolis config.json files from encrypted temporary session mods in RAM."""
    import json
    import mod_share
    out = {"new-dir-infos": [], "new-dir-infos-base": {}, "share-to-vanilla": {}, "share-to-added": {}, "new-dir-files": {},
           "unshare-blacklist": [], "new-fighters": {}}
    for name in names:
        mod_dir = mod_share.borrow_dir(borrowed_base, name)
        path = mod_share.borrow_file(mod_dir, "config.json")
        if not path.is_file():
            continue
        try:
            raw = mod_share.session_xor(session_key, 0, path.read_bytes())
            cfg = json.loads(raw.decode("utf-8-sig"))
        except (OSError, ValueError) as e:
            raise mods.Error(f"{name}: its config.json can't be read ({e})")
        out["new-dir-infos"] += [d for d in cfg.get("new-dir-infos", []) if d not in out["new-dir-infos"]]
        out["unshare-blacklist"] += [p for p in cfg.get("unshare-blacklist", []) if p not in out["unshare-blacklist"]]
        out["new-dir-infos-base"].update(cfg.get("new-dir-infos-base", {}))
        out["new-fighters"].update(cfg.get("new-fighters", {}))
        for key in ("share-to-vanilla", "share-to-added", "new-dir-files"):
            for k, v in (cfg.get(key) or {}).items():
                have = out[key].setdefault(k, [])
                have += [x for x in ([v] if isinstance(v, str) else v) if x not in have]
    return out


class Mod:
    """A mod to add: its files by data.arc path, its patches by the file they are for."""

    def __init__(self, top, name, session_key=None):
        self.name = name
        self.encrypted = session_key is not None
        self.files, self.patches, self.texts, self.motions = {}, {}, [], {}
        self.rel_map = {}
        if self.encrypted:
            import json
            import mod_share
            mod_dir = mod_share.borrow_dir(top, name)
            meta_path = mod_dir / "m.dat"
            if not meta_path.is_file():
                raise NewGame(f"{name} is not in the session folder")
            self.folder = str(mod_dir)
            meta = json.loads(mod_share.session_xor(session_key, 0, meta_path.read_bytes()).decode("utf-8"))
            self.top_entries = {rel.split("/")[0].lower() for rel in meta.get("files", [])}
            pairs = []
            for rel in sorted(meta.get("files", [])):
                if "/" not in rel or rel.split("/")[0].lower() not in mods.TOP:
                    continue
                if any(part.startswith(".") for part in rel.split("/")):
                    continue
                arc_p = mods.arc_path(rel).lower()
                src = str(mod_share.borrow_file(mod_dir, rel))
                self.rel_map[src] = rel
                pairs.append((arc_p, src))
        else:
            self.folder = os.path.join(top, *name.split("/"))
            if not os.path.isdir(self.folder):
                raise NewGame(f"{name} is not in the mods folder")
            self.top_entries = {n.lower() for n in os.listdir(self.folder)}
            pairs = mod_files(self.folder)
        for path, src in pairs:
            base, region = mods.strip_region(path)
            stem, ext = os.path.splitext(base)
            if region and region != mods.GAME_REGION:
                continue
            if ext == ".xmsbt":
                self.texts.append(src)
            elif ext in mods.PATCHES:
                self.patches.setdefault(stem + mods.PATCHES[ext], []).append(src)
            elif region:
                raise NewGame(f"{name}: {path} is one region's")
            elif base.endswith("/motion_list.yml"):
                self.motions[stem + ".bin"] = src
            else:
                self.files[path] = src


def moveset(mod, session_key=None):
    """Whether the mod's code brings a fighter of its own. Only a moveset's can start in a game that is open: any other plugin may
    count on the game's start."""
    if getattr(mod, "encrypted", False) and session_key is not None:
        import mod_share
        nro = str(mod_share.borrow_file(mod.folder, "plugin.nro"))
    else:
        nro = os.path.join(mod.folder, "plugin.nro")
    if not os.path.isfile(nro):
        return False
    with open(nro, "rb") as f:
        code = f.read()
    if session_key is not None:
        # Borrowed plugin.nro is stored encrypted. Inspect the same bytes as
        # the runtime loader, leaving the session copy untouched on disk.
        import mod_share
        code = mod_share.session_xor(session_key, 0, code)
    if b"smashline_" not in code:
        raise NewGame(f"{mod.name}: its plugin is no moveset's")
    return b"add_chara_db_entry_info" in code


def screen_tiles(folders):
    """How many tiles the select screen of the open game has: its arrangement in the first of these folders that has one (the
    one made for the game's start, else a mod's own), else the game's."""
    for folder in folders:
        try:
            with open(os.path.join(folder, *css_layout.ARRANGEMENT.split("/")), "rb") as f:
                rows = [v for _key, (kind, v) in prc.read(f.read())[1] if kind == prc.LIST]
            return len(rows[0])
        except (OSError, IndexError, prc.Error, ValueError, struct.error):
            continue
    return css_layout.GAME_TILES


def fighters_on(tree, running):
    """The fighters mods have on the open game's select screen: what their plugins added (dump/skyline/csk.json, the mods added
    since too; an order of -1 has no tile), or one a plugin where that is more."""
    entries = [e for e in csk.load(tree.root) if e.get("kind") == "ui_chara_db" and (e.get("set") or {}).get("disp_order", [0, 0])[1] != -1]
    return max(len(entries), len(mods.new_characters(tree, running)[0]))


def check(tree, new, running, tiles, session_key=None):
    """What says at once that a mod needs a new game. tiles: how many the select screen has."""
    fighters = 0
    for mod in new:
        for n in getattr(mod, "top_entries", ()):
            if n in AT_START:
                raise NewGame(f"{mod.name}: its {n} folder is read as the game starts")
        fighters += moveset(mod, session_key)
        for paths in (mod.files, mod.motions, mod.patches):
            for path in paths:
                if not READ_LATER.match(path) and path not in CAN_WAIT | IN_A_MODE and (path.split("/")[0] == "ui" or paths is not mod.files):
                    raise NewGame(f"{mod.name}: {path} is read as the game starts")
    if fighters and css_layout.GAME_TILES - mods.GAME_ROOM + fighters_on(tree, running) + fighters > tiles:
        raise NewGame("the select screen has no tile left")


def missing_shares(table, config, new):
    """mods.missing_shares for these mods: a file config.json lists for a new costume that nothing brings is the game's c00."""
    shared = {t for key in ("share-to-vanilla", "share-to-added") for v in config[key].values() for t in v}
    shipped = {path for mod in new for paths in (mod.files, mod.motions) for path in paths}
    n = 0
    for files in config["new-dir-files"].values():
        for path in files:
            low = path.lower()
            if path in shared or low in shipped or mods.HASHED_LEAF.match(path):
                continue
            m = mods.SLOT.search(low)
            source = low[:m.start()] + "/c00/" + low[m.end():] if m and int(m.group(1)) >= 8 else None
            if source and table.path_index(source) is not None and table.path_index(low) is None:
                config["share-to-vanilla"].setdefault(source, []).append(path)
                shared.add(path)
                n += 1
    return n


def for_its_costumes(table, path, data, costumes):
    """A mod's file over one the game's costumes read with one costume's folder (seen: Vegito's cameras over Captain Falcon's
    c00). What is only seen or heard stays the game's for those, and the mod's costumes that share it get the mod's: returned.
    None: it is the mod's for all of them, as in a game that starts with the mod."""
    mine = [t for t in costumes if table.path_index(t) is None]
    return mine if mine and SEEN_OR_HEARD.match(path) and not any([table.add_file(t, data) for t in mine]) else None


def add(root, work, data_at, file_section, log=print):
    tree = mods.Tree(root)
    names = {"s": [], "l": [], "n": []}
    with open(os.path.join(work, "mods.txt"), encoding="utf-8", errors="surrogateescape") as f:
        for line in f:
            if line.strip():
                names[line[0]].append(line[2:].rstrip("\r\n"))
    running = [n for n in names["s"] + names["l"] if not n.startswith(".")]
    run = os.path.dirname(os.path.abspath(work))
    temporary = os.path.basename(run) == "borrowed"
    session_key = None
    if temporary:
        import mod_share
        session_key = mod_share.session_key_bytes()
        run = os.path.dirname(run)
    borrowed = os.path.join(run, "borrowed")
    borrowed_prefix = os.path.abspath(borrowed) + os.sep
    normal = tree.mods
    new = [Mod(borrowed if temporary else tree.mods, n, session_key=session_key if temporary else None) for n in names["n"]]
    check(tree, new, running, screen_tiles([os.path.join(run, "characters")]   # (runtime/hle_fs.c fs_run_folder)
                                           + [os.path.join(normal, *n.split("/")) for n in reversed(running)]), session_key)
    with open(os.path.join(work, "table.bin"), "rb") as f:
        table = LiveTable(MemoryArc(f.read(), file_section))
    with open(os.path.join(work, "search.bin"), "rb") as f:
        search = memory_search(f.read())
    before = {n: table.count(n) for n in mods.TABLES}
    mods.ONE_SLOT_PLUGIN = True   # (the plugins run: a costume's own effect file goes in as ARCropolis adds it)
    config = borrowed_mod_config(borrowed, names["n"], session_key) if temporary else mods.mod_config(tree, names["n"])
    if config["new-fighters"]:
        raise NewGame("a fighter under a name of its own")
    shares = missing_shares(table, config, new)
    table.use_config(config)
    added, left, reads, image = [], [], [], None

    def others(path):
        """The mods running that have this file or a patch for it, in order: [(kind, file)]."""
        out = []
        stem, ext = os.path.splitext(path)
        rel_path = path.replace("stream:/", "stream;/")
        for n in running:
            if session_key is not None:
                bdir = mod_share.borrow_dir(borrowed, n)
                if (bdir / "m.dat").is_file():
                    at = str(mod_share.borrow_file(bdir, rel_path))
                    if os.path.isfile(at):
                        out.append(("whole", at))
                    for e, of in mods.PATCHES.items():
                        src = str(mod_share.borrow_file(bdir, os.path.splitext(rel_path)[0] + e))
                        if of == ext and os.path.isfile(src):
                            out.append(("patch", src))
                    continue
            at = os.path.join(normal, *n.split("/"), *rel_path.split("/"))
            if os.path.isfile(at):
                out.append(("whole", at))
            for e, of in mods.PATCHES.items():
                src = os.path.splitext(at)[0] + e
                if of == ext and os.path.isfile(src):
                    out.append(("patch", src))
        return out

    def original(path):
        nonlocal image
        if image is None:
            image = mods.RomfsImage(tree.vanilla_cfg)
            at = next(o for p, o, s in mods.romfs_entries(image) if p == "data.arc")
            table.arc.read = lambda off, n: image.read(at + off, n)
        return table.original(*table.file_targets(path)[0])

    def is_encrypted_src(src):
        return session_key is not None and os.path.abspath(src).startswith(borrowed_prefix)

    def read(src):
        with open(src, "rb") as f:
            raw = f.read()
        return mod_share.session_xor(session_key, 0, raw) if is_encrypted_src(src) else raw

    content = {}   # path -> (file, bytes or None: the file's own); a later mod's wins
    for mod in new:
        for path, src in mod.files.items():
            content[path] = (src, None)
        for path, src in mod.motions.items():   # (ARCropolis makes the .bin of the text, also where both are there)
            try:
                content[path] = (src, motion_list.make(read(src).decode("utf-8")))
            except (motion_list.Error, UnicodeDecodeError) as e:
                if path not in mod.files:
                    raise NewGame(f"{mod.name}: {path} can't be made of its text ({e})")
                left.append((path[:-3] + "yml", f"the .bin beside it is used ({e})"))
    shared_from = {t.lower(): s.lower() for key in ("share-to-vanilla", "share-to-added") for s, ts in config[key].items() for t in ts}
    shares_of = {}
    for t, s in shared_from.items():
        shares_of.setdefault(s, []).append(t)
    patches = {}
    for mod in new:
        for path, sources in mod.patches.items():
            patches.setdefault(path, []).extend(sources)
    for path, sources in patches.items():
        if path in CAN_WAIT:
            left.append((path, "from the game's next start on"))
            continue
        have = others(path)
        src, raw = content.get(path, (None, None))
        if raw is None:
            whole = src or next((f for kind, f in reversed(have) if kind == "whole"), None)
            of = path if table.file_targets(path) else shared_from.get(path)   # (a new costume's: the file it would share)
            if whole is None and (of is None or not table.file_targets(of)):
                left.append((path, "a patch for a file the game doesn't have"))
                continue
            raw = read(whole) if whole else original(of)
        for patch in [f for kind, f in have if kind == "patch"] + sources:
            try:
                raw = prc.patch_bytes(raw, read(patch), xml=patch.lower().endswith("xml"))
            except (prc.Error, ValueError, struct.error, ET.ParseError) as e:
                left.append((path, f"{os.path.basename(patch)} can't be merged ({e})"))
        content[path] = (sources[-1], raw)

    def same(h):
        """The file these mods have at a path, by its hash, to tell whether all who share a file get one and the same."""
        path = by_hash.get(h)
        if path is None:
            return None
        src, raw = content[path]
        return raw if raw is not None else read(src)
    by_hash = {mods.path_hash(p): p for p in content}
    replaced = 0
    for path, (src, raw) in sorted(content.items()):
        if path in CAN_WAIT and raw is None:
            left.append((path, "from the game's next start on"))
        elif path.startswith("stream:/"):
            if any(kind == "whole" for kind, _f in others(path)):
                left.append((path, "another mod has it"))
                continue
            owner_mod = next(m for m in reversed(new) if m.files.get(path) == src)   # (a pack's part is "Pack - Part" there)
            if owner_mod.encrypted:
                sub = "/" + owner_mod.rel_map[src].lstrip("/")
            else:
                rel = os.path.relpath(src, tree.mods).replace(os.sep, "/")
                sub = rel[len(owner_mod.name):]
            reads.append(("m", mods.hash40(path), os.path.getsize(src), "sd:/ultimate/mods/" + owner_mod.name.replace("/", " - ") + sub))
        elif table.path_index(path) is not None:
            if any(kind == "whole" for kind, _f in others(path)) and path not in patches:
                left.append((path, "another mod has it"))
                continue
            if not READ_LATER.match(path) and path not in IN_A_MODE:
                raise NewGame(f"{path} is read as the game starts")
            data = raw if raw is not None else read(src)
            sharers = table.sharers(path) or []
            if len(sharers) > 1 and not all(same(h) == data for h in sharers):
                if table.own_file(path, data):
                    added.append(path)
                    continue
                mine = for_its_costumes(table, path, data, [t for t in shares_of.get(path, ()) if t not in content])
                if mine:
                    added += mine
                    continue
            if raw is not None:   # (made here: kept beside the rest, where the game reads it from)
                src = os.path.join(work, f"made{replaced}.bin")
                with open(src, "wb") as f:
                    f.write(mod_share.session_xor(session_key, 0, raw) if session_key is not None else raw)
            replaced += 1
            kind = "e" if (session_key is not None and (raw is not None or is_encrypted_src(src))) else "f"
            for h in sharers or [mods.path_hash(path)]:
                reads.append((kind, h, len(data), os.path.abspath(src).replace(os.sep, "/")))
        else:
            data = raw if raw is not None else read(src)
            why = table.add_file(path, data)
            if why:
                left.append((path, why))
            else:
                added.append(path)
    table.commit_files()
    with open(os.path.join(work, "new_data.bin"), "wb") as out:
        def place(data, a):
            at = mods.align(out.tell(), a)
            pad = at - out.tell()
            if pad:
                out.write(mod_share.session_xor(session_key, out.tell(), b"\0" * pad) if session_key else b"\0" * pad)
            out.write(mod_share.session_xor(session_key, at, data) if session_key else data)
            return data_at + at

        def alias(*_):
            raise mods.Error("a folder the game has was to be laid out again")
        table.owned = {}   # (new folders only: the game's own files are not laid out here)
        table.rebuild_folders(alias, place)
        tail_pad = mods.align(out.tell(), 16) - out.tell()
        if tail_pad:
            out.write(mod_share.session_xor(session_key, out.tell(), b"\0" * tail_pad) if session_key else b"\0" * tail_pad)
    for path in table.path_names:
        search.add_file(path)
    for like in table.like_paths:
        search.add_like(*like)
    for name, data in (("new_table.bin", table.to_bytes()), ("new_search.bin", search.to_bytes()),
                       ("new_texts.bin", texts_of([t for mod in new for t in mod.texts], log, session_key=session_key, borrowed_root=borrowed if temporary else None)),
                       ("new_reads.txt", "".join(f"{k} {h:x} {size} {at}\n" for k, h, size, at in dict.fromkeys(reads)).encode("utf-8", "surrogateescape"))):
        with open(os.path.join(work, name), "wb") as f:
            f.write(data)
    with open(os.path.join(work, "new_wait.txt"), "w") as f:
        f.write("".join(f"{n}\n" for n in table.longer) + "".join(f"f {table.path_index(p)}\n" for p in sorted(IN_A_MODE & content.keys())))
    if not temporary:
        with open(os.path.join(work, "new_files.txt"), "w", encoding="utf-8", errors="replace") as f:
            f.write("".join(f"+ {p}\n" for p in added) + "".join(f"= {at}\n" for _k, _h, _s, at in reads)
                    + "".join(f"- {p}: {why}\n" for p, why in left) + "".join(f"# {n}\n" for n in table.notes))
    if image is not None:
        mods.close_image(image)
    log(f"{len(added)} files added, {len(reads)} replaced, {len(left)} left out, {shares} of the game's c00 for ones listed only; "
        + ", ".join(f"{n} +{table.count(n) - before[n]}" for n in mods.TABLES))


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    try:
        add(sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]))
    except (NewGame, mods.Error, OSError, ValueError, struct.error) as e:
        print(f"this mod needs the game started with it: {e}", flush=True)
        sys.exit(3)
