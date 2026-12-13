@echo off
setlocal
cd /d "%~dp0"
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [ERROR] Could not find .NET Framework 4 csc.exe at %CSC%
    exit /b 1
)
"%CSC%" /nologo /target:exe /platform:x64 /codepage:65001 /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll" /out:UtkVrOverlay.exe UtkVrOverlay.cs SpaceCalHost.cs SpaceCalSession.cs SpaceCalEngine.cs SpaceCalSolver.cs PoseRelayLink.cs openvr_api.cs
if errorlevel 1 exit /b %errorlevel%
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /out:UtkPoseRelay.exe PoseRelay.cs PoseRelayLink.cs SpaceCalEngine.cs SpaceCalSolver.cs
if errorlevel 1 exit /b %errorlevel%
echo [OK] Built UtkVrOverlay.exe and UtkPoseRelay.exe (x64)
