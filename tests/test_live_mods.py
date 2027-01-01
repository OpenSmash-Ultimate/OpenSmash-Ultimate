"""Mods that run live and are shared: the names a shared mod's files may have (runtime/hle_mod_share.c), the one list of
turned-on mods for the player's two ids (hle_fs.c arcropolis_user), a shared mod turned on in place of the ones on its
costume (tools/os_mods.py share-add), the plugins a player put there kept by a build (tools/std_plugins.py)."""
from pathlib import Path
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import mods  # noqa: E402
import os_mods  # noqa: E402
import std_plugins  # noqa: E402

if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False


def function(path, head):
    """A function's source, from its first line to the brace that closes it."""
    text = (ROOT / path).read_text(encoding='utf-8')
    at = text.index(head)
    return text[at:text.index('\n}', at) + 2]


SOURCE = r'''#include <stdint.h>
#include <stdio.h>
#include <string.h>
typedef uint8_t u8; typedef uint64_t u64;
static void account_save_id(u64 *id) { if (id[0] == 77) { id[0] = 5; id[1] = 6; } }
%s
%s
int main(void) {
    static const char *const ok[] = {"plugin.nro", "fighter/ike/model/body/c64/model.numdlb", "ui/a b.bntx", "config.json", "a/console.txt", "com.bin/x"};
    static const char *const bad[] = {"", "/x", "../x", "a/../b", "a/..", "a//b", "a/", "c:/x", "a\\b", ".hidden", "a/.git/x", "x.exe", "a/x.DLL", "x.bat",
        "x.lnk", "nul", "a/con.txt", "COM1", "a/lpt9.x", "x.", "x ", " x", "a\nb", "a?b", "x.py", "x.ps1"};
    int wrong = 0;
    for (size_t i = 0; i < sizeof ok / sizeof *ok; i++) if (!mod_share_path_ok(ok[i])) { printf("refused: %%s\n", ok[i]); wrong++; }
    for (size_t i = 0; i < sizeof bad / sizeof *bad; i++) if (mod_share_path_ok(bad[i])) { printf("taken: %%s\n", bad[i]); wrong++; }
    char b[1024];
    const char *in[][2] = {{"ultimate/arcropolis/config/77/8/presets", "ultimate/arcropolis/config/5/6/presets"},
        {"ultimate/arcropolis/config/1/2", "ultimate/arcropolis/config/1/2"}, {"ultimate/arcropolis/config/x", "ultimate/arcropolis/config/x"},
        {"ultimate/mods/77/8", "ultimate/mods/77/8"}};
    for (int i = 0; i < 4; i++) if (strcmp(arcropolis_user(in[i][0], b, sizeof b), in[i][1])) { printf("user: %%s\n", in[i][0]); wrong++; }
    return wrong != 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows and clang')
class Runtime(unittest.TestCase):
    def test_names_and_user(self):
        source = SOURCE % (function('runtime/hle_mod_share.c', 'int mod_share_path_ok('),
                           function('runtime/hle_fs.c', 'static const char *arcropolis_user('))
        with tempfile.TemporaryDirectory() as folder:
            c, exe = os.path.join(folder, 't.c'), os.path.join(folder, 't.exe')
            Path(c).write_text(source, encoding='utf-8')
            built = subprocess.run([cc.CLANG, *cc.CFLAGS, '/O2', c, '/Fe' + exe, '/Fo' + folder + '\\', *cc.LINK_FLAGS],
                                   capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            ran = subprocess.run([exe], capture_output=True, text=True)
            self.assertEqual(ran.returncode, 0, ran.stdout)


class ShareAdd(unittest.TestCase):
    def test_costumes(self):
        with tempfile.TemporaryDirectory() as folder:
            for f in ('fighter/ike/model/body/c64/a.numdlb', 'ui/replace_patch/chara/chara_3/chara_3_ike_65.bntx', 'fighter/ike/motion/body/c70/x.nuanmb'):
                p = Path(folder, f)
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(b'x')
            self.assertEqual(os_mods.costume_slots(folder), {('ike', 64), ('ike', 65)})

    def test_same_costume_turned_off(self):
        with tempfile.TemporaryDirectory() as root:
            for name, fighter in (('Old', 'ike'), ('Other', 'mario'), ('New', 'ike')):
                p = Path(root, name, 'fighter', fighter, 'model', 'body', 'c64', 'a.numdlb')
                p.parent.mkdir(parents=True)
                p.write_bytes(b'x')
            tree = mock.Mock(mods=root)
            tree.load.return_value = {'mods': {'Old': {'enabled': True}, 'Other': {'enabled': True}, 'New': {'enabled': False}}}
            asked = []
            with mock.patch.object(os_mods, 'set_switches', lambda t, names, on: asked.append((list(names), on))), \
                    mock.patch.object(os_mods, 'normalize_picks'), mock.patch.object(mods, 'apply'):
                self.assertEqual(os_mods.share_add(tree, 'New'), ['Old'])
                self.assertEqual(asked, [(['Old'], False), (['New'], True)])
                with self.assertRaises(mods.Error):
                    os_mods.share_add(tree, 'Not here')


class PlayersPlugins(unittest.TestCase):
    NAME = 'libsmashline_plugin.nro'

    def test_own_file_kept(self):
        with tempfile.TemporaryDirectory() as tree:
            self.assertFalse(std_plugins.players_own(tree, self.NAME))   # none there
            path = Path(std_plugins.folder(tree), self.NAME)
            path.parent.mkdir(parents=True)
            path.write_bytes(b'newer ' + std_plugins.REQUIRED_MARKS.get(self.NAME, b''))
            self.assertTrue(std_plugins.players_own(tree, self.NAME))
            std_plugins.note_fetched(tree, self.NAME, hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertFalse(std_plugins.players_own(tree, self.NAME))   # OpenSmash's own download
            self.assertEqual(list(json.loads(Path(tree, *std_plugins.RECORD).read_text())), [self.NAME])


class StoreMarks(unittest.TestCase):
    def test_versions_agree(self):
        """The library's patch and the runtime's marks speak of the same blocks."""
        patch = (ROOT / 'jit/dynarmic-store-marks.patch').read_text(encoding='utf-8')
        shift = re.search(r'#define RT_MARK_SHIFT (\d+)', (ROOT / 'runtime/recomp.h').read_text(encoding='utf-8'))[1]
        self.assertIn(f'code.shr(*mark, {shift});', patch)


class Library(unittest.TestCase):
    """jit/bin/ssbu_jit.dll goes with the sources: without it every other player's game would build its plugins as before."""
    FILE = ROOT / 'jit' / 'bin' / 'ssbu_jit.dll'

    def test_it_goes_with_the_sources(self):
        self.assertTrue(self.FILE.is_file())
        self.assertIn('!/jit/bin/ssbu_jit.dll', (ROOT / '.gitignore').read_text(encoding='utf-8').splitlines())
        texts = (ROOT / 'jit' / 'LICENSES.txt').read_text(encoding='utf-8')
        for name in ('dynarmic', 'mcl', 'fmt', 'robin-map', 'Xbyak', 'Zydis', 'Zycore', 'Boost'):
            self.assertRegex(texts, rf'(?m)^{name}\b')

    @unittest.skipUnless(os.name == 'nt' and sys.maxsize > 2**32, 'a Windows library')
    def test_it_is_this_version_of_the_runtimes(self):
        """(in a process of its own: it stays loaded)"""
        api = re.search(r'#define SSBU_JIT_API (\d+)', (ROOT / 'runtime' / 'ssbu_jit.h').read_text(encoding='utf-8'))[1]
        code = f"""import ctypes, struct
lib = ctypes.CDLL({str(self.FILE)!r})
for n in 'JitRange JitEnter JitEnterOriginal JitForget JitRunning JitStatsGet'.split(): getattr(lib, n)
def opens(api): return lib.JitOpen(struct.pack('<II7Q3Q', api, 88, *[0] * 10))
print(opens({api}), opens({api} + 1))"""
        r = subprocess.run([sys.executable, '-c', code], capture_output=True, text=True, timeout=60)
        self.assertEqual(r.stdout.split(), ['1', '0'], r.stderr)


if __name__ == '__main__':
    unittest.main()
