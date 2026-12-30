#!/usr/bin/env python3
"""OpenSmash on a Mac in one go: what Install OpenSmash.command runs (the macOS counterpart of
OpenSmash.exe, tools/install_opensmash.ps1, and of tools/linux/install_linux.py, whose
platform-neutral helpers it uses: the update, the downloads, the folder checks).

Usage: Install OpenSmash.command [--game <dir>] [--keys <dir>] [--firmware <dir> | --no-firmware] [--online-name <name>]
                                   [--jobs N] [--skip-build] [--no-update] [--no-wizard] [--no-launcher] [--keep-launcher]
                                   [--yes] [--dry-run]

  1. update     the newest OpenSmash from GitHub (the BRANCH below): a git checkout of it is
                pulled; a ZIP download gets the files of the newer commit (tools/source_version.txt
                says which commit it is), then this installer starts again as the new version
  2. this Mac   Apple silicon (not under Rosetta), macOS 14 or newer, the memory, the free space,
                and whether the folder is somewhere awkward (iCloud Drive, Downloads, a disk that
                is not APFS)
  3. tools      Apple's Command Line Tools (clang, the macOS SDK, git): when they are missing,
                macOS's own window installs them (xcode-select --install) and this waits
  4. Python     a Python of OpenSmash's own in deps/venv, with requirements.txt
  5. SDL3       deps/SDL3/SDL3.framework, out of the newest SDL3-<version>.dmg of SDL's releases
                on GitHub, checked against the SHA-256 the release lists (window, pads, sound);
                then tools/build_game.py --check tries everything the build needs
  6. your files the folders with the game, the keys and the firmware (found in Ryujinx's and in
                yuzu's forks' folders), the name other players see online, and the options: in
                dialogs, or with --no-wizard in this window. The firmware is optional, for your
                console's own fonts: without it the game uses the open fonts of
                third_party/fonts_open (no Chinese, Japanese or Korean text)
  7. build      tools/build_game.py with those folders, kept awake (caffeinate): the game's
                program, fonts, data, DLC and fighters, then build-mac/OpenSmash.app, which
                compiles the whole game the first time
  8. launchers  Play SSBU in ~/Applications (and on the Desktop): it starts the game
  9. firewall   only when the Application Firewall is on: a rule letting the game take incoming
                connections (hosting a private room), with an administrator's password

A step whose result is there already is skipped, so running it again carries on where it stopped.
--yes takes the folders found (or given) without asking; --dry-run says what each step would do.
"""
import argparse
import hashlib
import json
import os
import platform
import plistlib
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, "tools", "linux"))
sys.path.insert(1, os.path.join(ROOT, "tools", "mac"))
import icon as icon_file  # noqa: E402
import install_linux as il  # noqa: E402  (the update, download and folder helpers)

# Updates come from this repository's main branch.
# SSBU_UPDATE_BRANCH names another, for testing one.
BRANCH = os.environ.get("SSBU_UPDATE_BRANCH") or "main"
DEPS = il.DEPS
VENV = il.VENV
DOWNLOADS = os.path.join(DEPS, "downloads")
SDL_DIR = os.path.join(DEPS, "SDL3")
FRAMEWORK = os.path.join(SDL_DIR, "SDL3.framework")
APP = os.path.join(ROOT, "build-mac", "OpenSmash.app")   # the game (tools/mac/build_mac.py)
STEPS = 9
MIN_MACOS = (14, 0)
MIN_SDK = (15, 0)   # (the oldest macOS SDK the runtime compiles with: tools/mac/toolchain.py's MIN_SDK)
# The free space a setup needs, as the Windows installer counts it (install_opensmash.ps1 Get-SetupNeedGb): 8 GB with "Save disk
# space" on (the default: the game's data read in place), about 6 of them in use at the worst moment. Off: a decrypted copy of
# the game too, and nothing given back. SLOW: clang writes and compiles all of the C (SSBU_OCC=0).
NEED_DISK_GB, NEED_DISK_COPY_GB, NEED_DISK_SLOW_GB = 8, 40, 6
# (an update, the game's data there already: the new program beside the old one, its texts and shaders, some 2.5 at the worst
# moment; SLOW: the C and its objects as well)
NEED_DISK_READY_GB, NEED_DISK_READY_SLOW_GB = 3, 12
NEED_DISK_SWAP_GB, SWAP_RAM_GB = 2, 12   # (and more on a Mac with less memory than that, whose swap file grows on this disk meanwhile: an estimate)
MIN_RAM_GB = 8
SDL_RELEASES = "https://api.github.com/repos/libsdl-org/SDL/releases?per_page=30"
SDL_FALLBACK = {"version": "3.4.18", "name": "SDL3-3.4.18.dmg",   # when GitHub's API cannot be read
                "url": "https://github.com/libsdl-org/SDL/releases/download/release-3.4.18/SDL3-3.4.18.dmg",
                "sha256": "c1adf3da91108dbc3e4205da5dacebc203085d283fa89e86eb2c889abd03a853"}
SDL_IN_DMG = os.path.join("SDL3.xcframework", "macos-arm64_x86_64", "SDL3.framework")
FIREWALL = "/usr/libexec/ApplicationFirewall/socketfilterfw"
LAUNCHER_NAME = "Play SSBU"
LAUNCHER_ID = "io.github.sno2207.windowsmash.play"
LAUNCHERS = ["Install OpenSmash.command", "Install WindowSmash.command", "Play SSBU.command", "launchers/Play SSBU Offline.command",
             "launchers/Host SSBU Netplay.command", "launchers/Join SSBU Netplay.command",
             "launchers/Unlock All Fighters.command", "launchers/Build OpenSmash.command",
             "Mods.command", "launchers/OpenSmash Mods.command", "launchers/Uninstall OpenSmash Mods.command",
             "launchers/Import Miis.command", "OpenSmash Launcher.command", "tools/mac/launch.sh",
             "tools/mac/rebuild-all.command", "Build Launcher macOS.command"]
EMULATORS = ("yuzu", "eden", "sudachi", "citron", "suyu", "torzu")   # yuzu and the forks with its layout
SSBU_TITLES = "01006a800016"   # (Super Smash Bros. Ultimate's title ids: the game's, its update's and DLC's)
NAME_MAX = 32   # (as the Windows setup window's box)
TITLE = "OpenSmash setup"
OPTION_LAUNCHER = "Put Play SSBU in ~/Applications (your own Applications folder) and on the Desktop"
OPTION_FIREWALL = "Let the game through the Application Firewall (asks for your password)"

Stop = il.Stop
step, info, would, read_text = il.step, il.info, il.would, il.read_text


class NoDialogs(Exception):
    """osascript could not show a window (no screen to show it on: over ssh, say)."""


# ---- what the steps decide by (tested in tests/test_mac_installer.py) ------------------------------
def macos_version(text):
    """(major, minor) from sw_vers -productVersion's answer ("14.6.1"), or None."""
    m = re.match(r"\s*(\d+)(?:\.(\d+))?", text or "")
    return (int(m.group(1)), int(m.group(2) or 0)) if m else None


def mac_folder_candidates(home, app_support, data_home, config_home, game_dirs=()):
    """Where the emulators keep keys, firmware and games on a Mac, most likely first: Ryujinx (and
    Ryubing, which keeps its folder name) in Application Support, with the folders it plays games
    from (game_dirs: Ryujinx plays a game from where it is, rather than installing it); yuzu and
    the forks with its layout, in Application Support or ~/.local/share; Ryujinx's older
    ~/.config/Ryujinx; ~/.switch for keys."""
    keys, firmware, game = [], [], []
    ryujinx = os.path.join(app_support, "Ryujinx")
    keys.append(os.path.join(ryujinx, "system"))
    firmware.append(os.path.join(ryujinx, "bis", "system", "Contents", "registered"))
    game += list(game_dirs)
    game.append(os.path.join(ryujinx, "bis", "user", "Contents", "registered"))
    game.append(os.path.join(ryujinx, "sdcard", "Nintendo", "Contents", "registered"))
    for d in [os.path.join(top, name) for top in (app_support, data_home) for name in EMULATORS]:
        keys.append(os.path.join(d, "keys"))
        firmware.append(os.path.join(d, "nand", "system", "Contents", "registered"))
        game.append(os.path.join(d, "nand", "user", "Contents", "registered"))
        game.append(os.path.join(d, "sdmc", "Nintendo", "Contents", "registered"))
    old = os.path.join(config_home, "Ryujinx")
    keys.append(os.path.join(old, "system"))
    firmware.append(os.path.join(old, "bis", "system", "Contents", "registered"))
    game.append(os.path.join(old, "bis", "user", "Contents", "registered"))
    keys.append(os.path.join(home, ".switch"))
    return {"keys": keys, "firmware": firmware, "game": game}


def ryujinx_game_dirs(text):
    """The folders Ryujinx's Config.json lists its games in (game_dirs)."""
    try:
        dirs = json.loads(text).get("game_dirs") or []
    except (ValueError, AttributeError):
        return []
    return [d for d in dirs if isinstance(d, str) and d]


def smash_first(folders, names_in):
    """The folders, those whose files look like Super Smash Bros. Ultimate's first (a name with
    "smash" or one of its title ids in it); names_in(folder) lists a folder's file names."""
    def looks(folder):
        return any("smash" in n.lower() or SSBU_TITLES in n.lower() for n in names_in(folder))
    hit = [f for f in folders if looks(f)]
    return hit + [f for f in folders if f not in hit]


def select_sdl3_asset(releases):
    """The newest release (not a prerelease or draft) with an SDL3-3.x.y.dmg, as GitHub's API
    lists them (the Windows installer's Select-Sdl3Asset, for the Mac's package): its version, the
    DMG's URL and name, and the SHA-256 the API gives for it (digest), if any; or None."""
    best = None
    for r in releases or []:
        if not isinstance(r, dict) or r.get("prerelease") or r.get("draft"):
            continue
        for a in r.get("assets") or []:
            m = re.match(r"^SDL3-(3\.\d+\.\d+)\.dmg$", a.get("name") or "")
            if not m:
                continue
            v = tuple(int(x) for x in m.group(1).split("."))
            if best is None or v > best["key"]:
                d = re.match(r"^sha256:([0-9a-fA-F]{64})$", a.get("digest") or "")
                best = {"key": v, "version": m.group(1), "url": a.get("browser_download_url"), "name": a["name"],
                        "sha256": d.group(1).lower() if d else None}
    return best


def firewall_state(text):
    """The Application Firewall's state from socketfilterfw --getglobalstate: off, on, or all
    (on, and blocking every incoming connection)."""
    m = re.search(r"State = (\d+)", text or "")
    if m:
        return {0: "off", 1: "on"}.get(int(m.group(1)), "all")
    return "on" if "enabled" in (text or "").lower() else "off"


def mount_types(text):
    """[(mount point, filesystem)] from mount's lines: /dev/disk3s5 on /System/Volumes/Data (apfs, local, ...)."""
    out = []
    for line in (text or "").splitlines():
        m = re.match(r"^.+? on (.+) \(([^,()]+)[,)]", line)
        if m:
            out.append((m.group(1), m.group(2).strip()))
    return out


def inside(path, folder):
    path, folder = os.path.normcase(os.path.abspath(path)), os.path.normcase(os.path.abspath(folder))
    return path == folder or path.startswith(folder.rstrip(os.sep) + os.sep)


def location_warnings(root, home, exists=os.path.exists, filesystem=None):
    """What is awkward about where this folder is (the warnings to show; nothing stops)."""
    out = []
    cloud = os.path.join(home, "Library", "Mobile Documents")
    for name in ("Desktop", "Documents"):
        if inside(root, os.path.join(home, name)) and exists(os.path.join(cloud, "com~apple~CloudDocs", name)):
            out.append(f"this folder is in {name}, which iCloud Drive keeps in sync: it would upload the build too "
                       "(some GB). Better: move OpenSmash to your home folder (for example ~/OpenSmash) and "
                       "run it there.")
    if inside(root, cloud):
        out.append("this folder is in iCloud Drive, which would upload the build too (some GB). Better: move "
                   "OpenSmash to your home folder (for example ~/OpenSmash) and run it there.")
    if inside(root, os.path.join(home, "Downloads")):
        out.append("this folder is in Downloads: macOS asks the game (and Terminal) for access to that folder, and "
                   "cleaning it up would take OpenSmash with it. Better: your home folder, for example ~/OpenSmash.")
    if filesystem and filesystem.lower() not in ("apfs", "hfs"):
        out.append(f"this disk is formatted {filesystem}, not APFS: the build relies on hard links, file modes and "
                   "case, which it may not keep. An APFS disk (the Mac's own) is better.")
    return out


def clean_name(name):
    """An online name as the game takes it: one line, at most NAME_MAX characters."""
    return " ".join((name or "").split())[:NAME_MAX]


def osascript_command(script, args):
    """How a dialog script runs: its text on osascript's standard input, every string it shows as
    an argument of its own (argv in the script), so nothing is ever put into the script itself."""
    return ["osascript", "-", *[str(a) for a in args]], script


def launcher_info(bundle_id=LAUNCHER_ID, name=LAUNCHER_NAME):
    """Info.plist of the Play SSBU app: a script (Contents/MacOS/play) that starts the game, with no
    Dock icon of its own (LSUIElement: the game has its own)."""
    return {"CFBundleDevelopmentRegion": "en", "CFBundleDisplayName": name, "CFBundleExecutable": "play",
            "CFBundleIconFile": "opensmash", "CFBundleIdentifier": bundle_id, "CFBundleInfoDictionaryVersion": "6.0",
            "CFBundleName": name, "CFBundlePackageType": "APPL", "CFBundleShortVersionString": "1.0", "CFBundleVersion": "1",
            "LSApplicationCategoryType": "public.app-category.action-games", "LSMinimumSystemVersion": "%d.%d" % MIN_MACOS,
            "LSUIElement": True, "NSHighResolutionCapable": True}


def launcher_script(root):
    """Contents/MacOS/play: tools/mac/launch.sh of this folder, asking in dialogs instead of in a
    Terminal window (--gui); or, when the folder has gone, a message saying so."""
    return f"""#!/bin/bash
# {LAUNCHER_NAME}: starts OpenSmash's game, online, from the folder below, as Play SSBU.command does but
# asking in dialogs. Made by Install OpenSmash.command; running that again makes this anew.
root={shlex.quote(root)}
if [ ! -f "$root/tools/mac/launch.sh" ]; then
    osascript - "OpenSmash is not where it was" "{LAUNCHER_NAME} starts the game from $root, which is not there \\
any more. Double-click Install OpenSmash.command in OpenSmash's folder to make {LAUNCHER_NAME} again." <<'EOF'
on run argv
    activate
    display alert (item 1 of argv) message (item 2 of argv) as critical
end run
EOF
    exit 1
fi
exec /bin/bash "$root/tools/mac/launch.sh" --gui play
"""


# ---- small helpers ---------------------------------------------------------------------------------
def output(cmd, **kw):
    """(exit code, what it printed), or (None, why) when it cannot run."""
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, **kw)
    except OSError as e:
        return None, str(e)
    return r.returncode, (r.stdout + r.stderr).strip()


def sysctl(name):
    code, text = output(["sysctl", "-in", name])
    return text if code == 0 else ""


def memory_gb():
    try:
        return int(sysctl("hw.memsize")) / 2**30
    except ValueError:
        return None


def shown(path):
    """A path for messages: under the home folder as ~/..."""
    home = os.path.expanduser("~")
    return "~" + path[len(home):] if inside(path, home) and path != home else path


def venv_python():
    return il.venv_python()


def step_header(n, text):
    step(f"[{n}/{STEPS}] {text}")


def ssl_certificates(dry=False):
    """Python's downloads (GitHub's API, the update, SDL3) check each server's certificate against a
    list of trusted ones; a Python that has no such list of its own (some do not read macOS's) gets
    macOS's, exported into deps/ (a dry run: the temporary folder) for this run and the build's."""
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    import certs
    certs.use_system(os.path.join(tempfile.gettempdir(), "macos-root-certificates.pem") if dry else certs.PEM)


def typed_path(text):
    """A folder as typed, or dragged into Terminal (which escapes its spaces: My\\ Games)."""
    text = text.strip()
    try:
        words = shlex.split(text)
    except ValueError:
        words = []
    return os.path.expanduser(words[0] if len(words) == 1 else text.strip('"').strip("'"))


def ask(label, default, interactive):
    if not interactive:
        return default
    try:
        answer = input(f"  {label} [{default or ''}]: ")
    except EOFError:
        print()
        return default
    return typed_path(answer) if answer.strip() else default


# ---- dialogs (osascript: the strings travel as arguments, never inside the script) ------------------
DIALOG = """on run argv
    set {theText, theTitle, okButton, cancelButton} to items 1 thru 4 of argv
    set theButtons to items 5 thru -1 of argv
    activate
    try
        if cancelButton is "" then
            set r to display dialog theText with title theTitle buttons theButtons default button okButton with icon note
        else
            set r to display dialog theText with title theTitle buttons theButtons default button okButton cancel button cancelButton with icon note
        end if
        return "=" & button returned of r
    on error number -128
        return ""
    end try
end run
"""
ASK = """on run argv
    set {theText, theTitle, theAnswer} to items 1 thru 3 of argv
    activate
    try
        set r to display dialog theText with title theTitle default answer theAnswer buttons {"Cancel", "OK"} default button "OK" cancel button "Cancel" with icon note
        return "=" & text returned of r
    on error number -128
        return ""
    end try
end run
"""
CHOOSE = """on run argv
    set {thePrompt, theTitle, several} to items 1 thru 3 of argv
    set n to (item 4 of argv) as integer
    if n > 0 then
        set theDefaults to items 5 thru (4 + n) of argv
    else
        set theDefaults to {}
    end if
    set theItems to items (5 + n) thru -1 of argv
    activate
    if several is "1" then
        set r to choose from list theItems with prompt thePrompt with title theTitle default items theDefaults with multiple selections allowed and empty selection allowed
    else
        set r to choose from list theItems with prompt thePrompt with title theTitle default items theDefaults
    end if
    if r is false then return ""
    set AppleScript's text item delimiters to linefeed
    return "=" & (r as text)
end run
"""
FOLDER = """on run argv
    set {thePrompt, theStart} to items 1 thru 2 of argv
    activate
    try
        set f to choose folder with prompt thePrompt default location (theStart as POSIX file) with invisibles
        return "=" & POSIX path of f
    on error number -128
        return ""
    end try
end run
"""
ALERT = """on run argv
    set {theTitle, theMessage} to items 1 thru 2 of argv
    activate
    display alert theTitle message theMessage as warning buttons {"OK"} default button "OK"
    return "="
end run
"""
ADMIN = """on run argv
    set {tool, theApp, thePrompt} to items 1 thru 3 of argv
    try
        do shell script quoted form of tool & " --add " & quoted form of theApp & " && " & quoted form of tool & " --unblockapp " & quoted form of theApp with prompt thePrompt with administrator privileges
        return "="
    on error errText number errNum
        if errNum is -128 then return ""
        return "!" & errText
    end try
end run
"""


def osascript(script, *args):
    """What the script answered (after its "="), or None when the person cancelled; NoDialogs when
    osascript cannot show a window."""
    cmd, text = osascript_command(script, args)
    try:
        r = subprocess.run(cmd, input=text, capture_output=True, encoding="utf-8", errors="replace")
    except OSError as e:
        raise NoDialogs(str(e))
    out = r.stdout.rstrip("\n")
    if r.returncode or not (out == "" or out.startswith("=") or out.startswith("!")):
        raise NoDialogs((r.stderr.strip().splitlines() or [f"osascript exit code {r.returncode}"])[-1])
    if out.startswith("!"):
        raise NoDialogs(out[1:])
    return out[1:] if out.startswith("=") else None


def dialog(text, buttons, default, cancel=""):
    return osascript(DIALOG, text, TITLE, default, cancel, *buttons)


def ask_text(text, answer):
    return osascript(ASK, text, TITLE, answer)


def choose(prompt, items, defaults=(), several=False):
    """The items picked (a list), or None when cancelled."""
    defaults = [d for d in defaults if d in items]
    out = osascript(CHOOSE, prompt, TITLE, "1" if several else "0", len(defaults), *defaults, *items)
    return None if out is None else [x for x in out.split("\n") if x]


def choose_folder(prompt, start):
    """A folder picked in Finder's window, which opens at `start` (or the home folder) and shows hidden
    folders too: the emulators' are in ~/Library, which Finder hides."""
    start = start if start and os.path.isdir(start) else os.path.expanduser("~")
    out = osascript(FOLDER, prompt, start)
    return (out.rstrip("/") or "/") if out else None


def alert(title, message):
    osascript(ALERT, title, message)


# ---- step 1: the newest OpenSmash ------------------------------------------------------------------
def make_executable():
    """The launchers runnable by a double-click (a ZIP opened by something other than Archive
    Utility may not keep their modes, and the update keeps those of .sh files only)."""
    for name in LAUNCHERS:
        path = os.path.join(ROOT, name)
        if os.path.isfile(path) and os.stat(path).st_mode & 0o777 != 0o755:
            os.chmod(path, 0o755)


def step_update(a):
    step_header(1, "Get the newest OpenSmash")
    if os.path.isdir(os.path.join(ROOT, ".git")) and not a.no_update and not developer_dir():
        info("this folder is a git checkout, and git comes with the Command Line Tools (step 3): not updating this time")
        return False
    # (install_linux's step_update, for this branch and under this installer's heading: its own is [1/8])
    was = il.step, il.BRANCH
    il.step, il.BRANCH = (lambda text: None), BRANCH
    try:
        changed = il.step_update(a)
    finally:
        il.step, il.BRANCH = was
    if changed:
        make_executable()
    return changed


# ---- step 2: this Mac ---------------------------------------------------------------------------------
def filesystem_of(path):
    """The filesystem of the disk a folder is on (apfs, hfs, exfat, msdos, smbfs...), or None."""
    code, text = output(["mount"])
    if code != 0:
        return None
    try:
        dev = os.stat(path).st_dev
    except OSError:
        return None
    for point, kind in mount_types(text):
        try:
            if os.stat(point).st_dev == dev:
                return kind
        except OSError:
            continue
    return None


def nsz_game_gb(folder):
    """The space the plain copy of a compressed game (.nsz) takes: the game's data is read from that copy, so it stays. An
    .nsz of more than 6 GB holds the game itself; an update's copy is given back before the build (as Get-NszGameGb)."""
    total, top = 0, os.path.abspath(folder or "")
    for at, folders, names in os.walk(top) if folder else ():
        if os.path.relpath(at, top).count(os.sep) >= 1:   # (two folders deep, as tools/gamefiles.py looks)
            folders.clear()
        for n in names:
            if n.lower().endswith(".nsz"):
                try:
                    size = os.path.getsize(os.path.join(at, n))
                except OSError:
                    continue
                total += size * 1.25 if size > 6 * 2**30 else 0
    return total / 2**30


def setup_need_gb(game=None):
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    import save_disk
    need = NEED_DISK_GB if save_disk.saving(ROOT, write=False) else NEED_DISK_COPY_GB
    if need == NEED_DISK_GB and os.environ.get("SSBU_OCC", "").strip() == "0":
        need += NEED_DISK_SLOW_GB
    return need + nsz_game_gb(game)


def files_ready():
    """Whether everything the build reads from the game files is in dump/ already (tools/build_game.py --check-ready, as
    tools/linux/install_linux.py asks): an update then builds without them."""
    python = venv_python() if os.path.isfile(venv_python()) else sys.executable   # (step 2 comes before OpenSmash's own is mended)
    return subprocess.run([python, os.path.join(ROOT, "tools", "build_game.py"), "--check-ready"], cwd=ROOT,
                          capture_output=True).returncode == 0


def check_room(game=None, dry_run=False):
    """Stops the setup when the disk has too little room for what is still to be made; game: the folder chosen, once it is known."""
    already = sum(il.folder_gb(os.path.join(ROOT, d)) for d in ("dump", "build", "build-mac")
                  if os.path.isdir(os.path.join(ROOT, d)))
    free = shutil.disk_usage(ROOT).free / 2**30
    need, copy = il.disk_need_gb(setup_need_gb(game), already), nsz_game_gb(game)
    # (an update: no copy of the game is made again. A 0.6.3 install's decrypted one had the 40 GB of a first setup asked for.
    # Not in a dry run: --check-ready may write a moved folder's paths anew)
    if not dry_run and files_ready():
        need, copy = NEED_DISK_READY_SLOW_GB if os.environ.get("SSBU_OCC", "").strip() == "0" else NEED_DISK_READY_GB, 0
        ram = memory_gb()
        if ram is not None and ram < SWAP_RAM_GB:
            need += NEED_DISK_SWAP_GB
    if copy:
        info(f"your game is compressed (.nsz): {copy:,.1f} GB of the space is for a plain copy of it, which the game reads")
    info(f"{free:,.1f} GB free here, {need:,.1f} GB still needed for the build")
    if free < need:
        raise Stop(f"Only {free:,.1f} GB are free on the disk with {ROOT}, and the build still needs {need:,.1f} GB there: "
                   f"free at least {max(0.1, need - free):,.1f} GB more (System Settings > General > Storage), or move "
                   "OpenSmash to a disk with room.")


def step_check_mac(dry_run=False):
    step_header(2, "Check this Mac")
    if os.geteuid() == 0:
        raise Stop("Run this as yourself, not as root (not with sudo): it asks for an administrator's password itself "
                   "when it needs one, and everything else belongs to you.")
    _code, product = output(["sw_vers", "-productVersion"])
    version = macos_version(product) or macos_version(platform.mac_ver()[0])
    chip = sysctl("machdep.cpu.brand_string") or "unknown processor"
    machine = os.uname().machine
    info(f"macOS {product or '?'}, {chip}, {machine}")
    if sysctl("sysctl.proc_translated") == "1":
        raise Stop("This runs under Rosetta (as an Intel program), so the build would be one too. Start Install "
                   "OpenSmash.command again from Finder, or in Terminal with: arch -arm64 /bin/bash \"Install OpenSmash.command\"")
    if machine != "arm64":
        raise Stop(f"OpenSmash needs a Mac with Apple silicon (M1 or newer); this one has {chip}.")
    if version and version < MIN_MACOS:
        raise Stop(f"OpenSmash needs macOS {MIN_MACOS[0]} (Sonoma) or newer; this Mac has macOS {product}. Update it in "
                   "System Settings > General > Software Update, then run this again.")
    ram = memory_gb()
    if ram is not None and ram < MIN_RAM_GB - 0.5:
        raise Stop(f"This Mac has {ram:.0f} GB of memory; OpenSmash needs at least {MIN_RAM_GB} GB (16 GB is comfortable).")
    if ram is not None:
        info(f"{ram:.0f} GB of memory" + (": enough, but the build will be slow (16 GB is comfortable)" if ram < 15.5 else ""))
    check_room(dry_run=dry_run)
    for text in location_warnings(os.path.realpath(ROOT), os.path.realpath(os.path.expanduser("~")),
                                  filesystem=filesystem_of(ROOT)):
        info("note: " + text)


# ---- step 3: Apple's Command Line Tools ---------------------------------------------------------------
CHECK_CXX = """#include <cstdio>
int main(int argc, char **) {
    try { if (argc > 99) throw argc; } catch (int) { return 1; }
    std::puts("ok");
    return 0;
}
"""


def developer_dir():
    """The developer tools' folder xcode-select names, when it has clang (asking xcrun before that
    would open macOS's install window), or None."""
    code, path = output(["xcode-select", "-p"])
    if code != 0 or not path or not os.path.isdir(path):
        return None
    if not any(os.path.isfile(os.path.join(path, *p)) for p in (("usr", "bin", "clang"),
               ("Toolchains", "XcodeDefault.xctoolchain", "usr", "bin", "clang"))):
        return None
    return path


def try_compiler():
    """(None, what it says) when xcrun's clang builds and runs a C++ test program for this Mac, as
    the game is built; else (the problem, the compiler's output)."""
    with tempfile.TemporaryDirectory(prefix="opensmash-check-") as tmp:
        exe = os.path.join(tmp, "check")
        try:
            r = subprocess.run(["xcrun", "clang", "-arch", "arm64", "-mmacosx-version-min=%d.%d" % MIN_MACOS, "-x", "c++",
                                "-std=gnu++20", "-", "-o", exe, "-lc++"], input=CHECK_CXX, capture_output=True, text=True)
        except OSError as e:
            return "xcrun did not run", str(e)
        said = (r.stdout + r.stderr).strip()
        if r.returncode:
            return ("license" if re.search(r"licen[cs]e", said, re.I) else "build"), said
        r = subprocess.run([exe], capture_output=True, text=True)
        if r.returncode or r.stdout.strip() != "ok":
            return "run", (r.stdout + r.stderr).strip()
    _c, version = output(["xcrun", "clang", "--version"])
    _c, sdk = output(["xcrun", "--show-sdk-version"])
    sdk_version = macos_version(sdk)
    if sdk_version and sdk_version < MIN_SDK:
        return "sdk", sdk
    return None, f"{(version.splitlines() or ['clang'])[0]}, macOS SDK {sdk or '?'}"


CLT_INSTALLER = "/System/Library/CoreServices/Install Command Line Developer Tools.app"   # (xcode-select --install's window)


def clt_installer_open(app=CLT_INSTALLER):
    """Whether macOS's window installing the Command Line Tools is still open (it stays until its
    Done, through the download and the install), or None when that cannot be told (no such app
    where it was: another macOS)."""
    if not os.path.isdir(app):
        return None
    code, _said = output(["pgrep", "-f", app])
    return None if code is None or code > 1 else code == 0


def wait_for_tools(minutes=60, grace=15, gone_for=10):
    """Until the Command Line Tools' installer is done (it runs on its own, in its window). When
    its window has gone (Cancel, Not Now, or closed) and nothing was installed, nothing will be:
    that is said rather than waited out. Waits `grace` seconds first, for the window to open."""
    t0, said, gone = time.time(), time.time(), None
    while not developer_dir():
        now = time.time()
        if now - t0 > minutes * 60:
            raise Stop("The Command Line Tools are not installed yet. When macOS's window says the software was installed, "
                       "run Install OpenSmash.command again; it carries on from here.")
        if now - t0 > grace and clt_installer_open() is False:
            gone = gone or now
            if now - gone >= gone_for and not developer_dir():
                raise Stop("macOS's window installing the Command Line Tools was closed (Cancel or Not Now?) before they were "
                           "installed. Run Install OpenSmash.command again to open it again, or install them from System "
                           "Settings > General > Software Update.")
        else:
            gone = None
        if now - said > 60:
            said = now
            info(f"still waiting for the Command Line Tools ({(now - t0) / 60:.0f} minutes so far; Ctrl+C stops this)")
        time.sleep(5)


def step_tools(a):
    step_header(3, "Apple's Command Line Tools (the compiler)")
    if not developer_dir():
        if a.dry_run:
            would("ask macOS to install Apple's Command Line Tools (xcode-select --install) and wait for them")
            return
        info("the Command Line Tools (Apple's compiler, the macOS SDK and git) are not installed: macOS now opens a "
             "window to install them (it may open behind this one). Click Install, then Agree. It downloads about 1 GB: "
             "5 to 30 minutes. This waits (Ctrl+C stops it).")
        code, said = output(["xcode-select", "--install"])
        if code and not developer_dir():
            if "already installed" in said:
                raise Stop("macOS says the Command Line Tools are installed, but they cannot be found. Install them again "
                           "from System Settings > General > Software Update, or download Command Line Tools for Xcode "
                           "from https://developer.apple.com/download/all/ , then run this again.")
            info(f"(xcode-select: {said})")
        wait_for_tools()
        info("installed")
    problem, said = try_compiler()
    if problem == "license":
        raise Stop("Xcode's licence has not been accepted yet, so its compiler does not run. Open Xcode once and agree to "
                   "it, or type  sudo xcodebuild -license  in Terminal and read it to the end, then run this again.\n" + said[-800:])
    if problem == "sdk":
        raise Stop(f"The Command Line Tools here have the macOS {said} SDK, and the game needs the macOS {MIN_SDK[0]} SDK or "
                   "newer to be built. Update the Command Line Tools in System Settings > General > Software Update (on macOS "
                   "14, update macOS to 14.5 or newer first, then the tools), or install Command Line Tools for Xcode 16 or "
                   "newer from https://developer.apple.com/download/all/ , then run this again.")
    if problem:
        raise Stop("Apple's compiler could not build a test program (below). Reinstall the Command Line Tools (in Terminal: "
                   "xcode-select --install), then run this again.\n" + said[-1500:])
    info(f"{developer_dir()}: {said}")


# ---- step 4: Python ------------------------------------------------------------------------------------
# what the tools need of a Python: 3.10 or newer, running as arm64 (an Intel one would build under Rosetta)
PYTHON_OK = "import platform, sys; sys.exit(not (sys.version_info >= (3, 10) and platform.machine() == 'arm64'))"
PYTHON_IS = "import platform, sys; print(sys.version.split()[0], platform.machine())"


def python_problem(py):
    """None when the Python at `py` is one the tools can use; else what it is ("missing", or its
    version and architecture, e.g. "3.9.6 arm64")."""
    if not os.path.isfile(py):
        return "missing"
    try:
        if subprocess.run([py, "-c", PYTHON_OK], capture_output=True).returncode == 0:
            return None
        said = subprocess.run([py, "-c", PYTHON_IS], capture_output=True, text=True).stdout.strip()
    except OSError:
        said = ""
    return said or "does not run"


def step_python(a):
    step_header(4, "Python")
    py = venv_python()
    problem = python_problem(py)
    if problem:
        if a.dry_run:
            would(f"make a Python of OpenSmash's own in {os.path.relpath(VENV, ROOT)} from {sys.executable}, with requirements.txt")
            return
        if problem != "missing":   # (one made by hand from Apple's /usr/bin/python3 (3.9), say, or an Intel one)
            info(f"{os.path.relpath(VENV, ROOT)} is a Python the tools cannot use ({problem}; they need 3.10 or newer, as arm64): "
                 "making it again")
        info(f"making a Python of OpenSmash's own in {os.path.relpath(VENV, ROOT)}, from {sys.executable} (touches nothing else)")
        shutil.rmtree(VENV, ignore_errors=True)
        if subprocess.run([sys.executable, "-m", "venv", VENV]).returncode:
            raise Stop(f"Python ({sys.executable}) could not make OpenSmash's own in deps/venv (see above). Fix what it "
                       "says, then run this again.")
        problem = python_problem(py)
        if problem:
            raise Stop(f"The Python this runs with ({sys.executable}: {problem}) cannot run the tools: they need Python 3.10 or "
                       "newer, as arm64. Start Install OpenSmash.command from Finder: it finds or downloads one.")
    version = subprocess.run([py, "-c", "import sys; print(sys.version.split()[0])"], capture_output=True, text=True).stdout.strip()
    info(f"Python {version}: {os.path.relpath(py, ROOT)}")
    need = subprocess.run([py, "-c", "import Cryptodome; import sys, importlib.util as u; sys.exit(0 if u.find_spec('zstandard') "
                          "or (sys.version_info >= (3, 14) and u.find_spec('compression.zstd')) else 1)"], capture_output=True)
    if need.returncode == 0:
        info("packages: installed")
        return
    if a.dry_run:
        would("install requirements.txt there with pip")
        return
    info("installing the packages (requirements.txt)")
    if subprocess.run([py, "-m", "pip", "install", "--disable-pip-version-check", "-r",
                       os.path.join(ROOT, "requirements.txt")]).returncode:
        raise Stop("pip could not install the packages (see above). Check the internet connection, then run this again.")


# ---- step 5: SDL3 ----------------------------------------------------------------------------------------
def sdl3_version(framework):
    try:
        with open(os.path.join(framework, "Resources", "Info.plist"), "rb") as f:
            return plistlib.load(f).get("CFBundleShortVersionString")
    except (OSError, ValueError, plistlib.InvalidFileException):
        return None


def sdl3_ready(framework=FRAMEWORK):
    return os.path.isfile(os.path.join(framework, "Headers", "SDL_gamepad.h")) and os.path.isfile(os.path.join(framework, "SDL3"))


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def install_sdl3_framework(dmg, dest, checked=False):
    """SDL3.framework (the macOS one of the DMG's SDL3.xcframework, symbolic links and signature
    kept by ditto) and SDL's licence into dest, made afresh. checked: the DMG's SHA-256 is the release's, so macOS
    need not read it through for its own checksums (seconds, the first time)."""
    mount = tempfile.mkdtemp(prefix="opensmash-sdl3-")
    code, said = output(["hdiutil", "attach", *(["-noverify"] if checked else []), "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount, dmg])
    if code != 0:
        os.rmdir(mount)
        raise Stop(f"{os.path.basename(dmg)} could not be opened (hdiutil: {said.splitlines()[-1] if said else code}). "
                   "Delete it and run this again to download it afresh.")
    tmp = dest + ".partial"
    try:
        src = os.path.join(mount, SDL_IN_DMG)
        if not os.path.isdir(src):
            raise Stop(f"{os.path.basename(dmg)} does not hold {SDL_IN_DMG} as expected.")
        shutil.rmtree(tmp, ignore_errors=True)
        os.makedirs(tmp)
        code, said = output(["ditto", src, os.path.join(tmp, "SDL3.framework")])
        if code != 0:
            raise Stop(f"SDL3.framework could not be copied out of {os.path.basename(dmg)} ({said}).")
        if os.path.isfile(os.path.join(mount, "LICENSE.txt")):
            shutil.copyfile(os.path.join(mount, "LICENSE.txt"), os.path.join(tmp, "LICENSE.txt"))
    finally:
        for force in ([], ["-force"]):
            if output(["hdiutil", "detach", mount, *force])[0] == 0:
                break
        try:
            os.rmdir(mount)
        except OSError:
            pass
    if not sdl3_ready(os.path.join(tmp, "SDL3.framework")):
        shutil.rmtree(tmp, ignore_errors=True)
        raise Stop(f"The SDL3.framework in {os.path.basename(dmg)} has no Headers/SDL_gamepad.h or SDL3 library.")
    shutil.rmtree(dest, ignore_errors=True)
    os.replace(tmp, dest)


def check_tools():
    """tools/build_game.py --check, now rather than after the questions: a test program built as the
    game is (C++ exceptions through C, SDL3, Metal), and run."""
    r = subprocess.run([venv_python(), os.path.join(ROOT, "tools", "build_game.py"), "--check"], cwd=ROOT,
                       capture_output=True, text=True)
    lines = (r.stdout + r.stderr).splitlines()
    said = [line.strip() for line in lines if line.strip()]
    if r.returncode:
        at = next((i for i, line in enumerate(lines) if line.startswith("ERROR: ")), None)
        if at is None:
            problem = said[-1] if said else ""
        else:   # (with what follows it: the compiler's own words, which its message says are below)
            problem = "\n".join(line.rstrip() for line in lines[at:]).strip()[len("ERROR: "):]
        raise Stop("The tools cannot build the game yet: " + problem)
    for line in said:   # (not its heading, nor the Python step 4 named)
        if not line.startswith(("[", "Python ")) and line != "The tools are ready.":
            info(line)


class Sdl3Ahead:
    """SDL3's DMG downloaded while Python is made ready: the two wait for nothing of each other. Whatever comes of it, step 5
    goes as it would have: what is not there it downloads, and says why it cannot."""

    def __init__(self):
        self.asset = None
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        try:
            releases, _err = il.api(SDL_RELEASES)
            asset = select_sdl3_asset(releases if isinstance(releases, list) else [])
            if asset and asset["sha256"]:
                self.asset = asset
                il.download(asset["url"], os.path.join(DOWNLOADS, asset["name"]), f"SDL3 {asset['version']}", asset["sha256"])
        except Exception:   # (Stop: no network, a download cut short)
            pass

    def found(self):
        """The release's DMG it chose, once it is done with it; or None."""
        self.thread.join()
        return self.asset


def step_sdl3(a, ahead=None):
    step_header(5, "SDL3 (the window, controllers and sound)")
    if sdl3_ready():
        v = sdl3_version(FRAMEWORK)
        info(f"deps/SDL3: already there{' (SDL ' + v + ')' if v else ''}")
        check_tools()
        return
    asset, err = ahead and ahead.found(), None
    if not asset:
        releases, err = il.api(SDL_RELEASES)
        asset = select_sdl3_asset(releases if isinstance(releases, list) else [])
    if not asset:
        if err:
            info(f"GitHub's release list could not be read ({err[1]}): taking SDL {SDL_FALLBACK['version']}")
        asset = SDL_FALLBACK
    if a.dry_run:
        would(f"download SDL3 {asset['version']} ({asset['url']}) and copy its SDL3.framework into deps/SDL3, checking its "
              f"SHA-256 ({asset['sha256'] or 'none listed'})")
        return
    dmg = os.path.join(DOWNLOADS, asset["name"])
    if not (os.path.isfile(dmg) and (not asset["sha256"] or sha256_of(dmg) == asset["sha256"])):
        il.download(asset["url"], dmg, f"SDL3 {asset['version']}", asset["sha256"])
    info("SHA-256 matches the release" if asset["sha256"] else "the release lists no SHA-256 for it; taking the download as it is")
    install_sdl3_framework(dmg, SDL_DIR, checked=bool(asset["sha256"]))
    os.remove(dmg)
    info(f"deps/SDL3: SDL {sdl3_version(FRAMEWORK) or asset['version']}")
    check_tools()


# ---- step 6: your files ------------------------------------------------------------------------------------
def names_in(folder):
    try:
        return os.listdir(folder)
    except OSError:
        return []


def detected_folders():
    """The folders to suggest: last time's, else the emulators', else nothing."""
    home = os.path.expanduser("~")
    support = os.path.join(home, "Library", "Application Support")
    dirs = [d for d in ryujinx_game_dirs(read_text(os.path.join(support, "Ryujinx", "Config.json"))) if os.path.isdir(d)]
    c = mac_folder_candidates(home, support, os.environ.get("XDG_DATA_HOME") or os.path.join(home, ".local", "share"),
                              os.environ.get("XDG_CONFIG_HOME") or os.path.join(home, ".config"), smash_first(dirs, names_in))
    saved = il.load_saved_folders(os.path.join(ROOT, "dump", "build_folders.txt"))
    keys = saved.get("keys") or next((d for d in c["keys"] if os.path.isfile(os.path.join(d, "prod.keys"))), None)
    firmware = saved.get("firmware") or next((d for d in c["firmware"] if os.path.isdir(d) and any(
        n.lower().endswith(".nca") for n in names_in(d))), None)
    game = saved.get("game") or next((d for d in c["game"] if os.path.isdir(d)), None)
    return {"game": game, "keys": keys, "firmware": firmware}


class Checks:
    """The folder checks, remembered (the game's reads its files: once per folder and keys)."""

    def __init__(self):
        self.games = {}

    def keys(self, folder):
        return il.check_keys(folder)

    def firmware(self, folder):
        return il.check_firmware(folder)

    def game(self, folder, keys):
        if not folder or not os.path.isdir(folder):
            return False, "choose the folder with your game files"
        if not self.keys(keys)[0]:
            return False, "the keys folder is needed to read the game files"
        if (folder, keys) not in self.games:
            self.games[folder, keys] = il.scan_game(folder, keys)
        return self.games[folder, keys]

    def all(self, f):
        return {"game": self.game(f["game"], f["keys"]), "keys": self.keys(f["keys"]), "firmware": self.firmware(f["firmware"])}


LABELS = {"game": "Game files", "keys": "Keys", "firmware": "Firmware"}
PROMPTS = {"game": "Choose the folder with your game files: the game (.nsp, .xci or .nca files), its 13.0.5 update and DLC.",
           "keys": "Choose the folder with prod.keys and title.keys.",
           "firmware": "Choose the folder with your firmware: a few hundred .nca files (optional: for your console's own "
                       "fonts, with Chinese, Japanese and Korean text)."}
# (the firmware is only for the fonts: without it, the open fonts of third_party/fonts_open)
FIRMWARE_OPTIONAL = ("The firmware is optional: the game takes your console's own fonts from it, with Chinese, Japanese and "
                     "Korean text. Without it the game uses the open fonts of third_party/fonts_open: Latin text in Open Sans, "
                     "the button icons from yuzu's icon font, no Chinese, Japanese or Korean text. Fights are the same.")


def summary(f, checks, name, options, firewall):
    lines = ["OpenSmash builds the game from these folders. Choose Change… for any that is wrong or empty.", ""]
    for key in ("game", "keys", "firmware"):
        ok, text = checks[key]
        none = "(none)" if key == "firmware" else "(none yet)"
        lines += [f"{LABELS[key]}: {shown(f[key]) if f[key] else none}", f"    {'✓' if ok else '✗'} {text}", ""]
    lines.append(f"Online name (what other players see): {name}")
    chosen = [OPTION_LAUNCHER] if options["launcher"] else []
    if firewall == "on" and options["firewall"]:
        chosen.append(OPTION_FIREWALL)
    lines.append("Options: " + ("; ".join(chosen) if chosen else "none"))
    return "\n".join(lines)


def wizard(found, name, options, firewall, checks):
    """The setup dialogs, as the Windows setup window: what was found and what is in it, Change… for
    a folder, the online name or the options, Set up and build once the three folders are usable.
    (answers, name, options); Stop when cancelled; NoDialogs when there is no screen for them."""
    f = dict(found)
    while True:
        c = checks.all(f)
        button = dialog(summary(f, c, name, options, firewall), ["Cancel", "Change…", "Set up and build"],
                        "Set up and build", "Cancel")
        if button is None:
            raise Stop("Cancelled. Run Install OpenSmash.command again when you are ready.")
        if button == "Set up and build":
            bad = [key for key in ("keys", "firmware", "game") if not c[key][0]]
            if not bad:
                return f, name, options
            alert("Not ready yet", "\n".join(f"{LABELS[k]}: {c[k][1]}" for k in bad) + "\n\nChoose Change… to pick the folder.")
            continue
        what = ["Game files", "Keys", "Firmware", "Online name", "Options"]
        picked = choose("What do you want to change?", what, [next((LABELS[k] for k in ("game", "keys", "firmware")
                                                                    if not c[k][0]), "Game files")])
        if not picked:
            continue
        key = {v: k for k, v in LABELS.items()}.get(picked[0])
        if key == "firmware" and f[key]:   # (optional: it may go, for the open fonts)
            button = dialog(FIRMWARE_OPTIONAL, ["Cancel", "No firmware", "Choose…"], "Choose…", "Cancel")
            if button == "No firmware":
                f[key] = None
            if button != "Choose…":
                continue
        if key:
            folder = choose_folder(PROMPTS[key], f[key] or os.path.join(os.path.expanduser("~"), "Library", "Application Support"))
            if folder:
                f[key] = folder
        elif picked[0] == "Online name":
            answer = ask_text(f"The name other players see online (up to {NAME_MAX} characters; kept in online_name.txt):", name)
            if answer is not None and clean_name(answer):
                name = clean_name(answer)
        else:
            items = [OPTION_LAUNCHER] + ([OPTION_FIREWALL] if firewall == "on" else [])
            on = [OPTION_LAUNCHER] * options["launcher"] + [OPTION_FIREWALL] * options["firewall"]
            picked = choose("Tick what you want:", items, on, several=True)
            if picked is not None:
                options = {"launcher": OPTION_LAUNCHER in picked, "firewall": OPTION_FIREWALL in picked}


def ask_folder(label, key, value, check, interactive):
    """A folder that passes `check` ((ok, text)), asked until it does (or given and checked once).
    None when there is none and that will do (the firmware: "none" is none too)."""
    while True:
        if key == "firmware" and (value or "").strip().lower() == "none":
            value = None
        ok, text = check(value)
        info(f"{label}: {value or '(none)'} - {text}")
        if ok:
            return os.path.abspath(value) if value else None
        if not interactive and key == "firmware":   # (an emulator's folder that is there but empty)
            info("that is no firmware, and the firmware is optional: going on without it, with the open fonts (no Chinese, "
                 "Japanese or Korean text; fights are the same). To add it later, name its folder with --firmware.")
            return None
        if not interactive:
            why = text.removeprefix("Problem: ").rstrip(".")
            stop = Stop(f"The {label} folder cannot be used: {why}. "
                        f"Name it with --{key} (see Install OpenSmash.command --help), or choose it in the launcher.")
            stop.folder = key
            raise stop
        value = ask(f"{label.capitalize()} folder", value, True)


def yes_no(question, default, interactive):
    if not interactive:
        return default
    try:
        answer = input(f"  {question} [{'Y/n' if default else 'y/N'}]: ").strip().lower()
    except EOFError:
        print()
        return default
    return default if not answer else not answer.startswith("n")


def terminal_answers(a, found, name, options, firewall, checks, interactive):
    """The same questions in this window (--no-wizard, or no screen for dialogs), or none (--yes)."""
    if interactive:
        info("Press Return to keep the folder in [brackets], or type another (or drag the folder here).")
    if interactive and not a.keys:
        found["keys"] = ask("Keys folder (with prod.keys)", found["keys"], True)
    keys = ask_folder("keys", "keys", found["keys"], checks.keys, interactive)
    if interactive and a.firmware is None:
        info(FIRMWARE_OPTIONAL + " Type none for none.")
        found["firmware"] = ask("Firmware folder (.nca files; optional)", found["firmware"], True)
    firmware = ask_folder("firmware", "firmware", found["firmware"], checks.firmware, interactive)
    if interactive and not a.game:
        found["game"] = ask("Game folder (the game's .nca, .nsp or .xci files, with its 13.0.5 update)", found["game"], True)
    game = ask_folder("game", "game", found["game"], lambda p: checks.game(p, keys), interactive)
    if interactive and not a.online_name:
        try:
            typed = input(f"  Online name (what other players see) [{name}]: ")
        except EOFError:
            print()
            typed = ""
        name = clean_name(typed) or name
    options = {"launcher": yes_no(f"Put {LAUNCHER_NAME} in ~/Applications (your own Applications folder) and on the Desktop?", options["launcher"], interactive),
               "firewall": firewall == "on" and yes_no("Let the game through the Application Firewall (asks for your password)?",
                                                       options["firewall"], interactive)}
    return {"game": game, "keys": keys, "firmware": firmware}, name, options


def step_files(a, firewall):
    step_header(6, "Your game files")
    found = detected_folders()
    if a.firmware == "":   # (--no-firmware)
        found["firmware"] = None
    for key in ("game", "keys", "firmware"):
        if getattr(a, key):
            found[key] = os.path.abspath(os.path.expanduser(getattr(a, key)))
        none = "none (optional: the open fonts without it)" if key == "firmware" else "not found on this Mac (to be chosen)"
        info(f"{key}: {found[key] or none}")
    name_file = il.config_file("online_name.txt", ROOT)
    name = clean_name(a.online_name or read_text(name_file).strip()) or f"Player{int.from_bytes(os.urandom(2), 'big') % 9000 + 1000}"
    # (--yes: no question that needs an answer, the administrator's password included)
    options = {"launcher": not a.no_launcher, "firewall": firewall == "on" and not a.yes}
    checks = Checks()
    if a.dry_run:
        if found["game"] and found["keys"]:
            info("game folder check: " + checks.game(found["game"], found["keys"])[1])
        how = "ask in this window" if a.no_wizard else "open the setup dialogs"
        would(f"{how} with these folders and the online name '{name}', then build with the answers")
        return {**found, "name": name, **options}
    interactive = sys.stdin.isatty() and not a.yes
    answers = None
    if interactive and not a.no_wizard:
        try:
            answers = wizard(found, name, options, firewall, checks)
        except NoDialogs as e:
            info(f"the setup dialogs could not open ({e}); asking here instead")
    if answers is None:
        try:
            answers = terminal_answers(a, found, name, options, firewall, checks, interactive)
        except Stop as e:
            # (an update from the launcher, the game or keys folder moved or deleted since: not needed any more. It stopped
            # here after the new sources were in, and again at each Play)
            if interactive or a.game or a.keys or a.firmware or not files_ready():
                il.need_folder(getattr(e, "folder", ""))   # (the launcher asks for it)
                raise
            info(f"the game files are not read again ({e}): not needed, the game is set up already. DLC added since the last "
                 "build is turned on once the folders are there again")
            answers = {"game": None, "keys": None, "firmware": None}, name, {**options, "firewall": False}
    folders, name, options = answers
    folders = {k: os.path.abspath(v) if v else None for k, v in folders.items()}   # (the firmware may be none)
    if name != read_text(name_file).strip():
        with open(name_file, "w", encoding="utf-8", newline="\n") as f:
            f.write(name + "\n")
    for key in ("game", "keys", "firmware") if folders["game"] else ():
        info(f"{key}: {folders[key] or 'none: the open fonts'}")
    info(f"online name: {name}")
    if nsz_game_gb(folders["game"]):   # (step 2 did not know of it)
        check_room(folders["game"])
    return {**folders, "name": name, **options}


# ---- step 7: the build -------------------------------------------------------------------------------------
def build_command(a, files):
    cmd = [venv_python(), os.path.join(ROOT, "tools", "build_game.py")]
    if files["game"] or files["keys"] or a.dry_run:   # (neither: read already, see step_files)
        for key in ("game", "keys"):
            cmd += [f"--{key}", files[key] or f"<the {key} folder>"]   # (a dry run's may be still to be chosen)
        cmd += ["--firmware", files["firmware"]] if files.get("firmware") else ["--no-firmware"]   # (none: the open fonts)
    if a.jobs:
        cmd += ["--jobs", str(a.jobs)]
    if a.skip_build:
        cmd.append("--prepare-only")
    # (kept awake: a long build is not stopped by the Mac going to sleep)
    return (["caffeinate", "-i"] if shutil.which("caffeinate") else []) + cmd


def step_build(a, files):
    step_header(7, "Build the game")
    cmd = build_command(a, files)
    if a.dry_run:
        would("run: " + shlex.join(cmd))
        return False
    info("the program, fonts, data, DLC and fighters" + ("; not the build itself (--skip-build)" if a.skip_build else
         ", then the build: a few minutes, more on an older Mac. The Mac stays awake meanwhile; "
         "it can be used, but more slowly"))
    # (SSBU_TOOLS_CHECKED: step 5 has just checked them, in the same way)
    if subprocess.run(cmd, cwd=ROOT, env={**os.environ, "SSBU_TOOLS_CHECKED": "1"}).returncode:
        raise Stop("The build stopped (the message above says why). Fix that, then run Install OpenSmash.command again: "
                   "it carries on where it stopped.")
    return not a.skip_build and os.path.isdir(APP)


def shaders_made():
    """Whether the game has every shader for this Mac (tools/shader_aot.py --state, which the launcher keeps Play shut by); False when
    it cannot be told."""
    try:
        r = subprocess.run([venv_python(), os.path.join(ROOT, "tools", "shader_aot.py"), "--state"], cwd=ROOT, capture_output=True,
                           text=True, encoding="utf-8", errors="replace", timeout=120)
        return json.loads(r.stdout.strip().splitlines()[-1])["state"] in ("ready", "none")
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError):
        return False


# ---- step 8: launchers -----------------------------------------------------------------------------------
def launcher_icns():
    """The game's own icon (the build makes it), or None: make_launcher_app makes it then (icon.py)."""
    built = os.path.join(APP, "Contents", "Resources", "opensmash.icns")
    return built if os.path.isfile(built) else None


def read_bytes(path):
    try:
        with open(path, "rb") as f:
            return f.read()
    except OSError:
        return None


def make_launcher_app(app, root=ROOT, bundle_id=LAUNCHER_ID, icns=None):
    """The Play SSBU app, made whole beside it then moved into place (a running one keeps its old
    files); True when it changed. icns: its icon (else the game's, else made by icon.py)."""
    contents = os.path.join(app, "Contents")
    plist = plistlib.dumps(launcher_info(bundle_id), sort_keys=True)
    script = launcher_script(root).encode()
    icon = read_bytes(icns or launcher_icns() or "")
    old_icon = read_bytes(os.path.join(contents, "Resources", "opensmash.icns"))
    if (read_bytes(os.path.join(contents, "Info.plist")) == plist and read_bytes(os.path.join(contents, "MacOS", "play")) == script
            and old_icon is not None and icon in (None, old_icon)):
        return False
    tmp = app + ".partial"
    shutil.rmtree(tmp, ignore_errors=True)
    os.makedirs(os.path.join(tmp, "Contents", "MacOS"))
    os.makedirs(os.path.join(tmp, "Contents", "Resources"))
    with open(os.path.join(tmp, "Contents", "Info.plist"), "wb") as f:
        f.write(plist)
    with open(os.path.join(tmp, "Contents", "PkgInfo"), "w") as f:
        f.write("APPL????")
    exe = os.path.join(tmp, "Contents", "MacOS", "play")
    with open(exe, "wb") as f:
        f.write(script)
    os.chmod(exe, 0o755)
    path = os.path.join(tmp, "Contents", "Resources", "opensmash.icns")
    if icon is not None:
        with open(path, "wb") as f:
            f.write(icon)
    elif icon_file.make(path):
        info(f"(its icon could not be made: {LAUNCHER_NAME} gets the plain one)")
    output(["codesign", "--force", "--sign", "-", tmp])   # (ad hoc: one identity for macOS's privacy settings)
    os.makedirs(os.path.dirname(app), exist_ok=True)
    if os.path.isdir(app) and not os.path.islink(app):
        shutil.rmtree(app)
    elif os.path.lexists(app):
        os.remove(app)
    os.replace(tmp, app)
    os.utime(app)   # (so Finder shows the new icon)
    return True


def launcher_app_here(app, root=ROOT):
    """Whether app is a Play SSBU that starts the game from this folder (not another folder's, not somebody else's)."""
    script = (read_bytes(os.path.join(app, "Contents", "MacOS", "play")) or b"").decode("utf-8", "replace")
    line = re.search(r"^root=(.+)$", script, re.M)   # (launcher_script's; the rest of it may be an older version's)
    try:
        return bool(line) and os.path.realpath("".join(shlex.split(line.group(1))[:1])) == os.path.realpath(root)
    except ValueError:
        return False


class LauncherAhead:
    """step_opensmash_launcher's download while the game is built: the network's two seconds, of which the build needs nothing.
    (Not in a git checkout, which builds its launcher with the .NET SDK: the processors are the game's then.)"""

    def __init__(self):
        self.said, self.failed, self.thread = [], None, threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        import launcher_fetch
        try:
            launcher_fetch.ensure(ROOT, how="release", log=self.said.append)
        except Exception as e:   # (said at its step)
            self.failed = e

    def finish(self):
        self.thread.join()
        for line in self.said:
            info(line)
        if self.failed:
            raise self.failed


def launcher_ahead():
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    import launcher_fetch
    return None if launcher_fetch.builds_here(ROOT) else LauncherAhead()


def step_opensmash_launcher(a, ahead=None):
    """(v0.5.0) the OpenSmash launcher (OpenSmash.Avalonia.app: Windows' launcher, with the account sign-in the official
    lobbies need) into this folder: the published one, or in a git checkout its own build (tools/launcher_fetch.py).
    Not needed to play: when neither works OpenSmash Launcher.command opens the web launcher, and nothing stops."""
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    import launcher_fetch
    try:
        if ahead:
            ahead.finish()
        else:
            launcher_fetch.ensure(ROOT, log=info, dry_run=a.dry_run)
    except Exception as e:   # (never the setup's end: the web launcher is there)
        info(f"the OpenSmash launcher: not now ({type(e).__name__}: {e}); the web launcher stays")


def step_launchers(a, files, ahead=None):
    step_header(8, "Launchers")
    if not a.dry_run:
        make_executable()
    step_opensmash_launcher(a, ahead)
    info("in this folder: Play SSBU.command (online); in launchers/: Play SSBU Offline, Host SSBU Netplay, "
         "Join SSBU Netplay, Unlock All Fighters, Build OpenSmash (.command)")
    if not files.get("launcher"):
        info(f"{LAUNCHER_NAME} in ~/Applications: not wanted")
        return None
    app = os.path.join(os.path.expanduser("~"), "Applications", LAUNCHER_NAME + ".app")
    link = os.path.join(os.path.expanduser("~"), "Desktop", LAUNCHER_NAME + ".app")
    if a.keep_launcher and not launcher_app_here(app):
        info(f"{LAUNCHER_NAME} in ~/Applications: none for this folder, and an update adds none")
        return None
    if a.dry_run:
        would(f"make {shown(app)}, which starts the game from this folder, and link it on the Desktop ({shown(link)})")
        return app
    changed = make_launcher_app(app)
    info(f"{LAUNCHER_NAME}: {shown(app)}" + ("" if changed else " (there already)"))
    try:
        if os.path.islink(link) and os.path.realpath(link) == os.path.realpath(app):
            info(f"on the Desktop: {shown(link)} (there already)")
        elif a.keep_launcher and not os.path.lexists(link):
            info("on the Desktop: none, and an update adds none")
        elif os.path.lexists(link):
            info(f"on the Desktop: something else is called {LAUNCHER_NAME} there already; left as it is")
        else:
            os.symlink(app, link)
            info(f"on the Desktop: {shown(link)}")
    except OSError as e:
        info(f"no link on the Desktop ({e.strerror}): {LAUNCHER_NAME} is in {shown(app)} (the Applications folder in your "
             "home folder: Finder > Go > Home; Spotlight finds it too)")
    return app


# ---- step 9: the Application Firewall ----------------------------------------------------------------------
def cdhash(app):
    code, text = output(["codesign", "-dvvv", app])
    m = re.search(r"^CDHash=([0-9a-f]+)", text or "", re.M) if code == 0 else None
    return m.group(1) if m else None


def step_firewall(a, files, state):
    step_header(9, "The Application Firewall")
    if state == "off":
        info("off (macOS's default): the game needs no rule")
        return
    if state == "all":
        info("it blocks every incoming connection: playing online and joining rooms work, but hosting a private room "
             "needs that turned off (System Settings > Network > Firewall > Options)")
        return
    if not files.get("firewall"):
        info("on; no rule wanted (macOS asks the first time the game takes connections, when you host a room)")
        return
    if not os.path.isdir(APP):
        info("on, but the game is not built yet: run this again after the build to add its rule")
        return
    stamp = os.path.join(ROOT, "build-mac", "firewall.txt")
    now = cdhash(APP)
    _code, listed = output([FIREWALL, "--listapps"])
    if now and read_text(stamp).strip() == now and APP in (listed or ""):
        info("on; the game is let through already")
        return
    if a.dry_run:
        would(f"let {os.path.relpath(APP, ROOT)} through the firewall (socketfilterfw --add, --unblockapp), with an "
              "administrator's password")
        return
    info("letting the game through: macOS now asks for an administrator's password")
    try:
        done = osascript(ADMIN, FIREWALL, APP, "OpenSmash wants to let its game take incoming connections "
                                               "(for hosting a private room).")
    except NoDialogs as e:
        info(f"that did not work ({e}). To do it in Terminal: sudo {FIREWALL} --add {shlex.quote(APP)} && sudo {FIREWALL} "
             f"--unblockapp {shlex.quote(APP)}")
        return
    if done is None:
        info("no password given: macOS asks the first time the game takes connections")
        return
    if now:
        with open(stamp, "w") as f:
            f.write(now + "\n")
    info("the game is let through (a rebuild changes its signature: running this again renews the rule)")


def main(argv=None):
    ap = argparse.ArgumentParser(prog="Install OpenSmash.command", description="Set up OpenSmash on this Mac in one go.")
    ap.add_argument("--game", help="the folder with the game's files (found or asked)")
    ap.add_argument("--keys", help="the folder with prod.keys and title.keys (found or asked)")
    ap.add_argument("--firmware", help="the folder with the firmware's .nca files, for your console's own fonts (optional: "
                                       "found or asked)")
    ap.add_argument("--no-firmware", dest="firmware", action="store_const", const="",
                    help="no firmware: the game uses the open fonts of third_party/fonts_open (no Chinese, Japanese or Korean text)")
    ap.add_argument("--online-name", help="the name other players see online (asked; kept in online_name.txt)")
    ap.add_argument("--jobs", type=int, help="how many files to compile at a time (default: by the memory)")
    ap.add_argument("--skip-build", action="store_true", help="everything but compiling the game")
    ap.add_argument("--no-update", action="store_true", help="don't look for a newer OpenSmash")
    ap.add_argument("--update-only", action="store_true", help="only get the newest OpenSmash (the launcher's Update)")
    ap.add_argument("--no-wizard", action="store_true", help="ask in this window instead of in dialogs")
    ap.add_argument("--no-launcher", action="store_true", help=f"no {LAUNCHER_NAME} in ~/Applications and on the Desktop (with the dialogs: not ticked)")
    ap.add_argument("--keep-launcher", action="store_true", help=f"{LAUNCHER_NAME} only where it is already (an update from the launcher: "
                                                                 "one that was not wanted, or was thrown away, does not come back)")
    ap.add_argument("--yes", action="store_true", help="take the folders found or given, without asking")
    ap.add_argument("--dry-run", action="store_true", help="say what each step would do, do nothing")
    a = ap.parse_args(argv)
    print("OpenSmash setup (macOS)")
    print(f"  {ROOT}")
    if a.dry_run:
        print("  dry run: saying what each step would do, doing nothing")
    try:
        ssl_certificates(a.dry_run)
        if step_update(a):
            step("Starting the updated installer")
            args = [x for x in (argv if argv is not None else sys.argv[1:]) if x != "--no-update"]
            os.execv(sys.executable, [sys.executable, "-u", os.path.join(ROOT, "tools", "mac", "install_mac.py"),
                                      *args, "--no-update"])
        if a.update_only:
            step_header(8, "The OpenSmash launcher")   # (its own name: its time stood under "Get the newest OpenSmash")
            step_opensmash_launcher(a)   # (the launcher's Update: a launcher of the updated sources, or a newer release's)
            print("Update done." if not a.dry_run else "")
            return 0
        step_check_mac(a.dry_run)
        step_tools(a)
        sdl3 = None if a.dry_run or sdl3_ready() else Sdl3Ahead()
        step_python(a)
        if a.dry_run and not os.path.isfile(venv_python()):
            print("\n(dry run) the later steps need OpenSmash's Python; stopping here")
            return 0
        step_sdl3(a, sdl3)
        _code, said = output([FIREWALL, "--getglobalstate"])
        firewall = firewall_state(said)
        files = step_files(a, firewall)
        launcher = None if a.dry_run else launcher_ahead()
        built = step_build(a, files)
        app = step_launchers(a, files, launcher)
        step_firewall(a, files, firewall)
        print()
        if not built:
            print("Setup done." + (" Run Install OpenSmash.command again without --skip-build to build the game."
                                   if a.skip_build and not a.dry_run else ""))
            return 0
        desktop = app and os.path.islink(os.path.join(os.path.expanduser("~"), "Desktop", LAUNCHER_NAME + ".app"))
        where = ((f"{LAUNCHER_NAME} (in ~/Applications, the Applications folder in your home folder; Spotlight finds it)"
                  + (" or on the Desktop" if desktop else "") + ", or ") if app else "") + "Play SSBU.command in this folder"
        if shaders_made():
            print("Everything is ready. Start the game with " + where + ".")
        else:
            print("The game is built, but its shaders are not all made (see above). The next start of the game goes on with them, before "
                  "its menu: " + where + ".")
        print(f"  the game: {os.path.relpath(APP, ROOT)}; its log: build/play.log; the other launchers are in launchers/")
        print("  the first time, macOS asks whether OpenSmash may find devices on your local network: Allow lets it "
              "open your router's port and play with players at home (docs/MACOS.md)")
        return 0
    except Stop as e:
        print(f"\nERROR: {e}")
        print("(everything above is also in install.log)")
        return 1
    except KeyboardInterrupt:
        print("\nStopped. Run Install OpenSmash.command again to carry on from here.")
        return 1


if __name__ == "__main__":
    sys.exit(main())
