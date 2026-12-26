"""Unit and integration tests for FanChenModManager Core Engine.

Covers paths, scanner, 4-dimensional conflict detector, managed BepInEx baseline,
safe mod deployment, profiles, vanilla rescue, and BepInEx log parsing.
All tests run strictly inside isolated tempfile.TemporaryDirectory() fixtures.
"""

from __future__ import annotations

import json
import os
import sys
import unittest
from pathlib import Path
from unittest import mock

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    analyze_conflicts,
    apply_profile,
    clean_interop,
    compute_game_assembly_hash,
    delete_profile,
    deploy_mods,
    ensure_bepinex_baseline,
    get_game_status,
    is_shared_contract,
    list_profiles,
    load_manifest,
    load_rules,
    load_state,
    read_bepinex_log,
    rescue_to_vanilla,
    save_profile,
    save_state,
    scan_all_mods,
)
from tests.fixtures import SyntheticWorkspace


class TestCoreEngine(unittest.TestCase):
    def setUp(self) -> None:
        self.ws = SyntheticWorkspace()
        self.paths = AppPaths(
            steam_root=self.ws.steam_root,
            game_dir=self.ws.game_dir,
            workshop_dir=self.ws.workshop_dir,
            appdata_dir=self.ws.appdata_dir,
            manager_data_dir=self.ws.manager_data_dir,
        )
        self.rules = load_rules(paths=self.paths)

    def tearDown(self) -> None:
        self.ws.cleanup()

    def _by_id(self, mods):
        return {m.id: m for m in mods}

    # ------------------------------------------------------------------
    # 1. Scanner classification across all real 《不问凡尘》 formats
    # ------------------------------------------------------------------
    def test_scanner_classifies_all_formats_without_extracting_zip(self) -> None:
        zip_mod_dir = self.ws.workshop_dir / "3821078180"
        before_entries = sorted(p.name for p in zip_mod_dir.iterdir())
        self.assertEqual(before_entries, ["BuWenFanChen_v1.0.zip"])

        mods = scan_all_mods(self.paths, state=load_state(self.paths), rules=self.rules)
        by_id = self._by_id(mods)

        # Native UGC A & B
        self.assertIn("3800000001", by_id)
        self.assertEqual(by_id["3800000001"].mod_type, "native_ugc")
        self.assertEqual(by_id["3800000001"].name, "清风立绘增强A")
        self.assertIn("spaces/10005/npc_100000", by_id["3800000001"].ugc_targets)
        self.assertIn("spaces/10006/npc_200001", by_id["3800000001"].ugc_targets)

        self.assertIn("3800000002", by_id)
        self.assertEqual(by_id["3800000002"].mod_type, "native_ugc")
        self.assertEqual(by_id["3800000002"].ugc_targets, ["spaces/10005/npc_100000"])

        # BepInEx Mirror (3817030666)
        m_mirror = by_id["3817030666"]
        self.assertEqual(m_mirror.mod_type, "bepinex_mirror")
        self.assertEqual(m_mirror.component, "tts-index")
        self.assertTrue(m_mirror.has_bundled_bepinex)
        self.assertIn("A1IndexTTSMod", m_mirror.plugin_dirs)
        self.assertIn("LocalModManager.Abstractions.dll", m_mirror.contracts)
        self.assertIn("A1Tts.Contracts.dll", m_mirror.contracts)
        self.assertIn(8892, m_mirror.ports)
        self.assertIn("F8", m_mirror.hotkeys)

        # BepInEx Nested Zip (3821078180)
        m_zip = by_id["3821078180"]
        self.assertEqual(m_zip.mod_type, "bepinex_zip")
        self.assertTrue(m_zip.has_bundled_bepinex)
        self.assertIn("BuWenFanChen", m_zip.plugin_dirs)
        self.assertIn("BuWenFanChen.Contracts.dll", m_zip.contracts)
        self.assertIn("BuWenFanChen.dll", m_zip.dll_files)
        self.assertIn(8848, m_zip.ports)

        # Verify zip was NEVER extracted prematurely during scanning
        after_entries = sorted(p.name for p in zip_mod_dir.iterdir())
        self.assertEqual(after_entries, ["BuWenFanChen_v1.0.zip"])

        # Direct BepInEx mods (FanChenSuite + MiniGameQuickPlay)
        self.assertEqual(by_id["3841847580"].mod_type, "bepinex_direct")
        self.assertIn("F7", by_id["3841847580"].hotkeys)
        self.assertEqual(by_id["3899990001"].mod_type, "bepinex_direct")
        self.assertIn("F7", by_id["3899990001"].hotkeys)

        # External tool
        self.assertEqual(by_id["3899990002"].mod_type, "external_tool")

    # ------------------------------------------------------------------
    # 2. 4-Dimensional Conflict Detector
    # ------------------------------------------------------------------
    def test_four_dimensional_conflicts_and_contract_whitelist(self) -> None:
        burn_id, lite_id = self.ws.add_groupchat_pair()

        # Enable overlapping UGC, SpeechInput trigger mods, F7 hotkey pair, GroupChat pair
        state = load_state(self.paths)
        state["enabled_mods"] = {
            "3800000001": True,
            "3800000002": True,
            "3817030666": True,
            "3821078180": True,
            "3841847580": True,
            "3899990001": True,
            burn_id: True,
            lite_id: True,
        }
        save_state(self.paths, state)

        # Create SpeechInput Enabled = true crash config in game_dir/BepInEx/config/
        cfg_dir = self.ws.game_dir / "BepInEx" / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / "org.a1indextts.mod.cfg").write_text(
            "[SpeechInput]\nEnabled = true\n",
            encoding="utf-8",
        )

        # Place shared contracts AND one stray non-contract DLL in BepInEx/plugins/ root
        plugins_root = self.ws.game_dir / "BepInEx" / "plugins"
        plugins_root.mkdir(parents=True, exist_ok=True)
        (plugins_root / "LocalModManager.Abstractions.dll").write_bytes(b"CONTRACT1")
        (plugins_root / "A1Tts.Contracts.dll").write_bytes(b"CONTRACT2")
        (plugins_root / "BuWenFanChen.Contracts.dll").write_bytes(b"CONTRACT3")
        (plugins_root / "StrayPluginRoot.dll").write_bytes(b"STRAY")

        # Point settings.json URL to port 8848 with leading space so BOTH leading-space AND port 8848 collision fire
        settings_data = {
            "url": " http://127.0.0.1:8848/v1",
            "model": "gemini-helium",
        }

        mods = scan_all_mods(self.paths, state=state, rules=self.rules)
        conflicts = analyze_conflicts(mods, self.paths, rules=self.rules, settings_data=settings_data)
        conflict_ids = {c.id for c in conflicts}

        # Dim 1: Same-NPC UGC overlap
        self.assertIn("ugc_overlap:spaces/10005/npc_100000", conflict_ids)

        # Dim 2: Mutual exclusion, SpeechInput crash rule, F7 hotkey collision
        self.assertIn("rule_excl:a1groupchat_variant_conflict", conflict_ids)
        self.assertIn("rule_crash:a1indextts_speech_input_crash", conflict_ids)
        self.assertIn("hotkey:F7", conflict_ids)

        # Dim 3: Stray DLL flagged, shared contracts MUST NOT be flagged
        self.assertIn("stray_dll:straypluginroot.dll", conflict_ids)
        self.assertNotIn("stray_dll:localmodmanager.abstractions.dll", conflict_ids)
        self.assertNotIn("stray_dll:a1tts.contracts.dll", conflict_ids)
        self.assertNotIn("stray_dll:buwenfanchen.contracts.dll", conflict_ids)
        self.assertTrue(is_shared_contract("LocalModManager.Abstractions.dll", self.rules))
        self.assertTrue(is_shared_contract("CustomSomething.Contracts.dll", self.rules))
        self.assertFalse(is_shared_contract("StrayPluginRoot.dll", self.rules))

        # Dim 4: settings.json leading-space URL AND port 8848 collision (BuWenFanChen vs gateway)
        self.assertIn("ai_url_whitespace", conflict_ids)
        self.assertIn("port:8848", conflict_ids)

        # Verify SpeechInput crash disappears when set to false
        (cfg_dir / "org.a1indextts.mod.cfg").write_text(
            "[SpeechInput]\nEnabled = false\n",
            encoding="utf-8",
        )
        conflicts_fixed = analyze_conflicts(mods, self.paths, rules=self.rules, settings_data={"url": "http://127.0.0.1:18765/v1"})
        fixed_ids = {c.id for c in conflicts_fixed}
        self.assertNotIn("rule_crash:a1indextts_speech_input_crash", fixed_ids)
        self.assertNotIn("ai_url_whitespace", fixed_ids)
        self.assertNotIn("port:8848", fixed_ids)

    # ------------------------------------------------------------------
    # 3. Managed BepInEx Baseline, Safe Deploy, Config Preservation, Interop Stale, Rescue
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_baseline_deploy_strip_preserve_interop_and_rescue(self, _mock_running) -> None:
        # Step A: Ensure BepInEx 6 baseline from donor mirror mod
        base_res = ensure_bepinex_baseline(self.paths, donor_mod_path=self.ws.workshop_dir / "3817030666")
        self.assertTrue(base_res["success"], base_res)
        self.assertTrue((self.ws.game_dir / "winhttp.dll").is_file())
        self.assertTrue((self.ws.game_dir / "doorstop_config.ini").is_file())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "core" / "BepInEx.Core.dll").is_file())

        # Verify offline BepInEx.cfg contents
        bep_cfg = (self.ws.game_dir / "BepInEx" / "config" / "BepInEx.cfg").read_text(encoding="utf-8")
        self.assertIn("UnityBaseLibrariesSource = 2022.3.43.zip", bep_cfg)
        self.assertIn("HideManagerGameObject = true", bep_cfg)

        # Mark baseline files with sentinel content so we can prove deploy_mods strips bundled BepInEx
        sentinel_core = b"MANAGED-BASELINE-BEPINEX-CORE-SENTINEL"
        sentinel_winhttp = b"MANAGED-BASELINE-WINHTTP-SENTINEL"
        (self.ws.game_dir / "BepInEx" / "core" / "BepInEx.Core.dll").write_bytes(sentinel_core)
        (self.ws.game_dir / "winhttp.dll").write_bytes(sentinel_winhttp)

        # Pre-create a customized user .cfg file that MUST be preserved
        user_cfg_path = self.ws.game_dir / "BepInEx" / "config" / "BuWenFanChen.cfg"
        user_cfg_content = "[General]\nDefaultOption = USER_CUSTOM_VALUE\n"
        user_cfg_path.write_text(user_cfg_content, encoding="utf-8")

        # Enable mirror (3817030666) + zip (3821078180)
        state = load_state(self.paths)
        state["enabled_mods"] = {
            "3817030666": True,
            "3821078180": True,
        }
        save_state(self.paths, state)
        mods = scan_all_mods(self.paths, state=state, rules=self.rules)

        # Step B: Deploy mods
        res = deploy_mods(self.paths, mods, state)
        self.assertTrue(res.success, res.to_dict())
        self.assertIn("3817030666", res.deployed_mods)
        self.assertIn("3821078180", res.deployed_mods)
        self.assertGreater(res.stripped_bepinex_files, 0)

        # Baseline files were NEVER overwritten by bundled mod files
        self.assertEqual((self.ws.game_dir / "BepInEx" / "core" / "BepInEx.Core.dll").read_bytes(), sentinel_core)
        self.assertEqual((self.ws.game_dir / "winhttp.dll").read_bytes(), sentinel_winhttp)

        # Plugin DLLs and shared contracts were deployed
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "A1IndexTTSMod" / "A1IndexTTSMod.dll").is_file())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "BuWenFanChen.dll").is_file())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "LocalModManager.Abstractions.dll").is_file())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "A1Tts.Contracts.dll").is_file())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen.Contracts.dll").is_file())

        # User custom .cfg was preserved!
        self.assertEqual(user_cfg_path.read_text(encoding="utf-8"), user_cfg_content)
        self.assertIn("BepInEx/config/BuWenFanChen.cfg", res.preserved_configs)

        # Step C: Simulate stale interop on GameAssembly.dll update
        interop_dir = self.ws.game_dir / "BepInEx" / "interop"
        interop_dir.mkdir(parents=True, exist_ok=True)
        (interop_dir / "Assembly-CSharp.dll").write_bytes(b"OLD-INTEROP-DLL")

        status_before = get_game_status(self.paths)
        self.assertTrue(status_before["interop_exists"])
        self.assertFalse(status_before["interop_stale"])

        # Modify GameAssembly.dll to simulate a game update
        (self.ws.game_dir / "GameAssembly.dll").write_bytes(b"FAKE-IL2CPP-GAMEASSEMBLY-V2-UPDATED" * 4096)
        status_after_update = get_game_status(self.paths)
        self.assertTrue(status_after_update["interop_stale"])

        # Conflict detector must flag interop_stale
        update_conflicts = analyze_conflicts(mods, self.paths, rules=self.rules)
        self.assertIn("baseline:interop_stale", {c.id for c in update_conflicts})

        # Re-deploying automatically cleans stale interop/
        res2 = deploy_mods(self.paths, mods, state)
        self.assertTrue(res2.success)
        self.assertTrue(res2.interop_cleaned)
        self.assertFalse(interop_dir.exists())

        # Step D: Disabling a mod renames its plugin DLL to .disabled and preserves configs & contracts
        state["enabled_mods"]["3821078180"] = False
        save_state(self.paths, state)
        mods2 = scan_all_mods(self.paths, state=state, rules=self.rules)
        res3 = deploy_mods(self.paths, mods2, state)
        self.assertTrue(res3.success)
        self.assertIn("3821078180", res3.disabled_mods)
        self.assertFalse((self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "BuWenFanChen.dll").exists())
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "BuWenFanChen.dll.disabled").is_file())
        self.assertEqual(user_cfg_path.read_text(encoding="utf-8"), user_cfg_content)
        self.assertTrue((self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen.Contracts.dll").is_file())

        # Step E: rescue_to_vanilla disables Doorstop without touching saves or configs
        rescue = rescue_to_vanilla(self.paths)
        self.assertTrue(rescue["success"], rescue)
        self.assertTrue(rescue["doorstop_disabled"])
        self.assertTrue(rescue["winhttp_backed_up"])
        status_rescued = get_game_status(self.paths)
        self.assertFalse(status_rescued["doorstop_enabled"])
        self.assertFalse((self.ws.game_dir / "winhttp.dll").exists())
        # Player save and mod config MUST remain intact
        self.assertEqual(
            (self.ws.appdata_dir / "saves" / "slot1.sav").read_text(encoding="utf-8"),
            "PLAYER_SAVE_DATA_DO_NOT_DELETE",
        )
        self.assertEqual(user_cfg_path.read_text(encoding="utf-8"), user_cfg_content)

        # Deploying enabled code mods later restores Doorstop cleanly
        res4 = deploy_mods(self.paths, mods2, state)
        self.assertTrue(res4.success)
        self.assertTrue(get_game_status(self.paths)["doorstop_enabled"])

    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=True)
    def test_deploy_refuses_mutation_when_game_running_and_writes_pending_ops(self, _mock_running) -> None:
        state = load_state(self.paths)
        state["enabled_mods"] = {"3817030666": True}
        save_state(self.paths, state)
        mods = scan_all_mods(self.paths, state=state, rules=self.rules)

        res = deploy_mods(self.paths, mods, state)
        self.assertFalse(res.success)
        self.assertTrue(res.game_running)
        self.assertTrue(res.pending_written)
        pending_file = self.ws.manager_data_dir / "pending_ops.json"
        self.assertTrue(pending_file.is_file())
        pending_data = json.loads(pending_file.read_text(encoding="utf-8"))
        self.assertEqual(pending_data["reason"], "game_running")
        self.assertTrue(len(pending_data["operations"]) >= 1)
        self.assertFalse((self.ws.game_dir / "BepInEx" / "plugins" / "A1IndexTTSMod").exists())

    def test_profiles_lifecycle_and_bepinex_log_reader(self) -> None:
        # Built-in profile exists and cannot be deleted
        profiles = list_profiles(self.paths)
        names = [p.name for p in profiles]
        self.assertIn("纯净原版", names)
        del_builtin = delete_profile(self.paths, "纯净原版")
        self.assertFalse(del_builtin["success"])

        # Save, apply, and delete custom profile
        saved = save_profile(self.paths, "修仙高配方案", ["3817030666", "3821078180"])
        self.assertEqual(saved.name, "修仙高配方案")
        applied = apply_profile(self.paths, "修仙高配方案")
        self.assertTrue(applied["enabled_mods"]["3817030666"])
        self.assertTrue(applied["enabled_mods"]["3821078180"])

        # Applying 纯净原版 disables previously enabled mods AND pre-existing installed plugins
        pre_dir = self.ws.game_dir / "BepInEx" / "plugins" / "PreExistingMod"
        pre_dir.mkdir(parents=True, exist_ok=True)
        (pre_dir / "PreExistingMod.dll").write_bytes(b"FAKE-PREEXISTING-DLL")

        applied_vanilla = apply_profile(self.paths, "纯净原版")
        self.assertFalse(applied_vanilla["enabled_mods"]["3817030666"])
        self.assertFalse(applied_vanilla["enabled_mods"]["3821078180"])
        mods_after_vanilla = self._by_id(scan_all_mods(self.paths, state=applied_vanilla, rules=self.rules))
        self.assertIn("installed:PreExistingMod", mods_after_vanilla)
        self.assertFalse(
            mods_after_vanilla["installed:PreExistingMod"].enabled,
            "Applying 纯净原版 must disable pre-existing installed plugins even if not previously in enabled_mods",
        )

        del_custom = delete_profile(self.paths, "修仙高配方案")
        self.assertTrue(del_custom["success"])

        # RimPy-style pure-JSON Workshop Rules DB hot-override (ignores dirs with binaries)
        ws_rules_dir = self.ws.workshop_dir / "3999999999"
        ws_rules_dir.mkdir(parents=True, exist_ok=True)
        (ws_rules_dir / "rules.json").write_text(
            json.dumps(
                {
                    "schema": "fanchen_mm_rules_v1",
                    "version": "2099.01.01.1",
                    "known_mods": {},
                    "shared_contracts": ["LocalModManager.Abstractions.dll"],
                }
            ),
            encoding="utf-8",
        )
        overridden = load_rules(paths=self.paths)
        self.assertEqual(overridden["version"], "2099.01.01.1")
        # Adding a binary to that dir must cause load_rules to reject it
        (ws_rules_dir / "evil.dll").write_bytes(b"MZ")
        rejected = load_rules(paths=self.paths)
        self.assertNotEqual(rejected["version"], "2099.01.01.1")

        # BepInEx LogOutput.log reader
        log_path = self.ws.game_dir / "BepInEx" / "LogOutput.log"
        log_path.parent.mkdir(parents=True, exist_ok=True)
        log_path.write_text(
            "\n".join(
                [
                    "[Message:   BepInEx] BepInEx 6.0.0-be.788 - WorldApart",
                    "[Info   :   BepInEx] Loading [A1IndexTTSMod 0.9.6]",
                    "[Info   :   BepInEx] Loading [BuWenFanChen 1.2.0]",
                    "[Warning:   BepInEx] Minor warning line",
                    "[Error  :   BepInEx] System.NullReferenceException: boom",
                ]
            ),
            encoding="utf-8",
        )
        parsed = read_bepinex_log(self.paths, max_lines=50)
        self.assertTrue(parsed["exists"])
        self.assertIn("6.0.0-be.788", parsed["bepinex_header"])
        self.assertEqual(len(parsed["loaded_plugins"]), 2)
        self.assertEqual(len(parsed["warnings"]), 1)
        self.assertEqual(len(parsed["errors"]), 1)


if __name__ == "__main__":
    unittest.main()
