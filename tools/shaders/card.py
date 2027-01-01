"""Which graphics card the game draws with: asked of the game itself (ssbu --drawing-card, runtime/gpu_vk_card.c).

The shader files, the driver's pipelines and "ready" are all that one card's. Other graphics chips in the PC do not count: one
that is there, comes, goes or gets a new driver is no reason to make other files, or to make them again.

It also says which translation of the programs it reads there: two things about a card decide that (runtime/gpu_vk_card.h), and
files made for the other answer are files the game never opens.

The answer is kept (drawing_card.json) for as long as nothing it could depend on has changed: the adapters and their drivers, the
card the player chose, and the game's program. Without a program that can say it (a first build that is still running, an older
one) it is guessed from the adapters."""
import json
import mmap
import os
import re
import subprocess
import sys
from typing import NamedTuple

KEPT = "drawing_card.json"
QUESTION = "--drawing-card"
ASK_S = 15.0
FETCH_DRIVER = 555   # (the guess: NVIDIA's first driver with VK_EXT_legacy_vertex_attributes)
# (the guess: a laptop's NVIDIA card before its processor's AMD or Intel graphics, an AMD card before an Intel processor's)
GUESS = ("10de", "1002", "8086")


class Card(NamedTuple):
    id: str          # "10de:2684"
    driver: str      # its version, as the system has it
    exact: bool      # reads the exact-f32tof16 translation (#353)
    vertices: bool   # fetches the vertices itself: its vertex programs are without the fetch


def by_hand(name):
    """What the game's own reading of this variable gives (runtime/gpu_vk_card.c by_hand); None: not set."""
    value = os.environ.get(name, "").strip()
    return None if not value else bool(re.match(r"[+-]?0*[1-9]", value))


def of(card):
    """A card nobody asked about, with what the game most likely says of it."""
    if isinstance(card, Card):
        return card
    name, driver = card[0], str(card[1])
    vendor = name.split(":")[0]
    exact, vertices = by_hand("SSBU_EXACT_F16"), by_hand("SSBU_VK_VERTEX_INPUT")
    digits = re.sub(r"\D", "", ".".join(driver.split(".")[-2:]))   # (Windows: 32.0.16.2140 is NVIDIA's 621.40)
    number = int(digits[-5:-2] or 0) if driver.count(".") == 3 else int((re.match(r"\d+", driver) or [0])[0])
    # (Linux: AMD's cards draw with Mesa's RADV nearly everywhere, the Steam Deck too, which reads the plain translation. And a driver without a
    # version of its own, Mesa's, comes here as a file's size: no version of NVIDIA's has four digits)
    return Card(name, driver, vendor == "1002" and not sys.platform.startswith("linux") if exact is None else exact,
                vendor == "10de" and FETCH_DRIVER <= number < 1000 if vertices is None else vertices)


def program(root):
    return os.path.join(root, "build-linux", "ssbu") if sys.platform.startswith("linux") else os.path.join(root, "build", "ssbu.exe")


def chosen(root):
    """display.ini's gpu as the game reads it, SSBU_GPU over it."""
    if os.environ.get("SSBU_GPU"):
        return os.environ["SSBU_GPU"].strip()
    value = "auto"
    try:
        with open(os.environ.get("SSBU_DISPLAY") or os.path.join(root, "config", "display.ini"), encoding="utf-8", errors="replace") as f:
            for line in f:
                m = re.match(r"\s*gpu\s*=(.*)$", line, re.I)
                if m:
                    value = re.split(r"\s[;#]", m.group(1))[0].strip()
    except OSError:
        pass
    return value or "auto"


def can_say(exe):
    """Whether this program knows the question. One that does not would take it for the game's folder, and start."""
    try:
        with open(exe, "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as data:
            return data.find(QUESTION.encode()) >= 0
    except (OSError, ValueError):
        return False


def ask(root, exe):
    """What the game says, or None: {"vendor", "device", "driver", "exact_f16", "vertex_input", "cards", "name"}, or {"none": why}."""
    env = dict(os.environ, SSBU_ERROR_DIALOG="0")
    try:
        r = subprocess.run([exe, QUESTION], cwd=root, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                           timeout=ASK_S, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        said = json.loads(r.stdout.decode("utf-8", "replace").strip().splitlines()[-1])
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return None
    if not isinstance(said, dict):
        return None
    if r.returncode == 0 and all(re.fullmatch(r"[0-9a-f]{4,8}", str(said.get(k))) for k in ("vendor", "device")) and all(said.get(k) in (0, 1) for k in ("exact_f16", "vertex_input")):
        return said
    return {"none": str(said["none"])} if "none" in said else None


def guess(adapters):
    for vendor in GUESS:
        for a in adapters:
            if a[0].split(":")[0] == vendor:
                return of(a)
    return of(adapters[0]) if adapters else None


def _stamp(exe):
    try:
        s = os.stat(exe)
        return [s.st_size, s.st_mtime_ns]
    except OSError:
        return None


def _kept(cache, wanted=None):
    try:
        with open(os.path.join(cache, KEPT), encoding="utf-8") as f:
            note = json.load(f)
        return note["said"] if wanted in (None, note["for"]) and isinstance(note["said"], dict) else None
    except (OSError, ValueError, KeyError, TypeError):
        return None


def _keep(cache, wanted, said):
    path = os.path.join(cache, KEPT)
    try:
        with open(f"{path}.{os.getpid()}.tmp", "w", encoding="utf-8", newline="\n") as f:
            json.dump({"for": wanted, "said": said}, f)
        os.replace(f.name, path)
    except OSError:   # (asked again next time)
        pass


def _card(said, adapters):
    name = f"{said['vendor']}:{said['device']}"
    driver = next((a[1] for a in adapters if a[0] == name), str(said.get("driver", "?")))
    return Card(name, driver, bool(said["exact_f16"]), bool(said["vertex_input"]))


def drawing(root, cache, adapters, again=False):
    """The card the game draws with (Card), its driver's version as the adapters' list has it. None: no adapter is known.
    adapters: shader_ready.cards(). again: a question that got no card the last time is put once more (a preparation's start; the
    launcher's "is it ready" is asked often, and must not wait each time for a driver that does not answer)."""
    if not adapters:
        return None
    exe = program(root)
    wanted = {"adapters": [list(a) for a in adapters], "gpu": chosen(root), "program": _stamp(exe),
              "by hand": [by_hand("SSBU_EXACT_F16"), by_hand("SSBU_VK_VERTEX_INPUT")]}
    said = _kept(cache, wanted)
    if (said is None or again and "none" in said) and wanted["program"] and can_say(exe):
        said = ask(root, exe) or {"none": "no answer"}
        if os.path.isdir(cache):
            _keep(cache, wanted, said)
    return guess(adapters) if not said or "none" in said else _card(said, adapters)


def last(cache, known):
    """The card of the last preparation ((id, driver), shader_ready.known), as the game last spoke of it."""
    said = _kept(cache)
    if said and "none" not in said and f"{said.get('vendor')}:{said.get('device')}" == known[0]:
        return _card(said, [known])
    return of(known)
