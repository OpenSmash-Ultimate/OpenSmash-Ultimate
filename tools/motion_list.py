#!/usr/bin/env python3
"""A motion_list.yml (a mod's text source) as the motion_list.bin the game reads, as ARCropolis makes it when the game starts
(its motion_lib). For a mod added to a game that is open (tools/live_table.py).

The .bin: magic u64, the motion path's hash40 u64, how many u64, then each motion:
  its hash40 u64, game_script u64, flags u16, blend_frames u8, animations u8, the size of what follows them u32 (8 a script,
  4 more with the extra), the animations' hash40s, their unk u8s (up to 4 bytes), the scripts' hash40s, the extra
  (xlu_start, xlu_end, cancel_frame, no_stop_intp: u8 each)."""
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from prc import hash40  # noqa: E402

MAGIC = 0x06f5fea1e8
FLAGS = ("turn", "loop", "move", "fix_trans", "fix_rot", "fix_scale", "unk_40", "unk_80", "unk_100", "unk_200", "unk_400",
         "unk_800", "unk_1000", "unk_2000")
EXTRA = ("xlu_start", "xlu_end", "cancel_frame", "no_stop_intp")


class Error(Exception):
    pass


def value(text):
    text = text.strip()
    if text[:1] in "'\"" and text[-1:] == text[:1] and len(text) > 1:
        return text[1:-1]
    if text in ("true", "false"):
        return text == "true"
    if text in ("null", "~", ""):
        return None
    if text == "[]":
        return []
    return text


def number(v, most=255):
    try:
        n = int(v, 0) if isinstance(v, str) else int(v)
    except (TypeError, ValueError):
        raise Error(f"{v!r} is not a number")
    if not 0 <= n <= most:
        raise Error(f"{n} is out of range")
    return n


def hash_of(name):
    if name is None:
        return 0
    if isinstance(name, str) and name[:2].lower() == "0x":
        try:
            return int(name, 16) & 0xFFFFFFFFFF
        except ValueError:
            raise Error(f"{name!r} is not a hash")
    if not isinstance(name, str):
        name = {True: "true", False: "false"}[name] if isinstance(name, bool) else ""
    return hash40(name)


def tree(text):
    """The YAML these files use: maps and lists by their indents, plain values."""
    lines = []
    for raw in text.lstrip("\ufeff").splitlines():
        line = raw.rstrip()
        body = line.lstrip(" ")
        if body and not body.startswith("#") and body != "---":
            if "\t" in line[:len(line) - len(body)]:
                raise Error("a tab in its indents")
            lines.append((len(line) - len(body), body))

    def split(body):
        if body[:1] in "'\"":
            end = body.find(body[0], 1)
            if end > 0 and body[end + 1:end + 2] == ":":
                return body[1:end], body[end + 2:]
        name, colon, rest = body.partition(":")
        if not colon or rest and rest[0] != " ":
            raise Error(f"a line it can't read: {body[:60]}")
        return name, rest

    def node(i, indent):
        """(what the lines from i on, indented so, say; the line after them)"""
        if lines[i][1].startswith("- ") or lines[i][1] == "-":
            out = []
            while i < len(lines) and lines[i][0] == indent and (lines[i][1].startswith("- ") or lines[i][1] == "-"):
                body = lines[i][1][2:].lstrip()
                try:
                    is_map = body[:1] and split(body) is not None
                except Error:
                    is_map = False
                if is_map:   # (a map in the list: its first line is after the dash)
                    inner = indent + len(lines[i][1]) - len(body)
                    lines[i] = (inner, body)
                    v, i = node(i, inner)
                else:
                    v, i = value(body), i + 1
                out.append(v)
            return out, i
        out = {}
        while i < len(lines) and lines[i][0] == indent and not lines[i][1].startswith("- "):
            name, rest = split(lines[i][1])
            i += 1
            if rest.strip():
                out[name] = value(rest)
            elif i < len(lines) and (lines[i][0] > indent or lines[i][0] == indent and lines[i][1].startswith("- ")):
                out[name], i = node(i, lines[i][0])
            else:
                out[name] = None
        return out, i
    if not lines:
        raise Error("it is empty")
    out, i = node(0, lines[0][0])
    if i != len(lines):
        raise Error(f"a line it can't read: {lines[i][1][:60]}")
    return out


def make(text):
    """The .bin's bytes of a .yml's text."""
    top = tree(text)
    motions = top.get("list") if isinstance(top, dict) else None
    if not isinstance(motions, dict) or "motion_path" not in top:
        raise Error("it is no motion list")
    out = [struct.pack("<3Q", MAGIC, hash_of(top["motion_path"]), len(motions))]
    for name, m in motions.items():
        if not isinstance(m, dict) or not isinstance(m.get("flags"), dict):
            raise Error(f"{name}: not as a motion is")
        missing = [f for f in FLAGS if f not in m["flags"]]
        if missing:
            raise Error(f"{name}: no {missing[0]}")
        flags = sum(1 << i for i, f in enumerate(FLAGS) if m["flags"][f] is True)
        anims, scripts, extra = m.get("animations") or [], m.get("scripts") or [], m.get("extra")
        if len(anims) > 255 or not all(isinstance(a, dict) for a in anims):
            raise Error(f"{name}: its animations")
        out.append(struct.pack("<2QH2BI", hash_of(name), hash_of(m.get("game_script")), flags, number(m.get("blend_frames") or 0), len(anims),
                               8 * len(scripts) + (4 if extra else 0)))
        out += [struct.pack("<Q", hash_of(a.get("name"))) for a in anims]
        unk = bytes(number(a.get("unk") or 0) for a in anims)
        out.append(unk + b"\0" * (-len(unk) % 4))
        out += [struct.pack("<Q", hash_of(s)) for s in scripts]
        if extra:
            out.append(bytes(number(extra.get(k) or 0) for k in EXTRA))
    return b"".join(out)


def motions(raw):
    """{motion hash: its bytes} of a .bin, for comparing."""
    magic, _path, n = struct.unpack_from("<3Q", raw, 0)
    if magic != MAGIC:
        raise Error("it is no motion list")
    at, out = 24, {}
    for _ in range(n):
        h, _game, _flags, _blend, anims, size = struct.unpack_from("<2QH2BI", raw, at)
        end = at + 24 + 8 * anims + (anims + 3 & ~3) + size
        out[h] = raw[at:end]
        at = end
    if at != len(raw):
        raise Error("its motions don't fill it")
    return out


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("motion_list.py <motion_list.yml> <motion_list.bin to write>")
    with open(sys.argv[1], encoding="utf-8") as f:
        made = make(f.read())
    with open(sys.argv[2], "wb") as f:
        f.write(made)
