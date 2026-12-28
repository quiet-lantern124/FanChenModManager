"""v1.4.0 Comprehensive Regression, Cross-Language PE Gating & Runtime Safety Test Suite (#385-#399).

Verifies all 4 v1.4.0 pillars end-to-end inside strictly isolated temp workspaces (ZERO host HKCU mutation):
1. Zero-dependency pure binary PE 4-state gating (`bepinex_il2cpp` / `melonloader` / `synthetic_stub` <= 4KB /
   `non_bepinex_runtime` > 4KB) across BOTH Python (`scanner.py`) and C# (`StandaloneModScanner.cs`).
2. Empty-shell `mod.json (units: [])` non-short-circuiting & recovery of all 4 Top-50 BepInEx mod archetypes:
   - Root DLL (`3843414517`-style -> `bepinex_direct`)
   - Nested zip with `BepInEx/plugins/` (`3857732358`-style -> `bepinex_zip`)
   - Flat `payload/*.dll` (`3853015218`-style -> `bepinex_payload`, skipping `LocalModManager.dll`)
   - Mode-2 flat PE zip without `BepInEx/plugins/` (`3860456011`-style -> `bepinex_zip`, skipping `loader/winhttp.dll`)
   with 100% Python <-> C# parity and post-deploy `deployed == True && dirty == False`.
3. Honest non-deployable classification (`deployable == False`, ZERO leakage into `BepInEx/plugins/`):
   - `melonloader_mod` (`3851812765`-style)
   - `manual_archive` (encrypted zip GPB `0x0001` & `.rar`/`.ra` with password hint extraction)
   - `media_resource_pack` (1-level nested `mod.json` & `A1/A1IndexTTSMod/` pure media/audio mirror)
   - `external_tool` (embedded Python `python-3.15.2-embed-win32/python315.dll` + `.py` + `.bat`)
4. Feature 3 (One-Click Batch Workshop Update Check + strict 2 `TryDownloadItem` FIFO guard) &
   Feature 4 (Runtime Harmony Hook Collision Audit `ScanRuntimeHarmonyCollisions`) offline safety in
   compiled `FanChenModManager.InGame.dll`, plus Desktop Web & In-Game v1.4.0 UI contracts.
"""

from __future__ import annotations

import json
import os
import re
import struct
import sys
import unittest
import zipfile
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    analyze_conflicts,
    deploy_mods,
    load_manifest,
    load_rules,
    load_state,
    save_manifest,
    save_state,
    scan_all_mods,
)
from fanchen_mm.deployer import cleanup_legacy_root_clutter_from_manifest
from fanchen_mm.scanner import (
    classify_dll_pe_bytes,
    classify_dll_pe_file,
)
from tests.fixtures import SyntheticWorkspace
from tests.test_v110_features import INGAME_DLL, _run_csharp_harness
from tests.test_v2_workshop_and_standalone import INGAME_SRC_DIR


def _make_paths(ws: SyntheticWorkspace) -> AppPaths:
    return AppPaths(
        steam_root=ws.steam_root,
        game_dir=ws.game_dir,
        workshop_dir=ws.workshop_dir,
        appdata_dir=ws.appdata_dir,
        manager_data_dir=ws.manager_data_dir,
    )


def _make_bepinex_pe_bytes(marker: bytes = b"BepInEx.Unity.IL2CPP\x00BasePlugin") -> bytes:
    """Build a realistic >8KB MZ binary carrying genuine BepInEx IL2CPP markers."""
    return b"MZ" + (b"\x00" * 512) + marker + (b"\x00" * 8192)


def _make_melonloader_pe_bytes() -> bytes:
    """Build a realistic >8KB MZ binary carrying MelonLoader markers."""
    return b"MZ" + (b"\x00" * 512) + b"MelonLoader\x00MelonMod\x00MelonInfo" + (b"\x00" * 8192)


def _make_large_runtime_dll_bytes(tag: bytes = b"Py_Initialize") -> bytes:
    """Build a >8KB MZ binary representing a native/CLR runtime DLL (NO BepInEx/MelonLoader markers)."""
    return b"MZ" + (b"\x00" * 512) + tag + (b"\x00" * 8192)


def _write_encrypted_zip_header_file(dest_zip: Path, entry_name: str = "secret_mod.dll") -> None:
    """Write a minimal ZIP file whose General Purpose Bit Flag bit 0 (0x0001 = encrypted) is set
    in BOTH the Local File Header and Central Directory Header so Python & C# detect encryption cleanly."""
    name_bytes = entry_name.encode("utf-8")
    payload = b"\xDE\xAD\xBE\xEF" * 8
    flags = 0x0001 | 0x0800  # encrypted + UTF-8 filename
    lfh = struct.pack(
        "<IHHHHHIIIHH",
        0x04034B50,  # Local file header signature
        20,          # version needed
        flags,       # general purpose bit flag (bit 0 set -> encrypted!)
        0,           # compression method (store)
        0, 0,        # mod time / date
        0,           # crc32
        len(payload),
        len(payload),
        len(name_bytes),
        0,           # extra length
    ) + name_bytes + payload
    cd_offset = len(lfh)
    cdh = struct.pack(
        "<IHHHHHHIIIHHHHHII",
        0x02014B50,  # Central directory header signature
        20, 20,      # version made by / needed
        flags,       # general purpose bit flag (bit 0 set -> encrypted!)
        0,           # compression method
        0, 0,        # mod time / date
        0,           # crc32
        len(payload),
        len(payload),
        len(name_bytes),
        0, 0, 0, 0, 0,
        0,           # relative offset of local header
    ) + name_bytes
    eocd = struct.pack(
        "<IHHHHIIH",
        0x06054B50,  # End of central directory signature
        0, 0,
        1, 1,
        len(cdh),
        cd_offset,
        0,
    )
    dest_zip.parent.mkdir(parents=True, exist_ok=True)
    dest_zip.write_bytes(lfh + cdh + eocd)


class TestV140Features(unittest.TestCase):
    def setUp(self) -> None:
        self._prev_reg_env = os.environ.get("FANCHEN_DISABLE_REGISTRY_WRITE")
        os.environ["FANCHEN_DISABLE_REGISTRY_WRITE"] = "1"

    def tearDown(self) -> None:
        if self._prev_reg_env is None:
            os.environ.pop("FANCHEN_DISABLE_REGISTRY_WRITE", None)
        else:
            os.environ["FANCHEN_DISABLE_REGISTRY_WRITE"] = self._prev_reg_env

    # ------------------------------------------------------------------
    # 1. Zero-Dependency PE 4-State Binary Gating (Python <-> C# Parity)
    # ------------------------------------------------------------------
    def test_01_pe_binary_4state_gating_python_and_csharp_parity(self) -> None:
        bep_bytes = _make_bepinex_pe_bytes()
        melon_bytes = _make_melonloader_pe_bytes()
        stub_bytes = b"MZ-SYNTHETIC-TEST-STUB-64B" + (b"\x00" * 32)
        py_rt_bytes = _make_large_runtime_dll_bytes(b"Py_Main")
        clr_rt_bytes = _make_large_runtime_dll_bytes(b"System.Private.CoreLib")
        local_mgr_bytes = _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00LocalModManager")
        not_mz_bytes = b"NOT_A_PE_BINARY" * 10

        # Python in-memory checks
        self.assertEqual(classify_dll_pe_bytes(bep_bytes, "BwfProbe.dll"), "bepinex_il2cpp")
        self.assertEqual(classify_dll_pe_bytes(melon_bytes, "TrainerMelon.dll"), "melonloader")
        self.assertEqual(classify_dll_pe_bytes(py_rt_bytes, "MelonLoader.dll"), "melonloader")
        self.assertEqual(classify_dll_pe_bytes(stub_bytes, "LegacyTestMod.dll"), "synthetic_stub")
        self.assertEqual(classify_dll_pe_bytes(py_rt_bytes, "python315.dll"), "non_bepinex_runtime")
        self.assertEqual(classify_dll_pe_bytes(clr_rt_bytes, "System.Private.CoreLib.dll"), "non_bepinex_runtime")
        self.assertEqual(classify_dll_pe_bytes(local_mgr_bytes, "LocalModManager.dll"), "non_bepinex_runtime")
        self.assertEqual(classify_dll_pe_bytes(bep_bytes, "winhttp.dll"), "non_bepinex_runtime")
        self.assertEqual(classify_dll_pe_bytes(bep_bytes, "0Harmony.dll"), "non_bepinex_runtime")
        self.assertEqual(classify_dll_pe_bytes(not_mz_bytes, "FakePlugin.dll"), "non_bepinex_runtime")
        # Unknown large >4KB DLL without BepInEx markers must be rejected!
        self.assertEqual(classify_dll_pe_bytes(py_rt_bytes, "SomeUnknownNativeDep.dll"), "non_bepinex_runtime")

        # File-based + C# parity via compiled FanChenModManager.InGame.dll
        with SyntheticWorkspace() as ws:
            pe_dir = ws.root / "pe_samples"
            pe_dir.mkdir(parents=True, exist_ok=True)
            files = {
                "BwfProbe.dll": bep_bytes,
                "TrainerMelon.dll": melon_bytes,
                "MelonLoader.dll": py_rt_bytes,
                "LegacyTestMod.dll": stub_bytes,
                "python315.dll": py_rt_bytes,
                "System.Private.CoreLib.dll": clr_rt_bytes,
                "LocalModManager.dll": local_mgr_bytes,
                "SomeUnknownNativeDep.dll": py_rt_bytes,
                # #401 P0 regression guard: >2MB plugin DLL with embedded resources pushing BepInEx.Unity.IL2CPP past 2.0MB!
                "LargeYanLingStyle.dll": b"MZ" + (b"\x00" * (2_100_000)) + b"BepInEx.Unity.IL2CPP\x00BasePlugin" + (b"\x00" * 400_000),
            }
            for fname, raw in files.items():
                (pe_dir / fname).write_bytes(raw)

            self.assertEqual(classify_dll_pe_file(pe_dir / "BwfProbe.dll"), "bepinex_il2cpp")
            self.assertEqual(classify_dll_pe_file(pe_dir / "LargeYanLingStyle.dll"), "bepinex_il2cpp")
            self.assertEqual(classify_dll_pe_file(pe_dir / "TrainerMelon.dll"), "melonloader")
            self.assertEqual(classify_dll_pe_file(pe_dir / "LegacyTestMod.dll"), "synthetic_stub")
            self.assertEqual(classify_dll_pe_file(pe_dir / "python315.dll"), "non_bepinex_runtime")
            self.assertEqual(classify_dll_pe_file(pe_dir / "System.Private.CoreLib.dll"), "non_bepinex_runtime")
            self.assertEqual(classify_dll_pe_file(pe_dir / "LocalModManager.dll"), "non_bepinex_runtime")

            program_cs = r"""using System;
using System.IO;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V140_PE_ASSERT: " + msg); }

string peDir = args[0];
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "BwfProbe.dll")) == DllPeClassification.BepInExIl2Cpp, "BwfProbe.dll must be BepInExIl2Cpp");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "LargeYanLingStyle.dll")) == DllPeClassification.BepInExIl2Cpp, "Large >2MB DLL with marker at 2.1MB must be BepInExIl2Cpp (#401 regression guard)");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "TrainerMelon.dll")) == DllPeClassification.MelonLoader, "TrainerMelon.dll must be MelonLoader");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "MelonLoader.dll")) == DllPeClassification.MelonLoader, "MelonLoader.dll must be MelonLoader");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "LegacyTestMod.dll")) == DllPeClassification.SyntheticStub, "LegacyTestMod.dll (<=4KB) must be SyntheticStub");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "python315.dll")) == DllPeClassification.NonBepInExRuntime, "python315.dll must be NonBepInExRuntime");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "System.Private.CoreLib.dll")) == DllPeClassification.NonBepInExRuntime, "System.Private.CoreLib.dll must be NonBepInExRuntime");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "LocalModManager.dll")) == DllPeClassification.NonBepInExRuntime, "LocalModManager.dll must be NonBepInExRuntime");
Assert(StandaloneModScanner.ClassifyDllPeFile(Path.Combine(peDir, "SomeUnknownNativeDep.dll")) == DllPeClassification.NonBepInExRuntime, "Unknown >4KB native DLL must be NonBepInExRuntime");

Assert(StandaloneModScanner.IsValidBepInExPluginClassification(DllPeClassification.BepInExIl2Cpp), "BepInExIl2Cpp must pass gate");
Assert(StandaloneModScanner.IsValidBepInExPluginClassification(DllPeClassification.SyntheticStub), "SyntheticStub must pass gate");
Assert(!StandaloneModScanner.IsValidBepInExPluginClassification(DllPeClassification.MelonLoader), "MelonLoader must fail gate");
Assert(!StandaloneModScanner.IsValidBepInExPluginClassification(DllPeClassification.NonBepInExRuntime), "NonBepInExRuntime must fail gate");

Console.WriteLine("CS_V140_PE_4STATE_PARITY_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(pe_dir)],
                reference_dll=INGAME_DLL,
                project_name="V140PeGatingHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# PE gating harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V140_PE_4STATE_PARITY_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 2. Empty mod.json Non-Short-Circuit & All 4 Recovered Top-50 BepInEx Archetypes
    # ------------------------------------------------------------------
    def test_02_empty_mod_json_recovery_and_all_4_hot_bepinex_archetypes_deploy_clean(self) -> None:
        def _seed_4_hot_mods(ws_dir: Path) -> None:
            # A (3843414517-style): Empty mod.json (units: []) + root BwfProbe.dll + BepInEx-runtime.zip + 安装文件/
            m_a = ws_dir / "3843414517"
            (m_a / "安装文件").mkdir(parents=True, exist_ok=True)
            (m_a / "安装文件" / "install.ps1").write_text("Write-Host 'skip'", encoding="utf-8")
            (m_a / "mod.json").write_text(
                json.dumps({"modId": "ugcpub_bwf", "title": "凡尘道友助手", "author": "作者A", "units": []}, ensure_ascii=False),
                encoding="utf-8",
            )
            (m_a / "BwfProbe.dll").write_bytes(_make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00BwfProbe"))
            with zipfile.ZipFile(m_a / "BepInEx-runtime.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("winhttp.dll", b"RUNTIME_WINHTTP")
                zf.writestr("BepInEx/core/BepInEx.Core.dll", b"RUNTIME_CORE")

            # B (3857732358-style): Empty mod.json (units: []) + nested zip containing BepInEx/plugins/AncientRelics/
            m_b = ws_dir / "3857732358"
            m_b.mkdir(parents=True, exist_ok=True)
            (m_b / "mod.json").write_text(
                json.dumps({"modId": "ugcpub_relics", "title": "上古十神器", "author": "作者B", "units": []}, ensure_ascii=False),
                encoding="utf-8",
            )
            with zipfile.ZipFile(m_b / "上古十神器.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr(
                    "上古十神器/BepInEx/plugins/AncientRelics/AncientRelics.dll",
                    _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00AncientRelics"),
                )

            # C (3853015218-style): Empty mod.json + flat payload/WorldApartClearScreen.dll + LocalModManager.dll + runtime zip
            m_c = ws_dir / "3853015218"
            (m_c / "payload").mkdir(parents=True, exist_ok=True)
            (m_c / "mod.json").write_text(
                json.dumps({"modId": "ugcpub_clear", "title": "清屏插件", "author": "作者C", "units": []}, ensure_ascii=False),
                encoding="utf-8",
            )
            (m_c / "payload" / "WorldApartClearScreen.dll").write_bytes(
                _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00WorldApartClearScreen")
            )
            (m_c / "payload" / "LocalModManager.dll").write_bytes(
                _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00LocalModManager")
            )
            with zipfile.ZipFile(m_c / "payload" / "BepInEx-6.0.0-be.788-x64.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("winhttp.dll", b"RUNTIME_WINHTTP")
                zf.writestr("BepInEx/core/BepInEx.Core.dll", b"RUNTIME_CORE")

            # D (3860456011-style): Mode-2 flat PE zip (NO BepInEx/plugins/ prefix!) + loader/winhttp.dll + install.ps1
            m_d = ws_dir / "3860456011"
            m_d.mkdir(parents=True, exist_ok=True)
            with zipfile.ZipFile(m_d / "WorldApartTrainer-1.5.0.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr(
                    "WorldApartTrainer.dll",
                    _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00WorldApartTrainer"),
                )
                zf.writestr("loader/winhttp.dll", b"BAD_ZIP_WINHTTP_MUST_NEVER_EXTRACT")
                zf.writestr("install.ps1", b"Write-Host 'NEVER_EXTRACT'")

        # Part 1: Python full scan -> deploy -> post-deploy clean verification
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)
            _seed_4_hot_mods(ws.workshop_dir)

            # Seed existing clean winhttp.dll sentinel to verify Mode-2 zip NEVER overwrites game winhttp.dll
            sentinel_winhttp = ws.game_dir / "winhttp.dll"
            sentinel_winhttp.write_bytes(b"CLEAN_BASELINE_WINHTTP")

            py_mods = {m.id: m for m in scan_all_mods(paths)}
            self.assertEqual(py_mods["3843414517"].mod_type, "bepinex_direct")
            self.assertEqual(py_mods["3857732358"].mod_type, "bepinex_zip")
            self.assertEqual(py_mods["3853015218"].mod_type, "bepinex_payload")
            self.assertEqual(py_mods["3860456011"].mod_type, "bepinex_zip")
            for mid in ("3843414517", "3857732358", "3853015218", "3860456011"):
                self.assertTrue(py_mods[mid].deployable, f"{mid} must be deployable=True")

            state = load_state(paths)
            for mid in ("3843414517", "3857732358", "3853015218", "3860456011"):
                state["enabled_mods"][mid] = True
            save_state(paths, state)

            res = deploy_mods(paths, list(py_mods.values()), state, install_bepinex_if_missing=False)
            self.assertTrue(res.success, f"Python deploy_mods failed: {res.errors}")

            plugins = ws.game_dir / "BepInEx" / "plugins"
            self.assertTrue((plugins / "BwfProbe" / "BwfProbe.dll").is_file())
            self.assertTrue((plugins / "AncientRelics" / "AncientRelics.dll").is_file())
            self.assertTrue((plugins / "WorldApartClearScreen" / "WorldApartClearScreen.dll").is_file())
            self.assertTrue((plugins / "WorldApartTrainer" / "WorldApartTrainer.dll").is_file())

            # Strictly verify ZERO blacklisted / loader / script leakage!
            self.assertFalse(list(plugins.rglob("LocalModManager.dll")), "LocalModManager.dll must NEVER be deployed")
            self.assertEqual(sentinel_winhttp.read_bytes(), b"CLEAN_BASELINE_WINHTTP", "loader/winhttp.dll must NEVER overwrite game winhttp.dll")
            self.assertFalse((ws.game_dir / "install.ps1").exists())
            self.assertFalse((ws.game_dir / "安装文件").exists())

            after = {m.id: m for m in scan_all_mods(paths, state=state)}
            for mid in ("3843414517", "3857732358", "3853015218", "3860456011"):
                self.assertTrue(after[mid].deployed, f"Python post-deploy {mid} must be deployed=True")
                self.assertFalse(after[mid].dirty, f"Python post-deploy {mid} must be dirty=False (no phantom restart)")

        # Part 2: C# StandaloneModScanner + StandaloneFullDeployer full parity
        with SyntheticWorkspace() as ws_cs:
            _seed_4_hot_mods(ws_cs.workshop_dir)
            (ws_cs.game_dir / "winhttp.dll").write_bytes(b"CLEAN_BASELINE_WINHTTP_CS")

            program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V140_HOT4_ASSERT: " + msg); }

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string managerDataDir = args[3];

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, managerRoot: null, managerDataDir: managerDataDir);
var rules = StandaloneNpcAndRulesDb.Load(paths);
var state = new JsonObject
{
    ["schema_version"] = 2,
    ["enabled_mods"] = new JsonObject
    {
        ["3843414517"] = true,
        ["3857732358"] = true,
        ["3853015218"] = true,
        ["3860456011"] = true,
    },
};
StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

var mods = StandaloneModScanner.ScanAllMods(paths, state, rules).ToDictionary(m => m.Id, StringComparer.Ordinal);
Assert(mods["3843414517"].ModType == "bepinex_direct", "3843414517 got: " + mods["3843414517"].ModType);
Assert(mods["3857732358"].ModType == "bepinex_zip", "3857732358 got: " + mods["3857732358"].ModType);
Assert(mods["3853015218"].ModType == "bepinex_payload", "3853015218 got: " + mods["3853015218"].ModType);
Assert(mods["3860456011"].ModType == "bepinex_zip", "3860456011 got: " + mods["3860456011"].ModType);

var dep = StandaloneFullDeployer.DeployMods(paths, state, rules, installBepInExIfMissing: false);
Assert(dep.Success, "C# DeployMods failed: " + dep.Message);

string plugins = Path.Combine(gameDir, "BepInEx", "plugins");
Assert(File.Exists(Path.Combine(plugins, "BwfProbe", "BwfProbe.dll")), "Missing BwfProbe.dll");
Assert(File.Exists(Path.Combine(plugins, "AncientRelics", "AncientRelics.dll")), "Missing AncientRelics.dll");
Assert(File.Exists(Path.Combine(plugins, "WorldApartClearScreen", "WorldApartClearScreen.dll")), "Missing WorldApartClearScreen.dll");
Assert(File.Exists(Path.Combine(plugins, "WorldApartTrainer", "WorldApartTrainer.dll")), "Missing WorldApartTrainer.dll");
Assert(!Directory.EnumerateFiles(plugins, "LocalModManager.dll", SearchOption.AllDirectories).Any(), "LocalModManager.dll leaked into plugins!");
Assert(File.ReadAllText(Path.Combine(gameDir, "winhttp.dll")) == "CLEAN_BASELINE_WINHTTP_CS", "winhttp.dll was overwritten by Mode-2 zip!");
Assert(!File.Exists(Path.Combine(gameDir, "install.ps1")), "install.ps1 leaked into gameDir!");

var snap = StandaloneModScanner.ScanFullCatalogSnapshot(paths, state, rules);
foreach (string mid in new[] { "3843414517", "3857732358", "3853015218", "3860456011" })
{
    var rec = snap.Mods.First(x => x.Id == mid);
    Assert(rec.Deployed && !rec.Dirty, $"C# post-deploy {mid} expected Deployed=true && Dirty=false, got Deployed={rec.Deployed}, Dirty={rec.Dirty}");
}

Console.WriteLine("CS_V140_ALL_4_HOT_ARCHETYPES_DEPLOY_CLEAN_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws_cs.game_dir), str(ws_cs.workshop_dir), str(ws_cs.appdata_dir), str(ws_cs.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V140Hot4ArchetypesHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# hot-4 harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V140_ALL_4_HOT_ARCHETYPES_DEPLOY_CLEAN_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 3. Honest Non-Deployable Types (melonloader_mod / manual_archive / media_resource_pack / external_tool)
    # ------------------------------------------------------------------
    def test_03_honest_non_deployable_types_melonloader_manual_archive_media_and_embedded_python(self) -> None:
        def _seed_special_mods(ws_dir: Path) -> None:
            # 1) melonloader_mod (3851812765-style)
            m_ml = ws_dir / "3851812765"
            (m_ml / "放进游戏目录" / "MelonLoader").mkdir(parents=True, exist_ok=True)
            (m_ml / "放进游戏目录" / "Mods").mkdir(parents=True, exist_ok=True)
            (m_ml / "放进游戏目录" / "MelonLoader" / "MelonLoader.dll").write_bytes(_make_melonloader_pe_bytes())
            (m_ml / "放进游戏目录" / "System.Private.CoreLib.dll").write_bytes(_make_large_runtime_dll_bytes(b"CoreLib"))
            (m_ml / "放进游戏目录" / "Mods" / "MultiTrainerMelon.dll").write_bytes(_make_melonloader_pe_bytes())

            # 2) manual_archive A: encrypted .zip (GPB 0x0001) with password hint in filename
            m_enc = ws_dir / "3899004001"
            m_enc.mkdir(parents=True, exist_ok=True)
            _write_encrypted_zip_header_file(m_enc / "高清秘籍（密码8899）.zip", "secret.dll")

            # 3) manual_archive B: empty mod.json + .ra disguised RAR with password hint (3812610603-style)
            m_rar = ws_dir / "3812610603"
            m_rar.mkdir(parents=True, exist_ok=True)
            (m_rar / "mod.json").write_text('{"modId":"ugcpub_empty_rar","title":"老板娘化身（密码123）","units":[]}', encoding="utf-8")
            (m_rar / "老板娘化身（密码123）.ra").write_bytes(b"Rar!\x1a\x07\x01\x00" + b"\x00" * 64)

            # 4) media_resource_pack A: 1-level nested mod.json (3815612447-style)
            m_nest = ws_dir / "3815612447"
            (m_nest / "3809705722" / "spaces" / "10005" / "npc_100000").mkdir(parents=True, exist_ok=True)
            (m_nest / "3809705722" / "spaces" / "10005" / "npc_100000" / "portrait.png").write_bytes(b"PNG_NEST")
            (m_nest / "3809705722" / "mod.json").write_text(
                json.dumps(
                    {
                        "modId": "ugcpub_nested",
                        "title": "单层嵌套外观包",
                        "units": [
                            {"id": "spaces.10005.npc_100000", "kind": "NpcAvatar", "targetNpcId": 100000}
                        ],
                    },
                    ensure_ascii=False,
                ),
                encoding="utf-8",
            )

            # 5) media_resource_pack B: pure reference audio mirror (3824925439-style)
            m_aud = ws_dir / "3824925439"
            (m_aud / "A1" / "A1IndexTTSMod" / "references").mkdir(parents=True, exist_ok=True)
            for idx in range(4):
                (m_aud / "A1" / "A1IndexTTSMod" / "references" / f"npc_{idx}.wav").write_bytes(b"RIFF_WAV")
            (m_aud / "安装.bat").write_text("@echo off\r\n", encoding="utf-8")

            # 6) external_tool: embedded Python runtime DLLs + .py + .bat (3833622634-style)
            m_pytool = ws_dir / "3833622634"
            (m_pytool / "python-3.15.2-embed-win32").mkdir(parents=True, exist_ok=True)
            (m_pytool / "python-3.15.2-embed-win32" / "python315.dll").write_bytes(_make_large_runtime_dll_bytes(b"Py_Initialize"))
            (m_pytool / "python-3.15.2-embed-win32" / "vcruntime140.dll").write_bytes(_make_large_runtime_dll_bytes(b"VCRT"))
            (m_pytool / "proc.py").write_text("print('tool')\n", encoding="utf-8")
            (m_pytool / "run.bat").write_text("@echo off\r\n", encoding="utf-8")

        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)
            _seed_special_mods(ws.workshop_dir)

            py_mods = {m.id: m for m in scan_all_mods(paths)}

            expected = {
                "3851812765": "melonloader_mod",
                "3899004001": "manual_archive",
                "3812610603": "manual_archive",
                "3815612447": "media_resource_pack",
                "3824925439": "media_resource_pack",
                "3833622634": "external_tool",
            }
            for mid, exp_type in expected.items():
                mod = py_mods[mid]
                self.assertEqual(mod.mod_type, exp_type, f"Python {mid} expected {exp_type}, got {mod.mod_type}")
                self.assertFalse(mod.deployable, f"Python {mid} ({exp_type}) MUST have deployable=False")

            self.assertEqual(py_mods["3899004001"].archive_password_hint, "8899")
            self.assertEqual(py_mods["3812610603"].archive_password_hint, "123")
            self.assertIn("MelonLoader", py_mods["3851812765"].summary)

            # Even if state force-flags them enabled, deploy_mods MUST NEVER copy any of them into BepInEx/plugins/
            state = load_state(paths)
            for mid in expected:
                state["enabled_mods"][mid] = True
            save_state(paths, state)
            res = deploy_mods(paths, list(py_mods.values()), state, install_bepinex_if_missing=False)
            self.assertTrue(res.success)
            plugins = ws.game_dir / "BepInEx" / "plugins"
            for forbidden_dll in ("System.Private.CoreLib.dll", "python315.dll", "vcruntime140.dll", "MelonLoader.dll", "MultiTrainerMelon.dll"):
                self.assertFalse(
                    list(plugins.rglob(forbidden_dll)),
                    f"Non-deployable DLL {forbidden_dll} leaked into BepInEx/plugins/!",
                )

            # C# StandaloneModScanner + StandaloneFullDeployer parity
            program_cs = r"""using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V140_SPECIAL_ASSERT: " + msg); }

var paths = StandalonePaths.FromGameRoot(args[0], args[2], args[1], managerRoot: null, managerDataDir: args[3]);
var rules = StandaloneNpcAndRulesDb.Load(paths);
var state = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath) ?? new JsonObject();
var mods = StandaloneModScanner.ScanAllMods(paths, state, rules).ToDictionary(m => m.Id, StringComparer.Ordinal);

var expected = new Dictionary<string, string>
{
    ["3851812765"] = "melonloader_mod",
    ["3899004001"] = "manual_archive",
    ["3812610603"] = "manual_archive",
    ["3815612447"] = "media_resource_pack",
    ["3824925439"] = "media_resource_pack",
    ["3833622634"] = "external_tool",
};

foreach (var kv in expected)
{
    Assert(mods.ContainsKey(kv.Key), "C# missing mod " + kv.Key);
    var m = mods[kv.Key];
    Assert(m.ModType == kv.Value, $"C# {kv.Key} expected {kv.Value}, got {m.ModType}");
    Assert(!m.Deployable, $"C# {kv.Key} ({kv.Value}) MUST have Deployable=false");
    Assert(!m.IsCodeMod, $"C# {kv.Key} ({kv.Value}) MUST have IsCodeMod=false");
}

Assert(mods["3899004001"].ArchivePasswordHint == "8899", "C# encrypted zip password hint mismatch: " + mods["3899004001"].ArchivePasswordHint);
Assert(mods["3812610603"].ArchivePasswordHint == "123", "C# .ra password hint mismatch: " + mods["3812610603"].ArchivePasswordHint);

var dep = StandaloneFullDeployer.DeployMods(paths, state, rules, installBepInExIfMissing: false);
Assert(dep.Success, "C# DeployMods failed: " + dep.Message);
string plugins = Path.Combine(args[0], "BepInEx", "plugins");
foreach (string bad in new[] { "System.Private.CoreLib.dll", "python315.dll", "vcruntime140.dll", "MelonLoader.dll", "MultiTrainerMelon.dll" })
{
    Assert(!Directory.EnumerateFiles(plugins, bad, SearchOption.AllDirectories).Any(), $"C# leaked {bad} into plugins!");
}

Console.WriteLine("CS_V140_NON_DEPLOYABLE_TYPES_PARITY_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V140SpecialTypesHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# special types harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V140_NON_DEPLOYABLE_TYPES_PARITY_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 4. Feature 3 (Batch Workshop Updates) & Feature 4 (Harmony Collision Audit) + UI Contracts
    # ------------------------------------------------------------------
    def test_04_batch_workshop_updates_harmony_collision_audit_and_v140_ui_contracts(self) -> None:
        # 4A. C# x64 runtime offline safety verification against compiled v1.4.0 FanChenModManager.InGame.dll
        program_cs = r"""using System;
using System.Threading;
using FanChenModManager.InGame.Services;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V140_F34_ASSERT: " + msg); }

// Feature 3: GetKnownUpdatableWorkshopIds & RequestCheckAllSubscribedUpdatesAsync offline safety
var ws = SteamWorkshopService.Instance;
var updatable = ws.GetKnownUpdatableWorkshopIds();
Assert(updatable != null && updatable.Count == 0, "Offline GetKnownUpdatableWorkshopIds must return empty list");

WorkshopBatchUpdateCheckResult? batchRes = null;
ws.RequestCheckAllSubscribedUpdatesAsync(autoQueueDownloads: false, res => { batchRes = res; });
// Pump main-thread callback queue if queued asynchronously
for (int i = 0; i < 10 && batchRes == null; i++)
{
    ws.TickUpdate();
    Thread.Sleep(20);
}
Assert(batchRes != null, "RequestCheckAllSubscribedUpdatesAsync must invoke completion callback offline");
Assert(!batchRes!.Ok && !string.IsNullOrWhiteSpace(batchRes.SummaryMessage),
    "Offline batch update check must degrade gracefully with Ok=false and Chinese hint");

// Feature 4: ScanRuntimeHarmonyCollisions offline safety
var audit = NativeGameBridgeService.ScanRuntimeHarmonyCollisions();
Assert(audit != null, "ScanRuntimeHarmonyCollisions must never return null");
Assert(audit!.Collisions != null, "Collisions list must never be null");
Assert(audit.FilteredBenignCount >= 0, "FilteredBenignCount must be non-negative");

Console.WriteLine("CS_V140_BATCH_UPDATE_AND_HARMONY_AUDIT_OFFLINE_OK");
"""
        proc = _run_csharp_harness(
            program_cs,
            [],
            reference_dll=INGAME_DLL,
            project_name="V140BatchAndHarmonyHarness",
        )
        self.assertEqual(proc.returncode, 0, f"C# Feature 3/4 harness failed:\n{proc.stdout}\n{proc.stderr}")
        self.assertIn("CS_V140_BATCH_UPDATE_AND_HARMONY_AUDIT_OFFLINE_OK", proc.stdout)

        # 4B. Static guard: SteamWorkshopService.cs still has STRICTLY 2 TryDownloadItem(..., highPriority: true) calls
        ws_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamWorkshopService.cs").read_text(
            encoding="utf-8"
        )
        high_prio_calls = re.findall(r"TryDownloadItem\s*\([^)]*highPriority\s*:\s*true", ws_svc_cs)
        self.assertEqual(len(high_prio_calls), 2, f"Expected strictly 2 highPriority TryDownloadItem calls, got {len(high_prio_calls)}")
        self.assertIn("GetKnownUpdatableWorkshopIds", ws_svc_cs)
        self.assertIn("RequestCheckAllSubscribedUpdatesAsync", ws_svc_cs)

        # 4C. Static contracts for In-Game UI (Feature 2/3/4), DevVisualSelfTestDriver & Desktop Web UI
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "SpecialModGuidanceCard",
            "MelonLoader 专属",
            "158f",
            "需手动解压",
            "素材资源包",
            "复制密码",
            "检查更新",
            "一键更新",
            "RequestCheckAllSubscribedUpdatesAsync",
            "ScanRuntimeHarmonyCollisions",
            "运行时代码钩子检测",
            "FilteredBenignCount",
            "良性弹窗共存补丁",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing v1.4.0 token: {tok}")

        selftest_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Dev" / "DevVisualSelfTestDriver.cs").read_text(
            encoding="utf-8"
        )
        for tok in ("harmony_patched_methods", "harmony_collision_count", "broken_thumbnail_count"):
            self.assertIn(tok, selftest_cs, f"DevVisualSelfTestDriver.cs missing v1.4.0 telemetry: {tok}")

        app_js = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        for tok in (
            "melonloader_mod",
            "manual_archive",
            "media_resource_pack",
            "MelonLoader 专属",
            "需手动解压",
            "素材资源包",
            "drawer-guidance-card",
        ):
            self.assertIn(tok, app_js, f"web/app.js missing v1.4.0 token: {tok}")

    # ------------------------------------------------------------------
    # 5. v1.4.1: Whitelist Clean Deploy, Manifest-Only Clutter Self-Heal & XianGeTrainer F8 Rules
    # ------------------------------------------------------------------
    def test_05_v141_hygienic_deploy_manifest_auto_cleanup_and_xiange_f8_rule(self) -> None:
        # 5A. Verify #433 self-manager clarity text & strict 2 TryDownloadItem(..., highPriority: true) calls
        ws_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamWorkshopService.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("（含盒子本体）", ws_svc_cs)
        self.assertEqual(len(re.findall(r"TryDownloadItem\s*\([^)]*highPriority\s*:\s*true", ws_svc_cs)), 2)

        # 5B. Python + C# end-to-end verification of:
        #   - Whitelist clean deploy (ZERO .txt / 诊断.exe / 写卡小工具 / .bak copied to game_dir!)
        #   - Manifest-only legacy root clutter self-heal (deletes ONLY manifest-tracked clutter, preserves player my_notes.txt & WorldApart.exe!)
        #   - workshop_ids-first rule matching: 3860456011 -> XianGeTrainer (F8), 3849124280 -> WorldApartTrainer (F6),
        #     mutual exclusion conflict between 3860456011 & 3849124280, and F8 hotkey collision with 3837637669!
        with SyntheticWorkspace() as ws:
            paths = _make_paths(ws)

            # Seed clutter into 3817030666 mirror root & 3821078180 zip (诊断.exe + 写卡小工具 + 安装说明.txt + cover.jpg.bak)
            m3817 = ws.workshop_dir / "3817030666" / "A1"
            (m3817 / "安装说明.txt").write_text("do not copy to A1 root", encoding="utf-8")
            (m3817 / "cover.jpg.bak").write_bytes(b"OLD_COVER_BAK")
            (m3817 / "更新日志.bak").write_text("do not copy bak", encoding="utf-8")

            zpath = ws.workshop_dir / "3821078180" / "BuWenFanChen_v1.0.zip"
            with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("BepInEx/plugins/BuWenFanChen.Contracts.dll", b"MZ-CONTRACTS")
                zf.writestr("BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll", _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00BWFC"))
                zf.writestr("诊断.exe", b"MZ-DIAG-TOOL")
                zf.writestr("写卡小工具/写卡小工具.exe", b"MZ-CARD-TOOL")
                zf.writestr("使用教程.txt", b"TUTORIAL_DO_NOT_COPY_TO_GAME_ROOT")

            # Seed 3860456011 ([贤哥]修改器, F8) + 3849124280 (WorldApartTrainer, F6) + 3837637669 (言灵, F8)
            xg = ws.workshop_dir / "3860456011"
            xg.mkdir(parents=True, exist_ok=True)
            with zipfile.ZipFile(xg / "WorldApartTrainer-1.5.0.zip", "w", zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("WorldApartTrainer.dll", _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00XianGe"))

            wa = ws.workshop_dir / "3849124280"
            (wa / "BepInEx" / "plugins" / "WorldApartTrainer").mkdir(parents=True, exist_ok=True)
            (wa / "BepInEx" / "plugins" / "WorldApartTrainer" / "WorldApartTrainer.dll").write_bytes(
                _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00WorldApartTrainer")
            )

            yl = ws.workshop_dir / "3837637669"
            (yl / "Payload" / "YanLing").mkdir(parents=True, exist_ok=True)
            (yl / "Payload" / "YanLing" / "YanLing.dll").write_bytes(
                _make_bepinex_pe_bytes(b"BepInEx.Unity.IL2CPP\x00YanLing")
            )

            # Player's own private file in A1/ root (NOT in manifest) — MUST NEVER be touched!
            player_note = ws.game_dir / "my_notes.txt"
            player_note.write_text("KEEP_PLAYER_OWN_FILE", encoding="utf-8")

            # Pre-seed legacy v1.4.0 clutter on disk AND record it in deploy_manifest.json
            (ws.game_dir / "安装说明.txt").write_text("OLD_CLUTTER_1", encoding="utf-8")
            (ws.game_dir / "诊断.exe").write_bytes(b"MZ-OLD-CLUTTER-2")
            (ws.game_dir / "写卡小工具").mkdir(parents=True, exist_ok=True)
            (ws.game_dir / "写卡小工具" / "写卡小工具.exe").write_bytes(b"MZ-OLD-CLUTTER-3")

            manifest = load_manifest(paths)
            manifest["deployed_mods"]["3821078180"] = {
                "mod_type": "bepinex_zip",
                "files": [
                    "BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll",
                    "安装说明.txt",
                    "诊断.exe",
                    "写卡小工具/写卡小工具.exe",
                ],
            }
            save_manifest(paths, manifest)

            # 1) Python manifest-only self-heal cleanup
            clean_res = cleanup_legacy_root_clutter_from_manifest(paths)
            self.assertGreaterEqual(len(clean_res.get("cleaned_files", [])), 3, clean_res)
            self.assertFalse((ws.game_dir / "安装说明.txt").exists())
            self.assertFalse((ws.game_dir / "诊断.exe").exists())
            self.assertFalse((ws.game_dir / "写卡小工具").exists())
            self.assertTrue(player_note.is_file(), "Player's own my_notes.txt MUST be preserved!")
            self.assertTrue((ws.game_dir / "WorldApart.exe").is_file(), "WorldApart.exe MUST be preserved!")

            # 2) Python whitelist deploy + rule matching (3860456011 -> XianGeTrainer F8, 3849124280 -> WorldApartTrainer F6)
            state = load_state(paths)
            for mid in ("3817030666", "3821078180", "3860456011", "3849124280", "3837637669"):
                state["enabled_mods"][mid] = True
            save_state(paths, state)

            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=state, rules=rules)
            mod_map = {m.id: m for m in mods}
            self.assertEqual(mod_map["3860456011"].rule_id, "XianGeTrainer")
            self.assertIn("F8", mod_map["3860456011"].hotkeys)
            self.assertEqual(mod_map["3849124280"].rule_id, "WorldApartTrainer")
            self.assertIn("F6", mod_map["3849124280"].hotkeys)

            conflicts = analyze_conflicts(mods, paths, rules=rules)
            c_dump = json.dumps([c.to_dict() for c in conflicts], ensure_ascii=False)
            self.assertIn("3860456011", c_dump)
            self.assertIn("F8", c_dump, "Expected F8 hotkey collision between 3860456011 and 3837637669")
            self.assertIn("3849124280", c_dump, "Expected mutual exclusion conflict between 3860456011 and 3849124280")

            dep = deploy_mods(paths, mods, state, install_bepinex_if_missing=False)
            self.assertTrue(dep.success, dep.errors)
            self.assertFalse((ws.game_dir / "安装说明.txt").exists())
            self.assertFalse((ws.game_dir / "使用教程.txt").exists())
            self.assertFalse((ws.game_dir / "cover.jpg.bak").exists())
            self.assertFalse((ws.game_dir / "更新日志.bak").exists())
            self.assertFalse((ws.game_dir / "诊断.exe").exists())
            self.assertFalse((ws.game_dir / "写卡小工具").exists())
            self.assertTrue((ws.manager_data_dir / "tools" / "3821078180" / "诊断.exe").is_file())
            self.assertTrue((ws.manager_data_dir / "tools" / "3821078180" / "写卡小工具" / "写卡小工具.exe").is_file())
            self.assertTrue((ws.game_dir / "A1IndexTTSMod" / "preset.json").is_file())
            self.assertTrue(player_note.is_file())

            # 2b) #447/#450: data/tools/<mod_id>/<rel> byte-size-matched self-heal EVEN WITHOUT manifest record!
            # Seed unrecorded legacy copies of 诊断.exe & 写卡小工具/写卡小工具.exe matching data/tools/ size,
            # PLUS a size-mismatched custom 诊断_custom.txt (should NOT match) and a size-mismatched copy!
            tools_diag = ws.manager_data_dir / "tools" / "3821078180" / "诊断.exe"
            tools_card = ws.manager_data_dir / "tools" / "3821078180" / "写卡小工具" / "写卡小工具.exe"
            (ws.game_dir / "诊断.exe").write_bytes(tools_diag.read_bytes())
            (ws.game_dir / "写卡小工具").mkdir(parents=True, exist_ok=True)
            (ws.game_dir / "写卡小工具" / "写卡小工具.exe").write_bytes(tools_card.read_bytes())
            # Strip non-BepInEx files from manifest so ONLY the data/tools/ mirror pass can clean them
            mf_no_clutter = load_manifest(paths)
            mf_no_clutter["deployed_mods"]["3821078180"]["files"] = [
                "BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll"
            ]
            save_manifest(paths, mf_no_clutter)

            tools_clean_res = cleanup_legacy_root_clutter_from_manifest(paths)
            self.assertGreaterEqual(len(tools_clean_res.get("cleaned_files", [])), 2, tools_clean_res)
            self.assertFalse((ws.game_dir / "诊断.exe").exists(), "Python tools-mirror self-heal must clean matching 诊断.exe")
            self.assertFalse((ws.game_dir / "写卡小工具").exists(), "Python tools-mirror self-heal must clean matching 写卡小工具/")
            self.assertTrue(tools_diag.is_file(), "data/tools/ copy must remain intact")
            self.assertTrue(tools_card.is_file(), "data/tools/ copy must remain intact")

            # Size-mismatched file in game_dir MUST NOT be deleted by tools-mirror self-heal!
            (ws.game_dir / "诊断.exe").write_bytes(tools_diag.read_bytes() + b"_PLAYER_MODIFIED_EXTRA")
            cleanup_legacy_root_clutter_from_manifest(paths)
            self.assertTrue((ws.game_dir / "诊断.exe").is_file(), "Size-mismatched file in game_dir must NEVER be deleted!")
            (ws.game_dir / "诊断.exe").unlink()

            # Post-deploy scan must show dirty=False for clean deployed mods
            after_py = {m.id: m for m in scan_all_mods(paths, state=state, rules=rules)}
            for mid in ("3817030666", "3821078180", "3837637669"):
                self.assertTrue(after_py[mid].deployed, f"{mid} should be deployed")
                self.assertFalse(after_py[mid].dirty, f"{mid} should have dirty=False after clean deploy")

            # 3) C# StandaloneModScanner + StandaloneFullDeployer.CleanupLegacyRootClutterFromManifest parity!
            (ws.game_dir / "安装说明.txt").write_text("OLD_CLUTTER_CS_1", encoding="utf-8")
            (ws.game_dir / "诊断.exe").write_bytes(b"MZ-OLD-CLUTTER-CS-2")
            (ws.game_dir / "写卡小工具").mkdir(parents=True, exist_ok=True)
            (ws.game_dir / "写卡小工具" / "写卡小工具.exe").write_bytes(b"MZ-OLD-CLUTTER-CS-3")
            mf_cs = load_manifest(paths)
            mf_cs["deployed_mods"]["3821078180"] = {
                "mod_type": "bepinex_zip",
                "files": [
                    "BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll",
                    "安装说明.txt",
                    "诊断.exe",
                    "写卡小工具/写卡小工具.exe",
                ],
            }
            save_manifest(paths, mf_cs)

            program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V141_ASSERT: " + msg); }

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string managerDataDir = args[3];

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, managerRoot: null, managerDataDir: managerDataDir);
var rules = StandaloneNpcAndRulesDb.Load(paths);
var state = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath) ?? new JsonObject();

// 1) Manifest-only clutter cleanup
int cleaned = StandaloneFullDeployer.CleanupLegacyRootClutterFromManifest(paths);
Assert(cleaned >= 3, $"Expected >=3 cleaned legacy clutter files in C#, got {cleaned}");
Assert(!File.Exists(Path.Combine(gameDir, "安装说明.txt")), "C# did not clean 安装说明.txt");
Assert(!File.Exists(Path.Combine(gameDir, "诊断.exe")), "C# did not clean 诊断.exe");
Assert(!Directory.Exists(Path.Combine(gameDir, "写卡小工具")), "C# did not prune empty 写卡小工具 dir");
Assert(File.Exists(Path.Combine(gameDir, "my_notes.txt")), "C# MUST preserve player's own my_notes.txt!");
Assert(File.Exists(Path.Combine(gameDir, "WorldApart.exe")), "C# MUST preserve WorldApart.exe!");

// 2) workshop_ids-first rule matching: 3860456011 -> XianGeTrainer (F8), 3849124280 -> WorldApartTrainer (F6)
var mods = StandaloneModScanner.ScanAllMods(paths, state, rules).ToDictionary(m => m.Id, StringComparer.Ordinal);
Assert(mods["3860456011"].RuleId == "XianGeTrainer", "C# 3860456011 expected XianGeTrainer, got: " + mods["3860456011"].RuleId);
Assert(mods["3860456011"].Hotkeys.Contains("F8"), "C# 3860456011 must have hotkey F8");
Assert(mods["3849124280"].RuleId == "WorldApartTrainer", "C# 3849124280 expected WorldApartTrainer, got: " + mods["3849124280"].RuleId);
Assert(mods["3849124280"].Hotkeys.Contains("F6"), "C# 3849124280 must have hotkey F6");

// 3) Whitelist clean deploy keeps gameDir root spotless
var dep = StandaloneFullDeployer.DeployMods(paths, state, rules, installBepInExIfMissing: false);
Assert(dep.Success, "C# DeployMods failed: " + dep.Message);
Assert(!File.Exists(Path.Combine(gameDir, "安装说明.txt")), "C# DeployMods leaked 安装说明.txt");
Assert(!File.Exists(Path.Combine(gameDir, "使用教程.txt")), "C# DeployMods leaked 使用教程.txt");
Assert(!File.Exists(Path.Combine(gameDir, "诊断.exe")), "C# DeployMods leaked 诊断.exe");
Assert(!Directory.Exists(Path.Combine(gameDir, "写卡小工具")), "C# DeployMods leaked 写卡小工具");
Assert(File.Exists(Path.Combine(managerDataDir, "tools", "3821078180", "诊断.exe")), "C# must keep 诊断.exe in data/tools/");
Assert(File.Exists(Path.Combine(gameDir, "A1IndexTTSMod", "preset.json")), "C# must preserve whitelisted A1IndexTTSMod/");
Assert(File.Exists(Path.Combine(gameDir, "my_notes.txt")), "C# must preserve my_notes.txt after DeployMods");

// 4) #448/#451: data/tools/ byte-size-matched self-heal without manifest entries + size-mismatch guard!
string csToolsDiag = Path.Combine(managerDataDir, "tools", "3821078180", "诊断.exe");
string csToolsCard = Path.Combine(managerDataDir, "tools", "3821078180", "写卡小工具", "写卡小工具.exe");
File.Copy(csToolsDiag, Path.Combine(gameDir, "诊断.exe"), overwrite: true);
Directory.CreateDirectory(Path.Combine(gameDir, "写卡小工具"));
File.Copy(csToolsCard, Path.Combine(gameDir, "写卡小工具", "写卡小工具.exe"), overwrite: true);

int toolsCleaned = StandaloneFullDeployer.CleanupLegacyRootClutterFromManifest(paths);
Assert(toolsCleaned >= 2, $"Expected >=2 cleaned via C# data/tools/ mirror self-heal, got {toolsCleaned}");
Assert(!File.Exists(Path.Combine(gameDir, "诊断.exe")), "C# tools-mirror self-heal must remove matching 诊断.exe");
Assert(!Directory.Exists(Path.Combine(gameDir, "写卡小工具")), "C# tools-mirror self-heal must remove matching 写卡小工具/");
Assert(File.Exists(csToolsDiag) && File.Exists(csToolsCard), "C# must keep data/tools/ originals intact");

// Size-mismatched file in gameDir MUST be protected!
File.WriteAllBytes(Path.Combine(gameDir, "诊断.exe"), File.ReadAllBytes(csToolsDiag).Concat(new byte[] { 1, 2, 3 }).ToArray());
StandaloneFullDeployer.CleanupLegacyRootClutterFromManifest(paths);
Assert(File.Exists(Path.Combine(gameDir, "诊断.exe")), "C# tools-mirror self-heal must NEVER delete size-mismatched file!");
File.Delete(Path.Combine(gameDir, "诊断.exe"));

Console.WriteLine("CS_V141_WHITELIST_SELFHEAL_AND_XIANGE_F8_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V141CleanDeployAndRulesHarness",
            )
            self.assertEqual(proc.returncode, 0, f"C# v1.4.1 harness failed:\n{proc.stdout}\n{proc.stderr}")
            self.assertIn("CS_V141_WHITELIST_SELFHEAL_AND_XIANGE_F8_OK", proc.stdout)


if __name__ == "__main__":
    unittest.main()
