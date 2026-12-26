"""tools/arena_replay.py: what it adds to SSBU Arena's replay tool, on a stand-in for that tool. No game files and no SSBU Arena needed."""
from pathlib import Path
import importlib.util
import os
import struct
import sys
import tempfile
import types
import unittest
import zlib

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def material(shader, *states):
    return dict(label=shader, shader_label=shader, attributes=[dict(param_id=i, param=p) for i, p in enumerate(states)])


def name_hash(name):
    return len(name) << 32 | zlib.crc32(name.encode())


def blend(behind, coverage=0):
    return 0x11, struct.pack('<12I', 1, 0, behind, 1, 0, 0, coverage, 0, 0, 0, 0, 0)


def raster(cull):
    return 0x12, struct.pack('<8I', 1, cull, 0, 0, 0, 0, 0, 0)


@unittest.skipUnless(importlib.util.find_spec('numpy'), "SSBU Arena's Python has numpy, this one does not")
class ArenaReplayTests(unittest.TestCase):
    def setUp(self):
        self.arena = arena = types.ModuleType('replay_assets')
        arena.VM, arena.MM, arena.LIST = '_v5', '_m5', 'replays5'
        self.meshes = [('body', 'a', {}), ('body', 'a', dict(layer=True))]
        arena.mesh_data = lambda files: [dict(name=name, tex=tex, material='SFX_PBS_010002000804826b_opaque', **more) for name, tex, more in self.meshes]
        arena.TEX_MAX, arena.fighter_of = 512, {1: 'mario', 2: 'miigunner'}.get
        arena.texture_png = lambda data, path, shader='': data and (data.save(path) or shader)
        arena.write_model = lambda path, bones, meshes, names: Path(path).write_text('model')
        arena.decode_track = lambda data, flags, frames: 'its own'
        arena.bool_track = lambda data, flags, count: [bool(data[0])] if flags >> 8 == 5 else [bool(x) for x in data[:count]] if flags >> 8 == 1 else None
        arena.vec4_track = lambda data, flags, frames: 'once' if flags >> 8 == 5 else None
        arena.wait_visibility = lambda arc, tree, fighter: dict(face=True, blink=False)
        arena.M40 = (1 << 40) - 1
        arena.write_files_motions = lambda files, model, missing, folder: len(missing)
        self.motions = []
        arena.write_motion = lambda path, anim, bone_of: self.motions.append(anim)
        arena.replay_needs = lambda path: ('match', [], {0: {name_hash('fall')}, 1: {name_hash('run')}})
        arena.scale_of = lambda *a: '1.04'
        arena.write_files_model = lambda files, d, shown=None: Path(d, 'names.txt').write_text('Trans\nArmR\nHandR\nH_ElbowR') and 1
        arena.object_place = lambda cat, kind: ({570: 'pickel_sword', 30: 'link_bow'}[kind], None)
        arena.make_object = lambda arc, tree, cat, kind, *a: arena.mesh_data({})
        brawl, ssbh = types.ModuleType('brawl'), types.ModuleType('ssbh')
        brawl.ssbh = ssbh
        ssbh.parse = lambda data: (1, 6, dict(entries=[material('SFX_PBS_010002000804826b_opaque', blend(0), raster(0))]))
        self.modules = dict(replay_assets=arena, brawl=brawl)
        sys.modules.update(self.modules)
        os.environ['OPENSMASH_ARENA_TOOLS'] = tempfile.gettempdir()
        sys.modules.pop('arena_replay', None)
        self.tool = importlib.import_module('arena_replay')

    def tearDown(self):
        for name in [*self.modules, 'arena_replay']:
            sys.modules.pop(name, None)
        sys.path.remove(os.environ.pop('OPENSMASH_ARENA_TOOLS'))

    def test_how_a_material_is_seen_through(self):
        look = self.tool.look_of
        self.assertEqual(look(material('SFX_PBS_010002000800824f_opaque', blend(0), raster(0))), 'solid front')
        self.assertEqual(look(material('SFX_PBS_010002000804826b_opaque', blend(0), raster(2))), 'cut both')
        self.assertEqual(look(material('SFX_PBS_010002000800824f_sort', blend(6), raster(0))), 'blend front')
        self.assertEqual(look(material('SFX_PBS_010002000800824f_opaque', blend(0, 1))), 'cut both')
        self.assertEqual(look(material('unnamed')), 'solid both')

    def test_what_is_written(self):
        meshes = self.arena.mesh_data({})
        self.assertEqual([m['look'] for m in meshes], ['cut front', 'blend front'])
        with tempfile.TemporaryDirectory() as d:
            self.arena.write_model(os.path.join(d, 'model.rvm'), [], meshes, [])
            self.assertEqual(Path(d, 'looks.txt').read_text(), 'cut front\nblend front\n')
            self.assertEqual(Path(d, 'model.rvm').read_text(), 'model')
        self.assertNotEqual((self.arena.VM, self.arena.MM, self.arena.LIST), ('_v5', '_m5', 'replays5'))

    @unittest.skipUnless(importlib.util.find_spec('PIL'), "SSBU Arena's Python has PIL, this one does not")
    def test_a_smaller_picture_keeps_the_colours_without_alpha(self):
        from PIL import Image
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, 'tex0.png')
            self.assertIn('alpha', self.arena.texture_png(Image.new('RGBA', (1024, 512), (200, 150, 100, 0)), path, 'SFX_opaque'))
            with Image.open(path) as im:
                self.assertEqual((im.size, im.getpixel((9, 9))), ((512, 256), (200, 150, 100, 0)))
            self.assertFalse(self.arena.texture_png(None, path))
        self.assertEqual(self.arena.TEX_MAX, 512)

    def test_parts_for_far_away(self):
        self.meshes = [(n, 'a', {}) for n in ('shield', 'shield_low', 'body_high', 'body_low', 'fur', 'fur_vlow', 'belly_low', 'Eyeblow', 'fur_group_high', 'fur_group_middle', 'body_middle_part', 'waist_middle')]
        self.assertEqual([m['name'] for m in self.arena.mesh_data({})], ['shield', 'body_high', 'fur', 'belly_low', 'Eyeblow', 'fur_group_high', 'body_middle_part', 'waist_middle'])

    def test_a_fighter_without_a_model(self):
        self.assertEqual([self.arena.fighter_of(ui) for ui in (1, 2, 3)], ['mario', None, None])
        self.assertEqual([self.arena.fighter_of(name_hash('ui_chara_' + n)) for n in ('flame_first', 'light_first')], ['eflame', 'elight'])

    def test_tracks_without_compression(self):
        data = struct.pack('<22f', *range(22))
        track = self.arena.decode_track(data, 0x101, 2)
        self.assertEqual(track.shape, (2, 10))
        self.assertEqual(track[1][0], 11)
        self.assertEqual(self.arena.decode_track(data, 0x501, 9).shape, (1, 10))
        self.assertEqual(self.arena.decode_track(data, 0x401, 2), 'its own')

    def test_a_value_for_the_whole_motion(self):
        self.assertEqual(self.arena.bool_track(b'\1', 0x208, 9), [True])
        self.assertEqual(self.arena.bool_track(b'\0', 0x208, 9), [False])
        self.assertEqual(self.arena.vec4_track(b'', 0x209, 9), 'once')
        self.assertEqual(self.arena.bool_track(b'\1\0', 0x108, 2), [True, False])

    def test_a_shadow_caster_with_a_picture_is_seen(self):
        self.meshes = [('shadowcast_meshShape', 'wood', {}), ('shadowcast_meshShape', None, {}), ('shadow_onlyShape', 'a', {})]
        self.assertEqual([m['name'] for m in self.arena.mesh_data({})], ['seen_shadowcast_meshShape', 'shadowcast_meshShape', 'shadow_onlyShape'])

    def test_a_picture_that_goes_on_as_in_a_mirror(self):
        import numpy as np
        entry = dict(label='floor', shader_label='floor', attributes=[dict(param_id=0x5c, param=(0xb, 'rings')), dict(param_id=0x6c, param=(0xe, struct.pack('<14I', 0, 2, *[0] * 12)))])
        self.modules['brawl'].ssbh.parse = lambda data: (1, 6, dict(entries=[entry]))
        points = np.array([[1.25, .25], [1.25, 1.25], [-.5, -.75], [0, 2]], '<f4')
        self.arena.mesh_data.__globals__['mesh_data'] = lambda files: [dict(name='main', tex='rings', material='floor', uv=points)]
        self.assertEqual(self.arena.mesh_data({'model.numatb': b''})[0]['uv'].tolist(), [[1.25, .25], [1.25, .75], [-.5, .75], [0, 0]])

    def test_what_calm_motions_start_with_is_shown(self):
        motions = {1: dict(hair=b'\1\1', blink=b'\1\1', other=b'\1\1', talk=b'\0\1'), 2: dict(hair=b'\1\0', other=b'\0\1', talk=b'\0\0'), 3: dict(talk=b'\1\1', angry=b'\1\1')}

        def anim(tracks):
            nodes = [dict(name=n, tracks=[dict(data_offset=i * 2, data_size=2, flags=0x108, frame_count=2)]) for i, n in enumerate(tracks)]
            return dict(groups=[dict(type=2, nodes=nodes)], buffer=b''.join(tracks.values()))
        self.arena.motion_rows = lambda listed: {1: (), **{len(n) << 32 | zlib.crc32(n.encode()): r for n, r in dict(walk_slow=(1,), turn=(2,), squat=(), attack_11=(3,)).items()}}
        self.arena.Files = lambda *a: {'motion_list.bin': b'list', 1: motions[1], 2: motions[2], 3: motions[3]}
        self.modules['brawl'].ssbh.parse = lambda data: (1, 6, anim(data))
        self.assertEqual(self.arena.wait_visibility(None, None, 'mario'), dict(face=True, blink=False, hair=True, other=False, talk=False))

    def test_the_list_of_motions_is_kept(self):
        def row(name, flags, blends, files):
            return struct.pack('<QQHBBI', name_hash(name), 0, flags, blends, files, 28) + bytes(8 * files + (files + 3) // 4 * 4 + 28)
        listed = struct.pack('<QQQ', 0, 0, 3) + row('wait', 2, 4, 1) + row('entry', 0, 0, 0) + row('turn', 0x481, 5, 2)
        with tempfile.TemporaryDirectory() as d:
            self.assertEqual(self.arena.write_files_motions({'motion_list.bin': listed}, None, [1, 2], d), 2)
            self.assertEqual(Path(d, 'moves.txt').read_text(), ''.join('%010x %d %d\n' % (name_hash(n) & self.arena.M40, f, b) for n, f, b in (('wait', 2, 4), ('entry', 0, 0), ('turn', 0x481, 5))))
            self.assertEqual(os.listdir(d), ['moves.txt'])
        with tempfile.TemporaryDirectory() as d:
            self.arena.write_files_motions({}, None, [1], d)
            self.assertEqual(os.listdir(d), [])

    def test_bones_a_motion_leaves_as_they_rest(self):
        import numpy as np
        turned = struct.pack('<16f', 0, 2, 0, 0, -2, 0, 0, 0, 0, 0, 2, 0, 1.75, 3, -4, 1)      # (twice as large, a quarter turn round Z)
        sys.modules['brawl'].ssbh.parse = lambda data: (1, 0, dict(bone_entries=[dict(name='ArmL')], local=[turned]))
        with tempfile.TemporaryDirectory() as d:
            self.arena.write_files_motions({}, {'model.nusktb': b'x'}, [], d)
        own = [1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0]
        def track(name, flags, transform, frames):
            return dict(name=name, tracks=[dict(flags=flags, frame_count=frames, transform_flags=transform, data_offset=0, data_size=44)])
        nodes = [track('ArmL', 0x501, 1, 9), track('ArmL', 0x501, 6, 9), track('ArmL', 0x501, 0, 9), track('Other', 0x501, 1, 9)]
        self.arena.write_motion('', dict(groups=[dict(type=1, nodes=nodes)], buffer=struct.pack('<11f', *own)), {})
        anim, half = self.motions[0], 0.5 ** 0.5
        def rows(node):
            t = node['tracks'][0]
            return self.tool.decode_any_track(anim['buffer'][t['data_offset']:t['data_offset'] + t['data_size']], t['flags'], t['frame_count'])
        for node, want in zip(nodes, ([1, 1, 1, 0, 0, 0, 1, 1.75, 3, -4], [2, 2, 2, 0, 0, half, half, 0, 0, 0], own[:10], own[:10])):
            self.assertTrue(np.allclose(rows(node), [want]), (rows(node), want))
        for q in ([0.5, 0.5, 0.5, 0.5], [1, 0, 0, 0], [0.6, 0, 0.8, 0], [0, 0.6, 0.8, 0]):       # (each of the ways it is worked out)
            x, y, z, w = q
            m = [1 - 2 * (y * y + z * z), 2 * (x * y + z * w), 2 * (x * z - y * w), 0, 2 * (x * y - z * w), 1 - 2 * (x * x + z * z), 2 * (y * z + x * w), 0,
                 2 * (x * z + y * w), 2 * (y * z - x * w), 1 - 2 * (x * x + y * y), 0, 0, 0, 0, 1]
            self.assertAlmostEqual(abs(np.dot(self.tool.at_rest(struct.pack('<16f', *m))[3:7], q)), 1, 5)

    def test_who_is_thrown_moves_as_the_throwers_files_say(self):
        def bones(height):
            return dict(bone_entries=[dict(name='Rot'), dict(name='Hip')], local=[struct.pack('<16f', 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, height, 0, 1)] * 2)
        sys.modules['brawl'].ssbh.parse = lambda data: (1, 0, bones(6 if data == b'mario' else 12))
        self.arena.Files = lambda arc, tree, group, folder: {'model.nusktb': folder.split('/')[1].encode(), 'of': folder}
        self.arena.fighter_of = {1: 'mario', 2: 'link'}.get
        asked = []
        def write(files, model, missing, folder):
            asked.append((files['of'], model['of'], missing, Path(folder).name, Path(folder).parent.name))
            track = dict(name='Hip', tracks=[dict(flags=0x501, frame_count=1, transform_flags=0, data_offset=0, data_size=44)])
            self.arena.write_motion('', dict(groups=[dict(type=1, nodes=[track])], buffer=struct.pack('<11f', 1, 1, 1, 0, 0, 0, 1, 2, 4, 6, 0)), {})
            t, anim = track['tracks'][0], self.motions[-1]
            asked.append(self.tool.decode_any_track(anim['buffer'][t['data_offset']:], t['flags'], 1)[0, 7:].tolist())
            Path(folder, '%010x.rva' % missing[0]).write_text('')
        self.tool.write_files_motions = write
        self.tool.needed_fighters[:] = [(1, 0, 0, 0), (2, 0, 1, 1)]
        frames = [dict(f={0: dict(status=s, motion=m), 1: dict(status=64, motion=9)}) for s, m in ((0, 5), (70, 7), (70, 7))]
        self.tool.sizes[name_hash('fighter_kind_mario')] = 1
        with tempfile.TemporaryDirectory() as d:
            for _ in range(2):                # (the second time they are there)
                self.arena.scale_of(None, None, 'mario', 0, 0, types.SimpleNamespace(frames=frames), d)
                self.arena.scale_of(None, None, 'link', 0, 1, types.SimpleNamespace(frames=frames), d)
        self.assertEqual(asked[0], ('fighter/link/motion/body/c00', 'fighter/mario/model/body/c00', [7], 'link_om4', 'mario_om4'))
        self.assertEqual(len(asked), 2)
        self.assertEqual(asked[1], [1, 2, 3])

    def test_the_bones_that_go_after_others_are_kept(self):
        # (the file as the game has it: offsets count from where they stand)
        def text(at, name, end):
            struct.pack_into('<Q', data, at, end - at)
            data.extend(name.encode() + bytes(4 - len(name) % 4))
        data = bytearray(0x18 + 32)
        data[:4], data[0x10:0x18] = b'HBSS', b'BPLH' + struct.pack('<HH', 1, 1)
        for field, names, tail in ((0x18, ['a', 'HandR', 'x', 'DEFAULT', 'DEFAULT', 'H_ElbowR', 'x'], struct.pack('<2I20f', 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 1, *[0] * 6)),
                                   (0x28, ['b', 'Trans', 'x', 'ArmR', 'H_ElbowR'], struct.pack('<I17f', 2, .5, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, *[180] * 6))):
            at = len(data)
            struct.pack_into('<QQ', data, field, at - field, 1)
            data.extend(bytes(8 * len(names)) + tail)
            for i, name in enumerate(names):
                text(at + 8 * i, name, len(data))
        ssbh = sys.modules['brawl'].ssbh
        ssbh.S, ssbh.A, ssbh.STR = lambda *f: ('struct', f), lambda t: ('array', t), lambda n: ('str', n)
        def size(t):
            return {'u32': 4, 'f32': 4}[t] if isinstance(t, str) else 8 if t[0] == 'str' else 16 if t[0] == 'array' else sum(size(f) for _, f in t[1])
        def read(b, at, t):
            if isinstance(t, str):
                return struct.unpack_from('<' + dict(u32='I', f32='f')[t], b, at)[0]
            if t[0] == 'struct':
                made = {}
                for name, f in t[1]:
                    made[name] = read(b, at, f)
                    at += size(f)
                return made
            to = at + struct.unpack_from('<Q', b, at)[0]
            return bytes(b[to:b.index(0, to)]).decode() if t[0] == 'str' else [read(b, to + i * size(t[1]), t[1]) for i in range(struct.unpack_from('<Q', b, at + 8)[0])]
        ssbh.read = read
        with tempfile.TemporaryDirectory() as d:
            self.assertEqual(self.arena.write_files_model({'model.nuhlpb': bytes(data)}, d), 1)
            self.assertEqual(Path(d, 'helpers.txt').read_text(), 'aim 2 3 -1 1 0 0 0 1 0 0 0 0 1 0 0 0 1\norient 1 3 0 0.5 0 0 0 0 0 1 0 0 0 1\n')
        for damaged in ({}, {'model.nuhlpb': b'HBSS'}):
            with tempfile.TemporaryDirectory() as d:
                self.assertEqual(self.arena.write_files_model(damaged, d), 1)
                self.assertFalse(os.path.exists(os.path.join(d, 'helpers.txt')))

    def test_motions_the_game_mixes_in_are_made_too(self):
        motions = self.arena.replay_needs('a.ssbv')[2]
        self.assertEqual(motions, {0: {name_hash(n) for n in ('fall', 'fall_f', 'fall_b', 'wait')}, 1: {name_hash('run'), name_hash('wait')}})

    def test_sizes_from_the_games_parameters(self):
        prc = types.ModuleType('prc')
        row = ('struct', [(name_hash('fighter_kind'), ('hash', name_hash('fighter_kind_popo'))), (name_hash('scale'), ('f32', 0.9399999976158142))])
        prc.Prc = lambda data: types.SimpleNamespace(root=('struct', [(name_hash('fighter_param_table'), ('list', [row]))]))
        self.modules['brawl'].prc = prc
        self.arena.Files = lambda *a: {'fighter_param.prc': b''}
        self.assertEqual(self.arena.scale_of(None, None, 'popo', 0, 0, types.SimpleNamespace(frames=[]), ''), '0.94')
        self.assertEqual(self.arena.scale_of(None, None, 'mario', 0, 0, types.SimpleNamespace(frames=[]), ''), '1.04')

    def test_steves_tools_show_one_material(self):
        self.meshes = [(n, 'a', dict(default=False)) for n in ('swordwood', 'swordiron', 'swordiron')]
        shown = [(m['name'], m['default']) for m in self.arena.make_object(None, None, 1, 570)]
        self.assertEqual(shown, [('swordwood', False), ('seen_swordiron', True), ('seen_swordiron', True)])
        self.assertFalse(any(m['default'] for m in self.arena.make_object(None, None, 1, 30)))
        self.assertFalse(any(m['default'] for m in self.arena.mesh_data({})))

    def test_models_of_older_versions_are_cleared_out(self):
        old = 'mario_c00_o2', 'obj_mario_fireball_c00_o1', 'mario_om3', 'obj_mario_fireball_om2', 'replays6'
        kept = 'mario_c00_o4', 'mario_om4', 'replays7', 'mario_c00_o5', 'stage3_battlefield', 'mario_c00_v4', 'mario_m4', 'mine_o', 'replays', 'Copy of mario_om2'
        with tempfile.TemporaryDirectory() as d:
            for home, left in (('replay_assets_opensmash', kept), ('replay_assets', old + kept)):
                for name in old + kept:
                    Path(d, home, name).mkdir(parents=True)
                    Path(d, home, name, 'model.rvm').write_bytes(b'x')
                Path(d, home, 'notes_o1').write_text('a file, not a folder of models')
                self.tool.forget_older(str(Path(d, home)))
                self.assertEqual(sorted(os.listdir(Path(d, home))), sorted(left + ('notes_o1',)))


if __name__ == '__main__':
    unittest.main()
