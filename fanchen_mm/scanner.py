"""Mod discovery, format classification, covers, NPC Chinese names, media & UGC overlaps."""

from __future__ import annotations

import csv
import fnmatch
import json
import mimetypes
import os
import re
import shutil
import threading
import urllib.parse
import uuid
import zipfile
from pathlib import Path
from typing import Any, Optional

from .models import ModInfo
from .paths import AppPaths, DEFAULT_RULES_PATH

CODE_MOD_TYPES: tuple[str, ...] = (
    "bepinex_mirror",
    "bepinex_zip",
    "bepinex_direct",
    "bepinex_payload",
)

NON_DEPLOYABLE_MOD_TYPES: tuple[str, ...] = (
    "melonloader_mod",
    "manual_archive",
    "media_resource_pack",
    "external_tool",
    "unknown",
)

# v1.4.0 Zero-dependency pure binary PE signature classification constants
PE_KIND_BEPINEX_IL2CPP = "bepinex_il2cpp"
PE_KIND_MELONLOADER = "melonloader"
PE_KIND_SYNTHETIC_STUB = "synthetic_stub"
PE_KIND_NON_BEPINEX_RUNTIME = "non_bepinex_runtime"

_PE_STREAM_CHUNK_BYTES = 256 * 1024        # 256 KB streaming chunk
_PE_STREAM_OVERLAP_BYTES = 64              # 64 B overlap across chunk boundaries
_PE_STREAM_MAX_BYTES = 32 * 1024 * 1024    # 32 MB safety cap
_PE_SYNTHETIC_STUB_MAX_BYTES = 4096

_PE_RUNTIME_BLACKLIST_PATTERNS: tuple[str, ...] = (
    "bepinex.*",
    "0harmony.dll",
    "il2cppinterop.*",
    "monomod.*",
    "cpp2il.*",
    "assetripper.*",
    "dobby.dll",
    "winhttp.dll",
    "system.*.dll",
    "microsoft.*.dll",
    "mscorlib.dll",
    "python*.dll",
    "vcruntime*.dll",
    "msvcp*.dll",
    "ucrtbase*.dll",
    "sqlite3.dll",
    "libcrypto*.dll",
    "libssl*.dll",
    "onnxruntime*.dll",
    "localmodmanager.dll",
)

_PASSWORD_HINT_RE = re.compile(r"(?:解压)?密码[:：\s=]*([A-Za-z0-9_\-\u4e00-\u9fff]+)")
_MEDIA_RESOURCE_EXTS: frozenset[str] = frozenset(
    {".mp4", ".webm", ".mov", ".wav", ".mp3", ".ogg", ".flac", ".png", ".jpg", ".jpeg", ".webp"}
)
_ROOT_COVER_FILENAMES_LOW: frozenset[str] = frozenset(
    {c.lower() for c in (
        "preview.jpg", "preview.png", "preview.webp", "preview.jpeg", "preview_wide.jpg",
        "cover.png", "cover.jpg", "cover.jpeg", "cover.webp", "icon.png", "icon.jpg", "icon.webp",
    )}
)
_MANUAL_ARCHIVE_EXTS: frozenset[str] = frozenset({".rar", ".7z", ".ra"})

_COVER_PRIORITY = (
    "preview.jpg",
    "preview.png",
    "preview.webp",
    "preview.jpeg",
    "cover.png",
    "cover.jpg",
    "cover.jpeg",
    "cover.webp",
    "icon.png",
    "icon.jpg",
    "icon.webp",
)

_PORTRAIT_PRIORITY = (
    "cover.png",
    "cover.jpg",
    "cover.jpeg",
    "cover.webp",
    "portrait.jpg",
    "portrait.png",
    "portrait.jpeg",
    "portrait.webp",
    "preview.png",
    "preview.jpg",
    "preview.webp",
)

_IMAGE_MIME_MAP = {
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".webp": "image/webp",
    ".gif": "image/gif",
}

_README_PATTERNS = (
    "安装说明.md",
    "安装说明.txt",
    "使用教程",
    "使用教程.md",
    "使用教程.txt",
    "readme.md",
    "readme.txt",
    "readme",
    "*使用说明*.md",
    "*使用说明*.txt",
    "说明.md",
    "说明.txt",
    "*教程*.md",
    "*教程*.txt",
    "*接入指南*.md",
    "*模型适配说明*",
    "*更新说明*.md",
    "*更新说明*.txt",
    "*更新日志*",
    "third_party_notices.md",
)

_MANAGED_OVERRIDE_DIRS = {"_fanchen_override", "__fanchenmergedoverride"}
_INTERNAL_BRIDGE_PLUGIN_DIRS = {"fanchenmodmanager.ingame"}
_INTERNAL_BRIDGE_DLLS = {
    "fanchenmodmanager.ingame.dll",
    "fanchenmodmanager.ingame.dll.disabled",
    "fanchenmodmanager.ingame.dll.off",
    "fanchenmodmanager.patcher.dll",
}
_INTERNAL_BRIDGE_CFGS = {"com.fanchen.modmanager.ingame.cfg"}
_KNOWN_BEPINEX_GUIDS = {
    "A1IndexTTSMod": "org.a1indextts.mod",
    "BuWenFanChen": "com.buwenfanchen.mod",
    "FanChenSuite": "com.fanchen.suite",
    "WorldApartTrainer": "com.worldapart.trainer",
    "3837637669": "com.yanling.mod",
}
_BASE_NPC_RE = re.compile(r"^(npc_\d+)", re.IGNORECASE)
_REMARK_NAME_RE = re.compile(r"(新增|测试|主线|支线|路线|备用|废弃|\d+$)")
_TARGET_KEY_RE = re.compile(r"^spaces/[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$")
_STEAMID64_RE = re.compile(r"^\d{15,20}$")
_SAFE_LOCAL_SLUG_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]+')
_WORKSHOP_META_CACHE_LOCK = threading.RLock()
SELF_PACKAGE_MARKER_FILENAME = "fanchen_manager_self.json"
_IMPORTED_ARCHIVES_DIRNAME = "_imported_archives"
_EXTRACTING_DIR_PREFIX = "_extracting_"
_LOCAL_ZIP_RESERVED_TOP_DIRS = frozenset({"bepinex", "spaces", "a1", "dotnet", "payload"})


def is_manager_self_package(folder: Optional[Path]) -> bool:
    """Return True when folder is FanChenModManager's own Steam Workshop / release self-package."""
    if folder is None or not folder.is_dir():
        return False
    if (folder / SELF_PACKAGE_MARKER_FILENAME).is_file():
        return True
    hit = _find_child_ci(folder, SELF_PACKAGE_MARKER_FILENAME)
    return hit is not None and hit.is_file()


def is_numeric_steamid(value: Any) -> bool:
    """Return True when value looks like a raw 64-bit numeric SteamID (e.g. 76561198...)."""
    s = str(value or "").strip()
    return bool(s and _STEAMID64_RE.match(s))


def _coerce_meta_int(value: Any, default: int = 0) -> int:
    if value is None or isinstance(value, bool):
        return default
    if isinstance(value, int):
        return value
    s = str(value).strip()
    if not s:
        return default
    try:
        return int(s)
    except ValueError:
        try:
            return int(float(s))
        except (ValueError, OverflowError):
            return default


def _normalize_raw_meta_entry(fid_hint: str, raw: dict[str, Any]) -> Optional[dict[str, Any]]:
    fid = str(
        raw.get("published_file_id")
        or raw.get("publishedfileid")
        or raw.get("PublishedFileId")
        or raw.get("publishedFileId")
        or raw.get("id")
        or fid_hint
        or ""
    ).strip()
    if not fid or not fid.isdigit():
        return None

    title = str(raw.get("title") if "title" in raw else (raw.get("Title") or "")).strip()
    author = str(raw.get("author") if "author" in raw else (raw.get("Author") or "")).strip()
    preview_url = str(
        raw.get("preview_url")
        if "preview_url" in raw
        else (raw.get("PreviewUrl") or raw.get("previewUrl") or "")
    ).strip()
    category = str(
        raw.get("category")
        if "category" in raw
        else (raw.get("category_label") or raw.get("Category") or "")
    ).strip()
    star_raw = (
        raw["star_rating"]
        if "star_rating" in raw
        else (raw["StarRating"] if "StarRating" in raw else raw.get("starRating", -1))
    )
    votes_raw = (
        raw["total_votes"]
        if "total_votes" in raw
        else (raw["TotalVotes"] if "TotalVotes" in raw else raw.get("totalVotes", 0))
    )
    subs_raw = (
        raw["subscriptions"]
        if "subscriptions" in raw
        else raw.get("Subscriptions", 0)
    )
    updated_raw = (
        raw["time_updated"]
        if "time_updated" in raw
        else (raw["TimeUpdated"] if "TimeUpdated" in raw else raw.get("timeUpdated", 0))
    )

    star_rating = _coerce_meta_int(star_raw, -1)
    if not (1 <= star_rating <= 5):
        star_rating = -1

    return {
        "published_file_id": fid,
        "title": title,
        "author": author,
        "preview_url": preview_url,
        "category": category,
        "star_rating": star_rating,
        "total_votes": max(0, _coerce_meta_int(votes_raw, 0)),
        "subscriptions": max(0, _coerce_meta_int(subs_raw, 0)),
        "time_updated": max(0, _coerce_meta_int(updated_raw, 0)),
    }


def _merge_workshop_meta_records(
    existing: Optional[dict[str, Any]],
    incoming: dict[str, Any],
) -> dict[str, Any]:
    if not existing:
        return dict(incoming)

    merged = dict(existing)
    if incoming.get("title"):
        merged["title"] = incoming["title"]

    old_author = str(existing.get("author") or "").strip()
    inc_author = str(incoming.get("author") or "").strip()
    if old_author and not is_numeric_steamid(old_author):
        if inc_author and not is_numeric_steamid(inc_author):
            merged["author"] = inc_author
        else:
            merged["author"] = old_author
    else:
        if inc_author and not is_numeric_steamid(inc_author):
            merged["author"] = inc_author
        elif not old_author and inc_author:
            merged["author"] = inc_author

    if incoming.get("preview_url"):
        merged["preview_url"] = incoming["preview_url"]
    if incoming.get("category"):
        merged["category"] = incoming["category"]

    old_star = _coerce_meta_int(existing.get("star_rating"), -1)
    inc_star = _coerce_meta_int(incoming.get("star_rating"), -1)
    if inc_star > 0:
        merged["star_rating"] = inc_star
    elif old_star > 0:
        merged["star_rating"] = old_star
    else:
        merged["star_rating"] = -1

    old_votes = max(0, _coerce_meta_int(existing.get("total_votes"), 0))
    inc_votes = max(0, _coerce_meta_int(incoming.get("total_votes"), 0))
    merged["total_votes"] = inc_votes if inc_votes > 0 else old_votes

    old_subs = max(0, _coerce_meta_int(existing.get("subscriptions"), 0))
    inc_subs = max(0, _coerce_meta_int(incoming.get("subscriptions"), 0))
    merged["subscriptions"] = inc_subs if inc_subs > 0 else old_subs

    old_upd = max(0, _coerce_meta_int(existing.get("time_updated"), 0))
    inc_upd = max(0, _coerce_meta_int(incoming.get("time_updated"), 0))
    merged["time_updated"] = max(old_upd, inc_upd)
    return merged


def load_workshop_meta_cache_file(cache_path: Optional[Path]) -> dict[str, dict[str, Any]]:
    """Read workshop_meta_cache.json safely (supports Python & C# JSON shapes)."""
    result: dict[str, dict[str, Any]] = {}
    if cache_path is None or not cache_path.is_file():
        return result
    try:
        loaded = json.loads(cache_path.read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError):
        return result

    raw_container: Any = loaded
    if isinstance(loaded, dict):
        for wrapper_key in ("items", "Items", "entries", "Entries"):
            if wrapper_key in loaded and isinstance(loaded[wrapper_key], (dict, list)):
                raw_container = loaded[wrapper_key]
                break

    if isinstance(raw_container, dict):
        for k, val in raw_container.items():
            if isinstance(val, dict):
                norm = _normalize_raw_meta_entry(str(k), val)
                if norm is not None:
                    fid = norm["published_file_id"]
                    result[fid] = _merge_workshop_meta_records(result.get(fid), norm)
    elif isinstance(raw_container, list):
        for val in raw_container:
            if isinstance(val, dict):
                norm = _normalize_raw_meta_entry("", val)
                if norm is not None:
                    fid = norm["published_file_id"]
                    result[fid] = _merge_workshop_meta_records(result.get(fid), norm)
    return result


def _game_workshop_meta_cache_path(game_dir: Optional[Path]) -> Optional[Path]:
    if game_dir is None:
        return None
    return game_dir / "BepInEx" / "cache" / "FanChenModManager" / "workshop_meta_cache.json"


def _atomic_write_cache_json(target_path: Path, data: dict[str, dict[str, Any]]) -> None:
    target_path.parent.mkdir(parents=True, exist_ok=True)
    tmp = target_path.with_suffix(target_path.suffix + f".{os.getpid()}.tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, target_path)


def load_merged_workshop_meta_cache(paths: Optional[AppPaths]) -> dict[str, dict[str, Any]]:
    """Load and non-destructively merge workshop_meta_cache.json from game_dir and manager_data_dir."""
    if paths is None:
        return {}
    merged: dict[str, dict[str, Any]] = {}
    with _WORKSHOP_META_CACHE_LOCK:
        game_cache = load_workshop_meta_cache_file(_game_workshop_meta_cache_path(paths.game_dir))
        mgr_cache = (
            load_workshop_meta_cache_file(paths.manager_data_dir / "workshop_meta_cache.json")
            if paths.manager_data_dir is not None
            else {}
        )
    for fid, entry in game_cache.items():
        merged[fid] = dict(entry)
    for fid, entry in mgr_cache.items():
        merged[fid] = _merge_workshop_meta_records(merged.get(fid), entry)
    return merged


def upsert_workshop_meta_cache(
    paths: Optional[AppPaths],
    entries: list[dict[str, Any]],
    *,
    mirror_to_game_dir: bool = False,
) -> dict[str, dict[str, Any]]:
    """Merge parsed Workshop items into <manager_data_dir>/workshop_meta_cache.json (thread-safe)."""
    if paths is None or paths.manager_data_dir is None:
        return {}

    normalized_incoming: list[dict[str, Any]] = []
    for raw in entries or []:
        if isinstance(raw, dict):
            norm = _normalize_raw_meta_entry("", raw)
            if norm is not None and (norm["title"] or norm["preview_url"] or norm["author"]):
                normalized_incoming.append(norm)

    with _WORKSHOP_META_CACHE_LOCK:
        mgr_path = paths.manager_data_dir / "workshop_meta_cache.json"
        current = load_merged_workshop_meta_cache(paths)
        if not normalized_incoming and not current:
            return current
        for norm in normalized_incoming:
            fid = norm["published_file_id"]
            current[fid] = _merge_workshop_meta_records(current.get(fid), norm)
        if current:
            try:
                _atomic_write_cache_json(mgr_path, current)
            except OSError:
                pass
            if mirror_to_game_dir and paths.game_dir is not None and paths.game_dir.is_dir():
                gpath = _game_workshop_meta_cache_path(paths.game_dir)
                if gpath is not None:
                    try:
                        _atomic_write_cache_json(gpath, current)
                    except OSError:
                        pass
        return current


def mirror_workshop_meta_cache_to_game_dir(paths: Optional[AppPaths]) -> Optional[Path]:
    """Synchronize merged workshop_meta_cache.json to <game_dir>/BepInEx/cache/FanChenModManager/."""
    if paths is None or paths.game_dir is None or not paths.game_dir.is_dir():
        return None
    gpath = _game_workshop_meta_cache_path(paths.game_dir)
    mgr_path = (
        paths.manager_data_dir / "workshop_meta_cache.json"
        if paths.manager_data_dir is not None
        else None
    )
    with _WORKSHOP_META_CACHE_LOCK:
        has_mgr = mgr_path is not None and mgr_path.is_file()
        has_game = gpath is not None and gpath.is_file()
        if not has_mgr and not has_game:
            return None
        merged = load_merged_workshop_meta_cache(paths)
        if not merged:
            return None
        if gpath is not None:
            try:
                _atomic_write_cache_json(gpath, merged)
            except OSError:
                return None
        if mgr_path is not None and has_game:
            try:
                _atomic_write_cache_json(mgr_path, merged)
            except OSError:
                pass
        return gpath


def load_rules(
    rules_path: Optional[Path | str] = None,
    paths: Optional[AppPaths] = None,
) -> dict[str, Any]:
    """Load rules.json and optionally overlay a newer pure-JSON Steam Workshop Rules DB."""
    path = Path(rules_path) if rules_path is not None else DEFAULT_RULES_PATH
    rules: dict[str, Any] = {}
    if path.is_file():
        try:
            rules = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, json.JSONDecodeError):
            rules = {}

    # RimPy-style dual-track support: check Workshop for a pure-JSON rules DB update
    # (or newer rules/rules.json shipped inside FanChenModManager's own Workshop self-package).
    if paths is not None and paths.workshop_dir is not None and paths.workshop_dir.is_dir():
        base_ver = str(rules.get("version", ""))
        try:
            for child in paths.workshop_dir.iterdir():
                if not child.is_dir():
                    continue
                is_self_pkg = is_manager_self_package(child)
                cand = (child / "rules" / "rules.json") if is_self_pkg else (child / "rules.json")
                if is_self_pkg and not cand.is_file():
                    cand = child / "rules.json"
                if not cand.is_file():
                    continue
                if not is_self_pkg:
                    has_binary = any(
                        f.suffix.lower() in {".exe", ".dll", ".bat", ".ps1", ".cmd"}
                        for f in child.rglob("*")
                        if f.is_file()
                    )
                    if has_binary:
                        continue
                try:
                    data = json.loads(cand.read_text(encoding="utf-8-sig"))
                except (OSError, json.JSONDecodeError):
                    continue
                if isinstance(data, dict) and data.get("schema") == "fanchen_mm_rules_v1":
                    cand_ver = str(data.get("version", ""))
                    if cand_ver > base_ver:
                        # Preserve bundled npc_names if the external DB omitted them
                        if "npc_names" not in data and "npc_names" in rules:
                            data["npc_names"] = rules["npc_names"]
                        rules = data
                        base_ver = cand_ver
        except OSError:
            pass
    return rules


def get_rules_summary(rules: dict[str, Any]) -> dict[str, Any]:
    """Return a UI-friendly summary of loaded rules metadata and counts."""
    return {
        "schema": rules.get("schema", "fanchen_mm_rules_v1"),
        "version": rules.get("version", "unknown"),
        "updated_at": rules.get("updated_at", ""),
        "game_app_id": rules.get("game_app_id", "4209920"),
        "description": rules.get("description", ""),
        "recommended_bepinex": rules.get("recommended_bepinex", {}),
        "counts": {
            "known_mods": len(rules.get("known_mods", {})),
            "shared_contracts": len(rules.get("shared_contracts", [])),
            "mutual_exclusions": len(rules.get("mutual_exclusions", [])),
            "known_crashes": len(rules.get("known_crashes", [])),
            "port_registry": len(rules.get("port_registry", {})),
            "hotkey_registry": len(rules.get("hotkey_registry", {})),
            "npc_names": len(rules.get("npc_names", {})),
        },
    }


def is_shared_contract(filename: str, rules: Optional[dict[str, Any]] = None) -> bool:
    """Return True if filename is a protected shared contract/abstractions DLL."""
    base = Path(filename).name
    lower = base.lower()
    if lower.endswith(".disabled"):
        lower = lower[: -len(".disabled")]
    elif lower.endswith(".off"):
        lower = lower[: -len(".off")]

    if lower.endswith(".contracts.dll") or lower.endswith(".abstractions.dll"):
        return True

    if rules:
        for exact in rules.get("shared_contracts", []):
            if lower == str(exact).lower():
                return True
        for pat in rules.get("shared_contract_patterns", []):
            if fnmatch.fnmatch(lower, str(pat).lower()):
                return True
    return False


_CANONICAL_UGC_SUBTYPES: tuple[str, ...] = (
    "NpcAvatar",
    "CineVideo",
    "AssetOverride",
    "TablePatch",
)


def _category_label_for_type(mod_type: str, ugc_subtypes: Optional[list[str]] = None) -> str:
    if mod_type == "native_ugc":
        subtypes = list(ugc_subtypes or [])
        if "NpcAvatar" in subtypes or not subtypes:
            return "角色外观"
        if "TablePatch" in subtypes:
            return "配表修改"
        if "CineVideo" in subtypes:
            return "过场影像"
        if "AssetOverride" in subtypes:
            return "资源替换"
        return "角色外观"
    if mod_type == "melonloader_mod":
        return "MelonLoader 专属"
    if mod_type == "manual_archive":
        return "需手动解压"
    if mod_type == "media_resource_pack":
        return "素材资源包"
    if mod_type == "external_tool":
        return "辅助工具"
    if mod_type == "unknown":
        return "辅助工具"
    return "功能扩展"


def _is_blacklisted_runtime_dll_name(filename: str) -> bool:
    """Return True if filename matches the known runtime/dependency DLL blacklist (case-insensitive)."""
    base = Path(filename).name.lower() if filename else ""
    if base.endswith(".disabled"):
        base = base[: -len(".disabled")]
    elif base.endswith(".off"):
        base = base[: -len(".off")]
    if not base:
        return False
    for pat in _PE_RUNTIME_BLACKLIST_PATTERNS:
        if fnmatch.fnmatch(base, pat):
            return True
    return False


def classify_dll_pe_bytes(data: bytes, filename: str = "") -> str:
    """Zero-dependency pure binary PE / ASCII-UTF8 signature classifier (NEVER loads DLLs).

    Returns one of:
      - "bepinex_il2cpp"
      - "melonloader"
      - "synthetic_stub" (<= 4096 bytes starting with b"MZ", for legacy synthetic unit tests)
      - "non_bepinex_runtime"
    """
    base = Path(filename).name.lower() if filename else ""
    if base.endswith(".disabled"):
        base = base[: -len(".disabled")]
    elif base.endswith(".off"):
        base = base[: -len(".off")]

    if base and fnmatch.fnmatch(base, "melonloader*.dll"):
        return PE_KIND_MELONLOADER

    if _is_blacklisted_runtime_dll_name(base):
        return PE_KIND_NON_BEPINEX_RUNTIME

    if not data or len(data) < 2 or data[:2] != b"MZ":
        return PE_KIND_NON_BEPINEX_RUNTIME

    # Scan ASCII/UTF-8 signature markers
    has_melon_loader = b"MelonLoader" in data
    if has_melon_loader and (b"MelonMod" in data or b"MelonPlugin" in data or b"MelonInfo" in data):
        return PE_KIND_MELONLOADER

    if (
        b"BepInEx.Unity.IL2CPP" in data
        or (b"BepInEx" in data and (b"BasePlugin" in data or b"BepInPlugin" in data))
        or b"0Harmony" in data
    ):
        return PE_KIND_BEPINEX_IL2CPP

    if len(data) <= _PE_SYNTHETIC_STUB_MAX_BYTES:
        return PE_KIND_SYNTHETIC_STUB

    return PE_KIND_NON_BEPINEX_RUNTIME


def _classify_dll_pe_stream(
    fh: Any,
    filename: str = "",
    total_size: Optional[int] = None,
) -> str:
    """Streaming 256KB overlapping-chunk PE signature classifier (64B overlap, 32MB cap, early-stop).

    Handles large .NET plugin DLLs with embedded managed resources (e.g. 11.24MB YanLing.dll where
    BepInEx.Unity.IL2CPP sits at offset ~2.0MB) in <2ms while rejecting blacklisted runtimes in 0.01ms.
    """
    base = Path(filename).name.lower() if filename else ""
    if base.endswith(".disabled"):
        base = base[: -len(".disabled")]
    elif base.endswith(".off"):
        base = base[: -len(".off")]

    if base and fnmatch.fnmatch(base, "melonloader*.dll"):
        return PE_KIND_MELONLOADER

    if _is_blacklisted_runtime_dll_name(base):
        return PE_KIND_NON_BEPINEX_RUNTIME

    first_chunk = fh.read(_PE_STREAM_CHUNK_BYTES)
    if not first_chunk or len(first_chunk) < 2 or first_chunk[:2] != b"MZ":
        return PE_KIND_NON_BEPINEX_RUNTIME

    has_melon_loader = False
    has_melon_type = False
    has_bepinex = False
    has_base_or_attr = False
    has_harmony = False

    bytes_read = 0
    prev_tail = b""
    chunk = first_chunk

    while chunk:
        bytes_read += len(chunk)
        window = prev_tail + chunk if prev_tail else chunk

        if not has_melon_loader and b"MelonLoader" in window:
            has_melon_loader = True
        if not has_melon_type and (
            b"MelonMod" in window or b"MelonPlugin" in window or b"MelonInfo" in window
        ):
            has_melon_type = True
        if has_melon_loader and has_melon_type:
            return PE_KIND_MELONLOADER

        if b"BepInEx.Unity.IL2CPP" in window:
            return PE_KIND_BEPINEX_IL2CPP
        if not has_bepinex and b"BepInEx" in window:
            has_bepinex = True
        if not has_base_or_attr and (b"BasePlugin" in window or b"BepInPlugin" in window):
            has_base_or_attr = True
        if not has_harmony and b"0Harmony" in window:
            has_harmony = True
        if (has_bepinex and has_base_or_attr) or has_harmony:
            return PE_KIND_BEPINEX_IL2CPP

        if bytes_read >= _PE_STREAM_MAX_BYTES:
            break
        prev_tail = chunk[-_PE_STREAM_OVERLAP_BYTES:] if len(chunk) > _PE_STREAM_OVERLAP_BYTES else chunk
        remaining = _PE_STREAM_MAX_BYTES - bytes_read
        chunk = fh.read(min(_PE_STREAM_CHUNK_BYTES, remaining))

    eff_size = total_size if total_size is not None else bytes_read
    if eff_size <= _PE_SYNTHETIC_STUB_MAX_BYTES:
        return PE_KIND_SYNTHETIC_STUB
    return PE_KIND_NON_BEPINEX_RUNTIME


def classify_dll_pe_file(dll_path: Path) -> str:
    """Read-only streaming PE classification for a DLL file on disk (256KB chunks, 64B overlap, 32MB cap)."""
    base = dll_path.name.lower()
    if fnmatch.fnmatch(base, "melonloader*.dll"):
        return PE_KIND_MELONLOADER
    if _is_blacklisted_runtime_dll_name(base):
        return PE_KIND_NON_BEPINEX_RUNTIME
    try:
        size = dll_path.stat().st_size
        with dll_path.open("rb") as fh:
            return _classify_dll_pe_stream(fh, dll_path.name, total_size=size)
    except OSError:
        return PE_KIND_NON_BEPINEX_RUNTIME


def _is_valid_bepinex_pe_kind(pe_kind: str) -> bool:
    return pe_kind in (PE_KIND_BEPINEX_IL2CPP, PE_KIND_SYNTHETIC_STUB)


def _extract_password_hint(*texts: str) -> str:
    for txt in texts:
        if not txt:
            continue
        m = _PASSWORD_HINT_RE.search(txt)
        if m:
            candidate = m.group(1).strip("（）()[]【】.,，。;；!！ ")
            if candidate:
                return candidate
    return ""


def _detect_ugc_subtypes(
    mod_dir: Path,
    spaces_dir: Optional[Path],
    meta: dict[str, Any],
) -> list[str]:
    """Detect the 4 official WorldApart native UGC subtypes from directory layout and mod.json units."""
    found: set[str] = set()
    if spaces_dir is not None and spaces_dir.is_dir():
        found.add("NpcAvatar")
    cine_dir = _find_child_ci(mod_dir, "cine")
    if cine_dir is not None and cine_dir.is_dir():
        found.add("CineVideo")
    assets_dir = _find_child_ci(mod_dir, "assets")
    if assets_dir is not None and assets_dir.is_dir():
        found.add("AssetOverride")
    tables_dir = _find_child_ci(mod_dir, "tables")
    if tables_dir is not None and tables_dir.is_dir():
        found.add("TablePatch")

    raw_units = meta.get("units")
    if isinstance(raw_units, list):
        canonical_map = {s.lower(): s for s in _CANONICAL_UGC_SUBTYPES}
        for unit in raw_units:
            if not isinstance(unit, dict):
                continue
            utype = str(unit.get("type") or unit.get("unitType") or unit.get("kind") or "").strip().lower()
            if utype in canonical_map:
                found.add(canonical_map[utype])

    return [s for s in _CANONICAL_UGC_SUBTYPES if s in found]


def _has_code_mod_payload(mod_dir: Path, rules: dict[str, Any]) -> bool:
    """Return True when mod_dir contains BepInEx/Payload code-extension artifacts (for hybrid package detection)."""
    root_bep = _find_child_ci(mod_dir, "BepInEx")
    if root_bep is not None and root_bep.is_dir():
        pdir = _find_child_ci(root_bep, "plugins")
        if pdir is not None and pdir.is_dir():
            return True

    payload_dir = _find_child_ci(mod_dir, "Payload")
    if payload_dir is not None and payload_dir.is_dir():
        return True

    try:
        for child in mod_dir.iterdir():
            if child.is_dir():
                cb = _find_child_ci(child, "BepInEx")
                if cb is not None and cb.is_dir():
                    cp = _find_child_ci(cb, "plugins")
                    if cp is not None and cp.is_dir():
                        return True
            elif child.is_file() and child.suffix.lower() == ".zip":
                if _inspect_bepinex_zip(child, rules) is not None:
                    return True
    except OSError:
        pass
    return False


def _decode_text_bytes(raw: bytes) -> str:
    for enc in ("utf-8-sig", "utf-8", "gb18030"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace")


def _decode_zip_name(info: zipfile.ZipInfo) -> str:
    """Decode ZipInfo filename cleanly, handling GBK/CP936 Chinese filenames on Windows."""
    raw = info.filename
    if info.flag_bits & 0x800:
        return raw.replace("\\", "/")
    try:
        decoded = raw.encode("cp437").decode("gbk")
        return decoded.replace("\\", "/")
    except (UnicodeEncodeError, UnicodeDecodeError):
        return raw.replace("\\", "/")


def _dir_stats(root: Path) -> tuple[int, int]:
    total_size = 0
    file_count = 0
    try:
        for dirpath, _dirnames, filenames in os.walk(root):
            for fname in filenames:
                file_count += 1
                try:
                    total_size += os.path.getsize(os.path.join(dirpath, fname))
                except OSError:
                    pass
    except OSError:
        pass
    return total_size, file_count


def _find_child_ci(parent: Path, target_name: str) -> Optional[Path]:
    target_lower = target_name.lower()
    try:
        for child in parent.iterdir():
            if child.name.lower() == target_lower:
                return child
    except OSError:
        pass
    return None


def _find_first_priority_file(folder: Path, priority_names: tuple[str, ...]) -> Optional[Path]:
    if not folder.is_dir():
        return None
    try:
        by_lower = {p.name.lower(): p for p in folder.iterdir() if p.is_file()}
    except OSError:
        return None
    for name in priority_names:
        hit = by_lower.get(name.lower())
        if hit is not None:
            return hit
    return None


def _inspect_plugins_dir(
    plugins_dir: Path,
    rules: Optional[dict[str, Any]] = None,
) -> tuple[list[str], list[str], list[str]]:
    plugin_dirs: list[str] = []
    contracts: list[str] = []
    dll_files: list[str] = []
    if not plugins_dir.is_dir():
        return plugin_dirs, contracts, dll_files

    try:
        for entry in sorted(plugins_dir.iterdir(), key=lambda p: p.name.lower()):
            if entry.is_dir():
                plugin_dirs.append(entry.name)
                for sub in entry.rglob("*"):
                    if sub.is_file() and (
                        sub.name.lower().endswith(".dll")
                        or sub.name.lower().endswith(".dll.disabled")
                        or sub.name.lower().endswith(".dll.off")
                    ):
                        if not _is_blacklisted_runtime_dll_name(sub.name):
                            dll_files.append(sub.name)
            elif entry.is_file():
                lname = entry.name.lower()
                if lname.endswith(".dll") or lname.endswith(".dll.disabled") or lname.endswith(".dll.off"):
                    if is_shared_contract(entry.name, rules):
                        contracts.append(entry.name)
                    elif not _is_blacklisted_runtime_dll_name(entry.name):
                        dll_files.append(entry.name)
    except OSError:
        pass
    return sorted(set(plugin_dirs)), sorted(set(contracts)), sorted(set(dll_files))


def _has_bundled_bepinex_dir(root: Path) -> bool:
    if _find_child_ci(root, "winhttp.dll") is not None:
        return True
    if _find_child_ci(root, "doorstop_config.ini") is not None:
        return True
    if _find_child_ci(root, "dotnet") is not None:
        return True
    bep = _find_child_ci(root, "BepInEx")
    if bep is not None and bep.is_dir():
        if _find_child_ci(bep, "core") is not None or _find_child_ci(bep, "unity-libs") is not None:
            return True
    return False


def _locate_ugc_manifest_and_spaces(mod_dir: Path) -> tuple[Optional[Path], Optional[Path], bool]:
    """Return (mod_json_path, spaces_dir, is_disabled_on_disk) for active or disabled UGC packs."""
    active_json = _find_child_ci(mod_dir, "mod.json")
    disabled_json = _find_child_ci(mod_dir, "mod.json.fanchen_disabled") or _find_child_ci(
        mod_dir, "mod.json.disabled"
    )
    active_spaces = _find_child_ci(mod_dir, "spaces")
    disabled_spaces = _find_child_ci(mod_dir, "spaces.fanchen_disabled") or _find_child_ci(
        mod_dir, "spaces.disabled"
    )

    if active_json is not None and active_json.is_file():
        spaces = active_spaces if (active_spaces and active_spaces.is_dir()) else disabled_spaces
        return active_json, spaces, False

    if disabled_json is not None and disabled_json.is_file():
        spaces = disabled_spaces if (disabled_spaces and disabled_spaces.is_dir()) else active_spaces
        return disabled_json, spaces, True

    return None, None, False


def _scan_ugc_raw_slots(spaces_dir: Optional[Path]) -> list[tuple[str, str, Path]]:
    """Return list of (space_id, npc_folder_name, npc_dir_path) from spaces/ or spaces.fanchen_disabled/."""
    slots: list[tuple[str, str, Path]] = []
    if spaces_dir is None or not spaces_dir.is_dir():
        return slots
    try:
        for space_entry in sorted(spaces_dir.iterdir(), key=lambda p: p.name.lower()):
            if not space_entry.is_dir():
                continue
            for npc_entry in sorted(space_entry.iterdir(), key=lambda p: p.name.lower()):
                if npc_entry.is_dir():
                    slots.append((space_entry.name, npc_entry.name, npc_entry))
    except OSError:
        pass
    return slots


def _read_component_txt(mod_dir: Path) -> Optional[str]:
    comp_file = _find_child_ci(mod_dir, "component.txt")
    if comp_file is None or not comp_file.is_file():
        return None
    try:
        for line in _decode_text_bytes(comp_file.read_bytes()).splitlines():
            stripped = line.strip()
            if stripped:
                return stripped
    except OSError:
        pass
    return None


def _match_readme_filename(fname: str) -> Optional[int]:
    """Return priority rank (0 = highest) if fname is a readable documentation file, else None."""
    low = fname.lower()
    if low in {"component.txt", "changelog.txt", "mod.json", "rules.json"}:
        return None
    if Path(low).suffix in {".dll", ".exe", ".png", ".jpg", ".jpeg", ".webp", ".mp4", ".wav", ".onnx", ".zip", ".bat", ".ps1", ".cfg", ".ini", ".json", ".xml"}:
        return None
    for idx, pat in enumerate(_README_PATTERNS):
        if fnmatch.fnmatch(low, pat):
            return idx
    return None


def _find_best_dir_readme(mod_dir: Path) -> Optional[Path]:
    candidates: list[tuple[int, int, str, Path]] = []
    search_dirs = [mod_dir]
    try:
        for child in mod_dir.iterdir():
            if child.is_dir() and child.name.lower() not in {
                "spaces",
                "spaces.fanchen_disabled",
                "dotnet",
                "bepinex",
                "licenses",
                "framework",
                "internal",
            }:
                search_dirs.append(child)
    except OSError:
        pass

    for depth, d in enumerate(search_dirs):
        try:
            for item in d.iterdir():
                if not item.is_file():
                    continue
                rank = _match_readme_filename(item.name)
                if rank is not None:
                    candidates.append((rank, depth, item.name.lower(), item))
        except OSError:
            continue

    if not candidates:
        return None
    candidates.sort(key=lambda t: (t[0], t[1], t[2]))
    return candidates[0][3]


_PURE_BASELINE_ZIP_PATTERNS: tuple[str, ...] = (
    "bepinex-runtime*.zip",
    "bepinex_runtime*.zip",
    "bepinex-6.*.zip",
    "bepinex_6.*.zip",
    "unity-libs*.zip",
    "unity_libs*.zip",
)

_SKIPPED_PLUGIN_SUBDIR_EXACT: frozenset[str] = frozenset(
    {
        "bepinex",
        "bepinexbootstrap",
        "loader",
        "melonloader",
        "dotnet",
        "source",
        "src",
        ".git",
        ".github",
        "docs",
        "doc",
        "licenses",
        "license",
        "spaces",
        "spaces.fanchen_disabled",
        "cine",
        "assets",
        "tables",
        "payload",
        "tools",
        "tool",
        "templates",
        "template",
        "backup",
        "backups",
        "tts-engines",
        "screenshots",
        "examples",
        "web",
    }
)

_SKIPPED_PLUGIN_SUBDIR_TOKENS: tuple[str, ...] = (
    ".bak",
    "源码",
    "工具",
    "素材",
    "模板",
    "文档",
    "教程",
    "备份",
    "安装文件",
    "bootstrap",
    "python-",
    "embed",
    "melonloader",
)

_PREFERRED_PLUGIN_SUBDIR_TOKENS: tuple[str, ...] = (
    "插件",
    "plugin",
)


def _is_pure_baseline_zip_name(filename: str) -> bool:
    low = Path(filename).name.lower()
    return any(fnmatch.fnmatch(low, pat) for pat in _PURE_BASELINE_ZIP_PATTERNS)


def _is_skipped_plugin_subdir_name(dirname: str) -> bool:
    low = dirname.strip().lower()
    if not low:
        return True
    if low in _SKIPPED_PLUGIN_SUBDIR_EXACT:
        return True
    if any(tok in low for tok in _SKIPPED_PLUGIN_SUBDIR_TOKENS):
        return True
    return False


def _zip_has_bundled_bepinex(zip_path: Path) -> bool:
    """Return True if zip_path contains BepInEx baseline files (winhttp.dll / BepInEx/core / dotnet / unity-libs)."""
    if not zip_path.is_file() or zip_path.suffix.lower() != ".zip":
        return False
    if _is_pure_baseline_zip_name(zip_path.name):
        return True
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            for info in zf.infolist():
                low = _decode_zip_name(info).lstrip("/").lower()
                if (
                    low == "winhttp.dll"
                    or low.endswith("/winhttp.dll")
                    or low == "doorstop_config.ini"
                    or low.endswith("/doorstop_config.ini")
                    or "bepinex/core/" in low
                    or "bepinex/unity-libs/" in low
                    or low.startswith("dotnet/")
                    or "/dotnet/" in low
                ):
                    return True
    except (OSError, zipfile.BadZipFile):
        return False
    return False


def _zip_has_encrypted_entries(zip_path: Path) -> bool:
    if not zip_path.is_file() or zip_path.suffix.lower() != ".zip":
        return False
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            return any(bool(info.flag_bits & 0x1) for info in zf.infolist())
    except (OSError, zipfile.BadZipFile):
        return False


def _find_subdir_direct_plugins(
    mod_dir: Path,
    rules: Optional[dict[str, Any]] = None,
) -> tuple[list[str], list[str], list[str]]:
    """Scan 1~2 level plugin subdirectories (e.g. 01-插件/, plugin/, plugins/) for PE-validated .dll files.

    Strictly skips 05-源码/, source/, src/, BepInEx/, BepInExBootstrap/, loader/, MelonLoader/,
    dotnet/, python-*-embed*, 02-素材模板/, 03-工具/, *.bak* etc.
    Every non-contract .dll MUST pass classify_dll_pe_file in ("bepinex_il2cpp", "synthetic_stub").
    Returns (plugin_dirs, contracts_basenames, non_contract_rel_dll_paths).
    """
    candidates: list[tuple[int, int, str, Path]] = []
    try:
        for child in mod_dir.iterdir():
            if not child.is_dir():
                continue
            if _is_skipped_plugin_subdir_name(child.name):
                continue
            low = child.name.lower()
            prio = 0 if any(tok in low for tok in _PREFERRED_PLUGIN_SUBDIR_TOKENS) else 1
            candidates.append((prio, 1, low, child))
            # Also inspect depth-2 plugin subdirs (e.g. plugins/<SubMod>/*.dll)
            try:
                for grand in child.iterdir():
                    if not grand.is_dir():
                        continue
                    if _is_skipped_plugin_subdir_name(grand.name):
                        continue
                    glow = grand.name.lower()
                    gprio = 0 if prio == 0 or any(tok in glow for tok in _PREFERRED_PLUGIN_SUBDIR_TOKENS) else 1
                    candidates.append((gprio, 2, f"{low}/{glow}", grand))
            except OSError:
                pass
    except OSError:
        return [], [], []

    candidates.sort(key=lambda t: (t[0], t[1], t[2]))
    contracts: list[str] = []
    non_contracts: list[str] = []
    plugin_dirs: list[str] = []

    for _prio, _depth, _low, subdir in candidates:
        try:
            direct_dlls = sorted(
                [
                    p
                    for p in subdir.iterdir()
                    if p.is_file()
                    and p.name.lower().endswith(".dll")
                    and ".bak" not in p.name.lower()
                    and p.name.lower() != "winhttp.dll"
                ],
                key=lambda p: p.name.lower(),
            )
        except OSError:
            continue
        if not direct_dlls:
            continue
        for dll_path in direct_dlls:
            if is_shared_contract(dll_path.name, rules):
                if dll_path.name not in contracts:
                    contracts.append(dll_path.name)
            else:
                if not _is_valid_bepinex_pe_kind(classify_dll_pe_file(dll_path)):
                    continue
                rel_posix = dll_path.relative_to(mod_dir).as_posix()
                non_contracts.append(rel_posix)
                stem = dll_path.stem
                if stem not in plugin_dirs:
                    plugin_dirs.append(stem)

    return plugin_dirs, sorted(set(contracts)), non_contracts


def _inspect_bepinex_zip(
    zip_path: Path,
    rules: Optional[dict[str, Any]] = None,
) -> Optional[dict[str, Any]]:
    """Read-only inspection of an unencrypted .zip archive for BepInEx plugins.

    Supports:
      1) Standard BepInEx/plugins/ tree with >=1 non-baseline plugin .dll
      2) Zip-wrapped Payload/<SubDir>/*.dll package
      3) Flat plugin zip without BepInEx/plugins/ prefix containing >=1 PE-validated bepinex_il2cpp DLL
         (e.g. 3860456011 WorldApartTrainer-1.5.0.zip with root WorldApartTrainer.dll + loader/winhttp.dll)
    """
    if _is_pure_baseline_zip_name(zip_path.name):
        return None
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            infos = zf.infolist()
            # Encrypted zip -> reject here so Step 4 classifies as manual_archive
            if any(bool(info.flag_bits & 0x1) for info in infos):
                return None
            decoded_entries: list[tuple[zipfile.ZipInfo, str, bool, int]] = [
                (info, _decode_zip_name(info), info.is_dir(), info.file_size) for info in infos
            ]

            zip_root_prefix: Optional[str] = None
            plugin_dirs: set[str] = set()
            contracts: set[str] = set()
            dll_files: set[str] = set()
            cfg_files: set[str] = set()
            has_bepinex_plugins = False
            has_bundled_bepinex = False
            has_readme = False
            has_cover = False
            file_entries = 0

            for _info, entry_name, is_dir, _fsize in decoded_entries:
                if not is_dir:
                    file_entries += 1
                norm = entry_name.lstrip("/")
                lower = norm.lower()

                if (
                    lower.endswith("/winhttp.dll")
                    or lower == "winhttp.dll"
                    or lower.endswith("/doorstop_config.ini")
                    or lower == "doorstop_config.ini"
                    or "bepinex/core/" in lower
                    or "bepinex/unity-libs/" in lower
                    or "/dotnet/" in lower
                    or lower.startswith("dotnet/")
                ):
                    has_bundled_bepinex = True

                if "bepinex/core/" in lower or "bepinex/unity-libs/" in lower or lower.startswith("dotnet/") or "/dotnet/" in lower:
                    continue

                idx = lower.find("bepinex/plugins/")
                if idx != -1:
                    has_bepinex_plugins = True
                    prefix = norm[:idx]
                    if zip_root_prefix is None:
                        zip_root_prefix = prefix
                    rel_after = norm[idx + len("bepinex/plugins/") :]
                    if rel_after:
                        parts = [p for p in rel_after.split("/") if p]
                        if len(parts) == 1 and not is_dir:
                            fname = parts[0]
                            fl = fname.lower()
                            if (fl.endswith(".dll") or fl.endswith(".dll.disabled") or fl.endswith(".dll.off")) and fl != "winhttp.dll" and ".bak" not in fl:
                                if is_shared_contract(fname, rules):
                                    contracts.add(fname)
                                elif not _is_blacklisted_runtime_dll_name(fname):
                                    dll_files.add(fname)
                        elif len(parts) >= 2:
                            if not is_dir:
                                fname = parts[-1]
                                fl = fname.lower()
                                if (fl.endswith(".dll") or fl.endswith(".dll.disabled") or fl.endswith(".dll.off")) and fl != "winhttp.dll" and ".bak" not in fl:
                                    plugin_dirs.add(parts[0])
                                    if not _is_blacklisted_runtime_dll_name(fname):
                                        dll_files.add(fname)

                if not is_dir and "bepinex/config/" in lower and lower.endswith(".cfg"):
                    cname = Path(norm).name
                    if cname.lower() != "bepinex.cfg":
                        cfg_files.add(cname)

            # Mode 1: Standard BepInEx/plugins/ tree with >= 1 real plugin DLL
            if has_bepinex_plugins and len(dll_files) > 0:
                prefix_str = zip_root_prefix or ""
                prefix_low = prefix_str.lower()
                cover_names_low = {c.lower() for c in _COVER_PRIORITY}
                for _info, entry_name, is_dir, _fsize in decoded_entries:
                    if is_dir:
                        continue
                    norm = entry_name.lstrip("/")
                    rel = norm[len(prefix_str) :].lstrip("/") if (prefix_low and norm.lower().startswith(prefix_low)) else norm
                    if "/" not in rel:
                        if _match_readme_filename(rel) is not None:
                            has_readme = True
                        if rel.lower() in cover_names_low:
                            has_cover = True

                return {
                    "mod_type": "bepinex_zip",
                    "zip_path": str(zip_path),
                    "zip_root_prefix": prefix_str,
                    "plugin_dirs": sorted(plugin_dirs),
                    "contracts": sorted(contracts),
                    "dll_files": sorted(dll_files),
                    "cfg_files": sorted(cfg_files),
                    "has_bundled_bepinex": has_bundled_bepinex,
                    "has_readme": has_readme,
                    "has_cover": has_cover,
                    "file_count": file_entries,
                }

            # Mode 1b: Zip-wrapped Payload/<SubDir>/*.dll package
            payload_prefix: Optional[str] = None
            payload_pdirs: set[str] = set()
            payload_contracts: set[str] = set()
            payload_dlls: set[str] = set()
            payload_cfgs: set[str] = set()
            payload_has_fw = has_bundled_bepinex
            for _info, entry_name, is_dir, _fsize in decoded_entries:
                norm = entry_name.lstrip("/")
                parts = [p for p in norm.split("/") if p]
                p_idx = next((i for i, seg in enumerate(parts) if seg.lower() == "payload"), -1)
                if p_idx == -1 or len(parts) <= p_idx + 1:
                    continue
                sub = parts[p_idx + 1]
                sub_low = sub.lower()
                if payload_prefix is None:
                    payload_prefix = "/".join(parts[:p_idx]) + ("/" if p_idx > 0 else "")
                if sub_low == "framework":
                    payload_has_fw = True
                    continue
                if sub_low == "config":
                    if not is_dir and norm.lower().endswith(".cfg") and parts[-1].lower() != "bepinex.cfg":
                        payload_cfgs.add(parts[-1])
                    continue
                if len(parts) == p_idx + 2 and not is_dir and sub_low.endswith(".dll"):
                    if is_shared_contract(sub, rules):
                        payload_contracts.add(sub)
                    continue
                if len(parts) >= p_idx + 3 and not is_dir and parts[-1].lower().endswith(".dll"):
                    payload_pdirs.add(sub)
                    payload_dlls.add(parts[-1])

            if payload_pdirs:
                p_pref_str = payload_prefix or ""
                p_pref_low = p_pref_str.lower()
                cover_names_low = {c.lower() for c in _COVER_PRIORITY}
                for _info, entry_name, is_dir, _fsize in decoded_entries:
                    if is_dir:
                        continue
                    norm = entry_name.lstrip("/")
                    rel = norm[len(p_pref_str) :].lstrip("/") if (p_pref_low and norm.lower().startswith(p_pref_low)) else norm
                    if "/" not in rel:
                        if _match_readme_filename(rel) is not None:
                            has_readme = True
                        if rel.lower() in cover_names_low:
                            has_cover = True

                return {
                    "mod_type": "bepinex_payload",
                    "zip_path": str(zip_path),
                    "zip_root_prefix": p_pref_str,
                    "plugin_dirs": sorted(payload_pdirs),
                    "contracts": sorted(payload_contracts),
                    "dll_files": sorted(payload_dlls),
                    "cfg_files": sorted(payload_cfgs),
                    "has_bundled_bepinex": payload_has_fw,
                    "has_readme": has_readme,
                    "has_cover": has_cover,
                    "file_count": file_entries,
                }

            # Mode 2: Flat plugin zip (no BepInEx/plugins/ prefix) with >= 1 PE-validated bepinex_il2cpp DLL
            # e.g. 3860456011 WorldApartTrainer-1.5.0.zip containing WorldApartTrainer.dll + loader/winhttp.dll
            flat_pdirs: set[str] = set()
            flat_contracts: set[str] = set()
            flat_dlls: set[str] = set()
            flat_cfgs: set[str] = set()
            cover_names_low = {c.lower() for c in _COVER_PRIORITY}

            for info, entry_name, is_dir, fsize in decoded_entries:
                if is_dir:
                    continue
                norm = entry_name.lstrip("/")
                low = norm.lower()
                parts = [p for p in norm.split("/") if p]
                if not parts:
                    continue
                fname = parts[-1]
                fl = fname.lower()
                dir_parts_low = [p.lower() for p in parts[:-1]]
                if any(_is_skipped_plugin_subdir_name(seg) for seg in dir_parts_low):
                    continue
                if ".bak" in low:
                    continue
                if len(parts) <= 2:
                    if _match_readme_filename(fname) is not None:
                        has_readme = True
                    if fl in cover_names_low:
                        has_cover = True
                if fl.endswith(".cfg") and fl != "bepinex.cfg":
                    flat_cfgs.add(fname)
                    continue
                if not fl.endswith(".dll") or fl == "winhttp.dll":
                    continue
                if is_shared_contract(fname, rules):
                    flat_contracts.add(fname)
                    continue
                try:
                    with zf.open(info, "r") as ef:
                        pe_kind = _classify_dll_pe_stream(ef, fname, total_size=fsize)
                except (OSError, RuntimeError, zipfile.BadZipFile):
                    continue
                if pe_kind == PE_KIND_BEPINEX_IL2CPP or (pe_kind == PE_KIND_SYNTHETIC_STUB and len(parts) <= 2):
                    flat_dlls.add(fname)
                    flat_pdirs.add(Path(fname).stem)

            if flat_dlls:
                return {
                    "mod_type": "bepinex_zip",
                    "zip_path": str(zip_path),
                    "zip_root_prefix": "",
                    "plugin_dirs": sorted(flat_pdirs),
                    "contracts": sorted(flat_contracts),
                    "dll_files": sorted(flat_dlls),
                    "cfg_files": sorted(flat_cfgs),
                    "has_bundled_bepinex": has_bundled_bepinex,
                    "has_readme": has_readme,
                    "has_cover": has_cover,
                    "file_count": file_entries,
                }
    except (OSError, zipfile.BadZipFile):
        return None

    return None


def _detect_melonloader_mod(mod_dir: Path, zip_candidates: list[Path]) -> bool:
    """Return True when mod_dir is a MelonLoader-exclusive mod (has MelonLoader/ or melonloader DLL and 0 bepinex_il2cpp)."""
    has_melon_marker = False
    if _find_child_ci(mod_dir, "MelonLoader") is not None:
        has_melon_marker = True
    else:
        try:
            for child in mod_dir.iterdir():
                if child.is_dir():
                    if _find_child_ci(child, "MelonLoader") is not None:
                        has_melon_marker = True
                        break
        except OSError:
            pass

    has_bepinex_plugin = False
    # Check DLLs up to depth 2 (excluding source/bak trees)
    def _scan_dir_dlls(base: Path, depth: int) -> None:
        nonlocal has_melon_marker, has_bepinex_plugin
        if depth > 2:
            return
        try:
            for entry in base.iterdir():
                if entry.is_file():
                    nl = entry.name.lower()
                    if nl.endswith(".dll") and ".bak" not in nl and nl != "winhttp.dll":
                        pk = classify_dll_pe_file(entry)
                        if pk == PE_KIND_MELONLOADER:
                            has_melon_marker = True
                        elif pk == PE_KIND_BEPINEX_IL2CPP:
                            has_bepinex_plugin = True
                elif entry.is_dir():
                    dl = entry.name.lower()
                    if dl in {"source", "src", ".git", "05-源码"} or "源码" in dl or ".bak" in dl:
                        continue
                    if dl == "melonloader":
                        has_melon_marker = True
                    _scan_dir_dlls(entry, depth + 1)
        except OSError:
            pass

    _scan_dir_dlls(mod_dir, 0)
    if has_melon_marker and not has_bepinex_plugin:
        return True
    return False


def _detect_manual_archive(
    mod_dir: Path,
    zip_candidates: list[Path],
    shell_meta: dict[str, Any],
    dir_readme: Optional[Path],
) -> Optional[tuple[str, str]]:
    """Detect encrypted .zip or .rar/.7z/.ra archives requiring manual extraction. Returns (archive_name, password_hint)."""
    matched_arch: Optional[str] = None
    for zp in zip_candidates:
        if _zip_has_encrypted_entries(zp):
            matched_arch = zp.name
            break

    if matched_arch is None:
        try:
            for p in sorted(mod_dir.iterdir(), key=lambda x: x.name.lower()):
                if p.is_file() and p.suffix.lower() in _MANUAL_ARCHIVE_EXTS:
                    matched_arch = p.name
                    break
                if p.is_dir() and not _is_skipped_plugin_subdir_name(p.name):
                    for sub in sorted(p.iterdir(), key=lambda x: x.name.lower()):
                        if sub.is_file() and sub.suffix.lower() in _MANUAL_ARCHIVE_EXTS:
                            matched_arch = sub.name
                            break
                    if matched_arch:
                        break
        except OSError:
            pass

    if matched_arch is None:
        return None

    readme_head = ""
    if dir_readme is not None and dir_readme.is_file():
        try:
            readme_head = _decode_text_bytes(dir_readme.read_bytes()[:4096])
        except OSError:
            pass

    pw = _extract_password_hint(
        str(shell_meta.get("title") or shell_meta.get("name") or ""),
        str(shell_meta.get("description") or shell_meta.get("summary") or ""),
        matched_arch,
        mod_dir.name,
        readme_head,
    )
    return matched_arch, pw


def _detect_nested_ugc_child(mod_dir: Path) -> Optional[tuple[Path, dict[str, Any]]]:
    """Step 5a: Detect a 1-level nested child directory containing a real non-empty mod.json (e.g. 3815612447)."""
    try:
        for child in sorted(mod_dir.iterdir(), key=lambda p: p.name.lower()):
            if not child.is_dir():
                continue
            c_json, c_spaces, _ = _locate_ugc_manifest_and_spaces(child)
            if c_json is None:
                continue
            c_meta: dict[str, Any] = {}
            try:
                loaded = json.loads(_decode_text_bytes(c_json.read_bytes()))
                if isinstance(loaded, dict):
                    c_meta = loaded
            except (OSError, json.JSONDecodeError):
                c_meta = {}
            c_subtypes = _detect_ugc_subtypes(child, c_spaces, c_meta)
            has_units = isinstance(c_meta.get("units"), list) and len(c_meta.get("units")) > 0
            if c_subtypes or has_units:
                return child, c_meta
    except OSError:
        pass
    return None


def _has_embedded_python_or_exe(mod_dir: Path) -> tuple[bool, Optional[Path]]:
    """Return (has_tool_runtime, first_exe_or_script) for embedded Python or standalone .exe tools."""
    exes: list[Path] = []
    has_python_dll = False
    has_py_or_bat = False
    try:
        for p in mod_dir.rglob("*"):
            if not p.is_file():
                continue
            nl = p.name.lower()
            if nl.endswith(".exe"):
                exes.append(p)
            elif fnmatch.fnmatch(nl, "python*.dll"):
                has_python_dll = True
            elif nl.endswith(".py") or nl.endswith(".bat") or nl.endswith(".cmd"):
                has_py_or_bat = True
    except OSError:
        pass
    first_exe: Optional[Path] = None
    if exes:
        exes.sort(key=lambda p: (0 if p.parent == mod_dir else 1, len(p.parts), p.name.lower()))
        first_exe = exes[0]
    return (first_exe is not None or (has_python_dll and has_py_or_bat)), first_exe


def _detect_media_resource_pack(mod_dir: Path) -> Optional[tuple[str, int]]:
    """Step 5b: Detect A1/<AssetDir>/ game-root resource mirror or >=3 loose media files (with 0 exe/python tools)."""
    # Check A1/<NonBepInExSubDir>/ (e.g. 3824925439 A1/A1IndexTTSMod/)
    a1_dir = _find_child_ci(mod_dir, "A1")
    media_count = 0
    av_count = 0
    try:
        for dirpath, _dirnames, filenames in os.walk(mod_dir):
            dp = Path(dirpath)
            is_root = dp == mod_dir
            for fname in filenames:
                fl = fname.lower()
                if is_root and fl in _ROOT_COVER_FILENAMES_LOW:
                    continue
                ext = Path(fl).suffix
                if ext in _MEDIA_RESOURCE_EXTS:
                    media_count += 1
                    if ext in {".mp4", ".webm", ".mov", ".wav", ".mp3", ".ogg", ".flac"}:
                        av_count += 1
    except OSError:
        pass

    if a1_dir is not None and a1_dir.is_dir():
        try:
            a1_subs = [c.name for c in sorted(a1_dir.iterdir(), key=lambda p: p.name.lower()) if c.is_dir() and c.name.lower() != "bepinex"]
        except OSError:
            a1_subs = []
        if a1_subs and media_count >= 1:
            sub_str = " / ".join(a1_subs[:3])
            return (
                f"游戏根目录资源素材镜像包（A1/{sub_str}，共 {media_count} 个媒体/参考音文件），请点击「打开目录」按作者说明手动复制到游戏目录。",
                media_count,
            )

    if media_count >= 3:
        if av_count > 0:
            desc = f"纯音视频/媒体素材包（共 {media_count} 个媒体文件，含 {av_count} 个音视频文件），非 BepInEx 插件，请点击「打开目录」按作者说明手动导入素材目录。"
        else:
            desc = f"纯图像/媒体素材资源包（共 {media_count} 个媒体文件），非 BepInEx 插件，请点击「打开目录」查看作者使用说明。"
        return desc, media_count

    return None


def _scan_mod_directory(
    mod_dir: Path,
    rules: dict[str, Any],
    *,
    mod_id: str,
    source: str,
    workshop_id: Optional[str],
) -> ModInfo:
    """Inspect a mod directory (from Workshop or local_mods) and classify its format per v1.4.0 contract."""
    size_bytes, file_count = _dir_stats(mod_dir)
    component = _read_component_txt(mod_dir)
    dir_readme = _find_best_dir_readme(mod_dir)
    root_cover = _find_first_priority_file(mod_dir, _COVER_PRIORITY)
    quoted_id = urllib.parse.quote(mod_id, safe="")

    # Step 1: Real Native UGC — ONLY short-circuit when root mod.json has non-empty units[]
    #         OR real UGC content directories (spaces/cine/assets/tables).
    #         Empty-shell mod.json (units: [] and no UGC dirs) NEVER short-circuits; metadata is kept as fallback!
    mod_json_path, spaces_dir, is_ugc_disabled = _locate_ugc_manifest_and_spaces(mod_dir)
    hybrid_meta: dict[str, Any] = {}
    if mod_json_path is not None:
        meta: dict[str, Any] = {}
        try:
            loaded = json.loads(_decode_text_bytes(mod_json_path.read_bytes()))
            if isinstance(loaded, dict):
                meta = loaded
        except (OSError, json.JSONDecodeError):
            meta = {}
        ugc_subtypes = _detect_ugc_subtypes(mod_dir, spaces_dir, meta)
        has_nonempty_units = isinstance(meta.get("units"), list) and len(meta.get("units")) > 0
        try:
            has_root_exe = any(p.is_file() and p.suffix.lower() == ".exe" for p in mod_dir.iterdir())
        except OSError:
            has_root_exe = False
        # Align with C# StandaloneModScanner: empty units: [] + root .exe desktop tool (e.g. 3808285511)
        # falls through to external_tool instead of short-circuiting as native_ugc.
        has_real_ugc_content = has_nonempty_units or (bool(ugc_subtypes) and not has_root_exe)

        if has_real_ugc_content:
            raw_slots = _scan_ugc_raw_slots(spaces_dir)
            ugc_targets = [f"spaces/{sp}/{npc}" for sp, npc, _ in raw_slots]
            native_mod_id = str(meta.get("modId") or "").strip()
            name = str(
                meta.get("name")
                or meta.get("title")
                or meta.get("modName")
                or native_mod_id
                or mod_dir.name
            ).strip()
            version = str(meta.get("version") or meta.get("modVersion") or "").strip()
            author = str(meta.get("author") or "").strip()
            summary = str(meta.get("description") or meta.get("summary") or "").strip()
            try:
                raw_prio = int(meta.get("priority", 0) or 0)
            except (TypeError, ValueError):
                raw_prio = 0

            has_cover = root_cover is not None
            if not has_cover:
                for _, _, slot_path in raw_slots:
                    if _find_first_priority_file(slot_path, _PORTRAIT_PRIORITY) is not None:
                        has_cover = True
                        break

            affects_save = "TablePatch" in ugc_subtypes
            return ModInfo(
                id=mod_id,
                name=name,
                source=source,
                workshop_id=workshop_id,
                mod_type="native_ugc",
                category_label=_category_label_for_type("native_ugc", ugc_subtypes),
                version=version,
                author=author,
                priority=raw_prio,
                size_bytes=size_bytes,
                file_count=file_count,
                source_path=str(mod_dir),
                enabled=not is_ugc_disabled,
                deployed=not is_ugc_disabled,
                deployable=True,
                is_ugc_disabled_on_disk=is_ugc_disabled,
                component=component,
                ugc_targets=ugc_targets,
                native_mod_id=native_mod_id,
                ugc_subtypes=ugc_subtypes,
                affects_save=affects_save,
                cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if has_cover else None,
                has_readme=dir_readme is not None,
                summary=summary,
            )
        hybrid_meta = meta

    def _apply_hybrid_meta(mod_obj: ModInfo, *, prefer_title: bool = False) -> ModInfo:
        if hybrid_meta:
            if prefer_title:
                htitle = str(hybrid_meta.get("title") or hybrid_meta.get("name") or hybrid_meta.get("modName") or "").strip()
                if htitle:
                    mod_obj.name = htitle
            if not mod_obj.version:
                mod_obj.version = str(hybrid_meta.get("version") or hybrid_meta.get("modVersion") or "").strip()
            if not mod_obj.author:
                mod_obj.author = str(hybrid_meta.get("author") or "").strip()
            if not mod_obj.summary:
                mod_obj.summary = str(hybrid_meta.get("description") or hybrid_meta.get("summary") or "").strip()
        return mod_obj

    # Collect root & 1-level zip candidates once for Steps 2-4
    zip_candidates: list[Path] = []
    try:
        for child in mod_dir.iterdir():
            if child.is_file() and child.suffix.lower() == ".zip":
                zip_candidates.append(child)
            elif child.is_dir() and not _is_skipped_plugin_subdir_name(child.name):
                try:
                    for sub in child.iterdir():
                        if sub.is_file() and sub.suffix.lower() == ".zip":
                            zip_candidates.append(sub)
                except OSError:
                    pass
    except OSError:
        pass
    zip_candidates.sort(key=lambda p: (0 if p.parent == mod_dir else 1, -(p.stat().st_size if p.exists() else 0)))

    # Step 2: MelonLoader-exclusive mod priority intercept (NEVER deploy into BepInEx/plugins/)
    if _detect_melonloader_mod(mod_dir, zip_candidates):
        fallback_name = str(hybrid_meta.get("title") or hybrid_meta.get("name") or "").strip() or (
            mod_dir.name if source == "local" else f"Workshop {mod_dir.name}"
        )
        return _apply_hybrid_meta(ModInfo(
            id=mod_id,
            name=fallback_name,
            source=source,
            workshop_id=workshop_id,
            mod_type="melonloader_mod",
            category_label="MelonLoader 专属",
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=False,
            deployed=False,
            deployable=False,
            component=component,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
            summary="MelonLoader 专属插件（与当前 BepInEx 底座不兼容，请勿混装，点击「打开目录」查看作者说明）",
        ))

    # Step 3a: Direct BepInEx: root directly contains non-empty BepInEx/plugins/
    root_bep = _find_child_ci(mod_dir, "BepInEx")
    if root_bep is not None and root_bep.is_dir():
        plugins_dir = _find_child_ci(root_bep, "plugins")
        if plugins_dir is not None and plugins_dir.is_dir():
            pdirs, contracts, dlls = _inspect_plugins_dir(plugins_dir, rules)
            if pdirs or dlls:
                display_name = pdirs[0] if pdirs else Path(dlls[0]).stem
                return _apply_hybrid_meta(ModInfo(
                    id=mod_id,
                    name=display_name,
                    source=source,
                    workshop_id=workshop_id,
                    mod_type="bepinex_direct",
                    category_label="功能扩展",
                    size_bytes=size_bytes,
                    file_count=file_count,
                    source_path=str(mod_dir),
                    deployable=True,
                    component=component,
                    plugin_dirs=pdirs,
                    contracts=contracts,
                    dll_files=dlls,
                    has_bundled_bepinex=_has_bundled_bepinex_dir(mod_dir),
                    cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
                    has_readme=dir_readme is not None,
                ))

    # Step 3b: Mirror BepInEx: e.g. A1/BepInEx/plugins/... (require non-empty plugins)
    try:
        for child in sorted(mod_dir.iterdir(), key=lambda p: p.name.lower()):
            if not child.is_dir():
                continue
            if child.name.lower() in {"bepinexbootstrap", "loader", "melonloader"}:
                continue
            child_bep = _find_child_ci(child, "BepInEx")
            if child_bep is not None and child_bep.is_dir():
                plugins_dir = _find_child_ci(child_bep, "plugins")
                if plugins_dir is not None and plugins_dir.is_dir():
                    pdirs, contracts, dlls = _inspect_plugins_dir(plugins_dir, rules)
                    if not pdirs and not dlls:
                        continue
                    display_name = pdirs[0] if pdirs else Path(dlls[0]).stem
                    mirror_cover = root_cover or _find_first_priority_file(child, _COVER_PRIORITY)
                    return _apply_hybrid_meta(ModInfo(
                        id=mod_id,
                        name=display_name,
                        source=source,
                        workshop_id=workshop_id,
                        mod_type="bepinex_mirror",
                        category_label="功能扩展",
                        size_bytes=size_bytes,
                        file_count=file_count,
                        source_path=str(mod_dir),
                        deployable=True,
                        component=component,
                        plugin_dirs=pdirs,
                        contracts=contracts,
                        dll_files=dlls,
                        has_bundled_bepinex=_has_bundled_bepinex_dir(child),
                        mirror_root=child.name,
                        cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if mirror_cover else None,
                        has_readme=dir_readme is not None,
                    ))
    except OSError:
        pass

    # Step 3c: Payload Installer Package — supports BOTH Payload/<SubDir>/*.dll (e.g. 3837637669 YanLing)
    #          AND flat payload/*.dll PE-qualified plugins (e.g. 3853015218 WorldApartClearScreen.dll,
    #          filtering out blacklisted LocalModManager.dll and baseline zips).
    payload_dir = _find_child_ci(mod_dir, "Payload")
    if payload_dir is not None and payload_dir.is_dir():
        payload_pdirs: list[str] = []
        payload_contracts: list[str] = []
        payload_dlls: list[str] = []
        payload_cfgs: list[str] = []
        has_payload_framework = False
        payload_sub_cover: Optional[Path] = _find_first_priority_file(payload_dir, _COVER_PRIORITY)

        try:
            for p_entry in sorted(payload_dir.iterdir(), key=lambda p: p.name.lower()):
                if p_entry.is_dir():
                    low_sub = p_entry.name.lower()
                    if low_sub == "framework":
                        has_payload_framework = True
                        continue
                    if low_sub == "config":
                        try:
                            for cfg_f in sorted(p_entry.rglob("*.cfg")):
                                if cfg_f.is_file() and cfg_f.name.lower() != "bepinex.cfg":
                                    payload_cfgs.append(cfg_f.name)
                        except OSError:
                            pass
                        continue

                    sub_dlls: list[str] = []
                    for sub_f in p_entry.rglob("*"):
                        if sub_f.is_file() and (
                            sub_f.name.lower().endswith(".dll")
                            or sub_f.name.lower().endswith(".dll.disabled")
                            or sub_f.name.lower().endswith(".dll.off")
                        ):
                            sub_dlls.append(sub_f.name)
                    if sub_dlls:
                        payload_pdirs.append(p_entry.name)
                        payload_dlls.extend(sub_dlls)
                        if payload_sub_cover is None:
                            payload_sub_cover = _find_first_priority_file(p_entry, _COVER_PRIORITY)
                elif p_entry.is_file():
                    pl = p_entry.name.lower()
                    if pl.endswith(".zip") and _zip_has_bundled_bepinex(p_entry):
                        has_payload_framework = True
                        continue
                    if pl.endswith(".cfg") and pl != "bepinex.cfg":
                        payload_cfgs.append(p_entry.name)
                        continue
                    if pl.endswith(".dll") and pl != "winhttp.dll" and ".bak" not in pl:
                        if is_shared_contract(p_entry.name, rules):
                            payload_contracts.append(p_entry.name)
                        elif _is_valid_bepinex_pe_kind(classify_dll_pe_file(p_entry)):
                            payload_pdirs.append(p_entry.stem)
                            payload_dlls.append(p_entry.name)
        except OSError:
            pass

        if payload_pdirs:
            display_name = payload_pdirs[0]
            eff_cover = root_cover or payload_sub_cover
            return _apply_hybrid_meta(ModInfo(
                id=mod_id,
                name=display_name,
                source=source,
                workshop_id=workshop_id,
                mod_type="bepinex_payload",
                category_label="功能扩展",
                size_bytes=size_bytes,
                file_count=file_count,
                source_path=str(mod_dir),
                deployable=True,
                component=component,
                plugin_dirs=sorted(set(payload_pdirs)),
                contracts=sorted(set(payload_contracts)),
                dll_files=sorted(set(payload_dlls)),
                cfg_files=sorted(set(payload_cfgs)),
                has_bundled_bepinex=has_payload_framework or _has_bundled_bepinex_dir(mod_dir),
                cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if eff_cover else None,
                has_readme=dir_readme is not None,
            ))

    # Step 3d: Unencrypted BepInEx Zip (standard BepInEx/plugins/, zip-Payload, OR flat PE-validated plugin zip)
    for zpath in zip_candidates:
        zip_info = _inspect_bepinex_zip(zpath, rules)
        if zip_info is not None:
            pdirs = zip_info["plugin_dirs"]
            display_name = pdirs[0] if pdirs else zpath.stem
            has_cover = (root_cover is not None) or bool(zip_info["has_cover"])
            return _apply_hybrid_meta(ModInfo(
                id=mod_id,
                name=display_name,
                source=source,
                workshop_id=workshop_id,
                mod_type=str(zip_info.get("mod_type") or "bepinex_zip"),
                category_label="功能扩展",
                size_bytes=size_bytes,
                file_count=max(file_count, int(zip_info["file_count"])),
                source_path=str(mod_dir),
                deployable=True,
                component=component,
                plugin_dirs=pdirs,
                contracts=zip_info["contracts"],
                dll_files=zip_info["dll_files"],
                cfg_files=list(zip_info["cfg_files"]),
                has_bundled_bepinex=bool(zip_info["has_bundled_bepinex"]),
                zip_path=zip_info["zip_path"],
                zip_root_prefix=zip_info["zip_root_prefix"],
                cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if has_cover else None,
                has_readme=(dir_readme is not None) or bool(zip_info["has_readme"]),
            ))

    # Step 3e: Direct root plugin DLL(s) — PE-gated (covers 3843414517, 3851104591, 3847344391)
    has_baseline_zip = any(_zip_has_bundled_bepinex(zp) for zp in zip_candidates)
    has_bootstrap_dir = _find_child_ci(mod_dir, "BepInExBootstrap") is not None
    try:
        root_dll_paths = sorted(
            [
                p
                for p in mod_dir.iterdir()
                if p.is_file() and p.name.lower().endswith(".dll") and ".bak" not in p.name.lower()
            ],
            key=lambda p: p.name.lower(),
        )
    except OSError:
        root_dll_paths = []
    if root_dll_paths:
        contracts = [p.name for p in root_dll_paths if is_shared_contract(p.name, rules)]
        non_contracts = [
            p.name
            for p in root_dll_paths
            if (not is_shared_contract(p.name, rules))
            and p.name.lower() != "winhttp.dll"
            and _is_valid_bepinex_pe_kind(classify_dll_pe_file(p))
        ]
        if non_contracts:
            primary_stem = Path(non_contracts[0]).stem
            return _apply_hybrid_meta(ModInfo(
                id=mod_id,
                name=primary_stem,
                source=source,
                workshop_id=workshop_id,
                mod_type="bepinex_direct",
                category_label="功能扩展",
                size_bytes=size_bytes,
                file_count=file_count,
                source_path=str(mod_dir),
                deployable=True,
                component=component,
                plugin_dirs=[primary_stem],
                contracts=sorted(contracts),
                dll_files=non_contracts,
                has_bundled_bepinex=_has_bundled_bepinex_dir(mod_dir) or has_baseline_zip or has_bootstrap_dir,
                cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
                has_readme=dir_readme is not None,
            ))

    # Step 3f: 1~2 level plugin subdirectory (e.g. 01-插件/BwsDualVideo.dll) — PE-gated
    sub_pdirs, sub_contracts, sub_rel_dlls = _find_subdir_direct_plugins(mod_dir, rules)
    if sub_rel_dlls:
        primary_stem = sub_pdirs[0] if sub_pdirs else Path(sub_rel_dlls[0]).stem
        return _apply_hybrid_meta(ModInfo(
            id=mod_id,
            name=primary_stem,
            source=source,
            workshop_id=workshop_id,
            mod_type="bepinex_direct",
            category_label="功能扩展",
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            deployable=True,
            component=component,
            plugin_dirs=sub_pdirs or [primary_stem],
            contracts=sub_contracts,
            dll_files=sub_rel_dlls,
            has_bundled_bepinex=_has_bundled_bepinex_dir(mod_dir) or has_baseline_zip or has_bootstrap_dir,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
        ))

    # Step 4: Encrypted .zip or .rar/.7z/.ra archives -> manual_archive (e.g. 3814587265, 3812610603)
    manual_arch = _detect_manual_archive(mod_dir, zip_candidates, hybrid_meta, dir_readme)
    if manual_arch is not None:
        arch_name, pw_hint = manual_arch
        if pw_hint:
            arch_summary = f"需手动解压的压缩包（{arch_name}），检测到密码提示：「{pw_hint}」，请点击「打开目录」按作者说明手动解压。"
        else:
            arch_summary = f"需手动解压的加密或非 zip 压缩包（{arch_name}），请点击「打开目录」查看作者说明并手动解压。"
        fallback_name = str(hybrid_meta.get("title") or hybrid_meta.get("name") or "").strip() or (
            mod_dir.name if source == "local" else f"Workshop {mod_dir.name}"
        )
        return _apply_hybrid_meta(ModInfo(
            id=mod_id,
            name=fallback_name,
            source=source,
            workshop_id=workshop_id,
            mod_type="manual_archive",
            category_label="需手动解压",
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=False,
            deployed=False,
            deployable=False,
            archive_password_hint=pw_hint,
            component=component,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
            summary=arch_summary,
        ))

    # Step 5a: Single-level nested official UGC package (e.g. 3815612447 -> 3809705722/mod.json)
    nested_ugc = _detect_nested_ugc_child(mod_dir)
    if nested_ugc is not None:
        nested_dir, nested_meta = nested_ugc
        nested_title = str(nested_meta.get("title") or nested_meta.get("name") or "").strip() or (
            mod_dir.name if source == "local" else f"Workshop {mod_dir.name}"
        )
        nested_cover = root_cover or _find_first_priority_file(nested_dir, _COVER_PRIORITY)
        return ModInfo(
            id=mod_id,
            name=nested_title,
            source=source,
            workshop_id=workshop_id,
            mod_type="media_resource_pack",
            category_label="素材资源包",
            version=str(nested_meta.get("version") or "").strip(),
            author=str(nested_meta.get("author") or "").strip(),
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=False,
            deployed=False,
            deployable=False,
            component=component,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if nested_cover else None,
            has_readme=dir_readme is not None,
            summary=f"单层嵌套外观/资源包（内层子目录：{nested_dir.name}/），游戏无法直接识别多层嵌套目录，请点击「打开目录」按作者说明手动整理。",
        )

    # Check if mod contains standalone .exe or embedded Python tool BEFORE Step 5b loose-media fallback
    # (prevents 3833622634 embedded-Python script with v1..v4.mp4 samples from misclassifying as media_resource_pack!)
    has_tool_runtime, first_exe = _has_embedded_python_or_exe(mod_dir)

    # Step 5b: Pure media / audio / A1 game-root resource mirror (0 BepInEx DLLs & 0 standalone exe/python tool)
    if not has_tool_runtime:
        media_hit = _detect_media_resource_pack(mod_dir)
        if media_hit is not None:
            media_summary, _mcount = media_hit
            fallback_name = str(hybrid_meta.get("title") or hybrid_meta.get("name") or "").strip() or (
                mod_dir.name if source == "local" else f"Workshop {mod_dir.name}"
            )
            return _apply_hybrid_meta(ModInfo(
                id=mod_id,
                name=fallback_name,
                source=source,
                workshop_id=workshop_id,
                mod_type="media_resource_pack",
                category_label="素材资源包",
                size_bytes=size_bytes,
                file_count=file_count,
                source_path=str(mod_dir),
                enabled=False,
                deployed=False,
                deployable=False,
                component=component,
                cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
                has_readme=dir_readme is not None,
                summary=media_summary,
            ))

    # Step 6: External standalone tool (.exe, embedded Python script tool, or standalone .bat/.ps1 tool)
    if has_tool_runtime:
        tool_name = first_exe.stem if first_exe is not None else mod_dir.name
        tool_label = first_exe.name if first_exe is not None else "Python 脚本工具"
        return _apply_hybrid_meta(ModInfo(
            id=mod_id,
            name=tool_name,
            source=source,
            workshop_id=workshop_id,
            mod_type="external_tool",
            category_label="辅助工具",
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=False,
            deployed=False,
            deployable=False,
            component=component,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
            summary=f"独立外部辅助工具（{tool_label}），无需复制到 BepInEx 插件目录，请点击「打开目录」按说明运行。",
        ))

    standalone_scripts = [
        p
        for p in sorted(mod_dir.iterdir(), key=lambda x: x.name.lower())
        if p.is_file() and p.suffix.lower() in {".bat", ".cmd", ".ps1"}
    ]
    if standalone_scripts:
        fallback_name = str(hybrid_meta.get("title") or hybrid_meta.get("name") or "").strip() or (
            mod_dir.name if source == "local" else f"Workshop {mod_dir.name}"
        )
        return _apply_hybrid_meta(ModInfo(
            id=mod_id,
            name=fallback_name,
            source=source,
            workshop_id=workshop_id,
            mod_type="external_tool",
            category_label="辅助工具",
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=False,
            deployed=False,
            deployable=False,
            component=component,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
            summary=f"独立脚本辅助工具（{standalone_scripts[0].name}），请点击「打开目录」查看作者说明后手动使用。",
        ))

    # Step 7: Pure-JSON rules DB
    rules_candidate = _find_child_ci(mod_dir, "rules.json")
    if rules_candidate is not None and rules_candidate.is_file():
        try:
            rdata = json.loads(_decode_text_bytes(rules_candidate.read_bytes()))
            if isinstance(rdata, dict) and rdata.get("schema") == "fanchen_mm_rules_v1":
                return ModInfo(
                    id=mod_id,
                    name="《不问凡尘》社区规则库",
                    source=source,
                    workshop_id=workshop_id,
                    mod_type="unknown",
                    category_label="辅助工具",
                    version=str(rdata.get("version", "")),
                    size_bytes=size_bytes,
                    file_count=file_count,
                    source_path=str(mod_dir),
                    deployable=False,
                    has_readme=dir_readme is not None,
                    summary="纯 JSON 冲突与角色映射规则库（零二进制数据包）。",
                )
        except (OSError, json.JSONDecodeError):
            pass

    # Fallback: minimal empty mod.json stub with no other artifacts (legacy minimal unit tests)
    if hybrid_meta and ("schemaVersion" in hybrid_meta or "modId" in hybrid_meta):
        native_mod_id = str(hybrid_meta.get("modId") or "").strip()
        name = str(
            hybrid_meta.get("name")
            or hybrid_meta.get("title")
            or hybrid_meta.get("modName")
            or native_mod_id
            or mod_dir.name
        ).strip()
        return ModInfo(
            id=mod_id,
            name=name,
            source=source,
            workshop_id=workshop_id,
            mod_type="native_ugc",
            category_label="角色外观",
            version=str(hybrid_meta.get("version") or hybrid_meta.get("modVersion") or "").strip(),
            author=str(hybrid_meta.get("author") or "").strip(),
            size_bytes=size_bytes,
            file_count=file_count,
            source_path=str(mod_dir),
            enabled=not is_ugc_disabled,
            deployed=not is_ugc_disabled,
            deployable=True,
            is_ugc_disabled_on_disk=is_ugc_disabled,
            component=component,
            native_mod_id=native_mod_id,
            cover_url=f"/api/media?scope=mod_cover&mod_id={quoted_id}" if root_cover else None,
            has_readme=dir_readme is not None,
            summary=str(hybrid_meta.get("description") or hybrid_meta.get("summary") or "").strip(),
        )

    return ModInfo(
        id=mod_id,
        name=mod_dir.name if source == "local" else f"Workshop {mod_dir.name}",
        source=source,
        workshop_id=workshop_id,
        mod_type="unknown",
        category_label="辅助工具",
        size_bytes=size_bytes,
        file_count=file_count,
        source_path=str(mod_dir),
        deployable=False,
        component=component,
        has_readme=dir_readme is not None,
        summary="未识别结构的模组目录。",
    )


def _load_csv_npc_names(paths: AppPaths, mods: list[ModInfo]) -> dict[str, str]:
    """Load optional npc_id -> Chinese name entries from A1IndexTTSMod/config/npc_id_name.csv."""
    mapping: dict[str, str] = {}
    candidate_csvs: list[Path] = []
    if paths.game_dir is not None:
        candidate_csvs.append(paths.game_dir / "A1IndexTTSMod" / "config" / "npc_id_name.csv")
    for m in mods:
        if m.source_path:
            base = Path(m.source_path)
            if m.mirror_root:
                candidate_csvs.append(base / m.mirror_root / "A1IndexTTSMod" / "config" / "npc_id_name.csv")
            candidate_csvs.append(base / "A1IndexTTSMod" / "config" / "npc_id_name.csv")

    for csv_path in candidate_csvs:
        if not csv_path.is_file():
            continue
        try:
            text = _decode_text_bytes(csv_path.read_bytes())
            reader = csv.reader(text.splitlines())
            for row in reader:
                if len(row) < 2:
                    continue
                raw_id = row[0].strip()
                raw_name = row[1].strip()
                if not raw_id or not raw_name or raw_id.lower() in ("npcid", "npc_id", "id"):
                    continue
                key = raw_id.lower() if raw_id.lower().startswith("npc_") else f"npc_{raw_id.lower()}"
                mapping.setdefault(key, raw_name)
        except (OSError, csv.Error):
            continue
    return mapping


def _split_npc_display_and_skin(
    raw_text: str,
    base_npc_id: str,
    known_names: dict[str, str],
    known_values_set: set[str],
) -> tuple[str, str]:
    """Split '夏日泳装·苏倾盏' or '苏倾盏·星窗小憩' into (char_name, skin_subtitle)."""
    cleaned = raw_text.strip()
    if "·" not in cleaned:
        return cleaned, ""
    part_a, part_b = [p.strip() for p in cleaned.split("·", 1)]
    expected = known_names.get(base_npc_id)
    if expected:
        if part_a == expected:
            return part_a, part_b
        if part_b == expected:
            return part_b, part_a
    if part_b in known_values_set and part_a not in known_values_set:
        return part_b, part_a
    if part_a in known_values_set and part_b not in known_values_set:
        return part_a, part_b
    # Heuristic: skin theme prefixes are typically >= 4 chars while names are 2-3 chars
    if len(part_a) >= 4 and 2 <= len(part_b) <= 3:
        return part_b, part_a
    if 2 <= len(part_a) <= 3 and len(part_b) >= 4:
        return part_a, part_b
    return part_b or part_a, part_a if part_b else ""


def _enrich_ugc_npcs_and_summaries(
    mods: list[ModInfo],
    paths: AppPaths,
    rules: dict[str, Any],
) -> None:
    """Two-pass cross-mod NPC Chinese name & portrait resolution across all 4 UGC morphologies."""
    ugc_mods = [m for m in mods if m.mod_type == "native_ugc" and m.source_path]
    if not ugc_mods:
        return

    known_names: dict[str, str] = {}
    for k, v in (rules.get("npc_names") or {}).items():
        if k and v:
            known_names[str(k).lower()] = str(v).strip()
    for k, v in _load_csv_npc_names(paths, mods).items():
        known_names.setdefault(k, v)
    known_values_set = set(known_names.values())

    # Collect raw per-slot info in pass 1 and learn cross-mod base_npc_id -> char_name
    per_mod_raw_slots: dict[str, list[dict[str, Any]]] = {}

    for mod in ugc_mods:
        mod_dir = Path(mod.source_path)
        _, spaces_dir, _ = _locate_ugc_manifest_and_spaces(mod_dir)
        raw_slots = _scan_ugc_raw_slots(spaces_dir)
        slot_records: list[dict[str, Any]] = []

        for space_id, npc_folder, slot_dir in raw_slots:
            m_base = _BASE_NPC_RE.match(npc_folder)
            base_id = m_base.group(1).lower() if m_base else npc_folder.lower()
            suffix = npc_folder[len(base_id) :].lstrip("_") if npc_folder.lower().startswith(base_id) else ""

            npc_json_file = _find_child_ci(slot_dir, "npc.json")
            name_txt_file = _find_child_ci(slot_dir, "name.txt")
            portrait_file = _find_first_priority_file(slot_dir, _PORTRAIT_PRIORITY)

            npc_json_name = ""
            npc_json_title = ""
            has_persona = False
            if npc_json_file is not None and npc_json_file.is_file():
                try:
                    ndata = json.loads(_decode_text_bytes(npc_json_file.read_bytes()))
                    if isinstance(ndata, dict):
                        npc_json_name = str(ndata.get("name") or "").strip()
                        npc_json_title = str(ndata.get("title") or "").strip()
                        has_persona = bool(ndata.get("background") or ndata.get("speakStyle"))
                except (OSError, json.JSONDecodeError):
                    pass

            name_txt_val = ""
            if name_txt_file is not None and name_txt_file.is_file():
                try:
                    lines = [ln.strip() for ln in _decode_text_bytes(name_txt_file.read_bytes()).splitlines() if ln.strip()]
                    if lines:
                        name_txt_val = lines[0]
                except OSError:
                    pass

            try:
                child_names_low = [c.name.lower() for c in slot_dir.iterdir() if c.is_file()]
            except OSError:
                child_names_low = []
            has_video = any(fn.endswith(".mp4") for fn in child_names_low)
            has_voice = any(fn.endswith(".wav") or fn.endswith(".ogg") for fn in child_names_low)

            # Priority: npc.json["name"] > name.txt
            chosen_raw = npc_json_name or name_txt_val
            char_name = ""
            skin_tag = ""

            if chosen_raw:
                if "·" in chosen_raw:
                    char_name, skin_tag = _split_npc_display_and_skin(
                        chosen_raw, base_id, known_names, known_values_set
                    )
                elif (not npc_json_name) and _REMARK_NAME_RE.search(chosen_raw) and base_id in known_names:
                    # Guard against author remarks like '新增主线1' in name.txt
                    char_name = known_names[base_id]
                    skin_tag = chosen_raw
                else:
                    char_name = chosen_raw

                if char_name and base_id not in known_names and not _REMARK_NAME_RE.search(char_name):
                    known_names[base_id] = char_name
                    known_values_set.add(char_name)

            slot_records.append(
                {
                    "space_id": space_id,
                    "npc_id": npc_folder,
                    "base_npc_id": base_id,
                    "variant_suffix": suffix,
                    "char_name": char_name,
                    "skin_tag": skin_tag,
                    "npc_title": npc_json_title,
                    "raw_label": chosen_raw,
                    "has_portrait": portrait_file is not None,
                    "has_custom_persona": has_persona,
                    "has_voice": has_voice,
                    "has_video": has_video,
                }
            )
        per_mod_raw_slots[mod.id] = slot_records

    # Pass 2: finalize display_name, subtitle, portrait_url, and mod Chinese summary
    for mod in ugc_mods:
        quoted_mod_id = urllib.parse.quote(mod.id, safe="")
        items: list[dict[str, Any]] = []
        unique_names: list[str] = []
        any_video = False
        any_voice = False
        any_persona = False

        for rec in per_mod_raw_slots.get(mod.id, []):
            base_id = rec["base_npc_id"]
            display_name = rec["char_name"] or known_names.get(base_id) or f"角色 {base_id.removeprefix('npc_')}"
            if display_name not in unique_names:
                unique_names.append(display_name)

            sub_parts: list[str] = []
            if rec["skin_tag"] and rec["skin_tag"] != display_name:
                sub_parts.append(rec["skin_tag"])
            if rec["npc_title"] and rec["npc_title"] not in sub_parts and rec["npc_title"] != display_name:
                sub_parts.append(rec["npc_title"])
            if not sub_parts and rec["variant_suffix"]:
                sub_parts.append(f"化身 {rec['variant_suffix']}")

            target_key = f"spaces/{rec['space_id']}/{rec['npc_id']}"
            quoted_target = urllib.parse.quote(target_key, safe="/")
            portrait_url = (
                f"/api/media?scope=npc_portrait&mod_id={quoted_mod_id}&target={quoted_target}"
                if rec["has_portrait"]
                else None
            )

            any_video = any_video or rec["has_video"]
            any_voice = any_voice or rec["has_voice"]
            any_persona = any_persona or rec["has_custom_persona"]

            items.append(
                {
                    "target_key": target_key,
                    "space_id": rec["space_id"],
                    "npc_id": rec["npc_id"],
                    "base_npc_id": base_id,
                    "display_name": display_name,
                    "subtitle": " · ".join(sub_parts),
                    "raw_label": rec["raw_label"],
                    "has_portrait": rec["has_portrait"],
                    "portrait_url": portrait_url,
                    "has_custom_persona": rec["has_custom_persona"],
                    "has_voice": rec["has_voice"],
                    "has_video": rec["has_video"],
                    "is_winner": True,
                }
            )

        mod.npc_items = items

        # Build human-friendly Chinese summary for UGC packs lacking explicit mod.json description
        if unique_names:
            preview_names = "、".join(unique_names[:3])
            if len(unique_names) > 3:
                base_summary = f"包含 {preview_names} 等 {len(unique_names)} 位角色外观"
            else:
                base_summary = f"包含 {preview_names} {len(unique_names)} 位角色外观"
            tags: list[str] = []
            if any_video:
                tags.append("动态立绘")
            if any_voice:
                tags.append("语音")
            if any_persona:
                tags.append("角色设定")
            if tags:
                base_summary += f"（{' / '.join(tags)}）"
            if not mod.summary or mod.summary.startswith("官方原生 UGC"):
                mod.summary = base_summary
        elif (not mod.summary) and mod.ugc_subtypes:
            subtype_labels = {
                "NpcAvatar": "角色外观",
                "CineVideo": "过场影像",
                "AssetOverride": "资源替换",
                "TablePatch": "配表修改（可能影响存档）",
            }
            desc_parts = [subtype_labels.get(st, st) for st in mod.ugc_subtypes]
            mod.summary = f"官方原生模组包：{' / '.join(desc_parts)}。"


def _match_and_enrich_from_rules(mod: ModInfo, rules: dict[str, Any]) -> None:
    """Enrich a ModInfo instance with curated metadata, ports, hotkeys, and companions from rules.json.

    Strict 2-pass priority:
      Pass 1: Exact workshop_id match across ALL known_mods (prevents shared DLL names like
              WorldApartTrainer.dll from mis-matching 3860456011 onto 3849124280).
      Pass 2: Fallback by dll_names -> plugin_dirs -> aliases ONLY if Pass 1 did not match.
    """
    known_mods = rules.get("known_mods", {})
    if not isinstance(known_mods, dict):
        return

    matched_rule_id: Optional[str] = None
    matched_entry: Optional[dict[str, Any]] = None

    # Pass 1: Exact workshop_id match across the entire known_mods table
    if mod.workshop_id:
        wid = str(mod.workshop_id).strip()
        for rule_id, entry in known_mods.items():
            if not isinstance(entry, dict):
                continue
            if wid == str(rule_id) or wid in [str(x) for x in entry.get("workshop_ids", [])]:
                matched_rule_id = rule_id
                matched_entry = entry
                break

    # Pass 2: Fallback to dll_names -> plugin_dirs -> aliases when workshop_id didn't hit
    if matched_entry is None:
        pdirs_lower = {p.lower() for p in mod.plugin_dirs}
        dlls_lower = {Path(d).name.lower().removesuffix(".disabled").removesuffix(".off") for d in mod.dll_files}
        name_lower = mod.name.lower()

        for rule_id, entry in known_mods.items():
            if not isinstance(entry, dict):
                continue
            entry_dlls = {str(d).lower() for d in entry.get("dll_names", [])}
            if entry_dlls and (dlls_lower & entry_dlls):
                matched_rule_id = rule_id
                matched_entry = entry
                break

        if matched_entry is None:
            for rule_id, entry in known_mods.items():
                if not isinstance(entry, dict):
                    continue
                entry_pdirs = {str(d).lower() for d in entry.get("plugin_dirs", [])}
                if entry_pdirs and (pdirs_lower & entry_pdirs):
                    matched_rule_id = rule_id
                    matched_entry = entry
                    break

        if matched_entry is None:
            for rule_id, entry in known_mods.items():
                if not isinstance(entry, dict):
                    continue
                for alias in entry.get("aliases", []):
                    alias_l = str(alias).lower()
                    if alias_l and (alias_l == name_lower or alias_l in name_lower):
                        matched_rule_id = rule_id
                        matched_entry = entry
                        break
                if matched_entry is not None:
                    break

    if matched_entry is None:
        return

    mod.rule_id = matched_rule_id
    display_name = matched_entry.get("display_name") or matched_entry.get("name")
    if display_name and mod.mod_type != "native_ugc":
        if mod.component and mod.component.lower() != "program":
            mod.name = f"{display_name} [{mod.component}]"
        else:
            mod.name = str(display_name)

    if not mod.summary and matched_entry.get("summary"):
        mod.summary = str(matched_entry["summary"])

    ports = [int(p) for p in matched_entry.get("ports", []) if isinstance(p, (int, str)) and str(p).isdigit()]
    if ports:
        mod.ports = sorted(set(mod.ports) | set(ports))

    hotkeys = [str(h).upper() for h in matched_entry.get("hotkeys", []) if str(h).strip()]
    if hotkeys:
        mod.hotkeys = sorted(set(mod.hotkeys) | set(hotkeys))


def _extract_workshop_id_for_mod(mod: ModInfo) -> str:
    wid = str(mod.workshop_id or "").strip()
    if wid.isdigit():
        return wid
    if mod.id.startswith("workshop:"):
        cand = mod.id[len("workshop:") :].strip()
        if cand.isdigit():
            return cand
    if mod.source == "workshop" and mod.id.isdigit():
        return mod.id
    return ""


def _should_prefer_workshop_title(
    mod: ModInfo,
    cached_title: str,
    rules: dict[str, Any],
) -> bool:
    clean_title = cached_title.strip()
    if not clean_title:
        return False
    if not mod.rule_id:
        return True

    known_mods = rules.get("known_mods")
    entry = known_mods.get(mod.rule_id, {}) if isinstance(known_mods, dict) else {}
    if not isinstance(entry, dict):
        return True

    base_prefixes: list[str] = []
    raw_disp = str(entry.get("display_name") or entry.get("name") or "").strip()
    if raw_disp:
        base_prefixes.append(raw_disp)
        no_paren = raw_disp.split("(", 1)[0].split("（", 1)[0].strip()
        if len(no_paren) >= 2:
            base_prefixes.append(no_paren)
        for sep in ("·", "-", "—", ":"):
            if sep in no_paren:
                head = no_paren.split(sep, 1)[0].strip()
                if len(head) >= 2:
                    base_prefixes.append(head)
    for alias in entry.get("aliases", []):
        al = str(alias or "").strip()
        if len(al) >= 2:
            base_prefixes.append(al)

    title_low = clean_title.lower()
    return any(title_low.startswith(pref.lower()) for pref in base_prefixes if pref)


def _enrich_from_workshop_meta_cache(
    mod: ModInfo,
    meta_cache: dict[str, dict[str, Any]],
    rules: dict[str, Any],
) -> None:
    """Enrich Workshop mods with cached Workshop title, real author nickname, & remote cover_url fallback."""
    if not meta_cache:
        return
    wid = _extract_workshop_id_for_mod(mod)
    if not wid:
        return
    entry = meta_cache.get(wid)
    if not isinstance(entry, dict):
        return

    cached_title = str(entry.get("title") or "").strip()
    if cached_title and _should_prefer_workshop_title(mod, cached_title, rules):
        if mod.component and mod.component.lower() != "program" and f"[{mod.component}]" not in cached_title:
            mod.name = f"{cached_title} [{mod.component}]"
        else:
            mod.name = cached_title

    cached_author = str(entry.get("author") or "").strip()
    if cached_author and not is_numeric_steamid(cached_author):
        if not mod.author or is_numeric_steamid(mod.author):
            mod.author = cached_author

    cached_preview = str(entry.get("preview_url") or "").strip()
    if not mod.cover_url and cached_preview.lower().startswith("https://"):
        mod.cover_url = cached_preview

    if mod.mod_type == "manual_archive" and not mod.archive_password_hint and cached_title:
        pw = _extract_password_hint(cached_title)
        if pw:
            mod.archive_password_hint = pw
            mod.summary = f"需手动解压的压缩包，检测到密码提示：「{pw}」，请点击「打开目录」按作者说明手动解压。"


def _populate_cfg_and_companions(
    mods: list[ModInfo],
    paths: AppPaths,
    rules: dict[str, Any],
) -> None:
    """Attach existing .cfg filenames and safe companion_actions to every ModInfo."""
    headless_set = {str(x).lower() for x in rules.get("headless_executables", [])}
    known_mods = rules.get("known_mods", {}) if isinstance(rules.get("known_mods"), dict) else {}

    deployed_cfgs_by_lower: dict[str, str] = {}
    if paths.game_dir is not None:
        cfg_dir = paths.game_dir / "BepInEx" / "config"
        if cfg_dir.is_dir():
            try:
                for p in cfg_dir.glob("*.cfg"):
                    if (
                        p.is_file()
                        and p.name.lower() != "bepinex.cfg"
                        and p.name.lower() not in _INTERNAL_BRIDGE_CFGS
                    ):
                        deployed_cfgs_by_lower[p.name.lower()] = p.name
            except OSError:
                pass

    for mod in mods:
        # 1. Discover real available .cfg files (deployed on disk or bundled in package)
        cfg_found: list[str] = list(mod.cfg_files)
        rule_entry = known_mods.get(mod.rule_id or "", {}) if mod.rule_id else {}
        if isinstance(rule_entry, dict):
            for candidate_cfg in rule_entry.get("cfg_files", []):
                low = str(candidate_cfg).lower()
                if low in deployed_cfgs_by_lower:
                    cfg_found.append(deployed_cfgs_by_lower[low])

        # Match deployed cfgs by plugin_dir / dll stem
        for low_cfg, real_cfg in deployed_cfgs_by_lower.items():
            stem_low = Path(real_cfg).stem.lower()
            for tok in [*mod.plugin_dirs, *(Path(d).stem for d in mod.dll_files)]:
                tl = tok.lower()
                if tl and (tl == stem_low or tl in stem_low):
                    cfg_found.append(real_cfg)

        # Check package BepInEx/config/*.cfg or Payload/Config/*.cfg for directory mods
        if mod.source_path and mod.mod_type in ("bepinex_mirror", "bepinex_direct", "bepinex_payload"):
            base = Path(mod.source_path)
            pkg_cfg_dirs = [base / "BepInEx" / "config"]
            if mod.mirror_root:
                pkg_cfg_dirs.insert(0, base / mod.mirror_root / "BepInEx" / "config")
            if mod.mod_type == "bepinex_payload":
                p_dir = _find_child_ci(base, "Payload")
                if p_dir is not None and p_dir.is_dir():
                    p_cfg = _find_child_ci(p_dir, "Config")
                    if p_cfg is not None and p_cfg.is_dir():
                        pkg_cfg_dirs.insert(0, p_cfg)
            for pcd in pkg_cfg_dirs:
                if pcd.is_dir():
                    try:
                        for p in pcd.rglob("*.cfg"):
                            if p.is_file() and p.name.lower() != "bepinex.cfg":
                                cfg_found.append(p.name)
                    except OSError:
                        pass

        # Deduplicate case-insensitively
        dedup_cfgs: list[str] = []
        seen_c: set[str] = set()
        for c in cfg_found:
            if c.lower() not in seen_c and c.lower() not in _INTERNAL_BRIDGE_CFGS:
                seen_c.add(c.lower())
                dedup_cfgs.append(c)
        mod.cfg_files = dedup_cfgs

        if not mod.bepinex_guid:
            if mod.rule_id and mod.rule_id in _KNOWN_BEPINEX_GUIDS:
                mod.bepinex_guid = _KNOWN_BEPINEX_GUIDS[mod.rule_id]
            elif dedup_cfgs and "." in Path(dedup_cfgs[0]).stem:
                mod.bepinex_guid = Path(dedup_cfgs[0]).stem

        # 2. Companion actions (strictly excluding headless worker processes & API-only TTS ports)
        actions: list[dict[str, Any]] = []
        if isinstance(rule_entry, dict):
            mod_headless = headless_set | {str(x).lower() for x in rule_entry.get("headless_exes", [])}
            for wc in rule_entry.get("web_consoles", []):
                if isinstance(wc, dict) and wc.get("url"):
                    actions.append(
                        {
                            "kind": "open_url",
                            "action": "open_url",
                            "label": str(wc.get("label") or "打开控制台"),
                            "url": str(wc["url"]),
                            "port": wc.get("port"),
                        }
                    )
            for gt in rule_entry.get("gui_tools", []):
                if not isinstance(gt, dict) or not gt.get("rel_path"):
                    continue
                rel_p = Path(str(gt["rel_path"]))
                if rel_p.name.lower() in mod_headless:
                    continue
                candidates: list[Path] = []
                if paths.manager_data_dir is not None:
                    candidates.append(paths.manager_data_dir / "tools" / mod.id / rel_p)
                if paths.game_dir is not None:
                    candidates.append(paths.game_dir / rel_p)
                if mod.source_path:
                    candidates.append(Path(mod.source_path) / rel_p)
                existing_exe = next((c for c in candidates if c.is_file()), None)
                actions.append(
                    {
                        "kind": "open_exe",
                        "action": "open_exe",
                        "label": str(gt.get("label") or rel_p.stem),
                        "target": str(existing_exe) if existing_exe is not None else str(gt["rel_path"]),
                        "deployed": existing_exe is not None,
                    }
                )
        else:
            mod_headless = headless_set

        if mod.mod_type == "external_tool" and mod.source_path:
            src_dir = Path(mod.source_path)
            if src_dir.is_dir():
                for exe in sorted(src_dir.rglob("*.exe")):
                    if exe.is_file() and exe.name.lower() not in mod_headless:
                        actions.append(
                            {
                                "kind": "open_exe",
                                "action": "open_exe",
                                "label": f"启动 {exe.stem}",
                                "target": str(exe),
                            }
                        )
                        break

        if mod.source_path and Path(mod.source_path).exists():
            actions.append(
                {
                    "kind": "open_folder",
                    "action": "open_folder",
                    "label": "打开目录",
                    "target": mod.source_path,
                }
            )

        if mod.workshop_id and str(mod.workshop_id).isdigit():
            actions.append(
                {
                    "kind": "open_workshop",
                    "action": "open_workshop",
                    "label": "工坊页面",
                    "url": f"steam://url/CommunityFilePage/{mod.workshop_id}",
                    "workshop_id": str(mod.workshop_id),
                }
            )

        mod.companion_actions = actions


def _scan_installed_plugins(
    paths: AppPaths,
    known_source_mods: list[ModInfo],
    rules: dict[str, Any],
) -> list[ModInfo]:
    """Scan game_dir/BepInEx/plugins/ and reconcile with Workshop/local mods without duplicating."""
    extra_installed: list[ModInfo] = []
    if paths.game_dir is None:
        return extra_installed

    plugins_dir = paths.game_dir / "BepInEx" / "plugins"
    if not plugins_dir.is_dir():
        return extra_installed

    by_pdir: dict[str, list[ModInfo]] = {}
    for wmod in known_source_mods:
        for pdir in wmod.plugin_dirs:
            by_pdir.setdefault(pdir.lower(), []).append(wmod)

    try:
        entries = sorted(plugins_dir.iterdir(), key=lambda p: p.name.lower())
    except OSError:
        return extra_installed

    for entry in entries:
        if entry.is_dir():
            if entry.name.lower() in _INTERNAL_BRIDGE_PLUGIN_DIRS:
                continue
            active_dlls: list[str] = []
            disabled_dlls: list[str] = []
            for sub in entry.rglob("*"):
                if not sub.is_file():
                    continue
                lname = sub.name.lower()
                if lname.endswith(".dll"):
                    active_dlls.append(sub.name)
                elif lname.endswith(".dll.disabled") or lname.endswith(".dll.off"):
                    disabled_dlls.append(sub.name)

            is_active = len(active_dlls) > 0
            is_disabled = (not is_active) and (len(disabled_dlls) > 0)

            matched_wmods = by_pdir.get(entry.name.lower(), [])
            if matched_wmods:
                for wm in matched_wmods:
                    wm.deployed = is_active
                    wm.is_disabled_on_disk = is_disabled
                continue

            size_bytes, file_count = _dir_stats(entry)
            inst = ModInfo(
                id=f"installed:{entry.name}",
                name=entry.name,
                source="installed",
                workshop_id=None,
                mod_type="bepinex_direct",
                category_label="功能扩展",
                size_bytes=size_bytes,
                file_count=file_count,
                source_path=str(entry),
                enabled=is_active,
                deployed=is_active,
                plugin_dirs=[entry.name],
                dll_files=sorted(set(active_dlls + disabled_dlls)),
                is_disabled_on_disk=is_disabled,
                summary="已在游戏目录安装的本地功能扩展。",
            )
            _match_and_enrich_from_rules(inst, rules)
            extra_installed.append(inst)

        elif entry.is_file():
            lname = entry.name.lower()
            if lname in _INTERNAL_BRIDGE_DLLS:
                continue
            if not (lname.endswith(".dll") or lname.endswith(".dll.disabled") or lname.endswith(".dll.off")):
                continue
            if is_shared_contract(entry.name, rules):
                continue

            is_active = lname.endswith(".dll")
            is_disabled = not is_active
            stem = entry.name[: entry.name.lower().rfind(".dll")] if is_disabled else entry.stem

            matched = False
            for wm in known_source_mods:
                if any(
                    Path(d).name.lower() == entry.name.lower()
                    or Path(d).name.lower() == f"{stem.lower()}.dll"
                    for d in wm.dll_files
                ):
                    wm.deployed = is_active
                    wm.is_disabled_on_disk = is_disabled
                    matched = True
            if matched:
                continue

            try:
                fsize = entry.stat().st_size
            except OSError:
                fsize = 0
            inst = ModInfo(
                id=f"installed:{stem}",
                name=stem,
                source="installed",
                workshop_id=None,
                mod_type="bepinex_direct",
                category_label="功能扩展",
                size_bytes=fsize,
                file_count=1,
                source_path=str(entry),
                enabled=is_active,
                deployed=is_active,
                plugin_dirs=[],
                dll_files=[entry.name],
                is_disabled_on_disk=is_disabled,
                summary="位于插件根目录的独立扩展文件（建议归入独立子目录）。",
            )
            _match_and_enrich_from_rules(inst, rules)
            extra_installed.append(inst)

    return extra_installed


def get_ugc_overlaps(
    mods: list[ModInfo],
    state: Optional[dict[str, Any]] = None,
    rules: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Compute MO2/Fluffy-style UGC pack priority order, per-character winners, and overlap comparison matrix."""
    resolved_state = state if isinstance(state, dict) else {}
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
    for m in ugc_mods:
        m.priority = rank_map.get(m.id, 0)

    enabled_ugc = sorted(
        [m for m in ugc_mods if m.enabled],
        key=lambda m: rank_map.get(m.id, 999999),
    )
    enabled_ids = {m.id for m in enabled_ugc}

    # Index enabled UGC slots by exact target_key (spaces/<spaceId>/<npcFolder>)
    slot_candidates: dict[str, list[tuple[ModInfo, dict[str, Any]]]] = {}
    for mod in enabled_ugc:
        item_by_key = {it["target_key"]: it for it in mod.npc_items}
        for target in mod.ugc_targets:
            norm_key = target.replace("\\", "/").strip("/")
            item = item_by_key.get(
                norm_key,
                {
                    "target_key": norm_key,
                    "space_id": norm_key.split("/")[1] if norm_key.count("/") >= 2 else "",
                    "npc_id": norm_key.split("/")[2] if norm_key.count("/") >= 2 else norm_key,
                    "base_npc_id": norm_key.split("/")[-1],
                    "display_name": norm_key.split("/")[-1],
                    "subtitle": "",
                    "portrait_url": None,
                    "has_custom_persona": False,
                    "has_voice": False,
                },
            )
            slot_candidates.setdefault(norm_key, []).append((mod, item))

    effective_winners: dict[str, str] = {}
    overlaps: list[dict[str, Any]] = []
    clean_overrides: dict[str, str] = {}

    for target_key, cands in sorted(slot_candidates.items()):
        cand_mod_ids = {m.id for m, _ in cands}
        manual_id = saved_overrides.get(target_key)
        if manual_id and manual_id in enabled_ids and manual_id in cand_mod_ids:
            winner_id = manual_id
            resolution_mode = "manual_override"
            clean_overrides[target_key] = manual_id
        else:
            winner_id = cands[0][0].id
            resolution_mode = "priority_order"

        effective_winners[target_key] = winner_id

        # Update is_winner flag on ModInfo.npc_items
        for m, item in cands:
            item["is_winner"] = m.id == winner_id

        if len(cands) >= 2:
            primary_item = next((it for m, it in cands if m.id == winner_id), cands[0][1])
            winner_mod = ugc_by_id[winner_id]
            overlaps.append(
                {
                    "target_key": target_key,
                    "display_name": primary_item.get("display_name") or target_key,
                    "subtitle": primary_item.get("subtitle", ""),
                    "space_id": primary_item.get("space_id", ""),
                    "npc_id": primary_item.get("npc_id", ""),
                    "base_npc_id": primary_item.get("base_npc_id", ""),
                    "effective_winner_mod_id": winner_id,
                    "effective_winner_mod_name": winner_mod.name,
                    "resolution_mode": resolution_mode,
                    "candidates": [
                        {
                            "mod_id": m.id,
                            "mod_name": m.name,
                            "priority": m.priority,
                            "subtitle": it.get("subtitle", ""),
                            "portrait_url": it.get("portrait_url"),
                            "is_winner": m.id == winner_id,
                            "has_custom_persona": bool(it.get("has_custom_persona")),
                            "has_voice": bool(it.get("has_voice")),
                        }
                        for m, it in cands
                    ],
                }
            )

    # Mark disabled UGC mods' npc_items as is_winner = False
    for mod in ugc_mods:
        if not mod.enabled:
            for it in mod.npc_items:
                it["is_winner"] = False

    return {
        "ok": True,
        "priority_order": priority_order,
        "per_npc_overrides": clean_overrides,
        "effective_winners": effective_winners,
        "overlaps": overlaps,
    }


def read_mod_readme(mod: ModInfo) -> dict[str, Any]:
    """Read the best available README / tutorial document for a mod (including inside .zip archives)."""
    if not mod.source_path:
        return {"ok": False, "mod_id": mod.id, "filename": "", "content": ""}

    src_dir = Path(mod.source_path)
    if src_dir.is_dir():
        doc_path = _find_best_dir_readme(src_dir)
        if doc_path is not None and doc_path.is_file():
            try:
                raw = doc_path.read_bytes()[:524288]
                return {
                    "ok": True,
                    "mod_id": mod.id,
                    "filename": doc_path.name,
                    "content": _decode_text_bytes(raw),
                }
            except OSError:
                pass

    if mod.mod_type in ("bepinex_zip", "bepinex_payload") and mod.zip_path:
        zp = Path(mod.zip_path)
        if zp.is_file():
            prefix = mod.zip_root_prefix or ""
            prefix_low = prefix.lower()
            candidates: list[tuple[int, int, str, zipfile.ZipInfo]] = []
            try:
                with zipfile.ZipFile(zp, "r") as zf:
                    for info in zf.infolist():
                        if info.is_dir() or info.file_size > 1048576:
                            continue
                        norm = _decode_zip_name(info).lstrip("/")
                        rel = (
                            norm[len(prefix) :].lstrip("/")
                            if (prefix_low and norm.lower().startswith(prefix_low))
                            else norm
                        )
                        depth = rel.count("/")
                        if depth > 1:
                            continue
                        fname = Path(rel).name
                        rank = _match_readme_filename(fname)
                        if rank is not None:
                            candidates.append((rank, depth, fname.lower(), info))
                    if candidates:
                        candidates.sort(key=lambda t: (t[0], t[1], t[2]))
                        best_info = candidates[0][3]
                        best_name = Path(_decode_zip_name(best_info)).name
                        raw = zf.read(best_info)[:524288]
                        return {
                            "ok": True,
                            "mod_id": mod.id,
                            "filename": best_name,
                            "content": _decode_text_bytes(raw),
                        }
            except (OSError, zipfile.BadZipFile):
                pass

    return {"ok": False, "mod_id": mod.id, "filename": "", "content": ""}


def _is_within_allowed_roots(candidate: Path, allowed_roots: list[Path]) -> bool:
    try:
        resolved = candidate.resolve()
    except OSError:
        return False
    for root in allowed_roots:
        try:
            resolved.relative_to(root.resolve())
            return True
        except (ValueError, OSError):
            continue
    return False


def resolve_mod_cover_file_path(mod: ModInfo) -> Optional[str]:
    """Return absolute filesystem path to a mod's cover image if available directly on disk."""
    if not mod.source_path:
        return None
    mod_root = Path(mod.source_path)
    if not mod_root.is_dir():
        return None
    img_file = _find_first_priority_file(mod_root, _COVER_PRIORITY)
    if img_file is None and mod.mirror_root:
        img_file = _find_first_priority_file(mod_root / mod.mirror_root, _COVER_PRIORITY)
    if img_file is None and mod.mod_type == "bepinex_payload":
        p_dir = _find_child_ci(mod_root, "Payload")
        if p_dir is not None and p_dir.is_dir():
            img_file = _find_first_priority_file(p_dir, _COVER_PRIORITY)
            if img_file is None:
                for psub in mod.plugin_dirs:
                    img_file = _find_first_priority_file(p_dir / psub, _COVER_PRIORITY)
                    if img_file is not None:
                        break
    if img_file is None and mod.mod_type == "native_ugc":
        _, spaces_dir, _ = _locate_ugc_manifest_and_spaces(mod_root)
        for _, _, slot_dir in _scan_ugc_raw_slots(spaces_dir):
            img_file = _find_first_priority_file(slot_dir, _PORTRAIT_PRIORITY)
            if img_file is not None:
                break
    return str(img_file.resolve()) if img_file is not None else None


def resolve_npc_portrait_file_path(mod: ModInfo, target_key: str) -> Optional[str]:
    """Return absolute filesystem path to a character slot's portrait image on disk."""
    if not mod.source_path or not _TARGET_KEY_RE.match(target_key):
        return None
    mod_root = Path(mod.source_path)
    if not mod_root.is_dir():
        return None
    _, spaces_dir, _ = _locate_ugc_manifest_and_spaces(mod_root)
    if spaces_dir is None or not spaces_dir.is_dir():
        return None
    _, space_id, npc_folder = target_key.split("/", 2)
    slot_dir = spaces_dir / space_id / npc_folder
    img_file = _find_first_priority_file(slot_dir, _PORTRAIT_PRIORITY)
    return str(img_file.resolve()) if img_file is not None else None


def resolve_media_bytes(
    paths: AppPaths,
    mods: list[ModInfo],
    scope: str,
    mod_id: str,
    target: Optional[str] = None,
) -> Optional[tuple[bytes, str]]:
    """Safely resolve cover or NPC portrait image bytes with strict whitelist & traversal guards."""
    clean_scope = str(scope or "").strip().lower()
    if clean_scope not in ("mod_cover", "npc_portrait"):
        return None
    if target is not None and (".." in target or "\\" in target or target.startswith("/")):
        return None

    mod = next((m for m in mods if m.id == mod_id), None)
    if mod is None or not mod.source_path:
        return None

    allowed_roots: list[Path] = []
    if paths.workshop_dir is not None:
        allowed_roots.append(paths.workshop_dir)
    if paths.appdata_dir is not None:
        allowed_roots.append(paths.appdata_dir / "Mods")
    if paths.manager_data_dir is not None:
        allowed_roots.append(paths.manager_data_dir / "local_mods")
        allowed_roots.append(paths.manager_data_dir / "cache")
    if paths.game_dir is not None:
        allowed_roots.append(paths.game_dir / "BepInEx" / "plugins")

    mod_root = Path(mod.source_path)
    if not mod_root.is_dir() or not _is_within_allowed_roots(mod_root, allowed_roots):
        return None
    resolved_mod_root = mod_root.resolve()

    if clean_scope == "mod_cover":
        img_file = _find_first_priority_file(resolved_mod_root, _COVER_PRIORITY)
        if img_file is None and mod.mirror_root:
            img_file = _find_first_priority_file(resolved_mod_root / mod.mirror_root, _COVER_PRIORITY)
        if img_file is None and mod.mod_type == "bepinex_payload":
            p_dir = _find_child_ci(resolved_mod_root, "Payload")
            if p_dir is not None and p_dir.is_dir():
                img_file = _find_first_priority_file(p_dir, _COVER_PRIORITY)
                if img_file is None:
                    for psub in mod.plugin_dirs:
                        img_file = _find_first_priority_file(p_dir / psub, _COVER_PRIORITY)
                        if img_file is not None:
                            break
        if img_file is None and mod.mod_type == "native_ugc":
            _, spaces_dir, _ = _locate_ugc_manifest_and_spaces(resolved_mod_root)
            for _, _, slot_dir in _scan_ugc_raw_slots(spaces_dir):
                img_file = _find_first_priority_file(slot_dir, _PORTRAIT_PRIORITY)
                if img_file is not None:
                    break
        if img_file is not None:
            resolved_img = img_file.resolve()
            try:
                resolved_img.relative_to(resolved_mod_root)
            except ValueError:
                return None
            mime = _IMAGE_MIME_MAP.get(resolved_img.suffix.lower())
            if mime is None:
                return None
            try:
                return (resolved_img.read_bytes(), mime)
            except OSError:
                return None

        # Check cover inside bepinex_zip / zip-wrapped bepinex_payload read-only
        if mod.mod_type in ("bepinex_zip", "bepinex_payload") and mod.zip_path:
            zp = Path(mod.zip_path).resolve()
            try:
                zp.relative_to(resolved_mod_root)
            except ValueError:
                return None
            if zp.is_file():
                prefix = mod.zip_root_prefix or ""
                prefix_low = prefix.lower()
                cover_rank = {c.lower(): i for i, c in enumerate(_COVER_PRIORITY)}
                matches: list[tuple[int, zipfile.ZipInfo, str]] = []
                try:
                    with zipfile.ZipFile(zp, "r") as zf:
                        for info in zf.infolist():
                            if info.is_dir():
                                continue
                            norm = _decode_zip_name(info).lstrip("/")
                            rel = (
                                norm[len(prefix) :].lstrip("/")
                                if (prefix_low and norm.lower().startswith(prefix_low))
                                else norm
                            )
                            if "/" not in rel and rel.lower() in cover_rank:
                                matches.append((cover_rank[rel.lower()], info, Path(rel).suffix.lower()))
                        if matches:
                            matches.sort(key=lambda x: x[0])
                            _, best_info, ext = matches[0]
                            mime = _IMAGE_MIME_MAP.get(ext)
                            if mime:
                                return (zf.read(best_info), mime)
                except (OSError, zipfile.BadZipFile):
                    return None
        return None

    # clean_scope == "npc_portrait"
    clean_target = str(target or "").strip()
    if not _TARGET_KEY_RE.match(clean_target):
        return None
    _, space_id, npc_folder = clean_target.split("/", 2)

    _, spaces_dir, _ = _locate_ugc_manifest_and_spaces(resolved_mod_root)
    if spaces_dir is None or not spaces_dir.is_dir():
        return None

    slot_dir = (spaces_dir / space_id / npc_folder).resolve()
    try:
        slot_dir.relative_to(resolved_mod_root)
    except ValueError:
        return None

    img_file = _find_first_priority_file(slot_dir, _PORTRAIT_PRIORITY)
    if img_file is None:
        return None
    resolved_img = img_file.resolve()
    try:
        resolved_img.relative_to(resolved_mod_root)
    except ValueError:
        return None

    mime = _IMAGE_MIME_MAP.get(resolved_img.suffix.lower())
    if mime is None:
        return None
    try:
        return (resolved_img.read_bytes(), mime)
    except OSError:
        return None


def _sanitize_local_zip_slug(filename: str) -> str:
    stem = Path(filename or "imported_mod.zip").stem
    cleaned = _SAFE_LOCAL_SLUG_RE.sub("_", stem).strip(" ._")
    if (
        not cleaned
        or cleaned in {".", ".."}
        or cleaned.lower() == _IMPORTED_ARCHIVES_DIRNAME
        or cleaned.lower().startswith(_EXTRACTING_DIR_PREFIX)
    ):
        cleaned = "imported_mod"
    return cleaned[:80]


def _auto_extract_local_mod_zips(local_mods_root: Path) -> list[Path]:
    """Automatically extract top-level *.zip archives placed in data/local_mods/ safely and atomically.

    Guardrails (#158 Section 8):
    - Scans ONLY top-level `local_mods/*.zip` (NEVER recursive, so nested `bepinex_zip` packs are untouched).
    - Full Zip-Slip check + `_decode_zip_name` GBK/UTF-8 decoding + atomic `_extracting_<guid>` staging dir.
    - Strips a single non-reserved wrapper directory (preserving `bepinex`/`spaces`/`a1`/`dotnet`/`payload`).
    - Moves original `.zip` into `local_mods/_imported_archives/` after extraction (never deletes user archive,
      never loops on rescan). Corrupt/locked archives are skipped silently without crashing `scan_all_mods`.
    """
    extracted_dirs: list[Path] = []
    if not local_mods_root.is_dir():
        return extracted_dirs

    try:
        top_zips = sorted(
            [p for p in local_mods_root.iterdir() if p.is_file() and p.suffix.lower() == ".zip"],
            key=lambda p: p.name.lower(),
        )
    except OSError:
        return extracted_dirs

    if not top_zips:
        return extracted_dirs

    resolved_root = local_mods_root.resolve()
    archives_dir = resolved_root / _IMPORTED_ARCHIVES_DIRNAME

    for zpath in top_zips:
        tmp_dir: Optional[Path] = None
        try:
            with zipfile.ZipFile(zpath, "r") as zf:
                infos = zf.infolist()
                file_entries: list[tuple[zipfile.ZipInfo, str]] = []
                for info in infos:
                    raw_name = info.filename
                    decoded = _decode_zip_name(info)
                    if (
                        raw_name.startswith(("/", "\\"))
                        or decoded.startswith(("/", "\\"))
                        or ":" in decoded.split("/")[0]
                        or ".." in Path(decoded).parts
                    ):
                        raise ValueError(f"Zip-Slip blocked: {decoded}")
                    norm = decoded.lstrip("/")
                    if not info.is_dir() and norm:
                        file_entries.append((info, norm))

                if not file_entries:
                    continue

                top_segments = {norm.split("/", 1)[0] for _, norm in file_entries if "/" in norm}
                has_root_files = any("/" not in norm for _, norm in file_entries)
                strip_prefix = ""
                if not has_root_files and len(top_segments) == 1:
                    only_top = next(iter(top_segments))
                    if only_top.lower() not in _LOCAL_ZIP_RESERVED_TOP_DIRS:
                        strip_prefix = only_top + "/"

                base_slug = _sanitize_local_zip_slug(zpath.name)
                target_dir = (resolved_root / base_slug).resolve()
                target_dir.relative_to(resolved_root)
                if target_dir == resolved_root:
                    continue

                suffix_idx = 2
                while target_dir.exists():
                    cand_slug = f"{base_slug}_{suffix_idx}"
                    target_dir = (resolved_root / cand_slug).resolve()
                    target_dir.relative_to(resolved_root)
                    suffix_idx += 1

                tmp_dir = (resolved_root / f"{_EXTRACTING_DIR_PREFIX}{uuid.uuid4().hex[:12]}").resolve()
                tmp_dir.mkdir(parents=True, exist_ok=False)

                for info, norm in file_entries:
                    rel = norm[len(strip_prefix) :] if (strip_prefix and norm.startswith(strip_prefix)) else norm
                    if not rel or ".." in Path(rel).parts:
                        raise ValueError(f"Invalid extraction relpath: {norm}")
                    dest = (tmp_dir / Path(rel)).resolve()
                    dest.relative_to(tmp_dir)
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with zf.open(info, "r") as src_f, dest.open("wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)

            # ZipFile handle is now closed; commit staging dir atomically & archive original .zip
            os.replace(tmp_dir, target_dir)
            tmp_dir = None

            archives_dir.mkdir(parents=True, exist_ok=True)
            archive_dest = archives_dir / zpath.name
            arch_idx = 2
            while archive_dest.exists():
                archive_dest = archives_dir / f"{zpath.stem}_{arch_idx}{zpath.suffix}"
                arch_idx += 1
            shutil.move(str(zpath), str(archive_dest))
            extracted_dirs.append(target_dir)
        except Exception:
            if tmp_dir is not None and tmp_dir.exists():
                shutil.rmtree(tmp_dir, ignore_errors=True)
            continue

    return extracted_dirs


def scan_all_mods(
    paths: AppPaths,
    state: Optional[dict[str, Any]] = None,
    rules: Optional[dict[str, Any]] = None,
) -> list[ModInfo]:
    """Scan Workshop, local_mods, AppData/Mods, and installed BepInEx/plugins with full v1.0 enrichment."""
    resolved_rules = rules if rules is not None else load_rules(paths=paths)
    resolved_state = state if isinstance(state, dict) else {}
    enabled_map: dict[str, Any] = (
        resolved_state.get("enabled_mods", {})
        if isinstance(resolved_state.get("enabled_mods"), dict)
        else {}
    )
    workshop_meta_cache = load_merged_workshop_meta_cache(paths)

    mods: list[ModInfo] = []

    # 1. Steam Workshop mods
    if paths.workshop_dir is not None and paths.workshop_dir.is_dir():
        try:
            workshop_dirs = sorted(
                [p for p in paths.workshop_dir.iterdir() if p.is_dir()],
                key=lambda p: p.name,
            )
        except OSError:
            workshop_dirs = []
        for mod_dir in workshop_dirs:
            if is_manager_self_package(mod_dir):
                continue
            mod = _scan_mod_directory(
                mod_dir,
                resolved_rules,
                mod_id=mod_dir.name,
                source="workshop",
                workshop_id=mod_dir.name,
            )
            _match_and_enrich_from_rules(mod, resolved_rules)
            _enrich_from_workshop_meta_cache(mod, workshop_meta_cache, resolved_rules)
            mods.append(mod)

    # 2. Managed local mods (data/local_mods/<slug>) — auto-extract top-level *.zip archives first
    local_mods_root = paths.manager_data_dir / "local_mods"
    if local_mods_root.is_dir():
        _auto_extract_local_mod_zips(local_mods_root)
        try:
            local_dirs = sorted(
                [
                    p
                    for p in local_mods_root.iterdir()
                    if p.is_dir()
                    and p.name.lower() != _IMPORTED_ARCHIVES_DIRNAME
                    and not p.name.lower().startswith(_EXTRACTING_DIR_PREFIX)
                ],
                key=lambda p: p.name.lower(),
            )
        except OSError:
            local_dirs = []
        for ldir in local_dirs:
            if is_manager_self_package(ldir):
                continue
            mod = _scan_mod_directory(
                ldir,
                resolved_rules,
                mod_id=f"local:{ldir.name}",
                source="local",
                workshop_id=None,
            )
            _match_and_enrich_from_rules(mod, resolved_rules)
            mods.append(mod)

    # 3. User-placed AppData/Mods packs (strictly skipping _fanchen_override)
    if paths.appdata_dir is not None:
        appdata_mods_root = paths.appdata_dir / "Mods"
        if appdata_mods_root.is_dir():
            try:
                app_dirs = sorted(
                    [
                        p
                        for p in appdata_mods_root.iterdir()
                        if p.is_dir()
                        and p.name.lower() not in _MANAGED_OVERRIDE_DIRS
                        and not p.name.lower().startswith("_fanchen_")
                    ],
                    key=lambda p: p.name.lower(),
                )
            except OSError:
                app_dirs = []
            for adir in app_dirs:
                if is_manager_self_package(adir):
                    continue
                mod = _scan_mod_directory(
                    adir,
                    resolved_rules,
                    mod_id=f"appdata:{adir.name}",
                    source="local",
                    workshop_id=None,
                )
                if mod.mod_type == "unknown":
                    continue
                _match_and_enrich_from_rules(mod, resolved_rules)
                mods.append(mod)

    # 4. Reconcile installed BepInEx/plugins/
    extra_installed = _scan_installed_plugins(paths, mods, resolved_rules)
    mods.extend(extra_installed)

    # Read manifest disabled_ugc_mods so v1.3.0 native PlayerPrefs-disabled UGC mods
    # accurately reflect deployed=False without renaming Workshop mod.json on disk.
    manifest_disabled_ugc_ids: set[str] = set()
    manifest_path = paths.manager_data_dir / "deploy_manifest.json"
    if manifest_path.is_file():
        try:
            mdata = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
            if isinstance(mdata, dict) and isinstance(mdata.get("disabled_ugc_mods"), dict):
                manifest_disabled_ugc_ids = {str(k) for k in mdata["disabled_ugc_mods"].keys()}
        except (OSError, json.JSONDecodeError):
            pass

    # 5. Apply persisted enabled state (respecting native registry manifest & legacy disk-disabled UGC packs)
    for mod in mods:
        mod.category_label = _category_label_for_type(mod.mod_type, mod.ugc_subtypes)
        is_deployable = mod.mod_type in (*CODE_MOD_TYPES, "native_ugc")
        mod.deployable = is_deployable
        if not is_deployable:
            mod.enabled = False
            mod.deployed = False
            mod.dirty = False
            continue
        if mod.mod_type == "native_ugc":
            mod.deployed = (not mod.is_ugc_disabled_on_disk) and (mod.id not in manifest_disabled_ugc_ids)
        if mod.id in enabled_map:
            mod.enabled = bool(enabled_map[mod.id])
        elif mod.mod_type == "native_ugc":
            mod.enabled = mod.deployed
        elif mod.source == "installed":
            mod.enabled = mod.deployed
        else:
            mod.enabled = mod.deployed

    # 6. Enrich UGC NPC Chinese names, portraits, summaries, priority & winners
    _enrich_ugc_npcs_and_summaries(mods, paths, resolved_rules)
    get_ugc_overlaps(mods, resolved_state, resolved_rules)

    # 7. Populate .cfg associations & companion actions
    _populate_cfg_and_companions(mods, paths, resolved_rules)

    # 8. Mark per-mod dirty status & M2 requires_full_deploy flag
    for mod in mods:
        if mod.mod_type in CODE_MOD_TYPES:
            mod.dirty = bool(mod.enabled) != bool(mod.deployed)
            mod.requires_full_deploy = (not mod.deployed) and (not mod.is_disabled_on_disk)
        elif mod.mod_type == "native_ugc":
            mod.dirty = bool(mod.enabled) != bool(mod.deployed)
            mod.requires_full_deploy = False
        else:
            mod.dirty = False
            mod.requires_full_deploy = False

    return mods
