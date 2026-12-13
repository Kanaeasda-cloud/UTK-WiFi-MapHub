@echo off
rem Tests UtkPoseRelay.exe (build_overlay.bat first), no SteamVR and no trackers needed
cd /d "%~dp0"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /r:System.Web.Extensions.dll /out:utk_relaytest.exe PoseRelayTest.cs PoseRelayLink.cs SpaceCalEngine.cs SpaceCalSolver.cs || exit /b 1
"%~dp0utk_relaytest.exe"
set RESULT=%errorlevel%
del utk_relaytest.exe
exit /b %RESULT%
