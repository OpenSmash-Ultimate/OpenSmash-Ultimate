"""menu_sounds.py: the tracks it finds, how it decodes them and how loud, and what it says without the game. Sound
banks made up here, laid out as sound_convert.py describes the game's; no game files."""
from pathlib import Path
import contextlib
import io
import os
import struct
import sys
import tempfile
import unittest
import wave

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'ssbu-recomp' / 'fighter_sdk' / 'tools' / 'brawl'))
import menu_sounds  # noqa: E402
import sound_convert  # noqa: E402

COEFS = [2048, 0, 1024, 512] + [0] * 12


def track(channels=1, samples=100, rate=48000, seed=3):
    """an IDSP track of made-up data, and the samples sound_convert.py's own decoder gives for it"""
    nibbles = sound_convert.samples_to_nibbles(samples)
    made, pcm = [], []
    for c in range(channels):
        raw = bytearray((i * 37 + seed + c * 11) & 255 for i in range((nibbles + 1) // 2))
        for frame in range(0, len(raw), 8):
            raw[frame] = (frame // 8 & 1) << 4 | 6
        made.append((bytes(raw), COEFS, 5, -7))
        pcm.append(sound_convert.dsp_decode(bytes(raw), COEFS, 5, -7, samples))
    return sound_convert.write_idsp(rate, samples, made), pcm


def bank(tones):
    """a .nus3bank with plain tones [(name, decibels)]"""
    records = []
    for name, db in tones:
        text = name.encode() + b'\0'
        rec = struct.pack('<3I', 0, menu_sounds.PLAIN_TONE, 0) + bytes([len(text)]) + text
        rec += bytes(-len(rec) % 4) + struct.pack('<4If3I', 0, 0, 0, 0, db, 0, 0, 0)
        records.append(rec)
    at, table = 4 + 8 * len(records), struct.pack('<I', len(records))
    for rec in records:
        table += struct.pack('<II', at, len(rec))
        at += len(rec)
    sections = [(b'PROP', b'12345678'), (b'TONE', table + b''.join(records))]
    body = b'BANKTOC ' + struct.pack('<II', 4 + 8 * len(sections), len(sections))
    body += b''.join(tag + struct.pack('<I', len(d)) for tag, d in sections)
    body += b''.join(tag + struct.pack('<I', len(d)) + d for tag, d in sections)
    return b'NUS3' + struct.pack('<I', len(body)) + body


class Game:
    """arc.Arc's get over a few made-up files."""
    def __init__(self, audio, volumes=None):
        self.files = {menu_sounds.BANK + '.nus3audio': audio, menu_sounds.BANK + '.nus3bank': volumes}

    def get(self, path):
        return self.files.get(path)


class MenuSounds(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.out = os.path.join(self.dir.name, 'out')

    def read(self, name):
        with wave.open(os.path.join(self.out, name + '.wav')) as w:
            data = w.readframes(w.getnframes())
            return w.getnchannels(), w.getframerate(), list(struct.unpack(f'<{len(data) // 2}h', data))

    def test_decodes(self):
        for channels, samples in ((1, 1), (1, 14), (1, 1000), (2, 333)):
            data, pcm = track(channels, samples)
            self.assertEqual(menu_sounds.decode(data), (channels, 48000, pcm))

    def test_refuses_other_data(self):
        good = track()[0]
        for bad in (b'OPUS' + good[4:], good[:-40], good[:8] + struct.pack('>I', 9) + good[12:]):
            with self.assertRaises(ValueError):
                menu_sounds.decode(bad)

    def test_extract(self):
        one, pcm = track()
        two, both = track(2, 50, 44100)
        audio, _ = sound_convert.build_nus3audio([('se_one', one), ('se_two', two), ('se_odd', b'OPUS' * 20), ('se_empty', b'')])
        log = []
        game = Game(audio, bank([('se_one', -20.0), ('se_two', 0.0)]))
        names = ['se_one', 'se_two', 'se_odd', 'se_empty', 'se_nothing']
        self.assertEqual(menu_sounds.extract(game, names, self.out, log.append), 2)
        self.assertEqual(log, ['ok se_one', 'ok se_two', 'none se_odd', 'none se_empty', 'none se_nothing'])
        self.assertEqual(sorted(os.listdir(self.out)), ['se_one.wav', 'se_two.wav'])
        self.assertEqual(self.read('se_one'), (1, 48000, [round(v * .1) for v in pcm[0]]))
        self.assertEqual(self.read('se_two'), (2, 44100, [v for at in zip(*both) for v in at]))

    def test_louder_than_can_be_is_held(self):
        data, pcm = track()
        audio, _ = sound_convert.build_nus3audio([('se_one', data)])
        menu_sounds.extract(Game(audio, bank([('se_one', 90.0)])), ['se_one'], self.out, lambda _: None)
        top = max(abs(v) for v in pcm[0])
        self.assertEqual(self.read('se_one')[2], [round(v * (32767 / top)) for v in pcm[0]])   # (softer, not cut off)

    def test_without_the_game(self):
        with contextlib.redirect_stderr(io.StringIO()) as err:
            code = menu_sounds.main(['se_one', '--out', self.out, '--romfs-cfg', os.path.join(self.dir.name, 'romfs.cfg')])
        self.assertEqual((code, os.path.exists(self.out)), (2, False))
        self.assertIn('not set up', err.getvalue())
        with self.assertRaises(SystemExit):
            menu_sounds.main(['../se_one', '--out', self.out])

    def test_the_game_without_mods_is_read(self):
        self.assertTrue(menu_sounds.game_cfg(self.dir.name).endswith('romfs.cfg'))
        Path(self.dir.name, 'romfs_vanilla.cfg').write_text('')
        self.assertTrue(menu_sounds.game_cfg(self.dir.name).endswith('romfs_vanilla.cfg'))


if __name__ == '__main__':
    unittest.main()
