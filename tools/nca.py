#!/usr/bin/env python3
"""Minimal NCA3 reader: header decryption, section listing, ExeFS (PFS0) and RomFS access.

Usage:
  nca.py info      <file.nca> --keys <dir>
  nca.py exefs     <file.nca> --keys <dir> --out <dir>
  nca.py romfs-ls  <file.nca> --keys <dir>
  nca.py romfs-get <file.nca> --keys <dir> --out <dir> [--match <substr>] [--flat]
  nca.py romfs-cfg <file.nca> --keys <dir> --out <romfs.cfg> [--in-place]
  nca.py aoc-cfg   <dir or file>... --keys <dir> --out <aoc.cfg> [--app <title id>] [--merge]

aoc-cfg lists the add-on content (DLC) in a folder, from the metadata of each package, for the
runtime's nn::aoc: a registered-content folder (e.g. yuzu's nand/user/Contents/registered) or a
folder of DLC .nsp/.xci/.nsz files, or both; or package files named one by one. --merge adds them
to the list --out already holds (the launcher's Settings > DLC) instead of writing it anew.

The romfs-* commands also take a RomFS image on its own (a romfs.bin another tool wrote) or a
romfs.cfg (the file the runtime reads, plain or layered - see RomfsImage) in place of the NCA;
those need no keys.

Key material is read from <dir>/prod.keys and <dir>/title.keys (and the tickets inside an NSP)
and is never printed.
"""
import argparse
import bisect
import os
import struct
import sys
import time
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # (nsz.py, under any Python: the installer's own keeps this folder out)

from Cryptodome.Cipher import AES

import aes_ctr  # noqa: E402
import patient  # noqa: E402

MEDIA_UNIT = 0x200
CONTENT_TYPES = {0: "Program", 1: "Meta", 2: "Control", 3: "Manual", 4: "Data", 5: "PublicData"}
ENC_TYPES = {0: "Auto", 1: "None", 2: "XTS", 3: "CTR", 4: "BKTR"}
FS_TYPES = {0: "RomFS", 1: "PartitionFS"}


def load_keys(path):
    keys = {}
    if not os.path.exists(path):
        return keys
    with open(path, "r", encoding="utf-8", errors="ignore") as f:
        for line in f:
            if "=" not in line:
                continue
            k, v = line.split("=", 1)
            try:
                keys[k.strip().lower()] = bytes.fromhex(v.strip())
            except ValueError:
                pass
    return keys


def xts_decrypt(key32, data, sector0=0, sector_size=MEDIA_UNIT):
    """AES-128-XTS with Nintendo's big-endian sector tweak."""
    k1 = AES.new(key32[:16], AES.MODE_ECB)
    k2 = AES.new(key32[16:], AES.MODE_ECB)
    mask = (1 << 128) - 1
    out = bytearray()
    for s in range(len(data) // sector_size):
        t = int.from_bytes(k2.encrypt((sector0 + s).to_bytes(16, "big")), "little")
        sec = data[s * sector_size:(s + 1) * sector_size]
        for b in range(0, sector_size, 16):
            c = int.from_bytes(sec[b:b + 16], "little") ^ t
            p = int.from_bytes(k1.decrypt(c.to_bytes(16, "little")), "little") ^ t
            out += p.to_bytes(16, "little")
            t <<= 1
            if t >> 128:
                t = (t & mask) ^ 0x87
    return bytes(out)


class Section:
    def __init__(self, nca, index, start, end, fsh):
        self.nca = nca
        self.index = index
        self.start = start
        self.end = end
        self.fs_type = fsh[0x02]
        self.hash_type = fsh[0x03]
        self.enc_type = fsh[0x04]
        self.ctr_hi = bytes(reversed(fsh[0x140:0x148]))
        if self.hash_type == 2:      # HierarchicalSha256 -> PFS0
            self.data_off, self.data_size = struct.unpack_from("<QQ", fsh, 0x40)
        elif self.hash_type == 3:    # HierarchicalIntegrity (IVFC) -> RomFS in level 6
            self.data_off, self.data_size = struct.unpack_from("<QQ", fsh, 0x18 + 5 * 0x18)
        else:
            self.data_off, self.data_size = 0, end - start

    def read_raw(self, off, size, ctr_hi=None):
        """Read decrypted bytes at an offset relative to the section start. `ctr_hi` replaces
        the section's upper counter (an update's RomFS changes it per region: see update.py)."""
        if self.nca.split and self.start + off + size <= self.nca.split.end:   # (decrypted already, in a file of its own)
            return self.nca.split.read(self.start + off, size)
        if self.enc_type == 1 or self.nca.plaintext:
            self.nca.f.seek(self.nca.base + self.start + off)
            return self.nca.f.read(size)
        if self.enc_type not in (3, 4):
            raise NotImplementedError(f"encryption type {ENC_TYPES.get(self.enc_type, self.enc_type)}")
        absolute = self.start + off
        aligned = absolute & ~0xF
        pad = absolute - aligned
        length = (pad + size + 0xF) & ~0xF
        self.nca.f.seek(self.nca.base + aligned)
        iv = (ctr_hi or self.ctr_hi) + (aligned >> 4).to_bytes(8, "big")
        return bytes(memoryview(aes_ctr.crypt(self.nca.body_key, iv, self.nca.f.read(length)))[pad:pad + size])

    def read(self, off, size):
        """Read from the section's payload (the PFS0 / RomFS image)."""
        return self.read_raw(self.data_off + off, size)


class Nca:
    def __init__(self, path, keydir, offset=0, title_keys=None):
        """An NCA file, or one inside a container (an NSP) at `offset`; `title_keys` adds
        rights id -> encrypted title key pairs (the container's tickets) to title.keys."""
        self.path = path
        self.base = offset
        self.split = None
        if os.path.exists(path + ".split"):   # (an .nsz's plain copy, split: tools/nsz.py)
            import nsz
            self.split = nsz.Split.of(path, offset)
        self.f = open(path, "rb")
        self.f.seek(offset)
        prod = load_keys(os.path.join(keydir, "prod.keys"))
        title = load_keys(os.path.join(keydir, "title.keys"))
        title.update(title_keys or {})
        if "header_key" not in prod:
            raise SystemExit("prod.keys has no header_key")
        self.prod = prod
        raw = self.f.read(0xC00)
        # some dumps store the whole content already decrypted, header and sections alike
        self.plaintext = raw[0x200:0x204] == b"NCA3"
        hdr = raw if self.plaintext else xts_decrypt(prod["header_key"], raw)
        self.magic = hdr[0x200:0x204]
        if self.magic != b"NCA3":
            raise SystemExit(f"unsupported NCA magic {self.magic!r} (bad header_key?)")
        self.content_type = hdr[0x205]
        self.kaek_index = hdr[0x207]
        self.size, self.title_id = struct.unpack_from("<QQ", hdr, 0x208)
        self.sdk_version = struct.unpack_from("<I", hdr, 0x21C)[0]
        gen = max(hdr[0x206], hdr[0x220])
        self.key_gen = gen - 1 if gen else 0
        self.rights_id = hdr[0x230:0x240]
        self.has_rights = any(self.rights_id)

        if self.plaintext:
            # nothing to decrypt, so no key: a copy `decrypt` wrote keeps its rights id, and the
            # ticket with its title key stayed in the NSP it came from
            self.body_key = None
        elif self.has_rights:
            tk = title.get(self.rights_id.hex())
            kek = prod.get(f"titlekek_{self.key_gen:02x}")
            if tk is None or kek is None:
                raise SystemExit("missing title key or titlekek for this content")
            self.body_key = AES.new(kek, AES.MODE_ECB).decrypt(tk)
        else:
            name = ("application", "ocean", "system")[self.kaek_index]
            kak = prod.get(f"key_area_key_{name}_{self.key_gen:02x}")
            if kak is None:
                raise SystemExit(f"missing key_area_key_{name}_{self.key_gen:02x}")
            area = AES.new(kak, AES.MODE_ECB).decrypt(hdr[0x300:0x340])
            self.body_key = area[0x20:0x30]

        self.sections = []
        for i in range(4):
            s, e = struct.unpack_from("<II", hdr, 0x240 + i * 0x10)
            if not e:
                continue
            fsh = hdr[0x400 + i * 0x200:0x600 + i * 0x200]
            sec = Section(self, i, s * MEDIA_UNIT, e * MEDIA_UNIT, fsh)
            sec.fs_header = fsh
            self.sections.append(sec)

    def section(self, fs_type):
        for s in self.sections:
            if s.fs_type == fs_type:
                return s
        return None


class PlainRomfs:
    """A RomFS image in a file of its own, read in place."""
    def __init__(self, path):
        self.f = open(path, "rb")
        self.start = self.data_off = 0
        self.enc_type = 1

    def read(self, off, size):
        self.f.seek(off)
        return self.f.read(size)


def is_plain_romfs(path):
    with open(path, "rb") as f:
        head = f.read(8)
    return len(head) == 8 and struct.unpack("<Q", head)[0] == 0x50


# ---- containers: NSP (a PFS0 of NCAs, tickets and certificates), XCI (HFS0 partitions) ---------
def partition_files(f, at, hfs):
    """[(name, offset in the file, size)] of the PFS0 (0x18-byte entries) or HFS0 (0x40-byte
    entries) partition at `at`; the data follows the header."""
    f.seek(at)
    head = f.read(0x10)
    magic, esz = (b"HFS0", 0x40) if hfs else (b"PFS0", 0x18)
    if head[:4] != magic:
        raise SystemExit(f"{f.name}: no {magic.decode()} partition at byte {at:#x}")
    count, strsz = struct.unpack_from("<II", head, 4)
    table = f.read(count * esz + strsz)
    strings = table[count * esz:]
    base = at + 0x10 + count * esz + strsz
    out = []
    for i in range(count):
        off, size, name_off = struct.unpack_from("<QQI", table, i * esz)
        out.append((strings[name_off:strings.index(b"\0", name_off)].decode(), base + off, size))
    return out


def pfs0_files(path):
    """[(name, offset in the file, size)] of a PFS0 container such as an NSP."""
    with open(path, "rb") as f:
        return partition_files(f, 0, False)


def xci_files(path):
    """[(name, offset, size)] of an XCI's secure partition: the game's NCAs."""
    with open(path, "rb") as f:
        head = f.read(0x200)
        if head[0x100:0x104] != b"HEAD":
            raise SystemExit(f"{path}: not an XCI")
        root = struct.unpack_from("<Q", head, 0x130)[0]
        for name, off, _size in partition_files(f, root, True):   # (offsets count from the root header's end)
            if name == "secure":
                return partition_files(f, off, True)
    raise SystemExit(f"{path}: the XCI has no secure partition")


def container_kind(path):
    """"nsp", "xci" or "nca" by content, not name."""
    with open(path, "rb") as f:
        head = f.read(0x200)
    return "nsp" if head[:4] == b"PFS0" else "xci" if head[0x100:0x104] == b"HEAD" else "nca"


def container_files(path):
    """The NCAs a file holds: [(name, offset, size)] - itself when it is a bare .nca."""
    kind = container_kind(path)
    if kind == "nsp":
        return [e for e in pfs0_files(path) if e[0].endswith(".nca")]
    if kind == "xci":
        return [e for e in xci_files(path) if e[0].endswith(".nca")]
    return [(os.path.basename(path), 0, os.path.getsize(path))]


# signature type -> where a ticket's body starts (the type, the signature, its padding)
TICKET_SIG = {0x10000: 0x240, 0x10001: 0x140, 0x10002: 0x80, 0x10003: 0x240, 0x10004: 0x140, 0x10005: 0x80}


def nsp_title_keys(path):
    """rights id (hex) -> encrypted title key, from the common tickets in an NSP (a game card's
    NCAs need none: their keys are in their own key areas)."""
    keys = {}
    if container_kind(path) != "nsp":
        return keys
    with open(path, "rb") as f:
        for name, off, size in pfs0_files(path):
            if not name.endswith(".tik"):
                continue
            f.seek(off)
            t = f.read(size)
            body = TICKET_SIG.get(struct.unpack_from("<I", t)[0])
            if body is None or t[body + 0x141] != 0:   # personalized tickets need the console's key
                continue
            keys[t[body + 0x160:body + 0x170].hex()] = t[body + 0x40:body + 0x50]
    return keys


def container_cut(path):
    """Whether an NSP or XCI ends before the last of the NCAs its table lists: a copy or a download cut short. (Not asked
    of an .nsz's plain copy, whose bytes lie in several files: tools/nsz.py.)"""
    if os.path.exists(path + ".split"):
        return False
    size = os.path.getsize(path)
    return any(off + n > size for _name, off, n in container_files(path))


def container_ncas(path, keydir, suffix=".nca"):
    """The NCAs in an NSP or XCI (or the bare .nca itself) whose names end in `suffix`, opened in
    place with the container's own tickets. Ones under a key we lack are skipped."""
    tks = nsp_title_keys(path)
    out, first_error = [], None
    for name, off, _size in container_files(path):
        if not name.endswith(suffix):
            continue
        try:
            out.append((name, Nca(path, keydir, off, tks)))
        except SystemExit as e:   # (under a key we lack, or not an NCA at all)
            first_error = first_error or f"{name}: {e}"
    if not out and first_error:
        raise SystemExit(f"{path}: no readable NCA - {first_error}")
    return out


nsp_ncas = container_ncas


# ---- the RomFS as the runtime reads it: romfs.cfg -------------------------------------
LAYER_MAGIC = b"SSBUROM1"
LAYER_ZERO = 0xFFFFFFFF   # source of a piece that is all zeros


def write_layers(path, size, entries):
    """A layer map: the image is `size` bytes; entry (at, source, offset) covers [at, next at)
    with the bytes of source file `source` from `offset` on (LAYER_ZERO: zeros)."""
    with open(path, "wb") as f:
        f.write(LAYER_MAGIC + struct.pack("<QII", size, len(entries), 0))
        f.write(b"".join(struct.pack("<QQII", at, off, src, 0) for at, src, off in entries))


def read_layers(path):
    with open(path, "rb") as f:
        data = f.read()
    if data[:8] != LAYER_MAGIC:
        raise SystemExit(f"{path}: not a layer map")
    size, count, _ = struct.unpack_from("<QII", data, 8)
    return size, [(at, src, off) for at, off, src, _ in struct.iter_unpack("<QQII", data[24:24 + count * 24])]


# ---- an encrypted NCA read in place: romfs.crypt ---------------------------------------
# The game as the Switch stores it has its RomFS section encrypted (AES-128-CTR). It was always decrypted into a
# copy in dump/modules (14 GB, over a minute) for the runtime and the tools to read in place. With
# `romfs-cfg --in-place` (tools/build_game.py: SSBU_DATA_IN_PLACE=1) no copy is made: romfs.cfg names the game's
# own file (the .nca, or the .xci/.nsp it is in), and romfs.crypt, beside romfs.cfg, says which bytes of that file
# are encrypted and how: a line "<file>\t<from>\t<to>\t<nca>\t<key>\t<counter>" for file bytes [from, to),
# AES-128-CTR under <key> (32 hex digits) with the counter <counter> (16 hex digits, the upper half) and
# (offset - <nca>) / 16 (the lower half; <nca>: where the NCA starts in the file). The runtime (hle_fs.c) and
# RomfsImage decrypt what they read of those bytes. The key is the game's own content key, as the decrypted copy
# was the game's own data: it stays in the player's folder, and is never printed.
# Its first line: "#romfs.crypt\t<lines>\t<crc32>", the CRC-32 (8 hex digits) of the lines without their file
# names, which the launcher changes when a file is moved. A line that is lost or damaged would leave encrypted bytes taken
# for the game's: the readers stop instead. A file without that line (an older install's) is read as it always was.
# A line "<file>\t=\t<at>\t<size>\t<crc32>" is a sample of that file as it is read (decrypted): the game looks at them at each start and
# the launcher at a file it is given, so that another file under the same name is not read as the game's (tools/update.py).
CRYPT_FILE = "romfs.crypt"
CRYPT_HEAD = "#romfs.crypt"


class CryptDamaged(SystemExit):
    """romfs.crypt is cut short or changed: nothing may be read with it."""


def crypt_sum(lines):
    return f"{zlib.crc32(''.join(l.split(chr(9), 1)[-1] + chr(10) for l in lines).encode('utf-8')):08x}"


class Regions:
    """A file's encrypted regions (from, to, nca, key, counter) in order, found by their place: an update read in place has
    thousands."""

    def __init__(self, regions):
        self.all = sorted(set(regions))   # (a line that is there twice would have its bytes decrypted twice: encrypted again)
        self.ends = [r[1] for r in self.all]
        self.apart = all(a[1] <= b[0] for a, b in zip(self.all, self.all[1:]))   # (not so: an old install's leftover lines)

    def over(self, lo, hi):
        """those with a byte of [lo, hi)"""
        k = bisect.bisect_right(self.ends, lo) if self.apart else 0
        while k < len(self.all) and not (self.apart and self.all[k][0] >= hi):
            if self.all[k][0] < hi and self.all[k][1] > lo:
                yield self.all[k]
            k += 1


def _same(path):
    return os.path.normcase(os.path.abspath(path))


def crypt_file(cfg):
    return os.path.join(os.path.dirname(os.path.abspath(cfg)), CRYPT_FILE)


def read_crypt(cfg):
    """{file (normalised): [(from, to, nca, key, counter)]} of the romfs.crypt beside a romfs.cfg; {} without one."""
    out = {}
    try:
        for line in crypt_lines(crypt_file(cfg)):
            p = line.split("\t")
            if len(p) == 6:
                out.setdefault(_same(p[0]), []).append((int(p[1]), int(p[2]), int(p[3]), bytes.fromhex(p[4]), bytes.fromhex(p[5])))
    except (OSError, ValueError):
        pass
    return out


def crypt_lines(name):
    """The lines of a romfs.crypt, without its first; CryptDamaged when that one does not fit them."""
    with open(name, "rb") as f:
        lines = [l.rstrip("\r") for l in f.read().decode("utf-8", "replace").split("\n") if l.strip()]
    if not lines or not lines[0].startswith(CRYPT_HEAD):
        return lines
    head, lines = lines[0].split("\t"), lines[1:]
    if head[1:] != [str(len(lines)), crypt_sum(lines)]:
        raise CryptDamaged(f"{name} is damaged (cut short or changed): the game's data can't be read with it. "
                           "Set the game's data up again from your game files.")
    return lines


def put_in_place(new, name):
    """`new` renamed to `name`, tried again for a second where a scanner has one of them open for a moment (Windows: access denied)."""
    for i in range(20):
        try:
            return os.replace(new, name)
        except PermissionError:
            time.sleep(0.05)
    os.replace(new, name)


def drop_damaged(cfg):
    """A damaged romfs.crypt goes when the game's data is set up again from the start (`romfs-cfg`): nothing can be read with it, and
    where the base is a plain file nothing would write it anew: each Repair would end at it. The cfgs go first: one that names an
    encrypted file, without its lines, would have the game read encrypted bytes as its data, were the set-up stopped here."""
    name = crypt_file(cfg)
    try:
        crypt_lines(name)
    except OSError:
        pass
    except CryptDamaged:
        print(f"  {name} is damaged: the game's data is set up from the start")
        for gone in ("romfs.cfg", "romfs_vanilla.cfg", "romfs_base.cfg", CRYPT_FILE):
            path = os.path.join(os.path.dirname(name), gone)
            if os.path.exists(path):
                os.remove(path)


def named_by(cfg):
    """The files a cfg names, as _same has them; none without one."""
    try:
        with open(cfg, encoding="utf-8-sig", errors="replace") as f:
            return {_same(l.strip()) for l in f if l.strip()}
    except OSError:
        return set()


def replaced(cfg):
    """The files `cfg` reads that are not the ones it was made with any more: a sample of theirs in romfs.crypt is not in them. (One
    that is not there is not named; OSError when one can't be read.)"""
    try:
        lines, named = crypt_lines(crypt_file(cfg)), named_by(cfg)
    except FileNotFoundError:
        return []
    samples = {}
    for line in lines:
        p = line.split("\t")
        if len(p) == 5 and p[1] == "=" and _same(p[0]) in named and os.path.isfile(p[0]):
            samples.setdefault(p[0], []).append((int(p[2]), int(p[3]), int(p[4], 16)))
    crypt, wrong = read_crypt(cfg), []
    for path, those in samples.items():
        f = open_source(path, crypt)
        try:
            for at, size, crc in those:
                f.seek(at)
                if zlib.crc32(f.read(size)) != crc:
                    wrong.append(path)
                    break
        finally:
            f.close()
    return wrong


def drop_cfgs(cfg, path):
    """romfs.cfg, and the one kept beside a mod's (romfs_vanilla.cfg), go when they name `path`, whose bytes or romfs.crypt lines are about
    to be others: with the map of before they would be the wrong data. Stopped there, the game's data is not set up, which the
    launcher sees and goes on with."""
    for name in ("romfs.cfg", "romfs_vanilla.cfg"):
        one = os.path.join(os.path.dirname(crypt_file(cfg)), name)
        if _same(path) in named_by(one):
            os.remove(one)


def drop_replaced(cfg):
    """(`romfs-cfg`, the set-up's first step) A file read in place that is another one now, under the same name: the game refuses it by its
    samples. This step writes romfs.crypt anew without them, so the cfgs that name the file go before that."""
    try:
        for name in ("romfs.cfg", "romfs_vanilla.cfg"):
            for path in replaced(os.path.join(os.path.dirname(crypt_file(cfg)), name)):
                print(f"  {path} is not the file the game's data was set up with any more: it is set up from the start")
                drop_cfgs(cfg, path)
    except OSError as e:   # (it can't be read now: the cfgs stay, and the steps that need the file say why)
        print(f"  {e}")


def write_crypt(name, lines):
    """Whole or not at all, also when the PC stops in the middle."""
    os.makedirs(os.path.dirname(name), exist_ok=True)
    with open(name + ".partial", "w", encoding="utf-8", newline="\n") as f:
        f.writelines(l + "\n" for l in [f"{CRYPT_HEAD}\t{len(lines)}\t{crypt_sum(lines)}", *lines])
        f.flush()
        os.fsync(f.fileno())
    put_in_place(name + ".partial", name)


def add_crypt(cfg, path, start, end, nca, key, counter):
    """romfs.crypt beside `cfg` with this region of `path`."""
    add_crypts(cfg, path, start, end, [(start, end, nca, key, counter)])


def sample(at, data):
    return at, len(data), zlib.crc32(data)


def add_crypts(cfg, path, start, end, regions, samples=(), damaged_ok=True):
    """romfs.crypt beside `cfg` with these regions and samples of `path`, all of them in its bytes [start, end). The same file's
    earlier lines go where they overlap those (the file was replaced, or set up again); others stay: one package can hold the
    game and its update. Samples are only ever the last set-up's: one of an earlier package under the same name, at another place in
    it, would refuse this one at every start. damaged_ok False: a damaged romfs.crypt is not begun anew, as the lines this set-up
    still needs (the base's) would be lost with it, unseen."""
    name, full = crypt_file(cfg), os.path.abspath(path)

    def stays(line):
        p = line.split("\t")
        if len(p) != 6:   # (a sample, or no line of ours)
            return False
        if _same(p[0]) != _same(path):
            return True
        return p[1].isdigit() and p[2].isdigit() and (int(p[2]) <= start or int(p[1]) >= end)
    try:
        keep = [l for l in crypt_lines(name) if stays(l)]
    except (OSError, CryptDamaged) as e:
        if not damaged_ok and not isinstance(e, FileNotFoundError):
            raise
        keep = []   # (written anew: what was in it can't be trusted)
    write_crypt(name, keep + [f"{full}\t{a}\t{b}\t{nca}\t{key.hex()}\t{counter.hex()}" for a, b, nca, key, counter in regions]
                + [f"{full}\t=\t{at}\t{size}\t{crc:08x}" for at, size, crc in samples])


class CryptFile:
    """A file read with its encrypted regions (read_crypt's) decrypted: seek, tell, read, close, name."""
    def __init__(self, path, regions):
        self.f, self.name, self.regions = open(path, "rb"), path, Regions(regions)

    def seek(self, off, whence=0):
        return self.f.seek(off, whence)

    def tell(self):
        return self.f.tell()

    def close(self):
        self.f.close()

    def read(self, size=-1):
        at = self.f.tell()
        data = self.f.read(size)
        out = None
        for start, end, nca, key, counter in self.regions.over(at, at + len(data)):
            lo, hi = max(at, start), min(at + len(data), end)
            if lo >= hi:
                continue
            if out is None:
                out = bytearray(data)
            rel = lo - nca
            pad = rel & 0xF
            iv = counter + ((rel - pad) >> 4).to_bytes(8, "big")
            out[lo - at:hi - at] = memoryview(aes_ctr.crypt(key, iv, bytes(pad) + bytes(out[lo - at:hi - at])))[pad:]
        return data if out is None else bytes(out)


def open_source(path, crypt):
    """A romfs.cfg's source file opened for reading: decrypting when romfs.crypt (crypt: read_crypt's) lists it."""
    regions = crypt.get(_same(path))
    return CryptFile(path, regions) if regions else open(path, "rb")


class RomfsImage:
    """The game's RomFS image, from the romfs.cfg the runtime reads (runtime/hle_fs.c):
      plain:   "<file>\\n<byte offset>\\n" - the image in place inside one file (the base NCA)
      layered: "layered\\n<layer map>\\n<source 0>\\n<source 1>...\\n" - the image pieced together
               from several files, as a layer map says (an update over its base: update.py)"""
    start = data_off = 0   # what romfs_entries expects of a section
    enc_type = 1

    def __init__(self, cfg):
        with open(cfg, encoding="utf-8-sig") as f:
            lines = [l.strip() for l in f.read().splitlines() if l.strip()]
        self.crypt = read_crypt(cfg)   # (sources that are the game's own encrypted file, read in place: romfs.crypt)
        if lines and lines[0] == "layered":
            self.size, self.entries = read_layers(lines[1])
            self.at = [e[0] for e in self.entries]
            self.paths = lines[2:]
            self.sources = [open_source(p, self.crypt) for p in self.paths]
        else:
            self.entries = None
            self.paths = lines[:1]
            self.f = open_source(lines[0], self.crypt)
            self.base = int(lines[1])

    def close(self):
        for f in self.sources if self.entries is not None else [self.f]:
            f.close()

    def read(self, off, size):
        if self.entries is None:
            try:
                self.f.seek(self.base + off)
                return self.f.read(size)
            except OSError as e:   # (a disk's read error: named with its file, which the error itself doesn't say)
                raise OSError(e.errno, e.strerror, self.paths[0]) from e
        out = bytearray()
        k = bisect.bisect_right(self.at, off) - 1
        while size > 0 and 0 <= k < len(self.entries):
            at, src, soff = self.entries[k]
            end = self.entries[k + 1][0] if k + 1 < len(self.entries) else self.size
            n = min(size, end - off)
            if src == LAYER_ZERO:
                out += bytes(n)
            else:
                f = self.sources[src]
                try:
                    f.seek(soff + (off - at))
                    out += f.read(n)
                except OSError as e:
                    raise OSError(e.errno, e.strerror, self.paths[src]) from e
            off += n
            size -= n
            k += 1
        return bytes(out)


def _incomplete(sec, what):
    """Raise a clear error when a container section ends before its header or tables."""
    raise SystemExit(f"section {getattr(sec, 'index', 0)}: {what} - the .nsp/.xci/.nca is incomplete (a download or "
                     "an unpacking cut short, or one part of a split archive). Get the whole file again.")


def pfs0_entries(sec):
    head = sec.read(0, 0x10)
    if len(head) < 0x10:   # (0.6.3) the file ends before the section: a download or an unpacking cut short, not a key
        _incomplete(sec, "the file ends before it")
    if head[:4] != b"PFS0":
        raise SystemExit(f"section {sec.index}: not a PFS0 ({head[:4]!r}) - wrong key?")
    count, strsz = struct.unpack_from("<II", head, 4)
    table = sec.read(0x10, count * 0x18 + strsz)
    strings = table[count * 0x18:]
    base = 0x10 + count * 0x18 + strsz
    for i in range(count):
        off, size, name_off = struct.unpack_from("<QQI", table, i * 0x18)
        name = strings[name_off:strings.index(b"\0", name_off)].decode()
        yield name, base + off, size


def _romfs_tables(sec):
    """Read and validate the RomFS header and metadata tables before walking entries."""
    hdr = sec.read(0, 0x50)
    if len(hdr) < 0x50:
        _incomplete(sec, "the file ends before its RomFS header")
    (hsz, _dho, _dhs, dmo, dms, _fho, _fhs, fmo, fms, fdo) = struct.unpack("<10Q", hdr)
    if hsz != 0x50:
        raise SystemExit("section is not a RomFS image")
    if dms < 0x18:
        raise ValueError(f"RomFS directory table too small ({dms} bytes)")
    dirs, files = sec.read(dmo, dms), sec.read(fmo, fms)
    if len(dirs) < dms or len(files) < fms:
        _incomplete(sec, "the file ends inside its RomFS tables")
    return dirs, files, fdo


def romfs_entries(sec):
    dirs, files, fdo = _romfs_tables(sec)
    none = 0xFFFFFFFF
    seen_dirs, seen_files = set(), set()

    def walk(doff, prefix):
        if doff in seen_dirs:
            raise ValueError(f"RomFS directory table loops at offset {doff}")
        if doff + 0x18 > len(dirs):
            raise ValueError(f"RomFS directory entry out of bounds at offset {doff}")
        seen_dirs.add(doff)
        _parent, _sib, child, ffile, _h, nlen = struct.unpack_from("<6I", dirs, doff)
        if doff + 0x18 + nlen > len(dirs):
            raise ValueError(f"RomFS directory name out of bounds at offset {doff}")
        name = dirs[doff + 0x18:doff + 0x18 + nlen].decode("utf-8", "replace")
        path = prefix + name + ("/" if name else "")
        fo = ffile
        while fo != none:
            if fo in seen_files:
                raise ValueError(f"RomFS file table loops at offset {fo}")
            if fo + 0x20 > len(files):
                raise ValueError(f"RomFS file entry out of bounds at offset {fo}")
            seen_files.add(fo)
            _fp, fsib, doff2, dsize, _fh, fnlen = struct.unpack_from("<IIQQII", files, fo)
            if fsib == fo:
                raise ValueError(f"RomFS file table loops at offset {fo}")
            if fo + 0x20 + fnlen > len(files):
                raise ValueError(f"RomFS file name out of bounds at offset {fo}")
            fname = files[fo + 0x20:fo + 0x20 + fnlen].decode("utf-8", "replace")
            yield path + fname, fdo + doff2, dsize
            fo = fsib
        co = child
        while co != none:
            if co in seen_dirs:
                raise ValueError(f"RomFS directory table loops at offset {co}")
            yield from walk(co, path)
            co = struct.unpack_from("<I", dirs, co + 4)[0]

    yield from walk(0, "")


def copy_out(sec, off, size, dest, chunk=64 << 20):
    os.makedirs(os.path.dirname(dest) or ".", exist_ok=True)
    done = 0
    with open(dest, "wb") as o:
        while done < size:
            n = min(chunk, size - done)
            o.write(sec.read(off + done, n))
            done += n
            if size > chunk:
                print(f"\r  {dest}: {done * 100 // size}%", end="", file=sys.stderr)
    if size > chunk:
        print(file=sys.stderr)


AOC_PACKAGES = (".nsp", ".xci", ".nsz")   # (an .nsz keeps its metadata NCA plain: read in place as an .nsp's)


def aoc_lines(path):
    """{index: line} of an aoc.cfg already written (by aoc-cfg, or by hand: a bare index is a line too)."""
    lines = {}
    if not os.path.isfile(path):
        return lines
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            words = line.split()
            if not words or words[0].startswith("#"):
                continue
            try:
                index = int(words[0])
            except ValueError:
                continue
            if index > 0:
                lines[index] = line if line.endswith("\n") else line + "\n"
    return lines


def aoc_version(line):
    """The package version an aoc.cfg line names ("v<n>", its third word), -1 when it names none."""
    words = line.split()
    try:
        return int(words[2][1:]) if len(words) > 2 and words[2].startswith("v") else -1
    except ValueError:
        return -1


def long_path(path):
    """A path Windows opens beyond 260 characters too (its \\\\?\\ form); as it is on the other systems."""
    if os.name != "nt" or path.startswith("\\\\?\\"):
        return path
    path = os.path.abspath(path)   # (that form takes no "..", no "/" and no relative path)
    return "\\\\?\\UNC\\" + path[2:] if path.startswith("\\\\") else "\\\\?\\" + path


def plain_path(path):
    """long_path's way back, for messages."""
    if path.startswith("\\\\?\\UNC\\"):
        return "\\\\" + path[8:]
    return path[4:] if path.startswith("\\\\?\\") else path


def aoc_cfg(root, keydir, out, app, merge=False):
    """Write "<index> <title id> ..." for each AddOnContent package of one application, from
    installed content (.nca files) and packages (.nsp and .xci files) anywhere under `root`.
    `root` may be a list of folders and package files (the launcher's Settings > DLC hands the
    files the player picked). With `merge`, the add-on contents `out` already lists stay (the
    newest version of each wins), and when the files hold none of this application's, `out` is
    left as it was ("no add-on content", said on stdout). A file that cannot be read - empty,
    cut short, on a drive that answers with an error - is named and left out: the others count."""
    found = {}   # application id -> {index: line}
    bad = []     # (path, why)
    cut = set()  # (packages cut short of which something was read all the same)

    def meta(nca):
        if nca.content_type != 1:
            return
        sec = nca.section(1)
        for name, off, size in pfs0_entries(sec):
            if not name.endswith(".cnmt"):
                continue
            cnmt = sec.read(off, size)
            title, version, kind = struct.unpack_from("<QIB", cnmt, 0)
            if kind != 0x82:   # AddOnContent; extended header { u64 application id; u32 required version }
                continue
            owner, required = struct.unpack_from("<QI", cnmt, 0x20)
            index = title - (owner + 0x1000)   # the index counts from the application's AOC base id
            line = f"{index} {title:016X} v{version >> 16} needs application v{required >> 16}\n"
            have = found.setdefault(owner, {}).get(index)
            if have is None or int(have.split()[2][1:]) < version >> 16:   # the newest version wins
                found[owner][index] = line

    def look(path):
        f = os.path.basename(path)
        shown = plain_path(path)
        if len(shown) < 240:   # (a usual path: opened as it is written)
            path = shown
        try:
            if f.lower().endswith((".nca",) + AOC_PACKAGES) and not os.path.getsize(path):
                raise EOFError
            if f.endswith(".nca"):
                meta(Nca(path, keydir))
            elif f.lower().endswith(AOC_PACKAGES):   # (a game card dump can hold the DLC too)
                if container_cut(path):   # (what says which DLC it is often lies at the end: gone, and nothing told of it)
                    cut.add(path)
                for _name, nca in nsp_ncas(path, keydir, ".cnmt.nca"):
                    meta(nca)
        except SystemExit:   # content under a title key we lack: not metadata
            pass
        except (struct.error, ValueError, IndexError, KeyError, OverflowError, EOFError, OSError) as e:
            try:
                size = os.path.getsize(path)
            except OSError:
                size = -1
            why = "it is empty" if size == 0 else f"{e.strerror or e}" if isinstance(e, OSError) else "it is incomplete or damaged"
            bad.append((shown, why))
            print(f"WARNING: left out {shown}: {why}. If it is DLC, copy or download that file again, then add it in the launcher: "
                  "Settings > DLC.", flush=True)
            return
        if path in cut:
            bad.append((shown, "it is incomplete (cut short)"))
            print(f"WARNING: {shown} is incomplete (cut short): DLC in it can be missing. Copy or download that file again, then add it in "
                  "the launcher: Settings > DLC.", flush=True)

    roots = [root] if isinstance(root, str) else list(root)
    for r in map(long_path, roots):   # (a package deep in folders with long names: "it is ... No such file", and its DLC left out)
        if os.path.isfile(r):   # (a package picked on its own)
            look(r)
            continue
        if not os.path.isdir(r):
            raise SystemExit(f"{plain_path(r)}: no such file or folder")
        for dp, _dirs, files in os.walk(r):
            for f in files:
                look(os.path.join(dp, f))
    if bad and not found and all(os.path.isfile(long_path(r)) for r in roots):   # (files the player picked, and none of them could be read)
        raise SystemExit("\n".join(f"{p}: {why}. Copy or download that file again." for p, why in bad))
    if app is None:
        if len(found) > 1:
            raise SystemExit("add-on content of several applications: pick one with --app " +
                             " ".join(f"{a:016X}" for a in found))
        app = next(iter(found), None)
    new = found.get(app, {})
    if merge and not new:   # (not an error: build_game.py's step 7 reads an empty dlc folder again this way)
        print(f"no add-on content (DLC) of {app or 0:016X} in {', '.join(roots)}: {out} not changed")
        return
    lines = aoc_lines(out) if merge else {}
    before = len(lines)
    for index, line in new.items():
        if index not in lines or aoc_version(lines[index]) < aoc_version(line):
            lines[index] = line
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    tmp = out + ".tmp"   # (written whole, then put in place: the game never reads half a list)
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write(f"# add-on content of {app or 0:016X}: <index> <title id> <version> (tools/nca.py aoc-cfg)\n")
        f.writelines(line for _, line in sorted(lines.items()))
    os.replace(tmp, out)
    if merge:
        print(f"found {len(new)} add-on contents; wrote {out}: {len(lines)} add-on contents ({len(lines) - before} new)")
    else:
        print(f"wrote {out}: {len(lines)} add-on contents")


def decrypt_nca(nca, out, chunk=64 << 20):
    """Write the NCA decrypted - its header and every section as plain bytes - so that it can
    be read in place afterwards (romfs-cfg, the runtime, update.py's base). Resumes a cut-off
    copy (<out>.partial) at the chunk it stopped in. A patch (BKTR) section is refused: an
    update's RomFS is only meaningful applied over its base (update.py)."""
    nca.f.seek(nca.base)
    raw = nca.f.read(0xC00)
    header = raw if nca.plaintext else xts_decrypt(nca.prod["header_key"], raw)
    # the file as regions: the header, then each section where it lies, zeros in between
    regions, at = [(header, None, 0, 0xC00)], 0xC00
    for sec in sorted(nca.sections, key=lambda s: s.start):
        if sec.enc_type == 4:
            raise SystemExit(f"section {sec.index} is a patch (BKTR) over another NCA: not decryptable on its own")
        if sec.start > at:
            regions.append((None, None, 0, sec.start - at))
        regions.append((None, sec, 0, sec.end - sec.start))
        at = sec.end
    if nca.size > at:
        regions.append((None, None, 0, nca.size - at))
    partial = out + ".partial"
    done = os.path.getsize(partial) // chunk * chunk if os.path.exists(partial) else 0
    os.makedirs(os.path.dirname(os.path.abspath(out)) or ".", exist_ok=True)
    with open(partial, "r+b" if done else "wb") as o:
        o.seek(done)
        o.truncate()
        pos, shown = 0, -1
        for data, sec, _off, length in regions:
            if pos + length <= done:
                pos += length
                continue
            skip = max(0, done - pos)
            for rel in range(skip, length, chunk):
                n = min(chunk, length - rel)
                if data is not None:
                    o.write(data[rel:rel + n])
                elif sec is None:
                    o.write(bytes(n))
                else:
                    o.write(sec.read_raw(rel, n))
                pct = (pos + rel + n) * 100 // nca.size
                if pct != shown:   # (once per percent: a log keeps every line)
                    print(f"\r  decrypted {pct}%", end="", file=sys.stderr)
                    shown = pct
            pos += length
    print(file=sys.stderr)
    patient.replace(partial, out)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["info", "exefs", "romfs-ls", "romfs-get", "romfs-cfg", "aoc-cfg", "decrypt"])
    ap.add_argument("nca")
    ap.add_argument("more", nargs="*", help="aoc-cfg: more folders or package files to read")
    ap.add_argument("--keys")
    ap.add_argument("--out")
    ap.add_argument("--match", default="")
    ap.add_argument("--flat", action="store_true", help="romfs-get: every file straight into --out, without its folders")
    ap.add_argument("--app", type=lambda s: int(s, 16), help="aoc-cfg: the application whose add-on content to list")
    ap.add_argument("--inner", help="the NCA of that name inside the package (an .nsp or .xci) given in place of an NCA")
    ap.add_argument("--in-place", action="store_true",
                    help="romfs-cfg: an encrypted RomFS is read where it is, decrypted as it is read (romfs.crypt), instead of refused")
    ap.add_argument("--merge", action="store_true",
                    help="aoc-cfg: keep the add-on contents --out already lists and add the ones found (none found: --out unchanged)")
    a = ap.parse_args()

    if a.cmd == "aoc-cfg":
        if not (a.keys and a.out):
            raise SystemExit("aoc-cfg needs --keys <dir> and --out <aoc.cfg>")
        return aoc_cfg([a.nca] + a.more, a.keys, a.out, a.app, a.merge)
    if a.more:
        raise SystemExit(f"{a.cmd} reads one file: {a.nca}")
    if a.inner:   # an NCA inside an NSP or XCI, read in place (with an NSP's own tickets)
        if not a.keys:
            raise SystemExit("--keys <dir> is needed to read an NCA")
        found = [n for name, n in nsp_ncas(a.nca, a.keys) if name.lower() == a.inner.lower()]
        if not found:
            raise SystemExit(f"{a.nca} holds no {a.inner}")
        nca = found[0]
    elif is_plain_romfs(a.nca) or a.nca.endswith(".cfg"):
        if a.cmd not in ("romfs-ls", "romfs-get"):
            raise SystemExit(f"{a.nca} is a RomFS image, not an NCA: only romfs-ls and romfs-get apply")
        romfs = RomfsImage(a.nca) if a.nca.endswith(".cfg") else PlainRomfs(a.nca)
        nca = type("PlainImage", (), {"section": lambda self, fs_type: romfs, "plaintext": True})()
    else:
        if not a.keys:
            raise SystemExit("--keys <dir> is needed to read an NCA")
        nca = Nca(a.nca, a.keys)
    if a.cmd == "info":
        print(f"type={CONTENT_TYPES.get(nca.content_type, nca.content_type)} title_id={nca.title_id:016X} "
              f"size={nca.size} key_gen={nca.key_gen} titlekey_crypto={nca.has_rights} "
              f"sdk={nca.sdk_version >> 24}.{(nca.sdk_version >> 16) & 0xFF}.{(nca.sdk_version >> 8) & 0xFF}")
        for s in nca.sections:
            print(f"  section {s.index}: {FS_TYPES.get(s.fs_type, s.fs_type):<12} enc={ENC_TYPES.get(s.enc_type, s.enc_type):<5} "
                  f"file=[{s.start:#x},{s.end:#x}) payload_off={s.data_off:#x} payload_size={s.data_size:#x}")
    elif a.cmd == "exefs":
        sec = nca.section(1)
        for name, off, size in pfs0_entries(sec):
            print(f"  {name:<12} {size:>10}")
            copy_out(sec, off, size, os.path.join(a.out, name))
    elif a.cmd == "romfs-ls":
        total = 0
        for path, _off, size in romfs_entries(nca.section(0)):
            total += size
            print(f"{size:>14}  {path}")
        print(f"total {total} bytes")
    elif a.cmd == "romfs-cfg":   # where the runtime finds the RomFS: "<nca path>\n<byte offset>\n"
        sec = nca.section(0)
        encrypted = sec.enc_type != 1 and not nca.plaintext
        if encrypted and not (a.in_place and sec.enc_type == 3):
            raise SystemExit("the RomFS section is encrypted; the runtime reads it in place only when it is not"
                             + (" or, with --in-place, when it is AES-CTR" if a.in_place else ""))
        os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
        at = getattr(nca, "base", 0) + sec.start + sec.data_off   # (base: where the NCA starts in its package)
        drop_damaged(a.out)
        drop_replaced(a.out)
        if encrypted:   # (read in place, decrypted as it is read: romfs.crypt)
            add_crypt(a.out, a.nca, nca.base + sec.start, nca.base + sec.end, nca.base, nca.body_key, sec.ctr_hi)
        with open(a.out, "w", encoding="utf-8") as f:   # (as it is read: without it Windows' own code page, and a name with "™" stopped the set-up)
            f.write(f"{os.path.abspath(a.nca)}\n{at}\n")
        print(f"wrote {a.out}: RomFS at byte {at:#x} of {a.nca}")
    elif a.cmd == "romfs-get":
        sec = nca.section(0)
        for path, off, size in romfs_entries(sec):
            if a.match in path:
                print(f"  {path} ({size})")
                copy_out(sec, off, size, os.path.join(a.out, os.path.basename(path) if a.flat else path.replace("/", os.sep)))
    elif a.cmd == "decrypt":   # the whole NCA as plain bytes: readable in place from then on
        if not a.out:
            raise SystemExit("decrypt needs --out <file>")
        if nca.plaintext:
            print(f"{a.nca} is already decrypted")
        else:
            decrypt_nca(nca, a.out)
            print(f"wrote {a.out}: {nca.size} bytes")


if __name__ == "__main__":
    main()
