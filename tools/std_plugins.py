#!/usr/bin/env python3
"""The standard Skyline plugins: the community plugins GameBanana's moveset and new-character mods
list as requirements, fetched from their official releases into <tree>/skyline/plugins, where
tools/skyline.py runs them as they are (recompiled like any plugin, before the mods' own) instead
of the copies mods bundle.

Usage:
  std_plugins.py list  [--tree <dir>]            each plugin: version, whether it is fetched, whether it runs here
  std_plugins.py fetch [--tree <dir>] [names...]  download (the ones that run here, or the named ones) and check them

They are downloaded, not shipped in OpenSmash: none of the GitHub ones declares a licence, and
GameBanana's pages don't allow re-uploads. Each download is checked against the SHA-256 recorded
here, so a changed release is noticed (update the entry after checking the new one runs)."""
import hashlib
import io
import json
import os
import sys
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)   # (port_plugin, imported in fetch: the embeddable Python keeps a script's folder off sys.path)

# name: (version, url, file in the zip (None: the url is the .nro), sha256 of the .nro, source, status here)
# status: "runs" (tools/skyline.py runs it; the CSK Collection ported to 13.0.5 first, PORTS), "native" (the runtime
# provides it: not fetched by default; lib_paramconfig: its main hangs here, and movesets link its code in anyway),
# "not yet" (doesn't run here yet: docs/PLUGINS-REPORT.md)
PLUGINS = {
    "libone_slot_eff.nro": ("13.0.5 build (2026-09)", "https://gamebanana.com/dl/1806494",
                            "one_slot_eff_13-0-5/atmosphere/contents/01006A800016E000/romfs/skyline/plugins/libone_slot_eff.nro",
                            "ee27ab9735b06b372ae4e6f8cd208bceb42ee488b02bdf3ff1b62b72fa9a0327",
                            "gamebanana.com/mods/549058 (One Slot Effects [Updated])", "runs"),
    "libthe_csk_collection.nro": ("6.0.1", "https://gamebanana.com/dl/1884395",
                                  "atmosphere/contents/01006A800016E000/romfs/skyline/plugins/libthe_csk_collection.nro",
                                  "6371338d0bf4cd13d2d139f080dcb8d243a5c5927ac85056de6d0d15a04fe68e",
                                  "gamebanana.com/mods/499008 (The CSK Collection)", "runs"),
    "libsmashline_plugin.nro": ("2.0.0", "https://github.com/HDR-Development/smashline/releases/download/v2.0.0/libsmashline_plugin.nro",
                                None, "d57a437000d13a85192b79941880b4e3b671d0e4a0291951d426f0f6773e6b92",
                                "github.com/HDR-Development/smashline", "runs"),
    "libparam_config.nro": ("6.5", "https://github.com/CSharpM7/lib_paramconfig/releases/download/6.5/libparam_config.nro",
                            None, "f014f3143ca8ff0b9b2dcbacdb07acc598c2a76cacd7f754097ea2a8f896889a",
                            "github.com/CSharpM7/lib_paramconfig", "native"),
    "libnro_hook.nro": ("0.4.0", "https://github.com/ultimate-research/nro-hook-plugin/releases/download/v0.4.0/libnro_hook.nro",
                        None, "ca7aec03aee49fea539dcb92569fea5bc5389f77377ba2a30e4d0b7ebd0255e6",
                        "github.com/ultimate-research/nro-hook-plugin", "runs"),
    "libarcropolis.nro": ("4.1.1", "https://github.com/Raytwo/ARCropolis/releases/download/v4.1.1/release.zip",
                          "atmosphere/contents/01006A800016E000/romfs/skyline/plugins/libarcropolis.nro",
                          "92171b2f4dbd7afe9361a55922f01de7f46ffae09f05185c1cea4ab79dba9a1c",
                          "github.com/Raytwo/ARCropolis (GPL-3.0)", "runs"),
}


# (0.6.2) A name a plugin's current release has and its older ones don't: a file without it is an older release, fetched
# again (outdated). Smashline 1.6 (a copy from before 0.6.0, or one a mod page's "install requirement" put in) lacks 2.0's
# exports: HDR's plugin then stopped the game ("plugin probe failed code 3", Discord 15/12, E2)
REQUIRED_MARKS = {"libsmashline_plugin.nro": b"smashline_replace_fighter_vtable"}


# the ones OpenSmash wrote before it kept a record (RECORD): the CSK Collection 6.0.1 as ported
WROTE_BEFORE = {"libthe_csk_collection.nro": ("7971c22ace50944e",)}
RECORD = ("dump", "skyline", "fetched_plugins.json")   # name: the SHA-256 of the file OpenSmash wrote


def record(tree):
    try:
        with open(os.path.join(tree, *RECORD), encoding="utf-8") as f:
            return dict(json.load(f))
    except (OSError, ValueError, TypeError):
        return {}


def note_fetched(tree, name, sha):
    path = os.path.join(tree, *RECORD)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path + ".tmp", "w", encoding="utf-8") as f:
        json.dump({**record(tree), name: sha}, f, indent=1)
    os.replace(path + ".tmp", path)


def players_own(tree, name):
    """Whether the plugin's file here is one the player put there (a newer or another build), not one OpenSmash fetched:
    it stays. A full build downloaded the pinned Smashline 2.0.0 over a player's newer one, and the movesets that need the
    newer one stopped the game. An older release than the pinned one (outdated) is no such file."""
    try:
        with open(os.path.join(folder(tree), name), "rb") as f:
            data = f.read()
    except OSError:
        return False
    sha = hashlib.sha256(data).hexdigest()
    if sha in (PLUGINS[name][3], record(tree).get(name)) or sha.startswith(WROTE_BEFORE.get(name, ("-",))):
        return False
    return REQUIRED_MARKS.get(name, b"") in data


def outdated(tree):
    """The standard plugins that run here whose file is an older release than the one pinned (REQUIRED_MARKS)."""
    out = []
    for name, mark in REQUIRED_MARKS.items():
        path = os.path.join(folder(tree), name)
        if name not in PLUGINS or PLUGINS[name][5] != "runs" or not os.path.isfile(path):
            continue
        try:
            with open(path, "rb") as f:
                if mark not in f.read():
                    out.append(name)
        except OSError:
            out.append(name)
    return out


# plugins built for an older game version: the address map that ports each to 13.0.5 (tools/ports/)
PORTS = {"libthe_csk_collection.nro": "the_csk_collection-6.0.1.txt"}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def folder(tree):
    return os.path.join(tree, "skyline", "plugins")


# ARCropolis' in-game menu, in its release beside the plugin: sd:/ultimate/arcropolis/resources, on the plugins' SD card here
MENU = "ultimate/arcropolis/resources/"
MENU_FILES = tuple(MENU + n for n in ("config.json", "ui/message/msg_menu.xmsbt") + tuple(
    f"ui/layout/menu/arcadia/{n}/layout.arc" for n in ("arcadia", "arcadia_top", "arcadia_config", "arcadia_loglevel",
                                                       "arcadia_workspace", "arcadia_changelog")))


def menu_path(tree, member):
    return os.path.join(tree, "dump", "skyline", "sd", *member.split("/"))


def menu_files_missing(tree):
    """ARCropolis' menu files that are gone (rc.5's reports, 26/12: a player's folder without them), while ARCropolis itself
    is there: fetching looks at the plugin alone, so they stayed away."""
    if not os.path.isfile(os.path.join(folder(tree), "libarcropolis.nro")):
        return []
    return [m for m in MENU_FILES if not os.path.isfile(menu_path(tree, m))]


def fetch_menu_files(tree, log=print):
    """The missing ones alone put back, from the release pinned here; the plugin (HDR's may be a newer one) and the files
    that are there stay as they are."""
    missing = menu_files_missing(tree)
    if not missing:
        return
    _version, url, member, sha, _source, _status = PLUGINS["libarcropolis.nro"]
    with zipfile.ZipFile(io.BytesIO(download(url, 20))) as z:
        if hashlib.sha256(z.read(member)).hexdigest() != sha:
            raise OSError("the download isn't the release checked here")
        for m in missing:
            write_menu_file(tree, m, z.read(m))
    log(f"ARCropolis' menu files: {len(missing)} put back")


def write_menu_file(tree, member, data):
    out = menu_path(tree, member)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    with open(out + ".tmp", "wb") as f:
        f.write(data)
    os.replace(out + ".tmp", out)


def download(url, timeout=120):
    import certs
    import https
    certs.use_system()
    req = urllib.request.Request(url, headers={"User-Agent": "OpenSmash"})
    with https.open_url(req, timeout) as r:
        return r.read()


def fetch(tree, name, log=print):
    version, url, member, sha, _source, _status = PLUGINS[name]
    data = raw = download(url)
    if member:
        with zipfile.ZipFile(io.BytesIO(raw)) as z:
            data = z.read(member)
    got = hashlib.sha256(data).hexdigest()
    if got != sha:
        raise SystemExit(f"{name}: the download isn't the release checked here ({got[:16]}..., expected {sha[:16]}...): left out")
    ported = ""
    if name in PORTS:   # (built for an older game version: its addresses moved to 13.0.5's, tools/port_plugin.py)
        import port_plugin
        table, _sha = port_plugin.load_map(os.path.join(HERE, "ports", PORTS[name]))
        data, done, missing = port_plugin.port(data, table)
        if missing:
            raise SystemExit(f"{name}: the port's addresses aren't all in it ({', '.join(hex(v) for v in missing)}): left out")
        ported = f", ported to 13.0.5 ({len(done)} addresses)"
    os.makedirs(folder(tree), exist_ok=True)
    with open(os.path.join(folder(tree), name), "wb") as f:
        f.write(data)
    note_fetched(tree, name, hashlib.sha256(data).hexdigest())
    if name == "libarcropolis.nro":   # (its in-game menu's files: sd:/ultimate/arcropolis/resources, without which it stops)
        with zipfile.ZipFile(io.BytesIO(raw)) as z:
            for m in z.namelist():
                if m.startswith(MENU) and not m.endswith("/"):
                    write_menu_file(tree, m, z.read(m))
    log(f"{name} {version}: fetched{ported}")


def main():
    tree = os.path.abspath(arg("--tree", ROOT))
    cmd = sys.argv[1] if len(sys.argv) > 1 else "list"
    if cmd == "list":
        for name, (version, _u, _m, _s, source, status) in PLUGINS.items():
            have = os.path.exists(os.path.join(folder(tree), name))
            print(f"{name:28} {version:24} {'fetched' if have else '-':8} {status:8} {source}")
    elif cmd == "fetch":
        named = [a for a in sys.argv[2:] if not a.startswith("--") and a != tree and a in PLUGINS]
        names = named or [n for n, p in PLUGINS.items() if p[5] == "runs"]
        for n in names:
            if not named and players_own(tree, n):
                print(f"{n}: your own copy stays")
                continue
            fetch(tree, n)
        for n in set(os.listdir(folder(tree)) if os.path.isdir(folder(tree)) else []) - set(names):
            if n in PLUGINS and not named and "--keep" not in sys.argv and not players_own(tree, n):   # (the set that runs: one no longer listed as running goes)
                os.remove(os.path.join(folder(tree), n))
    else:
        raise SystemExit(__doc__)


if __name__ == "__main__":
    main()
