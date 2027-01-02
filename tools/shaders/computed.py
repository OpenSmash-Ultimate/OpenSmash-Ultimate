"""The pipelines the game can draw with that nobody has been seen to draw: computed from the player's own game files.

The shipped list (media/vulkan_pipelines.warm) is what was drawn while somebody recorded. An effect recorded in one kind of picture is
drawn in another one on another stage, in another mode or in the menus' demo matches, and is then missing although everything was "ready":
that was the hitch at a move's first use. 49 such pipelines were met in four runs on 2026-12-30: all 33 of effects are found by the
rules below, and 8 of the 16 of models.

What a file says is certain: which programs belong together (effects.py, models.py) and an effect's own state. What it cannot say is the
picture. The rules are what the 31,041 recorded ones show:
  colour    the fight's picture has 8 or 10 bits a colour, so each pipeline is made for both
  alpha     an effect leaves the picture's alpha in one of two ways: as recorded; both for one never recorded (making both for all would
            be 25,000 more, and none was ever missed)
  models    with and without the stencil buffer in use, with and without the alpha test

The list (pipelines_computed.warm, beside the card's own) has the same records. It is no game data: hashes and drawing state. The
preparation gives it to the graphics driver (runtime/gpu_vk_computed.h); the game does not load it, and asks the driver for one of these as
it is drawn (runtime/gpu_vk_ask.h)."""
import os
import struct
import subprocess

from . import effects, models

FILE = "pipelines_computed.warm"
SAID = "pipelines_said.bin"     # (what the files said, kept beside the pack for a run that does not read them again)
NAMES = "programs_names.bin"    # (the pack's programs by number: what shaderaot --names writes)
MOST = 90000                    # (the game's table holds 131,072: runtime/gpu_vk.c WARM_RECORDS)

HEAD = struct.Struct("<8s6I")
KEY = struct.Struct("<QQII")    # (runtime/gpu_vk.c WarmKey: hash, jump table's hash, vertex outputs, stage)
STATE = struct.Struct("<91I")   # (PipeKey without its two handles)
RECORD = 440
VS, PS, AT = 8, 32, 72          # (a record's parts: kind and sum, vertex program, pixel program, two empty handles, state, padding)
NAME = struct.Struct("<Q2I")    # (shaderaot --names: hash, vertex outputs, 0 vertex / 1 pixel / 2 not to be used)
ALPHA_SALT, PRIME, ALL = 0x616C706861743032, 1099511628211, (1 << 64) - 1

# STATE's numbers
TOPOLOGY, RESTART, CULL, FRONT, DEPTH_TEST, DEPTH_WRITE, DEPTH_COMPARE, STENCIL, FACES, COLOURS, COLOUR, DEPTH, BLEND = 0, 1, 3, 4, 5, 6, 7, 8, 9, 17, 18, 26, 27
# BLEND's: enable, operation, source, destination, the alpha's three, write mask
ALPHA_SOURCE, ALPHA_DESTINATION = BLEND + 5, BLEND + 6
RGBA8, RGB10A2, D24S8 = 37, 64, 129
OTHER_COLOUR = {RGBA8: RGB10A2, RGB10A2: RGBA8}
FACES_ON, FACES_OFF = (0, 0, 2, 7) * 2, (0, 0, 0, 8) * 2
KEEP_ALPHA = 8                  # (destination alpha times itself; the other way: as the colour's destination)


class Said:
    """What the files say, by the programs' digests, then by their numbers in the pack."""

    def __init__(self):
        self.effects, self.names, self.library = set(), {}, set()   # {(vertex, pixel, state)}, {name: program}, {(vertex name, pixel name)}

    def read(self, kind, data, places):
        """One file: places is where its programs are, {offset: digest}."""
        if kind == "eff":
            self.effects.update((places[v], places[p], how) for v, p, how in effects.drawn(data) if v in places and p in places)
        elif kind == "nufxlb":
            self.library |= models.pairs(data)
        elif kind == "nushdb":
            at = sorted(places)
            for name, start, end in models.named(data):
                inside = [p for p in at if start <= p < end] if len(at) < 64 else _between(at, start, end)
                if len(inside) == 1:
                    self.names[name] = places[inside[0]]

    def add(self, other):
        self.effects |= other.effects
        self.names.update(other.names)
        self.library |= other.library

    def number(self, ids):
        """The digests become the programs' numbers in the pack."""
        self.effects = {(ids[v], ids[p], how) for v, p, how in self.effects if v in ids and p in ids}
        self.library = {(ids[self.names[v]], ids[self.names[p]]) for v, p in self.library if self.names.get(v) in ids and self.names.get(p) in ids}
        self.names = {}

    def save(self, folder):
        rows = [struct.pack("<2I", len(self.effects), len(self.library))]
        rows += [struct.pack("<10I", v, p, *how) for v, p, how in sorted(self.effects)]
        rows += [struct.pack("<2I", v, p) for v, p in sorted(self.library)]
        _write(os.path.join(folder, SAID), b"".join(rows))

    @classmethod
    def load(cls, folder):
        """The kept one, or None."""
        said = cls()
        try:
            with open(os.path.join(folder, SAID), "rb") as f:
                data = f.read()
            n, m = struct.unpack_from("<2I", data)
            if len(data) != 8 + 40 * n + 8 * m:
                return None
            said.effects = {(r[0], r[1], r[2:]) for r in struct.iter_unpack("<10I", data[8:8 + 40 * n])}
            said.library = set(struct.iter_unpack("<2I", data[8 + 40 * n:]))
            return said
        except (OSError, struct.error):
            return None


def _between(places, start, end):
    import bisect
    return places[bisect.bisect_left(places, start):bisect.bisect_left(places, end)]


def _write(path, data):
    with open(path + ".tmp", "wb") as f:
        f.write(data)
    os.replace(path + ".tmp", path)


def alpha_tested(program):
    """The hash of a pixel program's alpha-tested version (runtime/gpu_vk.c find_shader_new)."""
    return ((program ^ ALPHA_SALT) * PRIME) & ALL


def records(path):
    """(head, [record]) of a list; (None, []) for a file that is none."""
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError:
        return None, []
    if len(data) < HEAD.size or data[:8] != b"OSVKWRM\0" or HEAD.unpack_from(data)[1] != RECORD:
        return None, []
    return data[:HEAD.size], [data[at:at + RECORD] for at in range(HEAD.size, len(data) - RECORD + 1, RECORD)]


def programs(folder):
    """[(hash, vertex outputs, 0 vertex, 1 pixel or 2)] by the programs' numbers."""
    with open(os.path.join(folder, NAMES), "rb") as f:
        return list(NAME.iter_unpack(f.read()))


def effect_state(how, colour, alpha):
    """STATE of an effect: how is effects.state's."""
    topology, cull, test, write, compare, operation, source, destination = how
    s = [0] * 91
    s[TOPOLOGY], s[RESTART], s[CULL], s[FRONT] = topology, int(topology == effects.STRIP), cull, 1
    s[DEPTH_TEST], s[DEPTH_WRITE], s[DEPTH_COMPARE] = test, write, compare
    s[FACES:FACES + 8] = FACES_OFF
    s[COLOURS], s[COLOUR], s[DEPTH] = 1, colour, D24S8
    s[BLEND:BLEND + 8] = 1, operation, source, destination, 0, 0, alpha, 15
    return s


def model_states(s):
    """A recorded model's STATE in the pictures it can be drawn into."""
    if s[COLOURS] != 1 or s[COLOUR] not in OTHER_COLOUR or s[DEPTH] not in (D24S8, 126):
        return
    for colour in OTHER_COLOUR:
        for stencil in (1, 0):
            t = list(s)
            t[COLOUR], t[DEPTH], t[STENCIL] = colour, D24S8, stencil
            t[FACES:FACES + 8] = FACES_ON if stencil else FACES_OFF
            yield t


def compute(said, by_number, drawn):
    """[record without its sum], those never recorded; drawn: the lists' records. The surest first: a preparation cut short has those."""
    have = {r[VS:] for r in drawn}
    out, seen = [], set(have)
    effects_drawn, models_drawn = {}, {}
    vertex_models = {by_number[v][0] for v, _p in said.library}
    for r in drawn:
        if r[:4] != b"\1\0\0\0":
            continue
        s = STATE.unpack_from(r, AT)
        vs, ps = r[VS:PS], r[PS:PS + KEY.size]
        program = KEY.unpack(vs)[0]
        if program in vertex_models:
            models_drawn.setdefault((vs, ps), []).append(s)
        elif s[COLOURS] == 1 and s[COLOUR] in OTHER_COLOUR and s[DEPTH] == D24S8:
            effects_drawn.setdefault((vs, ps), []).append(s)

    def put(vs, ps, s):
        r = vs + ps + bytes(16) + STATE.pack(*s) + bytes(4)
        if r not in seen:
            seen.add(r)
            out.append(b"\1\0\0\0\0\0\0\0" + r)

    # 1. what was drawn, in the other colour format
    for (vs, ps), states in effects_drawn.items():
        for s in states:
            t = list(s)
            t[COLOUR] = OTHER_COLOUR[s[COLOUR]]
            put(vs, ps, t)
    # 2. effects as their files have them
    for v, p, how in sorted(said.effects):
        (vhash, outputs, vkind), (phash, _none, pkind) = by_number[v], by_number[p]
        if vkind != 0 or pkind != 1:
            continue
        vs, ps = KEY.pack(vhash, 0, 0, 0), KEY.pack(phash, 0, outputs, 1)
        ways = {s[ALPHA_DESTINATION] for s in effects_drawn.get((vs, ps), ()) if s[ALPHA_SOURCE] == 0} & {KEEP_ALPHA, how[7]}
        for alpha in sorted(ways or {KEEP_ALPHA, how[7]}):
            for colour in OTHER_COLOUR:
                put(vs, ps, effect_state(how, colour, alpha))
    # 3. models as they were drawn, in their other pictures
    tested = {}   # (a pixel program and its alpha-tested version, each by the other's hash)
    for v, p in said.library:
        plain = by_number[p][0]
        tested[plain], tested[alpha_tested(plain)] = alpha_tested(plain), plain
    for (vs, ps), states in models_drawn.items():
        phash, *rest = KEY.unpack(ps)
        both = [ps] + ([KEY.pack(tested[phash], *rest)] if phash in tested else [])
        for s in states:
            for t in model_states(s):
                for one in both:
                    put(vs, one, t)
    # 4. models never drawn: solid, the look of eight in ten
    pairs = {(KEY.unpack(vs)[0], KEY.unpack(ps)[0]) for vs, ps in models_drawn}
    for v, p in sorted(said.library):
        (vhash, outputs, vkind), (phash, _none, pkind) = by_number[v], by_number[p]
        if vkind != 0 or pkind != 1 or (vhash, phash) in pairs or (vhash, alpha_tested(phash)) in pairs:
            continue
        for program in (phash, alpha_tested(phash)):
            for alpha in (0, 1):
                s = effect_state((effects.TRIANGLES, 2, 1, 1, effects.LESS_EQUAL, 0, 1, 0), RGB10A2, alpha)
                s[ALPHA_SOURCE], s[STENCIL], s[FACES:FACES + 8] = alpha, 1, FACES_ON
                for colour in OTHER_COLOUR:
                    s[COLOUR] = colour
                    put(KEY.pack(vhash, 0, 0, 0), KEY.pack(program, 0, outputs, 1), s)
    return out[:MOST]


def write(cache, folder, exe, shipped, own=(), log=print):
    """The list made and put in the cache folder: how many records, or None when it could not be (the one there stays)."""
    said = Said.load(folder)
    head, drawn = records(shipped)
    if not said or not head:
        return None
    path = os.path.join(cache, FILE)
    try:
        by_number = programs(folder)
        found = compute(said, by_number, drawn + [r for p in own for r in records(p)[1]])
        with open(path + ".tmp", "wb") as f:
            f.write(head + b"".join(found))
        # (each record's sum: long work for Python, none in C)
        r = subprocess.run([exe, "--sums", path + ".tmp"], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
        if r.returncode:
            raise OSError(r.stderr.strip() or f"exit code {r.returncode}")
        try:
            with open(path, "rb") as was, open(path + ".tmp", "rb") as now:
                same = was.read() == now.read()
        except OSError:
            same = False
        if same:
            os.remove(path + ".tmp")   # (the same: what a preparation has been through of it stays true)
        else:
            os.replace(path + ".tmp", path)
        return len(found)
    except (OSError, struct.error, IndexError) as e:
        log(f"the pipelines nobody was seen to draw are not computed: {e}")
        return None
