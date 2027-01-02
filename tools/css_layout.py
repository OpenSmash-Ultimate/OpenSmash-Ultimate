#!/usr/bin/env python3
"""The character select screen for any number of fighters: the game's screen holds 91 tiles; this
makes its two files hold as many as are asked for, the tiles smaller the more there are.

Usage:
  css_layout.py make --tiles N --out <folder> [--romfs-cfg <romfs.cfg>] [--layout <layout.arc>]
      writes <folder>/ui/layout/menu/chara_select/chara_select/layout.arc and
      <folder>/ui/param/menu/chara_icon_arrangement.prc (a mod's folder: tools/mods.py does it by itself
      when the turned-on mods add more fighters than the screen holds)
  css_layout.py plan N        the rows and the tile size the screen gets for N fighters

How the game lays the screen out (main 13.0.5 0x71019eb840, plan/phases/N2_real_slots.md 3.2): for N
tiles it reads row N of a table in chara_icon_arrangement.prc (normal_layout_param, and
compe_layout_param for the tournament's screen): how many tiles each of up to 13 rows has, and a tile
size, which is an animation of the tile's own layout (window_size_00 .. _08) that sizes its panes; then
it places the tiles, one part pane "set_parts_chr_s_<k>" and one picture "set_parts_chr_bg_s_<k>"
each, in rows centred in the pane set_chr_area, a tile apart (the tile's pane "hit"). The game has rows
for N up to 91 and 91 tiles in its layout. Here:
  - the table gets rows 92 .. N, as many rows (13 at most) of as many tiles as make them biggest;
  - the tile's layout gets smaller sizes, window_size_09 .. _99 (SIZES of them): copies of window_size_07
    (the 91-tile size) with every pane's place, scale or size times a factor (FACTOR ** k), so a tile
    looks the same, smaller; layout.info lists them;
  - the screen's layout gets the tiles 91 .. N-1: copies of tile 0's two panes, each picture with a
    copy of its material (the game colours each tile's own).
The game's own code only walks tiles 0..90 when it sets the tiles up and hides the ones not used:
runtime/hle_select_screen.c does that for the others.

Nothing of the game is in this file: the files are made from the player's own copies of them."""
import argparse
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import prc  # noqa: E402

LAYOUT = "ui/layout/menu/chara_select/chara_select/layout.arc"
ARRANGEMENT = "ui/param/menu/chara_icon_arrangement.prc"
MAIN = "blyt/chara_select.bflyt"
INFO = "info/layout.info"
PART = "chara_select_btn0_00"                   # the tile's own layout
SIZE_ANIM = "anim/" + PART + "_window_size_{:02d}.bflan"
GAME_TILES = 91
BASE_SIZE, FIRST_SIZE, SIZES, FACTOR = 7, 9, 91, 0.97   # sizes 09..99: 0.97 .. 0.97**91 (0.06) of size 07
CELL_W, CELL_H = 144.0, 82.0                    # size 07's tile ("hit"): 13 x 7 of them fill set_chr_area
NORMAL_COLS, NORMAL_ROWS = 13, 7                # what fits at size 07 (1868 x 572)
COMPE_W = 7 * 138.0                             # the tournament screen: 13 rows of 7 at size 08 (138 x 82)
MAX_ROWS = 13                                   # the game keeps 13 row counts (object + 0x1d4)
MAX_TILES = 1000                                # (they fit at the smallest size, the tournament screen too; chara_num a u16 past 255)
VERSION = 7                                     # (tools/mods.py makes the files again when this changes)
CHR, CHR_BG = "set_parts_chr_s_{:02d}", "set_parts_chr_bg_s_{:02d}"


class Error(Exception):
    pass


# ---- SARC (the layout archive) -------------------------------------------------------------------
def sarc_read(data):
    """{name: bytes} in the archive's data order, and each file's alignment."""
    if data[:4] != b"SARC":
        raise Error("not a SARC archive")
    hs, _bom, _size, doff, _ver = struct.unpack_from("<HHIIH", data, 4)
    if data[hs:hs + 4] != b"SFAT":
        raise Error("no SFAT section")
    _fh, n, _key = struct.unpack_from("<HHI", data, hs + 4)
    nodes = [struct.unpack_from("<IIII", data, hs + 12 + 16 * i) for i in range(n)]
    names_at = hs + 12 + 16 * n + 8
    files = []
    for _h, attr, s, e in nodes:
        no = names_at + (attr & 0xFFFFFF) * 4
        name = data[no:data.index(b"\0", no)].decode()
        at = doff + s
        align = 4
        while align < 0x2000 and at % (align * 2) == 0:
            align *= 2
        files.append((s, name, data[at:doff + e], align))
    files.sort()
    return [(name, body, align) for _s, name, body, align in files]


def sarc_hash(name, key=0x65):
    h = 0
    for ch in name.encode():
        h = (h * key + ch) & 0xFFFFFFFF
    return h


def sarc_write(files):
    """An archive of [(name, bytes, alignment)], the data in that order."""
    names = bytearray()
    name_at = {}
    for name, _b, _a in files:
        name_at[name] = len(names)
        names += name.encode() + b"\0"
        while len(names) % 4:
            names.append(0)
    nodes = sorted(files, key=lambda f: sarc_hash(f[0]))
    head = 0x14 + 12 + 16 * len(files) + 8 + len(names)
    big = max(a for _n, _b, a in files)
    doff = (head + big - 1) // big * big
    data, place = bytearray(), {}
    for name, body, align in files:
        while (doff + len(data)) % align:
            data.append(0)
        place[name] = (len(data), len(data) + len(body))
        data += body
    out = bytearray(b"SARC" + struct.pack("<HHIIHH", 0x14, 0xFEFF, doff + len(data), doff, 0x100, 0))
    out += b"SFAT" + struct.pack("<HHI", 12, len(files), 0x65)
    for name, _b, _a in nodes:
        s, e = place[name]
        out += struct.pack("<IIII", sarc_hash(name), 0x01000000 | name_at[name] // 4, s, e)
    out += b"SFNT" + struct.pack("<HH", 8, 0) + names
    out += b"\0" * (doff - len(out))
    return bytes(out + data)


# ---- BFLYT (the screen's layout) -----------------------------------------------------------------
PANES = (b"pan1", b"pic1", b"txt1", b"wnd1", b"bnd1", b"prt1", b"scr1", b"ali1")


def sections(lyt):
    if lyt[:4] != b"FLYT":
        raise Error("not a layout (FLYT)")
    hs, n = struct.unpack_from("<H", lyt, 6)[0], struct.unpack_from("<H", lyt, 0x10)[0]
    out, o = [], hs
    for _ in range(n):
        size = struct.unpack_from("<I", lyt, o + 4)[0]
        out.append(bytearray(lyt[o:o + size]))
        o += size
    return lyt[:hs], out


def pane_name(sec):
    return bytes(sec[12:36]).split(b"\0")[0].decode() if bytes(sec[:4]) in PANES else None


def set_name(sec, at, name, room):
    raw = name.encode()
    if len(raw) >= room:
        raise Error(f"name too long: {name}")
    sec[at:at + room] = raw + b"\0" * (room - len(raw))


def add_tiles(lyt, tiles):
    """The screen's layout with tiles 0..tiles-1 (copies of tile 0 after the last one it has)."""
    head, secs = sections(lyt)
    names = [pane_name(s) for s in secs]
    have = 0
    while CHR.format(have) in names and CHR_BG.format(have) in names:
        have += 1
    if have < 1:
        raise Error("the layout has no tile panes (set_parts_chr_s_00)")
    if tiles <= have:
        return lyt, have
    mat_i = next(i for i, s in enumerate(secs) if bytes(s[:4]) == b"mat1")
    mat = secs[mat_i]
    count = struct.unpack_from("<H", mat, 8)[0]
    offs = list(struct.unpack_from(f"<{count}I", mat, 12)) + [len(mat)]
    bodies = [bytes(mat[offs[i]:offs[i + 1]]) for i in range(count)]
    part = secs[names.index(CHR.format(0))]
    pic = secs[names.index(CHR_BG.format(0))]
    pic_mat = struct.unpack_from("<H", pic, 0x54 + 16)[0]
    new_pics, new_parts = [], []
    for k in range(have, tiles):
        p = bytearray(part)
        set_name(p, 12, CHR.format(k), 24)
        new_parts.append(p)
        q = bytearray(pic)
        set_name(q, 12, CHR_BG.format(k), 24)
        struct.pack_into("<H", q, 0x54 + 16, len(bodies))
        new_pics.append(q)
        m = bytearray(bodies[pic_mat])
        set_name(m, 0, CHR_BG.format(k), 28)
        bodies.append(bytes(m))
    if len(bodies) > 0xFFFF:
        raise Error("too many materials")
    table = 12 + 4 * len(bodies)
    new_mat = bytearray(mat[:8]) + struct.pack("<HH", len(bodies), 0)
    pos, offsets = table, []
    for b in bodies:
        offsets.append(pos)
        pos += len(b)
    new_mat += struct.pack(f"<{len(bodies)}I", *offsets) + b"".join(bodies)
    struct.pack_into("<I", new_mat, 4, len(new_mat))
    secs[mat_i] = new_mat
    last_part, last_pic = names.index(CHR.format(have - 1)), names.index(CHR_BG.format(have - 1))
    out = []
    for i, s in enumerate(secs):
        out.append(s)
        if i == last_part:
            out += new_parts
        if i == last_pic:
            out += new_pics
    body = b"".join(bytes(s) for s in out)
    hdr = bytearray(head)
    struct.pack_into("<I", hdr, 0x0C, len(hdr) + len(body))
    struct.pack_into("<H", hdr, 0x10, len(out))
    return bytes(hdr + body), have


# ---- BFLAN (the tile sizes) ----------------------------------------------------------------------
def scaled_size(anim, old, new, factor):
    """The size animation `old` (window_size_07) as `new`: every pane's place times `factor`, and its
    scale when the animation sets one, else its size."""
    a = bytearray(anim.replace(old.encode() + b"\0", new.encode() + b"\0"))
    if a[:4] != b"FLAN":
        raise Error("not an animation (FLAN)")
    hs, n = struct.unpack_from("<H", a, 6)[0], struct.unpack_from("<H", a, 0x10)[0]
    o = hs
    for _ in range(n):
        size = struct.unpack_from("<I", a, o + 4)[0]
        if a[o:o + 4] == b"pai1":
            ntex, ncont, contoff = struct.unpack_from("<HHI", a, o + 0x0C)
            for co in struct.unpack_from(f"<{ncont}I", a, o + contoff):
                c = o + co
                tags = struct.unpack_from(f"<{a[c + 28]}I", a, c + 32)
                curves = []
                for t in tags:
                    to = c + t
                    if a[to:to + 4] != b"FLPA":
                        continue
                    for tt in struct.unpack_from(f"<{a[to + 4]}I", a, to + 8):
                        curves.append(to + tt)
                scaled = {a[k + 1] for k in curves} & {6, 7}
                for k in curves:
                    target, kind = a[k + 1], a[k + 2]
                    if kind != 2 or not (target in (0, 1, 6, 7) or (target in (8, 9) and not scaled)):
                        continue
                    keys, at = struct.unpack_from("<H", a, k + 4)[0], k + struct.unpack_from("<I", a, k + 8)[0]
                    for j in range(keys):
                        f, v, s = struct.unpack_from("<3f", a, at + 12 * j)
                        struct.pack_into("<3f", a, at + 12 * j, f, v * factor, s * factor)
        o += size
    return bytes(a)


def add_info_names(info, names):
    """layout.info (the layouts and their animations, as names) with `names` added to the tile's."""
    parts = info.split(b"\0")
    at = parts.index(PART.encode()) + 1
    have = set(parts)
    new = [n.encode() for n in names if n.encode() not in have]
    return b"\0".join(parts[:at] + new + parts[at:])


def size_factor(size):
    return FACTOR ** (size - FIRST_SIZE + 1) if size >= FIRST_SIZE else 1.0


def pick_size(factor):
    """The biggest size of ours no bigger than `factor` of size 07."""
    for size in range(FIRST_SIZE, FIRST_SIZE + SIZES):
        if size_factor(size) <= factor + 1e-9:
            return size
    return FIRST_SIZE + SIZES - 1


# ---- the table ---------------------------------------------------------------------------------
def plan(n, compe=False):
    """(tiles per row, size) for n tiles past 91: the rows that make the tiles biggest."""
    best = None
    for rows in ([MAX_ROWS] if compe else range(1, MAX_ROWS + 1)):
        cols = -(-n // rows)
        used = -(-n // cols)
        if compe:
            factor = min(COMPE_W / (CELL_W * cols), 1.0)
        else:
            factor = min(NORMAL_COLS / cols, NORMAL_ROWS / used)
        if best is None or factor > best[0] + 1e-9:
            best = (factor, cols, used)
    factor, cols, used = best
    counts = [cols] * (used - 1) + [n - cols * (used - 1)]
    return counts, pick_size(factor)


KEYS = {name: prc.hash40(name) for name in
        ["chara_num", "icon_size", "margin_x", "margin_y", "offset"] + [f"row{r:02d}_num" for r in range(MAX_ROWS)]}


def add_rows(data, tiles):
    """chara_icon_arrangement.prc with rows for 1..tiles in both tables (the game's kept as they are)."""
    kind, root = prc.read(data)
    out = prc.Struct()
    for key, (lkind, rows) in root:
        if lkind != prc.LIST or not rows:
            out.append((key, (lkind, rows)))
            continue
        compe = key == prc.hash40("compe_layout_param")
        rows = prc.List(rows)
        template = rows[-1][1]
        fields = {k: t for k, (t, _v) in template}
        for n in range(len(rows) + 1, tiles + 1):
            counts, size = plan(n, compe)
            value = {KEYS["chara_num"]: n, KEYS["icon_size"]: size, KEYS["margin_x"]: 0, KEYS["margin_y"]: 0,
                     KEYS["offset"]: 1}
            for r in range(MAX_ROWS):
                value[KEYS[f"row{r:02d}_num"]] = counts[r] if r < len(counts) else 0
            row = prc.Struct()
            for k, t in fields.items():
                v = value.get(k, 0)
                if t == prc.U8 and v > 0xFF:
                    t = prc.U16
                row.append((k, (t, v)))
            rows.append((prc.STRUCT, row))
        out.append((key, (prc.LIST, rows)))
    return prc.write((kind, out))


# ---- the two files -----------------------------------------------------------------------------
def sharing_texture(data):
    # Reserve the original 512 bytes for an 8x8 RGBA8 texture and its alignment padding.
    start = 0
    while (start := data.find(b"BRTI", start+1)) >= 0:
        if start+128 > len(data):
            break
        def ptr(at):
            return struct.unpack_from("<Q", data, at)[0]
        name = ptr(start+0x60)+2
        if not data.startswith(b"com_white32^s\0", name):
            continue
        if struct.unpack_from("<I4xII", data, start+28) != (0x1d01,32,32):
            break
        table = ptr(start+112)
        if table+8 > len(data) or ptr(table)+512 > len(data):
            break
        at = ptr(table)
        tag = b"".join(bytes((255,c))+bytes(6) for c in b"OSS4")
        # Guest shaders honour the BNTX component selectors. A stock mask
        # reads (1,1,1,R), the dynamic texture is full colour.
        body = bytearray(data)
        struct.pack_into("<I4xII", body, start+28, 0x0b06, 8, 8)
        body[start+88:start+92] = bytes((2,3,4,5))
        body[at:at+len(tag)] = tag
        return bytes(body)
    return data


PLAYER_LAYOUT = "ui/layout/menu/chara_select_base/chara_select_base/layout.arc"
PLAYER_PANEL = "blyt/chara_select_base_lct_panel.bflyt"


STAGE_LAYOUT = "ui/layout/patch/stage_select2/stage_select2/layout.arc"
STAGE_PANEL = "blyt/stage_select2.bflyt"


def _atlas_material(secs, source, material):
    tx = next((s for s in secs if s[:4] == b"txl1"), None)
    if not tx or b"com_white32^s\0" in tx:
        return None
    count = struct.unpack_from("<H", tx, 8)[0]
    offsets = struct.unpack_from(f"<{count}I", tx, 12)
    tx[12:12+4*count] = struct.pack(f"<{count+1}I", *(o+4 for o in offsets), len(tx)-8)
    tx.extend(b"com_white32^s\0\0\0")
    struct.pack_into("<IH", tx, 4, len(tx), count+1)
    mat = next((s for s in secs if s[:4] == b"mat1"), None)
    if not mat:
        return None
    nm = struct.unpack_from("<H", mat, 8)[0]
    offsets = struct.unpack_from(f"<{nm}I", mat, 12)
    image = next((mat[o:o+84] for o in offsets if mat[o:o+len(source)+1] == source + b"\0"), None)
    if not image or image[28:32] != b"\x15\0\0\0":
        return None
    set_name(image, 0, material, 28)
    # Keep the atlas colors independent of the source material.
    image[36:44] = bytes(4) + bytes([255]*4)
    struct.pack_into("<H", image, 44, count)
    mat[12:12+4*nm] = struct.pack(f"<{nm+1}I", *(o+4 for o in offsets), len(mat)+4)
    mat.extend(image)
    struct.pack_into("<IH", mat, 4, len(mat), nm+1)
    return nm


def sharing_stages(arc):
    """Sample the status strip from the native menu atlas, behind the stage hand."""
    files = sarc_read(arc)
    by = {name: i for i, (name, _, _) in enumerate(files)}
    if STAGE_PANEL not in by or "timg/__Combined.bntx" not in by:
        return None
    ti = by["timg/__Combined.bntx"]
    name, tex, align = files[ti]
    tagged = sharing_texture(tex)
    if tagged is tex or b"com_white16^s\0" not in tex:
        return None
    files[ti] = name, tagged, align
    for i, (name, data, align) in enumerate(files):
        if not name.endswith(".bflyt"):
            continue
        if name != STAGE_PANEL:
            files[i] = name, data.replace(b"com_white32^s\0", b"com_white16^s\0"), align
            continue
        head, secs = sections(data)
        names = [pane_name(s) for s in secs]
        if names.count("hand") != 1 or "oss_stages" in names:
            return None
        nm = _atlas_material(secs, b"bgLT", "oss_stages")
        if nm is None:
            return None
        pic = bytearray(136)
        struct.pack_into("<4sIBBBB", pic, 0, b"pic1", 136, 3, 0, 255, 0)
        set_name(pic, 12, "oss_stages", 24)
        struct.pack_into("<10f", pic, 44, 726, 497, 0, 0, 0, 0, 1, 1, 444, 68)
        pic[84:100] = bytes([255]*16)
        l, r, t, b = .5/2048, 443.5/2048, 792.5/1728, 855.5/1728
        struct.pack_into("<HBB8f", pic, 100, nm, 1, 0, l,t,r,t,l,b,r,b)
        secs.insert(names.index("hand"), pic)
        body = b"".join(secs)
        hdr = bytearray(head)
        struct.pack_into("<IH", hdr, 12, len(hdr)+len(body), len(secs))
        files[i] = name, bytes(hdr+body), align
    return sarc_write(files)


def sharing_cards(arc):
    """Put the four atlas regions in the game's masked player panel. The panel
    is instanced once per seat. Wrappers leave its animation targets intact."""
    files = sarc_read(arc)
    by = {name: i for i, (name, _, _) in enumerate(files)}
    if PLAYER_PANEL not in by or "timg/__Combined.bntx" not in by:
        return None
    ti = by["timg/__Combined.bntx"]
    name, tex, align = files[ti]
    tagged = sharing_texture(tex)
    if tagged is tex or b"com_white16^s\0" not in tex:
        return None
    files[ti] = name, tagged, align
    for i, (name, data, align) in enumerate(files):
        if not name.endswith(".bflyt"):
            continue
        if name != PLAYER_PANEL:
            files[i] = name, data.replace(b"com_white32^s\0", b"com_white16^s\0"), align
            continue
        head, secs = sections(data)
        names = [pane_name(s) for s in secs]
        wrap = ["set_rep_chara_change", "chara_change", "set_rep_mark_l", "set_rep_mark_m", "set_txt_chara_name"]
        if any(names.count(n) != 1 for n in wrap) or "oss_portrait0" in names:
            return None
        nm = _atlas_material(secs, b"set_rep_mark_l", "oss_portrait")
        if nm is None:
            return None
        for j in sorted((names.index(n) for n in wrap), reverse=True):
            end = j+1
            if end < len(secs) and secs[end][:4] == b"pas1":
                depth = 1
                end += 1
                while depth:
                    if end >= len(secs):
                        return None
                    depth += (secs[end][:4] == b"pas1") - (secs[end][:4] == b"pae1")
                    end += 1
            group = bytearray(84)
            struct.pack_into("<4sIBBBB", group, 0, b"pan1", 84, 3, 0, 255, 0)
            set_name(group, 12, f"oss_stock{wrap.index(names[j])}", 24)
            struct.pack_into("<2f", group, 68, 1, 1)
            after = [struct.pack("<4sI", b"pae1", 8)]
            if names[j] == "chara_change":
                for seat in range(4):
                    pic = bytearray(136)
                    struct.pack_into("<4sIBBBB", pic, 0, b"pic1", 136, 2, 0, 255, 0)
                    set_name(pic, 12, f"oss_portrait{seat}", 24)
                    struct.pack_into("<10f", pic, 44, 0, 65, 0, 0, 0, 0, 1, 1, 449, 245)
                    pic[84:100] = bytes([255]*16)
                    l, r = (452*seat+.5)/2048, (452*seat+448.5)/2048
                    t, b = 544.5/1728, 788.5/1728
                    struct.pack_into("<HBB8f",pic,100,nm,1,0,l,t,r,t,l,b,r,b)
                    after.append(pic)
            if names[j] == "set_txt_chara_name" and secs[j][:4] == b"txt1" and len(secs[j]) >= 168:
                txt = bytearray(secs[j][:168]) + bytearray(128)
                struct.pack_into("<I", txt, 4, len(txt))
                txt[8] &= ~1
                set_name(txt, 12, "oss_name", 24)
                struct.pack_into("<HH", txt, 84, 128, 2)
                struct.pack_into("<I", txt, 100, 168)
                struct.pack_into("<I", txt, 128, 0)
                after.append(txt)
            secs[end:end] = after
            secs[j:j] = [group, struct.pack("<4sI", b"pas1", 8)]
        body = b"".join(secs)
        hdr = bytearray(head)
        struct.pack_into("<IH", hdr, 12, len(hdr)+len(body), len(secs))
        files[i] = name, bytes(hdr+body), align
    return sarc_write(files)


def sharing_marks(lyt, atlas=False):
    """Add a pool of hidden status signs to the grid, below the native cursors.
    Each sign has a coloured back and an arrow, dots or exclamation mark.
    No new texture files. Only use layouts with the expected grid and white texture."""
    head, secs = sections(lyt)
    names = [pane_name(s) for s in secs]
    if "chr_s_btn" not in names or "oss_mark00" in names:
        return lyt
    start = names.index("chr_s_btn")
    if secs[start + 1][:4] != b"pas1":
        return lyt
    depth = 1
    for end in range(start + 2, len(secs)):
        depth += (secs[end][:4] == b"pas1") - (secs[end][:4] == b"pae1")
        if not depth:
            break
    if depth or CHR.format(0) not in names[start:end]:
        return lyt
    textures = next((s for s in secs if s[:4] == b"txl1"), None)
    if not textures:
        return lyt
    offsets = struct.unpack_from("<%dI" % struct.unpack_from("<H", textures, 8)[0], textures, 12)
    white = next((j for j, a in enumerate(offsets) if textures[12+a:].startswith(b"com_white32^s\0")), None)
    if white is None:
        return lyt
    if atlas:
        # The stock white material uses the equivalent 16px texture. Keep the
        # 32px texture exclusively for the panes below.
        atlas_index = len(offsets)
        a = offsets[white]+12
        textures[a:a+13] = b"com_white16^s"
        textures[12:12+4*len(offsets)] = struct.pack(f"<{len(offsets)+1}I", *(a+4 for a in offsets),len(textures)-8)
        textures.extend(b"com_white32^s\0\0\0")
        struct.pack_into("<IH",textures,4,len(textures),len(offsets)+1)
    mat = next(s for s in secs if s[:4] == b"mat1")
    count = struct.unpack_from("<H", mat, 8)[0]
    offsets = list(struct.unpack_from(f"<{count}I", mat, 12)) + [len(mat)]
    template = next((mat[a:b] for a, b in zip(offsets, offsets[1:])
                     if b-a == 84 and mat[a+28:a+32] == b"\x15\0\0\0" and
                     struct.unpack_from("<H", mat, a+44)[0] == white), None)
    if template is None:
        return lyt
    set_name(template, 0, "oss_ink", 28)
    template[40:44] = bytes([255]*4)
    more = [template]
    has_tname = False
    if atlas:
        image = template.copy()
        set_name(image, 0, "oss_atlas", 28)
        struct.pack_into("<H", image, 44, atlas_index)
        more.append(image)
        if any(s[:4] == b"fnl1" for s in secs):
            tname_mat = bytearray(44)
            set_name(tname_mat, 0, "oss_tname", 28)
            struct.pack_into("<IIII", tname_mat, 28, 0, 0x08040200, 0, 0xffffffff)
            more.append(tname_mat)
            has_tname = True
    pos = len(mat)
    added_offs = []
    for m in more:
        added_offs.append(pos)
        pos += len(m)
    indices = offsets[:-1] + added_offs
    mat[12:12+4*count] = struct.pack(f"<{len(indices)}I", *(a+4*len(more) for a in indices))
    mat.extend(b"".join(more))
    struct.pack_into("<IH", mat, 4, len(mat), len(indices))
    ink, cyan, gold, grey = (20,22,31), (67,221,255), (255,177,36), (172,182,194)
    marks = []
    for j in range(64):
        def pane(name, x, y, w, h, color=None, angle=0):
            sec = bytearray(136 if color else 84)
            struct.pack_into("<4sIBBBB", sec, 0, b"pic1" if color else b"pan1", len(sec),
                             3 if color else 2, 0, 255, 0)
            set_name(sec, 12, f"oss_{name}{j:02d}", 24)
            struct.pack_into("<10f", sec, 44, x,y,0,0,0,angle,1,1,w,h)
            if color:
                sec[84:100] = bytes((*color,255))*4
                struct.pack_into("<HBB8f", sec, 100, count,1,0,0,0,1,0,0,1,1,1)
            marks.append(sec)
        pane("mark", 0,0,24,24)
        marks.append(struct.pack("<4sI",b"pas1",8))
        pane("edge",0,0,24,24,ink)
        pane("blue",0,0,21,21,cyan)
        pane("gold",0,0,21,21,gold)
        pane("grey",0,0,21,21,grey)
        pane("left",-3,3,10,3,ink,45)
        pane("right",3,3,10,3,ink,-45)
        pane("shaft",0,0,3,12,ink)
        pane("bar",0,7,3,3,ink)
        pane("bang",0,3,3,10,ink)
        pane("dot",0,-6,3,3,ink)
        for k in range(3):
            pane(f"wait{k}",(k-1)*5,0,3,3,ink)
        marks.append(struct.pack("<4sI",b"pae1",8))
    if atlas:
        pictures = []
        def picture(name, u, v, w, h, x=0, y=0):
            sec = bytearray(136)
            struct.pack_into("<4sIBBBB", sec, 0, b"pic1",136,2,0,255,0)
            set_name(sec,12,name,24)
            struct.pack_into("<10f",sec,44,x,y,0,0,0,0,1,1,w,h)
            sec[84:100] = bytes([255]*16)
            l,r,t,b = (u+.5)/2048,(u+w-.5)/2048,(v+.5)/1728,(v+h-.5)/1728
            struct.pack_into("<HBB8f",sec,100,count+1,1,0,l,t,r,t,l,b,r,b)
            pictures.append(sec)
        for i in range(64):
            picture(f"oss_face{i:02d}", i%12*160,i//12*90,160,90)
        if has_tname:
            # Native tile fighter-name labels cloned from chara_select_btn0_00.bflyt's set_txt_name_l (FOT-RodinNTLGPro-EB64).
            for i in range(64):
                txt = bytearray(296)
                struct.pack_into("<4sIBBBB", txt, 0, b"txt1", 296, 0x00, 0x08, 0xff, 0x02)
                set_name(txt, 12, f"oss_tname{i:02d}", 24)
                struct.pack_into("<10f", txt, 44, 0.0, -40.0, 0.0, 0.0, 0.0, 0.0, 0.28, 0.28, 472.0, 200.0)
                struct.pack_into("<HHHHBBBBfIIIffffIffffIIf", txt, 84,
                                 128, 2, count + 2, 0,
                                 8, 0, 0x2b, 0,
                                 0.0, 168, 0xffffffff, 0xffffffff,
                                 64.0, 110.0, 0.0, -40.0,
                                 0, 2.0, -1.5, 1.0, 1.0, 0xff000000, 0xff000000, 0.0)
                pictures.append(txt)
        for i in range(4):
            picture(f"oss_card{i}", i*452,544,449,245,-726.5+457*i,-273.5)
        picture("oss_status",0,792,890,64,485,502)
        picture("oss_question",0,864,1346,804)
        marks = pictures + marks
    secs[end:end] = marks
    body = b"".join(secs)
    hdr = bytearray(head)
    struct.pack_into("<IH", hdr, 12, len(hdr)+len(body), len(secs))
    return bytes(hdr+body)


def make_layout(arc, tiles, *, sharing=False):
    files = sarc_read(arc)
    by = {name: i for i, (name, _b, _a) in enumerate(files)}
    for need in (MAIN, INFO, SIZE_ANIM.format(BASE_SIZE)):
        if need not in by:
            raise Error(f"the layout archive has no {need}")
    name, body, align = files[by[MAIN]]
    body = add_tiles(body, tiles)[0]
    tex = by.get("timg/__Combined.bntx")
    if sharing and tex is not None:
        tn, raw, ta = files[tex]
        tagged = sharing_texture(raw)
        if tagged is not raw and b"com_white16^s\0" in raw:
            marked = sharing_marks(body, True)
            if marked != body:
                files[tex] = (tn, tagged, ta)
                body = marked
    files[by[MAIN]] = (name, body, align)
    base = files[by[SIZE_ANIM.format(BASE_SIZE)]][1]
    names = []
    for size in range(FIRST_SIZE, FIRST_SIZE + SIZES):
        anim = SIZE_ANIM.format(size)
        tag = f"window_size_{size:02d}"
        names.append(tag)
        body = scaled_size(base, f"window_size_{BASE_SIZE:02d}", tag, size_factor(size))
        if anim in by:
            files[by[anim]] = (anim, body, files[by[anim]][2])
        else:
            files.append((anim, body, 16))
    name, body, align = files[by[INFO]]
    files[by[INFO]] = (name, add_info_names(body, names), align)
    return sarc_write(files)


def make(tiles, layout, arrangement, *, sharing=False):
    """(layout.arc, chara_icon_arrangement.prc) for `tiles` tiles, from the game's (or a mod's) two."""
    if not GAME_TILES < tiles <= MAX_TILES:
        raise Error(f"{tiles} tiles: {GAME_TILES + 1} to {MAX_TILES}")
    return make_layout(layout, tiles, sharing=sharing), add_rows(arrangement, tiles)


def write_mod(folder, tiles, layout, arrangement, *, sharing=False):
    lay, arr = make(tiles, layout, arrangement, sharing=sharing)
    for path, data in ((LAYOUT, lay), (ARRANGEMENT, arr)):
        out = os.path.join(folder, *path.split("/"))
        os.makedirs(os.path.dirname(out), exist_ok=True)
        with open(out + ".tmp", "wb") as f:
            f.write(data)
        os.replace(out + ".tmp", out)
    return [LAYOUT, ARRANGEMENT]


def game_files(romfs_cfg):
    import arc as arcmod
    from nca import RomfsImage, romfs_entries
    image = RomfsImage(romfs_cfg)
    try:
        at = next(o for p, o, s in romfs_entries(image) if p == "data.arc")
        a = arcmod.Arc(lambda off, n: image.read(at + off, n))
        return a.get(LAYOUT), a.get(ARRANGEMENT)
    finally:
        getattr(image, "close", lambda: None)()


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)
    m = sub.add_parser("make")
    m.add_argument("--tiles", type=int, required=True)
    m.add_argument("--out", required=True)
    m.add_argument("--romfs-cfg", default=os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                                                       "dump", "modules", "romfs.cfg"))
    m.add_argument("--layout", help="a layout.arc to start from (a mod's), instead of the game's")
    p = sub.add_parser("plan")
    p.add_argument("n", type=int)
    args = ap.parse_args()
    if args.cmd == "plan":
        for compe in (False, True):
            counts, size = plan(args.n, compe)
            print(f"{'tournament' if compe else 'normal'}: rows {counts}, size {size} ({size_factor(size):.2f} of the 91-tile size)")
        return
    layout, arrangement = game_files(args.romfs_cfg)
    if args.layout:
        with open(args.layout, "rb") as f:
            layout = f.read()
    for path in write_mod(args.out, args.tiles, layout, arrangement):
        print(os.path.join(args.out, *path.split("/")))


if __name__ == "__main__":
    try:
        main()
    except Error as e:
        sys.exit(f"css_layout: {e}")
