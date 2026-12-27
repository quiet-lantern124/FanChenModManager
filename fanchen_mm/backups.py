"""Save & settings snapshot vault for 凡尘模组盒子 (FanChenModManager) v1.0.

Creates, lists, restores, and deletes zip snapshots of:
- AppData/LocalLow/Nuverse/WorldApart/StorageV1/** (excluding .save-transaction/operation.lock & .new-game/**)
- AppData/LocalLow/Nuverse/WorldApart/saves/** (if present)
- AppData/LocalLow/Nuverse/WorldApart/settings.json & ainpc_custom.json
- manager_data/manager_state.json
"""

from __future__ import annotations

import contextvars
import json
import os
import re
import shutil
import uuid
import zipfile
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator, Optional

from .paths import AppPaths, is_process_running

_META_ENTRY_NAME = "_fanchen_backup_meta.json"
_SAFE_ID_RE = re.compile(r"^[A-Za-z0-9_.-]+$")

_CURRENT_GAME_DIR_CTX: contextvars.ContextVar[Optional[Path]] = contextvars.ContextVar(
    "_CURRENT_BACKUP_GAME_DIR_CTX",
    default=None,
)


@contextmanager
def _scoped_game_dir(game_dir: Optional[Path]) -> Iterator[None]:
    token = _CURRENT_GAME_DIR_CTX.set(game_dir)
    try:
        yield
    finally:
        _CURRENT_GAME_DIR_CTX.reset(token)


def _now_utc() -> datetime:
    return datetime.now(timezone.utc)


def is_game_running() -> bool:
    """Check whether WorldApart.exe is currently running (mockable in tests; scoped to active game_dir)."""
    return is_process_running(game_dir=_CURRENT_GAME_DIR_CTX.get())


def _backups_dir(paths: AppPaths) -> Path:
    d = paths.manager_data_dir / "backups"
    d.mkdir(parents=True, exist_ok=True)
    return d


def _is_excluded_save_relpath(rel_posix: str) -> bool:
    """Exclude transient save lock/transaction files per WorldApart StorageV1 structure."""
    norm = rel_posix.replace("\\", "/").lstrip("/").lower()
    parts = [p for p in norm.split("/") if p]
    if "operation.lock" in parts:
        return True
    if ".save-transaction" in parts and norm.endswith(".lock"):
        return True
    if ".new-game" in parts:
        return True
    return False


def _read_backup_meta(zip_path: Path) -> Optional[dict[str, Any]]:
    if not zip_path.is_file() or zip_path.suffix.lower() != ".zip":
        return None
    try:
        st = zip_path.stat()
        with zipfile.ZipFile(zip_path, "r") as zf:
            names = zf.namelist()
            meta: dict[str, Any] = {}
            if _META_ENTRY_NAME in names:
                raw = zf.read(_META_ENTRY_NAME)
                loaded = json.loads(raw.decode("utf-8"))
                if isinstance(loaded, dict):
                    meta = loaded
            file_count = sum(1 for n in names if not n.endswith("/") and n != _META_ENTRY_NAME)
            has_saves = any(
                n.startswith("appdata/StorageV1/") or n.startswith("appdata/saves/")
                for n in names
            )
    except (OSError, zipfile.BadZipFile, json.JSONDecodeError, UnicodeDecodeError):
        return None

    backup_id = str(meta.get("id") or zip_path.stem)
    created_at = str(
        meta.get("created_at")
        or datetime.fromtimestamp(st.st_mtime, tz=timezone.utc).isoformat(timespec="seconds")
    )
    return {
        "id": backup_id,
        "filename": zip_path.name,
        "created_at": created_at,
        "size_bytes": st.st_size,
        "note": str(meta.get("note") or ""),
        "profile_name": str(meta.get("profile_name") or ""),
        "auto_created": bool(meta.get("auto_created", False)),
        "file_count": int(meta.get("file_count", file_count)),
        "has_saves": bool(meta.get("has_saves", has_saves)),
    }


def list_backups(paths: AppPaths) -> list[dict[str, Any]]:
    """Return all valid backup snapshots sorted newest first."""
    bdir = _backups_dir(paths)
    items: list[dict[str, Any]] = []
    try:
        candidates = sorted(bdir.glob("*.zip"), key=lambda p: p.stat().st_mtime, reverse=True)
    except OSError:
        return items

    for zp in candidates:
        meta = _read_backup_meta(zp)
        if meta is not None:
            items.append(meta)

    items.sort(key=lambda m: (str(m.get("created_at", "")), str(m.get("filename", ""))), reverse=True)
    return items


def _resolve_backup_zip(paths: AppPaths, backup_id: str) -> Path:
    clean_id = str(backup_id or "").strip()
    if not clean_id or ".." in clean_id or "/" in clean_id or "\\" in clean_id or not _SAFE_ID_RE.match(clean_id):
        raise ValueError(f"无效的备份标识: {backup_id}")

    bdir = _backups_dir(paths).resolve()
    direct = (bdir / (clean_id if clean_id.lower().endswith(".zip") else f"{clean_id}.zip")).resolve()
    try:
        direct.relative_to(bdir)
    except ValueError as exc:
        raise ValueError("非法的备份文件路径") from exc

    if direct.is_file():
        return direct

    for zp in bdir.glob("*.zip"):
        meta = _read_backup_meta(zp)
        if meta and (meta["id"] == clean_id or zp.name == clean_id or zp.stem == clean_id):
            return zp.resolve()

    raise KeyError(f"未找到指定的备份快照: {clean_id}")


def _rotate_auto_backups(paths: AppPaths, max_auto_backups: int = 10) -> None:
    if max_auto_backups < 1:
        return
    all_items = list_backups(paths)
    auto_items = [item for item in all_items if item.get("auto_created")]
    if len(auto_items) <= max_auto_backups:
        return
    bdir = _backups_dir(paths)
    for stale in auto_items[max_auto_backups:]:
        fname = stale.get("filename")
        if fname:
            (bdir / str(fname)).unlink(missing_ok=True)


def create_backup(
    paths: AppPaths,
    note: str = "",
    profile_name: str = "",
    auto_created: bool = False,
    max_auto_backups: int = 10,
) -> dict[str, Any]:
    """Create a zip backup of WorldApart StorageV1/saves, AI settings, and manager_state.json."""
    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        return {
            "ok": False,
            "success": False,
            "game_running": True,
            "message": "检测到游戏 WorldApart.exe 正在运行，为防止存档读写冲突，请关闭游戏后再创建快照。",
        }

    now = _now_utc()
    ts = now.strftime("%Y%m%d_%H%M%S")
    tag = "auto" if auto_created else "manual"
    short_uid = uuid.uuid4().hex[:6]
    backup_id = f"backup_{ts}_{tag}_{short_uid}"
    bdir = _backups_dir(paths)
    final_zip = bdir / f"{backup_id}.zip"
    tmp_zip = bdir / f".{backup_id}.zip.tmp"

    if not profile_name:
        state_file = paths.manager_data_dir / "manager_state.json"
        if state_file.is_file():
            try:
                st_data = json.loads(state_file.read_text(encoding="utf-8"))
                profile_name = str(st_data.get("active_profile") or "默认方案")
            except (OSError, json.JSONDecodeError):
                profile_name = "默认方案"

    file_count = 0
    has_saves = False

    try:
        with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            if paths.appdata_dir is not None and paths.appdata_dir.is_dir():
                for save_folder_name in ("StorageV1", "saves"):
                    save_root = paths.appdata_dir / save_folder_name
                    if not save_root.is_dir():
                        continue
                    for dirpath, _dirnames, filenames in os.walk(save_root):
                        for fname in filenames:
                            src = Path(dirpath) / fname
                            rel_to_appdata = src.relative_to(paths.appdata_dir).as_posix()
                            if _is_excluded_save_relpath(rel_to_appdata):
                                continue
                            zf.write(src, f"appdata/{rel_to_appdata}")
                            file_count += 1
                            has_saves = True

                for cfg_name in ("settings.json", "ainpc_custom.json"):
                    cfg_file = paths.appdata_dir / cfg_name
                    if cfg_file.is_file():
                        zf.write(cfg_file, f"appdata/{cfg_name}")
                        file_count += 1

            state_path = paths.manager_data_dir / "manager_state.json"
            if state_path.is_file():
                zf.write(state_path, "manager_data/manager_state.json")
                file_count += 1

            meta = {
                "schema": "fanchen_backup_v1",
                "id": backup_id,
                "created_at": now.isoformat(timespec="seconds"),
                "note": str(note or "").strip(),
                "profile_name": str(profile_name or "默认方案"),
                "auto_created": bool(auto_created),
                "file_count": file_count,
                "has_saves": has_saves,
            }
            zf.writestr(_META_ENTRY_NAME, json.dumps(meta, ensure_ascii=False, indent=2))

        os.replace(tmp_zip, final_zip)
    except Exception:
        tmp_zip.unlink(missing_ok=True)
        raise

    if auto_created:
        _rotate_auto_backups(paths, max_auto_backups=max_auto_backups)

    info = _read_backup_meta(final_zip) or {}
    return {
        "ok": True,
        "success": True,
        "backup": info,
        "message": f"已创建存档与配置备份（共 {file_count} 个文件）。",
    }


def _safe_extract_member(zf: zipfile.ZipFile, member_name: str, prefix: str, target_root: Path) -> None:
    rel_part = member_name[len(prefix) :].lstrip("/")
    if not rel_part or ".." in Path(rel_part).parts:
        raise ValueError(f"备份包内包含越界路径: {member_name}")
    resolved_root = target_root.resolve()
    dest = (resolved_root / Path(rel_part)).resolve()
    try:
        dest.relative_to(resolved_root)
    except ValueError as exc:
        raise ValueError(f"备份解压目标越界: {member_name}") from exc

    dest.parent.mkdir(parents=True, exist_ok=True)
    with zf.open(member_name, "r") as src_f, dest.open("wb") as dst_f:
        shutil.copyfileobj(src_f, dst_f)


def restore_backup(
    paths: AppPaths,
    backup_id: str,
    create_safety_snapshot: bool = True,
) -> dict[str, Any]:
    """Restore a backup snapshot after verifying WorldApart.exe is closed and saving a safety snapshot."""
    with _scoped_game_dir(paths.game_dir):
        running = is_game_running()
    if running:
        return {
            "ok": False,
            "success": False,
            "game_running": True,
            "message": "检测到游戏 WorldApart.exe 正在运行，请先关闭游戏再恢复备份。",
        }

    zip_path = _resolve_backup_zip(paths, backup_id)

    # Validate zip integrity and members before touching disk
    with zipfile.ZipFile(zip_path, "r") as zf:
        names = [n.replace("\\", "/") for n in zf.namelist() if not n.endswith("/")]
        for n in names:
            if n == _META_ENTRY_NAME:
                continue
            if not (n.startswith("appdata/") or n.startswith("manager_data/")):
                raise ValueError(f"备份包内存在未知前缀条目: {n}")
            if ".." in Path(n).parts:
                raise ValueError(f"备份包内存在越界路径: {n}")

    safety_backup_id: Optional[str] = None
    if create_safety_snapshot:
        has_existing_data = False
        if paths.appdata_dir and paths.appdata_dir.is_dir():
            has_existing_data = any(
                (paths.appdata_dir / p).exists()
                for p in ("StorageV1", "saves", "settings.json", "ainpc_custom.json")
            )
        if has_existing_data:
            safety_res = create_backup(
                paths,
                note=f"恢复 {backup_id} 前自动保护快照",
                auto_created=True,
            )
            if safety_res.get("ok") and isinstance(safety_res.get("backup"), dict):
                safety_backup_id = safety_res["backup"].get("id")

    restored_files = 0
    steam_cloud_detected = bool(
        paths.appdata_dir is not None
        and (paths.appdata_dir / "StorageV1" / "steam_autocloud.vdf").is_file()
    )
    with zipfile.ZipFile(zip_path, "r") as zf:
        entries = [n for n in zf.namelist() if not n.endswith("/") and n != _META_ENTRY_NAME]
        has_storage_v1 = any(n.replace("\\", "/").startswith("appdata/StorageV1/") for n in entries)
        has_saves_dir = any(n.replace("\\", "/").startswith("appdata/saves/") for n in entries)
        if any(n.replace("\\", "/").lower() == "appdata/storagev1/steam_autocloud.vdf" for n in entries):
            steam_cloud_detected = True

        if paths.appdata_dir is not None:
            paths.appdata_dir.mkdir(parents=True, exist_ok=True)
            if has_storage_v1 and (paths.appdata_dir / "StorageV1").is_dir():
                shutil.rmtree(paths.appdata_dir / "StorageV1")
            if has_saves_dir and (paths.appdata_dir / "saves").is_dir():
                shutil.rmtree(paths.appdata_dir / "saves")

        for raw_name in entries:
            norm = raw_name.replace("\\", "/")
            if norm.startswith("appdata/") and paths.appdata_dir is not None:
                if _is_excluded_save_relpath(norm[len("appdata/") :]):
                    continue
                _safe_extract_member(zf, raw_name, "appdata/", paths.appdata_dir)
                restored_files += 1
            elif norm.startswith("manager_data/"):
                _safe_extract_member(zf, raw_name, "manager_data/", paths.manager_data_dir)
                restored_files += 1

    if paths.appdata_dir is not None and (paths.appdata_dir / "StorageV1" / "steam_autocloud.vdf").is_file():
        steam_cloud_detected = True

    message = f"已成功恢复备份快照（共还原 {restored_files} 个文件）。"
    if steam_cloud_detected:
        message += "下次启动若 Steam 提示云存档冲突，请选择上传本地文件以保留本次回滚结果。"

    return {
        "ok": True,
        "success": True,
        "backup_id": backup_id,
        "safety_backup_id": safety_backup_id,
        "restored_files": restored_files,
        "steam_cloud_detected": steam_cloud_detected,
        "message": message,
    }


def delete_backup(paths: AppPaths, backup_id: str) -> dict[str, Any]:
    """Delete a backup zip from data/backups/."""
    zip_path = _resolve_backup_zip(paths, backup_id)
    zip_path.unlink()
    return {
        "ok": True,
        "success": True,
        "deleted": backup_id,
        "message": "已删除指定备份快照。",
    }
