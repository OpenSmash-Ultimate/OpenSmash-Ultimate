"""The installer's decisions (tools/install_opensmash.ps1): its pure functions, run in Windows
PowerShell with made-up inputs. No downloads, no installs, no game files."""
from pathlib import Path
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
import zipfile

ROOT = Path(__file__).resolve().parent.parent
PS = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
SCRIPT = ROOT / 'tools/install_opensmash.ps1'


def USER_SID():
    return subprocess.run(['whoami', '/user', '/fo', 'csv', '/nh'], capture_output=True, text=True, check=True).stdout.strip().rsplit('"', 2)[1]


def ps_text(script):
    """What PowerShell prints running `script` with the installer's functions loaded (its host output)."""
    command = f". '{SCRIPT}'; {script}"
    r = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command],
                       capture_output=True, text=True, errors='replace')
    return r.stdout + r.stderr


def ps(expression):
    """The JSON of a PowerShell expression evaluated with the installer's functions loaded."""
    command = f". '{SCRIPT}'; {expression} | ConvertTo-Json -Compress -Depth 6"
    r = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command],
                       capture_output=True, text=True)
    if r.returncode or not r.stdout.strip():
        raise AssertionError(r.stdout + r.stderr)
    return json.loads(r.stdout)


SDL_RELEASES = json.dumps([
    {"tag_name": "release-3.5.0", "prerelease": True, "draft": False,
     "assets": [{"name": "SDL3-devel-3.5.0-VC.zip", "browser_download_url": "https://x/pre.zip", "digest": "sha256:" + "a" * 64}]},
    {"tag_name": "release-3.4.20", "prerelease": False, "draft": False,
     "assets": [{"name": "SDL3-devel-3.4.20-mingw.zip", "browser_download_url": "https://x/mingw.zip"}]},
    {"tag_name": "release-3.4.16", "prerelease": False, "draft": False,
     "assets": [{"name": "SDL3-devel-3.4.16-VC.zip", "browser_download_url": "https://x/16.zip", "digest": "sha256:" + "b" * 64}]},
    {"tag_name": "release-3.4.18", "prerelease": False, "draft": False,
     "assets": [{"name": "SDL3-3.4.18.tar.gz", "browser_download_url": "https://x/src.tar.gz"},
                {"name": "SDL3-devel-3.4.18-VC.zip", "browser_download_url": "https://x/18.zip", "digest": "sha256:" + "C" * 64}]},
    {"tag_name": "release-2.32.0", "prerelease": False, "draft": False,
     "assets": [{"name": "SDL2-devel-2.32.0-VC.zip", "browser_download_url": "https://x/sdl2.zip"}]},
])


# Step-CheckPc's surroundings, made up: Windows 10 build 19045 with a Ryzen and 40 GB, a drive whose free space is not
# known, a .NET whose C# compiler is broken (Add-Type throws), and a $Root with no build folder (no build\isa.txt)
PC_MOCKS = ("function Add-Type { throw '(0) : Unable to find messages file ''cscui.dll''' }; "
            "function Get-PSDrive { $null }; "
            "function Get-CimInstance { [CmdletBinding()] param([string]$ClassName) switch ($ClassName) { "
            "'Win32_OperatingSystem' { [pscustomobject]@{ Caption = 'Microsoft Windows 10 Home'; Version = '10.0.19045'; "
            "BuildNumber = '19045'; OSArchitecture = '64-bit' } } "
            "'Win32_Processor' { [pscustomobject]@{ Name = 'AMD Ryzen 7 3700X 8-Core Processor' } } "
            "'Win32_ComputerSystem' { [pscustomobject]@{ TotalPhysicalMemory = 40GB } } } }; "
            "$Root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()); ")
PC_STEP = "try { Step-CheckPc } catch { 'STOPPED: ' + $_.Exception.Message }"


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class InstallerDecisionTests(unittest.TestCase):
    def test_python_embed_url_newest_of_the_minor(self):
        listing = 'href="3.14.6/" href="3.9.1/" href="3.14.8/" href="3.15.0/" href="3.14.10/"'
        got = ps(f"@{{ pick = (Get-PythonEmbedUrl '{listing}' '3.14' '3.14.0'); none = (Get-PythonEmbedUrl '' '3.14' '3.14.8') }}")
        self.assertEqual(got['pick']['Version'], '3.14.10')
        self.assertEqual(got['pick']['Url'], 'https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip')
        self.assertEqual(got['none']['Version'], '3.14.8')
        self.assertTrue(got['none']['Url'].endswith('/3.14.8/python-3.14.8-embed-amd64.zip'))

    def test_sdl3_asset_newest_release_with_a_vc_zip(self):
        releases = SDL_RELEASES.replace("'", "''")
        got = ps(f"$r = (Select-Sdl3Asset ('{releases}' | ConvertFrom-Json)); @{{ v = $r.Version.ToString(); url = $r.Url; sha = $r.Sha256; name = $r.Name }}")
        self.assertEqual(got['v'], '3.4.18')   # not the prerelease 3.5.0, not 3.4.20 without a VC zip
        self.assertEqual(got['url'], 'https://x/18.zip')
        self.assertEqual(got['sha'], 'c' * 64)
        self.assertEqual(got['name'], 'SDL3-devel-3.4.18-VC.zip')

    def test_sdl3_asset_without_digest_or_releases(self):
        releases = json.dumps([{"tag_name": "release-3.4.4", "prerelease": False, "draft": False,
                                "assets": [{"name": "SDL3-devel-3.4.4-VC.zip", "browser_download_url": "https://x/4.zip"}]}])
        got = ps(f"$r = (Select-Sdl3Asset ('{releases}' | ConvertFrom-Json)); @{{ v = $r.Version.ToString(); sha = $r.Sha256; none = (Select-Sdl3Asset @()) }}")
        self.assertEqual(got['v'], '3.4.4')
        self.assertIsNone(got['sha'])
        self.assertIsNone(got['none'])

    def test_visual_studio_arguments(self):
        got = ps("@{ install = (Get-VsBuildToolsArguments 'Microsoft.VisualStudio.BuildTools'); "
                 "bt = (Get-VsModifyArguments 'C:\\VS\\BuildTools' 'Microsoft.VisualStudio.Product.BuildTools'); "
                 "community = (Get-VsModifyArguments 'C:\\VS\\Community' 'Microsoft.VisualStudio.Product.Community') }")
        install = got['install']
        self.assertEqual(install[:3], ['install', '--id', 'Microsoft.VisualStudio.BuildTools'])
        self.assertIn('--accept-package-agreements', install)
        self.assertIn('--accept-source-agreements', install)
        override = install[install.index('--override') + 1]
        for part in ('--passive', '--wait', '--norestart', '--add Microsoft.VisualStudio.Workload.VCTools',
                     '--add Microsoft.VisualStudio.Component.VC.Llvm.Clang', '--includeRecommended'):
            self.assertIn(part, override)
        self.assertEqual(got['bt'][:3], ['modify', '--installPath', 'C:\\VS\\BuildTools'])
        self.assertIn('Microsoft.VisualStudio.Workload.VCTools', got['bt'])
        self.assertIn('Microsoft.VisualStudio.Workload.NativeDesktop', got['community'])
        self.assertIn('Microsoft.VisualStudio.Component.VC.Llvm.Clang', got['community'])
        self.assertIn('--passive', got['community'])
        self.assertNotIn('--wait', got['community'])   # (setup.exe does not take it)
        self.assertIn('--wait', override)              # (the bootstrapper winget runs does)

    def test_visual_studio_modify_command_line(self):
        # setup.exe gets one quoted command line (a list reached it unquoted: the path broke at its
        # spaces, exit code 87), no --wait, which only the bootstrapper takes, and administrator
        # rights from the start (without them it refuses --passive: exit code 5007)
        path = 'C:\\Program Files\\Microsoft Visual Studio\\2022\\Community'
        with tempfile.TemporaryDirectory(prefix='installer-test-') as tmp:
            Path(tmp, 'setup.exe').write_bytes(b'')
            script = (f"$VsInstallerDir = '{tmp}'; $global:n = 0; "
                      "function Install-PortableCompiler { 'failed' }; "   # (the download route first; it failed)
                      "function Test-Compiler { $global:n++; @{ Ok = ($global:n -gt 1); Output = 'clang-cl: ok' } }; "
                      f"function Get-VsInstances {{ @{{ Path = '{path}'; Product = 'Microsoft.VisualStudio.Product.Community' }} }}; "
                      "function Start-Process { param($FilePath, $ArgumentList, $Verb, [switch]$Wait, [switch]$PassThru) "
                      "  $global:seen = $ArgumentList; $global:verb = $Verb; "
                      "  if ($global:code -eq 'declined') { throw 'The operation was canceled by the user.' } "
                      "  [pscustomobject]@{ ExitCode = $global:code } }; ")
            out = ps_text(script + "$global:code = 0; Step-Compiler; 'IS STRING: ' + ($global:seen -is [string]); "
                          "'VERB: ' + $global:verb; 'LINE: ' + $global:seen")
            self.assertIn('IS STRING: True', out)
            self.assertIn('VERB: RunAs', out)
            line = out.split('LINE: ', 1)[1].strip()
            r = subprocess.run(f'"{sys.executable}" -c "import sys, json; print(json.dumps(sys.argv[1:]))" {line}',
                               capture_output=True, text=True)
            argv = json.loads(r.stdout)
            self.assertEqual(argv[:3], ['modify', '--installPath', path])
            self.assertIn('--passive', argv)
            self.assertNotIn('--wait', argv)
            out = ps_text(script + "$global:code = 8006; try { Step-Compiler } catch { 'STOPPED: ' + $_.Exception.Message }")
            self.assertIn('STOPPED: The Visual Studio Installer could not add the C++ tools: Visual Studio is running', out)
            self.assertIn('(code 8006)', out)
            out = ps_text(script + "$global:code = 'declined'; try { Step-Compiler } catch { 'STOPPED: ' + $_.Exception.Message }")
            self.assertIn('STOPPED: The Visual Studio Installer needs administrator rights', out)
            self.assertIn('click Yes when Windows asks', out)

    def test_visual_studio_exit_codes(self):
        got = ps("@{ ok = (Get-VsExitMessage 0); reboot = (Get-VsExitMessage 3010); running = (Get-VsExitMessage 8006); "
                 "bad = (Get-VsExitMessage 87); blocked = (Get-VsExitMessage 5007); other = (Get-VsExitMessage 1603) }")
        self.assertIsNone(got['ok'])
        self.assertIsNone(got['reboot'])
        self.assertIn('close it', got['running'])
        self.assertIn('options', got['bad'])
        self.assertIn('administrator rights', got['blocked'])
        self.assertEqual(got['other'], 'it stopped')

    def test_folder_candidates_and_resolution(self):
        got = ps("$c = Get-FolderCandidates 'C:\\Users\\me\\AppData\\Roaming' 'C:\\Users\\me'; "
                 "$have = @('C:\\Users\\me\\AppData\\Roaming\\Ryujinx\\system', 'C:\\Users\\me\\.switch'); "
                 "@{ keys0 = $c.Keys[0]; firmware0 = $c.Firmware[0]; game0 = $c.Game[0]; "
                 "ryu = (Resolve-FirstExisting $c.Keys { param($p) $have -contains $p }); "
                 "none = (Resolve-FirstExisting $c.Game { param($p) $false }); "
                 "ryugame = ($c.Game -contains 'C:\\Users\\me\\AppData\\Roaming\\Ryujinx\\bis\\user\\Contents\\registered'); "
                 "ryufw = ($c.Firmware -contains 'C:\\Users\\me\\AppData\\Roaming\\Ryujinx\\bis\\system\\Contents\\registered'); "
                 "switch = ($c.Keys -contains 'C:\\Users\\me\\.switch') }")
        self.assertEqual(got['keys0'], 'C:\\Users\\me\\AppData\\Roaming\\yuzu\\keys')
        self.assertEqual(got['firmware0'], 'C:\\Users\\me\\AppData\\Roaming\\yuzu\\nand\\system\\Contents\\registered')
        self.assertEqual(got['game0'], 'C:\\Users\\me\\AppData\\Roaming\\yuzu\\nand\\user\\Contents\\registered')
        self.assertEqual(got['ryu'], 'C:\\Users\\me\\AppData\\Roaming\\Ryujinx\\system')   # the first that exists
        self.assertIsNone(got['none'])
        self.assertTrue(got['ryugame'] and got['ryufw'] and got['switch'])

    def test_firmware_optional(self):
        # (only for the fonts: none is fine, a folder that is named must be a firmware; an emulator's is suggested only
        # when it has one)
        with tempfile.TemporaryDirectory() as tmp:
            fw, empty = os.path.join(tmp, 'fw'), os.path.join(tmp, 'empty')
            for d in (fw, empty):
                os.makedirs(d)
            open(os.path.join(fw, '0100.nca'), 'w').close()
            got = ps(f"@{{ none = (Test-FirmwareFolder ''); empty = (Test-FirmwareFolder '{empty}'); "
                     f"gone = (Test-FirmwareFolder '{tmp}\\missing'); fw = (Test-FirmwareFolder '{fw}') }}")
            self.assertTrue(got['none']['Ok'])
            self.assertIn('the open fonts of third_party\\fonts_open', got['none']['Text'])
            self.assertEqual([got['empty']['Ok'], got['gone']['Ok'], got['fw']['Ok']], [False, False, True])
            detect = ("function Get-SavedFolders { @{} }; "
                      "function Get-FolderCandidates { @{ Keys = @(); Firmware = $global:fws; Game = @() } }; ")
            got = ps(detect + f"$global:fws = @('{empty}', '{fw}'); $a = (Get-DetectedFolders).Firmware; "
                     f"$global:fws = @('{empty}'); @{{ a = $a; b = (Get-DetectedFolders).Firmware }}")
            self.assertEqual(got['a'], fw)
            self.assertIsNone(got['b'])

    def test_build_with_and_without_firmware(self):
        out = ps_text("$DryRun = $true; $Script:Python = @('python'); "
                      "Step-Build @{ Game = 'D:\\G'; Keys = 'D:\\K'; Firmware = '' } | Out-Null; "
                      "Step-Build @{ Game = 'D:\\G'; Keys = 'D:\\K'; Firmware = 'D:\\F' } | Out-Null")
        self.assertIn('--game D:\\G --keys D:\\K --no-firmware', out)
        self.assertIn('--game D:\\G --keys D:\\K --firmware D:\\F', out)

    def test_update_build_answers_use_saved_game_folders(self):
        with tempfile.TemporaryDirectory() as tmp:
            game, keys, fw = (os.path.join(tmp, n) for n in ('Game', 'Keys', 'Firmware'))
            for d in (game, keys, fw):
                os.makedirs(d)
            got = ps(f"$global:saved = @{{ game = '{game}'; keys = '{keys}'; firmware = '{fw}' }}; "
                     "function Get-SavedFolders { $global:saved }; "
                     "function Get-FolderCandidates { @{ Game = @(); Keys = @(); Firmware = @() } }; "
                     "$a = Get-UpdateBuildAnswers; "
                     "@{ game = $a.Game; keys = $a.Keys; firmware = $a.Firmware }")
            self.assertEqual(got, {'game': game, 'keys': keys, 'firmware': fw})

            # (a saved folder that is gone - moved, a drive unplugged - is left out, not an error: a game already set
            # up needs none, and the launcher has no setup to open; issue #340)
            os.rmdir(game)
            out = ps_text(f"$global:saved = @{{ game = '{game}'; keys = '{keys}' }}; "
                          "function Get-SavedFolders { $global:saved }; "
                          "function Get-FolderCandidates { @{ Game = @(); Keys = @(); Firmware = @() } }; "
                          "try { $a = Get-UpdateBuildAnswers; 'GAME: [' + $a.Game + '] KEYS: [' + $a.Keys + ']' } "
                          "catch { 'ERROR: ' + $_.Exception.Message }")
            self.assertIn(f'GAME: [] KEYS: [{keys}]', out)
            self.assertNotIn('ERROR', out)

    def test_current_build_reads_the_game_folder_again_for_dlc(self):
        # (issue #340: DLC added after the first build; no build is needed, but step 7 of build_game.py is run)
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(os.path.join(tmp, 'build'))
            Path(tmp, 'build', 'ssbu.exe').write_bytes(b'current game')
            Path(tmp, 'build', 'ssbu_game.dll').write_bytes(b'current game')
            run = (f"$Root = '{tmp}'; $DryRun = $false; $Rebuild = $false; $SkipBuild = $false; "
                   "$global:calls = [Collections.Generic.List[string]]::new(); "
                   "function Invoke-Python { param($Arguments) $a = @($Arguments); $a[0] = Split-Path $a[0] -Leaf; "
                   "$global:calls.Add($a -join ' '); if ($a[0] -eq 'build_game.py') { return $global:prep }; return 0 }; ")
            out = ps_text(run + "$global:prep = 0; "
                          "$r = Step-Build @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = '' }; "
                          "'RESULT: ' + $r; 'CALLS: ' + ($global:calls -join '|')")
            # (--std-plugins: the standard plugins are listed before the build, SSBU_PLUGINS_FIRST)
            self.assertIn('build_game.py --game D:\\Game --keys D:\\Keys --no-firmware --std-plugins --game-dll --prepare-only', out)
            self.assertIn('RESULT: True', out)
            self.assertNotIn('run OpenSmash.exe again', out)

            # (the folder can't be read: a warning, and the update goes on with the game as it was)
            out = ps_text(run + "$global:prep = 1; "
                          "$r = Step-Build @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = '' }; 'RESULT: ' + $r")
            self.assertIn('could not be read again', out)
            self.assertIn('RESULT: True', out)

            # (no game folder - the update's, gone since: nothing is read, nothing stops)
            out = ps_text(run + "$global:prep = 1; "
                          "$r = Step-Build @{ Game = $null; Keys = $null; Firmware = $null }; "
                          "'RESULT: ' + $r; 'CALLS: ' + ($global:calls -join '|')")
            self.assertNotIn('build_game.py', out.split('CALLS: ')[-1])
            self.assertIn('RESULT: True', out)

    def test_build_leaves_out_a_folder_it_was_not_given(self):
        out = ps_text("$DryRun = $true; $Script:Python = @('python'); "
                      "Step-Build @{ Game = $null; Keys = $null; Firmware = $null } | Out-Null")
        self.assertIn('build_game.py --no-firmware', out)
        self.assertNotRegex(out, r'--game(?!-dll)')   # (test/os-opt: tools/test_build.txt adds --game-dll)

    def test_update_game_build_checks_prerequisites_before_build(self):
        out = ps_text("$global:steps = [Collections.Generic.List[string]]::new(); "
                      "function Step-CheckPc { $global:steps.Add('pc') }; "
                      "function Step-Python { $global:steps.Add('python') }; "
                      "function Test-Compiler { $global:steps.Add('compiler'); @{ Ok = $true; Output = '' } }; "
                      "function Step-Sdl3 { $global:steps.Add('sdl') }; "
                      "function Step-Codecs { $global:steps.Add('codecs') }; "
                      "function Get-UpdateBuildAnswers { $global:steps.Add('answers'); @{ Game = 'D:\\Game'; Keys = 'D:\\Keys' } }; "
                      "function Step-Build { param($Answers) $global:steps.Add('build:' + $Answers.Game) }; "
                      "Invoke-UpdateGameBuild; $global:steps -join ','")
        self.assertIn('pc,python,compiler,sdl,codecs,answers,build:D:\\Game', out)

        # (a folder with a compiler set up in deps would try to repair it: not what this checks)
        out = ps_text("$env:SSBU_UPDATE_COMPILER_REPAIR = '0'; $global:steps = [Collections.Generic.List[string]]::new(); "
                      "function Step-CheckPc { $global:steps.Add('pc') }; "
                      "function Step-Python { $global:steps.Add('python') }; "
                      "function Test-Compiler { $global:steps.Add('compiler'); @{ Ok = $false; Output = 'missing clang' } }; "
                      "function Step-Sdl3 { $global:steps.Add('sdl') }; "
                      "function Step-Codecs { $global:steps.Add('codecs') }; "
                      "function Get-UpdateBuildAnswers { @{ Game = 'D:\\Game'; Keys = 'D:\\Keys' } }; "
                      "function Step-Build { $global:steps.Add('build') }; "
                      "try { Invoke-UpdateGameBuild } catch { 'ERROR: ' + $_.Exception.Message }; "
                      "'STEPS: ' + ($global:steps -join ',')")
        self.assertIn('ERROR: The game compiler is not ready.', out)
        self.assertIn('STEPS: pc,python,compiler', out)

    UPDATE_MOCKS = ("$global:steps = [Collections.Generic.List[string]]::new(); $global:n = 0; "
                    "function Step-CheckPc { }; function Step-Python { }; function Step-Sdl3 { }; function Step-Codecs { }; "
                    "function Get-UpdateBuildAnswers { @{ Game = 'D:\\Game'; Keys = 'D:\\Keys' } }; "
                    "function Step-Build { $global:steps.Add('build') }; "
                    "function Invoke-Python { param($Arguments) $global:steps.Add('python:' + (Split-Path -Leaf $Arguments[0]) + ' ' + $Arguments[1]); 0 }; "
                    "function Test-Compiler { $global:n++; $global:steps.Add('check'); "
                    "@{ Ok = ($global:n -gt $global:fails); Output = 'ERROR: No compiler (clang-cl.exe) was found.' } }; ")
    UPDATE_RUN = ("try { Invoke-UpdateGameBuild } catch { 'ERROR: ' + $_.Exception.Message }; "
                  "'STEPS: ' + ($global:steps -join ',')")

    def update_with(self, fails, msvc_record=True, env=''):
        with tempfile.TemporaryDirectory() as tmp:
            if msvc_record:
                os.makedirs(os.path.join(tmp, 'deps', 'msvc'))
                Path(tmp, 'deps', 'msvc', 'windowsmash.json').write_text('{}')
            return ps_text(f"$Root = '{tmp}'; $global:fails = {fails}; {env}" + self.UPDATE_MOCKS + self.UPDATE_RUN)

    def test_update_puts_the_portable_compiler_back_then_builds(self):
        # (#639, #651: clang-cl.exe gone from deps\llvm after a good install; deps\msvc's record says the license was
        # accepted, so msvc_deps.py install asks nothing and the update goes on)
        out = self.update_with(1)
        self.assertIn('STEPS: check,python:msvc_deps.py install,check,build', out)
        self.assertNotIn('ERROR: The game compiler', out)

    def test_update_still_stops_when_the_repair_does_not_help(self):
        out = self.update_with(2)
        self.assertIn('ERROR: The game compiler is not ready.', out)
        self.assertIn('antivirus', out)
        self.assertIn('STEPS: check,python:msvc_deps.py install,check', out)
        self.assertNotIn(',build', out)

    def test_update_repairs_nothing_without_the_portable_compiler_or_when_off(self):
        for out in (self.update_with(1, msvc_record=False),
                    self.update_with(1, env="$env:SSBU_UPDATE_COMPILER_REPAIR = '0'; "),
                    self.update_with(1, env="$env:SSBU_CLANG = 'C:\\x\\clang-cl.exe'; ")):
            self.assertIn('ERROR: The game compiler is not ready.', out)
            self.assertIn('STEPS: check', out)
            self.assertNotIn('msvc_deps', out.split('STEPS: ')[-1])

    def test_update_repairs_without_deps_msvc_record(self):
        # (F2B74FAB: deps\msvc's record gone too; deps\llvm's record, a deps folder, or install.log's line shows the terms
        # were accepted here: msvc_deps.py install --accept-license, and the missing files are named)
        for name, make in (('llvm record', lambda t: (os.makedirs(os.path.join(t, 'deps', 'llvm')),
                                                       Path(t, 'deps', 'llvm', 'windowsmash.json').write_text('{}'))),
                           ('msvc folder', lambda t: os.makedirs(os.path.join(t, 'deps', 'msvc'))),
                           ('install.log', lambda t: Path(t, 'install.log').write_text(
                               'Done in 80 s: 551 MB in deps\\llvm and deps\\msvc (downloads: 570 MB).\n'))):
            with tempfile.TemporaryDirectory() as tmp:
                make(tmp)
                mocks = self.UPDATE_MOCKS.replace("$Arguments[1]); 0 }", "($Arguments[1..($Arguments.Count - 1)] -join ' ')); 0 }")
                out = ps_text(f"$Root = '{tmp}'; $global:fails = 1; " + mocks + self.UPDATE_RUN)
            self.assertIn('STEPS: check,python:msvc_deps.py install --accept-license,check,build', out, name)
            self.assertIn('missing: ', out, name)
            self.assertIn('deps\\llvm\\bin\\clang-cl.exe', out, name)

    def test_update_of_a_release_only_warns_when_the_compiler_check_fails(self):
        # (F2B74FAB, 0.5.9: the check's link failed in a folder with a non-ASCII letter, on PCs where the same compiler
        # had built the game. A release's update - prebuilt runtime, game library kept - goes on with a warning and tells
        # build_game.py to do the same; SSBU_UPDATE_COMPILER_CHECK=strict, no game built here, or no release: stops.)
        def run(env, built=('ssbu.exe', 'ssbu_game.dll')):
            with tempfile.TemporaryDirectory() as tmp:
                os.makedirs(os.path.join(tmp, 'build'))
                for name in built:
                    Path(tmp, 'build', name).write_text('x')
                return ps_text(f"$Root = '{tmp}'; $global:fails = 9; $env:SSBU_COMPILER_CHECK_SOFT = ''; {env}"
                               + self.UPDATE_MOCKS.replace("function Step-Build { $global:steps.Add('build') }",
                                                           "function Step-Build { $global:steps.Add('build:soft=' + $env:SSBU_COMPILER_CHECK_SOFT) }")
                               + self.UPDATE_RUN)
        release = "$env:OPENSMASH_RELEASE_TAG = 'v0.5.10'; "
        out = run(release)
        self.assertNotIn('ERROR: The game compiler', out)
        self.assertIn('did not pass the check', out)
        self.assertIn('No compiler (clang-cl.exe) was found', out)
        self.assertIn('STEPS: check,build:soft=1', out)
        for out in (run(release + "$env:SSBU_UPDATE_COMPILER_CHECK = 'strict'; "),
                    run(release, built=('ssbu.exe',)),
                    run(release + "$env:SSBU_PREBUILT_RUNTIME = '0'; "),
                    run("$env:OPENSMASH_RELEASE_TAG = ''; ")):
            self.assertIn('ERROR: The game compiler is not ready.', out)
            self.assertNotIn(',build', out)

    def test_update_zip_unpacked_short_and_retried(self):
        # (S5: GitHub's 59-character top folder is named s; S6: a write in use is tried again)
        import zipfile
        with tempfile.TemporaryDirectory() as tmp:
            z = os.path.join(tmp, 'a.zip')
            with zipfile.ZipFile(z, 'w') as f:
                f.writestr('OpenSmash-Ultimate-' + 'a' * 40 + '/', '')
                f.writestr('OpenSmash-Ultimate-' + 'a' * 40 + '/tools/recomp.py', 'x')
                f.writestr('OpenSmash-Ultimate-' + 'a' * 40 + '/third_party/vulkan-headers/include/v.h', 'y')
            out = ps_text(f"$o = Expand-ZipShort '{z}' '{tmp}\\x'; $o; "
                          "$global:n = 0; Invoke-WithRetry { $global:n++; if ($global:n -lt 3) { throw 'in use' }; 'TRIES ' + $global:n } -PauseMs 10; "
                          "try { Invoke-WithRetry { throw 'still in use' } -Tries 2 -PauseMs 10 } catch { 'GAVE UP ' + $_.Exception.Message }")
            self.assertTrue(Path(tmp, 'x', 's', 'tools', 'recomp.py').is_file(), out)
            self.assertTrue(Path(tmp, 'x', 's', 'third_party', 'vulkan-headers', 'include', 'v.h').is_file())
            self.assertEqual([p.name for p in Path(tmp, 'x').iterdir()], ['s'])
        self.assertIn('TRIES 3', out)
        self.assertIn('GAVE UP still in use', out)
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn("$lock = Open-UpdateLock $lockFile", installer)
        self.assertIn("[IO.File]::Open($LockFile, 'OpenOrCreate', 'ReadWrite', 'Read')", installer)

    def test_a_source_file_another_program_has_is_waited_for(self):
        # (0.6.4: runtime/recomp.h "with a user-mapped section open" stopped an update) held for a moment: waited for; held for good:
        # the program is named; any other error: at once
        with tempfile.TemporaryDirectory() as tmp:
            new, old, mapped = (os.path.join(tmp, n) for n in ('new.h', 'recomp.h', 'mapped.h'))
            for p, t in ((new, 'new'), (old, 'old'), (mapped, 'old')):
                Path(p).write_text(t)
            code = ('import mmap,sys; f = open(sys.argv[1], "rb"); m = mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ); '
                    'print(1, flush=True); sys.stdin.read()')
            other = subprocess.Popen([sys.executable, '-c', code, mapped], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
            other.stdout.readline()
            try:
                out = ps_text(f"$new = '{new}'; $old = '{old}'; $mapped = '{mapped}'; $ErrorActionPreference = 'Stop'; "
                              "$global:n = 0; $held = [IO.File]::Open($old, 'Open', 'Read', 'None'); "
                              "Invoke-WithRetry { if (++$global:n -eq 3) { $held.Dispose() }; Copy-Item -LiteralPath $new -Destination $old -Force } -File $old; "
                              "'TRIES ' + $global:n + ' ' + [IO.File]::ReadAllText($old); "
                              "try { Invoke-WithRetry { Copy-Item -LiteralPath $new -Destination $mapped -Force } -File $mapped -Seconds 1 } catch { 'HELD ' + $_.Exception.Message }; "
                              "$global:n = 0; try { Invoke-WithRetry { $global:n++; throw (New-Object IO.IOException 'full', -2147024784) } -Tries 1 -File $old } catch { 'ONCE ' + $global:n + ' ' + $_.Exception.Message }")
            finally:
                other.communicate()
        self.assertIn('TRIES 3 new', out)
        self.assertRegex(out, r'HELD .*It is open in: \S')
        self.assertIn('ONCE 1 full', out)

    def test_update_zip_leaves_tests_out(self):
        # (0.5.9: an antivirus quarantining tests\desktop\NativeWindowChecks.cs stopped the update) tests/ is not
        # unpacked, and the old version's tests/ files are not removed either; SSBU_UPDATE_TESTS=1: as before
        import zipfile
        with tempfile.TemporaryDirectory() as tmp:
            z = os.path.join(tmp, 'a.zip')
            top = 'OpenSmash-Ultimate-' + 'a' * 40 + '/'
            with zipfile.ZipFile(z, 'w') as f:
                f.writestr(top + 'tools/recomp.py', 'x')
                f.writestr(top + 'tests/desktop/NativeWindowChecks.cs', 'y')
                f.writestr(top + 'tests_not/keep.txt', 'z')
            ps_text(f"[void](Expand-ZipShort '{z}' '{tmp}\\x' -Skip @('tests/')); [void](Expand-ZipShort '{z}' '{tmp}\\y')")
            self.assertTrue(Path(tmp, 'x', 's', 'tools', 'recomp.py').is_file())
            self.assertTrue(Path(tmp, 'x', 's', 'tests_not', 'keep.txt').is_file())
            self.assertFalse(Path(tmp, 'x', 's', 'tests').exists())
            self.assertTrue(Path(tmp, 'y', 's', 'tests', 'desktop', 'NativeWindowChecks.cs').is_file())
        installer = SCRIPT.read_text(encoding='utf-8')
        body = installer[installer.index('function Update-FromZipLocked'):]
        body = body[:body.index('$removed = Get-RemovedPaths')]
        self.assertIn("$skip = @('tests/', 'ssbu-recomp/scripts/bootstrap.ps1')", body)
        self.assertIn("if ($env:SSBU_UPDATE_TESTS -eq '1') { $skip = @('ssbu-recomp/scripts/bootstrap.ps1') }", body)
        self.assertIn('Expand-ZipShort $zip $extract -Skip $skip -Optional $optional', body)
        self.assertIn('$p.StartsWith($_, [StringComparison]::OrdinalIgnoreCase)', body)

    def test_update_zip_optional_file_blocked_only_warns(self):
        # (0.6.2, U2: "ExtractToFile ... contains a virus" on ssbu-recomp/scripts/bootstrap.ps1) a file of an optional
        # folder that cannot be written is left out with a warning; any other file still stops the unpack
        import zipfile
        with tempfile.TemporaryDirectory() as tmp:
            z = os.path.join(tmp, 'a.zip')
            top = 'OpenSmash-Ultimate-' + 'a' * 40 + '/'
            with zipfile.ZipFile(z, 'w') as f:
                f.writestr(top + 'tools/recomp.py', 'x')
                f.writestr(top + 'ssbu-recomp/scripts/bootstrap.ps1', 'b')
                f.writestr(top + 'ssbu-recomp/scripts/installer_window.ps1', 'w')
                f.writestr(top + 'runtime/recomp.h', 'h')
            for sub, held in (('x', 'ssbu-recomp/scripts/installer_window.ps1'), ('y', 'runtime/recomp.h')):
                dest = Path(tmp, sub, 's', *held.split('/'))
                dest.parent.mkdir(parents=True)
                dest.write_text('old')
                out = ps_text(f"function Write-Warn {{ param($m) Write-Host \"WARN $m\" }}; "
                              f"$h = [IO.File]::Open('{dest}', 'Open', 'Read', 'None'); "
                              f"try {{ [void](Expand-ZipShort '{z}' '{tmp}\\{sub}' -Skip @('ssbu-recomp/scripts/bootstrap.ps1') -Optional @('tests/', 'ssbu-recomp/scripts/')); 'UNPACKED' }} "
                              "catch { 'STOPPED ' + $_.Exception.Message } finally { $h.Dispose() }")
                if sub == 'x':
                    self.assertIn('UNPACKED', out)
                    self.assertIn('WARN ssbu-recomp/scripts/installer_window.ps1 was not unpacked', out)
                    self.assertFalse(Path(tmp, 'x', 's', 'ssbu-recomp', 'scripts', 'bootstrap.ps1').exists())
                    self.assertTrue(Path(tmp, 'x', 's', 'runtime', 'recomp.h').is_file())
                else:
                    self.assertIn('STOPPED', out)
        got = ps("@{ a = (Test-OptionalUpdatePath 'ssbu-recomp/scripts/bootstrap.ps1' @('tests/', 'ssbu-recomp/scripts/')); "
                 "b = (Test-OptionalUpdatePath 'ssbu-recomp\\scripts\\x.py' @('ssbu-recomp/scripts/')); "
                 "c = (Test-OptionalUpdatePath 'tools/recomp.py' @('tests/', 'ssbu-recomp/scripts/')) }")
        self.assertEqual(got, {'a': True, 'b': True, 'c': False})
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn('if (Test-OptionalUpdatePath $rel $optional) { Write-Warn', installer)

    def test_update_lock_left_behind(self):
        # (0.6.2, U7: "update.lock is held" on 3 PCs) a read-only lock is made again; one held while no update runs is
        # not waited for; one whose id is a live process stops the update, as before
        with tempfile.TemporaryDirectory() as tmp:
            lock = Path(tmp, 'update.lock')
            lock.write_text('')
            os.chmod(lock, 0o444)
            out = ps_text("function Write-Warn { param($m) Write-Host \"WARN $m\" }; "
                          f"$l = Open-UpdateLock '{lock}' 1; if ($l) {{ 'OPEN'; $l.Dispose() }} else {{ 'NONE' }}")
            self.assertIn('OPEN', out)
            self.assertRegex(lock.read_text(), r'^\d+ \d{4}-')
            # held by this same session, no id readable, no other updater: not waited for
            out = ps_text("function Write-Warn { param($m) Write-Host \"WARN $m\" }; "
                          "function Get-CimInstance { @() }; "
                          f"$h = [IO.File]::Open('{lock}', 'Open', 'ReadWrite', 'None'); "
                          f"try {{ $l = Open-UpdateLock '{lock}' 1; if ($l) {{ 'OPEN' }} else {{ 'NONE' }} }} finally {{ $h.Dispose() }}")
            self.assertIn('NONE', out)
            self.assertIn('WARN deps\\update.lock is left from an update that no longer runs', out)
            # held, with the id of a live process (this test's own) in it: stops
            lock.write_text(f'{os.getpid()} 2026-12-15T10:00:00Z\n')
            out = ps_text(f"$h = [IO.File]::Open('{lock}', 'Open', 'ReadWrite', 'Read'); "
                          f"try {{ $l = Open-UpdateLock '{lock}' 1 0; 'OPEN' }} catch {{ 'STOPPED ' + $_.Exception.Message }} finally {{ $h.Dispose() }}")
            self.assertIn(f'STOPPED Another OpenSmash update is running in this folder (deps\\update.lock is held by process {os.getpid()})', out)
            # (0.6.6) and one that ends meanwhile is waited for: its lock is this one's then
            out = ps_text("function Write-Info { param($m) Write-Host \"INFO $m\" }; "
                          f"$j = Start-Job {{ $h = [IO.File]::Open('{lock}', 'Open', 'ReadWrite', 'Read'); 'held'; Start-Sleep -Seconds 4; $h.Dispose() }}; "
                          "while (-not (Receive-Job $j -Keep)) { Start-Sleep -Milliseconds 100 }; "
                          f"$l = Open-UpdateLock '{lock}' 1 1; if ($l) {{ \"OPEN $Script:UpdateWaited\"; $l.Dispose() }}; Remove-Job $j -Force")
            self.assertEqual(out.count('INFO another update of this folder is still running: waiting until it has ended.'), 1)
            self.assertIn('OPEN True', out)
            lock.write_text(f'{os.getpid()} 2026-12-15T10:00:00Z\n')
            # the id of a process that is gone: not waited for
            lock.write_text('999999 2026-12-15T10:00:00Z\n')
            out = ps_text("function Write-Warn { param($m) Write-Host \"WARN $m\" }; "
                          f"$h = [IO.File]::Open('{lock}', 'Open', 'ReadWrite', 'Read'); "
                          f"try {{ $l = Open-UpdateLock '{lock}' 1; if ($l) {{ 'OPEN' }} else {{ 'NONE' }} }} finally {{ $h.Dispose() }}")
            self.assertIn('NONE', out)

    def test_update_build_frees_the_game_files(self):
        # (0.6.2, U4: lld-link "permission denied" on build\ssbu.exe / ssbu_game.dll) a file in use is renamed to .old
        with tempfile.TemporaryDirectory() as tmp:
            for n in ('ssbu.exe', 'ssbu_game.dll'):
                Path(tmp, n).write_text(n)
            Path(tmp, 'ssbu.exe.old').write_text('older')
            dll = Path(tmp, 'ssbu_game.dll')
            out = ps_text("function Write-Warn { param($m) Write-Host \"WARN $m\" }; "
                          f"$h = [IO.File]::Open('{dll}', 'Open', 'Read', 'ReadWrite, Delete'); "
                          f"try {{ Unlock-GameBuild '{tmp}' 1; 'FREE' }} catch {{ 'STOPPED ' + $_.Exception.Message }} finally {{ $h.Dispose() }}")
            self.assertIn('FREE', out)
            self.assertIn('WARN build\\ssbu_game.dll was in use', out)
            self.assertFalse(dll.exists())
            self.assertEqual(Path(tmp, 'ssbu_game.dll.old').read_text(), 'ssbu_game.dll')
            self.assertEqual(Path(tmp, 'ssbu.exe').read_text(), 'ssbu.exe')   # (not in use: left as it is)
            # what was renamed is removed at the next update, with deps\update-<n>
            root = Path(tmp, 'root')
            (root / 'build').mkdir(parents=True)
            (root / 'build' / 'ssbu_game.dll.old').write_bytes(b'x' * 1000)
            (root / 'build' / 'ssbu_game.dll').write_bytes(b'x')
            (root / 'deps' / 'update-2').mkdir(parents=True)
            (root / 'deps' / 'update-2' / 'f').write_bytes(b'x' * 1000)
            got = ps(f"Remove-UpdateLeftovers '{root}'")
            self.assertGreater(got, 0)
            self.assertFalse((root / 'build' / 'ssbu_game.dll.old').exists())
            self.assertFalse((root / 'deps' / 'update-2').exists())
            self.assertTrue((root / 'build' / 'ssbu_game.dll').exists())
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn("if (-not $DryRun) { Unlock-GameBuild (Join-Path $Root 'build') }", installer)

    def test_update_disk_verdict(self):
        # (0.6.2, U5: updates stopped at 1-6 GB short of 17-26 GB) a small shortfall warns, a real one stops
        got = ps("@{ ok = (Get-UpdateDiskVerdict 30 26); w1 = (Get-UpdateDiskVerdict 20.5 26); w2 = (Get-UpdateDiskVerdict 12 17); "
                 "s1 = (Get-UpdateDiskVerdict 10 26); s2 = (Get-UpdateDiskVerdict 3 5); s3 = (Get-UpdateDiskVerdict 11 17) }")
        self.assertEqual(got, {'ok': 'ok', 'w1': 'warn', 'w2': 'warn', 's1': 'stop', 's2': 'stop', 's3': 'stop'})
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn("if ($BuildAfterUpdate -and $env:SSBU_UPDATE_DISK_STRICT -ne '1') { $verdict = Get-UpdateDiskVerdict $free $need }", installer)

    def test_smart_app_control_state(self):
        # (0.6.2, U1) read from the registry: 0, 1, 2, or nothing
        got = ps("@{ v = (Get-SmartAppControlState) }")
        self.assertIn(got['v'], (None, 0, 1, 2))
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn("if ((Get-SmartAppControlState) -eq 1) { Write-Warn $SmartAppControlAdvice }", installer)

    def test_update_uses_a_fresh_folder_when_the_old_one_is_stuck(self):
        # (0.6.1: Defender blocked deps\update\x\s\ssbu-recomp\scripts\bootstrap.ps1 left by an earlier update, and
        # removing deps\update stopped every update) a stuck deps\update: deps\update-1, and the update goes on
        with tempfile.TemporaryDirectory() as tmp:
            stuck = Path(tmp, 'deps', 'update', 'x', 's', 'scripts')
            stuck.mkdir(parents=True)
            Path(stuck, 'bootstrap.ps1').write_text('x')
            Path(tmp, 'deps', 'update-3').mkdir()
            Path(tmp, 'deps', 'update-3', 'old.txt').write_text('x')
            held = str(Path(stuck, 'bootstrap.ps1'))
            out = ps_text(f"$Root = '{tmp}'; function Write-Warn {{ param($m) Write-Host \"WARN $m\" }}; "
                          f"$h = [IO.File]::Open('{held}', 'Open', 'Read', 'None'); "
                          "try { 'WORK ' + (Get-UpdateWorkFolder) } finally { $h.Dispose() }")
            self.assertIn('WORK ' + str(Path(tmp, 'deps', 'update-1')), out)
            self.assertIn('this update uses deps\\update-1', out)
            self.assertFalse(Path(tmp, 'deps', 'update-3').exists(), "an earlier update's fresh folder is removed")
            self.assertTrue(Path(tmp, 'deps', 'update-1').is_dir())
            # nothing in the way: deps\update, emptied, as before
            out = ps_text(f"$Root = '{tmp}'; 'WORK ' + (Get-UpdateWorkFolder)")
            self.assertIn('WORK ' + str(Path(tmp, 'deps', 'update')), out)
            self.assertEqual(list(Path(tmp, 'deps', 'update').iterdir()), [])
            self.assertFalse(Path(tmp, 'deps', 'update-1').exists())

    def test_missing_source_files_fetched_again_at_the_release(self):
        # (16d7fa98, 7f801025: recomp.h gone after the update; at the release already, its files are fetched again)
        with tempfile.TemporaryDirectory() as tmp:
            for f in ('runtime/gpu_shader_cache.h', 'tools/recomp.py', 'tools/build_game.py', 'tools/cc.py'):
                os.makedirs(os.path.dirname(os.path.join(tmp, f)), exist_ok=True)
                Path(tmp, f).write_text('x')
            Path(tmp, 'tools', 'source_version.txt').write_text('a' * 40 + ' 2026-12-04\n')
            out = ps_text(f"$Root = '{tmp}'; $NoUpdate = $false; $DryRun = $false; $env:OPENSMASH_UPDATE_COMMIT = '{'a' * 40}'; "
                          "function Update-FromZip { param($Old, $New, $NewDate) 'REFETCH ' + $Old.Substring(0, 3) + ' ' + $New.Substring(0, 3); $true }; "
                          "Step-Update")
            self.assertIn('runtime\\recomp.h is missing', out)
            self.assertIn('REFETCH aaa aaa', out)
            Path(tmp, 'runtime', 'recomp.h').write_text('x')
            out = ps_text(f"$Root = '{tmp}'; $NoUpdate = $false; $DryRun = $false; $env:OPENSMASH_UPDATE_COMMIT = '{'a' * 40}'; "
                          "function Update-FromZip { 'REFETCH' }; Step-Update")
            self.assertIn('at the release already', out)
            self.assertNotIn('REFETCH', out)

    def test_update_game_build_skips_current_build(self):
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(os.path.join(tmp, 'build'))
            Path(tmp, 'build', 'ssbu.exe').write_bytes(b'current game')
            Path(tmp, 'build', 'ssbu_game.dll').write_bytes(b'current game')
            out = ps_text(f"$Root = '{tmp}'; $DryRun = $false; $Rebuild = $false; $SkipBuild = $false; "
                          "function Invoke-Python { return 0 }; "
                          "Step-Build @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = '' } | Out-Null")
        self.assertIn('nothing that goes into the game changed: no build', out)

    def test_a_plugin_check_that_was_cut_is_made_again(self):
        # (27/12: an update stopped in the plugins' test start went on at the next start, found the game current and never made it)
        with tempfile.TemporaryDirectory() as tmp:
            left = Path(tmp, 'dump', 'skyline', 'check_open.txt')
            os.makedirs(os.path.join(tmp, 'build'))
            run = (f"$Root = '{tmp}'; $DryRun = $false; $Rebuild = $false; $SkipBuild = $false; $global:calls = [Collections.Generic.List[string]]::new(); "
                   "function Invoke-Python { param($Arguments) $a = @($Arguments); $a[0] = Split-Path $a[0] -Leaf; "
                   "$global:calls.Add((@($a | Select-Object -First 2) -join ' ') + ' ' + (Test-Path (Join-Path $Root 'dump\\skyline\\check_open.txt'))); return 0 }; "
                   "Step-Build @{ Game = ''; Keys = ''; Firmware = '' } | Out-Null; 'CALLS: ' + ($global:calls -join '|')")

            def calls():
                return [c for c in ps_text(run).split('CALLS: ')[-1].strip().split('|') if c.startswith(('skyline.py', 'build_game.py', 'std_plugins.py'))]
            got = calls()   # (no game yet: built, and the file is there from before that until skyline.py's build takes it away)
            self.assertTrue(got[0].startswith('build_game.py') and got[0].endswith('True'), got)
            self.assertEqual(got[-1], 'skyline.py build True', got)
            for name in ('ssbu.exe', 'ssbu_game.dll'):
                Path(tmp, 'build', name).write_bytes(b'current game')
            self.assertTrue(left.is_file())   # (as a stop leaves it)
            self.assertEqual(calls(), ['skyline.py uptodate True', 'skyline.py build True'])
            left.unlink()
            self.assertEqual(calls(), ['skyline.py uptodate False'])

    def test_a_release_build_without_its_game_library_is_built_again(self):
        # (a release's install builds the game as build\ssbu_game.dll beside the program, --game-dll: a program left
        # without its library, by a build whose library link failed, does not start - "carry on" must build it again,
        # not say nothing changed)
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(os.path.join(tmp, 'build'))
            Path(tmp, 'build', 'ssbu.exe').write_bytes(b'the runtime alone')
            run = (f"$Root = '{tmp}'; $DryRun = $false; $Rebuild = $false; $SkipBuild = $false; "
                   "$env:OPENSMASH_RELEASE_TAG = 'v9.9.9'; $global:calls = [Collections.Generic.List[string]]::new(); "
                   "function Invoke-Python { param($Arguments) $a = @($Arguments); $a[0] = Split-Path $a[0] -Leaf; "
                   "$global:calls.Add($a -join ' '); if ($a[0] -eq 'build_game.py') { throw 'BUILT' }; return 0 }; "
                   "try { Step-Build @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = '' } | Out-Null } catch { }; "
                   "'CALLS: ' + ($global:calls -join '|')")
            out = ps_text(run)
            self.assertNotIn('nothing that goes into the game changed', out)
            self.assertIn('build_game.py --game D:\\Game --keys D:\\Keys --no-firmware --std-plugins --game-dll', out)
            Path(tmp, 'build', 'ssbu_game.dll').write_bytes(b'the game')   # (with its library: current, as before)
            out = ps_text(run)
            self.assertIn('nothing that goes into the game changed: no build', out)
            builds = [c for c in out.split('CALLS: ')[-1].strip().split('|') if c.startswith('build_game.py')]
            self.assertTrue(builds and all(c.endswith('--prepare-only') for c in builds), out)   # (the DLC read only)

    def test_every_build_has_the_game_library_and_only_a_release_its_runtime(self):
        # (without a release's tag - the script run by hand, a ZIP of main, GitHub not answering the launcher - it built one
        # ssbu.exe of 1.04 GB, which is never stored compressed; and no tag, no release whose runtime could be fetched)
        for tag, fetched in (('', False), ('main', False), ('v9.9.9', True), ('v9.9.9-rc.1', True)):
            with self.subTest(tag), tempfile.TemporaryDirectory() as tmp:
                os.makedirs(os.path.join(tmp, 'build'))
                out = ps_text(f"$Root = '{tmp}'; $DryRun = $false; $Rebuild = $false; $SkipBuild = $false; "
                              f"$env:OPENSMASH_RELEASE_TAG = '{tag}'; $global:calls = [Collections.Generic.List[string]]::new(); "
                              "function Invoke-Python { param($Arguments) $a = @($Arguments); $a[0] = Split-Path $a[0] -Leaf; "
                              "$global:calls.Add($a -join ' '); if ($a[0] -eq 'build_game.py') "
                              "{ Set-Content (Join-Path $Root 'build\\ssbu_game.dll') 'the game' }; return 0 }; "
                              "Step-Build @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = '' } | Out-Null; "
                              "'CALLS: ' + ($global:calls -join '|')")
                calls = out.split('CALLS: ')[-1].strip().split('|')
                builds = [c for c in calls if c.startswith('build_game.py')]
                self.assertEqual(len(builds), 1, out)
                self.assertEqual(builds[0].split().count('--game-dll'), 1, out)
                self.assertEqual([c for c in calls if c.startswith('runtime_fetch.py')], ['runtime_fetch.py ' + tag] if fetched else [], out)

    def test_build_forgets_stale_prepared_shaders(self):
        # (built, or nothing to build: tools\shader_aot.py --forget-stale asks for Prepare Shaders again when the
        # prepared SPIR-V's names are not the game's; an update before this one may have changed them)
        for built, forgets in (('$true', True), ('$false', False)):   # ($false: a dry run, or -SkipBuild)
            out = ps_text("$global:calls = [Collections.Generic.List[string]]::new(); "
                          "function Step-CheckPc { }; function Step-Python { }; function Step-Sdl3 { }; function Step-Codecs { }; "
                          "function Test-Compiler { @{ Ok = $true; Output = '' } }; "
                          "function Get-UpdateBuildAnswers { @{ Game = 'D:\\Game'; Keys = 'D:\\Keys' } }; "
                          f"function Step-Build {{ {built} }}; "
                          "function Invoke-Python { param($Arguments) $global:calls.Add((Split-Path $Arguments[0] -Leaf) + ' ' + $Arguments[1]); return 0 }; "
                          "Invoke-UpdateGameBuild; 'CALLS: ' + ($global:calls -join '|')")
            self.assertEqual('shader_aot.py --forget-stale' in out.split('CALLS: ')[-1], forgets, out)
        # (the setup window's build: the same, after Step-Build in Main)
        self.assertRegex(SCRIPT.read_text(encoding='utf-8'), r'\$built = Step-Build \$answers\s+if \(\$built -and -not \$DryRun -and -not \$SkipBuild\) \{ Assert-GameStillThere \}\s+'
                         r'if \(\$built\) \{ Step-StaleShaders \}')

    def test_firmware_question_optional(self):
        # -NoWizard: the question says it is optional and what for; Enter on nothing, or none over the one found, is none
        mocks = ("$global:prompts = @(); "
                 "function Read-Host { param([string]$Prompt) $global:prompts += $Prompt; $a = $global:q[0]; $global:q.RemoveAt(0); $a }; "
                 "function Test-GameFolder { @{ Ok = $true; Text = 'the game' } }; function Test-KeysFolder { @{ Ok = $true; Text = 'keys' } }; ")
        for typed, found in (("''", '$null'), ("'none'", "'D:\\FW'")):
            out = ps_text(mocks + f"$global:q = [Collections.ArrayList]@('D:\\G', 'D:\\K', {typed}, 'Me', 'n', 'n', 'n'); "
                          f"$r = Read-Answers @{{ Game = $null; Keys = $null; Firmware = {found} }} 'P'; "
                          "'RESULT firmware=[' + $r.Firmware + '] prompt=[' + $global:prompts[2] + ']'")
            self.assertIn('RESULT firmware=[] prompt=[Folder with your firmware', out)
            self.assertIn('(optional; none: the open fonts) [none]]' if found == '$null' else '[D:\\FW]]', out)
            self.assertIn('The firmware is optional', out)

    def test_game_files_read_before_the_downloads(self):
        # (0.6.4: a wrong update of the game is said after Python's step, not after the compiler, SDL3 and the codecs)
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder, True)
        name = os.path.join(folder, 'online_name.txt')
        with open(name, 'w') as f:
            f.write('Me')
        mocks = ("$global:did = [Collections.Generic.List[string]]::new(); $global:reads = 0; "
                 "function Start-Transcript { }; function Stop-Transcript { }; function Clear-PythonVariables { }; "
                 "function Step-Update { $false }; function Step-CheckPc { }; function Step-Python { $Script:Python = @('py') }; "
                 "function Get-DetectedFolders { @{ Game = $null; Keys = $null; Firmware = $null } }; function Get-FullDiskAdvice { }; "
                 f"function Get-ConfigPath {{ '{name}' }}; "
                 "function Test-KeysFolder { @{ Ok = $true; Text = 'keys' } }; function Test-FirmwareFolder { @{ Ok = $true; Text = 'none' } }; "
                 "function Test-GameFolder { $global:reads++; @{ Ok = $global:good; Text = 'this is the update 13.0.4' } }; "
                 "function Step-Extras { $global:did.Add('extras') }; function Step-Build { $global:did.Add('build'); $false }; "
                 "function Step-Launcher { }; function Step-Shaders { }; "
                 + ''.join(f"function Step-{n} {{ $global:did.Add('{n}') }}; " for n in ('Compiler', 'Sdl3', 'Codecs'))
                 + "$NoWizard = $true; $Game = 'D:\\G'; $Keys = 'D:\\K'; $OnlineName = ''; "
                 "$ScriptBound = @{ Game = $Game; Keys = $Keys; NoWizard = $true }; ")
        report = "; 'CODE: ' + $code + ' DID: ' + ($global:did -join ',') + ' READS: ' + $global:reads"
        bad = ps_text(mocks + "$global:good = $false; $code = Main" + report)
        self.assertIn('CODE: 1 DID:  READS: 2', bad)   # (nothing downloaded; read again by step 7, which says it)
        self.assertIn('[7/10] Your game files', bad)
        self.assertIn('ERROR: this is the update 13.0.4', bad)
        good = ps_text(mocks + "$global:good = $true; $DryRun = $false; $code = Main" + report)
        self.assertIn('DID: Compiler,Sdl3,Codecs,extras,build READS: 1', good)   # (read once)

    def test_avx2_by_processor_name(self):
        cases = {
            'Intel(R) Core(TM) i5-4590 CPU @ 3.30GHz': True,
            'Intel(R) Core(TM) i7-12700K': True,
            'Intel(R) Core(TM) i7-3770 CPU @ 3.40GHz': False,
            'Intel(R) Core(TM) Ultra 7 155H': True,
            'AMD Ryzen 5 3600 6-Core Processor': True,
            'AMD EPYC 7302P': True,
            'Intel(R) Core(TM)2 Duo CPU E8400': False,
            'Intel(R) Celeron(R) N4000 CPU': None,
            'Intel(R) Xeon(R) Gold 6148': None,
        }
        names = '; '.join(f"'{n}' = (Test-Avx2ByName '{n}')" for n in cases)
        got = ps('@{ ' + names + ' }')
        for name, want in cases.items():
            self.assertEqual(got[name], want, name)

    SSE42_BY_NAME = {   # (below x86-64-v2: no SSE4.2, False; else not known by name, None)
        'Intel(R) Core(TM)2 Duo CPU E8400 @ 3.00GHz': False,
        'AMD Phenom(tm) II X4 965 Processor': False,
        'AMD Athlon(tm) II X2 250 Processor': False,
        'AMD Athlon(tm) 64 X2 Dual Core Processor 4200+': False,
        'Intel(R) Atom(TM) CPU N270 @ 1.60GHz': False,
        'Intel(R) Atom(TM) CPU D2700 @ 2.13GHz': False,
        'AMD A8-3850 APU with Radeon(tm) HD Graphics': False,
        'AMD A6-3420M APU with Radeon(tm) HD Graphics': False,
        'Intel(R) Atom(TM) CPU Z3735F @ 1.33GHz': None,   # (Silvermont: SSE4.2)
        'AMD A10-7850K Radeon R7, 12 Compute Cores 4C+8G': None,
        'AMD Athlon(tm) X4 860K Quad Core Processor': None,
        'Intel(R) Core(TM) i7 CPU 920 @ 2.67GHz': None,
        'Intel(R) Core(TM) i7-3770 CPU @ 3.40GHz': None,
        'AMD Ryzen 5 3600 6-Core Processor': None,
        'Intel(R) Celeron(R) N4000 CPU': None,
        # Core 2's Pentiums, Celerons and Xeons; Pentium 4 and D
        'Pentium(R) Dual-Core CPU E5700 @ 3.00GHz': False,
        'Pentium(R) Dual-Core CPU T4200 @ 2.00GHz': False,
        'Intel(R) Pentium(R) Dual CPU E2180 @ 2.00GHz': False,
        'Intel(R) Pentium(R) 4 CPU 3.00GHz': False,
        'Intel(R) Pentium(R) D CPU 3.40GHz': False,
        'Intel(R) Celeron(R) CPU E3300 @ 2.50GHz': False,
        'Celeron(R) Dual-Core CPU T3000 @ 1.80GHz': False,
        'Intel(R) Celeron(R) CPU 430 @ 1.80GHz': False,
        'Intel(R) Celeron(R) CPU 900 @ 2.20GHz': False,
        'Intel(R) Celeron(R) M CPU 520 @ 1.60GHz': False,
        'Intel(R) Xeon(R) CPU E5450 @ 3.00GHz': False,
        'Intel(R) Xeon(R) CPU X5460 @ 3.16GHz': False,
        'Intel(R) Xeon(R) CPU 5160 @ 3.00GHz': False,
        'Intel(R) Xeon(R) CPU X3360 @ 2.83GHz': False,
        'Intel(R) Pentium(R) CPU G620 @ 2.60GHz': None,       # (Sandy Bridge)
        'Intel(R) Pentium(R) CPU G6950 @ 2.80GHz': None,      # (Clarkdale)
        'Intel(R) Pentium(R) CPU P6200 @ 2.13GHz': None,      # (Arrandale)
        'Intel(R) Pentium(R) CPU N3700 @ 1.60GHz': None,      # (Airmont)
        'Intel(R) Pentium(R) Silver N5000 CPU @ 1.10GHz': None,
        'Intel(R) Pentium(R) Gold G5400 CPU @ 3.70GHz': None,
        'Intel(R) Celeron(R) CPU 847 @ 1.10GHz': None,        # (Sandy Bridge)
        'Intel(R) Celeron(R) CPU 787 @ 1.30GHz': None,        # (Sandy Bridge: 7xx left out, Penryn's too)
        'Intel(R) Celeron(R) CPU G530 @ 2.40GHz': None,
        'Intel(R) Celeron(R) CPU B820 @ 1.70GHz': None,
        'Intel(R) Celeron(R) CPU 1007U @ 1.50GHz': None,
        'Intel(R) Celeron(R) CPU 2957U @ 1.40GHz': None,
        'Intel(R) Celeron(R) CPU N2840 @ 2.16GHz': None,      # (Silvermont)
        'Intel(R) Celeron(R) CPU J1900 @ 1.99GHz': None,
        'Intel(R) Xeon(R) CPU X5650 @ 2.67GHz': None,         # (Westmere)
        'Intel(R) Xeon(R) CPU E5520 @ 2.27GHz': None,         # (Nehalem)
        'Intel(R) Xeon(R) CPU X3440 @ 2.53GHz': None,         # (Lynnfield)
        'Intel(R) Xeon(R) CPU W3520 @ 2.67GHz': None,         # (Bloomfield)
        'Intel(R) Xeon(R) CPU E5-2670 0 @ 2.60GHz': None,
        'Intel(R) Xeon(R) CPU E31230 @ 3.20GHz': None,        # (Sandy Bridge, as its first ones were named)
        'Intel(R) Xeon(R) CPU E3-1230 V2 @ 3.30GHz': None,
        # Atom 230 and 330 (Diamondville)
        'Intel(R) Atom(TM) CPU 230 @ 1.60GHz': False,
        'Intel(R) Atom(TM) CPU 330 @ 1.60GHz': False,
        'Intel(R) Atom(TM) CPU C2758 @ 2.40GHz': None,        # (Avoton)
        'Intel(R) Atom(TM) CPU E3845 @ 1.91GHz': None,        # (Bay Trail)
        'Intel(R) Atom(TM) x5-Z8350 CPU @ 1.44GHz': None,
        # K8 and K10: Athlon, Turion, Sempron
        'AMD Athlon(tm) X2 Dual Core Processor BE-2400': False,
        'AMD Athlon(tm) Dual Core Processor 5050e': False,
        'AMD Athlon(tm) X2 Dual-Core QL-60': False,
        'AMD Athlon(tm) Processor LE-1640': False,
        'AMD Athlon(tm) 7750 Dual-Core Processor': False,
        'AMD Turion(tm) 64 X2 Mobile Technology TL-60': False,
        'AMD Turion(tm) II Dual-Core Mobile M520': False,
        'AMD Turion(tm) II Neo K625 Dual-Core Processor': False,
        'AMD Sempron(tm) Processor 3100+': False,
        'AMD Sempron(tm) Processor LE-1250': False,
        'AMD Sempron(tm) 140 Processor': False,
        'AMD Sempron(tm) X2 190 Dual Core Processor': False,
        'AMD Athlon(tm) X2 340 Dual Core Processor': None,    # (Trinity)
        'AMD Athlon(tm) X4 750K Quad Core Processor': None,
        'AMD Athlon(tm) 5350 APU with Radeon(tm) R3': None,   # (Jaguar)
        'AMD Athlon(tm) Silver 3050U with Radeon Graphics': None,
        'AMD Athlon 3000G with Radeon Vega Graphics': None,
        'AMD Sempron(tm) 2650 APU with Radeon(tm) R3': None,  # (Jaguar)
        'AMD Sempron(tm) 3850 APU with Radeon(tm) R3': None,
        # Bobcat; Llano's E2-3200
        'AMD E-350 Processor': False,
        'AMD E-450 APU with Radeon(tm) HD Graphics': False,
        'AMD C-60 APU with Radeon(tm) HD Graphics': False,
        'AMD E1-1200 APU with Radeon(tm) HD Graphics': False,
        'AMD E2-1800 APU with Radeon(tm) HD Graphics': False,
        'AMD E2-3200 APU with Radeon(tm) HD Graphics': False,
        'AMD E2-3000 APU with Radeon(TM) HD Graphics': None,   # (Jaguar)
        'AMD E1-2500 APU with Radeon(TM) HD Graphics': None,
        'AMD E2-3800 APU with Radeon(TM) HD Graphics': None,
        'AMD E1-6010 APU with AMD Radeon R2 Graphics': None,   # (Puma)
        'AMD E2-9000e RADEON R2, 4 COMPUTE CORES 2C+2G': None,  # (Excavator)
        'AMD A4-5000 APU with Radeon(TM) HD Graphics': None,   # (Jaguar)
        'AMD R-464L APU with Radeon(tm) HD Graphics': None,    # (Trinity)
    }

    def test_sse42_by_processor_name(self):
        names = '; '.join(f"'{n}' = (Test-Sse42ByName '{n}')" for n in self.SSE42_BY_NAME)
        got = ps('@{ ' + names + ' }')
        for name, want in self.SSE42_BY_NAME.items():
            self.assertEqual(got[name], want, name)

    def test_a_pc_whose_wmi_does_not_answer(self):
        # (Get-CimInstance failed and setup ended at step 2 with WMI's own error: the registry and .NET know the same)
        gone = "function Get-CimInstance { [CmdletBinding()] param([string]$ClassName) throw 'Invalid class' }; "
        facts, real = ps(f'& {{ {gone}Get-PcFacts }}'), ps('Get-PcFacts')
        self.assertEqual((facts['Build'], facts['Is64'], facts['Cpu']), (real['Build'], True, real['Cpu']))
        self.assertGreaterEqual(facts['Build'], 10240)
        self.assertLess(abs(facts['RamBytes'] - real['RamBytes']), 2 ** 30)
        rest = "function Get-PSDrive { $null }; $Root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()); "
        said = ps_text(gone + rest + PC_STEP)
        self.assertNotIn('STOPPED', said)
        self.assertIn('GB of RAM', said)
        said = ps_text(gone + rest + "function Add-Type { throw 'no' }; " + PC_STEP)   # (the memory's size not known either)
        self.assertNotIn('STOPPED', said)
        self.assertIn("this PC's memory could not be read", said)
        self.assertNotIn('one file at a time', said)

    def test_pc_check_without_csharp_compiler(self):
        # a PC whose .NET C# compiler is broken: Add-Type -MemberDefinition stopped step 2 with
        # "Unable to find messages file 'cscui.dll'"; the AVX2 question must not need the compiler
        mocks, step = PC_MOCKS, PC_STEP
        got = ps(mocks + "@{ sse2 = (Test-CpuFeature 10); avx2 = (Test-CpuFeature 40) }")
        self.assertIs(got['sse2'], True)              # every x64 processor: Windows answered
        self.assertIn(got['avx2'], (True, False))
        out = ps_text(mocks + step)
        self.assertNotIn('cscui', out)
        self.assertIn('AMD Ryzen 7 3700X 8-Core Processor - has', out)
        isa = "; 'isa=' + $env:SSBU_ISA"   # what the build is told (the installer's environment is the build's)
        unknown = "$env:SSBU_ISA = $null; function Test-CpuFeature { $null }; "   # Windows cannot be asked: the name
        out = ps_text(mocks + unknown + step + isa)
        self.assertIn('AMD Ryzen 7 3700X 8-Core Processor - has AVX2', out)
        self.assertIn('isa=avx2', out)   # (and the build is told: it cannot ask either)
        self.assertNotIn('STOPPED', out)
        out = ps_text(mocks + unknown + "$env:SSBU_ISA = 'x86-64-v2'; " + step + isa)
        self.assertIn('isa=x86-64-v2', out)   # what the person set stays
        # SSE4.2 without AVX2: built for older processors (x86-64-v2), said, not stopped
        out = ps_text(mocks + "$env:SSBU_ISA = $null; function Test-CpuFeature { param([int]$Feature) $Feature -ne 40 }; "
                      + step + isa)
        self.assertIn('AMD Ryzen 7 3700X 8-Core Processor - has no AVX2: the game is built for older processors (x86-64-v2)', out)
        self.assertIn('isa=\n', out.replace('\r', '') + '\n')   # (the build asks Windows itself)
        self.assertNotIn('STOPPED', out)
        out = ps_text(mocks + "function Test-CpuFeature { $false }; " + step)   # below x86-64-v2: stopped
        self.assertIn('STOPPED: The processor (AMD Ryzen 7 3700X 8-Core Processor) has no SSE4.2', out)
        # Windows before 10 version 2004 (build 19041) cannot be asked: the name, which stops a family without SSE4.2
        older = mocks.replace('19045', '18363')
        for name, said in (('Intel(R) Core(TM)2 Duo CPU E8400', 'STOPPED: The processor (Intel(R) Core(TM)2 Duo CPU E8400) '
                                                                 'has no SSE4.2'),
                           ('Intel(R) Core(TM) i7-3770 CPU @ 3.40GHz', 'Intel(R) Core(TM) i7-3770 CPU @ 3.40GHz - has no AVX2: '
                                                                        'the game is built for older processors (x86-64-v2)')):
            with self.subTest(name):
                out = ps_text(older.replace('AMD Ryzen 7 3700X 8-Core Processor', name) + "$env:SSBU_ISA = $null; " + step + isa)
                self.assertIn(said, out)
                self.assertNotIn('isa=avx2', out)

    def test_pc_check_keeps_the_build_folder_s_choice(self):
        # What build\isa.txt says (tools/isa.py): a choice SSBU_ISA made for the last build ('told', what the game's
        # start-up message has a player do: SSBU_ISA=x86-64-v2) is not overridden by the name on a Windows that cannot be
        # asked (before build 19041); a folder an older version built (ssbu.exe, no isa.txt) stays avx2 when the name
        # does not say. What the installer sets is what the build is told (its environment is the build's).
        def check(name, files, windows='18363', features='$null', env='$null'):
            with tempfile.TemporaryDirectory(prefix='installer-test-') as tmp:
                for rel, text in files.items():
                    Path(tmp, 'build').mkdir(exist_ok=True)
                    Path(tmp, 'build', rel).write_text(text, newline='\n')
                mocks = PC_MOCKS.replace('AMD Ryzen 7 3700X 8-Core Processor', name).replace('19045', windows)
                out = ps_text(mocks + f"$Root = '{tmp}'; $env:SSBU_ISA = {env}; "
                              f"function Test-CpuFeature {{ param([int]$Feature) {features} }}; "
                              + PC_STEP + "; 'isa=' + $env:SSBU_ISA")
            return out.replace('\r', '') + '\n'
        avx2, unknown = 'Intel(R) Core(TM) i5-4590 CPU @ 3.30GHz', 'Intel(R) Xeon(R) CPU E5-2680 v3 @ 2.50GHz'
        told = 'x86-64-v2\ntold\n# the instruction set this folder\'s build is compiled for\n'
        out = check(avx2, {'isa.txt': told, 'ssbu.exe': 'MZ'})
        self.assertIn(f'{avx2} - has AVX2: the game stays built for x86-64-v2, as SSBU_ISA chose for the last build', out)
        self.assertIn('isa=\n', out)   # (not told avx2: the build keeps build\isa.txt's choice)
        self.assertNotIn('STOPPED', out)
        out = check(avx2, {'isa.txt': 'avx2\ntold\n'})   # (the installer's own SSBU_ISA=avx2, kept)
        self.assertIn('the game stays built for avx2, as SSBU_ISA chose for the last build', out)
        self.assertIn('isa=\n', out)
        out = check(avx2, {'isa.txt': 'x86-64-v2\nchosen\n'})   # (not told: the name says, as before)
        self.assertIn('isa=avx2\n', out)
        out = check(avx2, {'isa.txt': told}, env="'avx2'")   # (SSBU_ISA set: what the person set stays)
        self.assertIn('isa=avx2\n', out)
        self.assertNotIn('stays built for', out)
        # Windows asked (build 19041 and later): a told choice is kept on a processor with AVX2, and said
        out = check(avx2, {'isa.txt': told}, windows='19045', features='$true')
        self.assertIn(f'{avx2} - has AVX2: the game stays built for x86-64-v2, as SSBU_ISA chose', out)
        self.assertIn('isa=\n', out)
        out = check(avx2, {'isa.txt': told}, windows='19045', features='$Feature -ne 40')   # (one without: x86-64-v2 anyway)
        self.assertIn(f'{avx2} - has no AVX2: the game is built for older processors (x86-64-v2)', out)
        # a name that does not say: the folder an older version built stays avx2; with no build, x86-64-v2
        out = check(unknown, {'ssbu.exe': 'MZ'})
        self.assertIn(f'{unknown} - whether it has AVX2 is unknown: the game stays built for avx2, as it was (Windows cannot '
                      'be asked; if the game then says the processor lacks AVX2, build it with SSBU_ISA=x86-64-v2', out)
        self.assertIn('isa=\n', out)
        out = check(unknown, {'isa.txt': 'x86-64-v2\nchosen\n', 'ssbu.exe': 'MZ'})
        self.assertIn('the game stays built for x86-64-v2, as it was (Windows cannot be asked; SSBU_ISA=avx2 builds for AVX2', out)
        out = check(unknown, {})
        self.assertIn(f'{unknown} - whether it has AVX2 is unknown: the game is built for older processors (x86-64-v2)', out)
        self.assertIn('isa=\n', out)

    def test_source_version(self):
        sha = '9fdc8fd21b3fde86c3e58a1e634a7e76a87220c7'
        got = ps(f"@{{ zip = (Read-SourceVersion '{sha.upper()} 2026-10-19'); git = (Read-SourceVersion '$Format:%H %cs$'); "
                 f"none = (Read-SourceVersion ''); long = (Read-SourceVersion '{sha}0') }}")
        self.assertEqual(got['zip'], sha)
        self.assertIsNone(got['git'])     # a git checkout: the placeholder
        self.assertIsNone(got['none'])
        self.assertIsNone(got['long'])    # 41 hex digits are not a commit

    def test_source_version_filled_in_by_downloads(self):
        attributes = (ROOT / '.gitattributes').read_text()
        self.assertIn('tools/source_version.txt export-subst', attributes.splitlines())
        self.assertIn('$Format:%H', (ROOT / 'tools/source_version.txt').read_text())

    def test_foreign_commit(self):
        shared = '8025b483b0443adb5668395eca31f9250e8c8efb'
        other = '9fdc8fd21b3fde86c3e58a1e634a7e76a87220c7'
        got = ps("@{ ws = (Resolve-ForeignCommit '598d05240fc146f7184b3450653e2eec2ee97312'); "
                 "upper = (Resolve-ForeignCommit '3D5BA9095BF4A2C0D146DF31ADEC0D59B8337BBB'); "
                 f"other = (Resolve-ForeignCommit '{other}') }}")
        self.assertEqual(got, {'ws': shared, 'upper': shared, 'other': other})

    def test_published_sha256(self):
        h = '100e41cb62feabba16563990abbea1e1112def73a8098fa604b9b3369165c218'
        got = ps(f"@{{ a = (Read-PublishedSha256 '{h.upper()}  OpenSmash.exe'); b = (Read-PublishedSha256 '{h}'); "
                 f"c = (Read-PublishedSha256 'Not Found'); d = (Read-PublishedSha256 '{h}0  x') }}")
        self.assertEqual(got, {'a': h, 'b': h, 'c': None, 'd': None})

    def test_pre_release_launcher_stays(self):
        # (0.6.4-rc.1: the install ended with v0.6.3's OpenSmash.exe in the place of the pre-release's)
        cases = [('0.6.4-rc.2', 'v0.6.3', True), ('0.6.4-rc.2', 'v0.6.4', False), ('0.6.4-rc.2', 'v0.6.5', False), ('0.6.10-rc.1', 'v0.6.9', True),
                 ('0.6.4-rc.2', 'v0.6.4-rc.3', False), ('0.6.3', 'v0.6.2', False), ('0.0.0-dev', 'v0.6.3', False), ('', 'v0.6.3', False),
                 ('0.6.4-rc.2', 'main', False)]
        out = ps_text('; '.join(f"'{i}=' + (Test-PreReleaseLauncherStays '{v}' '{t}')" for i, (v, t, _) in enumerate(cases)))
        for i, (v, t, want) in enumerate(cases):
            self.assertIn(f'{i}={want}', out, (v, t))
        # the release the launcher names, only a pre-release's: a final one's as before (GitHub's latest; here: not asked)
        mock = "function Invoke-Api { param($Url) @{ Ok = $true; Data = @{ tag_name = 'v0.6.3' } } }; "
        for tag, want in (('v0.6.4-rc.2', 'v0.6.4-rc.2'), ('v0.6.2', 'v0.6.3'), ('', 'v0.6.3'), ('v0.6.4-rc.2; x', 'v0.6.3')):
            self.assertIn('ref=' + want, ps_text(f"$Root = 'C:\\none'; $env:OPENSMASH_UPDATE_CHANNEL = ''; $env:OPENSMASH_RELEASE_TAG = '{tag}'; " + mock + "'ref=' + (Get-UpdateRef)"), tag)

    def test_never_older_than_the_folder(self):
        # (0.6.3's launcher beside files of 0.6.4 put 0.6.3's files back by itself: no older launcher here, no older files)
        new_hash = __import__('hashlib').sha256(b'MZ release').hexdigest()
        with tempfile.TemporaryDirectory() as root:
            os.makedirs(os.path.join(root, 'tools'))
            Path(root, 'tools', 'recomp.py').write_text('mine')
            here = f"$Root = '{root}'; $env:OPENSMASH_LAUNCHER_REBUILDS = ''; "
            cases = [('', True), ('0.6.3', True), ('v0.6.3-rc.9', True), ('v0.6.4-rc.5', False), ('0.6.4', False), ('v0.6.10', False), ('v1.0.0', False)]
            ask = '; '.join(f"'{i}=' + (Test-OlderThanSources '{v}')" for i, (v, _) in enumerate(cases))
            self.assertNotIn('=True', ps_text(here + ask))   # (a folder of before 0.6.4 does not say its version: as before)
            Path(root, 'tools', 'release_version.txt').write_text('0.6.4\n')
            out = ps_text(here + ask)
            for i, (v, want) in enumerate(cases):
                self.assertIn(f'{i}={want}', out, v)
            # the launcher: a local build's stays, and none is fetched where there is none; the version's own is
            fetch = (f"function Get-Command {{ }}; function Get-Text {{ '{new_hash}  OpenSmash.exe' }}; "
                     "function Invoke-Download { param($Url, $Dest, $What) 'from ' + $Url | Out-Host; [IO.File]::WriteAllText($Dest, 'MZ release') }; ")
            exe = Path(root, 'OpenSmash.exe')
            out = ps_text(here + fetch + "$Script:UpdateRef = 'v0.6.3'; Step-Launcher")
            self.assertIn("the latest release, v0.6.3, is older than this folder's files", out)
            self.assertFalse(exe.exists(), out)
            out = ps_text(here + fetch + "$Script:UpdateRef = 'v0.6.4'; Step-Launcher")
            self.assertIn('/releases/download/v0.6.4/OpenSmash.exe', out)
            self.assertEqual(exe.read_bytes(), b'MZ release')
            exe.write_bytes(b'MZ built here')
            out = ps_text(here + fetch + "$Script:UpdateRef = 'v0.6.3'; 'swapped=' + (Update-LauncherExe)")
            self.assertIn('swapped=False', out)
            self.assertEqual(exe.read_bytes(), b'MZ built here')
            # the files: an update asked for by an older launcher
            made = os.path.join(root, 'made.zip')
            for theirs, want in ((None, False), ('0.6.3\n', False), ('0.6.4\n', True)):
                with zipfile.ZipFile(made, 'w') as z:
                    z.writestr('OpenSmash-x/tools/recomp.py', 'theirs')
                    if theirs:
                        z.writestr('OpenSmash-x/tools/release_version.txt', theirs)
                Path(root, 'tools', 'source_version.txt').write_text('a' * 40 + '\n')
                out = ps_text(here + "function Invoke-Api { @{ Ok = $false } }; function Invoke-Http { @{ Code = 0 } }; "
                              f"function Invoke-Download {{ param($Url, $Dest, $What) Copy-Item -LiteralPath '{made}' -Destination $Dest }}; "
                              f"'updated=' + (Update-FromZip '{'a' * 40}' '{'b' * 40}' '2026-12-26')")
                self.assertIn(f'updated={want}', out, theirs)
                self.assertEqual('older than the version in this folder' in out, not want, out)
                self.assertEqual(Path(root, 'tools', 'recomp.py').read_text(), 'theirs' if want else 'mine', out)
                self.assertTrue(Path(root, 'tools', 'source_version.txt').read_text().startswith(('b' if want else 'a') * 40), out)

    def test_a_players_folder_never_builds_the_launcher(self):
        # Building the launcher takes six minutes of an install, and a PC with the .NET SDK did it. Only a git checkout does
        # now: a player's folder takes the published one, and when that cannot be had the setup goes on and says how to get it.
        good = __import__('hashlib').sha256(b'MZ release').hexdigest()
        stub = ("$r = Split-Path -Parent $PSScriptRoot; 'BUILT HERE'; foreach ($d in 'OpenSmash.Avalonia\\bin', 'OpenSmash.Avalonia\\obj', "
                "'OpenSmash.Core\\bin', 'OpenSmash.Core\\obj') { [void](New-Item -ItemType Directory -Force (Join-Path $r $d)); "
                "[IO.File]::WriteAllText((Join-Path $r \"$d\\x\"), 'x') }; if (Test-Path (Join-Path $r 'broken')) { throw 'no luck' }; "
                "[IO.File]::WriteAllText((Join-Path $r 'OpenSmash.exe'), 'MZ built')")
        cases = [   # name, the release's tag, its checksum, files put in the folder first, the launcher wanted, was it built
            ('same version', "'v0.6.4'", good, (), 'MZ release', False),
            ('an older release', "'v0.6.3'", good, (), None, False),
            ('a newer release', "'v0.6.5'", good, (), 'MZ release', False),
            ('following main', "'main'", good, (), 'MZ release', False),
            ('no answer from GitHub', '$null', good, (), None, False),
            ('a wrong checksum', "'v0.6.4'", 'a' * 64, (), None, False),
            ('no checksum', "'v0.6.4'", '', (), None, False),
            ('the download fails', "'v0.6.4'", good, ('nonet',), None, False),
            ('a test build', "'v0.6.4'", good, ('tools/test_build.txt',), None, False),
            ('a git checkout', "'v0.6.4'", good, ('.git',), 'MZ built', True),
            ('a checkout whose build fails', "'v0.6.5'", good, ('.git', 'broken'), 'MZ release', True),
        ]

        def one(case):
            name, ref, digest, files, want, built = case
            with tempfile.TemporaryDirectory() as root:
                os.makedirs(os.path.join(root, 'tools'))
                Path(root, 'tools', 'release_version.txt').write_text('0.6.4\n')
                Path(root, 'tools', 'build_launcher.ps1').write_text(stub)
                for f in files:
                    os.makedirs(os.path.dirname(os.path.join(root, f)), exist_ok=True)
                    Path(root, f).write_text('mine')
                out = ps_text(f"$Root = '{root}'; $Script:UpdateRef = {ref}; $env:OPENSMASH_UPDATE_CHANNEL = ''; $env:OPENSMASH_RELEASE_TAG = ''; "
                              "$env:OPENSMASH_LAUNCHER_REBUILDS = ''; function Get-Command { 'dotnet' }; "
                              "function Get-LatestReleaseFromPage { @{ Tag = $null; NoRelease = $false } }; "
                              "function Invoke-Api { @{ Ok = $false; NotFound = $false; Error = 'no network' } }; "
                              f"function Get-Text {{ '{digest}  OpenSmash.exe' }}; "
                              "function Invoke-Download { param($Url, $Dest, $What) if (Test-Path (Join-Path $Root 'nonet')) { throw 'no network' }; "
                              "'from ' + $Url | Out-Host; [IO.File]::WriteAllText($Dest, 'MZ release') }; Step-Launcher; 'WENT ON'")
                left = [d for d in ('OpenSmash.Avalonia/bin', 'OpenSmash.Avalonia/obj', 'OpenSmash.Core/bin', 'OpenSmash.Core/obj') if os.path.exists(os.path.join(root, d))]
                keeps = 4 if '.git' in files else 0
                self.assertEqual('goes on without it. To get it, start this setup again later' in out, want is None, out)
                self.assertEqual('/releases/download/launcher-main/' in out, ref == "'main'", out)
                exe = Path(root, 'OpenSmash.exe')
                return name, (exe.read_text() if exe.exists() else None, 'BUILT HERE' in out, 'WENT ON' in out, len(left),
                              os.path.exists(str(exe) + '.download')), (want, built, True, keeps, False), out
        from concurrent.futures import ThreadPoolExecutor
        with ThreadPoolExecutor(4) as pool:
            for name, got, want, out in pool.map(one, cases):
                with self.subTest(name):
                    self.assertEqual(got, want, out)

    def test_launcher_exe_refresh(self):
        # An OpenSmash.exe that is not the latest release's is swapped for it (the old one kept as .old); the release's
        # own, a copy following main, and a git checkout are left alone. Downloads are made up.
        new = b'MZ new launcher'
        new_hash = __import__('hashlib').sha256(new).hexdigest()
        with tempfile.TemporaryDirectory() as root:
            def run(ref, exe, git=False, text=None, download=b'MZ new launcher', old_left=None, rebuilds=False):
                for name in ('OpenSmash.exe', 'OpenSmash.exe.old', 'OpenSmash.exe.download'):
                    if os.path.exists(os.path.join(root, name)):
                        os.remove(os.path.join(root, name))
                if exe is not None:
                    Path(root, 'OpenSmash.exe').write_bytes(exe)
                if old_left is not None:
                    Path(root, 'OpenSmash.exe.old').write_bytes(old_left)
                if git:
                    os.makedirs(os.path.join(root, '.git'), exist_ok=True)
                elif os.path.isdir(os.path.join(root, '.git')):
                    os.rmdir(os.path.join(root, '.git'))
                body = text if text is not None else f"'{new_hash}  OpenSmash.exe'"
                mocks = (f"$Root = '{root}'; $Script:UpdateRef = '{ref}'; $env:OPENSMASH_LAUNCHER_REBUILDS = '{'1' if rebuilds else ''}'; "
                         f"function Get-Text {{ param($Url) $Url | Out-File -Append -LiteralPath (Join-Path $Root 'urls.txt'); {body} }}; "
                         f"function Invoke-Download {{ param($Url, $Dest, $What) [IO.File]::WriteAllText($Dest, '{download.decode()}') }}; ")
                out = ps_text(mocks + "'swapped=' + (Update-LauncherExe)")
                exe_path = Path(root, 'OpenSmash.exe')
                self.assertFalse(os.path.exists(os.path.join(root, 'OpenSmash.exe.download')), out)   # never left behind
                return (out, exe_path.read_bytes() if exe_path.exists() else None,
                        os.path.exists(os.path.join(root, 'OpenSmash.exe.old')))
            out, exe, old = run('v0.5.0', b'MZ old launcher')
            self.assertIn('swapped=True', out)
            self.assertIn("OpenSmash.exe is now v0.5.0's", out)
            self.assertEqual(exe, new)
            self.assertTrue(old)
            self.assertIn('/releases/download/v0.5.0/OpenSmash.exe.sha256', Path(root, 'urls.txt').read_text('utf-16'))
            out, exe, old = run('v0.5.0', new)
            self.assertIn('swapped=False', out)
            self.assertIn("OpenSmash.exe is v0.5.0's", out)
            # following main: main's build, the prerelease launcher-main (.github/workflows/launcher-main.yml), so a copy
            # on main without the .NET SDK does not keep a launcher that cannot sign in (#510)
            Path(root, 'urls.txt').unlink()
            out, exe, old = run('main', b'MZ old launcher')
            self.assertIn('swapped=True', out)
            self.assertIn("OpenSmash.exe is now main's", out)
            self.assertEqual((exe, old), (new, True))
            self.assertIn('/releases/download/launcher-main/OpenSmash.exe.sha256', Path(root, 'urls.txt').read_text('utf-16'))
            out, exe, _ = run('main', new)
            self.assertIn('swapped=False', out)
            self.assertIn("OpenSmash.exe is main's", out)
            out, exe, _ = run('main', b'MZ old launcher', download=b'MZ tampered')
            self.assertIn('swapped=False', out)
            self.assertEqual(exe, b'MZ old launcher')
            out, exe, _ = run('main', b'MZ old launcher', rebuilds=True)   # a launcher with the SDK rebuilds its own
            self.assertIn('swapped=False', out)
            self.assertEqual(exe, b'MZ old launcher')
            out, exe, _ = run('v0.5.0', b'MZ old launcher', git=True)
            self.assertIn('swapped=False', out)
            self.assertEqual(exe, b'MZ old launcher')
            out, exe, _ = run('v0.5.0', b'MZ old launcher', rebuilds=True)   # the new launcher rebuilds it itself
            self.assertIn('swapped=False', out)
            self.assertEqual(exe, b'MZ old launcher')
            # a download that is not what the checksum says, no network, no checksum: the old one stays, untouched
            for kwargs in ({'download': b'MZ tampered'}, {'text': "throw 'no network'"}, {'text': "'Not Found'"}):
                out, exe, old = run('v0.5.0', b'MZ old launcher', **kwargs)
                self.assertIn('swapped=False', out, kwargs)
                self.assertEqual(exe, b'MZ old launcher', kwargs)
                self.assertFalse(old, kwargs)
            # last time's swap: the .old is removed; a swap that stopped half-way (no OpenSmash.exe) gets it back
            out, exe, old = run('v0.5.0', new, old_left=b'MZ old launcher')
            self.assertEqual((exe, old), (new, False))
            out, exe, old = run('v0.5.0', None, old_left=b'MZ old launcher', text="throw 'no network'")
            self.assertEqual((exe, old), (b'MZ old launcher', False))

    def test_main_launcher_tag_is_the_workflows(self):
        # The tag the installer downloads main's OpenSmash.exe from is the one the workflow publishes, as a prerelease
        # that never takes "latest" (the stable channel's releases/latest), with the checksum beside the exe.
        tag = re.search(r"^\$MainLauncherTag = '([^']+)'", SCRIPT.read_text(encoding='utf-8'), re.M).group(1)
        flow = (ROOT / '.github/workflows/launcher-main.yml').read_text(encoding='utf-8')
        self.assertIn(f"$tag = '{tag}'", flow)
        self.assertIn('--prerelease --latest=false', flow)
        self.assertIn('OpenSmash.exe OpenSmash.exe.sha256 --clobber', flow)
        self.assertIn('branches: [main]', flow)
        self.assertNotRegex(tag, r'^v\d|^launcher-v')   # (release.yml's v* and launcher-release.yml's launcher-v* tags)

    def test_update_ref_never_main_by_mistake(self):
        # The release channel: the API's tag; its 404 (no release) is main; the API failing (no network, its hourly limit)
        # asks github.com's releases/latest page, and with no answer at all the ref is unknown ($null), never main: a
        # release copy was compared with main and its finished update called unfinished (Discord, 2026-11-18).
        def ref(api, page):
            return ps(f"$env:OPENSMASH_UPDATE_CHANNEL = 'release'; $Root = [IO.Path]::GetTempPath(); "
                      f"function Invoke-Api {{ param($Url) {api} }}; function Get-LatestReleaseFromPage {{ {page} }}; "
                      "@{ ref = (Get-UpdateRef); why = $Script:UpdateRefProblem }")
        ok = "@{ Ok = $true; Data = [pscustomobject]@{ tag_name = 'v0.4.1' } }"
        limit = "@{ Ok = $false; NotFound = $false; Error = 'HTTP 403' }"
        none = "@{ Ok = $false; NotFound = $true; Error = 'HTTP 404' }"
        silent = "@{ Tag = $null; NoRelease = $false }"
        self.assertEqual(ref(ok, "throw 'not asked'")['ref'], 'v0.4.1')
        self.assertEqual(ref(none, "throw 'not asked'")['ref'], 'main')
        self.assertEqual(ref(limit, "@{ Tag = 'v0.4.1'; NoRelease = $false }")['ref'], 'v0.4.1')
        self.assertEqual(ref(limit, "@{ Tag = $null; NoRelease = $true }")['ref'], 'main')
        self.assertEqual(ref(limit, silent), {'ref': None, 'why': 'HTTP 403'})
        got = ps("@{ a = (Read-ReleaseTagFromUrl 'https://github.com/O/R/releases/tag/v0.4.1'); "
                 "b = (Read-ReleaseTagFromUrl 'https://github.com/O/R/releases/tag/v1.0%2Bx'); "
                 "c = (Read-ReleaseTagFromUrl 'https://github.com/O/R/releases'); d = (Read-ReleaseTagFromUrl '') }")
        self.assertEqual(got, {'a': 'v0.4.1', 'b': 'v1.0+x', 'c': None, 'd': None})

    def test_update_with_the_release_unknown(self):
        # Step-Update with GitHub not saying which release is the latest: no update (to main or anything), a warning; and
        # the launcher's proof line (__OPENSMASH_SOURCE__) when the copy is checked to be the release's.
        with tempfile.TemporaryDirectory() as root:
            local = 'a' * 40
            Path(root, 'tools').mkdir()
            Path(root, 'tools', 'source_version.txt').write_text(f'{local} 2026-11-17')
            base = (f"$env:OPENSMASH_UPDATE_CHANNEL = 'release'; $Root = '{root}'; "
                    "function Get-LatestReleaseFromPage { @{ Tag = $null; NoRelease = $false } }; "
                    "function Update-FromZip { 'ZIP ' + $args[1] }; ")
            out = ps_text(base + "function Invoke-Api { param($Url) $Url | Out-Host; @{ Ok = $false; NotFound = $false; Error = 'HTTP 403' } }; "
                          "'result=' + (Step-Update)")
            self.assertIn('result=False', out)
            self.assertIn('which release is the latest (HTTP 403)', out)
            self.assertNotIn('/commits/main', out)
            self.assertNotIn('ZIP', out)
            current = ("function Invoke-Api { param($Url) if ($Url -like '*/releases/latest') { @{ Ok = $true; Data = [pscustomobject]@{ tag_name = 'v0.4.1' } } } "
                       f"else {{ @{{ Ok = $true; Data = [pscustomobject]@{{ sha = '{local}'; commit = [pscustomobject]@{{ committer = [pscustomobject]@{{ date = '2026-11-17T00:00:00Z' }} }} }} }} }} }}; ")
            out = ps_text(base + current + "'result=' + (Step-Update)")
            self.assertIn('result=False', out)
            self.assertIn('__OPENSMASH_SOURCE__ ' + local, out)

    def test_update_at_the_release_already_says_so(self):
        # (#599, #639) the launcher's update with the sources at the release already (its game build still pending):
        # the proof line, so the launcher calls the update finished and goes on to the rebuild
        with tempfile.TemporaryDirectory() as root:
            local = 'b' * 40
            Path(root, 'tools').mkdir()
            Path(root, 'tools', 'source_version.txt').write_text(f'{local} 2026-11-27')
            for f in ('runtime/recomp.h', 'runtime/gpu_shader_cache.h', 'tools/recomp.py', 'tools/build_game.py', 'tools/cc.py'):
                os.makedirs(os.path.join(root, os.path.dirname(f)), exist_ok=True)
                Path(root, f).write_text('x')   # (a complete copy: nothing missing to fetch again)
            base = (f"$env:OPENSMASH_UPDATE_COMMIT = '{local}'; $Root = '{root}'; "
                    "function Update-FromZip { 'ZIP' }; function Invoke-Api { 'API' }; ")
            out = ps_text(base + "'result=' + (Step-Update)")
            self.assertIn('at the release already', out)
            self.assertIn('__OPENSMASH_SOURCE__ ' + local, out)
            self.assertIn('result=False', out)
            out = ps_text(base + "$env:SSBU_UPDATE_SAY_CURRENT = '0'; 'result=' + (Step-Update)")
            self.assertNotIn('__OPENSMASH_SOURCE__', out)

    def test_launcher_only_fallback(self):
        # -LauncherOnly (a launcher rebuild that failed): the release's OpenSmash.exe, whatever OPENSMASH_LAUNCHER_REBUILDS
        # says; $Script:LauncherIsRelease tells the helper whether OpenSmash.exe is the release's afterwards.
        new = b'MZ new launcher'
        new_hash = __import__('hashlib').sha256(new).hexdigest()
        with tempfile.TemporaryDirectory() as root:
            def run(ref, exe):
                Path(root, 'OpenSmash.exe').write_bytes(exe)
                for name in ('OpenSmash.exe.old',):
                    if os.path.exists(os.path.join(root, name)):
                        os.remove(os.path.join(root, name))
                mocks = (f"$Root = '{root}'; $Script:UpdateRef = {ref}; $env:OPENSMASH_LAUNCHER_REBUILDS = ''; "
                         "function Get-LatestReleaseFromPage { @{ Tag = $null; NoRelease = $false } }; "
                         "function Invoke-Api { @{ Ok = $false; NotFound = $false; Error = 'HTTP 403' } }; "
                         f"function Get-Text {{ '{new_hash}  OpenSmash.exe' }}; "
                         f"function Invoke-Download {{ param($Url, $Dest, $What) [IO.File]::WriteAllText($Dest, '{new.decode()}') }}; ")
                return ps_text(mocks + "[void](Update-LauncherExe); 'release=' + $Script:LauncherIsRelease")
            self.assertIn('release=True', run("'v0.4.1'", b'MZ old launcher'))   # swapped
            self.assertIn('release=True', run("'v0.4.1'", new))                  # already the release's
            self.assertIn('release=True', run("'main'", b'MZ old launcher'))     # following main: main's build
            out = run('$null', b'MZ old launcher')                                 # GitHub not saying: nothing done
            self.assertIn('release=False', out)
            self.assertEqual(Path(root, 'OpenSmash.exe').read_bytes(), b'MZ old launcher')
            # (test/os-opt) a test build (tools/test_build.txt) keeps its own launcher, release or not
            os.makedirs(os.path.join(root, 'tools'), exist_ok=True)
            Path(root, 'tools', 'test_build.txt').write_text('0.0.0-test\n')
            self.assertIn('release=False', run("'v0.4.1'", b'MZ test launcher'))
            self.assertEqual(Path(root, 'OpenSmash.exe').read_bytes(), b'MZ test launcher')
        text = SCRIPT.read_text(encoding='utf-8')
        self.assertRegex(text, r"if \(\$LauncherOnly\) \{[^}]*OPENSMASH_LAUNCHER_REBUILDS = ''")
        for helper in ('tools/rebuild_launcher_after_update.ps1', 'tools/rebuild-all.ps1'):
            self.assertIn('-LauncherOnly', (ROOT / helper).read_text(encoding='utf-8'), helper)

    def test_launcher_outside_the_folder(self):
        # the OpenSmash.exe that was downloaded and is opened from there: the folder's new one is started to take its place
        with tempfile.TemporaryDirectory() as root:
            os.mkdir(os.path.join(root, 'tools'))
            Path(root, 'tools', 'release_version.txt').write_text('0.6.8\n')

            def asked(before='', here='0.6.8', its='0.6.6', product='OpenSmash.Avalonia', path='C:\\Downloads\\OpenSmash.exe'):
                return ps_text(f"$Root = '{root}'; $env:SSBU_GUI_INSTALL = '1'; $env:OPENSMASH_LAUNCHER_REBUILDS = ''; "
                               "function Get-CimInstance { [pscustomobject]@{ ParentProcessId = 4321 } }; "
                               f"function Get-Process {{ param($Id) if ($Id -ne 4321) {{ throw 'which' }}; [pscustomobject]@{{ Path = '{path}' }} }}; "
                               f"function Get-Item {{ param($LiteralPath) if ($LiteralPath -eq '{os.path.join(root, 'OpenSmash.exe')}') {{ $v = '{here}'; $p = 'OpenSmash.Avalonia' }} else {{ $v = '{its}'; $p = '{product}' }}; "
                               "[pscustomobject]@{ VersionInfo = [pscustomobject]@{ ProductName = $p; ProductVersion = $v } } }; "
                               "function Start-Process { param($FilePath, $ArgumentList, $WorkingDirectory) \"started $(Split-Path -Leaf $FilePath) $ArgumentList\" }; "
                               + before + "Update-LauncherCopy; 'over'")
            self.assertIn('started OpenSmash.exe --replace-copy 4321', asked())
            for why, how in (('the folder\'s own', {'path': os.path.join(root, 'OpenSmash.exe')}), ('as new', {'its': '0.6.8'}),
                             ('another program', {'product': 'Windows PowerShell'}), ('a launcher that may not know the word', {'here': '0.6.6', 'its': '0.6.5'}),
                             ('no launcher', {'before': "$env:SSBU_GUI_INSTALL = ''; "}), ('one that replaces itself', {'before': "$env:OPENSMASH_LAUNCHER_REBUILDS = '1'; "}),
                             ('a dry run', {'before': '$DryRun = $true; '}), ('a PC that does not say', {'before': "function Get-CimInstance { throw 'no' }; "})):
                out = asked(**how)
                self.assertNotIn('started', out, why)
                self.assertIn('over', out, why)
            os.mkdir(os.path.join(root, '.git'))
            self.assertNotIn('started', asked())
        text = SCRIPT.read_text(encoding='utf-8')
        # (by the update's build as well: a launcher of 0.6.4 to 0.6.7 runs its own version's installer for the files, this one for the build)
        self.assertRegex(text, r"if \(\$BuildAfterUpdate\) \{\s+Update-LauncherCopy")

    def test_shortcuts_on_the_desktop_and_in_the_start_menu(self):
        with tempfile.TemporaryDirectory() as root:
            places = [os.path.join(root, 'desk'), os.path.join(root, 'programs')]
            for place in places:
                os.mkdir(place)
            Path(root, 'OpenSmash.exe').write_bytes(b'MZ')
            step = (f"$Root = '{root}'; function Get-DesktopFolder {{ '{places[0]}' }}; function Get-ProgramsFolder {{ '{places[1]}' }}; "
                    "Step-Extras @{ Shortcut = $%s; Firewall = $false }; ")
            ps_text(step % 'false')
            self.assertEqual([os.listdir(place) for place in places], [[], []])
            out = ps_text(step % 'true')
            names = ['OpenSmash-Launcher.lnk', 'OpenSmash-Ultimate.lnk']
            self.assertEqual(sorted(os.listdir(places[0])), names, out)
            self.assertEqual(sorted(os.listdir(os.path.join(places[1], 'OpenSmash'))), names, out)
            self.assertIn('already there', ps_text(step % 'true'))

    def test_a_shortcut_that_cannot_be_made_stops_nothing(self):
        """(0.6.4: the setup stopped at step 8 on a desktop it could not write to)"""
        for name in ('desk', 'Bureau é', 'デスクトップ', 'Рабочий стол'):
            with self.subTest(name), tempfile.TemporaryDirectory() as root:
                # (Windows' own maker of shortcuts, WScript.Shell, saves none under a name the PC's code page lacks: said too)
                saves = name.encode('mbcs', 'replace').decode('mbcs') == name
                desk, programs = os.path.join(root, name), os.path.join(root, 'Programs ' + name)
                os.mkdir(desk)
                os.mkdir(programs)
                Path(root, 'OpenSmash.exe').write_bytes(b'MZ')
                step = ("$Root = '%s'; function Get-DesktopFolder { '%s' }; function Get-ProgramsFolder { '%s' }; "
                        "Step-Extras @{ Shortcut = $true; Firewall = $false }; Write-Host 'WENT ON'")
                deny = ['icacls', desk, '/deny', f'*{USER_SID()}:(WD,AD)', '/q']
                subprocess.run(deny, capture_output=True, check=True)
                try:
                    out = ps_text(step % (root, desk, programs))
                finally:
                    subprocess.run(['icacls', desk, '/remove:d', f'*{USER_SID()}', '/q'], capture_output=True, check=True)
                self.assertIn('WENT ON', out)
                self.assertEqual(out.count('could not be made'), 2 if saves else 4, out)
                self.assertEqual(os.listdir(desk), [])
                self.assertEqual(len(os.listdir(os.path.join(programs, 'OpenSmash'))), 2 if saves else 0, out)   # (the other place still has them)
                out = ps_text(step % (root, desk, programs))   # (writable again)
                self.assertIn('WENT ON', out)
                self.assertEqual(len(os.listdir(desk)), 2 if saves else 0, out)
        for desk in ('', 'Q:\\none\\Desktop'):   # (no desktop at all, or on a drive that is not there)
            out = ps_text(step % (tempfile.gettempdir(), desk, ''))
            self.assertIn('WENT ON', out)

    def test_sha256(self):
        with tempfile.TemporaryDirectory() as root:
            Path(root, 'f').write_bytes(b'abc')
            want = __import__('hashlib').sha256(b'abc').hexdigest()
            f = os.path.join(root, 'f')
            got = ps(f"@{{ h = (Get-Sha256 '{f}'); ok = (Test-FileSha256 '{f}' '{want.upper()}'); "
                     f"bad = (Test-FileSha256 '{f}' '{'0' * 64}') }}")
            self.assertEqual(got, {'h': want, 'ok': True, 'bad': False})

    def test_update_decision(self):
        got = ps("@{ a = (Get-UpdateDecision 'ahead'); i = (Get-UpdateDecision 'identical'); b = (Get-UpdateDecision 'behind'); "
                 "d = (Get-UpdateDecision 'diverged'); x = (Get-UpdateDecision 'something') }")
        self.assertEqual(got, {'a': 'update', 'i': 'current', 'b': 'newer', 'd': 'diverged', 'x': 'unknown'})

    def test_removed_paths(self):
        got = ps("@{ r = (Get-RemovedPaths @('tools/a.py', 'tools/old.py', 'README.md', 'docs/Gone.md', '../evil.txt', 'x/../../y', 'C:/z') "
                 "@('tools/a.py', 'readme.md', 'tools/new.py')); none = (Get-RemovedPaths @('a') @('A')) }")
        self.assertEqual(got['r'], ['tools/old.py', 'docs/Gone.md'])   # case-only renames kept, escapes refused
        self.assertEqual(got['none'], [])

    def test_online_server_merge(self):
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
        def lit(s):
            return '$null' if s is None else "'" + s.replace("'", "''") + "'"
        expr = '@{ ' + '; '.join(f"'{k}' = (Merge-OnlineServer {lit(l)} {lit(o)} {lit(n)})" for k, (l, o, n, _) in cases.items()) + ' }'
        got = ps(expr)
        for k, (_l, _o, _n, want) in cases.items():
            self.assertEqual(got[k].replace('\r\n', '\n'), want, k)

    def test_config_path(self):
        """online_name.txt where the game reads it (runtime/config_folder.h): config\\ once the game has made it."""
        with tempfile.TemporaryDirectory() as tmp:
            expr = (f"$r = '{tmp}'; @(foreach ($n in 'online_name.txt', 'online_server.txt') "
                    "{ (Get-ConfigPath $r $n).Substring($r.Length) })")
            self.assertEqual(ps(expr), ['\\online_name.txt', '\\online_server.txt'])
            os.makedirs(os.path.join(tmp, 'config'))
            Path(tmp, 'config', 'version.ini').write_text('version = 1\n')
            self.assertEqual(ps(expr), ['\\config\\online_name.txt', '\\online_server.txt'])
            Path(tmp, 'config', 'online_server.txt').write_text('off\n')
            self.assertEqual(ps(expr), ['\\config\\online_name.txt', '\\config\\online_server.txt'])

    def test_command_line_round_trip(self):
        args = ['plain', 'with space', 'quote"inside', 'trailing\\', 'back\\"quote', 'C:\\My Dump\\', '']
        lit = ', '.join("'" + a.replace("'", "''") + "'" for a in args)
        line = ps(f"@{{ line = (Join-CommandLine @({lit})) }}")['line']
        r = subprocess.run(f'"{sys.executable}" -c "import sys, json; print(json.dumps(sys.argv[1:]))" {line}',
                           capture_output=True, text=True)
        self.assertEqual(json.loads(r.stdout), args, line)

    def test_restart_arguments(self):
        got = ps("@{ a = (Get-RestartArguments @{ DryRun = [switch]$true; SkipBuild = [switch]$false; Game = 'D:\\My Dump'; Jobs = 4 }); "
                 "b = (Get-RestartArguments @{ NoUpdate = [switch]$true }); c = (Get-RestartArguments @{}) }")
        self.assertEqual(got['a'], ['-DryRun', '-Game', 'D:\\My Dump', '-Jobs', '4', '-NoUpdate'])
        self.assertEqual(got['b'], ['-NoUpdate'])
        self.assertEqual(got['c'], ['-NoUpdate'])

    def test_restart_arguments_with_keys(self):
        # (0F9CE095: the launcher's Setup passes -Keys; $Bound.Keys was that folder, and the updated installer got
        # "-D:\...\Keys", bound to -DryRun. Also as $PSBoundParameters is: a Dictionary, not a hashtable)
        bound = ("$d = New-Object 'System.Collections.Generic.Dictionary[string,object]'; "
                 "$d['NoWizard'] = [switch]$true; $d['Game'] = 'D:\\Games\\CON games\\Smash'; "
                 "$d['Keys'] = 'D:\\Games\\CON games\\Keys'; $d['Jobs'] = 14; ")
        got = ps(bound + "@{ a = (Get-RestartArguments $d); "
                 "b = (Get-RestartArguments @{ Keys = 'K:\\x'; Shaders = [switch]$true }) }")
        self.assertEqual(got['a'], ['-Game', 'D:\\Games\\CON games\\Smash', '-Jobs', '14', '-Keys', 'D:\\Games\\CON games\\Keys',
                                    '-NoWizard', '-NoUpdate'])
        self.assertEqual(got['b'], ['-Keys', 'K:\\x', '-Shaders', '-NoUpdate'])
        old = ps("$env:SSBU_RESTART_ARGS_FIX = '0'; " + bound + "@{ a = (Get-RestartArguments $d) }")
        self.assertNotIn('-Keys', old['a'])   # (the switch: the bug as it was)

    def test_compiler_step_without_clang(self):
        # (the first run on a PC without the compiler: no Visual Studio, one edition, two editions, no winget;
        # the dry run says the download route comes first, with msvc_deps.py plan's lines, then the Build Tools)
        with tempfile.TemporaryDirectory(prefix='installer-test-') as tmp:
            Path(tmp, 'setup.exe').write_bytes(b'')
            mocks = (f"$DryRun = $true; $VsInstallerDir = '{tmp}'; "
                     "function Get-PythonOutput { param([string[]]$Arguments) $global:planned = ($Arguments -join ' '); "
                     "  @{ Output = ('LLVM 23.1.3 from GitHub: https://x/llvm.tar.zst' + [char]10 + "
                     "'  only after you accept Microsoft''s license terms: https://x/license'); Code = 0 } }; "
                     "function Test-Compiler { @{ Ok = $false; Output = 'ERROR: clang-cl.exe was not found' } }; ")
            winget = "function Get-Command { [pscustomobject]@{ Source = 'C:\\winget.exe' } }; "
            one = "@{ Path = 'C:\\VS\\BuildTools'; Product = 'Microsoft.VisualStudio.Product.BuildTools' }"
            two = one + "; @{ Path = 'C:\\VS\\Community'; Product = 'Microsoft.VisualStudio.Product.Community' }"
            cases = {
                'none': (winget + "function Get-VsInstances { return @() }; ", 'would run: winget install --id Microsoft.VisualStudio.BuildTools'),
                'one': (winget + f"function Get-VsInstances {{ {one} }}; ", 'Visual Studio in C:\\VS\\BuildTools: setup.exe modify'),
                'two': (winget + f"function Get-VsInstances {{ {two} }}; ", 'Visual Studio in C:\\VS\\BuildTools: setup.exe modify'),
                'no winget': ("function Get-Command { $null }; function Get-VsInstances { }; ", 'visual-cpp-build-tools'),
            }
            for name, (setup, want) in cases.items():
                out = ps_text(mocks + setup + "try { Step-Compiler } catch { 'STOPPED: ' + $_.Exception.Message }; 'PLAN: ' + $global:planned")
                self.assertIn(want, out, name)
                self.assertNotIn("property 'Count' cannot be found", out, name)
                self.assertIn('would run tools\\msvc_deps.py install', out, name)
                self.assertIn("only after you accept Microsoft's license terms: https://x/license", out, name)
                self.assertIn('msvc_deps.py plan', out, name)
                self.assertLess(out.index('msvc_deps.py install'), out.index(want), name)   # that route first
                if name != 'no winget':
                    self.assertNotIn('STOPPED', out, name)
            out = ps_text(mocks + cases['none'][0] + "$BuildTools = $true; Step-Compiler")   # -BuildTools: straight to them
            self.assertNotIn('msvc_deps', out)
            self.assertIn('would run: winget install --id Microsoft.VisualStudio.BuildTools', out)

    def test_compiler_step_download_route(self):
        # the download route's outcomes: it works; declined (stops: the Build Tools are under the same
        # license); it fails, or works but the check after it does not (removed): the Build Tools next
        with tempfile.TemporaryDirectory(prefix='installer-test-') as tmp:
            Path(tmp, 'setup.exe').write_bytes(b'')
            mocks = (f"$VsInstallerDir = '{tmp}'; $global:n = 0; $global:removed = $false; $global:vs = $false; "
                     "function Test-Compiler { $global:n++; if ($global:n -le $global:fails) { @{ Ok = $false; Output = 'ERROR: no compiler' } } "
                     "  else { @{ Ok = $true; Output = ('  clang-cl: C:\\x\\clang-cl.exe' + [char]10 + '  toolchain: deps\\llvm (LLVM 23.1.3) with deps\\msvc') } } }; "
                     "function Install-PortableCompiler { $global:how }; "
                     "function Remove-PortableCompiler { $global:removed = $true }; "
                     "function Get-VsInstances { @{ Path = 'C:\\VS\\BuildTools'; Product = 'Microsoft.VisualStudio.Product.BuildTools' } }; "
                     "function Start-Process { param($FilePath, $ArgumentList, $Verb, [switch]$Wait, [switch]$PassThru) "
                     "  $global:vs = $true; [pscustomobject]@{ ExitCode = 0 } }; ")
            report = "; 'REMOVED: ' + $global:removed; 'VS: ' + $global:vs; 'CHECKS: ' + $global:n"
            out = ps_text(mocks + "$global:how = 'done'; $global:fails = 1; Step-Compiler" + report)
            self.assertIn('toolchain: deps\\llvm (LLVM 23.1.3)', out)
            self.assertIn('VS: False', out)
            self.assertIn('CHECKS: 2', out)
            out = ps_text(mocks + "$global:how = 'declined'; $global:fails = 1; try { Step-Compiler } catch { 'STOPPED: ' + $_.Exception.Message }" + report)
            self.assertIn("STOPPED: Microsoft's license terms were not accepted", out)
            self.assertIn('VS: False', out)
            out = ps_text(mocks + "$global:how = 'failed'; $global:fails = 1; Step-Compiler" + report)
            self.assertIn('installing the Visual Studio Build Tools instead', out)
            self.assertIn('VS: True', out)
            self.assertIn('REMOVED: False', out)
            out = ps_text(mocks + "$global:how = 'done'; $global:fails = 2; Step-Compiler" + report)
            self.assertIn('the downloaded compiler did not pass the check', out)
            self.assertIn('REMOVED: True', out)
            self.assertIn('VS: True', out)
            self.assertIn('CHECKS: 3', out)

    def test_compiler_downloaded_by_the_build(self):
        # a first install with the license accepted: left to build_game.py, which downloads it while it prepares the game
        # files; when that fails (exit status 3) the old way, once, and the build again. A built game, or no acceptance,
        # or SSBU_COMPILER_LATER=0: before the game files, as before
        with tempfile.TemporaryDirectory(prefix='installer-test-') as tmp:
            Path(tmp, 'tools').mkdir()
            mocks = (f"$Root = '{tmp}'; $AcceptLicense = $true; $env:OPENSMASH_RELEASE_TAG = ''; $global:runs = @(); $global:now = 0; "
                     "function Test-Compiler { @{ Ok = $false; Output = 'ERROR: no compiler that works' } }; "
                     "function Step-PortableCompiler { $global:now++; $true }; "
                     "function Invoke-Python { param([string[]]$Arguments) $global:runs += ($Arguments -join ' '); "
                     "  if ($Arguments[0] -like '*build_game.py' -and $global:runs.Count -le $global:bad) { 3 } else { 0 } }; ")
            both = ("Step-Compiler; Step-Build @{ Game = 'D:\\G'; Keys = 'D:\\K'; Firmware = '' } | Out-Null; "
                    "'NOW: ' + $global:now; 'BUILDS: ' + @($global:runs | Where-Object { $_ -like '*build_game.py*--accept-license' }).Count")
            out = ps_text(mocks + "$global:bad = 0; " + both)
            self.assertIn('NOW: 0', out)
            self.assertIn('BUILDS: 1', out)
            # an update asks no second time where the compiler was set up before (0.6.5: a no stopped every update)
            again = mocks + "$global:bad = 0; $AcceptLicense = $false; $BuildAfterUpdate = $true; " + both.replace('Step-Compiler; ', '')
            self.assertIn('BUILDS: 0', ps_text(again))
            Path(tmp, 'deps', 'msvc').mkdir(parents=True)
            self.assertIn('BUILDS: 1', ps_text(again))
            shutil.rmtree(Path(tmp, 'deps'))
            # (what the log says: no error where nothing is wrong; another reason is named)
            self.assertNotIn('ERROR', out)
            self.assertIn('the one on this PC cannot be used: no compiler that works', out)
            none = ps_text(mocks + "function Test-Compiler { @{ Ok = $false; Output = \"x`n  ERROR: No compiler (clang-cl.exe) was found. Install one\" } }; Step-Compiler")
            self.assertIn('none on this PC yet, as expected', none)
            self.assertNotIn('ERROR', none)
            self.assertIn('(step 9)', none)
            out = ps_text(mocks + "$global:bad = 1; " + both)
            self.assertIn('NOW: 1', out)
            self.assertIn('BUILDS: 2', out)
            for before in ("$env:SSBU_COMPILER_LATER = '0'; ", "$AcceptLicense = $false; "):
                self.assertIn('NOW: 1', ps_text(mocks + before + "Step-Compiler; 'NOW: ' + $global:now"))
            Path(tmp, 'build').mkdir()
            Path(tmp, 'build', 'ssbu.exe').write_bytes(b'')
            self.assertIn('NOW: 1', ps_text(mocks + "Step-Compiler; 'NOW: ' + $global:now"))

    def test_zstd_check_before_python_314(self):
        # Python 3.13 and older have no compression package: asking for compression.zstd raised
        # there, so a Python with zstandard installed was taken for one without it
        check = ps("@{ code = $ZstdCheck }")['code']
        self.assertNotIn('"', check)
        older = ("import sys, types, importlib.machinery; sys.modules['compression'] = None; "
                 "sys.version_info = (3, 13, 7, 'final', 0); ")
        fake_zstandard = ("m = types.ModuleType('zstandard'); m.__spec__ = importlib.machinery.ModuleSpec('zstandard', None); "
                          "sys.modules['zstandard'] = m; ")
        no_zstandard = "import sys; sys.modules['zstandard'] = None; "
        def run(prefix):
            return subprocess.run([sys.executable, '-c', prefix + f'exec({check!r})'], capture_output=True, text=True)
        r = run(older + fake_zstandard)
        self.assertEqual(r.returncode, 0, r.stderr)                 # 3.13 with zstandard: there
        r = run(older + no_zstandard)
        self.assertEqual((r.returncode, r.stderr), (1, ''))         # 3.13 without: a plain no, no error
        if sys.version_info >= (3, 14):
            r = run(no_zstandard)
            self.assertEqual(r.returncode, 0, r.stderr)             # 3.14: compression.zstd

    def test_small_decisions(self):
        got = ps("@{ fw = (Get-FirewallRuleCommand 'C:\\OpenSmash\\build\\ssbu.exe' 'WindowSmash (ssbu.exe)'); "
                 "v1 = (Test-PythonVersionText 'Python 3.14.6'); v2 = (Test-PythonVersionText '3.10.0'); "
                 "v3 = (Test-PythonVersionText '3.9.13'); v4 = (Test-PythonVersionText 'Python was not found'); "
                 "v5 = (Test-PythonVersionText '2.7.18'); "
                 "d1 = (Get-DiskNeedGb 60 25); d2 = (Get-DiskNeedGb 60 70) }")
        self.assertIn('New-NetFirewallRule', got['fw'])
        self.assertIn("-Program 'C:\\OpenSmash\\build\\ssbu.exe'", got['fw'])
        self.assertIn("-DisplayName 'WindowSmash (ssbu.exe)'", got['fw'])
        self.assertIn('-Direction Inbound', got['fw'])
        self.assertEqual([got['v1'], got['v2'], got['v3'], got['v4'], got['v5']], [True, True, False, False, False])
        self.assertEqual(got['d1'], 35)
        self.assertEqual(got['d2'], 0)

    def test_update_disk_need(self):
        # (0.5.7: the update's build asked the setup's 60 GB less dump\ and build\ even with the game set up already)
        with tempfile.TemporaryDirectory() as top:
            dump = Path(top) / 'dump'
            (dump / 'exefs').mkdir(parents=True)
            (dump / 'modules').mkdir()
            for f in ('exefs/main', 'exefs/main.npdm', 'exefs/rtld', 'exefs/sdk', 'exefs/subsdk0', 'modules/romfs.cfg'):
                (dump / f).write_bytes(b'')
            before = ps(f"Test-GamePrepared '{top}'")
            (dump / 'modules' / 'aoc.none').write_bytes(b'')
            after = ps(f"Test-GamePrepared '{top}'")
        self.assertEqual((before, after), (False, True))
        got = ps("@{ trimmed = (Get-UpdateDiskNeedGb 45 0.2 22 $true); full = (Get-UpdateDiskNeedGb 60 17 30 $true); "
                 "setup = (Get-UpdateDiskNeedGb 60 2 22 $false); fresh = (Get-UpdateDiskNeedGb 60 0 0 $true) }")
        self.assertEqual(got['trimmed'], 13)   # (data read in place, generated C removed: the build folder back to 35 GB)
        self.assertEqual(got['full'], 5)       # (never more than the setup's figure, 60 - 17 - 30 = 13)
        self.assertEqual(got['setup'], 36)     # (not set up yet: as before)
        self.assertEqual(got['fresh'], 35)
        with tempfile.TemporaryDirectory() as top:   # (the game itself as an .nsz: its plain copy stays)
            for name, size in (('Game/base.nsz', 2 << 20), ('update.nsz', 1 << 19), ('other.xci', 3 << 20)):
                (Path(top) / name).parent.mkdir(exist_ok=True)
                (Path(top) / name).write_bytes(bytes(size))
            got = ps(f"@{{ some = (Get-NszGameGb '{top}' 1MB); none = (Get-NszGameGb '{top}'); no = (Get-NszGameGb '') }}")
        self.assertAlmostEqual(got['some'] * 1024, 2.5)
        self.assertEqual((got['none'], got['no']), (0, 0))
        installer = SCRIPT.read_text(encoding='utf-8')
        self.assertIn('$need = Get-UpdateDiskNeedGb $NeedDiskGb $held.dump $held.build (Test-GamePrepared $Root) -LeastGb $least', installer)

    def test_disk_need_in_two_steps(self):
        # (0.6.4) 8 GB when our own compiler makes the game; what the build asks for later when it cannot (tools/disk_room.py)
        # is never more than what the next setup's first step asks
        got = ps("@{ ours = (Get-SetupNeedGb $true $false); slow = (Get-SetupNeedGb $true $true); plain = (Get-SetupNeedGb $false $false); "
                 "plainslow = (Get-SetupNeedGb $false $true); l = @((Get-LeastDiskGb $false $false $false), (Get-LeastDiskGb $false $false $true), "
                 "(Get-LeastDiskGb $false $true $true), (Get-LeastDiskGb $true $true $false), (Get-LeastDiskGb $true $true $true)); "
                 "u = (Get-UpdateDiskNeedGb 8 6 3 $true -LeastGb 3.5); "
                 "full = (Get-FullDiskAdvice 'C:\\x' 0.2); room = (Get-FullDiskAdvice 'C:\\x' 5); drive = (Test-DriveCompresses '\\\\nowhere\\x') }")
        self.assertEqual([got[k] for k in ('ours', 'slow', 'plain', 'plainslow')], [8, 11, 11, 18])
        self.assertEqual(got['l'], [3, 6.5, 0, 3.5, 6.5])
        self.assertEqual(got['u'], 3.5)
        self.assertIn('The disk is full: only', got['full'])
        self.assertEqual((got['room'], got['drive']), ('', False))
        sys.path.insert(0, str(ROOT / "tools"))
        import disk_room
        self.assertGreaterEqual(got['l'][1], disk_room.need_gb(1, True, True))
        self.assertGreaterEqual(got['l'][0], disk_room.need_gb(1, False, True))
        with tempfile.TemporaryDirectory() as top:
            before = ps(f"@((Test-SlowCompiler '{top}' $null), (Test-SlowCompiler '{top}' 1), (Test-SlowCompiler '{top}' 2))")
            (Path(top) / 'build' / 'occ').mkdir(parents=True)
            (Path(top) / 'build' / 'occ' / 'blocked.txt').write_text('x')
            after = ps(f"@{{ a = (Test-SlowCompiler '{top}' 0) }}")
        self.assertEqual((before, after), ([False, True, False], {'a': True}))

    def test_venv_base(self):
        # deps\venv is made from 3.10 up to $PythonMinor (the tested one), never the Microsoft Store's Python
        store = 'C:\\Users\\a\\AppData\\Local\\Microsoft\\WindowsApps\\PythonSoftwareFoundation.Python.3.13_q\\python.exe'
        got = ps("@{ ok = (Test-VenvBase '3.13.3' 'C:\\Python313\\python.exe'); top = (Test-VenvBase '3.14.2' 'C:\\Python314\\python.exe'); "
                 "new = (Test-VenvBase '3.15.0a1' 'C:\\Python315\\python.exe'); old = (Test-VenvBase '3.9.13' 'C:\\Python39\\python.exe'); "
                 f"store = (Test-VenvBase '3.13.3' '{store}'); none = (Test-VenvBase '3.13.3' ''); minor = $PythonMinor }}")
        self.assertEqual(got['minor'], '3.14')
        self.assertEqual([got[k] for k in ('ok', 'top', 'new', 'old', 'store', 'none')], [True, True, False, False, False, False])

    def test_a_damaged_python_is_told_from_a_whole_one(self):
        # (0.6.4-rc.2) it answers with its version, but its zipfile has no ZipFile: deps\\venv was made from it, at every try.
        # Damaged here through PYTHONPATH, which Clear-PythonVariables then takes away.
        with tempfile.TemporaryDirectory() as top:
            (Path(top) / 'zipfile.py').write_text('')
            got = ps(f"$(& {{ $py = @('{sys.executable}'); [Environment]::SetEnvironmentVariable('PYTHONPATH', '{top}'); "
                     "$env:PYTHONIOENCODING = 'utf-8'; $bad = Get-PythonFault $py; $runs = [bool](Test-PythonCommand $py); "
                     "Clear-PythonVariables; @{ bad = $bad; runs = $runs; ok = (Get-PythonFault $py); "
                     "more = (Get-PythonFault $py 'import no_such_module'); kept = $env:PYTHONIOENCODING; path = $env:PYTHONPATH } })")
        self.assertIn("cannot import name 'ZipFile'", got['bad'])
        self.assertIn('no_such_module', got['more'])
        self.assertEqual((got['runs'], got['ok'], got['kept'], got['path']), (True, None, 'utf-8', None))

    def test_a_32_bit_python_is_passed_over(self):
        # (0.6.5: deps\\venv was made from one, and the compiler's download could not be unpacked in it)
        check = re.search(r"^\$PythonCheck = '(.*)'$", (ROOT / 'tools' / 'install_opensmash.ps1').read_text(encoding='utf-8-sig'), re.M)[1].replace("''", "'")
        for start, fault in (('', None), ('import sys; sys.maxsize = 2**31 - 1; ', 'a 32-bit Python: the build needs a 64-bit one')):
            r = subprocess.run([sys.executable, '-c', start + check], capture_output=True, text=True)
            self.assertEqual((r.returncode == 0, r.stderr.strip() or None), (fault is None, fault))

    PYTHON_MOCKS = ("$DryRun = $false; $global:said = @(); function Write-Step { }; function Write-Info { }; "
                    "function Write-Warn { param($t) $global:said += $t }; "
                    "function Get-PythonOutput { @{ Code = 0; Output = '' } }; ")

    def python_step(self, top, fault, packages):
        """Step-Python with a Python on the PC: `fault`, what its venv lacks; `packages`, whether they go into the venv."""
        return ps_text(self.PYTHON_MOCKS + f"$Root = '{top}'; "
                       "function New-FakeVenv { New-Item -ItemType Directory -Force -Path (Join-Path $args[2] 'Scripts') | Out-Null; "
                       "[IO.File]::WriteAllText((Join-Path $args[2] 'Scripts\\python.exe'), ''); $global:LASTEXITCODE = 0 }; "
                       "function Find-VenvBase { @{ Command = @('py'); Version = '3.14.6'; Exe = 'New-FakeVenv' } }; "
                       f"function Test-PythonCommand {{ '3.14.6' }}; function Get-PythonFault {{ {fault} }}; "
                       "function Install-OwnPython { @{ Command = @('own'); Version = '3.14.8' } }; "
                       f"function Add-PythonPackages {{ if ($Script:Python[0] -ne 'own' -and -not {packages}) {{ throw 'pip failed.' }} }}; "
                       "Step-Python; 'uses=' + $Script:Python[0] + ' said=' + $global:said.Count")

    def test_python_step_leaves_a_python_that_does_not_work(self):
        for fault, packages, own in (('$null', '$true', False), ("'ImportError: x'", '$true', True), ('$null', '$false', True)):
            with self.subTest(fault=fault, packages=packages), tempfile.TemporaryDirectory() as top:
                out = self.python_step(top, fault, packages)
                venv = Path(top) / 'deps' / 'venv'
                self.assertEqual('uses=own said=1' in out, own, out)
                self.assertEqual((venv / '.opensmash-ready').exists(), not own, out)
                self.assertEqual(venv.exists(), not own, out)            # (a retry must not find the broken one)

    def test_own_python_whose_packages_do_not_load_is_set_up_again_once(self):
        """deps\\python there, pip content, a package that cannot be loaded: every Resume stopped after 2 seconds (0.6.4 rc.4)."""
        # there: a deps\python of an earlier run; loads: after how many set-ups its packages load; pip: what pip's install returns
        for there, loads, pip, sac, setups, told in ((True, 1, 0, 0, 1, 'uses=own'), (True, 9, 0, 0, 1, 'An antivirus may'), (True, 9, 0, 1, 1, 'Smart App Control is on'),
                                                     (False, 9, 0, 0, 1, 'An antivirus may'), (True, 9, 1, 0, 0, 'pip could not install')):
            with self.subTest(there=there, loads=loads, pip=pip, sac=sac), tempfile.TemporaryDirectory() as top:
                own = Path(top) / 'deps' / 'python' / 'python.exe'
                if there:
                    own.parent.mkdir(parents=True)
                    own.write_text('')
                out = ps_text(self.PYTHON_MOCKS + f"$Root = '{top}'; $global:setups = 0; function Find-VenvBase {{ $null }}; "
                              "function Test-PythonCommand { '3.14.8' }; function Get-PythonFault { $null }; "
                              f"function Get-SmartAppControlState {{ {sac} }}; function Invoke-Python {{ {pip} }}; "
                              f"function Get-PythonOutput {{ param($a) if ($a[1] -like 'import Crypto*' -and $global:setups -lt {loads}) "
                              "{ @{ Code = 1; Output = ('Traceback' + [char]10 + 'ImportError: blocked') } } else { @{ Code = 0; Output = '' } } }; "
                              f"function Install-OwnPython {{ $global:setups++; @{{ Command = @('{own}'); Version = '3.14.8' }} }}; "
                              "try { Step-Python; 'uses=own' } catch { $_.Exception.Message }; 'setups=' + $global:setups; $global:said")
                self.assertIn(told, out)
                self.assertIn(f'setups={setups}', out)
                self.assertEqual('ImportError: blocked' in out, pip == 0, out)     # (the log says which package, and why)

    def test_own_python_with_files_gone_is_set_up_again_once(self):
        """deps\\python there, but pip does not even start ("No module named 'select'"): get-pip.py failed at every try (0.6.6)."""
        for whole, told, setups in ((1, 'uses=own', 1), (9, 'get-pip.py failed', 1)):   # (after how many set-ups pip works)
            with self.subTest(whole=whole), tempfile.TemporaryDirectory() as top:
                own = Path(top) / 'deps' / 'python' / 'python.exe'
                own.parent.mkdir(parents=True)
                own.write_text('')
                out = ps_text(self.PYTHON_MOCKS + f"$Root = '{top}'; $global:setups = 0; function Find-VenvBase {{ $null }}; "
                              "function Test-PythonCommand { '3.14.8' }; function Get-PythonFault { $null }; "
                              "function Invoke-Download { param($u, $to) [IO.File]::WriteAllText($to, '') }; "
                              f"function Invoke-Python {{ if ($global:setups -lt {whole}) {{ 1 }} else {{ 0 }} }}; "
                              f"function Get-PythonOutput {{ param($a) @{{ Code = [int]($a[1] -eq 'pip' -and $global:setups -lt {whole}); Output = '' }} }}; "
                              f"function Install-OwnPython {{ $global:setups++; @{{ Command = @('{own}'); Version = '3.14.8' }} }}; "
                              "try { Step-Python; 'uses=own' } catch { $_.Exception.Message }; 'setups=' + $global:setups; $global:said")
                self.assertIn(told, out)
                self.assertIn(f'setups={setups}', out)

    def test_own_python_is_unpacked_again_when_damaged(self):
        for bad, told in ((1, 'uses=3.14.8'), (2, 'does not work after two downloads')):
            with self.subTest(bad=bad), tempfile.TemporaryDirectory() as top:
                source = Path(top) / 'source.zip'
                with zipfile.ZipFile(source, 'w') as z:
                    z.writestr('python.exe', '')
                    z.writestr('python314._pth', 'python314.zip\n#import site\n')
                (Path(top) / 'deps' / 'python').mkdir(parents=True)
                (Path(top) / 'deps' / 'python' / 'old.txt').write_text('')
                out = ps_text(self.PYTHON_MOCKS + f"$Root = '{top}'; $global:got = 0; function Get-Text {{ '' }}; "
                              f"function Invoke-Download {{ param($u, $to) $global:got++; Copy-Item '{source}' $to }}; "
                              "function Test-PythonCommand { '3.14.8' }; "
                              f"function Get-PythonFault {{ if ($global:got -le {bad}) {{ 'ImportError: x' }} }}; "
                              "try { 'uses=' + (Install-OwnPython).Version } catch { $_.Exception.Message }; 'downloads=' + $global:got")
                self.assertIn(told, out)
                self.assertIn('downloads=2', out)
                self.assertFalse((Path(top) / 'deps' / 'python' / 'old.txt').exists())
                self.assertIn('\nimport site', (Path(top) / 'deps' / 'python' / 'python314._pth').read_text())

    def test_toml_check_before_python_311(self):
        check = re.search(r"^\$TomlCheck = '(.*)'\r?$", SCRIPT.read_text(encoding='utf-8'), re.M).group(1).replace("''", "'")
        older = "import sys; sys.version_info = (3, 10, 12, 'final', 0); "
        r = subprocess.run([sys.executable, '-c', older + "import importlib.util as u; "
                            "u.find_spec = lambda n, _f=u.find_spec: None if n == 'tomli' else _f(n); " + f'exec({check!r})'],
                           capture_output=True, text=True)
        self.assertEqual((r.returncode, r.stderr), (1, ''))          # 3.10 without tomli: a plain no
        if sys.version_info >= (3, 11):                              # (the tools still run on 3.10, maybe without tomli)
            r = subprocess.run([sys.executable, '-c', check], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)              # this Python (3.11 or newer): tomllib


class InstallerPatternTests(unittest.TestCase):
    """Test-Sse42ByName's patterns, read from the installer and tried with Python's re where PowerShell is not there to
    run test_sse42_by_processor_name: the same names. Not case-sensitive, as PowerShell's -match; the constructs they
    use (\\b, \\s, \\d, classes, groups, alternation) mean the same to .NET's regex."""
    def test_sse42_by_processor_name(self):
        text = SCRIPT.read_text(encoding='utf-8')
        body = text[text.index('function Test-Sse42ByName'):]
        body = body[:body.index('\n}\n')]
        families = re.findall(r"'([^']*)'", body[body.index('$families = @('):body.index('foreach')])
        self.assertGreaterEqual(len(families), 14)
        self.assertIn('if ($Name -match $family) { return $false }', body)
        for name, want in InstallerDecisionTests.SSE42_BY_NAME.items():
            got = False if any(re.search(family, name, re.I) for family in families) else None
            self.assertEqual(got, want, name)


    def test_config_path_as_the_launcher(self):
        """The installer finds online_name.txt by the launcher's rule (tests/test_launcher_ini.py runs that one)."""
        def rule(text):
            body = text[text.index('function Get-ConfigPath'):]
            body = body[body.index('$inFolder ='):]
            return body[:body.index('\n}\n')].replace('\r', '')
        text = SCRIPT.read_text(encoding='utf-8')
        self.assertEqual(rule(text), rule((ROOT / 'tools/launcher.ps1').read_text(encoding='utf-8')))
        self.assertIn("$nameFile = Get-ConfigPath $Root 'online_name.txt'", text)
        self.assertNotRegex(text, r"Join-Path \$Root '(display\.ini|controllers\.ini|launcher\.ini|online_name\.txt|online_direct\.txt)'")


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class SecondTryTests(unittest.TestCase):
    """A tester's setup of 0.6.4-rc.4: the compiler could not be set up during the build, the second try installed Visual
    Studio's through winget and built the game, and then the setup stopped before the shaders: winget's text was in
    Step-Build's answer ("Cannot convert System.Object[] to System.Boolean")."""

    def setup(self, tmp, portable):
        """Main with the build's first run failing at the compiler (3) and its second one good; only what is no part of
        that path is made up."""
        Path(tmp, 'winget.cmd').write_text('@echo Found Visual Studio Build Tools\n@echo installed> "%~dp0vs.txt"\n@echo Successfully installed\n')
        nothing = ('Step-CheckPc', 'Step-Python', 'Test-GameFilesFirst', 'Step-Sdl3', 'Step-Codecs', 'Step-Extras', 'Step-StaleShaders',
                   'Step-Launcher', 'Wait-Compact', 'Clear-PythonVariables', 'Remove-PortableCompiler')
        return ps_text(
            f"$Root = '{tmp}'; $AcceptLicense = $true; $VsInstallerDir = '{tmp}'; $env:OPENSMASH_RELEASE_TAG = ''; $env:OPENSMASH_SHADERS_AUTO = '1'; "
            "$Script:Python = @('python'); $global:builds = 0; $global:calls = @(); "
            + ' '.join(f"function {n} {{ }};" for n in nothing) +
            "function Step-Update { $false }; function Step-GameFiles { @{ Game = 'D:\\Game'; Keys = 'D:\\Keys'; Firmware = ''; Shortcut = $false } }; "
            "function Start-Compact { $null }; function Get-VsInstances { @() }; "
            f"function Get-Command {{ param($Name) [pscustomobject]@{{ Source = '{tmp}\\winget.cmd' }} }}; "
            f"function Install-PortableCompiler {{ '{'done' if portable else 'failed'}' }}; "
            f"function Test-Compiler {{ @{{ Ok = (${str(portable).lower()} -and $global:builds) -or (Test-Path '{tmp}\\vs.txt'); Output = 'clang-cl: here' }} }}; "
            "function Invoke-Python { param($Arguments) $n = Split-Path $Arguments[0] -Leaf; $global:calls += $n; "
            "  if ($n -eq 'build_game.py') { $global:builds++; if ($global:builds -eq 1) { return 3 }; [void](New-Item (Join-Path $Root 'build\\ssbu.exe') -Force) }; return 0 }; "
            "$r = @(Main); 'RESULT: ' + ($r -join '|') + ' BUILDS: ' + $global:builds + ' CALLS: ' + ($global:calls -join '|')")

    def test_the_shaders_follow_a_build_that_worked_at_the_second_try(self):
        for portable in (False, True):
            with self.subTest(portable), tempfile.TemporaryDirectory() as tmp:
                out = self.setup(tmp, portable)
                self.assertIn('could not be set up in the background', out)
                self.assertNotIn('ERROR', out)
                self.assertIn('RESULT: 0 BUILDS: 2', out)
                self.assertTrue(out.rstrip().endswith('shader_aot.py'), out)
                self.assertEqual('Successfully installed' in out, not portable, out)   # (winget's text, in the window)

    def test_no_programs_text_goes_into_a_functions_result(self):
        # every "& program" as a statement of its own hands what the program prints to the function's caller
        out = ps_text(
            f"$t = $e = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{SCRIPT}', [ref]$t, [ref]$e); "
            "$ast.FindAll({ param($n) $n -is [Management.Automation.Language.PipelineAst] -and $n.PipelineElements.Count -eq 1 -and "
            "$n.PipelineElements[0] -is [Management.Automation.Language.CommandAst] -and $n.PipelineElements[0].InvocationOperator -eq 'Ampersand' -and "
            "$n.Parent -is [Management.Automation.Language.StatementBlockAst] }, $true) | "
            "ForEach-Object { 'LINE ' + $_.Extent.StartLineNumber + ' ' + $_.Extent.Text }; 'END'")
        self.assertIn('END', out)
        self.assertEqual([l for l in out.splitlines() if l.startswith('LINE') and not re.search(r'& \$(refresh|Action)\b', l)], [])

    def test_a_failure_ends_with_1_whatever_was_printed_before(self):
        last = re.search(r'exit [^#\n]*Main[^#\n]*', SCRIPT.read_text(encoding='utf-8')).group(0)
        for main, code in (("'text'; return 1", 1), ('return 1', 1), ("'text'; return 0", 0)):
            r = subprocess.run([str(PS), '-NoProfile', '-Command', f'function Main {{ {main} }}; {last}'], capture_output=True)
            self.assertEqual(r.returncode, code, main)


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class HeldDownloadTests(unittest.TestCase):
    """A finished download that another program, an antivirus most often, still reads: Windows refuses to rename it."""

    def test_a_download_held_by_another_program_is_put_in_place_once_let_go(self):
        with tempfile.TemporaryDirectory() as tmp:
            new, exe = Path(tmp, 'x.exe.partial'), Path(tmp, 'x.exe')
            new.write_bytes(b'new')
            with open(new, 'rb') as f:
                out = ps_text(f"$HeldSeconds = 2; try {{ Move-Patiently '{new}' '{exe}' 'the launcher' }} catch {{ 'SAID: ' + $_.Exception.Message }}")
                self.assertRegex(' '.join(out.split()), 'SAID: the launcher is there, but Windows refused to put it in its place for 2 s: .*antivirus')
                self.assertEqual((new.exists(), exe.exists()), (True, False))
                timer = threading.Timer(3, f.close)
                timer.start()
                out = ps_text(f"Move-Patiently '{new}' '{exe}' 'the launcher'; 'MOVED'")
                timer.join()
            self.assertIn('MOVED', out)
            self.assertEqual(exe.read_bytes(), b'new')


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class InstallerFolderArgumentTests(unittest.TestCase):
    """A folder with a space and a backslash at its end ("D:\\my games\\"): Windows PowerShell's quoting made it swallow
    the arguments after it, and the installer said gamefiles.py missed --keys."""

    def test_the_backslash_goes_only_where_it_breaks_the_quoting(self):
        for folder, want in (('D:\\my games\\', 'D:\\my games'), ('D:\\my games', 'D:\\my games'),
                             ('D:\\games\\', 'D:\\games\\'), ('D:\\', 'D:\\'), ('', '')):
            self.assertEqual(ps(f"@{{ r = (ConvertTo-FolderArgument '{folder}') }}")['r'], want)

    def test_the_game_folder_is_read_with_spaces_and_backslashes(self):
        with tempfile.TemporaryDirectory() as tmp:
            game, keys = Path(tmp) / 'my games', Path(tmp) / 'my keys'
            game.mkdir()
            keys.mkdir()
            (keys / 'prod.keys').write_text('')
            python = sys.executable.replace("'", "''")
            r = ps(f"$(& {{ $Script:Python = @('{python}'); Test-GameFolder '{game}\\' '{keys}\\' }})")
            self.assertFalse(r['Ok'])
            self.assertIn('there are no game files here', r['Text'])

    def test_a_folder_given_as_a_device_path_is_read(self):
        # (0.6.4-rc.5, one PC: "the value of argument "drive" is null": Join-Path on a device path, right after the Python step)
        with tempfile.TemporaryDirectory() as tmp:
            python = sys.executable.replace("'", "''")
            for name in ('games', 'my games.'):   # (the second opens in this form only)
                game = '\\\\?\\' + os.path.join(tmp, name)
                os.mkdir(game)
                for file in ('prod.keys', 'title.keys', 'romfs.bin'):
                    open(game + '\\' + file, 'w').close()
                r = ps(f"$(& {{ $Script:Python = @('{python}'); @((Test-KeysFolder '{game}'), (Test-GameFolder '{game}' '{game}'), "
                       f"@{{ Text = (Get-PlainFolder '{game}') }}) }})")
                self.assertEqual(r[0]['Text'], 'prod.keys and title.keys found.')
                self.assertIn('romfs.bin found', r[1]['Text'])
                self.assertEqual(r[2]['Text'], game[4:] if name == 'games' else game)
                for file in ('prod.keys', 'title.keys', 'romfs.bin'):
                    os.remove(game + '\\' + file)
                os.rmdir(game)

    def test_only_a_device_path_is_shortened(self):
        for folder in ('', 'D:\\games', '\\\\server\\share', '\\\\?\\Volume{0}\\games', '\\\\?\\Q:\\not there', '\\\\?\\UNC\\127.0.0.1\\not there\\x'):
            self.assertEqual(ps(f"@{{ r = (Get-PlainFolder '{folder}') }}")['r'], folder)

    def test_the_setup_begins_with_the_plain_folders(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = ps_text("function Start-Transcript { }; function Stop-Transcript { }; function Clear-PythonVariables { }; "
                          "function Step-Python { Write-Host \"<$Game|$Keys|$Firmware>\" }; $PythonOnly = $true; "
                          f"$Game = '\\\\?\\{tmp}'; $Keys = '{tmp}'; $Firmware = ''; [void](Main)")
            self.assertIn(f'<{tmp}|{tmp}|>', out)


if __name__ == '__main__':
    unittest.main()
