"""OpenSmash's icon as macOS wants it: an .icns with the exact pictures of media/opensmash.ico (the launchers' icon on every system)
and the same one at 512 pixels for Retina screens: opensmash_icon_512.png here, which is ssbu-recomp/media's with its outline drawn
again and its half-transparent pixels filled with the tile's black (macOS 26 and newer put an icon with half-transparent edges into
a grey frame). For the game's app (build_mac.py), Play SSBU (install_mac.py) and the launcher's app (tools/publish_avalonia.py).
Only the standard library is used."""
import os
import struct
import subprocess
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ICO = os.path.join(ROOT, "media", "opensmash.ico")
LARGE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "opensmash_icon_512.png")
PNG = b"\x89PNG\r\n\x1a\n"
# (name in the .iconset, pixels; no 1024: nothing here is that large)
ICONSET = (("icon_16x16", 16), ("icon_16x16@2x", 32), ("icon_32x32", 32), ("icon_32x32@2x", 64), ("icon_128x128", 128),
           ("icon_128x128@2x", 256), ("icon_256x256", 256), ("icon_256x256@2x", 512), ("icon_512x512", 512))


def ico_pictures(data):
    """{pixels: PNG} of an .ico file's square PNG pictures."""
    out = {}
    if len(data) < 6 or struct.unpack_from("<HH", data) != (0, 1):
        return out
    for i in range(struct.unpack_from("<H", data, 4)[0]):
        if 6 + 16 * (i + 1) > len(data):
            break
        w, h, length, offset = struct.unpack_from("<BB6xII", data, 6 + 16 * i)
        png = data[offset:offset + length]
        if w == h and png.startswith(PNG):
            out[w or 256] = png
    return out


def pictures(ico=ICO, large=LARGE):
    """{pixels: PNG} of the icon; the large one only where its file is."""
    with open(ico, "rb") as f:
        out = ico_pictures(f.read())
    if os.path.isfile(large):
        with open(large, "rb") as f:
            png = f.read()
        if png.startswith(PNG):
            out[struct.unpack_from(">I", png, 16)[0]] = png
    return out


def make(icns, of=None):
    """Writes the .icns. None, or why there is none (the app then has the system's plain icon)."""
    try:
        of = pictures() if of is None else of
        chosen = [(name, of[px]) for name, px in ICONSET if px in of]
        if not chosen:
            return f"no PNG pictures in {ICO}"
        os.makedirs(os.path.dirname(os.path.abspath(icns)), exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="opensmash-icon-") as tmp:
            folder = os.path.join(tmp, "opensmash.iconset")
            os.mkdir(folder)
            for name, png in chosen:
                with open(os.path.join(folder, name + ".png"), "wb") as f:
                    f.write(png)
            r = subprocess.run(["iconutil", "-c", "icns", folder, "-o", icns], capture_output=True, text=True)
        return (r.stdout + r.stderr).strip()[:1000] or "iconutil failed" if r.returncode else None
    except OSError as e:
        return str(e)
