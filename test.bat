@echo off
chcp 65001 >nul
dotnet test ProfileMigrate.Tests\ProfileMigrate.Tests.csproj -c Release --verbosity normal
pause
