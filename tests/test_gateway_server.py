"""Integration tests for LocalAIGateway, config_sync, and FanChenModManager REST API server.

Spins up an isolated mock upstream HTTP server, LocalAIGateway, and create_app()
inside the SAME process/command and stops them cleanly in tearDown (Windows sandbox Rule 8).
"""

from __future__ import annotations

import http.client
import json
import sys
import threading
import unittest
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from unittest import mock

PROJECT_ROOT = Path(__file__).resolve().parent.parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))

from fanchen_mm import AppPaths
from fanchen_mm.ai_gateway import (
    DEFAULT_REASONING_EFFORT,
    LocalAIGateway,
    mask_auth,
    mask_token,
    normalize_gemini_reasoning_effort,
)
from fanchen_mm.config_sync import (
    read_ainpc_custom,
    read_settings,
    sync_to_local_gateway,
    update_ainpc_custom,
    update_settings,
)
from fanchen_mm.server import create_app
from tests.fixtures import SyntheticWorkspace


class _MockUpstreamServer:
    """In-process mock OpenAI-compatible upstream supporting non-streaming, SSE, and error echoes."""

    def __init__(self) -> None:
        self.recorded_requests: list[dict[str, Any]] = []
        parent = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
                return

            def do_GET(self) -> None:
                if self.path.endswith("/models"):
                    body = json.dumps({"object": "list", "data": [{"id": "gemini-helium"}]}).encode("utf-8")
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(body)
                    return
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.send_header("Connection", "close")
                self.end_headers()

            def do_POST(self) -> None:
                length = int(self.headers.get("Content-Length", "0") or "0")
                raw = self.rfile.read(length) if length > 0 else b""
                parsed = json.loads(raw.decode("utf-8")) if raw else {}
                parent.recorded_requests.append(
                    {
                        "path": self.path,
                        "auth": self.headers.get("Authorization", ""),
                        "body": parsed,
                    }
                )

                if parsed.get("model") == "trigger-minimal-400" and parsed.get("reasoning_effort") == "minimal":
                    err_payload = json.dumps(
                        {
                            "error": {
                                "message": "Thinking level MINIMAL is not supported for this model.",
                            }
                        }
                    ).encode("utf-8")
                    self.send_response(400)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(err_payload)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(err_payload)
                    return

                if parsed.get("model") == "trigger-error-echo":
                    err_payload = json.dumps(
                        {
                            "error": {
                                "message": f"Invalid key {self.headers.get('Authorization', '')}",
                            }
                        }
                    ).encode("utf-8")
                    self.send_response(401)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(err_payload)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(err_payload)
                    return

                if parsed.get("stream"):
                    sse_lines = [
                        b'data: {"id":"chatcmpl-1","choices":[{"delta":{"content":"hello "}}]}\n\n',
                        b'data: {"id":"chatcmpl-1","choices":[{"delta":{"content":"world"}}]}\n\n',
                        b"data: [DONE]\n\n",
                    ]
                    payload = b"".join(sse_lines)
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                    self.send_header("Content-Length", str(len(payload)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(payload)
                    self.wfile.flush()
                    return

                resp_obj = {
                    "id": "chatcmpl-sync",
                    "model": parsed.get("model", ""),
                    "received_has_max_tokens": "max_tokens" in parsed,
                    "received_reasoning_effort": parsed.get("reasoning_effort"),
                    "choices": [{"message": {"role": "assistant", "content": "OK"}}],
                }
                body = json.dumps(resp_obj).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(body)

        self._server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self._thread = threading.Thread(target=self._server.serve_forever, kwargs={"poll_interval": 0.1}, daemon=True)
        self._thread.start()

    @property
    def base_url(self) -> str:
        host, port = self._server.server_address
        return f"http://{host}:{port}/v1"

    def stop(self) -> None:
        self._server.shutdown()
        self._server.server_close()
        self._thread.join(timeout=3.0)


def _http_json(url: str, method: str = "GET", payload: dict[str, Any] | None = None, headers: dict[str, str] | None = None) -> tuple[int, Any]:
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req_headers = {"Accept": "application/json"}
    if data is not None:
        req_headers["Content-Type"] = "application/json"
    if headers:
        req_headers.update(headers)
    req = urllib.request.Request(url, data=data, headers=req_headers, method=method)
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


class TestGatewayAndServer(unittest.TestCase):
    def setUp(self) -> None:
        self.ws = SyntheticWorkspace()
        self.paths = AppPaths(
            steam_root=self.ws.steam_root,
            game_dir=self.ws.game_dir,
            workshop_dir=self.ws.workshop_dir,
            appdata_dir=self.ws.appdata_dir,
            manager_data_dir=self.ws.manager_data_dir,
        )
        self.upstream = _MockUpstreamServer()
        self.gateway = LocalAIGateway(
            host="127.0.0.1",
            port=0,
            upstream_base=self.upstream.base_url,
            default_reasoning_effort="low",
            use_system_proxy=False,
        )
        self.gateway.start()
        self.app = create_app(paths=self.paths, gateway=self.gateway, host="127.0.0.1", port=0)
        self.app.start_in_background()

    def tearDown(self) -> None:
        self.app.stop()
        self.gateway.stop()
        self.upstream.stop()
        self.ws.cleanup()

    # ------------------------------------------------------------------
    # 1. LocalAIGateway forwarding, SSE chunked streaming, max_tokens strip, key masking
    # ------------------------------------------------------------------
    def test_gateway_non_streaming_sse_stripping_and_key_masking(self) -> None:
        secret_key = "AQ.00000000_MOCK_API_KEY_00000000"
        gw_base = f"http://127.0.0.1:{self.gateway.port}"

        # Health check
        code, health = _http_json(f"{gw_base}/health")
        self.assertEqual(code, 200)
        self.assertEqual(health["status"], "ok")

        # Non-streaming with max_tokens=0 (must be stripped) and default reasoning_effort injected
        code, resp = _http_json(
            f"{gw_base}/v1/chat/completions",
            method="POST",
            payload={
                "model": "gemini-helium",
                "messages": [{"role": "user", "content": "hi"}],
                "max_tokens": 0,
                "stream": False,
            },
            headers={"Authorization": f"Bearer {secret_key}"},
        )
        self.assertEqual(code, 200)
        self.assertFalse(resp["received_has_max_tokens"])
        self.assertEqual(resp["received_reasoning_effort"], "low")
        self.assertEqual(self.upstream.recorded_requests[-1]["body"].get("max_tokens"), None)

        # Streaming SSE via http.client so we inspect exact Transfer-Encoding: chunked header
        conn = http.client.HTTPConnection("127.0.0.1", self.gateway.port, timeout=10)
        try:
            body_bytes = json.dumps(
                {
                    "model": "gemini-3.5-flash-lite",
                    "messages": [{"role": "user", "content": "stream"}],
                    "max_tokens": -1,
                    "stream": True,
                }
            ).encode("utf-8")
            conn.request(
                "POST",
                "/chat/completions",
                body=body_bytes,
                headers={
                    "Content-Type": "application/json",
                    "Authorization": f"Bearer {secret_key}",
                },
            )
            http_resp = conn.getresponse()
            self.assertEqual(http_resp.status, 200)
            self.assertIn("text/event-stream", http_resp.getheader("Content-Type", "").lower())
            self.assertEqual(http_resp.getheader("Transfer-Encoding", "").lower(), "chunked")
            sse_text = http_resp.read().decode("utf-8")
            self.assertIn("hello ", sse_text)
            self.assertIn("world", sse_text)
            self.assertIn("data: [DONE]", sse_text)
        finally:
            conn.close()

        # Verify max_tokens=-1 was also stripped on the streaming request
        self.assertNotIn("max_tokens", self.upstream.recorded_requests[-1]["body"])

        # Upstream error echoing secret key MUST mask the secret in gateway logs
        err_code, _ = _http_json(
            f"{gw_base}/v1/chat/completions",
            method="POST",
            payload={"model": "trigger-error-echo", "messages": []},
            headers={"Authorization": f"Bearer {secret_key}"},
        )
        self.assertEqual(err_code, 401)

        logs = self.gateway.get_logs()
        self.assertGreaterEqual(len(logs), 4)
        serialized_logs = json.dumps(logs, ensure_ascii=False)
        self.assertNotIn(secret_key, serialized_logs)
        self.assertIn(mask_token(secret_key), serialized_logs)
        self.assertEqual(mask_auth(f"Bearer {secret_key}"), "Bearer AQ.000...0000")

    def test_gemini_reasoning_effort_normalization_and_default_injection(self) -> None:
        self.assertEqual(DEFAULT_REASONING_EFFORT, "minimal")

        # Pure helper matrix
        for off_val in (None, "", "off", "OFF", "default"):
            self.assertIsNone(normalize_gemini_reasoning_effort("gemini-helium", off_val))
            self.assertIsNone(normalize_gemini_reasoning_effort("gemini-4-carbon", off_val))

        # Gemini 4, 3.8+, and all -pro models: none/minimal -> low; low/medium/high unchanged
        for glow in (
            "gemini-4-hydrogen",
            "gemini-4-neon",
            "gemini-4-carbon",
            "models/gemini-4-carbon",
            "gemini-3.8-flash",
            "gemini-3.9-flash",
            "gemini-3.1-pro-preview",
            "gemini-pro-latest",
            "gemini-2.5-pro",
        ):
            self.assertEqual(normalize_gemini_reasoning_effort(glow, "none"), "low")
            self.assertEqual(normalize_gemini_reasoning_effort(glow, "minimal"), "low")
            self.assertEqual(normalize_gemini_reasoning_effort(glow, "low"), "low")
            self.assertEqual(normalize_gemini_reasoning_effort(glow, "medium"), "medium")

        # Gemini 3 (<=3.7) & Helium & flash-lite: none -> minimal; minimal/low/high unchanged
        for g3 in ("gemini-helium", "gemini-3.5-flash-lite", "gemini-3-flash"):
            self.assertEqual(normalize_gemini_reasoning_effort(g3, "none"), "minimal")
            self.assertEqual(normalize_gemini_reasoning_effort(g3, "minimal"), "minimal")
            self.assertEqual(normalize_gemini_reasoning_effort(g3, "low"), "low")

        # Gemini 2.5 preserves none
        self.assertEqual(normalize_gemini_reasoning_effort("gemini-2.5-flash", "none"), "none")

        # Non-Gemini model on non-Google upstream stays untouched
        self.assertEqual(
            normalize_gemini_reasoning_effort("gpt-4o", "none", upstream_base="https://api.openai.com/v1"),
            "none",
        )

        # Live end-to-end test using default LocalAIGateway (default_reasoning_effort="minimal")
        default_gw = LocalAIGateway(
            host="127.0.0.1",
            port=0,
            upstream_base=self.upstream.base_url,
            use_system_proxy=False,
        )
        default_gw.start()
        try:
            gw_url = f"http://127.0.0.1:{default_gw.port}/v1/chat/completions"

            # 1) Omitted reasoning_effort on gemini-helium -> injects "minimal"
            code, r_helium = _http_json(
                gw_url,
                method="POST",
                payload={"model": "gemini-helium", "messages": [{"role": "user", "content": "hi"}]},
            )
            self.assertEqual(code, 200)
            self.assertEqual(r_helium["received_reasoning_effort"], "minimal")

            # 2) Omitted reasoning_effort on gemini-4-carbon -> default "minimal" auto-normalizes to "low"
            code, r_g4 = _http_json(
                gw_url,
                method="POST",
                payload={"model": "gemini-4-carbon", "messages": [{"role": "user", "content": "hi"}]},
            )
            self.assertEqual(code, 200)
            self.assertEqual(r_g4["received_reasoning_effort"], "low")

            # 2b) v1.2.1 fallback retry: if upstream returns HTTP 400 "Thinking level MINIMAL is not supported",
            # gateway _proxy AND test_upstream automatically retry with reasoning_effort="low" and succeed with 200!
            code_retry, r_retry = _http_json(
                gw_url,
                method="POST",
                payload={
                    "model": "trigger-minimal-400",
                    "reasoning_effort": "minimal",
                    "messages": [{"role": "user", "content": "hi"}],
                },
            )
            self.assertEqual(code_retry, 200)
            self.assertEqual(r_retry["received_reasoning_effort"], "low")

            up_test_res = default_gw.test_upstream(
                api_key="MOCK_KEY",
                model="trigger-minimal-400",
            )
            self.assertTrue(up_test_res.get("ok"), up_test_res)
            self.assertIn("low", str(up_test_res.get("message", "")))
            self.assertEqual(r_g4["received_reasoning_effort"], "low")

            # 3) Client explicitly sending reasoning_effort="none" on gemini-4-neon -> normalized to "low"
            code, r_g4_none = _http_json(
                gw_url,
                method="POST",
                payload={
                    "model": "gemini-4-neon",
                    "reasoning_effort": "none",
                    "messages": [{"role": "user", "content": "hi"}],
                },
            )
            self.assertEqual(code, 200)
            self.assertEqual(r_g4_none["received_reasoning_effort"], "low")

            # 4) Client explicitly sending reasoning_effort="none" on gemini-helium -> normalized to "minimal"
            code, r_hel_none = _http_json(
                gw_url,
                method="POST",
                payload={
                    "model": "gemini-helium",
                    "reasoning_effort": "none",
                    "messages": [{"role": "user", "content": "hi"}],
                },
            )
            self.assertEqual(code, 200)
            self.assertEqual(r_hel_none["received_reasoning_effort"], "minimal")

            # 5) Turning default_reasoning_effort="off" omits reasoning_effort when client omits it
            default_gw.configure(default_reasoning_effort="off")
            code, r_off = _http_json(
                gw_url,
                method="POST",
                payload={"model": "gemini-helium", "messages": [{"role": "user", "content": "hi"}]},
            )
            self.assertEqual(code, 200)
            self.assertIsNone(r_off["received_reasoning_effort"])
        finally:
            default_gw.stop()

    # ------------------------------------------------------------------
    # 2. config_sync: settings.json whitespace fix, key redaction, ainpc_custom _examples preservation
    # ------------------------------------------------------------------
    def test_config_sync_settings_and_ainpc_custom_preservation(self) -> None:
        raw_secret = "AQ.00000000_MOCK_API_KEY_00000000"

        info = read_settings(self.paths)
        self.assertTrue(info["exists"])
        self.assertTrue(info["url_has_whitespace"])
        self.assertTrue(info["has_api_key"])
        self.assertEqual(info["api_key_masked"], mask_token(raw_secret))
        self.assertNotIn(raw_secret, json.dumps(info))

        # Sync to local gateway trims whitespace and keeps unrelated fields & existing apiKey
        synced = sync_to_local_gateway(
            self.paths,
            gateway_url=f"  http://127.0.0.1:{self.gateway.port}/v1  ",
            model="gemini-4-neon",
            context_size=128000,
        )
        self.assertFalse(synced["url_has_whitespace"])
        self.assertEqual(synced["url"], f"http://127.0.0.1:{self.gateway.port}/v1")
        self.assertEqual(synced["model"], "gemini-4-neon")
        self.assertEqual(synced["context_size"], 128000)

        # Updating with empty api_key MUST NOT overwrite existing apiKey
        update_settings(self.paths, api_key="", model="gemini-4-carbon")
        on_disk = json.loads((self.ws.appdata_dir / "settings.json").read_text(encoding="utf-8"))
        self.assertEqual(on_disk["apiKey"], raw_secret)
        self.assertEqual(on_disk["volume"], 0.75)
        self.assertEqual(on_disk["language"], "zh-CN")
        self.assertTrue(on_disk["unrelatedFlag"])

        # ainpc_custom.json preserves _examples strictly
        custom_before = read_ainpc_custom(self.paths)
        self.assertTrue(custom_before["has_examples"])
        custom_after = update_ainpc_custom(
            self.paths,
            max_tokens=4096,
            structured_output=False,
            reasoning_effort="medium",
            headers={"X-New": "ok"},
        )
        self.assertTrue(custom_after["has_examples"])
        self.assertEqual(custom_after["max_tokens"], 4096)
        self.assertEqual(custom_after["reasoning_effort"], "medium")
        raw_custom = json.loads((self.ws.appdata_dir / "ainpc_custom.json").read_text(encoding="utf-8"))
        self.assertIn("_examples", raw_custom)
        self.assertEqual(raw_custom["_examples"]["note"], "Keep this documentation block intact")

    # ------------------------------------------------------------------
    # 3. Full REST API endpoint contract test via create_app()
    # ------------------------------------------------------------------
    @mock.patch("fanchen_mm.deployer.is_game_running", return_value=False)
    def test_all_rest_api_endpoints(self, _mock_running) -> None:
        base = self.app.base_url

        # Static index.html serving
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with opener.open(f"{base}/", timeout=5.0) as resp:
            self.assertEqual(resp.status, 200)
            html = resp.read().decode("utf-8")
            self.assertIn("凡尘模组盒子", html)

        # GET /api/status
        code, st = _http_json(f"{base}/api/status")
        self.assertEqual(code, 200)
        self.assertEqual(st["app_name"], "凡尘模组盒子")
        self.assertTrue(st["game"]["game_found"])
        self.assertTrue(st["gateway"]["running"])
        self.assertIn("summary", st)

        # GET & POST /api/paths
        code, pinfo = _http_json(f"{base}/api/paths")
        self.assertEqual(code, 200)
        self.assertEqual(Path(pinfo["game_dir"]), self.ws.game_dir)

        code, p_updated = _http_json(
            f"{base}/api/paths",
            method="POST",
            payload={
                "steam_root": str(self.ws.steam_root),
                "game_dir": str(self.ws.game_dir),
                "workshop_dir": str(self.ws.workshop_dir),
                "appdata_dir": str(self.ws.appdata_dir),
            },
        )
        self.assertEqual(code, 200)
        self.assertTrue(p_updated["ok"])

        # GET /api/mods & POST /api/mods/toggle
        code, mods_res = _http_json(f"{base}/api/mods")
        self.assertEqual(code, 200)
        self.assertGreaterEqual(len(mods_res["mods"]), 6)
        self.assertIn("conflicts", mods_res)
        self.assertIn("profiles", mods_res)

        code, tog = _http_json(
            f"{base}/api/mods/toggle",
            method="POST",
            payload={"mod_id": "3817030666", "enabled": True},
        )
        self.assertEqual(code, 200)
        self.assertTrue(tog["ok"])
        self.assertTrue(any(m["id"] == "3817030666" and m["enabled"] for m in tog["mods"]))

        # GET /api/conflicts
        code, conf = _http_json(f"{base}/api/conflicts")
        self.assertEqual(code, 200)
        self.assertIn("conflicts", conf)
        self.assertTrue(any(c["id"] == "ai_url_whitespace" for c in conf["conflicts"]))

        # POST /api/deploy (auto-install BepInEx baseline if missing)
        code, dep = _http_json(
            f"{base}/api/deploy",
            method="POST",
            payload={"install_bepinex_if_missing": True},
        )
        self.assertEqual(code, 200)
        self.assertTrue(dep["success"], dep)
        self.assertTrue(dep["game"]["bepinex_installed"])

        # POST /api/interop/clean
        interop_dir = self.ws.game_dir / "BepInEx" / "interop"
        interop_dir.mkdir(parents=True, exist_ok=True)
        (interop_dir / "Dummy.dll").write_bytes(b"X")
        code, ic = _http_json(f"{base}/api/interop/clean", method="POST", payload={})
        self.assertEqual(code, 200)
        self.assertTrue(ic["success"])
        self.assertFalse(interop_dir.exists())

        # POST /api/rescue/vanilla
        code, resc = _http_json(f"{base}/api/rescue/vanilla", method="POST", payload={})
        self.assertEqual(code, 200)
        self.assertTrue(resc["success"])
        self.assertFalse(resc["game"]["doorstop_enabled"])

        # Profiles endpoints: GET, save, apply, delete
        code, profs = _http_json(f"{base}/api/profiles")
        self.assertEqual(code, 200)
        self.assertIn("profiles", profs)

        code, psave = _http_json(f"{base}/api/profiles/save", method="POST", payload={"name": "测试方案"})
        self.assertEqual(code, 200)
        self.assertTrue(psave["ok"])

        code, papply = _http_json(f"{base}/api/profiles/apply", method="POST", payload={"name": "测试方案"})
        self.assertEqual(code, 200)
        self.assertTrue(papply["ok"])

        code, pdel = _http_json(f"{base}/api/profiles/delete", method="POST", payload={"name": "测试方案"})
        self.assertEqual(code, 200)
        self.assertTrue(pdel["ok"])

        # Built-in profile deletion MUST report failure rather than silent ok=True
        code, pdel_builtin = _http_json(f"{base}/api/profiles/delete", method="POST", payload={"name": "纯净原版"})
        self.assertTrue(code >= 400 or not pdel_builtin.get("ok", True), f"Deleting built-in profile returned {code}: {pdel_builtin}")

        # AI config endpoints: GET & POST (sync + ainpc_custom + test_upstream)
        code, aicfg = _http_json(f"{base}/api/ai/config")
        self.assertEqual(code, 200)
        self.assertIn("models_catalog", aicfg)
        model_ids = {m["id"] for m in aicfg["models_catalog"]}
        self.assertIn("gemini-3.5-flash-lite", model_ids)
        self.assertIn("gemini-helium", model_ids)
        self.assertIn("gemini-4-hydrogen", model_ids)
        self.assertIn("gemini-4-neon", model_ids)
        self.assertIn("gemini-4-carbon", model_ids)
        self.assertNotIn("AQ.00000000_MOCK_API_KEY_00000000", json.dumps(aicfg))

        code, aicfg_post = _http_json(
            f"{base}/api/ai/config",
            method="POST",
            payload={
                "sync_to_local_gateway": True,
                "settings": {"model": "gemini-4-hydrogen", "context_size": 65536},
                "ainpc_custom": {"reasoning_effort": "minimal", "max_tokens": 2048},
            },
        )
        self.assertEqual(code, 200)
        self.assertFalse(aicfg_post["settings"]["url_has_whitespace"])
        self.assertEqual(aicfg_post["ainpc_custom"]["reasoning_effort"], "minimal")

        # Gateway control & logs endpoints
        code, gw_test = _http_json(
            f"{base}/api/ai/gateway",
            method="POST",
            payload={"action": "test", "model": "gemini-helium"},
        )
        self.assertEqual(code, 200)
        self.assertTrue(gw_test["ok"], gw_test)

        code, gw_stop = _http_json(f"{base}/api/ai/gateway", method="POST", payload={"action": "stop"})
        self.assertEqual(code, 200)
        self.assertFalse(gw_stop["running"])

        code, gw_start = _http_json(f"{base}/api/ai/gateway", method="POST", payload={"action": "start"})
        self.assertEqual(code, 200)
        self.assertTrue(gw_start["running"])

        code, logs_res = _http_json(f"{base}/api/ai/logs")
        self.assertEqual(code, 200)
        self.assertIn("logs", logs_res)

        code, logs_clr = _http_json(f"{base}/api/ai/logs/clear", method="POST", payload={})
        self.assertEqual(code, 200)
        self.assertEqual(logs_clr["logs"], [])

        # GET /api/logs/bepinex & GET /api/rules
        code, bep_log = _http_json(f"{base}/api/logs/bepinex")
        self.assertEqual(code, 200)
        self.assertIn("exists", bep_log)

        code, rules_res = _http_json(f"{base}/api/rules")
        self.assertEqual(code, 200)
        self.assertGreater(rules_res["counts"]["known_mods"], 0)
        self.assertTrue(rules_res["workshop_db_ready"])

        # POST /api/launch (dry_run so we never launch a real process)
        code, l_steam = _http_json(f"{base}/api/launch", method="POST", payload={"mode": "steam", "dry_run": True})
        self.assertEqual(code, 200)
        self.assertTrue(l_steam["ok"])

        code, l_direct = _http_json(f"{base}/api/launch", method="POST", payload={"mode": "direct", "dry_run": True})
        self.assertEqual(code, 200)
        self.assertTrue(l_direct["ok"])


if __name__ == "__main__":
    unittest.main()
