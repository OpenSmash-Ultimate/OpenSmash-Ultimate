"""A plugin's offline web page that is a list of switches (runtime/hle_web_picks.c: HDR's custom game modes, as
hle_applet.c shows them on the settings menu's page of switches), through tools/dev/webpickstest.c: what is read from
the page and the script beside it, and the URL the page would have gone to. Made-up pages written in the shape
HDR 0.50's gamemodes.html and toggles.js have; no plugin files. Skipped where there is no clang."""
from pathlib import Path
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

if os.name == 'nt':
    HAVE_CLANG = os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None
else:
    HAVE_CLANG = shutil.which('clang') is not None

PAGE = """<!DOCTYPE html><html><head><title>Menu</title></head><body>
<div class="l-header"><a id="ret-button" href="http://localhost/"></a>
  <div class="breadcrumb-list f-u-bold"><p>
    <span data-msgid="x" style="
      color: white;
    " id="test"
    >Made-up Modes</span
  ></p></div></div>
<div class="main" id="list">
  <button onclick="saveAndExit()" onfocus="textFocus('')"><h2>Play!</h2></button>
  <button onclick="toggle('alpha', this, 'alpha')" onfocus="updatePreview('p.png'); textFocus('First one.\\nOn two lines!')">
    <img id="alpha" style="display: none" src="check.svg" /><h2>Alpha Mode</h2></button>
  <button onclick="toggle('beta', this, 'beta')" onfocus="textFocus('It\\'s the second.')"><h2>Beta</h2></button>
  <button onclick="toggle('todo4', this, 'todo4')" onfocus="textFocus('TODO')"><h2>TODO 4</h2></button>
  <button onclick="toggle('gamma', this, 'gamma')" onfocus="textFocus('Third.')"><h2>TODO later</h2></button>
  <button onclick="toggle('beta', this, 'beta')" onfocus="textFocus('Again.')"><h2>Beta again</h2></button>
  <button onclick="toggle('delta', this, 'delta')" onfocus="textFocus('Fourth.')"><h2>Delta</h2></button>
</div></body></html>
"""

SCRIPT = """const maxModes = 2;
var selectedOverhaul = '';
const overhauls = [
  { id: '', name: 'Pick an overhaul', desc: 'Click to cycle.', image: 'p.png' },
  { id: 'big', name: 'Big Mode', desc: 'Everything is big.', image: 'p.png' },
  { id: 'small', name: "Small Mode", desc: 'Everything is small.', image: 'p.png' }
];
"""


@unittest.skipUnless(HAVE_CLANG, 'needs clang (Windows: clang-cl, deps\\llvm or Visual Studio\'s C++ Clang tools)')
class WebPicksTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp()
        src = [str(ROOT / 'tools' / 'dev' / 'webpickstest.c'), str(ROOT / 'runtime' / 'hle_web_picks.c')]
        if os.name == 'nt':
            cls.exe = os.path.join(cls.dir, 'webpickstest.exe')
            cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, *src, '/Fe' + cls.exe, '/Fo' + cls.dir + os.sep,
                   '/link', *cc.LINK_OPTIONS]
        else:
            cls.exe = os.path.join(cls.dir, 'webpickstest')
            cmd = ['clang', '-O1', '-I', str(ROOT / 'runtime'), *src, '-o', cls.exe]
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('webpickstest.c did not build:\n' + r.stdout + r.stderr)
        cls.page = os.path.join(cls.dir, 'index.html')
        cls.script = os.path.join(cls.dir, 'toggles.js')
        Path(cls.page).write_text(PAGE, encoding='utf-8')
        Path(cls.script).write_text(SCRIPT, encoding='utf-8')

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.dir, ignore_errors=True)

    def read(self, page=None, script=None, *picks):
        r = subprocess.run([self.exe, page or self.page, script or self.script, *map(str, picks)],
                           capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        lines = r.stdout.splitlines()
        head, title = lines[0].split('|', 1)
        ok, n, ncycle, most = map(int, head.split()[1:])
        toggles = [ln[len('toggle '):].split('|') for ln in lines if ln.startswith('toggle ')]
        cycle = [ln[len('cycle '):].split('|') for ln in lines if ln.startswith('cycle ')]
        url = next((ln[len('url '):] for ln in lines if ln.startswith('url ')), None)
        names = next((ln[len('names '):] for ln in lines if ln.startswith('names ')), None)
        return dict(ok=ok, n=n, ncycle=ncycle, most=most, title=title, toggles=toggles, cycle=cycle, url=url, names=names)

    def test_switches(self):
        """Each switch's id, name and help; the placeholders (an id or a name that starts with "todo") and a repeated
        id left out, in the page's order."""
        got = self.read()
        self.assertEqual(got['ok'], 1)
        self.assertEqual([t[0] for t in got['toggles']], ['alpha', 'beta', 'delta'])
        self.assertEqual(got['toggles'][0], ['alpha', 'Alpha Mode', 'First one. On two lines!'])
        self.assertEqual(got['toggles'][1], ['beta', 'Beta', "It's the second."])

    def test_title_and_maximum(self):
        """The heading, with HDR's "</span" line break in it, and maxModes from the script."""
        got = self.read()
        self.assertEqual(got['title'], 'Made-up Modes')
        self.assertEqual(got['most'], 2)

    def test_overhauls(self):
        """The overhauls in the script's order, "none" (an empty id) first: its name names the row."""
        got = self.read()
        self.assertEqual(got['ncycle'], 3)
        self.assertEqual(got['cycle'][0], ['', 'Pick an overhaul', 'Click to cycle.'])
        self.assertEqual([c[0] for c in got['cycle'][1:]], ['big', 'small'])
        self.assertEqual(got['cycle'][2][1], 'Small Mode')

    def test_without_script(self):
        """No script beside the page: the switches, at most 3 on (HDR 0.50's maximum), no overhaul row."""
        got = self.read(None, '-')
        self.assertEqual((got['ok'], got['n'], got['ncycle'], got['most']), (1, 3, 0, 3))

    def test_other_page(self):
        """A page that is not a list of switches (a plugin's OK dialog): not read as one."""
        other = os.path.join(self.dir, 'dialog.html')
        Path(other).write_text("<button onclick=\"location.href='http://localhost/ok';\">OK</button>", encoding='utf-8')
        self.assertEqual(self.read(other, '-')['ok'], 0)

    def test_urls(self):
        """Play: the overhaul's id first, then the switches on, joined by '-'; nothing on, or backed out: the page's own
        "no modes" URL."""
        self.assertEqual(self.read(None, None, 1, 0, 0, 2)['url'], 'http://localhost/alpha-delta')
        self.assertEqual(self.read(None, None, 1, 2, 1)['url'], 'http://localhost/small-beta')
        self.assertEqual(self.read(None, None, 1, 1)['url'], 'http://localhost/big')
        self.assertEqual(self.read(None, None, 1, 0)['url'], 'http://localhost/')
        self.assertEqual(self.read(None, None, 0, 2, 0, 1)['url'], 'http://localhost/')

    def test_names(self):
        """What the character select shows: the overhaul, then the switches on, by the names the page gives them."""
        self.assertEqual(self.read(None, None, 1, 0, 0, 2)['names'], 'Alpha Mode, Delta')
        self.assertEqual(self.read(None, None, 1, 2, 1)['names'], 'Small Mode, Beta')
        self.assertEqual(self.read(None, None, 1, 0)['names'], '')



@unittest.skipUnless(HAVE_CLANG and os.name == 'nt', 'needs Windows and clang-cl')
class OnlineModesTests(unittest.TestCase):
    def test_off_online(self):
        """HDR's modes are switched off at an online character select and as a networked match is set up: HDR does not tell
        the other game which are on (tools/dev/webmodestest.c: hle_applet.c itself, with a made-up HDR)."""
        with tempfile.TemporaryDirectory() as d:
            exe = os.path.join(d, 'webmodestest.exe')
            src = [str(ROOT / 'tools' / 'dev' / 'webmodestest.c'), str(ROOT / 'runtime' / 'hle_web_picks.c')]
            r = subprocess.run([cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, *src, '/Fe' + exe, '/Fo' + d + os.sep,
                                '/link', *cc.LINK_OPTIONS, 'user32.lib'], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            page = Path(d, 'skyline', 'sd', 'atmosphere', 'contents', '01006A800016E000', 'manual_html', 'html-document', 'made.htdocs')
            page.mkdir(parents=True)
            Path(d, 'modules').mkdir()
            (page / 'index.html').write_text(PAGE, encoding='utf-8')
            (page / 'toggles.js').write_text(SCRIPT, encoding='utf-8')
            env = {k: v for k, v in os.environ.items() if not k.upper().startswith('SSBU_')}
            r = subprocess.run([exe, os.path.join(d, 'modules')], capture_output=True, text=True, timeout=60, env=env)
            self.assertRegex(r.stdout, r'^\d+ checks, 0 failed\n$', r.stdout + r.stderr)

    def test_rollback_agrees(self):
        """hle_applet.c's own hook has hle_rb_core.c's addresses and numbers; and a relay room's match, known as a networked one
        only by rollback, switches them off before its wait for the other game."""
        rb = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        applet = (ROOT / 'runtime' / 'hle_applet.c').read_text(encoding='utf-8')
        for ours, theirs in (('MODES_MELEE_INFO', 'MELEE_INFO'), ('MODES_SET_UP_CALLER', 'MATCH_SETUP_CALLER')):
            at = [re.search(r'#define ' + n + r' (\w+)', t).group(1) for n, t in ((ours, applet), (theirs, rb))]
            self.assertEqual(at[0], at[1])
        modes = [re.search(r'#define ' + n + r' (\d+)', rb).group(1) for n in ('ONLINE_MELEE', 'ARENA_MELEE')]
        self.assertIn('melee == %s || melee == %s ||' % tuple(modes), applet)
        body = rb[rb.index('static void record_before_steps(Cpu *c) {'):]
        armed, off, wait = (body.index(t) for t in ('online_setup(st)', 'web_modes_online(c);', 'net_hello_wait();'))
        self.assertTrue(armed < off < wait)


if __name__ == '__main__':
    unittest.main()
