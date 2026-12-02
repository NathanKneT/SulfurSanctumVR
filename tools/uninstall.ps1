<#
.SYNOPSIS
  Removes SULFUR VR and puts the SULFUR folder back to vanilla.

.DESCRIPTION
  Removes the mod plugin, config, OpenVR XR runtime files and SteamVR bindings.
  Pass -RemoveBepInEx to also remove BepInEx 5.
  Your saves (%USERPROFILE%\AppData\LocalLow\Perfect Random\Sulfur) are never touched.
#>
param(
    [string]$GameDir,
    [switch]$RemoveBepInEx
)
$ErrorActionPreference = 'Stop'

function Find-Sulfur {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    $steam = if ($steam) { [System.IO.Path]::GetFullPath($steam) } else { 'C:\Program Files (x86)\Steam' }
    $libs = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        $libs += Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' -AllMatches |
            ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($lib in $libs | Select-Object -Unique) {
        $dir = Join-Path $lib 'steamapps\common\SULFUR'
        if (Test-Path (Join-Path $dir 'Sulfur.exe')) { return $dir }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-Sulfur }
if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'Sulfur.exe'))) {
    throw 'SULFUR not found. Pass its folder with -GameDir.'
}
Write-Host "SULFUR: $GameDir"
if (Get-Process Sulfur -ErrorAction SilentlyContinue) { throw 'Close SULFUR first.' }

$data = Join-Path $GameDir 'Sulfur_Data'
foreach ($rel in 'Plugins\x86_64\XRSDKOpenVR.dll', 'Plugins\x86_64\openvr_api.dll', 'UnitySubsystems\XRSDKOpenVR', 'StreamingAssets\SteamVR') {
    $p = Join-Path $data $rel
    if (Test-Path $p) { Remove-Item $p -Recurse -Force; Write-Host "Removed Sulfur_Data\$rel" }
}
foreach ($rel in 'BepInEx\plugins\SulfurVR', 'BepInEx\config\NathanKneT.SulfurVR.cfg', 'BepInEx\config\SulfurVR.handstrays') {
    $p = Join-Path $GameDir $rel
    if (Test-Path $p) { Remove-Item $p -Recurse -Force; Write-Host "Removed $rel" }
}
Write-Host 'SULFUR VR removed.'

if ($RemoveBepInEx) {
    foreach ($p in 'BepInEx', 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
        $full = Join-Path $GameDir $p
        if (Test-Path $full) { Remove-Item $full -Recurse -Force; Write-Host "Removed $p" }
    }
    Write-Host 'BepInEx removed. SULFUR is vanilla again.'
}
