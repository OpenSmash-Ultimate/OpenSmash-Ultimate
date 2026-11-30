"""runtime/net_latency.h (the latency limit, "Max ping"): its file's line, the settings menu's steps, the JOIN's block
and the notices. The header alone, in a small C program, built as the other C tests are (tools/cc.py)."""
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

RUNTIME = Path(__file__).resolve().parent.parent / 'runtime'
sys.path.insert(0, str(RUNTIME.parent / 'tools'))
import cc  # noqa: E402
PROGRAM = r'''
#define _CRT_SECURE_NO_WARNINGS
#include "net_latency.h"
static void show(const char *line) {
    char out[64];
    unsigned char b[NET_LATENCY_BLOCK];
    NetLatency l = net_latency_parse(line);
    net_latency_format(l, out, sizeof out);
    printf("%s|%s|", line, out);
    int n = net_latency_block(l, b);
    for (int i = 0; i < n; i++) printf("%02x", b[i]);
    printf("\n");
}
int main(void) {
    const char *lines[] = {"off", "", "junk", "60 strict", "60 flexible", "5 strict", "999 flexible 1 1", "300", "60 strict 10 90"};
    for (int i = 0; i < 9; i++) show(lines[i]);
    NetLatency l = net_latency_parse("off");
    l = net_latency_cycle(l, 1);  printf("up %d %d\n", l.mode, l.ms);
    l = net_latency_cycle(l, -1); printf("down %d\n", l.mode);
    l = net_latency_cycle(l, -1); printf("round %d %d\n", l.mode, l.ms);
    l = net_latency_cycle(l, 1);  printf("past %d\n", l.mode);
    char note[80];
    net_latency_note(60, NET_LATENCY_NOBODY, note, sizeof note);  printf("%s\n", note);
    net_latency_note(90, NET_LATENCY_WIDENED, note, sizeof note); printf("%s\n", note);
    net_latency_note(0, NET_LATENCY_WIDENED, note, sizeof note);  printf("%s\n", note);
    net_latency_note(0, 9, note, sizeof note);                    printf("[%s]\n", note);
    return 0;
}
'''
EXPECTED = [
    'off|off|',
    '|off|',
    'junk|off|',
    '60 strict|60 strict|4c4c00080100003c001e003c',
    '60 flexible|60 flexible 30 60|4c4c00080200003c001e003c',
    '5 strict|20 strict|4c4c000801000014001e003c',
    '999 flexible 1 1|200 flexible 5 15|4c4c0008020000c80005000f',
    '300|200 flexible 30 60|4c4c0008020000c8001e003c',
    '60 strict 10 90|60 strict 10 90|4c4c00080100003c000a005a',
    'up 2 20', 'down 0', 'round 2 200', 'past 0',
    'No opponent within 60 ms yet', 'Now searching up to 90 ms', 'Now searching at any ping', '[]',
]


class LatencyLimit(unittest.TestCase):
    def test_header(self):
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d) / 't.c', Path(d) / ('t.exe' if os.name == 'nt' else 't')
            src.write_text(PROGRAM)
            if os.name == 'nt':
                cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, *cc.CFLAGS, str(src), '/Fe' + str(exe), '/Fo' + str(src) + '.obj',
                       '/link', *cc.LINK_OPTIONS]
            else:
                cmd = ['clang', '-w', '-I', str(RUNTIME), str(src), '-o', str(exe)]
            r = subprocess.run(cmd, cwd=d, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            out = subprocess.run([str(exe)], check=True, capture_output=True, text=True).stdout
        self.assertEqual(out.splitlines(), EXPECTED)


if __name__ == '__main__':
    unittest.main()
