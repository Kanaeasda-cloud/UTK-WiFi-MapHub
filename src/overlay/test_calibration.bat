@echo off
rem Simulated-pose tests of the calibration, no SteamVR needed
cd /d "%~dp0"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /out:"%TEMP%\utk_caltest.exe" SpaceCalSessionTest.cs SpaceCalSession.cs SpaceCalEngine.cs SpaceCalSolver.cs || exit /b 1
"%TEMP%\utk_caltest.exe"
