"""runtime/gpu_h264.c, h264_open_ahead: Windows' H.264 decoder opened and closed again on a thread of its own while the game
starts (the first opening in a process is slow). With a plain grey picture written here (no game files):

- after it, and with it still at work, a movie's decoder opens and gives the picture;
- SSBU_H264_AHEAD=0: not opened ahead, the picture comes all the same;
- a decoder that cannot be opened ahead: one line in the log, nothing else."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_rb_shadow_drop import HAVE  # noqa: E402

if HAVE:
    import cc  # noqa: E402

PROGRAM = r'''
#define COBJMACROS
#include "gpu_h264.c"
static uint32_t grey(uint8_t *out, uint32_t cap) {   /* a 1280x720 IDR picture, every macroblock Intra 16x16 (DC) with nothing left over */
    uint8_t s[H264_SETUP_SIZE] = {0};
    s[0x60] = 1; s[0x64] = 80; s[0x68] = 45; s[0x78] = 3;
    uint64_t f = 1 << 1 | 1 << 4 | 1 << 12;
    memcpy(s + 0xB0, &f, 8);
    memset(s + 0x1C0, 16, 0x2A0 - 0x1C0);
    uint32_t n = h264_write_headers(s, out, cap, NULL);
    Bits b = {out + n, cap - n, 0, 0, 0, 0, 0};
    start(&b, 0x65);
    put_ue(&b, 0); put_ue(&b, 7); put_ue(&b, 0); put_bits(&b, 4, 0); put_ue(&b, 0); put_bits(&b, 4, 0); put_bits(&b, 2, 0); put_se(&b, 0);
    for (int i = 0; i < 80 * 45; i++) { put_ue(&b, 3); put_ue(&b, 0); put_se(&b, 0); put_bits(&b, 1, 1); }
    trailing(&b);
    return n && !b.over ? n + b.n : 0;
}
static void got(void *user, uint64_t tag, uint32_t w, uint32_t h, const uint8_t *y, const uint8_t *uv, uint32_t pitch) {
    (void)user;
    uint32_t bad = 0;
    for (uint32_t r = 0; r < 720; r++) for (uint32_t x = 0; x < 1280; x++) bad += y[r * pitch + x] != 128 || uv[r / 2 * pitch + x] != 128;
    printf("picture %u of %ux%u, %u wrong\n", (unsigned)tag, w, h, bad);
}
static DWORD WINAPI movie(void *arg) {
    static uint8_t unit[65536];
    uint32_t n = grey(unit, sizeof unit);
    (void)arg;
    printf("decoded %d\n", h264_decode(unit, n, 7, got, NULL));
    return 0;
}
int main(int n, char **v) {
    (void)n;
    setvbuf(stdout, NULL, _IONBF, 0);
    h264_open_ahead();
    Sleep(atoi(v[1]));
    HANDLE t = CreateThread(NULL, 0, movie, NULL, 0, NULL);
    WaitForSingleObject(t, INFINITE);
    Sleep(atoi(v[2]));
    return 0;
}
'''


@unittest.skipUnless(HAVE and sys.platform == 'win32', 'Windows with the compiler')
class OpenedAhead(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.TemporaryDirectory()
        cls.exe = cls.build('ahead', PROGRAM)

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    @classmethod
    def build(cls, name, text):
        source, exe = Path(cls.folder.name, name + '.c'), Path(cls.folder.name, name + '.exe')
        source.write_text(text, encoding='utf-8')
        r = subprocess.run([cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, '/I' + str(ROOT / 'runtime'), str(source), '/Fe' + str(exe), '/Fo' + str(exe) + '.obj',
                            '/link', *cc.LINK_OPTIONS, 'ole32.lib'], capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)
        return exe

    def play(self, exe, before, after, **env):
        r = subprocess.run([str(exe), str(before), str(after)], capture_output=True, text=True, timeout=60, env={**os.environ, **env})
        self.assertEqual(r.returncode, 0, r.stderr)
        if 'Media Foundation is not there' in r.stderr:
            self.skipTest("this Windows has no Media Foundation")
        self.assertRegex(r.stdout, r'picture 7 of 1280x7\d\d, 0 wrong')
        self.assertIn('decoded 1', r.stdout)
        return r.stderr

    def test_done_before_the_movie(self):
        self.assertIn('opened ahead in', self.play(self.exe, 4000, 0))

    def test_still_at_work(self):
        for before in (0, 5, 20):
            self.assertIn('opened ahead in', self.play(self.exe, before, 4000))

    def test_off(self):
        self.assertNotIn('ahead', self.play(self.exe, 500, 0, SSBU_H264_AHEAD='0'))

    def test_cannot_be_opened(self):   # (the decoder's id a wrong one, until the movie asks)
        text = PROGRAM.replace('#include "gpu_h264.c"', '#include <windows.h>\n#include <objbase.h>\n'
                               'static HRESULT once_refused(REFCLSID a, void *b, DWORD c, REFIID d, void **e);\n'
                               '#define CoCreateInstance once_refused\n#include "gpu_h264.c"')
        text += '\n#undef CoCreateInstance\n' \
                'static HRESULT once_refused(REFCLSID a, void *b, DWORD c, REFIID d, void **e) {\n' \
                '    static LONG n;\n    return InterlockedIncrement(&n) == 1 ? E_FAIL : CoCreateInstance(a, b, c, d, e);\n}\n'
        said = self.play(self.build('refused', text), 1500, 0)
        self.assertIn('not opened ahead: Windows\' H.264 decoder would not start', said)
        self.assertIn('decoded by Windows', said)


if __name__ == '__main__':
    unittest.main()
