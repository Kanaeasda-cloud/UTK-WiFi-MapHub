@echo off
cd /d "%~dp0"
if not exist "UtkVrOverlay.exe" call build_overlay.bat
UtkVrOverlay.exe --register
pause
