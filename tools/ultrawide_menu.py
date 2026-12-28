#!/usr/bin/env python3
"""The main menu for ultrawide pictures, made from the player's own files: the game's own menu (data.arc), or the Dark
Transparent Menu mod (Omegah's) once the player has it in mods/. Nothing of either is in this project.

The main menu's five big tiles (Smash, Spirits, Online, Vault, Games & More) end at the 16:9 screen's sides. Each is a mask
(its fill) and a frame (its outline and light), one picture each. Here every tile gets 960 more pixels on its outer side:
the picture's flat part repeated, so its curve against the middle and its closing side stay as they were drawn; as much
clear on the inner side, so its pane keeps its middle and the game's animations hold. With them the panes' sizes, the
moving backgrounds under the tiles and the cursor's frames. That is a 32:9 picture; on a narrower one the tiles run on past
its sides. A mod's folder is the result (mods/<name>), turned on in the place of the menu it was made from.

Usage: ultrawide_menu.py game|dark|off|status
       ultrawide_menu.py --file <layout.arc> <out>     any main_menu layout.arc
"""
import json
import os
import shutil
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import menu_hand  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LAYOUT = "ui/layout/menu/main_menu/main_menu/layout.arc"
FOLDERS = {"game": "Ultrawide Main Menu (Vanilla)", "dark": "Ultrawide Main Menu"}
DARK_NAME = "dark transparent menu"
DARK_PAGE = "GameBanana: Dark Transparent Menu, by Omegah"
MADE = "Made by OpenSmash"       # (in a made folder's info.toml)
EXTRA = 960
BNTX = "timg/__Combined.bntx"
SIDES = {"melee": "L", "splits": "L", "online": "R", "colle": "R", "other": "R"}
PANES = {"melee": "melee", "spirits": "splits", "online": "online", "colle": "colle", "other": "other"}
CURSOR_GROUPS = {"melee_crs_square": -1, "spirits_crs_square_00": -1, "other_crs_square_01": 1, "online_crs_square_00": 1,
                 "collection_crs_square_01": 1}
CURSOR_WINDOWS = {"melee_crs_00": -1, "spirit_crs_00": -1, "other_crs_00": 1, "online_crs": 1, "collection_crs_00": 1}
# texture formats: pixels a block's side, bytes a block, a clear block
FORMATS = {0x1D: (4, 8, bytes(8)), 0x1E: (4, 16, bytes(16)), 0x20: (4, 16, b"\x40" + bytes(15)), 0x0B: (1, 4, bytes(4))}


class Error(Exception):
    pass


def tile(name, part):
    return f"main_menu_btn3_00_{name}_{part}"


# ---- the containers ------------------------------------------------------------------
def sarc_write(src, files):
    """The archive again with these files' bytes, its names and order as they were."""
    data_at, = struct.unpack_from("<I", src, 0xC)
    n, = struct.unpack_from("<H", src, 0x14 + 6)
    names = 0x14 + 12 + 16 * n + 8
    head, body = bytearray(src[:data_at]), bytearray()
    for i in range(n):
        node = 0x14 + 12 + 16 * i
        _h, attr, start, _end = struct.unpack_from("<IIII", src, node)
        at = names + (attr & 0xFFFFFF) * 4
        name = src[at:src.index(b"\0", at)].decode("latin1")
        align = 1
        while align < 0x2000 and start % (align * 2) == 0:   # (as it lay)
            align *= 2
        align = max(align, 0x1000 if name.endswith(".bntx") else 4)
        body += bytes(-(data_at + len(body)) % align)
        struct.pack_into("<II", head, node + 8, len(body), len(body) + len(files[name]))
        body += files[name]
    struct.pack_into("<I", head, 8, len(head) + len(body))
    return bytes(head + body)


def textures(b):
    """name: where a texture's facts lie, and them"""
    count, = struct.unpack_from("<I", b, 0x24)
    info, = struct.unpack_from("<Q", b, 0x28)
    out = {}
    for i in range(count):
        p, = struct.unpack_from("<Q", b, info + 8 * i)
        fmt, = struct.unpack_from("<I", b, p + 0x1C)
        w, h = struct.unpack_from("<II", b, p + 0x24)
        lay, = struct.unpack_from("<I", b, p + 0x34)
        size, = struct.unpack_from("<I", b, p + 0x50)
        at, = struct.unpack_from("<Q", b, p + 0x60)
        ln, = struct.unpack_from("<H", b, at)
        ptrs, = struct.unpack_from("<Q", b, p + 0x70)
        data, = struct.unpack_from("<Q", b, ptrs)
        out[b[at + 2:at + 2 + ln].decode("latin1")] = dict(at=p, fmt=fmt >> 8, w=w, h=h, bhl=lay & 7, size=size, ptrs=ptrs, data=data)
    return out


def swizzle(rows, wb, bpp, bhl):
    """Rows of blocks to Tegra block-linear"""
    bh, rb = 1 << bhl, wb * bpp
    pitch = (rb + 63) // 64 * 64
    out = bytearray(pitch * ((len(rows) + 8 * bh - 1) // (8 * bh) * 8 * bh))
    for y, row in enumerate(rows):
        gy, yy = divmod(y, 8)
        blk, gyin = divmod(gy, bh)
        base = blk * (pitch // 64) * bh * 512 + gyin * 512 + (yy // 2) * 64 + (yy % 2) * 16
        for x in range(0, rb, 16):
            a = base + x // 64 * bh * 512 + ((x % 64) // 32) * 256 + ((x % 32) // 16) * 32
            part = row[x:x + 16]
            out[a:a + len(part)] = part
    return bytes(out)


def read_rows(b, t):
    side, bpp, _clear = FORMATS[t["fmt"]]
    wb, hb = (t["w"] + side - 1) // side, (t["h"] + side - 1) // side
    flat = menu_hand.deswizzle(b[t["data"]:t["data"] + t["size"]], wb, hb, bpp, t["bhl"])
    return [flat[y * wb * bpp:(y + 1) * wb * bpp] for y in range(hb)], wb


# ---- a tile made wider ---------------------------------------------------------------
def flat_columns(rows, wb):
    """Which block columns of a mask hold one value a row and the next columns hold it too (within 20 of 255)"""
    cols = []
    for x in range(wb):
        cols.append([menu_hand.bc4_block(r[8 * x:8 * x + 8]) for r in rows])

    def near(a, b):
        for p, q in zip(a, b):
            if p != q and any(abs(q[4 * j + i] - p[4 * j]) > 20 for j in range(4) for i in range(4)):
                return False
        return True
    alone = [near(c, c) for c in cols]
    same = [alone[x] and near(cols[x], cols[x + 1]) for x in range(wb - 1)] + [False]
    return alone, same


def find_cut(rows, wb, side):
    """The block column to repeat: the first from the outer side (past its edge) that goes on unchanged for two more; the
    middle of the longest unchanged stretch where that side is a slant (Online)."""
    _alone, same = flat_columns(rows, wb)

    def on(c):
        return same[c] and same[c + 1] if side == "L" else c >= 2 and same[c - 1] and same[c - 2]
    order = range(10, wb // 2) if side == "L" else range(wb - 11, wb // 2, -1)
    c = next((c for c in order if on(c)), None)
    if c is not None and (c - 10 if side == "L" else wb - 11 - c) < 4:
        return c
    best, start = (0, 0), None
    for x in range(wb):
        if same[x]:
            start = x if start is None else start
            best = max(best, (x - start, start))
        else:
            start = None
    if best[0] < 12:
        return None
    return max(best[1], best[1] + best[0] - 21)   # (short of its outer end: a frame's light is wider than the mask's slant)


def widened(rows, bpp, cut, side, blocks, clear):
    pad = clear * blocks
    out = []
    for r in rows:
        r = bytes(r)
        keep = r[cut * bpp:(cut + 1) * bpp] * blocks
        out.append(r[:cut * bpp] + keep + r[cut * bpp:] + pad if side == "L" else pad + r[:(cut + 1) * bpp] + keep + r[(cut + 1) * bpp:])
    return out


def wide_textures(b, log):
    """The picture file with the tiles' masks and frames wider; {name: its new width}"""
    t = textures(b)
    rlt, = struct.unpack_from("<I", b, 0x18)
    body, tail, sizes = bytearray(b[:rlt]), bytearray(b[rlt:]), {}
    for name, side in SIDES.items():
        mask, frame = t.get(tile(name, "mask^s")), t.get(tile(name, "frame^u"))
        if not mask or not frame or mask["fmt"] != 0x1D or frame["fmt"] not in FORMATS:
            raise Error(f"the {name} tile isn't as the game's main menu has it: this menu can't be made wide")
        if mask["w"] > 1500:
            raise Error("this main menu is made for ultrawide already")
        if mask["w"] < 700 or abs(mask["w"] - frame["w"]) > 4:
            raise Error(f"the {name} tile has another shape ({mask['w']} x {mask['h']}): this menu can't be made wide")
        rows, wb = read_rows(b, mask)
        cut = find_cut(rows, wb, side)
        if cut is None:
            raise Error(f"no flat part in the {name} tile: this menu can't be made wide")
        for part, e in (("mask^s", mask), ("frame^u", frame)):
            px, bpp, clear = FORMATS[e["fmt"]]
            rows, _wb = read_rows(b, e)
            at = cut if px == 4 else cut * 4 + 2
            rows = widened(rows, bpp, at, side, EXTRA // px, clear)
            wb = len(rows[0]) // bpp
            raw = swizzle(rows, wb, bpp, e["bhl"])
            body += bytes(-len(body) % 0x200)
            struct.pack_into("<I", body, e["at"] + 0x24, wb * px)
            struct.pack_into("<I", body, e["at"] + 0x50, len(raw))
            struct.pack_into("<Q", body, e["ptrs"], len(body))
            body += raw
            sizes[tile(name, part)] = wb * px
        log(f"  {name}: {mask['w']} -> {sizes[tile(name, 'mask^s')]} wide")
    body += bytes(-len(body) % 0x1000)
    end = len(body)
    brtd, = struct.unpack_from("<Q", body, 0x30)
    section = 0x10 + 24   # (the relocation table's second section: the data block)
    if body[brtd:brtd + 4] != b"BRTD" or struct.unpack_from("<I", tail, section + 8)[0] != brtd:
        raise Error("this main menu's picture file is laid out in a way this doesn't know")
    struct.pack_into("<I", body, brtd + 8, end - brtd)
    struct.pack_into("<I", tail, 4, end)
    struct.pack_into("<I", tail, section + 12, end - brtd)
    out = body + tail
    struct.pack_into("<II", out, 0x18, end, len(out))
    return bytes(out), sizes


# ---- the layouts ---------------------------------------------------------------------
def sections(d):
    at, = struct.unpack_from("<H", d, 6)
    n, = struct.unpack_from("<H", d, 0x10)
    for _ in range(n):
        size, = struct.unpack_from("<I", d, at + 4)
        yield bytes(d[at:at + 4]).decode("latin1"), at
        at += size


def pane_name(d, o):
    return bytes(d[o + 12:o + 36]).split(b"\0")[0].decode("latin1")


X, SCALE, WIDTH = 0x2C, 0x44, 0x4C     # (floats of a pane, from its section's start)


def num(d, at):
    return struct.unpack_from("<f", d, at)[0]


def put(d, at, v):
    struct.pack_into("<f", d, at, v)


def wide_main(d, sizes):
    d = bytearray(d)
    for kind, o in list(sections(d)):
        name = pane_name(d, o)
        if kind == "pic1" and name.startswith("mask_") and name[5:] in PANES:
            put(d, o + WIDTH, sizes[tile(PANES[name[5:]], "mask^s")])
        if kind == "prt1" and name.startswith("set_parts_btn_") and name[14:] in PANES:
            n, = struct.unpack_from("<I", d, o + 0x54)
            for i in range(n):   # (a part's own numbers for its frame, which the game uses: the width at +0x28)
                e = o + 0x60 + 40 * i
                own, = struct.unpack_from("<I", d, e + 36)
                if own and bytes(d[e:e + 24]).split(b"\0")[0] == b"frame":
                    put(d, o + own + 0x28, sizes[tile(PANES[name[14:]], "frame^u")])
        # (Games & More's moving background is circles, and reaches far past both sides: as it is)
        if kind == "prt1" and name.startswith("set_parts_bg_") and name[13:] in PANES and name[13:] != "other":
            w = sizes[tile(PANES[name[13:]], "mask^s")] - 2 * EXTRA
            f, inner = (w + EXTRA) / w, (1 if name[13:] in ("melee", "spirits") else -1) * w / 2
            put(d, o + X, inner + (num(d, o + X) - inner) * f)
            put(d, o + SCALE, num(d, o + SCALE) * f)
    return bytes(d)


def wide_button(d, sizes):
    d = bytearray(d)
    for kind, o in list(sections(d)):
        if kind == "pic1" and pane_name(d, o) == "frame":
            put(d, o + WIDTH, sizes[tile("melee", "frame^u")])
    return bytes(d)


def wide_cursor(d):
    """The chosen tile's frames: a group moved out by half and the window under it that much wider, or a window alone"""
    d = bytearray(d)
    depth, inside, at = 0, None, 0
    for kind, o in list(sections(d)):
        if kind == "pas1":
            depth += 1
        elif kind == "pae1":
            depth -= 1
            if inside and depth < at:
                inside = None
        elif kind in ("pan1", "pic1", "wnd1", "txt1", "prt1", "bnd1"):
            name = pane_name(d, o)
            if name in CURSOR_GROUPS:
                put(d, o + X, num(d, o + X) + EXTRA / 2 * CURSOR_GROUPS[name])
                inside, at = name, depth + 1
                continue
            alone = kind == "wnd1" and name in CURSOR_WINDOWS
            if alone:
                put(d, o + X, num(d, o + X) + EXTRA / 2 * CURSOR_WINDOWS[name])
            if alone or (inside and depth == at and kind == "wnd1"):
                put(d, o + WIDTH, num(d, o + WIDTH) + EXTRA / abs(num(d, o + SCALE)))
    return bytes(d)


def make(layout, log=print):
    """A main menu's layout.arc made for 32:9"""
    try:
        files = menu_hand.sarc_files(layout)
        files[BNTX], sizes = wide_textures(files[BNTX], log)
        for name, edit in (("main_menu", lambda d: wide_main(d, sizes)), ("main_menu_btn3_00", lambda d: wide_button(d, sizes)),
                           ("main_menu_lct_center_00", wide_cursor)):
            files[f"blyt/{name}.bflyt"] = edit(files[f"blyt/{name}.bflyt"])
        return sarc_write(layout, files)
    except (KeyError, struct.error, IndexError, ValueError) as e:
        raise Error(f"this isn't a main menu this knows ({type(e).__name__}: {e})")


# ---- the mods folder -----------------------------------------------------------------
def info_of(folder):
    try:
        with open(os.path.join(folder, "info.toml"), encoding="utf-8-sig", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def is_made(folder):
    """A folder this made (or the first one, made by hand for its player: its text says what it replaces)"""
    text = info_of(folder)
    return MADE in text or "32:9 tiles made for" in text


def find_dark(root=ROOT):
    """The folder in mods/ with Omegah's Dark Transparent Menu, whatever it is called there; None: not there"""
    top = os.path.join(root, "mods")
    try:
        names = sorted(os.listdir(top))
    except OSError:
        return None
    for name in names:
        folder = os.path.join(top, name)
        if (DARK_NAME in info_of(folder).lower() or DARK_NAME in name.lower()) and not is_made(folder) \
                and os.path.isfile(os.path.join(folder, *LAYOUT.split("/"))):
            return name
    return None


INFO = '''display_name = "Ultrawide Main Menu ({title})"
authors = "{authors}"
version = "1.0"
description = """
{about}
{made} from your own files
(tools/ultrawide_menu.py).
"""
category = "Ui"
'''


def stamp_of(path):
    s = os.stat(path)
    return f"{s.st_size}:{int(s.st_mtime)}"


def build(which, root=ROOT, log=print, get_game=None):
    """mods/<folder> made, unless it is there from the same source and this tool; its name"""
    folder = os.path.join(root, "mods", FOLDERS[which])
    out = os.path.join(folder, *LAYOUT.split("/"))
    mark = os.path.join(folder, "ultrawide_menu.json")
    source = None
    if which == "dark":
        name = find_dark(root)
        if not name:
            if os.path.isfile(out) and is_made(folder):   # (made before, its source since removed)
                return FOLDERS[which]
            raise Error("NO_DARK_MENU")
        source = os.path.join(root, "mods", name)
        key = {"from": name, "stamp": stamp_of(os.path.join(source, *LAYOUT.split("/")))}
    else:
        key = {"from": "data.arc"}
    key["tool"] = 1
    try:
        with open(mark, encoding="utf-8") as f:
            if json.load(f) == key and os.path.isfile(out):
                return FOLDERS[which]
    except (OSError, ValueError):
        pass
    if os.path.isdir(folder) and not is_made(folder):
        raise Error(f"mods/{FOLDERS[which]} is there already and isn't one this made: rename or remove it first")
    log(f"Making the ultrawide main menu ({'Dark Transparent Menu' if which == 'dark' else 'the game’s own'})")
    if which == "dark":
        with open(os.path.join(source, *LAYOUT.split("/")), "rb") as f:
            data = f.read()
    else:
        data = (get_game or game_layout)(root)
    wide = make(data, log)
    tmp = folder + ".making"
    shutil.rmtree(tmp, ignore_errors=True)
    try:
        if source:   # (what else the mod changes comes along: its texts)
            shutil.copytree(source, tmp, ignore=lambda d, names: [n for n in names if n in ("layout.arc", "info.toml") and
                                                                  (n != "layout.arc" or os.path.basename(d) == "main_menu")])
        os.makedirs(os.path.dirname(os.path.join(tmp, *LAYOUT.split("/"))), exist_ok=True)
        with open(os.path.join(tmp, *LAYOUT.split("/")), "wb") as f:
            f.write(wide)
        dark = which == "dark"
        with open(os.path.join(tmp, "info.toml"), "w", encoding="utf-8", newline="\n") as f:
            f.write(INFO.format(title="Dark Transparent" if dark else "Vanilla", authors="Omegah (Dark Transparent Menu)" if dark else "OpenSmash",
                                about="Dark Transparent Menu with its tiles out to\nthe sides of a 32:9 picture." if dark else
                                "The game's own main menu with its tiles out to\nthe sides of a 32:9 picture.", made=MADE))
        with open(os.path.join(tmp, "ultrawide_menu.json"), "w", encoding="utf-8") as f:
            json.dump(key, f)
        old = folder + ".old"
        shutil.rmtree(old, ignore_errors=True)
        if os.path.isdir(folder):
            os.rename(folder, old)
        os.rename(tmp, folder)
        shutil.rmtree(old, ignore_errors=True)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    return FOLDERS[which]


def game_layout(root):
    from arc import Arc
    modules = os.path.join(root, "dump", "modules")
    cfg = os.path.join(modules, "romfs_vanilla.cfg")
    try:
        return Arc(cfg if os.path.isfile(cfg) else os.path.join(modules, "romfs.cfg")).get(LAYOUT)
    except SystemExit as e:
        raise Error(str(e))


def chosen(tree, state=None):
    """What the switches say now: "game", "dark" or "off" """
    state = tree.load() if state is None else state
    for which, name in FOLDERS.items():
        if state["mods"].get(name, {}).get("enabled") and is_made(os.path.join(tree.mods, name)):
            return which
    return "off"


def choose(tree, which, log=print, get_game=None):
    """The menu made and turned on, the other one and the mod it was made from off; "off": both off, and the mod back on
    when this had turned it off. Whether a switch changed."""
    if which not in ("game", "dark", "off"):
        raise Error("game, dark or off")
    want = build(which, tree.root, log, get_game) if which != "off" else None
    state = tree.load()
    before = {n: bool(m.get("enabled")) for n, m in state["mods"].items()}
    source = find_dark(tree.root)
    for name in FOLDERS.values():
        if name in state["mods"] and is_made(os.path.join(tree.mods, name)):
            state["mods"][name]["enabled"] = name == want
    if want and source and before.get(source):
        state["mods"][source]["enabled"] = False
        state["ultrawide_menu_from"] = source
    elif not want and state.get("ultrawide_menu_from"):
        back = state.pop("ultrawide_menu_from")
        if back in state["mods"]:
            state["mods"][back]["enabled"] = True
    tree.save(state)
    ours = [n for n in FOLDERS.values() if is_made(os.path.join(tree.mods, n))]
    presets(tree.root, set(ours) | ({source} if want and source else set()), want or (source if source and state["mods"].get(source, {}).get("enabled") else None))
    if want:
        others = [n for n, m in state["mods"].items() if m.get("enabled") and n != want and
                  os.path.isfile(os.path.join(tree.mods, n, *LAYOUT.split("/")))]
        if others:
            log(f"Note: {', '.join(others)} also changes the main menu. Turn it off if the menu isn't the one you picked.")
    return {n: bool(m.get("enabled")) for n, m in state["mods"].items()} != before


def presets(root, menus, want):
    """The launcher's presets (config/launch_presets.json): one with any of these menus in it gets the one picked in its
    place, and the preset last played gets it in any case - PLAY turns a preset's own mods on and every other one off."""
    path = os.path.join(root, "config", "launch_presets.json")
    try:
        with open(path, encoding="utf-8-sig") as f:
            data = json.load(f)
        rows = data["presets"]
        if data.get("schema") != 1:
            return
        changed = False
        for row in rows:
            old = row.get("mods")
            if not isinstance(old, list):
                continue
            has = any(n in menus or n == want for n in old)
            new = [n for n in old if n not in menus and n != want]
            if want and (has or row.get("id") == data.get("last")):
                new.append(want)
            if sorted(new) != sorted(old):
                row["mods"], changed = new, True
        if changed:
            with open(path + ".tmp", "w", encoding="utf-8", newline="\n") as f:
                json.dump(data, f, indent=2, ensure_ascii=False)
            os.replace(path + ".tmp", path)
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        pass   # (none yet, or not one this reads: left as it is)


def main(argv):
    if len(argv) == 4 and argv[1] == "--file":
        with open(argv[2], "rb") as f:
            data = make(f.read())
        with open(argv[3], "wb") as f:
            f.write(data)
        return 0
    import mods
    tree = mods.Tree(ROOT)
    if len(argv) != 2 or argv[1] not in ("game", "dark", "off", "status"):
        print(__doc__)
        return 2
    if argv[1] == "status":
        print(chosen(tree), "- Dark Transparent Menu:", find_dark() or "not in mods/")
        return 0
    choose(tree, argv[1])
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv))
    except Error as e:
        sys.exit(f"The Dark Transparent Menu mod isn't in mods/. Install it first ({DARK_PAGE})." if str(e) == "NO_DARK_MENU" else str(e))
