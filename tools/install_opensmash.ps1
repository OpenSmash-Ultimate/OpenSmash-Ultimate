<#
.SYNOPSIS
Sets OpenSmash up on this PC in one go: what "OpenSmash.exe" runs.

.DESCRIPTION
Steps, each skipped when it is already done, so running it again carries on where it stopped:
  1. update    this folder brought to the newest commit of GitHub's main branch, then the updated
               installer run in its place. A copy from GitHub's ZIP knows its commit (tools\
               source_version.txt, filled in by the download: export-subst); GitHub says whether
               main is ahead of it; if so the new ZIP's files replace the changed ones (with fresh
               file times, so the build redoes what changed), files the new version dropped are
               removed, and online_server.txt keeps a lobby code or address you set. A git checkout
               of main with no changes of its own is fast-forwarded with git pull. Anything else
               (another branch, a commit GitHub does not have, no internet) is left as it is.
  2. check     64-bit Windows 10 or 11, a processor with SSE4.2 (x86-64-v2; with AVX2 the game
               is built for AVX2, without it for older processors, expected to be slower: tools\
               isa.py; when Windows cannot be asked, the processor's name: SSBU_ISA=avx2 is set for
               the build when it says AVX2, unless SSBU_ISA chose for the last build, which build\
               isa.txt keeps, and a family without SSE4.2 stops it), the installed RAM, the free
               space on this drive (about 8 GB for the build). A failed check stops with a plain
               message.
  3. python    a Python of OpenSmash's own with the packages (requirements.txt): deps\venv, made from a
               Python 3.10 to 3.14 on this PC when that one is whole (Get-PythonFault); otherwise, or when
               the venv or its packages fail, python.org's embeddable Python 3.14 in deps\python. One of
               these two that is damaged is made again. The PC's PYTHONPATH, PYTHONHOME and the like are
               ignored. Every later Python call uses the one found.
  4. compiler  clang-cl, found and tried by tools\build_game.py --check; otherwise first the compiler
               without Visual Studio: tools\msvc_deps.py install puts LLVM (from GitHub) and
               Microsoft's C runtime and Windows SDK (from Microsoft's servers, once you accept
               Microsoft's license terms, which it shows) into deps\llvm and deps\msvc, about 570 MB
               downloaded, no administrator rights. If that download or the check after it fails
               (or with -BuildTools): the Visual Studio Build Tools with the C++ workload and the
               Clang component, through winget (a few GB), or the missing components added to a
               Visual Studio already there (asks for administrator rights); without winget, the
               manual step and its link. Microsoft's license declined: it stops (the Build Tools
               come under the same license).
  5. sdl3      deps\SDL3 from the newest SDL3-devel-<version>-VC.zip on GitHub, checked against the
               SHA-256 the release lists (controllers other than Xbox pads).
  6. codecs    nothing to fetch: the music and movie codecs are built from third_party\ during the
               game build (tools\codec_libs.py).
  7. files     a window asking where your game files, keys and firmware are, filled in from yuzu's
               or Ryujinx's folders when they have them, showing what was found, and your online
               name (online_name.txt), so the first start asks nothing. The firmware is optional,
               for your console's own fonts: left empty, the game uses the open fonts of
               third_party\fonts_open (no Chinese, Japanese or Korean text).
  8. extras    a desktop shortcut to OpenSmash.exe and, if ticked, a Windows Firewall rule for
               build\ssbu.exe (asks for administrator rights once).
  9. build     tools\build_game.py with those folders: the game's program, fonts, data, DLC,
               fighters, then the build itself (5 to 30 minutes on most PCs with the shaders; minutes after an update).
 10. shaders   prepared in this same window; Play opens in the launcher when they are done.
Everything is written to install.log next to this folder's launchers.

Why the embeddable Python and not `winget install Python.Python.3.14`: the embeddable zip goes
into deps\python and touches nothing else on the PC (no PATH, no file associations, no second
Python for other programs to find), it needs no installer run, and it is 11 MB. Its drawbacks do
not matter here: it has no tkinter (this wizard is WinForms) and no pip until get-pip.py adds it.
winget's package would be the choice for a Python the user wants to keep for other things.

.PARAMETER DryRun
Say what each step would do and do nothing: no downloads, no installs, no wizard, no build.
.PARAMETER Game
.PARAMETER Keys
.PARAMETER Firmware
The folders, instead of the wizard's auto-detection (the wizard still shows them unless -NoWizard).
The firmware is optional.
.PARAMETER NoFirmware
No firmware, over one found: the game uses the open fonts of third_party\fonts_open.
.PARAMETER OnlineName
The online name to write into online_name.txt.
.PARAMETER NoWizard
Ask in this window instead of opening the wizard. With -Game and -Keys, those answers are used and nothing is asked.
.PARAMETER Shortcut
.PARAMETER Firewall
.PARAMETER Shaders
With -NoWizard -Game -Keys: put the desktop shortcut on, add the firewall rule, and prepare shaders after the build. The setup window asks these when it opens.
.PARAMETER SkipBuild
Prepare the game files (program, fonts, data, DLC, fighters) but stop before the build itself.
.PARAMETER Jobs
Passed to the build: how many files to compile at a time (default: by the installed RAM).
.PARAMETER NoUpdate
Do not look for a newer OpenSmash (the updated installer is started with it).
.PARAMETER UpdateOnly
Only bring this folder to the newest commit, then stop. The launcher's Update button uses this so
setup steps (compiler, game files, build) are not run again.
.PARAMETER PythonOnly
Only step 3: OpenSmash's own Python (deps\venv) and its packages, then stop. The launcher uses this
for an install from before deps\venv, one whose venv no longer runs, and after an update.
.PARAMETER BuildAfterUpdate
Check build prerequisites and incrementally rebuild the game from the folders saved by the last build.
Does not update source files, open the setup wizard, or rebuild the launcher.
.PARAMETER LauncherOnly
Only put the latest release's OpenSmash.exe here (checked against its published SHA-256), then stop. Used when
rebuilding the launcher with the .NET SDK failed. Exit 0 when OpenSmash.exe is the release's afterwards.
.PARAMETER BuildTools
For the compiler, install the Visual Studio Build Tools rather than download it into deps\.
.PARAMETER Rebuild
Build the game even when nothing that goes into it changed (without it, an update that changed only
the mod manager or other tools skips the build: tools\skyline.py uptodate).
.PARAMETER AcceptLicense
The setup window's checkbox: Microsoft's license terms for the C runtime and Windows SDK are already
accepted, so the compiler download does not ask again.
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [string]$Game,
    [string]$Keys,
    [string]$Firmware,
    [switch]$NoFirmware,
    [string]$OnlineName,
    [switch]$NoWizard,
    [switch]$Shortcut,
    [switch]$Firewall,
    [switch]$Shaders,
    [switch]$SkipBuild,
    [int]$Jobs,
    [switch]$NoUpdate,
    [switch]$UpdateOnly,
    [switch]$PythonOnly,
    [switch]$BuildAfterUpdate,
    [switch]$LauncherOnly,
    [switch]$BuildTools,
    [switch]$Rebuild,
    [switch]$AcceptLicense
)

$ErrorActionPreference = 'Stop'
if ($env:SSBU_GUI_INSTALL -eq '1') {   # (the shared launcher reads UTF-8, which the Python tools write; Windows PowerShell's own words are in the PC's old code page)
    try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
}
Set-StrictMode -Version Latest

$ScriptBound = $PSBoundParameters   # (this script's own arguments, to start the updated copy with)
$Root = Split-Path -Parent $PSScriptRoot
$Script:Python = $null            # the Python command: @(exe) or @('py', '-3')
$Script:WizardSnapshot = $null    # set to a .png path to have the wizard save a picture of itself and accept (tests)
$Script:Kernel32 = $null          # the type Test-CpuFeature declares IsProcessorFeaturePresent on (made once)
$HeldSeconds = 30                 # (Invoke-WithRetry: as long as tools\patient.py waits)
$Script:RestartManager = $null    # the type Get-FileHolders declares its calls on (made once)
$Script:FileSearch = $null        # the type Get-FileSearch declares FindFirstFileExW on (made once; $false: it can't be)

# ---- what to fetch, and from where -----------------------------------------------------------
$PythonMinor = '3.14'
$PythonFallbackVersion = '3.14.8'   # when python.org's listing cannot be read
$PythonFtp = 'https://www.python.org/ftp/python/'
$GetPipUrl = 'https://bootstrap.pypa.io/get-pip.py'
$SdlReleasesUrl = 'https://api.github.com/repos/libsdl-org/SDL/releases?per_page=30'
$SdlFallback = @{   # when GitHub's API cannot be read: a known release and its listed SHA-256
    Version = '3.4.18'
    Url = 'https://github.com/libsdl-org/SDL/releases/download/release-3.4.18/SDL3-devel-3.4.18-VC.zip'
    Sha256 = '78d84602ae616cfe26b33a73b7d3b9b6b56e8a6650e53d92c9c6ca938f747acd'
}
$VsBuildToolsId = 'Microsoft.VisualStudio.BuildTools'   # Visual Studio 2026's; 2022's is Microsoft.VisualStudio.2022.BuildTools
$VsBuildToolsUrl = 'https://visualstudio.microsoft.com/visual-cpp-build-tools/'
$VsInstallerDir = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
$NeedDiskGb = 45   # (Save disk space off: a full install of 0.6.3, 39.5 GB, and the 3.7 GB plain copy of an .nsz update)
# (SSBU_DATA_IN_PLACE=1, tools\build_game.py: the game's data is read from the game's own file, so the 14.5 GB
# decrypted copy is never written)
# (the launcher's "Save disk space", config\save_disk.txt = on: the build as with SSBU_DATA_IN_PLACE=1 and
# SSBU_TRIM=c,nsp,map,img, where neither is set by hand - tools\build_game.py save_disk_apply reads the same file.
# No file is on, the default since 0.6.4 (tools\save_disk.py's rule), after an update from an older version too: a decrypted
# copy of the game's data that is there stays there. OPENSMASH_SAVE_DISK_DEFAULT=off: no file is off, as 0.6.3)
$SaveDiskFile = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'config') 'save_disk.txt'
function Test-SaveDisk {
    if (Test-Path -LiteralPath $SaveDiskFile) {
        return ([string](Get-Content -LiteralPath $SaveDiskFile -TotalCount 1 -ErrorAction SilentlyContinue)).Trim() -match '^(?i)on'
    }
    return [string]$env:OPENSMASH_SAVE_DISK_DEFAULT -notmatch '^(?i)\s*off\s*$'
}
if (Test-SaveDisk) {
    if ($null -eq $env:SSBU_DATA_IN_PLACE) { $env:SSBU_DATA_IN_PLACE = '1' }
    if ($null -eq $env:SSBU_TRIM) { $env:SSBU_TRIM = 'c,nsp,map,img' }
    if ($null -eq $env:SSBU_LINK_MAP) { $env:SSBU_LINK_MAP = '0' }   # (no map at all: 0.8 GB less at the peak)
}
# (what a setup with the data read in place takes: Get-SetupNeedGb)
function Test-DriveCompresses {
    <# Whether Windows can store files of this folder's drive compressed ("Save disk space"): NTFS alone. #>
    param([string]$Path)
    try { return (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($Path))).DriveFormat -eq 'NTFS' } catch { return $false }
}
function Get-SetupNeedGb {
    <# (0.6.4) The free space a setup needs, in GB, with the game's data read in place: 8 (at its worst moment about 6 are in
       use), when OpenSmash's own compiler makes most of the game and Windows stores the build's files compressed. More on a
       drive without that ($Compresses), and more when that compiler cannot run here ($Slow: all of the game is then built
       from 5.7 GB of C). Whether it can is only known once the build tries it: tools\disk_room.py asks for the rest then. #>
    param([bool]$Compresses, [bool]$Slow)
    if ($Compresses) { if ($Slow) { return 11 } else { return 8 } }
    if ($Slow) { return 18 } else { return 11 }
}
function Test-SlowCompiler {
    <# Whether OpenSmash's own compiler is known not to run on this PC: it did not at the last build (tools\occ_build.py), or
       Smart App Control is on, which blocks a program made a minute ago. #>
    param([string]$Folder, $SmartAppControl)
    if ($SmartAppControl -eq 1) { return $true }
    return (Test-Path -LiteralPath (Join-Path $Folder 'build\occ\blocked.txt'))
}
$MinRamGb = 4        # (below 8 GB the build runs one compile at a time and the game is told to use less memory)
$LowRamGb = 8
$FirewallRuleName = 'WindowSmash (ssbu.exe)'
$UserAgent = 'OpenSmash-installer'
# Python code that exits 0 when tools\arc.py has a zstd: the zstandard package (any Python), or
# compression.zstd (3.14 and newer). zstandard is asked first: before 3.14, asking for
# compression.zstd raises an error instead of answering no (there is no compression package).
# (No double quotes in it: Windows PowerShell hands them to programs unescaped.)
$ZstdCheck = 'import sys, importlib.util as u; sys.exit(0 if u.find_spec(''zstandard'') or (sys.version_info >= (3, 14) and u.find_spec(''compression.zstd'')) else 1)'
# tomllib is Python 3.11's; on 3.10 the tomli package (paramconfig.py reads mods' config_param.toml with it)
$TomlCheck = 'import sys, importlib.util as u; sys.exit(0 if sys.version_info >= (3, 11) or u.find_spec(''tomli'') else 1)'
# where updates come from: this repository's branch
$RepoOwner = 'OpenSmash-Ultimate'
$RepoName = 'OpenSmash-Ultimate'
# How this installer updates a copy, as a number the launcher reads (LauncherForm.InstallerIsOutdated): one below its
# MinInstallerRevision is replaced by the update's own before it runs. 1 (0.5.10): tests\ is left out of the update.
# 2 (0.6.2): ssbu-recomp\scripts\bootstrap.ps1 left out too (Defender), a file there or in tests\ that cannot be written
# only warns, and a deps\update.lock no running update holds is not waited for.
$InstallerRevision = 2
$UpdateBranch = 'main'
# OpenSmash.exe built from main (.github/workflows/launcher-main.yml), with OpenSmash.exe.sha256 beside it: the
# launcher a copy that follows main takes when it cannot rebuild its own (no .NET SDK). Without it such a copy kept the
# v0.4.1 launcher, which has no account sign-in, while main's game needs a lobby ticket online (#510).
$MainLauncherTag = 'launcher-main'
# Update channel (issue #329): by default a copy follows the newest versioned release (releases/latest); following main
# commit by commit is opt-in, for testers: OPENSMASH_UPDATE_CHANNEL=main or the word main in tools\update_channel.txt.
# With no release published yet, main is followed as before.
function Get-UpdateRef {
    $ch = [string]$env:OPENSMASH_UPDATE_CHANNEL
    if (-not $ch) { $f = Join-Path $Root 'tools\update_channel.txt'; if (Test-Path -LiteralPath $f) { $ch = (Get-Content -LiteralPath $f -Raw).Trim() } }
    if ($ch -eq 'main') { return $UpdateBranch }
    if ($Script:UpdateRef) { return $Script:UpdateRef }   # (asked once a run: the launcher's refresh asks again)
    # (0.6.4) a pre-release's launcher names its release here (OPENSMASH_RELEASE_TAG): that one, not the stable release,
    # which is older. A final version's tag is not taken: RecompLauncher names one too, and its copies update as before.
    if ([string]$env:OPENSMASH_RELEASE_TAG -match '^v\d+\.\d+\.\d+-[0-9A-Za-z.]+$') { $Script:UpdateRef = [string]$env:OPENSMASH_RELEASE_TAG; return $Script:UpdateRef }
    # Main only when there is no release (the API's 404). GitHub not answering (no network, the API's hourly limit) is
    # not main: github.com's releases/latest page is asked instead, and with no answer at all $null, "not known", so a
    # copy of the release is neither updated to main nor compared with it (Discord "Can't update", 2026-11-18).
    $rel = Invoke-Api "$RepoApi/releases/latest"
    if ($rel.Ok -and $rel.Data.tag_name) { $Script:UpdateRef = [string]$rel.Data.tag_name; return $Script:UpdateRef }
    if (-not $rel.Ok -and $rel.NotFound) { $Script:UpdateRef = $UpdateBranch; return $Script:UpdateRef }
    $page = Get-LatestReleaseFromPage
    if ($page.Tag) { $Script:UpdateRef = $page.Tag; return $Script:UpdateRef }
    if ($page.NoRelease) { $Script:UpdateRef = $UpdateBranch; return $Script:UpdateRef }
    $Script:UpdateRefProblem = if ($rel.Ok) { 'its answer names no release' } else { [string]$rel.Error }
    return $null
}
$Script:UpdateRef = $null
$Script:UpdateRefProblem = ''

function Read-ReleaseTagFromUrl {
    <# The tag a github.com/<owner>/<repo>/releases/tag/<tag> address names, or $null. #>
    param([string]$Url)
    if (-not $Url) { return $null }
    $m = [regex]::Match($Url, '/releases/tag/([^/?#]+)')
    if ($m.Success) { $t = [uri]::UnescapeDataString($m.Groups[1].Value).Trim(); if ($t) { return $t } }
    return $null
}

function Get-LatestReleaseFromPage {
    <# github.com's own releases/latest page (outside the API's hourly limit): it redirects to the latest release's tag,
       or to the release list when there is none. @{Tag; NoRelease}; both empty when it did not answer. #>
    $client = $null
    try {
        Add-Type -AssemblyName System.Net.Http
        $client = New-Object System.Net.Http.HttpClient
        $client.Timeout = [TimeSpan]::FromSeconds(30)
        [void]$client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', $UserAgent)
        $req = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::Head), "https://github.com/$RepoOwner/$RepoName/releases/latest"
        $resp = $client.SendAsync($req).GetAwaiter().GetResult()
        if (-not $resp.IsSuccessStatusCode) { return @{ Tag = $null; NoRelease = $false } }
        $final = [string]$resp.RequestMessage.RequestUri.AbsoluteUri
        $tag = Read-ReleaseTagFromUrl $final
        if ($tag) { return @{ Tag = $tag; NoRelease = $false } }
        return @{ Tag = $null; NoRelease = ($final -match "/$RepoOwner/$RepoName/releases/?$") }
    } catch {
        return @{ Tag = $null; NoRelease = $false }
    } finally {
        if ($client) { $client.Dispose() }
    }
}
# Commits only the old WindowSmash repository has (its last two: the README saying it moved, 2026-11-03), each with the
# last commit both repositories share. A WindowSmash copy updated to one of them is that shared commit plus a README, so
# it updates from there; without this GitHub does not know the commit here and the copy never updates (#418).
$ForeignCommits = @{
    '598d05240fc146f7184b3450653e2eec2ee97312' = '8025b483b0443adb5668395eca31f9250e8c8efb'
    '3d5ba9095bf4a2c0d146df31adec0d59b8337bbb' = '8025b483b0443adb5668395eca31f9250e8c8efb'
}
$RepoApi = "https://api.github.com/repos/$RepoOwner/$RepoName"
$SourceVersionFile = 'tools\source_version.txt'   # "<commit> <date>": GitHub's ZIP download fills it in

# ---- pure functions: what the steps decide by (tested in tests/test_installer.py) --------------
function Read-SourceVersion {
    <# The commit a source_version.txt names, in lower case, or $null: a ZIP from GitHub has it filled
       in (git archive's export-subst), a git checkout has the $Format placeholder instead. #>
    param([string]$Text)
    if (-not $Text) { return $null }
    $m = [regex]::Match($Text, '(?<![0-9a-fA-F])([0-9a-fA-F]{40})(?![0-9a-fA-F])')
    if ($m.Success) { return $m.Groups[1].Value.ToLower() }
    return $null
}

function Resolve-ForeignCommit {
    <# The commit to update from: a WindowSmash-only commit ($ForeignCommits) as the shared one it stands for, else itself. #>
    param([string]$Commit)
    if ($Commit -and $ForeignCommits.ContainsKey($Commit.ToLower())) { return $ForeignCommits[$Commit.ToLower()] }
    return $Commit
}

function Read-PublishedSha256 {
    <# The SHA-256 a release's "<hash>  OpenSmash.exe" file names, in lower case, or $null. #>
    param([string]$Text)
    if (-not $Text) { return $null }
    $m = [regex]::Match($Text, '^\s*([0-9a-fA-F]{64})(?![0-9a-fA-F])')
    if ($m.Success) { return $m.Groups[1].Value.ToLower() }
    return $null
}

function Get-UpdateDecision {
    <# What to do, from GitHub's comparison of this copy's commit (the base) with the branch (the head). #>
    param([string]$Status)
    switch ($Status) {
        'identical' { return 'current' }
        'ahead' { return 'update' }       # the branch has commits this copy lacks, and none the other way
        'behind' { return 'newer' }       # this copy has commits the branch lacks
        'diverged' { return 'diverged' }  # both: a copy of another branch
        default { return 'unknown' }
    }
}

function Get-RemovedPaths {
    <# The old version's files that the new one no longer has ('/' separators; names compared without
       case, as Windows does). A path that could reach outside the folder is never returned. #>
    param([string[]]$Old, [string[]]$New)
    $keep = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($p in $New) { [void]$keep.Add($p) }
    $out = @()
    foreach ($p in $Old) {
        if ($keep.Contains($p)) { continue }
        if ($p -match '(^|[/\\])\.\.([/\\]|$)' -or $p -match '^[/\\]' -or $p.Contains(':')) { continue }
        $out += $p
    }
    return , $out
}

function Get-LobbyLine {
    <# The line of an online_server.txt that OpenSmash.exe reads (the first that is not empty or a
       comment): @{Address; Code; Index}, or $null. #>
    param([string[]]$Lines)
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        $t = $Lines[$i].Trim()
        if (-not $t -or $t.StartsWith('#')) { continue }
        $parts = @($t -split '\s+')
        $code = $null
        if ($parts.Count -gt 1) { $code = $parts[1] }
        return @{ Address = $parts[0]; Code = $code; Index = $i }
    }
    return $null
}

function Merge-OnlineServer {
    <# online_server.txt after an update. Unchanged by you: the new version's. You only added a lobby
       code to the address the old version had: the new version's address with your code. Another
       address, or "off": yours, as it is. With no old version to compare against: yours. #>
    param([AllowNull()][string]$Local, [AllowNull()][string]$Old, [string]$New)
    if (-not $Local) { return $New }
    $l = ($Local -replace "`r`n", "`n")
    $n = ($New -replace "`r`n", "`n")
    if ($l.TrimEnd() -eq $n.TrimEnd()) { return $New }
    if (-not $Old) { return $Local }
    $o = ($Old -replace "`r`n", "`n")
    if ($l.TrimEnd() -eq $o.TrimEnd()) { return $New }
    $mine = Get-LobbyLine ($l -split "`n")
    $was = Get-LobbyLine ($o -split "`n")
    $newLines = @($n -split "`n")
    $now = Get-LobbyLine $newLines
    if ($mine -and $was -and $now -and $mine.Address -eq $was.Address -and $mine.Address -ne 'off') {
        if (-not $mine.Code) { return $New }
        $newLines[$now.Index] = "$($now.Address) $($mine.Code)"
        return ($newLines -join "`n")
    }
    return $Local
}

function Get-ConfigPath {
    <# Where the game reads a settings file (runtime/config_folder.h): config\ once the game has made it
       (config\version.ini), else the port's folder; online_server.txt is config\'s only once there
       is one there. (tools\launcher.ps1 has the same.) #>
    param([string]$Root, [string]$Name)
    $inFolder = Join-Path (Join-Path $Root 'config') $Name
    if (-not (Test-Path -LiteralPath (Join-Path (Join-Path $Root 'config') 'version.ini') -PathType Leaf) -or
        ($Name -eq 'online_server.txt' -and -not (Test-Path -LiteralPath $inFolder -PathType Leaf))) {
        return Join-Path $Root $Name
    }
    return $inFolder
}

function Join-CommandLine {
    <# One Windows command line of these arguments (Start-Process takes a string: Windows PowerShell
       does not quote the elements of an array), quoted by CommandLineToArgvW's rules. #>
    param([string[]]$Arguments)
    $quoted = foreach ($a in $Arguments) {
        if ($a -eq '') { '""' }
        elseif ($a -notmatch '[\s"]') { $a }
        else {
            $s = [regex]::Replace($a, '(\\*)"', { param($m) ($m.Groups[1].Value * 2) + '\"' })
            $s = [regex]::Replace($s, '(\\+)$', { param($m) $m.Groups[1].Value * 2 })
            '"' + $s + '"'
        }
    }
    return ($quoted -join ' ')
}

function Get-RestartArguments {
    <# The installer's own arguments again, for starting the updated copy, with -NoUpdate added. #>
    param([System.Collections.IDictionary]$Bound)
    $out = @()
    # (SSBU_RESTART_ARGS_FIX, on unless 0) $Bound.Keys is the VALUE of -Keys when the installer was given -Keys
    # (PowerShell reads a dictionary's entries before its properties): the keys folder became one "-<folder>"
    # argument, "-D:\..." bound to -DryRun, and the updated installer stopped at once - "Cannot convert value
    # System.String to type SwitchParameter" (0F9CE095, 0.5.5's first day). The dictionary's own key list instead.
    $names = if ($env:SSBU_RESTART_ARGS_FIX -eq '0') { $Bound.Keys } else { $Bound.get_Keys() }
    foreach ($k in @($names | Sort-Object)) {
        $v = $Bound[$k]
        if ($v -is [System.Management.Automation.SwitchParameter] -or $v -is [bool]) {
            if ([bool]$v) { $out += "-$k" }
        } else {
            $out += @("-$k", "$v")
        }
    }
    if ($out -notcontains '-NoUpdate') { $out += '-NoUpdate' }
    return , $out
}

function Get-PythonEmbedUrl {
    <# The newest 3.<minor>.x on python.org's listing (its "3.14.8/" links), or the fallback. #>
    param([string]$Listing, [string]$Minor, [string]$Fallback, [string]$Base = $PythonFtp)
    $versions = @()
    foreach ($m in [regex]::Matches($Listing, 'href="(\d+\.\d+\.\d+)/"')) {
        $v = $m.Groups[1].Value
        if ($v.StartsWith($Minor + '.')) { $versions += [version]$v }
    }
    $pick = $Fallback
    if ($versions.Count -gt 0) { $pick = ($versions | Sort-Object -Descending | Select-Object -First 1).ToString() }
    return @{ Version = $pick; Url = "$Base$pick/python-$pick-embed-amd64.zip" }
}

function Select-Sdl3Asset {
    <# The newest release (not a prerelease) with an SDL3-devel-3.x.y-VC.zip, as the GitHub API lists
       them: its version, the zip's URL and the SHA-256 the API gives for it (digest), if any. #>
    param($Releases)
    $best = $null
    foreach ($r in $Releases) {
        if ($r.prerelease -or $r.draft) { continue }
        foreach ($a in $r.assets) {
            $m = [regex]::Match($a.name, '^SDL3-devel-(3\.\d+\.\d+)-VC\.zip$')
            if (-not $m.Success) { continue }
            $v = [version]$m.Groups[1].Value
            if ($null -eq $best -or $v -gt $best.Version) {
                $sha = $null
                if ($a.PSObject.Properties['digest'] -and $a.digest -match '^sha256:([0-9a-fA-F]{64})$') { $sha = $Matches[1].ToLower() }
                $best = @{ Version = $v; Url = $a.browser_download_url; Sha256 = $sha; Name = $a.name }
            }
        }
    }
    return $best
}

function Get-VsBuildToolsArguments {
    <# winget's arguments for the Build Tools with the C++ workload and the Clang component, installed
       passively (a progress window, no questions) and waited for. #>
    param([string]$Id)
    $override = '--passive --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --add Microsoft.VisualStudio.Component.VC.Llvm.Clang --includeRecommended'
    return @('install', '--id', $Id, '--exact', '--source', 'winget', '--accept-package-agreements',
             '--accept-source-agreements', '--disable-interactivity', '--override', $override)
}

function Get-VsModifyArguments {
    <# The Visual Studio installer's arguments to add the C++ workload and Clang to an edition
       already installed (vswhere's installationPath and productId). #>
    param([string]$InstallPath, [string]$ProductId)
    $workload = 'Microsoft.VisualStudio.Workload.NativeDesktop'
    if ($ProductId -match 'BuildTools') { $workload = 'Microsoft.VisualStudio.Workload.VCTools' }
    # (no --wait: only the bootstrapper takes it, the installer's setup.exe does not; Start-Process -Wait waits)
    return @('modify', '--installPath', $InstallPath, '--add', $workload, '--add', 'Microsoft.VisualStudio.Component.VC.Llvm.Clang',
             '--includeRecommended', '--passive', '--norestart')
}

function Get-VsExitMessage {
    <# What a Visual Studio Installer exit code means for the person, or $null when it succeeded
       (Microsoft's list: "Use command-line parameters to install Visual Studio", Error codes). #>
    param([int]$Code)
    switch ($Code) {
        0 { return $null }
        3010 { return $null }   # done; Windows wants a restart before the tools are used
        1641 { return $null }   # done, and a restart was started
        740 { return 'it needs administrator rights, so allow it when Windows asks' }
        1001 { return 'the Visual Studio Installer is already open, so close it first' }
        1003 { return 'Visual Studio is in use, so close it first' }
        8006 { return 'Visual Studio is running, so close it first' }
        1602 { return 'it was cancelled' }
        5004 { return 'it was cancelled' }
        1618 { return 'another installation is running, so wait for it to finish' }
        5007 { return "it was blocked: it needs administrator rights, or this PC doesn't meet its requirements" }
        87 { return 'it did not accept its options' }
        -1073720687 { return "it couldn't connect to the internet" }
        default { return 'it stopped' }
    }
}

function Get-FolderCandidates {
    <# Where the emulators keep keys, firmware and installed games, most likely first. #>
    param([string]$AppData, [string]$UserProfile)
    $keys = @(); $firmware = @(); $game = @()
    foreach ($name in @('yuzu', 'eden', 'sudachi', 'citron', 'suyu')) {   # yuzu and the forks with its layout
        $keys += "$AppData\$name\keys"
        $firmware += "$AppData\$name\nand\system\Contents\registered"
        $game += "$AppData\$name\nand\user\Contents\registered"
        $game += "$AppData\$name\sdmc\Nintendo\Contents\registered"
    }
    $keys += "$AppData\Ryujinx\system"
    $firmware += "$AppData\Ryujinx\bis\system\Contents\registered"
    $game += "$AppData\Ryujinx\bis\user\Contents\registered"
    $game += "$AppData\Ryujinx\sdcard\Nintendo\Contents\registered"
    $keys += "$UserProfile\.switch"
    return @{ Keys = $keys; Firmware = $firmware; Game = $game }
}

function Resolve-FirstExisting {
    <# The first of the paths for which the test says yes, or $null. #>
    param([string[]]$Paths, [scriptblock]$Exists)
    foreach ($p in $Paths) {
        if (& $Exists $p) { return $p }
    }
    return $null
}

function Test-Avx2ByName {
    <# Whether a processor has AVX2, from its name, when Windows cannot be asked (before 20H1):
       $true, $false, or $null when the name does not say. #>
    param([string]$Name)
    if ($Name -match 'Ryzen|EPYC|Threadripper') { return $true }
    if ($Name -match 'Core\(TM\)\s+Ultra|Core\s+Ultra') { return $true }
    $m = [regex]::Match($Name, 'Core\(TM\)\s+i[3579]-(\d{4,5})')
    if ($m.Success) { return ([int]$m.Groups[1].Value -ge 4000) }   # 4th generation (Haswell) and newer
    $m = [regex]::Match($Name, '\bi[3579]-(\d{4,5})')
    if ($m.Success) { return ([int]$m.Groups[1].Value -ge 4000) }
    if ($Name -match 'Core\(TM\)2|Core\(TM\)\s+i[3579]\s+\d{3}\b|Phenom|Athlon\s+(64|II|X[24])\b|Atom|A[468]-\d{4}|A10-\d{4}') { return $false }
    return $null
}

function Test-Sse42ByName {
    <# Whether a processor has SSE4.2 (x86-64-v2, what the game needs at the least), from its name, when
       Windows cannot be asked (before 20H1): $false for the families known to lack it, else $null. Each
       pattern is a family no later processor shares a name with (a wrong $false stops the installer):
         Intel  Core 2, and the Pentium Dual-Core, Pentium Dual, Pentium 4 and D of its time; its Celerons
                (E1xxx, E3xxx, T1xxx, T3xxx, and 2xx to 6xx and 9xx: not 8xx, Sandy Bridge's, nor 7xx,
                where Penryn's and Sandy Bridge's meet) and Xeons (3000 to 3300, 5100 to 5400: not 5500
                and up, Nehalem's); the Atoms before Silvermont (N, D and Z with three digits or 2 and
                three, 230, 330)
         AMD    Phenom; Athlon 64 and II, and the other K8 and K10 Athlons (X2 Dual Core, Dual Core,
                LE-1xxx, 7x50 Dual-Core); Turion; the K8 and K10 Semprons (NNNN+, LE-1xxx, 1xx, X2 1xx:
                not Jaguar's, four digits and APU); Bobcat (C-xx, E-xxx, E1-1xxx, E2-1xxx); Llano
                (A4, A6 and A8-3xxx, E2-3200: not Jaguar's E2-3000 and E1-2xxx)
       (-match: not case-sensitive.) #>
    param([string]$Name)
    $families = @(
        'Core\(TM\)2', 'Pentium\(R\)\s+(Dual(-Core)?|4|D)\s+CPU\b',
        'Celeron\(R\)\s+(Dual-Core\s+|M\s+)?CPU\s+([ET][13]\d{3}|[2-69]\d{2})\b', 'Xeon\(R\)\s+CPU\s+[EXL]?(3[0-3]|5[1-4])\d{2}\b',
        'Atom\(TM\)\s+CPU\s+([NDZ]2?\d{3}|[23]30)\b',
        'Phenom', 'Athlon(\(tm\))?\s+(64|II)\b',
        'Athlon\(tm\)\s+((X2\s+)?Dual[-\s]Core\s+(Processor|QL-)|Processor\s+LE-1\d{3}\b|7[4-8]50\s+Dual-Core)',
        'Turion', 'Sempron\(tm\)\s+(Processor\s+(LE-1\d{3}\b|\d{4}\+)|X2\s+1\d{2}\b|1\d{2}\s+Processor)',
        '\bAMD\s+[CE]-\d{2,3}\b', '\bE[12]-1\d{3}\b', '\bA[468]-3\d{3}', '\bE2-3200\b')
    foreach ($family in $families) {
        if ($Name -match $family) { return $false }
    }
    return $null
}

function Get-BuildIsa {
    <# What a build folder (build\) says it was built for (tools\isa.py): @{ Target; Told }, Told when
       SSBU_ISA chose it, which the build keeps (isa.txt: the target, then 'told' or 'chosen'). Without an
       isa.txt, a folder an older version linked ssbu.exe in is avx2's, chosen (every older version built
       for avx2; isa.py keeps it when the processor cannot be asked); else $null. #>
    param([string]$Folder)
    $file = Join-Path $Folder 'isa.txt'
    if (Test-Path -LiteralPath $file -PathType Leaf) {
        $lines = @(Get-Content -LiteralPath $file -ErrorAction SilentlyContinue)
        if ($lines.Count -ge 1 -and @('avx2', 'x86-64-v2') -ccontains ([string]$lines[0]).Trim()) {
            return @{ Target = ([string]$lines[0]).Trim(); Told = ($lines.Count -ge 2 -and [string]$lines[1] -ceq 'told') }
        }
    }
    if (Test-Path -LiteralPath (Join-Path $Folder 'ssbu.exe') -PathType Leaf) { return @{ Target = 'avx2'; Told = $false } }
    return $null
}

function Test-CpuFeature {
    <# Windows' IsProcessorFeaturePresent(feature): $true, $false, or $null when it cannot be asked.
       The call is declared with Reflection.Emit, not Add-Type -MemberDefinition: Add-Type runs the
       .NET Framework C# compiler (csc.exe), which fails on some PCs ("Unable to find messages file
       'cscui.dll'", e.g. while a .NET update waits for a restart). #>
    param([int]$Feature)
    try {
        if (-not $Script:Kernel32) {
            $name = New-Object Reflection.AssemblyName 'OpenSmashSetup.Native'
            $assembly = [AppDomain]::CurrentDomain.DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run)
            $type = $assembly.DefineDynamicModule('OpenSmashSetup.Native').DefineType('OpenSmashSetup.Kernel32', 'Public, Class')
            $method = $type.DefinePInvokeMethod('IsProcessorFeaturePresent', 'kernel32.dll',
                [Reflection.MethodAttributes]'Public, Static, PinvokeImpl', [Reflection.CallingConventions]::Standard,
                [bool], [Type[]]@([int]), [Runtime.InteropServices.CallingConvention]::Winapi, [Runtime.InteropServices.CharSet]::Auto)
            $method.SetImplementationFlags($method.GetMethodImplementationFlags() -bor [Reflection.MethodImplAttributes]::PreserveSig)
            $Script:Kernel32 = $type.CreateType()
        }
        return [bool]$Script:Kernel32::IsProcessorFeaturePresent($Feature)
    } catch {
        return $null
    }
}

function Get-PcFacts {
    <# What step 2 asks of this PC: Caption, Version, Build, Is64, Cpu, RamBytes. From WMI; each one WMI does not answer
       (its service stopped, its store damaged: setup ended there with an error of WMI's) from the registry and .NET. #>
    $os = try { Get-CimInstance Win32_OperatingSystem -ErrorAction Stop | Select-Object -First 1 } catch { $null }
    $cpu = try { Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1 } catch { $null }
    $pc = try { Get-CimInstance Win32_ComputerSystem -ErrorAction Stop | Select-Object -First 1 } catch { $null }
    $facts = @{ Caption = 'Windows'; Version = [Environment]::OSVersion.Version.ToString(3); Is64 = [Environment]::Is64BitOperatingSystem; Cpu = ''; RamBytes = [uint64]0 }
    if ($os -and $os.Version) {
        $facts.Caption = $os.Caption
        $facts.Version = $os.Version
        $facts.Is64 = $os.OSArchitecture -match '64'
    }
    $facts.Build = ([version]$facts.Version).Build
    if ($cpu -and $cpu.Name) { $facts.Cpu = $cpu.Name }
    else { try { $facts.Cpu = [string](Get-ItemProperty 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -ErrorAction Stop).ProcessorNameString } catch { } }
    $facts.Cpu = ($facts.Cpu -replace '\s+', ' ').Trim()
    if (-not $facts.Cpu) { $facts.Cpu = 'unknown processor' }
    if ($pc -and $pc.TotalPhysicalMemory) { $facts.RamBytes = [uint64]$pc.TotalPhysicalMemory }
    else { try { Add-Type -AssemblyName Microsoft.VisualBasic; $facts.RamBytes = (New-Object Microsoft.VisualBasic.Devices.ComputerInfo).TotalPhysicalMemory } catch { } }
    return $facts
}

function Get-FirewallRuleCommand {
    <# The PowerShell that adds the inbound allow rule for the game (run with administrator rights). #>
    param([string]$Exe, [string]$Name)
    return "New-NetFirewallRule -DisplayName '$Name' -Direction Inbound -Program '$Exe' -Action Allow -Profile Any | Out-Null"
}

function Test-PythonVersionText {
    <# Whether "3.14.6"-like text names a Python OpenSmash can use (3.10 or newer, 3.x). #>
    param([string]$Text)
    $m = [regex]::Match($Text, '(\d+)\.(\d+)')
    if (-not $m.Success) { return $false }
    $v = [version]("{0}.{1}" -f $m.Groups[1].Value, $m.Groups[2].Value)
    return ($v -ge [version]'3.10' -and $v.Major -eq 3)
}

function Get-DiskNeedGb {
    <# How much free space the build still needs: the full amount, less what dump\ and build\ hold already. #>
    param([double]$NeedGb, [double]$AlreadyGb)
    return [math]::Max(0, $NeedGb - $AlreadyGb)
}

function Get-NszGameGb {
    <# The space the plain copy of a compressed game (.nsz) takes: the game's data is read from that copy, so it stays. An
       .nsz of more than 6 GB holds the game itself; an update's (3.7 GB) or a DLC's copy is given back before the build. #>
    param([string]$Folder, [double]$Over = 6GB)
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder)) { return 0.0 }
    $sum = 0.0
    foreach ($f in @(Get-ChildItem -LiteralPath $Folder -Filter '*.nsz' -Recurse -Depth 2 -File -ErrorAction SilentlyContinue)) {
        if ($f.Extension -eq '.nsz' -and $f.Length -gt $Over) { $sum += $f.Length * 1.25 / 1GB }
    }
    return $sum
}

function Get-UpdateDiskNeedGb {
    <# (-BuildAfterUpdate) The free space the build after an update needs. With the game set up already (dump\exefs,
       dump\modules\romfs.cfg and the DLC step: nothing of the game's data is written again) that is the build folder
       grown back to a full build's size at most ($BuildGb: the objects, and the generated C again where Save disk
       space removed it), never more than the setup's own figure. 0.5.7 asked the setup's 60 GB (45 with the data in
       place) less dump\ and build\, so a trimmed build or data read in place were asked for 20-40 GB they never use. #>
    param([double]$SetupNeedGb, [double]$DumpGb, [double]$BuildFolderGb, [bool]$Prepared, [double]$BuildGb = 35, [double]$LeastGb = 0)
    $setup = Get-DiskNeedGb $SetupNeedGb ($DumpGb + $BuildFolderGb)
    if (-not $Prepared) { return [math]::Max($LeastGb, $setup) }
    return [math]::Max($LeastGb, [math]::Min($setup, (Get-DiskNeedGb $BuildGb $BuildFolderGb)))
}

function Get-LeastDiskGb {
    <# (0.6.4) With the data read in place: the free space asked for however much of the setup is there already. dump\ and build\
       are counted by their files' sizes, more than what stored-compressed ones take, and what is there does not say what is
       still to be written: a setup stopped before the link has the library (0.9 GB) and the shaders before it; an update
       writes the objects and the library again. $Slow: the C for the slower compiler too. 0 for a finished setup run again. #>
    param([bool]$Update, [bool]$Built, [bool]$Slow)
    if ($Update) { if ($Slow) { return 6.5 } else { return 3.5 } }
    if ($Built) { return 0 }
    if ($Slow) { return 6.5 } else { return 3 }
}

function Get-FullDiskAdvice {
    <# After a step that failed: what to say when the drive of $Path is as good as full ($FreeGb: its free space), else ''. #>
    param([string]$Path, $FreeGb = $null)
    if ($null -eq $FreeGb) { try { $FreeGb = (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($Path))).AvailableFreeSpace / 1GB } catch { return '' } }
    if ($FreeGb -ge 1) { return '' }
    return ("The disk is full: only {0:N1} GB are free on {1}. Free at least {2:N0} GB more there, then run OpenSmash.exe again: it carries on where it stopped, nothing is lost." -f $FreeGb, [IO.Path]::GetPathRoot($Path), (3 - $FreeGb))
}

function Get-UpdateDiskVerdict {
    <# (0.6.2, U5: 22 updates stopped at 1-6 GB short of the 17-26 GB asked) What the build after an update does with
       $FreeGb free and $NeedGb asked: 'ok'; 'warn' when it is short by a small margin only (the figure is an upper
       bound: a full build's size less the build folder, while most of the objects already there are only replaced) -
       at most 6 GB or a third of the need, and never with less than 4 GB free; else 'stop'. #>
    param([double]$FreeGb, [double]$NeedGb)
    if ($FreeGb -ge $NeedGb) { return 'ok' }
    $margin = [math]::Min([double]6, $NeedGb / 3)   # (a double: Min(int, int) would round the third)
    if ($FreeGb -ge 4 -and $FreeGb + $margin -ge $NeedGb) { return 'warn' }
    return 'stop'
}

function Get-FileSearch {
    <# Windows' FindFirstFileExW, FindNextFileW and FindClose as a type (Reflection.Emit, as in Test-CpuFeature), or $null
       when they cannot be declared (Get-FolderBytes then goes through .NET). #>
    if ($null -eq $Script:FileSearch) {
        try {
            $name = New-Object Reflection.AssemblyName 'OpenSmashSetup.Files'
            $assembly = [AppDomain]::CurrentDomain.DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run)
            $type = $assembly.DefineDynamicModule('OpenSmashSetup.Files').DefineType('OpenSmashSetup.FileSearch', 'Public, Class')
            foreach ($call in @(@('FindFirstFileExW', [IntPtr], [Type[]]@([string], [int], [byte[]], [int], [IntPtr], [int])),
                                @('FindNextFileW', [bool], [Type[]]@([IntPtr], [byte[]])),
                                @('FindClose', [bool], [Type[]]@([IntPtr])))) {
                $method = $type.DefinePInvokeMethod($call[0], 'kernel32.dll',
                    [Reflection.MethodAttributes]'Public, Static, PinvokeImpl', [Reflection.CallingConventions]::Standard,
                    $call[1], $call[2], [Runtime.InteropServices.CallingConvention]::Winapi, [Runtime.InteropServices.CharSet]::Unicode)
                $method.SetImplementationFlags($method.GetMethodImplementationFlags() -bor [Reflection.MethodImplAttributes]::PreserveSig)
            }
            $Script:FileSearch = $type.CreateType()
        } catch { $Script:FileSearch = $false }
    }
    if ($Script:FileSearch) { return $Script:FileSearch }
    return $null
}

function Get-FolderBytes {
    <# (0.6.3) Bytes of every file under a folder. A plain loop, not Measure-Object: on some Windows builds (seen on
       10.0.26300) "Measure-Object Length -Sum" gave back an object without Sum, and Set-StrictMode made that stop the setup
       at "Check this PC" ("The property 'Sum' cannot be found"). A file whose size can't be read counts as 0. #>
    param([string]$Path)
    # (folder by folder, not Get-ChildItem -Recurse: with the 130,000 prepared shaders that took half a minute of every
    # update, and 1.5 GB of memory. Links to other folders are not followed. Each folder is read once, without the files'
    # short 8.3 names: one player folder took 200 s to give those, twice, at every update; tools\bigdir.py.)
    $sum = 0.0
    $files = Get-FileSearch
    if ($files) {
        $left = New-Object System.Collections.Generic.Stack[string]
        $left.Push($Path)
        $data = New-Object byte[] 592   # (WIN32_FIND_DATAW: attributes at 0, size at 28 (high) and 32 (low), name at 44)
        while ($left.Count -gt 0) {
            $d = $left.Pop()
            $h = $files::FindFirstFileExW((Join-Path $d '*'), 1, $data, 0, [IntPtr]::Zero, 2)   # (FindExInfoBasic, large fetch)
            if ($h -eq [IntPtr](-1)) { continue }   # (a folder that can't be read, or went meanwhile)
            try {
                do {
                    if (-not ($data[0] -band 0x10)) {
                        $sum += [BitConverter]::ToUInt32($data, 32)
                        if ($data[28]) { $sum += [BitConverter]::ToUInt32($data, 28) * 4294967296.0 }
                    } elseif (-not ($data[1] -band 0x04)) {   # (a folder, and no link)
                        $name = [Text.Encoding]::Unicode.GetString($data, 44, 520)
                        $name = $name.Substring(0, $name.IndexOf([char]0))
                        if ($name -ne '.' -and $name -ne '..') { $left.Push((Join-Path $d $name)) }
                    }
                } while ($files::FindNextFileW($h, $data))
            } finally { [void]$files::FindClose($h) }
        }
        return $sum
    }
    $left = New-Object System.Collections.Generic.Stack[System.IO.DirectoryInfo]
    $left.Push((New-Object System.IO.DirectoryInfo $Path))
    while ($left.Count -gt 0) {
        $d = $left.Pop()
        try {
            foreach ($f in $d.EnumerateFileSystemInfos()) {
                if ($f -is [System.IO.FileInfo]) { try { $sum += $f.Length } catch { } }
                elseif (-not ($f.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { $left.Push($f) }
            }
        } catch { }   # (a folder that can't be read, or went meanwhile)
    }
    return $sum
}

function Remove-UpdateLeftovers {
    <# (0.6.2) Disk an earlier update left that nothing uses: build\ssbu.exe.old* and build\ssbu_game.dll.old* (renamed
       while in use: Unlock-GameBuild) and deps\update-<n> (Get-UpdateWorkFolder). GB given back. #>
    param([string]$Dir)
    $freed = 0.0
    $items = @()
    $build = Join-Path $Dir 'build'
    if (Test-Path -LiteralPath $build) { $items += @(Get-ChildItem -LiteralPath $build -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(ssbu\.exe|ssbu_game\.dll)\.old\d*$' }) }
    $deps = Join-Path $Dir 'deps'
    if (Test-Path -LiteralPath $deps) { $items += @(Get-ChildItem -LiteralPath $deps -Directory -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^update-\d+$' }) }
    foreach ($i in $items) {
        $size = if ($i.PSIsContainer) { (Get-FolderBytes $i.FullName) } else { [double]$i.Length }
        try { Remove-Item -LiteralPath $i.FullName -Recurse -Force -ErrorAction Stop; $freed += $size / 1GB } catch { }
    }
    return $freed
}

function Get-SmartAppControlState {
    <# (0.6.2, U1) Smart App Control: HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy VerifiedAndReputablePolicyState,
       0 off, 1 on (blocks programs it does not know: the game, and the build's compiler - WinError 4551), 2 evaluation
       (watches, blocks nothing yet). $null when not there (Windows 10, or not readable). #>
    try {
        $v = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -Name 'VerifiedAndReputablePolicyState' -ErrorAction Stop).VerifiedAndReputablePolicyState
        return [int]$v
    } catch { return $null }
}

$SmartAppControlAdvice = 'Smart App Control is on: Windows blocks programs it does not know, and the game (and sometimes the compiler of its build) is one of them - the build or the game then stops with "An Application Control policy has blocked this file" (error 4551, exit code 0xC0E90002). It has no exception for one program: turn it off in Windows Security > App & browser control > Smart App Control settings > Off, then run this again.'

function Get-RunningGame {
    <# (0.6.2, U4) The ssbu.exe processes started from this build folder. #>
    param([string]$BuildDir)
    $exe = [IO.Path]::GetFullPath((Join-Path $BuildDir 'ssbu.exe'))
    return @(Get-Process -Name 'ssbu' -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq $exe) } catch { $false } })
}

function Test-FileLocked {
    <# Whether a file that exists cannot be opened for writing (in use, or read-only). #>
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    try { $f = [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None'); $f.Dispose(); return $false } catch { return $true }
}

function Unlock-GameBuild {
    <# (0.6.2, U4: "lld-link: failed to write output 'build\ssbu.exe': permission denied", the same on ssbu_game.dll,
       5 PCs) Before the build after an update links: the game of this folder, if open, is asked to close (as its own
       window's close: it saves) and waited for; build\ssbu.exe and build\ssbu_game.dll, if still in use (an antivirus,
       a game closing), are renamed to .old - Windows lets a file in use be renamed - so the link writes new ones. The
       .old files go at the next update (Remove-UpdateLeftovers). #>
    param([string]$BuildDir = (Join-Path $Root 'build'), [int]$WaitSeconds = 20)
    if (-not (Test-Path -LiteralPath $BuildDir)) { return }
    $running = @(Get-RunningGame $BuildDir)
    if ($running.Count) {
        Write-Warn 'the game is open: it is asked to close before it is rebuilt'
        foreach ($p in $running) { try { [void]$p.CloseMainWindow() } catch { } }
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        while ((Get-Date) -lt $deadline -and @(Get-RunningGame $BuildDir).Count) { Start-Sleep -Milliseconds 500 }
        if (@(Get-RunningGame $BuildDir).Count) {
            throw 'The game (build\ssbu.exe) is still open, and it cannot be rebuilt while it runs. Close it - or end ssbu.exe in Task Manager - then press Update again.'
        }
    }
    foreach ($name in @('ssbu.exe', 'ssbu_game.dll')) {
        $f = Join-Path $BuildDir $name
        if (-not (Test-FileLocked $f)) { continue }
        $done = $false
        for ($n = 0; $n -lt 10 -and -not $done; $n++) {
            $old = if ($n) { "$f.old$n" } else { "$f.old" }
            if (Test-Path -LiteralPath $old) { try { Remove-Item -LiteralPath $old -Force -ErrorAction Stop } catch { continue } }
            try { [IO.File]::Move($f, $old); $done = $true } catch { }
            if ($done) { Write-Warn "build\$name was in use (an antivirus, or the game still closing): renamed to $(Split-Path -Leaf $old), the build writes a new one" }
        }
        if (-not $done) { throw "build\$name is in use by another program and cannot be replaced. Close the game, wait a minute (an antivirus may be scanning it), then press Update again." }
    }
}

function Test-GamePrepared {
    <# The game files are set up in this folder (what build_game.py prepared() checks, by the files only): its build after
       an update writes nothing of the game's data again. #>
    param([string]$Dir)
    $dump = Join-Path $Dir 'dump'
    foreach ($f in @('exefs\main', 'exefs\main.npdm', 'exefs\rtld', 'exefs\sdk', 'exefs\subsdk0', 'modules\romfs.cfg')) {
        if (-not (Test-Path -LiteralPath (Join-Path $dump $f) -PathType Leaf)) { return $false }
    }
    return ((Test-Path -LiteralPath (Join-Path $dump 'modules\aoc.cfg')) -or (Test-Path -LiteralPath (Join-Path $dump 'modules\aoc.none')))
}

# ---- helpers ---------------------------------------------------------------------------------------
function Write-Step { param([string]$Text) Write-Host ''; Write-Host $Text -ForegroundColor Cyan }
function Write-Info { param([string]$Text) Write-Host "  $Text" }
function Write-Warn { param([string]$Text) Write-Host "  $Text" -ForegroundColor Yellow }
function Write-Would { param([string]$Text) Write-Host "  (dry run) would $Text" -ForegroundColor DarkGray }

# One download's patience: a line every so many seconds, given up for a new connection when no byte came for so long, and
# how often it is tried (rc.4: two setups stopped by hand after minutes of a window that said nothing)
$DownloadSaySeconds = 5
$DownloadStallSeconds = 60
$DownloadTries = 3
$DownloadPauseSeconds = 3
# The launcher's: the game does not need it, so a setup never waits long for it (two tries, five minutes in all)
$LauncherTries = 2
$LauncherSeconds = 300

function Receive-Url {
    <# One try of a download into $File: says every few seconds how far it is, or that nothing comes; throws when no byte
       came for $DownloadStallSeconds, the file ended early or it is not whole after $Seconds (0: no such limit). #>
    param([string]$Url, [string]$File, [string]$What, [double]$Seconds = 0)
    Add-Type -AssemblyName System.Net.Http
    $client = New-Object System.Net.Http.HttpClient
    $stop = New-Object System.Threading.CancellationTokenSource
    $resp = $null; $from = $null; $to = $null; $whole = $false
    try {
        $client.Timeout = [System.Threading.Timeout]::InfiniteTimeSpan   # (the wait below decides)
        [void]$client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', $UserAgent)
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $got = [long]0; $total = [long]0; $last = 0.0; $said = 0.0; $saidGot = [long]0
        $buffer = New-Object byte[] (1MB)
        $task = $client.GetAsync($Url, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead, $stop.Token)
        while ($true) {
            $here = $task.IsCompleted -or ([IAsyncResult]$task).AsyncWaitHandle.WaitOne(250)
            $now = $clock.Elapsed.TotalSeconds
            if ($now - $said -ge $DownloadSaySeconds) {
                $size = if ($total) { '{0:N1} of {1:N1} MB' -f ($got / 1MB), ($total / 1MB) } else { '{0:N1} MB so far' -f ($got / 1MB) }
                if ($got -gt $saidGot) { Write-Info ('{0}: {1}, {2:N0} KB/s' -f $What, $size, (($got - $saidGot) / 1KB / ($now - $said))) }
                else { Write-Info ('{0}: {1}, nothing new for {2:N0} s' -f $What, $size, ($now - $last)) }
                $said = $now; $saidGot = $got
            }
            if ($Seconds -gt 0 -and $now -ge $Seconds) {
                $e = New-Object System.Exception ('not whole in the time it is given, at {0:N1} MB' -f ($got / 1MB))
                $e.Data['Final'] = $true
                throw $e
            }
            if (-not $here) {
                if ($now - $last -ge $DownloadStallSeconds) { throw "nothing came for $DownloadStallSeconds s" }
                continue
            }
            $answer = $task.GetAwaiter().GetResult()
            $last = $now
            if (-not $resp) {
                $resp = $answer
                if (-not $resp.IsSuccessStatusCode) {
                    $code = [int]$resp.StatusCode
                    $e = New-Object System.Exception "the server answered HTTP $code"
                    if ($code -lt 500 -and $code -ne 408 -and $code -ne 429) { $e.Data['Final'] = $true }   # (asking again changes nothing)
                    throw $e
                }
                if ($resp.Content.Headers.ContentLength) { $total = [long]$resp.Content.Headers.ContentLength }
                $from = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                # (.NET takes the path as it is: a folder with [ ] in its name is no pattern here, #757)
                $to = [IO.File]::Open($File, 'Create', 'Write', 'Read')
            } else {
                if ($answer -eq 0) { break }
                $to.Write($buffer, 0, $answer)
                $got += $answer
            }
            $task = $from.ReadAsync($buffer, 0, $buffer.Length)
        }
        if ($total -and $got -ne $total) { throw ('the connection ended early, at {0:N1} of {1:N1} MB' -f ($got / 1MB), ($total / 1MB)) }
        $whole = $true
    } finally {
        if ($to) { $to.Dispose() }
        if (-not $whole) { $stop.Cancel() }   # (a connection that stands still is cut, not waited for)
        if ($resp) { $resp.Dispose() }
        $client.Dispose()
        $stop.Dispose()
    }
}

function Invoke-Download {
    param([string]$Url, [string]$Dest, [string]$What, [int]$Tries = $DownloadTries, [double]$Seconds = 0)   # ($Seconds: for all the tries together; 0: no limit)
    $began = [Diagnostics.Stopwatch]::StartNew()
    Write-Info "downloading $What"
    Write-Info "  from $Url"
    $dir = Split-Path -Parent $Dest
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    $partial = "$Dest.partial"
    for ($try = 1; ; $try++) {
        $left = if ($Seconds -gt 0) { [Math]::Max(1, $Seconds - $began.Elapsed.TotalSeconds) } else { 0 }
        try { Receive-Url $Url $partial $What $left; break }
        catch {
            $e = $_.Exception
            while ($e.InnerException) { $e = $e.InnerException }
            if ($e.Data['Final'] -or $try -ge $Tries) {
                $times = if ($try -gt 1) { " after $try tries" } else { '' }
                throw "$What could not be downloaded$($times): $($e.Message). Check the internet connection (a VPN, a firewall or an antivirus can hold it too), then start this again. ($Url)"
            }
            Write-Warn "$($What): $($e.Message); trying again over a new connection ($($try + 1) of $Tries)"
            Start-Sleep -Seconds $DownloadPauseSeconds
        }
    }
    Move-Patiently $partial $Dest $What   # (S6: an antivirus reading it)
    Write-Info ("  {0:N1} MB" -f ((Get-Item -LiteralPath $Dest).Length / 1MB))
}

function Move-Patiently {
    <# (0.6.4) What was just downloaded or unpacked, moved to its place. While another program has one of its files open - an
       antivirus reading what is new - Windows refuses that: tried again for half a minute (tools\patient.py does the same). #>
    param([string]$From, [string]$To, [string]$What)
    try { Invoke-WithRetry { Move-Item -LiteralPath $From -Destination $To -Force -ErrorAction Stop } -File $From }
    catch {
        throw ("$What is there, but Windows refused to put it in its place for $HeldSeconds s: $($_.Exception.Message) Another program holds it, most " +
               "often an antivirus that reads what is new. Wait until it is done, or leave the OpenSmash folder out of its checks, then start this again.")
    }
}

function Expand-Zip {
    <# Expand-Archive, unpacking into a folder that is not there yet, about ten times faster: Windows
       PowerShell 5.1's took 12.6 s for OpenSmash's ZIP (1,541 files), this 1.1 s. #>
    param([string]$Zip, [string]$Dest)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($Zip, $Dest)
}

function Test-OptionalUpdatePath {
    <# (0.6.2) Whether a path of the sources (tests/x.cs) is under one of $Optional's folders: files no player's copy runs
       (the build, the launcher and this update read none of them), so one an antivirus blocks only warns. #>
    param([string]$Rel, [string[]]$Optional)
    $r = $Rel.Replace('\', '/')
    return [bool]@($Optional | Where-Object { $_ -and $r.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count
}

function Expand-ZipShort {
    <# (S5, 0.5.7: "could not find a part of the path ...\deps\update\extract\OpenSmash-Ultimate-<40 hex>\third_party\
       vulkan-headers\...", past Windows' 260 characters) GitHub's ZIP of a commit, unpacked with its one top folder
       (OpenSmash-Ultimate-<sha>, 59 characters) named $Top instead: its files are then only a few characters longer than
       where they go in this folder. Returns the unpacked folder. $Skip: folders of the ZIP ('tests/') not unpacked. #>
    param([string]$Zip, [string]$Dest, [string]$Top = 's', [string[]]$Skip = @(), [string[]]$Optional = @())
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $out = Join-Path $Dest $Top
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $full = [IO.Path]::GetFullPath($out).TrimEnd('\') + '\'
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        foreach ($e in $archive.Entries) {
            $name = $e.FullName.Replace('\', '/')
            $cut = $name.IndexOf('/')
            if ($cut -lt 0) { continue }   # (the top folder itself, or a file beside it: GitHub's ZIP has none)
            $rel = $name.Substring($cut + 1)
            if (-not $rel) { continue }
            if (@($Skip | Where-Object { $rel.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count) { continue }
            $to = [IO.Path]::GetFullPath((Join-Path $out $rel.Replace('/', '\')))
            if (-not $to.StartsWith($full, [StringComparison]::OrdinalIgnoreCase)) { throw "The downloaded ZIP names a file outside its folder ($name)." }
            if ($rel.EndsWith('/')) { New-Item -ItemType Directory -Path $to -Force | Out-Null; continue }
            $dir = Split-Path -Parent $to
            if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            try { [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $to, $true) }
            catch {
                # (0.6.2, U2: "ExtractToFile ... the file contains a virus" - Defender on ssbu-recomp\scripts\bootstrap.ps1:
                # a file no player's copy runs is left out with a warning instead of stopping the update)
                if (-not (Test-OptionalUpdatePath $rel $Optional)) { throw }
                Write-Warn "$rel was not unpacked ($($_.Exception.Message)): nothing the game or the launcher runs needs it"
            }
        }
    } finally {
        $archive.Dispose()
    }
    return $out
}

function Invoke-WithRetry {
    <# (S6, 0.5.7: tools\source_version.txt, a .zip.partial or a source file "in use" during the update - an antivirus
       reading it, most often) The one way here to delete, move or write what another program may have open: the action is tried
       again after 0.25 s, then after twice as long each time up to 4 s, for $Seconds in all, while Windows refuses it because of
       that (Test-HeldFile). $File: named with the program that has it, where Windows tells. Any other failure: $Tries times,
       $PauseMs apart, and the last one is thrown. (0.6.4: runtime/recomp.h, held by another program, stopped an update after 2 s.) #>
    param([scriptblock]$Action, [int]$Tries = 3, [int]$PauseMs = 1000, [double]$Seconds = $HeldSeconds, [string]$File = '')
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $pause = 0.25
    for ($i = 1; ; ) {
        try { return (& $Action) }
        catch {
            if (Test-HeldFile $_.Exception) {
                $left = $Seconds - $watch.Elapsed.TotalSeconds
                if ($left -le 0) {
                    $who = @(if ($File) { Get-FileHolders $File | Where-Object { $_ } | Sort-Object -Unique })
                    if (-not $who) { throw }
                    throw "$($_.Exception.Message.Trim()) It is open in: $($who -join ', ')."
                }
                Start-Sleep -Milliseconds ([int](1000 * [Math]::Min($pause, [Math]::Max($left, 0.05))))
                $pause = [Math]::Min(2 * $pause, 4)
            } else {
                if (++$i -gt $Tries) { throw }
                Start-Sleep -Milliseconds $PauseMs
            }
        }
    }
}

function Test-HeldFile {
    <# Whether an error is Windows' refusal of a file another program has: access denied (5), in use (32), a part of it locked (33),
       mapped into another program's memory (1224). A full disk, a bad path and all the rest are not: nothing to wait for there. #>
    param($Exception)
    for ($e = $Exception; $e; $e = $e.InnerException) {
        if ($e -is [UnauthorizedAccessException]) { return $true }
        if (($e.HResult -band 0xFFFF0000) -eq 0x80070000 -and ($e.HResult -band 0xFFFF) -in 5, 32, 33, 1224) { return $true }
    }
    return $false
}

function Get-FileHolders {
    <# The names of the programs that have the file open, by Windows' Restart Manager, which needs no rights; nothing when it does not
       know (an antivirus works below it). Declared as in Test-CpuFeature, and for its reason. #>
    param([string]$File)
    try {
        if (-not $Script:RestartManager) {
            $assembly = [AppDomain]::CurrentDomain.DefineDynamicAssembly((New-Object Reflection.AssemblyName 'OpenSmashSetup.Rm'), [Reflection.Emit.AssemblyBuilderAccess]::Run)
            $type = $assembly.DefineDynamicModule('OpenSmashSetup.Rm').DefineType('OpenSmashSetup.RestartManager', 'Public, Class')
            $out = [uint32].MakeByRefType()
            foreach ($call in @(@('RmStartSession', @($out, [int], [Text.StringBuilder])), @('RmEndSession', @([uint32])),
                    @('RmRegisterResources', @([uint32], [uint32], [string[]], [uint32], [IntPtr], [uint32], [IntPtr])),
                    @('RmGetList', @([uint32], $out, $out, [byte[]], $out)))) {
                $method = $type.DefinePInvokeMethod($call[0], 'rstrtmgr.dll', [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
                    [Reflection.CallingConventions]::Standard, [int], [Type[]]$call[1], [Runtime.InteropServices.CallingConvention]::Winapi, [Runtime.InteropServices.CharSet]::Unicode)
                $method.SetImplementationFlags($method.GetMethodImplementationFlags() -bor [Reflection.MethodImplAttributes]::PreserveSig)
            }
            $Script:RestartManager = $type.CreateType()
        }
        $rm = $Script:RestartManager
        [uint32]$session = 0
        if ($rm::RmStartSession([ref]$session, 0, (New-Object Text.StringBuilder 33)) -ne 0) { return }
        try {
            if ($rm::RmRegisterResources($session, 1, [string[]]@($File), 0, [IntPtr]::Zero, 0, [IntPtr]::Zero) -ne 0) { return }
            # (RM_PROCESS_INFO, 668 bytes: the process's number first, its name 12 in, 256 characters)
            [uint32]$needed = 0; [uint32]$count = 16; [uint32]$why = 0
            $found = New-Object byte[] (668 * 16)
            if ($rm::RmGetList($session, [ref]$needed, [ref]$count, $found, [ref]$why) -ne 0) { return }
            for ($i = 0; $i -lt $count; $i++) {
                if ([BitConverter]::ToInt32($found, 668 * $i) -eq $PID) { continue }
                ([Text.Encoding]::Unicode.GetString($found, 668 * $i + 12, 512) -split "`0")[0]
            }
        } finally { [void]$rm::RmEndSession($session) }
    } catch { }
}

function Get-Json {
    param([string]$Url)
    return Invoke-RestMethod -Uri $Url -UseBasicParsing -TimeoutSec $DownloadStallSeconds -Headers @{ 'User-Agent' = $UserAgent; 'Accept' = 'application/vnd.github+json' }
}

function Get-Text {
    param([string]$Url)
    $c = (Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec $DownloadStallSeconds -Headers @{ 'User-Agent' = $UserAgent }).Content
    # (Windows PowerShell hands a file GitHub serves as application/octet-stream, such as a release's .sha256, as bytes)
    if ($c -is [byte[]]) { return [Text.Encoding]::UTF8.GetString($c) }
    return [string]$c
}

function Get-Sha256 {
    <# A file's SHA-256 in lower case. .NET's, not Get-FileHash: Windows PowerShell started from PowerShell 7 (a pwsh
       terminal, GitHub's runners) inherits a module path where Get-FileHash is not found. #>
    param([string]$File)
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($File)
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLower() }
    finally { $stream.Dispose(); $sha.Dispose() }
}

function Test-FileSha256 {
    param([string]$File, [string]$Expected)
    return ((Get-Sha256 $File) -eq $Expected.ToLower())
}

function Invoke-Python {
    <# Runs the chosen Python with these arguments, output to this window; returns its exit code. #>
    param([string[]]$Arguments)
    $exe = $Script:Python[0]
    $pre = @()
    if ($Script:Python.Count -gt 1) { $pre = @($Script:Python[1..($Script:Python.Count - 1)]) }
    # (a tool of ours is begun again when another program had one of its files open: tools\again.py)
    $again = Join-Path $Root 'tools\again.py'
    if ($Arguments[0] -like '*\tools\*.py' -and (Test-Path -LiteralPath $again)) { $pre += $again }
    # stderr too, as text: the transcript (install.log) does not take a program's own stderr, so a tool's error
    # and its traceback were only in the window (issue #493: "The build failed (see above)" with nothing above)
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # (stderr lines arrive as error records; they must not stop the script)
    try { & $exe @pre @Arguments 2>&1 | ForEach-Object { "$_" } | Out-Host }   # (to the window and install.log, not into this function's result)
    finally { $ErrorActionPreference = $old }
    return $LASTEXITCODE
}

function Get-PlainFolder {
    <# (0.6.4) A chosen folder that came as \\?\D:\games, as D:\games when that opens it too; else it stays: a long path, or a name
       with a dot or a space at its end, opens in that form only. #>
    param([string]$Folder)
    if (-not $Folder -or -not $Folder.StartsWith('\\?\')) { return $Folder }
    $plain = $Folder.Substring(4)
    if ($plain.StartsWith('UNC\', [StringComparison]::OrdinalIgnoreCase)) { $plain = '\\' + $plain.Substring(4) }
    elseif ($plain -notmatch '^[A-Za-z]:\\') { return $Folder }   # (\\?\Volume{...}\)
    foreach ($part in $plain.Split('\')) { if ($part -match '[. ]$') { return $Folder } }   # (without \\?\ it is another folder)
    if (Test-Path -LiteralPath $plain -PathType Container) { return $plain }
    return $Folder
}

function ConvertTo-FolderArgument {
    <# A folder as it can be passed to a program. Windows PowerShell 5.1 puts quotes around an argument with a space and
       does not double a backslash at its end: "D:\my games\" then swallows the arguments after it (gamefiles.py: "the
       following arguments are required: --keys"). Without that backslash it is the same folder; a drive's root (D:\) has
       no space and stays. #>
    param([string]$Folder)
    if ($Folder -match '\s' -and $Folder.EndsWith('\')) { return $Folder.TrimEnd('\') }
    return $Folder
}

function Get-PythonOutput {
    <# Runs the chosen Python and returns what it printed (errors included), and the exit code. #>
    param([string[]]$Arguments)
    $exe = $Script:Python[0]
    $pre = @()
    if ($Script:Python.Count -gt 1) { $pre = @($Script:Python[1..($Script:Python.Count - 1)]) }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $exe @pre @Arguments 2>&1 | ForEach-Object { "$_" }
        return @{ Output = ($out -join "`n"); Code = $LASTEXITCODE }
    } finally {
        $ErrorActionPreference = $old
    }
}

function Test-PythonCommand {
    <# The version of a Python command (@(exe, args...)), or $null when it does not run. #>
    param([string[]]$Command)
    try {
        $old = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $exe = $Command[0]
        $pre = @()
        if ($Command.Count -gt 1) { $pre = @($Command[1..($Command.Count - 1)]) }
        # (no double quotes in what is passed to a program: Windows PowerShell hands them over unescaped)
        $out = & $exe @pre '-c' 'import sys; print(sys.version)' 2>&1 | ForEach-Object { "$_" }
        $ErrorActionPreference = $old
        if ($LASTEXITCODE -ne 0) { return $null }
        $text = ($out -join ' ').Trim().Split(' ')[0]   # "3.14.8" of "3.14.8 (tags/v3.14.8:..., Sep 30 2026) [MSC ...]"
        if (Test-PythonVersionText $text) { return $text }
        return $null
    } catch {
        return $null
    }
}

# ---- step 1: the newest OpenSmash -----------------------------------------------------------------
function Invoke-Http {
    <# A GET that answers with its status instead of throwing (a 404 is an answer here, and a thrown
       one would land in install.log as an error): @{Code; Body; Error}. #>
    param([string]$Url, [string]$Accept = '*/*')
    $client = $null
    try {
        Add-Type -AssemblyName System.Net.Http
        $client = New-Object System.Net.Http.HttpClient
        $client.Timeout = [TimeSpan]::FromSeconds(60)
        [void]$client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', $UserAgent)
        [void]$client.DefaultRequestHeaders.TryAddWithoutValidation('Accept', $Accept)
        $resp = $client.GetAsync($Url).GetAwaiter().GetResult()
        return @{ Code = [int]$resp.StatusCode; Body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(); Error = $null }
    } catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        return @{ Code = 0; Body = $null; Error = $e.Message }
    } finally {
        if ($client) { $client.Dispose() }
    }
}

function Invoke-Api {
    <# GitHub's API: @{Ok; Data} or @{Ok = $false; NotFound; Error}. #>
    param([string]$Url)
    $r = Invoke-Http $Url 'application/vnd.github+json'
    if ($r.Code -ge 200 -and $r.Code -lt 300) {
        try { return @{ Ok = $true; Data = ($r.Body | ConvertFrom-Json) } } catch { return @{ Ok = $false; NotFound = $false; Error = 'an answer that is not JSON' } }
    }
    $why = $r.Error
    if (-not $why) { $why = "HTTP $($r.Code)" }
    return @{ Ok = $false; NotFound = ($r.Code -eq 404); Error = $why }
}

function Get-LocalCommit {
    $file = Join-Path $Root $SourceVersionFile
    if (-not (Test-Path -LiteralPath $file)) { return $null }
    return Read-SourceVersion ([IO.File]::ReadAllText($file))
}

function Update-GitCheckout {
    <# A git checkout of the branch, with no changes of its own: git pull --ff-only. #>
    $git = Get-Command git -ErrorAction SilentlyContinue
    if (-not $git) { Write-Warn 'this folder is a git checkout, but git is not installed: not updating'; return $false }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $branch = (& git -C $Root rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
        $head = (& git -C $Root rev-parse HEAD 2>$null | Out-String).Trim()
        if ($branch -ne $UpdateBranch) { Write-Info "this is a git checkout of the branch $($branch), not $($UpdateBranch): not updating (update it with git)"; return $false }
        $dirty = (& git -C $Root status --porcelain --untracked-files=no 2>$null | Out-String).Trim()
        if ($dirty) { Write-Info 'this git checkout has changes of its own: not updating (update it with git)'; return $false }
        $remote = (((& git -C $Root ls-remote origin "refs/heads/$UpdateBranch" 2>$null | Out-String).Trim()) -split '\s+')[0]
        if (-not $remote) { Write-Warn 'could not reach the git remote: going on with this version'; return $false }
        if ($remote -eq $head) { Write-Info "up to date ($($head.Substring(0, 7)), git checkout)"; return $false }
        if ($DryRun) { Write-Would "run git pull --ff-only ($($head.Substring(0, 7)) to $($remote.Substring(0, 7)))"; return $false }
        & git -C $Root pull --ff-only origin $UpdateBranch | Out-Host
        $after = (& git -C $Root rev-parse HEAD 2>$null | Out-String).Trim()
        if ($after -eq $head) { Write-Warn 'git pull changed nothing (see above): going on with this version'; return $false }
        Write-Info "updated with git: $($head.Substring(0, 7)) to $($after.Substring(0, 7))"
        return $true
    } finally {
        $ErrorActionPreference = $old
    }
}

function Update-FromZip {
    <# Replaces this folder's OpenSmash files with those of commit $New (GitHub's ZIP of it).
       Only files whose content changed are written; they get the current time, so the build redoes
       what they feed. Files of commit $Old that $New dropped are removed. Nothing else is touched:
       dump\, build\, save\, deps\, settings and the like are not in the ZIP. #>
    param([string]$Old, [string]$New, [string]$NewDate)
    # (S6) one updater at a time: two (the launcher's and a setup window, or two launchers) wrote the same files and
    # each found the other's in use. The lock is let go when this ends, however it ends.
    $lockFile = Join-Path $Root 'deps\update.lock'
    New-Item -ItemType Directory -Path (Split-Path -Parent $lockFile) -Force | Out-Null
    $lock = Open-UpdateLock $lockFile
    try {
        if ($Script:UpdateWaited -and (Get-LocalCommit) -eq $New -and -not (Get-MissingSourceFiles $Root)) {
            Write-Info "at the release already ($($New.Substring(0, 7))): the other update brought it"
            Write-Host "__OPENSMASH_SOURCE__ $New"
            return $false
        }
        return (Update-FromZipLocked $Old $New $NewDate)
    }
    finally { if ($lock) { $lock.Dispose() }; Remove-Item -LiteralPath $lockFile -Force -ErrorAction SilentlyContinue }
}

function Get-UpdateLockHolder {
    <# (0.6.2) The process id of a running update that holds deps\update.lock, or $null: the id written in the lock (0.6.2
       and later) when that process still runs, else another PowerShell running install_opensmash.ps1. #>
    param([string]$LockFile)
    $text = ''
    try {
        $fs = [IO.File]::Open($LockFile, 'Open', 'Read', 'ReadWrite, Delete')
        try { $text = (New-Object IO.StreamReader($fs)).ReadToEnd() } finally { $fs.Dispose() }
    } catch { }
    $m = [regex]::Match($text, '^\s*(\d+)')
    if ($m.Success) {
        $id = [int]$m.Groups[1].Value
        if ($id -ne $PID -and (Get-Process -Id $id -ErrorAction SilentlyContinue)) { return $id }
        return $null
    }
    # (a lock of 0.6.1 or before: no id in it, and not readable while held) any other updater of OpenSmash running
    try {
        $others = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop |
            Where-Object { $_.ProcessId -ne $PID -and [string]$_.CommandLine -match 'install_opensmash\.ps1' })
        if ($others.Count) { return [int]$others[0].ProcessId }
    } catch { return 0 }   # (not known: counted as held, as before)
    return $null
}

function Open-UpdateLock {
    <# (S6) One updater at a time: deps\update.lock, open while this one runs, with this process's id and the time in it.
       (0.6.2, U7: "update.lock is held" stopped every update of 3 PCs) A lock that cannot be opened is tried again for
       $WaitSeconds (an antivirus reading it); one that is read-only or an administrator's is made again; one that stays
       held while no update runs - the id in it is gone, or no install_opensmash.ps1 runs - is not waited for: a warning,
       and the update goes on without it ($null). (0.6.6) A live update holding it - the launcher was closed during a slow
       download and opened again - is waited for, $HolderMinutes at most; after that it stops this one, as before. #>
    param([string]$LockFile, [int]$WaitSeconds = 10, [double]$HolderMinutes = 30)
    $Script:UpdateWaited = $false
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $why = ''
    for ($try = 1; ; $try++) {
        try {
            $fs = [IO.File]::Open($LockFile, 'OpenOrCreate', 'ReadWrite', 'Read')
            $fs.SetLength(0)
            $b = [Text.Encoding]::ASCII.GetBytes("$PID $((Get-Date).ToUniversalTime().ToString('o'))`n")
            $fs.Write($b, 0, $b.Length)
            $fs.Flush()
            return $fs
        } catch {
            $e = $_.Exception
            while ($e.InnerException) { $e = $e.InnerException }
            $why = $e.Message
            if ($e -is [UnauthorizedAccessException] -and $try -le 2) {
                try { (Get-Item -LiteralPath $LockFile -Force -ErrorAction Stop).Attributes = 'Normal' } catch { }
                try { Remove-Item -LiteralPath $LockFile -Force -ErrorAction Stop } catch { }
                continue
            }
        }
        if ((Get-Date) -ge $deadline) { break }
        Start-Sleep -Milliseconds 500
    }
    $holder = Get-UpdateLockHolder $LockFile
    if ($null -ne $holder) {
        $until = (Get-Date).AddMinutes($HolderMinutes); $said = $null
        while ((Get-Date) -lt $until) {
            if (-not $said -or ((Get-Date) - $said).TotalSeconds -ge 120) {
                $said = Get-Date
                Write-Info 'another update of this folder is still running: waiting until it has ended. If no update is running, restart the PC, then open OpenSmash again.'
            }
            Start-Sleep -Milliseconds 500
            try { [IO.File]::Open($LockFile, 'OpenOrCreate', 'ReadWrite', 'Read').Dispose() } catch { continue }
            $lock = Open-UpdateLock $LockFile $WaitSeconds ($until - (Get-Date)).TotalMinutes
            $Script:UpdateWaited = $true
            return $lock
        }
        $who = if ($holder -gt 0) { " by process $holder" } else { '' }
        throw "Another OpenSmash update is running in this folder (deps\update.lock is held$who). Wait for it to finish, then run this again. If none is running, restart Windows and try again."
    }
    Write-Warn "deps\update.lock is left from an update that no longer runs ($why): going on without it"
    return $null
}

function Get-UpdateWorkFolder {
    <# (0.6.1) The update's own folder, empty: deps\update. When an earlier update's cannot be removed - an antivirus
       holding or blocking a file in it (Defender, deps\update\x\s\ssbu-recomp\scripts\bootstrap.ps1, stopped every
       update of one PC from 0.5.9 on) - a new deps\update-<n> instead of stopping the update. The deps\update-<n> of
       earlier updates are removed when they can be, quietly (a later update tries again). #>
    $deps = Join-Path $Root 'deps'
    foreach ($left in @(Get-ChildItem -LiteralPath $deps -Directory -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^update-\d+$' })) {
        try { Remove-Item -LiteralPath $left.FullName -Recurse -Force -ErrorAction Stop } catch { }
    }
    $work = Join-Path $deps 'update'
    if (Test-Path -LiteralPath $work) {
        try { Invoke-WithRetry { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop } }
        catch {
            $why = $_.Exception.Message
            $fresh = $null
            for ($n = 1; $n -le 50 -and -not $fresh; $n++) {
                $try = Join-Path $deps "update-$n"
                if (-not (Test-Path -LiteralPath $try)) { $fresh = $try }
            }
            if (-not $fresh) { throw }
            Write-Warn "deps\update, left by an earlier update, could not be removed ($why): this update uses deps\$(Split-Path -Leaf $fresh). If an antivirus blocked a file in it, allow or restore it, then delete deps\update."
            $work = $fresh
        }
    }
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    return $work
}

function Wait-OtherBuild {
    <# A build of this folder that is still running (one whose launcher was closed, most often) has build\building.lock open
       (tools\build_lock.py): waited for, and said. No file, or one nobody has open: at once. SSBU_BUILD_LOCK=0: not. #>
    param([int]$SayEvery = 120)
    $lock = Join-Path $Root 'build\building.lock'
    if ($env:SSBU_BUILD_LOCK -eq '0') { return }
    $said = $null
    while (Test-Path -LiteralPath $lock -PathType Leaf) {
        try { [IO.File]::Open($lock, 'Open', 'ReadWrite', 'None').Dispose(); return }
        catch {   # (anything but "another process has it": no reason to stop an update)
            $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }
            if ($e -isnot [IO.IOException] -or ($e.HResult -band 0xFFFF) -notin @(32, 33)) { return }
        }
        if (-not $said -or ((Get-Date) - $said).TotalSeconds -ge $SayEvery) {
            $said = Get-Date
            Write-Info 'another build of this folder is still running: waiting until it has ended. If nothing is being built, restart the PC, then open OpenSmash again.'
        }
        Start-Sleep -Milliseconds 500
    }
}

function Update-FromZipLocked {
    param([string]$Old, [string]$New, [string]$NewDate)
    $work = Get-UpdateWorkFolder
    $zip = Join-Path $work "OpenSmash-$New.zip"
    Invoke-Download "https://codeload.github.com/$RepoOwner/$RepoName/zip/$New" $zip "OpenSmash $($New.Substring(0, 7))"   # (tries again by itself)
    # (S5) into deps\update\x\s rather than deps\update\extract\OpenSmash-Ultimate-<sha>: 60 characters shorter.
    # SSBU_UPDATE_LONG_EXTRACT=1: as 0.5.7.
    $extract = Join-Path $work 'x'
    # (0.5.9) tests\ is not unpacked: nothing a player's copy runs reads it (the build, the launcher, this update),
    # and an antivirus quarantining tests\desktop\NativeWindowChecks.cs stopped the update. Its files already in the
    # folder stay as they are. SSBU_UPDATE_TESTS=1: unpacked and updated as before.
    # (0.6.2, U2) ssbu-recomp\scripts\bootstrap.ps1 is not unpacked either: Defender takes it for a downloader ("the file
    # contains a virus", 4 PCs on 0.6.0), and only the old ssbu-recomp installer ("Install SSBU.bat") runs it - a new
    # install from the release's ZIP still has it. A file of $optional's folders that cannot be unpacked or written only warns.
    $skip = @('tests/', 'ssbu-recomp/scripts/bootstrap.ps1')
    $optional = @('tests/', 'ssbu-recomp/scripts/')
    if ($env:SSBU_UPDATE_TESTS -eq '1') { $skip = @('ssbu-recomp/scripts/bootstrap.ps1') }
    if ($env:SSBU_UPDATE_LONG_EXTRACT -eq '1') { $extract = Join-Path $work 'extract'; Expand-Zip $zip $extract; $skip = @() }
    else { [void](Expand-ZipShort $zip $extract -Skip $skip -Optional $optional) }
    $top = @(Get-ChildItem -LiteralPath $extract -Directory)
    if ($top.Count -ne 1 -or -not (Test-Path -LiteralPath (Join-Path $top[0].FullName 'tools\recomp.py'))) {
        throw 'The downloaded OpenSmash does not look complete; nothing was changed. Run this again.'
    }
    $src = $top[0].FullName
    $said = Join-Path $src 'tools\release_version.txt'
    $said = if (Test-Path -LiteralPath $said -PathType Leaf) { [IO.File]::ReadAllText($said) } else { '' }
    if (Test-OlderThanSources $said) {
        # (0.6.4: an older launcher on this folder asks for its own release's files)
        Write-Warn "OpenSmash $($New.Substring(0, 7)) is older than the version in this folder: nothing was changed."
        Write-Warn "If a launcher asked for this update, it is an older version's: get this version's from https://github.com/$RepoOwner/$RepoName/releases"
        try { Remove-Item -LiteralPath $work -Recurse -Force } catch { }
        return $false
    }
    $newFiles = @(Get-ChildItem -LiteralPath $src -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($src.Length + 1).Replace('\', '/') })
    $removed = @()
    $tree = Invoke-Api "$RepoApi/git/trees/$($Old)?recursive=1"
    if ($tree.Ok -and -not $tree.Data.truncated) {
        $oldFiles = @($tree.Data.tree | Where-Object { $_.type -eq 'blob' } | ForEach-Object { $_.path } |
            Where-Object { $p = $_; -not @($skip | Where-Object { $p.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count })
        $removed = Get-RemovedPaths $oldFiles $newFiles
    } else {
        Write-Warn "the old version's file list could not be read: files the new version dropped stay"
    }
    $oldLobby = $null
    $was = Invoke-Http "https://raw.githubusercontent.com/$RepoOwner/$RepoName/$Old/online_server.txt"
    if ($was.Code -eq 200) { $oldLobby = [string]$was.Body }

    Wait-OtherBuild   # (its programs would go on with half of the new sources)
    $changed = 0
    $now = Get-Date
    foreach ($rel in $newFiles) {
        $from = Join-Path $src $rel
        $to = Join-Path $Root $rel
        try {
            if ($rel -ieq 'online_server.txt' -and (Test-Path -LiteralPath $to)) {
                $mine = [IO.File]::ReadAllText($to)
                $theirs = [IO.File]::ReadAllText($from)
                $merged = Merge-OnlineServer $mine $oldLobby $theirs
                if ($merged -ne $theirs) { Write-Info 'online_server.txt: kept your lobby settings' }
                if ($merged -ne $mine) { [IO.File]::WriteAllText($to, $merged); $changed++ }
                continue
            }
            if ((Test-Path -LiteralPath $to -PathType Leaf) -and (Get-Sha256 $to) -eq (Get-Sha256 $from)) { continue }
            $dir = Split-Path -Parent $to
            if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            # (one that nothing needs is not waited for as long: many of them may be held)
            Invoke-WithRetry { Copy-Item -LiteralPath $from -Destination $to -Force; (Get-Item -LiteralPath $to).LastWriteTime = $now } -File $to -Seconds $(if (Test-OptionalUpdatePath $rel $optional) { 2 } else { $HeldSeconds })
            $changed++
        } catch {
            # (tests\ - SSBU_UPDATE_TESTS=1 only - is never in the way of an update: nothing a player's copy runs reads it)
            # (0.6.2: ssbu-recomp\scripts\ as well - "Could not replace ssbu-recomp/scripts/bootstrap.ps1", Defender)
            if (Test-OptionalUpdatePath $rel $optional) { Write-Warn "$rel was not replaced ($($_.Exception.Message)): nothing the game or the launcher runs needs it"; continue }
            throw "Could not replace $rel ($($_.Exception.Message.Trim())). Close the game and any window using this folder, then run this again."
        }
    }
    $gone = 0
    foreach ($rel in $removed) {
        $p = Join-Path $Root $rel
        if (Test-Path -LiteralPath $p -PathType Leaf) { Invoke-WithRetry { Remove-Item -LiteralPath $p -Force -ErrorAction Stop } -File $p; $gone++ }
    }
    # last: until this is written, a stopped update is simply done again next time
    Invoke-WithRetry { [IO.File]::WriteAllText((Join-Path $Root $SourceVersionFile), "$New $NewDate`n") }
    try { Remove-Item -LiteralPath $work -Recurse -Force } catch { Write-Warn "deps\$(Split-Path -Leaf $work) could not be removed yet ($($_.Exception.Message)): the next update removes it" }
    Write-Info "updated: $changed file(s) replaced, $gone removed; your game files, settings, save and builds are as they were"
    Write-Host "__OPENSMASH_SOURCE__ $New"   # (the launcher's proof that the update finished, without asking GitHub again)
    return $true
}

function Get-MissingSourceFiles {
    <# The files every build reads that this folder lacks (relative paths): a sign of sources not all in place. #>
    param([string]$Dir)
    $out = @()
    foreach ($f in @('runtime\recomp.h', 'runtime\gpu_shader_cache.h', 'tools\recomp.py', 'tools\build_game.py', 'tools\cc.py')) {
        if (-not (Test-Path -LiteralPath (Join-Path $Dir $f) -PathType Leaf)) { $out += $f }
    }
    return $out
}

function Step-Update {
    <# Brings this folder to the newest commit of GitHub's branch. $true when files changed. #>
    Write-Step '[1/10] Get the newest OpenSmash'
    if ($NoUpdate) { Write-Info 'not checking (-NoUpdate)'; return $false }
    if (Test-Path -LiteralPath (Join-Path $Root '.git')) { return (Update-GitCheckout) }
    $local = Get-LocalCommit
    if (-not $local) {
        Write-Warn "this folder does not say which version it is ($SourceVersionFile names no commit): not updating."
        Write-Warn "To get the newest, download the ZIP again from https://github.com/$RepoOwner/$RepoName"
        return $false
    }
    $mapped = Resolve-ForeignCommit $local
    if ($mapped -ne $local) { Write-Info "this copy ($($local.Substring(0, 7))) is the old WindowSmash repository's; it updates as $($mapped.Substring(0, 7)), the commit both share" }
    $local = $mapped
    $short = $local.Substring(0, 7)
    # (v0.5.0) the launcher follows a release channel: OPENSMASH_UPDATE_COMMIT names the release's commit, which
    # this folder is brought to whether it is ahead or behind (a channel switch can go back), never the branch's tip
    $release = [string]$env:OPENSMASH_UPDATE_COMMIT
    if ($release -match '^[0-9a-fA-F]{40}$') {
        $release = $release.ToLowerInvariant()
        if ($release -eq $local -and -not $DryRun -and $env:SSBU_UPDATE_REFETCH_MISSING -ne '0') {
            # (16d7fa98, 7f801025, 0.5.7: "'recomp.h' file not found" in the build after the update - a file of the sources
            # gone, an antivirus or an update stopped before this version's files were all written: the release's files
            # are fetched again, and only what is missing or differs is written. SSBU_UPDATE_REFETCH_MISSING=0: not.)
            $lost = @(Get-MissingSourceFiles $Root)
            if ($lost.Count -gt 0) {
                Write-Warn "at the release already ($short), but $($lost -join ', ') is missing: its files are fetched again"
                return (Update-FromZip $local $release (Get-Date).ToString('yyyy-MM-dd'))
            }
        }
        if ($release -eq $local) {
            Write-Info "at the release already ($short)"
            # (#599, #639) the launcher runs this when the release's game build is still pending (an earlier build that
            # stopped) though the sources are the release's: without this line it called the update "not finished"
            # and never got to the rebuild, so every Update failed the same way. SSBU_UPDATE_SAY_CURRENT=0: not said.
            if ($env:SSBU_UPDATE_SAY_CURRENT -ne '0') { Write-Host "__OPENSMASH_SOURCE__ $release" }
            return $false
        }
        $rel = Invoke-Api "$RepoApi/commits/$release"
        $relDate = (Get-Date).ToString('yyyy-MM-dd')
        if ($rel.Ok) { $relDate = ([string]$rel.Data.commit.committer.date).Substring(0, 10) }
        Write-Info "the release's sources: $short to $($release.Substring(0, 7)) ($relDate)"
        if ($DryRun) { Write-Would "download them and replace this folder's files (your game files, settings, save and builds stay)"; return $false }
        return (Update-FromZip $local $release $relDate)
    }
    $ref = Get-UpdateRef
    if (-not $ref) { Write-Warn "could not ask GitHub which release is the latest ($($Script:UpdateRefProblem)); going on with this one"; return $false }
    $head = Invoke-Api "$RepoApi/commits/$ref"
    if (-not $head.Ok) { Write-Warn "could not ask GitHub for a newer version ($($head.Error)); going on with this one"; return $false }
    $headSha = [string]$head.Data.sha
    $headDate = ([string]$head.Data.commit.committer.date).Substring(0, 10)
    # (for the launcher: the commit this copy now is, as checked here; it then needs no second question to GitHub)
    if ($headSha -eq $local) { Write-Info "up to date ($short, $headDate)"; Write-Host "__OPENSMASH_SOURCE__ $headSha"; return $false }
    $cmp = Invoke-Api "$RepoApi/compare/$($local)...$($headSha)"
    if (-not $cmp.Ok) {
        if ($cmp.NotFound) { Write-Info "this copy ($short) is not on GitHub (made on this PC, or from a branch since deleted): not updating" }
        else { Write-Warn "could not ask GitHub for a newer version ($($cmp.Error)); going on with this one" }
        return $false
    }
    switch (Get-UpdateDecision $cmp.Data.status) {
        'current' { Write-Info "up to date ($short)"; Write-Host "__OPENSMASH_SOURCE__ $headSha"; return $false }
        'newer' { Write-Info "this copy ($short) is newer than GitHub's $(Get-UpdateRef): not updating"; return $false }
        'diverged' { Write-Info "this copy ($short) comes from another branch than $(Get-UpdateRef): not updating"; return $false }
        'update' { }
        default { Write-Warn "GitHub's answer ($($cmp.Data.status)) was not understood: not updating"; return $false }
    }
    $n = [int]$cmp.Data.ahead_by
    $plural = ''
    if ($n -ne 1) { $plural = 's' }
    Write-Info "a newer OpenSmash is on GitHub: $n new commit$plural ($short to $($headSha.Substring(0, 7)), $headDate)"
    $titles = @($cmp.Data.commits | ForEach-Object { ([string]$_.commit.message -split "`n")[0] } | Where-Object { $_ -notmatch '^Merge (pull request|branch) ' })
    [array]::Reverse($titles)
    foreach ($t in ($titles | Select-Object -First 8)) { Write-Info "  - $t" }
    if ($titles.Count -gt 8) { Write-Info "  ... and $($titles.Count - 8) more" }
    if ($DryRun) { Write-Would "download it and replace this folder's OpenSmash files (your game files, settings, save and builds stay)"; return $false }
    return (Update-FromZip $local $headSha $headDate)
}

# ---- step 2: the PC ---------------------------------------------------------------------------------
function Step-CheckPc {
    Write-Step '[2/10] Check this PC'
    $pc = Get-PcFacts
    $build = $pc.Build
    Write-Info "$($pc.Caption) ($($pc.Version), $(if ($pc.Is64) { '64-bit' } else { '32-bit' }))"
    if (-not $pc.Is64) { throw 'OpenSmash needs 64-bit Windows; this Windows is not 64-bit.' }
    if ([version]$pc.Version -lt [version]'10.0') { throw 'OpenSmash needs Windows 10 or 11.' }
    if ((Get-SmartAppControlState) -eq 1) { Write-Warn $SmartAppControlAdvice }   # (0.6.2, U1: said before 40 minutes of build)

    $name = $pc.Cpu
    $sse42 = $null
    $avx2 = $null
    if ($build -ge 19041) {   # Windows 10 version 2004 and later can be asked about SSE4.2 and AVX2 (features 38 and 40)
        $sse42 = Test-CpuFeature 38
        $avx2 = Test-CpuFeature 40
    }
    if ($null -eq $sse42) { $sse42 = Test-Sse42ByName $name }
    if ($sse42 -eq $false) {
        throw "The processor ($name) has no SSE4.2, which the game needs at the least (x86-64-v2: Intel processors since 2008, AMD since 2011): OpenSmash cannot run on it."
    }
    $byName = $null -eq $avx2
    if ($byName) { $avx2 = Test-Avx2ByName $name }
    # What the build chooses (tools\isa.py) when SSBU_ISA is not set: what SSBU_ISA chose for the last build (build\isa.txt
    # says 'told') on a processor with AVX2 or one it cannot ask; else by Windows' answer. Where Windows cannot be asked
    # (before build 19041), nor can the build: avx2 when the name says AVX2 (the build is told so, and build\isa.txt keeps
    # it), else what the last build was for (an older version's: avx2), else x86-64-v2.
    $last = $null
    if (-not $env:SSBU_ISA) { $last = Get-BuildIsa (Join-Path $Root 'build') }
    $has = if ($avx2 -eq $true) { 'has AVX2' } elseif ($avx2 -eq $false) { 'has no AVX2' } else { 'whether it has AVX2 is unknown' }
    if ($last -and $last.Told -and ($byName -or $avx2 -eq $true)) {
        Write-Info "$name - $($has): the game stays built for $($last.Target), as SSBU_ISA chose for the last build (build\isa.txt; SSBU_ISA=auto chooses by the processor)"
    } elseif ($avx2 -eq $true) {
        Write-Info "$name - has AVX2"
        if ($byName -and -not $env:SSBU_ISA) {
            $env:SSBU_ISA = 'avx2'
            Write-Info 'the game is built for AVX2 (SSBU_ISA=avx2): Windows cannot be asked, the name says'
        }
    } elseif ($byName -and $last) {
        $other = if ($last.Target -eq 'avx2') { 'if the game then says the processor lacks AVX2, build it with SSBU_ISA=x86-64-v2' } else { 'SSBU_ISA=avx2 builds for AVX2' }
        Write-Info "$name - $($has): the game stays built for $($last.Target), as it was (Windows cannot be asked; $($other): docs\BUILDING.md)"
    } elseif ($avx2 -eq $false) { Write-Info "$name - has no AVX2: the game is built for older processors (x86-64-v2), expected to be slower" }
    else { Write-Warn "$name - whether it has AVX2 is unknown: the game is built for older processors (x86-64-v2), expected to be slower (with AVX2: docs\BUILDING.md, SSBU_ISA)" }

    $ramGb = [math]::Round($pc.RamBytes / 1GB)
    if (-not $ramGb) { Write-Warn "this PC's memory could not be read: OpenSmash needs at least $MinRamGb GB" }
    if ($ramGb -and $ramGb -lt $MinRamGb) { throw "This PC has $ramGb GB of RAM; OpenSmash needs at least $MinRamGb GB (8 GB is the least that is comfortable to build with, 16 GB is comfortable)." }
    if (-not $ramGb) { } elseif ($ramGb -lt $LowRamGb) {
        # Low memory: one compile at a time (each can take 1-2 GB), so the build fits; slower, but it finishes.
        if (-not $Jobs) { $script:Jobs = 1 }
        Write-Warn "$ramGb GB of RAM: less than $LowRamGb GB. The game is built one file at a time (an hour or more) - close other programs while it builds, and keep Windows' page file on (the default). The game itself uses about 4 GB in a match."
    } elseif ($ramGb -lt 16) { Write-Warn "$ramGb GB of RAM: enough, but the build will be slow (16 GB is comfortable)" } else { Write-Info "$ramGb GB of RAM" }

    $least = 0.0
    if ([string]$env:SSBU_DATA_IN_PLACE -eq '1') {
        $slow = Test-SlowCompiler $Root (Get-SmartAppControlState)
        $NeedDiskGb = Get-SetupNeedGb ((Test-SaveDisk) -and (Test-DriveCompresses $Root)) $slow
        $least = Get-LeastDiskGb ([bool]$BuildAfterUpdate) (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu.exe')) $slow
        if ($slow) { Write-Info 'OpenSmash''s own fast compiler could not run on this PC at the last build, or Smart App Control will stop it: the space is counted for the slower one' }
    }
    $drive = [IO.Path]::GetPathRoot($Root)
    $psDrive = $null
    if ($drive -match '^[A-Za-z]:') { $psDrive = Get-PSDrive -Name $drive.Substring(0, 1) -ErrorAction SilentlyContinue }
    if ($psDrive -and $null -ne $psDrive.Free) {
        $free = $psDrive.Free / 1GB
        $held = @{ dump = 0.0; build = 0.0 }
        foreach ($d in @('dump', 'build')) {
            $p = Join-Path $Root $d
            if (Test-Path -LiteralPath $p) { $held[$d] = (Get-FolderBytes $p) / 1GB }
        }
        $nsz = if ($BuildAfterUpdate) { 0.0 } else { Get-NszGameGb $Game }
        $need = [math]::Max($least, (Get-DiskNeedGb ($NeedDiskGb + $nsz) ($held.dump + $held.build)))
        if ($nsz -gt 0) { Write-Info ("your game is compressed (.nsz): {0:N1} GB of the space is for a plain copy of it, which the game reads" -f $nsz) }
        if ($BuildAfterUpdate -and $env:SSBU_UPDATE_DISK_FULL -ne '1') {   # (SSBU_UPDATE_DISK_FULL=1: the setup's figure, as 0.5.7)
            $need = Get-UpdateDiskNeedGb $NeedDiskGb $held.dump $held.build (Test-GamePrepared $Root) -LeastGb $least
        }
        if ($BuildAfterUpdate -and $free -lt $need -and -not $DryRun) {
            $back = Remove-UpdateLeftovers $Root   # (0.6.2: what earlier updates left, before the space is weighed)
            if ($back -gt 0.05) { $free += $back; Write-Info ("{0:N1} GB left by earlier updates removed" -f $back) }
        }
        Write-Info ("{0:N1} GB free on {1}, {2:N1} GB still needed for the build" -f $free, $drive, $need)
        $verdict = if ($free -ge $need) { 'ok' } else { 'stop' }
        # (0.6.2, U5) the update's build: a small shortfall warns (SSBU_UPDATE_DISK_STRICT=1: stops, as 0.6.1)
        if ($BuildAfterUpdate -and $env:SSBU_UPDATE_DISK_STRICT -ne '1') { $verdict = Get-UpdateDiskVerdict $free $need }
        if ($verdict -eq 'warn') {
            Write-Warn ("only {0:N1} GB are free on {1}, a little less than the {2:N1} GB asked: the build goes on, since most of the game's objects already here are only replaced. If it stops for want of space, free {3:N1} GB and press Update again." -f $free, $drive, $need, [Math]::Max(0.1, $need - $free))
        } elseif ($verdict -eq 'stop') {
            throw ("Only {0:N1} GB are free on {1}, and the build still needs {2:N1} GB there: free at least {3:N1} GB more, or move OpenSmash to a drive with room." -f $free, $drive, $need, [Math]::Max(0.1, $need - $free))
        }
    } else {
        Write-Warn "the free space on $drive could not be read; the build needs about $NeedDiskGb GB"
    }
    $gpu = try { @(Get-CimInstance Win32_VideoController -ErrorAction Stop | ForEach-Object { $_.Name }) | Select-Object -First 1 } catch { $null }
    if ($gpu) { Write-Info "graphics: $gpu (needs DirectX 11 and an up-to-date driver)" }
}

# ---- step 3: Python -----------------------------------------------------------------------------------
# (0.6.4-rc.2, three tries on one PC: "cannot import name 'ZipFile' from 'zipfile'": a Python on the PC with files missing answered
# with its version, deps\venv was made from it, and every retry kept that one.) So a Python is asked for what pip and the tools use.
$PythonCheck = 'import sys; sys.maxsize > 2**32 or sys.exit(''a 32-bit Python: the build needs a 64-bit one''); from zipfile import ZipFile; from concurrent.futures import ThreadPoolExecutor; import ssl, ctypes, hashlib, json, subprocess, tempfile, urllib.request, email.message, importlib.metadata; hashlib.sha256()'

function Clear-PythonVariables {
    <# The PC's variables that make a Python take its modules from elsewhere or start differently, for this run and the programs it
       starts only (the launcher does the same: Program.cs). PYTHONIOENCODING and PYTHONUTF8 stay: the launcher sets them. #>
    foreach ($n in 'PYTHONHOME', 'PYTHONPATH', 'PYTHONPLATLIBDIR', 'PYTHONSAFEPATH', 'PYTHONSTARTUP', 'PYTHONEXECUTABLE', 'PYTHONINSPECT',
                   'PYTHONOPTIMIZE', 'PYTHONCASEOK', 'PYTHONWARNINGS', 'PYTHONVERBOSE') { [Environment]::SetEnvironmentVariable($n, $null) }
}

function Get-PythonFault {
    <# What a Python that runs lacks: the last line of its own error ("ImportError: cannot import name ..."), or $null when it is whole.
       $More: also asked for ('import venv, ensurepip': one deps\venv is made from). #>
    param([string[]]$Command, [string]$More = '')
    $pre = @()
    if ($Command.Count -gt 1) { $pre = @($Command[1..($Command.Count - 1)]) }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $Command[0] @pre '-c' ($PythonCheck + $(if ($More) { "; $More" })) 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -eq 0) { return $null }
        $last = @($out | Where-Object { "$_".Trim() })
        if ($last.Count) { return $last[-1].Trim() }
        return "exit code $LASTEXITCODE"
    } catch { return $_.Exception.Message }
    finally { $ErrorActionPreference = $old }
}

function Test-VenvBase {
    <# Whether deps\venv may be made from this Python (its version text and python.exe): 3.10 up to $PythonMinor,
       the newest the tools are tested on (and the one deps\python gets), and not the Microsoft Store's, whose
       files Windows redirects. #>
    param([string]$Version, [string]$Exe)
    if (-not (Test-PythonVersionText $Version)) { return $false }
    $m = [regex]::Match($Version, '(\d+)\.(\d+)')
    if ([version]("{0}.{1}" -f $m.Groups[1].Value, $m.Groups[2].Value) -gt [version]$PythonMinor) { return $false }
    return ($Exe -and $Exe -notmatch '\\WindowsApps\\')
}

function Find-OwnPython {
    <# OpenSmash's own Python, if it runs and is whole: deps\venv, else deps\python (a PC that had no Python, or a damaged one). #>
    $venvPy = Join-Path $Root 'deps\venv\Scripts\python.exe'
    if (Test-Path -LiteralPath $venvPy) {
        $v = Test-PythonCommand @($venvPy)
        $fault = $null
        if ($v) { $fault = Get-PythonFault @($venvPy) }
        if ($v -and -not $fault) { return @{ Command = @($venvPy); Version = $v } }
        if ($DryRun) { Write-Would 'remove deps\venv, which does not run any more, and make it again'; return $null }
        if ($fault) { Write-Warn "deps\venv cannot be used ($fault): making it again" }
        else { Write-Warn 'deps\venv does not run any more (the Python it was made from was removed?): making it again' }
        Remove-Item -LiteralPath (Join-Path $Root 'deps\venv') -Recurse -Force
    }
    $own = Join-Path $Root 'deps\python\python.exe'
    if (Test-Path -LiteralPath $own) {
        $v = Test-PythonCommand @($own)
        $fault = $null
        if ($v) { $fault = Get-PythonFault @($own) }
        if ($v -and -not $fault) { return @{ Command = @($own); Version = $v } }
        if ($fault) { Write-Warn "deps\python is damaged ($fault): setting it up again" }   # (Install-OwnPython removes it first)
    }
    return $null
}

function Find-VenvBase {
    <# The Python deps\venv is made from: the newest of 3.10 to $PythonMinor the py launcher has, else python on
       the PATH when it is one of those. #>
    $top = [int]($PythonMinor.Split('.')[1])
    $candidates = @(for ($m = $top; $m -ge 10; $m--) { , @('py', "-3.$m") }) + @(, @('python'))
    foreach ($c in $candidates) {
        $v = Test-PythonCommand $c
        if (-not $v) { continue }
        $pre = @()
        if ($c.Count -gt 1) { $pre = @($c[1..($c.Count - 1)]) }
        $old = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $exe = ((& $c[0] @pre '-c' 'import sys; print(sys.executable)' 2>$null) | Out-String).Trim()
        $ErrorActionPreference = $old
        if (-not (Test-VenvBase $v $exe)) { continue }
        $fault = Get-PythonFault $c 'import venv, ensurepip'
        if ($fault) { Write-Info "Python $v ($exe) on this PC cannot be used ($fault): passed over, and left as it is"; continue }
        return @{ Command = $c; Version = $v; Exe = $exe }
    }
    return $null
}

function Test-PythonPackages {
    <# Whether the chosen Python has what the tools import (pycryptodomex, a zstd, and a TOML reader). #>
    $Script:PackagesFault = ''
    foreach ($check in 'import Cryptodome', $ZstdCheck, $TomlCheck) {
        $r = Get-PythonOutput @('-c', $check)
        if ($r.Code -eq 0) { continue }
        $last = @("$($r.Output)" -split "`n" | Where-Object { $_.Trim() })   # (its last line says why: ImportError: ...)
        $Script:PackagesFault = if ($last.Count) { $last[-1].Trim() } else { "exit code $($r.Code)" }
        return $false
    }
    return $true
}

function Get-PackagesAdvice {
    <# What the player reads when the packages of a Python just set up cannot be loaded either. #>
    $why = 'Python is there, but Windows does not let its packages load, not even right after setting it up. '
    if ((Get-SmartAppControlState) -eq 1) {
        return $why + 'Smart App Control is on and may be blocking them. It has no exception for one program: Windows Security > App & browser control > Smart App Control settings > Off, then press Resume.'
    }
    return $why + 'An antivirus may have blocked or removed files: look in its quarantine, add the OpenSmash folder as an exclusion, then press Resume.'
}

$PackagesMissing = 'The packages are still missing after pip install.'
$PipFailed = 'get-pip.py failed (see above).'

$Py7zr = 'py7zr==1.1.4'   # (pinned: update after checking a newer one)

function Install-OwnPython {
    <# python.org's embeddable Python into deps\python, checked (Get-PythonFault); one that came out damaged is downloaded and unpacked
       once more. Touches nothing else on the PC. #>
    $target = Join-Path $Root 'deps\python'
    $listing = ''
    try { $listing = Get-Text $PythonFtp } catch { Write-Warn "python.org's listing could not be read ($($_.Exception.Message)); taking $PythonFallbackVersion" }
    $pick = Get-PythonEmbedUrl $listing $PythonMinor $PythonFallbackVersion
    Write-Info "setting up Python $($pick.Version) in deps\python (touches nothing else on the PC)"
    $zip = Join-Path $Root "deps\python-$($pick.Version)-embed-amd64.zip"
    foreach ($round in 1, 2) {
        if (-not (Test-Path -LiteralPath $zip)) { Invoke-Download $pick.Url $zip "Python $($pick.Version)" }
        if (Test-Path -LiteralPath $target) { Invoke-WithRetry { if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop } } }
        $fault = $null
        try { Expand-Zip $zip $target } catch { $fault = $_.Exception.Message }   # (a file an antivirus took, a cut download)
        Invoke-WithRetry { Remove-Item -LiteralPath $zip -Force -ErrorAction Stop } -File $zip
        $v = $null
        if (-not $fault) {
            # the embeddable Python ignores site-packages until its ._pth file says "import site"
            foreach ($pth in Get-ChildItem -LiteralPath $target -Filter 'python3*._pth') {
                $text = [IO.File]::ReadAllText($pth.FullName)
                [IO.File]::WriteAllText($pth.FullName, $text.Replace('#import site', 'import site'))
            }
            $own = @((Join-Path $target 'python.exe'))
            foreach ($try in 1..5) {   # (a just-extracted program can be busy for a moment: the antivirus looks at it first)
                $v = Test-PythonCommand $own
                if ($v) { break }
                Start-Sleep -Seconds 2
            }
            $fault = if ($v) { Get-PythonFault $own } else { 'python.exe does not run' }
        }
        if (-not $fault) { Write-Info "Python $v in deps\python"; return @{ Command = $own; Version = $v } }
        if ($round -eq 1) { Write-Warn "deps\python came out damaged ($fault): once more, from a new download" }
    }
    throw ("deps\python does not work after two downloads of $($pick.Url) ($fault). An antivirus may have taken files from it: " +
           'add the OpenSmash folder as an exclusion, then try again.')
}

function Add-PythonPackages {
    <# pip and requirements.txt into the chosen Python; throws when that fails. #>
    # pip, for the embeddable Python (the others have it)
    $pip = Get-PythonOutput @('-m', 'pip', '--version')
    if ($pip.Code -ne 0) {
        if ($DryRun) { Write-Would 'add pip with get-pip.py' } else {
            $getpip = Join-Path $Root 'deps\get-pip.py'
            Invoke-Download $GetPipUrl $getpip 'get-pip.py (adds pip)'
            if ((Invoke-Python @($getpip, '--no-warn-script-location')) -ne 0) { throw $PipFailed }
            Remove-Item -LiteralPath $getpip -Force
        }
    }
    if (Test-PythonPackages) {
        Write-Info 'packages: installed'
    } elseif ($DryRun) {
        Write-Would 'run pip install -r requirements.txt'
    } else {
        Write-Info 'installing the packages (requirements.txt)'
        # (py7zr with them, in one run of pip; when that fails, the needed ones alone, and py7zr is tried by itself below)
        $env:PIP_DISABLE_PIP_VERSION_CHECK = '1'
        if ((Invoke-Python @('-m', 'pip', 'install', '-r', (Join-Path $Root 'requirements.txt'), $Py7zr)) -ne 0 -and
            (Invoke-Python @('-m', 'pip', 'install', '-r', (Join-Path $Root 'requirements.txt'))) -ne 0) { throw 'pip could not install the packages (see above).' }
        if (-not (Test-PythonPackages)) { Write-Warn "a package cannot be loaded: $($Script:PackagesFault)"; throw $PackagesMissing }
    }
}

function Step-Python {
    Write-Step '[3/10] Python'
    # The tools' packages go into a Python of OpenSmash's own (deps\venv, as on Linux and macOS), not into one
    # installed on the PC: pip there can need administrator rights, and the launcher could later pick another.
    # Every Python is checked first (Get-PythonFault). One on the PC that is damaged, that deps\venv cannot be made from or that the
    # packages do not go into is left alone, and python.org's embeddable one is used instead, in deps\python.
    $venv = Join-Path $Root 'deps\venv'
    $new = $false   # (deps\python set up by this run)
    $found = Find-OwnPython
    if (-not $found) {
        $base = Find-VenvBase
        if ($base -and $DryRun) { Write-Would "make deps\venv from Python $($base.Version) ($($base.Exe)) and install requirements.txt there"; return }
        if ($base) {
            Write-Info "Python $($base.Version) ($($base.Exe)): making deps\venv from it; the packages go there, not into that Python"
            $old = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            & $base.Exe -m venv $venv | Out-Host
            $made = $LASTEXITCODE
            $ErrorActionPreference = $old
            $venvPy = Join-Path $venv 'Scripts\python.exe'
            $v = Test-PythonCommand @($venvPy)
            $fault = if (-not $v) { 'it does not run' } elseif ($made -ne 0) { "exit code $made" } else { Get-PythonFault @($venvPy) }
            if ($fault) {
                Write-Warn "deps\venv could not be made from Python $($base.Version) ($fault): OpenSmash uses a Python of its own instead"
                if (Test-Path -LiteralPath $venv) { Invoke-WithRetry { if (Test-Path -LiteralPath $venv) { Remove-Item -LiteralPath $venv -Recurse -Force -ErrorAction Stop } } }
            } else { $found = @{ Command = @($venvPy); Version = $v } }
        }
    }
    if ($found) {
        Write-Info "Python $($found.Version): $($found.Command -join ' ')"
    } else {
        $new = $true
        if ($DryRun) { Write-Would "download Python $PythonMinor (embeddable, from python.org) into deps\python, add pip, and install requirements.txt there"; return }
        $found = Install-OwnPython
    }
    $Script:Python = @($found.Command)
    try { Add-PythonPackages }
    catch {
        # (a venv of the PC's Python: our own instead of it. Our own from an earlier run whose packages are there for pip but do not
        # load - files an antivirus took -: every Resume stopped here again, so it is set up again, once. Else trying again changes
        # nothing. No network fails the same way here, and Install-OwnPython then says so, before it removes anything)
        # (0.6.7: or files of it are gone, so that even pip does not start: No module named 'select'.)
        $missing = $_.Exception.Message -eq $PackagesMissing
        $fromVenv = $Script:Python[0] -eq (Join-Path $venv 'Scripts\python.exe')
        $stuck = ($missing -or $_.Exception.Message -eq $PipFailed) -and -not $new -and $Script:Python[0] -eq (Join-Path $Root 'deps\python\python.exe')
        if ($DryRun) { throw }
        if (-not $fromVenv -and -not $stuck) { if ($missing) { throw (Get-PackagesAdvice) }; throw }
        if ($stuck) { Write-Warn "$($_.Exception.Message) Setting up deps\python again, once." }
        else { Write-Warn "$($_.Exception.Message) OpenSmash uses a Python of its own instead of deps\venv." }
        $found = Install-OwnPython
        $Script:Python = @($found.Command)
        try { Add-PythonPackages } catch { if ($_.Exception.Message -eq $PackagesMissing) { throw (Get-PackagesAdvice) }; throw }
        # (the launcher and find_python.bat would take it first; a file of it in use: the next run of this step sees to it)
        if ($fromVenv) { try { Remove-Item -LiteralPath $venv -Recurse -Force -ErrorAction Stop } catch { Write-Warn "deps\venv could not be removed: $($_.Exception.Message)" } }
    }
    # deps\venv is the tools' Python only from here on, with its packages in (the launcher and find_python.bat look for this file)
    if (-not $DryRun -and $Script:Python.Count -eq 1 -and $Script:Python[0] -eq (Join-Path $Root 'deps\venv\Scripts\python.exe')) {
        [IO.File]::WriteAllText((Join-Path $Root 'deps\venv\.opensmash-ready'), 'packages installed')
    }
    # (#173) The Python chosen, as a full path, for the launcher and the game's Mods menu (build\python_path.txt):
    # where only "py -3" finds it, plain "python" is Windows' Store shortcut and every tools\os_mods.py call failed.
    if (-not $DryRun) {
        $exe = (Get-PythonOutput @('-c', 'import sys; print(sys.executable)')).Output.Trim()
        if ($exe -and (Test-Path -LiteralPath $exe)) {
            $buildDir = Join-Path $Root 'build'
            New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
            [IO.File]::WriteAllText((Join-Path $buildDir 'python_path.txt'), $exe)
        }
    }
    # py7zr: the Mods app opens .7z mods with it when 7-Zip isn't installed (Windows' tar can't).
    # Optional (not in requirements.txt): without it, only .7z mods need 7-Zip.
    if (-not $DryRun -and (Get-PythonOutput @('-c', 'import py7zr')).Code -ne 0) {
        Write-Info 'adding py7zr (opens .7z mods)'
        if ((Invoke-Python @('-m', 'pip', 'install', '--quiet', $Py7zr)) -ne 0) { Write-Info 'py7zr could not be added: .7z mods need 7-Zip (7-zip.org)' }
    }
}

# ---- step 4: the compiler ---------------------------------------------------------------------------
function Test-Compiler {
    $r = Get-PythonOutput @((Join-Path $Root 'tools\build_game.py'), '--check')
    return @{ Ok = ($r.Code -eq 0); Output = $r.Output }
}

function Get-VsInstances {
    <# Visual Studio editions installed here, from vswhere: @{Path; Product}. #>
    $vswhere = Join-Path $VsInstallerDir 'vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { return @() }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $json = & $vswhere -all -products '*' -format json 2>$null | Out-String
    $ErrorActionPreference = $old
    if (-not $json.Trim()) { return @() }
    $out = @()
    foreach ($i in ($json | ConvertFrom-Json)) { $out += @{ Path = $i.installationPath; Product = $i.productId } }
    return $out
}

function Invoke-VsModify {
    <# Runs the Visual Studio Installer's modify command with administrator rights and waits for it;
       stops with what its exit code means when it fails. Its arguments go as one quoted command
       line: given a list, Start-Process joins it unquoted and the installation path breaks at its
       spaces (code 87). The rights are asked for here (-Verb RunAs): setup.exe runs with those of
       whoever starts it, and with --passive it will not ask for them itself ("Commands with
       --quiet or --passive should be run elevated from the beginning", code 5007). #>
    param([string]$Setup, [string[]]$Arguments)
    try {
        $p = Start-Process -FilePath $Setup -ArgumentList (Join-CommandLine $Arguments) -Verb RunAs -Wait -PassThru
    } catch {
        throw ("The Visual Studio Installer needs administrator rights to add the C++ tools, and it did not get them " +
               "($($_.Exception.Message)). Run this again and click Yes when Windows asks.")
    }
    $why = Get-VsExitMessage $p.ExitCode
    if ($why) {
        throw ("The Visual Studio Installer could not add the C++ tools: $why (code $($p.ExitCode)). Run this again; if it keeps " +
               "failing, open Visual Studio Installer, click Modify, tick 'Desktop development with C++' and 'C++ Clang tools for Windows', " +
               "install, then run this again.")
    }
}

function Install-PortableCompiler {
    <# tools\msvc_deps.py install, in this window: it shows Microsoft's license terms and asks before it
       downloads anything. 'done', 'declined' or 'failed' (it said why). #>
    $py = @((Join-Path $Root 'tools\msvc_deps.py'), 'install')
    if ($AcceptLicense) { $py += '--accept-license' }
    $code = Invoke-Python $py
    if ($code -eq 0) { return 'done' }
    if ($code -eq 2) { return 'declined' }
    return 'failed'
}

function Remove-PortableCompiler {
    <# tools\msvc_deps.py remove: deps\llvm and deps\msvc, so that cc.py looks for Visual Studio again. #>
    [void](Invoke-Python @((Join-Path $Root 'tools\msvc_deps.py'), 'remove'))
}

function Step-PortableCompiler {
    <# The compiler without Visual Studio (deps\llvm, deps\msvc). $true when it works now; $false to go
       on to the Build Tools; stops when Microsoft's license terms are declined. #>
    if ($DryRun) {
        Write-Would 'run tools\msvc_deps.py install, which shows Microsoft''s license terms and asks you to accept them, then downloads (no administrator rights):'
        $plan = Get-PythonOutput @((Join-Path $Root 'tools\msvc_deps.py'), 'plan')
        foreach ($line in ($plan.Output -split "`n")) { if ($line.Trim()) { Write-Info "  $($line.Trim())" } }
        if ($plan.Code -ne 0) { Write-Warn '  (Microsoft''s list could not be read just now: the download would fail, and the Build Tools come next)' }
        Write-Info '  declined: it stops there. If the download or the check after it fails, the Visual Studio Build Tools instead:'
        return $false
    }
    Write-Info 'downloading a compiler that needs no Visual Studio: LLVM from GitHub, and Microsoft''s C runtime and Windows SDK'
    Write-Info 'from Microsoft''s servers, into deps\llvm and deps\msvc (about 570 MB, no administrator rights)'
    $how = Install-PortableCompiler
    if ($how -eq 'declined') {
        throw ("Microsoft's license terms were not accepted, so the C runtime and the Windows SDK, which the game is built with, " +
               "cannot be downloaded. The Visual Studio Build Tools come under the same terms. Run OpenSmash.exe again to " +
               "accept them, or install Visual Studio yourself (setup guide step 4).")
    }
    if ($how -eq 'done') {
        $check = Test-Compiler
        if ($check.Ok) {
            foreach ($line in ($check.Output -split "`n")) { if ($line -match 'clang-cl|toolchain') { Write-Info $line.Trim() } }
            return $true
        }
        Write-Warn 'the downloaded compiler did not pass the check:'
        Write-Info ($check.Output -split "`n" | Where-Object { $_ -match 'ERROR' } | Select-Object -First 1)
        Remove-PortableCompiler
    }
    Write-Warn 'installing the Visual Studio Build Tools instead'
    return $false
}

$Script:CompilerLater = $false
$Script:CompilerNow = $false
function Test-CompilerLater {
    <# Whether the compiler's download can be left to the build (tools\build_game.py CompilerDownload): a first install
       with Microsoft's terms accepted. SSBU_COMPILER_LATER=0: here, before the game files, as before. #>
    return ($AcceptLicense -and -not $BuildTools -and -not $DryRun -and -not $Script:CompilerNow -and
            [string]$env:SSBU_COMPILER_LATER -ne '0' -and -not (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu.exe')))
}

function Step-Compiler {
    Write-Step '[4/10] The compiler'
    $check = Test-Compiler
    if ($check.Ok) {
        foreach ($line in ($check.Output -split "`n")) { if ($line -match 'clang-cl|Python|toolchain') { Write-Info $line.Trim() } }
        return
    }
    $why = $check.Output -split "`n" | Where-Object { $_ -match 'ERROR' } | Select-Object -First 1
    if (Test-CompilerLater) {
        # (the license is accepted and nothing is built yet: nothing before the compile needs it - build_game.py downloads
        # it while it prepares the game's files, and says when it could not: Step-Build then comes back here)
        $Script:CompilerLater = $true
        # (none found is what a new PC has, and no error: the line said "ERROR: No compiler" until 0.6.4)
        if ($why -match 'No compiler \(clang-cl') { Write-Info 'none on this PC yet, as expected' }
        elseif ($why) { Write-Info ('the one on this PC cannot be used: ' + ($why -replace '^\s*ERROR:\s*', '').Trim()) }
        Write-Info 'one that needs no Visual Studio is downloaded while the game files are prepared (step 9)'
        return
    }
    Write-Info $why
    if (-not $BuildTools -and (Step-PortableCompiler)) { return }
    # @(): a function's list comes back as nothing when empty and as the one item when alone
    $instances = @(Get-VsInstances)
    $setup = Join-Path $VsInstallerDir 'setup.exe'
    if ($instances.Count -gt 0 -and (Test-Path -LiteralPath $setup)) {
        $inst = $instances[0]
        $modify = Get-VsModifyArguments $inst.Path $inst.Product
        if ($DryRun) { Write-Would "add the C++ workload and Clang to the Visual Studio in $($inst.Path): setup.exe $($modify -join ' ')"; return }
        Write-Info "adding the C++ workload and Clang to the Visual Studio in $($inst.Path)"
        Write-Info 'Windows now asks for administrator rights; then a progress window opens (this downloads up to a few GB)'
        Invoke-VsModify $setup $modify
    } else {
        $winget = Get-Command winget -ErrorAction SilentlyContinue
        if (-not $winget) {
            throw ("winget is not available, so the Build Tools cannot be installed from here. Download them from $VsBuildToolsUrl, " +
                   "tick 'Desktop development with C++' and, under Installation details, 'C++ Clang tools for Windows', install, then run this again.")
        }
        $install = Get-VsBuildToolsArguments $VsBuildToolsId
        if ($DryRun) { Write-Would "run: winget $($install -join ' ')"; return }
        Write-Info 'installing the Visual Studio Build Tools with the C++ workload and Clang through winget'
        Write-Info 'this downloads a few GB and takes a while; a progress window opens, and this window waits for it'
        & $winget.Source @install | Out-Host   # (to the window: its text went into Step-Build's $true, and the setup stopped before the shaders)
        $code = $LASTEXITCODE
        if ($code -eq -1978335189) {   # already installed, but without what we need: add it
            $instances = @(Get-VsInstances)
            if ($instances.Count -eq 0 -or -not (Test-Path -LiteralPath $setup)) { throw "winget says the Build Tools are installed, but they could not be found. Open Visual Studio Installer, click Modify, tick 'Desktop development with C++' and 'C++ Clang tools for Windows', then run this again." }
            $inst = $instances[0]
            Invoke-VsModify $setup (Get-VsModifyArguments $inst.Path $inst.Product)
        } elseif ($code -notin @(0, 3010)) {
            throw "winget stopped with code $code. Install the Build Tools by hand from $VsBuildToolsUrl (tick 'Desktop development with C++' and 'C++ Clang tools for Windows'), then run this again."
        }
    }
    $check = Test-Compiler
    if (-not $check.Ok) {
        throw ("The compiler still does not work after the install:`n" + $check.Output +
               "`nA restart may be needed. After it, run OpenSmash.exe again.")
    }
    foreach ($line in ($check.Output -split "`n")) { if ($line -match 'clang-cl|toolchain') { Write-Info $line.Trim() } }
}

# ---- step 5: SDL3 ----------------------------------------------------------------------------------------
function Remove-SdlSymbols {
    <# SDL3's own debugging files (lib\*\*.pdb, 20 MB): nothing here reads them. #>
    param([string]$Dir)
    foreach ($f in @(Get-ChildItem -LiteralPath (Join-Path $Dir 'lib') -Filter '*.pdb' -Recurse -File -ErrorAction SilentlyContinue)) {
        try { Remove-Item -LiteralPath $f.FullName -Force } catch { }
    }
}

function Step-Sdl3 {
    Write-Step '[5/10] SDL3 (controllers other than Xbox pads)'
    $dir = Join-Path $Root 'deps\SDL3'
    if ((Test-Path -LiteralPath (Join-Path $dir 'include\SDL3\SDL_gamepad.h')) -and (Test-Path -LiteralPath (Join-Path $dir 'lib\x64\SDL3.dll'))) {
        $v = ''
        $h = Join-Path $dir 'include\SDL3\SDL_version.h'
        if (Test-Path -LiteralPath $h) {
            $t = [IO.File]::ReadAllText($h)
            $ma = [regex]::Match($t, '#define SDL_MAJOR_VERSION\s+(\d+)'); $mi = [regex]::Match($t, '#define SDL_MINOR_VERSION\s+(\d+)'); $mc = [regex]::Match($t, '#define SDL_MICRO_VERSION\s+(\d+)')
            if ($ma.Success -and $mi.Success -and $mc.Success) { $v = " $($ma.Groups[1].Value).$($mi.Groups[1].Value).$($mc.Groups[1].Value)" }
        }
        Remove-SdlSymbols $dir
        Write-Info "deps\SDL3: already there$v"
        return
    }
    $asset = $null
    try { $asset = Select-Sdl3Asset (Get-Json $SdlReleasesUrl) } catch { Write-Warn "GitHub's release list could not be read ($($_.Exception.Message))" }
    if (-not $asset) { $asset = @{ Version = [version]$SdlFallback.Version; Url = $SdlFallback.Url; Sha256 = $SdlFallback.Sha256; Name = (Split-Path -Leaf $SdlFallback.Url) } }
    if ($DryRun) { Write-Would "download SDL3 $($asset.Version) ($($asset.Url)) into deps\SDL3, checking its SHA-256 ($($asset.Sha256))"; return }
    $zip = Join-Path $Root "deps\$($asset.Name)"
    if (-not (Test-Path -LiteralPath $zip)) { Invoke-Download $asset.Url $zip "SDL3 $($asset.Version)" }
    if ($asset.Sha256) {
        if (-not (Test-FileSha256 $zip $asset.Sha256)) { Remove-Item -LiteralPath $zip -Force; throw "The downloaded $($asset.Name) does not match the SHA-256 the release lists. Run this again to download it afresh." }
        Write-Info 'SHA-256 matches the release'
    } else {
        Write-Warn 'the release lists no SHA-256 for it; taking the download as it is'
    }
    $extract = Join-Path $Root 'deps\SDL3-extract'
    if (Test-Path -LiteralPath $extract) { Invoke-WithRetry { if (Test-Path -LiteralPath $extract) { Remove-Item -LiteralPath $extract -Recurse -Force -ErrorAction Stop } } }
    Expand-Zip $zip $extract
    $inner = Get-ChildItem -LiteralPath $extract -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'include\SDL3\SDL_gamepad.h') } | Select-Object -First 1
    if (-not $inner) { throw "$($asset.Name) does not hold include\SDL3 as expected." }
    if (Test-Path -LiteralPath $dir) { Invoke-WithRetry { if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Stop } } }
    Move-Patiently $inner.FullName $dir "SDL3 $($asset.Version)"
    Remove-SdlSymbols $dir
    try { Invoke-WithRetry { Remove-Item -LiteralPath $extract, $zip -Recurse -Force -ErrorAction Stop } } catch { }   # (still held: left there)
    Write-Info "deps\SDL3: SDL3 $($asset.Version)"
}

# ---- step 6: codecs ---------------------------------------------------------------------------------------
function Step-Codecs {
    Write-Step '[6/10] Music and movie codecs'
    $opus = Join-Path $Root 'third_party\opus\src\opus_decoder.c'
    $vpx = Join-Path $Root 'third_party\libvpx\vp9\vp9_dx_iface.c'
    if ((Test-Path -LiteralPath $opus) -and (Test-Path -LiteralPath $vpx)) {
        Write-Info 'libopus and libvpx are in third_party and are built during the game build: nothing to download'
    } else {
        Write-Warn 'third_party\opus or third_party\libvpx is missing: the game will build without music or movies (download OpenSmash again to get them)'
    }
}

# ---- step 7: the game files ------------------------------------------------------------------------------
function Get-SavedFolders {
    <# Last time's answers (dump\build_folders.txt, written by build_game.py). #>
    $saved = @{}
    $f = Join-Path $Root 'dump\build_folders.txt'
    if (Test-Path -LiteralPath $f) {
        foreach ($line in [IO.File]::ReadAllLines($f)) {
            $i = $line.IndexOf('=')
            if ($i -gt 0) { $saved[$line.Substring(0, $i)] = $line.Substring($i + 1) }
        }
    }
    return $saved
}

function Get-DetectedFolders {
    <# The folders to suggest: last time's, else the emulators', else nothing. #>
    $saved = Get-SavedFolders
    $c = Get-FolderCandidates $env:APPDATA $env:USERPROFILE
    $exists = { param($p) Test-Path -LiteralPath $p -PathType Container }
    $hasNca = { param($p) (Test-Path -LiteralPath $p -PathType Container) -and @(Get-ChildItem -LiteralPath $p -Filter '*.nca' -ErrorAction SilentlyContinue).Count -gt 0 }
    $keys = $null; $firmware = $null; $game = $null
    if ($saved.ContainsKey('keys')) { $keys = $saved['keys'] } else { $keys = Resolve-FirstExisting ($c.Keys | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'prod.keys') }) $exists }
    # (an emulator's firmware folder only when it has one: the firmware is optional)
    if ($saved.ContainsKey('firmware')) { $firmware = $saved['firmware'] } else { $firmware = Resolve-FirstExisting $c.Firmware $hasNca }
    if ($saved.ContainsKey('game')) { $game = $saved['game'] } else { $game = Resolve-FirstExisting $c.Game $exists }
    return @{ Game = $game; Keys = $keys; Firmware = $firmware }
}

function Get-UpdateBuildAnswers {
    <# The last build's folders, for the build after an update. One that is not there any more is left out: a game
       already set up needs none of them, and build_game.py names the folder itself when a step still needs it.
       (It used to stop the update with "Open Setup", which the launcher has no way to open: issue #340.) #>
    $folders = Get-DetectedFolders
    # (-Game / -Keys with -BuildAfterUpdate: the folder the launcher just asked for, the build having stopped for want
    # of it - build_game.py's __OPENSMASH_NEED_FOLDER__ line)
    if ($Game) { $folders.Game = $Game }
    if ($Keys) { $folders.Keys = $Keys }
    $there = { param($p) if ($p -and (Test-Path -LiteralPath $p -PathType Container)) { $p } else { $null } }
    return @{ Game = (& $there $folders.Game); Keys = (& $there $folders.Keys); Firmware = (& $there $folders.Firmware) }
}

function Test-KeysFolder {
    param([string]$Folder)
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder -PathType Container)) { return @{ Ok = $false; Text = 'Choose the folder with prod.keys and title.keys.' } }
    # (IO.Path, not Join-Path, for a chosen folder: on \\?\D:\games Windows PowerShell's Join-Path throws 'the value of argument "drive" is null')
    $prod = Test-Path -LiteralPath ([IO.Path]::Combine($Folder, 'prod.keys'))
    $title = Test-Path -LiteralPath ([IO.Path]::Combine($Folder, 'title.keys'))
    if (-not $prod) { return @{ Ok = $false; Text = 'There is no prod.keys here.' } }
    if (-not $title) { return @{ Ok = $true; Text = 'prod.keys found; no title.keys (needed for games bought from the eShop).' } }
    return @{ Ok = $true; Text = 'prod.keys and title.keys found.' }
}

function Test-FirmwareFolder {
    <# The firmware is optional (only for the fonts): none is fine, and the game uses the open fonts. #>
    param([string]$Folder)
    if (-not $Folder) { return @{ Ok = $true; Text = "None: the game uses the open fonts of third_party\fonts_open, without Chinese, Japanese or Korean text. Your firmware gives your console's own fonts." } }
    if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { return @{ Ok = $false; Text = 'Choose the folder with your firmware (a few hundred .nca files), or leave this empty.' } }
    $n = @(Get-ChildItem -LiteralPath $Folder -Filter '*.nca' -ErrorAction SilentlyContinue).Count
    if ($n -eq 0) { return @{ Ok = $false; Text = 'There are no .nca files here.' } }
    return @{ Ok = $true; Text = "$n .nca files (the game's fonts are taken out of them)." }
}

function Test-GameFolder {
    <# What tools\gamefiles.py finds in the folder, with the keys. #>
    param([string]$Folder, [string]$KeysFolder)
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder -PathType Container)) { return @{ Ok = $false; Text = 'Choose the folder with your game files.' } }
    if (-not $KeysFolder -or -not (Test-Path -LiteralPath ([IO.Path]::Combine($KeysFolder, 'prod.keys')))) { return @{ Ok = $false; Text = 'The keys folder is needed to read the game files.' } }
    $r = Get-PythonOutput @((Join-Path $Root 'tools\gamefiles.py'), (ConvertTo-FolderArgument $Folder), '--keys', (ConvertTo-FolderArgument $KeysFolder), '--json')
    try {
        $scan = $r.Output | ConvertFrom-Json
    } catch {
        return @{ Ok = $false; Text = ('Could not read the folder: ' + ($r.Output -split "`n" | Select-Object -Last 1)) }
    }
    $lines = @($scan.summary)
    if (Test-Path -LiteralPath ([IO.Path]::Combine($Folder, 'romfs.bin'))) { $lines += 'romfs.bin found (the game data, used as it is).' }
    if ($scan.program) { return @{ Ok = $true; Text = ($lines -join ' ') } }
    return @{ Ok = $false; Text = ((@("Problem: $($scan.problem)") + $lines) -join ' ') }   # (the problem first: two lines show)
}

function Show-Wizard {
    <# The setup window: three folders with what was found in each, the online name, the options.
       Returns @{Game; Keys; Firmware; OnlineName; Shaders; Shortcut; Firewall}, or $null if cancelled. #>
    param([hashtable]$Detected, [string]$DefaultName)
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [Windows.Forms.Application]::EnableVisualStyles()

    $form = New-Object Windows.Forms.Form
    $form.Text = 'OpenSmash setup'
    $form.AutoScaleMode = [Windows.Forms.AutoScaleMode]::Dpi
    $form.AutoScaleDimensions = New-Object Drawing.SizeF(96, 96)
    $form.ClientSize = New-Object Drawing.Size(760, 560)
    $form.FormBorderStyle = [Windows.Forms.FormBorderStyle]::FixedDialog
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.StartPosition = [Windows.Forms.FormStartPosition]::CenterScreen
    $form.Font = New-Object Drawing.Font('Segoe UI', 9.75)
    $ico = Join-Path $Root 'media\opensmash.ico'
    if (Test-Path -LiteralPath $ico) { $form.Icon = New-Object Drawing.Icon($ico) }

    $intro = New-Object Windows.Forms.Label
    $intro.Text = 'Where are your game files? Folders found on this PC are filled in; change any of them with Browse. Each line below a folder says what was found in it.'
    $intro.Location = New-Object Drawing.Point(16, 12)
    $intro.Size = New-Object Drawing.Size(728, 40)
    $form.Controls.Add($intro)

    $rows = @{}
    $y = 58
    foreach ($spec in @(
        @{ Key = 'Game'; Title = 'Game files'; Hint = "yuzu's or Ryujinx's game folder, or yours: the game (.xci/.nsp/.nca), its 13.0.5 update, DLC" },
        @{ Key = 'Keys'; Title = 'Keys'; Hint = "The folder with prod.keys and title.keys" },
        @{ Key = 'Firmware'; Title = 'Firmware'; Hint = "Optional: its .nca files give the console's own fonts (with Chinese, Japanese and Korean text)" }
    )) {
        $title = New-Object Windows.Forms.Label
        $title.Text = "$($spec.Title):  $($spec.Hint)"
        $title.Location = New-Object Drawing.Point(16, $y)
        $title.Size = New-Object Drawing.Size(728, 20)
        $title.Font = New-Object Drawing.Font('Segoe UI', 9.75, [Drawing.FontStyle]::Bold)
        $form.Controls.Add($title)
        $box = New-Object Windows.Forms.TextBox
        $box.Location = New-Object Drawing.Point(16, ($y + 24))
        $box.Size = New-Object Drawing.Size(620, 26)
        $box.Text = [string]$Detected[$spec.Key]
        $form.Controls.Add($box)
        $browse = New-Object Windows.Forms.Button
        $browse.Text = 'Browse...'
        $browse.Location = New-Object Drawing.Point(644, ($y + 22))
        $browse.Size = New-Object Drawing.Size(100, 29)
        $form.Controls.Add($browse)
        $status = New-Object Windows.Forms.Label
        $status.Location = New-Object Drawing.Point(16, ($y + 54))
        $status.Size = New-Object Drawing.Size(728, 40)
        $status.ForeColor = [Drawing.Color]::DimGray
        $form.Controls.Add($status)
        $rows[$spec.Key] = @{ Box = $box; Status = $status; Browse = $browse }
        $y += 100
    }

    $nameLabel = New-Object Windows.Forms.Label
    $nameLabel.Text = 'Your online name (what other players see; kept in online_name.txt):'
    $nameLabel.Location = New-Object Drawing.Point(16, $y)
    $nameLabel.Size = New-Object Drawing.Size(500, 20)
    $form.Controls.Add($nameLabel)
    $nameBox = New-Object Windows.Forms.TextBox
    $nameBox.Location = New-Object Drawing.Point(520, ($y - 2))
    $nameBox.Size = New-Object Drawing.Size(224, 26)
    $nameBox.Text = $DefaultName
    $nameBox.MaxLength = 32
    $form.Controls.Add($nameBox)
    $y += 36

    $checks = @{}
    foreach ($spec in @(
        @{ Key = 'Shortcut'; Text = 'Make a desktop shortcut'; On = $true },
        @{ Key = 'Firewall'; Text = 'Allow the game through Windows Firewall now (asks for administrator rights once; needed for playing online)'; On = $true }
    )) {
        $cb = New-Object Windows.Forms.CheckBox
        $cb.Text = $spec.Text
        $cb.Checked = $spec.On
        $cb.Location = New-Object Drawing.Point(16, $y)
        $cb.Size = New-Object Drawing.Size(728, 24)
        $form.Controls.Add($cb)
        $checks[$spec.Key] = $cb
        $y += 28
    }

    $note = New-Object Windows.Forms.Label
    $note.Text = 'Then the game is built: about 10 minutes on a PC with 6 cores, longer on a slower one. If it stops, run OpenSmash.exe again: it carries on where it stopped.'
    $note.Location = New-Object Drawing.Point(16, ($y + 4))
    $note.Size = New-Object Drawing.Size(728, 40)
    $form.Controls.Add($note)

    $check = New-Object Windows.Forms.Button
    $check.Text = 'Check files'
    $check.Location = New-Object Drawing.Point(16, 516)
    $check.Size = New-Object Drawing.Size(120, 32)
    $form.Controls.Add($check)
    $ok = New-Object Windows.Forms.Button
    $ok.Text = 'Set up and build'
    $ok.Location = New-Object Drawing.Point(488, 516)
    $ok.Size = New-Object Drawing.Size(150, 32)
    $form.Controls.Add($ok)
    $cancel = New-Object Windows.Forms.Button
    $cancel.Text = 'Cancel'
    $cancel.Location = New-Object Drawing.Point(644, 516)
    $cancel.Size = New-Object Drawing.Size(100, 32)
    $cancel.DialogResult = [Windows.Forms.DialogResult]::Cancel
    $form.Controls.Add($cancel)
    $form.CancelButton = $cancel

    $results = @{}
    $refresh = {
        foreach ($k in @('Keys', 'Firmware', 'Game')) { $rows[$k].Status.Text = 'Checking...' }
        $form.Refresh()
        $results['Keys'] = Test-KeysFolder $rows['Keys'].Box.Text.Trim().Trim('"')
        $results['Firmware'] = Test-FirmwareFolder $rows['Firmware'].Box.Text.Trim().Trim('"')
        $results['Game'] = Test-GameFolder $rows['Game'].Box.Text.Trim().Trim('"') $rows['Keys'].Box.Text.Trim().Trim('"')
        foreach ($k in @('Keys', 'Firmware', 'Game')) {
            $rows[$k].Status.Text = $results[$k].Text
            if ($results[$k].Ok) { $rows[$k].Status.ForeColor = [Drawing.Color]::DarkGreen } else { $rows[$k].Status.ForeColor = [Drawing.Color]::Firebrick }
        }
    }
    foreach ($k in @('Game', 'Keys', 'Firmware')) {
        $row = $rows[$k]
        $row.Browse.Add_Click({
            $dlg = New-Object Windows.Forms.FolderBrowserDialog
            $dlg.Description = "Choose the folder"
            if ($row.Box.Text -and (Test-Path -LiteralPath $row.Box.Text)) { $dlg.SelectedPath = $row.Box.Text }
            if ($dlg.ShowDialog($form) -eq [Windows.Forms.DialogResult]::OK) { $row.Box.Text = $dlg.SelectedPath; & $refresh }
        }.GetNewClosure())
    }
    $check.Add_Click({ & $refresh })
    $ok.Add_Click({
        & $refresh
        $bad = @()
        foreach ($k in @('Game', 'Keys', 'Firmware')) { if (-not $results[$k].Ok) { $bad += $k } }
        if ($bad.Count -gt 0) {
            [Windows.Forms.MessageBox]::Show($form, "Please fix: $($bad -join ', ') (see the line under each folder).", 'OpenSmash setup', 'OK', 'Warning') | Out-Null
            return
        }
        if (-not $nameBox.Text.Trim()) { $nameBox.Text = $DefaultName }
        $form.DialogResult = [Windows.Forms.DialogResult]::OK
        $form.Close()
    })
    $form.Add_Shown({ $form.Activate(); & $refresh })
    if ($Script:WizardSnapshot) {   # (for checking the window without a person: save a picture of it, then accept it)
        $timer = New-Object Windows.Forms.Timer
        $timer.Interval = 1500
        $timer.Add_Tick({
            $timer.Stop()
            $bmp = New-Object Drawing.Bitmap($form.Width, $form.Height)
            $form.DrawToBitmap($bmp, (New-Object Drawing.Rectangle(0, 0, $form.Width, $form.Height)))
            $bmp.Save($Script:WizardSnapshot, [Drawing.Imaging.ImageFormat]::Png)
            $form.DialogResult = [Windows.Forms.DialogResult]::OK
            $form.Close()
        })
        $timer.Start()
    }

    if ($form.ShowDialog() -ne [Windows.Forms.DialogResult]::OK) { return $null }
    return @{
        Game = $rows['Game'].Box.Text.Trim().Trim('"'); Keys = $rows['Keys'].Box.Text.Trim().Trim('"'); Firmware = $rows['Firmware'].Box.Text.Trim().Trim('"')
        OnlineName = $nameBox.Text.Trim(); Shortcut = $checks['Shortcut'].Checked; Firewall = $checks['Firewall'].Checked
    }
}

function Read-Answers {
    <# The same questions in this window, for -NoWizard. #>
    param([hashtable]$Detected, [string]$DefaultName)
    $answers = @{}
    foreach ($spec in @(@{ Key = 'Game'; Q = 'Folder with your game files' }, @{ Key = 'Keys'; Q = 'Folder with prod.keys and title.keys' }, @{ Key = 'Firmware'; Q = "Folder with your firmware's .nca files (optional; none: the open fonts)" })) {
        $default = [string]$Detected[$spec.Key]
        if ($spec.Key -eq 'Firmware') {
            Write-Host "The firmware is optional: the game takes your console's own fonts from it, with Chinese, Japanese and Korean text. Without it the game uses the open fonts of third_party\fonts_open: Latin text in Open Sans, the button icons from yuzu's icon font, no Chinese, Japanese or Korean text. Fights are the same."
        }
        while ($true) {
            $prompt = $spec.Q
            if ($default) { $prompt += " [$default]" } elseif ($spec.Key -eq 'Firmware') { $prompt += ' [none]' }
            $a = (Read-Host $prompt).Trim().Trim('"')
            if (-not $a) { $a = $default }
            if ($spec.Key -eq 'Firmware' -and $a -eq 'none') { $a = '' }
            $r = switch ($spec.Key) { 'Keys' { Test-KeysFolder $a } 'Firmware' { Test-FirmwareFolder $a } default { Test-GameFolder $a $answers['Keys'] } }
            Write-Host "  $($r.Text)"
            if ($r.Ok) { $answers[$spec.Key] = $a; break }
        }
    }
    $n = (Read-Host "Your online name [$DefaultName]").Trim()
    if (-not $n) { $n = $DefaultName }
    $answers['OnlineName'] = $n
    $answers['Shortcut'] = ((Read-Host 'Put a shortcut on the desktop? [Y/n]').Trim() -notmatch '^n')
    $answers['Firewall'] = ((Read-Host 'Allow the game through Windows Firewall (asks for administrator rights)? [Y/n]').Trim() -notmatch '^n')
    return $answers
}

function Test-GameFilesFirst {
    <# (0.6.4) The folders the OpenSmash window handed over, read as soon as Python is there and before anything else is
       downloaded: many setups stop at step 7 because the game's update is 13.0.4, another one or missing. (The compiler, 576 MB,
       already waits for step 9 when its license was accepted in the window, but not when step 4 has to ask.) A folder that
       will not do ends the setup now, as step 7: its words, its place in the launcher's list and in the reports. #>
    $Script:GameFilesFirst = $null
    if ($DryRun -or -not $NoWizard -or -not $ScriptBound.ContainsKey('Game') -or -not $ScriptBound.ContainsKey('Keys')) { return }
    $r = Test-KeysFolder $Keys
    if ($r.Ok) { $r = Test-GameFolder $Game $Keys }
    if (-not $r.Ok) { $null = Step-GameFiles; return }   # (which throws it; a folder that reads now after all goes on)
    $Script:GameFilesFirst = $r   # (step 7 need not read the folder again)
    Write-Info 'your game files were read: they are what OpenSmash needs'
}

function Step-GameFiles {
    Write-Step '[7/10] Your game files'
    $detected = Get-DetectedFolders
    if ($Game) { $detected.Game = $Game }
    if ($Keys) { $detected.Keys = $Keys }
    if ($Firmware) { $detected.Firmware = $Firmware }
    if ($NoFirmware) { $detected.Firmware = $null }
    foreach ($k in @('Game', 'Keys', 'Firmware')) {
        if ($detected[$k]) { Write-Info "$($k.ToLower()): $($detected[$k])" } elseif ($k -eq 'Firmware') { Write-Info 'firmware: none (optional: without it the game uses the open fonts of third_party\fonts_open)' } else { Write-Info "$($k.ToLower()): not found on this PC (to be chosen)" }
    }
    $nameFile = Get-ConfigPath $Root 'online_name.txt'
    $default = $OnlineName
    if (-not $default -and (Test-Path -LiteralPath $nameFile)) { $default = ([IO.File]::ReadAllText($nameFile)).Trim() }
    if (-not $default) { $default = 'Player' + (Get-Random -Minimum 1000 -Maximum 9999) }
    # The OpenSmash window already asked. -NoWizard with -Game and -Keys uses those answers and does not open this window or ask in the console.
    if ($NoWizard -and $ScriptBound.ContainsKey('Game') -and $ScriptBound.ContainsKey('Keys')) {
        $fw = if ($NoFirmware -or -not $Firmware) { '' } else { $Firmware }
        foreach ($pair in @(
            @{ Name = 'keys'; Result = (Test-KeysFolder $Keys) },
            @{ Name = 'firmware'; Result = (Test-FirmwareFolder $fw) },
            @{ Name = 'game'; Result = $(if ($Script:GameFilesFirst) { $Script:GameFilesFirst } else { Test-GameFolder $Game $Keys }) }
        )) {
            Write-Info "$($pair.Name): $($pair.Result.Text)"
            if ($pair.Name -eq 'firmware' -and -not $pair.Result.Ok) {
                # (optional: a wrong folder is none, it does not stop the setup)
                Write-Info 'The firmware is optional: going on without it, with the open fonts (no Chinese, Japanese or Korean text; fights are the same).'
                $fw = ''
                continue
            }
            if (-not $pair.Result.Ok -and -not $DryRun) { throw $pair.Result.Text }
        }
        if (-not $DryRun -and $default -and -not (Test-Path -LiteralPath $nameFile)) { [IO.File]::WriteAllText($nameFile, $default + "`r`n") }
        Write-Info "online name: $default"
        return @{ Game = $Game; Keys = $Keys; Firmware = $fw; OnlineName = $default; Shortcut = [bool]$Shortcut; Firewall = [bool]$Firewall; Shaders = [bool]$Shaders }
    }
    if ($DryRun) {
        if ($detected.Game -and $detected.Keys) { Write-Info ('game folder check: ' + (Test-GameFolder $detected.Game $detected.Keys).Text) }
        Write-Would "open the setup window with these folders and the online name '$default', then build with the answers"
        return @{ Game = $detected.Game; Keys = $detected.Keys; Firmware = $detected.Firmware; OnlineName = $default; Shortcut = $true; Firewall = $false; Shaders = $false }
    }
    $answers = $null
    if (-not $NoWizard) {
        try { $answers = Show-Wizard $detected $default } catch { Write-Warn "the setup window could not open ($($_.Exception.Message)); asking here instead"; $NoWizard = $true }
        if (-not $NoWizard -and -not $answers) { throw 'Cancelled. Run OpenSmash.exe again when you are ready.' }
    }
    if ($NoWizard) { $answers = Read-Answers $detected $default }
    if (($answers.OnlineName -and $answers.OnlineName -ne $default) -or -not (Test-Path -LiteralPath $nameFile)) {
        [IO.File]::WriteAllText($nameFile, $answers.OnlineName + "`r`n")
    }
    Write-Info "online name: $($answers.OnlineName)"
    return $answers
}

# ---- step 8: shortcut and firewall -----------------------------------------------------------------------
function Get-DesktopFolder {
    return [Environment]::GetFolderPath('Desktop')
}

function Get-ProgramsFolder {
    return [Environment]::GetFolderPath('Programs')
}

function Test-FirewallRule {
    <# Whether the rule is there for this folder's ssbu.exe (another OpenSmash folder has its own). #>
    param([string]$Exe)
    foreach ($r in @(Get-NetFirewallRule -DisplayName $FirewallRuleName -ErrorAction SilentlyContinue)) {
        $f = $r | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue
        if ($f -and $f.Program -ieq $Exe) { return $true }
    }
    return $false
}

function Step-Extras {
    param([hashtable]$Answers)
    Write-Step '[8/10] Shortcut and firewall'
    # OpenSmash-Launcher (the launcher) and OpenSmash-Ultimate (--play: the game without the launcher), both with
    # OpenSmash's icon; an older OpenSmash / Play SSBU shortcut on the desktop to this folder's exe is replaced. Both on
    # the desktop and in the Start menu's OpenSmash folder.
    $desk = Get-DesktopFolder
    $programs = Get-ProgramsFolder
    $places = @(if ($desk) { $desk }) + @(if ($programs) { "$programs\OpenSmash" })   # (no Join-Path: it stops on a drive that is not there)
    $launcher = Join-Path $Root 'OpenSmash.exe'
    $shortcuts = @(
        @{ Name = 'OpenSmash-Launcher.lnk'; Args = ''; What = 'OpenSmash launcher: play, settings and mods' },
        @{ Name = 'OpenSmash-Ultimate.lnk'; Args = '--play'; What = 'Super Smash Bros. Ultimate (OpenSmash), without the launcher' }
    )
    if (-not $Answers.Shortcut) {
        Write-Info 'shortcut: not wanted'
    } elseif ($DryRun) {
        Write-Would "put OpenSmash-Launcher and OpenSmash-Ultimate on the desktop and in the Start menu, pointing at OpenSmash.exe"
    } else {
        # (a shortcut is a convenience: one that Windows does not let be made never stops the setup. 0.6.4 stopped on a desktop it
        # could not write to)
        $ws = $null
        try { $ws = New-Object -ComObject WScript.Shell } catch { Write-Warn "no shortcut could be made ($($_.Exception.Message)): start OpenSmash with $launcher" }
        if (-not $ws) { $places = @() }
        foreach ($old in @('OpenSmash.lnk', 'Play SSBU.lnk')) {
            $p = "$desk\$old"
            try {
                if ($desk -and $ws -and (Test-Path -LiteralPath $p) -and ($ws.CreateShortcut($p).TargetPath -ieq $launcher)) { Remove-Item -LiteralPath $p -Force }
            } catch { }
        }
        foreach ($place in $places) {
            foreach ($sc in $shortcuts) {
                $lnk = "$place\$($sc.Name)"
                try {
                    if (-not (Test-Path -LiteralPath $place)) { [void](New-Item -ItemType Directory -Force -Path $place) }
                    if (Test-Path -LiteralPath $lnk) { Write-Info "shortcut: already there ($lnk)"; continue }
                    $s = $ws.CreateShortcut($lnk)
                    $s.TargetPath = $launcher
                    $s.Arguments = $sc.Args
                    $s.WorkingDirectory = $Root
                    $s.IconLocation = $launcher + ',0'
                    $s.Description = $sc.What
                    $s.Save()
                    Write-Info "shortcut: $lnk"
                } catch {
                    Write-Warn "the shortcut $lnk could not be made ($($_.Exception.Message)): the setup goes on without it. OpenSmash starts with $launcher"
                }
            }
        }
    }
    $exe = Join-Path $Root 'build\ssbu.exe'
    if (-not $Answers.Firewall) {
        Write-Info 'firewall rule: not wanted (Windows will ask the first time the game goes online)'
    } elseif (Test-FirewallRule $exe) {
        Write-Info "firewall rule: already there ($FirewallRuleName)"
    } elseif ($DryRun) {
        Write-Would "add the firewall rule '$FirewallRuleName' for $exe, with administrator rights"
    } else {
        $cmd = Get-FirewallRuleCommand $exe $FirewallRuleName
        Write-Info 'adding the firewall rule: Windows now asks for administrator rights'
        try {
            $p = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cmd)
            if ($p.ExitCode -eq 0) { Write-Info "firewall rule: $FirewallRuleName" } else { Write-Warn "the firewall rule could not be added (code $($p.ExitCode)); Windows will ask the first time the game goes online" }
        } catch {
            Write-Warn 'no administrator rights given: Windows will ask the first time the game goes online'
        }
    }
}

# ---- step 9: the build ---------------------------------------------------------------------------------------
function Invoke-PluginBuild {
    <# The plugins built into the game, and their check in it (tools\skyline.py build). #>
    $sky = @((Join-Path $Root 'tools\skyline.py'), 'build')
    if ($Jobs) { $sky += @('--jobs', "$Jobs") }
    $code = Invoke-Python $sky
    if ($code -eq 46) { throw $SmartAppControlAdvice }   # (POLICY: Windows' application control)
    if ($code -eq 44) { throw $AntivirusAdvice }   # (tools\again.py VIRUS: the game was built, but it is not allowed to start)
    if ($code -ne 0) { Write-Warn 'building the plugins in stopped (see above); the game itself is built' }
}

$AntivirusAdvice = 'An antivirus blocked a file of OpenSmash (the message above names it). If you trust OpenSmash, restore the file in the antivirus''s protection history (Windows Security > Virus & threat protection > Protection history), then set up again: it carries on where it stopped.'

function Assert-GameStillThere {
    <# The program that was just built, taken away again: that is an antivirus. Said here, not after the shaders. #>
    if (-not (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu.exe') -PathType Leaf)) {
        Write-Host 'ERROR: An antivirus blocked build\ssbu.exe (the game was built, and its program was taken away).' -ForegroundColor Red
        throw $AntivirusAdvice
    }
}

function Step-Build {
    param([hashtable]$Answers)
    Write-Step '[9/10] Build the game'
    $build = @((Join-Path $Root 'tools\build_game.py'))
    if ($Answers.Game) { $build += @('--game', (ConvertTo-FolderArgument $Answers.Game)) }   # (none: the update's build, whose saved folder is gone)
    if ($Answers.Keys) { $build += @('--keys', (ConvertTo-FolderArgument $Answers.Keys)) }
    if ($Answers.Firmware) { $build += @('--firmware', (ConvertTo-FolderArgument $Answers.Firmware)) } else { $build += '--no-firmware' }   # (none: the open fonts)
    if ($Jobs) { $build += @('--jobs', "$Jobs") }
    if ($SkipBuild) { $build += '--prepare-only' }
    # the standard Skyline plugins are fetched and listed BEFORE the game is built (build_game.py plugins_first), so main's
    # C is written once with their hooks in it: about 1 minute of plugin build after the game instead of 16.
    # SSBU_PLUGINS_FIRST=0: after the build, as before.
    $build += '--std-plugins'
    $buildStart = Get-Date
    $checkOpen = Join-Path $Root 'dump\skyline\check_open.txt'   # (tools\skyline.py CHECK_OPEN)
    # (v0.5.0) the game as a library of its own (ssbu_game.dll), and for an install of a release (the launcher names its
    # tag in OPENSMASH_RELEASE_TAG) the release's prebuilt runtime in place of the one built here (tools/runtime_fetch.py),
    # so a runtime fix of a later release needs no compile of the game. The library also without a tag (this script run by
    # hand, a ZIP of main, GitHub not answering the launcher in time): one ssbu.exe with the game in it takes 1.04 GB, never
    # stored compressed, against 0.32 GB
    $build += '--game-dll'
    $releaseTag = [string]$env:OPENSMASH_RELEASE_TAG
    $release = $releaseTag -match '^v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$'
    # (test/os-opt) a test build (tools\test_build.txt): its runtime is the one compiled here from these sources -
    # never a release's prebuilt one (tools/runtime_fetch.py refuses too)
    $testBuild = Test-Path -LiteralPath (Join-Path $Root 'tools\test_build.txt')
    if ($testBuild) { $env:SSBU_PREBUILT_RUNTIME = '0' }
    if ($BuildAfterUpdate) { $build += '--no-input' }   # (the launcher's: nobody to answer a folder question there)
    if ($DryRun) { Write-Would ('run: ' + ($Script:Python -join ' ') + ' ' + ($build -join ' ')); return $false }
    # (an update of the mod manager or other tools only: the game is as it was, no build - its own check. The
    # build is the program and its game library: a program without the library - a build whose library link failed -
    # does not start, so that is a build to run again, not one to skip)
    if (-not $Rebuild -and -not $SkipBuild -and (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu.exe')) -and
        (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu_game.dll')) -and
        (Invoke-Python @((Join-Path $Root 'tools\skyline.py'), 'uptodate')) -eq 0) {
        Write-Info 'nothing that goes into the game changed: no build'
        # (the launcher or the PC was closed between the game's link and the end of the plugins' check: made now)
        if (Test-Path -LiteralPath $checkOpen) {
            Write-Info "the plugins' check was stopped before its end: it is made again"
            Invoke-PluginBuild
        }
        # (DLC put in the game folder since the last build: build_game.py's step 7 reads it, quickly and without a
        # build, since the game reads its DLC list when it starts. Once a build had found none, nothing ran step 7
        # again: issue #340. Not being able to read it leaves the game as it was.)
        if ($Answers.Game) {
            Write-Info 'the game folder is read again, for DLC added since the last build'
            if ((Invoke-Python ($build + '--prepare-only')) -ne 0) {
                Write-Warn 'the game folder could not be read again (see above): DLC added since the last build is not turned on yet; the game is as it was'
            }
        }
        # (the online files beside the program - Discord's; Epic Online Services' too before 0.5.0 - on every update,
        # built or not: a fetch that failed at the last build was otherwise never tried again, issue #389. Nothing is
        # downloaded when they are current.)
        if ((Invoke-Python @((Join-Path $Root 'tools\online_files.py'), (Join-Path $Root 'build'))) -ne 0) {
            Write-Warn 'the Discord files could not be fetched (see above): no Discord sign-in in the game until they are; Play in the launcher tries again'
        }
        # (SSBU_COMPACT or "Save disk space": the objects and the compiler stored compressed, as after a build -
        # tools\compact.py, files already compressed are skipped; never a reason to fail the update)
        $null = Invoke-Python @((Join-Path $Root 'tools\compact.py'), '--setting')
        return $true
    }
    if ($SkipBuild) { Write-Info 'the program, fonts, data, DLC and fighters; not the build itself (-SkipBuild)' }
    else { Write-Info 'the program, fonts, data, DLC and fighters, then the build and the shaders: about 10 minutes on a PC with 6 cores, longer on a slower one' }
    # (the second: the launcher asked. The third: they were accepted when the compiler was set up here, as Repair-CompilerForUpdate goes by;
    # 0.6.5 asked again after a compiler folder left half deleted, and a no then stopped every update)
    if ($Script:CompilerLater -or ($BuildAfterUpdate -and ($AcceptLicense -or (Get-CompilerRepairEvidence $Root)))) { $build += '--accept-license' }
    # (before the build, not after: the game is current from its link on, and build_game.py goes on for some time after that)
    if (-not $SkipBuild) { $null = New-Item -ItemType File -Path $checkOpen -Force -ErrorAction SilentlyContinue }   # (tools\skyline.py build takes it away at its end)
    $code = Invoke-Python $build
    if ($code -eq 3 -and $Script:CompilerLater) {   # (build_game.py COMPILER_FAILED: the other ways, as before the build)
        Write-Warn 'the compiler could not be set up in the background (see above): trying again now'
        $Script:CompilerNow = $true
        Step-Compiler | Out-Host   # (nothing of it into this function's own result)
        $code = Invoke-Python $build
    }
    if ($code -ne 0) { throw 'The build stopped (the message above says why). Fix that, then run OpenSmash.exe again: it carries on where it stopped.' }
    if ($SkipBuild) { return $false }
    if ($release -and -not $testBuild -and (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu_game.dll'))) {
        if ((Invoke-Python @((Join-Path $Root 'tools\runtime_fetch.py'), $releaseTag)) -ne 0) {
            Write-Warn "the prebuilt runtime of $releaseTag could not be put in place (see above): the runtime built here stays"
        }
    }
    # the community's Skyline plugins that mods need (ARCropolis, Smashline 2, One Slot Effects, nro_hook),
    # from their own releases (tools\std_plugins.py checks each), then built into the game with the mods' own
    Write-Info 'the standard Skyline plugins: fetched from their releases and built in (tools\std_plugins.py, tools\skyline.py)'
    Write-Warn 'building the plugins into the game can take a while: do not start the game until this window says Done'
    $stamp = Join-Path $Root 'dump\skyline\plugins_first.txt'
    $fetched = (Test-Path -LiteralPath $stamp) -and ((Get-Item -LiteralPath $stamp).LastWriteTime -ge $buildStart)
    if ($fetched) { Write-Info 'the plugins were fetched before the build: only their check in the game is left' }
    if (-not $fetched -and (Invoke-Python @((Join-Path $Root 'tools\std_plugins.py'), 'fetch')) -ne 0) {
        Write-Warn 'the plugins could not be fetched (see above): mods that need them will not work until this runs again'
    } else {
        Invoke-PluginBuild
    }
    return $true
}

function Step-StaleShaders {
    <# After a build, or none needed: prepared shaders under other SPIR-V names than the built game reads (a change
       of SHADER_CACHE_SPV_VERSION or of glslang, in this update or one before) lose dump\shadercache\complete.txt,
       so the launcher offers Prepare Shaders again (tools\shader_aot.py forget_stale_marker). #>
    Invoke-Python @((Join-Path $Root 'tools\shader_aot.py'), '--forget-stale') | Out-Null
}

function Get-CompilerRepairEvidence {
    <# What shows that the compiler without Visual Studio was set up in this folder (so Microsoft's license terms were
       accepted here), or $null: deps\msvc's record, deps\llvm's, either folder, install.log's "Done ... in deps\llvm and
       deps\msvc" line. #>
    param([string]$Dir)
    foreach ($f in @('deps\msvc\windowsmash.json', 'deps\llvm\windowsmash.json')) {
        if (Test-Path -LiteralPath (Join-Path $Dir $f) -PathType Leaf) { return $f }
    }
    foreach ($d in @('deps\msvc', 'deps\llvm')) {
        if (Test-Path -LiteralPath (Join-Path $Dir $d) -PathType Container) { return $d }
    }
    $log = Join-Path $Dir 'install.log'
    if ((Test-Path -LiteralPath $log -PathType Leaf) -and (Select-String -LiteralPath $log -SimpleMatch -Quiet -Pattern 'MB in deps\llvm and deps\msvc')) {
        return 'install.log'
    }
    return $null
}

function Get-CompilerFilesMissing {
    <# For the log: which of the files the compiler without Visual Studio is checked by are not there. #>
    param([string]$Dir)
    $out = @()
    foreach ($f in @('deps\llvm\windowsmash.json', 'deps\llvm\bin\clang-cl.exe', 'deps\llvm\bin\lld-link.exe', 'deps\msvc\windowsmash.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $Dir $f) -PathType Leaf)) { $out += $f }
    }
    return $out
}

function Repair-CompilerForUpdate {
    <# (#639, #651) The update's build found the compiler not working, in installs that had built the game minutes
       before: deps\llvm's clang-cl.exe gone ("No compiler (clang-cl.exe) was found"; an antivirus that removed it, most
       likely), or a file of deps\msvc that could not be opened. Where the portable compiler was set up here (deps\msvc
       has its record: Microsoft's license terms were accepted then, so nothing is asked now), tools\msvc_deps.py
       install puts back what is missing and tries a test program; a file it could not open may be free again by then.
       Then the update's check runs once more. $true when that is worth doing. SSBU_UPDATE_COMPILER_REPAIR=0: not tried
       (as v0.5.4: the update stopped at once). #>
    param([string]$Output)
    if ($env:SSBU_UPDATE_COMPILER_REPAIR -eq '0') { return $false }
    if ($env:SSBU_CLANG) { return $false }   # (the player's own compiler: not ours to repair)
    # (F2B74FAB, 0.5.7: deps\msvc's record was gone too - removed with the folders by a build that found the compiler
    # broken, or by an antivirus - so this did not run and the update stopped. Microsoft's terms were accepted here
    # before when either folder's record, either folder, or install.log's "Done ... in deps\llvm and deps\msvc" is there:
    # then they are not asked again. With none of them this PC builds with Visual Studio: not ours to repair.)
    $why = Get-CompilerRepairEvidence $Root
    if (-not $why) { return $false }
    Write-Warn 'the compiler in deps\llvm and deps\msvc did not pass the check: putting back what is missing (tools\msvc_deps.py install)'
    $first = $Output -split "`n" | Where-Object { $_ -match 'ERROR' } | Select-Object -First 1
    if ($first) { Write-Info $first.Trim() }
    Write-Info "set up here before: $why"
    $gone = @(Get-CompilerFilesMissing $Root)
    if ($gone.Count -gt 0) { Write-Info ('missing: ' + (($gone | Select-Object -First 8) -join ', ')) }
    $py = @((Join-Path $Root 'tools\msvc_deps.py'), 'install')
    if ($why -ne 'deps\msvc\windowsmash.json') { $py += '--accept-license' }   # (accepted then; the record would say so)
    if ($DryRun) { Write-Would "run tools\msvc_deps.py $($py[1..($py.Count - 1)] -join ' ')"; return $false }
    $code = Invoke-Python $py
    if ($code -ne 0) { Write-Warn "tools\msvc_deps.py install stopped (code $code, see above)" }
    return $true
}

function Test-SoftCompilerCheck {
    <# (-BuildAfterUpdate) Whether a failed compiler check only warns: a release's update (OPENSMASH_RELEASE_TAG), whose
       build takes the prebuilt runtime, with the game already built here (build\ssbu.exe and build\ssbu_game.dll). #>
    if ($env:SSBU_UPDATE_COMPILER_CHECK -eq 'strict') { return $false }
    if ([string]$env:OPENSMASH_RELEASE_TAG -notmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { return $false }
    if ($env:SSBU_PREBUILT_RUNTIME -eq '0') { return $false }
    return ((Test-Path -LiteralPath (Join-Path $Root 'build\ssbu.exe') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $Root 'build\ssbu_game.dll') -PathType Leaf))
}

function Invoke-UpdateGameBuild {
    Write-Info 'Checking the game build after the source update'
    Step-CheckPc
    Step-Python
    $compiler = Test-Compiler
    if (-not $compiler.Ok -and (Repair-CompilerForUpdate $compiler.Output)) { $compiler = Test-Compiler }
    if (-not $compiler.Ok -and (Test-SoftCompilerCheck)) {
        # (F2B74FAB, 0.5.9: a check that failed on a PC whose game this same compiler had built - a folder with a
        # non-ASCII letter, whose test program's link stopped. A release's update takes its prebuilt runtime and keeps
        # the game library, so it may compile nothing: the build goes on, and if it does need the compiler, its own
        # error says why. SSBU_UPDATE_COMPILER_CHECK=strict: stops here, as 0.5.9.)
        Write-Warn 'the compiler did not pass the check; the update takes the release''s prebuilt runtime, so the build goes on (it stops by itself if it needs the compiler):'
        $first = $compiler.Output -split "`n" | Where-Object { $_ -match 'ERROR|error:' } | Select-Object -First 2
        foreach ($line in $first) { Write-Info $line.Trim() }
        $env:SSBU_COMPILER_CHECK_SOFT = '1'   # (build_game.py's own check: a warning too, no compiler download)
    }
    elseif (-not $compiler.Ok -and $compiler.Output -match 'compiler on this PC is too old') {
        # (an install that follows main, or one with SSBU_CLANG: only a release's update gets a newer compiler by itself, above)
        $how = 'Connect to the internet, open Setup and press Set up and build again: OpenSmash gets a compiler of its own, and the old one can stay.'
        if ($env:SSBU_CLANG) { $how = 'The setting SSBU_CLANG names it: remove that setting, or name a newer compiler, then retry the update.' }
        throw ("The compiler on this PC is too old for this version of OpenSmash, so the update can not be finished and the game " +
               "does not start until this is done. $how`n" + $compiler.Output)
    }
    elseif (-not $compiler.Ok) {
        throw ("The game compiler is not ready. Open Setup to repair the compiler, then retry the update. If an antivirus " +
               "removed or locked files in this folder (deps\llvm, deps\msvc), add the OpenSmash folder as an exclusion first.`n" +
               $compiler.Output)
    }
    Step-Sdl3
    Step-Codecs
    if (-not $DryRun) { Unlock-GameBuild (Join-Path $Root 'build') }   # (0.6.2, U4: the game closed, its files free to link)
    if (Step-Build (Get-UpdateBuildAnswers)) { Step-StaleShaders }
    Write-Host 'The game is current.' -ForegroundColor Green
}

# ---- step 10: shaders --------------------------------------------------------------------------------------------
function Test-PreReleaseLauncherStays {
    <# (0.6.4) Whether the OpenSmash.exe here is a pre-release's of a version newer than the release $Tag: it then stays.
       0.6.4-rc.1's install ended by putting v0.6.3's launcher in its place, as the latest release's. #>
    param([string]$Version, [string]$Tag)
    $v = [regex]::Match($Version, '^(\d+\.\d+\.\d+)-')
    $t = [regex]::Match($Tag, '^v?(\d+\.\d+\.\d+)$')   # (a pre-release's tag: the launcher named it, OPENSMASH_RELEASE_TAG)
    if (-not $v.Success -or -not $t.Success -or $v.Groups[1].Value -eq '0.0.0') { return $false }
    return ([version]$v.Groups[1].Value) -gt ([version]$t.Groups[1].Value)
}

function Test-OlderThanSources {
    <# (0.6.4) Whether $Text (a release's tag, or another version's tools\release_version.txt; '' when it has none, so before
       0.6.4) is older than this folder's sources, which tools\release_version.txt names. An older release's launcher goes by its
       own number and puts its release's files back at its next start, so it is never put here, and an update never writes
       older files over newer ones (tools\launcher_fetch.py has the same). A folder that does not say its version: never. #>
    param([string]$Text)
    $file = Join-Path $Root 'tools\release_version.txt'
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return $false }
    $version = '^\s*v?(\d+\.\d+\.\d+)(?![\d.])'
    $mine = [regex]::Match([IO.File]::ReadAllText($file), $version)
    if (-not $mine.Success) { return $false }
    $other = [regex]::Match($Text, $version)
    return (-not $other.Success) -or (([version]$other.Groups[1].Value) -lt ([version]$mine.Groups[1].Value))
}

function Update-LauncherExe {
    <# OpenSmash.exe never replaced itself: v0.3.0-alpha.1 and alpha.2 have no updater, alpha.3 and later fetch the
       source only, and only a PC with the .NET SDK rebuilds one. So, on a copy that follows the versioned releases,
       an OpenSmash.exe that is not the latest release's is swapped for it here, checked against the SHA-256 published
       beside it. A running exe can be renamed but not overwritten: the old one becomes OpenSmash.exe.old (deleted on
       the next run) and the new one is used from the next start. A copy that follows main gets main's build the same
       way ($MainLauncherTag), so it gets the launcher main's game needs (the account sign-in, #510) without the SDK.
       $true when it was swapped; $Script:LauncherIsRelease says whether OpenSmash.exe is the published one afterwards
       (swapped or already), for -LauncherOnly. #>
    $Script:LauncherIsRelease = $false
    $exe = Join-Path $Root 'OpenSmash.exe'
    $old = "$exe.old"
    if (Test-Path -LiteralPath $old) {
        # the one swapped out last time: deleted once it no longer runs; put back if a swap stopped half-way
        try {
            if (Test-Path -LiteralPath $exe -PathType Leaf) { Remove-Item -LiteralPath $old -Force }
            else { Move-Patiently $old $exe 'OpenSmash.exe' }
        } catch { }
    }
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { return $false }
    if (Test-Path -LiteralPath (Join-Path $Root '.git')) { return $false }   # (a checkout builds its own: tools\build_launcher.ps1)
    # (test/os-opt: a test build's zip carries its own OpenSmash.exe, newer than the latest release: it stays, else
    # the release's launcher would take its place and, at its next update check, put the release's sources back)
    if (Test-Path -LiteralPath (Join-Path $Root 'tools\test_build.txt')) { Write-Info 'launcher: a test build keeps its own OpenSmash.exe'; return $false }
    # A launcher that rebuilds itself after an update (this one, on a PC with the .NET SDK) says so: it is left to that.
    # Older launchers never rebuild, so without the word the release's is put here, SDK or not.
    if ($env:OPENSMASH_LAUNCHER_REBUILDS -eq '1') { return $false }
    $tag = Get-UpdateRef
    if (-not $tag) { Write-Warn "launcher: GitHub did not say which release is the latest ($($Script:UpdateRefProblem)); this one stays"; return $false }
    $here = [string](Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
    if (Test-PreReleaseLauncherStays $here $tag) { Write-Info "launcher: OpenSmash.exe $here is newer than ${tag}'s: it stays"; return $false }
    if ($tag -ne $UpdateBranch -and (Test-OlderThanSources $tag)) { Write-Info "launcher: $tag is older than this folder's files: OpenSmash.exe $here stays"; return $false }
    # following main (or no release yet): main's own build, published as the prerelease $MainLauncherTag
    $label = $tag
    if ($tag -eq $UpdateBranch) { $tag = $MainLauncherTag; $label = $UpdateBranch }
    $base = "https://github.com/$RepoOwner/$RepoName/releases/download/$([uri]::EscapeDataString($tag))"
    $tmp = "$exe.download"
    try {
        $sum = Read-PublishedSha256 (Get-Text "$base/OpenSmash.exe.sha256")
        if (-not $sum) { Write-Warn "launcher: $tag publishes no OpenSmash.exe checksum; this one stays"; return $false }
        if ((Get-Sha256 $exe) -eq $sum) { Write-Info "launcher: OpenSmash.exe is $($label)'s"; $Script:LauncherIsRelease = $true; return $false }
        if ($DryRun) { Write-Would "replace OpenSmash.exe with $($label)'s"; return $false }
        Invoke-Download "$base/OpenSmash.exe" $tmp "the OpenSmash launcher of $label" -Tries $LauncherTries -Seconds $LauncherSeconds
        if (-not (Test-FileSha256 $tmp $sum)) { throw 'its SHA-256 differs from the published one' }
        Move-Patiently $exe $old 'the OpenSmash.exe of before'
        try { Move-Patiently $tmp $exe "$($label)'s OpenSmash.exe" }
        catch { Move-Patiently $old $exe 'the OpenSmash.exe of before'; throw }
        Write-Info "launcher: OpenSmash.exe is now $($label)'s. Close OpenSmash and open it again to use it."
        $Script:LauncherIsRelease = $true
        return $true
    } catch {
        Write-Warn "launcher: OpenSmash.exe could not be updated ($($_.Exception.Message)); the one here stays"
        if (Test-Path -LiteralPath $tmp) { try { Remove-Item -LiteralPath $tmp -Force } catch { } }
        return $false
    }
}

function Update-LauncherCopy {
    <# (0.6.8) The launcher that started this may lie outside the game's folder: the OpenSmash.exe that was downloaded, opened from
       there every time. From 0.6.4 on nothing brought it up to date, and it stayed old at every release. The folder's
       OpenSmash.exe, new by now, is started without a window: it waits until that launcher has closed and takes its place, only
       if it is an older OpenSmash launcher in no game folder, and never with an error (OpenSmash.Core\LauncherCopy.cs). An
       OpenSmash.exe that is not of these files' version may not know the word, so it is not asked. #>
    try {
        if ($DryRun -or $env:SSBU_GUI_INSTALL -ne '1' -or $env:OPENSMASH_LAUNCHER_REBUILDS -eq '1') { return }   # ('1': the folder's own)
        if (Test-Path -LiteralPath (Join-Path $Root '.git')) { return }
        $exe = Join-Path $Root 'OpenSmash.exe'
        $here = (Get-Item -LiteralPath $exe -ErrorAction Stop).VersionInfo
        $version = ([string]$here.ProductVersion -split '\+')[0]
        if (-not $version -or $version -ne ([string](Get-Content -LiteralPath (Join-Path $Root 'tools\release_version.txt') -TotalCount 1 -ErrorAction Stop)).Trim()) { return }
        $id = (Get-CimInstance Win32_Process -Filter "ProcessId=$PID" -ErrorAction Stop).ParentProcessId
        $from = [string](Get-Process -Id $id -ErrorAction Stop).Path
        if (-not $from -or $from -ieq $exe) { return }
        $its = (Get-Item -LiteralPath $from -ErrorAction Stop).VersionInfo
        if ($its.ProductName -ne $here.ProductName -or $its.ProductVersion -eq $here.ProductVersion) { return }
        Start-Process -FilePath $exe -ArgumentList '--replace-copy', "$id" -WorkingDirectory $Root
        Write-Info "launcher: the OpenSmash.exe that was opened is not this folder's; it becomes $version when it is closed"
    } catch { }
}

function Get-ReleaseLauncher {
    # OpenSmash.exe from the release at $Base, checked against the SHA-256 published beside it. Throws when it cannot be had.
    param([string]$Base, [string]$Exe)
    $sum = Read-PublishedSha256 (Invoke-WithRetry { Get-Text "$Base/OpenSmash.exe.sha256" } -Tries $LauncherTries)
    if (-not $sum) { throw 'no checksum published' }
    $tmp = "$Exe.download"
    try {
        Invoke-Download "$Base/OpenSmash.exe" $tmp 'the OpenSmash launcher' -Tries $LauncherTries -Seconds $LauncherSeconds
        if (-not (Test-FileSha256 $tmp $sum)) { throw 'its SHA-256 differs from the published one' }
        Move-Patiently $tmp $Exe 'OpenSmash.exe'
    } finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue } }
    Write-Info 'launcher: OpenSmash.exe downloaded and checked'
}

function Step-Launcher {
    # The OpenSmash launcher (OpenSmash.exe): the one window for playing, settings and mods. A player's folder takes the
    # published one, checked against the SHA-256 beside it, and never builds it: that takes six minutes. Only a git checkout
    # builds its own, with the .NET 8 SDK (tools\build_launcher.ps1). Without it the setup goes on: the game does not need it.
    $exe = Join-Path $Root 'OpenSmash.exe'
    if (Test-Path -LiteralPath $exe) {
        if (-not (Update-LauncherExe)) { Write-Info 'launcher: OpenSmash.exe is here' }
        return
    }
    if ($DryRun) { Write-Would 'build or download OpenSmash.exe (the launcher)'; return }
    if ((Test-Path -LiteralPath (Join-Path $Root '.git')) -and (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        try { & (Join-Path $Root 'tools\build_launcher.ps1') | Out-Host; if (Test-Path -LiteralPath $exe) { Write-Info 'launcher: OpenSmash.exe built'; return } }
        catch { Write-Warn "launcher: the build stopped ($($_.Exception.Message)); trying the release" }
    }
    try {
        # (a test build's own OpenSmash.exe came in its zip: a release's would put the release's files back)
        if (Test-Path -LiteralPath (Join-Path $Root 'tools\test_build.txt')) { throw 'this is a test build, whose launcher is in its own zip' }
        # (0.6.4) the release by its name, so that the one judged is the one fetched; never one older than this folder's files
        $tag = Get-UpdateRef
        if (-not $tag) { throw "GitHub did not say which release is the latest ($($Script:UpdateRefProblem))" }
        if ($tag -eq $UpdateBranch) { $tag = $MainLauncherTag }   # (main's own build, as Update-LauncherExe takes it)
        elseif (Test-OlderThanSources $tag) { throw "the latest release, $tag, is older than this folder's files, and its launcher would put its own files back" }
        Get-ReleaseLauncher "https://github.com/$RepoOwner/$RepoName/releases/download/$([uri]::EscapeDataString($tag))" $exe
    } catch {
        Write-Warn "launcher: OpenSmash.exe is missing ($($_.Exception.Message)). The setup goes on without it. To get it, start this setup again later, or put the OpenSmash.exe of https://github.com/$RepoOwner/$RepoName/releases in this folder."
    }
}

function Start-Compact {
    <# "Save disk space" after a first build (tools\compact.py: the game library, the objects and the compiler stored compressed
       by Windows, ~17 s) in the background beside the shaders, not before them: SSBU_COMPACT_LATER, which Main sets and
       build_game.py reads. Returns the process, or $null. #>
    if ($env:SSBU_COMPACT_LATER -ne '1') { return $null }
    $pre = @($Script:Python | Select-Object -Skip 1)
    $line = Join-CommandLine ($pre + @((Join-Path $Root 'tools\compact.py'), '--setting', '--beside'))
    try {
        $p = Start-Process -FilePath $Script:Python[0] -ArgumentList $line -NoNewWindow -PassThru `
            -RedirectStandardOutput (Join-Path $Root 'build\compact.log') -RedirectStandardError (Join-Path $Root 'build\compact_errors.log')
        $null = $p.Handle   # (kept open, or ExitCode is not there later)
        return $p
    } catch { return $null }   # (Wait-Compact then does it in the foreground)
}

function Wait-Compact {
    param($Process)
    if ($env:SSBU_COMPACT_LATER -ne '1') { return }
    if ($Process) {
        $Process.WaitForExit()
        Get-Content -LiteralPath (Join-Path $Root 'build\compact.log') -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_ }
    }
    if (-not $Process -or $Process.ExitCode -ne 0) { $null = Invoke-Python @((Join-Path $Root 'tools\compact.py'), '--setting') }
    # (a slow disk: nothing was stored beside the shaders, so it is done now that they are made - tools\compact.py LATER; it pauses
    # while the game runs, and the launcher goes on with it when this window is closed)
    if (Test-Path -LiteralPath (Join-Path $Root 'build\compact_later.txt')) { $null = Invoke-Python @((Join-Path $Root 'tools\compact.py'), '--setting', '--later') }
}

function Step-Shaders {
    param([hashtable]$Answers, [bool]$Built)
    Write-Step '[10/10] Shaders'
    if (-not $Answers.Shaders) { Write-Info 'not wanted (`python tools\shader_aot.py` does it any time)'; return }
    if ($DryRun -or -not $Built) { Write-Would 'prepare the shaders in this window'; return }
    $compact = Start-Compact
    # (high: every core at normal priority. Nobody is asked: the game waits for them)
    # (a game that is open is waited for, ten minutes: then the launcher goes on. Without a word and without an end it stood here for 115, 0.6.5)
    if (-not $env:SSBU_SHADER_GAME_WAIT) { $env:SSBU_SHADER_GAME_WAIT = '600' }
    $py = @((Join-Path $Root 'tools\shader_aot.py'), '--priority', 'high')
    if ((Invoke-Python $py) -ne 0) {
        Write-Warn 'the shaders are not all made (see above). What is made is kept; OpenSmash.exe goes on with them, or says what is wrong.'
        $full = Get-FullDiskAdvice $Root
        if ($full) { Write-Warn $full }
    }
    Wait-Compact $compact
}

function Main {
    $log = Join-Path $Root 'install.log'
    try { Start-Transcript -LiteralPath $log -Append | Out-Null } catch { }
    try {
        Write-Host 'OpenSmash setup' -ForegroundColor Cyan
        Write-Host "  $Root"
        if ($DryRun) { Write-Host '  dry run: saying what each step would do, doing nothing' -ForegroundColor DarkGray }
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Clear-PythonVariables
        $Script:Game = Get-PlainFolder $Game
        $Script:Keys = Get-PlainFolder $Keys
        $Script:Firmware = Get-PlainFolder $Firmware
        if ($PythonOnly) {
            Step-Python
            return 0
        }
        if ($BuildAfterUpdate) {
            Update-LauncherCopy   # (first: by this version's installer, whichever launcher runs it, and whatever the build comes to)
            Invoke-UpdateGameBuild
            return 0
        }
        if ($LauncherOnly) {
            # A launcher rebuild that failed (no or a broken .NET SDK, "dotnet publish failed"): the release's OpenSmash.exe
            # instead, as for a PC without the SDK. 0 when OpenSmash.exe is the release's now (swapped or already was).
            $env:OPENSMASH_LAUNCHER_REBUILDS = ''
            [void](Update-LauncherExe)
            if ($Script:LauncherIsRelease) { return 0 }
            return 1
        }
        $updated = Step-Update
        if ($UpdateOnly) {
            # the launcher only asked for the files: do not run the rest of setup.
            $swapped = Update-LauncherExe
            Update-LauncherCopy
            if ($updated) { Write-Host 'Updated.' -ForegroundColor Green }
            elseif (-not $swapped) { Write-Host 'Nothing to update.' }
            if ($swapped) { Write-Host 'The launcher was updated too: close OpenSmash and open it again.' -ForegroundColor Green }
            return 0
        }
        if ($updated) {
            # the rest is the new version's to do: start its installer in this window, as this one was
            Write-Host ''
            Write-Host 'Starting the updated installer' -ForegroundColor Cyan
            try { Stop-Transcript | Out-Null } catch { }
            $line = Join-CommandLine (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $Root 'tools\install_opensmash.ps1')) + (Get-RestartArguments $ScriptBound))
            $p = Start-Process -FilePath 'powershell.exe' -ArgumentList $line -NoNewWindow -Wait -PassThru
            return $p.ExitCode
        }
        Step-CheckPc
        Step-Python
        if (-not $Script:Python) { Write-Host ''; Write-Host '(dry run) the later steps need Python; stopping here' -ForegroundColor DarkGray; return 0 }
        Test-GameFilesFirst
        Step-Compiler
        Step-Sdl3
        Step-Codecs
        $answers = Step-GameFiles
        $answers['Shaders'] = [string]$env:OPENSMASH_SHADERS_AUTO -ne '0'   # (always: Play stays shut until they are made. 0: tests, developers)
        Step-Extras $answers
        # (what "Save disk space" compresses after the build: beside the shaders when they follow; SSBU_COMPACT_LATER=0: before them)
        # (and the shaders' list and the known ones begun beside the link: recomp.py early_shaders; SSBU_SHADERS_EARLY=0: after the build)
        if ($answers.Shaders -and -not $DryRun -and -not $SkipBuild) {
            if (-not $env:SSBU_COMPACT_LATER) { $env:SSBU_COMPACT_LATER = '1' }
            if (-not $env:SSBU_SHADERS_EARLY) { $env:SSBU_SHADERS_EARLY = '1' }
        }
        $built = Step-Build $answers
        if ($built -and -not $DryRun -and -not $SkipBuild) { Assert-GameStillThere }
        if ($built) { Step-StaleShaders }
        # the launcher before the shaders (an hour or more on some PCs): the game can be played while they compile,
        # and the launcher can go on with them later (Prepare Shaders). OPENSMASH_SHADERS_FIRST=1: the old order.
        $shadersFirst = [string]$env:OPENSMASH_SHADERS_FIRST -eq '1'
        if (-not $shadersFirst) {
            Step-Launcher
            if ($built -and $answers.Shaders -and -not $DryRun) {
                Write-Host ''
                Write-Host 'The game is built. Its shaders are made now, and PLAY opens in OpenSmash.exe when they are done. Closing this window keeps what is made: OpenSmash.exe goes on with the rest.' -ForegroundColor Green
            }
        }
        Step-Shaders $answers $built
        if ($shadersFirst) { Step-Launcher }
        Write-Host ''
        if ($built) {
            $start = if ($answers.Shortcut) { 'OpenSmash.exe, or the shortcut on the desktop' } else { 'OpenSmash.exe' }
            Write-Host "Done. Start the game with $start." -ForegroundColor Green
        } else {
            Write-Host 'Setup done.' -ForegroundColor Green
        }
        return 0
    } catch {
        Write-Host ''
        Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
        if ($_.ScriptStackTrace) { Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray }
        $full = Get-FullDiskAdvice $Root
        if ($full) { Write-Host $full -ForegroundColor Yellow }
        # (the launcher's installer window keeps its own copy, build\logs\installer_window.log; the transcript may be off)
        if ([string]$_.Exception.Message -match 'Application Control policy|WinError 4551|\b4551\b|C0E90002') { Write-Host $SmartAppControlAdvice -ForegroundColor Yellow }
        # (0.6.2: the full path, always - "see build\bootstrap.log" sent players to the wrong folder)
        if (Test-Path -LiteralPath $log) { Write-Host "(everything above is also in $log)" }
        else { Write-Host "(everything above is also in the installer window's log: $(Join-Path $Root 'build\logs\installer_window.log'))" }
        return 1
    } finally {
        try { Stop-Transcript | Out-Null } catch { }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    exit @(Main)[-1]   # (its last value: 'exit' given a list, text of a program before the 1, ends with 0, as if all went well)
}
