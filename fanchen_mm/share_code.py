"""Profile share-code (FCMM2: compact binary + FCMM1: legacy JSON) encoder, anti-bomb decoder, preflight & importer.

Cross-platform wire protocol shared byte-for-byte with C# `StandaloneShareCode.cs`:
- Default output (`FCMM2:`):
  `FCMM2:` + unpadded Base64Url(`frame_bytes`)
  where `frame_bytes[0]` is `0x00` (raw binary payload) or `0x01` (RFC 1951 Raw Deflate, wbits=-15),
  auto-selecting whichever is shorter, using LEB128 uvarint + delta-encoded Workshop IDs & structured UGC slots.
- Backward compatibility (`FCMM1:`):
  `FCMM1:` + unpadded Base64Url(RFC 1952 GZip(UTF-8 JSON)) — seamlessly decoded into the exact same dict shape.
- Hard anti-DoS ceilings (identical for FCMM2 & FCMM1):
  encoded payload <= 128 KB (131072 chars), streaming decompressed <= 256 KB (262144 bytes),
  workshop_mods <= 500, local_mods_hint <= 200, appearance_priority <= 700,
  appearance_winners <= 2000, cfg_overrides total entries <= 200, single string <= 4096 UTF-8 bytes.
- Strict privacy sanitization: `.cfg` overrides are OFF by default; when opted in, sensitive files
  (`BepInEx.cfg`, `com.fanchen.modmanager.ingame.cfg`, `settings.json`, `ainpc_custom.json`, `ai_provider_keys.json`),
  sensitive key patterns, secret prefixes, and drive/user filesystem paths are unconditionally blocked.
"""

from __future__ import annotations

import base64
import gzip
import io
import json
import re
import zlib
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Optional

from .config_editor import list_config_files, read_config_detail, update_config_values
from .deployer import apply_profile, load_state, save_profile, save_state
from .models import ModInfo
from .paths import AppPaths, get_game_status
from .scanner import load_merged_workshop_meta_cache, load_rules, scan_all_mods

SHARE_CODE_PREFIX_V2 = "FCMM2:"
SHARE_CODE_PREFIX_V1 = "FCMM1:"
SHARE_CODE_PREFIX = SHARE_CODE_PREFIX_V2

SHARE_CODE_SCHEMA_VERSION = 2
SHARE_CODE_LEGACY_SCHEMA_VERSION = 1
SHARE_CODE_APP_VERSION = "1.2.1"

FCMM2_BINARY_VERSION = 0x02
FCMM2_COMP_RAW = 0x00
FCMM2_COMP_DEFLATE = 0x01
FCMM2_FLAG_HAS_CFG = 0x01
FCMM2_FLAG_HAS_GAME_VER = 0x02
FCMM2_FLAG_HAS_CREATED_AT = 0x04
FCMM2_KNOWN_FLAGS_MASK = FCMM2_FLAG_HAS_CFG | FCMM2_FLAG_HAS_GAME_VER | FCMM2_FLAG_HAS_CREATED_AT

EPOCH_BASE = 1767225600  # 2026-01-01T00:00:00Z

MAX_ENCODED_LEN = 131072  # 128 KB
MAX_DECOMPRESSED_BYTES = 262144  # 256 KB
MAX_WORKSHOP_MODS = 500
MAX_LOCAL_MODS_HINT = 200
MAX_APPEARANCE_PRIORITY = 700
MAX_APPEARANCE_WINNERS = 2000
MAX_CFG_OVERRIDES_TOTAL = 200
MAX_STRING_BYTES = 4096

_BASE64URL_RE = re.compile(r"^[A-Za-z0-9_\-=]+$")
_SAFE_CFG_NAME_RE = re.compile(r"^[A-Za-z0-9_.\-\u4e00-\u9fff]+\.cfg$", re.IGNORECASE)
_STRUCTURED_WINNER_KEY_RE = re.compile(r"^spaces/(\d+)/npc_(\d+)$")

SENSITIVE_CFG_FILES: frozenset[str] = frozenset(
    {
        "bepinex.cfg",
        "com.fanchen.modmanager.ingame.cfg",
        "settings.json",
        "ainpc_custom.json",
        "ai_provider_keys.json",
    }
)

SENSITIVE_KEY_RE = re.compile(
    r"(key|token|secret|password|passwd|auth|cookie|credential|proxy|path|dir|folder|url|endpoint|host)",
    re.IGNORECASE,
)

SENSITIVE_VALUE_RE = re.compile(
    r"(?:sk-[A-Za-z0-9_\-]{8,}|AIza[A-Za-z0-9_\-]{8,}|AQ\.[A-Za-z0-9_\-\.]{8,}|"
    r"Bearer\s+\S+|[A-Za-z]:\\|Users\\|Users/|/home/|\\\\[^\\]+\\)",
    re.IGNORECASE,
)

_ALLOWED_DIFF_WIDGETS = frozenset({"switch", "slider", "number", "select", "multi_select", "hotkey"})


def _now_utc_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _parse_iso_to_unix_sec(value: Any) -> int:
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return max(0, int(value))
    s = str(value or "").strip()
    if not s:
        return 0
    try:
        if s.endswith("Z") or s.endswith("z"):
            s = s[:-1] + "+00:00"
        dt = datetime.fromisoformat(s)
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        return max(0, int(dt.timestamp()))
    except ValueError:
        return 0


def _is_safe_cfg_override_entry(cfg_file: str, section: str, key: str, value: str) -> bool:
    clean_file = str(cfg_file or "").strip()
    if (
        not clean_file
        or Path(clean_file).name != clean_file
        or ".." in clean_file
        or "/" in clean_file
        or "\\" in clean_file
        or not _SAFE_CFG_NAME_RE.match(clean_file)
        or clean_file.lower() in SENSITIVE_CFG_FILES
    ):
        return False
    clean_sec = str(section or "").strip()
    clean_key = str(key or "").strip()
    clean_val = str(value if value is not None else "").strip()
    if not clean_sec or not clean_key:
        return False
    if SENSITIVE_KEY_RE.search(clean_sec) or SENSITIVE_KEY_RE.search(clean_key):
        return False
    if SENSITIVE_VALUE_RE.search(clean_val):
        return False
    if len(clean_val) > 160:
        return False
    return True


def _write_uvarint(buf: bytearray, value: int) -> None:
    if value < 0 or value > 0xFFFFFFFFFFFFFFFF:
        raise ValueError(f"uvarint 数值越界：{value}")
    v = int(value)
    while True:
        b = v & 0x7F
        v >>= 7
        if v:
            buf.append(b | 0x80)
        else:
            buf.append(b)
            break


def _read_uvarint(data: bytes, pos: int) -> tuple[int, int]:
    result = 0
    shift = 0
    n = len(data)
    for i in range(10):
        if pos >= n:
            raise ValueError("分享码二进制流截断（uvarint 不完整）。")
        b = data[pos]
        pos += 1
        if i == 9 and b > 0x01:
            raise ValueError("分享码 uvarint 数值超出 64 位上限。")
        result |= (b & 0x7F) << shift
        if (b & 0x80) == 0:
            return result, pos
        shift += 7
    raise ValueError("分享码 uvarint 编码超过 10 字节上限。")


def _write_str(buf: bytearray, text: str) -> None:
    raw = str(text or "").encode("utf-8")
    if len(raw) > MAX_STRING_BYTES:
        raise ValueError(f"分享码单字符串长度超过安全上限（{MAX_STRING_BYTES} 字节）。")
    _write_uvarint(buf, len(raw))
    buf.extend(raw)


def _read_str(data: bytes, pos: int) -> tuple[str, int]:
    slen, pos = _read_uvarint(data, pos)
    if slen > MAX_STRING_BYTES:
        raise ValueError(f"分享码单字符串长度超过安全上限（{MAX_STRING_BYTES} 字节）。")
    if pos + slen > len(data):
        raise ValueError("分享码二进制流截断（字符串长度越界）。")
    try:
        s = data[pos : pos + slen].decode("utf-8")
    except UnicodeDecodeError as exc:
        raise ValueError(f"分享码 UTF-8 字符串损坏：{exc}") from exc
    return s, pos + slen


def build_short_preview(share_code: str, payload: dict[str, Any]) -> str:
    """Build a compact UI summary string so UI widgets never render huge raw strings."""
    head = share_code[:22] + "..." if len(share_code) > 26 else share_code
    ws_count = len(payload.get("workshop_mods") or [])
    return f"{head}（共 {len(share_code)} 字符，含 {ws_count} 个工坊模组）"


def _validate_and_normalize_payload(raw: dict[str, Any], *, default_schema: int = SHARE_CODE_SCHEMA_VERSION) -> dict[str, Any]:
    schema = raw.get("schema", default_schema)
    if schema not in (SHARE_CODE_LEGACY_SCHEMA_VERSION, SHARE_CODE_SCHEMA_VERSION):
        raise ValueError(f"不支持的分享码版本 schema={schema!r}（当前支持 schema=1/2）。")

    ws_raw = raw.get("workshop_mods")
    if ws_raw is None:
        ws_raw = []
    if not isinstance(ws_raw, list):
        raise ValueError("分享码字段 workshop_mods 格式无效。")
    if len(ws_raw) > MAX_WORKSHOP_MODS:
        raise ValueError(f"分享码工坊模组数量超过上限（最多 {MAX_WORKSHOP_MODS} 个）。")

    workshop_mods: list[dict[str, Any]] = []
    seen_wids: set[str] = set()
    for item in ws_raw:
        if not isinstance(item, dict):
            continue
        wid = str(item.get("id") or "").strip()
        if not wid.isdigit() or wid in seen_wids:
            continue
        seen_wids.add(wid)
        title = str(item.get("title") or "").strip()[:120]
        try:
            upd = max(0, int(item.get("updated_at") or 0))
        except (TypeError, ValueError):
            upd = 0
        workshop_mods.append({"id": wid, "title": title, "updated_at": upd})

    local_raw = raw.get("local_mods_hint")
    if local_raw is None:
        local_raw = []
    if not isinstance(local_raw, list):
        raise ValueError("分享码字段 local_mods_hint 格式无效。")
    if len(local_raw) > MAX_LOCAL_MODS_HINT:
        raise ValueError(f"分享码本地模组提示数量超过上限（最多 {MAX_LOCAL_MODS_HINT} 个）。")

    local_mods_hint: list[dict[str, str]] = []
    seen_slugs: set[str] = set()
    for item in local_raw:
        if not isinstance(item, dict):
            continue
        slug = str(item.get("slug") or "").strip()[:80]
        name = str(item.get("name") or slug).strip()[:120]
        if not slug or slug in seen_slugs:
            continue
        seen_slugs.add(slug)
        local_mods_hint.append({"slug": slug, "name": name})

    prio_raw = raw.get("appearance_priority")
    appearance_priority: list[str] = []
    if isinstance(prio_raw, list):
        if len(prio_raw) > MAX_APPEARANCE_PRIORITY:
            raise ValueError(f"分享码外观优先级数量超过上限（最多 {MAX_APPEARANCE_PRIORITY} 项）。")
        for x in prio_raw:
            sx = str(x or "").strip()
            if sx and sx not in appearance_priority:
                appearance_priority.append(sx)

    winners_raw = raw.get("appearance_winners")
    appearance_winners: dict[str, str] = {}
    if isinstance(winners_raw, dict):
        if len(winners_raw) > MAX_APPEARANCE_WINNERS:
            raise ValueError(f"分享码角色外观裁决数量超过上限（最多 {MAX_APPEARANCE_WINNERS} 项）。")
        for k, v in winners_raw.items():
            sk = str(k or "").replace("\\", "/").strip("/")
            sv = str(v or "").strip()
            if sk and sv and ".." not in sk:
                appearance_winners[sk] = sv

    cfg_raw = raw.get("cfg_overrides")
    cfg_overrides: dict[str, dict[str, dict[str, str]]] = {}
    total_cfg_entries = 0
    if isinstance(cfg_raw, dict):
        for cfg_file, sec_map in cfg_raw.items():
            if not isinstance(sec_map, dict):
                continue
            for section, kv_map in sec_map.items():
                if not isinstance(kv_map, dict):
                    continue
                for key, val in kv_map.items():
                    total_cfg_entries += 1
                    if total_cfg_entries > MAX_CFG_OVERRIDES_TOTAL:
                        raise ValueError(
                            f"分享码配置差异项数量超过上限（最多 {MAX_CFG_OVERRIDES_TOTAL} 项）。"
                        )
                    val_s = str(val if val is not None else "").strip()
                    if not _is_safe_cfg_override_entry(str(cfg_file), str(section), str(key), val_s):
                        continue
                    cfg_overrides.setdefault(str(cfg_file).strip(), {}).setdefault(
                        str(section).strip(), {}
                    )[str(key).strip()] = val_s

    return {
        "schema": int(schema),
        "app_version": str(raw.get("app_version") or SHARE_CODE_APP_VERSION).strip()[:32],
        "name": str(raw.get("name") or "分享方案").strip()[:80] or "分享方案",
        "created_at": str(raw.get("created_at") or "").strip()[:40],
        "game_version": str(raw.get("game_version") or "").strip()[:40],
        "workshop_mods": workshop_mods,
        "local_mods_hint": local_mods_hint,
        "appearance_priority": appearance_priority,
        "appearance_winners": appearance_winners,
        "cfg_overrides": cfg_overrides,
    }


def _encode_fcmm2_binary(normalized: dict[str, Any]) -> bytes:
    """Serialize normalized payload into exact FCMM2 binary wire format (Fields 1..11)."""
    ws_sorted = sorted(
        normalized["workshop_mods"],
        key=lambda item: int(item["id"]),
    )
    local_hints = list(normalized["local_mods_hint"])

    # Build unified index lookup table:
    # 0 .. ws_count-1 -> "<wid>" (lookup also accepts "workshop:<wid>")
    # ws_count .. ws_count+local_count-1 -> "local:<slug>"
    mod_key_to_idx: dict[str, int] = {}
    for idx, item in enumerate(ws_sorted):
        wid_str = str(item["id"])
        mod_key_to_idx[wid_str] = idx
        mod_key_to_idx[f"workshop:{wid_str}"] = idx
    ws_count = len(ws_sorted)
    for l_idx, lh in enumerate(local_hints):
        mod_key_to_idx[f"local:{lh['slug']}"] = ws_count + l_idx

    cfg_overrides = normalized["cfg_overrides"]
    game_version = str(normalized.get("game_version") or "").strip()
    created_sec = _parse_iso_to_unix_sec(normalized.get("created_at"))
    has_created_at = created_sec >= EPOCH_BASE
    created_mins = (created_sec - EPOCH_BASE) // 60 if has_created_at else 0

    flags = 0
    if cfg_overrides:
        flags |= FCMM2_FLAG_HAS_CFG
    if game_version:
        flags |= FCMM2_FLAG_HAS_GAME_VER
    if has_created_at:
        flags |= FCMM2_FLAG_HAS_CREATED_AT

    buf = bytearray()
    # 1. version
    buf.append(FCMM2_BINARY_VERSION)
    # 2. flags
    buf.append(flags)
    # 3. profile_name
    _write_str(buf, normalized["name"])
    # 4. game_version (optional)
    if flags & FCMM2_FLAG_HAS_GAME_VER:
        _write_str(buf, game_version)
    # 5. created_at_mins (optional)
    if flags & FCMM2_FLAG_HAS_CREATED_AT:
        _write_uvarint(buf, created_mins)

    # 6. Workshop mods (strictly sorted by uint64 id asc, delta encoded)
    _write_uvarint(buf, ws_count)
    prev_id = 0
    for item in ws_sorted:
        wid_int = int(item["id"])
        delta_id = wid_int - prev_id
        prev_id = wid_int
        upd_sec = int(item.get("updated_at") or 0)
        upd_mins = 0 if upd_sec < EPOCH_BASE else (upd_sec - EPOCH_BASE) // 60
        _write_uvarint(buf, delta_id)
        _write_uvarint(buf, upd_mins)

    # 7. Local mods hint
    _write_uvarint(buf, len(local_hints))
    for lh in local_hints:
        _write_str(buf, lh["slug"])
        _write_str(buf, lh["name"])

    # 8. Appearance priority
    prio_list = normalized["appearance_priority"]
    _write_uvarint(buf, len(prio_list))
    for entry in prio_list:
        hit = mod_key_to_idx.get(entry)
        if hit is not None:
            _write_uvarint(buf, hit + 1)
        else:
            _write_uvarint(buf, 0)
            _write_str(buf, entry)

    # 9 & 10. Structured vs Other appearance winners
    structured_winners: list[tuple[int, int, int]] = []
    other_winners: list[tuple[str, str]] = []
    for k, v in normalized["appearance_winners"].items():
        m = _STRUCTURED_WINNER_KEY_RE.match(k)
        v_idx = mod_key_to_idx.get(v)
        if m is not None and v_idx is not None:
            structured_winners.append((int(m.group(1)), int(m.group(2)), v_idx))
        else:
            other_winners.append((k, v))

    structured_winners.sort(key=lambda t: (t[0], t[1]))
    other_winners.sort(key=lambda t: t[0])

    # 9. Structured Appearance Winners
    _write_uvarint(buf, len(structured_winners))
    prev_space = 0
    for space_id, npc_id, mod_idx in structured_winners:
        delta_space = space_id - prev_space
        prev_space = space_id
        _write_uvarint(buf, delta_space)
        _write_uvarint(buf, npc_id)
        _write_uvarint(buf, mod_idx)

    # 10. Other Appearance Winners
    _write_uvarint(buf, len(other_winners))
    for k, v in other_winners:
        _write_str(buf, k)
        hit = mod_key_to_idx.get(v)
        if hit is not None:
            _write_uvarint(buf, hit + 1)
        else:
            _write_uvarint(buf, 0)
            _write_str(buf, v)

    # 11. cfg_overrides (optional, sorted by filename / section / key asc)
    if flags & FCMM2_FLAG_HAS_CFG:
        sorted_files = sorted(cfg_overrides.keys())
        _write_uvarint(buf, len(sorted_files))
        for fname in sorted_files:
            sec_map = cfg_overrides[fname]
            sorted_secs = sorted(sec_map.keys())
            _write_str(buf, fname)
            _write_uvarint(buf, len(sorted_secs))
            for sec_name in sorted_secs:
                kv_map = sec_map[sec_name]
                sorted_keys = sorted(kv_map.keys())
                _write_str(buf, sec_name)
                _write_uvarint(buf, len(sorted_keys))
                for k in sorted_keys:
                    _write_str(buf, k)
                    _write_str(buf, kv_map[k])

    return bytes(buf)


def _decode_fcmm2_binary(data: bytes) -> dict[str, Any]:
    """Parse exact FCMM2 binary payload into normalized share-code dict."""
    if len(data) < 2:
        raise ValueError("分享码二进制载荷过短。")
    pos = 0
    version = data[pos]
    pos += 1
    if version != FCMM2_BINARY_VERSION:
        raise ValueError(f"不支持的 FCMM2 二进制版本：0x{version:02x}。")

    flags = data[pos]
    pos += 1
    if flags & ~FCMM2_KNOWN_FLAGS_MASK:
        raise ValueError(f"分享码包含未支持的标志位：0x{flags:02x}。")

    # 3. profile_name
    profile_name, pos = _read_str(data, pos)
    # 4. game_version
    game_version = ""
    if flags & FCMM2_FLAG_HAS_GAME_VER:
        game_version, pos = _read_str(data, pos)
    # 5. created_at_mins
    created_at = ""
    if flags & FCMM2_FLAG_HAS_CREATED_AT:
        created_mins, pos = _read_uvarint(data, pos)
        if created_mins > 0:
            created_at = datetime.fromtimestamp(
                EPOCH_BASE + created_mins * 60, tz=timezone.utc
            ).strftime("%Y-%m-%dT%H:%M:00Z")

    # 6. Workshop Mods
    ws_count, pos = _read_uvarint(data, pos)
    if ws_count > MAX_WORKSHOP_MODS:
        raise ValueError(f"分享码工坊模组数量超过上限（最多 {MAX_WORKSHOP_MODS} 个）。")
    workshop_mods: list[dict[str, Any]] = []
    mod_keys: list[str] = []
    prev_id = 0
    for _ in range(ws_count):
        delta_id, pos = _read_uvarint(data, pos)
        upd_mins, pos = _read_uvarint(data, pos)
        wid = prev_id + delta_id
        if wid <= 0 or (prev_id > 0 and delta_id == 0):
            raise ValueError("分享码工坊模组 ID 序列无效。")
        prev_id = wid
        upd_sec = 0 if upd_mins == 0 else EPOCH_BASE + upd_mins * 60
        wid_str = str(wid)
        workshop_mods.append({"id": wid_str, "title": "", "updated_at": upd_sec})
        mod_keys.append(wid_str)

    # 7. Local Mods Hint
    local_count, pos = _read_uvarint(data, pos)
    if local_count > MAX_LOCAL_MODS_HINT:
        raise ValueError(f"分享码本地模组提示数量超过上限（最多 {MAX_LOCAL_MODS_HINT} 个）。")
    local_mods_hint: list[dict[str, str]] = []
    for _ in range(local_count):
        slug, pos = _read_str(data, pos)
        lname, pos = _read_str(data, pos)
        local_mods_hint.append({"slug": slug, "name": lname})
        mod_keys.append(f"local:{slug}")

    # 8. Appearance Priority
    prio_count, pos = _read_uvarint(data, pos)
    if prio_count > MAX_APPEARANCE_PRIORITY:
        raise ValueError(f"分享码外观优先级数量超过上限（最多 {MAX_APPEARANCE_PRIORITY} 项）。")
    appearance_priority: list[str] = []
    for _ in range(prio_count):
        idx_plus_1, pos = _read_uvarint(data, pos)
        if idx_plus_1 >= 1:
            idx = idx_plus_1 - 1
            if idx >= len(mod_keys):
                raise ValueError("分享码外观优先级引用索引越界。")
            appearance_priority.append(mod_keys[idx])
        else:
            raw_entry, pos = _read_str(data, pos)
            if raw_entry:
                appearance_priority.append(raw_entry)

    # 9. Structured Appearance Winners
    sw_count, pos = _read_uvarint(data, pos)
    if sw_count > MAX_APPEARANCE_WINNERS:
        raise ValueError(f"分享码角色外观裁决数量超过上限（最多 {MAX_APPEARANCE_WINNERS} 项）。")
    appearance_winners: dict[str, str] = {}
    prev_space = 0
    for _ in range(sw_count):
        delta_space, pos = _read_uvarint(data, pos)
        npc_id, pos = _read_uvarint(data, pos)
        mod_idx, pos = _read_uvarint(data, pos)
        if mod_idx >= len(mod_keys):
            raise ValueError("分享码角色外观裁决引用索引越界。")
        space_id = prev_space + delta_space
        prev_space = space_id
        appearance_winners[f"spaces/{space_id}/npc_{npc_id}"] = mod_keys[mod_idx]

    # 10. Other Appearance Winners
    ow_count, pos = _read_uvarint(data, pos)
    if sw_count + ow_count > MAX_APPEARANCE_WINNERS:
        raise ValueError(f"分享码角色外观裁决总数超过上限（最多 {MAX_APPEARANCE_WINNERS} 项）。")
    for _ in range(ow_count):
        wkey, pos = _read_str(data, pos)
        idx_plus_1, pos = _read_uvarint(data, pos)
        if idx_plus_1 >= 1:
            idx = idx_plus_1 - 1
            if idx >= len(mod_keys):
                raise ValueError("分享码角色外观裁决引用索引越界。")
            wval = mod_keys[idx]
        else:
            wval, pos = _read_str(data, pos)
        if wkey and wval and ".." not in wkey:
            appearance_winners[wkey] = wval

    # 11. cfg_overrides
    cfg_overrides: dict[str, dict[str, dict[str, str]]] = {}
    if flags & FCMM2_FLAG_HAS_CFG:
        file_count, pos = _read_uvarint(data, pos)
        if file_count > MAX_CFG_OVERRIDES_TOTAL:
            raise ValueError(f"分享码配置文件数量超过上限（最多 {MAX_CFG_OVERRIDES_TOTAL} 项）。")
        total_kv = 0
        for _ in range(file_count):
            fname, pos = _read_str(data, pos)
            sec_count, pos = _read_uvarint(data, pos)
            if sec_count > MAX_CFG_OVERRIDES_TOTAL:
                raise ValueError(f"分享码配置节数量超过上限（最多 {MAX_CFG_OVERRIDES_TOTAL} 项）。")
            for _ in range(sec_count):
                sec_name, pos = _read_str(data, pos)
                kv_count, pos = _read_uvarint(data, pos)
                if kv_count > MAX_CFG_OVERRIDES_TOTAL:
                    raise ValueError(f"分享码配置差异项数量超过上限（最多 {MAX_CFG_OVERRIDES_TOTAL} 项）。")
                for _ in range(kv_count):
                    k, pos = _read_str(data, pos)
                    v, pos = _read_str(data, pos)
                    total_kv += 1
                    if total_kv > MAX_CFG_OVERRIDES_TOTAL:
                        raise ValueError(
                            f"分享码配置差异项总数超过上限（最多 {MAX_CFG_OVERRIDES_TOTAL} 项）。"
                        )
                    if _is_safe_cfg_override_entry(fname, sec_name, k, v):
                        cfg_overrides.setdefault(fname, {}).setdefault(sec_name, {})[k] = v

    if pos != len(data):
        raise ValueError("分享码二进制载荷包含未预期的尾部数据。")

    return _validate_and_normalize_payload(
        {
            "schema": SHARE_CODE_SCHEMA_VERSION,
            "app_version": SHARE_CODE_APP_VERSION,
            "name": profile_name or "分享方案",
            "created_at": created_at,
            "game_version": game_version,
            "workshop_mods": workshop_mods,
            "local_mods_hint": local_mods_hint,
            "appearance_priority": appearance_priority,
            "appearance_winners": appearance_winners,
            "cfg_overrides": cfg_overrides,
        },
        default_schema=SHARE_CODE_SCHEMA_VERSION,
    )


def _decompress_raw_deflate_limited(compressed: bytes) -> bytes:
    """Stream-decompress RFC 1951 Raw Deflate with strict 256 KB anti-bomb ceiling."""
    decomp = zlib.decompressobj(wbits=-15)
    out = bytearray()
    pending = compressed
    try:
        while pending or decomp.unconsumed_tail:
            buf = decomp.unconsumed_tail if decomp.unconsumed_tail else pending
            if buf is pending:
                pending = b""
            remaining = MAX_DECOMPRESSED_BYTES - len(out) + 1
            chunk = decomp.decompress(buf, remaining)
            out.extend(chunk)
            if len(out) > MAX_DECOMPRESSED_BYTES:
                raise ValueError(
                    f"分享码解压体积超过安全上限（{MAX_DECOMPRESSED_BYTES} 字节），已拦截潜在炸弹包。"
                )
            if not chunk and not decomp.unconsumed_tail:
                break
        tail = decomp.flush(MAX_DECOMPRESSED_BYTES - len(out) + 1)
        out.extend(tail)
        if len(out) > MAX_DECOMPRESSED_BYTES:
            raise ValueError(
                f"分享码解压体积超过安全上限（{MAX_DECOMPRESSED_BYTES} 字节），已拦截潜在炸弹包。"
            )
    except ValueError:
        raise
    except Exception as exc:
        raise ValueError(f"分享码 Deflate 解压失败：{exc}") from exc
    return bytes(out)


def encode_share_code(payload: dict[str, Any]) -> str:
    """Encode a normalized share-code payload dict into compact binary `FCMM2:` format."""
    if not isinstance(payload, dict):
        raise ValueError("分享码数据必须为 JSON 对象。")

    normalized = _validate_and_normalize_payload(payload, default_schema=SHARE_CODE_SCHEMA_VERSION)
    raw_bin = _encode_fcmm2_binary(normalized)
    if len(raw_bin) > MAX_DECOMPRESSED_BYTES:
        raise ValueError(f"分享码内容超过安全上限（{MAX_DECOMPRESSED_BYTES} 字节）。")

    comp = zlib.compressobj(level=9, method=zlib.DEFLATED, wbits=-15)
    deflated = comp.compress(raw_bin) + comp.flush()
    if len(deflated) < len(raw_bin):
        frame = bytes([FCMM2_COMP_DEFLATE]) + deflated
    else:
        frame = bytes([FCMM2_COMP_RAW]) + raw_bin

    b64 = base64.urlsafe_b64encode(frame).decode("ascii").rstrip("=")
    if len(b64) > MAX_ENCODED_LEN:
        raise ValueError(f"编码后的分享码长度超过安全上限（{MAX_ENCODED_LEN} 字节）。")
    return f"{SHARE_CODE_PREFIX_V2}{b64}"


def _decode_fcmm1_body(b64_part: str) -> dict[str, Any]:
    pad = (-len(b64_part)) % 4
    try:
        gz_bytes = base64.urlsafe_b64decode((b64_part + ("=" * pad)).encode("ascii"))
    except Exception as exc:
        raise ValueError(f"分享码 Base64 解码失败：{exc}") from exc

    chunks: list[bytes] = []
    total = 0
    try:
        with gzip.GzipFile(fileobj=io.BytesIO(gz_bytes), mode="rb") as gzf:
            while True:
                chunk = gzf.read(8192)
                if not chunk:
                    break
                total += len(chunk)
                if total > MAX_DECOMPRESSED_BYTES:
                    raise ValueError(
                        f"分享码解压体积超过安全上限（{MAX_DECOMPRESSED_BYTES} 字节），已拦截潜在炸弹包。"
                    )
                chunks.append(chunk)
    except ValueError:
        raise
    except Exception as exc:
        raise ValueError(f"分享码 GZip 解压失败：{exc}") from exc

    try:
        parsed = json.loads(b"".join(chunks).decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise ValueError(f"分享码 JSON 内容损坏：{exc}") from exc

    if not isinstance(parsed, dict):
        raise ValueError("分享码根节点必须为 JSON 对象。")

    return _validate_and_normalize_payload(parsed, default_schema=SHARE_CODE_LEGACY_SCHEMA_VERSION)


def _decode_fcmm2_body(b64_part: str) -> dict[str, Any]:
    pad = (-len(b64_part)) % 4
    try:
        frame = base64.urlsafe_b64decode((b64_part + ("=" * pad)).encode("ascii"))
    except Exception as exc:
        raise ValueError(f"分享码 Base64 解码失败：{exc}") from exc

    if not frame:
        raise ValueError("分享码内容为空。")

    comp_mode = frame[0]
    body = frame[1:]
    if comp_mode == FCMM2_COMP_RAW:
        if len(body) > MAX_DECOMPRESSED_BYTES:
            raise ValueError(
                f"分享码体积超过安全上限（{MAX_DECOMPRESSED_BYTES} 字节），已拦截。"
            )
        payload_bytes = body
    elif comp_mode == FCMM2_COMP_DEFLATE:
        payload_bytes = _decompress_raw_deflate_limited(body)
    else:
        raise ValueError(f"不支持的分享码压缩模式：0x{comp_mode:02x}。")

    return _decode_fcmm2_binary(payload_bytes)


def decode_share_code(code: str) -> dict[str, Any]:
    """Safely decode an `FCMM2:` or legacy `FCMM1:` share code with strict streaming anti-bomb limits."""
    cleaned = re.sub(r"\s+", "", str(code or ""))
    if not cleaned:
        raise ValueError("分享码为空，请粘贴完整的 FCMM2: 或 FCMM1: 分享码。")

    if cleaned.startswith(SHARE_CODE_PREFIX_V2):
        is_v2 = True
        b64_part = cleaned[len(SHARE_CODE_PREFIX_V2) :]
    elif cleaned.startswith(SHARE_CODE_PREFIX_V1):
        is_v2 = False
        b64_part = cleaned[len(SHARE_CODE_PREFIX_V1) :]
    else:
        raise ValueError("无效的分享码格式：必须以 FCMM2: 或 FCMM1: 开头。")

    if not b64_part:
        raise ValueError("分享码内容为空。")
    if len(b64_part) > MAX_ENCODED_LEN:
        raise ValueError(f"分享码长度超过安全上限（{MAX_ENCODED_LEN} 字节），已拒绝解析。")
    if not _BASE64URL_RE.match(b64_part):
        raise ValueError("分享码包含非法字符，请确认复制完整。")

    return _decode_fcmm2_body(b64_part) if is_v2 else _decode_fcmm1_body(b64_part)


def extract_sanitized_cfg_overrides(
    paths: AppPaths,
    enabled_mods: list[ModInfo],
) -> dict[str, dict[str, dict[str, str]]]:
    """Extract only non-default, non-sensitive bool/numeric/enum/hotkey `.cfg` overrides."""
    if paths.game_dir is None or not paths.game_dir.is_dir():
        return {}

    enabled_ids = {m.id for m in enabled_mods}
    allowed_cfg_names = {c.lower() for m in enabled_mods for c in m.cfg_files}

    overrides: dict[str, dict[str, dict[str, str]]] = {}
    total_count = 0

    try:
        cfg_list = list_config_files(paths, mods=enabled_mods)
    except Exception:
        return {}

    for item in cfg_list:
        fname = str(item.get("file") or item.get("filename") or "").strip()
        if not fname or fname.lower() in SENSITIVE_CFG_FILES:
            continue
        owner_id = item.get("mod_id")
        if owner_id not in enabled_ids and fname.lower() not in allowed_cfg_names:
            continue
        if item.get("source") != "deployed":
            continue
        try:
            detail = read_config_detail(paths, fname)
        except Exception:
            continue

        for sec in detail.get("sections") or []:
            sec_name = str(sec.get("name") or "").strip()
            for entry in sec.get("entries") or []:
                widget = str(entry.get("widget") or "text").lower()
                if widget not in _ALLOWED_DIFF_WIDGETS:
                    continue
                default_val = entry.get("default_value")
                if default_val is None:
                    continue
                cur_val = str(entry.get("value") if entry.get("value") is not None else "").strip()
                def_val = str(default_val).strip()
                if cur_val == def_val or (widget == "switch" and cur_val.lower() == def_val.lower()):
                    continue
                key_name = str(entry.get("key") or "").strip()
                if not _is_safe_cfg_override_entry(fname, sec_name, key_name, cur_val):
                    continue
                overrides.setdefault(fname, {}).setdefault(sec_name, {})[key_name] = cur_val
                total_count += 1
                if total_count >= MAX_CFG_OVERRIDES_TOTAL:
                    return overrides

    return overrides


def export_share_code(
    paths: AppPaths,
    *,
    profile_name: Optional[str] = None,
    include_cfg_overrides: bool = False,
    state: Optional[dict[str, Any]] = None,
    mods: Optional[list[ModInfo]] = None,
    rules: Optional[dict[str, Any]] = None,
) -> dict[str, Any]:
    """Export current or named profile into an `FCMM2:` compact share code (cfg overrides OFF by default)."""
    resolved_rules = rules if rules is not None else load_rules(paths=paths)
    resolved_state = state if isinstance(state, dict) else load_state(paths)
    resolved_mods = mods if mods is not None else scan_all_mods(paths, state=resolved_state, rules=resolved_rules)
    meta_cache = load_merged_workshop_meta_cache(paths)

    target_name = str(profile_name or resolved_state.get("active_profile") or "当前方案").strip() or "当前方案"
    profiles = resolved_state.get("profiles") if isinstance(resolved_state.get("profiles"), dict) else {}

    if profile_name and profile_name in profiles and isinstance(profiles[profile_name], dict):
        selected_ids = {str(x) for x in profiles[profile_name].get("enabled_ids", [])}
        enabled_mods = [m for m in resolved_mods if m.id in selected_ids]
    else:
        enabled_mods = [m for m in resolved_mods if m.enabled]

    workshop_mods: list[dict[str, Any]] = []
    local_mods_hint: list[dict[str, str]] = []
    seen_wids: set[str] = set()

    for m in sorted(enabled_mods, key=lambda item: item.id):
        if m.workshop_id and str(m.workshop_id).isdigit():
            wid = str(m.workshop_id)
            if wid in seen_wids:
                continue
            seen_wids.add(wid)
            cached = meta_cache.get(wid) if isinstance(meta_cache, dict) else None
            upd = int((cached or {}).get("time_updated") or 0)
            if upd <= 0 and m.source_path:
                try:
                    upd = int(Path(m.source_path).stat().st_mtime)
                except OSError:
                    upd = 0
            workshop_mods.append(
                {
                    "id": wid,
                    "title": m.name[:120],
                    "updated_at": max(0, upd),
                }
            )
        elif m.source in ("local", "installed"):
            slug = m.id.split(":", 1)[1] if ":" in m.id else m.id
            local_mods_hint.append({"slug": slug[:80], "name": m.name[:120]})

    enabled_ugc_ids = {m.id for m in enabled_mods if m.mod_type == "native_ugc"}
    raw_prio = resolved_state.get("ugc_priority") or []
    appearance_priority = [str(x) for x in raw_prio if str(x) in enabled_ugc_ids]
    raw_winners = resolved_state.get("ugc_winners") or {}
    appearance_winners = (
        {str(k): str(v) for k, v in raw_winners.items() if str(v) in enabled_ugc_ids}
        if isinstance(raw_winners, dict)
        else {}
    )

    cfg_overrides = (
        extract_sanitized_cfg_overrides(paths, enabled_mods) if include_cfg_overrides else {}
    )
    game_st = get_game_status(paths)

    payload = {
        "schema": SHARE_CODE_SCHEMA_VERSION,
        "app_version": SHARE_CODE_APP_VERSION,
        "name": target_name[:80],
        "created_at": _now_utc_iso(),
        "game_version": str(game_st.get("unity_version") or ""),
        "workshop_mods": workshop_mods[:MAX_WORKSHOP_MODS],
        "local_mods_hint": local_mods_hint[:MAX_LOCAL_MODS_HINT],
        "appearance_priority": appearance_priority,
        "appearance_winners": appearance_winners,
        "cfg_overrides": cfg_overrides,
    }
    code = encode_share_code(payload)
    cfg_count = sum(
        len(kv) for sec_map in cfg_overrides.values() for kv in sec_map.values()
    )
    return {
        "ok": True,
        "share_code": code,
        "short_preview": build_short_preview(code, payload),
        "length": len(code),
        "payload": payload,
        "stats": {
            "workshop_mod_count": len(payload["workshop_mods"]),
            "local_mod_hint_count": len(payload["local_mods_hint"]),
            "cfg_override_count": cfg_count,
            "appearance_winner_count": len(payload["appearance_winners"]),
        },
    }


def _local_dir_mtime(path_str: str) -> int:
    if not path_str:
        return 0
    try:
        p = Path(path_str)
        if not p.exists():
            return 0
        best = int(p.stat().st_mtime)
        for child in p.iterdir():
            try:
                best = max(best, int(child.stat().st_mtime))
            except OSError:
                continue
        return best
    except OSError:
        return 0


def preflight_share_code(
    paths: AppPaths,
    code: str,
    *,
    online_check: bool = True,
    opener: Any = None,
) -> dict[str, Any]:
    """Decode an FCMM2/FCMM1 share code, hydrate titles, and classify into 4 preflight buckets."""
    payload = decode_share_code(code)
    rules = load_rules(paths=paths)
    state = load_state(paths)
    local_mods = scan_all_mods(paths, state=state, rules=rules)
    meta_cache = load_merged_workshop_meta_cache(paths)
    local_by_wid = {str(m.workshop_id): m for m in local_mods if m.workshop_id}
    local_slugs = {
        (m.id.split(":", 1)[1] if ":" in m.id else m.id).lower(): m
        for m in local_mods
        if m.source in ("local", "installed")
    }

    remote_details: dict[str, dict[str, Any]] = {}
    online_ok = False
    online_error = ""

    ws_items = payload.get("workshop_mods") or []
    all_wids = [str(it["id"]) for it in ws_items if str(it.get("id") or "").isdigit()]

    if online_check and all_wids:
        from .workshop_browser import get_workshop_details

        all_batches_ok = True
        for idx in range(0, len(all_wids), 50):
            batch = all_wids[idx : idx + 50]
            try:
                res = get_workshop_details(batch, opener=opener, paths=paths)
                if res.get("ok") and isinstance(res.get("details"), dict):
                    remote_details.update(res["details"])
                else:
                    all_batches_ok = False
                    online_error = str(res.get("error") or "无法连接 Steam 工坊详情接口")
            except Exception as exc:
                all_batches_ok = False
                online_error = str(exc)
        online_ok = all_batches_ok or len(remote_details) > 0

    installed: list[dict[str, Any]] = []
    to_subscribe: list[dict[str, Any]] = []
    unavailable_or_private_skip: list[dict[str, Any]] = []
    updated_version_hint: list[dict[str, Any]] = []

    for item in ws_items:
        wid = str(item["id"])
        shared_title = str(item.get("title") or "").strip()
        shared_upd = int(item.get("updated_at") or 0)
        loc = local_by_wid.get(wid)
        rem = remote_details.get(wid)
        cached = meta_cache.get(wid) if isinstance(meta_cache, dict) else None

        rem_title = str((rem or {}).get("title") or "").strip()
        cached_title = str((cached or {}).get("title") or "").strip()
        rem_result = int((rem or {}).get("result") or 0) if rem is not None else None
        rem_upd = int((rem or {}).get("time_updated") or 0) if rem is not None else 0
        eff_title = (
            (loc.name if loc is not None else "")
            or rem_title
            or cached_title
            or shared_title
            or f"工坊模组 #{wid}"
        )
        if not item.get("title"):
            item["title"] = eff_title

        entry_summary = {
            "id": wid,
            "title": eff_title,
            "shared_title": shared_title or eff_title,
            "updated_at": rem_upd or shared_upd,
            "workshop_url": f"https://steamcommunity.com/sharedfiles/filedetails/?id={wid}",
            "steam_url": f"steam://url/CommunityFilePage/{wid}",
        }

        if loc is not None:
            loc_mtime = _local_dir_mtime(loc.source_path)
            entry_summary["local_mod_id"] = loc.id
            entry_summary["local_enabled"] = bool(loc.enabled)
            installed.append(entry_summary)
            compare_ts = rem_upd if rem_upd > 0 else shared_upd
            if loc_mtime > 0 and compare_ts > loc_mtime + 60:
                updated_version_hint.append(
                    {
                        **entry_summary,
                        "local_mtime": loc_mtime,
                        "remote_updated_at": compare_ts,
                    }
                )
        else:
            if online_ok and rem is not None and rem_result != 1:
                unavailable_or_private_skip.append(
                    {
                        **entry_summary,
                        "reason": "该工坊条目已下架、设为私密或不可访问，将自动跳过。",
                    }
                )
            elif online_ok and rem is None and all_wids:
                unavailable_or_private_skip.append(
                    {
                        **entry_summary,
                        "reason": "未在 Steam 创意工坊查询到该条目，将自动跳过。",
                    }
                )
            else:
                to_subscribe.append(entry_summary)

    local_hints_status: list[dict[str, Any]] = []
    for lh in payload.get("local_mods_hint") or []:
        slug = str(lh.get("slug") or "")
        hit = local_slugs.get(slug.lower())
        local_hints_status.append(
            {
                "slug": slug,
                "name": str(lh.get("name") or slug),
                "installed": hit is not None,
                "local_mod_id": hit.id if hit is not None else None,
            }
        )

    cfg_overrides = payload.get("cfg_overrides") or {}
    cfg_entry_count = sum(
        len(kv) for sec_map in cfg_overrides.values() for kv in sec_map.values()
    )

    return {
        "ok": True,
        "payload": payload,
        "short_preview": build_short_preview(re.sub(r"\s+", "", code), payload),
        "online_checked": online_ok,
        "online_error": online_error,
        "installed": installed,
        "to_subscribe": to_subscribe,
        "unavailable_or_private_skip": unavailable_or_private_skip,
        "updated_version_hint": updated_version_hint,
        "local_mods_hint": local_hints_status,
        "cfg_override_count": cfg_entry_count,
        "cfg_override_files": sorted(cfg_overrides.keys()),
    }


def import_share_code(
    paths: AppPaths,
    code: str,
    *,
    apply_cfg_overrides: bool = False,
    profile_name: Optional[str] = None,
    online_check: bool = False,
    opener: Any = None,
) -> dict[str, Any]:
    """Import an `FCMM2:` or `FCMM1:` share code into a profile, UGC preferences, and optional sanitized `.cfg` overrides."""
    pre = preflight_share_code(paths, code, online_check=online_check, opener=opener)
    payload = pre["payload"]

    state = load_state(paths)
    profiles = state.get("profiles") if isinstance(state.get("profiles"), dict) else {}

    desired_name = str(profile_name or payload.get("name") or "分享方案").strip()[:80] or "分享方案"
    if desired_name in profiles and isinstance(profiles[desired_name], dict) and profiles[desired_name].get("builtin"):
        desired_name = f"{desired_name}（分享导入）"

    # Build target enabled_ids from installed + subscribable Workshop IDs (skipping unavailable/private)
    skipped_ids = {str(x["id"]) for x in pre["unavailable_or_private_skip"]}
    enabled_ids: list[str] = []
    for item in payload.get("workshop_mods") or []:
        wid = str(item["id"])
        if wid in skipped_ids:
            continue
        if wid not in enabled_ids:
            enabled_ids.append(wid)

    # Also include matched local_mods_hint already present locally
    for lh in pre["local_mods_hint"]:
        if lh.get("installed") and lh.get("local_mod_id") and lh["local_mod_id"] not in enabled_ids:
            enabled_ids.append(str(lh["local_mod_id"]))

    save_profile(
        paths,
        name=desired_name,
        enabled_ids=enabled_ids,
        description=f"从分享码导入（含 {len(payload.get('workshop_mods') or [])} 个工坊模组）。",
    )
    state = apply_profile(paths, desired_name)

    # Sync appearance priority & per-NPC winners
    prio = [str(x) for x in (payload.get("appearance_priority") or []) if str(x) not in skipped_ids]
    winners = {
        str(k): str(v)
        for k, v in (payload.get("appearance_winners") or {}).items()
        if str(v) not in skipped_ids
    }
    if prio:
        state["ugc_priority"] = prio
        state["ugc_configured"] = True
    if winners:
        merged_winners = dict(state.get("ugc_winners") or {})
        merged_winners.update(winners)
        state["ugc_winners"] = merged_winners
        state["ugc_configured"] = True
    save_state(paths, state)

    applied_cfg_count = 0
    skipped_cfg_count = 0
    if apply_cfg_overrides and paths.game_dir is not None and paths.game_dir.is_dir():
        cfg_overrides = payload.get("cfg_overrides") or {}
        for cfg_file, sec_map in cfg_overrides.items():
            if not isinstance(sec_map, dict):
                continue
            if str(cfg_file).strip().lower() in SENSITIVE_CFG_FILES:
                skipped_cfg_count += sum(len(kv) for kv in sec_map.values() if isinstance(kv, dict))
                continue
            updates: list[dict[str, str]] = []
            for section, kv_map in sec_map.items():
                if not isinstance(kv_map, dict):
                    continue
                for key, val in kv_map.items():
                    val_s = str(val if val is not None else "").strip()
                    if _is_safe_cfg_override_entry(str(cfg_file), str(section), str(key), val_s):
                        updates.append({"section": str(section), "key": str(key), "value": val_s})
                    else:
                        skipped_cfg_count += 1
            if updates:
                try:
                    update_config_values(paths, str(cfg_file), updates)
                    applied_cfg_count += len(updates)
                except Exception:
                    skipped_cfg_count += len(updates)

    missing_wids = [str(x["id"]) for x in pre["to_subscribe"]]
    return {
        "ok": True,
        "success": True,
        "profile_name": desired_name,
        "enabled_ids": enabled_ids,
        "installed_count": len(pre["installed"]),
        "to_subscribe": pre["to_subscribe"],
        "missing_workshop_ids": missing_wids,
        "unavailable_or_private_skip": pre["unavailable_or_private_skip"],
        "updated_version_hint": pre["updated_version_hint"],
        "local_mods_hint": pre["local_mods_hint"],
        "applied_cfg_count": applied_cfg_count,
        "skipped_cfg_count": skipped_cfg_count,
        "message": (
            f"已导入方案「{desired_name}」：本地已就绪 {len(pre['installed'])} 个，"
            f"待订阅 {len(missing_wids)} 个，跳过失效条目 {len(pre['unavailable_or_private_skip'])} 个。"
        ),
    }
