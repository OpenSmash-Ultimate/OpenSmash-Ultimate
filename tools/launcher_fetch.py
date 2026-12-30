#!/usr/bin/env python3
"""The OpenSmash launcher for Linux and macOS (OpenSmash.Avalonia: the same launcher as Windows', with the account
sign-in the official lobbies need) put beside this folder's game:

    python3 tools/launcher_fetch.py [--release | --build] [--force] [--dry-run]

Linux: ./OpenSmash-Launcher (one program; not ./OpenSmash.Avalonia, the launcher's source folder). macOS: ./OpenSmash.Avalonia.app. opensmash-launcher.sh and
"OpenSmash Launcher.command" start it when it is there, else the web launcher (tools/weblauncher).

Where it comes from (default: the first that works; nothing is done when the one here is already this folder's version):
  1. in a git checkout only (a player's folder never builds it, 0.6.4: that takes minutes), or with --build: built here from
     this folder's sources (tools/build_avalonia.py) when the .NET SDK is installed - the launcher then matches this
     folder exactly; again only when its sources changed (build/cache/launcher_built.txt);
  2. the newest release's build for this computer (release.yml: OpenSmash-linux-x64.tar.gz,
     OpenSmash-macos-arm64.tar.gz, OpenSmash-macos-x64.tar.gz), named with its SHA-256 in the release's
     opensmash-release.json ("launcher"), checked before anything is unpacked; again only for a newer release
     (build/cache/launcher_release.txt). Only the program (or the .app) is taken from the archive, and on Linux
     (v0.5.5) the fighter icons' opensmash-fighter-icons.zip beside it, where the launcher looks for them
     (OpenSmash.Core/Fighters.cs; macOS: inside the .app). OPENSMASH_ICON_PACK=0: not taken.
  (0.6.4) A folder of a pre-release (its tools/source_version.txt names the commit of a tag like v0.6.4-rc.2) takes that
  release's launcher: the latest release's is an older version's.
Nothing here is needed to play: when neither works the web launcher stays. Only the standard library is used.
"""
import argparse
import contextlib
import hashlib
import http.client
import io
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import time
import urllib.error
import urllib.request
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REPO = "OpenSmash-Ultimate/OpenSmash-Ultimate"
LATEST = "https://github.com/" + REPO + "/releases/latest/download/opensmash-release.json"
MANIFEST = "https://github.com/" + REPO + "/releases/download/{tag}/opensmash-release.json"
REFS = "https://github.com/" + REPO + ".git/info/refs?service=git-upload-pack"
ASSET = "https://github.com/" + REPO + "/releases/download/v{version}/{name}"
PROGRAM = "OpenSmash-Launcher"
ARCHIVED = "OpenSmash.Avalonia"
APP = "OpenSmash.Avalonia.app"
ICONS = "opensmash-fighter-icons.zip"
ICONS_MAX = 16 << 20
# One download of the launcher (about 50 MB): the longest it may take in all, a line every so often, and when the
# connection is given up for a new one: nothing for STALL seconds, or less than SLOW bytes a second over WINDOW seconds.
# (The game does not need it, so nobody waits long: what came by then is kept, and the next try goes on from there.)
LIMIT, SAY, STALL, WINDOW, SLOW, RECONNECTS = 300, 10, 30, 30, 100 << 10, 3
ASK_LIMIT = 60   # (the release's small answers: its list of files, the tags)
# the manifest's launcher keys (tools/release/make_release.py LAUNCHERS) and the dotnet runtime ids
KEYS = {"linux-x64": "linux-x64", "macos-arm64": "osx-arm64", "macos-x64": "osx-x64"}
SOURCES = ("OpenSmash.Avalonia", "OpenSmash.Core", os.path.join("OpenSmash.Launcher", "SettingDefaults.cs"), "locales")


class Error(Exception):
    pass


def platform_key(system=None, machine=None):
    """this computer's launcher build: "linux-x64", "macos-arm64", "macos-x64"; None: none is made for it"""
    system = (system or platform.system()).lower()
    machine = (machine or platform.machine()).lower()
    if system == "linux" and machine in ("x86_64", "amd64"):
        return "linux-x64"
    if system == "darwin":
        return "macos-arm64" if machine in ("arm64", "aarch64") else "macos-x64" if machine in ("x86_64", "amd64") else None
    return None


def installed(root, key):
    """the launcher's path in root for key (it may not be there)"""
    return os.path.join(root, APP if key.startswith("macos") else PROGRAM)


def download(url):
    """one of the release's small answers, never waited for longer than ASK_LIMIT"""
    return steady(url, lambda line: None, ASK_LIMIT)


def steady(url, log=print, limit=None, what="the OpenSmash launcher", opened=urllib.request.urlopen, now=time.monotonic,
           sleep=time.sleep, data=None):
    """a file of github.com: says how far it is and how fast; a connection that stands still or
    crawls is given up and the file goes on over a new one, where it stopped; Error after limit seconds in all.
    (0.6.4: a tester's update stood 40 minutes here, without a word, on a line that had just brought 18 MB in 2 s:
    urlopen's time-out is for each wait for data, not for the whole file.) data: a bytearray with the file's first part,
    if any is there already; what came stays in it after an Error."""
    if not url.startswith("https://github.com/"):
        raise Error(f"not a GitHub address: {url}")
    data = bytearray() if data is None else data
    t0, total, left, why, limit = now(), 0, RECONNECTS, "", limit or LIMIT

    def late():
        return Error(f"{url}: not complete after {(now() - t0) / 60:.0f} minutes ({len(data) / 2**20:.0f}"
                     + (f" of {total / 2**20:.0f}" if total else "") + " MB): tried again the next time")
    while True:
        headers, first = {"User-Agent": "OpenSmash-launcher-fetch"}, len(data)
        if data:
            headers["Range"] = f"bytes={len(data)}-"
        try:
            with opened(urllib.request.Request(url, headers=headers), timeout=max(1, min(STALL, limit - (now() - t0)))) as r:
                if data and (r.status != 206 or not (r.headers.get("Content-Range") or "").startswith(f"bytes {len(data)}-")):
                    data.clear()   # (the server sends the file from its start)
                    if r.status == 206:
                        raise OSError("another part of the file than the one asked for")
                length = int(r.headers.get("Content-Length") or 0)
                total = len(data) + length if length else 0
                said = began = now()
                had = first = len(data)
                while True:
                    chunk = r.read1(1 << 18)
                    t = now()
                    if not chunk:
                        break
                    data += chunk
                    if t - t0 > limit and (not total or len(data) < total):
                        raise late()
                    if t - said >= SAY:
                        log(f"{what}: {len(data) / 2**20:.0f}" + (f" of {total / 2**20:.0f}" if total else "")
                            + f" MB, {(len(data) - had) / 1024 / max(t - began, 0.001):,.0f} KB/s")
                        said = t
                    if t - began >= WINDOW:
                        if left and (len(data) - had) / (t - began) < SLOW and (not total or len(data) < total):
                            first = len(data)   # (such a connection gives no new tries)
                            why = f"only {(len(data) - had) / 1024 / (t - began):,.0f} KB/s"
                            break
                        began, had = t, len(data)
                if not chunk:
                    if not total or len(data) >= total:
                        if limit == LIMIT:
                            log(f"{what}: {len(data) / 2**20:.1f} MB in {now() - t0:.0f}s")
                        return bytes(data)
                    why = "the connection ended early"
                if len(data) - first >= 1 << 20:
                    left = RECONNECTS
        except (OSError, http.client.HTTPException) as e:   # (a time-out is one too)
            why = str(e) or type(e).__name__
            if isinstance(e, urllib.error.HTTPError) and e.code == 416 and data:
                data.clear()   # (the file has no more bytes after these: they are not its first part)
                continue
            if len(data) - first >= 1 << 20:   # (it brought a good piece: the tries begin again)
                left = RECONNECTS
            if not left or (isinstance(e, urllib.error.HTTPError) and e.code < 500 and e.code != 429):
                raise Error(f"{url}: {why}") from None
        if not left:
            raise Error(f"{url}: {why}")
        if now() - t0 > limit:
            raise late()
        sleep((10, 5, 2)[min(left, 3) - 1])
        left -= 1
        log(f"{what}: {why}; going on over a new connection, from {len(data) / 2**20:.0f} MB")


def kept(url, root, sha, log=print, get=steady):
    """steady's file with this SHA-256, going on from what an earlier try left in build/cache (0.6.4: a line of half a Mbit
    brings the launcher in more than LIMIT; each update began again from nothing). The part's name is the file's SHA-256:
    another release's part is never joined to it, and goes."""
    path, data = stamp(root, f"launcher_{sha}.partial"), bytearray()
    folder = os.path.dirname(path)
    for name in os.listdir(folder) if os.path.isdir(folder) else ():
        if re.fullmatch(r"launcher_[0-9a-f]{64}\.partial(\.new)?", name) and name != os.path.basename(path):   # (.new: stopped while it was written)
            os.remove(os.path.join(folder, name))
    if os.path.isfile(path):
        with open(path, "rb") as f:
            data += f.read()
        log(f"the OpenSmash launcher: going on from the {len(data) / 2**20:.0f} MB an earlier try left")
    had = bool(data)
    try:
        whole = get(url, log, data=data)
        if had and hashlib.sha256(whole).hexdigest() != sha:
            log("the OpenSmash launcher: the part left by an earlier try was damaged; from the start again")
            data = bytearray()
            whole = get(url, log, data=data)
    except BaseException:   # (stopped by the player too)
        if len(data) >= 1 << 20:
            try:
                os.makedirs(folder, exist_ok=True)
                with open(path + ".new", "wb") as f:
                    f.write(data)
                os.replace(path + ".new", path)
            except OSError as e:   # (a full disk: what stopped the download is still what is said)
                log(f"the OpenSmash launcher: what came is not kept for the next try ({e.strerror or e})")
                with contextlib.suppress(OSError):
                    os.remove(path + ".new")
        raise
    if os.path.exists(path):
        os.remove(path)
    return whole


def pick(manifest, key):
    """(version, file name, sha256) of the release's launcher for key; Error when the release has none"""
    if not isinstance(manifest, dict) or manifest.get("schema") != 1:
        raise Error("the release's opensmash-release.json is not one this tool reads")
    entry = (manifest.get("launcher") or {}).get(key)
    version = manifest.get("version")
    if not isinstance(entry, dict) or not isinstance(version, str):
        raise Error(f"the newest release has no launcher for {key}")
    name, sha = entry.get("file"), entry.get("sha256")
    if not isinstance(name, str) or "/" in name or "\\" in name or not isinstance(sha, str) or len(sha) != 64:
        raise Error("the release's launcher entry is not valid")
    return version, name, sha.lower()


# ---- (0.6.4) pre-releases -------------------------------------------------------------------------------------
# The latest release (GitHub's releases/latest) is never a pre-release: a tester's folder must not be compared with it, nor
# given its launcher. The tags and their commits come from github.com itself (what git asks), not the API and its hourly limit.
def version_key(tag):
    """a release tag as something to sort by (v0.6.3 < v0.6.4-osopt.2 < v0.6.4-rc.2 < v0.6.4); None: not a version's tag"""
    m = re.fullmatch(r"v(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.]+))?", tag)
    if not m:
        return None
    pre = tuple((0, int(p), "") if p.isdigit() else (1, 0, p) for p in m[4].split(".")) if m[4] else ()
    return (int(m[1]), int(m[2]), int(m[3])), not m[4], pre


def is_pre(tag):
    key = version_key(tag)
    return key is not None and not key[1]


def repo_tags(get=download):
    """{tag: commit} of the repository (an annotated tag: the commit it names)"""
    tags = {}
    for sha, name, peeled in re.findall(rb"([0-9a-f]{40}) refs/tags/([^\n\0^]+)(\^\{\})?", get(REFS)):
        name = name.decode("utf-8", "replace")
        if peeled or name not in tags:
            tags[name] = sha.decode()
    if not tags:
        raise Error("GitHub's answer names no version")
    return tags


def source_commit(root):
    """the commit this folder's sources are (tools/source_version.txt), or None"""
    try:
        with open(os.path.join(root, "tools", "source_version.txt"), encoding="utf-8", errors="replace") as f:
            m = re.match(r"\s*([0-9a-fA-F]{40})\b", f.read())
        return m[1].lower() if m else None
    except OSError:
        return None


AGAIN = (5, 10)   # (seconds before a release that was not found is asked for again)


def published(tag, commit, get=download, sure=False):
    """the tag's opensmash-release.json when its release is out and made from commit; None: a draft, taken back, none.
    sure: one "not found" is not believed, only one that repeats (AGAIN): two minutes after 0.6.4-rc.5 was published GitHub
    did not find it once, and then every time. Error: any other answer, GitHub could not be asked."""
    for pause in (*(AGAIN if sure else ()), None):
        try:
            manifest = json.loads(get(MANIFEST.format(tag=tag)).decode("utf-8"))
            break
        except ValueError:
            raise Error(f"GitHub's answer about {tag} could not be read") from None
        except Error as e:
            if not re.search(r"HTTP Error 404\b", str(e)):
                raise
        if pause is None:
            return None
        time.sleep(pause)
    if isinstance(manifest, dict) and manifest.get("commit") == commit:
        return manifest
    if sure:   # (it is out, so it was not taken back: an answer from before it was replaced, or the tag was moved)
        raise Error(f"GitHub's {tag} is another version than its tag's just now")
    return None


# (0.6.4) The version these sources are for: tools/release_version.txt, raised with the first commit of the next version. An
# older release's launcher goes by its own number: beside newer files it sees "not the release's sources" and puts its release
# back by itself at its next start (a folder of 0.6.4 not released yet: its setup took 0.6.3's launcher, which replaced 274 files
# and removed 245). So no older launcher is put here, and an update never writes older files over newer ones
# (install_linux.py, install_mac.py; install_opensmash.ps1 has the same).
def read_version(text):
    """(x, y, z) of "0.6.4", "v0.6.4-rc.5"; None: no version"""
    m = re.match(r"\s*v?(\d+)\.(\d+)\.(\d+)(?![\d.])", text or "")
    return (int(m[1]), int(m[2]), int(m[3])) if m else None


def older_than_sources(root, text):
    """whether text (a release's version, or another version's release_version.txt; None: it has none, so before 0.6.4) is
    older than this folder's sources. A folder that does not say its version: never."""
    try:
        with open(os.path.join(root, "tools", "release_version.txt"), encoding="utf-8", errors="replace") as f:
            mine = read_version(f.read())
    except OSError:
        return False
    return mine is not None and (read_version(text) or (0, 0, 0)) < mine


def follows_testing(root):
    """config/update_channel.txt says testing: every pre-release, chosen by the player"""
    try:
        with open(os.path.join(root, "config", "update_channel.txt"), encoding="utf-8", errors="replace") as f:
            return f.read().strip().lower() == "testing"
    except OSError:
        return False


def test_release(root, commit=None, get=None):
    """(tag, commit) of the release a tester's folder goes to; None: not a tester's folder (its commit is no pre-release's
    and config/update_channel.txt does not say testing). Of a pre-release: the newest among its own version's
    pre-releases and the final versions, so 0.6.4-rc.2 goes to 0.6.4 and never to 0.6.5-rc.1; with "testing" every
    pre-release (as OpenSmash.Core Releases.Offered). Never an older one. Error: GitHub did not answer, or its release was
    taken back and nothing newer is out."""
    get = get or download
    commit, testing = commit or source_commit(root), follows_testing(root)
    tags = repo_tags(get)
    own = max((t for t, c in tags.items() if c == commit and version_key(t)), key=version_key, default=None)
    mine = own is not None and is_pre(own)
    if not mine and not testing:
        return None
    base = version_key(own)[0] if mine else None
    for tag in sorted((t for t in tags if version_key(t)), key=version_key, reverse=True):
        if own and version_key(tag) < version_key(own):
            break
        if is_pre(tag) and not testing and version_key(tag)[0] != base:
            continue
        if published(tag, tags[tag], get, sure=tag == own):
            return tag, tags[tag]
    raise Error(f"{own} is not published any more, and nothing newer is" if own else "GitHub finds no release just now")


def _safe_members(tar, prefix):
    """the archive's regular files and folders under prefix ("./OpenSmash.Avalonia", "./OpenSmash.Avalonia.app/");
    anything else (a link, a device, an absolute path, "..") stops it"""
    out = []
    for m in tar.getmembers():
        name = m.name[2:] if m.name.startswith("./") else m.name
        if name.startswith("/") or ".." in name.replace("\\", "/").split("/"):
            raise Error(f"an unsafe path in the archive: {m.name}")
        if not (name == prefix or name.startswith(prefix + "/")):
            continue
        if not (m.isfile() or m.isdir()):
            raise Error(f"not a plain file in the archive: {m.name}")
        out.append((name, m))
    if not out:
        raise Error(f"the archive has no {prefix}")
    return out


def unpack_icons(data, root, env=None):
    """(v0.5.5) the archive's opensmash-fighter-icons.zip into root, beside the program (replaced in one step); True when
    put there. None in the archive (a release before 0.5.5), one too big or not a plain file, OPENSMASH_ICON_PACK=0:
    nothing is done (the launcher then downloads the release's copy once, or shows initials)."""
    env = os.environ if env is None else env
    if (env.get("OPENSMASH_ICON_PACK") or "").strip().lower() in ("0", "off", "false"):
        return False
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tar:
        for m in tar.getmembers():
            if (m.name[2:] if m.name.startswith("./") else m.name) != ICONS:
                continue
            if not m.isfile() or m.size > ICONS_MAX:
                return False
            tmp = os.path.join(root, "." + ICONS + "." + uuid.uuid4().hex)
            try:
                with tar.extractfile(m) as src, open(tmp, "wb") as out:
                    shutil.copyfileobj(src, out)
                os.replace(tmp, os.path.join(root, ICONS))
                return True
            finally:
                if os.path.exists(tmp):
                    os.remove(tmp)
    return False


def unpack(data, key, root):
    """the program (Linux) or the .app (macOS) from the archive's bytes into root, replacing the one there in one
    step (a staging copy renamed); the path put in place"""
    target = installed(root, key)
    prefix = APP if key.startswith("macos") else ARCHIVED
    stage = os.path.join(root, ".OpenSmash-fetch-" + uuid.uuid4().hex)
    try:
        with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tar:
            members = _safe_members(tar, prefix)
            os.makedirs(stage)
            for name, m in members:
                dest = os.path.join(stage, *name.split("/"))
                if m.isdir():
                    os.makedirs(dest, exist_ok=True)
                    continue
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with tar.extractfile(m) as src, open(dest, "wb") as out:
                    shutil.copyfileobj(src, out)
                os.chmod(dest, 0o755 if m.mode & 0o111 else 0o644)
        built = os.path.join(stage, prefix)
        if not os.path.exists(built):
            raise Error(f"the archive has no {prefix}")
        if not key.startswith("macos") and os.path.isdir(target) and not os.path.islink(target):
            raise Error(f"{target} is a folder: the launcher is not put there")
        if os.path.isdir(target) and not os.path.islink(target):
            old = os.path.join(root, ".OpenSmash-old-" + uuid.uuid4().hex)
            os.rename(target, old)
            try:
                os.rename(built, target)
            except OSError:
                os.rename(old, target)
                raise
            shutil.rmtree(old, ignore_errors=True)
        else:
            os.replace(built, target)   # (a running launcher keeps its old file open: replaced, not overwritten)
        if not key.startswith("macos"):
            unpack_icons(data, root)
        return target
    finally:
        shutil.rmtree(stage, ignore_errors=True)


def stamp(root, name):
    return os.path.join(root, "build", "cache", name)


def read_stamp(root, name):
    try:
        with open(stamp(root, name), encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return ""


def write_stamp(root, name, text):
    os.makedirs(os.path.dirname(stamp(root, name)), exist_ok=True)
    with open(stamp(root, name), "w", encoding="utf-8", newline="\n") as f:
        f.write(text + "\n")


def fetch_release(root, key, get=download, force=False, log=print, dry_run=False):
    """the newest release's launcher for key into root; the path, or None when it was already there"""
    manifest = json.loads(get(LATEST).decode("utf-8"))
    commit = source_commit(root)
    if commit and isinstance(manifest, dict) and manifest.get("commit") != commit:
        # (0.6.4) the sources are not the latest release's: a pre-release's take their own release's launcher
        for tag in [t for t, c in repo_tags(get).items() if c == commit and is_pre(t)]:
            manifest = published(tag, commit, get, sure=True)
            if manifest is None:
                raise Error(f"this folder is {tag}'s, which is not published any more: no launcher for it")
    version, name, sha = pick(manifest, key)
    if older_than_sources(root, version):
        raise Error(f"the latest release ({version}) is older than this folder's files, and its launcher would put its own files "
                    f"back: not used. This version's launcher, once it is out: https://github.com/{REPO}/releases")
    if not force and read_stamp(root, "launcher_release.txt") == f"{version} {sha}" and os.path.exists(installed(root, key)):
        log(f"the OpenSmash launcher {version} is already here")
        return None
    if dry_run:
        log(f"would download the OpenSmash launcher {version} ({name})")
        return None
    url = ASSET.format(version=version, name=name)
    data = kept(url, root, sha, log) if get is download else get(url)
    if hashlib.sha256(data).hexdigest() != sha:
        raise Error(f"{name} does not match the SHA-256 its release names: not used")
    path = unpack(data, key, root)
    write_stamp(root, "launcher_release.txt", f"{version} {sha}")
    log(f"the OpenSmash launcher {version}: {path}")
    return path


def sources_hash(root):
    """what the launcher is built from, as one hash (a change means: build it again)"""
    h = hashlib.sha256()
    for top in SOURCES:
        path = os.path.join(root, top)
        files = [path] if os.path.isfile(path) else sorted(
            os.path.join(d, f) for d, dirs, fs in os.walk(path) for f in fs
            if not ({"bin", "obj"} & set(os.path.relpath(d, path).split(os.sep))))
        for f in files:
            h.update(os.path.relpath(f, root).replace(os.sep, "/").encode() + b"\0")
            with open(f, "rb") as fh:
                h.update(hashlib.sha256(fh.read()).digest())
    return h.hexdigest()


def can_build(root):
    if not os.path.isfile(os.path.join(root, "OpenSmash.Avalonia", "OpenSmash.csproj")) or not shutil.which("dotnet"):
        return False
    try:
        r = subprocess.run(["dotnet", "--list-sdks"], capture_output=True, text=True, timeout=60)
    except (OSError, subprocess.SubprocessError):
        return False
    return r.returncode == 0 and any(line[:1].isdigit() for line in r.stdout.splitlines())


def builds_here(root):
    """whether root builds its own launcher without being asked to: a git checkout (.git, a file in a worktree) with the
    .NET SDK. GitHub's zip of the sources is not one"""
    return os.path.exists(os.path.join(root, ".git")) and can_build(root)


def is_ours(root, key, run=subprocess.run):
    """the launcher in root is a published one of root's very sources: it names their commit itself (--source-info, no window)"""
    commit, place = source_commit(root), installed(root, key)
    program = os.path.join(place, "Contents", "MacOS", ARCHIVED) if key.startswith("macos") else place
    if not commit or not os.path.isfile(program):
        return False
    try:
        r = run([program, "--source-info"], stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20)
        said = json.loads(r.stdout) if r.returncode == 0 else None
    except (OSError, ValueError, subprocess.SubprocessError):   # (one that does not run is not kept for its name)
        return False
    return isinstance(said, dict) and str(said.get("Revision")).lower() == commit


def build(root, key, force=False, log=print, dry_run=False, run=subprocess.run):
    """the launcher built from root's sources; the path, or None when it was already built from them"""
    want = sources_hash(root)
    if not force and read_stamp(root, "launcher_built.txt") == want and os.path.exists(installed(root, key)):
        log("the OpenSmash launcher is already built from these sources")
        return None
    if dry_run:
        log("would build the OpenSmash launcher from this folder's sources (.NET SDK)")
        return None
    log("building the OpenSmash launcher from this folder's sources (.NET SDK; a few minutes the first time)")
    r = run([sys.executable, os.path.join(root, "tools", "build_avalonia.py"), "--rid", KEYS[key]])
    if r.returncode != 0:
        raise Error("the launcher's build did not finish")
    write_stamp(root, "launcher_built.txt", want)
    return installed(root, key)


def ensure(root=ROOT, how="auto", force=False, log=print, dry_run=False, get=download):
    """the launcher beside the game, by how ("auto", "build", "release"); True when one is there after it"""
    key = platform_key()
    if key is None:
        log(f"no OpenSmash launcher is made for this computer ({platform.system()} {platform.machine()}): the web launcher stays")
        return False
    if dry_run:   # (nothing asked of the network, nothing built)
        log("would put the OpenSmash launcher here: " + ("built with the .NET SDK" if (can_build if how == "build" else builds_here)(root) and how != "release"
                                                          else "the newest release's") + f" ({key})")
        return os.path.exists(installed(root, key))
    if how == "auto" and not force and os.environ.get("OPENSMASH_LAUNCHER_REBUILDS") == "1" and os.path.exists(installed(root, key)):
        # (0.6.4: a step of its own update; it takes the release's by itself, OpenSmash.Core/UnixLauncher.cs, as on Windows)
        log("the OpenSmash launcher replaces itself: left alone")
        return True
    building = can_build(root) if how == "build" else how == "auto" and builds_here(root)
    if how != "build" and not building and not force and is_ours(root, key):
        log("the OpenSmash launcher here is already this version's")
        return True
    errors = []
    if building:
        try:
            build(root, key, force, log, dry_run)
            return True
        except Error as e:
            errors.append(str(e))
    elif how == "build":
        errors.append("the .NET SDK is not installed")
    if how in ("auto", "release"):
        try:
            fetch_release(root, key, get, force, log, dry_run)
            return True
        except (Error, ValueError, OSError, tarfile.TarError) as e:
            errors.append(str(e) or type(e).__name__)
    there = os.path.exists(installed(root, key))
    log(f"the OpenSmash launcher could not be brought here ({'; '.join(errors)}). "
        + ("The one already here stays" if there else "The setup goes on without it, and the web launcher opens instead (no sign-in there)")
        + f". To get it, start this setup again later, or take it from https://github.com/{REPO}/releases")
    return there


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    g = ap.add_mutually_exclusive_group()
    g.add_argument("--build", dest="how", action="store_const", const="build", help="only build it here (.NET SDK)")
    g.add_argument("--release", dest="how", action="store_const", const="release", help="only download the newest release's")
    ap.add_argument("--force", action="store_true", help="again, even when it is already up to date")
    ap.add_argument("--dry-run", action="store_true", help="say what would be done")
    ap.add_argument("--root", default=ROOT, help=argparse.SUPPRESS)
    a = ap.parse_args(argv)
    return 0 if ensure(a.root, a.how or "auto", a.force, dry_run=a.dry_run) else 1


if __name__ == "__main__":
    sys.exit(main())
