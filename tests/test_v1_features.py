"""Comprehensive v1.0 feature closure, security, and end-to-end REST API verification tests.

Verifies:
1. Zero Fake Toggles & Real Native UGC Override Synthesis (_fanchen_override + reversible disable + slot cleaning + dirty_state)
2. Zip/Mirror Companion Assets (写卡小工具.exe, 诊断.exe, UI pngs, GB18030 zip README, mirror data dir preservation)
3. All 4 Real-World NPC Name Morphologies & Variant Slot Non-Collision & /api/media Path Traversal Protection
4. Dual-Mode Lossless BepInEx .cfg Editor (raw seed INI with BOM/CRLF/empty keys + annotated BepInEx 6 metadata)
5. 1-Click RimSort Auto-Fix across all 5 fix actions (set_cfg_value, sync_ai_gateway, quarantine_stray_dll, clean_interop, disable_mod)
6. Local .zip Mod Import (base64 + raw binary), Zip-Slip Rejection, & Workshop Delete Protection
7. Save & Settings Backup Vault (StorageV1 lock/.new-game exclusion, pre-restore safety snapshot, launch auto-backup)
8. Companion Tool Launcher Security Whitelist & Headless Daemon Blacklist
"""

from __future__ import annotations

import base64
import io
import json
import sys
import unittest
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from typing import Any
from unittest import mock

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import (
    AppPaths,
    compute_dirty_state,
    deploy_mods,
    get_ugc_overlaps,
    load_rules,
    load_state,
    read_mod_readme,
    rescue_to_vanilla,
    save_state,
    scan_all_mods,
    set_ugc_priority,
    set_ugc_winner,
)
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.server import create_app
from tests.fixtures import SyntheticWorkspace

PNG_1X1 = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
)
JPEG_MINIMAL = b"\xff\xd8\xff\xe0\x00\x10JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00\xff\xd9"


def _http_req(
    url: str,
    method: str = "GET",
    payload: dict[str, Any] | bytes | None = None,
    headers: dict[str, str] | None = None,
) -> tuple[int, dict[str, str], bytes]:
    req_headers: dict[str, str] = {}
    body: bytes | None = None
    if isinstance(payload, dict):
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req_headers["Content-Type"] = "application/json"
        req_headers["Accept"] = "application/json"
    elif isinstance(payload, bytes):
        body = payload
    if headers:
        req_headers.update(headers)

    req = urllib.request.Request(url, data=body, headers=req_headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=10.0) as resp:
            raw = resp.read()
            hdrs = {k.lower(): v for k, v in resp.headers.items()}
            return resp.status, hdrs, raw
    except urllib.error.HTTPError as e:
        raw = e.read()
        hdrs = {k.lower(): v for k, v in (e.headers.items() if e.headers else [])}
        return e.code, hdrs, raw


def _http_json(
    url: str,
    method: str = "GET",
    payload: dict[str, Any] | bytes | None = None,
    headers: dict[str, str] | None = None,
) -> tuple[int, Any]:
    code, _, raw = _http_req(url, method=method, payload=payload, headers=headers)
    if not raw:
        return code, {}
    try:
        return code, json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError):
        return code, {"raw": raw.decode("utf-8", errors="replace")}


class TestV1CompleteFeatures(unittest.TestCase):
    def setUp(self) -> None:
        self.ws = SyntheticWorkspace()
        self._populate_v1_realistic_mods()
        self._populate_storage_v1_saves()

        self.paths = AppPaths(
            steam_root=self.ws.steam_root,
            game_dir=self.ws.game_dir,
            workshop_dir=self.ws.workshop_dir,
            appdata_dir=self.ws.appdata_dir,
            manager_data_dir=self.ws.manager_data_dir,
        )
        self.gateway = LocalAIGateway(host="127.0.0.1", port=0, use_system_proxy=False)
        self.app = create_app(paths=self.paths, gateway=self.gateway, host="127.0.0.1", port=0)
        self.app.start_in_background()

    def tearDown(self) -> None:
        self.app.stop()
        self.gateway.stop()
        self.ws.cleanup()

    def _populate_v1_realistic_mods(self) -> None:
        """Enrich synthetic workspace with all 4 real NPC morphologies, covers, zip tools, and mirror data."""
        # Remove basic v0.1 UGC A/B and replace with 4 realistic UGC morphologies (#46)
        for old_id in ("3800000001", "3800000002"):
            old_dir = self.ws.workshop_dir / old_id
            if old_dir.exists():
                import shutil
                shutil.rmtree(old_dir)

        # UGC 1 (3806778927 - Morphology A: cover.jpg + portrait.jpg + name.txt '夏日泳装·苏倾盏\n' + extra idle1.wav)
        u1 = self.ws.workshop_dir / "3806778927"
        (u1 / "spaces" / "10005" / "npc_100000").mkdir(parents=True, exist_ok=True)
        (u1 / "mod.json").write_text(
            json.dumps(
                {
                    "schemaVersion": 5,
                    "modId": "ugcpub_swimsuit",
                    "title": "泳装系列",
                    "author": "",
                    "version": "1.0.0",
                    "priority": 0,
                },
                ensure_ascii=False,
            ),
            encoding="utf-8-sig",
        )
        (u1 / "cover.jpg").write_bytes(JPEG_MINIMAL)
        (u1 / "spaces" / "10005" / "npc_100000" / "name.txt").write_text("夏日泳装·苏倾盏\n", encoding="utf-8")
        (u1 / "spaces" / "10005" / "npc_100000" / "portrait.jpg").write_bytes(JPEG_MINIMAL)
        (u1 / "spaces" / "10005" / "npc_100000" / "b1.mp4").write_bytes(b"MP4-SWIMSUIT-SUQINGZHAN")
        (u1 / "spaces" / "10005" / "npc_100000" / "idle1.wav").write_bytes(b"WAV-ONLY-IN-SWIMSUIT")

        # UGC 2 (3807210374 - Morphology D: preview.jpg + cover.png + nameless b1.mp4 + variant npc_100000_2)
        u2 = self.ws.workshop_dir / "3807210374"
        (u2 / "spaces" / "10005" / "npc_100000").mkdir(parents=True, exist_ok=True)
        (u2 / "spaces" / "10005" / "npc_100000_2").mkdir(parents=True, exist_ok=True)
        (u2 / "spaces" / "11043" / "npc_110402").mkdir(parents=True, exist_ok=True)
        (u2 / "mod.json").write_text(
            json.dumps(
                {
                    "schemaVersion": 5,
                    "modId": "ugcpub_hd_pack",
                    "title": "清凉合集高清版",
                    "author": "",
                    "version": "1.0.0",
                    "priority": 0,
                },
                ensure_ascii=False,
            ),
            encoding="utf-8-sig",
        )
        (u2 / "preview.jpg").write_bytes(JPEG_MINIMAL)
        (u2 / "cover.png").write_bytes(PNG_1X1)
        # Nameless slot (must resolve 苏倾盏 and 柳婵 via rules.json / cross-mod base ID!)
        (u2 / "spaces" / "10005" / "npc_100000" / "b1.mp4").write_bytes(b"MP4-HD-SUQINGZHAN-VIDEO-ONLY")
        (u2 / "spaces" / "10005" / "npc_100000" / "cover.png").write_bytes(PNG_1X1)
        (u2 / "spaces" / "10005" / "npc_100000_2" / "b1.mp4").write_bytes(b"MP4-VARIANT-2")
        (u2 / "spaces" / "10005" / "npc_100000_2" / "cover.png").write_bytes(PNG_1X1)
        (u2 / "spaces" / "11043" / "npc_110402" / "b1.mp4").write_bytes(b"MP4-HD-LIUCHAN")
        (u2 / "spaces" / "11043" / "npc_110402" / "cover.png").write_bytes(PNG_1X1)

        # UGC 3 (3857901707 - Morphology B & C: preview.png only, npc.json overriding author remark name.txt '新增主线1' -> '顾听鹤')
        u3 = self.ws.workshop_dir / "3857901707"
        (u3 / "spaces" / "15082" / "npc_150082_01_01").mkdir(parents=True, exist_ok=True)
        (u3 / "spaces" / "10005" / "npc_100000_02").mkdir(parents=True, exist_ok=True)
        (u3 / "mod.json").write_text(
            json.dumps(
                {
                    "schemaVersion": 5,
                    "modId": "ugcpub_alive",
                    "title": "活人感角色",
                    "author": "",
                    "version": "1.2.0",
                    "priority": 0,
                },
                ensure_ascii=False,
            ),
            encoding="utf-8-sig",
        )
        (u3 / "preview.png").write_bytes(PNG_1X1)
        (u3 / "spaces" / "15082" / "npc_150082_01_01" / "name.txt").write_text("新增主线1\n", encoding="utf-8")
        (u3 / "spaces" / "15082" / "npc_150082_01_01" / "npc.json").write_text(
            json.dumps({"name": "顾听鹤", "title": "院中异象"}, ensure_ascii=False),
            encoding="utf-8",
        )
        (u3 / "spaces" / "15082" / "npc_150082_01_01" / "cover.png").write_bytes(PNG_1X1)
        (u3 / "spaces" / "10005" / "npc_100000_02" / "npc.json").write_text(
            json.dumps({"name": "苏倾盏·星窗小憩", "title": "高楼看星"}, ensure_ascii=False),
            encoding="utf-8",
        )
        (u3 / "spaces" / "10005" / "npc_100000_02" / "cover.png").write_bytes(PNG_1X1)

        # UGC 4 (3840949094 - 老吃家 2: cover.png + lightweight npc.json overlapping spaces/10005/npc_100000)
        u4 = self.ws.workshop_dir / "3840949094"
        (u4 / "spaces" / "10005" / "npc_100000").mkdir(parents=True, exist_ok=True)
        (u4 / "spaces" / "12036" / "npc_120305_02").mkdir(parents=True, exist_ok=True)
        (u4 / "mod.json").write_text(
            json.dumps(
                {
                    "schemaVersion": 5,
                    "modId": "ugcpub_laochijia2",
                    "title": "老吃家 2",
                    "author": "",
                    "version": "1.0.0",
                    "priority": 0,
                },
                ensure_ascii=False,
            ),
            encoding="utf-8-sig",
        )
        (u4 / "cover.png").write_bytes(PNG_1X1)
        (u4 / "spaces" / "10005" / "npc_100000" / "npc.json").write_text(
            json.dumps({"name": "苏倾盏", "title": "高楼看星"}, ensure_ascii=False),
            encoding="utf-8",
        )
        (u4 / "spaces" / "10005" / "npc_100000" / "cover.png").write_bytes(PNG_1X1)
        (u4 / "spaces" / "12036" / "npc_120305_02" / "npc.json").write_text(
            json.dumps({"name": "何栖棠·灯下闲谈", "title": "夜阑灯火"}, ensure_ascii=False),
            encoding="utf-8",
        )
        (u4 / "spaces" / "12036" / "npc_120305_02" / "cover.png").write_bytes(PNG_1X1)

        # Enrich Mirror Mod (3817030666) with A1/A1IndexTTSMod/ data folder, headless daemon exe, and 安装说明.md
        m3817 = self.ws.workshop_dir / "3817030666"
        (m3817 / "安装说明.md").write_text("# 仙途有声更有情 安装指南\n语音配置说明。", encoding="utf-8")
        (m3817 / "A1" / "A1IndexTTSMod" / "runtime").mkdir(parents=True, exist_ok=True)
        (m3817 / "A1" / "A1IndexTTSMod" / "runtime" / "audiocpp_server.exe").write_bytes(b"MZ-HEADLESS-DAEMON")
        (m3817 / "A1" / "A1IndexTTSMod" / "config").mkdir(parents=True, exist_ok=True)
        (m3817 / "A1" / "A1IndexTTSMod" / "config" / "speakers.json").write_text('{"default":"female1"}', encoding="utf-8")
        (m3817 / "A1" / "A1IndexTTSMod" / "model_manifest.json").write_text('{"engine":"cosyvoice"}', encoding="utf-8")

        # Upgrade Zip Mod (3821078180) with nested prefix, 写卡小工具.exe, 诊断.exe, UI textures, and GB18030 使用教程
        zdir = self.ws.workshop_dir / "3821078180"
        for old_z in zdir.glob("*.zip"):
            old_z.unlink()
        zpath = zdir / "不问凡尘_V1.5.0.zip"
        with zipfile.ZipFile(zpath, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            pref = "不问凡尘_V1.5.0/"
            zf.writestr(pref + "winhttp.dll", b"BUNDLED-WINHTTP-STRIP-ME")
            zf.writestr(pref + "BepInEx/core/BepInEx.Core.dll", b"BUNDLED-CORE-STRIP-ME")
            zf.writestr(pref + "BepInEx/plugins/BuWenFanChen.Contracts.dll", b"FAKE-BWFC-CONTRACTS")
            zf.writestr(pref + "BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll", b"FAKE-BWFC-DLL")
            zf.writestr(pref + "写卡小工具/写卡小工具.exe", b"MZ-CARD-WRITER-GUI")
            zf.writestr(pref + "诊断.exe", b"MZ-DIAGNOSTIC-GUI")
            zf.writestr(pref + "console-bg.png", PNG_1X1)
            zf.writestr(pref + "panel_bg_main.png", PNG_1X1)
            zf.writestr(pref + "bar_texture.png", PNG_1X1)
            zf.writestr(pref + "使用教程.txt", "【不问凡尘 AI 记忆教程】启动游戏后访问 8848 端口。".encode("gb18030"))

        # Ensure AppData settings.json has UTF-8-SIG BOM (matching real WorldApart!)
        (self.ws.appdata_dir / "settings.json").write_bytes(
            "\ufeff".encode("utf-8")
            + json.dumps(
                {
                    "version": 2,
                    "audio": {"master": 0.8},
                    "ainpc": {
                        "mode": 1,
                        "url": " http://127.0.0.1:18765/v1 ",
                        "apiKey": "AQ.00000000_MOCK_API_KEY_00000000",
                        "model": "gemini-helium",
                        "contextSize": 65536,
                    },
                },
                ensure_ascii=False,
                indent=2,
            ).encode("utf-8")
        )

    def _populate_storage_v1_saves(self) -> None:
        """Create realistic WorldApart StorageV1 structure including lock & .new-game transient files."""
        prof = self.ws.appdata_dir / "StorageV1" / "1.0" / "0000000000000001"
        (prof / "slots" / "manual_01").mkdir(parents=True, exist_ok=True)
        (prof / "slots" / "manual_01" / "gameworld.msgpack").write_bytes(b"SAVED_WORLD_STATE_V1")
        (prof / "slots" / "manual_01" / "meta.msgpack").write_bytes(b"SAVED_META_V1")
        (prof / ".save-transaction").mkdir(parents=True, exist_ok=True)
        (prof / ".save-transaction" / "operation.lock").write_bytes(b"")
        (prof / ".new-game" / "writing").mkdir(parents=True, exist_ok=True)
        (prof / ".new-game" / "writing" / "temp.msgpack").write_bytes(b"TRANSIENT_DO_NOT_BACKUP")

    # ------------------------------------------------------------------
    # 1. Zero Fake Toggles, Real UGC Override Synthesis, Slot Cleaning, & Dirty State
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_real_ugc_toggle_override_synthesis_and_dirty_state(self, _mock_running) -> None:
        base = self.app.base_url

        # Initial scan: 3806778927 and 3807210374 both touch exact slot spaces/10005/npc_100000
        # Variant slots npc_100000_2 and npc_100000_02 MUST NOT collide with npc_100000!
        code, ov = _http_json(f"{base}/api/ugc/overlaps")
        self.assertEqual(code, 200)
        overlap_targets = {item["target_key"]: item for item in ov["overlaps"]}
        self.assertIn("spaces/10005/npc_100000", overlap_targets)
        self.assertNotIn("spaces/10005/npc_100000_2", overlap_targets)
        self.assertNotIn("spaces/10005/npc_100000_02", overlap_targets)
        self.assertEqual(overlap_targets["spaces/10005/npc_100000"]["display_name"], "苏倾盏")

        # Select 3806778927 (has idle1.wav) as winner first and deploy
        code, win1 = _http_json(
            f"{base}/api/ugc/winner",
            method="POST",
            payload={"target_key": "spaces/10005/npc_100000", "winner_mod_id": "3806778927"},
        )
        self.assertEqual(code, 200)
        self.assertTrue(win1["dirty_state"]["is_dirty"])

        code, dep1 = _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": False})
        self.assertEqual(code, 200)
        self.assertTrue(dep1["success"])
        self.assertFalse(dep1["dirty_state"]["is_dirty"])

        # v1.3.0: Native ModRegistry prefs replace legacy _fanchen_override & mod.json renaming!
        override_root = self.ws.appdata_dir / "Mods" / "_fanchen_override"
        self.assertFalse(override_root.exists(), "v1.3.0 must NOT synthesize legacy _fanchen_override")
        mf1 = json.loads((self.ws.manager_data_dir / "deploy_manifest.json").read_text(encoding="utf-8-sig"))
        en1 = str(mf1.get("native_ugc_registry_prefs", {}).get("MOD_ENABLED_ENTRIES_V2_h2913630511", "")).splitlines()
        self.assertTrue(any("spaces.10005.npc_100000#100000" in line for line in en1), en1)

        # Ensure _fanchen_override is NEVER listed as a user mod
        code, mods_res = _http_json(f"{base}/api/mods")
        self.assertFalse(any("_fanchen_override" in m["id"] for m in mods_res["mods"]))

        # Switch winner to 3807210374 -> dirty_state toggles & native_registry_prefs updates cleanly without touching disk UGC!
        code, win2 = _http_json(
            f"{base}/api/ugc/winner",
            method="POST",
            payload={"target_key": "spaces/10005/npc_100000", "winner_mod_id": "3807210374"},
        )
        self.assertEqual(code, 200)
        self.assertTrue(win2["dirty_state"]["is_dirty"])

        code, dep2 = _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": False})
        self.assertEqual(code, 200)
        self.assertFalse(dep2["dirty_state"]["is_dirty"])
        self.assertFalse(override_root.exists())

        # Disable UGC mod 3806778927 -> dirty_state becomes True -> deploy records native disabled_packages_v1 WITHOUT renaming mod.json!
        code, tog = _http_json(
            f"{base}/api/mods/toggle",
            method="POST",
            payload={"mod_id": "3806778927", "enabled": False},
        )
        self.assertEqual(code, 200)
        self.assertTrue(tog["dirty_state"]["is_dirty"])

        code, dep3 = _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": False})
        self.assertEqual(code, 200)
        self.assertFalse(dep3["dirty_state"]["is_dirty"])

        u1_dir = self.ws.workshop_dir / "3806778927"
        self.assertTrue((u1_dir / "mod.json").is_file(), "v1.3.0 must NEVER rename Workshop mod.json")
        self.assertFalse((u1_dir / "mod.json.fanchen_disabled").exists())
        mf3 = json.loads((self.ws.manager_data_dir / "deploy_manifest.json").read_text(encoding="utf-8-sig"))
        self.assertIn("3806778927", mf3.get("disabled_ugc_mods", {}))

        # Disabled UGC mod MUST still appear in /api/mods with enabled=False, cover_url, and Chinese summary!
        code, mods_after_disable = _http_json(f"{base}/api/mods")
        u1_info = next(m for m in mods_after_disable["mods"] if m["id"] == "3806778927")
        self.assertFalse(u1_info["enabled"])
        self.assertFalse(u1_info["deployed"])
        self.assertEqual(u1_info["name"], "泳装系列")
        self.assertTrue(u1_info["cover_url"])

        # rescue_to_vanilla MUST keep mod.json intact and clear native_registry_prefs / disabled_ugc_mods!
        code, resc = _http_json(f"{base}/api/rescue/vanilla", method="POST", payload={})
        self.assertEqual(code, 200)
        self.assertTrue(resc["success"])
        self.assertTrue((u1_dir / "mod.json").is_file())
        self.assertFalse((u1_dir / "mod.json.fanchen_disabled").exists())
        self.assertFalse(override_root.exists())

    # ------------------------------------------------------------------
    # 2. NPC Name Morphologies, Media Security, & Zip/Mirror Companion Assets
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_npc_names_media_security_and_zip_mirror_companions(self, _mock_running) -> None:
        base = self.app.base_url

        code, mods_payload = _http_json(f"{base}/api/mods")
        self.assertEqual(code, 200)
        by_id = {m["id"]: m for m in mods_payload["mods"]}

        # Check all 4 NPC name morphologies
        # A: '夏日泳装·苏倾盏\n' -> 苏倾盏
        u1_npcs = {n["target_key"]: n for n in by_id["3806778927"]["npc_items"]}
        self.assertIn("苏倾盏", u1_npcs["spaces/10005/npc_100000"]["display_name"])

        # D: nameless b1.mp4 -> 苏倾盏 & 柳婵
        u2_npcs = {n["target_key"]: n for n in by_id["3807210374"]["npc_items"]}
        self.assertEqual(u2_npcs["spaces/10005/npc_100000"]["display_name"], "苏倾盏")
        self.assertEqual(u2_npcs["spaces/11043/npc_110402"]["display_name"], "柳婵")
        self.assertIn("苏倾盏", by_id["3807210374"]["summary"])

        # C & B: npc.json["name"] ('顾听鹤') MUST override remark name.txt ('新增主线1')
        u3_npcs = {n["target_key"]: n for n in by_id["3857901707"]["npc_items"]}
        self.assertEqual(u3_npcs["spaces/15082/npc_150082_01_01"]["display_name"], "顾听鹤")
        self.assertNotIn("新增主线1", u3_npcs["spaces/15082/npc_150082_01_01"]["display_name"])
        self.assertIn("苏倾盏", u3_npcs["spaces/10005/npc_100000_02"]["display_name"])

        # Check category_label (zero technical jargon)
        self.assertEqual(by_id["3806778927"]["category_label"], "角色外观")
        self.assertEqual(by_id["3817030666"]["category_label"], "功能扩展")
        self.assertEqual(by_id["3821078180"]["category_label"], "功能扩展")
        self.assertEqual(by_id["3899990002"]["category_label"], "辅助工具")

        # Media serving: valid cover & valid portrait
        m_code, m_hdrs, m_bytes = _http_req(f"{base}/api/media?scope=mod_cover&mod_id=3807210374")
        self.assertEqual(m_code, 200)
        self.assertIn("image/", m_hdrs.get("content-type", ""))
        self.assertIn("max-age=300", m_hdrs.get("cache-control", ""))
        self.assertGreater(len(m_bytes), 10)

        p_code, p_hdrs, p_bytes = _http_req(
            f"{base}/api/media?scope=npc_portrait&mod_id=3857901707&target=spaces/15082/npc_150082_01_01"
        )
        self.assertEqual(p_code, 200)
        self.assertEqual(p_bytes, PNG_1X1)

        # Media path traversal attempts MUST return 403 or 404
        for bad_query in (
            "scope=mod_cover&mod_id=../../settings.json",
            "scope=npc_portrait&mod_id=3806778927&target=../../settings.json",
            "scope=npc_portrait&mod_id=3806778927&target=spaces/../../cover.jpg",
        ):
            b_code, _, _ = _http_req(f"{base}/api/media?{bad_query}")
            self.assertIn(b_code, (400, 403, 404), f"Traversal query {bad_query} was not blocked: {b_code}")

        # Zip README read-only extraction (GB18030 decoded cleanly without extracting zip!)
        zip_dir = self.ws.workshop_dir / "3821078180"
        code, r_zip = _http_json(f"{base}/api/mods/readme?mod_id=3821078180")
        self.assertEqual(code, 200)
        self.assertTrue(r_zip["ok"])
        self.assertIn("8848 端口", r_zip["content"])
        self.assertEqual([p.name for p in zip_dir.iterdir()], ["不问凡尘_V1.5.0.zip"])

        # Enable & deploy 3817030666 (mirror) + 3821078180 (zip)
        _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": "3817030666", "enabled": True})
        _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": "3821078180", "enabled": True})

        # Pre-seed customized user config inside game_dir/A1IndexTTSMod/config/speakers.json to test preservation
        user_speakers = self.ws.game_dir / "A1IndexTTSMod" / "config" / "speakers.json"
        user_speakers.parent.mkdir(parents=True, exist_ok=True)
        user_speakers.write_text('{"default":"USER_CUSTOM_VOICE"}', encoding="utf-8")

        code, dep = _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": True})
        self.assertEqual(code, 200)
        self.assertTrue(dep["success"], dep)

        # Verify mirror data dir deployed & user config preserved
        self.assertTrue((self.ws.game_dir / "A1IndexTTSMod" / "model_manifest.json").is_file())
        self.assertEqual(user_speakers.read_text(encoding="utf-8"), '{"default":"USER_CUSTOM_VOICE"}')

        # Verify zip UI PNGs deployed into BepInEx/plugins/BuWenFanChen/config/
        bwfc_cfg_dir = self.ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "config"
        self.assertTrue((bwfc_cfg_dir / "console-bg.png").is_file())
        self.assertTrue((bwfc_cfg_dir / "panel_bg_main.png").is_file())
        self.assertTrue((bwfc_cfg_dir / "bar_texture.png").is_file())

        # Verify zip companion GUI tools extracted & accessible via /api/tools/open (dry_run=True)
        code, open_writer = _http_json(
            f"{base}/api/tools/open",
            method="POST",
            payload={
                "action": "open_exe",
                "mod_id": "3821078180",
                "target": "写卡小工具/写卡小工具.exe",
                "dry_run": True,
            },
        )
        self.assertEqual(code, 200, open_writer)
        self.assertTrue(open_writer["ok"])

        code, open_diag = _http_json(
            f"{base}/api/tools/open",
            method="POST",
            payload={
                "action": "open_exe",
                "mod_id": "3821078180",
                "target": "诊断.exe",
                "dry_run": True,
            },
        )
        self.assertEqual(code, 200, open_diag)
        self.assertTrue(open_diag["ok"])

        # Headless daemon audiocpp_server.exe MUST NEVER appear in 3817030666 companion_actions and MUST be blocked (403)
        code, refreshed_mods = _http_json(f"{base}/api/mods")
        m3817_actions = next(m for m in refreshed_mods["mods"] if m["id"] == "3817030666")["companion_actions"]
        self.assertFalse(any("audiocpp" in json.dumps(a).lower() for a in m3817_actions))

        code_headless, _ = _http_json(
            f"{base}/api/tools/open",
            method="POST",
            payload={
                "action": "open_exe",
                "mod_id": "3817030666",
                "target": "A1IndexTTSMod/runtime/audiocpp_server.exe",
                "dry_run": True,
            },
        )
        self.assertEqual(code_headless, 403)

    # ------------------------------------------------------------------
    # 3. Dual-Mode Lossless .cfg Editor
    # ------------------------------------------------------------------
    def test_dual_mode_lossless_cfg_editor(self) -> None:
        base = self.app.base_url
        cfg_dir = self.ws.game_dir / "BepInEx" / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)

        # Case A: Raw seed INI with UTF-8-SIG BOM, CRLF, no # Setting type, and empty value key
        raw_seed = (
            "\ufeff[SpeechPanel]\r\n"
            "AutoRead = true\r\n"
            "VolumePercent = 100\r\n"
            "\r\n"
            "[Stage3Mvp]\r\n"
            "BreezeModelPath =\r\n"
        )
        seed_path = cfg_dir / "seed_test.cfg"
        seed_path.write_bytes(raw_seed.encode("utf-8"))

        code, det_seed = _http_json(f"{base}/api/configs/detail?file=seed_test.cfg")
        self.assertEqual(code, 200)
        sec_map = {s["name"]: {e["key"]: e for e in s["entries"]} for s in det_seed["sections"]}
        self.assertEqual(sec_map["SpeechPanel"]["AutoRead"]["widget"], "switch")
        self.assertEqual(sec_map["SpeechPanel"]["VolumePercent"]["widget"], "number")
        self.assertEqual(sec_map["Stage3Mvp"]["BreezeModelPath"]["value"], "")

        code, upd_seed = _http_json(
            f"{base}/api/configs/update",
            method="POST",
            payload={
                "file": "seed_test.cfg",
                "updates": [
                    {"section": "SpeechPanel", "key": "AutoRead", "value": False},
                    {"section": "SpeechPanel", "key": "VolumePercent", "value": "75"},
                ],
            },
        )
        self.assertEqual(code, 200)
        self.assertTrue(upd_seed["ok"])
        after_bytes = seed_path.read_bytes()
        self.assertTrue(after_bytes.startswith(b"\xef\xbb\xbf"), "UTF-8-SIG BOM was not preserved!")
        self.assertIn(b"\r\n", after_bytes, "CRLF line endings were not preserved!")
        self.assertIn(b"AutoRead = false\r\n", after_bytes)
        self.assertIn(b"VolumePercent = 75\r\n", after_bytes)
        self.assertIn(b"BreezeModelPath =\r\n", after_bytes)

        # Case B: Annotated BepInEx 6 ConfigFile with comments, acceptable values, range, hotkey
        annotated = (
            "## Settings file was created by plugin FanChenSuite v1.0\n"
            "## Plugin GUID: org.fanchen.suite\n\n"
            "[General]\n\n"
            "## 面板呼出热键\n"
            "# Setting type: KeyCode\n"
            "# Default value: F7\n"
            "ToggleKey = F7\n\n"
            "## 渲染后端模式\n"
            "# Setting type: String\n"
            "# Default value: Auto\n"
            "# Acceptable values: Auto, Nvidia, Vulkan\n"
            "GpuBackend = Auto\n\n"
            "## 音量增益百分比\n"
            "# Setting type: Int32\n"
            "# Default value: 80\n"
            "# Acceptable value range: From 0 to 100\n"
            "Gain = 80\n"
        )
        ann_path = cfg_dir / "org.fanchen.suite.cfg"
        ann_path.write_text(annotated, encoding="utf-8")

        code, det_ann = _http_json(f"{base}/api/configs/detail?file=org.fanchen.suite.cfg")
        self.assertEqual(code, 200)
        entries = {e["key"]: e for e in det_ann["sections"][0]["entries"]}
        self.assertEqual(entries["ToggleKey"]["widget"], "hotkey")
        self.assertEqual(entries["GpuBackend"]["widget"], "select")
        self.assertEqual(entries["GpuBackend"]["acceptable_values"], ["Auto", "Nvidia", "Vulkan"])
        self.assertEqual(entries["Gain"]["widget"], "slider")
        self.assertEqual(entries["Gain"]["range"]["min"], 0)
        self.assertEqual(entries["Gain"]["range"]["max"], 100)

        code, _ = _http_json(
            f"{base}/api/configs/update",
            method="POST",
            payload={
                "file": "org.fanchen.suite.cfg",
                "updates": [
                    {"section": "General", "key": "ToggleKey", "value": "F9"},
                    {"section": "General", "key": "GpuBackend", "value": "Vulkan"},
                    {"section": "General", "key": "Gain", "value": 95},
                ],
            },
        )
        self.assertEqual(code, 200)
        updated_ann = ann_path.read_text(encoding="utf-8")
        self.assertIn("## Settings file was created by plugin FanChenSuite v1.0", updated_ann)
        self.assertIn("## 面板呼出热键", updated_ann)
        self.assertIn("# Acceptable values: Auto, Nvidia, Vulkan", updated_ann)
        self.assertIn("ToggleKey = F9", updated_ann)
        self.assertIn("GpuBackend = Vulkan", updated_ann)
        self.assertIn("Gain = 95", updated_ann)

    # ------------------------------------------------------------------
    # 4. 1-Click RimSort Auto-Fix Across All 5 Fix Types
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_all_five_conflict_auto_fixes(self, _mock_running) -> None:
        base = self.app.base_url
        burn_id, lite_id = self.ws.add_groupchat_pair()

        # Deploy baseline once so manifest records GameAssembly hash, then simulate stale interop
        _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": "3817030666", "enabled": True})
        _http_json(f"{base}/api/deploy", method="POST", payload={"install_bepinex_if_missing": True})
        interop_dir = self.ws.game_dir / "BepInEx" / "interop"
        interop_dir.mkdir(parents=True, exist_ok=True)
        (interop_dir / "OldInterop.dll").write_bytes(b"OLD")
        (self.ws.game_dir / "GameAssembly.dll").write_bytes(b"NEW-GAMEASSEMBLY-UPDATED" * 4096)

        # Enable GroupChat Burn + Lite (mutual exclusion)
        _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": burn_id, "enabled": True})
        _http_json(f"{base}/api/mods/toggle", method="POST", payload={"mod_id": lite_id, "enabled": True})

        # Create SpeechInput Enabled=true crash cfg + Stray DLL in BepInEx/plugins/ root
        cfg_dir = self.ws.game_dir / "BepInEx" / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / "org.a1indextts.mod.cfg").write_text("[SpeechInput]\nEnabled = true\n", encoding="utf-8")

        plugins_root = self.ws.game_dir / "BepInEx" / "plugins"
        plugins_root.mkdir(parents=True, exist_ok=True)
        (plugins_root / "LooseRootMod.dll").write_bytes(b"MZ-LOOSE-DLL")

        code, conf_res = _http_json(f"{base}/api/conflicts")
        self.assertEqual(code, 200)
        by_cid = {c["id"]: c for c in conf_res["conflicts"]}

        self.assertIn("rule_crash:a1indextts_speech_input_crash", by_cid)
        self.assertIn("ai_url_whitespace", by_cid)
        self.assertIn("stray_dll:looserootmod.dll", by_cid)
        self.assertIn("baseline:interop_stale", by_cid)
        self.assertIn("rule_excl:a1groupchat_variant_conflict", by_cid)

        # Fix 1: set_cfg_value (SpeechInput crash)
        c1 = by_cid["rule_crash:a1indextts.mod.cfg"] if "rule_crash:a1indextts.mod.cfg" in by_cid else by_cid["rule_crash:a1indextts_speech_input_crash"]
        code, r1 = _http_json(
            f"{base}/api/conflicts/fix",
            method="POST",
            payload={"conflict_id": c1["id"], "fix_id": c1["auto_fix"]["fix_id"]},
        )
        self.assertEqual(code, 200)
        self.assertTrue(r1["ok"])
        self.assertNotIn(c1["id"], {c["id"] for c in r1["conflicts"]})

        # Fix 2: sync_ai_gateway (settings.json URL whitespace)
        c2 = by_cid["ai_url_whitespace"]
        code, r2 = _http_json(
            f"{base}/api/conflicts/fix",
            method="POST",
            payload={"conflict_id": c2["id"], "fix_id": c2["auto_fix"]["fix_id"]},
        )
        self.assertEqual(code, 200)
        self.assertTrue(r2["ok"])
        self.assertNotIn("ai_url_whitespace", {c["id"] for c in r2["conflicts"]})
        # Verify UTF-8-SIG BOM on settings.json was preserved!
        self.assertTrue((self.ws.appdata_dir / "settings.json").read_bytes().startswith(b"\xef\xbb\xbf"))

        # Fix 3: quarantine_stray_dll
        c3 = by_cid["stray_dll:looserootmod.dll"]
        code, r3 = _http_json(
            f"{base}/api/conflicts/fix",
            method="POST",
            payload={"conflict_id": c3["id"], "fix_id": c3["auto_fix"]["fix_id"]},
        )
        self.assertEqual(code, 200)
        self.assertTrue(r3["ok"])
        self.assertFalse((plugins_root / "LooseRootMod.dll").exists())
        self.assertTrue((plugins_root / "LooseRootMod" / "LooseRootMod.dll").is_file())

        # Fix 4: clean_interop
        c4 = by_cid["baseline:interop_stale"]
        code, r4 = _http_json(
            f"{base}/api/conflicts/fix",
            method="POST",
            payload={"conflict_id": c4["id"], "fix_id": c4["auto_fix"]["fix_id"]},
        )
        self.assertEqual(code, 200)
        self.assertTrue(r4["ok"])
        self.assertFalse(interop_dir.exists())

        # Fix 5: disable_mod (mutual exclusion)
        c5 = by_cid["rule_excl:a1groupchat_variant_conflict"]
        fix5 = (c5.get("auto_fixes") or [c5["auto_fix"]])[0]
        code, r5 = _http_json(
            f"{base}/api/conflicts/fix",
            method="POST",
            payload={"conflict_id": c5["id"], "fix_id": fix5["fix_id"]},
        )
        self.assertEqual(code, 200)
        self.assertTrue(r5["ok"])
        self.assertNotIn("rule_excl:a1groupchat_variant_conflict", {c["id"] for c in r5["conflicts"]})

    # ------------------------------------------------------------------
    # 5. Local .zip Import, Zip-Slip Blocking, Workshop Delete Protection, & Save Backups
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.backups.is_game_running", return_value=False)
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_local_zip_import_zipslip_and_save_backups(self, _mock_dep_run, _mock_bkp_run) -> None:
        base = self.app.base_url

        # Build a valid local zip mod in memory
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr("MyLocalPack/BepInEx/plugins/MyLocalPlugin/MyLocalPlugin.dll", b"MZ-LOCAL-MOD")
            zf.writestr("MyLocalPack/README.md", "# 本地导入测试包")
        valid_zip_bytes = buf.getvalue()

        code, imp = _http_json(
            f"{base}/api/mods/import",
            method="POST",
            payload={
                "filename": "MyLocalPack.zip",
                "data_base64": base64.b64encode(valid_zip_bytes).decode("ascii"),
            },
        )
        self.assertEqual(code, 200, imp)
        self.assertTrue(imp["ok"])
        local_mod_id = imp["mod_id"]
        self.assertTrue(str(local_mod_id).startswith("local:"))
        self.assertTrue(any(m["id"] == local_mod_id and m["source"] == "local" for m in imp["mods"]))

        # Zip-Slip archive MUST be rejected!
        evil_buf = io.BytesIO()
        with zipfile.ZipFile(evil_buf, "w") as zf:
            zf.writestr("../../evil_escape.dll", b"MZ-EVIL")
        evil_code, _ = _http_json(
            f"{base}/api/mods/import",
            method="POST",
            payload=evil_buf.getvalue(),
            headers={"Content-Type": "application/zip", "X-Filename": "evil.zip"},
        )
        self.assertIn(evil_code, (400, 403))
        self.assertFalse((self.ws.manager_data_dir / "evil_escape.dll").exists())

        # Deleting a Steam Workshop mod MUST be refused!
        del_ws_code, _ = _http_json(
            f"{base}/api/mods/delete",
            method="POST",
            payload={"mod_id": "3817030666"},
        )
        self.assertGreaterEqual(del_ws_code, 400)
        self.assertTrue((self.ws.workshop_dir / "3817030666").is_dir())

        # Deleting the local imported mod succeeds cleanly
        del_loc_code, del_loc = _http_json(
            f"{base}/api/mods/delete",
            method="POST",
            payload={"mod_id": local_mod_id},
        )
        self.assertEqual(del_loc_code, 200)
        self.assertTrue(del_loc["ok"])
        self.assertFalse(any(m["id"] == local_mod_id for m in del_loc["mods"]))

        # Save & Settings Backup Vault: excludes operation.lock & .new-game/, restores cleanly
        code, b_create = _http_json(
            f"{base}/api/backups/create",
            method="POST",
            payload={"note": "启用大型模组前快照"},
        )
        self.assertEqual(code, 200, b_create)
        self.assertTrue(b_create["ok"])
        b_id = b_create["backup"]["id"]
        b_zip_path = self.ws.manager_data_dir / "backups" / b_create["backup"]["filename"]
        with zipfile.ZipFile(b_zip_path, "r") as zf:
            names = zf.namelist()
            self.assertTrue(any("StorageV1/1.0/0000000000000001/slots/manual_01/gameworld.msgpack" in n for n in names))
            self.assertFalse(any("operation.lock" in n for n in names))
            self.assertFalse(any(".new-game" in n for n in names))

        # Mutate save on disk, then restore backup -> verifies restoration + safety snapshot creation
        save_slot_file = (
            self.ws.appdata_dir / "StorageV1" / "1.0" / "0000000000000001" / "slots" / "manual_01" / "gameworld.msgpack"
        )
        save_slot_file.write_bytes(b"CORRUPTED_SAVE_DATA")

        code, b_rest = _http_json(
            f"{base}/api/backups/restore",
            method="POST",
            payload={"backup_id": b_id},
        )
        self.assertEqual(code, 200, b_rest)
        self.assertTrue(b_rest["ok"])
        self.assertEqual(save_slot_file.read_bytes(), b"SAVED_WORLD_STATE_V1")
        self.assertGreaterEqual(len(b_rest["backups"]), 2, "Pre-restore safety snapshot should have been created")

        # Launch with auto_backup=True & dry_run=True creates an auto snapshot
        before_count = len(b_rest["backups"])
        code, l_res = _http_json(
            f"{base}/api/launch",
            method="POST",
            payload={"mode": "steam", "auto_backup": True, "dry_run": True},
        )
        self.assertEqual(code, 200)
        self.assertTrue(l_res["ok"])
        code, b_list = _http_json(f"{base}/api/backups")
        self.assertEqual(len(b_list["backups"]), before_count + 1)

        # Delete backup
        code, b_del = _http_json(f"{base}/api/backups/delete", method="POST", payload={"backup_id": b_id})
        self.assertEqual(code, 200)
        self.assertTrue(b_del["ok"])


if __name__ == "__main__":
    unittest.main()
