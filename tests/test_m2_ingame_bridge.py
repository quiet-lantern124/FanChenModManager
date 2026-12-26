"""Milestone 2 End-to-End Verification: In-Game C# Bridge, Preloader Patcher, & RestartHelper.

STRICT NON-INTERFERENCE:
- Runs 100% inside isolated tempfile.TemporaryDirectory() fixtures.
- Binds HTTP servers ONLY on 127.0.0.1:0 (OS-ephemeral ports, NEVER 18760 / 18765 / 8848).
- NEVER touches C:\\Program Files (x86)\\Steam\\... or real AppData directories.
"""

from __future__ import annotations

import json
import re
import subprocess
import sys
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    apply_profile,
    deploy_mods,
    export_ingame_catalog,
    load_rules,
    load_state,
    rescue_to_vanilla,
    save_state,
    scan_all_mods,
    write_bridge_config,
)
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.server import create_app
from tests.fixtures import SyntheticWorkspace

DOTNET_EXE = Path(r"C:\Program Files\dotnet\dotnet.exe")
PREBUILT_DIR = PROJECT_ROOT / "fanchen_mm" / "prebuilt"
INGAME_SRC_DIR = PROJECT_ROOT / "ingame"

FORBIDDEN_AUDIENCE_WORDS = (
    "轻度用户",
    "重度用户",
    "普通用户",
    "新手",
    "小白",
    "高玩",
    "专家模式",
    "傻瓜式",
)


def _http_json(url: str, method: str = "GET", payload: dict[str, Any] | None = None) -> tuple[int, Any]:
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
    headers = {"Accept": "application/json"}
    if body is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=body, headers=headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=10.0) as resp:
            raw = resp.read().decode("utf-8")
            return resp.status, json.loads(raw) if raw else {}
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            return e.code, json.loads(raw)
        except json.JSONDecodeError:
            return e.code, {"raw": raw}


class TestMilestone2InGameBridge(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. C# Build Artifact & Prebuilt Binary Hygiene
    # ------------------------------------------------------------------
    def test_prebuilt_binaries_pe_validity_and_zero_leaked_dlls(self) -> None:
        patcher_dll = PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
        ingame_dll = PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
        helper_exe = PREBUILT_DIR / "helper" / "FanChenRestartHelper.exe"
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"
        helper_rc = PREBUILT_DIR / "helper" / "FanChenRestartHelper.runtimeconfig.json"

        for pe_file in (patcher_dll, ingame_dll, helper_exe, helper_dll):
            self.assertTrue(pe_file.is_file(), f"Missing prebuilt PE binary: {pe_file}")
            raw = pe_file.read_bytes()
            self.assertGreater(len(raw), 4096, f"Prebuilt binary suspiciously small: {pe_file}")
            self.assertEqual(raw[:2], b"MZ", f"Invalid PE MZ header in {pe_file}")

        self.assertTrue(helper_rc.is_file(), f"Missing runtimeconfig.json: {helper_rc}")
        rc_json = json.loads(helper_rc.read_text(encoding="utf-8"))
        self.assertIn("runtimeOptions", rc_json)

        # Ensure ZERO forbidden framework/Unity/Harmony/Il2Cpp DLLs leaked into C# bridge outputs
        # (Optional clean `bepinex_baseline/` is validated separately against strict baseline-only whitelist)
        forbidden_prefixes = (
            "unityengine.",
            "unity.",
            "bepinex.",
            "0harmony",
            "il2cpp",
            "semanticversioning",
            "mono.cecil",
            "localmodmanager.abstractions",
            "buwenfanchen.contracts",
            "a1tts.contracts",
        )
        leaked: list[str] = []
        baseline_violations: list[str] = []
        allowed_baseline_prefixes = ("dotnet/", "bepinex/core/", "bepinex/unity-libs/")
        allowed_baseline_roots = {"winhttp.dll", "doorstop_config.ini", ".doorstop_version"}

        for f in PREBUILT_DIR.rglob("*"):
            if not f.is_file():
                continue
            rel_posix = f.relative_to(PREBUILT_DIR).as_posix()
            if rel_posix.startswith("bepinex_baseline/"):
                sub_rel = rel_posix[len("bepinex_baseline/") :].lower()
                if sub_rel not in allowed_baseline_roots and not any(
                    sub_rel.startswith(p) for p in allowed_baseline_prefixes
                ):
                    baseline_violations.append(rel_posix)
                continue
            low = f.name.lower()
            if any(low.startswith(pref) for pref in forbidden_prefixes):
                leaked.append(rel_posix)

        self.assertEqual(leaked, [], f"Leaked reference assemblies inside fanchen_mm/prebuilt/: {leaked}")
        self.assertEqual(
            baseline_violations,
            [],
            f"Non-baseline files (e.g. interop/plugins/config) leaked into prebuilt/bepinex_baseline/: {baseline_violations}",
        )

    # ------------------------------------------------------------------
    # 2. Static Audit of ingame/**/*.cs & .csproj Guardrails
    # ------------------------------------------------------------------
    def test_csharp_source_static_audit_and_guardrails(self) -> None:
        cs_files = [
            p
            for p in INGAME_SRC_DIR.rglob("*.cs")
            if "obj" not in p.parts and "bin" not in p.parts
        ]
        self.assertGreaterEqual(len(cs_files), 8, "Expected C# source files under ingame/")

        found_localization_reset = False
        found_managed_feature_contract = False
        found_bwfc_contract = False

        for cs_path in cs_files:
            text = cs_path.read_text(encoding="utf-8")
            # Strip single-line and block comments before checking active call patterns
            code_no_comments = re.sub(r"//.*", "", text)
            code_no_comments = re.sub(r"/\*.*?\*/", "", code_no_comments, flags=re.DOTALL)

            # 1) ZERO parameterless .PatchAll() calls
            self.assertIsNone(
                re.search(r"\.PatchAll\s*\(\s*\)", code_no_comments),
                f"Forbidden parameterless .PatchAll() found in {cs_path.name}",
            )

            # 2) ZERO Directory.Delete on interop inside Patcher (or anywhere in ingame/)
            if "Patcher" in cs_path.parts or "PendingOpsApplier" in cs_path.name:
                self.assertIsNone(
                    re.search(r"Directory\.Delete\s*\([^)]*interop", code_no_comments, flags=re.IGNORECASE),
                    f"Forbidden Directory.Delete on interop found in {cs_path}",
                )

            # 3) Track required localization ID reset & soft-reflection contracts
            if "m_LocalizationId" in text and re.search(r'["\']m_LocalizationId["\']\s*,\s*0', text):
                found_localization_reset = True
            if "LocalModManager.Abstractions.IManagedFeaturePlugin" in text:
                found_managed_feature_contract = True
            if "BuWenFanChen.Contracts.BwfcApi" in text:
                found_bwfc_contract = True

            # 4) ZERO forbidden patronizing / audience labels
            for word in FORBIDDEN_AUDIENCE_WORDS:
                self.assertNotIn(word, text, f"Forbidden audience word '{word}' found in {cs_path.name}")

        self.assertTrue(found_localization_reset, "Must reset UIText m_LocalizationId = 0 in L1 button cloning")
        self.assertTrue(found_managed_feature_contract, "Must soft-reflect IManagedFeaturePlugin")
        self.assertTrue(found_bwfc_contract, "Must soft-reflect BwfcApi")

        # Verify .csproj hygiene: InGame.csproj must NOT use unity-libs or hard-reference community contract DLLs
        ingame_csproj = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "FanChenModManager.InGame.csproj").read_text(
            encoding="utf-8"
        )
        self.assertNotIn("unity-libs", ingame_csproj.lower())
        self.assertNotIn("LocalModManager.Abstractions", ingame_csproj)
        self.assertNotIn("BuWenFanChen.Contracts", ingame_csproj)

        patcher_csproj = (INGAME_SRC_DIR / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.csproj").read_text(
            encoding="utf-8"
        )
        self.assertNotIn("interop", patcher_csproj.lower(), "Patcher.csproj must have zero interop dependency")

    def test_ingame_ugui_zero_tofu_glyphs_and_zero_stretch_layout(self) -> None:
        """Guard against missing SDF font glyphs (□ tofu boxes), LayoutGroup stretch bugs, and overlap duplication."""
        ingame_cs_files = [
            p
            for p in (INGAME_SRC_DIR / "FanChenModManager.InGame").rglob("*.cs")
            if "obj" not in p.parts and "bin" not in p.parts
        ]
        self.assertGreaterEqual(len(ingame_cs_files), 6)

        # Unicode blocks that render as □ in WorldApart's Chinese SDF TMP_FontAsset:
        # Arrows (2190-21FF), Math Operators like minus − (2212), Geometric Shapes (25A0-25FF),
        # Misc Symbols (2600-26FF), Dingbats (2700-27BF), Misc Symbols & Arrows (2B00-2BFF)
        forbidden_glyph_ranges = (
            (0x2190, 0x21FF),
            (0x2200, 0x22FF),
            (0x25A0, 0x27BF),
            (0x2B00, 0x2BFF),
        )
        glyph_violations: list[str] = []
        for cs_path in ingame_cs_files:
            text = cs_path.read_text(encoding="utf-8")
            for idx, ch in enumerate(text):
                cp = ord(ch)
                if any(lo <= cp <= hi for lo, hi in forbidden_glyph_ranges):
                    line_no = text.count("\n", 0, idx) + 1
                    glyph_violations.append(f"{cs_path.name}:{line_no} U+{cp:04X} ({ch})")
        self.assertEqual(
            glyph_violations,
            [],
            f"Missing-glyph Unicode symbols (render as □ in game SDF font) found in InGame C# UI: {glyph_violations}",
        )

        # Verify UguiFactory strict zero-stretch defaults and procedural pill switch
        factory_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "UguiFactory.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("CreatePillSwitch", factory_text)
        self.assertIn("GetCircleSprite", factory_text)
        self.assertIn("GetPillSprite", factory_text)
        self.assertIn("le.flexibleWidth = Mathf.Max(0f, flexibleWidth);", factory_text)
        self.assertIn("le.flexibleHeight = Mathf.Max(0f, flexibleHeight);", factory_text)

        # Verify Warm Obsidian palette (#14120F -> 0.078f, 0.071f, 0.059f) & Diagnostics overlap deduplication
        theme_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "InkGoldTheme.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("#14120F", theme_text)
        self.assertNotIn("#161E2E", theme_text)

        modal_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("GetActionableConflicts()", modal_text)
        self.assertNotIn("expandHeight: true", re.sub(r"AddHLayout\([^)]*expandHeight:\s*true[^)]*\)", "", modal_text))

    # ------------------------------------------------------------------
    # 3A. Real Execution of FanChenRestartHelper (Case A: Real Python --apply-pending)
    # ------------------------------------------------------------------
    def test_restart_helper_case_a_with_real_python_apply_pending(self) -> None:
        self.assertTrue(DOTNET_EXE.is_file(), f"dotnet.exe not found at {DOTNET_EXE}")
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            # Seed initial BepInEx config with SpeechInput Enabled = true
            cfg_dir = ws.game_dir / "BepInEx" / "config"
            cfg_dir.mkdir(parents=True, exist_ok=True)
            cfg_file = cfg_dir / "org.a1indextts.mod.cfg"
            cfg_file.write_text("[SpeechInput]\nEnabled = true\n", encoding="utf-8")

            # Enable overlapping UGC mods 3800000001 & 3800000002 initially, keep zip mod 3821078180 disabled
            state = load_state(paths)
            state["enabled_mods"] = {
                "3800000001": True,
                "3800000002": True,
                "3821078180": False,
            }
            save_state(paths, state)

            # Write bridge.json & initial catalog into temp game_dir
            bridge_path = write_bridge_config(paths)
            export_ingame_catalog(paths, sync_to_game_dir=True)
            self.assertTrue(bridge_path.is_file())

            # Queue v2 pending_ops.json:
            # 1) Enable bepinex_zip mod 3821078180 (requires full zip extraction!)
            # 2) Pick 3800000002 as winner for spaces/10005/npc_100000
            # 3) Set [SpeechInput] Enabled = false in org.a1indextts.mod.cfg
            pending_payload = {
                "schema_version": 2,
                "source": "ingame_title_ui",
                "reason": "test_case_a",
                "operations": [
                    {
                        "op": "set_mod_enabled",
                        "mod_id": "3821078180",
                        "enabled": True,
                        "mod_type": "bepinex_zip",
                        "plugin_dirs": ["BuWenFanChen"],
                    },
                    {
                        "op": "set_ugc_winner",
                        "target_key": "spaces/10005/npc_100000",
                        "winner_mod_id": "3800000002",
                    },
                    {
                        "op": "set_cfg_value",
                        "file": "org.a1indextts.mod.cfg",
                        "section": "SpeechInput",
                        "key": "Enabled",
                        "value": "false",
                    },
                ],
            }
            pending_main = ws.manager_data_dir / "pending_ops.json"
            pending_mirror = cfg_dir / "FanChenModManager.pending_ops.json"
            pending_main.write_text(json.dumps(pending_payload, ensure_ascii=False, indent=2), encoding="utf-8")
            pending_mirror.write_text(json.dumps(pending_payload, ensure_ascii=False, indent=2), encoding="utf-8")

            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    str(helper_dll),
                    "--bridge",
                    str(bridge_path),
                    "--no-relaunch",
                ],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"FanChenRestartHelper Case A failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")

            # 1) Zip mod 3821078180 was extracted into temp game_dir
            self.assertTrue(
                (ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "BuWenFanChen.dll").is_file(),
                "bepinex_zip mod was not extracted by RestartHelper -> Python --apply-pending",
            )
            # 2) _fanchen_override synthesized with priority 9999 and winning 3800000002 content
            ov_root = ws.appdata_dir / "Mods" / "_fanchen_override"
            self.assertTrue((ov_root / "mod.json").is_file())
            ov_meta = json.loads((ov_root / "mod.json").read_text(encoding="utf-8-sig"))
            self.assertEqual(ov_meta["priority"], 9999)
            self.assertIn(
                "苏晚-重制",
                (ov_root / "spaces" / "10005" / "npc_100000" / "npc.json").read_text(encoding="utf-8"),
            )
            # 3) .cfg value updated losslessly
            self.assertIn("Enabled = false", cfg_file.read_text(encoding="utf-8"))
            # 4) manager_state.json & ingame_catalog.json synced
            updated_state = load_state(paths)
            self.assertTrue(updated_state["enabled_mods"]["3821078180"])
            self.assertEqual(updated_state["ugc_winners"]["spaces/10005/npc_100000"], "3800000002")
            catalog_data = json.loads((ws.manager_data_dir / "ingame_catalog.json").read_text(encoding="utf-8"))
            cat_zip = next(m for m in catalog_data["mods"] if m["id"] == "3821078180")
            self.assertTrue(cat_zip["enabled"])
            self.assertTrue(cat_zip["deployed"])
            # 5) Both pending_ops.json files consumed & deleted
            self.assertFalse(pending_main.exists(), "data/pending_ops.json should be deleted after apply")
            self.assertFalse(pending_mirror.exists(), "mirror pending_ops.json should be deleted after apply")

    # ------------------------------------------------------------------
    # 3B. Real Execution of FanChenRestartHelper (Case B: Pure C# Fallback Without Python)
    # ------------------------------------------------------------------
    def test_restart_helper_case_b_csharp_fallback_when_python_missing(self) -> None:
        self.assertTrue(DOTNET_EXE.is_file(), f"dotnet.exe not found at {DOTNET_EXE}")
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            # Deploy mirror mod 3817030666 + zip mod 3821078180 + InGame bridge first
            state = load_state(paths)
            state["enabled_mods"] = {
                "3817030666": True,
                "3821078180": True,
                "3800000001": True,
            }
            save_state(paths, state)
            mods = scan_all_mods(paths, state=state, rules=load_rules(paths=paths))
            dep_res = deploy_mods(paths, mods, state, install_bepinex_if_missing=True)
            self.assertTrue(dep_res.success, dep_res.to_dict())

            # Place a sentinel file inside BepInEx/interop/ to prove C# applier NEVER deletes interop/
            interop_sentinel = ws.game_dir / "BepInEx" / "interop" / "Assembly-CSharp.dll"
            interop_sentinel.parent.mkdir(parents=True, exist_ok=True)
            interop_sentinel.write_bytes(b"SENTINEL-INTEROP-MUST-SURVIVE")

            bridge_path = ws.game_dir / "BepInEx" / "config" / "FanChenModManager.bridge.json"
            self.assertTrue(bridge_path.is_file())
            # Corrupt python_exe in bridge.json so RestartHelper MUST use built-in C# PendingOpsApplier
            bridge_data = json.loads(bridge_path.read_text(encoding="utf-8"))
            bridge_data["python_exe"] = r"Z:\__nonexistent_python_dir__\python.exe"
            bridge_path.write_text(json.dumps(bridge_data, ensure_ascii=False, indent=2), encoding="utf-8")

            # Queue pending ops disabling 3817030666 (.dll), disabling 3800000001 (UGC mod.json),
            # attempting clean_interop, and even attempting to disable FanChenModManager.InGame!
            pending_ops = {
                "schema_version": 2,
                "source": "ingame_title_ui",
                "reason": "test_case_b_fallback",
                "operations": [
                    {
                        "op": "set_mod_enabled",
                        "mod_id": "3817030666",
                        "enabled": False,
                        "mod_type": "bepinex_mirror",
                        "plugin_dirs": ["A1IndexTTSMod"],
                    },
                    {
                        "op": "set_mod_enabled",
                        "mod_id": "3800000001",
                        "enabled": False,
                        "mod_type": "native_ugc",
                        "source_path": str(ws.workshop_dir / "3800000001"),
                    },
                    {
                        "op": "disable_plugin_dir",
                        "mod_id": "FanChenModManager.InGame",
                        "plugin_dir": "FanChenModManager.InGame",
                    },
                    {
                        "op": "clean_interop",
                    },
                ],
            }
            pending_path = ws.manager_data_dir / "pending_ops.json"
            pending_path.write_text(json.dumps(pending_ops, ensure_ascii=False, indent=2), encoding="utf-8")

            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    str(helper_dll),
                    "--bridge",
                    str(bridge_path),
                    "--no-relaunch",
                ],
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"FanChenRestartHelper Case B failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")

            plugins_root = ws.game_dir / "BepInEx" / "plugins"
            # Target plugin DLL was disabled (.dll -> .dll.disabled)
            self.assertFalse((plugins_root / "A1IndexTTSMod" / "A1IndexTTSMod.dll").exists())
            self.assertTrue((plugins_root / "A1IndexTTSMod" / "A1IndexTTSMod.dll.disabled").is_file())

            # Target native_ugc pack was disabled (mod.json -> mod.json.fanchen_disabled & spaces -> spaces.fanchen_disabled)
            ugc_dir = ws.workshop_dir / "3800000001"
            self.assertFalse((ugc_dir / "mod.json").exists())
            self.assertTrue((ugc_dir / "mod.json.fanchen_disabled").is_file())
            self.assertTrue((ugc_dir / "spaces.fanchen_disabled").is_dir())

            # CRITICAL PROTECTIONS: Shared contracts, InGame bridge DLL, and interop/ MUST remain untouched!
            self.assertTrue((plugins_root / "LocalModManager.Abstractions.dll").is_file())
            self.assertTrue((plugins_root / "A1Tts.Contracts.dll").is_file())
            self.assertTrue((plugins_root / "BuWenFanChen.Contracts.dll").is_file())
            self.assertTrue((plugins_root / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").is_file())
            self.assertFalse((plugins_root / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll.disabled").exists())
            self.assertTrue(interop_sentinel.is_file(), "BepInEx/interop must NEVER be deleted by C# PendingOpsApplier!")

            # State updated & pending_ops.json deleted
            after_state = load_state(paths)
            self.assertFalse(after_state["enabled_mods"]["3817030666"])
            self.assertFalse(after_state["enabled_mods"]["3800000001"])
            self.assertFalse(pending_path.exists())

    # ------------------------------------------------------------------
    # 4. Desktop <-> In-Game Two-Way Sync, Scanner Hygiene, Profile Isolation, & REST API
    # ------------------------------------------------------------------
    def test_desktop_ingame_bridge_deploy_scanner_hygiene_and_rest_api(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            gateway = LocalAIGateway(host="127.0.0.1", port=0, use_system_proxy=False)
            app = create_app(paths=paths, gateway=gateway, host="127.0.0.1", port=0)
            app.start_in_background()
            try:
                base = app.base_url

                # 1) Initial GET /api/ingame/status before deployment
                code, ig_before = _http_json(f"{base}/api/ingame/status")
                self.assertEqual(code, 200)
                self.assertTrue(ig_before["ok"])
                self.assertTrue(ig_before["prebuilt_ready"])
                self.assertTrue(ig_before["enabled"])
                self.assertFalse(ig_before["installed"])
                self.assertEqual(ig_before["hotkey"], "F9")

                # Enable 3817030666 and deploy -> installs baseline + Patcher + InGame + RestartHelper + bridge + catalog
                _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": "3817030666", "enabled": True})
                code, dep = _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": True})
                self.assertEqual(code, 200)
                self.assertTrue(dep["success"], dep)

                patcher_installed = ws.game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
                ingame_installed = ws.game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
                helper_installed = ws.game_dir / "BepInEx" / "cache" / "FanChenRestartHelper" / "FanChenRestartHelper.dll"
                bridge_installed = ws.game_dir / "BepInEx" / "config" / "FanChenModManager.bridge.json"
                catalog_installed = ws.game_dir / "BepInEx" / "config" / "FanChenModManager.catalog.json"

                for f in (patcher_installed, ingame_installed, helper_installed, bridge_installed, catalog_installed):
                    self.assertTrue(f.is_file(), f"Expected M2 bridge artifact missing after deploy: {f}")

                code, ig_after = _http_json(f"{base}/api/ingame/status")
                self.assertEqual(code, 200)
                self.assertTrue(ig_after["installed"])

                # 2) Scanner hygiene: FanChenModManager.InGame MUST NOT appear in /api/mods as an installed third-party mod!
                code, mods_res = _http_json(f"{base}/api/mods")
                self.assertEqual(code, 200)
                mod_ids_and_names = [(m["id"], m["name"]) for m in mods_res["mods"]]
                self.assertFalse(
                    any("fanchenmodmanager.ingame" in f"{mid} {mname}".lower() for mid, mname in mod_ids_and_names),
                    f"Own InGame bridge leaked into user mod list: {mod_ids_and_names}",
                )

                # 3) Applying 纯净原版 profile and deploying disables user mods while preserving our InGame bridge
                code, prof_res = _http_json(f"{base}/api/profiles/apply", method="POST", payload={"name": "纯净原版"})
                self.assertEqual(code, 200)
                self.assertTrue(prof_res["ok"])
                code, dep_vanilla_prof = _http_json(f"{base}/api/deploy", method="POST", payload={})
                self.assertEqual(code, 200)
                self.assertTrue(dep_vanilla_prof["success"])
                self.assertTrue(ingame_installed.is_file(), "Applying 纯净原版 profile should not break own InGame bridge")

                # 4) Toggling /api/ingame/toggle to False marks dirty_state=True, and deploying cleanly removes bridge files
                code, tog_off = _http_json(f"{base}/api/ingame/toggle", method="POST", payload={"enabled": False})
                self.assertEqual(code, 200)
                self.assertFalse(tog_off["enabled"])
                self.assertTrue(tog_off["dirty_state"]["is_dirty"])

                code, dep_remove = _http_json(f"{base}/api/deploy", method="POST", payload={})
                self.assertEqual(code, 200)
                self.assertFalse(dep_remove["dirty_state"]["is_dirty"])
                self.assertFalse(ingame_installed.exists())
                self.assertFalse(patcher_installed.exists())

                # Re-enable InGame bridge and deploy -> reinstalled cleanly
                code, tog_on = _http_json(f"{base}/api/ingame/toggle", method="POST", payload={"enabled": True})
                self.assertEqual(code, 200)
                self.assertTrue(tog_on["dirty_state"]["is_dirty"])
                _http_json(f"{base}/api/deploy", method="POST", payload={})
                self.assertTrue(ingame_installed.is_file())
                self.assertTrue(patcher_installed.is_file())

                # 5) rescue_to_vanilla cleanly disables Doorstop
                resc = rescue_to_vanilla(paths)
                self.assertTrue(resc["success"])
                code, st_resc = _http_json(f"{base}/api/status")
                self.assertFalse(st_resc["game"]["doorstop_enabled"])
                self.assertIn("ingame_bridge", st_resc)
            finally:
                app.stop()
                gateway.stop()


if __name__ == "__main__":
    unittest.main()
