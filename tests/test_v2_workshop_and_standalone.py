"""v2.0 Flagship Verification Suite:
1. 100% Standalone Pure-C# Full Deployer, Save Snapshot Restore, & Vanilla Rescue (via FanChenRestartHelper without Python).
2. Direct C# Shared Engine Harness (GB18030 zip README, 4D Conflict Auto-Fixes, Save Backup lock exclusions, BOM-preserving AI settings).
3. Steam Workshop React SSR (#valve-ssr-data >2GB int64), BBCode Cleaner, 4-Tier Classifier, REST API, & SSRF Security Defense.
4. Full C# Source Static Audit (All 4 C# projects zero-tofu Unicode scan, SteamNativeApi Win64 Pack=8 9784B/1313/1315/3401 offsets, zero Il2CppInterop crash traps, 6-section left-sidebar UGUI zero-stretch discipline, & exact prebuilt binary manifest).

STRICT NON-INTERFERENCE:
- Runs 100% inside isolated tempfile.TemporaryDirectory() fixtures.
- Binds HTTP servers ONLY on 127.0.0.1:0 (NEVER touches live ports 18760 / 18765 / 8848).
- NEVER touches C:\\Program Files (x86)\\Steam\\... or real AppData directories.
"""

from __future__ import annotations

import io
import json
import re
import subprocess
import sys
import tempfile
import unittest
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    WorkshopSSRFError,
    browse_workshop,
    check_ingame_bridge_outdated,
    classify_workshop_item,
    clear_workshop_caches,
    compute_dirty_state,
    create_backup,
    deploy_mods,
    get_ingame_bridge_status,
    get_workshop_details,
    load_manifest,
    load_rules,
    load_state,
    parse_valve_ssr_html,
    save_state,
    scan_all_mods,
    strip_steam_bbcode,
    write_bridge_config,
)
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.server import APP_VERSION, create_app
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

# Minimal valid 1x1 PNG bytes for thumbnail proxy testing
VALID_1X1_PNG = (
    b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01"
    b"\x08\x06\x00\x00\x00\x1f\x15\xc4\x89\x00\x00\x00\rIDATx\x9cc`\x00\x02"
    b"\x00\x00\x05\x00\x01\xe2&\x05\x9b\x00\x00\x00\x00IEND\xaeB`\x82"
)


class _FakeHTTPResponse:
    """Context-manager mock response matching urllib.request opener protocol."""

    def __init__(self, body: bytes, status: int = 200, content_type: str = "text/html; charset=utf-8") -> None:
        self._buf = io.BytesIO(body)
        self.status = status
        self.headers = {"Content-Type": content_type}

    def read(self, amt: int | None = None) -> bytes:
        return self._buf.read() if amt is None else self._buf.read(amt)

    def __enter__(self) -> "_FakeHTTPResponse":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        return None


class MockSteamWorkshopOpener:
    """Deterministic offline mock opener recording every requested URL & POST payload."""

    def __init__(self, ssr_html: str, details_payload: dict[str, Any]) -> None:
        self.ssr_html = ssr_html
        self.details_payload = details_payload
        self.requests: list[dict[str, Any]] = []

    def open(self, req: urllib.request.Request | str, timeout: float = 10.0) -> _FakeHTTPResponse:
        if isinstance(req, str):
            url = req
            method = "GET"
            body = b""
        else:
            url = req.full_url
            method = req.get_method()
            body = req.data or b""

        self.requests.append({"url": url, "method": method, "body": body})

        if "steamcommunity.com/workshop/browse" in url:
            return _FakeHTTPResponse(self.ssr_html.encode("utf-8"), status=200, content_type="text/html; charset=utf-8")
        if "GetPublishedFileDetails/v1" in url:
            raw = json.dumps(self.details_payload, ensure_ascii=False).encode("utf-8")
            return _FakeHTTPResponse(raw, status=200, content_type="application/json; charset=utf-8")
        if "images.steamusercontent.com/" in url or "steamuserimages-a.akamaihd.net/" in url:
            return _FakeHTTPResponse(VALID_1X1_PNG, status=200, content_type="image/png")

        raise urllib.error.HTTPError(url, 404, "Unmocked URL", hdrs=None, fp=None)  # type: ignore[arg-type]


def _build_realistic_valve_ssr_html(*, double_encoded_query_data: bool = True) -> str:
    query_data_obj = {
        "queries": [
            {
                "queryKey": ["PlayerLinkDetails", "76561198002601137"],
                "state": {"data": {"public_data": {"persona_name": "令狐冲不冲"}}},
            },
            {
                "queryKey": ["PlayerLinkDetails", "76561198098840744"],
                "state": {"data": {"public_data": {"persona_name": "别感冒"}}},
            },
            {
                "queryKey": ["PlayerLinkDetails", "76561198111222333"],
                "state": {"data": {"public_data": {"persona_name": "云裳画师"}}},
            },
            {
                "queryKey": ["workshop_browse", {"appid": 4209920, "page": 1}],
                "state": {
                    "data": {
                        "current_page": 1,
                        "total_pages": 31,
                        "total_count": 930,
                        "results": [
                            {
                                "publishedfileid": "3817030666",
                                "creator": "76561198002601137",
                                "consumer_appid": 4209920,
                                "title": "仙途有声更有情 v0.9.6｜NPC·玩家·剧情·旁白",
                                "short_description": "[b]全角色本地/云端语音扩展[/b]，支持实时合成。",
                                "preview_url": "https://images.steamusercontent.com/ugc/10073346717913618809/09EFF1D91081303FAB70D98143550052C960080D/",
                                "file_size": "2335484630",  # > 2.14 GB int32 max!
                                "time_created": 1791635367,
                                "time_updated": 4102444800,  # Year 2100 -> triggers has_remote_update=True
                                "subscriptions": 30874,
                                "lifetime_subscriptions": 39317,
                                "favorited": 328,
                                "views": 53083,
                                "num_comments_public": 92,
                                "star_rating": 5,
                                "total_votes": 188,
                                "tags": [],
                            },
                            {
                                "publishedfileid": "3821078180",
                                "creator": "76561198098840744",
                                "consumer_appid": 4209920,
                                "title": "不问凡尘 · AI 角色记忆与人格增强V1.5.0",
                                "short_description": "深度长线记忆系统与人物设定书扩展",
                                "preview_url": "https://images.steamusercontent.com/ugc/12742597081647194429/7F7BA702FED3D8980D1A518812E8B6E4F8C019DB/",
                                "file_size": "196919814",
                                "time_created": 1792187581,
                                "time_updated": 1700000000,
                                "subscriptions": 45761,
                                "lifetime_subscriptions": 52380,
                                "favorited": 422,
                                "views": 58949,
                                "num_comments_public": 146,
                                "star_rating": 5,
                                "total_votes": 161,
                                "tags": [],
                            },
                            {
                                "publishedfileid": "3888880001",
                                "creator": "76561198111222333",
                                "consumer_appid": 4209920,
                                "title": "苏倾盏·清凉霓裳动态外观包",
                                "short_description": "替换苏倾盏默认立绘与待机特效",
                                "preview_url": "https://images.steamusercontent.com/ugc/999999999999/AABBCCDDEEFF/",
                                "file_size": "52428800",
                                "time_created": 1793000000,
                                "time_updated": 1794000000,
                                "subscriptions": 12800,
                                "lifetime_subscriptions": 15000,
                                "favorited": 210,
                                "views": 22000,
                                "num_comments_public": 19,
                                "star_rating": 4,
                                "total_votes": 45,
                                "tags": [{"tag": "avatar", "display_name": "avatar"}],
                            },
                            {
                                "publishedfileid": "3888880002",
                                "creator": "76561198999888777",
                                "consumer_appid": 4209920,
                                "title": "凡尘独立写卡工具与存档编辑器",
                                "short_description": "外部独立桌面写卡小工具，不含游戏内代码",
                                "preview_url": "",
                                "file_size": "1048576",
                                "time_created": 1795000000,
                                "time_updated": 1795000100,
                                "subscriptions": 320,
                                "lifetime_subscriptions": 350,
                                "favorited": 12,
                                "views": 900,
                                "num_comments_public": 3,
                                "star_rating": -1,
                                "total_votes": 2,
                                "tags": [],
                            },
                        ],
                    }
                },
            },
        ]
    }
    outer = {
        "renderContext": {
            "queryData": (
                json.dumps(query_data_obj, ensure_ascii=False)
                if double_encoded_query_data
                else query_data_obj
            )
        }
    }
    return (
        "<!DOCTYPE html><html><head><title>Steam Workshop</title></head><body>"
        '<div id="react_root"></div>'
        f'<script type="application/json" id="valve-ssr-data">{json.dumps(outer, ensure_ascii=False)}</script>'
        "</body></html>"
    )


def _http_get_raw(url: str) -> tuple[int, dict[str, str], bytes]:
    req = urllib.request.Request(url, method="GET")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=10.0) as resp:
            hdrs = {k.lower(): v for k, v in resp.headers.items()}
            return resp.status, hdrs, resp.read()
    except urllib.error.HTTPError as e:
        hdrs = {k.lower(): v for k, v in (e.headers.items() if e.headers else [])}
        return e.code, hdrs, e.read()


def _http_get_json(url: str) -> tuple[int, Any]:
    code, _, raw = _http_get_raw(url)
    return code, json.loads(raw.decode("utf-8")) if raw else {}


def _write_gb18030_zip_entry(zf: zipfile.ZipFile, raw_name_gb18030: str, payload: bytes) -> None:
    """Write a legacy Windows zip entry whose filename bytes are GB18030 with flag_bits=0 (non-UTF8)."""
    zi = zipfile.ZipInfo(filename=raw_name_gb18030.encode("gb18030").decode("cp437"))
    zi.flag_bits = 0  # Explicitly clear bit 11 so readers MUST handle GB18030 decoding
    zi.compress_type = zipfile.ZIP_DEFLATED
    zf.writestr(zi, payload)


class TestV2WorkshopAndStandaloneEngine(unittest.TestCase):
    def setUp(self) -> None:
        clear_workshop_caches()

    # ------------------------------------------------------------------
    # 1. Pure C# StandaloneFullDeployer End-to-End Without Python
    # ------------------------------------------------------------------
    def test_pure_csharp_standalone_full_deployer_without_python(self) -> None:
        self.assertTrue(DOTNET_EXE.is_file(), f"dotnet.exe not found at {DOTNET_EXE}")
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"
        self.assertTrue(helper_dll.is_file(), f"Missing {helper_dll}")

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )

            # Enrich 3821078180 zip with GB18030 tutorial (flag_bits=0), bundled fake BepInEx core & winhttp.dll,
            # BuWenFanChen.Contracts.dll, root UI skin console-bg.png, companion GUI tool 写卡小工具.exe, and 安装.bat
            zip_path = ws.workshop_dir / "3821078180" / "BuWenFanChen_v1.5.zip"
            (ws.workshop_dir / "3821078180" / "BuWenFanChen_v1.0.zip").unlink(missing_ok=True)
            with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("winhttp.dll", b"BUNDLED-ZIP-WINHTTP-MUST-BE-STRIPPED")
                zf.writestr("doorstop_config.ini", "[General]\nenabled = true\n")
                zf.writestr("BepInEx/core/BepInEx.Core.dll", b"BUNDLED-ZIP-BEPINEX-CORE-MUST-BE-STRIPPED")
                zf.writestr("BepInEx/plugins/BuWenFanChen.Contracts.dll", b"FAKE-BUWENFANCHEN-CONTRACTS")
                zf.writestr("BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll", b"FAKE-BUWENFANCHEN-V15-PLUGIN")
                zf.writestr("BepInEx/config/BuWenFanChen.cfg", "[General]\nDefaultOption = original\n")
                zf.writestr("console-bg.png", VALID_1X1_PNG)
                zf.writestr("安装.bat", "@echo off\r\necho DO_NOT_COPY_INSTALLER\r\n")
                _write_gb18030_zip_entry(
                    zf,
                    "使用教程.txt",
                    "【AI角色记忆与人格增强】GB18030 中文离线教程内容".encode("gb18030"),
                )
                _write_gb18030_zip_entry(
                    zf,
                    "写卡小工具/写卡小工具.exe",
                    b"MZ-FAKE-CARD-WRITER-GUI-EXE",
                )

            # Pre-seed user .cfg with UTF-8 BOM & user comments to verify lossless preservation + update
            cfg_dir = ws.game_dir / "BepInEx" / "config"
            cfg_dir.mkdir(parents=True, exist_ok=True)
            tts_cfg = cfg_dir / "org.a1indextts.mod.cfg"
            tts_cfg.write_bytes(
                b"\xef\xbb\xbf# Keep this user comment intact\r\n"
                b"[SpeechInput]\r\n"
                b"Enabled = true\r\n"
                + "CustomVoice = 柳秀娘\r\n".encode("utf-8")
            )

            # Also add a portrait-only overlapping slot (npc_100001 -> 柳秀娘 via 37-NPC dictionary, no npc.json)
            for ugc_id in ("3800000001", "3800000002"):
                p_slot = ws.workshop_dir / ugc_id / "spaces" / "10005" / "npc_100001"
                p_slot.mkdir(parents=True, exist_ok=True)
                (p_slot / "portrait.png").write_bytes(VALID_1X1_PNG)

            # Pre-seed stale files in AppData/Mods/_fanchen_override to verify clean slot replacement
            stale_slot_file = ws.appdata_dir / "Mods" / "_fanchen_override" / "spaces" / "10005" / "npc_100000" / "stale_idle01.wav"
            stale_other_npc = ws.appdata_dir / "Mods" / "_fanchen_override" / "spaces" / "99999" / "npc_999999" / "npc.json"
            stale_slot_file.parent.mkdir(parents=True, exist_ok=True)
            stale_slot_file.write_bytes(b"STALE-WAV-MUST-BE-WIPED")
            stale_other_npc.parent.mkdir(parents=True, exist_ok=True)
            stale_other_npc.write_text('{"name":"旧残留"}', encoding="utf-8")

            # Pre-seed BepInEx/interop sentinel to verify C# engine NEVER deletes interop/
            interop_sentinel = ws.game_dir / "BepInEx" / "interop" / "Game.dll"
            interop_sentinel.parent.mkdir(parents=True, exist_ok=True)
            interop_sentinel.write_bytes(b"SENTINEL-INTEROP-GAME-DLL")

            # Write bridge.json and remove Python path so FanChenRestartHelper MUST execute 100% pure C#
            bridge_path = write_bridge_config(paths)
            bridge_data = json.loads(bridge_path.read_text(encoding="utf-8"))
            bridge_data["python_exe"] = r"Z:\__absent_python_runtime__\python.exe"
            bridge_data["app_py"] = r"Z:\__absent_python_runtime__\app.py"
            bridge_path.write_text(json.dumps(bridge_data, ensure_ascii=False, indent=2), encoding="utf-8")

            # Queue pending_ops.json exercising zip mod, mirror mod, overlapping UGC mods + winner, and .cfg update
            pending_ops = {
                "schema_version": 2,
                "source": "ingame_v2_flagship",
                "created_at": "2026-12-26T17:00:00Z",
                "operations": [
                    {"op": "set_mod_enabled", "mod_id": "3821078180", "enabled": True, "mod_type": "bepinex_zip"},
                    {"op": "set_mod_enabled", "mod_id": "3817030666", "enabled": True, "mod_type": "bepinex_mirror"},
                    {"op": "set_mod_enabled", "mod_id": "3800000001", "enabled": True, "mod_type": "native_ugc"},
                    {"op": "set_mod_enabled", "mod_id": "3800000002", "enabled": True, "mod_type": "native_ugc"},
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
            pending_file = ws.manager_data_dir / "pending_ops.json"
            pending_mirror = cfg_dir / "FanChenModManager.pending_ops.json"
            pending_file.write_text(json.dumps(pending_ops, ensure_ascii=False, indent=2), encoding="utf-8")
            pending_mirror.write_text(json.dumps(pending_ops, ensure_ascii=False, indent=2), encoding="utf-8")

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
            self.assertEqual(
                proc.returncode,
                0,
                f"Pure C# FanChenRestartHelper failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}",
            )

            # 1) Baseline installed (from bundled prebuilt/bepinex_baseline or mirror donor) & zip's bundled BepInEx/core was stripped!
            bepinex_core_dll = ws.game_dir / "BepInEx" / "core" / "BepInEx.Core.dll"
            self.assertTrue(bepinex_core_dll.is_file())
            self.assertNotEqual(
                bepinex_core_dll.read_bytes(),
                b"BUNDLED-ZIP-BEPINEX-CORE-MUST-BE-STRIPPED",
                "Bundled BepInEx/core inside mod zip must NEVER overwrite managed baseline!",
            )
            bepinex_cfg_text = (cfg_dir / "BepInEx.cfg").read_text(encoding="utf-8")
            self.assertIn("HideManagerGameObject = true", bepinex_cfg_text)
            self.assertIn("UnityBaseLibrariesSource = 2022.3.43.zip", bepinex_cfg_text)

            # 2) Zip mod extracted safely: plugin DLL, contract DLL, UI skin PNG, GB18030 companion tool, installer bat stripped
            plugins_dir = ws.game_dir / "BepInEx" / "plugins"
            self.assertTrue((plugins_dir / "BuWenFanChen" / "BuWenFanChen.dll").is_file())
            self.assertTrue((plugins_dir / "BuWenFanChen.Contracts.dll").is_file())
            self.assertEqual(
                (plugins_dir / "BuWenFanChen" / "config" / "console-bg.png").read_bytes(),
                VALID_1X1_PNG,
            )
            self.assertTrue((ws.manager_data_dir / "tools" / "3821078180" / "写卡小工具" / "写卡小工具.exe").is_file())
            self.assertTrue((ws.game_dir / "写卡小工具" / "写卡小工具.exe").is_file())
            self.assertFalse((ws.game_dir / "安装.bat").exists(), "Installer .bat must be stripped during C# zip deploy")

            # 3) Mirror mod & own InGame/Patcher prebuilt bridge binaries deployed safely
            self.assertTrue((plugins_dir / "A1IndexTTSMod" / "A1IndexTTSMod.dll").is_file())
            self.assertTrue((plugins_dir / "LocalModManager.Abstractions.dll").is_file())
            self.assertTrue((plugins_dir / "A1Tts.Contracts.dll").is_file())
            self.assertTrue((ws.game_dir / "A1IndexTTSData" / "preset.json").is_file())
            self.assertTrue((plugins_dir / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").is_file())
            self.assertTrue(
                (ws.game_dir / "BepInEx" / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll").is_file()
            )

            # 4) User .cfg preserved BOM, user comments, custom keys, and losslessly updated Enabled = false
            raw_cfg = tts_cfg.read_bytes()
            self.assertTrue(raw_cfg.startswith(b"\xef\xbb\xbf"), "UTF-8 BOM must be preserved on .cfg update")
            cfg_str = raw_cfg.decode("utf-8-sig")
            self.assertIn("# Keep this user comment intact", cfg_str)
            self.assertIn("CustomVoice = 柳秀娘", cfg_str)
            self.assertIn("Enabled = false", cfg_str)
            self.assertNotIn("Enabled = true", cfg_str)

            # 5) _fanchen_override synthesized with schemaVersion 5, priority 9999, winning 3800000002, and zero stale files
            ov_root = ws.appdata_dir / "Mods" / "_fanchen_override"
            self.assertTrue((ov_root / "mod.json").is_file())
            ov_meta = json.loads((ov_root / "mod.json").read_text(encoding="utf-8-sig"))
            self.assertEqual(ov_meta["priority"], 9999)
            self.assertEqual(ov_meta["schemaVersion"], 5)
            self.assertIn(
                "苏晚-重制",
                (ov_root / "spaces" / "10005" / "npc_100000" / "npc.json").read_text(encoding="utf-8"),
            )
            self.assertFalse(stale_slot_file.exists(), "Stale files inside winning character slot must be wiped")
            self.assertFalse(stale_other_npc.exists(), "Stale non-overlapping character slots must be wiped")
            self.assertTrue(interop_sentinel.is_file(), "BepInEx/interop must remain untouched")

            # 6) Both pending_ops.json files deleted; catalog & state written with 37-NPC Chinese names (苏倾盏)
            self.assertFalse(pending_file.exists())
            self.assertFalse(pending_mirror.exists())
            catalog_json = json.loads((ws.manager_data_dir / "ingame_catalog.json").read_text(encoding="utf-8-sig"))
            self.assertEqual(catalog_json["schema_version"], 2)
            ov_by_target = {o["target_key"]: o for o in catalog_json["ugc_overlaps"]["overlaps"]}
            self.assertEqual(ov_by_target["spaces/10005/npc_100000"]["display_name"], "苏晚-重制")
            self.assertEqual(ov_by_target["spaces/10005/npc_100000"]["effective_winner_mod_id"], "3800000002")
            self.assertEqual(ov_by_target["spaces/10005/npc_100001"]["display_name"], "柳秀娘")

            # 7) Cross-language round-trip: Python engine reads C#-written state & manifest with zero dirty drift!
            py_state = load_state(paths)
            py_manifest = load_manifest(paths)
            self.assertTrue(py_state["enabled_mods"]["3821078180"])
            self.assertTrue(py_state["enabled_mods"]["3817030666"])
            self.assertIn("3821078180", py_manifest["deployed_mods"])
            py_mods = scan_all_mods(paths, state=py_state, rules=load_rules(paths=paths))
            py_dirty = compute_dirty_state(paths, py_mods, py_state)
            self.assertFalse(py_dirty["is_dirty"], f"Unexpected Python/C# dirty drift after C# deploy: {py_dirty}")

            # 8) Second run with --force-csharp-deploy disabling 3817030666 & 3800000001: protects shared contracts!
            pending_ops_2 = {
                "schema_version": 2,
                "operations": [
                    {"op": "set_mod_enabled", "mod_id": "3817030666", "enabled": False},
                    {"op": "set_mod_enabled", "mod_id": "3800000001", "enabled": False},
                ],
            }
            pending_file.write_text(json.dumps(pending_ops_2, ensure_ascii=False, indent=2), encoding="utf-8")
            proc2 = subprocess.run(
                [
                    str(DOTNET_EXE),
                    str(helper_dll),
                    "--bridge",
                    str(bridge_path),
                    "--force-csharp-deploy",
                    "--no-relaunch",
                ],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            self.assertEqual(proc2.returncode, 0, f"--force-csharp-deploy failed:\n{proc2.stdout}\n{proc2.stderr}")
            self.assertTrue((plugins_dir / "A1IndexTTSMod" / "A1IndexTTSMod.dll.disabled").is_file())
            self.assertTrue((plugins_dir / "LocalModManager.Abstractions.dll").is_file())
            self.assertTrue((plugins_dir / "A1Tts.Contracts.dll").is_file())
            self.assertTrue((plugins_dir / "BuWenFanChen.Contracts.dll").is_file())
            self.assertTrue((ws.workshop_dir / "3800000001" / "mod.json.fanchen_disabled").is_file())
            self.assertFalse(ov_root.exists(), "_fanchen_override should be cleaned when only 1 UGC pack remains active")

    # ------------------------------------------------------------------
    # 2. Pure C# RestartHelper Save Backup Restore & Vanilla Rescue
    # ------------------------------------------------------------------
    def test_restart_helper_restore_backup_and_rescue_vanilla_pure_csharp(self) -> None:
        helper_dll = PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll"

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            bridge_path = write_bridge_config(paths)

            # Seed realistic WorldApart StorageV1 save + lock/temp files that MUST be excluded
            slot0 = ws.appdata_dir / "StorageV1" / "SaveSlot_0" / "world.dat"
            lock_file = ws.appdata_dir / "StorageV1" / ".save-transaction" / "operation.lock"
            new_game_tmp = ws.appdata_dir / "StorageV1" / ".new-game" / "draft.dat"
            slot0.parent.mkdir(parents=True, exist_ok=True)
            lock_file.parent.mkdir(parents=True, exist_ok=True)
            new_game_tmp.parent.mkdir(parents=True, exist_ok=True)
            slot0.write_text("GOLDEN_STORAGE_V1_REALM_NASOUL", encoding="utf-8")
            lock_file.write_text("ACTIVE_LOCK", encoding="utf-8")
            new_game_tmp.write_text("TEMP_NEW_GAME", encoding="utf-8")

            bkp_res = create_backup(paths, note="渡劫前手动快照")
            self.assertTrue(bkp_res["ok"], bkp_res)
            bkp_zip = ws.manager_data_dir / "backups" / bkp_res["backup"]["filename"]
            self.assertTrue(bkp_zip.is_file())

            # Corrupt current save and add an extra stale slot + remove lock/temp to verify restore doesn't re-create them
            slot0.write_text("CORRUPTED_AFTER_TRIBULATION", encoding="utf-8")
            extra_slot = ws.appdata_dir / "StorageV1" / "SaveSlot_99" / "stale.dat"
            extra_slot.parent.mkdir(parents=True, exist_ok=True)
            extra_slot.write_text("STALE_SLOT", encoding="utf-8")
            lock_file.unlink()
            new_game_tmp.unlink()

            # Execute FanChenRestartHelper.dll --restore-backup <zip> --no-relaunch
            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    str(helper_dll),
                    "--bridge",
                    str(bridge_path),
                    "--restore-backup",
                    str(bkp_zip),
                    "--no-relaunch",
                ],
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"RestartHelper --restore-backup failed:\n{proc.stdout}\n{proc.stderr}")

            self.assertEqual(slot0.read_text(encoding="utf-8"), "GOLDEN_STORAGE_V1_REALM_NASOUL")
            self.assertFalse(extra_slot.exists(), "Stale SaveSlot_99 should be cleaned on StorageV1 restore")
            self.assertFalse(lock_file.exists(), "operation.lock must NOT be archived or restored")
            self.assertFalse(new_game_tmp.exists(), ".new-game temp files must NOT be archived or restored")

            # Verify pre-restore safety snapshot was created in backups/
            all_zips = list((ws.manager_data_dir / "backups").glob("*.zip"))
            self.assertGreaterEqual(len(all_zips), 2, "Expected pre-restore safety snapshot zip in backups/")

            # Seed Doorstop & disabled UGC + _fanchen_override, then test --rescue-vanilla
            (ws.game_dir / "winhttp.dll").write_bytes(b"FAKE-DOORSTOP-WINHTTP")
            (ws.game_dir / "doorstop_config.ini").write_text("[General]\nenabled = true\n", encoding="utf-8")
            ov_dir = ws.appdata_dir / "Mods" / "_fanchen_override"
            ov_dir.mkdir(parents=True, exist_ok=True)
            (ov_dir / "mod.json").write_text('{"priority":9999}', encoding="utf-8")
            ugc_a = ws.workshop_dir / "3800000001"
            (ugc_a / "mod.json").rename(ugc_a / "mod.json.fanchen_disabled")

            proc_rescue = subprocess.run(
                [
                    str(DOTNET_EXE),
                    str(helper_dll),
                    "--bridge",
                    str(bridge_path),
                    "--rescue-vanilla",
                    "--no-relaunch",
                ],
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )
            self.assertEqual(proc_rescue.returncode, 0, f"RestartHelper --rescue-vanilla failed:\n{proc_rescue.stdout}\n{proc_rescue.stderr}")
            self.assertFalse((ws.game_dir / "winhttp.dll").exists())
            self.assertTrue((ws.manager_data_dir / "vanilla_backup" / "winhttp.dll").is_file())
            self.assertIn("enabled = false", (ws.game_dir / "doorstop_config.ini").read_text(encoding="utf-8"))
            self.assertFalse(ov_dir.exists())
            self.assertTrue((ugc_a / "mod.json").is_file(), "RescueToVanilla must restore disabled UGC packs")
            self.assertEqual(slot0.read_text(encoding="utf-8"), "GOLDEN_STORAGE_V1_REALM_NASOUL")

    # ------------------------------------------------------------------
    # 3. Direct C# Shared Engine Unit Harness (Scanner GB18030, AutoFix, Save/AI BOM)
    # ------------------------------------------------------------------
    def test_csharp_shared_engine_direct_unit_harness(self) -> None:
        """Compile & run an isolated temp .NET 6.0 harness directly exercising FanChenModManager.Shared APIs."""
        shared_dir = INGAME_SRC_DIR / "FanChenModManager.Shared"
        self.assertTrue(shared_dir.is_dir())

        with SyntheticWorkspace() as ws, tempfile.TemporaryDirectory(prefix="fanchen_cs_harness_") as build_tmp:
            # Add a GB18030 README inside 3821078180 zip, a stray DLL in BepInEx/plugins, and SpeechInput=true crash cfg
            zip_path = ws.workshop_dir / "3821078180" / "BuWenFanChen_v1.0.zip"
            with zipfile.ZipFile(zip_path, "a", compression=zipfile.ZIP_DEFLATED) as zf:
                _write_gb18030_zip_entry(
                    zf,
                    "使用教程.txt",
                    "凡尘记忆扩展 GB18030 教程章节一".encode("gb18030"),
                )

            plugins_dir = ws.game_dir / "BepInEx" / "plugins"
            plugins_dir.mkdir(parents=True, exist_ok=True)
            (plugins_dir / "StrayTestPlugin.dll").write_bytes(b"FAKE-STRAY-DLL")
            (plugins_dir / "BuWenFanChen.Contracts.dll").write_bytes(b"FAKE-SHARED-CONTRACT")

            cfg_dir = ws.game_dir / "BepInEx" / "config"
            cfg_dir.mkdir(parents=True, exist_ok=True)
            (cfg_dir / "org.a1indextts.mod.cfg").write_text("[SpeechInput]\nEnabled = true\n", encoding="utf-8")

            # Seed BOM on settings.json & ainpc_custom.json and StorageV1 lock files
            settings_p = ws.appdata_dir / "settings.json"
            custom_p = ws.appdata_dir / "ainpc_custom.json"
            settings_p.write_bytes(b"\xef\xbb\xbf" + settings_p.read_bytes())
            custom_p.write_bytes(b"\xef\xbb\xbf" + custom_p.read_bytes())

            (ws.appdata_dir / "StorageV1" / "SlotA").mkdir(parents=True, exist_ok=True)
            (ws.appdata_dir / "StorageV1" / "SlotA" / "save.json").write_text('{"hp":100}', encoding="utf-8")
            (ws.appdata_dir / "StorageV1" / "operation.lock").write_text("LOCK", encoding="utf-8")
            (ws.appdata_dir / "StorageV1" / ".new-game").mkdir(parents=True, exist_ok=True)
            (ws.appdata_dir / "StorageV1" / ".new-game" / "tmp.json").write_text("{}", encoding="utf-8")

            harness_dir = Path(build_tmp)
            shared_glob = str(shared_dir / "**" / "*.cs")
            csproj_xml = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
    <NoDefaultCompileItems>false</NoDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="{shared_glob}" LinkBase="Shared" />
  </ItemGroup>
</Project>
"""
            (harness_dir / "SharedHarness.csproj").write_text(csproj_xml, encoding="utf-8")
            program_cs = r"""using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("ASSERT FAILED: " + msg);
}

StandaloneJsonHelper.EnsureCodePagesRegistered();
string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string dataDir = args[3];
string managerRoot = args[4];

var paths = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, managerRoot, dataDir);
var rules = StandaloneNpcAndRulesDb.Load(paths);
Assert(StandaloneNpcAndRulesDb.EmbeddedNpcDictionary.Count >= 37, "37 NPC dictionary");
Assert(rules.TryGetNpcChineseName("npc_100000") == "苏倾盏", "npc_100000 -> 苏倾盏");

// Enable 3817030666 so SpeechInput crash rule triggers
var state = StandaloneModScanner.LoadStateOrDefault(paths);
state["enabled_mods"] = new System.Text.Json.Nodes.JsonObject
{
    ["3817030666"] = true,
    ["3821078180"] = true,
    ["3800000001"] = true,
    ["3800000002"] = true,
};
StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

var snap = StandaloneModScanner.ScanFullCatalogSnapshot(paths, state, rules);
var zipMod = snap.Mods.First(m => m.Id == "3821078180");
var readme = StandaloneModScanner.ReadModReadme(zipMod);
Assert(readme.Ok && readme.Content.Contains("GB18030 教程章节一"), "GB18030 zip README decode failed: " + readme.Content);

// Actionable conflicts must filter out benign ugc_overlap while keeping SpeechInput, stray DLL, and AI whitespace
var actionable = StandaloneConflictEngine.GetActionableConflicts(snap.Conflicts);
Assert(actionable.All(c => c.Category != "ugc_overlap"), "ugc_overlap leaked into actionable conflicts");
Assert(actionable.Any(c => c.AutoFix != null && c.AutoFix.Kind == "set_cfg_value"), "Missing SpeechInput crash fix");
Assert(actionable.Any(c => c.AutoFix != null && c.AutoFix.Kind == "quarantine_stray_dll" && c.AutoFix.Filename == "StrayTestPlugin.dll"), "Missing stray DLL fix");
Assert(!actionable.Any(c => c.AutoFix != null && c.AutoFix.Filename == "BuWenFanChen.Contracts.dll"), "False-positive stray DLL on shared contract!");
Assert(actionable.Any(c => c.AutoFix != null && c.AutoFix.Kind == "sync_ai_gateway"), "Missing AI leading-space fix");

// Execute actionable auto-fixes natively in C# (including deploy_baseline, set_cfg_value, quarantine_stray_dll, sync_ai_gateway)
foreach (var c in actionable.Where(x => x.AutoFix != null && x.AutoFix.Kind != "open_cfg_hotkey").ToList())
{
    bool ok = StandaloneConflictEngine.ExecuteAutoFix(paths, c.AutoFix!, out string msg, gameCurrentlyRunning: false);
    Assert(ok, "ExecuteAutoFix failed for " + c.Id + " (" + c.AutoFix!.Kind + "): " + msg);
}
Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Core.dll")), "deploy_baseline auto-fix did not install BepInEx baseline");
Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "StrayTestPlugin", "StrayTestPlugin.dll")), "Stray DLL not quarantined");

// Verify C# CreateBackup excludes operation.lock and .new-game
var bkp = StandaloneSaveAndAiService.CreateBackup(paths, note: "C# harness test");
Assert(bkp.Ok && bkp.Backup != null, "C# CreateBackup failed: " + bkp.Message);
using (var za = ZipFile.OpenRead(Path.Combine(dataDir, "backups", bkp.Backup!.Filename)))
{
    var names = za.Entries.Select(e => e.FullName).ToList();
    Assert(names.Any(n => n.Contains("StorageV1/SlotA/save.json")), "Missing SlotA/save.json in C# backup");
    Assert(!names.Any(n => n.Contains("operation.lock") || n.Contains(".new-game")), "Lock or .new-game leaked into C# backup");
}

// Verify C# AI config BOM preservation, _examples preservation, reasoning normalization, and 90s timeout
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-4-neon", "minimal") == "low", "gemini-4 minimal->low");
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-helium", "none") == "minimal", "gemini-helium none->minimal");
var aiSnap = StandaloneSaveAndAiService.UpdateAiSettings(paths, model: "gemini-4-hydrogen", reasoningEffort: "low", maxTokens: 0);
Assert(string.IsNullOrEmpty(aiSnap.Error), "UpdateAiSettings error: " + aiSnap.Error);
var aiSnap90 = StandaloneSaveAndAiService.ApplyRecommendedTimeout90s(paths);
Assert(aiSnap90.ResponseTimeoutSeconds == 90, "Expected 90s timeout");
Assert(!aiSnap90.UrlHasWhitespace, "Expected trimmed URL");

byte[] sRaw = File.ReadAllBytes(Path.Combine(appDataDir, "settings.json"));
byte[] cRaw = File.ReadAllBytes(Path.Combine(appDataDir, "ainpc_custom.json"));
Assert(sRaw[0] == 0xEF && sRaw[1] == 0xBB && sRaw[2] == 0xBF, "settings.json BOM lost");
Assert(cRaw[0] == 0xEF && cRaw[1] == 0xBB && cRaw[2] == 0xBF, "ainpc_custom.json BOM lost");
string cText = File.ReadAllText(Path.Combine(appDataDir, "ainpc_custom.json"));
Assert(cText.Contains("\"_examples\""), "_examples lost in ainpc_custom.json");
Assert(!cText.Contains("\"max_tokens\": 0"), "max_tokens <= 0 should be removed");
Console.WriteLine("CSHARP_SHARED_HARNESS_ALL_OK");
"""
            (harness_dir / "Program.cs").write_text(program_cs, encoding="utf-8")

            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    "run",
                    "--project",
                    str(harness_dir / "SharedHarness.csproj"),
                    "-c",
                    "Release",
                    "--",
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    str(PROJECT_ROOT),
                ],
                capture_output=True,
                text=True,
                timeout=90,
                check=False,
            )
            self.assertEqual(
                proc.returncode,
                0,
                f"C# Shared unit harness failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}",
            )
            self.assertIn("CSHARP_SHARED_HARNESS_ALL_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 4. Steam Workshop SSR JSON (>2GB), BBCode, 4-Tier Classifier, REST API & SSRF Defense
    # ------------------------------------------------------------------
    def test_steam_workshop_ssr_bbcode_4tier_classifier_and_ssrf_defense(self) -> None:
        # 4a. Test parse_valve_ssr_html with both string-encoded and dict queryData
        for double_enc in (True, False):
            parsed = parse_valve_ssr_html(_build_realistic_valve_ssr_html(double_encoded_query_data=double_enc))
            self.assertTrue(parsed["found_ssr"])
            self.assertEqual(parsed["current_page"], 1)
            self.assertEqual(parsed["total_pages"], 31)
            self.assertEqual(parsed["total_count"], 930)
            self.assertEqual(len(parsed["items"]), 4)
            tts_item = parsed["items"][0]
            self.assertEqual(tts_item["publishedfileid"], "3817030666")
            self.assertEqual(tts_item["author"], "令狐冲不冲")
            self.assertEqual(tts_item["file_size_bytes"], 2335484630)  # >2GB int64 intact!
            self.assertEqual(tts_item["star_rating"], 5)
            unrated_item = parsed["items"][3]
            self.assertEqual(unrated_item["star_rating"], -1)

        # 4b. Test strip_steam_bbcode (cleans Steam BBCode while preserving [SpeechInput] config section names!)
        raw_bbcode = (
            "[h2]0.9.6 更新说明[/h2]\r\n"
            "[img]https://images.steamusercontent.com/ugc/1/banner.png[/img]\r\n"
            "[previewyoutube=abcd1234;full][/previewyoutube]\r\n"
            "[list]\r\n"
            "[*]请将配置文件中 [b][SpeechInput][/b] 的 Enabled 保持为 false\r\n"
            "[*]详见 [url=https://steamcommunity.com/sharedfiles/filedetails/?id=3817030666]工坊主页[/url]\r\n"
            "[/list]"
        )
        cleaned_bb = strip_steam_bbcode(raw_bbcode)
        self.assertIn("0.9.6 更新说明", cleaned_bb)
        self.assertIn("[SpeechInput]", cleaned_bb)
        self.assertIn("工坊主页", cleaned_bb)
        self.assertNotIn("[h2]", cleaned_bb)
        self.assertNotIn("[img]", cleaned_bb)
        self.assertNotIn("[previewyoutube", cleaned_bb)
        self.assertNotIn("[url=", cleaned_bb)

        # 4c. Test all 4 tiers of classify_workshop_item
        rules = load_rules()
        # Tier 1: Local installed ModInfo override wins unconditionally
        self.assertEqual(
            classify_workshop_item(
                "3999999999",
                "任意标题",
                "",
                [],
                rules=rules,
                local_mod_map={"3999999999": {"category_label": "辅助工具"}},
            ),
            "辅助工具",
        )
        # Tier 2: rules.json known_mods wins even if mis-tagged with avatar
        self.assertEqual(
            classify_workshop_item(
                "3817030666",
                "仙途有声更有情",
                "",
                [{"tag": "avatar"}],
                rules=rules,
            ),
            "功能扩展",
        )
        # Tier 3: Official avatar/dual/flying tag -> 角色外观 (unless strong code keyword like BepInEx/.dll/修改器)
        self.assertEqual(
            classify_workshop_item("3900000001", "山门新衣包", "", [{"tag": "avatar"}], rules=rules),
            "角色外观",
        )
        self.assertEqual(
            classify_workshop_item("3900000002", "全能减负修改器 BepInEx 插件", "", [{"tag": "avatar"}], rules=rules),
            "功能扩展",
        )
        # Tier 4: Heuristics (standalone external tool, functional keyword, appearance keyword, 37-NPC Chinese name)
        self.assertEqual(
            classify_workshop_item("3900000003", "凡尘独立写卡小工具", "桌面外部工具", [], rules=rules),
            "辅助工具",
        )
        self.assertEqual(
            classify_workshop_item("3900000004", "炼丹QTE自动处理与减负", "", [], rules=rules),
            "功能扩展",
        )
        self.assertEqual(
            classify_workshop_item("3900000005", "谢锦雪春日花嫁新装", "古风清雅造型", [], rules=rules),
            "角色外观",
        )

        # 4d. End-to-End REST API & SSRF Security Test via MockSteamWorkshopOpener on 127.0.0.1:0
        details_mock_payload = {
            "response": {
                "result": 1,
                "resultcount": 2,
                "publishedfiledetails": [
                    {
                        "publishedfileid": "3817030666",
                        "result": 1,
                        "creator": "76561198002601137",
                        "title": "仙途有声更有情 v0.9.6",
                        "description": "[h1]语音模组详细介绍[/h1]\n[b]支持角色全语音[/b]，配置见 [SpeechInput] 节。",
                        "file_size": "2335484630",
                        "preview_url": "https://images.steamusercontent.com/ugc/10073346717913618809/09EFF1D91081303FAB70D98143550052C960080D/",
                        "time_created": 1791635367,
                        "time_updated": 4102444800,
                        "subscriptions": 30874,
                        "favorited": 328,
                        "lifetime_subscriptions": 39317,
                        "views": 53083,
                        "tags": [],
                    },
                    {
                        "publishedfileid": "3821078180",
                        "result": 1,
                        "creator": "76561198098840744",
                        "title": "不问凡尘 · AI 角色记忆与人格增强V1.5.0",
                        "description": "[h2]核心能力[/h2]\n[*]跨存档关系记忆\n[*]世界书自由编辑",
                        "file_size": "196919814",
                        "preview_url": "https://images.steamusercontent.com/ugc/12742597081647194429/7F7BA702FED3D8980D1A518812E8B6E4F8C019DB/",
                        "time_created": 1792187581,
                        "time_updated": 1795525752,
                        "subscriptions": 45761,
                        "favorited": 422,
                        "lifetime_subscriptions": 52380,
                        "views": 58949,
                        "tags": [],
                    },
                ],
            }
        }
        mock_opener = MockSteamWorkshopOpener(_build_realistic_valve_ssr_html(), details_mock_payload)

        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            self.assertEqual(APP_VERSION, "1.1.1")
            gateway = LocalAIGateway(host="127.0.0.1", port=0, use_system_proxy=False)
            app = create_app(paths=paths, gateway=gateway, host="127.0.0.1", port=0, workshop_opener=mock_opener)
            app.start_in_background()
            try:
                base = app.base_url

                code, status_res = _http_get_json(f"{base}/api/status")
                self.assertEqual(code, 200)
                self.assertEqual(status_res["version"], "1.1.1")

                # Browse: toprated + all
                code, browse_res = _http_get_json(f"{base}/api/workshop/browse?sort=toprated&category=all&page=1")
                self.assertEqual(code, 200)
                self.assertTrue(browse_res["ok"])
                self.assertEqual(browse_res["app_id"], "4209920")
                self.assertEqual(browse_res["total_count"], 930)
                items_by_id = {it["publishedfileid"]: it for it in browse_res["items"]}
                self.assertEqual(items_by_id["3817030666"]["file_size_bytes"], 2335484630)
                self.assertEqual(items_by_id["3817030666"]["author"], "令狐冲不冲")
                self.assertTrue(items_by_id["3817030666"]["is_installed_locally"])
                self.assertTrue(items_by_id["3817030666"]["has_remote_update"])
                self.assertEqual(items_by_id["3888880001"]["category_label"], "角色外观")
                self.assertFalse(items_by_id["3888880001"]["is_installed_locally"])
                self.assertEqual(items_by_id["3888880002"]["category_label"], "辅助工具")
                self.assertEqual(items_by_id["3888880002"]["star_rating"], -1)

                # Browse: mostsubscribed + functional -> checks excludedtags[]=avatar/dual/flying, days=365, and desc sort
                code, func_res = _http_get_json(
                    f"{base}/api/workshop/browse?sort=mostsubscribed&category=functional&q={urllib.parse.quote('记忆')}&page=1"
                )
                self.assertEqual(code, 200)
                self.assertTrue(func_res["ok"])
                self.assertEqual(func_res["items"][0]["publishedfileid"], "3821078180")  # 45761 > 30874 subscriptions!
                last_ssr_url = next(
                    r["url"] for r in reversed(mock_opener.requests) if "workshop/browse" in r["url"]
                )
                self.assertIn("days=365", last_ssr_url)
                self.assertNotIn("browsesort=mostsubscribed", last_ssr_url)
                for ex_tag in ("avatar", "dual", "flying"):
                    self.assertIn(f"excludedtags%5B%5D={ex_tag}", last_ssr_url)

                # Browse: appearance -> checks requiredtags[]=avatar
                code, app_res = _http_get_json(f"{base}/api/workshop/browse?sort=trend&category=appearance&page=1")
                self.assertEqual(code, 200)
                app_ssr_url = next(
                    r["url"] for r in reversed(mock_opener.requests) if "workshop/browse" in r["url"]
                )
                self.assertIn("requiredtags%5B%5D=avatar", app_ssr_url)

                # Browse: subscribed -> offline view of locally installed Workshop items (zero network hits)
                req_count_before_sub = len(mock_opener.requests)
                code, sub_res = _http_get_json(f"{base}/api/workshop/browse?category=subscribed")
                self.assertEqual(code, 200)
                self.assertTrue(sub_res["ok"])
                self.assertEqual(len(mock_opener.requests), req_count_before_sub)
                self.assertGreaterEqual(sub_res["total_count"], 6)
                self.assertTrue(all(it["is_installed_locally"] for it in sub_res["items"]))

                # Details: batch POST GetPublishedFileDetails/v1/ + BBCode cleaning
                code, det_res = _http_get_json(f"{base}/api/workshop/details?ids=3817030666,3821078180")
                self.assertEqual(code, 200)
                self.assertTrue(det_res["ok"])
                det_tts = det_res["details"]["3817030666"]
                self.assertIn("语音模组详细介绍", det_tts["description_text"])
                self.assertIn("[SpeechInput]", det_tts["description_text"])
                self.assertNotIn("[h1]", det_tts["description_text"])
                self.assertEqual(det_tts["file_size_bytes"], 2335484630)

                code_bad_id, _ = _http_get_json(f"{base}/api/workshop/details?ids=not_a_number")
                self.assertEqual(code_bad_id, 400)

                # Thumbnail Proxy: valid images.steamusercontent.com URL -> 200 PNG + server-side resize query params
                valid_cdn = "https://images.steamusercontent.com/ugc/10073346717913618809/09EFF1D91081303FAB70D98143550052C960080D/"
                code_t, hdrs_t, raw_t = _http_get_raw(
                    f"{base}/api/workshop/thumb?url={urllib.parse.quote(valid_cdn, safe='')}"
                )
                self.assertEqual(code_t, 200)
                self.assertEqual(raw_t, VALID_1X1_PNG)
                self.assertEqual(hdrs_t.get("content-type"), "image/png")
                self.assertIn("max-age=600", hdrs_t.get("cache-control", ""))
                thumb_upstream_url = mock_opener.requests[-1]["url"]
                self.assertIn("imw=256&imh=256&ima=fit", thumb_upstream_url)

                # SSRF Security Matrix: EVERY forbidden scheme, loopback IP, port, userinfo, or host MUST return 403!
                req_count_before_ssrf = len(mock_opener.requests)
                ssrf_vectors = [
                    f"{base}/api/status",
                    "http://127.0.0.1:18760/api/status",
                    "https://127.0.0.1/ugc/secret.png",
                    "https://[::1]/ugc/secret.png",
                    "https://169.254.169.254/latest/meta-data/",
                    "https://evil.example.com/ugc/123/thumb.png",
                    "http://images.steamusercontent.com/ugc/123/plain_http_not_allowed/",
                    "https://images.steamusercontent.com:8443/ugc/123/non_standard_port/",
                    "https://attacker:secret@images.steamusercontent.com/ugc/123/cred_spoof/",
                    "https://images.steamusercontent.com.evil.example.com/ugc/123/suffix_spoof/",
                    "https://images.steamusercontent.com/ugc/../../etc/passwd",
                    "file:///C:/Windows/win.ini",
                ]
                for attack_url in ssrf_vectors:
                    code_ssrf, _, _ = _http_get_raw(
                        f"{base}/api/workshop/thumb?url={urllib.parse.quote(attack_url, safe='')}"
                    )
                    self.assertEqual(
                        code_ssrf,
                        403,
                        f"SSRF vector was NOT rejected with 403: {attack_url} (got {code_ssrf})",
                    )
                self.assertEqual(
                    len(mock_opener.requests),
                    req_count_before_ssrf,
                    "SSRF requests must be blocked BEFORE touching the HTTP opener!",
                )
            finally:
                app.stop()
                gateway.stop()

    # ------------------------------------------------------------------
    # 5. Full C# v2.0 Static Audit: SteamNativeApi Offsets, Zero Tofu Across All 4 Projects, UGUI & Prebuilt Manifest
    # ------------------------------------------------------------------
    def test_csharp_v2_steam_native_offsets_all_projects_zero_tofu_and_prebuilt_manifest(self) -> None:
        all_cs_files = sorted(
            p
            for p in INGAME_SRC_DIR.rglob("*.cs")
            if "obj" not in p.parts and "bin" not in p.parts
        )
        self.assertGreaterEqual(len(all_cs_files), 20, f"Expected >=20 C# files across ingame/**, got {len(all_cs_files)}")

        # Forbidden missing-glyph Unicode blocks across ALL C# projects (InGame, Shared, Patcher, RestartHelper):
        # Arrows (2190..21FF), Math Operators (2200..22FF), Box/Geometric/Misc/Dingbats (2500..27BF, includes ★ U+2605 / ☆ U+2606),
        # Misc Symbols & Arrows (2B00..2BFF, includes ⭐ U+2B50), Variation Selectors (FE00..FE0F)
        forbidden_ranges = (
            (0x2190, 0x21FF),
            (0x2200, 0x22FF),
            (0x2500, 0x27BF),
            (0x2B00, 0x2BFF),
            (0xFE00, 0xFE0F),
        )
        glyph_violations: list[str] = []

        for cs_path in all_cs_files:
            text = cs_path.read_text(encoding="utf-8")
            rel_cs = str(cs_path.relative_to(INGAME_SRC_DIR))

            # 1) Zero forbidden missing-glyph Unicode characters
            for idx, ch in enumerate(text):
                cp = ord(ch)
                if any(lo <= cp <= hi for lo, hi in forbidden_ranges):
                    line_no = text.count("\n", 0, idx) + 1
                    glyph_violations.append(f"{rel_cs}:{line_no} U+{cp:04X} ({ch})")

            # 2) Zero forbidden patronizing/audience words
            for word in FORBIDDEN_AUDIENCE_WORDS:
                self.assertNotIn(word, text, f"Forbidden audience word '{word}' in {rel_cs}")

            # Strip comments before scanning active C# statements
            no_comments = re.sub(r"//.*", "", text)
            no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.DOTALL)

            # 3) Zero broken Il2CppInterop SteamUGC.GetQueryUGCResult or CallResult<T> usage!
            self.assertIsNone(
                re.search(r"\bSteamUGC\.GetQueryUGCResult\b", no_comments),
                f"FATAL IL2CPP 9.7KB stack-smash call SteamUGC.GetQueryUGCResult found in {rel_cs}",
            )
            self.assertIsNone(
                re.search(r"\bCallResult\s*<", no_comments),
                f"FATAL IL2CPP generic delegate crash CallResult<T> found in {rel_cs}",
            )

            # 4) Zero parameterless .PatchAll() and zero Directory.Delete on interop
            self.assertIsNone(
                re.search(r"\.PatchAll\s*\(\s*\)", no_comments),
                f"Forbidden parameterless .PatchAll() in {rel_cs}",
            )
            self.assertIsNone(
                re.search(r"Directory\.Delete\s*\([^)]*interop", no_comments, flags=re.IGNORECASE),
                f"Forbidden Directory.Delete on interop in {rel_cs}",
            )

        self.assertEqual(
            glyph_violations,
            [],
            f"Forbidden Unicode symbols (render as □ tofu boxes in WorldApart SDF font) found in ingame/**/*.cs: {glyph_violations}",
        )

        # Also check README.md for zero forbidden audience words
        readme_text = (PROJECT_ROOT / "README.md").read_text(encoding="utf-8")
        for word in FORBIDDEN_AUDIENCE_WORDS:
            self.assertNotIn(word, readme_text, f"Forbidden audience word '{word}' in README.md")

        # 5) Verify SteamNativeApi.cs Win64 Pack=8 struct offsets & P/Invoke signatures match STEAM_WORKSHOP_SPEC.md §3.2 & §3.3
        native_api_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "SteamNativeApi.cs").read_text(
            encoding="utf-8"
        )
        expected_constants = {
            "FanChenAppId": "4209920u",
            "CallbackIdSubscribePublishedFileResult": "1313",
            "CallbackSizeSubscribePublishedFileResult": "16",
            "CallbackIdUnsubscribePublishedFileResult": "1315",
            "CallbackSizeUnsubscribePublishedFileResult": "16",
            "CallbackIdSteamUgcQueryCompleted": "3401",
            "CallbackSizeSteamUgcQueryCompleted": "288",
            "SteamUgcDetailsBufferSize": "9784",
            "DetailsOffsetPublishedFileId": "0",
            "DetailsOffsetResult": "8",
            "DetailsOffsetFileType": "12",
            "DetailsOffsetTitle": "24",
            "DetailsMaxTitleBytes": "129",
            "DetailsOffsetDescription": "153",
            "DetailsMaxDescriptionBytes": "8000",
            "DetailsOffsetSteamIdOwner": "8160",
            "DetailsOffsetTimeCreated": "8168",
            "DetailsOffsetTimeUpdated": "8172",
            "DetailsOffsetTags": "8187",
            "DetailsMaxTagsBytes": "1025",
            "DetailsOffsetLegacyFileSize": "9492",
            "DetailsOffsetVotesUp": "9756",
            "DetailsOffsetVotesDown": "9760",
            "DetailsOffsetScore": "9764",
            "DetailsOffsetTotalFilesSize": "9776",
        }
        for const_name, expected_val in expected_constants.items():
            pattern = rf"\b{re.escape(const_name)}\s*=\s*{re.escape(expected_val)}\s*;"
            self.assertRegex(
                native_api_text,
                pattern,
                f"SteamNativeApi.cs missing verified Win64 Pack=8 constant {const_name} = {expected_val};",
            )

        for export_fn in (
            "SteamAPI_SteamUGC_v021",
            "SteamAPI_SteamUtils_v010",
            "SteamAPI_SteamFriends_v018",
            "SteamAPI_ISteamUGC_SubscribeItem",
            "SteamAPI_ISteamUGC_UnsubscribeItem",
            "SteamAPI_ISteamUGC_DownloadItem",
            "SteamAPI_ISteamUGC_GetQueryUGCResult",
            "SteamAPI_ISteamUtils_IsAPICallCompleted",
            "SteamAPI_ISteamUtils_GetAPICallResult",
            "SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage",
        ):
            self.assertIn(export_fn, native_api_text)

        # 6) Verify UguiFactory procedural star sprite, WorkshopThumbnailCache 64-LRU eviction, and v2.0 6-section flagship UI
        plugin_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Plugin.cs").read_text(encoding="utf-8")
        self.assertIn('PluginVersion = "1.1.1"', plugin_text)

        factory_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "UguiFactory.cs").read_text(encoding="utf-8")
        self.assertIn("public static Sprite GetStarSprite()", factory_text)
        self.assertIn("CreateStarRatingRow(", factory_text)
        self.assertIn("GetStarSprite()", factory_text)
        self.assertIn("bool expandWidth = false", factory_text)
        self.assertIn("bool expandHeight = false", factory_text)
        self.assertIn("float flexibleWidth = 0f", factory_text)
        self.assertIn("float flexibleHeight = 0f", factory_text)

        thumb_cache_text = (
            INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "WorkshopThumbnailCache.cs"
        ).read_text(encoding="utf-8")
        self.assertIn("MaxCachedSprites = 64", thumb_cache_text)
        self.assertIn("UnityEngine.Object.Destroy", thumb_cache_text)
        self.assertIn("imw=", thumb_cache_text)

        modal_text = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("SteamWorkshopService.Instance.TickUpdate();", modal_text)
        self.assertIn("WorkshopThumbnailCache.Instance.TickMainThreadQueue();", modal_text)
        self.assertIn("CreateStarRatingRow(", modal_text)
        self.assertIn("open_cfg_hotkey", modal_text, "Diagnostics auto-fix button must navigate to Section 3 (.cfg editor) on open_cfg_hotkey")
        for section_label in ("已装模组", "创意工坊", "外观裁决", "参数配置", "冲突与诊断", "AI 对话", "存档与自救"):
            self.assertIn(section_label, modal_text, f"Missing 7-section sidebar item '{section_label}' in ModManagerModalHost.cs")

        # 7) Verify fanchen_mm/prebuilt/ exact 5 C# bridge files outside optional clean bepinex_baseline/
        actual_prebuilt_files = sorted(
            p.relative_to(PREBUILT_DIR).as_posix()
            for p in PREBUILT_DIR.rglob("*")
            if p.is_file() and not p.relative_to(PREBUILT_DIR).as_posix().startswith("bepinex_baseline/")
        )
        expected_prebuilt_files = sorted([
            "helper/FanChenRestartHelper.dll",
            "helper/FanChenRestartHelper.exe",
            "helper/FanChenRestartHelper.runtimeconfig.json",
            "patchers/FanChenModManager.Patcher/FanChenModManager.Patcher.dll",
            "plugins/FanChenModManager.InGame/FanChenModManager.InGame.dll",
        ])
        self.assertEqual(
            actual_prebuilt_files,
            expected_prebuilt_files,
            f"Unexpected or missing files in fanchen_mm/prebuilt/: {actual_prebuilt_files}",
        )

        # Verify InGame.dll & RestartHelper.dll contain freshly compiled v2.0 metadata markers
        ingame_dll_bytes = (PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll").read_bytes()
        for symbol in (b"SteamWorkshopService", b"SteamNativeApi", b"WorkshopThumbnailCache", b"StandaloneModScanner"):
            self.assertIn(symbol, ingame_dll_bytes, f"Compiled InGame.dll is missing v2.0 class metadata {symbol!r}")

        helper_dll_bytes = (PREBUILT_DIR / "helper" / "FanChenRestartHelper.dll").read_bytes()
        for symbol in (b"StandaloneFullDeployer", b"StandaloneSaveAndAiService", b"--restore-backup"):
            self.assertIn(symbol, helper_dll_bytes.replace(b"\x00", b""), f"Compiled FanChenRestartHelper.dll missing v2.0 symbol {symbol!r}")

    # ------------------------------------------------------------------
    # 6. Direct C# Runtime Test of Prebuilt FanChenModManager.InGame.dll (SteamWorkshopService & SteamNativeApi)
    # ------------------------------------------------------------------
    def test_csharp_ingame_workshop_service_and_native_api_runtime_harness(self) -> None:
        """Load prebuilt FanChenModManager.InGame.dll in x64 .NET 6 and test C# SSR parser, SSRF guard, & SteamNativeApi."""
        ingame_dll = PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
        ref_cache = INGAME_SRC_DIR / ".ref_cache"
        self.assertTrue(ingame_dll.is_file())
        self.assertTrue(ref_cache.is_dir())

        with tempfile.TemporaryDirectory(prefix="fanchen_ingame_ws_harness_") as tmp_str:
            tmp_dir = Path(tmp_str)
            ssr_file = tmp_dir / "ssr_sample.html"
            ssr_file.write_text(_build_realistic_valve_ssr_html(double_encoded_query_data=True), encoding="utf-8")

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
            (tmp_dir / "InGameWsHarness.csproj").write_text(csproj_xml, encoding="utf-8")
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using FanChenModManager.InGame.Models;
using FanChenModManager.InGame.Services;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("INGAME WS HARNESS ASSERT FAILED: " + msg);
}

// 1) SteamNativeApi must NOT crash when steam_api64.dll is absent outside WorldApart.exe
Assert(!SteamNativeApi.IsSteamAvailable(), "IsSteamAvailable should safely return false outside WorldApart.exe");
Assert(!SteamNativeApi.TrySubscribeItem(3821078180UL, out _), "TrySubscribeItem must return false safely without steam_api64");

// 2) Verify SteamNativeApi AllocUtf8/ReadUtf8 & 9784-byte SteamUGCDetails_t Win64 Pack=8 unmanaged buffer offsets
IntPtr utf8Ptr = SteamNativeApi.AllocUtf8("仙途有声更有情");
try
{
    Assert(SteamNativeApi.ReadUtf8(utf8Ptr, 0, 128) == "仙途有声更有情", "AllocUtf8/ReadUtf8 round-trip mismatch");
}
finally
{
    Marshal.FreeHGlobal(utf8Ptr);
}

IntPtr detailsBuf = Marshal.AllocHGlobal(SteamNativeApi.SteamUgcDetailsBufferSize);
try
{
    for (int i = 0; i < SteamNativeApi.SteamUgcDetailsBufferSize; i++) Marshal.WriteByte(detailsBuf, i, 0);
    Marshal.WriteInt64(detailsBuf, SteamNativeApi.DetailsOffsetPublishedFileId, unchecked((long)3817030666UL));
    byte[] titleBytes = Encoding.UTF8.GetBytes("不问凡尘测试模组");
    Marshal.Copy(titleBytes, 0, IntPtr.Add(detailsBuf, SteamNativeApi.DetailsOffsetTitle), titleBytes.Length);
    Marshal.WriteInt64(detailsBuf, SteamNativeApi.DetailsOffsetTotalFilesSize, 2335484630L);

    Assert((ulong)Marshal.ReadInt64(detailsBuf, SteamNativeApi.DetailsOffsetPublishedFileId) == 3817030666UL, "Offset 0 fileId");
    Assert(SteamNativeApi.ReadUtf8(detailsBuf, SteamNativeApi.DetailsOffsetTitle, SteamNativeApi.DetailsMaxTitleBytes) == "不问凡尘测试模组", "Offset 24 title");
    Assert(Marshal.ReadInt64(detailsBuf, SteamNativeApi.DetailsOffsetTotalFilesSize) == 2335484630L, "Offset 9776 >2GB total size");
}
finally
{
    Marshal.FreeHGlobal(detailsBuf);
}

// 3) Verify C# SteamWorkshopService.ParseValveSsrHtml (>2GB file_size, PlayerLinkDetails author, star_rating -1..5)
string html = File.ReadAllText(args[0], Encoding.UTF8);
var opts = new WorkshopQueryOptions { Sort = WorkshopSortMode.TopRated, Category = WorkshopCategoryFilter.All, Page = 1 };
WorkshopBrowseResult res = SteamWorkshopService.ParseValveSsrHtml(html, opts);
Assert(res.Ok && res.TotalCount == 930 && res.Items.Count == 4, "C# ParseValveSsrHtml failed");
var tts = res.Items.First(x => x.PublishedFileId == 3817030666UL);
Assert(tts.FileSizeBytes == 2335484630L, "C# >2GB FileSizeBytes parse failed: " + tts.FileSizeBytes);
Assert(tts.Author == "令狐冲不冲", "C# PlayerLinkDetails author hydration failed: " + tts.Author);
Assert(tts.HasStarRating && tts.ClampedStarCount == 5, "C# star rating 5 failed");
var unrated = res.Items.First(x => x.PublishedFileId == 3888880002UL);
Assert(!unrated.HasStarRating && unrated.ClampedStarCount == 0, "C# unrated star_rating -1 handling failed");

// 4) Verify C# BuildSteamSsrUrl server-side tag partition & MostSubscribed 365-day rule
string funcUrl = SteamWorkshopService.BuildSteamSsrUrl(new WorkshopQueryOptions
{
    Sort = WorkshopSortMode.MostSubscribed,
    Category = WorkshopCategoryFilter.Functional,
    Page = 1,
});
Assert(funcUrl.Contains("days=365") && funcUrl.Contains("excludedtags%5B%5D=avatar") && funcUrl.Contains("excludedtags%5B%5D=flying"), "C# BuildSteamSsrUrl functional tags");

// 5) Verify C# StripSteamBbcode & SanitizeForInGameFont (strips ★/☆/⭐ tofu symbols cleanly from external Steam titles!)
string sanitized = SteamWorkshopService.SanitizeForInGameFont("★五星神作⭐苏倾盏立绘☆");
Assert(!sanitized.Contains('★') && !sanitized.Contains('⭐') && !sanitized.Contains('☆') && sanitized.Contains("苏倾盏立绘"), "SanitizeForInGameFont failed: " + sanitized);
string bb = SteamWorkshopService.StripSteamBbcode("[h2]说明[/h2][b]保留配置[/b]");
Assert(bb.Contains("说明") && bb.Contains("保留配置") && !bb.Contains("[h2]"), "C# StripSteamBbcode failed");

// 6) Verify C# WorkshopThumbnailCache SSRF whitelist & ?imw=180&imh=180&ima=fit resize normalization
Assert(WorkshopThumbnailCache.NormalizeThumbnailUrl("http://127.0.0.1:18760/api/status") == "", "C# thumb SSRF loopback must be rejected");
Assert(WorkshopThumbnailCache.NormalizeThumbnailUrl("https://evil.example.com/a.png") == "", "C# thumb SSRF external host must be rejected");
string normCdn = WorkshopThumbnailCache.NormalizeThumbnailUrl("https://images.steamusercontent.com/ugc/123/ABC/");
Assert(normCdn.Contains("imw=180&imh=180&ima=fit"), "C# thumb CDN resize params missing: " + normCdn);

Console.WriteLine("CSHARP_INGAME_WORKSHOP_HARNESS_ALL_OK");
"""
            (tmp_dir / "Program.cs").write_text(program_cs, encoding="utf-8")
            proc = subprocess.run(
                [
                    str(DOTNET_EXE),
                    "run",
                    "--project",
                    str(tmp_dir / "InGameWsHarness.csproj"),
                    "-c",
                    "Release",
                    "--",
                    str(ssr_file),
                ],
                capture_output=True,
                text=True,
                timeout=90,
                check=False,
            )
            self.assertEqual(
                proc.returncode,
                0,
                f"InGame Workshop runtime harness failed:\nSTDOUT:{proc.stdout}\nSTDERR:{proc.stderr}",
            )
            self.assertIn("CSHARP_INGAME_WORKSHOP_HARNESS_ALL_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 7. Outdated In-Game Bridge Binary Size/SHA256 Detection -> Dirty State & Redeploy Refresh (#106)
    # ------------------------------------------------------------------
    def test_ingame_bridge_binary_hash_mismatch_triggers_dirty_state_and_redeploys(self) -> None:
        prebuilt_ingame = PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
        expected_bytes = prebuilt_ingame.read_bytes()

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
            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=state, rules=rules)
            dep = deploy_mods(paths, mods, state, install_bepinex_if_missing=True)
            self.assertTrue(dep.success)

            installed_ingame = ws.game_dir / "BepInEx" / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
            self.assertTrue(installed_ingame.is_file())
            self.assertFalse(check_ingame_bridge_outdated(ws.game_dir))

            mods_after = scan_all_mods(paths, state=load_state(paths), rules=rules)
            clean_dirty = compute_dirty_state(paths, mods_after, load_state(paths))
            self.assertFalse(clean_dirty["is_dirty"], clean_dirty)

            # Mutate 1 byte at identical file length to prove SHA256 (not just size) triggers outdated dirty state!
            tampered = bytearray(installed_ingame.read_bytes())
            tampered[-1] ^= 0xFF
            installed_ingame.write_bytes(bytes(tampered))
            self.assertEqual(installed_ingame.stat().st_size, prebuilt_ingame.stat().st_size)

            self.assertTrue(check_ingame_bridge_outdated(ws.game_dir))
            ig_status = get_ingame_bridge_status(paths, load_state(paths))
            self.assertTrue(ig_status["outdated"])

            outdated_dirty = compute_dirty_state(paths, mods_after, load_state(paths))
            self.assertTrue(outdated_dirty["is_dirty"])
            self.assertIn("游戏内面板有新版组件待更新", outdated_dirty["reasons"])

            # Re-deploy refreshes the outdated DLL back to exact prebuilt SHA256 and clears dirty_state
            dep2 = deploy_mods(paths, mods_after, load_state(paths), install_bepinex_if_missing=True)
            self.assertTrue(dep2.success)
            self.assertEqual(installed_ingame.read_bytes(), expected_bytes)
            self.assertFalse(check_ingame_bridge_outdated(ws.game_dir))
            refreshed_dirty = compute_dirty_state(
                paths,
                scan_all_mods(paths, state=load_state(paths), rules=rules),
                load_state(paths),
            )
            self.assertFalse(refreshed_dirty["is_dirty"], refreshed_dirty)


if __name__ == "__main__":
    unittest.main()
