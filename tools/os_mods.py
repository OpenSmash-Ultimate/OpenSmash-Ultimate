#!/usr/bin/env python3
"""What the OpenSmash launcher asks the OpenSmash mod manager to do.

    os_mods.py status
    os_mods.py playcheck [--mods]     one JSON object: what Play needs (status's build reasons, the mods waiting)
    os_mods.py enable|disable|remove <folder>   (":code_patches": ARCropolis' code patches, enable/disable only)
    os_mods.py switch <folder>|--all on|off   the game's settings menu: mods.json only, applied at the next start
    os_mods.py remove-id <gamebanana id>
    os_mods.py install <gamebanana id> [file id]
    os_mods.py update <file id> <folder>...   the newer file of the GameBanana mod in these folders, in their place
    os_mods.py add <file|folder>...    mods that are on this PC: downloaded files as they are, or folders
    os_mods.py apply
    os_mods.py vanilla
    os_mods.py fetch [--again]
    os_mods.py refresh                 a replaced plugin.nro: rebuild its DLL, leave the game
    os_mods.py build
    os_mods.py conflicts               files more than one turned-on mod changes (RESULT: conflicts)
    os_mods.py updates                 installed GameBanana mods with a newer file (RESULT: updates)
    os_mods.py hdr-install <zip|folder>   HewDraw Remix from its switch-package, already downloaded (tools/hdr.py)
    os_mods.py hdr-download            HewDraw Remix at the version OpenSmash pins (tools/hdr_pin.json), downloaded
                                       from HDR's GitHub page, checked (SHA-256) and installed
    os_mods.py hdr-check               whether the installed HDR differs from the pinned one, no network (RESULT: installed,
                                       latest = the pinned version, newer = an update is due, delta, size)
    os_mods.py hdr-update              install the pinned version (RESULT: updated, version), then apply
    os_mods.py hdr-setup               ARCropolis' HDR workspace made (HDR's folders alone), not made the active one: the
                                       launcher's Settings > Mods > HDR turned on (applies first when HDR isn't shown yet)
    os_mods.py hdr-ready               whether HDR's plugins are ready to start it (RESULT: ready, reason, fix "build" or "turn-on", off)
    os_mods.py hdr-turn-on             the plugins of hdr-ready's "off" run in HDR mode, and stay off in every other start
    os_mods.py hdr-only on|off         the launcher's HDR mode: ARCropolis' HDR workspace (HDR's folders alone) made
                                       the active one, or the one before it again (tools/arc_workspace.py); the
                                       switches and plugins stay as they are (RESULT: changed: applied the first time)
    os_mods.py ultrawide-menu game|dark|off   the main menu made for ultrawide from the player's own files (the game's own,
                                       or the Dark Transparent Menu mod in mods/) and turned on (tools/ultrawide_menu.py;
                                       RESULT: missing, that mod isn't there; menu, the one on now)
    os_mods.py export-list <file>      the installed mods, to share (mods.py export-list)
    os_mods.py export-code             the same list as one line of text to paste (RESULT: code, count, local)
    os_mods.py plan-list <file>        what import-list would do, nothing changed (RESULT: install, already, missing)
    os_mods.py import-list <file>      install a shared list's mods from GameBanana (RESULT: installed,
                                       already, missing, failed); the file may hold a code instead

status prints one JSON object. The others print "LOG ..." lines and a final "RESULT" line.

Every mod's switch is mods/mods.json's "enabled" (tools/mods.py's), which the game's settings menu
(runtime/hle_mod_switch.c, through "switch") changes too. ARCropolis' code patches (the costume-slot
fixes tools/recomp.py builds into the game both ways) have theirs there as well, "code_patches";
absent, they are on while a mod runs (dump/skyline/mods.txt lists one), so the game with no mod runs
its own code. status lists them as a mod named ":code_patches", for the launcher's switch.
"""
import hashlib
import json
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import hdr  # noqa: E402
import mods  # noqa: E402
import skyline  # noqa: E402
import std_plugins  # noqa: E402

ROOT = os.path.dirname(HERE)
CODE = ":code_patches"                      # (runtime/mod_switch.h MOD_SWITCH_CODE)
CODE_TITLE = "ARCropolis code patches"
CODE_ABOUT = ("The game-code fixes ARCropolis makes for costume slots a mod adds (c08 and up). Off: the game's own "
              "code. Counts when the game starts; players online need the same.")


def mods_running(tree):
    """How many mods the game runs: dump/skyline/mods_on.txt's lines (mods.write_on_list), else mods.txt's (the last
    apply's: before every mod was shown to ARCropolis, the turned-on ones)."""
    for name in ("mods_on.txt", "mods.txt"):
        try:
            with open(os.path.join(tree.root, "dump", "skyline", name), encoding="utf-8") as f:
                return sum(1 for line in f if line.strip())
        except OSError:
            continue
    return 0


def quick_switch(tree, log):
    """A switch changed (mods.json saved): ARCropolis' preset made from it at once, as ARCropolis' own menu does - no
    apply, no build. What follows from it (the select screen's merged entries, the online mod set) is applied as the
    game next starts (apply_pending). False: an apply is needed now (a mod not shown to ARCropolis yet)."""
    import arc_workspace
    state = tree.load()
    try:
        if not arc_workspace.write_play(tree, state, lambda t: None):
            return False
        skyline.write_list(tree.root, lambda t: None)   # (a turned-off mod's own named plugin: not run)
        mods.write_on_list(tree, state)
    except Exception as e:
        log(f"ARCropolis' preset: not written ({e}): applying instead")
        return False
    apply_pending(tree)
    return True


def code_patches_on(tree, state=None):
    """The code patches' switch: mods.json's code_patches, else on while a mod runs (mod_switch.h's rule)."""
    state = tree.load() if state is None else state
    setting = state.get("code_patches")
    return setting if isinstance(setting, bool) else mods_running(tree) > 0


def code_patches_shown(tree, state=None):
    """The launcher's switch for the code patches: mods.json's code_patches, else on while a mod is turned on (the next
    start with mods runs it, so the game turns them on). Not the last start's state: a vanilla start runs no mod, and the
    row read OFF after it while the setting was still auto (E2E 0.6.0, 13/12)."""
    state = tree.load() if state is None else state
    setting = state.get("code_patches")
    if isinstance(setting, bool):
        return setting
    return any(isinstance(m, dict) and m.get("enabled") for m in (state.get("mods") or {}).values())


def apply_pending(tree):
    """Ask the game for an apply when it next starts (runtime/hle_mod_switch.c mods_start)."""
    os.makedirs(tree.work, exist_ok=True)
    with open(os.path.join(tree.work, "apply_pending"), "w", encoding="utf-8") as f:
        f.write("the settings menu changed the mods\n")


def set_switches(tree, names, on):
    """mods.json's switches for these names (CODE: the code patches'); whether a mod's changed."""
    state = tree.load()
    changed = False
    if list(names) == ["--all"]:   # (the settings menu's "Turn every mod off")
        names = list(state["mods"])
    only = state.get("hdr_only")
    for name in names:
        if name == CODE:
            state["code_patches"] = bool(on)
            continue
        if name not in state["mods"]:
            raise mods.Error(f"no mod called {name}")
        if on and isinstance(only, dict) and not only.get("workspace") and name not in (only.get("mods") or ()):   # (HDR only: mods.Tree.load keeps it off anyway)
            raise mods.Error(f"{name}: HDR mode runs HDR's mods only. Pick Play in the launcher to play with your mods")
        if on and name in mods.hdr_seen(tree):   # (0.6.2: HDR is a profile of its own; mods.Tree.load turned it off again)
            raise mods.Error("HewDraw Remix isn't one of your mods: it runs on its own with PLAY HDR (the HDR card), "
                             "never with PLAY MODDED")
        changed |= bool(state["mods"][name].get("enabled")) != bool(on)
        state["mods"][name]["enabled"] = bool(on)
    tree.save(state)
    return changed


def log(text):
    print("LOG " + str(text), flush=True)


def result(ok, **extra):
    print("RESULT " + json.dumps({"ok": ok, **extra}), flush=True)
    return 0 if ok else 1


def picture_of(folder):
    """The picture a mod brings in its folder, "" without one."""
    for n in ("preview.webp", "preview.png", "preview.jpg", "preview.jpeg"):
        p = os.path.join(folder, n)
        if os.path.isfile(p):
            return p
    return ""


def thumb_for(folder, name, cache):
    src = picture_of(folder)
    if not src:
        return ""
    dest = os.path.join(cache, mods.safe_name(name) + ".png")
    try:
        if not os.path.exists(dest) or os.path.getmtime(dest) < os.path.getmtime(src):
            from PIL import Image
            im = Image.open(src).convert("RGBA")
            im.thumbnail((128, 128))
            os.makedirs(cache, exist_ok=True)
            im.save(dest)
    except Exception:
        return ""
    return dest


_no_answer = False   # (GameBanana did not answer in this run: url_thumb)


def url_thumb(url, cache, name, fetch=True):
    """The kept small copy of a mod's picture on GameBanana. Without one it is fetched (fetch), but a connection that fails
    once is not tried again for this run's other pictures: the list, and a start of the game, waits for them."""
    global _no_answer
    if not url:
        return ""
    dest = os.path.join(cache, mods.safe_name(name) + ".png")
    try:
        if not os.path.exists(dest) or os.path.getsize(dest) == 0:
            if not fetch or _no_answer:
                return ""
            import certs
            certs.use_system()
            import urllib.error
            import urllib.request
            from PIL import Image
            import io
            req = urllib.request.Request(url, headers={"User-Agent": "OpenSmash"})
            try:
                with urllib.request.urlopen(req, timeout=8) as r:
                    raw = r.read()
            except urllib.error.HTTPError:   # (this picture only)
                return ""
            except OSError:
                _no_answer = True
                return ""
            im = Image.open(io.BytesIO(raw)).convert("RGBA")
            im.thumbnail((128, 128))
            os.makedirs(cache, exist_ok=True)
            im.save(dest)
    except Exception:
        return ""
    return dest


def annotate(tree, m):
    """The row details OpenSmash Mods shows: what the mod is, online safety, new costume slots,
    and whether its code plugin is compiled into the game."""
    folder = os.path.join(tree.mods, m["name"])
    sys.path.insert(0, os.path.join(HERE, "modmanager"))
    import describe
    import packs
    try:
        m["about"] = describe.describe(folder) or ""
    except Exception:
        m["about"] = ""
    try:
        m["kind"] = describe.kind(folder)
    except Exception:
        m["kind"] = ""
    try:
        m["online"] = (packs.online_safety(folder) or {}).get("level") or ""
    except Exception:
        m["online"] = ""
    m["new_slots"] = False
    cfg = os.path.join(folder, "config.json")
    if os.path.exists(cfg):
        try:
            with open(cfg, encoding="utf-8-sig") as f:
                c = json.load(f)
            m["new_slots"] = bool(c.get("new-dir-infos") or c.get("new-dir-infos-base"))
        except (OSError, ValueError):
            pass
    m["code"] = ""
    rels = mods.plugins(folder)
    if rels:
        try:
            plugs = skyline.plugin_state(tree.root, m["name"], rels)
            m["code"] = "waiting" if any(not p.get("built") for p in plugs) else "built"
        except Exception:
            m["code"] = "waiting"


def _describe():
    sys.path.insert(0, os.path.join(HERE, "modmanager"))
    import describe
    return describe


def annotate_groups(data):
    """Fill group / part / pick / variant on listing mods (and return pick group keys)."""
    describe = _describe()
    keys = describe.groups(data["mods"])
    picks = describe.pick_groups(data["mods"], keys)
    titles = {}
    for m in data["mods"]:
        key = keys.get(m["name"])
        if not key:
            continue
        m["group"] = key
        m["part"] = describe.part_label(m["name"], m.get("title"))
        if key in picks:
            m["pick"] = True
            m["variant"] = describe.variant_label(m["name"], m.get("title"), m["part"])
        title = (m.get("title") if key.startswith("gb:") else None) or m["name"].split(" - ", 1)[0]
        titles.setdefault(key, {"title": title, "image": ""})
        titles[key]["image"] = titles[key]["image"] or m.get("image") or ""
    return keys, picks, titles


def picks_possible(tree, names):
    """Whether turning these mods on can touch a pick group (a UI color pack) - from the launcher's last status
    (build/work/modstatus.json, which marks each pack's parts "pick"). normalize_picks walks every mod's files (a few
    seconds), so a mod known not to be a pack's part is turned on without it. Unknown (no status, a mod not in it):
    possible."""
    try:
        with open(os.path.join(tree.root, "build", "work", "modstatus.json"), encoding="utf-8") as f:
            known = {m.get("name"): m for m in json.load(f).get("mods", []) if isinstance(m, dict)}
    except (OSError, ValueError, AttributeError):
        return True
    return any(n not in known or known[n].get("pick") for n in names)


def normalize_picks(tree, prefer=None):
    """Only one part of a pick group (UI color pack) stays on. prefer: names just turned on."""
    describe = _describe()
    state = tree.load()
    listing = mods.listing(tree)
    keys = describe.groups(listing["mods"])
    picks = describe.pick_groups(listing["mods"], keys)
    if not picks:
        return False
    prefer = set(prefer or ())
    changed = False
    by = {}
    for m in listing["mods"]:
        k = keys.get(m["name"])
        if k in picks:
            by.setdefault(k, []).append(m["name"])
    for names in by.values():
        on = [n for n in names if state["mods"].get(n, {}).get("enabled")]
        if len(on) <= 1:
            continue
        keep = next((n for n in on if n in prefer), None) or on[-1]
        for n in on:
            if n != keep:
                state["mods"][n]["enabled"] = False
                changed = True
    if changed:
        tree.save(state)
    return changed


def status(tree, fetch=True):
    """What the launcher's Mods page shows. fetch=False (status --no-fetch): nothing is asked of the internet."""
    try:   # (an HDR replace that was stopped half way put right first: tools/hdr.py JOURNAL)
        if os.path.isfile(hdr.journal_path(tree)) and not hdr._job_running(tree):
            hdr.recover(tree)
    except Exception:
        pass
    try:   # (ARCropolis' own menu turned mods on or off: the launcher shows them so, and the game applies them as it starts)
        if mods.read_back_switches(tree, lambda t: None):
            apply_pending(tree)
    except Exception:
        pass
    data = mods.listing(tree)
    cache = os.path.join(tree.root, "build", "work", "modthumbs")
    for m in data["mods"]:
        m["thumb"] = thumb_for(os.path.join(tree.mods, m["name"]), m["name"], cache)
        m["picture"] = picture_of(os.path.join(tree.mods, m["name"]))   # (whole: the Avalonia launcher shows it large)
        annotate(tree, m)
    keys, picks, titles = annotate_groups(data)
    for key, g in titles.items():
        g["thumb"] = url_thumb(g["image"], cache, key, fetch) or next(
            (m["thumb"] for m in data["mods"] if m.get("group") == key and m.get("thumb")), "")
    for m in data["mods"]:
        g = titles.get(m.get("group", ""))
        if g:
            m["group_title"] = g["title"]
            m["group_thumb"] = g["thumb"]
    with skyline.cached_inlining_only():   # (the page never waits on the compiler: the build asks it)
        data["needs_build"] = skyline.game_link_reason(tree.root) or ""
        # (a hook of a plugin that's on is not in the game yet: the launcher offers no PLAY ANYWAY then)
        data["must_update"] = bool(data["needs_build"]) and skyline.hooks_need_update(tree.root)
    # (Play without mods asks only for this one: 30 mods turned on but not built don't hold up the plain game)
    data["needs_build_vanilla"] = data["needs_build"] and (skyline.game_link_reason(tree.root, mods=False) or "")
    data["needs_refresh"] = skyline.plugin_refresh_reason(tree.root) or ""
    plugins = []
    folder = std_plugins.folder(tree.root)
    for name, (version, _url, _member, _sha, source, run) in std_plugins.PLUGINS.items():
        plugins.append({
            "name": name,
            "version": version,
            "fetched": os.path.exists(os.path.join(folder, name)),
            "status": run,
            "source": source,
        })
    # Custom plugins the user dropped into skyline/plugins: not part of the standard list.
    known = {p["name"] for p in plugins}
    if os.path.isdir(folder):
        for name in sorted(os.listdir(folder)):
            if not name.lower().endswith(".nro") or name in known:
                continue
            plugins.append({
                "name": name,
                "version": "",
                "fetched": True,
                "status": "runs",
                "source": "custom",
            })
    data["plugins"] = plugins
    try:
        data["hdr"] = hdr.status(tree)
    except Exception:
        data["hdr"] = {"installed": None, "on": False, "only": False}
    data["mods"].append({"name": CODE, "title": CODE_TITLE, "enabled": code_patches_shown(tree), "files": 0, "about": CODE_ABOUT,
                         "online": "same", "code": "", "new_slots": False})
    print(json.dumps(data), flush=True)
    return 0


def play_set(tree, req):
    """PLAY MODDED's switches, in one go (2026-12-22): the entry's set made mods.json's, its ARCropolis workspace the active
    one, and whether an apply is due. req: {"preset": id or null (All my mods), "mods": [folder...] or null (as they are),
    "code": true | false | "clear" | "keep", "base": [folder...] or null}. Answers "missing" (a preset's mods no longer
    installed: nothing changed then), "before" and "code_before" (the set until now), "on", "needs_apply".
    The launcher compared the preset with its own list on screen before, and that list could be the one from before
    ARCropolis turned every mod on: nothing seemed to differ, and the preset started with every mod."""
    import arc_workspace
    try:
        mods.read_back_switches(tree, log)
    except Exception as e:
        log(f"ARCropolis' menu's switches: not read: {e}")
    state = tree.load()
    hdr_own = set(mods.hdr_seen(tree))
    installed = [n for n in state["order"] if n not in hdr_own]
    before = [n for n in installed if state["mods"][n].get("enabled")]
    code_before = state.get("code_patches")
    want = req.get("mods")
    pid = req.get("preset")
    if want is not None:
        missing = [n for n in want if n not in installed]
        if missing and pid:
            return result(True, missing=missing, before=before, code_before=code_before, on=before, needs_apply=False)
        want = set(want)
        for n in installed:
            state["mods"][n]["enabled"] = n in want
    code = req.get("code", "keep")
    if isinstance(code, bool):
        state["code_patches"] = code
    elif code == "clear":
        state.pop("code_patches", None)
    on = [n for n in installed if state["mods"][n].get("enabled")]
    if on != before or state.get("code_patches") != code_before:
        tree.save(state)
    if on != before and picks_possible(tree, on):
        normalize_picks(tree, prefer=on)
        state = tree.load()
        on = [n for n in installed if state["mods"][n].get("enabled")]
    if mods.every_mod_shown(tree):
        try:
            arc_workspace.activate_preset(tree, pid, req.get("base"), log)
        except Exception as e:
            log(f"ARCropolis' workspaces: not switched: {e}")
    ready = mods.reapply(tree, log)
    try:
        arc_workspace.remember_seen(tree.root)
    except Exception as e:
        log(f"ARCropolis' mod cache: not written: {e}")
    mods.note_launch(tree, "mods", mods.on_mods(state))
    log("the last apply is still good for these mods" if ready else "an apply is due for these mods")
    return result(True, missing=[], before=before, code_before=code_before, on=on, needs_apply=not ready)


def start_apply(tree):
    """What a start with mods needs (the launcher has switched mods.json already): ARCropolis' own workspace the active one,
    then only what a Vanilla or an HDR start replaced put back where the last apply is still good for these mods
    (mods.reapply: a moment), else an apply. Whether one was needed."""
    import arc_workspace
    try:
        mods.read_back_switches(tree, log)
        if mods.every_mod_shown(tree):
            arc_workspace.activate_preset(tree, None, None, log)
    except Exception as e:
        log(f"ARCropolis' workspaces: not switched: {e}")
    if picks_possible(tree, mods.on_mods(tree.load())):
        normalize_picks(tree)
    ready = mods.reapply(tree, log)
    if ready:
        log("the last apply is still good for these mods")
    else:
        mods.apply(tree, log)
    try:
        arc_workspace.remember_seen(tree.root)
    except Exception as e:
        log(f"ARCropolis' mod cache: not written: {e}")
    mods.note_launch(tree, "mods", mods.on_mods(tree.load()))
    return not ready


CHECK_CACHE = 1


def _check_key(tree, with_mods, plugins):
    """What playcheck's answer depends on: the program, its sources' newest file, the plugins and the lists they go by.
    plugins: the turned-on mods' plugin files, as the last full check found them."""
    root = tree.root

    def when(path):
        try:
            st = os.stat(path)
            return [st.st_size, st.st_mtime_ns]
        except OSError:
            return None

    def folder(path):
        try:
            with os.scandir(path) as it:
                return sorted([e.name, e.stat().st_size, e.stat().st_mtime_ns] for e in it if e.is_file())
        except OSError:
            return None
    newest, count = 0, 0
    stack = [os.path.join(root, "runtime"), os.path.join(root, "tools")]
    while stack:
        with os.scandir(stack.pop()) as it:
            for e in it:
                if e.is_dir(follow_symlinks=False):
                    if not e.name.startswith((".", "__pycache__")):
                        stack.append(e.path)
                elif not e.name.endswith(".pyc"):
                    count += 1
                    newest = max(newest, e.stat().st_mtime_ns)
    sky = os.path.join(root, "dump", "skyline")
    lists = []
    for n in ("patches.txt", "hooks.txt", "plugin_dlls.txt", "plugins.txt", "plugins.json", "skip.txt"):
        try:
            with open(os.path.join(sky, n), "rb") as f:
                lists.append(hashlib.sha1(f.read()).hexdigest())
        except OSError:
            lists.append(None)
    state = tree.load()
    on = mods.on_mods(state)
    return hashlib.sha1(json.dumps([
        CHECK_CACHE, bool(with_mods), when(skyline.program(root) or ""), newest, count, lists,
        when(os.path.join(sky, "patches.txt")), folder(os.path.join(root, "skyline", "plugins")),
        folder(os.path.join(root, "build", "plugins")), when(os.path.join(root, "build", "rt", "nro_table.c")),
        [[n, when(os.path.join(tree.mods, n))] for n in on], [[p, when(os.path.join(tree.mods, p))] for p in plugins],
    ]).encode()).hexdigest()


def _check_path(tree, with_mods):
    return os.path.join(tree.root, "build", "work", "playcheck_mods.json" if with_mods else "playcheck.json")


def playcheck_kept(tree, with_mods):
    """The last check's answer when nothing it looked at changed (kept only when nothing was due), or None."""
    try:
        with open(_check_path(tree, with_mods), encoding="utf-8") as f:
            kept = json.load(f)
        return kept["answer"] if kept["key"] == _check_key(tree, with_mods, kept["plugins"]) else None
    except (OSError, ValueError, KeyError, TypeError):
        return None


def playcheck_keep(tree, with_mods, answer):
    path = _check_path(tree, with_mods)
    try:
        if any(answer.values()):   # (something is due: asked again at the next start)
            if os.path.exists(path):
                os.remove(path)
            return
        plugins = sorted(f"{n}/{rel}".replace(os.sep, "/") for n in mods.on_mods(tree.load()) for rel in mods.plugins(os.path.join(tree.mods, n)))
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"key": _check_key(tree, with_mods, plugins), "plugins": plugins, "answer": answer}, f)
    except OSError:
        pass


def playcheck(tree, with_mods):
    """What Play needs to know before the game starts, and nothing more (2026-12-07): whether the game program must
    be linked again (needs_build, needs_build_vanilla), whether a moveset plugin must be refreshed (needs_refresh), and
    with --mods the turned-on mods whose code plugin is not built in yet (waiting: their titles). status gives all of
    it too, but reads every mod's folder for the launcher's list - descriptions, online safety, pictures: ~5 s of a
    75-mod install at every Play, the owner's timing."""
    try:   # (ARCropolis' own menu turned mods on or off, as status takes them)
        if mods.read_back_switches(tree, lambda t: None):
            apply_pending(tree)
    except Exception:
        pass
    kept = playcheck_kept(tree, with_mods)
    if kept is not None:
        print(json.dumps(kept), flush=True)
        return 0
    data = {}
    with skyline.cached_inlining_only():
        data["needs_build"] = skyline.game_link_reason(tree.root) or ""
    data["needs_build_vanilla"] = data["needs_build"] and (skyline.game_link_reason(tree.root, mods=False) or "")
    data["needs_refresh"] = skyline.plugin_refresh_reason(tree.root) or ""
    waiting = []
    if with_mods:
        state = tree.load()
        for name in state["order"]:
            m = state["mods"].get(name) or {}
            if not m.get("enabled"):
                continue
            rels = mods.plugins(os.path.join(tree.mods, name))
            try:
                if rels and any(not p.get("built") for p in skyline.plugin_state(tree.root, name, rels)):
                    waiting.append(m.get("title") or name)
            except Exception:
                pass
    data["waiting"] = waiting
    playcheck_keep(tree, with_mods, data)
    print(json.dumps(data), flush=True)
    return 0


def recomp_busy(root=None):
    """A game build of THIS install running now (recomp.py all on this folder's tree). Any python.exe with
    "recomp.py" and " all " used to count, so another install's build, or a build left running by a launcher
    that was closed, kept saying "already being built" for ever (a player's report, 2026-11-11)."""
    root = os.path.normcase(os.path.abspath(root or ROOT))
    try:
        out = subprocess.check_output(
            ["powershell", "-NoProfile", "-Command",
             "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | ForEach-Object { $_.CommandLine }"],
            text=True, timeout=20, stderr=subprocess.DEVNULL)
    except (OSError, subprocess.SubprocessError):
        return False
    return any(recomp_line_busy(line, root) for line in out.splitlines())


def recomp_line_busy(line, root):
    """Whether one process's command line is a game build of the install at root."""
    low = os.path.normcase(line.replace("/", os.sep))
    return "recomp.py" in low and " all " in low and root in low


def standard_wanted(tree):
    """Whether a build of the game fetches the standard plugins that are missing: when something here can use them. Else it
    builds what the folder has (Linux: "Update the game" put five plugins nobody asked for into a game without mods)."""
    folder = std_plugins.folder(tree.root)
    own = os.path.isdir(folder) and any(n.lower().endswith(".nro") and n not in std_plugins.PLUGINS for n in os.listdir(folder))
    return skyline.standard_needed(tree.root) or own or bool(hdr.installed(tree))


def fetch_plugins(tree, every, log, missing=True):
    """missing False: only those that are an older release than the one pinned"""
    old = set(std_plugins.outdated(tree.root))   # (0.6.2: an older release - Smashline 1.6 - fetched again too)
    for name, plugin in std_plugins.PLUGINS.items():
        if plugin[5] != "runs":
            continue
        have = os.path.exists(os.path.join(std_plugins.folder(tree.root), name))
        if name in old:
            log(f"{name}: an older release than OpenSmash's {plugin[0]}: fetching {plugin[0]}")
        if every or missing and not have or name in old:
            try:
                std_plugins.fetch(tree.root, name, log)
            except SystemExit as e:   # (std_plugins.fetch says a refused download this way)
                raise mods.Error(str(e)) from None
            except OSError as e:
                if name in old:
                    raise mods.Error(f"{name} {plugin[0]} could not be downloaded ({e}): HDR needs it. "
                                     "Check the connection and press UPDATE PLUGINS again") from None
                raise


def main(argv):
    tree = mods.Tree(ROOT)
    cmd = argv[1] if len(argv) > 1 else "status"
    try:
        if cmd == "status":
            return status(tree, fetch="--no-fetch" not in argv[2:])
        if cmd == "playcheck":   # (--mods: the turned-on mods' plugins too)
            return playcheck(tree, "--mods" in argv)
        if cmd in ("enable", "disable"):
            if len(argv) < 3:
                raise mods.Error("name the mod's folder")
            changed = set_switches(tree, argv[2:], cmd == "enable")
            if cmd == "enable" and picks_possible(tree, [n for n in argv[2:] if n != CODE]):
                changed = normalize_picks(tree, prefer=[n for n in argv[2:] if n != CODE]) or changed
            if changed and quick_switch(tree, log):   # (ARCropolis' preset, at once: mods.every_mod_shown)
                log(f"{', '.join(n for n in argv[2:] if n != CODE)}: {'on' if cmd == 'enable' else 'off'} "
                    "(ARCropolis' switch: no rebuild; the select screen follows as the game starts)")
            elif changed or CODE not in argv[2:]:
                mods.apply(tree, log)
            else:
                log(f"{CODE_TITLE}: {'on' if cmd == 'enable' else 'off'} (counts when the game starts)")
            return result(True)
        if cmd == "switch":
            if len(argv) < 4 or argv[-1] not in ("on", "off"):
                raise mods.Error("switch <folder>... on|off")
            changed = set_switches(tree, argv[2:-1], argv[-1] == "on")
            if argv[-1] == "on" and picks_possible(tree, [n for n in argv[2:-1] if n != CODE]):
                changed = normalize_picks(tree, prefer=[n for n in argv[2:-1] if n != CODE]) or changed
            if changed and not quick_switch(tree, log):
                apply_pending(tree)
            log(f"{', '.join(CODE_TITLE if n == CODE else n for n in argv[2:-1])}: {argv[-1]} (counts when the game starts)")
            return result(True)
        if cmd == "play-set":   # (the launcher's PLAY MODDED: a JSON file, play_set)
            if len(argv) < 3:
                raise mods.Error("play-set <request.json>")
            with open(argv[2], encoding="utf-8-sig") as f:
                return play_set(tree, json.load(f))
        if cmd == "ultrawide-menu":   # (the launcher's Settings > Graphics > Ultrawide main menu)
            import ultrawide_menu
            if len(argv) < 3 or argv[2] not in ("game", "dark", "off"):
                raise mods.Error("ultrawide-menu game|dark|off")
            try:
                changed = ultrawide_menu.choose(tree, argv[2], log)
            except ultrawide_menu.Error as e:
                if str(e) == "NO_DARK_MENU":
                    return result(True, missing=True, menu=ultrawide_menu.chosen(tree))
                raise mods.Error(str(e))
            if changed and not quick_switch(tree, log):   # (a folder new to ARCropolis)
                mods.apply(tree, log)
            return result(True, missing=False, menu=ultrawide_menu.chosen(tree))
        if cmd == "presets-sync":   # (the launcher's presets changed: ARCropolis' workspaces follow)
            import arc_workspace
            mods.read_back_switches(tree, log)
            names = arc_workspace.sync_presets(tree, log) if mods.every_mod_shown(tree) else {}
            return result(True, workspaces=len(names))
        if cmd == "apply" and "--start" in argv:   # (the launcher's Play Modded: the last apply's work, if it is still good)
            return result(True, needed=start_apply(tree))
        if cmd == "apply":
            if "--play" not in argv or picks_possible(tree, mods.on_mods(tree.load())):   # (--play: play-set checked them)
                normalize_picks(tree)
            mods.apply(tree, log)
            return result(True)
        if cmd == "vanilla":
            mods.play_vanilla(tree, log)
            return result(True)
        if cmd == "hdr-install":
            if len(argv) < 3:
                raise mods.Error("name HDR's switch-package: its zip, or the folder it was unpacked to")
            st = hdr.install(tree, argv[2], log)
            return result(True, version=st["installed"])
        if cmd == "hdr-download":
            last = [-1]

            def progress(done, total=1):
                pct = int(done * 100 / total) if total else 0
                if pct != last[0]:
                    last[0] = pct
                    log(f"percent {pct}")
            st = hdr.download(tree, progress, log)
            return result(True, version=st["installed"])
        if cmd == "hdr-check":   # (the launcher: the pinned HDR to offer, tools/hdr_pin.json)
            try:
                return result(True, **hdr.check(tree))
            except hdr.Error as e:   # (offline, say: nothing to offer, the game starts)
                return result(True, newer=False, reason=str(e))
        if cmd == "hdr-update":
            last = [-1]

            def progress(done, total=1):
                pct = int(done * 100 / total) if total else 0
                if pct != last[0]:
                    last[0] = pct
                    log(f"percent {pct}")
            updated = hdr.update(tree, progress, log)
            if updated:
                normalize_picks(tree)
                mods.apply(tree, log)
                if mods.hdr_mode(tree.load()):
                    import arc_workspace
                    arc_workspace.activate(tree.root, True, log)
            return result(True, updated=updated, version=hdr.installed(tree))
        if cmd == "hdr-setup":   # (the launcher's Settings > Mods > HDR turned on: its workspace made, not made active)
            if hdr.make_workspace(tree, log):
                normalize_picks(tree)
                mods.apply(tree, log)
                hdr.make_workspace(tree, log)
            return result(True, version=hdr.installed(tree))
        if cmd == "hdr-ready":   # (0.6.2, before every HDR start: its plugins ready, or why not - the launcher builds then)
            why = hdr.plugins_reason(tree) or {}
            if hdr.installed(tree):
                hdr.menu_files(tree, log)
            return result(True, ready=not why, reason=why.get("reason", ""), fix=why.get("fix", ""), off=why.get("off", []))
        if cmd == "hdr-turn-on":   # (the player's yes: a plugin HDR needs, turned off by hand, on for HDR alone)
            return result(True, on=hdr.turn_on(tree, log))
        if cmd == "hdr-only":
            if len(argv) < 3 or argv[2] not in ("on", "off"):
                raise mods.Error("hdr-only on|off")
            changed = hdr.set_only(tree, argv[2] == "on", log)   # (ARCropolis' workspace switched: tools/arc_workspace.py)
            if changed:   # (the first time, or HDR's files changed: shown to ARCropolis, then its workspace made active)
                normalize_picks(tree)
                mods.apply(tree, log)
                import arc_workspace
                arc_workspace.activate(tree.root, argv[2] == "on", log)
            return result(True, changed=changed)
        if cmd in ("install", "update"):
            if len(argv) < (3 if cmd == "install" else 4):
                raise mods.Error("name the GameBanana mod")
            file_id = argv[3] if len(argv) > 3 and argv[3] else None
            last = [0.0, -1]

            def progress(done, total):
                if total:
                    pct = min(85, int(done * 85 / total))
                else:
                    # No length from the server: still move, one step per 2 MB.
                    pct = min(84, int(done / (2 << 20)))
                now = time.time()
                if pct == last[1]:
                    return
                if pct < 85 and now - last[0] < 0.3:
                    return
                last[0], last[1] = now, pct
                log(f"percent {pct}")

            if cmd == "update":
                names = mods.gamebanana_update(tree, argv[3:], argv[2], progress)
            else:
                names = mods.gamebanana_install(tree, argv[2], file_id, progress)
            # Color packs unpack to many folders: keep one on so they don't all fight over ui/.
            normalize_picks(tree, prefer=names[:1] if names else None)
            log("percent 92")
            mods.apply(tree, log)
            log("percent 100")
            log("installed: " + ", ".join(names))
            return result(True, names=names)
        if cmd == "add":   # (what the player has on this PC: downloaded files as they are, or folders)
            if len(argv) < 3:
                raise mods.Error("name the mod's file or folder")
            names, failed = [], []
            for path in argv[2:]:   # (one that can't be read doesn't keep the others out)
                try:
                    names += mods.install(tree, path)
                    log("installed: " + os.path.basename(path))
                except mods.Error as e:
                    failed.append(str(e))
            if names:
                normalize_picks(tree, prefer=names[:1])
                mods.apply(tree, log)
            if failed:
                raise mods.Error("\n".join(failed))
            return result(True, names=names)
        if cmd == "remove":
            if len(argv) < 3:
                raise mods.Error("name the mod's folder")
            if CODE in argv[2:]:
                raise mods.Error(f"{CODE_TITLE} are part of the game: turn them off instead")
            targets = []
            for name in argv[2:]:
                # (the name alone says that it is a folder of mods/: one that is a link to elsewhere is a mod too, and
                # only the link is taken out, mods.remove_folder. Windows drops dots and spaces at a name's end)
                if not name.strip(" .") or "/" in name or "\\" in name or os.path.splitdrive(name)[0]:
                    raise mods.Error(f"invalid mod folder name: {name!r}")
                targets.append(os.path.join(tree.mods, name))
            for path in targets:
                mods.remove_folder(path)
            tree.save(tree.load())
            mods.apply(tree, log)
            return result(True)
        if cmd == "remove-id":
            if len(argv) < 3:
                raise mods.Error("name the GameBanana id")
            state = tree.load()
            want = str(argv[2])
            # (every folder that came with it: one download can hold many)
            names = [n for n, m in state["mods"].items() if want in (str(m.get("gamebanana", "")), m.get("gamebanana_item"))]
            if not names:
                raise mods.Error("that mod is not installed")
            return main([argv[0], "remove", *names])
        if cmd == "fetch":
            fetch_plugins(tree, "--again" in argv, log)
            return result(True)
        if cmd == "refresh":
            skyline.sync(tree.root, log, skyline.build_jobs())
            skyline.cache_mod_plugins(tree.root, skyline.build_jobs(), log)
            skyline.probe_and_apply(tree.root, log)
            # (the test start listed the plugins' hooks: one that is not in the game needs the update, and "refreshed"
            # alone read as if all was done)
            if not skyline.hooks_need_update(tree.root):
                return result(True)
            log("a plugin's hook is not in the game yet: updating the game")
            cmd = "build"
        if cmd == "build":
            if recomp_busy():
                raise mods.Error("plugins are already being built into the game")
            fetch_plugins(tree, False, log, missing=standard_wanted(tree))
            code = skyline.build(tree.root, skyline.build_jobs(), log)
            if code:
                raise mods.Error("the plugin build stopped")
            try:   # (0.6.2: what this build could not clear isn't asked for again at every HDR start: hdr.plugins_reason)
                hdr.note_build(tree)
            except Exception as e:
                log(f"HDR: its plugins' state not noted: {e}")
            return result(True)
        if cmd == "conflicts":   # (TRLLZR's mod manager ideas, NOTICE.md; mods.py does the work)
            found = mods.conflicts(tree)
            log(f"{len(found)} file(s) changed by more than one turned-on mod")
            return result(True, conflicts=found)
        if cmd == "updates":
            found = mods.updates(tree)
            state = tree.load()
            for u in found:   # (the page to install the newer file from: install <gamebanana> <file_id>)
                u["gamebanana"] = str(state["mods"].get(u["name"], {}).get("gamebanana", ""))
            log(f"{len(found)} mod(s) with a newer file on GameBanana")
            return result(True, updates=found)
        if cmd == "export-code":
            state = tree.load()
            rows = [dict(state["mods"][n], name=n) for n in mods.players_mods(tree, state)]
            return result(True, code=mods.list_code(rows), count=len(rows),
                          local=[m.get("title") or m["name"] for m in rows if not m.get("gamebanana")])
        if cmd in ("export-list", "import-list", "plan-list"):
            if len(argv) < 3:
                raise mods.Error("name the list file")
            if cmd == "plan-list":
                return result(True, **mods.plan_list(tree, argv[2]))
            if cmd == "export-list":
                written = mods.export_list(tree, argv[2])
                log(f"{len(written)} mods written to {argv[2]}")
                # (local: the mods with no GameBanana source - a friend's launcher cannot download those)
                return result(True, count=len(written),
                              local=[m.get("title") or m["name"] for m in written if not m.get("gamebanana")])
            got = mods.import_list(tree, argv[2], log)
            normalize_picks(tree)
            mods.apply(tree, log)
            return result(True, **got)
        raise mods.Error(f"unknown command {cmd}")
    except (mods.Error, hdr.Error) as e:
        if cmd in ("status", "playcheck"):
            print(json.dumps({"error": str(e)}), flush=True)
            return 1
        return result(False, error=str(e))
    except SystemExit as e:
        return result(False, error=str(e))
    except (OSError, Exception) as e:
        if cmd in ("status", "playcheck"):
            print(json.dumps({"error": str(e)}), flush=True)
            return 1
        return result(False, error=str(e))


if __name__ == "__main__":
    sys.exit(main(sys.argv))
