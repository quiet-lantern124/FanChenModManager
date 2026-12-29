"""HTTP REST API and static Web UI server for 凡尘模组盒子 (FanChenModManager) v1.4.2.

Pure Python 3.12 standard library only (http.server.ThreadingHTTPServer).
Exposes full local mod management, in-game bridge coordination, AI gateway,
profile share codes, prerequisite diagnostics, and Steam Workshop browse, details,
and SSRF-guarded thumbnail proxy endpoints.
"""

from __future__ import annotations

import base64
import binascii
import email.parser
import email.policy
import json
import mimetypes
import os
import re
import shutil
import socket
import subprocess
import sys
import threading
import time
import urllib.parse
import webbrowser
from dataclasses import asdict, is_dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

from .ai_gateway import DEFAULT_PORT as DEFAULT_GATEWAY_PORT
from .ai_gateway import DEFAULT_REASONING_EFFORT, LocalAIGateway
from .config_sync import (
    get_ai_config_bundle,
    get_stored_api_key,
    read_settings,
    read_settings_for_conflicts,
    sync_to_local_gateway,
    update_ainpc_custom,
    update_settings,
)

APP_NAME = "凡尘模组盒子"
APP_VERSION = "1.4.2"
STEAM_APP_ID = "4209920"
DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 18760
MAX_IMPORT_BYTES = 1536 * 1024 * 1024  # 1.5 GB cap for local .zip uploads

_PROJECT_ROOT = Path(__file__).resolve().parent.parent
_DEFAULT_WEB_DIR = _PROJECT_ROOT / "web"
_DEFAULT_RULES_PATH = _PROJECT_ROOT / "rules" / "rules.json"

# Headless background worker binaries that must NEVER be launched interactively via /api/tools/open
_HEADLESS_EXE_BLACKLIST = frozenset({
    "audiocpp_server.exe",
    "audiocpp_server-vulkan.exe",
    "a1asr.runtime.exe",
    "worldapart.exe",
})

_WORKSHOP_URL_RE = re.compile(
    r"^(?:steam://url/CommunityFilePage/\d+|https://steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?id=\d+(?:&[A-Za-z0-9_=%\-]*)?)$"
)

_ALLOWED_WORKSHOP_THUMB_HOSTS = frozenset({
    "images.steamusercontent.com",
    "steamuserimages-a.akamaihd.net",
    "cdn.akamai.steamstatic.com",
})


class PermissionDeniedError(Exception):
    """Raised when an operation violates filesystem or URL security whitelists (HTTP 403)."""


class ResourceNotFoundError(Exception):
    """Raised when a requested mod, media asset, or config file does not exist (HTTP 404)."""


def _to_plain(obj: Any) -> Any:
    if hasattr(obj, "to_dict") and callable(obj.to_dict):
        return obj.to_dict()
    if is_dataclass(obj):
        return asdict(obj)
    if isinstance(obj, Path):
        return str(obj)
    if isinstance(obj, list):
        return [_to_plain(item) for item in obj]
    if isinstance(obj, dict):
        return {k: _to_plain(v) for k, v in obj.items()}
    return obj


def _is_game_running(game_dir: Path | None = None) -> bool:
    """Check whether WorldApart.exe is currently running for game_dir (respecting test mocks)."""
    try:
        from . import deployer

        if hasattr(deployer, "_scoped_game_dir"):
            with deployer._scoped_game_dir(game_dir):
                return bool(deployer.is_game_running())
        return bool(deployer.is_game_running())
    except Exception:
        pass
    if sys.platform != "win32":
        return False
    try:
        proc = subprocess.run(
            ["tasklist", "/FI", "IMAGENAME eq WorldApart.exe", "/FO", "CSV", "/NH"],
            capture_output=True,
            text=True,
            timeout=3,
            check=False,
        )
        return "worldapart.exe" in (proc.stdout or "").lower()
    except Exception:
        return False


def _load_json_safe(path: Path) -> dict[str, Any]:
    if not path.exists():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def _save_json_safe(path: Path, data: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def _has_traversal_segment(raw: str | None) -> bool:
    if not raw:
        return False
    norm = raw.replace("\\", "/")
    if norm.startswith("/") or (len(norm) >= 2 and norm[1] == ":"):
        return True
    parts = [p for p in norm.split("/") if p]
    return any(p == ".." for p in parts)


def _is_port_reachable(host: str, port: int, timeout: float = 0.35) -> bool:
    try:
        with socket.create_connection((host, int(port)), timeout=timeout):
            return True
    except OSError:
        return False


def _parse_multipart_upload(content_type: str, raw_body: bytes) -> tuple[str, bytes]:
    """Parse a multipart/form-data file upload using Python 3.12 stdlib email.parser."""
    header_bytes = f"Content-Type: {content_type}\r\nMIME-Version: 1.0\r\n\r\n".encode("utf-8")
    msg = email.parser.BytesParser(policy=email.policy.default).parsebytes(header_bytes + raw_body)
    if not msg.is_multipart():
        raise ValueError("无效的 multipart/form-data 上传请求")

    for part in msg.iter_parts():
        filename = part.get_filename()
        payload = part.get_payload(decode=True)
        if filename and payload is not None:
            return Path(filename).name, bytes(payload)
        cd = str(part.get("Content-Disposition") or "")
        if 'name="file"' in cd and payload is not None:
            return "imported_mod.zip", bytes(payload)

    raise ValueError("未在上传表单中找到有效的 .zip 文件字段")


class AppContext:
    """Shared thread-safe runtime state for the Mod Manager HTTP server."""

    def __init__(
        self,
        paths: Any = None,
        gateway: LocalAIGateway | None = None,
        web_dir: Path | str | None = None,
        rules_path: Path | str | None = None,
        workshop_opener: Any = None,
    ) -> None:
        from .paths import detect_paths

        self._lock = threading.RLock()
        self.web_dir = Path(web_dir) if web_dir else _DEFAULT_WEB_DIR
        self.rules_path = Path(rules_path) if rules_path else _DEFAULT_RULES_PATH
        self.workshop_opener = workshop_opener

        if paths is None:
            self.paths = detect_paths()
        else:
            self.paths = paths

        self._cached_mods: list[Any] | None = None
        self._cached_mods_at: float = 0.0

        saved_cfg = self._load_config()
        gw_cfg = saved_cfg.get("gateway", {}) if isinstance(saved_cfg.get("gateway"), dict) else {}

        if gateway is not None:
            self.gateway = gateway
        else:
            raw_saved_eff = str(gw_cfg.get("default_reasoning_effort") or "").strip()
            if raw_saved_eff.lower() in ("off", "default"):
                init_effort: str | None = None
            elif raw_saved_eff:
                init_effort = raw_saved_eff
            else:
                init_effort = DEFAULT_REASONING_EFFORT

            self.gateway = LocalAIGateway(
                port=int(gw_cfg.get("port", DEFAULT_GATEWAY_PORT)),
                upstream_base=str(gw_cfg.get("upstream_base") or "").strip()
                or "https://generativelanguage.googleapis.com/v1beta/openai",
                default_reasoning_effort=init_effort,
            )

    def _config_file(self) -> Path:
        data_dir = getattr(self.paths, "manager_data_dir", None)
        if data_dir:
            return Path(data_dir) / "config.json"
        return _PROJECT_ROOT / "data" / "config.json"

    def _load_config(self) -> dict[str, Any]:
        return _load_json_safe(self._config_file())

    def _save_config(self, cfg: dict[str, Any]) -> None:
        _save_json_safe(self._config_file(), cfg)

    def _invalidate_mods_cache(self) -> None:
        self._cached_mods = None
        self._cached_mods_at = 0.0

    def get_preferences(self) -> dict[str, Any]:
        cfg = self._load_config()
        prefs = cfg.get("preferences") if isinstance(cfg.get("preferences"), dict) else {}
        return {
            "auto_backup_on_launch": bool(prefs.get("auto_backup_on_launch", cfg.get("auto_backup_on_launch", False))),
            "auto_install_bepinex": bool(prefs.get("auto_install_bepinex", cfg.get("auto_install_bepinex", True))),
        }

    def update_preferences(self, patch: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            cfg = self._load_config()
            prefs = dict(cfg.get("preferences") if isinstance(cfg.get("preferences"), dict) else {})
            if "auto_backup_on_launch" in patch:
                prefs["auto_backup_on_launch"] = bool(patch["auto_backup_on_launch"])
                cfg["auto_backup_on_launch"] = prefs["auto_backup_on_launch"]
            if "auto_install_bepinex" in patch:
                prefs["auto_install_bepinex"] = bool(patch["auto_install_bepinex"])
                cfg["auto_install_bepinex"] = prefs["auto_install_bepinex"]
            cfg["preferences"] = prefs
            self._save_config(cfg)
            return self.get_preferences()

    def load_rules(self) -> dict[str, Any]:
        from .scanner import load_rules as _load_rules

        return _load_rules(rules_path=self.rules_path, paths=self.paths)

    def get_rules_summary(self) -> dict[str, Any]:
        rules = self.load_rules()
        known_mods = rules.get("known_mods") or rules.get("mods") or {}
        exclusions = rules.get("mutual_exclusions") or rules.get("exclusions") or []
        crash_rules = rules.get("known_crashes") or rules.get("crash_rules") or rules.get("config_rules") or []
        hotkeys = rules.get("hotkey_registry") or rules.get("hotkeys") or {}
        ports = rules.get("port_registry") or rules.get("ports") or {}
        contracts = rules.get("shared_contracts") or rules.get("protected_contracts") or []
        npc_names = rules.get("npc_names") or {}

        workshop_rules = _PROJECT_ROOT / "workshop_rules_db" / "rules.json"
        known_count = len(known_mods) if isinstance(known_mods, (dict, list)) else 0
        excl_count = len(exclusions) if isinstance(exclusions, (dict, list)) else 0
        crash_count = len(crash_rules) if isinstance(crash_rules, (dict, list)) else 0
        hotkey_count = len(hotkeys) if isinstance(hotkeys, (dict, list)) else 0
        port_count = len(ports) if isinstance(ports, (dict, list)) else 0
        contract_count = len(contracts) if isinstance(contracts, (dict, list)) else 0
        npc_count = len(npc_names) if isinstance(npc_names, (dict, list)) else 0

        return {
            "version": rules.get("version", rules.get("schema_version", "1.0.0")),
            "updated_at": rules.get("updated_at", ""),
            "description": rules.get("description", "凡尘模组盒子社区规则库（兼容 Steam 创意工坊纯 JSON 规则包）"),
            "source": str(self.rules_path),
            "source_path": str(self.rules_path),
            "path": str(self.rules_path),
            "workshop_db_ready": workshop_rules.exists(),
            "counts": {
                "known_mods": known_count,
                "mutual_exclusions": excl_count,
                "known_crashes": crash_count,
                "crash_rules": crash_count,
                "hotkeys": hotkey_count,
                "hotkey_registry": hotkey_count,
                "ports": port_count,
                "port_registry": port_count,
                "shared_contracts": contract_count,
                "protected_contracts": contract_count,
                "npc_names": npc_count,
            },
            "rules": rules,
        }

    def _compute_dirty(self, mods: list[Any], state: dict[str, Any]) -> dict[str, Any]:
        from . import deployer

        if hasattr(deployer, "compute_dirty_state") and callable(deployer.compute_dirty_state):
            res = _to_plain(deployer.compute_dirty_state(self.paths, mods, state))
            if isinstance(res, dict):
                return {
                    "is_dirty": bool(res.get("is_dirty", False)),
                    "pending_count": int(res.get("pending_count", 0)),
                    "reasons": list(res.get("reasons", [])),
                }

        # Safe fallback if compute_dirty_state is absent
        reasons: list[str] = []
        for m in _to_plain(mods):
            if m.get("dirty"):
                reasons.append(f"模组「{m.get('name') or m.get('id')}」存在未同步变更")
            elif m.get("mod_type") in ("bepinex_mirror", "bepinex_zip", "bepinex_direct", "bepinex_payload"):
                if bool(m.get("enabled")) != bool(m.get("deployed")):
                    action_word = "启用" if m.get("enabled") else "停用"
                    reasons.append(f"待{action_word}「{m.get('name') or m.get('id')}」")
        return {
            "is_dirty": len(reasons) > 0,
            "pending_count": len(reasons),
            "reasons": reasons,
        }

    def _get_mods_fast(self, max_age: float = 2.0) -> list[Any]:
        from .deployer import load_state
        from .scanner import scan_all_mods

        with self._lock:
            now = time.monotonic()
            if self._cached_mods is not None and (now - self._cached_mods_at) <= max_age:
                return list(self._cached_mods)
            state = load_state(self.paths)
            rules = self.load_rules()
            mods = scan_all_mods(self.paths, state, rules)
            self._cached_mods = list(mods)
            self._cached_mods_at = now
            return mods

    def _sync_ingame_catalog(
        self,
        mods: list[Any] | None = None,
        state: dict[str, Any] | None = None,
        rules: dict[str, Any] | None = None,
        *,
        sync_to_game_dir: bool = False,
    ) -> None:
        """Refresh data/ingame_catalog.json non-fatally; never writes game_dir if game is running."""
        from . import deployer

        if not hasattr(deployer, "export_ingame_catalog") or not callable(deployer.export_ingame_catalog):
            return
        try:
            gdir = Path(self.paths.game_dir) if getattr(self.paths, "game_dir", None) else None
            allow_game_sync = bool(sync_to_game_dir) and not _is_game_running(gdir)
            deployer.export_ingame_catalog(
                self.paths,
                mods=mods,
                state=state,
                rules=rules,
                sync_to_game_dir=allow_game_sync,
            )
        except Exception:
            pass

    def get_ingame_bridge_status(
        self,
        game_status: dict[str, Any] | None = None,
        state: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        from .deployer import load_state
        from .paths import get_game_status

        with self._lock:
            g_status = game_status if isinstance(game_status, dict) else get_game_status(self.paths)
            st = state if isinstance(state, dict) else load_state(self.paths)

            prebuilt_dll = (
                _PROJECT_ROOT
                / "fanchen_mm"
                / "prebuilt"
                / "plugins"
                / "FanChenModManager.InGame"
                / "FanChenModManager.InGame.dll"
            )
            if "ingame_bridge_prebuilt_ready" in g_status:
                prebuilt_ready = bool(g_status["ingame_bridge_prebuilt_ready"])
            else:
                prebuilt_ready = prebuilt_dll.is_file()

            game_dir = getattr(self.paths, "game_dir", None)
            if "ingame_bridge_installed" in g_status:
                installed = bool(g_status["ingame_bridge_installed"])
            else:
                installed = bool(
                    game_dir
                    and (
                        Path(game_dir)
                        / "BepInEx"
                        / "plugins"
                        / "FanChenModManager.InGame"
                        / "FanChenModManager.InGame.dll"
                    ).is_file()
                )

            if isinstance(st, dict) and "enable_ingame_ui" in st:
                enabled = bool(st["enable_ingame_ui"])
            elif "ingame_bridge_enabled" in g_status:
                enabled = bool(g_status["ingame_bridge_enabled"])
            else:
                enabled = True

            cfg_exists = bool(
                game_dir
                and (Path(game_dir) / "BepInEx" / "config" / "com.fanchen.modmanager.ingame.cfg").is_file()
            )
            gdir_path = Path(game_dir) if game_dir else None
            return {
                "ok": True,
                "prebuilt_ready": prebuilt_ready,
                "installed": installed,
                "patcher_installed": bool(g_status.get("ingame_bridge_patcher_installed", installed)),
                "helper_installed": bool(g_status.get("ingame_bridge_helper_installed", installed)),
                "outdated": bool(g_status.get("ingame_bridge_outdated", False)),
                "enabled": enabled,
                "needs_deploy": bool(
                    prebuilt_ready and ((enabled != installed) or (enabled and g_status.get("ingame_bridge_outdated", False)))
                ),
                "hotkey": "F9",
                "cfg_file": "com.fanchen.modmanager.ingame.cfg",
                "cfg_exists": cfg_exists,
                "entry_mode": "标题主菜单「模组盒子」按钮 + F9 快捷键",
                "game_running": _is_game_running(gdir_path),
            }

    def toggle_ingame_ui(self, enabled: bool) -> dict[str, Any]:
        from . import deployer
        from .deployer import load_state, save_state

        want = bool(enabled)
        with self._lock:
            if hasattr(deployer, "set_ingame_ui_enabled") and callable(deployer.set_ingame_ui_enabled):
                deployer.set_ingame_ui_enabled(self.paths, want)
            else:
                st = load_state(self.paths)
                st["enable_ingame_ui"] = want
                save_state(self.paths, st)

            self._invalidate_mods_cache()
            mods, _, _, new_state = self.scan_bundle()
            dirty_state = self._compute_dirty(mods, new_state)
            self._sync_ingame_catalog(mods=mods, state=new_state, sync_to_game_dir=False)
            bridge_info = self.get_ingame_bridge_status(state=new_state)

            if want and not bridge_info["installed"]:
                msg = "已开启游戏内面板，点击顶部「应用变更」后将自动部署至游戏目录。"
            elif want and bridge_info["installed"]:
                msg = "游戏内面板已启用并就绪（标题页「模组盒子」按钮或按 F9 呼出）。"
            elif not want and bridge_info["installed"]:
                msg = "已标记停用游戏内面板，点击顶部「应用变更」后将从游戏目录移除。"
            else:
                msg = "已关闭游戏内面板自动部署。"

            return {
                "ok": True,
                "success": True,
                "enabled": bridge_info["enabled"],
                "installed": bridge_info["installed"],
                "prebuilt_ready": bridge_info["prebuilt_ready"],
                "ingame_bridge": bridge_info,
                "dirty_state": dirty_state,
                "message": msg,
            }

    def uninstall_ingame_ui(self, remove_config: bool = True, remove_appdata: bool = True) -> dict[str, Any]:
        from . import deployer

        with self._lock:
            res = deployer.uninstall_ingame_bridge(
                self.paths,
                remove_config=bool(remove_config),
                remove_appdata=bool(remove_appdata),
            )
            self._invalidate_mods_cache()
            mods, _, _, new_state = self.scan_bundle()
            dirty_state = self._compute_dirty(mods, new_state)
            self._sync_ingame_catalog(mods=mods, state=new_state, sync_to_game_dir=False)
            bridge_info = self.get_ingame_bridge_status(state=new_state)
            out = dict(res)
            out["enabled"] = bool(bridge_info.get("enabled", False))
            out["installed"] = bool(bridge_info.get("installed", False))
            out["prebuilt_ready"] = bool(bridge_info.get("prebuilt_ready", False))
            out["ingame_bridge"] = bridge_info
            out["dirty_state"] = dirty_state
            return out

    def scan_bundle(self) -> tuple[list[Any], list[Any], list[Any], dict[str, Any]]:
        from .conflicts import analyze_conflicts
        from .deployer import list_profiles, load_state
        from .scanner import scan_all_mods

        with self._lock:
            paths = self.paths
            state = load_state(paths)
            rules = self.load_rules()
            mods = scan_all_mods(paths, state, rules)
            self._cached_mods = list(mods)
            self._cached_mods_at = time.monotonic()
            settings_data = read_settings_for_conflicts(paths)
            conflicts = analyze_conflicts(mods, paths, rules, settings_data=settings_data)
            profiles = list_profiles(paths)

            data_dir = getattr(paths, "manager_data_dir", None)
            if data_dir and not (Path(data_dir) / "ingame_catalog.json").is_file():
                self._sync_ingame_catalog(mods=mods, state=state, rules=rules, sync_to_game_dir=False)

            return mods, conflicts, profiles, state

    def _split_conflicts(self, conflicts_plain: list[dict[str, Any]]) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
        overlaps: list[dict[str, Any]] = []
        issues: list[dict[str, Any]] = []
        for c in conflicts_plain:
            cat = str(c.get("category") or "").lower()
            sev = str(c.get("severity") or "").lower()
            if cat == "ugc_overlap" or sev == "overlap":
                overlaps.append(c)
            else:
                issues.append(c)
        return issues, overlaps

    def get_status(self) -> dict[str, Any]:
        from .paths import get_game_status

        with self._lock:
            game = get_game_status(self.paths)
            mods, conflicts, _, state = self.scan_bundle()
            mods_plain = _to_plain(mods)
            conflicts_plain = _to_plain(conflicts)
            dirty_state = self._compute_dirty(mods, state)
            active_profile = str(state.get("active_profile") or "默认方案")
            prefs = self.get_preferences()

            enabled_mods = sum(1 for m in mods_plain if m.get("enabled"))
            issues, overlaps = self._split_conflicts(conflicts_plain)
            severe_count = sum(
                1
                for c in issues
                if str(c.get("severity", "")).lower() in ("error", "critical", "fatal", "high")
            )
            overlap_mod_ids: set[str] = set()
            for ov in overlaps:
                for mid in ov.get("affected_mods") or []:
                    overlap_mod_ids.add(str(mid))

            return {
                "app_name": APP_NAME,
                "version": APP_VERSION,
                "active_profile": active_profile,
                "dirty_state": dirty_state,
                "preferences": prefs,
                "auto_backup_on_launch": prefs["auto_backup_on_launch"],
                "interop_rebuild_pending": bool(game.get("interop_rebuild_pending", False)),
                "interop_stale_reason": str(game.get("interop_stale_reason") or ""),
                "interop_stale_message": str(game.get("interop_stale_message") or ""),
                "ingame_bridge": self.get_ingame_bridge_status(game_status=game, state=state),
                "game": game,
                "gateway": self.gateway.get_status(),
                "summary": {
                    "total_mods": len(mods_plain),
                    "enabled_mods": enabled_mods,
                    "conflict_count": len(issues),
                    "issue_count": len(issues),
                    "error_count": len(issues),
                    "severe_count": severe_count,
                    "overlap_count": len(overlaps),
                    "overlap_mod_count": len(overlap_mod_ids),
                    "total_findings": len(conflicts_plain),
                },
            }

    def get_mods_payload(self) -> dict[str, Any]:
        with self._lock:
            mods, conflicts, profiles, state = self.scan_bundle()
            dirty_state = self._compute_dirty(mods, state)
            active_profile = str(state.get("active_profile") or "默认方案")
            return {
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "profiles": _to_plain(profiles),
                "active_profile": active_profile,
                "dirty_state": dirty_state,
            }

    def get_paths_info(self) -> dict[str, Any]:
        from .paths import get_game_status, load_path_overrides

        with self._lock:
            p = self.paths
            data_dir = getattr(p, "manager_data_dir", None)
            overrides = load_path_overrides(data_dir)
            prefs = self.get_preferences()
            return {
                "steam_root": str(p.steam_root) if getattr(p, "steam_root", None) else "",
                "game_dir": str(p.game_dir) if getattr(p, "game_dir", None) else "",
                "workshop_dir": str(p.workshop_dir) if getattr(p, "workshop_dir", None) else "",
                "appdata_dir": str(p.appdata_dir) if getattr(p, "appdata_dir", None) else "",
                "manager_data_dir": str(data_dir) if data_dir else "",
                "overrides": overrides,
                "preferences": prefs,
                "auto_backup_on_launch": prefs["auto_backup_on_launch"],
                "auto_install_bepinex": prefs["auto_install_bepinex"],
                "game": get_game_status(p),
            }

    def update_paths(self, payload: dict[str, Any]) -> dict[str, Any]:
        from .paths import detect_paths, save_path_overrides

        with self._lock:
            if "auto_backup_on_launch" in payload or "auto_install_bepinex" in payload:
                self.update_preferences(payload)

            if any(k in payload for k in ("steam_root", "game_dir", "workshop_dir", "appdata_dir")):
                data_dir = getattr(self.paths, "manager_data_dir", None)
                clean_overrides = save_path_overrides(payload, manager_data_dir=data_dir)
                detect_input = dict(clean_overrides)
                if data_dir is not None:
                    detect_input["manager_data_dir"] = str(data_dir)
                new_paths = detect_paths(detect_input, manager_data_dir=data_dir)
                self.paths = new_paths
                self._invalidate_mods_cache()

            info = self.get_paths_info()
            info["ok"] = True
            info["success"] = True
            return info

    def toggle_mod(self, mod_id: str, enabled: bool) -> dict[str, Any]:
        from .deployer import load_state, save_state

        mod_id = str(mod_id or "").strip()
        if not mod_id:
            raise ValueError("缺少 mod_id 参数")

        with self._lock:
            state = load_state(self.paths)
            enabled_map = state.get("enabled_mods")
            if isinstance(enabled_map, dict):
                enabled_map[mod_id] = bool(enabled)
            elif isinstance(enabled_map, list):
                s = set(enabled_map)
                if enabled:
                    s.add(mod_id)
                else:
                    s.discard(mod_id)
                state["enabled_mods"] = sorted(s)
            else:
                state["enabled_mods"] = {mod_id: bool(enabled)}

            if isinstance(state.get("mods"), dict):
                entry = state["mods"].get(mod_id)
                if isinstance(entry, dict):
                    entry["enabled"] = bool(enabled)
                else:
                    state["mods"][mod_id] = {"enabled": bool(enabled)}

            if isinstance(state.get("disabled_mods"), list):
                ds = set(state["disabled_mods"])
                if enabled:
                    ds.discard(mod_id)
                else:
                    ds.add(mod_id)
                state["disabled_mods"] = sorted(ds)

            save_state(self.paths, state)
            self._invalidate_mods_cache()
            mods, conflicts, _, new_state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=new_state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, new_state)
            return {
                "ok": True,
                "success": True,
                "mod_id": mod_id,
                "enabled": bool(enabled),
                "active_profile": str(new_state.get("active_profile") or "默认方案"),
                "dirty_state": dirty_state,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
            }

    def deploy(
        self,
        install_bepinex_if_missing: bool | None = None,
        donor_mod_path: str | None = None,
    ) -> dict[str, Any]:
        from .deployer import deploy_mods, ensure_bepinex_baseline
        from .paths import get_game_status

        with self._lock:
            if install_bepinex_if_missing is None:
                install_flag = self.get_preferences()["auto_install_bepinex"]
            else:
                install_flag = bool(install_bepinex_if_missing)

            mods, _, _, state = self.scan_bundle()
            baseline_res = None
            game_status = get_game_status(self.paths)
            any_code_enabled = any(
                bool(state.get("enabled_mods", {}).get(m.id, m.enabled))
                for m in mods
                if getattr(m, "mod_type", "") in ("bepinex_mirror", "bepinex_zip", "bepinex_direct", "bepinex_payload")
            )
            if install_flag and not game_status.get("bepinex_installed") and (any_code_enabled or donor_mod_path):
                baseline_res = _to_plain(
                    ensure_bepinex_baseline(self.paths, donor_mod_path=donor_mod_path, mods=mods)
                )

            raw_res = deploy_mods(
                self.paths,
                mods,
                state,
                install_bepinex_if_missing=install_flag,
            )
            result = _to_plain(raw_res)
            self._invalidate_mods_cache()
            new_mods, new_conflicts, _, new_state = self.scan_bundle()
            self._sync_ingame_catalog(
                mods=new_mods,
                state=new_state,
                sync_to_game_dir=bool(isinstance(result, dict) and result.get("success", False)),
            )
            dirty_state = self._compute_dirty(new_mods, new_state)

            if isinstance(result, dict):
                if baseline_res is not None:
                    result["bepinex_baseline"] = baseline_res
                    if baseline_res.get("success"):
                        result["bepinex_installed"] = True
                result.setdefault("ok", bool(result.get("success", True)))
                result["game"] = get_game_status(self.paths)
                result["mods"] = _to_plain(new_mods)
                result["conflicts"] = _to_plain(new_conflicts)
                result["dirty_state"] = dirty_state
                result["active_profile"] = str(new_state.get("active_profile") or "默认方案")
                return result
            return {
                "ok": True,
                "success": True,
                "result": result,
                "bepinex_baseline": baseline_res,
                "game": get_game_status(self.paths),
                "mods": _to_plain(new_mods),
                "conflicts": _to_plain(new_conflicts),
                "dirty_state": dirty_state,
            }

    def rescue_vanilla(self) -> dict[str, Any]:
        from .deployer import rescue_to_vanilla
        from .paths import get_game_status

        with self._lock:
            res = _to_plain(rescue_to_vanilla(self.paths))
            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            dirty_state = self._compute_dirty(mods, state)
            if isinstance(res, dict):
                res.setdefault("ok", bool(res.get("success", True)))
                res["game"] = get_game_status(self.paths)
                res["mods"] = _to_plain(mods)
                res["conflicts"] = _to_plain(conflicts)
                res["dirty_state"] = dirty_state
                return res
            return {
                "ok": True,
                "success": True,
                "result": res,
                "game": get_game_status(self.paths),
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    def clean_interop(self) -> dict[str, Any]:
        from . import deployer
        from .paths import get_game_status

        with self._lock:
            if hasattr(deployer, "clean_interop") and callable(deployer.clean_interop):
                res = _to_plain(deployer.clean_interop(self.paths))
                if isinstance(res, dict):
                    res.setdefault("ok", bool(res.get("success", True)))
                    res["game"] = get_game_status(self.paths)
                    _, conflicts, _, _ = self.scan_bundle()
                    res["conflicts"] = _to_plain(conflicts)
                    return res

            game_dir = getattr(self.paths, "game_dir", None)
            if not game_dir or not Path(game_dir).exists():
                return {
                    "ok": False,
                    "success": False,
                    "removed": False,
                    "message": "未找到游戏安装目录，无法清理 BepInEx/interop。",
                    "game": get_game_status(self.paths),
                }

            if _is_game_running(Path(game_dir)):
                return {
                    "ok": False,
                    "success": False,
                    "removed": False,
                    "message": "检测到 WorldApart.exe 正在运行，请先关闭游戏后再清理 interop 缓存。",
                    "game": get_game_status(self.paths),
                }

            interop_dir = Path(game_dir) / "BepInEx" / "interop"
            if not interop_dir.exists():
                return {
                    "ok": True,
                    "success": True,
                    "removed": False,
                    "message": "BepInEx/interop 目录不存在，无需清理。",
                    "game": get_game_status(self.paths),
                }

            shutil.rmtree(interop_dir)
            return {
                "ok": True,
                "success": True,
                "removed": True,
                "message": "已安全清理 BepInEx/interop 缓存，下次启动游戏时 BepInEx 将自动重新生成。",
                "game": get_game_status(self.paths),
            }

    # ------------------------------------------------------------------
    # Profiles
    # ------------------------------------------------------------------
    def save_profile(self, name: str, enabled_ids: list[str] | None = None, description: str = "") -> dict[str, Any]:
        from .deployer import list_profiles, load_state, save_profile, save_state

        clean_name = str(name or "").strip()
        if not clean_name:
            raise ValueError("配置方案名称不能为空")

        with self._lock:
            mods, _, _, _ = self.scan_bundle()
            if enabled_ids is None:
                enabled_ids = [str(m["id"]) for m in _to_plain(mods) if m.get("enabled")]
            res = save_profile(self.paths, clean_name, list(enabled_ids), description=description)
            state = load_state(self.paths)
            state["active_profile"] = clean_name
            save_state(self.paths, state)
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            profiles = _to_plain(list_profiles(self.paths))
            return {
                "ok": True,
                "success": True,
                "active_profile": clean_name,
                "profile": _to_plain(res),
                "profiles": profiles,
            }

    def apply_profile(self, name: str) -> dict[str, Any]:
        from .deployer import apply_profile

        clean_name = str(name or "").strip()
        if not clean_name:
            raise ValueError("配置方案名称不能为空")

        with self._lock:
            res = apply_profile(self.paths, clean_name)
            self._invalidate_mods_cache()
            mods, conflicts, profiles, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, state)
            return {
                "ok": True,
                "success": True,
                "active_profile": str(state.get("active_profile") or clean_name),
                "dirty_state": dirty_state,
                "result": _to_plain(res),
                "profiles": _to_plain(profiles),
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
            }

    def delete_profile(self, name: str) -> dict[str, Any]:
        from . import deployer
        from .deployer import list_profiles, load_state, save_state

        clean_name = str(name or "").strip()
        if not clean_name:
            raise ValueError("配置方案名称不能为空")

        with self._lock:
            if hasattr(deployer, "delete_profile") and callable(deployer.delete_profile):
                res = deployer.delete_profile(self.paths, clean_name)
                if isinstance(res, dict) and res.get("success") is False:
                    raise ValueError(str(res.get("message") or f"无法删除方案「{clean_name}」"))
            else:
                state = load_state(self.paths)
                profiles = state.get("profiles")
                if isinstance(profiles, dict):
                    profiles.pop(clean_name, None)
                elif isinstance(profiles, list):
                    state["profiles"] = [
                        p for p in profiles
                        if not (isinstance(p, dict) and p.get("name") == clean_name)
                    ]
                save_state(self.paths, state)

            state_after = load_state(self.paths)
            self._sync_ingame_catalog(state=state_after, sync_to_game_dir=False)
            return {
                "ok": True,
                "success": True,
                "deleted": clean_name,
                "active_profile": str(state_after.get("active_profile") or "默认方案"),
                "profiles": _to_plain(list_profiles(self.paths)),
            }

    # ------------------------------------------------------------------
    # Media, README, & Native UGC Priority / Per-Character Winner
    # ------------------------------------------------------------------
    def get_media(self, scope: str, mod_id: str, target: str | None = None) -> tuple[bytes, str]:
        from . import scanner

        clean_scope = str(scope or "").strip()
        clean_mod_id = str(mod_id or "").strip()
        clean_target = str(target).strip() if target is not None and str(target).strip() else None

        if clean_scope not in ("mod_cover", "npc_portrait"):
            raise ValueError(f"无效的媒体类型: {clean_scope}")
        if not clean_mod_id:
            raise ValueError("缺少 mod_id 参数")
        if ".." in clean_mod_id or "/" in clean_mod_id.replace("installed:", "") or "\\" in clean_mod_id:
            raise PermissionDeniedError("禁止越界访问媒体路径")
        if _has_traversal_segment(clean_target):
            raise PermissionDeniedError("禁止越界访问媒体路径")

        if not hasattr(scanner, "resolve_media_bytes"):
            raise ResourceNotFoundError("媒体服务暂不可用")

        mods = self._get_mods_fast(max_age=3.0)
        resolved = scanner.resolve_media_bytes(
            self.paths,
            mods,
            clean_scope,
            clean_mod_id,
            target=clean_target,
        )
        if resolved is None:
            # Retry once with fresh scan in case a mod was just imported
            self._invalidate_mods_cache()
            mods = self._get_mods_fast(max_age=0.0)
            resolved = scanner.resolve_media_bytes(
                self.paths,
                mods,
                clean_scope,
                clean_mod_id,
                target=clean_target,
            )
        if resolved is None:
            raise ResourceNotFoundError("未找到对应的预览图像")
        return resolved

    def get_mod_readme(self, mod_id: str) -> dict[str, Any]:
        from . import scanner

        clean_id = str(mod_id or "").strip()
        if not clean_id:
            raise ValueError("缺少 mod_id 参数")

        mods = self._get_mods_fast(max_age=2.0)
        target_mod = next(
            (m for m in mods if getattr(m, "id", "") == clean_id or getattr(m, "workshop_id", "") == clean_id),
            None,
        )
        if target_mod is None:
            self._invalidate_mods_cache()
            mods = self._get_mods_fast(max_age=0.0)
            target_mod = next(
                (m for m in mods if getattr(m, "id", "") == clean_id or getattr(m, "workshop_id", "") == clean_id),
                None,
            )
        if target_mod is None:
            raise ResourceNotFoundError(f"未找到模组: {clean_id}")

        if hasattr(scanner, "read_mod_readme") and callable(scanner.read_mod_readme):
            res = _to_plain(scanner.read_mod_readme(target_mod))
            if isinstance(res, dict):
                res.setdefault("ok", True)
                res.setdefault("mod_id", target_mod.id)
                return res
        return {"ok": False, "mod_id": target_mod.id, "filename": "", "content": ""}

    def get_ugc_overlaps_payload(self) -> dict[str, Any]:
        from . import scanner

        with self._lock:
            mods, _, _, state = self.scan_bundle()
            rules = self.load_rules()
            dirty_state = self._compute_dirty(mods, state)
            if hasattr(scanner, "get_ugc_overlaps") and callable(scanner.get_ugc_overlaps):
                bundle = _to_plain(scanner.get_ugc_overlaps(mods, state, rules))
            else:
                bundle = {"ok": True, "priority_order": [], "per_npc_overrides": {}, "overlaps": []}
            bundle["ok"] = True
            bundle["dirty_state"] = dirty_state
            return bundle

    def update_ugc_priority(self, priority_order: list[str]) -> dict[str, Any]:
        from . import deployer, scanner

        if not isinstance(priority_order, list):
            raise ValueError("priority_order 必须是模组 ID 数组")

        with self._lock:
            deployer.set_ugc_priority(self.paths, [str(x) for x in priority_order if str(x).strip()])
            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            rules = self.load_rules()
            self._sync_ingame_catalog(mods=mods, state=state, rules=rules, sync_to_game_dir=False)
            overlaps_bundle = _to_plain(scanner.get_ugc_overlaps(mods, state, rules))
            dirty_state = self._compute_dirty(mods, state)
            return {
                "ok": True,
                "success": True,
                "priority_order": overlaps_bundle.get("priority_order", []),
                "per_npc_overrides": overlaps_bundle.get("per_npc_overrides", {}),
                "overlaps": overlaps_bundle.get("overlaps", []),
                "ugc_overlaps": overlaps_bundle,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    def update_ugc_winner(self, target_key: str, winner_mod_id: str | None) -> dict[str, Any]:
        from . import deployer, scanner

        clean_target = str(target_key or "").strip()
        if not clean_target:
            raise ValueError("缺少 target_key 参数")
        clean_winner = str(winner_mod_id).strip() if winner_mod_id not in (None, "") else None

        with self._lock:
            deployer.set_ugc_winner(self.paths, clean_target, clean_winner)
            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            rules = self.load_rules()
            self._sync_ingame_catalog(mods=mods, state=state, rules=rules, sync_to_game_dir=False)
            overlaps_bundle = _to_plain(scanner.get_ugc_overlaps(mods, state, rules))
            dirty_state = self._compute_dirty(mods, state)
            return {
                "ok": True,
                "success": True,
                "target_key": clean_target,
                "winner_mod_id": clean_winner,
                "priority_order": overlaps_bundle.get("priority_order", []),
                "per_npc_overrides": overlaps_bundle.get("per_npc_overrides", {}),
                "overlaps": overlaps_bundle.get("overlaps", []),
                "ugc_overlaps": overlaps_bundle,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    # ------------------------------------------------------------------
    # BepInEx .cfg Visual Config Editor
    # ------------------------------------------------------------------
    def list_configs(self, mod_id: str | None = None) -> dict[str, Any]:
        from .config_editor import list_config_files

        with self._lock:
            mods = self._get_mods_fast(max_age=2.0)
            clean_mod = str(mod_id).strip() if mod_id and str(mod_id).strip() else None
            files = list_config_files(self.paths, mods=mods, mod_id=clean_mod)
            return {"ok": True, "files": _to_plain(files)}

    def get_config_detail(self, file_name: str, mod_id: str | None = None) -> dict[str, Any]:
        from .config_editor import read_config_detail

        clean_file = str(file_name or "").strip()
        if not clean_file:
            raise ValueError("缺少配置文件名参数 file")
        if ".." in clean_file or "/" in clean_file or "\\" in clean_file:
            raise PermissionDeniedError("禁止跨目录读取配置文件")

        with self._lock:
            mods = self._get_mods_fast(max_age=2.0)
            clean_mod = str(mod_id).strip() if mod_id and str(mod_id).strip() else None
            detail = _to_plain(read_config_detail(self.paths, clean_file, mods=mods, mod_id=clean_mod))
            if isinstance(detail, dict):
                if detail.get("ok") is False and detail.get("not_found"):
                    raise ResourceNotFoundError(str(detail.get("error") or f"未找到配置文件: {clean_file}"))
                detail.setdefault("ok", True)
                return detail
            return {"ok": True, "detail": detail}

    def update_config(self, file_name: str, updates: list[dict[str, Any]], mod_id: str | None = None) -> dict[str, Any]:
        from .config_editor import read_config_detail, update_config_values

        clean_file = str(file_name or "").strip()
        if not clean_file:
            raise ValueError("缺少配置文件名参数 file")
        if ".." in clean_file or "/" in clean_file or "\\" in clean_file:
            raise PermissionDeniedError("禁止跨目录写入配置文件")
        if not isinstance(updates, list):
            raise ValueError("updates 必须是配置项数组")

        with self._lock:
            upd_res = _to_plain(update_config_values(self.paths, clean_file, updates))
            if isinstance(upd_res, dict) and upd_res.get("ok") is False:
                raise ValueError(str(upd_res.get("message") or upd_res.get("error") or "保存配置失败"))
            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            clean_mod = str(mod_id).strip() if mod_id and str(mod_id).strip() else None
            detail = _to_plain(read_config_detail(self.paths, clean_file, mods=mods, mod_id=clean_mod))
            dirty_state = self._compute_dirty(mods, state)
            msg = (
                str(upd_res.get("message"))
                if isinstance(upd_res, dict) and upd_res.get("message")
                else f"已保存配置文件 {clean_file}"
            )
            return {
                "ok": True,
                "success": True,
                "message": msg,
                "file": clean_file,
                "update_result": upd_res,
                "detail": detail,
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    # ------------------------------------------------------------------
    # 1-Click Conflict Auto-Fix
    # ------------------------------------------------------------------
    def fix_conflict(self, payload: dict[str, Any]) -> dict[str, Any]:
        from . import deployer

        conflict_id = str(payload.get("conflict_id") or "").strip()
        fix_id = str(payload.get("fix_id") or "").strip()
        explicit_params = payload.get("params") if isinstance(payload.get("params"), dict) else None
        explicit_kind = str(payload.get("kind") or "").strip()

        if not conflict_id and not fix_id:
            raise ValueError("缺少 conflict_id 或 fix_id 参数")

        with self._lock:
            # Inspect current conflicts to hydrate kind/params if caller omitted them
            _, current_conflicts, _, _ = self.scan_bundle()
            matched_fix: dict[str, Any] = {}
            for item in _to_plain(current_conflicts):
                if conflict_id and item.get("id") != conflict_id:
                    continue
                candidates_list: list[dict[str, Any]] = []
                for list_key in ("auto_fixes", "auto_fix_options"):
                    opts = item.get(list_key)
                    if isinstance(opts, list):
                        candidates_list.extend(o for o in opts if isinstance(o, dict))
                af = item.get("auto_fix")
                if isinstance(af, dict) and af not in candidates_list:
                    candidates_list.insert(0, af)

                if fix_id:
                    hit = next((o for o in candidates_list if o.get("fix_id") == fix_id), None)
                    if hit is not None:
                        matched_fix = hit
                        if not conflict_id:
                            conflict_id = str(item.get("id") or "")
                        break
                elif conflict_id and item.get("id") == conflict_id and candidates_list:
                    matched_fix = candidates_list[0]
                    break

            kind = explicit_kind or str(matched_fix.get("kind") or "")
            resolved_fix_id = fix_id or str(matched_fix.get("fix_id") or kind)
            params = explicit_params if explicit_params is not None else (
                matched_fix.get("params") if isinstance(matched_fix.get("params"), dict) else {}
            )

            extra_fix_fields: dict[str, Any] = {}
            is_ai_sync = (
                kind == "sync_ai_gateway"
                or resolved_fix_id in ("sync_ai_gateway", "fix_ai_url_whitespace")
                or conflict_id == "ai_url_whitespace"
            )
            if is_ai_sync:
                gw_url = self.gateway.get_status()["listen_url"]
                current_s = read_settings(self.paths)
                target_url = current_s["url_trimmed"] or gw_url
                sync_to_local_gateway(self.paths, gateway_url=target_url)
                ok_bool = True
                msg = "已自动清除 AI 接口地址首尾空格并保存。"
                extra_fix_fields["kind"] = "sync_ai_gateway"
            else:
                if kind == "subscribe_workshop":
                    raw_wid = str(params.get("workshop_id") or "").strip()
                    if not raw_wid.isdigit():
                        raise ValueError("无效的创意工坊 ID（必须为纯数字），已拒绝订阅链接构造。")
                    params = {
                        **params,
                        "workshop_id": raw_wid,
                        "url": f"https://steamcommunity.com/sharedfiles/filedetails/?id={raw_wid}",
                    }
                call_params = dict(params)
                if kind and not call_params.get("kind"):
                    call_params["kind"] = kind
                res = _to_plain(
                    deployer.apply_conflict_fix(
                        self.paths,
                        conflict_id,
                        resolved_fix_id,
                        params=call_params,
                    )
                )
                if isinstance(res, dict):
                    ok_bool = bool(res.get("ok", res.get("success", True)))
                    msg = str(res.get("message") or ("已应用自动修复" if ok_bool else "自动修复未成功"))
                    res_kind = str(res.get("kind") or kind or "")
                    if res_kind:
                        extra_fix_fields["kind"] = res_kind
                    if res.get("fix_id") or resolved_fix_id:
                        extra_fix_fields["fix_id"] = str(res.get("fix_id") or resolved_fix_id)
                    if res_kind == "subscribe_workshop":
                        wid_val = str(res.get("workshop_id") or params.get("workshop_id") or "").strip()
                        if not wid_val.isdigit():
                            raise ValueError("无效的创意工坊 ID（必须为纯数字）。")
                        extra_fix_fields["workshop_id"] = wid_val
                        extra_fix_fields["url"] = f"https://steamcommunity.com/sharedfiles/filedetails/?id={wid_val}"
                        extra_fix_fields["steam_url"] = f"steam://url/CommunityFilePage/{wid_val}"
                        if res.get("name") or params.get("name"):
                            extra_fix_fields["name"] = str(res.get("name") or params.get("name"))
                    else:
                        for copy_key in ("workshop_id", "url", "steam_url", "mod_id", "enabled_mod_ids", "name", "requires_restart"):
                            if copy_key in res and res[copy_key] is not None:
                                extra_fix_fields[copy_key] = res[copy_key]
                else:
                    ok_bool = True
                    msg = "已应用自动修复"

            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, state)
            status = self.get_status()
            return {
                "ok": ok_bool,
                "success": ok_bool,
                "message": msg,
                **extra_fix_fields,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "status": status,
                "dirty_state": dirty_state,
            }

    # ------------------------------------------------------------------
    # Local .zip Mod Import & Delete
    # ------------------------------------------------------------------
    def import_mod_zip(self, filename: str, raw_bytes: bytes) -> dict[str, Any]:
        from .deployer import import_local_mod_zip

        clean_name = Path(str(filename or "local_mod.zip").strip()).name or "local_mod.zip"
        if not raw_bytes:
            raise ValueError("上传的模组压缩包为空")
        if len(raw_bytes) > MAX_IMPORT_BYTES:
            raise ValueError("上传压缩包超过 1.5 GB 上限")

        with self._lock:
            res = _to_plain(import_local_mod_zip(self.paths, clean_name, raw_bytes))
            if isinstance(res, dict) and res.get("ok") is False or (isinstance(res, dict) and res.get("success") is False):
                raise ValueError(str(res.get("message") or res.get("error") or "导入本地模组失败"))

            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, state)
            mod_id = res.get("mod_id") if isinstance(res, dict) else None
            msg = (
                str(res.get("message"))
                if isinstance(res, dict) and res.get("message")
                else f"已成功导入本地模组 {clean_name}"
            )
            return {
                "ok": True,
                "success": True,
                "mod_id": mod_id,
                "import_result": res,
                "message": msg,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    def delete_mod(self, mod_id: str) -> dict[str, Any]:
        from .deployer import delete_local_mod

        clean_id = str(mod_id or "").strip()
        if not clean_id:
            raise ValueError("缺少 mod_id 参数")

        with self._lock:
            res = _to_plain(delete_local_mod(self.paths, clean_id))
            if isinstance(res, dict) and (res.get("ok") is False or res.get("success") is False):
                raise ValueError(str(res.get("message") or res.get("error") or f"无法移除模组: {clean_id}"))

            self._invalidate_mods_cache()
            mods, conflicts, _, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, state)
            msg = (
                str(res.get("message"))
                if isinstance(res, dict) and res.get("message")
                else f"已移除本地模组 {clean_id}"
            )
            return {
                "ok": True,
                "success": True,
                "deleted": clean_id,
                "message": msg,
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    # ------------------------------------------------------------------
    # Whitelisted Companion Launcher (/api/tools/open)
    # ------------------------------------------------------------------
    def _allowed_fs_roots(self, mods: list[Any]) -> list[Path]:
        roots: list[Path] = []
        for attr in ("game_dir", "appdata_dir", "workshop_dir", "manager_data_dir"):
            val = getattr(self.paths, attr, None)
            if val:
                try:
                    roots.append(Path(val).resolve())
                except OSError:
                    pass
        for m in mods:
            sp = getattr(m, "source_path", None)
            if sp:
                try:
                    p = Path(sp).resolve()
                    roots.append(p if p.is_dir() else p.parent)
                except OSError:
                    pass
        return roots

    @staticmethod
    def _is_within_roots(candidate: Path, roots: list[Path]) -> bool:
        try:
            resolved = candidate.resolve()
        except OSError:
            return False
        for root in roots:
            if resolved == root or resolved.is_relative_to(root):
                return True
        return False

    def open_companion_tool(self, payload: dict[str, Any]) -> dict[str, Any]:
        action = str(payload.get("action") or payload.get("kind") or "").strip().lower()
        mod_id = str(payload.get("mod_id") or "").strip()
        target = str(payload.get("target") or "").strip()
        url = str(payload.get("url") or "").strip()
        dry_run = bool(payload.get("dry_run", False))

        if action not in ("open_folder", "open_exe", "open_workshop", "open_url"):
            raise ValueError(f"不支持的打开动作: {action}")

        mods = self._get_mods_fast(max_age=2.0)
        mod_obj = next(
            (m for m in mods if getattr(m, "id", "") == mod_id or getattr(m, "workshop_id", "") == mod_id),
            None,
        ) if mod_id else None

        if action == "open_workshop":
            uri = url
            if not uri and mod_obj and getattr(mod_obj, "workshop_id", None):
                uri = f"steam://url/CommunityFilePage/{mod_obj.workshop_id}"
            elif not uri and target.isdigit():
                uri = f"steam://url/CommunityFilePage/{target}"
            elif not uri and mod_id.isdigit():
                uri = f"steam://url/CommunityFilePage/{mod_id}"

            if not uri or not _WORKSHOP_URL_RE.match(uri):
                raise PermissionDeniedError("仅允许打开合法的 Steam 创意工坊页面链接")

            if not dry_run:
                if sys.platform == "win32":
                    os.startfile(uri)  # type: ignore[attr-defined]
                else:
                    webbrowser.open(uri)
            return {"ok": True, "success": True, "action": action, "target": uri, "message": "已打开创意工坊页面。"}

        if action == "open_url":
            target_url = url or target
            parsed = urllib.parse.urlparse(target_url)
            host = (parsed.hostname or "").lower()
            if parsed.scheme not in ("http", "https") or host not in ("127.0.0.1", "localhost") or not parsed.port:
                raise PermissionDeniedError("仅允许打开本地回环地址 (127.0.0.1 / localhost) 的模组控制台")

            reachable = _is_port_reachable("127.0.0.1", parsed.port)
            if not dry_run and reachable:
                webbrowser.open(target_url)
            elif not dry_run and not reachable:
                return {
                    "ok": False,
                    "success": False,
                    "action": action,
                    "target": target_url,
                    "port_reachable": False,
                    "message": f"本地端口 {parsed.port} 当前尚未监听，请先启动游戏加载该模组后再打开控制台。",
                }
            return {
                "ok": True,
                "success": True,
                "action": action,
                "target": target_url,
                "port_reachable": reachable,
                "message": f"已打开本地控制台 {target_url}",
            }

        roots = self._allowed_fs_roots(mods)

        if action == "open_folder":
            folder_path: Path | None = None
            if target in ("", "source_path") and mod_obj is not None and getattr(mod_obj, "source_path", ""):
                sp = Path(mod_obj.source_path)
                folder_path = sp if sp.is_dir() else sp.parent
            elif target == "game_dir" and getattr(self.paths, "game_dir", None):
                folder_path = Path(self.paths.game_dir)
            elif target == "appdata_dir" and getattr(self.paths, "appdata_dir", None):
                folder_path = Path(self.paths.appdata_dir)
            elif target == "backups_dir" and getattr(self.paths, "manager_data_dir", None):
                folder_path = Path(self.paths.manager_data_dir) / "backups"
                folder_path.mkdir(parents=True, exist_ok=True)
            elif target == "config_dir" and getattr(self.paths, "game_dir", None):
                folder_path = Path(self.paths.game_dir) / "BepInEx" / "config"
            elif target:
                cand = Path(target)
                if not cand.is_absolute() and mod_obj is not None and getattr(mod_obj, "source_path", ""):
                    base_sp = Path(mod_obj.source_path)
                    cand = (base_sp if base_sp.is_dir() else base_sp.parent) / target
                folder_path = cand

            if folder_path is None:
                raise ResourceNotFoundError("未找到要打开的目录")
            if not self._is_within_roots(folder_path, roots):
                raise PermissionDeniedError("禁止打开白名单范围以外的系统目录")
            resolved_dir = folder_path.resolve()
            if resolved_dir.is_file():
                resolved_dir = resolved_dir.parent
            if not resolved_dir.is_dir():
                raise ResourceNotFoundError(f"目录不存在: {resolved_dir}")

            if not dry_run and sys.platform == "win32":
                os.startfile(str(resolved_dir))  # type: ignore[attr-defined]
            return {
                "ok": True,
                "success": True,
                "action": action,
                "target": str(resolved_dir),
                "message": f"已在资源管理器中打开目录：{resolved_dir.name}",
            }

        # action == "open_exe"
        if not target:
            raise ValueError("缺少要启动的程序路径 target")
        raw_t = Path(target)
        if ".." in raw_t.parts:
            raise PermissionDeniedError("禁止在程序路径中包含越界上级目录 (..)")

        candidates: list[Path] = []
        if raw_t.is_absolute():
            candidates.append(raw_t)
        else:
            data_dir = getattr(self.paths, "manager_data_dir", None)
            if data_dir and mod_id:
                safe_mid = mod_id.replace(":", "_")
                candidates.append(Path(data_dir) / "tools" / safe_mid / raw_t)
                if safe_mid != mod_id:
                    candidates.append(Path(data_dir) / "tools" / mod_id / raw_t)
            if mod_obj is not None and getattr(mod_obj, "id", ""):
                if data_dir:
                    safe_obj_id = str(mod_obj.id).replace(":", "_")
                    candidates.append(Path(data_dir) / "tools" / safe_obj_id / raw_t)
            if getattr(self.paths, "game_dir", None):
                candidates.append(Path(self.paths.game_dir) / raw_t)
            if mod_obj is not None and getattr(mod_obj, "source_path", ""):
                sp = Path(mod_obj.source_path)
                candidates.append((sp if sp.is_dir() else sp.parent) / raw_t)

        # Validate security rules before checking existence
        if raw_t.suffix.lower() != ".exe":
            raise PermissionDeniedError("仅允许启动受信任的桌面 .exe 辅助工具（禁止执行脚本文件）")
        if raw_t.name.lower() in _HEADLESS_EXE_BLACKLIST:
            raise PermissionDeniedError(f"{raw_t.name} 为插件后台推理子进程，无需也不能手动直接启动")

        valid_scoped_candidates = [c for c in candidates if self._is_within_roots(c, roots)]
        if not valid_scoped_candidates:
            raise PermissionDeniedError("禁止启动白名单目录之外的可执行程序")

        existing_exe = next((c.resolve() for c in valid_scoped_candidates if c.is_file()), None)
        if existing_exe is None:
            return {
                "ok": False,
                "success": False,
                "action": action,
                "target": str(valid_scoped_candidates[0]),
                "message": "该附属工具尚未解压到磁盘，请先点击顶部「应用变更」完成部署后再启动。",
            }

        if existing_exe.name.lower() in _HEADLESS_EXE_BLACKLIST or existing_exe.suffix.lower() != ".exe":
            raise PermissionDeniedError("目标程序不在允许手动启动的桌面工具范围内")

        if not dry_run:
            cwd = (
                Path(self.paths.game_dir)
                if existing_exe.name == "诊断.exe" and getattr(self.paths, "game_dir", None) and Path(self.paths.game_dir).is_dir()
                else existing_exe.parent
            )
            subprocess.Popen([str(existing_exe)], cwd=str(cwd))

        return {
            "ok": True,
            "success": True,
            "action": action,
            "target": str(existing_exe),
            "message": f"已启动辅助工具：{existing_exe.name}",
        }

    # ------------------------------------------------------------------
    # Steam Workshop Online Browse, Details, & SSRF-Guarded Thumbnails
    # ------------------------------------------------------------------
    def browse_steam_workshop(
        self,
        *,
        sort: str = "trend",
        category: str = "all",
        query_text: str = "",
        page: int = 1,
        days: int = 7,
    ) -> dict[str, Any]:
        from .workshop_browser import browse_workshop

        res = _to_plain(
            browse_workshop(
                self.paths,
                sort=str(sort or "trend").strip().lower(),
                category=str(category or "all").strip().lower(),
                query=str(query_text or "").strip(),
                page=max(1, int(page)),
                days=max(1, int(days)),
                opener=self.workshop_opener,
            )
        )
        if isinstance(res, dict):
            res.setdefault("ok", True)
            items = res.get("items")
            if isinstance(items, list):
                for item in items:
                    if isinstance(item, dict):
                        p_url = str(item.get("preview_url") or "").strip()
                        if p_url and "thumb_proxy_url" not in item:
                            item["thumb_proxy_url"] = f"/api/workshop/thumb?url={urllib.parse.quote(p_url, safe='')}"
                        elif not p_url and item.get("thumb_proxy_url") and "local_cover_url" not in item:
                            item["local_cover_url"] = item["thumb_proxy_url"]
            return res
        return {"ok": True, "items": []}

    def get_steam_workshop_details(self, raw_id_params: list[str]) -> dict[str, Any]:
        from .workshop_browser import get_workshop_details

        file_ids: list[str] = []
        seen: set[str] = set()
        for chunk in raw_id_params:
            for tok in str(chunk or "").split(","):
                clean = tok.strip()
                if not clean:
                    continue
                if not clean.isdigit():
                    raise ValueError(f"无效的创意工坊条目 ID: {clean}")
                if clean not in seen:
                    seen.add(clean)
                    file_ids.append(clean)
                if len(file_ids) >= 50:
                    break

        if not file_ids:
            raise ValueError("缺少有效的创意工坊条目 ID 参数 ids")

        res = _to_plain(get_workshop_details(file_ids, opener=self.workshop_opener, paths=self.paths))
        if isinstance(res, dict):
            res.setdefault("ok", True)
            return res
        return {"ok": True, "items": res}

    def get_steam_workshop_thumb(self, url: str) -> tuple[bytes, str]:
        from .workshop_browser import fetch_workshop_thumbnail

        clean_url = str(url or "").strip()
        if not clean_url:
            raise ValueError("缺少缩略图 url 参数")

        parsed_u = urllib.parse.urlparse(clean_url)
        host_low = (parsed_u.hostname or "").lower()
        if (
            parsed_u.scheme.lower() != "https"
            or host_low not in _ALLOWED_WORKSHOP_THUMB_HOSTS
            or parsed_u.username
            or parsed_u.password
            or parsed_u.port not in (None, 443)
        ):
            raise PermissionDeniedError("非法的缩略图来源域名（仅允许 Steam 官方图片 CDN）")

        try:
            fetched = fetch_workshop_thumbnail(clean_url, opener=self.workshop_opener)
        except PermissionError as exc:
            raise PermissionDeniedError(str(exc)) from exc
        except ValueError as exc:
            raise PermissionDeniedError(str(exc)) from exc

        if fetched is None:
            raise ResourceNotFoundError("未能获取创意工坊缩略图")
        return fetched

    # ------------------------------------------------------------------
    # Save & Config Snapshots (/api/backups/*)
    # ------------------------------------------------------------------
    def get_backups_payload(self) -> dict[str, Any]:
        from .backups import list_backups

        with self._lock:
            items = _to_plain(list_backups(self.paths))
            prefs = self.get_preferences()
            return {
                "ok": True,
                "backups": items,
                "auto_backup_on_launch": prefs["auto_backup_on_launch"],
            }

    def create_backup_snapshot(self, payload: dict[str, Any]) -> dict[str, Any]:
        from .backups import create_backup, list_backups
        from .deployer import load_state

        with self._lock:
            if "auto_backup_on_launch" in payload:
                self.update_preferences(payload)
                # Allow pure preference toggle when only_prefs=True
                if payload.get("only_prefs"):
                    return {
                        "ok": True,
                        "success": True,
                        "backups": _to_plain(list_backups(self.paths)),
                        "auto_backup_on_launch": self.get_preferences()["auto_backup_on_launch"],
                    }

            note = str(payload.get("note") or "").strip()
            auto_created = bool(payload.get("auto_created", False))
            state = load_state(self.paths)
            profile_name = str(payload.get("profile_name") or state.get("active_profile") or "默认方案")

            res = _to_plain(
                create_backup(
                    self.paths,
                    note=note,
                    profile_name=profile_name,
                    auto_created=auto_created,
                )
            )
            if isinstance(res, dict) and (res.get("ok") is False or res.get("success") is False):
                raise ValueError(str(res.get("message") or res.get("error") or "创建存档备份失败"))

            backup_meta = res.get("backup", res) if isinstance(res, dict) else res
            return {
                "ok": True,
                "success": True,
                "backup": backup_meta,
                "message": (res.get("message") if isinstance(res, dict) and res.get("message") else "已创建存档与配置备份快照。"),
                "backups": _to_plain(list_backups(self.paths)),
                "auto_backup_on_launch": self.get_preferences()["auto_backup_on_launch"],
            }

    def restore_backup_snapshot(self, backup_id: str) -> dict[str, Any]:
        from .backups import list_backups, restore_backup

        clean_id = str(backup_id or "").strip()
        if not clean_id:
            raise ValueError("缺少 backup_id 参数")
        if ".." in clean_id or "/" in clean_id or "\\" in clean_id:
            raise PermissionDeniedError("非法的备份 ID")

        with self._lock:
            res = _to_plain(restore_backup(self.paths, clean_id))
            if isinstance(res, dict) and (res.get("ok") is False or res.get("success") is False):
                raise ValueError(str(res.get("message") or res.get("error") or "恢复备份失败"))

            self._invalidate_mods_cache()
            return {
                "ok": True,
                "success": True,
                "result": res,
                "message": (res.get("message") if isinstance(res, dict) and res.get("message") else "已成功恢复存档与配置快照。"),
                "backups": _to_plain(list_backups(self.paths)),
            }

    def delete_backup_snapshot(self, backup_id: str) -> dict[str, Any]:
        from .backups import delete_backup, list_backups

        clean_id = str(backup_id or "").strip()
        if not clean_id:
            raise ValueError("缺少 backup_id 参数")
        if ".." in clean_id or "/" in clean_id or "\\" in clean_id:
            raise PermissionDeniedError("非法的备份 ID")

        with self._lock:
            res = _to_plain(delete_backup(self.paths, clean_id))
            if isinstance(res, dict) and (res.get("ok") is False or res.get("success") is False):
                raise ValueError(str(res.get("message") or res.get("error") or "删除备份失败"))

            return {
                "ok": True,
                "success": True,
                "deleted": clean_id,
                "message": (res.get("message") if isinstance(res, dict) and res.get("message") else "已删除备份快照。"),
                "backups": _to_plain(list_backups(self.paths)),
            }

    # ------------------------------------------------------------------
    # AI Gateway & Game AI Config
    # ------------------------------------------------------------------
    def test_ai_upstream(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            api_key = str(payload.get("api_key") or payload.get("apiKey") or "").strip()
            if not api_key:
                api_key = get_stored_api_key(self.paths)
            model = str(payload.get("model") or "").strip()
            if not model:
                model = read_settings(self.paths).get("model") or "gemini-3.5-flash-lite"
            test_res = self.gateway.test_upstream(api_key=api_key, model=model)
            ok_bool = bool(test_res.get("ok"))
            return {
                "ok": ok_bool,
                "success": ok_bool,
                "test_result": test_res,
                **test_res,
            }

    def update_ai_config(self, payload: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            action = str(payload.get("action") or "").strip().lower()

            if action == "test_upstream":
                return self.test_ai_upstream(payload)

            sync_flag = bool(
                action == "sync_local"
                or payload.get("sync_to_local_gateway")
                or payload.get("sync_to_gateway")
            )
            if sync_flag:
                gw_status = self.gateway.get_status()
                settings_obj = payload.get("settings") if isinstance(payload.get("settings"), dict) else {}
                gw_url = str(
                    payload.get("gateway_url")
                    or settings_obj.get("url")
                    or gw_status["listen_url"]
                ).strip()
                model = settings_obj.get("model") if "model" in settings_obj else payload.get("model")
                ctx = settings_obj.get(
                    "context_size",
                    settings_obj.get("contextSize", payload.get("context_size", payload.get("contextSize"))),
                )
                sync_to_local_gateway(
                    self.paths,
                    gateway_url=gw_url,
                    model=model,
                    context_size=int(ctx) if ctx not in (None, "") else None,
                )
                api_key_in_sync = settings_obj.get(
                    "api_key",
                    settings_obj.get("apiKey", payload.get("api_key", payload.get("apiKey"))),
                )
                if api_key_in_sync is not None and str(api_key_in_sync).strip():
                    update_settings(self.paths, api_key=str(api_key_in_sync).strip())

            settings_patch = payload.get("settings")
            if isinstance(settings_patch, dict) and not sync_flag:
                update_settings(
                    self.paths,
                    url=settings_patch.get("url") if "url" in settings_patch else None,
                    model=settings_patch.get("model") if "model" in settings_patch else None,
                    context_size=(
                        settings_patch.get("context_size", settings_patch.get("contextSize"))
                        if ("context_size" in settings_patch or "contextSize" in settings_patch)
                        else None
                    ),
                    api_key=(
                        settings_patch.get("api_key", settings_patch.get("apiKey"))
                        if ("api_key" in settings_patch or "apiKey" in settings_patch)
                        else None
                    ),
                    mode=settings_patch.get("mode") if "mode" in settings_patch else None,
                    trim_url=True,
                )
            elif any(k in payload for k in ("url", "model", "context_size", "contextSize", "api_key", "apiKey", "mode")) and not sync_flag:
                update_settings(
                    self.paths,
                    url=payload.get("url") if "url" in payload else None,
                    model=payload.get("model") if "model" in payload else None,
                    context_size=(
                        payload.get("context_size", payload.get("contextSize"))
                        if ("context_size" in payload or "contextSize" in payload)
                        else None
                    ),
                    api_key=(
                        payload.get("api_key", payload.get("apiKey"))
                        if ("api_key" in payload or "apiKey" in payload)
                        else None
                    ),
                    mode=payload.get("mode") if "mode" in payload else None,
                    trim_url=True,
                )

            custom_patch = payload.get("ainpc_custom")
            _ainpc_fields = (
                "max_tokens",
                "structured_output",
                "headers",
                "extra_body",
                "reasoning_effort",
                "disable_thinking",
                "provider",
            )
            if isinstance(custom_patch, dict):
                kwargs: dict[str, Any] = {}
                for field in _ainpc_fields:
                    if field in custom_patch:
                        kwargs[field] = custom_patch[field]
                if kwargs:
                    update_ainpc_custom(self.paths, **kwargs)
            elif any(k in payload for k in _ainpc_fields):
                kwargs = {}
                for field in _ainpc_fields:
                    if field in payload:
                        kwargs[field] = payload[field]
                update_ainpc_custom(self.paths, **kwargs)

            gw_patch = payload.get("gateway")
            if isinstance(gw_patch, dict):
                self._apply_gateway_patch(gw_patch)
            elif any(k in payload for k in ("upstream_base", "gateway_port", "default_reasoning_effort")):
                self._apply_gateway_patch({
                    "upstream_base": payload.get("upstream_base"),
                    "port": payload.get("gateway_port"),
                    "default_reasoning_effort": payload.get("default_reasoning_effort"),
                })

            bundle = get_ai_config_bundle(self.paths, self.gateway)
            bundle["ok"] = True
            bundle["success"] = True
            return bundle

    def _apply_gateway_patch(self, patch: dict[str, Any]) -> None:
        kwargs: dict[str, Any] = {}
        if patch.get("port") not in (None, ""):
            kwargs["port"] = int(patch["port"])
        if patch.get("upstream_base") is not None and str(patch["upstream_base"]).strip():
            kwargs["upstream_base"] = str(patch["upstream_base"]).strip()
        if "default_reasoning_effort" in patch:
            kwargs["default_reasoning_effort"] = patch["default_reasoning_effort"]
        if kwargs:
            self.gateway.configure(**kwargs)
            cfg = self._load_config()
            gw_saved = dict(cfg.get("gateway") or {})
            gw_saved["port"] = self.gateway.port
            gw_saved["upstream_base"] = self.gateway.upstream_base
            gw_saved["default_reasoning_effort"] = self.gateway.default_reasoning_effort or "off"
            cfg["gateway"] = gw_saved
            self._save_config(cfg)

    def control_gateway(self, payload: dict[str, Any]) -> dict[str, Any]:
        action = str(payload.get("action") or "").strip().lower()
        port = payload.get("port")
        upstream_base = payload.get("upstream_base")
        default_effort = payload.get("default_reasoning_effort") if "default_reasoning_effort" in payload else None

        if action == "test":
            test_out = self.test_ai_upstream(payload)
            status = self.gateway.get_status()
            return {**status, "ok": test_out["ok"], "success": test_out["ok"], "test_result": test_out["test_result"], "gateway": status}

        if port not in (None, "") or (upstream_base and str(upstream_base).strip()) or "default_reasoning_effort" in payload:
            patch: dict[str, Any] = {}
            if port not in (None, ""):
                patch["port"] = int(port)
            if upstream_base and str(upstream_base).strip():
                patch["upstream_base"] = str(upstream_base).strip()
            if "default_reasoning_effort" in payload:
                patch["default_reasoning_effort"] = default_effort
            cfg = self._load_config()
            gw_saved = dict(cfg.get("gateway") or {})
            gw_saved.update(patch)
            cfg["gateway"] = gw_saved
            self._save_config(cfg)
            if action not in ("restart",):
                self.gateway.configure(**patch)

        if action == "start":
            status = self.gateway.start()
        elif action == "stop":
            status = self.gateway.stop()
        elif action == "restart":
            restart_kwargs: dict[str, Any] = {}
            if port not in (None, ""):
                restart_kwargs["port"] = int(port)
            if upstream_base and str(upstream_base).strip():
                restart_kwargs["upstream_base"] = str(upstream_base).strip()
            if "default_reasoning_effort" in payload:
                restart_kwargs["default_reasoning_effort"] = default_effort
            status = self.gateway.restart(**restart_kwargs)
        elif action == "status" or not action:
            status = self.gateway.get_status()
        else:
            raise ValueError(f"不支持的网关操作: {action}（仅支持 start / stop / restart / test）")

        return {"ok": True, "success": True, "gateway": status, **status}

    # ------------------------------------------------------------------
    # Profile Share Codes (FCMM2: / FCMM1:)
    # ------------------------------------------------------------------
    def export_profile_share_code(self, payload: dict[str, Any]) -> dict[str, Any]:
        from .share_code import export_share_code

        raw_name = payload.get("profile_name")
        profile_name = str(raw_name).strip() if raw_name is not None and str(raw_name).strip() else None
        include_cfg_overrides = bool(payload.get("include_cfg_overrides", False))

        with self._lock:
            res = export_share_code(
                self.paths,
                profile_name=profile_name,
                include_cfg_overrides=include_cfg_overrides,
            )
            preview = str(res.get("short_preview") or "")
            stats = dict(res.get("stats") or {})
            return {
                "ok": True,
                "success": True,
                "share_code": res["share_code"],
                "preview": preview,
                "short_preview": preview,
                "length": int(res.get("length") or len(res["share_code"])),
                "payload": res["payload"],
                "summary": stats,
                "stats": stats,
            }

    def decode_profile_share_code(self, payload: dict[str, Any]) -> dict[str, Any]:
        from .share_code import preflight_share_code

        code = str(payload.get("code") or payload.get("share_code") or "").strip()
        if not code:
            raise ValueError("请提供以 FCMM2: 或 FCMM1: 开头的方案分享码。")
        online_check = bool(payload.get("online_check", True))

        with self._lock:
            res = preflight_share_code(
                self.paths,
                code,
                online_check=online_check,
                opener=self.workshop_opener,
            )
            preview = str(res.get("short_preview") or "")
            summary = {
                "installed_count": len(res.get("installed") or []),
                "to_subscribe_count": len(res.get("to_subscribe") or []),
                "unavailable_count": len(res.get("unavailable_or_private_skip") or []),
                "updated_count": len(res.get("updated_version_hint") or []),
                "local_hint_count": len(res.get("local_mods_hint") or []),
                "cfg_override_count": int(res.get("cfg_override_count") or 0),
            }
            return {
                "ok": True,
                "success": True,
                "preview": preview,
                "short_preview": preview,
                "payload": res["payload"],
                "online_checked": bool(res.get("online_checked", False)),
                "online_error": str(res.get("online_error") or ""),
                "installed": res.get("installed") or [],
                "to_subscribe": res.get("to_subscribe") or [],
                "unavailable_or_private_skip": res.get("unavailable_or_private_skip") or [],
                "updated_version_hint": res.get("updated_version_hint") or [],
                "local_mods_hint": res.get("local_mods_hint") or [],
                "cfg_override_count": int(res.get("cfg_override_count") or 0),
                "cfg_override_files": res.get("cfg_override_files") or [],
                "summary": summary,
            }

    def import_profile_share_code(self, payload: dict[str, Any]) -> dict[str, Any]:
        from .share_code import import_share_code

        code = str(payload.get("code") or payload.get("share_code") or "").strip()
        if not code:
            raise ValueError("请提供以 FCMM2: 或 FCMM1: 开头的方案分享码。")
        apply_cfg_overrides = bool(payload.get("apply_cfg_overrides", False))
        raw_name = payload.get("profile_name")
        profile_name = str(raw_name).strip() if raw_name is not None and str(raw_name).strip() else None
        online_check = bool(payload.get("online_check", False))

        with self._lock:
            res = import_share_code(
                self.paths,
                code,
                apply_cfg_overrides=apply_cfg_overrides,
                profile_name=profile_name,
                online_check=online_check,
                opener=self.workshop_opener,
            )
            self._invalidate_mods_cache()
            mods, conflicts, profiles, state = self.scan_bundle()
            self._sync_ingame_catalog(mods=mods, state=state, sync_to_game_dir=False)
            dirty_state = self._compute_dirty(mods, state)
            return {
                **res,
                "ok": True,
                "success": True,
                "active_profile": str(state.get("active_profile") or res.get("profile_name") or ""),
                "profiles": _to_plain(profiles),
                "mods": _to_plain(mods),
                "conflicts": _to_plain(conflicts),
                "dirty_state": dirty_state,
            }

    def launch_game(self, mode: str = "steam", auto_backup: bool | None = None, dry_run: bool = False) -> dict[str, Any]:
        from .paths import check_interop_stale

        clean_mode = str(mode or "steam").strip().lower()
        if clean_mode not in ("steam", "direct"):
            raise ValueError(f"不支持的启动方式: {clean_mode}")

        interop_info = check_interop_stale(
            getattr(self.paths, "game_dir", None),
            manager_data_dir=getattr(self.paths, "data_dir", None),
        )
        interop_fields = {
            "interop_rebuild_pending": bool(interop_info.get("stale", False)),
            "interop_stale_reason": str(interop_info.get("reason") or ""),
            "interop_stale_message": str(interop_info.get("message") or ""),
        }

        should_backup = (
            bool(auto_backup)
            if auto_backup is not None
            else self.get_preferences()["auto_backup_on_launch"]
        )

        backup_info: dict[str, Any] | None = None
        if should_backup:
            try:
                from .backups import create_backup
                from .deployer import load_state

                state = load_state(self.paths)
                active_profile = str(state.get("active_profile") or "默认方案")
                backup_info = _to_plain(
                    create_backup(
                        self.paths,
                        note="启动游戏前自动快照",
                        profile_name=active_profile,
                        auto_created=True,
                    )
                )
            except Exception as exc:
                backup_info = {"ok": False, "message": f"启动前自动备份跳过: {exc}"}

        if clean_mode == "steam":
            uri = f"steam://rungameid/{STEAM_APP_ID}"
            if dry_run:
                out = {
                    "ok": True,
                    "success": True,
                    "mode": "steam",
                    "target": uri,
                    "message": f"[演练] 将通过 Steam 启动 {uri}",
                    **interop_fields,
                }
                if backup_info is not None:
                    out["backup"] = backup_info
                return out
            try:
                if sys.platform == "win32":
                    os.startfile(uri)  # type: ignore[attr-defined]
                else:
                    return {
                        "ok": False,
                        "success": False,
                        "mode": "steam",
                        "target": uri,
                        "message": "当前非 Windows 环境，无法调用 steam:// 协议。",
                        **interop_fields,
                    }
                out = {
                    "ok": True,
                    "success": True,
                    "mode": "steam",
                    "target": uri,
                    "message": "已请求 Steam 启动《不问凡尘》。",
                    **interop_fields,
                }
                if backup_info is not None:
                    out["backup"] = backup_info
                return out
            except Exception as exc:
                return {
                    "ok": False,
                    "success": False,
                    "mode": "steam",
                    "target": uri,
                    "message": f"通过 Steam 启动失败: {exc}",
                    **interop_fields,
                }

        # direct mode
        game_dir = getattr(self.paths, "game_dir", None)
        exe_path = Path(game_dir) / "WorldApart.exe" if game_dir else None
        if exe_path is None or not exe_path.exists():
            return {
                "ok": False,
                "success": False,
                "mode": "direct",
                "target": str(exe_path) if exe_path else "",
                "message": "未找到游戏主程序 WorldApart.exe，请先在「高级设置 → 路径与规则库」中核对游戏目录。",
                **interop_fields,
            }
        if dry_run:
            out = {
                "ok": True,
                "success": True,
                "mode": "direct",
                "target": str(exe_path),
                "message": f"[演练] 将直接启动 {exe_path}",
                **interop_fields,
            }
            if backup_info is not None:
                out["backup"] = backup_info
            return out
        try:
            subprocess.Popen([str(exe_path)], cwd=str(exe_path.parent))
            out = {
                "ok": True,
                "success": True,
                "mode": "direct",
                "target": str(exe_path),
                "message": "已直接启动 WorldApart.exe。",
                **interop_fields,
            }
            if backup_info is not None:
                out["backup"] = backup_info
            return out
        except Exception as exc:
            return {
                "ok": False,
                "success": False,
                "mode": "direct",
                "target": str(exe_path),
                "message": f"直接启动失败: {exc}",
                **interop_fields,
            }


class FanChenHTTPServer(ThreadingHTTPServer):
    """ThreadingHTTPServer bound to an AppContext with clean lifecycle helpers."""

    allow_reuse_address = True
    daemon_threads = True

    def __init__(
        self,
        server_address: tuple[str, int],
        handler_class: type[BaseHTTPRequestHandler],
        context: AppContext,
    ) -> None:
        self.context = context
        self.paths = context.paths
        self.gateway = context.gateway
        self._bg_thread: threading.Thread | None = None
        super().__init__(server_address, handler_class)

    @property
    def base_url(self) -> str:
        host, port = self.server_address[0], self.server_address[1]
        return f"http://{host}:{port}"

    def start_in_background(self) -> None:
        if self._bg_thread is not None and self._bg_thread.is_alive():
            return
        self._bg_thread = threading.Thread(
            target=self.serve_forever,
            kwargs={"poll_interval": 0.2},
            name=f"FanChenHTTPServer-{self.server_address[1]}",
            daemon=True,
        )
        self._bg_thread.start()

    def stop(self) -> None:
        try:
            self.shutdown()
        except Exception:
            pass
        try:
            self.server_close()
        except Exception:
            pass
        if self._bg_thread is not None and self._bg_thread.is_alive():
            self._bg_thread.join(timeout=3.0)


def _make_handler(ctx: AppContext) -> type[BaseHTTPRequestHandler]:
    class ModManagerRequestHandler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
            return

        def _send_json(self, status: int, payload: Any) -> None:
            raw = json.dumps(_to_plain(payload), ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("Access-Control-Allow-Origin", "*")
            self.send_header("Connection", "close")
            self.end_headers()
            try:
                self.wfile.write(raw)
                self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, OSError):
                pass

        def _send_bytes(self, status: int, data: bytes, content_type: str, cache_control: str = "public, max-age=300") -> None:
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", cache_control)
            self.send_header("Access-Control-Allow-Origin", "*")
            self.send_header("Connection", "close")
            self.end_headers()
            try:
                self.wfile.write(data)
                self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, OSError):
                pass

        def _read_json_body(self) -> dict[str, Any]:
            length = int(self.headers.get("Content-Length", "0") or "0")
            if length <= 0:
                return {}
            raw = self.rfile.read(length)
            if not raw.strip():
                return {}
            data = json.loads(raw.decode("utf-8"))
            if not isinstance(data, dict):
                raise ValueError("请求体必须是 JSON 对象")
            return data

        def _read_import_upload(self, query: dict[str, list[str]]) -> tuple[str, bytes]:
            length = int(self.headers.get("Content-Length", "0") or "0")
            if length <= 0:
                raise ValueError("未接收到上传数据")
            if length > MAX_IMPORT_BYTES:
                raise OverflowError("上传压缩包超过 1.5 GB 限制")

            ctype = (self.headers.get("Content-Type") or "").strip()
            ctype_low = ctype.lower()
            raw = self.rfile.read(length)

            if ctype_low.startswith("multipart/form-data"):
                return _parse_multipart_upload(ctype, raw)

            if "application/json" in ctype_low or (not ctype_low and raw.lstrip().startswith(b"{")):
                parsed = json.loads(raw.decode("utf-8"))
                if not isinstance(parsed, dict):
                    raise ValueError("请求体必须是 JSON 对象")
                fname = str(parsed.get("filename") or "imported_mod.zip").strip()
                b64 = str(
                    parsed.get("data_base64")
                    or parsed.get("content_base64")
                    or parsed.get("base64")
                    or ""
                ).strip()
                if not b64:
                    raise ValueError("缺少 data_base64 字段")
                if "," in b64 and b64.lower().startswith("data:"):
                    b64 = b64.split(",", 1)[1]
                try:
                    decoded = base64.b64decode(b64, validate=False)
                except binascii.Error as exc:
                    raise ValueError(f"无效的 Base64 编码数据: {exc}") from exc
                return fname, decoded

            # Raw binary application/octet-stream or application/zip
            raw_hdr_name = self.headers.get("X-Filename") or (query.get("filename") or [""])[0]
            fname = urllib.parse.unquote(raw_hdr_name).strip() if raw_hdr_name else "imported_mod.zip"
            return fname, raw

        def _serve_static(self, req_path: str) -> None:
            rel = req_path.lstrip("/")
            if not rel:
                rel = "index.html"
            web_root = ctx.web_dir.resolve()
            candidate = (web_root / rel).resolve()
            try:
                candidate.relative_to(web_root)
            except ValueError:
                self._send_json(403, {"ok": False, "error": "禁止访问目录之外的路径"})
                return

            if candidate.is_dir():
                candidate = candidate / "index.html"
            if not candidate.exists() or not candidate.is_file():
                self._send_json(404, {"ok": False, "error": f"静态资源不存在: /{rel}"})
                return

            ctype, _ = mimetypes.guess_type(str(candidate))
            if not ctype:
                ctype = "application/octet-stream"
            if ctype.startswith("text/") or ctype in ("application/javascript", "application/json"):
                ctype = f"{ctype}; charset=utf-8"

            data = candidate.read_bytes()
            self._send_bytes(200, data, ctype, cache_control="no-cache")

        def do_OPTIONS(self) -> None:
            self.send_response(204)
            self.send_header("Access-Control-Allow-Origin", "*")
            self.send_header("Access-Control-Allow-Headers", "*")
            self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()

        def do_GET(self) -> None:
            parsed = urllib.parse.urlparse(self.path)
            route = parsed.path.rstrip("/") or "/"
            query = urllib.parse.parse_qs(parsed.query)

            if not route.startswith("/api/"):
                self._serve_static(parsed.path)
                return

            try:
                if route == "/api/status":
                    self._send_json(200, ctx.get_status())
                elif route == "/api/ingame/status":
                    self._send_json(200, ctx.get_ingame_bridge_status())
                elif route == "/api/paths":
                    self._send_json(200, ctx.get_paths_info())
                elif route == "/api/mods":
                    self._send_json(200, ctx.get_mods_payload())
                elif route == "/api/mods/readme":
                    mod_id = (query.get("mod_id") or [""])[0]
                    self._send_json(200, ctx.get_mod_readme(mod_id))
                elif route == "/api/media":
                    scope = (query.get("scope") or [""])[0]
                    mod_id = (query.get("mod_id") or [""])[0]
                    target = (query.get("target") or [None])[0]
                    img_bytes, mime_type = ctx.get_media(scope=scope, mod_id=mod_id, target=target)
                    self._send_bytes(200, img_bytes, mime_type, cache_control="public, max-age=300")
                elif route == "/api/workshop/browse":
                    sort_val = (query.get("sort") or ["trend"])[0]
                    cat_val = (query.get("category") or ["all"])[0]
                    q_val = (query.get("q") or query.get("query") or [""])[0]
                    try:
                        page_val = max(1, int((query.get("page") or ["1"])[0]))
                    except ValueError:
                        page_val = 1
                    try:
                        days_val = max(1, int((query.get("days") or ["7"])[0]))
                    except ValueError:
                        days_val = 7
                    self._send_json(
                        200,
                        ctx.browse_steam_workshop(
                            sort=sort_val,
                            category=cat_val,
                            query_text=q_val,
                            page=page_val,
                            days=days_val,
                        ),
                    )
                elif route == "/api/workshop/details":
                    raw_ids = list(query.get("ids") or []) + list(query.get("id") or [])
                    self._send_json(200, ctx.get_steam_workshop_details(raw_ids))
                elif route == "/api/workshop/thumb":
                    thumb_url = (query.get("url") or [""])[0]
                    t_bytes, t_mime = ctx.get_steam_workshop_thumb(thumb_url)
                    self._send_bytes(200, t_bytes, t_mime, cache_control="public, max-age=600")
                elif route == "/api/ugc/overlaps":
                    self._send_json(200, ctx.get_ugc_overlaps_payload())
                elif route == "/api/configs":
                    mod_id = (query.get("mod_id") or [None])[0]
                    self._send_json(200, ctx.list_configs(mod_id=mod_id))
                elif route == "/api/configs/detail":
                    file_name = (query.get("file") or [""])[0]
                    mod_id = (query.get("mod_id") or [None])[0]
                    self._send_json(200, ctx.get_config_detail(file_name=file_name, mod_id=mod_id))
                elif route == "/api/conflicts":
                    mods, conflicts, _, state = ctx.scan_bundle()
                    self._send_json(
                        200,
                        {
                            "conflicts": _to_plain(conflicts),
                            "dirty_state": ctx._compute_dirty(mods, state),
                        },
                    )
                elif route == "/api/profiles":
                    from .deployer import list_profiles, load_state

                    state = load_state(ctx.paths)
                    self._send_json(
                        200,
                        {
                            "active_profile": str(state.get("active_profile") or "默认方案"),
                            "profiles": _to_plain(list_profiles(ctx.paths)),
                        },
                    )
                elif route == "/api/backups":
                    self._send_json(200, ctx.get_backups_payload())
                elif route == "/api/ai/config":
                    self._send_json(200, get_ai_config_bundle(ctx.paths, ctx.gateway))
                elif route == "/api/ai/logs":
                    self._send_json(200, {"logs": ctx.gateway.get_logs()})
                elif route == "/api/logs/bepinex":
                    from .deployer import read_bepinex_log

                    max_lines_raw = (query.get("max_lines") or ["300"])[0]
                    try:
                        max_lines = max(10, min(2000, int(max_lines_raw)))
                    except ValueError:
                        max_lines = 300
                    log_data = read_bepinex_log(ctx.paths, max_lines=max_lines)
                    if isinstance(log_data, dict) and "lines" not in log_data:
                        log_data = dict(log_data)
                        log_data["lines"] = log_data.get("tail_lines", [])
                    self._send_json(200, log_data)
                elif route == "/api/rules":
                    self._send_json(200, ctx.get_rules_summary())
                else:
                    self._send_json(404, {"ok": False, "error": f"未知接口: GET {route}"})
            except PermissionDeniedError as exc:
                self._send_json(403, {"ok": False, "success": False, "error": str(exc)})
            except (ResourceNotFoundError, KeyError) as exc:
                msg = exc.args[0] if exc.args else str(exc)
                self._send_json(404, {"ok": False, "success": False, "error": str(msg)})
            except ValueError as exc:
                self._send_json(400, {"ok": False, "success": False, "error": str(exc)})
            except Exception as exc:
                self._send_json(500, {"ok": False, "success": False, "error": f"服务端内部错误: {exc}"})

        def do_POST(self) -> None:
            parsed = urllib.parse.urlparse(self.path)
            route = parsed.path.rstrip("/") or "/"
            query = urllib.parse.parse_qs(parsed.query)

            # Special handling for /api/mods/import (supports raw zip, multipart, or JSON base64)
            if route == "/api/mods/import":
                try:
                    fname, raw_bytes = self._read_import_upload(query)
                    self._send_json(200, ctx.import_mod_zip(fname, raw_bytes))
                except OverflowError as exc:
                    self._send_json(413, {"ok": False, "success": False, "error": str(exc)})
                except PermissionDeniedError as exc:
                    self._send_json(403, {"ok": False, "success": False, "error": str(exc)})
                except (ValueError, json.JSONDecodeError) as exc:
                    self._send_json(400, {"ok": False, "success": False, "error": str(exc)})
                except Exception as exc:
                    self._send_json(500, {"ok": False, "success": False, "error": f"导入失败: {exc}"})
                return

            try:
                body = self._read_json_body()
            except ValueError as exc:
                self._send_json(400, {"ok": False, "success": False, "error": str(exc)})
                return
            except json.JSONDecodeError as exc:
                self._send_json(400, {"ok": False, "success": False, "error": f"无效的 JSON 请求体: {exc}"})
                return

            try:
                if route == "/api/paths":
                    self._send_json(200, ctx.update_paths(body))
                elif route == "/api/ingame/toggle":
                    self._send_json(200, ctx.toggle_ingame_ui(bool(body.get("enabled", True))))
                elif route == "/api/ingame/uninstall":
                    self._send_json(
                        200,
                        ctx.uninstall_ingame_ui(
                            remove_config=bool(body.get("remove_config", True)),
                            remove_appdata=bool(body.get("remove_appdata", True)),
                        ),
                    )
                elif route == "/api/mods/toggle":
                    res = ctx.toggle_mod(body.get("mod_id", ""), bool(body.get("enabled", False)))
                    self._send_json(200, res)
                elif route == "/api/mods/delete":
                    self._send_json(200, ctx.delete_mod(body.get("mod_id", "")))
                elif route == "/api/deploy":
                    install_opt = (
                        bool(body["install_bepinex_if_missing"])
                        if "install_bepinex_if_missing" in body
                        else None
                    )
                    res = ctx.deploy(
                        install_bepinex_if_missing=install_opt,
                        donor_mod_path=body.get("donor_mod_path"),
                    )
                    self._send_json(200, res)
                elif route == "/api/rescue/vanilla":
                    self._send_json(200, ctx.rescue_vanilla())
                elif route == "/api/interop/clean":
                    self._send_json(200, ctx.clean_interop())
                elif route == "/api/ugc/priority":
                    self._send_json(200, ctx.update_ugc_priority(body.get("priority_order", [])))
                elif route == "/api/ugc/winner":
                    self._send_json(
                        200,
                        ctx.update_ugc_winner(
                            target_key=body.get("target_key", ""),
                            winner_mod_id=body.get("winner_mod_id"),
                        ),
                    )
                elif route == "/api/configs/update":
                    self._send_json(
                        200,
                        ctx.update_config(
                            file_name=body.get("file", ""),
                            updates=body.get("updates", []),
                            mod_id=body.get("mod_id"),
                        ),
                    )
                elif route == "/api/conflicts/fix":
                    self._send_json(200, ctx.fix_conflict(body))
                elif route == "/api/tools/open":
                    self._send_json(200, ctx.open_companion_tool(body))
                elif route == "/api/profiles/save":
                    res = ctx.save_profile(
                        body.get("name", ""),
                        body.get("enabled_ids"),
                        description=str(body.get("description") or ""),
                    )
                    self._send_json(200, res)
                elif route == "/api/profiles/apply":
                    self._send_json(200, ctx.apply_profile(body.get("name", "")))
                elif route == "/api/profiles/delete":
                    self._send_json(200, ctx.delete_profile(body.get("name", "")))
                elif route == "/api/profiles/share/export":
                    self._send_json(200, ctx.export_profile_share_code(body))
                elif route == "/api/profiles/share/decode":
                    self._send_json(200, ctx.decode_profile_share_code(body))
                elif route == "/api/profiles/share/import":
                    self._send_json(200, ctx.import_profile_share_code(body))
                elif route == "/api/backups/create":
                    self._send_json(200, ctx.create_backup_snapshot(body))
                elif route == "/api/backups/restore":
                    self._send_json(200, ctx.restore_backup_snapshot(body.get("backup_id", "")))
                elif route == "/api/backups/delete":
                    self._send_json(200, ctx.delete_backup_snapshot(body.get("backup_id", "")))
                elif route == "/api/backups/prefs":
                    prefs = ctx.update_preferences(body)
                    self._send_json(200, {"ok": True, "success": True, **prefs})
                elif route == "/api/ai/config":
                    self._send_json(200, ctx.update_ai_config(body))
                elif route == "/api/ai/gateway":
                    self._send_json(200, ctx.control_gateway(body))
                elif route == "/api/ai/test":
                    self._send_json(200, ctx.test_ai_upstream(body))
                elif route == "/api/ai/logs/clear":
                    ctx.gateway.clear_logs()
                    self._send_json(200, {"ok": True, "success": True, "logs": []})
                elif route == "/api/launch" or route == "/api/game/launch":
                    auto_bkp = body.get("auto_backup") if "auto_backup" in body else None
                    res = ctx.launch_game(
                        mode=str(body.get("mode", "steam")),
                        auto_backup=bool(auto_bkp) if auto_bkp is not None else None,
                        dry_run=bool(body.get("dry_run", False)),
                    )
                    self._send_json(200, res)
                else:
                    self._send_json(404, {"ok": False, "success": False, "error": f"未知接口: POST {route}"})
            except PermissionDeniedError as exc:
                self._send_json(403, {"ok": False, "success": False, "error": str(exc)})
            except ResourceNotFoundError as exc:
                self._send_json(404, {"ok": False, "success": False, "error": str(exc)})
            except (ValueError, KeyError) as exc:
                msg = exc.args[0] if exc.args else str(exc)
                self._send_json(400, {"ok": False, "success": False, "error": str(msg)})
            except OSError as exc:
                self._send_json(409, {"ok": False, "success": False, "error": f"操作失败: {exc}"})
            except Exception as exc:
                self._send_json(500, {"ok": False, "success": False, "error": f"服务端内部错误: {exc}"})

    return ModManagerRequestHandler


def create_app(
    paths: Any = None,
    gateway: LocalAIGateway | None = None,
    *,
    host: str = DEFAULT_HOST,
    port: int = DEFAULT_PORT,
    web_dir: Path | str | None = None,
    rules_path: Path | str | None = None,
    workshop_opener: Any = None,
) -> FanChenHTTPServer:
    """Create a configured FanChenHTTPServer ready to serve REST API + Web UI.

    Pass `port=0` with isolated `paths`, `gateway`, and optional `workshop_opener` in tests.
    """
    ctx = AppContext(
        paths=paths,
        gateway=gateway,
        web_dir=web_dir,
        rules_path=rules_path,
        workshop_opener=workshop_opener,
    )
    handler_cls = _make_handler(ctx)
    return FanChenHTTPServer((host, int(port)), handler_cls, ctx)
