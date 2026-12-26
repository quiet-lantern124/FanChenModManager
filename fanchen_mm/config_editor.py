"""Dual-mode lossless BepInEx .cfg visual configuration parser & updater.

Supports BOTH:
1. Raw seed INI files (e.g. freshly extracted BepInEx.cfg / org.a1indextts.mod.cfg before
   first game launch, with zero # Setting type comments and empty-value keys like `Key =`).
2. Full BepInEx 6 ConfigFile metadata (`## description`, `# Setting type:`, `# Default value:`,
   `# Acceptable values:`, `# Acceptable value range: From X to Y`, multi-flag enums).

Updates values strictly in-place, preserving UTF-8 / UTF-8-SIG BOM, line endings (CRLF / LF),
blank lines, comments, and untouched entries 100% losslessly.
"""

from __future__ import annotations

import os
import re
import zipfile
from pathlib import Path
from typing import Any, Optional

from .models import ModInfo
from .paths import AppPaths
from .scanner import _decode_zip_name, load_rules

_SAFE_CFG_NAME_RE = re.compile(r"^[A-Za-z0-9_.\-\u4e00-\u9fff]+\.cfg$", re.IGNORECASE)
_RANGE_RE = re.compile(
    r"From\s+([+-]?\d+(?:\.\d+)?)\s+to\s+([+-]?\d+(?:\.\d+)?)",
    re.IGNORECASE,
)
_KEYCODE_HINT_RE = re.compile(r"(hotkey|shortcut|keybind|key)$", re.IGNORECASE)
_KEY_VALUE_HINT_RE = re.compile(
    r"^(None|F([1-9]|1[0-9]|2[0-4])|Escape|Tab|Space|Return|Insert|Delete|Home|End|PageUp|PageDown|"
    r"(Left|Right)(Control|Shift|Alt)(\s*\+\s*[A-Za-z0-9]+)*)$",
    re.IGNORECASE,
)


def _validate_cfg_filename(file_name: str) -> str:
    clean = str(file_name or "").strip()
    if (
        not clean
        or Path(clean).name != clean
        or ".." in clean
        or "/" in clean
        or "\\" in clean
        or not _SAFE_CFG_NAME_RE.match(clean)
    ):
        raise ValueError(f"非法的配置文件名: {file_name}")
    return clean


def _decode_cfg_bytes(raw: bytes) -> tuple[str, bool, str]:
    """Return (text, has_utf8_bom, newline_style)."""
    has_bom = raw.startswith(b"\xef\xbb\xbf")
    newline = "\r\n" if b"\r\n" in raw else "\n"
    for enc in ("utf-8-sig", "utf-8", "gb18030"):
        try:
            text = raw.decode(enc)
            return text, has_bom, newline
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace"), has_bom, newline


def _parse_number(s: str) -> int | float:
    if "." in s:
        return float(s)
    return int(s)


def _infer_type_and_widget(
    key: str,
    value: str,
    declared_type: Optional[str],
    acceptable_values: Optional[list[str]],
    val_range: Optional[dict[str, int | float]],
    multi_value: bool,
) -> tuple[str, str]:
    """Determine (setting_type, widget) for both annotated BepInEx 6 and raw seed .cfg entries."""
    val_s = value.strip()

    if declared_type:
        dt = declared_type.strip()
        dt_low = dt.lower()
        if dt_low in ("boolean", "bool"):
            return ("Boolean", "switch")
        if dt_low in ("keyboardshortcut", "keycode") or (
            _KEYCODE_HINT_RE.search(key) and dt_low == "string" and _KEY_VALUE_HINT_RE.match(val_s)
        ):
            return (dt, "hotkey")
        if acceptable_values:
            return (dt, "multi_select" if multi_value else "select")
        if dt_low in ("int32", "int64", "int16", "byte", "uint32", "single", "double", "float", "decimal"):
            if val_range is not None:
                return (dt, "slider")
            return (dt, "number")
        return (dt, "text")

    # Raw seed INI value inference (when # Setting type: is absent)
    if val_s.lower() in ("true", "false"):
        return ("Boolean", "switch")
    if _KEYCODE_HINT_RE.search(key) and (not val_s or _KEY_VALUE_HINT_RE.match(val_s)):
        return ("KeyCode", "hotkey")
    if re.fullmatch(r"[+-]?\d+", val_s):
        return ("Int32", "number")
    if re.fullmatch(r"[+-]?\d+\.\d+", val_s):
        return ("Single", "number")
    return ("String", "text")


def parse_bepinex_cfg_text(text: str) -> tuple[Optional[str], list[dict[str, Any]]]:
    """Parse BepInEx .cfg text into (plugin_header, sections)."""
    plugin_header_lines: list[str] = []
    sections: list[dict[str, Any]] = []
    section_map: dict[str, dict[str, Any]] = {}

    current_section: Optional[str] = None
    desc_lines: list[str] = []
    declared_type: Optional[str] = None
    default_value: Optional[str] = None
    acceptable_values: Optional[list[str]] = None
    val_range: Optional[dict[str, int | float]] = None
    multi_value = False

    def _reset_entry_meta() -> None:
        nonlocal desc_lines, declared_type, default_value, acceptable_values, val_range, multi_value
        desc_lines = []
        declared_type = None
        default_value = None
        acceptable_values = None
        val_range = None
        multi_value = False

    for raw_line in text.splitlines():
        stripped = raw_line.strip()
        if not stripped:
            if current_section is None and desc_lines:
                plugin_header_lines.extend(desc_lines)
            _reset_entry_meta()
            continue

        if stripped.startswith("[") and stripped.endswith("]"):
            if current_section is None and desc_lines:
                plugin_header_lines.extend(desc_lines)
            _reset_entry_meta()
            sec_name = stripped[1:-1].strip()
            current_section = sec_name
            if sec_name not in section_map:
                sec_obj = {"name": sec_name, "entries": []}
                section_map[sec_name] = sec_obj
                sections.append(sec_obj)
            continue

        if stripped.startswith("##"):
            comment_body = stripped[2:].strip()
            if current_section is None:
                plugin_header_lines.append(comment_body)
            elif comment_body:
                desc_lines.append(comment_body)
            continue

        if stripped.startswith("#") or stripped.startswith(";"):
            meta_body = stripped[1:].strip()
            low_meta = meta_body.lower()
            if low_meta.startswith("setting type:"):
                declared_type = meta_body.split(":", 1)[1].strip()
            elif low_meta.startswith("default value:"):
                default_value = meta_body.split(":", 1)[1].strip()
            elif low_meta.startswith("acceptable values:"):
                raw_vals = meta_body.split(":", 1)[1].strip()
                acceptable_values = [v.strip() for v in raw_vals.split(",") if v.strip()]
            elif low_meta.startswith("acceptable value range:"):
                m = _RANGE_RE.search(meta_body)
                if m:
                    lo = _parse_number(m.group(1))
                    hi = _parse_number(m.group(2))
                    is_float = isinstance(lo, float) or isinstance(hi, float)
                    val_range = {
                        "min": lo,
                        "max": hi,
                        "step": 0.05 if is_float else 1,
                    }
            elif low_meta.startswith("multiple values can be set"):
                multi_value = True
            continue

        if "=" in raw_line:
            if current_section is None:
                current_section = "General"
                if current_section not in section_map:
                    sec_obj = {"name": current_section, "entries": []}
                    section_map[current_section] = sec_obj
                    sections.append(sec_obj)

            k_part, v_part = raw_line.split("=", 1)
            key = k_part.strip()
            val = v_part.strip()
            s_type, widget = _infer_type_and_widget(
                key=key,
                value=val,
                declared_type=declared_type,
                acceptable_values=acceptable_values,
                val_range=val_range,
                multi_value=multi_value,
            )
            entry = {
                "section": current_section,
                "key": key,
                "value": val,
                "default_value": default_value,
                "setting_type": s_type,
                "widget": widget,
                "description": "\n".join(desc_lines),
                "acceptable_values": acceptable_values,
                "range": val_range,
                "multi_value": multi_value,
            }
            section_map[current_section]["entries"].append(entry)
            _reset_entry_meta()

    header_str = "\n".join(x for x in plugin_header_lines if x) or None
    return header_str, sections


def _find_package_cfg_bytes(mod: ModInfo) -> dict[str, bytes]:
    """Locate default .cfg files bundled inside an undeployed or deployed mod package."""
    found: dict[str, bytes] = {}
    if not mod.source_path:
        return found

    src = Path(mod.source_path)
    if mod.mod_type == "bepinex_zip" and mod.zip_path:
        zp = Path(mod.zip_path)
        if zp.is_file():
            try:
                with zipfile.ZipFile(zp, "r") as zf:
                    for info in zf.infolist():
                        if info.is_dir():
                            continue
                        name = _decode_zip_name(info).lstrip("/")
                        low = name.lower()
                        if "bepinex/config/" in low and low.endswith(".cfg"):
                            fname = Path(name).name
                            if fname.lower() != "bepinex.cfg":
                                found[fname] = zf.read(info)
            except (OSError, zipfile.BadZipFile):
                pass
        return found

    search_roots = []
    if mod.mod_type == "bepinex_mirror" and mod.mirror_root:
        search_roots.append(src / mod.mirror_root / "BepInEx" / "config")
    search_roots.append(src / "BepInEx" / "config")

    for cfg_dir in search_roots:
        if cfg_dir.is_dir():
            try:
                for p in sorted(cfg_dir.glob("*.cfg")):
                    if p.is_file() and p.name.lower() != "bepinex.cfg":
                        found.setdefault(p.name, p.read_bytes())
            except OSError:
                pass
    return found


def _match_cfg_to_mod(
    cfg_filename: str,
    header_text: Optional[str],
    mods: list[ModInfo],
    rules: dict[str, Any],
) -> tuple[Optional[str], str]:
    """Return (mod_id, mod_name) owning a given .cfg file."""
    low_name = cfg_filename.lower()
    if low_name == "bepinex.cfg":
        return (None, "BepInEx 底座配置")

    known_mods = rules.get("known_mods", {})
    rule_to_mod: dict[str, ModInfo] = {m.rule_id: m for m in mods if m.rule_id}

    for rule_id, meta in known_mods.items():
        if not isinstance(meta, dict):
            continue
        cfg_list = [str(c).lower() for c in meta.get("cfg_files", [])]
        if low_name in cfg_list:
            if rule_id in rule_to_mod:
                m = rule_to_mod[rule_id]
                return (m.id, m.name)

    stem_low = Path(cfg_filename).stem.lower()
    header_low = (header_text or "").lower()
    for mod in mods:
        if low_name in [c.lower() for c in mod.cfg_files]:
            return (mod.id, mod.name)
        tokens = [
            *(p.lower() for p in mod.plugin_dirs),
            *(Path(d).stem.lower() for d in mod.dll_files),
        ]
        for tok in tokens:
            if tok and (tok == stem_low or tok in stem_low or tok in header_low):
                return (mod.id, mod.name)

    return (None, Path(cfg_filename).stem)


def list_config_files(
    paths: AppPaths,
    mods: Optional[list[ModInfo]] = None,
    mod_id: Optional[str] = None,
) -> list[dict[str, Any]]:
    """List deployed BepInEx/config/*.cfg files plus package default previews for undeployed mods."""
    rules = load_rules(paths=paths)
    if mods is None:
        from .deployer import load_state
        from .scanner import scan_all_mods

        mods = scan_all_mods(paths, state=load_state(paths), rules=rules)

    results: list[dict[str, Any]] = []
    seen_lower: set[str] = set()

    if paths.game_dir is not None:
        cfg_dir = paths.game_dir / "BepInEx" / "config"
        if cfg_dir.is_dir():
            try:
                for p in sorted(cfg_dir.glob("*.cfg"), key=lambda x: x.name.lower()):
                    if not p.is_file():
                        continue
                    raw = p.read_bytes()
                    text, _, _ = _decode_cfg_bytes(raw)
                    header, _ = parse_bepinex_cfg_text(text)
                    owner_id, owner_name = _match_cfg_to_mod(p.name, header, mods, rules)
                    seen_lower.add(p.name.lower())
                    results.append(
                        {
                            "file": p.name,
                            "mod_id": owner_id,
                            "mod_name": owner_name,
                            "writable": True,
                            "source": "deployed",
                            "size_bytes": len(raw),
                            "path": str(p),
                        }
                    )
            except OSError:
                pass

    # Include package preview .cfg files for mods whose .cfg is not yet on disk
    for mod in mods:
        pkg_cfgs = _find_package_cfg_bytes(mod)
        for fname, raw in sorted(pkg_cfgs.items(), key=lambda kv: kv[0].lower()):
            if fname.lower() in seen_lower:
                continue
            seen_lower.add(fname.lower())
            results.append(
                {
                    "file": fname,
                    "mod_id": mod.id,
                    "mod_name": mod.name,
                    "writable": paths.game_dir is not None and paths.game_dir.is_dir(),
                    "source": "package_preview",
                    "size_bytes": len(raw),
                    "path": mod.source_path,
                }
            )

    if mod_id:
        target_id = str(mod_id).strip()
        results = [r for r in results if r.get("mod_id") == target_id]

    return results


def _find_deployed_cfg_path(paths: AppPaths, clean_name: str) -> Optional[Path]:
    if paths.game_dir is None:
        return None
    cfg_dir = paths.game_dir / "BepInEx" / "config"
    if not cfg_dir.is_dir():
        return None
    direct = cfg_dir / clean_name
    if direct.is_file():
        return direct
    low = clean_name.lower()
    try:
        for item in cfg_dir.iterdir():
            if item.is_file() and item.name.lower() == low:
                return item
    except OSError:
        pass
    return None


def read_config_detail(
    paths: AppPaths,
    file_name: str,
    mods: Optional[list[ModInfo]] = None,
    mod_id: Optional[str] = None,
) -> dict[str, Any]:
    """Read and parse a .cfg file into sections & typed widget schemas."""
    clean_name = _validate_cfg_filename(file_name)
    rules = load_rules(paths=paths)
    if mods is None:
        from .deployer import load_state
        from .scanner import scan_all_mods

        mods = scan_all_mods(paths, state=load_state(paths), rules=rules)

    disk_path = _find_deployed_cfg_path(paths, clean_name)
    if disk_path is not None:
        raw = disk_path.read_bytes()
        text, _, _ = _decode_cfg_bytes(raw)
        header, sections = parse_bepinex_cfg_text(text)
        owner_id, owner_name = _match_cfg_to_mod(disk_path.name, header, mods, rules)
        return {
            "ok": True,
            "file": disk_path.name,
            "mod_id": mod_id or owner_id,
            "mod_name": owner_name,
            "writable": True,
            "source": "deployed",
            "plugin_header": header,
            "sections": sections,
        }

    # Fallback: package preview from mods
    candidate_mods = [m for m in mods if not mod_id or m.id == mod_id] + [
        m for m in mods if mod_id and m.id != mod_id
    ]
    for mod in candidate_mods:
        pkg_cfgs = _find_package_cfg_bytes(mod)
        for fname, raw in pkg_cfgs.items():
            if fname.lower() == clean_name.lower():
                text, _, _ = _decode_cfg_bytes(raw)
                header, sections = parse_bepinex_cfg_text(text)
                return {
                    "ok": True,
                    "file": fname,
                    "mod_id": mod.id,
                    "mod_name": mod.name,
                    "writable": paths.game_dir is not None and paths.game_dir.is_dir(),
                    "source": "package_preview",
                    "plugin_header": header,
                    "sections": sections,
                }

    raise KeyError(f"未找到配置文件: {clean_name}")


def _serialize_lossless_cfg_updates(text: str, newline: str, updates: list[dict[str, Any]]) -> str:
    """Apply [{section, key, value}] updates strictly in-place while preserving 100% of comments & layout."""
    pending: dict[tuple[str, str], tuple[str, str, str]] = {}
    for item in updates:
        if not isinstance(item, dict):
            continue
        sec = str(item.get("section") or "General").strip()
        key = str(item.get("key") or "").strip()
        if not key:
            continue
        val_obj = item.get("value")
        if isinstance(val_obj, bool):
            val_str = "true" if val_obj else "false"
        elif val_obj is None:
            val_str = ""
        else:
            val_str = str(val_obj)
        pending[(sec.lower(), key.lower())] = (sec, key, val_str)

    if not pending:
        return text

    lines = text.splitlines()
    had_trailing_newline = text.endswith("\n") or text.endswith("\r\n")
    out_lines: list[str] = []
    cur_sec_low: Optional[str] = None
    cur_sec_raw: Optional[str] = None
    applied: set[tuple[str, str]] = set()

    def _flush_missing_keys_for_section(sec_low: Optional[str]) -> None:
        if sec_low is None:
            return
        to_append = [
            (pair, info)
            for pair, info in pending.items()
            if pair[0] == sec_low and pair not in applied
        ]
        if not to_append:
            return
        # Insert right before trailing blank lines of the current section
        insert_idx = len(out_lines)
        while insert_idx > 0 and out_lines[insert_idx - 1].strip() == "":
            insert_idx -= 1
        extra = [f"{orig_key} = {val_str}" if val_str != "" else f"{orig_key} =" for _, (_, orig_key, val_str) in to_append]
        for offset, new_line in enumerate(extra):
            out_lines.insert(insert_idx + offset, new_line)
        for pair, _ in to_append:
            applied.add(pair)

    for raw_line in lines:
        stripped = raw_line.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            _flush_missing_keys_for_section(cur_sec_low)
            cur_sec_raw = stripped[1:-1].strip()
            cur_sec_low = cur_sec_raw.lower()
            out_lines.append(raw_line)
            continue

        if (
            not stripped
            or stripped.startswith("#")
            or stripped.startswith(";")
            or "=" not in raw_line
        ):
            out_lines.append(raw_line)
            continue

        eff_sec_low = cur_sec_low if cur_sec_low is not None else "general"
        eq_idx = raw_line.index("=")
        lhs = raw_line[:eq_idx]
        rhs = raw_line[eq_idx + 1 :]
        key_low = lhs.strip().lower()
        pair = (eff_sec_low, key_low)

        if pair in pending:
            _, _, new_val = pending[pair]
            # Preserve exact leading spacing on RHS (e.g. `Key = Value` vs `Key=Value`)
            leading_ws_match = re.match(r"^(\s*)", rhs)
            leading_ws = leading_ws_match.group(1) if leading_ws_match else " "
            if not leading_ws and lhs.endswith(" "):
                leading_ws = " "
            if new_val == "":
                # Match `Key =` when empty
                out_lines.append(f"{lhs.rstrip()} =")
            else:
                if not leading_ws and "=" in raw_line and not raw_line[eq_idx + 1 :].startswith(" ") and rhs.strip() != "":
                    out_lines.append(f"{lhs}={new_val}")
                else:
                    ws = leading_ws if leading_ws else " "
                    out_lines.append(f"{lhs}={ws}{new_val}")
            applied.add(pair)
        else:
            out_lines.append(raw_line)

    _flush_missing_keys_for_section(cur_sec_low)

    # Append brand-new [Section] blocks for any updates whose section did not exist yet
    remaining_by_sec: dict[str, list[tuple[str, str]]] = {}
    sec_case_map: dict[str, str] = {}
    for pair, (orig_sec, orig_key, val_str) in pending.items():
        if pair not in applied:
            sec_low = pair[0]
            sec_case_map.setdefault(sec_low, orig_sec)
            remaining_by_sec.setdefault(sec_low, []).append((orig_key, val_str))

    for sec_low, kv_list in remaining_by_sec.items():
        if out_lines and out_lines[-1].strip() != "":
            out_lines.append("")
        out_lines.append(f"[{sec_case_map[sec_low]}]")
        for orig_key, val_str in kv_list:
            out_lines.append(f"{orig_key} = {val_str}" if val_str != "" else f"{orig_key} =")

    joined = newline.join(out_lines)
    if had_trailing_newline or remaining_by_sec:
        joined += newline
    return joined


def update_config_values(
    paths: AppPaths,
    file_name: str,
    updates: list[dict[str, Any]],
) -> dict[str, Any]:
    """Losslessly update key values in game_dir/BepInEx/config/<file_name>."""
    clean_name = _validate_cfg_filename(file_name)
    if paths.game_dir is None or not paths.game_dir.is_dir():
        raise ValueError("未找到有效的游戏目录，无法保存配置文件。")

    cfg_dir = paths.game_dir / "BepInEx" / "config"
    cfg_dir.mkdir(parents=True, exist_ok=True)
    disk_path = _find_deployed_cfg_path(paths, clean_name)

    has_bom = False
    newline = "\n"
    text = ""

    if disk_path is not None:
        raw = disk_path.read_bytes()
        text, has_bom, newline = _decode_cfg_bytes(raw)
        target_path = disk_path
    else:
        target_path = cfg_dir / clean_name
        # Seed from package template if a mod provides one
        from .deployer import load_state
        from .scanner import scan_all_mods

        mods = scan_all_mods(paths, state=load_state(paths))
        for mod in mods:
            pkg_cfgs = _find_package_cfg_bytes(mod)
            for fname, raw in pkg_cfgs.items():
                if fname.lower() == clean_name.lower():
                    text, has_bom, newline = _decode_cfg_bytes(raw)
                    target_path = cfg_dir / fname
                    break
            if text:
                break

    updated_text = _serialize_lossless_cfg_updates(text, newline, updates)
    encoded = updated_text.encode("utf-8-sig" if has_bom else "utf-8")

    tmp_path = target_path.with_suffix(target_path.suffix + ".tmp")
    tmp_path.write_bytes(encoded)
    os.replace(tmp_path, target_path)

    return read_config_detail(paths, target_path.name)
