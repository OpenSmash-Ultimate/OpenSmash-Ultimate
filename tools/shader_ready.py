"""Whether every shader of this install is prepared: dump/shadercache/prepared.json, and the answer `shader_aot.py --state` prints.

The launchers keep Play shut until it says "ready" (OpenSmash.Core/ShaderGate.cs), so it has to be right after an install, an update, a new
graphics driver and another graphics card. The preparation (tools/shader_aot.py) writes the file as it goes; --state compares it with this PC as
it is now, reads only, takes no lock and starts nothing.

  state     running | ready | failed; --state says also needed, and none (nothing can be prepared on this system)
  key       what it was made for: parts() - another one, and it has to be made again
  done, total, left_s, what    work, not files; left_s null while it is not known
  code      none | disk_full | driver | program | no_vulkan | other; why: one line, in English
  tries     failures in a row; given_up: the run ended by itself, it was not stopped
  missing   what the last run could not make, by its cause (MISSING): pipelines, and the programs that cannot be translated; the names in
            prepared_missing.txt; {} when there is nothing. No reason to say another state than ready: a new run would find the same.
            (A file that could not be written is another thing: that run has failed.)
  files     what the shader files were made from (shader_aot.files_of), once they are all there: a run that finds it so asks the driver alone
  dead      runs in a row that ended without a word and had got nowhere (DEAD_RUNS of them: failed)
  pid, born, started, at       the run, and when it last wrote
"""
import calendar
import hashlib
import json
import os
import re
import subprocess
import sys
import threading
import time

FILE = "prepared.json"
NAMES = "prepared_missing.txt"
MISSING = {"no_file": "whose program has no file", "refused": "the graphics driver refused", "driver_stops": "the graphics driver stops at",
           "not_loaded": "left out for want of memory"}
UNTRANSLATED = "untranslated"   # (programs, not pipelines: a fault of the translator, or of the list)
SIZE = 1024          # (padded: a full disk can still write over it)
DEAD_RUNS = 3
BEAT_S, SILENT_S = 5.0, 30.0
NEW_ENOUGH = 20      # (a run that made this many new ones got somewhere)
EXIT = {"none": 0, "disk_full": 10, "driver": 11, "program": 12, "no_vulkan": 13, "other": 1}
STOPPED = 20         # (a game was started, or it was closed: no failure)
PIPELINE_S = 0.0105  # (what one takes with every processor at it: 10 and 4 processors gave the same, 24/12; until this run's own pace is known)
WHY = {"list": "the list of shaders is a new one", "driver": "the graphics driver is another version", "cards": "the game draws with another graphics card",
       "files": "this version reads other shader files", "draws": "the game draws with another renderer now", "exe": "the game is in another folder"}
WHY_MAC = dict(WHY, driver="macOS is another version", cards="it is another Mac")   # (parts whose "draws" is "metal": tools/mac/shader_state.py)


def digest(*paths):
    """A short checksum of these files' contents ("-" for one that is not there)."""
    h = hashlib.sha1()
    for path in paths:
        try:
            with open(path, "rb") as f:
                h.update(f.read())
        except OSError:
            h.update(b"-")
    return h.hexdigest()[:12]


# ---- the graphics cards, and their drivers -----------------------------------------------------------------------------------------------------
def cards_windows():
    """[("1002:73bf", "32.0.21013.1000")]: the display adapters that are present, with their drivers' versions. SetupAPI and the
    registry: under a millisecond each, where a PowerShell takes a second."""
    import ctypes
    import winreg
    from ctypes import wintypes as w

    class Info(ctypes.Structure):
        _fields_ = [("size", w.DWORD), ("guid", ctypes.c_byte * 16), ("inst", w.DWORD), ("reserved", ctypes.c_void_p)]
    api = ctypes.WinDLL("setupapi")
    api.SetupDiGetClassDevsW.restype = ctypes.c_void_p
    api.SetupDiGetClassDevsW.argtypes = (ctypes.c_void_p, w.LPCWSTR, ctypes.c_void_p, w.DWORD)
    api.SetupDiEnumDeviceInfo.argtypes = (ctypes.c_void_p, w.DWORD, ctypes.POINTER(Info))
    api.SetupDiGetDeviceRegistryPropertyW.argtypes = (ctypes.c_void_p, ctypes.POINTER(Info), w.DWORD, ctypes.c_void_p, ctypes.c_void_p, w.DWORD, ctypes.c_void_p)
    api.SetupDiDestroyDeviceInfoList.argtypes = (ctypes.c_void_p,)
    guid = (ctypes.c_byte * 16).from_buffer_copy(bytes.fromhex("68e9364d25e3ce11bfc108002be10318"))   # (GUID_DEVCLASS_DISPLAY)
    devices = api.SetupDiGetClassDevsW(guid, None, None, 2)   # (DIGCF_PRESENT)
    found = []
    if not devices or devices == ctypes.c_void_p(-1).value:
        return found
    try:
        for i in range(32):
            info = Info(size=ctypes.sizeof(Info))
            if not api.SetupDiEnumDeviceInfo(devices, i, ctypes.byref(info)):
                break

            def text(what):
                buffer = ctypes.create_unicode_buffer(1024)
                return buffer.value if api.SetupDiGetDeviceRegistryPropertyW(devices, ctypes.byref(info), what, None, buffer, 2046, None) else ""
            m = re.search(r"VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})", text(1), re.I)   # (SPDRP_HARDWAREID; one without is virtual or Windows' basic one)
            if not m:
                continue
            version = "?"
            try:
                with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Class" + "\\" + text(9)) as key:   # (SPDRP_DRIVER)
                    version = str(winreg.QueryValueEx(key, "DriverVersion")[0])
            except OSError:
                pass
            found.append((f"{m.group(1)}:{m.group(2)}".lower(), version))
    finally:
        api.SetupDiDestroyDeviceInfoList(devices)
    return sorted(found)


MESA = {"1002": ("libvulkan_radeon.so", "amdvlk64.so"), "8086": ("libvulkan_intel.so", "libvulkan_intel_hasvk.so"), "10de": ("libvulkan_nouveau.so",)}
LIBRARIES = ("/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib", "/usr/local/lib/x86_64-linux-gnu", "/usr/local/lib64")


def cards_linux(drm="/sys/class/drm", nvidia="/sys/module/nvidia/version", libraries=LIBRARIES):
    """As cards_windows. A driver of Mesa's has no version to read: its file's size and date."""
    import glob

    def line(path):
        try:
            with open(path, encoding="ascii", errors="replace") as f:
                return f.readline().strip().lower().removeprefix("0x")
        except OSError:
            return ""
    found = []
    for path in sorted(glob.glob(os.path.join(drm, "card[0-9]*", "device"))):
        vendor = line(os.path.join(path, "vendor"))
        if not vendor:
            continue
        version = line(nvidia) if vendor == "10de" else ""
        for name in MESA.get(vendor, ()) if not version else ():
            for folder in libraries:
                try:
                    s = os.stat(os.path.join(folder, name))
                    version += f"{s.st_size}.{int(s.st_mtime)} "
                    break
                except OSError:
                    continue
        found.append((f"{vendor}:{line(os.path.join(path, 'device'))}", version.strip() or "?"))
    return sorted(set(found))


def cards_mac():
    """The processor's name, which is its graphics' too ("Apple M2"), and macOS' build number, which its Metal driver comes with."""
    r = subprocess.run(["/usr/sbin/sysctl", "-n", "machdep.cpu.brand_string", "kern.osversion"], capture_output=True, text=True, timeout=10)
    lines = r.stdout.split("\n")
    return [(lines[0].strip(), lines[1].strip())] if len(lines) > 1 and lines[0].strip() and lines[1].strip() else []


def cards(tries=3):
    """[] when it cannot be told, after some tries (a driver that is being installed): known() has the last ones."""
    for i in range(tries):
        try:
            found = cards_windows() if os.name == "nt" else cards_linux() if sys.platform.startswith("linux") else cards_mac() if sys.platform == "darwin" else []
        except (OSError, ImportError, AttributeError, ValueError, subprocess.SubprocessError):
            found = []
        if found or os.name != "nt" and not sys.platform.startswith("linux"):
            return found
        time.sleep(0.1 if i + 1 < tries else 0)
    return []


def known(cache):
    """The cards of the last preparation, for a moment in which they cannot be asked: no reason to prepare everything again."""
    try:
        return [(str(a), str(b)) for a, b in (load(cache) or {}).get("cards") or []]
    except (TypeError, ValueError):
        return []


def key_of(parts):
    return hashlib.sha1(json.dumps(parts, sort_keys=True).encode()).hexdigest()[:16]


def short(parts):
    """The parts as the file keeps them, to say what is another one."""
    return {k: hashlib.sha1(str(v).encode()).hexdigest()[:6] for k, v in parts.items()}


def pairs(parts):
    return [list(p) for p in zip(parts.get("cards") or [], parts.get("driver") or [])]


# ---- the file ----------------------------------------------------------------------------------------------------------------------------------------
def load(cache):
    try:
        with open(os.path.join(cache, FILE), encoding="utf-8") as f:
            record = json.loads(f.read())
        return record if isinstance(record, dict) and record.get("state") in ("running", "ready", "failed") else None
    except (OSError, ValueError):
        return None


def save(cache, record):
    """True when it was written: a new file put in its place, or (no room for one, or a reader holds it) over what is there."""
    record = dict(record)
    data = json.dumps(record, ensure_ascii=True)
    while len(data) >= SIZE and (record.get("why") or record.get("what")):
        record["why"], record["what"] = str(record.get("why", ""))[:-40], str(record.get("what", ""))[:-10]
        data = json.dumps(record, ensure_ascii=True)
    data = data.ljust(SIZE - 1).encode("ascii") + b"\n"
    path = os.path.join(cache, FILE)
    new = f"{path}.{os.getpid()}.tmp"
    try:
        with open(new, "wb") as f:
            f.write(data)
        os.replace(new, path)
        return True
    except OSError:
        try:
            os.remove(new)
        except OSError:
            pass
    try:
        with open(path, "r+b") as f:
            f.write(data)
            f.truncate()
        return True
    except OSError:
        return False


def born(pid):
    """When the process with this id began (0: there is none), so that another one with the same id is not taken for it."""
    if os.name == "nt":
        import ctypes
        k = ctypes.WinDLL("kernel32")
        k.OpenProcess.restype = ctypes.c_void_p
        k.GetProcessTimes.argtypes = (ctypes.c_void_p,) + (ctypes.c_void_p,) * 4
        k.GetExitCodeProcess.argtypes = (ctypes.c_void_p, ctypes.c_void_p)
        k.CloseHandle.argtypes = (ctypes.c_void_p,)
        h = k.OpenProcess(0x1000, 0, pid)   # (PROCESS_QUERY_LIMITED_INFORMATION)
        if not h:
            return 0
        times, code = (ctypes.c_uint64 * 4)(), ctypes.c_uint32()
        ok = k.GetProcessTimes(h, *(ctypes.byref(times, 8 * i) for i in range(4))) and k.GetExitCodeProcess(h, ctypes.byref(code))
        k.CloseHandle(h)
        return int(times[0]) if ok and code.value == 259 else 0   # (STILL_ACTIVE)
    if sys.platform == "darwin":
        try:   # ("S Thu Dec 25 04:21:07 2026"; no /proc there)
            r = subprocess.run(["/bin/ps", "-o", "stat=,lstart=", "-p", str(pid)], capture_output=True, text=True, timeout=10, env={"LC_ALL": "C", "TZ": "UTC"})
            words = r.stdout.split()
            return 0 if words[0][0] == "Z" else calendar.timegm(time.strptime(" ".join(words[1:6]), "%a %b %d %H:%M:%S %Y"))
        except (OSError, IndexError, ValueError, subprocess.SubprocessError):
            return 0
    try:
        with open(f"/proc/{pid}/stat", encoding="ascii", errors="replace") as f:
            rest = f.read().rsplit(")", 1)[1].split()
        return 0 if rest[0] in "ZX" else int(rest[19])
    except (OSError, IndexError, ValueError):
        return 0


def alive(record):
    """(a start nobody could tell, 0, is no process that runs: taken for one, its preparation would be running for ever and Play stay shut)"""
    try:
        return bool(record.get("pid")) and born(int(record["pid"])) == int(record.get("born", -1)) != 0
    except (TypeError, ValueError):
        return False


def dead_runs(record):
    """Runs in a row that ended without a word and got nowhere, with this one, which has."""
    return 0 if int(record.get("new") or 0) >= NEW_ENOUGH else int(record.get("dead") or 0) + 1


def answer(cache, parts, pending=""):
    """What --state prints. parts: None when this PC's could not be told (a file of the program is missing). pending: why the files
    that are there do not count, whatever the file says."""
    was = load(cache)
    out = {"state": "needed", "done": 0, "total": 0, "left_s": None, "what": "", "code": "none", "why": "", "tries": 0, "missing": {}, "at": time.time()}
    if parts is None:
        return dict(out, code="program", why="a file of OpenSmash is missing (runtime/gpu_shader_cache.h or media/vulkan_pipelines.warm)")
    if was and was.get("state") == "running" and alive(was):   # (whatever it is made for: it is asked about again when it ends)
        return dict(out, **{k: was[k] for k in ("state", "done", "total", "left_s", "what", "tries", "at") if k in was})
    if not was:
        return dict(out, why="the shaders were not prepared yet")
    if was.get("key") != key_of(parts):
        had, now = was.get("parts") or {}, short(parts)
        words = WHY_MAC if parts.get("draws") == "metal" else WHY
        return dict(out, why="; ".join(words[k] for k in words if had.get(k) != now.get(k)) or "the shaders were prepared for another setting")
    if was["state"] == "failed":
        return dict(out, **{k: was[k] for k in ("state", "done", "total", "what", "code", "why", "tries", "at") if k in was})
    if was["state"] == "running":
        if dead_runs(was) >= DEAD_RUNS:
            return dict(out, state="failed", code="other", why=f"the preparation ended without a word {DEAD_RUNS} times in a row", tries=int(was.get("tries") or 0) + 1)
        return dict(out, why="the preparation was not finished", tries=int(was.get("tries") or 0))
    return dict(out, why=pending) if pending else dict(out, state="ready", missing=was.get("missing") or {}, at=was.get("at", 0))


# ---- the run that makes them --------------------------------------------------------------------------------------------------------------------
class Run:
    """The file while a preparation runs. files, pipelines: how many each step has to make; the count and the time left are both steps' together."""

    def __init__(self, cache, parts, now=time.time):
        self.cache, self.now, self.lock = cache, now, threading.Lock()
        was = load(cache)
        same = was and was.get("key") == key_of(parts)
        # (all of them were made once with this card and this driver, which keeps most: PIPELINE_S said 6 minutes in an update where they
        # took one. The time left is said once this run's own pace is known)
        self.warm = bool(was) and was["state"] == "ready" and was.get("cards") == pairs(parts)
        died = same and was["state"] == "running"
        self.resumed = bool(was and was["state"] == "running")   # (the last run ended without a word: what it was at counts for this one)
        self.files = str((was or {}).get("files") or "")   # (what the files that are there were made from)
        self.read_from = ""   # (what the game's files were when this run began to read them: a mod may be applied meanwhile)
        self.unread = 0   # (files of the game this run could not read: the next one reads them all again)
        self.no_file = int(((was or {}).get("missing") or {}).get("no_file") or 0)
        self.steps = {"files": [0, 0], "pipelines": [0, 0], "direct3d11": [0, 0], "warm": [0, 0]}   # (warm: Linux with Direct3D 11, shader_aot.warm_shaders)
        self.fresh = {}
        self.pace = {}   # (step: when it was first counted, and at how many)
        self.wrote = 0.0
        self.over = False
        self.r = {"state": "running", "key": key_of(parts), "parts": short(parts), "cards": pairs(parts), "done": 0, "total": 0, "left_s": None, "what": "Getting ready", "why": "", "code": "none",
                  "tries": int(was.get("tries") or 0) if same and was["state"] != "ready" else 0, "given_up": False, "dead": dead_runs(was) if died else 0, "new": 0,
                  "missing": (was.get("missing") or {}) if same else {"no_file": self.no_file} if self.no_file else {},   # (what the run that made them said; the programs without a file until the driver's part has counted them)
                  "files": self.files, "pid": os.getpid(), "born": born(os.getpid()), "started": now(), "at": now()}
        if self.r["dead"] >= DEAD_RUNS:   # (said as failed since: this is a try of its own)
            self.r["tries"] += 1
            self.r["dead"] = 0
        self.write(True)

    def write(self, force=False):
        if self.over or not force and self.now() - self.wrote < 1.0:
            return
        self.wrote = self.r["at"] = self.now()
        save(self.cache, self.r)

    def beat(self):
        """Written every BEAT_S seconds whatever happens (one slow call of the driver, a wait for a game): a reader takes a file that is
        still for longer than SILENT_S for a run that hangs."""
        def go():
            while not self.over:
                time.sleep(BEAT_S)
                with self.lock:
                    self.write(True)
        threading.Thread(target=go, daemon=True).start()

    def files_made(self, of):
        with self.lock:
            self.r["files"] = of
            self.write(True)

    def made_for(self, parts):
        with self.lock:
            self.r.update(key=key_of(parts), parts=short(parts), cards=pairs(parts))

    def missing(self, count, names):
        """What the graphics driver's part could not make: how many of each cause, and which. Of the programs that cannot be translated
        ({UNTRANSLATED: n}) the same; each leaves what the other said."""
        def programs(k):
            return k == UNTRANSLATED
        ours = UNTRANSLATED in count
        with self.lock:
            self.r["missing"] = {**{k: n for k, n in self.r["missing"].items() if programs(k) != ours}, **{k: n for k, n in count.items() if n}}
            path = os.path.join(self.cache, NAMES)
            try:
                if self.r["missing"]:
                    lines = []
                    if os.path.exists(path):
                        with open(path, encoding="utf-8", errors="replace") as f:
                            lines = [n for n in f.read().splitlines() if n.startswith("program ") != ours]
                    lines += [("program " if ours else "") + n for n in names]
                    with open(path, "w", encoding="utf-8", newline="\n") as f:
                        f.write("".join(n + "\n" for n in lines))
                elif os.path.exists(path):
                    os.remove(path)
            except OSError:   # (the count alone)
                pass

    def say(self, what):
        with self.lock:
            self.r["what"] = what
            self.write(True)

    def reading(self, what):
        with self.lock:
            self.r["what"] = what
            self.write()

    def waiting(self, what, since):
        """A wait of any length, its minutes counted: what a reader sees changes, so it does not take the run for one that hangs."""
        minutes = int((self.now() - since) / 60)
        what += f" ({minutes} min)" if minutes else ""
        if self.r["what"] != what:
            self.say(what)

    def expect(self, step, total, done=0):
        with self.lock:
            self.steps[step] = [done, total]
            self.pace.pop(step, None)
            self.count()

    def progress(self, step, done, total=None, new=None):
        """done of the step's total; new: how many this run really made so far (not found made)."""
        with self.lock:
            s = self.steps[step]
            s[0] = max(s[0], done)
            s[1] = max(s[1], total or 0, s[0])
            if new is not None:
                self.fresh[step] = max(self.fresh.get(step, 0), new)
                self.r["new"] = sum(self.fresh.values())
            # (the driver's first pipelines come after a wait, all at once: on 4 processors 323 of 20,930 after 42 s. With the wait in it
            # their pace said 53 minutes where 4 were left: it is taken from the first that came)
            if step not in self.pace or step == "pipelines" and self.pace[step][1] == 0 < s[0]:
                self.pace[step] = (self.now(), s[0])
            self.count()

    def count(self):
        left, known = 0.0, True
        for step, (done, total) in self.steps.items():
            if done >= total:
                continue
            t0, d0 = self.pace.get(step, (0, done))
            if done - d0 >= 20 and self.now() - t0 >= 3:
                left += (total - done) * (self.now() - t0) / (done - d0)
            elif step == "pipelines" and not self.warm:
                left += (total - done) * PIPELINE_S
            else:
                known = False
        self.r["done"], self.r["total"] = sum(s[0] for s in self.steps.values()), sum(s[1] for s in self.steps.values())
        self.r["left_s"] = int(left + 0.5) if known and self.r["total"] else None
        self.write()

    def end(self, code="none", why=""):
        """Ready, or failed with a code. The exit code."""
        with self.lock:
            if code == "none":
                self.r.update(state="ready", done=self.r["total"], left_s=0, what="", why="", code="none", tries=0, dead=0)
            else:
                self.r.update(state="failed", left_s=None, why=why, code=code, tries=self.r["tries"] + 1, given_up=True, dead=0)
            self.write(True)
            self.over = True
        return EXIT[code]

    def stopped(self):
        """Closed, or a game was started: not finished, and no failure."""
        with self.lock:
            self.r.update(new=max(self.r["new"], NEW_ENOUGH), pid=0)   # (not one that ended without a word)
            self.write(True)
            self.over = True
        return STOPPED
