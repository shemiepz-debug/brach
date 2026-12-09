@echo off
setlocal
cd /d "%~dp0"
if not exist "BranchOpsTracker.ico" (echo [ERROR] BranchOpsTracker.ico not found next to this script. & pause & exit /b 1)
echo ====================================================
echo   Building Portable BranchOpsTracker.exe (Windows)
echo ====================================================
if not exist "index.html" (
  echo [ERROR] index.html not found!
  pause
  exit /b 1
)
set "CSC="
if exist "%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not defined CSC if exist "%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe" set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not defined CSC (
  echo [ERROR] Built-in Windows .NET csc.exe compiler not found.
  pause
  exit /b 1
)
set "PORTABLE_DIR=%~dp0Output\BranchOpsTracker_Portable"
if exist "%PORTABLE_DIR%" rmdir /s /q "%PORTABLE_DIR%"
mkdir "%PORTABLE_DIR%"
"%CSC%" /nologo /target:winexe /win32icon:"%~dp0BranchOpsTracker.ico" /platform:anycpu /optimize+ /debug- /r:System.Windows.Forms.dll /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll /out:"%PORTABLE_DIR%\BranchOpsTracker.exe" "Launcher.cs"
if errorlevel 1 (
  echo [ERROR] Failed to compile BranchOpsTracker.exe!
  pause
  exit /b 1
)
copy /y "index.html" "%PORTABLE_DIR%\index.html" >nul
powershell -NoProfile -Command "Compress-Archive -Path '%PORTABLE_DIR%\*' -DestinationPath '%~dp0Output\BranchOpsTracker_v1.23.13_Portable_EXE.zip' -Force"
echo.
echo [SUCCESS] Portable EXE built at:
echo   %PORTABLE_DIR%\BranchOpsTracker.exe
echo [SUCCESS] Portable ZIP built at:
echo   %~dp0Output\BranchOpsTracker_v1.23.13_Portable_EXE.zip
echo.
echo Launching BranchOpsTracker.exe now...
start "" "%PORTABLE_DIR%\BranchOpsTracker.exe"
pause
