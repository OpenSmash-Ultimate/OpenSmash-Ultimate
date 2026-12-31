#!/usr/bin/env python3
"""dump/skyline/same_as_game.txt: the turned-on mods' files that change a match but are just as the game has them.

Online, two games whose mods change the game in different ways don't play a match (runtime/mod_play.h). A mod often brings a
file the game already has, unchanged - a stage's new look comes with the stage's own collisions and parameters - and such a
file changes nothing: the runtime leaves out the ones listed here. A line is one number, of the file's path and its content
(key), so a file changed afterwards is counted again by itself.

A skin in a costume slot of its own (c08 and up) brings the fighter's small parameters of a slot along (update.prc, ik.prc,
flip.prc, scharge.prc: the game's eight slots have the same ones, but for Joker's c06-c07 and Olimar's c04-c07, whose lists of
bones differ). The game has no file of that path, so it is compared with the fighter's own slots: such a line ends in "slot"
(0.6.6 and 0.6.7 count those files, and mod_play.h tells them so).

Written as the mods are applied (tools/skyline.py sync's callers: mods.py, os_mods.py). What was compared once is kept in
play_files.json (dump/skyline): a file is read again when its size or time changed, and the game's file table only for a
path and content not seen before."""
import json
import os
import re

FNV0, PRIME, MASK = 0xcbf29ce484222325, 0x100000001b3, (1 << 64) - 1
# (the kinds of file mod_play.h may count as changing the game, prebuilt code and plugins aside: the others are not looked up)
KINDS = (".prc", ".lvd", ".stprm", ".stdat", ".lc", ".lua")
RULE = 2         # (of play_files.json: another one, and what was found different is looked at again)
SLOT = re.compile(r"(?<=/)c(\d{2,3})(?=/)", re.I)
MOST = 8 << 20   # (a bigger file is none of these)


def fnv(h, data):
    for b in data:
        h = (h ^ b) * PRIME & MASK
    return h


def key(path, data):
    """The number mod_play.h's mod_play_add makes of a whole file."""
    return "%016x" % fnv(fnv(FNV0, path.lower().encode("utf-8") + b"\0"), b"\0" + fnv(FNV0, data).to_bytes(8, "little"))


def candidates(tree):
    """[(path, its file)] of the turned-on mods (skyline.sync's lists; one path can be several mods'); HDR's own folders left
    out (its files are not the game's, and it is compared with another HDR)."""
    import mods
    out, roots = [], []
    for name in ("mods_all.txt", "mods.txt"):
        try:
            with open(os.path.join(tree.root, "dump", "skyline", name), encoding="utf-8") as f:
                roots = [ln.strip() for ln in f if ln.strip()]
            break
        except OSError:
            pass
    for rel in roots:
        if rel.split("/")[0] in mods.HDR_FOLDERS or rel.startswith("."):
            continue
        for path, file in mods.mod_files(os.path.join(tree.mods, *rel.split("/"))):
            top = path.split("/", 1)[0].lower()
            if path.lower().endswith(KINDS) and top in mods.TOP and top not in ("ui", "sound", "effect", "camera", "render", "menu"):
                out.append((path, file))
    return out


def write(tree, log=print):
    """same_as_game.txt for the mods as they are listed now; the number of files in it."""
    folder = os.path.join(tree.root, "dump", "skyline")
    target, seen_path = os.path.join(folder, "same_as_game.txt"), os.path.join(folder, "play_files.json")
    try:
        with open(seen_path, encoding="utf-8") as f:
            seen = json.load(f)
        read, known = dict(seen["read"]), dict(seen["same"])
        if seen.get("rule") != RULE:
            known = {k: v for k, v in known.items() if v}
    except (OSError, ValueError, KeyError, TypeError):
        read, known = {}, {}
    now, new, files = {}, [], {}
    for path, file in candidates(tree):
        name = os.path.relpath(file, tree.mods).replace(os.sep, "/")
        try:
            st = os.stat(file)
            if st.st_size > MOST:
                continue
            was = read.get(name)
            if isinstance(was, list) and was[:2] == [st.st_size, st.st_mtime_ns] and was[2] in known:
                files[name], now[was[2]] = was, known[was[2]]
                continue
            with open(file, "rb") as f:
                data = f.read()
        except OSError:
            continue
        k = key(path, data)
        files[name] = [st.st_size, st.st_mtime_ns, k]
        if k in known:
            now[k] = known[k]
        else:
            new.append((k, path, data))
    if new:
        now.update(compare(tree, new))
    same = sorted(k + (" slot" if v == "slot" else "") for k, v in now.items() if v)
    os.makedirs(folder, exist_ok=True)
    _put(target, "".join(k + "\n" for k in same))
    _put(seen_path, json.dumps({"rule": RULE, "read": files, "same": now}, indent=0, sort_keys=True))
    if new:
        log(f"mods compared online: {len(same)} of {len(now)} files that could change a match are as the game has them")
    return len(same)


def compare(tree, files):
    """{key: as_game's answer}"""
    import mods
    image = mods.RomfsImage(tree.vanilla_cfg)
    try:
        at = next(o for p, o, _s in mods.romfs_entries(image) if p == "data.arc")
        table = mods.Table(mods.Arc(lambda off, n: image.read(at + off, n)))
        return {k: as_game(table, path, data) for k, path, data in files}
    finally:
        mods.close_image(image)


def as_game(table, path, data):
    """True: the game's own file of that path (any region's) has the same bytes. "slot": the path is in a costume slot the game
    doesn't have, and the file of one of its own slots has them. False: neither."""
    def has(p):
        return any(table.original(*t) == data for t in table.file_targets(p) or [])
    if has(path):
        return True
    slot = SLOT.search(path)
    if slot and int(slot.group(1)) > 7 and any(has(SLOT.sub(f"c{n:02d}", path, count=1)) for n in range(8)):
        return "slot"
    return False


def _put(path, text):
    try:
        with open(path, encoding="utf-8") as f:
            if f.read() == text:
                return
    except (OSError, ValueError):
        pass
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    os.replace(tmp, path)
