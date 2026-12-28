"""Isolated temporary directory fixtures mirroring real 《不问凡尘》 (AppID 4209920) layouts.

NEVER touches the user's real Steam, Game, or AppData directories.
"""

from __future__ import annotations

import json
import tempfile
import zipfile
from pathlib import Path
from typing import Any


def _write_text(path: Path, text: str) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    return path


def _write_bytes(path: Path, data: bytes) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return path


def _write_json(path: Path, obj: Any) -> Path:
    return _write_text(path, json.dumps(obj, ensure_ascii=False, indent=2))


class SyntheticWorkspace:
    """Self-contained temp workspace containing fake Steam, Game, Workshop, AppData, and ManagerData."""

    def __init__(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="fanchen_mm_test_")
        self.root = Path(self._tmp.name)
        self.steam_root = self.root / "Steam"
        self.game_dir = self.steam_root / "steamapps" / "common" / "A1"
        self.workshop_dir = self.steam_root / "steamapps" / "workshop" / "content" / "4209920"
        self.appdata_dir = self.root / "AppData" / "LocalLow" / "Nuverse" / "WorldApart"
        self.manager_data_dir = self.root / "manager_data"

        for d in (
            self.steam_root,
            self.game_dir,
            self.workshop_dir,
            self.appdata_dir,
            self.manager_data_dir,
        ):
            d.mkdir(parents=True, exist_ok=True)

        self._populate_game_files()
        self._populate_appdata()
        self._populate_workshop()

    def cleanup(self) -> None:
        self._tmp.cleanup()

    def __enter__(self) -> "SyntheticWorkspace":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.cleanup()

    def _populate_game_files(self) -> None:
        _write_bytes(self.game_dir / "WorldApart.exe", b"MZ-FAKE-WORLDAPART-EXE")
        _write_bytes(self.game_dir / "GameAssembly.dll", b"FAKE-IL2CPP-GAMEASSEMBLY-V1" * 4096)
        _write_bytes(
            self.game_dir / "WorldApart_Data" / "il2cpp_data" / "Metadata" / "global-metadata.dat",
            b"FAKE-GLOBAL-METADATA-V1" * 2048,
        )

    def _populate_appdata(self) -> None:
        _write_json(
            self.appdata_dir / "settings.json",
            {
                "url": " http://127.0.0.1:18765/v1",
                "apiKey": "AQ.00000000_MOCK_API_KEY_00000000",
                "model": "gemini-helium",
                "contextSize": 65536,
                "volume": 0.75,
                "language": "zh-CN",
                "unrelatedFlag": True,
            },
        )
        _write_json(
            self.appdata_dir / "ainpc_custom.json",
            {
                "_examples": {
                    "note": "Keep this documentation block intact",
                    "sample_extra_body": {"reasoning_effort": "minimal"},
                },
                "max_tokens": 0,
                "structured_output": True,
                "headers": {"X-Custom-Test": "1"},
                "extra_body": {"reasoning_effort": "minimal"},
            },
        )
        _write_text(self.appdata_dir / "saves" / "slot1.sav", "PLAYER_SAVE_DATA_DO_NOT_DELETE")

    def _populate_workshop(self) -> None:
        # 1a. Native UGC Mod A (touches spaces/10005/npc_100000 and spaces/10006/npc_200001)
        ugc_a = self.workshop_dir / "3800000001"
        _write_json(
            ugc_a / "mod.json",
            {
                "schemaVersion": 1,
                "modId": "ugc_beauty_a",
                "name": "清风立绘增强A",
                "version": "1.0.0",
            },
        )
        _write_text(ugc_a / "spaces" / "10005" / "npc_100000" / "npc.json", '{"name":"苏晚"}')
        _write_text(ugc_a / "spaces" / "10006" / "npc_200001" / "npc.json", '{"name":"林羽"}')

        # 1b. Native UGC Mod B (overlaps spaces/10005/npc_100000!)
        ugc_b = self.workshop_dir / "3800000002"
        _write_json(
            ugc_b / "mod.json",
            {
                "schemaVersion": 1,
                "modId": "ugc_beauty_b",
                "name": "墨韵立绘重制B",
                "version": "1.1.0",
            },
        )
        _write_text(ugc_b / "spaces" / "10005" / "npc_100000" / "npc.json", '{"name":"苏晚-重制"}')

        # 2. BepInEx Mirror Mod (3817030666 - A1IndexTTSMod style)
        mirror = self.workshop_dir / "3817030666"
        _write_text(mirror / "component.txt", "tts-index\n")
        _write_bytes(mirror / "A1" / "winhttp.dll", b"FAKE-DOORSTOP-WINHTTP")
        _write_text(
            mirror / "A1" / "doorstop_config.ini",
            "[General]\nenabled = true\ntarget_assembly = BepInEx\\core\\BepInEx.Unity.IL2CPP.dll\n",
        )
        _write_bytes(mirror / "A1" / "dotnet" / "System.Runtime.dll", b"FAKE-DOTNET-RUNTIME")
        _write_bytes(mirror / "A1" / "BepInEx" / "core" / "BepInEx.Core.dll", b"FAKE-BEPINEX-CORE")
        _write_bytes(mirror / "A1" / "BepInEx" / "core" / "BepInEx.Unity.IL2CPP.dll", b"FAKE-BEPINEX-IL2CPP")
        _write_bytes(mirror / "A1" / "BepInEx" / "unity-libs" / "2022.3.43.zip", b"PK\x05\x06" + b"\x00" * 18)
        _write_bytes(
            mirror / "A1" / "BepInEx" / "plugins" / "LocalModManager.Abstractions.dll",
            b"FAKE-LOCALMODMANAGER-ABSTRACTIONS",
        )
        _write_bytes(
            mirror / "A1" / "BepInEx" / "plugins" / "A1Tts.Contracts.dll",
            b"FAKE-A1TTS-CONTRACTS",
        )
        _write_bytes(
            mirror / "A1" / "BepInEx" / "plugins" / "A1IndexTTSMod" / "A1IndexTTSMod.dll",
            b"MZ-FAKE-A1INDEXTTS-PLUGIN",
        )
        _write_text(
            mirror / "A1" / "BepInEx" / "config" / "org.a1indextts.mod.cfg",
            "[SpeechInput]\nEnabled = false\n",
        )
        _write_text(mirror / "A1" / "A1IndexTTSData" / "preset.json", '{"speaker":"default"}')

        # 3. BepInEx Nested Zip Mod (3821078180 - BuWenFanChen style)
        zip_mod_dir = self.workshop_dir / "3821078180"
        zip_mod_dir.mkdir(parents=True, exist_ok=True)
        zip_path = zip_mod_dir / "BuWenFanChen_v1.0.zip"
        with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr("winhttp.dll", b"BUNDLED-OLD-WINHTTP-DO-NOT-OVERWRITE")
            zf.writestr("doorstop_config.ini", "[General]\nenabled = true\n")
            zf.writestr("BepInEx/core/BepInEx.Core.dll", b"BUNDLED-OLD-BEPINEX-CORE-DO-NOT-OVERWRITE")
            zf.writestr("BepInEx/plugins/BuWenFanChen.Contracts.dll", b"MZ-FAKE-BUWENFANCHEN-CONTRACTS")
            zf.writestr("BepInEx/plugins/BuWenFanChen/BuWenFanChen.dll", b"MZ-FAKE-BUWENFANCHEN-PLUGIN")
            zf.writestr("BepInEx/config/BuWenFanChen.cfg", "[General]\nDefaultOption = original\n")

        # 4. BepInEx Direct Mod (3841847580 - FanChenSuite, F7 hotkey in rules)
        direct_a = self.workshop_dir / "3841847580"
        _write_bytes(
            direct_a / "BepInEx" / "plugins" / "FanChenSuite" / "FanChenSuite.dll",
            b"MZ-FAKE-FANCHENSUITE-PLUGIN",
        )

        # 5. Another Direct Mod colliding on F7 hotkey (小游戏速玩 / MiniGameQuickPlay in rules.json)
        direct_b = self.workshop_dir / "3899990001"
        _write_bytes(
            direct_b / "BepInEx" / "plugins" / "MiniGameQuickPlay" / "MiniGameQuickPlay.dll",
            b"MZ-FAKE-MINIGAME-PLUGIN",
        )
        _write_text(direct_b / "README.txt", "小游戏速玩 插件，按 F7 打开菜单")

        # 6. External Tool Mod (standalone .exe without BepInEx/plugins)
        ext_tool = self.workshop_dir / "3899990002"
        _write_bytes(ext_tool / "FanChenHelper.exe", b"MZ-FAKE-HELPER-TOOL")
        _write_text(ext_tool / "README.md", "# 外部辅助工具")

    def add_groupchat_pair(self) -> tuple[str, str]:
        """Add mutually exclusive A1GroupChat Burn & Lite mods into the temp Workshop."""
        burn_id = "3899990010"
        lite_id = "3899990011"
        _write_bytes(
            self.workshop_dir / burn_id / "BepInEx" / "plugins" / "A1GroupChatBurn" / "A1GroupChat.Burn.dll",
            b"FAKE-GROUPCHAT-BURN",
        )
        _write_bytes(
            self.workshop_dir / lite_id / "BepInEx" / "plugins" / "A1GroupChatLite" / "A1GroupChat.Lite.dll",
            b"FAKE-GROUPCHAT-LITE",
        )
        return burn_id, lite_id
