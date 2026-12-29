#!/usr/bin/env python3
"""Public Release packager & automated Zero-Leak Privacy Auditor for FanChenModManager.

Produces:
- dist/FanChenModManager_v<version>_完整版.zip
- dist/FanChenModManager_v<version>_BepInEx纯插件包.zip

Also optionally stages a clean open-source BepInEx 6.0.0-be.788 IL2CPP baseline into
fanchen_mm/prebuilt/bepinex_baseline/ (strictly read-only from any available local
Workshop donor mod if accessible within current permissions) so the full release zip
works 100% out-of-the-box even for players with zero subscribed code mods.
"""

from __future__ import annotations

import os
import re
import shutil
import sys
import zipfile
import zlib
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import __version__ as PACKAGE_VERSION
from fanchen_mm.deployer import (
    STANDALONE_UNINSTALLER_BAT_NAME,
    render_standalone_uninstaller_bat_bytes,
)

RELEASE_TAG = f"v{PACKAGE_VERSION}"
FULL_ZIP_NAME = f"FanChenModManager_{RELEASE_TAG}_完整版.zip"
PLUGIN_ONLY_ZIP_NAME = f"FanChenModManager_{RELEASE_TAG}_BepInEx纯插件包.zip"

_WRAPPER_UNINSTALLER_BAT_LINES = (
    "@echo off",
    "chcp 65001 >nul",
    "setlocal EnableExtensions",
    "title FanChenModManager - Uninstall",
    'cd /d "%~dp0"',
    "",
    'set "PS_EXE=%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    "",
    '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\\install_ingame.ps1" -Mode Uninstall %*',
    'set "EXIT_CODE=%errorlevel%"',
    'if not "%EXIT_CODE%"=="0" (',
    "    echo.",
    "    echo [提示] 卸载未完全完成（退出码 %EXIT_CODE%），请查看上方提示信息。",
    "    pause",
    ")",
    "exit /b %EXIT_CODE%",
    "",
)


def render_wrapper_uninstaller_bat_bytes() -> bytes:
    """Return strict UTF-8 (NO BOM) + Windows CRLF bytes for the kit/full-zip wrapper uninstaller .bat."""
    return "\r\n".join(_WRAPPER_UNINSTALLER_BAT_LINES).encode("utf-8")

PREBUILT_DIR = PROJECT_ROOT / "fanchen_mm" / "prebuilt"
BASELINE_STAGE_DIR = PREBUILT_DIR / "bepinex_baseline"
DIST_DIR = PROJECT_ROOT / "dist"

_BASELINE_ROOT_FILES = frozenset({"winhttp.dll", "doorstop_config.ini", ".doorstop_version"})
_BASELINE_PREFIXES = ("dotnet/", "bepinex/core/", "bepinex/unity-libs/")

# Clean, personal-path-free Doorstop 4.5 config for BepInEx 6 IL2CPP
_CLEAN_DOORSTOP_INI = (
    "[General]\r\n"
    "enabled = true\r\n"
    "target_assembly = BepInEx\\core\\BepInEx.Unity.IL2CPP.dll\r\n"
    "redirect_output_log = false\r\n"
    "boot_config_override =\r\n"
    "ignore_disable_switch = false\r\n"
    "\r\n"
    "[UnityMono]\r\n"
    "dll_search_path_override =\r\n"
    "debug_enabled = false\r\n"
    "debug_address = 127.0.0.1:10000\r\n"
    "debug_suspend = false\r\n"
    "\r\n"
    "[Il2Cpp]\r\n"
    "coreclr_path = dotnet\\coreclr.dll\r\n"
    "corlib_dir = dotnet\r\n"
)

_PLUGIN_ONLY_INSTALL_NOTE = (
    "凡尘模组盒子 (FanChenModManager) — BepInEx 6 纯插件包安装与卸载说明\r\n"
    "================================================================\r\n"
    "适用对象：游戏目录已安装过 BepInEx 6 (6.0.0-be.788 IL2CPP) 底座的玩家。\r\n"
    "（若你的游戏尚未安装 BepInEx 6，请下载「完整版」并双击「一键安装到游戏.bat」。）\r\n"
    "\r\n"
    "【安装步骤】\r\n"
    "1. 确保《不问凡尘》(WorldApart.exe) 已关闭。\r\n"
    "2. 将本压缩包内的 BepInEx 文件夹（及同级「卸载凡尘模组盒子.bat」）解压覆盖到游戏根目录（WorldApart.exe 所在目录）。\r\n"
    "3. 启动游戏，在标题主菜单点击「模组盒子」按钮或按 F9 键即可打开游戏内模组中心。\r\n"
    "\r\n"
    "【一键卸载（推荐，不依赖创意工坊目录）】\r\n"
    "- 关闭游戏后，直接双击游戏根目录或 BepInEx 目录内的「卸载凡尘模组盒子.bat」按提示确认即可。\r\n"
    "- 卸载仅清理本盒子自身组件，100% 保留游戏存档、BepInEx 底座与其他模组。\r\n"
    "\r\n"
    "【手动彻底卸载路径清单（请务必先删除第 1 项 Patcher）】\r\n"
    "1. BepInEx\\patchers\\FanChenModManager.Patcher\r\n"
    "2. BepInEx\\plugins\\FanChenModManager.InGame\r\n"
    "3. BepInEx\\cache\\FanChenRestartHelper\r\n"
    "4. BepInEx\\cache\\FanChenModManager\r\n"
    "5. BepInEx\\cache\\FanChenModManagerData\r\n"
    "6. BepInEx\\config\\FanChenModManager 目录，以及 BepInEx\\config\\ 下的 FanChenModManager.bridge.json / FanChenModManager.catalog.json / FanChenModManager.pending_ops.json / FanChenModManager.rules.json / com.fanchen.modmanager.ingame.cfg\r\n"
    "7. （可选）%USERPROFILE%\\AppData\\LocalLow\\Nuverse\\WorldApart\\FanChenModManagerData 与 Mods\\_fanchen_override\r\n"
    "8. 如您在 Steam 创意工坊订阅了「凡尘模组盒子」(3863786193)，请同步在工坊页面取消订阅。\r\n"
)

# Forbidden archive path fragments (case-insensitive; zero hardcoded machine names)
_FORBIDDEN_PATH_TOKENS = (
    "data/config.json",
    "data/manager_state.json",
    "data/deploy_manifest.json",
    "data/pending_ops.json",
    "data/ai_provider_keys.json",
    "ai_provider_keys.json",
    "data/workshop_meta_cache.json",
    "data/workshop_browse_cache.json",
    "workshop_browse_cache.json",
    "data/thumbs",
    "thumbs/",
    "interop_rebuilt_notice.json",
    "data/ingame_catalog.json",
    "data/backups",
    "data/local_mods",
    "data/tools",
    "storagev1",
    ".ref_cache",
    "__pycache__",
    "bepinex/interop/",
    "logoutput.log",
    "player.log",
)

# Real credential patterns forbidden across ALL files (including Python & C#/.NET binaries)
_REAL_SECRET_REGEXES = (
    re.compile(rb"AQ\.[A-Za-z0-9_\-\.]{16,}"),
    re.compile(rb"AIza[A-Za-z0-9_\-]{16,}"),
    re.compile(rb"\bsk-(?:proj-|ant-[a-z0-9]+-)?(?=[A-Za-z0-9_\-]{20,}\b)[A-Za-z0-9_\-]*[0-9][A-Za-z0-9_\-]*\b"),
)

_GENERIC_ENV_NAMES = frozenset({
    "users",
    "user",
    "player",
    "public",
    "default",
    "admin",
    "administrator",
    "runner",
    "root",
    "home",
    "workspace",
    "workspaces",
    "personal",
    "projects",
    "project",
    "repos",
    "repo",
    "source",
    "src",
    "code",
    "dev",
    "github",
    "gitlab",
    "program files",
    "program files (x86)",
    "windows",
})


def _compute_dynamic_personal_tokens() -> list[str]:
    """Compute build-machine username & ancestor path tokens dynamically at runtime.

    Never hardcodes any personal identifier inside source files committed to Git.
    """
    tokens: list[str] = []
    seen: set[str] = set()

    def _add(tok: str) -> None:
        key = tok.lower()
        if tok and key not in seen:
            seen.add(key)
            tokens.append(tok)

    user_candidates = {
        Path.home().name.strip(),
        os.environ.get("USERNAME", "").strip(),
        os.environ.get("USER", "").strip(),
    }
    for u in sorted(user_candidates):
        if len(u) < 2 or u.lower() in _GENERIC_ENV_NAMES:
            continue
        for variant in (
            f"Users\\{u}",
            f"Users/{u}",
            f"\\{u}\\",
            f"/{u}/",
        ):
            _add(variant)

    # Include distinctive ancestor directory names above PROJECT_ROOT (e.g. parent workspace root)
    for anc in PROJECT_ROOT.resolve().parents:
        name = anc.name.strip()
        if not name or name.endswith(":") or name.lower() in _GENERIC_ENV_NAMES:
            continue
        if len(name) >= 5:
            _add(name)
        elif len(name) >= 3:
            _add(f"\\{name}\\")
            _add(f"/{name}/")

    return tokens


def _extract_embedded_mpdb_streams(raw: bytes) -> list[bytes]:
    """Decompress any embedded Roslyn Portable PDB ('MPDB' + uint32 size + raw Deflate) streams."""
    streams: list[bytes] = []
    start = 0
    while True:
        idx = raw.find(b"MPDB", start)
        if idx < 0 or idx + 8 >= len(raw):
            break
        start = idx + 4
        uncompressed_size = int.from_bytes(raw[idx + 4 : idx + 8], "little")
        if 0 < uncompressed_size <= 64 * 1024 * 1024:
            try:
                decomp = zlib.decompressobj(-15)
                data = decomp.decompress(raw[idx + 8 :], uncompressed_size + 4096)
                if data:
                    streams.append(data)
            except zlib.error:
                pass
    return streams

# Raw prefix tokens additionally forbidden in any non-.py config/doc/script/asset file
_STRICT_CONFIG_DOC_SECRET_PREFIXES = (
    b"AQ.",
    b"AIza",
    b"sk-",
)

# Copywriting guardrail: zero patronizing / audience-labeling words in packaged text
_FORBIDDEN_AUDIENCE_WORDS = (
    "轻度用户",
    "重度用户",
    "普通用户",
    "新手",
    "小白",
    "高玩",
    "专家模式",
    "傻瓜式",
)


def _is_clean_baseline_relpath(rel_posix: str) -> bool:
    norm = rel_posix.replace("\\", "/").lstrip("/")
    low = norm.lower()
    if low in _BASELINE_ROOT_FILES:
        return True
    return any(low.startswith(pref) for pref in _BASELINE_PREFIXES)


def _baseline_is_complete(folder: Path) -> bool:
    return (
        (folder / "winhttp.dll").is_file()
        and (folder / "doorstop_config.ini").is_file()
        and (folder / "dotnet" / "coreclr.dll").is_file()
        and (
            (folder / "BepInEx" / "core" / "BepInEx.Unity.IL2CPP.dll").is_file()
            or (folder / "BepInEx" / "core" / "BepInEx.Core.dll").is_file()
        )
    )


def _decode_zip_entry_name(info: zipfile.ZipInfo) -> str:
    raw = info.filename
    if info.flag_bits & 0x800:
        return raw.replace("\\", "/")
    try:
        return raw.encode("cp437").decode("gbk").replace("\\", "/")
    except (UnicodeEncodeError, UnicodeDecodeError):
        return raw.replace("\\", "/")


def _stage_baseline_from_dir(donor_root: Path, dest_root: Path) -> int:
    copied = 0
    if dest_root.exists():
        shutil.rmtree(dest_root)
    dest_root.mkdir(parents=True, exist_ok=True)

    for dirpath, _dirnames, filenames in os.walk(donor_root):
        for fname in filenames:
            src = Path(dirpath) / fname
            rel = src.relative_to(donor_root).as_posix()
            if not _is_clean_baseline_relpath(rel):
                continue
            if rel.lower() == "doorstop_config.ini":
                continue  # Write normalized clean INI afterwards
            dst = dest_root / Path(rel)
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)
            copied += 1

    (dest_root / "doorstop_config.ini").write_bytes(_CLEAN_DOORSTOP_INI.encode("utf-8"))
    copied += 1
    return copied


def _stage_baseline_from_zip(zip_path: Path, dest_root: Path) -> int:
    copied = 0
    if dest_root.exists():
        shutil.rmtree(dest_root)
    dest_root.mkdir(parents=True, exist_ok=True)

    with zipfile.ZipFile(zip_path, "r") as zf:
        prefix = ""
        for info in zf.infolist():
            name = _decode_zip_entry_name(info).lstrip("/")
            low = name.lower()
            if "bepinex/core/" in low:
                prefix = name[: low.find("bepinex/core/")]
                break
            if low.endswith("/winhttp.dll"):
                prefix = name[: low.rfind("winhttp.dll")]
                break

        prefix_low = prefix.lower()
        for info in zf.infolist():
            if info.is_dir():
                continue
            name = _decode_zip_entry_name(info).lstrip("/")
            if prefix_low and not name.lower().startswith(prefix_low):
                continue
            rel = name[len(prefix) :].lstrip("/")
            if not rel or not _is_clean_baseline_relpath(rel):
                continue
            if rel.lower() == "doorstop_config.ini":
                continue
            dst = dest_root / Path(rel)
            dst.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as src_f, dst.open("wb") as dst_f:
                shutil.copyfileobj(src_f, dst_f)
            copied += 1

    (dest_root / "doorstop_config.ini").write_bytes(_CLEAN_DOORSTOP_INI.encode("utf-8"))
    copied += 1
    return copied


def try_harvest_clean_bepinex_baseline() -> bool:
    """Attempt read-only harvesting of clean BepInEx 6.0.0-be.788 baseline if available."""
    if _baseline_is_complete(BASELINE_STAGE_DIR):
        print(f"[基线] 已存在预置纯净 BepInEx 6 底座: {BASELINE_STAGE_DIR}")
        return True

    try:
        from fanchen_mm.paths import detect_paths

        detected = detect_paths(overrides={})
        workshop_dir = detected.workshop_dir
    except (PermissionError, OSError, Exception) as exc:
        print(f"[基线] 跳过外部创意工坊探测 ({exc})")
        return False

    if workshop_dir is None:
        print("[基线] 未检测到本地创意工坊目录，跳过预置底座打包。")
        return False

    try:
        if not workshop_dir.is_dir():
            return False
        mod_dirs = sorted([p for p in workshop_dir.iterdir() if p.is_dir()], key=lambda p: p.name)
    except (PermissionError, OSError) as exc:
        print(f"[基线] 沙盒或权限限制无法读取外部工坊目录，跳过底座内置 ({exc})")
        return False

    for mod_dir in mod_dirs:
        try:
            dir_candidates = [
                mod_dir / "A1",
                mod_dir / "Payload" / "Framework",
                mod_dir,
            ]
            for cand in dir_candidates:
                if cand.is_dir() and (cand / "winhttp.dll").is_file() and (cand / "BepInEx" / "core").is_dir():
                    count = _stage_baseline_from_dir(cand, BASELINE_STAGE_DIR)
                    if _baseline_is_complete(BASELINE_STAGE_DIR):
                        print(f"[基线] 已从本地工坊模组 {mod_dir.name} 提取纯净 BepInEx 6 底座 ({count} 个文件)")
                        return True

            for zpath in sorted(mod_dir.glob("*.zip")):
                count = _stage_baseline_from_zip(zpath, BASELINE_STAGE_DIR)
                if _baseline_is_complete(BASELINE_STAGE_DIR):
                    print(f"[基线] 已从本地工坊压缩包 {zpath.name} 提取纯净 BepInEx 6 底座 ({count} 个文件)")
                    return True
        except (PermissionError, OSError, zipfile.BadZipFile):
            continue

    if BASELINE_STAGE_DIR.exists() and not _baseline_is_complete(BASELINE_STAGE_DIR):
        shutil.rmtree(BASELINE_STAGE_DIR, ignore_errors=True)
    print("[基线] 未找到包含完整 BepInEx 6 底座的工坊源，安装脚本将在玩家机器上动态提取。")
    return False


def _verify_prebuilt_csharp_binaries() -> list[tuple[Path, str]]:
    """Verify required C# prebuilt binaries exist and return (src_path, plugin_zip_arcname) pairs."""
    required = [
        (
            PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll",
            "BepInEx/plugins/FanChenModManager.InGame/FanChenModManager.InGame.dll",
        ),
        (
            PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll",
            "BepInEx/patchers/FanChenModManager.Patcher/FanChenModManager.Patcher.dll",
        ),
        (
            PREBUILT_DIR / "helper" / "FanChenRestartHelper.exe",
            "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.exe",
        ),
        (
            PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll",
            "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.dll",
        ),
        (
            PREBUILT_DIR / "helper" / "FanChenRestartHelper.runtimeconfig.json",
            "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.runtimeconfig.json",
        ),
    ]
    for src, _ in required:
        if not src.is_file() or src.stat().st_size == 0:
            raise FileNotFoundError(f"缺少预编译 C# 组件: {src}")
    return required


def _verify_bat_crlf(bat_path: Path) -> None:
    if not bat_path.is_file():
        raise FileNotFoundError(f"缺少批处理文件: {bat_path}")
    raw = bat_path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"{bat_path.name} 不能包含 UTF-8 BOM")
    if b"\r\n" not in raw or b"\n" in raw.replace(b"\r\n", b""):
        raise ValueError(f"{bat_path.name} 必须严格使用 Windows CRLF (\\r\\n) 换行且不含孤立 LF")


def build_full_release_zip(dest_zip: Path, csharp_binaries: list[tuple[Path, str]]) -> int:
    root_prefix = "FanChenModManager"
    files_to_pack: list[tuple[Path, str]] = []

    # 1. Top-level entrypoints & installers
    for rel in (
        "fanchen_manager_self.json",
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
            if rel in ("LICENSE", "fanchen_manager_self.json"):
                continue
            raise FileNotFoundError(f"发布包缺少必要文件: {src}")
        files_to_pack.append((src, f"{root_prefix}/{rel}"))

    # 2. Python backend package (strictly *.py only, zero __pycache__)
    for py_file in sorted((PROJECT_ROOT / "fanchen_mm").glob("*.py")):
        files_to_pack.append((py_file, f"{root_prefix}/fanchen_mm/{py_file.name}"))

    # 3. Prebuilt C# binaries
    for src, _ in csharp_binaries:
        rel = src.relative_to(PROJECT_ROOT).as_posix()
        files_to_pack.append((src, f"{root_prefix}/{rel}"))

    # 4. Optional clean BepInEx 6 baseline (strictly filtered through _is_clean_baseline_relpath)
    if _baseline_is_complete(BASELINE_STAGE_DIR):
        for dirpath, _dirnames, filenames in os.walk(BASELINE_STAGE_DIR):
            for fname in sorted(filenames):
                src = Path(dirpath) / fname
                rel_base = src.relative_to(BASELINE_STAGE_DIR).as_posix()
                if _is_clean_baseline_relpath(rel_base):
                    files_to_pack.append(
                        (src, f"{root_prefix}/fanchen_mm/prebuilt/bepinex_baseline/{rel_base}")
                    )

    tmp_zip = dest_zip.with_suffix(".zip.tmp")
    with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for src, arcname in files_to_pack:
            zf.write(src, arcname)
        zf.writestr(f"{root_prefix}/{STANDALONE_UNINSTALLER_BAT_NAME}", render_wrapper_uninstaller_bat_bytes())
    os.replace(tmp_zip, dest_zip)
    return len(files_to_pack) + 1


def build_plugin_only_zip(dest_zip: Path, csharp_binaries: list[tuple[Path, str]]) -> int:
    tmp_zip = dest_zip.with_suffix(".zip.tmp")
    count = 0
    standalone_bat = render_standalone_uninstaller_bat_bytes()
    with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for src, arcname in csharp_binaries:
            zf.write(src, arcname)
            count += 1
        zf.write(PROJECT_ROOT / "rules" / "rules.json", "BepInEx/cache/FanChenModManager/rules.json")
        count += 1
        zf.writestr(STANDALONE_UNINSTALLER_BAT_NAME, standalone_bat)
        count += 1
        zf.writestr(f"BepInEx/{STANDALONE_UNINSTALLER_BAT_NAME}", standalone_bat)
        count += 1
        zf.writestr("安装说明.txt", _PLUGIN_ONLY_INSTALL_NOTE.encode("utf-8"))
        count += 1
        zf.write(PROJECT_ROOT / "README.md", "README.md")
        count += 1
    os.replace(tmp_zip, dest_zip)
    return count


def _audit_single_entry(
    norm_name: str,
    raw: bytes,
    dynamic_personal_tokens: list[str],
    dynamic_path_tokens_low: tuple[str, ...],
) -> list[str]:
    """Audit a single relative path and its raw bytes (including embedded MPDB decompression)."""
    violations: list[str] = []
    low_name = norm_name.lower()

    for bad_tok in (*_FORBIDDEN_PATH_TOKENS, *dynamic_path_tokens_low):
        if bad_tok and bad_tok in low_name:
            violations.append(f"禁止归档路径 `{norm_name}` (命中规则 `{bad_tok}`)")
    if low_name.endswith(".pdb"):
        violations.append(f"禁止归档调试符号文件 `{norm_name}` (.pdb)")

    ext = Path(norm_name).suffix.lower()
    base_name_low = Path(norm_name).name.lower()

    payloads_to_scan: list[tuple[str, bytes]] = [("raw", raw)]
    if ext in {".dll", ".exe"}:
        mpdb_streams = _extract_embedded_mpdb_streams(raw)
        if mpdb_streams and base_name_low.startswith("fanchen"):
            violations.append(
                f"自编译组件 `{norm_name}` 仍内嵌 MPDB 调试符号流（应启用 <DebugType>none</DebugType>）"
            )
        for idx, stream_bytes in enumerate(mpdb_streams):
            payloads_to_scan.append((f"mpdb[{idx}]", stream_bytes))

    for layer_label, buf in payloads_to_scan:
        buf_low = buf.lower()
        for p_str in dynamic_personal_tokens:
            p_low_utf8 = p_str.lower().encode("utf-8")
            p_utf16 = p_str.encode("utf-16le")
            p_low_utf16 = p_str.lower().encode("utf-16le")
            if p_low_utf8 in buf_low or p_utf16 in buf or p_low_utf16 in buf:
                violations.append(f"本机环境路径特征泄露 `{p_str}` 位于 `{norm_name}` ({layer_label})")

        for secret_re in _REAL_SECRET_REGEXES:
            m = secret_re.search(buf)
            if m:
                snippet = m.group(0).decode("latin1", errors="replace")
                violations.append(f"疑似密钥泄露 `{snippet[:10]}...` 位于 `{norm_name}` ({layer_label})")

    if ext in {".json", ".cfg", ".ini", ".bat", ".cmd", ".ps1", ".md", ".txt", ".html", ".css", ".js"}:
        for pref in _STRICT_CONFIG_DOC_SECRET_PREFIXES:
            if pref in raw:
                violations.append(
                    f"配置/文档文件 `{norm_name}` 出现疑似密钥前缀 `{pref.decode('ascii')}`"
                )
        text_decoded = raw.decode("utf-8-sig", errors="replace")
        for fw in _FORBIDDEN_AUDIENCE_WORDS:
            if fw in text_decoded:
                violations.append(f"文案禁用受众词 `{fw}` 位于 `{norm_name}`")

    if ext in {".bat", ".cmd"}:
        if raw.startswith(b"\xef\xbb\xbf"):
            violations.append(f"批处理 `{norm_name}` 含 UTF-8 BOM")
        if b"\r\n" not in raw or b"\n" in raw.replace(b"\r\n", b""):
            violations.append(f"批处理 `{norm_name}` 含非 CRLF 换行")

    return violations


def audit_release_directory(dir_path: Path) -> dict[str, int]:
    """Run strict Zero-Leak Privacy & Hygiene Audit over every file inside a staged release/workshop directory."""
    if not dir_path.is_dir():
        raise FileNotFoundError(f"未找到待审计的发布目录: {dir_path}")

    violations: list[str] = []
    entry_count = 0
    total_bytes = 0
    dynamic_personal_tokens = _compute_dynamic_personal_tokens()
    dynamic_path_tokens_low = tuple(t.lower().replace("\\", "/") for t in dynamic_personal_tokens)

    for root, _dirs, files in os.walk(dir_path):
        for fname in sorted(files):
            fpath = Path(root) / fname
            rel_posix = fpath.relative_to(dir_path).as_posix()
            raw = fpath.read_bytes()
            entry_count += 1
            total_bytes += len(raw)
            violations.extend(
                _audit_single_entry(
                    rel_posix,
                    raw,
                    dynamic_personal_tokens,
                    dynamic_path_tokens_low,
                )
            )

    if violations:
        joined = "\n  - ".join(violations)
        raise AssertionError(f"[{dir_path.name}] 目录隐私与安全审计未通过:\n  - {joined}")

    return {"entries": entry_count, "uncompressed_bytes": total_bytes}


def audit_release_zip(zip_path: Path) -> dict[str, int]:
    """Run strict Zero-Leak Privacy & Hygiene Audit over every archive entry, raw bytes & embedded MPDB streams."""
    if not zip_path.is_file():
        raise FileNotFoundError(f"未找到待审计的发布压缩包: {zip_path}")

    violations: list[str] = []
    entry_count = 0
    total_uncompressed = 0
    dynamic_personal_tokens = _compute_dynamic_personal_tokens()
    dynamic_path_tokens_low = tuple(t.lower().replace("\\", "/") for t in dynamic_personal_tokens)

    with zipfile.ZipFile(zip_path, "r") as zf:
        for info in zf.infolist():
            norm_name = info.filename.replace("\\", "/")
            low_name = norm_name.lower()

            if info.is_dir():
                for bad_tok in (*_FORBIDDEN_PATH_TOKENS, *dynamic_path_tokens_low):
                    if bad_tok and bad_tok in low_name:
                        violations.append(f"禁止归档路径 `{norm_name}` (命中规则 `{bad_tok}`)")
                continue

            entry_count += 1
            raw = zf.read(info)
            total_uncompressed += len(raw)
            violations.extend(
                _audit_single_entry(
                    norm_name,
                    raw,
                    dynamic_personal_tokens,
                    dynamic_path_tokens_low,
                )
            )

    if violations:
        joined = "\n  - ".join(violations)
        raise AssertionError(f"[{zip_path.name}] 隐私与安全审计未通过:\n  - {joined}")

    return {"entries": entry_count, "uncompressed_bytes": total_uncompressed}


def build_all_releases() -> dict[str, Path]:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass

    _verify_bat_crlf(PROJECT_ROOT / "一键安装到游戏.bat")
    _verify_bat_crlf(PROJECT_ROOT / "启动凡尘模组盒子.bat")
    csharp_binaries = _verify_prebuilt_csharp_binaries()
    has_bundled_baseline = try_harvest_clean_bepinex_baseline()

    DIST_DIR.mkdir(parents=True, exist_ok=True)
    full_zip = DIST_DIR / FULL_ZIP_NAME
    plugin_zip = DIST_DIR / PLUGIN_ONLY_ZIP_NAME

    full_count = build_full_release_zip(full_zip, csharp_binaries)
    plugin_count = build_plugin_only_zip(plugin_zip, csharp_binaries)

    full_audit = audit_release_zip(full_zip)
    plugin_audit = audit_release_zip(plugin_zip)

    print("=" * 66)
    print(f"  凡尘模组盒子 {RELEASE_TAG} 打包与零隐私泄露审计全部通过！")
    print("=" * 66)
    print(
        f"  1. 完整版压缩包:   {full_zip} "
        f"({full_zip.stat().st_size / (1024 * 1024):.2f} MB, {full_count} 文件, "
        f"内置BepInEx底座={'是' if has_bundled_baseline else '动态提取'})"
    )
    print(
        f"  2. BepInEx纯插件包: {plugin_zip} "
        f"({plugin_zip.stat().st_size / 1024:.1f} KB, {plugin_count} 文件)"
    )
    print(
        f"  3. 零泄露隐私审计: PASS "
        f"(共扫描 {full_audit['entries'] + plugin_audit['entries']} 个归档条目，0 处个人路径/密钥/运行时状态泄露)"
    )
    print("=" * 66)
    return {"full_zip": full_zip, "plugin_zip": plugin_zip}


if __name__ == "__main__":
    build_all_releases()
