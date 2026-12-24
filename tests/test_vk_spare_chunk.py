"""The Vulkan renderer's chunks of graphics memory (runtime/gpu_vk.c): the empty one kept ready for a match's frames."""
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
#include <string.h>
#include <stdint.h>
typedef unsigned char u8; typedef unsigned int u32; typedef unsigned long long u64;
typedef uint64_t VkDeviceSize; typedef uint32_t VkMemoryPropertyFlags; typedef int VkResult; typedef u64 VkDeviceMemory;
#ifndef _WIN32
typedef long LONG; typedef unsigned DWORD; typedef void *HANDLE;
#define WINAPI
#else
#define WINAPI __stdcall
typedef long LONG; typedef unsigned long DWORD; typedef void *HANDLE;
#endif
#define VK_SUCCESS 0
#define VK_NULL_HANDLE 0
#define VK_WHOLE_SIZE (~0ull)
#define VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO 5
#define VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT 1
#define VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT 2
#define VK_MEMORY_PROPERTY_HOST_COHERENT_BIT 4
typedef struct { int sType; const void *pNext; VkDeviceSize allocationSize; uint32_t memoryTypeIndex; } VkMemoryAllocateInfo;
typedef struct { VkDeviceSize size, alignment; uint32_t memoryTypeBits; } VkMemoryRequirements;
static struct { struct { VkMemoryPropertyFlags propertyFlags; } memoryTypes[2]; } memory_props = {{{1}, {6}}};   /* 0: the card's, 1: the CPU's */
static int device, asked, on_thread, refuse, live;
static int memory_type(uint32_t bits, VkMemoryPropertyFlags want) {
    for (int i = 0; i < 2; i++) if ((memory_props.memoryTypes[i].propertyFlags & want) == want) return i;
    return -1;
}
static VkResult vkAllocateMemory(int d, const VkMemoryAllocateInfo *i, void *a, VkDeviceMemory *m) {
    static u64 n;
    asked++;
    if (refuse) return -1;
    live++; *m = ++n;
    return 0;
}
static void vkFreeMemory(int d, VkDeviceMemory m, void *a) { live--; }
static u8 host_bytes[16];
static VkResult vkMapMemory(int d, VkDeviceMemory m, VkDeviceSize o, VkDeviceSize s, int f, void **p) { *p = host_bytes; return 0; }
#define InterlockedExchange(p, v) (*(p) = (v))
static HANDLE CreateThread(void *a, int b, DWORD (WINAPI *run)(void *), void *arg, int c, void *d) { on_thread++; run(arg); return &device; }
#define CloseHandle(h) ((void)(h))
'''

CASES = r'''
static void frame(void) { chunks_give_back(); chunk_spare(); }   /* a frame's end while a match loads */
static int empty_ones(u32 type) { int n = 0; for (u32 i = 0; i < nchunks; i++) n += chunks[i].type == type && chunk_empty(&chunks[i]); return n; }
#define CHECK(c) do { if (!(c)) { printf("line %d: %s\n", __LINE__, #c); return 1; } } while (0)
int main(int argc, char **argv) {
    VkMemoryRequirements small = {1 << 20, 256, 3}, full = {CHUNK_SIZE / 4, 256, 3};
    Alloc a, b, c[8];
    int off = argc > 1 && argv[1][0] == '0', none = argc > 1 && argv[1][0] == 'n';
    CHECK(dev_alloc_in(&small, &a, 0) && dev_alloc_in(&small, &b, 1) && nchunks == 2);
    if (none) {   /* the driver has no more: asked for once, not again */
        refuse = 1;
        for (int i = 0; i < 50; i++) frame();
        CHECK(asked == 3 && on_thread == 1 && nchunks == 2);
        return 0;
    }
    for (int i = 0; i < 50; i++) frame();
    CHECK(on_thread == !off && empty_ones(0) == !off);
    if (off) return 0;
    /* an empty chunk of the other kind beside it: that one goes back, and nothing is asked for again */
    dev_free(&b);
    int was = asked;
    for (int i = 0; i < 50; i++) frame();
    CHECK(asked == was && empty_ones(0) == 1 && empty_ones(1) == 0 && live == 2);
    /* a fight's images fill the spare one: the drawing thread asks the driver for none, a new one comes at the frame's end */
    for (int i = 0; i < 8; i++) {
        int before = asked;
        CHECK(dev_alloc_in(&full, &c[i], 0) && asked == before);
        chunk_spare(); chunk_spare();
    }
    CHECK(empty_ones(0) == 1);
    /* all of them given back: one stays */
    for (int i = 0; i < 8; i++) dev_free(&c[i]);
    dev_free(&a);
    for (int i = 0; i < 50; i++) frame();
    CHECK(empty_ones(0) == 1 && live == 1);
    return 0;
}
'''


class SpareChunkTests(unittest.TestCase):
    def test_one_empty_chunk_is_kept_and_no_more(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('#define CHUNK_SIZE')
        end = source.index('\n}\n', source.index('static void chunks_give_back(void) {')) + 3
        with tempfile.TemporaryDirectory() as tmp:
            code, exe = pathlib.Path(tmp) / 'spare.c', pathlib.Path(tmp) / ('spare.exe' if os.name == 'nt' else 'spare')
            code.write_text(STUBS + source[start:end] + CASES, encoding='utf-8')
            if os.name == 'nt':
                command = [cc.CLANG, '/nologo', '/w', str(code), '/Fe' + str(exe), '/Fo' + str(exe) + '.obj']
            else:
                command = ['cc', '-w', '-o', str(exe), str(code)]
            built = subprocess.run(command, capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            for case in ('1', '0', 'n'):
                env = {k: v for k, v in os.environ.items() if k != 'SSBU_VK_SPARE'}
                if case == '0':
                    env['SSBU_VK_SPARE'] = '0'
                run = subprocess.run([str(exe), case], capture_output=True, text=True, env=env)
                self.assertEqual(run.returncode, 0, case + ': ' + run.stdout)


if __name__ == '__main__':
    unittest.main()
