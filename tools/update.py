#!/usr/bin/env python3
"""Apply the game's 13.0.5 update (a Patch NSP) over the game's own data.

Usage:
  update.py apply  <update> --base <base romfs.cfg> --keys <dir>
  update.py verify <update> --keys <dir>
  update.py recover <update> --keys <dir> [--dry-run]

<update> is the update's Patch NSP, an NSP holding the game and its update together (the update's
Program NCA is the one whose RomFS is a patch; --inner <name> names it), or its Program NCA on its
own (a .nca file, or the 00 file of one an emulator installed).

`apply` fills dump/ (what tools/build_game.py step 6 runs):
  exefs/                        the update's ExeFS (main, sdk, subsdk0, rtld, main.npdm)
  modules/romfs_patch.bin       the update's own RomFS data, decrypted
  modules/romfs.layers          where each piece of the updated RomFS comes from: the base's
                                file, romfs_patch.bin, or zeros (nca.write_layers)
  modules/romfs.cfg             "layered" and those files: what the runtime and tools read
  modules/romfs.unverified.txt  only if some 16 KB blocks could not be confirmed (see below): each
                                block, its image offset, and what of the game's data it holds
`verify` reads the updated RomFS back through romfs.cfg and checks every block's hash.
`recover` does that, then looks for each unconfirmed block by its hash (step 3 below) and maps
those found in romfs.layers (an install made before that step); with --dry-run it only says
which it would find, and where, and changes nothing.

An update's RomFS is a patch (BKTR) over the RomFS of the original release: a map of the new
image whose pieces are either the update's own data or bytes of the original base at given
offsets (in the base NCA's RomFS section). When the base is that original release, unpacked
(its RomFS section stored plain, which is what the runtime reads in place), the patch applies
exactly: every base piece is those bytes of the base's file. That is tried first - blocks
sampled across the image are checked against the update's hashes - and the whole result is
verified at the end like any other.

Otherwise the base need not be the original release: when it is an image with an earlier
update merged in (for example 11.0.0 rebuilt into one plain NCA), the patch's base offsets point
nowhere useful. What remains true is that every base piece the patch asks for is data of the
original release, and the merged base still holds that data - moved, file by file, folder by
folder. So the pieces are found again:

  1. data.arc's file tables (both versions) give every file's place in the new image and in the
     base; a new file inside a base piece takes its bytes from the same file in the base
     (same path, or else any base file of the same sizes), music and movies likewise from the
     stream tables, and the padding between files from its neighbours or zeros;
  2. every 16 KB block of the new image has a SHA-256 in the update's hash tree (IVFC level 5),
     so each choice is checked; a block that does not match is solved again with more
     candidates: the shift of the nearest confirmed data in the original release's own order
     (the patch also borrows runs of bytes from other files of the original), the same bytes
     elsewhere in the new image, zeros - per piece, then several pieces at once;
  3. a block still unconfirmed after the whole image is written is looked for by its hash
     (recover): a 16 KB run whose SHA-256 is the one the update has for it, anywhere in the
     layer map's sources (the base's file, romfs_patch.bin). Runs of 32 bytes anchor the
     search: the block's certain bytes (the update's own data in it), and pieces of its best
     guess, which is most often wrong in a few hundred bytes only. Every place an anchor
     occurs is a candidate start, and only those are hashed - one pass over each file for
     all the blocks. A block found is mapped there in romfs.layers.

With 13.0.5 over a merged 11.0.0 base, steps 1 and 2 confirmed all but 8 of 1,074,277 blocks
(128 KB, inside a few models' material and texture files whose original-release bytes are no
longer where the patch expects them). With 13.0.5 over a merged 13.0.4 base they left 1, all
original-release data with its guess wrong in 202 bytes; step 3 found it in the base 4 KB
before its place, and every block matched. What is still unconfirmed after step 3 keeps the best
guess and is listed in romfs.unverified.txt, each block with what it holds; the install goes on
(a player's console dumps the game already updated, so most players have only a merged base),
with a warning: the build says how many blocks, the runtime logs it, and every crash report
carries that line (runtime/hle_fs.c, host.c).

The hash tree is part of the patched image too, so an update could reuse the original release's
hashes for blocks that are the same as in that release. 13.0.5 carries a hash of its own for
every block; an update that doesn't is not 13.0.5's, and is refused (Patch.hash_level).
"""
import argparse
import bisect
import contextlib
import hashlib
import itertools
import json
import os
import re
import shutil
import struct
import sys
import time
import zlib
from collections import defaultdict
from contextlib import closing

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from arc import Arc, data_arc_offset  # noqa: E402
from game_version import needs  # noqa: E402
from nsz import make_sparse  # noqa: E402
from nca import (CryptDamaged, LAYER_ZERO, Nca, RomfsImage, add_crypts, copy_out, crypt_file, crypt_lines, drop_cfgs, nsp_ncas, open_source, pfs0_entries, put_in_place, read_crypt, read_layers,  # noqa: E402
                 romfs_entries, sample as nca_sample, write_layers)

ZERO = "zero"        # a piece of zeros
DUMP = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "dump")
NODE = 0x4000        # bucket tree node size


def log(msg):
    print(msg, flush=True)


# ---- the update: its Program NCA, the patch tables, the hash tree ----------------------
def bucket_tree(table, entry_size, fmt):
    """Entries of a BKTR bucket tree (one level of offset nodes), and the end offset."""
    _, sets, end = struct.unpack_from("<IIQ", table, 0)
    if sets > (NODE - 0x10) // 8:
        raise SystemExit("patch table with more than one level of offset nodes: not supported")
    out = []
    for k in range(sets):
        o = NODE * (1 + k)
        _, n, _ = struct.unpack_from("<IIQ", table, o)
        out += [struct.unpack_from(fmt, table, o + 0x10 + j * entry_size) for j in range(n)]
    return out, end


def pick_patch_program(ncas, inner=None, where="the update"):
    """The update's Program NCA among a package's [(name, Nca)]: the one named `inner` if given;
    else the only Program NCA; of several (a package holding the game and its update together),
    the one whose RomFS is a patch (BKTR) - the base game's is a whole RomFS."""
    if inner:
        named = [n for name, n in ncas if name.lower() == inner.lower()]
        if not named:
            raise SystemExit(f"{where} holds no {inner}")
        return named[0]
    progs = [n for _name, n in ncas if n.content_type == 0]
    if len(progs) > 1:
        patches = [n for n in progs if n.section(0) is not None and n.section(0).enc_type == 4]
        progs = patches or progs
    if len(progs) != 1:
        raise SystemExit(f"{where}: expected one update Program NCA, found {len(progs)}")
    return progs[0]


class Patch:
    def __init__(self, nsp, keydir, inner=None):
        """The update in `nsp`: an update package, a package of the game with its update, or the
        update's Program NCA itself; `inner` names the Program NCA inside the package."""
        ncas = nsp_ncas(nsp, keydir)   # (a package, or the program .nca itself)
        self.nca = pick_patch_program(ncas, inner, nsp)
        self.exefs = self.nca.section(1)
        sec = self.sec = self.nca.section(0)
        if sec is None or sec.enc_type != 4:
            raise SystemExit("the update's RomFS is not a patch (BKTR) section")
        fsh = sec.fs_header
        ind_off, ind_size = struct.unpack_from("<QQ", fsh, 0x100)
        ctr_off, ctr_size = struct.unpack_from("<QQ", fsh, 0x120)
        generation, self.secure = struct.unpack_from("<II", fsh, 0x140)
        if fsh[0x110:0x114] != b"BKTR" or fsh[0x130:0x134] != b"BKTR":
            raise SystemExit("patch tables missing")
        self.ind, self.vend = bucket_tree(sec.read_raw(ind_off, ind_size), 0x14, "<QQi")
        self.ctr, self.cend = bucket_tree(sec.read_raw(ctr_off, ctr_size), 0x10, "<QIi")
        self.iv = [e[0] for e in self.ind]
        self.cv = [e[0] for e in self.ctr]
        self.data_end = ind_off              # the patch's own data comes before its tables
        ivfc = fsh[0x08:0x100]
        if ivfc[:4] != b"IVFC":
            raise SystemExit("no hash tree (IVFC) on the update's RomFS")
        self.levels = [struct.unpack_from("<QQI", ivfc, 0x10 + i * 0x18) for i in range(6)]   # (offset, size, block size log2)
        self.l6, self.l6size, blocklog = self.levels[5]
        self.block = 1 << blocklog
        self.blocks = (self.l6size + self.block - 1) // self.block
        self.hashes = self.hash_level(4)    # level 5: one SHA-256 per level-6 block

    def hash_level(self, i):
        """Hash level i + 1 (0 = level 1 ... 4 = level 5), which the update carries whole: one
        that takes some of it from the original release isn't 13.0.5's (which carries its own)."""
        off, size, _ = self.levels[i]
        out = bytearray()
        for _pv, n, st, ph in self.pieces(off, size):
            if st != 1:
                raise SystemExit(needs("this update takes some of its hashes from the original release, "
                                       "which the 13.0.5 update doesn't"))
            out += self.storage(ph, n)
        return bytes(out)

    def storage(self, off, size):
        """The patch's own data (section-relative), decrypted: each region has its own counter."""
        out = bytearray()
        while size:
            k = bisect.bisect_right(self.cv, off) - 1
            end = self.cv[k + 1] if k + 1 < len(self.cv) else self.cend
            n = min(size, end - off)
            out += self.sec.read_raw(off, n, struct.pack(">II", self.secure, self.ctr[k][2]))
            off += n
            size -= n
        return bytes(out)

    def pieces(self, v, size):
        """(virtual offset, length, storage, physical offset) covering [v, v + size)."""
        while size:
            k = bisect.bisect_right(self.iv, v) - 1
            end = self.iv[k + 1] if k + 1 < len(self.iv) else self.vend
            n = min(size, end - v)
            yield v, n, self.ind[k][2], self.ind[k][1] + (v - self.ind[k][0])
            v += n
            size -= n

    def vread(self, v, size, base=None):
        """The updated section's bytes; base(orig offset, n, virtual offset) supplies base pieces."""
        out = bytearray()
        for pv, n, st, ph in self.pieces(v, size):
            if st == 1:
                out += self.storage(ph, n)
            elif base:
                out += base(ph, n, pv)
            else:
                raise LookupError(f"bytes at {pv:#x} come from the original release (at {ph:#x})")
        return bytes(out)

    def block_hash(self, b):
        """Level-6 block b's SHA-256."""
        return self.hashes[b * 32:b * 32 + 32]


# ---- finding the base pieces again --------------------------------------------------------
class Seg:
    """A piece of the new level-6 image [v, e) (virtual offsets): kind 1 = the patch's own data
    at `off`; kind 0 = original-release data from `orig`, to be found in the base: `cands` are
    deltas (base file offset - v), ZERO, or ("p", patch data offset); `pick` is the choice."""
    __slots__ = ("v", "e", "kind", "off", "orig", "cands", "pick")

    def __init__(self, v, e, kind, off=0, orig=0, cands=None):
        self.v, self.e, self.kind, self.off, self.orig, self.cands, self.pick = v, e, kind, off, orig, cands or [], None

    def split(self, at):
        """Cut at `at`: this piece keeps [v, at), the one returned has [at, e)."""
        moved = lambda d: ("p", d[1] + (at - self.v)) if isinstance(d, tuple) else d  # noqa: E731
        t = Seg(at, self.e, self.kind, self.off + (at - self.v), self.orig + (at - self.v), [moved(d) for d in self.cands])
        t.pick = moved(self.pick)
        self.e = at
        return t


class Builder:
    def __init__(self, patch, base_cfg, keydir=None):
        self.p = patch
        img = RomfsImage(base_cfg)
        if img.entries is not None:
            raise SystemExit("the base's romfs.cfg is layered: give the base release's own romfs.cfg")
        self.base_path = os.path.abspath(img.f.name)
        # (the base read in place from the game's own encrypted file: decrypted as read, and the NCA where
        # romfs.crypt says it starts in that file - nca.py --in-place)
        import nca as nca_py
        regions = img.crypt.get(nca_py._same(self.base_path))
        self.base_nca = regions[0][2] if regions else 0
        self.bf = nca_py.open_source(self.base_path, img.crypt)
        self.base_l6 = img.base                              # the base's RomFS image in its file
        self.base_arc = img.base + data_arc_offset(img)      # data.arc in the base's file
        self.l6 = patch.l6
        self.keydir = keydir

    def base_read(self, off, n):
        if off < 0:
            return b"\xfe" * n
        self.bf.seek(off)
        return self.bf.read(n)

    # 0. the original release itself
    def base_section(self):
        """Where the base's RomFS section starts in its file - what the patch's base offsets
        count from - or None if the base's file is not an NCA with its RomFS where romfs.cfg says."""
        if not self.keydir:
            return None
        try:
            import nca as nca_py
            nca = Nca(self.base_path, self.keydir, self.base_nca,
                      nca_py.nsp_title_keys(self.base_path) if self.base_nca else None)
        except (SystemExit, OSError, ValueError):
            return None
        sec = nca.section(0)
        if sec is None or sec.hash_type != 3 or nca.base + sec.start + sec.data_off != self.base_l6:
            return None
        return nca.base + sec.start

    def exact_segments(self, start):
        """The pieces as the patch says: base pieces are the base's bytes at their offsets."""
        p, segs = self.p, []
        for i, (v, ph, st) in enumerate(p.ind):
            end = p.iv[i + 1] if i + 1 < len(p.iv) else p.vend
            v0, v1 = max(v, p.l6), min(end, p.l6 + p.l6size)
            if v0 >= v1:
                continue
            if st == 1:
                segs.append(Seg(v0, v1, 1, off=ph + (v0 - v)))
                continue
            orig = ph + (v0 - v)
            s = Seg(v0, v1, 0, orig=orig, cands=[start + orig - v0])
            s.pick = s.cands[0]
            segs.append(s)
        self.segs, self.sv = segs, [s.v for s in segs]

    def is_original(self, start, samples=256):
        """Whether the base is the release the patch was made for: blocks with base pieces,
        sampled across the image, match the update's hashes when taken as the patch says."""
        self.exact_segments(start)
        blocks = sorted({(s.v - self.l6) // self.p.block for s in self.segs if s.kind == 0})   # (each piece's first)
        sample = blocks[::max(1, len(blocks) // samples)]
        return bool(sample) and all(self.ok(b, {}) for b in sample)

    # 1. the two data.arc's
    def tables(self):
        p = self.p
        # the RomFS header may be original-release data too: read that at the same place in the
        # base's image (verified later anyway)
        same_place = lambda ph, n, pv: self.base_read(self.base_l6 + (pv - p.l6), n)  # noqa: E731

        class Image:   # the new RomFS image (level 6), for romfs_entries
            start = data_off = 0
            enc_type = 1

            def read(_self, off, size):
                return p.vread(p.l6 + off, size, same_place)
        self.arc_v = p.l6 + data_arc_offset(Image())         # data.arc in the new image (virtual)
        # data.arc's header may itself be original-release data: until the base pieces are
        # found, read those at the same offset in the base's data.arc (verified later anyway)
        first = next(((v, ph) for v, n, st, ph in p.pieces(self.arc_v, 0x1000) if st == 0), None)
        orig_arc = first[1] - (first[0] - self.arc_v) if first else 0
        provisional = lambda ph, n, pv: self.base_read(self.base_arc + (ph - orig_arc), n)  # noqa: E731
        new = Arc(lambda off, n: p.vread(self.arc_v + off, n, provisional))
        old = Arc(lambda off, n: self.base_read(self.base_arc + off, n))
        v = new.version
        log(f"data.arc {v >> 16}.{(v >> 8) & 0xFF}.{v & 0xFF} over the base's {old.version >> 16}.{(old.version >> 8) & 0xFF}."
            f"{old.version & 0xFF}; reading their file tables")
        return new, old

    def extents(self, new, old):
        """virtual start -> [length, candidate base offsets], for every file of the new data.arc"""
        t0 = time.time()
        A, B = self.arc_v, self.base_arc
        f_new, f_old = new.files_by_path(), old.files_by_path()
        s_new, s_old = new.streams(), old.streams()
        r_new, r_old = set(new.reachable()), set(old.reachable())
        log(f"  tables read ({time.time() - t0:.0f}s)")
        by_size = defaultdict(set)
        for o, st, sz, _fl in r_old | set(f_old.values()):
            if st:
                by_size[(st, sz)].add(B + o)
        for o, sz in s_old.values():
            if sz:
                by_size[(sz, sz)].add(B + o)
        by_size = {k: sorted(v) for k, v in by_size.items()}
        firsts, keys = defaultdict(list), defaultdict(set)   # v -> same-path twins; v -> (stored, size)
        lengths = defaultdict(int)
        for k, (o, st, sz, _fl) in f_new.items():
            if st:
                t = f_old.get(k)
                if t and t[1] == st and B + t[0] not in firsts[A + o]:
                    firsts[A + o].append(B + t[0])
                keys[A + o].add((st, sz))
        for k, (o, sz) in s_new.items():
            if sz:
                t = s_old.get(k)
                if t and t[1] == sz and B + t[0] not in firsts[A + o]:
                    firsts[A + o].append(B + t[0])
                keys[A + o].add((sz, sz))
        for o, st, sz, _fl in r_new:
            if st:
                keys[A + o].add((st, sz))
        ext = {}
        for v, ks in keys.items():
            cands = list(firsts.get(v, ()))
            for kk in sorted(ks):
                cands += by_size.get(kk, ())
            ext[v] = [max(kk[0] for kk in ks), list(dict.fromkeys(cands))]
        self.ext = ext
        self.keys = defaultdict(list)       # (stored, size) -> new-image starts, for duplicates
        for v, ks in keys.items():
            for kk in ks:
                self.keys[kk].append(v)
        self.key_of = keys
        self.key_starts = sorted(keys)
        log(f"{len(f_new):,} paths, {len(s_new):,} streams; {len(ext):,} file extents in the new image ({time.time() - t0:.0f}s)")

    def segments(self):
        p, ext = self.p, self.ext
        starts = sorted(ext)
        segs = []
        for i, (v, ph, st) in enumerate(p.ind):
            end = p.iv[i + 1] if i + 1 < len(p.iv) else p.vend
            v0, v1 = max(v, p.l6), min(end, p.l6 + p.l6size)
            if v0 >= v1:
                continue
            if st == 1:
                segs.append(Seg(v0, v1, 1, off=ph + (v0 - v)))
                continue
            orig = ph + (v0 - v)
            j = bisect.bisect_left(starts, v0)
            while j > 0 and starts[j - 1] + ext[starts[j - 1]][0] > v0:
                j -= 1
            cur, parts = v0, []
            while j < len(starts) and starts[j] < v1:
                s0 = starts[j]
                length, cands = ext[s0]
                if s0 + length > cur:
                    a, b = max(cur, s0), min(v1, s0 + length)
                    if a > cur:
                        parts.append([cur, a, None])
                    parts.append([a, b, [c - s0 for c in cands]])
                    cur = b
                j += 1
            if cur < v1:
                parts.append([cur, v1, None])
            for q, (a, b, deltas) in enumerate(parts):
                if deltas is None:   # padding between files: as its neighbours, or zeros
                    deltas = []
                    for r in (q - 1, q + 1):
                        if 0 <= r < len(parts) and parts[r][2]:
                            deltas += [d for d in parts[r][2][:2] if d not in deltas]
                    deltas.append(ZERO)
                segs.append(Seg(a, b, 0, orig=orig + (a - v0), cands=deltas))
        self.segs = segs
        self.sv = [s.v for s in segs]
        log(f"{len(segs):,} pieces ({sum(s.e - s.v for s in segs if s.kind == 0) / 2**30:.1f} GiB from the original release)")

    # 2. checking against the hash tree
    def part(self, s, a, b, d):
        if s.kind == 1:
            return self.p.storage(s.off + (a - s.v), b - a)
        if d is None or d == ZERO:
            return bytes(b - a)
        if isinstance(d, tuple):
            return self.p.storage(d[1] + (a - s.v), b - a)
        return self.base_read(a + d, b - a)

    def in_block(self, b):
        v0 = self.l6 + b * self.p.block
        v1 = min(v0 + self.p.block, self.l6 + self.p.l6size)
        k = bisect.bisect_right(self.sv, v0) - 1
        out = []
        while k < len(self.segs) and self.segs[k].v < v1:
            out.append(k)
            k += 1
        return v0, v1, out

    def choice(self, k):
        s = self.segs[k]
        return s.pick if s.pick is not None else (s.cands[0] if s.cands else None)

    def ok(self, b, picks):
        """Whether block b matches its hash with these choices."""
        return self.digest(b, picks) == self.p.block_hash(b)

    def digest(self, b, picks):
        """Block b's SHA-256 with these choices (the others as they are)."""
        v0, v1, ks = self.in_block(b)
        h, n = hashlib.sha256(), 0
        for k in ks:
            s = self.segs[k]
            a, e = max(v0, s.v), min(v1, s.e)
            h.update(self.part(s, a, e, picks[k] if k in picks else self.choice(k)))
            n += e - a
        if n < self.p.block:
            h.update(bytes(self.p.block - n))
        return h.digest()

    def distinct(self, k, b, cands):
        """The candidates that give different bytes for piece k within block b."""
        v0, v1, _ = self.in_block(b)
        s = self.segs[k]
        a, e = max(v0, s.v), min(v1, s.e)
        seen, out = set(), []
        for d in cands:
            h = hashlib.sha256(self.part(s, a, e, d)).digest()
            if h not in seen:
                seen.add(h)
                out.append(d)
        return out

    def first_pass(self):
        """Every block with the first choices; a failing block tries the combinations of its
        undecided pieces. A piece is decided by the first block it is confirmed in."""
        decided, bad = set(), []
        t0 = time.time()
        for b in range(self.p.blocks):
            v0, v1, ks = self.in_block(b)
            open_ = [k for k in ks if self.segs[k].kind == 0 and k not in decided]
            if self.ok(b, {}):
                picks = {}
            else:
                opts = [self.distinct(k, b, self.segs[k].cands) or [None] for k in open_]
                space = 1
                for o in opts:
                    space *= len(o)
                picks = None
                if space <= 50000:
                    for combo in itertools.product(*opts):
                        if self.ok(b, dict(zip(open_, combo))):
                            picks = dict(zip(open_, combo))
                            break
                if picks is None:
                    bad.append(b)
                    continue
            for k in open_:
                self.segs[k].pick = picks.get(k, self.choice(k))
                decided.add(k)
            if b % 100000 == 0 and b:
                log(f"  {b:,} of {self.p.blocks:,} blocks, {len(bad):,} not yet confirmed ({time.time() - t0:.0f}s)")
        self.decided = decided
        return bad

    def solve(self, bad):
        """Each remaining block on its own (its pieces cut at the block's edges), with more
        candidates, until no block more can be confirmed."""
        cuts = set()
        for b in bad:
            v0, v1, _ = self.in_block(b)
            cuts |= {v0, v1}
        self.cut(cuts)
        segs = self.segs
        bad_set = set(bad)
        for rnd in range(1, 6):
            pts = sorted((s.orig, s.pick + s.v - s.orig) for s in segs
                         if s.kind == 0 and isinstance(s.pick, int) and (s.v - self.l6) // self.p.block not in bad_set)
            ps = [q[0] for q in pts]
            still = []
            for b in bad:
                if self.solve_block(b, pts, ps, bad_set):
                    bad_set.discard(b)
                else:
                    still.append(b)
            log(f"  round {rnd}: {len(bad) - len(still)} more confirmed, {len(still)} left")
            if len(still) == len(bad):
                break
            bad = still
        return bad

    def cut(self, cuts):
        """The pieces cut at these virtual offsets."""
        cuts, segs = sorted(cuts), []
        for s in self.segs:
            i = bisect.bisect_right(cuts, s.v)
            while i < len(cuts) and cuts[i] < s.e:
                segs.append(s)
                s = s.split(cuts[i])
                i += 1
            segs.append(s)
        self.segs, self.sv = segs, [s.v for s in segs]

    def nearby(self, s, pts, ps, w=8):
        """Deltas of the confirmed data nearest to s in the original release's own order."""
        i = bisect.bisect_right(ps, s.orig) - 1
        return [s.orig + pts[j][1] - s.v for j in range(i - w, i + w + 1) if 0 <= j < len(pts)]

    def duplicates(self, s, bad_set):
        """The same bytes elsewhere in the new image (a file of the same sizes), already confirmed."""
        out = []
        i = bisect.bisect_right(self.key_starts, s.v) - 1
        while i >= 0 and self.key_starts[i] > s.v - 0x400000 and len(out) < 40:
            start = self.key_starts[i]
            for kk in self.key_of[start]:
                if not (start <= s.v and s.e <= start + kk[0]):
                    continue
                for other in self.keys[kk]:
                    a = other + (s.v - start)
                    j = bisect.bisect_right(self.sv, a) - 1
                    if other == start or j < 0 or self.segs[j].e < a + (s.e - s.v):
                        continue
                    t = self.segs[j]
                    if (a - self.l6) // self.p.block in bad_set:
                        continue
                    if t.kind == 1:
                        d = ("p", t.off + (a - t.v))
                    elif isinstance(t.pick, int):
                        d = a + t.pick - s.v
                    else:
                        continue
                    if d not in out:
                        out.append(d)
            i -= 1
        return out

    def solve_block(self, b, pts, ps, bad_set):
        v0, v1, ks = self.in_block(b)
        base = [k for k in ks if self.segs[k].kind == 0]
        opts = {}
        for k in base:
            s = self.segs[k]
            c = ([s.pick] if s.pick is not None else []) + s.cands + self.nearby(s, pts, ps) + self.duplicates(s, bad_set) + [ZERO]
            opts[k] = self.distinct(k, b, list(dict.fromkeys(c, None)))
        cur = {k: opts[k][0] for k in base}

        def accept(picks):
            for k, d in picks.items():
                self.segs[k].pick = d
            return True
        if self.ok(b, cur):
            return accept(cur)
        # one shift for all of the block's pieces (neighbouring files moved together)
        shifts = []
        for k in base:
            s = self.segs[k]
            shifts += [s.v + d - s.orig for d in opts[k] if isinstance(d, int)]
        for dm in dict.fromkeys(shifts):
            p = {k: self.segs[k].orig + dm - self.segs[k].v for k in base}
            if self.ok(b, p):
                return accept(p)
        # one, two, then three pieces at a time (within a budget of tries per block)
        budget = 200000
        for r in (1, 2, 3):
            for combo in itertools.combinations(base, r):
                space = 1
                for k in combo:
                    space *= len(opts[k])
                if space > 20000:
                    continue
                for ds in itertools.product(*[opts[k] for k in combo]):
                    p = dict(cur)
                    p.update(zip(combo, ds))
                    if self.ok(b, p):
                        return accept(p)
                budget -= space
                if budget < 0:
                    return False
        return False

    # 3. the result
    def layers(self):
        """(image offset, source, source offset) pieces: 0 = the base's file, 1 = romfs_patch.bin."""
        out = []
        for s in self.segs:
            at = s.v - self.l6
            if s.kind == 1:
                src, off = 1, s.off
            elif isinstance(s.pick, tuple):
                src, off = 1, s.pick[1]
            elif isinstance(s.pick, int):
                src, off = 0, s.v + s.pick
            else:
                src, off = LAYER_ZERO, 0
            if out:
                pat, psrc, poff = out[-1]
                if psrc == src and (src == LAYER_ZERO or poff + (at - pat) == off):
                    continue
            out.append((at, src, off))
        return out


def unconfirmed(patch, digests):
    """The level-6 blocks whose SHA-256 in `digests` (every block's, one after another) isn't the
    one the update has for it."""
    return [b for b in range(patch.blocks) if digests[b * 32:b * 32 + 32] != patch.hashes[b * 32:b * 32 + 32]]


VERIFY_CHUNK = 4 << 20    # (one read: many blocks at once, not a read and a decryption for each)
VERIFY_SHARE = 256 << 20  # (one worker's piece of the image, in image order: the disk is read mostly forward)


def verify_jobs():
    """SSBU_VERIFY_JOBS, else half the processors (at least 1, at most 6): processes that hash the image."""
    try:
        n = int(os.environ.get("SSBU_VERIFY_JOBS", "0"))
    except ValueError:
        n = 0
    return n if n > 0 else min(6, max(1, (os.cpu_count() or 2) // 2))


def hash_blocks(cfg, block, first, count):
    """The SHA-256s, one after another, of `count` blocks from `first` of the RomFS image `cfg` describes; a block the
    image ends in is hashed with zeros after it."""
    if sys.platform != "win32":
        import romfs_hash
        return romfs_hash.hash_blocks(cfg, block, first, count)
    img = RomfsImage(cfg)
    out, each = bytearray(), max(1, VERIFY_CHUNK // block)
    try:
        for b in range(first, first + count, each):
            size = min(each, first + count - b) * block
            data = img.read(b * block, size)
            if len(data) < size:
                data += bytes(size - len(data))
            view = memoryview(data)
            for at in range(0, size, block):
                out += hashlib.sha256(view[at:at + block]).digest()
    finally:
        img.close()
    return bytes(out)


def all_digests(patch, cfg):
    """Every block's SHA-256 (hash_blocks), a large image's by several processes at once (verify_jobs)."""
    share = max(1, VERIFY_SHARE // patch.block)
    parts = [(b, min(share, patch.blocks - b)) for b in range(0, patch.blocks, share)]
    jobs = min(verify_jobs(), len(parts))
    if jobs <= 1:
        return b"".join(hash_blocks(cfg, patch.block, b, n) for b, n in parts)
    from concurrent.futures import ProcessPoolExecutor
    t0, digests, said = time.time(), [], 0
    with ProcessPoolExecutor(jobs) as pool:
        waiting = [pool.submit(hash_blocks, cfg, patch.block, b, n) for b, n in parts]
        for (b, n), job in zip(parts, waiting):
            digests.append(job.result())
            if (b + n) // 200000 > said:
                said = (b + n) // 200000
                log(f"  verified {b + n:,} of {patch.blocks:,} blocks ({time.time() - t0:.0f}s)")
    return b"".join(digests)


def verify(patch, cfg, report=None):
    """Check every block of the RomFS that `cfg` describes against the update's hash tree;
    `report`: romfs.unverified.txt, written (report_unverified) or removed."""
    bad = unconfirmed(patch, all_digests(patch, cfg))
    log(f"{patch.blocks - len(bad):,} of {patch.blocks:,} blocks match the update's hash tree; {len(bad)} do not")
    if report:
        report_unverified(cfg, bad, patch.block, report)
    return bad


def held_in(cfg, blocks, block_size):
    """What of the game's data each block of the RomFS image that `cfg` describes holds:
    {block: [(loaded, text)]}; loaded: whether the game reads those bytes (a file of data.arc's
    file section, data.arc's header or file table, another file of the RomFS). The music and
    movies (data.arc's streams) are listed but not counted: wrong bytes there are heard or seen,
    not a crash. data.arc stores only hashes of its paths: a file is named by its path's hash40."""
    img = RomfsImage(cfg)
    try:
        entries = list(romfs_entries(img))
        others = [(off, off + size, f"RomFS file {path}") for path, off, size in entries if path != "data.arc" and size]
        others.append((0, struct.unpack("<10Q", img.read(0, 0x50))[9], "the RomFS's own header and tables"))
        arc_at = data_arc_offset(img)
        arc_end = arc_at + next(size for path, _off, size in entries if path == "data.arc")
        arc, why, files, streams = None, "", [], []
        try:
            arc = Arc(lambda off, n: img.read(arc_at + off, n))
        except SystemExit as e:   # (data.arc's own table among the wrong bytes)
            why = str(e.code)
        if arc:
            tables = arc.header[4]
            data_start, _decomp, comp, _ = struct.unpack("<4I", arc.read(tables, 16))
            files.append((0, 0x38, "data.arc's header"))
            files.append((tables, tables + data_start + comp, "data.arc's file table"))
            names = defaultdict(set)
            for (h, region), (o, st, _sz, _fl) in arc.files_by_path().items():
                if st:
                    names[(o, st)].add(f"{h:#012x}" + (f" (region {region})" if region else ""))
            for o, st, _sz, _fl in arc.reachable():
                if st:
                    names.setdefault((o, st), set())
            for (o, st), paths in names.items():
                files.append((o, o + st, f"file data.arc+{o:#x} ({st:#x} bytes): " +
                              ("path hash40 " + ", ".join(sorted(paths)) if paths else "reached by no path of its own")))
            for (h, variant), (o, size) in arc.streams().items():
                if size:
                    streams.append((o, o + size, f"stream data.arc+{o:#x} ({size:#x} bytes): hash40 {h:#012x}"
                                    + (f" (variant {variant})" if variant else "") + ", music or a movie"))
        files.sort()
        starts = [f[0] for f in files]
        reach = list(itertools.accumulate((f[1] for f in files), max))   # (the furthest end so far)
        out = {}
        for b in blocks:
            s, e = b * block_size, (b + 1) * block_size
            found = [(True, text) for a, z, text in others if a < e and s < z]
            if arc_at < e and s < arc_end:
                if arc is None:
                    found.append((True, f"data.arc, whose file table could not be read ({why})"))
                a, z = s - arc_at, e - arc_at
                i, hits = bisect.bisect_left(starts, z) - 1, []
                while i >= 0 and reach[i] > a:
                    if files[i][1] > a:
                        hits.append((True, files[i][2]))
                    i -= 1
                found += reversed(hits)
                found += [(False, text) for o, oe, text in streams if o < z and a < oe]
            out[b] = found
        return out
    finally:
        img.close()


def report_unverified(cfg, bad, block_size, report):
    """romfs.unverified.txt: each unconfirmed block, its image offset, and what it holds
    (held_in) - or no file, when every block is confirmed. Returns the blocks inside files the
    game loads."""
    if not bad:
        if os.path.exists(report):
            os.remove(report)
        return []
    held = held_in(cfg, bad, block_size)
    loaded = [b for b in bad if any(ld for ld, _ in held[b])]
    with open(report, "w", newline="\n") as f:
        f.write("# 16 KB blocks of the updated RomFS whose bytes are unconfirmed: <block> <image offset>, then what\n"
                "# each holds, indented: \"loaded\" (the game reads it) or \"listed\" (music, movies, padding)\n"
                f"# {len(bad)} blocks, {len(loaded)} inside files the game loads\n")
        for b in bad:
            f.write(f"{b} {b * block_size:#x}\n")
            for ld, text in held[b] or [(False, "no file: padding between files")]:
                f.write(f"  {'loaded' if ld else 'listed'} {text}\n")
    for b in loaded:
        log(f"  block {b} ({b * block_size:#x}): " + "; ".join(text for ld, text in held[b] if ld))
    return loaded


# ---- the blocks still unconfirmed, looked for by their hash ----------------------------------
ANCHOR = 32          # bytes that anchor the search for a block
GUESSES = 8          # anchors taken from a block's best guess, one in each 1/8 of it
SCAN = 64 << 20      # how much of a source is searched at a time
MAX_HITS = 20000     # places a block's anchors may occur (each a 16 KB read and hash) before it is given up
MAX_RECOVER = 4096   # unconfirmed blocks beyond which none is looked for (the image is not the update's at all)


def certain_bytes(patch, b):
    """Block b's bytes that are the update's own data, so certain: [(offset in the block, bytes)]."""
    v0 = patch.l6 + b * patch.block
    return [(pv - v0, patch.storage(ph, m)) for pv, m, st, ph in patch.pieces(v0, block_size_at(patch, b)) if st == 1]


def anchor(runs, size=ANCHOR):
    """(offset in the block, bytes): the `size` bytes of these runs with the most distinct values
    (the least likely to occur elsewhere by chance); None when no run is that long, or every
    window of them is nearly uniform (zeros, a fill pattern)."""
    best = None
    for at, data in runs:
        for i in range(0, len(data) - size + 1, size // 2):
            w = data[i:i + size]
            score = len(set(w))
            if best is None or score > best[0]:
                best = (score, at + i, w)
    return (best[1], best[2]) if best and best[0] >= size // 4 else None


def anchors(patch, b, guess):
    """Where block b's search starts from: [(offset in the block, bytes)]. First its certain
    bytes (the update's own data in it); then pieces of its best guess (`guess`, the bytes the
    image has there now), one from each eighth of it: a wrong guess is most often wrong in a few
    hundred bytes only, so most of these are the block's own bytes (with 13.0.5 over a merged
    13.0.4, the one block left was all original-release data, its guess wrong in 202 bytes)."""
    out = [a for a in [anchor(certain_bytes(patch, b))] if a]
    part = len(guess) // GUESSES
    for k in range(GUESSES):
        a = anchor([(k * part, guess[k * part:(k + 1) * part])])
        if a and a[1] not in (x[1] for x in out):
            out.append(a)
    return out


def block_size_at(patch, b):
    """How many bytes of the image block b holds (the last block may be short)."""
    return min(patch.block, patch.l6size - b * patch.block)


def block_matches(patch, b, data):
    """Whether `data` (block b's bytes, as many as the image has there) has the hash the update has for b."""
    return hashlib.sha256(data + bytes(patch.block - len(data))).digest() == patch.block_hash(b)


def find_blocks(patch, paths, wanted, crypt):
    """Each wanted block {b: [(offset in the block, anchor bytes)]} looked for in the files `paths`:
    every place one of its anchors occurs is a candidate start, read and hashed - one pass over
    each file for all the blocks. {b: (path index, offset)} for those found. crypt: romfs.crypt's (nca.read_crypt), for
    the game's own file read in place: in its encrypted bytes no block would ever be found."""
    found, todo, hits, tried = {}, defaultdict(list), defaultdict(int), defaultdict(set)
    for b, ancs in wanted.items():
        for q, needle in ancs:
            todo[needle].append((b, q))
    left = set(wanted)

    def drop(b):
        left.discard(b)
        for needle in list(todo):
            todo[needle] = [w for w in todo[needle] if w[0] != b]
            if not todo[needle]:
                del todo[needle]
    for src, path in enumerate(paths):
        if not todo:
            break
        t0, size = time.time(), os.path.getsize(path)
        log(f"  searching {path} ({size / 2**30:.1f} GiB) for {len(left)} blocks")
        with closing(open_source(path, crypt)) as f, closing(open_source(path, crypt)) as g:
            pos, tail = 0, b""
            while todo:
                chunk = f.read(SCAN)
                if not chunk:
                    break
                buf, at = tail + chunk, pos - len(tail)
                for needle in list(todo):
                    i = buf.find(needle)
                    while i >= 0 and needle in todo:
                        for b, q in list(todo.get(needle, ())):
                            x = at + i - q
                            if x < 0 or x in tried[b]:
                                continue
                            tried[b].add(x)
                            hits[b] += 1
                            g.seek(x)
                            if block_matches(patch, b, g.read(block_size_at(patch, b))):
                                found[b] = (src, x)
                                log(f"  block {b}: found at {path}+{x:#x}")
                                drop(b)
                            elif hits[b] >= MAX_HITS:
                                log(f"  block {b}: its anchors occur over {MAX_HITS} times; given up")
                                drop(b)
                        i = buf.find(needle, i + 1)
                tail = buf[-(ANCHOR - 1):]
                pos += len(chunk)
        log(f"  ({time.time() - t0:.0f}s)")
    for b in sorted(left):
        log(f"  block {b}: not found ({hits[b]} places tried)")
    return found


def remap(cfg, moves):
    """romfs.layers (of the layered `cfg`) with each [image offset, + n) taken from (source, offset):
    moves [(image offset, n, source, offset)]."""
    with open(cfg, encoding="utf-8-sig") as f:
        map_path = [line.strip() for line in f.read().splitlines() if line.strip()][1]
    size, entries = read_layers(map_path)
    for start, n, src, off in sorted(moves):
        end = start + n
        k = bisect.bisect_right([e[0] for e in entries], end) - 1
        a, s, o = entries[k]
        after = [(end, s, o if s == LAYER_ZERO else o + (end - a))] if end < size else []
        entries = [e for e in entries if e[0] < start] + [(start, src, off)] + after + [e for e in entries if e[0] > end]
    write_layers(map_path + ".partial", size, entries)
    put_in_place(map_path + ".partial", map_path)


def recover(patch, cfg, bad, dry_run=False, said=None):
    """Every unconfirmed block looked for by its hash in the files the image is made of (the
    base's file - the old base's other copies of the same bytes - and romfs_patch.bin, the
    update's own data), anchored by its certain bytes and pieces of its best guess (anchors). A block
    found is mapped there in romfs.layers - unless `dry_run`, which only says where it is.
    Returns {block: (path, offset)} of the blocks found (and, unless dry_run, confirmed by
    reading them back through romfs.cfg)."""
    img = RomfsImage(cfg)
    layered, paths, crypt = img.entries is not None, list(img.paths), img.crypt
    img.close()
    if len(bad) > MAX_RECOVER:
        log(f"{len(bad):,} blocks unconfirmed: too many to look for one by one (this image is not the update's, laid out "
            "otherwise, or its base is not this game)")
        return {}
    wanted = {}
    img = RomfsImage(cfg)
    try:
        for b in bad:
            ancs = anchors(patch, b, img.read(b * patch.block, block_size_at(patch, b)))
            if ancs:
                wanted[b] = ancs
            else:
                log(f"  block {b}: nothing in it to search by (zeros, a fill pattern); not searched")
    finally:
        img.close()
    log(f"looking for {len(wanted)} of the {len(bad)} unconfirmed blocks by their hash:")
    found = find_blocks(patch, paths, wanted, crypt) if wanted else {}
    out = {b: (paths[src], x) for b, (src, x) in found.items()}
    if not found or dry_run or not layered:
        log(f"{len(found)} of {len(bad)} unconfirmed blocks found" + ((said or " (dry run: nothing changed)") if dry_run else ""))
        return out
    remap(cfg, [(b * patch.block, block_size_at(patch, b), src, x) for b, (src, x) in found.items()])
    img = RomfsImage(cfg)
    try:
        out = {b: w for b, w in out.items() if block_matches(patch, b, img.read(b * patch.block, block_size_at(patch, b)))}
    finally:
        img.close()
    log(f"{len(out)} of {len(bad)} unconfirmed blocks found and mapped in romfs.layers")
    return out


def write_patch_data(patch, path, end, cfg=None):
    """The patch's own data, decrypted, as one plain file (romfs_patch.bin). From an .nsz it is there already
    (tools/nsz.py Split): moved, not written again. cfg: a romfs.cfg that reads the file of before goes just before the new one takes
    its place - with the map of before it would be the wrong data, and a second copy for the time between is 3.8 GB. Stopped there,
    the game data is not set up, which the launcher sees and goes on with."""
    def ours():
        if cfg and os.path.exists(path):
            drop_cfgs(cfg, path)
    if patch.nca.split and patch.sec.start == 0x4000:
        ours()
        if patch.nca.split.take(path, end):
            return
    chunk, done, t0 = 64 << 20, 0, time.time()
    with open(path + ".partial", "wb") as f:
        while done < end:
            n = min(chunk, end - done)
            f.write(patch.storage(done, n))
            done += n
            if done % (1 << 30) < chunk:
                log(f"  {path}: {done / 2**30:.1f} of {end / 2**30:.1f} GiB ({time.time() - t0:.0f}s)")
    if patch.nca.split:
        patch.nca.split.close()   # (one of its files may be this one: Windows replaces no open file)
    ours()
    put_in_place(path + ".partial", path)


def open_patch(nsp, keydir, inner=None):
    patch = Patch(nsp, keydir, inner)
    log(f"update: patch data {patch.data_end / 2**30:.2f} GiB, {len(patch.ind):,} patch pieces, "
        f"new RomFS {patch.l6size / 2**30:.2f} GiB in {patch.blocks:,} blocks")
    return patch


def apply_exefs(patch, dump):
    """The update's ExeFS into <dump>/exefs."""
    log("ExeFS:")
    for name, off, size in pfs0_entries(patch.exefs):
        log(f"  {name:<12} {size:>10}")
        copy_out(patch.exefs, off, size, os.path.join(dump, "exefs", name))


VERIFY_PENDING = "romfs.verify_pending"   # (dump/modules: the updated data is written, its blocks not checked yet)
MERGED = "over a base that is not the original release"   # (in it: some blocks are known to need the search)
APART = "romfs.found.json"   # (dump/modules: the blocks `check --apart` found elsewhere, not yet in the map: mend)


def map_of(modules):
    """The layer map romfs.cfg names: romfs.layers, or one of its own for data read in place (write_data)."""
    try:
        with open(os.path.join(modules, "romfs.cfg"), encoding="utf-8-sig") as f:
            lines = [l.strip() for l in f.read().splitlines() if l.strip()]
        if len(lines) > 1 and lines[0] == "layered":
            return lines[1]
    except (OSError, UnicodeDecodeError):
        pass
    return os.path.join(modules, "romfs.layers")


MAP_IN_PLACE = re.compile(r"romfs_inplace_[0-9a-f]{8}\.layers")


HALF = ("romfs_inplace.partial", "romfs.cfg.partial", "romfs.crypt.partial", "romfs_patch.bin.partial")   # (of a set-up cut short)


def drop_maps(modules):
    """The maps no cfg names any more, once the data is checked: those of data read in place, and the copy's while the data is; and
    what a set-up cut short left half written."""
    try:
        named = set()
        for name in os.listdir(modules):
            if name.endswith(".cfg"):
                with open(os.path.join(modules, name), encoding="utf-8-sig") as f:
                    named |= {os.path.basename(l.strip().replace("\\", "/")).lower() for l in f.read().splitlines()}
        if not any(MAP_IN_PLACE.fullmatch(n) for n in named):
            named.add("romfs.layers")
        for name in os.listdir(modules):
            if (MAP_IN_PLACE.fullmatch(name) or name in HALF or name == "romfs.layers") and name not in named:
                os.remove(os.path.join(modules, name))
    except (OSError, UnicodeDecodeError) as e:
        log(f"  a map of the game's data that is not needed any more could not be removed ({e})")


def to_disk(modules):
    """(Linux) The updated data really on the disk, before VERIFY_PENDING goes: a power cut soon after could leave zeros in
    data that counts as set up. False when the disk says it could not."""
    if sys.platform != "linux":
        return True
    try:
        for name in dict.fromkeys(("romfs_patch.bin", "romfs.crypt", "romfs.layers", os.path.basename(map_of(modules)), "romfs.cfg", ".")):
            path = os.path.join(modules, name)
            if os.path.exists(path):
                f = os.open(path, os.O_RDONLY)
                try:
                    os.fsync(f)
                finally:
                    os.close(f)
    except OSError as e:
        log(f"the updated game data could not be written to the disk ({e}): it is set up again the next time")
        return False
    return True


def drop_copy(modules):
    """romfs_patch.bin of an earlier set-up, once the checked romfs.cfg reads the update's data from the player's package instead.
    Only when it says so itself: a cfg that names any romfs_patch.bin (this one, or this one before the folder was moved) keeps it."""
    drop_maps(modules)
    old = os.path.join(modules, "romfs_patch.bin")
    try:
        with open(os.path.join(modules, "romfs.cfg"), encoding="utf-8-sig") as f:
            lines = [l.strip() for l in f.read().splitlines() if l.strip()]
        if not os.path.exists(old) or len(lines) < 4 or lines[0] != "layered" or not all(map(os.path.isfile, lines[1:])):
            return
        if any(os.path.basename(l.replace("\\", "/")).lower() == "romfs_patch.bin" for l in lines):
            return
        os.remove(old)
        log(f"  {old}: not read any more, removed")
    except OSError as e:
        log(f"  {old} is not needed any more and could not be removed ({e})")


def left_where_it_is(patch, dump):
    """(SSBU_UPDATE_IN_PLACE=1 or new, off unless set) (file, where the patch's section starts in it) when the update's own data can be
    read from the player's package, decrypted as it is read, instead of from a copy (romfs_patch.bin, 3.8 GB); else None. Not a copy of
    ours (the plain copy of an .nsz, in dump), nor an emulator's store, which the emulator changes as it likes, nor a drive that can go
    away (tools/drives.py). new ("Save disk space"): not in an install that has its copy either, whose player may count on it."""
    want = os.environ.get("SSBU_UPDATE_IN_PLACE", "").strip()
    if want not in ("1", "new") or patch.nca.split or patch.sec.nca is not patch.nca:
        return None
    import drives
    import gamefiles
    path = os.path.abspath(patch.nca.path)
    if want == "new":
        if os.path.exists(os.path.join(os.path.dirname(os.path.abspath(dump)), OWN_COPY)):
            log("  the update's data is copied: your own copy was asked for (Settings > Storage)")
            return None
        if has_copy(os.path.join(dump, "modules")):
            log("  this install has its own copy of the update's data: it keeps one")
            return None
    for folder, whose in ((dump, "OpenSmash's own copy"), (DUMP, "OpenSmash's own copy")):
        if os.path.normcase(path).startswith(os.path.normcase(os.path.abspath(folder)) + os.sep):
            log(f"  {path}: {whose}, so the update's data is copied from it")
            return None
    parts = os.path.dirname(path)
    while parts != os.path.dirname(parts):
        if gamefiles.emulator_store(parts):
            log(f"  {path}: in an emulator's folder, so the update's data is copied from it")
            return None
        parts = os.path.dirname(parts)
    away = drives.why_not(path)
    if away:
        log(f"  {path}: {away}, so the update's data is copied from it")
        return None
    return path, patch.nca.base + patch.sec.start


OWN_COPY = os.path.join("config", "own_copy.txt")   # (the player's choice, "Make my own copy": a later set-up copies the update's data too)


def cfg_lines(cfg):
    """A layered cfg's lines; [] for another one, or none."""
    try:
        with open(cfg, encoding="utf-8-sig") as f:
            lines = [l.strip() for l in f.read().splitlines() if l.strip()]
    except (OSError, UnicodeDecodeError):
        return []
    return lines if lines[:1] == ["layered"] else []


def has_copy(modules):
    """Whether romfs.cfg reads the update's data from romfs_patch.bin, and that is there."""
    return any(os.path.basename(l.replace("\\", "/")).lower() == "romfs_patch.bin" and os.path.isfile(l)
               for l in cfg_lines(os.path.join(modules, "romfs.cfg"))[3:])


class NoCopy(Exception):
    """Why no own copy was made, for the player."""


def read_elsewhere(modules, package):
    """Whether the game reads `package`, or may, for more than the update's data: a cfg names it, or a file that may be the same one, in
    another place than the update's. What can't be told counts as yes. (As OpenSmash.Core GameSource.cs OnlyTheUpdate.)"""
    own = os.path.join(modules, "romfs_patch.bin")
    try:
        for name in os.listdir(modules):
            if not name.lower().endswith(".cfg"):
                continue
            with open(os.path.join(modules, name), encoding="utf-8-sig") as f:
                lines = [l.strip() for l in f.read().splitlines() if l.strip()]
            for k, line in enumerate(lines):
                if not os.path.isabs(line) or _is(line, own) or (k == 3 and lines[0] == "layered" and _is(line, package)):
                    continue
                if _is(line, package) or os.path.samefile(line, package):
                    return True
    except (OSError, ValueError):
        return True
    return False


def own_copy(modules, say=log):
    """("Make my own copy") The update's data, read from the player's package until now, copied to romfs_patch.bin, and the package not
    needed any more. The copy has every byte at the place it has in the package (what is before it is a hole), so no map changes, not a
    mod's either: only the name in the cfgs, one after the other, each in one step, with both files there. Cut short anywhere, the game
    reads the package or the copy, whole; the next run ends the work."""
    cfg, own = os.path.join(modules, "romfs.cfg"), os.path.abspath(os.path.join(modules, "romfs_patch.bin"))
    names = [os.path.join(modules, n) for n in ("romfs_vanilla.cfg", "romfs.cfg")]
    package = next((l[3] for l in map(cfg_lines, reversed(names)) if len(l) > 3 and l[3] and not _is(l[3], own)), None)
    crypt = crypt_file(cfg)
    if package is None:
        if not has_copy(modules):
            raise NoCopy("The game's data is not set up here.")
        return False
    if os.path.exists(os.path.join(modules, VERIFY_PENDING)):
        raise NoCopy("The game's data is not checked yet. Finish the set-up first.")
    if not os.path.isfile(package):
        raise NoCopy(f"The update file is not there: {package}")
    if read_elsewhere(modules, package):
        raise NoCopy(f"The game itself may be read from this file too, so it has to stay, and a copy would save nothing: {package}")
    samples = []
    for line in crypt_lines(crypt) if os.path.exists(crypt) else []:
        p = line.split("\t")
        if len(p) == 5 and p[1] == "=" and _is(p[0], package):
            samples.append((int(p[2]), int(p[3]), int(p[4], 16)))
    if not samples:
        raise NoCopy("The game's data was not set up from an update file read where it is.")
    start, end = min(s[0] for s in samples), max(s[0] + s[1] for s in samples)   # (patch_samples: the first and the last byte)
    with closing(open_source(package, read_crypt(cfg))) as f:
        def right(source):
            for at, size, crc in samples:
                source.seek(at)
                if zlib.crc32(source.read(size)) != crc:
                    return False
            return True
        if not right(f):
            raise NoCopy(f"This is not the update file the game was set up with: {package}")
        half, done, crc, t0 = own + ".partial", start, 0, 0.0
        ready = os.path.isfile(own) and os.path.getsize(own) == end
        if ready:   # (a run cut short after the copy: it got its name when it was whole)
            with open(own, "rb") as there:
                ready = right(there)
        if not ready:
            free = shutil.disk_usage(modules).free + (on_disk(half) if os.path.exists(half) else 0)
            if free < end - start + ROOM:
                raise NoCopy(f"Not enough free space: the copy needs {(end - start + ROOM) / 1e9:.1f} GB, {free / 1e9:.1f} GB are free.")
            with open(half, "wb") as out:
                make_sparse(out)
                out.seek(start)
                f.seek(start)
                while done < end:
                    data = f.read(min(16 << 20, end - done))
                    if not data:
                        raise NoCopy(f"The update file ends too soon: {package}")
                    out.write(data)
                    crc, done = zlib.crc32(data, crc), done + len(data)
                    if time.time() - t0 > 0.5 or done == end:
                        t0 = time.time()
                        say(f"own copy {(done - start) * 90 // (end - start)} %")
                out.flush()
                os.fsync(out.fileno())
            with open(half, "rb") as back:   # (as it is on the disk: what the game will read)
                back.seek(start)
                got, left = 0, end - start
                while left:
                    data = back.read(min(16 << 20, left))
                    if not data:
                        break
                    got, left = zlib.crc32(data, got), left - len(data)
                if left or got != crc or not right(back):
                    raise NoCopy("The copy did not read back right. The disk may be damaged. Nothing was changed.")
    say("own copy 98 %")
    choice = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(modules))), OWN_COPY)
    os.makedirs(os.path.dirname(choice), exist_ok=True)
    with open(choice, "w", encoding="utf-8", newline="\n") as f:   # (before the switch: a later set-up must not go back to a file that may be gone)
        f.write("on\n")
    if not ready:
        put_in_place(half, own)
    for name in names:   # (romfs.cfg last: what the game reads)
        with contextlib.suppress(FileNotFoundError):
            with open(name, encoding="utf-8-sig") as f:
                lines = f.read().splitlines()
            at = [k for k, l in enumerate(lines) if l.strip()]
            if len(at) > 3 and lines[at[0]].strip() == "layered" and _is(lines[at[3]].strip(), package):
                lines[at[3]] = own
                with open(name + ".partial", "w", encoding="utf-8", newline="\n") as f:
                    f.write("\n".join(lines) + "\n")
                    f.flush()
                    os.fsync(f.fileno())
                put_in_place(name + ".partial", name)
    add_crypts(cfg, package, start, end, [], damaged_ok=False)   # (after the last cfg that needed them)
    say("own copy 100 %")
    return True


ROOM = 200 << 20   # (left free beside the copy)


def on_disk(path):
    import trim
    return trim.on_disk(path)


def _is(a, b):
    """One file, as runtime/hle_fs.c rom_same_path has it."""
    return a.replace("/", "\\").lower() == b.replace("/", "\\").lower()


def patch_regions(patch, start, end):
    """The encrypted regions of the patch's data [0, end), for romfs.crypt: its section starts at byte `start` of its file."""
    if patch.sec.enc_type == 1 or patch.nca.plaintext:
        return []
    out = []
    for k, (at, _size, generation) in enumerate(patch.ctr):
        stop = min(patch.cv[k + 1] if k + 1 < len(patch.ctr) else patch.cend, end)
        if at >= stop:
            continue
        counter = struct.pack(">II", patch.secure, generation)
        if out and out[-1][1] == start + at and out[-1][4] == counter:
            out[-1] = (out[-1][0], start + stop, *out[-1][2:])
        else:
            out.append((start + at, start + stop, patch.nca.base, patch.nca.body_key, counter))
    return out


SAMPLES = 64


def patch_samples(patch, start, end, regions):
    """SAMPLES pieces of the patch's data, spread over it, with its first and last region: each start of the game looks at them."""
    size = 4096
    at = {end * i // SAMPLES for i in range(SAMPLES)} | {max(0, end - size)}
    if regions:
        at |= {regions[0][0] - start, regions[-1][0] - start, max(0, regions[0][1] - start - size)}
    return [nca_sample(start + a, patch.storage(a, min(size, end - a))) for a in sorted(at) if a < end]


def listed_so(cfg, path, start, end, regions, samples):
    """Whether romfs.crypt has `path` with these regions in [start, end), and these samples or none (the base's step took them away): then
    it is the package it was, and a cfg that names it stays right while romfs.crypt is written."""
    mine, seen = set(), set()
    try:
        lines = crypt_lines(crypt_file(cfg))
    except FileNotFoundError:
        lines = []
    for line in lines:
        p = line.split("\t")
        if not _is(p[0], os.path.abspath(path)):
            continue
        if len(p) == 5 and p[1] == "=":
            seen.add((int(p[2]), int(p[3]), int(p[4], 16)))
        elif len(p) == 6 and int(p[1]) < end and int(p[2]) > start:
            mine.add((int(p[1]), int(p[2]), int(p[3]), bytes.fromhex(p[4]), bytes.fromhex(p[5])))
    return mine == set(regions) and (seen == set(samples) if seen else bool(regions))


def write_data(patch, base_path, layers, patch_end, dump, original):
    """The updated data for the game to read, its check still to come (VERIFY_PENDING): the update's own data copied, or left in the
    player's package (left_where_it_is), the layer map, and romfs.cfg last. Returns romfs.cfg's path.
    Cut short anywhere, romfs.cfg still names the data of before, whole, or there is none (a copy put in the place of a copy, or another
    package that has the name of the one before): the two
    ways, and two packages, have other offsets in their maps, so a map in place has a name of its own, by what is in it, and
    romfs.cfg is changed in one step."""
    modules = os.path.join(dump, "modules")
    bin_path = os.path.abspath(os.path.join(modules, "romfs_patch.bin"))
    map_path = os.path.abspath(os.path.join(modules, "romfs.layers"))
    cfg, pending = os.path.join(modules, "romfs.cfg"), os.path.join(modules, VERIFY_PENDING)
    place = left_where_it_is(patch, dump)
    if place:
        bin_path, start = place
        regions = patch_regions(patch, start, patch_end)
        log(f"the update's data ({patch_end / 2**30:.2f} GiB) is read from {bin_path}, which must stay where it is: "
            f"{len(regions):,} encrypted regions, {len(layers):,} layer pieces")
        layers = [(at, src, off + start if src == 1 else off) for at, src, off in layers]
    else:
        log(f"writing {bin_path} ({patch_end / 2**30:.2f} GiB) and {len(layers):,} layer pieces")
        write_patch_data(patch, bin_path, patch_end, cfg)
    with open(pending, "w", newline="\n") as f:   # (before the map: a run cut short here checks the data again)
        f.write("the updated game data is not checked yet: tools/update.py check\n" + ("" if original else MERGED + "\n"))
    if place:   # (after the mark, before the cfg that needs it)
        samples = patch_samples(patch, start, patch_end, regions)
        if not listed_so(cfg, bin_path, start, start + patch_end, regions, samples):   # (another package under the name of the one before)
            drop_cfgs(cfg, bin_path)
        add_crypts(cfg, bin_path, start, start + patch_end, regions, samples, damaged_ok=False)
        half = os.path.join(modules, "romfs_inplace.partial")
        write_layers(half, patch.l6size, layers)
        with open(half, "r+b") as f:
            map_path = os.path.abspath(os.path.join(modules, f"romfs_inplace_{zlib.crc32(f.read()):08x}.layers"))
            os.fsync(f.fileno())
        put_in_place(half, map_path)
    else:
        write_layers(map_path, patch.l6size, layers)
    with open(cfg + ".partial", "w", encoding="utf-8", newline="\n") as f:   # (names with letters of any language)
        f.write(f"layered\n{map_path}\n{base_path}\n{bin_path}\n")
        f.flush()
        os.fsync(f.fileno())
    put_in_place(cfg + ".partial", cfg)
    if not place and os.path.exists(crypt_file(cfg)):   # (the samples of a package that is not read any more; after the cfg that read it)
        add_crypts(cfg, bin_path, 0, 0, [], damaged_ok=False)
    return cfg


def apply_romfs(patch, base_cfg, keydir, dump, later=False):
    """The updated RomFS over the base's: <dump>/modules/romfs.cfg and its files.
    Returns the blocks left unconfirmed. later (apply --verify-later): the check of every block is left to
    `update.py check --apart`, which can run beside the build; VERIFY_PENDING says so until it is done, and the data does
    not count as set up before (tools/build_game.py). Over the original release the pieces are where the patch says
    (is_original checked a sample); over another base (VERIFY_PENDING says MERGED) all but a few blocks were confirmed one
    by one while they were placed, and those few are searched for in the whole base, 6 minutes of a tester's first install."""
    t0 = time.time()
    modules = os.path.join(dump, "modules")
    os.makedirs(modules, exist_ok=True)
    b = Builder(patch, base_cfg, keydir)
    start = b.base_section()
    original = start is not None and b.is_original(start)
    if original:
        log("the base is the release this update was made for: applying the patch as it is")
    else:
        log("the base is not the release this update was made for (an earlier update merged in?): "
            "finding the original release's pieces in it")
        new, old = b.tables()
        b.extents(new, old)
        b.segments()
        log("checking each block against the update's hash tree:")
        bad = b.first_pass()
        log(f"first pass: {patch.blocks - len(bad):,} of {patch.blocks:,} blocks confirmed ({time.time() - t0:.0f}s)")
        if bad:
            b.solve(bad)

    layers = b.layers()
    patch_end = max([s.off + (s.e - s.v) for s in b.segs if s.kind == 1] +
                    [s.pick[1] + (s.e - s.v) for s in b.segs if isinstance(s.pick, tuple)])
    cfg = write_data(patch, b.base_path, layers, patch_end, dump, original)
    pending = os.path.join(modules, VERIFY_PENDING)
    if later:
        log(f"wrote {cfg}; its blocks are checked beside the build (done in {time.time() - t0:.0f}s)")
        return []
    log(f"wrote {cfg}; verifying the result as the runtime will read it:")
    bad = check_result(patch, cfg, os.path.join(modules, "romfs.unverified.txt"))
    if to_disk(modules):
        os.remove(pending)
        drop_copy(modules)
    log(f"done in {time.time() - t0:.0f}s")
    return bad


def mend(cfg, apart):
    """The blocks `check --apart` found (the file `apart`, then removed) put in the map in one step, each read back and
    held against its hash; one that is not right, and the map is as it was. For a moment when nothing reads the game data.
    True: the map was changed."""
    if not os.path.exists(apart):
        return False
    with open(apart, encoding="utf-8") as f:
        found = json.load(f)
    with open(cfg, encoding="utf-8-sig") as f:
        map_path = [line.strip() for line in f.read().splitlines() if line.strip()][1]
    with open(map_path, "rb") as f:
        before = f.read()
    remap(cfg, [(at, n, src, off) for at, n, src, off, _hash in found["blocks"]])
    img = RomfsImage(cfg)
    try:
        wrong = [at for at, n, _src, _off, digest in found["blocks"]
                 if hashlib.sha256(img.read(at, n) + bytes(found["size"] - n)).hexdigest() != digest]
    finally:
        img.close()
    if wrong:
        with open(map_path + ".partial", "wb") as f:
            f.write(before)
        put_in_place(map_path + ".partial", map_path)
        raise SystemExit(f"{len(wrong)} of the {len(found['blocks'])} blocks found for the updated game data do not read back right: "
                         "the map is left as it was")
    os.remove(apart)
    return True


def check_result(patch, cfg, report, apart=None):
    """The updated RomFS verified; the blocks that don't match are looked for by their hash
    (recover) and those still unconfirmed listed in `report`, with a warning. The install goes
    on: most players have only a merged base. Returns the blocks left unconfirmed.
    apart: a file for the blocks found, the map left alone (mend puts them in): beside a build, which reads it."""
    bad = verify(patch, cfg)
    if bad:
        found = recover(patch, cfg, bad, dry_run=bool(apart), said=" (put in the map after the build)" if apart else None)
        if apart and found:
            img = RomfsImage(cfg)
            paths = list(img.paths)
            img.close()
            with open(apart + ".partial", "w", encoding="utf-8", newline="\n") as f:
                json.dump({"size": patch.block, "blocks": [[b * patch.block, block_size_at(patch, b), paths.index(path), off, patch.block_hash(b).hex()]
                                                           for b, (path, off) in sorted(found.items())]}, f)
            put_in_place(apart + ".partial", apart)
        bad = [b for b in bad if b not in found]
    loaded = report_unverified(cfg, bad, patch.block, report)
    if bad:
        log(f"WARNING: {len(bad)} blocks of 16 KB of the updated game data are unconfirmed, {len(loaded)} of them inside "
            f"files the game loads (listed in {report}). A crash in the game's data may come from them.")
    return bad


def apply(a):
    patch = open_patch(a.nsp, a.keys, a.inner)
    apply_exefs(patch, a.dump)
    apply_romfs(patch, a.base, a.keys, a.dump, a.verify_later)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["apply", "check", "verify", "recover"])
    ap.add_argument("nsp", help="the update: a Patch NSP, or its Program NCA (a .nca file, or an installed one's 00 file)")
    ap.add_argument("--keys", required=True, help="folder with prod.keys (and title.keys)")
    ap.add_argument("--dump", default=DUMP, help=argparse.SUPPRESS)   # (where to write: tests)
    ap.add_argument("--base", help="apply: romfs.cfg of the installed base (e.g. dump/modules/romfs.cfg)")
    ap.add_argument("--inner", help="the update's Program NCA inside the package, by name (a package can hold the "
                                    "game and its update together; without it, the Program NCA with a patch RomFS)")
    ap.add_argument("--dry-run", action="store_true", help="recover: only say which unconfirmed blocks would be found, "
                                                           "and where; change nothing")
    ap.add_argument("--verify-later", action="store_true", help="apply: leave the check of every block to `check`")
    ap.add_argument("--apart", action="store_true", help="check: the blocks found elsewhere are written to "
                                                         "dump/modules/" + APART + ", the map is left alone (mend)")
    a = ap.parse_args()
    if a.cmd == "apply":
        if not a.base:
            raise SystemExit("apply needs --base <the base's romfs.cfg>")
        apply(a)
        return
    patch = Patch(a.nsp, a.keys, a.inner)
    modules = os.path.join(a.dump, "modules")
    cfg, report = os.path.join(modules, "romfs.cfg"), os.path.join(modules, "romfs.unverified.txt")
    if a.cmd == "check":   # (apply's last step, on its own: apply --verify-later; blocks left unconfirmed do not fail it)
        check_result(patch, cfg, report, os.path.join(modules, APART) if a.apart else None)   # (VERIFY_PENDING is removed by who asked: build_game.DataCheck.confirm)
        return
    if a.cmd == "recover" and not a.dry_run:   # (an install made before blocks were looked for by their hash)
        bad = check_result(patch, cfg, report)
    elif a.cmd == "recover":
        bad = verify(patch, cfg)
        found = recover(patch, cfg, bad, dry_run=True)
        for b in bad:
            log(f"  block {b} ({b * patch.block:#x}): " + (f"found at {found[b][0]}+{found[b][1]:#x}" if b in found
                                                           else "not found"))
        bad = [b for b in bad if b not in found]
    else:
        bad = verify(patch, cfg)
        report_unverified(cfg, bad, patch.block, report)
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
