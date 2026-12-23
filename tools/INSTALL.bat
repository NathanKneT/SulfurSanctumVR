@echo off
rem One-click install of SULFUR VR: finds SULFUR in your Steam libraries, installs BepInEx 5 if needed,
rem and copies the mod, OpenVR XR plugin, SteamVR bindings and 3D models. Same as running install.ps1.
if not exist "%~dp0install.ps1" (
  echo Extract the whole zip first, then double-click this file in the extracted folder.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
