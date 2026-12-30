@echo off
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist build\GLite.exe (
    echo build\GLite.exe not found. Build G-Lite first.
    exit /b 1
)
set ICON_OPT=
if exist build\GLite.ico set ICON_OPT=/win32icon:build\GLite.ico
echo Building Windows installer (build\GLiteSetup.exe)
"%CSC%" /nologo /optimize /target:winexe %ICON_OPT% /out:build\GLiteSetup.exe /resource:build\GLite.exe,GLite.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll ..\installer\GLiteSetup.cs || (echo Build failed: GLiteSetup.exe didn't compile & exit /b 1)
for %%f in ("build\GLiteSetup.exe") do echo Done: %%~ff, %%~zf bytes
