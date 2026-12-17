@echo off
setlocal
cd /d "%~dp0"
if not defined VCToolsInstallDir (
  for /f "tokens=*" %%I in ('"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath') do call "%%I\VC\Auxiliary\Build\vcvars64.bat" >nul
)
if not defined VCToolsInstallDir exit /b 2
if not exist bin mkdir bin
cl /nologo /std:c++20 /EHsc /O2 /W4 /MT /utf-8 /permissive- /Fo:bin\ChartFrame.obj /Fe:bin\AtasChartFrame.exe ChartFrame.cpp /link /DYNAMICBASE /NXCOMPAT windowsapp.lib dwmapi.lib d3d11.lib user32.lib
exit /b %errorlevel%
