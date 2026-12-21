"""OpenSmash.Launcher/SettingCatalog.cs: every row of the launchers' Settings page (its tab, name, help line and choices),
read by both launchers (OpenSmash.Launcher/LauncherForm.cs and OpenSmash.Avalonia/Visuals/SettingsDefinitions.cs). Checks
that the launchers build their rows from it rather than lists of their own, and that a row the game's settings menu
(Esc, runtime/gpu_menu.c) has too is named as the game names it. Text only: runs anywhere."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parent.parent
CATALOG = ROOT / 'OpenSmash.Launcher' / 'SettingCatalog.cs'
WINFORMS = ROOT / 'OpenSmash.Launcher' / 'LauncherForm.cs'
AVALONIA = ROOT / 'OpenSmash.Avalonia' / 'Visuals' / 'SettingsDefinitions.cs'

# Rows the launchers name more plainly than the game's menu does (2026-12-19: short names asked for). Listed so a
# difference is a choice, not drift; the game's menu could take the launchers' names.
NAMED_OTHERWISE = {
    'window': 'Window',
    'overlay': 'Frame rate in the corner',
    'hide_cursor': 'Hide the mouse pointer',
    'lobby': 'Play online in',
    'server': 'Server',
    'keyboard_player': 'Keyboard plays as',
    'background': 'Pads when not focused',
    'pads': 'Open controllers.ini',
}


def read(path):
    return path.read_text(encoding='utf-8-sig')


def field(row, name):
    m = re.search(name + r' = "((?:[^"\\]|\\.)*)"', row)
    return m.group(1) if m else None


def catalog_rows():
    text = read(CATALOG)
    block = text[text.index('SettingSpec[] All ='):text.index('};', text.index('SettingSpec[] All ='))]
    rows = re.split(r'\n\s*new\(\) \{', block)[1:]
    return [{
        'key': field(r, 'Key'), 'tab': field(r, 'Tab'), 'label': field(r, 'Label'), 'game': field(r, 'GameLabel'),
        'help': field(r, 'Help'), 'text': r, 'in': (re.search(r'In = SettingLaunchers\.(\w+)', r) or [None, 'Both'])[1],
    } for r in rows]


class SettingCatalogTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.rows = catalog_rows()
        cls.text = read(CATALOG)
        cls.menu_c = read(ROOT / 'runtime' / 'gpu_menu.c')

    def test_rows_are_read(self):
        self.assertGreaterEqual(len(self.rows), 25)   # (29 since the Theme tab became one row, 2026-12-19)
        keys = [r['key'] for r in self.rows]
        self.assertEqual(len(keys), len(set(keys)), 'one row a key')
        tabs = re.findall(r'"([^"]+)"', re.search(r'Tabs = \{([^}]*)\}', self.text).group(1))   # (tab names may have spaces: "Display & Graphics")
        for r in self.rows:
            with self.subTest(key=r['key']):
                self.assertIn(r['tab'], tabs)
                self.assertTrue(r['label'])
                self.assertIn(r['in'], ('Both', 'WinForms', 'Avalonia'))

    def test_wording_is_short(self):
        """Names, help lines and choices stay short, and a help line never just repeats its row's name. Most rows
        have none (2026-12-19: a help line only where it says something the name can't)."""
        self.assertLessEqual(sum(1 for r in self.rows if r['help']), 10)
        for r in self.rows:
            with self.subTest(key=r['key']):
                self.assertLessEqual(len(r['label']), 30)
                self.assertLessEqual(len(r['help'] or ''), 72)   # (one line at the launchers' 1440 x 810)
                self.assertNotIn(r['label'].lower(), (r['help'] or '').lower())
                for block in re.findall(r'Labels = new\[\] \{([^}]*)\}', r['text']):
                    for choice in re.findall(r'"([^"]*)"', block):
                        self.assertLessEqual(len(choice), 24, choice)

    def test_game_names(self):
        """A row the game's menu has too is named as the game names it (or is listed in NAMED_OTHERWISE)."""
        menu_labels = set(re.findall(r'\badd\(R_\w+, [^,]+, [^,]+, "([^"]+)"', self.menu_c))
        self.assertIn('Frame rate in the corner', menu_labels)
        for r in self.rows:
            if r['game'] is None:
                continue
            with self.subTest(key=r['key']):
                self.assertIn(r['game'], menu_labels, 'runtime/gpu_menu.c has no row of that name')
                if r['key'] in NAMED_OTHERWISE:
                    self.assertEqual(NAMED_OTHERWISE[r['key']], r['game'])
                else:
                    self.assertEqual(r['label'], r['game'], 'named as in the game menu')
        # (no launcher row may take a name the game uses for another setting: "Frame rate" is 60/120/240 there)
        game_of = {r['game'] for r in self.rows if r['game']}
        for r in self.rows:
            if r['game'] is None:
                with self.subTest(key=r['key']):
                    self.assertTrue(r['label'] not in menu_labels or r['label'] in game_of, r['label'])

    def test_lists_come_from_setting_defaults(self):
        """The lists the game reads (checked against the runtime: test_launcher_defaults.py) are SettingDefaults.Choices."""
        choices = set(re.findall(r'\["(\w+)"\] = ', read(ROOT / 'OpenSmash.Launcher' / 'SettingDefaults.cs')))
        by_key = {r['key']: r for r in self.rows}
        for key in choices - {'show_advanced'}:   # (the in-game Display page's switch: the launchers show every row, no switch)
            with self.subTest(key=key):
                self.assertIn(f'Values = SettingDefaults.Choices["{key}"]', by_key[key]['text'])

    def test_launchers_build_from_the_catalog(self):
        keys = {r['key'] for r in self.rows}
        for path, which in ((WINFORMS, 'WinForms'), (AVALONIA, 'Avalonia')):
            text = read(path)
            with self.subTest(launcher=which):
                self.assertIn(f'SettingCatalog.For(SettingLaunchers.{which}).Select(SettingRow)', text)
                self.assertIn(f'SettingCatalog.Keys(tab, SettingLaunchers.{which})', text)
                own = set(re.findall(r'new Setting \{ Key = "(\w+)"', text))
                self.assertFalse(own & keys, 'a row of its own for a catalog key: ' + ', '.join(sorted(own & keys)))
                self.assertNotRegex(text, r'SettingKeys = new\[\] \{', 'tab rows come from the catalog')
        for path in (ROOT / 'OpenSmash.Launcher' / 'LauncherForm.Paint.cs', ROOT / 'OpenSmash.Avalonia' / 'Visuals' / 'DetailsArtwork.cs'):
            with self.subTest(path=path.name):
                self.assertNotIn('Dictionary<string, string> SettingInfo', read(path), 'help lines come from the catalog')
        self.assertIn('Include="../OpenSmash.Launcher/SettingCatalog.cs"', read(ROOT / 'OpenSmash.Avalonia' / 'OpenSmash.csproj'))


if __name__ == '__main__':
    unittest.main()
