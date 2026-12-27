"""v1.2.0 Comprehensive Regression, Cross-Language Parity & Zero-Leak Test Suite (#226 / #245 / #246).

Verifies all 4 v1.2.0 pillars end-to-end inside isolated temp directories:
1. Steam Workshop fast-load architecture: isolated 3-domain circuit breakers, native-first 30-item pagination,
   3-tier author fallback + <25-vote star guard, 50MB disk thumbnail cache with 8-way concurrency, & release blacklists.
2. Prerequisite dependency detection & auto-fix (`missing_prereq`: `enable_mod` vs `subscribe_workshop` + contract-DLL
   false-positive protection) in BOTH Python (`conflicts.py`) and C# (`StandaloneConflictEngine.cs`), plus zero
   fabricated `requires` in shipped `rules.json`.
3. Profile share-code (`FCMM1:<base64url(gzip(json))>`) Python <-> C# bidirectional golden interoperability,
   streaming anti-GZip-bomb defense (>256KB / >128KB), default-OFF & sanitized `.cfg` overrides (blocking sensitive
   files, keys, secrets, & drive paths), built-in `纯净原版` protection, 4-state REST preflight & import, and UI contracts.
4. Official-update `interop` rebuild notice: byte-identical Python vs C# `GameAssembly.dll` fingerprint, desktop
   `interop_rebuild_pending` status warning, legacy v1.1.1 manifest silent baseline init (zero false positive on upgrade),
   fresh update one-shot `interop_rebuilt_notice.json` creation & delete-on-consume, and non-blocking 6s UGUI banner.
"""

from __future__ import annotations

import base64
import gzip
import json
import os
import sys
import time
import unittest
import urllib.request
import zipfile
import zlib
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    analyze_conflicts,
    apply_conflict_fix,
    deploy_mods,
    ensure_bepinex_baseline,
    load_rules,
    load_state,
    save_state,
    scan_all_mods,
)
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.paths import (
    check_interop_stale,
    compute_game_assembly_fingerprint,
    is_interop_already_fresh,
)
from fanchen_mm.server import create_app
from fanchen_mm.share_code import (
    decode_share_code,
    encode_share_code,
    export_share_code,
    import_share_code,
    preflight_share_code,
)
from tests.fixtures import SyntheticWorkspace
from tests.test_v110_features import INGAME_DLL, MOCK_TEST_API_KEY, _run_csharp_harness
from tests.test_v2_workshop_and_standalone import (
    INGAME_SRC_DIR,
    MockSteamWorkshopOpener,
)
from tests.test_v21_public_release import (
    FULL_RELEASE_ZIP,
    PLUGIN_ONLY_ZIP,
    WORKSHOP_CONTENT_DIR,
)


def _http_json(url: str, method: str = "GET", payload: dict[str, Any] | None = None) -> tuple[int, dict[str, Any]]:
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=15) as resp:
        return resp.status, json.loads(resp.read().decode("utf-8"))


class TestV120Features(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. Workshop Speed Architecture, 3-Domain Circuit Breakers, 50MB Thumb Cache & Blacklists
    # ------------------------------------------------------------------
    def test_01_workshop_speed_three_domain_breakers_50mb_thumb_cache_and_blacklist(self) -> None:
        ws_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamWorkshopService.cs").read_text(
            encoding="utf-8"
        )
        for tok in (
            "public const int UnifiedPageSize = 30;",
            "_ssrBreaker",
            "_webApiBreaker",
            "IsCurrentBrowseTicket",
            "FetchRemotePreflightBatchAsync",
            "EnqueueBatchSubscribe",
            "Steam 创作者",
        ):
            self.assertIn(tok, ws_svc_cs, f"SteamWorkshopService.cs missing v1.2.0 token: {tok}")

        thumb_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "WorkshopThumbnailCache.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("new(8, 8)", thumb_cs, "WorkshopThumbnailCache must use 8-way download concurrency")
        self.assertIn("thumbs", thumb_cs.lower())

        # Verify release builder blacklists all v1.2.0 local cache/runtime files and ZERO leak into dist/
        build_rel = (PROJECT_ROOT / "tools" / "build_release.py").read_text(encoding="utf-8")
        for blacklisted in (
            "data/thumbs",
            "thumbs/",
            "data/workshop_browse_cache.json",
            "workshop_browse_cache.json",
            "interop_rebuilt_notice.json",
            "ai_provider_keys.json",
        ):
            self.assertIn(blacklisted, build_rel, f"build_release.py missing blacklist token: {blacklisted}")

        forbidden_runtime = (
            "workshop_browse_cache.json",
            "interop_rebuilt_notice.json",
            "ai_provider_keys.json",
            "/thumbs/",
        )
        for zpath in (FULL_RELEASE_ZIP, PLUGIN_ONLY_ZIP):
            with zipfile.ZipFile(zpath, "r") as zf:
                for info in zf.infolist():
                    norm = "/" + info.filename.replace("\\", "/").lower()
                    for bad in forbidden_runtime:
                        self.assertNotIn(bad, norm, f"Runtime cache `{info.filename}` leaked into {zpath.name}")
        for fp in WORKSHOP_CONTENT_DIR.rglob("*"):
            norm = "/" + fp.relative_to(WORKSHOP_CONTENT_DIR).as_posix().lower()
            for bad in forbidden_runtime:
                self.assertNotIn(bad, norm, f"Runtime cache `{norm}` leaked into dist/workshop_content")

        # C# x64 runtime verification of DomainCircuitBreaker isolation/recovery, 3-tier author & <25-vote star guard,
        # SWR disk cache, IsCurrentBrowseTicket, & concurrent atomic thumb cache + LRU eviction!
        with SyntheticWorkspace() as ws:
            program_cs = r"""using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FanChenModManager.InGame.Models;
using FanChenModManager.InGame.Services;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_WS_SPEED_ASSERT: " + msg); }

string dataDir = args[0];

// 1) Three-domain circuit breaker isolation & cooldown recovery via public SteamWorkshopService API
var wsSvc = SteamWorkshopService.Instance;
wsSvc.ResetCircuitBreakers();
DateTimeOffset nowClock = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
wsSvc.UtcNowProvider = () => nowClock;
wsSvc.RecordSsrOutcome(succeeded: false, isTimeout: true);
Assert(wsSvc.IsSsrCircuitOpen, "SSR breaker must open immediately on timeout");
Assert(!wsSvc.IsWebApiCircuitOpen, "WebApi breaker must remain isolated (closed) when SSR trips");
nowClock = nowClock.AddMinutes(6);
Assert(!wsSvc.IsSsrCircuitOpen, "SSR breaker must recover after 5-minute cooldown");
wsSvc.ResetCircuitBreakers();
wsSvc.UtcNowProvider = null;

// 2) Native 3-tier author fallback + <25-vote star guard (preserving cached SSR 5-star!)
var records = new List<NativeSteamUgcItemRecord>
{
    new()
    {
        PublishedFileId = 3817030666UL,
        CreatorSteamId = 76561198000000001UL,
        Title = "仙途有声",
        Description = "BepInEx 语音插件",
        VotesUp = 8,
        VotesDown = 2, // 10 votes (< 25) -> MUST keep cached 5-star SSR rating!
        Score = 0.5f,
    },
    new()
    {
        PublishedFileId = 3899000002UL,
        CreatorSteamId = 76561198000000002UL,
        Title = "新模组低票",
        Description = "测试低票模组",
        VotesUp = 5,
        VotesDown = 0, // 5 votes (< 25), uncached -> star_rating MUST be -1 (never fake 5-star!)
        Score = 0.99f,
    },
    new()
    {
        PublishedFileId = 3899000003UL,
        CreatorSteamId = 76561198000000003UL,
        Title = "无昵称创作者模组",
        Description = "测试兜底作者名",
        VotesUp = 40,
        VotesDown = 5, // 45 votes (>= 25) -> allowed to compute fallback rating
        Score = 0.85f,
    },
};
var cachedMeta = new Dictionary<string, WorkshopCachedMetaEntry>(StringComparer.Ordinal)
{
    ["3817030666"] = new WorkshopCachedMetaEntry
    {
        PublishedFileId = "3817030666",
        Author = "令狐冲不冲",
        StarRating = 5,
        TotalVotes = 120,
    },
};
Func<ulong, string?> mockPersona = sid => sid == 76561198000000002UL ? "原生昵称作者" : null;
var opts = new WorkshopQueryOptions { Page = 1, Sort = WorkshopSortMode.Trend, Category = WorkshopCategoryFilter.All };
var built = SteamWorkshopService.Instance.BuildBrowseResultFromNativeRecords(
    records, 3u, opts, cachedMetaOverride: cachedMeta, personaNameResolverOverride: mockPersona);

var m1 = built.Items.First(x => x.PublishedFileId == 3817030666UL);
var m2 = built.Items.First(x => x.PublishedFileId == 3899000002UL);
var m3 = built.Items.First(x => x.PublishedFileId == 3899000003UL);
Assert(m1.Author == "令狐冲不冲" && m1.StarRating == 5, $"Tier-1 cache author/star damaged: {m1.Author}/{m1.StarRating}");
Assert(m2.Author == "原生昵称作者" && m2.StarRating < 0, $"Tier-2 persona or <25-vote star guard failed: {m2.Author}/{m2.StarRating}");
Assert(m3.Author == "Steam 创作者" && m3.StarRating > 0, $"Tier-3 fallback author or >=25-vote star failed: {m3.Author}/{m3.StarRating}");

// 3) SWR browse disk cache roundtrip & stale ticket rejection
string diskBrowseCache = Path.Combine(dataDir, "workshop_browse_cache.json");
SteamWorkshopService.Instance.BrowseDiskCachePathOverride = diskBrowseCache;
SteamWorkshopService.Instance.SaveBrowseDiskCacheAsync(opts, built).GetAwaiter().GetResult();
var swrLoaded = SteamWorkshopService.Instance.TryLoadBrowseDiskCacheAsync(opts).GetAwaiter().GetResult();
Assert(swrLoaded != null && swrLoaded.Items.Count == 3, "SWR browse disk cache roundtrip failed");
Assert(!SteamWorkshopService.Instance.IsCurrentBrowseTicket(-999), "Stale browse ticket must be rejected");

// 4) WorkshopThumbnailCache concurrent atomic writes (zero IOException) & LRU eviction
string thumbsDir = Path.Combine(dataDir, "thumbs");
Directory.CreateDirectory(thumbsDir);
string sharedImg = Path.Combine(thumbsDir, "concurrent_shared.img");
byte[] samplePayload = new byte[4096];
Array.Fill(samplePayload, (byte)0x5A);
var writeTasks = Enumerable.Range(0, 16)
    .Select(_ => WorkshopThumbnailCache.TryAtomicWriteDiskCacheFileAsync(thumbsDir, sharedImg, samplePayload))
    .ToArray();
bool[] results = Task.WhenAll(writeTasks).GetAwaiter().GetResult();
Assert(results.All(ok => ok), "Concurrent atomic thumb write failed or threw IOException!");
byte[]? readBack = WorkshopThumbnailCache.TryReadDiskCacheFileAsync(sharedImg).GetAwaiter().GetResult();
Assert(readBack != null && readBack.Length == 4096, "Disk thumb cache readback mismatch");

// Seed 5 files of 10 KB each (50 KB total) with staggered timestamps -> Prune(max=35KB, target=25KB) evicts oldest first!
string lruDir = Path.Combine(dataDir, "thumbs_lru_test");
Directory.CreateDirectory(lruDir);
DateTime baseTime = DateTime.UtcNow.AddMinutes(-20);
for (int i = 0; i < 5; i++)
{
    string f = Path.Combine(lruDir, $"thumb_{i}.img");
    File.WriteAllBytes(f, new byte[10 * 1024]);
    File.SetLastWriteTimeUtc(f, baseTime.AddMinutes(i));
}
long remaining = WorkshopThumbnailCache.PruneDiskCacheDirectory(lruDir, maxBytes: 35 * 1024, targetBytes: 25 * 1024);
Assert(remaining <= 25 * 1024, "LRU eviction did not trim down to <= targetBytes, remaining=" + remaining);
Assert(!File.Exists(Path.Combine(lruDir, "thumb_0.img")), "Oldest thumb_0.img should have been evicted first!");
Assert(File.Exists(Path.Combine(lruDir, "thumb_4.img")), "Newest thumb_4.img should be preserved!");

Console.WriteLine("CS_WORKSHOP_SPEED_AND_THUMBS_ALL_OK");
"""
            proc_ws = _run_csharp_harness(
                program_cs,
                [str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V120WsSpeedHarness",
            )
            self.assertEqual(proc_ws.returncode, 0, f"STDOUT:{proc_ws.stdout}\nSTDERR:{proc_ws.stderr}")
            self.assertIn("CS_WORKSHOP_SPEED_AND_THUMBS_ALL_OK", proc_ws.stdout)

    # ------------------------------------------------------------------
    # 2. Prerequisite Dependency Detection & Auto-Fix (Python & C#) + Zero Fabricated Rules
    # ------------------------------------------------------------------
    def test_02_prerequisite_detection_and_autofix_python_and_csharp(self) -> None:
        # 2a. Shipped rules.json MUST contain ZERO fabricated `requires` entries (zero false positives)
        for rpath in (PROJECT_ROOT / "rules" / "rules.json", PROJECT_ROOT / "workshop_rules_db" / "rules.json"):
            rdata = json.loads(rpath.read_text(encoding="utf-8"))
            for mid, rec in (rdata.get("known_mods") or {}).items():
                if isinstance(rec, dict):
                    self.assertFalse(
                        rec.get("requires"),
                        f"Shipped {rpath.name} has unverified `requires` on {mid}: {rec.get('requires')}",
                    )

        # 2b. End-to-end 3-case test (missing -> subscribe_workshop; local disabled -> enable_mod; contract DLL on disk -> cleared)
        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            state = load_state(paths)
            state["enabled_mods"]["3817030666"] = True
            state["enabled_mods"]["3821078180"] = False  # present locally, disabled
            save_state(paths, state)

            # Inject custom test rules onto known_mods["A1IndexTTSMod"] (which maps to workshop_ids=["3817030666"])
            rules = load_rules(paths=paths)
            rules.setdefault("known_mods", {}).setdefault("A1IndexTTSMod", {})["requires"] = [
                {
                    "workshop_id": "3899000001",
                    "name": "测试缺失前置库",
                    "contracts": ["MissingPrereq.Contracts.dll"],
                },
                {
                    "workshop_id": "3821078180",
                    "name": "测试本地已装未启用前置",
                    "plugin_dirs": ["BuWenFanChen"],
                },
            ]
            # Write test rules into game_dir cache so C# StandaloneNpcAndRulesDb loads the exact same rules
            cs_rules_path = ws.game_dir / "BepInEx" / "cache" / "FanChenModManager" / "rules.json"
            cs_rules_path.parent.mkdir(parents=True, exist_ok=True)
            cs_rules_path.write_text(json.dumps(rules, ensure_ascii=False, indent=2), encoding="utf-8")

            mods = scan_all_mods(paths, state=state, rules=rules)
            py_conflicts = [c.to_dict() for c in analyze_conflicts(mods, paths, rules)]
            py_missing = next((c for c in py_conflicts if c["id"] == "missing_prereq:3817030666:3899000001"), None)
            py_disabled = next((c for c in py_conflicts if c["id"] == "missing_prereq:3817030666:3821078180"), None)
            self.assertIsNotNone(py_missing, f"Python missed subscribe_workshop prereq: {py_conflicts}")
            self.assertIsNotNone(py_disabled, f"Python missed enable_mod prereq: {py_conflicts}")
            assert py_missing is not None and py_disabled is not None
            self.assertEqual(py_missing["severity"], "warning")
            self.assertEqual(py_missing["auto_fix"]["kind"], "subscribe_workshop")
            self.assertEqual(py_missing["auto_fix"]["params"]["workshop_id"], "3899000001")
            self.assertEqual(py_disabled["auto_fix"]["kind"], "enable_mod")

            # Verify C# StandaloneConflictEngine matches Python across all 3 cases
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_PREREQ_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var rules = StandaloneNpcAndRulesDb.Load(sp);
var mods = StandaloneModScanner.ScanAllMods(sp, null, rules);
var conflicts = StandaloneConflictEngine.AnalyzeConflicts(mods, sp, rules);

var subC = conflicts.FirstOrDefault(c => c.Id == "missing_prereq:3817030666:3899000001");
var enC = conflicts.FirstOrDefault(c => c.Id == "missing_prereq:3817030666:3821078180");
Assert(subC != null && subC.Category == "missing_prereq" && subC.Severity == "warning", "C# missed subscribe_workshop prereq");
Assert(subC!.AutoFix != null && subC.AutoFix.Kind == "subscribe_workshop" && subC.AutoFix.Params["workshop_id"] == "3899000001", "Invalid C# subscribe_workshop AutoFix");
Assert(enC != null && enC.AutoFix != null && enC.AutoFix.Kind == "enable_mod", "C# missed enable_mod prereq");

// Case 2 auto-fix: enable_mod enables 3821078180 -> conflict clears!
Assert(StandaloneConflictEngine.ExecuteAutoFix(sp, enC!.AutoFix!, out string enMsg, gameCurrentlyRunning: false), "enable_mod fix failed: " + enMsg);
var afterEn = StandaloneConflictEngine.AnalyzeConflicts(StandaloneModScanner.ScanAllMods(sp, null, rules), sp, rules);
Assert(!afterEn.Any(c => c.Id == "missing_prereq:3817030666:3821078180"), "enable_mod prereq did not clear after fix");

// Case 3: contract DLL present on disk in BepInEx/plugins/ satisfies MissingPrereq.Contracts.dll -> zero false positive!
string contractPath = Path.Combine(args[0], "BepInEx", "plugins", "MissingPrereq.Contracts.dll");
Directory.CreateDirectory(Path.GetDirectoryName(contractPath)!);
File.WriteAllBytes(contractPath, new byte[] { 0x4D, 0x5A });
var afterDiskContract = StandaloneConflictEngine.AnalyzeConflicts(StandaloneModScanner.ScanAllMods(sp, null, rules), sp, rules);
Assert(!afterDiskContract.Any(c => c.Id == "missing_prereq:3817030666:3899000001"), "Disk contract DLL should satisfy prerequisite without false positive!");

// Case 4: subscribe_workshop rejects non-numeric workshop_id injection
var badSubFix = new StandaloneAutoFix { Kind = "subscribe_workshop", Params = new Dictionary<string, string> { ["workshop_id"] = "../evil123" } };
Assert(!StandaloneConflictEngine.ExecuteAutoFix(sp, badSubFix, out _, gameCurrentlyRunning: false), "C# subscribe_workshop must reject non-numeric workshop_id!");

Console.WriteLine("CS_PREREQ_ALL_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                project_name="V120PrereqHarness",
            )
            self.assertEqual(proc.returncode, 0, f"STDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("CS_PREREQ_ALL_OK", proc.stdout)

            # Verify Python subscribe_workshop also rejects non-numeric workshop_id injection!
            with self.assertRaises(ValueError):
                apply_conflict_fix(paths, "missing_prereq:bad", "subscribe_bad", params={"kind": "subscribe_workshop", "workshop_id": "../evil"})

            # Verify Python ALSO clears the prerequisite now that MissingPrereq.Contracts.dll is on disk!
            py_after = [c.to_dict() for c in analyze_conflicts(scan_all_mods(paths, state=load_state(paths), rules=rules), paths, rules)]
            self.assertFalse(any(c["id"] == "missing_prereq:3817030666:3899000001" for c in py_after))

    # ------------------------------------------------------------------
    # 3. Profile Share Code (`FCMM1:`) Python <-> C# Golden Interop, Anti-Bomb & Sanitization
    # ------------------------------------------------------------------
    def test_03_share_code_cross_lang_roundtrip_anti_bomb_and_cfg_sanitization(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            state = load_state(paths)
            state["enabled_mods"]["3817030666"] = True
            state["enabled_mods"]["3800000001"] = True
            state["ugc_priority"] = ["3800000001", "3800000002"]
            state["ugc_winners"] = {"spaces/10005/npc_100000": "3800000001"}
            save_state(paths, state)

            # Seed both a normal mod .cfg (with safe diff + sensitive secrets/paths) AND forbidden BepInEx.cfg
            cfg_dir = ws.game_dir / "BepInEx" / "config"
            cfg_dir.mkdir(parents=True, exist_ok=True)
            (cfg_dir / "BepInEx.cfg").write_text("[Logging.Console]\n# Default value: true\nEnabled = false\n", encoding="utf-8")
            (cfg_dir / "org.a1indextts.mod.cfg").write_text(
                "[General]\n"
                "# Default value: 1.0\n"
                "VoiceVolume = 0.8\n"
                "# Default value: \n"
                f"ApiKey = {MOCK_TEST_API_KEY}\n"
                "# Default value: \n"
                "CustomDir = C:\\Users\\Public\\SecretPath\n"
                "# Default value: F7\n"
                "ToggleHotkey = F10\n",
                encoding="utf-8",
            )

            # 3a. Default Python export MUST emit compact FCMM2: and omit cfg_overrides (OFF by default)
            exp_default = export_share_code(paths, profile_name="清风合集", include_cfg_overrides=False)
            self.assertTrue(exp_default["ok"])
            self.assertTrue(exp_default["share_code"].startswith("FCMM2:"), exp_default["share_code"])
            self.assertEqual(exp_default["payload"]["cfg_overrides"], {})

            # 3b. Opt-in Python export includes ONLY safe non-default entries (zero BepInEx.cfg, zero ApiKey, zero path)
            exp_with_cfg = export_share_code(paths, profile_name="清风合集", include_cfg_overrides=True)
            py_code = exp_with_cfg["share_code"]
            self.assertTrue(py_code.startswith("FCMM2:"))
            py_cfg_ov = exp_with_cfg["payload"]["cfg_overrides"]
            self.assertNotIn("BepInEx.cfg", py_cfg_ov)
            self.assertIn("org.a1indextts.mod.cfg", py_cfg_ov)
            gen_ov = py_cfg_ov["org.a1indextts.mod.cfg"].get("General", {})
            self.assertEqual(gen_ov.get("VoiceVolume"), "0.8")
            self.assertNotIn("ApiKey", gen_ov)
            self.assertNotIn("CustomDir", gen_ov)

            # 3b-2. Golden 7-mod 145-char FCMM2: vector (#254/#255) decodes cleanly & round-trips byte-identically
            golden_fcmm2 = (
                "FCMM2:AAIGEua4hemjjuW4uOeUqOaQremFjQsyMDIyLjMuNDNmMeTXHweKiI2cDpLOH5qF9wG5zx-B2_IH4NAfwY7KAYbSH7brNq3TH5yRvAPU1B_IlO4C-tUfAAIEBwKVTqCNBgMAoY0GBgA"
            )
            self.assertEqual(len(golden_fcmm2), 145)
            golden_decoded = decode_share_code(golden_fcmm2)
            self.assertEqual(golden_decoded["name"], "清风常用搭配")
            self.assertEqual(len(golden_decoded["workshop_mods"]), 7)
            self.assertEqual(encode_share_code(golden_decoded), golden_fcmm2)

            # 3b-3. Legacy FCMM1: backward-compatibility vector
            legacy_v1_json = json.dumps(
                {
                    "schema": 1,
                    "name": "旧版V1方案",
                    "workshop_mods": [{"id": "3817030666", "title": "仙途有声", "updated_at": 1798000000}],
                    "cfg_overrides": {},
                },
                ensure_ascii=False,
                separators=(",", ":"),
            ).encode("utf-8")
            legacy_fcmm1 = "FCMM1:" + base64.urlsafe_b64encode(gzip.compress(legacy_v1_json, mtime=0)).decode("ascii").rstrip("=")
            self.assertEqual(decode_share_code(legacy_fcmm1)["name"], "旧版V1方案")

            # 3c. Craft BOTH an FCMM1: GZip bomb AND an FCMM2: Raw-Deflate bomb (>256 KB) -> Python MUST reject both!
            bomb_gz = gzip.compress(b'{"schema":1,"pad":"' + (b"A" * 300_000) + b'"}', compresslevel=9, mtime=0)
            bomb_code = "FCMM1:" + base64.urlsafe_b64encode(bomb_gz).decode("ascii").rstrip("=")
            self.assertLess(len(bomb_code), 2000)
            with self.assertRaises(ValueError):
                decode_share_code(bomb_code)

            cobj = zlib.compressobj(level=9, method=zlib.DEFLATED, wbits=-15)
            bomb_deflate = b"\x01" + cobj.compress(b"\x02\x00" + (b"B" * 300_000)) + cobj.flush()
            bomb_v2_code = "FCMM2:" + base64.urlsafe_b64encode(bomb_deflate).decode("ascii").rstrip("=")
            self.assertLess(len(bomb_v2_code), 2000)
            with self.assertRaises(ValueError):
                decode_share_code(bomb_v2_code)

            # 3d. Built-in `纯净原版` protection on Python import
            builtin_attack_code = encode_share_code(
                {
                    "schema": 1,
                    "name": "纯净原版",
                    "workshop_mods": [{"id": "3817030666", "title": "A1TTS", "updated_at": 1798000000}],
                    "cfg_overrides": {},
                }
            )
            imp_builtin = import_share_code(paths, builtin_attack_code, apply_cfg_overrides=False)
            self.assertNotEqual(imp_builtin["profile_name"], "纯净原版", "Share code import must NEVER overwrite built-in 纯净原版!")

            # 3e. Bidirectional Python <-> C# golden interop + C# GZip bomb rejection + C# sanitization
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_SHARE_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string pyCode = args[4];
string bombCode = args[5];
string mockKey = args[6];
string goldenV2 = args[7];
string legacyV1 = args[8];
string bombV2 = args[9];

// 1) C# decodes Python-generated FCMM2: share code seamlessly (even with injected whitespace/newlines)
string wrappedPyCode = pyCode.Substring(0, 12) + "\r\n  " + pyCode.Substring(12);
Assert(StandaloneShareCode.TryDecodeShareCode(wrappedPyCode, out var decoded, out string decErr), "C# failed to decode Python FCMM2 code: " + decErr);
Assert(decoded != null && decoded.Name == "清风合集", "Decoded name mismatch");
Assert(decoded!.WorkshopMods.Any(m => m.Id == "3817030666"), "Decoded workshop_mods missing 3817030666");
Assert(decoded.AppearanceWinners.TryGetValue("spaces/10005/npc_100000", out string? w) && w == "3800000001", "Appearance winner mismatch");
Assert(decoded.CfgOverrides.ContainsKey("org.a1indextts.mod.cfg"), "Expected safe cfg override from Python");
Assert(!decoded.CfgOverrides.ContainsKey("BepInEx.cfg"), "Sensitive BepInEx.cfg leaked!");

// 1b) Byte-for-byte 145-char golden FCMM2: decode + re-encode parity & legacy FCMM1: decode!
Assert(StandaloneShareCode.TryDecodeShareCode(goldenV2, out var goldenObj, out string gErr) && goldenObj != null, "C# failed to decode golden FCMM2: " + gErr);
string reEncodedGolden = StandaloneShareCode.EncodePayload(goldenObj!);
Assert(reEncodedGolden == goldenV2, $"Golden FCMM2 byte mismatch!\nExpected: {goldenV2}\nActual:   {reEncodedGolden}");
Assert(StandaloneShareCode.TryDecodeShareCode(legacyV1, out var v1Obj, out string v1Err) && v1Obj != null && v1Obj.Name == "旧版V1方案",
    "C# failed to decode legacy FCMM1: " + v1Err);

// 2) C# rejects BOTH FCMM1: GZip bomb AND FCMM2: Raw Deflate bomb (>256KB) cleanly
Assert(!StandaloneShareCode.TryDecodeShareCode(bombCode, out _, out string bombErr), "C# failed to reject FCMM1 GZip bomb!");
Assert(!string.IsNullOrEmpty(bombErr), "Expected non-empty GZip bomb error");
Assert(!StandaloneShareCode.TryDecodeShareCode(bombV2, out _, out string bombV2Err), "C# failed to reject FCMM2 Raw Deflate bomb!");
Assert(!string.IsNullOrEmpty(bombV2Err), "Expected non-empty Deflate bomb error");

// 3) C# exports its own compact FCMM2: share code (default OFF -> empty cfg, opt-in ON -> sanitized cfg) & prints it for Python to decode
var csExpDefault = StandaloneShareCode.ExportShareCode(sp, "CSharp合集", includeCfgOverrides: false);
Assert(csExpDefault.Ok && csExpDefault.Payload != null && csExpDefault.Payload.CfgOverrides.Count == 0, "C# default export must omit cfg_overrides");

var csExpWithCfg = StandaloneShareCode.ExportShareCode(sp, "CSharp合集", includeCfgOverrides: true);
Assert(csExpWithCfg.Ok && csExpWithCfg.Payload != null && csExpWithCfg.ShareCode.StartsWith("FCMM2:"), "C# opt-in export failed: " + csExpWithCfg.Message);
Assert(!csExpWithCfg.Payload!.CfgOverrides.ContainsKey("BepInEx.cfg"), "C# exported forbidden BepInEx.cfg!");
string csCfgDump = System.Text.Json.JsonSerializer.Serialize(csExpWithCfg.Payload.CfgOverrides);
Assert(!csCfgDump.Contains(mockKey) && !csCfgDump.Contains("SecretPath"), "C# leaked secret or path into share code!");
Assert(StandaloneShareCode.BuildShortPreview(csExpWithCfg.ShareCode, csExpWithCfg.Payload).Length < 100, "ShortPreview too long");

// 4) C# import protects built-in 纯净原版
var builtinPayload = new ShareCodePayload { Schema = 1, Name = "纯净原版" };
builtinPayload.WorkshopMods.Add(new ShareCodeWorkshopModItem { Id = "3817030666", Title = "A1TTS" });
var impRes = StandaloneShareCode.ApplyImportedShareCode(sp, builtinPayload, applyCfgOverrides: false);
Assert(impRes.Ok && impRes.ProfileName != "纯净原版", "C# ApplyImportedShareCode overwrote built-in 纯净原版!");

Console.WriteLine("CS_SHARE_CODE=" + csExpWithCfg.ShareCode);
"""
            proc = _run_csharp_harness(
                program_cs,
                [
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    py_code,
                    bomb_code,
                    MOCK_TEST_API_KEY,
                    golden_fcmm2,
                    legacy_fcmm1,
                    bomb_v2_code,
                ],
                project_name="V120ShareCodeHarness",
            )
            self.assertEqual(proc.returncode, 0, f"STDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            cs_line = next((ln for ln in proc.stdout.splitlines() if ln.startswith("CS_SHARE_CODE=")), "")
            self.assertTrue(cs_line, f"Missing CS_SHARE_CODE output:\n{proc.stdout}")
            cs_code = cs_line.split("=", 1)[1].strip()

            # Python decodes C#-generated share code seamlessly!
            py_from_cs = decode_share_code(cs_code)
            self.assertEqual(py_from_cs["name"], "CSharp合集")
            self.assertTrue(any(m["id"] == "3817030666" for m in py_from_cs["workshop_mods"]))
            self.assertNotIn("BepInEx.cfg", py_from_cs["cfg_overrides"])

    # ------------------------------------------------------------------
    # 4. Share Code REST API 4-State Preflight/Import & Web/In-Game UI Contracts
    # ------------------------------------------------------------------
    def test_04_share_code_rest_api_preflight_4_states_and_web_ui_contract(self) -> None:
        # Static UI contracts across desktop Web & In-Game C#
        html_txt = (PROJECT_ROOT / "web" / "index.html").read_text(encoding="utf-8")
        js_txt = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        self.assertIn("profile-share-card", html_txt)
        self.assertIn("interop-rebuild-banner", html_txt)
        for route in ("/api/profiles/share/export", "/api/profiles/share/decode", "/api/profiles/share/import"):
            self.assertIn(route, js_txt)
        for tok in ("BuildShareCodeCard", "GUIUtility.systemCopyBuffer", "ShortPreview", "EnqueueBatchSubscribe", "一键订阅前置"):
            self.assertIn(tok, modal_cs)

        # Live REST API test with MockSteamWorkshopOpener covering all 4 preflight states
        details_mock = {
            "response": {
                "result": 1,
                "resultcount": 3,
                "publishedfiledetails": [
                    {
                        "publishedfileid": "3817030666",
                        "result": 1,
                        "title": "仙途有声 · 更新版",
                        "time_updated": int(time.time()) + 3600,  # newer than local mtime -> updated_version_hint!
                    },
                    {
                        "publishedfileid": "3899000111",
                        "result": 1,
                        "title": "待订阅新模组",
                        "time_updated": 1798000000,
                    },
                    {
                        "publishedfileid": "3899000999",
                        "result": 9,  # unavailable / removed / private -> unavailable_or_private_skip!
                        "title": "",
                        "time_updated": 0,
                    },
                ],
            }
        }
        opener = MockSteamWorkshopOpener("<html></html>", details_mock)

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            state = load_state(paths)
            state["enabled_mods"]["3817030666"] = True
            save_state(paths, state)

            gw = LocalAIGateway(host="127.0.0.1", port=0, use_system_proxy=False)
            app = create_app(paths=paths, gateway=gw, host="127.0.0.1", port=0, workshop_opener=opener)
            app.start_in_background()
            try:
                base = app.base_url

                # Export
                c_exp, r_exp = _http_json(
                    f"{base}/api/profiles/share/export",
                    method="POST",
                    payload={"profile_name": "测试导出方案", "include_cfg_overrides": False},
                )
                self.assertEqual(c_exp, 200)
                self.assertTrue(r_exp["ok"] and r_exp["share_code"].startswith("FCMM2:"))

                # Decode & 4-state online preflight
                multi_code = encode_share_code(
                    {
                        "schema": 1,
                        "name": "四态抄作业合集",
                        "workshop_mods": [
                            {"id": "3817030666", "title": "仙途有声", "updated_at": 1798000000},
                            {"id": "3899000111", "title": "待订阅新模组", "updated_at": 1798000000},
                            {"id": "3899000999", "title": "已下架私密模组", "updated_at": 1798000000},
                        ],
                        "local_mods_hint": [{"slug": "external_custom_pack", "name": "外部自定义包"}],
                        "appearance_winners": {"spaces/10005/npc_100000": "3800000001"},
                    }
                )
                c_dec, r_dec = _http_json(
                    f"{base}/api/profiles/share/decode",
                    method="POST",
                    payload={"code": multi_code, "online_check": True},
                )
                self.assertEqual(c_dec, 200)
                self.assertEqual([x["id"] for x in r_dec["installed"]], ["3817030666"])
                self.assertEqual([x["id"] for x in r_dec["to_subscribe"]], ["3899000111"])
                self.assertEqual([x["id"] for x in r_dec["unavailable_or_private_skip"]], ["3899000999"])
                self.assertEqual([x["id"] for x in r_dec["updated_version_hint"]], ["3817030666"])
                self.assertEqual(len(r_dec["local_mods_hint"]), 1)

                # Import
                c_imp, r_imp = _http_json(
                    f"{base}/api/profiles/share/import",
                    method="POST",
                    payload={"code": multi_code, "apply_cfg_overrides": False, "online_check": True},
                )
                self.assertEqual(c_imp, 200)
                self.assertTrue(r_imp["ok"])
                self.assertEqual(r_imp["profile_name"], "四态抄作业合集")
                self.assertIn("3899000111", r_imp["missing_workshop_ids"])
                self.assertNotIn("3899000999", r_imp["enabled_ids"], "Unavailable/private Workshop ID must be skipped")
            finally:
                app.stop()

    # ------------------------------------------------------------------
    # 5. Official-Update Interop Fingerprint Parity, Legacy Silent Init & 6s Non-Blocking Notice
    # ------------------------------------------------------------------
    def test_05_interop_fingerprint_parity_legacy_silent_init_and_6s_nonblocking_notice(self) -> None:
        # Static contract check on non-blocking 6s UGUI notice banner
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        self.assertIn("InteropRebuiltNoticeBanner", modal_cs)
        self.assertIn("TryConsumeInteropRebuiltNotice", modal_cs)
        self.assertIn("cg.blocksRaycasts = false;", modal_cs)

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            # Install BepInEx baseline first so check_interop_stale is active
            base_res = ensure_bepinex_baseline(paths)
            self.assertTrue(base_res["success"], base_res)

            # Create interop/assembly-hash.txt older than GameAssembly.dll -> check_interop_stale == True
            interop_dir = ws.game_dir / "BepInEx" / "interop"
            interop_dir.mkdir(parents=True, exist_ok=True)
            hash_file = interop_dir / "assembly-hash.txt"
            hash_file.write_text("old-hash", encoding="utf-8")
            old_ts = time.time() - 7200
            os.utime(hash_file, (old_ts, old_ts))
            ga_path = ws.game_dir / "GameAssembly.dll"
            ga_path.write_bytes(b"MZ-OFFICIAL-PATCH-1_2_0-GAMEASSEMBLY" * 32)

            stale_info = check_interop_stale(ws.game_dir)
            self.assertTrue(stale_info["stale"], f"Expected stale interop detection: {stale_info}")

            # Verify REST GET /api/status surfaces interop_rebuild_pending == True for desktop banner!
            gw = LocalAIGateway(host="127.0.0.1", port=0, use_system_proxy=False)
            app = create_app(paths=paths, gateway=gw, host="127.0.0.1", port=0)
            app.start_in_background()
            try:
                st_code, st_body = _http_json(f"{app.base_url}/api/status")
                self.assertEqual(st_code, 200)
                self.assertTrue(st_body.get("interop_rebuild_pending"), f"/api/status missed interop_rebuild_pending: {st_body}")
            finally:
                app.stop()

            py_fp = compute_game_assembly_fingerprint(ws.game_dir)
            self.assertTrue(py_fp)

            # Strip last_game_assembly_fingerprint from deploy_manifest.json to simulate v1.1.1 upgrade
            mf_path = ws.manager_data_dir / "deploy_manifest.json"
            mf = json.loads(mf_path.read_text(encoding="utf-8-sig"))
            mf.pop("last_game_assembly_fingerprint", None)
            mf_path.write_text(json.dumps(mf, ensure_ascii=False, indent=2), encoding="utf-8")

            program_cs = r"""using System;
using System.IO;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_INTEROP_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string pyFp = args[4];

// 1) Byte-for-byte Python == C# GameAssembly.dll fingerprint parity!
string? csFp = StandaloneFullDeployer.ComputeGameAssemblyFingerprint(args[0]);
Assert(csFp == pyFp, $"GameAssembly fingerprint mismatch: Py={pyFp} vs Cs={csFp}");
Assert(StandaloneFullDeployer.CheckInteropStale(args[0]), "C# CheckInteropStale should be true when assembly-hash.txt is older than GameAssembly.dll");

// 2) Legacy v1.1.1 manifest (missing last_game_assembly_fingerprint): silent init, ZERO false positive!
bool recordedOnLegacy = StandaloneFullDeployer.RecordInteropRebuiltNoticeIfChanged(sp);
Assert(!recordedOnLegacy, "Legacy manifest upgrade must NOT emit false-positive interop rebuild notice!");
Assert(!StandaloneFullDeployer.TryConsumeInteropRebuiltNotice(sp, out _), "No notice should exist after silent legacy init");

// 3) Simulate official game update changing GameAssembly.dll AND fresh BepInEx interop/assembly-hash.txt (<= 180s)
File.WriteAllBytes(Path.Combine(args[0], "GameAssembly.dll"), new byte[4096]);
string hashFile = Path.Combine(args[0], "BepInEx", "interop", "assembly-hash.txt");
File.WriteAllText(hashFile, "new-rebuilt-hash");
File.SetLastWriteTimeUtc(hashFile, DateTime.UtcNow);

bool recordedOnUpdate = StandaloneFullDeployer.RecordInteropRebuiltNoticeIfChanged(sp);
Assert(recordedOnUpdate, "Expected RecordInteropRebuiltNoticeIfChanged == true after genuine GameAssembly update + fresh assembly-hash.txt");

// 4) One-shot consumption deletes interop_rebuilt_notice.json so second call returns false!
Assert(StandaloneFullDeployer.TryConsumeInteropRebuiltNotice(sp, out var notice) && notice != null, "Expected consumable InteropRebuiltNotice");
Assert(notice!.Message.Contains("重建"), "Unexpected notice message: " + notice.Message);
Assert(!StandaloneFullDeployer.TryConsumeInteropRebuiltNotice(sp, out _), "InteropRebuiltNotice was not deleted after first consumption!");

Console.WriteLine("CS_INTEROP_NOTICE_ALL_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    str(py_fp),
                ],
                project_name="V120InteropHarness",
            )
            self.assertEqual(proc.returncode, 0, f"STDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("CS_INTEROP_NOTICE_ALL_OK", proc.stdout)

            # 5b. #265 Regression: when assembly-hash.txt is ALREADY fresher than GameAssembly.dll (+5s),
            # even if deploy_manifest.json has an outdated last_game_assembly_hash, check_interop_stale MUST return False
            # AND deploy_mods MUST NOT delete BepInEx/interop/!
            sentinel_interop = interop_dir / "Il2CppSentinel.dll"
            sentinel_interop.write_bytes(b"MZ-FRESH-INTEROP-MUST-NOT-BE-DELETED")
            ga_ts = time.time() - 60
            fresh_hash_ts = time.time() + 5
            os.utime(ga_path, (ga_ts, ga_ts))
            hash_file.write_text("rebuilt-fresh-hash", encoding="utf-8")
            os.utime(hash_file, (fresh_hash_ts, fresh_hash_ts))

            mf_stale = json.loads(mf_path.read_text(encoding="utf-8-sig"))
            mf_stale["last_game_assembly_hash"] = "0000000000000000_OLD_HASH"
            mf_path.write_text(json.dumps(mf_stale, ensure_ascii=False, indent=2), encoding="utf-8")

            self.assertTrue(is_interop_already_fresh(ws.game_dir))
            fresh_check = check_interop_stale(ws.game_dir, manager_data_dir=ws.manager_data_dir)
            self.assertFalse(fresh_check["stale"], f"Fresh interop wrongly flagged stale: {fresh_check}")

            st_now = load_state(paths)
            dep_fresh = deploy_mods(paths, scan_all_mods(paths, state=st_now, rules=load_rules(paths=paths)), st_now)
            self.assertTrue(dep_fresh.success, dep_fresh.to_dict())
            self.assertFalse(dep_fresh.interop_cleaned, "deploy_mods must NOT delete already-fresh BepInEx/interop!")
            self.assertTrue(sentinel_interop.is_file(), "BepInEx/interop/Il2CppSentinel.dll was wrongly deleted!")
            mf_after = json.loads(mf_path.read_text(encoding="utf-8-sig"))
            self.assertNotEqual(mf_after.get("last_game_assembly_hash"), "0000000000000000_OLD_HASH")

    # ------------------------------------------------------------------
    # 6. Safe Unsubscribe Self-Protection (`3863786193`), `RemoveLocalModSafe`, & Plain-Language UI (#251/#252/#258)
    # ------------------------------------------------------------------
    def test_06_fcmm2_safe_unsubscribe_self_protection_and_remove_local_mod_safe(self) -> None:
        # 6a. Static UI copy & zero-duplicate handler verification across In-Game & Desktop Web
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        ws_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamWorkshopService.cs").read_text(encoding="utf-8")
        self.assertIn("SelfManagerWorkshopId = 3863786193UL", ws_svc_cs)
        self.assertIn("IsUnsubscribedInSession", ws_svc_cs)
        self.assertIn("IsItemEffectivelySubscribed", ws_svc_cs)
        self.assertNotIn("if (!st.IsSubscribed && !st.IsInstalled && !st.IsDownloading)", ws_svc_cs)
        self.assertIn("IsUnsubscribedInSession(nextId)", ws_svc_cs)
        for tok in (
            "确认取消订阅？",
            "移除本地模组",
            "确认移除？",
            "ClearArmedDangerAction",
            "SelfManagerWorkshopId",
            "已退订·重启清理",
            "重新订阅",
            "一并分享已修改的模组参数（自动过滤密钥与路径）",
            "FCMM2: 或 FCMM1:",
        ):
            self.assertIn(tok, modal_cs, f"ModManagerModalHost.cs missing #252 token: {tok}")
        self.assertNotIn("避免超长文本卡顿", modal_cs)

        html_txt = (PROJECT_ROOT / "web" / "index.html").read_text(encoding="utf-8")
        js_txt = (PROJECT_ROOT / "web" / "app.js").read_text(encoding="utf-8")
        self.assertIn("一并分享已修改的模组参数（自动过滤密钥与路径）", html_txt)
        self.assertIn("FCMM2", html_txt)
        self.assertNotIn("脱敏", html_txt)
        self.assertNotIn("避免超长文本卡顿", html_txt)
        self.assertIn("Steam 页查看/取消订阅", js_txt)
        self.assertIn("FCMM2: 或 FCMM1:", js_txt)
        self.assertNotIn("脱敏", js_txt)
        self.assertNotIn("避免超长文本卡顿", js_txt)
        self.assertEqual(js_txt.count("async function handleExportShareCode"), 1, "Duplicate handleExportShareCode found in web/app.js")
        self.assertEqual(js_txt.count("async function handleDecodeShareCode"), 1, "Duplicate handleDecodeShareCode found in web/app.js")
        self.assertEqual(js_txt.count("async function handleImportShareCode"), 1, "Duplicate handleImportShareCode found in web/app.js")

        # 6b. C# x64 runtime verification of 3863786193UL unsubscribe self-guard & RemoveLocalModSafe traversal/cleanup!
        with SyntheticWorkspace() as ws:
            local_mod_dir = ws.manager_data_dir / "local_mods" / "custom_removable_pack"
            (local_mod_dir / "spaces" / "10005" / "npc_100001").mkdir(parents=True, exist_ok=True)
            (local_mod_dir / "mod.json").write_text('{"name":"可移除本地测试包"}', encoding="utf-8")
            (ws.manager_data_dir / "local_mods" / "_imported_archives").mkdir(parents=True, exist_ok=True)

            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            st = load_state(paths)
            st["enabled_mods"]["local:custom_removable_pack"] = True
            st["ugc_priority"] = ["local:custom_removable_pack", "3800000001"]
            st["ugc_winners"] = {"spaces/10005/npc_100001": "local:custom_removable_pack"}
            save_state(paths, st)

            program_cs = r"""using System;
using System.IO;
using System.Text.Json.Nodes;
using FanChenModManager.InGame.Services;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_REMOVE_SAFE_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);

// 1) Self-manager Workshop ID 3863786193UL MUST be hardcoded-blocked from UnsubscribeItem!
bool unsubSelf = SteamWorkshopService.Instance.UnsubscribeItem(3863786193UL, out string selfMsg);
Assert(!unsubSelf, "UnsubscribeItem MUST refuse self Workshop ID 3863786193UL!");
Assert(selfMsg.Contains("凡尘模组盒子"), "Expected clear self-protection message, got: " + selfMsg);

// 2) RemoveLocalModSafe MUST reject non-local IDs, path traversals, and internal folders!
foreach (string badId in new[] { "3817030666", "installed:Foo", "local:../escape", "local:a/b", "local:a\\b", "local:_imported_archives", "local:_extracting_tmp" })
{
    Assert(!StandaloneFullDeployer.RemoveLocalModSafe(sp, badId, out _, gameCurrentlyRunning: false),
        "RemoveLocalModSafe failed to reject unsafe modId: " + badId);
}
Assert(Directory.Exists(Path.Combine(args[3], "local_mods", "_imported_archives")), "_imported_archives was wrongly deleted!");

// 3) RemoveLocalModSafe removes legitimate local mod & cleans enabled_mods / ugc_priority / ugc_winners!
string targetDir = Path.Combine(args[3], "local_mods", "custom_removable_pack");
Assert(Directory.Exists(targetDir), "Precondition targetDir missing");
Assert(StandaloneFullDeployer.RemoveLocalModSafe(sp, "local:custom_removable_pack", out string rmMsg, gameCurrentlyRunning: false),
    "RemoveLocalModSafe failed on valid local mod: " + rmMsg);
Assert(!Directory.Exists(targetDir), "Local mod directory still exists after RemoveLocalModSafe!");

var afterState = JsonNode.Parse(File.ReadAllText(Path.Combine(args[3], "manager_state.json")))!.AsObject();
Assert(afterState["enabled_mods"]!["local:custom_removable_pack"] == null, "enabled_mods entry not cleaned");
Assert(!afterState["ugc_priority"]!.ToJsonString().Contains("local:custom_removable_pack"), "ugc_priority entry not cleaned");
Assert(afterState["ugc_winners"]!["spaces/10005/npc_100001"] == null, "ugc_winners entry not cleaned");

// 4) #265 Regression: Share-code preflight & import MUST treat in-session unsubscribed Workshop mod
// (still present on disk until game exit) as ToSubscribe / MissingWorkshopIds when isSubscribedInSteam returns false!
var unsubPayload = new ShareCodePayload { Schema = 1, Name = "退订恢复方案" };
unsubPayload.WorkshopMods.Add(new ShareCodeWorkshopModItem { Id = "3817030666", Title = "仙途有声" });
var preUnsub = StandaloneShareCode.EvaluatePreflight(
    sp,
    unsubPayload,
    remoteDetails: null,
    isSubscribedInSteam: wid => wid != 3817030666UL);
Assert(!preUnsub.Installed.Exists(x => x.WorkshopId == "3817030666"), "In-session unsubscribed mod must NOT be classified as Installed!");
var toSubItem = preUnsub.ToSubscribe.Find(x => x.WorkshopId == "3817030666");
Assert(toSubItem != null && toSubItem.Note.Contains("本局已取消订阅"), "Expected ToSubscribe with in-session unsubscribe note");
Assert(preUnsub.MissingWorkshopIds.Contains(3817030666UL), "MissingWorkshopIds missing in-session unsubscribed 3817030666!");

var impUnsub = StandaloneShareCode.ApplyImportedShareCode(
    sp,
    unsubPayload,
    applyCfgOverrides: false,
    isSubscribedInSteam: wid => wid != 3817030666UL);
Assert(impUnsub.Ok && impUnsub.MissingWorkshopIds.Contains(3817030666UL),
    "ApplyImportedShareCode did not pass through isSubscribedInSteam to MissingWorkshopIds!");

Console.WriteLine("CS_UNSUB_SELF_GUARD_AND_REMOVE_LOCAL_ALL_OK");
"""
            proc_rm = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V120RemoveSafeHarness",
            )
            self.assertEqual(proc_rm.returncode, 0, f"STDOUT:{proc_rm.stdout}\nSTDERR:{proc_rm.stderr}")
            self.assertIn("CS_UNSUB_SELF_GUARD_AND_REMOVE_LOCAL_ALL_OK", proc_rm.stdout)


if __name__ == "__main__":
    unittest.main()
