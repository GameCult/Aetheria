[CmdletBinding()]
param(
    [string]$RepoRoot = "",
    [switch]$CheckOnly
)

$ErrorActionPreference = "Stop"

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}
$RepoRoot = [System.IO.Path]::GetFullPath($RepoRoot)

$nativeDir = Join-Path $RepoRoot "native\aetherlight"
$manifestPath = Join-Path $nativeDir "Cargo.toml"
$lockPath = Join-Path $nativeDir "Cargo.lock"
$srcDir = Join-Path $nativeDir "src"
$targetDll = Join-Path $nativeDir "target\release\aetherlight.dll"
$stagedDir = Join-Path $RepoRoot "Assets\Plugins\x86_64"
$stagedDll = Join-Path $stagedDir "aetherlight.dll"
$stagedMeta = "$stagedDll.meta"
$stampPath = Join-Path $nativeDir "staged-win64.stamp"

function ConvertTo-LfBytes {
    param([byte[]]$Bytes)
    $ms = New-Object System.IO.MemoryStream($Bytes.Length)
    try {
        for ($i = 0; $i -lt $Bytes.Length; $i++) {
            if ($Bytes[$i] -eq 13 -and ($i + 1) -lt $Bytes.Length -and $Bytes[$i + 1] -eq 10) {
                continue
            }
            $ms.WriteByte($Bytes[$i])
        }
        return $ms.ToArray()
    }
    finally {
        $ms.Dispose()
    }
}

function Get-AetherlightSourceSha256 {
    if (-not (Test-Path -LiteralPath $manifestPath)) { throw "Missing native/aetherlight/Cargo.toml at $manifestPath" }
    if (-not (Test-Path -LiteralPath $lockPath)) { throw "Missing native/aetherlight/Cargo.lock at $lockPath" }
    if (-not (Test-Path -LiteralPath $srcDir)) { throw "Missing native/aetherlight/src at $srcDir" }

    $relPaths = New-Object System.Collections.Generic.List[string]
    $relPaths.Add("Cargo.toml")
    $relPaths.Add("Cargo.lock")

    $srcFiles = Get-ChildItem -LiteralPath $srcDir -Filter "*.rs" -Recurse -File
    if (-not $srcFiles -or $srcFiles.Count -eq 0) {
        throw "No Rust source files found under native/aetherlight/src ($srcDir)"
    }
    $nativePrefixLen = $nativeDir.TrimEnd('\', '/').Length + 1
    foreach ($f in $srcFiles) {
        $rel = $f.FullName.Substring($nativePrefixLen).Replace('\', '/')
        $relPaths.Add($rel)
    }
    $relPaths.Sort([System.StringComparer]::Ordinal)

    $hasher = [System.Security.Cryptography.IncrementalHash]::CreateHash([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $lf = [byte[]]@(10)
    try {
        foreach ($rel in $relPaths) {
            $full = Join-Path $nativeDir ($rel.Replace('/', '\'))
            $raw = [System.IO.File]::ReadAllBytes($full)
            $normalized = ConvertTo-LfBytes -Bytes $raw
            $header = [System.Text.Encoding]::UTF8.GetBytes("$rel`n$($normalized.Length)`n")
            $hasher.AppendData($header)
            if ($normalized.Length -gt 0) {
                $hasher.AppendData($normalized)
            }
            $hasher.AppendData($lf)
        }
        $digest = $hasher.GetHashAndReset()
        return ([System.BitConverter]::ToString($digest) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
    }
}

function Get-FileSha256 {
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            $digest = $sha.ComputeHash($stream)
            return ([System.BitConverter]::ToString($digest) -replace '-', '').ToLowerInvariant()
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $sha.Dispose()
    }
}

function Read-Stamp {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Missing stamp file native/aetherlight/staged-win64.stamp ($Path)"
    }
    $lines = [System.IO.File]::ReadAllLines($Path)
    $map = @{}
    foreach ($line in $lines) {
        if ([string]::IsNullOrEmpty($line)) {
            throw "Invalid blank line in $Path"
        }
        $eq = $line.IndexOf('=')
        if ($eq -le 0) {
            throw "Malformed line '$line' in $Path"
        }
        $k = $line.Substring(0, $eq)
        $v = $line.Substring($eq + 1)
        if ($k -ne "source" -and $k -ne "binary") {
            throw "Unknown key '$k' in $Path"
        }
        if ($map.ContainsKey($k)) {
            throw "Duplicate key '$k' in $Path"
        }
        if ($v -notmatch '^[0-9a-f]{64}$') {
            throw "Invalid SHA-256 value for '$k' in $Path"
        }
        $map[$k] = $v
    }
    if (-not $map.ContainsKey("source") -or -not $map.ContainsKey("binary")) {
        throw "Stamp $Path must define both source= and binary="
    }
    return $map
}

function Ensure-Win64PluginMeta {
    param([string]$MetaPath)
    if (Test-Path -LiteralPath $MetaPath) { return }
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
    Set-Content -Path $MetaPath -Value $meta -Encoding ASCII
}

if ($CheckOnly) {
    try {
        if (-not (Test-Path -LiteralPath $stagedDll)) {
            throw "Missing Assets/Plugins/x86_64/aetherlight.dll ($stagedDll)"
        }
        if (-not (Test-Path -LiteralPath $stagedMeta)) {
            throw "Missing Assets/Plugins/x86_64/aetherlight.dll.meta ($stagedMeta)"
        }
        $stamp = Read-Stamp -Path $stampPath
        $actualSource = Get-AetherlightSourceSha256
        if ($actualSource -ne $stamp["source"]) {
            throw "Source SHA-256 mismatch for native/aetherlight: stamp=$($stamp['source']) actual=$actualSource"
        }
        $actualBinary = Get-FileSha256 -Path $stagedDll
        if ($actualBinary -ne $stamp["binary"]) {
            throw "Binary SHA-256 mismatch for Assets/Plugins/x86_64/aetherlight.dll: stamp=$($stamp['binary']) actual=$actualBinary"
        }
        Write-Host "[aetherlight-build] CheckOnly OK (source=$actualSource binary=$actualBinary)"
        exit 0
    }
    catch {
        [Console]::Error.WriteLine("[aetherlight-build] CheckOnly FAILED: $($_.Exception.Message)")
        exit 1
    }
}

Write-Host "[aetherlight-build] Building native/aetherlight (Release, --locked)..."
& cargo build --release --locked --manifest-path $manifestPath
if ($LASTEXITCODE -ne 0) {
    throw "cargo build --release --locked failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path -LiteralPath $targetDll)) {
    throw "Expected built DLL missing at $targetDll"
}

New-Item -ItemType Directory -Force -Path $stagedDir | Out-Null
[System.IO.File]::Copy($targetDll, $stagedDll, $true)
Ensure-Win64PluginMeta -MetaPath $stagedMeta

$sourceHash = Get-AetherlightSourceSha256
$binaryHash = Get-FileSha256 -Path $stagedDll
$stampBody = "source=$sourceHash`nbinary=$binaryHash`n"
[System.IO.File]::WriteAllText($stampPath, $stampBody, [System.Text.Encoding]::ASCII)

Write-Host "[aetherlight-build] Staged Assets/Plugins/x86_64/aetherlight.dll (source=$sourceHash binary=$binaryHash)"
