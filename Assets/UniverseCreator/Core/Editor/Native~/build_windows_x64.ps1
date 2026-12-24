#requires -Version 5.1
[CmdletBinding()]
param([string]$Compiler = 'g++.exe')

$ErrorActionPreference = 'Stop'
$ucCompiler = (Get-Command -Name $Compiler -CommandType Application).Source
$ucTarget = & $ucCompiler -dumpmachine
if ($LASTEXITCODE -ne 0 -or $ucTarget -ne 'x86_64-w64-mingw32') {
    throw 'An x86-64 Windows MinGW-w64 GNU C++ compiler is required.'
}
$ucPlugin = Join-Path $PSScriptRoot 'UCThermalEditor.dll'
$ucCandidate = Join-Path $PSScriptRoot ('UCThermalEditor-' + [Guid]::NewGuid().ToString('N') + '.dll')
$ucDigestPath = $ucPlugin + '.sha256'
$ucCandidateDigest = $ucCandidate + '.sha256'
$ucFlags = @('-std=c++17', '-O3', '-Wall', '-Wextra', '-Werror', '-fno-fast-math',
    '-ffp-contract=off', '-fstack-protector-strong', '-shared', '-static',
    '-Wl,--dynamicbase,--nxcompat,--high-entropy-va')
& $ucCompiler --version | Select-Object -First 1
"Flags: $($ucFlags -join ' ')"
& $ucCompiler @ucFlags (Join-Path $PSScriptRoot 'thermal_erosion.cpp') -o $ucCandidate
if ($LASTEXITCODE -ne 0) { throw 'Thermal erosion plug-in build failed.' }
$ucDigest = (Get-FileHash -LiteralPath $ucCandidate -Algorithm SHA256).Hash
[IO.File]::WriteAllText($ucCandidateDigest, $ucDigest + "`n", [Text.Encoding]::ASCII)
# The bridge loads a separate versioned copy so the input can be replaced while the Editor runs.
if (Test-Path -LiteralPath $ucPlugin) {
    $ucPrevious = $ucCandidate + '.previous'
    [IO.File]::Replace($ucCandidate, $ucPlugin, $ucPrevious)
    [IO.File]::Delete($ucPrevious)
} else {
    [IO.File]::Move($ucCandidate, $ucPlugin)
}
if (Test-Path -LiteralPath $ucDigestPath) {
    $ucPreviousDigest = $ucCandidateDigest + '.previous'
    [IO.File]::Replace($ucCandidateDigest, $ucDigestPath, $ucPreviousDigest)
    [IO.File]::Delete($ucPreviousDigest)
} else {
    [IO.File]::Move($ucCandidateDigest, $ucDigestPath)
}
$ucPublished = Get-FileHash -LiteralPath $ucPlugin -Algorithm SHA256
if ($ucPublished.Hash -cne [IO.File]::ReadAllText($ucDigestPath).Trim()) {
    throw 'Published thermal DLL does not match its SHA-256 file.'
}
$ucPublished
