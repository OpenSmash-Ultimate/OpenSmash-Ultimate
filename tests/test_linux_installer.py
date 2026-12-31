"""The Linux installer (install-opensmash.sh, tools/linux/install_linux.py), the Linux build on a
Linux host (tools/linux/toolchain.py, build_game.py's step 9, recomp.py all --generate-only) and the
launchers of a folder built on Linux. What runs only on Linux is stood in for; no game files."""
from pathlib import Path
import contextlib
import errno
import importlib.util
import io
import json
import os
import re
import runpy
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import types
import unittest
import unittest.mock
import zipfile

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools' / 'linux'))
import install_linux as il  # noqa: E402
sys.path.insert(0, str(ROOT / 'tests'))
from own_toolchain import toolchain_of  # noqa: E402


class UpdateTests(unittest.TestCase):
    def test_source_version(self):
        sha = 'ab' * 20
        self.assertEqual(il.read_source_version(f'{sha.upper()} 2026-10-19\n'), sha)
        self.assertIsNone(il.read_source_version('$Format:%H %cs$\n'))
        self.assertIsNone(il.read_source_version(''))

    def test_decision(self):
        self.assertEqual([il.update_decision(s) for s in ('identical', 'ahead', 'behind', 'diverged', 'odd')],
                         ['current', 'update', 'newer', 'diverged', 'unknown'])

    def test_update_ref_is_the_release(self):
        # (0.5.5's first day: Linux copies took main's e436d79, after the release c1c525e - stale_game C8A6C9FA)
        answers = {}
        api = lambda url: answers[url.rsplit('/repos/', 1)[1]]
        with tempfile.TemporaryDirectory() as root, unittest.mock.patch.object(il, 'api', api):
            answers['OpenSmash-Ultimate/OpenSmash-Ultimate/releases/latest'] = ({'tag_name': 'v0.5.5'}, None)
            self.assertEqual(il.update_ref({}, root), ('v0.5.5', None))
            self.assertEqual(il.update_ref({'OPENSMASH_UPDATE_COMMIT': 'C1' * 20}, root), ('c1' * 20, None))
            self.assertEqual(il.update_ref({'OPENSMASH_UPDATE_CHANNEL': 'main'}, root), ('main', None))
            self.assertEqual(il.update_ref({'SSBU_LINUX_UPDATE_RELEASE': '0'}, root), ('main', None))
            Path(root, 'tools').mkdir()
            Path(root, 'tools', 'update_channel.txt').write_text('main\n')
            self.assertEqual(il.update_ref({}, root), ('main', None))
            Path(root, 'tools', 'update_channel.txt').unlink()
            answers['OpenSmash-Ultimate/OpenSmash-Ultimate/releases/latest'] = (None, (True, 'HTTP 404'))
            self.assertEqual(il.update_ref({}, root), ('main', None))   # (no release yet)
            answers['OpenSmash-Ultimate/OpenSmash-Ultimate/releases/latest'] = (None, (False, 'rate limit'))
            self.assertEqual(il.update_ref({}, root), (None, 'rate limit'))   # (never main when GitHub does not say)

    def test_copy_on_main_goes_to_the_release(self):
        local, release = 'e4' * 20, 'c1' * 20
        answers = {'releases/latest': ({'tag_name': 'v0.5.5'}, None),
                   'commits/v0.5.5': ({'sha': release, 'commit': {'committer': {'date': '2026-12-01T11:00:00Z'}}}, None),
                   f'compare/{local}...{release}': ({'status': 'behind', 'ahead_by': 0, 'commits': []}, None)}
        api = lambda url: answers[url.split('OpenSmash-Ultimate/OpenSmash-Ultimate/', 1)[1]]
        got = []
        a = types.SimpleNamespace(no_update=False, dry_run=False)
        import launcher_fetch as lf
        with unittest.mock.patch.object(il, 'api', api), unittest.mock.patch.object(il, 'local_commit', lambda: local), \
                unittest.mock.patch.object(il, 'update_from_zip', lambda *x: got.append(x) or True), \
                unittest.mock.patch.object(il.os.path, 'isdir', lambda p: False), \
                unittest.mock.patch.object(lf, 'download', lambda url: b'003d' + release.encode() + b' refs/tags/v0.5.5\n'), \
                unittest.mock.patch.dict(il.os.environ, {}, clear=False), contextlib.redirect_stdout(io.StringIO()):
            il.os.environ.pop('OPENSMASH_UPDATE_COMMIT', None)
            il.os.environ.pop('OPENSMASH_UPDATE_CHANNEL', None)
            il.os.environ.pop('SSBU_LINUX_UPDATE_RELEASE', None)
            self.assertTrue(il.step_update(a))
        self.assertEqual(got, [(local, release, '2026-12-01')])

    def test_a_pre_release_never_goes_back(self):
        # (0.6.4-rc.1: the setup of a pre-release's folder put v0.6.3's files over it, "not the release's")
        import launcher_fetch as lf
        lf.AGAIN = (0, 0)   # (asked again at once here)
        old, rc2, rc3, final = 'a3' * 20, 'b2' * 20, 'b3' * 20, 'c4' * 20
        day = {'commit': {'committer': {'date': '2026-12-23T11:00:00Z'}}}

        def run(local, latest, tags, out, up=True):
            name = {c: t for t, c in tags.items()}
            answers = {'releases/latest': ({'tag_name': name[latest]}, None)}
            answers |= {f'commits/{x}': ({'sha': c, **day}, None) for t, c in tags.items() for x in (t, c)}
            order = [old, rc2, rc3, final]
            answers |= {f'compare/{x}...{y}': ({'status': 'ahead' if order.index(y) > order.index(x) else 'behind', 'ahead_by': 1, 'commits': []}, None)
                        for x in order for y in order if x != y}

            def get(url):
                if not up:
                    raise lf.Error('no network')
                if url == lf.REFS:
                    return b''.join(b'003d%s refs/tags/%s\n' % (c.encode(), t.encode()) for t, c in tags.items())
                tag = url.split('/download/')[1].split('/')[0]
                if tag not in out:
                    raise lf.Error(url + ': HTTP Error 404: Not Found')
                return json.dumps({'schema': 1, 'commit': tags[tag]}).encode()
            got, said = [], io.StringIO()
            a = types.SimpleNamespace(no_update=False, dry_run=False)
            with tempfile.TemporaryDirectory() as root, unittest.mock.patch.object(il, 'ROOT', root), \
                    unittest.mock.patch.object(il, 'api', lambda url: answers[url.split('OpenSmash-Ultimate/OpenSmash-Ultimate/', 1)[1]]), \
                    unittest.mock.patch.object(il, 'local_commit', lambda: local), unittest.mock.patch.object(lf, 'download', get), \
                    unittest.mock.patch.object(il, 'update_from_zip', lambda *x: got.append(x[1]) or True), \
                    unittest.mock.patch.dict(il.os.environ, {}, clear=False), contextlib.redirect_stdout(said):
                for v in ('OPENSMASH_UPDATE_COMMIT', 'OPENSMASH_UPDATE_CHANNEL', 'SSBU_LINUX_UPDATE_RELEASE'):
                    il.os.environ.pop(v, None)
                il.step_update(a)
            return got, said.getvalue()
        tags = {'v0.6.3': old, 'v0.6.4-rc.2': rc2, 'test-os-opt.2': 'dd' * 20, 'launcher-main': 'ee' * 20, 'glslang-16.6.0': 'ff' * 20}
        got, said = run(rc2, old, tags, {'v0.6.3', 'v0.6.4-rc.2'})
        self.assertEqual(got, [])
        self.assertIn('test version v0.6.4-rc.2', said)
        self.assertEqual(run(rc2, old, tags, {'v0.6.3'})[0], [])              # (taken back)
        self.assertEqual(run(rc2, old, tags, set(), up=False)[0], [])         # (GitHub not answering)
        self.assertEqual(run(old, old, tags, {'v0.6.3', 'v0.6.4-rc.2'})[0], [])   # (stable: offered nothing)
        more = {**tags, 'v0.6.4-rc.3': rc3}
        self.assertEqual(run(rc2, old, more, {'v0.6.3', 'v0.6.4-rc.2', 'v0.6.4-rc.3'})[0], [rc3])
        self.assertEqual(run(rc2, old, more, {'v0.6.3', 'v0.6.4-rc.2'})[0], [])   # (rc.3 still a draft)
        self.assertEqual(run(rc2, final, {**more, 'v0.6.4': final}, {'v0.6.4', 'v0.6.4-rc.3'})[0], [final])

    def test_launcher_names_the_release_commit(self):
        # (v0.5.7) the Linux/macOS launcher hands the release's commit over (OPENSMASH_UPDATE_COMMIT, as the Windows launcher
        # does): a copy on main after the release (bf59179 after 0.5.6's 7930bdc) goes back to it
        local, release = 'bf' * 20, '79' * 20
        answers = {f'commits/{release}': ({'sha': release, 'commit': {'committer': {'date': '2026-12-01T11:00:00Z'}}}, None),
                   f'compare/{local}...{release}': ({'status': 'behind', 'ahead_by': 0, 'commits': []}, None)}
        api = lambda url: answers[url.split('OpenSmash-Ultimate/OpenSmash-Ultimate/', 1)[1]]
        got, out = [], io.StringIO()
        a = types.SimpleNamespace(no_update=False, dry_run=False)
        with unittest.mock.patch.object(il, 'api', api), unittest.mock.patch.object(il, 'local_commit', lambda: local), \
                unittest.mock.patch.object(il, 'update_from_zip', lambda *x: got.append(x) or True), \
                unittest.mock.patch.object(il.os.path, 'isdir', lambda p: False), \
                unittest.mock.patch.dict(il.os.environ, {'OPENSMASH_UPDATE_COMMIT': release.upper()}, clear=False), \
                contextlib.redirect_stdout(out):
            il.os.environ.pop('OPENSMASH_UPDATE_CHANNEL', None)
            il.os.environ.pop('SSBU_LINUX_UPDATE_RELEASE', None)
            self.assertTrue(il.step_update(a))
        self.assertEqual(got, [(local, release, '2026-12-01')])
        self.assertIn("putting the release's in place", out.getvalue())

    def test_the_api_at_its_limit(self):
        # (0.6.5) GitHub answers this address with 403 for the rest of the hour: the launcher named the commit, so the files are had all the same
        local, release, date = 'bf' * 20, '79' * 20, {'commit': {'committer': {'date': '2026-12-01T11:00:00Z'}}}
        limit, gone = (None, (False, 'HTTP Error 403: rate limit exceeded')), (None, (True, 'HTTP Error 404: Not Found'))
        today = il.time.strftime('%Y-%m-%d')

        def run(commit, answers, local=local, dry=False):
            got, asked, out = [], [], io.StringIO()

            def api(url):
                asked.append(url.split('OpenSmash-Ultimate/OpenSmash-Ultimate/', 1)[1])
                return next(v for k, v in answers.items() if asked[-1].startswith(k))
            with unittest.mock.patch.object(il, 'api', api), unittest.mock.patch.object(il, 'local_commit', lambda: local), \
                    unittest.mock.patch.object(il, 'update_from_zip', lambda *x: got.append(x) or True), \
                    unittest.mock.patch.object(il.os.path, 'isdir', lambda p: False), \
                    unittest.mock.patch.dict(il.os.environ, {'OPENSMASH_UPDATE_COMMIT': commit}, clear=False), contextlib.redirect_stdout(out):
                for v in ('OPENSMASH_UPDATE_CHANNEL', 'SSBU_LINUX_UPDATE_RELEASE'):
                    il.os.environ.pop(v, None)
                done = il.step_update(types.SimpleNamespace(no_update=False, dry_run=dry))
            return done, got, asked
        self.assertEqual(run(release, {'commits/': limit})[:2], (True, [(local, release, today)]))
        self.assertEqual(run(release, {'commits/': ({'sha': release, **date}, None), 'compare/': limit})[:2], (True, [(local, release, '2026-12-01')]))
        self.assertEqual(run(release, {'commits/': limit}, dry=True)[:2], (False, []))
        self.assertEqual(run(release, {}, local=release), (False, [], []))                     # (there already: nothing is asked)
        self.assertEqual(run(release, {'commits/': gone})[:2], (False, []))                    # (GitHub does not know it)
        self.assertEqual(run('', {'releases/latest': limit})[:2], (False, []))                 # (no launcher said which: as before)

    def test_removed_paths(self):
        old = ['a.py', 'tools/gone.py', 'tools/kept.py', '../outside', '/abs', 'c:/x', 'a/../b']
        self.assertEqual(il.removed_paths(old, ['a.py', 'tools/kept.py']), ['tools/gone.py'])

    def test_online_server_merge(self):
        # (the Windows installer's cases: tests/test_installer.py, Merge-OnlineServer)
        head = '# The online lobby\n# host:port, then an optional lobby code\n'
        old, new = head + 'lobby.example:39420\n', head + 'lobby.example:39421\n'
        cases = {
            'untouched': (old, old, new, new),
            'code added': (head + 'lobby.example:39420 FRIENDS\n', old, new, head + 'lobby.example:39421 FRIENDS\n'),
            'code, CRLF': ((head + 'lobby.example:39420   FRIENDS\n').replace('\n', '\r\n'), old, new, head + 'lobby.example:39421 FRIENDS\n'),
            'own lobby': (head + 'my.server:5000\n', old, new, head + 'my.server:5000\n'),
            'off': (head + 'off\n', old, new, head + 'off\n'),
            'comment only': ('# mine\n' + head + 'lobby.example:39420\n', old, new, new),
            'old unknown': (head + 'lobby.example:39420 FRIENDS\n', None, new, head + 'lobby.example:39420 FRIENDS\n'),
            'no file': (None, old, new, new),
            'same as new': (new, old, new, new),
        }
        for k, (local, was, now, want) in cases.items():
            self.assertEqual(il.merge_online_server(local, was, now).replace('\r\n', '\n'), want, k)


class NeverOlderFilesTests(unittest.TestCase):
    def test_update_never_puts_an_older_version_back(self):
        # (0.6.3's launcher in a folder of 0.6.4 not released yet asked for 0.6.3: 274 files replaced, 245 removed)
        for theirs, want in ((None, False), ("0.6.3\n", False), ("0.6.4\n", True), ("0.6.5\n", True)):
            with self.subTest(theirs=theirs), tempfile.TemporaryDirectory() as root:
                os.makedirs(os.path.join(root, "tools"))
                for name, text in (("recomp.py", "mine"), ("release_version.txt", "0.6.4\n"), ("source_version.txt", "a" * 40 + "\n")):
                    with open(os.path.join(root, "tools", name), "w", newline="\n") as f:
                        f.write(text)

                def download(_url, to, _what):
                    os.makedirs(os.path.dirname(to))
                    with zipfile.ZipFile(to, "w") as z:
                        z.writestr("OpenSmash-x/", "")
                        z.writestr("OpenSmash-x/tools/recomp.py", "theirs")
                        if theirs:
                            z.writestr("OpenSmash-x/tools/release_version.txt", theirs)
                said = []
                with unittest.mock.patch.object(il, 'ROOT', root), unittest.mock.patch.object(il, 'DEPS', os.path.join(root, "deps")), \
                        unittest.mock.patch.object(il, 'download', download), unittest.mock.patch.object(il, 'info', said.append), \
                        unittest.mock.patch.object(il, 'api', lambda _u: (None, (0, "no"))), \
                        unittest.mock.patch.object(il, 'http', lambda _u: (404, None, "no")):
                    self.assertEqual(il.update_from_zip("a" * 40, "b" * 40, "2026-12-26"), want)
                with open(os.path.join(root, "tools", "recomp.py")) as f:
                    self.assertEqual(f.read(), "theirs" if want else "mine")
                with open(os.path.join(root, "tools", "source_version.txt")) as f:
                    self.assertTrue(f.read().startswith(("b" if want else "a") * 40))
                self.assertEqual(any("older than the version in this folder" in s for s in said), not want)


class SystemTests(unittest.TestCase):
    @staticmethod
    def no_kit():
        """As if OpenSmash's own build kit were nowhere: the folder these tests run in may have it (deps/linux-kit)."""
        return unittest.mock.patch.multiple(il.kit, here=lambda: False, offered=lambda: False)

    def test_package_manager(self):
        def pm(text, have=lambda tool: True):
            return il.package_manager(il.os_release(text), have)
        self.assertEqual(pm('NAME="Ubuntu"\nID=ubuntu\nID_LIKE=debian\nPRETTY_NAME="Ubuntu 26.04 LTS"\n'), 'apt')
        self.assertEqual(pm('ID=linuxmint\nID_LIKE="ubuntu debian"\n'), 'apt')
        self.assertEqual(pm('ID=fedora\n'), 'dnf')
        self.assertEqual(pm('ID="rocky"\nID_LIKE="rhel centos fedora"\n'), 'dnf')
        self.assertEqual(pm('ID=arch\n'), 'pacman')
        self.assertEqual(pm('ID=manjaro\nID_LIKE=arch\n'), 'pacman')
        self.assertEqual(pm('ID="opensuse-tumbleweed"\nID_LIKE="opensuse suse"\n'), 'zypper')
        self.assertIsNone(pm('ID=nixos\n'))
        self.assertIsNone(pm('ID=fedora\n', have=lambda tool: tool != 'dnf'))   # (its tool missing)
        self.assertEqual(set(il.PACKAGES), set(il.INSTALL))

    def test_image_based_fedora(self):
        """An ostree-booted system (Silverblue, Kinoite, Bazzite, Bluefin, Aurora): rpm-ostree, whatever its ID;
        dnf is there too, but its system folders are read-only."""
        bazzite = 'NAME="Bazzite"\nID=bazzite\nID_LIKE="fedora"\nVERSION_ID=42\nVARIANT_ID=bazzite\n'
        silverblue = 'NAME="Fedora Linux"\nID=fedora\nVERSION_ID=42\nVARIANT_ID=silverblue\n'
        for text in (bazzite, silverblue):
            self.assertEqual(il.package_manager(il.os_release(text), image_based=True), 'rpm-ostree')
            self.assertEqual(il.package_manager(il.os_release(text), image_based=False), 'dnf')
        self.assertEqual(il.package_manager(il.os_release(bazzite), lambda tool: tool != 'rpm-ostree', image_based=True), 'dnf')
        self.assertEqual(il.PACKAGES['rpm-ostree'], il.PACKAGES['dnf'])

    def test_layering(self):
        def run_with(results):
            calls = []

            def run(cmd):
                calls.append(cmd)
                return results.pop(0)
            return run, calls
        missing = ['clang', 'SDL2-devel', 'vulkan-tools']
        run, calls = run_with([True])                       # applied to the running system
        self.assertTrue(il.install_layered(missing, run))
        self.assertEqual(calls, [['rpm-ostree', 'install', '--idempotent', '--allow-inactive', '--apply-live', *missing]])
        run, calls = run_with([False, True])                # (an unknown optional one) again without it
        self.assertTrue(il.install_layered(missing, run))
        self.assertEqual(calls[1][-2:], ['clang', 'SDL2-devel'])
        run, calls = run_with([False, False, True])         # not live: for the next start
        self.assertTrue(il.install_layered(missing, run))
        self.assertNotIn('--apply-live', calls[2])
        run, calls = run_with([False, False, False])
        self.assertFalse(il.install_layered(missing, run))
        run, calls = run_with([False])                      # only optional ones, not taken: no more tries
        self.assertFalse(il.install_layered(['vulkan-tools'], run))
        self.assertEqual(len(calls), 1)

    def test_a_layering_that_cannot_be_solved_points_to_a_container(self):
        # (#464: Bazzite leaves Fedora's mesa out, so SDL2-devel can't be layered; no retry or restart helps)
        text = il.layer_failed(['SDL2-devel'])
        self.assertIn('SDL2-devel', text)
        self.assertIn('another transaction', text)
        self.assertIn('filtered out by exclude filtering', text)
        self.assertIn('toolbox or distrobox', text)
        with unittest.mock.patch.dict(os.environ, {'SSBU_LAYER_HINT': '0'}):
            self.assertNotIn('distrobox', il.layer_failed(['SDL2-devel']))

    def test_still_missing(self):
        here = {'clang', 'lld'}
        self.assertEqual(il.still_missing(['clang', 'lld', 'bison', 'zenity'], lambda p: p in here), ['bison'])

    def packages(self, have=(), os_release='ID=fedora\n', image=False, container=False, here=(), vendors=(), refused=False, ro=False, **options):
        """step_packages with what build_tools found and the package names installed: the commands it ran."""
        calls, done = [], set(here)
        a = types.SimpleNamespace(**{'no_packages': False, 'dry_run': False, 'host_packages': False, **options})

        def run(cmd, dry):
            calls.append(cmd)
            if refused:   # (no password given, or the package manager fails)
                return False
            done.update(cmd)
            return True
        there = {'/run/ostree-booted': image, '/run/.containerenv': container}
        with unittest.mock.patch.multiple(il, read_text=lambda path: os_release, installed=lambda m, p: p in done, sudo_run=run,
                                          vulkan_ready=lambda: True, info=lambda text: None, step=lambda text: None,
                                          read_only=lambda path='/usr': ro, missing_headers=lambda m, exists: [],
                                          build_tools=lambda: set(have), gpu_vendors=lambda: list(vendors)), \
                self.no_kit(), \
                unittest.mock.patch('shutil.which', return_value='/usr/bin/x'), \
                unittest.mock.patch('os.path.exists', side_effect=lambda p: there.get(p, False)):
            il.step_packages(a)
        return calls

    ALL = ('llvm', 'c++', 'bison', 'flex', 'sdl2', 'opus', 'vpx', 'python', 'python.h', 'vulkan', 'vulkaninfo', 'zenity', 'fontconfig', 'font',
           'avcodec')

    def test_what_is_there_under_another_name_is_not_installed(self):
        self.assertEqual(self.packages(have=self.ALL), [])
        self.assertEqual(self.packages(have=set(self.ALL) - {'opus'}), [['dnf', 'install', '-y', 'opus-devel']])
        self.assertEqual(self.packages(have=set(self.ALL) - {'python.h'}), [['dnf', 'install', '-y', 'python3-devel']])   # (py7zr's parts)
        self.assertEqual(self.packages(have=set(self.ALL) - {'python.h'}, os_release='ID=debian\n'), [])
        self.assertEqual(self.packages(have=self.ALL, os_release='ID=nixos\n'), [])   # (a distribution it does not know)
        with self.assertRaises(il.Stop):
            self.packages(have=set(self.ALL) - {'flex'}, os_release='ID=nixos\n')

    def test_every_package_is_served_by_a_check(self):
        names = {p for pkgs in il.SERVES.values() for p in pkgs}
        for manager, pkgs in il.PACKAGES.items():
            self.assertEqual(set(pkgs) - names, set(), manager)

    def test_an_image_based_system_is_never_layered_by_itself(self):
        with self.assertRaises(il.Stop) as stop:
            self.packages(have={'python'}, image=True)
        self.assertIn('container', str(stop.exception))
        self.assertIn('--host-packages', str(stop.exception))
        self.assertEqual(self.packages(have=set(self.ALL) - {'zenity'}, image=True), [])          # (only what it does without)
        self.assertEqual(self.packages(have=self.ALL, image=True), [])
        calls = self.packages(have=set(self.ALL) - {'flex'}, image=True, host_packages=True)      # (asked for)
        self.assertEqual(calls, [['rpm-ostree', 'install', '--idempotent', '--allow-inactive', '--apply-live', 'flex']])

    def test_a_containers_own_packages(self):
        calls = self.packages(have=set(self.ALL) - {'vulkan'}, os_release='ID=arch\n', container=True, vendors=['0x1002'])
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][:4], ['pacman', '-Syu', '--needed', '--noconfirm'])
        self.assertIn('vulkan-radeon', calls[0])
        self.assertIn('libpulse', calls[0])
        self.assertNotIn('clang', calls[0])
        self.assertNotIn('vulkan-intel', calls[0])
        self.assertIn('pulseaudio-libs', self.packages(have=self.ALL, container=True)[0])

    def test_headers_on_disk(self):
        # sdl2 installed as far as pacman knows, its headers not there (SteamOS leaves them out of its image)
        there = {'/usr/include/stdio.h', '/usr/include/linux/userfaultfd.h', '/usr/include/opus/opus.h',
                 '/usr/include/vpx/vpx_decoder.h'}
        self.assertEqual(il.missing_headers('pacman', there.__contains__), [('SDL2/SDL.h', 'sdl2')])
        self.assertEqual(il.missing_headers('apt', lambda p: True), [])
        self.assertIn(('SDL2/SDL.h', 'SDL2-devel'), il.missing_headers('rpm-ostree', lambda p: False))
        self.assertIn(('SDL2/SDL.h', None), il.missing_headers(None, lambda p: False))

    def test_header_packages(self):
        # each header's package is the one in the package list that the build installs (or one it pulls in)
        for manager, pkgs in il.PACKAGES.items():
            for header, by in il.HEADERS.items():
                if header.split('/')[0] in ('SDL2', 'opus', 'vpx'):
                    self.assertIn(by['dnf' if manager == 'rpm-ostree' else manager], pkgs, (manager, header))

    def test_what_the_build_does_without_stops_no_update(self):
        """0.6.6 put FFmpeg on the lists: a PC set up before has all but that, and its update runs with --no-update."""
        have = set(self.ALL) - {'avcodec'}
        for system, package in (('ID=debian\n', 'libavcodec-dev'), ('ID=arch\n', 'ffmpeg')):
            for more in ({}, {'refused': True}, {'ro': True}):
                self.assertEqual(self.packages(have=have, os_release=system, no_update=True, **more), [], (system, more))   # (no password asked)
                got = self.packages(have=have, os_release=system, **more)   # (the setup by hand asks, and goes on after a no)
                self.assertEqual([c for c in got if package in c] != [], 'ro' not in more, (system, more))
            with self.assertRaises(il.Stop):   # (what the build needs stops it as before)
                self.packages(have=have - {'flex'}, os_release=system, no_update=True, refused=True)
            with self.assertRaises(il.Stop):
                self.packages(have=have - {'flex'}, os_release=system, no_update=True, ro=True)

    def test_putting_headers_back(self):
        here = {'sdl2'}
        self.assertEqual(il.header_fix('pacman', ['sdl2', 'opus'], here.__contains__),
                         [['pacman', '-S', '--noconfirm', 'sdl2'], ['pacman', '-S', '--needed', '--noconfirm', 'opus']])
        self.assertEqual(il.header_fix('apt', ['libsdl2-dev'], lambda p: True),
                         [['apt-get', 'install', '-y', '--reinstall', 'libsdl2-dev']])
        self.assertEqual(il.header_fix('dnf', ['SDL2-devel'], lambda p: False), [['dnf', 'install', '-y', 'SDL2-devel']])

    def step_3(self, gone, puts_back=True, ro=False, no_packages=False):
        """step_packages on SteamOS as a tester had it: every package installed as far as pacman knows,
        the headers in gone not there. The commands it ran."""
        calls = []

        def run(cmd, dry):
            calls.append(cmd)
            if puts_back:
                gone.clear()
            return True
        with unittest.mock.patch.multiple(il, read_text=lambda path: 'ID=steamos\nID_LIKE=arch\n',
                                          installed=lambda m, p: True, sudo_run=run, vulkan_ready=lambda: True,
                                          info=lambda text: None, step=lambda text: None, read_only=lambda path='/usr': ro,
                                          build_tools=set,
                                          missing_headers=lambda m, exists: [(h, by[m]) for h, by in il.HEADERS.items()
                                                                             if h in gone]), \
                self.no_kit(), \
                unittest.mock.patch('shutil.which', return_value='/usr/bin/pacman'), \
                unittest.mock.patch('os.path.exists', return_value=False):
            il.step_packages(types.SimpleNamespace(no_packages=no_packages, dry_run=False, host_packages=False))
        return calls

    def test_step_3_puts_headers_back(self):
        self.assertEqual(self.step_3({'SDL2/SDL.h', 'stdio.h'}), [['pacman', '-S', '--noconfirm', 'glibc', 'sdl2']])
        self.assertEqual(self.step_3({'SDL2/SDL.h'}), [['pacman', '-S', '--noconfirm', 'sdl2']])
        self.assertEqual(self.step_3(set()), [])
        with self.assertRaises(il.Stop) as stop:                    # still not there after: says which
            self.step_3({'SDL2/SDL.h'}, puts_back=False)
        self.assertIn('SDL2/SDL.h', str(stop.exception))
        with self.assertRaises(il.Stop) as stop:                    # read-only system folders: says so first
            self.step_3({'SDL2/SDL.h'}, ro=True)
        self.assertIn('steamos-readonly disable', str(stop.exception))
        self.assertIn('container', str(stop.exception))
        with self.assertRaises(il.Stop) as stop:                    # --no-packages: names the package
            self.step_3({'opus/opus.h'}, no_packages=True)
        self.assertIn('opus/opus.h', str(stop.exception))
        self.assertIn(': opus,', str(stop.exception))

    def test_read_only_btrfs(self):
        # (its ro property: not mounted read-only, statvfs says writable, and only a write is refused)
        m, flags = unittest.mock, types.SimpleNamespace(f_flag=0)

        def ask(answer, mounted=flags):
            with m.patch.object(il.os, 'statvfs', lambda p: mounted, create=True), m.patch.object(il.os, 'close', lambda fd: None), \
                    m.patch.object(il.os, 'O_TMPFILE', 0x410000, create=True), m.patch.object(il.os, 'ST_RDONLY', 1, create=True), \
                    m.patch.object(il.os, 'open', side_effect=answer):
                return il.read_only()
        self.assertTrue(ask(OSError(errno.EROFS, 'Read-only file system')))
        self.assertFalse(ask(OSError(errno.EACCES, 'Permission denied')))        # (an ordinary system, as a player)
        self.assertFalse(ask(OSError(errno.EOPNOTSUPP, 'Operation not supported')))
        self.assertFalse(ask([3]))                                               # (as root)
        self.assertTrue(ask(OSError(errno.EACCES, ''), types.SimpleNamespace(f_flag=1)))
        with tempfile.TemporaryDirectory() as d:                                 # (for real: writable, and nothing is left there)
            self.assertFalse(il.read_only(d))
            self.assertEqual(os.listdir(d), [])

    def test_read_only_system_of_any_name(self):
        m = unittest.mock
        for name, ro, image in (('ID=holoiso\nID_LIKE=arch\n', True, True), ('ID=arch\n', False, False), ('ID=steamos\n', False, True)):
            with m.patch.multiple(il, read_text=lambda path, text=name: text, read_only=lambda path='/usr', ro=ro: ro), \
                    m.patch('os.path.exists', return_value=False):
                self.assertEqual(il.image_system(), image, name)

    def test_read_only_system_is_told_before_the_password(self):
        said, calls = [], []
        m = unittest.mock
        with m.patch.multiple(il, read_text=lambda path: 'ID=holoiso\nID_LIKE=arch\n', installed=lambda manager, p: False,
                              sudo_run=lambda cmd, dry: calls.append(cmd), info=said.append, step=said.append,
                              read_only=lambda path='/usr': True, build_tools=lambda: {'python'}, gpu_vendors=list), self.no_kit(), \
                m.patch('shutil.which', return_value='/usr/bin/pacman'), m.patch('os.path.exists', return_value=False):
            with self.assertRaises(il.Stop) as stop:
                il.step_packages(types.SimpleNamespace(no_packages=False, dry_run=False, host_packages=False))
        self.assertEqual(calls, [])
        self.assertFalse([t for t in said if 'password' in t], said)
        self.assertTrue(str(stop.exception).startswith('This system is read-only'), stop.exception)
        self.assertIn('clang', str(stop.exception))

    def test_packages_cover_the_build(self):
        for manager, pkgs in il.PACKAGES.items():
            text = ' '.join(pkgs).lower()
            for need in ('clang', 'lld', 'llvm', 'bison', 'flex', 'sdl2', 'opus', 'vpx'):
                self.assertIn(need, text, manager)

    def test_libstdcxx_package(self):
        have = {12, 13}
        self.assertEqual(il.libstdcxx_package(['12', '13', '14'], lambda v: v in have), 'libstdc++-14-dev')
        self.assertIsNone(il.libstdcxx_package(['12', '13'], lambda v: v in have))
        self.assertIsNone(il.libstdcxx_package([], lambda v: False))

    def test_cpu_and_memory(self):
        # (made-up flags lines: what the build for each needs, tools/isa.py)
        v2 = 'fpu sse2 pni ssse3 cx16 sse4_1 sse4_2 popcnt'
        cpu = f'processor\t: 0\nmodel name\t: AMD Ryzen 9  7950X 16-Core Processor\nflags\t\t: {v2} avx avx2 fma bmi1 bmi2 abm\n'
        name = 'AMD Ryzen 9 7950X 16-Core Processor'
        self.assertEqual(il.cpu_info(cpu), (name, 'avx2', []))
        self.assertEqual(il.cpu_info(cpu.replace(' avx2', '')), (name, 'x86-64-v2', ['avx2']))   # built for older processors
        self.assertEqual(il.cpu_info(cpu.replace(' avx ', ' ')), (name, 'x86-64-v2', ['avx']))   # (no YMM state: Linux leaves avx out)
        self.assertEqual(il.cpu_info(cpu.replace(' sse4_2', '')), (name, None, ['sse4.2']))   # below x86-64-v2: stopped
        self.assertEqual(il.cpu_info(''), ('unknown processor', '', []))

    def test_pc_check_by_the_processor(self):
        # step 2: AVX2 recommended, x86-64-v2 the least; stopped only below it
        v2 = 'fpu sse2 pni ssse3 cx16 sse4_1 sse4_2 popcnt'
        files = {'/etc/os-release': 'PRETTY_NAME="Made-up Linux 1"\n', '/proc/meminfo': 'MemTotal:       33554432 kB\n'}
        m = unittest.mock

        def check(flags):
            files['/proc/cpuinfo'] = f'model name\t: Made-up CPU\nflags\t\t: {flags}\n' if flags is not None else ''
            out = io.StringIO()
            with m.patch.object(il, 'read_text', lambda p: files.get(p, '')), m.patch.object(il.os, 'geteuid', lambda: 1000, create=True), \
                    m.patch.object(il.platform, 'machine', lambda: 'x86_64'), m.patch.object(il, 'folder_gb', lambda p: 0), \
                    m.patch.object(il.shutil, 'disk_usage', lambda p: types.SimpleNamespace(free=500 * 2**30)), \
                    contextlib.redirect_stdout(out):
                try:
                    il.step_check_pc()
                except il.Stop as e:
                    return 'STOPPED: ' + str(e)
            return out.getvalue()
        self.assertIn('Made-up CPU - has AVX2', check(v2 + ' avx avx2 fma bmi1 bmi2 abm'))
        self.assertIn('Made-up CPU - lacks avx, avx2, fma, bmi1, bmi2, lzcnt: the game is built for older processors (x86-64-v2)', check(v2))
        self.assertIn('its extensions are unknown: the game is built for older processors', check(None))
        self.assertIn('STOPPED: The processor (Made-up CPU) lacks sse4.2, popcnt, which the game needs at the least',
                      check(v2.replace(' sse4_2 popcnt', '')))
        self.assertAlmostEqual(il.mem_total_gb('MemTotal:       16303232 kB\nMemFree: 1 kB\n'), 15.55, places=2)
        self.assertIsNone(il.mem_total_gb(''))
        self.assertEqual(il.disk_need_gb(40, 12.5), 27.5)
        self.assertEqual(il.disk_need_gb(40, 55), 0)

    def test_folder_candidates(self):
        c = il.folder_candidates('/home/me', '/home/me/.local/share', '/home/me/.config',
                                 ['/home/me/.var/app/org.yuzu_emu.yuzu', '/home/me/.var/app/org.ryujinx.Ryujinx'])
        joined = [p.replace('\\', '/') for p in c['keys'] + c['firmware'] + c['game']]
        self.assertEqual(joined[0], '/home/me/.local/share/yuzu/keys')   # (yuzu's own folder first)
        for want in ('/home/me/.var/app/org.yuzu_emu.yuzu/data/yuzu/keys',
                     '/home/me/.local/share/eden/nand/system/Contents/registered',
                     '/home/me/.local/share/citron/nand/user/Contents/registered',
                     '/home/me/.config/Ryujinx/system', '/home/me/.config/Ryujinx/bis/user/Contents/registered',
                     '/home/me/.var/app/org.ryujinx.Ryujinx/config/Ryujinx/bis/system/Contents/registered',
                     '/home/me/.switch'):
            self.assertIn(want, joined)

    def test_saved_folders_and_checks(self):
        with tempfile.TemporaryDirectory() as tmp:
            saved = os.path.join(tmp, 'build_folders.txt')
            with open(saved, 'w') as f:
                f.write('game=/data/game\nkeys=/data/keys\nother=x\nfirmware=\n')
            self.assertEqual(il.load_saved_folders(saved), {'game': '/data/game', 'keys': '/data/keys'})
            self.assertEqual(il.load_saved_folders(os.path.join(tmp, 'none')), {})
            self.assertFalse(il.check_keys(tmp)[0])
            open(os.path.join(tmp, 'prod.keys'), 'w').close()
            self.assertEqual(il.check_keys(tmp), (True, 'prod.keys found; no title.keys (needed for games bought from the eShop)'))
            self.assertFalse(il.check_firmware(tmp)[0])
            self.assertFalse(il.check_firmware(os.path.join(tmp, 'none'))[0])   # (named, and not there)
            ok, text = il.check_firmware(None)   # (optional: none is fine)
            self.assertTrue(ok)
            self.assertIn('the open fonts of third_party/fonts_open', text)
            open(os.path.join(tmp, 'a.nca'), 'w').close()
            self.assertTrue(il.check_firmware(tmp)[0])

    def test_desktop_entry(self):
        self.assertEqual(il.desktop_quote('bash'), 'bash')
        self.assertEqual(il.desktop_quote('/home/me/My Games/$x"`\\/play-ssbu.sh'), '"/home/me/My Games/\\$x\\"\\`\\\\/play-ssbu.sh"')
        text = il.desktop_entry('/home/me/Win Smash')
        self.assertIn('Exec=bash "/home/me/Win Smash/play-ssbu.sh"\nPath=/home/me/Win Smash\n', text)
        self.assertIn('Terminal=true\n', text)
        self.assertTrue(text.startswith('[Desktop Entry]\nType=Application\n'))


class PartsTests(unittest.TestCase):
    def test_parts_match_the_toolchain(self):
        """Where the parts go is where tools/linux/toolchain.py and build_vkd3d.py look."""
        wheres = {p[4] for p in il.PARTS}
        self.assertTrue({'dxvk-native', 'dxvk-headers/include/native', 'dxvk-headers/include/native/directx'} <= wheres)
        self.assertTrue(any(w.startswith('src/vkd3d-') for w in wheres))
        self.assertTrue(any(w.startswith('src/SPIRV-Headers-') for w in wheres))
        for p in il.PARTS:
            self.assertRegex(p[2], r'^[0-9a-f]{64}$')
            self.assertTrue(p[1].startswith('https://'))
        # a part inside another's folder comes after it (it is unpacked again after that one)
        order = [p[4] for p in il.PARTS]
        self.assertLess(order.index('dxvk-headers/include/native'), order.index('dxvk-headers/include/native/directx'))

    def test_strip_member(self):
        self.assertEqual(il.strip_member('dxvk-3.1.1/include/native/windows/a.h', 'dxvk-3.1.1/include/native/'), 'windows/a.h')
        self.assertIsNone(il.strip_member('dxvk-3.1.1/src/x.cpp', 'dxvk-3.1.1/include/native/'))
        self.assertIsNone(il.strip_member('dxvk-3.1.1/include/native/', 'dxvk-3.1.1/include/native/'))
        self.assertEqual(il.strip_member('./usr/lib/x.so', ''), 'usr/lib/x.so')
        self.assertEqual(il.strip_member('./.hidden', ''), '.hidden')

    def test_extract_part(self):
        with tempfile.TemporaryDirectory() as tmp:
            archive = os.path.join(tmp, 'a.tar.gz')
            with tarfile.open(archive, 'w:gz') as t:
                for name, data in (('top/inc/x.h', b'x'), ('top/inc/sub/y.h', b'y'), ('top/other.c', b'z')):
                    info = tarfile.TarInfo(name)
                    info.size = len(data)
                    t.addfile(info, io.BytesIO(data))
                link = tarfile.TarInfo('top/inc/z.h')
                link.type, link.linkname = tarfile.LNKTYPE, 'top/inc/x.h'
                t.addfile(link)
            dest = os.path.join(tmp, 'out', 'inc')
            os.makedirs(dest)
            open(os.path.join(dest, 'stale.h'), 'w').close()   # (made afresh)
            il.extract_part(archive, dest, 'top/inc/')
            got = sorted(os.path.relpath(os.path.join(r, f), dest).replace('\\', '/') for r, _d, fs in os.walk(dest) for f in fs)
            self.assertEqual(got, ['sub/y.h', 'x.h', 'z.h'])
            with open(os.path.join(dest, 'z.h'), 'rb') as f:
                self.assertEqual(f.read(), b'x')


class ToolchainTests(unittest.TestCase):
    def test_pick_llvm_bin(self):
        # (loading it looks for a compiler, and stops without one: this test only asks how it chooses)
        # (toolchain_of: another test may have left tools/mac first on sys.path, whose toolchain.py knows nothing of this)
        with unittest.mock.patch.dict(os.environ, {'SSBU_LLVM_BIN': os.environ.get('SSBU_LLVM_BIN') or '/nowhere'}), \
                toolchain_of('linux'):
            import toolchain
        have = {('/usr/lib/llvm-18/bin', t) for t in toolchain.LLVM_TOOLS} | \
               {('/usr/lib/llvm-21/bin', 'clang'), ('/usr/bin', 'clang'), ('/usr/bin', 'ld.lld'), ('/usr/bin', 'llvm-ar'), ('/usr/bin', 'llvm-nm')}
        dirs = sorted(['/usr/lib/llvm-18/bin', '/usr/lib/llvm-21/bin', '/usr/lib/llvm-9/bin'], key=toolchain.llvm_version, reverse=True)
        self.assertEqual(dirs, ['/usr/lib/llvm-21/bin', '/usr/lib/llvm-18/bin', '/usr/lib/llvm-9/bin'])
        has = lambda d, t: (d, t) in have   # noqa: E731
        # Ubuntu: llvm-21 has only clang (no lld-21); /usr/bin is llvm-18's: the newest folder with all four
        self.assertEqual(toolchain.pick_llvm_bin(dirs + ['/usr/bin'], has, lambda d: toolchain.llvm_version(d) or 18),
                         '/usr/lib/llvm-18/bin')
        self.assertEqual(toolchain.pick_llvm_bin(['/usr/bin'], has), '/usr/bin')
        self.assertIsNone(toolchain.pick_llvm_bin(['/nowhere'], lambda d, t: False))
        self.assertEqual(toolchain.llvm_version('/usr/lib64/llvm17/bin'), 17)
        self.assertEqual(toolchain.llvm_version('/usr/lib/llvm14/bin'), 14)
        # Arch, Fedora: an older compatibility LLVM next to the system's newest in /usr/bin
        arch = {(d, t) for d in ('/usr/lib/llvm14/bin', '/usr/bin') for t in toolchain.LLVM_TOOLS}
        self.assertEqual(toolchain.pick_llvm_bin(['/usr/lib/llvm14/bin', '/usr/bin'], lambda d, t: (d, t) in arch,
                                                 lambda d: toolchain.llvm_version(d) or 21), '/usr/bin')


def linux_toolchain_module():
    """tools/linux/toolchain.py, loaded by its path (a compiler's folder named: it stops without one)."""
    with tempfile.TemporaryDirectory() as bin_dir, unittest.mock.patch.dict(os.environ, {'SSBU_LLVM_BIN': bin_dir}), \
            unittest.mock.patch.object(sys, 'path', list(sys.path)):
        spec = importlib.util.spec_from_file_location('linux_toolchain_of_the_installer_tests', ROOT / 'tools' / 'linux' / 'toolchain.py')
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
    return module


class OtherHeadersTests(unittest.TestCase):
    """(0.6.5, SteamOS) vkd3d-shader built with the system's glibc 2.38 or newer, then the build kit's 2.35 after an update of the
    system: "undefined symbol: __isoc23_strtol" at every build."""

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.top, self.tc = Path(temp.name), linux_toolchain_module()
        self.tc.VKD3D_BUILD = str(self.top / 'build-vkd3d')
        self.tc.ISA = 'avx2'

    def system(self, name, text):
        features = self.top / name / 'usr' / 'include' / 'features.h'
        features.parent.mkdir(parents=True)
        features.write_text(text)
        return str(self.top / name)

    def headers(self, major, minor):
        return self.system(f'{major}.{minor}', f'#define __GNU_LIBRARY__ 6\n#undef  __GLIBC__\n#define\t__GLIBC__\t{major}\n# define __GLIBC_MINOR__\t{minor}\n'
                           '#define __GLIBC_PREREQ(maj, min) ((__GLIBC__ << 16) + __GLIBC_MINOR__ >= ((maj) << 16) + (min))\n')

    def test_the_version_is_read_from_the_headers(self):
        for minor in (35, 36, 38, 39, 41, 42):
            self.assertEqual(self.tc.libc(self.headers(2, minor)), f'2.{minor}')
        self.assertEqual(self.tc.libc(self.system('other', '/* musl has none */\n')), '')
        self.assertEqual(self.tc.libc(str(self.top / 'none')), '')

    def build(self):
        """What tools/linux/build_vkd3d.py does at its end."""
        folder = Path(self.tc.VKD3D_BUILD) / 'linux'
        folder.mkdir(parents=True, exist_ok=True)
        (folder / 'libvkd3d-shader.a').write_bytes(b'!<arch>\n')
        il.isa.record(str(folder), 'avx2', False)
        (folder / self.tc.VKD3D_LIBC).write_text(self.tc.libc() + '\n')

    def test_built_again_only_with_other_headers(self):
        system, kit = self.headers(2, 41), self.headers(2, 35)
        self.tc.SYSROOT = system
        self.assertFalse(self.tc.vkd3d_current())
        self.build()
        self.assertTrue(self.tc.vkd3d_current())
        self.tc.SYSROOT = kit   # (the system's compiler went away)
        self.assertFalse(self.tc.vkd3d_current())
        self.build()
        self.assertTrue(self.tc.vkd3d_current())
        (Path(self.tc.VKD3D_BUILD) / 'linux' / self.tc.VKD3D_LIBC).unlink()   # (as 0.6.5 and older left it: those who are stopped are cured)
        self.assertFalse(self.tc.vkd3d_current())
        self.build()
        self.tc.ISA = 'x86-64-v2'
        self.assertFalse(self.tc.vkd3d_current())

    def test_every_place_asks_the_same_question(self):
        for rel in ('tools/build_game.py', 'tools/linux/build_linux.py', 'tools/shader_aot.py', 'tools/dev/runtime_compile_check.py', 'tools/dev/occ_linux_check.py'):
            self.assertIn('vkd3d_current()', (ROOT / rel).read_text(encoding='utf-8'), rel)
        self.assertIn('-DSSBU_GLIBC={libc() or 0}', (ROOT / 'tools/linux/build_linux.py').read_text(encoding='utf-8'))   # (the runtime's objects too)
        maker = (ROOT / 'tools/linux/build_vkd3d.py').read_text(encoding='utf-8')
        self.assertIn('for old in (lib, os.path.join(out, VKD3D_LIBC)):', maker)
        self.assertIn('f.write(libc() + "\\n")', maker)


class BuildOnLinuxTests(unittest.TestCase):
    """build_game.py's step 9 on Linux: the C generated, vkd3d-shader built once, the game compiled
    and linked for Linux."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='linux-build-test-')
        self.addCleanup(self.temp.cleanup)
        top = Path(self.temp.name)
        dump = top / 'port' / 'dump'
        (dump / 'exefs').mkdir(parents=True)
        (dump / 'modules').mkdir()
        for n in ('main.npdm', 'rtld', 'sdk', 'subsdk0'):
            (dump / 'exefs' / n).write_bytes(b'')
        main = bytearray(0x100)   # (13.0.5's main module, as far as its header goes)
        main[:4], main[0x40:0x54] = b'NSO0', bytes.fromhex('21450C647B8C5940ED5B68218EA128FD3C5D597D')
        (dump / 'exefs' / 'main').write_bytes(main)
        self.vkd3d = top / 'build-vkd3d'
        self.calls = []
        self.ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_linux')['build'].__globals__
        fake_tc = linux_toolchain_module()
        fake_tc.VKD3D_BUILD, fake_tc.ISA, fake_tc.libc = str(self.vkd3d), 'avx2', lambda: '2.35'
        self.ns.update(
            LINUX=True, ROOT=str(top / 'port'), DUMP=str(dump), EXEFS=str(dump / 'exefs'), FONTS=str(dump / 'fonts'),
            MODULES=str(dump / 'modules'), SAVED=str(dump / 'build_folders.txt'), SOURCE=str(dump / 'game_source.txt'),
            EXE=str(top / 'port' / 'build-linux' / 'ssbu'), log=lambda msg='': None, check_tools=lambda **_kw: None,
            install_packages=lambda: None, ask_folder=lambda key, given, saved: str(top),
            romfs_cfg_ok=lambda cfg: True, check_game_data=lambda cfg, game: None, missing_fonts=lambda folder: [],
            check_same_game=lambda rec: None,
            find_program=lambda game, keys, quick=False: ('p', 0x01006A800016E000, {}, {'contents': []}),
            installed_ram_gb=lambda: 8.0, linux_toolchain=lambda: fake_tc,
            run=lambda args, failure: self.calls.append([str(a) for a in args]))
        (dump / 'modules' / 'aoc.cfg').write_text('')
        self.args = types.SimpleNamespace(game=None, keys=None, firmware=None, jobs=None, prepare_only=False)

    def tools_run(self):
        return [next((Path(a).name for a in c if a.endswith('.py')), c[0]) for c in self.calls]

    def test_step_9(self):
        self.ns['build'](self.args)
        self.assertEqual(self.tools_run(), ['arc.py', 'recomp.py', 'build_vkd3d.py', 'build_linux.py'])
        recomp, vkd3d, linux = self.calls[1:]
        self.assertIn('--generate-only', recomp)
        self.assertEqual(recomp[recomp.index('--jobs') + 1], '4')   # (8 GB of RAM)
        self.assertEqual(vkd3d[-1], 'linux')
        self.assertEqual(linux[linux.index('--port') + 1], self.ns['ROOT'])
        self.assertEqual(linux[linux.index('--out') + 1], 'build-linux')

    def test_vkd3d_once(self):
        (self.vkd3d / 'linux').mkdir(parents=True)
        (self.vkd3d / 'linux' / 'libvkd3d-shader.a').write_bytes(b'')
        # no record: an older version built it, with flags no instruction set has today (tools/isa.py): built again
        self.ns['build'](self.args)
        self.assertEqual(self.tools_run(), ['arc.py', 'recomp.py', 'build_vkd3d.py', 'build_linux.py'])
        il.isa.record(str(self.vkd3d / 'linux'), 'avx2', False)   # (what build_vkd3d.py writes)
        (self.vkd3d / 'linux' / 'glibc.txt').write_text('2.35\n')
        self.calls.clear()
        self.ns['build'](self.args)
        self.assertEqual(self.tools_run(), ['arc.py', 'recomp.py', 'build_linux.py'])
        # built for another instruction set: built again
        il.isa.record(str(self.vkd3d / 'linux'), 'x86-64-v2', False)
        self.calls.clear()
        self.ns['build'](self.args)
        self.assertEqual(self.tools_run(), ['arc.py', 'recomp.py', 'build_vkd3d.py', 'build_linux.py'])

    def test_game_files_not_asked_for_when_read(self):
        # an update's build: dump/ has everything from the game files, so no folder is asked for
        asked = []
        self.ns['ask_folder'] = lambda key, given, saved: asked.append(key) or str(self.vkd3d)
        self.ns['build'](self.args)
        self.assertEqual(asked, [])
        self.assertTrue(self.ns['prepared']())

    def test_no_dlc_is_remembered(self):
        # without DLC there is no aoc.cfg: the game folder was asked for at every build
        modules = Path(self.ns['MODULES'])
        (modules / 'aoc.cfg').unlink()
        asked = []
        self.ns['ask_folder'] = lambda key, given, saved: asked.append(key) or self.temp.name
        self.assertFalse(self.ns['prepared']())
        self.ns['build'](self.args)
        self.assertEqual(asked, ['game', 'keys'])
        self.assertTrue((modules / 'aoc.none').is_file())
        self.assertTrue(self.ns['prepared']())
        self.ns['build'](self.args)
        self.assertEqual(asked, ['game', 'keys'])
        # a game folder named now is looked at again, and may have DLC
        self.args.game = self.temp.name
        self.ns['build'](self.args)
        self.assertEqual(asked, ['game', 'keys', 'game', 'keys'])

    def test_check_ready(self):
        modules = Path(self.ns['MODULES'])
        # (patch.dict: main() applies "Save disk space", on by default since 0.6.4, to os.environ - not left for the next tests)
        with unittest.mock.patch.object(sys, 'argv', ['build_game.py', '--check-ready']), unittest.mock.patch.dict(os.environ):
            self.assertEqual(self.ns['main'](), 0)
            (modules / 'aoc.cfg').unlink()
            self.assertEqual(self.ns['main'](), 1)
            self.ns['missing_fonts'] = lambda folder: ['x.bfttf']
            (modules / 'aoc.none').write_text('')
            self.assertEqual(self.ns['main'](), 1)
            self.ns['missing_fonts'] = lambda folder: []
            self.assertEqual(self.ns['main'](), 0)
            # a folder set up from another game version: not ready, so the installer asks for the
            # game folder again (and the build sets it up again from 13.0.5's files)
            main = Path(self.ns['EXEFS']) / 'main'
            head = bytearray(main.read_bytes())
            head[0x40:0x54] = bytes.fromhex('4A3F8ED7DCCE3AD4541A3A2F7622B5B57FC8A55C')   # (11.0.0's)
            main.write_bytes(head)
            self.assertEqual(self.ns['main'](), 1)


class RebuildTests(unittest.TestCase):
    """Run again after an update: the game files that were read already are not asked for."""

    def args(self, **kw):
        return types.SimpleNamespace(**{**dict(game=None, keys=None, firmware=None, dry_run=False, online_name=None, yes=False,
                                               jobs=None, skip_build=False), **kw})

    def test_not_asked_when_read(self):
        patches = [unittest.mock.patch.object(il, 'files_ready', return_value=True),
                   unittest.mock.patch.object(il, 'venv_python', return_value=sys.executable),
                   unittest.mock.patch.object(il, 'read_text', return_value='Me\n'),
                   unittest.mock.patch.object(il, 'ask', side_effect=AssertionError('asked'))]
        with contextlib.ExitStack() as stack, contextlib.redirect_stdout(io.StringIO()):
            for p in patches:
                stack.enter_context(p)
            files = il.step_files(self.args())
        self.assertEqual(files, {'game': None, 'keys': None, 'firmware': None, 'name': 'Me'})

    def test_online_name_in_config_folder(self):
        """online_name.txt where the game reads it (runtime/config_folder.h): config/ once the game has made it
        (config/version.ini), else the folder itself; online_server.txt stays the folder's own."""
        with tempfile.TemporaryDirectory() as tmp, unittest.mock.patch.object(il, 'ROOT', tmp), \
                unittest.mock.patch.object(il, 'detected_folders', lambda: {'game': None, 'keys': None, 'firmware': None}), \
                unittest.mock.patch.object(il, 'files_ready', return_value=True), \
                unittest.mock.patch.object(il, 'venv_python', return_value=sys.executable), \
                unittest.mock.patch.object(il, 'ask', side_effect=AssertionError('asked')), \
                contextlib.redirect_stdout(io.StringIO()):
            Path(tmp, 'online_name.txt').write_text('Old Name\n')
            self.assertEqual(il.config_file('online_name.txt'), os.path.join(tmp, 'online_name.txt'))
            self.assertEqual(il.step_files(self.args(dry_run=True))['name'], 'Old Name')
            os.makedirs(os.path.join(tmp, 'config'))
            Path(tmp, 'config', 'version.ini').write_text('version = 1\n')
            Path(tmp, 'config', 'online_name.txt').write_text('Made-up Name\n')
            self.assertEqual(il.config_file('online_name.txt'), os.path.join(tmp, 'config', 'online_name.txt'))
            self.assertEqual(il.config_file('online_server.txt'), os.path.join(tmp, 'online_server.txt'))
            self.assertEqual(il.step_files(self.args(dry_run=True))['name'], 'Made-up Name')
            self.assertEqual(il.step_files(self.args(online_name='New Name'))['name'], 'New Name')
            self.assertEqual(Path(tmp, 'config', 'online_name.txt').read_text(), 'New Name\n')
            self.assertEqual(Path(tmp, 'online_name.txt').read_text(), 'Old Name\n')   # (the old file as it was)
            Path(tmp, 'config', 'online_server.txt').write_text('off\n')
            self.assertEqual(il.config_file('online_server.txt'), os.path.join(tmp, 'config', 'online_server.txt'))

    def test_a_named_game_folder_is_looked_at(self):
        with unittest.mock.patch.object(il, 'files_ready', side_effect=AssertionError('checked')),                 unittest.mock.patch.object(il, 'venv_python', return_value=sys.executable),                 unittest.mock.patch.object(il, 'check_keys', return_value=(False, 'no')),                 contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaises(il.Stop):   # (not interactive: the keys folder it was given is no good)
                il.step_files(self.args(game='/g', keys='/k', firmware='/f', yes=True))

    def test_build_command_has_only_the_folders_given(self):
        seen = []
        run = lambda cmd, **kw: seen.append(cmd) or types.SimpleNamespace(returncode=0)   # noqa: E731
        with unittest.mock.patch.object(il.subprocess, 'run', run), contextlib.redirect_stdout(io.StringIO()):
            il.step_build(self.args(), {'game': None, 'keys': None, 'firmware': None})
            il.step_build(self.args(), {'game': '/g', 'keys': '/k', 'firmware': '/f'})
            il.step_build(self.args(), {'game': '/g', 'keys': '/k', 'firmware': None})
        self.assertNotIn('--game', seen[0])
        self.assertNotIn('--no-firmware', seen[0])   # (read already: build_game.py knows how the fonts were done)
        self.assertEqual(seen[1][seen[1].index('--game') + 1], '/g')
        self.assertEqual(seen[1][seen[1].index('--firmware') + 1], '/f')
        self.assertNotIn('--no-firmware', seen[1])
        self.assertIn('--no-firmware', seen[2])   # (none chosen: the open fonts, not asked again by the build)
        self.assertNotIn('--firmware', seen[2])


class TtyInput(io.StringIO):
    def isatty(self):
        return True


class DraggedFolderTests(unittest.TestCase):
    """A folder dragged into the terminal at a question comes as the shell would quote it."""

    def answer(self, text):
        with unittest.mock.patch("builtins.input", return_value=text):
            return il.ask("Keys folder", "/before", True)

    @unittest.skipIf(os.name == "nt", "a Linux terminal's paths")
    def test_as_konsole_and_others_write_it(self):
        with tempfile.TemporaryDirectory() as tmp:
            for name in ("keys", "La mia cartella", "L'altra", "Nonni'", 'the "best" one'):
                path = os.path.join(tmp, name)
                os.mkdir(path)
                for text in ("'" + path.replace("'", "'\\''") + "' ", shlex.quote(path), path, path + " ",
                             re.sub(r"([ '\"])", r"\\\1", path)):
                    self.assertEqual(self.answer(text), path, text)

    def test_the_rest_as_before(self):
        self.assertEqual(self.answer(""), "/before")
        self.assertEqual(self.answer('"/not there/L\'altra"'), "/not there/L'altra")
        self.assertEqual(self.answer("/not there/L'altra"), "/not there/L'altra")
        self.assertEqual(self.answer("'~/My Keys'"), os.path.expanduser("~/My Keys"))
        for name in ("O'Brien", "Mario 64", "A\\B"):   # (an online name)
            self.assertEqual(self.answer(name), name)


class OtherPythonTests(unittest.TestCase):
    """(0.6.5) The system's Python went from 3.14 to 3.15: the venv's link starts the new one, without the packages and without pip."""

    def test_a_venv_without_pip_and_packages_is_made_anew(self):
        for there, usable in (((), False), (('pip',), True), (('Cryptodome', 'PIL'), True), (('Cryptodome',), False)):
            with tempfile.TemporaryDirectory() as folder:
                for name in there:
                    (Path(folder) / f'{name}.py').write_text('')
                code = f'import sys; sys.path[:] = [{folder!r}] + [p for p in sys.path if "site-packages" not in p and "dist-packages" not in p]\n' + il.VENV_USABLE
                self.assertEqual(subprocess.run([sys.executable, '-S', '-c', code]).returncode == 0, usable, there)

    def steps(self, usable):
        with tempfile.TemporaryDirectory() as folder:
            venv, ran = Path(folder) / 'venv', []
            (venv / 'bin').mkdir(parents=True)
            (venv / 'bin' / 'python').write_text('')
            (venv / 'old.txt').write_text('')

            def run(cmd, **kw):
                ran.append(cmd)
                return types.SimpleNamespace(returncode=0 if usable or il.VENV_USABLE not in cmd else 1, stdout='3.15.3\n')
            with unittest.mock.patch.object(il, 'VENV', str(venv)), unittest.mock.patch.object(il, 'ROOT', folder), \
                    unittest.mock.patch.object(il.subprocess, 'run', run), unittest.mock.patch.object(il, 'step_python_optional', lambda py: None), contextlib.redirect_stdout(io.StringIO()):
                il.step_python(types.SimpleNamespace(dry_run=False))
            return [sys.executable, '-m', 'venv', str(venv)] in ran, (venv / 'old.txt').exists()

    def test_the_step(self):
        self.assertEqual(self.steps(False), (True, False))
        self.assertEqual(self.steps(True), (False, True))


class LostFolderTests(unittest.TestCase):
    def test_the_launcher_is_told_which_folder(self):
        for key, told in (('game', True), ('keys', True), ('firmware', False)):
            with contextlib.redirect_stdout(io.StringIO()) as out:
                try:
                    il.ask_folder(key, '/gone', lambda value: (False, 'Problem: there is no such folder.'), False)
                except il.Stop as stop:
                    self.assertIn(f'The {key} folder cannot be used: there is no such folder.', str(stop))
            self.assertEqual(f'__OPENSMASH_NEED_FOLDER__ {key}\n' in out.getvalue(), told, key)


class NoFirmwareTests(unittest.TestCase):
    """Step 6 with the firmware optional (only for the console's own fonts): none found, --no-firmware, none typed."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='linux-firmware-test-')
        self.addCleanup(self.temp.cleanup)
        self.top = Path(self.temp.name)
        self.dirs = {n: self.top / n for n in ('game', 'keys', 'firmware', 'emulator firmware')}
        for d in self.dirs.values():
            d.mkdir()
        (self.dirs['keys'] / 'prod.keys').write_text('')
        (self.dirs['keys'] / 'title.keys').write_text('')
        (self.dirs['firmware'] / '0100.nca').write_bytes(b'')   # (a made-up firmware: an .nca file is all the check looks at)

    def args(self, **kw):
        return types.SimpleNamespace(**{**dict(game=str(self.dirs['game']), keys=str(self.dirs['keys']), firmware=None,
                                               dry_run=False, online_name='Me', yes=True, jobs=None, skip_build=False), **kw})

    def files(self, a, found_firmware=None, typed=None):
        found = {'game': None, 'keys': None, 'firmware': found_firmware}
        stdin = TtyInput() if typed is not None else io.StringIO()
        with unittest.mock.patch.object(il, 'ROOT', str(self.top)), \
                unittest.mock.patch.object(il, 'detected_folders', lambda: dict(found)), \
                unittest.mock.patch.object(il, 'scan_game', lambda folder, keys: (True, 'the game: 13.0.5')), \
                unittest.mock.patch.object(il.sys, 'stdin', stdin), \
                unittest.mock.patch('builtins.input', side_effect=list(typed or []) or AssertionError('asked')), \
                contextlib.redirect_stdout(io.StringIO()) as out:
            files = il.step_files(a)
        return files, out.getvalue()

    def test_none_found(self):
        files, out = self.files(self.args())
        self.assertIsNone(files['firmware'])
        self.assertIn('firmware: (none) - optional; without it the game uses the open fonts of third_party/fonts_open', out)
        self.assertEqual(files['game'], str(self.dirs['game']))

    def test_no_firmware_over_the_one_found(self):
        files, _out = self.files(self.args(firmware=''), found_firmware=str(self.dirs['firmware']))
        self.assertIsNone(files['firmware'])

    def test_found_and_given_as_before(self):
        files, _out = self.files(self.args(), found_firmware=str(self.dirs['firmware']))
        self.assertEqual(files['firmware'], str(self.dirs['firmware']))

    def test_a_wrong_one_does_not_stop_the_setup(self):
        # (0.6.3 on CachyOS: the launcher filled in an emulator's empty folder, and eight setups in a row stopped here)
        for wrong in (self.dirs['emulator firmware'], self.top / 'gone'):
            files, out = self.files(self.args(firmware=str(wrong)))
            self.assertIsNone(files['firmware'])
            self.assertEqual(files['game'], str(self.dirs['game']))
            self.assertIn('going on without it, with the open fonts', out)
        with self.assertRaises(il.Stop) as stop:   # (the keys and the game are needed)
            self.files(self.args(keys=str(self.top / 'gone')))
        self.assertIn('Name it with --keys (see', str(stop.exception))

    def test_asked(self):
        # the question says it is optional and what for; Enter on nothing, or none over the one found, is none
        a = self.args(yes=False, game=None, keys=None)
        typed = [str(self.dirs['keys']), '', str(self.dirs['game'])]
        files, out = self.files(a, typed=typed)
        self.assertIsNone(files['firmware'])
        self.assertIn('The firmware is optional', out)
        self.assertIn('Chinese, Japanese and Korean', out)
        files, out = self.files(a, found_firmware=str(self.dirs['firmware']), typed=[str(self.dirs['keys']), 'none',
                                                                                   str(self.dirs['game'])])
        self.assertIsNone(files['firmware'])
        files, out = self.files(a, found_firmware=str(self.dirs['firmware']), typed=[str(self.dirs['keys']), '',
                                                                                   str(self.dirs['game'])])
        self.assertEqual(files['firmware'], str(self.dirs['firmware']))

    def test_an_emulator_folder_without_firmware_is_not_suggested(self):
        c = {'keys': [], 'game': [], 'firmware': [str(self.dirs['emulator firmware']), str(self.dirs['firmware'])]}
        with unittest.mock.patch.object(il, 'ROOT', str(self.top)), \
                unittest.mock.patch.object(il, 'folder_candidates', lambda *x: c):
            self.assertEqual(il.detected_folders()['firmware'], str(self.dirs['firmware']))
            c['firmware'] = c['firmware'][:1]   # (an emulator installed without its firmware)
            self.assertIsNone(il.detected_folders()['firmware'])


class CheckToolsTests(unittest.TestCase):
    def test_missing_header_named(self):
        # SDL2's headers gone (SteamOS): the check says which file, before trying the compiler
        ns = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_check')['build'].__globals__
        import cc
        tc = types.SimpleNamespace(DXVK_LIBS='dxvk', DXVK_INCLUDE='include', VKD3D_SRC='vkd3d', TOOLCHAIN='deps', LLVM='/usr/bin',
                                   CLANG='/usr/bin/clang', TARGET=[], KIT=False, clang_major=lambda folder: cc.MIN_CLANG)
        ns.update(linux_toolchain=lambda: tc, log=lambda msg='': None)
        with unittest.mock.patch('shutil.which', return_value='/usr/bin/bison'), \
                unittest.mock.patch('os.path.exists', side_effect=lambda p: not p.endswith('SDL.h')), \
                unittest.mock.patch('subprocess.run') as run:
            with self.assertRaises(ns['Failed']) as failed:
                ns['check_linux_tools']()
        self.assertIn('SDL2/SDL.h missing from /usr/include', str(failed.exception))
        run.assert_not_called()
        tc.clang_major = lambda folder: cc.MIN_CLANG - 1   # (a distribution's older clang: said first)
        with self.assertRaisesRegex(ns['Failed'], 'is clang 16: OpenSmash needs clang 17 or newer'):
            ns['check_linux_tools']()


class GenerateOnlyTests(unittest.TestCase):
    def test_no_compile_no_link(self):
        """recomp.py all --generate-only: every module's C, stamped; nothing compiled or linked."""
        own = unittest.mock.patch.dict(os.environ)   # (build_all sets SSBU_OCC=0 for its own run; left behind, it changed test_mac_build)
        own.start()
        self.addCleanup(own.stop)
        g = runpy.run_path(str(ROOT / 'tools/recomp.py'), run_name='recomp_generate')['build_all'].__globals__
        done = []
        with tempfile.TemporaryDirectory() as tmp:
            exefs = os.path.join(tmp, 'exefs')
            os.makedirs(exefs)
            for n in ('main', 'sdk'):
                open(os.path.join(exefs, n), 'wb').close()
            stamps = []

            def compile_dirs(targets, jobs, shown=None, steps=None, fatal=None, done=None, longest=False, made=None):   # (one pool: every module)
                for t in targets:
                    done(t)   # (build_all's stamp writer, not the list above)
                compiled.append([os.path.basename(t) for t in targets])
                return []
            compiled = []
            g.update(
                ROOT=tmp, TREE=tmp, NRO_DIR=os.path.join(tmp, 'nro'),
                module_paths=lambda e: {'main': os.path.join(e, 'main'), 'sdk': os.path.join(e, 'sdk')},
                check=lambda e, mods=None: 0, tools_fingerprint=lambda: 'fp', image=lambda nso, img, mod=None: done.append(('image', nso)),
                Module=lambda nso, unpacked=None: types.SimpleNamespace(build_id='b' * 64, text=types.SimpleNamespace(mem=0, end=4000)),
                MODULES={'main': 1, 'sdk': 2}, stale_files=lambda target: [],
                hook_imports=lambda mods, graphs=None: {},   # (tools/hooks.txt's exact callees: not this test's, and it lists one now)
                build=lambda nso, target, jobs, per_file, imports=None, mod=None: done.append(('build', os.path.basename(target))),
                compile_dirs=compile_dirs,
                link=lambda dirs, exe, steps=None: done.append(('link', exe)) or True,
                modcache=types.SimpleNamespace(build_info=lambda t: None, find_built=lambda *x: None, by_meaning=lambda: False,
                                               fingerprint=lambda text, legacy=None: text,   # (with our own compiler on, Linux's default)
                                               write_stamp=lambda t, *x: stamps.append(os.path.basename(t))))
            no_title = unittest.mock.patch.object(g['progress'], 'save_title', return_value=None)   # (the bar's)
            with contextlib.redirect_stdout(io.StringIO()), no_title:
                self.assertTrue(g['build_all'](exefs, os.path.join(tmp, 'build'), 4, False))
            self.assertEqual([d for d in done if d[0] in ('compile', 'link')], [])
            self.assertEqual([d[1] for d in done if d[0] == 'build'], ['main', 'sdk'])
            self.assertEqual(stamps, ['main', 'sdk'])
            done.clear()
            with contextlib.redirect_stdout(io.StringIO()), no_title:
                self.assertTrue(g['build_all'](exefs, os.path.join(tmp, 'build'), 4))   # (the Windows build: both)
            self.assertEqual(compiled, [['main', 'sdk']])   # (both modules in one pool)
            self.assertEqual([d[0] for d in done if d[0] == 'link'], ['link'])
            compiled.clear()   # (SSBU_ONE_QUEUE=0: module after module, as before)
            g['one_queue'] = lambda: False
            with contextlib.redirect_stdout(io.StringIO()), no_title:
                self.assertTrue(g['build_all'](exefs, os.path.join(tmp, 'build'), 4))
            self.assertEqual(compiled, [['main'], ['sdk']])


def find_bash():
    """A bash that runs scripts here (on Windows, Git's; not WSL's launcher), or None."""
    candidates = [shutil.which('bash')]
    if os.name == 'nt':
        git = shutil.which('git')
        if git:
            candidates.insert(0, str(Path(git).resolve().parent.parent / 'bin' / 'bash.exe'))
    for c in candidates:
        if c and os.path.isfile(c) and 'system32' not in c.lower():
            try:
                if subprocess.run([c, '-c', 'readlink -f .'], capture_output=True, timeout=30).returncode == 0:
                    return c
            except (OSError, subprocess.TimeoutExpired):
                pass
    return None


BASH = find_bash()


def bash_major():
    try:
        return int(subprocess.run([BASH, '-c', 'echo $BASH_VERSINFO'], capture_output=True, text=True, timeout=30).stdout)
    except (OSError, TypeError, ValueError, subprocess.TimeoutExpired):
        return 0


# (scripts/common.sh's go_online compares with ${x,,}. Every Linux the game runs on has bash 4 or newer; macOS has 3.2, and launchers of its own)
needs_bash_4 = unittest.skipUnless(bash_major() >= 4, "the Linux launcher's online part needs bash 4 or newer")


@unittest.skipUnless(BASH, 'needs bash')
class LauncherTests(unittest.TestCase):
    """The launchers of a folder built on Linux (play-ssbu.sh and the rest) run the package's
    launchers for it: build-linux/ssbu with dump/modules, from the folder, after their checks."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='launcher-test-')
        self.addCleanup(self.temp.cleanup)
        self.top = Path(self.temp.name) / 'Win Smash'
        top = self.top
        for name in ('play-ssbu.sh', 'launchers/play-ssbu-offline.sh'):   # (one at the top, one in launchers/)
            (top / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(ROOT / name, top / name)
        shutil.copytree(ROOT / 'tools' / 'linux' / 'bundle', top / 'tools' / 'linux' / 'bundle')
        (top / 'build-linux').mkdir()
        (top / 'dump' / 'modules').mkdir(parents=True)
        data = top / 'game.nca'
        data.write_bytes(b'data')
        (top / 'dump' / 'modules' / 'romfs.cfg').write_text(f'{data.as_posix()}\n1234\n', newline='\n')
        (top / 'online_server.txt').write_text('off\n', newline='\n')
        # the game: says how it was started; ldd and ldconfig: the libraries are there
        (top / 'build-linux' / 'ssbu').write_text('#!/usr/bin/env bash\necho "GAME $PWD | $*"\n', newline='\n')
        fake = Path(self.temp.name) / 'bin'
        fake.mkdir()
        (fake / 'ldd').write_text('#!/usr/bin/env bash\necho "libSDL2-2.0.so.0 => /usr/lib/libSDL2-2.0.so.0"\n', newline='\n')
        (fake / 'ldconfig').write_text('#!/usr/bin/env bash\necho "libvulkan.so.1 (libc6,x86-64) => /usr/lib/libvulkan.so.1"\n', newline='\n')
        for tool in ('ldd', 'ldconfig'):   # (executable, or PATH skips them outside Windows)
            (fake / tool).chmod(0o755)
        self.env = {**os.environ, 'VK_ICD_FILENAMES': 'icd.json'}
        self.path = fake

    def run_launcher(self, name):
        script = f'export PATH="$(cygpath -u "{self.path}" 2>/dev/null || echo "{self.path}"):$PATH"; cd /; bash "$1"'
        return subprocess.run([BASH, '-c', script, 'x', str(self.top / name)], capture_output=True, text=True,
                              env=self.env, timeout=60)

    def test_offline(self):
        r = self.run_launcher('launchers/play-ssbu-offline.sh')
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        game = [line for line in r.stdout.splitlines() if line.startswith('GAME ')]
        self.assertEqual(len(game), 1, r.stdout)
        self.assertTrue(game[0].endswith('| dump/modules --status 30'), game[0])
        self.assertIn('Win Smash |', game[0])   # (started from the folder above launchers/)
        self.assertTrue((self.top / 'build' / 'play.log').exists())

    @needs_bash_4
    def test_online_off_plays_offline(self):
        r = self.run_launcher('play-ssbu.sh')
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('Playing offline (no lobby in online_server.txt).', r.stdout)

    @needs_bash_4
    def test_online_files_in_config_folder(self):
        """Once the game has made config/ (runtime/config_folder.h: its version.ini), online_name.txt is read
        there; online_server.txt stays the port's own until there is one there."""
        (self.top / 'online_server.txt').write_text('lobby.example:39421 FRIENDS\n', newline='\n')
        (self.top / 'online_name.txt').write_text('Old Name\n', newline='\n')
        (self.top / 'config').mkdir()
        (self.top / 'config' / 'version.ini').write_text('version = 1\n', newline='\n')
        (self.top / 'config' / 'online_name.txt').write_text('Made-up Name\n', newline='\n')
        r = self.run_launcher('play-ssbu.sh')
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('Online: lobby lobby.example:39421 (lobby code FRIENDS), as Made-up Name.', r.stdout)
        (self.top / 'config' / 'online_server.txt').write_text('off\n', newline='\n')
        r = self.run_launcher('play-ssbu.sh')
        self.assertIn('Playing offline (no lobby in online_server.txt).', r.stdout)

    def test_data_gone(self):
        (self.top / 'game.nca').unlink()
        r = self.run_launcher('launchers/play-ssbu-offline.sh')
        self.assertNotEqual(r.returncode, 0)
        self.assertIn('The game data is not where it was when the game was built', r.stdout)
        self.assertNotIn('GAME ', r.stdout)

    def test_not_built(self):
        (self.top / 'build-linux' / 'ssbu').unlink()
        r = self.run_launcher('launchers/play-ssbu-offline.sh')
        self.assertNotEqual(r.returncode, 0)
        self.assertIn('The game is not built yet (build-linux/ssbu): run  bash install-opensmash.sh', r.stdout)


@unittest.skipUnless(BASH, 'needs bash')
class AnswerTests(unittest.TestCase):
    def ask(self, head, body):
        """http()'s answer from a server on this PC that sends these bytes and hangs up"""
        import socket
        import threading
        with socket.create_server(("127.0.0.1", 0)) as server:
            def serve():
                with server.accept()[0] as c:
                    c.recv(4096)
                    c.sendall(b"HTTP/1.1 200 OK\r\nConnection: close\r\n" + head + b"\r\n" + body)
            t = threading.Thread(target=serve)
            t.start()
            try:
                with unittest.mock.patch.dict(os.environ, {"no_proxy": "*"}):
                    return il.http(f"http://127.0.0.1:{server.getsockname()[1]}/")
            finally:
                t.join()

    def test_whole(self):
        self.assertEqual(self.ask(b"Content-Length: 5\r\n", b"12345"), (200, b"12345", None))
        self.assertEqual(self.ask(b"", b"123"), (200, b"123", None))   # (no length said)

    def test_cut_short(self):
        self.assertEqual(self.ask(b"Content-Length: 50\r\n", b"12345"), (0, None, "the answer was cut short (5 of 50 bytes)"))
        code, body, error = self.ask(b"Transfer-Encoding: chunked\r\n", b"32\r\n12345")
        self.assertEqual((code, body), (0, None))
        self.assertTrue(error)


class ScriptSyntaxTests(unittest.TestCase):
    def test_bash_syntax(self):
        scripts = [ROOT / n for n in il.LAUNCHERS] + sorted((ROOT / 'tools' / 'linux' / 'bundle').rglob('*.sh'))
        for s in scripts:
            r = subprocess.run([BASH, '-n', str(s)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, f'{s.name}: {r.stderr}')
            self.assertNotIn(b'\r\n', s.read_bytes(), s.name)


if __name__ == '__main__':
    unittest.main()
