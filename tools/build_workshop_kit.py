#!/usr/bin/env python3
"""Steam Workshop Content Kit Builder & Zero-Trust Forensic Auditor for FanChenModManager.

Produces:
- dist/workshop_content/             (Complete Steam Workshop upload directory with fanchen_manager_self.json)
- dist/workshop_description_bbcode.txt (Polished Steam Workshop BBCode description)
- dist/workshop_preview.png          (Default 1280x720 <1MB cover card if user hasn't supplied custom preview)
- dist/FanChenModManager_v1.0.0_*.zip (Synchronized GitHub/standalone release archives)
"""

from __future__ import annotations

import json
import os
import shutil
import struct
import subprocess
import sys
import zlib
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from tools.build_release import (
    BASELINE_STAGE_DIR,
    DIST_DIR,
    _baseline_is_complete,
    _is_clean_baseline_relpath,
    _verify_bat_crlf,
    _verify_prebuilt_csharp_binaries,
    audit_release_directory,
    build_all_releases,
    try_harvest_clean_bepinex_baseline,
)

WORKSHOP_VERSION = "1.0.0"
GITHUB_REPO_URL = "https://github.com/quiet-lantern124/FanChenModManager"
WORKSHOP_CONTENT_DIR = DIST_DIR / "workshop_content"
WORKSHOP_BBCODE_PATH = DIST_DIR / "workshop_description_bbcode.txt"
ASSETS_PREVIEW_JPG = PROJECT_ROOT / "assets" / "workshop_preview.jpg"
WORKSHOP_DEFAULT_PREVIEW_PNG = DIST_DIR / "workshop_preview.png"
WORKSHOP_CUSTOM_PREVIEW_JPG = DIST_DIR / "workshop_preview.jpg"
STEAM_PREVIEW_MAX_BYTES = 1_000_000

_WORKSHOP_USER_GUIDE_TXT = (
    "====================================================================\r\n"
    "  凡尘模组盒子 (FanChenModManager) — Steam 创意工坊三步使用指南\r\n"
    "====================================================================\r\n"
    "\r\n"
    "【第一步：首次 3 秒激活（仅需操作一次）】\r\n"
    "  1. 确保《不问凡尘》(WorldApart.exe) 当前已关闭。\r\n"
    "  2. 双击本文件夹内的「一键安装到游戏.bat」，直接按回车（默认选 1）。\r\n"
    "  3. 脚本会自动定位游戏目录、部署或修复 BepInEx 6 运行底座，并装入游戏内模组盒子。\r\n"
    "  * 无需安装 Python！首次安装完成后，后续创意工坊每次推送新版本，\r\n"
    "    在您启动《不问凡尘》时都会自动完成无感同步更新，无需再次手动运行脚本！\r\n"
    "\r\n"
    "【第二步：在游戏内直接使用】\r\n"
    "  1. 通过 Steam 正常启动《不问凡尘》。\r\n"
    "  2. 在游戏标题主菜单直接点击「模组盒子」按钮，或在任意界面按 F9 键呼出面板：\r\n"
    "     - 已装模组：一键启停功能扩展与角色外观包，支持《言灵》《记忆增强》《仙途有声》等全部四类打包格式免跑脚本自动部署；\r\n"
    "     - 创意工坊：游戏内直接浏览、搜索、按热度/好评筛选工坊模组，一键订阅并查看实时下载进度条；\r\n"
    "     - 外观裁决：多个外观包修改同一角色（如苏倾盏、莲心等）时，并排对比立绘一键点选生效形象；\r\n"
    "     - 参数配置：全中文可视化调整各模组 .cfg 参数与快捷键；\r\n"
    "     - 冲突与诊断：自动检测重复旧插件、高危崩溃项与热键冲突，一键自动修复；\r\n"
    "     - AI 与存档：快速切换模型与极速思考档位、创建或恢复游戏存档快照、一键还原纯净原版。\r\n"
    "\r\n"
    "【第三步：可选桌面大屏面板与本地 AI 加速网关（需 Python 3.12+）】\r\n"
    "  - 若需使用内置 Google Gemini / DeepSeek / OpenAI 本地低延迟代理网关（127.0.0.1:18765/v1）\r\n"
    "    或浏览器宽屏管理面板（127.0.0.1:18760），安装 Python 3.12+ 后双击「启动凡尘模组盒子.bat」即可。\r\n"
    "\r\n"
    f"开源仓库与永久镜像：{GITHUB_REPO_URL}\r\n"
)

# Note: Zero raw double-quote (") characters so Valve's SteamCMD KeyValues VDF parser parses multiline BBCode 100% intact.
_WORKSHOP_DESCRIPTION_BBCODE = f"""[h1]凡尘模组盒子 (FanChenModManager) v{WORKSHOP_VERSION}[/h1]
专为《不问凡尘》打造的[b]游戏内原生模组中心 + 创意工坊直连下载器 + 角色立绘覆盖裁决 + 本地 AI 加速网关[/b]。
原生融入游戏黑曜石古铜金水墨视觉风格，免装 Python 即可在游戏内一站式管理全部创意工坊与本地模组！

[h2]3 秒首次激活说明（仅首次订阅需点一次，后续更新进游戏自动同步！）[/h2]
由于 Steam 创意工坊仅将文件下载至工坊缓存目录，首次订阅后请执行一次引导挂载：
[list=1]
[*]确保《不问凡尘》已关闭，在 Steam 库右键《不问凡尘》 -> [b]属性[/b] -> [b]已安装文件 / 创意工坊[/b]，打开本模组所在本地文件夹（路径位于 [code]steamapps/workshop/content/4209920/[/code] 下）；
[*]双击运行目录内的 [b]「一键安装到游戏.bat」[/b]，直接按回车（默认选 [b]1[/b]）即可自动定位游戏并完成底座与插件安装（全程无需安装 Python，亦随时支持无损卸载）；
[*]正常启动游戏，在[b]标题主菜单点击「模组盒子」[/b]或随时按快捷键 [b]F9[/b] 即可打开！
[/list]
[i]* 贴心自动热更新：完成上述首次激活后，今后本工坊发布任何版本更新，您每次启动游戏时都会在启动前毫秒级自动同步最新插件与规则库，再也不用手动复制覆盖！[/i]

[h2]六大核心能力[/h2]
[list]
[*][b]标题页原生「模组盒子」+ F9 随时呼出[/b]：与《不问凡尘》原生设置面板同源古铜金水墨 UI，支持顶栏自由拖拽与双端状态实时同步。
[*][b]游戏内直连创意工坊检索与高速下载[/b]：后台预热秒开，支持按「全部 / 功能扩展 / 角色外观 / 已订阅」分类与「近期热门 / 好评星级 / 最多订阅 / 最新发布」排序；无需切出游戏即可一键订阅、取消订阅并查看实时下载进度条。
[*][b]四类模组免跑脚本全自动无锁部署[/b]：完整兼容《不问凡尘》生态全部四种模组形态——① 原生角色外观包（[code]mod.json + spaces/[/code]）、② [code]A1/[/code] 目录镜像扩展（如《仙途有声更有情》，支持游戏内免重启实时热开关）、③ 嵌套 [code].zip[/code] 插件包（如《AI 角色记忆与人格增强》）、④ [code]Payload/[/code] 安装器载荷扩展（如《言灵》）。无需再手动运行各模组附带的覆盖脚本，停用或重装时 100% 保护您已修改的 [code].cfg[/code] 参数配置！
[*][b]多外观包同角色立绘并排点选裁决[/b]：同时订阅多个美化包修改同一位角色（如苏倾盏、莲心、谢锦雪等）时，自动列出冲突角色并排展示立绘缩略图，点选谁即锁定谁生效，自动合成高优先级覆盖层且绝不破坏工坊源文件。
[*][b]全中文可视化调参 + 四维冲突诊断一键修复[/b]：自动提取 [code]BepInEx/config/*.cfg[/code] 中文注释说明渲染开关与输入框；精准识别旧版重复插件（如残留 [code]AIRealityBridge.dll[/code]）、多引导器共存冲突、高危崩溃配置项与热键冲突，支持一键自动修复。
[*][b]存档快照保险箱 + 本地 Gemini / DeepSeek AI 加速网关[/b]：游戏内随时创建与回滚存档快照，或一键救援还原纯净原版；可选运行「启动凡尘模组盒子.bat」（需 Python 3.12+）开启桌面大屏管理端与本地 [code]127.0.0.1:18765/v1[/code] 统一 AI 网关（自动复用系统代理并为 Gemini 自动匹配最低延迟思考档位，显著加快 NPC 对话响应）。
[/list]

[h2]开源仓库与永久镜像[/h2]
本项目遵循 MIT 协议 100% 开源，零遥测、零外网私服依赖、纯本地运行：
[url={GITHUB_REPO_URL}]{GITHUB_REPO_URL}[/url]
"""


def _write_pure_python_fallback_png(dest_png: Path, width: int = 1280, height: int = 720) -> None:
    """Pure-stdlib zlib PNG generator fallback (dark obsidian card with antique bronze-gold frame)."""
    bg = (20, 18, 15)
    panel = (28, 25, 21)
    gold = (198, 161, 91)
    jade = (46, 139, 94)

    rows: list[bytes] = []
    for y in range(height):
        row = bytearray(1 + width * 3)
        row[0] = 0  # Filter type 0 (None)
        in_outer_border = (24 <= x_check < width - 24 if False else False)
        for x in range(width):
            r, g, b = bg
            if 28 <= x < width - 28 and 28 <= y < height - 28:
                if x in (28, 29, 30, width - 31, width - 30, width - 29) or y in (
                    28,
                    29,
                    30,
                    height - 31,
                    height - 30,
                    height - 29,
                ):
                    r, g, b = gold
                elif 44 <= x < width - 44 and 44 <= y < height - 44:
                    if x in (44, width - 45) or y in (44, height - 45):
                        r, g, b = (115, 93, 54)
                    else:
                        r, g, b = panel
                        if 140 <= x < width - 140 and y in (358, 359, 360):
                            r, g, b = gold
                        elif 420 <= x < width - 420 and y in (410, 411):
                            r, g, b = jade
            off = 1 + x * 3
            row[off] = r
            row[off + 1] = g
            row[off + 2] = b
        rows.append(bytes(row))

    raw_data = b"".join(rows)
    compressed = zlib.compress(raw_data, level=9)

    def _chunk(tag: bytes, payload: bytes) -> bytes:
        crc = zlib.crc32(tag + payload) & 0xFFFFFFFF
        return struct.pack(">I", len(payload)) + tag + payload + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    png_bytes = b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", ihdr) + _chunk(b"IDAT", compressed) + _chunk(b"IEND", b"")
    dest_png.write_bytes(png_bytes)


def ensure_workshop_preview_image() -> Path:
    """Ensure a valid <1MB Steam Workshop preview image exists in dist/ (preferring assets/workshop_preview.jpg)."""
    DIST_DIR.mkdir(parents=True, exist_ok=True)
    if ASSETS_PREVIEW_JPG.is_file() and 0 < ASSETS_PREVIEW_JPG.stat().st_size < STEAM_PREVIEW_MAX_BYTES:
        shutil.copy2(ASSETS_PREVIEW_JPG, WORKSHOP_CUSTOM_PREVIEW_JPG)
        return WORKSHOP_CUSTOM_PREVIEW_JPG

    for existing in (WORKSHOP_CUSTOM_PREVIEW_JPG, WORKSHOP_DEFAULT_PREVIEW_PNG):
        if existing.is_file() and 0 < existing.stat().st_size < STEAM_PREVIEW_MAX_BYTES:
            return existing
    ps_exe = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32" / "WindowsPowerShell" / "v1.0" / "powershell.exe"
    if ps_exe.is_file():
        ps_script = r"""
param([string]$OutPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap(1280, 720)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

$rectAll = New-Object System.Drawing.Rectangle(0, 0, 1280, 720)
$bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $rectAll,
    [System.Drawing.Color]::FromArgb(255, 22, 19, 16),
    [System.Drawing.Color]::FromArgb(255, 34, 29, 24),
    45.0
)
$g.FillRectangle($bgBrush, $rectAll)

$outerPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 198, 161, 91), 3.0)
$innerPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(140, 145, 116, 63), 1.5)
$g.DrawRectangle($outerPen, 32, 32, 1216, 656)
$g.DrawRectangle($innerPen, 46, 46, 1188, 628)

$goldBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 226, 192, 125))
$creamBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 245, 239, 226))
$mutedBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 186, 174, 154))
$pillBg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(220, 31, 105, 70))
$pillBorder = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 82, 196, 140), 1.5)

$sfCenter = New-Object System.Drawing.StringFormat
$sfCenter.Alignment = [System.Drawing.StringAlignment]::Center
$sfCenter.LineAlignment = [System.Drawing.StringAlignment]::Center

$fontTag = New-Object System.Drawing.Font('Microsoft YaHei UI', 16, [System.Drawing.FontStyle]::Bold)
$fontTitle = New-Object System.Drawing.Font('Microsoft YaHei UI', 58, [System.Drawing.FontStyle]::Bold)
$fontSub = New-Object System.Drawing.Font('Microsoft YaHei UI', 22, [System.Drawing.FontStyle]::Regular)
$fontChip = New-Object System.Drawing.Font('Microsoft YaHei UI', 16, [System.Drawing.FontStyle]::Bold)

$g.DrawString('《不问凡尘》开源原生模组管理中心 · 免 Python 一键部署', $fontTag, $goldBrush, (New-Object System.Drawing.RectangleF(0, 130, 1280, 40)), $sfCenter)
$g.DrawString('凡 尘 模 组 盒 子', $fontTitle, $creamBrush, (New-Object System.Drawing.RectangleF(0, 210, 1280, 115)), $sfCenter)
$g.DrawLine($outerPen, 280, 355, 1000, 355)
$g.DrawString('标题页原生入口 (F9)  ·  工坊直连订阅下载  ·  角色立绘覆盖裁决  ·  AI 极速网关', $fontSub, $mutedBrush, (New-Object System.Drawing.RectangleF(0, 385, 1280, 55)), $sfCenter)

$chips = @('四类模组免脚本自动部署', '无损中文参数配置', '四维冲突一键修复', '存档快照与自动热更新')
$startX = 115
foreach ($c in $chips) {
    $r = New-Object System.Drawing.Rectangle($startX, 495, 250, 54)
    $g.FillRectangle($pillBg, $r)
    $g.DrawRectangle($pillBorder, $r)
    $g.DrawString($c, $fontChip, $creamBrush, (New-Object System.Drawing.RectangleF($startX, 495, 250, 54)), $sfCenter)
    $startX += 266
}

$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()
"""
        try:
            subprocess.run(
                [
                    str(ps_exe),
                    "-NoProfile",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    ps_script,
                    str(WORKSHOP_DEFAULT_PREVIEW_PNG),
                ],
                check=True,
                capture_output=True,
                timeout=20,
            )
        except Exception:
            _write_pure_python_fallback_png(WORKSHOP_DEFAULT_PREVIEW_PNG)
    else:
        _write_pure_python_fallback_png(WORKSHOP_DEFAULT_PREVIEW_PNG)

    size_now = WORKSHOP_DEFAULT_PREVIEW_PNG.stat().st_size
    if size_now <= 0 or size_now >= STEAM_PREVIEW_MAX_BYTES:
        _write_pure_python_fallback_png(WORKSHOP_DEFAULT_PREVIEW_PNG)
    return WORKSHOP_DEFAULT_PREVIEW_PNG


def stage_workshop_content() -> dict[str, int]:
    """Stage dist/workshop_content/ ready for SteamCMD workshop_build_item."""
    _verify_bat_crlf(PROJECT_ROOT / "一键安装到游戏.bat")
    _verify_bat_crlf(PROJECT_ROOT / "启动凡尘模组盒子.bat")
    if (PROJECT_ROOT / "上传到Steam创意工坊.bat").is_file():
        _verify_bat_crlf(PROJECT_ROOT / "上传到Steam创意工坊.bat")

    csharp_binaries = _verify_prebuilt_csharp_binaries()
    try_harvest_clean_bepinex_baseline()

    if WORKSHOP_CONTENT_DIR.exists():
        shutil.rmtree(WORKSHOP_CONTENT_DIR)
    WORKSHOP_CONTENT_DIR.mkdir(parents=True, exist_ok=True)

    staged_files = 0

    # 1. Self-identification & auto-update manifest (prevents self-listing as a user mod!)
    self_manifest = {
        "self_package": True,
        "app": "FanChenModManager",
        "version": WORKSHOP_VERSION,
        "steam_app_id": "4209920",
        "repository": GITHUB_REPO_URL,
    }
    (WORKSHOP_CONTENT_DIR / "fanchen_manager_self.json").write_bytes(
        (json.dumps(self_manifest, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    )
    staged_files += 1

    # 2. Friendly 3-step Steam Workshop player guide
    (WORKSHOP_CONTENT_DIR / "使用说明.txt").write_bytes(_WORKSHOP_USER_GUIDE_TXT.encode("utf-8"))
    staged_files += 1

    # 3. Core entrypoints, docs, rules & web frontend
    for rel in (
        "一键安装到游戏.bat",
        "启动凡尘模组盒子.bat",
        "README.md",
        "LICENSE",
        "app.py",
        "tools/install_ingame.ps1",
        "rules/rules.json",
        "workshop_rules_db/rules.json",
        "workshop_rules_db/README.md",
        "web/index.html",
        "web/styles.css",
        "web/app.js",
    ):
        src = PROJECT_ROOT / Path(rel)
        if not src.is_file():
            raise FileNotFoundError(f"创意工坊内容包缺少必要文件: {src}")
        dst = WORKSHOP_CONTENT_DIR / Path(rel)
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dst)
        staged_files += 1

    # 4. Python standard-library backend package (strictly *.py only, zero __pycache__)
    dst_pkg_dir = WORKSHOP_CONTENT_DIR / "fanchen_mm"
    dst_pkg_dir.mkdir(parents=True, exist_ok=True)
    for py_file in sorted((PROJECT_ROOT / "fanchen_mm").glob("*.py")):
        shutil.copy2(py_file, dst_pkg_dir / py_file.name)
        staged_files += 1

    # 5. Prebuilt zero-MPDB C# In-Game, Patcher & RestartHelper binaries
    for src, _ in csharp_binaries:
        rel = src.relative_to(PROJECT_ROOT)
        dst = WORKSHOP_CONTENT_DIR / rel
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dst)
        staged_files += 1

    # 6. Bundled clean open-source BepInEx 6.0.0-be.788 IL2CPP baseline
    if _baseline_is_complete(BASELINE_STAGE_DIR):
        for dirpath, _dirnames, filenames in os.walk(BASELINE_STAGE_DIR):
            for fname in sorted(filenames):
                src = Path(dirpath) / fname
                rel_base = src.relative_to(BASELINE_STAGE_DIR).as_posix()
                if _is_clean_baseline_relpath(rel_base):
                    dst = WORKSHOP_CONTENT_DIR / "fanchen_mm" / "prebuilt" / "bepinex_baseline" / Path(rel_base)
                    dst.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src, dst)
                    staged_files += 1

    # 7. Write polished BBCode description & ensure <1MB preview image
    WORKSHOP_BBCODE_PATH.write_bytes(_WORKSHOP_DESCRIPTION_BBCODE.strip().replace("\r\n", "\n").encode("utf-8"))
    preview_file = ensure_workshop_preview_image()
    preview_size = preview_file.stat().st_size
    if preview_size <= 0 or preview_size >= STEAM_PREVIEW_MAX_BYTES:
        raise AssertionError(f"创意工坊预览图大小超出 Steam 1MB 限制: {preview_file} ({preview_size} bytes)")

    # 8. Zero-Trust Dynamic Forensic Audit on dist/workshop_content/ + BBCode file
    ws_audit = audit_release_directory(WORKSHOP_CONTENT_DIR)
    # Also audit BBCode description text via temporary check
    bbcode_text = WORKSHOP_BBCODE_PATH.read_text(encoding="utf-8")
    if '"' in bbcode_text:
        raise AssertionError("workshop_description_bbcode.txt 不应包含原始英文双引号 (\") 以免破坏 SteamCMD VDF 解析")

    return {
        "files": staged_files,
        "audited_entries": ws_audit["entries"],
        "uncompressed_bytes": ws_audit["uncompressed_bytes"],
        "preview_bytes": preview_size,
    }


def build_workshop_and_releases() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass

    ws_stats = stage_workshop_content()
    build_all_releases()

    print("=" * 66)
    print("  Steam 创意工坊内容包构建与零信任隐私审计全部通过！")
    print("=" * 66)
    print(
        f"  1. 工坊上传目录: {WORKSHOP_CONTENT_DIR} "
        f"({ws_stats['files']} 文件, {ws_stats['uncompressed_bytes'] / (1024 * 1024):.2f} MB)"
    )
    print(f"  2. 工坊 BBCode:  {WORKSHOP_BBCODE_PATH}")
    preview_used = WORKSHOP_CUSTOM_PREVIEW_JPG if WORKSHOP_CUSTOM_PREVIEW_JPG.is_file() else WORKSHOP_DEFAULT_PREVIEW_PNG
    print(f"  3. 工坊封面预览: {preview_used} ({ws_stats['preview_bytes'] / 1024:.1f} KB < 1000 KB)")
    print("  4. 下一步操作:   直接双击根目录「上传到Steam创意工坊.bat」即可一键发布/更新！")
    print("=" * 66)


if __name__ == "__main__":
    build_workshop_and_releases()
