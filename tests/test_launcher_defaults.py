"""The launcher's settings (OpenSmash.Launcher/SettingDefaults.cs, PadProfile.cs) against the game's own defaults and
names, read from the runtime's sources: the default display.ini and the display settings' starting values
(runtime/gpu_display.c, renderer.h), controllers.ini's [general] (runtime/hle_pad.c), the master volume
(runtime/ipc_audio.c), the online files and the lists the in-game settings menu cycles through (runtime/gpu_menu.c),
and controllers.ini's button and control names. A setting changed on one side only fails here, so a fresh download's
launcher never shows (or writes) something other than what the game does. Text only: runs anywhere."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parent.parent
LAUNCHER = ROOT / 'OpenSmash.Launcher'
RUNTIME = ROOT / 'runtime'


def read(path):
    return path.read_text(encoding='utf-8-sig')


def launcher_table():
    text = read(LAUNCHER / 'SettingDefaults.cs')
    block = text[text.index('Table ='):text.index('};', text.index('Table ='))]
    rows = re.findall(r'\("([^"]+)", "([^"]*)", "([^"]*)", "([^"]*)"\)', block)
    return {(f, k): d for f, _s, k, d in rows}, {(f, k): s for f, s, k, _d in rows}


def launcher_choices():
    text = read(LAUNCHER / 'SettingDefaults.cs')
    block = text[text.index('Choices ='):text.index('};', text.index('Choices ='))]
    return {k: re.findall(r'"([^"]*)"', v) for k, v in re.findall(r'\["(\w+)"\] = new\[\] \{([^}]*)\}', block)}


def c_string_block(text, start):
    """The C string literals after `start` up to the closing ';', joined (escapes \\n kept as newlines)."""
    i = text.index(start)
    end = min(j for j in (text.find('\n    ;', i), text.find('";\n', i) + 1) if j > 0)
    return ''.join(s.replace('\\n', '\n').replace('\\"', '"') for s in re.findall(r'"((?:[^"\\]|\\.)*)"', text[i:end]))


def windows_only(text):
    """The source as the Windows build sees it: the #ifdef _WIN32 / __APPLE__ branches resolved (enough for these files)."""
    out, stack = [], []
    for line in text.split('\n'):
        t = line.strip()
        if t.startswith('#ifdef ') or t.startswith('#ifndef ') or t.startswith('#if '):
            cond = t.split(None, 1)[1]
            if t.startswith('#ifdef'):
                on = cond == '_WIN32'
            elif t.startswith('#ifndef'):
                on = cond != '_WIN32'
            else:
                on = 'defined _WIN32' in cond or cond == '_WIN32' or ('!defined __APPLE__' in cond)
            stack.append([on, on])
            continue
        if t.startswith('#elif'):
            top = stack[-1]
            on = not top[1] and ('_WIN32' in t and '!' not in t)
            top[0] = on
            top[1] = top[1] or on
            continue
        if t.startswith('#else'):
            top = stack[-1]
            top[0] = not top[1]
            top[1] = True
            continue
        if t.startswith('#endif'):
            stack.pop()
            continue
        if all(s[0] for s in stack):
            out.append(line)
    return '\n'.join(out)


def ini_values(text):
    vals = {}
    for line in text.split('\n'):
        line = line.strip()
        if not line or line[0] in ';#[' or '=' not in line:
            continue
        k, v = line.split('=', 1)
        vals.setdefault(k.strip(), v.strip())
    return vals


class LauncherDefaultsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.table, cls.sections = launcher_table()
        cls.choices = launcher_choices()
        cls.renderer_h = windows_only(read(RUNTIME / 'renderer.h'))
        cls.renderer_default = re.search(r'#define RENDERER_DEFAULT_NAME "(\w+)"', cls.renderer_h).group(1)
        display = windows_only(read(RUNTIME / 'gpu_display.c'))
        default_ini = c_string_block(display.replace('"renderer = " RENDERER_DEFAULT_NAME', '"renderer = %s"' % cls.renderer_default),
                                     'static const char DEFAULT_INI[] =')
        cls.display_ini = ini_values(default_ini)
        cls.display_c = display
        cls.pad_c = read(RUNTIME / 'hle_pad.c')
        cls.menu_c = read(RUNTIME / 'gpu_menu.c')

    def test_table_is_read(self):
        self.assertGreaterEqual(len(self.table), 16)
        self.assertEqual(self.renderer_default, 'auto', 'Windows renderer default is auto (Vulkan first)')

    def test_display_ini_defaults(self):
        """Each display.ini key the launcher shows has the default the game writes into a new display.ini."""
        for (f, key), default in self.table.items():
            if f != 'display.ini':
                continue
            self.assertIn(key, self.display_ini, f'{key} is not in the game\'s default display.ini')
            self.assertEqual(self.display_ini[key], default, f'display.ini {key}: launcher {default!r}, game {self.display_ini[key]!r}')

    def test_display_starting_values(self):
        """A display.ini without the key: the game's starting values (gpu_display.c's cfg) are the same defaults."""
        m = re.search(r'static struct \{(.*?)\} cfg = \{(.*?)\};', self.display_c, re.S)
        fields = []
        for decl in m.group(1).split(';'):
            decl = re.sub(r'/\*.*?\*/', '', decl, flags=re.S).strip()
            if not decl:
                continue
            names = decl.split(None, 1)[1] if ' ' in decl else ''
            for n in names.split(','):
                fields.append(re.sub(r'\[.*?\]', '', n).strip().lstrip('*'))
        values = [v.strip() for v in m.group(2).split(',')]
        cfg = dict(zip(fields, values))
        modes = {'MODE_WINDOWED': 'windowed', 'MODE_BORDERLESS': 'borderless', 'MODE_FULLSCREEN': 'fullscreen'}
        pacing = {'PACING_CLOCK': 'clock', 'PACING_VRR': 'vrr', 'PACING_DISPLAY': 'display'}
        self.assertEqual(modes[cfg['mode']], self.table[('display.ini', 'window')])
        self.assertEqual(cfg['width'], self.table[('display.ini', 'width')])
        self.assertEqual(cfg['height'], self.table[('display.ini', 'height')])
        self.assertEqual(cfg['hide_cursor'], self.table[('display.ini', 'hide_cursor')])
        self.assertEqual(cfg['overlay'], self.table[('display.ini', 'overlay')])
        self.assertEqual(pacing[cfg['pacing']], self.table[('display.ini', 'pacing')])
        self.assertEqual(cfg['gpu'].strip('"'), self.table[('display.ini', 'gpu')])
        self.assertEqual(float(cfg['render_scale'].rstrip('f')), float(self.table[('display.ini', 'render_scale')]))
        self.assertEqual(cfg['renderer'], 'RENDERER_DEFAULT')

    def test_volume(self):
        audio = read(RUNTIME / 'ipc_audio.c')
        self.assertIn('"volume"', audio)
        self.assertEqual(re.search(r'atoi\(v\) : (\d+);', audio).group(1), self.table[('display.ini', 'volume')])

    def test_ui_language(self):
        self.assertIn('ui_language', read(RUNTIME / 'ui_locale.h'))
        self.assertEqual(self.display_ini['ui_language'], self.table[('display.ini', 'ui_language')])

    def test_controllers_general(self):
        self.assertIn('const char *pad_default_ini(void) { return DEFAULT_INI; }', self.pad_c)
        pad_ini = ini_values(c_string_block(self.pad_c, 'static const char DEFAULT_INI[] ='))
        for key in ('keyboard_player', 'background'):
            self.assertEqual(self.sections[('controllers.ini', key)], 'general')
            self.assertEqual(pad_ini[key], self.table[('controllers.ini', key)], f'controllers.ini {key}')
        init = re.search(r'\} cfg = \{([^;]*)\};', self.pad_c).group(1)
        self.assertEqual(int(re.search(r'\.keyboard_slot = (-?\d+)', init).group(1)) + 1, int(self.table[('controllers.ini', 'keyboard_player')]))
        self.assertEqual(re.search(r'\.background = (\d+)', init).group(1), self.table[('controllers.ini', 'background')])

    def test_online_files(self):
        load = self.menu_c[self.menu_c.index('static void net_load(void)'):]
        load = load[:load.index('\n}\n')]
        self.assertRegex(load, r'if \(!host\[0\] \|\| !_stricmp\(host, "off"\)\)\s*net\.mode = NET_OFFLINE')
        self.assertEqual(self.table[('online_server.txt', '')], 'off')
        self.assertRegex(load, r'net\.direct = !\(settings_line_read\(config_path\(CONFIG_ONLINE_DIRECT\).*!_strnicmp\(direct, "off", 3\)\)')
        self.assertEqual(self.table[('online_direct.txt', '')], 'on')
        self.assertRegex(load, r'net\.rooms_relay = !\(settings_line_read\(config_path\(CONFIG_ONLINE_ROOMS_RELAY\).*!_strnicmp\(\w+, "off", 3\)\)')
        self.assertIn('("online_rooms_relay.txt", "", "", "on")', read(LAUNCHER / 'SettingDefaults.cs'))   # (MenuTable)
        self.assertEqual(self.table[('online_name.txt', '')], '')
        # the official lobby: one DNS name (never an address in numbers), the same in the game and in every launcher
        net_h = read(RUNTIME / 'net.h')
        host = re.search(r'#define NET_OFFICIAL_LOBBY_HOST "([^"]+)"', net_h).group(1)
        port = re.search(r'#define NET_OFFICIAL_LOBBY_PORT (\d+)', net_h).group(1)
        self.assertIn(f'#define NET_OFFICIAL_LOBBY NET_OFFICIAL_LOBBY_HOST ":{port}"', net_h)
        self.assertRegex(host, r'^(?=.*[a-z])[a-z0-9.-]+\.[a-z]{2,}$')
        public = f'{host}:{port}'
        core = read(ROOT / 'OpenSmash.Core' / 'OfficialLobby.cs')
        self.assertIn(f'Host = "{host}"', core)
        self.assertIn(f'Port = {port};', core)
        self.assertIn(f'Default = Host + ":{port}"', core)
        self.assertIn('PublicLobby = OpenSmash.Core.OfficialLobby.Default', read(LAUNCHER / 'SettingDefaults.cs'))
        self.assertIn(f'PUBLIC_LOBBY = "{public}"', read(ROOT / 'tools' / 'weblauncher' / 'launcher.py'))
        self.assertIn(f'OFFICIAL_LOBBY = "{public}"', read(ROOT / 'tools' / 'weblauncher' / 'discord_account.py'))
        self.assertIn(f"$PublicLobby = '{public}'", read(ROOT / 'tools' / 'launcher.ps1'))
        self.assertIn('static const char *public_lobby(void) { return net_region_lobby(); }', read(RUNTIME / 'net_relay.c'))
        for name in ('gpu_menu.c', 'net_discord.c', 'net_relay.c'):   # (no other lobby name is a default in the game)
            self.assertNotRegex(read(RUNTIME / name), r'#define \w+ L?"[^"]*(duckdns|recomps\.wtf)')
        # (v0.5.0) the Avalonia launcher takes the official lobby from OpenSmash.Core.OfficialLobby too, no host of its own
        for name in ('CommunityFeed.cs', 'DiscordAccount.cs'):
            text = read(ROOT / 'OpenSmash.Avalonia' / name)
            self.assertNotRegex(text, r'"[^"]*(duckdns|recomps\.wtf)[^"]*"', name)
            self.assertIn('OpenSmash.Core.OfficialLobby.', text, name)

    def test_server_regions(self):
        """The official lobbies, one a region: the same table (id, name shown, lobby) in the game and in every launcher,
        the same files and the same rule for Auto; the first region is the official lobby's default name."""
        net_h = read(RUNTIME / 'net.h')
        public = (re.search(r'#define NET_OFFICIAL_LOBBY_HOST "([^"]+)"', net_h).group(1) + ':' +
                  re.search(r'#define NET_OFFICIAL_LOBBY_PORT (\d+)', net_h).group(1))
        block = net_h[net_h.index('#define NET_REGION_TABLE'):net_h.index('#define NET_REGION_COUNT')]
        game = [(i, n, public if l == 'NET_OFFICIAL_LOBBY' else l.strip('"'))
                for i, n, l in re.findall(r'\{"([^"]+)", "([^"]+)", ("[^"]+"|NET_OFFICIAL_LOBBY)\}', block)]
        self.assertEqual(len(game), int(re.search(r'#define NET_REGION_COUNT (\d+)', net_h).group(1)))
        self.assertGreaterEqual(len(game), 2)
        self.assertEqual(game[0], ('eu', 'EU', public), 'the first region is the fallback: the official lobby\'s default')
        self.assertEqual(len({i for i, _n, _l in game}), len(game))
        self.assertEqual(len({l for _i, _n, l in game}), len(game))
        for rid, _name, lobby in game:   # (ids as the file says them; lobbies by DNS name, never an address in numbers)
            self.assertRegex(rid, r'^[a-z][a-z0-9-]*$')
            self.assertNotEqual(rid, 'auto')
            self.assertRegex(lobby, r'^(?=.*[a-z])[a-z0-9-]+\.lobby\.opensmashultimate\.com:39421$')
        core = read(ROOT / 'OpenSmash.Core' / 'ServerRegion.cs')
        launcher = [(i, n, public if l == 'OfficialLobby.Default' else l.strip('"'))
                    for i, n, l in re.findall(r'new ServerRegion\("([^"]+)", "([^"]+)", ("[^"]+"|OfficialLobby\.Default)\)', core)]
        self.assertEqual(launcher, game, 'OpenSmash.Core/ServerRegion.cs')
        import sys
        sys.path.insert(0, str(ROOT / 'tools' / 'weblauncher'))
        import server_region
        self.assertEqual(list(server_region.REGIONS), game, 'tools/weblauncher/server_region.py')
        ps1 = read(ROOT / 'tools' / 'launcher.ps1')
        self.assertEqual(re.findall(r"@\{ Id = '([^']+)'; Label = '([^']+)'; Lobby = '([^']+)' \}", ps1), game, 'tools/launcher.ps1')
        # the files, and Auto's rule
        self.assertIn('#define NET_REGION_FILE "config/server_region.txt"', net_h)
        self.assertIn('#define NET_REGION_AUTO_FILE "config/server_region_auto.txt"', net_h)
        self.assertIn('SettingFile = "server_region.txt", AutoFile = "server_region_auto.txt"', core)
        self.assertEqual((server_region.SETTING_FILE, server_region.AUTO_FILE), ('server_region.txt', 'server_region_auto.txt'))
        keep = int(re.search(r'#define NET_REGION_KEEP_MS (\d+)', net_h).group(1))
        self.assertIn(f'KeepMarginMs = {keep};', core)
        self.assertEqual(server_region.KEEP_MARGIN_MS, keep)
        self.assertEqual(self.table[('server_region.txt', '')], 'auto')
        self.assertIn('return net_region_index(word);   /* ("auto", nothing, a word that is no region: auto) */', read(RUNTIME / 'net_region.c'))
        choices = read(LAUNCHER / 'SettingDefaults.cs')
        # (the launchers' list: the regions themselves, Europe and North America East; "auto" stays the game's default in the file,
        # shown as the region it plays on - OpenSmash.Core/OnlineSettings.cs RegionShown)
        self.assertIn('["region"] = OpenSmash.Core.ServerRegion.All.Select(r => r.Id).ToArray()', choices)
        # players are told that regions do not see each other, where the region is chosen
        told = 'Players on another region are not listed.'
        self.assertIn(told, self.menu_c)
        self.assertIn(told, read(LAUNCHER / 'SettingCatalog.cs'))   # (both launchers' help lines)
        self.assertIn(told, read(ROOT / 'tools' / 'weblauncher' / 'ui' / 'index.html'))
        self.assertIn(told, ps1)
        for name in ('net_region.c', 'net.h'):   # (no address in numbers)
            self.assertNotRegex(read(RUNTIME / name), r'"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}')

    def test_lobby_choices(self):
        """The lobby lines the game's menu writes are exactly the launcher's choices (private and custom carry an address)."""
        save = self.menu_c[self.menu_c.index('static void net_save_server(void)'):]
        save = save[:save.index('\n}\n')]
        written = set(re.findall(r'snprintf\(line, sizeof line, "(\w+)"\)', save))
        self.assertEqual(written, {'off', 'lan', 'auto'})   # (no 'eos': Epic Online Services, gone in 0.5.0)
        as_choice = {'off': 'offline'}
        self.assertIn('"host%s%s"', save)   # (host carries an optional room name)
        self.assertEqual({as_choice.get(w, w) for w in written} | {'private', 'custom', 'host'}, set(self.choices['lobby']))
        modes = re.search(r'enum \{ NET_PUBLIC, (.*?), NET_MODE_COUNT \}', self.menu_c).group(1)
        self.assertEqual(len(modes.split(',')) + 1, len(self.choices['lobby']), 'one launcher choice per game menu choice')

    def test_lists(self):
        def body(name):
            start = self.display_c.index(f'static void parse_{name}(')
            return self.display_c[start:self.display_c.index('\n}\n', start)]
        parse = {k: re.findall(r'!_stricmp\(v, "(\w+)"\)', body(k)) for k in ('window', 'pacing')}
        self.assertEqual(parse['window'], self.choices['window'])
        self.assertEqual(parse['pacing'], self.choices['pacing'])
        scales = re.search(r'SCALES\[\] = \{([^}]*)\}', self.menu_c).group(1)
        self.assertEqual(re.findall(r'"([^"]+)"', scales), self.choices['render_scale'])
        sizes = re.search(r'SIZES\[\]\[2\] = \{(.*?)\};', self.menu_c).group(1)
        self.assertEqual([f'{w}x{h}' for w, h in re.findall(r'\{(\d+), (\d+)\}', sizes)], self.choices['window_size'])
        names = re.search(r'renderer_name\(int r\) \{ return (.*?); \}', self.renderer_h).group(1)
        self.assertEqual(set(re.findall(r'"(\w+)"', names)) | {self.renderer_default}, set(self.choices['renderer']))

    def test_menu_settings(self):
        """The in-game menu's own settings the launchers show too (SettingDefaults.MenuTable): the same defaults, files and
        lists as runtime/gpu_menu.c, gpu_display.c, language.h and hle_online_delay.c."""
        text = read(LAUNCHER / 'SettingDefaults.cs')
        block = text[text.index('MenuTable ='):text.index('};', text.index('MenuTable ='))]
        menu = {(f, k): d for f, _s, k, d in re.findall(r'\("([^"]+)", "([^"]*)", "([^"]*)", "([^"]*)"\)', block)}
        # show_advanced: off unless display.ini says 1, the same key the Display page's switch writes
        self.assertIn('settings_ini_get(display_ini_path(), NULL, "show_advanced", sa, sizeof sa) && atoi(sa) == 1', self.menu_c)
        self.assertIn('set_display("show_advanced", show_advanced ? "1" : "0")', self.menu_c)
        self.assertEqual(menu[('display.ini', 'show_advanced')], '0')
        self.assertEqual(self.choices['show_advanced'], ['0', '1'])
        # the launchers hide the same rows the Display page hides (those the launchers have)
        rare = re.search(r'int rare = (.*?);', self.menu_c, re.S).group(1)
        rare_ids = set(re.findall(r'R_\w+', rare))
        advanced = re.findall(r'"(\w+)"', re.search(r'AdvancedKeys = \{([^}]*)\}', text).group(1))
        as_row = {'gpu': 'R_GPU', 'overlay': 'R_OVERLAY', 'hide_cursor': 'R_CURSOR'}
        self.assertEqual({as_row[k] for k in advanced}, rare_ids & set(as_row.values()))
        # aspect: gpu_display.c's starting value, gpu_menu.c's list
        self.assertRegex(self.display_c, r'\} cfg = \{[^;]*RENDERER_DEFAULT, "%s"' % re.escape(self.table[('display.ini', 'aspect')]))
        shapes = re.search(r'SHAPES\[\] = \{([^}]*)\}', self.menu_c).group(1)
        self.assertEqual(re.findall(r'"([^"]+)"', shapes), self.choices['aspect'])
        # language: auto, then language.h's codes; display.ini's language key
        codes = re.search(r'LANGUAGE_CODES\[\] = \{(.*?)\};', read(RUNTIME / 'language.h'), re.S).group(1)
        self.assertEqual(['auto'] + re.findall(r'"([^"]+)"', codes), self.choices['language'])
        self.assertIn('set_display("language", i < 0 ? "auto" : LANGUAGE_CODES[i])', self.menu_c)
        self.assertEqual(menu[('display.ini', 'language')], 'auto')
        labels = re.search(r'LanguageLabels =\s*\{(.*?)\};', text, re.S).group(1)
        self.assertEqual(len(re.findall(r'"[^"]+"', labels)), len(self.choices['language']))
        # the online input delay: online_delay.txt, auto or 0 to DELAY_MAX
        self.assertIn('online_delay.txt', read(RUNTIME / 'config_folder.h'))
        delay_c = read(RUNTIME / 'hle_online_delay.c')
        top = int(re.search(r'#define DELAY_MAX (\d+)', delay_c).group(1))
        self.assertEqual(int(re.search(r'OnlineDelayMax = (\d+);', text).group(1)), top)
        self.assertIn(f'if (d > {top})', self.menu_c)
        self.assertIn('d < 0 ? "auto" : v', self.menu_c)
        self.assertEqual(menu[('online_delay.txt', '')], 'auto')
        # none of them is in the game's default display.ini: a missing key is the menu's default
        for (f, key) in menu:
            if f == 'display.ini':
                self.assertNotIn(key, self.display_ini, f'{key}: in the default display.ini, belongs in Table')

    def test_launcher_reads_through_the_table(self):
        """ReadSettings and WriteSettingsFiles take a missing value from SettingDefaults, not literals of their own."""
        form = read(LAUNCHER / 'LauncherForm.cs')
        read_block = form[form.index('        void ReadSettings()'):form.index('        bool SettingOn(')]
        write_block = form[form.index('        void WriteSettingsFiles()'):form.index('        bool SaveGameSettings()')]
        for block in (read_block, write_block):
            self.assertNotRegex(block, r'\?\? "(?:windowed|1280|720|clock|1|auto|100)"')
            self.assertNotRegex(block, r'\("(?:window|pacing|volume|renderer)", "[^"]+"\)')
        self.assertIn('SettingDefaults.Of(', read_block)

    def test_pad_names(self):
        prof = read(LAUNCHER / 'PadProfile.cs')
        buttons = re.findall(r'"(\w+)"', re.search(r'Buttons = \{([^}]*)\}', prof).group(1))
        sources = re.findall(r'"(\w+)"', re.search(r'Sources = \{([^}]*)\}', prof).group(1))
        npad = re.findall(r'"(\w+)"', re.search(r'NPAD_BUTTON_NAMES\[16\] = \{([^}]*)\}', self.pad_c).group(1))
        raw = re.findall(r'"(\w+)"', re.search(r'RAW_BUTTON_NAMES\[RB_COUNT\] = \{([^}]*)\}', self.pad_c).group(1))
        self.assertEqual(sorted(buttons), sorted(npad))
        self.assertEqual(sources, raw + ['lefttrigger', 'righttrigger'])
        self.assertIn('"lefttrigger"', self.pad_c)
        self.assertIn('"righttrigger"', self.pad_c)


if __name__ == '__main__':
    unittest.main()
