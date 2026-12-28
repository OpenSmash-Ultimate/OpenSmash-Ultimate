"""The scroll bars' sound (runtime/hle_ui_sound.c): read out of dump/menu_skin.bin as it is in the game's files, and laid over what the device plays."""
import math
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tests'))
sys.path.insert(0, str(ROOT / 'tools'))
from test_select_screens import WINDOWS  # noqa: E402
import menu_skin  # noqa: E402

CLANG = shutil.which('clang')
# lines: "start", "moves", "play ms": what was added, its loudest and how often it crossed 0 (left), its loudest (right)
SIM = r'''
#include <stdio.h>
#define CreateThread(a, b, f, p, d, e) (f(p), (HANDLE)0)
#define InterlockedExchange(p, v) __sync_lock_test_and_set(p, v)
#define InterlockedIncrement(p) __sync_add_and_fetch(p, 1)
#define CloseHandle(h) ((void)(h))
#define SSBU_HAVE_OPUS
#include "hle_ui_sound.c"
static u64 now_ = 1000000000ull;
static int effects = 100;
u64 rt_now_ns(void) { return now_; }
int game_audio_get(int w) { return effects; }
int audio_master_volume(void) { return 100; }
static int opus_rate, opus_ch;
OpusDecoder *opus_decoder_create(int rate, int ch, int *e) { opus_rate = rate; opus_ch = ch; return (OpusDecoder *)&opus_rate; }
void opus_decoder_destroy(OpusDecoder *o) {}
int opus_decode(OpusDecoder *o, const unsigned char *d, int len, short *pcm, int n, int fec) {   /* (a packet's first byte: how loud its 960) */
    if (len != 3 || n < 960) return -1;
    for (int i = 0; i < 960 * opus_ch; i++) pcm[i] = (short)(d[0] * 100);
    return 960;
}
int main(void) {
    static short out[48000 * 2];
    char line[80];
    int ms;
    ui_scroll_ready();
    while (fgets(line, 80, stdin)) {
        if (!strncmp(line, "start", 5)) ui_scroll_start();
        else if (!strncmp(line, "moves", 5)) ui_scroll_moves(1);
        else if (!strncmp(line, "back", 4)) ui_scroll_moves(0);
        else if (sscanf(line, "effects %d", &effects) == 1) {}
        else if (sscanf(line, "play %d", &ms) == 1) {
            int l = 0, r = 0, z = 0;
            memset(out, 0, sizeof out);
            for (int i = 0; i < ms * 48; i += 480) { ui_sound_mix(out + 2 * i, 480); now_ += 10000000; }
            for (int i = 0; i < ms * 48; i++) {
                if (abs(out[2 * i]) > l) l = abs(out[2 * i]);
                if (abs(out[2 * i + 1]) > r) r = abs(out[2 * i + 1]);
                if (i && (out[2 * i] >= 0) != (out[2 * i - 2] >= 0)) z++;
            }
            printf("%d %d %d\n", l, z, r);
        }
    }
    return 0;
}
'''


def idsp(wave, rate, channels=1, loop=(0, 0)):
    """An IDSP of 16-bit samples, by the plainest coefficients (0, 0): each 4 bits times the frame's scale."""
    data = []
    for c in range(channels):
        d = b''
        for i in range(0, len(wave), 14):
            f = [v // (c + 1) for v in wave[i:i + 14]] + [0] * (14 - len(wave[i:i + 14]))
            e = next(e for e in range(13) if all(-8 <= round(v / 2 ** e) <= 7 for v in f))
            n = [round(v / 2 ** e) & 15 for v in f]
            d += bytes([e]) + bytes(n[k] << 4 | n[k + 1] for k in range(0, 14, 2))
        data.append(d)
    head = struct.pack('>4s11I', b'IDSP', 0, channels, rate, len(wave), *loop, 0, 0x40, 0x60, 0x40 + 0x60 * channels, len(data[0]))
    return head.ljust(0x40, b'\0') + bytes(0x60 * channels) + b''.join(data)


def opus(packets, rate=48000, channels=1, skip=120):
    n = 960 * len(packets) - skip
    body = b''.join(struct.pack('>2I', 3, 0) + bytes([p, 0, 0]) for p in packets)
    sdk = struct.pack('<2IBBHIIIIHH', 0x80000001, 0x18, 0, channels, 0, rate, 0x20, 0, 0, skip, 0) + struct.pack('<2I', 0x80000004, len(body)) + body
    return struct.pack('>4s8I', b'OPUS', 0, n, channels, rate, 0, 0, 0, 0x30).ljust(0x30, b'\0') + sdk


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class UiSound(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        d = Path(cls.dir.name)
        (d / 'windows.h').write_text(WINDOWS)
        (d / 'sim.c').write_text(SIM)
        (d / 'dump').mkdir()
        for checks in (['-fsanitize=address,undefined', '-fno-sanitize-recover=all'], []):   # (where the sanitizers are installed)
            r = subprocess.run([CLANG, '-O1', '-w', *checks, '-D_GNU_SOURCE', '-I', str(d), '-I', str(ROOT / 'runtime'), str(d / 'sim.c'), '-lm', '-o', str(d / 'sim')],
                               capture_output=True, text=True)
            if not r.returncode:
                break
        if r.returncode:
            raise AssertionError(r.stderr[-1500:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def play(self, start, loop, *lines, up=None):
        d = Path(self.dir.name)
        out = d / 'dump' / 'menu_skin.bin'
        if start or loop or up:
            menu_skin.write([('game', 1, 1, 1, b'x')] + [(n, 3, 0, 0, b) for n, b in (('scroll_start', start), ('scroll_grow', loop), ('scroll_shrink', up)) if b], str(out))
        elif out.exists():
            out.unlink()
        r = subprocess.run([str(d / 'sim')], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=30, cwd=d)
        self.assertEqual(r.returncode, 0, r.stderr[-1500:])
        self.said = r.stderr
        return [tuple(map(int, l.split())) for l in r.stdout.split('\n') if l]

    def test_while_it_moves_and_no_longer(self):
        wave = [round(8000 * math.sin(2 * math.pi * 500 * i / 32000)) for i in range(16000)]   # (500 a second, half a second)
        out = self.play(None, idsp(wave, 32000), 'play 100', 'moves', 'play 80', 'moves', 'play 80', 'play 300', 'play 100', 'moves', 'effects 0', 'play 50')
        self.assertEqual(out[0], (0, 0, 0))
        self.assertTrue(5200 < out[1][0] < 6000 and 78 <= out[2][1] <= 82, out)   # (0.7 of it, at its own pitch, both sides)
        self.assertEqual(out[2][0], out[2][2])
        self.assertTrue(out[3][0] > 1000)      # (out over a moment)
        self.assertEqual(out[4], (0, 0, 0))    # (still: nothing)
        self.assertEqual(out[5][0], 0)         # (the game's sound effects at 0)

    def test_goes_round_and_two_sides(self):
        wave = [round(8000 * math.sin(2 * math.pi * 480 * i / 48000)) for i in range(9600)]
        out = self.play(None, idsp(wave, 48000, 2, (2400, 9600)), *['moves', 'play 80'] * 9)
        for l, z, r in out[1:]:
            self.assertTrue(5200 < l < 6000 and abs(l - 2 * r) < 400 and 74 <= z <= 79, out)

    def test_the_start_once(self):
        out = self.play(opus([20, 20, 40]), None, 'play 20', 'start', 'play 30', 'play 60', 'play 100')
        self.assertEqual([o[0] for o in out], [0, 1400, 2800, 0])
        self.assertIn('OPUS', self.said)

    def test_down_and_up(self):
        """one while it goes down, another while it goes up, each from its beginning, beside the start as loud as the editor has them"""
        tone = lambda hz, n=32000, loud=8000: [round(loud * math.sin(2 * math.pi * hz * i / 32000)) for i in range(n)]
        rise = tone(200, 3200) + tone(1000, 12800)   # (a tenth of a second low, then high: a rise that is in the sound)
        o = self.play(idsp(tone(500, 1600), 32000), idsp(rise, 32000, 1, (3200, 16000)), 'moves', 'play 80', 'moves', 'play 80', 'back', 'play 80', 'back', 'play 80', 'moves', 'play 80',
                      'play 300', 'moves', 'play 80', up=idsp(tone(400), 32000))
        zeros = [x[1] for x in o]
        self.assertTrue(28 <= zeros[0] <= 40 and zeros[1] > 100, o)       # (low, then high)
        self.assertTrue(55 <= zeros[3] <= 70, o)                          # (the other one, and it alone)
        self.assertTrue(28 <= zeros[4] <= 60 and 28 <= zeros[6] <= 40, o)  # (from the beginning again: the way changed; it stood still)
        self.assertTrue(1500 < o[1][0] < 1950 and 1900 < o[3][0] < 2450, o)
        self.assertEqual(self.said.count('read (its start'), 1)

    def test_the_names_are_the_games(self):
        """(their hash40s, as main+0x246d3a8, +0x246d7c4 and +0x246db24 have them)"""
        self.assertEqual({k: len(n) << 32 | zlib.crc32(n.encode()) for k, n in menu_skin.TONES.items()},
                         {'scroll_start': 0x1be63c2ed4, 'scroll_grow': 0x2fd2ec64d3, 'scroll_shrink': 0x311827a5ba})

    def test_none_and_broken(self):
        self.assertEqual(self.play(None, None, 'start', 'moves', 'play 50'), [(0, 0, 0)])
        self.assertIn('not there', self.said)
        good = idsp([100] * 1000, 32000, 2)
        for cut in (17, 0x41, 0x90, 0x101, len(good) - 100):
            self.play(good[:cut], opus([1, 2])[:min(cut, 70)], 'start', 'moves', 'play 50')
        for at in range(8, 0x30, 4):
            self.play(good[:at] + b'\xff\xff\xff\xf0' + good[at + 4:], opus([1, 2])[:at] + b'\xff\xff\xff\xf0' + opus([1, 2])[at + 4:], 'start', 'moves', 'play 50')


if __name__ == '__main__':
    unittest.main()
