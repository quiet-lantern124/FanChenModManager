"""Steam, game directory, Workshop, AppData, and BepInEx status detection."""

from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Optional

GAME_APP_ID = "4209920"
GAME_EXE_NAME = "WorldApart.exe"
PROJECT_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_DATA_DIR = PROJECT_ROOT / "data"
DEFAULT_RULES_PATH = PROJECT_ROOT / "rules" / "rules.json"
PREBUILT_DIR = Path(__file__).resolve().parent / "prebuilt"
PREBUILT_BASELINE_DIR = PREBUILT_DIR / "bepinex_baseline"
PREBUILT_PATCHER_REL = Path("patchers") / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
PREBUILT_INGAME_REL = Path("plugins") / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
PREBUILT_HELPER_DIR_REL = Path("helper")


def check_ingame_prebuilt_ready(prebuilt_dir: Optional[Path] = None) -> bool:
    """Return True when compiled M2 Patcher, InGame plugin, and RestartHelper exist in prebuilt/."""
    base = prebuilt_dir if prebuilt_dir is not None else PREBUILT_DIR
    patcher = base / PREBUILT_PATCHER_REL
    ingame = base / PREBUILT_INGAME_REL
    helper_dir = base / PREBUILT_HELPER_DIR_REL
    helper_ok = (
        helper_dir.is_dir()
        and (
            ((helper_dir / "FanChenRestartHelper.dll").is_file() and (helper_dir / "FanChenRestartHelper.dll").stat().st_size > 0)
            or ((helper_dir / "FanChenRestartHelper.exe").is_file() and (helper_dir / "FanChenRestartHelper.exe").stat().st_size > 0)
        )
    )
    return (
        patcher.is_file()
        and patcher.stat().st_size > 0
        and ingame.is_file()
        and ingame.stat().st_size > 0
        and helper_ok
    )


def _sha256_bytes_safe(path: Path) -> Optional[bytes]:
    try:
        return hashlib.sha256(path.read_bytes()).digest()
    except OSError:
        return None


def check_ingame_bridge_outdated(
    game_dir: Optional[Path],
    prebuilt_dir: Optional[Path] = None,
) -> bool:
    """Return True when prebuilt bridge binaries exist AND differ in size/SHA256 from installed game_dir copies."""
    if game_dir is None or not game_dir.is_dir():
        return False
    base = prebuilt_dir if prebuilt_dir is not None else PREBUILT_DIR
    if not check_ingame_prebuilt_ready(base):
        return False

    pairs = [
        (
            base / PREBUILT_INGAME_REL,
            game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll",
        ),
        (
            base / PREBUILT_PATCHER_REL,
            game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll",
        ),
        (
            base / PREBUILT_HELPER_DIR_REL / "FanChenRestartHelper.dll",
            game_dir / "BepInEx" / "cache" / "FanChenRestartHelper" / "FanChenRestartHelper.dll",
        ),
        (
            base / PREBUILT_HELPER_DIR_REL / "FanChenRestartHelper.exe",
            game_dir / "BepInEx" / "cache" / "FanChenRestartHelper" / "FanChenRestartHelper.exe",
        ),
    ]

    active_pairs = [(src, dst) for src, dst in pairs if src.is_file()]
    if not active_pairs:
        return False

    # Only report "outdated" when at least one bridge binary is already installed in game_dir
    if not any(dst.is_file() for _, dst in active_pairs):
        return False

    for src, dst in active_pairs:
        if not dst.is_file():
            return True
        try:
            if src.stat().st_size != dst.stat().st_size:
                return True
        except OSError:
            return True
        src_digest = _sha256_bytes_safe(src)
        dst_digest = _sha256_bytes_safe(dst)
        if src_digest is None or dst_digest is None or src_digest != dst_digest:
            return True

    return False


def _read_ingame_ui_enabled(manager_data_dir: Optional[Path]) -> bool:
    if manager_data_dir is None:
        return True
    state_path = manager_data_dir / "manager_state.json"
    if not state_path.is_file():
        return True
    try:
        data = json.loads(state_path.read_text(encoding="utf-8"))
        if isinstance(data, dict) and "enable_ingame_ui" in data:
            return bool(data["enable_ingame_ui"])
    except (OSError, json.JSONDecodeError):
        pass
    return True


def _coerce_optional_path(value: Any) -> Optional[Path]:
    if value is None:
        return None
    if isinstance(value, Path):
        return value
    s = str(value).strip()
    if not s:
        return None
    return Path(s)


@dataclass
class AppPaths:
    """Resolved filesystem paths used by FanChenModManager."""

    steam_root: Optional[Path] = None
    game_dir: Optional[Path] = None
    workshop_dir: Optional[Path] = None
    appdata_dir: Optional[Path] = None
    manager_data_dir: Path = field(default_factory=lambda: DEFAULT_DATA_DIR)

    def __post_init__(self) -> None:
        self.steam_root = _coerce_optional_path(self.steam_root)
        self.game_dir = _coerce_optional_path(self.game_dir)
        self.workshop_dir = _coerce_optional_path(self.workshop_dir)
        self.appdata_dir = _coerce_optional_path(self.appdata_dir)
        coerced_data = _coerce_optional_path(self.manager_data_dir)
        self.manager_data_dir = coerced_data if coerced_data is not None else DEFAULT_DATA_DIR

    def to_dict(self) -> dict[str, Optional[str]]:
        return {
            "steam_root": str(self.steam_root) if self.steam_root else None,
            "game_dir": str(self.game_dir) if self.game_dir else None,
            "workshop_dir": str(self.workshop_dir) if self.workshop_dir else None,
            "appdata_dir": str(self.appdata_dir) if self.appdata_dir else None,
            "manager_data_dir": str(self.manager_data_dir),
        }


def _config_file_path(manager_data_dir: Optional[Path] = None) -> Path:
    base = _coerce_optional_path(manager_data_dir) or DEFAULT_DATA_DIR
    return base / "config.json"


def load_path_overrides(manager_data_dir: Optional[Path] = None) -> dict[str, Any]:
    """Load saved manual path overrides from data/config.json."""
    cfg_path = _config_file_path(manager_data_dir)
    if not cfg_path.is_file():
        return {}
    try:
        data = json.loads(cfg_path.read_text(encoding="utf-8"))
        if isinstance(data, dict):
            if isinstance(data.get("paths"), dict):
                return dict(data["paths"])
            keys = ("steam_root", "game_dir", "workshop_dir", "appdata_dir", "manager_data_dir")
            return {k: data[k] for k in keys if k in data and data[k]}
    except (OSError, json.JSONDecodeError):
        pass
    return {}


def save_path_overrides(
    overrides: dict[str, Any],
    manager_data_dir: Optional[Path] = None,
) -> dict[str, Any]:
    """Persist manual path overrides into data/config.json without clobbering other keys."""
    cfg_path = _config_file_path(manager_data_dir)
    cfg_path.parent.mkdir(parents=True, exist_ok=True)
    existing: dict[str, Any] = {}
    if cfg_path.is_file():
        try:
            loaded = json.loads(cfg_path.read_text(encoding="utf-8"))
            if isinstance(loaded, dict):
                existing = loaded
        except (OSError, json.JSONDecodeError):
            existing = {}

    allowed = ("steam_root", "game_dir", "workshop_dir", "appdata_dir")
    clean_paths: dict[str, Optional[str]] = dict(existing.get("paths", {})) if isinstance(existing.get("paths"), dict) else {}
    for key in allowed:
        if key in overrides:
            val = overrides[key]
            if val is None or str(val).strip() == "":
                clean_paths.pop(key, None)
            else:
                clean_paths[key] = str(val).strip()

    existing["paths"] = clean_paths
    tmp_path = cfg_path.with_suffix(".json.tmp")
    tmp_path.write_text(json.dumps(existing, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp_path, cfg_path)
    return clean_paths


def _detect_steam_root_from_registry() -> Optional[Path]:
    """Locate Steam installation directory from Windows Registry with safe fallbacks."""
    try:
        import winreg  # type: ignore

        queries = [
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamExe"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
        ]
        for root, subkey, value_name in queries:
            try:
                with winreg.OpenKey(root, subkey) as key:
                    raw, _ = winreg.QueryValueEx(key, value_name)
                    if raw:
                        p = Path(str(raw).replace("/", "\\"))
                        if value_name == "SteamExe":
                            p = p.parent
                        if p.exists():
                            return p
            except OSError:
                continue
    except ImportError:
        pass

    common_steam_subdirs: tuple[tuple[str, ...], ...] = (
        ("Program Files (x86)", "Steam"),
        ("Program Files", "Steam"),
        ("Steam",),
        ("Programs", "Steam"),
        ("Games", "Steam"),
        ("SteamLibrary",),
    )
    for code in range(ord("C"), ord("Z") + 1):
        drive_root = Path(f"{chr(code)}:\\")
        if not drive_root.exists():
            continue
        for sub_parts in common_steam_subdirs:
            candidate = drive_root.joinpath(*sub_parts)
            if (candidate / "steamapps").is_dir():
                return candidate
    return None


def parse_vdf_library_paths(vdf_path: Path) -> list[Path]:
    """Extract all Steam library root paths from libraryfolders.vdf."""
    libraries: list[Path] = []
    if not vdf_path.is_file():
        return libraries
    try:
        text = vdf_path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return libraries

    # Matches VDF entries like:  "path"    "C:\\Program Files (x86)\\Steam"
    for match in re.finditer(r'"path"\s+"([^"]+)"', text, flags=re.IGNORECASE):
        raw = match.group(1).replace("\\\\", "\\")
        lib = Path(raw)
        if lib not in libraries:
            libraries.append(lib)
    return libraries


def parse_acf_installdir(acf_path: Path) -> Optional[str]:
    """Parse installdir from appmanifest_<appid>.acf."""
    if not acf_path.is_file():
        return None
    try:
        text = acf_path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return None
    match = re.search(r'"installdir"\s+"([^"]+)"', text, flags=re.IGNORECASE)
    if match:
        return match.group(1).strip()
    return None


def _default_appdata_dir() -> Path:
    user_profile = os.environ.get("USERPROFILE")
    home = Path(user_profile) if user_profile else Path.home()
    return home / "AppData" / "LocalLow" / "Nuverse" / "WorldApart"


def detect_paths(
    overrides: Optional[dict[str, Any]] = None,
    manager_data_dir: Optional[Path | str] = None,
) -> AppPaths:
    """Auto-detect Steam, game install, Workshop, and AppData paths with override support.

    If ``overrides`` is ``None``, saved overrides from ``data/config.json`` are applied.
    If ``overrides`` is explicitly supplied (even empty dict), only those overrides are applied
    on top of auto-detection (useful for isolated tests).
    """
    explicit_overrides = overrides is not None
    ov: dict[str, Any] = dict(overrides) if overrides is not None else {}

    resolved_data_dir = (
        _coerce_optional_path(ov.get("manager_data_dir"))
        or _coerce_optional_path(manager_data_dir)
        or DEFAULT_DATA_DIR
    )

    if not explicit_overrides:
        saved = load_path_overrides(resolved_data_dir)
        ov = saved

    steam_root = _coerce_optional_path(ov.get("steam_root"))
    game_dir = _coerce_optional_path(ov.get("game_dir"))
    workshop_dir = _coerce_optional_path(ov.get("workshop_dir"))
    appdata_dir = _coerce_optional_path(ov.get("appdata_dir"))

    if steam_root is None and (game_dir is None or workshop_dir is None):
        steam_root = _detect_steam_root_from_registry()

    libraries: list[Path] = []
    if steam_root is not None:
        vdf = steam_root / "steamapps" / "libraryfolders.vdf"
        libraries = parse_vdf_library_paths(vdf)
        if steam_root not in libraries:
            libraries.insert(0, steam_root)

    game_library: Optional[Path] = None
    if game_dir is None:
        for lib in libraries:
            acf = lib / "steamapps" / f"appmanifest_{GAME_APP_ID}.acf"
            installdir = parse_acf_installdir(acf)
            if installdir:
                candidate = lib / "steamapps" / "common" / installdir
                if candidate.is_dir():
                    game_dir = candidate
                    game_library = lib
                    break
        if game_dir is None:
            for lib in libraries:
                for folder_name in ("A1", "WorldApart"):
                    candidate = lib / "steamapps" / "common" / folder_name
                    if (candidate / GAME_EXE_NAME).is_file():
                        game_dir = candidate
                        game_library = lib
                        break
                if game_dir is not None:
                    break

    if workshop_dir is None:
        search_libs = ([game_library] if game_library else []) + [
            lib for lib in libraries if lib != game_library
        ]
        for lib in search_libs:
            cand = lib / "steamapps" / "workshop" / "content" / GAME_APP_ID
            if cand.is_dir():
                workshop_dir = cand
                break
        if workshop_dir is None and steam_root is not None:
            workshop_dir = steam_root / "steamapps" / "workshop" / "content" / GAME_APP_ID

    if appdata_dir is None:
        appdata_dir = _default_appdata_dir()

    return AppPaths(
        steam_root=steam_root,
        game_dir=game_dir,
        workshop_dir=workshop_dir,
        appdata_dir=appdata_dir,
        manager_data_dir=resolved_data_dir,
    )


def compute_fast_fingerprint(file_path: Path) -> Optional[str]:
    """Compute a fast (<50ms) fingerprint using size + mtime + first/last 64KB SHA256."""
    if not file_path.is_file():
        return None
    try:
        st = file_path.stat()
        size = st.st_size
        mtime = int(st.st_mtime)
        chunk = 65536
        h = hashlib.sha256()
        with file_path.open("rb") as f:
            if size <= chunk * 2:
                h.update(f.read())
            else:
                h.update(f.read(chunk))
                f.seek(size - chunk)
                h.update(f.read(chunk))
        return f"{size}:{mtime}:{h.hexdigest()[:16]}"
    except OSError:
        return None


def compute_game_assembly_hash(game_dir: Optional[Path]) -> Optional[str]:
    """Compute combined fast fingerprint of GameAssembly.dll and global-metadata.dat."""
    if game_dir is None or not game_dir.is_dir():
        return None
    ga_fp = compute_fast_fingerprint(game_dir / "GameAssembly.dll")
    meta_fp = compute_fast_fingerprint(
        game_dir / "WorldApart_Data" / "il2cpp_data" / "Metadata" / "global-metadata.dat"
    )
    if ga_fp is None and meta_fp is None:
        return None
    combined = f"ga={ga_fp or 'none'}|meta={meta_fp or 'none'}"
    return hashlib.sha256(combined.encode("utf-8")).hexdigest()[:24]


def _parse_doorstop_enabled(game_dir: Path) -> bool:
    """Return True only when winhttp.dll exists AND doorstop_config.ini has enabled=true."""
    if not (game_dir / "winhttp.dll").is_file():
        return False
    ini_path = game_dir / "doorstop_config.ini"
    if not ini_path.is_file():
        return False
    try:
        in_general = False
        for raw_line in ini_path.read_text(encoding="utf-8", errors="replace").splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#") or line.startswith(";"):
                continue
            if line.startswith("[") and line.endswith("]"):
                in_general = line[1:-1].strip().lower() == "general"
                continue
            if in_general and "=" in line:
                key, val = line.split("=", 1)
                if key.strip().lower() == "enabled":
                    return val.strip().lower() in ("true", "1", "yes")
    except OSError:
        return False
    return False


def _detect_bepinex_version(game_dir: Path, manager_data_dir: Optional[Path] = None) -> Optional[str]:
    """Detect installed BepInEx version from LogOutput.log, deploy manifest, or core files."""
    log_path = game_dir / "BepInEx" / "LogOutput.log"
    if log_path.is_file():
        try:
            with log_path.open("r", encoding="utf-8", errors="replace") as f:
                for _ in range(30):
                    line = f.readline()
                    if not line:
                        break
                    m = re.search(r"BepInEx\s+([0-9]+\.[0-9]+\.[0-9]+[^\s]*)", line)
                    if m:
                        return m.group(1).strip()
        except OSError:
            pass

    if manager_data_dir is not None:
        manifest_path = manager_data_dir / "deploy_manifest.json"
        if manifest_path.is_file():
            try:
                data = json.loads(manifest_path.read_text(encoding="utf-8"))
                ver = data.get("bepinex_version")
                if ver:
                    return str(ver)
            except (OSError, json.JSONDecodeError):
                pass

    core_dir = game_dir / "BepInEx" / "core"
    if (core_dir / "BepInEx.Unity.IL2CPP.dll").is_file() or (core_dir / "BepInEx.Core.dll").is_file():
        return "6.0.0-be.788 (IL2CPP)"
    return None


def _detect_unity_version(game_dir: Path, appdata_dir: Optional[Path] = None) -> Optional[str]:
    """Detect Unity version quickly from unity-libs zip, globalgamemanagers, or Player.log."""
    unity_libs = game_dir / "BepInEx" / "unity-libs"
    if unity_libs.is_dir():
        for z in unity_libs.glob("*.zip"):
            m = re.match(r"(\d+\.\d+\.\d+)", z.stem)
            if m:
                return m.group(1)

    ggm = game_dir / "WorldApart_Data" / "globalgamemanagers"
    if ggm.is_file():
        try:
            with ggm.open("rb") as f:
                head = f.read(4096)
            m = re.search(rb"(\d{4}\.\d+\.\d+[a-z]\d+)", head)
            if m:
                return m.group(1).decode("ascii", errors="ignore")
        except OSError:
            pass

    if appdata_dir is not None:
        player_log = appdata_dir / "Player.log"
        if player_log.is_file():
            try:
                with player_log.open("r", encoding="utf-8", errors="replace") as f:
                    for _ in range(40):
                        line = f.readline()
                        if not line:
                            break
                        m = re.search(r"(\d{4}\.\d+\.\d+[a-z]\d+)", line)
                        if m:
                            return m.group(1)
            except OSError:
                pass
    return None


def compute_game_assembly_fingerprint(game_dir: Optional[Path | str]) -> Optional[str]:
    """Return cross-platform `size|mtime_int_sec` fingerprint for GameAssembly.dll (matches C# Shared)."""
    if game_dir is None:
        return None
    ga = Path(game_dir) / "GameAssembly.dll"
    if not ga.is_file():
        return None
    try:
        st = ga.stat()
        return f"{st.st_size}|{int(st.st_mtime)}"
    except OSError:
        return None


def is_interop_already_fresh(game_dir: Optional[Path | str]) -> bool:
    """Return True when GameAssembly.dll and BepInEx/interop/assembly-hash.txt both exist
    and assembly-hash.txt is already newer than GameAssembly.dll (hash_mtime >= ga_mtime + 1.0)."""
    if game_dir is None:
        return False
    gdir = Path(game_dir)
    ga_path = gdir / "GameAssembly.dll"
    hash_file = gdir / "BepInEx" / "interop" / "assembly-hash.txt"
    if not ga_path.is_file() or not hash_file.is_file():
        return False
    try:
        return hash_file.stat().st_mtime >= ga_path.stat().st_mtime + 1.0
    except OSError:
        return False


def check_interop_stale(
    game_dir: Optional[Path | str],
    manager_data_dir: Optional[Path | str] = None,
) -> dict[str, Any]:
    """Check whether BepInEx/interop will be rebuilt on next game launch (mirrors BepInEx assembly-hash.txt logic).

    Returns stale=False whenever BepInEx baseline is NOT installed.
    """
    result: dict[str, Any] = {
        "stale": False,
        "bepinex_installed": False,
        "assembly_hash_exists": False,
        "game_assembly_exists": False,
        "game_assembly_fingerprint": None,
        "reason": "",
        "message": "",
    }
    if game_dir is None:
        result["reason"] = "game_dir_missing"
        return result

    gdir = Path(game_dir)
    if not gdir.is_dir():
        result["reason"] = "game_dir_missing"
        return result

    core_dir = gdir / "BepInEx" / "core"
    bep_installed = (
        (core_dir / "BepInEx.Core.dll").is_file()
        or (core_dir / "BepInEx.Unity.IL2CPP.dll").is_file()
    )
    result["bepinex_installed"] = bep_installed
    if not bep_installed:
        result["reason"] = "bepinex_not_installed"
        return result

    ga_path = gdir / "GameAssembly.dll"
    if not ga_path.is_file():
        result["reason"] = "game_assembly_missing"
        return result

    result["game_assembly_exists"] = True
    try:
        ga_st = ga_path.stat()
    except OSError:
        result["reason"] = "game_assembly_unreadable"
        return result

    ga_fp = f"{ga_st.st_size}|{int(ga_st.st_mtime)}"
    result["game_assembly_fingerprint"] = ga_fp

    hash_file = gdir / "BepInEx" / "interop" / "assembly-hash.txt"
    hash_exists = hash_file.is_file()
    result["assembly_hash_exists"] = hash_exists

    if not hash_exists:
        result["stale"] = True
        result["reason"] = "assembly_hash_missing"
        result["message"] = (
            "检测到运行底座缓存尚未生成或已清理，本次首次启动需约 1~2 分钟自动重建缓存，请耐心等待。"
        )
        return result

    try:
        hash_mtime = hash_file.stat().st_mtime
    except OSError:
        result["stale"] = True
        result["reason"] = "assembly_hash_unreadable"
        result["message"] = (
            "检测到运行底座缓存状态异常，本次启动需约 1~2 分钟重建运行缓存，请耐心等待。"
        )
        return result

    if ga_st.st_mtime > hash_mtime + 2.0:
        result["stale"] = True
        result["reason"] = "game_assembly_newer_than_hash"
        result["message"] = (
            "检测到游戏本体已更新，本次首次启动需约 1~2 分钟重建运行缓存，请耐心等待。"
        )
        return result

    if manager_data_dir is not None:
        manifest_path = Path(manager_data_dir) / "deploy_manifest.json"
        if manifest_path.is_file():
            try:
                mdata = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
                recorded_fp = str(mdata.get("last_game_assembly_fingerprint") or "").strip()
                if recorded_fp and recorded_fp != ga_fp and ga_st.st_mtime >= hash_mtime:
                    result["stale"] = True
                    result["reason"] = "manifest_fingerprint_changed"
                    result["message"] = (
                        "检测到游戏本体已更新，本次首次启动需约 1~2 分钟重建运行缓存，请耐心等待。"
                    )
                    return result
            except (OSError, json.JSONDecodeError):
                pass

    return result


def _check_interop_stale(
    game_dir: Path,
    current_hash: Optional[str],
    interop_exists: bool,
    manager_data_dir: Optional[Path] = None,
) -> bool:
    """Detect whether BepInEx/interop/ is stale relative to GameAssembly.dll."""
    if not interop_exists:
        return False

    if is_interop_already_fresh(game_dir):
        return False

    if manager_data_dir is not None and current_hash:
        manifest_path = manager_data_dir / "deploy_manifest.json"
        if manifest_path.is_file():
            try:
                data = json.loads(manifest_path.read_text(encoding="utf-8"))
                recorded = data.get("last_game_assembly_hash")
                if recorded:
                    return recorded != current_hash
            except (OSError, json.JSONDecodeError):
                pass

    # Fallback heuristic when no deploy_manifest hash is recorded yet:
    # if GameAssembly.dll is noticeably newer than the newest DLL inside interop/.
    ga_path = game_dir / "GameAssembly.dll"
    interop_dir = game_dir / "BepInEx" / "interop"
    if ga_path.is_file() and interop_dir.is_dir():
        try:
            ga_mtime = ga_path.stat().st_mtime
            dll_mtimes = [p.stat().st_mtime for p in interop_dir.glob("*.dll")]
            if dll_mtimes and ga_mtime > max(dll_mtimes) + 10.0:
                return True
        except OSError:
            pass
    return False


def _list_running_exe_paths_win32(exe_name: str) -> Optional[list[Optional[str]]]:
    """Fast (<15ms) Win32 Toolhelp snapshot returning image paths of matching processes."""
    try:
        import ctypes
        import ctypes.wintypes as wt

        th32cs_snapprocess = 0x00000002
        process_query_limited_information = 0x1000

        class PROCESSENTRY32W(ctypes.Structure):
            _fields_ = [
                ("dwSize", wt.DWORD),
                ("cntUsage", wt.DWORD),
                ("th32ProcessID", wt.DWORD),
                ("th32DefaultHeapID", ctypes.c_size_t),
                ("th32ModuleID", wt.DWORD),
                ("cntThreads", wt.DWORD),
                ("th32ParentProcessID", wt.DWORD),
                ("pcPriClassBase", wt.LONG),
                ("dwFlags", wt.DWORD),
                ("szExeFile", wt.WCHAR * 260),
            ]

        k32 = ctypes.windll.kernel32  # type: ignore[attr-defined]
        snap = k32.CreateToolhelp32Snapshot(th32cs_snapprocess, 0)
        if snap == ctypes.c_void_p(-1).value or not snap:
            return None

        target_low = exe_name.lower()
        found: list[Optional[str]] = []
        try:
            pe = PROCESSENTRY32W()
            pe.dwSize = ctypes.sizeof(PROCESSENTRY32W)
            if k32.Process32FirstW(snap, ctypes.byref(pe)):
                while True:
                    if pe.szExeFile.lower() == target_low:
                        full_path: Optional[str] = None
                        hproc = k32.OpenProcess(process_query_limited_information, False, pe.th32ProcessID)
                        if hproc:
                            try:
                                buf = ctypes.create_unicode_buffer(1024)
                                sz = wt.DWORD(1024)
                                if k32.QueryFullProcessImageNameW(hproc, 0, buf, ctypes.byref(sz)):
                                    full_path = buf.value
                            finally:
                                k32.CloseHandle(hproc)
                        found.append(full_path)
                    if not k32.Process32NextW(snap, ctypes.byref(pe)):
                        break
        finally:
            k32.CloseHandle(snap)
        return found
    except Exception:
        return None


def is_process_running(exe_name: str = GAME_EXE_NAME, game_dir: Optional[Path] = None) -> bool:
    """Return True if target Windows executable is running (scoped to game_dir when provided)."""
    if os.name != "nt":
        return False

    win_matches = _list_running_exe_paths_win32(exe_name)
    if win_matches is not None:
        if not win_matches:
            return False
        if game_dir is None:
            return True
        try:
            target_dir = Path(game_dir).resolve()
        except OSError:
            return True
        for img_path in win_matches:
            if not img_path:
                # Unknown image path (elevated process): conservatively treat as running
                return True
            try:
                if Path(img_path).resolve().parent == target_dir:
                    return True
            except OSError:
                return True
        return False

    try:
        proc = subprocess.run(
            ["tasklist", "/FI", f"IMAGENAME eq {exe_name}", "/FO", "CSV", "/NH"],
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
        out = proc.stdout.strip().lower()
        return exe_name.lower() in out
    except (OSError, subprocess.SubprocessError):
        return False


def get_game_status(paths: AppPaths) -> dict[str, Any]:
    """Inspect game directory, BepInEx baseline, Doorstop, and interop freshness."""
    game_dir = paths.game_dir
    game_found = bool(
        game_dir is not None
        and game_dir.is_dir()
        and (
            (game_dir / GAME_EXE_NAME).is_file()
            or (game_dir / "A1.exe").is_file()
            or (game_dir / "GameAssembly.dll").is_file()
        )
    )

    bepinex_installed = False
    bepinex_version: Optional[str] = None
    doorstop_enabled = False
    interop_exists = False
    game_assembly_hash: Optional[str] = None
    interop_stale = False
    unity_version: Optional[str] = None
    ingame_bridge_prebuilt_ready = check_ingame_prebuilt_ready()
    ingame_bridge_installed = False
    ingame_bridge_patcher_installed = False
    ingame_bridge_helper_installed = False
    ingame_bridge_outdated = False
    ingame_bridge_enabled = _read_ingame_ui_enabled(paths.manager_data_dir)

    if game_dir is not None and game_dir.is_dir():
        core_dir = game_dir / "BepInEx" / "core"
        bepinex_installed = (
            (core_dir / "BepInEx.Core.dll").is_file()
            or (core_dir / "BepInEx.Unity.IL2CPP.dll").is_file()
        )
        if bepinex_installed:
            bepinex_version = _detect_bepinex_version(game_dir, paths.manager_data_dir)
        doorstop_enabled = _parse_doorstop_enabled(game_dir)

        ingame_dll = game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
        patcher_dll = game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
        helper_dir = game_dir / "BepInEx" / "cache" / "FanChenRestartHelper"
        ingame_bridge_installed = ingame_dll.is_file()
        ingame_bridge_patcher_installed = patcher_dll.is_file()
        ingame_bridge_helper_installed = (
            (helper_dir / "FanChenRestartHelper.dll").is_file()
            or (helper_dir / "FanChenRestartHelper.exe").is_file()
        )
        ingame_bridge_outdated = check_ingame_bridge_outdated(game_dir)

        interop_dir = game_dir / "BepInEx" / "interop"
        if interop_dir.is_dir():
            interop_exists = any(interop_dir.glob("*.dll")) or any(interop_dir.iterdir())

        game_assembly_hash = compute_game_assembly_hash(game_dir)
        interop_stale = _check_interop_stale(
            game_dir=game_dir,
            current_hash=game_assembly_hash,
            interop_exists=interop_exists,
            manager_data_dir=paths.manager_data_dir,
        )
        interop_probe = check_interop_stale(game_dir, manager_data_dir=paths.manager_data_dir)
        unity_version = _detect_unity_version(game_dir, paths.appdata_dir)
    else:
        interop_probe = {
            "stale": False,
            "reason": "game_dir_missing",
            "message": "",
            "game_assembly_fingerprint": None,
        }

    return {
        "game_found": game_found,
        "game_dir": str(game_dir) if game_dir else None,
        "workshop_dir": str(paths.workshop_dir) if paths.workshop_dir else None,
        "appdata_dir": str(paths.appdata_dir) if paths.appdata_dir else None,
        "bepinex_installed": bepinex_installed,
        "bepinex_version": bepinex_version,
        "doorstop_enabled": doorstop_enabled,
        "interop_exists": interop_exists,
        "game_assembly_hash": game_assembly_hash,
        "game_assembly_fingerprint": interop_probe.get("game_assembly_fingerprint"),
        "interop_stale": interop_stale,
        "interop_rebuild_pending": bool(interop_probe.get("stale")),
        "interop_stale_reason": str(interop_probe.get("reason") or ""),
        "interop_stale_message": str(interop_probe.get("message") or ""),
        "unity_version": unity_version,
        "ingame_bridge_prebuilt_ready": ingame_bridge_prebuilt_ready,
        "ingame_bridge_installed": ingame_bridge_installed,
        "ingame_bridge_patcher_installed": ingame_bridge_patcher_installed,
        "ingame_bridge_helper_installed": ingame_bridge_helper_installed,
        "ingame_bridge_outdated": ingame_bridge_outdated,
        "ingame_bridge_enabled": ingame_bridge_enabled,
    }
