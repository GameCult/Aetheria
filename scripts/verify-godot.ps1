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
$CsprojPath = Join-Path $ClientPath "Aetheria.Client.csproj"

Write-Host "=== 1. dotnet build client/Aetheria.Client.csproj ==="
dotnet build $CsprojPath -c Debug `
    -p:CultMathRoot=$env:CultMathRoot `
    -p:CultLibRoot=$env:CultLibRoot `
    -p:NjordrRoot=$env:NjordrRoot `
    -p:AquaSynthRoot=$env:AquaSynthRoot
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

Write-Host "=== 2. Godot headless import ==="
& $GodotExe --headless --path $ClientPath --editor --quit-after 1
if ($LASTEXITCODE -ne 0) {
    throw "Godot headless import failed with exit code $LASTEXITCODE"
}

Write-Host "=== 3. Smoke.tscn (headless) ==="
& $GodotExe --headless --path $ClientPath "res://tests/Smoke.tscn" -- --data-root="$RepoRoot"
if ($LASTEXITCODE -ne 0) {
    throw "Smoke.tscn failed with exit code $LASTEXITCODE"
}

Write-Host "=== 4. VisualProbe.tscn (Forward+) ==="
& $GodotExe --audio-driver Dummy --path $ClientPath "res://tests/VisualProbe.tscn" -- --data-root="$RepoRoot"
if ($LASTEXITCODE -ne 0) {
    throw "VisualProbe.tscn failed with exit code $LASTEXITCODE"
}

$PreviewPath = Join-Path $RepoRoot "artifacts\godot-cut1\preview.png"
if (-not (Test-Path $PreviewPath)) {
    throw "VisualProbe did not produce preview.png at: $PreviewPath"
}
$Size = (Get-Item $PreviewPath).Length
Write-Host "=== DONE: preview.png ($Size bytes) ==="
