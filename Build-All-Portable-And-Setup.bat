@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title Branch Ops Tracker - Build
set "OUTDIR=%~dp0Output"
set "LOG=%OUTDIR%\build_log.txt"
if not exist "%OUTDIR%" mkdir "%OUTDIR%"
echo Build started %date% %time% > "%LOG%"

echo %~dp0| find /i "\Temp\Temp" >nul
if not errorlevel 1 (
  echo [ERROR] You are running this from inside the ZIP file.
  echo         Right-click the ZIP, choose Extract All, then run this script from the extracted folder.
  pause
  exit /b 1
)

for %%F in (BranchOpsTracker.ico index.html Launcher.cs BranchOpsTracker.iss) do (
  if not exist "%%F" (
    echo [ERROR] %%F not found next to this script. Extract the whole package first.
    pause
    exit /b 1
  )
)

echo ====================================================
echo   STEP 1: Compiling BranchOpsTracker.exe
echo ====================================================
rem A previous BranchOpsTracker.exe keeps a small helper running in the background and locks the file. Stop it first.
taskkill /f /im BranchOpsTracker.exe >nul 2>&1
timeout /t 2 /nobreak >nul

set "CSC="
if exist "%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not defined CSC if exist "%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe" set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not defined CSC (
  echo [ERROR] Windows .NET Framework 4 compiler ^(csc.exe^) was not found.
  echo         Turn on .NET Framework 4.x in Windows Features, then try again.
  pause
  exit /b 1
)
echo Using compiler: %CSC%
echo Using compiler: %CSC%>> "%LOG%"

set "PORTABLE_DIR=%OUTDIR%\BranchOpsTracker_Portable"
if exist "%PORTABLE_DIR%" rmdir /s /q "%PORTABLE_DIR%" >nul 2>&1
if exist "%PORTABLE_DIR%\BranchOpsTracker.exe" (
  echo [ERROR] Could not delete the old build in:
  echo         %PORTABLE_DIR%
  echo         Close Branch Ops Tracker ^(and any File Explorer window open in that folder^) and try again.
  pause
  exit /b 1
)
mkdir "%PORTABLE_DIR%" >nul 2>&1

"%CSC%" /nologo /target:winexe /win32icon:"%~dp0BranchOpsTracker.ico" /platform:anycpu /optimize+ /debug- /r:System.Windows.Forms.dll /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll /out:"%PORTABLE_DIR%\BranchOpsTracker.exe" "%~dp0Launcher.cs" >> "%LOG%" 2>&1
if errorlevel 1 (
  echo.
  echo [ERROR] Failed to build BranchOpsTracker.exe. Compiler message:
  echo ----------------------------------------------------
  type "%LOG%"
  echo ----------------------------------------------------
  echo Send me the text above. It is also saved in: %LOG%
  pause
  exit /b 1
)
if not exist "%PORTABLE_DIR%\BranchOpsTracker.exe" (
  echo [ERROR] The compiler finished but BranchOpsTracker.exe was not created. See %LOG%
  pause
  exit /b 1
)
copy /y "%~dp0index.html" "%PORTABLE_DIR%\index.html" >nul
echo [OK] Portable EXE created: Output\BranchOpsTracker_Portable\BranchOpsTracker.exe

powershell -NoProfile -Command "Compress-Archive -Path '%PORTABLE_DIR%\*' -DestinationPath '%OUTDIR%\BranchOpsTracker_v1.23.13_Portable_EXE.zip' -Force" >> "%LOG%" 2>&1
if errorlevel 1 (echo [NOTE] Could not create the portable ZIP. The portable folder is still ready.) else (echo [OK] Portable ZIP created.)

echo.
echo ====================================================
echo   STEP 2: Building the Setup installer
echo ====================================================
set "ISCC="
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LocalAppData%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LocalAppData%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC (
  for /f "tokens=2*" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v "InstallLocation" 2^>nul') do set "ISCC=%%B\ISCC.exe"
)
if not defined ISCC (
  for /f "tokens=2*" %%A in ('reg query "HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v "InstallLocation" 2^>nul') do set "ISCC=%%B\ISCC.exe"
)
if not defined ISCC (
  echo [NOTE] Inno Setup 6 was not found, so no Setup installer was made.
  echo        Install Inno Setup 6.3 or newer from https://jrsoftware.org/isdl.php and run this script again.
  echo        The Portable EXE is already built and ready to use.
  goto :done
)
echo Using Inno Setup: %ISCC%
"%ISCC%" "%~dp0BranchOpsTracker.iss" >> "%LOG%" 2>&1
if errorlevel 1 (
  echo.
  echo [ERROR] Inno Setup failed. Message:
  echo ----------------------------------------------------
  type "%LOG%"
  echo ----------------------------------------------------
  echo Send me the text above. It is also saved in: %LOG%
  pause
  exit /b 1
)
echo [OK] Setup EXE created: Output\BranchOpsTracker_v1.23.13_Setup.exe

:done
echo.
echo Finished. Files are in: %OUTDIR%
start "" "%OUTDIR%"
pause
