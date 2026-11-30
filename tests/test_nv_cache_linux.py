"""#638 (Linux, NVIDIA): the driver's cache path is set before SDL makes the window (SDL loads libvulkan.so.1 then,
and the driver reads __GL_SHADER_DISK_CACHE_PATH as it loads), and a size is given when the player gave none (the
driver's default stopped a warm pass at about 1 GiB). Read from the sources: the Linux build runs in CI, not here."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parent.parent


def text(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


class EarlyPath(unittest.TestCase):
    def test_host_sets_it_before_the_window_off_windows_and_macos(self):
        src = text('host.c')
        call, window = src.index('gfx_nv_cache_early();'), src.index('    rt_window_init();')
        self.assertLess(call, window)
        block = src[src.rindex('#ifndef _WIN32', 0, call):window]
        self.assertIn('#ifndef __APPLE__', block)

    def test_the_early_call_is_linuxs_and_switchable(self):
        src = text('gpu_d3d11.c')
        start = src.index('void gfx_nv_cache_early(void) {')
        self.assertLess(src.rindex('#ifndef _WIN32', 0, start), start)
        body = src[start:src.index('\n}', start)]
        self.assertIn('SSBU_NV_CACHE_EARLY', body)
        self.assertIn('nv_cache_vulkan_setup(cache_dir())', body)


class SizeGiven(unittest.TestCase):
    def test_linux_setup_gives_a_size_in_bytes_when_none_is_set(self):
        src = text('gpu_nvcache.c')
        linux = src[src.index('#else   /* (Linux and macOS'):]
        body = linux[linux.index('void nv_cache_vulkan_setup('):]
        body = body[:body.index('\n}')]
        self.assertIn('SSBU_NV_CACHE_GB', body)
        self.assertRegex(body, r'n << 30')
        self.assertIn('setenv("__GL_SHADER_DISK_CACHE_SIZE", bytes, 1)', body)
        # (the player's own size is never replaced: the size is set only in the branch without one)
        self.assertTrue(re.search(r'if \(size && \*size\).*?else \{.*?__GL_SHADER_DISK_CACHE_SIZE', body, re.S))


if __name__ == '__main__':
    unittest.main()
