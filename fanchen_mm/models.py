"""Data models for 凡尘模组盒子 (FanChenModManager) v1.4.0."""

from __future__ import annotations

from dataclasses import asdict, dataclass, field
from typing import Any, Optional


@dataclass
class ModInfo:
    """Represents a discovered mod from Steam Workshop, local storage, or BepInEx/plugins."""

    id: str
    name: str
    source: str  # "workshop" | "local" | "installed"
    workshop_id: Optional[str] = None
    mod_type: str = "unknown"  # "native_ugc" | "bepinex_mirror" | "bepinex_zip" | "bepinex_direct" | "bepinex_payload" | "melonloader_mod" | "manual_archive" | "media_resource_pack" | "external_tool" | "unknown"
    version: str = ""
    size_bytes: int = 0
    file_count: int = 0
    source_path: str = ""
    enabled: bool = False
    deployed: bool = False
    component: Optional[str] = None
    ugc_targets: list[str] = field(default_factory=list)
    plugin_dirs: list[str] = field(default_factory=list)
    contracts: list[str] = field(default_factory=list)
    ports: list[int] = field(default_factory=list)
    hotkeys: list[str] = field(default_factory=list)
    has_bundled_bepinex: bool = False
    summary: str = ""

    # v1.0 rich UI & asset metadata (100% backward compatible defaults)
    category_label: str = "功能扩展"  # "功能扩展" | "角色外观" | "配表修改" | "过场影像" | "资源替换" | "辅助工具"
    dirty: bool = False
    priority: int = 0
    author: str = ""
    cover_url: Optional[str] = None
    has_readme: bool = False
    cfg_files: list[str] = field(default_factory=list)
    npc_items: list[dict[str, Any]] = field(default_factory=list)
    companion_actions: list[dict[str, Any]] = field(default_factory=list)

    # v1.3.0 native UGC registry & 4-subtype metadata
    native_mod_id: str = ""
    ugc_subtypes: list[str] = field(default_factory=list)
    affects_save: bool = False

    # v1.4.0 honest deployability & manual-archive metadata
    deployable: bool = True
    archive_password_hint: str = ""

    # Internal/extended metadata useful for conflict detection, M2 bridge & deployment
    bepinex_guid: Optional[str] = None
    requires_full_deploy: bool = False
    rule_id: Optional[str] = None
    zip_path: Optional[str] = None
    zip_root_prefix: Optional[str] = None
    mirror_root: Optional[str] = None
    dll_files: list[str] = field(default_factory=list)
    is_disabled_on_disk: bool = False
    is_ugc_disabled_on_disk: bool = False

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class ConflictItem:
    """Represents a single conflict, overlap, or diagnostic finding with optional 1-click auto_fix."""

    id: str
    category: str  # "ugc_overlap" | "rule_conflict" | "baseline_security" | "port_ai_config"
    severity: str  # "error" | "warning" | "info"
    title: str
    description: str
    remediation: str = ""
    affected_mods: list[str] = field(default_factory=list)
    details: dict[str, Any] = field(default_factory=dict)
    auto_fix: Optional[dict[str, Any]] = None
    auto_fixes: list[dict[str, Any]] = field(default_factory=list)
    auto_fix_options: list[dict[str, Any]] = field(default_factory=list)

    def __post_init__(self) -> None:
        if self.auto_fixes and not self.auto_fix_options:
            self.auto_fix_options = list(self.auto_fixes)
        elif self.auto_fix_options and not self.auto_fixes:
            self.auto_fixes = list(self.auto_fix_options)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class ProfileInfo:
    """Represents a saved mod selection profile."""

    name: str
    enabled_ids: list[str] = field(default_factory=list)
    description: str = ""
    builtin: bool = False
    created_at: str = ""
    updated_at: str = ""

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class DeployResult:
    """Result summary of a mod deployment run."""

    success: bool
    message: str
    game_running: bool = False
    pending_written: bool = False
    bepinex_installed: bool = False
    interop_cleaned: bool = False
    deployed_mods: list[str] = field(default_factory=list)
    disabled_mods: list[str] = field(default_factory=list)
    preserved_configs: list[str] = field(default_factory=list)
    protected_contracts: list[str] = field(default_factory=list)
    stripped_bepinex_files: int = 0
    ugc_override_slots: int = 0
    ingame_bridge_deployed: bool = False
    warnings: list[str] = field(default_factory=list)
    errors: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)
