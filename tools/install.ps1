<#
.SYNOPSIS
  Installs SULFUR VR into your Steam copy of SULFUR (app 2124120).

.DESCRIPTION
  1. Finds SULFUR across all Steam libraries (or uses -GameDir).
  2. Installs BepInEx 5 (x64) if not already present (bundled in the release zip, or downloaded after confirmation).
  3. Copies SULFUR VR, Valve's OpenVR XR plugin, SteamVR bindings and 3D models.
  When SteamVR is not running, SULFUR starts flat as usual.
#>
param(
    [string]$GameDir,
    [string]$BepInExZip,
    [switch]$Yes
)
$ErrorActionPreference = 'Stop'
$BepInExUrl = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip'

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
    throw 'SULFUR not found. Pass its folder with -GameDir "D:\SteamLibrary\steamapps\common\SULFUR".'
}
Write-Host "SULFUR: $GameDir"

if (Get-Process Sulfur -ErrorAction SilentlyContinue) { throw 'Close SULFUR first.' }

$here = $PSScriptRoot
$releaseRoot = if (Test-Path (Join-Path $here 'BepInEx\plugins\SulfurVR\SulfurVR.dll')) { $here } else { $null }
$repo = Resolve-Path (Join-Path $here '..') -ErrorAction SilentlyContinue

# 1. BepInEx 5
$bepCore = Join-Path $GameDir 'BepInEx\core\BepInEx.dll'
if (-not (Test-Path $bepCore)) {
    if ($releaseRoot -and (Test-Path (Join-Path $releaseRoot 'BepInEx\core\BepInEx.dll'))) {
        Copy-Item (Join-Path $releaseRoot 'BepInEx\core') (Join-Path $GameDir 'BepInEx\core') -Recurse -Force
        foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version') {
            $src = Join-Path $releaseRoot $f
            if (Test-Path $src) { Copy-Item $src $GameDir -Force }
        }
        Write-Host 'BepInEx 5 installed from release package.'
    } elseif ($repo -and (Test-Path (Join-Path $repo 'lib\BepInEx\core\BepInEx.dll'))) {
        Copy-Item (Join-Path $repo 'lib\BepInEx\core') (Join-Path $GameDir 'BepInEx\core') -Recurse -Force
        foreach ($f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version') {
            Copy-Item (Join-Path $repo "lib\BepInEx\$f") $GameDir -Force
        }
        Write-Host 'BepInEx 5 installed from repository lib\.'
    } else {
        if (-not $BepInExZip) {
            $tmp = Join-Path $env:TEMP 'SulfurVR-BepInEx.zip'
            if (-not $Yes) {
                $answer = Read-Host 'BepInEx 5 (x64) is needed. Download it from GitHub (BepInEx/BepInEx v5.4.23.5) now? [y/N]'
                if ($answer -notmatch '^[yY]') { throw 'BepInEx not installed. Download it yourself and pass -BepInExZip.' }
            }
            Invoke-WebRequest -Uri $BepInExUrl -OutFile $tmp -UseBasicParsing
            $BepInExZip = $tmp
        }
        Expand-Archive -Path $BepInExZip -DestinationPath $GameDir -Force
        Write-Host 'BepInEx 5 installed.'
    }
} else {
    Write-Host 'BepInEx 5 already installed.'
}

# 2. Mod, OpenVR XR runtime, bindings and models
$plugin = Join-Path $GameDir 'BepInEx\plugins\SulfurVR'
$data = Join-Path $GameDir 'Sulfur_Data'
$native = Join-Path $data 'Plugins\x86_64'
$sub = Join-Path $data 'UnitySubsystems\XRSDKOpenVR'
$steamvr = Join-Path $data 'StreamingAssets\SteamVR'
New-Item -ItemType Directory -Force -Path $plugin, $native, $sub, $steamvr | Out-Null

if ($releaseRoot) {
    Copy-Item (Join-Path $releaseRoot 'BepInEx\plugins\SulfurVR\*') $plugin -Recurse -Force
    Copy-Item (Join-Path $releaseRoot 'Sulfur_Data\Plugins\x86_64\*') $native -Force
    Copy-Item (Join-Path $releaseRoot 'Sulfur_Data\UnitySubsystems\XRSDKOpenVR\*') $sub -Force
    Copy-Item (Join-Path $releaseRoot 'Sulfur_Data\StreamingAssets\SteamVR\*') $steamvr -Force
} elseif ($repo -and (Test-Path (Join-Path $repo 'src\SulfurVR\bin\Release\SulfurVR.dll'))) {
    Copy-Item (Join-Path $repo 'src\SulfurVR\bin\Release\SulfurVR.dll') $plugin -Force
    $xr = Join-Path $repo 'lib\xr'
    Copy-Item (Join-Path $xr 'managed\*.dll') $plugin -Force
    Copy-Item (Join-Path $xr 'native\*.dll') $native -Force
    Copy-Item (Join-Path $xr 'subsystem\UnitySubsystemsManifest.json') $sub -Force
    Copy-Item (Join-Path $repo 'bindings\*') $steamvr -Force
    $models = Join-Path $repo 'assets\models'
    if (Test-Path $models) {
        $dstModels = Join-Path $plugin 'models'
        New-Item -ItemType Directory -Force $dstModels | Out-Null
        Copy-Item (Join-Path $models '*') $dstModels -Include '*.obj', '*.png', '*.json' -Force
    }
} else {
    throw 'Mod files not found next to this script, and no Release build found in the repository.'
}

# Never leave a stale dev safety plugin in a player install.
$devSafety = Join-Path $plugin 'SulfurVR.DevSafety.dll'
if (Test-Path $devSafety) { Remove-Item $devSafety -Force }

# Keep the BepInEx log file without popping up a console window.
$bepCfg = Join-Path $GameDir 'BepInEx\config\BepInEx.cfg'
if (Test-Path $bepCfg) {
    $text = Get-Content $bepCfg -Raw
    $fixed = [regex]::Replace($text, '(\[Logging\.Console\][^\[]*?\r?\nEnabled = )true', '${1}false')
    if ($fixed -ne $text) { Set-Content -Path $bepCfg -Value $fixed -NoNewline; Write-Host 'BepInEx console window turned off (LogOutput.log stays).' }
} else {
    New-Item -ItemType Directory -Force -Path (Split-Path $bepCfg) | Out-Null
    "[Logging.Console]`nEnabled = false`n" | Set-Content -Path $bepCfg
}

Write-Host ''
Write-Host 'SULFUR VR is installed!'
Write-Host '  1. Start SteamVR with your headset (PS VR2: PlayStation VR2 App, then SteamVR).'
Write-Host '  2. Launch SULFUR from Steam as usual.'
Write-Host '  3. Without SteamVR running, SULFUR starts in flat mode automatically.'
Write-Host '  Settings: in-game Pause / Main Menu -> VR Options (or BepInEx\config\NathanKneT.SulfurVR.cfg).'
Write-Host '  Spectator camera for recording/streaming: press F8 in VR (or VR Options -> Spectator).'
Write-Host '  To uninstall: run UNINSTALL.bat.'
