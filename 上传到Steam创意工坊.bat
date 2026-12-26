@echo off
chcp 65001 >nul
setlocal EnableExtensions
title FanChenModManager - Steam Workshop Publisher
cd /d "%~dp0"

set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"

"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\publish_steam_workshop.ps1" %*
set "EXIT_CODE=%errorlevel%"
if not "%EXIT_CODE%"=="0" (
    echo.
    echo [提示] 创意工坊发布脚本退出码: %EXIT_CODE%
    pause
)
exit /b %EXIT_CODE%
