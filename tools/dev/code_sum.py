# SPDX-License-Identifier: GPL-3.0-or-later
"""The checksum of a game library's code, as a pre-release's launcher sends it with a crash (OpenSmash.Core/GameCode.cs,
fault_code_sum): the first 16 hex digits of the SHA-256 of the .text section. The same sum: the same code, so an offset of
that crash can be looked up here.

  python tools/dev/code_sum.py [build/ssbu_game.dll ...]"""
import hashlib
import struct
import sys


def code_sum(path):
    """(sum, link time as 8 hex digits, bytes of code); ValueError: no such section"""
    with open(path, "rb") as f:
        head = f.read(4096)
        pe = struct.unpack_from("<i", head, 0x3C)[0] if len(head) >= 64 and head[:2] == b"MZ" else -1
        if not 64 <= pe <= len(head) - 24 or head[pe:pe + 4] != b"PE\0\0":
            raise ValueError(path + ": not a Windows library")
        count, stamp, optional = struct.unpack_from("<H", head, pe + 6)[0], struct.unpack_from("<I", head, pe + 8)[0], struct.unpack_from("<H", head, pe + 20)[0]
        for at in range(pe + 24 + optional, min(pe + 24 + optional + 40 * count, len(head) - 39), 40):
            if head[at:at + 8].rstrip(b"\0") != b".text":
                continue
            size, start = struct.unpack_from("<II", head, at + 16)
            f.seek(start)
            h, left = hashlib.sha256(), size
            while left:
                part = f.read(min(left, 1 << 20))
                if not part:
                    raise ValueError(path + ": cut short")
                h.update(part)
                left -= len(part)
            return h.hexdigest()[:16], f"{stamp:08x}", size
    raise ValueError(path + ": no code section")


if __name__ == "__main__":
    for p in sys.argv[1:] or ["build/ssbu_game.dll"]:
        print("%s  linked %s  %d bytes of code  " % code_sum(p) + p)
