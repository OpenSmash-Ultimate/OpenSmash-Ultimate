"""The sound over a rollback (runtime/ipc_audio.c: append, feed, audio_rb_save, audio_rb_load), compiled into a small
program with a made-up mixer and output device on a clock of its own (Windows: the file's Windows half).

Each sample says where it belongs (left: its place in the mixer's own time) and which run mixed it (right). Whatever
the rollbacks do, the places the device plays must follow one another: none twice, none missing. And the queue must
last while the frames run again: before 0.6.4 (SSBU_RB_AUDIO_SPLICE=1) every deep rollback emptied it."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc

MAIN = r'''
#include "ipc_audio.c"
#define BUFFER 512        /* frames in one of the game's buffers (10.67 ms), five of them */
static u64 pcm[8][BUFFER * FRAME / 8], desc[8][5];
static u64 place;         /* the mixer's own time, in frames (guest state: a load puts it back) */
static int run_no, out_of, broken, silent_ms, mixed_late;
static u32 expect;
static void mix_one(u64 tag) {
    i16 *s = (i16 *)pcm[tag];
    for (int i = 0; i < BUFFER; i++) { s[2 * i] = (i16)(1 + (place + i) % 30000); s[2 * i + 1] = (i16)(1 + run_no); }
    place += BUFFER;
    desc[tag][1] = (u64)(uintptr_t)pcm[tag] - (u64)(uintptr_t)P(u8, 0);
    desc[tag][3] = BUFFER * FRAME;
    append((u64)(uintptr_t)desc[tag] - (u64)(uintptr_t)P(u8, 0), tag);
}
static int mixer(void) {      /* one buffer, if one came back */
    if (!audio.nreleased) return 0;
    u64 tag = audio.released[0];
    memmove(audio.released, audio.released + 1, --audio.nreleased * 8);
    mix_one(tag);
    return 1;
}
static void device(int frames) {
    static i16 out[2 * 4096];
    feed((u8 *)out, (u32)frames * FRAME);
    for (int i = 0; i < frames; i++) {
        if (!out[2 * i]) { out_of++; continue; }
        u32 at = (u32)out[2 * i] - 1;
        if (at != expect) broken++;
        expect = (at + 1) % 30000;
    }
}
/* usage: <frames back> <ms the frames run again take, the mixer held meanwhile for the first half> <device period, frames> */
int main(int argc, char **argv) {
    int depth = atoi(argv[1]), again = atoi(argv[2]), period = atoi(argv[3]);
    InitializeCriticalSection(&audio.lock);
    audio.lead = DEFAULT_LEAD_MS * (RATE / 1000) * FRAME;
    audio.dry = 1; audio.event = 1; audio.output = 1; audio.started = 1;
    played_event = CreateEventA(NULL, FALSE, FALSE, NULL);
    for (u64 t = 0; t < 5; t++) mix_one(t);
    void *saves[64] = {0};
    u64 places[64] = {0};
    double next_out = 0, next_mix = 0;
    int held_until = 0, rollbacks = 0, first_silence = 0;
    for (int ms = 0; ms < 20000; ms++) {
        int frame = ms * 60 / 1000;
        if (frame != (ms - 1) * 60 / 1000 && ms >= held_until) {
            int k = frame % 64;
            if (frame > 60 && frame % 20 == 0) {      /* a wrong guess, three times a second */
                int b = (frame - depth) % 64;
                if (saves[b]) { audio_rb_load(saves[b]); place = places[b]; run_no = (run_no + 1) % 1000; rollbacks++; held_until = ms + again / 2; }
            }
            free(saves[k]); saves[k] = audio_rb_save(); places[k] = place;
        }
        if (ms >= held_until && ms >= next_mix) if (mixer()) next_mix = ms + 1;   /* (1 ms to mix a buffer) */
        while (next_out <= ms) { device(period); next_out += period / 48.0; }
        if (ms == 500) { first_silence = out_of; audio.dry_count = 0; }
    }
    printf("%d %llu %d %d\n", rollbacks, (unsigned long long)audio.dry_count, (out_of - first_silence) / 48, broken);
    return 0;
}
/* what the file asks of the rest of the runtime, of no use here */
int rt_trace;
u64 rt_now_ns(void) { return 0; }
int swap_waiting(void) { return 0; }   /* (hle_swap.c) */
int swap_covered(void) { return 0; }
void rt_fatal(const char *fmt, ...) { puts(fmt); exit(1); }
u32 kernel_create_event(void) { return 1; }
void kernel_signal_event(u32 handle) {}
const char *display_ini_path(void) { return ""; }
int settings_ini_get(const char *path, const char *section, const char *key, char *out, int size) { return 0; }
u32 ipc_u32(Ipc *ipc, u32 offset) { return 0; }
u64 ipc_u64(Ipc *ipc, u32 offset) { return 0; }
void ipc_push(Ipc *ipc, const void *data, u32 size) {}
void ipc_copy_handle(Ipc *ipc, u32 handle) {}
void ipc_object(Ipc *ipc, IpcObject *object) {}
u64 ipc_out_buffer(Ipc *ipc, u32 index, u64 *size) { return 0; }
u64 ipc_in_buffer(Ipc *ipc, u32 index, u64 *size) { return 0; }
void ipc_wrote(Ipc *ipc, u32 index, u64 size) {}
void ipc_unknown(Ipc *ipc, IpcObject *self) {}
IpcObject *ipc_new_object(const char *name, void (*handle)(IpcObject *, Ipc *), void *state) { return NULL; }
'''


@unittest.skipUnless(os.name == 'nt', "the file's Windows half")
class AudioSplice(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        src, cls.exe = Path(cls.temp.name) / 'splice.c', Path(cls.temp.name) / 'splice.exe'
        src.write_text(MAIN, encoding='utf-8')
        r = subprocess.run([cc.CLANG, '/nologo', *cc.CFLAGS, str(src), '/Fo' + cls.temp.name + os.sep, '/Fe' + str(cls.exe),
                            '/link', *cc.LINK_OPTIONS, 'ole32.lib', 'winmm.lib', 'user32.lib'], capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def play(self, depth, again, period, splice=None):
        env = {k: v for k, v in os.environ.items() if not k.startswith('SSBU_')}
        env['SSBU_VOLUME'] = '100'
        if splice is not None:
            env['SSBU_RB_AUDIO_SPLICE'] = splice
        r = subprocess.run([str(self.exe), str(depth), str(again), str(period)], capture_output=True, text=True, timeout=60, env=env)
        self.assertEqual(r.returncode, 0, r.stderr)
        rollbacks, dry, silent_ms, broken = map(int, r.stdout.split())
        self.assertGreater(rollbacks, 40)
        return dry, silent_ms, broken

    def test_no_hole_and_no_repeat(self):
        for depth in (1, 2, 3, 4, 5, 8):
            for period in (256, 480):   # (SDL's, WASAPI's)
                with self.subTest(depth=depth, period=period):
                    self.assertEqual(self.play(depth, 30, period), (0, 0, 0))

    def test_as_before(self):
        dry, silent_ms, broken = self.play(5, 30, 480, '1')
        self.assertGreater(dry, 40)      # (a hole at every deep rollback: what this mends)
        self.assertEqual(broken, 0)


if __name__ == '__main__':
    unittest.main()
