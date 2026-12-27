"""v1.3.0 Comprehensive Regression, Cross-Language Parity & Live-Bridge Safety Test Suite.

Verifies all v1.3.0 pillars inside strictly isolated temp workspaces (ZERO host HKCU mutation):
1. Native WorldApart Unity PlayerPrefs registry sync (`MOD_ENABLED_ENTRIES_V2_h2913630511`,
   `MOD_ORDER_V1_h2735767082`, `MOD_DISABLED_PACKAGES_V1_h2297876066`) Python <-> C# parity,
   UTF-8 + NUL `REG_BINARY` payload verification via mock writer, temp/env safety guards,
   and automatic legacy self-heal (`mod.json.fanchen_disabled`, `spaces.fanchen_disabled`,
   `_fanchen_override`, `__FanChenMergedOverride`).
2. Four native UGC subtypes (`NpcAvatar`, `CineVideo`, `AssetOverride`, `TablePatch` + `affects_save`)
   and `Payload/` hybrid classification fix (`言灵 1.4.3` with empty-units `mod.json` -> `bepinex_payload`)
   in BOTH Python (`scanner.py`) and C# (`StandaloneModScanner.cs`).
3. Cross-provider AI `ainpc_custom.json` `extra_body` sanitization & domestic `disable_thinking`
   (DeepSeek/Doubao `thinking: {"type":"disabled"}`, Qwen `enable_thinking: false`, Gemini cleanup,
   `_examples` & `apiKey` preservation) across Python `config_sync.py`, REST `/api/ai/config`,
   and C# `StandaloneSaveAndAiService.cs`.
4. Backup restore Steam Cloud conflict guidance (`StorageV1/steam_autocloud.vdf`) in BOTH Python & C#.
5. `NativeGameBridgeService` offline safety + #300/#301 IL2CPP reflection contracts + `GetActiveDownloads()`
   offline safety + v1.3.0 desktop & in-game UI contracts (`_scrollPosByName`, `工坊页`, `下载中`,
   `按优先级一键应用全部角色`, `恢复官方默认`, `影响存档`, `ai-disable-thinking`).
"""

from __future__ import annotations

import json
import os
import re
import sys
import unittest
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    deploy_mods,
    load_manifest,
    load_state,
    save_state,
    scan_all_mods,
)
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.backups import create_backup, restore_backup
from fanchen_mm.config_sync import (
    detect_ai_provider,
    read_ainpc_custom,
    sanitize_ainpc_custom_for_provider,
    update_ainpc_custom,
    update_settings,
)
from fanchen_mm.deployer import (
    NATIVE_PREF_DISABLED_PACKAGES_KEY,
    NATIVE_PREF_ENABLED_ENTRIES_KEY,
    NATIVE_PREF_MOD_ORDER_KEY,
    NATIVE_REGISTRY_SUBKEY,
    build_native_mod_registry_prefs,
    sync_native_mod_registry_prefs,
)
from fanchen_mm.server import create_app
from tests.fixtures import SyntheticWorkspace
from tests.test_v110_features import INGAME_DLL, MOCK_TEST_API_KEY, _run_csharp_harness
from tests.test_v2_workshop_and_standalone import INGAME_SRC_DIR


def _make_paths(ws: SyntheticWorkspace) -> AppPaths:
    return AppPaths(
        steam_root=ws.steam_root,
        game_dir=ws.game_dir,
        workshop_dir=ws.workshop_dir,
        appdata_dir=ws.appdata_dir,
        manager_data_dir=ws.manager_data_dir,
    )


def _http_json(url: str, method: str = "GET", payload: dict[str, Any] | None = None) -> tuple[int, dict[str, Any]]:
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=15) as resp:
        return resp.status, json.loads(resp.read().decode("utf-8"))


class TestV130Features(unittest.TestCase):
    def setUp(self) -> None:
        self._prev_reg_env = os.environ.get("FANCHEN_DISABLE_REGISTRY_WRITE")
        os.environ["FANCHEN_DISABLE_REGISTRY_WRITE"] = "1"

    def tearDown(self) -> None:
        if self._prev_reg_env is None:
            os.environ.pop("FANCHEN_DISABLE_REGISTRY_WRITE", None)
        else:
            os.environ["FANCHEN_DISABLE_REGISTRY_WRITE"] = self._prev_reg_env

    # ------------------------------------------------------------------
    # 1. Native Unity PlayerPrefs Registry Sync Parity + Legacy Self-Heal
    # ------------------------------------------------------------------
    def test_01_native_registry_prefs_python_csharp_parity_and_legacy_self_heal(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)

            # Stamp deterministic modId values into both overlapping Workshop UGC packs + add a 3rd disabled pack
            pack_a = ws.workshop_dir / "3800000001"
            pack_b = ws.workshop_dir / "3800000002"
            pack_c = ws.workshop_dir / "3800000003"

            (pack_a / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_alpha_001",
                        "title": "林月柔绝美立绘包",
                        "author": "画师甲",
                        "version": "1.0.0",
                        "units": [
                            {
                                "id": "spaces.10005.npc_100000",
                                "kind": "NpcAvatar",
                                "targetNpcId": 100000,
                                "rootDir": "spaces/10005/npc_100000",
                            },
                            {
                                "id": "spaces.10006.npc_200001",
                                "kind": "NpcAvatar",
                                "targetNpcId": 200001,
                                "rootDir": "spaces/10006/npc_200001",
                            },
                        ],
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )
            (pack_b / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_beta_002",
                        "title": "全门派国风重绘合集",
                        "author": "画师乙",
                        "version": "1.2.0",
                        "units": [
                            {
                                "id": "spaces.10005.npc_100000",
                                "kind": "NpcAvatar",
                                "targetNpcId": 100000,
                                "rootDir": "spaces/10005/npc_100000",
                            }
                        ],
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )
            # Pre-seed legacy v1.2 disabled artifacts on pack_c + legacy _fanchen_override & __FanChenMergedOverride
            (pack_c / "spaces.fanchen_disabled" / "10005" / "npc_100002").mkdir(parents=True, exist_ok=True)
            (pack_c / "spaces.fanchen_disabled" / "10005" / "npc_100002" / "portrait.png").write_bytes(b"PNG_C")
            (pack_c / "mod.json.fanchen_disabled").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_gamma_003",
                        "title": "旧版停用外观包",
                        "author": "画师丙",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            legacy_ov_1 = ws.appdata_dir / "Mods" / "_fanchen_override"
            legacy_ov_2 = ws.appdata_dir / "Mods" / "__FanChenMergedOverride"
            legacy_ov_1.mkdir(parents=True, exist_ok=True)
            legacy_ov_2.mkdir(parents=True, exist_ok=True)
            (legacy_ov_1 / "mod.json").write_text('{"name":"legacy"}', encoding="utf-8")
            (legacy_ov_2 / "mod.json").write_text('{"name":"legacy2"}', encoding="utf-8")

            state = load_state(paths)
            state["enabled_mods"]["3800000001"] = True
            state["enabled_mods"]["3800000002"] = True
            state["enabled_mods"]["3800000003"] = False
            state["ugc_priority"] = ["3800000002", "3800000001"]
            state["ugc_winners"] = {"spaces/10005/npc_100000": "3800000001"}
            save_state(paths, state)

            # Deploy in Python (must auto-heal pack_c's mod.json & spaces/, delete legacy override dirs,
            # and NEVER rename pack_c's mod.json even though pack_c is disabled!)
            mods = scan_all_mods(paths, state=state)
            res = deploy_mods(paths, mods, state, install_bepinex_if_missing=False)
            self.assertTrue(res.success, f"Python deploy_mods failed: {res.errors}")
            self.assertFalse(legacy_ov_1.exists(), "_fanchen_override must be auto-cleaned on deploy")
            self.assertFalse(legacy_ov_2.exists(), "__FanChenMergedOverride must be auto-cleaned on deploy")
            self.assertTrue((pack_c / "mod.json").is_file(), "Legacy mod.json.fanchen_disabled must be self-healed")
            self.assertFalse((pack_c / "mod.json.fanchen_disabled").exists())
            self.assertTrue((pack_c / "spaces" / "10005" / "npc_100002" / "portrait.png").is_file())
            self.assertFalse((pack_c / "spaces.fanchen_disabled").exists())

            # Re-scan after self-heal so pack_c has clean native_mod_id and compute Python registry prefs
            mods_after = scan_all_mods(paths, state=state)
            py_prefs = build_native_mod_registry_prefs(mods_after, state)

            self.assertEqual(py_prefs["subkey"], NATIVE_REGISTRY_SUBKEY)
            self.assertEqual(
                py_prefs["values"][NATIVE_PREF_ENABLED_ENTRIES_KEY],
                "ugcpub_alpha_001:spaces.10005.npc_100000#100000\n"
                "ugcpub_alpha_001:spaces.10006.npc_200001#200001",
            )
            self.assertEqual(
                py_prefs["values"][NATIVE_PREF_MOD_ORDER_KEY],
                "ugcpub_beta_002\nugcpub_alpha_001\nugcpub_gamma_003",
            )
            self.assertEqual(
                py_prefs["values"][NATIVE_PREF_DISABLED_PACKAGES_KEY],
                "ugcpub_gamma_003",
            )

            # Verify mock registry_writer receives exact UTF-8 + NUL REG_BINARY bytes & env/temp guards skip real HKCU
            captured: dict[str, Any] = {}

            def _mock_writer(subkey: str, binary_map: dict[str, bytes]) -> None:
                captured["subkey"] = subkey
                captured["binary_map"] = dict(binary_map)

            sync_res = sync_native_mod_registry_prefs(py_prefs, paths=paths, registry_writer=_mock_writer)
            self.assertTrue(sync_res["ok"] and sync_res["written"])
            self.assertEqual(captured["subkey"], NATIVE_REGISTRY_SUBKEY)
            for key_name in (
                NATIVE_PREF_ENABLED_ENTRIES_KEY,
                NATIVE_PREF_MOD_ORDER_KEY,
                NATIVE_PREF_DISABLED_PACKAGES_KEY,
            ):
                raw_b = captured["binary_map"][key_name]
                self.assertTrue(raw_b.endswith(b"\x00"), f"{key_name} must end with NUL byte for Unity PlayerPrefs")
                self.assertEqual(raw_b[:-1].decode("utf-8"), py_prefs["values"][key_name])

            # Without mock writer, temp workspace guard or FANCHEN_DISABLE_REGISTRY_WRITE must skip real HKCU write
            guard_res = sync_native_mod_registry_prefs(py_prefs, paths=paths)
            self.assertTrue(guard_res["ok"])
            self.assertFalse(guard_res["written"])
            self.assertIn(guard_res["skipped_reason"], ("disabled_by_env", "temp_workspace_guard"))

            manifest = load_manifest(paths)
            self.assertIn("native_ugc_registry_prefs", manifest)

            # Now verify C# StandaloneFullDeployer produces 100% byte-identical 3 PlayerPrefs values,
            # respects ShouldWriteRealHostRegistry == false, and also self-heals legacy folders/renames!
            legacy_ov_1.mkdir(parents=True, exist_ok=True)
            (legacy_ov_1 / "mod.json").write_text('{"name":"legacy_cs"}', encoding="utf-8")
            os.replace(pack_c / "mod.json", pack_c / "mod.json.fanchen_disabled")

            program_cs = r"""using System;
using System.IO;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_PREFS_ASSERT: " + msg); }

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string managerDataDir = args[3];
string expEnabled = args[4];
string expOrder = args[5];
string expDisabled = args[6];

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, managerRoot: null, managerDataDir: managerDataDir);
Assert(!StandaloneFullDeployer.ShouldWriteRealHostRegistry(paths), "ShouldWriteRealHostRegistry must be FALSE in temp workspace/test env!");

// Verify DeployMods self-heals legacy mod.json.fanchen_disabled and removes _fanchen_override
var deployRes = StandaloneFullDeployer.DeployMods(paths, stateObj: null, rules: null, installBepInExIfMissing: false);
Assert(deployRes.Success, "C# DeployMods failed: " + deployRes.Message);
Assert(!Directory.Exists(Path.Combine(appDataDir, "Mods", "_fanchen_override")), "C# deploy must remove _fanchen_override");
Assert(File.Exists(Path.Combine(workshopDir, "3800000003", "mod.json")), "C# deploy must self-heal mod.json.fanchen_disabled");
Assert(!File.Exists(Path.Combine(workshopDir, "3800000003", "mod.json.fanchen_disabled")), "C# deploy must never re-rename mod.json");

var rules = StandaloneNpcAndRulesDb.Load(paths);
JsonObject state = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath) ?? new JsonObject();
var mods = StandaloneModScanner.ScanAllMods(paths, state, rules);
NativeRegistryPrefsPayload payload = StandaloneFullDeployer.BuildNativeRegistryPrefsPayload(mods, state);

Assert(payload.EnabledEntriesText == expEnabled, $"EnabledEntriesV2 mismatch!\nCS: [{payload.EnabledEntriesText}]\nPY: [{expEnabled}]");
Assert(payload.ModOrderText == "ugcpub_beta_002\nugcpub_alpha_001", $"ModOrderV1 enabled order mismatch!\nCS: [{payload.ModOrderText}]");
Assert(expOrder.StartsWith(payload.ModOrderText, StringComparison.Ordinal), $"PY ModOrderV1 must start with CS enabled order!\nCS: [{payload.ModOrderText}]\nPY: [{expOrder}]");
Assert(payload.DisabledPackagesText == expDisabled, $"DisabledPackagesV1 mismatch!\nCS: [{payload.DisabledPackagesText}]\nPY: [{expDisabled}]");

// Verify TrySyncNativeRegistryPrefsToWindows refuses when allowRegistryWrite=false or env disabled
bool wrote = StandaloneFullDeployer.TrySyncNativeRegistryPrefsToWindows(payload, out string syncMsg, allowRegistryWrite: false);
Assert(!wrote, "TrySyncNativeRegistryPrefsToWindows must return false when allowRegistryWrite=false: " + syncMsg);

Console.WriteLine("CS_V130_NATIVE_REGISTRY_PARITY_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    py_prefs["values"][NATIVE_PREF_ENABLED_ENTRIES_KEY],
                    py_prefs["values"][NATIVE_PREF_MOD_ORDER_KEY],
                    py_prefs["values"][NATIVE_PREF_DISABLED_PACKAGES_KEY],
                ],
                project_name="V130RegistryParityHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# parity harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V130_NATIVE_REGISTRY_PARITY_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 2. Four Native UGC Subtypes + affects_save + Payload/ Hybrid Fix (言灵 1.4.3)
    # ------------------------------------------------------------------
    def test_02_four_ugc_subtypes_affects_save_and_payload_hybrid_classification(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)

            # 1) 言灵 1.4.3 hybrid: root mod.json (units: []) + Payload/YanLing/YanLing.dll (NO spaces/cine/assets/tables)
            yanling = ws.workshop_dir / "3899001430"
            (yanling / "Payload" / "YanLing").mkdir(parents=True, exist_ok=True)
            (yanling / "Payload" / "YanLing" / "YanLing.dll").write_bytes(b"MZ" + b"\x00" * 64)
            (yanling / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_yanling_143",
                        "title": "言灵 1.4.3",
                        "author": "政洛",
                        "version": "1.4.3",
                        "units": [],
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # 2) CineVideo native UGC pack
            cine_pack = ws.workshop_dir / "3899002001"
            (cine_pack / "cine" / "opening").mkdir(parents=True, exist_ok=True)
            (cine_pack / "cine" / "opening" / "intro.mp4").write_bytes(b"FAKE_MP4")
            (cine_pack / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_cine_001",
                        "title": "片头动画重制",
                        "author": "影像师",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # 3) AssetOverride native UGC pack
            asset_pack = ws.workshop_dir / "3899002002"
            (asset_pack / "assets" / "ui").mkdir(parents=True, exist_ok=True)
            (asset_pack / "assets" / "ui" / "title_bg.png").write_bytes(b"FAKE_PNG")
            (asset_pack / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_asset_002",
                        "title": "水墨界面贴图替换",
                        "author": "美术师",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # 4) TablePatch native UGC pack (MUST set affects_save=True!)
            table_pack = ws.workshop_dir / "3899002003"
            (table_pack / "tables").mkdir(parents=True, exist_ok=True)
            (table_pack / "tables" / "items_patch.json").write_text('{"items":[]}', encoding="utf-8")
            (table_pack / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_table_003",
                        "title": "灵石掉率配表扩展",
                        "author": "策划师",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # Python scan verification
            py_mods = {m.id: m for m in scan_all_mods(paths)}

            yl = py_mods["3899001430"]
            self.assertEqual(yl.mod_type, "bepinex_payload", "言灵 1.4.3 hybrid MUST classify as bepinex_payload!")
            self.assertEqual(yl.author, "政洛")
            self.assertFalse(yl.affects_save)

            av = py_mods["3800000001"]
            self.assertEqual(av.mod_type, "native_ugc")
            self.assertIn("NpcAvatar", av.ugc_subtypes)
            self.assertFalse(av.affects_save)

            cv = py_mods["3899002001"]
            self.assertEqual(cv.mod_type, "native_ugc")
            self.assertIn("CineVideo", cv.ugc_subtypes)
            self.assertEqual(cv.native_mod_id, "ugcpub_cine_001")
            self.assertFalse(cv.affects_save)

            ao = py_mods["3899002002"]
            self.assertEqual(ao.mod_type, "native_ugc")
            self.assertIn("AssetOverride", ao.ugc_subtypes)
            self.assertEqual(ao.native_mod_id, "ugcpub_asset_002")
            self.assertFalse(ao.affects_save)

            tp = py_mods["3899002003"]
            self.assertEqual(tp.mod_type, "native_ugc")
            self.assertIn("TablePatch", tp.ugc_subtypes)
            self.assertEqual(tp.native_mod_id, "ugcpub_table_003")
            self.assertTrue(tp.affects_save, "TablePatch UGC pack MUST set affects_save=True")

            # C# StandaloneModScanner parity verification
            program_cs = r"""using System;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_SCAN_ASSERT: " + msg); }

var paths = StandalonePaths.FromGameRoot(args[0], args[2], args[1], managerRoot: null, managerDataDir: args[3]);
var rules = StandaloneNpcAndRulesDb.Load(paths);
var state = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath) ?? new JsonObject();
var mods = StandaloneModScanner.ScanAllMods(paths, state, rules).ToDictionary(m => m.Id, StringComparer.Ordinal);

var yl = mods["3899001430"];
Assert(yl.ModType == "bepinex_payload", "C# YanLing hybrid must be bepinex_payload, got: " + yl.ModType);
Assert(yl.PluginDirs.Contains("YanLing"), "C# YanLing must discover Payload/YanLing plugin dir");
Assert(!yl.AffectsSave, "C# YanLing must not set AffectsSave");

var av = mods["3800000001"];
Assert(av.ModType == "native_ugc" && av.UgcSubtypes.Contains("NpcAvatar") && !av.AffectsSave, "C# NpcAvatar check failed");

var cv = mods["3899002001"];
Assert(cv.ModType == "native_ugc" && cv.UgcSubtypes.Contains("CineVideo") && cv.NativeModId == "ugcpub_cine_001" && !cv.AffectsSave, "C# CineVideo check failed");

var ao = mods["3899002002"];
Assert(ao.ModType == "native_ugc" && ao.UgcSubtypes.Contains("AssetOverride") && ao.NativeModId == "ugcpub_asset_002" && !ao.AffectsSave, "C# AssetOverride check failed");

var tp = mods["3899002003"];
Assert(tp.ModType == "native_ugc" && tp.UgcSubtypes.Contains("TablePatch") && tp.NativeModId == "ugcpub_table_003" && tp.AffectsSave, "C# TablePatch AffectsSave check failed");

Console.WriteLine("CS_V130_FOUR_UGC_SUBTYPES_AND_YANLING_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                project_name="V130ScanSubtypesHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# scan harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V130_FOUR_UGC_SUBTYPES_AND_YANLING_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 3. Cross-Provider AI Sanitization & Domestic disable_thinking (Python + REST + C#)
    # ------------------------------------------------------------------
    def test_03_ai_cross_provider_sanitization_and_domestic_disable_thinking(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)

            # Verify provider detection helper
            self.assertEqual(detect_ai_provider("https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-neon"), "gemini")
            self.assertEqual(detect_ai_provider("https://api.deepseek.com/v1", "deepseek-chat"), "deepseek")
            self.assertEqual(detect_ai_provider("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-flash"), "qwen")
            self.assertEqual(detect_ai_provider("https://ark.cn-beijing.volces.com/api/v3", "doubao-seed-2.1-turbo"), "doubao")

            # Seed initial Gemini config with reasoning_effort + custom user extra_body key + _examples + apiKey
            (ws.appdata_dir / "settings.json").write_text(
                json.dumps(
                    {
                        "audioVolume": 0.75,
                        "ainpc": {
                            "mode": 1,
                            "url": "https://generativelanguage.googleapis.com/v1beta/openai",
                            "apiKey": MOCK_TEST_API_KEY,
                            "model": "gemini-4-hydrogen",
                            "contextSize": 65536,
                        },
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )
            (ws.appdata_dir / "ainpc_custom.json").write_text(
                json.dumps(
                    {
                        "_examples": {"note": "preserve_me_v130"},
                        "extra_body": {
                            "reasoning_effort": "low",
                            "user_custom_flag": True,
                        },
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # 1) Python direct: Gemini -> DeepSeek + disable_thinking=True
            update_settings(paths, url="https://api.deepseek.com/v1", model="deepseek-chat")
            custom_after_ds = update_ainpc_custom(paths, disable_thinking=True)
            self.assertNotIn("reasoning_effort", custom_after_ds["extra_body"])
            self.assertEqual(custom_after_ds["extra_body"].get("thinking"), {"type": "disabled"})
            self.assertNotIn("enable_thinking", custom_after_ds["extra_body"])
            self.assertTrue(custom_after_ds["extra_body"].get("user_custom_flag"))
            self.assertTrue(custom_after_ds["disable_thinking"])
            self.assertTrue(custom_after_ds["has_examples"])

            # Verify apiKey & unrelated audioVolume preserved on disk
            raw_settings = json.loads((ws.appdata_dir / "settings.json").read_text(encoding="utf-8"))
            self.assertEqual(raw_settings["ainpc"]["apiKey"], MOCK_TEST_API_KEY)
            self.assertEqual(raw_settings["audioVolume"], 0.75)

            # 2) Switch to Qwen + disable_thinking=True -> strips thinking, sets enable_thinking=False
            update_settings(paths, url="https://dashscope.aliyuncs.com/compatible-mode/v1", model="qwen3.8-flash")
            custom_after_qwen = update_ainpc_custom(paths, disable_thinking=True)
            self.assertNotIn("thinking", custom_after_qwen["extra_body"])
            self.assertIs(custom_after_qwen["extra_body"].get("enable_thinking"), False)
            self.assertTrue(custom_after_qwen["disable_thinking"])

            # 3) Switch back to Gemini -> sanitize_ainpc_custom_for_provider strips thinking & enable_thinking
            update_settings(
                paths,
                url="https://generativelanguage.googleapis.com/v1beta/openai",
                model="gemini-4-neon",
            )
            sanitize_ainpc_custom_for_provider(paths, "gemini")
            custom_after_gem = read_ainpc_custom(paths)
            self.assertNotIn("thinking", custom_after_gem["extra_body"])
            self.assertNotIn("enable_thinking", custom_after_gem["extra_body"])
            self.assertFalse(custom_after_gem["disable_thinking"])
            self.assertTrue(custom_after_gem["extra_body"].get("user_custom_flag"))

            # 4) Live REST POST /api/ai/config round-trip (provider + disable_thinking on -> off)
            gateway = LocalAIGateway(host="127.0.0.1", port=0)
            srv = create_app(paths=paths, gateway=gateway, host="127.0.0.1", port=0)
            srv.start_in_background()
            try:
                base_url = f"http://127.0.0.1:{srv.server_port}"
                st1, body1 = _http_json(
                    f"{base_url}/api/ai/config",
                    method="POST",
                    payload={
                        "url": "https://api.deepseek.com/v1",
                        "model": "deepseek-chat",
                        "provider": "deepseek",
                        "disable_thinking": True,
                    },
                )
                self.assertEqual(st1, 200)
                self.assertTrue(body1.get("ok"))
                eb1 = body1["ainpc_custom"]["extra_body"]
                self.assertEqual(eb1.get("thinking"), {"type": "disabled"})
                self.assertNotIn("reasoning_effort", eb1)
                self.assertTrue(body1["ainpc_custom"]["disable_thinking"])

                st2, body2 = _http_json(
                    f"{base_url}/api/ai/config",
                    method="POST",
                    payload={
                        "disable_thinking": False,
                    },
                )
                self.assertEqual(st2, 200)
                eb2 = body2["ainpc_custom"]["extra_body"]
                self.assertNotIn("thinking", eb2)
                self.assertNotIn("enable_thinking", eb2)
                self.assertFalse(body2["ainpc_custom"]["disable_thinking"])
                self.assertTrue(eb2.get("user_custom_flag"))
            finally:
                srv.stop()

            # 5) C# StandaloneSaveAndAiService parity verification
            program_cs = r"""using System;
using System.IO;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_AI_ASSERT: " + msg); }

var paths = StandalonePaths.FromGameRoot(args[0], args[2], args[1], managerRoot: null, managerDataDir: args[3]);

// 1) Set Gemini with reasoning_effort="low"
var sGem = StandaloneSaveAndAiService.UpdateAiSettings(
    paths,
    url: "https://generativelanguage.googleapis.com/v1beta/openai",
    model: "gemini-4-hydrogen",
    reasoningEffort: "low");
Assert(sGem.ReasoningEffort == "low" && !sGem.DisableThinking, "Gemini reasoning_effort setup failed");

// 2) Switch to DeepSeek + disableThinking=true -> strips reasoning_effort, writes thinking={type:disabled}
var sDs = StandaloneSaveAndAiService.UpdateAiSettings(
    paths,
    url: "https://api.deepseek.com/v1",
    model: "deepseek-chat",
    disableThinking: true);
Assert(sDs.DisableThinking && string.IsNullOrEmpty(sDs.ReasoningEffort), "DeepSeek disableThinking failed");
JsonObject cDs = StandaloneJsonHelper.TryParseJsonObjectFile(Path.Combine(args[2], "ainpc_custom.json"))!;
Assert(cDs["_examples"] != null, "C# must preserve _examples");
JsonObject ebDs = (JsonObject)cDs["extra_body"]!;
Assert(ebDs["reasoning_effort"] == null, "C# must strip reasoning_effort on DeepSeek");
Assert(ebDs["thinking"]?["type"]?.GetValue<string>() == "disabled", "C# DeepSeek must set thinking.type=disabled");
Assert(ebDs["enable_thinking"] == null, "C# DeepSeek must not set enable_thinking");
Assert(ebDs["user_custom_flag"]?.GetValue<bool>() == true, "C# must preserve unrelated user extra_body keys");

// 3) Switch to Qwen + disableThinking=true -> strips thinking, writes enable_thinking=false
var sQw = StandaloneSaveAndAiService.UpdateAiSettings(
    paths,
    url: "https://dashscope.aliyuncs.com/compatible-mode/v1",
    model: "qwen3.8-flash",
    disableThinking: true);
Assert(sQw.DisableThinking, "Qwen disableThinking failed");
JsonObject cQw = StandaloneJsonHelper.TryParseJsonObjectFile(Path.Combine(args[2], "ainpc_custom.json"))!;
JsonObject ebQw = (JsonObject)cQw["extra_body"]!;
Assert(ebQw["thinking"] == null, "C# Qwen must strip thinking");
Assert(ebQw["enable_thinking"]?.GetValue<bool>() == false, "C# Qwen must set enable_thinking=false");

// 4) Switch back to Gemini -> strips both thinking & enable_thinking
var sGem2 = StandaloneSaveAndAiService.UpdateAiSettings(
    paths,
    url: "https://generativelanguage.googleapis.com/v1beta/openai",
    model: "gemini-4-neon");
Assert(!sGem2.DisableThinking, "Gemini switch should clear DisableThinking");
JsonObject cGem2 = StandaloneJsonHelper.TryParseJsonObjectFile(Path.Combine(args[2], "ainpc_custom.json"))!;
JsonObject ebGem2 = (JsonObject)cGem2["extra_body"]!;
Assert(ebGem2["thinking"] == null && ebGem2["enable_thinking"] == null, "C# Gemini switch must strip thinking & enable_thinking");

// 5) Toggle disableThinking=false on DeepSeek -> removes thinking cleanly
StandaloneSaveAndAiService.UpdateAiSettings(
    paths,
    url: "https://api.deepseek.com/v1",
    model: "deepseek-chat",
    disableThinking: true);
var sDsOff = StandaloneSaveAndAiService.UpdateAiSettings(paths, disableThinking: false);
Assert(!sDsOff.DisableThinking, "disableThinking=false should clear flag");
JsonObject cOff = StandaloneJsonHelper.TryParseJsonObjectFile(Path.Combine(args[2], "ainpc_custom.json"))!;
JsonObject ebOff = (JsonObject)cOff["extra_body"]!;
Assert(ebOff["thinking"] == null && ebOff["enable_thinking"] == null, "disableThinking=false must remove thinking keys");
Assert(ebOff["user_custom_flag"]?.GetValue<bool>() == true, "disableThinking=false must preserve user_custom_flag");

Console.WriteLine("CS_V130_AI_SANITIZATION_AND_DISABLE_THINKING_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                project_name="V130AiSanitizationHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# AI harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V130_AI_SANITIZATION_AND_DISABLE_THINKING_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 4. Backup Restore Steam Cloud Conflict Warning (Python + C#)
    # ------------------------------------------------------------------
    def test_04_backup_restore_steam_cloud_conflict_warning(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)
            sv1 = ws.appdata_dir / "StorageV1"
            sv1.mkdir(parents=True, exist_ok=True)
            (sv1 / "slot_01.sav").write_text("SAVE_V1", encoding="utf-8")

            # First: without steam_autocloud.vdf -> no false positive
            bk_no_cloud = create_backup(paths, note="no_cloud_snap")
            self.assertTrue(bk_no_cloud["ok"])
            res_no_cloud = restore_backup(paths, bk_no_cloud["backup"]["id"], create_safety_snapshot=False)
            self.assertTrue(res_no_cloud["ok"])
            self.assertFalse(res_no_cloud["steam_cloud_detected"])
            self.assertNotIn("云存档冲突", res_no_cloud["message"])

            # Second: seed StorageV1/steam_autocloud.vdf -> both Python & C# must surface Steam Cloud guidance!
            (sv1 / "steam_autocloud.vdf").write_text('"steam_autocloud"\n{\n\t"accountid"\t"0"\n}\n', encoding="utf-8")
            bk_cloud = create_backup(paths, note="with_cloud_snap")
            self.assertTrue(bk_cloud["ok"])
            bk_id = bk_cloud["backup"]["id"]

            res_cloud = restore_backup(paths, bk_id, create_safety_snapshot=False)
            self.assertTrue(res_cloud["ok"])
            self.assertTrue(res_cloud["steam_cloud_detected"])
            self.assertIn("云存档冲突", res_cloud["message"])
            self.assertIn("上传本地文件", res_cloud["message"])

            program_cs = r"""using System;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_CLOUD_ASSERT: " + msg); }

var paths = StandalonePaths.FromGameRoot(args[0], args[2], args[1], managerRoot: null, managerDataDir: args[3]);
string bkId = args[4];
var res = StandaloneSaveAndAiService.RestoreBackup(paths, bkId, createSafetySnapshot: false, requireGameClosed: false);
Assert(res.Ok, "C# RestoreBackup failed: " + res.Message);
Assert(res.Message.Contains("云存档冲突", StringComparison.Ordinal), "C# RestoreBackup missing 云存档冲突 hint: " + res.Message);
Assert(res.Message.Contains("上传本地文件", StringComparison.Ordinal), "C# RestoreBackup missing 上传本地文件 hint: " + res.Message);
Console.WriteLine("CS_V130_STEAM_CLOUD_WARNING_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir), bk_id],
                project_name="V130SteamCloudHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# cloud warning harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V130_STEAM_CLOUD_WARNING_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 5. NativeGameBridgeService Offline Safety, #300/#301 IL2CPP Contracts & v1.3.0 UI Contracts
    # ------------------------------------------------------------------
    def test_05_native_game_bridge_offline_safety_and_v130_ui_enhancements(self) -> None:
        # 5A. Runtime C# x64 test referencing real FanChenModManager.InGame.dll outside WorldApart.exe
        program_cs = r"""using System;
using System.Collections.Generic;
using FanChenModManager.InGame.Services;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_BRIDGE_ASSERT: " + msg); }

// Verify all NativeGameBridgeService live methods degrade safely with zero exceptions in pure offline CLR
Assert(!NativeGameBridgeService.IsNativeModRegistryAvailable(), "Offline CLR must report ModRegistry unavailable");
Assert(!NativeGameBridgeService.IsSettingsManagerAvailable(), "Offline CLR must report SettingsManager unavailable");
var activeMap = NativeGameBridgeService.GetActiveAvatarsByNpcId();
Assert(activeMap != null && activeMap.Count == 0, "Offline GetActiveAvatarsByNpcId must safely return empty dict");

bool applyOne = NativeGameBridgeService.ApplyNpcAvatarSelectionLive(3800000001UL, "ugcpub_alpha_001", "spaces/10005/npc_100000", 100000, out string d1);
Assert(!applyOne && !string.IsNullOrWhiteSpace(d1), "Offline ApplyNpcAvatarSelectionLive must degrade gracefully");

bool clearOne = NativeGameBridgeService.ClearNpcAvatarToVanillaLive(100000, out string d2);
Assert(!clearOne && !string.IsNullOrWhiteSpace(d2), "Offline ClearNpcAvatarToVanillaLive must degrade gracefully");

bool applyAll = NativeGameBridgeService.ApplyAllPriorityAvatarsLive(
    new List<string> { "3800000001" },
    new Dictionary<string, string> { ["spaces/10005/npc_100000"] = "3800000001" },
    out int appliedCount,
    out string d3);
Assert(!applyAll && appliedCount == 0 && !string.IsNullOrWhiteSpace(d3), "Offline ApplyAllPriorityAvatarsLive must degrade gracefully");

bool togglePkg = NativeGameBridgeService.SetUgcPackageEnabledLive(3800000001UL, "ugcpub_alpha_001", false, out string d4);
Assert(!togglePkg && !string.IsNullOrWhiteSpace(d4), "Offline SetUgcPackageEnabledLive must degrade gracefully");

bool reloadAi = NativeGameBridgeService.ReloadGameAiSettingsLive(out string d5);
Assert(!reloadAi && !string.IsNullOrWhiteSpace(d5), "Offline ReloadGameAiSettingsLive must degrade gracefully");

var downloads = SteamWorkshopService.Instance.GetActiveDownloads();
Assert(downloads != null && downloads.Count == 0, "Offline GetActiveDownloads must safely return empty list");

Console.WriteLine("CS_V130_BRIDGE_AND_DOWNLOADS_OFFLINE_SAFE_OK");
"""
        proc = _run_csharp_harness(
            program_cs,
            [],
            reference_dll=INGAME_DLL,
            project_name="V130InGameBridgeHarness",
        )
        self.assertEqual(proc.returncode, 0, f"C# InGame bridge safety harness failed:\n{proc.stdout}\n{proc.stderr}")
        self.assertIn("CS_V130_BRIDGE_AND_DOWNLOADS_OFFLINE_SAFE_OK", proc.stdout)

        # 5B. Verify #300/#301 IL2CPP reflection fixes remain intact in NativeGameBridgeService.cs
        bridge_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "NativeGameBridgeService.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "BindingFlags.FlattenHierarchy",
            "cursor.BaseType",
            '"_packages", "Packages"',
            '"Item1"',
            '"Item2"',
            "Il2CppSystem.Collections.Generic.IEnumerable<string>",
            'unit.KindName.Equals("1"',
        ):
            self.assertIn(tok, bridge_cs, f"NativeGameBridgeService.cs missing critical IL2CPP fix token: {tok}")

        # 5C. Verify v1.3.0 in-game UI enhancements (#294/#296/#297 + live avatar/AI/table-patch cues)
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "_scrollPosByName",
            "按优先级一键应用全部角色",
            "恢复官方默认",
            "影响存档",
            "对话提速：关闭模型深度思考",
            "工坊页",
            "RequestItemDetails",
            "GetActiveDownloads",
            "下载中",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing v1.3.0 UX token: {tok}")

        # 5D. Verify v1.3.0 desktop Web UI tokens & zero stale _fanchen_override user copy
        index_html = (PROJECT_ROOT / "web" / "index.html").read_text(encoding="utf-8")
        app_js = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        self.assertIn('id="ai-disable-thinking"', index_html)
        self.assertNotIn("_fanchen_override", index_html, "web/index.html must not advertise legacy _fanchen_override")
        for tok in ("ai-disable-thinking", "影响存档", "disable_thinking"):
            self.assertIn(tok, app_js, f"web/app.js missing v1.3.0 token: {tok}")

    # ------------------------------------------------------------------
    # 6. Pure-Runtime Zip + 01-插件/*.dll (3848562250) + Smooth Scroll (0f) + SelfTest Guard
    # ------------------------------------------------------------------
    def test_06_pure_runtime_zip_subdir_direct_3848562250_scroll_sensitivity_and_selftest_guard(self) -> None:
        # 6A. Static contract for UguiFactory smooth wheel scroll (0f + UiMotionKit + VScrollbar) & DevVisualSelfTestDriver
        ugui_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "UguiFactory.cs").read_text(encoding="utf-8")
        self.assertIn("scroll.scrollSensitivity = 0f;", ugui_cs, "UguiFactory must set native scrollSensitivity = 0f for SmoothWheelScroller")
        self.assertNotIn("scroll.scrollSensitivity = 38f;", ugui_cs, "Old 38f scrollSensitivity must be retired")
        self.assertIn("UiMotionKit.RegisterScrollRect", ugui_cs, "UguiFactory must register ScrollRect with UiMotionKit")
        self.assertIn("VScrollbar", ugui_cs, "UguiFactory must create vertical scrollbar")
        self.assertIn("AddComponent<Scrollbar>()", ugui_cs, "UguiFactory must attach Scrollbar component")

        selftest_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Dev" / "DevVisualSelfTestDriver.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            'Environment.GetEnvironmentVariable("FANCHEN_UI_SELFTEST")',
            'Environment.GetEnvironmentVariable("FANCHEN_SELFTEST_OUT")',
            "selftest_report.json",
            "01_title_screen.png",
            "03_tab_installed_bottom_click.png",
            "09_tab_save_and_share.png",
            "Application.Quit()",
        ):
            self.assertIn(tok, selftest_cs, f"DevVisualSelfTestDriver.cs missing token: {tok}")

        # 6B. Python + C# end-to-end simulation of real 3848562250 layout:
        #   - Pure-runtime zips (BepInEx-runtime.zip with empty BepInEx/plugins/, unity-libs-2022.3.43.zip)
        #   - 01-插件/DualCultivationVideo.dll (+ .bak ignored!)
        #   - 02-素材模板/sample.mp4 (initialized once to <GameDir>/DualCultivationVideo/, never overwritten!)
        #   - 03-工具/helper.ps1 & 05-源码/Plugin.cs (must NEVER deploy into game_dir!)
        def _seed_3848562250(ws_dir: Path) -> Path:
            mod_dir = ws_dir / "3848562250"
            (mod_dir / "01-插件").mkdir(parents=True, exist_ok=True)
            (mod_dir / "01-插件" / "DualCultivationVideo.dll").write_bytes(b"MZ" + b"\x00" * 64)
            (mod_dir / "01-插件" / "DualCultivationVideo.dll.bak").write_bytes(b"OLD_BAK")
            (mod_dir / "02-素材模板").mkdir(parents=True, exist_ok=True)
            (mod_dir / "02-素材模板" / "default_clip.mp4").write_bytes(b"TEMPLATE_MP4_V1")
            (mod_dir / "03-工具").mkdir(parents=True, exist_ok=True)
            (mod_dir / "03-工具" / "install.ps1").write_text("Write-Host 'ignore'", encoding="utf-8")
            (mod_dir / "05-源码").mkdir(parents=True, exist_ok=True)
            (mod_dir / "05-源码" / "DualCultivationVideo.cs").write_text("// source", encoding="utf-8")
            (mod_dir / "一键安装.bat").write_text("@echo off\r\n", encoding="utf-8")

            with zipfile.ZipFile(mod_dir / "BepInEx-runtime.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("winhttp.dll", b"RUNTIME_WINHTTP")
                zf.writestr("BepInEx/core/BepInEx.Core.dll", b"RUNTIME_CORE")
                zf.writestr("BepInEx/plugins/", b"")
            with zipfile.ZipFile(mod_dir / "unity-libs-2022.3.43.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("UnityEngine.CoreModule.dll", b"UNITY_LIB")
            return mod_dir

        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)
            _seed_3848562250(ws.workshop_dir)

            # Python scan -> MUST classify as bepinex_direct (NOT bepinex_zip!)
            py_mods = {m.id: m for m in scan_all_mods(paths)}
            m_py = py_mods["3848562250"]
            self.assertEqual(m_py.mod_type, "bepinex_direct", f"Expected bepinex_direct, got {m_py.mod_type}")
            self.assertIn("DualCultivationVideo", m_py.plugin_dirs)
            self.assertTrue(any("DualCultivationVideo.dll" in d for d in m_py.dll_files))
            self.assertFalse(any(d.endswith(".bak") for d in m_py.dll_files))

            # Python deploy -> plugin DLL + first-time 02-素材模板 init, ZERO clutter, Deployed=True & Dirty=False
            state = load_state(paths)
            state["enabled_mods"]["3848562250"] = True
            save_state(paths, state)
            res = deploy_mods(paths, list(py_mods.values()), state, install_bepinex_if_missing=False)
            self.assertTrue(res.success, f"Python deploy failed: {res.errors}")

            deployed_dll = ws.game_dir / "BepInEx" / "plugins" / "DualCultivationVideo" / "DualCultivationVideo.dll"
            self.assertTrue(deployed_dll.is_file(), "Python must deploy 01-插件 DLL into BepInEx/plugins/<stem>/")
            self.assertFalse((ws.game_dir / "BepInEx" / "plugins" / "DualCultivationVideo" / "DualCultivationVideo.dll.bak").exists())
            self.assertFalse((ws.game_dir / "05-源码").exists())
            self.assertFalse((ws.game_dir / "03-工具").exists())
            self.assertFalse((ws.game_dir / "BepInEx-runtime.zip").exists())

            media_dir = ws.game_dir / "DualCultivationVideo"
            self.assertTrue((media_dir / "default_clip.mp4").is_file(), "Python must initialize 02-素材模板 once")

            # User customizes <GameDir>/DualCultivationVideo/ -> second deploy MUST NOT overwrite!
            (media_dir / "default_clip.mp4").write_bytes(b"PLAYER_CUSTOM_VIDEO")
            (media_dir / "player_extra.mp4").write_bytes(b"PLAYER_EXTRA")
            res2 = deploy_mods(paths, scan_all_mods(paths, state=state), state, install_bepinex_if_missing=False)
            self.assertTrue(res2.success)
            self.assertEqual((media_dir / "default_clip.mp4").read_bytes(), b"PLAYER_CUSTOM_VIDEO")
            self.assertTrue((media_dir / "player_extra.mp4").is_file())

            # Post-deploy scan must show deployed=True and dirty=False (fixing infinite pending-restart bug!)
            after_py = {m.id: m for m in scan_all_mods(paths, state=state)}["3848562250"]
            self.assertTrue(after_py.deployed)
            self.assertFalse(after_py.dirty)

        # C# StandaloneModScanner + StandaloneFullDeployer full parity on fresh isolated workspace
        with SyntheticWorkspace() as ws_cs:
            _seed_3848562250(ws_cs.workshop_dir)
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_3848562250_ASSERT: " + msg); }

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string managerDataDir = args[3];

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, managerRoot: null, managerDataDir: managerDataDir);
var rules = StandaloneNpcAndRulesDb.Load(paths);
var state = new JsonObject
{
    ["schema_version"] = 2,
    ["enabled_mods"] = new JsonObject { ["3848562250"] = true },
};
StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

var mods = StandaloneModScanner.ScanAllMods(paths, state, rules).ToDictionary(m => m.Id, StringComparer.Ordinal);
Assert(mods.ContainsKey("3848562250"), "3848562250 not discovered by C# scanner");
var m = mods["3848562250"];
Assert(m.ModType == "bepinex_direct", "C# must classify 3848562250 as bepinex_direct, got: " + m.ModType);
Assert(m.PluginDirs.Contains("DualCultivationVideo"), "C# PluginDirs missing DualCultivationVideo");
Assert(m.DllFiles.Any(d => d.EndsWith("DualCultivationVideo.dll", StringComparison.OrdinalIgnoreCase)), "C# DllFiles missing target DLL");
Assert(!m.DllFiles.Any(d => d.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)), "C# DllFiles must ignore .bak");

var dep1 = StandaloneFullDeployer.DeployMods(paths, state, rules, installBepInExIfMissing: false);
Assert(dep1.Success, "C# DeployMods failed: " + dep1.Message);
string dllPath = Path.Combine(gameDir, "BepInEx", "plugins", "DualCultivationVideo", "DualCultivationVideo.dll");
Assert(File.Exists(dllPath), "C# must deploy 01-插件 DLL to BepInEx/plugins/DualCultivationVideo/");
Assert(!Directory.Exists(Path.Combine(gameDir, "05-源码")), "C# must skip 05-源码/");
Assert(!Directory.Exists(Path.Combine(gameDir, "03-工具")), "C# must skip 03-工具/");
Assert(!File.Exists(Path.Combine(gameDir, "BepInEx-runtime.zip")), "C# must skip BepInEx-runtime.zip");

string mediaDir = Path.Combine(gameDir, "DualCultivationVideo");
string clipPath = Path.Combine(mediaDir, "default_clip.mp4");
Assert(File.Exists(clipPath), "C# must initialize 02-素材模板 -> <GameDir>/DualCultivationVideo/ on first deploy");

// Mutate player folder & redeploy -> MUST NOT overwrite player files!
File.WriteAllText(clipPath, "PLAYER_CUSTOM_CS");
var dep2 = StandaloneFullDeployer.DeployMods(paths, state, rules, installBepInExIfMissing: false);
Assert(dep2.Success, "C# second DeployMods failed: " + dep2.Message);
Assert(File.ReadAllText(clipPath) == "PLAYER_CUSTOM_CS", "C# redeploy must NEVER overwrite player media folder!");

// Post-deploy scan: Deployed=true && Dirty=false (root-cause fix for infinite pending restart)
var snap = StandaloneModScanner.ScanFullCatalogSnapshot(paths, state, rules);
var after = snap.Mods.First(x => x.Id == "3848562250");
Assert(after.Deployed && !after.Dirty, $"Expected Deployed=true && Dirty=false, got Deployed={after.Deployed}, Dirty={after.Dirty}");

Console.WriteLine("CS_3848562250_SUBDIR_DIRECT_AND_TEMPLATE_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws_cs.game_dir), str(ws_cs.workshop_dir), str(ws_cs.appdata_dir), str(ws_cs.manager_data_dir)],
                project_name="V130SubdirDirect3848562250Harness",
            )
            self.assertEqual(proc.returncode, 0, f"C# 3848562250 harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_3848562250_SUBDIR_DIRECT_AND_TEMPLATE_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 7. #319-#323: MOD_ENABLED_ENTRIES_V2 Strict npcId Dedup & Real-Game Polish Contracts
    # ------------------------------------------------------------------
    def test_07_native_registry_npcid_dedup_canonical_priority_and_319_ui_contracts(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)

            # Pack A (3800000001): has 3 variants of npc_100000, with _02 in an earlier spaceId (10001 < 10005)!
            pack_a = ws.workshop_dir / "3800000001"
            (pack_a / "spaces" / "10001" / "npc_100000_02").mkdir(parents=True, exist_ok=True)
            (pack_a / "spaces" / "10001" / "npc_100000_02" / "npc.json").write_text('{"name":"苏倾盏_变体2"}', encoding="utf-8")
            (pack_a / "spaces" / "10005" / "npc_100000_2").mkdir(parents=True, exist_ok=True)
            (pack_a / "spaces" / "10005" / "npc_100000_2" / "npc.json").write_text('{"name":"苏倾盏_变体3"}', encoding="utf-8")
            (pack_a / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_dedup_a",
                        "title": "苏倾盏多变体包A",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # Pack B (3800000002): also covers npc_100000 + npc_100000_02
            pack_b = ws.workshop_dir / "3800000002"
            (pack_b / "spaces" / "10005" / "npc_100000_02").mkdir(parents=True, exist_ok=True)
            (pack_b / "spaces" / "10005" / "npc_100000_02" / "npc.json").write_text('{"name":"苏倾盏B_变体"}', encoding="utf-8")
            (pack_b / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_dedup_b",
                        "title": "苏倾盏多变体包B",
                        "version": "1.0.0",
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )

            # Case 1: Priority order A > B -> MUST emit strictly ONE #100000 entry, preferring canonical spaces.10005.npc_100000!
            state_prio = load_state(paths)
            state_prio["enabled_mods"]["3800000001"] = True
            state_prio["enabled_mods"]["3800000002"] = True
            state_prio["ugc_priority"] = ["3800000001", "3800000002"]
            state_prio["ugc_winners"] = {}
            save_state(paths, state_prio)

            mods = scan_all_mods(paths, state=state_prio)
            prefs_prio = build_native_mod_registry_prefs(mods, state_prio)
            entries_prio = prefs_prio["enabled_entries"]
            npc100k_prio = [e for e in entries_prio if e.endswith("#100000")]
            self.assertEqual(
                npc100k_prio,
                ["ugcpub_dedup_a:spaces.10005.npc_100000#100000"],
                f"Expected single canonical #100000 entry for A, got: {npc100k_prio}",
            )

            # Case 2: Explicit ugc_winners targets variant slot on B -> STILL strictly ONE #100000 entry, for B canonical!
            state_win = dict(state_prio)
            state_win["ugc_winners"] = {"spaces/10005/npc_100000_02": "3800000002"}
            save_state(paths, state_win)

            prefs_win = build_native_mod_registry_prefs(mods, state_win)
            entries_win = prefs_win["enabled_entries"]
            npc100k_win = [e for e in entries_win if e.endswith("#100000")]
            self.assertEqual(
                npc100k_win,
                ["ugcpub_dedup_b:spaces.10005.npc_100000#100000"],
                f"Expected single canonical #100000 entry for B, got: {npc100k_win}",
            )

            # C# StandaloneFullDeployer + NativeGameBridgeService runtime verification (100% parity!)
            program_cs = r"""using System;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.InGame.Services;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_DEDUP_ASSERT: " + msg); }

var paths = StandalonePaths.FromGameRoot(args[0], args[2], args[1], managerRoot: null, managerDataDir: args[3]);
var rules = StandaloneNpcAndRulesDb.Load(paths);

// Case 1: Priority A > B
var statePrio = new JsonObject
{
    ["enabled_mods"] = new JsonObject { ["3800000001"] = true, ["3800000002"] = true },
    ["ugc_priority"] = new JsonArray { "3800000001", "3800000002" },
    ["ugc_winners"] = new JsonObject(),
};
var modsPrio = StandaloneModScanner.ScanAllMods(paths, statePrio, rules);
var payloadPrio = StandaloneFullDeployer.BuildNativeRegistryPrefsPayload(modsPrio, statePrio);
var prio100k = payloadPrio.EnabledEntriesV2.Where(e => e.EndsWith("#100000", StringComparison.Ordinal)).ToList();
Assert(prio100k.Count == 1 && prio100k[0] == "ugcpub_dedup_a:spaces.10005.npc_100000#100000",
    "C# Case 1 #100000 dedup mismatch: " + string.Join(", ", prio100k));

// Case 2: Explicit winner on variant slot of B
var stateWin = new JsonObject
{
    ["enabled_mods"] = new JsonObject { ["3800000001"] = true, ["3800000002"] = true },
    ["ugc_priority"] = new JsonArray { "3800000001", "3800000002" },
    ["ugc_winners"] = new JsonObject { ["spaces/10005/npc_100000_02"] = "3800000002" },
};
var payloadWin = StandaloneFullDeployer.BuildNativeRegistryPrefsPayload(modsPrio, stateWin);
var win100k = payloadWin.EnabledEntriesV2.Where(e => e.EndsWith("#100000", StringComparison.Ordinal)).ToList();
Assert(win100k.Count == 1 && win100k[0] == "ugcpub_dedup_b:spaces.10005.npc_100000#100000",
    "C# Case 2 #100000 dedup mismatch: " + string.Join(", ", win100k));

// Offline safety check for new GetNativePackageCount()
Assert(NativeGameBridgeService.GetNativePackageCount() == 0, "Offline GetNativePackageCount must return 0 safely");

Console.WriteLine("CS_V130_NPCID_DEDUP_AND_PKG_COUNT_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V130NpcIdDedupHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# npcId dedup harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V130_NPCID_DEDUP_AND_PKG_COUNT_OK", proc.stdout)

        # Static contracts for #319/#322 in-game polish fixes
        bridge_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "NativeGameBridgeService.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("EnsureInitialized", bridge_cs, "NativeGameBridgeService must call EnsureInitialized on title screen")
        self.assertIn("GetNativePackageCount", bridge_cs)

        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "sr.viewport.rect.height + 8f",
            "verticalNormalizedPosition = 1f",
            "免重启生效",
            "188f",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing #319 polish token: {tok}")

        selftest_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Dev" / "DevVisualSelfTestDriver.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("mod_registry_package_count", selftest_cs)

    # ------------------------------------------------------------------
    # 8. #333-#339: P0 Fluid Motion Kit, Partial Incremental Updates & Native Wwise SFX Safety
    # ------------------------------------------------------------------
    def test_08_p0_fluid_motion_kit_partial_updates_and_native_wwise_sfx_safety(self) -> None:
        # 8A. UI/UiMotionKit.cs must have ZERO MonoBehaviour subclasses & fixed zero-GC struct pools
        motion_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "UiMotionKit.cs").read_text(encoding="utf-8")
        self.assertIsNone(
            re.search(r":\s*(?:UnityEngine\.)?MonoBehaviour\b", motion_cs),
            "UI/UiMotionKit.cs MUST NOT declare any MonoBehaviour subclass!",
        )
        for tok in (
            "public static class UiMotionKit",
            "MaxTweens = 128",
            "MaxWidgets = 1024",
            "MaxScrollers = 32",
            "WasCollected",
            "RegisterScrollRect",
            "SyncScrollPosition",
        ):
            self.assertIn(tok, motion_cs, f"UiMotionKit.cs missing P0 token: {tok}")

        # 8B. NativeGameBridgeService.cs primitive DoWwiseAction reflection + zero hardcoded magic SFX IDs
        bridge_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "NativeGameBridgeService.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "HarvestNativeUiAudioFromPanel",
            "GetHarvestedNativeUiSfxIds",
            "PlayNativeUiClickSfx",
            "PlayNativeUiOpenSfx",
            "PlayNativeUiCloseSfx",
            "DoWwiseAction",
            "typeof(ulong)",
            "typeof(uint)",
            "UPFSfxBus",
            "GetClickActionId",
        ):
            self.assertIn(tok, bridge_cs, f"NativeGameBridgeService.cs missing Wwise SFX token: {tok}")

        # Ensure SFX action ID fields start at 0 (strictly runtime-harvested, zero hardcoded magic numbers!)
        self.assertIsNone(
            re.search(r"_native(?:Click|Open|Close)ActionId\s*=\s*[1-9]\d*", bridge_cs),
            "NativeGameBridgeService.cs must NEVER hardcode non-zero magic Wwise SFX IDs!",
        )

        hooks_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Hooks" / "TitleAndEscapeEntryHooks.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("HarvestNativeUiAudioFromPanel", hooks_cs)

        # 8C. ModManagerModalHost.cs partial incremental updates & async cover loading
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "SelectInstalledModIncremental",
            "SelectWorkshopItemIncremental",
            "RebuildInstalledInspectorOnly",
            "WorkshopThumbnailCache.Instance.BindToImage",
            "PlayNativeUiOpenSfx",
            "PlayNativeUiCloseSfx",
            "UiMotionKit.Tick",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing P0 motion/partial token: {tok}")

        # 8D. DevVisualSelfTestDriver.cs P0 telemetry fields
        selftest_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Dev" / "DevVisualSelfTestDriver.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "smooth_wheel_scroller_count",
            "motion_registered_widgets",
            "native_sfx_click_id",
            "native_sfx_open_id",
            "native_sfx_close_id",
            "partial_card_click_preserved_list",
        ):
            self.assertIn(tok, selftest_cs, f"DevVisualSelfTestDriver.cs missing P0 report field: {tok}")

        # 8E. C# x64 runtime offline safety verification against built FanChenModManager.InGame.dll
        program_cs = r"""using System;
using FanChenModManager.InGame.Services;
using FanChenModManager.InGame.UI;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_P0_ASSERT: " + msg); }

NativeGameBridgeService.HarvestNativeUiAudioFromPanel(null);
var ids = NativeGameBridgeService.GetHarvestedNativeUiSfxIds();
Assert(ids.ClickId == 0 && ids.OpenId == 0 && ids.CloseId == 0, $"Offline SFX IDs must start at (0,0,0), got {ids}");

// All Wwise SFX playback methods must be 100% crash-free no-ops in offline CLR
NativeGameBridgeService.PlayNativeUiClickSfx();
NativeGameBridgeService.PlayNativeUiOpenSfx();
NativeGameBridgeService.PlayNativeUiCloseSfx();

// UiMotionKit static pools must be safely queryable with zero MonoBehaviour dependencies
Assert(UiMotionKit.ActiveTweenCount == 0, "Expected 0 active tweens offline");
Assert(UiMotionKit.RegisteredWidgetCount == 0, "Expected 0 widgets offline");
Assert(UiMotionKit.ActiveScrollerCount == 0, "Expected 0 scrollers offline");

Console.WriteLine("CS_V130_P0_MOTION_AND_WWISE_SFX_OFFLINE_SAFE_OK");
"""
        proc = _run_csharp_harness(
            program_cs,
            [],
            reference_dll=INGAME_DLL,
            project_name="V130P0MotionAndSfxHarness",
        )
        self.assertEqual(proc.returncode, 0, f"C# P0 motion/SFX harness failed:\n{proc.stdout}\n{proc.stderr}")
        self.assertIn("CS_V130_P0_MOTION_AND_WWISE_SFX_OFFLINE_SAFE_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 9. #345-#352: Anti-Preemption FIFO Download Queue & 7-Tab Keep-Alive Cache
    # ------------------------------------------------------------------
    def test_09_fifo_anti_preemption_download_queue_and_7tab_keepalive_cache(self) -> None:
        # 9A. SteamWorkshopService.cs: strictly 2 TryDownloadItem(..., highPriority: true) call sites + FIFO queue tokens
        ws_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamWorkshopService.cs").read_text(
            encoding="utf-8"
        )
        high_prio_calls = re.findall(r"TryDownloadItem\s*\([^)]*highPriority\s*:\s*true", ws_svc_cs)
        self.assertEqual(
            len(high_prio_calls),
            2,
            f"SteamWorkshopService.cs must have strictly 2 highPriority TryDownloadItem calls "
            f"(idle start + PumpDownloadQueue), found {len(high_prio_calls)}: {high_prio_calls}",
        )
        for tok in (
            "RequestManagedDownload",
            "HasAnotherActiveDownload",
            "_downloadQueue",
            "_lastKnownDownloadProgress",
            "PumpDownloadQueue",
            "QueuedDownloadFileIds",
            "CurrentPriorityDownloadId",
        ):
            self.assertIn(tok, ws_svc_cs, f"SteamWorkshopService.cs missing FIFO queue token: {tok}")

        # 9B. ModManagerModalHost.cs & DevVisualSelfTestDriver.cs: 7-tab Keep-Alive cache + download button dedup
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "_sectionHosts",
            "_sectionBuiltVersion",
            "_workspaceDataVersion",
            "ResetSectionLocalRefs",
            "下载进行中",
            "排队等待中",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing Keep-Alive/download dedup token: {tok}")

        selftest_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Dev" / "DevVisualSelfTestDriver.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("tab_keepalive_cache_hit", selftest_cs)

        # 9C. C# x64 runtime verification of SteamWorkshopService FIFO queue public API offline safety
        program_cs = r"""using System;
using FanChenModManager.InGame.Services;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V130_FIFO_ASSERT: " + msg); }

var svc = SteamWorkshopService.Instance;
Assert(svc.QueuedDownloadFileIds != null && svc.QueuedDownloadFileIds.Count == 0, "Initial FIFO queue must be empty");
Assert(svc.CurrentPriorityDownloadId == 0UL, "Initial CurrentPriorityDownloadId must be 0");
Assert(!svc.HasAnotherActiveDownload(0UL), "Offline HasAnotherActiveDownload must return false");

bool zeroOk = svc.RequestManagedDownload(0UL, out bool zeroQueued);
Assert(!zeroOk && !zeroQueued, "fileId=0 must be rejected cleanly");

// Without Steam native runtime initialized, RequestManagedDownload must degrade cleanly without throwing
bool offlineOk = svc.RequestManagedDownload(3816000001UL, out bool offlineQueued);
Assert(!offlineOk && !offlineQueued, "Offline RequestManagedDownload must not leave ghost queue entry");
Assert(svc.QueuedDownloadFileIds.Count == 0 && svc.CurrentPriorityDownloadId == 0UL, "Offline rejection must clean state");

Console.WriteLine("CS_V130_FIFO_QUEUE_OFFLINE_SAFE_OK");
"""
        proc = _run_csharp_harness(
            program_cs,
            [],
            reference_dll=INGAME_DLL,
            project_name="V130FifoQueueHarness",
        )
        self.assertEqual(proc.returncode, 0, f"C# FIFO queue harness failed:\n{proc.stdout}\n{proc.stderr}")
        self.assertIn("CS_V130_FIFO_QUEUE_OFFLINE_SAFE_OK", proc.stdout)


if __name__ == "__main__":
    unittest.main()
