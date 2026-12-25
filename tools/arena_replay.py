#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""The models of a match SSBU Arena recorded, for the launcher's replay viewer (OpenSmash.Core/Arena/ReplayModels.cs).

SSBU Arena's own tool, tools/replay/replay_assets.py of the player's install, does the work: it reads the player's game files
and writes models, motions and the match's list, with the same arguments as this script. Started here, it also keeps what its
own viewer does not use:
  - every picture's alpha, and looks.txt beside each model: one line per mesh, "<look> <sides>", look: solid, cut (seen through
    along its edges), blend (mixed with what is behind), sides: front or both
  - motions whose tracks are written frame by frame, without compression, and what is shown or hidden for a whole motion (0x2..)
  - bones a motion says to leave as they rest, in place, turn or size (thrown fighters: their parts all fell into one point)
  - who is thrown moves as the thrower's files say, not as their own: these motions are in a folder below the thrown one's motions,
    called as the thrower's
  - none of the simpler parts the game shows from far away (..._low, ..._middle), where there is the full one too: both would be drawn
  - moves.txt beside the motions: "<motion> <flags> <blend frames>" per line, from the game's own list, and the motions a fighter
    falls and stands with even if the file never names them: the game mixes them in
  - every fighter's size from the game's own parameters (measured on the hurt boxes, the Ice Climbers came out too large)
  - helpers.txt beside each model: the bones no motion turns, which the game turns after others (elbows, knees, shoulders)
  - Steve's tools, blocks and crafting table: all their materials are hidden until the game picks one. Which one is not recorded, so
    it is always the same
  - the parts calm motions start with (Mario's hair, Steve's eyes, Pac-Man's nose) and none of the others (Yoshi's other eyes), and
    the parts of a stage that also cast its shadow (Smashville's floor)
The files get names and a folder of their own, SSBU Arena's are left as they are. Nothing made here is ever uploaded.

    OPENSMASH_ARENA_TOOLS=<SSBU Arena>/tools/replay python arena_replay.py --arc <data.arc> --out <folder> --replay <file.ssbv>
"""
import contextlib
import io
import os
import re
import shutil
import struct
import sys
import zlib

sys.path.insert(0, os.environ['OPENSMASH_ARENA_TOOLS'])
import numpy as np
import replay_assets as arena

arena.VM, arena.MM, arena.LIST = '_o4', '_om4', 'replays7'
HOME = 'replay_assets_opensmash'                 # the folder of what is made here (ReplayModels.cs)

BLEND, RASTER = 0x11, 0x12                     # the kinds of a material's parameters that say how it is mixed, and which sides it has
SAMPLER, MIRRORED = 0xe, 2                     # how a picture goes on past its edges; its number is its picture's and 16 more
CUT_BIT = 0x40000                              # in the shader's number: it leaves out what the picture's alpha says


def look_of(material):
    state = {p['param'][0]: p['param'][1] for p in reversed(material['attributes']) if p['param'][0] in (BLEND, RASTER)}
    label, look, sides = material['shader_label'], 'solid', 'both'
    blend, raster = state.get(BLEND), state.get(RASTER)
    number = re.search('_([0-9a-f]{8,})(_|$)', label.lower())
    if blend and struct.unpack_from('<I', blend, 8)[0]:            # (what is behind counts)
        look = 'blend'
    elif blend and struct.unpack_from('<I', blend, 24)[0]:         # (alpha to coverage)
        look = 'cut'
    elif not blend and label.endswith(('_sort', '_far', '_near')):
        look = 'blend'
    elif number and int(number[1], 16) & CUT_BIT:
        look = 'cut'
    if raster and struct.unpack_from('<I', raster, 4)[0] == 0:     # (back sides left out)
        sides = 'front'
    return look + ' ' + sides


def mirrored(material, picture):
    """in which of its two directions a material's picture goes on as in a mirror, not as it begins"""
    ways = {p['param_id']: p['param'][1] for p in material['attributes'] if p['param'][0] == SAMPLER}
    at = next((p['param_id'] for p in material['attributes'] if p['param'][1] == picture and p['param_id'] + 16 in ways), None)
    return [w == MIRRORED for w in struct.unpack_from('<2I', ways[at + 16])] if at is not None else [False, False]


mesh_data, texture_png, write_model, decode_track = arena.mesh_data, arena.texture_png, arena.write_model, arena.decode_track
bool_track, vec4_track, wait_visibility, fighter_of = arena.bool_track, arena.vec4_track, arena.wait_visibility, arena.fighter_of
write_files_motions, replay_needs, scale_of, make_object = arena.write_files_motions, arena.replay_needs, arena.scale_of, arena.make_object
write_files_model, write_motion = arena.write_files_model, arena.write_motion

SHOWN = dict(pickel_sword='swordiron', pickel_axe='axeiron', pickel_pick='pickiron', pickel_shovel='shoveliron', pickel_fishingrod='fishrod', pickel_table='table', pickelobject='stone_00')
making = ''                                    # the weapon or item whose model is being made


def seen_from_afar(name, names):
    """a simpler part for when the fighter is far away, of a part that is there in full"""
    full = re.sub('_(v?low|middle)$', '', name)
    return full != name and (full in names or full + '_high' in names)


def mesh_data_and_looks(files, *a, **k):
    from brawl import ssbh
    materials = {e['label']: e for e in ssbh.parse(files.get('model.numatb'))[2]['entries']}
    looks = {label: look_of(e) for label, e in materials.items()}
    meshes = mesh_data(files, *a, **k)
    names = {m['name'] for m in meshes}
    meshes = [m for m in meshes if not seen_from_afar(m['name'], names)]
    for m in meshes:
        m['look'] = 'blend front' if m.get('layer') else looks.get(m['material'], 'solid both')
        if m['tex'] and m['name'].lower().startswith('shadowcast'):      # (left out by its name, but it has a picture: it is seen too)
            m['name'] = 'seen_' + m['name']
        if making in SHOWN and m['name'] == SHOWN[making]:               # (a name no motion knows, so that none hides it again)
            m['name'], m['default'] = 'seen_' + m['name'], True
        for way, turned in enumerate(mirrored(materials[m['material']], m['tex']) if m['tex'] and m['material'] in materials else ()):
            if turned:                    # (the viewer lets every picture begin again: these are folded back into it here)
                m['uv'] = m['uv'].copy()
                m['uv'][:, way] = 1 - np.abs(m['uv'][:, way] % 2 - 1)
    return meshes


def texture_with_alpha(data, path, shader=''):
    """made smaller here, colours and alpha each on their own: together, what has no alpha would turn black (Little Mac's skin).
    Written once, small: written in full first, the pictures alone were half of the time a match takes"""
    from PIL import Image
    (most, arena.TEX_MAX), full, save = (arena.TEX_MAX, 1 << 20), [], Image.Image.save
    Image.Image.save = lambda im, to, *a, **k: full.append(im)
    try:
        made = texture_png(data, path, 'kept_alpha')
    finally:
        arena.TEX_MAX, Image.Image.save = most, save
    if made and full:
        im = full[-1]
        if max(im.size) > most:
            size = [max(1, x * most // max(im.size)) for x in im.size]
            im = Image.merge(im.mode, [c.resize(size, Image.BILINEAR) for c in im.split()])
        im.save(path, compress_level=1)
    return made


AS_RECORDED = dict(flame_first='eflame', flame_only='eflame', light_first='elight', light_only='elight')      # (Pyra and Mythra: a match names them without the e)


def fighter_with_model(ui40):
    """Mii fighters have no model among the fighters' files: without a name they are a plain figure, and the rest of the match is made"""
    name = fighter_of(ui40) or next((folder for key, folder in AS_RECORDED.items() if name_hash('ui_chara_' + key) & arena.M40 == ui40), None)
    return None if name and name.startswith('mii') else name


def write_model_and_looks(path, bones, meshes, tex_names):
    with open(os.path.join(os.path.dirname(path), 'looks.txt'), 'w') as f:
        f.write(''.join(m.get('look', 'solid both') + '\n' for m in meshes))
    write_model(path, bones, meshes, tex_names)


def helper_rows(data, bone_of):
    """model.nuhlpb, the bones that go after others: "aim <the bone it points to> <bone> -1 <numbers>", "orient <the bone it follows> <bone> <the bone both are seen from> <numbers>".
    The numbers as the file has them: aim: the axis that points, the one that stays up, two turns; orient: how much of each axis, two turns"""
    from brawl import ssbh
    names = [('n%d' % i, ssbh.STR(4)) for i in range(7)]
    numbers = [('f%02d' % i, 'f32') for i in range(20)]
    aims = ssbh.A(ssbh.S(*names, ('a', 'u32'), ('b', 'u32'), *numbers))
    orients = ssbh.A(ssbh.S(*names[:5], ('type', 'u32'), *numbers[:17]))
    if data[:4] != b'HBSS' or struct.unpack_from('<HH', data, 0x14) != (1, 1):
        raise ValueError('not a list of helper bones this tool knows')
    of, rows = ssbh.read(data, 0x18, ssbh.S(('aims', aims), ('orients', orients))), []
    for kind, source, target, seen, count in (('aims', 'n1', 'n5', '', 14), ('orients', 'n3', 'n4', 'n1', 11)):
        for e in of[kind]:
            if e[source] in bone_of and e[target] in bone_of and (not seen or e[seen] in bone_of):
                rows.append(' '.join([kind[:-1], str(bone_of[e[source]]), str(bone_of[e[target]]), str(bone_of.get(e.get(seen), -1))] + ['%.7g' % e[n] for n, _ in numbers[:count]]))
    return list(dict.fromkeys(rows))          # (some have the same row twice)


def write_files_model_and_helpers(files, d, *a, **k):
    made = write_files_model(files, d, *a, **k)
    try:
        data = files.get('model.nuhlpb')
        if data:
            with open(os.path.join(d, 'names.txt')) as f:
                bone_of = {name: i for i, name in enumerate(f.read().split('\n'))}
            rows = helper_rows(data, bone_of)
            with open(os.path.join(d, 'helpers.txt'), 'w') as f:
                f.write(''.join(r + '\n' for r in rows))
    except Exception as e:                    # (without them the bones stay as they rest: as good as before)
        print('helper bones', d, e)
    return made


def make_object_and_material(arc, tree, cat, kind, *a, **k):
    global making
    making = arena.object_place(cat, kind)[0]
    try:
        return make_object(arc, tree, cat, kind, *a, **k)
    finally:
        making = ''


def at_rest(local):
    """scale, quaternion and translation of a bone's own matrix (rows, the place in the last one)"""
    m = np.array(struct.unpack('<16f', local)).reshape(4, 4)
    size = np.linalg.norm(m[:3, :3], axis=1)
    if np.linalg.det(m[:3, :3]) < 0:
        size = -size
    r = (m[:3, :3] / size[:, None]).T
    w, x, y, z = (np.sqrt(max(0, 1 + a * r[0, 0] + b * r[1, 1] + c * r[2, 2])) / 2 for a, b, c in ((1, 1, 1), (1, -1, -1), (-1, 1, -1), (-1, -1, 1)))
    most = int(np.argmax((w, x, y, z)))       # (the others by it, as their signs count)
    if most == 0:
        x, y, z = (r[2, 1] - r[1, 2]) / (4 * w), (r[0, 2] - r[2, 0]) / (4 * w), (r[1, 0] - r[0, 1]) / (4 * w)
    elif most == 1:
        w, y, z = (r[2, 1] - r[1, 2]) / (4 * x), (r[0, 1] + r[1, 0]) / (4 * x), (r[0, 2] + r[2, 0]) / (4 * x)
    elif most == 2:
        w, x, z = (r[0, 2] - r[2, 0]) / (4 * y), (r[0, 1] + r[1, 0]) / (4 * y), (r[1, 2] + r[2, 1]) / (4 * y)
    else:
        w, x, y = (r[1, 0] - r[0, 1]) / (4 * z), (r[0, 2] + r[2, 0]) / (4 * z), (r[1, 2] + r[2, 1]) / (4 * z)
    return [*size, x, y, z, w, *m[3, :3]]


rests = {}                                    # the bones of the model whose motions are being written, as they rest
hip = 1                                       # how much closer to the body's middle the hips are than in the file (a throw made for a taller fighter)
RESTS = (1, slice(7, 10)), (2, slice(3, 7)), (4, slice(0, 3))      # a track's transform flags: place, turn, size are the skeleton's


def write_motion_and_rests(path, anim, bone_of):
    buffer = bytearray(anim['buffer'])
    for name, t, rest in ((n['name'], n['tracks'][0], rests.get(n['name'])) for g in anim['groups'] if g['type'] == 1 for n in g['nodes'] if n['tracks']):
        moved = name == 'Hip' and hip != 1
        if rest is None or not (t.get('transform_flags', 0) & 7 or moved):
            continue
        a = decode_any_track(bytes(buffer[t['data_offset']:t['data_offset'] + t['data_size']]), t['flags'], t['frame_count'])
        if a is None:
            continue
        rows = np.zeros((len(a), 11), '<f4')
        rows[:, :10] = a
        if moved:
            rows[:, 7:10] *= hip
        for bit, part in RESTS:
            if t.get('transform_flags', 0) & bit:
                rows[:, part] = rest[part]
        data = rows.tobytes()                 # (written behind the others, plain: one row a frame, or one for all)
        t.update(data_offset=len(buffer), data_size=len(data), flags=t['flags'] & 0xff | (0x100 if len(a) == t['frame_count'] else 0x500))
        buffer += data
    write_motion(path, dict(anim, buffer=bytes(buffer)), bone_of)


def bones_at_rest(model):
    from brawl import ssbh
    data = model.get('model.nusktb')
    bones = ssbh.parse(data)[2] if data else dict(bone_entries=[])
    return {b['name']: at_rest(bones['local'][i]) for i, b in enumerate(bones['bone_entries'])}


def write_motions_and_rows(files, model, missing, folder):
    rests.clear()
    try:
        rests.update(bones_at_rest(model))
    except Exception as e:                    # (without them the motions are as SSBU Arena's tool has them)
        print('bones at rest', folder, e)
    made, listed, rows = write_files_motions(files, model, missing, folder), files.get('motion_list.bin'), []
    if listed is not None:
        p = 24
        for _ in range(struct.unpack_from('<Q', listed, 16)[0]):
            key, _game, flags, blends, n, tail = struct.unpack_from('<QQHBBI', listed, p)
            p += 24 + 8 * n + (n + 3) // 4 * 4 + tail
            rows.append('%010x %d %d\n' % (key & arena.M40, flags, blends))
        path = os.path.join(folder, 'moves.txt')
        with open(path + '.tmp', 'w') as f:
            f.write(''.join(rows))
        os.replace(path + '.tmp', path)
    return made


def name_hash(name):
    return len(name) << 32 | zlib.crc32(name.encode())


needed_fighters = []                          # those of the match: name, colour, slot, player


def needs_and_mixed_in(path):
    replay, fighters, motions = replay_needs(path)
    needed_fighters[:] = fighters
    for used in motions.values():
        used.add(name_hash('wait'))
        for fall in ('fall', 'fall_aerial'):
            if any(m & 0xffffffffff == name_hash(fall) & 0xffffffffff for m in used):
                used.update((name_hash(fall + '_f'), name_hash(fall + '_b')))
    return replay, fighters, motions


sizes = {}


def size_of(arc, tree, name, colour, slot, replay, out):
    try:
        if not sizes:
            from brawl import prc
            read = prc.Prc(arena.Files(arc, tree, 'fighter/resident_param', 'fighter/common/param').get('fighter_param.prc')).root
            for _, row in dict(read[1])[name_hash('fighter_param_table')][1]:
                row = dict(row)
                sizes[row[name_hash('fighter_kind')][1]] = row[name_hash('scale')][1]
        return '%g' % sizes[name_hash('fighter_kind_' + name)]
    except Exception as e:
        print('size of', name, e)
        return scale_of(arc, tree, name, colour, slot, replay, out)


THROWN = 70                                   # the status of who is being thrown


def write_throws(arc, tree, victim, slot, replay, out):
    """the motions this fighter was thrown with, as each other fighter of the match has them, on this one's bones"""
    global hip
    used = {fr['f'][slot]['motion'] & arena.M40 for fr in replay.frames if slot in fr['f'] and fr['f'][slot]['status'] == THROWN}
    if not used:
        return
    model = arena.Files(arc, tree, 'fighter/%s/c00' % victim, 'fighter/%s/model/body/c00' % victim)
    for ui, _colour, by_slot, _entry in needed_fighters:
        thrower = arena.fighter_of(ui)
        if not thrower or by_slot == slot:
            continue
        folder = os.path.join(out, victim + arena.MM, thrower + arena.MM)
        missing = [m for m in sorted(used) if not os.path.exists(os.path.join(folder, '%010x.rva' % m))]
        if not missing:
            continue
        os.makedirs(folder, exist_ok=True)
        try:
            own, theirs = (bones_at_rest(m)['Rot'][8] for m in (model, arena.Files(arc, tree, 'fighter/%s/c00' % thrower, 'fighter/%s/model/body/c00' % thrower)))
            hip = own / theirs if own > 0 and theirs > 0 else 1
            arena.write_files_motions(arena.Files(arc, tree, 'fighter/%s/c00' % thrower, 'fighter/%s/motion/body/c00' % thrower), model, missing, folder)
        except Exception as e:                # (without them they are thrown as their own files say)
            print('thrown', victim, 'by', thrower, e)
        finally:
            hip = 1


def throws_and_size(arc, tree, name, colour, slot, replay, out):
    """(the one step that is there for every fighter and knows the slot)"""
    write_throws(arc, tree, name, slot, replay, out)
    return size_of(arc, tree, name, colour, slot, replay, out)


def decode_any_track(data, flags, frame_count):
    if flags >> 8 in (1, 5):          # 11 numbers a frame (scale, quaternion, translation, one more), or once for all of them
        n = frame_count if flags >> 8 == 1 else 1
        if len(data) >= n * 44:
            return np.frombuffer(data, '<f4', n * 11).reshape(n, 11)[:, :10].copy()
    return decode_track(data, flags, frame_count)


def once_for_all(flags):              # 0x2..: one value for the whole motion, as 0x5..
    return flags & 0xff | 0x500 if flags >> 8 == 2 else flags


def bool_any_track(data, flags, count):
    return bool_track(data, once_for_all(flags), count)


def vec4_any_track(data, flags, frame_count):
    return vec4_track(data, once_for_all(flags), frame_count)


CALM = 'wait_2 wait_3 wait_4 wait_5 walk_slow walk_middle walk_fast turn squat squat_wait squat_rv landing_light jump_squat run_brake'.split()


def shown_standing(arc, tree, fighter):
    """what a fighter shows standing, and of the parts its standing motion does not name: those most calm motions start with
    (the standing one is silent about most faces; attacks have faces of their own)"""
    from brawl import ssbh
    shown = wait_visibility(arc, tree, fighter)
    try:
        files = arena.Files(arc, tree, 'fighter/%s/c00' % fighter, 'fighter/%s/motion/body/c00' % fighter)
        listed, starts = files.get('motion_list.bin'), {}
        rows = arena.motion_rows(listed) if listed else {}
        for name in {r[0] & arena.M40 for r in (rows.get(len(n) << 32 | zlib.crc32(n.encode())) for n in CALM) if r}:
            with contextlib.redirect_stdout(io.StringIO()):      # (it speaks of every file it cannot unpack)
                data = files.get(name)
            anim = ssbh.parse(data)[2] if data else {'groups': []}
            for node in (n for g in anim['groups'] if g['type'] == 2 for n in g['nodes']):
                t = node['tracks'][0]
                b = arena.bool_track(anim['buffer'][t['data_offset']:t['data_offset'] + t['data_size']], t['flags'], t['frame_count'])
                starts.setdefault(node['name'], []).append(bool(b and b[0]))
        return {**{n: 2 * sum(on) > len(on) for n, on in starts.items()}, **shown}
    except Exception as e:
        print('shown standing', fighter, e)
        return shown


arena.mesh_data, arena.texture_png, arena.write_model, arena.decode_track = mesh_data_and_looks, texture_with_alpha, write_model_and_looks, decode_any_track
arena.bool_track, arena.vec4_track, arena.wait_visibility, arena.fighter_of = bool_any_track, vec4_any_track, shown_standing, fighter_with_model
arena.write_files_motions, arena.replay_needs, arena.scale_of, arena.make_object = write_motions_and_rows, needs_and_mixed_in, throws_and_size, make_object_and_material
arena.write_files_model, arena.write_motion = write_files_model_and_helpers, write_motion_and_rests


def forget_older(out):
    """what this script made in earlier versions, which nothing reads any more: only in its own folder, only names it gives"""
    if os.path.basename(os.path.normpath(out)) != HOME or os.path.islink(out):
        return
    now = {re.sub('[0-9]+$', '', v): int(re.search('[0-9]+$', v)[0]) for v in (arena.VM, arena.MM, arena.LIST)}
    for entry in list(os.scandir(out)):
        name = re.fullmatch('([a-z0-9_]+(_om|_o)|(replays))([0-9]+)', entry.name)
        if name and int(name[4]) < now[name[2] or name[3]] and entry.is_dir(follow_symlinks=False):
            shutil.rmtree(entry.path, ignore_errors=True)


if __name__ == '__main__':
    arena.main()
    forget_older(sys.argv[sys.argv.index('--out') + 1])
