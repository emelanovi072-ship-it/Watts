@echo off
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /utf8output /out:"%~dp0BatteryWatts.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll "%~dp0BatteryWatts.cs" "%~dp0ChargeChart.cs"
if errorlevel 1 exit /b 1
