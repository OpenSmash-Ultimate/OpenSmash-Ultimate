# Builds OpenSmash.exe (the launcher) and copies it to the folder root.
# The root exe is a build product. *.exe is gitignored, so GitHub shows the
# project (OpenSmash.Avalonia) and this script, not the program.
# Close OpenSmash first. Windows will not replace an exe that is still running.
param(
    [string]$Configuration = "Release",
    [int]$LauncherPid = 0
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Publisher = Join-Path $PSScriptRoot "publish_avalonia.py"
$Out = Join-Path $Root ("dist\launcher-" + [guid]::NewGuid().ToString("N").Substring(0, 12))
$Exe = Join-Path $Root "OpenSmash.exe"
$StagedExe = Join-Path $Root "OpenSmash.new.exe"

if (-not (Test-Path -LiteralPath $Publisher)) { throw "Launcher build script not found: $Publisher" }
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { throw "dotnet was not found. Install the .NET 8 SDK, then run this again." }
$python = @("deps\venv\Scripts\python.exe", "deps\python\python.exe") | ForEach-Object { Join-Path $Root $_ } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $python) {
    $command = Get-Command python -ErrorAction SilentlyContinue
    if (-not $command) { throw "Python 3.10 or newer was not found. Run the setup first." }
    $python = $command.Source
}

if ($LauncherPid -gt 0) {
    $launcher = Get-Process -Id $LauncherPid -ErrorAction SilentlyContinue
    if (-not $launcher -or $launcher.ProcessName -ne "OpenSmash") {
        throw "The launcher process to restart was not found."
    }
}
elseif (Get-Process -Name OpenSmash -ErrorAction SilentlyContinue) {
    throw "OpenSmash is still running. Quit it (the window and the game), then run this again."
}

Write-Output "Publishing the launcher..."
try {
    & $python $Publisher --rid win-x64 --configuration $Configuration --output-root $Out
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
    $built = Join-Path $Out "win-x64\OpenSmash.Avalonia.exe"
    if (-not (Test-Path -LiteralPath $built)) { throw "Publish finished but $built is missing." }
    Copy-Item -LiteralPath $built -Destination $StagedExe -Force
}
finally { if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Recurse -Force -ErrorAction SilentlyContinue } }

if ($LauncherPid -gt 0) {
    Write-Output "__OPENSMASH_RESTART__"
    while (Get-Process -Id $LauncherPid -ErrorAction SilentlyContinue) {
        Start-Sleep -Milliseconds 200
    }
}

Move-Item -LiteralPath $StagedExe -Destination $Exe -Force
Write-Output "Wrote $Exe"
