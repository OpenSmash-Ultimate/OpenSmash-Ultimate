"""Before a release, on Windows: does the game's C, as clang compiled it, use a 32-byte register anywhere? It must not
(runtime/upper_halves.h): a page fault can lose the upper halves, so a value kept in one over a write to the game's memory can
come back wrong. Every ymm counts, not only those kept over a write: the flags (tools/cc.py, GAME_NARROW) leave none, and a
rule without exceptions needs no reading of the code's paths. A player's install never runs this.

    python tools/upper_halves_check.py <install folder>     (exit code 1: a function has one; 2: not every object
                                                             the game library was linked from was there to read)

Not looked at: objects of our own compiler (g0002_occ.obj and so on: it has no 32-byte instruction; g_occ.obj, the helpers
it leaves to clang, is read), the runtime's and the codecs' (they
keep some, none over a write to the game's memory in a fight: 25/12/2026) and the C library's (off at the start)."""
import os
import re
import struct
import sys
from concurrent.futures import ProcessPoolExecutor

# The first bytes of a VEX instruction with its L bit (32 bytes): C5 and a byte with bit 2, or C4, a map and a byte with bit 2.
WIDE = re.compile(rb'\xc5[' + b''.join(re.escape(bytes([b])) for b in range(256) if b & 4) + rb']|\xc4[\x01-\xff][' +
                  b''.join(re.escape(bytes([b])) for b in range(256) if b & 4) + rb']', re.S)

OWN = re.compile(r'g\d+_occ\.obj$')   # (our own compiler's object, by its name: tools/occ_build.py)


def functions(data):
    """(name, code) of each function in a COFF object's bytes (the ordinary kind and /bigobj's)."""
    if data[:4] == b'\0\0\xff\xff':
        sections, table, count = struct.unpack_from('<III', data, 44)
        first, size, form = 56, 20, '<Ii'
    else:
        sections, (table, count) = struct.unpack_from('<H', data, 2)[0], struct.unpack_from('<II', data, 8)
        first, size, form = 20, 18, '<Ih'
    strings, found, i = table + count * size, {}, 0
    while i < count:
        at = table + i * size
        value, section = struct.unpack_from(form, data, at + 8)
        if 0 < section <= sections:
            head = struct.unpack_from('<8sIIIIIIHHI', data, first + 40 * (section - 1))
            raw = data[at:at + 8]
            if raw[:4] == b'\0\0\0\0':
                start = strings + struct.unpack_from('<I', raw, 4)[0]
                raw = data[start:data.index(b'\0', start)]
            name = raw.rstrip(b'\0').decode('utf-8', 'replace')
            if head[9] & 0x20 and not name.startswith(('.', '$')):   # (code; not a section's or a label's name)
                found.setdefault(section, []).append((value, name))
        i += 1 + data[at + size - 1]
    for section, starts in found.items():
        head = struct.unpack_from('<8sIIIIIIHHI', data, first + 40 * (section - 1))
        code = data[head[4]:head[4] + head[3]]
        starts.sort()
        for (start, name), after in zip(starts, [*(s for s, _ in starts[1:]), len(code)]):
            yield name, code[start:after]


def wide(path):
    """(functions read, {function: its instructions with a ymm register}) of an object file."""
    import capstone   # (the recompiler's own)
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.skipdata = True
    with open(path, 'rb') as f:
        data = f.read()
    read, bad = 0, {}
    for name, code in functions(data):
        read += 1
        if WIDE.search(code):
            n = sum('ymm' in operands for _, _, _, operands in md.disasm_lite(code, 0))
            if n:
                bad[name] = n
    return read, bad


def game_objects(tree):
    """The objects of the game's C in an install: build/main, build/sdk, build/subsdk*, build/nro/*."""
    build, folders = os.path.join(tree, 'build'), []
    for name in sorted(os.listdir(build)) if os.path.isdir(build) else ():
        if name in ('main', 'rtld', 'sdk') or name.startswith('subsdk'):
            folders.append(os.path.join(build, name))
    nro = os.path.join(build, 'nro')
    folders += [os.path.join(nro, n) for n in sorted(os.listdir(nro))] if os.path.isdir(nro) else []
    return [os.path.join(d, n) for d in folders if os.path.isdir(d) for n in sorted(os.listdir(d))
            if n.endswith('.obj') and not OWN.match(n)]


def linked(tree):
    """The objects the install's last link of the game's code took (the linker's list, tools/cc.py), without our own compiler's
    and the runtime's: these have to be there and read. None: no list."""
    for name in ('ssbu_game.dll.rsp', 'ssbu.exe.rsp'):   # (the game library; an install without one links all into the program)
        path = os.path.join(tree, 'build', name)
        if os.path.isfile(path):
            with open(path, encoding='utf-8', errors='replace') as f:
                listed = {os.path.normcase(os.path.abspath(os.path.join(tree, line.strip().strip('"')))) for line in f if line.strip().strip('"').endswith('.obj')}
            build = os.path.normcase(os.path.abspath(os.path.join(tree, 'build'))) + os.sep
            game = re.compile(r'(main|rtld|sdk|subsdk[^\\/]*|nro[\\/][^\\/]+)[\\/][^\\/]+$')
            return {p for p in listed if p.startswith(build) and game.match(p[len(build):]) and not OWN.match(os.path.basename(p))}
    return None


def check(tree, jobs=4):
    """(objects, functions, [(object, function, instructions)]) of an install."""
    objects, read, bad = game_objects(tree), 0, []
    with ProcessPoolExecutor(jobs) as pool:
        for path, (n, found) in zip(objects, pool.map(wide, objects, chunksize=4)):
            read += n
            bad += [(os.path.relpath(path, tree), name, k) for name, k in found.items()]
    return len(objects), read, bad


def main(argv):
    if len(argv) != 1:
        print(__doc__)
        return 2
    objects, read, bad = check(argv[0])
    for path, name, n in bad:
        print(f'{path}: {name}: {n} instructions with a 32-byte register')
    print(f"{objects} objects of the game's C, {read} functions: {len(bad)} with a 32-byte register" + ('' if read else ' - NOTHING READ'))
    wanted = linked(argv[0])
    missing = sorted((wanted or set()) - {os.path.normcase(os.path.abspath(p)) for p in game_objects(argv[0])})
    for path in missing[:20]:
        print('NOT THERE:', os.path.relpath(path, os.path.abspath(argv[0])))
    if missing or not wanted:
        print(f"NOT WHOLE: {len(missing)} of the {len(wanted)} objects the game was linked from are not there" if wanted else
              "NOT KNOWN whether these are all: no list of what the game was linked from (build/ssbu_game.dll.rsp)")
    else:
        print(f'all {len(wanted)} the game was linked from are among them')
    return 1 if bad else 2 if not read or missing or not wanted else 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
