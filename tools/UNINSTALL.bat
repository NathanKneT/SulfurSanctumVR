@echo off
rem One-click removal of SULFUR VR: removes the mod and OpenVR XR files so SULFUR is back to vanilla.
rem Add -RemoveBepInEx to remove BepInEx too. Your saves are never touched. Same as running uninstall.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
echo.
pause
