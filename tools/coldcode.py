"""Code never executed in play, compiled unoptimised (SSBU_COLD_O0; build time round 1, 21/12/2026).

The fighters' script modules (dump/nro/lua2cpp_*) are three quarters of the game's compile, and most of their functions
never run in a match: SSBU Arena's coverage campaign (every fighter played by the CPU AI on the competitive stages, CPU
levels 1-9, 1v1 and free-for-all, menus, online) entered 66,071 of them, about a third. tools/coverage/13.0.5_nro.txt
lists those, by module offset, with the SHA-256 of the module's .nro: the 98 lua2cpp modules of 13.0.5 are 13.0.4's byte
for byte (checked against Arena's own map), so the list holds for them as it is.

tools/recomp.py (_emit) writes each generated file of a listed module in two parts: the functions in the list stay in
the file, compiled as before; the others go to a unit of their own (<file>_cold.c, same declarations), which plan()
compiles at /Od. Nothing is removed and nothing changes meaning: an unoptimised function computes the same results
(the generated C has no floating-point contraction or fast-math at any level, and the build already compiles a file at
another level when the compile ladder steps in). Functions a plugin may hook (lifter.hookable) are never moved.
(clang's optnone on the same functions inside the /O2 file was tried first: slower than /O2 itself, 13.8 vs 9.9 s CPU
on a link file, and 504 s / 9.9 GB on lua2cpp_item's longest one before it was stopped.)
A function the list missed is only slower when it runs (a mode or an item the campaign did not play).

A module is left as before when the switch is off, when it is not in the list (Pyra / Mythra, the Miis and Giga Bowser
were not played there; a module a mod adds), when its .nro is not the listed one (another game version, a modified
module), or when fewer than 98 % of the listed offsets are functions of this lift (another lifter's split). The switch
and the module's line are in the module's fingerprint (recomp.module_fingerprint), so turning it on or off writes that
module's C again.

Very long functions (SSBU_BIG_O0, on by default): in every script module, a function longer than 20,000 instructions is
compiled unoptimised too, executed or not, as SSBU Arena's build does since its "scenario D" (functions over 20,000
statements in an -O0 unit; its fight frame times unchanged). There are 29 such functions in 13.0.5's scripts, from
20,326 to 210,157 instructions (lua2cpp_item's, at offset 0x480: 1,549 s at /O1 alone, the whole build's longest file).
clang's optimiser is worse than linear in them; unoptimised they compile in about the time their size says.

SSBU_COLD_O0=0 turns the coverage part off (on by default); SSBU_COLD_LIST=<file> reads another list;
SSBU_COLD_MODULES: the modules the coverage part applies to (unset: lua2cpp_item only; all: every listed one; see
cold_scope for why); SSBU_BIG_MODULES limits the long-function part the same way (unset: all). SSBU_BIG_O0=0
turns the long-function part off; SSBU_BIG_O0=<n>: functions longer than n instructions."""
import hashlib
import os
import threading

TOOLS = os.path.dirname(os.path.abspath(__file__))
LIST = os.path.join(TOOLS, "coverage", "13.0.5_nro.txt")
SHARE = 0.98   # (the listed offsets that must be functions of this lift)
_lock = threading.Lock()
_parsed = {}


BIG_DEFAULT = 20000


def script_module(name):
    """The fighters' (and items', the shared code's) script modules: what both parts apply to."""
    return name.startswith("lua2cpp_")


COLD_MODULES_DEFAULT = "item"


def _named(name, text):
    want = {w.strip() for w in text.split(",") if w.strip()}
    return "all" in want or name in want or name[len("lua2cpp_"):] in want


def cold_scope(name, env=None):
    """SSBU_COLD_MODULES: the script modules the coverage part applies to, a comma list with or without the lua2cpp_
    prefix, or all. Unset: lua2cpp_item only. Unoptimised code is about three times the size of optimised code, so the
    coverage part on every module (all) would take the game DLL from ~0.95 to ~2.8 GB, past what x64 code can reach
    with 32-bit offsets; lua2cpp_item alone (95 % never executed, 2,419 of the build's 27,193 compile seconds) adds
    ~0.25 GB (build time round 1)."""
    return script_module(name) and _named(name, (env or os.environ).get("SSBU_COLD_MODULES", "").strip() or COLD_MODULES_DEFAULT)


def big_scope(name, env=None):
    """SSBU_BIG_MODULES (unset or all: every script module): the script modules the long-function part applies to (for
    measuring a few against a build without it)."""
    return script_module(name) and _named(name, (env or os.environ).get("SSBU_BIG_MODULES", "").strip() or "all")


def big_threshold(env=None):
    """SSBU_BIG_O0: the instructions above which a script module's function is compiled unoptimised; 0: off."""
    text = (env or os.environ).get("SSBU_BIG_O0", "").strip()
    if not text:
        return BIG_DEFAULT
    try:
        return max(0, int(text))
    except ValueError:
        return BIG_DEFAULT


def enabled(env=None):
    return (env or os.environ).get("SSBU_COLD_O0", "1").strip() != "0"


def list_path(env=None):
    return (env or os.environ).get("SSBU_COLD_LIST", "").strip() or LIST


def _load(path):
    """{module: (sha256, line digest, frozenset of offsets)} of a list file ({} when it cannot be read)."""
    with _lock:
        if path in _parsed:
            return _parsed[path]
        out = {}
        try:
            with open(path, encoding="ascii", errors="replace") as f:
                for line in f:
                    if not line.strip() or line.startswith("#"):
                        continue
                    parts = line.split()
                    if len(parts) < 3:
                        continue
                    try:
                        offsets = frozenset(int(p, 16) for p in parts[2:])
                    except ValueError:
                        continue
                    out[parts[0]] = (parts[1].lower(), hashlib.sha256(line.strip().encode()).hexdigest()[:16], offsets)
        except OSError:
            pass
        _parsed[path] = out
        return out


def entry(name, env=None):
    """The list's (sha256, digest, offsets) for a module when SSBU_COLD_O0 is on, else None."""
    if not enabled(env):
        return None
    return _load(list_path(env)).get(name)


def fingerprint_tag(name, env=None):
    """What the module's fingerprint gets for this (recomp.module_fingerprint): '' for a module neither part applies to
    (every module but the script modules, and all of them with both parts off: their fingerprint is as before)."""
    e = entry(name, env) if cold_scope(name, env) else None
    big = big_threshold(env) if big_scope(name, env) else 0
    return (f"\ncold {e[1]}" if e else "") + (f"\nbig {big}" if big else "")


def file_sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def marks(name, nro_path, starts, log=print, env=None):
    """(executed: executed()'s set or None, big: big_threshold() or 0) for a module: both None / 0 but for the script
    modules."""
    if not script_module(name):
        return None, 0
    return (executed(name, nro_path, starts, log, env) if cold_scope(name, env) else None,
            big_threshold(env) if big_scope(name, env) else 0)


def executed(name, nro_path, starts, log=print, env=None):
    """The offsets of the module's functions executed in play (a set), or None: compile the module as before.
    starts: the offsets of the functions this lift defines."""
    return listed(name, nro_path, starts, entry(name, env), log)


def listed(name, nro_path, starts, e, log=print):
    """executed() for a list entry `e` (tools/occ_build.py: whether SSBU_COLD_O0 is on or not)."""
    if e is None:
        return None
    sha, _digest, offsets = e
    try:
        if file_sha256(nro_path) != sha:
            log(f"{name}: not the module the coverage list was made from (SHA-256 differs): compiled as before")
            return None
    except OSError:
        return None
    have = offsets & set(starts)
    if len(have) < SHARE * len(offsets):
        log(f"{name}: only {len(have):,} of the coverage list's {len(offsets):,} functions are this lift's: compiled as before")
        return None
    return set(offsets)
