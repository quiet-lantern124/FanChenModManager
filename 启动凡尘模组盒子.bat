@echo off
chcp 65001 >nul
setlocal EnableExtensions
set "PYTHONUTF8=1"
title FanChenModManager - 凡尘模组盒子
cd /d "%~dp0"

set "PY_CMD="
python -c "import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)" >nul 2>&1
if not errorlevel 1 set "PY_CMD=python"

if not defined PY_CMD (
    py -3 -c "import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)" >nul 2>&1
    if not errorlevel 1 set "PY_CMD=py -3"
)

if not defined PY_CMD if exist "%LocalAppData%\Programs\Python\Python313\python.exe" set "PY_CMD="%LocalAppData%\Programs\Python\Python313\python.exe""
if not defined PY_CMD if exist "%LocalAppData%\Programs\Python\Python312\python.exe" set "PY_CMD="%LocalAppData%\Programs\Python\Python312\python.exe""
if not defined PY_CMD if exist "%LocalAppData%\Programs\Python\Python311\python.exe" set "PY_CMD="%LocalAppData%\Programs\Python\Python311\python.exe""

if not defined PY_CMD (
    echo.
    echo [提示] 若仅需使用游戏内「模组盒子」主界面，无需安装 Python，请直接双击「一键安装到游戏.bat」！
    echo [提示] 若需启动桌面管理面板与本地 AI 网关，请安装 Python 3.12 并勾选 Add Python to PATH。
    echo.
    pause
    exit /b 1
)

%PY_CMD% app.py %*
set "EXIT_CODE=%errorlevel%"
if not "%EXIT_CODE%"=="0" (
    echo.
    echo [提示] 凡尘模组盒子异常退出（退出码 %EXIT_CODE%），请查看上方日志信息。
    pause
)
exit /b %EXIT_CODE%
