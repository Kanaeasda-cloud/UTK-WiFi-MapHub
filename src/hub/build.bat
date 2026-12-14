@echo off
setlocal
cd /d "%~dp0"
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [ERROR] Could not find .NET Framework 4 csc.exe at %CSC%
    exit /b 1
)
"%CSC%" /nologo /target:winexe /codepage:65001 /r:System.Web.Extensions.dll /out:UTK-Hub.exe UtkHub.cs SpaceCalPanel.cs GuidePanel.cs
if errorlevel 1 exit /b %errorlevel%
echo [OK] Built UTK-Hub.exe
