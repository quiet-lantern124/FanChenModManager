@echo off
chcp 65001 >nul
setlocal EnableExtensions
title FanChenModManager - 一键安装到游戏
cd /d "%~dp0"

set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"

"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\install_ingame.ps1" %*
set "EXIT_CODE=%errorlevel%"
if not "%EXIT_CODE%"=="0" (
    echo.
    echo [提示] 安装器执行未完成（退出码 %EXIT_CODE%），请查看上方提示信息。
    pause
)
exit /b %EXIT_CODE%
