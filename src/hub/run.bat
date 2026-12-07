@echo off
cd /d "%~dp0"
if not exist "UTK-Hub.exe" call build.bat
start "" "%~dp0UTK-Hub.exe"
