"""Online > Omega stages: Final Destination alone (runtime/hle_online_stages.c, display.ini online_omega_fd). Read from the
sources: the wraps are of game functions, which only a build with the game runs."""
from pathlib import Path
import sys
import unittest
import zlib

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


def wrap(address):
    w = src('hle_online_stages.c')
    w = w[w.index(f'HLE_WRAP({address}) {{'):]
    return w[:w.index('\n}\n')]


class OmegaFd(unittest.TestCase):
    def test_signatures(self):
        import recomp
        wraps = recomp.hle_wraps()
        self.assertEqual(wraps.get(0x71017a91b0), (16, 'fd4f3bbae08d9659'))
        self.assertEqual(wraps.get(0x71017a96c0), (16, 'f83014b18e0b2b8b'))
        self.assertEqual(wraps.get(0x71017a97a0), (16, 'a4cbeb38a63cae10'))

    def test_final_destination(self):
        name = b'ui_stage_end'
        self.assertIn(f'#define FD_ID {len(name) << 32 | zlib.crc32(name):#x}ull', src('hle_online_stages.c'))

    def test_only_omega_online_with_the_setting(self):
        s = src('hle_online_stages.c')
        self.assertIn('return display_online_omega_fd() && online_streams_open();', s)
        for address in ('71017a91b0', '71017a96c0', '71017a97a0'):
            w = wrap(address)
            self.assertIn('FORM_OMEGA', w)
            self.assertIn('omega_fd_on()', w)
        w = wrap('71017a91b0')
        self.assertLess(w.index('if (!omega_fd_allowed)'), w.index('st64('))   # (not on the game's list: left whole)

    def test_off_by_default(self):
        d = src('gpu_display.c')
        self.assertIn('"online_omega_fd = off\\n"', d)
        self.assertIn('static int cfg_online_omega_fd; ', d)

    def test_in_the_menu(self):
        m = src('gpu_menu.c')
        self.assertIn('add(R_ONLINE_OMEGA_FD, K_CHOICE, W_NOW, "Omega stages"', m)
        self.assertIn('set_display("online_omega_fd", on ? "on" : "off");', m)

    def test_quickplay_stages(self):
        import re
        ids = {int(v, 16): n for v, n in re.findall(r'(0x[0-9a-f]+)ull,?};?\s+/\* (\w+): ', src('hle_select_screens.c')) + re.findall(r'(0x[0-9a-f]+)ull,\s+/\* (\w+): ', src('hle_select_screens.c'))}
        names = {'battle_field', 'battle_field_s', 'end', 'poke_stadium2', 'trail_castle', 'animal_village', 'animal_city', 'poke_kalos'}
        self.assertEqual(set(ids.values()), names)
        for v, n in ids.items():
            n = b'ui_stage_' + n.encode()
            self.assertEqual(v, len(n) << 32 | zlib.crc32(n))
        w = wrap('71017a91b0')
        self.assertIn('!(u32)c->x[1] && quickplay_now() && online_streams_open()', w)   # (the normal form, in Quickplay alone)
        self.assertIn('if (list_fill && from == FILL_CALL) { list_keep(out); return; }', wrap('7103271490'))


if __name__ == '__main__':
    unittest.main()
