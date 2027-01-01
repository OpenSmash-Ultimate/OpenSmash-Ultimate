"""Mods that differ online (0.6.6): which files change the game (runtime/mod_play.h), how two games' mods are compared, the message
they say them with, and the reader of a real mods folder (runtime/hle_mod_play.c's list of top folders is tools/mods.py's)."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402
import mods  # noqa: E402
import play_files  # noqa: E402

HAVE_CLANG = (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None) if os.name == 'nt' else shutil.which('clang') is not None

LOOKS = """ui/param/database/ui_chara_db.prcxml
ui/replace/chara/chara_0/chara_0_mario_00.bntx
ui/message/msg_name+us_en.xmsbt
fighter/mario/model/body/c00/model.numdlb
fighter/mario/model/body/c00/def_mario_001_col.nutexb
fighter/mario/model/body/c00/model.numatb
fighter/mario/motion/body/c00/swing.prc
fighter/mario/motion/body/c08/update.prc
sound/bank/fighter/se_mario_c00.nus3audio
sound/bank/fighter_voice/vc_mario.nus3bank
stream;/sound/bgm/bgm_z01.nus3audio
effect/fighter/mario/ef_mario.eff
effect/system/common/ef_common.eff
camera/fighter/mario/c00/j00win1.nuanmb
stage/battlefield/normal/model/sky/sky.numshb
stage/battlefield/normal/render/render_param.prc
stage/battlefield/normal/render/light/light00.nuanmb
prebuilt;/movie/opening.h264
.git/config
info.toml
config.json
victory.toml
preview.webp"""
WAS_GAME = """fighter/kamui/motion/body/c00/swingblend.prc
fighter/kamui/motion/body/c08/swingblend.prc
param/in_game/camera_melee_photo_parameter.prc
param/in_game/camera_melee_replay_parameter.prc"""
MAYBE = """fighter/mario/motion/body/c00/a00wait1.nuanmb
fighter/mario/motion/body/c00/motion_list.bin
fighter/mario/model/body/c00/model.nusktb
stage/battlefield/normal/motion/lift.nuanmb
native/thing.dll
fighter/mario/other.xyz"""
GAME = """fighter/common/param/fighter_param.prc
fighter/common/param/battle_object.prcxml
fighter/mario/param/vl.prc
fighter/mario/param/vl.prcx
item/common/param/item.prc
fighter/mario/motion/body/c08/ik.prc
param/in_game/camera_melee_parameter.prc
stage/battlefield/normal/param/battlefield_00.lvd
stage/battlefield/normal/param/battlefield.stprm
stage/battlefield/normal/param/battlefield.stdatxml
stage/battlefield/normal/script/map.lc
prebuilt;/nro/release/lua2cpp_mario.nro
config_param.toml"""

SOURCE = r'''#include <stdio.h>
#include "mod_play.h"
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
static int kinds(const char *const *l, int want) {
    for (; *l; l++) if (mod_play_kind(*l) != want) { printf("failed: %s is kind %d, not %d\n", *l, mod_play_kind(*l), want); return 0; }
    return 1;
}
static const char *const looks[] = {LOOKS 0}, *const maybe[] = {MAYBE 0}, *const game[] = {GAME 0}, *const was[] = {WAS 0};
int main(void) {
    CHECK(kinds(looks, MOD_PLAY_LOOKS)); CHECK(kinds(maybe, MOD_PLAY_MAYBE)); CHECK(kinds(game, MOD_PLAY_GAME)); CHECK(kinds(was, MOD_PLAY_WAS_GAME));
    CHECK(mod_play_plugin_kind((const unsigned char *)"xx smashline_install yy", 23) == MOD_PLAY_GAME);
    CHECK(mod_play_plugin_kind((const unsigned char *)"only a voice, no script", 23) == MOD_PLAY_MAYBE);
    CHECK(mod_play_plugin_kind((const unsigned char *)"acmd", 4) == MOD_PLAY_MAYBE && mod_play_plugin_kind((const unsigned char *)"", 0) == MOD_PLAY_MAYBE);
    CHECK(mod_play_plugin_ours("libsmashline_plugin.nro") && !mod_play_plugin_ours("plugin.nro"));
    CHECK(mod_play_plugin_offline("libtraining_modpack.nro") && mod_play_plugin_offline("libTraining_Modpack.nro"));
    CHECK(!mod_play_plugin_offline("plugin.nro") && !mod_play_plugin_offline("libsmashline_plugin.nro"));
    CHECK(mod_play_patch("a/b.prcxml") && !mod_play_patch("a/b.prc") && !mod_play_patch("a/b"));

    ModPlay none = {0}, a = {0}, b = {0}, c = {0}, d = {0};
    /* the order the files are found in does not count; content, path and the patches' order do */
    mod_play_add(&a, MOD_PLAY_GAME, "x.prc", 0, 11); mod_play_add(&a, MOD_PLAY_GAME, "y.prc", 0, 12);
    mod_play_add(&b, MOD_PLAY_GAME, "y.prc", 0, 12); mod_play_add(&b, MOD_PLAY_GAME, "x.prc", 0, 11);
    CHECK(mod_play_verdict(&a, &b) == MOD_PLAY_GO);
    mod_play_add(&c, MOD_PLAY_GAME, "x.prc", 0, 12); mod_play_add(&c, MOD_PLAY_GAME, "y.prc", 0, 11);
    CHECK(mod_play_verdict(&a, &c) == MOD_PLAY_STOP && mod_play_verdict(&c, &a) == MOD_PLAY_STOP);
    CHECK(mod_play_verdict(&a, &none) == MOD_PLAY_STOP && mod_play_verdict(&none, &a) == MOD_PLAY_STOP);
    ModPlay p = {0}, q = {0};
    mod_play_add(&p, MOD_PLAY_GAME, "x.prcxml", 0, 1); mod_play_add(&p, MOD_PLAY_GAME, "x.prcxml", 1, 2);
    mod_play_add(&q, MOD_PLAY_GAME, "x.prcxml", 0, 2); mod_play_add(&q, MOD_PLAY_GAME, "x.prcxml", 1, 1);
    CHECK(mod_play_verdict(&p, &q) == MOD_PLAY_STOP);
    /* looks alone: nothing; in doubt: a warning only; an older game says nothing: played as before */
    mod_play_add(&d, MOD_PLAY_LOOKS, "ui/x.bntx", 0, 5);
    CHECK(mod_play_verdict(&d, &none) == MOD_PLAY_GO && !d.ngame && !d.nmaybe);
    mod_play_add(&d, MOD_PLAY_MAYBE, "x.nuanmb", 0, 5);
    CHECK(mod_play_verdict(&d, &none) == MOD_PLAY_WARN && mod_play_verdict(&none, &d) == MOD_PLAY_WARN);
    CHECK(mod_play_verdict(&a, 0) == MOD_PLAY_GO && mod_play_verdict(0, &a) == MOD_PLAY_GO);

    unsigned char m[MOD_PLAY_BYTES + 4] = {0};
    ModPlay r, skin = {0}, old = {0};
    /* a skin's cloth: nothing with this version's game; a 0.6.6 stops such a match, so this one does too */
    mod_play_add(&skin, MOD_PLAY_WAS_GAME, "fighter/kamui/motion/body/c08/swingblend.prc", 0, 7);
    CHECK(!skin.ngame && !skin.game && skin.nwas == 1 && mod_play_verdict(&skin, &none) == MOD_PLAY_GO);
    mod_play_put(m, 12, &skin); CHECK(mod_play_get(m, MOD_PLAY_BYTES, 12, &r) && !r.old && mod_play_verdict(&none, &r) == MOD_PLAY_GO && r.was == skin.was);
    m[5] = 1; CHECK(mod_play_get(m, 30, 12, &old) && old.old && old.game == skin.was && old.ngame == 1);   /* (as 0.6.6 says it) */
    CHECK(mod_play_verdict(&none, &old) == MOD_PLAY_STOP && mod_play_verdict(&skin, &old) == MOD_PLAY_GO);
    mod_play_put(m, 12, &none); m[5] = 1; CHECK(mod_play_get(m, 30, 12, &old) && mod_play_verdict(&skin, &old) == MOD_PLAY_STOP);
    a.maybe = 0x0123456789abcdefull; a.nmaybe = 70000;
    a.build = 0xc0ffee12u;
    mod_play_put(m, 12, &a);
    CHECK(mod_play_get(m, MOD_PLAY_BYTES, 12, &r) && r.game == a.game && r.maybe == a.maybe && r.ngame == 2 && r.nmaybe == 0xffff);
    CHECK(mod_play_get(m, sizeof m, 12, &r));                                   /* (a later version's longer one) */
    CHECK(r.build == a.build && mod_play_get(m, MOD_PLAY_LEAST, 12, &r) && !r.build);   /* (one that ends before the build) */
    CHECK(!mod_play_get(m, MOD_PLAY_LEAST - 1, 12, &r) && !mod_play_get(m, MOD_PLAY_BYTES, 11, &r));
    m[1] = 'X'; CHECK(!mod_play_get(m, MOD_PLAY_BYTES, 12, &r));
    printf("ok\n");
    return 0;
}
'''

READER = r'''#include <stdio.h>
#include "host.h"
#include "hle_mod_play.h"
const char *rt_data_dir;
const char *rt_build_commit(void) { return NULL; }
int main(int argc, char **argv) {
    (void)argc; rt_data_dir = argv[1];
    mod_play_start();
    for (int i = 0; i < 1000 && !mod_play_own(); i++) Sleep(10);
    const ModPlay *m = mod_play_own();
    if (!m) return 1;
    printf("%llx %u %llx %u %u|%s|%s\n", (unsigned long long)m->game, m->ngame, (unsigned long long)m->maybe, m->nmaybe, m->nwas, mod_play_names(0), mod_play_names(1));
    return 0;
}
'''
STUB = """#pragma once
#include <windows.h>
typedef unsigned long long u64;
extern const char *rt_data_dir;
"""


def build_and_run(folder, source, args, *more):
    """source compiled with the runtime's files named in more (copied beside a small host.h: not the whole runtime), and run."""
    folder = Path(folder)
    exe = folder / 'play.exe'
    if not exe.exists():
        (folder / 'play_main.c').write_text(source, encoding='utf-8')
        (folder / 'host.h').write_text(STUB, encoding='utf-8')
        files = [folder / 'play_main.c']
        for m in more:
            files.append(Path(shutil.copy(m, folder)))
        if os.name == 'nt':
            cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(folder), '/I', str(ROOT / 'runtime'), *map(str, files), '/Fe' + str(exe),
                   '/Fo' + str(folder) + os.sep, '/link', *cc.LINK_OPTIONS]
        else:
            shim, mac = ROOT / 'runtime' / 'linux', ROOT / 'runtime' / 'macos'   # (macos/include: <windows_base.h>, looked in last on Linux; as rb_code.py)
            layer = [shim / 'win32.c', *((mac / 'memory.c', mac / 'platform.c') if sys.platform == 'darwin' else ())]
            cmd = ['clang', '-O1', '-w', '-D_GNU_SOURCE', '-I' if sys.platform == 'darwin' else '-idirafter', str(mac / 'include'),
                   '-I', str(folder), '-I', str(ROOT / 'runtime'), '-I', str(shim / 'include'), *map(str, files),
                   *([*map(str, layer), '-lpthread', '-lm'] if more else []), '-o', str(exe)]
        built = subprocess.run(cmd, capture_output=True, text=True)
        if built.returncode:
            raise AssertionError(built.stdout + built.stderr)
    return subprocess.run([str(exe), *args], capture_output=True, text=True, timeout=30)


def text(name):
    return (ROOT / name).read_text(encoding='utf-8')


class ModPlay(unittest.TestCase):
    @unittest.skipUnless(HAVE_CLANG, 'no clang here')
    def test_the_rules(self):
        """The kinds of file, the comparison and the message, on the header alone."""
        source = SOURCE
        for key, paths in (('LOOKS', LOOKS), ('MAYBE', MAYBE), ('GAME', GAME), ('WAS', WAS_GAME)):
            source = source.replace('{' + key + ' 0}', '{' + ''.join(f'"{p}", ' for p in paths.split('\n')) + '0}')
        with tempfile.TemporaryDirectory(prefix='modplay ') as folder:
            ran = build_and_run(folder, source, [])
            self.assertEqual((ran.returncode, ran.stdout.strip()), (0, 'ok'), ran.stdout)

    @unittest.skipUnless(HAVE_CLANG, 'no clang here')
    def test_a_real_mods_folder(self):
        """The reader on folders on the disk: what is counted, that skins change nothing, that content does, and that a file as the
        game has it (same_as_game.txt) is not counted."""
        with tempfile.TemporaryDirectory(prefix='modplay ') as folder:
            root = Path(folder, 'game')
            skyline, mod = root / 'dump' / 'skyline', root / 'mods'
            for d in (skyline, mod, root / 'dump' / 'modules'):
                d.mkdir(parents=True)

            def put(name, data):
                p = mod / name
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(data)

            def read(*names, plugins=''):
                (skyline / 'mods.txt').write_text(''.join(n + '\n' for n in names), encoding='utf-8')
                (skyline / 'plugins.txt').write_text('arcropolis\n' + plugins, encoding='utf-8')
                (skyline / 'plugins_all.txt').write_text('arcropolis\t(standard) libarcropolis.nro\nstage_alts\t(standard) libstage_alts.nro\ntraining_modpack\t(standard) libtraining_modpack.nro\n', encoding='utf-8')
                ran = build_and_run(folder, READER, [str(root / 'dump' / 'modules')], ROOT / 'runtime' / 'hle_mod_play.c')
                self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
                numbers, *self.names = ran.stdout.rstrip('\n').split('|')
                *numbers, self.was = numbers.split()
                return numbers

            nothing = read()
            self.assertEqual(nothing, ['0', '0', '0', '0'])
            put('Skin/fighter/mario/model/body/c00/a.nutexb', b'red')
            put('Skin/fighter/mario/motion/body/c00/swing.prc', b'cloth')
            put('Skin/ui/x.prcxml', b'name')
            put('Skin/config.json', b'{}')
            put('Skin/Source/fighter/common/param/old.prc', b'not a folder of the game')
            self.assertEqual(read('Skin'), nothing)
            # a costume slot of its own: its cloth, and the fighter's small parameters as the game's slots have them
            put('Slot 2B/config.json', b'{}')
            put('Slot 2B/fighter/kamui/model/body/c08/model.numdlb', b'model')
            put('Slot 2B/fighter/kamui/motion/body/c08/swingblend.prc', b'cloth 2')
            put('Slot 2B/fighter/kamui/motion/body/c08/ik.prc', b'legs')
            put('Slot 2B/effect/fighter/kamui/ef_kamui_c08.eff', b'glow')
            put('Slot 2B/ui/replace/chara/chara_0/chara_0_kamui_08.bntx', b'face')
            self.assertEqual((read('Slot 2B')[1], self.was, self.names), ('1', '2', ['Slot 2B', 'Slot 2B']))
            (skyline / 'same_as_game.txt').write_text(play_files.key('fighter/kamui/motion/body/c08/ik.prc', b'legs') + ' slot\n', encoding='utf-8')
            self.assertEqual((read('Skin', 'Slot 2B'), self.was, self.names), (nothing, '2', ['', 'Slot 2B']))
            put('Moves/fighter/common/param/fighter_param.prc', b'1111')
            put('Moves/plugin.nro', b'NRO0 smashline_install')
            put('Moves/romfs/skyline/plugins/libnro_hook.nro', b'a copy of a standard one')
            first = read('Moves')
            self.assertEqual((first[1], first[3]), ('2', '0'))
            self.assertEqual((read('Moves', 'Skin'), self.names[0]), (first, 'Moves'))
            put('Moves/fighter/common/param/fighter_param.prc', b'1112')          # (another number, the same size)
            second = read('Moves')
            self.assertNotEqual(second[0], first[0])
            put('Other/Fighter/Common/param/fighter_param.prc', b'1111')          # (the later mod's file wins, letters' case aside)
            self.assertEqual((read('Moves', 'Other'), self.names[0]), (first, 'Other, Moves'))   # (the file is Other's now, the plugin Moves')
            self.assertEqual(read('Other', 'Moves'), second)
            put('Pack/One/fighter/mario/motion/body/c00/a.nuanmb', b'move')
            put('Pack/Two/stage/x/normal/param/x.lvd', b'floor')
            put('Pack/Two/plugin.nro', b'NRO0 a voice')
            pack = read('Pack/One', 'Pack/Two')
            self.assertEqual((pack[1], pack[3]), ('1', '2'))
            (skyline / 'same_as_game.txt').write_text(play_files.key('stage/x/normal/param/x.lvd', b'floor') + '\n', encoding='utf-8')
            self.assertEqual(read('Pack/One', 'Pack/Two')[1], '0')
            (root / 'skyline' / 'plugins').mkdir(parents=True)
            (root / 'skyline' / 'plugins' / 'libstage_alts.nro').write_bytes(b'NRO0 lua2cpp')
            self.assertEqual(read()[1], '0')                                      # (there, but not turned on)
            self.assertEqual(read(plugins='stage_alts\n')[1], '1')
            # Training Modpack hooks lua2cpp_common for Training Mode only: ignored online, still tracked in `was` for 0.6.6-0.6.7
            (root / 'skyline' / 'plugins' / 'libtraining_modpack.nro').write_bytes(b'NRO0 lua2cpp_common')
            self.assertEqual((read(plugins='training_modpack\n'), self.was, self.names), (nothing, '1', ['', 'libtraining_modpack.nro']))
            put('Training/libtraining_modpack.nro', b'NRO0 lua2cpp_common')
            self.assertEqual((read('Training'), self.was, self.names), (nothing, '1', ['', 'Training']))
            put('TrainingOnly/libtraining_modpack.nro', b'NRO0 no moveset sign')
            self.assertEqual((read('TrainingOnly'), self.was, self.names), (nothing, '0', ['', '']))

    def test_a_slot_of_its_own(self):
        """A file in an added costume slot is the fighter's own when one of the game's slots has the same bytes; one in the game's
        slots, or anywhere else, only when the game's file of that very path has them."""
        class Table:
            files = {'fighter/kamui/motion/body/c00/ik.prc': b'legs', 'fighter/kamui/motion/body/c03/ik.prc': b'legs 3', 'fighter/kamui/param/vl.prc': b'moves'}

            def file_targets(self, path):
                return [(path, 0)] if path in self.files else None

            def original(self, path, _data):
                return self.files[path]
        for path, data, want in (('fighter/kamui/motion/body/c00/ik.prc', b'legs', True), ('fighter/kamui/motion/body/c08/ik.prc', b'legs', 'slot'),
                                 ('fighter/kamui/motion/body/c120/ik.prc', b'legs 3', 'slot'), ('fighter/kamui/motion/body/c08/ik.prc', b'longer', False),
                                 ('fighter/kamui/motion/body/c00/ik.prc', b'legs 3', False), ('fighter/kamui/param/vl.prc', b'other', False)):
            self.assertEqual(play_files.as_game(Table(), path, data), want, path)

    def test_the_folders_are_the_mod_tool_s(self):
        """data.arc's top folders, as the reader has them, are the ones a mod is recognised by."""
        block = re.search(r'#define TOP_FOLDERS(.*?)\nvoid', text('runtime/hle_mod_play.h'), re.S).group(1)
        self.assertEqual(set(re.findall(r'"([^"]+)"', block)), {t for t in mods.TOP})

    def test_a_message_of_its_own(self):
        """The message's type is no other one's: an older OpenSmash drops it, and still plays with this one."""
        used = [int(n) for n in re.findall(r'RB[NL]_\w*MSG(?:_\w+)?\s*=?\s*(\d+)', text('runtime/hle_rb_net.h') + text('runtime/hle_rb_link.h'))]
        self.assertEqual(len(used), len(set(used)), used)
        self.assertIn(12, used)

    def test_both_games_are_told(self):
        """The mods are said before and during the set-up, and a stopped match gets the game's own network error."""
        core = text('runtime/hle_rb_core.c')
        self.assertIn('rbl_relay_here(ips[i], RBN_VERSION); rbl_relay_mods(ips[i], mod_play_own());', core)
        self.assertLess(core.index('if (online_mods_differ(seen[at]'), core.index('[rb] online: agreed after'))
        stop = core[core.index('static int online_mods_differ'):core.index('static int online_setup_try(u64 st) {')]
        self.assertIn('v == MOD_PLAY_STOP && !arena', stop)
        self.assertIn('menu_text(MOD_PLAY_STOP_TEXT), mod_play_names(was)', stop)
        self.assertIn('menu_toast_for(menu_text(MOD_PLAY_STOP_THEIRS_TEXT)', stop)


if __name__ == '__main__':
    unittest.main()
