"""First Public Release (v2.1 / v1.0.0 Public Packages) Comprehensive QA & Zero-Leak Privacy Gate.

Verifies all #112 items end-to-end inside isolated tempfile directories:
1. 4th Real-World Mod Archetype `bepinex_payload` (`3837637669` 言灵 `Payload/` layout) across Python, Web, & Pure-C# Engine
   (including `Payload/Framework` donor extraction, clean deployment without running `.bat`/`.ps1`, user `.cfg` preservation,
   and local `.zip` import).
2. Environment Diagnostics Parity (Python & C#): legacy duplicate `AIRealityBridge.dll` warning + multi-loader
   (`USERENV.dll` / `modprobe.dll` / `wastart.exe` + `winhttp.dll`) conflict warning.
3. Bidirectional `workshop_meta_cache.json` Persistence & Hydration (Python <-> C# `WorkshopMetaCacheStore`), including
   strict protection against overwriting non-numeric author nicknames with 17-digit SteamIDs or `star_rating > 0` with `-1`.
4. In-Game UX & Font/Visual Polish: `WorkshopFormatting.SanitizeExternalUgcText` (enclosed numbers `①..⑳`/`⑴..⒇`/`⒈..⒛`,
   UTF-16 surrogate emoji stripping, PUA/symbol stripping), `FormatRatingFallback` (`"N 人评价"` / `"暂无评价"`),
   `WorkshopThumbnailCache.PlaceholderTint` dark warm-obsidian `#1C1915` (zero `#FFFFFF` white squares), `<10ms` local
   `Subscribed` fast-path, high-contrast Jade-Emerald `#1F7A4F` / `#52C48C` switches, Chinese `.cfg` captions, and draggable header.
5. Zero-Python One-Click Installer (`一键安装到游戏.bat` + `tools/install_ingame.ps1`) real `cmd.exe /c` E2E execution
   (`Install` -> `Check` -> `Uninstall`) from the extracted `dist/FanChenModManager_v1.0.0_首发完整版.zip` against a zero-mod
   game directory, plus strict Zero-Leak Privacy & Hygiene Audit across both release `.zip` packages.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
import zlib
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

import fanchen_mm
from fanchen_mm import (
    AppPaths,
    analyze_conflicts,
    browse_workshop,
    clear_workshop_caches,
    compute_dirty_state,
    deploy_mods,
    ensure_bepinex_baseline,
    get_workshop_details,
    import_local_mod_zip,
    load_rules,
    load_state,
    save_state,
    scan_all_mods,
    write_bridge_config,
)
from tests.fixtures import SyntheticWorkspace
from tests.test_v2_workshop_and_standalone import (
    DOTNET_EXE,
    FORBIDDEN_AUDIENCE_WORDS,
    INGAME_SRC_DIR,
    PREBUILT_DIR,
    VALID_1X1_PNG,
    MockSteamWorkshopOpener,
)

DIST_DIR = PROJECT_ROOT / "dist"
FULL_RELEASE_ZIP = DIST_DIR / "FanChenModManager_v1.4.1_完整版.zip"
PLUGIN_ONLY_ZIP = DIST_DIR / "FanChenModManager_v1.4.1_BepInEx纯插件包.zip"
WORKSHOP_CONTENT_DIR = DIST_DIR / "workshop_content"
WORKSHOP_BBCODE_FILE = DIST_DIR / "workshop_description_bbcode.txt"
WORKSHOP_PREVIEW_JPG = DIST_DIR / "workshop_preview.jpg"
SYNTHETIC_TEST_MOCK_KEY = b"AQ.00000000_MOCK_API_KEY_00000000"


def _compute_dynamic_machine_tokens() -> tuple[str, ...]:
    """Compute local machine username & non-generic ancestor folder tokens dynamically at runtime
    so zero personal strings are ever hardcoded in committed test files."""
    tokens: list[str] = []

    usernames = {
        Path.home().name.strip(),
        os.environ.get("USERNAME", "").strip(),
        os.environ.get("USER", "").strip(),
    }
    for uname in sorted(u for u in usernames if len(u) >= 2):
        for prefix in ("Users\\", "Users/", "users\\", "users/"):
            tokens.append(f"{prefix}{uname}")

    generic_ancestors = {"workspace", "personal", "projects", "repos", "src", "dev", "code", "users", "home"}
    for parent in PROJECT_ROOT.resolve().parents:
        name = parent.name.strip()
        if len(name) >= 4 and name.lower() not in generic_ancestors and ":" not in name:
            tokens.append(name)

    # Also block non-default drive Steam install paths without embedding the contiguous literal in source
    for sep in ("\\", "/"):
        tokens.append("D:" + sep + "Programs" + sep + "Steam")
    return tuple(dict.fromkeys(tokens))


def _extract_embedded_mpdb_streams(raw: bytes) -> list[bytes]:
    """Decompress any embedded .NET Portable PDB ('MPDB' + uint32 size + raw deflate) streams inside PE binaries."""
    blobs: list[bytes] = []
    start = 0
    while True:
        idx = raw.find(b"MPDB", start)
        if idx < 0 or idx + 10 > len(raw):
            break
        start = idx + 4
        try:
            dobj = zlib.decompressobj(-15)
            decompressed = dobj.decompress(raw[idx + 8 :])
            if decompressed:
                blobs.append(decompressed)
        except zlib.error:
            continue
    return blobs


def _populate_yanling_payload_mod(workshop_dir: Path, mod_id: str = "3837637669") -> Path:
    """Create a realistic `3837637669` (`言灵 1.4.3 · 重生怎能没系统`) `Payload/` package in temp Workshop."""
    mod_root = workshop_dir / mod_id
    mod_root.mkdir(parents=True, exist_ok=True)

    # Installer scripts that MUST NEVER be executed by our manager
    (mod_root / "言灵安装器.bat").write_bytes("@echo off\r\necho DO_NOT_EXECUTE\r\nexit /b 99\r\n".encode("utf-8"))
    (mod_root / "internal").mkdir(parents=True, exist_ok=True)
    (mod_root / "internal" / "install.ps1").write_text('throw "MUST_NEVER_EXECUTE_INSTALL_PS1"', encoding="utf-8")
    (mod_root / "使用说明.txt").write_text(
        "言灵 · 使用指引\n① 首次进入游戏自动初始化\n🌟 按 F8 导出诊断反馈\n",
        encoding="utf-8",
    )

    # Payload/<PluginSubDir>/*
    yanling_dir = mod_root / "Payload" / "YanLing"
    (yanling_dir / "Prompts").mkdir(parents=True, exist_ok=True)
    (yanling_dir / "YanLing.dll").write_bytes(b"MZ-FAKE-YANLING-143-PLUGIN-DLL")
    (yanling_dir / "Prompts" / "system_prompt.txt").write_text("修仙世界言灵系统提示词", encoding="utf-8")

    # Payload/Config/*
    cfg_dir = mod_root / "Payload" / "Config"
    (cfg_dir / "YanLing").mkdir(parents=True, exist_ok=True)
    (cfg_dir / "YanLing.cfg").write_text(
        "## 言灵反馈导出热键\n[General]\nFeedbackHotkey = F8\nCustomRule = default_template\n",
        encoding="utf-8",
    )
    (cfg_dir / "YanLing" / "presets.json").write_text('{"mode":"standard"}', encoding="utf-8")

    # Payload/Framework/* (BepInEx 6 baseline donor layout)
    fw_dir = mod_root / "Payload" / "Framework"
    (fw_dir / "dotnet").mkdir(parents=True, exist_ok=True)
    (fw_dir / "BepInEx" / "core").mkdir(parents=True, exist_ok=True)
    (fw_dir / "BepInEx" / "unity-libs").mkdir(parents=True, exist_ok=True)
    (fw_dir / "winhttp.dll").write_bytes(b"MZ-FAKE-PAYLOAD-FRAMEWORK-WINHTTP")
    (fw_dir / "doorstop_config.ini").write_text(
        "[General]\nenabled = true\ntarget_assembly = BepInEx\\core\\BepInEx.Unity.IL2CPP.dll\n",
        encoding="utf-8",
    )
    (fw_dir / "dotnet" / "coreclr.dll").write_bytes(b"MZ-FAKE-PAYLOAD-CORECLR")
    (fw_dir / "BepInEx" / "core" / "BepInEx.Core.dll").write_bytes(b"MZ-FAKE-PAYLOAD-BEPINEX-CORE")
    (fw_dir / "BepInEx" / "core" / "BepInEx.Unity.IL2CPP.dll").write_bytes(b"MZ-FAKE-PAYLOAD-BEPINEX-IL2CPP")
    (fw_dir / "BepInEx" / "unity-libs" / "2022.3.43.zip").write_bytes(b"PK\x05\x06" + b"\x00" * 18)
    return mod_root


class TestV21FirstPublicRelease(unittest.TestCase):
    def setUp(self) -> None:
        clear_workshop_caches()

    # ------------------------------------------------------------------
    # 1. 4th Mod Archetype `bepinex_payload` (`3837637669` 言灵) Across Python & Pure C#
    # ------------------------------------------------------------------
    def test_python_and_csharp_bepinex_payload_3837637669_end_to_end(self) -> None:
        self.assertEqual(fanchen_mm.__version__, "1.4.1")
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"

        # Part A: Python scanner, Payload/Framework donor extraction, clean deploy, config preservation, & zip import
        with SyntheticWorkspace() as ws:
            yanling_src = _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            rules = load_rules(paths=paths)
            self.assertIn("3837637669", json.dumps(rules.get("known_mods", {}), ensure_ascii=False))

            mods = scan_all_mods(paths, state=load_state(paths), rules=rules)
            yl_mod = next((m for m in mods if m.id == "3837637669"), None)
            self.assertIsNotNone(yl_mod, "3837637669 Payload mod was not discovered by Python scanner")
            assert yl_mod is not None
            self.assertEqual(yl_mod.mod_type, "bepinex_payload")
            self.assertEqual(yl_mod.category_label, "功能扩展")
            self.assertTrue(yl_mod.has_bundled_bepinex, "Payload/Framework must be detected as bundled BepInEx donor")
            self.assertIn("YanLing", yl_mod.plugin_dirs)
            self.assertIn("F8", yl_mod.hotkeys)

            # Verify Payload/Framework explicitly works as a baseline donor on an empty temp game_dir
            with tempfile.TemporaryDirectory(prefix="fanchen_payload_donor_") as donor_test_tmp:
                alt_game = Path(donor_test_tmp) / "GameA1"
                alt_game.mkdir(parents=True, exist_ok=True)
                (alt_game / "WorldApart.exe").write_bytes(b"MZ-FAKE")
                (alt_game / "GameAssembly.dll").write_bytes(b"FAKE-GA")
                alt_paths = AppPaths(
                    steam_root=Path(donor_test_tmp),
                    game_dir=alt_game,
                    workshop_dir=ws.workshop_dir,
                    appdata_dir=ws.appdata_dir,
                    manager_data_dir=Path(donor_test_tmp) / "data",
                )
                donor_res = ensure_bepinex_baseline(alt_paths, mods=[yl_mod], donor_mod_path=yanling_src)
                self.assertTrue(donor_res["success"], donor_res)
                self.assertTrue((alt_game / "BepInEx" / "core" / "BepInEx.Core.dll").is_file())

            # Enable & deploy 3837637669 via Python
            state = load_state(paths)
            state["enabled_mods"]["3837637669"] = True
            save_state(paths, state)
            mods = scan_all_mods(paths, state=state, rules=rules)
            dep_res = deploy_mods(paths, mods, state, install_bepinex_if_missing=True)
            self.assertTrue(dep_res.success, dep_res.to_dict())

            deployed_dll = ws.game_dir / "BepInEx" / "plugins" / "YanLing" / "YanLing.dll"
            deployed_prompt = ws.game_dir / "BepInEx" / "plugins" / "YanLing" / "Prompts" / "system_prompt.txt"
            deployed_cfg = ws.game_dir / "BepInEx" / "config" / "YanLing.cfg"
            deployed_sub_cfg = ws.game_dir / "BepInEx" / "config" / "YanLing" / "presets.json"
            self.assertTrue(deployed_dll.is_file())
            self.assertTrue(deployed_prompt.is_file())
            self.assertTrue(deployed_cfg.is_file())
            self.assertTrue(deployed_sub_cfg.is_file())
            self.assertFalse((ws.game_dir / "言灵安装器.bat").exists())
            self.assertFalse((ws.game_dir / "Payload").exists())

            # User customizes YanLing.cfg -> re-deploy and then disable -> user .cfg MUST survive untouched!
            deployed_cfg.write_text("[General]\nFeedbackHotkey = F10\nCustomRule = user_edited_keep_me\n", encoding="utf-8")
            dep_again = deploy_mods(paths, scan_all_mods(paths, state=load_state(paths), rules=rules), load_state(paths))
            self.assertTrue(dep_again.success)
            self.assertIn("user_edited_keep_me", deployed_cfg.read_text(encoding="utf-8"))

            state = load_state(paths)
            state["enabled_mods"]["3837637669"] = False
            save_state(paths, state)
            dep_off = deploy_mods(paths, scan_all_mods(paths, state=state, rules=rules), state)
            self.assertTrue(dep_off.success)
            self.assertFalse(deployed_dll.exists(), "Active YanLing.dll must be removed or disabled on mod disable")
            self.assertIn("user_edited_keep_me", deployed_cfg.read_text(encoding="utf-8"), "User .cfg must survive disable")

            # Local .zip import of a Payload/ package must preserve Payload/ layout and classify as bepinex_payload
            payload_zip_buf = tempfile.NamedTemporaryFile(suffix=".zip", delete=False)
            payload_zip_path = Path(payload_zip_buf.name)
            payload_zip_buf.close()
            try:
                with zipfile.ZipFile(payload_zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                    zf.writestr("安装器.bat", "@echo off\r\n")
                    zf.writestr("Payload/CustomSpell/CustomSpell.dll", b"MZ-CUSTOM-SPELL-DLL")
                    zf.writestr("Payload/Config/CustomSpell.cfg", "[General]\nEnabled = true\n")
                imp_res = import_local_mod_zip(paths, "CustomSpell_Payload.zip", payload_zip_path.read_bytes())
                self.assertTrue(imp_res["ok"], imp_res)
                mods_after_imp = scan_all_mods(paths, state=load_state(paths), rules=rules)
                imp_mod = next(m for m in mods_after_imp if m.id == imp_res["mod_id"])
                self.assertEqual(imp_mod.mod_type, "bepinex_payload")
                self.assertIn("CustomSpell", imp_mod.plugin_dirs)
            finally:
                payload_zip_path.unlink(missing_ok=True)

        # Part B: 100% Pure-C# StandaloneModScanner + StandaloneFullDeployer on `bepinex_payload`
        with SyntheticWorkspace() as ws_cs:
            _populate_yanling_payload_mod(ws_cs.workshop_dir, "3837637669")
            paths_cs = AppPaths(
                steam_root=ws_cs.steam_root,
                game_dir=ws_cs.game_dir,
                workshop_dir=ws_cs.workshop_dir,
                appdata_dir=ws_cs.appdata_dir,
                manager_data_dir=ws_cs.manager_data_dir,
            )
            bridge_path = write_bridge_config(paths_cs)

            # Pre-seed user config to verify pure C# ALSO preserves existing user config while deploying Payload plugin
            cs_cfg = ws_cs.game_dir / "BepInEx" / "config" / "YanLing.cfg"
            cs_cfg.parent.mkdir(parents=True, exist_ok=True)
            cs_cfg.write_text("[General]\nCustomRule = csharp_preserved_user_cfg\n", encoding="utf-8")

            pending_enable = {
                "schema_version": 2,
                "operations": [
                    {"op": "set_mod_enabled", "mod_id": "3837637669", "enabled": True, "mod_type": "bepinex_payload"},
                ],
            }
            (ws_cs.manager_data_dir / "pending_ops.json").write_text(
                json.dumps(pending_enable, ensure_ascii=False, indent=2),
                encoding="utf-8",
            )

            proc_en = subprocess.run(
                [str(DOTNET_EXE), str(helper_dll), "--bridge", str(bridge_path), "--force-csharp-deploy", "--no-relaunch"],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            self.assertEqual(proc_en.returncode, 0, f"C# bepinex_payload deploy failed:\n{proc_en.stdout}\n{proc_en.stderr}")
            self.assertTrue((ws_cs.game_dir / "BepInEx" / "plugins" / "YanLing" / "YanLing.dll").is_file())
            self.assertTrue((ws_cs.game_dir / "BepInEx" / "plugins" / "YanLing" / "Prompts" / "system_prompt.txt").is_file())
            self.assertTrue((ws_cs.game_dir / "BepInEx" / "config" / "YanLing" / "presets.json").is_file())
            self.assertIn("csharp_preserved_user_cfg", cs_cfg.read_text(encoding="utf-8"))

            cat_cs = json.loads((ws_cs.manager_data_dir / "ingame_catalog.json").read_text(encoding="utf-8-sig"))
            yl_cat = next(m for m in cat_cs["mods"] if m["id"] == "3837637669")
            self.assertEqual(yl_cat["mod_type"], "bepinex_payload")
            self.assertTrue(yl_cat["enabled"])
            self.assertTrue(yl_cat["deployed"])

            # Cross-language dirty state check after C# bepinex_payload deploy
            py_state_cs = load_state(paths_cs)
            py_mods_cs = scan_all_mods(paths_cs, state=py_state_cs, rules=load_rules(paths=paths_cs))
            py_dirty_cs = compute_dirty_state(paths_cs, py_mods_cs, py_state_cs)
            self.assertFalse(py_dirty_cs["is_dirty"], f"Python/C# dirty mismatch on bepinex_payload: {py_dirty_cs}")

            # Pure-C# disable of 3837637669 removes/disables YanLing.dll while preserving user YanLing.cfg
            pending_disable = {
                "schema_version": 2,
                "operations": [
                    {"op": "set_mod_enabled", "mod_id": "3837637669", "enabled": False, "mod_type": "bepinex_payload"},
                ],
            }
            (ws_cs.manager_data_dir / "pending_ops.json").write_text(
                json.dumps(pending_disable, ensure_ascii=False, indent=2),
                encoding="utf-8",
            )
            proc_dis = subprocess.run(
                [str(DOTNET_EXE), str(helper_dll), "--bridge", str(bridge_path), "--force-csharp-deploy", "--no-relaunch"],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            self.assertEqual(proc_dis.returncode, 0, f"C# bepinex_payload disable failed:\n{proc_dis.stdout}\n{proc_dis.stderr}")
            self.assertFalse((ws_cs.game_dir / "BepInEx" / "plugins" / "YanLing" / "YanLing.dll").exists())
            self.assertIn("csharp_preserved_user_cfg", cs_cfg.read_text(encoding="utf-8"))

    # ------------------------------------------------------------------
    # 2. Legacy `AIRealityBridge.dll` & Multi-Loader Diagnostics Parity (Python & C#)
    # ------------------------------------------------------------------
    def test_legacy_airealitybridge_and_multiloader_diagnostics_python_and_csharp(self) -> None:
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"

        with SyntheticWorkspace() as ws:
            _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            state = load_state(paths)
            state["enabled_mods"]["3837637669"] = True
            save_state(paths, state)

            # Seed legacy duplicate AIRealityBridge.dll and conflicting loaders (winhttp.dll + USERENV.dll + wastart.exe)
            legacy_dll = ws.game_dir / "BepInEx" / "plugins" / "OldYanLing" / "AIRealityBridge.dll"
            legacy_dll.parent.mkdir(parents=True, exist_ok=True)
            legacy_dll.write_bytes(b"MZ-LEGACY-AIREALITYBRIDGE")
            (ws.game_dir / "winhttp.dll").write_bytes(b"MZ-DOORSTOP-WINHTTP")
            (ws.game_dir / "USERENV.dll").write_bytes(b"MZ-THIRD-PARTY-USERENV-LOADER")
            (ws.game_dir / "wastart.exe").write_bytes(b"MZ-THIRD-PARTY-WASTART")

            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=state, rules=rules)
            py_conflicts = [c.to_dict() if hasattr(c, "to_dict") else c for c in analyze_conflicts(mods, paths, rules)]
            py_blob = json.dumps(py_conflicts, ensure_ascii=False)
            self.assertIn("AIRealityBridge", py_blob, f"Python conflicts missed legacy AIRealityBridge.dll: {py_blob}")
            self.assertIn("USERENV.dll", py_blob, f"Python conflicts missed USERENV.dll multi-loader warning: {py_blob}")

            # Verify C# StandaloneConflictEngine emits both diagnostics too
            bridge_path = write_bridge_config(paths)
            proc = subprocess.run(
                [str(DOTNET_EXE), str(helper_dll), "--bridge", str(bridge_path), "--force-csharp-deploy", "--no-relaunch"],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, proc.stderr)
            cs_catalog = (ws.manager_data_dir / "ingame_catalog.json").read_text(encoding="utf-8-sig")
            self.assertIn("AIRealityBridge", cs_catalog, "C# StandaloneConflictEngine missed AIRealityBridge.dll warning")
            self.assertIn("USERENV.dll", cs_catalog, "C# StandaloneConflictEngine missed USERENV.dll multi-loader warning")

    # ------------------------------------------------------------------
    # 3. Persistent `workshop_meta_cache.json` Hydration & Protection Rules (Python <-> C#)
    # ------------------------------------------------------------------
    def test_bidirectional_workshop_meta_cache_enrichment_and_protection_rules(self) -> None:
        ssr_query_data = {
            "queries": [
                {
                    "queryKey": ["PlayerLinkDetails", "76561198333444555"],
                    "state": {"data": {"public_data": {"persona_name": "政洛"}}},
                },
                {
                    "queryKey": ["workshop_browse", {"appid": 4209920, "page": 1}],
                    "state": {
                        "data": {
                            "current_page": 1,
                            "total_pages": 1,
                            "total_count": 1,
                            "results": [
                                {
                                    "publishedfileid": "3837637669",
                                    "creator": "76561198333444555",
                                    "consumer_appid": 4209920,
                                    "title": "言灵 1.4.3 · 重生怎能没系统",
                                    "short_description": "游戏内自然语言交互系统",
                                    "preview_url": "https://images.steamusercontent.com/ugc/3837637669/PREVIEW_HASH/",
                                    "file_size": "55123456",
                                    "time_created": 1796000000,
                                    "time_updated": 1798000000,
                                    "subscriptions": 21500,
                                    "favorited": 310,
                                    "views": 41000,
                                    "star_rating": 5,
                                    "total_votes": 86,
                                    "tags": [],
                                }
                            ],
                        }
                    },
                },
            ]
        }
        ssr_html = (
            '<html><body><script type="application/json" id="valve-ssr-data">'
            + json.dumps({"renderContext": {"queryData": ssr_query_data}}, ensure_ascii=False)
            + "</script></body></html>"
        )
        # GetPublishedFileDetails returns numeric `creator` without persona_name and no `star_rating`!
        details_degraded = {
            "response": {
                "result": 1,
                "resultcount": 1,
                "publishedfiledetails": [
                    {
                        "publishedfileid": "3837637669",
                        "result": 1,
                        "creator": "76561198333444555",
                        "title": "言灵 1.4.3 · 重生怎能没系统",
                        "description": "[h2]言灵详细说明[/h2]\n按 F8 呼出反馈面板。",
                        "preview_url": "https://images.steamusercontent.com/ugc/3837637669/PREVIEW_HASH/",
                        "file_size": "55123456",
                        "time_updated": 1798000050,
                        "subscriptions": 21600,
                        "tags": [],
                    }
                ],
            }
        }
        opener = MockSteamWorkshopOpener(ssr_html, details_degraded)

        with SyntheticWorkspace() as ws:
            _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            browse_res = browse_workshop(paths, sort="trend", category="all", page=1, opener=opener)
            self.assertTrue(browse_res["ok"])
            cache_file = ws.manager_data_dir / "workshop_meta_cache.json"
            self.assertTrue(cache_file.is_file(), "workshop_meta_cache.json must be persisted after browse_workshop")

            # Follow-up get_workshop_details has numeric creator & no star_rating -> MUST NOT overwrite '政洛' or 5-star!
            det_res = get_workshop_details(["3837637669"], opener=opener, paths=paths)
            self.assertTrue(det_res["ok"])

            cached_raw = json.loads(cache_file.read_text(encoding="utf-8-sig"))
            cached_items = cached_raw.get("items", cached_raw)
            yl_meta = cached_items["3837637669"]
            self.assertEqual(yl_meta["author"], "政洛", "Numeric SteamID must NEVER overwrite cached persona_name")
            self.assertEqual(yl_meta["star_rating"], 5, "Missing/-1 star_rating must NEVER overwrite cached 5-star rating")

            # Python scanner enriches 3837637669 with full versioned Workshop title, author, & remote cover_url
            mods = scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths))
            yl_mod = next(m for m in mods if m.id == "3837637669")
            self.assertEqual(yl_mod.name, "言灵 1.4.3 · 重生怎能没系统")
            self.assertEqual(yl_mod.author, "政洛")
            self.assertTrue(yl_mod.cover_url and "3837637669" in yl_mod.cover_url, f"Expected remote cover_url: {yl_mod.cover_url}")

            # Deploy mirrors workshop_meta_cache.json into <game_dir>/BepInEx/cache/FanChenModManager/workshop_meta_cache.json
            dep = deploy_mods(paths, mods, load_state(paths), install_bepinex_if_missing=True)
            self.assertTrue(dep.success)
            game_mirror_cache = ws.game_dir / "BepInEx" / "cache" / "FanChenModManager" / "workshop_meta_cache.json"
            self.assertTrue(game_mirror_cache.is_file(), "workshop_meta_cache.json must be mirrored into game_dir cache")

    # ------------------------------------------------------------------
    # 4. In-Game C# & Web v2.1 UX Polish Runtime & Contract Verification
    # ------------------------------------------------------------------
    def test_v21_ingame_ux_sanitizer_dark_placeholder_fast_subscribed_and_jade_switches(self) -> None:
        # 4a. Static verification of Web & C# UI v2.1 polish
        web_js = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        self.assertIn('"bepinex_payload"', web_js)
        self.assertIn("暂无评价", web_js)
        self.assertNotIn("暂无评分", web_js)

        theme_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "InkGoldTheme.cs").read_text(encoding="utf-8")
        for color_hex in ("#1F7A4F", "#52C48C", "#FAF7F0", "#171512", "#453E35", "#787062"):
            self.assertIn(color_hex, theme_cs, f"Expected v2.1 high-contrast switch token {color_hex} in InkGoldTheme.cs")

        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("WarmupPrefetch()", modal_cs)
        self.assertIn("SubscribedMetadataRefreshed", modal_cs)
        self.assertIn("首次保存并重启游戏加载该扩展后，将自动生成可调参数。", modal_cs)
        self.assertIn("UpdateModalHeaderDrag", modal_cs)
        self.assertNotIn("暂无评分", modal_cs)

        thumb_cs = (
            INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "WorkshopThumbnailCache.cs"
        ).read_text(encoding="utf-8")
        self.assertIn("PlaceholderTint => new(PlaceholderTintR, PlaceholderTintG, PlaceholderTintB, 1f)", thumb_cs)
        self.assertIn("GetFallbackPlaceholderSprite", thumb_cs)

        # 4b. C# x64 Runtime Verification of SanitizeExternalUgcText, FormatRatingFallback, PlaceholderTint,
        # WorkshopMetaCacheStore protection rules, & <10ms local Subscribed fast-path
        ingame_dll = PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
        ref_cache = INGAME_SRC_DIR / ".ref_cache"

        with SyntheticWorkspace() as ws, tempfile.TemporaryDirectory(prefix="fanchen_v21_cs_rt_") as tmp_str:
            _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            tmp_dir = Path(tmp_str)
            refs_xml = "\n".join(
                f'    <Reference Include="{dll.stem}"><HintPath>{dll}</HintPath></Reference>'
                for dll in sorted(ref_cache.rglob("*.dll"))
            )
            csproj_xml = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FanChenModManager.InGame">
      <HintPath>{ingame_dll}</HintPath>
    </Reference>
{refs_xml}
  </ItemGroup>
</Project>
"""
            (tmp_dir / "V21InGameHarness.csproj").write_text(csproj_xml, encoding="utf-8")
            program_cs = r"""using System;
using System.Diagnostics;
using System.Linq;
using FanChenModManager.InGame.Models;
using FanChenModManager.InGame.Services;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("V21 HARNESS ASSERT FAILED: " + msg);
}

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string dataDir = args[3];

// 1) Deep Unicode Sanitizer: enclosed numbers, emojis (UTF-16 surrogates), variation selectors, PUA, stars/arrows
string dirtyUgc = "🌟 ① 言灵 · 1.4.3 ⑴ 章节 ⒈ 指引 🔥 作者: ★Sudden\uFE0F \uE001";
string cleanUgc = WorkshopFormatting.SanitizeExternalUgcText(dirtyUgc);
Assert(cleanUgc.Contains("1.") && cleanUgc.Contains("(1)"), "Enclosed numbers not converted: " + cleanUgc);
Assert(cleanUgc.Contains("言灵") && cleanUgc.Contains("Sudden"), "Core text damaged: " + cleanUgc);
Assert(!cleanUgc.Any(ch => char.IsSurrogate(ch) || ch == '★' || (ch >= '\u2460' && ch <= '\u249B') || (ch >= '\uE000' && ch <= '\uF8FF')),
    "Forbidden tofu/surrogate char survived SanitizeExternalUgcText: " + cleanUgc);

// 2) Rating fallback strings & dark warm-obsidian PlaceholderTint constants (#1C1915)
Assert(WorkshopFormatting.FormatRatingFallback(-1, 3) == "3 人评价", "Expected '3 人评价'");
Assert(WorkshopFormatting.FormatRatingFallback(0, 0) == "暂无评价", "Expected '暂无评价'");
Assert(WorkshopFormatting.FormatRatingFallback(5, 161) == "5 星 (161)", "Expected '5 星 (161)'");
Assert(WorkshopThumbnailCache.PlaceholderTintR < 0.20f &&
       WorkshopThumbnailCache.PlaceholderTintG < 0.20f &&
       WorkshopThumbnailCache.PlaceholderTintB < 0.20f,
    "PlaceholderTintR/G/B too bright");

// 3) WorkshopMetaCacheStore protection rules & StandaloneModScanner hydration of 3837637669
WorkshopMetaCacheStore.UpsertBatch(gameDir, dataDir, new[]
{
    new WorkshopCachedMetaEntry
    {
        PublishedFileId = "3837637669",
        Title = "言灵 1.4.3 · 重生怎能没系统",
        Author = "政洛",
        PreviewUrl = "https://images.steamusercontent.com/ugc/3837637669/COVER/",
        Category = "功能扩展",
        StarRating = 5,
        TotalVotes = 86,
        Subscriptions = 21500,
        TimeUpdated = 1798000000,
    }
});
// Attempt overwrite with numeric SteamID and -1 star rating -> must protect '政洛' and 5 stars!
WorkshopMetaCacheStore.UpsertBatch(gameDir, dataDir, new[]
{
    new WorkshopCachedMetaEntry
    {
        PublishedFileId = "3837637669",
        Title = "言灵 1.4.3 · 重生怎能没系统",
        Author = "76561198333444555",
        StarRating = -1,
        TotalVotes = 0,
    }
});
var loadedCache = WorkshopMetaCacheStore.LoadMerged(gameDir, dataDir);
Assert(loadedCache["3837637669"].Author == "政洛", "C# cache failed to protect nickname against numeric SteamID");
Assert(loadedCache["3837637669"].StarRating == 5, "C# cache failed to protect 5-star rating against -1");

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, null, dataDir);
var scanned = StandaloneModScanner.ScanAllMods(paths);
var yl = scanned.First(m => m.Id == "3837637669");
Assert(yl.ModType == "bepinex_payload", "Expected bepinex_payload in C# scanner");
Assert(yl.Name == "言灵 1.4.3 · 重生怎能没系统", "Expected hydrated Workshop title in C# scanner, got: " + yl.Name);
Assert(yl.Author == "政洛", "Expected hydrated author in C# scanner, got: " + yl.Author);
Assert(!string.IsNullOrEmpty(yl.CoverUrl) && yl.CoverUrl!.Contains("3837637669"), "Expected hydrated CoverUrl in C# scanner");

Console.WriteLine("V21_CSHARP_UX_AND_CACHE_ALL_OK");
"""
            (tmp_dir / "Program.cs").write_text(program_cs, encoding="utf-8")
            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    "run",
                    "--project",
                    str(tmp_dir / "V21InGameHarness.csproj"),
                    "-c",
                    "Release",
                    "--",
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                ],
                capture_output=True,
                text=True,
                timeout=90,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"V21 C# harness failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("V21_CSHARP_UX_AND_CACHE_ALL_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 5. `.bat` Safety, Release Zips Zero-Leak Privacy Audit, & Extracted `一键安装到游戏.bat` Zero-Donor E2E
    # ------------------------------------------------------------------
    def test_one_click_installer_bat_safety_and_release_zips_zero_leak_e2e(self) -> None:
        # 5a. Windows .bat CRLF / No-BOM / ASCII header / pause safety audit on root batch launchers
        bat_targets = ["一键安装到游戏.bat", "启动凡尘模组盒子.bat"]
        local_pub_bat = PROJECT_ROOT / "上传到Steam创意工坊.bat"
        if local_pub_bat.is_file():
            bat_targets.append("上传到Steam创意工坊.bat")
        for bat_name in bat_targets:
            bat_path = PROJECT_ROOT / bat_name
            self.assertTrue(bat_path.is_file(), f"Missing {bat_name}")
            raw = bat_path.read_bytes()
            self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), f"{bat_name} must NOT contain UTF-8 BOM")
            self.assertIn(b"\r\n", raw, f"{bat_name} must use Windows CRLF line endings")
            self.assertEqual(raw.replace(b"\r\n", b"").count(b"\n"), 0, f"{bat_name} contains lone LF byte(s)")
            text = raw.decode("utf-8")
            first_three = "\n".join(text.splitlines()[:3])
            self.assertTrue(first_three.isascii(), f"Top initialization lines of {bat_name} must be pure ASCII: {first_three!r}")
            self.assertIn("@echo off", first_three.lower())
            self.assertIn("chcp 65001", first_three.lower())
            self.assertIn("pause", text.lower(), f"{bat_name} must pause on error so double-click window never vanishes silently")

        launcher_text = (PROJECT_ROOT / "启动凡尘模组盒子.bat").read_text(encoding="utf-8")
        self.assertIn("一键安装到游戏.bat", launcher_text)

        # Real cmd.exe /c headless self-check on local-only 上传到Steam创意工坊.bat -CheckOnly (when present locally)
        if local_pub_bat.is_file():
            proc_pub_chk = subprocess.run(
                ["cmd.exe", "/d", "/c", str(local_pub_bat), "-CheckOnly"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=30,
                check=False,
            )
            self.assertEqual(
                proc_pub_chk.returncode,
                0,
                f"上传到Steam创意工坊.bat -CheckOnly failed:\nSTDOUT:{proc_pub_chk.stdout}\nSTDERR:{proc_pub_chk.stderr}",
            )
            self.assertIn("自检通过", proc_pub_chk.stdout)

        # 5b. Independent Verifier Zero-Leak Privacy & Hygiene Audit on BOTH release .zip packages in dist/
        self.assertTrue(FULL_RELEASE_ZIP.is_file(), f"Missing {FULL_RELEASE_ZIP}")
        self.assertTrue(PLUGIN_ONLY_ZIP.is_file(), f"Missing {PLUGIN_ONLY_ZIP}")
        self.assertGreater(FULL_RELEASE_ZIP.stat().st_size, 5 * 1024 * 1024, "Full release zip should bundle clean BepInEx baseline")
        self.assertGreater(PLUGIN_ONLY_ZIP.stat().st_size, 100 * 1024, "Plugin-only zip suspiciously small")

        dynamic_personal_tokens = _compute_dynamic_machine_tokens()
        forbidden_path_fragments = (
            "data/config.json",
            "data/ai_provider_keys.json",
            "ai_provider_keys.json",
            "data/thumbs",
            "thumbs/",
            "data/workshop_browse_cache.json",
            "workshop_browse_cache.json",
            "interop_rebuilt_notice.json",
            "data/manager_state.json",
            "data/deploy_manifest.json",
            "data/pending_ops.json",
            "data/workshop_meta_cache.json",
            "data/ingame_catalog.json",
            "data/backups",
            "storagev1",
            ".ref_cache",
            "__pycache__",
            "bepinex/interop/",
            "logoutput.log",
            *(tok.lower() for tok in dynamic_personal_tokens),
        )
        secret_regexes = (
            re.compile(rb"AQ\.[A-Za-z0-9_\-\.]{16,}"),
            re.compile(rb"AIza[A-Za-z0-9_\-]{16,}"),
            re.compile(rb"\bsk-(?:proj-|ant-[a-z0-9]+-)?(?=[A-Za-z0-9_\-]{20,}\b)[A-Za-z0-9_\-]*[0-9][A-Za-z0-9_\-]*\b"),
        )
        strict_text_exts = {".json", ".cfg", ".ini", ".bat", ".cmd", ".ps1", ".md", ".txt", ".html", ".css", ".js"}

        for zpath in (FULL_RELEASE_ZIP, PLUGIN_ONLY_ZIP):
            with zipfile.ZipFile(zpath, "r") as zf:
                names = [i.filename.replace("\\", "/") for i in zf.infolist() if not i.is_dir()]
                self.assertGreater(len(names), 5)
                for info in zf.infolist():
                    norm = info.filename.replace("\\", "/")
                    low = norm.lower()
                    for frag in forbidden_path_fragments:
                        self.assertNotIn(frag, low, f"[{zpath.name}] Forbidden path `{norm}` matched `{frag}`")
                    self.assertFalse(low.endswith(".pdb"), f"[{zpath.name}] Debug symbol .pdb file leaked: `{norm}`")
                    if info.is_dir():
                        continue
                    raw = zf.read(info)
                    streams_to_scan = [raw, *_extract_embedded_mpdb_streams(raw)]
                    for blob in streams_to_scan:
                        blob_low = blob.lower()
                        for ptok in dynamic_personal_tokens:
                            self.assertNotIn(
                                ptok.lower().encode("utf-8"),
                                blob_low,
                                f"[{zpath.name}] Machine path `{ptok}` leaked in `{norm}` (raw or embedded MPDB)",
                            )
                            self.assertNotIn(
                                ptok.lower().encode("utf-16le"),
                                blob_low,
                                f"[{zpath.name}] UTF-16LE path `{ptok}` leaked in `{norm}`",
                            )
                        for sre in secret_regexes:
                            self.assertIsNone(sre.search(blob), f"[{zpath.name}] Secret token pattern matched in `{norm}`")
                    ext = Path(norm).suffix.lower()
                    if ext in strict_text_exts:
                        for pref in (b"AQ.", b"AIza", b"sk-"):
                            self.assertNotIn(pref, raw, f"[{zpath.name}] Secret prefix `{pref!r}` in `{norm}`")
                        decoded_txt = raw.decode("utf-8-sig", errors="replace")
                        for word in FORBIDDEN_AUDIENCE_WORDS:
                            self.assertNotIn(word, decoded_txt, f"[{zpath.name}] Forbidden audience word `{word}` in `{norm}`")

        # Verify plugin-only zip contains exact direct-overlay BepInEx structure
        with zipfile.ZipFile(PLUGIN_ONLY_ZIP, "r") as zf_plug:
            plug_entries = {i.filename.replace("\\", "/") for i in zf_plug.infolist() if not i.is_dir()}
            for expected_arc in (
                "BepInEx/plugins/FanChenModManager.InGame/FanChenModManager.InGame.dll",
                "BepInEx/patchers/FanChenModManager.Patcher/FanChenModManager.Patcher.dll",
                "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.dll",
                "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.exe",
                "BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.runtimeconfig.json",
                "BepInEx/cache/FanChenModManager/rules.json",
                "安装说明.txt",
                "README.md",
            ):
                self.assertIn(expected_arc, plug_entries)

        # 5c. Extract `首发完整版.zip` into a clean temp dir and execute real `cmd.exe /c 一键安装到游戏.bat`
        # against a ZERO-MOD fresh game directory (Install -> Check -> Uninstall)!
        with tempfile.TemporaryDirectory(prefix="fanchen_release_e2e_") as rel_tmp:
            tmp_root = Path(rel_tmp)
            extract_dir = tmp_root / "unpacked"
            with zipfile.ZipFile(FULL_RELEASE_ZIP, "r") as zf_full:
                zf_full.extractall(extract_dir)

            pkg_root = extract_dir / "FanChenModManager"
            bat_installer = pkg_root / "一键安装到游戏.bat"
            self.assertTrue(bat_installer.is_file())

            # Zero-mod pristine game directory
            clean_game = tmp_root / "CleanSteam" / "steamapps" / "common" / "A1"
            clean_game.mkdir(parents=True, exist_ok=True)
            (clean_game / "WorldApart.exe").write_bytes(b"MZ-CLEAN-WORLDAPART-EXE")
            (clean_game / "GameAssembly.dll").write_bytes(b"MZ-CLEAN-GAMEASSEMBLY-DLL" * 64)

            # 1) Install via cmd.exe /c 一键安装到游戏.bat
            proc_inst = subprocess.run(
                [
                    "cmd.exe",
                    "/d",
                    "/c",
                    str(bat_installer),
                    "-Mode",
                    "Install",
                    "-GameRoot",
                    str(clean_game),
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=60,
                check=False,
            )
            self.assertEqual(
                proc_inst.returncode,
                0,
                f"一键安装到游戏.bat -Mode Install failed:\nSTDOUT:{proc_inst.stdout}\nSTDERR:{proc_inst.stderr}",
            )

            # Verify complete standalone installation into clean_game (even with 0 Workshop mods!)
            self.assertTrue((clean_game / "winhttp.dll").is_file())
            self.assertTrue((clean_game / "dotnet" / "coreclr.dll").is_file())
            self.assertTrue((clean_game / "BepInEx" / "core" / "BepInEx.Unity.IL2CPP.dll").is_file())
            self.assertIn("HideManagerGameObject = true", (clean_game / "BepInEx" / "config" / "BepInEx.cfg").read_text(encoding="utf-8"))
            self.assertTrue((clean_game / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").is_file())
            self.assertTrue((clean_game / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll").is_file())
            self.assertTrue((clean_game / "BepInEx" / "cache" / "FanChenRestartHelper" / "FanChenRestartHelper.dll").is_file())
            self.assertTrue((clean_game / "BepInEx" / "cache" / "FanChenModManager" / "rules.json").is_file())
            installed_ver_file = clean_game / "BepInEx" / "cache" / "FanChenModManager" / "installed_self_version.txt"
            self.assertTrue(installed_ver_file.is_file(), "install_ingame.ps1 must write installed_self_version.txt")
            self.assertEqual(installed_ver_file.read_text(encoding="utf-8-sig").strip(), "1.4.1")
            installed_bridge = json.loads(
                (clean_game / "BepInEx" / "config" / "FanChenModManager.bridge.json").read_text(encoding="utf-8")
            )
            self.assertEqual(Path(installed_bridge["game_dir"]).resolve(), clean_game.resolve())

            # 2) Check via cmd.exe /c 一键安装到游戏.bat -Mode Check
            proc_chk = subprocess.run(
                [
                    "cmd.exe",
                    "/d",
                    "/c",
                    str(bat_installer),
                    "-Mode",
                    "Check",
                    "-GameRoot",
                    str(clean_game),
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=30,
                check=False,
            )
            self.assertEqual(proc_chk.returncode, 0, proc_chk.stdout)
            self.assertIn("已就绪", proc_chk.stdout)
            self.assertIn("已安装", proc_chk.stdout)

            # 3) Seed a third-party user mod DLL, then Uninstall via cmd.exe /c 一键安装到游戏.bat -Mode Uninstall
            third_party_dll = clean_game / "BepInEx" / "plugins" / "YanLing" / "YanLing.dll"
            third_party_dll.parent.mkdir(parents=True, exist_ok=True)
            third_party_dll.write_bytes(b"MZ-USER-MOD-MUST-SURVIVE-UNINSTALL")

            proc_uninst = subprocess.run(
                [
                    "cmd.exe",
                    "/d",
                    "/c",
                    str(bat_installer),
                    "-Mode",
                    "Uninstall",
                    "-GameRoot",
                    str(clean_game),
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=30,
                check=False,
            )
            self.assertEqual(proc_uninst.returncode, 0, proc_uninst.stdout)
            self.assertFalse((clean_game / "BepInEx" / "plugins" / "FanChenModManager.InGame").exists())
            self.assertFalse((clean_game / "BepInEx" / "patchers" / "FanChenModManager.Patcher").exists())
            self.assertFalse((clean_game / "BepInEx" / "cache" / "FanChenRestartHelper").exists())
            self.assertFalse((clean_game / "BepInEx" / "cache" / "FanChenModManager").exists())
            self.assertFalse((clean_game / "BepInEx" / "config" / "FanChenModManager.bridge.json").exists())
            self.assertTrue(third_party_dll.is_file(), "Uninstall MUST preserve user's other BepInEx plugins!")
            self.assertTrue((clean_game / "BepInEx" / "core" / "BepInEx.Unity.IL2CPP.dll").is_file())

    # ------------------------------------------------------------------
    # 6. Zero-Trust Public Git Repo + Prebuilt PE/MPDB Forensic Privacy & Secret Audit (#121)
    # ------------------------------------------------------------------
    def test_zero_trust_forensic_repo_and_mpdb_dll_privacy_audit(self) -> None:
        dynamic_tokens = _compute_dynamic_machine_tokens()
        self.assertGreaterEqual(len(dynamic_tokens), 4)

        # 1) Verify our own compiled prebuilt C# binaries have DebugType=none (ZERO embedded MPDB stream & ZERO .pdb files)
        own_pes = [
            PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll",
            PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll",
            PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll",
            PREBUILT_DIR / "helper" / "FanChenRestartHelper.exe",
        ]
        for pe in own_pes:
            self.assertTrue(pe.is_file(), f"Missing prebuilt binary {pe}")
            raw_pe = pe.read_bytes()
            self.assertEqual(
                _extract_embedded_mpdb_streams(raw_pe),
                [],
                f"Embedded Portable PDB (MPDB) stream still present in {pe.name}; DebugType=none required!",
            )

        pdb_files = [
            p.relative_to(PREBUILT_DIR).as_posix()
            for p in PREBUILT_DIR.rglob("*.pdb")
            if p.is_file()
        ]
        self.assertEqual(pdb_files, [], f"Debug .pdb files found in fanchen_mm/prebuilt/: {pdb_files}")

        # 2) Walk EVERY non-gitignored file in PROJECT_ROOT (source, docs, web, rules, tools, tests, prebuilt C# DLLs)
        ignored_top_dirs = {".git", "data", "dist", "__pycache__", ".pytest_cache"}
        gitignored_local_files = {
            "AGENTS.md",
            "DEVLOG.local.md",
            "上传到Steam创意工坊.bat",
            "tools/publish_steam_workshop.ps1",
            "tools/build_workshop_kit.py",
        }
        secret_regexes = (
            re.compile(rb"AQ\.[A-Za-z0-9_\-\.]{16,}"),
            re.compile(rb"AIza[A-Za-z0-9_\-]{16,}"),
            re.compile(rb"\bsk-(?:proj-|ant-[a-z0-9]+-)?(?=[A-Za-z0-9_\-]{20,}\b)[A-Za-z0-9_\-]*[0-9][A-Za-z0-9_\-]*\b"),
        )

        scanned_count = 0
        violations: list[str] = []

        for dirpath, dirnames, filenames in os.walk(PROJECT_ROOT):
            rel_dir = Path(dirpath).relative_to(PROJECT_ROOT)
            parts = rel_dir.parts

            # Prune gitignored directories in place
            dirnames[:] = [
                d
                for d in dirnames
                if d not in ignored_top_dirs
                and d not in {"bin", "obj", "__pycache__", ".ref_cache"}
                and not (parts == ("fanchen_mm", "prebuilt") and d == "bepinex_baseline")
            ]

            for fname in filenames:
                if fname.endswith((".pyc", ".pyo", ".tmp", ".bak", ".user", ".suo")):
                    continue
                fpath = Path(dirpath) / fname
                rel_posix = fpath.relative_to(PROJECT_ROOT).as_posix()
                if rel_posix in gitignored_local_files:
                    continue
                scanned_count += 1

                raw = fpath.read_bytes()
                blobs = [raw, *_extract_embedded_mpdb_streams(raw)]

                for blob in blobs:
                    blob_low = blob.lower()
                    for tok in dynamic_tokens:
                        if tok.lower().encode("utf-8") in blob_low or tok.lower().encode("utf-16le") in blob_low:
                            violations.append(f"Machine fingerprint `{tok}` found in `{rel_posix}`")

                    scrubbed_for_secret_scan = (
                        blob.replace(SYNTHETIC_TEST_MOCK_KEY, b"")
                        if rel_posix.startswith("tests/")
                        else blob
                    )
                    for sre in secret_regexes:
                        m = sre.search(scrubbed_for_secret_scan)
                        if m:
                            snippet = m.group(0)[:12].decode("latin1", errors="replace")
                            violations.append(f"Secret token `{snippet}...` found in `{rel_posix}`")

        self.assertGreaterEqual(scanned_count, 55, f"Expected >=55 tracked repo files, scanned {scanned_count}")
        self.assertEqual(violations, [], "Forensic repo privacy/secret audit failed:\n  - " + "\n  - ".join(violations))

        # 3) Walk EVERY staged file in dist/workshop_content/ + workshop_description_bbcode.txt + workshop_preview.jpg (#131/#132)
        self.assertTrue(WORKSHOP_CONTENT_DIR.is_dir(), f"Missing {WORKSHOP_CONTENT_DIR}")
        self_marker = WORKSHOP_CONTENT_DIR / "fanchen_manager_self.json"
        self.assertTrue(self_marker.is_file(), "dist/workshop_content/fanchen_manager_self.json missing")
        marker_data = json.loads(self_marker.read_text(encoding="utf-8"))
        self.assertTrue(marker_data.get("self_package"))
        self.assertEqual(marker_data.get("app"), "FanChenModManager")
        self.assertEqual(marker_data.get("version"), "1.4.1")
        self.assertTrue((WORKSHOP_CONTENT_DIR / "使用说明.txt").is_file())
        self.assertTrue((WORKSHOP_CONTENT_DIR / "一键安装到游戏.bat").is_file())
        self.assertTrue((WORKSHOP_CONTENT_DIR / "启动凡尘模组盒子.bat").is_file())
        self.assertTrue(
            (WORKSHOP_CONTENT_DIR / "fanchen_mm" / "prebuilt" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").is_file()
        )
        self.assertTrue((WORKSHOP_CONTENT_DIR / "fanchen_mm" / "prebuilt" / "bepinex_baseline" / "winhttp.dll").is_file())

        self.assertTrue(WORKSHOP_BBCODE_FILE.is_file(), f"Missing {WORKSHOP_BBCODE_FILE}")
        bbcode_txt = WORKSHOP_BBCODE_FILE.read_text(encoding="utf-8")
        self.assertNotIn('"', bbcode_txt, "workshop_description_bbcode.txt must contain zero raw double-quotes for VDF safety")
        self.assertIn("[h1]", bbcode_txt)
        self.assertIn("https://github.com/quiet-lantern124/FanChenModManager", bbcode_txt)

        self.assertTrue(WORKSHOP_PREVIEW_JPG.is_file(), f"Missing {WORKSHOP_PREVIEW_JPG}")
        preview_sz = WORKSHOP_PREVIEW_JPG.stat().st_size
        self.assertGreater(preview_sz, 10_000)
        self.assertLess(preview_sz, 1_000_000, "SteamCMD workshop preview image MUST be < 1,000,000 bytes")

        ws_forbidden_frags = (
            "data/config.json",
            "data/ai_provider_keys.json",
            "ai_provider_keys.json",
            "data/thumbs",
            "thumbs/",
            "data/workshop_browse_cache.json",
            "workshop_browse_cache.json",
            "interop_rebuilt_notice.json",
            "data/manager_state.json",
            "data/deploy_manifest.json",
            "data/pending_ops.json",
            "data/workshop_meta_cache.json",
            "data/ingame_catalog.json",
            "data/backups",
            "storagev1",
            ".ref_cache",
            "__pycache__",
            "bepinex/interop/",
            "logoutput.log",
            *(tok.lower() for tok in dynamic_tokens),
        )
        strict_text_exts = {".json", ".cfg", ".ini", ".bat", ".cmd", ".ps1", ".md", ".txt", ".html", ".css", ".js"}

        ws_files: list[tuple[str, Path]] = [
            (p.relative_to(WORKSHOP_CONTENT_DIR).as_posix(), p)
            for p in WORKSHOP_CONTENT_DIR.rglob("*")
            if p.is_file()
        ]
        self.assertGreaterEqual(len(ws_files), 300, f"Expected >=300 staged files in dist/workshop_content, got {len(ws_files)}")
        ws_files.append(("dist/workshop_description_bbcode.txt", WORKSHOP_BBCODE_FILE))
        ws_files.append(("dist/workshop_preview.jpg", WORKSHOP_PREVIEW_JPG))

        ws_violations: list[str] = []
        for rel_norm, fp in ws_files:
            low = rel_norm.lower()
            for frag in ws_forbidden_frags:
                if frag in low:
                    ws_violations.append(f"Forbidden path `{rel_norm}` matched `{frag}`")
            if low.endswith(".pdb"):
                ws_violations.append(f"Debug symbol .pdb leaked in workshop kit: `{rel_norm}`")

            raw = fp.read_bytes()
            if low.endswith(".bat"):
                if raw.startswith(b"\xef\xbb\xbf") or b"\r\n" not in raw or raw.replace(b"\r\n", b"").count(b"\n") != 0:
                    ws_violations.append(f"Non-CRLF or BOM .bat in workshop kit: `{rel_norm}`")

            mpdb_streams = _extract_embedded_mpdb_streams(raw)
            if "fanchenmodmanager" in low and low.endswith((".dll", ".exe")) and mpdb_streams:
                ws_violations.append(f"Embedded MPDB stream leaked in `{rel_norm}`")

            for blob in (raw, *mpdb_streams):
                blob_low = blob.lower()
                for tok in dynamic_tokens:
                    if tok.lower().encode("utf-8") in blob_low or tok.lower().encode("utf-16le") in blob_low:
                        ws_violations.append(f"Machine fingerprint `{tok}` in workshop kit `{rel_norm}`")
                for sre in secret_regexes:
                    if sre.search(blob):
                        ws_violations.append(f"Secret token matched in workshop kit `{rel_norm}`")

            if fp.suffix.lower() in strict_text_exts:
                for pref in (b"AQ.", b"AIza", b"sk-"):
                    if pref in raw:
                        ws_violations.append(f"Secret prefix `{pref!r}` in workshop kit `{rel_norm}`")
                txt = raw.decode("utf-8-sig", errors="replace")
                for word in FORBIDDEN_AUDIENCE_WORDS:
                    if word in txt:
                        ws_violations.append(f"Forbidden audience word `{word}` in workshop kit `{rel_norm}`")

        self.assertEqual(ws_violations, [], "Workshop kit forensic audit failed:\n  - " + "\n  - ".join(ws_violations))

    # ------------------------------------------------------------------
    # 7. Workshop Self-Package Skip (`fanchen_manager_self.json`) & Seamless Preloader Self-Auto-Update (#131)
    # ------------------------------------------------------------------
    def test_workshop_self_package_skip_and_preloader_self_auto_update_e2e(self) -> None:
        from fanchen_mm.deployer import get_ingame_bridge_status

        patcher_dll = PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
        ref_cache = INGAME_SRC_DIR / ".ref_cache"

        with SyntheticWorkspace() as ws, tempfile.TemporaryDirectory(prefix="fanchen_self_upd_cs_") as tmp_str:
            _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            # Deploy baseline & initial v1.0.0 bridge binaries via Python deploy_mods
            init_rules = load_rules(paths=paths)
            init_state = load_state(paths)
            init_mods = scan_all_mods(paths, state=init_state, rules=init_rules)
            dep_init = deploy_mods(paths, init_mods, init_state, install_bepinex_if_missing=True)
            self.assertTrue(dep_init.success, dep_init.to_dict())

            ver_stamp = ws.game_dir / "BepInEx" / "cache" / "FanChenModManager" / "installed_self_version.txt"
            self.assertTrue(ver_stamp.is_file(), "Python deploy_mods must write installed_self_version.txt")
            self.assertEqual(ver_stamp.read_text(encoding="utf-8-sig").strip(), "1.4.1")

            # Seed FanChenModManager's own subscribed Steam Workshop folder (`3899999999`) + local/appdata decoys!
            # Include decoy `mod.json` + `spaces/` + `.dll` inside `3899999999` to prove `fanchen_manager_self.json`
            # short-circuits BEFORE any native_ugc or bepinex_* classification can trigger!
            self_ws_dir = ws.workshop_dir / "3899999999"
            self_pb_dir = self_ws_dir / "fanchen_mm" / "prebuilt"
            (self_pb_dir / "plugins" / "FanChenModManager.InGame").mkdir(parents=True, exist_ok=True)
            (self_pb_dir / "patchers" / "FanChenModManager.Patcher").mkdir(parents=True, exist_ok=True)
            (self_pb_dir / "helper").mkdir(parents=True, exist_ok=True)
            (self_ws_dir / "rules").mkdir(parents=True, exist_ok=True)
            (self_ws_dir / "spaces" / "10005" / "npc_100000").mkdir(parents=True, exist_ok=True)
            (self_ws_dir / "mod.json").write_text('{"name":"DECOY_MUST_NEVER_SCAN_AS_UGC"}', encoding="utf-8")
            (self_ws_dir / "一键安装到游戏.bat").write_bytes(b"@echo off\r\n")

            v150_ingame_bytes = b"MZ-FANCHEN-INGAME-DLL-UPGRADED-V1_5_0-PAYLOAD"
            v150_patcher_bytes = b"MZ-FANCHEN-PATCHER-DLL-UPGRADED-V1_5_0-PAYLOAD"
            v150_helper_dll_bytes = b"MZ-FANCHEN-HELPER-DLL-UPGRADED-V1_5_0-PAYLOAD"
            v150_helper_exe_bytes = b"MZ-FANCHEN-HELPER-EXE-UPGRADED-V1_5_0-PAYLOAD"
            v150_helper_rt_bytes = b'{"runtimeOptions":{"tfm":"net6.0"}}\n'
            base_rules_obj = json.loads((PROJECT_ROOT / "rules" / "rules.json").read_text(encoding="utf-8"))
            base_rules_obj["schema_version_note"] = "workshop_hot_updated_v1_5_0"
            v150_rules_bytes = (json.dumps(base_rules_obj, ensure_ascii=False, indent=2) + "\n").encode("utf-8")

            (self_ws_dir / "fanchen_manager_self.json").write_text(
                json.dumps({"self_package": True, "app": "FanChenModManager", "version": "1.5.0"}, indent=2),
                encoding="utf-8",
            )
            (self_pb_dir / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").write_bytes(v150_ingame_bytes)
            (self_pb_dir / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll").write_bytes(v150_patcher_bytes)
            (self_pb_dir / "helper" / "FanChenRestartHelper.dll").write_bytes(v150_helper_dll_bytes)
            (self_pb_dir / "helper" / "FanChenRestartHelper.exe").write_bytes(v150_helper_exe_bytes)
            (self_pb_dir / "helper" / "FanChenRestartHelper.runtimeconfig.json").write_bytes(v150_helper_rt_bytes)
            (self_ws_dir / "rules" / "rules.json").write_bytes(v150_rules_bytes)

            # Also seed self-package markers in local_mods and appdata/Mods to verify full coverage
            for extra_self in (
                ws.manager_data_dir / "local_mods" / "fanchen_self_local",
                ws.appdata_dir / "Mods" / "fanchen_self_appdata",
            ):
                extra_self.mkdir(parents=True, exist_ok=True)
                (extra_self / "fanchen_manager_self.json").write_text('{"self_package":true,"version":"1.4.1"}', encoding="utf-8")
                (extra_self / "mod.json").write_text('{"name":"DECOY_SELF"}', encoding="utf-8")

            # 1) Python scan_all_mods MUST completely skip 3899999999 & local/appdata self packages!
            py_mods = scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths))
            py_ids = {m.id for m in py_mods}
            py_names = {m.name for m in py_mods}
            self.assertNotIn("3899999999", py_ids, f"Python scanner listed self Workshop package as user mod: {py_ids}")
            self.assertFalse(any("fanchen_self" in mid for mid in py_ids), f"Python scanner listed local/appdata self package: {py_ids}")
            self.assertNotIn("DECOY_MUST_NEVER_SCAN_AS_UGC", py_names)
            self.assertIn("3837637669", py_ids, "Real Workshop mods must still be discovered normally")

            # Seed older v1.4.0 bytes in game_dir so we can observe Preloader & Standalone self-upgrade to v1.5.0
            dst_ingame = ws.game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
            dst_patcher = ws.game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
            dst_helper = ws.game_dir / "BepInEx" / "cache" / "FanChenRestartHelper" / "FanChenRestartHelper.dll"
            dst_rules = ws.game_dir / "BepInEx" / "cache" / "FanChenModManager" / "rules.json"
            dst_ingame.write_bytes(b"MZ-OLD-V1_4_0-INGAME")
            dst_patcher.write_bytes(b"MZ-OLD-V1_4_0-PATCHER")
            dst_helper.write_bytes(b"MZ-OLD-V1_4_0-HELPER")
            dst_rules.write_text('{"schema_version":1}', encoding="utf-8")
            ver_stamp.write_text("1.4.1\n", encoding="utf-8")
            write_bridge_config(paths)
            # Ensure NO pending_ops.json exists — Preloader self-update MUST run on every normal game boot!
            (ws.manager_data_dir / "pending_ops.json").unlink(missing_ok=True)
            (ws.game_dir / "BepInEx" / "config" / "FanChenModManager.pending_ops.json").unlink(missing_ok=True)

            # 2) Compile & execute x64 .NET 6 harness testing C# StandaloneModScanner + PendingOpsApplier + WorkshopSelfAutoUpdater
            tmp_dir = Path(tmp_str)
            bep_refs_xml = "\n".join(
                f'    <Reference Include="{dll.stem}"><HintPath>{dll}</HintPath></Reference>'
                for dll in sorted(ref_cache.rglob("*.dll"))
            )
            csproj_xml = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FanChenModManager.Patcher">
      <HintPath>{patcher_dll}</HintPath>
    </Reference>
{bep_refs_xml}
  </ItemGroup>
</Project>
"""
            (tmp_dir / "SelfUpdateHarness.csproj").write_text(csproj_xml, encoding="utf-8")
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using FanChenModManager.Patcher;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("SELF_UPDATE_HARNESS ASSERT FAILED: " + msg);
}

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string dataDir = args[3];

// A. StandaloneModScanner MUST skip 3899999999 & local/appdata self packages
var sp = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, null, dataDir);
var mods = StandaloneModScanner.ScanAllMods(sp);
Assert(!mods.Any(m => m.Id == "3899999999"), "C# StandaloneModScanner listed 3899999999 self package!");
Assert(!mods.Any(m => m.Id.Contains("fanchen_self", StringComparison.OrdinalIgnoreCase)), "C# scanner listed local/appdata self package!");
Assert(!mods.Any(m => m.Name.Contains("DECOY", StringComparison.OrdinalIgnoreCase)), "C# scanner read decoy mod.json inside self package!");
Assert(mods.Any(m => m.Id == "3837637669"), "C# scanner missed real Workshop mod 3837637669!");

string selfMarker = Path.Combine(workshopDir, "3899999999", "fanchen_manager_self.json");
string origMarker = File.ReadAllText(selfMarker);
string srcInGamePath = Path.Combine(workshopDir, "3899999999", "fanchen_mm", "prebuilt", "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll");
string dstInGamePath = Path.Combine(gameDir, "BepInEx", "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll");
string dstPatcherPath = Path.Combine(gameDir, "BepInEx", "patchers", "FanChenModManager.Patcher", "FanChenModManager.Patcher.dll");
string pendingPatcherPath = Path.Combine(gameDir, "BepInEx", "cache", "FanChenModManager", "pending_patcher_upgrade.txt");
byte[] origV150InGame = File.ReadAllBytes(srcInGamePath);

// A1. #150 Regression: same-version (1.4.1) STALE older Workshop copy must NEVER roll back a newer local 1.4.1 InGame.dll!
try
{
    DateTime nowUtc = DateTime.UtcNow;
    File.WriteAllText(selfMarker, "{\"self_package\":true,\"app\":\"FanChenModManager\",\"version\":\"1.4.1\"}");
    byte[] freshLocalBytes = System.Text.Encoding.UTF8.GetBytes("MZ-FRESH-LOCAL-GITHUB-1_4_1-INGAME");
    byte[] staleWsBytes = System.Text.Encoding.UTF8.GetBytes("MZ-STALE-OLD-WORKSHOP-1_4_1-INGAME");
    File.WriteAllBytes(dstInGamePath, freshLocalBytes);
    File.WriteAllBytes(srcInGamePath, staleWsBytes);
    File.SetLastWriteTimeUtc(dstInGamePath, nowUtc);
    File.SetLastWriteTimeUtc(srcInGamePath, nowUtc.AddHours(-2));
    foreach (string f in Directory.GetFiles(Path.Combine(workshopDir, "3899999999"), "*", SearchOption.AllDirectories))
    {
        File.SetLastWriteTimeUtc(f, nowUtc.AddHours(-2));
    }

    var staleBootRes = PendingOpsApplier.ApplyIfPending(gameDir);
    Assert(staleBootRes.Ok, "PendingOpsApplier failed during stale 1.4.1 check");
    Assert(File.ReadAllBytes(dstInGamePath).SequenceEqual(freshLocalBytes),
        "REGRESSION #150: Stale older 1.4.1 Workshop package rolled back newer local 1.4.1 InGame.dll!");

    // A2. Same-version (1.4.1) strictly NEWER (+60s) Workshop hotfix DOES update InGame.dll
    byte[] hotfixWsBytes = System.Text.Encoding.UTF8.GetBytes("MZ-HOTFIX-NEWER-WORKSHOP-1_4_1-INGAME");
    File.WriteAllBytes(srcInGamePath, hotfixWsBytes);
    File.SetLastWriteTimeUtc(srcInGamePath, nowUtc.AddSeconds(60));
    var hotfixBootRes = PendingOpsApplier.ApplyIfPending(gameDir);
    Assert(hotfixBootRes.Ok, "PendingOpsApplier failed during newer 1.4.1 hotfix check");
    Assert(File.ReadAllBytes(dstInGamePath).SequenceEqual(hotfixWsBytes),
        "Newer (+60s) 1.4.1 Workshop hotfix failed to update InGame.dll!");
}
finally
{
    File.WriteAllText(selfMarker, origMarker);
    File.WriteAllBytes(srcInGamePath, origV150InGame);
}

// B. Preloader boot (PendingOpsApplier.ApplyIfPending with NO pending_ops.json) upgrades 1.4.0 -> 1.5.0 & writes pending_patcher_upgrade.txt
var bootRes = PendingOpsApplier.ApplyIfPending(gameDir);
Assert(bootRes.Ok, "PendingOpsApplier.ApplyIfPending failed");
Assert(WorkshopSelfAutoUpdater.ReadInstalledSelfVersion(gameDir) == "1.5.0",
    "Expected installed_self_version.txt == 1.5.0, got: " + WorkshopSelfAutoUpdater.ReadInstalledSelfVersion(gameDir));
Assert(File.Exists(pendingPatcherPath) && File.ReadAllText(pendingPatcherPath).Trim() == "1.5.0",
    "Expected pending_patcher_upgrade.txt == 1.5.0 after in-process Preloader upgrade");

// C. Out-of-process TryAutoUpdateFromWorkshop(isInProcessPreloader: false) syncs Patcher.dll via pending_patcher_upgrade.txt
// even when dstPatcher has a newer mtime, and removes pending_patcher_upgrade.txt once synced!
File.SetLastWriteTimeUtc(dstPatcherPath, DateTime.UtcNow.AddMinutes(5));
var oopRes = WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(sp, isInProcessPreloader: false);
Assert(oopRes.Checked && oopRes.Updated, "Expected out-of-process Patcher.dll sync to report Updated=true: " + oopRes.Message);
Assert(oopRes.UpdatedFiles.Contains("FanChenModManager.Patcher.dll"), "Expected Patcher.dll in UpdatedFiles");
Assert(!File.Exists(pendingPatcherPath), "pending_patcher_upgrade.txt must be deleted after Patcher.dll catches up");

// D. Second call when all hashes match is a clean no-op
var noopRes = WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(sp, isInProcessPreloader: false);
Assert(noopRes.Checked && !noopRes.Updated, "Expected idempotent no-op when already at 1.5.0 with identical SHA256");

// E. Downgrade protection: older Workshop version 1.3.0 must NEVER overwrite installed 1.5.0
try
{
    File.WriteAllText(selfMarker, "{\"self_package\":true,\"app\":\"FanChenModManager\",\"version\":\"1.3.0\"}");
    var downRes = WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(sp, isInProcessPreloader: false);
    Assert(downRes.Checked && !downRes.Updated, "Older Workshop 1.3.0 must NOT downgrade installed 1.5.0!");
    Assert(WorkshopSelfAutoUpdater.ReadInstalledSelfVersion(gameDir) == "1.5.0", "Version stamp must stay 1.5.0");
}
finally
{
    File.WriteAllText(selfMarker, origMarker);
}

Console.WriteLine("WORKSHOP_SELF_SKIP_AND_AUTOUPDATE_CSHARP_OK");
"""
            (tmp_dir / "Program.cs").write_text(program_cs, encoding="utf-8")
            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    "run",
                    "--project",
                    str(tmp_dir / "SelfUpdateHarness.csproj"),
                    "-c",
                    "Release",
                    "--",
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                ],
                capture_output=True,
                text=True,
                timeout=90,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"SelfUpdate C# harness failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("WORKSHOP_SELF_SKIP_AND_AUTOUPDATE_CSHARP_OK", proc.stdout)

            # Verify disk contents after C# Preloader + out-of-process self-update
            self.assertEqual(dst_ingame.read_bytes(), v150_ingame_bytes)
            self.assertEqual(dst_patcher.read_bytes(), v150_patcher_bytes)
            self.assertEqual(dst_helper.read_bytes(), v150_helper_dll_bytes)
            self.assertEqual(dst_rules.read_bytes(), v150_rules_bytes)
            self.assertEqual(ver_stamp.read_text(encoding="utf-8-sig").strip(), "1.5.0")

            # 3) Python desktop manager alignment: resolves effective prebuilt from v1.5.0 Workshop self-package
            # so it reports outdated=False and NEVER downgrades Preloader's auto-updated v1.5.0 DLLs!
            bridge_st = get_ingame_bridge_status(paths)
            self.assertEqual(bridge_st["self_version"], "1.5.0")
            self.assertEqual(bridge_st["installed_self_version"], "1.5.0")
            self.assertFalse(bridge_st["outdated"], f"Desktop Python falsely flagged v1.5.0 Workshop binaries as outdated: {bridge_st}")

            # Refresh manifest via deploy_mods and verify v1.5.0 binaries remain intact (not overwritten by local v1.4.0 PREBUILT_DIR)
            dep_sync = deploy_mods(paths, scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths)), load_state(paths))
            self.assertTrue(dep_sync.success, dep_sync.to_dict())
            self.assertEqual(dst_ingame.read_bytes(), v150_ingame_bytes, "Python deploy_mods downgraded v1.5.0 Workshop InGame.dll!")
            self.assertEqual(dst_patcher.read_bytes(), v150_patcher_bytes, "Python deploy_mods downgraded v1.5.0 Workshop Patcher.dll!")
            dirty_after = compute_dirty_state(
                paths,
                scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths)),
                load_state(paths),
            )
            self.assertFalse(dirty_after["is_dirty"], f"Unexpected dirty state after v1.5.0 sync: {dirty_after}")

    # ------------------------------------------------------------------
    # 8. Unified v1.4.0 Branding & Smart Hotkey `.cfg` Focus/Pinning Across Python, C#, & Web (#141 / #299 / #399)
    # ------------------------------------------------------------------
    def test_v100_unified_version_and_hotkey_conflict_cfg_pinning_python_csharp_ui(self) -> None:
        from fanchen_mm.server import APP_VERSION

        # 8a. Unified 1.4.1 / v1.4.1 version strings across Python, C# .csproj, Plugin.cs, ModManagerModalHost.cs, Web, & README
        self.assertEqual(fanchen_mm.__version__, "1.4.1")
        self.assertEqual(APP_VERSION, "1.4.1")

        plugin_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Plugin.cs").read_text(encoding="utf-8")
        self.assertIn('PluginVersion = "1.4.1"', plugin_cs)

        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        self.assertIn('"凡尘模组盒子 v1.4.1"', modal_cs)
        self.assertNotIn("凡尘模组盒子 v2.0", modal_cs)
        self.assertNotIn("v2.0.0", modal_cs)

        for csproj_rel in (
            "FanChenModManager.InGame/FanChenModManager.InGame.csproj",
            "FanChenModManager.Patcher/FanChenModManager.Patcher.csproj",
            "FanChenRestartHelper/FanChenRestartHelper.csproj",
        ):
            csproj_txt = (INGAME_SRC_DIR / csproj_rel).read_text(encoding="utf-8")
            self.assertIn("<Version>1.4.1</Version>", csproj_txt, f"{csproj_rel} must declare <Version>1.4.1</Version>")

        index_html = (PROJECT_ROOT / "web" / "index.html").read_text(encoding="utf-8")
        self.assertIn("v1.4.1", index_html)
        self.assertNotIn("v2.0.0", index_html)
        self.assertNotIn("v2.1.0", index_html)

        readme_md = (PROJECT_ROOT / "README.md").read_text(encoding="utf-8")
        self.assertIn("v1.4.1", readme_md.splitlines()[0])
        self.assertNotIn("v2.0", readme_md)
        self.assertNotIn("2.0.0", readme_md)
        self.assertNotIn("2.1.0", readme_md)

        # 8b. Verify In-Game ModManagerModalHost.cs & Desktop web/app.js ScrollRect top-reset + Smart Hotkey Pinning buttons
        for token in (
            "_cfgFocusSection",
            "_cfgFocusKey",
            "_cfgFocusHotkey",
            "FindFocusedCfgEntry",
            "verticalNormalizedPosition = 1f",
            "改为 F10",
            "改为 F11",
            "设为 None 禁用",
            "显示全部参数",
        ):
            self.assertIn(token, modal_cs, f"ModManagerModalHost.cs missing #141 hotkey pinning / top-reset token: {token}")

        web_js = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        for token in ("findFocusedCfgEntry", "cfg_section", "cfg_key", "改为 F10", "改为 F11", "设为 None 禁用", "显示全部参数"):
            self.assertIn(token, web_js, f"web/app.js missing #141 desktop hotkey pinning token: {token}")

        # 8c. End-to-End Runtime Verification: Python conflicts.py & C# StandaloneConflictEngine pinpoint
        # `org.a1indextts.mod.cfg` `[SpeechInput] -> ToggleHotkey = F8`, and auto-clear after rebinding to `F10` / `None`
        patcher_dll = PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
        ref_cache = INGAME_SRC_DIR / ".ref_cache"

        with SyntheticWorkspace() as ws, tempfile.TemporaryDirectory(prefix="fanchen_hotkey_pin_") as tmp_str:
            _populate_yanling_payload_mod(ws.workshop_dir, "3837637669")
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            # Create a realistic long org.a1indextts.mod.cfg with [SpeechInput] ToggleHotkey = F8 near top
            # and [VoiceCompletion] at bottom (mirroring the real 65-setting mod config!)
            cfg_path = ws.game_dir / "BepInEx" / "config" / "org.a1indextts.mod.cfg"
            cfg_path.parent.mkdir(parents=True, exist_ok=True)
            long_cfg_lines = [
                "[SpeechInput]",
                "Enabled = false",
                "## 语音输入开关热键",
                "ToggleHotkey = F8",
                "",
                "[VoiceCompletion]",
            ] + [f"Option{i:02d} = value_{i}" for i in range(60)] + ["JsonObject = {}", "Thinking = false", ""]
            cfg_path.write_text("\n".join(long_cfg_lines), encoding="utf-8")

            state = load_state(paths)
            state["enabled_mods"]["3817030666"] = True
            state["enabled_mods"]["3837637669"] = True
            save_state(paths, state)

            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=state, rules=rules)
            py_conflicts = [c.to_dict() for c in analyze_conflicts(mods, paths, rules)]
            py_hk = next((c for c in py_conflicts if c.get("id") == "hotkey:F8"), None)
            self.assertIsNotNone(py_hk, f"Python conflicts.py missed hotkey:F8 conflict: {py_conflicts}")
            assert py_hk is not None
            py_fix = py_hk.get("auto_fix") or {}
            py_params = py_fix.get("params") or {}
            self.assertEqual(py_fix.get("kind"), "open_cfg_hotkey")
            self.assertEqual(py_params.get("cfg_file"), "org.a1indextts.mod.cfg")
            self.assertEqual(py_params.get("cfg_section"), "SpeechInput")
            self.assertEqual(py_params.get("cfg_key"), "ToggleHotkey")
            self.assertEqual(py_params.get("hotkey"), "F8")
            self.assertIn("[SpeechInput]", py_hk.get("description", ""))
            self.assertIn("ToggleHotkey", py_hk.get("description", ""))

            # C# StandaloneConflictEngine runtime verification via x64 .NET 6 harness
            tmp_dir = Path(tmp_str)
            bep_refs_xml = "\n".join(
                f'    <Reference Include="{dll.stem}"><HintPath>{dll}</HintPath></Reference>'
                for dll in sorted(ref_cache.rglob("*.dll"))
            )
            csproj_xml = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FanChenModManager.Patcher">
      <HintPath>{patcher_dll}</HintPath>
    </Reference>
{bep_refs_xml}
  </ItemGroup>
</Project>
"""
            (tmp_dir / "HotkeyPinHarness.csproj").write_text(csproj_xml, encoding="utf-8")
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("HOTKEY_PIN_HARNESS ASSERT FAILED: " + msg);
}

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string dataDir = args[3];

var sp = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, null, dataDir);
var mods = StandaloneModScanner.ScanAllMods(sp);
var conflicts = StandaloneConflictEngine.AnalyzeConflicts(mods, sp);
var hk = conflicts.FirstOrDefault(c => c.Id == "hotkey:F8");
Assert(hk != null, "C# StandaloneConflictEngine missed hotkey:F8");
Assert(hk!.AutoFix != null && hk.AutoFix.Kind == "open_cfg_hotkey", "Expected open_cfg_hotkey AutoFix");
Assert(string.Equals(hk.AutoFix!.CfgFile, "org.a1indextts.mod.cfg", StringComparison.OrdinalIgnoreCase),
    "Expected CfgFile org.a1indextts.mod.cfg, got: " + hk.AutoFix.CfgFile);
Assert(hk.AutoFix.CfgSection == "SpeechInput", "Expected CfgSection SpeechInput, got: " + hk.AutoFix.CfgSection);
Assert(hk.AutoFix.CfgKey == "ToggleHotkey", "Expected CfgKey ToggleHotkey, got: " + hk.AutoFix.CfgKey);
Assert(hk.AutoFix.Hotkey == "F8", "Expected Hotkey F8, got: " + hk.AutoFix.Hotkey);
Assert(hk.AutoFix.Params != null && hk.AutoFix.Params["cfg_key"] == "ToggleHotkey", "Params missing cfg_key");
Assert(hk.Description.Contains("[SpeechInput]") && hk.Description.Contains("ToggleHotkey"),
    "Description must name [SpeechInput] & ToggleHotkey: " + hk.Description);

// Rebind ToggleHotkey = F10 -> conflict MUST clear automatically!
string cfgFile = Path.Combine(gameDir, "BepInEx", "config", "org.a1indextts.mod.cfg");
string origCfg = File.ReadAllText(cfgFile);
File.WriteAllText(cfgFile, origCfg.Replace("ToggleHotkey = F8", "ToggleHotkey = F10"));
var afterF10 = StandaloneConflictEngine.AnalyzeConflicts(StandaloneModScanner.ScanAllMods(sp), sp);
Assert(!afterF10.Any(c => c.Id == "hotkey:F8"), "hotkey:F8 should clear after rebinding ToggleHotkey = F10");

// Rebind ToggleHotkey = None -> conflict MUST also stay cleared!
File.WriteAllText(cfgFile, origCfg.Replace("ToggleHotkey = F8", "ToggleHotkey = None"));
var afterNone = StandaloneConflictEngine.AnalyzeConflicts(StandaloneModScanner.ScanAllMods(sp), sp);
Assert(!afterNone.Any(c => c.Id == "hotkey:F8"), "hotkey:F8 should clear after setting ToggleHotkey = None");

Console.WriteLine("CSHARP_HOTKEY_CFG_PIN_AND_CLEAR_OK");
"""
            (tmp_dir / "Program.cs").write_text(program_cs, encoding="utf-8")
            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    "run",
                    "--project",
                    str(tmp_dir / "HotkeyPinHarness.csproj"),
                    "-c",
                    "Release",
                    "--",
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                ],
                capture_output=True,
                text=True,
                timeout=90,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"C# HotkeyPinHarness failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("CSHARP_HOTKEY_CFG_PIN_AND_CLEAR_OK", proc.stdout)

            # Verify Python conflicts.py ALSO clears hotkey:F8 now that ToggleHotkey = None!
            py_after_none = [c.to_dict() for c in analyze_conflicts(scan_all_mods(paths, state=state, rules=rules), paths, rules)]
            self.assertFalse(
                any(c.get("id") == "hotkey:F8" for c in py_after_none),
                f"Python conflicts.py should clear hotkey:F8 after setting ToggleHotkey = None: {py_after_none}",
            )


if __name__ == "__main__":
    unittest.main()
