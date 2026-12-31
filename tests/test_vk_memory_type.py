"""The Vulkan renderer's choice of memory (runtime/gpu_vk.c, memory_type): never a card's small window where the system's memory will do."""
import os
import pathlib
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))
import cc

STUBS = r'''
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
typedef uint32_t VkMemoryPropertyFlags;
#define VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT 1
#define VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT 2
#define VK_MEMORY_PROPERTY_HOST_COHERENT_BIT 4
#define VK_MEMORY_PROPERTY_HOST_CACHED_BIT 8
#define VK_MEMORY_PROPERTY_PROTECTED_BIT 32
typedef struct { uint32_t memoryTypeCount; struct { VkMemoryPropertyFlags propertyFlags; uint32_t heapIndex; } memoryTypes[8]; struct { uint64_t size; } memoryHeaps[4]; } Props;
static Props memory_props;
'''

# heaps in MB; types as the drivers list them
CASES = r'''
#define MB (1ull << 20)
static const Props nvk = {3, {{1, 0}, {7, 1}, {14, 2}}, {{8188 * MB}, {256 * MB}, {24000 * MB}}},             /* RTX 4060, NVK, no Resizable BAR */
                   nvk_bar = {2, {{7, 0}, {14, 1}}, {{8188 * MB}, {24000 * MB}}},                             /* ... with it */
                   nvidia = {5, {{0, 1}, {1, 0}, {6, 1}, {14, 1}, {7, 2}}, {{4096 * MB}, {12000 * MB}, {246 * MB}}},   /* GTX 1050 Ti, NVIDIA's driver */
                   amd = {4, {{1, 0}, {6, 1}, {7, 0}, {14, 1}}, {{16368 * MB}, {16000 * MB}}},                /* RX 6800 XT */
                   apple = {2, {{1, 0}, {15, 0}}, {{10922 * MB}}},
                   window_only = {2, {{1, 0}, {7, 1}}, {{8188 * MB}, {256 * MB}}};
#define CHECK(p, want, expected) do { memory_props = p; int t = memory_type(~0u, want); if (t != (expected)) { printf("%s, %s: type %d, not %d\n", #p, #want, t, expected); bad = 1; } } while (0)
int main(void) {
    int bad = 0;
    enum { HOST = 6, CACHED = 14, LOCAL = 1, BOTH = 7 };
    CHECK(nvk, HOST, 2); CHECK(nvk, CACHED, 2); CHECK(nvk, LOCAL, 0); CHECK(nvk, BOTH, 1);
    CHECK(nvk_bar, HOST, 0); CHECK(nvk_bar, BOTH, 0);
    CHECK(nvidia, HOST, 2); CHECK(nvidia, CACHED, 3); CHECK(nvidia, LOCAL, 1); CHECK(nvidia, BOTH, 4);
    CHECK(amd, HOST, 1); CHECK(amd, CACHED, 3); CHECK(amd, LOCAL, 0); CHECK(amd, BOTH, 2);
    CHECK(apple, HOST, 1); CHECK(apple, CACHED, 1); CHECK(apple, LOCAL, 0);
    CHECK(window_only, HOST, 1);
    memory_props = nvk; if (!memory_window(1) || memory_window(0) || memory_window(2)) { printf("window\n"); bad = 1; }
    return bad;
}
'''


class MemoryTypeTests(unittest.TestCase):
    def test_the_types_of_each_card(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        code = source[source.index('#define MEMORY_TYPE_NEVER'):source.index('#define CHUNK_SIZE')]
        with tempfile.TemporaryDirectory() as tmp:
            path, exe = pathlib.Path(tmp) / 'memory.c', pathlib.Path(tmp) / ('memory.exe' if os.name == 'nt' else 'memory')
            path.write_text(STUBS + code + CASES, encoding='utf-8')
            if os.name == 'nt':
                command = [cc.CLANG, '/nologo', '/w', str(path), '/Fe' + str(exe), '/Fo' + str(exe) + '.obj']
            else:
                command = ['cc', '-w', '-o', str(exe), str(path)]
            built = subprocess.run(command, capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            env = {k: v for k, v in os.environ.items() if k != 'SSBU_VK_WINDOW'}
            ran = subprocess.run([str(exe)], env=env, capture_output=True, text=True, timeout=30)
            self.assertEqual(ran.returncode, 0, ran.stdout)


if __name__ == '__main__':
    unittest.main()
