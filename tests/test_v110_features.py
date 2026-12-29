"""v1.1.0 Comprehensive Regression & Cross-Language Parity Test Suite (#158 / #182).

Covers all 8 mandatory v1.1.0 engineering items + release kit integrity inside isolated temp directories:
1. Default BepInEx 6 console suppression (`[Logging.Console] Enabled = false`) across Python, C#, & `install_ingame.ps1`,
   preservation of existing user `BepInEx.cfg`, and lossless `baseline:bepinex_console_enabled` diagnostic & auto-fix.
2. `app.py --parent-pid` Win32 SYNCHRONIZE handle watchdog graceful exit (fixing Steam "Running" hang) + C# launcher guards.
3. Multi-provider AI detection matrix (6 providers incl. siliconflow + local gateway prefix), API key preservation,
   non-Gemini `reasoning_effort` cleanup, and non-blocking `TestAiConnectionAsync` (200 & 401 secret redaction).
4. ESC pause menu native hover highlight IL2CPP contract (`TitleAndEscapeEntryHooks.cs` & `SafeReflection.cs`).
5. Byte-identical Python vs C# `source_fingerprint` + Preloader boot-time mod hot-sync (without `pending_ops.json`):
   v1.0.0 manifest lazy backfill, DLL update with user `.cfg` preservation, `.dll.disabled` non-resurrection,
   missing Workshop dir resilience, and winning `native_ugc` `_fanchen_override` refresh.
6. Loose `bepinex_direct` clutter filtering (`Install.bat`/`README.md`/`LICENSE`/`source/`) while preserving `assets/`
   AND protecting `bepinex_mirror` plugin-internal `scripts/*.ps1`.
7. Custom profile CRUD (create/overwrite/delete) + built-in `纯净原版` double protection (Python & C#) + extended C#
   `SanitizeExternalUgcText` verification (box-drawing/blocks/symbols/emoji stripped; CJK + Chinese punctuation preserved).
8. `local_mods/` top-level `.zip` auto-extraction (UTF-8 & GBK Chinese single-wrapper zips, move to `_imported_archives/`,
   zero re-extract on rescan, Zip-Slip traversal block, corrupt zip resilience) in BOTH Python & C#.
9. v1.1.0 Workshop BBCode (`[code]`-free), `workshop_changenote.txt`, `fanchen_manager_self.json` (`1.1.0`), & `CHANGELOG.md`.
"""

from __future__ import annotations

import http.server
import json
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import zipfile
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

import fanchen_mm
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
    write_bridge_config,
)
from fanchen_mm.deployer import (
    compute_mod_source_fingerprint,
    delete_profile,
    load_manifest,
    save_manifest,
    save_profile,
)
from tests.fixtures import SyntheticWorkspace
from tests.test_v2_workshop_and_standalone import (
    DOTNET_EXE,
    INGAME_SRC_DIR,
    PREBUILT_DIR,
    VALID_1X1_PNG,
)
from tests.test_v21_public_release import (
    DIST_DIR,
    FULL_RELEASE_ZIP,
    PLUGIN_ONLY_ZIP,
    WORKSHOP_BBCODE_FILE,
    WORKSHOP_CONTENT_DIR,
    _populate_yanling_payload_mod,
)

PATCHER_DLL = PREBUILT_DIR / "patchers" / "FanChenModManager.Patcher" / "FanChenModManager.Patcher.dll"
INGAME_DLL = PREBUILT_DIR / "plugins" / "FanChenModManager.InGame" / "FanChenModManager.InGame.dll"
REF_CACHE = INGAME_SRC_DIR / ".ref_cache"
MOCK_TEST_API_KEY = "AQ.00000000_MOCK_API_KEY_00000000"


def _run_csharp_harness(
    program_cs: str,
    args: list[str],
    *,
    reference_dll: Path = PATCHER_DLL,
    project_name: str = "V110Harness",
    timeout: int = 90,
) -> subprocess.CompletedProcess[str]:
    with tempfile.TemporaryDirectory(
        prefix=f"fanchen_{project_name.lower()}_",
        ignore_cleanup_errors=True,
    ) as tmp_str:
        tmp_dir = Path(tmp_str)
        refs_xml = "\n".join(
            f'    <Reference Include="{dll.stem}"><HintPath>{dll}</HintPath></Reference>'
            for dll in sorted(REF_CACHE.rglob("*.dll"))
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
    <Reference Include="{reference_dll.stem}">
      <HintPath>{reference_dll}</HintPath>
    </Reference>
{refs_xml}
  </ItemGroup>
</Project>
"""
        (tmp_dir / f"{project_name}.csproj").write_text(csproj_xml, encoding="utf-8")
        (tmp_dir / "Program.cs").write_text(program_cs, encoding="utf-8")
        return subprocess.run(
            [
                str(DOTNET_EXE),
                "run",
                "--project",
                str(tmp_dir / f"{project_name}.csproj"),
                "-c",
                "Release",
                "--",
                *args,
            ],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
            check=False,
        )


def _create_gbk_zip(dest_zip: Path, entries: dict[str, bytes]) -> None:
    """Create a zip archive whose filenames are encoded in GBK (flag_bits without UTF-8 bit 0x800),
    reproducing real Chinese Windows WinRAR / Bandizip archives."""
    with zipfile.ZipFile(dest_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for arc_name, data in entries.items():
            zi = zipfile.ZipInfo(arc_name)
            zi.flag_bits &= ~0x800
            # Patch Python's filename encoding to legacy CP936/GBK bytes stored as CP437
            gbk_bytes = arc_name.encode("gbk")
            zi.filename = gbk_bytes.decode("cp437")
            zf.writestr(zi, data)


class _MockAiHandler(http.server.BaseHTTPRequestHandler):
    received_bodies: list[dict[str, Any]] = []
    status_mode: str = "ok"
    models_mode: str = "ok"

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
        return

    def do_GET(self) -> None:
        if type(self).models_mode == "not_found":
            payload = json.dumps({"error": {"message": "Not Found"}}).encode("utf-8")
            self.send_response(404)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return

        if type(self).models_mode == "unauthorized":
            auth = self.headers.get("Authorization", "")
            payload = json.dumps({"error": {"message": f"Unauthorized key: {auth}"}}).encode("utf-8")
            self.send_response(401)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return

        if type(self).models_mode == "google_no_created":
            # Google OpenAI-compat /models omits `created` timestamps and mixes non-chat media/robotics/live models
            google_items = [
                {"id": "gemma-3-27b-it"},
                {"id": "gemini-2.5-flash"},
                {"id": "gemini-3.1-pro-preview"},
                {"id": "gemini-3.5-flash-lite"},
                {"id": "gemini-3.8-flash"},
                {"id": "gemini-helium"},
                {"id": "gemini-4-neon"},
                # Non-chat models that MUST be filtered out (#277 / #278)
                {"id": "gemini-3.8-flash-image"},
                {"id": "nano-banana-pro"},
                {"id": "lyria-2"},
                {"id": "genie-3-world"},
                {"id": "gemini-robotics-er-1.5"},
                {"id": "gemini-computer-use-preview"},
                {"id": "deep-research-pro-preview"},
                {"id": "gemini-2.5-flash-live"},
                {"id": "live-translate-preview"},
                {"id": "gemini-decision-v1"},
                {"id": "antigravity-preview"},
                {"id": "gemini-3-customtools"},
                {"id": "cogvideox-5b"},
                {"id": "wan2.1-t2v-14b"},
                {"id": "wan-video-pro"},
                {"id": "cosyvoice-v2"},
                {"id": "fish-speech-1.5"},
                {"id": "sensevoice-small"},
                {"id": "funasr-paraformer"},
                {"id": "index-tts-v2"},
                {"id": "paraformer-asr"},
            ]
            payload = json.dumps({"object": "list", "data": google_items}, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return

        data_items = [
            # Non-chat models that MUST be filtered out
            {"id": "text-embedding-3-large", "created": 1999999999},
            {"id": "whisper-1", "created": 1999999998},
            {"id": "tts-1-hd", "created": 1999999997},
            {"id": "dall-e-3", "created": 1999999996},
            {"id": "omni-moderation-latest", "created": 1999999995},
            {"id": "BAAI/bge-reranker-v2-m3", "created": 1999999994},
            {"id": "bge-large-zh-v1.5", "created": 1999999993},
            {"id": "imagen-3.0-generate", "created": 1999999992},
            {"id": "veo-2.0-generate", "created": 1999999991},
            {"id": "aqa", "created": 1999999990},
            {"id": "gpt-audio-preview", "created": 1999999989},
            {"id": "gpt-4-transcribe", "created": 1999999988},
            {"id": "wan2.1-video", "created": 1999999987},
            {"id": "cosyvoice-v2", "created": 1999999986},
            # Valid chat models (28 unique + 2 duplicates with varying created timestamps)
            {"id": "deepseek-flash", "created": 1798000500},
            {"id": "deepseek-flash", "created": 1798000100},  # duplicate
            {"id": "deepseek-v4-pro", "created": 1798000490},
            {"id": "qwen3.8-flash", "created": 1798000480},
            {"id": "qwen4-max", "created": 1798000470},
            {"id": "gpt-6.3-astra", "created": 1798000460},
            {"id": "gpt-6.2-sol", "created": 1798000450},
            {"id": "gpt-6.2-sol", "created": 1798000050},  # duplicate
            {"id": "doubao-seed-2.1-pro", "created": 1798000440},
            {"id": "doubao-seed-2.1-turbo", "created": 1798000430},
            {"id": "gemini-4-neon", "created": 1798000420},
            {"id": "gemini-4-carbon", "created": 1798000410},
            *[
                {"id": f"chat-model-{i:02d}", "created": 1798000400 - i}
                for i in range(11, 29)
            ],
        ]
        payload = json.dumps({"object": "list", "data": data_items}, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def do_POST(self) -> None:
        length = int(self.headers.get("Content-Length") or "0")
        raw = self.rfile.read(length) if length > 0 else b"{}"
        try:
            body = json.loads(raw.decode("utf-8", errors="replace"))
        except json.JSONDecodeError:
            body = {}
        type(self).received_bodies.append(body)

        if type(self).status_mode == "minimal_unsupported" and body.get("reasoning_effort") == "minimal":
            payload = json.dumps(
                {"error": {"message": "Thinking level MINIMAL is not supported for this model."}},
                ensure_ascii=False,
            ).encode("utf-8")
            self.send_response(400)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return

        if type(self).status_mode == "unauthorized":
            auth = self.headers.get("Authorization", "")
            payload = json.dumps(
                {"error": {"message": f"Invalid API key rejected: {auth}"}},
                ensure_ascii=False,
            ).encode("utf-8")
            self.send_response(401)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return

        payload = json.dumps(
            {
                "id": "chatcmpl-v110-mock",
                "choices": [{"message": {"role": "assistant", "content": "OK_MOCK_REPLY"}}],
            },
            ensure_ascii=False,
        ).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


class TestV110Features(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. Default BepInEx Console Disabled + Lossless Conflict Fix (Python, C#, install_ingame.ps1)
    # ------------------------------------------------------------------
    def test_01_bepinex_console_disabled_by_default_and_lossless_conflict_fix(self) -> None:
        # 1a. Python ensure_bepinex_baseline writes [Logging.Console] Enabled = false on fresh game_dir
        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            res = ensure_bepinex_baseline(paths)
            self.assertTrue(res["success"], res)
            cfg_path = ws.game_dir / "BepInEx" / "config" / "BepInEx.cfg"
            cfg_txt = cfg_path.read_text(encoding="utf-8")
            self.assertIn("[Logging.Console]", cfg_txt)
            self.assertIn("Enabled = false", cfg_txt)

            # Re-deploy MUST NOT overwrite an existing user BepInEx.cfg where Enabled = true
            user_cfg = (
                "## User custom header comment\r\n"
                "[Chainloader]\r\n"
                "HideManagerGameObject = true\r\n"
                "\r\n"
                "[Logging.Console]\r\n"
                "## Keep this Chinese comment intact: 调试控制台开关\r\n"
                "Enabled = true\r\n"
            )
            cfg_path.write_bytes(user_cfg.encode("utf-8"))
            dep = deploy_mods(paths, scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths)), load_state(paths))
            self.assertTrue(dep.success, dep.to_dict())
            self.assertIn("Enabled = true", cfg_path.read_text(encoding="utf-8"))

            # Python conflict detector MUST flag baseline:bepinex_console_enabled and fix losslessly
            rules = load_rules(paths=paths)
            mods = scan_all_mods(paths, state=load_state(paths), rules=rules)
            py_conflicts = [c.to_dict() for c in analyze_conflicts(mods, paths, rules)]
            con_c = next((c for c in py_conflicts if c["id"] == "baseline:bepinex_console_enabled"), None)
            self.assertIsNotNone(con_c, f"Python missed baseline:bepinex_console_enabled: {py_conflicts}")
            assert con_c is not None
            self.assertEqual(con_c["severity"], "warning")
            self.assertEqual(con_c["category"], "baseline_security")
            fix = con_c["auto_fix"]
            self.assertEqual(fix["fix_id"], "disable_bepinex_console")
            self.assertEqual(fix["kind"], "set_cfg_value")
            self.assertEqual(fix["params"]["file"], "BepInEx.cfg")
            self.assertEqual(fix["params"]["section"], "Logging.Console")
            self.assertEqual(fix["params"]["key"], "Enabled")
            self.assertEqual(fix["params"]["value"], "false")

            fix_res = apply_conflict_fix(paths, "baseline:bepinex_console_enabled", "disable_bepinex_console")
            self.assertTrue(fix_res["ok"], fix_res)
            fixed_raw = cfg_path.read_bytes()
            fixed_txt = fixed_raw.decode("utf-8")
            self.assertIn("调试控制台开关", fixed_txt)
            self.assertIn("Enabled = false", fixed_txt)
            self.assertIn(b"\r\n", fixed_raw)

            after_conflicts = [c.to_dict() for c in analyze_conflicts(mods, paths, rules)]
            self.assertFalse(any(c["id"] == "baseline:bepinex_console_enabled" for c in after_conflicts))

        # 1b. install_ingame.ps1 (via 一键安装到游戏.bat) writes [Logging.Console] Enabled = false on fresh game_dir
        with tempfile.TemporaryDirectory(prefix="fanchen_ps_console_") as ps_tmp:
            clean_game = Path(ps_tmp) / "CleanA1"
            clean_game.mkdir(parents=True, exist_ok=True)
            (clean_game / "WorldApart.exe").write_bytes(b"MZ-CLEAN")
            (clean_game / "GameAssembly.dll").write_bytes(b"MZ-GA" * 16)
            proc_ps = subprocess.run(
                ["cmd.exe", "/d", "/c", str(PROJECT_ROOT / "一键安装到游戏.bat"), "-Mode", "Install", "-GameRoot", str(clean_game)],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=60,
                check=False,
            )
            self.assertEqual(proc_ps.returncode, 0, f"install_ingame failed:\n{proc_ps.stdout}\n{proc_ps.stderr}")
            ps_cfg = (clean_game / "BepInEx" / "config" / "BepInEx.cfg").read_text(encoding="utf-8-sig")
            self.assertIn("[Logging.Console]", ps_cfg)
            self.assertIn("Enabled = false", ps_cfg)

        # 1c. C# StandaloneFullDeployer + StandaloneConflictEngine parity
        with SyntheticWorkspace() as ws_cs:
            paths_cs = AppPaths(
                steam_root=ws_cs.steam_root,
                game_dir=ws_cs.game_dir,
                workshop_dir=ws_cs.workshop_dir,
                appdata_dir=ws_cs.appdata_dir,
                manager_data_dir=ws_cs.manager_data_dir,
            )
            st_cs = load_state(paths_cs)
            st_cs["enabled_mods"]["3817030666"] = True
            save_state(paths_cs, st_cs)
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Text;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_CONSOLE_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string cfgPath = Path.Combine(args[0], "BepInEx", "config", "BepInEx.cfg");
if (File.Exists(cfgPath)) File.Delete(cfgPath);

// 1) Fresh deploy creates BepInEx.cfg with [Logging.Console] Enabled = false
var dep1 = StandaloneFullDeployer.DeployMods(sp);
Assert(dep1.Success, "Fresh C# DeployMods failed: " + dep1.Message);
string freshCfg = File.ReadAllText(cfgPath);
Assert(freshCfg.Contains("[Logging.Console]") && freshCfg.Contains("Enabled = false"), "C# fresh BepInEx.cfg missing Logging.Console=false");

// 2) Existing Enabled = true is preserved across DeployMods
string userCfg = "## User Comment 保留注释\r\n[Logging.Console]\r\nEnabled = true\r\n";
File.WriteAllBytes(cfgPath, Encoding.UTF8.GetBytes(userCfg));
var dep2 = StandaloneFullDeployer.DeployMods(sp);
Assert(dep2.Success, "Second C# DeployMods failed");
Assert(File.ReadAllText(cfgPath).Contains("Enabled = true"), "C# DeployMods overwrote user BepInEx.cfg Enabled=true!");

// 3) StandaloneConflictEngine detects baseline:bepinex_console_enabled and auto-fixes losslessly
var mods = StandaloneModScanner.ScanAllMods(sp);
var conflicts = StandaloneConflictEngine.AnalyzeConflicts(mods, sp);
var hit = conflicts.FirstOrDefault(c => c.Id == "baseline:bepinex_console_enabled");
Assert(hit != null, "C# missed baseline:bepinex_console_enabled");
Assert(hit!.Severity == "warning" && hit.AutoFix != null && hit.AutoFix.Kind == "set_cfg_value", "Invalid C# conflict shape");

bool ok = StandaloneConflictEngine.ExecuteAutoFix(sp, hit.AutoFix!, out string msg, gameCurrentlyRunning: false);
Assert(ok, "C# ExecuteAutoFix failed: " + msg);
byte[] fixedBytes = File.ReadAllBytes(cfgPath);
string fixedText = Encoding.UTF8.GetString(fixedBytes);
Assert(fixedText.Contains("保留注释") && fixedText.Contains("Enabled = false"), "C# lossless fix damaged comments or value");
Assert(fixedText.Contains("\r\n"), "C# lossless fix lost CRLF line endings");

var after = StandaloneConflictEngine.AnalyzeConflicts(mods, sp);
Assert(!after.Any(c => c.Id == "baseline:bepinex_console_enabled"), "Conflict did not clear after C# fix");
Console.WriteLine("CS_V110_CONSOLE_ALL_OK");
"""
            proc_cs = _run_csharp_harness(
                program_cs,
                [str(ws_cs.game_dir), str(ws_cs.workshop_dir), str(ws_cs.appdata_dir), str(ws_cs.manager_data_dir)],
                project_name="V110ConsoleHarness",
            )
            self.assertEqual(proc_cs.returncode, 0, f"STDOUT:{proc_cs.stdout}\nSTDERR:{proc_cs.stderr}")
            self.assertIn("CS_V110_CONSOLE_ALL_OK", proc_cs.stdout)

    # ------------------------------------------------------------------
    # 2. `--parent-pid` Watchdog Graceful Exit (#157) + C# Launcher Guards
    # ------------------------------------------------------------------
    def test_02_parent_pid_watchdog_graceful_exit_and_steam_job_guard(self) -> None:
        # 2a. Static guard verification in C# launchers
        ai_svc_cs = (INGAME_SRC_DIR / "FanChenModManager.Shared" / "StandaloneSaveAndAiService.cs").read_text(encoding="utf-8")
        store_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "InGameStateStore.cs").read_text(encoding="utf-8")
        self.assertIn('psi.ArgumentList.Add("--parent-pid")', ai_svc_cs)
        self.assertIn("Environment.ProcessId", ai_svc_cs)
        self.assertIn('psi.ArgumentList.Add("--parent-pid")', store_cs)
        self.assertIn("Environment.ProcessId", store_cs)
        self.assertIn("OpenExternalModsFolder", store_cs)
        self.assertIn("explorer.exe", store_cs)

        # 2b. Live process test: spawn short-lived dummy parent, launch app.py --parent-pid <dummy_pid> on port 0
        with tempfile.TemporaryDirectory(prefix="fanchen_ppid_") as tmp_dir:
            dummy_parent = subprocess.Popen(
                [sys.executable, "-B", "-c", "import time; time.sleep(1.5)"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            app_proc: subprocess.Popen[str] | None = None
            try:
                app_proc = subprocess.Popen(
                    [
                        sys.executable,
                        "-B",
                        str(PROJECT_ROOT / "app.py"),
                        "--host",
                        "127.0.0.1",
                        "--port",
                        "0",
                        "--gateway-port",
                        "0",
                        "--no-browser",
                        "--data-dir",
                        tmp_dir,
                        "--parent-pid",
                        str(dummy_parent.pid),
                    ],
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                )
                # Wait for dummy parent to finish, then app.py MUST self-exit cleanly within 6 seconds!
                dummy_parent.wait(timeout=10)
                t0 = time.monotonic()
                out, err = app_proc.communicate(timeout=8)
                elapsed = time.monotonic() - t0
                self.assertEqual(app_proc.returncode, 0, f"app.py did not exit cleanly after parent died:\n{out}\n{err}")
                self.assertLess(elapsed, 6.0, f"app.py took too long to exit after parent died ({elapsed:.2f}s)")
                self.assertIn("关联父进程", out)
            finally:
                if dummy_parent.poll() is None:
                    dummy_parent.kill()
                if app_proc is not None and app_proc.poll() is None:
                    app_proc.kill()

            # 2c. Already-exited PID causes immediate exit 0
            dead_proc = subprocess.run(
                [
                    sys.executable,
                    "-B",
                    str(PROJECT_ROOT / "app.py"),
                    "--host",
                    "127.0.0.1",
                    "--port",
                    "0",
                    "--gateway-port",
                    "0",
                    "--no-browser",
                    "--data-dir",
                    tmp_dir,
                    "--parent-pid",
                    str(dummy_parent.pid),
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=10,
                check=False,
            )
            self.assertEqual(dead_proc.returncode, 0, dead_proc.stderr)

    # ------------------------------------------------------------------
    # 3. Multi-Provider AI Detection, Key Preservation, & TestAiConnectionAsync
    # ------------------------------------------------------------------
    def test_03_multi_provider_detection_api_key_preservation_and_connection_test_csharp(self) -> None:
        _MockAiHandler.received_bodies = []
        _MockAiHandler.status_mode = "ok"
        httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _MockAiHandler)
        mock_port = httpd.server_address[1]
        server_thread = threading.Thread(target=httpd.serve_forever, daemon=True)
        server_thread.start()

        try:
            with SyntheticWorkspace() as ws:
                # Seed settings.json with Gemini + mock key + reasoning_effort, plus ainpc_custom.json with _examples
                settings_path = ws.appdata_dir / "settings.json"
                settings_path.write_text(
                    json.dumps(
                        {
                            "ainpc": {
                                "mode": 1,
                                "url": "https://generativelanguage.googleapis.com/v1beta/openai",
                                "apiKey": MOCK_TEST_API_KEY,
                                "model": "gemini-2.5-flash",
                                "timeout": 30,
                                "extra_body": {"reasoning_effort": "minimal"},
                            }
                        },
                        ensure_ascii=False,
                        indent=2,
                    ),
                    encoding="utf-8",
                )
                custom_path = ws.appdata_dir / "ainpc_custom.json"
                custom_path.write_text(
                    json.dumps(
                        {
                            "_examples": {"keep_me": True},
                            "extra_body": {"reasoning_effort": "minimal"},
                        },
                        ensure_ascii=False,
                        indent=2,
                    ),
                    encoding="utf-8",
                )

                program_cs = r"""using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_AI_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string mockUrl = args[4];
string mockKey = args[5];

// 1) 6 Provider presets (2026-12 active Model IDs) & DetectProvider matrix (URL domain priority over model name!)
var presets = StandaloneSaveAndAiService.GetProviderPresets();
Assert(presets.Count == 6, "Expected 6 provider presets, got " + presets.Count);
var byId = presets.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
Assert(byId["deepseek"].Models.Any(m => m.Id == "deepseek-flash") && byId["deepseek"].Models.Any(m => m.Id == "deepseek-v4-pro"), "DeepSeek 2026-12 presets missing");
Assert(byId["qwen"].Models.Any(m => m.Id == "qwen3.8-flash") && byId["qwen"].Models.Any(m => m.Id == "qwen4-max"), "Qwen 2026-12 presets missing");
Assert(byId["siliconflow"].Models.Any(m => m.Id == "deepseek-ai/DeepSeek-V4-Flash") && byId["siliconflow"].Models.Any(m => m.Id == "Qwen/Qwen3.6-35B-A3B"), "SiliconFlow 2026-12 presets missing");
Assert(byId["doubao"].Models.Any(m => m.Id == "doubao-seed-2.1-turbo") && byId["doubao"].UsesCustomEndpointHint, "Doubao 2026-12 presets missing");
Assert(byId["openai_compat"].Models.Any(m => m.Id == "gpt-6.2-sol") && byId["openai_compat"].Models.Any(m => m.Id == "gpt-6.3-astra"), "OpenAI 2026-12 presets missing");

Assert(StandaloneSaveAndAiService.DetectProvider("https://api.siliconflow.cn/v1", "deepseek-ai/DeepSeek-V4-Flash") == "siliconflow",
    "siliconflow.cn + deepseek-ai model MUST detect as siliconflow!");
Assert(StandaloneSaveAndAiService.DetectProvider("https://api.deepseek.com/v1", "deepseek-flash") == "deepseek", "deepseek detection failed");
Assert(StandaloneSaveAndAiService.DetectProvider("https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash") == "gemini", "gemini detection failed");
Assert(StandaloneSaveAndAiService.DetectProvider("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-flash") == "qwen", "qwen detection failed");
Assert(StandaloneSaveAndAiService.DetectProvider("https://ark.cn-beijing.volces.com/api/v3", "doubao-seed-2.1-turbo") == "doubao", "doubao detection failed");
Assert(StandaloneSaveAndAiService.DetectProvider("http://127.0.0.1:18765/v1", "gemini-4-neon") == "gemini", "local gateway + gemini model should detect gemini");
Assert(StandaloneSaveAndAiService.DetectProvider("http://127.0.0.1:18765/v1", "deepseek-flash") == "deepseek", "local gateway + deepseek-flash should detect deepseek");
Assert(StandaloneSaveAndAiService.DetectProvider("http://127.0.0.1:18765/v1", "qwen3.8-flash") == "qwen", "local gateway + qwen3.8-flash should detect qwen");
Assert(StandaloneSaveAndAiService.DetectProvider("https://my-custom-llm.example.com/v1", "gpt-6.2-sol") == "openai_compat", "unknown URL must detect openai_compat");

// 2) Switching from Gemini to DeepSeek MUST preserve apiKey, preserve ainpc_custom _examples, and clear reasoning_effort!
var switched = StandaloneSaveAndAiService.SwitchProviderPreset(sp, "deepseek", "deepseek-flash");
Assert(switched.ProviderId == "deepseek", "Expected switched provider deepseek");
Assert(!switched.SupportsReasoningEffort, "DeepSeek direct must not claim SupportsReasoningEffort");

var settingsJson = JsonNode.Parse(File.ReadAllText(Path.Combine(args[2], "settings.json")))!.AsObject();
var ainpcNode = settingsJson["ainpc"]!.AsObject();
Assert(ainpcNode["apiKey"]!.GetValue<string>() == mockKey, "SwitchProviderPreset damaged apiKey!");

var customJson = JsonNode.Parse(File.ReadAllText(Path.Combine(args[2], "ainpc_custom.json")))!.AsObject();
Assert(customJson["_examples"] != null, "ainpc_custom.json _examples was lost!");
bool hasReasoning = customJson["extra_body"] is JsonObject eb && eb.ContainsKey("reasoning_effort");
Assert(!hasReasoning, "Stale reasoning_effort survived in ainpc_custom.json after switching to non-Gemini provider!");

// 3) Live non-blocking TestAiConnectionAsync -> HTTP 200 OK
var okRes = StandaloneSaveAndAiService.TestAiConnectionAsync(
    sp,
    overrideUrl: mockUrl,
    overrideModel: "deepseek-flash",
    timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(okRes.Ok && okRes.HttpStatus == 200, "Expected 200 OK from mock AI server: " + okRes.Message);
Assert(!okRes.Message.Contains(mockKey), "Secret key leaked into 200 TestAiConnectionAsync message!");

Console.WriteLine("CS_AI_200_AND_MATRIX_OK");
"""
                proc_ok = _run_csharp_harness(
                    program_cs,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                        MOCK_TEST_API_KEY,
                    ],
                    project_name="V110AiOkHarness",
                )
                self.assertEqual(proc_ok.returncode, 0, f"STDOUT:{proc_ok.stdout}\nSTDERR:{proc_ok.stderr}")
                self.assertIn("CS_AI_200_AND_MATRIX_OK", proc_ok.stdout)
                self.assertGreaterEqual(len(_MockAiHandler.received_bodies), 1)
                self.assertNotIn(
                    "reasoning_effort",
                    _MockAiHandler.received_bodies[-1],
                    "Non-Gemini TestAiConnectionAsync must NOT send reasoning_effort",
                )

                # Now test 401 unauthorized response echoing back the raw API key -> MUST be masked!
                _MockAiHandler.status_mode = "unauthorized"
                program_401 = r"""using System;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_AI_401_ASSERT: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var res = StandaloneSaveAndAiService.TestAiConnectionAsync(sp, overrideUrl: args[4], overrideModel: "deepseek-flash", timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(!res.Ok && res.HttpStatus == 401, "Expected 401 failure: " + res.Message);
Assert(!res.Message.Contains(args[5]), "API KEY LEAKED IN 401 MESSAGE: " + res.Message);
Console.WriteLine("CS_AI_401_REDACTED_OK");
"""
                proc_401 = _run_csharp_harness(
                    program_401,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                        MOCK_TEST_API_KEY,
                    ],
                    project_name="V110Ai401Harness",
                )
                self.assertEqual(proc_401.returncode, 0, f"STDOUT:{proc_401.stdout}\nSTDERR:{proc_401.stderr}")
                self.assertIn("CS_AI_401_REDACTED_OK", proc_401.stdout)
        finally:
            httpd.shutdown()
            httpd.server_close()

    # ------------------------------------------------------------------
    # 4. ESC Pause Menu Native Hover Highlight IL2CPP Contract (#4)
    # ------------------------------------------------------------------
    def test_04_escape_menu_native_hover_il2cpp_contract(self) -> None:
        hooks_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Hooks" / "TitleAndEscapeEntryHooks.cs").read_text(
            encoding="utf-8"
        )
        self.assertIn("private static Il2CppSystem.Action<bool>? _escapeHoverDelegate;", hooks_cs)
        self.assertIn("DelegateSupport.ConvertDelegate<Il2CppSystem.Action<bool>>", hooks_cs)
        self.assertIn('"OnMouseHover"', hooks_cs)
        self.assertIn('"_menuButtonSelectImages"', hooks_cs)
        self.assertNotIn("Array.Resize", hooks_cs)
        self.assertNotIn('TrySetMemberValue(escapeMenuPanel, "_menuButtonSelectImages"', hooks_cs)
        # v1.1.1 #213 anti-regression guard: NEVER deactivate/mutate native EscapeMenuPanel select images!
        self.assertNotIn("DeactivateNativeEscapeSelectImages", hooks_cs)
        self.assertNotIn("nativeImg.gameObject.SetActive(false)", hooks_cs)
        self.assertNotIn("nativeImg.enabled = false", hooks_cs)
        self.assertNotIn(b"DeactivateNativeEscapeSelectImages", INGAME_DLL.read_bytes())
        # Verify ResetEscapeHoverVisual() is called at all 4 required lifecycle sites (plus declaration/hover)
        call_count = hooks_cs.count("ResetEscapeHoverVisual()")
        self.assertGreaterEqual(call_count, 5, f"Expected >=4 ResetEscapeHoverVisual() call sites + def, found {call_count}")

    # ------------------------------------------------------------------
    # 5. Cross-Language `source_fingerprint` Parity & Preloader Boot-Time Mod Hot-Sync (#5)
    # ------------------------------------------------------------------
    def test_05_cross_lang_source_fingerprint_and_preloader_hot_sync_e2e(self) -> None:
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
            state["enabled_mods"]["3817030666"] = True  # bepinex_mirror
            state["enabled_mods"]["3821078180"] = True  # bepinex_zip
            state["enabled_mods"]["3837637669"] = True  # bepinex_payload
            state["enabled_mods"]["3800000001"] = True  # native_ugc A
            state["enabled_mods"]["3800000002"] = True  # native_ugc B
            state["ugc_winners"] = {"spaces/10005/npc_100000": "3800000001"}
            save_state(paths, state)

            rules = load_rules(paths=paths)
            py_mods = scan_all_mods(paths, state=state, rules=rules)
            dep = deploy_mods(paths, py_mods, state, install_bepinex_if_missing=True)
            self.assertTrue(dep.success, dep.to_dict())
            write_bridge_config(paths)

            # Compute Python fingerprints for all 4 archetypes
            py_fps = {
                m.id: compute_mod_source_fingerprint(m)
                for m in py_mods
                if m.id in {"3817030666", "3821078180", "3837637669", "3800000001"}
            }
            self.assertEqual(len(py_fps), 4)
            for mid, fp in py_fps.items():
                self.assertTrue(fp, f"Empty Python fingerprint for {mid}")

            # 5a. Simulate v1.0.0 legacy deploy_manifest.json (strip all source_fingerprint fields)
            manifest = load_manifest(paths)
            for rec in manifest.get("deployed_mods", {}).values():
                if isinstance(rec, dict):
                    rec.pop("source_fingerprint", None)
            manifest.pop("ugc_source_fingerprints", None)
            save_manifest(paths, manifest)

            # Also ensure NO pending_ops.json exists!
            (ws.manager_data_dir / "pending_ops.json").unlink(missing_ok=True)
            (ws.game_dir / "BepInEx" / "config" / "FanChenModManager.pending_ops.json").unlink(missing_ok=True)

            # Seed user-edited YanLing.cfg that MUST survive Preloader hot-sync
            yanling_cfg = ws.game_dir / "BepInEx" / "config" / "YanLing.cfg"
            yanling_cfg.write_text("[General]\nUserEdit = KEEP_ME_ON_HOTSYNC\n", encoding="utf-8")

            # Disable 3821078180 DLL on disk (.dll.disabled) -> MUST NOT be resurrected when source updates!
            bw_dll = ws.game_dir / "BepInEx" / "plugins" / "BuWenFanChen" / "BuWenFanChen.dll"
            bw_disabled = bw_dll.with_name("BuWenFanChen.dll.disabled")
            bw_dll.rename(bw_disabled)

            # Seed an unsubscribed/missing mod record in manifest -> MUST NOT crash or delete files!
            ghost_dll = ws.game_dir / "BepInEx" / "plugins" / "GhostMod" / "GhostMod.dll"
            ghost_dll.parent.mkdir(parents=True, exist_ok=True)
            ghost_dll.write_bytes(b"MZ-GHOST-SURVIVE")
            manifest = load_manifest(paths)
            manifest["deployed_mods"]["9999999999"] = {
                "name": "GhostUnsubscribed",
                "mod_type": "bepinex_mirror",
                "source_fingerprint": "old_fp",
                "files": ["BepInEx/plugins/GhostMod/GhostMod.dll"],
            }
            save_manifest(paths, manifest)

            program_cs = r"""using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FanChenModManager.Patcher;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_HOTSYNC_ASSERT: " + msg); }

string gameDir = args[0];
string workshopDir = args[1];
string appDataDir = args[2];
string dataDir = args[3];
var pyFps = JsonSerializer.Deserialize<Dictionary<string, string>>(args[4])!;

var sp = StandalonePaths.FromGameRoot(gameDir, appDataDir, workshopDir, null, dataDir);
var csMods = StandaloneModScanner.ScanAllMods(sp);

// 1) Byte-for-byte Python == C# source_fingerprint parity across all 4 mod types!
foreach (var kv in pyFps)
{
    var mod = csMods.First(m => m.Id == kv.Key);
    string? csFp = StandaloneFullDeployer.ComputeModSourceFingerprint(mod);
    Assert(csFp == kv.Value, $"Fingerprint mismatch for {kv.Key}: Py={kv.Value} vs Cs={csFp}");
}

// 2) First Preloader boot on v1.0.0 legacy manifest (no source_fingerprint): lazy backfill WITHOUT recopying DLLs!
string ylDeployedDll = Path.Combine(gameDir, "BepInEx", "plugins", "YanLing", "YanLing.dll");
byte[] markerBeforeBackfill = System.Text.Encoding.UTF8.GetBytes("MZ-LOCAL-MARKER-BEFORE-BACKFILL");
File.WriteAllBytes(ylDeployedDll, markerBeforeBackfill);

var boot1 = PendingOpsApplier.ApplyIfPending(gameDir);
Assert(boot1.Ok, "Preloader boot1 failed");
Assert(File.ReadAllBytes(ylDeployedDll).SequenceEqual(markerBeforeBackfill),
    "v1.0.0 lazy backfill must NOT overwrite already-deployed DLL on first run!");

var mf1 = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "deploy_manifest.json")))!.AsObject();
Assert(mf1["deployed_mods"]!["3837637669"]!["source_fingerprint"] != null, "Expected backfilled source_fingerprint for 3837637669");

// 3) Now simulate Workshop updates:
//    a) 3837637669 (Payload) updates YanLing.dll -> MUST hot-sync & keep user YanLing.cfg!
byte[] updatedYlBytes = System.Text.Encoding.UTF8.GetBytes("MZ-YANLING-V2-UPDATED-BY-WORKSHOP-PAYLOAD-BYTES");
File.WriteAllBytes(Path.Combine(workshopDir, "3837637669", "Payload", "YanLing", "YanLing.dll"), updatedYlBytes);

//    b) 3821078180 (disabled .dll.disabled) updates zip -> MUST NOT resurrect BuWenFanChen.dll!
string bwZipPath = Directory.GetFiles(Path.Combine(workshopDir, "3821078180"), "*.zip").First();
File.SetLastWriteTimeUtc(bwZipPath, DateTime.UtcNow.AddSeconds(30));

//    c) Winning native_ugc 3800000001 updates npc_100000 cover.png -> v1.3.0 updates ugc_source_fingerprints & keeps _fanchen_override absent!
byte[] updatedPortrait = System.Text.Encoding.UTF8.GetBytes("PNG-UPDATED-SUQINGZHAN-PORTRAIT-V2");
File.WriteAllBytes(Path.Combine(workshopDir, "3800000001", "spaces", "10005", "npc_100000", "cover.png"), updatedPortrait);

// Trigger second Preloader boot (still NO pending_ops.json!)
var boot2 = PendingOpsApplier.ApplyIfPending(gameDir);
Assert(boot2.Ok, "Preloader boot2 failed");
Assert(File.ReadAllBytes(ylDeployedDll).SequenceEqual(updatedYlBytes), "Preloader failed to hot-sync updated YanLing.dll!");
Assert(File.ReadAllText(Path.Combine(gameDir, "BepInEx", "config", "YanLing.cfg")).Contains("KEEP_ME_ON_HOTSYNC"),
    "Preloader hot-sync overwrote user YanLing.cfg!");
Assert(!File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "BuWenFanChen", "BuWenFanChen.dll")),
    "Preloader resurrected disabled BuWenFanChen.dll!");
Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "BuWenFanChen", "BuWenFanChen.dll.disabled")),
    "BuWenFanChen.dll.disabled disappeared!");
Assert(File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "GhostMod", "GhostMod.dll")),
    "Missing Workshop mod record deleted GhostMod.dll!");

Assert(!Directory.Exists(Path.Combine(appDataDir, "Mods", "_fanchen_override")),
    "v1.3.0 Preloader must NOT create legacy _fanchen_override directory!");
var mf2 = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "deploy_manifest.json")))!.AsObject();
Assert(mf2["native_registry_prefs"] != null, "Expected native_registry_prefs synced in deploy_manifest.json");

Console.WriteLine("CS_FINGERPRINT_AND_HOTSYNC_ALL_OK");
"""
            proc = _run_csharp_harness(
                program_cs,
                [
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    json.dumps(py_fps),
                ],
                project_name="V110HotSyncHarness",
            )
            self.assertEqual(proc.returncode, 0, f"STDOUT:{proc.stdout}\nSTDERR:{proc.stderr}")
            self.assertIn("CS_FINGERPRINT_AND_HOTSYNC_ALL_OK", proc.stdout)

    # ------------------------------------------------------------------
    # 6. `bepinex_direct` Clutter Filtering & `bepinex_mirror` Script Preservation (#6)
    # ------------------------------------------------------------------
    def test_06_bepinex_direct_clean_deploy_and_mirror_script_preservation(self) -> None:
        with SyntheticWorkspace() as ws:
            # Seed a loose bepinex_direct mod with clutter at root + real data assets/
            direct_dir = ws.workshop_dir / "3888888888"
            (direct_dir / "assets").mkdir(parents=True, exist_ok=True)
            (direct_dir / "source").mkdir(parents=True, exist_ok=True)
            (direct_dir / "MyLooseMod.dll").write_bytes(b"MZ-LOOSE-DIRECT-MOD")
            (direct_dir / "assets" / "icon.png").write_bytes(VALID_1X1_PNG)
            (direct_dir / "Install.bat").write_bytes(b"@echo off\r\n")
            (direct_dir / "Uninstall.bat").write_bytes(b"@echo off\r\n")
            (direct_dir / "README.md").write_text("readme", encoding="utf-8")
            (direct_dir / "LICENSE").write_text("MIT", encoding="utf-8")
            (direct_dir / "source" / "Main.cs").write_text("// src", encoding="utf-8")

            # Seed an internal plugin .ps1 script inside bepinex_mirror 3817030666
            mirror_ps1 = ws.workshop_dir / "3817030666" / "A1" / "BepInEx" / "plugins" / "A1IndexTTSMod" / "scripts" / "tts_helper.ps1"
            mirror_ps1.parent.mkdir(parents=True, exist_ok=True)
            mirror_ps1.write_text('Write-Host "REQUIRED_PLUGIN_SCRIPT"', encoding="utf-8")

            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            state = load_state(paths)
            state["enabled_mods"]["3888888888"] = True
            state["enabled_mods"]["3817030666"] = True
            save_state(paths, state)

            # 6a. Python deploy_mods verification
            dep = deploy_mods(paths, scan_all_mods(paths, state=state, rules=load_rules(paths=paths)), state, install_bepinex_if_missing=True)
            self.assertTrue(dep.success, dep.to_dict())

            plugins_root = ws.game_dir / "BepInEx" / "plugins"
            self.assertTrue((plugins_root / "MyLooseMod" / "MyLooseMod.dll").is_file())
            self.assertTrue((plugins_root / "MyLooseMod" / "assets" / "icon.png").is_file())
            self.assertTrue((plugins_root / "A1IndexTTSMod" / "scripts" / "tts_helper.ps1").is_file())
            for clutter in ("Install.bat", "Uninstall.bat", "README.md", "LICENSE", "source"):
                self.assertFalse((plugins_root / "MyLooseMod" / clutter).exists(), f"Python deployed clutter {clutter} into plugin dir")
                self.assertFalse((plugins_root / clutter).exists(), f"Python deployed clutter {clutter} into plugins root")
                self.assertFalse((ws.game_dir / clutter).exists(), f"Python deployed clutter {clutter} into game root")

        # 6b. Pure C# StandaloneFullDeployer verification (separate clean temp workspace)
        with SyntheticWorkspace() as ws_cs:
            direct_dir = ws_cs.workshop_dir / "3888888888"
            (direct_dir / "assets").mkdir(parents=True, exist_ok=True)
            (direct_dir / "source").mkdir(parents=True, exist_ok=True)
            (direct_dir / "MyLooseMod.dll").write_bytes(b"MZ-LOOSE-DIRECT-MOD")
            (direct_dir / "assets" / "icon.png").write_bytes(VALID_1X1_PNG)
            (direct_dir / "Install.bat").write_bytes(b"@echo off\r\n")
            (direct_dir / "README.md").write_text("readme", encoding="utf-8")
            (direct_dir / "LICENSE").write_text("MIT", encoding="utf-8")
            (direct_dir / "source" / "Main.cs").write_text("// src", encoding="utf-8")

            mirror_ps1 = ws_cs.workshop_dir / "3817030666" / "A1" / "BepInEx" / "plugins" / "A1IndexTTSMod" / "scripts" / "tts_helper.ps1"
            mirror_ps1.parent.mkdir(parents=True, exist_ok=True)
            mirror_ps1.write_text('Write-Host "REQUIRED_PLUGIN_SCRIPT"', encoding="utf-8")

            paths_cs = AppPaths(
                steam_root=ws_cs.steam_root,
                game_dir=ws_cs.game_dir,
                workshop_dir=ws_cs.workshop_dir,
                appdata_dir=ws_cs.appdata_dir,
                manager_data_dir=ws_cs.manager_data_dir,
            )
            st_cs = load_state(paths_cs)
            st_cs["enabled_mods"]["3888888888"] = True
            st_cs["enabled_mods"]["3817030666"] = True
            save_state(paths_cs, st_cs)

            program_cs = r"""using System;
using System.IO;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_DIRECT_ASSERT: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var dep = StandaloneFullDeployer.DeployMods(sp);
Assert(dep.Success, "C# DeployMods failed: " + dep.Message);
string pr = Path.Combine(args[0], "BepInEx", "plugins");
Assert(File.Exists(Path.Combine(pr, "MyLooseMod", "MyLooseMod.dll")), "Missing MyLooseMod.dll");
Assert(File.Exists(Path.Combine(pr, "MyLooseMod", "assets", "icon.png")), "Missing MyLooseMod/assets/icon.png");
Assert(File.Exists(Path.Combine(pr, "A1IndexTTSMod", "scripts", "tts_helper.ps1")), "bepinex_mirror scripts/tts_helper.ps1 was wrongly stripped!");
foreach (string c in new[] { "Install.bat", "README.md", "LICENSE", "source" })
{
    Assert(!File.Exists(Path.Combine(pr, "MyLooseMod", c)) && !Directory.Exists(Path.Combine(pr, "MyLooseMod", c)), "Clutter leaked: " + c);
    Assert(!File.Exists(Path.Combine(args[0], c)) && !Directory.Exists(Path.Combine(args[0], c)), "Clutter leaked to game root: " + c);
}
Console.WriteLine("CS_DIRECT_AND_MIRROR_CLEAN_OK");
"""
            proc_cs = _run_csharp_harness(
                program_cs,
                [str(ws_cs.game_dir), str(ws_cs.workshop_dir), str(ws_cs.appdata_dir), str(ws_cs.manager_data_dir)],
                project_name="V110DirectHarness",
            )
            self.assertEqual(proc_cs.returncode, 0, f"STDOUT:{proc_cs.stdout}\nSTDERR:{proc_cs.stderr}")
            self.assertIn("CS_DIRECT_AND_MIRROR_CLEAN_OK", proc_cs.stdout)

    # ------------------------------------------------------------------
    # 7. Profile CRUD + Built-in Protection (Python & C#) + Extended Unicode Sanitizer (#7)
    # ------------------------------------------------------------------
    def test_07_profile_crud_builtin_protection_and_extended_unicode_sanitizer(self) -> None:
        with SyntheticWorkspace() as ws:
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            # 7a. Python profile CRUD + built-in `纯净原版` double rejection
            p1 = save_profile(paths, "自建方案A", ["3817030666"], "测试方案")
            self.assertEqual(p1.name, "自建方案A")
            p2 = save_profile(paths, "自建方案A", ["3817030666", "3821078180"], "覆盖更新")
            self.assertEqual(p2.enabled_ids, ["3817030666", "3821078180"])
            with self.assertRaises(ValueError):
                save_profile(paths, "纯净原版", ["3817030666"])
            del_builtin = delete_profile(paths, "纯净原版")
            self.assertFalse(del_builtin["ok"])
            del_custom = delete_profile(paths, "自建方案A")
            self.assertTrue(del_custom["ok"])

            # 7b. C# profile CRUD + built-in rejection + SanitizeExternalUgcText extended verification
            program_cs = r"""using System;
using System.Linq;
using FanChenModManager.InGame.Models;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_PROF_SAN_ASSERT: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);

// Profile CRUD & builtin protection
Assert(StandaloneFullDeployer.TrySaveProfile(sp, "自建C方案", new[] { "3817030666" }, "desc1", out var s1, out _), "Create custom profile failed");
Assert(s1 != null && s1.Name == "自建C方案", "Unexpected saved profile");
Assert(StandaloneFullDeployer.TrySaveProfile(sp, "自建C方案", new[] { "3817030666", "3821078180" }, "desc2", out var s2, out _), "Overwrite custom profile failed");
Assert(s2 != null && s2.EnabledIds.Count == 2, "Overwrite count mismatch");
Assert(!StandaloneFullDeployer.TrySaveProfile(sp, "纯净原版", new[] { "3817030666" }, "hack", out _, out _), "Builtin 纯净原版 MUST NOT be overwritable!");
Assert(!StandaloneFullDeployer.DeleteProfile(sp, "纯净原版", out _), "Builtin 纯净原版 MUST NOT be deletable!");
Assert(StandaloneFullDeployer.DeleteProfile(sp, "自建C方案", out _), "Delete custom profile failed");

// Extended SanitizeExternalUgcText: strip box-drawing/blocks/rare symbols/replacement/emoji, convert enclosed/TM/Roman, preserve CJK & Chinese punctuation!
string sample = "┌──┤ ① 凡尘「模组」『测试』【v1.1.0】 ──┐ █▓░ ※〄〒〓 ◆▲★● \uFFFD 🔥 ™©®℃ Ⅱ章—…‘’“”·×÷、。《》〔〕，。！？：；（）～";
string clean = WorkshopFormatting.SanitizeExternalUgcText(sample);

foreach (char forbidden in new[] { '┌', '─', '┤', '┐', '█', '▓', '░', '※', '〄', '〒', '〓', '◆', '▲', '★', '●', '\uFFFD' })
{
    Assert(!clean.Contains(forbidden), $"Forbidden symbol U+{(int)forbidden:X4} survived SanitizeExternalUgcText: {clean}");
}
Assert(!clean.Any(char.IsSurrogate), "Surrogate emoji survived: " + clean);
Assert(clean.Contains("1."), "Enclosed ① not converted to 1.: " + clean);
Assert(clean.Contains("TM") && (clean.Contains("(c)") || clean.Contains("(C)")) && clean.Contains("(R)") && clean.Contains("II"), "ASCII symbol normalization failed: " + clean);

foreach (string keep in new[] { "凡尘", "「模组」", "『测试』", "【v1.1.0】", "—", "…", "‘", "’", "“", "”", "·", "×", "÷", "、", "。", "《", "》", "〔", "〕", "，", "！", "？", "：", "；", "（", "）", "～" })
{
    Assert(clean.Contains(keep), $"Valid Chinese text/punctuation '{keep}' was wrongly stripped: {clean}");
}
Console.WriteLine("CS_PROFILE_AND_SANITIZER_ALL_OK");
"""
            proc_cs = _run_csharp_harness(
                program_cs,
                [str(ws.game_dir), str(ws.workshop_dir), str(ws.appdata_dir), str(ws.manager_data_dir)],
                reference_dll=INGAME_DLL,
                project_name="V110ProfSanHarness",
            )
            self.assertEqual(proc_cs.returncode, 0, f"STDOUT:{proc_cs.stdout}\nSTDERR:{proc_cs.stderr}")
            self.assertIn("CS_PROFILE_AND_SANITIZER_ALL_OK", proc_cs.stdout)

    # ------------------------------------------------------------------
    # 8. `local_mods/` Top-Level `.zip` Auto-Extraction (UTF-8, GBK, Zip-Slip, Corrupt) (#8)
    # ------------------------------------------------------------------
    def test_08_local_mods_auto_extract_utf8_gbk_zipslip_and_corrupt_guard(self) -> None:
        def _seed_local_mod_zips(local_mods_dir: Path) -> None:
            local_mods_dir.mkdir(parents=True, exist_ok=True)
            # 1) UTF-8 Chinese single-wrapper zip (native_ugc)
            with zipfile.ZipFile(local_mods_dir / "青莲美化包_UTF8.zip", "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("青莲外层目录/mod.json", json.dumps({"name": "青莲外观UTF8"}, ensure_ascii=False))
                zf.writestr("青莲外层目录/spaces/10005/npc_100001/cover.png", VALID_1X1_PNG)
            # 2) GBK Chinese single-wrapper zip (bepinex_direct)
            _create_gbk_zip(
                local_mods_dir / "灵剑扩展_GBK.zip",
                {
                    "灵剑外层/LingJianMod.dll": b"MZ-GBK-MOD-DLL",
                    "灵剑外层/说明.txt": "GBK 中文测试".encode("utf-8"),
                },
            )
            # 3) Zip-Slip malicious archive
            with zipfile.ZipFile(local_mods_dir / "evil_zipslip.zip", "w") as zf:
                zf.writestr("../escaped_evil.txt", b"SHOULD_NEVER_EXIST")
                zf.writestr("../../escaped_outer.dll", b"SHOULD_NEVER_EXIST")
            # 4) Corrupt non-zip file
            (local_mods_dir / "broken_archive.zip").write_bytes(b"CORRUPT_NOT_A_ZIP_HEADER_12345")

        # 8a. Python scanner auto-extract verification
        with SyntheticWorkspace() as ws:
            local_mods = ws.manager_data_dir / "local_mods"
            _seed_local_mod_zips(local_mods)
            paths = AppPaths(
                steam_root=ws.steam_root,
                game_dir=ws.game_dir,
                workshop_dir=ws.workshop_dir,
                appdata_dir=ws.appdata_dir,
                manager_data_dir=ws.manager_data_dir,
            )
            mods1 = scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths))
            local_discovered = [m for m in mods1 if m.id.startswith("local:")]
            local_names = {m.name for m in local_discovered}
            self.assertIn("青莲外观UTF8", local_names, f"UTF-8 local zip not auto-extracted: {local_names}")
            self.assertTrue(any("LingJianMod.dll" in " ".join(m.dll_files) for m in local_discovered), "GBK local zip not auto-extracted")
            self.assertFalse(any("_imported_archives" in m.id or "_extracting_" in m.id for m in mods1))

            # Original valid zips moved into _imported_archives/, zero Zip-Slip escapes
            imported_dir = local_mods / "_imported_archives"
            self.assertTrue((imported_dir / "青莲美化包_UTF8.zip").is_file())
            self.assertTrue((imported_dir / "灵剑扩展_GBK.zip").is_file())
            self.assertFalse((local_mods / "青莲美化包_UTF8.zip").exists())
            self.assertFalse((local_mods / "灵剑扩展_GBK.zip").exists())
            self.assertFalse((ws.manager_data_dir / "escaped_evil.txt").exists())
            self.assertFalse((ws.root / "escaped_outer.dll").exists())

            # Second scan does ZERO redundant re-extraction (marker file inside extracted dir stays untouched)
            ugc_dir = next(Path(m.source_path) for m in local_discovered if m.name == "青莲外观UTF8")
            marker = ugc_dir / ".rescan_sentinel"
            marker.write_text("keep", encoding="utf-8")
            mods2 = scan_all_mods(paths, state=load_state(paths), rules=load_rules(paths=paths))
            self.assertTrue(marker.is_file())
            self.assertEqual({m.id for m in mods1}, {m.id for m in mods2})

        # 8b. C# StandaloneModScanner.ScanAllMods auto-extract verification
        with SyntheticWorkspace() as ws_cs:
            local_mods_cs = ws_cs.manager_data_dir / "local_mods"
            _seed_local_mod_zips(local_mods_cs)
            program_cs = r"""using System;
using System.IO;
using System.Linq;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_LOCALZIP_ASSERT: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string localMods = Path.Combine(args[3], "local_mods");

var mods1 = StandaloneModScanner.ScanAllMods(sp);
var localModsList = mods1.Where(m => m.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase)).ToList();
Assert(localModsList.Any(m => m.Name == "青莲外观UTF8"), "C# failed to auto-extract UTF-8 zip");
Assert(localModsList.Any(m => m.DllFiles.Any(d => d.Contains("LingJianMod.dll", StringComparison.OrdinalIgnoreCase))), "C# failed to auto-extract GBK zip");
Assert(!mods1.Any(m => m.Id.Contains("_imported_archives", StringComparison.OrdinalIgnoreCase) || m.Id.Contains("_extracting_", StringComparison.OrdinalIgnoreCase)),
    "C# listed internal archive/extracting folder as a mod!");
Assert(File.Exists(Path.Combine(localMods, "_imported_archives", "青莲美化包_UTF8.zip")), "UTF-8 zip not moved to _imported_archives");
Assert(File.Exists(Path.Combine(localMods, "_imported_archives", "灵剑扩展_GBK.zip")), "GBK zip not moved to _imported_archives");
Assert(!File.Exists(Path.Combine(args[3], "escaped_evil.txt")), "Zip-Slip escaped to data dir!");

// Second scan: zero re-extraction (AutoExtractLocalModZips returns 0)
int reExtracted = StandaloneModScanner.AutoExtractLocalModZips(sp);
Assert(reExtracted == 0, "Expected 0 re-extracted zips on second scan, got: " + reExtracted);
Console.WriteLine("CS_LOCAL_MODS_AUTO_EXTRACT_ALL_OK");
"""
            proc_cs = _run_csharp_harness(
                program_cs,
                [str(ws_cs.game_dir), str(ws_cs.workshop_dir), str(ws_cs.appdata_dir), str(ws_cs.manager_data_dir)],
                project_name="V110LocalZipHarness",
            )
            self.assertEqual(proc_cs.returncode, 0, f"STDOUT:{proc_cs.stdout}\nSTDERR:{proc_cs.stderr}")
            self.assertIn("CS_LOCAL_MODS_AUTO_EXTRACT_ALL_OK", proc_cs.stdout)

    # ------------------------------------------------------------------
    # 9. v1.3.0 Release Metadata, `[code]`-Free Workshop BBCode, Changenote & CHANGELOG.md
    # ------------------------------------------------------------------
    def test_09_v110_workshop_bbcode_no_inline_code_and_version_changenote(self) -> None:
        root_self = PROJECT_ROOT / "fanchen_manager_self.json"
        self.assertTrue(root_self.is_file(), "Root fanchen_manager_self.json missing")
        self.assertEqual(json.loads(root_self.read_text(encoding="utf-8"))["version"], "1.4.2")

        ws_self = WORKSHOP_CONTENT_DIR / "fanchen_manager_self.json"
        self.assertTrue(ws_self.is_file())
        self.assertEqual(json.loads(ws_self.read_text(encoding="utf-8"))["version"], "1.4.2")

        self.assertTrue(FULL_RELEASE_ZIP.is_file(), f"Missing {FULL_RELEASE_ZIP}")
        self.assertTrue(PLUGIN_ONLY_ZIP.is_file(), f"Missing {PLUGIN_ONLY_ZIP}")
        with zipfile.ZipFile(FULL_RELEASE_ZIP, "r") as zf:
            self_bytes = zf.read("FanChenModManager/fanchen_manager_self.json")
            self.assertEqual(json.loads(self_bytes.decode("utf-8"))["version"], "1.4.2")

        bbcode = WORKSHOP_BBCODE_FILE.read_text(encoding="utf-8")
        self.assertNotIn("[code]", bbcode.lower(), "Steam Workshop BBCode must NOT contain inline [code] tags")
        self.assertNotIn("[/code]", bbcode.lower(), "Steam Workshop BBCode must NOT contain [/code] tags")
        self.assertNotIn('"', bbcode)
        self.assertIn("v1.4.2", bbcode)

        changenote = DIST_DIR / "workshop_changenote.txt"
        self.assertTrue(changenote.is_file(), "Missing dist/workshop_changenote.txt")
        cn_txt = changenote.read_text(encoding="utf-8")
        self.assertIn("v1.4.2", cn_txt)
        self.assertNotIn('"', cn_txt)
        self.assertNotIn("[code]", cn_txt.lower())

        changelog = (PROJECT_ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
        self.assertIn("## [1.4.2]", changelog)
        self.assertIn("## [1.4.1]", changelog)
        self.assertIn("## [1.4.0]", changelog)
        self.assertIn("## [1.3.0]", changelog)
        self.assertIn("## [1.2.1]", changelog)
        self.assertIn("## [1.2.0]", changelog)
        self.assertIn("## [1.1.1]", changelog)
        self.assertIn("## [1.1.0]", changelog)
        self.assertIn("拉取在线模型", changelog)

    # ------------------------------------------------------------------
    # 10. Evergreen `FetchAvailableModelsAsync` (200/404/401) & Zero Retired Model Names (#187/#196)
    # ------------------------------------------------------------------
    def test_10_fetch_available_models_async_and_zero_retired_model_names(self) -> None:
        # 10a. Full static audit: ZERO retired model names across ALL ingame/**/*.cs and web/* files
        retired_models = (
            "deepseek-chat",
            "deepseek-reasoner",
            "gpt-4o",
            "doubao-1-5",
            "qwen2.5",
        )
        violations: list[str] = []
        for cs_file in sorted(INGAME_SRC_DIR.rglob("*.cs")):
            rel_parts = {p.lower() for p in cs_file.relative_to(INGAME_SRC_DIR).parts}
            if rel_parts & {"bin", "obj", ".ref_cache"}:
                continue
            txt_low = cs_file.read_text(encoding="utf-8-sig").lower()
            for rm in retired_models:
                if rm in txt_low:
                    violations.append(f"Retired model `{rm}` found in {cs_file.relative_to(PROJECT_ROOT).as_posix()}")

        for web_file in (PROJECT_ROOT / "web" / "index.html", PROJECT_ROOT / "web" / "app.js", PROJECT_ROOT / "web" / "styles.css"):
            txt_low = web_file.read_text(encoding="utf-8-sig").lower()
            for rm in retired_models:
                if rm in txt_low:
                    violations.append(f"Retired model `{rm}` found in {web_file.relative_to(PROJECT_ROOT).as_posix()}")

        self.assertEqual(violations, [], "Retired AI model names found:\n  - " + "\n  - ".join(violations))

        # Verify In-Game UI integration markers for 拉取在线模型
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        self.assertIn("拉取在线模型", modal_cs)
        self.assertIn("_aiModelsFetchInFlight", modal_cs)
        self.assertIn("FetchAvailableAiModelsAsync", modal_cs)

        # 10b. Live C# x64 runtime test of NormalizeModelsListUrl & FetchAvailableModelsAsync (200, 404, 401)
        _MockAiHandler.models_mode = "ok"
        httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _MockAiHandler)
        mock_port = httpd.server_address[1]
        server_thread = threading.Thread(target=httpd.serve_forever, daemon=True)
        server_thread.start()

        try:
            with SyntheticWorkspace() as ws:
                (ws.appdata_dir / "settings.json").write_text(
                    json.dumps(
                        {
                            "ainpc": {
                                "mode": 1,
                                "url": f"http://127.0.0.1:{mock_port}/v1",
                                "apiKey": MOCK_TEST_API_KEY,
                                "model": "deepseek-flash",
                            }
                        },
                        ensure_ascii=False,
                        indent=2,
                    ),
                    encoding="utf-8",
                )

                # Mode 200: filter non-chat, deduplicate, sort newest-first, cap at 12
                program_200 = r"""using System;
using System.Linq;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_MODELS_200: " + msg); }

// URL normalization variants
Assert(StandaloneSaveAndAiService.NormalizeModelsListUrl("https://api.deepseek.com/v1") == "https://api.deepseek.com/v1/models", "norm /v1 failed");
Assert(StandaloneSaveAndAiService.NormalizeModelsListUrl("https://api.deepseek.com/v1/chat/completions") == "https://api.deepseek.com/v1/models", "norm /chat/completions failed");
Assert(StandaloneSaveAndAiService.NormalizeModelsListUrl("https://api.deepseek.com/v1/models") == "https://api.deepseek.com/v1/models", "norm /models failed");
Assert(StandaloneSaveAndAiService.NormalizeModelsListUrl("https://api.deepseek.com") == "https://api.deepseek.com/models", "norm bare host failed");
Assert(StandaloneSaveAndAiService.NormalizeModelsListUrl("https://ark.cn-beijing.volces.com/api/v3/") == "https://ark.cn-beijing.volces.com/api/v3/models", "norm volces /api/v3 failed");

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var res = StandaloneSaveAndAiService.FetchAvailableModelsAsync(sp, overrideUrl: args[4], timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(res.Ok && res.HttpStatus == 200, "Expected 200 OK: " + res.Message);
Assert(res.Models.Count == 24, "Expected exactly 24 capped chat models (v1.2.1), got " + res.Models.Count);
Assert(res.Message.Contains("24 / 共"), "Expected '24 / 共 {total}' hint in message: " + res.Message);
Assert(res.Models.Distinct(StringComparer.OrdinalIgnoreCase).Count() == res.Models.Count, "Duplicate models survived!");
Assert(res.Models[0] == "deepseek-flash" && res.Models[1] == "deepseek-v4-pro",
    "Expected newest-first sorting (deepseek-flash, deepseek-v4-pro), got: " + string.Join(", ", res.Models));

string[] forbiddenSubstrings = { "embedding", "whisper", "tts", "dall-e", "moderation", "rerank", "bge-", "imagen", "veo", "aqa", "audio", "transcribe", "wan2", "cosyvoice" };
foreach (string m in res.Models)
{
    foreach (string bad in forbiddenSubstrings)
    {
        Assert(!m.Contains(bad, StringComparison.OrdinalIgnoreCase), $"Non-chat model '{m}' leaked through filter!");
    }
}
Assert(!res.Models.Contains("chat-model-28"), "Oldest models beyond top-24 should be trimmed!");
Console.WriteLine("CS_FETCH_MODELS_200_OK");
"""
                proc_200 = _run_csharp_harness(
                    program_200,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                    ],
                    project_name="V110Models200Harness",
                )
                self.assertEqual(proc_200.returncode, 0, f"STDOUT:{proc_200.stdout}\nSTDERR:{proc_200.stderr}")
                self.assertIn("CS_FETCH_MODELS_200_OK", proc_200.stdout)

                # Mode google_no_created (#277/#278): smart version descending sort + 23 non-chat filters + C# Gemini minimal->low 400 retry!
                _MockAiHandler.models_mode = "google_no_created"
                _MockAiHandler.status_mode = "minimal_unsupported"
                program_google = r"""using System;
using System.Linq;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_V121_GEMINI_AND_GOOGLE_MODELS: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);

// 1) NormalizeGeminiReasoningEffort v1.2.1 matrix
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-3.8-flash", "minimal") == "low", "gemini-3.8-flash minimal->low failed");
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-3.1-pro-preview", "minimal") == "low", "gemini-3.1-pro-preview minimal->low failed");
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-2.5-pro", "none") == "low", "gemini-2.5-pro none->low failed");
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-4-neon", "minimal") == "low", "gemini-4-neon minimal->low failed");
Assert(StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort("gemini-helium", "minimal") == "minimal", "gemini-helium should keep minimal");

// 2) Google /models without `created` timestamps: non-chat filtered + smart version descending order!
var gRes = StandaloneSaveAndAiService.FetchAvailableModelsAsync(sp, overrideUrl: args[4], timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(gRes.Ok && gRes.Models.Count == 7, $"Expected 7 pure chat models from Google payload, got {gRes.Models.Count}: {string.Join(", ", gRes.Models)}");
string[] expectedOrder = { "gemini-4-neon", "gemini-helium", "gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-3.1-pro-preview", "gemini-2.5-flash", "gemma-3-27b-it" };
Assert(gRes.Models.SequenceEqual(expectedOrder),
    $"Google version-descending sort mismatch!\nExpected: {string.Join(", ", expectedOrder)}\nActual:   {string.Join(", ", gRes.Models)}");

// 3) TestAiConnectionAsync auto-retry HTTP 400 "Thinking level MINIMAL is not supported" -> low 200 OK!
var retryRes = StandaloneSaveAndAiService.TestAiConnectionAsync(
    sp,
    overrideUrl: args[4],
    overrideModel: "gemini-helium",
    overrideReasoningEffort: "minimal",
    timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(retryRes.Ok && retryRes.HttpStatus == 200, "Expected auto-retry low to succeed with 200: " + retryRes.Message);
Assert(retryRes.Message.Contains("已自动适配 low 思考档位"), "Expected low-fallback hint in message: " + retryRes.Message);

Console.WriteLine("CS_V121_GEMINI_FALLBACK_AND_GOOGLE_MODELS_OK");
"""
                proc_g = _run_csharp_harness(
                    program_google,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                    ],
                    project_name="V121GeminiModelsHarness",
                )
                self.assertEqual(proc_g.returncode, 0, f"STDOUT:{proc_g.stdout}\nSTDERR:{proc_g.stderr}")
                self.assertIn("CS_V121_GEMINI_FALLBACK_AND_GOOGLE_MODELS_OK", proc_g.stdout)
                _MockAiHandler.status_mode = "ok"

                # Mode 404: clear Chinese manual-entry guidance
                _MockAiHandler.models_mode = "not_found"
                program_404 = r"""using System;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_MODELS_404: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var res = StandaloneSaveAndAiService.FetchAvailableModelsAsync(sp, overrideUrl: args[4], timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(!res.Ok && res.HttpStatus == 404, "Expected 404 failure: " + res.Message);
Assert(res.Message.Contains("不支持") && res.Message.Contains("手填"), "Expected friendly 404 Chinese guidance: " + res.Message);
Console.WriteLine("CS_FETCH_MODELS_404_OK");
"""
                proc_404 = _run_csharp_harness(
                    program_404,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                    ],
                    project_name="V110Models404Harness",
                )
                self.assertEqual(proc_404.returncode, 0, f"STDOUT:{proc_404.stdout}\nSTDERR:{proc_404.stderr}")
                self.assertIn("CS_FETCH_MODELS_404_OK", proc_404.stdout)

                # Mode 401: API key strictly redacted from error message
                _MockAiHandler.models_mode = "unauthorized"
                program_401 = r"""using System;
using FanChenModManager.Shared;
static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_MODELS_401: " + msg); }
var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
var res = StandaloneSaveAndAiService.FetchAvailableModelsAsync(sp, overrideUrl: args[4], timeoutSeconds: 8).GetAwaiter().GetResult();
Assert(!res.Ok && res.HttpStatus == 401, "Expected 401 failure: " + res.Message);
Assert(!res.Message.Contains(args[5]), "API KEY LEAKED IN 401 MODELS MESSAGE: " + res.Message);
Console.WriteLine("CS_FETCH_MODELS_401_OK");
"""
                proc_401 = _run_csharp_harness(
                    program_401,
                    [
                        str(ws.game_dir),
                        str(ws.workshop_dir),
                        str(ws.appdata_dir),
                        str(ws.manager_data_dir),
                        f"http://127.0.0.1:{mock_port}/v1",
                        MOCK_TEST_API_KEY,
                    ],
                    project_name="V110Models401Harness",
                )
                self.assertEqual(proc_401.returncode, 0, f"STDOUT:{proc_401.stdout}\nSTDERR:{proc_401.stderr}")
                self.assertIn("CS_FETCH_MODELS_401_OK", proc_401.stdout)
        finally:
            httpd.shutdown()
            httpd.server_close()

    # ------------------------------------------------------------------
    # 11. Per-Provider Local API Key Vault, 7-Section Sidebar Split & Blacklist (#202/#204/#207/#208)
    # ------------------------------------------------------------------
    def test_11_per_provider_api_key_vault_7_tab_split_and_blacklist(self) -> None:
        # 11a. Static UI & release blacklist contract assertions
        modal_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "UI" / "ModManagerModalHost.cs").read_text(encoding="utf-8")
        store_cs = (INGAME_SRC_DIR / "FanChenModManager.InGame" / "Services" / "InGameStateStore.cs").read_text(encoding="utf-8")
        for label in ("已装模组", "创意工坊", "外观裁决", "参数配置", "冲突与诊断", "AI 对话", "存档与自救"):
            self.assertIn(label, modal_cs, f"ModManagerModalHost.cs missing 7-section sidebar label: {label}")
        for ui_tok in (
            "BuildSectionAiChat",
            "BuildSectionSaveVaultAndRescue",
            "ContentType.Password",
            "SaveProviderApiKey",
            "ApiKeyConfigRow",
            "112f",
            "Mathf.Clamp(index, 0, 6)",
        ):
            self.assertIn(ui_tok, modal_cs, f"ModManagerModalHost.cs missing #203/#204 token: {ui_tok}")
        self.assertIn("SaveProviderApiKey(", store_cs)

        build_rel_py = (PROJECT_ROOT / "tools" / "build_release.py").read_text(encoding="utf-8")
        self.assertIn("ai_provider_keys.json", build_rel_py, "build_release.py must blacklist ai_provider_keys.json")

        for zpath in (FULL_RELEASE_ZIP, PLUGIN_ONLY_ZIP):
            with zipfile.ZipFile(zpath, "r") as zf:
                bad = [i.filename for i in zf.infolist() if "ai_provider_keys.json" in i.filename.lower()]
                self.assertEqual(bad, [], f"ai_provider_keys.json leaked into {zpath.name}: {bad}")
        ws_bad = [p for p in WORKSHOP_CONTENT_DIR.rglob("*") if "ai_provider_keys.json" in p.name.lower()]
        self.assertEqual(ws_bad, [], f"ai_provider_keys.json leaked into dist/workshop_content: {ws_bad}")

        # 11b. Live C# x64 runtime test of SaveProviderApiKey, IsMaskedOrInvalidApiKey, & SwitchProviderPreset vault
        mock_gemini_key = MOCK_TEST_API_KEY
        mock_qwen_key = "FANCHEN_MOCK_QWEN_PROVIDER_KEY_999999"

        with SyntheticWorkspace() as ws:
            settings_path = ws.appdata_dir / "settings.json"
            # Write with UTF-8 BOM + extra unrelated field to verify BOM & unrelated field preservation
            init_settings = json.dumps(
                {
                    "graphics": {"fullscreen": True},
                    "ainpc": {
                        "mode": 1,
                        "url": "https://generativelanguage.googleapis.com/v1beta/openai",
                        "apiKey": mock_gemini_key,
                        "model": "gemini-4-neon",
                        "timeout": 30,
                    },
                },
                ensure_ascii=False,
                indent=2,
            )
            settings_path.write_bytes(b"\xef\xbb\xbf" + init_settings.encode("utf-8"))

            program_cs = r"""using System;
using System.IO;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

static void Assert(bool cond, string msg) { if (!cond) throw new Exception("CS_KEYVAULT_ASSERT: " + msg); }

var sp = StandalonePaths.FromGameRoot(args[0], args[2], args[1], null, args[3]);
string geminiKey = args[4];
string qwenKey = args[5];
string settingsPath = Path.Combine(args[2], "settings.json");
string vaultPath = StandaloneSaveAndAiService.GetProviderKeysFilePath(sp);

// 1) Initial read from empty vault -> HasDedicatedKeyForProvider = true
var s0 = StandaloneSaveAndAiService.ReadAiSettings(sp);
Assert(s0.ProviderId == "gemini", "Expected initial provider gemini, got " + s0.ProviderId);
Assert(s0.HasDedicatedKeyForProvider, "Initial configured Gemini key should report HasDedicatedKeyForProvider=true");

// 2) Switch gemini -> deepseek: auto-archives gemini key, does NOT clear settings.json, reports HasDedicatedKeyForProvider=false
var s1 = StandaloneSaveAndAiService.SwitchProviderPreset(sp, "deepseek", "deepseek-flash");
Assert(s1.ProviderId == "deepseek", "Expected switched provider deepseek");
Assert(!s1.HasDedicatedKeyForProvider, "Unconfigured deepseek must report HasDedicatedKeyForProvider=false");
Assert(File.Exists(vaultPath), "ai_provider_keys.json should be created on switch");
var v1Root = JsonNode.Parse(File.ReadAllText(vaultPath))!.AsObject();
var v1 = v1Root["providers"] as JsonObject ?? v1Root;
Assert(v1["gemini"]?.GetValue<string>() == geminiKey, "Gemini key was not archived into ai_provider_keys.json!");
Assert(v1["deepseek"] == null, "Unconfigured deepseek must not have a vault entry");
var st1 = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
Assert(st1["ainpc"]!["apiKey"]!.GetValue<string>() == geminiKey, "Switching to unconfigured provider must NEVER wipe settings.json apiKey!");

// 3) Consecutive switch deepseek (unconfigured) -> qwen (unconfigured): MUST NOT misattribute gemini key to deepseek!
var s2 = StandaloneSaveAndAiService.SwitchProviderPreset(sp, "qwen", "qwen3.8-flash");
Assert(s2.ProviderId == "qwen" && !s2.HasDedicatedKeyForProvider, "Unconfigured qwen should report HasDedicatedKeyForProvider=false");
var v2Root = JsonNode.Parse(File.ReadAllText(vaultPath))!.AsObject();
var v2 = v2Root["providers"] as JsonObject ?? v2Root;
Assert(v2["deepseek"] == null, "Consecutive switch misattributed Gemini key to unconfigured deepseek!");
Assert(v2["gemini"]?.GetValue<string>() == geminiKey, "Archived Gemini key lost during consecutive switch!");

// 4) Reject empty / masked / asterisk-only strings in IsMaskedOrInvalidApiKey & SaveProviderApiKey
Assert(StandaloneSaveAndAiService.IsMaskedOrInvalidApiKey(""), "Empty key must be rejected");
Assert(StandaloneSaveAndAiService.IsMaskedOrInvalidApiKey("********"), "All-star key must be rejected");
Assert(StandaloneSaveAndAiService.IsMaskedOrInvalidApiKey("AQ.00...0000"), "Ellipsis masked key must be rejected");
Assert(StandaloneSaveAndAiService.IsMaskedOrInvalidApiKey("key***masked"), "Triple-star key must be rejected");
var badSave = StandaloneSaveAndAiService.SaveProviderApiKey(sp, "qwen", "AQ.00...0000");
Assert(!string.IsNullOrEmpty(badSave.Error), "SaveProviderApiKey must reject masked preview string");
var stAfterBad = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
Assert(stAfterBad["ainpc"]!["apiKey"]!.GetValue<string>() == geminiKey, "Rejected SaveProviderApiKey must not touch settings.json");

// 5) Save real Qwen key -> writes settings.json (preserving BOM & unrelated graphics node) + ai_provider_keys.json["qwen"]
var s3 = StandaloneSaveAndAiService.SaveProviderApiKey(sp, "qwen", qwenKey);
Assert(string.IsNullOrEmpty(s3.Error), "SaveProviderApiKey failed: " + s3.Error);
Assert(s3.HasDedicatedKeyForProvider, "Saved Qwen key must report HasDedicatedKeyForProvider=true");
byte[] rawSettings = File.ReadAllBytes(settingsPath);
Assert(rawSettings.Length >= 3 && rawSettings[0] == 0xEF && rawSettings[1] == 0xBB && rawSettings[2] == 0xBF,
    "UTF-8 BOM in settings.json was not preserved!");
var st3 = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
Assert(st3["graphics"]!["fullscreen"]!.GetValue<bool>(), "Unrelated settings.json field was lost!");
Assert(st3["ainpc"]!["apiKey"]!.GetValue<string>() == qwenKey, "Qwen key not written into settings.json");

// 6) Round-trip switching qwen -> gemini -> qwen automatically restores each provider's dedicated key!
var backGemini = StandaloneSaveAndAiService.SwitchProviderPreset(sp, "gemini", "gemini-4-neon");
Assert(backGemini.ProviderId == "gemini" && backGemini.HasDedicatedKeyForProvider, "Restored Gemini should report HasDedicatedKeyForProvider=true");
Assert(JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject()["ainpc"]!["apiKey"]!.GetValue<string>() == geminiKey,
    "Switching back to Gemini did not auto-restore Gemini key!");

var backQwen = StandaloneSaveAndAiService.SwitchProviderPreset(sp, "qwen", "qwen3.8-flash");
Assert(backQwen.ProviderId == "qwen" && backQwen.HasDedicatedKeyForProvider, "Restored Qwen should report HasDedicatedKeyForProvider=true");
Assert(JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject()["ainpc"]!["apiKey"]!.GetValue<string>() == qwenKey,
    "Switching back to Qwen did not auto-restore Qwen key!");

Console.WriteLine("CS_PER_PROVIDER_KEY_VAULT_ALL_OK");
"""
            proc_kv = _run_csharp_harness(
                program_cs,
                [
                    str(ws.game_dir),
                    str(ws.workshop_dir),
                    str(ws.appdata_dir),
                    str(ws.manager_data_dir),
                    mock_gemini_key,
                    mock_qwen_key,
                ],
                project_name="V110KeyVaultHarness",
            )
            self.assertEqual(proc_kv.returncode, 0, f"STDOUT:{proc_kv.stdout}\nSTDERR:{proc_kv.stderr}")
            self.assertIn("CS_PER_PROVIDER_KEY_VAULT_ALL_OK", proc_kv.stdout)


if __name__ == "__main__":
    unittest.main()
