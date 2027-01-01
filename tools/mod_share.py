"""Movesets, replacement stages and standalone plugins. Local catalog, SHA-256 manifests and clean installs for hle_mod_share.c."""
from collections import deque
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import sys
import tempfile
import time
import unicodedata
import xml.etree.ElementTree as ET
import zlib

try:
    import tomllib
except ImportError:
    import tomli as tomllib


BLOCK = 1024
MAX_BYTES = 4 << 30
MAX_LIST = 8 << 20
NEVER = set(".exe .bat .cmd .com .scr .pif .msi .ps1 .psm1 .vbs .vbe .js .jse .wsf .wsh .hta .lnk .url .reg "
            ".dll .sys .cpl .jar .py .pyw .sh .inf .chm .so .dylib".split())
SLOT = re.compile(r"^fighter/([a-z0-9_]+)/.*?/c([0-9]{2,3})(?:/|$)", re.I)
RELEASE = re.compile(r"(?:^|[\s(_-])(?:release\s*)?(?:v(?:ersion)?[ ._-]*\d+|\d+\.\d+)(?:\.\d+)*\)?\s*$", re.I)
PLUGIN_PREFIX = "@plugin_"


def is_plugin_name(name):
    return (name.startswith(PLUGIN_PREFIX) and name.lower().endswith(".nro")
            and len(name) > len(PLUGIN_PREFIX) + 4 and "/" not in name and "\\" not in name)


def plugin_filename(name):
    return name[len(PLUGIN_PREFIX):]


def valid(path):
    """Paths are always relative to one mod. Apply Windows rules even on a different test host."""
    if len(path.encode()) > 400 or re.search(r'[\x00-\x1f\\:*?"<>|]', path):
        return False
    for part in path.split("/"):
        if not part or part[0] in ". " or part[-1] in ". ":
            return False
        if re.fullmatch(r"con|prn|aux|nul|(?:com|lpt)[0-9¹²³]", part.split(".")[0].rstrip(), re.I):
            return False
    return Path(path).suffix.lower() not in NEVER


def check_name(name):
    if not valid(name) or "/" in name or len(name.encode()) >= 100 or name == "--all" or name.lower().endswith(".hdr-old"):
        raise ValueError("invalid mod folder name")


def linked(path):
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def metadata_from_bytes(folder_name, raw):
    try:
        if raw is None or len(raw) > 256 << 10:
            raise ValueError
        info = tomllib.loads(raw.decode("utf-8-sig"), parse_float=str)
    except (UnicodeDecodeError, ValueError):
        info = {}
    name = info.get("display_name")
    if not isinstance(name, str) or not name.strip():
        name = folder_name
    name = RELEASE.sub("", name).strip(" -_") or name
    key = hashlib.sha256(unicodedata.normalize("NFC", name.casefold()).encode()).hexdigest()
    version = str(info.get("version", "")).strip()
    if len(version) >= 32 or not re.fullmatch(r"[A-Za-z0-9.+_-]+", version):
        version = ""
    return key, version


def metadata(folder):
    """A folder suffix helps identify a release, but never decides which release wins."""
    try:
        path = folder / "info.toml"
        if linked(path) or path.stat().st_size > 256 << 10:
            raise ValueError
        raw = path.read_bytes()
    except (OSError, ValueError):
        raw = None
    return metadata_from_bytes(folder.name, raw)


def walk(folder):
    def fail(error):
        raise error
    # The launcher can deliberately link an entire active moveset (mods.link).
    # Links *inside* it must never pull another folder into the transfer.
    for base, dirs, files in os.walk(folder, onerror=fail):
        base = Path(base)
        dirs[:] = [d for d in dirs if not d.startswith(".")]
        if any(linked(base / d) for d in dirs):
            raise ValueError("cannot share linked folders")
        yield base, files


def hash40(text):
    data = text.encode()
    return (len(data) << 32) | zlib.crc32(data)


def mounted(root):
    """One shareable unit must also be one independently replaceable mod folder.
    Never send a pack's sibling fighters or replace a whole pack on a single pick."""
    listed = root / "dump/skyline/mods.txt"
    if not listed.exists():
        return []
    lines = listed.read_text(encoding="utf-8-sig").splitlines()
    packs = {line.split("/", 1)[0] for line in lines if "/" in line}
    return [n for n in dict.fromkeys(lines) if n and not n.startswith(".") and "/" not in n and n not in packs]


def active(root):
    """Every folder of mods/ the game runs something of, a pack's too."""
    try:
        lines = (root / "dump/skyline/mods.txt").read_text(encoding="utf-8-sig").splitlines()
    except FileNotFoundError:
        return set()
    return {line.split("/", 1)[0] for line in lines if line}


def xmsbt_texts(raw):
    """label: text of a mod's message file. By its bytes, not by the encoding it names: mods' say "utf-16 be" in little
    endian files and the like, which no XML reader takes."""
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        text = raw.decode("utf-16", "replace")
    elif b"\0" in raw[:2]:
        text = raw.decode("utf-16-be" if raw[:1] == b"\0" else "utf-16-le", "replace")
    else:
        text = raw.decode("utf-8-sig", "replace")
    try:
        root = ET.fromstring(re.sub(r"^\s*<\?xml.*?\?>", "", text, count=1, flags=re.S))
        return {e.get("label", "").casefold(): e.findtext("text") or "" for e in root.iter("entry")}
    except (ET.ParseError, ValueError):
        return {}


def fighter_label_from_bytes(fighter, xmsbt_bytes):
    tables = [xmsbt_texts(raw) for raw in xmsbt_bytes if raw and len(raw) <= 512 << 10]
    for n in range(4):   # (0: the menus' name; 2 and 3 are in capitals)
        for table in tables:
            label = " ".join(table.get(f"nam_chr{n}_00_{fighter}", "").split())
            if label and len(label.encode()) < 64 and label.isprintable():
                return label.title() if n > 1 and label.isupper() else label
    return fighter.replace("_", " ").title()


def fighter_label(folder, fighter):
    """Use the mod's player-facing name, never a path or an entire message table."""
    blobs = []
    for name in ("msg_name+us_en.xmsbt", "msg_name.xmsbt"):
        path = folder / "ui/message" / name
        try:
            if not linked(path) and path.stat().st_size <= 512 << 10:
                blobs.append(path.read_bytes())
        except OSError:
            pass
    return fighter_label_from_bytes(fighter, blobs)


PORTRAIT = re.compile(r"ui/replace(?:_patch)?/chara/chara_([137])/chara_\1_([a-z0-9_]{1,60})_(\d{2,3})\.bntx", re.I)


def portrait_info(folder, portraits, slots):
    # Custom fighters use a stable UI id across repacks, even when the base
    # fighter, folder title, declared version or costume range has changed.
    ids = {fid for kind, fid, _, _ in portraits if kind == "7"} or {p[1] for p in portraits}
    if len(ids) != 1:
        return metadata(folder)[0], 0, "", ""
    fighter, = ids
    # chara_1 is the select card's own picture; chara_3 only for a mod without one.
    pics = sorted((kind, color, path) for kind, fid, color, path in portraits if fid == fighter and kind != "7")
    key = metadata(folder)[0] if any(base == fighter for base, _ in slots) else hashlib.sha256(
        ("portrait:" + fighter).encode()).hexdigest()
    return key, hash40("ui_chara_" + fighter), fighter_label(folder, fighter), pics[0][2] if pics else ""


STAGE_EXTRAS = ("config.json", "info.toml", "preview.png", "preview.jpg", "README.md")


def stage_slot(folder):
    """One independent stage replacement. Never offer a whole pack for a single stage."""
    slot = None
    for base, files in walk(folder):
        for file in files:
            if file.startswith("."):
                continue
            path = base / file
            rel = path.relative_to(folder).as_posix()
            if linked(path) or not valid(rel) or path.suffix.lower() in (".nro", ".nso"):
                return None
            if rel in STAGE_EXTRAS:
                continue
            match = re.fullmatch(r"stage/([a-z0-9_]{1,50})/.+", rel)
            if not match or slot and slot != match[1]:
                return None
            slot = match[1]
    cfg = folder / "config.json"
    if slot and cfg.is_file():
        if cfg.stat().st_size > MAX_LIST:
            return None
        if not stage_config_ok(slot, cfg.read_text(encoding="utf-8-sig")):
            return None
    return slot


def stage_config_ok(slot, text):
    """A stage's config.json may list new files of that stage, and nothing else."""
    data = json.loads(text)
    if not isinstance(data, dict) or data.keys() - {"new-dir-files"}:
        return False
    dirs = data.get("new-dir-files", {})
    return isinstance(dirs, dict) and all(
        isinstance(files, list) and all(isinstance(path, str) and valid(path) and path.startswith(f"stage/{slot}/")
                                        for path in [directory, *files])
        for directory, files in dirs.items())


def stage_key(slot):
    return hashlib.sha256(("stage:" + slot).encode()).hexdigest()


def fighter_rows(folder):
    name = folder.name
    slots = set()
    portraits = []
    for base, files in walk(folder):
        rel = base.relative_to(folder).as_posix()
        match = SLOT.search(rel)
        if files and match and int(match[2]) < 256:
            slots.add((match[1].lower(), int(match[2])))
        if base.name.lower() in ("chara_1", "chara_3", "chara_7"):
            for file in files:
                path = f"{rel}/{file}"
                p = PORTRAIT.fullmatch(path)
                if p and not linked(base / file):
                    portraits.append((p[1], p[2].lower(), int(p[3]), path))
    if slots:
        key, ui, label, portrait = portrait_info(folder, portraits, slots)
        tiles = sorted((color, path) for kind, fid, color, path in portraits
                       if kind == "7" and hash40("ui_chara_" + fid) == ui)
        icon = tiles[0][1] if tiles else ""
        yield f"M\t{name}\t{key}\t{ui:x}\t{label}\t{portrait}\t{icon}\n"
        for fighter, slot in sorted(slots):
            yield f"S\t{hash40('ui_chara_' + fighter):x}\t{hash40('fighter_kind_' + fighter):x}\t{slot}\n"


def folder_rows(folder):
    """What the catalog says of one folder, turned on or not."""
    if (folder / "stage").is_dir() and not (folder / "fighter").is_dir():
        slot = stage_slot(folder)
        if slot:
            yield f"M\t{folder.name}\t{stage_key(slot)}\tt\t{slot}\t\t\n"
        return
    yield from fighter_rows(folder)


def catalog(root, temporary=None):
    """Read slot and identity metadata independently of the background file comparison."""
    if temporary is not None:
        skey = session_key_bytes()
        for entry in sorted(temporary.iterdir(), key=lambda p: p.name):
            if not entry.name.startswith("b_") or linked(entry) or not entry.is_dir():
                continue
            meta_path = entry / "m.dat"
            try:
                if not meta_path.is_file() or linked(meta_path):
                    continue
                meta = json.loads(session_xor(skey, 0, meta_path.read_bytes()).decode("utf-8"))
                name = meta["name"]
                check_name(name)
                yield f"M\t{name}\t{meta['key']}\t{meta['ui']}\t{meta['label']}\t{meta['portrait']}\t{meta['icon']}\n"
                if meta.get("manifest_hash"):
                    # (without its size the other players' games take no pick of it)
                    yield f"H\t{meta['manifest_hash']}\t{meta.get('size', 0)}\t{meta.get('version', '')}\n"
                for chara_hex, kind_hex, slot in meta.get("slots", []):
                    yield f"S\t{chara_hex}\t{kind_hex}\t{slot}\n"
            except (OSError, ValueError, KeyError) as e:
                print(f"[share] skipped borrowed {entry.name}: {e}", file=sys.stderr)
        return
    stages = {}
    for name in mounted(root):
        if name.lower() in ("hdr", "hdr-assets", "hdr-stages", "hdr-motion") and (root / "dump/hdr/installed.json").exists():
            continue
        folder = root / "mods" / name
        try:
            check_name(name)
            if (folder / "stage").is_dir() and not (folder / "fighter").is_dir():
                slot = stage_slot(folder)
                if slot and not name.startswith(PLUGIN_PREFIX) and not plugin_set(name):
                    # Two overlays for one slot cannot be individually compared.
                    stages[slot] = name if slot not in stages else None
                continue
            yield from fighter_rows(folder)
        except (OSError, ValueError) as e:
            print(f"[share] skipped {name}: {e}", file=sys.stderr)
    for slot, name in stages.items():
        if name:
            yield f"M\t{name}\t{stage_key(slot)}\tt\t{slot}\t\t\n"
    if temporary is None:
        plugins_dir = root / "skyline/plugins"
        if plugins_dir.is_dir() and not linked(plugins_dir):
            for f in sorted(plugins_dir.iterdir(), key=lambda p: p.name.casefold()):
                try:
                    if not f.is_file() or linked(f) or not plugin_allowed(f.name):
                        continue
                    pname = PLUGIN_PREFIX + f.name
                    check_name(pname)
                    key = hashlib.sha256(("plugin:" + f.name.casefold()).encode()).hexdigest()
                    yield f"M\t{pname}\t{key}\t0\t{f.name}\t\t\n"
                except (OSError, ValueError) as e:
                    print(f"[share] skipped plugin {f.name}: {e}", file=sys.stderr)


def file_hash(path):
    digest = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            digest.update(chunk)
    return digest.digest()


# What the game never reads: the same mod with another note or preview beside it plays the same. Everything else counts.
NOTES = ("readme", "read me", "changelog", "credits", "license", "licence")
PICTURES = (".md", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".pdf", ".rtf", ".html", ".htm")


def cosmetic(low):
    """low: a file's path in the mod, ASCII lower case, as bytes or text. hle_mod_share.c has the same rule."""
    if isinstance(low, bytes):
        low = low.decode()
    if low.rsplit("/", 1)[-1] in ("thumbs.db", "desktop.ini"):
        return True
    if "/" in low:
        return False
    stem, dot, ext = low.rpartition(".")
    return (low == "info.toml" or dot + ext in PICTURES and bool(dot)
            or (not dot or ext == "txt") and low.startswith(NOTES))


def compare_hash(data):
    """What says that two copies are the same: every byte of every file the game can read, and where it is. Not the case
    of the paths' letters (neither Windows nor the game tells them apart), nor cosmetic files."""
    try:
        files = sorted((rel.encode().lower(), size, digest) for rel, size, digest in listed(data))
    except struct.error as e:
        raise ValueError("incomplete moveset manifest") from e
    total = hashlib.sha256(b"SSBUMOD1")
    for rel, size, digest in files:
        if not cosmetic(rel):
            total.update(struct.pack("<H", len(rel)) + rel + struct.pack("<Q", size) + digest)
    return total.hexdigest()


def align(size):
    return (size + BLOCK - 1) // BLOCK * BLOCK


if os.name == "nt":
    import ctypes
    from ctypes import wintypes
    _kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    _kernel.CreateFileW.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD,
                                    wintypes.DWORD, wintypes.HANDLE)
    _kernel.CreateFileW.restype = wintypes.HANDLE
    _kernel.GetFileInformationByHandleEx.argtypes = (wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD)
    _kernel.CloseHandle.argtypes = (wintypes.HANDLE,)

    def change_time(path, info):
        """NTFS' own time of the last change, which no program sets back as it can the modified date (ns, 0: none kept here)."""
        handle = _kernel.CreateFileW(str(path), 0x80, 7, None, 3, 0x02000000, None)   # FILE_READ_ATTRIBUTES, shared, OPEN_EXISTING
        if handle == wintypes.HANDLE(-1).value:
            return 0
        try:
            out = (ctypes.c_int64 * 5)()   # FILE_BASIC_INFO: created, read, written, changed, attributes
            if not _kernel.GetFileInformationByHandleEx(handle, 0, out, 40) or not out[3]:
                return 0
            return (out[3] - 116444736000000000) * 100
        finally:
            _kernel.CloseHandle(handle)
else:
    def change_time(path, info):
        return info.st_ctime_ns


def stamp(path):
    """A file with the same one as last time has the same bytes: its size, its date, its last change, which file it is."""
    info = path.stat()
    return [info.st_size, info.st_mtime_ns, change_time(path, info), info.st_ino]


def known_digest(was, now):
    """The SHA-256 kept for a file whose stamp is now this, or None: to be read."""
    return (was[4] if isinstance(was, list) and len(was) == 5 and was[:4] == now and isinstance(was[4], str)
            and re.fullmatch("[a-f0-9]{64}", was[4]) else None)


def settled(entry, now):
    """Not written a moment ago: it could be written again within the same tick of its times."""
    return now - max(entry[1], entry[2]) > 3 * 10**9


def load_hashes(root, name):
    """What each file of the mod hashed to last time, {path: [*stamp(file), SHA-256]}, and the file that says it."""
    path = root / "mods/.share-hashes" / (hashlib.sha256(name.encode()).hexdigest()[:24] + ".json")
    try:
        with path.open(encoding="utf-8") as f:
            known = json.load(f)
        return (known if isinstance(known, dict) else {}), path
    except (OSError, ValueError):
        return {}, path


def save_hashes(path, known):
    try:
        path.parent.mkdir(exist_ok=True)
        temp = path.with_suffix(f".{os.getpid()}")
        temp.write_text(json.dumps(known, separators=(",", ":")), encoding="utf-8")
        os.replace(temp, path)
    except OSError as e:   # (only slower next time)
        print(f"[share] {e}", file=sys.stderr)


def manifest(folder, known=None):
    """Little endian count, then path length, UTF-8 path, byte count and SHA-256. No folder name or timestamps.
    known (load_hashes): a file with the same stamp there is not read again; it is left with what is here now."""
    paths = []
    for base, files in walk(folder):
        for filename in files:
            path = base / filename
            rel = path.relative_to(folder).as_posix()
            if filename.startswith(".") or path.suffix.lower() in NEVER:
                continue
            if not valid(rel) or linked(path) or not path.is_file():
                raise ValueError(f"cannot share {rel}")
            paths.append(rel.encode())
    if not paths:
        raise ValueError("no files to share")
    paths.sort()
    old, found, size, length = known or {}, {}, 0, 4
    for rel in paths:
        now_at = stamp(folder / rel.decode())
        size += align(now_at[0])
        length += 42 + len(rel)
        if size > MAX_BYTES or length > MAX_LIST:
            raise ValueError("moveset too large")
        found[rel.decode()] = [*now_at, known_digest(old.get(rel.decode()), now_at)]
    if align(length) + size > MAX_BYTES:
        raise ValueError("moveset too large")
    read = [rel for rel, entry in found.items() if entry[4] is None]
    now = time.time_ns()
    with ThreadPoolExecutor(4) as pool:
        for rel, digest in zip(read, pool.map(lambda rel: file_hash(folder / rel), read)):
            found[rel][4] = digest.hex()
    out = bytearray(struct.pack("<I", len(paths)))
    for rel in paths:
        n, *_, digest = found[rel.decode()]
        out.extend(struct.pack("<H", len(rel)) + rel + struct.pack("<Q", n) + bytes.fromhex(digest))
    if known is not None:
        known.clear()
        known.update((rel, entry) for rel, entry in found.items() if settled(entry, now))
    return bytes(out)


def plugin_manifest(root, fname, known=None):
    path = root / "skyline/plugins" / fname
    if not plugin_allowed(fname) or linked(path) or not path.is_file():
        raise ValueError(f"cannot share plugin {fname}")
    now_at, now = stamp(path), time.time_ns()
    digest = known_digest((known or {}).get(fname), now_at) or file_hash(path).hex()
    entry = [*now_at, digest]
    if known is not None:
        known.clear()
        if settled(entry, now):
            known[fname] = entry
    rel = fname.encode()
    return struct.pack("<IH", 1, len(rel)) + rel + struct.pack("<Q32s", now_at[0], bytes.fromhex(digest))


def known_manifest(root, name):
    known, path = load_hashes(root, name)
    before = dict(known)
    data = plugin_manifest(root, plugin_filename(name), known) if is_plugin_name(name) else manifest(root / "mods" / name, known)
    if known != before:
        save_hashes(path, known)
    return data


def listed(data):
    """[(path, size, SHA-256)] of a manifest, checked."""
    count, = struct.unpack_from("<I", data)
    offset, seen, out = 4, set(), []
    for _ in range(count):
        length, = struct.unpack_from("<H", data, offset)
        offset += 2
        rel = data[offset:offset + length].decode()
        offset += length
        size, digest = struct.unpack_from("<Q32s", data, offset)
        offset += 40
        if not valid(rel) or rel.casefold() in seen:
            raise ValueError("invalid or duplicate moveset file")
        seen.add(rel.casefold())
        out.append((rel, size, digest))
    if not count or offset != len(data):
        raise ValueError("incomplete moveset manifest")
    return out


def entries(data, packed, total):
    """(path, where in the package, bytes there, size, SHA-256) of each file. packed: the package's list of bytes there."""
    files = listed(data)
    if len(packed) != 8 * len(files):
        raise ValueError("incomplete moveset list")
    at = align(len(data) + len(packed))
    for (rel, size, digest), (n,) in zip(files, struct.iter_unpack("<Q", packed)):
        if n > size or (size and not n) or at + n > total:
            raise ValueError("invalid moveset file")
        yield rel, at, n, size, digest
        at += align(n)
    if at != total:
        raise ValueError("incomplete moveset package")


PACK_CACHE_LIMIT = 512 << 20
PACK_CACHE_MIN = 16384


def trim_packages(cache, limit=PACK_CACHE_LIMIT):
    """Bound the shared compression cache, oldest used first. Races are cache misses."""
    try:
        if linked(cache):
            return
        files = []
        for path in cache.glob("*.deflate"):
            if re.fullmatch("[a-f0-9]{64}", path.stem):
                info = path.stat()
                files.append((info.st_mtime_ns, info.st_size, path))
        total = sum(size for _, size, _ in files)
        for _, size, path in sorted(files):
            if total <= limit:
                break
            path.unlink(missing_ok=True)
            total -= size
    except OSError:
        pass


def compressed(raw, digest, cache):
    # Read and hash the source even on a hit. Never send data merely because
    # size and mtime happened to match. Check cached streams with bounded output.
    if cache is None or not PACK_CACHE_MIN <= len(raw) <= PACK_CACHE_LIMIT:
        return zlib.compress(raw, 6)
    path = cache / (digest.hex() + ".deflate")
    try:
        if path.stat().st_size < len(raw) and not linked(path):
            body = path.read_bytes()
            decoder = zlib.decompressobj()
            if decoder.decompress(body, len(raw)+1) == raw and decoder.eof and not decoder.unused_data:
                os.utime(path, None)
                return body
    except (OSError, zlib.error):
        pass
    body = zlib.compress(raw, 6)
    if len(body) < len(raw):
        try:
            with tempfile.NamedTemporaryFile(dir=cache, delete=False) as f:
                temp = Path(f.name)
                f.write(body)
            os.replace(temp, path)
        except OSError:
            if "temp" in locals():
                try:
                    temp.unlink(missing_ok=True)
                except OSError:
                    pass
    return body


def package(folder, data, out, cache=None):
    """What goes over the network: the manifest, how many bytes each file takes, then the files, each compressed when that
    makes it smaller (a moveset to about a third) and starting on a block, so files the other player has can be left out."""
    files = listed(data)
    if cache is not None:
        try:
            cache.mkdir(parents=True, exist_ok=True)
            if linked(cache):
                cache = None
        except OSError:
            cache = None

    def pack(entry):
        rel, size, digest = entry
        raw = (folder / rel).read_bytes()
        if len(raw) != size or hashlib.sha256(raw).digest() != digest:
            raise ValueError(f"{rel} changed")
        small = compressed(raw, digest, cache)
        return small if len(small) < size else raw

    packed = []
    with out.open("wb") as f, ThreadPoolExecutor(max(2, min(8, (os.cpu_count() or 4) // 2))) as pool:
        f.seek(align(len(data) + 8 * len(files)))
        waiting, left = deque(), iter(files)
        while True:
            while len(waiting) < 16 and (entry := next(left, None)):
                waiting.append(pool.submit(pack, entry))
            if not waiting:
                break
            body = waiting.popleft().result()
            packed.append(len(body))
            f.write(body.ljust(align(len(body)), b"\0"))
        f.truncate()
        f.seek(0)
        f.write(data + struct.pack(f"<{len(packed)}Q", *packed))


def unpack(part, length, expected, stage, mine=None, require_fighter=True):
    """Check every file, including local copies and zero-length files, before touching the active folder.
    mine: the folder here and its manifest; a file that is the same there was not sent."""
    total = part.stat().st_size
    if not 4 <= length <= MAX_LIST or not length <= total <= MAX_BYTES:
        raise ValueError("invalid moveset size")
    folder, here = (mine[0], set(listed(mine[1]))) if mine else (None, ())
    with part.open("rb") as source:
        data = source.read(length)
        if compare_hash(data) != expected:
            raise ValueError("moveset manifest changed")
        fighter = False
        for rel, at, packed, size, digest in entries(data, source.read(8 * struct.unpack_from("<I", data)[0]), total):
            fighter |= SLOT.match(rel) is not None
            dest = stage / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            with dest.open("xb") as f:
                if (rel, size, digest) in here:
                    with (folder / rel).open("rb") as own:
                        shutil.copyfileobj(own, f, 1 << 20)
                else:
                    source.seek(at)
                    if packed < size:
                        inflate(source, packed, size, f, rel)
                    else:
                        copy(source, size, f)
            if file_hash(dest) != digest:
                raise ValueError(f"wrong contents for {rel}")
        if require_fighter and not fighter:
            raise ValueError("no fighter in the moveset")


def copy(source, left, f):
    while left:
        chunk = source.read(min(left, 1 << 20))
        if not chunk:
            raise ValueError("incomplete moveset file")
        f.write(chunk)
        left -= len(chunk)


def inflate(source, packed, size, f, rel):
    """Never more than the size the manifest gives, whatever the bytes say."""
    stream = zlib.decompressobj()
    data = b""
    try:
        while size and not stream.eof:
            if not data:
                data = source.read(min(packed, 1 << 20))
                packed -= len(data)
            out = stream.decompress(data, min(size, 1 << 20))
            if not out and not data and not packed:
                break
            data = stream.unconsumed_tail
            f.write(out)
            size -= len(out)
    except zlib.error as e:
        raise ValueError(f"wrong contents for {rel}") from e
    if size:
        raise ValueError(f"wrong contents for {rel}")


def plugin_set(name):
    return re.fullmatch(r"@plugins_[0-9a-f]{64}", name) is not None


def plugin_allowed(name):
    return (valid(name) and "/" not in name and name.casefold().endswith(".nro")
            and len(name.encode()) + len(PLUGIN_PREFIX) < 100)


def plugin_group_manifest(root, name):
    """Bits correspond to the sorted standalone plugin list in catalog()."""
    mask = int(name[9:], 16)
    folder = root / "skyline/plugins"
    if not mask or linked(folder):
        raise ValueError("invalid plugin selection")
    choices = sorted((f.name for f in folder.iterdir() if plugin_allowed(f.name)
                      and f.is_file() and not linked(f)), key=str.casefold)
    if mask >> len(choices):
        raise ValueError("plugin list changed")
    names = sorted(f for i, f in enumerate(choices) if mask & (1 << i))
    return struct.pack("<I", len(names)) + b"".join(plugin_manifest(root, f)[4:] for f in names)


def install_plugin(tree, scratch, name, length, expected, previous):
    """Verify the whole request before replacing files. Apply once, or restore all."""
    import mods
    import os_mods
    root = Path(tree.root)
    plugins = root / "skyline/plugins"
    plugins.mkdir(parents=True, exist_ok=True)
    if linked(plugins):
        raise ValueError("invalid plugins folder")
    group = plugin_set(name)
    with (scratch / "data.part").open("rb") as f:
        data = f.read(length)
    if compare_hash(data) != expected:
        raise ValueError("plugin manifest changed")
    names = [n for n, _, _ in listed(data)]
    if not all(plugin_allowed(n) for n in names) or len(names) > 256:
        raise ValueError("unexpected files in plugin package")
    if not group and names != [plugin_filename(name)]:
        raise ValueError("unexpected files in plugin package")
    if group and len(names) != bin(int(name[9:], 16)).count("1"):
        raise ValueError("wrong plugin count")
    old = []
    for n in names:
        dest = plugins / n
        if os.path.lexists(dest):
            if linked(dest) or not dest.is_file():
                raise ValueError("invalid plugin destination")
            old.append(n)
    for n, size, digest in listed(data):   # (what was the matter with each, for a report)
        own = plugin_manifest(root, n) if n in old else None
        yours = "none" if own is None else f"{own[-32:].hex()[:16]}, {struct.unpack_from('<Q', own, len(own) - 40)[0]} bytes"
        print(f"[share] plugin {n}: yours {yours}; theirs {digest.hex()[:16]}, {size} bytes", file=sys.stderr)
    mine = None
    if previous != "new":
        if group or not old:
            raise ValueError("previous plugin missing")
        current = plugin_manifest(root, names[0])
        if compare_hash(current) != previous:
            raise ValueError("your plugin changed during the transfer")
        mine = plugins, current
    with tempfile.TemporaryDirectory(dir=scratch) as temp:
        stage = Path(temp)
        unpack(scratch / "data.part", length, expected, stage, mine, require_fighter=False)
        if old:
            backups = Path(tree.mods) / ".share-backups"
            backups.mkdir(parents=True, exist_ok=True)
            if linked(backups):
                raise ValueError("invalid backup folder")
            backup = Path(tempfile.mkdtemp(dir=backups))
            for n in old:
                shutil.copy2(plugins / n, backup / n)
        changed = []
        try:
            for n in names:
                os.replace(stage / n, plugins / n)
                changed.append(n)
            mods.apply(tree, os_mods.log, require_plugins=True)
        except (Exception, SystemExit):
            for n in reversed(changed):
                if n in old:
                    os.replace(backup / n, plugins / n)
                else:
                    (plugins / n).unlink()
            if changed:
                mods.apply(tree, os_mods.log)
            raise


def turn_on(tree, name, state):
    import mods
    import os_mods
    try:
        os_mods.share_add(tree, name)
    except (Exception, SystemExit):
        tree.save(state)
        mods.apply(tree, os_mods.log)
        raise


def enable(tree, name):
    """The player's own copy, turned off until now and the same as the one picked: nothing is downloaded."""
    import mods
    check_name(name)
    state = tree.load()
    if name not in state["mods"]:
        raise ValueError("your copy is gone")
    if state.get("hdr_only") or name in mods.hdr_seen(tree):
        raise ValueError("cannot change HDR files")
    turn_on(tree, name, state)


def own_off(root, expected, key, name):
    """The turned-off copy the player has of a mod: ("same", its folder), ("differs", the folder of that name) or None."""
    on, found = active(root), []
    for folder in sorted((root / "mods").iterdir() if (root / "mods").is_dir() else (), key=lambda p: p.name):
        if folder.name.startswith(".") or folder.name.lower().endswith(".hdr-old") or folder.name in on or not folder.is_dir():
            continue
        try:
            check_name(folder.name)
            named = folder.name.lower() == name.lower()
            if named or any(row.split("\t")[2] == key for row in folder_rows(folder) if row.startswith("M\t")):
                found.append((named, folder.name, compare_hash(known_manifest(root, folder.name)) == expected))
        except (OSError, ValueError) as e:
            print(f"[share] {folder.name}: {e}", file=sys.stderr)
            if folder.name.lower() == name.lower():
                found.append((True, folder.name, False))
    for named, own, same in sorted(found, reverse=True):
        if same:
            return "same", own
    return next((("differs", own) for named, own, same in found if named), None)


def install(tree, scratch, name, length, expected, previous, version="", stage_id=None):
    if is_plugin_name(name) or plugin_set(name):
        if stage_id is not None:
            raise ValueError("a plugin cannot be installed as a stage")
        install_plugin(tree, scratch, name, length, expected, previous)
        return
    import mods
    import os_mods
    check_name(name)
    dest = Path(tree.mods) / name
    with tempfile.TemporaryDirectory(dir=scratch) as temp:
        stage = Path(temp) / "mod"
        stage.mkdir()
        old, mine = os.path.lexists(dest), None
        if old and not dest.is_dir():
            raise ValueError("cannot replace a file or a broken link")
        # "off": the player was told of their turned-off copy, which is not the same, and wants this one in its place.
        running = previous not in ("new", "off")
        twin = False
        if running:
            data = manifest(dest) if old and name in mounted(Path(tree.root)) else b""
            if not data or compare_hash(data) != previous:
                raise ValueError("your copy changed during the transfer")
            mine = dest, data
        elif old:
            # A disabled moveset is absent from the room catalog. Never replace a
            # folder the player did not agree to update. Reuse an identical copy.
            try:
                twin = name not in active(Path(tree.root)) and compare_hash(manifest(dest)) == expected
            except ValueError:   # (a folder that could not be shared as it is)
                pass
            if previous == "off" and not twin:
                try:
                    mine = dest, manifest(dest)   # (what is the same was not sent; each file is checked again)
                except ValueError:
                    pass
            if not twin and (previous != "off" or name in active(Path(tree.root))):
                raise ValueError("another folder already has this name and different files")
        unpack(scratch / "data.part", length, expected, stage, mine, require_fighter=stage_id is None)
        if stage_id is not None:
            slot = stage_slot(stage)
            if not slot or stage_key(slot) != stage_id:
                raise ValueError("files do not match the requested stage")
            if old and stage_slot(dest) != slot:
                raise ValueError("cannot replace an unrelated mod")
            for other in mounted(Path(tree.root)):
                if other != name and (Path(tree.mods) / other / "stage" / slot).is_dir():
                    raise ValueError("another active mod already changes this stage")
        if version and metadata(stage)[1] != version:
            raise ValueError("info.toml does not match the offered version")
        state = tree.load()
        if state.get("hdr_only") or (name.lower() in mods.HDR_FOLDERS and (Path(tree.root) / "dump/hdr/installed.json").exists()):
            raise ValueError("cannot replace HDR files")
        if twin:
            turn_on(tree, name, state)
            return
        backup = None
        if old:
            backups = Path(tree.mods) / ".share-backups"
            backups.mkdir(exist_ok=True)
            if linked(backups):
                raise ValueError("invalid backup folder")
            backup = Path(tempfile.mkdtemp(dir=backups)) / name
            # Rename the directory entry itself. For a launcher link this saves
            # the link and leaves the external project completely untouched.
            mods.move_folder(dest, backup)
        placed = False
        try:
            mods.move_folder(stage, dest)
            placed = True
            # A receipt for an earlier GameBanana download no longer describes the bytes here.
            current = tree.load()
            current["mods"][name] = {"enabled": True}
            tree.save(current)
            if running:
                # Replacing an active fighter does not require changing anyone else's switches.
                mods.apply(tree, os_mods.log, require_plugins=True)
            else:
                os_mods.share_add(tree, name)
        except (Exception, SystemExit):
            if placed:
                mods.move_folder(dest, stage)
            if backup:
                mods.move_folder(backup, dest)
            tree.save(state)
            mods.apply(tree, os_mods.log)
            raise
        if backup:
            print(f"[share] previous copy saved in {backup}", file=sys.stderr)


def background():
    """The game that asked goes first."""
    if os.name == "nt":
        import ctypes
        kernel = ctypes.WinDLL("kernel32")
        kernel.GetCurrentProcess.restype = ctypes.c_void_p
        kernel.SetPriorityClass.argtypes = ctypes.c_void_p, ctypes.c_uint32
        kernel.SetPriorityClass(kernel.GetCurrentProcess(), 0x4000)   # BELOW_NORMAL_PRIORITY_CLASS


def session_dir(root, session):
    pid = int(session.split("-")[0], 16)
    if not 0 < pid <= 0xffffffff:
        raise ValueError("invalid game process")
    return root / "dump/skyline/run" / str(pid) / "borrowed"


def session_key_bytes():
    raw = os.environ.get("SSBU_SESSION_KEY", "").strip()
    if len(raw) != 64:
        raise OSError("ephemeral session key unavailable")
    try:
        return bytes.fromhex(raw)
    except ValueError as e:
        raise OSError("invalid ephemeral session key") from e


def session_xor(key, offset, data):
    """4096-byte page-addressed SHA-256 keystream matching runtime/session_crypt.h."""
    if not data:
        return b""
    out = bytearray(data)
    n = len(out)
    i = 0
    while i < n:
        pos = offset + i
        page = pos >> 12
        in_page = pos & 0xFFF
        take = min(n - i, 4096 - in_page)
        pk = hashlib.sha256(key + struct.pack("<Q", page)).digest()
        # Repeat 32-byte page key across the slice and XOR in C via int.from_bytes
        shift = in_page & 31
        rot = pk[shift:] + pk[:shift]
        pad = (rot * ((take + 31) // 32))[:take]
        chunk = bytes(out[i:i + take])
        xored = (int.from_bytes(chunk, "little") ^ int.from_bytes(pad, "little")).to_bytes(take, "little")
        out[i:i + take] = xored
        i += take
    return bytes(out)


def borrow_dir(base, name, kind="b_"):
    """Opaque per-mod directory under borrowed/ so mod names never appear on disk. n_: for the next game, this one has another."""
    return Path(base) / (kind + hashlib.sha256(name.encode("utf-8")).hexdigest()[:16])


def borrow_file(mod_dir, rel):
    """Opaque per-file encrypted blob path matching runtime/session_crypt.h."""
    norm = rel.replace("\\", "/").lstrip("/").lower()
    return Path(mod_dir) / "d" / (hashlib.sha256(norm.encode("utf-8")).hexdigest()[:24] + ".dat")


def hide_path(path):
    if os.name == "nt":
        import ctypes
        attrs = stat.FILE_ATTRIBUTE_HIDDEN | stat.FILE_ATTRIBUTE_SYSTEM
        ctypes.windll.kernel32.SetFileAttributesW(str(path), attrs)


class _SessionStream:
    """Read-only wrapper that decrypts an encrypted transfer file on the fly in RAM."""

    def __init__(self, raw_file, key):
        self.f = raw_file
        self.key = key

    def seek(self, pos):
        return self.f.seek(pos)

    def read(self, n=-1):
        pos = self.f.tell()
        chunk = self.f.read(n)
        return session_xor(self.key, pos, chunk) if chunk else chunk


class _EncryptHashWriter:
    """Stream-verifies plaintext SHA-256 while writing only ephemeral ciphertext to disk."""

    def __init__(self, dest, key, capture_limit=0):
        self.f = dest.open("xb")
        self.key = key
        self.offset = 0
        self.hasher = hashlib.sha256()
        self.capture_limit = capture_limit
        self.buf = bytearray() if capture_limit else None

    def write(self, data):
        if not data:
            return 0
        self.hasher.update(data)
        if self.buf is not None:
            if len(self.buf) + len(data) <= self.capture_limit:
                self.buf.extend(data)
            else:
                self.buf = None
        enc = session_xor(self.key, self.offset, data)
        self.f.write(enc)
        self.offset += len(data)
        return len(data)

    def digest(self):
        return self.hasher.digest()

    def captured(self):
        return bytes(self.buf) if self.buf is not None else None

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.f.close()


def session_base(root, session):
    """Prepare a hidden per-process directory backed by ephemeral RAM-key encryption (no Windows EFS popup)."""
    import ctypes
    import subprocess
    if os.name != "nt":
        raise OSError("session sharing requires Windows")
    session_key_bytes()  # Fail closed if ephemeral key is missing
    base = session_dir(root, session)
    if linked(base.parent) or linked(base.parent.parent):
        raise ValueError("invalid game folder")
    if not base.exists():
        base.mkdir()
        try:
            attrs = stat.FILE_ATTRIBUTE_HIDDEN | stat.FILE_ATTRIBUTE_SYSTEM
            if not ctypes.windll.kernel32.SetFileAttributesW(str(base), attrs):
                raise OSError("could not hide session directory")
            # The game may be terminated without running any shutdown hooks.
            subprocess.Popen([sys.executable, str(Path(__file__).resolve()), "expire", session, str(root.resolve())],
                             cwd=Path(__file__).resolve().parent, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                             stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
        except Exception:
            shutil.rmtree(base)
            raise
    if linked(base):
        raise OSError("invalid session directory")
    return base


def session_start(root, session):
    part = session_base(root, session) / f"t_{session}.dat"
    with part.open("xb"):
        pass
    hide_path(part)


def expire(root, session):
    import ctypes
    base = session_dir(root, session)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = kernel.OpenProcess(0x100000, 0, int(base.parent.name))
    if handle:
        proc = ctypes.c_void_p(handle)
        result = kernel.WaitForSingleObject(proc, 0xffffffff)
        kernel.CloseHandle(proc)
        if result:
            return
    elif ctypes.get_last_error() != 87:
        return
    # Started again with these mods: the next game takes them first (adopt).
    until = time.monotonic() + 180
    while (base / HANDOFF).exists() and not (base / TAKEN).exists() and time.monotonic() < until:
        time.sleep(0.25)
    # Never follow a path replaced during play, or remove another process's session.
    for _ in range(8):
        try:
            if linked(base.parent) or linked(base):
                break
            shutil.rmtree(base)
            break
        except FileNotFoundError:
            break
        except OSError:
            time.sleep(0.25)
    restore_off(root, int(base.parent.name))


# ---- a session copy in the place of the player's own -------------------------------------------------------------------
# What a mod changes in a game that runs can't be taken back, so the game with the other player's copy is a new one
# (hle_swap.c). The one before writes what goes over (handoff); the new one takes it as it starts, turns the player's own
# copies off (adopt), and adds the session copies in its menus. Which copies are off for whom is in OFF_RECORD from before
# the first is, and they are turned on again once that game has ended: by its watcher (expire), or by the next start.
HANDOFF, TAKEN, OFF_RECORD = "handoff.json", "taken", ".share-session.json"


def process_born(pid):
    """When the process that has this number started; None: there is none."""
    if os.name != "nt":
        try:
            os.kill(pid, 0)
            return 0
        except ProcessLookupError:
            return None
        except OSError:
            return 0
    _kernel.OpenProcess.restype = wintypes.HANDLE
    handle = _kernel.OpenProcess(0x101000, False, pid)   # SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return None if ctypes.get_last_error() == 87 else 0
    try:
        times = (ctypes.c_uint64 * 4)()
        _kernel.GetProcessTimes.argtypes = (wintypes.HANDLE,) + (ctypes.c_void_p,) * 4
        _kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
        if _kernel.WaitForSingleObject(handle, 0) == 0:
            return None
        at = [ctypes.byref(times, 8 * i) for i in range(4)]
        return times[0] if _kernel.GetProcessTimes(handle, *at) else 0
    finally:
        _kernel.CloseHandle(handle)


@contextmanager
def session_lock(root):
    """One at a time: a game's watcher turning the mods on again, the next game's start."""
    with (root / "mods/.share-session.lock").open("a+b") as f:
        if os.name == "nt":
            import msvcrt
            until = time.monotonic() + 600
            while True:
                try:
                    f.seek(0)
                    msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
                    break
                except OSError:
                    if time.monotonic() > until:
                        raise
                    time.sleep(0.1)
        else:
            import fcntl
            fcntl.flock(f, fcntl.LOCK_EX)
        try:
            yield
        finally:
            if os.name == "nt":
                f.seek(0)
                msvcrt.locking(f.fileno(), msvcrt.LK_UNLCK, 1)


def read_off(root):
    try:
        record = json.loads((root / "mods" / OFF_RECORD).read_text(encoding="utf-8"))
        return {"pid": int(record["pid"]), "born": int(record["born"]), "names": [str(n) for n in record["names"]]}
    except FileNotFoundError:
        return None
    except (OSError, ValueError, KeyError, TypeError) as e:
        print(f"[share] {OFF_RECORD}: {e}", file=sys.stderr)
        return None


def write_json(path, data):
    temp = path.with_suffix(f".{os.getpid()}")
    with temp.open("w", encoding="utf-8") as f:
        json.dump(data, f)
        f.flush()
        os.fsync(f.fileno())
    os.replace(temp, path)


def switch(root, names, on):
    """These mods on or off, as far as they are still there, and everything made from the list again."""
    import mods
    import os_mods
    tree = mods.Tree(root)
    state = tree.load()
    names = [n for n in names if n in state["mods"] and bool(state["mods"][n].get("enabled")) != on]
    if names:
        for n in names:
            state["mods"][n]["enabled"] = on
        tree.save(state)
        mods.apply(tree, os_mods.log)
    return names


def restore_off(root, pid=None):
    """The player's own copies on again, once the game they were off for has ended (pid: only if it was this one)."""
    path = root / "mods" / OFF_RECORD
    if not path.exists():
        return
    with session_lock(root):
        record = read_off(root)
        if record is None:
            return
        if pid is not None and record["pid"] != pid:
            return
        born = process_born(record["pid"])
        if pid is None and born is not None and record["born"] in (born, 0):   # (that game is open)
            return
        names = switch(root, record["names"], True)
        path.unlink()
        if names:
            print("[share] on again, the session copies are gone: " + ", ".join(names), file=sys.stderr)


def session_meta(folder):
    return json.loads(session_xor(session_key_bytes(), 0, (folder / "m.dat").read_bytes()).decode("utf-8"))


def handoff(root, session, name="", own="", keep="1"):
    """What the next game takes over from this one. name: the session copy to put in the place of the player's own (a
    folder that runs, or an earlier session copy) and of whatever has the same costume. keep 0: name is installed now, its session
    copy stays behind."""
    import os_mods
    base = session_dir(root, session)
    if linked(base):
        raise ValueError("invalid session storage")
    record = read_off(root)
    off = list(record["names"]) if record and record["pid"] == int(base.parent.name) else []
    load = {}
    for folder in sorted(base.glob("b_*"), key=lambda p: p.stat().st_ctime_ns):
        if not linked(folder) and (folder / "m.dat").is_file():
            load[session_meta(folder)["name"]] = folder.name
    if name and keep == "0":
        load.pop(name, None)
        load.pop(own, None)
        off = [n for n in off if n != name]
    elif name:
        new = borrow_dir(base, name, "n_")
        replaced = new.is_dir()
        folder = new if replaced else borrow_dir(base, name)
        slots = {(m[1] or m[3], int(m[2] or m[4])) for rel in session_meta(folder)["files"] if (m := os_mods.SLOT.search(rel.lower()))}
        state = mods_state(root)
        more = [n for n, m in state.items() if m.get("enabled") and n not in off and
                (n in (name, own) or slots & os_mods.costume_slots(str(root / "mods" / n)))]
        if own in load:
            replaced = True
            del load[own]
        if not more and not replaced:
            raise ValueError("this moveset cannot be loaded for this session")
        off += more
        load.pop(name, None)
        load[name] = folder.name
    (base / TAKEN).unlink(missing_ok=True)
    write_json(base / HANDOFF, {"off": off, "load": list(load.values())})
    print(f"[share] for the next game: {len(load)} session copies, off for them: {', '.join(off) or 'none'}", file=sys.stderr)


def mods_state(root):
    import mods
    return mods.Tree(root).load()["mods"]


def adopt(root, session, old):
    """A game's start: what the one before handed over. The names of the session copies to add go to <base>/adopted."""
    before = root / "dump/skyline/run" / str(int(old)) / "borrowed"
    if linked(before.parent) or linked(before):
        raise ValueError("invalid session storage")
    plan = json.loads((before / HANDOFF).read_text(encoding="utf-8"))
    base = session_base(root, session)
    names = []
    for folder in plan["load"]:
        if not re.fullmatch("[bn]_[0-9a-f]{16}", folder) or linked(before / folder):
            raise ValueError("invalid session storage")
        names.append(session_meta(before / folder)["name"])
        # (the files never change: a second name for each, and the game before keeps its own until it ends)
        shutil.copytree(before / folder, borrow_dir(base, names[-1]), copy_function=link_or_copy)
        hide_path(borrow_dir(base, names[-1]))
    pid = int(base.parent.name)
    if plan["off"]:
        try:
            with session_lock(root):
                record = read_off(root)
                off = list(dict.fromkeys([*(record["names"] if record else []), *plan["off"]]))
                write_json(root / "mods" / OFF_RECORD, {"pid": pid, "born": process_born(pid) or 0, "names": off})
                switch(root, plan["off"], False)
        except (Exception, SystemExit):
            restore_off(root, pid)
            raise
    (base / "adopted").write_text("".join(n + "\n" for n in names), encoding="utf-8", newline="\n")
    (before / TAKEN).write_bytes(b"")


def link_or_copy(src, dest):
    try:
        os.link(src, dest)
    except OSError:
        shutil.copy2(src, dest)


def staged_slot(rels):
    """The one stage a session copy's files are for (stage_slot's rule), or None."""
    slots = {m[1] for rel in rels if (m := re.match(r"stage/([a-z0-9_]{1,50})/.", rel))}
    others = [rel for rel in rels if not rel.startswith("stage/") and rel not in STAGE_EXTRAS]
    if len(slots) != 1 or others or any(rel.lower().endswith((".nro", ".nso")) for rel in rels):
        return None
    return slots.pop()


def borrow(root, session, name, length, expected, previous, version, own=""):
    """Unpack a temporary moveset or stage directly into opaque, fully encrypted files with zero plaintext on disk.
    previous: "new", "borrowed" (this game has an earlier session copy), or the hash of the player's copy that runs, the folder
    own: what is the same there was not sent."""
    check_name(name)
    key = session_key_bytes()
    base = session_dir(root, session)
    part = base / f"t_{session}.dat"
    folder, here = None, ()
    if previous not in ("new", "borrowed"):
        check_name(own)
        folder = root / "mods" / own
        data = manifest(folder)
        if compare_hash(data) != previous:
            raise ValueError("your copy changed during the transfer")
        here = set(listed(data))
    if any(linked(p) for p in (base, part)):
        raise ValueError("invalid session storage")
    target = borrow_dir(base, name, "n_" if previous == "borrowed" else "b_")
    if os.path.lexists(target):
        if linked(target):
            raise ValueError("invalid session storage")
        shutil.rmtree(target)
    total = part.stat().st_size
    length = int(length)
    if not 4 <= length <= MAX_LIST or not length <= total <= MAX_BYTES:
        raise ValueError("invalid moveset size")
    with tempfile.TemporaryDirectory(dir=base) as temp:
        stage = Path(temp)
        data_dir = stage / "d"
        data_dir.mkdir()
        slots = set()
        portraits = []
        info_bytes = config = None
        xmsbt_map = {}
        all_rels = []
        fighter = False
        with part.open("rb") as raw_f:
            source = _SessionStream(raw_f, key)
            data = source.read(length)
            if compare_hash(data) != expected:
                raise ValueError("moveset manifest changed")
            packed_tbl = source.read(8 * struct.unpack_from("<I", data)[0])
            for rel, at, packed, size, digest in entries(data, packed_tbl, total):
                low = rel.lower()
                fighter |= SLOT.match(rel) is not None
                all_rels.append(rel)
                parent_rel = rel.rsplit("/", 1)[0] if "/" in rel else ""
                m = SLOT.search(parent_rel)
                if m and int(m[2]) < 256:
                    slots.add((m[1].lower(), int(m[2])))
                p = PORTRAIT.fullmatch(rel)
                if p:
                    portraits.append((p[1], p[2].lower(), int(p[3]), rel))
                cap = MAX_LIST if rel == "config.json" else 256 << 10 if low == "info.toml" else (512 << 10 if low in ("ui/message/msg_name+us_en.xmsbt", "ui/message/msg_name.xmsbt") else 0)
                dest = borrow_file(stage, rel)
                with _EncryptHashWriter(dest, key, capture_limit=cap) as out:
                    source.seek(at)
                    if (rel, size, digest) in here:
                        with (folder / rel).open("rb") as f:
                            copy(f, size, out)
                    elif packed < size:
                        inflate(source, packed, size, out, rel)
                    else:
                        copy(source, size, out)
                    if out.digest() != digest:
                        raise ValueError(f"wrong contents for {rel}")
                    if rel == "config.json":
                        config = out.captured() or b""
                    elif low == "info.toml":
                        info_bytes = out.captured()
                    elif low in ("ui/message/msg_name+us_en.xmsbt", "ui/message/msg_name.xmsbt"):
                        xmsbt_map[low] = out.captured()
        stage_id = None if fighter else staged_slot(all_rels)
        if not fighter and not stage_id:
            raise ValueError("no fighter in the moveset")
        if stage_id and config is not None and not stage_config_ok(stage_id, config.decode("utf-8-sig")):
            raise ValueError("invalid stage")
        meta_key, meta_ver = metadata_from_bytes(name, info_bytes)
        if version and meta_ver != version:
            raise ValueError("moveset version changed")
        ids = {fid for kind, fid, _, _ in portraits if kind == "7"} or {p[1] for p in portraits}
        if stage_id:
            item_key, ui, label, portrait, icon = stage_key(stage_id), None, stage_id, "", ""
        elif len(ids) == 1:
            fid, = ids
            pics = sorted((kind, color, path) for kind, f2, color, path in portraits if f2 == fid and kind != "7")
            item_key = meta_key if any(base_f == fid for base_f, _ in slots) else hashlib.sha256(("portrait:" + fid).encode()).hexdigest()
            ui = hash40("ui_chara_" + fid)
            label = fighter_label_from_bytes(fid, [xmsbt_map.get("ui/message/msg_name+us_en.xmsbt"), xmsbt_map.get("ui/message/msg_name.xmsbt")])
            portrait = pics[0][2] if pics else ""
            tiles = sorted((color, path) for kind, f2, color, path in portraits if kind == "7" and hash40("ui_chara_" + f2) == ui)
            icon = tiles[0][1] if tiles else ""
        else:
            item_key, ui, label, portrait, icon = meta_key, 0, "", "", ""
        meta = {
            "name": name,
            "key": item_key,
            "ui": "t" if ui is None else f"{ui:x}",   # (t: a stage, as in the catalog)
            "label": label,
            "portrait": portrait,
            "icon": icon,
            "manifest_hash": expected,
            "size": align(length) + sum(align(size) for _, size, _ in listed(data)),
            "version": meta_ver,
            "slots": [[f"{hash40('ui_chara_' + f):x}", f"{hash40('fighter_kind_' + f):x}", s] for f, s in sorted(slots)],
            "files": all_rels,
        }
        (stage / "m.dat").write_bytes(session_xor(key, 0, json.dumps(meta, separators=(",", ":")).encode("utf-8")))
        stage.rename(target)
        hide_path(target)
        hide_path(target / "d")
    part.unlink(missing_ok=True)


def main(root, action, session, *args):
    if not re.fullmatch(r"[0-9a-f-]+", session):
        raise ValueError("invalid share session")
    scratch = root / "mods/.incoming" / session
    if any(os.path.lexists(p) and linked(p) for p in (scratch.parent, scratch)):   # (a game that starts has none yet)
        raise ValueError("invalid incoming folder")
    if action == "session":
        session_start(root, session)
    elif action == "expire":
        expire(root, session)
    elif action == "discard":
        name, *kind = args
        check_name(name)
        kind, = kind or ["b_"]
        if kind not in ("b_", "n_"):
            raise ValueError("invalid session storage")
        folder = borrow_dir(session_dir(root, session), name, kind)
        if os.path.lexists(folder) and not linked(folder):
            shutil.rmtree(folder)
    elif action == "restore":
        restore_off(root)
    elif action == "adopt":
        adopt(root, session, *args)
    elif action == "have":
        found = own_off(root, *args)
        if found and found[0] == "differs":
            try:
                (scratch / "own").write_bytes(known_manifest(root, found[1]))
            except (OSError, ValueError):   # (one that can't be read whole: all of theirs is sent)
                pass
        (scratch / "have").write_text("\t".join(found) if found else "", encoding="utf-8")
    elif action in ("borrow", "install", "install-stage", "enable", "handoff"):
        try:
            if action == "borrow":
                borrow(root, session, *args)
            elif action == "handoff":
                handoff(root, session, *args)
            elif action == "enable":
                import mods
                enable(mods.Tree(root), *args)
            else:
                import mods
                stage_id = None
                if action == "install-stage":
                    *args, stage_id = args
                name, length, expected, previous, version = args
                install(mods.Tree(root), scratch, name, int(length), expected, previous, version, stage_id)
        except (Exception, SystemExit) as exc:
            # Surface the failed step in-game. Full path and traceback stay in the local log.
            if isinstance(exc, OSError):
                reason = exc.strerror or "file access failed"
            else:
                reason = str(exc).splitlines()[0] if str(exc) else "installer stopped"
            if scratch.is_dir():
                (scratch / "failure").write_text(reason[:180], encoding="utf-8")
            raise
    elif action == "catalog":
        result = "".join(catalog(root))
        if args == ("borrowed",):
            base = session_dir(root, session)
            if linked(base):
                raise ValueError("invalid session directory")
            result += "".join(catalog(root, base))
        (scratch / "catalog").write_text(result, encoding="utf-8")
    elif action == "index":
        # Private-room badges only: read ahead of any room, each one said as it is done. No file names or bytes leave this process.
        background()
        names = [row.split("\t")[1] for row in catalog(root) if row.startswith("M\t")]
        names.sort(key=lambda n: not is_plugin_name(n))
        with (scratch / "index").open("w", encoding="utf-8", newline="\n") as out:
            for name in names:
                try:
                    data = known_manifest(root, name)
                    size = align(len(data)) + sum(align(n) for _, n, _ in listed(data))
                    ver = "" if is_plugin_name(name) else metadata(root / "mods" / name)[1]
                    out.write(f"{compare_hash(data)}\t{size}\t{ver}\t{name}\n")
                except (OSError, ValueError) as e:
                    print(f"[share] cannot compare {name}: {e}", file=sys.stderr)
                    out.write(f"{'f' * 64}\t0\t\t{name}\n")
                out.flush()
    elif action in ("pack", "zip"):
        name, *expected = args
        check_name(name)
        is_plug = is_plugin_name(name) or plugin_set(name)
        if plugin_set(name):
            data = plugin_group_manifest(root, name)
        elif is_plug:
            if not (root / "skyline/plugins" / plugin_filename(name)).is_file():
                raise ValueError("not an active standalone plugin")
        elif name not in mounted(root):
            raise ValueError("not an active standalone moveset")
        if not plugin_set(name):
            data = known_manifest(root, name)
        if action == "zip":
            background()
            if [hashlib.sha256(data).hexdigest()] != expected:
                raise ValueError("your copy changed since it was picked")
            try:
                cache = root / "mods/.share-compressed"
                try:
                    src_dir = (root / "skyline/plugins") if is_plug else (root / "mods" / name)
                    package(src_dir, data, scratch / "package", cache)
                finally:
                    trim_packages(cache)
            except ValueError:   # (an edit that kept a file's size and date: read it all next time)
                load_hashes(root, name)[1].unlink(missing_ok=True)
                raise
        else:
            # Local prefix only: the version for this pick, not part of the wire manifest.
            version = b"" if is_plug else metadata(root / "mods" / name)[1].encode("ascii")
            (scratch / "manifest").write_bytes(struct.pack("<32s", version) + data)
    else:
        raise ValueError("invalid share action")


if __name__ == "__main__":
    # Isolated launcher Python does not add the script directory to sys.path.
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    main(Path(sys.argv[3]) if sys.argv[1] == "expire" else Path(__file__).resolve().parents[1], *sys.argv[1:])
