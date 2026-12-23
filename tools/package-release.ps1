<#
.SYNOPSIS
  Builds and packages a clean public release zip for SULFUR VR (GitHub / Nexus Mods).

.DESCRIPTION
  Verifies release hygiene before zipping:
  - Builds SulfurVR in Release mode (unless -NoBuild).
  - Refuses to ship if RecordSessions defaults to true (override with -AllowDev for private previews).
  - Never includes SulfurVR.DevSafety.dll, internal docs, mockups, captures, or test scripts.
  - Bundles one-click INSTALL.bat / UNINSTALL.bat, BepInEx 5 (unless -NoBepInEx), Valve OpenVR XR, bindings, and models.
#>
param(
    [string]$Version,
    [string]$OutDir,
    [switch]$NoBuild,
    [switch]$NoBepInEx,
    [switch]$AllowDev,
    [switch]$Manual   # no .bat/.ps1 installer: copy into the game folder by hand (Nexus main file)
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $OutDir) { $OutDir = Join-Path $repo 'dist' }

# 1. Read version from Plugin.cs if not passed.
$pluginCs = Get-Content (Join-Path $repo 'src\SulfurVR\Plugin.cs') -Raw
if (-not $Version) {
    if ($pluginCs -match 'public const string Version = "([^"]+)"') { $Version = $Matches[1] }
    else { throw 'Could not read Plugin.Version from src\SulfurVR\Plugin.cs.' }
}

# 2. Release hygiene checks.
$vrConfigCs = Get-Content (Join-Path $repo 'src\SulfurVR\VRConfig.cs') -Raw
if ($vrConfigCs -match 'RecordSessions\s*=\s*cfg\.Bind\("Dev",\s*"RecordSessions",\s*true') {
    if (-not $AllowDev) {
        throw 'Release check failed: RecordSessions still defaults to true in src\SulfurVR\VRConfig.cs. Set it to false before packaging (or pass -AllowDev for a private preview zip).'
    }
    Write-Warning 'RecordSessions defaults to true (-AllowDev specified).'
}

# 3. Build Release.
if (-not $NoBuild) {
    & dotnet build (Join-Path $repo 'SulfurVR.sln') -c Release -nologo -v q --no-incremental
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
}

$dll = Join-Path $repo 'src\SulfurVR\bin\Release\SulfurVR.dll'
if (-not (Test-Path $dll)) { throw "Built plugin not found at $dll" }

# 4. Stage clean release tree.
$flavor = if ($Manual) { "-manual" } else { "" }
$stage = Join-Path $OutDir "SulfurVR-v$Version$flavor"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$pluginDst = Join-Path $stage 'BepInEx\plugins\SulfurVR'
$modelsDst = Join-Path $pluginDst 'models'
$nativeDst = Join-Path $stage 'Sulfur_Data\Plugins\x86_64'
$subDst = Join-Path $stage 'Sulfur_Data\UnitySubsystems\XRSDKOpenVR'
$steamvrDst = Join-Path $stage 'Sulfur_Data\StreamingAssets\SteamVR'
New-Item -ItemType Directory -Force -Path $pluginDst, $modelsDst, $nativeDst, $subDst, $steamvrDst | Out-Null

# Installer & docs
if ($Manual) {
    @(
        'SULFUR: Sanctum VR, manual install',
        '',
        '1. Open your SULFUR folder (Steam > SULFUR > Manage > Browse local files).',
        '2. Copy everything from this zip into it (BepInEx, Sulfur_Data, winhttp.dll, doorstop_config.ini, .doorstop_version). Say yes if Windows asks to merge folders.',
        '3. Start SteamVR, then SULFUR.',
        '',
        'To remove it: delete winhttp.dll (or the whole BepInEx folder). Your saves are never touched.',
        'Prefer a one-click installer? It''s on the GitHub page: github.com/NathanKneT/SulfurSanctumVR'
    ) | Set-Content (Join-Path $stage 'HOW TO INSTALL.txt') -Encoding utf8
} else {
    foreach ($f in 'INSTALL.bat', 'install.ps1', 'UNINSTALL.bat', 'uninstall.ps1') {
        Copy-Item (Join-Path $PSScriptRoot $f) $stage -Force
    }
}
foreach ($f in 'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.txt') {
    $src = Join-Path $repo $f
    if (Test-Path $src) { Copy-Item $src $stage -Force }
}
$openvrLicense = Join-Path $repo 'third_party\openvr\LICENSE'
if (Test-Path $openvrLicense) { Copy-Item $openvrLicense (Join-Path $stage 'LICENSE-OpenVR.txt') -Force }

# BepInEx 5 (bundled for true offline one-click install)
if (-not $NoBepInEx) {
    $bep = Join-Path $repo 'lib\BepInEx'
    if (-not (Test-Path (Join-Path $bep 'core\BepInEx.dll'))) { throw "BepInEx not found in $bep" }
    Copy-Item (Join-Path $bep 'core') (Join-Path $stage 'BepInEx\core') -Recurse -Force
    foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version') {
        Copy-Item (Join-Path $bep $f) $stage -Force
    }
}

# Plugin, XR runtime, bindings, Blender models (NEVER SulfurVR.DevSafety.dll)
Copy-Item $dll $pluginDst -Force
$xr = Join-Path $repo 'lib\xr'
Copy-Item (Join-Path $xr 'managed\*.dll') $pluginDst -Force
Copy-Item (Join-Path $xr 'native\*.dll') $nativeDst -Force
Copy-Item (Join-Path $xr 'subsystem\UnitySubsystemsManifest.json') $subDst -Force
Copy-Item (Join-Path $repo 'bindings\*') $steamvrDst -Force
Copy-Item (Join-Path $repo 'assets\models\*') $modelsDst -Include '*.obj', '*.png', '*.json' -Force

# Sanity check: DevSafety must NEVER exist in staged output.
if (Get-ChildItem $stage -Recurse -Filter '*DevSafety*') {
    Remove-Item $stage -Recurse -Force
    throw 'SAFETY ABORT: DevSafety file found inside staged release!'
}

# 5. Zip it.
$zipPath = Join-Path $OutDir "SulfurVR-v$Version$flavor.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
$sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)

Write-Host ''
Write-Host "Packaged: $zipPath ($sizeMb MB)"
Write-Host "SHA-256:  $hash"
Write-Host 'Files:'
Get-ChildItem $stage -Recurse -File | ForEach-Object { Write-Host "  $($_.FullName.Substring($stage.Length + 1))" }
