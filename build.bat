@echo off
chcp 65001 >nul
echo ==========================================================
echo   Building ProfileMigrate v1.0.0 (.NET 10 Single-File)
echo ==========================================================
echo.
dotnet test ProfileMigrate.Tests\ProfileMigrate.Tests.csproj -c Release
if %ERRORLEVEL% NEQ 0 (
    echo.
    echo [ERROR] Unit tests failed. Aborting build.
    pause
    exit /b 1
)
echo.
dotnet publish ProfileMigrate\ProfileMigrate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o .\Dist
if %ERRORLEVEL% NEQ 0 (
    echo.
    echo [ERROR] Publish failed. Make sure .NET 10 SDK is installed:
    echo         winget install -e --id Microsoft.DotNet.SDK.10
    pause
    exit /b 1
)
echo.
powershell -NoProfile -Command "$h = (Get-FileHash '.\Dist\ProfileMigrate.exe' -Algorithm SHA256).Hash.ToLowerInvariant(); \"$h  ProfileMigrate.exe\" | Set-Content -Encoding Ascii '.\Dist\ProfileMigrate.exe.sha256'"
echo ==========================================================
echo   DONE! Copy this single file to your USB drive:
echo   %~dp0Dist\ProfileMigrate.exe
echo ==========================================================
echo.
pause
