"""Selected movesets only. Local catalog, SHA-256 file manifests and clean installs for hle_mod_share.c."""
import hashlib
import os
from pathlib import Path
import re
import stat
import struct
import sys
import tempfile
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


def metadata(folder):
    """A folder suffix helps identify a release, but never decides which release wins."""
    try:
        path = folder / "info.toml"
        if linked(path) or path.stat().st_size > 256 << 10:
            raise ValueError
        info = tomllib.loads(path.read_text(encoding="utf-8-sig"), parse_float=str)
    except (OSError, ValueError):
        info = {}
    name = info.get("display_name")
    if not isinstance(name, str) or not name.strip():
        name = folder.name
    name = RELEASE.sub("", name).strip(" -_") or name
    key = hashlib.sha256(unicodedata.normalize("NFC", name.casefold()).encode()).hexdigest()
    version = str(info.get("version", "")).strip()
    if len(version) >= 32 or not re.fullmatch(r"[A-Za-z0-9.+_-]+", version):
        version = ""
    return key, version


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


def fighter_label(folder, fighter):
    """Use the mod's player-facing name, never a path or an entire message table."""
    for name in ("msg_name+us_en.xmsbt", "msg_name.xmsbt"):
        path = folder / "ui/message" / name
        try:
            if linked(path) or path.stat().st_size > 512 << 10:
                continue
            for entry in ET.parse(path).iter("entry"):
                if entry.get("label", "").casefold() == f"nam_chr0_00_{fighter}":
                    label = " ".join((entry.findtext("text") or "").split())
                    if label and len(label.encode()) < 64 and label.isprintable():
                        return label
        except (OSError, ET.ParseError, ValueError):
            pass
    return fighter.replace("_", " ").title()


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


def catalog(root):
    """Only slot and identity metadata at boot. Read a moveset's bytes only when someone picks it."""
    for name in mounted(root):
        if name.lower() in ("hdr", "hdr-assets", "hdr-stages", "hdr-motion") and (root / "dump/hdr/installed.json").exists():
            continue
        folder = root / "mods" / name
        try:
            check_name(name)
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
                yield f"M\t{name}\t{key}\t{ui:x}\t{label}\t{portrait}\n"
                for fighter, slot in sorted(slots):
                    yield f"S\t{hash40('ui_chara_' + fighter):x}\t{hash40('fighter_kind_' + fighter):x}\t{slot}\n"
        except (OSError, ValueError) as e:
            print(f"[share] skipped {name}: {e}", file=sys.stderr)


def file_hash(path):
    digest = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            digest.update(chunk)
    return digest.digest()


def align(size):
    return (size + BLOCK - 1) // BLOCK * BLOCK


def manifest(folder):
    """Little endian count, then path length, UTF-8 path, byte count and SHA-256. No folder name or timestamps."""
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
    out = bytearray(struct.pack("<I", len(paths)))
    size = 0
    for rel in sorted(paths):
        path = folder / rel.decode()
        n = path.stat().st_size
        size += align(n)
        if size > MAX_BYTES or len(out) + 42 + len(rel) > MAX_LIST:
            raise ValueError("moveset too large")
        out.extend(struct.pack("<H", len(rel)) + rel + struct.pack("<Q", n) + file_hash(path))
    if align(len(out)) + size > MAX_BYTES:
        raise ValueError("moveset too large")
    return bytes(out)


def entries(data, total):
    at = align(len(data))
    count, = struct.unpack_from("<I", data)
    offset = 4
    seen = set()
    for _ in range(count):
        length, = struct.unpack_from("<H", data, offset)
        offset += 2
        rel = data[offset:offset + length].decode()
        offset += length
        size, digest = struct.unpack_from("<Q32s", data, offset)
        offset += 40
        if not valid(rel) or rel.casefold() in seen or at + size > total:
            raise ValueError("invalid or duplicate moveset file")
        seen.add(rel.casefold())
        yield rel, at, size, digest
        at += align(size)
    if not count or offset != len(data) or at != total:
        raise ValueError("incomplete moveset manifest")


def unpack(part, length, expected, stage):
    """Check every file, including local copies and zero-length files, before touching the active folder."""
    total = part.stat().st_size
    if not 4 <= length <= MAX_LIST or not length <= total <= MAX_BYTES:
        raise ValueError("invalid moveset size")
    with part.open("rb") as source:
        data = source.read(length)
        if hashlib.sha256(data).hexdigest() != expected:
            raise ValueError("moveset manifest changed")
        fighter = False
        for rel, at, size, digest in entries(data, total):
            fighter |= SLOT.match(rel) is not None
            source.seek(at)
            dest = stage / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            with dest.open("xb") as f:
                left = size
                while left:
                    chunk = source.read(min(left, 1 << 20))
                    if not chunk:
                        raise ValueError("incomplete moveset file")
                    f.write(chunk)
                    left -= len(chunk)
            if file_hash(dest) != digest:
                raise ValueError(f"wrong contents for {rel}")
        if not fighter:
            raise ValueError("no fighter in the moveset")


def install(tree, scratch, name, length, expected, previous, version=""):
    import mods
    import os_mods
    check_name(name)
    dest = Path(tree.mods) / name
    with tempfile.TemporaryDirectory(dir=scratch) as temp:
        stage = Path(temp) / "mod"
        stage.mkdir()
        unpack(scratch / "data.part", length, expected, stage)
        if version and metadata(stage)[1] != version:
            raise ValueError("info.toml does not match the offered version")
        old = os.path.lexists(dest)
        if old and not dest.is_dir():
            raise ValueError("cannot replace a file or a broken link")
        if previous != "new":
            if not old or name not in mounted(Path(tree.root)) or hashlib.sha256(manifest(dest)).hexdigest() != previous:
                raise ValueError("your copy changed during the transfer")
        elif old:
            raise ValueError("another folder already has this name")
        state = tree.load()
        if state.get("hdr_only") or (name.lower() in mods.HDR_FOLDERS and (Path(tree.root) / "dump/hdr/installed.json").exists()):
            raise ValueError("cannot replace HDR files")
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
            if old:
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


def main(root, action, session, *args):
    if not re.fullmatch(r"[0-9a-f-]+", session):
        raise ValueError("invalid share session")
    scratch = root / "mods/.incoming" / session
    if linked(scratch.parent) or linked(scratch):
        raise ValueError("invalid incoming folder")
    if action == "catalog":
        (scratch / "catalog").write_text("".join(catalog(root)), encoding="utf-8")
    elif action == "index":
        # Private-room badges only. No file names or bytes leave this process.
        with (scratch / "index").open("w", encoding="utf-8", newline="\n") as out:
            for row in catalog(root):
                if not row.startswith("M\t"):
                    continue
                name = row.split("\t")[1]
                try:
                    digest = hashlib.sha256(manifest(root / "mods" / name)).hexdigest()
                    out.write(f"{digest}\t{name}\n")
                except (OSError, ValueError) as e:
                    print(f"[share] cannot compare {name}: {e}", file=sys.stderr)
    elif action == "pack":
        name, = args
        check_name(name)
        if name not in mounted(root):
            raise ValueError("not an active standalone moveset")
        folder = root / "mods" / name
        data = manifest(folder)
        # Local prefix only: the version for this pick, not part of the wire manifest.
        version = metadata(folder)[1].encode("ascii")
        (scratch / "manifest").write_bytes(struct.pack("<32s", version) + data)
    elif action == "install":
        import mods
        name, length, expected, previous, version = args
        install(mods.Tree(root), scratch, name, int(length), expected, previous, version)
    else:
        raise ValueError("invalid share action")


if __name__ == "__main__":
    main(Path(__file__).resolve().parents[1], *sys.argv[1:])
