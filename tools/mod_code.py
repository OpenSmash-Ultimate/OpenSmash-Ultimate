"""A mod's plugin that does not compile must not stop the game's build (Linux and macOS, where it is linked into the program;
on Windows it is a DLL of its own, tools/skyline.py cache_mod_plugins): it is left out, its mod does not run, and that is said.
Only for the build it happens in: the next one tries it again."""
import json
import os
import subprocess
import sys

LEFT = "OPENSMASH_LEFT_OUT"   # (in the environment: the modules left out, '/' between)


def left_out():
    return set(os.environ.get(LEFT, "").split("/")) - {""}


def owners(tree):
    """{module: mod} of the plugins that are mods' own (skyline.py's record), the standard ones not."""
    import skyline
    record = skyline.load_record(skyline.Paths(tree))
    return {e["module"]: e.get("mod", "") for e in record.values() if e.get("module") and not e.get("mod", "").startswith("(standard) ")}


def only_mods(tree, sources):
    """The modules `sources` (what did not compile) are of, when each is a mod's own plugin; else none."""
    nro = os.path.normcase(os.path.abspath(os.path.join(tree, "build", "nro")))
    try:
        own = owners(tree)
    except Exception:   # (no record, or one that cannot be read)
        return {}
    found = {}
    for src in sources:
        folder = os.path.dirname(os.path.abspath(src))
        name = os.path.basename(folder)
        if os.path.normcase(os.path.dirname(folder)) != nro or name not in own:
            return {}
        found[name] = own[name]
    return found


def again(tree, sources):
    """The build that stopped at `sources` once more without the plugins they are of: its exit code, or None when they are not mods' own."""
    found = only_mods(tree, sources)
    if not found or found.keys() & left_out():
        return None
    for name, mod in sorted(found.items()):
        print(f"{mod}: {name}: this plugin did not compile, so its mod will not run. The game is built without it.", flush=True)
    env = dict(os.environ, **{LEFT: "/".join(sorted(left_out() | set(found)))})
    return subprocess.call([sys.executable, *sys.argv], env=env)
