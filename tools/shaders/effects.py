"""What the game's effect files (.eff) say of their pipelines: which vertex program is drawn with which pixel program, and how.

An effect file holds emitters, and one shader variation for each: the emitter says its number. A variation names one vertex and one
pixel program. The emitter's own bytes say the rest: depth, blending, sides, triangles or strips. What is not in the file is the picture
an effect is drawn into: computed.py's part.

Found by comparing the files with 25,133 recorded pipelines of effects, 2026-12-30: every pair was named by a file, and 98.5% of the
states. Offsets are of the game's own data; none of that data is here.
"""
import struct

NONE = 0xFFFFFFFF
VARIATION = 2324            # the emitter's shader variation, by number
RENDER = 0x898              # eight bytes: -, depth test, -, depth write, -, -, blending, sides
PRIMITIVE = 0x8C8           # the model an emitter draws, all ones for none: a model is triangles, a particle a strip
BLEND = {0: (0, 6, 7), 1: (0, 6, 1), 2: (2, 6, 1)}   # normal, added, taken away: (operation, source, destination), Vulkan's numbers
CULL = {0: 0, 1: 2, 2: 1}
TRIANGLES, STRIP = 3, 4
LESS_EQUAL, ALWAYS = 4, 8


def _u32(data, at):
    return struct.unpack_from("<I", data, at)[0]


def _u64(data, at):
    return struct.unpack_from("<Q", data, at)[0]


def _sections(data, at):
    """A section and the ones beside it: (tag, offset, size, first child or NONE, offset of its own data)."""
    while True:
        size, child, following, _, own = struct.unpack_from("<5I", data, at + 4)
        yield bytes(data[at:at + 4]), at, size, child, own
        if following == NONE or not following:
            return
        at += following


def _emitters(data, at):
    for tag, start, size, child, own in _sections(data, at):
        if tag == b"EMTR":
            yield start + own, start + size
            if child != NONE:
                yield from _emitters(data, start + child)


def _variations(data, base):
    """[(where the vertex program's header is, the pixel program's)], 0 for one that is not there, in the variations' order."""
    count, table = _u32(data, base + 0x7C), base + _u64(data, base + 0x80)
    out = []
    for i in range(count):
        program = _u64(data, table + i * 0x40 + 0x10)
        pair = []
        for slot in (0x08, 0x28):   # (the vertex stage's code, the pixel stage's)
            code = _u64(data, base + program + slot) if program else 0
            pair.append(base + _u64(data, base + code + 0x10) + 0x30 if code else 0)
        out.append(tuple(pair))
    return out


def state(render, primitive):
    """(topology, sides left out, depth test, depth write, depth compare, blend operation, source, destination), or None for bytes not known."""
    if render[6] not in BLEND or render[7] not in CULL or render[1] > 1 or render[3] > 1:
        return None
    test = render[1]
    return (TRIANGLES if primitive != b"\xff" * 8 else STRIP, CULL[render[7]], test, render[3] if test else 0, LESS_EQUAL if test else ALWAYS, *BLEND[render[6]])


def drawn(data):
    """{(vertex program's place, pixel program's place, state)} of one effect file; places are offsets of the programs' headers.
    A file of another form than the one known gives nothing: its pipelines are then found by playing, as before."""
    out = set()
    top = data.find(b"VFXB")
    if top < 0:
        return out
    try:
        tables, emitters = {}, []
        for tag, at, _size, child, own in _sections(data, top + 0x40):
            tables[tag] = at + own
            if tag == b"ESTA" and child != NONE:
                for _set, start, _size, inner, _own in _sections(data, at + child):
                    if inner != NONE:
                        emitters += _emitters(data, start + inner)
        if b"GRSN" not in tables:
            return out
        variations = _variations(data, tables[b"GRSN"])
        for at, end in emitters:
            if end - at < PRIMITIVE + 8:
                continue
            number = _u32(data, at + VARIATION)
            how = state(bytes(data[at + RENDER:at + RENDER + 8]), bytes(data[at + PRIMITIVE:at + PRIMITIVE + 8]))
            if number < len(variations) and how and all(variations[number]):
                out.add((*variations[number], how))
    except (struct.error, IndexError):
        return set()
    return out
