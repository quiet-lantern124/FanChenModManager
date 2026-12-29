param(
    [ValidateSet("Menu", "Install", "Check", "Uninstall")]
    [string]$Mode = "Menu",
    [string]$GameRoot = "",
    [string]$WorkshopRoot = "",
    [string]$AppDataRoot = ""
)

$ErrorActionPreference = "Stop"

try {
    [Console]::InputEncoding = [System.Text.Encoding]::UTF8
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $OutputEncoding = [System.Text.Encoding]::UTF8
} catch {}

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..")).Path
$PrebuiltRoot = Join-Path $RepoRoot "fanchen_mm\prebuilt"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Section([string]$Title) {
    Write-Host ""
    Write-Host "==============================================================" -ForegroundColor DarkYellow
    Write-Host "  $Title" -ForegroundColor Yellow
    Write-Host "==============================================================" -ForegroundColor DarkYellow
}

function Test-ValidGameDir([string]$Candidate, [bool]$AllowExeOnly = $false) {
    if ([string]::IsNullOrWhiteSpace($Candidate)) { return $false }
    if (-not (Test-Path -LiteralPath $Candidate -PathType Container)) { return $false }
    $hasExe = (Test-Path -LiteralPath (Join-Path $Candidate "WorldApart.exe") -PathType Leaf) -or `
              (Test-Path -LiteralPath (Join-Path $Candidate "A1.exe") -PathType Leaf)
    $hasGa = Test-Path -LiteralPath (Join-Path $Candidate "GameAssembly.dll") -PathType Leaf
    if ($AllowExeOnly) {
        return ($hasExe -or $hasGa)
    }
    return ($hasExe -and $hasGa)
}

function Get-SteamLibraryCandidates {
    $roots = New-Object System.Collections.Generic.List[string]

    $regQueries = @(
        @{ Path = "HKCU:\Software\Valve\Steam"; Name = "SteamPath"; IsExe = $false },
        @{ Path = "HKCU:\Software\Valve\Steam"; Name = "SteamExe"; IsExe = $true },
        @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam"; Name = "InstallPath"; IsExe = $false },
        @{ Path = "HKLM:\SOFTWARE\Valve\Steam"; Name = "InstallPath"; IsExe = $false }
    )
    foreach ($q in $regQueries) {
        try {
            if (Test-Path -LiteralPath $q.Path) {
                $prop = Get-ItemProperty -LiteralPath $q.Path -Name $q.Name -ErrorAction SilentlyContinue
                if ($null -ne $prop) {
                    $raw = [string]$prop.($q.Name)
                    if (-not [string]::IsNullOrWhiteSpace($raw)) {
                        $norm = $raw.Replace("/", "\").Trim()
                        if ($q.IsExe) { $norm = Split-Path -Parent $norm }
                        if ((Test-Path -LiteralPath $norm -PathType Container) -and (-not $roots.Contains($norm))) {
                            $roots.Add($norm)
                        }
                    }
                }
            }
        } catch {}
    }

    # Probe common Steam paths across mounted drives C:..Z:
    $subCandidates = @(
        "Steam",
        "Programs\Steam",
        "Program Files (x86)\Steam",
        "Program Files\Steam",
        "Games\Steam",
        "SteamLibrary"
    )
    foreach ($code in 67..90) {
        $driveLetter = [char]$code
        $driveRoot = "${driveLetter}:\"
        if (-not (Test-Path -LiteralPath $driveRoot -PathType Container)) { continue }
        foreach ($sub in $subCandidates) {
            $cand = Join-Path $driveRoot $sub
            if ((Test-Path -LiteralPath (Join-Path $cand "steamapps") -PathType Container) -and (-not $roots.Contains($cand))) {
                $roots.Add($cand)
            }
        }
    }

    $libraries = New-Object System.Collections.Generic.List[string]
    foreach ($r in $roots) {
        if (-not $libraries.Contains($r)) { $libraries.Add($r) }
        $vdf = Join-Path $r "steamapps\libraryfolders.vdf"
        if (Test-Path -LiteralPath $vdf -PathType Leaf) {
            try {
                $text = [System.IO.File]::ReadAllText($vdf, [System.Text.Encoding]::UTF8)
                $matches = [regex]::Matches($text, '"path"\s+"([^"]+)"', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
                foreach ($m in $matches) {
                    $libPath = $m.Groups[1].Value.Replace("\\", "\").Trim()
                    if ((Test-Path -LiteralPath $libPath -PathType Container) -and (-not $libraries.Contains($libPath))) {
                        $libraries.Add($libPath)
                    }
                }
            } catch {}
        }
    }
    return $libraries
}

function Resolve-GameAndWorkshopPaths([bool]$AllowInteractivePrompt) {
    if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
        $trimmed = $GameRoot.Trim().Trim('"')
        if (-not (Test-ValidGameDir $trimmed $true)) {
            throw "指定的 -GameRoot 目录无效（未找到 WorldApart.exe 或 GameAssembly.dll）: $trimmed"
        }
        $resolvedGame = (Resolve-Path -LiteralPath $trimmed).Path
        $resolvedWs = ""
        if (-not [string]::IsNullOrWhiteSpace($WorkshopRoot)) {
            $wsTrim = $WorkshopRoot.Trim().Trim('"')
            if (Test-Path -LiteralPath $wsTrim -PathType Container) {
                $resolvedWs = (Resolve-Path -LiteralPath $wsTrim).Path
            } else {
                $resolvedWs = $wsTrim
            }
        } else {
            # Check relative sibling ..\..\workshop\content\4209920
            $siblingWs = [System.IO.Path]::GetFullPath((Join-Path $resolvedGame "..\..\workshop\content\4209920"))
            if (Test-Path -LiteralPath $siblingWs -PathType Container) {
                $resolvedWs = $siblingWs
            }
        }
        return @{ GameDir = $resolvedGame; WorkshopDir = $resolvedWs }
    }

    $libraries = Get-SteamLibraryCandidates
    foreach ($lib in $libraries) {
        $steamapps = Join-Path $lib "steamapps"
        $acf = Join-Path $steamapps "appmanifest_4209920.acf"
        $candidateDirs = New-Object System.Collections.Generic.List[string]

        if (Test-Path -LiteralPath $acf -PathType Leaf) {
            try {
                $acfText = [System.IO.File]::ReadAllText($acf, [System.Text.Encoding]::UTF8)
                $m = [regex]::Match($acfText, '"installdir"\s+"([^"]+)"', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
                if ($m.Success) {
                    $instDir = $m.Groups[1].Value.Trim()
                    if (-not [string]::IsNullOrWhiteSpace($instDir)) {
                        $candidateDirs.Add((Join-Path $steamapps (Join-Path "common" $instDir)))
                    }
                }
            } catch {}
        }
        $candidateDirs.Add((Join-Path $steamapps "common\A1"))
        $candidateDirs.Add((Join-Path $steamapps "common\WorldApart"))

        foreach ($cand in $candidateDirs) {
            if (Test-ValidGameDir $cand $false) {
                $resolvedGame = (Resolve-Path -LiteralPath $cand).Path
                $wsCand = Join-Path $steamapps "workshop\content\4209920"
                $resolvedWs = ""
                if (-not [string]::IsNullOrWhiteSpace($WorkshopRoot)) {
                    $resolvedWs = $WorkshopRoot.Trim().Trim('"')
                } elseif (Test-Path -LiteralPath $wsCand -PathType Container) {
                    $resolvedWs = (Resolve-Path -LiteralPath $wsCand).Path
                } else {
                    foreach ($otherLib in $libraries) {
                        $otherWs = Join-Path $otherLib "steamapps\workshop\content\4209920"
                        if (Test-Path -LiteralPath $otherWs -PathType Container) {
                            $resolvedWs = (Resolve-Path -LiteralPath $otherWs).Path
                            break
                        }
                    }
                }
                return @{ GameDir = $resolvedGame; WorkshopDir = $resolvedWs }
            }
        }
    }

    if ($AllowInteractivePrompt) {
        Write-Host ""
        Write-Host "[提示] 未能从注册表自动定位《不问凡尘》安装目录。" -ForegroundColor Yellow
        Write-Host "请在 Steam 库中右键《不问凡尘》 -> 管理 -> 浏览本地文件，然后复制地址栏路径。" -ForegroundColor Gray
        $inputPath = Read-Host "请粘贴游戏根目录路径（包含 WorldApart.exe）"
        if (-not [string]::IsNullOrWhiteSpace($inputPath)) {
            $cleanInput = $inputPath.Trim().Trim('"')
            if (Test-ValidGameDir $cleanInput $false) {
                $resolvedGame = (Resolve-Path -LiteralPath $cleanInput).Path
                $siblingWs = [System.IO.Path]::GetFullPath((Join-Path $resolvedGame "..\..\workshop\content\4209920"))
                $resolvedWs = ""
                if (Test-Path -LiteralPath $siblingWs -PathType Container) { $resolvedWs = $siblingWs }
                return @{ GameDir = $resolvedGame; WorkshopDir = $resolvedWs }
            }
        }
    }

    throw "未能找到《不问凡尘》(WorldApart.exe + GameAssembly.dll) 游戏目录。"
}

function Test-TargetGameRunning([string]$TargetGameDir) {
    $normTarget = [System.IO.Path]::GetFullPath($TargetGameDir).TrimEnd('\')
    $normPrefix = $normTarget + '\'
    $procNames = @("WorldApart", "A1", "FanChenRestartHelper")

    foreach ($pName in $procNames) {
        $procs = Get-Process -Name $pName -ErrorAction SilentlyContinue
        if ($null -eq $procs) { continue }
        foreach ($p in $procs) {
            try {
                $procPath = $p.MainModule.FileName
                if (-not [string]::IsNullOrWhiteSpace($procPath)) {
                    $fullProcPath = [System.IO.Path]::GetFullPath($procPath)
                    $procDir = [System.IO.Path]::GetFullPath((Split-Path -Parent $fullProcPath)).TrimEnd('\')
                    if ([string]::Equals($procDir, $normTarget, [System.StringComparison]::OrdinalIgnoreCase) -or `
                        $fullProcPath.StartsWith($normPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                        return $true
                    }
                }
            } catch {
                # If process path query is blocked by permissions and user did not pass an isolated -GameRoot, err on safety
                if ([string]::IsNullOrWhiteSpace($GameRoot)) {
                    return $true
                }
            }
        }
    }
    return $false
}

function Test-BridgeFilesLocked([string]$TargetGameDir) {
    $criticalDlls = @(
        (Join-Path $TargetGameDir "BepInEx\patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll"),
        (Join-Path $TargetGameDir "BepInEx\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll")
    )
    foreach ($dllPath in $criticalDlls) {
        if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) { continue }
        $fs = $null
        try {
            $fs = [System.IO.File]::Open($dllPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        } catch {
            return $true
        } finally {
            if ($null -ne $fs) {
                try { $fs.Dispose() } catch {}
            }
        }
    }
    return $false
}

function Resolve-TargetAppDataDir([string]$TargetGameDir) {
    if (-not [string]::IsNullOrWhiteSpace($AppDataRoot)) {
        return $AppDataRoot.Trim()
    }
    try {
        $normTarget = [System.IO.Path]::GetFullPath($TargetGameDir).TrimEnd('\')
        $normTemp = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\')
        if ($normTarget.StartsWith($normTemp + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            return ""
        }
    } catch {}
    return (Join-Path $env:USERPROFILE "AppData\LocalLow\Nuverse\WorldApart")
}

function Write-StandaloneUninstallerBat([string]$TargetGameDir) {
    $bepDir = Join-Path $TargetGameDir "BepInEx"
    if (-not (Test-Path -LiteralPath $bepDir -PathType Container)) {
        New-Item -ItemType Directory -Path $bepDir -Force | Out-Null
    }
    $batPath = Join-Path $bepDir "卸载凡尘模组盒子.bat"
    $batLines = @(
        '@echo off',
        'chcp 65001 >nul',
        'setlocal EnableExtensions',
        'title FanChenModManager - Uninstall',
        '',
        'set "SCRIPT_PATH=%~f0"',
        'set "SCRIPT_DIR=%~dp0"',
        'if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"',
        'set "AUTO_YES=0"',
        'set "KEEP_SELF=0"',
        'set "CUSTOM_GAME_DIR="',
        'set "CUSTOM_APPDATA="',
        '',
        ':parse_args',
        'if "%~1"=="" goto after_args',
        'if /I "%~1"=="--yes" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
        'if /I "%~1"=="-y" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
        'if /I "%~1"=="/y" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
        'if /I "%~1"=="--keep-self" (set "KEEP_SELF=1" & shift /1 & goto parse_args)',
        'if /I "%~1"=="--game-dir" (set "CUSTOM_GAME_DIR=%~2" & shift /1 & shift /1 & goto parse_args)',
        'if /I "%~1"=="--appdata" (set "CUSTOM_APPDATA=%~2" & shift /1 & shift /1 & goto parse_args)',
        'shift /1',
        'goto parse_args',
        '',
        ':after_args',
        '',
        'set "GAME_DIR="',
        'if defined CUSTOM_GAME_DIR set "GAME_DIR=%CUSTOM_GAME_DIR%"',
        'if not defined GAME_DIR if exist "%SCRIPT_DIR%\WorldApart.exe" set "GAME_DIR=%SCRIPT_DIR%"',
        'if not defined GAME_DIR if exist "%SCRIPT_DIR%\A1.exe" set "GAME_DIR=%SCRIPT_DIR%"',
        'if not defined GAME_DIR if exist "%SCRIPT_DIR%\BepInEx" set "GAME_DIR=%SCRIPT_DIR%"',
        'if not defined GAME_DIR (',
        '    for %%I in ("%SCRIPT_DIR%\..") do (',
        '        if exist "%%~fI\WorldApart.exe" set "GAME_DIR=%%~fI"',
        '        if not defined GAME_DIR if exist "%%~fI\A1.exe" set "GAME_DIR=%%~fI"',
        '        if not defined GAME_DIR if exist "%%~fI\BepInEx" set "GAME_DIR=%%~fI"',
        '    )',
        ')',
        '',
        'if not defined GAME_DIR goto err_no_game',
        'for %%I in ("%GAME_DIR%") do set "GAME_DIR=%%~fI"',
        'if "%GAME_DIR:~-1%"=="\" set "GAME_DIR=%GAME_DIR:~0,-1%"',
        'if not exist "%GAME_DIR%\BepInEx" goto err_no_bepinex',
        '',
        'set "APPDATA_GAME="',
        'if defined CUSTOM_APPDATA set "APPDATA_GAME=%CUSTOM_APPDATA%"',
        'if not defined APPDATA_GAME call :resolve_default_appdata',
        '',
        'echo.',
        'echo ==============================================================',
        'echo   凡尘模组盒子 (FanChenModManager) - 独立防丢卸载器',
        'echo ==============================================================',
        'echo   目标游戏目录: %GAME_DIR%',
        'echo   说明: 仅卸载凡尘模组盒子自身组件，完整保留游戏存档、BepInEx 底座与其他模组。',
        'echo.',
        '',
        'if "%AUTO_YES%"=="1" goto do_check_running',
        'set "CONFIRM_ANS="',
        'set /p "CONFIRM_ANS=确认彻底卸载游戏内的凡尘模组盒子？输入 Y 回车继续，其他键取消: "',
        'if /I not "%CONFIRM_ANS%"=="Y" goto cancelled',
        '',
        ':do_check_running',
        'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
        'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
        '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -Command "$g=[System.IO.Path]::GetFullPath($env:GAME_DIR).TrimEnd(''\''); $hit=$false; foreach($n in @(''WorldApart'',''A1'',''FanChenRestartHelper'')){ foreach($p in (Get-Process -Name $n -ErrorAction SilentlyContinue)){ try{ $fp=$p.MainModule.FileName; if($fp -and $fp.StartsWith($g + ''\'',[System.StringComparison]::OrdinalIgnoreCase)){ $hit=$true } }catch{} } }; foreach($rel in @(''BepInEx\patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll'',''BepInEx\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll'')){ $f=Join-Path $g $rel; if(Test-Path -LiteralPath $f -PathType Leaf){ try{ $fs=[System.IO.File]::Open($f,''Open'',''ReadWrite'',''None''); $fs.Close() }catch{ $hit=$true } } }; if($hit){ exit 2 } else { exit 0 }"',
        'if errorlevel 2 goto err_running',
        '',
        'call :rm_dir "%GAME_DIR%\BepInEx\patchers\FanChenModManager.Patcher"',
        'call :rm_glob "%GAME_DIR%\BepInEx\patchers\FanChenModManager.*.dll*"',
        'call :rm_dir "%GAME_DIR%\BepInEx\plugins\FanChenModManager.InGame"',
        'call :rm_glob "%GAME_DIR%\BepInEx\plugins\FanChenModManager.*.dll*"',
        'call :rm_dir "%GAME_DIR%\BepInEx\cache\FanChenRestartHelper"',
        'call :rm_dir "%GAME_DIR%\BepInEx\cache\FanChenModManager"',
        'call :rm_dir "%GAME_DIR%\BepInEx\cache\FanChenModManagerData"',
        'call :rm_dir "%GAME_DIR%\BepInEx\config\FanChenModManager"',
        'call :rm_file "%GAME_DIR%\BepInEx\config\FanChenModManager.bridge.json"',
        'call :rm_file "%GAME_DIR%\BepInEx\config\FanChenModManager.catalog.json"',
        'call :rm_file "%GAME_DIR%\BepInEx\config\FanChenModManager.pending_ops.json"',
        'call :rm_file "%GAME_DIR%\BepInEx\config\FanChenModManager.rules.json"',
        'call :rm_file "%GAME_DIR%\BepInEx\config\com.fanchen.modmanager.ingame.cfg"',
        '',
        'if not defined APPDATA_GAME goto skip_appdata_rm',
        'call :rm_dir "%APPDATA_GAME%\FanChenModManagerData"',
        'call :rm_dir "%APPDATA_GAME%\Mods\_fanchen_override"',
        'call :rm_dir "%APPDATA_GAME%\Mods\__FanChenMergedOverride"',
        ':skip_appdata_rm',
        '',
        'if /I not "%SCRIPT_PATH%"=="%GAME_DIR%\BepInEx\卸载凡尘模组盒子.bat" call :rm_file "%GAME_DIR%\BepInEx\卸载凡尘模组盒子.bat"',
        'if /I not "%SCRIPT_PATH%"=="%GAME_DIR%\卸载凡尘模组盒子.bat" call :rm_file "%GAME_DIR%\卸载凡尘模组盒子.bat"',
        '',
        'set "REMAINING=0"',
        'call :verify_gone "%GAME_DIR%\BepInEx\patchers\FanChenModManager.Patcher"',
        'call :verify_glob_gone "%GAME_DIR%\BepInEx\patchers\FanChenModManager.*.dll*"',
        'call :verify_gone "%GAME_DIR%\BepInEx\plugins\FanChenModManager.InGame"',
        'call :verify_glob_gone "%GAME_DIR%\BepInEx\plugins\FanChenModManager.*.dll*"',
        'call :verify_gone "%GAME_DIR%\BepInEx\cache\FanChenRestartHelper"',
        'call :verify_gone "%GAME_DIR%\BepInEx\cache\FanChenModManager"',
        'call :verify_gone "%GAME_DIR%\BepInEx\cache\FanChenModManagerData"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\FanChenModManager"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\FanChenModManager.bridge.json"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\FanChenModManager.catalog.json"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\FanChenModManager.pending_ops.json"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\FanChenModManager.rules.json"',
        'call :verify_gone "%GAME_DIR%\BepInEx\config\com.fanchen.modmanager.ingame.cfg"',
        'if not defined APPDATA_GAME goto skip_appdata_verify',
        'call :verify_gone "%APPDATA_GAME%\FanChenModManagerData"',
        'call :verify_gone "%APPDATA_GAME%\Mods\_fanchen_override"',
        'call :verify_gone "%APPDATA_GAME%\Mods\__FanChenMergedOverride"',
        ':skip_appdata_verify',
        '',
        'if not "%REMAINING%"=="0" goto err_remnants',
        '',
        'echo.',
        'echo [完成] 已彻底卸载游戏内的凡尘模组盒子！',
        'echo        您的游戏存档、BepInEx 运行底座及其他模组均已完好保留。',
        'echo [提醒] 如您在 Steam 创意工坊订阅了本盒子 (3863786193)，建议顺手在工坊页面点击取消订阅。',
        'echo.',
        'if not "%AUTO_YES%"=="1" pause',
        'if "%KEEP_SELF%"=="1" exit /b 0',
        '(goto) 2>nul & del /f /q "%SCRIPT_PATH%" >nul 2>nul',
        '',
        ':resolve_default_appdata',
        'set "TMP_CHECK=%TEMP%"',
        'if not defined TMP_CHECK goto use_default_appdata',
        'if "%TMP_CHECK:~-1%"=="\" set "TMP_CHECK=%TMP_CHECK:~0,-1%"',
        'echo "%GAME_DIR%" | findstr /I /C:"%TMP_CHECK%" >nul 2>nul',
        'if not errorlevel 1 exit /b 0',
        ':use_default_appdata',
        'set "APPDATA_GAME=%USERPROFILE%\AppData\LocalLow\Nuverse\WorldApart"',
        'exit /b 0',
        '',
        ':rm_dir',
        'if exist "%~1" rmdir /s /q "%~1" >nul 2>nul',
        'exit /b 0',
        '',
        ':rm_file',
        'if exist "%~1" del /f /q "%~1" >nul 2>nul',
        'exit /b 0',
        '',
        ':rm_glob',
        'for %%F in ("%~1") do call :rm_file "%%~fF"',
        'exit /b 0',
        '',
        ':verify_gone',
        'if not exist "%~1" exit /b 0',
        'echo [残留] 仍存在: %~1',
        'set /a REMAINING+=1',
        'exit /b 0',
        '',
        ':verify_glob_gone',
        'for %%F in ("%~1") do call :verify_gone "%%~fF"',
        'exit /b 0',
        '',
        ':cancelled',
        'echo 已取消卸载，未改动任何文件。',
        'if not "%AUTO_YES%"=="1" pause',
        'exit /b 0',
        '',
        ':err_no_game',
        'echo [错误] 未能定位《不问凡尘》游戏根目录，请确认本脚本位于游戏根目录或 BepInEx 目录内。',
        'if not "%AUTO_YES%"=="1" pause',
        'exit /b 1',
        '',
        ':err_no_bepinex',
        'echo [错误] 在目标目录中未找到 BepInEx 文件夹: %GAME_DIR%',
        'if not "%AUTO_YES%"=="1" pause',
        'exit /b 1',
        '',
        ':err_running',
        'echo [错误] 检测到游戏进程或盒子组件正被占用，请先彻底退出《不问凡尘》后再重试卸载。',
        'if not "%AUTO_YES%"=="1" pause',
        'exit /b 1',
        '',
        ':err_remnants',
        'echo.',
        'echo [失败] 卸载未完全完成，仍有 %REMAINING% 项残留（请关闭游戏或以管理员身份重试）。',
        'if not "%AUTO_YES%"=="1" pause',
        'exit /b 1',
        ''
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($batPath, $batLines, $Utf8NoBom)
    return $batPath
}

function Test-BaselineRelPath([string]$RelPosix) {
    $norm = $RelPosix.Replace("\", "/").TrimStart("/")
    $low = $norm.ToLowerInvariant()
    if ($low -eq "winhttp.dll" -or $low -eq "doorstop_config.ini" -or $low -eq ".doorstop_version") {
        return $true
    }
    if ($low.StartsWith("dotnet/") -or $low.StartsWith("bepinex/core/") -or $low.StartsWith("bepinex/unity-libs/")) {
        return $true
    }
    return $false
}

function Copy-BaselineFromDirectory([string]$DonorRoot, [string]$TargetGameDir) {
    $copied = 0
    $baseLen = $DonorRoot.TrimEnd('\').Length + 1
    $files = Get-ChildItem -LiteralPath $DonorRoot -Recurse -File -Force -ErrorAction SilentlyContinue
    foreach ($f in $files) {
        if ($f.FullName.Length -le $baseLen) { continue }
        $rel = $f.FullName.Substring($baseLen).Replace("\", "/")
        if (Test-BaselineRelPath $rel) {
            $dest = Join-Path $TargetGameDir ($rel.Replace("/", "\"))
            $destParent = Split-Path -Parent $dest
            if (-not (Test-Path -LiteralPath $destParent -PathType Container)) {
                New-Item -ItemType Directory -Path $destParent -Force | Out-Null
            }
            Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
            $copied++
        }
    }
    return $copied
}

function Copy-BaselineFromZip([string]$ZipFilePath, [string]$TargetGameDir) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $copied = 0
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipFilePath)
    try {
        $prefix = ""
        foreach ($entry in $archive.Entries) {
            $ename = $entry.FullName.Replace("\", "/").TrimStart("/")
            $low = $ename.ToLowerInvariant()
            $idx = $low.IndexOf("bepinex/core/")
            if ($idx -ge 0) {
                $prefix = $ename.Substring(0, $idx)
                break
            }
            if ($low.EndsWith("/winhttp.dll")) {
                $prefix = $ename.Substring(0, $low.LastIndexOf("winhttp.dll"))
                break
            }
        }
        $prefixLow = $prefix.ToLowerInvariant()
        foreach ($entry in $archive.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) { continue }
            $ename = $entry.FullName.Replace("\", "/").TrimStart("/")
            if ($prefixLow.Length -gt 0 -and (-not $ename.ToLowerInvariant().StartsWith($prefixLow))) {
                continue
            }
            $rel = $ename.Substring($prefix.Length).TrimStart("/")
            if ([string]::IsNullOrWhiteSpace($rel)) { continue }
            if (Test-BaselineRelPath $rel) {
                $dest = Join-Path $TargetGameDir ($rel.Replace("/", "\"))
                $destParent = Split-Path -Parent $dest
                if (-not (Test-Path -LiteralPath $destParent -PathType Container)) {
                    New-Item -ItemType Directory -Path $destParent -Force | Out-Null
                }
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                $copied++
            }
        }
    } finally {
        $archive.Dispose()
    }
    return $copied
}

function Test-BepInExBaselineComplete([string]$TargetGameDir) {
    $hasWinhttp = Test-Path -LiteralPath (Join-Path $TargetGameDir "winhttp.dll") -PathType Leaf
    $hasIni = Test-Path -LiteralPath (Join-Path $TargetGameDir "doorstop_config.ini") -PathType Leaf
    $hasCoreClr = Test-Path -LiteralPath (Join-Path $TargetGameDir "dotnet\coreclr.dll") -PathType Leaf
    $hasBepCore = (Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\core\BepInEx.Unity.IL2CPP.dll") -PathType Leaf) -or `
                  (Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\core\BepInEx.Core.dll") -PathType Leaf)
    return ($hasWinhttp -and $hasIni -and $hasCoreClr -and $hasBepCore)
}

function Enable-DoorstopAndWriteOfflineCfg([string]$TargetGameDir) {
    $iniPath = Join-Path $TargetGameDir "doorstop_config.ini"
    if (-not (Test-Path -LiteralPath $iniPath -PathType Leaf)) {
        $cleanIni = @(
            "[General]",
            "enabled = true",
            "target_assembly = BepInEx\core\BepInEx.Unity.IL2CPP.dll",
            "redirect_output_log = false",
            "boot_config_override =",
            "ignore_disable_switch = false",
            "",
            "[Il2Cpp]",
            "coreclr_path = dotnet\coreclr.dll",
            "corlib_dir = dotnet",
            ""
        ) -join "`r`n"
        [System.IO.File]::WriteAllText($iniPath, $cleanIni, $Utf8NoBom)
    } else {
        $lines = [System.IO.File]::ReadAllLines($iniPath, [System.Text.Encoding]::UTF8)
        $outLines = New-Object System.Collections.Generic.List[string]
        $inGeneral = $false
        $updated = $false
        foreach ($line in $lines) {
            $trim = $line.Trim()
            if ($trim.StartsWith("[") -and $trim.EndsWith("]")) {
                if ($inGeneral -and (-not $updated)) {
                    $outLines.Add("enabled = true")
                    $updated = $true
                }
                $inGeneral = ($trim.Substring(1, $trim.Length - 2).Trim().ToLowerInvariant() -eq "general")
                $outLines.Add($line)
                continue
            }
            if ($inGeneral -and $trim.Contains("=") -and (-not $trim.StartsWith("#")) -and (-not $trim.StartsWith(";"))) {
                $k = $trim.Split("=", 2)[0].Trim().ToLowerInvariant()
                if ($k -eq "enabled") {
                    $outLines.Add("enabled = true")
                    $updated = $true
                    continue
                }
            }
            $outLines.Add($line)
        }
        if (-not $updated) {
            $outLines.Add("[General]")
            $outLines.Add("enabled = true")
        }
        [System.IO.File]::WriteAllText($iniPath, (($outLines -join "`r`n") + "`r`n"), $Utf8NoBom)
    }

    $cfgDir = Join-Path $TargetGameDir "BepInEx\config"
    if (-not (Test-Path -LiteralPath $cfgDir -PathType Container)) {
        New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null
    }
    $bepCfgPath = Join-Path $cfgDir "BepInEx.cfg"
    if (-not (Test-Path -LiteralPath $bepCfgPath -PathType Leaf)) {
        $unityZip = "2022.3.43.zip"
        $ulibsDir = Join-Path $TargetGameDir "BepInEx\unity-libs"
        if (Test-Path -LiteralPath $ulibsDir -PathType Container) {
            $foundZip = Get-ChildItem -LiteralPath $ulibsDir -Filter "*.zip" -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -ne $foundZip) { $unityZip = $foundZip.Name }
        }
        $cfgContent = @(
            "[Chainloader]",
            "HideManagerGameObject = true",
            "",
            "[IL2CPP]",
            "UnityBaseLibrariesSource = $unityZip",
            "",
            "[Logging.Console]",
            "Enabled = false",
            "",
            "[Logging.Disk]",
            "Enabled = true",
            ""
        ) -join "`r`n"
        [System.IO.File]::WriteAllText($bepCfgPath, $cfgContent, $Utf8NoBom)
    }
}

function Ensure-BepInExBaseline([string]$TargetGameDir, [string]$TargetWorkshopDir) {
    # Restore winhttp.dll if backed up previously by vanilla rescue
    $winhttpTarget = Join-Path $TargetGameDir "winhttp.dll"
    if (-not (Test-Path -LiteralPath $winhttpTarget -PathType Leaf)) {
        $backupCandidates = @(
            (Join-Path $RepoRoot "data\vanilla_backup\winhttp.dll"),
            (Join-Path $TargetGameDir "BepInEx\cache\vanilla_backup\winhttp.dll")
        )
        foreach ($bak in $backupCandidates) {
            if (Test-Path -LiteralPath $bak -PathType Leaf) {
                Copy-Item -LiteralPath $bak -Destination $winhttpTarget -Force
                break
            }
        }
    }

    if (Test-BepInExBaselineComplete $TargetGameDir) {
        Enable-DoorstopAndWriteOfflineCfg $TargetGameDir
        Write-Host "  [底座] 检测到已有完整的 BepInEx 6 IL2CPP 运行底座，已校验激活。" -ForegroundColor Green
        return
    }

    # Priority 1: Bundled prebuilt\bepinex_baseline
    $bundledBaseline = Join-Path $PrebuiltRoot "bepinex_baseline"
    if ((Test-Path -LiteralPath $bundledBaseline -PathType Container) -and (Test-Path -LiteralPath (Join-Path $bundledBaseline "winhttp.dll") -PathType Leaf)) {
        $n = Copy-BaselineFromDirectory $bundledBaseline $TargetGameDir
        if ($n -gt 0 -and (Test-BepInExBaselineComplete $TargetGameDir)) {
            Enable-DoorstopAndWriteOfflineCfg $TargetGameDir
            Write-Host "  [底座] 已从安装包内置组件部署 BepInEx 6.0.0-be.788 底座 ($n 个文件)。" -ForegroundColor Green
            return
        }
    }

    # Priority 2: Extract from subscribed Steam Workshop donor mod (A1/ | Payload/Framework/ | root | *.zip)
    if (-not [string]::IsNullOrWhiteSpace($TargetWorkshopDir) -and (Test-Path -LiteralPath $TargetWorkshopDir -PathType Container)) {
        $modFolders = Get-ChildItem -LiteralPath $TargetWorkshopDir -Directory -ErrorAction SilentlyContinue | Sort-Object Name
        foreach ($mf in $modFolders) {
            $dirDonors = @(
                (Join-Path $mf.FullName "A1"),
                (Join-Path $mf.FullName "Payload\Framework"),
                $mf.FullName
            )
            foreach ($dd in $dirDonors) {
                if ((Test-Path -LiteralPath (Join-Path $dd "winhttp.dll") -PathType Leaf) -and `
                    (Test-Path -LiteralPath (Join-Path $dd "BepInEx\core") -PathType Container)) {
                    $n = Copy-BaselineFromDirectory $dd $TargetGameDir
                    if ($n -gt 0 -and (Test-BepInExBaselineComplete $TargetGameDir)) {
                        Enable-DoorstopAndWriteOfflineCfg $TargetGameDir
                        Write-Host "  [底座] 已从创意工坊模组 $($mf.Name) 提取 BepInEx 6 底座 ($n 个文件)。" -ForegroundColor Green
                        return
                    }
                }
            }

            $zips = Get-ChildItem -LiteralPath $mf.FullName -Filter "*.zip" -File -ErrorAction SilentlyContinue
            foreach ($zp in $zips) {
                try {
                    $n = Copy-BaselineFromZip $zp.FullName $TargetGameDir
                    if ($n -gt 0 -and (Test-BepInExBaselineComplete $TargetGameDir)) {
                        Enable-DoorstopAndWriteOfflineCfg $TargetGameDir
                        Write-Host "  [底座] 已从创意工坊压缩包 $($zp.Name) 提取 BepInEx 6 底座 ($n 个文件)。" -ForegroundColor Green
                        return
                    }
                } catch {}
            }
        }
    }

    throw "当前游戏目录尚未安装 BepInEx 6 底座，且未找到内置底座或含框架的已订阅工坊模组。请使用「首发完整版」压缩包安装。"
}

function Find-OptionalPythonExe {
    $candidates = @("python", "python3")
    foreach ($cmdName in $candidates) {
        try {
            $cmd = Get-Command $cmdName -ErrorAction SilentlyContinue
            if ($null -ne $cmd -and (-not [string]::IsNullOrWhiteSpace($cmd.Source))) {
                if ($cmd.Source -notlike "*\WindowsApps\*") {
                    return $cmd.Source
                }
            }
        } catch {}
    }
    $localProgs = Join-Path $env:LOCALAPPDATA "Programs\Python"
    foreach ($ver in @("Python313", "Python312", "Python311")) {
        $p = Join-Path $localProgs "$ver\python.exe"
        if (Test-Path -LiteralPath $p -PathType Leaf) { return $p }
    }
    return ""
}

function Invoke-Install([string]$TargetGameDir, [string]$TargetWorkshopDir) {
    Write-Section "安装 / 更新 凡尘模组盒子 到《不问凡尘》"
    Write-Host "  目标游戏目录: $TargetGameDir"

    if (Test-TargetGameRunning $TargetGameDir) {
        throw "检测到《不问凡尘》(WorldApart.exe) 正在运行！请先退出游戏后再执行安装或更新。"
    }

    $srcInGame = Join-Path $PrebuiltRoot "plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll"
    $srcPatcher = Join-Path $PrebuiltRoot "patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll"
    $srcHelperDir = Join-Path $PrebuiltRoot "helper"
    $srcRules = Join-Path $RepoRoot "rules\rules.json"

    foreach ($req in @($srcInGame, $srcPatcher, (Join-Path $srcHelperDir "FanChenRestartHelper.dll"), $srcRules)) {
        if (-not (Test-Path -LiteralPath $req -PathType Leaf)) {
            throw "安装包不完整，缺少核心组件: $req"
        }
    }

    Ensure-BepInExBaseline $TargetGameDir $TargetWorkshopDir

    $dstInGameDir = Join-Path $TargetGameDir "BepInEx\plugins\FanChenModManager.InGame"
    $dstPatcherDir = Join-Path $TargetGameDir "BepInEx\patchers\FanChenModManager.Patcher"
    $dstHelperDir = Join-Path $TargetGameDir "BepInEx\cache\FanChenRestartHelper"
    $dstCacheDir = Join-Path $TargetGameDir "BepInEx\cache\FanChenModManager"
    $dstConfigDir = Join-Path $TargetGameDir "BepInEx\config"

    foreach ($d in @($dstInGameDir, $dstPatcherDir, $dstHelperDir, $dstCacheDir, $dstConfigDir)) {
        if (-not (Test-Path -LiteralPath $d -PathType Container)) {
            New-Item -ItemType Directory -Path $d -Force | Out-Null
        }
    }

    Copy-Item -LiteralPath $srcInGame -Destination (Join-Path $dstInGameDir "FanChenModManager.InGame.dll") -Force
    Copy-Item -LiteralPath $srcPatcher -Destination (Join-Path $dstPatcherDir "FanChenModManager.Patcher.dll") -Force
    Get-ChildItem -LiteralPath $srcHelperDir -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $dstHelperDir $_.Name) -Force
    }
    Copy-Item -LiteralPath $srcRules -Destination (Join-Path $dstCacheDir "rules.json") -Force

    $selfVer = "1.0.0"
    $selfManifestPath = Join-Path $RepoRoot "fanchen_manager_self.json"
    if (Test-Path -LiteralPath $selfManifestPath -PathType Leaf) {
        try {
            $selfObj = [System.IO.File]::ReadAllText($selfManifestPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($null -ne $selfObj -and (-not [string]::IsNullOrWhiteSpace([string]$selfObj.version))) {
                $selfVer = ([string]$selfObj.version).Trim()
            }
        } catch {}
    }
    [System.IO.File]::WriteAllText((Join-Path $dstCacheDir "installed_self_version.txt"), ($selfVer + "`r`n"), $Utf8NoBom)

    $appdataDir = Join-Path $env:USERPROFILE "AppData\LocalLow\Nuverse\WorldApart"
    $dataDir = Join-Path $RepoRoot "data"
    $pyExe = Find-OptionalPythonExe
    $bridgeObj = [ordered]@{
        schema_version     = 1
        updated_at         = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
        steam_app_id       = "4209920"
        game_dir           = $TargetGameDir
        workshop_dir       = $TargetWorkshopDir
        appdata_dir        = $appdataDir
        manager_root       = $RepoRoot
        manager_data_dir   = $dataDir
        python_exe         = $pyExe
        app_py             = (Join-Path $RepoRoot "app.py")
        catalog_path       = (Join-Path $dataDir "ingame_catalog.json")
        state_path         = (Join-Path $dataDir "manager_state.json")
        pending_ops_path   = (Join-Path $dataDir "pending_ops.json")
        restart_helper_dir = $dstHelperDir
        web_panel_url      = "http://127.0.0.1:18760"
        ai_gateway_url     = "http://127.0.0.1:18765/v1"
    }
    $bridgeJson = $bridgeObj | ConvertTo-Json -Depth 5
    $bridgePath = Join-Path $dstConfigDir "FanChenModManager.bridge.json"
    [System.IO.File]::WriteAllText($bridgePath, ($bridgeJson + "`r`n"), $Utf8NoBom)

    Write-StandaloneUninstallerBat $TargetGameDir | Out-Null

    Write-Host "  [插件] 已安装游戏内主界面 FanChenModManager.InGame.dll" -ForegroundColor Green
    Write-Host "  [补丁] 已安装启动期事务器 FanChenModManager.Patcher.dll" -ForegroundColor Green
    Write-Host "  [助手] 已安装无感重启助手 FanChenRestartHelper" -ForegroundColor Green
    Write-Host "  [规则] 已同步社区规则与角色真名库 rules.json" -ForegroundColor Green
    Write-Host "  [卸载] 已生成防丢独立卸载器 BepInEx\卸载凡尘模组盒子.bat" -ForegroundColor Green
    Write-Host ""
    Write-Host "  安装成功！现在通过 Steam 启动《不问凡尘》，在标题页点击「模组盒子」或按 F9 即可使用！" -ForegroundColor Cyan
}

function Invoke-Check([string]$TargetGameDir, [string]$TargetWorkshopDir) {
    Write-Section "凡尘模组盒子 安装状态检查"
    Write-Host "  游戏根目录:   $TargetGameDir"
    if (-not [string]::IsNullOrWhiteSpace($TargetWorkshopDir)) {
        Write-Host "  创意工坊目录: $TargetWorkshopDir"
    }

    $bepOk = Test-BepInExBaselineComplete $TargetGameDir
    $inGameOk = Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll") -PathType Leaf
    $patcherOk = Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll") -PathType Leaf
    $helperOk = Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\cache\FanChenRestartHelper\FanChenRestartHelper.dll") -PathType Leaf
    $rulesOk = Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\cache\FanChenModManager\rules.json") -PathType Leaf
    $bridgeOk = Test-Path -LiteralPath (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager.bridge.json") -PathType Leaf
    $verFile = Join-Path $TargetGameDir "BepInEx\cache\FanChenModManager\installed_self_version.txt"
    $verText = if (Test-Path -LiteralPath $verFile -PathType Leaf) { ([System.IO.File]::ReadAllText($verFile, [System.Text.Encoding]::UTF8)).Trim() } else { "未记录" }

    Write-Host ("  BepInEx 6 运行底座:      " + $(if ($bepOk) { "已就绪" } else { "未安装 / 不完整" })) -ForegroundColor $(if ($bepOk) { "Green" } else { "Yellow" })
    Write-Host ("  游戏内面板 (InGame):     " + $(if ($inGameOk) { "已安装 (v$verText)" } else { "未安装" })) -ForegroundColor $(if ($inGameOk) { "Green" } else { "Yellow" })
    Write-Host ("  启动期补丁器 (Patcher):  " + $(if ($patcherOk) { "已安装" } else { "未安装" })) -ForegroundColor $(if ($patcherOk) { "Green" } else { "Yellow" })
    Write-Host ("  无感重启助手 (Helper):   " + $(if ($helperOk) { "已安装" } else { "未安装" })) -ForegroundColor $(if ($helperOk) { "Green" } else { "Yellow" })
    Write-Host ("  社区规则库与桥接配置:    " + $(if ($rulesOk -and $bridgeOk) { "已同步" } else { "未同步" })) -ForegroundColor $(if ($rulesOk -and $bridgeOk) { "Green" } else { "Yellow" })
}

function Invoke-Uninstall([string]$TargetGameDir) {
    Write-Section "卸载 凡尘模组盒子（保留游戏存档与其它模组）"
    Write-Host "  目标游戏目录: $TargetGameDir"

    if ((Test-TargetGameRunning $TargetGameDir) -or (Test-BridgeFilesLocked $TargetGameDir)) {
        throw "检测到《不问凡尘》(WorldApart.exe / FanChenRestartHelper) 正在运行或盒子 DLL 正被占用！请先彻底退出游戏后再执行卸载。"
    }

    $appDataDir = Resolve-TargetAppDataDir $TargetGameDir

    # Strict deletion order: Patcher FIRST to eliminate any risk of zombie resurrection!
    $dirsToRemove = New-Object System.Collections.Generic.List[string]
    foreach ($d in @(
        (Join-Path $TargetGameDir "BepInEx\patchers\FanChenModManager.Patcher"),
        (Join-Path $TargetGameDir "BepInEx\plugins\FanChenModManager.InGame"),
        (Join-Path $TargetGameDir "BepInEx\cache\FanChenRestartHelper"),
        (Join-Path $TargetGameDir "BepInEx\cache\FanChenModManager"),
        (Join-Path $TargetGameDir "BepInEx\cache\FanChenModManagerData"),
        (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager")
    )) {
        $dirsToRemove.Add($d)
    }

    if (-not [string]::IsNullOrWhiteSpace($appDataDir)) {
        $dirsToRemove.Add((Join-Path $appDataDir "FanChenModManagerData"))
        $dirsToRemove.Add((Join-Path $appDataDir "Mods\_fanchen_override"))
        $dirsToRemove.Add((Join-Path $appDataDir "Mods\__FanChenMergedOverride"))
    }

    $filesToRemove = @(
        (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager.bridge.json"),
        (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager.catalog.json"),
        (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager.pending_ops.json"),
        (Join-Path $TargetGameDir "BepInEx\config\FanChenModManager.rules.json"),
        (Join-Path $TargetGameDir "BepInEx\config\com.fanchen.modmanager.ingame.cfg"),
        (Join-Path $TargetGameDir "BepInEx\卸载凡尘模组盒子.bat"),
        (Join-Path $TargetGameDir "卸载凡尘模组盒子.bat")
    )

    $strayScanDirs = @(
        (Join-Path $TargetGameDir "BepInEx\patchers"),
        (Join-Path $TargetGameDir "BepInEx\plugins")
    )

    $removedCount = 0
    $removeErrors = New-Object System.Collections.Generic.List[string]

    # 1. Remove Patcher directory + stray Patcher DLLs FIRST
    $patcherDir = $dirsToRemove[0]
    if (Test-Path -LiteralPath $patcherDir) {
        try {
            Remove-Item -LiteralPath $patcherDir -Recurse -Force -ErrorAction Stop
            $removedCount++
        } catch {
            $removeErrors.Add("$patcherDir ($($_.Exception.Message))")
        }
    }
    $patchersRoot = $strayScanDirs[0]
    if (Test-Path -LiteralPath $patchersRoot -PathType Container) {
        Get-ChildItem -LiteralPath $patchersRoot -Filter "FanChenModManager.*.dll*" -File -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop
                $removedCount++
            } catch {
                $removeErrors.Add("$($_.FullName) ($($_.Exception.Message))")
            }
        }
    }

    # 2. Remove remaining directories (InGame, Helper, caches, config dir, AppData manager dirs)
    for ($i = 1; $i -lt $dirsToRemove.Count; $i++) {
        $d = $dirsToRemove[$i]
        if (Test-Path -LiteralPath $d) {
            try {
                Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop
                $removedCount++
            } catch {
                $removeErrors.Add("$d ($($_.Exception.Message))")
            }
        }
    }

    # 3. Remove stray top-level plugin DLLs
    $pluginsRoot = $strayScanDirs[1]
    if (Test-Path -LiteralPath $pluginsRoot -PathType Container) {
        Get-ChildItem -LiteralPath $pluginsRoot -Filter "FanChenModManager.*.dll*" -File -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop
                $removedCount++
            } catch {
                $removeErrors.Add("$($_.FullName) ($($_.Exception.Message))")
            }
        }
    }

    # 4. Remove bridge/catalog/pending_ops/rules/cfg files & standalone uninstaller bat
    foreach ($f in $filesToRemove) {
        if (Test-Path -LiteralPath $f) {
            try {
                Remove-Item -LiteralPath $f -Force -ErrorAction Stop
                $removedCount++
            } catch {
                $removeErrors.Add("$f ($($_.Exception.Message))")
            }
        }
    }

    # 5. Strict per-path post-uninstall verification (NEVER falsely report success!)
    $remaining = New-Object System.Collections.Generic.List[string]
    foreach ($d in $dirsToRemove) {
        if (Test-Path -LiteralPath $d) { $remaining.Add($d) }
    }
    foreach ($f in $filesToRemove) {
        if (Test-Path -LiteralPath $f) { $remaining.Add($f) }
    }
    foreach ($sd in $strayScanDirs) {
        if (Test-Path -LiteralPath $sd -PathType Container) {
            Get-ChildItem -LiteralPath $sd -Filter "FanChenModManager.*.dll*" -File -ErrorAction SilentlyContinue | ForEach-Object {
                $remaining.Add($_.FullName)
            }
        }
    }

    if ($remaining.Count -gt 0) {
        Write-Host ""
        Write-Host "  [失败] 以下管理器残留未能删除（可能被游戏占用或权限不足）：" -ForegroundColor Red
        foreach ($rem in $remaining) {
            Write-Host "    - $rem" -ForegroundColor Red
        }
        throw "卸载未完全完成，仍有 $($remaining.Count) 项残留！请先关闭游戏或以管理员身份重试。"
    }

    Write-Host "  已完成彻底卸载（共清理 $removedCount 项管理器自身组件；您的游戏存档、BepInEx 底座及其它模组均已完好保留）。" -ForegroundColor Green
    Write-Host "  [提醒] 如您在 Steam 创意工坊订阅了「凡尘模组盒子」(3863786193)，请顺手在工坊页面点击取消订阅，以免 Steam 保留订阅记录。" -ForegroundColor Cyan
}

function Invoke-Menu {
    $resolved = Resolve-GameAndWorkshopPaths $true
    $gDir = $resolved.GameDir
    $wDir = $resolved.WorkshopDir

    while ($true) {
        Write-Section "凡尘模组盒子 (FanChenModManager) — 免 Python 游戏内安装器"
        Write-Host "  已定位《不问凡尘》目录: $gDir" -ForegroundColor Gray
        $installedNow = Test-Path -LiteralPath (Join-Path $gDir "BepInEx\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll") -PathType Leaf
        Write-Host ("  当前状态: " + $(if ($installedNow) { "已安装（可执行更新或检查）" } else { "尚未安装" })) -ForegroundColor $(if ($installedNow) { "Green" } else { "Yellow" })
        Write-Host ""
        Write-Host "  1. 一键安装 / 更新凡尘模组盒子到游戏（推荐）" -ForegroundColor White
        Write-Host "  2. 检查安装状态" -ForegroundColor White
        Write-Host "  3. 卸载凡尘模组盒子（保留游戏存档与其它模组）" -ForegroundColor White
        Write-Host "  0. 退出" -ForegroundColor Gray
        Write-Host ""
        $choice = (Read-Host "请输入序号 [1/2/3/0]（直接回车默认选 1）").Trim()
        if ([string]::IsNullOrEmpty($choice)) { $choice = "1" }

        try {
            if ($choice -eq "1") {
                Invoke-Install $gDir $wDir
                Write-Host ""
                Read-Host "按回车键返回主菜单" | Out-Null
            } elseif ($choice -eq "2") {
                Invoke-Check $gDir $wDir
                Write-Host ""
                Read-Host "按回车键返回主菜单" | Out-Null
            } elseif ($choice -eq "3") {
                Invoke-Uninstall $gDir
                Write-Host ""
                Read-Host "按回车键返回主菜单" | Out-Null
            } elseif ($choice -eq "0") {
                Write-Host "已退出安装器。"
                return
            } else {
                Write-Host "  [提示] 无效的选项: $choice" -ForegroundColor Yellow
            }
        } catch {
            Write-Host ""
            Write-Host "  [错误] $($_.Exception.Message)" -ForegroundColor Red
            Write-Host ""
            Read-Host "按回车键返回主菜单" | Out-Null
        }
    }
}

try {
    if ($Mode -eq "Menu") {
        Invoke-Menu
    } else {
        $resolved = Resolve-GameAndWorkshopPaths $false
        if ($Mode -eq "Install") {
            Invoke-Install $resolved.GameDir $resolved.WorkshopDir
        } elseif ($Mode -eq "Check") {
            Invoke-Check $resolved.GameDir $resolved.WorkshopDir
        } elseif ($Mode -eq "Uninstall") {
            Invoke-Uninstall $resolved.GameDir
        }
    }
    exit 0
} catch {
    Write-Host ""
    Write-Host "[错误] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
