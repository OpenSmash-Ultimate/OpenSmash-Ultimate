#!/usr/bin/env python3
"""The character select's hand as a picture for the mouse in the other menus (runtime/gpu_window.c): read from the
player's own game files, nothing of the game kept here.

The hand is the layout com_lct_hand, in the character select's base layout (ui/layout/menu/chara_select/
chara_select_base, data.arc path hash40 BASE below): three pictures one over the other, each a 200 x 220 texture of
two channels (BC5: brightness, opacity; the materials' black 0 and white 1, so drawn as they are), shown 160 x 176:
hand_base (the glove), hand_shadow1 (its motion marks), hand_shadow2 (its outline and shadow), in that order. Its
textures are one set a state: wait (the open hand), on (pointing), hold, put. Written: dump/menu_hand.bin -
"OSHAND1\\0", u32 width, height, the fingertip's x, y (the pointing glove's highest opaque point), then the wait
and the on pictures, RGBA (not premultiplied), rows from the top.

Usage: menu_hand.py [--romfs-cfg <romfs.cfg>] [--layout <a layout.arc of it>] [--out <file>]
"""
import argparse
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = 0x3d8e900587   # (the character select's base layout.arc)
STATES = ("wait", "on")
PARTS = ("base", "shadow1", "shadow2")


def sarc_files(d):
    data_at, = struct.unpack_from("<I", d, 0xC)
    n, = struct.unpack_from("<H", d, 0x14 + 6)
    names = 0x14 + 12 + 16 * n + 8
    out = {}
    for i in range(n):
        _h, attr, start, end = struct.unpack_from("<IIII", d, 0x14 + 12 + 16 * i)
        at = names + (attr & 0xFFFFFF) * 4
        out[d[at:d.index(b"\0", at)].decode("latin1")] = d[data_at + start:data_at + end]
    return out


def textures(b):
    count, = struct.unpack_from("<I", b, 0x24)
    info, = struct.unpack_from("<Q", b, 0x28)
    out = {}
    for i in range(count):
        p, = struct.unpack_from("<Q", b, info + 8 * i)
        fmt, = struct.unpack_from("<I", b, p + 0x1C)
        w, h = struct.unpack_from("<II", b, p + 0x24)
        lay, = struct.unpack_from("<I", b, p + 0x34)
        size, = struct.unpack_from("<I", b, p + 0x50)
        no, = struct.unpack_from("<Q", b, p + 0x60)
        ln, = struct.unpack_from("<H", b, no)
        ptrs, = struct.unpack_from("<Q", b, p + 0x70)
        data, = struct.unpack_from("<Q", b, ptrs)
        out[b[no + 2:no + 2 + ln].decode("latin1")] = (fmt, w, h, lay & 7, b[data:data + size])
    return out


def deswizzle(raw, wb, hb, bpp, bhl):
    """Tegra block-linear to rows of blocks"""
    bh = 1 << bhl
    pitch = (wb * bpp + 63) // 64 * 64
    out = bytearray(wb * bpp * hb)
    rb = wb * bpp
    for y in range(hb):
        gy, yy = divmod(y, 8)
        blk, gyin = divmod(gy, bh)
        for x in range(0, rb, 16):
            a = ((blk * (pitch // 64) + x // 64) * bh * 512 + gyin * 512 + ((x % 64) // 32) * 256 + (yy // 2) * 64
                 + ((x % 32) // 16) * 32 + (yy % 2) * 16)
            n = min(16, rb - x)
            out[y * rb + x:y * rb + x + n] = raw[a:a + n]
    return bytes(out)


def bc4_block(b):
    a0, a1 = b[0], b[1]
    if a0 > a1:
        pal = [a0, a1] + [((7 - i) * a0 + i * a1) // 7 for i in range(1, 7)]
    else:
        pal = [a0, a1] + [((5 - i) * a0 + i * a1) // 5 for i in range(1, 5)] + [0, 255]
    bits = int.from_bytes(b[2:8], "little")
    return [pal[(bits >> (3 * k)) & 7] for k in range(16)]


def bc5(raw, w, h):
    """two 8-bit channels, w x h"""
    wb, hb = (w + 3) // 4, (h + 3) // 4
    r = bytearray(w * h)
    g = bytearray(w * h)
    for by in range(hb):
        for bx in range(wb):
            o = (by * wb + bx) * 16
            cr, cg = bc4_block(raw[o:o + 8]), bc4_block(raw[o + 8:o + 16])
            for k in range(16):
                x, y = bx * 4 + k % 4, by * 4 + k // 4
                if x < w and y < h:
                    r[y * w + x] = cr[k]
                    g[y * w + x] = cg[k]
    return r, g


def over(dst, rgb, a):
    """dst (straight RGBA) under a layer of grey rgb, opacity a"""
    for i in range(len(a)):
        sa = a[i] / 255.0
        if sa <= 0:
            continue
        da = dst[4 * i + 3] / 255.0
        oa = sa + da * (1 - sa)
        for c in range(3):
            dst[4 * i + c] = int(round((rgb[i] * sa + dst[4 * i + c] * da * (1 - sa)) / oa))
        dst[4 * i + 3] = int(round(oa * 255))


def hand(layout):
    tex = textures(sarc_files(layout)["timg/__Combined.bntx"])
    w = h = None
    pics = []
    for st in STATES:
        img = None
        glove = None
        for part in PARTS:
            fmt, tw, th, bhl, raw = tex[f"com_lct_hand_{part}_{st}^t"]
            if fmt >> 8 != 0x1E:
                raise SystemExit(f"com_lct_hand_{part}_{st}: format {fmt:#x}, not the two-channel one (BC5) looked for")
            w, h = tw, th
            if img is None:
                img = bytearray(w * h * 4)
            r, g = bc5(deswizzle(raw, (w + 3) // 4, (h + 3) // 4, 16, bhl), w, h)
            over(img, r, g)
            if part == "base":
                glove = g
        pics.append(bytes(img))
    # (the pointing glove's own highest opaque point, not its outline's)
    tip = next(((x, y) for y in range(h) for x in range(w) if glove[y * w + x] > 128), (0, 0))
    return w, h, tip, pics


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--romfs-cfg")
    ap.add_argument("--layout")
    ap.add_argument("--out", default=os.path.join(ROOT, "dump", "menu_hand.bin"))
    a = ap.parse_args()
    if a.layout:
        with open(a.layout, "rb") as f:
            data = f.read()
    else:
        from arc import Arc
        data = Arc(a.romfs_cfg or os.path.join(ROOT, "dump", "modules", "romfs.cfg")).get(BASE)
        if not data:
            raise SystemExit("the character select's base layout is not in this game's data.arc")
    w, h, tip, pics = hand(data)
    with open(a.out, "wb") as f:
        f.write(b"OSHAND1\0" + struct.pack("<4I", w, h, tip[0], tip[1]) + b"".join(pics))
    print(f"the hand: {w} x {h}, its fingertip at {tip[0]}, {tip[1]} -> {a.out}")


if __name__ == "__main__":
    main()
