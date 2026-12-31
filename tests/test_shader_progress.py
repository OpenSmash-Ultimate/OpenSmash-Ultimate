"""Prepare Shaders' progress (tools/shader_aot.py): shaderaot's "progress <done> <of>" lines from
every part, shown as one bar with the time left. No compiler run; made-up lines."""
from pathlib import Path
import io
import re
import sys
import types
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import shader_aot as S  # noqa: E402


class Out(io.StringIO):
    def __init__(self, tty):
        super().__init__()
        self.tty = tty

    def isatty(self):
        return self.tty


class ProgressTests(unittest.TestCase):
    def test_marker_says_when_spirv_was_made(self):
        self.assertEqual(S.marker_text(10, None), 'version 10\n')
        self.assertIn('\nspirv g1001.01100600\n', S.marker_text(10, 'g1001.01100600'))
        # (this version's names: an older version's SPIR-V is not enough. The launchers ask --state, which holds these versions)
        for rel in ('OpenSmash.Launcher/LauncherForm.ShaderGate.cs', 'OpenSmash.Avalonia/MainWindow.ShaderGate.cs'):
            self.assertIn('"--state"', (ROOT / rel).read_text(encoding='utf-8'))
        names = dict(S.state_parts(ROOT, cards=[('1002:73bf', '1')])['files'][0])
        self.assertIn('SHADER_CACHE_SPV_VERSION', names)
        self.assertIn('SHADER_CACHE_DXBC_VERSION', names)

    def test_a_marker_for_other_spirv_names_is_removed(self):
        # (#330 changed g1001 to g1002; the launcher's "\nspirv " check let the stale cache count as prepared)
        import tempfile
        with tempfile.TemporaryDirectory() as root:
            marker = Path(root, 'dump', 'shadercache', 'complete.txt')
            marker.parent.mkdir(parents=True)
            said = []
            for text, expected, removed in (('version 10\nspirv g1002.01100600\n', 'g1002.01100600', False),
                                            ('version 10\n', 'g1002.01100600', False),   # (no SPIR-V made: #326's check asks)
                                            ('version 10\nspirv g1001.01100600\n', 'g1002.01100600', True),
                                            ('version 10\nspirv g1002.01100600\n', 'g1002.01110000', True)):   # (a newer glslang)
                marker.write_text(text, encoding='utf-8')
                self.assertEqual(S.forget_stale_marker(root, expected, log=said.append), removed, text)
                self.assertEqual(marker.exists(), not removed)
            self.assertFalse(S.forget_stale_marker(root, 'g1002.01100600', log=said.append))   # (no marker at all)
            self.assertIn('g1001.01100600', said[0])
        # (the header's SPIR-V and DXBC versions are read as the game's file names have them)
        header = (ROOT / 'runtime' / 'gpu_shader_cache.h').read_text(encoding='utf-8')
        self.assertIsNotNone(S.SPV_VERSION.search(header))
        self.assertIsNotNone(S.DXBC_VERSION.search(header))

    def test_dxbc_version_only_bumps_dxbc_cache(self):
        header = (ROOT / 'runtime' / 'gpu_shader_cache.h').read_text(encoding='utf-8')
        self.assertEqual(S.cache_version(), 10)
        self.assertEqual(S.dxbc_version(), 1002)
        spv = S.SPV_VERSION.search(header)
        self.assertEqual(S.cache_version() * 100 + int(spv.group(1)), 1003)
        self.assertEqual(S.marker_text(10, None, 1002), 'version 10\ndxbc v1002\n')
        self.assertEqual(S.marker_text(10, 'g1002.01100600', 1002),
                         'version 10\ndxbc v1002\nspirv g1002.01100600\n')

    def test_the_ink_program_is_optimised_and_named_apart(self):
        # (#823: without fxc's optimiser NVIDIA's driver runs it without writing anything: no ink on the ground)
        header = (ROOT / 'runtime' / 'gpu_shader_cache.h').read_text(encoding='utf-8')
        self.assertIn('!strcmp(name, SHADER_INK_NAME) ? D3DCOMPILE_OPTIMIZATION_LEVEL0', header)
        key = re.search(r'#define SHADER_INK_HASH 0x([0-9a-f]{16})ull', header).group(1)
        salt = re.search(r'#define SHADER_INK_SALT 0x([0-9A-F]{16})ull', header).group(1).lower()
        listed = [line for line in (ROOT / 'media' / 'shader_prewarm.txt').read_text(encoding='utf-8').split() if key in line]
        self.assertEqual(listed, [f'cs_{key}_00000000_{salt}'])   # (the name the game gives it: the older one is never read)

    def test_parse(self):
        self.assertEqual(S.parse_progress('progress 16 11601\n'), (16, 11601))
        self.assertIsNone(S.parse_progress('part 0/4: 11596 keys; ...'))
        self.assertIsNone(S.parse_progress('vs_0123: fxc failed: progress 1 2'))

    def test_time_left(self):
        self.assertEqual(S.time_left(30), 'under a minute left')
        self.assertEqual(S.time_left(25 * 60), 'about 25 min left')
        self.assertEqual(S.time_left(100 * 60), 'about 1 h 40 min left')

    def test_bar(self):
        self.assertEqual(S.progress_text(0, 3081), '[------------------------------]   0%  0 of 3,081 shaders')
        self.assertEqual(S.progress_text(1540, 3081, rate=2.0),
                         '[##############----------------]  50%  1,540 of 3,081 shaders, about 13 min left')
        self.assertEqual(S.progress_text(3081, 3081, rate=2.0), '[##############################] 100%  3,081 of 3,081 shaders')

    def test_bar_by_work(self):
        # 1 % of the shaders but a quarter of the work (the queue's longest compiles first): the
        # share and the time left go by the work, the count is still said.
        self.assertEqual(S.progress_text(650, 65000, rate=12.0, work=(118_000.0, 472_000.0)),
                         '[#######-----------------------]  25%  650 of 65,000 shaders, about 8 h 12 min left')
        self.assertEqual(S.progress_text(650, 65000, rate=12.0, work=(0.0, 0.0)),   # (no weights: by count)
                         '[------------------------------]   1%  650 of 65,000 shaders, about 1 h 29 min left')

    def test_time_left_from_a_front_loaded_queue(self):
        # The queue's 14 workers spend the first 5 minutes on 1 % of the shaders that are a quarter
        # of the work (in units of one worker's milliseconds): the time left is the other three
        # quarters at the pace so far, not the count at the count's pace (which said 8 hours).
        show = S.Progress(Out(tty=False), window=None)
        show([(0, 65000)], now=0, work=(0.0, 480 * 60_000.0))
        show([(650, 65000)], now=300, work=(120 * 60_000.0, 480 * 60_000.0))
        self.assertTrue(show.out.getvalue().splitlines()[-1].endswith('25%  650 of 65,000 shaders, about 15 min left'))

    def test_no_time_left_from_the_first_few(self):
        """(one shader after half a minute: "about 612 h left")"""
        def said(done, now, work=None):
            show = S.Progress(Out(tty=False), window=None)
            show([(5, 65000)], now=0, work=work and (0.0, work[1]))
            show([(done, 65000)], now=now, work=work)
            return show.out.getvalue().splitlines()[-1]
        self.assertTrue(said(6, 34).endswith('6 of 65,000 shaders, estimating the time left'))
        self.assertTrue(said(104, 34).endswith('estimating the time left'))
        self.assertTrue(said(1000, 5).endswith('estimating the time left'))
        self.assertTrue(said(105, 34).endswith('about 6 h 08 min left'))
        self.assertTrue(said(9, 60, (2.0, 100.0)).endswith('about 49 min left'))   # (four, but the longest: they are work enough)

    def test_log_lines_every_percent(self):
        out = Out(tty=False)
        show = S.Progress(out)
        show([(0, None), (0, None)], now=0)          # (the parts translating)
        show([(0, None), (0, None)], now=1)
        for t in range(0, 101):                       # 1 % a second, of 2 x 500
            show([(5 * t, 500), (5 * t, 500)], now=10 + t)
        show([(500, 500), (500, 500)], now=111, final=True)
        lines = out.getvalue().splitlines()
        self.assertEqual(lines[0], 'getting ready: translating the vertex programs...')
        self.assertEqual(len([l for l in lines if 'getting ready' in l]), 1)
        self.assertEqual(len(lines), 1 + 101)         # (0 % with the total, then every 1 %; the last not twice)
        self.assertEqual(lines[1], '[------------------------------]   0%  0 of 1,000 shaders')
        self.assertIn('  50%  500 of 1,000 shaders, about 1 min left', lines[51])
        self.assertTrue(lines[-1].endswith('100%  1,000 of 1,000 shaders'))

    def test_console_draws_over_one_line(self):
        out = Out(tty=True)
        show = S.Progress(out)
        show([(0, 100)], now=0)
        show([(50, 100)], now=20)
        show([(100, 100)], now=40, final=True)
        text = out.getvalue()
        self.assertEqual(text.count('\n'), 1)        # (one line, ended at the last)
        self.assertEqual(text.count('\r'), 3)

    def test_time_left_goes_by_the_recent_pace(self):
        show = S.Progress(Out(tty=False))
        for t in range(0, 301):                       # 1 shader a second for 300 s, then 10 a second
            show.rate(t, t)
        for t in range(301, 401):
            rate = show.rate(t, 300 + 10 * (t - 300))
        self.assertGreater(rate, 8)                   # (the last 2 minutes', not the average since the start)
        since_start = S.Progress(Out(tty=False), window=None)
        for t in range(0, 301):
            since_start.rate(t, t)
        for t in range(301, 401):
            rate = since_start.rate(t, 300 + 10 * (t - 300))
        self.assertAlmostEqual(rate, 1300 / 400)      # (the queue's: the average since the start)

    def test_summary(self):
        lines = ['part 0/2: 100 keys; 90 compiled, 8 already cached, 1 with jump tables (left out), 1 fxc failures, 0 not translated',
                 'part 1/2: 200 keys; 150 compiled, 50 already cached, 0 with jump tables (left out), 0 fxc failures, 2 not translated']
        totals = S.totals_from_parts(lines)
        self.assertEqual(S.summary(totals), '300 shaders: 240 compiled, 58 already there, 1 left out (jump tables), '
                                            '1 that fxc could not compile, 2 not translated')
        self.assertIsNone(S.totals_from_parts(['something else']))
        self.assertEqual(S.summary({'keys': 3, 'compiled': 1, 'missing': 1, 'died': 1}),
                         '3 shaders: 1 compiled, 0 already there, 0 left out (jump tables), 0 that fxc could not compile, '
                         '0 not translated (1 not in the pack, 1 lost when a worker stopped)')

    def test_a_log_line_while_the_first_percent_of_work_is_done(self):
        # 2026-11-11: "stuck at 0/65189". The queue starts with its longest compiles, and by work
        # its first percent took a 4-core PC many minutes: no line came after "0 of 65,189", so
        # the launcher's bar (which reads the count) never moved. A line now comes at least every
        # LOG_EVERY seconds the count has moved, still at 0 % of the work.
        out = Out(tty=False)
        show = S.Progress(out, window=None)
        of, work_of = 65189, 28_000_000.0
        for t in range(0, 61):                         # one shader done a second, a minute: 0.2 % of the work
            show([(t, of)], now=t, work=(t * 1000.0, work_of))
        lines = out.getvalue().splitlines()
        self.assertEqual(lines[0], '[------------------------------]   0%  0 of 65,189 shaders')
        self.assertEqual(len(lines), 1 + 60 // int(S.Progress.LOG_EVERY))
        self.assertTrue(lines[1].endswith('0%  5 of 65,189 shaders, estimating the time left'), lines[1])
        self.assertIn('60 of 65,189 shaders', lines[-1])
        show([(60, of)], now=200, work=(60_000.0, work_of))   # (nothing done meanwhile: no line)
        self.assertEqual(len(out.getvalue().splitlines()), len(lines))

    def test_the_launchers_pattern_reads_every_line(self):
        # OpenSmash.Launcher/LauncherForm.cs NoteShaderLine: ([\d,]+)\s+of\s+([\d,]+)\s+shaders(?:,\s*(.+))?$
        import re
        pattern = re.compile(r'([\d,]+)\s+of\s+([\d,]+)\s+shaders(?:,\s*(.+))?$', re.I)
        out = Out(tty=False)
        show = S.Progress(out, window=None)
        for t in range(0, 40):
            show([(3 * t, 65189)], now=t, work=(3000.0 * t, 28_000_000.0))
        counts = [int(pattern.search(l).group(1).replace(',', '')) for l in out.getvalue().splitlines()]
        self.assertEqual(counts[0], 0)
        self.assertGreater(counts[-1], 100)
        self.assertEqual(counts, sorted(counts))

    def test_after_an_install_the_shaders_come_before_a_message(self):
        """Linux: AskShaders starts nothing while a message is open, so the one on unconfirmed game files comes after it."""
        window = (ROOT / 'OpenSmash.Avalonia' / 'MainWindow.cs').read_text(encoding='utf-8')
        self.assertLess(0, window.index('_=AskShaders();'))
        self.assertLess(window.index('_=AskShaders();'), window.index('Surface.SayUnconfirmed();'))

    def test_follow(self):
        def proc(lines):
            return types.SimpleNamespace(stderr=io.StringIO(''.join(l + '\n' for l in lines)), wait=lambda: 0)
        procs = [proc(['progress 0 20', 'progress 16 20', 'vs_1: fxc failed: x', 'progress 20 20', 'part 0/2: done']),
                 proc(['progress 0 10', 'progress 10 10', 'part 1/2: done'])]
        seen = []
        last = S.follow(procs, lambda state, final=False: seen.append((list(state), final)), every=0.01)
        self.assertEqual(sorted(last), ['part 0/2: done', 'part 1/2: done'])
        self.assertEqual(seen[-1], ([(20, 20), (10, 10)], True))


if __name__ == '__main__':
    unittest.main()
