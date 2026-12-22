# Syncs multi-targeted AquaSynth (netstandard2.1), live .aqua/.dsp patches, Faust stdlib (*.lib),
# and native libfaust runtime binaries into Aetheria's Unity project.
# Governed by aetheria-teardown:ruling:cut-t9-aquasynth-native-faust-dispatch.
[CmdletBinding()]
param(
    [string]$RepoRoot = "",
    [string]$AquaSynthRoot = "",
    [string]$FaustHome = "",
    [string]$LinuxLibFaustPath = ""
)

$ErrorActionPreference = "Stop"

if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
if (-not $AquaSynthRoot) { $AquaSynthRoot = if ($env:AQUASYNTH_ROOT) { $env:AQUASYNTH_ROOT } else { "F:\Projects\AquaSynth" } }
if (-not $FaustHome) { $FaustHome = if ($env:FAUST_HOME) { $env:FAUST_HOME } else { "C:\Program Files\Faust" } }

function Invoke-BelowNormalDotnet {
    param([string[]]$Arguments)
    $argLine = ($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $p = Start-Process -FilePath "dotnet" -ArgumentList $argLine -PassThru -NoNewWindow
    $null = $p.Handle
    try { $p.PriorityClass = 'BelowNormal' } catch {}
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) {
        throw "dotnet failed with exit code $($p.ExitCode): dotnet $argLine"
    }
}

function Copy-TreeFiltered {
    param(
        [string]$Source,
        [string]$Destination,
        [string[]]$Extensions,
        [string[]]$PreserveSubdirs = @()
    )
    if (Test-Path $Destination) {
        $destFull = (Resolve-Path $Destination).Path.TrimEnd('\', '/')
        Get-ChildItem -Path $Destination -Recurse -File | Where-Object {
            if ($_.Extension -eq ".meta") { return $false }
            $relPath = $_.FullName.Substring($destFull.Length).TrimStart('\', '/')
            foreach ($sub in $PreserveSubdirs) {
                if ($relPath.StartsWith("$sub\", [System.StringComparison]::OrdinalIgnoreCase) -or
                    $relPath.StartsWith("$sub/", [System.StringComparison]::OrdinalIgnoreCase)) {
                    return $false
                }
            }
            return $true
        } | Remove-Item -Force
    }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    $count = 0
    foreach ($file in (Get-ChildItem -Path $Source -Recurse -File)) {
        if ($Extensions -contains $file.Extension.ToLowerInvariant()) {
            $rel = $file.FullName.Substring($Source.Length).TrimStart('\', '/')
            $target = Join-Path $Destination $rel
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
            Copy-Item -Path $file.FullName -Destination $target -Force
            $count++
        }
    }
    return $count
}

function Ensure-NativeWin64PluginMeta {
    param([string]$DllPath)
    $metaPath = "$DllPath.meta"
    if (Test-Path $metaPath) { return }
    $guid = [guid]::NewGuid().ToString("N")
    $meta = @"
fileFormatVersion: 2
guid: $guid
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  iconMap: {}
  executionOrder: {}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any: 
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        CPU: x86_64
        DefaultValueInitialized: true
        OS: Windows
  - first:
      Standalone: Win64
    second:
      enabled: 1
      settings:
        CPU: x86_64
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"@
    Set-Content -Path $metaPath -Value $meta -Encoding ASCII
}

$faustProj = Join-Path $AquaSynthRoot "src\AquaSynth.Faust\AquaSynth.Faust.csproj"
if (-not (Test-Path $faustProj)) { throw "AquaSynth.Faust.csproj not found at $faustProj" }

Write-Host "[sync-aquasynth] Building AquaSynth.Core & AquaSynth.Faust (Release, netstandard2.1)..."
Invoke-BelowNormalDotnet @(
    "build", $faustProj,
    "-c", "Release",
    "-f", "netstandard2.1",
    "-p:SkipCultLibRevisionCheck=true",
    "-m:1", "--disable-build-servers", "-p:UseSharedCompilation=false", "-nr:false",
    "--nologo", "-v:q"
)

$outDir = Join-Path $AquaSynthRoot "src\AquaSynth.Faust\bin\Release\netstandard2.1"
$pluginsDir = Join-Path $RepoRoot "Assets\Plugins"
$nativeDir = Join-Path $pluginsDir "x86_64"
$streamingRoot = Join-Path $RepoRoot "Assets\StreamingAssets\AquaSynth"
$patchesDest = Join-Path $streamingRoot "Patches"
$faustLibDest = Join-Path $streamingRoot "faust\share\faust"

New-Item -ItemType Directory -Force -Path $pluginsDir, $nativeDir, $patchesDest, $faustLibDest | Out-Null

foreach ($dll in @("AquaSynth.Core.dll", "AquaSynth.Faust.dll")) {
    $src = Join-Path $outDir $dll
    if (-not (Test-Path $src)) { throw "Built DLL missing: $src" }
    Copy-Item -Path $src -Destination (Join-Path $pluginsDir $dll) -Force
}

$patchCount = Copy-TreeFiltered -Source (Join-Path $AquaSynthRoot "patches") -Destination $patchesDest -Extensions @(".aqua", ".dsp") -PreserveSubdirs @("continuous")
$libCount = Copy-TreeFiltered -Source (Join-Path $FaustHome "share\faust") -Destination $faustLibDest -Extensions @(".lib")

$faustLicense = Join-Path $streamingRoot "FAUST-LICENSE.txt"
if (-not (Test-Path $faustLicense)) { throw "FAUST-LICENSE.txt is missing at $faustLicense; shipped libfaust/stdlib requires its legal notice." }

$faustDll = Join-Path $FaustHome "lib\faust.dll"
if (-not (Test-Path $faustDll)) { throw "faust.dll not found at $faustDll" }
Copy-Item -Path $faustDll -Destination (Join-Path $nativeDir "faust.dll") -Force
Ensure-NativeWin64PluginMeta (Join-Path $nativeDir "faust.dll")

$faustBin = Join-Path $FaustHome "bin"
$crtPatterns = @("concrt140.dll", "msvcp140*.dll", "vcruntime140*.dll")
$crtCount = 0
foreach ($pat in $crtPatterns) {
    foreach ($crt in (Get-ChildItem -Path $faustBin -Filter $pat -File -ErrorAction SilentlyContinue)) {
        $dst = Join-Path $nativeDir $crt.Name
        Copy-Item -Path $crt.FullName -Destination $dst -Force
        Ensure-NativeWin64PluginMeta $dst
        $crtCount++
    }
}

if ($LinuxLibFaustPath -and (Test-Path $LinuxLibFaustPath)) {
    Copy-Item -Path $LinuxLibFaustPath -Destination (Join-Path $nativeDir "libfaust.so") -Force
}

$manifest = [ordered]@{
    version = 1
    cues = [ordered]@{
        # Combat / Weapons
        WeaponFireLaserPulse   = [ordered]@{ patch = "sfxr/laser.aqua"; trim = 0.72; duration = 0.35; polyphony = 4 }
        WeaponFireRailgun      = [ordered]@{ patch = "808/kick.aqua"; trim = 0.85; duration = 0.45; polyphony = 3 }
        WeaponFireAutocannon   = [ordered]@{ patch = "808/snare.aqua"; trim = 0.65; duration = 0.25; polyphony = 4 }
        WeaponFireLightningArc = [ordered]@{ patch = "wobble-bass/neuro.aqua"; trim = 0.60; duration = 0.35; polyphony = 3 }
        WeaponFireParticleJet  = [ordered]@{ patch = "wobble-bass/growl.aqua"; trim = 0.60; duration = 0.35; polyphony = 3 }
        WeaponFireMissile      = [ordered]@{ patch = "sfxr/jump.aqua"; trim = 0.70; duration = 0.40; polyphony = 3 }
        WeaponFireMicroMissile = [ordered]@{ patch = "bfxr/portal-chirp.aqua"; trim = 0.55; duration = 0.28; polyphony = 4 }
        WeaponFireSplitMissile = [ordered]@{ patch = "sfxr/jump.aqua"; trim = 0.75; duration = 0.42; polyphony = 3 }
        WeaponLayMine          = [ordered]@{ patch = "808/tom.aqua"; trim = 0.70; duration = 0.35; polyphony = 2 }
        WeaponChargeStart      = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.50; duration = 0.40; polyphony = 2 }
        WeaponChargeReady      = [ordered]@{ patch = "fm-bell/chime.aqua"; trim = 0.65; duration = 0.40; polyphony = 2 }
        WeaponChargeFailed     = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.55; duration = 0.25; polyphony = 2 }
        WeaponBeamStart        = [ordered]@{ patch = "wobble-bass/yoy.aqua"; trim = 0.55; duration = 0.35; polyphony = 2 }
        WeaponReloadStart      = [ordered]@{ patch = "808/hat.aqua"; trim = 0.55; duration = 0.20; polyphony = 2 }
        WeaponReloadComplete   = [ordered]@{ patch = "808/cowbell.aqua"; trim = 0.60; duration = 0.25; polyphony = 2 }
        WeaponCooldownReady    = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.45; duration = 0.25; polyphony = 2 }
        ImpactHitscan          = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.65; duration = 0.25; polyphony = 4 }
        ImpactProjectile       = [ordered]@{ patch = "808/clap.aqua"; trim = 0.70; duration = 0.28; polyphony = 4 }
        ImpactBlast            = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.85; duration = 0.75; polyphony = 3 }
        MineDetonate           = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.90; duration = 0.85; polyphony = 3 }

        # Defense / Damage
        ShieldAbsorb           = [ordered]@{ patch = "bfxr/shield-pop.aqua"; trim = 0.70; duration = 0.35; polyphony = 4 }
        ShieldBreak            = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.80; duration = 0.65; polyphony = 2 }
        ShieldRestore          = [ordered]@{ patch = "sfxr/powerup.aqua"; trim = 0.65; duration = 0.50; polyphony = 2 }
        ShieldToggleOn         = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.60; duration = 0.30; polyphony = 2 }
        ShieldToggleOff        = [ordered]@{ patch = "808/tom.aqua"; trim = 0.55; duration = 0.25; polyphony = 2 }
        ShieldToggleFail       = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.55; duration = 0.25; polyphony = 2 }
        ArmorHitOuter          = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.75; duration = 0.30; polyphony = 4 }
        ArmorHitInner          = [ordered]@{ patch = "808/kick.aqua"; trim = 0.80; duration = 0.35; polyphony = 4 }
        ArmorHitPetal          = [ordered]@{ patch = "808/clap.aqua"; trim = 0.70; duration = 0.28; polyphony = 4 }
        ArmorDepleted          = [ordered]@{ patch = "fm-bell/gong.aqua"; trim = 0.75; duration = 0.65; polyphony = 2 }
        ItemDamaged            = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.65; duration = 0.28; polyphony = 3 }
        ItemDestroyed          = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.75; duration = 0.60; polyphony = 2 }
        WeaponDestroyed        = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.80; duration = 0.65; polyphony = 2 }
        ShipDestroyed          = [ordered]@{ patch = "sfxr/explosion.aqua"; trim = 0.95; duration = 0.95; polyphony = 2 }

        # Flight / World / Cargo / Mining
        DockSuccess            = [ordered]@{ patch = "fm-bell/chime.aqua"; trim = 0.70; duration = 0.55; polyphony = 2 }
        DockFail               = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.60; duration = 0.28; polyphony = 2 }
        UndockSuccess          = [ordered]@{ patch = "bfxr/portal-chirp.aqua"; trim = 0.65; duration = 0.45; polyphony = 2 }
        UndockFail             = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.60; duration = 0.28; polyphony = 2 }
        WormholeEnter          = [ordered]@{ patch = "bfxr/portal-chirp.aqua"; trim = 0.80; duration = 0.70; polyphony = 2 }
        WormholeExit           = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.80; duration = 0.65; polyphony = 2 }
        JumpGateLocked         = [ordered]@{ patch = "808/cowbell.aqua"; trim = 0.60; duration = 0.30; polyphony = 2 }
        JumpGateInteractFail   = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.60; duration = 0.28; polyphony = 2 }
        TractorGrabStart       = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.55; duration = 0.30; polyphony = 2 }
        TractorGrabComplete    = [ordered]@{ patch = "sfxr/pickup.aqua"; trim = 0.65; duration = 0.35; polyphony = 2 }
        PickupCollected        = [ordered]@{ patch = "sfxr/pickup.aqua"; trim = 0.65; duration = 0.35; polyphony = 3 }
        CargoTransferComplete  = [ordered]@{ patch = "fm-bell/coin.aqua"; trim = 0.60; duration = 0.35; polyphony = 2 }
        MiningRockHit          = [ordered]@{ patch = "808/tom.aqua"; trim = 0.65; duration = 0.28; polyphony = 4 }
        OreExtracted           = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.65; duration = 0.35; polyphony = 3 }
        HullCollision          = [ordered]@{ patch = "808/kick.aqua"; trim = 0.80; duration = 0.40; polyphony = 3 }

        # Sensors / Thermal / Power / Run State
        ContactDetected        = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.50; duration = 0.22; polyphony = 2 }
        RadarPingStart         = [ordered]@{ patch = "fm-bell/bell.aqua"; trim = 0.55; duration = 0.45; polyphony = 2 }
        RadarPingReturn        = [ordered]@{ patch = "fm-bell/chime.aqua"; trim = 0.60; duration = 0.45; polyphony = 2 }
        LockOnBegin            = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.55; duration = 0.22; polyphony = 2 }
        LockOnAcquired         = [ordered]@{ patch = "fm-bell/bell.aqua"; trim = 0.70; duration = 0.40; polyphony = 2 }
        LockOnLost             = [ordered]@{ patch = "808/hat.aqua"; trim = 0.50; duration = 0.20; polyphony = 2 }
        IncomingSearchPaint    = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.55; duration = 0.22; polyphony = 2 }
        IncomingLockWarning    = [ordered]@{ patch = "808/cowbell.aqua"; trim = 0.75; duration = 0.35; polyphony = 2 }
        IncomingScanAlert      = [ordered]@{ patch = "bfxr/portal-chirp.aqua"; trim = 0.60; duration = 0.30; polyphony = 2 }
        OverheatWarning        = [ordered]@{ patch = "808/cowbell.aqua"; trim = 0.75; duration = 0.35; polyphony = 2 }
        ItemOverheatShutdown   = [ordered]@{ patch = "wobble-bass/growl.aqua"; trim = 0.70; duration = 0.45; polyphony = 2 }
        ThermalRecovery        = [ordered]@{ patch = "sfxr/powerup.aqua"; trim = 0.55; duration = 0.38; polyphony = 2 }
        PowerBrownout          = [ordered]@{ patch = "wobble-bass/talker.aqua"; trim = 0.65; duration = 0.45; polyphony = 2 }
        PowerRestored          = [ordered]@{ patch = "sfxr/powerup.aqua"; trim = 0.60; duration = 0.40; polyphony = 2 }
        CapacitorLow           = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.55; duration = 0.22; polyphony = 2 }
        ConsumableActivated    = [ordered]@{ patch = "sfxr/powerup.aqua"; trim = 0.65; duration = 0.40; polyphony = 2 }
        RunStart               = [ordered]@{ patch = "fm-bell/gong.aqua"; trim = 0.70; duration = 0.70; polyphony = 1 }
        RunVictory             = [ordered]@{ patch = "fm-bell/chime.aqua"; trim = 0.75; duration = 0.70; polyphony = 1 }
        RunDefeat              = [ordered]@{ patch = "fm-bell/gong.aqua"; trim = 0.80; duration = 0.85; polyphony = 1 }
        ObjectiveComplete      = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.70; duration = 0.45; polyphony = 2 }
        TacticalViewEnter      = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.45; duration = 0.25; polyphony = 2 }
        TacticalViewExit       = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.45; duration = 0.20; polyphony = 2 }

        # UI / Inventory / Station
        UiHover                = [ordered]@{ patch = "808/hat.aqua"; trim = 0.28; duration = 0.12; polyphony = 3 }
        UiClick                = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.48; duration = 0.16; polyphony = 3 }
        UiToggleOn             = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.45; duration = 0.20; polyphony = 2 }
        UiToggleOff            = [ordered]@{ patch = "808/hat.aqua"; trim = 0.40; duration = 0.16; polyphony = 2 }
        UiSliderTick           = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.35; duration = 0.14; polyphony = 3 }
        UiIncrement            = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.42; duration = 0.16; polyphony = 2 }
        UiMenuOpen             = [ordered]@{ patch = "bfxr/ui-bloom.aqua"; trim = 0.45; duration = 0.26; polyphony = 2 }
        UiMenuClose            = [ordered]@{ patch = "808/tom.aqua"; trim = 0.40; duration = 0.20; polyphony = 2 }
        UiTabSwitch            = [ordered]@{ patch = "sfxr/blip.aqua"; trim = 0.42; duration = 0.18; polyphony = 2 }
        UiConfirmAccept        = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.55; duration = 0.25; polyphony = 2 }
        UiConfirmCancel        = [ordered]@{ patch = "808/tom.aqua"; trim = 0.45; duration = 0.20; polyphony = 2 }
        InventoryPickup        = [ordered]@{ patch = "sfxr/pickup.aqua"; trim = 0.45; duration = 0.22; polyphony = 2 }
        InventoryEquip         = [ordered]@{ patch = "808/cowbell.aqua"; trim = 0.50; duration = 0.24; polyphony = 2 }
        InventoryUnequip       = [ordered]@{ patch = "808/hat.aqua"; trim = 0.45; duration = 0.20; polyphony = 2 }
        InventoryDrop          = [ordered]@{ patch = "808/tom.aqua"; trim = 0.50; duration = 0.22; polyphony = 2 }
        InventoryInvalidDrop   = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.50; duration = 0.22; polyphony = 2 }
        StationBuy             = [ordered]@{ patch = "fm-bell/coin.aqua"; trim = 0.60; duration = 0.35; polyphony = 2 }
        StationSell            = [ordered]@{ patch = "bfxr/coin-spark.aqua"; trim = 0.60; duration = 0.35; polyphony = 2 }
        StationSellOre         = [ordered]@{ patch = "fm-bell/coin.aqua"; trim = 0.65; duration = 0.40; polyphony = 2 }
        StationRepair          = [ordered]@{ patch = "sfxr/powerup.aqua"; trim = 0.60; duration = 0.45; polyphony = 2 }
        StationTransactionFail = [ordered]@{ patch = "sfxr/hit.aqua"; trim = 0.55; duration = 0.25; polyphony = 2 }
    }
    continuous = [ordered]@{
        Thruster = [ordered]@{ patch = "thruster/thruster.dsp"; trim = 0.45; controlPath = "/thruster/rpm"; minControl = 300.0; maxControl = 5400.0 }
        Rcs      = [ordered]@{ patch = "thruster/thruster.dsp"; trim = 0.22; controlPath = "/thruster/rpm"; minControl = 900.0; maxControl = 3200.0 }
        Warp     = [ordered]@{ patch = "continuous/warp.dsp"; trim = 0.35; controlPath = "/warp/intensity"; minControl = 0.0; maxControl = 1.0 }
        Mining   = [ordered]@{ patch = "continuous/mining.dsp"; trim = 0.30; controlPath = "/mining/intensity"; minControl = 0.0; maxControl = 1.0 }
        Tractor  = [ordered]@{ patch = "continuous/tractor.dsp"; trim = 0.28; controlPath = "/tractor/intensity"; minControl = 0.0; maxControl = 1.0 }
    }
}

$manifestPath = Join-Path $streamingRoot "cue-patches.json"
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $manifestPath -Encoding UTF8

Write-Host "[sync-aquasynth] Done: 2 managed DLLs, $patchCount patches, $libCount Faust libs, faust.dll + $crtCount CRT DLLs, cue-patches.json ($($manifest.cues.Count) cues + $($manifest.continuous.Count) continuous)."
