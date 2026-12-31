"""runtime/gpu_vk_leftovers.h: the half-written pipeline cache files of games cut short go, and nothing else in the shader
cache does. Made-up files in a folder of its own, no game files."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
if os.name == 'nt':
    import cc

SOURCE = r'''
#include "gpu_vk_leftovers.h"
int main(int argc, char **argv) {
    unsigned long long bytes;
    int n = leftovers_remove(argv[1], &bytes);
    printf("%d %llu\n", n, bytes);
    return argc != 2;
}
'''
STAY_OLD = ['vulkan_1002_73bf.pipelines', 'vulkan_1002_73bf.warm', 'vulkan_1002_73bf.pipelines.tmp', 'vulkan_1002_73bf.pipelines.12a.tmp',
            'vulkan_1002_73bf.pipelines.12.tmp.bak', 'vulkan_1002_73bfx.pipelines.12.tmp', 'vulkan_1002.pipelines.12.tmp',
            'vulkan_1002_73bf.pipelines.12345678901.tmp', 'vulkan_mine.pipelines.12.tmp', 'complete.txt', 'g1_vs_0_0_0.spv.vk12.tmp']


def ended():
    """The number of a process that has ended."""
    p = subprocess.Popen([sys.executable, '-c', ''])
    p.wait()
    return p.pid


@unittest.skipUnless(os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) if os.name == 'nt' else False, 'needs the Windows compiler')
class Leftovers(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        d = temp.name
        src, cls.exe = Path(d, 't.c'), Path(d, 't.exe')
        src.write_text(SOURCE)
        made = subprocess.run([cc.CLANG, '/nologo', '/W3', '/WX', *cc.LINK_FLAGS, '/I' + str(ROOT / 'runtime'), str(src), '/Fo' + d + os.sep,
                               '/Fe' + str(cls.exe), '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
        assert made.returncode == 0, made.stdout + made.stderr

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.cache = Path(temp.name)

    def file(self, name, age=3600):
        p = self.cache / name
        p.write_bytes(b'x' * 100)
        os.utime(p, (time.time() - age,) * 2)
        return name

    def clean(self):
        out = subprocess.run([str(self.exe), str(self.cache)], capture_output=True, text=True)
        self.assertEqual(out.returncode, 0)
        return [int(n) for n in out.stdout.split()]

    def names(self):
        return {p.name for p in self.cache.iterdir()}

    def test_only_old_half_written_files_go(self):
        self.file(f'vulkan_1002_73bf.pipelines.{ended()}.tmp')
        self.file(f'vulkan_10de_2204.pipelines.{ended()}.tmp')           # (another card's)
        stay = {self.file(n) for n in STAY_OLD}
        stay.add(self.file(f'vulkan_1002_73bf.pipelines.{ended()}.tmp', age=60))      # (cut short just now: a later start)
        stay.add(self.file(f'vulkan_1002_73bf.pipelines.{ended()}.tmp', age=-86400))  # (the clock was put back)
        folder = self.cache / f'vulkan_1002_73bf.pipelines.{ended()}.tmp'
        folder.mkdir()
        os.utime(folder, (time.time() - 3600,) * 2)
        self.assertEqual(self.clean(), [2, 200])
        self.assertEqual(self.names(), stay | {folder.name})
        self.assertEqual(self.clean(), [0, 0])

    def test_a_running_process_s_file_stays(self):
        # (a second game, or the launcher's pass: however old its file, open or just closed, until it has ended)
        for held in (True, False):
            with self.subTest(open=held):
                p = subprocess.Popen([sys.executable, '-c', """if 1:
                    import os, sys, time
                    name = os.path.join(sys.argv[1], f'vulkan_1002_73bf.pipelines.{os.getpid()}.tmp')
                    f = open(name, 'wb')
                    f.write(b'x' * 100)
                    f.flush()
                    if sys.argv[2] == 'False':
                        f.close()
                    os.utime(name, (time.time() - 86400,) * 2)
                    print(os.path.basename(name), flush=True)
                    sys.stdin.read()"""
                                      , str(self.cache), str(held)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
                try:
                    name = p.stdout.readline().strip()
                    self.assertEqual(self.clean(), [0, 0])
                    self.assertEqual(self.names(), {name})
                finally:
                    p.kill()                                               # (closed by force: its file is left)
                    p.communicate()
                os.utime(self.cache / name, (time.time() - 86400,) * 2)
                self.assertEqual(self.clean(), [1, 100])
                self.assertEqual(self.names(), set())

    def test_the_name_is_the_one_the_save_writes(self):
        text = (ROOT / 'runtime' / 'gpu_vk.c').read_text(encoding='utf-8')
        self.assertIn('"%s/vulkan_%04x_%04x.pipelines", cache_dir()', text)
        self.assertIn('snprintf(tmp, sizeof tmp, "%s.%lu.tmp", pipeline_cache_path, GetCurrentProcessId());', text)


if __name__ == '__main__':
    unittest.main()
