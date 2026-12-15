#!/usr/bin/env python3
"""HDR's Quickplay queue: the official lobby's private code HDR players share, set for HDR mode and taken back after it.

The official lobby's Quickplay (and its rooms, Battle Arenas) puts together the games of one "part": the game build and
the lobby code, and - in netplay version 3 only - the mods (arena-server tools/net/rb_oslobby_relay.c on_join, the NEX
server's same_part). A game asks for version 2 unless online_protocol.txt says 3 (runtime/net.h NET_PROTOCOL_DEFAULT),
so on the official lobby without a code an HDR game's Quickplay can meet a game without HDR: a different match on each
side. A lobby code of their own keeps HDR players apart: the convention of HDR's community (zigzagulouszagger, who made
HDR's Quickplay work here, PR #751 and after): hdr1 North America, hdr2 Europe, hdr3 South America.

enter() (hdr.set_only on: the launcher's HDR card, `hdr.py only on`) writes "<official lobby> hdrN" in online_server.txt
when it says the official lobby with no code, and keeps the line from before in dump/hdr/queue.json. leave() (set_only
off: every start that isn't HDR's) puts that line back - only if online_server.txt still says what enter() wrote: a
choice the player made meanwhile (the game's settings menu, the launcher's Settings > Online) is theirs and stays.
A private code the player chose, a server of their own, the LAN or offline: left as they are (said by state()).
`hdr.py quickplay off` (dump/hdr/quickplay.txt "off"): no queue code either.

The netplay version (0.6.2): the HDR queue is a version 2 one, and a player whose settings say version 3 (the game's
Online > Netplay version, online_protocol.txt) asked the lobby for another part and met nobody (Discord 15/12, E5).
protocol_enter() (every HDR start, whatever quickplay says) writes "2" there when it says something else, keeping the
file from before in dump/hdr/protocol.json; protocol_leave() puts it back, again only if the file still says "2"."""
import json
import os

# the region's code (OpenSmash.Core/ServerRegion.cs ids; HDR's community's numbers)
CODES = {"na-east": "hdr1", "eu": "hdr2", "sa": "hdr3"}
LABELS = {"na-east": "NA", "eu": "EU", "sa": "SA"}
DEFAULT_REGION = "eu"   # (no region known: the first of the table, as the game's own fallback - ServerRegion.All[0])
OFFICIAL_LOBBY = "eu.lobby.opensmashultimate.com:39421"   # (the line the launchers write for a private code:
                                                          # SettingDefaults.LineFromLobby; any region's lobby means "the
                                                          # official one", the region setting says which)
OFFICIAL_WORDS = ("auto", "na", "eu", "eos")
OLDER_LOBBIES = ("opensmash-lobby.duckdns.org", "smash.recomps.wtf")
MARK = ("dump", "hdr", "queue.json")


def config_file(root, name):
    """Where the game reads a settings file (OpenSmash.Launcher GameFolder.ConfigFile): config/ once the game made it
    (config/version.ini), else the port's folder; online_server.txt is config/'s only once it is there."""
    folder = os.path.join(root, "config")
    in_folder = os.path.join(folder, name)
    if not os.path.isfile(os.path.join(folder, "version.ini")) or (name == "online_server.txt" and not os.path.isfile(in_folder)):
        return os.path.join(root, name)
    return in_folder


def _first_word(path):
    try:
        with open(path, encoding="utf-8-sig") as f:
            for line in f:
                t = line.strip()
                if t and not t.startswith("#"):
                    return t.split()[0]
    except OSError:
        pass
    return ""


def region(root):
    """The region this install plays on: config/server_region.txt's, else Auto's last pick (server_region_auto.txt),
    else the first (EU)."""
    for name in ("server_region.txt", "server_region_auto.txt"):
        w = _first_word(os.path.join(root, "config", name)).lower()
        if w in CODES:
            return w
    return DEFAULT_REGION


def code(root):
    return CODES[region(root)]


def _read(path):
    """online_server.txt's lines and the index of its line (comments kept), or (None, -1) when there is no file."""
    try:
        with open(path, encoding="utf-8-sig") as f:
            lines = f.read().splitlines()
    except OSError:
        return None, -1
    for i, line in enumerate(lines):
        t = line.strip()
        if t and not t.startswith("#"):
            return lines, i
    return lines, -1


def _write(path, lines, at, value):
    if at >= 0:
        lines[at] = value
    else:
        lines.append(value)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    os.replace(tmp, path)


def _official(host):
    h = host.lower()
    return h in OFFICIAL_WORDS or h.endswith(".lobby.opensmashultimate.com") or ".lobby.opensmashultimate.com:" in h \
        or any(h.startswith(o) for o in OLDER_LOBBIES)


def _mark(root):
    return os.path.join(root, *MARK)


def _load_mark(root):
    try:
        with open(_mark(root), encoding="utf-8") as f:
            m = json.load(f)
        return m if isinstance(m, dict) and isinstance(m.get("set"), str) else None
    except (OSError, ValueError):
        return None


def state(root):
    """What HDR's Quickplay plays on, for the launcher's card: {"kind": "queue"|"own"|"none", "code", "region"}.
    queue: the HDR queue (set, or set at the next HDR start); own: a private code the player chose; none: not the
    official lobby (a server of their own, the LAN, offline)."""
    r = region(root)
    lines, at = _read(config_file(root, "online_server.txt"))
    words = lines[at].split() if lines is not None and at >= 0 else []
    mark = _load_mark(root)
    if mark and lines is not None and at >= 0 and lines[at].strip() == mark["set"]:
        return {"kind": "queue", "code": words[1] if len(words) > 1 else code(root), "region": r}
    if not words or not _official(words[0]):
        return {"kind": "none", "code": "", "region": r}
    if len(words) > 1:
        return {"kind": "own", "code": words[1], "region": r}
    return {"kind": "queue", "code": CODES[r], "region": r}


def enter(root, log=print):
    """HDR mode on: the official lobby with no code becomes the official lobby with the region's HDR code (the line from
    before kept in dump/hdr/queue.json). Already set: the code made the region's again. Returns state()."""
    path = config_file(root, "online_server.txt")
    lines, at = _read(path)
    want = OFFICIAL_LOBBY + " " + code(root)
    mark = _load_mark(root)
    if lines is None or at < 0:   # (no file, or comments only: the game's default, the official lobby with no code)
        if lines is None:
            os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        _save_mark(root, {"before": "auto", "set": want, **({"created": True} if lines is None else {})})
        _write(path, lines if lines is not None else [], at, want)
        log(f"HDR Quickplay: the HDR queue (lobby code {code(root)}, {LABELS[region(root)]}); the lobby from before comes back after HDR")
    elif lines is not None and at >= 0:
        line = lines[at].strip()
        words = line.split()
        if mark and line == mark["set"]:
            if line != want:   # (the region changed since: its code)
                _write(path, lines, at, want)
                mark["set"] = want
                _save_mark(root, mark)
        elif _official(words[0]) and len(words) == 1:
            _save_mark(root, {"before": lines[at], "set": want})   # (first: a stop between the two leaves it restorable)
            _write(path, lines, at, want)
            log(f"HDR Quickplay: the HDR queue (lobby code {code(root)}, {LABELS[region(root)]}); the lobby from before comes back after HDR")
        elif mark:   # (the player chose another line meanwhile: theirs)
            _drop_mark(root)
    return state(root)


def leave(root, log=print):
    """HDR mode off: online_server.txt's line from before HDR back, if it still says what enter() wrote. Whether it was."""
    mark = _load_mark(root)
    if not mark:
        return False
    path = config_file(root, "online_server.txt")
    lines, at = _read(path)
    back = False
    if lines is not None and at >= 0 and lines[at].strip() == mark["set"]:
        before = mark.get("before")
        if mark.get("created") and len([ln for ln in lines if ln.strip()]) == 1:
            os.remove(path)   # (there was no file: none again - the game's default)
        else:
            _write(path, lines, at, before if isinstance(before, str) and before.strip() else "auto")
        back = True
        log("HDR Quickplay: the lobby from before HDR again (no HDR queue code)")
    _drop_mark(root)
    return back


def _save_mark(root, mark):
    p = _mark(root)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    tmp = p + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(mark, f)
    os.replace(tmp, p)


def _drop_mark(root):
    try:
        os.remove(_mark(root))
    except OSError:
        pass


PROTOCOL_MARK = ("dump", "hdr", "protocol.json")
HDR_PROTOCOL = "2"   # (runtime/net.h NET_PROTOCOL: the version HDR's queue codes are on)


def _protocol_mark(root):
    return os.path.join(root, *PROTOCOL_MARK)


def protocol_enter(root, log=print):
    """HDR start: online_protocol.txt made to say version 2 when it says anything else (3), the file from before kept
    in dump/hdr/protocol.json. No file, or "2" already: nothing to do (2 is the game's default). Whether it changed."""
    path = config_file(root, "online_protocol.txt")
    word = _first_word(path)
    if not os.path.isfile(path) or word == HDR_PROTOCOL:
        return False
    try:
        with open(path, encoding="utf-8-sig") as f:
            before = f.read()
    except OSError:
        return False
    mark = _protocol_mark(root)
    os.makedirs(os.path.dirname(mark), exist_ok=True)
    if not os.path.isfile(mark):   # (a mark there already: the file from before the first HDR start is the one to keep)
        tmp = mark + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"path": path, "before": before}, f)
        os.replace(tmp, mark)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write(HDR_PROTOCOL + "\n")
    os.replace(tmp, path)
    log(f"HDR: netplay version 2 for HDR's queue (the settings said {word or 'something else'}; put back after HDR)")
    return True


def protocol_leave(root, log=print):
    """Not an HDR start: online_protocol.txt from before HDR back, if it still says "2" (a version the player picked
    meanwhile stays theirs). Whether it was put back."""
    mark = _protocol_mark(root)
    try:
        with open(mark, encoding="utf-8") as f:
            saved = json.load(f)
    except (OSError, ValueError):
        saved = None
    if saved is None:
        if os.path.exists(mark):
            os.remove(mark)
        return False
    path = saved.get("path") if isinstance(saved, dict) else None
    before = saved.get("before") if isinstance(saved, dict) else None
    back = False
    if isinstance(path, str) and isinstance(before, str) and _first_word(path) == HDR_PROTOCOL:
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8", newline="\n") as f:
            f.write(before)
        os.replace(tmp, path)
        back = True
        log("HDR: the netplay version from before HDR again")
    os.remove(mark)
    return back
