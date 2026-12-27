@echo off
title Darkroom server
rem Keep this file in the same folder as MobileServer.cs and TextToImage.cs.
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
    echo The .NET 10 SDK was not found. Install it, then open this file again.
    pause
    exit /b 1
)
if not exist TextToImage.cs (
    echo TextToImage.cs is missing. Put this file in the same folder as it.
    pause
    exit /b 1
)
dotnet run MobileServer.cs
rem Stopping from the phone closes this window. It only stays open after an error.
if errorlevel 1 pause
