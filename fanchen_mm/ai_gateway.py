"""Local OpenAI-compatible AI Gateway for FanChenModManager.

Upgraded from buwenfanchen-gemini-proxy into a thread-safe, startable/stoppable
HTTP/1.1 local gateway using pure Python 3.12 standard library.
"""

from __future__ import annotations

import collections
import json
import re
import ssl
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 18765
DEFAULT_UPSTREAM_BASE = "https://generativelanguage.googleapis.com/v1beta/openai"
DEFAULT_REASONING_EFFORT = "minimal"

UPSTREAM_PRESETS: dict[str, dict[str, str]] = {
    "gemini": {
        "id": "gemini",
        "name": "Google Gemini (官方 OpenAI 兼容)",
        "url": "https://generativelanguage.googleapis.com/v1beta/openai",
    },
    "deepseek": {
        "id": "deepseek",
        "name": "DeepSeek 官方接口",
        "url": "https://api.deepseek.com/v1",
    },
    "openai": {
        "id": "openai",
        "name": "OpenAI 官方接口",
        "url": "https://api.openai.com/v1",
    },
}

_HOP_BY_HOP_HEADERS = frozenset({
    "connection",
    "keep-alive",
    "proxy-authenticate",
    "proxy-authorization",
    "te",
    "trailers",
    "transfer-encoding",
    "upgrade",
    "host",
    "content-length",
    "accept-encoding",
})

_SECRET_PATTERNS = (
    (re.compile(r"(Bearer\s+)([A-Za-z0-9_\-\.]+)", re.IGNORECASE), lambda m: m.group(1) + mask_token(m.group(2))),
    (re.compile(r"([?&]key=)([^&\s\"']+)", re.IGNORECASE), lambda m: m.group(1) + mask_token(m.group(2))),
    (re.compile(r"\b(AIza[A-Za-z0-9_\-]{12,})\b"), lambda m: mask_token(m.group(1))),
    (re.compile(r"\b(AQ\.[A-Za-z0-9_\-\.]{10,})\b"), lambda m: mask_token(m.group(1))),
    (re.compile(r"\b(sk-[A-Za-z0-9_\-]{12,})\b"), lambda m: mask_token(m.group(1))),
)

_UNSET = object()


def mask_token(token: str) -> str:
    """Mask an API key token cleanly into '<prefix>...<suffix>' form."""
    raw = (token or "").strip()
    if not raw:
        return ""
    if len(raw) <= 4:
        return "***"
    if len(raw) <= 10:
        return f"{raw[:2]}***{raw[-2:]}"
    return f"{raw[:6]}...{raw[-4:]}"


def mask_auth(auth_value: str) -> str:
    """Mask an Authorization header value, e.g. 'Bearer <prefix>...<suffix>'."""
    val = (auth_value or "").strip()
    if not val:
        return ""
    parts = val.split(" ", 1)
    if len(parts) == 2:
        return f"{parts[0]} {mask_token(parts[1])}"
    return mask_token(val)


def sanitize_secret_text(text: str, max_len: int = 400) -> str:
    """Strip/mask any credential-like tokens from error previews or log strings."""
    cleaned = text or ""
    for pattern, repl in _SECRET_PATTERNS:
        cleaned = pattern.sub(repl, cleaned)
    cleaned = cleaned.strip()
    if len(cleaned) > max_len:
        return cleaned[:max_len] + "..."
    return cleaned


def detect_system_proxy() -> dict[str, Any]:
    """Detect Windows/system proxy configuration and filter unsupported socks schemes."""
    raw_proxies = urllib.request.getproxies() or {}
    active_proxies: dict[str, str] = {}
    ignored_proxies: dict[str, str] = {}

    for scheme, url in raw_proxies.items():
        s_low = scheme.lower()
        u_low = (url or "").strip().lower()
        if s_low in ("http", "https") and u_low and not u_low.startswith("socks"):
            active_proxies[s_low] = url.strip()
        elif u_low:
            ignored_proxies[scheme] = url.strip()

    only_socks_warning = bool(raw_proxies) and not active_proxies and any(
        (v or "").strip().lower().startswith("socks") for v in raw_proxies.values()
    )

    if active_proxies:
        first_val = active_proxies.get("https") or active_proxies.get("http") or ""
        summary = f"已检测到系统 HTTP 代理 ({first_val})"
    elif only_socks_warning:
        summary = "仅检测到 SOCKS 代理（urllib 不直接支持），建议在代理软件开启 HTTP 系统代理或 TUN 模式"
    else:
        summary = "未检测到系统代理（直连 / TUN 模式）"

    return {
        "raw_proxies": dict(raw_proxies),
        "active_proxies": active_proxies,
        "ignored_proxies": ignored_proxies,
        "has_http_proxy": bool(active_proxies),
        "only_socks_warning": only_socks_warning,
        "summary": summary,
    }


def _is_loopback_url(url: str) -> bool:
    try:
        parsed = urllib.parse.urlparse(url)
        host = (parsed.hostname or "").lower()
        return host in ("127.0.0.1", "localhost", "::1")
    except Exception:
        return False


def build_opener(target_url: str, use_system_proxy: bool = True) -> urllib.request.OpenerDirector:
    """Build urllib opener with filtered HTTP/HTTPS system proxy (bypassing loopback)."""
    if not use_system_proxy or _is_loopback_url(target_url):
        proxy_handler = urllib.request.ProxyHandler({})
    else:
        proxy_info = detect_system_proxy()
        proxy_handler = urllib.request.ProxyHandler(proxy_info["active_proxies"])

    ssl_ctx = ssl.create_default_context()
    https_handler = urllib.request.HTTPSHandler(context=ssl_ctx)
    return urllib.request.build_opener(proxy_handler, https_handler)


def map_upstream_url(path: str, upstream_base: str = DEFAULT_UPSTREAM_BASE) -> str:
    """Normalize OpenAI-style client paths onto the configured upstream base URL."""
    base = (upstream_base or DEFAULT_UPSTREAM_BASE).strip().rstrip("/")
    clean_path, sep, query = (path or "").partition("?")
    clean_path = clean_path.rstrip("/")

    for prefix in ("/v1beta/openai", "/openai/v1", "/openai", "/v1"):
        if clean_path == prefix:
            clean_path = ""
            break
        if clean_path.startswith(prefix + "/"):
            clean_path = clean_path[len(prefix):]
            break

    if not clean_path or clean_path == "/":
        target = f"{base}/chat/completions"
    else:
        target = f"{base}{clean_path}"

    if sep and query:
        target = f"{target}?{query}"
    return target


def _detect_preset_id(upstream_base: str) -> str:
    norm = (upstream_base or "").strip().rstrip("/")
    for pid, preset in UPSTREAM_PRESETS.items():
        if preset["url"].rstrip("/") == norm:
            return pid
    return "custom"


def _parse_default_effort(effort: Any) -> str | None:
    if effort is None:
        return None
    val = str(effort).strip().lower()
    if val in ("", "off", "default"):
        return None
    return val


def _is_minimal_thinking_unsupported_error(err_text: str) -> bool:
    """Return True if upstream HTTP 400 error indicates `Thinking level MINIMAL is not supported`."""
    return "thinking level minimal is not supported" in (err_text or "").lower()


def normalize_gemini_reasoning_effort(
    model: str,
    effort: str | None,
    upstream_base: str | None = None,
) -> str | None:
    """Normalize reasoning_effort for Google Gemini OpenAI-compatible endpoints.

    Prevents HTTP 400 INVALID_ARGUMENT across model generations while keeping low-latency tiers:
    - "off" / "default" / "" / None -> None (let upstream decide)
    - gemini-4*, gemini-3.8*, gemini-3.9*, and all *-pro* Gemini models (e.g. gemini-3.1-pro-preview,
      gemini-pro-latest, gemini-2.5-pro): maps "none" or "minimal" -> "low"
    - Other gemini-3* (flash-lite, 3-flash, 3.5/3.6/3.7-flash) / gemini-helium*: maps "none" -> "minimal"
    - gemini-2.5* (non-pro): "none" stays "none"
    - Non-Gemini upstream & non-gemini-* model: returns effort unchanged.
    """
    clean_effort = _parse_default_effort(effort)
    if clean_effort is None:
        return None

    clean_model = (model or "").strip().lower().removeprefix("models/")
    is_gemini = clean_model.startswith("gemini-") or (
        "generativelanguage.googleapis.com" in (upstream_base or "").lower()
    )
    if not is_gemini:
        return clean_effort

    requires_min_low = (
        clean_model.startswith("gemini-4")
        or clean_model.startswith("gemini-3.8")
        or clean_model.startswith("gemini-3.9")
        or "-pro" in clean_model
    )
    if requires_min_low:
        if clean_effort in ("none", "minimal"):
            return "low"
        return clean_effort

    if clean_model.startswith("gemini-3") or clean_model.startswith("gemini-helium"):
        if clean_effort == "none":
            return "minimal"
        return clean_effort

    if clean_model.startswith("gemini-2.5"):
        return clean_effort

    return clean_effort


class _ReusableThreadingHTTPServer(ThreadingHTTPServer):
    allow_reuse_address = True
    daemon_threads = True


class LocalAIGateway:
    """Thread-safe local OpenAI -> Gemini/DeepSeek/OpenAI forwarding gateway."""

    def __init__(
        self,
        host: str = DEFAULT_HOST,
        port: int = DEFAULT_PORT,
        upstream_base: str = DEFAULT_UPSTREAM_BASE,
        default_reasoning_effort: str | None = DEFAULT_REASONING_EFFORT,
        max_logs: int = 100,
        timeout: float = 120.0,
        use_system_proxy: bool = True,
    ) -> None:
        self.host = host
        self.port = int(port)
        self.upstream_base = (upstream_base or DEFAULT_UPSTREAM_BASE).strip().rstrip("/")
        self.default_reasoning_effort = _parse_default_effort(default_reasoning_effort)
        self.max_logs = max(1, int(max_logs))
        self.timeout = float(timeout)
        self.use_system_proxy = bool(use_system_proxy)

        self._lock = threading.RLock()
        self._logs_lock = threading.Lock()
        self._logs: collections.deque[dict[str, Any]] = collections.deque(maxlen=self.max_logs)
        self._log_seq = 0
        self._request_counter = 0
        self._error_counter = 0

        self._server: _ReusableThreadingHTTPServer | None = None
        self._thread: threading.Thread | None = None
        self._started_at: float | None = None
        self._last_error: str | None = None

    def is_running(self) -> bool:
        with self._lock:
            return (
                self._server is not None
                and self._thread is not None
                and self._thread.is_alive()
            )

    def start(self) -> dict[str, Any]:
        """Start the local HTTP gateway in a background daemon thread."""
        with self._lock:
            if self.is_running():
                return self.get_status()

            gateway_ref = self

            class GatewayHandler(BaseHTTPRequestHandler):
                protocol_version = "HTTP/1.1"

                def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
                    return

                def _send_json(self, status: int, payload: dict[str, Any]) -> None:
                    raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
                    self.send_response(status)
                    self.send_header("Content-Type", "application/json; charset=utf-8")
                    self.send_header("Content-Length", str(len(raw)))
                    self.send_header("Access-Control-Allow-Origin", "*")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    try:
                        self.wfile.write(raw)
                        self.wfile.flush()
                    except (BrokenPipeError, ConnectionResetError, OSError):
                        pass

                def _proxy(self, method: str) -> None:
                    t0 = time.monotonic()
                    content_length = int(self.headers.get("Content-Length", "0") or "0")
                    body = self.rfile.read(content_length) if content_length > 0 else None

                    auth = self.headers.get("Authorization", "")
                    clean_path = self.path.partition("?")[0].rstrip("/")

                    # Local health endpoint
                    if method == "GET" and clean_path in ("", "/v1", "/health", "/v1/health"):
                        with gateway_ref._lock:
                            upstream = gateway_ref.upstream_base
                        payload = {
                            "status": "ok",
                            "gateway": "FanChenModManager",
                            "upstream": upstream,
                            "proxy": detect_system_proxy()["summary"],
                        }
                        self._send_json(200, payload)
                        latency_ms = int((time.monotonic() - t0) * 1000)
                        gateway_ref._record_log(
                            method=method,
                            path=self.path,
                            target_url="local://health",
                            model="",
                            stream=False,
                            status=200,
                            latency_ms=latency_ms,
                            auth=auth,
                            error_preview="",
                        )
                        return

                    with gateway_ref._lock:
                        upstream_base = gateway_ref.upstream_base
                        default_effort = gateway_ref.default_reasoning_effort
                        timeout = gateway_ref.timeout
                        use_sys_proxy = gateway_ref.use_system_proxy

                    target_url = map_upstream_url(self.path, upstream_base)
                    model_name = ""
                    is_stream_req = False
                    parsed_body_dict: dict[str, Any] | None = None

                    if body:
                        try:
                            parsed = json.loads(body.decode("utf-8"))
                            if isinstance(parsed, dict):
                                parsed_body_dict = parsed
                                mutated = False
                                model_val = parsed.get("model")
                                if model_val is not None:
                                    model_name = str(model_val)
                                is_stream_req = bool(parsed.get("stream", False))
                                max_tokens = parsed.get("max_tokens")
                                if (
                                    isinstance(max_tokens, (int, float))
                                    and not isinstance(max_tokens, bool)
                                    and max_tokens <= 0
                                ):
                                    parsed.pop("max_tokens", None)
                                    mutated = True

                                if target_url.rstrip("/").endswith("/chat/completions"):
                                    if "reasoning_effort" in parsed:
                                        raw_eff = parsed.get("reasoning_effort")
                                        norm_eff = normalize_gemini_reasoning_effort(
                                            model_name,
                                            str(raw_eff) if raw_eff is not None else None,
                                            upstream_base=upstream_base,
                                        )
                                        if norm_eff is None:
                                            parsed.pop("reasoning_effort", None)
                                            mutated = True
                                        elif norm_eff != raw_eff:
                                            parsed["reasoning_effort"] = norm_eff
                                            mutated = True
                                    elif default_effort:
                                        skip_non_reasoning_deepseek = (
                                            "deepseek.com" in upstream_base.lower()
                                            and "reasoner" not in model_name.lower()
                                        )
                                        if not skip_non_reasoning_deepseek:
                                            norm_eff = normalize_gemini_reasoning_effort(
                                                model_name,
                                                default_effort,
                                                upstream_base=upstream_base,
                                            )
                                            if norm_eff:
                                                parsed["reasoning_effort"] = norm_eff
                                                mutated = True

                                if mutated:
                                    body = json.dumps(parsed, ensure_ascii=False).encode("utf-8")
                        except Exception:
                            pass

                    fwd_headers: dict[str, str] = {
                        "User-Agent": "FanChenModManager-Gateway/1.0",
                        "Accept-Encoding": "identity",
                    }
                    for key, val in self.headers.items():
                        if key.lower() in _HOP_BY_HOP_HEADERS:
                            continue
                        fwd_headers[key] = val
                    if auth:
                        fwd_headers["Authorization"] = auth
                    if body is not None and not any(k.lower() == "content-type" for k in fwd_headers):
                        fwd_headers["Content-Type"] = "application/json"

                    def _forward_success_response(resp: Any) -> int:
                        resp_status = resp.status
                        content_type = resp.headers.get("Content-Type", "application/json")
                        is_sse = "text/event-stream" in content_type.lower() or is_stream_req

                        if is_sse:
                            self.send_response(resp_status)
                            self.send_header("Content-Type", content_type)
                            self.send_header("Cache-Control", "no-cache")
                            self.send_header("Transfer-Encoding", "chunked")
                            self.send_header("Access-Control-Allow-Origin", "*")
                            self.send_header("Connection", "close")
                            self.end_headers()
                            try:
                                while True:
                                    line = resp.readline()
                                    if not line:
                                        break
                                    chunk = f"{len(line):x}\r\n".encode("ascii") + line + b"\r\n"
                                    self.wfile.write(chunk)
                                    self.wfile.flush()
                                self.wfile.write(b"0\r\n\r\n")
                                self.wfile.flush()
                            except (BrokenPipeError, ConnectionResetError, OSError):
                                pass
                        else:
                            resp_body = resp.read()
                            self.send_response(resp_status)
                            self.send_header("Content-Type", content_type)
                            self.send_header("Content-Length", str(len(resp_body)))
                            self.send_header("Access-Control-Allow-Origin", "*")
                            self.send_header("Connection", "close")
                            self.end_headers()
                            try:
                                self.wfile.write(resp_body)
                                self.wfile.flush()
                            except (BrokenPipeError, ConnectionResetError, OSError):
                                pass
                        return resp_status

                    def _forward_http_error(err_obj: urllib.error.HTTPError, err_body_bytes: bytes) -> None:
                        self.send_response(err_obj.code)
                        self.send_header(
                            "Content-Type",
                            err_obj.headers.get("Content-Type", "application/json")
                            if err_obj.headers
                            else "application/json",
                        )
                        self.send_header("Content-Length", str(len(err_body_bytes)))
                        self.send_header("Access-Control-Allow-Origin", "*")
                        self.send_header("Connection", "close")
                        self.end_headers()
                        try:
                            self.wfile.write(err_body_bytes)
                            self.wfile.flush()
                        except (BrokenPipeError, ConnectionResetError, OSError):
                            pass

                    req = urllib.request.Request(
                        url=target_url,
                        data=body,
                        headers=fwd_headers,
                        method=method,
                    )

                    opener = build_opener(target_url, use_system_proxy=use_sys_proxy)
                    status_code = 502
                    error_preview = ""
                    try:
                        with opener.open(req, timeout=timeout) as resp:
                            status_code = _forward_success_response(resp)

                    except urllib.error.HTTPError as e:
                        status_code = e.code
                        err_body = e.read()
                        err_text = err_body.decode("utf-8", errors="replace")

                        if (
                            e.code == 400
                            and _is_minimal_thinking_unsupported_error(err_text)
                            and parsed_body_dict is not None
                            and target_url.rstrip("/").endswith("/chat/completions")
                            and str(parsed_body_dict.get("reasoning_effort") or "").strip().lower() != "low"
                        ):
                            retry_payload = dict(parsed_body_dict)
                            retry_payload["reasoning_effort"] = "low"
                            retry_req = urllib.request.Request(
                                url=target_url,
                                data=json.dumps(retry_payload, ensure_ascii=False).encode("utf-8"),
                                headers=fwd_headers,
                                method=method,
                            )
                            try:
                                with opener.open(retry_req, timeout=timeout) as retry_resp:
                                    status_code = _forward_success_response(retry_resp)
                                    error_preview = ""
                            except urllib.error.HTTPError as e2:
                                status_code = e2.code
                                err_body2 = e2.read()
                                err_text2 = err_body2.decode("utf-8", errors="replace")
                                error_preview = sanitize_secret_text(err_text2, max_len=360)
                                _forward_http_error(e2, err_body2)
                            except Exception as e2:
                                status_code = 502
                                error_preview = sanitize_secret_text(f"{type(e2).__name__}: {e2}", max_len=360)
                                self._send_json(
                                    502,
                                    {
                                        "error": {
                                            "message": f"Gateway retry error: {error_preview}",
                                            "type": "gateway_error",
                                        }
                                    },
                                )
                        else:
                            error_preview = sanitize_secret_text(err_text, max_len=360)
                            _forward_http_error(e, err_body)
                    except Exception as e:
                        status_code = 502
                        error_preview = sanitize_secret_text(f"{type(e).__name__}: {e}", max_len=360)
                        self._send_json(
                            502,
                            {
                                "error": {
                                    "message": f"Gateway connection error: {error_preview}",
                                    "type": "gateway_error",
                                }
                            },
                        )
                    finally:
                        latency_ms = int((time.monotonic() - t0) * 1000)
                        gateway_ref._record_log(
                            method=method,
                            path=self.path,
                            target_url=target_url,
                            model=model_name,
                            stream=is_stream_req,
                            status=status_code,
                            latency_ms=latency_ms,
                            auth=auth,
                            error_preview=error_preview,
                        )

                def do_GET(self) -> None:
                    self._proxy("GET")

                def do_POST(self) -> None:
                    self._proxy("POST")

                def do_OPTIONS(self) -> None:
                    self.send_response(204)
                    self.send_header("Access-Control-Allow-Origin", "*")
                    self.send_header("Access-Control-Allow-Headers", "*")
                    self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
                    self.send_header("Content-Length", "0")
                    self.send_header("Connection", "close")
                    self.end_headers()

            try:
                server = _ReusableThreadingHTTPServer((self.host, self.port), GatewayHandler)
                self.port = int(server.server_address[1])
                thread = threading.Thread(
                    target=server.serve_forever,
                    kwargs={"poll_interval": 0.2},
                    name=f"LocalAIGateway-{self.port}",
                    daemon=True,
                )
                thread.start()
                self._server = server
                self._thread = thread
                self._started_at = time.time()
                self._last_error = None
            except OSError as exc:
                self._last_error = f"端口 {self.port} 启动失败: {exc}"
                self._server = None
                self._thread = None
                raise

            return self.get_status()

    def stop(self) -> dict[str, Any]:
        """Stop the local HTTP gateway cleanly."""
        with self._lock:
            server = self._server
            thread = self._thread
            self._server = None
            self._thread = None
            self._started_at = None

        if server is not None:
            try:
                server.shutdown()
            except Exception:
                pass
            try:
                server.server_close()
            except Exception:
                pass
        if thread is not None and thread.is_alive():
            thread.join(timeout=3.0)

        return self.get_status()

    def configure(
        self,
        *,
        host: str | None = None,
        port: int | None = None,
        upstream_base: str | None = None,
        default_reasoning_effort: Any = _UNSET,
    ) -> dict[str, Any]:
        """Update gateway settings; restarts automatically if host/port changed while running."""
        need_restart = False
        with self._lock:
            was_running = self.is_running()
            if host is not None and host.strip() and host.strip() != self.host:
                self.host = host.strip()
                need_restart = was_running
            if port is not None and int(port) != self.port:
                self.port = int(port)
                need_restart = was_running
            if upstream_base is not None and upstream_base.strip():
                self.upstream_base = upstream_base.strip().rstrip("/")
            if default_reasoning_effort is not _UNSET:
                self.default_reasoning_effort = _parse_default_effort(default_reasoning_effort)

        if need_restart:
            self.stop()
            return self.start()
        return self.get_status()

    def restart(
        self,
        *,
        port: int | None = None,
        upstream_base: str | None = None,
        default_reasoning_effort: Any = _UNSET,
    ) -> dict[str, Any]:
        """Restart the gateway with optional new port / upstream settings."""
        self.stop()
        self.configure(
            port=port,
            upstream_base=upstream_base,
            default_reasoning_effort=default_reasoning_effort,
        )
        return self.start()

    def _record_log(
        self,
        *,
        method: str,
        path: str,
        target_url: str,
        model: str,
        stream: bool,
        status: int,
        latency_ms: int,
        auth: str,
        error_preview: str,
    ) -> None:
        with self._logs_lock:
            self._log_seq += 1
            self._request_counter += 1
            if status >= 400:
                self._error_counter += 1
            entry = {
                "id": self._log_seq,
                "time": time.strftime("%H:%M:%S"),
                "timestamp": round(time.time(), 3),
                "method": method,
                "path": path,
                "target_url": sanitize_secret_text(target_url, max_len=240),
                "model": model,
                "stream": bool(stream),
                "status": int(status),
                "latency_ms": int(latency_ms),
                "auth_masked": mask_auth(auth),
                "error_preview": sanitize_secret_text(error_preview, max_len=360),
            }
            self._logs.append(entry)

    def get_logs(self) -> list[dict[str, Any]]:
        """Return a snapshot copy of the ring buffer (up to 100 recent requests)."""
        with self._logs_lock:
            return list(self._logs)

    def clear_logs(self) -> None:
        """Clear the request log ring buffer."""
        with self._logs_lock:
            self._logs.clear()

    def get_status(self) -> dict[str, Any]:
        """Return thread-safe gateway status dictionary for UI and API."""
        with self._lock:
            running = self.is_running()
            host = self.host
            port = self.port
            upstream = self.upstream_base
            effort = self.default_reasoning_effort or ""
            started_at = self._started_at
            last_error = self._last_error

        with self._logs_lock:
            req_count = self._request_counter
            err_count = self._error_counter

        return {
            "running": running,
            "host": host,
            "port": port,
            "listen_url": f"http://{host}:{port}/v1",
            "health_url": f"http://{host}:{port}/health",
            "upstream_base": upstream,
            "upstream_preset": _detect_preset_id(upstream),
            "upstream_presets": list(UPSTREAM_PRESETS.values()),
            "default_reasoning_effort": effort,
            "proxy": detect_system_proxy(),
            "request_count": req_count,
            "error_count": err_count,
            "started_at": started_at,
            "last_error": last_error,
        }

    def test_upstream(self, api_key: str, model: str = "gemini-3.5-flash-lite") -> dict[str, Any]:
        """Test upstream connectivity using the supplied API key without ever echoing raw keys."""
        key = (api_key or "").strip()
        if not key:
            return {
                "ok": False,
                "status": 0,
                "latency_ms": 0,
                "model": model,
                "upstream": self.upstream_base,
                "message": "未提供 API 密钥，无法测试上游连通性。",
                "preview": "",
            }

        with self._lock:
            upstream_base = self.upstream_base
            default_effort = self.default_reasoning_effort
            use_sys_proxy = self.use_system_proxy

        auth_header = key if key.lower().startswith("bearer ") else f"Bearer {key}"
        target_url = map_upstream_url("/v1/chat/completions", upstream_base)
        chosen_model = model or "gemini-3.5-flash-lite"
        payload_dict: dict[str, Any] = {
            "model": chosen_model,
            "messages": [{"role": "user", "content": "Reply with OK"}],
            "max_tokens": 16,
            "stream": False,
        }
        if default_effort and not (
            "deepseek.com" in upstream_base.lower() and "reasoner" not in chosen_model.lower()
        ):
            norm_test_eff = normalize_gemini_reasoning_effort(
                chosen_model,
                default_effort,
                upstream_base=upstream_base,
            )
            if norm_test_eff:
                payload_dict["reasoning_effort"] = norm_test_eff

        payload = json.dumps(payload_dict, ensure_ascii=False).encode("utf-8")

        req = urllib.request.Request(
            url=target_url,
            data=payload,
            headers={
                "Authorization": auth_header,
                "Content-Type": "application/json",
                "User-Agent": "FanChenModManager-Gateway/1.0",
                "Accept-Encoding": "identity",
            },
            method="POST",
        )
        opener = build_opener(target_url, use_system_proxy=use_sys_proxy)
        t0 = time.monotonic()
        try:
            with opener.open(req, timeout=20.0) as resp:
                raw = resp.read().decode("utf-8", errors="replace")
                latency_ms = int((time.monotonic() - t0) * 1000)
                preview = sanitize_secret_text(raw, max_len=240)
                return {
                    "ok": 200 <= resp.status < 300,
                    "status": resp.status,
                    "latency_ms": latency_ms,
                    "model": model,
                    "upstream": upstream_base,
                    "message": f"上游连通成功 (HTTP {resp.status}, {latency_ms}ms)",
                    "preview": preview,
                }
        except urllib.error.HTTPError as e:
            err_text = e.read().decode("utf-8", errors="replace")
            if (
                e.code == 400
                and _is_minimal_thinking_unsupported_error(err_text)
                and str(payload_dict.get("reasoning_effort") or "").strip().lower() != "low"
            ):
                retry_dict = dict(payload_dict)
                retry_dict["reasoning_effort"] = "low"
                retry_req = urllib.request.Request(
                    url=target_url,
                    data=json.dumps(retry_dict, ensure_ascii=False).encode("utf-8"),
                    headers={
                        "Authorization": auth_header,
                        "Content-Type": "application/json",
                        "User-Agent": "FanChenModManager-Gateway/1.0",
                        "Accept-Encoding": "identity",
                    },
                    method="POST",
                )
                try:
                    with opener.open(retry_req, timeout=20.0) as retry_resp:
                        raw2 = retry_resp.read().decode("utf-8", errors="replace")
                        latency_ms = int((time.monotonic() - t0) * 1000)
                        return {
                            "ok": 200 <= retry_resp.status < 300,
                            "status": retry_resp.status,
                            "latency_ms": latency_ms,
                            "model": model,
                            "upstream": upstream_base,
                            "message": f"上游连通成功 (HTTP {retry_resp.status}, {latency_ms}ms，已自动适配 low 思考档位)",
                            "preview": sanitize_secret_text(raw2, max_len=240),
                        }
                except urllib.error.HTTPError as e2:
                    err_text2 = e2.read().decode("utf-8", errors="replace")
                    latency_ms = int((time.monotonic() - t0) * 1000)
                    return {
                        "ok": False,
                        "status": e2.code,
                        "latency_ms": latency_ms,
                        "model": model,
                        "upstream": upstream_base,
                        "message": f"上游返回 HTTP {e2.code}",
                        "preview": sanitize_secret_text(err_text2, max_len=240),
                    }
                except Exception as e2:
                    latency_ms = int((time.monotonic() - t0) * 1000)
                    return {
                        "ok": False,
                        "status": 0,
                        "latency_ms": latency_ms,
                        "model": model,
                        "upstream": upstream_base,
                        "message": f"连接失败: {type(e2).__name__}",
                        "preview": sanitize_secret_text(str(e2), max_len=240),
                    }

            latency_ms = int((time.monotonic() - t0) * 1000)
            return {
                "ok": False,
                "status": e.code,
                "latency_ms": latency_ms,
                "model": model,
                "upstream": upstream_base,
                "message": f"上游返回 HTTP {e.code}",
                "preview": sanitize_secret_text(err_text, max_len=240),
            }
        except Exception as e:
            latency_ms = int((time.monotonic() - t0) * 1000)
            return {
                "ok": False,
                "status": 0,
                "latency_ms": latency_ms,
                "model": model,
                "upstream": upstream_base,
                "message": f"连接失败: {type(e).__name__}",
                "preview": sanitize_secret_text(str(e), max_len=240),
            }
