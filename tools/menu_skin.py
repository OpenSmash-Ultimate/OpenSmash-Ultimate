#!/usr/bin/env python3
"""The settings menu's letters and icons (runtime/gpu_overlay.c, gpu_menu.c), taken from the player's own game files
once their game is set up: dump/menu_skin.bin. Nothing of the game is in this project; without the file the menu draws
with the firmware's letters and no icons.

The letters: the faces the game's own menus name, FOT-RodinNTLG Pro UB (titles, buttons, the settings) and EB (small notes), in data.arc's
prebuilt:/ui/font. A .bfotf is an OpenType font XORed word by word after an 8-byte head; the word comes from what every
such font begins with. The icons: one-channel pictures of the game's menu layouts, by their names there; the Options
screen's own three (a pair of Joy-Con, a screen, a globe) are told by their shape among that layout's pictures - width
over height and how full each quarter is - with another of the game's icons where none fits. The globe, half of one
there, is made whole. The fighters' shapes that go by behind the menu: the outlines of the game's own fighters' full
pictures. The sounds of a scroll bar held with the mouse (runtime/hle_ui_sound.c): the stage editor's for a square drawn.

Written: "OSSKIN1\\0", u32 count, then for each part char name[24], u32 kind (0 a font, 1 a picture, 2 a fighter's shape, 3 a sound), width, height,
at, size; then the parts' bytes (a font as it is read, a picture one byte a pixel, rows from the top).

Usage: menu_skin.py [--romfs-cfg <romfs.cfg>] [--out <file>] [--again]
"""
import argparse
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import menu_hand  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "dump", "menu_skin.bin")
MAGIC = b"OSSKIN1\0"
FONTS = (("ub", "fot-rodin_ntlg_pro-ub"), ("eb", "fot-rodin_ntlg_pro-eb"))


def layout(name, kind="menu"):
    return f"ui/layout/{kind}/{name}/{name}/layout.arc"


# role: (the shape looked for in the Options screen's layout: width / height, the quarters' fill - or None),
#       (a layout, a picture's name in it) otherwise
ICONS = {
    "display": ((1.33, (0.29, 0.29, 0.41, 0.42)), (layout("option_sound_top"), "option_com_top_screen^s")),
    "controllers": ((0.91, (0.69, 0.73, 0.74, 0.70)), (layout("option_sound_top"), "option_com_top_controller_handheld^s")),
    "online": ((1.67, (0.24, 0.34, 0.45, 0.61)), (layout("online_buddy"), "p6_online_buddy_msg_popup_icon^s")),
    "game": (None, (layout("online_room_make"), "mark_0_rule_preset^s")),
    "lobby": (None, (layout("online_buddy"), "online_room_top_icon_m_ring^s")),
    "mods": (None, (layout("online_room_make"), "mark_0_rule_type^s")),
    "experimental": (None, (layout("online_buddy"), "p6_com_icon_00_exclamation^s")),
    "theme": (None, (layout("colle_replay_edit_tellop", "patch"), "make_mii_color_lct_icn_00^s")),   # (a painter's palette)
    # (the Audio page: the Sound options screen's own)
    "music": (None, (layout("option_sound_top"), "icon_sound_music_on^s")),
    "effects": (None, (layout("option_sound_top"), "icon_sound_bell^s")),
    "voices": (None, (layout("option_sound_top"), "icon_sound_voice^s")),
    "eq": (None, (layout("option_sound_top"), "icon_sound_tone_on^s")),
    "quiet": (None, (layout("option_sound_top"), "option_sound_top_btn0_00_volume_min^s")),
    "loud": (None, (layout("option_sound_top"), "option_sound_top_btn0_00_volume_max^s")),
}
OPTIONS = layout("option_top")
# (a name's own controls on the character select: its gear, the main menu's side bar's for the settings, and the game's small
#  pictures of the controllers, a Joy-Con held sideways)
SIDE_BAR = layout("pallet_menu")
PADS = {"pad_pro": "com_controller_01_pro^t", "pad_gc": "com_controller_01_gc^t", "pad_joy": "com_controller_02_joycon_side^t"}
FITS = 0.45
# (a scroll bar held: a square drawn in the stage editor - its beginning, what goes on while it grows and while it shrinks:
#  what main+0x31d59f0 asks for, by their hash40s at main+0x246d7c4 and +0x246db24)
SOUNDS = "sound/bank/stage/se_stage_sp_edit.nus3audio"
TONES = {"scroll_start": "se_stage_sp_edit_draw_start", "scroll_grow": "se_stage_sp_edit_draw_normal_figure_sizeup_loop",
         "scroll_shrink": "se_stage_sp_edit_draw_normal_figure_sizedown_loop"}


def is_font(d):
    """An OpenType or TrueType font's start: its version, and a table directory of printable names."""
    if d[:4] not in (b"OTTO", b"\0\1\0\0", b"true") or len(d) < 28:
        return False
    n = struct.unpack_from(">H", d, 4)[0]
    return 4 <= n < 64 and all(32 <= c < 127 for i in range(min(n, 4)) for c in d[12 + 16 * i:16 + 16 * i])


def unscramble(d):
    """A .bfotf / .bfttf's font."""
    if is_font(d):
        return d
    for start in (b"OTTO", b"\0\1\0\0", b"true"):
        key = bytes(a ^ b for a, b in zip(d[8:12], start))
        if is_font(bytes(b ^ key[i & 3] for i, b in enumerate(d[8:8 + 512]))):
            body = d[8:]
            n = len(body) // 4 * 4
            k = int.from_bytes(key * (n // 4), "little")
            return (int.from_bytes(body[:n], "little") ^ k).to_bytes(n, "little")
    raise ValueError("not a font this reads")


def mask(tex):
    """A one-channel picture (BC4), or the opacity of a two-channel one (BC5), cut to what is drawn: (w, h, bytes) or None."""
    fmt, w, h, bhl, raw = tex
    if fmt >> 8 not in (0x1D, 0x1E):
        return None
    size = 8 if fmt >> 8 == 0x1D else 16
    wb, hb = (w + 3) // 4, (h + 3) // 4
    d = menu_hand.deswizzle(raw, wb, hb, size, bhl)
    px = bytearray(w * h)
    for by in range(hb):
        for bx in range(wb):
            o = (by * wb + bx) * size + size - 8
            for k, v in enumerate(menu_hand.bc4_block(d[o:o + 8])):
                x, y = bx * 4 + k % 4, by * 4 + k // 4
                if x < w and y < h:
                    px[y * w + x] = v
    rows = [y for y in range(h) if max(px[y * w:(y + 1) * w]) > 40]
    cols = [x for x in range(w) if max(px[x::w]) > 40]
    if not rows or not cols:
        return None
    x0, x1, y0, y1 = cols[0], cols[-1] + 1, rows[0], rows[-1] + 1
    return x1 - x0, y1 - y0, b"".join(bytes(px[y * w + x0:y * w + x1]) for y in range(y0, y1))


def shape(m):
    w, h, px = m
    q = []
    for a in (0, 1):
        for b in (0, 1):
            ys, xs = range(a * h // 2, (a + 1) * h // 2), range(b * w // 2, (b + 1) * w // 2)
            q.append(sum(px[y * w + x] > 127 for y in ys for x in xs) / max(1, len(ys) * len(xs)))
    return w / h, tuple(q)


def unlike(a, b):
    return abs(a[0] - b[0]) * 1.5 + sum(abs(x - y) for x, y in zip(a[1], b[1]))


# The fighters whose shapes go by behind the menu: the game's own, by the names of their full pictures (chara_5: one a
# fighter, nothing of it cut off), whatever mods are on. (the later ones are in the updates' folder)
FIGHTERS = """mario donkey link samus samusd yoshi kirby fox pikachu luigi ness captain purin peach daisy koopa ice_climber sheik
zelda mariod pichu falco marth lucina younglink ganon mewtwo roy chrom gamewatch metaknight pit pitb szerosuit wario snake ike
pzenigame pfushigisou plizardon diddy lucas sonic dedede pikmin lucario robot toonlink wolf murabito rockman wiifit rosetta
littlemac gekkouga miifighter miiswordsman miigunner palutena pacman reflet shulk koopajr duckhunt ryu ken cloud kamui bayonetta
inkling ridley simon richter krool shizue gaogaen packun jack brave buddy dolly master tantan pickel edge eflame_only elight_only
demon trail""".split()

# BC7's splits of a block in two (a bit a pixel) and the second half's pixel whose number is a bit shorter
BC7_SPLIT = (
    0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
    0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
    0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
    0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22)
BC7_SECOND = (15,) * 17 + (2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2, 15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15,
                           15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15)
BC7_WEIGHTS = {2: (0, 21, 43, 64), 3: (0, 9, 18, 27, 37, 46, 55, 64), 4: (0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64)}


def bc7_alpha(b):
    """The opacity of a BC7 block's 16 pixels."""
    v = int.from_bytes(b, "little")
    if not v & 255:
        return bytes(16)
    mode = (v & -v).bit_length() - 1
    if mode < 4:
        return b"\xff" * 16

    def bits(at, n):
        return v >> at & ((1 << n) - 1)

    def numbers(at, n, short=(0,)):
        out = []
        for i in range(16):
            k = n - (i in short)
            out.append(bits(at, k))
            at += k
        return out

    def between(a, c, ns, n):
        w = BC7_WEIGHTS[n]
        return bytes((a * (64 - w[i]) + c * w[i] + 32) >> 6 for i in ns)
    if mode == 6:
        return between(bits(49, 7) << 1 | bits(63, 1), bits(56, 7) << 1 | bits(64, 1), numbers(65, 4), 4)
    if mode == 4:   # (turned: the opacity is where a colour is)
        turn, long = bits(5, 2), bits(7, 1)
        if turn:
            a, c = bits(10 * turn - 2, 5), bits(10 * turn + 3, 5)
            a, c, long = a << 3 | a >> 2, c << 3 | c >> 2, not long
        else:
            a, c = bits(38, 6), bits(44, 6)
            a, c = a << 2 | a >> 4, c << 2 | c >> 4
        return between(a, c, numbers(50, 2), 2) if long else between(a, c, numbers(81, 3), 3)
    if mode == 5:
        turn = bits(6, 2)
        if turn:
            a, c = bits(14 * turn - 6, 7), bits(14 * turn + 1, 7)
            return between(a << 1 | a >> 6, c << 1 | c >> 6, numbers(66, 2), 2)
        return between(bits(50, 8), bits(58, 8), numbers(97, 2), 2)
    split, ends = bits(8, 6), []
    for i in range(4):
        e = bits(74 + 5 * i, 5) << 1 | bits(94 + i, 1)
        ends.append(e << 2 | e >> 4)
    w, side = BC7_WEIGHTS[2], BC7_SPLIT[split]
    return bytes((ends[2 * (side >> i & 1)] * (64 - w[k]) + ends[2 * (side >> i & 1) + 1] * w[k] + 32) >> 6
                 for i, k in enumerate(numbers(98, 2, (0, BC7_SECOND[split]))))


def outline(tex):
    """A picture's shape at half its size, one byte a pixel, cut to what is drawn: (w, h, bytes) or None."""
    fmt, w, h, bhl, raw = tex
    kind = fmt >> 8
    if kind == 0x20:
        size, opacity = 16, bc7_alpha
    elif kind == 0x1C:   # (BC3: its opacity is a BC4 block of its own)
        size, opacity = 16, lambda b: menu_hand.bc4_block(b[:8])
    else:
        return None
    wb, hb = (w + 3) // 4, (h + 3) // 4
    d = menu_hand.deswizzle(raw, wb, hb, size, bhl)
    ow = wb * 2
    px, seen = bytearray(ow * hb * 2), {}
    for n in range(wb * hb):
        b = d[n * size:n * size + size]
        q = seen.get(b)
        if q is None:   # (each quarter's middle opacity, made an edge: a glow or a shadow round the fighter is not its shape)
            a = opacity(b)
            q = seen[b] = [max(0, min(255, (a[i] + a[i + 1] + a[i + 4] + a[i + 5] - 384) * 255 // 256)) for i in (0, 2, 8, 10)]
        if any(q):
            at = n // wb * 2 * ow + n % wb * 2
            px[at], px[at + 1], px[at + ow], px[at + ow + 1] = q
    rows = [y for y in range(hb * 2) if max(px[y * ow:(y + 1) * ow]) > 40]
    cols = [x for x in range(ow) if max(px[x::ow]) > 40]
    if not rows or not cols:
        return None
    x0, x1, y0, y1 = cols[0], cols[-1] + 1, rows[0], rows[-1] + 1
    if sum(v > 127 for v in px) > 0.97 * len(px):
        return None   # (a full rectangle: no opacity in it)
    return x1 - x0, y1 - y0, b"".join(bytes(px[y * ow + x0:y * ow + x1]) for y in range(y0, y1))


def fighters(get, log=print):
    """[(name, 2, w, h, bytes)], the tallest first (they are packed in rows)."""
    out, none = [], []
    for name in FIGHTERS:
        try:
            data = None
            for folder in ("replace", "replace_patch"):
                try:
                    data = get(f"ui/{folder}/chara/chara_5/chara_5_{name}_00.bntx")
                except ValueError:
                    continue
                if data:
                    break
            m = outline(next(iter(menu_hand.textures(data).values()))) if data else None
        except (struct.error, KeyError, ValueError, IndexError, StopIteration):
            m = None
        if m and m[0] < 1000 and m[1] < 1000:
            out.append((name, 2, *m))
        else:
            none.append(name)
    log(f"  fighters' shapes: {len(out)}" + (f" (not read: {' '.join(none)})" if none else ""))
    return sorted(out, key=lambda p: -p[3])


def whole_globe(m):
    """The Options screen's Online icon, a globe cut off at its middle under an orbit's line, with the globe whole: its
    half again below, upside down. The orbit's line - what hangs together with the icon's leftmost point - stays as it is."""
    w, h, px = m
    left = next(((x, y) for x in range(w) for y in range(h - 1, -1, -1) if px[y * w + x] > 127), None)
    if left is None:
        return m
    line, todo = {left}, [left]
    while todo:
        x, y = todo.pop()
        for p in ((x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)):
            if p not in line and 0 <= p[0] < w and 0 <= p[1] < h and px[p[1] * w + p[0]] > 24:
                line.add(p)
                todo.append(p)
    globe = bytearray(px)
    for x, y in line:   # (and its faint edge)
        for b in range(max(0, y - 1), min(h, y + 2)):
            for a in range(max(0, x - 1), min(w, x + 2)):
                globe[b * w + a] = 0
    if sum(v > 127 for v in globe) < w * h // 8 or max(globe[(h - 1) * w:]) < 128:
        return m   # (not the picture this is for: nothing cut off at the bottom beside the line)
    rows = [y for y in range(h) if max(globe[y * w:(y + 1) * w]) > 40]
    under = b"".join(bytes(globe[y * w:(y + 1) * w]) for y in range(h - 1, rows[0] - 1, -1))
    return w, h + len(under) // w, bytes(px) + under


def middle(m):
    """What a picture has round its middle, alone: the gear inside the ring the stage builder's has round it."""
    w, h, px = m
    seen = bytearray(w * h)
    todo = [min((i for i in range(w * h) if px[i] > 127), key=lambda i: (i % w - w / 2) ** 2 + (i // w - h / 2) ** 2)]
    seen[todo[0]] = 1
    while todo:
        i = todo.pop()
        for j, ok in ((i - 1, i % w), (i + 1, i % w < w - 1), (i - w, i >= w), (i + w, i < w * (h - 1))):
            if ok and not seen[j] and px[j] > 60:
                seen[j] = 1
                todo.append(j)
    on = [i for i in range(w * h) if seen[i]]
    x0, x1, y0, y1 = min(i % w for i in on), max(i % w for i in on) + 1, min(on) // w, max(on) // w + 1
    return x1 - x0, y1 - y0, b"".join(bytes(px[y * w + x] if seen[y * w + x] else 0 for x in range(x0, x1)) for y in range(y0, y1))


def alike(a, b, n=40):
    """How much of two pictures drawn one over the other, each as big as the other, is the same: 0 to 1."""
    ga, gb = ([m[2][(2 * y + 1) * m[1] // (2 * n) * m[0] + (2 * x + 1) * m[0] // (2 * n)] > 127 for y in range(n) for x in range(n)] for m in (a, b))
    return sum(p and q for p, q in zip(ga, gb)) / max(1, sum(p or q for p, q in zip(ga, gb)))


def gear(pictures):
    """The settings' gear: the side bar's picture most like the gear inside the stage builder's, or that one."""
    t = pictures(layout("edit_stage_menu", "patch")).get("edit_stage_gear^s")
    m = mask(t) if t else None
    if not m:
        return None, "no gear there"
    ref, best = middle(m), (0.6, None, "")
    for n, t in pictures(SIDE_BAR).items():
        if 32 <= max(t[1], t[2]) <= 260:
            p = mask(t)
            if p and 0.85 < p[0] / p[1] < 1.18:
                best = max(best, (alike(p, ref), p, n), key=lambda b: b[0])
    return (best[1], f"{best[2]} (the side bar's)") if best[1] else (ref, "the stage builder's")


def tones(d):
    """{a sound's name: its file} of a .nus3audio: "NUS3", u32 size, then parts of a tag, u32 size and that many bytes - NMOF
    where each name is, ADOF where each sound is and how long, TNNM the names, PACK the sounds; the places are the file's."""
    if d[:4] != b"NUS3":
        raise ValueError("not a nus3audio")
    at, parts = 8, {}
    while at + 8 <= len(d):
        tag = d[at:at + 4]
        if tag == b"AUDI":   # (its tag is eight letters, AUDIINDX)
            at += 4
        size = struct.unpack_from("<I", d, at + 4)[0]
        parts[tag] = (at + 8, size)
        at += 8 + size
        for more in range(16):   # (the next one, should it begin a little further on)
            if d[at + more:at + more + 4] in (b"TNID", b"NMOF", b"ADOF", b"TNNM", b"JUNK", b"PACK"):
                at += more
                break
    (names, nsize), (files, _), (tn, _), (pack, _) = (parts[t] for t in (b"NMOF", b"ADOF", b"TNNM", b"PACK"))
    out = {}
    for i in range(nsize // 4):
        n = struct.unpack_from("<I", d, names + 4 * i)[0]
        where, size = struct.unpack_from("<2I", d, files + 8 * i)
        n = n if n >= tn else tn + n
        where = where if where >= pack else pack + where
        name = d[n:d.index(b"\0", n)].decode("ascii", "replace").lower()
        if where + size <= len(d):
            out[name] = d[where:where + size]
    return out


def sounds(get, log=print):
    try:
        data = get(SOUNDS)
        there = tones(data) if data else {}
    except (struct.error, KeyError, ValueError, IndexError) as e:
        log(f"  {SOUNDS}: not read ({e})")
        there = {}
    parts = []
    for role, name in TONES.items():
        d = there.get(name)
        if d:
            parts.append((role, 3, 0, 0, d))
        log(f"  sound: {role}: {name} " + (f"({d[:4].decode('ascii', 'replace')}, {len(d)} bytes)" if d else "not there"))
    return parts


def collect(get, log=print):
    """[(name, kind, w, h, bytes)]; get(path): a file of data.arc, or None."""
    parts, opened = [], {}

    def pictures(path):
        if path not in opened:
            try:
                data = get(path)
                opened[path] = menu_hand.textures(menu_hand.sarc_files(data)["timg/__Combined.bntx"]) if data else {}
            except (struct.error, KeyError, ValueError, IndexError) as e:
                log(f"  {path}: not read ({e})")
                opened[path] = {}
        return opened[path]
    for name, f in FONTS:
        try:
            data = get(f"prebuilt:/ui/font/{f}.bfotf")
            if data is None:
                raise ValueError("not in the game's data")
            font = unscramble(data)
            parts.append((name, 0, 0, 0, font))
            log(f"  letters: {f} ({len(font)} bytes)")
        except ValueError as e:
            log(f"  letters: {f}: {e}")
    options = {}
    for n, t in pictures(OPTIONS).items():
        if 48 <= max(t[1], t[2]) <= 260 and min(t[1], t[2]) >= 40:
            m = mask(t)
            if m and min(m[0], m[1]) >= 32:
                options[n] = m
    for role, (looks, (path, name)) in ICONS.items():
        best = min(((unlike(shape(m), looks), n) for n, m in options.items()), default=(9, "")) if looks else (9, "")
        if best[0] < FITS:
            m = options[best[1]]
            if role == "online":
                m = whole_globe(m)
            name = f"{best[1]} (the Options screen's, {best[0]:.2f} off)"
        else:
            t = pictures(path).get(name)
            m = mask(t) if t else None
        if m:
            parts.append((role, 1, m[0], m[1], m[2]))
            log(f"  icon: {role}: {name}, {m[0]} x {m[1]}")
        else:
            log(f"  icon: {role}: {name} not there")
    m, name = gear(pictures)
    if m:
        parts.append(("gear", 1, *m))
    log(f"  icon: gear: {name}")
    for role, name in PADS.items():
        t = pictures(layout("chara_select_base")).get(name)
        m = mask(t) if t else None
        if m:
            parts.append((role, 1, *m))
            log(f"  icon: {role}: {name}, {m[0]} x {m[1]}")
        else:
            log(f"  icon: {role}: {name} not there")
    return parts + sounds(get, log) + fighters(get, log)


def write(parts, out):
    at = len(MAGIC) + 4 + 44 * len(parts)
    head, body = [MAGIC + struct.pack("<I", len(parts))], []
    for name, kind, w, h, data in parts:
        head.append(struct.pack("<24s5I", name.encode(), kind, w, h, at, len(data)))
        body.append(data)
        at += len(data)
    with open(out + ".tmp", "wb") as f:
        f.write(b"".join(head + body))
    os.replace(out + ".tmp", out)


def made(out=OUT):
    try:
        with open(out, "rb") as f:
            return f.read(len(MAGIC)) == MAGIC and os.path.getmtime(out) >= os.path.getmtime(os.path.abspath(__file__))
    except OSError:
        return False


def ensure(log=print, cfg=None, out=OUT, again=False):
    """dump/menu_skin.bin made unless it is there and newer than this tool. Never a reason for a build to fail."""
    if made(out) and not again:
        return True
    try:
        from arc import Arc
        modules = os.path.join(ROOT, "dump", "modules")
        vanilla = os.path.join(modules, "romfs_vanilla.cfg")   # (the game's own files, whatever mods are on)
        arc = Arc(cfg or (vanilla if os.path.isfile(vanilla) else os.path.join(modules, "romfs.cfg")))

        def get(path):
            try:
                return arc.get(path)
            except SystemExit as e:
                raise ValueError(str(e))
        parts = collect(get, log)
        if not parts:
            raise ValueError("none of it was found")
        write(parts, out)
        log(f"  the settings menu's letters and icons, from your game: {out}")
        return True
    except (Exception, SystemExit) as e:
        log(f"  the settings menu's letters and icons could not be taken out ({e}): it draws without them")
        return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--romfs-cfg")
    ap.add_argument("--out", default=OUT)
    ap.add_argument("--again", action="store_true", help="make it again")
    a = ap.parse_args()
    return 0 if ensure(cfg=a.romfs_cfg, out=a.out, again=a.again) else 1


if __name__ == "__main__":
    sys.exit(main())
