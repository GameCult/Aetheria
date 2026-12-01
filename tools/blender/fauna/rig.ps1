# rig.ps1 -Source <glb> -Intents <intents.json> -Out <dir> -Brokkr <checkout> -Dest <file.springrig> [-Blender <exe>]
# Rigs a generated creature: runs Brokkr's run_intents.py over <Intents> (a JSON array of intents; the first is
# importGltf of <Source>'s file name, the last exportGltf of "leviathan.glb") and copies the export to <Dest>.
# This is how a look ruling becomes a rerun: edit the intents (drop delight, change the tendril knobs), run again, and
# commit the new <Dest>. Unity import never runs Blender; the .springrig is the committed product.
# Blender runs with private BLENDER_USER_CONFIG, BLENDER_USER_EXTENSIONS and BLENDER_USER_SCRIPTS under <Out>\user, so
# a person's own Blender folders are never read or written. <Brokkr> is a checkout of GameCult/Brokkr (running Blender
# writes __pycache__ into it: use a worktree). <Out> is emptied first; every path Blender sees is absolute.
# Launch detached; it logs to <Out>\rig.log and exits 0 when Blender accepted every intent:
#   Start-Process powershell -ArgumentList '-NoProfile','-File','tools\blender\fauna\rig.ps1','-Source',...
param(
    [Parameter(Mandatory)] [string]$Source,
    [Parameter(Mandatory)] [string]$Intents,
    [Parameter(Mandatory)] [string]$Out,
    [Parameter(Mandatory)] [string]$Brokkr,
    [Parameter(Mandatory)] [string]$Dest,
    [string]$Blender = "C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe"
)
$ErrorActionPreference = "Stop"
$Source = (Resolve-Path $Source).Path
$Intents = (Resolve-Path $Intents).Path
$Brokkr = (Resolve-Path $Brokkr).Path
$Out = [IO.Path]::GetFullPath($Out)
$Dest = [IO.Path]::GetFullPath($Dest)
if ([IO.Path]::GetPathRoot($Out) -eq $Out) { throw "-Out is a drive root" }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
$user = "$Out\user"
foreach ($kind in "config", "extensions", "scripts") { New-Item -ItemType Directory -Force "$user\$kind" | Out-Null }
New-Item -ItemType Directory -Force "$Out\out" | Out-Null
$Log = "$Out\rig.log"

# The intents are spliced in as text, never parsed and re-serialised (Windows PowerShell 5.1 unrolls arrays).
$head = [ordered]@{
    requestedBy = "fauna/rig.ps1"
    importDir   = (Split-Path $Source -Parent)
    outputDir   = "$Out\out"
    hostAddons  = @("brokkr_mesh_polish", "brokkr_rig")
    saveBlend   = "$Out\out\rig.blend"
} | ConvertTo-Json -Compress
$recipePath = "$Out\recipe.json"
$text = $head.TrimEnd("}") + ',"intents":' + (Get-Content $Intents -Raw) + "}"
[IO.File]::WriteAllText($recipePath, $text, (New-Object Text.UTF8Encoding $false))

$env:BLENDER_USER_CONFIG = "$user\config"
$env:BLENDER_USER_EXTENSIONS = "$user\extensions"
$env:BLENDER_USER_SCRIPTS = "$user\scripts"
$runner = "$Brokkr\surfaces\blender\tools\run_intents.py"
$run = Start-Process -FilePath $Blender -Wait -PassThru -NoNewWindow -RedirectStandardOutput $Log -RedirectStandardError "$Out\rig.err" `
    -ArgumentList "--background", "--factory-startup", "--python", "`"$runner`"", "--", "`"$recipePath`"", "`"$Out\receipts.json`""
$code = $run.ExitCode
if ($code -ne 0) { throw "run_intents exited $code (see $Log and $Out\receipts.json)" }
$export = Get-ChildItem "$Out\out" -Filter "*.glb" | Select-Object -First 1
if (-not $export) { throw "the recipe exported no .glb" }
New-Item -ItemType Directory -Force (Split-Path $Dest -Parent) | Out-Null
Copy-Item $export.FullName $Dest -Force
"{0}  {1}" -f (Get-FileHash $Dest -Algorithm SHA256).Hash, $Dest
