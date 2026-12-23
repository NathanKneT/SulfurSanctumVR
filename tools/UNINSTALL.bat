@echo off
rem One-click removal of SULFUR VR: removes the mod and OpenVR XR files so SULFUR is back to vanilla.
rem Add -RemoveBepInEx to remove BepInEx too. Your saves are never touched. Same as running uninstall.ps1.
if not exist "%~dp0uninstall.ps1" (
  echo Extract the whole zip first, then double-click this file in the extracted folder.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
echo.
pause
