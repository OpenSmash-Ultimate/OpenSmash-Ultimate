"""tools/shader_aot.py's scan of data.arc for GPU programs. Made-up containers; no game files."""
import os
import importlib.util
import runpy
import struct
from pathlib import Path
import sys
import types
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import shader_aot  # noqa: E402


class ContainersTests(unittest.TestCase):
    """The files of data.arc that hold programs, from a made-up file table."""
    def arc(self, files, regions=14):
        """files: [(extension, flags, [each data entry's offset, None for the empty one])]."""
        paths, infos, datas = b'', [], []
        for i, (ext, flags, offsets) in enumerate(files):
            paths += struct.pack('<4Q', i << 40 | 0x1234, shader_aot.A.hash40(ext), 0, 0)
            infos.append((0, 0, len(datas), flags))
            datas += [(o or 0, 100 if o else 0, 200 if o else 0, 3) for o in offsets]
        tables = {'info_indices': [(0, i) for i in range(len(files))], 'infos': infos}
        return types.SimpleNamespace(t=paths, tab={'paths': (0, 32, len(files))}, regions=regions, _entry=lambda table, i, _f: tables[table][i],
                                     _data=lambda i: datas[i] if i < len(datas) else None)

    def test_a_file_stored_once_per_region_or_language(self):
        """Its first entry is empty and the others follow (Shulk's effects: each region's programs were left out)."""
        found = shader_aot.containers(self.arc([('eff', 0x1000, [10]), ('eff', 0x9000, [None, *range(20, 34)]), ('arc', 0x11000, [None, 40, 41, 42, 43, 44]),
                                                ('nushdb', 0x10, [50]), ('bin', 0, [60]), ('eff', 0x1000, [10])]))
        self.assertEqual([(e, w[0]) for e, w in found], [('eff', 10), *(('eff', o) for o in range(20, 34)), *(('arc', o) for o in range(40, 45)), ('nushdb', 50)])

    def test_regions_that_share_their_data_and_an_entry_past_the_table(self):
        found = shader_aot.containers(self.arc([('eff', 0x9000, [None, 20, 20, 21])]))
        self.assertEqual([w[0] for _e, w in found], [20, 21])


@unittest.skipUnless(importlib.util.find_spec('zstandard'), 'needs the zstandard fallback package')
class ZstdFallbackTests(unittest.TestCase):
    def test_complete_and_every_truncated_frame(self):
        import zstandard
        # Force the pre-3.14 path even on CI's Python with compression.zstd.
        with mock.patch.dict(sys.modules, {'compression': None, 'compression.zstd': None}):
            decompress = runpy.run_path(str(ROOT / 'tools/shader_aot.py'))['zstd_decompress']
        original = b'synthetic shader container, with no game data'
        frame = zstandard.ZstdCompressor().compress(original)
        self.assertEqual(decompress(frame), original)
        for end in range(len(frame)):
            with self.subTest(bytes=end), self.assertRaises(zstandard.ZstdError):
                decompress(frame[:end])


class EmptyFilesTests(unittest.TestCase):
    def test_empty_files_are_not_unreadable(self):
        """data.arc has a few empty files marked compressed (the same 7 in 11.0.0 and 13.0.5): nothing
        to read in them. Prepare Shaders said "7 files could not be read" for them."""
        reads = []

        def read(off, n):
            reads.append(off)
            return b'\x28\xb5\x2f\xfd broken'[:n]   # (a zstd frame cut short)
        arc = types.SimpleNamespace(read=read)
        found = [('eff', (100, 0, 0, 3)), ('arc', (200, 0, 0, 3)), ('eff', (300, 8, 64, 3))]
        with mock.patch.object(shader_aot, 'containers', lambda a: found):
            programs, unread = shader_aot.find_programs(arc)
        self.assertEqual(unread, 1)   # (only the one whose data is broken)
        self.assertEqual(reads, [300])
        self.assertEqual(programs, [])


class ReadErrorTests(unittest.TestCase):
    """A Steam Deck tester's SD card failed a read (EIO) part-way through data.arc: Prepare Shaders
    stopped with a traceback. Now the file is tried again, else left out."""

    def arc(self, bad, fail_times=99):
        tries = {}

        def read(off, n):
            tries[off] = tries.get(off, 0) + 1
            if off in bad and tries[off] <= fail_times:
                raise OSError(5, 'Input/output error', '/media/card/base.romfs')
            return b''
        return types.SimpleNamespace(read=read), tries

    def scan(self, arc, offsets):
        found = [('eff', (off, 8, 8, 0)) for off in offsets]
        errors = []
        with mock.patch.object(shader_aot, 'containers', lambda a: found):
            programs, unread = shader_aot.find_programs(arc, errors, pause=0)
        return unread, errors

    def test_an_unreadable_file_is_left_out(self):
        arc, tries = self.arc({200})
        unread, errors = self.scan(arc, [100, 200, 300])
        self.assertEqual(unread, 1)
        self.assertEqual(tries, {100: 1, 200: shader_aot.READ_TRIES, 300: 1})
        self.assertEqual([e.filename for e in errors], ['/media/card/base.romfs'])
        text = shader_aot.read_error_text(errors, '/somewhere')
        self.assertIn('Input/output error, in /media/card/base.romfs', text)
        self.assertNotIn('copy OpenSmash made', text)

    def test_a_second_try_can_read_it(self):
        arc, tries = self.arc({200}, fail_times=1)
        unread, errors = self.scan(arc, [100, 200, 300])
        self.assertEqual((unread, errors), (0, []))
        self.assertEqual(tries[200], 2)

    def test_a_disk_that_stops_answering(self):
        offsets = list(range(0, 100 * 50, 100))
        arc, tries = self.arc(set(offsets[5:]))
        with self.assertRaises(shader_aot.DiskGone):
            self.scan(arc, offsets)
        self.assertEqual(len(tries), 5 + shader_aot.READ_GIVE_UP)   # (stopped there, not after all 50)

    def test_a_copy_of_its_own(self):
        tree = str(ROOT)
        e = OSError(5, 'Input/output error', str(ROOT / 'dump' / 'modules' / 'base.romfs'))
        self.assertIn('copy OpenSmash made', shader_aot.read_error_text([e], tree))


VS_WORD = 1 | 3 << 5 | 1 << 10 | 3 << 17   # a vertex program's first word (is_header's)
PS_WORD = 2 | 3 << 5 | 5 << 10 | 3 << 17   # a pixel program's
MRT, KILLS = 1 << 14, 1 << 15              # (flags most pixel programs have in that word)


def blob_with(size, programs, code=b'\x01'):
    """size zero bytes with each (offset, first word) put in, and something where its code begins."""
    data = bytearray(size)
    for at, word in programs:
        data[at:at + 4] = word.to_bytes(4, 'little')
        if at + 0x50 < size:
            data[at + 0x50:at + 0x50 + len(code)] = code
    return bytes(data)


class ScanTests(unittest.TestCase):
    """Where programs are looked for. In 11.0.0 the scan missed half of the shader databases'
    programs (they start 8 bytes past a 16-byte boundary), every program built into the game's
    executable, and with the first two bytes looked for, every pixel program with flags."""

    def scan(self, ext, data):
        arc = types.SimpleNamespace(read=lambda off, n: data[:n])
        with mock.patch.object(shader_aot, 'containers', lambda a: [(ext, (0, len(data), len(data), 0))]):
            programs, unread = shader_aot.find_programs(arc)
        return [(stage, len(blob)) for stage, blob, _pairs in programs]

    def test_databases_on_8_byte_boundaries(self):
        data = blob_with(0x400, [(0x10, VS_WORD), (0x108, PS_WORD | MRT), (0x204, VS_WORD)])
        self.assertEqual(self.scan('nushdb', data), [(0, 0xF8), (1, 0x2F8)])   # (not the one 4 bytes off)

    def test_a_picture_that_begins_like_a_program(self):
        data = blob_with(0x800, [(0x130, VS_WORD)]) + blob_with(0x800, [(0x130, PS_WORD)], code=b'')
        self.assertEqual(self.scan('arc', data), [(0, len(data) - 0x130)])

    def test_effects_on_256_byte_boundaries_and_0x30(self):
        data = blob_with(0x400, [(0x30, VS_WORD), (0x130, PS_WORD | KILLS), (0x140, PS_WORD)])
        self.assertEqual(self.scan('eff', data), [(0, 0x100), (1, 0x2D0)])

    def test_every_header_word_is_looked_at(self):
        for word in range(1 << 16):
            word |= 3 << 17
            if shader_aot.is_header(word):
                self.assertTrue(shader_aot.HEADER_START.match(word.to_bytes(4, 'little')), hex(word))

    def test_programs_in_the_executables(self):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            modules = Path(d) / 'dump' / 'modules'
            modules.mkdir(parents=True)
            (modules / 'main.reloc.bin').write_bytes(blob_with(0x300, [(0x50, VS_WORD), (0x130, PS_WORD | MRT | KILLS), (0x208, VS_WORD)]))
            paths = shader_aot.module_images(d)
            self.assertEqual([Path(p).name for p in paths], ['main.reloc.bin'])
            arc = types.SimpleNamespace(read=lambda off, n: b'')
            with mock.patch.object(shader_aot, 'containers', lambda a: []):
                programs, _ = shader_aot.find_programs(arc, modules=paths)
        self.assertEqual([(stage, len(blob), sorted(pairs)) for stage, blob, pairs in programs], [(0, 0xE0, []), (1, 0x1D0, [0])])


class WarmShadersTests(unittest.TestCase):
    """Prepare Shaders' last step on Linux draws the cache through DXVK (build-linux/ssbu). On Windows
    the game draws it for AMD's driver itself, when it closes."""

    def warm(self, exists=True, rewarm=False, code=0):
        proc = mock.Mock()
        proc.stdout = iter(["[warm] drawing\n", "a line the console does not need\n"])
        proc.wait.return_value = code
        popen = mock.Mock(return_value=proc)
        with mock.patch.object(shader_aot, 'LINUX', True), \
             mock.patch.object(shader_aot.os.path, 'isfile', return_value=exists), \
             mock.patch.object(shader_aot, '_POPEN_PRIORITY', {}), \
             mock.patch.object(shader_aot.subprocess, 'Popen', popen), \
             mock.patch('builtins.print') as printed:
            ok = shader_aot.warm_shaders('/a/cache', rewarm)
        return ok, popen, printed

    def printed(self, printed):
        return ' '.join(str(call.args[0]) for call in printed.call_args_list)

    def test_linux_uses_the_linux_program(self):
        ok, popen, printed = self.warm()
        self.assertTrue(ok)
        self.assertEqual(popen.call_args.args[0],
                         [os.path.join(str(ROOT), 'build-linux', 'ssbu'), '--warm-shaders', '/a/cache'])
        self.assertIn('DXVK/Vulkan', self.printed(printed))

    def test_rewarm_is_passed_to_the_pass(self):
        _ok, popen, _printed = self.warm(rewarm=True)
        self.assertEqual(popen.call_args.args[0][-1], 'rewarm')

    def test_a_missing_program_is_reported_not_started(self):
        ok, popen, printed = self.warm(exists=False)
        self.assertFalse(ok)
        popen.assert_not_called()
        self.assertIn('skipped', self.printed(printed))

    def test_a_failed_pass_keeps_the_cache(self):
        ok, _popen, printed = self.warm(code=1)
        self.assertFalse(ok)
        self.assertIn('not warmed', self.printed(printed))

    def test_a_stopped_pass_is_not_a_failed_one(self):
        self.assertIsNone(self.warm(code=shader_aot.WARM_CUT_SHORT)[0])

    def test_the_state_the_launcher_reads(self):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            def run(result):
                seen = []

                def warm(cache, _rewarm):
                    seen.append(shader_aot.warm_state(cache)[0])   # (what a kill would leave)
                    return result
                with mock.patch.object(shader_aot, 'warm_shaders', warm):
                    shader_aot.warm_pass(d, False)
                self.assertEqual(seen, ['pending'])
                return shader_aot.warm_state(d)
            self.assertEqual(shader_aot.warm_state(d), ('', 0))
            self.assertEqual(run(None), ('pending', 0))
            self.assertEqual(run(False), ('pending', 1))
            self.assertEqual(run(None), ('pending', 1))
            self.assertEqual(run(False), ('pending', 2))
            self.assertEqual(run(False), ('failed', 0))      # (no more by itself)
            self.assertEqual(run(True), ('done', 0))

    def test_warm_only_compiles_nothing(self):
        import tempfile
        with tempfile.TemporaryDirectory() as d, mock.patch.object(shader_aot, 'ROOT', d), \
             mock.patch.object(shader_aot, 'dxvk_draws', return_value=True), mock.patch.object(shader_aot, 'LINUX', False), \
             mock.patch.object(shader_aot, 'MACOS', False), mock.patch.object(shader_aot, 'share_on', return_value=False), \
             mock.patch.object(shader_aot, 'apply_priority', return_value={}), \
             mock.patch.object(shader_aot, 'prepare', side_effect=AssertionError('compiled')), \
             mock.patch.object(shader_aot, 'warm_pass', return_value=True) as warm, \
             mock.patch.object(sys, 'argv', ['shader_aot.py', '--warm-only']):
            self.assertEqual(shader_aot.main(), 0)
            self.assertEqual(warm.call_args.args, (os.path.join(d, 'dump', 'shadercache'), False))


class RomfsImageReadErrorTests(unittest.TestCase):
    def test_the_error_names_its_file(self):
        import nca
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            src = Path(d) / 'base.bin'
            src.write_bytes(bytes(64))
            layers = Path(d) / 'layers.bin'
            nca.write_layers(str(layers), 64, [(0, 0, 0)])
            cfg = Path(d) / 'romfs.cfg'
            cfg.write_text(f'layered\n{layers}\n{src}\n')
            image = nca.RomfsImage(str(cfg))
            self.assertEqual(image.read(8, 8), bytes(8))
            broken = mock.Mock()
            broken.read.side_effect = OSError(5, 'Input/output error')
            real, image.sources[0] = image.sources[0], broken
            with self.assertRaises(OSError) as caught:
                image.read(8, 8)
            self.assertEqual((caught.exception.errno, caught.exception.filename), (5, str(src)))
            real.close()


class DriverWarmTests(unittest.TestCase):
    """After Prepare Shaders, the game exe's --warm-shaders pass starts in the background (AMD's driver compiles at a
    shader's first draw): with the cache, "auto" for the card, at idle priority, in the repository."""

    def test_starts_the_game_exe_with_auto(self):
        with mock.patch.object(shader_aot, 'HOST_LINUX', False), mock.patch.object(shader_aot.os.path, 'exists', lambda p: True), \
                mock.patch.dict(shader_aot.os.environ, {}, clear=False), mock.patch.object(shader_aot.subprocess, 'Popen') as popen:
            shader_aot.os.environ.pop('SSBU_SHADER_WARM', None)
            p = shader_aot.start_driver_warm('C:/tree/dump/shadercache', game='C:/repo/build/ssbu.exe')
        self.assertIs(p, popen.return_value)
        args, kw = popen.call_args
        self.assertEqual(args[0], ['C:/repo/build/ssbu.exe', '--warm-shaders', 'C:/tree/dump/shadercache', 'auto'])
        self.assertEqual(kw['cwd'], shader_aot.ROOT)

    def test_nothing_without_the_exe_on_linux_or_when_turned_off(self):
        with mock.patch.object(shader_aot.subprocess, 'Popen') as popen:
            with mock.patch.object(shader_aot, 'HOST_LINUX', True):
                self.assertIsNone(shader_aot.start_driver_warm('c'))
            with mock.patch.object(shader_aot, 'HOST_LINUX', False), mock.patch.object(shader_aot.os.path, 'exists', lambda p: False):
                self.assertIsNone(shader_aot.start_driver_warm('c'))
            with mock.patch.object(shader_aot, 'HOST_LINUX', False), mock.patch.dict(shader_aot.os.environ, {'SSBU_SHADER_WARM': '0'}):
                self.assertIsNone(shader_aot.start_driver_warm('c', game='x'))
        popen.assert_not_called()


if __name__ == '__main__':
    unittest.main()
