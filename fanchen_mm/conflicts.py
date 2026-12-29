"""Four-dimensional conflict diagnostics & structured 1-click auto_fix descriptors."""

from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any, Optional
from urllib.parse import urlparse

from .models import ConflictItem, ModInfo
from .paths import AppPaths, get_game_status
from .scanner import CODE_MOD_TYPES, is_shared_contract, load_rules

_HOTKEY_KEY_TOKENS = ("hotkey", "shortcut", "keycode", "togglekey", "menukey", "keybind")
_HOTKEY_SPLIT_RE = re.compile(r"[\s+,|]+")


def _parse_cfg_key_values(cfg_path: Path) -> list[tuple[str, str, str]]:
    """Return ordered list of (section, key, value) from a BepInEx .cfg file."""
    entries: list[tuple[str, str, str]] = []
    if not cfg_path.is_file():
        return entries
    current_section = ""
    try:
        for raw_line in cfg_path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#") or line.startswith(";"):
                continue
            if line.startswith("[") and line.endswith("]"):
                current_section = line[1:-1].strip()
                continue
            if "=" in line:
                k, v = line.split("=", 1)
                key_s = k.strip()
                if key_s:
                    entries.append((current_section, key_s, v.strip()))
    except OSError:
        return entries
    return entries


def _collect_mod_cfg_paths(
    mod: ModInfo,
    config_dir: Optional[Path],
    rules: dict[str, Any],
) -> list[Path]:
    """Resolve existing on-disk .cfg files belonging to a mod under BepInEx/config/."""
    if config_dir is None or not config_dir.is_dir():
        return []
    found: list[Path] = []
    seen_low: set[str] = set()

    def _add(p: Optional[Path]) -> None:
        if p is not None and p.is_file() and p.name.lower() != "bepinex.cfg":
            low = p.name.lower()
            if low not in seen_low:
                seen_low.add(low)
                found.append(p)

    for cname in mod.cfg_files:
        _add(_find_cfg_ci(config_dir, str(cname)))

    known_mods = rules.get("known_mods")
    if mod.rule_id and isinstance(known_mods, dict):
        entry = known_mods.get(mod.rule_id)
        if isinstance(entry, dict):
            for cname in entry.get("cfg_files", []):
                _add(_find_cfg_ci(config_dir, str(cname)))

    if mod.bepinex_guid:
        _add(_find_cfg_ci(config_dir, f"{mod.bepinex_guid}.cfg"))

    tokens = [
        tok.lower()
        for tok in (*mod.plugin_dirs, *(Path(d).stem for d in mod.dll_files))
        if tok and len(tok) >= 3
    ]
    if tokens:
        try:
            for item in sorted(config_dir.glob("*.cfg"), key=lambda p: p.name.lower()):
                stem_low = item.stem.lower()
                if any(tok == stem_low or tok in stem_low for tok in tokens):
                    _add(item)
        except OSError:
            pass

    return found


def _locate_mod_hotkey_in_cfgs(
    mod: ModInfo,
    hotkey: str,
    config_dir: Optional[Path],
    rules: dict[str, Any],
) -> tuple[Optional[tuple[int, str, str, str, str]], bool]:
    """Scan mod's .cfg files for a conflicting hotkey entry.

    Returns (best_match, rebound_away_from_hotkey) where:
    - best_match is (rank, cfg_filename, section, key, value) if found (rank 0 best), else None
    - rebound_away_from_hotkey is True when the mod's .cfg has explicit Hotkey/Shortcut key(s)
      on disk and NONE of them still match `hotkey` (meaning user already changed/disabled it).
    """
    hk_upper = hotkey.strip().upper()
    cfg_paths = _collect_mod_cfg_paths(mod, config_dir, rules)
    if not cfg_paths:
        return None, False

    best_match: Optional[tuple[int, str, str, str, str]] = None
    saw_any_hotkey_key = False
    saw_matching_value = False

    for cfg_path in cfg_paths:
        for section, key, val in _parse_cfg_key_values(cfg_path):
            key_low = key.lower()
            val_upper = val.upper()
            tokens = [t for t in _HOTKEY_SPLIT_RE.split(val_upper) if t]
            is_hotkey_key = any(tok in key_low for tok in _HOTKEY_KEY_TOKENS)
            exact_val = val_upper == hk_upper
            token_val = hk_upper in tokens

            if is_hotkey_key:
                saw_any_hotkey_key = True
            if exact_val or token_val:
                saw_matching_value = True

            rank: Optional[int] = None
            if is_hotkey_key and exact_val:
                rank = 0
            elif is_hotkey_key and token_val:
                rank = 1
            elif exact_val:
                rank = 2
            elif is_hotkey_key:
                rank = 3

            if rank is not None:
                cand = (rank, cfg_path.name, section, key, val)
                if best_match is None or cand[0] < best_match[0]:
                    best_match = cand

    rebound_away = saw_any_hotkey_key and (not saw_matching_value)
    return best_match, rebound_away


def _read_bepinex_cfg_value(cfg_path: Path, section: str, key: str) -> Optional[str]:
    if not cfg_path.is_file():
        return None
    target_section = section.strip().lower()
    target_key = key.strip().lower()
    current_section = ""
    try:
        for raw_line in cfg_path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#") or line.startswith(";"):
                continue
            if line.startswith("[") and line.endswith("]"):
                current_section = line[1:-1].strip().lower()
                continue
            if current_section == target_section and "=" in line:
                k, v = line.split("=", 1)
                if k.strip().lower() == target_key:
                    return v.strip()
    except OSError:
        return None
    return None


def _find_cfg_ci(config_dir: Path, filename: str) -> Optional[Path]:
    if not config_dir.is_dir():
        return None
    direct = config_dir / filename
    if direct.is_file():
        return direct
    target = filename.lower()
    try:
        for item in config_dir.iterdir():
            if item.is_file() and item.name.lower() == target:
                return item
    except OSError:
        pass
    return None


def _mod_matches_keywords(mod: ModInfo, rule_id: Optional[str], keywords: list[str]) -> bool:
    if rule_id and mod.rule_id and mod.rule_id.lower() == rule_id.lower():
        return True
    haystacks = [
        mod.id.lower(),
        mod.name.lower(),
        (mod.workshop_id or "").lower(),
        (mod.rule_id or "").lower(),
        *(p.lower() for p in mod.plugin_dirs),
        *(d.lower() for d in mod.dll_files),
    ]
    for kw in keywords:
        kw_l = str(kw).lower()
        if kw_l and any(kw_l in h for h in haystacks):
            return True
    return False


def _mod_matches_trigger(mod: ModInfo, triggers: list[str]) -> bool:
    haystacks = {
        mod.id.lower(),
        (mod.workshop_id or "").lower(),
        (mod.rule_id or "").lower(),
        *(p.lower() for p in mod.plugin_dirs),
    }
    name_l = mod.name.lower()
    for trig in triggers:
        t = str(trig).lower()
        if t in haystacks or t in name_l:
            return True
    return False


def _mod_satisfies_prereq(mod: ModInfo, req: dict[str, Any]) -> bool:
    """Multi-dimensional OR match for prerequisite satisfaction (workshop_id / rule_id / plugin_dirs / dll_names / contracts)."""
    req_wid = str(req.get("workshop_id") or "").strip()
    if req_wid and (
        mod.workshop_id == req_wid
        or mod.id == req_wid
        or mod.id == f"workshop:{req_wid}"
    ):
        return True

    req_rule_id = str(req.get("rule_id") or "").strip().lower()
    if req_rule_id and mod.rule_id and mod.rule_id.lower() == req_rule_id:
        return True

    req_pdirs = {str(x).strip().lower() for x in (req.get("plugin_dirs") or []) if str(x).strip()}
    if req_pdirs and ({p.lower() for p in mod.plugin_dirs} & req_pdirs):
        return True

    mod_dlls_norm = {
        Path(d).name.lower().removesuffix(".disabled").removesuffix(".off")
        for d in (*mod.dll_files, *mod.contracts)
    }
    req_dlls = {Path(str(x)).name.lower() for x in (req.get("dll_names") or []) if str(x).strip()}
    if req_dlls and (mod_dlls_norm & req_dlls):
        return True

    req_contracts = {Path(str(x)).name.lower() for x in (req.get("contracts") or []) if str(x).strip()}
    if req_contracts and req_contracts.issubset(mod_dlls_norm):
        return True

    return False


def _collect_active_plugin_dll_names(game_dir: Optional[Path]) -> set[str]:
    """Collect lowercase active `.dll` filenames currently present under BepInEx/plugins/."""
    found: set[str] = set()
    if game_dir is None:
        return found
    plugins_dir = game_dir / "BepInEx" / "plugins"
    if not plugins_dir.is_dir():
        return found
    try:
        for p in plugins_dir.rglob("*.dll"):
            if p.is_file() and p.name.lower().endswith(".dll"):
                found.add(p.name.lower())
    except OSError:
        pass
    return found


def _extract_settings_url(settings_data: Optional[dict[str, Any]]) -> Optional[str]:
    if not isinstance(settings_data, dict):
        return None
    ainpc = settings_data.get("ainpc")
    if isinstance(ainpc, dict):
        custom = ainpc.get("custom")
        if isinstance(custom, dict) and isinstance(custom.get("url"), str):
            return custom["url"]
        if isinstance(ainpc.get("url"), str):
            return ainpc["url"]
    if isinstance(settings_data.get("url"), str):
        return settings_data["url"]
    return None


def _load_settings_if_needed(
    paths: AppPaths,
    settings_data: Optional[dict[str, Any]],
) -> Optional[dict[str, Any]]:
    if settings_data is not None:
        return settings_data
    if paths.appdata_dir is None:
        return None
    settings_path = paths.appdata_dir / "settings.json"
    if not settings_path.is_file():
        return None
    try:
        loaded = json.loads(settings_path.read_text(encoding="utf-8-sig", errors="replace"))
        return loaded if isinstance(loaded, dict) else None
    except (OSError, json.JSONDecodeError):
        return None


def analyze_conflicts(
    mods: list[ModInfo],
    paths: AppPaths,
    rules: Optional[dict[str, Any]] = None,
    settings_data: Optional[dict[str, Any]] = None,
) -> list[ConflictItem]:
    """Run 4-dimensional diagnostics with benign UGC overlap separation & 1-click auto_fix metadata."""
    resolved_rules = rules if rules is not None else load_rules(paths=paths)
    conflicts: list[ConflictItem] = []

    enabled_mods = [m for m in mods if m.enabled]
    active_or_deployed = [m for m in mods if m.enabled or m.deployed]
    npc_names_dict: dict[str, str] = {
        str(k).lower(): str(v) for k, v in (resolved_rules.get("npc_names") or {}).items()
    }

    # ------------------------------------------------------------------
    # Dimension 1: 良性角色外观覆盖 (category="ugc_overlap", severity="info")
    # ------------------------------------------------------------------
    ugc_target_map: dict[str, list[ModInfo]] = {}
    ugc_char_name_map: dict[str, str] = {}

    for mod in enabled_mods:
        if mod.mod_type != "native_ugc":
            continue
        item_map = {it.get("target_key"): it for it in mod.npc_items if isinstance(it, dict)}
        for target in mod.ugc_targets:
            norm_target = target.replace("\\", "/").strip("/")
            ugc_target_map.setdefault(norm_target, []).append(mod)
            if norm_target not in ugc_char_name_map:
                it = item_map.get(norm_target)
                if it and it.get("display_name"):
                    ugc_char_name_map[norm_target] = str(it["display_name"])

    for target, touching_mods in sorted(ugc_target_map.items()):
        if len(touching_mods) >= 2:
            mod_names = [m.name for m in touching_mods]
            npc_slug = target.split("/")[-1].lower()
            base_id = "_".join(npc_slug.split("_")[:2]) if npc_slug.startswith("npc_") else npc_slug
            char_name = ugc_char_name_map.get(target) or npc_names_dict.get(base_id) or npc_slug
            winner_mod = next(
                (
                    m
                    for m in touching_mods
                    if any(it.get("target_key") == target and it.get("is_winner") for it in m.npc_items)
                ),
                touching_mods[0],
            )
            fix_obj = {
                "fix_id": f"resolve_ugc:{target}",
                "kind": "open_ugc_resolver",
                "label": "挑选生效立绘",
                "params": {"target_key": target, "display_name": char_name},
            }
            conflicts.append(
                ConflictItem(
                    id=f"ugc_overlap:{target}",
                    category="ugc_overlap",
                    severity="info",
                    title=f"角色覆盖：{char_name}",
                    description=(
                        f"已启用的角色外观包「{'、'.join(mod_names)}」均包含角色「{char_name}」，"
                        f"当前生效外观来自「{winner_mod.name}」。"
                    ),
                    remediation="可在「调优与诊断 → 角色外观裁决」中并排对比立绘并点选希望生效的版本。",
                    affected_mods=[m.id for m in touching_mods],
                    details={
                        "ugc_target": target,
                        "display_name": char_name,
                        "winner_mod_id": winner_mod.id,
                        "winner_mod_name": winner_mod.name,
                        "mod_names": mod_names,
                    },
                    auto_fix=fix_obj,
                    auto_fixes=[fix_obj],
                )
            )

    # ------------------------------------------------------------------
    # Dimension 2: 规则库冲突与高危配置 (互斥组 + 已知崩溃规则 + 热键撞键)
    # ------------------------------------------------------------------
    # 2a. Mutual exclusions
    for rule in resolved_rules.get("mutual_exclusions", []):
        if not isinstance(rule, dict):
            continue
        members = rule.get("members", [])
        matched_variants: list[list[ModInfo]] = []
        for member in members:
            m_rule_id = member.get("rule_id")
            m_keywords = member.get("keywords", [])
            hits = [m for m in enabled_mods if _mod_matches_keywords(m, m_rule_id, m_keywords)]
            if hits:
                matched_variants.append(hits)
        if len(matched_variants) >= 2:
            flat_mods: list[ModInfo] = []
            seen_ids: set[str] = set()
            for group in matched_variants:
                for m in group:
                    if m.id not in seen_ids:
                        seen_ids.add(m.id)
                        flat_mods.append(m)

            choice_fixes: list[dict[str, Any]] = []
            for keep_mod in flat_mods:
                disable_others = [m.id for m in flat_mods if m.id != keep_mod.id]
                choice_fixes.append(
                    {
                        "fix_id": f"keep_only:{keep_mod.id}",
                        "kind": "disable_mod",
                        "label": f"仅保留 {keep_mod.name}",
                        "params": {
                            "keep_mod_id": keep_mod.id,
                            "disable_mod_ids": disable_others,
                        },
                    }
                )

            conflicts.append(
                ConflictItem(
                    id=f"rule_excl:{rule.get('id', 'unknown')}",
                    category="rule_conflict",
                    severity=str(rule.get("severity", "error")),
                    title=str(rule.get("title", "互斥模组冲突")),
                    description=str(rule.get("description", "")),
                    remediation=str(rule.get("remediation", "请仅启用其中一个互斥版本。")),
                    affected_mods=[m.id for m in flat_mods],
                    details={"rule_id": rule.get("id"), "mod_names": [m.name for m in flat_mods]},
                    auto_fix=choice_fixes[0] if choice_fixes else None,
                    auto_fixes=choice_fixes,
                )
            )

    # 2b. Known startup crash rules & keyword warnings
    config_dir = (paths.game_dir / "BepInEx" / "config") if paths.game_dir is not None else None
    for crash_rule in resolved_rules.get("known_crashes", []):
        if not isinstance(crash_rule, dict):
            continue
        ctype = crash_rule.get("type")
        if ctype == "bepinex_cfg_value" and config_dir is not None:
            triggers = crash_rule.get("trigger_mods", [])
            trigger_hits = [m for m in active_or_deployed if _mod_matches_trigger(m, triggers)]
            if not trigger_hits:
                continue
            cfg_files = crash_rule.get("cfg_files", [])
            section = str(crash_rule.get("section", ""))
            key = str(crash_rule.get("key", ""))
            bad_values = {str(v).lower() for v in crash_rule.get("bad_values", ["true"])}
            fix_val = str(crash_rule.get("fix_value", "false"))
            fix_label = str(crash_rule.get("fix_label", "一键修复配置"))

            for cfg_name in cfg_files:
                cfg_path = _find_cfg_ci(config_dir, str(cfg_name))
                if cfg_path is None:
                    continue
                val = _read_bepinex_cfg_value(cfg_path, section, key)
                if val is not None and val.lower() in bad_values:
                    fix_obj = {
                        "fix_id": f"fix_{crash_rule.get('id', cfg_path.name)}",
                        "kind": "set_cfg_value",
                        "label": fix_label,
                        "params": {
                            "file": cfg_path.name,
                            "section": section,
                            "key": key,
                            "value": fix_val,
                        },
                    }
                    conflicts.append(
                        ConflictItem(
                            id=f"rule_crash:{crash_rule.get('id', cfg_name)}",
                            category="rule_conflict",
                            severity=str(crash_rule.get("severity", "error")),
                            title=str(crash_rule.get("title", f"高危配置冲突 ({cfg_name})")),
                            description=str(crash_rule.get("description", "")),
                            remediation=str(crash_rule.get("remediation", "")),
                            affected_mods=[m.id for m in trigger_hits],
                            details={
                                "cfg_path": str(cfg_path),
                                "file": cfg_path.name,
                                "section": section,
                                "key": key,
                                "value": val,
                            },
                            auto_fix=fix_obj,
                            auto_fixes=[fix_obj],
                        )
                    )
                    break
        elif ctype == "mod_keyword_warning":
            kws = crash_rule.get("keywords", [])
            hits = [m for m in enabled_mods if _mod_matches_keywords(m, None, kws)]
            if hits:
                fix_obj = {
                    "fix_id": f"disable_warn:{hits[0].id}",
                    "kind": "disable_mod",
                    "label": f"停用 {hits[0].name}",
                    "params": {"disable_mod_ids": [m.id for m in hits]},
                }
                conflicts.append(
                    ConflictItem(
                        id=f"rule_warn:{crash_rule.get('id', 'keyword')}",
                        category="rule_conflict",
                        severity=str(crash_rule.get("severity", "warning")),
                        title=str(crash_rule.get("title", "已知兼容性提示")),
                        description=str(crash_rule.get("description", "")),
                        remediation=str(crash_rule.get("remediation", "")),
                        affected_mods=[m.id for m in hits],
                        details={"mod_names": [m.name for m in hits]},
                        auto_fix=fix_obj,
                        auto_fixes=[fix_obj],
                    )
                )

    # 2c. Hotkey collisions (with exact on-disk .cfg [Section] -> Key lookup)
    hotkey_map: dict[str, list[ModInfo]] = {}
    for mod in enabled_mods:
        for hk in mod.hotkeys:
            norm_hk = str(hk).strip().upper()
            if not norm_hk:
                continue
            # If this mod's .cfg on disk explicitly defines Hotkey/Shortcut keys and none still
            # use `norm_hk` (user already rebound to e.g. F10 or None), skip this default hotkey.
            _match, rebound_away = _locate_mod_hotkey_in_cfgs(mod, norm_hk, config_dir, resolved_rules)
            if rebound_away:
                continue
            hotkey_map.setdefault(norm_hk, []).append(mod)

    for hk, hk_mods in sorted(hotkey_map.items()):
        if len(hk_mods) >= 2:
            mod_names = [m.name for m in hk_mods]
            best_hit: Optional[tuple[int, ModInfo, str, str, str, str]] = None
            for cand_mod in hk_mods:
                m_hit, _ = _locate_mod_hotkey_in_cfgs(cand_mod, hk, config_dir, resolved_rules)
                if m_hit is not None:
                    rank, cname, csec, ckey, cval = m_hit
                    if best_hit is None or rank < best_hit[0]:
                        best_hit = (rank, cand_mod, cname, csec, ckey, cval)

            if best_hit is not None:
                _, cfg_mod, cfg_file, cfg_section, cfg_key, _cfg_val = best_hit
            else:
                cfg_mod = None
                cfg_file = ""
                cfg_section = ""
                cfg_key = ""

            has_configurable_hotkey = bool(cfg_mod is not None and cfg_file and cfg_section and cfg_key)

            if has_configurable_hotkey and cfg_mod is not None:
                fix_obj: Optional[dict[str, Any]] = {
                    "fix_id": f"open_cfg_hotkey:{hk}",
                    "kind": "open_cfg_hotkey",
                    "label": "修改快捷键",
                    "params": {
                        "mod_id": cfg_mod.id,
                        "mod_name": cfg_mod.name,
                        "file": cfg_file,
                        "cfg_file": cfg_file,
                        "cfg_section": cfg_section,
                        "cfg_key": cfg_key,
                        "hotkey": hk,
                    },
                }
                desc = (
                    f"已启用的功能扩展「{'、'.join(mod_names)}」均绑定了快捷键 `{hk}`，"
                    f"游戏中按键时会同时触发。可在 {cfg_file} 的 [{cfg_section}] -> {cfg_key} 修改为其他按键或设为 None。"
                )
                remed = (
                    f"点击「修改快捷键」将直接定位到 {cfg_file} 的 [{cfg_section}] -> {cfg_key}，"
                    "一键改为其他空闲按键或设为 None 禁用。"
                )
            else:
                fix_obj = None
                desc = f"「{'、'.join(mod_names)}」共用 {hk} 且未开放改键，如需避让请在「已装模组」停用其一。"
                remed = f"插件未提供 {hk} 改键配置，可在「已装模组」按需停用其一。"

            conflicts.append(
                ConflictItem(
                    id=f"hotkey:{hk}",
                    category="rule_conflict",
                    severity="warning",
                    title=f"快捷键冲突：{hk}",
                    description=desc,
                    remediation=remed,
                    affected_mods=[m.id for m in hk_mods],
                    details={
                        "hotkey": hk,
                        "mod_names": mod_names,
                        "cfg_file": cfg_file,
                        "cfg_section": cfg_section,
                        "cfg_key": cfg_key,
                    },
                    auto_fix=fix_obj,
                    auto_fixes=[fix_obj] if fix_obj is not None else [],
                )
            )

    # 2d. Missing prerequisite dependencies (rules.json optional `known_mods[*].requires`)
    known_mods_cfg = resolved_rules.get("known_mods")
    if isinstance(known_mods_cfg, dict):
        disk_active_dlls = _collect_active_plugin_dll_names(paths.game_dir)
        disabled_mods = [m for m in mods if not m.enabled]

        for mod in enabled_mods:
            rule_entry = known_mods_cfg.get(mod.rule_id or "") if mod.rule_id else None
            if not isinstance(rule_entry, dict) and mod.workshop_id:
                rule_entry = known_mods_cfg.get(str(mod.workshop_id))
            if not isinstance(rule_entry, dict):
                continue
            reqs = rule_entry.get("requires")
            if not isinstance(reqs, list) or not reqs:
                continue

            for req in reqs:
                if not isinstance(req, dict):
                    continue
                # Check multi-dimensional OR satisfaction across enabled mods
                if any(_mod_satisfies_prereq(other, req) for other in enabled_mods):
                    continue

                # Disk fallback: if all required contracts (or dll_names) already exist actively in BepInEx/plugins/
                req_contracts = {
                    Path(str(x)).name.lower() for x in (req.get("contracts") or []) if str(x).strip()
                }
                req_dlls = {
                    Path(str(x)).name.lower() for x in (req.get("dll_names") or []) if str(x).strip()
                }
                if req_contracts and req_contracts.issubset(disk_active_dlls):
                    continue
                if req_dlls and req_dlls.issubset(disk_active_dlls):
                    continue

                req_wid = str(req.get("workshop_id") or "").strip()
                req_rule_id = str(req.get("rule_id") or "").strip()
                dep_name = str(req.get("name") or req_rule_id or req_wid or "前置模组").strip()
                dep_key = req_wid or req_rule_id or dep_name

                # Check if prerequisite is already installed locally but currently disabled
                local_disabled = next(
                    (dm for dm in disabled_mods if _mod_satisfies_prereq(dm, req)),
                    None,
                )
                if local_disabled is not None:
                    fix_obj = {
                        "fix_id": f"enable_prereq:{local_disabled.id}",
                        "kind": "enable_mod",
                        "label": "启用前置模组",
                        "params": {
                            "mod_id": local_disabled.id,
                            "mod_name": local_disabled.name,
                            "enable_mod_ids": [local_disabled.id],
                        },
                    }
                    conflicts.append(
                        ConflictItem(
                            id=f"missing_prereq:{mod.id}:{dep_key}",
                            category="missing_prereq",
                            severity="warning",
                            title=f"前置模组未启用：{local_disabled.name}",
                            description=(
                                f"已启用的「{mod.name}」依赖前置模组「{local_disabled.name}」，"
                                "该前置已下载在本地但当前处于停用状态。"
                            ),
                            remediation=f"点击「启用前置模组」一键启用「{local_disabled.name}」，再应用变更即可生效。",
                            affected_mods=[mod.id, local_disabled.id],
                            details={
                                "mod_id": mod.id,
                                "prereq_mod_id": local_disabled.id,
                                "prereq_name": local_disabled.name,
                                "workshop_id": req_wid,
                            },
                            auto_fix=fix_obj,
                            auto_fixes=[fix_obj],
                        )
                    )
                elif req_wid.isdigit():
                    ws_url = f"https://steamcommunity.com/sharedfiles/filedetails/?id={req_wid}"
                    fix_obj = {
                        "fix_id": f"subscribe_prereq:{req_wid}",
                        "kind": "subscribe_workshop",
                        "label": "前往订阅前置",
                        "params": {
                            "workshop_id": req_wid,
                            "url": ws_url,
                            "name": dep_name,
                        },
                    }
                    conflicts.append(
                        ConflictItem(
                            id=f"missing_prereq:{mod.id}:{req_wid}",
                            category="missing_prereq",
                            severity="warning",
                            title=f"缺少前置模组：{dep_name}",
                            description=(
                                f"已启用的「{mod.name}」依赖前置模组「{dep_name}」（工坊 ID: {req_wid}），"
                                "当前本地尚未安装该前置。"
                            ),
                            remediation=f"点击「前往订阅前置」在 Steam 创意工坊订阅「{dep_name}」，下载完成后刷新并启用。",
                            affected_mods=[mod.id],
                            details={
                                "mod_id": mod.id,
                                "prereq_name": dep_name,
                                "workshop_id": req_wid,
                                "url": ws_url,
                            },
                            auto_fix=fix_obj,
                            auto_fixes=[fix_obj],
                        )
                    )
                else:
                    conflicts.append(
                        ConflictItem(
                            id=f"missing_prereq:{mod.id}:{dep_key}",
                            category="missing_prereq",
                            severity="warning",
                            title=f"缺少前置模组：{dep_name}",
                            description=(
                                f"已启用的「{mod.name}」依赖前置模组「{dep_name}」，当前未在已启用列表或插件目录中检测到。"
                            ),
                            remediation=f"请先安装并启用前置模组「{dep_name}」。",
                            affected_mods=[mod.id],
                            details={
                                "mod_id": mod.id,
                                "prereq_name": dep_name,
                                "workshop_id": req_wid,
                            },
                        )
                    )

    # ------------------------------------------------------------------
    # Dimension 3: 底座与共享契约安全 (interop_stale, BepInEx baseline, multi-loader, legacy dup, stray DLLs)
    # ------------------------------------------------------------------
    status = get_game_status(paths)
    enabled_code_mods = [
        m for m in enabled_mods if m.mod_type in CODE_MOD_TYPES
    ]

    # 3a. Conflicting third-party framework loaders co-existing with winhttp.dll
    if paths.game_dir is not None and paths.game_dir.is_dir():
        try:
            root_files_by_low = {
                p.name.lower(): p.name for p in paths.game_dir.iterdir() if p.is_file()
            }
        except OSError:
            root_files_by_low = {}

        if "winhttp.dll" in root_files_by_low:
            conflicting_loaders = [
                root_files_by_low[k]
                for k in ("userenv.dll", "modprobe.dll", "wastart.exe")
                if k in root_files_by_low
            ]
            if conflicting_loaders:
                conflicts.append(
                    ConflictItem(
                        id="baseline:multi_loader_conflict",
                        category="baseline_security",
                        severity="warning",
                        title=f"检测到多重框架加载入口共存（{'、'.join(conflicting_loaders)}）",
                        description=(
                            f"游戏根目录同时存在标准入口 `winhttp.dll` 与第三方加载器文件（{', '.join(conflicting_loaders)}）。"
                            "多个引导入口共存可能导致运行底座 (BepInEx) 被重复加载或引发启动异常。"
                        ),
                        remediation=(
                            "建议仅保留单一标准入口 `winhttp.dll`，将多余的 "
                            f"{' / '.join(f'`{x}`' for x in conflicting_loaders)} 移出游戏根目录。"
                        ),
                        affected_mods=[],
                        details={"winhttp": True, "conflicting_loaders": conflicting_loaders},
                    )
                )

    # 3b. Legacy duplicate plugin AIRealityBridge.dll when YanLing / 3837637669 is present
    yanling_mods = [
        m
        for m in active_or_deployed
        if m.workshop_id == "3837637669"
        or m.id in ("3837637669", "workshop:3837637669")
        or m.rule_id == "3837637669"
        or "yanling" in {p.lower() for p in m.plugin_dirs}
        or any(Path(d).name.lower().startswith("yanling.dll") for d in m.dll_files)
        or "言灵" in m.name
        or "yanling" in m.name.lower()
    ]
    yanling_disk_present = False
    legacy_bridge_files: list[Path] = []
    if paths.game_dir is not None:
        plugins_root_check = paths.game_dir / "BepInEx" / "plugins"
        if plugins_root_check.is_dir():
            try:
                for sub_f in plugins_root_check.rglob("*"):
                    if not sub_f.is_file():
                        continue
                    low_fn = sub_f.name.lower()
                    if low_fn == "yanling.dll":
                        yanling_disk_present = True
                    elif low_fn == "airealitybridge.dll":
                        legacy_bridge_files.append(sub_f)
            except OSError:
                pass

    legacy_bridge_mods = [
        m
        for m in enabled_mods
        if any(Path(d).name.lower() == "airealitybridge.dll" for d in m.dll_files)
    ]

    if (yanling_mods or yanling_disk_present) and (legacy_bridge_files or legacy_bridge_mods):
        affected_ids = list(
            dict.fromkeys([*(m.id for m in yanling_mods), *(m.id for m in legacy_bridge_mods)])
        )
        legacy_fix = (
            {
                "fix_id": f"disable_legacy:{legacy_bridge_mods[0].id}",
                "kind": "disable_mod",
                "label": "停用旧版 AIRealityBridge",
                "params": {"disable_mod_ids": [m.id for m in legacy_bridge_mods]},
            }
            if legacy_bridge_mods
            else None
        )
        conflicts.append(
            ConflictItem(
                id="legacy_dup:airealitybridge",
                category="rule_conflict",
                severity="warning",
                title="检测到旧版残留插件 AIRealityBridge.dll（与言灵重复）",
                description=(
                    "检测到《言灵 (YanLing)》与早期旧版插件 `AIRealityBridge.dll` 同时存在。"
                    "两者属于同一扩展的新旧代际，同时加载会导致对话触发与事件钩子重复执行。"
                ),
                remediation="请移除或停用 `BepInEx/plugins/` 下的旧版 `AIRealityBridge.dll`，仅保留新版 `YanLing`。",
                affected_mods=affected_ids,
                details={
                    "legacy_files": [str(p) for p in legacy_bridge_files],
                    "yanling_mods": [m.id for m in yanling_mods],
                },
                auto_fix=legacy_fix,
                auto_fixes=[legacy_fix] if legacy_fix else [],
            )
        )

    # 3c. BepInEx 6 startup console black-box warning (existing BepInEx.cfg with [Logging.Console] Enabled = true)
    if status.get("bepinex_installed") and config_dir is not None:
        bep_cfg_path = _find_cfg_ci(config_dir, "BepInEx.cfg")
        if bep_cfg_path is not None:
            console_val = _read_bepinex_cfg_value(bep_cfg_path, "Logging.Console", "Enabled")
            if console_val is not None and console_val.strip().lower() in ("true", "1", "yes"):
                console_fix = {
                    "fix_id": "disable_bepinex_console",
                    "kind": "set_cfg_value",
                    "label": "禁用启动黑框",
                    "params": {
                        "file": bep_cfg_path.name,
                        "section": "Logging.Console",
                        "key": "Enabled",
                        "value": "false",
                    },
                }
                conflicts.append(
                    ConflictItem(
                        id="baseline:bepinex_console_enabled",
                        category="baseline_security",
                        severity="warning",
                        title="已开启 BepInEx 启动控制台黑框",
                        description=(
                            "检测到 BepInEx.cfg 中 [Logging.Console] Enabled = true，启动游戏时会弹出黑色控制台日志窗口。"
                            "点击一键禁用启动黑框（下次启动游戏生效，不会退出当前游戏；日志仍会完整写入 BepInEx/LogOutput.log）。"
                        ),
                        remediation="点击「禁用启动黑框」将 BepInEx.cfg 中 [Logging.Console] Enabled 设为 false（下次启动游戏生效，不会退出当前游戏）。",
                        affected_mods=[],
                        details={
                            "cfg_path": str(bep_cfg_path),
                            "file": bep_cfg_path.name,
                            "section": "Logging.Console",
                            "key": "Enabled",
                            "value": console_val,
                        },
                        auto_fix=console_fix,
                        auto_fixes=[console_fix],
                    )
                )

    if status.get("interop_stale"):
        fix_obj = {
            "fix_id": "fix_clean_interop",
            "kind": "clean_interop",
            "label": "清理过期缓存",
            "params": {},
        }
        conflicts.append(
            ConflictItem(
                id="baseline:interop_stale",
                category="baseline_security",
                severity="error",
                title="运行缓存已过期（检测到游戏本体已更新）",
                description=(
                    "检测到游戏程序集指纹发生变化，旧版互操作缓存可能导致启动白屏或闪退。"
                ),
                remediation="点击「清理过期缓存」或「应用变更」，下次启动游戏时将自动重建最新缓存。",
                affected_mods=[],
                details={"game_assembly_hash": status.get("game_assembly_hash")},
                auto_fix=fix_obj,
                auto_fixes=[fix_obj],
            )
        )

    if enabled_code_mods and not status.get("bepinex_installed"):
        fix_obj = {
            "fix_id": "fix_install_baseline",
            "kind": "deploy_baseline",
            "label": "安装环境并应用",
            "params": {"install_bepinex_if_missing": True},
        }
        conflicts.append(
            ConflictItem(
                id="baseline:bepinex_missing",
                category="baseline_security",
                severity="warning",
                title="已启用功能扩展，但尚未安装运行底座",
                description=(
                    f"当前共有 {len(enabled_code_mods)} 个功能扩展待生效，游戏目录尚未部署运行底座。"
                ),
                remediation="点击顶部「应用变更」或「安装环境并应用」即可自动完成底座部署。",
                affected_mods=[m.id for m in enabled_code_mods],
                auto_fix=fix_obj,
                auto_fixes=[fix_obj],
            )
        )
    elif enabled_code_mods and status.get("bepinex_installed") and not status.get("doorstop_enabled"):
        fix_obj = {
            "fix_id": "fix_enable_doorstop",
            "kind": "deploy_baseline",
            "label": "恢复扩展加载",
            "params": {"install_bepinex_if_missing": True},
        }
        conflicts.append(
            ConflictItem(
                id="baseline:doorstop_disabled",
                category="baseline_security",
                severity="warning",
                title="当前处于原版模式（功能扩展未加载）",
                description="先前执行过还原原版操作，当前启动游戏不会加载任何功能扩展。",
                remediation="点击「恢复扩展加载」或顶部「应用变更」即可重新启用功能扩展。",
                affected_mods=[m.id for m in enabled_code_mods],
                auto_fix=fix_obj,
                auto_fixes=[fix_obj],
            )
        )

    # Check for stray non-contract DLLs in BepInEx/plugins/ root
    if paths.game_dir is not None:
        plugins_root = paths.game_dir / "BepInEx" / "plugins"
        if plugins_root.is_dir():
            try:
                for entry in sorted(plugins_root.iterdir(), key=lambda p: p.name.lower()):
                    if not entry.is_file() or not entry.name.lower().endswith(".dll"):
                        continue
                    if is_shared_contract(entry.name, resolved_rules):
                        continue
                    fix_obj = {
                        "fix_id": f"quarantine_dll:{entry.name.lower()}",
                        "kind": "quarantine_stray_dll",
                        "label": "归入独立子目录",
                        "params": {
                            "filename": entry.name,
                            "target_subdir": entry.stem,
                        },
                    }
                    conflicts.append(
                        ConflictItem(
                            id=f"stray_dll:{entry.name.lower()}",
                            category="baseline_security",
                            severity="warning",
                            title=f"插件根目录存在散落文件：{entry.name}",
                            description=(
                                f"`{entry.name}` 直接放置在插件根目录且不属于共享契约白名单，"
                                "容易引发动态库加载污染。"
                            ),
                            remediation=f"点击「归入独立子目录」自动将其规整至 `BepInEx/plugins/{entry.stem}/`。",
                            affected_mods=[f"installed:{entry.stem}"],
                            details={"file": str(entry), "filename": entry.name},
                            auto_fix=fix_obj,
                            auto_fixes=[fix_obj],
                        )
                    )
            except OSError:
                pass

    # ------------------------------------------------------------------
    # Dimension 4: 本地端口与 AI 配置诊断
    # ------------------------------------------------------------------
    loaded_settings = _load_settings_if_needed(paths, settings_data)
    settings_url = _extract_settings_url(loaded_settings)

    if isinstance(settings_url, str) and settings_url != settings_url.strip():
        fix_obj = {
            "fix_id": "fix_ai_url_whitespace",
            "kind": "sync_ai_gateway",
            "label": "修复地址空格",
            "params": {"trimmed_url": settings_url.strip()},
        }
        conflicts.append(
            ConflictItem(
                id="ai_url_whitespace",
                category="port_ai_config",
                severity="error",
                title="AI 接口地址包含多余的首尾空格",
                description=(
                    f"检测到游戏 settings.json 中的接口地址为 `{settings_url}`（含首尾空格），"
                    "会导致游戏对话请求连接失败。"
                ),
                remediation="点击「修复地址空格」一键清除多余空白字符。",
                affected_mods=[],
                details={"raw_url": settings_url, "trimmed_url": settings_url.strip()},
                auto_fix=fix_obj,
                auto_fixes=[fix_obj],
            )
        )

    port_consumers: dict[int, list[tuple[str, str]]] = {}
    for mod in enabled_mods:
        for port in mod.ports:
            try:
                p_int = int(port)
            except (TypeError, ValueError):
                continue
            port_consumers.setdefault(p_int, []).append((mod.id, mod.name))

    if isinstance(settings_url, str) and settings_url.strip():
        try:
            parsed = urlparse(settings_url.strip())
            if parsed.hostname in ("127.0.0.1", "localhost") and parsed.port:
                port_consumers.setdefault(parsed.port, []).append(
                    ("ai_gateway", f"本地 AI 网关 ({parsed.hostname}:{parsed.port})")
                )
        except ValueError:
            pass

    for port, consumers in sorted(port_consumers.items()):
        if len(consumers) >= 2:
            names = [c[1] for c in consumers]
            ids = [c[0] for c in consumers if c[0] != "ai_gateway"]
            has_gateway = any(c[0] == "ai_gateway" for c in consumers)
            fix_obj = (
                {
                    "fix_id": f"fix_gateway_port_collision:{port}",
                    "kind": "sync_ai_gateway",
                    "label": "恢复默认网关端口 (18765)",
                    "params": {"trimmed_url": "http://127.0.0.1:18765/v1"},
                }
                if has_gateway and port != 18765
                else (
                    {
                        "fix_id": f"disable_port_mod:{ids[-1]}",
                        "kind": "disable_mod",
                        "label": f"停用 {consumers[-1][1]}",
                        "params": {"disable_mod_ids": [ids[-1]]},
                    }
                    if ids
                    else None
                )
            )
            conflicts.append(
                ConflictItem(
                    id=f"port:{port}",
                    category="port_ai_config",
                    severity="error",
                    title=f"本地端口占用冲突：{port}",
                    description=(
                        f"以下服务或扩展均配置了同一本地端口 `{port}`：{'、'.join(names)}，"
                        "同时运行将导致端口绑定失败或请求错乱。"
                    ),
                    remediation="请将其中一方调整至空闲端口（避开 18765 / 8848 / 8892 / 8893）。",
                    affected_mods=ids,
                    details={"port": port, "consumers": names},
                    auto_fix=fix_obj,
                    auto_fixes=[fix_obj] if fix_obj else [],
                )
            )

    reserved_ranges = resolved_rules.get("reserved_port_ranges", [])
    for port, consumers in sorted(port_consumers.items()):
        if len(consumers) >= 2:
            continue
        for rrange in reserved_ranges:
            start = int(rrange.get("start", 0))
            end = int(rrange.get("end", 0))
            if start <= port <= end:
                cid, cname = consumers[0]
                if "agent" not in cname.lower() and "memory" not in cname.lower():
                    conflicts.append(
                        ConflictItem(
                            id=f"port_range:{port}",
                            category="port_ai_config",
                            severity="info",
                            title=f"端口 {port} 位于常用本地服务段 ({start}-{end})",
                            description=f"{cname} 使用了端口 {port}，位于 {rrange.get('label', '常用端口段')} 内。",
                            remediation="若同时运行外部本地记忆服务，请留意端口自动顺延情况。",
                            affected_mods=[cid] if cid != "ai_gateway" else [],
                            details={"port": port, "range": [start, end]},
                        )
                    )

    severity_rank = {"error": 0, "warning": 1, "info": 2}
    conflicts.sort(key=lambda c: (severity_rank.get(c.severity, 9), c.category, c.id))
    return conflicts
