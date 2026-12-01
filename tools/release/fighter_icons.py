#!/usr/bin/env python3
"""The fighter icons of a release (v0.5.5 on): opensmash-fighter-icons.zip, one <key>/1.png per fighter (Max_Hamm's stock
icons as SSBU Arena serves them, 64 px PNG) and CREDITS.txt. The launchers draw their icons from it (OpenSmash.Core/
Fighters.cs) instead of asking ssbuarena.com for each one; no image is ever committed to this repository.

    python -I tools/release/fighter_icons.py fetch OUT.zip [--site https://www.ssbuarena.com]
        SSBU Arena's pack: <site>/fighters/pack.json names pack-<hash>.zip and its SHA-256; one download of each per
        release. The zip is checked (size, SHA-256, every entry) and written again as OUT.zip.
    python -I tools/release/fighter_icons.py repack IN.zip OUT.zip
        another copy (the previous release's asset, when the site cannot be reached), checked and written again.
    python -I tools/release/fighter_icons.py check ZIP
        the checks alone (prints the number of icons).

The zip written is the same bytes for the same icons (sorted entries, stored, fixed dates), so a release that did not
change its icons has the same SHA-256 as the one before. Standard library only.
"""
import argparse
import hashlib
import io
import json
import re
import sys
import urllib.request
import zipfile

NAME = "opensmash-fighter-icons.zip"
SITE = "https://www.ssbuarena.com"
ENTRY = re.compile(r"^([a-z0-9_]{1,32})/1\.png$")
PNG = b"\x89PNG\r\n\x1a\n"
MAX_ZIP = 16 << 20          # (the launcher's limits: OpenSmash.Core/Fighters.cs MaxPack, MaxIcon, MaxPackEntries)
MAX_ICON = 512 * 1024
MAX_ENTRIES = 512
MIN_ICONS = 80              # (the cast is 92 folders: far fewer means a broken pack, not a smaller cast)
CREDITS = (b"Fighter stock icons by Max_Hamm (reddit u/Max_Hamm),\n"
           b"https://www.reddit.com/r/smashbros/comments/1g8u7ug/i_made_200x200_pixel_versions_of_every_stock_icon/\n"
           b"as SSBU Arena serves them (https://www.ssbuarena.com, Credits page); shared by the artist with the community.\n")


def icons_of(data):
    """{key: png bytes} of a pack, or SystemExit with what is wrong. Entries other than <key>/1.png (CREDITS.txt) are
    skipped; an unsafe path, a <key>/1.png that is not a PNG or too big, too few icons: refused."""
    if len(data) > MAX_ZIP:
        raise SystemExit(f"the icon pack is {len(data)} bytes, more than {MAX_ZIP}")
    try:
        z = zipfile.ZipFile(io.BytesIO(data))
    except zipfile.BadZipFile as e:
        raise SystemExit(f"the icon pack is not a zip ({e})")
    with z:
        infos = z.infolist()
        if len(infos) > MAX_ENTRIES:
            raise SystemExit(f"the icon pack has {len(infos)} entries, more than {MAX_ENTRIES}")
        icons = {}
        for e in infos:
            name = e.filename
            if name.startswith(("/", "\\")) or ".." in name.replace("\\", "/").split("/"):
                raise SystemExit(f"{name}: an unsafe path in the icon pack")
            m = ENTRY.match(name)
            if not m:
                continue
            if e.file_size > MAX_ICON:
                raise SystemExit(f"{name}: {e.file_size} bytes, more than {MAX_ICON}")
            b = z.read(e)
            if not b.startswith(PNG) or len(b) > MAX_ICON:
                raise SystemExit(f"{name}: not a PNG")
            icons[m.group(1)] = b
    if len(icons) < MIN_ICONS:
        raise SystemExit(f"the icon pack has {len(icons)} icons, fewer than {MIN_ICONS}")
    return icons


def pack(icons):
    """The release's zip: CREDITS.txt and every <key>/1.png, sorted, stored, fixed dates (the same bytes for the same icons)."""
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w", zipfile.ZIP_STORED) as z:
        for name, data in [("CREDITS.txt", CREDITS)] + [(f"{k}/1.png", icons[k]) for k in sorted(icons)]:
            zi = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            zi.create_system = 0
            zi.external_attr = 0
            z.writestr(zi, data)
    return out.getvalue()


def _get(url, limit):
    rq = urllib.request.Request(url, headers={"User-Agent": "opensmash-release"})
    with urllib.request.urlopen(rq, timeout=60) as r:
        data = r.read(limit + 1)
    if len(data) > limit:
        raise SystemExit(f"{url}: more than {limit} bytes")
    return data


def fetch(site=SITE, get=_get):
    """SSBU Arena's pack as {key: png}: pack.json, then the zip it names, checked against its size and SHA-256."""
    site = site.rstrip("/")
    if not re.fullmatch(r"https://[A-Za-z0-9.-]+(:[0-9]{1,5})?|http://(localhost|127\.0\.0\.1):[0-9]{1,5}", site):
        raise SystemExit(f"--site: an https address (or http://localhost:<port> for tests), not {site!r}")
    info = json.loads(get(site + "/fighters/pack.json", 64 * 1024))
    file, sha, size = info.get("file"), str(info.get("sha256", "")).lower(), info.get("size")
    if info.get("version") != 1 or not isinstance(file, str) or not re.fullmatch(r"pack-[0-9a-f]{8,64}\.zip", file):
        raise SystemExit(f"pack.json: not a pack this tool knows ({info!r})")
    if not re.fullmatch(r"[0-9a-f]{64}", sha) or not isinstance(size, int) or not 0 < size <= MAX_ZIP:
        raise SystemExit("pack.json: no SHA-256 or size")
    data = get(f"{site}/fighters/{file}", MAX_ZIP)
    if len(data) != size or hashlib.sha256(data).hexdigest() != sha:
        raise SystemExit(f"{file}: does not match pack.json's size and SHA-256")
    return icons_of(data)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    f = sub.add_parser("fetch")
    f.add_argument("out")
    f.add_argument("--site", default=SITE)
    r = sub.add_parser("repack")
    r.add_argument("src")
    r.add_argument("out")
    c = sub.add_parser("check")
    c.add_argument("zip")
    a = ap.parse_args(argv)
    if a.cmd == "check":
        with open(a.zip, "rb") as h:
            print(len(icons_of(h.read())))
        return 0
    if a.cmd == "fetch":
        icons = fetch(a.site)
    else:
        with open(a.src, "rb") as h:
            icons = icons_of(h.read())
    data = pack(icons)
    icons_of(data)   # (what is written passes its own checks)
    with open(a.out, "wb") as h:
        h.write(data)
    print(f"{a.out}: {len(icons)} icons, {len(data)} bytes, sha256 {hashlib.sha256(data).hexdigest()}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
