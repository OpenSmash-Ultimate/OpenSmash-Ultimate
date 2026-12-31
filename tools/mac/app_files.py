"""The online files (tools/online_files.py) inside the game's app: kept so that the app's signature stays right.

A signature lists every file of an app, so one written afterwards breaks it ("a sealed resource is missing or invalid"). The files
are in Contents/Resources, and Contents/MacOS, where every launcher reads them (the released ones too), has a link to each. A build
puts them there before it signs the app; a later run that changes one (Play after an update, a build without a network) signs the
app again. codesign then writes a new program file, so a game that runs keeps its own."""
import os
import subprocess

CODESIGN = "/usr/bin/codesign"


def contents_of(folder):
    """An app's Contents, for its Contents/MacOS; None for any other folder."""
    contents, name = os.path.split(os.path.abspath(folder))
    app, middle = os.path.split(contents)
    return contents if (name, middle) == ("MacOS", "Contents") and app.endswith(".app") else None


def _state(contents, names):
    """What a signature says of these files: each one's link or bytes."""
    out = []
    for path in (os.path.join(contents, d, n) for d in ("MacOS", "Resources") for n in names):
        if os.path.islink(path):
            out.append(os.readlink(path))
        elif os.path.isfile(path):
            with open(path, "rb") as f:
                out.append(f.read())
        else:
            out.append(None)
    return out


def codesign(app):
    """None, or why the app could not be signed."""
    r = subprocess.run([CODESIGN, "--force", "--deep", "--sign", "-", app], capture_output=True, text=True)
    return (r.stdout + r.stderr or "codesign failed") if r.returncode else None


def ensure(contents, put, names, stamp, log=print, sign=codesign):
    """put(folder) makes the files (names, and its own record: stamp) current in Contents/Resources; what put said of it."""
    program, resources = os.path.join(contents, "MacOS"), os.path.join(contents, "Resources")
    before = _state(contents, (*names, stamp))
    os.makedirs(program, exist_ok=True)
    os.makedirs(resources, exist_ok=True)
    for name in (*names, stamp):   # (an app of before: the files themselves beside the program)
        old = os.path.join(program, name)
        if os.path.isfile(old) and not os.path.islink(old):
            os.replace(old, os.path.join(resources, name))
    ok = put(resources)
    for name in names:
        link, target = os.path.join(program, name), os.path.join("..", "Resources", name)
        if os.path.isfile(os.path.join(resources, name)) and not (os.path.islink(link) and os.readlink(link) == target):
            if os.path.lexists(link):
                os.remove(link)
            os.symlink(target, link)
    # (an app not signed yet is one being built: the build signs it)
    if _state(contents, (*names, stamp)) != before and os.path.isfile(os.path.join(contents, "_CodeSignature", "CodeResources")):
        why = sign(os.path.dirname(contents))
        if why:
            log(f"  (the app could not be signed again: {why.strip()[:300]}; the game still starts, and the next Play tries again)")
            if os.path.isfile(os.path.join(resources, stamp)):
                os.remove(os.path.join(resources, stamp))
    return ok
