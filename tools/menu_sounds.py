#!/usr/bin/env python3
"""Menu sounds for the launcher, out of the player's own game.

    menu_sounds.py --out <dir> [--romfs-cfg <romfs.cfg>] <name> ...

The game keeps the sounds of its menus as named tracks ("se_system_cursor") of one sound bank,
sound/bank/common/se_common: a .nus3audio with the tracks and a .nus3bank that says how loud each one
is (names, formats and order seen in 13.0.5's). Each one asked for is written into <dir> as <name>.wav
(16 bit, at the track's own rate, as loud as the bank sets it or as 16 bits can hold), which the launcher keeps there and plays
(OpenSmash.Avalonia/Core/GameSounds.cs). Nothing is sent anywhere, and nothing is written outside <dir>.

One line for each: "ok <name>" or "none <name>" (not in this game, or not in a format read here). Exit
code 2 when the game's files are not there or cannot be read.

Only plain IDSP tracks (DSP-ADPCM, what every track of that bank is) are read. The files' layout is
described in ssbu-recomp/fighter_sdk/tools/brawl/sound_convert.py. What the game's mixer does beyond the
bank's own volume (groups, effects) is not copied.
"""
import argparse
import math
import os
import re
import struct
import sys
import wave
from array import array

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import arc  # noqa: E402

BANK = "sound/bank/common/se_common"
NAME = re.compile(r"[a-z0-9_]+")
PLAIN_TONE = 0x87E7FFFF       # the field mask of a plain tone's record (sound_convert.py: PLAIN_H1)


def tracks(d):
    """{name: data} of a .nus3audio; the tracks without data are left out."""
    if d[:4] != b"NUS3" or d[8:16] != b"AUDIINDX":
        raise ValueError("not a nus3audio file")
    size, n = struct.unpack_from("<II", d, 16)
    sections, p = {}, 20 + size
    while p + 8 <= len(d):
        size = struct.unpack_from("<I", d, p + 4)[0]
        sections[d[p:p + 4]] = p + 8
        p += 8 + size
    names = struct.unpack_from(f"<{n}I", d, sections[b"NMOF"])
    places = struct.unpack_from(f"<{2 * n}I", d, sections[b"ADOF"])
    out = {}
    for i, at in enumerate(names):
        start, size = places[2 * i:2 * i + 2]
        if size:
            out[d[at:d.index(b"\0", at)].decode("latin-1")] = d[start:start + size]
    return out


def volumes(d):
    """{name: decibels} of a .nus3bank's plain tones."""
    if d[:4] != b"NUS3" or d[8:16] != b"BANKTOC ":
        raise ValueError("not a nus3bank file")
    n = struct.unpack_from("<I", d, 20)[0]
    toc = [struct.unpack_from("<4sI", d, 24 + 8 * i) for i in range(n)]
    p, tone = 24 + 8 * n, None
    for tag, size in toc:
        if tag == b"TONE":
            tone = d[p + 8:p + 8 + size]
        p += 8 + size
    if tone is None:
        raise ValueError("a nus3bank without tones")
    out = {}
    for i in range(struct.unpack_from("<I", tone, 0)[0]):
        at, size = struct.unpack_from("<II", tone, 4 + 8 * i)
        rec = tone[at:at + size]
        if size <= 12 or struct.unpack_from("<I", rec, 4)[0] != PLAIN_TONE:
            continue
        end = 13 + rec[12]            # (the name's length, its NUL counted, then the name)
        body = end + -end % 4
        db = struct.unpack_from("<f", rec, body + 16)[0]
        if math.isfinite(db):
            out[rec[13:end].rstrip(b"\0").decode("latin-1")] = db
    return out


def decode(d):
    """(channels, rate, one list of samples a channel) of an IDSP track."""
    if d[:4] != b"IDSP":
        raise ValueError("not an IDSP track")
    channels, rate, samples, _, _, step, heads, head, start, size = struct.unpack_from(">10I", d, 8)
    if not (1 <= channels <= 2 and 8000 <= rate <= 96000 and samples <= 60 * rate):
        raise ValueError(f"{channels} channels, {rate} Hz, {samples} samples")
    step = step or size               # (0: one channel after the other)
    out = []
    for c in range(channels):
        at = heads + head * c
        coefs = struct.unpack_from(">16h", d, at + 0x1C)
        h1, h2 = struct.unpack_from(">2h", d, at + 0x40)
        raw = b"".join(d[start + b * channels + c * step:][:step] for b in range(0, size, step))
        if len(raw) * 7 // 4 < samples:
            raise ValueError("a track cut short")
        pcm = []
        for frame in range(0, len(raw), 8):   # (a frame: a header byte and 14 samples of 4 bits)
            if len(pcm) >= samples:
                break
            scale, pair = 1 << (raw[frame] & 15), raw[frame] >> 4 & 7
            c1, c2 = coefs[2 * pair:2 * pair + 2]
            for byte in raw[frame + 1:frame + 8]:
                for nibble in (byte >> 4, byte & 15):
                    v = (((nibble - 16 if nibble > 7 else nibble) * scale << 11) + 1024 + c1 * h1 + c2 * h2) >> 11
                    v = -32768 if v < -32768 else 32767 if v > 32767 else v
                    pcm.append(v)
                    h2, h1 = h1, v
        out.append(pcm[:samples])
    return channels, rate, out


def write_wave(path, rate, channels, db):
    # (a few of the bank's are louder than 16 bits can hold, se_system_check_on by 3 dB: softer then, not cut off)
    loud = min(10 ** (db / 20), 32767 / (max((abs(v) for c in channels for v in c), default=0) or 1))
    mixed = array("h", (max(-32768, min(32767, round(v * loud))) for at in zip(*channels) for v in at))
    if sys.byteorder == "big":
        mixed.byteswap()
    with wave.open(path, "wb") as w:
        w.setnchannels(len(channels))
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(mixed.tobytes())


def extract(game, names, out, log=print):
    """Write every sound asked for into `out`; returns how many were there."""
    audio, bank = game.get(BANK + ".nus3audio"), game.get(BANK + ".nus3bank")
    if audio is None:
        raise SystemExit("no menu sounds in this game")
    there, loud = tracks(audio), volumes(bank) if bank else {}
    os.makedirs(out, exist_ok=True)
    n = 0
    for name in names:
        try:
            _, rate, pcm = decode(there[name])
        except (KeyError, ValueError, struct.error):
            log(f"none {name}")
            continue
        target = os.path.join(out, name + ".wav")
        write_wave(target + ".tmp", rate, pcm, loud.get(name, 0))
        os.replace(target + ".tmp", target)   # (never half a file under the name the launcher reads)
        log(f"ok {name}")
        n += 1
    return n


def game_cfg(modules):
    """The game as it is (tools/mods.py keeps it aside when mods are built into romfs.cfg), else what there is."""
    vanilla = os.path.join(modules, "romfs_vanilla.cfg")
    return vanilla if os.path.isfile(vanilla) else os.path.join(modules, "romfs.cfg")


def main(argv=None):
    ap = argparse.ArgumentParser(description="Menu sounds out of the player's own game.")
    ap.add_argument("names", nargs="+", help="a track's name, such as se_system_cursor")
    ap.add_argument("--out", required=True)
    ap.add_argument("--romfs-cfg", default=game_cfg(os.path.join(arc.ROOT, "dump", "modules")))
    a = ap.parse_args(argv)
    for name in a.names:
        if not NAME.fullmatch(name):
            raise SystemExit(f"not a track's name: {name}")
    if not os.path.isfile(a.romfs_cfg):
        print("the game's files are not set up", file=sys.stderr)
        return 2
    try:
        extract(arc.Arc(a.romfs_cfg), a.names, a.out)
    except (OSError, ValueError, KeyError, struct.error, SystemExit) as e:   # (arc.py says a damaged or other game with SystemExit)
        print(f"the game's files could not be read: {e}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
