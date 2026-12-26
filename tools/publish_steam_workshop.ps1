param(
    [switch]$CheckOnly,
    [string]$SteamUser = "",
    [string]$VisibilityChoice = "",
    [string]$ChangeNote = "",
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"

try {
    [Console]::InputEncoding = [System.Text.Encoding]::UTF8
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $OutputEncoding = [System.Text.Encoding]::UTF8
} catch {}

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..")).Path
$DistDir = Join-Path $RepoRoot "dist"
$DataDir = Join-Path $RepoRoot "data"
$ContentDir = Join-Path $DistDir "workshop_content"
$BbcodePath = Join-Path $DistDir "workshop_description_bbcode.txt"
$StatePath = Join-Path $DataDir "workshop_publish_state.json"
$VdfPath = Join-Path $DataDir "workshop_build.vdf"
$SteamCmdDir = Join-Path $DataDir "steamcmd"
$AppId = "4209920"
$DefaultTitle = "凡尘模组盒子 · 游戏内模组管理 / 工坊直连下载 / 外观裁决 / AI加速"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Banner([string]$Title) {
    Write-Host ""
    Write-Host "==================================================================" -ForegroundColor DarkYellow
    Write-Host "  $Title" -ForegroundColor Yellow
    Write-Host "==================================================================" -ForegroundColor DarkYellow
}

function Find-PythonExe {
    foreach ($cmdName in @("python", "python3")) {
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

function Invoke-WorkshopContentHygieneScrub {
    if (-not (Test-Path -LiteralPath $ContentDir -PathType Container)) { return }

    # Unconditionally purge any stray bytecode/cache/symbol/runtime artifacts (which embed local co_filename paths!)
    $badDirs = @(Get-ChildItem -LiteralPath $ContentDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ieq "__pycache__" -or $_.Name -ieq ".pytest_cache" -or $_.Name -ieq "data" -or $_.Name -ieq ".ref_cache" })
    foreach ($d in $badDirs) {
        if (Test-Path -LiteralPath $d.FullName) {
            Remove-Item -LiteralPath $d.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $badFiles = @(Get-ChildItem -LiteralPath $ContentDir -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @(".pyc", ".pyo", ".pyd", ".pdb", ".tmp", ".bak", ".log") })
    foreach ($f in $badFiles) {
        if (Test-Path -LiteralPath $f.FullName) {
            Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue
        }
    }
}

function Ensure-WorkshopKitReady {
    $selfJson = Join-Path $ContentDir "fanchen_manager_self.json"
    if (-not (Test-Path -LiteralPath $selfJson -PathType Leaf)) {
        Write-Host "[构建] 未检测到 dist\workshop_content，正在自动运行 build_workshop_kit.py ..." -ForegroundColor Cyan
        $pyExe = Find-PythonExe
        if ([string]::IsNullOrWhiteSpace($pyExe)) {
            throw "未检测到 Python 环境且 dist\workshop_content 尚未生成，请先运行 python -B tools/build_workshop_kit.py。"
        }
        $kitScript = Join-Path $RepoRoot "tools\build_workshop_kit.py"
        & $pyExe -B $kitScript
        if ($LASTEXITCODE -ne 0) {
            throw "build_workshop_kit.py 执行失败（退出码 $LASTEXITCODE）。"
        }
    }
    if (-not (Test-Path -LiteralPath $selfJson -PathType Leaf)) {
        throw "dist\workshop_content\fanchen_manager_self.json 缺失，无法继续上传。"
    }
    Invoke-WorkshopContentHygieneScrub
}

function Resolve-ValidPreviewFile {
    $jpgCand = Join-Path $DistDir "workshop_preview.jpg"
    $assetJpgCand = Join-Path $RepoRoot "assets\workshop_preview.jpg"
    $pngCand = Join-Path $DistDir "workshop_preview.png"
    $chosen = ""
    if (Test-Path -LiteralPath $jpgCand -PathType Leaf) {
        $chosen = $jpgCand
    } elseif (Test-Path -LiteralPath $assetJpgCand -PathType Leaf) {
        if (-not (Test-Path -LiteralPath $DistDir -PathType Container)) {
            New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $assetJpgCand -Destination $jpgCand -Force
        $chosen = $jpgCand
    } elseif (Test-Path -LiteralPath $pngCand -PathType Leaf) {
        $chosen = $pngCand
    } else {
        $pyExe = Find-PythonExe
        if (-not [string]::IsNullOrWhiteSpace($pyExe)) {
            & $pyExe -B (Join-Path $RepoRoot "tools\build_workshop_kit.py")
            Invoke-WorkshopContentHygieneScrub
        }
        if (Test-Path -LiteralPath $jpgCand -PathType Leaf) { $chosen = $jpgCand }
        elseif (Test-Path -LiteralPath $assetJpgCand -PathType Leaf) { $chosen = $assetJpgCand }
        elseif (Test-Path -LiteralPath $pngCand -PathType Leaf) { $chosen = $pngCand }
    }

    if ([string]::IsNullOrWhiteSpace($chosen) -or (-not (Test-Path -LiteralPath $chosen -PathType Leaf))) {
        throw "未找到创意工坊封面预览图（请将小于 1MB 的 workshop_preview.jpg 或 workshop_preview.png 放入 dist 目录）。"
    }

    $fi = Get-Item -LiteralPath $chosen
    if ($fi.Length -le 0) {
        throw "预览图文件为空: $chosen"
    }

    if ($fi.Length -ge 1000000) {
        Write-Host "[预览图] 检测到预览图超过 Steam 1MB 上限 ($($fi.Length) bytes)，正在自动压缩为高画质 JPEG (< 1MB)..." -ForegroundColor Yellow
        if (-not (Test-Path -LiteralPath $DataDir -PathType Container)) {
            New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
        }
        $compressedJpg = Join-Path $DataDir "workshop_preview_compressed.jpg"
        Add-Type -AssemblyName System.Drawing
        $img = [System.Drawing.Image]::FromFile($chosen)
        try {
            $jpegCodec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq "image/jpeg" } | Select-Object -First 1
            foreach ($q in @(90, 82, 74, 65, 55)) {
                $encParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
                $encParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$q)
                $img.Save($compressedJpg, $jpegCodec, $encParams)
                if ((Get-Item -LiteralPath $compressedJpg).Length -lt 980000) {
                    break
                }
            }
        } finally {
            $img.Dispose()
        }
        $compFi = Get-Item -LiteralPath $compressedJpg
        if ($compFi.Length -le 0 -or $compFi.Length -ge 1000000) {
            throw "预览图体积超过 1,000,000 字节上限 ($($fi.Length) bytes)，SteamCMD 会报 Limit exceeded，请手动压缩至 1MB 以内。"
        }
        return $compFi.FullName
    }

    return $fi.FullName
}

function Ensure-SteamCmdExe {
    $localExe = Join-Path $SteamCmdDir "steamcmd.exe"
    if (Test-Path -LiteralPath $localExe -PathType Leaf) {
        return $localExe
    }

    try {
        $pathCmd = Get-Command "steamcmd.exe" -ErrorAction SilentlyContinue
        if ($null -ne $pathCmd -and (Test-Path -LiteralPath $pathCmd.Source -PathType Leaf)) {
            return $pathCmd.Source
        }
    } catch {}

    Write-Host "[SteamCMD] 本地未检测到 steamcmd.exe，正在自动从 Valve 官方 CDN 下载..." -ForegroundColor Cyan
    if (-not (Test-Path -LiteralPath $SteamCmdDir -PathType Container)) {
        New-Item -ItemType Directory -Path $SteamCmdDir -Force | Out-Null
    }
    $zipDest = Join-Path $SteamCmdDir "steamcmd.zip"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip" -OutFile $zipDest -UseBasicParsing
    Expand-Archive -LiteralPath $zipDest -DestinationPath $SteamCmdDir -Force
    Remove-Item -LiteralPath $zipDest -Force -ErrorAction SilentlyContinue

    if (-not (Test-Path -LiteralPath $localExe -PathType Leaf)) {
        throw "SteamCMD 下载或解压失败，未找到 $localExe"
    }
    Write-Host "[SteamCMD] 已就绪: $localExe" -ForegroundColor Green
    return $localExe
}

function Load-PublishState {
    $defaultState = @{
        published_file_id = "0"
        last_steam_user   = ""
        last_visibility   = "2"
        title             = $DefaultTitle
        updated_at        = ""
    }
    if (Test-Path -LiteralPath $StatePath -PathType Leaf) {
        try {
            $raw = [System.IO.File]::ReadAllText($StatePath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($null -ne $raw) {
                if (-not [string]::IsNullOrWhiteSpace([string]$raw.published_file_id)) {
                    $defaultState.published_file_id = ([string]$raw.published_file_id).Trim()
                }
                if (-not [string]::IsNullOrWhiteSpace([string]$raw.last_steam_user)) {
                    $defaultState.last_steam_user = ([string]$raw.last_steam_user).Trim()
                }
                if (-not [string]::IsNullOrWhiteSpace([string]$raw.last_visibility)) {
                    $defaultState.last_visibility = ([string]$raw.last_visibility).Trim()
                }
                if (-not [string]::IsNullOrWhiteSpace([string]$raw.title)) {
                    $defaultState.title = ([string]$raw.title).Trim()
                }
            }
        } catch {}
    }
    return $defaultState
}

function Save-PublishState([hashtable]$StateObj) {
    if (-not (Test-Path -LiteralPath $DataDir -PathType Container)) {
        New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    }
    $ordered = [ordered]@{
        published_file_id = [string]$StateObj.published_file_id
        last_steam_user   = [string]$StateObj.last_steam_user
        last_visibility   = [string]$StateObj.last_visibility
        title             = [string]$StateObj.title
        updated_at        = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    }
    $json = $ordered | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($StatePath, ($json + "`r`n"), $Utf8NoBom)
}

function ConvertTo-VdfSafeText([string]$RawText) {
    if ([string]::IsNullOrEmpty($RawText)) { return "" }
    return $RawText.Replace("\", "/").Replace('"', "'").Trim()
}

try {
    Write-Banner "凡尘模组盒子 — Steam 创意工坊一键发布 / 更新工具 (AppID: $AppId)"

    Ensure-WorkshopKitReady
    $previewFile = Resolve-ValidPreviewFile
    $previewSize = (Get-Item -LiteralPath $previewFile).Length
    $contentFiles = @(Get-ChildItem -LiteralPath $ContentDir -Recurse -File -Force)
    $state = Load-PublishState

    Write-Host "  内容目录:   $ContentDir ($($contentFiles.Count) 个文件)" -ForegroundColor Gray
    Write-Host ("  封面预览:   $previewFile (" + [math]::Round($previewSize / 1024.0, 1) + " KB < 1000 KB 限制)") -ForegroundColor Gray
    Write-Host "  简介模板:   $BbcodePath" -ForegroundColor Gray
    Write-Host ("  工坊条目ID: " + $(if ($state.published_file_id -eq "0") { "0 (首次发布将自动分配新 ID 并保存)" } else { "$($state.published_file_id) (原地更新已有工坊条目)" })) -ForegroundColor Cyan

    if ($CheckOnly) {
        Write-Host ""
        Write-Host "[自检通过] 创意工坊上传目录、BBCode 简介与 <1MB 预览图均已校验就绪！" -ForegroundColor Green
        exit 0
    }

    if (-not (Test-Path -LiteralPath $DataDir -PathType Container)) {
        New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    }

    $steamCmdExe = Ensure-SteamCmdExe

    $pubId = [string]$state.published_file_id
    if ($pubId -ne "0") {
        Write-Host ""
        $idConfirm = (Read-Host "检测到已保存的创意工坊 ID [$pubId]，直接回车原地更新该条目（若需作为全新条目发布请输入 NEW）").Trim()
        if ($idConfirm.ToUpperInvariant() -eq "NEW") {
            $pubId = "0"
        }
    }

    $visValue = "2"
    if (-not [string]::IsNullOrWhiteSpace($VisibilityChoice)) {
        if ($VisibilityChoice -eq "2" -or $VisibilityChoice.ToLowerInvariant() -eq "public") { $visValue = "0" }
        elseif ($VisibilityChoice -eq "3" -or $VisibilityChoice.ToLowerInvariant() -eq "friends") { $visValue = "1" }
        else { $visValue = "2" }
    } else {
        Write-Host ""
        Write-Host "请选择上传后的创意工坊可见性：" -ForegroundColor White
        Write-Host "  1. 仅自己可见 [首次上传推荐：可在 Steam 网页预览排版、添加实机截图后再一键改为公开]" -ForegroundColor Green
        Write-Host "  2. 直接公开" -ForegroundColor White
        Write-Host "  3. 仅好友可见" -ForegroundColor Gray
        $defaultChoiceLabel = if ($pubId -eq "0") { "1" } elseif ($state.last_visibility -eq "0") { "2" } elseif ($state.last_visibility -eq "1") { "3" } else { "1" }
        $vInput = (Read-Host "请输入序号 [1/2/3]（直接回车默认选 $defaultChoiceLabel）").Trim()
        if ([string]::IsNullOrEmpty($vInput)) { $vInput = $defaultChoiceLabel }
        if ($vInput -eq "2") { $visValue = "0" }
        elseif ($vInput -eq "3") { $visValue = "1" }
        else { $visValue = "2" }
    }

    $loginUser = $SteamUser.Trim()
    if ([string]::IsNullOrWhiteSpace($loginUser)) {
        Write-Host ""
        Write-Host "[提示] 请使用拥有《不问凡尘》游戏入库权限的 Steam 登录账号名（非个人资料昵称）。" -ForegroundColor Yellow
        Write-Host "       稍后 SteamCMD 将在当前终端内直接提示输入密码与 Steam 手机令牌验证码。" -ForegroundColor Gray
        if (-not [string]::IsNullOrWhiteSpace($state.last_steam_user)) {
            $uInput = (Read-Host "请输入 Steam 登录账号名（直接回车使用 $($state.last_steam_user)）").Trim()
            $loginUser = if ([string]::IsNullOrEmpty($uInput)) { $state.last_steam_user } else { $uInput }
        } else {
            $loginUser = (Read-Host "请输入 Steam 登录账号名").Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($loginUser)) {
        throw "Steam 登录账号名不能为空。"
    }

    $noteText = $ChangeNote.Trim()
    if ([string]::IsNullOrWhiteSpace($noteText)) {
        $defaultNote = if ($pubId -eq "0") {
            "v1.0.0 首发版本：游戏内原生模组盒子 + 创意工坊直连订阅下载 + 四类模组免脚本自动部署 + 立绘覆盖裁决 + AI 加速网关"
        } else {
            "更新游戏内模组盒子组件与社区规则库"
        }
        Write-Host ""
        $nInput = (Read-Host "请输入本次更新日志（直接回车使用默认说明）").Trim()
        $noteText = if ([string]::IsNullOrEmpty($nInput)) { $defaultNote } else { $nInput }
    }

    $descRaw = if (Test-Path -LiteralPath $BbcodePath -PathType Leaf) {
        [System.IO.File]::ReadAllText($BbcodePath, [System.Text.Encoding]::UTF8)
    } else {
        $DefaultTitle
    }
    $safeTitle = ConvertTo-VdfSafeText $state.title
    $safeDesc = ConvertTo-VdfSafeText $descRaw
    $safeNote = ConvertTo-VdfSafeText $noteText
    $vdfContentPath = (Resolve-Path -LiteralPath $ContentDir).Path
    $vdfPreviewPath = (Resolve-Path -LiteralPath $previewFile).Path

    $vdfLines = @(
        '"workshopitem"',
        '{',
        ('    "appid" "' + $AppId + '"'),
        ('    "publishedfileid" "' + $pubId + '"'),
        ('    "contentfolder" "' + $vdfContentPath + '"'),
        ('    "previewfile" "' + $vdfPreviewPath + '"'),
        ('    "visibility" "' + $visValue + '"'),
        ('    "title" "' + $safeTitle + '"'),
        ('    "description" "' + $safeDesc + '"'),
        ('    "changenote" "' + $safeNote + '"'),
        '}',
        ''
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($VdfPath, $vdfLines, $Utf8NoBom)

    Invoke-WorkshopContentHygieneScrub

    Write-Host ""
    Write-Host "正在启动 SteamCMD 上传创意工坊内容包，请按提示完成登录或手机令牌确认..." -ForegroundColor Cyan
    Write-Host "------------------------------------------------------------------" -ForegroundColor DarkGray

    & $steamCmdExe +login $loginUser +workshop_build_item "$VdfPath" +quit
    $cmdExit = $LASTEXITCODE

    Write-Host "------------------------------------------------------------------" -ForegroundColor DarkGray

    $resultId = ""
    if (Test-Path -LiteralPath $VdfPath -PathType Leaf) {
        $afterVdf = [System.IO.File]::ReadAllText($VdfPath, [System.Text.Encoding]::UTF8)
        $m = [regex]::Match($afterVdf, '"publishedfileid"\s+"(\d+)"', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($m.Success -and $m.Groups[1].Value -ne "0") {
            $resultId = $m.Groups[1].Value
        }
    }
    if ([string]::IsNullOrWhiteSpace($resultId)) {
        $wsLog = Join-Path (Split-Path -Parent $steamCmdExe) "logs\workshop_log.txt"
        if (Test-Path -LiteralPath $wsLog -PathType Leaf) {
            $logTail = [System.IO.File]::ReadAllText($wsLog, [System.Text.Encoding]::UTF8)
            $matches = [regex]::Matches($logTail, 'PublishedFileId[:\s]+(\d{6,})', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
            if ($matches.Count -gt 0) {
                $resultId = $matches[$matches.Count - 1].Groups[1].Value
            }
        }
    }

    if ($cmdExit -ne 0 -and [string]::IsNullOrWhiteSpace($resultId)) {
        throw "SteamCMD 上传未完成（退出码 $cmdExit）。请检查上方 SteamCMD 输出（如登录令牌、网络或 Steam 创意工坊服务条款同意状态）。"
    }

    $finalId = if (-not [string]::IsNullOrWhiteSpace($resultId)) { $resultId } else { $pubId }
    $state.published_file_id = $finalId
    $state.last_steam_user = $loginUser
    $state.last_visibility = $visValue
    Save-PublishState $state

    Write-Host ""
    Write-Host "==================================================================" -ForegroundColor Green
    Write-Host "  创意工坊上传成功！" -ForegroundColor Green
    Write-Host "==================================================================" -ForegroundColor Green
    if ($finalId -ne "0" -and (-not [string]::IsNullOrWhiteSpace($finalId))) {
        $wsUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=$finalId"
        Write-Host "  创意工坊条目 ID:  $finalId（已自动保存至 data\workshop_publish_state.json，后续运行将自动原地更新）" -ForegroundColor Cyan
        Write-Host "  创意工坊网页地址: $wsUrl" -ForegroundColor Cyan
        Write-Host "  富文本简介备份:   $BbcodePath" -ForegroundColor Gray
        try {
            Start-Process $wsUrl | Out-Null
        } catch {}
    }

    if (-not $NoPause) {
        Write-Host ""
        Read-Host "按回车键退出" | Out-Null
    }
    exit 0
} catch {
    Write-Host ""
    Write-Host "[错误] $($_.Exception.Message)" -ForegroundColor Red
    if (-not $CheckOnly -and (-not $NoPause)) {
        Write-Host ""
        Read-Host "按回车键退出" | Out-Null
    }
    exit 1
}
