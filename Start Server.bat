@echo off
title Darkroom server
rem Keep this file in the same folder as MobileServer.cs and TextToImage.cs.
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
    echo The .NET 10 SDK was not found. Install it, then open this file again.
) else (
    dotnet run MobileServer.cs
)
echo.
echo The server has stopped.
pause
