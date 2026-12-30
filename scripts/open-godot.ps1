param(
    [string]$GodotExe = "F:\Applications\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")

$env:CultMathRoot = "F:\aeth-wt\hp-cultmath-f1edfa45"
$env:CultLibRoot = "F:\aeth-wt\valhalla-swarm-cultlib"
$env:NjordrRoot = "F:\Projects\Njordr"
$env:AquaSynthRoot = "F:\Projects\AquaSynth"

if (-not (Test-Path $GodotExe)) {
    throw "Godot binary not found at: $GodotExe"
}

$ClientPath = Join-Path $RepoRoot "client"
Write-Host "Opening Godot project: $ClientPath"
& $GodotExe --editor --path $ClientPath
exit $LASTEXITCODE
