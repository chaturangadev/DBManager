@echo off
rem Builds DBManager.exe and DBManager-small.exe into .\artifacts (see publish.ps1).
setlocal
cd /d "%~dp0"

echo Building DBManager executables...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0publish.ps1"
set "result=%errorlevel%"

echo.
if "%result%"=="0" (
    echo Done. The executables are in "%~dp0artifacts"
) else (
    echo Build failed. See the messages above.
)
pause
exit /b %result%
