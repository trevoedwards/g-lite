@echo off
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist build\GLite.exe (
    echo build\GLite.exe not found. Build G-Lite first.
    exit /b 1
)
set SIGN_THUMBPRINT=%GLITE_SIGN_THUMBPRINT%
if "%SIGN_THUMBPRINT%"=="" set SIGN_THUMBPRINT=E9F0F1CA442CF7B994DEA27748E5D744DC31A7F3
set SIGNTOOL=
for /f "delims=" %%s in ('powershell -NoProfile -Command "$s = Get-ChildItem \"${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe\" -ErrorAction SilentlyContinue | Sort-Object { $v = $null; if ([version]::TryParse($_.Directory.Parent.Name, [ref]$v)) { $v } else { [version]'0.0' } } | Select-Object -Last 1; if ($s) { $s.FullName }"') do set SIGNTOOL=%%s
set HAS_CERT=
powershell -NoProfile -Command "if (Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq '%SIGN_THUMBPRINT%' -and $_.HasPrivateKey }) { exit 0 } else { exit 1 }"
if not errorlevel 1 set HAS_CERT=1

if defined SIGNTOOL if defined HAS_CERT (
    echo [1/4] Signing build\GLite.exe with cert %SIGN_THUMBPRINT% (no external timestamp)
    "%SIGNTOOL%" sign /fd SHA256 /sha1 %SIGN_THUMBPRINT% /s My /d G-Lite /du https://g-lite.org build\GLite.exe || (echo Build failed: signing GLite.exe failed & exit /b 1)
) else (
    echo [1/4] Skipping signing of build\GLite.exe (signtool or cert not found)
)

set ICON_OPT=
if exist build\GLite.ico set ICON_OPT=/win32icon:build\GLite.ico
echo [2/4] Building Windows installer (build\GLiteSetup.exe)
"%CSC%" /nologo /optimize /target:winexe %ICON_OPT% /out:build\GLiteSetup.exe /resource:build\GLite.exe,GLite.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll ..\installer\GLiteSetup.cs || (echo Build failed: GLiteSetup.exe didn't compile & exit /b 1)

if defined SIGNTOOL if defined HAS_CERT (
    echo [3/4] Signing build\GLiteSetup.exe with cert %SIGN_THUMBPRINT% (no external timestamp)
    "%SIGNTOOL%" sign /fd SHA256 /sha1 %SIGN_THUMBPRINT% /s My /d "G-Lite Setup" /du https://g-lite.org build\GLiteSetup.exe || (echo Build failed: signing GLiteSetup.exe failed & exit /b 1)
    echo [4/4] Verifying thumbprint and integrity (self-signed UnknownError is expected)
    powershell -NoProfile -Command "foreach ($f in 'build\GLite.exe','build\GLiteSetup.exe') { $sig = Get-AuthenticodeSignature $f; if ($sig.Status -eq 'HashMismatch' -or $sig.Status -eq 'NotSigned' -or $sig.SignerCertificate.Thumbprint -ne '%SIGN_THUMBPRINT%') { Write-Host \"FAIL $f : $($sig.Status) $($sig.SignerCertificate.Thumbprint)\"; exit 1 }; Write-Host \"OK   $f : $($sig.Status) ($($sig.SignerCertificate.Thumbprint))\" }" || exit /b 1
) else (
    echo [3/4] Skipping signing of build\GLiteSetup.exe
    echo [4/4] Skipping signature verification
)
for %%f in ("build\GLiteSetup.exe") do echo Done: %%~ff, %%~zf bytes
