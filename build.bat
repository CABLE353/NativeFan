@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] .NET SDK not found in PATH.
    echo Install it with:  winget install Microsoft.DotNet.SDK.8
    pause
    exit /b 1
)

for /f "tokens=1 delims=." %%v in ('dotnet --version') do set SDK_MAJOR=%%v
set TFM=net%SDK_MAJOR%.0-windows
echo Building NativeFan for %TFM% (win-x64)...

dotnet publish -c Release -r win-x64 -p:TargetFramework=%TFM% -o ".\dist"
if errorlevel 1 (
    echo.
    echo [ERROR] Build failed.
    pause
    exit /b 1
)

echo.
echo [SUCCESS] Built .\dist\NativeFan.exe
pause