@echo off
title RaidDesk
cd /d "%~dp0"
rem Use .NET from its install folder if this window's PATH doesn't have it yet.
where dotnet >nul 2>nul || set "PATH=%ProgramFiles%\dotnet;%PATH%"
echo Starting RaidDesk (first start builds it, takes ~30s)...
dotnet run --project RaidDesk -c Release
pause
