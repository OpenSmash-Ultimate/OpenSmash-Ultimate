#!/usr/bin/env python3
"""HewDraw Remix (HDR, github.com/HDR-Development): the gameplay overhaul, from its official release,
as a switch the Mods app turns on and off - on, it is applied with the user's own mods.

Usage:
  hdr.py status   [--tree <dir>]     installed or not, on or off
  hdr.py download [--tree <dir>]     download the HDR release OpenSmash pins (tools/hdr_pin.json) and install it (turned off)
  hdr.py install <folder|zip> [--tree <dir>]   install it from a switch-package already downloaded
                                     (the zip, or a folder it was unpacked to: a newer prerelease, say)
  hdr.py on|off   [--tree <dir>]     turn it on or off (then apply, and build plugins if asked)
  hdr.py only on|off [--tree <dir>]  the launcher's HDR mode: ARCropolis' HDR workspace made active, or the one
                                     before it again
  hdr.py check    [--tree <dir>]     whether the installed HDR differs from the pinned one (no network)
  hdr.py update   [--tree <dir>]     install the pinned one (its delta package when it applies, else the whole package)
  hdr.py motion   [--tree <dir>]     write HDR's motion lists again (mods/hdr-motion: tools/hdr_motion.py), then apply
  hdr.py remove   [--tree <dir>]     delete it
  hdr.py quickplay on|off [--tree <dir>]  HDR's online pop-up's Smash starting Quickplay (tools/hdr_menu.py) on HDR's own
                                     lobby code in HDR mode (tools/hdr_queue.py: hdr1 NA, hdr2 EU, hdr3 SA), or as HDR made
                                     it and no code. On unless turned off.

The package is what a Switch's SD card takes. Of it: ultimate/mods/hdr, hdr-assets and hdr-stages go
in as mods (by those names: HDR reads its own folders), first in the order so the user's mods win
where both change a file; ultimate/stage-alts goes on the plugins' SD card (dump/skyline/sd); its stage
plugins (stage_config, stage_alts) are kept in dump/hdr/plugins and put among the standard plugins
(skyline/plugins) once it is installed. The package's ARCropolis, Smashline and nro_hook are left out unless newer
than the standard plugins' (std_plugins.py), and hdr-launcher (the console's updater) isn't used: left out.
HDR's motion_patch.yaml files (new moves, changed frame data) are applied to the game's motion lists when it is
turned on (tools/hdr_motion.py, into the mods folder hdr-motion, switched with HDR's): on the console its plugin
does that as the lists load, which doesn't happen here - without it Ridley's aerial down special, Dark Samus'
up special and HDR's other new moves T-posed.
HDR isn't shipped with OpenSmash: each user downloads it from HDR's releases.

HDR mode (the launcher's third mode, beside Play and Vanilla): HDR changes every fighter, and a moveset mod on top
of it can crash the game or, online, play a different match than the other players' games. So in this mode HDR's
folders are the only ones ARCropolis loads: once HDR is installed they are always among the folders it is shown
(mods.seen), and ARCropolis' workspace "HDR" holds them alone (tools/arc_workspace.py) - the console's way, its own
menu's ARCropolis > Workspaces. The launcher's HDR mode makes that workspace the active one, Play the one before it:
every mod's switch, and every plugin the game is built with, stays as it is, so the switch needs no apply and no
build (HDR's stage plugins are among the standard ones for good once it is installed; the moveset mods' plugins come
through ARCropolis, from the workspace's mods only). mods.json's "hdr_only" ({"workspace": true}) marks the mode.
The package's ARCropolis, Smashline and nro_hook replace OpenSmash's only when newer (newer_standard)."""
import argparse
from struct import error as struct_error
import hashlib
import json
import os
import re
import shutil
import ssl
import sys
import time
import urllib.error
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import hdr_motion  # noqa: E402
import hdr_queue  # noqa: E402
import mods  # noqa: E402
import patient  # noqa: E402
import std_plugins  # noqa: E402

# The HDR release OpenSmash installs: tools/hdr_pin.json (version, package url/size/sha256, optional delta packages).
# Pinned, not HDR's newest: online, two players' games match only with the same HDR, so every OpenSmash installs this
# one, and an update of HDR comes with an update of OpenSmash (the pin changed: check() says so, update() installs it).
PIN_FILE = os.path.join(HERE, "hdr_pin.json")


def load_pin(path=PIN_FILE):
    try:
        with open(path, encoding="utf-8") as f:
            pin = json.load(f)
        pkg = pin["package"]
        if not (pin.get("version") and pkg.get("url") and int(pkg.get("size") or 0) > 0 and len(pkg.get("sha256") or "") == 64):
            raise ValueError("version, package url, size and sha256 are needed")
        return pin
    except (OSError, ValueError, KeyError, TypeError) as e:
        raise Error(f"OpenSmash's HDR version file (tools/hdr_pin.json) isn't readable ({e}): update OpenSmash") from None


class Error(Exception):
    pass


try:
    PIN = load_pin()
except Error:   # (a broken pin file: download and check say so; status still works)
    PIN = {"version": "", "package": {"name": "switch-package.zip", "url": "", "size": 0, "sha256": ""}, "deltas": []}
VERSION = PIN["version"]
URL = PIN["package"]["url"]
SHA256 = PIN["package"]["sha256"]
SIZE = int(PIN["package"]["size"])            # (the download; installed it takes about 3.1 GB)
INSTALLED_SIZE = 3_300_000_000
MODS = ("hdr", "hdr-assets", "hdr-stages")
PLUGINS = ("libstage_config.nro", "libstage_alts.nro")
PLUGIN_DIR = "atmosphere/contents/01006A800016E000/romfs/skyline/plugins/"
SD = ("ultimate/stage-alts/",)   # (the package's paths that go on the plugins' SD card as they are)
# The plugins folder in the package: the console's layout, or that layout's sd-card copy without atmosphere/
# (what a user who unpacked it for a modded Switch has: skyline/plugins at the top)
PLUGIN_DIRS = (PLUGIN_DIR, "skyline/plugins/")
# HDR only: the community plugins (skyline/plugins) that still load - ARCropolis reads HDR's files, Smashline
# runs its fighters' code, nro_hook tells it of their modules - and HDR's stage plugins (PLUGINS)

# HDR's motion_patch.yaml files applied ahead of time (tools/hdr_motion.py): a mods folder written here, right
# after HDR's three in the order and on exactly when they are. Without it HDR's new moves T-pose
MOTION = hdr_motion.FOLDER


def folder(tree):
    return os.path.join(tree.root, "dump", "hdr")


def installed(tree):
    """The installed version (a local package's: its ui/hdr_version.txt), or None."""
    try:
        with open(os.path.join(folder(tree), "installed.json"), encoding="utf-8") as f:
            v = json.load(f).get("version")
    except (OSError, ValueError):
        return None
    return v if all(os.path.isdir(os.path.join(tree.mods, m)) for m in MODS) else None


def own_mods(tree):
    """HDR's mods in their order: its three, and the motion lists written for them once there."""
    return MODS + ((MOTION,) if os.path.isdir(os.path.join(tree.mods, MOTION)) else ())


def bake_motion(tree, log=print, force=False):
    """mods/hdr-motion written again if HDR's motion patches (or the costume folders beside them) changed
    since, or it's missing; switched like HDR's mods (and allowed in HDR only). Whether anything changed
    (an apply is then due); None if HDR isn't installed."""
    if not installed(tree):
        return None
    if not force and hdr_motion.current(tree, MODS):
        return False
    log("applying HDR's motion patches to the game's motion lists")
    try:
        hdr_motion.bake(tree, MODS, log)
    except hdr_motion.Error as e:
        raise Error(f"HDR's motion patches: {e}") from None
    state = tree.load()   # (picks the folder up, off - switched here)
    on = all(state["mods"].get(m, {}).get("enabled") for m in MODS)
    only = state.get("hdr_only")
    if isinstance(only, dict) and os.path.isdir(os.path.join(tree.mods, MOTION)):
        only["mods"] = list(dict.fromkeys(list(only.get("mods") or MODS) + [MOTION]))
    if MOTION in state["mods"]:
        state["mods"][MOTION]["enabled"] = on
        state["mods"][MOTION].setdefault("title", "HewDraw Remix (motion lists)")
    own = own_mods(tree)
    state["order"] = [m for m in own if m in state["mods"]] + [n for n in state["order"] if n not in own]
    tree.save(state)
    return True


QUICKPLAY_SETTING = ("dump", "hdr", "quickplay.txt")


def quickplay_wanted(tree):
    """On unless `hdr.py quickplay off` said otherwise (dump/hdr/quickplay.txt "off"). The official lobby matches
    Quickplay by build and lobby code, not by mods (netplay version 2, the default), so HDR's Quickplay comes with HDR's
    own lobby code: HDR mode sets it and takes it back (tools/hdr_queue.py; zigzagulouszagger's fix and convention)."""
    try:
        with open(os.path.join(tree.root, *QUICKPLAY_SETTING), encoding="utf-8") as f:
            return f.read().strip().lower() != "off"
    except OSError:
        return True


def protocol_enter(root, log=print):
    return hdr_queue.protocol_enter(root, log)


def protocol_leave(root, log=print):
    return hdr_queue.protocol_leave(root, log)


def quickplay(tree, log=print):
    """HDR's online pop-up's Smash starting Quickplay (tools/hdr_menu.py) when it is wanted (quickplay_wanted), at HDR
    mode, an install and an update (an update brings HDR's own file back). A file it doesn't know: left as HDR made it,
    and said."""
    if not quickplay_wanted(tree):
        return False
    import hdr_menu
    try:
        return hdr_menu.apply(tree.root, tree.mods, log)
    except (hdr_menu.Error, OSError, ValueError, struct_error) as e:
        log(f"HDR's online pop-up left as HDR made it (no Quickplay): {e}")
        return False





def status(tree):
    if os.path.isfile(journal_path(tree)) and not _job_running(tree):
        recover(tree)
    state = tree.load()
    have = installed(tree)
    return {"installed": have, "release": VERSION, "size": SIZE, "installed_size": INSTALLED_SIZE, "mods": list(MODS),
            "on": bool(have) and all(state["mods"].get(m, {}).get("enabled") for m in MODS),
            "only": bool(state.get("hdr_only")),
            "quickplay": quickplay_wanted(tree) and hdr_queue.state(tree.root)}   # (the card's line: tools/hdr_queue.py)


def ssl_context():
    try:
        import certifi   # (python.org's Python has no certificates of its own until it is told)
        return ssl.create_default_context(cafile=certifi.where())
    except ImportError:
        import certs
        certs.use_system()
        return ssl.create_default_context()


def download(tree, progress=None, log=print, pin=None):
    """Download the HDR release OpenSmash pins (tools/hdr_pin.json) from HDR's GitHub page, check its size and SHA-256,
    and install it, turned off. A download stopped half way carries on at the next try."""
    pin = load_pin() if pin is None else pin
    info = pin["package"]
    os.makedirs(folder(tree), exist_ok=True)
    recover(tree, log)
    target = os.path.join(folder(tree), "switch-package-" + re.sub(r"[^\w.-]", "_", pin["version"]) + ".zip")
    have = os.path.getsize(target) if os.path.exists(target) else 0
    free = shutil.disk_usage(folder(tree)).free
    if free < info["size"] - have + INSTALLED_SIZE + (1 << 30):
        raise Error(f"not enough disk space for HDR: it needs about {(info['size'] - have + INSTALLED_SIZE) / (1 << 30):.1f} GB, "
                    f"{free / (1 << 30):.1f} GB is free")
    log(f"downloading HewDraw Remix {pin['version']} from HDR's releases on GitHub ({info['size'] / (1 << 30):.1f} GB)")
    fetch_asset(info, target, progress, log)
    log("unpacking")
    stage = unpack(tree, target, (lambda f: progress(f, 1)) if progress else None)
    place(tree, stage, {"version": pin["version"], "sha256": info["sha256"], "pin": info["sha256"], "page": pin.get("page"),
                        "when": time.strftime("%Y-%m-%d %H:%M")}, log)
    os.remove(target)
    log(f"HewDraw Remix {pin['version']} installed")
    return status(tree)


def wanted(name):
    """A package file OpenSmash takes: HDR's three mods, the stage-alts list, its two stage plugins."""
    return (any(name.startswith(f"ultimate/mods/{m}/") for m in MODS) or name.startswith(SD)
            or any(name == d + p for d in PLUGIN_DIRS for p in PLUGINS + tuple(std_plugins.PLUGINS)))


def unpack(tree, package, progress=None):
    """The package's files OpenSmash takes, into dump/hdr/new (returned)."""
    stage = os.path.join(folder(tree), "new")
    shutil.rmtree(stage, ignore_errors=True)
    with zipfile.ZipFile(package) as z:
        names = [i for i in z.infolist() if not i.is_dir() and wanted(i.filename)]
        total = sum(i.file_size for i in names) or 1
        done = 0
        for i in names:
            if ".." in i.filename.split("/") or i.filename.startswith("/"):
                continue
            z.extract(i, stage)
            done += i.file_size
            if progress:
                progress(0.9 + 0.1 * done / total)
    return stage


def install(tree, source, log=print):
    """HDR from a switch-package already downloaded: its zip, or the folder it was unpacked to (ultimate/
    and skyline/ or atmosphere/ at its top, or one folder down). Copied (the folder stays as it is)."""
    source = os.path.abspath(source)
    if os.path.isfile(source):
        if not zipfile.is_zipfile(source):
            raise Error(f"{source} isn't a zip: pick HDR's switch-package.zip or the folder it was unpacked to")
        log(f"unpacking {os.path.basename(source)}")
        stage = unpack(tree, source)
    else:
        top = source
        if not os.path.isdir(os.path.join(top, "ultimate", "mods", "hdr")):   # (one folder down: switch-package/...)
            inner = [os.path.join(source, n) for n in sorted(os.listdir(source)) if os.path.isdir(os.path.join(source, n, "ultimate", "mods", "hdr"))] \
                if os.path.isdir(source) else []
            if not inner:
                raise Error(f"no HDR in {source}: it needs ultimate/mods/hdr, hdr-assets and hdr-stages (HDR's switch-package, unpacked)")
            top = inner[0]
        log(f"copying HDR from {top}")
        stage = os.path.join(folder(tree), "new")
        shutil.rmtree(stage, ignore_errors=True)
        for dp, dirs, files in os.walk(top):
            for n in files:
                rel = os.path.relpath(os.path.join(dp, n), top).replace(os.sep, "/")
                if wanted(rel):
                    dest = os.path.join(stage, *rel.split("/"))
                    os.makedirs(os.path.dirname(dest), exist_ok=True)
                    shutil.copy2(os.path.join(dp, n), dest)
    version = ""
    try:
        with open(os.path.join(stage, "ultimate", "mods", "hdr", "ui", "hdr_version.txt"), encoding="utf-8-sig") as f:
            version = f.read().strip()
    except OSError:
        pass
    place(tree, stage, {"version": version or "local", "source": source, "when": time.strftime("%Y-%m-%d %H:%M")}, log)
    log(f"HewDraw Remix {version or '(no version file)'} installed")
    return status(tree)


# Replacing HDR's folders (place) is never left half done (13/12: a Cancel during the old rmtree-then-move left
# mods/hdr and hdr-assets gone with installed.json still there). The package is unpacked and checked in dump/hdr/new
# first; then each folder is swapped by renames (the one there to "<name>.hdr-old", the new one in its place) with a
# journal, dump/hdr/replace.json, written before the first rename. A process stopped during the swap (killed, a crash)
# is put right by recover() before any other HDR job and by status(): the folders before it back ("swap"), or, once
# every new folder is in, the rest done ("finish"). The launcher's Cancel waits while the journal is there.
JOURNAL = "replace.json"
OLD = ".hdr-old"


def journal_path(tree):
    return os.path.join(folder(tree), JOURNAL)


def _pid_alive(pid):
    """Whether a process with this id runs (Windows: OpenProcess and its exit code; elsewhere signal 0)."""
    if not isinstance(pid, int) or pid <= 0:
        return False
    if pid == os.getpid():
        return True
    if os.name == "nt":
        import ctypes
        k = ctypes.windll.kernel32
        h = k.OpenProcess(0x1000, False, pid)   # (PROCESS_QUERY_LIMITED_INFORMATION)
        if not h:
            return False
        try:
            code = ctypes.c_ulong()
            return bool(k.GetExitCodeProcess(h, ctypes.byref(code))) and code.value == 259   # (STILL_ACTIVE)
        finally:
            k.CloseHandle(h)
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    return True


def _job_running(tree):
    """The journal's process (the one replacing HDR's folders) still runs: this one, or another (the launcher's job
    while the MODS page reads the status): then nothing is undone under it."""
    try:
        with open(journal_path(tree), encoding="utf-8") as f:
            return _pid_alive(json.load(f).get("pid"))
    except (OSError, ValueError, AttributeError):
        return False


def _write_journal(tree, data):
    data["pid"] = os.getpid()
    tmp = journal_path(tree) + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=1)
    os.replace(tmp, journal_path(tree))


def _rename(src, dst, tries=10):
    """A folder renamed (same drive: one step); an antivirus or indexer holding a file a moment is waited for."""
    for attempt in range(tries):
        try:
            os.replace(src, dst) if os.path.isfile(src) else os.rename(src, dst)
            return
        except PermissionError:
            if attempt == tries - 1:
                raise
            time.sleep(0.3 * (attempt + 1))


def _swap_items(tree, stage):
    """(the new folder in stage, where it goes) for every folder place() swaps; an Error when the package lacks one."""
    items = []
    for m in MODS:
        src = os.path.join(stage, "ultimate", "mods", m)
        if not os.path.isdir(src):
            raise Error(f"HDR's package has no {m} folder: not the layout OpenSmash knows")
        items.append((src, os.path.join(tree.mods, m)))
    sd = os.path.join(tree.root, "dump", "skyline", "sd")
    for p in SD:
        src = os.path.join(stage, *p.strip("/").split("/"))
        if not os.path.isdir(src):
            raise Error(f"HDR's package has no {p}: not the layout OpenSmash knows")
        items.append((src, os.path.join(sd, *p.strip("/").split("/"))))
    found = next((os.path.join(stage, *d.strip("/").split("/")) for d in PLUGIN_DIRS
                  if all(os.path.isfile(os.path.join(stage, *d.strip("/").split("/"), p)) for p in PLUGINS)), None)
    if not found:
        raise Error("HDR's package has no " + " or ".join(PLUGINS) + ": not the layout OpenSmash knows")
    items.append((found, os.path.join(folder(tree), "plugins")))
    return items


def place(tree, stage, record, log=print):
    """dump/hdr/new's files where they go (a version there already: replaced), and installed.json. Checked whole
    first, then swapped folder by folder with a journal (see JOURNAL): stopped at any point, recover() gives either
    the HDR from before or the new one, never half of each."""
    recover(tree, log)
    was_on = status(tree)["on"]
    items = _swap_items(tree, stage)
    journal = {"phase": "swap", "record": record, "was_on": was_on, "stage": stage,
               "items": [{"src": src, "dst": dst, "had": os.path.exists(dst)} for src, dst in items]}
    for it in journal["items"]:   # (an old copy of an earlier stop that recover() did not see: gone)
        shutil.rmtree(it["dst"] + OLD, ignore_errors=True)
    _write_journal(tree, journal)
    log("replacing HDR's folders")
    for it in journal["items"]:
        if it["had"]:
            _rename(it["dst"], it["dst"] + OLD)
        os.makedirs(os.path.dirname(it["dst"]), exist_ok=True)
        _rename(it["src"], it["dst"])
    journal["phase"] = "finish"
    _write_journal(tree, journal)
    _finish(tree, journal, log)


def _finish(tree, journal, log=print):
    """After every new folder is in: the old copies and the stage gone, the standard plugins, installed.json, the
    menu files and the switch as before; then the journal is removed (each step can run again)."""
    for it in journal["items"]:
        shutil.rmtree(it["dst"] + OLD, ignore_errors=True)
    if journal.get("stage"):
        shutil.rmtree(journal["stage"], ignore_errors=True)
    keep = os.path.join(folder(tree), "plugins")
    newer_standard(tree, keep, log)
    with open(os.path.join(folder(tree), "installed.json"), "w", encoding="utf-8") as f:
        json.dump(journal["record"], f, indent=1)
    quickplay(tree, log)
    set_on(tree, journal.get("was_on", False), log)
    os.remove(journal_path(tree))


def _own_journal(tree):
    try:
        with open(journal_path(tree), encoding="utf-8") as f:
            return json.load(f).get("pid") == os.getpid()
    except (OSError, ValueError, AttributeError):
        return False


def recover(tree, log=print):
    """A replace of HDR's folders that was stopped (dump/hdr/replace.json there): undone while it was swapping (the
    folders from before back, new ones taken out), finished once every new folder was in. Whether there was one."""
    path = journal_path(tree)
    if not os.path.isfile(path) or (_job_running(tree) and not _own_journal(tree)):
        return False
    try:
        with open(path, encoding="utf-8") as f:
            journal = json.load(f)
    except (OSError, ValueError):
        journal = None
    if not isinstance(journal, dict) or journal.get("phase") not in ("swap", "finish", "delta"):
        os.remove(path)
        return False
    if journal["phase"] == "finish":
        log("HDR's replace was stopped after its folders were in: finishing it")
        _write_journal(tree, journal)   # (this process's now: the status() inside _finish leaves it alone)
        _finish(tree, journal, log)
        return True
    if journal["phase"] == "delta":
        # (a delta writes over the files in place: they are neither the old release nor the new one. installed.json
        # says so, so the card offers the whole package, which replaces them all)
        log("HDR's update was stopped while its files were written: the whole release is needed again")
        try:
            with open(os.path.join(folder(tree), "installed.json"), encoding="utf-8") as f:
                rec = json.load(f)
        except (OSError, ValueError):
            rec = {}
        rec["version"] = "incomplete"
        rec.pop("pin", None)
        with open(os.path.join(folder(tree), "installed.json"), "w", encoding="utf-8") as f:
            json.dump(rec, f, indent=1)
        os.remove(path)
        return True
    log("HDR's replace was stopped half way: the HDR from before put back")
    for it in reversed(journal.get("items") or []):
        dst, old = it["dst"], it["dst"] + OLD
        if it.get("had"):
            if os.path.exists(old):   # (renamed away: the new one, if it got in, out; the old one back)
                if os.path.exists(dst):
                    shutil.rmtree(dst, ignore_errors=True)
                _rename(old, dst)
            # (else the rename away had not happened: the folder there is still the old one)
        elif os.path.exists(dst):   # (nothing was there before: the new one out)
            shutil.rmtree(dst, ignore_errors=True)
    if journal.get("stage"):
        shutil.rmtree(journal["stage"], ignore_errors=True)
    os.remove(path)
    return True


# Where a standard plugin keeps its version (its name, then the version): how the package's copy is told newer or not
VERSION_MARKS = {"libarcropolis.nro": (b"arcropolis",), "libsmashline_plugin.nro": (b"smashline",),
                 "libnro_hook.nro": (b"nro_hook", b"nro-hook", b"nro hook")}


def _version(text):
    try:
        return tuple(int(x) for x in re.findall(r"\d+", text)[:3])
    except ValueError:
        return ()


def nro_version(data, name):
    """The version a plugin names itself with (e.g. "ARCropolis v4.1.1"), or () when it names none."""
    best = ()
    for mark in VERSION_MARKS.get(name, ()):
        for m in re.finditer(re.escape(mark) + rb"[ _\-/:]{0,3}v?(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\d.])", data, re.I):
            best = max(best, tuple(int(g) for g in m.groups()))
    return best


def newer_standard(tree, keep, log=print):
    """The package's copies of OpenSmash's standard plugins (ARCropolis, Smashline, nro_hook): one that is a newer
    version than OpenSmash's replaces it (OpenSmash's kept in dump/hdr/replaced, put back when HDR is removed); the
    same or older stays out - OpenSmash's own runs. Whether one was put in."""
    std = std_plugins.folder(tree.root)
    put = False
    for name in sorted(std_plugins.PLUGINS):
        theirs = os.path.join(keep, name)
        if not os.path.isfile(theirs):
            continue
        ours = os.path.join(std, name)
        with open(theirs, "rb") as f:
            data = f.read()
        mine = b""
        if os.path.isfile(ours):
            with open(ours, "rb") as f:
                mine = f.read()
        if data == mine:
            log(f"HDR's {name}: the same as OpenSmash's")
            continue
        new, old = nro_version(data, name), (nro_version(mine, name) if mine else ()) or _version(std_plugins.PLUGINS[name][0])
        if mine and not (new and old and new > old):
            log(f"HDR's {name} ({'.'.join(map(str, new)) or 'no version in it'}): not newer than OpenSmash's "
                f"({'.'.join(map(str, old)) or '?'}): OpenSmash's kept")
            continue
        backup = os.path.join(folder(tree), "replaced")
        if mine and not os.path.isfile(os.path.join(backup, name)):
            os.makedirs(backup, exist_ok=True)
            shutil.copyfile(ours, os.path.join(backup, name))
        os.makedirs(std, exist_ok=True)
        shutil.copyfile(theirs, ours)
        put = True
        log(f"HDR's {name} {'.'.join(map(str, new))}: newer than OpenSmash's ({'.'.join(map(str, old)) or 'none'}): put in its place")
    for name in std_plugins.PLUGINS:   # (only HDR's stage plugins are kept with it)
        if os.path.isfile(os.path.join(keep, name)):
            os.remove(os.path.join(keep, name))
    return put


def stage_plugins(tree):
    """HDR's stage plugins among the standard ones - always, once it is installed: the plugins the game is built with
    then stay the same in Play and HDR mode, so switching needs no build. Whether one was copied."""
    plugins = std_plugins.folder(tree.root)
    os.makedirs(plugins, exist_ok=True)
    copied = False
    for p in PLUGINS:
        src, dest = os.path.join(folder(tree), "plugins", p), os.path.join(plugins, p)
        if not os.path.isfile(src):
            continue
        with open(src, "rb") as f:
            want = f.read()
        try:
            with open(dest, "rb") as f:
                same = f.read() == want
        except OSError:
            same = False
        if not same:
            shutil.copyfile(src, dest)
            copied = True
    return copied


# The plugins HDR does not run without, by the name the game's list has them under
NEEDED = {"libarcropolis.nro": "arcropolis", "libnro_hook.nro": "nro_hook", "libsmashline_plugin.nro": "smashline"}
TURNED_ON = "plugins_on.txt"   # (dump/hdr: the ones of dump/skyline/skip.txt the player turned on for HDR alone)


def turned_off(tree):
    """The plugins HDR needs that the player turned off (dump/skyline/skip.txt) and did not turn on for HDR."""
    import skyline
    skip, on = skyline.skip_list(tree.root), skyline.hdr_turned_on(tree.root)
    placed = {e.get("mod"): e.get("module") for e in skyline.load_record(skyline.Paths(tree.root)).values() if isinstance(e, dict)}
    return [name for file, name in NEEDED.items()
            if name not in on and skip & {name, placed.get("(standard) " + file), "../skyline/plugins/" + file}]


def turn_on(tree, log=print):
    """The player's yes to the launcher's question: the plugins HDR needs run in HDR mode; skip.txt stays as it is, so
    every other start leaves them out as before."""
    import skyline
    off = turned_off(tree)
    if off:
        with open(os.path.join(folder(tree), TURNED_ON), "w", encoding="utf-8", newline="\n") as f:
            f.writelines(n + "\n" for n in sorted(skyline.hdr_turned_on(tree.root) | set(off)))
        log("turned on for HDR: " + ", ".join(off))
    return off


def unlisted(tree):
    """The plugins HDR needs that are not in the list the game loads (dump/skyline/plugins.txt)."""
    try:
        with open(os.path.join(tree.root, "dump", "skyline", "plugins.txt"), encoding="utf-8") as f:
            listed = {ln.split("#")[0].strip().rstrip("_") for ln in f}
    except OSError:
        listed = set()
    return [name for name in NEEDED.values() if name not in listed]


def menu_files(tree, log=print):
    """ARCropolis' menu files put back when they are gone. HDR runs without them: a download that fails is only said."""
    if "arcropolis" in turned_off(tree):
        return
    try:
        std_plugins.fetch_menu_files(tree.root, log)
    except Exception as e:   # (no connection, a cut download, a full disk)
        log(f"ARCropolis' menu files are missing and could not be fetched now: {e}")


def plugins_reason(tree, cached=True):
    """(0.6.2) Why HDR can't start as it is - its plugins not ready - or None. Checked before every HDR start, and the
    launcher's answer is to build them then (os_mods.py build), never a PLAY ANYWAY: HDR on plugins from before an update
    showed every stage crossed out and went back to the menu (Discord 15/12, E1), and on Smashline 1.6 it stopped as
    "plugin probe failed code 3" (E2). Returns {"reason", "fix": "build"|"refresh"|"turn-on", "off"} or None.
    A plugin HDR needs that is there but not in the list the game loads stopped HDR at its start (rc.5's reports, 26/12):
    a reason too. One the player turned off is not touched: fix "turn-on", the launcher asks (os_mods.py hdr-turn-on)."""
    import skyline
    if not installed(tree):
        return None
    off = turned_off(tree)
    if off:
        return {"reason": ", ".join(off) + " turned off by hand (dump/skyline/skip.txt): HDR needs it", "fix": "turn-on", "off": off}
    old = std_plugins.outdated(tree.root)
    if old:
        return {"reason": f"{old[0]} is an older release than OpenSmash's {std_plugins.PLUGINS[old[0]][0]}: HDR needs it",
                "fix": "build"}
    std = std_plugins.folder(tree.root)
    for p in PLUGINS:
        if os.path.isfile(os.path.join(folder(tree), "plugins", p)) and not os.path.isfile(os.path.join(std, p)):
            return {"reason": f"HDR's stage plugin {p} isn't among the plugins yet", "fix": "build"}
    gone = unlisted(tree)
    if gone:
        return {"reason": ", ".join(gone) + " not in the list of plugins the game loads", "fix": "build"}
    ctx = skyline.cached_inlining_only() if cached else _nothing()
    with ctx:
        why = skyline.game_link_reason(tree.root)
    if why and why != _left_after_build(tree):
        return {"reason": why, "fix": "build"}
    # (HDR's own plugin, mods/hdr/plugin.nro - not a walk of HDR's 3 GB of files: this runs at every HDR start)
    own = [rel for rel in ("plugin.nro",) if os.path.isfile(os.path.join(tree.mods, "hdr", rel))]
    for st in skyline.plugin_state(tree.root, "hdr", own):
        if not st["built"]:
            return {"reason": "HDR's plugin isn't translated for this game yet", "fix": "build"}
    return None


LEFT = "plugins_left.json"   # (dump/hdr: a link reason a build did not clear, with the program it left)


def _program_time(tree):
    import skyline
    exe = skyline.program(tree.root)
    return os.path.getmtime(exe) if exe else 0


def _left_after_build(tree):
    """The link reason the last build left as it was (a hook a user's mod asks for that the game has no slot for, say),
    while the program is still the one that build made: not a reason to build again at every HDR start."""
    try:
        with open(os.path.join(folder(tree), LEFT), encoding="utf-8") as f:
            left = json.load(f)
        return left["reason"] if left.get("program") == _program_time(tree) else None
    except (OSError, ValueError, KeyError, AttributeError, TypeError):
        return None


def note_build(tree):
    """After a plugin build (os_mods.py build): the link reason still there, if any, kept (_left_after_build)."""
    import skyline
    if not installed(tree):
        return
    path = os.path.join(folder(tree), LEFT)
    with skyline.cached_inlining_only():
        why = skyline.game_link_reason(tree.root)
    if why:
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"reason": why, "program": _program_time(tree)}, f)
    elif os.path.exists(path):
        os.remove(path)


class _nothing:
    def __enter__(self):
        return self

    def __exit__(self, *a):
        return False


def set_on(tree, on, log=print):
    """HDR's mods turned on or off (first in the order: the user's own win where both change a file),
    and its stage plugins put among the standard ones or taken out. Apply (and Build plugins, for a
    plugin not compiled into the game yet) makes it so in the game."""
    if on and not installed(tree):
        raise Error("HDR isn't downloaded")
    if on:
        bake_motion(tree, log)
    state = tree.load()
    own = own_mods(tree)
    for m in own:
        if m in state["mods"]:
            state["mods"][m]["enabled"] = bool(on)
            state["mods"][m].setdefault("title", "HewDraw Remix" if m in MODS else "HewDraw Remix (motion lists)")
    state["order"] = [m for m in own if m in state["mods"]] + [n for n in state["order"] if n not in own]
    if on:   # (HDR with the user's mods, asked for here: mods.Tree.load keeps HDR's folders off in Play otherwise)
        state["hdr_in_play"] = True
    else:
        state.pop("hdr_in_play", None)
    tree.save(state)
    if installed(tree):
        stage_plugins(tree)
    log(f"HewDraw Remix turned {'on' if on else 'off'}")
    return status(tree)


def _restore_legacy(tree, state, log):
    """mods.json's "hdr_only" as it was before the workspaces (every other mod's switch turned off, kept there): the
    switches as they were."""
    saved = state.pop("hdr_only")
    for n, m in state["mods"].items():   # (a mod installed meanwhile: off, as a new one is)
        m["enabled"] = bool(saved.get("enabled", {}).get(n, False))
    tree.save(state)
    if installed(tree):
        set_on(tree, bool(saved.get("hdr_was_on")), log)
    log("HDR mode as it was before ARCropolis' workspaces: every mod's switch put back")
    return tree.load()


def _shown(tree):
    """The mods folders the last apply listed for ARCropolis (dump/skyline/mods_all.txt: every one, HDR's too - mods.txt
    is only the mode's part of it, skyline.write_mods_list; an install from before 0.6.2 has mods.txt alone)."""
    for name in ("mods_all.txt", "mods.txt"):
        try:
            with open(os.path.join(tree.root, "dump", "skyline", name), encoding="utf-8") as f:
                return [ln.strip() for ln in f if ln.strip()]
        except OSError:
            continue
    return None


def _mods_list(tree, log):
    """dump/skyline/mods.txt made the mode's (skyline.write_mods_list): HDR's folders alone in HDR mode, none of them
    otherwise. Whether an apply is due to make it (no mods_all.txt yet: an apply from before 0.6.2)."""
    import skyline
    return skyline.write_mods_list(tree.root, log) is None and mods.hdr_mode(tree.load())


def _plugin_list(tree, log):
    """The plugins the game runs itself for the mode (skyline.write_list: the mods' own left out in HDR mode).
    Whether an apply is due to make it (no plugins_all.txt yet: an OpenSmash from before)."""
    import skyline
    if skyline.write_list(tree.root, log) is not None:
        return False
    return os.path.exists(os.path.join(tree.root, "dump", "skyline", "plugins.txt"))   # (none at all: nothing to make)


def set_only(tree, on, log=print):
    """The launcher's HDR mode, on or off: ARCropolis' "HDR" workspace (HDR's folders alone, tools/arc_workspace.py)
    made the active one, or the one before it again - every mod's switch stays as it is, and so do the plugins the
    game is built with, so neither an apply nor a build is due. mods.json's "hdr_only" ({"workspace": true}) marks
    the mode (the launcher reads it; the online mod set is HDR's then, mods.write_applied). Returns whether an apply
    is due after all: the first time (HDR's folders not shown to ARCropolis yet) or once HDR's files changed."""
    import arc_workspace
    state = tree.load()
    only = state.get("hdr_only")
    need = False
    if isinstance(only, dict) and not only.get("workspace"):
        state = _restore_legacy(tree, state, log)
        need = True
    first = isinstance(only, dict) and bool(only.get("first"))
    if on:
        if not installed(tree):
            raise Error("HDR isn't installed")
        shown = _shown(tree) or []
        hdr_roots = set(own_mods(tree)) | {mods.HDR_SHARES}
        if not arc_workspace.ready(tree.root, [r for r in shown if r.split("/")[0] not in hdr_roots],
                                   [r for r in shown if r.split("/")[0] in hdr_roots] or sorted(hdr_roots)):
            # (no ARCropolis settings yet - a player who never started with mods - or none it can read here: HDR mode's
            # first start shows ARCropolis HDR's folders alone, skyline.sync, so it turns on HDR alone as it makes its
            # settings. "first" stays until Play's apply has shown the rest again and HDR's workspace is made)
            log("HDR mode, first start: ARCropolis has no settings to keep a workspace in yet - HDR's folders alone this time")
            first = True
            need = True
        need = bool(bake_motion(tree, log)) or need
        quickplay(tree, log)
        if quickplay_wanted(tree):   # (HDR's Quickplay on HDR's lobby code alone: tools/hdr_queue.py)
            hdr_queue.enter(tree.root, log)
        else:
            hdr_queue.leave(tree.root, log)
        need = stage_plugins(tree) or need
        state = tree.load()
        state["hdr_only"] = {"workspace": True, "mods": list(own_mods(tree)), **({"first": True} if first else {})}
        tree.save(state)
        need = _plugin_list(tree, log) or need
        need = _mods_list(tree, log) or need
        protocol_enter(tree.root, log)   # (HDR's queue is on netplay version 2: tools/hdr_queue.py)
        shown = _shown(tree)
        need = need or shown is None or not all(m in {x.split("/")[0] for x in shown} for m in own_mods(tree))
        if not need:
            arc_workspace.update(tree, shown, state, log)
        if not arc_workspace.activate(tree.root, True, log) and not arc_workspace.active_is(tree.root, arc_workspace.WORKSPACE):
            if need:
                log("ARCropolis' HDR workspace is made as the mods are applied: it is made the active one then")
            else:
                log("ARCropolis has no HDR workspace yet (no settings of its own until the game first starts with it): "
                    "start the game once in Play mode, then pick HDR")
        arc_workspace.remember_seen(tree.root)
        mods.note_launch(tree, "hdr")
        log("HDR mode: ARCropolis' HDR workspace - HewDraw Remix alone; every other mod stays switched as it was")
    else:
        if isinstance(state.get("hdr_only"), dict):
            state.pop("hdr_only")
            tree.save(state)
        if state.get("hdr_in_play") and installed(tree):   # (0.6.2: PLAY MODDED never loads HDR - its own profile, PLAY HDR)
            set_on(tree, False, log)
            log("HDR switched off among the mods: it runs with PLAY HDR only, never with PLAY MODDED")
            state = tree.load()
        hdr_queue.leave(tree.root, log)   # (the lobby from before HDR: no HDR queue code in Vanilla or Play)
        protocol_leave(tree.root, log)    # (the netplay version from before HDR)
        _mods_list(tree, log)
        if first:   # (after HDR mode's first start: the apply shows ARCropolis every folder again and makes HDR's workspace)
            need = True
        need = _plugin_list(tree, log) or need
        arc_workspace.activate(tree.root, False, log)
        arc_workspace.remember_seen(tree.root)   # (HDR's start left ARCropolis' cache with HDR's folders alone)
        log("HDR mode: off - ARCropolis' workspace from before it")
    if not need:
        on_now = [n for n in state["order"] if state["mods"].get(n, {}).get("enabled")]
        mods.write_applied(tree, tree.load(), on_now)
    return need


def make_workspace(tree, log=print):
    """The launcher's HDR setting turned on (Settings > Mods): ARCropolis' "HDR" workspace made - HDR's folders alone,
    tools/arc_workspace.py - so it is there to pick in ARCropolis' own menu (Workspaces) too, but not made the active
    one: Play with mods makes it active while the setting is on (set_only). Returns whether an apply is due first (HDR's
    folders not shown to ARCropolis yet, or its files changed); then call it again after the apply."""
    import arc_workspace
    if not installed(tree):
        raise Error("HDR isn't installed")
    need = bool(bake_motion(tree, log))
    need = stage_plugins(tree) or need
    shown = _shown(tree)
    if need or shown is None or not all(m in {x.split("/")[0] for x in shown} for m in own_mods(tree)):
        return True
    if arc_workspace.update(tree, shown, tree.load(), log):
        log("ARCropolis' HDR workspace made: HewDraw Remix alone (ARCropolis > Workspaces > HDR)")
    else:
        log("ARCropolis has no settings of its own yet (it makes them at the game's first start): "
            "its HDR workspace is made when the game is first played with HDR")
    return False


def remove(tree, log=print):
    recover(tree, log)
    if tree.load().get("hdr_only"):
        set_only(tree, False, log)
    if installed(tree):
        set_on(tree, False, log)
    for m in MODS + (MOTION,):
        shutil.rmtree(os.path.join(tree.mods, m), ignore_errors=True)
    for p in SD:
        shutil.rmtree(os.path.join(tree.root, "dump", "skyline", "sd", *p.strip("/").split("/")), ignore_errors=True)
    for p in PLUGINS:
        dest = os.path.join(std_plugins.folder(tree.root), p)
        if os.path.exists(dest):
            os.remove(dest)
    replaced = os.path.join(folder(tree), "replaced")   # (OpenSmash's standard plugins HDR's newer ones replaced)
    for name in (os.listdir(replaced) if os.path.isdir(replaced) else ()):
        mark = std_plugins.REQUIRED_MARKS.get(name)
        with open(os.path.join(replaced, name), "rb") as f:
            old = bool(mark) and mark not in f.read()
        if old:   # (0.6.2: a Smashline 1.x kept from before isn't put back over 2.0)
            log(f"{name}: the copy kept from before HDR is an older release: the current one stays")
            continue
        shutil.copyfile(os.path.join(replaced, name), os.path.join(std_plugins.folder(tree.root), name))
        log(f"{name}: OpenSmash's own put back")
    shutil.rmtree(os.path.join(tree.mods, mods.HDR_SHARES), ignore_errors=True)
    shutil.rmtree(folder(tree), ignore_errors=True)
    tree.save(tree.load())
    log("HewDraw Remix removed")
    return status(tree)


# ---- updates: the pinned release (tools/hdr_pin.json) changed with an update of OpenSmash ----
# A delta package (pin "deltas": {"from", "name", "url", "size", "sha256", "deletions"?}): the files that changed since
# the release "from", in the switch-package's layout, a drop-in over an install of that release. Used only when the
# installed release is "from"; otherwise the whole package.
FULL_ASSET = "switch-package.zip"


def version_key(v):
    """'v0.50.11-prerelease' -> (0, 50, 11): () for a version that names no number ('local')."""
    return tuple(int(x) for x in re.findall(r"\d+", v or "")[:4])


def check(tree, pin=None):
    """Whether the installed HDR is the pinned one; no network (the pin ships with OpenSmash). {"installed", "latest"
    (the pinned version), "newer" (it differs: an update to the pin is due - older or newer, everyone plays the pin),
    "delta" (a delta package applies), "asset", "size"}."""
    have = installed(tree)
    if not have:
        raise Error("HDR isn't installed")
    pin = load_pin() if pin is None else pin
    differs = version_key(have) != version_key(pin["version"]) or not version_key(have)
    try:   # (the same number from another channel - HDR-PreReleases' v0.50.12 against HDR-Releases' -: its files differ, and
        # online the mod set would: the pin's package checksum, kept at the install, tells them apart)
        with open(os.path.join(folder(tree), "installed.json"), encoding="utf-8") as f:
            was = json.load(f).get("pin")
        differs = differs or (bool(was) and was.lower() != pin["package"]["sha256"].lower())
    except (OSError, ValueError, AttributeError):
        pass
    delta = next((d for d in pin.get("deltas") or () if d.get("url") and version_key(d.get("from")) == version_key(have)
                  and version_key(have)), None)
    asset = delta or pin["package"]
    return {"installed": have, "latest": pin["version"], "newer": differs, "delta": bool(delta),
            "asset": asset.get("name") or FULL_ASSET, "size": int(asset.get("size") or 0)}


def fetch_asset(info, target, progress=None, log=print, tries=6, zip_only=True):
    """A pinned file (tools/hdr_pin.json) into target, carried on from where an earlier try stopped; checked against
    its size and SHA-256 - a file that isn't the one pinned is never installed."""
    url, size, want = info["url"], int(info.get("size") or 0), info.get("sha256")
    if not url or not want:
        raise Error("OpenSmash's HDR version file names no download or checksum: update OpenSmash")
    ctx = ssl_context()
    came = False   # (something arrived in this run: a connection that drops is worth waiting for, one that isn't there is not)
    for attempt in range(1, tries + 1):
        have = os.path.getsize(target) if os.path.exists(target) else 0
        if not size or have < size:
            headers = {"User-Agent": "OpenSmash mod manager", **({"Range": f"bytes={have}-"} if have else {})}
            try:
                with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60, context=ctx) as r:
                    resumed = have and r.status == 206
                    done = have if resumed else 0
                    with open(target, "ab" if resumed else "wb") as out:
                        while chunk := r.read(1 << 20):
                            out.write(chunk)
                            done += len(chunk)
                            came = True
                            if progress and size:
                                progress(done * 0.9, size)
            except urllib.error.HTTPError as e:
                if not (have and e.code == 416):
                    raise Error(f"HDR didn't download (GitHub said {e.code} {e.reason}): try again later")
            except (OSError, urllib.error.URLError) as e:
                if attempt == tries or not came and attempt == 2:
                    raise Error(f"HDR didn't download ({e}): try again - it carries on from where it stopped")
                log(f"the download stopped ({e}); trying again ({attempt + 1} of {tries})")
                time.sleep(3 * attempt)
                continue
        got = os.path.getsize(target)
        ok = not size or got == size
        if ok:
            log("checking the download (SHA-256)")
            sha = hashlib.sha256()
            with open(target, "rb") as f:
                while chunk := f.read(1 << 22):
                    sha.update(chunk)
            ok = sha.hexdigest().lower() == want.lower()
        if ok and (not zip_only or zipfile.is_zipfile(target)):
            return
        os.remove(target)
        if attempt == tries:
            raise Error("HDR's download isn't the release OpenSmash checked (its size or checksum differs): try again later")
        log("the download isn't whole or isn't the one pinned; downloading it again")


def _package_path(name):
    """A zip member's path in the switch-package's layout (a folder above ultimate/ or atmosphere/ dropped), or None."""
    name = name.replace("\\", "/")
    for top in ("ultimate/", "atmosphere/", "skyline/"):
        if name.startswith(top):
            return name
    for top in ("/ultimate/", "/atmosphere/", "/skyline/"):
        i = name.find(top)
        if i >= 0 and name.count("/", 0, i) == 0:   # (one folder above: switch-package/ultimate/...)
            return name[i + 1:]
    return None


def _destination(tree, rel, keep):
    """Where a package file goes in the install (wanted's files only), or None."""
    for m in MODS:
        if rel.startswith(f"ultimate/mods/{m}/"):
            return os.path.join(tree.mods, m, *rel[len(f"ultimate/mods/{m}/"):].split("/"))
    if rel.startswith(SD):
        return os.path.join(tree.root, "dump", "skyline", "sd", *rel.split("/"))
    for d in PLUGIN_DIRS:
        if rel.startswith(d) and rel[len(d):] in PLUGINS + tuple(std_plugins.PLUGINS):
            return os.path.join(keep, rel[len(d):])
    return None


DELETIONS = re.compile(r"(^|/)[\w.-]*delet[\w.-]*\.(json|txt)$", re.I)   # (deleted_files.json, deletions.json, ...)


def deletion_paths(text):
    """The paths a deleted-files list names: JSON (a list, or an object holding lists, at any depth) or one a line."""
    try:
        data = json.loads(text)
    except ValueError:
        return [ln.strip() for ln in text.splitlines() if ln.strip()]
    out = []

    def walk(v):
        if isinstance(v, str):
            out.append(v)
        elif isinstance(v, list):
            for x in v:
                walk(x)
        elif isinstance(v, dict):
            for x in v.values():
                walk(x)
    walk(data)
    return out


def _deletion_rel(path):
    """A deleted-files list's path in the package layout (sd:/ultimate/..., /ultimate/..., mods/hdr/...), or None."""
    path = path.strip().replace("\\", "/")
    k = path.find("ultimate/")
    if k >= 0:
        rel = path[k:]
    elif path.lstrip("/").startswith("mods/"):
        rel = "ultimate/" + path.lstrip("/")
    else:
        rel = _package_path(path.lstrip("/"))
    return rel if rel and ".." not in rel.split("/") else None


def apply_delta(tree, package, tag, log=print, progress=None, deleted=()):
    """An upgrade package over the installed release: its files in place of the ones there (HDR's mods, the
    stage-alts list, the stage plugins; a standard plugin only when newer, newer_standard), and the files a deletions
    list in it (or deleted: the release's deleted-files list's text) names removed. The version: its hdr_version.txt, else the release's tag."""
    keep = os.path.join(folder(tree), "plugins")
    incoming = os.path.join(folder(tree), "incoming-plugins")
    shutil.rmtree(incoming, ignore_errors=True)
    os.makedirs(incoming, exist_ok=True)
    with zipfile.ZipFile(package) as z:
        items = []
        deletions = []
        for i in z.infolist():
            if i.is_dir():
                continue
            if DELETIONS.search(i.filename.replace("\\", "/")):
                deletions.append(i)
                continue
            rel = _package_path(i.filename)
            if not rel or ".." in rel.split("/"):
                continue
            dest = _destination(tree, rel, incoming)
            if dest:
                items.append((i, dest))
        if not items and not deletions and not deleted:
            raise Error(f"HDR's update ({os.path.basename(package)}) has none of HDR's files: not the layout OpenSmash knows")
        total = sum(i.file_size for i, _d in items) or 1
        done = 0
        for i, dest in items:
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            tmp = dest + ".new"
            with z.open(i) as src, open(tmp, "wb") as out:
                shutil.copyfileobj(src, out, 1 << 20)
            patient.replace(tmp, dest, log=log)
            done += i.file_size
            if progress:
                progress(0.9 + 0.1 * done / total)
        gone = 0
        texts = [z.read(i).decode("utf-8-sig", "replace") for i in deletions] + list(deleted)
        for text in texts:
            for path in deletion_paths(text):
                rel = _deletion_rel(path)
                dest = _destination(tree, rel, incoming) if rel else None
                if dest and not dest.startswith(incoming) and os.path.isfile(dest):
                    os.remove(dest)
                    gone += 1
    os.makedirs(keep, exist_ok=True)
    for p in PLUGINS:   # (HDR's stage plugins: kept with it, then among the standard ones)
        if os.path.isfile(os.path.join(incoming, p)):
            patient.replace(os.path.join(incoming, p), os.path.join(keep, p), log=log)
    newer_standard(tree, incoming, log)
    shutil.rmtree(incoming, ignore_errors=True)
    stage_plugins(tree)
    version = tag
    try:
        with open(os.path.join(tree.mods, "hdr", "ui", "hdr_version.txt"), encoding="utf-8-sig") as f:
            version = f.read().strip() or tag
    except OSError:
        pass
    log(f"{len(items)} of HDR's files updated" + (f", {gone} removed" if gone else ""))
    return version


def update(tree, progress=None, log=print, pin=None):
    """HDR brought to the pinned release when the installed one differs: its delta package when the installed release
    is the one the delta starts from, else the whole switch-package; each checked against the pin's size and SHA-256.
    An apply (and a build of its plugin) follows. Whether it was updated."""
    pin = load_pin() if pin is None else pin
    recover(tree, log)
    c = check(tree, pin)
    if not c["newer"]:
        log(f"HewDraw Remix {c['installed']} is the version OpenSmash plays")
        return False
    delta = next((d for d in pin.get("deltas") or () if c["delta"] and version_key(d.get("from")) == version_key(c["installed"])), None)
    info = delta or pin["package"]
    free = shutil.disk_usage(folder(tree)).free
    need = info["size"] + (INSTALLED_SIZE if not delta else info["size"] * 3) + (1 << 30)
    if free < need:
        raise Error(f"not enough disk space for HDR's update: it needs about {need / (1 << 30):.1f} GB, "
                    f"{free / (1 << 30):.1f} GB is free")
    target = os.path.join(folder(tree), "update-" + re.sub(r"[^\w.-]", "_", c["latest"]) + ".zip")
    log(f"updating HewDraw Remix {c['installed']} -> {c['latest']} ({c['asset']}, {info['size'] / (1 << 20):.0f} MB)")
    fetch_asset(info, target, progress, log)
    deleted = []
    gone = (delta or {}).get("deletions")
    if gone and gone.get("url"):   # (the release's deleted-files list: files gone from HDR since the one before)
        listed = target + ".deletions"
        fetch_asset(gone, listed, None, log, zip_only=False)
        with open(listed, encoding="utf-8-sig", errors="replace") as f:
            deleted.append(f.read())
        os.remove(listed)
    record = {"version": c["latest"], "updated": time.strftime("%Y-%m-%d %H:%M"), "from": c["asset"], "sha256": info["sha256"],
              "pin": pin["package"]["sha256"], "page": pin.get("page")}
    if delta:
        _write_journal(tree, {"phase": "delta"})   # (stopped while writing: recover() asks for the whole release)
        apply_delta(tree, target, c["latest"], log, (lambda f: progress(f, 1)) if progress else None, deleted)
        with open(os.path.join(folder(tree), "installed.json"), "w", encoding="utf-8") as f:
            json.dump(record, f, indent=1)
        os.remove(journal_path(tree))
    else:
        stage = unpack(tree, target, (lambda f: progress(f, 1)) if progress else None)
        place(tree, stage, record, log)
    os.remove(target)
    bake_motion(tree, log)   # (its motion patches: written again if they changed)
    quickplay(tree, log)     # (an update's menu files are HDR's own again)
    log(f"HewDraw Remix {record['version']} installed")
    return True


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("command", choices=("status", "download", "install", "on", "off", "only", "motion", "check", "update",
                                        "remove", "quickplay"))
    ap.add_argument("what", nargs="?", help="install: the package (zip or folder); only, quickplay: on or off")
    ap.add_argument("--tree", default=os.path.dirname(HERE))
    a = ap.parse_args()
    tree = mods.Tree(a.tree)
    try:
        if a.command == "status":
            out = status(tree)
        elif a.command == "download":
            out = download(tree)
        elif a.command == "install":
            if not a.what:
                raise Error("name the package: HDR's switch-package.zip or the folder it was unpacked to")
            out = install(tree, a.what)
        elif a.command == "only":
            if a.what not in ("on", "off"):
                raise Error("only on|off")
            if set_only(tree, a.what == "on"):
                mods.apply(tree)
                import arc_workspace
                arc_workspace.activate(tree.root, a.what == "on")
            out = status(tree)
        elif a.command == "quickplay":   # (HDR's online pop-up's Smash: Quickplay - tools/hdr_menu.py)
            if a.what not in ("on", "off"):
                raise Error("quickplay on|off")
            import hdr_menu
            setting = os.path.join(tree.root, *QUICKPLAY_SETTING)
            os.makedirs(os.path.dirname(setting), exist_ok=True)
            with open(setting, "w", encoding="utf-8") as f:   # (kept: HDR mode, an install and an update follow it)
                f.write(a.what + "\n")
            if a.what == "on":
                hdr_menu.apply(tree.root, tree.mods)
                if mods.hdr_mode(tree.load()):   # (in HDR mode now: its lobby code at once; else at the next HDR start)
                    hdr_queue.enter(tree.root)
            else:
                hdr_menu.restore(tree.root, tree.mods)
                hdr_queue.leave(tree.root)
            out = status(tree)
        elif a.command in ("on", "off"):
            out = set_on(tree, a.command == "on")
        elif a.command == "check":
            out = check(tree)
        elif a.command == "update":
            if update(tree):
                mods.apply(tree)
            out = status(tree)
        elif a.command == "motion":
            if bake_motion(tree, force=True) is None:
                raise Error("HDR isn't installed")
            out = status(tree)
        else:
            out = remove(tree)
    except Error as e:
        print(f"error: {e}", file=sys.stderr)
        return 1
    print(json.dumps(out, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main())
