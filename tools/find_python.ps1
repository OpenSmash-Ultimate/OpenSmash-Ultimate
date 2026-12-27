# SPDX-License-Identifier: GPL-3.0-or-later
# Loaded by the scripts that build on Windows (rebuild-all, build_launcher, build_avalonia, yuzu_client).

function Find-BuildPython {
    <# The python.exe to build with: OpenSmash's own, else the first Python 3.10 or newer of this PC that answers; $null: none.
       Asked, not only looked for: with no Python from python.org, "python3" and "python" are the Microsoft Store's
       shortcuts, which print "Python was not found" and end with 9009. #>
    param([string]$Root)
    foreach ($own in @('deps\venv\Scripts\python.exe', 'deps\python\python.exe', '.venv\Scripts\python.exe')) {
        $path = Join-Path $Root $own
        if (Test-Path -LiteralPath $path) { return $path }
    }
    $ErrorActionPreference = 'Continue'   # (this function's own: a word on stderr is no reason to stop)
    foreach ($name in @('python3', 'python', 'py')) {
        foreach ($command in @(Get-Command $name -All -CommandType Application -ErrorAction SilentlyContinue)) {
            $pre = @(if ($name -eq 'py') { '-3' })
            # (its path as hex: Python writes a letter with an accent in one code page and PowerShell reads it in another)
            try { $said = (& $command.Source @pre '-c' 'import sys; print(sys.executable.encode().hex() if sys.version_info >= (3, 10) else str())' 2>$null | Out-String).Trim() }
            catch { continue }
            if ($LASTEXITCODE -ne 0 -or $said -notmatch '^([0-9a-f]{2})+$') { continue }
            if ($name -ne 'py') { return $command.Source }
            $path = [Text.Encoding]::UTF8.GetString([byte[]]@([regex]::Matches($said, '..') | ForEach-Object { [Convert]::ToByte($_.Value, 16) }))
            if (Test-Path -LiteralPath $path) { return $path }
        }
    }
    return $null
}
