#!/usr/bin/env python3
"""Read a .nup: the NX Package (https://github.com/a55uka/nup, its SPEC.md, format 1), one unencrypted file that
holds the game's ExeFS and RomFS as files, and can hold its updates and DLC next to it. Nothing in it is encrypted,
so it needs no keys (no prod.keys, no title.keys).

Usage:
  nup.py info  <file.nup>...                              what each package holds
  nup.py exefs <file.nup>... --out <dir>                  the program's ExeFS (see below)
  nup.py romfs-cfg <file.nup>... --out <romfs.cfg>        the game's data, read in place (see below)

What tools/build_game.py does with one (a .nup given as the game, or a .nup in the game folder; the update alone in
a second .nup, --update):
  step 4  the program's ExeFS into dump/exefs: the newest update's (13.0.5's), else the base's - the same choice as
          for NCAs (gamefiles.pick_program over the records `scan` makes)
  step 6  the game's data, with no copy: the runtime reads a RomFS image (runtime/hle_fs.c), and a .nup holds the
          RomFS as files, so the image is pieced together by a layer map (romfs.cfg "layered", as tools/update.py
          writes for an update): the image's header and tables in dump/modules/romfs_nup.head (written here, a few
          MB), and each file's bytes where they are in the .nup. A file the .nup keeps zstd-compressed (it does so
          only when that makes the file smaller) is unpacked once into dump/modules/romfs_nup.data instead. The
          update's files are laid over the base's, path by path (SPEC appendix A), and every file is checked
          against the SHA-256 the .nup lists for it
  step 7  the DLC the .nup holds (its add-on packages' title ids) into dump/modules/aoc.cfg
Like the game's files read in place (SSBU_DATA_IN_PLACE), the .nup must stay where it is: when it is gone the setup
asks for the game files again.
"""
import argparse
import hashlib
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # (nca, gamefiles: imported inside functions, under python -P too)

MAGIC = b"NUP\x01"
TOC_MAGIC = b"TOC\x01"
HEADER = 0x80
NO_DIR = 0xFFFFFFFF
KINDS = {0: "base", 1: "update", 2: "dlc", 3: "addon update", 4: "system"}   # (3 and 4: reserved by the format)
STANDALONE_UPDATE = 0x01   # a package's flag: an update in a .nup without its base
RAW, ZSTD = 0, 1
TLV_DISPLAY_VERSION, TLV_NAME = 0x0004, 0x0005
APP_ID = 0x01006A800016E000   # Super Smash Bros. Ultimate
CHUNK = 16 << 20
HEAD_FILE, DATA_FILE, LAYERS_FILE = "romfs_nup.head", "romfs_nup.data", "romfs_nup.layers"


class Error(Exception):
    """A .nup that can't be used; the message says why."""


def is_nup(path):
    """Whether a file is a .nup, by its first bytes (not its name)."""
    try:
        with open(path, "rb") as f:
            return f.read(4) == MAGIC
    except OSError:
        return False


def find(game, extra=()):
    """The .nup files to read for a game: `game` itself when it is one, else the .nup files in that folder and one
    level down (the game folder the setup windows ask for); then `extra` (a second .nup with the update). [] for a
    game without any (its NCAs, .nsp and .xci files are read as before)."""
    found = []
    if game and os.path.isfile(game):
        if is_nup(game):
            found.append(game)
    elif game and os.path.isdir(game):
        def visit(d, level):
            try:
                names = sorted(os.listdir(d))
            except OSError:
                return
            for n in names:
                p = os.path.join(d, n)
                if n.lower().endswith(".nup") and os.path.isfile(p) and is_nup(p):
                    found.append(p)
                elif os.path.isdir(p) and level < 1:
                    visit(p, level + 1)
        visit(game, 0)
    for p in extra:
        if not p:
            continue
        if not is_nup(p):
            raise Error(f"{p} is not a .nup package.")
        found.append(p)
    out = []
    for p in found:
        p = os.path.abspath(p)
        if os.path.normcase(p) not in {os.path.normcase(q) for q in out}:
            out.append(p)
    return out


def _zstd():
    """A function that unpacks one zstd frame piece by piece (Python 3.14's compression.zstd, else the zstandard
    package requirements.txt installs)."""
    try:
        from compression.zstd import ZstdDecompressor
        return ZstdDecompressor().decompress
    except ImportError:
        import zstandard
        return zstandard.ZstdDecompressor().decompressobj().decompress


class Package:
    def __init__(self, nup, index, raw):
        (self.title_id, self.root, self.exefs, self.romfs, self.version, self.kind, self.flags, _r, _r2,
         self.meta_offset, self.meta_size) = struct.unpack_from("<QIIIIBBHIQI", raw)
        self.nup, self.index = nup, index

    @property
    def kind_name(self):
        return KINDS.get(self.kind, f"kind {self.kind}")

    def meta(self):
        """{type: payload} of the package's metadata (SPEC 5); unknown types too."""
        out = {}
        if not self.meta_size:
            return out
        block = self.nup.read_at(self.meta_offset, self.meta_size)
        at = 0
        while at + 8 <= len(block):
            kind, _r, size = struct.unpack_from("<HHI", block, at)
            if at + 8 + size > len(block):
                break
            out.setdefault(kind, block[at + 8:at + 8 + size])
            at += 8 + size
        return out


class Nup:
    """One .nup, its table of contents checked (SPEC 6.1): the superblock, the table's SHA-256, every offset and
    size within the file. Files are read on demand, each checked against its SHA-256 when read whole."""

    def __init__(self, path):
        self.path = path
        self.f = open(path, "rb")
        try:
            self._read_toc()
        except BaseException:
            self.f.close()
            raise

    def close(self):
        self.f.close()

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def damaged(self, what):
        return Error(f"{self.path} is not a usable .nup ({what}). Make it again with the NUP tool, or copy it again "
                     "if it was cut short.")

    def read_at(self, off, size):
        self.f.seek(off)
        data = self.f.read(size)
        if len(data) != size:
            raise self.damaged(f"{size} bytes at {off} are not there")
        return data

    def _read_toc(self):
        size = os.fstat(self.f.fileno()).st_size
        head = self.f.read(HEADER)
        if len(head) < HEADER or head[:4] != MAGIC:
            raise Error(f"{self.path} is not a .nup package (format 1).")
        hsize, _hver, toc_off, toc_size = struct.unpack_from("<HHQQ", head, 4)
        toc_sha = head[0x18:0x38]
        blob_off, file_size, count, flags = struct.unpack_from("<QQII", head, 0x38)
        if file_size != size:
            raise self.damaged(f"it is {size} bytes, and should be {file_size}")
        if hsize < HEADER or toc_off != hsize or blob_off % 16 or blob_off < toc_off + toc_size or count < 1:
            raise self.damaged("its header")
        if flags:
            raise self.damaged(f"header flags {flags:#x} of a newer format")
        toc = self.read_at(toc_off, toc_size)
        if hashlib.sha256(toc).digest() != toc_sha:
            raise self.damaged("its table of contents does not match its SHA-256")
        magic, pcount, ndirs, nfiles, pool_off, pool_size, _r = struct.unpack_from("<4sIQQQQQ", toc, 0)
        need = 0x30 + pcount * 0x40 + ndirs * 0x18 + nfiles * 0x50
        if magic != TOC_MAGIC or pcount != count or len(toc) < need or pool_off < need or pool_off + pool_size > len(toc):
            raise self.damaged("its table of contents")
        pool = toc[pool_off:pool_off + pool_size]

        def name(off, ln):
            if off + ln > len(pool):
                raise self.damaged("a name out of its string pool")
            return pool[off:off + ln].decode("utf-8", "replace")

        at = 0x30
        self.packages = [Package(self, i, toc[at + i * 0x40:at + (i + 1) * 0x40]) for i in range(pcount)]
        at += pcount * 0x40
        self.dirs = []   # (name, first child slot, children)
        for _ in range(ndirs):
            off, ln, first, n, _r = struct.unpack_from("<IIIIQ", toc, at)
            self.dirs.append((name(off, ln), first, n))
            at += 0x18
        self.files = []   # (name, size, extent offset, extent size, sha256, codec)
        for _ in range(nfiles):
            off, ln, fsize, eoff, esize, sha, codec = struct.unpack_from("<IIQQQ32sB", toc, at)
            self.files.append((name(off, ln), fsize, eoff, esize, sha, codec))
            at += 0x50
        if (pool_off - at) % 4:
            raise self.damaged("its child table")
        self.children = struct.unpack_from(f"<{(pool_off - at) // 4}I", toc, at)
        for fname, fsize, eoff, esize, _sha, codec in self.files:
            if codec not in (RAW, ZSTD):
                raise self.damaged(f"{fname} is stored in a way this reader does not know (codec {codec})")
            if fsize and (eoff < blob_off or eoff + esize > size or (codec == RAW and esize != fsize)):
                raise self.damaged(f"{fname} lies outside the file")
        for dname, first, n in self.dirs:
            if first + n > len(self.children):
                raise self.damaged(f"folder {dname or '/'}")
        if any(c >= ndirs + nfiles for c in self.children):
            raise self.damaged("its child table")
        has_base = any(p.kind == 0 for p in self.packages)
        for p in self.packages:
            if p.root >= ndirs or any(d != NO_DIR and d >= ndirs for d in (p.exefs, p.romfs)):
                raise self.damaged(f"package {p.index}'s folders")
            if p.kind > 4 or p.flags & ~STANDALONE_UPDATE:
                raise self.damaged(f"package {p.index} is of a newer format")
            if p.meta_size and p.meta_offset + p.meta_size > size:
                raise self.damaged(f"package {p.index}'s metadata")
            if p.kind == 1 and not has_base and not p.flags & STANDALONE_UPDATE:
                raise self.damaged(f"package {p.index} is an update without the game and not marked as one")

    def walk(self, d, prefix=""):
        """(path, file index) of every file under folder `d`, paths with "/" (names are labels, never paths: one
        with a slash, or "." / "..", is refused - SPEC 6.1)."""
        _name, first, n = self.dirs[d]
        for node in self.children[first:first + n]:
            is_dir = node < len(self.dirs)
            child = self.dirs[node][0] if is_dir else self.files[node - len(self.dirs)][0]
            if not child or child in (".", "..") or "/" in child or "\\" in child or "\0" in child:
                raise self.damaged(f"a file named {child!r}")
            if is_dir:
                yield from self.walk(node, prefix + child + "/")
            else:
                yield prefix + child, node - len(self.dirs)

    def pieces(self, index):
        """The file's bytes, unpacked, piece by piece (CHUNK at most), checked against its size and SHA-256 at the
        end (an Error then)."""
        fname, size, eoff, esize, sha, codec = self.files[index]
        h, done = hashlib.sha256(), 0
        unpack = _zstd() if codec == ZSTD else None
        at = 0
        while at < (esize if size else 0):
            n = min(CHUNK, esize - at)
            piece = self.read_at(eoff + at, n)
            at += n
            if unpack:
                try:
                    piece = unpack(piece)
                except Exception as e:   # (zstandard's ZstdError, compression.zstd's ZstdError)
                    raise self.damaged(f"{fname} cannot be unpacked: {e}")
            done += len(piece)
            if done > size:
                raise self.damaged(f"{fname} unpacks to more than its {size} bytes")
            h.update(piece)
            if piece:
                yield piece
        if done != size or h.digest() != sha:
            raise self.damaged(f"{fname} does not match its SHA-256")

    def read(self, index):
        return b"".join(self.pieces(index))


# ---- records, as tools/gamefiles.py makes them for NCAs ------------------------------------------
def app_of(title_id):
    import gamefiles
    return gamefiles.app_of(title_id)


def data_arc_version(nup, pkg):
    """data.arc's version as the game shows it ("13.0.5"), read from the package's own RomFS where the .nup keeps
    data.arc unpacked; None when it can't be told that way."""
    if pkg.romfs == NO_DIR:
        return None
    for path, index in nup.walk(pkg.romfs):
        if path != "data.arc":
            continue
        _n, size, eoff, _esize, _sha, codec = nup.files[index]
        if codec != RAW or size < 0x38:
            return None
        try:
            import arc
            import game_version
            v = arc.data_version(lambda off, n: nup.read_at(eoff + off, n))
            return "" if v is None else game_version.version_text(v)
        except (SystemExit, ImportError, OSError, ValueError, struct.error, Error):
            return None
    return None


def record(nup, pkg):
    """A package as a gamefiles.scan record: a program (an ExeFS with main) or data, its kind, title id, version."""
    exefs = {path for path, _i in nup.walk(pkg.exefs)} if pkg.exefs != NO_DIR else set()
    kind = {0: "base", 1: "update", 2: "dlc"}.get(pkg.kind, "other")
    meta = pkg.meta()
    text = lambda t: meta[t].decode("utf-8", "replace").strip("\0").strip() if t in meta else None   # noqa: E731
    rec = {"path": nup.path, "name": f"package {pkg.index} ({pkg.kind_name})", "container": os.path.basename(nup.path),
           "type": "program" if "main" in exefs else "data", "title_id": f"{pkg.title_id:016X}",
           "app": f"{app_of(pkg.title_id):016X}", "kind": kind, "content_id": None, "size": None,
           "version": pkg.version, "display_version": text(TLV_DISPLAY_VERSION) if kind == "update" else None,
           "game": text(TLV_NAME), "romfs": "nup" if pkg.romfs != NO_DIR else None, "data_version": None,
           "nup_package": pkg.index}
    if rec["type"] == "program" and app_of(pkg.title_id) == APP_ID:
        rec["data_version"] = data_arc_version(nup, pkg)
    return rec


def scan(paths):
    """{"contents": [records], "unread": ["name: why"]} of the packages in these .nup files (gamefiles.scan's
    shape, so pick_program and summary read it as they read NCAs)."""
    contents, unread = [], []
    for p in paths:
        try:
            with Nup(p) as nup:
                contents += [record(nup, pkg) for pkg in nup.packages]
        except (Error, OSError) as e:
            unread.append(f"{os.path.basename(p)}: {e}")
    folder = os.path.dirname(paths[0]) if paths else ""
    return {"folder": os.path.abspath(folder), "contents": contents, "unread": unread, "nups": list(paths)}


# ---- step 4: the program --------------------------------------------------------------------------
def extract_exefs(program, out):
    """The program record's ExeFS files into the folder `out`; their names."""
    with Nup(program["path"]) as nup:
        pkg = nup.packages[program["nup_package"]]
        if pkg.exefs == NO_DIR:
            raise Error(f"{program['name']} in {program['container']} has no program (ExeFS).")
        os.makedirs(out, exist_ok=True)
        names = []
        for path, index in nup.walk(pkg.exefs):
            if "/" in path:
                continue
            with open(os.path.join(out, path), "wb") as f:
                for piece in nup.pieces(index):
                    f.write(piece)
            names.append(path)
        return names


# ---- step 6: the RomFS image, pieced together ------------------------------------------------------
def _romfs_hash(parent, name):
    h = parent ^ 123456789
    for c in name:
        h = ((h >> 5) | (h << 27)) & 0xFFFFFFFF
        h ^= c
    return h


def _buckets(n):
    if n < 3:
        return 3
    if n < 19:
        return n | 1
    while any(n % p == 0 for p in (2, 3, 5, 7, 11, 13, 17)):
        n += 1
    return n


def romfs_tables(sizes):
    """A RomFS image's header and tables for files {path: size}: (head bytes, data offset, {path: offset of its
    bytes from the data offset}). The layout the Switch's (and LibHac's, hactool's) RomFS has: folder and file
    entries with sibling links and hash tables; each file's bytes 16-byte aligned."""
    none = 0xFFFFFFFF
    dirs = {"": []}   # folder -> its sub folders
    files = {"": []}  # folder -> its files
    for path in sizes:
        parts = path.split("/")
        for i in range(1, len(parts)):
            d, parent = "/".join(parts[:i]), "/".join(parts[:i - 1])
            if d not in dirs:
                dirs[d], files[d] = [], []
                dirs[parent].append(d)
        files["/".join(parts[:-1])].append(path)
    order = [""]   # folders, breadth first, children by name (bytewise)
    for d in order:
        dirs[d].sort(key=lambda p: p.rsplit("/", 1)[-1].encode())
        files[d].sort(key=lambda p: p.rsplit("/", 1)[-1].encode())
        order += dirs[d]
    leaf = lambda p: p.rsplit("/", 1)[-1].encode() if p else b""   # noqa: E731
    pad4 = lambda n: (n + 3) & ~3   # noqa: E731
    doff, at = {}, 0
    for d in order:
        doff[d] = at
        at += 0x18 + pad4(len(leaf(d)))
    dir_meta_size = at
    foff, at = {}, 0
    file_order = [p for d in order for p in files[d]]
    for p in file_order:
        foff[p] = at
        at += 0x20 + pad4(len(leaf(p)))
    file_meta_size = at
    data, at = {}, 0
    for p in file_order:
        at = (at + 15) & ~15
        data[p] = at
        at += sizes[p]
    parent_of = lambda p: p.rsplit("/", 1)[0] if "/" in p else ""   # noqa: E731
    dh, fh = [none] * _buckets(len(order)), [none] * _buckets(len(file_order))
    dir_meta, file_meta = bytearray(dir_meta_size), bytearray(file_meta_size)
    for d in order:
        parent = doff[parent_of(d)] if d else 0
        sibs = dirs[parent_of(d)] if d else [d]
        k = sibs.index(d)
        sibling = doff[sibs[k + 1]] if k + 1 < len(sibs) else none
        child = doff[dirs[d][0]] if dirs[d] else none
        first = foff[files[d][0]] if files[d] else none
        b = _romfs_hash(parent, leaf(d)) % len(dh)
        struct.pack_into("<6I", dir_meta, doff[d], parent, sibling, child, first, dh[b], len(leaf(d)))
        dir_meta[doff[d] + 0x18:doff[d] + 0x18 + len(leaf(d))] = leaf(d)
        dh[b] = doff[d]
    for d in order:
        for k, p in enumerate(files[d]):
            sibling = foff[files[d][k + 1]] if k + 1 < len(files[d]) else none
            b = _romfs_hash(doff[d], leaf(p)) % len(fh)
            struct.pack_into("<IIQQII", file_meta, foff[p], doff[d], sibling, data[p], sizes[p], fh[b], len(leaf(p)))
            file_meta[foff[p] + 0x20:foff[p] + 0x20 + len(leaf(p))] = leaf(p)
            fh[b] = foff[p]
    dh_bytes, fh_bytes = struct.pack(f"<{len(dh)}I", *dh), struct.pack(f"<{len(fh)}I", *fh)
    dho = 0x50
    dmo = dho + len(dh_bytes)
    fho = dmo + len(dir_meta)
    fmo = fho + len(fh_bytes)
    data_off = (fmo + len(file_meta) + 15) & ~15
    header = struct.pack("<10Q", 0x50, dho, len(dh_bytes), dmo, len(dir_meta), fho, len(fh_bytes), fmo,
                         len(file_meta), data_off)
    head = header + dh_bytes + bytes(dir_meta) + fh_bytes + bytes(file_meta)
    return head + bytes(data_off - len(head)), data_off, data


def romfs_layers(nups, program):
    """The packages whose RomFS make the game's data, base first: the program's own package, and when that is an
    update, the base and the updates up to it under it (each file the newest package's)."""
    pkg_of = lambda n: next(p for p in n.packages if p.index == program["nup_package"])   # noqa: E731
    own = pkg_of(next(n for n in nups if os.path.normcase(n.path) == os.path.normcase(program["path"])))
    if own.kind != 1:
        return [(own.nup, own)]
    app = app_of(own.title_id)
    under = [p for n in nups for p in n.packages
             if app_of(p.title_id) == app and (p.kind == 0 or (p.kind == 1 and p.version < own.version))]
    under.sort(key=lambda p: (p.kind != 0, p.version))
    return [(p.nup, p) for p in under] + [(own.nup, own)]


def write_romfs_cfg(paths, program, cfg, log=print):
    """romfs.cfg (layered) for the program record's game data, read in place from the .nup files (see the top)."""
    from nca import LAYER_ZERO, write_layers
    modules = os.path.dirname(os.path.abspath(cfg))
    os.makedirs(modules, exist_ok=True)
    nups = [Nup(p) for p in paths]
    try:
        tree = {}   # path -> (Nup, file index)
        for nup, pkg in romfs_layers(nups, program):
            if pkg.romfs != NO_DIR:
                for path, index in nup.walk(pkg.romfs):
                    tree[path] = (nup, index)
        if "data.arc" not in tree:
            what = "the game's update without the game itself" if program["kind"] == "update" else "no game data"
            raise Error(f"{program['container']} holds {what} (no data.arc in its RomFS). Give a .nup with the game "
                        "and its 13.0.5 update in it, or the game's .nup and the update's .nup together.")
        sizes = {p: n.files[i][1] for p, (n, i) in tree.items()}
        head, data_off, places = romfs_tables(sizes)
        sources = [os.path.join(modules, HEAD_FILE)]
        packed = [p for p in sorted(tree, key=places.get) if sizes[p] and tree[p][0].files[tree[p][1]][5] == ZSTD]
        data_path = os.path.join(modules, DATA_FILE)
        if packed:
            sources.append(data_path)
        src_of = {}   # (the .nup files the image reads in place: those with a file kept unpacked in them)
        for nup in nups:
            if any(n is nup and sizes[p] and n.files[i][5] == RAW for p, (n, i) in tree.items()):
                src_of[id(nup)] = len(sources)
                sources.append(nup.path)
        if len(sources) > 7:   # (runtime/hle_fs.c reads 8; the mod manager adds one: tools/mods.py)
            raise Error("the game's data is spread over too many .nup files: give one .nup with the game and its update.")
        entries, end = [(0, 0, 0)], len(head)
        unpacked_at = {}
        if packed:
            log(f"  unpacking {len(packed)} compressed file{'s' if len(packed) != 1 else ''} of the game's data into "
                f"{DATA_FILE}")
            with open(data_path + ".partial", "wb") as out:
                for p in packed:
                    nup, index = tree[p]
                    unpacked_at[p] = out.tell()
                    for piece in nup.pieces(index):
                        out.write(piece)
            os.replace(data_path + ".partial", data_path)
        total = sum(sizes[p] for p in tree if p not in unpacked_at)
        checked = 0
        for p in sorted(tree, key=places.get):
            if not sizes[p]:
                continue
            at = data_off + places[p]
            if at > end:
                entries.append((end, LAYER_ZERO, 0))
            nup, index = tree[p]
            if p in unpacked_at:
                entries.append((at, 1, unpacked_at[p]))
            else:   # (read where it is: checked once here against its SHA-256)
                if sizes[p] > CHUNK:
                    log(f"  checking {p} in {os.path.basename(nup.path)} ({sizes[p] / 2**30:.1f} GB)")
                for piece in nup.pieces(index):
                    checked += len(piece)
                entries.append((at, src_of[id(nup)], nup.files[index][2]))
            end = at + sizes[p]
        log(f"  {len(tree)} files of the game's data, {checked / 2**30:.1f} GB read in place from "
            + ", ".join(os.path.basename(n.path) for n in nups if id(n) in src_of) + " and checked")
        with open(sources[0] + ".partial", "wb") as f:
            f.write(head)
        os.replace(sources[0] + ".partial", sources[0])
        layers = os.path.join(modules, LAYERS_FILE)
        write_layers(layers + ".partial", end, entries)
        os.replace(layers + ".partial", layers)
        if not packed and os.path.exists(data_path):
            os.remove(data_path)
        with open(cfg + ".partial", "w", encoding="utf-8", newline="\n") as f:
            f.write("layered\n" + layers + "\n" + "".join(s + "\n" for s in sources))
        os.replace(cfg + ".partial", cfg)
        return total
    finally:
        for nup in nups:
            nup.close()


# ---- step 7: the DLC -------------------------------------------------------------------------------
def write_aoc_cfg(contents, app, out, merge=False):
    """aoc.cfg (as tools/nca.py aoc-cfg writes it) for the add-on packages of `app` among scan records; with
    `merge`, the lines already there stay (the newest version of each wins). The number of add-on contents."""
    from nca import aoc_lines, aoc_version
    new = {}
    for c in contents:
        if c["kind"] != "dlc" or int(c["app"], 16) != app:
            continue
        title = int(c["title_id"], 16)
        index = title - (app + 0x1000)
        line = f"{index} {title:016X} v{c['version'] >> 16} (in {c['container']})\n"
        if index > 0 and (index not in new or aoc_version(new[index]) < aoc_version(line)):
            new[index] = line
    lines = aoc_lines(out) if merge else {}
    for index, line in new.items():
        if index not in lines or aoc_version(lines[index]) < aoc_version(line):
            lines[index] = line
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    with open(out + ".tmp", "w", newline="\n") as f:
        f.write(f"# add-on content of {app:016X}: <index> <title id> <version> (tools/nup.py, from the .nup)\n")
        f.writelines(line for _, line in sorted(lines.items()))
    os.replace(out + ".tmp", out)
    return len(new)


def main():
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    ap = argparse.ArgumentParser(description="Read a .nup (NX Package): no keys needed.")
    ap.add_argument("cmd", choices=["info", "exefs", "romfs-cfg"])
    ap.add_argument("nup", nargs="+")
    ap.add_argument("--out", help="exefs: the folder; romfs-cfg: the romfs.cfg to write")
    a = ap.parse_args()
    try:
        if a.cmd == "info":
            for p in a.nup:
                with Nup(p) as nup:
                    print(p)
                    for pkg in nup.packages:
                        rec = record(nup, pkg)
                        print(f"  {rec['name']}: {rec['type']} {rec['title_id']} v{pkg.version >> 16}"
                              + (f" {rec['display_version']}" if rec["display_version"] else "")
                              + (f", data.arc {rec['data_version']}" if rec["data_version"] else ""))
            return 0
        if not a.out:
            raise SystemExit(f"{a.cmd} needs --out")
        import gamefiles
        program = gamefiles.pick_program(scan(a.nup)["contents"])
        if a.cmd == "exefs":
            print("\n".join(extract_exefs(program, a.out)))
        else:
            write_romfs_cfg(a.nup, program, a.out)
            print(f"wrote {a.out}")
        return 0
    except (Error, OSError) as e:
        print(f"error: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
