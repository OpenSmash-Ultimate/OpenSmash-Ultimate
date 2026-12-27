# Windows adapter shared by Build Launcher Windows.bat and the game installer.
param([ValidateSet('Release','Debug')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$launcherRoot = Split-Path -Parent $PSScriptRoot
$builder = Join-Path $PSScriptRoot 'build_avalonia.py'
. (Join-Path $PSScriptRoot 'find_python.ps1')
$python = Find-BuildPython $launcherRoot
if (-not $python) { throw 'Python 3.10 or newer was not found. Install it and the .NET 8 SDK, then run this again.' }
& $python $builder --rid win-x64 --configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw "OpenSmash build failed ($LASTEXITCODE)." }
