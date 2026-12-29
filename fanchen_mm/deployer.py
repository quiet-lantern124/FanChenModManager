"""Managed BepInEx 6 baseline, real code + native UGC deployment, dirty state, import & auto-fix."""

from __future__ import annotations

import contextvars
import fnmatch
import hashlib
import io
import json
import os
import re
import shutil
import sys
import tempfile
import time
import zipfile
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Iterator, Optional

from .models import DeployResult, ModInfo, ProfileInfo
from .paths import (
    AppPaths,
    DEFAULT_RULES_PATH,
    GAME_APP_ID,
    GAME_EXE_NAME,
    PREBUILT_BASELINE_DIR,
    PREBUILT_DIR,
    PREBUILT_HELPER_DIR_REL,
    PREBUILT_INGAME_REL,
    PREBUILT_PATCHER_REL,
    PROJECT_ROOT,
    check_ingame_bridge_outdated,
    check_ingame_prebuilt_ready,
    compute_game_assembly_fingerprint,
    compute_game_assembly_hash,
    get_game_status,
    is_interop_already_fresh,
    is_process_running,
)
from .scanner import (
    CODE_MOD_TYPES,
    PE_KIND_BEPINEX_IL2CPP,
    PE_KIND_SYNTHETIC_STUB,
    SELF_PACKAGE_MARKER_FILENAME,
    _decode_zip_name,
    _find_child_ci,
    classify_dll_pe_bytes,
    classify_dll_pe_file,
    get_ugc_overlaps,
    is_manager_self_package,
    is_shared_contract,
    load_rules,
    mirror_workshop_meta_cache_to_game_dir,
    resolve_mod_cover_file_path,
    resolve_npc_portrait_file_path,
    scan_all_mods,
)

_DEFAULT_BEPINEX_VERSION = "6.0.0-be.788"
_DEFAULT_SELF_RELEASE_VERSION = "1.4.2"

# Verified 《不问凡尘》 (WorldApart) Unity PlayerPrefs Registry Sync constants (Windows HKCU REG_BINARY)
NATIVE_REGISTRY_SUBKEY = r"Software\Nuverse\WorldApart"
NATIVE_PREF_ENABLED_ENTRIES_KEY = "MOD_ENABLED_ENTRIES_V2_h2913630511"
NATIVE_PREF_MOD_ORDER_KEY = "MOD_ORDER_V1_h2735767082"
NATIVE_PREF_DISABLED_PACKAGES_KEY = "MOD_DISABLED_PACKAGES_V1_h2297876066"
_NPC_DIGITS_RE = re.compile(r"npc_(\d+)", re.IGNORECASE)

_BASELINE_ROOT_FILES = {
    "winhttp.dll",
    "doorstop_config.ini",
    ".doorstop_version",
}
_BASELINE_PREFIXES = (
    "dotnet/",
    "bepinex/core/",
    "bepinex/unity-libs/",
)
_BASELINE_CFG_RELPATH = "bepinex/config/bepinex.cfg"

_IGNORED_INSTALLER_ROOT_FILES = {
    "安装.bat",
    "install.ps1",
    "卸载.bat",
    "uninstall.ps1",
    "component.txt",
    "一键安装.bat",
    "一键修复.bat",
    "安装到bepinex.bat",
    "changelog.txt",
    "fanchen_manager_self.json",
    "mod.json",
    "使用说明.txt",
    "创意工坊简介.txt",
    "工坊介绍.txt",
    "校验值.txt",
}

_IGNORED_DIRECT_ROOT_EXTENSIONS = (
    ".bat",
    ".cmd",
    ".ps1",
    ".md",
    ".csproj",
    ".sln",
    ".pdb",
    ".cs",
)

_LOOSE_DIRECT_ROOT_ONLY_CLUTTER_EXTENSIONS = (
    ".txt",
    ".bak",
    ".pdf",
    ".doc",
    ".docx",
    ".rtf",
    ".html",
    ".htm",
    ".jpg",
    ".jpeg",
    ".png",
    ".webp",
    ".gif",
)

_ROOT_CLUTTER_EXTENSIONS = frozenset(
    {
        ".txt",
        ".md",
        ".pdf",
        ".doc",
        ".docx",
        ".rtf",
        ".html",
        ".htm",
        ".bak",
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".gif",
        ".bat",
        ".cmd",
        ".ps1",
        ".cs",
        ".csproj",
        ".sln",
        ".pdb",
    }
)

_ALLOWED_GAME_ROOT_DATA_DIRS = frozenset(
    {
        "bwsdualvideo",
        "a1indexttsmod",
        "streamingassets",
        "worldapart_data",
    }
)

_PROTECTED_GAME_ROOT_FILES = frozenset(
    {
        "worldapart.exe",
        "gameassembly.dll",
        "winhttp.dll",
        "doorstop_config.ini",
        ".doorstop_version",
        "unityplayer.dll",
        "unitycrashhandler64.exe",
        "unitycrashhandler32.exe",
        "baselib.dll",
    }
)

_ROOT_CLUTTER_TOP_DIRS = frozenset(
    {
        "写卡小工具",
        "目前游戏世界书范本",
        "tools",
        "tool",
        "docs",
        "doc",
        "licenses",
        "source",
        "src",
        ".git",
        ".github",
        "bepinexbootstrap",
        "loader",
        "安装文件",
        "源码",
        "05-源码",
        "03-工具",
        "04-文档",
        "screenshots",
    }
)

_IGNORED_DIRECT_ROOT_PREFIXES = (
    "license",
    "readme",
    "changelog",
    "third_party_notices",
    "preview.",
    "cover.",
    "icon.",
)

_IGNORED_DIRECT_TOP_DIRS = frozenset(
    {
        "source",
        "src",
        ".git",
        ".github",
        "docs",
        "doc",
        "licenses",
        "05-源码",
        "03-工具",
        "04-文档",
        "tools",
        "tool",
        "bepinexbootstrap",
        "loader",
        "安装文件",
        "源码",
        "screenshots",
    }
)

_PURE_BASELINE_ZIP_PATTERNS = (
    "bepinex-runtime*.zip",
    "bepinex_runtime*.zip",
    "bepinex-6.*.zip",
    "bepinex_6.*.zip",
    "unity-libs*.zip",
    "unity_libs*.zip",
)

_ASSET_TEMPLATE_DIR_NAMES = frozenset(
    {
        "02-素材模板",
        "素材模板",
    }
)

_ZIP_UI_SKIN_PATTERNS = (
    "console-bg.png",
    "panel_bg*.png",
    "bar_texture.png",
)

_SAFE_SLUG_CLEAN_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]+')


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def _atomic_write_json(path: Path, data: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


_CURRENT_GAME_DIR_CTX: contextvars.ContextVar[Optional[Path]] = contextvars.ContextVar(
    "_CURRENT_GAME_DIR_CTX",
    default=None,
)


@contextmanager
def _scoped_game_dir(game_dir: Optional[Path]) -> Iterator[None]:
    token = _CURRENT_GAME_DIR_CTX.set(game_dir)
    try:
        yield
    finally:
        _CURRENT_GAME_DIR_CTX.reset(token)


def is_game_running(exe_name: str = GAME_EXE_NAME) -> bool:
    """Check whether WorldApart.exe is currently running (mockable in tests; scoped to active game_dir)."""
    return is_process_running(exe_name, game_dir=_CURRENT_GAME_DIR_CTX.get())


def _is_baseline_relpath(rel_posix: str) -> bool:
    norm = rel_posix.replace("\\", "/").lstrip("/").lower()
    if norm in _BASELINE_ROOT_FILES:
        return True
    if norm == _BASELINE_CFG_RELPATH:
        return True
    for pref in _BASELINE_PREFIXES:
        if norm.startswith(pref):
            return True
    return False


def _is_preserved_user_config(rel_posix: str) -> bool:
    norm = rel_posix.replace("\\", "/").lstrip("/").lower()
    if norm.startswith("bepinex/config/") and norm.endswith(".cfg"):
        return True
    parts = norm.split("/")
    if len(parts) >= 3 and parts[0] != "bepinex" and parts[1] in ("config", "references", "models"):
        return True
    if norm.startswith("bepinex/plugins/") and "/config/" in norm:
        return True
    return False


def _is_ignored_mod_file(rel_posix: str) -> bool:
    norm = rel_posix.replace("\\", "/").lstrip("/").lower()
    if "/" not in norm and norm in _IGNORED_INSTALLER_ROOT_FILES:
        return True
    return False


def _is_pure_baseline_zip_relpath(rel_posix: str) -> bool:
    fname = Path(rel_posix).name.lower()
    return any(fnmatch.fnmatch(fname, pat) for pat in _PURE_BASELINE_ZIP_PATTERNS)


def _has_bak_segment(rel_posix: str) -> bool:
    for seg in rel_posix.replace("\\", "/").split("/"):
        if ".bak" in seg.lower():
            return True
    return False


def _is_root_clutter_relpath(rel_posix: str) -> bool:
    """Return True when rel_posix is outside BepInEx/ and represents root docs/backups/images/scripts/companion tools.

    Strictly returns False for BepInEx/*, dotnet/*, core game binaries, and whitelisted runtime data dirs
    (BwsDualVideo/, A1IndexTTSMod/, StreamingAssets/, WorldApart_Data/).
    """
    norm = rel_posix.replace("\\", "/").lstrip("/")
    if not norm:
        return False
    low = norm.lower()
    if low.startswith("bepinex/") or low.startswith("dotnet/"):
        return False
    if "/" not in low:
        if low in _PROTECTED_GAME_ROOT_FILES:
            return False
        if low in _IGNORED_INSTALLER_ROOT_FILES:
            return True
        if low.endswith(".exe"):
            return True
        if ".bak" in low:
            return True
        ext = Path(low).suffix
        if ext in _ROOT_CLUTTER_EXTENSIONS:
            return True
        if any(low.startswith(pref) for pref in _IGNORED_DIRECT_ROOT_PREFIXES):
            return True
        return False

    top_dir = low.split("/", 1)[0]
    if top_dir in _ALLOWED_GAME_ROOT_DATA_DIRS:
        return False
    if top_dir in _ROOT_CLUTTER_TOP_DIRS:
        return True
    if any(tok in top_dir for tok in ("工具", "源码", "文档", "范本", "bootstrap", "安装文件", "python-", "melonloader", ".bak")):
        return True
    fname = low.rsplit("/", 1)[-1]
    if ".bak" in fname or Path(fname).suffix in _ROOT_CLUTTER_EXTENSIONS:
        return True
    return False


def _is_ignored_direct_root_relpath(rel_posix: str) -> bool:
    """Tidy filter applied ONLY to top-level root/dev entries outside BepInEx/ for bepinex_direct mods."""
    norm = rel_posix.replace("\\", "/").lstrip("/").lower()
    if not norm or norm.startswith("bepinex/"):
        return False
    if _has_bak_segment(norm):
        return True
    if _is_pure_baseline_zip_relpath(norm):
        return True
    fname = norm.rsplit("/", 1)[-1]
    if any(fname.endswith(ext) for ext in _IGNORED_DIRECT_ROOT_EXTENSIONS):
        return True
    if "/" not in norm:
        if norm in _IGNORED_INSTALLER_ROOT_FILES:
            return True
        if any(norm.endswith(ext) for ext in _LOOSE_DIRECT_ROOT_ONLY_CLUTTER_EXTENSIONS):
            return True
        if any(norm.startswith(pref) for pref in _IGNORED_DIRECT_ROOT_PREFIXES):
            return True
        return False
    top_dir = norm.split("/", 1)[0]
    if top_dir in _IGNORED_DIRECT_TOP_DIRS:
        return True
    if any(tok in top_dir for tok in ("源码", "工具", "文档", "bootstrap", "安装文件", "python-", "melonloader")):
        return True
    return False


def cleanup_legacy_root_clutter_from_manifest(paths: AppPaths) -> dict[str, Any]:
    """Safely remove legacy root clutter files previously recorded in deploy_manifest.json.

    ABSOLUTE SAFETY REDLINE:
    - ONLY examines relative paths explicitly recorded in deploy_manifest.json under deployed_mods[*].files
      (and mods[*].files for cross-engine manifest compatibility).
    - NEVER scans game_dir directly, NEVER deletes player-created files, NEVER touches BepInEx/*, dotnet/*,
      core game files, or whitelisted runtime data dirs (BwsDualVideo/, A1IndexTTSMod/, StreamingAssets/, WorldApart_Data/).
    """
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {"ok": True, "cleaned_count": 0, "cleaned_files": []}

    manifest = load_manifest(paths)
    resolved_game = paths.game_dir.resolve()
    cleaned_files: list[str] = []
    manifest_changed = False

    for container_key in ("deployed_mods", "mods"):
        container = manifest.get(container_key)
        if not isinstance(container, dict):
            continue
        for _mod_id, rec in container.items():
            if not isinstance(rec, dict):
                continue
            raw_files = rec.get("files")
            if not isinstance(raw_files, list) or not raw_files:
                continue
            kept_files: list[Any] = []
            for raw_rel in raw_files:
                rel_str = str(raw_rel or "").strip()
                norm = rel_str.replace("\\", "/").lstrip("/")
                low = norm.lower()
                if (
                    not norm
                    or ".." in Path(norm).parts
                    or low.startswith("bepinex/")
                    or low.startswith("dotnet/")
                    or not _is_root_clutter_relpath(norm)
                ):
                    kept_files.append(raw_rel)
                    continue

                # Extra safety guard: resolve inside game_dir and verify not protected
                try:
                    target = (paths.game_dir / Path(norm)).resolve()
                    rel_resolved = target.relative_to(resolved_game)
                except (ValueError, OSError):
                    kept_files.append(raw_rel)
                    continue

                if len(rel_resolved.parts) == 1 and rel_resolved.name.lower() in _PROTECTED_GAME_ROOT_FILES:
                    kept_files.append(raw_rel)
                    continue
                if rel_resolved.parts and rel_resolved.parts[0].lower() in _ALLOWED_GAME_ROOT_DATA_DIRS:
                    kept_files.append(raw_rel)
                    continue

                if target.is_file():
                    try:
                        target.unlink(missing_ok=True)
                        cleaned_files.append(norm)
                    except OSError:
                        kept_files.append(raw_rel)
                        continue
                else:
                    cleaned_files.append(norm)

                # Prune newly-empty parent clutter folders up to (never including) resolved_game
                cur_parent = target.parent
                while cur_parent != resolved_game:
                    try:
                        cur_parent.relative_to(resolved_game)
                    except ValueError:
                        break
                    try:
                        if cur_parent.is_dir() and not any(cur_parent.iterdir()):
                            cur_parent.rmdir()
                            cur_parent = cur_parent.parent
                        else:
                            break
                    except OSError:
                        break

                manifest_changed = True

            if len(kept_files) != len(raw_files):
                rec["files"] = kept_files

    if manifest_changed:
        save_manifest(paths, manifest)

    # Secondary ultra-safe fallback for legacy v1.0~v1.4.0 DeployFromZip companion tools
    # that were hardlinked into game_dir without being listed in deploy_manifest.json:
    # ONLY delete game_dir/<rel> when data/tools/<mod_dir>/<rel> has the EXACT same byte size!
    tools_roots = [
        paths.manager_data_dir / "tools",
        paths.game_dir / "BepInEx" / "config" / "FanChenModManager" / "tools",
    ]
    for tools_root in tools_roots:
        if not tools_root.is_dir():
            continue
        try:
            mod_tool_dirs = sorted([p for p in tools_root.iterdir() if p.is_dir()], key=lambda p: p.name.lower())
        except OSError:
            continue
        for mod_tools_dir in mod_tool_dirs:
            for dirpath, _dirnames, filenames in os.walk(mod_tools_dir):
                for fname in filenames:
                    tool_file = Path(dirpath) / fname
                    norm = tool_file.relative_to(mod_tools_dir).as_posix().lstrip("/")
                    low = norm.lower()
                    if (
                        not norm
                        or ".." in Path(norm).parts
                        or low.startswith("bepinex/")
                        or low.startswith("dotnet/")
                        or not _is_root_clutter_relpath(norm)
                    ):
                        continue
                    try:
                        target = (paths.game_dir / Path(norm)).resolve()
                        rel_resolved = target.relative_to(resolved_game)
                    except (ValueError, OSError):
                        continue
                    if len(rel_resolved.parts) == 1 and rel_resolved.name.lower() in _PROTECTED_GAME_ROOT_FILES:
                        continue
                    if rel_resolved.parts and rel_resolved.parts[0].lower() in _ALLOWED_GAME_ROOT_DATA_DIRS:
                        continue
                    if not target.is_file():
                        continue
                    try:
                        if target.stat().st_size != tool_file.stat().st_size:
                            continue
                        target.unlink(missing_ok=True)
                    except OSError:
                        continue
                    if norm not in cleaned_files:
                        cleaned_files.append(norm)
                    cur_parent = target.parent
                    while cur_parent != resolved_game:
                        try:
                            cur_parent.relative_to(resolved_game)
                        except ValueError:
                            break
                        try:
                            if cur_parent.is_dir() and not any(cur_parent.iterdir()):
                                cur_parent.rmdir()
                                cur_parent = cur_parent.parent
                            else:
                                break
                        except OSError:
                            break

    return {
        "ok": True,
        "cleaned_count": len(cleaned_files),
        "cleaned_files": cleaned_files,
    }


def compute_mod_source_fingerprint(mod: ModInfo) -> str:
    """Compute cross-platform (<10ms) SHA256[:24] source fingerprint identical to C# StandaloneFullDeployer.

    Algorithm (aligned with #158 Section 5):
    - `bepinex_zip` (or zip-backed mod with `zip_path`): hash `"{zip_name}|{size}|{mtime_utc_int_sec}\\n"`
      of the target `.zip` file itself without extracting.
    - Directory-based mods (`bepinex_mirror`, `bepinex_direct`, `bepinex_payload`, `native_ugc`):
      walk `mod.source_path`, build `"{posix_rel}|{size}|{mtime_utc_int_sec}\\n"` for each file,
      sort lines ordinally by `posix_rel`, and return lowercase SHA256 hex[:24].
    """
    if mod.source == "installed":
        return ""

    if mod.zip_path:
        zp = Path(mod.zip_path)
        if zp.is_file():
            try:
                st = zp.stat()
                payload = f"{zp.name}|{st.st_size}|{int(st.st_mtime)}\n"
                return hashlib.sha256(payload.encode("utf-8")).hexdigest()[:24]
            except OSError:
                return ""

    if not mod.source_path:
        return ""
    root = Path(mod.source_path)
    if not root.is_dir():
        return ""

    records: list[tuple[str, str]] = []
    try:
        for dirpath, _dirnames, filenames in os.walk(root):
            for fname in filenames:
                fpath = Path(dirpath) / fname
                try:
                    st = fpath.stat()
                except OSError:
                    continue
                rel = fpath.relative_to(root).as_posix()
                records.append((rel, f"{rel}|{st.st_size}|{int(st.st_mtime)}\n"))
    except OSError:
        return ""

    if not records:
        return ""

    records.sort(key=lambda pair: pair[0])
    h = hashlib.sha256()
    for _, line in records:
        h.update(line.encode("utf-8"))
    return h.hexdigest()[:24]


def _link_or_copy_file(src: Path, dst: Path) -> None:
    """Hardlink file for instant zero-copy sync on same volume; fallback to copy2 across drives."""
    dst.parent.mkdir(parents=True, exist_ok=True)
    if dst.exists():
        dst.unlink()
    try:
        os.link(src, dst)
    except OSError:
        shutil.copy2(src, dst)


# ---------------------------------------------------------------------------
# Persistent State & Manifest Management
# ---------------------------------------------------------------------------

def _default_state() -> dict[str, Any]:
    now = _now_iso()
    return {
        "schema_version": 2,
        "active_profile": "默认方案",
        "enable_ingame_ui": True,
        "enabled_mods": {},
        "ugc_priority": [],
        "ugc_winners": {},
        "profiles": {
            "纯净原版": {
                "name": "纯净原版",
                "enabled_ids": [],
                "description": "停用所有功能扩展，保持纯净原版运行环境。",
                "builtin": True,
                "created_at": now,
                "updated_at": now,
            }
        },
    }


def load_state(paths: AppPaths) -> dict[str, Any]:
    """Load data/manager_state.json, initializing defaults if absent."""
    state_path = paths.manager_data_dir / "manager_state.json"
    state = _default_state()
    if state_path.is_file():
        try:
            loaded = json.loads(state_path.read_text(encoding="utf-8-sig"))
            if isinstance(loaded, dict):
                state.update(loaded)
        except (OSError, json.JSONDecodeError):
            pass
    if not isinstance(state.get("enabled_mods"), dict):
        state["enabled_mods"] = {}
    if "enable_ingame_ui" not in state:
        state["enable_ingame_ui"] = True
    else:
        state["enable_ingame_ui"] = bool(state["enable_ingame_ui"])
    if not isinstance(state.get("ugc_priority"), list):
        state["ugc_priority"] = []
    if not isinstance(state.get("ugc_winners"), dict):
        state["ugc_winners"] = {}
    if not isinstance(state.get("profiles"), dict):
        state["profiles"] = {}
    if "纯净原版" not in state["profiles"]:
        state["profiles"]["纯净原版"] = _default_state()["profiles"]["纯净原版"]
    return state


def save_state(paths: AppPaths, state: dict[str, Any]) -> dict[str, Any]:
    """Persist data/manager_state.json atomically."""
    state_path = paths.manager_data_dir / "manager_state.json"
    _atomic_write_json(state_path, state)
    return state


def load_manifest(paths: AppPaths) -> dict[str, Any]:
    """Load data/deploy_manifest.json."""
    manifest_path = paths.manager_data_dir / "deploy_manifest.json"
    default: dict[str, Any] = {
        "schema_version": 2,
        "bepinex_managed": False,
        "bepinex_version": None,
        "last_game_assembly_hash": None,
        "last_deployed_at": None,
        "deployed_mods": {},
        "contract_refs": {},
        "disabled_ugc_mods": {},
        "ugc_override_state": None,
        "ingame_bridge_state": None,
    }
    if manifest_path.is_file():
        try:
            loaded = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
            if isinstance(loaded, dict):
                default.update(loaded)
        except (OSError, json.JSONDecodeError):
            pass
    if not isinstance(default.get("deployed_mods"), dict):
        default["deployed_mods"] = {}
    if not isinstance(default.get("contract_refs"), dict):
        default["contract_refs"] = {}
    if not isinstance(default.get("disabled_ugc_mods"), dict):
        default["disabled_ugc_mods"] = {}
    return default


def save_manifest(paths: AppPaths, manifest: dict[str, Any]) -> dict[str, Any]:
    """Persist data/deploy_manifest.json atomically."""
    manifest_path = paths.manager_data_dir / "deploy_manifest.json"
    _atomic_write_json(manifest_path, manifest)
    return manifest


def write_pending_ops(
    paths: AppPaths,
    operations: list[dict[str, Any]],
    reason: str = "game_running",
    source: str = "desktop_manager",
) -> Path:
    """Write Milestone-2 BepInEx Preloader & RestartHelper compatible pending_ops.json (schema v2)."""
    pending_path = paths.manager_data_dir / "pending_ops.json"
    payload = {
        "schema_version": 2,
        "created_at": _now_iso(),
        "source": source,
        "reason": reason,
        "operations": operations,
    }
    _atomic_write_json(pending_path, payload)
    return pending_path


# ---------------------------------------------------------------------------
# Milestone 2 In-Game Bridge Status, Toggle, Bridge Config & Catalog Export
# ---------------------------------------------------------------------------

def _parse_self_version_tuple(ver_str: str) -> tuple[int, ...]:
    nums = [int(x) for x in re.findall(r"\d+", str(ver_str or ""))]
    while len(nums) > 1 and nums[-1] == 0:
        nums.pop()
    return tuple(nums) if nums else (0,)


def _read_self_marker_version(folder: Optional[Path]) -> Optional[str]:
    if folder is None or not folder.is_dir():
        return None
    marker = folder / SELF_PACKAGE_MARKER_FILENAME
    if not marker.is_file():
        hit = _find_child_ci(folder, SELF_PACKAGE_MARKER_FILENAME)
        marker = hit if (hit is not None and hit.is_file()) else marker
    if not marker.is_file():
        return None
    try:
        data = json.loads(marker.read_text(encoding="utf-8-sig"))
        if isinstance(data, dict):
            ver = str(data.get("version") or "").strip()
            if ver:
                return ver
    except (OSError, json.JSONDecodeError):
        pass
    return _DEFAULT_SELF_RELEASE_VERSION


def _resolve_local_self_version() -> str:
    return _read_self_marker_version(PROJECT_ROOT) or _DEFAULT_SELF_RELEASE_VERSION


def _read_installed_self_version(game_dir: Optional[Path]) -> Optional[str]:
    if game_dir is None or not game_dir.is_dir():
        return None
    ver_file = game_dir / "BepInEx" / "cache" / "FanChenModManager" / "installed_self_version.txt"
    if not ver_file.is_file():
        return None
    try:
        val = ver_file.read_text(encoding="utf-8-sig").strip()
        return val or None
    except OSError:
        return None


def _resolve_effective_prebuilt_source(
    paths: Optional[AppPaths],
    explicit_prebuilt_dir: Optional[Path] = None,
) -> tuple[Path, str, Optional[Path]]:
    """Return (effective_prebuilt_dir, self_version_str, optional_newer_rules_path).

    If a subscribed Workshop folder contains `fanchen_manager_self.json` with a higher
    `version` than local `PREBUILT_DIR` AND ready `prebuilt/` binaries, prefer the newer
    Workshop prebuilt directory so Desktop & Preloader self-updates never fight or downgrade.
    """
    local_ver = _resolve_local_self_version()
    if explicit_prebuilt_dir is not None:
        return (explicit_prebuilt_dir, local_ver, None)

    best_dir = PREBUILT_DIR
    best_ver = local_ver
    best_tuple = _parse_self_version_tuple(local_ver)
    best_rules: Optional[Path] = None

    if paths is not None and paths.workshop_dir is not None and paths.workshop_dir.is_dir():
        try:
            ws_children = sorted(
                [p for p in paths.workshop_dir.iterdir() if p.is_dir()],
                key=lambda p: p.name,
            )
        except OSError:
            ws_children = []

        for child in ws_children:
            if not is_manager_self_package(child):
                continue
            ws_ver = _read_self_marker_version(child)
            if not ws_ver:
                continue
            ws_tuple = _parse_self_version_tuple(ws_ver)
            if ws_tuple <= best_tuple:
                continue
            for cand_pb in (child / "fanchen_mm" / "prebuilt", child / "prebuilt"):
                if cand_pb.is_dir() and check_ingame_prebuilt_ready(cand_pb):
                    best_dir = cand_pb
                    best_ver = ws_ver
                    best_tuple = ws_tuple
                    r_cand = child / "rules" / "rules.json"
                    if not r_cand.is_file():
                        r_cand = child / "rules.json"
                    best_rules = r_cand if r_cand.is_file() else None
                    break

    return (best_dir, best_ver, best_rules)


def get_ingame_bridge_status(
    paths: AppPaths,
    state: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Return status summary of the Milestone 2 In-Game Title-Screen UI & Preloader Bridge."""
    st = state if isinstance(state, dict) else load_state(paths)
    game_st = get_game_status(paths)
    enabled = bool(st.get("enable_ingame_ui", True))
    eff_prebuilt, eff_self_ver, _ = _resolve_effective_prebuilt_source(paths)
    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    return {
        "ok": True,
        "prebuilt_ready": bool(game_st.get("ingame_bridge_prebuilt_ready")) or check_ingame_prebuilt_ready(eff_prebuilt),
        "installed": bool(game_st.get("ingame_bridge_installed")),
        "patcher_installed": bool(game_st.get("ingame_bridge_patcher_installed")),
        "helper_installed": bool(game_st.get("ingame_bridge_helper_installed")),
        "outdated": bool(check_ingame_bridge_outdated(paths.game_dir, prebuilt_dir=eff_prebuilt)),
        "self_version": eff_self_ver,
        "installed_self_version": _read_installed_self_version(paths.game_dir),
        "enabled": enabled,
        "hotkey": "F9",
        "entry_mode": "标题主菜单「模组盒子」按钮 + F9 快捷键",
        "game_running": running,
    }


def set_ingame_ui_enabled(paths: AppPaths, enabled: bool) -> dict[str, Any]:
    """Enable or disable deploying the In-Game Title-Screen Mod Manager UI."""
    want = bool(enabled)
    state = load_state(paths)
    state["enable_ingame_ui"] = want
    state["ingame_ui_configured"] = True
    save_state(paths, state)

    game_st = get_game_status(paths)
    msg = (
        "已开启游戏内标题页面板，点击顶部「应用变更」后部署至游戏目录。"
        if want
        else "已关闭游戏内标题页面板，点击顶部「应用变更」后从游戏目录移除。"
    )
    return {
        "ok": True,
        "success": True,
        "enabled": want,
        "installed": bool(game_st.get("ingame_bridge_installed")),
        "prebuilt_ready": bool(game_st.get("ingame_bridge_prebuilt_ready")),
        "message": msg,
    }


def write_bridge_config(paths: AppPaths) -> Optional[Path]:
    """Atomically write <GameDir>/BepInEx/config/FanChenModManager.bridge.json per M2_INGAME_SPEC §6.2."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return None

    web_port = 18760
    gw_port = 18765
    cfg_file = paths.manager_data_dir / "config.json"
    if cfg_file.is_file():
        try:
            loaded_cfg = json.loads(cfg_file.read_text(encoding="utf-8-sig"))
            if isinstance(loaded_cfg, dict):
                if isinstance(loaded_cfg.get("server_port"), int):
                    web_port = int(loaded_cfg["server_port"])
                gw_node = loaded_cfg.get("gateway")
                if isinstance(gw_node, dict) and gw_node.get("port"):
                    gw_port = int(gw_node["port"])
        except (OSError, ValueError, json.JSONDecodeError):
            pass

    restart_helper_dir = paths.game_dir / "BepInEx" / "cache" / "FanChenRestartHelper"
    payload = {
        "schema_version": 1,
        "updated_at": _now_iso(),
        "steam_app_id": GAME_APP_ID,
        "game_dir": str(paths.game_dir),
        "workshop_dir": str(paths.workshop_dir) if paths.workshop_dir else "",
        "appdata_dir": str(paths.appdata_dir) if paths.appdata_dir else "",
        "manager_root": str(PROJECT_ROOT),
        "manager_data_dir": str(paths.manager_data_dir),
        "python_exe": str(sys.executable or "python"),
        "app_py": str(PROJECT_ROOT / "app.py"),
        "catalog_path": str(paths.manager_data_dir / "ingame_catalog.json"),
        "state_path": str(paths.manager_data_dir / "manager_state.json"),
        "pending_ops_path": str(paths.manager_data_dir / "pending_ops.json"),
        "restart_helper_dir": str(restart_helper_dir),
        "web_panel_url": f"http://127.0.0.1:{web_port}",
        "ai_gateway_url": f"http://127.0.0.1:{gw_port}/v1",
    }
    bridge_path = paths.game_dir / "BepInEx" / "config" / "FanChenModManager.bridge.json"
    _atomic_write_json(bridge_path, payload)
    return bridge_path


def export_ingame_catalog(
    paths: AppPaths,
    mods: Optional[list[ModInfo]] = None,
    state: Optional[dict[str, Any]] = None,
    rules: Optional[dict[str, Any]] = None,
    sync_to_game_dir: bool = False,
) -> Path:
    """Export data/ingame_catalog.json (and optional game_dir mirror) per M2_INGAME_SPEC §6.3."""
    from .conflicts import analyze_conflicts

    resolved_state = state if isinstance(state, dict) else load_state(paths)
    resolved_rules = rules if isinstance(rules, dict) else load_rules(paths=paths)
    resolved_mods = mods if mods is not None else scan_all_mods(paths, state=resolved_state, rules=resolved_rules)

    profiles = [p.to_dict() for p in list_profiles(paths)]
    dirty_state = compute_dirty_state(paths, resolved_mods, resolved_state)
    overlaps_raw = get_ugc_overlaps(resolved_mods, resolved_state, resolved_rules)
    conflicts_raw = [c.to_dict() for c in analyze_conflicts(resolved_mods, paths, rules=resolved_rules)]

    mod_by_id: dict[str, ModInfo] = {m.id: m for m in resolved_mods}
    catalog_mods: list[dict[str, Any]] = []

    for mod in resolved_mods:
        d = mod.to_dict()
        d["cover_file"] = resolve_mod_cover_file_path(mod)
        d["web_consoles"] = [a for a in mod.companion_actions if a.get("kind") == "open_url"]
        enriched_npcs: list[dict[str, Any]] = []
        for it in mod.npc_items:
            it_copy = dict(it)
            tk = str(it_copy.get("target_key") or "")
            it_copy["portrait_file"] = resolve_npc_portrait_file_path(mod, tk) if tk else None
            enriched_npcs.append(it_copy)
        d["npc_items"] = enriched_npcs
        catalog_mods.append(d)

    enriched_overlaps: list[dict[str, Any]] = []
    for ov in overlaps_raw.get("overlaps", []):
        ov_copy = dict(ov)
        tk = str(ov_copy.get("target_key") or "")
        cands_out: list[dict[str, Any]] = []
        for cand in ov_copy.get("candidates", []):
            cand_copy = dict(cand)
            c_mod = mod_by_id.get(str(cand_copy.get("mod_id") or ""))
            cand_copy["portrait_file"] = (
                resolve_npc_portrait_file_path(c_mod, tk) if (c_mod is not None and tk) else None
            )
            cands_out.append(cand_copy)
        ov_copy["candidates"] = cands_out
        enriched_overlaps.append(ov_copy)

    catalog_payload = {
        "schema_version": 2,
        "generated_at": _now_iso(),
        "active_profile": str(resolved_state.get("active_profile") or "默认方案"),
        "ingame_ui_enabled": bool(resolved_state.get("enable_ingame_ui", True)),
        "profiles": profiles,
        "dirty_state": dirty_state,
        "mods": catalog_mods,
        "ugc_overlaps": {
            "priority_order": overlaps_raw.get("priority_order", []),
            "per_npc_overrides": overlaps_raw.get("per_npc_overrides", {}),
            "overlaps": enriched_overlaps,
        },
        "conflicts": conflicts_raw,
    }

    catalog_path = paths.manager_data_dir / "ingame_catalog.json"
    _atomic_write_json(catalog_path, catalog_payload)

    if paths.game_dir is not None and paths.game_dir.is_dir():
        ingame_ui_enabled = bool(resolved_state.get("enable_ingame_ui", True))
        with _scoped_game_dir(paths.game_dir):
            running = is_game_running()
        if sync_to_game_dir and ingame_ui_enabled:
            game_cfg_dir = paths.game_dir / "BepInEx" / "config"
            if game_cfg_dir.is_dir() or not running:
                _atomic_write_json(game_cfg_dir / "FanChenModManager.catalog.json", catalog_payload)
                write_bridge_config(paths)
                mirror_workshop_meta_cache_to_game_dir(paths)
        elif not running and ingame_ui_enabled:
            mirror_workshop_meta_cache_to_game_dir(paths)

    return catalog_path


STANDALONE_UNINSTALLER_BAT_NAME = "卸载凡尘模组盒子.bat"

_STANDALONE_UNINSTALLER_BAT_LINES = (
    "@echo off",
    "chcp 65001 >nul",
    "setlocal EnableExtensions",
    "title FanChenModManager - Uninstall",
    "",
    'set "SCRIPT_PATH=%~f0"',
    'set "SCRIPT_DIR=%~dp0"',
    'if "%SCRIPT_DIR:~-1%"=="\\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"',
    'set "AUTO_YES=0"',
    'set "KEEP_SELF=0"',
    'set "CUSTOM_GAME_DIR="',
    'set "CUSTOM_APPDATA="',
    "",
    ":parse_args",
    'if "%~1"=="" goto after_args',
    'if /I "%~1"=="--yes" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
    'if /I "%~1"=="-y" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
    'if /I "%~1"=="/y" (set "AUTO_YES=1" & shift /1 & goto parse_args)',
    'if /I "%~1"=="--keep-self" (set "KEEP_SELF=1" & shift /1 & goto parse_args)',
    'if /I "%~1"=="--game-dir" (set "CUSTOM_GAME_DIR=%~2" & shift /1 & shift /1 & goto parse_args)',
    'if /I "%~1"=="--appdata" (set "CUSTOM_APPDATA=%~2" & shift /1 & shift /1 & goto parse_args)',
    "shift /1",
    "goto parse_args",
    "",
    ":after_args",
    "",
    'set "GAME_DIR="',
    'if defined CUSTOM_GAME_DIR set "GAME_DIR=%CUSTOM_GAME_DIR%"',
    'if not defined GAME_DIR if exist "%SCRIPT_DIR%\\WorldApart.exe" set "GAME_DIR=%SCRIPT_DIR%"',
    'if not defined GAME_DIR if exist "%SCRIPT_DIR%\\A1.exe" set "GAME_DIR=%SCRIPT_DIR%"',
    'if not defined GAME_DIR if exist "%SCRIPT_DIR%\\BepInEx" set "GAME_DIR=%SCRIPT_DIR%"',
    "if not defined GAME_DIR (",
    '    for %%I in ("%SCRIPT_DIR%\\..") do (',
    '        if exist "%%~fI\\WorldApart.exe" set "GAME_DIR=%%~fI"',
    '        if not defined GAME_DIR if exist "%%~fI\\A1.exe" set "GAME_DIR=%%~fI"',
    '        if not defined GAME_DIR if exist "%%~fI\\BepInEx" set "GAME_DIR=%%~fI"',
    "    )",
    ")",
    "",
    "if not defined GAME_DIR goto err_no_game",
    'for %%I in ("%GAME_DIR%") do set "GAME_DIR=%%~fI"',
    'if "%GAME_DIR:~-1%"=="\\" set "GAME_DIR=%GAME_DIR:~0,-1%"',
    'if not exist "%GAME_DIR%\\BepInEx" goto err_no_bepinex',
    "",
    'set "APPDATA_GAME="',
    'if defined CUSTOM_APPDATA set "APPDATA_GAME=%CUSTOM_APPDATA%"',
    "if not defined APPDATA_GAME call :resolve_default_appdata",
    "",
    "echo.",
    "echo ==============================================================",
    "echo   凡尘模组盒子 (FanChenModManager) - 独立防丢卸载器",
    "echo ==============================================================",
    "echo   目标游戏目录: %GAME_DIR%",
    "echo   说明: 仅卸载凡尘模组盒子自身组件，完整保留游戏存档、BepInEx 底座与其他模组。",
    "echo.",
    "",
    'if "%AUTO_YES%"=="1" goto do_check_running',
    'set "CONFIRM_ANS="',
    'set /p "CONFIRM_ANS=确认彻底卸载游戏内的凡尘模组盒子？输入 Y 回车继续，其他键取消: "',
    'if /I not "%CONFIRM_ANS%"=="Y" goto cancelled',
    "",
    ":do_check_running",
    'set "PS_EXE=%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    (
        '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -Command '
        '"$g=[System.IO.Path]::GetFullPath($env:GAME_DIR).TrimEnd(\'\\\'); '
        "$hit=$false; "
        "foreach($n in @('WorldApart','A1','FanChenRestartHelper')){"
        " foreach($p in (Get-Process -Name $n -ErrorAction SilentlyContinue)){"
        " try{ $fp=$p.MainModule.FileName; "
        "if($fp -and $fp.StartsWith($g + '\\',[System.StringComparison]::OrdinalIgnoreCase)){ $hit=$true } "
        "}catch{} } }; "
        "foreach($rel in @("
        "'BepInEx\\patchers\\FanChenModManager.Patcher\\FanChenModManager.Patcher.dll',"
        "'BepInEx\\plugins\\FanChenModManager.InGame\\FanChenModManager.InGame.dll')){"
        " $f=Join-Path $g $rel; "
        "if(Test-Path -LiteralPath $f -PathType Leaf){"
        " try{ $fs=[System.IO.File]::Open($f,'Open','ReadWrite','None'); $fs.Close() }"
        "catch{ $hit=$true } } }; "
        'if($hit){ exit 2 } else { exit 0 }"'
    ),
    "if errorlevel 2 goto err_running",
    "",
    'call :rm_dir "%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.Patcher"',
    'call :rm_glob "%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.*.dll*"',
    'call :rm_dir "%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.InGame"',
    'call :rm_glob "%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.*.dll*"',
    'call :rm_dir "%GAME_DIR%\\BepInEx\\cache\\FanChenRestartHelper"',
    'call :rm_dir "%GAME_DIR%\\BepInEx\\cache\\FanChenModManager"',
    'call :rm_dir "%GAME_DIR%\\BepInEx\\cache\\FanChenModManagerData"',
    'call :rm_dir "%GAME_DIR%\\BepInEx\\config\\FanChenModManager"',
    'call :rm_file "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.bridge.json"',
    'call :rm_file "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.catalog.json"',
    'call :rm_file "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.pending_ops.json"',
    'call :rm_file "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.rules.json"',
    'call :rm_file "%GAME_DIR%\\BepInEx\\config\\com.fanchen.modmanager.ingame.cfg"',
    "",
    "if not defined APPDATA_GAME goto skip_appdata_rm",
    'call :rm_dir "%APPDATA_GAME%\\FanChenModManagerData"',
    'call :rm_dir "%APPDATA_GAME%\\Mods\\_fanchen_override"',
    'call :rm_dir "%APPDATA_GAME%\\Mods\\__FanChenMergedOverride"',
    ":skip_appdata_rm",
    "",
    'if /I not "%SCRIPT_PATH%"=="%GAME_DIR%\\BepInEx\\卸载凡尘模组盒子.bat" call :rm_file "%GAME_DIR%\\BepInEx\\卸载凡尘模组盒子.bat"',
    'if /I not "%SCRIPT_PATH%"=="%GAME_DIR%\\卸载凡尘模组盒子.bat" call :rm_file "%GAME_DIR%\\卸载凡尘模组盒子.bat"',
    "",
    'set "REMAINING=0"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.Patcher"',
    'call :verify_glob_gone "%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.*.dll*"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.InGame"',
    'call :verify_glob_gone "%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.*.dll*"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\cache\\FanChenRestartHelper"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\cache\\FanChenModManager"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\cache\\FanChenModManagerData"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\FanChenModManager"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.bridge.json"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.catalog.json"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.pending_ops.json"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\FanChenModManager.rules.json"',
    'call :verify_gone "%GAME_DIR%\\BepInEx\\config\\com.fanchen.modmanager.ingame.cfg"',
    "if not defined APPDATA_GAME goto skip_appdata_verify",
    'call :verify_gone "%APPDATA_GAME%\\FanChenModManagerData"',
    'call :verify_gone "%APPDATA_GAME%\\Mods\\_fanchen_override"',
    'call :verify_gone "%APPDATA_GAME%\\Mods\\__FanChenMergedOverride"',
    ":skip_appdata_verify",
    "",
    'if not "%REMAINING%"=="0" goto err_remnants',
    "",
    "echo.",
    "echo [完成] 已彻底卸载游戏内的凡尘模组盒子！",
    "echo        您的游戏存档、BepInEx 运行底座及其他模组均已完好保留。",
    "echo [提醒] 如您在 Steam 创意工坊订阅了本盒子 (3863786193)，建议顺手在工坊页面点击取消订阅。",
    "echo.",
    'if not "%AUTO_YES%"=="1" pause',
    'if "%KEEP_SELF%"=="1" exit /b 0',
    '(goto) 2>nul & del /f /q "%SCRIPT_PATH%" >nul 2>nul',
    "",
    ":resolve_default_appdata",
    'set "TMP_CHECK=%TEMP%"',
    "if not defined TMP_CHECK goto use_default_appdata",
    'if "%TMP_CHECK:~-1%"=="\\" set "TMP_CHECK=%TMP_CHECK:~0,-1%"',
    'echo "%GAME_DIR%" | findstr /I /C:"%TMP_CHECK%" >nul 2>nul',
    "if not errorlevel 1 exit /b 0",
    ":use_default_appdata",
    'set "APPDATA_GAME=%USERPROFILE%\\AppData\\LocalLow\\Nuverse\\WorldApart"',
    "exit /b 0",
    "",
    ":rm_dir",
    'if exist "%~1" rmdir /s /q "%~1" >nul 2>nul',
    "exit /b 0",
    "",
    ":rm_file",
    'if exist "%~1" del /f /q "%~1" >nul 2>nul',
    "exit /b 0",
    "",
    ":rm_glob",
    'for %%F in ("%~1") do call :rm_file "%%~fF"',
    "exit /b 0",
    "",
    ":verify_gone",
    'if not exist "%~1" exit /b 0',
    "echo [残留] 仍存在: %~1",
    "set /a REMAINING+=1",
    "exit /b 0",
    "",
    ":verify_glob_gone",
    'for %%F in ("%~1") do call :verify_gone "%%~fF"',
    "exit /b 0",
    "",
    ":cancelled",
    "echo 已取消卸载，未改动任何文件。",
    'if not "%AUTO_YES%"=="1" pause',
    "exit /b 0",
    "",
    ":err_no_game",
    "echo [错误] 未能定位《不问凡尘》游戏根目录，请确认本脚本位于游戏根目录或 BepInEx 目录内。",
    'if not "%AUTO_YES%"=="1" pause',
    "exit /b 1",
    "",
    ":err_no_bepinex",
    "echo [错误] 在目标目录中未找到 BepInEx 文件夹: %GAME_DIR%",
    'if not "%AUTO_YES%"=="1" pause',
    "exit /b 1",
    "",
    ":err_running",
    "echo [错误] 检测到游戏进程或盒子组件正被占用，请先彻底退出《不问凡尘》后再重试卸载。",
    'if not "%AUTO_YES%"=="1" pause',
    "exit /b 1",
    "",
    ":err_remnants",
    "echo.",
    "echo [失败] 卸载未完全完成，仍有 %REMAINING% 项残留（请关闭游戏或以管理员身份重试）。",
    'if not "%AUTO_YES%"=="1" pause',
    "exit /b 1",
    "",
)


def render_standalone_uninstaller_bat_bytes() -> bytes:
    """Return strict UTF-8 (NO BOM) + Windows CRLF bytes for the self-contained uninstaller .bat."""
    return "\r\n".join(_STANDALONE_UNINSTALLER_BAT_LINES).encode("utf-8")


def write_standalone_uninstaller_bat(game_dir: Optional[Path]) -> Optional[Path]:
    """Write <GameDir>/BepInEx/卸载凡尘模组盒子.bat (UTF-8 no BOM, strict CRLF)."""
    if game_dir is None or not game_dir.is_dir():
        return None
    bep_dir = game_dir / "BepInEx"
    bep_dir.mkdir(parents=True, exist_ok=True)
    bat_path = bep_dir / STANDALONE_UNINSTALLER_BAT_NAME
    tmp_path = bat_path.with_suffix(".bat.tmp")
    tmp_path.write_bytes(render_standalone_uninstaller_bat_bytes())
    os.replace(tmp_path, bat_path)
    return bat_path


def _is_bridge_files_locked(game_dir: Optional[Path]) -> bool:
    """Return True if Patcher.dll or InGame.dll in game_dir is exclusively locked by another process."""
    if game_dir is None or not game_dir.is_dir() or os.name != "nt":
        return False
    import ctypes

    kernel32 = ctypes.windll.kernel32
    invalid_handle = ctypes.c_void_p(-1).value
    generic_rw = 0x80000000 | 0x40000000
    open_existing = 3
    file_attr_normal = 0x80

    candidates = (
        game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll",
        game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll",
    )
    for dll_path in candidates:
        if not dll_path.is_file():
            continue
        handle = kernel32.CreateFileW(
            str(dll_path),
            generic_rw,
            0,  # dwShareMode = 0 (exclusive lock probe)
            None,
            open_existing,
            file_attr_normal,
            None,
        )
        if handle == invalid_handle:
            return True
        kernel32.CloseHandle(handle)
    return False


def _remove_ingame_bridge_artifacts(
    paths: AppPaths,
    *,
    remove_config: bool = True,
    remove_appdata: bool = False,
) -> tuple[list[str], list[str], list[str]]:
    """Remove all managed in-game bridge binaries, caches, configs, and optional AppData artifacts.

    Strict order: Patcher FIRST to guarantee zero zombie resurrection, then InGame, Helper, caches,
    configs, stray DLLs, standalone uninstaller, and optional AppData manager directories.
    Returns (removed_paths, remaining_paths, errors).
    """
    removed: list[str] = []
    remaining: list[str] = []
    errors: list[str] = []

    if paths.game_dir is None or not paths.game_dir.is_dir():
        return removed, remaining, errors

    bep = paths.game_dir / "BepInEx"
    patchers_root = bep / "patchers"
    plugins_root = bep / "plugins"
    cfg_dir = bep / "config"

    dir_targets: list[Path] = [
        patchers_root / "FanChenModManager.Patcher",
        plugins_root / "FanChenModManager.InGame",
        bep / "cache" / "FanChenRestartHelper",
        bep / "cache" / "FanChenModManager",
        bep / "cache" / "FanChenModManagerData",
        cfg_dir / "FanChenModManager",
    ]
    if remove_appdata and paths.appdata_dir is not None:
        dir_targets.extend([
            paths.appdata_dir / "FanChenModManagerData",
            paths.appdata_dir / "Mods" / "_fanchen_override",
            paths.appdata_dir / "Mods" / "__FanChenMergedOverride",
        ])

    file_targets: list[Path] = [
        cfg_dir / "FanChenModManager.bridge.json",
        cfg_dir / "FanChenModManager.catalog.json",
        cfg_dir / "FanChenModManager.pending_ops.json",
        cfg_dir / "FanChenModManager.rules.json",
        bep / STANDALONE_UNINSTALLER_BAT_NAME,
        paths.game_dir / STANDALONE_UNINSTALLER_BAT_NAME,
    ]
    if remove_config:
        file_targets.append(cfg_dir / "com.fanchen.modmanager.ingame.cfg")

    def _delete_dir(target: Path) -> None:
        if not target.exists():
            return
        try:
            shutil.rmtree(target)
            removed.append(str(target))
        except OSError as exc:
            errors.append(f"{target}: {exc}")

    def _delete_file(target: Path) -> None:
        if not target.exists():
            return
        try:
            target.unlink()
            removed.append(str(target))
        except OSError as exc:
            errors.append(f"{target}: {exc}")

    # 1. Patcher dir + stray top-level Patcher DLLs FIRST
    _delete_dir(dir_targets[0])
    if patchers_root.is_dir():
        for stray in sorted(patchers_root.glob("FanChenModManager.*.dll*")):
            if stray.is_file():
                _delete_file(stray)

    # 2. Remaining directories (InGame, Helper, caches, config dir, optional AppData)
    for d in dir_targets[1:]:
        _delete_dir(d)

    # 3. Stray top-level plugin DLLs
    if plugins_root.is_dir():
        for stray in sorted(plugins_root.glob("FanChenModManager.*.dll*")):
            if stray.is_file():
                _delete_file(stray)

    # 4. Config/bridge files & standalone uninstaller
    for f in file_targets:
        _delete_file(f)

    # 5. Per-path post-verification
    for target in (*dir_targets, *file_targets):
        if target.exists():
            remaining.append(str(target))
    for scan_dir in (patchers_root, plugins_root):
        if scan_dir.is_dir():
            for stray in sorted(scan_dir.glob("FanChenModManager.*.dll*")):
                if stray.exists():
                    remaining.append(str(stray))

    return removed, remaining, errors


def _sync_ingame_bridge_binaries(
    paths: AppPaths,
    enable_ingame_ui: bool,
    prebuilt_dir: Optional[Path] = None,
) -> bool:
    """Deploy or remove the 3 managed M2 C# bridge components in game_dir + installed_self_version.txt."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return False

    base_prebuilt, eff_self_ver, ws_rules_path = _resolve_effective_prebuilt_source(
        paths, explicit_prebuilt_dir=prebuilt_dir
    )
    patcher_target_dir = paths.game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher"
    ingame_target_dir = paths.game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame"
    helper_target_dir = paths.game_dir / "BepInEx" / "cache" / "FanChenRestartHelper"
    self_cache_dir = paths.game_dir / "BepInEx" / "cache" / "FanChenModManager"
    installed_ver_file = self_cache_dir / "installed_self_version.txt"

    if not enable_ingame_ui:
        _remove_ingame_bridge_artifacts(paths, remove_config=True, remove_appdata=False)
        return False

    src_patcher = base_prebuilt / PREBUILT_PATCHER_REL
    src_ingame = base_prebuilt / PREBUILT_INGAME_REL
    src_helper_dir = base_prebuilt / PREBUILT_HELPER_DIR_REL

    deployed_any = False
    if src_patcher.is_file():
        patcher_target_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src_patcher, patcher_target_dir / "FanChenModManager.Patcher.dll")
        deployed_any = True

    if src_ingame.is_file():
        ingame_target_dir.mkdir(parents=True, exist_ok=True)
        dest_ingame = ingame_target_dir / "FanChenModManager.InGame.dll"
        shutil.copy2(src_ingame, dest_ingame)
        for stale_suffix in (".disabled", ".off"):
            twin = ingame_target_dir / f"FanChenModManager.InGame.dll{stale_suffix}"
            if twin.is_file():
                twin.unlink(missing_ok=True)
        deployed_any = True

    if src_helper_dir.is_dir():
        helper_target_dir.mkdir(parents=True, exist_ok=True)
        forbidden_prefixes = ("bepinex.", "unityengine.", "unity.", "il2cpp", "0harmony")
        for item in src_helper_dir.iterdir():
            if not item.is_file():
                continue
            low = item.name.lower()
            if any(low.startswith(fp) for fp in forbidden_prefixes):
                continue
            shutil.copy2(item, helper_target_dir / item.name)
            deployed_any = True

    is_ready_in_game = (ingame_target_dir / "FanChenModManager.InGame.dll").is_file() or deployed_any
    if is_ready_in_game:
        try:
            self_cache_dir.mkdir(parents=True, exist_ok=True)
            tmp_ver = installed_ver_file.with_suffix(".txt.tmp")
            tmp_ver.write_text(f"{eff_self_ver}\n", encoding="utf-8")
            os.replace(tmp_ver, installed_ver_file)

            rules_src = ws_rules_path if (ws_rules_path is not None and ws_rules_path.is_file()) else DEFAULT_RULES_PATH
            if rules_src.is_file():
                shutil.copy2(rules_src, self_cache_dir / "rules.json")
            write_standalone_uninstaller_bat(paths.game_dir)
        except OSError:
            pass

    return is_ready_in_game


def uninstall_ingame_bridge(
    paths: AppPaths,
    *,
    remove_config: bool = True,
    remove_appdata: bool = True,
) -> dict[str, Any]:
    """Thoroughly uninstall the in-game bridge from game_dir without touching saves, BepInEx baseline, or other mods."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {
            "ok": False,
            "success": False,
            "enabled": False,
            "installed": False,
            "game_running": False,
            "removed_paths": [],
            "remaining_files": [],
            "remaining_paths": [],
            "failed_paths": [],
            "errors": ["未检测到有效游戏目录"],
            "message": "未检测到有效游戏目录，无法卸载游戏内盒子。",
        }

    with _scoped_game_dir(paths.game_dir):
        game_busy = (
            is_game_running()
            or is_process_running("A1.exe", game_dir=paths.game_dir)
            or is_process_running("FanChenRestartHelper.exe", game_dir=paths.game_dir)
        )
    if game_busy or _is_bridge_files_locked(paths.game_dir):
        return {
            "ok": False,
            "success": False,
            "enabled": bool(load_state(paths).get("enable_ingame_ui", True)),
            "installed": bool(get_game_status(paths).get("ingame_bridge_installed")),
            "game_running": True,
            "removed_paths": [],
            "remaining_files": [],
            "remaining_paths": [],
            "failed_paths": [],
            "errors": ["游戏进程或盒子组件正被占用"],
            "message": "检测到《不问凡尘》正在运行或盒子 DLL 正被占用，请先彻底退出游戏后再执行卸载。",
        }

    with _acquire_deploy_lock(paths, timeout_sec=10.0):
        state = load_state(paths)
        state["enable_ingame_ui"] = False
        state["ingame_ui_configured"] = True
        save_state(paths, state)

        removed, remaining, errors = _remove_ingame_bridge_artifacts(
            paths,
            remove_config=remove_config,
            remove_appdata=remove_appdata,
        )

        game_st = get_game_status(paths)
        still_installed = bool(game_st.get("ingame_bridge_installed"))

        manifest = load_manifest(paths)
        manifest["ingame_bridge_state"] = {
            "enabled": False,
            "installed": still_installed,
        }
        save_manifest(paths, manifest)

        try:
            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=state, rules=rules)
            export_ingame_catalog(
                paths,
                mods=mods,
                state=state,
                rules=rules,
                sync_to_game_dir=False,
            )
        except OSError:
            pass

    all_clean = (len(remaining) == 0) and (not still_installed)
    if all_clean:
        msg = (
            f"已彻底卸载游戏内盒子（共清理 {len(removed)} 项组件；"
            "游戏存档、BepInEx 底座与其他模组均已完好保留）。"
            "如您在 Steam 创意工坊订阅了本盒子 (3863786193)，建议顺手取消订阅。"
        )
    else:
        msg = f"游戏内盒子卸载未完全完成，仍有 {len(remaining)} 项残留，请关闭游戏或以管理员身份重试。"

    return {
        "ok": all_clean,
        "success": all_clean,
        "enabled": False,
        "installed": still_installed,
        "game_running": False,
        "removed_paths": removed,
        "remaining_files": remaining,
        "remaining_paths": remaining,
        "failed_paths": remaining,
        "errors": errors,
        "message": msg,
    }


# ---------------------------------------------------------------------------
# UGC Priority, Per-Character Winner & Dirty State Computation
# ---------------------------------------------------------------------------

def set_ugc_priority(paths: AppPaths, priority_order: list[str]) -> dict[str, Any]:
    """Save user's preferred native UGC pack priority order (index 0 = highest priority)."""
    if not isinstance(priority_order, list):
        raise ValueError("priority_order 必须是模组 ID 数组")
    clean_order = list(dict.fromkeys(str(x).strip() for x in priority_order if str(x).strip()))
    state = load_state(paths)
    state["ugc_priority"] = clean_order
    state["ugc_configured"] = True
    save_state(paths, state)
    return {
        "ok": True,
        "success": True,
        "priority_order": clean_order,
    }


def set_ugc_winner(paths: AppPaths, target_key: str, winner_mod_id: Optional[str]) -> dict[str, Any]:
    """Assign (or reset with None/'') the winning UGC mod for a specific character slot."""
    norm_key = str(target_key or "").replace("\\", "/").strip("/")
    if not norm_key.startswith("spaces/") or norm_key.count("/") != 2 or ".." in norm_key:
        raise ValueError(f"无效的角色槽位路径: {target_key}")

    state = load_state(paths)
    winners = dict(state.get("ugc_winners") or {})
    clean_winner = str(winner_mod_id).strip() if winner_mod_id is not None else ""
    if clean_winner:
        winners[norm_key] = clean_winner
    else:
        winners.pop(norm_key, None)

    state["ugc_winners"] = winners
    state["ugc_configured"] = True
    save_state(paths, state)
    return {
        "ok": True,
        "success": True,
        "target_key": norm_key,
        "winner_mod_id": clean_winner or None,
        "per_npc_overrides": winners,
    }


def _compute_desired_ugc_override_slots(
    mods: list[ModInfo],
    state: dict[str, Any],
) -> tuple[list[str], dict[str, str], dict[str, str]]:
    """Return (priority_order, clean_manual_overrides, winning_slots_for_overlaps)."""
    overlap_info = get_ugc_overlaps(mods, state)
    priority_order: list[str] = overlap_info["priority_order"]
    clean_overrides: dict[str, str] = overlap_info["per_npc_overrides"]
    winning_slots: dict[str, str] = {}
    for ov in overlap_info["overlaps"]:
        winning_slots[ov["target_key"]] = ov["effective_winner_mod_id"]
    return priority_order, clean_overrides, winning_slots


def _resolve_native_mod_id(mod: ModInfo) -> str:
    """Resolve official mod.json modId for native Unity PlayerPrefs registry sync."""
    mid = str(getattr(mod, "native_mod_id", "") or "").strip()
    if mid:
        return mid
    if mod.source_path:
        src = Path(mod.source_path)
        for cand_name in ("mod.json", "mod.json.fanchen_disabled", "mod.json.disabled"):
            cand = src / cand_name
            if cand.is_file():
                try:
                    loaded = json.loads(cand.read_text(encoding="utf-8-sig"))
                    if isinstance(loaded, dict):
                        val = str(loaded.get("modId") or "").strip()
                        if val:
                            return val
                except (OSError, json.JSONDecodeError):
                    pass
    return ""


def _parse_target_npc_info(target_key: str) -> tuple[str, bool]:
    """Return (npc_id_digits, is_canonical_npc_folder) for a target_key like 'spaces/10005/npc_100000_02'."""
    norm_key = str(target_key or "").replace("\\", "/").strip("/")
    if not norm_key:
        return "", False
    parts = [p for p in norm_key.split("/") if p]
    if not parts:
        return "", False
    npc_folder = parts[-1]
    m_npc = _NPC_DIGITS_RE.search(npc_folder)
    if not m_npc:
        return "", False
    npc_id = m_npc.group(1)
    is_canonical = npc_folder.lower() == f"npc_{npc_id.lower()}"
    return npc_id, is_canonical


def _format_native_enabled_entry(native_mod_id: str, target_key: str) -> Optional[str]:
    """Convert (modId, 'spaces/10005/npc_100000') -> '<modId>:spaces.10005.npc_100000#100000'."""
    clean_mid = str(native_mod_id or "").strip()
    norm_key = str(target_key or "").replace("\\", "/").strip("/")
    if not clean_mid or not norm_key:
        return None
    parts = [p for p in norm_key.split("/") if p]
    if not parts:
        return None
    npc_id, _ = _parse_target_npc_info(norm_key)
    if not npc_id:
        return None
    unit_id = ".".join(parts)
    return f"{clean_mid}:{unit_id}#{npc_id}"


def build_native_mod_registry_prefs(
    mods: list[ModInfo],
    state: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Pure builder for the 3 verified WorldApart Unity PlayerPrefs registry values.

    Produces exact strings (UTF-8 + NUL when written as REG_BINARY):
    - MOD_ENABLED_ENTRIES_V2_h2913630511: `<modId>:<unitId>#<npcId>` (strictly deduplicated by npcId:
      at most 1 active entry per npcId, preferring explicit ugc_winners then highest priority mod,
      and canonical `npc_<id>` slot over `_02`/`_2` variants within that mod)
    - MOD_ORDER_V1_h2735767082: `<modId>` per UGC package in priority order
    - MOD_DISABLED_PACKAGES_V1_h2297876066: `<modId>` per disabled UGC package
    """
    resolved_state = state if isinstance(state, dict) else {}
    enabled_map = (
        resolved_state.get("enabled_mods", {})
        if isinstance(resolved_state.get("enabled_mods"), dict)
        else {}
    )
    saved_priority = [str(x) for x in resolved_state.get("ugc_priority", []) if str(x).strip()]
    raw_overrides = resolved_state.get("ugc_winners") or resolved_state.get("per_npc_overrides") or {}
    saved_overrides: dict[str, str] = (
        {str(k).replace("\\", "/").strip("/"): str(v) for k, v in raw_overrides.items() if v}
        if isinstance(raw_overrides, dict)
        else {}
    )

    ugc_mods = [m for m in mods if m.mod_type == "native_ugc"]
    ugc_by_id = {m.id: m for m in ugc_mods}

    priority_order: list[str] = []
    for mid in saved_priority:
        if mid in ugc_by_id and mid not in priority_order:
            priority_order.append(mid)
    for m in ugc_mods:
        if m.id not in priority_order:
            priority_order.append(m.id)

    rank_map = {mid: idx for idx, mid in enumerate(priority_order)}
    ordered_ugc = sorted(ugc_mods, key=lambda m: rank_map.get(m.id, 999999))

    desired_enabled: dict[str, bool] = {
        m.id: bool(enabled_map.get(m.id, m.enabled))
        for m in ordered_ugc
    }
    native_ids: dict[str, str] = {m.id: _resolve_native_mod_id(m) for m in ordered_ugc}

    mod_order_list: list[str] = []
    disabled_packages_list: list[str] = []
    for m in ordered_ugc:
        nid = native_ids.get(m.id, "")
        if not nid:
            continue
        if nid not in mod_order_list:
            mod_order_list.append(nid)
        if (not desired_enabled[m.id]) and nid not in disabled_packages_list:
            disabled_packages_list.append(nid)

    enabled_ugc = [m for m in ordered_ugc if desired_enabled[m.id]]
    enabled_ids = {m.id for m in enabled_ugc}

    slot_candidates: dict[str, list[ModInfo]] = {}
    mod_npc_slots: dict[tuple[str, str], list[tuple[bool, str]]] = {}
    for mod in enabled_ugc:
        for target in mod.ugc_targets:
            norm_key = str(target).replace("\\", "/").strip("/")
            if norm_key:
                slot_candidates.setdefault(norm_key, []).append(mod)
                npc_id, is_canonical = _parse_target_npc_info(norm_key)
                if npc_id:
                    mod_npc_slots.setdefault((mod.id, npc_id), []).append((is_canonical, norm_key))

    effective_winners: dict[str, str] = {}
    overlap_winning_slots: dict[str, str] = {}
    clean_manual_overrides: dict[str, str] = {}
    # Group resolved slot winners by npcId so MOD_ENABLED_ENTRIES_V2 emits at most 1 entry per npcId
    npc_winner_candidates: dict[str, list[tuple[bool, bool, int, str, str]]] = {}

    for target_key, cands in sorted(slot_candidates.items()):
        cand_ids = {m.id for m in cands}
        manual_id = saved_overrides.get(target_key)
        is_manual = bool(manual_id and manual_id in enabled_ids and manual_id in cand_ids)
        if is_manual and manual_id is not None:
            winner_id = manual_id
            clean_manual_overrides[target_key] = manual_id
        else:
            winner_id = cands[0].id

        effective_winners[target_key] = winner_id
        if len(cands) >= 2:
            overlap_winning_slots[target_key] = winner_id

        winner_nid = native_ids.get(winner_id, "")
        npc_id, is_canonical = _parse_target_npc_info(target_key)
        if winner_nid and npc_id:
            npc_winner_candidates.setdefault(npc_id, []).append(
                (is_manual, is_canonical, rank_map.get(winner_id, 999999), winner_id, target_key)
            )

    chosen_entries: list[tuple[str, str]] = []
    for npc_id, items in npc_winner_candidates.items():
        manual_items = [it for it in items if it[0]]
        if manual_items:
            # Prefer explicit ugc_winners; break ties by canonical npc_<id> then mod priority rank
            manual_items.sort(key=lambda it: (0 if it[1] else 1, it[2], it[4]))
            chosen_mod_id = manual_items[0][3]
        else:
            # Prefer highest-priority enabled mod; break ties by canonical npc_<id>
            items.sort(key=lambda it: (it[2], 0 if it[1] else 1, it[4]))
            chosen_mod_id = items[0][3]

        # Within the chosen mod's variant slots for this npcId, prefer canonical npc_<id> (no _02/_2 suffix)
        variant_slots = mod_npc_slots.get((chosen_mod_id, npc_id), [])
        if variant_slots:
            variant_slots_sorted = sorted(
                set(variant_slots),
                key=lambda pair: (0 if pair[0] else 1, len(pair[1]), pair[1]),
            )
            chosen_target_key = variant_slots_sorted[0][1]
        else:
            chosen_target_key = (manual_items[0] if manual_items else items[0])[4]

        chosen_nid = native_ids.get(chosen_mod_id, "")
        formatted = _format_native_enabled_entry(chosen_nid, chosen_target_key)
        if formatted:
            chosen_entries.append((chosen_target_key, formatted))

    chosen_entries.sort(key=lambda pair: (pair[0], pair[1]))
    enabled_entries_list = list(dict.fromkeys(entry for _, entry in chosen_entries))

    values = {
        NATIVE_PREF_ENABLED_ENTRIES_KEY: "\n".join(enabled_entries_list),
        NATIVE_PREF_MOD_ORDER_KEY: "\n".join(mod_order_list),
        NATIVE_PREF_DISABLED_PACKAGES_KEY: "\n".join(disabled_packages_list),
    }

    return {
        "subkey": NATIVE_REGISTRY_SUBKEY,
        "values": values,
        "enabled_entries": enabled_entries_list,
        "mod_order": mod_order_list,
        "disabled_packages": disabled_packages_list,
        "winning_slots": effective_winners,
        "overlap_winning_slots": overlap_winning_slots,
        "priority_order": priority_order,
        "per_npc_overrides": clean_manual_overrides,
    }


def _is_temp_test_workspace(paths: Optional[AppPaths]) -> bool:
    """Return True if any path in AppPaths lies inside the OS temp directory (test isolation guard)."""
    if paths is None:
        return False
    try:
        tmp_root = Path(tempfile.gettempdir()).resolve()
    except OSError:
        return False
    for cand in (paths.appdata_dir, paths.game_dir, paths.manager_data_dir):
        if cand is None:
            continue
        try:
            Path(cand).resolve().relative_to(tmp_root)
            return True
        except (ValueError, OSError):
            continue
    return False


def sync_native_mod_registry_prefs(
    prefs: dict[str, Any],
    paths: Optional[AppPaths] = None,
    *,
    write_registry: Optional[bool] = None,
    registry_writer: Optional[Callable[[str, dict[str, bytes]], None]] = None,
) -> dict[str, Any]:
    """Write the 3 Unity PlayerPrefs REG_BINARY values to HKCU\\Software\\Nuverse\\WorldApart.

    Safety guards:
    - Never writes to real HKCU when `write_registry=False`, when `FANCHEN_DISABLE_REGISTRY_WRITE=1`,
      or when `paths` points inside the OS temp directory (prevents tests from polluting host HKCU).
    - Accepts an injectable `registry_writer(subkey, binary_map)` callback for deterministic unit testing.
    """
    subkey = str(prefs.get("subkey") or NATIVE_REGISTRY_SUBKEY)
    raw_values = prefs.get("values") if isinstance(prefs.get("values"), dict) else {}
    binary_map: dict[str, bytes] = {
        str(k): str(v or "").encode("utf-8") + b"\x00"
        for k, v in raw_values.items()
    }

    if registry_writer is not None:
        registry_writer(subkey, binary_map)
        return {
            "ok": True,
            "written": True,
            "skipped_reason": None,
            "subkey": subkey,
            "keys_written": list(binary_map.keys()),
        }

    if write_registry is False:
        return {
            "ok": True,
            "written": False,
            "skipped_reason": "disabled_by_caller",
            "subkey": subkey,
            "keys_written": [],
        }

    if os.environ.get("FANCHEN_DISABLE_REGISTRY_WRITE", "").strip().lower() in ("1", "true", "yes"):
        return {
            "ok": True,
            "written": False,
            "skipped_reason": "disabled_by_env",
            "subkey": subkey,
            "keys_written": [],
        }

    if write_registry is None and _is_temp_test_workspace(paths):
        return {
            "ok": True,
            "written": False,
            "skipped_reason": "temp_workspace_guard",
            "subkey": subkey,
            "keys_written": [],
        }

    if sys.platform != "win32":
        return {
            "ok": True,
            "written": False,
            "skipped_reason": "non_windows",
            "subkey": subkey,
            "keys_written": [],
        }

    import winreg

    with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, subkey, 0, winreg.KEY_SET_VALUE) as hkey:
        for val_name, raw_bytes in binary_map.items():
            winreg.SetValueEx(hkey, val_name, 0, winreg.REG_BINARY, raw_bytes)

    return {
        "ok": True,
        "written": True,
        "skipped_reason": None,
        "subkey": subkey,
        "keys_written": list(binary_map.keys()),
    }


def compute_dirty_state(
    paths: AppPaths,
    mods: list[ModInfo],
    state: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Compare desired state against deployed disk/manifest state to drive '应用变更 (N)'."""
    resolved_state = state if isinstance(state, dict) else load_state(paths)
    enabled_map = (
        resolved_state.get("enabled_mods", {})
        if isinstance(resolved_state.get("enabled_mods"), dict)
        else {}
    )
    manifest = load_manifest(paths)
    reasons: list[str] = []

    for mod in mods:
        if mod.mod_type not in (*CODE_MOD_TYPES, "native_ugc"):
            mod.dirty = False
            continue
        want_enabled = bool(enabled_map.get(mod.id, mod.enabled))
        is_deployed = bool(mod.deployed)
        mod.dirty = want_enabled != is_deployed
        if mod.dirty:
            action_word = "启用" if want_enabled else "停用"
            reasons.append(f"待{action_word}「{mod.name}」")

    # Check UGC priority / per-character winner overrides vs last synced native PlayerPrefs
    has_ugc_prefs = bool(
        resolved_state.get("ugc_configured")
        or resolved_state.get("ugc_priority")
        or resolved_state.get("ugc_winners")
    )
    applied_ugc = manifest.get("ugc_override_state")
    applied_registry = manifest.get("native_ugc_registry_prefs")
    if has_ugc_prefs or isinstance(applied_ugc, dict) or isinstance(applied_registry, dict):
        desired_prefs = build_native_mod_registry_prefs(mods, resolved_state)
        prio = desired_prefs["priority_order"]
        manual_ov = desired_prefs["per_npc_overrides"]
        winning_slots = desired_prefs["overlap_winning_slots"]
        applied_slots = (applied_ugc or {}).get("winning_slots", {}) if isinstance(applied_ugc, dict) else {}
        applied_prio = (applied_ugc or {}).get("priority_order", []) if isinstance(applied_ugc, dict) else []
        applied_manual = (applied_ugc or {}).get("per_npc_overrides", {}) if isinstance(applied_ugc, dict) else {}

        registry_differs = isinstance(applied_registry, dict) and desired_prefs["values"] != applied_registry
        if (
            winning_slots != applied_slots
            or (has_ugc_prefs and (prio != applied_prio or manual_ov != applied_manual))
            or registry_differs
        ):
            reasons.append("已调整角色外观生效顺序或立绘选择")

    # Check Milestone 2 In-Game UI bridge state vs deployed state
    game_st = get_game_status(paths)
    eff_prebuilt, _, _ = _resolve_effective_prebuilt_source(paths)
    want_ingame = bool(resolved_state.get("enable_ingame_ui", True))
    installed_ingame = bool(game_st.get("ingame_bridge_installed"))
    prebuilt_ready = bool(game_st.get("ingame_bridge_prebuilt_ready")) or check_ingame_prebuilt_ready(eff_prebuilt)
    ingame_configured = bool(resolved_state.get("ingame_ui_configured"))
    applied_bridge = manifest.get("ingame_bridge_state")
    bridge_outdated = check_ingame_bridge_outdated(paths.game_dir, prebuilt_dir=eff_prebuilt)

    if (not want_ingame) and installed_ingame:
        reasons.append("待移除游戏内标题页面板")
    elif want_ingame and installed_ingame and bridge_outdated:
        reasons.append("游戏内面板有新版组件待更新")
    elif want_ingame and (not installed_ingame):
        if bridge_outdated:
            reasons.append("游戏内面板有新版组件待更新")
        elif ingame_configured and (
            prebuilt_ready
            or not isinstance(applied_bridge, dict)
            or applied_bridge.get("enabled") is not True
        ):
            reasons.append("待部署游戏内标题页面板")
        elif prebuilt_ready and bool(game_st.get("bepinex_installed")) and manifest.get("last_deployed_at"):
            reasons.append("待部署游戏内标题页面板")
    elif ingame_configured and isinstance(applied_bridge, dict) and applied_bridge.get("enabled") != want_ingame:
        reasons.append("待部署游戏内标题页面板" if want_ingame else "待移除游戏内标题页面板")

    return {
        "is_dirty": len(reasons) > 0,
        "pending_count": len(reasons),
        "reasons": reasons,
    }


# ---------------------------------------------------------------------------
# Profile Management
# ---------------------------------------------------------------------------

def list_profiles(paths: AppPaths) -> list[ProfileInfo]:
    state = load_state(paths)
    profiles: list[ProfileInfo] = []
    for name, raw in state.get("profiles", {}).items():
        if not isinstance(raw, dict):
            continue
        profiles.append(
            ProfileInfo(
                name=str(raw.get("name") or name),
                enabled_ids=[str(x) for x in raw.get("enabled_ids", [])],
                description=str(raw.get("description", "")),
                builtin=bool(raw.get("builtin", False)),
                created_at=str(raw.get("created_at", "")),
                updated_at=str(raw.get("updated_at", "")),
            )
        )
    profiles.sort(key=lambda p: (not p.builtin, p.name))
    return profiles


def save_profile(
    paths: AppPaths,
    name: str,
    enabled_ids: list[str],
    description: str = "",
) -> ProfileInfo:
    clean_name = name.strip()
    if not clean_name:
        raise ValueError("配置方案名称不能为空。")
    state = load_state(paths)
    existing = state.get("profiles", {}).get(clean_name, {})
    if isinstance(existing, dict) and existing.get("builtin"):
        raise ValueError(f"内置方案「{clean_name}」受保护，不可覆盖，请使用新的方案名称。")
    now = _now_iso()
    created_at = str(existing.get("created_at") or now) if isinstance(existing, dict) else now
    dedup_ids = list(dict.fromkeys(str(x) for x in enabled_ids))

    profile = ProfileInfo(
        name=clean_name,
        enabled_ids=dedup_ids,
        description=description or (str(existing.get("description", "")) if isinstance(existing, dict) else ""),
        builtin=False,
        created_at=created_at,
        updated_at=now,
    )
    state.setdefault("profiles", {})[clean_name] = profile.to_dict()
    save_state(paths, state)
    return profile


def apply_profile(paths: AppPaths, name: str) -> dict[str, Any]:
    state = load_state(paths)
    profiles = state.get("profiles", {})
    if name not in profiles:
        raise KeyError(f"未找到名为「{name}」的配置方案。")
    prof = profiles[name]
    target_enabled = {str(x) for x in prof.get("enabled_ids", [])}

    known_ids: set[str] = set(state.get("enabled_mods", {}).keys())
    try:
        for discovered in scan_all_mods(paths, state=state):
            known_ids.add(discovered.id)
    except OSError:
        pass

    new_enabled_map: dict[str, bool] = {}
    for mod_id in sorted(known_ids):
        new_enabled_map[mod_id] = mod_id in target_enabled
    for mod_id in target_enabled:
        new_enabled_map[mod_id] = True

    state["enabled_mods"] = new_enabled_map
    state["active_profile"] = name
    save_state(paths, state)
    return state


def delete_profile(paths: AppPaths, name: str) -> dict[str, Any]:
    clean_name = str(name or "").strip()
    state = load_state(paths)
    profiles = state.get("profiles", {})
    if clean_name not in profiles:
        return {"ok": False, "success": False, "message": f"配置方案「{clean_name}」不存在。"}
    if isinstance(profiles[clean_name], dict) and profiles[clean_name].get("builtin"):
        return {"ok": False, "success": False, "message": f"内置方案「{clean_name}」不可删除。"}
    del profiles[clean_name]
    if state.get("active_profile") == clean_name:
        state["active_profile"] = "默认方案"
    save_state(paths, state)
    return {"ok": True, "success": True, "message": f"已删除配置方案「{clean_name}」。"}


# ---------------------------------------------------------------------------
# Managed BepInEx 6 Baseline Extraction & Offline BepInEx.cfg
# ---------------------------------------------------------------------------

def _write_offline_bepinex_cfg(game_dir: Path) -> Path:
    cfg_dir = game_dir / "BepInEx" / "config"
    cfg_dir.mkdir(parents=True, exist_ok=True)
    cfg_path = cfg_dir / "BepInEx.cfg"

    unity_libs_zip = "2022.3.43.zip"
    ulibs_dir = game_dir / "BepInEx" / "unity-libs"
    if ulibs_dir.is_dir():
        zips = sorted(ulibs_dir.glob("*.zip"))
        if zips:
            unity_libs_zip = zips[0].name

    if not cfg_path.is_file():
        content = (
            "[Chainloader]\n"
            "HideManagerGameObject = true\n\n"
            "[IL2CPP]\n"
            f"UnityBaseLibrariesSource = {unity_libs_zip}\n\n"
            "[Logging.Console]\n"
            "Enabled = false\n\n"
            "[Logging.Disk]\n"
            "Enabled = true\n"
        )
        cfg_path.write_text(content, encoding="utf-8")
        return cfg_path

    lines = cfg_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
    desired = {
        "chainloader": ("HideManagerGameObject", "true"),
        "il2cpp": ("UnityBaseLibrariesSource", unity_libs_zip),
    }
    found = {sec: False for sec in desired}
    out_lines: list[str] = []
    cur_sec = ""

    for line in lines:
        stripped = line.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            if cur_sec in desired and not found[cur_sec]:
                k, v = desired[cur_sec]
                out_lines.append(f"{k} = {v}")
                found[cur_sec] = True
            cur_sec = stripped[1:-1].strip().lower()
            out_lines.append(line)
            continue
        if cur_sec in desired and "=" in stripped and not stripped.startswith("#"):
            k, _ = stripped.split("=", 1)
            target_k, target_v = desired[cur_sec]
            if k.strip().lower() == target_k.lower():
                out_lines.append(f"{target_k} = {target_v}")
                found[cur_sec] = True
                continue
        out_lines.append(line)

    if cur_sec in desired and not found[cur_sec]:
        k, v = desired[cur_sec]
        out_lines.append(f"{k} = {v}")
        found[cur_sec] = True

    for sec, is_done in found.items():
        if not is_done:
            sec_title = "Chainloader" if sec == "chainloader" else "IL2CPP"
            k, v = desired[sec]
            out_lines.extend(["", f"[{sec_title}]", f"{k} = {v}"])

    cfg_path.write_text("\n".join(out_lines).rstrip() + "\n", encoding="utf-8")
    return cfg_path


def _extract_baseline_from_dir(source_root: Path, game_dir: Path) -> int:
    copied = 0
    for dirpath, _dirnames, filenames in os.walk(source_root):
        for fname in filenames:
            src = Path(dirpath) / fname
            rel = src.relative_to(source_root).as_posix()
            if _is_baseline_relpath(rel) and rel.lower() != _BASELINE_CFG_RELPATH:
                dest = game_dir / Path(rel)
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, dest)
                copied += 1
    return copied


def _extract_baseline_from_zip(zip_path: Path, game_dir: Path) -> int:
    copied = 0
    with zipfile.ZipFile(zip_path, "r") as zf:
        prefix = ""
        for info in zf.infolist():
            name = _decode_zip_name(info).lstrip("/")
            low = name.lower()
            if "bepinex/core/" in low:
                prefix = name[: low.find("bepinex/core/")]
                break
            if low.endswith("/winhttp.dll"):
                prefix = name[: low.rfind("winhttp.dll")]
                break

        prefix_lower = prefix.lower()
        for info in zf.infolist():
            if info.is_dir():
                continue
            name = _decode_zip_name(info).lstrip("/")
            if prefix_lower and not name.lower().startswith(prefix_lower):
                continue
            rel = name[len(prefix) :].lstrip("/")
            if not rel:
                continue
            if _is_baseline_relpath(rel) and rel.lower() != _BASELINE_CFG_RELPATH:
                dest = game_dir / Path(rel)
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                copied += 1
    return copied


def _is_valid_baseline_dir(folder: Optional[Path]) -> bool:
    if folder is None or not folder.is_dir():
        return False
    if _find_child_ci(folder, "winhttp.dll") is not None:
        return True
    bep = _find_child_ci(folder, "BepInEx")
    if bep is not None and bep.is_dir() and _find_child_ci(bep, "core") is not None:
        return True
    return False


def _zip_contains_baseline(zip_path: Path) -> bool:
    if not zip_path.is_file() or zip_path.suffix.lower() != ".zip":
        return False
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            for info in zf.infolist():
                low = _decode_zip_name(info).lstrip("/").lower()
                if "bepinex/core/" in low or low == "winhttp.dll" or low.endswith("/winhttp.dll"):
                    return True
    except (OSError, zipfile.BadZipFile):
        return False
    return False


def _resolve_donor_source(donor_path: Path) -> tuple[str, Path]:
    if donor_path.is_file() and donor_path.suffix.lower() == ".zip":
        if _zip_contains_baseline(donor_path):
            return ("zip", donor_path)
        raise FileNotFoundError(f"压缩包中未包含运行底座文件：{donor_path}")

    if donor_path.is_dir():
        if _is_valid_baseline_dir(donor_path):
            return ("dir", donor_path)

        for self_base_rel in (
            Path("fanchen_mm") / "prebuilt" / "bepinex_baseline",
            Path("prebuilt") / "bepinex_baseline",
        ):
            self_base = donor_path / self_base_rel
            if _is_valid_baseline_dir(self_base):
                return ("dir", self_base)

        payload_dir = _find_child_ci(donor_path, "Payload")
        if payload_dir is not None and payload_dir.is_dir():
            fw_dir = _find_child_ci(payload_dir, "Framework")
            if _is_valid_baseline_dir(fw_dir) and fw_dir is not None:
                return ("dir", fw_dir)

        for child in sorted(donor_path.iterdir(), key=lambda p: p.name.lower()):
            if child.is_dir() and _is_valid_baseline_dir(child):
                return ("dir", child)
        for child in sorted(donor_path.iterdir(), key=lambda p: p.name.lower()):
            if child.is_file() and child.suffix.lower() == ".zip" and _zip_contains_baseline(child):
                return ("zip", child)

    raise FileNotFoundError(f"在指定路径中未找到可用的运行底座文件：{donor_path}")


def ensure_bepinex_baseline(
    paths: AppPaths,
    donor_mod_path: Optional[Path | str] = None,
    mods: Optional[list[ModInfo]] = None,
) -> dict[str, Any]:
    """Install managed BepInEx 6.0.0-be.788 baseline from prebuilt/bepinex_baseline or a donor mod."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {"success": False, "message": "未找到有效的游戏目录，无法安装运行底座。"}

    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        return {"success": False, "message": "检测到游戏 WorldApart.exe 正在运行，请先关闭游戏再安装底座。"}

    donor_candidate: Optional[Path] = Path(donor_mod_path) if donor_mod_path is not None else None

    if donor_candidate is None:
        # 1. Highest-priority clean bundled baseline (prebuilt/bepinex_baseline or cached baseline)
        for clean_base in (
            PREBUILT_BASELINE_DIR,
            paths.game_dir / "BepInEx" / "cache" / "FanChenModManager" / "bepinex_baseline",
        ):
            if _is_valid_baseline_dir(clean_base):
                donor_candidate = clean_base
                break

        # 2. Subscribed/discovered mods with bundled BepInEx (mirror, direct, Payload/Framework, zip)
        if donor_candidate is None and mods:
            ordered = sorted(
                [m for m in mods if m.has_bundled_bepinex and m.source_path],
                key=lambda m: {
                    "bepinex_mirror": 0,
                    "bepinex_direct": 1,
                    "bepinex_payload": 2,
                    "bepinex_zip": 3,
                }.get(m.mod_type, 9),
            )
            if ordered:
                for cand_mod in ordered:
                    cand_path = Path(cand_mod.zip_path or cand_mod.source_path)
                    try:
                        _resolve_donor_source(cand_path)
                        donor_candidate = cand_path
                        break
                    except FileNotFoundError:
                        continue

        # 3. Direct scan of workshop_dir
        if donor_candidate is None and paths.workshop_dir is not None and paths.workshop_dir.is_dir():
            for child in sorted(paths.workshop_dir.iterdir(), key=lambda p: p.name):
                if not child.is_dir():
                    continue
                try:
                    _resolve_donor_source(child)
                    donor_candidate = child
                    break
                except FileNotFoundError:
                    continue

    if donor_candidate is None:
        return {
            "success": False,
            "message": "未在已安装或已订阅模组中找到包含运行底座的源包，请先订阅包含框架的功能扩展（如 3817030666 或 3821078180）。",
        }

    try:
        kind, resolved = _resolve_donor_source(donor_candidate)
    except FileNotFoundError as exc:
        return {"success": False, "message": str(exc)}

    if kind == "zip":
        files_extracted = _extract_baseline_from_zip(resolved, paths.game_dir)
    else:
        files_extracted = _extract_baseline_from_dir(resolved, paths.game_dir)

    if files_extracted == 0:
        return {
            "success": False,
            "message": f"未能从 {resolved} 提取到有效的运行底座文件。",
        }

    (paths.game_dir / "BepInEx" / "plugins").mkdir(parents=True, exist_ok=True)
    cfg_path = _write_offline_bepinex_cfg(paths.game_dir)

    manifest = load_manifest(paths)
    manifest["bepinex_managed"] = True
    manifest["bepinex_version"] = _DEFAULT_BEPINEX_VERSION
    manifest["last_game_assembly_hash"] = compute_game_assembly_hash(paths.game_dir)
    save_manifest(paths, manifest)

    return {
        "success": True,
        "message": f"已安装托管运行底座 {_DEFAULT_BEPINEX_VERSION}（共 {files_extracted} 个文件）并生成离线配置。",
        "donor": str(resolved),
        "bepinex_version": _DEFAULT_BEPINEX_VERSION,
        "files_extracted": files_extracted,
        "cfg_path": str(cfg_path),
    }


# ---------------------------------------------------------------------------
# Interop Cleanup, Native UGC Restore & Vanilla Safe Rescue
# ---------------------------------------------------------------------------

def clean_interop(paths: AppPaths) -> dict[str, Any]:
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {"success": False, "cleaned": False, "message": "游戏目录不存在，无法清理缓存。"}
    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        return {"success": False, "cleaned": False, "message": "检测到游戏正在运行，请先关闭游戏再清理缓存。"}

    interop_dir = paths.game_dir / "BepInEx" / "interop"
    cleaned = False
    if interop_dir.is_dir():
        shutil.rmtree(interop_dir)
        cleaned = True

    manifest = load_manifest(paths)
    manifest["last_game_assembly_hash"] = compute_game_assembly_hash(paths.game_dir)
    save_manifest(paths, manifest)

    return {
        "success": True,
        "cleaned": cleaned,
        "message": "已清理过期运行缓存，下次启动游戏将自动重建。" if cleaned else "运行缓存目录不存在，无需清理。",
    }


def _set_doorstop_enabled(game_dir: Path, enabled: bool) -> bool:
    ini_path = game_dir / "doorstop_config.ini"
    if not ini_path.is_file():
        return False
    lines = ini_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
    out: list[str] = []
    in_general = False
    replaced = False
    val_str = "true" if enabled else "false"
    for line in lines:
        stripped = line.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            if in_general and not replaced:
                out.append(f"enabled = {val_str}")
                replaced = True
            in_general = stripped[1:-1].strip().lower() == "general"
            out.append(line)
            continue
        if in_general and "=" in stripped and not stripped.startswith("#") and not stripped.startswith(";"):
            k, _ = stripped.split("=", 1)
            if k.strip().lower() == "enabled":
                out.append(f"enabled = {val_str}")
                replaced = True
                continue
        out.append(line)
    if in_general and not replaced:
        out.append(f"enabled = {val_str}")
        replaced = True
    if not replaced:
        out.extend(["", "[General]", f"enabled = {val_str}"])
    ini_path.write_text("\n".join(out).rstrip() + "\n", encoding="utf-8")
    return True


def _restore_doorstop_if_backed_up(paths: AppPaths) -> None:
    if paths.game_dir is None:
        return
    backup_dir = paths.manager_data_dir / "vanilla_backup"
    backed_winhttp = backup_dir / "winhttp.dll"
    target_winhttp = paths.game_dir / "winhttp.dll"
    if backed_winhttp.is_file() and not target_winhttp.is_file():
        shutil.move(str(backed_winhttp), str(target_winhttp))
    if (paths.game_dir / "doorstop_config.ini").is_file():
        _set_doorstop_enabled(paths.game_dir, True)


def _enable_ugc_pack_on_disk(mod_dir: Path) -> bool:
    """Restore mod.json.fanchen_disabled -> mod.json and spaces.fanchen_disabled -> spaces."""
    changed = False
    if not mod_dir.is_dir():
        return False
    for dis_name in ("mod.json.fanchen_disabled", "mod.json.disabled"):
        dis_json = mod_dir / dis_name
        act_json = mod_dir / "mod.json"
        if dis_json.is_file() and not act_json.exists():
            os.replace(dis_json, act_json)
            changed = True
    for dis_sp in ("spaces.fanchen_disabled", "spaces.disabled"):
        dis_spaces = mod_dir / dis_sp
        act_spaces = mod_dir / "spaces"
        if dis_spaces.is_dir() and not act_spaces.exists():
            os.replace(dis_spaces, act_spaces)
            changed = True
    return changed


def _disable_ugc_pack_on_disk(mod_dir: Path) -> bool:
    """Reversibly rename mod.json -> mod.json.fanchen_disabled and spaces -> spaces.fanchen_disabled."""
    changed = False
    if not mod_dir.is_dir():
        return False
    act_json = mod_dir / "mod.json"
    dis_json = mod_dir / "mod.json.fanchen_disabled"
    if act_json.is_file():
        os.replace(act_json, dis_json)
        changed = True
    act_spaces = mod_dir / "spaces"
    dis_spaces = mod_dir / "spaces.fanchen_disabled"
    if act_spaces.is_dir() and not dis_spaces.exists():
        os.replace(act_spaces, dis_spaces)
        changed = True
    return changed


def _remove_managed_ugc_override_pack(paths: AppPaths) -> bool:
    if paths.appdata_dir is None:
        return False
    removed = False
    for folder_name in ("_fanchen_override", "__FanChenMergedOverride"):
        ov_dir = paths.appdata_dir / "Mods" / folder_name
        if ov_dir.is_dir():
            shutil.rmtree(ov_dir)
            removed = True
    return removed


def rescue_to_vanilla(paths: AppPaths) -> dict[str, Any]:
    """One-click safe rescue: disable Doorstop, remove managed UGC override, restore disabled UGC packs, preserve saves & configs."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {"success": False, "message": "未找到游戏目录，无法执行还原原版。"}
    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        return {"success": False, "message": "检测到游戏 WorldApart.exe 正在运行，请先关闭游戏再执行还原原版。"}

    backup_dir = paths.manager_data_dir / "vanilla_backup"
    backup_dir.mkdir(parents=True, exist_ok=True)

    doorstop_disabled = False
    ini_path = paths.game_dir / "doorstop_config.ini"
    if ini_path.is_file():
        ini_backup = backup_dir / "doorstop_config.ini.bak"
        if not ini_backup.is_file():
            shutil.copy2(ini_path, ini_backup)
        doorstop_disabled = _set_doorstop_enabled(paths.game_dir, False)

    winhttp_backed_up = False
    winhttp_path = paths.game_dir / "winhttp.dll"
    if winhttp_path.is_file():
        shutil.move(str(winhttp_path), str(backup_dir / "winhttp.dll"))
        winhttp_backed_up = True

    # Remove _fanchen_override and restore any .fanchen_disabled UGC packs cleanly
    override_removed = _remove_managed_ugc_override_pack(paths)
    manifest = load_manifest(paths)
    restored_ugc_count = 0

    for _mid, rec in list((manifest.get("disabled_ugc_mods") or {}).items()):
        if isinstance(rec, dict) and rec.get("source_path"):
            if _enable_ugc_pack_on_disk(Path(str(rec["source_path"]))):
                restored_ugc_count += 1

    for root in (
        paths.workshop_dir,
        paths.manager_data_dir / "local_mods",
        (paths.appdata_dir / "Mods") if paths.appdata_dir else None,
    ):
        if root is not None and root.is_dir():
            try:
                for child in root.iterdir():
                    if child.is_dir() and _enable_ugc_pack_on_disk(child):
                        restored_ugc_count += 1
            except OSError:
                pass

    manifest["disabled_ugc_mods"] = {}
    manifest["ugc_override_state"] = None
    manifest["native_ugc_registry_prefs"] = None
    save_manifest(paths, manifest)

    # Reset the 3 native PlayerPrefs registry values cleanly (respects temp workspace guard)
    try:
        sync_native_mod_registry_prefs(
            {
                "subkey": NATIVE_REGISTRY_SUBKEY,
                "values": {
                    NATIVE_PREF_ENABLED_ENTRIES_KEY: "",
                    NATIVE_PREF_MOD_ORDER_KEY: "",
                    NATIVE_PREF_DISABLED_PACKAGES_KEY: "",
                },
            },
            paths=paths,
        )
    except OSError:
        pass

    return {
        "success": True,
        "message": "已恢复原版启动环境（已停用扩展注入、清理历史覆盖层并重置原版模组配置；玩家存档与参数配置完好保留）。",
        "doorstop_disabled": doorstop_disabled,
        "winhttp_backed_up": winhttp_backed_up,
        "ugc_override_removed": override_removed,
        "restored_ugc_packs": restored_ugc_count,
        "backup_dir": str(backup_dir),
    }


# ---------------------------------------------------------------------------
# Mod Deployment Engine (Code Mods + Companion Extraction + Real Native UGC)
# ---------------------------------------------------------------------------

def _deploy_subdir_direct_plugins(
    source_root: Path,
    game_dir: Path,
    mod: ModInfo,
    rules: dict[str, Any],
    result: DeployResult,
) -> tuple[list[str], list[str]]:
    """Deploy a subdirectory-organized bepinex_direct package (e.g. 3848562250 with 01-插件/*.dll + 02-素材模板/).

    - Deploys plugin .dlls into BepInEx/plugins/<dll_stem>/<dll_name> (shared contracts -> BepInEx/plugins/<name>).
    - Strictly skips 05-源码/, 03-工具/, BepInEx-runtime.zip, unity-libs-*.zip, *.bak*, *.ps1, *.bat.
    - If sibling 02-素材模板/ exists and <game_dir>/<primary_stem>/ does NOT exist yet, copies template once
      without ever overwriting an existing player directory.
    """
    deployed_files: list[str] = []
    deployed_contracts: list[str] = []

    # Count pure-baseline zips at root as stripped baseline files
    try:
        for child in source_root.iterdir():
            if child.is_file() and _is_pure_baseline_zip_relpath(child.name):
                result.stripped_bepinex_files += 1
    except OSError:
        pass

    rel_dll_entries = [d.replace("\\", "/").lstrip("/") for d in mod.dll_files if "/" in d.replace("\\", "/")]
    plugin_subdir_names: list[str] = []
    for rel_d in rel_dll_entries:
        top = rel_d.split("/", 1)[0]
        if top and top not in plugin_subdir_names:
            plugin_subdir_names.append(top)

    primary_stem = (
        mod.plugin_dirs[0]
        if mod.plugin_dirs
        else (Path(rel_dll_entries[0]).stem if rel_dll_entries else source_root.name)
    )

    for psub_name in plugin_subdir_names:
        psub_dir = source_root / psub_name
        if not psub_dir.is_dir():
            continue
        for item in sorted(psub_dir.iterdir(), key=lambda p: p.name.lower()):
            if not item.is_file():
                continue
            fname = item.name
            rel_src = item.relative_to(source_root).as_posix()
            if _is_baseline_relpath(rel_src):
                result.stripped_bepinex_files += 1
                continue
            if _has_bak_segment(rel_src) or _is_ignored_direct_root_relpath(rel_src):
                continue

            fl = fname.lower()
            if fl.endswith(".dll") and fl != "winhttp.dll":
                if is_shared_contract(fname, rules):
                    dest_rel = f"BepInEx/plugins/{fname}"
                    deployed_contracts.append(fname)
                else:
                    dll_stem = Path(fname).stem
                    dest_rel = f"BepInEx/plugins/{dll_stem}/{fname}"
            elif fl.endswith(".cfg") and fl != "bepinex.cfg":
                dest_rel = f"BepInEx/config/{fname}"
            else:
                dest_rel = f"BepInEx/plugins/{primary_stem}/{fname}"

            dest = game_dir / Path(dest_rel)
            if _is_preserved_user_config(dest_rel) and dest.exists():
                result.preserved_configs.append(dest_rel)
                continue
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(item, dest)
            deployed_files.append(dest_rel)
            if dest.name.lower().endswith(".dll"):
                for stale_ext in (".disabled", ".off"):
                    twin = dest.with_name(dest.name + stale_ext)
                    if twin.is_file():
                        twin.unlink(missing_ok=True)

    # First-time non-overwriting initialization of 02-素材模板/ -> <game_dir>/<primary_stem>/
    template_src: Optional[Path] = None
    try:
        for child in sorted(source_root.iterdir(), key=lambda p: p.name.lower()):
            if child.is_dir() and (
                child.name.lower() in _ASSET_TEMPLATE_DIR_NAMES or "素材模板" in child.name
            ):
                template_src = child
                break
    except OSError:
        template_src = None

    if template_src is not None and primary_stem:
        template_dest = game_dir / primary_stem
        if not template_dest.exists():
            for dirpath, _dirnames, filenames in os.walk(template_src):
                for fname in filenames:
                    src_f = Path(dirpath) / fname
                    rel_t = src_f.relative_to(template_src).as_posix()
                    if _has_bak_segment(rel_t):
                        continue
                    fl = fname.lower()
                    if any(fl.endswith(ext) for ext in (".ps1", ".bat", ".cmd")):
                        continue
                    dst_f = template_dest / Path(rel_t)
                    dst_f.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src_f, dst_f)
        else:
            result.preserved_configs.append(f"{primary_stem}/")

    return deployed_files, sorted(set(deployed_contracts))


def _deploy_from_dir(
    source_root: Path,
    game_dir: Path,
    mod: ModInfo,
    rules: dict[str, Any],
    result: DeployResult,
) -> tuple[list[str], list[str]]:
    deployed_files: list[str] = []
    deployed_contracts: list[str] = []

    is_direct_mod = mod.mod_type == "bepinex_direct"
    has_root_bepinex = _find_child_ci(source_root, "BepInEx") is not None
    loose_direct_mode = is_direct_mod and not has_root_bepinex

    # Subdirectory-organized direct plugin layout (e.g. 01-插件/*.dll + 02-素材模板/)
    if loose_direct_mode and any("/" in d.replace("\\", "/") for d in mod.dll_files):
        return _deploy_subdir_direct_plugins(source_root, game_dir, mod, rules, result)

    loose_subdir = ""
    if loose_direct_mode:
        if mod.plugin_dirs:
            loose_subdir = mod.plugin_dirs[0]
        elif mod.dll_files:
            non_contracts = [d for d in sorted(mod.dll_files) if not is_shared_contract(d, rules)]
            loose_subdir = Path(non_contracts[0]).stem if non_contracts else Path(sorted(mod.dll_files)[0]).stem
        else:
            loose_subdir = source_root.name

    for dirpath, _dirnames, filenames in os.walk(source_root):
        for fname in filenames:
            src = Path(dirpath) / fname
            rel = src.relative_to(source_root).as_posix()

            if _is_baseline_relpath(rel):
                result.stripped_bepinex_files += 1
                continue
            if _is_ignored_mod_file(rel):
                continue

            if not rel.lower().startswith("bepinex/"):
                if _is_pure_baseline_zip_relpath(rel):
                    result.stripped_bepinex_files += 1
                    continue
                if has_root_bepinex:
                    # Strict v1.4.1 whitelist when mod ships a BepInEx/ tree:
                    # Outside BepInEx/, ONLY allow whitelisted game-root runtime data dirs
                    # (BwsDualVideo/, A1IndexTTSMod/, StreamingAssets/, WorldApart_Data/)
                    # or direct root plugin DLLs/contracts redirected into BepInEx/plugins/.
                    top_seg = rel.split("/", 1)[0].lower() if "/" in rel else ""
                    if top_seg in _ALLOWED_GAME_ROOT_DATA_DIRS:
                        pass
                    elif is_direct_mod and "/" not in rel and is_shared_contract(fname, rules):
                        rel = f"BepInEx/plugins/{fname}"
                    elif (
                        is_direct_mod
                        and "/" not in rel
                        and fname.lower().endswith(".dll")
                        and fname.lower() != "winhttp.dll"
                        and not _has_bak_segment(rel)
                        and classify_dll_pe_file(src) in (PE_KIND_BEPINEX_IL2CPP, PE_KIND_SYNTHETIC_STUB)
                    ):
                        subdir = mod.plugin_dirs[0] if mod.plugin_dirs else Path(fname).stem
                        rel = f"BepInEx/plugins/{subdir}/{fname}"
                    else:
                        continue
                elif is_direct_mod:
                    if _is_ignored_direct_root_relpath(rel):
                        continue
                    if loose_direct_mode:
                        if "/" not in rel and is_shared_contract(fname, rules):
                            rel = f"BepInEx/plugins/{fname}"
                        else:
                            subdir = loose_subdir or Path(fname).stem
                            rel = f"BepInEx/plugins/{subdir}/{rel}"
                    elif is_shared_contract(fname, rules):
                        rel = f"BepInEx/plugins/{fname}"
                    elif fname.lower().endswith(".dll"):
                        subdir = mod.plugin_dirs[0] if mod.plugin_dirs else Path(fname).stem
                        rel = f"BepInEx/plugins/{subdir}/{rel}"

            dest = game_dir / Path(rel)
            if _is_preserved_user_config(rel) and dest.exists():
                result.preserved_configs.append(rel)
                continue

            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dest)
            deployed_files.append(rel)

            if dest.name.lower().endswith(".dll"):
                disabled_twin = dest.with_name(dest.name + ".disabled")
                if disabled_twin.is_file():
                    disabled_twin.unlink(missing_ok=True)

            rel_lower = rel.lower()
            if rel_lower.startswith("bepinex/plugins/") and rel_lower.count("/") == 2:
                if is_shared_contract(fname, rules):
                    deployed_contracts.append(fname)

    return deployed_files, sorted(set(deployed_contracts))


def _matches_ui_skin_asset(rel_posix: str) -> bool:
    if "/" in rel_posix:
        return False
    low = rel_posix.lower()
    return any(fnmatch.fnmatch(low, pat) for pat in _ZIP_UI_SKIN_PATTERNS)


def _is_companion_tool_relpath(rel_posix: str, headless_set: set[str]) -> bool:
    """Identify companion GUI tools/templates (e.g. 写卡小工具/*, 诊断.exe, 目前游戏世界书范本/*) in zip root."""
    norm = rel_posix.replace("\\", "/").lstrip("/")
    low = norm.lower()
    top = low.split("/", 1)[0]
    if top in {"bepinex", "dotnet", "licenses"}:
        return False
    if "/" not in norm:
        if low.endswith(".exe") and low not in headless_set:
            return True
        return False
    if top in {"写卡小工具", "目前游戏世界书范本", "tools"} or "工具" in top:
        return True
    if low.endswith(".exe") and Path(low).name not in headless_set:
        return True
    return False


def _deploy_from_zip(
    zip_path: Path,
    zip_root_prefix: str,
    game_dir: Path,
    tools_dir: Path,
    mod: ModInfo,
    rules: dict[str, Any],
    result: DeployResult,
) -> tuple[list[str], list[str]]:
    """Extract a zip-packaged mod: standard BepInEx/plugins/ OR flat PE-validated plugin zip (e.g. 3860456011)."""
    deployed_files: list[str] = []
    deployed_contracts: list[str] = []
    prefix_lower = (zip_root_prefix or "").lower()
    main_plugin_dir = mod.plugin_dirs[0] if mod.plugin_dirs else "BuWenFanChen"
    headless_set = {str(x).lower() for x in rules.get("headless_executables", [])}

    with zipfile.ZipFile(zip_path, "r") as zf:
        infos = zf.infolist()
        has_standard_bepinex_plugins = any(
            (not info.is_dir()) and "bepinex/plugins/" in _decode_zip_name(info).lstrip("/").lower()
            for info in infos
        )

        if not has_standard_bepinex_plugins:
            # Flat plugin zip mode (e.g. 3860456011 WorldApartTrainer-1.5.0.zip):
            # Extract ONLY PE-validated bepinex_il2cpp/synthetic_stub plugin DLLs, shared contracts,
            # and non-BepInEx .cfg files; NEVER extract loader/winhttp.dll, install.ps1, .bat, etc.
            for info in infos:
                if info.is_dir() or (info.flag_bits & 0x1):
                    continue
                name = _decode_zip_name(info).lstrip("/")
                if not name or ".." in Path(name).parts:
                    continue
                low = name.lower()
                parts = [p for p in name.split("/") if p]
                fname = parts[-1]
                fl = fname.lower()
                if _is_baseline_relpath(name) or fl == "winhttp.dll" or "loader/" in low:
                    result.stripped_bepinex_files += 1
                    continue
                if _has_bak_segment(name) or _is_ignored_direct_root_relpath(name):
                    continue
                if fl.endswith(".cfg") and fl != "bepinex.cfg":
                    cfg_rel = f"BepInEx/config/{fname}"
                    dest = game_dir / Path(cfg_rel)
                    if dest.exists():
                        result.preserved_configs.append(cfg_rel)
                        continue
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)
                    continue
                if not fl.endswith(".dll"):
                    continue
                if is_shared_contract(fname, rules):
                    dest_rel = f"BepInEx/plugins/{fname}"
                    dest = game_dir / Path(dest_rel)
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)
                    deployed_contracts.append(fname)
                    continue
                try:
                    read_len = info.file_size if info.file_size <= 2 * 1024 * 1024 else 512 * 1024
                    with zf.open(info, "r") as ef:
                        pe_raw = ef.read(read_len)
                except (OSError, RuntimeError, zipfile.BadZipFile):
                    continue
                pe_kind = classify_dll_pe_bytes(pe_raw, fname)
                if pe_kind not in (PE_KIND_BEPINEX_IL2CPP, PE_KIND_SYNTHETIC_STUB):
                    continue
                dll_stem = Path(fname).stem
                dest_rel = f"BepInEx/plugins/{dll_stem}/{fname}"
                dest = game_dir / Path(dest_rel)
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                deployed_files.append(dest_rel)
                for stale_ext in (".disabled", ".off"):
                    twin = dest.with_name(dest.name + stale_ext)
                    if twin.is_file():
                        twin.unlink(missing_ok=True)
            return deployed_files, sorted(set(deployed_contracts))

        for info in infos:
            if info.is_dir():
                continue
            name = _decode_zip_name(info).lstrip("/")
            if prefix_lower:
                if not name.lower().startswith(prefix_lower):
                    continue
                rel = name[len(zip_root_prefix) :].lstrip("/")
            else:
                rel = name

            if not rel or ".." in Path(rel).parts:
                continue

            rel_lower = rel.lower()
            if _is_baseline_relpath(rel):
                result.stripped_bepinex_files += 1
                continue
            if _is_ignored_mod_file(rel):
                continue

            # 1. Standard BepInEx tree
            if rel_lower.startswith("bepinex/"):
                dest = game_dir / Path(rel)
                if _is_preserved_user_config(rel) and dest.exists():
                    result.preserved_configs.append(rel)
                    continue

                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                deployed_files.append(rel)

                if dest.name.lower().endswith(".dll"):
                    disabled_twin = dest.with_name(dest.name + ".disabled")
                    if disabled_twin.is_file():
                        disabled_twin.unlink(missing_ok=True)

                if rel_lower.startswith("bepinex/plugins/") and rel_lower.count("/") == 2:
                    fname = Path(rel).name
                    if is_shared_contract(fname, rules):
                        deployed_contracts.append(fname)
                continue

            # 2. Root UI background textures (e.g. console-bg.png, panel_bg*.png, bar_texture.png)
            # Copy into BepInEx/plugins/<PluginDir>/config/<fname> matching BuWenFanChen's 安装.bat!
            if _matches_ui_skin_asset(rel):
                skin_rel = f"BepInEx/plugins/{main_plugin_dir}/config/{Path(rel).name}"
                dest = game_dir / Path(skin_rel)
                if dest.exists():
                    result.preserved_configs.append(skin_rel)
                    continue
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                deployed_files.append(skin_rel)
                continue

            # 3. Companion GUI tools (写卡小工具/*, 诊断.exe, 世界书范本/*)
            # v1.4.1 strict hygiene: extract ONLY into data/tools/<mod_id>/ — NEVER link/copy into game_dir (A1/)!
            if _is_companion_tool_relpath(rel, headless_set):
                tool_dest = tools_dir / Path(rel)
                tool_dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, tool_dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)

    return deployed_files, sorted(set(deployed_contracts))


def _deploy_from_payload_dir(
    source_root: Path,
    game_dir: Path,
    mod: ModInfo,
    rules: dict[str, Any],
    result: DeployResult,
) -> tuple[list[str], list[str]]:
    """Deploy a Payload/ package (e.g. 3837637669 YanLing) without executing .bat/.ps1 installers."""
    payload_dir = _find_child_ci(source_root, "Payload")
    if payload_dir is None or not payload_dir.is_dir():
        raise FileNotFoundError(f"模组目录缺少 Payload 子目录：{source_root}")

    deployed_files: list[str] = []
    deployed_contracts: list[str] = []

    for entry in sorted(payload_dir.iterdir(), key=lambda p: p.name.lower()):
        if entry.is_dir():
            low_sub = entry.name.lower()
            if low_sub == "framework":
                for _dp, _dn, fnames in os.walk(entry):
                    result.stripped_bepinex_files += len(fnames)
                continue

            if low_sub == "config":
                for dirpath, _dirnames, filenames in os.walk(entry):
                    for fname in filenames:
                        src = Path(dirpath) / fname
                        rel_cfg = src.relative_to(entry).as_posix()
                        if rel_cfg.lower() == "bepinex.cfg":
                            result.stripped_bepinex_files += 1
                            continue
                        cfg_rel = f"BepInEx/config/{rel_cfg}"
                        dest = game_dir / Path(cfg_rel)
                        if dest.exists():
                            result.preserved_configs.append(cfg_rel)
                            continue
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(src, dest)
                continue

            # Plugin directory: Payload/<SubDir>/* -> BepInEx/plugins/<SubDir>/*
            for dirpath, _dirnames, filenames in os.walk(entry):
                for fname in filenames:
                    src = Path(dirpath) / fname
                    rel_sub = src.relative_to(entry).as_posix()
                    dest_rel = f"BepInEx/plugins/{entry.name}/{rel_sub}"
                    if _is_baseline_relpath(dest_rel):
                        result.stripped_bepinex_files += 1
                        continue
                    dest = game_dir / Path(dest_rel)
                    if _is_preserved_user_config(dest_rel) and dest.exists():
                        result.preserved_configs.append(dest_rel)
                        continue
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src, dest)
                    deployed_files.append(dest_rel)
                    if dest.name.lower().endswith(".dll"):
                        for stale_ext in (".disabled", ".off"):
                            twin = dest.with_name(dest.name + stale_ext)
                            if twin.is_file():
                                twin.unlink(missing_ok=True)

        elif entry.is_file():
            el = entry.name.lower()
            if el.endswith(".zip") and _is_pure_baseline_zip_relpath(entry.name):
                result.stripped_bepinex_files += 1
                continue
            if el.endswith(".cfg") and el != "bepinex.cfg":
                cfg_rel = f"BepInEx/config/{entry.name}"
                dest = game_dir / Path(cfg_rel)
                if dest.exists():
                    result.preserved_configs.append(cfg_rel)
                    continue
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(entry, dest)
                continue
            if el.endswith(".dll") and el != "winhttp.dll" and ".bak" not in el:
                if is_shared_contract(entry.name, rules):
                    dest = game_dir / "BepInEx" / "plugins" / entry.name
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(entry, dest)
                    deployed_contracts.append(entry.name)
                elif classify_dll_pe_file(entry) in (PE_KIND_BEPINEX_IL2CPP, PE_KIND_SYNTHETIC_STUB):
                    dest_rel = f"BepInEx/plugins/{entry.stem}/{entry.name}"
                    dest = game_dir / Path(dest_rel)
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(entry, dest)
                    deployed_files.append(dest_rel)
                    for stale_ext in (".disabled", ".off"):
                        twin = dest.with_name(dest.name + stale_ext)
                        if twin.is_file():
                            twin.unlink(missing_ok=True)

    return deployed_files, sorted(set(deployed_contracts))


def _deploy_payload_from_zip(
    zip_path: Path,
    zip_root_prefix: str,
    game_dir: Path,
    mod: ModInfo,
    rules: dict[str, Any],
    result: DeployResult,
) -> tuple[list[str], list[str]]:
    """Deploy a zip-wrapped Payload/ package cleanly without running scripts."""
    deployed_files: list[str] = []
    deployed_contracts: list[str] = []
    prefix_lower = (zip_root_prefix or "").lower()

    with zipfile.ZipFile(zip_path, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                continue
            name = _decode_zip_name(info).lstrip("/")
            if prefix_lower:
                if not name.lower().startswith(prefix_lower):
                    continue
                rel = name[len(zip_root_prefix) :].lstrip("/")
            else:
                rel = name

            if not rel or ".." in Path(rel).parts:
                continue
            parts = [p for p in rel.split("/") if p]
            if len(parts) < 2 or parts[0].lower() != "payload":
                continue

            sub = parts[1]
            sub_low = sub.lower()
            if sub_low == "framework":
                result.stripped_bepinex_files += 1
                continue

            if sub_low == "config":
                if len(parts) < 3:
                    continue
                rel_cfg = "/".join(parts[2:])
                if rel_cfg.lower() == "bepinex.cfg":
                    result.stripped_bepinex_files += 1
                    continue
                cfg_rel = f"BepInEx/config/{rel_cfg}"
                dest = game_dir / Path(cfg_rel)
                if dest.exists():
                    result.preserved_configs.append(cfg_rel)
                    continue
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                continue

            if len(parts) == 2 and sub_low.endswith(".dll") and is_shared_contract(sub, rules):
                dest = game_dir / "BepInEx" / "plugins" / sub
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                deployed_contracts.append(sub)
                continue

            if len(parts) >= 3:
                rel_sub = "/".join(parts[2:])
                dest_rel = f"BepInEx/plugins/{sub}/{rel_sub}"
                if _is_baseline_relpath(dest_rel):
                    result.stripped_bepinex_files += 1
                    continue
                dest = game_dir / Path(dest_rel)
                if _is_preserved_user_config(dest_rel) and dest.exists():
                    result.preserved_configs.append(dest_rel)
                    continue
                dest.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                    shutil.copyfileobj(src_f, dst_f)
                deployed_files.append(dest_rel)
                if dest.name.lower().endswith(".dll"):
                    for stale_ext in (".disabled", ".off"):
                        twin = dest.with_name(dest.name + stale_ext)
                        if twin.is_file():
                            twin.unlink(missing_ok=True)

    return deployed_files, sorted(set(deployed_contracts))


def _undeploy_payload_mod(
    game_dir: Path,
    mod: ModInfo,
    mod_record: dict[str, Any],
    rules: dict[str, Any],
) -> bool:
    """Cleanly remove deployed plugin files for a disabled bepinex_payload mod while preserving all user configs."""
    resolved_game = game_dir.resolve()
    tracked_files = [str(f) for f in (mod_record.get("files") or []) if str(f).strip()]
    removed = False

    for rel in tracked_files:
        norm = rel.replace("\\", "/").lstrip("/")
        low = norm.lower()
        if ".." in Path(norm).parts or low.startswith("bepinex/config/") or _is_preserved_user_config(norm):
            continue
        if not low.startswith("bepinex/plugins/"):
            continue
        if low.count("/") == 2 and is_shared_contract(Path(norm).name, rules):
            continue
        target = (game_dir / Path(norm)).resolve()
        try:
            target.relative_to(resolved_game)
        except ValueError:
            continue
        if target.is_file():
            target.unlink(missing_ok=True)
            removed = True
        for stale_ext in (".disabled", ".off"):
            twin = target.with_name(target.name + stale_ext)
            if twin.is_file():
                twin.unlink(missing_ok=True)
                removed = True

    plugins_root = game_dir / "BepInEx" / "plugins"
    for pdir_name in mod.plugin_dirs:
        pdir = plugins_root / pdir_name
        if not pdir.is_dir():
            continue
        if not tracked_files:
            # Also clean untracked pre-existing payload plugin files (preserving any user config/ folders)
            for dirpath, _dirnames, filenames in os.walk(pdir, topdown=False):
                for fname in filenames:
                    cand = Path(dirpath) / fname
                    rel_cand = cand.relative_to(game_dir).as_posix()
                    if _is_preserved_user_config(rel_cand):
                        continue
                    cand.unlink(missing_ok=True)
                    removed = True
        # Prune empty directories bottom-up
        for dirpath, _dirnames, _filenames in os.walk(pdir, topdown=False):
            dp = Path(dirpath)
            try:
                if not any(dp.iterdir()):
                    dp.rmdir()
            except OSError:
                pass

    return removed


def _toggle_installed_plugin_dlls(game_dir: Path, mod: ModInfo, enable: bool, rules: dict[str, Any]) -> bool:
    plugins_dir = game_dir / "BepInEx" / "plugins"
    if not plugins_dir.is_dir():
        return False
    changed = False

    for pdir_name in mod.plugin_dirs:
        pdir = plugins_dir / pdir_name
        if not pdir.is_dir():
            continue
        for item in list(pdir.rglob("*")):
            if not item.is_file():
                continue
            lname = item.name.lower()
            if enable and (lname.endswith(".dll.disabled") or lname.endswith(".dll.off")):
                new_name = item.name[: lname.rfind(".dll") + 4]
                target = item.with_name(new_name)
                os.replace(item, target)
                changed = True
            elif (not enable) and lname.endswith(".dll"):
                target = item.with_name(item.name + ".disabled")
                os.replace(item, target)
                changed = True

    if not mod.plugin_dirs and mod.dll_files:
        for dll in mod.dll_files:
            if is_shared_contract(dll, rules):
                continue
            base_dll = dll[: dll.lower().rfind(".dll") + 4] if ".dll" in dll.lower() else dll
            active_path = plugins_dir / base_dll
            disabled_path = plugins_dir / (base_dll + ".disabled")
            if enable and disabled_path.is_file():
                os.replace(disabled_path, active_path)
                changed = True
            elif (not enable) and active_path.is_file():
                os.replace(active_path, disabled_path)
                changed = True

    return changed


def _deploy_native_ugc_and_overrides(
    paths: AppPaths,
    ugc_mods: list[ModInfo],
    state: dict[str, Any],
    manifest: dict[str, Any],
    result: DeployResult,
) -> None:
    """v1.3.0 native Unity PlayerPrefs registry sync for UGC mods.

    - Self-heal restores any legacy `mod.json.fanchen_disabled` / `spaces.fanchen_disabled` on disk
      (NEVER renames Workshop mod.json again).
    - Removes legacy `AppData/.../Mods/_fanchen_override` and `__FanChenMergedOverride` directories.
    - Syncs exact 3 verified Unity PlayerPrefs REG_BINARY keys to HKCU\\Software\\Nuverse\\WorldApart.
    """
    enabled_map = state.get("enabled_mods", {}) if isinstance(state, dict) else {}
    prev_disabled = manifest.get("disabled_ugc_mods") if isinstance(manifest.get("disabled_ugc_mods"), dict) else {}
    disabled_ugc_records: dict[str, Any] = {}

    for mod in ugc_mods:
        want_enabled = bool(enabled_map.get(mod.id, mod.enabled))
        mod_dir = Path(mod.source_path) if mod.source_path else None

        # Always self-heal any legacy v1.0-v1.2 .fanchen_disabled files on disk
        if mod_dir is not None and mod_dir.is_dir():
            _enable_ugc_pack_on_disk(mod_dir)
        mod.is_ugc_disabled_on_disk = False

        if want_enabled:
            mod.enabled = True
            mod.deployed = True
        else:
            was_active = mod.deployed or (mod.id not in prev_disabled)
            if was_active:
                result.disabled_mods.append(mod.id)
            disabled_ugc_records[mod.id] = {
                "native_mod_id": _resolve_native_mod_id(mod),
                "source_path": str(mod_dir) if mod_dir is not None else "",
                "disabled_at": _now_iso(),
            }
            mod.enabled = False
            mod.deployed = False

    manifest["disabled_ugc_mods"] = disabled_ugc_records

    # Always remove legacy synthetic override folders so in-game「化身」stays clean
    _remove_managed_ugc_override_pack(paths)

    prefs = build_native_mod_registry_prefs(ugc_mods, state)
    try:
        sync_native_mod_registry_prefs(prefs, paths=paths)
    except OSError as exc:
        result.warnings.append(f"同步游戏原版模组注册表偏好失败：{exc}")

    result.ugc_override_slots = len(prefs["overlap_winning_slots"])
    manifest["native_ugc_registry_prefs"] = prefs["values"]
    manifest["ugc_override_state"] = {
        "priority_order": prefs["priority_order"],
        "per_npc_overrides": prefs["per_npc_overrides"],
        "winning_slots": prefs["overlap_winning_slots"],
        "effective_winners": prefs["winning_slots"],
    }


def deploy_mods(
    paths: AppPaths,
    mods: list[ModInfo],
    state: dict[str, Any],
    install_bepinex_if_missing: bool = False,
) -> DeployResult:
    """Deploy enabled code mods AND native UGC state/overrides safely."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return DeployResult(
            success=False,
            message="未找到有效的游戏目录，无法执行应用。",
            errors=["游戏目录不存在"],
        )

    rules = load_rules(paths=paths)
    enabled_map = state.get("enabled_mods", {}) if isinstance(state, dict) else {}
    manifest = load_manifest(paths)

    code_mods = [
        m for m in mods if m.mod_type in CODE_MOD_TYPES
    ]
    ugc_mods = [m for m in mods if m.mod_type == "native_ugc"]

    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        ops: list[dict[str, Any]] = []
        status = get_game_status(paths)
        if status.get("interop_stale"):
            ops.append({"op": "clean_interop"})
        for mod in code_mods:
            want_enabled = bool(enabled_map.get(mod.id, mod.enabled))
            for pdir in mod.plugin_dirs:
                ops.append(
                    {
                        "op": "enable_plugin_dir" if want_enabled else "disable_plugin_dir",
                        "mod_id": mod.id,
                        "plugin_dir": pdir,
                        "source_path": mod.source_path,
                    }
                )
        for umod in ugc_mods:
            want_enabled = bool(enabled_map.get(umod.id, umod.enabled))
            if want_enabled != umod.deployed:
                ops.append(
                    {
                        "op": "enable_ugc" if want_enabled else "disable_ugc",
                        "mod_id": umod.id,
                        "source_path": umod.source_path,
                    }
                )
        write_pending_ops(paths, ops, reason="game_running")
        return DeployResult(
            success=False,
            game_running=True,
            pending_written=True,
            message="检测到游戏 WorldApart.exe 正在运行，已拒绝直接修改文件并将变更写入待执行队列 (data/pending_ops.json)。请关闭游戏后再次点击「应用变更」。",
        )

    # v1.4.1 self-heal: clean any legacy root clutter previously tracked in deploy_manifest.json
    cleanup_legacy_root_clutter_from_manifest(paths)
    manifest = load_manifest(paths)

    result = DeployResult(success=True, message="")

    current_hash = compute_game_assembly_hash(paths.game_dir)
    last_hash = manifest.get("last_game_assembly_hash")
    interop_dir = paths.game_dir / "BepInEx" / "interop"
    status = get_game_status(paths)
    if (
        interop_dir.is_dir()
        and not is_interop_already_fresh(paths.game_dir)
        and (
            (last_hash and current_hash and last_hash != current_hash)
            or status.get("interop_stale")
        )
    ):
        shutil.rmtree(interop_dir)
        result.interop_cleaned = True

    any_code_enabled = any(bool(enabled_map.get(m.id, m.enabled)) for m in code_mods)

    if install_bepinex_if_missing and any_code_enabled and not status.get("bepinex_installed"):
        base_res = ensure_bepinex_baseline(paths, mods=mods)
        if base_res.get("success"):
            result.bepinex_installed = True
            manifest = load_manifest(paths)
        else:
            result.warnings.append(str(base_res.get("message", "未能自动安装运行底座")))

    if any_code_enabled:
        _restore_doorstop_if_backed_up(paths)

    (paths.game_dir / "BepInEx" / "plugins").mkdir(parents=True, exist_ok=True)
    contract_refs: dict[str, list[str]] = {
        k: list(v) for k, v in manifest.get("contract_refs", {}).items() if isinstance(v, list)
    }
    deployed_manifest_mods: dict[str, Any] = dict(manifest.get("deployed_mods", {}))

    for mod in code_mods:
        want_enabled = bool(enabled_map.get(mod.id, mod.enabled))
        if want_enabled:
            if mod.source == "installed":
                _toggle_installed_plugin_dlls(paths.game_dir, mod, enable=True, rules=rules)
                result.deployed_mods.append(mod.id)
                deployed_manifest_mods[mod.id] = {
                    "mod_type": mod.mod_type,
                    "plugin_dirs": mod.plugin_dirs,
                    "contracts": mod.contracts,
                }
                continue

            files_copied: list[str] = []
            contracts_copied: list[str] = []
            try:
                if mod.mod_type == "bepinex_mirror":
                    mirror_src = Path(mod.source_path) / (mod.mirror_root or "A1")
                    files_copied, contracts_copied = _deploy_from_dir(
                        mirror_src, paths.game_dir, mod, rules, result
                    )
                elif mod.mod_type == "bepinex_zip" and mod.zip_path:
                    tools_dir = paths.manager_data_dir / "tools" / mod.id.replace(":", "_")
                    files_copied, contracts_copied = _deploy_from_zip(
                        Path(mod.zip_path),
                        mod.zip_root_prefix or "",
                        paths.game_dir,
                        tools_dir,
                        mod,
                        rules,
                        result,
                    )
                elif mod.mod_type == "bepinex_direct":
                    files_copied, contracts_copied = _deploy_from_dir(
                        Path(mod.source_path), paths.game_dir, mod, rules, result
                    )
                elif mod.mod_type == "bepinex_payload":
                    if mod.zip_path:
                        files_copied, contracts_copied = _deploy_payload_from_zip(
                            Path(mod.zip_path),
                            mod.zip_root_prefix or "",
                            paths.game_dir,
                            mod,
                            rules,
                            result,
                        )
                    else:
                        files_copied, contracts_copied = _deploy_from_payload_dir(
                            Path(mod.source_path), paths.game_dir, mod, rules, result
                        )
            except (OSError, zipfile.BadZipFile) as exc:
                result.errors.append(f"部署 {mod.name} 失败：{exc}")
                continue

            if mod.mod_type == "bepinex_zip" and not files_copied and not contracts_copied:
                result.warnings.append(
                    f"模组「{mod.name}」的压缩包在剥离运行底座后未发现可部署插件文件（共部署 0 个文件），请检查模组目录结构。"
                )

            for contract in contracts_copied:
                refs = contract_refs.setdefault(contract, [])
                if mod.id not in refs:
                    refs.append(mod.id)
                if contract not in result.protected_contracts:
                    result.protected_contracts.append(contract)

            deployed_manifest_mods[mod.id] = {
                "mod_type": mod.mod_type,
                "plugin_dirs": mod.plugin_dirs,
                "files": files_copied,
                "contracts": contracts_copied,
                "source_fingerprint": compute_mod_source_fingerprint(mod),
            }
            result.deployed_mods.append(mod.id)
        else:
            was_tracked = mod.id in deployed_manifest_mods or mod.deployed
            if mod.mod_type == "bepinex_payload":
                toggled = _undeploy_payload_mod(
                    paths.game_dir,
                    mod,
                    deployed_manifest_mods.get(mod.id, {}),
                    rules=rules,
                )
            else:
                toggled = _toggle_installed_plugin_dlls(paths.game_dir, mod, enable=False, rules=rules)
            if was_tracked or toggled:
                result.disabled_mods.append(mod.id)
                mod_record = deployed_manifest_mods.pop(mod.id, {})
                for contract in mod_record.get("contracts", []):
                    refs = contract_refs.get(contract, [])
                    if mod.id in refs:
                        refs.remove(mod.id)
                    if refs:
                        contract_refs[contract] = refs
                        if contract not in result.protected_contracts:
                            result.protected_contracts.append(contract)
                    else:
                        contract_refs.pop(contract, None)

    # Apply real Native UGC toggles & synthesize _fanchen_override
    _deploy_native_ugc_and_overrides(paths, ugc_mods, state, manifest, result)

    # Record cross-platform source_fingerprints for active native_ugc mods (used by Preloader hot-sync)
    ugc_fingerprints: dict[str, str] = {}
    for umod in ugc_mods:
        if umod.enabled:
            fp = compute_mod_source_fingerprint(umod)
            if fp:
                ugc_fingerprints[umod.id] = fp
    manifest["ugc_source_fingerprints"] = ugc_fingerprints

    # Deploy or remove Milestone 2 In-Game Title-Screen Bridge & sync bridge/catalog JSON
    want_ingame_ui = bool(state.get("enable_ingame_ui", True))
    bridge_installed = _sync_ingame_bridge_binaries(paths, enable_ingame_ui=want_ingame_ui)
    result.ingame_bridge_deployed = bool(want_ingame_ui and bridge_installed)
    manifest["ingame_bridge_state"] = {
        "enabled": want_ingame_ui,
        "installed": bridge_installed,
    }

    manifest["deployed_mods"] = deployed_manifest_mods
    manifest["contract_refs"] = contract_refs
    manifest["last_game_assembly_hash"] = current_hash
    ga_fp = compute_game_assembly_fingerprint(paths.game_dir)
    if ga_fp:
        manifest["last_game_assembly_fingerprint"] = ga_fp
    manifest["last_deployed_at"] = _now_iso()
    save_manifest(paths, manifest)

    for pending_candidate in (
        paths.manager_data_dir / "pending_ops.json",
        paths.game_dir / "BepInEx" / "config" / "FanChenModManager.pending_ops.json",
    ):
        if pending_candidate.is_file():
            pending_candidate.unlink(missing_ok=True)

    # Write FanChenModManager.bridge.json & export fresh ingame_catalog.json
    # Strictly avoid rewriting game_dir bridge/catalog files when enable_ingame_ui is False!
    try:
        if want_ingame_ui:
            write_bridge_config(paths)
        fresh_mods = scan_all_mods(paths, state=state, rules=rules)
        export_ingame_catalog(
            paths,
            mods=fresh_mods,
            state=state,
            rules=rules,
            sync_to_game_dir=want_ingame_ui,
        )
    except OSError:
        pass

    result.disabled_mods = list(dict.fromkeys(result.disabled_mods))
    result.preserved_configs = sorted(set(result.preserved_configs))
    result.protected_contracts = sorted(set(result.protected_contracts))
    result.success = len(result.errors) == 0

    parts = [f"应用完成：已启用 {len(result.deployed_mods)} 个功能扩展"]
    if result.disabled_mods:
        parts.append(f"已停用 {len(result.disabled_mods)} 个模组")
    if result.ugc_override_slots:
        parts.append(f"已同步 {result.ugc_override_slots} 个重叠角色的原版生效配置")
    if result.stripped_bepinex_files:
        parts.append(f"已剥离 {result.stripped_bepinex_files} 个重复底座文件")
    if result.preserved_configs:
        parts.append(f"已保留 {len(result.preserved_configs)} 份用户配置")
    if result.interop_cleaned:
        parts.append("已清理过期运行缓存")
    result.message = "，".join(parts) + "。"
    return result


# ---------------------------------------------------------------------------
# Local .zip Mod Import & Removal
# ---------------------------------------------------------------------------

def _sanitize_local_mod_slug(filename: str) -> str:
    stem = Path(filename or "imported_mod.zip").stem
    cleaned = _SAFE_SLUG_CLEAN_RE.sub("_", stem).strip(" ._")
    if not cleaned or cleaned in {".", ".."}:
        cleaned = "imported_mod"
    return cleaned[:80]


def import_local_mod_zip(paths: AppPaths, filename: str, raw_bytes: bytes) -> dict[str, Any]:
    """Safely inspect & extract a user-dropped .zip mod into data/local_mods/<slug> (Zip-Slip protected)."""
    if not raw_bytes:
        raise ValueError("上传的压缩包内容为空。")

    try:
        zf = zipfile.ZipFile(io.BytesIO(raw_bytes), "r")
    except zipfile.BadZipFile as exc:
        raise ValueError(f"无效的 .zip 压缩包: {exc}") from exc

    with zf:
        infos = zf.infolist()
        file_entries: list[tuple[zipfile.ZipInfo, str]] = []
        for info in infos:
            decoded = _decode_zip_name(info)
            # Strict Zip-Slip guard: forbid absolute paths, drive letters, or '..' traversal
            if (
                decoded.startswith("/")
                or decoded.startswith("\\")
                or ":" in decoded.split("/")[0]
                or ".." in Path(decoded).parts
            ):
                raise ValueError(f"压缩包包含非法越界路径 (Zip-Slip 拦截): {decoded}")
            norm = decoded.lstrip("/")
            if not info.is_dir() and norm:
                file_entries.append((info, norm))

        if not file_entries:
            raise ValueError("压缩包内没有任何文件。")

        # Unwrap single outer wrapper directory unless it is itself BepInEx / spaces / A1
        top_segments = {norm.split("/", 1)[0] for _, norm in file_entries if "/" in norm}
        has_root_files = any("/" not in norm for _, norm in file_entries)
        strip_prefix = ""
        if not has_root_files and len(top_segments) == 1:
            only_top = next(iter(top_segments))
            if only_top.lower() not in {"bepinex", "spaces", "a1", "dotnet", "payload"}:
                strip_prefix = only_top + "/"

        local_root = (paths.manager_data_dir / "local_mods").resolve()
        local_root.mkdir(parents=True, exist_ok=True)
        slug = _sanitize_local_mod_slug(filename)
        target_dir = (local_root / slug).resolve()
        try:
            target_dir.relative_to(local_root)
        except ValueError as exc:
            raise ValueError("非法的本地模组目录名称。") from exc

        if target_dir.exists():
            shutil.rmtree(target_dir)
        target_dir.mkdir(parents=True, exist_ok=True)

        for info, norm in file_entries:
            rel = norm[len(strip_prefix) :] if (strip_prefix and norm.startswith(strip_prefix)) else norm
            if not rel or ".." in Path(rel).parts:
                raise ValueError(f"非法解压目标路径: {norm}")
            dest = (target_dir / Path(rel)).resolve()
            try:
                dest.relative_to(target_dir)
            except ValueError as exc:
                raise ValueError(f"解压路径越界拦截: {norm}") from exc
            dest.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                shutil.copyfileobj(src_f, dst_f)

    mod_id = f"local:{slug}"
    state = load_state(paths)
    state.setdefault("enabled_mods", {})[mod_id] = True
    save_state(paths, state)

    mods = scan_all_mods(paths, state=state)
    imported = next((m for m in mods if m.id == mod_id), None)
    return {
        "ok": True,
        "success": True,
        "mod_id": mod_id,
        "mod": imported.to_dict() if imported else None,
        "message": f"已导入本地模组「{imported.name if imported else slug}」。",
    }


def delete_local_mod(paths: AppPaths, mod_id: str) -> dict[str, Any]:
    """Delete a manually imported local mod from data/local_mods/ (refuses deleting Workshop mods)."""
    clean_id = str(mod_id or "").strip()
    if not clean_id.startswith("local:"):
        raise ValueError("仅允许移除手动导入的本地模组（创意工坊模组请在 Steam 中取消订阅）。")

    slug = clean_id[len("local:") :].strip()
    if not slug or ".." in slug or "/" in slug or "\\" in slug:
        raise ValueError(f"无效的本地模组标识: {clean_id}")

    local_root = (paths.manager_data_dir / "local_mods").resolve()
    target_dir = (local_root / slug).resolve()
    try:
        target_dir.relative_to(local_root)
    except ValueError as exc:
        raise ValueError("非法的本地模组路径。") from exc

    if not target_dir.is_dir():
        raise KeyError(f"未找到本地模组目录: {clean_id}")

    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        raise ValueError("检测到游戏正在运行，请先关闭游戏再移除模组。")

    # Disable/undeploy plugin DLLs if this local mod was previously deployed
    state = load_state(paths)
    mods = scan_all_mods(paths, state=state)
    mod_obj = next((m for m in mods if m.id == clean_id), None)
    if mod_obj is not None and paths.game_dir is not None and paths.game_dir.is_dir():
        rules = load_rules(paths=paths)
        for pdir_name in mod_obj.plugin_dirs:
            pdir = paths.game_dir / "BepInEx" / "plugins" / pdir_name
            if pdir.is_dir():
                shutil.rmtree(pdir)
        _toggle_installed_plugin_dlls(paths.game_dir, mod_obj, enable=False, rules=rules)

    shutil.rmtree(target_dir)
    tools_dir = paths.manager_data_dir / "tools" / clean_id.replace(":", "_")
    if tools_dir.is_dir():
        shutil.rmtree(tools_dir)

    state.get("enabled_mods", {}).pop(clean_id, None)
    if clean_id in state.get("ugc_priority", []):
        state["ugc_priority"] = [x for x in state["ugc_priority"] if x != clean_id]
    if isinstance(state.get("ugc_winners"), dict):
        state["ugc_winners"] = {k: v for k, v in state["ugc_winners"].items() if v != clean_id}
    save_state(paths, state)

    manifest = load_manifest(paths)
    manifest.get("deployed_mods", {}).pop(clean_id, None)
    manifest.get("disabled_ugc_mods", {}).pop(clean_id, None)
    save_manifest(paths, manifest)

    return {
        "ok": True,
        "success": True,
        "deleted": clean_id,
        "message": f"已移除本地模组「{mod_obj.name if mod_obj else slug}」。",
    }


# ---------------------------------------------------------------------------
# RimSort-Style 1-Click Conflict Auto-Fix Executor
# ---------------------------------------------------------------------------

def apply_conflict_fix(
    paths: AppPaths,
    conflict_id: str,
    fix_id: str = "",
    params: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Execute a structured 1-click conflict remediation action atomically."""
    from .config_editor import update_config_values
    from .conflicts import analyze_conflicts

    state = load_state(paths)
    rules = load_rules(paths=paths)
    mods = scan_all_mods(paths, state=state, rules=rules)
    conflicts = analyze_conflicts(mods, paths, rules=rules)

    chosen_fix: Optional[dict[str, Any]] = None
    matched_by_fix_id = False
    target_conflict = next((c for c in conflicts if c.id == conflict_id), None)
    if target_conflict is not None:
        all_fixes = list(target_conflict.auto_fixes or [])
        if target_conflict.auto_fix and target_conflict.auto_fix not in all_fixes:
            all_fixes.insert(0, target_conflict.auto_fix)
        if fix_id:
            chosen_fix = next((f for f in all_fixes if f.get("fix_id") == fix_id), None)
            if chosen_fix is not None:
                matched_by_fix_id = True
        if chosen_fix is None and all_fixes:
            chosen_fix = all_fixes[0]

    if chosen_fix is None and isinstance(params, dict) and params.get("kind"):
        chosen_fix = {"fix_id": fix_id or conflict_id, "kind": params["kind"], "params": params}

    if chosen_fix is None:
        raise KeyError(f"未找到冲突项 `{conflict_id}` 对应的自动修复动作 `{fix_id}`。")

    kind = str(chosen_fix.get("kind") or "")
    fix_params: dict[str, Any] = dict(chosen_fix.get("params") or {})
    if isinstance(params, dict) and not matched_by_fix_id:
        fix_params.update(params)

    if kind == "set_cfg_value":
        cfg_file = str(fix_params.get("file") or "")
        section = str(fix_params.get("section") or "General")
        key = str(fix_params.get("key") or "")
        value = fix_params.get("value", "false")
        update_config_values(paths, cfg_file, [{"section": section, "key": key, "value": value}])
        msg = (
            "已禁用启动黑框（已将 BepInEx.cfg 中 [Logging.Console] Enabled 设为 false，下次启动游戏生效，不会退出当前游戏）。"
            if chosen_fix.get("fix_id") == "disable_bepinex_console"
            else f"已将 {cfg_file} 中 [{section}] {key} 更新为 {value}。"
        )
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": msg,
        }

    if kind == "enable_mod":
        to_enable = [str(x) for x in fix_params.get("enable_mod_ids", []) if str(x).strip()]
        if not to_enable and fix_params.get("mod_id"):
            to_enable = [str(fix_params["mod_id"])]
        for mid in to_enable:
            state.setdefault("enabled_mods", {})[mid] = True
            mod_obj = next((m for m in mods if m.id == mid), None)
            with _scoped_game_dir(paths.game_dir):
                running = is_game_running()
            if mod_obj is not None and paths.game_dir is not None and not running:
                _toggle_installed_plugin_dlls(paths.game_dir, mod_obj, enable=True, rules=rules)
        save_state(paths, state)
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "enabled_mod_ids": to_enable,
            "message": f"已启用前置模组（{', '.join(to_enable)}），请点击「应用变更」使其生效。",
        }

    if kind == "subscribe_workshop":
        wid = str(fix_params.get("workshop_id") or "").strip()
        if not wid.isdigit():
            raise ValueError(f"无效的 Steam 创意工坊 ID: {wid}")
        ws_url = f"https://steamcommunity.com/sharedfiles/filedetails/?id={wid}"
        steam_url = f"steam://url/CommunityFilePage/{wid}"
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "workshop_id": wid,
            "url": ws_url,
            "steam_url": steam_url,
            "message": f"请在 Steam 创意工坊订阅前置模组（ID: {wid}）。",
        }

    if kind == "disable_mod":
        to_disable = [str(x) for x in fix_params.get("disable_mod_ids", []) if str(x).strip()]
        if not to_disable and fix_params.get("mod_id"):
            to_disable = [str(fix_params["mod_id"])]
        for mid in to_disable:
            state.setdefault("enabled_mods", {})[mid] = False
            mod_obj = next((m for m in mods if m.id == mid), None)
            with _scoped_game_dir(paths.game_dir):
                running = is_game_running()
            if mod_obj is not None and paths.game_dir is not None and not running:
                _toggle_installed_plugin_dlls(paths.game_dir, mod_obj, enable=False, rules=rules)
        if fix_params.get("keep_mod_id"):
            state.setdefault("enabled_mods", {})[str(fix_params["keep_mod_id"])] = True
        save_state(paths, state)
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": f"已停用冲突模组（{', '.join(to_disable)}）。",
        }

    if kind == "quarantine_stray_dll":
        with _scoped_game_dir(paths.game_dir):
            running = is_game_running()
        if running:
            raise ValueError("检测到游戏正在运行，请先关闭游戏再移动插件文件。")
        if paths.game_dir is None:
            raise ValueError("未找到游戏目录。")
        fname = str(fix_params.get("filename") or "")
        if not fname or Path(fname).name != fname or is_shared_contract(fname, rules):
            raise ValueError(f"无法移动该文件: {fname}")
        plugins_root = (paths.game_dir / "BepInEx" / "plugins").resolve()
        src_dll = (plugins_root / fname).resolve()
        if not src_dll.is_file() or src_dll.parent != plugins_root:
            raise FileNotFoundError(f"未找到散落文件: {fname}")
        subdir_name = str(fix_params.get("target_subdir") or src_dll.stem).strip()
        dest_dir = (plugins_root / subdir_name).resolve()
        dest_dir.relative_to(plugins_root)
        dest_dir.mkdir(parents=True, exist_ok=True)
        os.replace(src_dll, dest_dir / fname)
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": f"已将 {fname} 规整至独立子目录 BepInEx/plugins/{subdir_name}/。",
        }

    if kind == "clean_interop":
        res = clean_interop(paths)
        return {
            "ok": bool(res.get("success")),
            "success": bool(res.get("success")),
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": str(res.get("message", "已清理过期缓存。")),
        }

    if kind == "deploy_baseline":
        dres = deploy_mods(paths, mods, state, install_bepinex_if_missing=True)
        return {
            "ok": dres.success,
            "success": dres.success,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": dres.message,
        }

    if kind == "sync_ai_gateway":
        if paths.appdata_dir is None:
            raise ValueError("未找到游戏 AppData 配置目录。")
        settings_path = paths.appdata_dir / "settings.json"
        data: dict[str, Any] = {}
        if settings_path.is_file():
            data = json.loads(settings_path.read_text(encoding="utf-8-sig"))
        new_url = str(fix_params.get("trimmed_url") or "http://127.0.0.1:18765/v1").strip()
        ainpc = data.get("ainpc")
        if isinstance(ainpc, dict):
            if isinstance(ainpc.get("custom"), dict) and "url" in ainpc["custom"]:
                ainpc["custom"]["url"] = new_url
            else:
                ainpc["url"] = new_url
        elif "url" in data:
            data["url"] = new_url
        else:
            data["ainpc"] = {"mode": 1, "url": new_url}
        _atomic_write_json(settings_path, data)
        return {
            "ok": True,
            "success": True,
            "kind": kind,
            "fix_id": chosen_fix.get("fix_id"),
            "message": f"已修正 settings.json 接口地址为 {new_url}。",
        }

    return {
        "ok": True,
        "success": True,
        "kind": kind,
        "fix_id": chosen_fix.get("fix_id"),
        "params": fix_params,
        "message": "请在界面中完成后续配置调整。",
    }


# ---------------------------------------------------------------------------
# Headless --apply-pending Transaction Executor (Milestone 2 RestartHelper)
# ---------------------------------------------------------------------------

@contextmanager
def _acquire_deploy_lock(paths: AppPaths, timeout_sec: float = 10.0) -> Iterator[Path]:
    """Acquire exclusive file lock data/deploy.lock for safe cross-process state sync."""
    paths.manager_data_dir.mkdir(parents=True, exist_ok=True)
    lock_path = paths.manager_data_dir / "deploy.lock"
    deadline = time.monotonic() + max(0.5, timeout_sec)
    acquired_fd: Optional[int] = None

    while True:
        try:
            acquired_fd = os.open(str(lock_path), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            payload = f"{os.getpid()}:{time.time()}\n".encode("utf-8")
            os.write(acquired_fd, payload)
            os.close(acquired_fd)
            acquired_fd = -1
            break
        except FileExistsError:
            # Break stale locks older than 120 seconds
            try:
                if time.time() - lock_path.stat().st_mtime > 120.0:
                    lock_path.unlink(missing_ok=True)
                    continue
            except OSError:
                pass
            if time.monotonic() >= deadline:
                raise TimeoutError("等待部署文件锁 (data/deploy.lock) 超时。")
            time.sleep(0.1)

    try:
        yield lock_path
    finally:
        if acquired_fd is not None and acquired_fd >= 0:
            try:
                os.close(acquired_fd)
            except OSError:
                pass
        lock_path.unlink(missing_ok=True)


def _select_pending_ops_payload(paths: AppPaths) -> tuple[list[dict[str, Any]], list[Path]]:
    """Read pending operations from data/pending_ops.json and/or game_dir mirror."""
    candidates: list[Path] = [paths.manager_data_dir / "pending_ops.json"]
    if paths.game_dir is not None:
        candidates.append(paths.game_dir / "BepInEx" / "config" / "FanChenModManager.pending_ops.json")
        candidates.append(paths.game_dir / "BepInEx" / "config" / "ModManager.pending.json")

    existing_files: list[Path] = []
    parsed_payloads: list[tuple[str, float, list[dict[str, Any]]]] = []

    for p in candidates:
        if not p.is_file():
            continue
        existing_files.append(p)
        try:
            data = json.loads(p.read_text(encoding="utf-8-sig"))
            if isinstance(data, dict) and isinstance(data.get("operations"), list):
                ops = [op for op in data["operations"] if isinstance(op, dict)]
                created_at = str(data.get("created_at") or "")
                mtime = p.stat().st_mtime
                parsed_payloads.append((created_at, mtime, ops))
        except (OSError, json.JSONDecodeError):
            continue

    if not parsed_payloads:
        return [], existing_files

    # Prefer the newest payload (by created_at ISO timestamp, then mtime) with non-empty operations
    non_empty = [item for item in parsed_payloads if item[2]]
    pool = non_empty if non_empty else parsed_payloads
    pool.sort(key=lambda t: (t[0], t[1]), reverse=True)
    return pool[0][2], existing_files


def apply_pending_operations(paths: AppPaths) -> dict[str, Any]:
    """Consume pending_ops.json headlessly (used by `python app.py --apply-pending` & RestartHelper)."""
    from .config_editor import update_config_values

    # Poll briefly in case WorldApart.exe in paths.game_dir just initiated shutdown
    with _scoped_game_dir(paths.game_dir):
        for _ in range(12):
            if not is_game_running():
                break
            time.sleep(0.25)
        still_running = is_game_running()

    if still_running:
        return {
            "ok": False,
            "success": False,
            "game_running": True,
            "applied_count": 0,
            "deploy_result": None,
            "message": "检测到 WorldApart.exe 仍在运行，无法执行待应用的模组变更队列。",
        }

    with _acquire_deploy_lock(paths, timeout_sec=10.0):
        cleanup_legacy_root_clutter_from_manifest(paths)
        operations, pending_files = _select_pending_ops_payload(paths)
        rules = load_rules(paths=paths)
        state = load_state(paths)

        if not operations:
            for pf in pending_files:
                pf.unlink(missing_ok=True)
            mods = scan_all_mods(paths, state=state, rules=rules)
            export_ingame_catalog(
                paths,
                mods=mods,
                state=state,
                rules=rules,
                sync_to_game_dir=bool(state.get("enable_ingame_ui", True)),
            )
            return {
                "ok": True,
                "success": True,
                "applied_count": 0,
                "deploy_result": None,
                "message": "当前没有待执行的模组变更队列。",
            }

        applied_count = 0
        warnings: list[str] = []

        for op_item in operations:
            op_code = str(op_item.get("op") or "").strip().lower()
            if not op_code:
                continue

            try:
                if op_code == "apply_profile":
                    prof_name = str(op_item.get("profile_name") or op_item.get("name") or "").strip()
                    if prof_name:
                        save_state(paths, state)
                        state = apply_profile(paths, prof_name)
                        applied_count += 1

                elif op_code == "set_mod_enabled":
                    mid = str(op_item.get("mod_id") or "").strip()
                    if mid:
                        state.setdefault("enabled_mods", {})[mid] = bool(op_item.get("enabled", False))
                        applied_count += 1

                elif op_code in ("enable_plugin_dir", "enable_ugc"):
                    mid = str(op_item.get("mod_id") or "").strip()
                    if mid:
                        state.setdefault("enabled_mods", {})[mid] = True
                        applied_count += 1

                elif op_code in ("disable_plugin_dir", "disable_ugc"):
                    mid = str(op_item.get("mod_id") or "").strip()
                    if mid:
                        state.setdefault("enabled_mods", {})[mid] = False
                        applied_count += 1

                elif op_code == "set_ugc_winner":
                    target_key = str(op_item.get("target_key") or "").strip()
                    winner_id = op_item.get("winner_mod_id")
                    if target_key:
                        save_state(paths, state)
                        set_ugc_winner(paths, target_key, str(winner_id) if winner_id else None)
                        state = load_state(paths)
                        applied_count += 1

                elif op_code == "set_ugc_priority":
                    p_order = op_item.get("priority_order")
                    if isinstance(p_order, list):
                        save_state(paths, state)
                        set_ugc_priority(paths, [str(x) for x in p_order])
                        state = load_state(paths)
                        applied_count += 1

                elif op_code == "set_cfg_value":
                    cfg_file = str(op_item.get("file") or "").strip()
                    sec = str(op_item.get("section") or "General").strip()
                    key = str(op_item.get("key") or "").strip()
                    val = op_item.get("value", "")
                    if cfg_file and key:
                        update_config_values(paths, cfg_file, [{"section": sec, "key": key, "value": val}])
                        applied_count += 1

                elif op_code == "clean_interop":
                    clean_interop(paths)
                    applied_count += 1

                elif op_code == "set_ingame_ui":
                    state["enable_ingame_ui"] = bool(op_item.get("enabled", True))
                    state["ingame_ui_configured"] = True
                    applied_count += 1
            except Exception as exc:
                warnings.append(f"执行队列操作 {op_code} 异常: {exc}")

        save_state(paths, state)
        mods = scan_all_mods(paths, state=state, rules=rules)
        dres = deploy_mods(paths, mods, state, install_bepinex_if_missing=True)
        if warnings:
            dres.warnings.extend(warnings)

        if dres.success:
            for pf in pending_files:
                pf.unlink(missing_ok=True)

        fresh_mods = scan_all_mods(paths, state=state, rules=rules)
        export_ingame_catalog(
            paths,
            mods=fresh_mods,
            state=state,
            rules=rules,
            sync_to_game_dir=bool(state.get("enable_ingame_ui", True)),
        )

        return {
            "ok": bool(dres.success),
            "success": bool(dres.success),
            "applied_count": applied_count,
            "deploy_result": dres.to_dict(),
            "warnings": warnings,
            "message": f"已执行 {applied_count} 项待应用变更。{dres.message}",
        }


# ---------------------------------------------------------------------------
# BepInEx LogOutput.log Diagnostic Reader
# ---------------------------------------------------------------------------

def read_bepinex_log(paths: AppPaths, max_lines: int = 300) -> dict[str, Any]:
    log_path = (paths.game_dir / "BepInEx" / "LogOutput.log") if paths.game_dir is not None else None
    if log_path is None or not log_path.is_file():
        return {
            "exists": False,
            "path": str(log_path) if log_path else None,
            "total_lines": 0,
            "bepinex_header": None,
            "loaded_plugins": [],
            "errors": [],
            "warnings": [],
            "tail_lines": [],
        }

    try:
        lines = log_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
    except OSError as exc:
        return {
            "exists": False,
            "path": str(log_path),
            "total_lines": 0,
            "bepinex_header": None,
            "loaded_plugins": [],
            "errors": [f"无法读取日志：{exc}"],
            "warnings": [],
            "tail_lines": [],
        }

    bepinex_header: Optional[str] = None
    loaded_plugins: list[dict[str, str]] = []
    errors: list[str] = []
    warnings: list[str] = []

    plugin_re = re.compile(r"Loading\s+\[(.+?)\s+([^\s\]]+)\]")

    for line in lines:
        if bepinex_header is None and "BepInEx " in line and "[Message" in line:
            bepinex_header = line.strip()

        m = plugin_re.search(line)
        if m:
            loaded_plugins.append({"name": m.group(1).strip(), "version": m.group(2).strip()})

        low = line.lower()
        if "[error" in low or "[fatal" in low or "exception" in low or "accessviolation" in low:
            errors.append(line)
        elif "[warning" in low:
            warnings.append(line)

    limit = max(1, int(max_lines))
    return {
        "exists": True,
        "path": str(log_path),
        "total_lines": len(lines),
        "bepinex_header": bepinex_header,
        "loaded_plugins": loaded_plugins,
        "errors": errors[-100:],
        "warnings": warnings[-50:],
        "tail_lines": lines[-limit:],
    }
